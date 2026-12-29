using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Tray;

/// <summary>
/// The icon in the notification area (Windows) or the menu bar (macOS), with MatDesktop's tray (TRAY-01 … TRAY-04):
/// the menu in the order of every Mat tray – "ThixDock 1.0.0", the state in words, "ThixDock öffnen", ThixDock's own items (the engine shown,
/// start or stop the ThixDock engine, the running containers, run a container), "Einstellungen …", "Log-Ordner öffnen",
/// "Update installieren …" while one waits, "Beenden". The state is the dot of the icon: the engine runs green, connects amber, unreachable red.
/// Windows: a left click opens the window, the right button the menu; macOS: every click opens the menu.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const int ContainersInMenu = 8;

    /// <summary>How long a burst of engine events and status changes is gathered before the running containers are listed once.</summary>
    private static readonly TimeSpan ReloadDelay = TimeSpan.FromMilliseconds(300);

    private readonly App _app;
    private readonly MatTrayMenu _menu;
    private readonly MatTray _tray;
    private readonly DispatcherTimer _reloadTimer = new() { Interval = ReloadDelay };
    private IReadOnlyList<ContainerInfo> _running = [];
    private bool _updateAvailable;
    private bool _disposed;
    private int _refreshPosted;
    private int _loadNumber;

    public TrayIcon(App app)
    {
        _reloadTimer.Tick += async (_, _) =>
        {
            _reloadTimer.Stop();
            await LoadRunningAsync();
        };
        _app = app;
        _menu = new MatTrayMenu(AppInfo.ProductName, AppInfo.Version, () => _app.ExitApplication())
        {
            Open = () => _app.ShowMainWindow(),
            Settings = () => _app.ShowMainWindow(window => window.ShowSettings()),
            LogFolder = () => Ui.OpenExternal(AppPaths.LogDirectory),
        };
        Update();
        _tray = new MatTray(app, _menu, Mark());
        _tray.MenuOpening += (_, _) => Update();
        EngineService.StatusChanged += OnStatusChanged;
        ThixEngineService.StateChanged += OnEngineStateChanged;
        EngineEvents.Happened += OnEngineEvent;
        _ = LoadRunningAsync();
    }

    /// <summary>The model of the menu (MatTray builds the menu from it).</summary>
    public MatTrayMenu Menu => _menu;

    /// <summary>The state of the tray from the engine shown.</summary>
    public static MatState State => EngineService.Status.State switch
    {
        EngineState.Running => MatState.Running,
        EngineState.Connecting or EngineState.Unknown => MatState.Waiting,
        EngineState.NotSetUp => MatState.NotSetUp,
        _ => MatState.Stopped,
    };

    /// <summary>The mark the tray icons are drawn from: the logo on Windows, the template image (black on transparent) on macOS.</summary>
    public static Bitmap Mark(bool? template = null) =>
        new(AssetLoader.Open(new Uri((template ?? OperatingSystem.IsMacOS()) ? "avares://ThixDock/Assets/tray-macos.png" : "avares://ThixDock/Assets/logo-64.png")));

    public void SetUpdateAvailable(bool available)
    {
        _updateAvailable = available;
        Refresh();
    }

    /// <summary>A notification of ThixDock's own (TRAY-04: only for what the user did not cause); a click opens the window.</summary>
    public void ShowNotification(string title, string text, bool isWarning = false, Action<MainWindow>? navigate = null) =>
        MatNotification.Show(title, text, isWarning, () => _app.ShowMainWindow(navigate));

    public void Dispose()
    {
        _disposed = true;
        _reloadTimer.Stop();
        EngineService.StatusChanged -= OnStatusChanged;
        ThixEngineService.StateChanged -= OnEngineStateChanged;
        EngineEvents.Happened -= OnEngineEvent;
        _tray.Dispose();
    }

    /// <summary>The engine's state changed (any thread): the running containers are listed again (the engine may be another one) and the menu follows.</summary>
    private void OnStatusChanged(object? sender, EngineStatus status) => Ui.Post(ScheduleRunningReload);

    /// <summary>The ThixDock engine started or stopped (any thread): the menu follows (its start/stop item).</summary>
    private void OnEngineStateChanged(object? sender, ThixEngineState state) => PostRefresh();

    /// <summary>A container started, ended, vanished, paused (any thread): the running containers are listed again.</summary>
    private void OnEngineEvent(object? sender, EngineEvent engineEvent)
    {
        if (engineEvent.Type == "container" && engineEvent.Action is "start" or "die" or "destroy" or "pause" or "unpause")
        {
            Ui.Post(ScheduleRunningReload);
        }
    }

    /// <summary>
    /// Lists the running containers a moment from now (UI thread): a burst of events (compose up, a restart) or a status change makes one load,
    /// and the menu shows at once what the engine's state is.
    /// </summary>
    private void ScheduleRunningReload()
    {
        if (_disposed)
        {
            return;
        }

        _reloadTimer.Stop();
        _reloadTimer.Start();
        Refresh();
    }

    /// <summary>
    /// Lists the running containers (UI thread). Only the newest load counts: an older one that answers later (it read an older state) is
    /// dropped, so the menu never goes back to a stale list.
    /// </summary>
    internal async Task LoadRunningAsync()
    {
        var load = ++_loadNumber;
        List<ContainerInfo> running;
        try
        {
            var containers = EngineService.Status.IsRunning ? await ContainerService.ListAsync() : [];
            running = containers.Where(container => container.IsRunning).OrderBy(container => container.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (BusinessException)
        {
            running = [];
        }

        if (load != _loadNumber || _disposed)
        {
            return;
        }

        _running = running;
        Refresh();
    }

    /// <summary>Something changed (any thread): the menu and the icon follow, once for many changes in a row.</summary>
    private void PostRefresh()
    {
        if (Interlocked.Exchange(ref _refreshPosted, 1) == 1)
        {
            return;
        }

        Ui.Post(() =>
        {
            Interlocked.Exchange(ref _refreshPosted, 0);
            Refresh();
        });
    }

    private void Refresh()
    {
        Update();
        _tray.Refresh();
    }

    /// <summary>The model: the state, ThixDock's own items and whether an update waits.</summary>
    private void Update()
    {
        var status = EngineService.Status;
        var target = status.Target ?? EngineService.Current;
        _menu.State = State;
        _menu.TooltipText = target is null ? T("Keine Engine", "No engine") : status.IsRunning && status.Info is { } info
            ? F("{0}: {1} von {2} Containern laufen", "{0}: {1} of {2} containers running", target.Name, info.ContainersRunning, info.Containers)
            : $"{target.Name}: {status.Message}";
        _menu.InstallUpdate = _updateAvailable ? () => _app.ShowMainWindow(window => window.ShowSettings(Pages.SettingsPage.UpdatesTab)) : null;
        _menu.ClearOwn();

        _menu.AddOwn(target is not null ? $"Engine: {target.Name}" : ThixEngineService.IsSupported ? T("Engine einrichten …", "Set up an engine …") : "Engines …", () => _app.ShowMainWindow(window => window.ShowEngines()));
        if (ThixEngineService.IsInstalled && AccessPolicy.CanStartStopEngine)
        {
            if (ThixEngineService.State is ThixEngineState.Running or ThixEngineState.Starting)
            {
                _menu.AddOwn(T("ThixDock-Engine stoppen", "Stop the ThixDock engine"), () => _ = RunEngineAsync(stop: true));
            }
            else if (ThixEngineService.State is ThixEngineState.Stopped or ThixEngineState.Failed)
            {
                _menu.AddOwn(T("ThixDock-Engine starten", "Start the ThixDock engine"), () => _ = RunEngineAsync(stop: false));
            }
        }

        if (_running.Count > 0)
        {
            _menu.AddOwnSeparator();
            foreach (var container in _running.Take(ContainersInMenu))
            {
                var id = container.Id;
                _menu.AddOwn(Short(container.Name), () => _app.ShowMainWindow(window => window.ShowContainers(id)));
            }

            if (_running.Count > ContainersInMenu)
            {
                _menu.AddOwn(F("… und {0} weitere", "… and {0} more", _running.Count - ContainersInMenu), () => _app.ShowMainWindow(window => window.ShowContainers()));
            }
        }

        _menu.AddOwnSeparator();
        _menu.AddOwn(T("Container ausführen …", "Run a container …"), () => _app.ShowMainWindow(window => window.ShowRunForm()));
    }

    private async Task RunEngineAsync(bool stop)
    {
        try
        {
            if (stop)
            {
                await ThixEngineService.StopAsync();
            }
            else
            {
                await ThixEngineService.StartAsync();
            }
        }
        catch (BusinessException exception)
        {
            ShowNotification(T("ThixDock-Engine", "ThixDock engine"), exception.Message, isWarning: true, navigate: window => window.ShowEngines());
        }
    }

    private static string Short(string title) => title.Length <= 40 ? title : title[..39] + "…";
}
