using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// ThixDock's own Docker engine – so nobody needs Docker Desktop:
///   Windows: a WSL 2 distribution "ThixDock" made from the Alpine mini root file system (a few MB, from the Alpine mirror, checked by SHA-256)
///            with docker and docker compose from Alpine's packages. ThixDock starts dockerd in it and keeps it running while it runs; the engine
///            answers through "wsl -d ThixDock docker system dial-stdio" and – while the pipe is free – on \\.\pipe\docker_engine (EngineBridge),
///            so the docker program of a terminal reaches it too.
///   macOS:   a Colima machine "thixdock" (Lima, Apple's virtualization): colima, docker and docker-compose from Homebrew; CPUs, memory and disk
///            from the settings. The socket is ~/.colima/thixdock/docker.sock.
/// Setting up and removing need the policy to allow it (DisableEngineSetup); a person's start, stop and restart and a change of its configuration
/// (daemon.json, Windows) also ReadOnlyEngines off (AccessPolicy.EnsureEngineStartStopAllowed). The device's own settings "Mit ThixDock starten" and
/// "Beim Beenden stoppen" are no person's start or stop: they run without that check.
/// </summary>
public static class ThixEngineService
{
    public const string DistributionName = "ThixDock";
    public const string ColimaProfile = "thixdock";
    private const string AlpineMirror = "https://dl-cdn.alpinelinux.org/alpine/latest-stable/releases";

    private static readonly object Gate = new();
    private static ThixEngineState _state = ThixEngineState.Unsupported;
    private static string _message = "";
    private static Process? _daemon;
    private static IDisposable? _bridge;
    private static bool? _installedCache;
    private static DateTime _installedRead = DateTime.MinValue;

    /// <summary>Raised when <see cref="State"/> or <see cref="Message"/> change (any thread).</summary>
    public static event EventHandler<ThixEngineState>? StateChanged;

    /// <summary>Windows 10/11 (WSL 2) and macOS.</summary>
    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    public static ThixEngineState State
    {
        get
        {
            if (!IsSupported)
            {
                return ThixEngineState.Unsupported;
            }

            if (_state == ThixEngineState.Unsupported)
            {
                _state = IsInstalled ? ThixEngineState.Stopped : ThixEngineState.NotInstalled;
            }

            return _state;
        }
    }

    public static string Message => _message;

    public static bool IsRunning => State is ThixEngineState.Running or ThixEngineState.Starting;

    /// <summary>The pipe the engine is served on (null: none).</summary>
    public static string? PublishedPipe { get; private set; }

    /// <summary>How the engine is reached.</summary>
    public static DockerEndpoint Endpoint => OperatingSystem.IsMacOS()
        ? new DockerEndpoint(EndpointKind.UnixSocket, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".colima", ColimaProfile, "docker.sock"))
        : new DockerEndpoint(EndpointKind.Wsl, DistributionName);

    /// <summary>Whether the engine is set up on this computer (looked at again every 10 seconds).</summary>
    public static bool IsInstalled
    {
        get
        {
            if (!IsSupported)
            {
                return false;
            }

            lock (Gate)
            {
                if (_installedCache is { } cached && DateTime.UtcNow - _installedRead < TimeSpan.FromSeconds(10))
                {
                    return cached;
                }
            }

            var installed = OperatingSystem.IsWindows() ? DistributionExists() : ColimaPath() is not null && Directory.Exists(ColimaFolder);
            lock (Gate)
            {
                _installedCache = installed;
                _installedRead = DateTime.UtcNow;
            }

            return installed;
        }
    }

    // ---- Requirements -----------------------------------------------------------------------------------------------

    /// <summary>Whether this computer can carry the engine: WSL 2 on Windows, Homebrew (or Colima) on macOS.</summary>
    public static async Task<EngineRequirements> CheckRequirementsAsync(CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsWindows())
        {
            var wsl = WslPath();
            if (wsl is null)
            {
                return new EngineRequirements(false, T("Das Windows-Subsystem für Linux (WSL) fehlt. ThixDock kann es installieren (Administratorrechte, danach ein Neustart).", "The Windows Subsystem for Linux (WSL) is missing. ThixDock can install it (administrator rights, then a restart)."), true, "wsl-install");
            }

            var status = await ProcessRunner.RunAsync(wsl, ["--status"], cancellationToken: cancellationToken);
            if (!status.Succeeded && status.Message.Contains("--install", StringComparison.OrdinalIgnoreCase))
            {
                return new EngineRequirements(false, T("WSL ist noch nicht eingerichtet. ThixDock kann es installieren (Administratorrechte, danach ein Neustart).", "WSL is not set up yet. ThixDock can install it (administrator rights, then a restart)."), true, "wsl-install");
            }

            return new EngineRequirements(true, T("WSL 2 ist bereit.", "WSL 2 is ready."), false);
        }

        if (OperatingSystem.IsMacOS())
        {
            if (ColimaPath() is not null)
            {
                return new EngineRequirements(true, T("Colima ist installiert.", "Colima is installed."), false);
            }

            return BrewPath() is not null
                ? new EngineRequirements(true, T("Homebrew ist da: ThixDock installiert Colima, docker und docker compose damit.", "Homebrew is there: ThixDock installs Colima, docker and docker compose with it."), false)
                : new EngineRequirements(false, T("Homebrew fehlt. Installiere es von brew.sh – danach richtet ThixDock die Engine ein.", "Homebrew is missing. Install it from brew.sh – then ThixDock sets up the engine."), false, "https://brew.sh");
        }

        return new EngineRequirements(false, T("Die ThixDock-Engine gibt es für Windows und macOS.", "The ThixDock engine is available for Windows and macOS."), false);
    }

    /// <summary>Windows: installs WSL as administrator (the system asks for the permission); a restart finishes it.</summary>
    public static void InstallWsl()
    {
        AccessPolicy.EnsureEngineSetupAllowed();
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("wsl.exe", "--install --no-distribution") { UseShellExecute = true, Verb = "runas" })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new BusinessException(F("WSL konnte nicht installiert werden ({0}).", "WSL could not be installed ({0}).", exception.Message));
        }
    }

    // ---- Install -----------------------------------------------------------------------------------------------------

    /// <summary>Sets the engine up (every step goes to <paramref name="progress"/>), then starts it.</summary>
    public static async Task InstallAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureEngineSetupAllowed();
        if (!IsSupported)
        {
            throw new BusinessException(T("Die ThixDock-Engine gibt es für Windows und macOS.", "The ThixDock engine is available for Windows and macOS."));
        }

        if (State is ThixEngineState.Installing or ThixEngineState.Removing)
        {
            throw new BusinessException(T("Die ThixDock-Engine wird gerade eingerichtet oder entfernt.", "The ThixDock engine is being set up or removed right now."));
        }

        var requirements = await CheckRequirementsAsync(cancellationToken);
        if (!requirements.IsMet)
        {
            throw new BusinessException(requirements.Message);
        }

        SetState(ThixEngineState.Installing, T("Die ThixDock-Engine wird eingerichtet …", "Setting up the ThixDock engine …"));
        try
        {
            if (OperatingSystem.IsWindows())
            {
                await InstallWslDistributionAsync(progress, cancellationToken);
            }
            else
            {
                await InstallColimaAsync(progress, cancellationToken);
            }

            ForgetInstalled();
            SetState(ThixEngineState.Stopped, T("Eingerichtet.", "Set up."));
            Log.Info("ThixDock engine set up");
        }
        catch (Exception exception)
        {
            // whatever ended it (a cancel, no access to a folder, a program that could not start): the state follows what is there now,
            // never "Installing" for good
            ForgetInstalled();
            SetState(IsInstalled ? ThixEngineState.Stopped : ThixEngineState.NotInstalled, exception is OperationCanceledException ? T("Abgebrochen.", "Canceled.") : exception.Message);
            if (exception is BusinessException or OperationCanceledException)
            {
                throw;
            }

            Log.Error("Setting up the ThixDock engine failed", exception);
            throw new BusinessException(F("Die Einrichtung ist fehlgeschlagen: {0}", "Setup failed: {0}", exception.Message));
        }

        // the setup was allowed (DisableEngineSetup checked above): its start is part of it
        await StartCoreAsync(progress, cancellationToken);
    }

    private static async Task InstallWslDistributionAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var wsl = WslPath() ?? throw new BusinessException(T("wsl.exe wurde nicht gefunden.", "wsl.exe was not found."));
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";
        Directory.CreateDirectory(AppPaths.EngineDirectory);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ThixDock");

        progress?.Report(T("Suche das aktuelle Alpine Linux …", "Looking for the current Alpine Linux …"));
        var releases = await http.GetStringAsync($"{AlpineMirror}/{arch}/latest-releases.yaml", cancellationToken);
        var (file, sha256) = MiniRootFileSystem(releases);
        progress?.Report(F("Lade {0} …", "Downloading {0} …", file));
        var archive = Path.Combine(AppPaths.EngineDirectory, file);
        var tar = Path.ChangeExtension(archive, null);
        try
        {
            await using (var download = await http.GetStreamAsync($"{AlpineMirror}/{arch}/{file}", cancellationToken))
            await using (var target = File.Create(archive))
            {
                await download.CopyToAsync(target, cancellationToken);
            }

            await using (var check = File.OpenRead(archive))
            {
                var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(check, cancellationToken));
                if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new BusinessException(T("Die heruntergeladene Datei ist nicht die, die Alpine veröffentlicht (SHA-256 stimmt nicht).", "The downloaded file is not the one Alpine publishes (SHA-256 does not match)."));
                }
            }

            progress?.Report(T("Entpacke das Dateisystem …", "Unpacking the file system …"));
            await using (var source = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress))
            await using (var target = File.Create(tar))
            {
                await source.CopyToAsync(target, cancellationToken);
            }

            DeleteQuietly(archive);
            await ImportDistributionAsync(wsl, tar, progress, cancellationToken);
        }
        finally
        {
            // a cancel or a failure anywhere leaves no download behind
            DeleteQuietly(archive);
            DeleteQuietly(tar);
        }
    }

    /// <summary>
    /// Imports the root file system as the distribution and makes it the engine. Once the import started, any failure – the setup script, a
    /// cancel while apk loads, an exception – unregisters it again: a distribution without docker must not count as a set-up engine.
    /// </summary>
    internal static async Task ImportDistributionAsync(string wsl, string tar, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        progress?.Report(T("Lege die WSL-Distribution „ThixDock“ an …", "Creating the WSL distribution “ThixDock” …"));
        var disk = Path.Combine(AppPaths.EngineDirectory, "disk");
        Directory.CreateDirectory(disk);
        var mayBeRegistered = true;
        try
        {
            var import = await ProcessRunner.RunAsync(wsl, ["--import", DistributionName, disk, tar, "--version", "2"], line => progress?.Report(line),
                cancellationToken: cancellationToken);
            if (!import.Succeeded)
            {
                mayBeRegistered = false;
                throw new BusinessException(F("WSL hat die Distribution nicht angelegt: {0}", "WSL did not create the distribution: {0}", import.Message));
            }

            DeleteQuietly(tar);
            progress?.Report(T("Installiere docker und docker compose (Alpine-Pakete) …", "Installing docker and docker compose (Alpine packages) …"));
            var setup = await ProcessRunner.RunAsync(wsl, ["-d", DistributionName, "-u", "root", "--exec", "/bin/sh", "-c", Script(SetupScript)], line => progress?.Report(line),
                cancellationToken: cancellationToken);
            if (!setup.Succeeded)
            {
                throw new BusinessException(F("Docker konnte in der Distribution nicht installiert werden: {0}", "Docker could not be installed in the distribution: {0}", setup.Message));
            }

            // wsl.conf applies after a restart of the distribution
            await ProcessRunner.RunAsync(wsl, ["--terminate", DistributionName], cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (mayBeRegistered)
        {
            Log.Warning($"Setting up the distribution failed ({exception.GetType().Name}): it is unregistered again");
            await UnregisterQuietlyAsync(wsl);
            throw;
        }
    }

    private static async Task UnregisterQuietlyAsync(string wsl)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(wsl, ["--unregister", DistributionName], cancellationToken: CancellationToken.None);
            if (!result.Succeeded)
            {
                Log.Warning($"wsl --unregister {DistributionName}: {result.Message}");
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Warning($"wsl --unregister {DistributionName}: {exception.Message}");
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not delete {path}: {exception.Message}");
        }
    }

    /// <summary>A script for sh: Unix line ends whatever the checkout of this source file had (a CR would end up in every command).</summary>
    private static string Script(string text) => text.ReplaceLineEndings("\n");

    /// <summary>The script that turns the Alpine root file system into the engine (run once as root).</summary>
    internal const string SetupScript = """
        set -e
        cat > /etc/wsl.conf <<'CONF'
        [boot]
        systemd=false
        [interop]
        appendWindowsPath=false
        [network]
        hostname=thixdock
        CONF
        apk update
        apk add --no-cache docker docker-cli-compose docker-cli-buildx iptables ip6tables ca-certificates
        mkdir -p /etc/docker
        cat > /etc/docker/daemon.json <<'JSON'
        {
          "log-driver": "json-file",
          "log-opts": { "max-size": "10m", "max-file": "3" },
          "features": { "buildkit": true }
        }
        JSON
        docker --version
        """;

    /// <summary>
    /// The script that starts dockerd in the distribution. dockerd stays in the front: its wsl.exe keeps the distribution alive. Its output goes
    /// to the log file ($1: the WSL path of <see cref="EngineLogFile"/>, else /var/log/dockerd.log), never through wsl.exe to ThixDock – so
    /// dockerd and its containers live on when ThixDock ends for an update and the next ThixDock finds the engine running.
    /// </summary>
    internal const string StartScript = """
        mount --make-rshared / 2>/dev/null || true
        if [ ! -e /sys/fs/cgroup/cgroup.controllers ] && [ ! -d /sys/fs/cgroup/memory ]; then mount -t cgroup2 cgroup2 /sys/fs/cgroup 2>/dev/null || true; fi
        rm -f /var/run/docker.pid /var/run/docker/containerd/containerd.pid
        log=/var/log/dockerd.log
        if [ -n "$1" ] && ( : >>"$1" ) 2>/dev/null; then log="$1"; fi
        exec dockerd --host=unix:///var/run/docker.sock >>"$log" 2>&1 </dev/null
        """;

    /// <summary>
    /// The script that stops dockerd in order: SIGTERM, as "docker" would get it from the system – dockerd stops every container within its stop
    /// timeout and ends itself (at most 15 seconds); after 30 seconds the distribution is terminated anyway.
    /// </summary>
    internal const string StopScript = """
        pid=$(cat /var/run/docker.pid 2>/dev/null)
        [ -n "$pid" ] || exit 0
        kill -TERM "$pid" 2>/dev/null || exit 0
        i=0
        while kill -0 "$pid" 2>/dev/null && [ "$i" -lt 30 ]; do sleep 1; i=$((i + 1)); done
        """;

    /// <summary>How long ThixDock waits for dockerd to stop its containers before it terminates the distribution.</summary>
    private static readonly TimeSpan GracefulStopTime = TimeSpan.FromSeconds(40);

    /// <summary>How long ending ThixDock waits for the engine to stop (the graceful stop and the terminate after it).</summary>
    private static readonly TimeSpan ExitStopTime = TimeSpan.FromSeconds(50);

    /// <summary>The file and SHA-256 of the mini root file system in Alpine's latest-releases.yaml.</summary>
    internal static (string File, string Sha256) MiniRootFileSystem(string releasesYaml)
    {
        foreach (var block in releasesYaml.Split("\n-", StringSplitOptions.RemoveEmptyEntries))
        {
            var values = block.Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Contains(':', StringComparison.Ordinal))
                .Select(line => (Key: line[..line.IndexOf(':', StringComparison.Ordinal)].Trim(), Value: line[(line.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim().Trim('"')))
                .GroupBy(pair => pair.Key)
                .ToDictionary(group => group.Key, group => group.First().Value);
            if (values.GetValueOrDefault("flavor") == "alpine-minirootfs" && values.TryGetValue("file", out var file) && values.TryGetValue("sha256", out var sha)
                && file.EndsWith(".tar.gz", StringComparison.Ordinal) && !file.Contains('/', StringComparison.Ordinal) && !file.Contains("..", StringComparison.Ordinal))
            {
                return (file, sha);
            }
        }

        throw new BusinessException(T("Alpine Linux nennt kein Mini-Root-Dateisystem (latest-releases.yaml).", "Alpine Linux names no mini root file system (latest-releases.yaml)."));
    }

    private static async Task InstallColimaAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (ColimaPath() is null)
        {
            var brew = BrewPath() ?? throw new BusinessException(T("Homebrew fehlt (brew.sh).", "Homebrew is missing (brew.sh)."));
            progress?.Report(T("Installiere colima, docker, docker-compose und docker-buildx mit Homebrew …", "Installing colima, docker, docker-compose and docker-buildx with Homebrew …"));
            var install = await ProcessRunner.RunAsync(brew, ["install", "colima", "docker", "docker-compose", "docker-buildx"], line => progress?.Report(line),
                environment: MacEnvironment(), cancellationToken: cancellationToken);
            if (!install.Succeeded)
            {
                throw new BusinessException(F("Homebrew konnte Colima nicht installieren: {0}", "Homebrew could not install Colima: {0}", install.Message));
            }

            // "docker compose" and "docker buildx" find Homebrew's plugins only through ~/.docker/config.json
            await DockerToolsService.ConfigureMacPluginsAsync(brew, progress, cancellationToken);
        }

        progress?.Report(T("Lege die virtuelle Maschine „thixdock“ an …", "Creating the virtual machine “thixdock” …"));
    }

    // ---- Start and stop ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Starts the engine and waits until it answers (at most two minutes) – a person's start (the card, the tray), so the policy decides first
    /// (<see cref="AccessPolicy.EnsureEngineStartStopAllowed"/>).
    /// </summary>
    public static async Task StartAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureEngineStartStopAllowed();
        await StartCoreAsync(progress, cancellationToken);
    }

    /// <summary>
    /// The start itself, without the policy: for the paths that checked it already (the setup, a restart) and the one the device's own setting
    /// asks for (<see cref="StartWithAppAsync"/>).
    /// </summary>
    private static async Task StartCoreAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        // macOS: the machine of Colima exists only after its first start
        if (!IsInstalled && !(OperatingSystem.IsMacOS() && ColimaPath() is not null))
        {
            throw new BusinessException(T("Die ThixDock-Engine ist noch nicht eingerichtet.", "The ThixDock engine is not set up yet."));
        }

        if (await AnswersAsync(cancellationToken))
        {
            SetRunning();
            return;
        }

        ForgetInstalled();
        SetState(ThixEngineState.Starting, T("Die ThixDock-Engine startet …", "The ThixDock engine is starting …"));
        EngineService.Kick();
        try
        {
            await LaunchAndWaitAsync(progress, cancellationToken);
        }
        catch (Exception exception)
        {
            // a cancel ("Abbrechen") or a failure the start did not handle itself: never "Starting" for good
            if (_state == ThixEngineState.Starting)
            {
                await SettleAfterFailedStartAsync(exception);
            }

            if (exception is BusinessException or OperationCanceledException)
            {
                throw;
            }

            Log.Error("Starting the ThixDock engine failed", exception);
            throw new BusinessException(F("Die ThixDock-Engine ist nicht gestartet: {0}", "The ThixDock engine did not start: {0}", exception.Message));
        }
    }

    private static async Task SettleAfterFailedStartAsync(Exception exception)
    {
        var cancelled = exception is OperationCanceledException;
        if (await StillRunningAsync())
        {
            SetRunning();
            return;
        }

        if (cancelled && OperatingSystem.IsWindows())
        {
            // the start was called off: the dockerd that is still coming up goes too, else it would run behind a "Gestoppt"
            SetState(ThixEngineState.Stopping, T("Die ThixDock-Engine wird gestoppt …", "Stopping the ThixDock engine …"));
            try
            {
                await StopDistributionAsync(CancellationToken.None);
            }
            catch (Exception stopException) when (stopException is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Log.Warning($"Stopping the cancelled start: {stopException.Message}");
            }
        }

        SetState(cancelled ? ThixEngineState.Stopped : ThixEngineState.Failed, cancelled ? T("Abgebrochen.", "Canceled.") : exception.Message);
        EngineService.Kick();
    }

    private static async Task LaunchAndWaitAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            StartDaemon(progress);
        }
        else
        {
            var settings = SettingsService.Get();
            progress?.Report(T("Starte die virtuelle Maschine (das erste Mal dauert es ein paar Minuten) …", "Starting the virtual machine (the first time takes a few minutes) …"));
            var start = await ProcessRunner.RunAsync(ColimaPath()!, ["start", ColimaProfile, "--runtime", "docker", "--cpu", settings.EngineCpus.ToString(),
                    "--memory", settings.EngineMemoryGb.ToString(), "--disk", settings.EngineDiskGb.ToString()], line => progress?.Report(line), environment: MacEnvironment(),
                cancellationToken: cancellationToken);
            if (!start.Succeeded)
            {
                SetState(ThixEngineState.Failed, F("Colima ist nicht gestartet: {0}", "Colima did not start: {0}", start.Message));
                throw new BusinessException(_message);
            }
        }

        for (var attempt = 0; attempt < 120; attempt++)
        {
            if (await AnswersAsync(cancellationToken))
            {
                SetRunning();
                Log.Info("ThixDock engine running");
                return;
            }

            if ((_daemon is { HasExited: true } ended ? ended.ExitCode : _daemonExitForTests) is { } exitCode)
            {
                SetState(ThixEngineState.Failed, F("dockerd hat sich beendet (Code {0}). Details im Protokoll der Engine ({1}).", "dockerd exited (code {0}). Details in the engine's log ({1}).", exitCode, EngineLogFile));
                throw new BusinessException(_message);
            }

            await Task.Delay(1000, cancellationToken);
        }

        SetState(ThixEngineState.Failed, T("Die ThixDock-Engine antwortet nicht.", "The ThixDock engine does not respond."));
        throw new BusinessException(_message);
    }

    /// <summary>The log of dockerd (Windows).</summary>
    public static string EngineLogFile => Path.Combine(AppPaths.EngineDirectory, "dockerd.log");

    private static void StartDaemon(IProgress<string>? progress)
    {
        progress?.Report(T("Starte dockerd in WSL …", "Starting dockerd in WSL …"));
        Directory.CreateDirectory(AppPaths.EngineDirectory);
        var wsl = WslPath() ?? "wsl.exe";
        // --exec: the arguments reach sh as they are (no second round through the login shell); $1 is the log file
        string[] arguments = ["-d", DistributionName, "-u", "root", "--exec", "/bin/sh", "-c", Script(StartScript), "sh", EngineLogFileInWsl()];
        if (ProcessRunner.ForTests is { } fake)
        {
            // tests: a start the fake fails is a dockerd that ended at once
            var result = fake(wsl, arguments);
            _daemonExitForTests = result.Succeeded ? null : result.ExitCode;
            return;
        }

        var startInfo = new ProcessStartInfo(wsl)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["WSL_UTF8"] = "1";
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        // dockerd writes to its log file; what comes here is wsl.exe's own word (no such distribution, …)
        process.OutputDataReceived += (_, e) => LogDaemonLine(e.Data);
        process.ErrorDataReceived += (_, e) => LogDaemonLine(e.Data);
        process.Exited += (_, _) =>
        {
            Log.Info($"dockerd ended ({process.ExitCode})");
            UnpublishPipe();
            if (_state is ThixEngineState.Running or ThixEngineState.Starting)
            {
                SetState(ThixEngineState.Stopped, T("Die ThixDock-Engine wurde beendet.", "The ThixDock engine has stopped."));
                EngineService.Kick();
            }
        };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _daemon = process;
    }

    private static void LogDaemonLine(string? line)
    {
        var text = line?.Replace("\0", "", StringComparison.Ordinal).Trim();
        if (!string.IsNullOrEmpty(text))
        {
            Log.Info($"wsl (dockerd): {text}");
        }
    }

    /// <summary>The log file of dockerd as WSL sees it ("" when it has no /mnt path, e.g. a data folder on a network share).</summary>
    private static string EngineLogFileInWsl()
    {
        try
        {
            return ComposeRunner.WslPath(EngineLogFile);
        }
        catch (BusinessException)
        {
            return "";
        }
    }

    /// <summary>
    /// Stops the engine: dockerd first stops every container in order (as Docker Desktop and "colima stop" do), then the distribution
    /// (or the machine of Colima) ends. A person's stop (the card, the tray): the policy decides first
    /// (<see cref="AccessPolicy.EnsureEngineStartStopAllowed"/>).
    /// </summary>
    public static async Task StopAsync(CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureEngineStartStopAllowed();
        await StopCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The stop itself, without the policy: for the paths that checked it already (removing, a restart) and for ending ThixDock, where the
    /// device's own setting decides (<see cref="StopOnExit"/>).
    /// </summary>
    private static async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        if (!IsInstalled)
        {
            return;
        }

        SetState(ThixEngineState.Stopping, T("Die ThixDock-Engine wird gestoppt …", "Stopping the ThixDock engine …"));
        UnpublishPipe();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                await StopDistributionAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var stop = await ProcessRunner.RunAsync(ColimaPath() ?? "colima", ["stop", ColimaProfile], environment: MacEnvironment(), cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (!stop.Succeeded)
                {
                    Log.Warning($"colima stop: {stop.Message}");
                }
            }
        }
        catch (Exception exception)
        {
            // a cancel or a failure halfway: the state follows the engine, never "Stopping" for good
            var stillRunning = await StillRunningAsync().ConfigureAwait(false);
            if (stillRunning)
            {
                SetRunning();
            }
            else
            {
                SetState(ThixEngineState.Stopped, exception is OperationCanceledException ? T("Gestoppt.", "Stopped.") : exception.Message);
                EngineService.Kick();
            }

            if (exception is BusinessException or OperationCanceledException)
            {
                throw;
            }

            Log.Error("Stopping the ThixDock engine failed", exception);
            throw new BusinessException(F("Die ThixDock-Engine konnte nicht gestoppt werden: {0}", "The ThixDock engine could not be stopped: {0}", exception.Message));
        }

        SetState(ThixEngineState.Stopped, T("Gestoppt.", "Stopped."));
        EngineService.Kick();
    }

    /// <summary>
    /// Windows: asks dockerd to end (SIGTERM through its pid file; it stops the containers within their stop timeout), waits for it, and only
    /// then terminates the distribution – the hard end only for what is left. A distribution that is not running is not booted for it.
    /// </summary>
    private static async Task StopDistributionAsync(CancellationToken cancellationToken)
    {
        var wsl = WslPath() ?? "wsl.exe";
        if (await IsDistributionRunningAsync(wsl, cancellationToken).ConfigureAwait(false))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(GracefulStopTime);
            try
            {
                var stop = await ProcessRunner.RunAsync(wsl, ["-d", DistributionName, "-u", "root", "--exec", "/bin/sh", "-c", Script(StopScript)],
                    cancellationToken: timeout.Token).ConfigureAwait(false);
                if (!stop.Succeeded)
                {
                    Log.Warning($"Stopping dockerd: {stop.Message}");
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Log.Warning($"dockerd did not end within {GracefulStopTime.TotalSeconds:0} s: the distribution is terminated");
            }

            await WaitForDaemonAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }

        var terminate = await ProcessRunner.RunAsync(wsl, ["--terminate", DistributionName], cancellationToken: CancellationToken.None).ConfigureAwait(false);
        if (!terminate.Succeeded)
        {
            Log.Warning($"wsl --terminate {DistributionName}: {terminate.Message}");
        }

        try
        {
            if (_daemon is { HasExited: false } daemon)
            {
                daemon.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }

        _daemon = null;
    }

    private static async Task WaitForDaemonAsync(TimeSpan timeout)
    {
        if (_daemon is not { HasExited: false } daemon)
        {
            return;
        }

        using var wait = new CancellationTokenSource(timeout);
        try
        {
            await daemon.WaitForExitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Ends with ThixDock ("Beenden", when the setting says so). The stop runs off the calling thread – the UI thread waits here, and no step of
    /// the stop may need it – and at most <see cref="ExitStopTime"/>. No policy check: it is no person's stop but the setting of this device
    /// ("Beim Beenden stoppen", which an administrator locks with LockConfiguration) – an engine ThixDock runs ends with ThixDock as it always did.
    /// </summary>
    public static void StopOnExit()
    {
        UnpublishPipe();
        if (!SettingsService.Get().StopEngineOnExit || _state is not (ThixEngineState.Running or ThixEngineState.Starting))
        {
            return;
        }

        try
        {
            if (!Task.Run(() => StopCoreAsync(CancellationToken.None)).Wait(ExitStopTime))
            {
                Log.Warning($"Stopping the ThixDock engine on exit took longer than {ExitStopTime.TotalSeconds:0} s: ThixDock ends without it");
            }
        }
        catch (AggregateException exception)
        {
            Log.Warning($"Stopping the ThixDock engine on exit: {exception.InnerException?.Message}");
        }
    }

    /// <summary>
    /// ThixDock ends for an update (or the setup asked it to end): the engine and its containers keep running. Only the pipe goes with this
    /// process; the ThixDock that starts next finds the engine running (<see cref="StartWithAppAsync"/>) and serves the pipe again.
    /// </summary>
    public static void LeaveRunningOnExit()
    {
        UnpublishPipe();
        if (_state is ThixEngineState.Running or ThixEngineState.Starting)
        {
            Log.Info("ThixDock ends for an update: the ThixDock engine keeps running");
        }
    }

    /// <summary>Removes the engine with everything in it (containers, images, volumes of this engine).</summary>
    public static async Task RemoveAsync(CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureEngineSetupAllowed();
        if (!IsInstalled)
        {
            return;
        }

        await StopCoreAsync(cancellationToken);
        SetState(ThixEngineState.Removing, T("Die ThixDock-Engine wird entfernt …", "Removing the ThixDock engine …"));
        var result = OperatingSystem.IsWindows()
            ? await ProcessRunner.RunAsync(WslPath() ?? "wsl.exe", ["--unregister", DistributionName], cancellationToken: cancellationToken)
            : await ProcessRunner.RunAsync(ColimaPath() ?? "colima", ["delete", ColimaProfile, "--force"], environment: MacEnvironment(), cancellationToken: cancellationToken);
        ForgetInstalled();
        if (!result.Succeeded && IsInstalled)
        {
            SetState(ThixEngineState.Stopped, result.Message);
            throw new BusinessException(F("Die Engine konnte nicht entfernt werden: {0}", "The engine could not be removed: {0}", result.Message));
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                Directory.Delete(AppPaths.EngineDirectory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        SetState(ThixEngineState.NotInstalled, T("Entfernt.", "Removed."));
        EngineService.Kick();
    }

    /// <summary>
    /// At start: is the engine running already (ThixDock was ended without stopping it)? Starts it when the setting says so – the device's own
    /// setting ("Mit ThixDock starten"), no person's start: no policy check, as for <see cref="StopOnExit"/>.
    /// </summary>
    public static async Task StartWithAppAsync()
    {
        if (!IsInstalled)
        {
            return;
        }

        // running already: ThixDock ended without stopping it (an update, the setting) – asked without booting a distribution that is not running
        if (await StillRunningAsync())
        {
            SetRunning();
            return;
        }

        if (!SettingsService.Get().StartEngineWithApp)
        {
            SetState(ThixEngineState.Stopped, T("Gestoppt.", "Stopped."));
            return;
        }

        try
        {
            await StartCoreAsync(null, CancellationToken.None);
        }
        catch (BusinessException exception)
        {
            Log.Warning($"The ThixDock engine did not start: {exception.Message}");
        }
    }

    /// <summary>The size of the engine's disk on this computer (Windows: ext4.vhdx), or -1.</summary>
    public static long DiskSize()
    {
        try
        {
            var disk = Path.Combine(AppPaths.EngineDirectory, "disk", "ext4.vhdx");
            return File.Exists(disk) ? new FileInfo(disk).Length : -1;
        }
        catch (IOException)
        {
            return -1;
        }
    }

    /// <summary>
    /// Restarts the engine (stop in order, then start; a stopped engine just starts) – a person's restart, so the policy decides first. dockerd reads
    /// its configuration (<see cref="DaemonConfigPath"/>) only when it starts.
    /// </summary>
    public static async Task RestartAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureEngineStartStopAllowed();
        await RestartCoreAsync(progress, cancellationToken);
    }

    private static async Task RestartCoreAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (State is ThixEngineState.Running or ThixEngineState.Starting)
        {
            progress?.Report(T("Stoppe die ThixDock-Engine …", "Stopping the ThixDock engine …"));
            await StopCoreAsync(cancellationToken);
        }

        progress?.Report(T("Starte die ThixDock-Engine …", "Starting the ThixDock engine …"));
        await StartCoreAsync(progress, cancellationToken);
    }

    // ---- The configuration of dockerd (daemon.json) -------------------------------------------------------------------

    /// <summary>Where dockerd reads its configuration in the distribution.</summary>
    public const string DaemonConfigPath = "/etc/docker/daemon.json";

    /// <summary>
    /// Whether the configuration of the engine is edited here: Windows (the file in the distribution). macOS: Colima keeps dockerd's configuration in
    /// the "docker:" part of its own colima.yaml and writes daemon.json from it at every start ("colima start --edit") – ThixDock does not edit it.
    /// </summary>
    public static bool CanEditDaemonConfig => OperatingSystem.IsWindows();

    /// <summary>The keys ThixDock sets itself: dockerd answers on the socket the start names, and the stop finds it by its pid file.</summary>
    internal static readonly string[] DaemonKeysOfThixDock = ["hosts", "pidfile"];

    /// <summary>Reads the configuration (no file yet: "{}").</summary>
    internal const string ReadConfigScript = "cat /etc/docker/daemon.json 2>/dev/null || true";

    /// <summary>
    /// Writes the configuration (standard input) beside the old one, lets dockerd check it (--validate: unknown keys, wrong values) and only then
    /// puts it in place – a configuration --validate refuses never replaces the one that works. The one before is kept as daemon.json.bak (none
    /// when there was no file): --validate does not set up storage drivers, networks or TLS files, so a configuration may still keep dockerd from
    /// starting – then <see cref="RestoreConfigScript"/> puts the one before back.
    /// </summary>
    internal const string WriteConfigScript = """
        set -e
        mkdir -p /etc/docker
        cat > /etc/docker/daemon.json.new
        if ! dockerd --validate --config-file /etc/docker/daemon.json.new; then rm -f /etc/docker/daemon.json.new; exit 3; fi
        if [ -f /etc/docker/daemon.json ]; then cp -p /etc/docker/daemon.json /etc/docker/daemon.json.bak; else rm -f /etc/docker/daemon.json.bak; fi
        mv /etc/docker/daemon.json.new /etc/docker/daemon.json
        """;

    /// <summary>The configuration before the last write back in place (no backup: there was no file before, so there is none again).</summary>
    internal const string RestoreConfigScript = """
        set -e
        if [ -f /etc/docker/daemon.json.bak ]; then mv -f /etc/docker/daemon.json.bak /etc/docker/daemon.json; else rm -f /etc/docker/daemon.json; fi
        """;

    /// <summary>The configuration of dockerd as it is in the distribution.</summary>
    public static async Task<string> ReadDaemonConfigAsync(CancellationToken cancellationToken = default)
    {
        EnsureDaemonConfigEditable();
        var result = await ProcessRunner.RunAsync(WslPath() ?? "wsl.exe", ["-d", DistributionName, "-u", "root", "--exec", "/bin/sh", "-c", ReadConfigScript],
            cancellationToken: cancellationToken);
        if (!result.Succeeded)
        {
            throw new BusinessException(F("Die Engine-Konfiguration konnte nicht gelesen werden: {0}", "The engine configuration could not be read: {0}", result.Message));
        }

        var text = result.Output.Replace("\0", "", StringComparison.Ordinal).Trim();
        return text.Length == 0 ? "{}" : text;
    }

    /// <summary>
    /// Checks the configuration before it goes to dockerd: JSON (as dockerd reads it: no comments, no comma at the end), an object, every key once, none of
    /// the keys ThixDock sets itself. Returns the text to write (line ends of Unix, one at the end).
    /// </summary>
    public static string ValidateDaemonConfig(string text)
    {
        const string field = "DaemonConfig";
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new BusinessException(T("Die Konfiguration ist leer – eine leere Konfiguration ist {}.", "The configuration is empty – an empty configuration is {}."), field);
        }

        JsonObject config;
        try
        {
            config = JsonNode.Parse(text) as JsonObject ?? throw new BusinessException(T("Die Konfiguration muss ein JSON-Objekt sein: { … }.", "The configuration must be a JSON object: { … }."), field);
            _ = config.Count; // reads every key: a key twice fails here
        }
        catch (JsonException exception)
        {
            throw new BusinessException(F("Das ist kein gültiges JSON: {0}", "This is not valid JSON: {0}", exception.Message), field);
        }
        catch (ArgumentException exception)
        {
            throw new BusinessException(F("Ein Schlüssel steht doppelt in der Konfiguration ({0}).", "A key appears twice in the configuration ({0}).", exception.Message), field);
        }

        if (DaemonKeysOfThixDock.FirstOrDefault(config.ContainsKey) is { } own)
        {
            throw new BusinessException(F("„{0}“ legt ThixDock selbst fest (die Engine antwortet über WSL und die Pipe; der Stopp findet dockerd über seine PID-Datei).", "ThixDock sets “{0}” itself (the engine answers through WSL and the pipe; the stop finds dockerd through its PID file).", own), field);
        }

        return text.ReplaceLineEndings("\n").Trim() + "\n";
    }

    /// <summary>
    /// Writes the configuration (dockerd checks it first) and restarts a running engine in order, so it applies; a stopped engine reads it at its next
    /// start. When dockerd does not come up with it, the configuration before goes back in place and the engine starts with that one (the error says
    /// so). Returns whether the engine was restarted. Policy: as a restart (<see cref="AccessPolicy.EnsureEngineStartStopAllowed"/>).
    /// </summary>
    public static async Task<bool> WriteDaemonConfigAsync(string text, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureEngineStartStopAllowed();
        EnsureDaemonConfigEditable();
        var config = ValidateDaemonConfig(text);
        if (State is ThixEngineState.Installing or ThixEngineState.Removing or ThixEngineState.Starting or ThixEngineState.Stopping)
        {
            throw new BusinessException(T("Die ThixDock-Engine ist gerade beschäftigt – versuche es gleich noch einmal.", "The ThixDock engine is busy right now – try again in a moment."));
        }

        progress?.Report(F("dockerd prüft die Konfiguration und ThixDock schreibt {0} …", "dockerd checks the configuration and ThixDock writes {0} …", DaemonConfigPath));
        var write = await ProcessRunner.RunAsync(WslPath() ?? "wsl.exe", ["-d", DistributionName, "-u", "root", "--exec", "/bin/sh", "-c", Script(WriteConfigScript)],
            line => progress?.Report(line), standardInput: config, cancellationToken: cancellationToken);
        if (!write.Succeeded)
        {
            throw new BusinessException(F("dockerd nimmt die Konfiguration nicht an: {0}", "dockerd does not accept the configuration: {0}", write.Message), "DaemonConfig");
        }

        Log.Info("ThixDock engine: daemon.json written");
        if (State != ThixEngineState.Running)
        {
            return false;
        }

        try
        {
            await RestartCoreAsync(progress, cancellationToken);
        }
        catch (BusinessException exception) when (State == ThixEngineState.Failed)
        {
            await RestoreDaemonConfigAsync(exception, progress);
        }

        return true;
    }

    /// <summary>
    /// dockerd did not come up with the new configuration: the one before goes back (daemon.json.bak) and the engine starts with it. Always ends in a
    /// <see cref="BusinessException"/> at the editor – the configuration in it was not taken.
    /// </summary>
    private static async Task RestoreDaemonConfigAsync(BusinessException failure, IProgress<string>? progress)
    {
        const string field = "DaemonConfig";
        Log.Warning($"ThixDock engine: dockerd did not start with the new daemon.json ({failure.Message}); the one before is restored");
        progress?.Report(T("dockerd startet mit der neuen Konfiguration nicht – ThixDock stellt die vorige wieder her …", "dockerd does not start with the new configuration – ThixDock restores the previous one …"));
        var restore = await ProcessRunner.RunAsync(WslPath() ?? "wsl.exe", ["-d", DistributionName, "-u", "root", "--exec", "/bin/sh", "-c", Script(RestoreConfigScript)],
            cancellationToken: CancellationToken.None);
        if (!restore.Succeeded)
        {
            throw new BusinessException(F("dockerd startet mit der neuen Konfiguration nicht ({0}), und die vorige ließ sich nicht wiederherstellen: " +
                                          "{1}. Sie liegt in {2}.bak.",
                                          "dockerd does not start with the new configuration ({0}), and the previous one could not be restored: " +
                                          "{1}. It is in {2}.bak.", failure.Message, restore.Message, DaemonConfigPath), field);
        }

        try
        {
            await StartCoreAsync(progress, CancellationToken.None);
        }
        catch (BusinessException again)
        {
            throw new BusinessException(F("dockerd startet mit der neuen Konfiguration nicht ({0}). Die vorige ist wiederhergestellt, aber auch mit ihr " +
                                          "startet die Engine nicht: {1}",
                                          "dockerd does not start with the new configuration ({0}). The previous one is restored, but the engine does not " +
                                          "start with it either: {1}", failure.Message, again.Message), field);
        }

        throw new BusinessException(F("dockerd startet mit dieser Konfiguration nicht ({0}) – ThixDock hat die vorige wiederhergestellt, die Engine " +
                                      "läuft wieder damit.",
                                      "dockerd does not start with this configuration ({0}) – ThixDock restored the previous one, the engine " +
                                      "runs with it again.", failure.Message), field);
    }

    private static void EnsureDaemonConfigEditable()
    {
        if (!CanEditDaemonConfig)
        {
            throw new BusinessException(T("Die Engine-Konfiguration der ThixDock-Engine lässt sich hier nur unter Windows bearbeiten (macOS: „colima start --edit thixdock“).", "The engine configuration of the ThixDock engine can only be edited here on Windows (macOS: “colima start --edit thixdock”)."));
        }

        if (!IsInstalled)
        {
            throw new BusinessException(T("Die ThixDock-Engine ist noch nicht eingerichtet.", "The ThixDock engine is not set up yet."));
        }
    }

    // ---- Plumbing -----------------------------------------------------------------------------------------------------

    private static async Task<bool> AnswersAsync(CancellationToken cancellationToken)
    {
        if (_answersForTests is { } answers)
        {
            return answers;
        }

        try
        {
            using var transport = DockerTransports.Create(Endpoint);
            using var client = new DockerClient(transport);
            return await client.PingAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException or System.Net.Sockets.SocketException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the engine runs now – asked so that it does not start the engine: on Windows only a running distribution is asked (a connection
    /// through "wsl -d" would boot a stopped one).
    /// </summary>
    private static async Task<bool> StillRunningAsync()
    {
        if (OperatingSystem.IsWindows() && !await IsDistributionRunningAsync(WslPath() ?? "wsl.exe", CancellationToken.None).ConfigureAwait(false))
        {
            return false;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            return await AnswersAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> IsDistributionRunningAsync(string wsl, CancellationToken cancellationToken)
    {
        var running = await ProcessRunner.RunAsync(wsl, ["--list", "--running", "--quiet"], cancellationToken: cancellationToken).ConfigureAwait(false);
        return ParseDistributionList(running.Output).Contains(DistributionName, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The names of "wsl --list --quiet". The wsl.exe of Windows (before the Store version) writes UTF-16 whatever WSL_UTF8 says: a NUL that
    /// is left between the letters is no part of a name.
    /// </summary>
    internal static IReadOnlyList<string> ParseDistributionList(string output) =>
        [.. output.Replace("\0", "", StringComparison.Ordinal).Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0)];

    private static void SetRunning()
    {
        SetState(ThixEngineState.Running, T("Läuft.", "Running."));
        PublishPipe();
        EngineService.Kick();
    }

    private static void PublishPipe()
    {
        if (!OperatingSystem.IsWindows() || !SettingsService.Get().PublishEnginePipe || _bridge is not null)
        {
            return;
        }

        var transport = DockerTransports.Create(Endpoint);
        var bridge = EngineBridge.TryStart("docker_engine", transport.ConnectAsync);
        _bridge = bridge;
        PublishedPipe = bridge?.PipeName;
    }

    private static void UnpublishPipe()
    {
        _bridge?.Dispose();
        _bridge = null;
        PublishedPipe = null;
    }

    /// <summary>The setting changed: serve the pipe or stop serving it.</summary>
    public static void ApplyPipeSetting()
    {
        if (SettingsService.Get().PublishEnginePipe && _state == ThixEngineState.Running)
        {
            PublishPipe();
        }
        else
        {
            UnpublishPipe();
        }
    }

    private static void SetState(ThixEngineState state, string message)
    {
        _state = state;
        _message = message;
        StateChanged?.Invoke(null, state);
    }

    private static void ForgetInstalled()
    {
        lock (Gate)
        {
            _installedCache = null;
        }
    }

    /// <summary>Tests: the engine as if it were in this state (no real WSL or Colima; it does not answer until <see cref="AnswersForTests"/> says so).</summary>
    internal static void UseStateForTests(ThixEngineState? state)
    {
        lock (Gate)
        {
            _installedCache = state is null ? null : state != ThixEngineState.NotInstalled;
            _installedRead = state is null ? DateTime.MinValue : DateTime.MaxValue.AddDays(-1);
        }

        _state = state ?? ThixEngineState.Unsupported;
        _answersForTests = state is null ? null : false;
        _daemonExitForTests = null;
        _daemon = null;
    }

    /// <summary>Tests: the exit code of a faked dockerd start that failed (null: it runs).</summary>
    private static int? _daemonExitForTests;

    /// <summary>Tests: whether the engine answers a ping (set after <see cref="UseStateForTests"/>).</summary>
    internal static bool AnswersForTests
    {
        set => _answersForTests = value;
    }

    private static bool? _answersForTests;

    private static string ColimaFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".colima", ColimaProfile);

    private static string? WslPath() => OperatingSystem.IsWindows()
        ? ProcessRunner.Find("wsl", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe"))
        : null;

    private static string? ColimaPath() => ProcessRunner.Find("colima", "/opt/homebrew/bin/colima", "/usr/local/bin/colima");

    private static string? BrewPath() => ProcessRunner.Find("brew", "/opt/homebrew/bin/brew", "/usr/local/bin/brew");

    /// <summary>The programs Colima calls (limactl, docker) live in Homebrew's folder, which a program started from the Finder does not have in its PATH.</summary>
    private static Dictionary<string, string> MacEnvironment() => new()
    {
        ["PATH"] = "/opt/homebrew/bin:/usr/local/bin:" + Environment.GetEnvironmentVariable("PATH"),
    };

    private static bool DistributionExists()
    {
        if (WslPath() is not { } wsl)
        {
            return false;
        }

        // synchronous on purpose (it is asked from the UI thread, at most every 10 seconds): no await that could wait for that thread
        if (ProcessRunner.ForTests is { } fake)
        {
            return ParseDistributionList(fake(wsl, ["--list", "--quiet"]).Output).Contains(DistributionName, StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var startInfo = new ProcessStartInfo(wsl, "--list --quiet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            startInfo.Environment["WSL_UTF8"] = "1";
            using var process = Process.Start(startInfo)!;
            // the bytes as they are (UTF-8 or UTF-16, ProcessRunner.Decode tells), read on the pool: nothing waits for this thread
            using var bytes = new MemoryStream();
            var output = Task.Run(() => process.StandardOutput.BaseStream.CopyToAsync(bytes));
            var error = Task.Run(() => process.StandardError.BaseStream.CopyToAsync(Stream.Null));
            if (!process.WaitForExit(5000) || !output.Wait(2000))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }

            error.Wait(1000);
            return ParseDistributionList(ProcessRunner.Decode(bytes.ToArray())).Contains(DistributionName, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            return false;
        }
    }
}
