namespace ThixDock.Core.Models;

/// <summary>The state of a container as Docker names it.</summary>
public enum ContainerState
{
    Created,
    Running,
    Paused,
    Restarting,
    Removing,
    Exited,
    Dead,
}

/// <summary>A published port of a container (what "docker ps" shows as 0.0.0.0:8080->80/tcp).</summary>
public sealed record PublishedPort(string HostIp, int HostPort, int ContainerPort, string Protocol)
{
    /// <summary>"8080:80" or "80/udp".</summary>
    public string Text => HostPort > 0 ? $"{HostPort}:{ContainerPort}{(Protocol == "tcp" ? "" : "/" + Protocol)}" : $"{ContainerPort}/{Protocol}";

    /// <summary>A web address for a TCP port published on the host (http://localhost:8080), or null.</summary>
    public string? Address(string host) => HostPort > 0 && Protocol == "tcp" ? $"http://{host}:{HostPort}" : null;
}

/// <summary>A container in the list (docker ps -a).</summary>
public sealed record ContainerInfo
{
    public string Id { get; init; } = "";

    public string Name { get; init; } = "";

    public string Image { get; init; } = "";

    /// <summary>
    /// The image as a person reads it: its name, or – when the image of the container lost its tag (a newer build took it) and the engine
    /// answers with "sha256:…" – the short ID of 12 characters, as "docker ps" writes it.
    /// </summary>
    public string ImageName => Image.StartsWith("sha256:", StringComparison.Ordinal) ? Image[7..Math.Min(Image.Length, 19)] : Image;

    public string ImageId { get; init; } = "";

    public string Command { get; init; } = "";

    public DateTimeOffset Created { get; init; }

    public ContainerState State { get; init; }

    /// <summary>Docker's words ("Up 2 hours", "Exited (0) 3 days ago").</summary>
    public string Status { get; init; } = "";

    public IReadOnlyList<PublishedPort> Ports { get; init; } = [];

    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    public IReadOnlyList<string> Networks { get; init; } = [];

    /// <summary>The names of the volumes the container mounts.</summary>
    public IReadOnlyList<string> Volumes { get; init; } = [];

    /// <summary>The compose project this container belongs to (label com.docker.compose.project), or empty.</summary>
    public string Stack => Labels.TryGetValue("com.docker.compose.project", out var project) ? project : "";

    /// <summary>The service of the compose project (com.docker.compose.service), or empty.</summary>
    public string Service => Labels.TryGetValue("com.docker.compose.service", out var service) ? service : "";

    public string ShortId => Id.Length > 12 ? Id[..12] : Id;

    public bool IsRunning => State is ContainerState.Running or ContainerState.Restarting;

    /// <summary>"healthy", "unhealthy", "starting" from Docker's status, or empty.</summary>
    public string Health => Status.Contains("(healthy)", StringComparison.Ordinal) ? "healthy"
        : Status.Contains("(unhealthy)", StringComparison.Ordinal) ? "unhealthy"
        : Status.Contains("(health: starting)", StringComparison.Ordinal) ? "starting" : "";
}

/// <summary>Where a volume or folder appears in a container.</summary>
public sealed record ContainerMount(string Type, string Name, string Source, string Destination, bool ReadOnly);

/// <summary>A network a container is attached to, with its address there.</summary>
public sealed record ContainerNetwork(string Name, string IpAddress, string Gateway, string MacAddress);

/// <summary>Everything about one container (docker inspect).</summary>
public sealed record ContainerDetails
{
    public required ContainerInfo Info { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    public int ExitCode { get; init; }

    public string Error { get; init; } = "";

    public bool OomKilled { get; init; }

    public int RestartCount { get; init; }

    public int Pid { get; init; }

    public bool Tty { get; init; }

    public string Hostname { get; init; } = "";

    public string WorkingDirectory { get; init; } = "";

    public string User { get; init; } = "";

    public string Entrypoint { get; init; } = "";

    public string Platform { get; init; } = "";

    public RestartPolicy Restart { get; init; }

    public bool AutoRemove { get; init; }

    public bool Privileged { get; init; }

    public long MemoryLimit { get; init; }

    public double Cpus { get; init; }

    public IReadOnlyList<EnvironmentVariable> Environment { get; init; } = [];

    public IReadOnlyList<ContainerMount> Mounts { get; init; } = [];

    public IReadOnlyList<ContainerNetwork> Networks { get; init; } = [];

    /// <summary>The JSON Docker gave (the "Inspect" tab).</summary>
    public string Json { get; init; } = "";
}

/// <summary>One measurement of a running container (docker stats).</summary>
public sealed record ContainerStats
{
    public DateTimeOffset Read { get; init; }

    /// <summary>Percent of one CPU × number of CPUs (like docker stats: 200 % = two full CPUs).</summary>
    public double CpuPercent { get; init; }

    public long MemoryUsage { get; init; }

    public long MemoryLimit { get; init; }

    public long NetworkReceived { get; init; }

    public long NetworkSent { get; init; }

    public long BlockRead { get; init; }

    public long BlockWritten { get; init; }

    public int Processes { get; init; }

    public double MemoryPercent => MemoryLimit > 0 ? 100.0 * MemoryUsage / MemoryLimit : 0;
}

/// <summary>One line of a container's log; <see cref="Source"/> names where it comes from in a merged log (the service of a stack), else empty.</summary>
public sealed record LogLine(DateTimeOffset? Time, string Text, bool IsError, string Source = "");

/// <summary>An image in the list (docker images).</summary>
public sealed record ImageInfo
{
    public string Id { get; init; } = "";

    public IReadOnlyList<string> Tags { get; init; } = [];

    public IReadOnlyList<string> Digests { get; init; } = [];

    public DateTimeOffset Created { get; init; }

    public long Size { get; init; }

    /// <summary>How many containers use the image (-1: unknown).</summary>
    public int Containers { get; init; } = -1;

    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    public string ShortId => Id.StartsWith("sha256:", StringComparison.Ordinal) ? Id[7..Math.Min(Id.Length, 19)] : Id.Length > 12 ? Id[..12] : Id;

    /// <summary>No tag at all (left behind by a newer pull or build).</summary>
    public bool IsDangling => Tags.Count == 0 || Tags.All(tag => tag == "<none>:<none>");

    /// <summary>"nginx" of "nginx:1.27" (the first tag), or "&lt;none&gt;".</summary>
    public string Repository => IsDangling ? "<none>" : SplitTag(Tags[0]).Repository;

    public string Tag => IsDangling ? "<none>" : SplitTag(Tags[0]).Tag;

    /// <summary>"registry:5000/team/app:1.0" → ("registry:5000/team/app", "1.0"); no tag: "latest".</summary>
    public static (string Repository, string Tag) SplitTag(string reference)
    {
        var at = reference.IndexOf('@', StringComparison.Ordinal);
        if (at >= 0)
        {
            return (reference[..at], reference[(at + 1)..]);
        }

        var colon = reference.LastIndexOf(':');
        return colon > reference.LastIndexOf('/') && colon >= 0 ? (reference[..colon], reference[(colon + 1)..]) : (reference, "latest");
    }
}

/// <summary>A layer of an image (docker history).</summary>
public sealed record ImageLayer(string Id, DateTimeOffset Created, string CreatedBy, long Size, string Comment);

/// <summary>Everything about one image (docker inspect).</summary>
public sealed record ImageDetails
{
    public required ImageInfo Info { get; init; }

    public string Architecture { get; init; } = "";

    public string Os { get; init; } = "";

    public string Author { get; init; } = "";

    public string Command { get; init; } = "";

    public string Entrypoint { get; init; } = "";

    public string WorkingDirectory { get; init; } = "";

    public string User { get; init; } = "";

    public IReadOnlyList<string> ExposedPorts { get; init; } = [];

    public IReadOnlyList<string> Volumes { get; init; } = [];

    public IReadOnlyList<EnvironmentVariable> Environment { get; init; } = [];

    public IReadOnlyList<ImageLayer> Layers { get; init; } = [];

    public string Json { get; init; } = "";
}

/// <summary>An image found in Docker Hub (docker search).</summary>
public sealed record HubImage(string Name, string Description, int Stars, bool IsOfficial);

/// <summary>How far a pull (or push) is: per layer and in total.</summary>
public sealed record PullProgress(string Status, string? LayerId, long Current, long Total, double Overall);

/// <summary>A volume in the list (docker volume ls), with its size when Docker knows it.</summary>
public sealed record VolumeInfo
{
    public string Name { get; init; } = "";

    public string Driver { get; init; } = "local";

    public string Mountpoint { get; init; } = "";

    public DateTimeOffset? Created { get; init; }

    public string Scope { get; init; } = "local";

    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    public IReadOnlyDictionary<string, string> Options { get; init; } = new Dictionary<string, string>();

    /// <summary>-1: unknown (only "docker system df" measures it).</summary>
    public long Size { get; init; } = -1;

    /// <summary>The containers that mount the volume (names).</summary>
    public IReadOnlyList<string> UsedBy { get; init; } = [];

    public string Stack => Labels.TryGetValue("com.docker.compose.project", out var project) ? project : "";

    /// <summary>A name made of 64 hex digits: Docker made it for a container (anonymous volume).</summary>
    public bool IsAnonymous => Name.Length == 64 && Name.All(char.IsAsciiHexDigit);
}

/// <summary>What the volume form sends.</summary>
public sealed record VolumeInput(string Name, string Driver = "local", IReadOnlyList<EnvironmentVariable>? Options = null, IReadOnlyList<EnvironmentVariable>? Labels = null);

/// <summary>A network in the list (docker network ls), with its address space.</summary>
public sealed record NetworkInfo
{
    public string Id { get; init; } = "";

    public string Name { get; init; } = "";

    public string Driver { get; init; } = "";

    public string Scope { get; init; } = "";

    public DateTimeOffset? Created { get; init; }

    public bool Internal { get; init; }

    public bool Attachable { get; init; }

    public bool EnableIpv6 { get; init; }

    public string Subnet { get; init; } = "";

    public string Gateway { get; init; } = "";

    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    public IReadOnlyDictionary<string, string> Options { get; init; } = new Dictionary<string, string>();

    /// <summary>The containers in the network (names; only an inspect knows them).</summary>
    public IReadOnlyList<string> Containers { get; init; } = [];

    /// <summary>bridge, host and none come with Docker and cannot be removed.</summary>
    public bool IsBuiltIn => Name is "bridge" or "host" or "none";

    public string Stack => Labels.TryGetValue("com.docker.compose.project", out var project) ? project : "";

    public string ShortId => Id.Length > 12 ? Id[..12] : Id;
}

/// <summary>What the network form sends. Subnet and gateway only for bridge, macvlan and ipvlan; the parent interface only for macvlan and ipvlan.</summary>
public sealed record NetworkInput(
    string Name,
    string Driver = "bridge",
    string Subnet = "",
    string Gateway = "",
    string IpRange = "",
    string ParentInterface = "",
    bool Internal = false,
    bool Attachable = false,
    bool EnableIpv6 = false,
    IReadOnlyList<EnvironmentVariable>? Labels = null);

/// <summary>What the engine says about itself (docker info + docker version).</summary>
public sealed record EngineInfo
{
    public string Name { get; init; } = "";

    public string ServerVersion { get; init; } = "";

    public string ApiVersion { get; init; } = "";

    public string OperatingSystem { get; init; } = "";

    public string OsType { get; init; } = "linux";

    public string Architecture { get; init; } = "";

    public string KernelVersion { get; init; } = "";

    public int Cpus { get; init; }

    public long Memory { get; init; }

    public string StorageDriver { get; init; } = "";

    public int Containers { get; init; }

    public int ContainersRunning { get; init; }

    public int ContainersPaused { get; init; }

    public int ContainersStopped { get; init; }

    public int Images { get; init; }

    public string DockerRootDir { get; init; } = "";
}

/// <summary>What Docker keeps on disk (docker system df): bytes and how much could be removed.</summary>
public sealed record DiskUsage
{
    public long Images { get; init; }

    public long ImagesReclaimable { get; init; }

    public long Containers { get; init; }

    public long ContainersReclaimable { get; init; }

    public long Volumes { get; init; }

    public long VolumesReclaimable { get; init; }

    public long BuildCache { get; init; }

    public long BuildCacheReclaimable { get; init; }

    public IReadOnlyDictionary<string, long> VolumeSizes { get; init; } = new Dictionary<string, long>();

    public long Total => Images + Containers + Volumes + BuildCache;

    public long Reclaimable => ImagesReclaimable + ContainersReclaimable + VolumesReclaimable + BuildCacheReclaimable;
}

/// <summary>Something happened in the engine (docker events): a container started, an image was pulled …</summary>
public sealed record EngineEvent(string Type, string Action, string Id, string Name, DateTimeOffset Time, IReadOnlyDictionary<string, string> Attributes);

/// <summary>What a clean-up removed.</summary>
public sealed record PruneResult(int Count, long SpaceReclaimed);
