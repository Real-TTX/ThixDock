using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// The Docker client against a real engine (opt-in): THIXDOCK_E2E_ENGINE=npipe:////./pipe/docker_engine (or unix:///var/run/docker.sock,
/// tcp://…, ssh://user@host). Only reading calls – nothing is started, created or removed – plus a short look at the events.
/// </summary>
public sealed class EngineEndToEndTests
{
    private static readonly DockerEndpoint? Endpoint = DockerEndpoint.Parse(Environment.GetEnvironmentVariable("THIXDOCK_E2E_ENGINE"));

    [Fact]
    public async Task The_client_reads_a_real_engine()
    {
        if (Endpoint is null)
        {
            return; // opt-in
        }

        using var transport = DockerTransports.Create(Endpoint);
        using var client = new DockerClient(transport);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        Assert.True(await client.PingAsync(timeout.Token));
        var info = await client.GetInfoAsync(timeout.Token);
        Assert.NotEmpty(info.ServerVersion);
        Assert.True(info.Cpus > 0 && info.Memory > 0);

        var containers = await client.ListContainersAsync(timeout.Token);
        Assert.Equal(info.Containers, containers.Count);
        foreach (var container in containers.Take(5))
        {
            var details = await client.InspectContainerAsync(container.Id, timeout.Token);
            Assert.Equal(container.Name, details.Info.Name);
            Assert.Contains("\"Id\"", details.Json, StringComparison.Ordinal);
            var lines = new List<LogLine>();
            await client.ReadLogsAsync(container.Id, 20, details.Tty, follow: false, lines.AddRange, timeout.Token);
            Assert.True(lines.Count <= 21);
            if (container.IsRunning)
            {
                var stats = await client.GetStatsAsync(container.Id, timeout.Token);
                Assert.True(stats.MemoryLimit > 0);
            }
        }

        var images = await client.ListImagesAsync(timeout.Token);
        if (images.FirstOrDefault() is { } image)
        {
            var details = await client.InspectImageAsync(image.Id, timeout.Token);
            Assert.NotEmpty(details.Layers);
        }

        Assert.NotNull(await client.ListVolumesAsync(timeout.Token));
        Assert.Contains(await client.ListNetworksAsync(timeout.Token), network => network.Name == "bridge");
        var disk = await client.GetDiskUsageAsync(timeout.Token);
        Assert.True(disk.Total >= 0);

        using var events = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        events.CancelAfter(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.WatchEventsAsync(_ => { }, events.Token));
    }
}
