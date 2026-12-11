using System.Text.Json.Serialization;

namespace ThixDock.Core.Models;

/// <summary>Whether a row still has to go to the cloud.</summary>
public enum SyncState
{
    Synced = 0,
    Pending = 1,

    /// <summary>The cloud refused it: it stays on this computer only.</summary>
    LocalOnly = 2,
}

/// <summary>
/// Everything ThixDock keeps of its own (connections, registries, templates, stacks): one row in the store (DockStore) and one item in the
/// general sync of MatCloud. The JSON of a record is what the store keeps and what the cloud gets; <see cref="SyncState"/> is local only.
/// Secrets never live in a record: they stay on the device (<see cref="Business.SecretService"/>).
/// </summary>
public abstract record DockEntity
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public DateTimeOffset CreateDate { get; init; }

    /// <summary>The last change (the cloud: the last writer wins by this).</summary>
    public DateTimeOffset UpdateDate { get; init; }

    [JsonIgnore]
    public SyncState SyncState { get; init; }
}

/// <summary>How a saved connection reaches its Docker engine.</summary>
public enum ConnectionKind
{
    /// <summary>Over SSH (the docker program of the server answers through "docker system dial-stdio"): nothing to open on the server.</summary>
    Ssh = 0,

    /// <summary>The Docker API over TCP without encryption (only in a trusted network, port 2375).</summary>
    Tcp = 1,

    /// <summary>The Docker API over TCP with TLS and client certificates (port 2376).</summary>
    Tls = 2,

    /// <summary>
    /// An environment of a MatDock (MatDock reaches its host and relays the Docker API, "docker system dial-stdio", through a WebSocket): this
    /// computer signs in to MatDock once in the browser and keeps its own key (<see cref="Business.MatDockService"/>).
    /// </summary>
    MatDock = 3,
}

/// <summary>A saved connection to the Docker engine of another computer (a server, a NAS, a VM). Synced; keys and certificates stay files of each device.</summary>
public sealed record EngineConnection : DockEntity
{
    public string Name { get; init; } = "";

    public ConnectionKind Kind { get; init; }

    /// <summary>The computer (SSH, TCP, TLS) or the address of MatDock (https://dock.example.com).</summary>
    public string Host { get; init; } = "";

    /// <summary>0 = the default port of the kind (22, 2375, 2376); MatDock has its port in <see cref="Host"/>.</summary>
    public int Port { get; init; }

    /// <summary>MatDock: the id of the environment (its name can change in MatDock, the id stays).</summary>
    public long EnvironmentId { get; init; }

    /// <summary>MatDock: the name the environment had when it was chosen (shown while MatDock is not asked).</summary>
    public string EnvironmentName { get; init; } = "";

    /// <summary>SSH: the user on the server.</summary>
    public string UserName { get; init; } = "";

    /// <summary>
    /// SSH: a private key file of this device (empty: the SSH agent and the keys of ~/.ssh). A path of this device only: it lives in the
    /// settings of the device (<see cref="AppSettings.ConnectionFiles"/>), never in the record's JSON, so it never goes to the cloud.
    /// </summary>
    [JsonIgnore]
    public string KeyFile { get; init; } = "";

    /// <summary>
    /// TLS: the folder with ca.pem, cert.pem and key.pem (as docker-machine and the Docker docs name them). Like <see cref="KeyFile"/> a path
    /// of this device only.
    /// </summary>
    [JsonIgnore]
    public string CertificateFolder { get; init; } = "";

    /// <summary>Only looking: ThixDock refuses every change on this engine (a production server).</summary>
    public bool IsReadOnly { get; init; }

    public string Description { get; init; } = "";

    public int EffectivePort => Port > 0 ? Port : Kind switch
    {
        ConnectionKind.Ssh => 22,
        ConnectionKind.Tcp => 2375,
        ConnectionKind.MatDock => 0,
        _ => 2376,
    };
}

/// <summary>What the connection form sends (the business layer checks it).</summary>
public sealed record ConnectionInput(
    string Name,
    ConnectionKind Kind,
    string Host,
    int Port = 0,
    string UserName = "",
    string KeyFile = "",
    string CertificateFolder = "",
    bool IsReadOnly = false,
    string Description = "",
    long EnvironmentId = 0,
    string EnvironmentName = "");

/// <summary>An account at a container registry (Docker Hub, GitHub, GitLab, an own one). Synced without its password or token.</summary>
public sealed record RegistryAccount : DockEntity
{
    /// <summary>The address of the registry: "docker.io" for Docker Hub, "ghcr.io", "registry.example.com:5000".</summary>
    public string Server { get; init; } = "";

    public string UserName { get; init; } = "";

    public string Description { get; init; } = "";

    public bool IsDockerHub => Server is "docker.io" or "index.docker.io" or "registry-1.docker.io";
}

/// <summary>What the registry form sends. An empty password keeps the stored one.</summary>
public sealed record RegistryInput(string Server, string UserName, string Password, string Description = "");

/// <summary>A saved "run a container" configuration (image, ports, variables, volumes …): start the same container again with one click.</summary>
public sealed record RunTemplate : DockEntity
{
    public string Name { get; init; } = "";

    public string Description { get; init; } = "";

    public RunSpec Spec { get; init; } = new();
}

/// <summary>A compose project kept in ThixDock (and the cloud): its compose.yaml and .env; started with "docker compose" where the engine lives.</summary>
public sealed record StackDefinition : DockEntity
{
    /// <summary>The project name of compose (lower case letters, digits, "-" and "_").</summary>
    public string Name { get; init; } = "";

    public string Description { get; init; } = "";

    /// <summary>The compose file (YAML).</summary>
    public string Compose { get; init; } = "";

    /// <summary>The variables of the .env file (KEY=value per line).</summary>
    public string Environment { get; init; } = "";
}

/// <summary>What the stack form sends.</summary>
public sealed record StackInput(string Name, string Compose, string Environment = "", string Description = "");
