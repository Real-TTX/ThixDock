using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;
using ThixDock.Controls;
using ThixDock.Pages;

[assembly: AvaloniaTestApplication(typeof(ThixDock.Tests.UiTestApp))]

namespace ThixDock.Tests;

/// <summary>The real app (App.axaml, themes, pages) rendered headless with Skia: real pixels, no screen needed.</summary>
public static class UiTestApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>
/// The main window driven like a user would (the engine, the containers, the forms, the sections and their keys) and screenshots of every page in light and dark
/// (set THIXDOCK_SCREENSHOTS to a folder to keep them; docs/images has the ones of the README, from the snapshot command).
/// </summary>
public sealed class UiTests
{
    private static readonly string? ShotFolder = Environment.GetEnvironmentVariable("THIXDOCK_SCREENSHOTS");

    [AvaloniaFact]
    public void Anwendung_ins_Tray_minimieren_turned_off_takes_the_tray_icon_away_and_closing_ends_ThixDock()
    {
        using var data = new TestData();
        var icon = new Avalonia.Controls.TrayIcon();
        Avalonia.Controls.TrayIcon.SetIcons(Application.Current!, [icon]);
        var window = Open();
        var exits = 0;
        window.ExitRequested += (_, _) => exits++;
        try
        {
            // on by default (the engine and the running containers in the tray): the icon is there, the X only hides
            Assert.True(SettingsService.Get().MinimizeToTray);
            TrayBehavior.ApplyTrayIcon();
            Assert.True(icon.IsVisible);
            window.CloseToTrayOrExit();
            Settle(window);
            Assert.False(window.IsVisible);
            Assert.Equal(0, exits);

            // turned off in Einstellungen › Allgemein: no icon, the X ends ThixDock instead of hiding into a tray that is not there
            window.ShowFromTray();
            window.ShowSettings();
            Settle(window);
            var page = window.SettingsPage;
            Assert.True(page.TraySwitch.IsChecked);
            Assert.Contains("Schließen beendet ThixDock", page.TrayRow.Description);
            page.TraySwitch.IsChecked = false;
            Settle(window);
            Assert.False(SettingsService.Get().MinimizeToTray);
            TrayBehavior.ApplyTrayIcon();
            Assert.False(icon.IsVisible);
            window.Close();
            Settle(window);
            Assert.Equal(1, exits);
            Assert.True(window.IsVisible);

            // on again: the icon comes back, the X hides
            page.TraySwitch.IsChecked = true;
            Settle(window);
            TrayBehavior.ApplyTrayIcon();
            Assert.True(icon.IsVisible);
            window.Close();
            Settle(window);
            Assert.False(window.IsVisible);
            Assert.Equal(1, exits);
        }
        finally
        {
            Avalonia.Controls.TrayIcon.SetIcons(Application.Current!, []);
            icon.Dispose();
        }
    }

    [AvaloniaFact]
    public void The_engine_shows_in_the_title_bar_and_the_containers_are_grouped_by_their_stack()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        Assert.Contains("Demo", window.EngineHeader, StringComparison.Ordinal);
        Assert.Contains("Docker 28.5.1", window.EngineHeader, StringComparison.Ordinal);
        window.ShowContainers();
        var page = window.ContainersPage;
        WaitUntil(window, () => page.Table.Items.Count > 0);
        // the stacks, then the containers of no stack under a heading of their own
        Assert.Equal(["monitoring", "shop", ""], page.Table.Items.OfType<TableGroup>().Select(group => group.Key));
        Assert.Equal("Einzelne Container", page.Table.Items.OfType<TableGroup>().Last().Title);
        Assert.Equal(9, page.Table.Items.OfType<ContainersPage.ContainerRow>().Count());
        Save(window, "containers");

        // the toolbar: search, filter and the grouping
        page.Toolbar.Search.Text = "shop-db";
        Settle(window);
        Assert.Equal("shop-db-1", Assert.Single(page.Table.Items.OfType<ContainersPage.ContainerRow>()).Info.Name);
        page.Toolbar.Search.Text = "";
        page.Toolbar.FilterIndex = 2;
        Settle(window);
        Assert.Equal(["adminer", "nightly-report"], page.Table.Items.OfType<ContainersPage.ContainerRow>().Select(row => row.Info.Name).Order());
        page.Toolbar.FilterIndex = 3;
        Settle(window);
        Assert.Equal("nightly-report", Assert.Single(page.Table.Items.OfType<ContainersPage.ContainerRow>()).Info.Name);
        page.Toolbar.FilterIndex = 0;
        page.Grouped.IsChecked = false;
        Settle(window);
        Assert.Empty(page.Table.Items.OfType<TableGroup>());
        window.Close();
    }

    [AvaloniaFact]
    public void The_buttons_below_the_list_start_and_stop_the_chosen_containers_and_a_stack_row_acts_on_all_of_it()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowContainers();
        var page = window.ContainersPage;
        WaitUntil(window, () => page.Table.Items.Count > 0);
        page.Table.SelectedItem = page.Table.Items.OfType<ContainersPage.ContainerRow>().Single(row => row.Info.Name == "adminer");
        Settle(window);
        Assert.True(page.StartButton.IsEnabled);
        Assert.False(page.StopButton.IsEnabled);
        page.StartButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        WaitUntil(window, () => page.Containers.Single(container => container.Name == "adminer").IsRunning);
        Assert.Contains("gestartet", page.Message.Text, StringComparison.Ordinal);

        page.Table.SelectedItem = page.Table.Items.OfType<TableGroup>().Single(group => group.Key == "monitoring");
        Settle(window);
        page.StopButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        WaitUntil(window, () => page.Containers.Where(container => container.Stack == "monitoring").All(container => !container.IsRunning));
        Assert.Equal("2 Container wurden gestoppt.", page.Message.Text);
        window.Close();
    }

    [AvaloniaFact]
    public void The_run_form_shows_errors_at_their_field_and_runs_the_container()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowRunForm();
        var form = window.ContainersPage.RunForm;
        Settle(window);
        form.Tabs.SelectedIndex = 1;
        form.RunButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        WaitUntil(window, () => form.Tabs.SelectedIndex == 0 && FieldError(form, "Image") is not null);
        Assert.StartsWith("Bitte ein Image angeben", FieldError(form, "Image"), StringComparison.Ordinal);

        form.Editor.ImageBox.Text = "nginx:1.27-alpine";
        form.Editor.NameBox.Text = "web2";
        form.Editor.Ports.Values = [new PortMapping { HostPort = 9090, ContainerPort = 80 }];
        Save(window, "run");
        form.RunButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var details = window.ContainersPage.Details;
        WaitUntil(window, () => details.Details?.Info.Name == "web2");
        Assert.True(details.Details!.Info.IsRunning);
        Assert.Equal(9090, Assert.Single(details.Details.Info.Ports).HostPort);
        Assert.Equal("web2", details.NameBox.Text);
        window.Close();
    }

    [AvaloniaFact]
    public void The_details_of_a_container_show_its_logs_stats_terminal_and_inspect()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        var web = Task.Run(() => ContainerService.ListAsync()).GetAwaiter().GetResult().Single(container => container.Name == "shop-web-1");
        window.ShowContainers(web.Id);
        var details = window.ContainersPage.Details;
        WaitUntil(window, () => details.Details is not null);
        Assert.Contains(details.Facts.Facts, fact => fact.Label == "Image" && fact.Value == "nginx:1.27-alpine");

        details.ShowTab(ContainerDetailView.LogsTab);
        WaitUntil(window, () => details.Logs.LineCount > 10);
        Assert.Contains("GET /api/products", details.Logs.Text, StringComparison.Ordinal);

        details.ShowTab(ContainerDetailView.InspectTab);
        Settle(window);
        Assert.Contains("\"Id\"", details.Inspect.Text, StringComparison.Ordinal);

        details.ShowTab(ContainerDetailView.TerminalTab);
        WaitUntil(window, () => details.Terminal.Buffer.ScreenText().Contains("/app#", StringComparison.Ordinal));
        Save(window, "terminal");

        details.ShowTab(ContainerDetailView.StatsTab);
        foreach (var sample in SampleData.Stats())
        {
            details.AddStats(sample);
        }

        Settle(window);
        Assert.True(details.CpuChart.Values.Count >= 59);
        details.Leave();
        window.Close();
    }

    [AvaloniaFact]
    public void Every_page_renders_in_light_and_dark_and_the_keys_switch_the_sections()
    {
        using var data = new TestData();
        SampleData.Create();
        Connect();
        foreach (var theme in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
        {
            Application.Current!.RequestedThemeVariant = theme;
            var window = Open();
            Assert.IsType<OverviewPage>(window.CurrentPage);
            WaitUntil(window, () => window.OverviewPage.ContainersTile.Value == "9");
            Save(window, $"overview-{theme}");
            var pages = new (PhysicalKey Key, Type Page, string Name)[]
            {
                (PhysicalKey.Digit2, typeof(ContainersPage), "containers"),
                (PhysicalKey.Digit3, typeof(ImagesPage), "images"),
                (PhysicalKey.Digit4, typeof(VolumesPage), "volumes"),
                (PhysicalKey.Digit5, typeof(NetworksPage), "networks"),
                (PhysicalKey.Digit6, typeof(StacksPage), "stacks"),
                (PhysicalKey.Digit7, typeof(TemplatesPage), "templates"),
                (PhysicalKey.Digit8, typeof(EnginesPage), "engines"),
                (PhysicalKey.Digit9, typeof(RegistriesPage), "registries"),
                (PhysicalKey.Comma, typeof(SettingsPage), "settings"),
                (PhysicalKey.Digit1, typeof(OverviewPage), "overview-again"),
            };
            foreach (var (key, page, name) in pages)
            {
                window.KeyPressQwerty(key, CommandModifier);
                Settle(window, waitLonger: true);
                Assert.IsType(page, window.CurrentPage);
                Save(window, $"{name}-{theme}");
            }

            window.KeyPressQwerty(PhysicalKey.B, CommandModifier);
            Settle(window);
            Assert.True(window.IsSidebarCollapsed);
            window.KeyPressQwerty(PhysicalKey.B, CommandModifier);
            window.Close();
        }

        Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Default;
    }

    [AvaloniaFact]
    public void The_snapshot_draws_every_window_in_light_and_dark_at_its_natural_size()
    {
        using var data = new TestData();
        var folder = Path.Combine(data.Folder, "snapshot");
        var samples = Directory.CreateDirectory(Path.Combine(data.Folder, "samples")).FullName;
        var report = Snapshot.Render(folder, samples);

        // the sample of the build form lay in the test's own folder (never in Public Documents) and went again
        Assert.Empty(Directory.EnumerateFileSystemEntries(samples));

        // Every picture is written – only the setup assistant is left out where it does not exist (macOS).
        Assert.Equal(Snapshot.FileNames.Order(), report.Written.Concat(report.Skipped.Select(skipped => skipped.File)).Order());
        Assert.All(report.Skipped, skipped => Assert.StartsWith("setup-", skipped.File));
        if (OperatingSystem.IsWindows())
        {
            Assert.Empty(report.Skipped);
        }

        foreach (var name in report.Written)
        {
            Assert.True(new FileInfo(Path.Combine(folder, name)).Length > 0, name);
        }

        // 1x, the size the windows have on screen; the pictures the launcher's store shows are there.
        Assert.Equal((1360, 860), PictureSize(folder, "main-containers-dark.png"));
        Assert.Contains("main-overview-light.png", report.Written);
        Assert.Contains("main-terminal-light.png", report.Written);
        Assert.Contains("main-stats-dark.png", report.Written);
        Assert.Equal((64, 64), PictureSize(folder, "tray-icon-windows.png"));

        // Clock, version and computer name run and read as before.
        Assert.Null(AppClock.Pinned);
        Assert.NotEqual(Snapshot.Version, AppInfo.Version);
    }

    [AvaloniaFact]
    public void The_word_mark_reads_ThixDock_in_the_title_bar_on_About_and_in_the_setup()
    {
        // "Thix" and the name in the accent: one word mark everywhere (no name of another app left over from a template)
        using var data = new TestData();
        var window = Open();
        Assert.Equal(["ThixDock"], WordMarks(window));
        window.ShowAbout();
        Settle(window);
        Assert.Equal(["ThixDock", "ThixDock"], WordMarks(window));
        window.Close();

        if (OperatingSystem.IsWindows())
        {
            var setup = Setup.ThixDockSetup.Create(false, false, AppInfo.Version, @"C:\Users\Anna\AppData\Local\Programs\ThixDock", _ => Task.CompletedTask);
            setup.Show();
            Settle(setup);
            Assert.Equal(["ThixDock"], WordMarks(setup));
            setup.Close();
        }
    }

    /// <summary>The texts of the word marks of a window: text blocks whose first run is "Thix".</summary>
    private static List<string> WordMarks(Window window) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<TextBlock>()
            .Where(text => text.Inlines?.OfType<Avalonia.Controls.Documents.Run>().FirstOrDefault()?.Text == "Thix")
            .Select(text => string.Concat(text.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(run => run.Text)))
            .ToList();

    [AvaloniaFact]
    public void The_version_reads_the_same_everywhere()
    {
        using var data = new TestData();
        var expected = MatVersion.Format(AppInfo.Version, AppInfo.Channel);
        Assert.Matches(@"^Version \S+ · (release|nightly|local)$", expected);

        // SETUP-07: at the foot of the menu (it opens About), in About and in the footer of the setup.
        var window = Open();
        Assert.Equal(expected, window.Sidebar.VersionText);
        window.VersionButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle(window);
        Assert.Equal(expected, Assert.IsType<AboutPage>(window.CurrentPage).VersionText.Text);
        window.Close();

        if (OperatingSystem.IsWindows())
        {
            foreach (var (uninstall, update) in new[] { (false, false), (false, true), (true, false) })
            {
                var setup = Setup.ThixDockSetup.Create(uninstall, update, AppInfo.Version, @"C:\Users\Anna\AppData\Local\Programs\ThixDock", _ => Task.CompletedTask);
                Assert.Equal(expected, setup.VersionText.Text);
            }
        }
    }

    [AvaloniaFact]
    public void The_tray_menu_has_the_order_of_every_tray()
    {
        using var data = new TestData();
        Connect();
        using var tray = new Tray.TrayIcon(App.Instance);
        var roles = tray.Menu.Build().Select(entry => entry.Role).ToList();

        // TRAY-01: name and version, the state, Open, ThixDock's own items, Settings and the log folder, Quit last; no Uninstall.
        Assert.Equal(
            [MatTrayRole.Title, MatTrayRole.State, MatTrayRole.Separator, MatTrayRole.Open, MatTrayRole.Separator],
            roles.Take(5));
        Assert.Equal([MatTrayRole.Settings, MatTrayRole.LogFolder, MatTrayRole.Separator, MatTrayRole.Quit], roles.TakeLast(4));
        var entries = tray.Menu.Build();
        Assert.Equal($"ThixDock {AppInfo.Version}", entries[0].Text);
        Assert.Equal("ThixDock öffnen", entries[3].Text);
        Assert.Contains(entries, entry => entry.Role == MatTrayRole.Own && entry.Text == "Engine: Demo");
        Assert.Contains(entries, entry => entry.Role == MatTrayRole.Own && entry.Text == "Container ausführen …");
        Assert.Equal(MatState.Running, Tray.TrayIcon.State);
        Assert.Equal("Beenden", entries[^1].Text);

        // An update waiting adds "Update installieren …" before the separator above Quit.
        tray.SetUpdateAvailable(true);
        Assert.Equal(MatTrayRole.InstallUpdate, tray.Menu.Build()[^3].Role);
    }

    [Fact]
    public void No_window_writes_a_colour_of_its_own()
    {
        // DESK-02: every colour of the chrome comes from MatDesktop's theme; the one value ThixDock gives is its accent (App.Accent). The
        // colours of the DATA (cards, events, elements) are the validated palette in Core (DataPalette).
        var source = Path.Combine(Repository.Root, "src", "ThixDock");
        var files = Directory.EnumerateFiles(source, "*.*", SearchOption.AllDirectories)
            .Where(file => file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".axaml", StringComparison.Ordinal))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}MatDesktop{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                           && !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                           && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        var literal = new System.Text.RegularExpressions.Regex(@"#[0-9A-Fa-f]{6}\b|#[0-9A-Fa-f]{8}\b|\bColor\.(Parse|FromRgb|FromArgb)|\bColors\.\w+|\bBrushes\.\w+");
        var findings = files
            .SelectMany(file => File.ReadAllLines(file).Select((line, index) => (file, line, index)))
            .Where(item => literal.IsMatch(item.line) && !item.line.Contains("public const string Accent", StringComparison.Ordinal))
            .Select(item => $"{Path.GetRelativePath(source, item.file)}:{item.index + 1}: {item.line.Trim()}")
            .ToList();
        Assert.Empty(findings);
    }

    [Fact]
    public void The_copy_of_MatDesktop_is_unchanged()
    {
        // MatDesktop is copied from MatDesign (node tools/matdesktop-copy.js src/ThixDock there) and never edited here: every
        // file matches the hash its manifest names.
        var folder = Path.Combine(Repository.Root, "src", "ThixDock", "MatDesktop");
        var lines = File.ReadAllLines(Path.Combine(folder, "matdesktop.version"));
        Assert.StartsWith("MatDesktop ", lines[0]);
        foreach (var line in lines.Skip(1).Where(line => line.Length > 0))
        {
            var (hash, file) = (line[..64], line[66..]);
            var text = File.ReadAllText(Path.Combine(folder, file)).Replace("\r\n", "\n", StringComparison.Ordinal);
            var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
            Assert.True(hash == actual, $"MatDesktop/{file} was changed: copy it again from MatDesign instead of editing it");
        }
    }

    [Fact]
    public void The_copy_of_the_MatCloud_contract_is_unchanged()
    {
        // The contract of MatCloud is copied from there (node ../MatCloud/tools/contract-copy.js src/ThixDock.Core) and never edited here:
        // every file matches the hash its manifest names (SHA-256 of the text with LF line ends, the header line included), and the folder
        // has no file the manifest does not name.
        var folder = Path.Combine(Repository.Root, "src", "ThixDock.Core", "MatCloud");
        var lines = File.ReadAllLines(Path.Combine(folder, "matcloud.version"));
        Assert.StartsWith("MatCloud.Contract ", lines[0]);
        var listed = new List<string>();
        foreach (var line in lines.Skip(1).Where(line => line.Length > 0))
        {
            var (hash, file) = (line[..64], line[66..]);
            listed.Add(file);
            var text = File.ReadAllText(Path.Combine(folder, file)).Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.StartsWith("// MatCloud.Contract ", text);
            var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
            Assert.True(hash == actual, $"MatCloud/{file} was changed: copy the contract again from MatCloud instead of editing it");
        }

        var present = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(folder, file).Replace('\\', '/'));
        Assert.Equal(listed.Order(), present.Order());
    }


    [AvaloniaFact]
    public void The_window_starts_where_it_was_and_centred_in_its_default_size_when_that_is_off_the_screens()
    {
        using var data = new TestData();
        var probe = new MainWindow();
        var screen = probe.ScreenAreas().Single(area => area.IsPrimary);
        probe.Close();

        // on the screen: where it was, and a move, a resize and maximising are remembered
        SettingsService.Remember(settings => settings with { WindowX = screen.X + 30, WindowY = screen.Y + 20, WindowWidth = 900, WindowHeight = 600 });
        var window = new MainWindow();
        window.ShowFromTray();
        Settle(window);
        Assert.Equal(new PixelPoint(screen.X + 30, screen.Y + 20), window.Position);
        Assert.Equal((900d, 600d), (window.Width, window.Height));

        window.Position = new PixelPoint(screen.X + 50, screen.Y + 40);
        window.Width = 1000;
        Settle(window);
        window.CapturePlacement();
        window.WindowState = WindowState.Maximized;
        Settle(window);
        window.CapturePlacement();
        var saved = SettingsService.Get();
        Assert.Equal((screen.X + 50, screen.Y + 40, 1000d, 600d, "Maximized"), (saved.WindowX, saved.WindowY, saved.WindowWidth, saved.WindowHeight, saved.WindowMode));
        window.Close();

        // on a screen that is gone: maximised again, its normal bounds the default size centred on the primary screen
        SettingsService.Remember(settings => settings with { WindowX = screen.Right + 4000, WindowY = screen.Y, WindowWidth = 2400, WindowHeight = 1500 });
        var again = new MainWindow();
        var defaults = new AppSettings();
        var height = Math.Min(defaults.WindowHeight, screen.Height / screen.Scaling);
        Assert.Equal(WindowState.Maximized, again.WindowState);
        Assert.Equal((defaults.WindowWidth, height), (again.Width, again.Height));
        Assert.True(MatWindowPlacement.IsVisible(again.Position.X, again.Position.Y, again.Width, again.Height, [screen]));

        // normal and off the screens: centred in the default size
        SettingsService.Remember(settings => settings with { WindowMode = "Normal" });
        var normal = new MainWindow();
        Assert.Equal(WindowState.Normal, normal.WindowState);
        Assert.Equal((defaults.WindowWidth, height), (normal.Width, normal.Height));
        Assert.Equal(screen.X + ((screen.Width - (int)Math.Round(defaults.WindowWidth * screen.Scaling)) / 2), normal.Position.X);
        again.Close();
        normal.Close();
    }

    /// <summary>The demo engine is shown and answers.</summary>
    private static void Connect() => Task.Run(() => EngineService.ConnectOnceAsync()).GetAwaiter().GetResult();

    private static string? FieldError(Control root, string field) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root).OfType<MatFormField>()
            .First(candidate => ThixDock.Controls.FormErrors.GetField(candidate) == field).Error;

    private static (int Width, int Height) PictureSize(string folder, string name)
    {
        using var codec = SkiaSharp.SKCodec.Create(Path.Combine(folder, name));
        return (codec.Info.Width, codec.Info.Height);
    }

    private static RawInputModifiers CommandModifier => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    private static MainWindow Open(double width = 1360, double height = 860)
    {
        SettingsService.Remember(settings => settings with { WindowWidth = width, WindowHeight = height });
        var window = new MainWindow { Width = width, Height = height };
        window.ShowFromTray();
        window.Width = width;
        window.Height = height;
        Settle(window);
        return window;
    }

    /// <summary>Runs the dispatcher until the condition holds (background work), at most five seconds.</summary>
    private static void WaitUntil(Window window, Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            Settle(window);
        }
    }

    private static void Settle(Window window, bool waitLonger = false)
    {
        for (var round = 0; round < (waitLonger ? 30 : 8); round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(waitLonger ? 30 : 15);
        }

        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void Save(Window window, string name)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (ShotFolder is null)
        {
            return;
        }

        Directory.CreateDirectory(ShotFolder);
        frame.Save(Path.Combine(ShotFolder, $"{name}.png"));
    }
}
