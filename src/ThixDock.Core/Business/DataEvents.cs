using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>What changed of ThixDock's own data: the kind, the row (null: many), and whether it came from the cloud.</summary>
public sealed record DataChange(EntityKind Kind, Guid? Id, bool IsRemote = false);

/// <summary>
/// One event for every change of ThixDock's own data (by the business layer here or by the sync from the cloud): the pages refresh what they show.
/// Raised on any thread; the UI posts to its thread.
/// </summary>
public static class DataEvents
{
    public static event EventHandler<DataChange>? Changed;

    internal static void Raise(EntityKind kind, Guid? id = null, bool isRemote = false) => Changed?.Invoke(null, new DataChange(kind, id, isRemote));
}

/// <summary>
/// What happens in the engine: an event of "docker events" (a container started, an image was pulled …), or the engine itself changed
/// (another one chosen, it came up or went away). The pages of containers, images, volumes and networks refresh on it.
/// </summary>
public static class EngineEvents
{
    /// <summary>An event of the engine (any thread).</summary>
    public static event EventHandler<EngineEvent>? Happened;

    internal static void Raise(EngineEvent engineEvent)
    {
        if (ChangesNothingShown(engineEvent))
        {
            return;
        }

        Happened?.Invoke(null, engineEvent);
    }

    /// <summary>
    /// Events of a container's own processes and streams: exec_create / exec_start / exec_die (every health check runs one – an engine
    /// with many containers sends ten a second –, and every terminal), attach, detach, resize, top, copying files in or out. They change no
    /// list, state or number ThixDock shows; passed on, they would make every page reload all the time.
    /// </summary>
    internal static bool ChangesNothingShown(EngineEvent engineEvent) =>
        engineEvent.Type == "container"
        && (engineEvent.Action.StartsWith("exec_", StringComparison.Ordinal)
            || engineEvent.Action is "attach" or "detach" or "resize" or "top" or "archive-path" or "extract-to-dir" or "export");
}
