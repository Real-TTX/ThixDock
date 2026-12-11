using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>
/// "Stacks": the compose projects – the ones ThixDock keeps (synced through the cloud) and the ones the engine runs, by name. The toolbar above
/// the table (search, state and source, sort), the actions below (Neuer Stack, Bearbeiten, Bereitstellen, Starten, Stoppen, Neu starten …
/// Herunterfahren, Löschen) and the create/update page of one stack (<see cref="StackForm"/>, where a deploy shows its output). The list follows
/// the events of the engine and the changes of the kept stacks (also from the cloud).
/// </summary>
public sealed class StacksPage : UserControl, IEnginePage
{
    private static readonly string[] Filters = ["Alle", "Laufend", "Gestoppt", "Nur gespeichert", "Nur in der Engine"];
    private static readonly string[] Sorts = ["Nach Name", "Nach Containern"];

    private readonly ListToolbar _toolbar = new("Stacks suchen", Filters, Sorts);
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _newButton = PageLayout.Primary("plus", "Neuer Stack");
    private readonly Button _editButton = PageLayout.Button("edit", "Bearbeiten");
    private readonly Button _deployButton = PageLayout.Button("rocket", "Bereitstellen");
    private readonly Button _startButton = PageLayout.Button("play", "Starten");
    private readonly Button _stopButton = PageLayout.Button("stop", "Stoppen");
    private readonly Button _restartButton = PageLayout.Button("refresh", "Neu starten");
    private readonly Button _downButton = PageLayout.Button("power", "Herunterfahren …");
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly Control _listView;
    private readonly StackForm _form = new();
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private List<StackOverview> _stacks = [];
    private CancellationTokenSource? _loading;
    private string? _pendingSelection;
    private bool _showsEngineProblem;

    public StacksPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn("Name", new GridLength(3, GridUnitType.Star), row => NameCell((StackOverview)row)),
            new TableColumn("Dienste", new GridLength(3, GridUnitType.Star), row => DataTable.Text(ServicesText((StackOverview)row), muted: true)),
            new TableColumn("Container", new GridLength(2, GridUnitType.Star), row => ContainerCell((StackOverview)row)),
            new TableColumn("Quelle", new GridLength(2, GridUnitType.Star), row => SourceCell((StackOverview)row)),
        ], "Stacks")
        {
            KeyOf = row => ((StackOverview)row).Name,
            EmptyText = "Keine Stacks. Lege mit „Neuer Stack“ eine Compose-Datei an – ThixDock behält sie und startet sie in der gewählten Engine.",
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, row) => ShowForm((StackOverview)row);

        _form.Closed += (_, result) =>
        {
            if (result is not null)
            {
                _message.Show(result.Message, InfoSeverity.Success);
                _pendingSelection = result.Select;
            }
            else if (!_showsEngineProblem)
            {
                _message.Hide();
            }

            ShowList();
        };

        _toolbar.Changed += (_, _) => Show();
        _listView = BuildList();
        Content = _listView;

        _refreshTimer.Tick += async (_, _) =>
        {
            _refreshTimer.Stop();
            if (Content == _form)
            {
                _form.Refresh();
                return;
            }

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
        DataEvents.Changed += (_, change) =>
        {
            if (change.Kind == EntityKind.Stack)
            {
                Ui.Post(ScheduleRefresh);
            }
        };
    }

    public DataTable Table => _table;

    public ListToolbar Toolbar => _toolbar;

    public InfoBar Message => _message;

    public StackForm Form => _form;

    public Button NewButton => _newButton;

    public Button EditButton => _editButton;

    public Button DeployButton => _deployButton;

    public Button StartButton => _startButton;

    public Button StopButton => _stopButton;

    public Button RestartButton => _restartButton;

    public Button DownButton => _downButton;

    public Button DeleteButton => _deleteButton;

    /// <summary>The stacks loaded last (tests).</summary>
    public IReadOnlyList<StackOverview> Stacks => _stacks;

    public void Refresh()
    {
        if (Content == _listView)
        {
            _ = LoadAsync();
        }
        else
        {
            _form.Refresh();
        }
    }

    /// <summary>The window shows another page or went to the tray: the log of the stack shown ends until the page is shown again.</summary>
    public void Leave() => _form.Suspend();

    public void ShowList()
    {
        _form.Leave();
        Content = _listView;
        _ = LoadAsync();
    }

    /// <summary>The page of one stack (a kept one, or one only the engine runs).</summary>
    public void ShowStack(string stackName)
    {
        Content = _form;
        var definition = StackService.Find(stackName);
        _form.Load(definition, stackName);
    }

    /// <summary>The page of a new stack (the compose file starts with an example).</summary>
    public void ShowNew()
    {
        Content = _form;
        _form.Load(null);
    }

    /// <summary>Loads the stacks (an older load still running is dropped).</summary>
    public async Task LoadAsync()
    {
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        try
        {
            var stacks = await StackService.ListAsync(loading.Token);
            if (loading.IsCancellationRequested)
            {
                return;
            }

            _stacks = stacks;
            if (_showsEngineProblem)
            {
                _showsEngineProblem = false;
                _message.Hide();
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (BusinessException exception)
        {
            _stacks = StackService.List().Select(stack => new StackOverview(stack.Name, stack, [])).ToList();
            _message.Show(exception.Message, InfoSeverity.Warning);
            _showsEngineProblem = true;
        }

        Show();
        if (_pendingSelection is { } name && _stacks.FirstOrDefault(stack => stack.Name == name) is { } selected)
        {
            _pendingSelection = null;
            _table.SelectedItem = selected;
        }
    }

    /// <summary>The word and the colour of a stack's containers: "3 von 4 laufen", "Nicht bereitgestellt".</summary>
    public static (string Word, string Token) ContainerWords(StackOverview stack)
    {
        if (!stack.IsDeployed)
        {
            return ("Nicht bereitgestellt", "Mat.TextFaint");
        }

        var word = $"{stack.Running} von {stack.Containers.Count} {(stack.Running == 1 ? "läuft" : "laufen")}";
        return stack.Running == stack.Containers.Count ? (word, "Mat.Success")
            : stack.Running > 0 ? (word, "Mat.Warning")
            : (word, "Mat.TextFaint");
    }

    private void ScheduleRefresh()
    {
        if (!IsVisible)
        {
            return;
        }

        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    /// <summary>The stacks after search, filter and sort.</summary>
    private void Show()
    {
        IEnumerable<StackOverview> shown = _stacks.Where(stack => _toolbar.Matches(stack.Name, stack.Definition?.Description, ServicesText(stack)));
        shown = _toolbar.FilterIndex switch
        {
            1 => shown.Where(stack => stack.Running > 0),
            2 => shown.Where(stack => stack.IsDeployed && stack.Running == 0),
            3 => shown.Where(stack => stack.Definition is not null && !stack.IsDeployed),
            4 => shown.Where(stack => stack.Definition is null),
            _ => shown,
        };
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderByDescending(stack => stack.Containers.Count).ThenBy(stack => stack.Name, StringComparer.OrdinalIgnoreCase),
            _ => shown.OrderBy(stack => stack.Name, StringComparer.OrdinalIgnoreCase),
        };

        var list = shown.ToList();
        _table.Items = list.Cast<object>().ToList();
        var running = _stacks.Count(stack => stack.Running > 0);
        _count.Text = list.Count == _stacks.Count
            ? $"{Texts.Count(_stacks.Count, "Stack", "Stacks")} · {running} {(running == 1 ? "läuft" : "laufen")}"
            : $"{list.Count} von {_stacks.Count} Stacks";
        UpdateActions();
    }

    private Control BuildList()
    {
        _newButton.Click += (_, _) => ShowNew();
        _editButton.Click += (_, _) =>
        {
            if (Selected().FirstOrDefault() is { } stack)
            {
                ShowForm(stack);
            }
        };
        _deployButton.Click += async (_, _) =>
        {
            if (Selected().FirstOrDefault() is { Definition: { } definition })
            {
                Content = _form;
                _form.Load(definition);
                await _form.DeployAsync();
            }
        };
        ToolTip.SetTip(_deployButton, "Startet den gespeicherten Stack mit „docker compose up“ in der gewählten Engine (die Ausgabe zeigt sich dabei).");
        _startButton.Click += async (_, _) => await ActAsync(name => StackService.StartAsync(name), "gestartet");
        _stopButton.Click += async (_, _) => await ActAsync(name => StackService.StopAsync(name), "gestoppt");
        _restartButton.Click += async (_, _) => await ActAsync(name => StackService.RestartAsync(name), "neu gestartet");
        _downButton.Click += async (_, _) => await DownAsync();
        ToolTip.SetTip(_downButton, "docker compose down: entfernt die Container und Netzwerke des Stacks in der Engine.");
        _deleteButton.Click += async (_, _) => await DeleteAsync();
        ToolTip.SetTip(_deleteButton, "ThixDock vergisst den gespeicherten Stack; die Engine bleibt unberührt.");

        // the two that remove something come after the gap
        ActionBar.SetSeparated(_downButton, true);
        ActionBar.SetSeparated(_deleteButton, false);
        var actions = new ActionBar { Children = { _newButton, _editButton, _deployButton, _startButton, _stopButton, _restartButton, _downButton, _deleteButton } };
        return PageLayout.List("Stacks",
            "Compose-Projekte: die Stacks, die ThixDock behält (auch in der Cloud), und alle, die in der gewählten Engine laufen. „Bereitstellen“ startet einen gespeicherten Stack mit „docker compose up“ dort, wo die Engine läuft.",
            _toolbar, _message, _table, actions, _count);
    }

    private void ShowForm(StackOverview stack)
    {
        Content = _form;
        _form.Load(stack.Definition, stack.Name);
    }

    private List<StackOverview> Selected() => _table.SelectedItems.OfType<StackOverview>().ToList();

    private void UpdateActions()
    {
        var selected = Selected();
        var canChange = AccessGuard.CanChange;
        var one = selected.Count == 1 ? selected[0] : null;
        _editButton.IsEnabled = one is not null;
        _deployButton.IsEnabled = canChange && one?.Definition is not null;
        // an environment of MatDock: MatDock brings the stacks up there
        _deployButton.IsVisible = StackService.CanDeployOn(EngineService.Current);
        _startButton.IsEnabled = canChange && selected.Any(stack => stack.IsDeployed && stack.Running < stack.Containers.Count);
        _stopButton.IsEnabled = canChange && selected.Any(stack => stack.Running > 0);
        _restartButton.IsEnabled = canChange && selected.Any(stack => stack.IsDeployed);
        _downButton.IsEnabled = canChange && one is { IsDeployed: true };
        _deleteButton.IsEnabled = one?.Definition is not null;
    }

    /// <summary>Starts, stops or restarts the chosen stacks (all their containers).</summary>
    private async Task ActAsync(Func<string, Task> action, string done)
    {
        var selected = Selected().Where(stack => stack.IsDeployed).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var what = selected.Count == 1 ? $"Der Stack „{selected[0].Name}“" : $"{selected.Count} Stacks";
        _message.Show($"{what} …", InfoSeverity.Info);
        try
        {
            foreach (var stack in selected)
            {
                await action(stack.Name);
            }

            _message.Show($"{what} {(selected.Count == 1 ? "wurde" : "wurden")} {done}.", InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync();
    }

    /// <summary>"docker compose down" of the chosen stack, with its volumes only when asked.</summary>
    private async Task DownAsync()
    {
        if (Selected() is not [{ IsDeployed: true } stack])
        {
            return;
        }

        var answer = await StackDownDialog.AskAsync(Ui.WindowOf(this), stack);
        if (answer is not { } removeVolumes)
        {
            return;
        }

        await DownAsync(stack.Name, removeVolumes);
    }

    /// <summary>"docker compose down" of a stack (also for tests, without the question).</summary>
    public async Task DownAsync(string name, bool removeVolumes)
    {
        _message.Show($"Der Stack „{name}“ wird heruntergefahren …", InfoSeverity.Info);
        try
        {
            await StackService.DownAsync(name, removeVolumes);
            _message.Show(removeVolumes
                ? $"Der Stack „{name}“ ist heruntergefahren: Container, Netzwerke und Volumes sind entfernt."
                : $"Der Stack „{name}“ ist heruntergefahren: Container und Netzwerke sind entfernt, die Volumes blieben.", InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync();
    }

    private async Task DeleteAsync()
    {
        if (Selected() is not [{ Definition: { } definition } stack])
        {
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Stack löschen?",
                $"ThixDock vergisst den Stack „{stack.Name}“ mit seiner Compose-Datei und .env – auf allen Geräten der Cloud. Die Engine bleibt unberührt: {(stack.IsDeployed ? "seine Container laufen weiter (dafür gibt es „Herunterfahren“)." : "dort ist von ihm nichts.")}",
                "Löschen", isDestructive: true))
        {
            return;
        }

        try
        {
            StackService.Delete(definition.Id);
            _message.Show($"Der Stack „{stack.Name}“ ist gelöscht. Was in der Engine läuft, blieb unberührt.", InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync();
    }

    private static Control NameCell(StackOverview stack) =>
        DataTable.TwoLines(stack.Name, stack.Definition is { Description.Length: > 0 } definition ? definition.Description : stack.IsDeployed ? "Compose-Projekt" : "", "layers");

    /// <summary>The services of a stack: of its containers and of its compose file.</summary>
    private static string ServicesText(StackOverview stack)
    {
        var services = stack.Services.ToList();
        if (stack.Definition is { } definition)
        {
            services.AddRange(StackService.ServicesOf(definition.Compose).Select(service => service.Service));
        }

        var distinct = services.Distinct().Order(StringComparer.OrdinalIgnoreCase).ToList();
        return distinct.Count == 0 ? "–" : string.Join(", ", distinct);
    }

    private static StatePill ContainerCell(StackOverview stack)
    {
        var (word, token) = ContainerWords(stack);
        return new StatePill().Show(word, token);
    }

    private static WrapPanel SourceCell(StackOverview stack)
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        if (stack.Definition is not null)
        {
            panel.Children.Add(DataTable.Badge("Gespeichert").With(badge => badge.Margin = new Thickness(0, 2, 6, 2)));
        }

        if (stack.IsDeployed)
        {
            panel.Children.Add(DataTable.Badge("In der Engine", soft: false).With(badge => badge.Margin = new Thickness(0, 2, 6, 2)));
        }

        return panel;
    }
}

/// <summary>"Stack herunterfahren?": the question of docker compose down, with the choice to remove the volumes too.</summary>
internal sealed class StackDownDialog : MatWindow
{
    private readonly CheckBox _volumes = new() { Content = "Volumes auch löschen (die Daten des Stacks gehen verloren)" };
    private bool _confirmed;

    private StackDownDialog(StackOverview stack)
    {
        Title = "Stack herunterfahren?";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        this.Use(BackgroundProperty, "Mat.Surface");

        var confirm = new Button { Content = new IconLabel { Icon = "power", Text = "Herunterfahren" }, Theme = Ui.Theme("MatButton.Danger") };
        confirm.Click += (_, _) =>
        {
            _confirmed = true;
            Close();
        };
        var cancel = new Button { Content = new IconLabel { Icon = "x", Text = "Abbrechen" }, IsCancel = true, IsDefault = true };
        cancel.Click += (_, _) => Close();

        var heading = new TextBlock { Text = Title, FontSize = MatTokens.Type.FsLg, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        var text = new SelectableTextBlock
        {
            Text = $"Die {Texts.Count(stack.Containers.Count, "Container", "Container")} und die Netzwerke von „{stack.Name}“ werden aus der Engine entfernt (docker compose down). "
                   + (stack.Definition is null ? "ThixDock kennt seine Compose-Datei nicht – danach ist er aus der Liste verschwunden." : "Der gespeicherte Stack bleibt; „Bereitstellen“ startet ihn wieder."),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14),
        }.Use(SelectableTextBlock.ForegroundProperty, "Mat.TextMuted");
        _volumes.Margin = new Thickness(0, 0, 0, 22);

        Content = new StackPanel { Margin = new Thickness(24, 22), Children = { heading, text, _volumes, new ActionBar { Children = { confirm, cancel } } } };
        Opened += (_, _) => cancel.Focus();
    }

    /// <summary>Asks; null when cancelled, otherwise whether the volumes go too.</summary>
    public static async Task<bool?> AskAsync(Window? owner, StackOverview stack)
    {
        var dialog = new StackDownDialog(stack);
        if (owner is not { IsVisible: true })
        {
            return null;
        }

        await dialog.ShowDialog(owner);
        return dialog._confirmed ? dialog._volumes.IsChecked == true : null;
    }
}
