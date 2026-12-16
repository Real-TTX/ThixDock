using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>The merged log of a whole stack (docker compose logs -f): every container's log, ordered by time, each line with its service.</summary>
public static partial class StackService
{
    /// <summary>How long a line waits for the lines of the other containers before it is shown, so they come in the order of their times.</summary>
    internal static readonly TimeSpan MergeWindow = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The logs of all containers of the stack <paramref name="name"/> merged by their times; every line carries its service in
    /// <see cref="LogLine.Source"/> ("web", or "web-2" for a second replica). First the last lines of the settings of each container, in the order
    /// of their times; with <paramref name="follow"/> then every new line of the running ones, and a container that starts meanwhile (a new
    /// replica, one that restarts, one that was paused) joins with what it writes from then on – until the token ends it. Without <paramref name="follow"/> it ends
    /// when every log is read. A container that goes meanwhile simply ends its part.
    /// </summary>
    public static async Task ReadLogsAsync(string name, bool follow, Action<IReadOnlyList<LogLine>> onLines, CancellationToken cancellationToken = default)
    {
        var containers = (await ContainerService.ListAsync(cancellationToken)).Where(container => container.Stack == name).ToList();
        if (containers.Count == 0)
        {
            throw new BusinessException(F("Der Stack „{0}“ hat keine Container in dieser Engine.", "The stack “{0}” has no containers in this engine.", name));
        }

        using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var log = new MergedLog(name, onLines);
        foreach (var container in containers)
        {
            log.Attach(container, containers, follow && container.IsRunning, since: null, initial: true, reading.Token);
        }

        void OnEvent(object? sender, EngineEvent engineEvent)
        {
            // a paused container was read once (its last lines): unpaused, it joins again like one that starts; a restart too
            if (engineEvent.Type == "container" && engineEvent.Action is "start" or "unpause" or "restart")
            {
                _ = log.AttachStartedAsync(engineEvent.Id, reading.Token);
            }
        }

        if (follow)
        {
            EngineEvents.Happened += OnEvent;
        }

        try
        {
            await log.RunAsync(follow, reading.Token);
        }
        finally
        {
            EngineEvents.Happened -= OnEvent;
            await reading.CancelAsync();
        }
    }

    /// <summary>
    /// The name a container's lines carry: its service, with the replica number when the service has more than one container ("web-2"), else
    /// the container's name.
    /// </summary>
    internal static string SourceOf(ContainerInfo container, IReadOnlyCollection<ContainerInfo> stack)
    {
        if (container.Service.Length == 0)
        {
            return container.Name;
        }

        var number = container.Labels.TryGetValue("com.docker.compose.container-number", out var value) ? value : "";
        var replicas = stack.Count(other => other.Service == container.Service);
        return number.Length > 0 && (replicas > 1 || number != "1") ? $"{container.Service}-{number}" : container.Service;
    }

    /// <summary>The readers of one merged log: what came in and is not shown yet, and which container is read right now.</summary>
    private sealed class MergedLog(string stack, Action<IReadOnlyList<LogLine>> onLines)
    {
        private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(400);
        private static readonly TimeSpan HistoryLimit = TimeSpan.FromSeconds(2);

        private readonly object _gate = new();
        private readonly List<Pending> _pending = [];
        private readonly Dictionary<string, DateTimeOffset?> _lastTimes = [];
        private readonly HashSet<string> _reading = [];
        private readonly Dictionary<string, string> _sources = [];

        // the containers read from the start that have not sent their last lines yet (nor ended)
        private readonly HashSet<string> _initialWaiting = [];
        private long _order;
        private int _initialOpen;
        private long _lastArrival = Environment.TickCount64;

        /// <summary>Reads the log of a container (unless it is read already) in the background.</summary>
        public void Attach(ContainerInfo container, IReadOnlyCollection<ContainerInfo> stackContainers, bool follow, DateTimeOffset? since, bool initial,
            CancellationToken cancellationToken)
        {
            string source;
            lock (_gate)
            {
                if (!_reading.Add(container.Id))
                {
                    return;
                }

                _lastTimes.TryAdd(container.Id, null);
                if (initial)
                {
                    _initialOpen++;
                    _initialWaiting.Add(container.Id);
                }

                // a container keeps its name in the log when it starts again, even if replicas came meanwhile
                source = _sources.TryGetValue(container.Id, out var known) ? known : _sources[container.Id] = SourceOf(container, stackContainers);
            }

            _ = Task.Run(() => ReadAsync(container, source, follow, since, initial, cancellationToken), CancellationToken.None);
        }

        /// <summary>A container started: when it belongs to the stack it joins with what it writes from now on (a new one with its last lines).</summary>
        public async Task AttachStartedAsync(string id, CancellationToken cancellationToken)
        {
            try
            {
                var containers = (await ContainerService.ListAsync(cancellationToken)).Where(container => container.Stack == stack).ToList();
                var started = containers.FirstOrDefault(container => container.Id == id || (id.Length >= 12 && container.Id.StartsWith(id, StringComparison.Ordinal)));
                if (started is null)
                {
                    return;
                }

                // the reading of its last run ends when it stopped: wait a moment for that before reading again
                for (var round = 0; round < 20 && IsReading(started.Id); round++)
                {
                    await Task.Delay(100, cancellationToken);
                }

                DateTimeOffset? since;
                lock (_gate)
                {
                    // after its last line shown; a container without lines yet (or a new one) with its last lines
                    since = _lastTimes.GetValueOrDefault(started.Id)?.AddTicks(1);
                }

                Attach(started, containers, follow: true, since, initial: false, cancellationToken);
            }
            catch (Exception exception) when (exception is BusinessException or OperationCanceledException)
            {
                // the engine is gone or the log was closed: nothing joins
            }
        }

        /// <summary>Shows what came in, in the order of the times, until the token ends it (or, without following, every log is read).</summary>
        public async Task RunAsync(bool follow, CancellationToken cancellationToken)
        {
            var begun = Environment.TickCount64;
            var history = true;
            while (true)
            {
                try
                {
                    await Task.Delay(history ? 50 : 150, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (history)
                {
                    // the last lines of every container first, all in one order: until each has sent them – a log that is followed never ends,
                    // so there until every container has answered (or ended) and then nothing came for a moment (or it takes too long)
                    lock (_gate)
                    {
                        var now = Environment.TickCount64;
                        var waiting = _initialWaiting.Count > 0 || now - _lastArrival <= Quiet.TotalMilliseconds;
                        if (_initialOpen > 0 && (!follow || (waiting && now - begun < HistoryLimit.TotalMilliseconds)))
                        {
                            continue;
                        }
                    }

                    history = false;
                    Flush(all: true);
                    continue;
                }

                bool done;
                lock (_gate)
                {
                    done = _reading.Count == 0;
                }

                Flush(all: !follow && done);
                if (!follow && done)
                {
                    return;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        private bool IsReading(string id)
        {
            lock (_gate)
            {
                return _reading.Contains(id);
            }
        }

        private async Task ReadAsync(ContainerInfo container, string source, bool follow, DateTimeOffset? since, bool initial, CancellationToken cancellationToken)
        {
            try
            {
                await ContainerService.ReadLogsAsync(container.Id, follow, lines => Add(container.Id, source, lines, initial), tail: since is null ? null : 0,
                    cancellationToken: cancellationToken, since: since);
            }
            catch (Exception exception) when (exception is BusinessException or OperationCanceledException)
            {
                // removed meanwhile, or the log was closed
            }
            finally
            {
                lock (_gate)
                {
                    _reading.Remove(container.Id);
                    if (initial)
                    {
                        _initialOpen--;
                        _initialWaiting.Remove(container.Id);
                    }
                }
            }
        }

        private void Add(string id, string source, IReadOnlyList<LogLine> lines, bool initial)
        {
            lock (_gate)
            {
                if (initial)
                {
                    _initialWaiting.Remove(id);
                }

                var now = Environment.TickCount64;
                foreach (var line in lines)
                {
                    _pending.Add(new Pending(line with { Source = source }, _order++, now));
                    if (line.Time is { } time && (_lastTimes.GetValueOrDefault(id) is not { } last || time > last))
                    {
                        _lastTimes[id] = time;
                    }
                }

                _lastArrival = now;
            }
        }

        /// <summary>Shows the lines that waited long enough for the others (<paramref name="all"/>: every line), in the order of their times.</summary>
        private void Flush(bool all)
        {
            List<LogLine> lines;
            lock (_gate)
            {
                var ready = Environment.TickCount64 - (long)MergeWindow.TotalMilliseconds;
                var due = all ? _pending.ToList() : _pending.Where(pending => pending.Arrived <= ready).ToList();
                if (due.Count == 0)
                {
                    return;
                }

                _pending.RemoveAll(pending => all || pending.Arrived <= ready);
                lines = due.OrderBy(pending => pending.Line.Time ?? DateTimeOffset.MinValue).ThenBy(pending => pending.Order).Select(pending => pending.Line).ToList();
            }

            onLines(lines);
        }

        private sealed record Pending(LogLine Line, long Order, long Arrived);
    }
}
