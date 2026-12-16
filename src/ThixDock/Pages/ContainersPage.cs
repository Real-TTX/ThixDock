using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>
/// "Container": the containers of the engine shown – the toolbar above the table (search, state, sort, grouped by stack), the actions below
/// (Container ausführen, Öffnen, Starten, Stoppen, Beenden erzwingen, Neu starten, Pausieren, Terminal … Löschen – with the anonymous volumes when
/// asked –, Aufräumen), the details of one container
/// (<see cref="ContainerDetailView"/>) and the form "Container ausführen" (<see cref="RunForm"/>). A selected stack row acts on all its
/// containers. The list follows the events of the engine. While it is shown in a visible window, the running containers are measured in the
/// background (CPU, Speicher; one round at a time, at most four measurements at once) and the totals stand next to the count.
/// </summary>
public sealed class ContainersPage : UserControl, IEnginePage
{
    private static string[] Filters => [T("Alle Container", "All containers"), T("Laufend", "Running"), T("Gestoppt", "Stopped"), T("Mit Fehler", "With errors")];
    private static string[] Sorts => [T("Nach Name", "By name"), T("Nach Status", "By status"), T("Nach Image", "By image"), T("Zuletzt erstellt", "Newest first"), T("Nach CPU", "By CPU"), T("Nach Speicher", "By memory")];

    private readonly ListToolbar _toolbar = new(T("Container suchen", "Search containers"), Filters, Sorts);
    private readonly CheckBox _grouped = new() { Content = T("Nach Stack gruppieren", "Group by stack"), IsChecked = true };
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _openButton = PageLayout.Button("eye", T("Öffnen", "Open"));
    private readonly Button _startButton = PageLayout.Button("play", T("Starten", "Start"));
    private readonly Button _stopButton = PageLayout.Button("stop", T("Stoppen", "Stop"));
    private readonly Button _killButton = PageLayout.Button("power", T("Beenden erzwingen", "Kill"));
    private readonly Button _restartButton = PageLayout.Button("refresh", T("Neu starten", "Restart"));
    private readonly Button _pauseButton = PageLayout.Button("pause", T("Pausieren", "Pause"));
    private readonly Button _terminalButton = PageLayout.Button("terminal", "Terminal");
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly Button _pruneButton = PageLayout.Button("broom", T("Aufräumen …", "Clean up …"));
    private readonly Control _listView;
    private readonly ContainerDetailView _details;
    private readonly RunForm _runForm;
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly Dictionary<string, ContainerStats> _stats = [];
    private readonly Dictionary<string, TextBlock> _cpuCells = [];
    private readonly Dictionary<string, TextBlock> _memoryCells = [];
    private List<ContainerInfo> _containers = [];
    private CancellationTokenSource? _loading;
    private CancellationTokenSource? _measuring;
    private string? _detailsEngine;
    private bool _shown;
    private int _shownCount;

    public ContainersPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn("Name", new GridLength(3, GridUnitType.Star), row => NameCell(row)),
            new TableColumn("Image", new GridLength(3, GridUnitType.Star), row => row is ContainerRow container ? DataTable.Text(container.Info.ImageName, muted: true) : new Panel()),
            new TableColumn("Status", new GridLength(2, GridUnitType.Star), row => row is ContainerRow container ? StatePill.Of(container.Info) : new Panel()),
            new TableColumn("Ports", new GridLength(2, GridUnitType.Star), row => row is ContainerRow container ? PortLinks(container.Info) : new Panel()),
            new TableColumn("CPU", new GridLength(72), row => row is ContainerRow container ? StatCell(container.Info, _cpuCells) : new Panel(), HorizontalAlignment.Right),
            new TableColumn(T("Speicher", "Memory"), new GridLength(88), row => row is ContainerRow container ? StatCell(container.Info, _memoryCells) : new Panel(), HorizontalAlignment.Right),
            new TableColumn(T("Erstellt", "Created"), new GridLength(120), row => row is ContainerRow container ? DataTable.Text(Texts.Ago(container.Info.Created), muted: true) : new Panel()),
        ], T("Container", "Containers"))
        {
            KeyOf = row => row switch
            {
                ContainerRow container => container.Info.Id,
                TableGroup group => "stack:" + group.Key,
                _ => row,
            },
            EmptyText = T("Keine Container. Starte einen mit „Container ausführen“ – aus einem Image, einer Vorlage oder einem Stack.",
                "No containers. Start one with “Run a container” – from an image, a template or a stack."),
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, row) =>
        {
            if (row is ContainerRow container)
            {
                ShowDetails(container.Info.Id);
            }
        };

        _details = new ContainerDetailView();
        _details.Closed += (_, _) => ShowList();
        _details.RunRequested += (_, spec) => ShowRun(spec);
        _runForm = new RunForm();
        _runForm.Closed += (_, id) =>
        {
            ShowList();
            if (id is not null)
            {
                ShowDetails(id);
            }
        };

        _toolbar.AddExtra(_grouped);
        _grouped.IsCheckedChanged += (_, _) => Show();
        _toolbar.Changed += (_, _) => Show();
        _listView = BuildList();
        Content = _listView;

        _refreshTimer.Tick += async (_, _) =>
        {
            _refreshTimer.Stop();
            await LoadAsync();
        };
        _statsTimer.Tick += async (_, _) =>
        {
            _statsTimer.Stop();
            if (ShouldMeasure())
            {
                await MeasureAsync();
            }
            else if (IsListShown)
            {
                // minimized: no round, but look again later
                _statsTimer.Start();
            }
        };
        EngineEvents.Happened += (_, engineEvent) =>
        {
            if (engineEvent.Type == "container")
            {
                Ui.Post(ScheduleRefresh);
            }
        };
        EngineService.StatusChanged += (_, _) => Ui.Post(ScheduleRefresh);
    }

    public DataTable Table => _table;

    public ListToolbar Toolbar => _toolbar;

    public CheckBox Grouped => _grouped;

    public InfoBar Message => _message;

    public ContainerDetailView Details => _details;

    public RunForm RunForm => _runForm;

    public Button StartButton => _startButton;

    public Button StopButton => _stopButton;

    public Button KillButton => _killButton;

    public Button DeleteButton => _deleteButton;

    /// <summary>The check box of the question "Container löschen?" (docker rm -v).</summary>
    internal static string AnonymousVolumesOption => T("Anonyme Volumes mitlöschen (Volumes ohne Namen, die Docker für diesen Container angelegt hat)",
        "Also delete anonymous volumes (volumes without a name that Docker created for this container)");

    /// <summary>The question of "Beenden erzwingen".</summary>
    internal static string KillQuestion(string what, int count) => count == 1
        ? F("{0} wird sofort beendet (SIGKILL), ohne aufzuräumen – für einen Container, der auf „Stoppen“ nicht reagiert. Ungespeicherte Daten darin gehen verloren.",
            "{0} will be killed right away (SIGKILL), without cleaning up – for a container that does not respond to “Stop”. Unsaved data in it is lost.", what)
        : F("{0} werden sofort beendet (SIGKILL), ohne aufzuräumen – für einen Container, der auf „Stoppen“ nicht reagiert. Ungespeicherte Daten darin gehen verloren.",
            "{0} will be killed right away (SIGKILL), without cleaning up – for a container that does not respond to “Stop”. Unsaved data in them is lost.", what);

    /// <summary>A name in quotation marks of the language in force: „web“ / “web”.</summary>
    internal static string Quoted(string name) => F("„{0}“", "“{0}”", name);

    /// <summary>The containers loaded last (tests).</summary>
    public IReadOnlyList<ContainerInfo> Containers => _containers;

    /// <summary>The CPU and memory of the running containers (the last measurement of each; tests).</summary>
    public IReadOnlyDictionary<string, ContainerStats> Stats => _stats;

    /// <summary>The line under the table: how many containers, how many run, their CPU and memory together.</summary>
    public string CountText => _count.Text ?? "";

    /// <summary>How long after one round of measurements the next begins.</summary>
    public TimeSpan StatsInterval
    {
        get => _statsTimer.Interval;
        set => _statsTimer.Interval = value;
    }

    /// <summary>Whether a round of measurements runs right now (tests).</summary>
    internal bool IsMeasuring => _measuring is not null;

    public void Refresh()
    {
        _shown = true;
        if (Content == _listView)
        {
            _ = LoadAsync();
        }
        else if (Content == _details && EngineService.Current?.Key != _detailsEngine)
        {
            // another engine was chosen: the container shown belongs to the old one
            ShowList();
        }
        else if (Content == _details)
        {
            _details.Refresh();
        }
    }

    /// <summary>The window shows another page or went to the tray: the details stop streaming and the list measuring until the page is shown again.</summary>
    public void Leave()
    {
        _shown = false;
        StopMeasuring();
        _details.Suspend();
    }

    public void ShowList()
    {
        _details.Leave();
        Content = _listView;
        _ = LoadAsync();
    }

    public void ShowDetails(string id)
    {
        StopMeasuring();
        Content = _details;
        _detailsEngine = EngineService.Current?.Key;
        _details.Load(id);
    }

    /// <summary>The form "Container ausführen" (filled from <paramref name="spec"/> when given).</summary>
    public void ShowRun(RunSpec? spec = null)
    {
        StopMeasuring();
        _details.Leave();
        Content = _runForm;
        _runForm.Load(spec);
    }

    /// <summary>Loads the containers of the engine (an older load still running is dropped).</summary>
    public async Task LoadAsync()
    {
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        try
        {
            var containers = await ContainerService.ListAsync(loading.Token);
            if (loading.IsCancellationRequested)
            {
                return;
            }

            _containers = containers;
            _message.Hide();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (BusinessException exception)
        {
            _containers = [];
            _message.Show(exception.Message, InfoSeverity.Warning);
        }

        // a container that stopped (or one of another engine) has no numbers any more
        var running = _containers.Where(container => container.IsRunning).Select(container => container.Id).ToHashSet();
        foreach (var id in _stats.Keys.Where(id => !running.Contains(id)).ToList())
        {
            _stats.Remove(id);
        }

        Show();
        StartMeasuring();
    }

    private void ScheduleRefresh()
    {
        if (Content != _listView || !IsVisible)
        {
            return;
        }

        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    /// <summary>The containers after search, filter and sort; grouped by stack when wanted.</summary>
    private void Show()
    {
        IEnumerable<ContainerInfo> shown = _containers.Where(container => _toolbar.Matches(container.Name, container.ImageName, container.Stack, container.ShortId, container.Status));
        shown = _toolbar.FilterIndex switch
        {
            1 => shown.Where(container => container.IsRunning || container.State == ContainerState.Paused),
            2 => shown.Where(container => !container.IsRunning && container.State != ContainerState.Paused),
            3 => shown.Where(container => StatePill.Words(container).Token == "Mat.Danger"),
            _ => shown,
        };
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderBy(container => container.State).ThenBy(container => container.Name, StringComparer.OrdinalIgnoreCase),
            2 => shown.OrderBy(container => container.ImageName, StringComparer.OrdinalIgnoreCase).ThenBy(container => container.Name, StringComparer.OrdinalIgnoreCase),
            3 => shown.OrderByDescending(container => container.Created),
            4 => shown.OrderByDescending(container => _stats.GetValueOrDefault(container.Id)?.CpuPercent ?? -1).ThenBy(container => container.Name, StringComparer.OrdinalIgnoreCase),
            5 => shown.OrderByDescending(container => _stats.GetValueOrDefault(container.Id)?.MemoryUsage ?? -1).ThenBy(container => container.Name, StringComparer.OrdinalIgnoreCase),
            _ => shown.OrderBy(container => container.Name, StringComparer.OrdinalIgnoreCase),
        };

        var list = shown.ToList();
        var rows = new List<object>();
        if (_grouped.IsChecked == true)
        {
            foreach (var stack in list.Where(container => container.Stack.Length > 0).GroupBy(container => container.Stack).OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
            {
                var running = stack.Count(container => container.IsRunning);
                rows.Add(new TableGroup(stack.Key, stack.Key, F("Stack · {0} von {1} laufen", "Stack · {0} of {1} running", running, stack.Count())));
                rows.AddRange(stack.Select(container => new ContainerRow(container, InStack: true)));
            }

            // the containers of no stack under a heading of their own: on a later page they never stand under the last stack's heading;
            // chosen, it stands for all of them like a stack
            var single = list.Where(container => container.Stack.Length == 0).ToList();
            if (single.Count > 0 && rows.Count > 0)
            {
                rows.Add(new TableGroup("", T("Einzelne Container", "Standalone containers"), F("{0} von {1} laufen", "{0} of {1} running", single.Count(container => container.IsRunning), single.Count), "box"));
            }

            rows.AddRange(single.Select(container => new ContainerRow(container, InStack: false)));
        }
        else
        {
            rows.AddRange(list.Select(container => new ContainerRow(container, InStack: false)));
        }

        // the rows are built anew: their cells for CPU and memory register again
        _cpuCells.Clear();
        _memoryCells.Clear();
        _table.Items = rows;
        _shownCount = list.Count;
        UpdateCount();
        UpdateActions();
    }

    /// <summary>"62 Container · 62 laufen · 12,5 % CPU · 3,4 GB" (the numbers of the running containers measured so far).</summary>
    private void UpdateCount()
    {
        var runningCount = _containers.Count(container => container.IsRunning);
        var text = _shownCount == _containers.Count
            ? F("{0} · {1} laufen", "{0} · {1} running", Texts.Count(_containers.Count, T("Container", "container"), T("Container", "containers")), runningCount)
            : F("{0} von {1} Containern", "{0} of {1} containers", _shownCount, _containers.Count);
        if (_stats.Count > 0)
        {
            var cpu = _stats.Values.Sum(stats => stats.CpuPercent);
            var memory = _stats.Values.Sum(stats => stats.MemoryUsage);
            text += $" · {cpu.ToString("0.#", MatLanguage.Culture)} % CPU · {Ui.FormatSize(memory)}";
        }

        _count.Text = text;
    }

    // ---- CPU and memory ----------------------------------------------------------------------------------------------

    /// <summary>
    /// The cell of CPU or memory: a dash for a container that does not run (it is never measured), the last measurement for a running one –
    /// empty until the first arrives; the cell registers itself so a measurement fills it without building the rows again.
    /// </summary>
    private TextBlock StatCell(ContainerInfo container, Dictionary<string, TextBlock> cells)
    {
        if (!container.IsRunning)
        {
            return DataTable.Text("–", muted: true);
        }

        var cell = DataTable.Text("", muted: true);
        cells[container.Id] = cell;
        if (_stats.TryGetValue(container.Id, out var stats))
        {
            cell.Text = cells == _cpuCells ? CpuText(stats) : MemoryText(stats);
        }

        return cell;
    }

    private static string CpuText(ContainerStats stats) => $"{stats.CpuPercent.ToString("0.0", MatLanguage.Culture)} %";

    private static string MemoryText(ContainerStats stats) => Ui.FormatSize(stats.MemoryUsage);

    /// <summary>
    /// Measures in the background while the list shows in a visible window: one round at a time (a round of 60 containers takes a real engine
    /// half a minute), the next <see cref="StatsInterval"/> after it ends.
    /// </summary>
    private void StartMeasuring()
    {
        if (_measuring is not null || _statsTimer.IsEnabled)
        {
            return;
        }

        if (ShouldMeasure())
        {
            _ = MeasureAsync();
        }
        else if (IsListShown)
        {
            _statsTimer.Start();
        }
    }

    private void StopMeasuring()
    {
        _statsTimer.Stop();
        _measuring?.Cancel();
        _measuring = null;
    }

    /// <summary>The list is what the window shows, and the window is on the screen.</summary>
    private bool ShouldMeasure() =>
        IsListShown && IsEffectivelyVisible && Ui.WindowOf(this) is { IsVisible: true, WindowState: not WindowState.Minimized };

    /// <summary>The page is the one shown and shows its list (not the details or the run form).</summary>
    private bool IsListShown => _shown && Content == _listView;

    /// <summary>One round: every running container once – the rows of the page shown first –, each cell filled when its measurement is there.</summary>
    private async Task MeasureAsync()
    {
        if (_measuring is not null || !ShouldMeasure())
        {
            return;
        }

        var shown = _table.PageItems.OfType<ContainerRow>().Select(row => row.Info);
        var ids = shown.Concat(_containers).Where(container => container.IsRunning).Select(container => container.Id).Distinct().ToList();
        var measuring = _measuring = new CancellationTokenSource();
        try
        {
            await ContainerService.MeasureAsync(ids, (id, stats) => Ui.Post(() =>
            {
                if (!measuring.IsCancellationRequested)
                {
                    ShowStats(id, stats);
                }
            }), measuring.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (BusinessException)
        {
            // the engine does not answer: the list shows that when it loads; the next round tries again
        }
        finally
        {
            if (_measuring == measuring)
            {
                _measuring = null;
            }

            measuring.Dispose();
        }

        if (!measuring.IsCancellationRequested && IsListShown)
        {
            _statsTimer.Start();
        }
    }

    private void ShowStats(string id, ContainerStats stats)
    {
        if (!_containers.Any(container => container.Id == id && container.IsRunning))
        {
            return;
        }

        _stats[id] = stats;
        if (_cpuCells.TryGetValue(id, out var cpu))
        {
            cpu.Text = CpuText(stats);
        }

        if (_memoryCells.TryGetValue(id, out var memory))
        {
            memory.Text = MemoryText(stats);
        }

        UpdateCount();
    }

    private Control BuildList()
    {
        var runButton = PageLayout.Primary("plus", T("Container ausführen", "Run a container"));
        runButton.Click += (_, _) => ShowRun();
        _openButton.Click += (_, _) =>
        {
            if (Selected().FirstOrDefault() is { } container)
            {
                ShowDetails(container.Id);
            }
        };
        _startButton.Click += async (_, _) => await ActAsync(ids => ContainerService.StartAsync(ids), T("gestartet", "started"));
        _stopButton.Click += async (_, _) => await ActAsync(ids => ContainerService.StopAsync(ids), T("gestoppt", "stopped"));
        _killButton.Click += async (_, _) => await KillAsync();
        _restartButton.Click += async (_, _) => await ActAsync(ids => ContainerService.RestartAsync(ids), T("neu gestartet", "restarted"));
        _pauseButton.Click += async (_, _) =>
        {
            var selected = Selected();
            if (selected.Count > 0 && selected.All(container => container.State == ContainerState.Paused))
            {
                await ActAsync(ids => ContainerService.UnpauseAsync(ids), T("fortgesetzt", "resumed"));
            }
            else
            {
                await ActAsync(ids => ContainerService.PauseAsync(ids), T("pausiert", "paused"));
            }
        };
        _terminalButton.Click += (_, _) =>
        {
            if (Selected().FirstOrDefault() is { } container)
            {
                ShowDetails(container.Id);
                _details.ShowTab(ContainerDetailView.TerminalTab);
            }
        };
        _deleteButton.Click += async (_, _) => await DeleteAsync();
        _pruneButton.Click += async (_, _) => await PruneAsync();

        var actions = new ActionBar { Children = { runButton, _openButton, _startButton, _stopButton, _killButton, _restartButton, _pauseButton, _terminalButton, _deleteButton, _pruneButton } };
        return PageLayout.List(T("Container", "Containers"),
            T("Alle Container der gewählten Engine. Container eines Compose-Stacks stehen unter ihrem Stack – wählst du den Stack, gilt eine Aktion für alle seine Container, die die Liste zeigt.",
                "All containers of the chosen engine. Containers of a compose stack stand under their stack – choose the stack and an action applies to all of its containers the list shows."),
            _toolbar, _message, _table, actions, _count);
    }

    /// <summary>
    /// The containers of the selection: a heading stands for the containers shown under it (on every page) – never for ones the search or the
    /// filter hides, whatever else the stack has.
    /// </summary>
    private List<ContainerInfo> Selected()
    {
        var selected = new List<ContainerInfo>();
        foreach (var row in _table.SelectedItems)
        {
            switch (row)
            {
                case ContainerRow container:
                    selected.Add(container.Info);
                    break;
                case TableGroup group:
                    selected.AddRange(_table.Items.OfType<ContainerRow>().Select(shown => shown.Info).Where(container => container.Stack == group.Key));
                    break;
            }
        }

        return selected.DistinctBy(container => container.Id).ToList();
    }

    private void UpdateActions()
    {
        var selected = Selected();
        var canChange = AccessGuard.CanChange;
        var one = selected.Count == 1 && _table.SelectedItems.Count == 1 && _table.SelectedItem is ContainerRow;
        _openButton.IsEnabled = one;
        _terminalButton.IsEnabled = one && selected[0].IsRunning && canChange;
        _startButton.IsEnabled = canChange && selected.Any(container => !container.IsRunning && container.State != ContainerState.Paused);
        _stopButton.IsEnabled = canChange && selected.Any(container => container.IsRunning || container.State == ContainerState.Paused);
        _killButton.IsEnabled = canChange && selected.Any(container => container.IsRunning);
        _restartButton.IsEnabled = canChange && selected.Count > 0;
        _pauseButton.IsEnabled = canChange && selected.Count > 0 && (selected.All(container => container.State == ContainerState.Paused) || selected.Any(container => container.State == ContainerState.Running));
        _pauseButton.Content = new IconLabel
        {
            Icon = selected.Count > 0 && selected.All(container => container.State == ContainerState.Paused) ? "play" : "pause",
            Text = selected.Count > 0 && selected.All(container => container.State == ContainerState.Paused) ? T("Fortsetzen", "Resume") : T("Pausieren", "Pause"),
        };
        _deleteButton.IsEnabled = canChange && selected.Count > 0;
        _pruneButton.IsEnabled = canChange && _containers.Any(container => !container.IsRunning && container.State != ContainerState.Paused);
    }

    private async Task ActAsync(Func<IReadOnlyList<string>, Task> action, string done, List<ContainerInfo>? only = null)
    {
        var selected = only ?? Selected();
        if (selected.Count == 0)
        {
            return;
        }

        _message.Show($"{(selected.Count == 1 ? Quoted(selected[0].Name) : F("{0} Container", "{0} containers", selected.Count))} …", InfoSeverity.Info);
        try
        {
            await action(selected.Select(container => container.Id).ToList());
            _message.Show(selected.Count == 1 ? F("„{0}“ wurde {1}.", "“{0}” was {1}.", selected[0].Name, done) : F("{0} Container wurden {1}.", "{0} containers were {1}.", selected.Count, done), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync();
    }

    private async Task DeleteAsync()
    {
        var selected = Selected();
        if (selected.Count == 0)
        {
            return;
        }

        var running = selected.Count(container => container.IsRunning);
        var what = selected.Count == 1 ? Quoted(selected[0].Name) : F("{0} Container", "{0} containers", selected.Count);
        var (confirmed, withVolumes) = await ConfirmDialog.AskWithOptionAsync(Ui.WindowOf(this), T("Container löschen?", "Delete containers?"),
            selected.Count == 1
                ? F("{0} wird gelöscht{1}. Volumes mit Namen bleiben erhalten, ebenso das Image.", "{0} will be deleted{1}. Volumes with a name are kept, and so is the image.", what,
                    running > 0 ? T(" – laufende werden vorher gestoppt", " – a running one is stopped first") : "")
                : F("{0} werden gelöscht{1}. Volumes mit Namen bleiben erhalten, ebenso das Image.", "{0} will be deleted{1}. Volumes with a name are kept, and so is the image.", what,
                    running > 0 ? T(" – laufende werden vorher gestoppt", " – running ones are stopped first") : ""),
            T("Löschen", "Delete"), AnonymousVolumesOption, isDestructive: true);
        if (!confirmed)
        {
            return;
        }

        await ActAsync(ids => ContainerService.RemoveAsync(ids, removeVolumes: withVolumes), T("gelöscht", "deleted"));
    }

    /// <summary>"Beenden erzwingen": docker kill of the running containers of the selection.</summary>
    private async Task KillAsync()
    {
        var running = Selected().Where(container => container.IsRunning).ToList();
        if (running.Count == 0)
        {
            return;
        }

        var what = running.Count == 1 ? Quoted(running[0].Name) : F("{0} laufende Container", "{0} running containers", running.Count);
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Beenden erzwingen?", "Kill?"), KillQuestion(what, running.Count), T("Beenden erzwingen", "Kill"), isDestructive: true, icon: "power"))
        {
            return;
        }

        await ActAsync(ids => ContainerService.KillAsync(ids), T("beendet", "killed"), running);
    }

    private async Task PruneAsync()
    {
        var stopped = _containers.Count(container => !container.IsRunning && container.State != ContainerState.Paused);
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Gestoppte Container entfernen?", "Remove stopped containers?"),
                F("{0} gelöscht. Laufende und pausierte bleiben.", "{0} deleted. Running and paused ones stay.",
                    Texts.Count(stopped, T("gestoppter Container wird", "stopped container will be"), T("gestoppte Container werden", "stopped containers will be"))),
                T("Entfernen", "Remove"), isDestructive: true))
        {
            return;
        }

        try
        {
            var result = await ContainerService.PruneAsync();
            _message.Show(F("{0} entfernt, {1} frei.", "{0} removed, {1} freed.", Texts.Count(result.Count, T("Container", "container"), T("Container", "containers")), Ui.FormatSize(result.SpaceReclaimed)), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync();
    }

    private static Control NameCell(object row) => row switch
    {
        ContainerRow { InStack: true } container => DataTable.TwoLines(container.Info.Name, container.Info.Service.Length > 0 ? F("Dienst {0}", "Service {0}", container.Info.Service) : container.Info.ShortId),
        ContainerRow container => DataTable.TwoLines(container.Info.Name, container.Info.ShortId, "box"),
        _ => new Panel(),
    };

    /// <summary>The published ports as links ("8080:80" opens http://localhost:8080).</summary>
    internal static Control PortLinks(ContainerInfo container)
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        var host = SettingsService.Get().BrowserHost;
        foreach (var port in container.Ports.Where(port => port.HostPort > 0).Take(3))
        {
            if (port.Address(host) is { } address && container.IsRunning)
            {
                var link = new Button { Content = port.Text, Padding = new Thickness(0), Margin = new Thickness(0, 0, 10, 0) }.Themed("MatButton.Link");
                ToolTip.SetTip(link, F("{0} öffnen", "Open {0}", address));
                AutomationProperties.SetName(link, F("Port {0} im Browser öffnen", "Open port {0} in the browser", port.Text));
                link.Click += (_, _) => Ui.OpenExternal(address);
                panel.Children.Add(link);
            }
            else
            {
                panel.Children.Add(DataTable.Text(port.Text, muted: true).With(text => text.Margin = new Thickness(0, 0, 10, 0)));
            }
        }

        if (container.Ports.Count(port => port.HostPort > 0) > 3)
        {
            panel.Children.Add(DataTable.Text($"+{container.Ports.Count(port => port.HostPort > 0) - 3}", muted: true));
        }

        return panel;
    }

    /// <summary>A container in the table (in a stack: indented under its stack row).</summary>
    public sealed record ContainerRow(ContainerInfo Info, bool InStack);
}

internal static class ControlExtensions
{
    /// <summary>Sets something on a control in an expression.</summary>
    public static T With<T>(this T control, Action<T> change)
    {
        change(control);
        return control;
    }
}
