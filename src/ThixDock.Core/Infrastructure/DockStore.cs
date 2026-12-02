using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using ThixDock.Core.Models;

namespace ThixDock.Core.Infrastructure;

/// <summary>The kinds of rows ThixDock keeps: one table each, one collection of the general sync each.</summary>
public enum EntityKind
{
    Connection,
    Registry,
    Template,
    Stack,
}

/// <summary>Table, collection and type of each <see cref="EntityKind"/>.</summary>
public static class EntityKinds
{
    public static readonly IReadOnlyList<EntityKind> All = Enum.GetValues<EntityKind>();

    public static string Table(EntityKind kind) => kind switch
    {
        EntityKind.Connection => "EngineConnection",
        EntityKind.Registry => "RegistryAccount",
        EntityKind.Template => "RunTemplate",
        _ => "StackDefinition",
    };

    /// <summary>The collection of the general sync of MatCloud (app "dock").</summary>
    public static string Collection(EntityKind kind) => kind switch
    {
        EntityKind.Connection => "connections",
        EntityKind.Registry => "registries",
        EntityKind.Template => "templates",
        _ => "stacks",
    };

    public static EntityKind? FromCollection(string? collection) =>
        All.Cast<EntityKind?>().FirstOrDefault(kind => Collection(kind!.Value) == collection);

    public static Type TypeOf(EntityKind kind) => kind switch
    {
        EntityKind.Connection => typeof(EngineConnection),
        EntityKind.Registry => typeof(RegistryAccount),
        EntityKind.Template => typeof(RunTemplate),
        _ => typeof(StackDefinition),
    };

    public static EntityKind Of<T>() where T : DockEntity => Of(typeof(T));

    public static EntityKind Of(Type type) => All.First(kind => TypeOf(kind) == type);
}

/// <summary>
/// What ThixDock keeps of its own, on disk (SQLite, dock.db). Only the business layer uses this class; the UI never sees a query.
///
/// One table per <see cref="EntityKind"/>, all of the same shape and following the relational rules of the project: PascalCase names, a
/// 64-bit key "Id", the audit columns CreateDate/CreateUserId/UpdateDate/UpdateUserId and UpdateState (0 deleted, 1 created, 2 updated).
/// "SyncId" is the key in the cloud (a GUID); "Name" orders the lists; "Data" is the record as JSON – exactly what the general sync of MatCloud
/// carries. A deleted row stays as a tombstone (UpdateState 0, without data) until the cloud has it. Dates are Unix milliseconds (UTC).
/// </summary>
internal static class DockStore
{
    /// <summary>The one local user of a desktop installation (CreateUserId / UpdateUserId).</summary>
    public const long LocalUserId = 1;

    private const int SchemaVersion = 1;

    /// <summary>The JSON of the records (also the data of the sync items): camelCase, enums as text.</summary>
    public static readonly JsonSerializerOptions Json = CreateJson();

    private static readonly object Gate = new();
    private static SqliteConnection? _connection;
    private static SqliteTransaction? _transaction;
    private static string? _openedPath;

    // ---- Reading ---------------------------------------------------------------------------------------------------

    /// <summary>The rows of a kind (not deleted), by name.</summary>
    public static List<T> Load<T>() where T : DockEntity => Query<T>("UpdateState <> 0", null);

    /// <summary>One row (not deleted), or null.</summary>
    public static T? Find<T>(Guid id) where T : DockEntity =>
        Query<T>("UpdateState <> 0 AND SyncId = $id", command => command.Parameters.AddWithValue("$id", Key(id))).FirstOrDefault();

    /// <summary>The time a row was last changed on a device, and whether it is a tombstone (null: not there at all).</summary>
    public static (DateTimeOffset Updated, bool IsDeleted, SyncState State)? StateOf(EntityKind kind, Guid id)
    {
        lock (Gate)
        {
            using var command = NewCommand($"SELECT ClientUpdateDate, UpdateState, SyncState FROM {EntityKinds.Table(kind)} WHERE SyncId = $id");
            command.Parameters.AddWithValue("$id", Key(id));
            using var reader = command.ExecuteReader();
            return reader.Read() ? (FromMilliseconds(reader.GetInt64(0)), reader.GetInt32(1) == 0, (SyncState)reader.GetInt32(2)) : null;
        }
    }

    /// <summary>The JSON of a row as it is stored (the data of its sync item), or null when it is gone or a tombstone.</summary>
    public static string? ReadData(EntityKind kind, Guid id)
    {
        lock (Gate)
        {
            using var command = NewCommand($"SELECT Data FROM {EntityKinds.Table(kind)} WHERE SyncId = $id AND UpdateState <> 0");
            command.Parameters.AddWithValue("$id", Key(id));
            return command.ExecuteScalar() as string;
        }
    }

    // ---- Writing ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Inserts or replaces a row (by its SyncId) with the record as it is. <paramref name="state"/> Pending: it goes to the cloud;
    /// Synced: it came from there.
    /// </summary>
    public static void Save<T>(T entity, SyncState state = SyncState.Pending) where T : DockEntity
    {
        var kind = EntityKinds.Of(entity.GetType());
        lock (Gate)
        {
            using var command = NewCommand($"""
                INSERT INTO {EntityKinds.Table(kind)} (SyncId, Name, Data, ClientUpdateDate, SyncState, CreateDate, CreateUserId, UpdateDate, UpdateUserId, UpdateState)
                VALUES ($id, $name, $data, $clientUpdate, $state, $now, $user, $now, $user, 1)
                ON CONFLICT (SyncId) DO UPDATE SET Name = excluded.Name, Data = excluded.Data, ClientUpdateDate = excluded.ClientUpdateDate,
                    SyncState = excluded.SyncState, UpdateDate = excluded.UpdateDate, UpdateUserId = excluded.UpdateUserId, UpdateState = 2;
                """);
            command.Parameters.AddWithValue("$id", Key(entity.Id));
            command.Parameters.AddWithValue("$name", NameOf(entity));
            command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(entity, entity.GetType(), Json));
            command.Parameters.AddWithValue("$clientUpdate", ToMilliseconds(entity.UpdateDate));
            command.Parameters.AddWithValue("$state", (int)state);
            command.Parameters.AddWithValue("$now", Now());
            command.Parameters.AddWithValue("$user", LocalUserId);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>Marks a row deleted (tombstone without data, goes to the cloud), or removes it at once when <paramref name="keepTombstone"/> is false.</summary>
    public static void Delete(EntityKind kind, Guid id, DateTimeOffset when, bool keepTombstone)
    {
        lock (Gate)
        {
            var table = EntityKinds.Table(kind);
            using var command = NewCommand(keepTombstone
                ? $"UPDATE {table} SET Data = '', Name = '', ClientUpdateDate = $when, SyncState = 1, UpdateDate = $now, UpdateUserId = $user, UpdateState = 0 WHERE SyncId = $id"
                : $"DELETE FROM {table} WHERE SyncId = $id");
            command.Parameters.AddWithValue("$id", Key(id));
            command.Parameters.AddWithValue("$when", ToMilliseconds(when));
            command.Parameters.AddWithValue("$now", Now());
            command.Parameters.AddWithValue("$user", LocalUserId);
            command.ExecuteNonQuery();
        }
    }

    // ---- Sync ------------------------------------------------------------------------------------------------------

    /// <summary>What has to go to the cloud: rows that changed here (SyncState Pending), tombstones included.</summary>
    public static List<PendingRow> Pending(int limit)
    {
        lock (Gate)
        {
            var rows = new List<PendingRow>();
            foreach (var kind in EntityKinds.All)
            {
                if (rows.Count >= limit)
                {
                    break;
                }

                using var command = NewCommand($"SELECT SyncId, ClientUpdateDate, UpdateState FROM {EntityKinds.Table(kind)} WHERE SyncState = 1 LIMIT $limit");
                command.Parameters.AddWithValue("$limit", limit - rows.Count);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    rows.Add(new PendingRow(kind, Guid.Parse(reader.GetString(0)), FromMilliseconds(reader.GetInt64(1)), reader.GetInt32(2) == 0));
                }
            }

            return rows;
        }
    }

    /// <summary>The cloud has the row as it was sent: synced (unless it changed again meanwhile); a tombstone goes.</summary>
    public static void SetSynced(EntityKind kind, Guid id, DateTimeOffset sentUpdate)
    {
        lock (Gate)
        {
            var table = EntityKinds.Table(kind);
            using var command = NewCommand($"""
                DELETE FROM {table} WHERE SyncId = $id AND UpdateState = 0 AND ClientUpdateDate <= $sent;
                UPDATE {table} SET SyncState = 0 WHERE SyncId = $id AND ClientUpdateDate <= $sent AND SyncState = 1;
                """);
            command.Parameters.AddWithValue("$id", Key(id));
            command.Parameters.AddWithValue("$sent", ToMilliseconds(sentUpdate));
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// The cloud refused the row as it was sent (<paramref name="sent"/>): it stays here only – unless it changed since (a newer edit goes up
    /// again) or became a tombstone since it was sent alive (its delete still has to go up).
    /// </summary>
    public static void SetLocalOnlyIfUnchanged(PendingRow sent)
    {
        lock (Gate)
        {
            using var command = NewCommand($"""
                UPDATE {EntityKinds.Table(sent.Kind)} SET SyncState = $state
                WHERE SyncId = $id AND SyncState = 1 AND ClientUpdateDate <= $sent AND (UpdateState <> 0 OR $sentDeleted = 1)
                """);
            command.Parameters.AddWithValue("$id", Key(sent.Id));
            command.Parameters.AddWithValue("$state", (int)SyncState.LocalOnly);
            command.Parameters.AddWithValue("$sent", ToMilliseconds(sent.ClientUpdateDate));
            command.Parameters.AddWithValue("$sentDeleted", sent.IsDeleted ? 1 : 0);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>A row that cannot go to the cloud stays here only – unless it is a tombstone by now (its delete still has to go up).</summary>
    public static void SetLiveRowLocalOnly(EntityKind kind, Guid id)
    {
        lock (Gate)
        {
            using var command = NewCommand($"UPDATE {EntityKinds.Table(kind)} SET SyncState = $state WHERE SyncId = $id AND UpdateState <> 0");
            command.Parameters.AddWithValue("$id", Key(id));
            command.Parameters.AddWithValue("$state", (int)SyncState.LocalOnly);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>Everything goes up again (a new connection to the cloud): every row becomes Pending.</summary>
    public static void MarkAllPending()
    {
        lock (Gate)
        {
            foreach (var kind in EntityKinds.All)
            {
                using var command = NewCommand($"UPDATE {EntityKinds.Table(kind)} SET SyncState = 1 WHERE SyncState <> 2");
                command.ExecuteNonQuery();
            }
        }
    }

    /// <summary>
    /// Removes the tombstones nobody needs any more (the cloud refused them). A pending tombstone stays: it is a delete the cloud does not know
    /// yet (made while offline or signed out) and goes up with the next sign-in; only <see cref="SetSynced"/> removes it.
    /// </summary>
    public static void RemoveSettledTombstones()
    {
        lock (Gate)
        {
            foreach (var kind in EntityKinds.All)
            {
                using var command = NewCommand($"DELETE FROM {EntityKinds.Table(kind)} WHERE UpdateState = 0 AND SyncState <> 1");
                command.ExecuteNonQuery();
            }
        }
    }

    /// <summary>Closes the database (exit, tests).</summary>
    public static void Close()
    {
        lock (Gate)
        {
            _transaction?.Dispose();
            _transaction = null;
            _connection?.Dispose();
            _connection = null;
            _openedPath = null;
            SqliteConnection.ClearAllPools();
        }
    }

    /// <summary>The record of a row's JSON (null when it cannot be read).</summary>
    public static DockEntity? Deserialize(EntityKind kind, string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, EntityKinds.TypeOf(kind), Json) as DockEntity;
        }
        catch (JsonException exception)
        {
            Log.Warning($"A {kind} could not be read ({exception.Message})");
            return null;
        }
    }

    // ---- Plumbing --------------------------------------------------------------------------------------------------

    private static List<T> Query<T>(string where, Action<SqliteCommand>? bind) where T : DockEntity
    {
        var kind = EntityKinds.Of<T>();
        lock (Gate)
        {
            using var command = NewCommand($"SELECT Data, SyncState FROM {EntityKinds.Table(kind)} WHERE {where} ORDER BY Name COLLATE NOCASE");
            bind?.Invoke(command);
            using var reader = command.ExecuteReader();
            var rows = new List<T>();
            while (reader.Read())
            {
                if (Deserialize(kind, reader.GetString(0)) is T entity)
                {
                    rows.Add(entity with { SyncState = (SyncState)reader.GetInt32(1) });
                }
            }

            return rows;
        }
    }

    /// <summary>The name a list is sorted by.</summary>
    private static string NameOf(DockEntity entity) => entity switch
    {
        EngineConnection connection => connection.Name,
        RegistryAccount registry => registry.Server + " " + registry.UserName,
        RunTemplate template => template.Name,
        StackDefinition stack => stack.Name,
        _ => "",
    };

    private static SqliteCommand NewCommand(string text)
    {
        var command = Connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = text;
        return command;
    }

    private static SqliteConnection Connection
    {
        get
        {
            var path = AppPaths.DatabaseFile;
            if (_connection is not null && _openedPath == path)
            {
                return _connection;
            }

            _connection?.Dispose();
            _transaction = null;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            _connection.Open();
            _openedPath = path;
            CreateSchema(_connection);
            return _connection;
        }
    }

    private static void CreateSchema(SqliteConnection connection)
    {
        var tables = string.Join(Environment.NewLine, EntityKinds.All.Select(kind => $"""
            CREATE TABLE IF NOT EXISTS {EntityKinds.Table(kind)} (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                SyncId TEXT NOT NULL UNIQUE,
                Name TEXT NOT NULL DEFAULT '',
                Data TEXT NOT NULL,
                ClientUpdateDate INTEGER NOT NULL,
                SyncState INTEGER NOT NULL DEFAULT 0,
                CreateDate INTEGER NOT NULL,
                CreateUserId INTEGER NOT NULL,
                UpdateDate INTEGER NOT NULL,
                UpdateUserId INTEGER NOT NULL,
                UpdateState INTEGER NOT NULL DEFAULT 1
            );
            CREATE INDEX IF NOT EXISTS IX_{EntityKinds.Table(kind)}_Sync ON {EntityKinds.Table(kind)} (SyncState);
            """));
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            PRAGMA journal_mode = WAL;
            {tables}
            PRAGMA user_version = {SchemaVersion};
            """;
        command.ExecuteNonQuery();
    }

    private static JsonSerializerOptions CreateJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = false };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private static string Key(Guid id) => id.ToString("D");

    private static long Now() => AppClock.UtcNow.ToUnixTimeMilliseconds();

    private static long ToMilliseconds(DateTimeOffset value) => value.ToUnixTimeMilliseconds();

    private static DateTimeOffset FromMilliseconds(long value) => DateTimeOffset.FromUnixTimeMilliseconds(value);
}

/// <summary>A row that has to go to the cloud.</summary>
internal sealed record PendingRow(EntityKind Kind, Guid Id, DateTimeOffset ClientUpdateDate, bool IsDeleted);
