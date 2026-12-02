using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Infrastructure;

namespace ThixDock.Core.Models;

/// <summary>Where an engine of the list comes from.</summary>
public enum EngineSource
{
    /// <summary>An engine of this computer: one ThixDock found (Docker Desktop, a Docker service, Colima, OrbStack, Podman, DOCKER_HOST) or one the user added.</summary>
    Local,

    /// <summary>ThixDock's own engine (Windows: a WSL distribution; macOS: a Colima machine).</summary>
    ThixEngine,

    /// <summary>A saved connection to another computer.</summary>
    Connection,

    /// <summary>The engine in memory of the pictures and the tests.</summary>
    Demo,
}

/// <summary>What the chosen engine does right now.</summary>
public enum EngineState
{
    Unknown,
    Connecting,
    Running,
    Unreachable,

    /// <summary>The ThixDock engine is not set up yet (or no engine was found at all).</summary>
    NotSetUp,

    /// <summary>The ThixDock engine is set up but stopped.</summary>
    Stopped,
}

/// <summary>An engine of the list: its key (kept in the settings), its name, where it comes from and how to reach it.</summary>
/// <param name="LocalEngineId">An engine of this computer the user added (<see cref="LocalEngineService"/>): it can be changed and removed.</param>
public sealed record EngineTarget(string Key, string Name, string Description, EngineSource Source, DockerEndpoint Endpoint, Guid? ConnectionId = null, bool IsReadOnly = false,
    Guid? LocalEngineId = null)
{
    public bool IsRemote => Source == EngineSource.Connection;
}

/// <summary>The state of the chosen engine with what it said about itself.</summary>
public sealed record EngineStatus(EngineTarget? Target, EngineState State, string Message, EngineInfo? Info = null)
{
    public bool IsRunning => State == EngineState.Running;
}
