using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The numbers of the overview: the engine, its containers, images, volumes and networks. What it keeps on disk comes on its own
/// (<see cref="SystemService.GetDiskUsageAsync"/>): the engine measures it, which takes seconds on a big one.
/// </summary>
public sealed record EngineOverview(EngineInfo Info, IReadOnlyList<ContainerInfo> Containers, int Images, int Volumes, int Networks, IReadOnlyList<string> Stacks);

/// <summary>What a clean-up should remove.</summary>
public sealed record CleanupOptions(bool Containers = true, bool Images = true, bool AllUnusedImages = false, bool Networks = true, bool BuildCache = true, bool Volumes = false);

/// <summary>What a clean-up removed, per kind.</summary>
public sealed record CleanupResult(int Containers, int Images, int Networks, int Volumes, long SpaceReclaimed);

/// <summary>The engine as a whole: the overview, the disk usage and the clean-up of everything (docker system prune).</summary>
public static class SystemService
{
    public static async Task<EngineOverview> GetOverviewAsync(CancellationToken cancellationToken = default)
    {
        // the five answers at the same time: each is quick, one after the other they add up on a big engine
        var info = EngineService.UseAsync(client => client.GetInfoAsync(cancellationToken), cancellationToken);
        var containers = EngineService.UseAsync(client => client.ListContainersAsync(cancellationToken), cancellationToken);
        var images = EngineService.UseAsync(client => client.ListImagesAsync(cancellationToken), cancellationToken);
        var volumes = EngineService.UseAsync(client => client.ListVolumesAsync(cancellationToken), cancellationToken);
        var networks = EngineService.UseAsync(client => client.ListNetworksAsync(cancellationToken), cancellationToken);
        await Task.WhenAll(info, containers, images, volumes, networks);
        var stacks = containers.Result.Select(container => container.Stack).Where(stack => stack.Length > 0).Distinct().Order(StringComparer.OrdinalIgnoreCase).ToList();
        return new EngineOverview(info.Result, containers.Result, images.Result.Count, volumes.Result.Count, networks.Result.Count, stacks);
    }

    public static Task<DiskUsage> GetDiskUsageAsync(CancellationToken cancellationToken = default) =>
        EngineService.UseAsync(client => client.GetDiskUsageAsync(cancellationToken), cancellationToken);

    /// <summary>Removes what nobody uses, kind by kind as chosen (volumes only when asked: their data is gone).</summary>
    public static async Task<CleanupResult> CleanUpAsync(CleanupOptions options, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        if (!options.Containers && !options.Images && !options.Networks && !options.BuildCache && !options.Volumes)
        {
            throw new BusinessException("Bitte mindestens eine Art wählen.");
        }

        var containers = options.Containers ? await ContainerService.PruneAsync(cancellationToken) : new PruneResult(0, 0);
        var networks = options.Networks ? await NetworkService.PruneAsync(cancellationToken) : new PruneResult(0, 0);
        var volumes = options.Volumes ? await VolumeService.PruneAsync(allUnused: true, cancellationToken) : new PruneResult(0, 0);
        var images = options.Images ? await ImageService.PruneAsync(options.AllUnusedImages, cancellationToken) : new PruneResult(0, 0);
        var cache = options.BuildCache ? await EngineService.UseAsync(client => client.PruneBuildCacheAsync(cancellationToken), cancellationToken) : new PruneResult(0, 0);
        return new CleanupResult(containers.Count, images.Count, networks.Count, volumes.Count,
            containers.SpaceReclaimed + images.SpaceReclaimed + volumes.SpaceReclaimed + cache.SpaceReclaimed);
    }
}
