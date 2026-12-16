using System.Text.Json;
using System.Text.RegularExpressions;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The saved connections to the Docker engines of other computers (SSH, TCP, TLS, an environment of a MatDock): list, create, change, delete, test.
/// Synced through the cloud; the key file and certificate folder they use are paths of each device: they live in the settings of the device
/// (<see cref="AppSettings.ConnectionFiles"/>), never in the synced record; the key of a MatDock is a secret of each device
/// (<see cref="MatDockService"/>). Everything here needs the policy to allow other computers (DisableRemoteEngines).
/// </summary>
public static partial class ConnectionService
{
    public const int MaxNameLength = 80;

    /// <summary>The address of a record that fails the checks (only the cloud or an old version can bring one): "invalid" never resolves (RFC 6761).</summary>
    private const string Unreachable = "invalid";

    private static readonly object AdoptionGate = new();
    private static string? _adoptedFor;

    public static IReadOnlyList<EngineConnection> List() =>
        AccessPolicy.AreRemoteEnginesDisabled ? [] : DockStore.Load<EngineConnection>().Select(WithDeviceFiles).ToList();

    public static EngineConnection? Get(Guid id) => DockStore.Find<EngineConnection>(id) is { } connection ? WithDeviceFiles(connection) : null;

    public static string KindName(ConnectionKind kind) => kind switch
    {
        ConnectionKind.Ssh => "SSH",
        ConnectionKind.Tcp => "TCP",
        ConnectionKind.MatDock => "MatDock",
        _ => T("TCP mit TLS", "TCP with TLS"),
    };

    /// <summary>How the list of engines describes a connection: "SSH · web1.example.com", "MatDock · prod auf dock.example.com".</summary>
    public static string DescriptionOf(EngineConnection connection) =>
        connection.Kind == ConnectionKind.MatDock && Uri.TryCreate(connection.Host, UriKind.Absolute, out var address)
            ? F("MatDock · {0} auf {1}", "MatDock · {0} on {1}", connection.EnvironmentName, address.Authority)
            : $"{KindName(connection.Kind)} · {connection.Host}";

    /// <summary>
    /// How a connection is reached, with the files of this device. A record whose fields fail the checks (a user name that would be an option
    /// of ssh, a host that is none) never reaches ssh or a socket: it points at an address that does not exist.
    /// </summary>
    public static DockerEndpoint EndpointOf(EngineConnection connection)
    {
        var local = WithDeviceFiles(connection);
        if (!IsWellFormed(local))
        {
            return local.Kind == ConnectionKind.MatDock
                ? new DockerEndpoint(EndpointKind.MatDock, $"https://{Unreachable}")
                : new DockerEndpoint(local.Kind switch
                {
                    ConnectionKind.Ssh => EndpointKind.Ssh,
                    ConnectionKind.Tcp => EndpointKind.Tcp,
                    _ => EndpointKind.Tls,
                }, Unreachable, local.EffectivePort);
        }

        return local.Kind switch
        {
            ConnectionKind.Ssh => new DockerEndpoint(EndpointKind.Ssh, local.Host, local.EffectivePort, local.UserName, local.KeyFile),
            ConnectionKind.Tcp => new DockerEndpoint(EndpointKind.Tcp, local.Host, local.EffectivePort),
            ConnectionKind.MatDock => new DockerEndpoint(EndpointKind.MatDock, local.Host, EnvironmentId: local.EnvironmentId),
            _ => new DockerEndpoint(EndpointKind.Tls, local.Host, local.EffectivePort, CertificateFolder: local.CertificateFolder),
        };
    }

    /// <summary>
    /// What keeps a saved connection from working on this device, in words for the form (null: nothing): a file of this device that is missing
    /// (a connection made on another device has none of its files here), or fields that fail the checks.
    /// </summary>
    public static string? ProblemOf(EngineConnection connection)
    {
        try
        {
            Validate(InputOf(WithDeviceFiles(connection)), connection.Id, checkName: false);
            return null;
        }
        catch (BusinessException exception) when (exception.Field is nameof(ConnectionInput.KeyFile) or nameof(ConnectionInput.CertificateFolder))
        {
            return F("Auf diesem Gerät: {0} Schlüssel und Zertifikate bleiben Dateien jedes Geräts.", "On this device: {0} Keys and certificates stay files of each device.", exception.Message);
        }
        catch (BusinessException exception) when (exception.Field == MatDockService.SignInField)
        {
            return F("Auf diesem Gerät: {0} Jedes Gerät meldet sich bei MatDock selbst an.", "On this device: {0} Every device signs in to MatDock itself.", exception.Message);
        }
        catch (BusinessException exception)
        {
            return F("Diese Verbindung hat ungültige Angaben, ThixDock verbindet sich so nicht: {0}", "This connection has invalid details, ThixDock does not connect like this: {0}", exception.Message);
        }
    }

    public static EngineConnection Create(ConnectionInput input)
    {
        AccessPolicy.EnsureRemoteEnginesAllowed();
        var checkedInput = Validate(input, null);
        var now = AppClock.Stamp();
        var connection = Apply(new EngineConnection { CreateDate = now, UpdateDate = now }, checkedInput);
        DockStore.Save(connection);
        SaveDeviceFiles(connection);
        DataEvents.Raise(EntityKind.Connection, connection.Id);
        return connection;
    }

    public static EngineConnection Update(Guid id, ConnectionInput input)
    {
        AccessPolicy.EnsureRemoteEnginesAllowed();
        var existing = Get(id) ?? throw new BusinessException(T("Diese Verbindung gibt es nicht mehr.", "This connection no longer exists."));
        var checkedInput = Validate(input, id);
        var connection = Apply(existing, checkedInput) with { UpdateDate = AppClock.Stamp() };
        DockStore.Save(connection);
        SaveDeviceFiles(connection);
        if (existing.Kind == ConnectionKind.MatDock)
        {
            MatDockService.ForgetIfUnused(existing.Host);
        }

        DataEvents.Raise(EntityKind.Connection, id);
        EngineService.Kick();
        return connection;
    }

    /// <summary>
    /// Deletes a connection (everywhere); the engine itself is not touched. The last connection of this device to a MatDock takes the key of this
    /// device along (<see cref="MatDockService.ForgetIfUnused"/>).
    /// </summary>
    public static void Delete(Guid id)
    {
        AccessPolicy.EnsureRemoteEnginesAllowed();
        var existing = Get(id) ?? throw new BusinessException(T("Diese Verbindung gibt es nicht mehr.", "This connection no longer exists."));

        // always a tombstone: a delete made while signed out (or offline) still reaches the cloud with the next sign-in
        DockStore.Delete(EntityKind.Connection, id, AppClock.Stamp(), keepTombstone: true);
        SaveDeviceFiles(new EngineConnection { Id = id });
        if (existing.Kind == ConnectionKind.MatDock)
        {
            MatDockService.ForgetIfUnused(existing.Host);
        }

        DataEvents.Raise(EntityKind.Connection, id);
        EngineService.Kick();
    }

    /// <summary>Tries the connection of the form (without saving it): what the engine says about itself.</summary>
    public static async Task<EngineInfo> TestAsync(ConnectionInput input, CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureRemoteEnginesAllowed();
        var connection = Apply(new EngineConnection(), Validate(input, null, checkName: false));
        return await EngineService.ProbeAsync(EndpointOf(connection), cancellationToken);
    }

    private static EngineConnection Apply(EngineConnection connection, ConnectionInput input) => connection with
    {
        Name = input.Name,
        Kind = input.Kind,
        Host = input.Host,
        Port = input.Port,
        UserName = input.Kind == ConnectionKind.Ssh ? input.UserName : "",
        KeyFile = input.Kind == ConnectionKind.Ssh ? input.KeyFile : "",
        CertificateFolder = input.Kind == ConnectionKind.Tls ? input.CertificateFolder : "",
        EnvironmentId = input.Kind == ConnectionKind.MatDock ? input.EnvironmentId : 0,
        EnvironmentName = input.Kind == ConnectionKind.MatDock ? input.EnvironmentName : "",
        IsReadOnly = input.IsReadOnly,
        Description = input.Description,
    };

    private static ConnectionInput InputOf(EngineConnection connection) => new(connection.Name, connection.Kind, connection.Host, connection.Port,
        connection.UserName, connection.KeyFile, connection.CertificateFolder, connection.IsReadOnly, connection.Description, connection.EnvironmentId,
        connection.EnvironmentName);

    /// <summary>Checks the form (the fields of other kinds are dropped) and returns it cleaned.</summary>
    internal static ConnectionInput Validate(ConnectionInput input, Guid? id, bool checkName = true)
    {
        var name = input.Name.Trim();
        if (checkName && name.Length == 0)
        {
            throw new BusinessException(T("Bitte einen Namen angeben.", "Please enter a name."), nameof(ConnectionInput.Name));
        }

        if (name.Length > MaxNameLength)
        {
            throw new BusinessException(F("Der Name ist zu lang (höchstens {0} Zeichen).", "The name is too long (at most {0} characters).", MaxNameLength), nameof(ConnectionInput.Name));
        }

        if (checkName && DockStore.Load<EngineConnection>().Any(other => other.Id != id && string.Equals(other.Name, name, StringComparison.CurrentCultureIgnoreCase)))
        {
            throw new BusinessException(F("Eine Verbindung „{0}“ gibt es schon.", "A connection “{0}” already exists.", name), nameof(ConnectionInput.Name));
        }

        // like the files, the key of a MatDock is one of this device: checked here, on the device that uses it – before the environment, which
        // only the sign-in offers (an address that is none is the address's error)
        if (input.Kind == ConnectionKind.MatDock && MatDockService.Normalize(input.Host) is not null && !MatDockService.IsSignedIn(input.Host))
        {
            throw new BusinessException(T("Dieser Computer ist bei MatDock noch nicht angemeldet: „Im Browser anmelden“.", "This computer is not signed in to MatDock yet: “Sign in in the browser”."), MatDockService.SignInField);
        }

        var fields = CheckFields(input);

        // the files are paths of this device: they are checked here, on the device that names them
        var keyFile = input.Kind == ConnectionKind.Ssh ? input.KeyFile.Trim() : "";
        if (keyFile.Length > 0 && !File.Exists(keyFile))
        {
            throw new BusinessException(T("Die Schlüsseldatei gibt es auf diesem Computer nicht.", "The key file does not exist on this computer."), nameof(ConnectionInput.KeyFile));
        }

        var certificates = input.Kind == ConnectionKind.Tls ? input.CertificateFolder.Trim() : "";
        if (input.Kind == ConnectionKind.Tls)
        {
            if (certificates.Length == 0 || !Directory.Exists(certificates))
            {
                throw new BusinessException(T("Bitte den Ordner mit ca.pem, cert.pem und key.pem wählen.", "Please choose the folder with ca.pem, cert.pem and key.pem."), nameof(ConnectionInput.CertificateFolder));
            }

            var missing = new[] { "ca.pem", "cert.pem", "key.pem" }.Where(file => !File.Exists(Path.Combine(certificates, file))).ToList();
            if (missing.Count > 0)
            {
                throw new BusinessException(F("Im Ordner fehlt {0}.", "The folder is missing {0}.", string.Join(", ", missing)), nameof(ConnectionInput.CertificateFolder));
            }
        }

        return fields with { Name = name, KeyFile = keyFile, CertificateFolder = certificates, Description = input.Description.Trim() };
    }

    /// <summary>
    /// The fields that end up on a command line or in an address (kind, host, port, SSH user), checked and cleaned. Nothing may start with "-":
    /// ssh would read it as one of its options.
    /// </summary>
    private static ConnectionInput CheckFields(ConnectionInput input)
    {
        if (!Enum.IsDefined(input.Kind))
        {
            throw new BusinessException(T("Diese Art gibt es nicht.", "This kind does not exist."), nameof(ConnectionInput.Kind));
        }

        if (input.Kind == ConnectionKind.MatDock)
        {
            return CheckMatDockFields(input);
        }

        var host = input.Host.Trim();
        if (host.Length == 0)
        {
            throw new BusinessException(T("Bitte den Rechner angeben (Name oder Adresse).", "Please enter the computer (name or address)."), nameof(ConnectionInput.Host));
        }

        if (host.StartsWith('-') || host.Contains("://", StringComparison.Ordinal) || Uri.CheckHostName(host.Trim('[', ']')) == UriHostNameType.Unknown)
        {
            throw new BusinessException(T("Bitte nur den Rechner angeben, z. B. server.example.com oder 192.168.1.20.", "Please enter only the computer, e.g. server.example.com or 192.168.1.20."), nameof(ConnectionInput.Host));
        }

        if (input.Port is < 0 or > 65535)
        {
            throw new BusinessException(T("Der Port liegt zwischen 1 und 65535 (leer: der übliche).", "The port is between 1 and 65535 (empty: the usual one)."), nameof(ConnectionInput.Port));
        }

        var userName = input.Kind == ConnectionKind.Ssh ? input.UserName.Trim() : "";
        if (userName.Length > 0 && !UserName().IsMatch(userName))
        {
            throw new BusinessException(T("Der Benutzername enthält nur Buchstaben, Ziffern, „_“, „.“ und „-“ und beginnt nicht mit „-“.", "The user name contains only letters, digits, “_”, “.” and “-” and does not start with “-”."), nameof(ConnectionInput.UserName));
        }

        return input with { Host = host, UserName = userName };
    }

    /// <summary>An environment of MatDock: the address of MatDock (https://…, cleaned) and the chosen environment; no port, no user.</summary>
    private static ConnectionInput CheckMatDockFields(ConnectionInput input)
    {
        var address = MatDockService.CheckAddress(input.Host);
        if (input.EnvironmentId <= 0)
        {
            throw new BusinessException(T("Bitte eine Umgebung von MatDock wählen (nach der Anmeldung).", "Please choose an environment of MatDock (after signing in)."), nameof(ConnectionInput.EnvironmentId));
        }

        var environmentName = input.EnvironmentName.Trim();
        if (environmentName.Length > MaxEnvironmentNameLength)
        {
            throw new BusinessException(F("Der Name der Umgebung ist zu lang (höchstens {0} Zeichen).", "The name of the environment is too long (at most {0} characters).", MaxEnvironmentNameLength), nameof(ConnectionInput.EnvironmentId));
        }

        return input with { Host = address, Port = 0, UserName = "", EnvironmentName = environmentName };
    }

    private const int MaxEnvironmentNameLength = 200;

    /// <summary>Whether a record's fields pass the checks (a record of the cloud was never checked here).</summary>
    private static bool IsWellFormed(EngineConnection connection)
    {
        try
        {
            CheckFields(InputOf(connection));
            return true;
        }
        catch (BusinessException)
        {
            return false;
        }
    }

    // ---- The files of this device --------------------------------------------------------------------------------------

    /// <summary>The connection with the key file and certificate folder of this device (when this device has chosen some).</summary>
    private static EngineConnection WithDeviceFiles(EngineConnection connection)
    {
        AdoptOldFilesOnce();
        if (!SettingsService.Get().ConnectionFiles.TryGetValue(FilesKey(connection.Id), out var files))
        {
            return connection;
        }

        return connection with
        {
            KeyFile = connection.Kind == ConnectionKind.Ssh ? files.KeyFile : "",
            CertificateFolder = connection.Kind == ConnectionKind.Tls ? files.CertificateFolder : "",
        };
    }

    /// <summary>Keeps the files of a connection on this device (none: the entry goes).</summary>
    private static void SaveDeviceFiles(EngineConnection connection)
    {
        var key = FilesKey(connection.Id);
        var files = new DeviceFiles(connection.KeyFile, connection.CertificateFolder);
        var isEmpty = files is { KeyFile: "", CertificateFolder: "" };
        var known = SettingsService.Get().ConnectionFiles.GetValueOrDefault(key);
        if (known == files || (known is null && isEmpty))
        {
            return;
        }

        SettingsService.UpdateConnectionFiles(current =>
        {
            var copy = new Dictionary<string, DeviceFiles>(current);
            if (isEmpty)
            {
                copy.Remove(key);
            }
            else
            {
                copy[key] = files;
            }

            return copy;
        });
    }

    private static string FilesKey(Guid id) => id.ToString("D");

    /// <summary>
    /// Versions before kept the paths in the record (and so in the cloud). Once per database: a path that is there on this device becomes this
    /// device's, and the record is written again without them (one another device wrote is no file of this one and is dropped).
    /// </summary>
    private static void AdoptOldFilesOnce()
    {
        var database = AppPaths.DatabaseFile;
        lock (AdoptionGate)
        {
            if (_adoptedFor == database)
            {
                return;
            }

            _adoptedFor = database;
            var adopted = new Dictionary<string, DeviceFiles>();
            foreach (var connection in DockStore.Load<EngineConnection>())
            {
                if (DockStore.ReadData(EntityKind.Connection, connection.Id) is not { } data || OldFilesIn(data) is not { } old)
                {
                    continue;
                }

                var files = new DeviceFiles(
                    connection.Kind == ConnectionKind.Ssh && old.KeyFile.Length > 0 && File.Exists(old.KeyFile) ? old.KeyFile : "",
                    connection.Kind == ConnectionKind.Tls && old.CertificateFolder.Length > 0 && Directory.Exists(old.CertificateFolder) ? old.CertificateFolder : "");
                if (files is not { KeyFile: "", CertificateFolder: "" })
                {
                    adopted[FilesKey(connection.Id)] = files;
                }

                DockStore.Save(connection, connection.SyncState);
            }

            if (adopted.Count > 0)
            {
                SettingsService.UpdateConnectionFiles(current =>
                {
                    var copy = new Dictionary<string, DeviceFiles>(current);
                    foreach (var (key, files) in adopted)
                    {
                        copy.TryAdd(key, files);
                    }

                    return copy;
                });
            }
        }
    }

    /// <summary>The paths an old record still carries in its JSON (null: none).</summary>
    private static DeviceFiles? OldFilesIn(string data)
    {
        try
        {
            using var json = JsonDocument.Parse(data);
            var files = new DeviceFiles(Text(json.RootElement, "keyFile"), Text(json.RootElement, "certificateFolder"));
            return json.RootElement.ValueKind == JsonValueKind.Object
                   && (json.RootElement.TryGetProperty("keyFile", out _) || json.RootElement.TryGetProperty("certificateFolder", out _))
                ? files
                : null;
        }
        catch (JsonException)
        {
            return null;
        }

        static string Text(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    }

    /// <summary>A user on the server: letters, digits, "_", "." and "-", never "-" first.</summary>
    [GeneratedRegex("^[A-Za-z0-9_.][A-Za-z0-9_.-]*$")]
    private static partial Regex UserName();
}
