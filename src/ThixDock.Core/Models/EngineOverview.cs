using ThixDock.Core.Business;

namespace ThixDock.Core.Models;

/// <summary>
/// The numbers of the overview: the engine, its containers, images, volumes and networks. What it keeps on disk comes on its own
/// (<see cref="SystemService.GetDiskUsageAsync"/>): the engine measures it, which takes seconds on a big one.
/// </summary>
public sealed record EngineOverview(EngineInfo Info, IReadOnlyList<ContainerInfo> Containers, int Images, int Volumes, int Networks, IReadOnlyList<string> Stacks);

/// <summary>What a clean-up should remove.</summary>
public sealed record CleanupOptions(bool Containers = true, bool Images = true, bool AllUnusedImages = false, bool Networks = true, bool BuildCache = true, bool Volumes = false);

/// <summary>What a clean-up removed, per kind.</summary>
public sealed record CleanupResult(int Containers, int Images, int Networks, int Volumes, long SpaceReclaimed);
