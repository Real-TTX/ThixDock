using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;
using ThixDock.Pages;

namespace ThixDock.Tests;

/// <summary>
/// The window and its pages where they meet the engine over time: streams that end when a page is left, a terminal that opens once, the tray's
/// list of running containers, the action bar's names of icon-only buttons, the Hub search, the log with carriage returns, the run form's --rm.
/// </summary>
public sealed class UiFixTests
{
    [AvaloniaFact]
    public void Leaving_the_containers_page_or_hiding_the_window_ends_the_streams_and_coming_back_starts_them_again()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        var web = RunningWeb();
        window.ShowContainers(web.Id);
        var details = window.ContainersPage.Details;
        WaitUntil(window, () => details.Details is not null);
        details.ShowTab(ContainerDetailView.LogsTab);
        WaitUntil(window, () => details.Logs.LineCount > 10);
        Assert.True(details.IsStreaming);

        window.ShowImages();
        Settle(window);
        Assert.False(details.IsStreaming);

        window.ShowContainers();
        WaitUntil(window, () => details.IsStreaming && details.Logs.LineCount > 10);
        Assert.True(details.IsStreaming);
        Assert.Same(details, window.ContainersPage.Content);

        window.ShowAbout();
        Settle(window);
        Assert.False(details.IsStreaming);
        window.ShowContainers();
        WaitUntil(window, () => details.IsStreaming);

        // the X hides the window into the tray: nothing streams there; back from the tray it streams again
        window.Close();
        Settle(window);
        Assert.False(window.IsVisible);
        Assert.False(details.IsStreaming);
        window.ShowFromTray();
        WaitUntil(window, () => details.IsStreaming);
        Assert.True(details.IsStreaming);
        details.Leave();
        window.Close();
    }

    [AvaloniaFact]
    public void After_going_back_to_the_list_an_event_of_the_container_opens_no_stream_and_no_terminal()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        var web = RunningWeb();
        window.ShowContainers(web.Id);
        var page = window.ContainersPage;
        var details = page.Details;
        WaitUntil(window, () => details.Details is not null);
        details.ShowTab(ContainerDetailView.LogsTab);
        WaitUntil(window, () => details.Logs.LineCount > 10);

        // back to the list; the container stops: the hidden log does not stream again
        page.ShowList();
        Settle(window);
        Assert.False(details.IsStreaming);
        Task.Run(() => ContainerService.StopAsync([web.Id])).GetAwaiter().GetResult();
        EngineEvents.Raise(Event("die", web));
        Settle(window, waitLonger: true);
        Assert.False(details.IsStreaming);

        // the stopped container on its terminal tab, back to the list; it starts: no shell opens behind the list
        window.ShowContainers(web.Id);
        WaitUntil(window, () => details.Details is not null);
        details.ShowTab(ContainerDetailView.TerminalTab);
        Settle(window);
        page.ShowList();
        Settle(window);
        Task.Run(() => ContainerService.StartAsync([web.Id])).GetAwaiter().GetResult();
        EngineEvents.Raise(Event("start", web));
        Settle(window, waitLonger: true);
        Assert.False(details.HasTerminal);
        Assert.False(details.IsStreaming);
        window.Close();
    }

    [AvaloniaFact]
    public void A_terminal_still_opening_when_the_view_is_left_is_closed_and_only_one_opens_at_a_time()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        var web = RunningWeb();
        window.ShowContainers(web.Id);
        var details = window.ContainersPage.Details;
        WaitUntil(window, () => details.Details is not null);

        // the terminal tab opens a shell; "Zurück" before it is there
        details.ShowTab(ContainerDetailView.TerminalTab);
        details.Leave();
        Settle(window, waitLonger: true);
        Assert.False(details.HasTerminal);
        Assert.False(details.IsStreaming);

        // terminal, logs, terminal again while the first shell is opening: one shell
        window.ShowContainers(web.Id);
        WaitUntil(window, () => details.Details is not null);
        details.ShowTab(ContainerDetailView.TerminalTab);
        details.ShowTab(ContainerDetailView.LogsTab);
        details.ShowTab(ContainerDetailView.TerminalTab);
        WaitUntil(window, () => details.HasTerminal && details.Terminal.Buffer.ScreenText().Contains("/app#", StringComparison.Ordinal));
        Assert.True(details.HasTerminal);
        details.Leave();
        Settle(window);
        Assert.False(details.HasTerminal);
        window.Close();
    }

    [AvaloniaFact]
    public void A_container_opened_by_its_name_follows_the_events_of_the_engine()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        var web = RunningWeb();

        // a volume's users are names: the details are opened with the name
        window.ShowContainers(web.Name);
        var details = window.ContainersPage.Details;
        WaitUntil(window, () => details.Details is not null);
        Assert.True(details.Details!.Info.IsRunning);

        Task.Run(() => ContainerService.StopAsync([web.Id])).GetAwaiter().GetResult();
        EngineEvents.Raise(Event("die", web));
        WaitUntil(window, () => details.Details?.Info.IsRunning == false);
        Assert.False(details.Details!.Info.IsRunning);
        details.Leave();
        window.Close();
    }

    [AvaloniaFact]
    public void Stopping_a_paused_container_says_it_was_stopped()
    {
        using var data = new TestData();
        Connect();
        var web = RunningWeb();
        Task.Run(() => ContainerService.PauseAsync([web.Id])).GetAwaiter().GetResult();
        var window = Open();
        window.ShowContainers(web.Id);
        var details = window.ContainersPage.Details;
        WaitUntil(window, () => details.Details is not null);
        Assert.Equal(ContainerState.Paused, details.Details!.Info.State);

        var actions = Descendants(details).OfType<ActionBar>().Single();
        var stop = actions.Children.OfType<Button>().Single(button => button.Content is IconLabel { Text: "Stoppen" });
        stop.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        WaitUntil(window, () => details.Details?.Info.State is not ContainerState.Paused);
        Assert.Equal($"„{web.Name}“ wurde gestoppt.", details.Message.Text);
        details.Leave();
        window.Close();
    }

    [AvaloniaFact]
    public void The_tray_lists_the_running_containers_when_the_engine_comes_up_after_it_and_follows_the_events()
    {
        using var data = new TestData();
        using var tray = new Tray.TrayIcon(App.Instance);
        var window = Open();

        // the engine answers after the tray was built (start-up): the tray lists its running containers
        Connect();
        WaitWithTimers(() => OwnItems(tray).Contains("shop-web-1"));
        Assert.Contains("shop-web-1", OwnItems(tray));

        // a burst of events: one list, the newest
        var web = RunningWeb();
        Task.Run(() => ContainerService.StopAsync([web.Id])).GetAwaiter().GetResult();
        for (var index = 0; index < 5; index++)
        {
            EngineEvents.Raise(Event(index % 2 == 0 ? "die" : "start", web));
        }

        WaitWithTimers(() => !OwnItems(tray).Contains("shop-web-1"));
        Assert.DoesNotContain("shop-web-1", OwnItems(tray));
        window.Close();
    }

    [AvaloniaFact]
    public void A_button_with_only_its_icon_is_named_by_its_current_words_and_a_tooltip_of_its_own_stays()
    {
        using var data = new TestData();
        var toggle = PageLayout.Button("play", "Starten");
        var own = PageLayout.Button("upload", "Bereitstellen");
        ToolTip.SetTip(own, "Startet den Stack");
        var bar = new ActionBar
        {
            Children =
            {
                PageLayout.Button("eye", "Öffnen mit langem Text"), PageLayout.Button("copy", "Duplizieren mit langem Text"), toggle, own,
            },
        };
        var window = new Window { Width = 220, Height = 200, Content = bar };
        window.Show();
        Settle(window);
        Assert.True(bar.CompactCount >= 2);
        Assert.False(((IconLabel)toggle.Content!).IsTextVisible);
        Assert.Equal("Starten", ToolTip.GetTip(toggle));
        Assert.Equal("Starten", AutomationProperties.GetName(toggle));
        Assert.Equal("Startet den Stack", ToolTip.GetTip(own));
        Assert.Equal("Bereitstellen", AutomationProperties.GetName(own));

        // the words change (Starten → Stoppen) while the button shows only its icon
        toggle.Content = new IconLabel { Icon = "stop", Text = "Stoppen" };
        Settle(window);
        Assert.False(((IconLabel)toggle.Content!).IsTextVisible);
        Assert.Equal("Stoppen", ToolTip.GetTip(toggle));
        Assert.Equal("Stoppen", AutomationProperties.GetName(toggle));

        // wide again: the words are back, the bar takes back what it gave, the page's tooltip stays
        window.Width = 1600;
        Settle(window);
        Assert.Equal(0, bar.CompactCount);
        Assert.Null(ToolTip.GetTip(toggle));
        Assert.Null(AutomationProperties.GetName(toggle));
        Assert.Equal("Startet den Stack", ToolTip.GetTip(own));
        Assert.Null(AutomationProperties.GetName(own));
        window.Close();
    }

    [AvaloniaFact]
    public void The_newest_hub_search_wins()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowImages();
        var page = window.ImagesPage;
        page.ShowHubSearch();
        var search = page.HubSearch;
        Settle(window);
        search.TermBox.Text = "postgres";
        var first = search.SearchAsync();
        search.TermBox.Text = "redis";
        var second = search.SearchAsync();
        WaitUntil(window, () => first.IsCompleted && second.IsCompleted);
        Assert.Equal("redis", Assert.Single(search.Results).Name);
        Assert.True(Descendants(search).OfType<Button>().Single(button => button.Content is IconLabel { Text: "Suchen" }).IsEnabled);
        window.Close();
    }

    [AvaloniaFact]
    public void A_log_line_with_carriage_returns_is_one_line_and_the_error_lines_stay_in_place()
    {
        using var data = new TestData();
        var log = new LogView("Logs");
        var window = new Window { Width = 600, Height = 400, Content = log };
        window.Show();
        log.Append(
        [
            new LogLine(null, "start", false),
            new LogLine(null, "10%\r50%\r100%", false),
            new LogLine(null, "fehler eins", true),
            new LogLine(null, "zwei\nZeilen\r", false),
            new LogLine(null, "fehler zwei", true),
        ]);
        Assert.Equal(6, log.LineCount);
        Assert.Equal(log.LineCount, log.Editor.Document.LineCount);
        Assert.Equal("start\n100%\nfehler eins\nzwei\nZeilen\nfehler zwei", log.Text);
        Assert.Equal([false, false, true, false, false, true], Enumerable.Range(1, 6).Select(log.IsErrorLine));

        // the oldest lines go: the document keeps exactly MaxLines
        log.MaxLines = 4;
        log.Append([new LogLine(null, "a\rb", true)]);
        Assert.Equal(4, log.LineCount);
        Assert.Equal(4, log.Editor.Document.LineCount);
        Assert.Equal("zwei\nZeilen\nfehler zwei\nb", log.Text);
        Assert.Equal([false, false, true, true], Enumerable.Range(1, 4).Select(log.IsErrorLine));
        window.Close();
    }

    [AvaloniaFact]
    public void The_restart_choice_is_hidden_for_a_container_that_removes_itself()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowRunForm();
        var editor = window.ContainersPage.RunForm.Editor;
        Settle(window);
        Assert.True(editor.RestartField.IsVisible);
        editor.AutoRemoveBox.IsChecked = true;
        Assert.False(editor.RestartField.IsVisible);
        editor.AutoRemoveBox.IsChecked = false;
        Assert.True(editor.RestartField.IsVisible);

        // a spec with --rm (a template): hidden, and the hidden choice stays "Nie"
        editor.Load(new RunSpec { Image = "alpine", AutoRemove = true, Restart = RestartPolicy.Always });
        Assert.False(editor.RestartField.IsVisible);
        Assert.Equal(default, editor.Read().Restart);
        editor.Load(new RunSpec { Image = "alpine", Restart = RestartPolicy.Always });
        Assert.True(editor.RestartField.IsVisible);
        Assert.Equal(RestartPolicy.Always, editor.Read().Restart);
        window.Close();
    }

    private static ContainerInfo RunningWeb() =>
        Task.Run(() => ContainerService.ListAsync()).GetAwaiter().GetResult().Single(container => container.Name == "shop-web-1");

    private static EngineEvent Event(string action, ContainerInfo container) =>
        new("container", action, container.Id, container.Name, DateTimeOffset.UtcNow, new Dictionary<string, string>());

    private static List<string> OwnItems(Tray.TrayIcon tray) =>
        tray.Menu.Build().Where(entry => entry.Role == MatTrayRole.Own).Select(entry => entry.Text).ToList();

    private static IEnumerable<Avalonia.Visual> Descendants(Avalonia.Visual root) => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root);

    /// <summary>The demo engine is shown and answers.</summary>
    private static void Connect() => Task.Run(() => EngineService.ConnectOnceAsync()).GetAwaiter().GetResult();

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

    /// <summary>Runs the dispatcher's loop (its timers fire there, not in RunJobs) until the condition holds, at most twenty seconds (a runner of GitHub can be slow).</summary>
    private static void WaitWithTimers(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            using var slice = new CancellationTokenSource(30);
            Dispatcher.UIThread.MainLoop(slice.Token);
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
}
