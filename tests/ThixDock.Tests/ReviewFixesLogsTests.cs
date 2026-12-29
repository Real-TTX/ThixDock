using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit.Rendering;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;
using ThixDock.Pages;

namespace ThixDock.Tests;

/// <summary>
/// The review fixes of the package LOGS: a paused (or restarted) container joins the stack log again, the history of a stack waits for every
/// container, the LogView drops its oldest lines and colours long lines in linear time, Suchen opens the one search panel of the editor, and a
/// heading of the container list acts only on the containers shown under it.
/// </summary>
public sealed class ReviewFixesLogsTests
{
    // ---- #17: unpause and restart join the merged log again ----------------------------------------------------------------

    [Fact]
    public async Task A_paused_container_joins_the_log_of_its_stack_again_when_it_is_unpaused_or_restarts()
    {
        using var data = new TestData();
        var cache = (await ContainerService.ListAsync()).Single(container => container.Name == "shop-cache-1");
        await ContainerService.PauseAsync([cache.Id]);

        var lines = new List<LogLine>();
        using var reading = new CancellationTokenSource();
        var task = StackService.ReadLogsAsync("shop", follow: true, batch =>
        {
            lock (lines)
            {
                lines.AddRange(batch);
            }
        }, reading.Token);
        await WaitAsync(() => Count(lines) > 0 && DemoEngine.Shared.LogReadsOf("shop-cache-1") > 0);
        var reads = DemoEngine.Shared.LogReadsOf("shop-cache-1");
        Assert.True(reads > 0); // its last lines, read once while it was paused

        await ContainerService.UnpauseAsync([cache.Id]);
        EngineEvents.Raise(new EngineEvent("container", "unpause", cache.Id, cache.Name, DateTimeOffset.UtcNow, new Dictionary<string, string>()));
        await WaitAsync(() => DemoEngine.Shared.LogReadsOf("shop-cache-1") > reads);
        Assert.True(DemoEngine.Shared.LogReadsOf("shop-cache-1") > reads, "unpaused, the container is read again");

        reads = DemoEngine.Shared.LogReadsOf("shop-cache-1");
        EngineEvents.Raise(new EngineEvent("container", "restart", cache.Id, cache.Name, DateTimeOffset.UtcNow, new Dictionary<string, string>()));
        await WaitAsync(() => DemoEngine.Shared.LogReadsOf("shop-cache-1") > reads);
        Assert.True(DemoEngine.Shared.LogReadsOf("shop-cache-1") > reads, "restarted, the container is read again");

        // nothing twice: it goes on after its last line
        List<LogLine> own;
        lock (lines)
        {
            own = lines.Where(line => line.Source == "cache").ToList();
        }

        Assert.Equal(own.Count, own.DistinctBy(line => (line.Time, line.Text)).Count());
        await reading.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    // ---- #18: the history waits for every container ----------------------------------------------------------------------

    [Fact]
    public async Task The_history_of_a_stack_waits_for_a_slow_container_so_every_last_line_comes_in_the_order_of_times()
    {
        using var data = new TestData();
        DemoEngine.Shared.LogDelays["shop-db-1"] = TimeSpan.FromMilliseconds(1100); // a big json-file log, a slow connection
        var batches = new List<IReadOnlyList<LogLine>>();
        using var reading = new CancellationTokenSource();
        var task = StackService.ReadLogsAsync("shop", follow: true, batch =>
        {
            lock (batches)
            {
                batches.Add(batch);
            }
        }, reading.Token);
        await WaitAsync(() => Lines(batches).Any(line => line.Source == "db"));
        await Task.Delay(300);
        await reading.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);

        var all = Lines(batches);
        Assert.Contains(all, line => line.Source == "db");
        IReadOnlyList<LogLine> first;
        lock (batches)
        {
            first = batches[0];
        }

        Assert.Contains(first, line => line.Source == "db"); // the history came at once, with the slow container
        Assert.Equal(["api", "cache", "db", "web"], first.Select(line => line.Source).Distinct().Order());
        Assert.Equal(all.Select(line => line.Time).Order(), all.Select(line => line.Time));
    }

    // ---- #19: dropping the oldest lines --------------------------------------------------------------------------------

    [AvaloniaFact]
    public void Dropping_the_oldest_lines_keeps_every_mark_on_its_line()
    {
        var log = new LogView("Logs") { MaxLines = 1000, Follow = false };
        for (var number = 1; number <= 3000; number++)
        {
            log.Append([Line(number)]);
        }

        Assert.Equal(1000, log.LineCount);
        for (var line = 1; line <= 1000; line++)
        {
            var number = 2000 + line;
            Assert.Equal($"Zeile {number}", log.Editor.Document.GetText(log.Editor.Document.GetLineByNumber(line)));
            Assert.Equal([new AnsiRunExpected(0, 5, number % 7 + 1)], log.RunsOf(line).Select(run => new AnsiRunExpected(run.Start, run.Length, run.Style.Color)));
            Assert.Equal(number % 3 == 0, log.IsErrorLine(line));
        }

        // the marks of the dropped lines went with them
        Assert.Equal(1000 + Enumerable.Range(2001, 1000).Count(number => number % 3 == 0), log.MarkedLineCount);

        // a new reading starts at line 1 again
        log.Clear();
        log.Append([Line(3)]);
        Assert.True(log.IsErrorLine(1));
        Assert.Single(log.RunsOf(1));
    }

    [AvaloniaFact]
    public void A_full_log_takes_new_lines_without_rebuilding_its_marks()
    {
        var log = new LogView("Logs") { Follow = false };
        log.Append(Enumerable.Range(1, log.MaxLines).Select(Line).ToList());
        Assert.Equal(log.MaxLines, log.LineCount);

        // one line per append, as a container's log comes: before, every append copied all 50 000 marks
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var number = log.MaxLines + 1; number <= log.MaxLines + 3000; number++)
        {
            log.Append([Line(number)]);
        }

        watch.Stop();
        Assert.Equal(log.MaxLines, log.LineCount);
        Assert.Equal([new AnsiRunExpected(0, 5, (3000 + 1) % 7 + 1)], log.RunsOf(1).Select(run => new AnsiRunExpected(run.Start, run.Length, run.Style.Color)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"3000 appends took {watch.ElapsedMilliseconds} ms");
    }

    // ---- #20: colouring a line of thousands of colours ------------------------------------------------------------------

    [AvaloniaFact]
    public void A_line_of_thousands_of_colours_is_coloured_in_one_pass()
    {
        var log = new LogView("Logs");
        var window = new Window { Width = 900, Height = 400, Content = log };
        window.Show();
        log.Append([new LogLine(null, "\u001b[31mrot\u001b[0m und \u001b[1;32mgrün\u001b[0m.", false)]);
        var huge = string.Concat(Enumerable.Range(0, Runs).Select(index => $"\u001b[3{index % 6 + 1}mx"));
        log.Append([new LogLine(null, huge, false)]);
        Settle(window);
        var textView = log.Editor.TextArea.TextView;

        // the small line: exactly its runs are coloured, the rest keeps the colour of the text
        var small = textView.GetOrConstructVisualLine(log.Editor.Document.GetLineByNumber(1));
        var plain = BrushAt(small, 5);
        var red = BrushAt(small, 0);
        var green = BrushAt(small, 9);
        Assert.NotEqual(plain, red);
        Assert.NotEqual(plain, green);
        Assert.NotEqual(red, green);
        Assert.Equal(red, BrushAt(small, 2));
        Assert.Equal(plain, BrushAt(small, 3));
        Assert.Equal(plain, BrushAt(small, 7));
        Assert.Equal(green, BrushAt(small, 11));
        Assert.Equal(plain, BrushAt(small, 12));
        Assert.Equal(Avalonia.Media.FontWeight.Bold, ElementAt(small, 9).TextRunProperties.Typeface.Weight);
        Assert.NotEqual(Avalonia.Media.FontWeight.Bold, ElementAt(small, 0).TextRunProperties.Typeface.Weight);

        // the huge line: the colourizer alone (timed between two stamps around it) takes a moment, and every run has its colour (none left out);
        // one ChangeLinePart per run scanned the line from its start each time – seconds for 40 000 runs
        var colorizer = textView.LineTransformers.Single(transformer => transformer.GetType().Name == "LineColorizer");
        var before = new Stamp();
        var after = new Stamp();
        textView.LineTransformers.Insert(textView.LineTransformers.IndexOf(colorizer), before);
        textView.LineTransformers.Insert(textView.LineTransformers.IndexOf(colorizer) + 1, after);
        textView.Redraw();
        var visual = textView.GetOrConstructVisualLine(log.Editor.Document.GetLineByNumber(2));
        var colouring = after.Last - before.Last;
        Assert.True(colouring > TimeSpan.Zero);
        Assert.True(colouring < TimeSpan.FromMilliseconds(500), $"colouring the line took {colouring.TotalMilliseconds:0} ms");
        Assert.True(visual.Elements.Count >= Runs);
        Assert.Equal(BrushAt(visual, 0), BrushAt(visual, 6));
        Assert.NotEqual(BrushAt(visual, 0), BrushAt(visual, 1));
        Assert.Equal(BrushAt(visual, Runs - 6), BrushAt(visual, 0));
        Assert.NotEqual(plain, BrushAt(visual, Runs - 1));
        window.Close();
    }

    private const int Runs = 40_002; // a multiple of the six colours

    /// <summary>Notes the time it runs: two of them around the colourizer time it alone.</summary>
    private sealed class Stamp : IVisualLineTransformer
    {
        public TimeSpan Last { get; private set; }

        public void Transform(ITextRunConstructionContext context, IList<VisualLineElement> elements) => Last = System.Diagnostics.Stopwatch.GetElapsedTime(0);
    }

    // ---- #21: Suchen opens the one search panel ------------------------------------------------------------------------

    [AvaloniaFact]
    public void Suchen_opens_the_one_search_panel_of_the_editor_however_often_it_is_clicked()
    {
        var panel = new LogPanel("Logs");
        var window = new Window { Width = 900, Height = 400, Content = panel };
        window.Show();
        panel.View.AppendLines("eins", "zwei", "drei");
        Settle(window);
        var editor = panel.View.Editor;
        var handlers = editor.TextArea.DefaultInputHandler.NestedInputHandlers.Count;
        Assert.NotNull(editor.SearchPanel);

        for (var click = 0; click < 3; click++)
        {
            panel.SearchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle(window);
        }

        Assert.False(editor.SearchPanel!.IsClosed);
        Assert.Equal(handlers, editor.TextArea.DefaultInputHandler.NestedInputHandlers.Count);
        Assert.Single(editor.GetVisualDescendants().OfType<AvaloniaEdit.Search.SearchPanel>());
        window.Close();
    }

    // ---- #28: a heading acts only on the containers shown under it ----------------------------------------------------

    [AvaloniaFact]
    public void A_selected_heading_acts_only_on_the_containers_the_search_shows_under_it()
    {
        using var data = new TestData();
        Task.Run(() => EngineService.ConnectOnceAsync()).GetAwaiter().GetResult();
        var window = OpenWindow();
        window.ShowContainers();
        var page = window.ContainersPage;
        WaitUntil(window, () => page.Containers.Count == 9);
        var shop = page.Containers.Where(container => container.Stack == "shop").ToList();
        Assert.Equal(4, shop.Count(container => container.IsRunning));

        // search "web": under the heading "shop" stands shop-web-1 only
        page.Grouped.IsChecked = true;
        page.Toolbar.Search.Text = "shop-web";
        Settle(window);
        var heading = page.Table.Items.OfType<TableGroup>().Single(group => group.Key == "shop");
        Assert.Equal(["shop-web-1"], page.Table.Items.OfType<ContainersPage.ContainerRow>().Where(row => row.Info.Stack == "shop").Select(row => row.Info.Name));
        page.Table.SelectedItem = heading;
        Settle(window);

        // Beenden erzwingen asks about the one shown, not about the four of the stack; cancelled, nothing happens
        Assert.True(page.KillButton.IsEnabled);
        Click(page.KillButton);
        WaitUntil(window, () => window.OwnedWindows.Count > 0);
        var dialog = Assert.Single(window.OwnedWindows);
        var question = string.Join(" ", dialog.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));
        Assert.Contains("„shop-web-1“ wird sofort beendet", question, StringComparison.Ordinal);
        Assert.DoesNotContain("4 laufende Container", question, StringComparison.Ordinal);
        Click(dialog.GetVisualDescendants().OfType<Button>().First(button => button.Content is IconLabel { Icon: "x" }));
        Settle(window);

        // Stoppen (no question) stops only the one shown
        Click(page.StopButton);
        WaitUntil(window, () => page.Containers.Any(container => container.Name == "shop-web-1" && !container.IsRunning));
        var after = Task.Run(() => ContainerService.ListAsync()).GetAwaiter().GetResult().Where(container => container.Stack == "shop").ToList();
        Assert.False(after.Single(container => container.Name == "shop-web-1").IsRunning);
        Assert.Equal(3, after.Count(container => container.IsRunning));
        Assert.Contains("„shop-web-1“ wurde gestoppt", page.Message.Text, StringComparison.Ordinal);
        window.Close();
    }

    // ---- Helpers --------------------------------------------------------------------------------------------------------

    private sealed record AnsiRunExpected(int Start, int Length, int Color);

    /// <summary>Line <paramref name="number"/>: "Zeile n" with "Zeile" in a colour of its own, every third one of the error output.</summary>
    private static LogLine Line(int number) => new(null, $"\u001b[3{number % 7 + 1}mZeile\u001b[0m {number}", number % 3 == 0);

    private static VisualLineElement ElementAt(VisualLine line, int offset) =>
        line.Elements.First(element => element.RelativeTextOffset <= offset && offset < element.RelativeTextOffset + element.DocumentLength);

    private static Avalonia.Media.IBrush? BrushAt(VisualLine line, int offset) => ElementAt(line, offset).TextRunProperties.ForegroundBrush;

    private static List<LogLine> Lines(List<IReadOnlyList<LogLine>> batches)
    {
        lock (batches)
        {
            return batches.SelectMany(batch => batch).ToList();
        }
    }

    private static int Count(List<LogLine> lines)
    {
        lock (lines)
        {
            return lines.Count;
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

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static MainWindow OpenWindow(double width = 1360, double height = 860)
    {
        SettingsService.Remember(settings => settings with { WindowWidth = width, WindowHeight = height });
        var window = new MainWindow { Width = width, Height = height };
        window.ShowFromTray();
        window.Width = width;
        window.Height = height;
        Settle(window);
        return window;
    }

    private static void WaitUntil(Window window, Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            Settle(window);
        }
    }

    private static void Settle(Window window)
    {
        for (var round = 0; round < 8; round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(15);
        }

        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }
}
