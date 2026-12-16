using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using MatCloud.Contract;
using MatDesktop;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;
using ThixDock.Core.Platform;

namespace ThixDock;

/// <summary>
/// "ThixDock --snapshot &lt;folder&gt;": draws the windows of ThixDock into PNG files without a screen (Avalonia headless
/// with Skia, the real windows, themes and fonts of the machine), in light and dark, at 1x and their natural size – the
/// pictures of the design system and of docs/images, in MatDesktop's look. It works in a temporary data folder (Program sets it) against the
/// demo engine (two compose stacks "shop" and "monitoring", single containers, their images, volumes and networks) with sample connections,
/// registries, templates and a stack, a pinned clock, version 1.0.0 on the release channel and a fixed computer name: no real engine, tray icon,
/// registry value, network or update check is touched.
/// </summary>
internal static class Snapshot
{
    public const string Argument = "--snapshot";

    /// <summary>"--language en" draws the English pictures; without it they are German, whatever the language of the machine.</summary>
    public const string LanguageArgument = "--language";

    /// <summary>What every picture shows as version, channel and computer.</summary>
    public const string Version = "1.0.0";

    public const string Channel = "release";

    public const string MachineName = "ANNA-PC";

    /// <summary>"Now" in every picture (local time): Monday, 30 November 2026, 14:32.</summary>
    public static readonly DateTimeOffset Moment = new(new DateTime(2026, 11, 30, 14, 32, 0, DateTimeKind.Local));

    private const string ProgramFolder = @"C:\Users\Anna\AppData\Local\Programs\ThixDock";
    private const string DataFolder = @"C:\Users\Anna\AppData\Local\ThixDock";
    private const string CloudAddress = "https://cloud.example.com";

    private static readonly string[] Themes = ["light", "dark"];

    private static readonly string[] ThemedPictures =
    [
        "setup-welcome", "setup-options", "setup-progress", "setup-finish", "setup-update", "setup-uninstall",
        "main-overview", "main-containers", "main-container", "main-logs", "main-stats", "main-terminal", "main-run", "main-images", "main-image", "main-image-layers",
        "main-files", "main-pull", "main-build", "main-hub-search", "main-volumes", "main-volume", "main-volume-data", "main-volume-new", "main-networks", "main-network",
        "main-network-new", "main-stacks", "main-stack", "main-stack-logs", "main-templates", "main-template",
        "main-engines", "main-connection", "main-connection-matdock", "main-local-engine", "main-registries", "main-registry", "main-settings", "main-engine-settings", "main-cloud",
        "main-cloud-code", "main-about", "main-folded", "toast",
    ];

    /// <summary>Every file a snapshot writes (the tray icons are the same in both themes).</summary>
    public static IReadOnlyList<string> FileNames { get; } =
    [
        .. ThemedPictures.SelectMany(name => Themes.Select(theme => $"{name}-{theme}.png")),
        "tray-icon-windows.png", "tray-icon-macos.png",
    ];

    /// <summary>The command: sets Avalonia up headless, draws every picture into the folder, ends with 0 (all written) or 1.</summary>
    public static int Run(string[] args)
    {
        var index = Array.IndexOf(args, Argument);
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"Usage: ThixDock {Argument} <folder>");
            return 2;
        }

        var folder = Path.GetFullPath(args[index + 1]);
        var language = Array.IndexOf(args, LanguageArgument) is var at and >= 0 && at + 1 < args.Length ? MatDesktop.MatLanguage.Normalize(args[at + 1]) ?? MatDesktop.MatLanguage.German : MatDesktop.MatLanguage.German;
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        AvaloniaSynchronizationContext.InstallIfNeeded();
        App.ApplyLanguage(language);

        int exitCode;
        try
        {
            var report = Render(folder);
            foreach (var file in report.Written)
            {
                Console.WriteLine($"written  {Path.Combine(folder, file)}");
            }

            foreach (var (file, reason) in report.Skipped)
            {
                Console.WriteLine($"skipped  {file}: {reason}");
            }

            exitCode = report.Written.Count + report.Skipped.Count == FileNames.Count ? 0 : 1;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Snapshot failed: {exception}");
            exitCode = 1;
        }

        // The temporary data folder goes again.
        DockStore.Close();
        try
        {
            Directory.Delete(AppPaths.DataDirectory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return exitCode;
    }

    /// <summary>
    /// Draws every picture into <paramref name="folder"/> (Avalonia must run headless, the data folder must be a fresh
    /// one: the command and the UI tests take care of both). Existing files of the same names are replaced. The sample folder of the build form
    /// is made in <paramref name="sampleRoot"/> (null: the shared folder of every user, see <see cref="SampleBuildFolder"/>) and goes again at the end.
    /// </summary>
    public static SnapshotReport Render(string folder, string? sampleRoot = null)
    {
        Directory.CreateDirectory(folder);
        var report = new SnapshotReport();
        var previousTheme = Application.Current!.RequestedThemeVariant;
        _sampleRoot = sampleRoot;
        try
        {
            using (Isolate())
            {
                SampleData.Create();
                // the setting Language is the one the pictures are drawn in (the row shows it chosen, without "Restart now")
                SettingsService.Update(settings => settings with { Language = MatDesktop.MatLanguage.Setting });
                Task.Run(() => EngineService.ConnectOnceAsync()).GetAwaiter().GetResult();
                foreach (var theme in Themes)
                {
                    Application.Current.RequestedThemeVariant = theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
                    RenderSetup(folder, theme, report);
                    RenderMainWindow(folder, theme, report);
                    RenderToast(folder, theme, report);
                }

                RenderTrayIcons(folder, report);
            }
        }
        finally
        {
            Application.Current.RequestedThemeVariant = previousTheme;
            _sampleRoot = null;
            RemoveSampleFolders();
        }

        return report;
    }

    private static void RenderSetup(string folder, string theme, SnapshotReport report)
    {
        foreach (var page in Enum.GetValues<SetupSnapshotPage>())
        {
            var name = $"setup-{page.ToString().ToLowerInvariant()}";
            if (!OperatingSystem.IsWindows())
            {
                report.Skipped.Add(($"{name}-{theme}.png", "the setup assistant exists on Windows only (macOS: the app bundle and the dmg)"));
                continue;
            }

            RenderSetupPage(folder, $"{name}-{theme}.png", page, report);
        }
    }

    /// <summary>
    /// One page of the setup with fixed values (MatSetupWindow, ThixDockSetup.Create): nothing is installed, removed or asked
    /// from the system. Progress shows the steps of an installation two thirds along (the running bar would show wherever its
    /// animation happens to be), Finish the end of one that worked.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RenderSetupPage(string folder, string file, SetupSnapshotPage page, SnapshotReport report)
    {
        // An update brings 1.0.0 over 0.9.0; the uninstall removes the installed 1.0.0.
        var installed = page == SetupSnapshotPage.Update ? "0.9.0" : Version;
        var hold = new TaskCompletionSource();
        var window = Setup.ThixDockSetup.Create(page == SetupSnapshotPage.Uninstall, page == SetupSnapshotPage.Update, installed, ProgramFolder, async run =>
        {
            if (page != SetupSnapshotPage.Progress)
            {
                return;
            }

            run.Progress.Report(new MatSetupReport(F("Installiere ThixDock nach {0}", "Installing ThixDock to {0}", ProgramFolder), MatSetupStepState.Done));
            run.Progress.Report(new MatSetupReport(T("Programmdatei kopiert", "Program file copied"), MatSetupStepState.Done));
            run.Progress.Report(new MatSetupReport(T("Startmenü-Eintrag angelegt", "Start menu entry created"), MatSetupStepState.Done));
            run.Progress.Report(new MatSetupReport(T("Autostart bei der Windows-Anmeldung eingerichtet", "Autostart at Windows sign-in set up"), MatSetupStepState.Running, 65));
            await hold.Task;
        });
        window.Show();
        Settle(window);
        if (page == SetupSnapshotPage.Options)
        {
            window.GoTo(MatSetupStepKind.Options);
        }
        else if (page is SetupSnapshotPage.Progress or SetupSnapshotPage.Finish)
        {
            _ = window.RunAsync();
        }

        Settle(window);
        Save(window, folder, file, report);
        hold.TrySetResult();
        Settle(window);
        window.Close();
    }

    private static void RenderMainWindow(string folder, string theme, SnapshotReport report)
    {
        var settings = SettingsService.Get();
        var window = new MainWindow();
        window.ShowFromTray();
        window.Width = settings.WindowWidth;
        window.Height = settings.WindowHeight;
        Settle(window, waitLonger: true);

        window.ShowOverview();
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-overview-{theme}.png", report);

        window.ShowContainers();
        Settle(window, waitLonger: true);
        Settle(window, waitLonger: true); // CPU and memory of the running containers come in the background
        Save(window, folder, $"main-containers-{theme}.png", report);

        // the API of the shop: its details, its log, a minute of its stats, a shell in it
        var api = window.ContainersPage.Containers.First(container => container.Name == "shop-api-1").Id;
        window.ShowContainers(api);
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-container-{theme}.png", report);
        var details = window.ContainersPage.Details;
        details.ShowTab(Pages.ContainerDetailView.LogsTab);
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-logs-{theme}.png", report);
        details.ShowTab(Pages.ContainerDetailView.StatsTab);
        Settle(window);
        details.ClearStats();
        foreach (var sample in SampleData.Stats())
        {
            details.AddStats(sample);
        }

        Settle(window);
        Save(window, folder, $"main-stats-{theme}.png", report);
        details.ShowTab(Pages.ContainerDetailView.TerminalTab);
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-terminal-{theme}.png", report);
        details.ShowTab(Pages.ContainerDetailView.FilesTab);
        Settle(window, waitLonger: true);
        _ = details.Files.NavigateAsync("/etc");
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-files-{theme}.png", report);
        details.Leave();

        window.ShowRunForm(SampleData.RunSpec);
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-run-{theme}.png", report);

        foreach (var (name, show) in new (string, Action)[]
                 {
                     ("images", () => window.ShowImages()), ("volumes", () => window.ShowVolumes()), ("networks", () => window.ShowNetworks()),
                     ("stacks", () => window.ShowStacks()), ("templates", window.ShowTemplates), ("engines", window.ShowEngines), ("registries", window.ShowRegistries),
                 })
        {
            show();
            Settle(window, waitLonger: true);
            Save(window, folder, $"main-{name}-{theme}.png", report);
        }

        // one of each kind opened: its details or its form
        var postgres = Task.Run(() => ImageService.ListAsync()).GetAwaiter().GetResult().First(image => image.Tags.Contains("postgres:16-alpine")).Id;
        var connection = ConnectionService.List().First(candidate => candidate.Name == "Webserver").Id;
        var registry = RegistryService.List().First(candidate => candidate.Server == "ghcr.io").Id;
        foreach (var (name, show) in new (string, Action)[]
                 {
                     ("image", () => window.ShowImages(postgres)),
                     ("image-layers", () => window.ImagesPage.Details.ShowTab(Pages.ImageDetailView.LayersTab)),
                     ("pull", () => window.ImagesPage.ShowPull("redis:7.4-alpine")),
                     ("volume", () => window.ShowVolumes("shop_db-data")),
                     ("network", () =>
                     {
                         window.ShowNetworks(Task.Run(() => NetworkService.ListAsync()).GetAwaiter().GetResult().First(network => network.Name == "shop_default").Id);
                         window.NetworksPage.Details.ShowTab(Pages.NetworkDetailView.ContainersTab);
                     }),
                     ("stack", () => window.ShowStacks("blog")),
                     ("template", () => window.ShowNewTemplate(SampleData.RunSpec, "Statische Website (Kopie)")),
                     ("connection", () =>
                     {
                         window.ShowEngines();
                         window.EnginesPage.ShowConnection(connection);
                     }),
                     ("connection-matdock", () =>
                     {
                         // a new connection to an environment of MatDock, before the sign-in (nothing asks a MatDock)
                         window.ShowEngines();
                         window.EnginesPage.ShowNewConnection();
                         var form = window.EnginesPage.Form;
                         form.KindBox.SelectedIndex = form.KindBox.ItemCount - 1;
                         form.NameBox.Text = "Produktion";
                         form.HostBox.Text = "https://dock.example.com";
                         form.Tabs.SelectedIndex = 1;
                     }),
                     ("local-engine", () =>
                     {
                         window.ShowEngines();
                         window.EnginesPage.ShowAddLocalEngine();
                     }),
                     ("volume-data", () =>
                     {
                         window.ShowVolumes("shop_db-data");
                         window.VolumesPage.Details.ShowTab(Pages.VolumeDetailView.DataTab);
                     }),
                     ("volume-new", () =>
                     {
                         window.ShowVolumes();
                         window.VolumesPage.ShowNew();
                     }),
                     ("network-new", () =>
                     {
                         window.ShowNetworks();
                         window.NetworksPage.ShowNew();
                     }),
                     ("stack-logs", () =>
                     {
                         window.ShowStacks("shop");
                         Settle(window, waitLonger: true); // the tab Logs shows once the stack is read
                         window.StacksPage.Form.Tabs.SelectedItem = window.StacksPage.Form.LogsTab;
                         for (var round = 0; round < 3; round++)
                         {
                             Settle(window, waitLonger: true); // the merged log of the stack streams in
                         }
                     }),
                     ("hub-search", () =>
                     {
                         window.ShowImages();
                         window.ImagesPage.ShowHubSearch();
                         window.ImagesPage.HubSearch.TermBox.Text = "postgres";
                         window.ImagesPage.HubSearch.SearchButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                     }),
                     ("build", () =>
                     {
                         window.ShowImages();
                         window.ImagesPage.ShowBuild();
                         var form = window.ImagesPage.BuildForm;
                         form.FolderBox.Text = SampleBuildFolder(_sampleRoot);
                         form.TagBox.Text = "shop-web:2.0";
                         form.TargetBox.SelectedIndex = form.TargetBox.ItemCount - 1;
                         form.PlatformBox.SelectedIndex = 1;
                     }),
                     ("registry", () =>
                     {
                         window.ShowRegistries();
                         window.RegistriesPage.ShowAccount(registry);
                     }),
                 })
        {
            show();
            Settle(window, waitLonger: true);
            Save(window, folder, $"main-{name}-{theme}.png", report);
        }

        window.ImagesPage.ShowList();
        window.VolumesPage.ShowList();
        window.NetworksPage.ShowList();
        window.StacksPage.ShowList();
        window.TemplatesPage.ShowList();
        window.EnginesPage.ShowList();
        window.RegistriesPage.ShowList();

        window.ShowSettings(Pages.SettingsPage.GeneralTab);
        Settle(window);
        Save(window, folder, $"main-settings-{theme}.png", report);

        window.ShowSettings(Pages.SettingsPage.EngineTab);
        Settle(window);
        Save(window, folder, $"main-engine-settings-{theme}.png", report);

        // The cloud tab: the sign-in in the browser first, then the code it shows while the person confirms it there (no network: the code is
        // a fixed one).
        window.ShowSettings(Pages.SettingsPage.CloudTab);
        var settingsPage = window.SettingsPage;
        settingsPage.ServerUrlBox.Text = CloudAddress;
        Settle(window);
        Save(window, folder, $"main-cloud-{theme}.png", report);
        settingsPage.ShowBrowserCode(new DeviceLinkStart("KXQ4-7MPA", $"{CloudAddress}/Connect?code=KXQ4-7MPA", "", 600, 2));
        Settle(window);
        Save(window, folder, $"main-cloud-code-{theme}.png", report);
        settingsPage.ShowSignInWay(password: false);
        Settle(window);

        // The about page tells this machine's system and folder: the pictures show a typical installation instead.
        window.ShowAbout();
        var about = (Pages.AboutPage)window.CurrentPage!;
        about.SystemText.Text = OperatingSystem.IsMacOS()
            ? $"macOS 15.5 ({UpdateService.PlatformKey}), .NET 10.0.0"
            : $"Microsoft Windows 10.0.26100 ({UpdateService.PlatformKey}), .NET 10.0.0";
        about.DataText.Text = OperatingSystem.IsMacOS() ? "/Users/anna/Library/Application Support/ThixDock" : DataFolder;
        Settle(window);
        Save(window, folder, $"main-about-{theme}.png", report);

        window.ShowContainers();
        window.ToggleSidebar();
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-folded-{theme}.png", report);
        window.ToggleSidebar();
        Settle(window);

        window.IsExiting = true;
        window.Close();
    }

    private static void RenderToast(string folder, string theme, SnapshotReport report)
    {
        var toast = MatNotification.Show(T("Container beendet", "Container exited"), F("„{0}“ hat sich mit Code {1} beendet.", "“{0}” exited with code {1}.", "nightly-report", 1), isWarning: true);
        Settle(toast);
        Save(toast, folder, $"toast-{theme}.png", report);
        toast.Close();
        Settle(toast);
    }

    /// <summary>The tray / menu bar icons at 64 px, as MatDesktop draws them (TRAY-02): the mark with the green dot – and on macOS the template image.</summary>
    private static void RenderTrayIcons(string folder, SnapshotReport report)
    {
        foreach (var (template, platform) in new[] { (false, "windows"), (true, "macos") })
        {
            var name = $"tray-icon-{platform}.png";
            using var mark = Tray.TrayIcon.Mark(template);
            File.WriteAllBytes(Path.Combine(folder, name), MatTrayIcons.Png(mark, MatState.Running, template));
            report.Written.Add(name);
        }
    }

    /// <summary>The folders the snapshot made for its samples (each one new, never one that was there before); they go again at the end of Render.</summary>
    private static readonly List<string> SampleFolders = [];

    /// <summary>Where Render makes its sample folder (null: the shared folder of every user).</summary>
    private static string? _sampleRoot;

    /// <summary>
    /// A folder "shop-web" with a multi-stage Dockerfile for the picture of the build form. Its path is in the picture, so it lies in a folder of
    /// every user (Windows: PublicDocuments, macOS: /Users/Shared; <paramref name="root"/> instead when given) – never one that names the user
    /// drawing the pictures. It lies in a folder of the snapshot's own ("thixdock-snapshot", or with a random ending when that name is taken)
    /// that did not exist before: nothing of the user is overwritten, and only that folder is removed again (<see cref="RemoveSampleFolders"/>).
    /// </summary>
    internal static string SampleBuildFolder(string? root = null)
    {
        root ??= OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments) : "/Users/Shared";
        if (!Directory.Exists(root))
        {
            root = Path.GetTempPath();
        }

        var own = Path.Combine(root, "thixdock-snapshot");
        while (Directory.Exists(own) || File.Exists(own))
        {
            own = Path.Combine(root, $"thixdock-snapshot-{Guid.NewGuid():N}");
        }

        Directory.CreateDirectory(own);
        SampleFolders.Add(own);
        var folder = Path.Combine(own, "shop-web");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Dockerfile"),
            "FROM node:22-alpine AS build\nWORKDIR /app\nCOPY package*.json ./\nRUN --mount=type=cache,target=/root/.npm npm ci\nCOPY . .\nRUN npm run build\n\n" +
            "FROM nginx:1.27-alpine AS web\nCOPY --from=build /app/dist /usr/share/nginx/html\n");
        return folder;
    }

    /// <summary>Removes the folders <see cref="SampleBuildFolder"/> made – nothing else.</summary>
    internal static void RemoveSampleFolders()
    {
        foreach (var sample in SampleFolders)
        {
            try
            {
                Directory.Delete(sample, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        SampleFolders.Clear();
    }

    /// <summary>Lets the dispatcher, the layout and the render timer run; longer for the background image decoding and animations.</summary>
    private static void Settle(TopLevel topLevel, bool waitLonger = false)
    {
        for (var round = 0; round < (waitLonger ? 40 : 8); round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(waitLonger ? 40 : 15);
        }

        Dispatcher.UIThread.RunJobs();
        topLevel.UpdateLayout();
    }

    /// <summary>The English check (LanguageTests) reads every window here, as it is drawn for its picture.</summary>
    internal static Action<TopLevel, string>? LookForTests { get; set; }

    private static void Save(TopLevel topLevel, string folder, string name, SnapshotReport report)
    {
        LookForTests?.Invoke(topLevel, name);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        // "using" keeps the bitmap alive until Skia has encoded it (otherwise the finalizer may free its pixels mid-encode) and frees it right after
        using var frame = topLevel.CaptureRenderedFrame() ?? throw new InvalidOperationException($"{name}: no frame was rendered");
        frame.Save(Path.Combine(folder, name));
        report.Written.Add(name);
    }

    /// <summary>Pins clock, version and computer name and keeps tokens, policies and autostart in memory.</summary>
    private static IDisposable Isolate()
    {
        AppClock.Pin(Moment);
        AppInfo.Pin(Version, Channel, buildNumber: 0, MachineName);
        AutostartService.UseInMemoryEntry(true);
        TokenStore.UseMemoryForTests(true);
        AccessPolicy.UsePolicyReaderForTests(_ => false);
        EngineService.UseDemo(demoOnly: true);
        ThixEngineService.UseStateForTests(ThixEngineState.Running);
        ProcessRunner.ForTests = (_, _) => new ProcessResult(0, "", "");
        EngineService.DetectForTests = SampleData.FoundLocalEngines;
        LocalEngineService.InstalledForTests = () => [];
        return new Restore(() =>
        {
            LocalEngineService.InstalledForTests = null;
            EngineService.DetectForTests = null;
            ProcessRunner.ForTests = null;
            ThixEngineService.UseStateForTests(null);
            EngineService.UseDemo(demoOnly: false);
            AccessPolicy.UsePolicyReaderForTests(null);
            TokenStore.UseMemoryForTests(false);
            AutostartService.UseInMemoryEntry(null);
            AppInfo.Pin(null);
            AppClock.Pin(null);
        });
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}

/// <summary>What a snapshot wrote (file names) and what it left out, with the reason.</summary>
internal sealed class SnapshotReport
{
    public List<string> Written { get; } = [];

    public List<(string File, string Reason)> Skipped { get; } = [];
}

/// <summary>The pages of the setup that "ThixDock --snapshot" draws (setup-welcome ... setup-uninstall).</summary>
internal enum SetupSnapshotPage
{
    Welcome,
    Options,
    Progress,
    Finish,
    Update,
    Uninstall,
}
