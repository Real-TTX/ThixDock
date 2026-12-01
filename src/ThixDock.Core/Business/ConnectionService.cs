using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The saved connections to the Docker engines of other computers (SSH, TCP, TLS): list, create, change, delete, test. Synced through the cloud;
/// the key and certificate files they name stay files of each device. Everything here needs the policy to allow other computers (DisableRemoteEngines).
/// </summary>
public static class ConnectionService
{
    public const int MaxNameLength = 80;

    public static IReadOnlyList<EngineConnection> List() => AccessPolicy.AreRemoteEnginesDisabled ? [] : DockStore.Load<EngineConnection>();

    public static EngineConnection? Get(Guid id) => DockStore.Find<EngineConnection>(id);

    public static string KindName(ConnectionKind kind) => kind switch
    {
        ConnectionKind.Ssh => "SSH",
        ConnectionKind.Tcp => "TCP",
        _ => "TCP mit TLS",
    };

    /// <summary>How a connection is reached.</summary>
    public static DockerEndpoint EndpointOf(EngineConnection connection) => connection.Kind switch
    {
        ConnectionKind.Ssh => new DockerEndpoint(EndpointKind.Ssh, connection.Host, connection.EffectivePort, connection.UserName, connection.KeyFile),
        ConnectionKind.Tcp => new DockerEndpoint(EndpointKind.Tcp, connection.Host, connection.EffectivePort),
        _ => new DockerEndpoint(EndpointKind.Tls, connection.Host, connection.EffectivePort, CertificateFolder: connection.CertificateFolder),
    };

    public static EngineConnection Create(ConnectionInput input)
    {
        AccessPolicy.EnsureRemoteEnginesAllowed();
        var checkedInput = Validate(input, null);
        var now = AppClock.Stamp();
        var connection = Apply(new EngineConnection { CreateDate = now, UpdateDate = now }, checkedInput);
        DockStore.Save(connection);
        DataEvents.Raise(EntityKind.Connection, connection.Id);
        return connection;
    }

    public static EngineConnection Update(Guid id, ConnectionInput input)
    {
        AccessPolicy.EnsureRemoteEnginesAllowed();
        var existing = Get(id) ?? throw new BusinessException("Diese Verbindung gibt es nicht mehr.");
        var checkedInput = Validate(input, id);
        var connection = Apply(existing, checkedInput) with { UpdateDate = AppClock.Stamp() };
        DockStore.Save(connection);
        DataEvents.Raise(EntityKind.Connection, id);
        EngineService.Kick();
        return connection;
    }

    /// <summary>Deletes a connection (everywhere); the engine itself is not touched.</summary>
    public static void Delete(Guid id)
    {
        AccessPolicy.EnsureRemoteEnginesAllowed();
        if (Get(id) is null)
        {
            throw new BusinessException("Diese Verbindung gibt es nicht mehr.");
        }

        DockStore.Delete(EntityKind.Connection, id, AppClock.Stamp(), keepTombstone: SyncService.IsConnected);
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
        IsReadOnly = input.IsReadOnly,
        Description = input.Description,
    };

    /// <summary>Checks the form (the fields of other kinds are dropped) and returns it cleaned.</summary>
    internal static ConnectionInput Validate(ConnectionInput input, Guid? id, bool checkName = true)
    {
        var name = input.Name.Trim();
        if (checkName && name.Length == 0)
        {
            throw new BusinessException("Bitte einen Namen angeben.", nameof(ConnectionInput.Name));
        }

        if (name.Length > MaxNameLength)
        {
            throw new BusinessException($"Der Name ist zu lang (höchstens {MaxNameLength} Zeichen).", nameof(ConnectionInput.Name));
        }

        if (checkName && DockStore.Load<EngineConnection>().Any(other => other.Id != id && string.Equals(other.Name, name, StringComparison.CurrentCultureIgnoreCase)))
        {
            throw new BusinessException($"Eine Verbindung „{name}“ gibt es schon.", nameof(ConnectionInput.Name));
        }

        if (!Enum.IsDefined(input.Kind))
        {
            throw new BusinessException("Diese Art gibt es nicht.", nameof(ConnectionInput.Kind));
        }

        var host = input.Host.Trim();
        if (host.Length == 0)
        {
            throw new BusinessException("Bitte den Rechner angeben (Name oder Adresse).", nameof(ConnectionInput.Host));
        }

        if (host.Contains("://", StringComparison.Ordinal) || Uri.CheckHostName(host.Trim('[', ']')) == UriHostNameType.Unknown)
        {
            throw new BusinessException("Bitte nur den Rechner angeben, z. B. server.example.com oder 192.168.1.20.", nameof(ConnectionInput.Host));
        }

        if (input.Port is < 0 or > 65535)
        {
            throw new BusinessException("Der Port liegt zwischen 1 und 65535 (leer: der übliche).", nameof(ConnectionInput.Port));
        }

        var userName = input.Kind == ConnectionKind.Ssh ? input.UserName.Trim() : "";
        if (userName.Any(c => char.IsWhiteSpace(c) || c == '@'))
        {
            throw new BusinessException("Der Benutzername enthält keine Leerzeichen und kein „@“.", nameof(ConnectionInput.UserName));
        }

        var keyFile = input.Kind == ConnectionKind.Ssh ? input.KeyFile.Trim() : "";
        if (keyFile.Length > 0 && !File.Exists(keyFile))
        {
            throw new BusinessException("Die Schlüsseldatei gibt es auf diesem Computer nicht.", nameof(ConnectionInput.KeyFile));
        }

        var certificates = input.Kind == ConnectionKind.Tls ? input.CertificateFolder.Trim() : "";
        if (input.Kind == ConnectionKind.Tls)
        {
            if (certificates.Length == 0 || !Directory.Exists(certificates))
            {
                throw new BusinessException("Bitte den Ordner mit ca.pem, cert.pem und key.pem wählen.", nameof(ConnectionInput.CertificateFolder));
            }

            var missing = new[] { "ca.pem", "cert.pem", "key.pem" }.Where(file => !File.Exists(Path.Combine(certificates, file))).ToList();
            if (missing.Count > 0)
            {
                throw new BusinessException($"Im Ordner fehlt {string.Join(", ", missing)}.", nameof(ConnectionInput.CertificateFolder));
            }
        }

        return input with { Name = name, Host = host, UserName = userName, KeyFile = keyFile, CertificateFolder = certificates, Description = input.Description.Trim() };
    }
}
