namespace ThixDock.Core.Models;

/// <summary>When Docker starts a container again by itself.</summary>
public enum RestartPolicy
{
    No = 0,
    Always = 1,
    UnlessStopped = 2,
    OnFailure = 3,
}

/// <summary>A port of the container published on the computer of the engine: host port → container port.</summary>
public sealed record PortMapping
{
    /// <summary>Empty: every address of the host (0.0.0.0); "127.0.0.1": only this computer.</summary>
    public string HostIp { get; init; } = "";

    /// <summary>0: Docker picks a free port.</summary>
    public int HostPort { get; init; }

    public int ContainerPort { get; init; }

    /// <summary>"tcp" or "udp".</summary>
    public string Protocol { get; init; } = "tcp";
}

/// <summary>A variable of the container's environment.</summary>
public sealed record EnvironmentVariable(string Name, string Value);

/// <summary>Where a volume or a folder of the host appears in the container.</summary>
public enum MountKind
{
    /// <summary>A Docker volume (created when it does not exist).</summary>
    Volume = 0,

    /// <summary>A folder of the computer the engine runs on.</summary>
    Bind = 1,
}

public sealed record MountSpec
{
    public MountKind Kind { get; init; }

    /// <summary>The name of the volume or the path of the host folder.</summary>
    public string Source { get; init; } = "";

    /// <summary>The path in the container.</summary>
    public string Target { get; init; } = "";

    public bool ReadOnly { get; init; }
}

/// <summary>Everything "Container ausführen" asks for (also kept in a <see cref="RunTemplate"/>). Checked and run by ContainerService.</summary>
public sealed record RunSpec
{
    public string Image { get; init; } = "";

    /// <summary>Empty: Docker names it.</summary>
    public string Name { get; init; } = "";

    /// <summary>The command (empty: the image's own), as a shell would split it.</summary>
    public string Command { get; init; } = "";

    /// <summary>Another entry point (empty: the image's own).</summary>
    public string Entrypoint { get; init; } = "";

    public string WorkingDirectory { get; init; } = "";

    public string User { get; init; } = "";

    public string Hostname { get; init; } = "";

    public IReadOnlyList<PortMapping> Ports { get; init; } = [];

    public IReadOnlyList<EnvironmentVariable> Environment { get; init; } = [];

    public IReadOnlyList<MountSpec> Mounts { get; init; } = [];

    /// <summary>Empty: the default network (bridge).</summary>
    public string Network { get; init; } = "";

    public RestartPolicy Restart { get; init; } = RestartPolicy.No;

    /// <summary>The container is removed when it stops (--rm).</summary>
    public bool AutoRemove { get; init; }

    /// <summary>A terminal for the container (-it): needed for shells and interactive programs.</summary>
    public bool Interactive { get; init; }

    public bool Privileged { get; init; }

    /// <summary>Memory limit in MiB (0: none).</summary>
    public int MemoryMegabytes { get; init; }

    /// <summary>CPU limit (0: none), e.g. 1.5.</summary>
    public double Cpus { get; init; }

    /// <summary>Labels (KEY=value per entry).</summary>
    public IReadOnlyList<EnvironmentVariable> Labels { get; init; } = [];

    /// <summary>Pull the image first even when it is there (the newest version of the tag).</summary>
    public bool PullAlways { get; init; }
}
