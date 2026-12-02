using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// The engines of this PC behind named pipes (Windows): Docker Desktop through its own pipe, the ThixDock engine never a second time as
/// "Docker-Engine" when it serves docker_engine itself, a Docker service of its own on docker_engine, Podman machines.
/// </summary>
public sealed class LocalEngineTests
{
    [Fact]
    public void Docker_Desktop_is_reached_through_its_own_pipe_and_listed_once()
    {
        var targets = EngineService.PipeTargets(Pipes("docker_engine", "dockerDesktopLinuxEngine", "dockerDesktopWindowsEngine", "dockerBackendApiServer"), publishedByThixDock: null);

        var desktop = Assert.Single(targets);
        Assert.Equal("Docker Desktop", desktop.Name);
        Assert.Equal(EngineSource.Local, desktop.Source);
        Assert.Equal(new DockerEndpoint(EndpointKind.NamedPipe, "dockerDesktopLinuxEngine"), desktop.Endpoint);
        Assert.Equal("npipe:////./pipe/dockerDesktopLinuxEngine", desktop.Endpoint.Text);
    }

    [Fact]
    public void Docker_Desktop_started_after_the_ThixDock_engine_took_docker_engine_is_still_Docker_Desktop()
    {
        var targets = EngineService.PipeTargets(Pipes("docker_engine", "dockerDesktopLinuxEngine"), publishedByThixDock: "docker_engine");

        Assert.Equal(["npipe:////./pipe/dockerDesktopLinuxEngine"], targets.Select(target => target.Endpoint.Text));
    }

    [Fact]
    public void The_pipe_of_the_ThixDock_engine_is_no_engine_of_its_own()
    {
        Assert.Empty(EngineService.PipeTargets(Pipes("docker_engine"), publishedByThixDock: "docker_engine"));
    }

    [Fact]
    public void A_Docker_service_of_its_own_on_docker_engine_is_listed()
    {
        var engine = Assert.Single(EngineService.PipeTargets(Pipes("docker_engine"), publishedByThixDock: null));

        Assert.Equal("Docker-Engine", engine.Name);
        Assert.Equal(new DockerEndpoint(EndpointKind.NamedPipe, "docker_engine"), engine.Endpoint);
    }

    [Fact]
    public void Podman_machines_are_listed_beside_Docker_Desktop()
    {
        var targets = EngineService.PipeTargets(Pipes("podman-machine-default", "dockerDesktopLinuxEngine", "docker_engine"), publishedByThixDock: null);

        Assert.Equal(["Docker Desktop", "Podman"], targets.Select(target => target.Name));
        Assert.Equal("podman-machine-default", targets[1].Endpoint.Address);
    }

    [Fact]
    public void No_pipes_no_engines()
    {
        Assert.Empty(EngineService.PipeTargets(Pipes(), publishedByThixDock: null));
    }

    private static HashSet<string> Pipes(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);
}
