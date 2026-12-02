using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Infrastructure;

namespace ThixDock.Core.Models;

/// <summary>A stack of the list: a compose project of the engine and/or a stack kept in ThixDock, with its containers.</summary>
public sealed record StackOverview(string Name, StackDefinition? Definition, IReadOnlyList<ContainerInfo> Containers)
{
    public int Running => Containers.Count(container => container.IsRunning);

    public IReadOnlyList<string> Services => Containers.Select(container => container.Service).Where(service => service.Length > 0).Distinct().Order().ToList();

    public bool IsDeployed => Containers.Count > 0;
}
