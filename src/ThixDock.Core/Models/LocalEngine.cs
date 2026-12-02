namespace ThixDock.Core.Models;

/// <summary>
/// An engine of this computer the user added ("Lokale Engine hinzufügen"): Docker Desktop, Podman, Colima … or an own pipe or socket. It stays in
/// the list under its name even while it does not run. A setting of this device (settings.json), never synced: a pipe of Windows or a socket
/// path means nothing on another computer.
/// </summary>
public sealed record LocalEngine
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public string Name { get; init; } = "";

    /// <summary>The address as DOCKER_HOST writes it: npipe:////./pipe/dockerDesktopLinuxEngine (Windows), unix:///Users/anna/.docker/run/docker.sock.</summary>
    public string Address { get; init; } = "";
}

/// <summary>What the form of a local engine says: its name and its address (a pipe name, \\.\pipe\…, npipe://…, a socket path or unix://…).</summary>
public sealed record LocalEngineInput(string Name, string Address);

/// <summary>
/// An engine the quick add offers: found on this computer (its pipe or socket is there – it runs) or installed but not running (Docker Desktop);
/// <see cref="IsAdded"/> when it is in the list already.
/// </summary>
public sealed record LocalEngineCandidate(string Name, string Address, string Description, bool IsRunning, bool IsAdded);
