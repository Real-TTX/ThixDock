using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>What the ThixDock engine is doing.</summary>
public enum ThixEngineState
{
    Unsupported,
    NotInstalled,
    Installing,
    Stopped,
    Starting,
    Running,
    Stopping,
    Removing,
    Failed,
}

/// <summary>What a computer brings for the ThixDock engine.</summary>
public sealed record EngineRequirements(bool IsMet, string Message, bool CanInstallPrerequisite, string PrerequisiteAction = "");

/// <summary>
/// ThixDock's own Docker engine – so nobody needs Docker Desktop:
///   Windows: a WSL 2 distribution "ThixDock" made from the Alpine mini root file system (a few MB, from the Alpine mirror, checked by SHA-256)
///            with docker and docker compose from Alpine's packages. ThixDock starts dockerd in it and keeps it running while it runs; the engine
///            answers through "wsl -d ThixDock docker system dial-stdio" and – while the pipe is free – on \\.\pipe\docker_engine (EngineBridge),
///            so the docker program of a terminal reaches it too.
///   macOS:   a Colima machine "thixdock" (Lima, Apple's virtualization): colima, docker and docker-compose from Homebrew; CPUs, memory and disk
///            from the settings. The socket is ~/.colima/thixdock/docker.sock.
/// Setting up and removing need the policy to allow it (DisableEngineSetup).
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
                return new EngineRequirements(false, "Das Windows-Subsystem für Linux (WSL) fehlt. ThixDock kann es installieren (Administratorrechte, danach ein Neustart).", true, "wsl-install");
            }

            var status = await ProcessRunner.RunAsync(wsl, ["--status"], cancellationToken: cancellationToken);
            if (!status.Succeeded && status.Message.Contains("--install", StringComparison.OrdinalIgnoreCase))
            {
                return new EngineRequirements(false, "WSL ist noch nicht eingerichtet. ThixDock kann es installieren (Administratorrechte, danach ein Neustart).", true, "wsl-install");
            }

            return new EngineRequirements(true, "WSL 2 ist bereit.", false);
        }

        if (OperatingSystem.IsMacOS())
        {
            if (ColimaPath() is not null)
            {
                return new EngineRequirements(true, "Colima ist installiert.", false);
            }

            return BrewPath() is not null
                ? new EngineRequirements(true, "Homebrew ist da: ThixDock installiert Colima, docker und docker compose damit.", false)
                : new EngineRequirements(false, "Homebrew fehlt. Installiere es von brew.sh – danach richtet ThixDock die Engine ein.", false, "https://brew.sh");
        }

        return new EngineRequirements(false, "Die ThixDock-Engine gibt es für Windows und macOS.", false);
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
            throw new BusinessException($"WSL konnte nicht installiert werden ({exception.Message}).");
        }
    }

    // ---- Install -----------------------------------------------------------------------------------------------------

    /// <summary>Sets the engine up (every step goes to <paramref name="progress"/>), then starts it.</summary>
    public static async Task InstallAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureEngineSetupAllowed();
        if (!IsSupported)
        {
            throw new BusinessException("Die ThixDock-Engine gibt es für Windows und macOS.");
        }

        if (State is ThixEngineState.Installing or ThixEngineState.Removing)
        {
            throw new BusinessException("Die ThixDock-Engine wird gerade eingerichtet oder entfernt.");
        }

        var requirements = await CheckRequirementsAsync(cancellationToken);
        if (!requirements.IsMet)
        {
            throw new BusinessException(requirements.Message);
        }

        SetState(ThixEngineState.Installing, "Die ThixDock-Engine wird eingerichtet …");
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
            SetState(ThixEngineState.Stopped, "Eingerichtet.");
            Log.Info("ThixDock engine set up");
        }
        catch (Exception exception) when (exception is BusinessException or IOException or HttpRequestException or InvalidDataException or OperationCanceledException)
        {
            ForgetInstalled();
            SetState(IsInstalled ? ThixEngineState.Stopped : ThixEngineState.NotInstalled, exception is OperationCanceledException ? "Abgebrochen." : exception.Message);
            if (exception is BusinessException or OperationCanceledException)
            {
                throw;
            }

            throw new BusinessException($"Die Einrichtung ist fehlgeschlagen: {exception.Message}");
        }

        await StartAsync(progress, cancellationToken);
    }

    private static async Task InstallWslDistributionAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var wsl = WslPath() ?? throw new BusinessException("wsl.exe wurde nicht gefunden.");
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";
        Directory.CreateDirectory(AppPaths.EngineDirectory);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ThixDock");

        progress?.Report("Suche das aktuelle Alpine Linux …");
        var releases = await http.GetStringAsync($"{AlpineMirror}/{arch}/latest-releases.yaml", cancellationToken);
        var (file, sha256) = MiniRootFileSystem(releases);
        progress?.Report($"Lade {file} …");
        var archive = Path.Combine(AppPaths.EngineDirectory, file);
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
                File.Delete(archive);
                throw new BusinessException("Die heruntergeladene Datei ist nicht die, die Alpine veröffentlicht (SHA-256 stimmt nicht).");
            }
        }

        progress?.Report("Entpacke das Dateisystem …");
        var tar = Path.ChangeExtension(archive, null);
        await using (var source = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress))
        await using (var target = File.Create(tar))
        {
            await source.CopyToAsync(target, cancellationToken);
        }

        File.Delete(archive);
        progress?.Report("Lege die WSL-Distribution „ThixDock“ an …");
        var disk = Path.Combine(AppPaths.EngineDirectory, "disk");
        Directory.CreateDirectory(disk);
        var import = await ProcessRunner.RunAsync(wsl, ["--import", DistributionName, disk, tar, "--version", "2"], line => progress?.Report(line), cancellationToken: cancellationToken);
        File.Delete(tar);
        if (!import.Succeeded)
        {
            throw new BusinessException($"WSL hat die Distribution nicht angelegt: {import.Message}");
        }

        progress?.Report("Installiere docker und docker compose (Alpine-Pakete) …");
        var setup = await ProcessRunner.RunAsync(wsl, ["-d", DistributionName, "-u", "root", "--", "/bin/sh", "-c", SetupScript], line => progress?.Report(line),
            cancellationToken: cancellationToken);
        if (!setup.Succeeded)
        {
            await ProcessRunner.RunAsync(wsl, ["--unregister", DistributionName], cancellationToken: CancellationToken.None);
            throw new BusinessException($"Docker konnte in der Distribution nicht installiert werden: {setup.Message}");
        }

        // wsl.conf applies after a restart of the distribution
        await ProcessRunner.RunAsync(wsl, ["--terminate", DistributionName], cancellationToken: cancellationToken);
    }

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
        apk add --no-cache docker docker-cli-compose iptables ip6tables ca-certificates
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

    /// <summary>The script that starts dockerd in the distribution (it stays in the front: the process of ThixDock keeps the distribution alive).</summary>
    internal const string StartScript = """
        mount --make-rshared / 2>/dev/null || true
        if [ ! -e /sys/fs/cgroup/cgroup.controllers ] && [ ! -d /sys/fs/cgroup/memory ]; then mount -t cgroup2 cgroup2 /sys/fs/cgroup 2>/dev/null || true; fi
        rm -f /var/run/docker.pid /var/run/docker/containerd/containerd.pid
        exec dockerd --host=unix:///var/run/docker.sock
        """;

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

        throw new BusinessException("Alpine Linux nennt kein Mini-Root-Dateisystem (latest-releases.yaml).");
    }

    private static async Task InstallColimaAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (ColimaPath() is null)
        {
            var brew = BrewPath() ?? throw new BusinessException("Homebrew fehlt (brew.sh).");
            progress?.Report("Installiere colima, docker und docker-compose mit Homebrew …");
            var install = await ProcessRunner.RunAsync(brew, ["install", "colima", "docker", "docker-compose"], line => progress?.Report(line), environment: MacEnvironment(),
                cancellationToken: cancellationToken);
            if (!install.Succeeded)
            {
                throw new BusinessException($"Homebrew konnte Colima nicht installieren: {install.Message}");
            }
        }

        progress?.Report("Lege die virtuelle Maschine „thixdock“ an …");
    }

    // ---- Start and stop ----------------------------------------------------------------------------------------------

    /// <summary>Starts the engine and waits until it answers (at most two minutes).</summary>
    public static async Task StartAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        // macOS: the machine of Colima exists only after its first start
        if (!IsInstalled && !(OperatingSystem.IsMacOS() && ColimaPath() is not null))
        {
            throw new BusinessException("Die ThixDock-Engine ist noch nicht eingerichtet.");
        }

        if (await AnswersAsync(cancellationToken))
        {
            SetState(ThixEngineState.Running, "Läuft.");
            PublishPipe();
            EngineService.Kick();
            return;
        }

        ForgetInstalled();
        SetState(ThixEngineState.Starting, "Die ThixDock-Engine startet …");
        EngineService.Kick();
        if (OperatingSystem.IsWindows())
        {
            StartDaemon(progress);
        }
        else
        {
            var settings = SettingsService.Get();
            progress?.Report("Starte die virtuelle Maschine (das erste Mal dauert es ein paar Minuten) …");
            var start = await ProcessRunner.RunAsync(ColimaPath()!, ["start", ColimaProfile, "--runtime", "docker", "--cpu", settings.EngineCpus.ToString(),
                    "--memory", settings.EngineMemoryGb.ToString(), "--disk", settings.EngineDiskGb.ToString()], line => progress?.Report(line), environment: MacEnvironment(),
                cancellationToken: cancellationToken);
            if (!start.Succeeded)
            {
                SetState(ThixEngineState.Failed, $"Colima ist nicht gestartet: {start.Message}");
                throw new BusinessException(_message);
            }
        }

        for (var attempt = 0; attempt < 120; attempt++)
        {
            if (await AnswersAsync(cancellationToken))
            {
                SetState(ThixEngineState.Running, "Läuft.");
                PublishPipe();
                EngineService.Kick();
                Log.Info("ThixDock engine running");
                return;
            }

            if (_daemon is { HasExited: true } ended)
            {
                SetState(ThixEngineState.Failed, $"dockerd hat sich beendet (Code {ended.ExitCode}). Details im Protokoll der Engine ({EngineLogFile}).");
                throw new BusinessException(_message);
            }

            await Task.Delay(1000, cancellationToken);
        }

        SetState(ThixEngineState.Failed, "Die ThixDock-Engine antwortet nicht.");
        throw new BusinessException(_message);
    }

    /// <summary>The log of dockerd (Windows).</summary>
    public static string EngineLogFile => Path.Combine(AppPaths.EngineDirectory, "dockerd.log");

    private static void StartDaemon(IProgress<string>? progress)
    {
        progress?.Report("Starte dockerd in WSL …");
        var startInfo = new ProcessStartInfo(WslPath() ?? "wsl.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-d", DistributionName, "-u", "root", "--", "/bin/sh", "-c", StartScript })
        {
            startInfo.ArgumentList.Add(argument);
        }

        Directory.CreateDirectory(AppPaths.EngineDirectory);
        var log = new StreamWriter(EngineLogFile, append: true) { AutoFlush = true };
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => Write(log, e.Data);
        process.ErrorDataReceived += (_, e) => Write(log, e.Data);
        process.Exited += (_, _) =>
        {
            Log.Info($"dockerd ended ({process.ExitCode})");
            lock (Gate)
            {
                log.Dispose();
            }

            if (_state is ThixEngineState.Running or ThixEngineState.Starting)
            {
                SetState(ThixEngineState.Stopped, "Die ThixDock-Engine wurde beendet.");
                EngineService.Kick();
            }
        };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _daemon = process;
    }

    private static void Write(StreamWriter log, string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (Gate)
        {
            try
            {
                log.WriteLine(line);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>Stops the engine (every container in it stops too).</summary>
    public static async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!IsInstalled)
        {
            return;
        }

        SetState(ThixEngineState.Stopping, "Die ThixDock-Engine wird gestoppt …");
        UnpublishPipe();
        if (OperatingSystem.IsWindows())
        {
            await ProcessRunner.RunAsync(WslPath() ?? "wsl.exe", ["--terminate", DistributionName], cancellationToken: cancellationToken);
            try
            {
                if (_daemon is { HasExited: false } daemon)
                {
                    daemon.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
            }

            _daemon = null;
        }
        else
        {
            await ProcessRunner.RunAsync(ColimaPath() ?? "colima", ["stop", ColimaProfile], environment: MacEnvironment(), cancellationToken: cancellationToken);
        }

        SetState(ThixEngineState.Stopped, "Gestoppt.");
        EngineService.Kick();
    }

    /// <summary>Ends with ThixDock (when the setting says so): quick, without waiting for a confirmation.</summary>
    public static void StopOnExit()
    {
        UnpublishPipe();
        if (!SettingsService.Get().StopEngineOnExit || _state is not (ThixEngineState.Running or ThixEngineState.Starting))
        {
            return;
        }

        try
        {
            StopAsync().Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException exception)
        {
            Log.Warning($"Stopping the engine on exit: {exception.InnerException?.Message}");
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

        await StopAsync(cancellationToken);
        SetState(ThixEngineState.Removing, "Die ThixDock-Engine wird entfernt …");
        var result = OperatingSystem.IsWindows()
            ? await ProcessRunner.RunAsync(WslPath() ?? "wsl.exe", ["--unregister", DistributionName], cancellationToken: cancellationToken)
            : await ProcessRunner.RunAsync(ColimaPath() ?? "colima", ["delete", ColimaProfile, "--force"], environment: MacEnvironment(), cancellationToken: cancellationToken);
        ForgetInstalled();
        if (!result.Succeeded && IsInstalled)
        {
            SetState(ThixEngineState.Stopped, result.Message);
            throw new BusinessException($"Die Engine konnte nicht entfernt werden: {result.Message}");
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

        SetState(ThixEngineState.NotInstalled, "Entfernt.");
        EngineService.Kick();
    }

    /// <summary>At start: is the engine running already (ThixDock was ended without stopping it)? Starts it when the setting says so.</summary>
    public static async Task StartWithAppAsync()
    {
        if (!IsInstalled)
        {
            return;
        }

        if (await AnswersAsync(CancellationToken.None))
        {
            SetState(ThixEngineState.Running, "Läuft.");
            PublishPipe();
            EngineService.Kick();
            return;
        }

        if (!SettingsService.Get().StartEngineWithApp)
        {
            SetState(ThixEngineState.Stopped, "Gestoppt.");
            return;
        }

        try
        {
            await StartAsync();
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

    // ---- Plumbing -----------------------------------------------------------------------------------------------------

    private static async Task<bool> AnswersAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var transport = DockerTransports.Create(Endpoint);
            using var client = new DockerClient(transport);
            return await client.PingAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException or System.Net.Sockets.SocketException)
        {
            return false;
        }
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

    /// <summary>Tests: the engine as if it were in this state (no real WSL or Colima).</summary>
    internal static void UseStateForTests(ThixEngineState? state)
    {
        lock (Gate)
        {
            _installedCache = state is null ? null : state != ThixEngineState.NotInstalled;
            _installedRead = state is null ? DateTime.MinValue : DateTime.MaxValue.AddDays(-1);
        }

        _state = state ?? ThixEngineState.Unsupported;
    }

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
            return fake(wsl, ["--list", "--quiet"]).Output.Split('\n').Any(line => string.Equals(line.Trim().Trim('\0'), DistributionName, StringComparison.OrdinalIgnoreCase));
        }

        try
        {
            var startInfo = new ProcessStartInfo(wsl, "--list --quiet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            startInfo.Environment["WSL_UTF8"] = "1";
            using var process = Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }

            return output.Result.Split('\n').Any(line => string.Equals(line.Trim().Trim('\0'), DistributionName, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
