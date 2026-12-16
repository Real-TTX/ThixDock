namespace ThixDock.Core.Models;

public enum ThemeChoice
{
    System = 0,
    Light = 1,
    Dark = 2,
}

/// <summary>The settings of this computer (settings.json). Only <see cref="Business.SettingsService"/> writes them.</summary>
public sealed record AppSettings
{
    public static readonly IReadOnlyList<int> LogTailChoices = [100, 500, 1000, 5000, 0];
    public static readonly IReadOnlyList<int> StopTimeoutChoices = [5, 10, 30, 60];

    public ThemeChoice Theme { get; init; } = ThemeChoice.System;

    /// <summary>"Sprache" (Einstellungen › Allgemein): "de", "en" or null = like the system (MatDesktop's MatLanguage); takes effect at the next start.</summary>
    public string? Language { get; init; }

    /// <summary>
    /// "Anwendung ins Tray minimieren" (installer.json, Einstellungen › Allgemein): on, the icon in the tray (macOS: the menu bar, in the Dock
    /// only while the window is open) and closing the window only hides it; off, no tray icon, closing the window ends ThixDock and a start
    /// in the background shows the window. On by default: the tray shows the engine's state and the running containers.
    /// </summary>
    public bool MinimizeToTray { get; init; } = true;

    // ---- Engine ---------------------------------------------------------------------------------------------------

    /// <summary>The engine ThixDock shows (the key of an EngineTarget; empty: the first one that answers).</summary>
    public string SelectedEngine { get; init; } = "";

    /// <summary>The ThixDock engine starts with ThixDock (when it is set up).</summary>
    public bool StartEngineWithApp { get; init; } = true;

    /// <summary>The ThixDock engine stops when ThixDock ends ("Beenden").</summary>
    public bool StopEngineOnExit { get; init; } = true;

    /// <summary>Windows: the ThixDock engine answers on \\.\pipe\docker_engine (the docker program in a terminal reaches it) while that pipe is free.</summary>
    public bool PublishEnginePipe { get; init; } = true;

    /// <summary>macOS: CPUs of the ThixDock engine's virtual machine.</summary>
    public int EngineCpus { get; init; } = 4;

    /// <summary>macOS: memory of the ThixDock engine's virtual machine in GiB.</summary>
    public int EngineMemoryGb { get; init; } = 8;

    /// <summary>macOS: disk of the ThixDock engine's virtual machine in GiB.</summary>
    public int EngineDiskGb { get; init; } = 100;

    // ---- Containers -----------------------------------------------------------------------------------------------

    /// <summary>How many lines of a log are read first (0: all).</summary>
    public int LogTail { get; init; } = 500;

    /// <summary>Seconds a container gets to stop before Docker kills it.</summary>
    public int StopTimeoutSeconds { get; init; } = 10;

    /// <summary>A notification when a container ends with an error that nobody stopped (TRAY-04).</summary>
    public bool NotifyContainerFailures { get; init; } = true;

    /// <summary>The address a published port opens in the browser (the computer of a remote engine has its own).</summary>
    public string BrowserHost { get; init; } = "localhost";

    // ---- Updates --------------------------------------------------------------------------------------------------

    public bool CheckForUpdates { get; init; } = true;

    /// <summary>Full auto update: install new versions without asking (on by default, the setup offers it).</summary>
    public bool InstallUpdatesAutomatically { get; init; } = true;

    // ---- Remembered -----------------------------------------------------------------------------------------------

    /// <summary>The normal size of the main window (device-independent pixels; also while it is maximised: the size it goes back to).</summary>
    public double WindowWidth { get; init; } = 1360;

    public double WindowHeight { get; init; } = 860;

    /// <summary>
    /// Where the main window was: its top left corner in the units of the desktop (MatDesktop's MatWindowPlacement), null when it was never
    /// placed (it starts centred). At the start MatDesktop checks it against the screens connected now.
    /// </summary>
    public int? WindowX { get; init; }

    public int? WindowY { get; init; }

    /// <summary>How the main window was shown: Normal, Maximized or FullScreen (MatWindowMode; it starts so again).</summary>
    public string WindowMode { get; init; } = "Normal";

    /// <summary>The menu at the left of the main window is folded to its icons.</summary>
    public bool IsSidebarCollapsed { get; init; }

    /// <summary>
    /// The install options of this installation are set (by the setup, "--configure", or the first start of a Mac bundle): the defaults of
    /// installer.json are never applied again over what the user chose since.
    /// </summary>
    public bool InstallOptionsApplied { get; init; }

    /// <summary>
    /// macOS: these settings were begun by a ThixDock that was not installed (started from the disk image or a translocated copy). They are
    /// no sign of an earlier installation: the first start from "Programme" still applies the defaults of installer.json.
    /// </summary>
    public bool CreatedByTrialRun { get; init; }

    /// <summary>The secrets of this device (registry passwords), protected for this user (Windows DPAPI; macOS: the Keychain, here empty).</summary>
    public IReadOnlyDictionary<string, string> ProtectedSecrets { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The key file and certificate folder of each saved connection on this device (key: the connection's id). Paths of this device: they are
    /// never part of the synced record, so every device keeps its own.
    /// </summary>
    public IReadOnlyDictionary<string, DeviceFiles> ConnectionFiles { get; init; } = new Dictionary<string, DeviceFiles>();

    /// <summary>The engines of this computer the user added (only <see cref="Business.LocalEngineService"/> writes them); never synced.</summary>
    public IReadOnlyList<LocalEngine> LocalEngines { get; init; } = [];

    public CloudSettings Cloud { get; init; } = new();
}

/// <summary>The files a saved connection uses on this device: the SSH key file, the TLS certificate folder (empty: none).</summary>
public sealed record DeviceFiles(string KeyFile = "", string CertificateFolder = "");

/// <summary>The connection to MatCloud. The device token is stored protected (DPAPI / Keychain), not in here.</summary>
public sealed record CloudSettings
{
    /// <summary>The address of the cloud, e.g. https://cloud.example.com. Empty = not connected.</summary>
    public string ServerUrl { get; init; } = "";

    public string UserName { get; init; } = "";

    public string DisplayName { get; init; } = "";

    public string DeviceName { get; init; } = "";

    public long DeviceId { get; init; }

    /// <summary>The highest revision of the account this computer has applied.</summary>
    public long LastRevision { get; init; }

    /// <summary>The device token, protected for this user (Windows DPAPI); on macOS it lives in the Keychain.</summary>
    public string ProtectedToken { get; init; } = "";

    public bool IsConnected => ServerUrl.Length > 0 && DeviceId > 0;
}
