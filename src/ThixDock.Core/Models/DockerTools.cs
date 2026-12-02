namespace ThixDock.Core.Models;

/// <summary>A docker program of this computer (docker, docker compose, docker buildx): its version when it answers, else null.</summary>
public sealed record DockerTool(string Name, string? Version)
{
    public bool IsFound => Version is not null;
}

/// <summary>What the docker programs of this computer are: the client (and where it lives) with its plugins compose and buildx.</summary>
public sealed record DockerToolsStatus(DockerTool Docker, DockerTool Compose, DockerTool Buildx, string? DockerPath)
{
    public IReadOnlyList<DockerTool> All => [Docker, Compose, Buildx];

    public bool IsComplete => Docker.IsFound && Compose.IsFound && Buildx.IsFound;
}
