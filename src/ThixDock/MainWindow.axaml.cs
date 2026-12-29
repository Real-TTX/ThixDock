using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;
using ThixDock.Core.Platform;
using ThixDock.Pages;

namespace ThixDock;

/// <summary>
/// The main window: the overview, containers, images, volumes, networks, stacks, templates, engines, registries, the settings and About in one
/// window (DESK-03/04). The engine shown is in the middle of the title bar; a click lists the engines to switch to. Closing the window only hides
/// it: ThixDock keeps running in the tray / menu bar (the ThixDock engine, the notifications). Keys: Ctrl/Cmd+1 … 9 the sections, +, settings,
/// +B fold the menu, F5 refresh the page.
/// </summary>
public partial class MainWindow : MatWindow
{
    private readonly Lazy<OverviewPage> _overview = new(() => new OverviewPage());
    private readonly Lazy<ContainersPage> _containers = new(() => new ContainersPage());
    private readonly Lazy<ImagesPage> _images = new(() => new ImagesPage());
    private readonly Lazy<VolumesPage> _volumes = new(() => new VolumesPage());
    private readonly Lazy<NetworksPage> _networks = new(() => new NetworksPage());
    private readonly Lazy<StacksPage> _stacks = new(() => new StacksPage());
    private readonly Lazy<TemplatesPage> _templates = new(() => new TemplatesPage());
    private readonly Lazy<EnginesPage> _engines = new(() => new EnginesPage());
    private readonly Lazy<RegistriesPage> _registries = new(() => new RegistriesPage());
    private readonly Lazy<SettingsPage> _settings = new(() => new SettingsPage());
    private readonly Lazy<AboutPage> _about = new(() => new AboutPage());
    private readonly MatNavItem _navOverview;
    private readonly MatNavItem _navContainers;
    private readonly MatNavItem _navImages;
    private readonly MatNavItem _navVolumes;
    private readonly MatNavItem _navNetworks;
    private readonly MatNavItem _navStacks;
    private readonly MatNavItem _navTemplates;
    private readonly MatNavItem _navEngines;
    private readonly MatNavItem _navRegistries;
    private readonly MatNavItem _navSettings;

    public MainWindow()
    {
        InitializeComponent();
        UseOwnTitleBar();
        var settings = SettingsService.Get();
        var defaults = new AppSettings();
        RestorePlacement(
            new MatWindowPlacement(settings.WindowX, settings.WindowY, settings.WindowWidth, settings.WindowHeight, MatWindowPlacement.ParseMode(settings.WindowMode)),
            new Size(defaults.WindowWidth, defaults.WindowHeight));

        TitleBar.Logo = Ui.Logo;
        TitleBar.CloseRequested += (_, e) =>
        {
            e.Handled = true;
            CloseToTrayOrExit();
        };

        var command = Ui.CommandKey.Name;
        _navOverview = new MatNavItem("dashboard", T("Übersicht", "Overview"), $"{command}+1");
        _navContainers = new MatNavItem("box", T("Container", "Containers"), $"{command}+2");
        _navImages = new MatNavItem("layers", "Images", $"{command}+3");
        _navVolumes = new MatNavItem("hard-drive", "Volumes", $"{command}+4");
        _navNetworks = new MatNavItem("network", T("Netzwerke", "Networks"), $"{command}+5");
        _navStacks = new MatNavItem("grid", "Stacks", $"{command}+6");
        _navTemplates = new MatNavItem("template", T("Vorlagen", "Templates"), $"{command}+7");
        _navEngines = new MatNavItem("server", "Engines", $"{command}+8");
        _navRegistries = new MatNavItem("registry", "Registries", $"{command}+9");
        _navSettings = new MatNavItem("settings", T("Einstellungen", "Settings"), $"{command}+,");
        Sidebar.Items.AddRange([_navOverview, _navContainers, _navImages, _navVolumes, _navNetworks, _navStacks, _navTemplates, _navEngines, _navRegistries]);
        Sidebar.Settings = _navSettings;
        Sidebar.Version = AppInfo.Version;
        Sidebar.Channel = AppInfo.Channel;
        Sidebar.TitleBar = TitleBar;
        Sidebar.IsFolded = settings.IsSidebarCollapsed;
        Sidebar.FoldShortcut = $"{command}+B";
        Sidebar.ItemInvoked += (_, item) => OnNavInvoked(item);
        Sidebar.AboutRequested += (_, _) => ShowAbout();
        Sidebar.UpdateRequested += (_, _) => ShowAbout();
        Sidebar.FoldChanged += (_, folded) =>
        {
            SettingsService.Remember(current => current with { IsSidebarCollapsed = folded });
            ApplySidebar();
        };
        AddToMenuFoot();

        EngineButton.Click += (_, _) => OpenEngineMenu();
        PlacementChanged += (_, placement) => SettingsService.Remember(current => current with
        {
            WindowX = placement.X,
            WindowY = placement.Y,
            WindowWidth = placement.Width,
            WindowHeight = placement.Height,
            WindowMode = placement.Mode.ToString(),
        });

        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, _) => LastActivity = DateTime.UtcNow, RoutingStrategies.Tunnel, handledEventsToo: true);
        UpdateCoordinator.Checked += (_, _) => Ui.Post(ApplySidebar);
        SyncService.StatusChanged += (_, _) => Ui.Post(RefreshCloudStatus);
        SettingsService.Changed += (_, _) => Ui.Post(RefreshCloudStatus);
        EngineService.StatusChanged += (_, _) => Ui.Post(RefreshEngine);
        ThixEngineService.StateChanged += (_, _) => Ui.Post(RefreshEngine);
        ApplySidebar();
        RefreshEngine();
        ShowOverview();
    }

    /// <summary>Set by App when the application ends: then the window really closes.</summary>
    public bool IsExiting { get; set; }

    /// <summary>When the window was last typed or clicked in (a full auto update waits while it is in use).</summary>
    public DateTime LastActivity { get; private set; } = DateTime.MinValue;

    public bool IsSidebarCollapsed => Sidebar.IsFolded;

    public Button SidebarToggle => Sidebar.FoldButton;

    /// <summary>The version at the foot of the menu (<c>Version 1.0.0 · release</c>, SETUP-07): it opens About.</summary>
    public Button VersionButton => Sidebar.VersionButton;

    public TextBlock CloudText { get; private set; } = null!;

    /// <summary>The engine in the title bar (tests): its name and its line.</summary>
    public string EngineHeader => $"{EngineName.Text} {EngineDetail.Text}".Trim();

    public OverviewPage OverviewPage => _overview.Value;

    public ContainersPage ContainersPage => _containers.Value;

    public ImagesPage ImagesPage => _images.Value;

    public VolumesPage VolumesPage => _volumes.Value;

    public NetworksPage NetworksPage => _networks.Value;

    public StacksPage StacksPage => _stacks.Value;

    public TemplatesPage TemplatesPage => _templates.Value;

    public EnginesPage EnginesPage => _engines.Value;

    public RegistriesPage RegistriesPage => _registries.Value;

    public SettingsPage SettingsPage => _settings.Value;

    public object? CurrentPage => PageHost.Content;

    private Button CloudStatus { get; set; } = null!;

    private Ellipse CloudDot { get; set; } = null!;

    public void ToggleSidebar() => Sidebar.IsFolded = !Sidebar.IsFolded;

    /// <summary>Tray, second start, Dock: show the window in front.</summary>
    public void ShowFromTray()
    {
        var wasHidden = !IsVisible;
        TrayBehavior.ApplyDock(windowShown: true);
        Show();
        if (wasHidden && PageHost.Content is IEnginePage page)
        {
            // the page stopped its streams when the window went to the tray
            page.Refresh();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        WindowActivation.BringToFront(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
    }

    public void ShowOverview() => Select(_navOverview, _overview.Value);

    /// <summary>The containers; one of them opened when given.</summary>
    public void ShowContainers(string? containerId = null)
    {
        Select(_navContainers, _containers.Value);
        if (containerId is not null)
        {
            _containers.Value.ShowDetails(containerId);
        }
    }

    /// <summary>The form "Container ausführen", filled from a spec when given (an image, a template).</summary>
    public void ShowRunForm(RunSpec? spec = null)
    {
        Select(_navContainers, _containers.Value);
        _containers.Value.ShowRun(spec);
    }

    /// <summary>The form "Image ziehen", with a reference filled in when given.</summary>
    public void ShowPullForm(string? reference = null)
    {
        Select(_navImages, _images.Value);
        _images.Value.ShowPull(reference);
    }

    public void ShowImages(string? imageId = null)
    {
        Select(_navImages, _images.Value);
        if (imageId is not null)
        {
            _images.Value.ShowDetails(imageId);
        }
    }

    public void ShowVolumes(string? volumeName = null)
    {
        Select(_navVolumes, _volumes.Value);
        if (volumeName is not null)
        {
            _volumes.Value.ShowDetails(volumeName);
        }
    }

    public void ShowNetworks(string? networkId = null)
    {
        Select(_navNetworks, _networks.Value);
        if (networkId is not null)
        {
            _networks.Value.ShowDetails(networkId);
        }
    }

    public void ShowStacks(string? stackName = null)
    {
        Select(_navStacks, _stacks.Value);
        if (stackName is not null)
        {
            _stacks.Value.ShowStack(stackName);
        }
    }

    public void ShowTemplates() => Select(_navTemplates, _templates.Value);

    /// <summary>The form of a new template with a spec (from "Als Vorlage speichern").</summary>
    public void ShowNewTemplate(RunSpec spec, string name)
    {
        Select(_navTemplates, _templates.Value);
        _templates.Value.ShowNew(spec, name);
    }

    public void ShowEngines() => Select(_navEngines, _engines.Value);

    public void ShowRegistries() => Select(_navRegistries, _registries.Value);

    public void ShowSettings(string? tab = null)
    {
        Select(_navSettings, _settings.Value);
        if (tab is not null)
        {
            _settings.Value.SelectTab(tab);
        }
    }

    public void ShowAbout()
    {
        Sidebar.Select(null);
        LeavePage(_about.Value);
        PageHost.Content = _about.Value;
    }

    /// <summary>The person closes the window. Not so when ThixDock ends, and when the system logs off or restarts: a window that stays open would refuse that for the whole computer.</summary>
    internal static bool HidesInsteadOfClosing(WindowCloseReason reason, bool isExiting) =>
        !isExiting && reason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown);

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // The X (and Alt+F4) only hides: ThixDock keeps running in the tray / menu bar – unless "Anwendung ins Tray minimieren" is off: then
        // it ends.
        if (HidesInsteadOfClosing(e.CloseReason, IsExiting))
        {
            e.Cancel = true;
            CloseToTrayOrExit();
        }

        base.OnClosing(e);
    }

    /// <summary>
    /// Raised when closing the window should end ThixDock ("Anwendung ins Tray minimieren" is off); App ends it. Tests listen here instead of
    /// ending the test host.
    /// </summary>
    public event EventHandler? ExitRequested;

    /// <summary>The X, Alt+F4 and Cmd+W: into the tray when "Anwendung ins Tray minimieren" is on (macOS: out of the Dock as well), else ThixDock ends.</summary>
    public void CloseToTrayOrExit()
    {
        if (!TrayBehavior.MinimizeToTray)
        {
            ExitRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        HideToTray();
        TrayBehavior.ApplyDock(windowShown: false);
    }

    /// <summary>The window goes to the tray: the page shown stops what it streams (it starts again in <see cref="ShowFromTray"/>).</summary>
    private void HideToTray()
    {
        if (PageHost.Content is IEnginePage page)
        {
            page.Leave();
        }

        Hide();
    }

    /// <summary>The page shown is replaced by <paramref name="next"/>: it is told so (it ends its streams).</summary>
    private void LeavePage(Control next)
    {
        if (PageHost.Content is IEnginePage page && !ReferenceEquals(page, next))
        {
            page.Leave();
        }
    }

    private void Select(MatNavItem item, Control page)
    {
        Sidebar.Select(item);
        LeavePage(page);
        PageHost.Content = page;
        if (page is IEnginePage enginePage)
        {
            enginePage.Refresh();
        }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        LastActivity = DateTime.UtcNow;
        var withCommand = e.KeyModifiers.HasFlag(Ui.CommandKey.Modifier);
        if (e.Key == Key.F5 && PageHost.Content is IEnginePage page)
        {
            e.Handled = true;
            page.Refresh();
            return;
        }

        if (!withCommand)
        {
            return;
        }

        Action? show = e.Key switch
        {
            Key.D1 => ShowOverview,
            Key.D2 => () => ShowContainers(),
            Key.D3 => () => ShowImages(),
            Key.D4 => () => ShowVolumes(),
            Key.D5 => () => ShowNetworks(),
            Key.D6 => () => ShowStacks(),
            Key.D7 => ShowTemplates,
            Key.D8 => ShowEngines,
            Key.D9 => ShowRegistries,
            Key.OemComma => () => ShowSettings(),
            Key.B when !e.KeyModifiers.HasFlag(KeyModifiers.Shift) => ToggleSidebar,
            _ => null,
        };
        if (show is not null)
        {
            e.Handled = true;
            show();
        }
    }

    private void OnNavInvoked(MatNavItem item)
    {
        if (item == _navSettings)
        {
            ShowSettings();
        }
        else if (item == _navContainers)
        {
            ShowContainers();
        }
        else if (item == _navImages)
        {
            ShowImages();
        }
        else if (item == _navVolumes)
        {
            ShowVolumes();
        }
        else if (item == _navNetworks)
        {
            ShowNetworks();
        }
        else if (item == _navStacks)
        {
            ShowStacks();
        }
        else if (item == _navTemplates)
        {
            ShowTemplates();
        }
        else if (item == _navEngines)
        {
            ShowEngines();
        }
        else if (item == _navRegistries)
        {
            ShowRegistries();
        }
        else
        {
            ShowOverview();
        }
    }

    // ---- The engine in the title bar --------------------------------------------------------------------------------------

    /// <summary>The engine shown: its name, its state as a dot, its version and the running containers.</summary>
    private void RefreshEngine()
    {
        var status = EngineService.Status;
        var target = status.Target ?? EngineService.Current;
        EngineName.Text = target?.Name ?? T("Keine Engine", "No engine");
        var (detail, token) = status.State switch
        {
            EngineState.Running when status.Info is { } info => (F("Docker {0} · {1}/{2} laufen", "Docker {0} · {1}/{2} running", info.ServerVersion, info.ContainersRunning, info.Containers), "Mat.Success"),
            EngineState.Running => (T("Läuft", "Running"), "Mat.Success"),
            EngineState.Connecting => (T("Verbinde …", "Connecting …"), "Mat.Warning"),
            EngineState.Stopped => (T("Gestoppt", "Stopped"), "Mat.TextFaint"),
            EngineState.NotSetUp => (T("Nicht eingerichtet", "Not set up"), "Mat.TextFaint"),
            EngineState.Unreachable => (T("Nicht erreichbar", "Unreachable"), "Mat.Danger"),
            _ => ("…", "Mat.TextFaint"),
        };
        if (target?.IsReadOnly == true || AccessPolicy.AreEnginesReadOnly)
        {
            detail += T(" · nur ansehen", " · read only");
        }

        EngineDetail.Text = detail;
        EngineDot.Use(Shape.FillProperty, token);
        ToolTip.SetTip(EngineButton, status.Message + "\n" + T("Klicken, um eine andere Engine zu wählen.", "Click to choose another engine."));
        AutomationProperties.SetName(EngineButton, $"Engine: {EngineName.Text}, {detail}");
        Title = target is null ? "ThixDock" : $"{target.Name} – ThixDock";
    }

    /// <summary>The engines to switch to, the chosen one with a check, and "Engines verwalten …".</summary>
    private void OpenEngineMenu()
    {
        var current = EngineService.Current?.Key;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var group in EngineService.Targets().GroupBy(target => target.Source))
        {
            if (menu.Items.Count > 0)
            {
                menu.Items.Add(new Separator());
            }

            foreach (var target in group)
            {
                var key = target.Key;
                var item = new MenuItem
                {
                    Header = new StackPanel
                    {
                        Spacing = 1,
                        Children =
                        {
                            new TextBlock { Text = target.Name, FontWeight = key == current ? FontWeight.SemiBold : FontWeight.Normal },
                            new TextBlock { Text = target.Description, FontSize = MatTokens.Type.FsXs }.Themed("MatText.Muted"),
                        },
                    },
                    Icon = new MatIcon { Icon = key == current ? "check" : "server", Size = 14 },
                };
                item.Click += (_, _) => SelectEngine(key);
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new Separator());
        if (!AccessPolicy.IsConfigurationLocked)
        {
            var addLocal = new MenuItem { Header = T("Lokale Engine hinzufügen …", "Add a local engine …"), Icon = new MatIcon { Icon = "plus", Size = 14 } };
            addLocal.Click += (_, _) =>
            {
                ShowEngines();
                EnginesPage.ShowAddLocalEngine();
            };
            menu.Items.Add(addLocal);
        }

        var manage = new MenuItem { Header = T("Engines verwalten …", "Manage engines …"), Icon = new MatIcon { Icon = "settings", Size = 14 } };
        manage.Click += (_, _) => ShowEngines();
        menu.Items.Add(manage);
        menu.ShowAt(EngineButton);
    }

    public void SelectEngine(string key)
    {
        try
        {
            EngineService.Select(key);
        }
        catch (BusinessException exception)
        {
            App.Instance.Notify("Engine", exception.Message, isWarning: true);
        }

        RefreshEngine();
        if (PageHost.Content is IEnginePage page)
        {
            page.Refresh();
        }
    }

    // ---- The foot of the menu ---------------------------------------------------------------------------------------------

    /// <summary>The cloud state at the foot of the menu (above the version); a waiting update is MatNav's own link.</summary>
    private void AddToMenuFoot()
    {
        CloudDot = new Ellipse { Width = 8, Height = 8, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -2, -1) };
        CloudText = new TextBlock { FontSize = MatTokens.Type.FsSm, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170 };
        CloudStatus = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 0),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 9,
                Children = { new Panel { Children = { new MatIcon { Icon = "cloud", Size = 18 }, CloudDot } }, CloudText },
            },
        }.Themed("MatButton.Ghost");
        CloudStatus.Click += (_, _) => ShowSettings(SettingsPage.CloudTab);
        Sidebar.Foot = new StackPanel { Spacing = 10, Margin = new Thickness(0, 12, 0, 10), Children = { CloudStatus } };
    }

    private void ApplySidebar()
    {
        var folded = IsSidebarCollapsed;
        CloudText.IsVisible = !folded;
        CloudStatus.HorizontalContentAlignment = folded ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        Sidebar.UpdateVersion = UpdateService.LastResult is { IsUpdateAvailable: true, Manifest: { } manifest } ? manifest.Version : null;
        RefreshCloudStatus();
    }

    private void RefreshCloudStatus()
    {
        var cloud = SettingsService.Get().Cloud;
        var status = SyncService.Status;
        (CloudText.Text, var dot) = status.State switch
        {
            CloudState.Online => (F("Synchronisiert · {0}", "Synced · {0}", cloud.UserName), "Mat.Success"),
            CloudState.Syncing => (T("Synchronisiere …", "Syncing …"), "Mat.Accent"),
            CloudState.Connecting => (T("Verbinde …", "Connecting …"), "Mat.Accent"),
            CloudState.Offline => (T("Cloud nicht erreichbar", "Cloud unreachable"), "Mat.Warning"),
            CloudState.SignedOut => (T("Abgemeldet – neu anmelden", "Signed out – sign in again"), "Mat.Danger"),
            _ => cloud.IsConnected ? (T("Cloud verbunden", "Cloud connected"), "Mat.Success") : (T("Mit Cloud verbinden", "Connect to the cloud"), (string?)null),
        };
        CloudDot.IsVisible = dot is not null;
        if (dot is not null)
        {
            CloudDot.Use(Shape.FillProperty, dot);
        }

        var tip = status.LastSync is { } last ? F("{0} (zuletzt {1:T})", "{0} (last {1:T})", status.Message, last) : status.Message;
        ToolTip.SetTip(CloudStatus, IsSidebarCollapsed ? $"{CloudText.Text}\n{tip}" : tip);
        AutomationProperties.SetName(CloudStatus, CloudText.Text);
    }
}

/// <summary>
/// A page that shows what the chosen engine has: the window asks it to show it again (switching to it, another engine, F5, back from the tray)
/// and tells it when it is left (another page, the tray), so it ends what it streams from the engine.
/// </summary>
public interface IEnginePage
{
    void Refresh();

    /// <summary>The window shows another page or went to the tray: end live streams (logs, stats, a terminal) until <see cref="Refresh"/>.</summary>
    void Leave()
    {
    }
}
