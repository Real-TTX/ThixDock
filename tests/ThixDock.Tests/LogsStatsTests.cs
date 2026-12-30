using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;
using ThixDock.Core.Terminal;
using ThixDock.Pages;
using static ThixDock.Tests.UiLoop;

namespace ThixDock.Tests;

/// <summary>
/// The package LOGS: the merged log of a whole stack (StackService.ReadLogsAsync, the tab Logs of a stack), the ANSI colours of logs
/// (AnsiText, LogView) and the CPU and memory of the running containers in the list (ContainerService.MeasureAsync, ContainersPage) – all
/// against the demo engine.
/// </summary>
public sealed class LogsStatsTests
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    // ---- ANSI colours --------------------------------------------------------------------------------------------------

    [Fact]
    public void Colour_sequences_become_styled_pieces_and_leave_the_text()
    {
        var result = AnsiText.Parse("\u001b[32mINFO\u001b[0m ready", AnsiStyle.Default);
        Assert.Equal("INFO ready", result.Text);
        Assert.Equal([new AnsiRun(0, 4, new AnsiStyle(2, false))], result.Runs);
        Assert.True(result.End.IsDefault);

        // bold, bright, back to normal weight and the default colour; the colour goes on into the next piece of the entry
        result = AnsiText.Parse("\u001b[1;31mERR\u001b[22m x \u001b[93mgelb", AnsiStyle.Default);
        Assert.Equal("ERR x gelb", result.Text);
        Assert.Equal([new AnsiRun(0, 3, new AnsiStyle(1, true)), new AnsiRun(3, 3, new AnsiStyle(1, false)), new AnsiRun(6, 4, new AnsiStyle(11, false))], result.Runs);
        Assert.Equal(new AnsiStyle(11, false), result.End);
        var next = AnsiText.Parse("weiter\u001b[39m!", result.End);
        Assert.Equal([new AnsiRun(0, 6, new AnsiStyle(11, false))], next.Runs);
        Assert.True(next.End.IsDefault);

        // 256 colours and true colour become the nearest of the 16; backgrounds are dropped (their numbers too)
        Assert.Equal(1, AnsiText.Parse("\u001b[38;5;196mx", AnsiStyle.Default).End.Color);
        Assert.Equal(10, AnsiText.Parse("\u001b[38;2;20;200;20mx", AnsiStyle.Default).End.Color);
        Assert.Equal(4, AnsiText.Parse("\u001b[38;5;4mx", AnsiStyle.Default).End.Color);
        var background = AnsiText.Parse("\u001b[41;48;5;21;48;2;1;2;3mx", AnsiStyle.Default);
        Assert.Equal("x", background.Text);
        Assert.Empty(background.Runs);

        // every other sequence goes: cursor and erase (CSI), a window title (OSC), a character set, a lone escape at the end
        Assert.Equal("abc", AnsiText.Strip("\u001b[2K\u001b[1Ga\u001b]0;Titel\u0007b\u001b]8;;http://x\u001b\\c\u001b(B\u001b"));
        Assert.Equal("ohne", AnsiText.Strip("ohne"));
    }

    [Fact]
    public void A_colour_is_made_readable_on_the_background_of_the_theme()
    {
        // light yellow and white on a light card get darker, black and dark blue on a dark card lighter; a colour that reads well stays
        foreach (var color in new[] { 3, 7, 11, 15 })
        {
            var rgb = TerminalPalette.Rgb(color, isForeground: true);
            Assert.NotEqual(rgb, AnsiText.Readable(rgb, darkBackground: false));
            Assert.True(Luminance(AnsiText.Readable(rgb, darkBackground: false)) <= 0.28);
        }

        foreach (var color in new[] { 0, 4 })
        {
            var rgb = TerminalPalette.Rgb(color, isForeground: true);
            Assert.True(Luminance(AnsiText.Readable(rgb, darkBackground: true)) >= 0.22);
        }

        var red = TerminalPalette.Rgb(1, isForeground: true);
        Assert.Equal(red, AnsiText.Readable(red, darkBackground: false));
    }

    [AvaloniaFact]
    public void A_log_shows_the_colours_without_the_escapes_and_copies_plain_text()
    {
        using var data = new TestData();
        var panel = new LogPanel("Logs");
        var window = new Window { Width = 900, Height = 400, Content = panel };
        window.Show();
        var log = panel.View;
        log.UseSources(["api", "web"]);
        log.Append(
        [
            new LogLine(null, "\u001b[32mINFO\u001b[0m:     Uvicorn running", false, "api"),
            new LogLine(null, "\u001b[1;33mWARN\u001b[0m slow\nzweite \u001b[31mZeile", false, "web"),
            new LogLine(null, "10%\r\u001b[31m50%\r100%", true),
        ]);
        Assert.DoesNotContain('\u001b', log.Text);
        Assert.Equal("api | INFO:     Uvicorn running\nweb | WARN slow\nweb | zweite Zeile\n100%", log.Text);

        // the pieces stand behind the source; a colour set before a \r still colours what is shown
        Assert.Equal([new AnsiRun(6, 4, new AnsiStyle(2, false))], log.RunsOf(1));
        Assert.Equal([new AnsiRun(6, 4, new AnsiStyle(3, true))], log.RunsOf(2));
        Assert.Equal([new AnsiRun(13, 5, new AnsiStyle(1, false))], log.RunsOf(3));
        Assert.Equal([new AnsiRun(0, 4, new AnsiStyle(1, false))], log.RunsOf(4));
        Assert.True(log.IsErrorLine(4));
        Assert.Equal(0, log.SourceColorOf("api"));
        Assert.Equal(1, log.SourceColorOf("web"));

        // a source nobody named gets the next colour, and the column widens
        log.Append([new LogLine(null, "da", false, "worker")]);
        Assert.Equal(2, log.SourceColorOf("worker"));
        Assert.EndsWith("worker | da", log.Text, StringComparison.Ordinal);

        // the oldest lines go with their colours
        log.MaxLines = 2;
        log.Append([new LogLine(null, "\u001b[34mblau", false)]);
        Assert.Equal([new AnsiRun(0, 4, new AnsiStyle(4, false))], log.RunsOf(2));
        Assert.Equal("worker | da\nblau", log.Text);

        // drawn in both themes: the colourizer runs over every kind of line
        log.MaxLines = 1000;
        log.Append([new LogLine(null, "\u001b[1;35mfett\u001b[0m \u001b[38;5;208morange", false, "api"), new LogLine(null, "\u001b[30mschwarz", false, "web")]);
        Settle(window);
        Save(window, "logs-ansi");
        Avalonia.Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        try
        {
            Settle(window);
            Save(window, "logs-ansi-dark");
        }
        finally
        {
            Avalonia.Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Default;
        }

        panel.ClearButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(0, log.LineCount);
        window.Close();
    }

    // ---- The log of a stack --------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_log_of_a_stack_merges_every_container_by_time_with_its_service()
    {
        using var data = new TestData();
        var containers = (await ContainerService.ListAsync()).Where(container => container.Stack == "shop").ToList();
        var expected = 0;
        foreach (var container in containers)
        {
            var own = new List<LogLine>();
            await ContainerService.ReadLogsAsync(container.Id, follow: false, own.AddRange);
            expected += own.Count;
        }

        var lines = new List<LogLine>();
        var batches = 0;
        await StackService.ReadLogsAsync("shop", follow: false, batch =>
        {
            batches++;
            lines.AddRange(batch);
        });
        Assert.Equal(expected, lines.Count);
        Assert.Equal(["api", "cache", "db", "web"], lines.Select(line => line.Source).Distinct().Order());
        Assert.Equal(lines.Select(line => line.Time).Order(), lines.Select(line => line.Time));
        Assert.Equal(1, batches); // the history comes at once, already in one order

        // the escapes stay in the line: the view reads them
        Assert.Contains(lines, line => line.Source == "api" && line.Text.Contains("\u001b[32minfo", StringComparison.Ordinal));
        await Assert.ThrowsAsync<BusinessException>(() => StackService.ReadLogsAsync("gibt-es-nicht", follow: false, _ => { }));
    }

    [Fact]
    public async Task A_container_that_starts_meanwhile_joins_the_log_of_its_stack()
    {
        using var data = new TestData();
        var lines = new List<LogLine>();
        using var reading = new CancellationTokenSource();
        var task = StackService.ReadLogsAsync("shop", follow: true, batch =>
        {
            lock (lines)
            {
                lines.AddRange(batch);
            }
        }, reading.Token);
        await WaitAsync(() => Count(lines, _ => true) > 0);
        var before = Count(lines, _ => true);

        // a second replica of web (as "docker compose up --scale web=2" would make it), and a container of no stack
        var spec = new RunSpec
        {
            Image = "nginx:1.27-alpine",
            Name = "shop-web-2",
            Labels =
            [
                new EnvironmentVariable("com.docker.compose.project", "shop"),
                new EnvironmentVariable("com.docker.compose.service", "web"),
                new EnvironmentVariable("com.docker.compose.container-number", "2"),
            ],
        };
        var id = await ContainerService.RunAsync(spec);
        var mailpit = (await ContainerService.ListAsync()).Single(container => container.Name == "mailpit");
        EngineEvents.Raise(new EngineEvent("container", "start", mailpit.Id, "mailpit", DateTimeOffset.UtcNow, new Dictionary<string, string>()));
        EngineEvents.Raise(new EngineEvent("container", "start", id, "shop-web-2", DateTimeOffset.UtcNow, new Dictionary<string, string>()));
        await WaitAsync(() => Count(lines, line => line.Source == "web-2") > 0);
        Assert.True(Count(lines, line => line.Source == "web-2") > 0);
        Assert.Equal(0, Count(lines, line => line.Source == "mailpit"));
        Assert.True(Count(lines, _ => true) > before);

        // a container that was read already joins with what it writes after its last line: nothing twice
        var web = (await ContainerService.ListAsync()).Single(container => container.Name == "shop-web-1");
        var webLines = Count(lines, line => line.Source == "web");
        EngineEvents.Raise(new EngineEvent("container", "start", web.Id, "shop-web-1", DateTimeOffset.UtcNow, new Dictionary<string, string>()));
        await Task.Delay(800);
        List<LogLine> web1;
        lock (lines)
        {
            web1 = lines.Where(line => line.Source == "web").ToList();
        }

        Assert.Equal(web1.Count, web1.DistinctBy(line => (line.Time, line.Text)).Count());
        Assert.True(web1.Count >= webLines);

        await reading.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public void The_source_of_a_line_is_the_service_and_the_replica_when_there_are_more()
    {
        static ContainerInfo Container(string name, string service, string number) => new()
        {
            Id = name,
            Name = name,
            Labels = new Dictionary<string, string>
            {
                ["com.docker.compose.project"] = "shop",
                ["com.docker.compose.service"] = service,
                ["com.docker.compose.container-number"] = number,
            },
        };

        var web1 = Container("shop-web-1", "web", "1");
        var web2 = Container("shop-web-2", "web", "2");
        var db = Container("shop-db-1", "db", "1");
        Assert.Equal("db", StackService.SourceOf(db, [web1, web2, db]));
        Assert.Equal("web-1", StackService.SourceOf(web1, [web1, web2, db]));
        Assert.Equal("web-2", StackService.SourceOf(web2, [web1, web2, db]));
        Assert.Equal("web", StackService.SourceOf(web1, [web1, db]));
        Assert.Equal("einzeln", StackService.SourceOf(new ContainerInfo { Name = "einzeln" }, []));
    }

    [AvaloniaFact]
    public void The_stack_page_shows_the_merged_log_with_a_colour_per_service()
    {
        using var data = new TestData();
        SampleData.Create();
        Connect();
        var window = Open();
        window.ShowStacks("shop");
        var form = window.StacksPage.Form;
        WaitUntil(window, () => form.LogsTab.IsVisible);
        Assert.True(form.LogsTab.IsVisible);
        Assert.False(form.IsStreamingLogs); // only the tab shown reads

        form.Tabs.SelectedItem = form.LogsTab;
        var log = form.Logs.View;
        WaitUntil(window, () => log.LineCount > 100);
        Assert.True(form.IsStreamingLogs);
        var lines = log.Text.Split('\n');
        Assert.All(lines, line => Assert.Matches("^(api|cache|db|web) +\\| ", line));
        Assert.DoesNotContain('\u001b', log.Text);
        Assert.Equal([0, 1, 2, 3], new[] { "api", "cache", "db", "web" }.Select(service => log.SourceColorOf(service) ?? -1));
        Assert.Contains(Enumerable.Range(1, log.LineCount), line => log.RunsOf(line).Any(run => run.Style.Color == 2));
        Save(window, "stack-logs");

        // the times in front: the log is read again
        form.Logs.TimesBox.IsChecked = true;
        WaitUntil(window, () => log.LineCount > 100 && System.Text.RegularExpressions.Regex.IsMatch(log.Text.Split('\n')[0], "\\| \\d\\d\\.\\d\\d\\. \\d\\d:\\d\\d:\\d\\d  "));
        Assert.Matches("\\| \\d\\d\\.\\d\\d\\. \\d\\d:\\d\\d:\\d\\d  ", log.Text.Split('\n')[0]);

        // another page: the log ends; back on the page it reads again
        window.ShowContainers();
        Settle(window);
        Assert.False(form.IsStreamingLogs);
        window.ShowStacks();
        Settle(window);
        Assert.True(form.IsStreamingLogs);

        // back to the list: the log ends; a stack without containers has no tab Logs
        window.StacksPage.ShowList();
        Settle(window);
        Assert.False(form.IsStreamingLogs);
        window.StacksPage.ShowStack("blog");
        Settle(window, waitLonger: true);
        Assert.False(form.LogsTab.IsVisible);
        window.Close();
    }

    // ---- CPU and memory in the list ----------------------------------------------------------------------------------

    [Fact]
    public async Task Measurements_run_at_most_four_at_a_time_and_each_comes_when_it_is_there()
    {
        using var data = new TestData();
        var running = (await ContainerService.ListAsync()).Where(container => container.IsRunning).Select(container => container.Id).ToList();
        Assert.Equal(7, running.Count);
        DemoEngine.Shared.StatsDelay = TimeSpan.FromMilliseconds(150);
        var measured = new List<(string Id, ContainerStats Stats)>();
        await ContainerService.MeasureAsync(running, (id, stats) =>
        {
            lock (measured)
            {
                measured.Add((id, stats));
            }
        });
        Assert.Equal(running.Order(), measured.Select(entry => entry.Id).Order());
        Assert.All(measured, entry => Assert.True(entry.Stats.MemoryUsage > 0));
        Assert.Equal(7, DemoEngine.Shared.StatsRequests);
        Assert.InRange(DemoEngine.Shared.MostStatsAtOnce, 2, ContainerService.MaxMeasurementsAtOnce);

        // a container that went meanwhile is left out; nothing to measure is no round
        await ContainerService.MeasureAsync(["gibt-es-nicht", running[0]], (id, _) => Assert.Equal(running[0], id));
        await ContainerService.MeasureAsync([], (_, _) => Assert.Fail("nothing to measure"));
        DemoEngine.Shared.IsDown = true;
        try
        {
            await Assert.ThrowsAsync<BusinessException>(() => ContainerService.MeasureAsync(running, (_, _) => { }));
        }
        finally
        {
            DemoEngine.Shared.IsDown = false;
        }
    }

    [AvaloniaFact]
    public void The_container_list_shows_cpu_and_memory_of_the_running_ones_and_their_totals()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowContainers();
        var page = window.ContainersPage;
        page.StatsInterval = TimeSpan.FromMilliseconds(150);
        WaitUntil(window, () => page.Stats.Count == 7);
        Assert.Equal(7, page.Stats.Count);
        var web = page.Containers.Single(container => container.Name == "shop-web-1");
        var stats = page.Stats[web.Id];
        var texts = Texts(page.Table);
        Assert.Contains($"{stats.CpuPercent.ToString("0.0", German)} %", texts);
        Assert.Contains(Ui.FormatSize(stats.MemoryUsage), texts);
        var cpu = page.Stats.Values.Sum(value => value.CpuPercent).ToString("0.#", German);
        var memory = Ui.FormatSize(page.Stats.Values.Sum(value => value.MemoryUsage));
        Assert.Equal($"9 Container · 7 laufen · {cpu} % CPU · {memory}", page.CountText);
        Save(window, "containers-stats");

        // the stopped ones: a dash, never measured
        page.Toolbar.FilterIndex = 2;
        Settle(window);
        Assert.Equal(4, Texts(page.Table).Count(text => text == "–"));
        Assert.Equal($"2 von 9 Containern · {cpu} % CPU · {memory}", page.CountText);
        page.Toolbar.FilterIndex = 0;

        // the numbers sort the list (the stopped ones last)
        page.Grouped.IsChecked = false;
        page.Toolbar.SortIndex = 4;
        Settle(window);
        var rows = page.Table.Items.OfType<ContainersPage.ContainerRow>().ToList();
        var byCpu = rows.Take(7).Select(row => page.Stats[row.Info.Id].CpuPercent).ToList();
        Assert.Equal(byCpu.OrderDescending(), byCpu);
        Assert.All(rows.Skip(7), row => Assert.False(row.Info.IsRunning));
        page.Toolbar.SortIndex = 0;
        page.Grouped.IsChecked = true;

        // rounds go on while the list shows; another page, the details or the tray stop them
        var requests = DemoEngine.Shared.StatsRequests;
        WaitUntil(window, () => DemoEngine.Shared.StatsRequests >= requests + 7);
        Assert.True(DemoEngine.Shared.StatsRequests >= requests + 7);
        window.ShowImages();
        AssertNoMeasurements(window);
        window.ShowContainers();
        WaitUntil(window, () => page.IsMeasuring || DemoEngine.Shared.StatsRequests > requests);
        page.ShowDetails(web.Id);
        AssertNoMeasurements(window);
        page.ShowList();
        requests = DemoEngine.Shared.StatsRequests;
        WaitUntil(window, () => DemoEngine.Shared.StatsRequests > requests);
        Assert.True(DemoEngine.Shared.StatsRequests > requests);
        window.Close(); // to the tray
        AssertNoMeasurements(window);
        window.ShowFromTray();
        requests = DemoEngine.Shared.StatsRequests;
        WaitUntil(window, () => DemoEngine.Shared.StatsRequests > requests);
        Assert.True(DemoEngine.Shared.StatsRequests > requests);

        // a stopped container loses its numbers
        Task.Run(() => ContainerService.StopAsync([web.Id])).GetAwaiter().GetResult();
        _ = page.LoadAsync();
        WaitUntil(window, () => !page.Stats.ContainsKey(web.Id) && page.Containers.Any(container => container.Id == web.Id && !container.IsRunning));
        Assert.False(page.Stats.ContainsKey(web.Id));
        window.Close();
    }

    [AvaloniaFact]
    public void The_rounds_go_on_in_a_window_where_nothing_else_happens()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowContainers();
        var page = window.ContainersPage;
        page.StatsInterval = TimeSpan.FromSeconds(1); // the window has long come to rest when the next round is due
        WaitUntil(window, () => page.Stats.Count == 7);
        Assert.Equal(7, page.Stats.Count);
        for (var round = 2; round <= 3; round++)
        {
            var requests = DemoEngine.Shared.StatsRequests;
            WaitUntil(window, () => DemoEngine.Shared.StatsRequests >= requests + 7);
            Assert.True(DemoEngine.Shared.StatsRequests >= requests + 7, $"round {round} never began");
        }

        window.Close();
    }

    [AvaloniaFact]
    public void A_slow_engine_gets_one_round_at_a_time_and_never_more_than_four_measurements()
    {
        using var data = new TestData();
        Connect();
        DemoEngine.Shared.StatsDelay = TimeSpan.FromMilliseconds(250);
        var window = Open();
        window.ShowContainers();
        var page = window.ContainersPage;
        page.StatsInterval = TimeSpan.FromMilliseconds(20);

        // the list does not wait for the numbers
        WaitUntil(window, () => page.Containers.Count == 9);
        Assert.Equal(9, page.Containers.Count);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(2.5))
        {
            _ = page.LoadAsync(); // the list reloads (events) while a round runs
            Settle(window);
        }

        Assert.Equal(7, page.Stats.Count);
        Assert.InRange(DemoEngine.Shared.MostStatsAtOnce, 1, ContainerService.MaxMeasurementsAtOnce);

        // two rounds of 7 at once would need 8 at a time; one round of 7 in waves of 4 takes two delays: at most one request per delay and slot
        Assert.True(DemoEngine.Shared.StatsRequests <= 7 * (int)Math.Ceiling(watch.Elapsed.TotalMilliseconds / 500 + 1), $"{DemoEngine.Shared.StatsRequests} measurements");
        window.Close();
    }

    // ---- Helpers --------------------------------------------------------------------------------------------------------

    private static void AssertNoMeasurements(Window window)
    {
        Settle(window);
        var requests = DemoEngine.Shared.StatsRequests;
        Settle(window, waitLonger: true);
        Settle(window, waitLonger: true);
        Assert.Equal(requests, DemoEngine.Shared.StatsRequests);
    }

    private static int Count(List<LogLine> lines, Func<LogLine, bool> condition)
    {
        lock (lines)
        {
            return lines.Count(condition);
        }
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            await Task.Delay(20);
        }
    }

    private static double Luminance(uint rgb)
    {
        static double Channel(uint value)
        {
            var share = value / 255.0;
            return share <= 0.03928 ? share / 12.92 : Math.Pow((share + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel((rgb >> 16) & 0xFF) + 0.7152 * Channel((rgb >> 8) & 0xFF) + 0.0722 * Channel(rgb & 0xFF);
    }

    private static List<string> Texts(Control root) => root.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? "").ToList();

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

    private static void Save(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("THIXDOCK_SCREENSHOTS") is not { Length: > 0 } folder)
        {
            return;
        }

        Directory.CreateDirectory(folder);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var frame = window.CaptureRenderedFrame();
        frame?.Save(Path.Combine(folder, $"{name}.png"));
    }
}
