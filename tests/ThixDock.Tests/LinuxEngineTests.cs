using System.Net.Sockets;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// Linux, where ThixDock has no engine of its own: the sockets of the engines there, what it says without one, and the socket this user may not use
/// (after installing Docker it belongs to root and the group "docker").
/// </summary>
public sealed class LinuxEngineTests
{
    [Fact]
    public void Linux_looks_in_the_folders_of_the_user_too_and_the_Mac_as_before()
    {
        var mac = EngineService.SocketPlaces("/Users/anna", null, isLinux: false).Select(place => $"{place.Name} {place.Path.Replace('\\', '/')}").ToList();
        Assert.Equal(
        [
            "Docker Desktop /Users/anna/.docker/run/docker.sock",
            "OrbStack /Users/anna/.orbstack/run/docker.sock",
            "Colima /Users/anna/.colima/default/docker.sock",
            "Rancher Desktop /Users/anna/.rd/docker.sock",
            "Podman /Users/anna/.local/share/containers/podman/machine/podman.sock",
            "Docker-Engine /var/run/docker.sock",
        ], mac);

        // without root rights first: whoever set it up wants it; a socket Docker Desktop left behind never comes before the service of the system
        var linux = EngineService.SocketPlaces("/home/anna", "/run/user/1000", isLinux: true).Select(place => $"{place.Name} {place.Path.Replace('\\', '/')}").ToList();
        Assert.Equal(
        [
            "Docker ohne Root-Rechte /run/user/1000/docker.sock",
            "Docker-Engine /var/run/docker.sock",
            "Docker Desktop /home/anna/.docker/desktop/docker.sock",
            "Podman /run/user/1000/podman/podman.sock",
        ], linux.Skip(5));

        Assert.DoesNotContain(EngineService.SocketPlaces("/home/anna", null, isLinux: true), place => place.Path.Contains("podman.sock") && !place.Path.Contains("machine"));
    }

    [Fact]
    public async Task Without_an_engine_ThixDock_names_a_way_Linux_has()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // Windows and macOS have the ThixDock engine
        }

        using var data = new TestData();
        EngineService.UseDemo(demoOnly: false);

        var exception = await Assert.ThrowsAsync<BusinessException>(() => EngineService.UseAsync(client => client.GetInfoAsync(CancellationToken.None)));

        Assert.Equal("Keine Docker-Engine gefunden. Installiere Docker oder verbinde dich mit einem anderen Computer.", exception.Message);
    }

    [Fact]
    public async Task A_socket_this_user_may_not_use_says_so_instead_of_out_of_reach()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return; // root may use every socket
        }

        using var data = new TestData();
        var path = Path.Combine(Path.GetTempPath(), $"thixdock-{Guid.NewGuid():N}"[..20] + ".sock"); // a socket's path is at most 104 characters on a Mac
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(path));
        socket.Listen();
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.None);

            var exception = await Assert.ThrowsAsync<BusinessException>(() => EngineService.ProbeAsync(new DockerEndpoint(EndpointKind.UnixSocket, path), CancellationToken.None));

            Assert.StartsWith("Dein Benutzer darf", exception.Message);
            Assert.Equal(OperatingSystem.IsLinux(), exception.Message.Contains("sudo usermod -aG docker $USER"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>The real engines of a Linux, only on request: THIXDOCK_LIVE_STATUS = a part of what ThixDock has to say about the first one it finds.</summary>
    [Fact]
    public async Task On_request_the_first_engine_of_this_computer_says_what_is_expected()
    {
        if (Environment.GetEnvironmentVariable("THIXDOCK_LIVE_STATUS") is not { Length: > 0 } expected)
        {
            return;
        }

        using var data = new TestData();
        EngineService.UseDemo(demoOnly: false);
        EngineService.DetectForTests = null;

        await EngineService.ConnectOnceAsync();

        Assert.Contains(expected, $"{EngineService.Status.Target?.Name} ({EngineService.Status.Target?.Endpoint.Address}): {EngineService.Status.Message}");
    }
}
