using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;

namespace ThixDock.Core.Models;

/// <summary>What changed of ThixDock's own data: the kind, the row (null: many), and whether it came from the cloud.</summary>
public sealed record DataChange(EntityKind Kind, Guid? Id, bool IsRemote = false);
