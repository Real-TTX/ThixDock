using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MatCloud.Contract;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>
/// The settings. Every change goes through the business layer (SettingsService, AutostartService, SyncService,
/// UpdateService), which checks values and policies; an error is shown at its field or above the tabs.
/// </summary>
public partial class SettingsPage : UserControl
{
    public const string GeneralTab = "general";
    public const string CloudTab = "cloud";
    public const string UpdatesTab = "updates";
    public const string EngineTab = "engine";
    public const string ContainersTab = "containers";

    private static string AutoInstallDescription =>
        T("Full-Auto-Update: neue Versionen werden ohne Rückfrage installiert, ThixDock startet danach neu im Hintergrund.", "Full auto-update: new versions are installed without asking, ThixDock then restarts in the background.");

    private static string AutoInstallNeedsChecksDescription =>
        T("Nur zusammen mit „Automatisch nach Updates suchen“: ohne die Suche findet ThixDock keine neue Version und installiert nichts von selbst.",
          "Only together with “Check for updates automatically”: without the checks ThixDock finds no new version and installs nothing by itself.");

    private bool _isLoading;
    private UpdateManifest? _availableUpdate;
    private CancellationTokenSource? _browserSignIn;
    private string? _browserAddress;

    public SettingsPage()
    {
        InitializeComponent();
        LogTailChoice.ItemsSource = AppSettings.LogTailChoices.Select(lines => lines == 0 ? T("Alle", "All") : F("{0:N0} Zeilen", "{0:N0} lines", lines)).ToList();
        StopTimeoutChoice.ItemsSource = AppSettings.StopTimeoutChoices.Select(seconds => F("{0} Sekunden", "{0} seconds", seconds)).ToList();
        if (OperatingSystem.IsLinux())
        {
            // no engine of its own there (ThixEngineService.IsSupported): ThixDock uses the Docker of the system
            EngineTabItem.IsVisible = false;
            AutostartRow.Description = T("ThixDock startet unsichtbar im Infobereich.", "ThixDock starts hidden in the notification area.");
        }

        PipeRow.IsVisible = OperatingSystem.IsWindows();
        PipeRow.Description = T(@"Windows: die Engine antwortet unter \\.\pipe\docker_engine – „docker ps“ im Terminal erreicht sie, solange Docker Desktop nicht läuft.",
            @"Windows: the engine answers at \\.\pipe\docker_engine – “docker ps” in a terminal reaches it while Docker Desktop is not running.");
        PolicyText.Text = T(@"Administratoren können ThixDock per Richtlinie einschränken (LockConfiguration, DisableCloud, DisableUpdates, ReadOnlyEngines, DisableRemoteEngines, DisableEngineSetup) – unter Windows in HKLM\SOFTWARE\Policies\ThixDock, unter macOS per Konfigurationsprofil info.schmoldt.thixdock.",
            @"Administrators can restrict ThixDock by policy (LockConfiguration, DisableCloud, DisableUpdates, ReadOnlyEngines, DisableRemoteEngines, DisableEngineSetup) – on Windows in HKLM\SOFTWARE\Policies\ThixDock, on macOS with the configuration profile info.schmoldt.thixdock.");
        MacResources.IsVisible = OperatingSystem.IsMacOS();

        AutostartSwitch.IsCheckedChanged += (_, _) => Apply(() =>
        {
            if (AutostartSwitch.IsChecked == true)
            {
                AutostartService.Enable(App.ExecutablePath);
            }
            else
            {
                AutostartService.Disable();
            }
        });
        TrayRow.Description = TrayBehavior.Description;
        TraySwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { MinimizeToTray = TraySwitch.IsChecked == true }));
        ThemeChoice.SelectionChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { Theme = (ThemeChoice)Math.Max(0, ThemeChoice.SelectedIndex) }));
        LanguageRow.LanguageChanged += (_, language) => Apply(() => SettingsService.Update(settings => settings with { Language = language }));
        LanguageRow.RestartRequested += (_, _) => App.Instance.Restart();
        NotifySwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { NotifyContainerFailures = NotifySwitch.IsChecked == true }));
        StartEngineSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { StartEngineWithApp = StartEngineSwitch.IsChecked == true }));
        StopEngineSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { StopEngineOnExit = StopEngineSwitch.IsChecked == true }));
        PipeSwitch.IsCheckedChanged += (_, _) => Apply(() =>
        {
            SettingsService.Update(settings => settings with { PublishEnginePipe = PipeSwitch.IsChecked == true });
            ThixEngineService.ApplyPipeSetting();
        });
        CpusBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { EngineCpus = (int)(CpusBox.Value ?? 1) }));
        MemoryBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { EngineMemoryGb = (int)(MemoryBox.Value ?? 1) }));
        DiskBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { EngineDiskGb = (int)(DiskBox.Value ?? 10) }));
        LogTailChoice.SelectionChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { LogTail = AppSettings.LogTailChoices[Math.Max(0, LogTailChoice.SelectedIndex)] }));
        StopTimeoutChoice.SelectionChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { StopTimeoutSeconds = AppSettings.StopTimeoutChoices[Math.Max(0, StopTimeoutChoice.SelectedIndex)] }));
        BrowserHostBox.LostFocus += (_, _) =>
        {
            if ((BrowserHostBox.Text ?? "").Trim() != SettingsService.Get().BrowserHost)
            {
                Apply(() => SettingsService.Update(settings => settings with { BrowserHost = (BrowserHostBox.Text ?? "").Trim() }));
            }
        };
        CheckUpdatesSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { CheckForUpdates = CheckUpdatesSwitch.IsChecked == true }));
        AutoInstallSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { InstallUpdatesAutomatically = AutoInstallSwitch.IsChecked == true }));

        SettingsService.Changed += (_, _) => Ui.Post(Load);
        SyncService.StatusChanged += (_, _) => Ui.Post(LoadCloud);
        UpdateCoordinator.Checked += (_, result) => ShowUpdateResult(result);
        Load();
    }

    /// <summary>Engine: the configuration of dockerd (daemon.json) of the ThixDock engine.</summary>
    public DaemonConfigSection DaemonConfigSection => DaemonConfig;

    /// <summary>Engine: the docker programs of this computer (docker, compose, buildx).</summary>
    public DockerToolsSection DockerToolsSection => DockerTools;

    /// <summary>A sign-in in the browser is waiting for its confirmation (the main window stays open meanwhile).</summary>
    public bool IsSigningInInBrowser => _browserSignIn is not null;

    public void SelectTab(string tab) => Tabs.SelectedItem = tab switch
    {
        CloudTab => CloudTabItem,
        UpdatesTab => UpdatesTabItem,
        EngineTab => EngineTabItem,
        ContainersTab => ContainersTabItem,
        _ => GeneralTabItem,
    };

    /// <summary>Shows the stored settings (again after every change, also from the tray or the sidebar).</summary>
    private void Load()
    {
        _isLoading = true;
        try
        {
            var settings = SettingsService.Get();
            var locked = AccessPolicy.IsConfigurationLocked;
            PolicyNote.IsVisible = locked || AccessPolicy.IsCloudDisabled || AccessPolicy.AreUpdatesDisabled;

            AutostartSwitch.IsChecked = AutostartService.IsEnabled();
            AutostartSwitch.IsEnabled = AutostartService.IsSupported && !locked;
            TraySwitch.IsChecked = settings.MinimizeToTray;
            ThemeChoice.SelectedIndex = (int)settings.Theme;
            LanguageRow.Show(settings.Language);
            NotifySwitch.IsChecked = settings.NotifyContainerFailures;
            StartEngineSwitch.IsChecked = settings.StartEngineWithApp;
            StopEngineSwitch.IsChecked = settings.StopEngineOnExit;
            PipeSwitch.IsChecked = settings.PublishEnginePipe;
            CpusBox.Value = settings.EngineCpus;
            MemoryBox.Value = settings.EngineMemoryGb;
            DiskBox.Value = settings.EngineDiskGb;
            LogTailChoice.SelectedIndex = AppSettings.LogTailChoices.ToList().IndexOf(settings.LogTail);
            StopTimeoutChoice.SelectedIndex = AppSettings.StopTimeoutChoices.ToList().IndexOf(settings.StopTimeoutSeconds);
            if (!BrowserHostBox.IsFocused)
            {
                BrowserHostBox.Text = settings.BrowserHost;
            }

            foreach (var control in new Control[] { TraySwitch, ThemeChoice, LanguageRow, NotifySwitch, StartEngineSwitch, StopEngineSwitch, PipeSwitch, CpusBox, MemoryBox, DiskBox, LogTailChoice,
                         StopTimeoutChoice, BrowserHostBox, CheckUpdatesSwitch, AutoInstallSwitch })
            {
                control.IsEnabled = !locked;
            }

            CheckUpdatesSwitch.IsChecked = settings.CheckForUpdates;
            // the full auto update rides on the checks: without them it shows off (and says why), the stored choice stays for later
            AutoInstallSwitch.IsChecked = UpdateService.InstallsAutomatically(settings);
            AutoInstallRow.Description = settings.CheckForUpdates ? AutoInstallDescription : AutoInstallNeedsChecksDescription;
            InstalledVersionText.Text = MatVersion.Value(AppInfo.Version, AppInfo.Channel);
            ChannelText.Text = AppInfo.Channel switch
            {
                "release" => "Release (Branch main)",
                "nightly" => "Nightly (Branch dev)",
                _ => T("Lokaler Build – keine Updates", "Local build – no updates"),
            };
            LastCheckText.Text = UpdateService.LastCheck is { } last ? Ui.FormatDateTime(last) : "–";
            CheckUpdateButton.IsEnabled = UpdateService.CanUpdate;
            CheckUpdatesSwitch.IsEnabled = UpdateService.CanUpdate && !locked;
            LauncherManagedCard.IsVisible = LauncherLink.IsManaged;
            AutoInstallSwitch.IsEnabled = UpdateService.CanUpdate && !locked && settings.CheckForUpdates;

            DaemonConfig.Update();
            DataFolderRow.Description = AppPaths.DataDirectory;
            LogFolderRow.Description = AppPaths.LogDirectory;
            LoadCloud();
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void LoadCloud()
    {
        var cloud = SettingsService.Get().Cloud;
        var status = SyncService.Status;
        CloudLogin.IsVisible = !cloud.IsConnected;
        CloudConnected.IsVisible = cloud.IsConnected;
        CloudLogin.IsEnabled = !AccessPolicy.IsCloudDisabled;
        if (AccessPolicy.IsCloudDisabled)
        {
            CloudMessage.Show(T("Von deiner Organisation festgelegt: die Cloud-Synchronisierung ist ausgeschaltet (Richtlinie DisableCloud).", "Set by your organization: cloud sync is turned off (policy DisableCloud)."), InfoSeverity.Warning);
        }
        else if (status.State == CloudState.SignedOut)
        {
            CloudMessage.Show(status.Message, InfoSeverity.Warning);
        }

        if (!cloud.IsConnected)
        {
            if (string.IsNullOrEmpty(ServerUrlBox.Text))
            {
                ServerUrlBox.Text = cloud.ServerUrl.Length > 0 ? cloud.ServerUrl : SyncService.DefaultServerUrl;
            }

            if (string.IsNullOrEmpty(UserNameBox.Text))
            {
                UserNameBox.Text = cloud.UserName;
            }

            if (string.IsNullOrEmpty(DeviceNameBox.Text))
            {
                DeviceNameBox.Text = cloud.DeviceName.Length > 0 ? cloud.DeviceName : AppInfo.MachineName;
            }

            return;
        }

        ServerUrlBox.Text = cloud.ServerUrl; // not shown now: after signing out the sign-in starts with it
        CloudServerText.Text = cloud.ServerUrl;
        CloudAccountText.Text = cloud.DisplayName.Length > 0 && cloud.DisplayName != cloud.UserName ? $"{cloud.DisplayName} ({cloud.UserName})" : cloud.UserName;
        CloudDeviceText.Text = cloud.DeviceName;
        CloudStateText.Text = status.Message;
        CloudLastSyncText.Text = status.LastSync is { } last ? Ui.FormatDateTime(last) : "–";
    }

    private void Apply(Action change)
    {
        if (_isLoading)
        {
            return;
        }

        try
        {
            FormErrors.ShowError(this, null, "");
            PageMessage.Hide();
            change();
        }
        catch (BusinessException exception)
        {
            ShowError(exception.Message, exception.Field);
            Load();
        }
    }

    private async Task ApplyAsync(Func<Task> change)
    {
        try
        {
            FormErrors.ShowError(this, null, "");
            PageMessage.Hide();
            await change();
        }
        catch (BusinessException exception)
        {
            ShowError(exception.Message, exception.Field);
            Load();
        }
    }

    private void ShowError(string message, string? field)
    {
        if (!FormErrors.ShowError(this, field, message))
        {
            PageMessage.Show(message, InfoSeverity.Error);
        }
    }

    /// <summary>The first way: MatCloud shows a code, the browser opens, the person confirms it there; ThixDock waits (Abbrechen ends it).</summary>
    private async void OnBrowserConnectClick(object? sender, RoutedEventArgs e)
    {
        if (_browserSignIn is not null)
        {
            return;
        }

        CloudMessage.Hide();
        FormErrors.ShowError(this, null, "");
        _browserSignIn = new CancellationTokenSource();
        ServerUrlBox.IsEnabled = DeviceNameBox.IsEnabled = BrowserConnectButton.IsEnabled = ShowPasswordSignInButton.IsEnabled = false;
        try
        {
            if (await SyncService.ConnectInBrowserAsync(ServerUrlBox.Text ?? "", DeviceNameBox.Text ?? "", start => Ui.Post(() => ShowBrowserCode(start)),
                    Ui.OpenExternal, _browserSignIn.Token))
            {
                CloudMessage.Show(T("Verbunden. Deine Verbindungen, Vorlagen und Stacks werden jetzt mit der Cloud abgeglichen.", "Connected. Your connections, templates and stacks are now synced with the cloud."), InfoSeverity.Success);
            }
        }
        catch (BusinessException exception)
        {
            if (!FormErrors.ShowError(this, exception.Field, exception.Message))
            {
                CloudMessage.Show(exception.Message, InfoSeverity.Error);
            }
        }
        finally
        {
            _browserSignIn.Dispose();
            _browserSignIn = null;
            ServerUrlBox.IsEnabled = DeviceNameBox.IsEnabled = BrowserConnectButton.IsEnabled = ShowPasswordSignInButton.IsEnabled = true;
            ShowSignInWay(password: false);
            LoadCloud();
        }
    }

    /// <summary>The code of a started sign-in in the browser, big, with the hint to confirm it there.</summary>
    internal void ShowBrowserCode(DeviceLinkStart start)
    {
        _browserAddress = start.VerificationUrl;
        BrowserCodeText.Text = start.Code;
        BrowserSignIn.IsVisible = PasswordSignIn.IsVisible = false;
        BrowserCode.IsVisible = true;
        FocusAfterLayout(CancelLinkButton);
    }

    /// <summary>The way to sign in: in the browser (first) or with user name and password (second).</summary>
    internal void ShowSignInWay(bool password)
    {
        BrowserCode.IsVisible = false;
        BrowserSignIn.IsVisible = !password;
        PasswordSignIn.IsVisible = password;
        BrowserConnectButton.IsDefault = !password;
        ConnectButton.IsDefault = password;
    }

    private void OnShowPasswordSignInClick(object? sender, RoutedEventArgs e)
    {
        ShowSignInWay(password: true);
        FocusAfterLayout(string.IsNullOrEmpty(UserNameBox.Text) ? UserNameBox : PasswordBox);
    }

    private void OnShowBrowserSignInClick(object? sender, RoutedEventArgs e)
    {
        ShowSignInWay(password: false);
        FocusAfterLayout(BrowserConnectButton);
    }

    /// <summary>A control that has just become visible takes the focus once it is laid out (before that it cannot).</summary>
    private static void FocusAfterLayout(Control control) =>
        Dispatcher.UIThread.Post(() => control.Focus(NavigationMethod.Tab), DispatcherPriority.Loaded);

    private void OnOpenLinkClick(object? sender, RoutedEventArgs e)
    {
        if (_browserAddress is not null)
        {
            Ui.OpenExternal(_browserAddress);
        }
    }

    private void OnCancelLinkClick(object? sender, RoutedEventArgs e) => _browserSignIn?.Cancel();

    /// <summary>The second way: user name and password of a local account of MatCloud.</summary>
    private async void OnConnectClick(object? sender, RoutedEventArgs e)
    {
        ConnectButton.IsEnabled = false;
        CloudMessage.Hide();
        try
        {
            FormErrors.ShowError(this, null, "");
            await SyncService.ConnectAsync(ServerUrlBox.Text ?? "", UserNameBox.Text ?? "", PasswordBox.Text ?? "", DeviceNameBox.Text ?? "");
            PasswordBox.Text = "";
            CloudMessage.Show(T("Verbunden. Deine Verbindungen, Vorlagen und Stacks werden jetzt mit der Cloud abgeglichen.", "Connected. Your connections, templates and stacks are now synced with the cloud."), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            if (!FormErrors.ShowError(this, exception.Field, exception.Message))
            {
                CloudMessage.Show(exception.Message, InfoSeverity.Error);
            }
        }
        finally
        {
            ConnectButton.IsEnabled = true;
            LoadCloud();
        }
    }

    private void OnSyncNowClick(object? sender, RoutedEventArgs e) => SyncService.Kick();

    private void OnOpenCloudClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(SettingsService.Get().Cloud.ServerUrl);

    private async void OnDisconnectClick(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Von der Cloud abmelden?", "Sign out of the cloud?"),
                T("Dieser Computer wird aus deinem Cloud-Konto entfernt und gleicht nicht mehr ab. Deine Daten auf diesem Computer bleiben erhalten.", "This computer is removed from your cloud account and stops syncing. Your data on this computer is kept."),
                T("Abmelden", "Sign out"), isDestructive: true))
        {
            return;
        }

        await SyncService.DisconnectAsync();
        CloudMessage.Show(T("Abgemeldet.", "Signed out."), InfoSeverity.Info);
        LoadCloud();
    }

    private async void OnCheckUpdateClick(object? sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        try
        {
            ShowUpdateResult(await UpdateCoordinator.CheckAsync());
        }
        catch (BusinessException exception)
        {
            UpdateMessage.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            CheckUpdateButton.IsEnabled = UpdateService.CanUpdate;
            LastCheckText.Text = UpdateService.LastCheck is { } last ? Ui.FormatDateTime(last) : "–";
        }
    }

    private void ShowUpdateResult(UpdateCheckResult result)
    {
        _availableUpdate = result.Manifest;
        InstallUpdateButton.IsVisible = result is { IsUpdateAvailable: true, CanInstall: true }; // else the message names the way
        UpdateMessage.Show(result.Message, result.HasFailed ? InfoSeverity.Warning : result.IsUpdateAvailable ? InfoSeverity.Success : InfoSeverity.Info);
    }

    private async void OnInstallUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null)
        {
            return;
        }

        InstallUpdateButton.IsEnabled = CheckUpdateButton.IsEnabled = false;
        UpdateProgress.IsVisible = true;
        try
        {
            await UpdateCoordinator.InstallAsync(_availableUpdate, new Progress<double>(value => UpdateProgress.Value = value), showWindow: true);
        }
        catch (Exception exception)
        {
            // whatever went wrong (a blocked installer, a timeout, no right to write): say so here, the page stays usable for another try
            if (exception is not (BusinessException or HttpRequestException or IOException))
            {
                Log.Error("Installing the update failed", exception);
            }

            UpdateMessage.Show(F("Das Update ist fehlgeschlagen: {0}", "The update failed: {0}", exception.Message), InfoSeverity.Error);
            InstallUpdateButton.IsEnabled = true;
            CheckUpdateButton.IsEnabled = UpdateService.CanUpdate;
            UpdateProgress.IsVisible = false;
        }
    }

    /// <summary>An app MatLauncher keeps up to date: its page in the launcher (MatLauncher docs/MANAGED-APPS.md).</summary>
    private void OnShowInLauncherClick(object? sender, RoutedEventArgs e) => LauncherLink.ShowInLauncher();

    private void OnReleasePageClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(UpdateService.ReleasePageUrl(AppInfo.IsLocalBuild ? "release" : AppInfo.Channel));

    private void OnOpenDataFolderClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(AppPaths.DataDirectory);

    private void OnOpenLogFolderClick(object? sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.LogDirectory);
        Ui.OpenExternal(AppPaths.LogDirectory);
    }
}
