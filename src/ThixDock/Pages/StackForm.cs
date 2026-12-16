using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock.Pages;

/// <summary>
/// The create/update page of a stack: the tabs Allgemein (name, description), Compose (the compose.yaml in AvaloniaEdit), Umgebung (the .env),
/// Container (an existing stack's containers in the engine), Logs (the logs of all its containers merged by time, each line with its service in
/// the service's colour – only for a stack with containers, read only while the tab shows) and Ausgabe (what "docker compose up" prints, shown
/// with the first deploy); the
/// buttons Speichern, Speichern und bereitstellen, Zurück … Löschen. A stack the engine runs that ThixDock does not keep opens here too: saving
/// keeps it. The business layer checks everything; an error shows at its field (on its tab).
/// </summary>
public sealed class StackForm : UserControl
{
    /// <summary>The compose file a new stack starts with.</summary>
    public const string ExampleCompose = """
        services:
          web:
            image: nginx:1.27-alpine
            restart: unless-stopped
            ports:
              - "8080:80"

        """;

    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly StatePill _state = new();
    private readonly InfoBar _message = new();
    private readonly TabControl _tabs = new();
    private readonly TabItem _generalTab;
    private readonly TabItem _composeTab;
    private readonly TabItem _environmentTab;
    private readonly TabItem _containersTab;
    private readonly TabItem _logsTab;
    private readonly TabItem _outputTab;
    private readonly LogPanel _logPanel = new(T("Logs des Stacks", "Logs of the stack"));
    private readonly TextBox _name = FormFields.TextBox(T("z. B. blog", "e.g. blog"));
    private readonly TextBox _description = FormFields.TextBox(T("Wofür der Stack da ist", "What the stack is for"));
    private readonly TextEditor _compose = new()
    {
        ShowLineNumbers = true,
        WordWrap = false,
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        Padding = new Thickness(8, 8),
    };

    private readonly Border _composeFrame = new() { Padding = new Thickness(0), ClipToBounds = true, MinHeight = 160 };
    private readonly TextBox _environment = new()
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.NoWrap,
        Height = 240,
        Watermark = T("DB_PASSWORD=geheim", "DB_PASSWORD=secret"),
        VerticalContentAlignment = VerticalAlignment.Top,
    };

    private readonly DataTable _containers;
    private readonly LogView _output = new(T("Ausgabe", "Output"));
    private readonly ProgressBar _progress = new() { IsIndeterminate = true, Height = 6, MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _progressText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _note = new() { Spacing = 6, Margin = new Thickness(0, 12, 0, 0), IsVisible = false };
    private readonly Button _saveButton = PageLayout.Primary("save", T("Speichern", "Save"));
    private readonly Button _saveDeployButton = PageLayout.Button("rocket", T("Speichern und bereitstellen", "Save and deploy"));
    private readonly Button _deleteButton = PageLayout.Delete();
    private StackDefinition? _definition;
    private string? _stackName;
    private CancellationTokenSource? _deploying;
    private CancellationTokenSource? _loading;
    private CancellationTokenSource? _logStream;
    private string? _logEngine;
    private bool _suspended;

    public StackForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_name, "Name");
        AutomationProperties.SetName(_description, T("Beschreibung", "Description"));
        AutomationProperties.SetName(_compose, "Compose");
        AutomationProperties.SetName(_environment, T("Umgebung", "Environment"));
        _environment.FontFamily = MatTheme.MonoFont();
        _compose.FontFamily = MatTheme.MonoFont();
        _compose.FontSize = MatTokens.Type.FsSm;
        _compose.Background = null;
        _compose.Use(TextEditor.ForegroundProperty, "Mat.Text");
        _compose.Use(TextEditor.LineNumbersForegroundProperty, "Mat.TextFaint");
        _compose.Options.ConvertTabsToSpaces = true;
        _compose.Options.IndentationSize = 2;
        _compose.Options.AllowScrollBelowDocument = false;
        _compose.TextArea.TextView.Margin = new Thickness(10, 0, 0, 0);
        _composeFrame.Themed("MatCard");
        _composeFrame.Child = _compose;
        _progress.Themed("MatProgress");
        _progressText.Themed("MatText.Muted");

        _containers = new DataTable(
        [
            new TableColumn("Name", new GridLength(3, GridUnitType.Star), row => DataTable.TwoLines(((ContainerInfo)row).Name, ServiceLine((ContainerInfo)row), "box")),
            new TableColumn("Image", new GridLength(3, GridUnitType.Star), row => DataTable.Text(((ContainerInfo)row).ImageName, muted: true)),
            new TableColumn("Status", new GridLength(2, GridUnitType.Star), row => StatePill.Of((ContainerInfo)row)),
            new TableColumn("Ports", new GridLength(2, GridUnitType.Star), row => ContainersPage.PortLinks((ContainerInfo)row)),
            new TableColumn("", new GridLength(110), row => OpenLink((ContainerInfo)row)),
        ], T("Container des Stacks", "Containers of the stack"))
        {
            KeyOf = row => ((ContainerInfo)row).Id,
            EmptyText = T("Der Stack hat keine Container in dieser Engine – „Speichern und bereitstellen“ startet sie.",
                "The stack has no containers in this engine – “Save and deploy” starts them."),
        };
        _containers.RowActivated += (_, row) => OpenContainer(((ContainerInfo)row).Id);

        _generalTab = PageLayout.Tab(T("Allgemein", "General"), FormFields.Column(
            FormFields.Field("Name", _name, nameof(StackInput.Name), T("Der Projektname für docker compose: kleine Buchstaben, Ziffern, „-“ und „_“.",
                "The project name for docker compose: lowercase letters, digits, “-” and “_”.")),
            FormFields.Field(T("Beschreibung", "Description"), _description, nameof(StackInput.Description))));
        _composeTab = PageLayout.Tab("Compose", BuildCompose(), scroll: false);
        _environmentTab = PageLayout.Tab(T("Umgebung", "Environment"), FormFields.Column(
            Hint(T("In der Compose-Datei steht ${NAME} für eine Variable dieser Datei .env (sie liegt neben der Compose-Datei). Zeilen mit # sind Kommentare.",
                "In the compose file ${NAME} stands for a variable of this .env file (it lies next to the compose file). Lines with # are comments.")),
            FormFields.Field(T("Variablen (.env)", "Variables (.env)"), _environment, nameof(StackInput.Environment), T("NAME=Wert pro Zeile", "NAME=value per line"))));
        _containersTab = PageLayout.Tab(T("Container", "Containers"), _containers.With(table => table.Margin = new Thickness(0, 12, 0, 0)), scroll: false);
        _logPanel.TimesChanged += (_, _) => StartLogs();
        _logsTab = PageLayout.Tab("Logs", _logPanel, scroll: false);
        _outputTab = PageLayout.Tab(T("Ausgabe", "Output"), BuildOutput(), scroll: false);
        _tabs.ItemsSource = new[] { _generalTab, _composeTab, _environmentTab, _containersTab, _logsTab, _outputTab };
        _tabs.SelectionChanged += (_, e) =>
        {
            if (e.Source == _tabs)
            {
                StartLogs();
            }
        };

        _saveButton.IsDefault = true;
        _saveButton.Click += (_, _) =>
        {
            if (Save() is { } stack)
            {
                Closed?.Invoke(this, new StackFormResult(F("Der Stack „{0}“ ist gespeichert.", "The stack “{0}” is saved.", stack.Name), stack.Name));
            }
        };
        ToolTip.SetTip(_saveDeployButton, T("Speichert den Stack und startet ihn mit „docker compose up“ in der gewählten Engine.",
            "Saves the stack and starts it with “docker compose up” in the chosen engine."));
        _saveDeployButton.Click += async (_, _) =>
        {
            if (Save() is not null)
            {
                await DeployAsync();
            }
        };
        var back = PageLayout.Back();
        back.Click += (_, _) => Closed?.Invoke(this, null);
        _deleteButton.Click += async (_, _) => await DeleteAsync();

        var actions = new ActionBar { Children = { _saveButton, _saveDeployButton, back, _deleteButton } };
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle, _state), _message, _tabs, actions);
    }

    /// <summary>The form was left: what to tell on the list (and which stack to select), or null ("Zurück").</summary>
    public event EventHandler<StackFormResult?>? Closed;

    public TabControl Tabs => _tabs;

    public InfoBar Message => _message;

    public TextBox NameBox => _name;

    public TextBox DescriptionBox => _description;

    public TextEditor ComposeEditor => _compose;

    public TextBox EnvironmentBox => _environment;

    public DataTable Containers => _containers;

    public LogView Output => _output;

    /// <summary>The merged log of the stack's containers (tab Logs, only for a stack with containers).</summary>
    public LogPanel Logs => _logPanel;

    public TabItem LogsTab => _logsTab;

    /// <summary>Whether the merged log is read right now (tests).</summary>
    internal bool IsStreamingLogs => _logStream is not null;

    public Button SaveButton => _saveButton;

    public Button SaveDeployButton => _saveDeployButton;

    public Button DeleteButton => _deleteButton;

    /// <summary>The kept stack shown (null: a new one, or one only the engine knows).</summary>
    public StackDefinition? Definition => _definition;

    /// <summary>Whether "docker compose up" runs.</summary>
    public bool IsDeploying => _deploying is not null;

    /// <summary>
    /// Shows a stack: a kept one (<paramref name="definition"/>), one only the engine runs (<paramref name="name"/> without a definition), or a new one
    /// (both null; the compose file starts with an example).
    /// </summary>
    public void Load(StackDefinition? definition, string? name = null)
    {
        Leave();
        _definition = definition;
        _stackName = definition?.Name ?? name;
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _output.Clear();
        _outputTab.IsVisible = false;
        _logPanel.View.Clear();
        _logPanel.View.UseSources([]);
        _logsTab.IsVisible = false;
        _note.IsVisible = false;
        _containers.Items = [];
        _state.IsVisible = false;

        var isNew = _stackName is null;
        _name.Text = _stackName ?? "";
        _name.IsReadOnly = !isNew;
        _description.Text = definition?.Description ?? "";
        _compose.Text = definition?.Compose ?? (isNew ? ExampleCompose : "");
        _environment.Text = definition?.Environment ?? "";
        _title.Text = isNew ? T("Neuer Stack", "New stack") : _stackName;
        _subtitle.Text = isNew
            ? T("Eine Compose-Datei, die ThixDock behält (auch in der Cloud) und mit „docker compose up“ dort startet, wo die Engine läuft.",
                "A compose file that ThixDock keeps (in the cloud too) and starts with “docker compose up” where the engine runs.")
            : definition is null
                ? T("Läuft in der Engine – ThixDock kennt die Compose-Datei nicht.", "Runs in the engine – ThixDock does not know the compose file.")
                : definition.Description.Length > 0 ? definition.Description : T("Gespeicherter Stack", "Saved stack");
        if (!isNew && definition is null)
        {
            _message.Show(T("Diesen Stack kennt ThixDock nur aus der Engine. Trag seine Compose-Datei ein und speichere, um ihn hier zu behalten und neu bereitzustellen.",
                    "ThixDock knows this stack only from the engine. Enter its compose file and save to keep it here and deploy it again."),
                InfoSeverity.Info);
        }

        _containersTab.IsVisible = !isNew;
        _deleteButton.IsVisible = definition is not null;
        _tabs.SelectedItem = definition is null && !isNew ? _composeTab : _generalTab;
        UpdateActions();
        if (!isNew)
        {
            _ = LoadContainersAsync();
        }

        if (isNew)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => _name.Focus(), Avalonia.Threading.DispatcherPriority.Loaded);
        }
    }

    /// <summary>
    /// Shows the containers again (the engine changed, the page is shown again); after <see cref="Suspend"/>, or when another engine was chosen,
    /// the log tab reads again.
    /// </summary>
    public void Refresh()
    {
        var resume = _suspended || (_logStream is not null && _logEngine != EngineService.Current?.Key);
        _suspended = false;
        if (_stackName is not null && !IsDeploying)
        {
            _ = LoadContainersAsync();
        }

        if (resume)
        {
            StartLogs();
        }
    }

    /// <summary>The page is left: a running deploy is cancelled, the log ends.</summary>
    public void Leave()
    {
        _deploying?.Cancel();
        _loading?.Cancel();
        StopLogs();
        _suspended = false;
    }

    /// <summary>The window shows another page or went to the tray: the log ends until <see cref="Refresh"/> (a deploy goes on).</summary>
    public void Suspend()
    {
        StopLogs();
        _suspended = true;
    }

    /// <summary>Creates or updates the kept stack; null when the business layer refused it (the error shows at its field).</summary>
    public StackDefinition? Save()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        try
        {
            var input = new StackInput(_name.Text ?? "", _compose.Text, _environment.Text ?? "", _description.Text ?? "");
            var stack = _definition is null ? StackService.Create(input) : StackService.Update(_definition.Id, input);
            _definition = stack;
            _stackName = stack.Name;
            _name.IsReadOnly = true;
            _title.Text = stack.Name;
            _subtitle.Text = stack.Description.Length > 0 ? stack.Description : T("Gespeicherter Stack", "Saved stack");
            _deleteButton.IsVisible = true;
            _containersTab.IsVisible = true;
            UpdateActions();
            return stack;
        }
        catch (BusinessException exception)
        {
            PageLayout.ShowError(this, _tabs, _message, exception);
            return null;
        }
    }

    /// <summary>"docker compose up" of the kept stack: the output shows live on the tab Ausgabe, an error in the message.</summary>
    public async Task DeployAsync()
    {
        if (_definition is not { } stack || _deploying is not null)
        {
            return;
        }

        var deploying = _deploying = new CancellationTokenSource();
        _message.Hide();
        _output.Clear();
        _outputTab.IsVisible = true;
        _tabs.SelectedItem = _outputTab;
        _note.IsVisible = true;
        _progressText.Text = F("„docker compose up“ für „{0}“ läuft – fehlende Images werden gezogen, das kann dauern …",
            "“docker compose up” for “{0}” is running – missing images are pulled, this can take a while …", stack.Name);
        UpdateActions();
        try
        {
            await StackService.DeployAsync(stack.Id, line => Ui.Post(() =>
            {
                if (!deploying.IsCancellationRequested)
                {
                    _output.AppendLines(line);
                }
            }), deploying.Token);
            _message.Show(F("Der Stack „{0}“ ist bereitgestellt.", "The stack “{0}” is deployed.", stack.Name), InfoSeverity.Success);
        }
        catch (OperationCanceledException)
        {
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            _note.IsVisible = false;
            _deploying = null;
            UpdateActions();
        }

        if (!deploying.IsCancellationRequested)
        {
            await LoadContainersAsync();
        }
    }

    private async Task LoadContainersAsync()
    {
        if (_stackName is not { } name)
        {
            return;
        }

        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        try
        {
            var stacks = await StackService.ListAsync(loading.Token);
            if (loading.IsCancellationRequested || _stackName != name)
            {
                return;
            }

            var overview = stacks.FirstOrDefault(stack => stack.Name == name);
            var containers = overview?.Containers ?? [];
            _containers.Items = containers.OrderBy(container => container.Service, StringComparer.OrdinalIgnoreCase).ThenBy(container => container.Name, StringComparer.OrdinalIgnoreCase).ToList<object>();
            _containersTab.Header = containers.Count > 0 ? F("Container ({0})", "Containers ({0})", containers.Count) : T("Container", "Containers");
            ShowLogsTab(containers);
            if (overview is not null)
            {
                var (word, token) = StacksPage.ContainerWords(overview);
                _state.Show(word, token);
                _state.IsVisible = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (BusinessException exception)
        {
            if (!IsDeploying)
            {
                _message.Show(exception.Message, InfoSeverity.Warning);
            }
        }
    }

    /// <summary>
    /// The tab Logs only for a stack with containers in the engine; its services keep their colours in a fixed order (by name). A stack whose
    /// containers went shows the tab no more.
    /// </summary>
    private void ShowLogsTab(IReadOnlyList<ContainerInfo> containers)
    {
        var sources = containers.Select(container => StackService.SourceOf(container, containers)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (_logStream is null)
        {
            _logPanel.View.UseSources(sources);
        }

        _logsTab.IsVisible = containers.Count > 0;
        if (containers.Count == 0 && _tabs.SelectedItem == _logsTab)
        {
            _tabs.SelectedItem = _generalTab;
        }
    }

    /// <summary>Reads the merged log of the stack while its tab is shown (one reading at a time; the times as the box says).</summary>
    private void StartLogs()
    {
        StopLogs();
        if (_suspended || _stackName is not { } name || _tabs.SelectedItem != _logsTab || !_logsTab.IsVisible)
        {
            return;
        }

        var stream = _logStream = new CancellationTokenSource();
        _logEngine = EngineService.Current?.Key;
        _logPanel.Restart();
        _ = ReadLogsAsync(name, stream.Token);
    }

    private void StopLogs()
    {
        _logStream?.Cancel();
        _logStream = null;
    }

    private async Task ReadLogsAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            await StackService.ReadLogsAsync(name, follow: true, lines => Ui.Post(() =>
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    _logPanel.View.Append(lines);
                }
            }), cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (BusinessException exception) when (!cancellationToken.IsCancellationRequested)
        {
            Ui.Post(() => _message.Show(exception.Message, InfoSeverity.Warning));
        }
    }

    private async Task DeleteAsync()
    {
        if (_definition is not { } stack)
        {
            return;
        }

        if (!await Dialogs.ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Stack löschen?", "Delete stack?"),
                F("ThixDock vergisst den Stack „{0}“ mit seiner Compose-Datei und .env – auf allen Geräten der Cloud. Die Engine bleibt unberührt: was dort läuft, läuft weiter (dafür gibt es „Herunterfahren“).",
                    "ThixDock forgets the stack “{0}” with its compose file and .env – on every device of the cloud. The engine stays untouched: what runs there keeps running (that is what “Shut down” is for).",
                    stack.Name),
                T("Löschen", "Delete"), isDestructive: true))
        {
            return;
        }

        try
        {
            StackService.Delete(stack.Id);
            Leave();
            Closed?.Invoke(this, new StackFormResult(F("Der Stack „{0}“ ist gelöscht. Was in der Engine läuft, blieb unberührt.",
                "The stack “{0}” is deleted. What runs in the engine stayed untouched.", stack.Name), null));
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private void UpdateActions()
    {
        var deploying = _deploying is not null;
        _saveButton.IsEnabled = !deploying;
        _saveDeployButton.IsEnabled = !deploying && AccessGuard.CanChange;
        // an environment of MatDock: MatDock brings the stacks up there
        _saveDeployButton.IsVisible = StackService.CanDeployOn(EngineService.Current);
        _deleteButton.IsEnabled = !deploying;
    }

    private Control BuildCompose()
    {
        var field = FormFields.Field("compose.yaml", _composeFrame, nameof(StackInput.Compose),
            T("Die Dienste des Stacks im Format von docker compose; eingerückt mit Leerzeichen.", "The services of the stack in the format of docker compose; indented with spaces."));
        field.Margin = new Thickness(0);
        var holder = new Panel { Margin = new Thickness(0, 12, 0, 0), Children = { field } };

        // MatFormField stacks label, content and hint: the editor gets the height that is left
        holder.SizeChanged += (_, e) => _composeFrame.Height = Math.Max(160, e.NewSize.Height - 72);
        return holder;
    }

    private Control BuildOutput()
    {
        var note = _note;
        note.Children.AddRange([_progressText, _progress]);
        var dock = new DockPanel();
        DockPanel.SetDock(note, Dock.Top);
        dock.Children.Add(note);
        dock.Children.Add(_output.With(view => view.Margin = new Thickness(0, 12, 0, 0)));
        return dock;
    }

    private Control OpenLink(ContainerInfo container)
    {
        var open = new Button { Content = new IconLabel { Icon = "eye", Text = T("Öffnen", "Open") } }.Themed("MatButton.Link");
        AutomationProperties.SetName(open, F("{0} öffnen", "Open {0}", container.Name));
        open.Click += (_, _) => OpenContainer(container.Id);
        return open;
    }

    private void OpenContainer(string id)
    {
        if (Ui.WindowOf(this) is MainWindow window)
        {
            Leave();
            window.ShowContainers(id);
        }
    }

    private static string ServiceLine(ContainerInfo container) => container.Service.Length > 0 ? F("Dienst {0}", "Service {0}", container.Service) : container.ShortId;

    private static TextBlock Hint(string text) => new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) }.Themed("MatText.Muted");
}

/// <summary>What a form tells its list when it closes: a message, and the row to select (or none).</summary>
public sealed record StackFormResult(string Message, string? Select);
