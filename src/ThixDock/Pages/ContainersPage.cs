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
/// containers. The list follows the events of the engine.
/// </summary>
public sealed class ContainersPage : UserControl, IEnginePage
{
    private static readonly string[] Filters = ["Alle Container", "Laufend", "Gestoppt", "Mit Fehler"];
    private static readonly string[] Sorts = ["Nach Name", "Nach Status", "Nach Image", "Zuletzt erstellt"];

    private readonly ListToolbar _toolbar = new("Container suchen", Filters, Sorts);
    private readonly CheckBox _grouped = new() { Content = "Nach Stack gruppieren", IsChecked = true };
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _openButton = PageLayout.Button("eye", "Öffnen");
    private readonly Button _startButton = PageLayout.Button("play", "Starten");
    private readonly Button _stopButton = PageLayout.Button("stop", "Stoppen");
    private readonly Button _killButton = PageLayout.Button("power", "Beenden erzwingen");
    private readonly Button _restartButton = PageLayout.Button("refresh", "Neu starten");
    private readonly Button _pauseButton = PageLayout.Button("pause", "Pausieren");
    private readonly Button _terminalButton = PageLayout.Button("terminal", "Terminal");
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly Button _pruneButton = PageLayout.Button("broom", "Aufräumen …");
    private readonly Control _listView;
    private readonly ContainerDetailView _details;
    private readonly RunForm _runForm;
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private List<ContainerInfo> _containers = [];
    private CancellationTokenSource? _loading;
    private string? _detailsEngine;

    public ContainersPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn("Name", new GridLength(3, GridUnitType.Star), row => NameCell(row)),
            new TableColumn("Image", new GridLength(3, GridUnitType.Star), row => row is ContainerRow container ? DataTable.Text(container.Info.ImageName, muted: true) : new Panel()),
            new TableColumn("Status", new GridLength(2, GridUnitType.Star), row => row is ContainerRow container ? StatePill.Of(container.Info) : new Panel()),
            new TableColumn("Ports", new GridLength(2, GridUnitType.Star), row => row is ContainerRow container ? PortLinks(container.Info) : new Panel()),
            new TableColumn("Erstellt", new GridLength(120), row => row is ContainerRow container ? DataTable.Text(Texts.Ago(container.Info.Created), muted: true) : new Panel()),
        ], "Container")
        {
            KeyOf = row => row switch
            {
                ContainerRow container => container.Info.Id,
                TableGroup group => "stack:" + group.Key,
                _ => row,
            },
            EmptyText = "Keine Container. Starte einen mit „Container ausführen“ – aus einem Image, einer Vorlage oder einem Stack.",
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
    internal const string AnonymousVolumesOption = "Anonyme Volumes mitlöschen (Volumes ohne Namen, die Docker für diesen Container angelegt hat)";

    /// <summary>The question of "Beenden erzwingen".</summary>
    internal static string KillQuestion(string what, int count) =>
        $"{what} {(count == 1 ? "wird" : "werden")} sofort beendet (SIGKILL), ohne aufzuräumen – für einen Container, der auf „Stoppen“ nicht reagiert. Ungespeicherte Daten darin gehen verloren.";

    /// <summary>The containers loaded last (tests).</summary>
    public IReadOnlyList<ContainerInfo> Containers => _containers;

    public void Refresh()
    {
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

    /// <summary>The window shows another page or went to the tray: the details stop streaming until the page is shown again.</summary>
    public void Leave() => _details.Suspend();

    public void ShowList()
    {
        _details.Leave();
        Content = _listView;
        _ = LoadAsync();
    }

    public void ShowDetails(string id)
    {
        Content = _details;
        _detailsEngine = EngineService.Current?.Key;
        _details.Load(id);
    }

    /// <summary>The form "Container ausführen" (filled from <paramref name="spec"/> when given).</summary>
    public void ShowRun(RunSpec? spec = null)
    {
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

        Show();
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
            _ => shown.OrderBy(container => container.Name, StringComparer.OrdinalIgnoreCase),
        };

        var list = shown.ToList();
        var rows = new List<object>();
        if (_grouped.IsChecked == true)
        {
            foreach (var stack in list.Where(container => container.Stack.Length > 0).GroupBy(container => container.Stack).OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
            {
                var running = stack.Count(container => container.IsRunning);
                rows.Add(new TableGroup(stack.Key, stack.Key, $"Stack · {running} von {stack.Count()} laufen"));
                rows.AddRange(stack.Select(container => new ContainerRow(container, InStack: true)));
            }

            // the containers of no stack under a heading of their own: on a later page they never stand under the last stack's heading;
            // chosen, it stands for all of them like a stack
            var single = list.Where(container => container.Stack.Length == 0).ToList();
            if (single.Count > 0 && rows.Count > 0)
            {
                rows.Add(new TableGroup("", "Einzelne Container", $"{single.Count(container => container.IsRunning)} von {single.Count} laufen", "box"));
            }

            rows.AddRange(single.Select(container => new ContainerRow(container, InStack: false)));
        }
        else
        {
            rows.AddRange(list.Select(container => new ContainerRow(container, InStack: false)));
        }

        _table.Items = rows;
        var runningCount = _containers.Count(container => container.IsRunning);
        _count.Text = list.Count == _containers.Count
            ? $"{Texts.Count(_containers.Count, "Container", "Container")} · {runningCount} laufen"
            : $"{list.Count} von {_containers.Count} Containern";
        UpdateActions();
    }

    private Control BuildList()
    {
        var runButton = PageLayout.Primary("plus", "Container ausführen");
        runButton.Click += (_, _) => ShowRun();
        _openButton.Click += (_, _) =>
        {
            if (Selected().FirstOrDefault() is { } container)
            {
                ShowDetails(container.Id);
            }
        };
        _startButton.Click += async (_, _) => await ActAsync(ids => ContainerService.StartAsync(ids), "gestartet");
        _stopButton.Click += async (_, _) => await ActAsync(ids => ContainerService.StopAsync(ids), "gestoppt");
        _killButton.Click += async (_, _) => await KillAsync();
        _restartButton.Click += async (_, _) => await ActAsync(ids => ContainerService.RestartAsync(ids), "neu gestartet");
        _pauseButton.Click += async (_, _) =>
        {
            var selected = Selected();
            if (selected.Count > 0 && selected.All(container => container.State == ContainerState.Paused))
            {
                await ActAsync(ids => ContainerService.UnpauseAsync(ids), "fortgesetzt");
            }
            else
            {
                await ActAsync(ids => ContainerService.PauseAsync(ids), "pausiert");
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
        return PageLayout.List("Container",
            "Alle Container der gewählten Engine. Container eines Compose-Stacks stehen unter ihrem Stack – wählst du den Stack, gilt eine Aktion für alle seine Container.",
            _toolbar, _message, _table, actions, _count);
    }

    /// <summary>The containers of the selection (a stack row stands for its containers).</summary>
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
                    selected.AddRange(_containers.Where(container => container.Stack == group.Key));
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
            Text = selected.Count > 0 && selected.All(container => container.State == ContainerState.Paused) ? "Fortsetzen" : "Pausieren",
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

        _message.Show($"{(selected.Count == 1 ? $"„{selected[0].Name}“" : $"{selected.Count} Container")} …", InfoSeverity.Info);
        try
        {
            await action(selected.Select(container => container.Id).ToList());
            _message.Show(selected.Count == 1 ? $"„{selected[0].Name}“ wurde {done}." : $"{selected.Count} Container wurden {done}.", InfoSeverity.Success);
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
        var what = selected.Count == 1 ? $"„{selected[0].Name}“" : $"{selected.Count} Container";
        var (confirmed, withVolumes) = await ConfirmDialog.AskWithOptionAsync(Ui.WindowOf(this), "Container löschen?",
            $"{what} {(selected.Count == 1 ? "wird" : "werden")} gelöscht{(running > 0 ? " – laufende werden vorher gestoppt" : "")}. Volumes mit Namen bleiben erhalten, ebenso das Image.",
            "Löschen", AnonymousVolumesOption, isDestructive: true);
        if (!confirmed)
        {
            return;
        }

        await ActAsync(ids => ContainerService.RemoveAsync(ids, removeVolumes: withVolumes), "gelöscht");
    }

    /// <summary>"Beenden erzwingen": docker kill of the running containers of the selection.</summary>
    private async Task KillAsync()
    {
        var running = Selected().Where(container => container.IsRunning).ToList();
        if (running.Count == 0)
        {
            return;
        }

        var what = running.Count == 1 ? $"„{running[0].Name}“" : $"{running.Count} laufende Container";
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Beenden erzwingen?", KillQuestion(what, running.Count), "Beenden erzwingen", isDestructive: true, icon: "power"))
        {
            return;
        }

        await ActAsync(ids => ContainerService.KillAsync(ids), "beendet", running);
    }

    private async Task PruneAsync()
    {
        var stopped = _containers.Count(container => !container.IsRunning && container.State != ContainerState.Paused);
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Gestoppte Container entfernen?",
                $"{Texts.Count(stopped, "gestoppter Container wird", "gestoppte Container werden")} gelöscht. Laufende und pausierte bleiben.", "Entfernen", isDestructive: true))
        {
            return;
        }

        try
        {
            var result = await ContainerService.PruneAsync();
            _message.Show($"{Texts.Count(result.Count, "Container", "Container")} entfernt, {Ui.FormatSize(result.SpaceReclaimed)} frei.", InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync();
    }

    private static Control NameCell(object row) => row switch
    {
        ContainerRow { InStack: true } container => DataTable.TwoLines(container.Info.Name, container.Info.Service.Length > 0 ? $"Dienst {container.Info.Service}" : container.Info.ShortId),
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
                ToolTip.SetTip(link, $"{address} öffnen");
                AutomationProperties.SetName(link, $"Port {port.Text} im Browser öffnen");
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
