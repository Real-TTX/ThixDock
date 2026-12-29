using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The engines ThixDock can show and the one it shows: the engines of this computer it finds (named pipes on Windows, sockets on macOS, DOCKER_HOST),
/// the ThixDock engine, and the saved connections. One background loop keeps the chosen one connected: it asks for its info, then listens to its
/// events (they go to <see cref="EngineEvents"/>, the pages refresh), and when the engine goes away it says so and tries again (at once after
/// <see cref="Kick"/>). Every call of the business layer to the engine goes through <see cref="UseAsync{T}"/>: it turns the failures into
/// German messages.
/// </summary>
public static class EngineService
{
    public const string ThixEngineKey = "thixdock";
    public const string DemoKey = "demo";
    public const string DemoVariable = "THIXDOCK_DEMO";

    private static readonly object Gate = new();
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private static EngineStatus _status = new(null, EngineState.Unknown, T("Suche Engine …", "Looking for an engine …"));
    private static CancellationTokenSource? _stop;
    private static CancellationTokenSource _kick = new();
    private static Task? _loop;
    private static DockerClient? _client;
    private static string? _clientKey;
    private static bool _demoOnly;
    private static bool _demoListed = Environment.GetEnvironmentVariable(DemoVariable) == "1";
    private static (DateTime Read, List<EngineTarget> Targets) _localCache = (DateTime.MinValue, []);

    /// <summary>Raised when <see cref="Status"/> changes (any thread).</summary>
    public static event EventHandler<EngineStatus>? StatusChanged;

    public static EngineStatus Status => _status;

    /// <summary>The engines to choose from: this computer's, the ThixDock engine, the saved connections (the demo in tests and pictures).</summary>
    public static IReadOnlyList<EngineTarget> Targets()
    {
        if (_demoOnly)
        {
            return [DemoTarget, .. LocalTargets(), .. ConnectionTargets()];
        }

        var targets = new List<EngineTarget>();
        if (ThixEngineService.IsSupported)
        {
            targets.Add(ThixEngineTarget);
        }

        targets.AddRange(LocalTargets());
        targets.AddRange(ConnectionTargets());
        if (_demoListed)
        {
            targets.Add(DemoTarget);
        }

        return targets;
    }

    /// <summary>The engine shown: the one chosen in the settings when it is still there, else the ThixDock engine when it is set up, else the first local one.</summary>
    public static EngineTarget? Current
    {
        get
        {
            var targets = Targets();
            var chosen = SettingsService.Get().SelectedEngine;
            var found = DetectedLocal();
            return targets.FirstOrDefault(target => target.Key == chosen && !IsServedByThixEngine(target))
                   ?? (targets.Any(target => target.Source == EngineSource.ThixEngine) && ThixEngineService.IsInstalled
                       ? targets.FirstOrDefault(target => target.Source == EngineSource.ThixEngine)
                       : null)
                   // an added engine that does not run is no fallback: a found one (in the order of the list – the demo first where it is)
                   ?? targets.FirstOrDefault(target => target.Source == EngineSource.Demo
                                                       || (target.Source == EngineSource.Local && !IsServedByThixEngine(target)
                                                           && found.Any(other => SameEndpoint(other.Endpoint, target.Endpoint))))
                   ?? targets.FirstOrDefault(target => target.Source == EngineSource.Local && !IsServedByThixEngine(target))
                   ?? targets.FirstOrDefault();
        }
    }

    public static EngineTarget ThixEngineTarget => new(ThixEngineKey, T("ThixDock-Engine", "ThixDock engine"),
        OperatingSystem.IsWindows() ? T("Eigene Engine in WSL 2 auf diesem PC", "Own engine in WSL 2 on this PC") : T("Eigene Engine in einer virtuellen Maschine (Colima) auf diesem Mac", "Own engine in a virtual machine (Colima) on this Mac"),
        EngineSource.ThixEngine, ThixEngineService.Endpoint);

    public static EngineTarget DemoTarget => new(DemoKey, "Demo", T("Eine Engine im Speicher mit Beispielen", "An engine in memory with examples"), EngineSource.Demo, new DockerEndpoint(EndpointKind.Demo, "demo"));

    /// <summary>Shows another engine (remembered in the settings; the loop connects to it at once).</summary>
    public static void Select(string key)
    {
        if (Targets().All(target => target.Key != key))
        {
            throw new BusinessException(T("Diese Engine gibt es nicht mehr.", "This engine no longer exists."));
        }

        SettingsService.Remember(settings => settings with { SelectedEngine = key });
        Kick();
    }

    /// <summary>Starts the background loop (app start).</summary>
    public static void Start()
    {
        lock (Gate)
        {
            if (_loop is { IsCompleted: false })
            {
                return;
            }

            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            _loop = Task.Run(() => RunAsync(token), token);
        }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            _stop?.Cancel();
            _stop = null;
            _kick.Cancel();
        }

        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
        }

        _loop = null;
        lock (Gate)
        {
            _client?.Dispose();
            _client = null;
            _clientKey = null;
        }
    }

    /// <summary>Connect again now (another engine chosen, the ThixDock engine started, the network is back).</summary>
    public static void Kick()
    {
        lock (Gate)
        {
            _kick.Cancel();
        }
    }

    /// <summary>
    /// Runs a call on the chosen engine. An engine that does not answer becomes "Die Engine … ist nicht erreichbar"; an error of the engine keeps its
    /// own words; the token of the caller ends the call quietly (OperationCanceledException).
    /// </summary>
    internal static async Task<T> UseAsync<T>(Func<DockerClient, Task<T>> call, CancellationToken cancellationToken = default)
    {
        var target = Current ?? throw new BusinessException(ThixEngineService.IsSupported
            ? CoreLanguage.T("Es ist keine Docker-Engine eingerichtet. Richte die ThixDock-Engine ein oder verbinde dich mit einer Engine.", "No Docker engine is set up. Set up the ThixDock engine or connect to an engine.")
            : NoEngineMessage);
        if (IsStoppedThixEngine(target))
        {
            // asking it would start the WSL distribution again (and fail, without dockerd)
            throw new BusinessException(StoppedMessage);
        }

        DockerClient client;
        try
        {
            client = ClientFor(target);
        }
        catch (CryptographicException exception)
        {
            throw new BusinessException(CertificateMessage(target.Name, exception));
        }

        try
        {
            return await call(client);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DockerApiException exception)
        {
            throw new BusinessException(DockerMessages.Translate(exception));
        }
        catch (JsonException exception)
        {
            Log.Warning($"Engine {target.Key}: {exception.GetType().Name}: {exception.Message}");
            throw new BusinessException(NoDockerMessage(target.Name));
        }
        catch (Exception exception) when (IsUnreachable(exception))
        {
            Log.Warning($"Engine {target.Key}: {exception.GetType().Name}: {exception.Message}");
            Kick();
            throw new BusinessException(IsAccessDenied(exception) ? AccessDeniedMessage : UnreachableMessage(target, client.TransportError));
        }
    }

    internal static Task UseAsync(Func<DockerClient, Task> call, CancellationToken cancellationToken = default) =>
        UseAsync(async client =>
        {
            await call(client);
            return true;
        }, cancellationToken);

    /// <summary>Tries an engine that is not chosen (the test of a connection form): its info, or a BusinessException with the reason.</summary>
    /// <summary>Tries an engine of the list without choosing it ("Testen"): what it says about itself.</summary>
    public static Task<EngineInfo> TestAsync(string key, CancellationToken cancellationToken = default)
    {
        var target = Targets().FirstOrDefault(candidate => candidate.Key == key) ?? throw new BusinessException(T("Diese Engine gibt es nicht mehr.", "This engine no longer exists."));
        if (target.Source == EngineSource.Connection)
        {
            AccessPolicy.EnsureRemoteEnginesAllowed();
        }

        if (IsStoppedThixEngine(target))
        {
            // asking it would start the WSL distribution again (and fail, without dockerd)
            throw new BusinessException(ThixEngineService.IsInstalled ? StoppedMessage : T("Die ThixDock-Engine ist noch nicht eingerichtet.", "The ThixDock engine is not set up yet."));
        }

        if (IsServedByThixEngine(target))
        {
            throw new BusinessException(ServedByThixEngineMessage);
        }

        return ProbeAsync(target.Endpoint, cancellationToken);
    }

    internal static async Task<EngineInfo> ProbeAsync(DockerEndpoint endpoint, CancellationToken cancellationToken)
    {
        IDockerTransport transport;
        try
        {
            transport = DockerTransports.Create(endpoint, MatDockService.KeyOf);
        }
        catch (CryptographicException exception)
        {
            throw new BusinessException(CertificateMessage(endpoint.Text, exception));
        }

        using (transport)
        using (var client = new DockerClient(transport))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                return await client.GetInfoAsync(timeout.Token);
            }
            catch (DockerApiException exception)
            {
                throw new BusinessException(DockerMessages.Translate(exception));
            }
            catch (JsonException)
            {
                throw new BusinessException(NoDockerMessage(endpoint.Text));
            }
            catch (Exception exception) when (IsUnreachable(exception) || exception is CryptographicException)
            {
                if (IsAccessDenied(exception))
                {
                    throw new BusinessException(AccessDeniedMessage);
                }

                var reason = client.TransportError ?? exception.InnerException?.Message ?? exception.Message;
                throw new BusinessException(F("Keine Antwort von {0}: {1}", "No answer from {0}: {1}", endpoint.Text, reason));
            }
        }
    }

    // ---- Tests and pictures ----------------------------------------------------------------------------------------

    /// <summary>Tests, the self test and the pictures: only the demo engine (fresh) and the saved connections; null back to normal.</summary>
    internal static void UseDemo(bool demoOnly)
    {
        if (demoOnly)
        {
            DemoEngine.Restart(); // before Stop drops the client: work of the test before that still asks would connect to the old one again
        }

        Stop();
        _demoOnly = demoOnly;
        _status = new EngineStatus(null, EngineState.Unknown, T("Suche Engine …", "Looking for an engine …"));
    }

    /// <summary>The demo in the list of a development build (THIXDOCK_DEMO=1).</summary>
    public static bool IsDemoListed => _demoListed || _demoOnly;

    /// <summary>One connection round without the loop (tests): the status is set as the loop would set it.</summary>
    internal static async Task ConnectOnceAsync(CancellationToken cancellationToken = default)
    {
        var target = Current;
        if (target is null)
        {
            SetStatus(new EngineStatus(null, EngineState.NotSetUp, T("Keine Docker-Engine gefunden.", "No Docker engine found.")));
            return;
        }

        if (IsStoppedThixEngine(target))
        {
            SetStatus(new EngineStatus(target, EngineState.Stopped, StoppedMessage));
            return;
        }

        DockerClient? client = null;
        try
        {
            client = ClientFor(target);
            var info = await client.GetInfoAsync(cancellationToken);
            SetStatus(new EngineStatus(target, EngineState.Running, RunningMessage(info), info));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Log.Warning($"Engine {target.Key}: {exception.GetType().Name}: {exception.Message}");
            SetStatus(FailedStatus(target, client?.TransportError, exception));
        }
    }

    // ---- The loop ----------------------------------------------------------------------------------------------------

    private static async Task RunAsync(CancellationToken stopToken)
    {
        while (!stopToken.IsCancellationRequested)
        {
            CancellationToken kickToken;
            lock (Gate)
            {
                if (_kick.IsCancellationRequested)
                {
                    _kick.Dispose();
                    _kick = new CancellationTokenSource();
                }

                kickToken = _kick.Token;
            }

            using var round = CancellationTokenSource.CreateLinkedTokenSource(stopToken, kickToken);
            EngineTarget? target = null;
            DockerClient? client = null;
            try
            {
                target = Current;
                if (target is null)
                {
                    SetStatus(new EngineStatus(null, EngineState.NotSetUp, NoEngineMessage));
                    await Task.Delay(TimeSpan.FromSeconds(15), round.Token);
                    continue;
                }

                if (target.Source == EngineSource.ThixEngine && !ThixEngineService.IsInstalled)
                {
                    SetStatus(new EngineStatus(target, EngineState.NotSetUp, T("Die ThixDock-Engine ist noch nicht eingerichtet.", "The ThixDock engine is not set up yet.")));
                    await Task.Delay(TimeSpan.FromSeconds(15), round.Token);
                    continue;
                }

                if (IsStoppedThixEngine(target))
                {
                    // connecting would boot the distribution again: wait until the engine starts (StartAsync kicks) or another engine is chosen
                    SetStatus(new EngineStatus(target, EngineState.Stopped, StoppedMessage));
                    await Task.Delay(TimeSpan.FromSeconds(15), round.Token);
                    continue;
                }

                if (_status.Target?.Key != target.Key || _status.State != EngineState.Running)
                {
                    SetStatus(new EngineStatus(target, EngineState.Connecting, F("Verbinde mit {0} …", "Connecting to {0} …", target.Name), _status.Target?.Key == target.Key ? _status.Info : null));
                }

                var connected = ClientFor(target);
                client = connected;
                EngineTarget shown = target;
                var info = await connected.GetInfoAsync(round.Token);
                SetStatus(new EngineStatus(target, EngineState.Running, RunningMessage(info), info));
                await connected.WatchEventsAsync(engineEvent =>
                {
                    EngineEvents.Raise(engineEvent);
                    if (engineEvent.Type == "container" && engineEvent.Action is "start" or "die" or "destroy" or "create" or "pause" or "unpause")
                    {
                        RefreshInfoSoon(connected, shown, round.Token);
                    }
                }, round.Token);

                // the stream of events ended: the engine went away
                throw new IOException("The engine closed the event stream.");
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (kickToken.IsCancellationRequested)
            {
                // another engine or a new attempt: next round at once
            }
            catch (Exception exception)
            {
                // every other failure (an answer that is no JSON, certificate files that cannot be read, a client another thread disposed …):
                // the loop says so and tries again – it must not end before ThixDock does, nothing would start it again
                if (stopToken.IsCancellationRequested)
                {
                    return;
                }

                Log.Warning($"Engine {target?.Key}: {exception.GetType().Name}: {exception.Message}");
                SetStatus(FailedStatus(target, client?.TransportError, exception));
                try
                {
                    await Task.Delay(RetryDelay, round.Token);
                }
                catch (OperationCanceledException) when (!stopToken.IsCancellationRequested)
                {
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>What the loop (and a single round) shows after a failed attempt.</summary>
    private static EngineStatus FailedStatus(EngineTarget? target, string? transportError, Exception exception)
    {
        if (target is null)
        {
            return new EngineStatus(null, EngineState.Unreachable, F("Die Engine ist nicht erreichbar ({0}).", "The engine cannot be reached ({0}).", exception.Message));
        }

        if (target.Source == EngineSource.ThixEngine && !ThixEngineService.IsRunning)
        {
            return new EngineStatus(target, EngineState.Stopped, StoppedMessage);
        }

        var message = exception switch
        {
            JsonException => NoDockerMessage(target.Name),
            CryptographicException => CertificateMessage(target.Name, exception),
            BusinessException => exception.Message,
            _ when IsAccessDenied(exception) => AccessDeniedMessage,
            _ => UnreachableMessage(target, transportError),
        };
        return new EngineStatus(target, EngineState.Unreachable, message);
    }

    private static string StoppedMessage => T("Die ThixDock-Engine ist gestoppt.", "The ThixDock engine is stopped.");

    /// <summary>No engine at all: what to do. Linux has no ThixDock engine (<see cref="ThixEngineService.IsSupported"/>): there Docker comes from the system.</summary>
    private static string NoEngineMessage => ThixEngineService.IsSupported
        ? T("Keine Docker-Engine gefunden. Richte die ThixDock-Engine ein oder verbinde dich mit einer Engine.", "No Docker engine found. Set up the ThixDock engine or connect to an engine.")
        : T("Keine Docker-Engine gefunden. Installiere Docker oder verbinde dich mit einem anderen Computer.", "No Docker engine found. Install Docker or connect to another computer.");

    /// <summary>The socket is there, but this user may not use it: Docker on Linux belongs to root and the group "docker" after its installation.</summary>
    private static bool IsAccessDenied(Exception exception)
    {
        for (Exception? inner = exception; inner is not null; inner = inner.InnerException)
        {
            if (inner is SocketException { SocketErrorCode: SocketError.AccessDenied })
            {
                return true;
            }
        }

        return false;
    }

    private static string AccessDeniedMessage => OperatingSystem.IsLinux()
        ? T("Dein Benutzer darf Docker nicht benutzen. Gib im Terminal „sudo usermod -aG docker $USER“ ein und melde dich neu an.", "Your user may not use Docker. Enter “sudo usermod -aG docker $USER” in a terminal, then sign out and in again.")
        : T("Dein Benutzer darf diese Engine nicht benutzen.", "Your user may not use this engine.");

    /// <summary>
    /// The ThixDock engine of Windows while it is stopped: every connection (wsl -d ThixDock … dial-stdio) would boot the distribution again,
    /// so nothing connects until it is started. (Colima's socket on macOS starts nothing: a look there costs nothing.)
    /// </summary>
    private static bool IsStoppedThixEngine(EngineTarget target) =>
        target.Source == EngineSource.ThixEngine && target.Endpoint.Kind == EndpointKind.Wsl && !ThixEngineService.IsRunning;

    /// <summary>The engine does not answer (in time): the network, the transport, the TLS handshake, a client closed meanwhile.</summary>
    private static bool IsUnreachable(Exception exception) =>
        exception is HttpRequestException or IOException or SocketException or TimeoutException or TaskCanceledException or AuthenticationException
            or ObjectDisposedException;

    private static string NoDockerMessage(string name) => F("„{0}“ antwortet, aber nicht wie eine Docker-Engine.", "“{0}” answers, but not like a Docker engine.", name);

    private static string CertificateMessage(string name, Exception exception) =>
        F("Die Zertifikatsdateien für „{0}“ lassen sich nicht lesen (ca.pem, cert.pem, key.pem; ein Schlüssel mit Passwort geht nicht): {1}", "The certificate files for “{0}” cannot be read (ca.pem, cert.pem, key.pem; a key with a password does not work): {1}", name, exception.Message);

    private static int _infoPending;

    /// <summary>The numbers of the title bar follow the events (at most once a second).</summary>
    private static void RefreshInfoSoon(DockerClient client, EngineTarget target, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _infoPending, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1000, cancellationToken);
                Interlocked.Exchange(ref _infoPending, 0);
                var info = await client.GetInfoAsync(cancellationToken);
                if (_status.Target?.Key == target.Key && _status.State == EngineState.Running)
                {
                    SetStatus(new EngineStatus(target, EngineState.Running, RunningMessage(info), info));
                }
            }
            catch (Exception exception) when (IsUnreachable(exception) || exception is OperationCanceledException or DockerApiException or JsonException)
            {
                Interlocked.Exchange(ref _infoPending, 0);
            }
        }, CancellationToken.None);
    }

    private static string RunningMessage(EngineInfo info) =>
        F("Docker {0} · {1} von {2} Containern laufen", "Docker {0} · {1} of {2} containers running", info.ServerVersion, info.ContainersRunning, info.Containers);

    private static string UnreachableMessage(EngineTarget target, string? transportError)
    {
        if (target.Source == EngineSource.ThixEngine)
        {
            return ThixEngineService.IsRunning ? T("Die ThixDock-Engine startet …", "The ThixDock engine is starting …") : T("Die ThixDock-Engine ist gestoppt.", "The ThixDock engine is stopped.");
        }

        var reason = string.IsNullOrWhiteSpace(transportError) ? "" : $" ({transportError.Split('\n')[0].Trim()})";
        return F("Die Engine „{0}“ ist nicht erreichbar{1}.", "The engine “{0}” cannot be reached{1}.", target.Name, reason);
    }

    private static void SetStatus(EngineStatus status)
    {
        if (status == _status)
        {
            return;
        }

        _status = status;
        StatusChanged?.Invoke(null, status);
    }

    /// <summary>The client of a target (one per engine, kept while it is the chosen one).</summary>
    internal static DockerClient ClientFor(EngineTarget target)
    {
        lock (Gate)
        {
            var key = target.Key + "|" + target.Endpoint;
            if (_client is not null && _clientKey == key)
            {
                return _client;
            }

            _client?.Dispose();
            _client = new DockerClient(DockerTransports.Create(target.Endpoint, MatDockService.KeyOf));
            _clientKey = key;
            return _client;
        }
    }

    // ---- The engines of this computer ----------------------------------------------------------------------------------

    private static IEnumerable<EngineTarget> ConnectionTargets()
    {
        if (AccessPolicy.AreRemoteEnginesDisabled)
        {
            return [];
        }

        return DockStore.Load<EngineConnection>().Select(connection => new EngineTarget(
            "connection:" + connection.Id.ToString("N"),
            connection.Name,
            ConnectionService.DescriptionOf(connection),
            EngineSource.Connection,
            ConnectionService.EndpointOf(connection),
            connection.Id,
            connection.IsReadOnly));
    }

    /// <summary>The engines this computer has (looked for at most every 5 seconds).</summary>
    /// <summary>Tests and pictures: the engines "found" on this computer instead of looking at its pipes and sockets.</summary>
    internal static Func<List<EngineTarget>>? DetectForTests { get; set; }

    /// <summary>
    /// The engines of this computer in the list: the added ones under their names (while one is not found, it stays with "Gerade nicht gefunden"),
    /// then the found ones nobody added. An added engine has the key of the found one at its address.
    /// </summary>
    private static List<EngineTarget> LocalTargets()
    {
        var found = DetectedLocal();
        var added = LocalEngineService.List().Select(engine => (Engine: engine, Endpoint: LocalEngineService.EndpointOf(engine))).ToList();
        var targets = added.Select(entry => new EngineTarget(
            "local:" + entry.Endpoint.Text,
            entry.Engine.Name,
            IsPublishedPipe(entry.Endpoint) ? ServedByThixEngineMessage
                : found.FirstOrDefault(target => SameEndpoint(target.Endpoint, entry.Endpoint))?.Description ?? T("Gerade nicht gefunden – läuft die Engine?", "Not found right now – is the engine running?"),
            EngineSource.Local,
            entry.Endpoint,
            LocalEngineId: entry.Engine.Id)).ToList();
        targets.AddRange(found.Where(target => added.All(entry => !SameEndpoint(entry.Endpoint, target.Endpoint))));
        return targets;
    }

    /// <summary>The same engine: a named pipe of Windows by its name in any case (Windows ignores it), everything else exactly.</summary>
    internal static bool SameEndpoint(DockerEndpoint first, DockerEndpoint second) =>
        first.Kind == EndpointKind.NamedPipe && second.Kind == EndpointKind.NamedPipe
            ? string.Equals(first.Address, second.Address, StringComparison.OrdinalIgnoreCase)
            : first == second;

    private static string ServedByThixEngineMessage => T("Diese Pipe bedient gerade die ThixDock-Engine – solange sie läuft, ist das keine Engine für sich.", "This pipe currently serves the ThixDock engine – while it runs, it is not an engine of its own.");

    /// <summary>
    /// An added engine of this computer at the pipe the ThixDock engine publishes right now (docker_engine through EngineBridge): connecting
    /// would show the ThixDock engine under another name, so it is never the chosen one meanwhile.
    /// </summary>
    internal static bool IsServedByThixEngine(EngineTarget target) => target.LocalEngineId is not null && IsPublishedPipe(target.Endpoint);

    private static bool IsPublishedPipe(DockerEndpoint endpoint) =>
        endpoint.Kind == EndpointKind.NamedPipe && ThixEngineService.PublishedPipe is { } published
        && string.Equals(endpoint.Address, published, StringComparison.OrdinalIgnoreCase);

    /// <summary>The engines found on this computer (its pipes and sockets, DOCKER_HOST), read again at most every 5 seconds; none in the demo.</summary>
    internal static List<EngineTarget> DetectedLocal()
    {
        if (DetectForTests is { } detect)
        {
            return detect();
        }

        if (_demoOnly)
        {
            return [];
        }

        lock (Gate)
        {
            if (DateTime.UtcNow - _localCache.Read < TimeSpan.FromSeconds(5))
            {
                return _localCache.Targets;
            }
        }

        var found = new List<EngineTarget>();
        // DOCKER_HOST: a pipe or socket only while it is there (otherwise the quick add would offer it as running)
        if (DockerEndpoint.FromEnvironment() is { } fromVariable && fromVariable.Kind != EndpointKind.Ssh
            && fromVariable.Kind switch
            {
                EndpointKind.NamedPipe => OperatingSystem.IsWindows() && PipeNames().Contains(fromVariable.Address),
                EndpointKind.UnixSocket => File.Exists(fromVariable.Address),
                _ => true,
            })
        {
            found.Add(new EngineTarget("local:" + fromVariable.Text, "DOCKER_HOST", fromVariable.Text, EngineSource.Local, fromVariable));
        }

        if (OperatingSystem.IsWindows())
        {
            found.AddRange(PipeTargets(PipeNames(), ThixEngineService.PublishedPipe)
                .Where(pipe => found.All(target => target.Endpoint != pipe.Endpoint)));
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var (path, name) in SocketPlaces(home, Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), OperatingSystem.IsLinux()))
            {
                if (File.Exists(path) && path != ThixEngineService.Endpoint.Address && found.All(target => target.Endpoint.Address != path))
                {
                    found.Add(Local(new DockerEndpoint(EndpointKind.UnixSocket, path), name, path.Replace(home, "~", StringComparison.Ordinal)));
                }
            }
        }

        lock (Gate)
        {
            _localCache = (DateTime.UtcNow, found);
        }

        return found;
    }

    /// <summary>
    /// macOS and Linux: where the engines put their socket; the first one there is shown until the person chooses another. Linux: Docker without root
    /// rights and Podman listen in the runtime folder of the user (/run/user/1000), Docker Desktop has a folder of its own.
    /// </summary>
    internal static List<(string Path, string Name)> SocketPlaces(string home, string? runtimeFolder, bool isLinux)
    {
        List<(string Path, string Name)> places =
        [
            (Path.Combine(home, ".docker", "run", "docker.sock"), "Docker Desktop"),
            (Path.Combine(home, ".orbstack", "run", "docker.sock"), "OrbStack"),
            (Path.Combine(home, ".colima", "default", "docker.sock"), "Colima"),
            (Path.Combine(home, ".rd", "docker.sock"), "Rancher Desktop"),
            (Path.Combine(home, ".local", "share", "containers", "podman", "machine", "podman.sock"), "Podman"),
        ];
        if (isLinux && runtimeFolder is { Length: > 0 })
        {
            places.Add((Path.Combine(runtimeFolder, "docker.sock"), T("Docker ohne Root-Rechte", "Rootless Docker")));
        }

        places.Add(("/var/run/docker.sock", T("Docker-Engine", "Docker Engine")));
        if (isLinux)
        {
            places.Add((Path.Combine(home, ".docker", "desktop", "docker.sock"), "Docker Desktop"));
            if (runtimeFolder is { Length: > 0 })
            {
                places.Add((Path.Combine(runtimeFolder, "podman", "podman.sock"), "Podman"));
            }
        }

        return places;
    }

    /// <summary>
    /// Windows: the engines behind the named pipes of this PC. Docker Desktop is reached through its own pipe
    /// (dockerDesktopLinuxEngine, the endpoint of Docker's context "desktop-linux"), never through docker_engine: that one is
    /// Docker Desktop's again (the same engine twice) or ThixDock's own (EngineBridge publishes the ThixDock engine there while
    /// the pipe is free – then it is the ThixDock engine, not an engine of its own; and a Docker Desktop started later still
    /// shows as Docker Desktop). docker_engine is listed only when neither serves it: a Docker service of its own.
    /// </summary>
    internal static List<EngineTarget> PipeTargets(IReadOnlySet<string> pipes, string? publishedByThixDock)
    {
        var found = new List<EngineTarget>();
        var desktop = pipes.Contains(DockerDesktopPipe);
        if (desktop)
        {
            found.Add(Local(new DockerEndpoint(EndpointKind.NamedPipe, DockerDesktopPipe), "Docker Desktop", T("Docker Desktop auf diesem PC", "Docker Desktop on this PC")));
        }

        if (!desktop && pipes.Contains(DefaultPipe) && !string.Equals(publishedByThixDock, DefaultPipe, StringComparison.OrdinalIgnoreCase))
        {
            found.Add(Local(new DockerEndpoint(EndpointKind.NamedPipe, DefaultPipe), T("Docker-Engine", "Docker Engine"), F("Named Pipe {0} auf diesem PC", "Named pipe {0} on this PC", DefaultPipe)));
        }

        foreach (var podman in pipes.Where(pipe => pipe.StartsWith("podman-machine", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase))
        {
            found.Add(Local(new DockerEndpoint(EndpointKind.NamedPipe, podman), "Podman", F("Named Pipe {0} auf diesem PC", "Named pipe {0} on this PC", podman)));
        }

        return found;
    }

    /// <summary>The pipe the docker program looks for without a context (Docker Desktop's, a Docker service's, or ThixDock's EngineBridge).</summary>
    private const string DefaultPipe = "docker_engine";

    /// <summary>Docker Desktop's own pipe of its Linux engine.</summary>
    private const string DockerDesktopPipe = "dockerDesktopLinuxEngine";

    private static EngineTarget Local(DockerEndpoint endpoint, string name, string description) =>
        new("local:" + endpoint.Text, name, description, EngineSource.Local, endpoint);

    private static HashSet<string> PipeNames()
    {
        try
        {
            return Directory.EnumerateFiles(@"\\.\pipe\").Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }
}
