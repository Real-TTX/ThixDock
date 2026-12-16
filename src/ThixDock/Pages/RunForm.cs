using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock.Pages;

/// <summary>
/// The fields of a <see cref="RunSpec"/> in tabs – Allgemein (image, name, command, restart, options), Ports, Umgebung, Volumes, Netzwerk,
/// Erweitert (entry point, working folder, user, limits, labels). Used by "Container ausführen" (<see cref="RunForm"/>) and by the template
/// form; the owner puts <see cref="Tabs"/> into its own tab control. The suggestions (images, volumes, networks) come from the engine.
/// </summary>
public sealed class RunSpecEditor
{
    private readonly AutoCompleteBox _image = new() { Watermark = T("z. B. nginx:latest", "e.g. nginx:latest"), MinimumPrefixLength = 0, FilterMode = AutoCompleteFilterMode.ContainsOrdinal };
    private readonly TextBox _name = FormFields.TextBox(T("Leer: Docker vergibt einen Namen", "Empty: Docker picks a name"));
    private readonly TextBox _command = FormFields.TextBox(T("Leer: der Befehl des Images", "Empty: the image’s command"), mono: true);
    private readonly ComboBox _restart = new() { MinWidth = 220, ItemsSource = Texts.RestartChoices, SelectedIndex = 0 };
    private readonly CheckBox _autoRemove = FormFields.Check(T("Nach dem Stoppen entfernen (--rm)", "Remove after stopping (--rm)"));
    private readonly CheckBox _interactive = FormFields.Check(T("Mit Terminal (-it): für Shells und interaktive Programme", "With a terminal (-it): for shells and interactive programs"));
    private readonly CheckBox _pullAlways = FormFields.Check(T("Image vorher neu ziehen (die neueste Version des Tags)", "Pull the image again first (the newest version of the tag)"));
    private readonly RowsEditor<PortMapping> _ports = Editors.Ports();
    private readonly RowsEditor<EnvironmentVariable> _environment = Editors.KeyValues(T("Variable hinzufügen", "Add variable"));
    private readonly RowsEditor<MountSpec> _mounts;
    private readonly ComboBox _network = new() { MinWidth = 260 };
    private readonly TextBox _hostname = FormFields.TextBox(T("Leer: die ID des Containers", "Empty: the container’s ID"));
    private readonly TextBox _entrypoint = FormFields.TextBox(T("Leer: der Einstiegspunkt des Images", "Empty: the image’s entrypoint"), mono: true);
    private readonly TextBox _workingDirectory = FormFields.TextBox("/app", mono: true);
    private readonly TextBox _user = FormFields.TextBox(T("z. B. 1000:1000 oder www-data", "e.g. 1000:1000 or www-data"));
    private readonly NumericUpDown _memory = new() { Minimum = 0, Maximum = 1_048_576, Increment = 256, FormatString = "0", MinWidth = 180 };
    private readonly NumericUpDown _cpus = new() { Minimum = 0, Maximum = 512, Increment = 0.5m, FormatString = "0.##", MinWidth = 180 };
    private readonly CheckBox _privileged = FormFields.Check(T("Privilegiert (voller Zugriff auf den Host – nur wenn nötig)", "Privileged (full access to the host – only when needed)"));
    private readonly RowsEditor<EnvironmentVariable> _labels = Editors.KeyValues(T("Label hinzufügen", "Add label"), T("schlüssel", "key"), T("Wert", "Value"));
    private readonly List<string> _volumes = [];
    private readonly MatFormField _restartField;

    public RunSpecEditor()
    {
        _mounts = Editors.Mounts(_volumes);
        AutomationProperties.SetName(_image, "Image");
        AutomationProperties.SetName(_restart, T("Neu starten", "Restart"));
        AutomationProperties.SetName(_network, T("Netzwerk", "Network"));
        _restartField = FormFields.Field(T("Neu starten", "Restart"), _restart, nameof(RunSpec.Restart),
            T("„Außer nach Stopp“ startet den Container mit der Engine wieder, solange du ihn nicht gestoppt hast.",
                "“Unless stopped” starts the container again with the engine, as long as you have not stopped it."));
        _autoRemove.IsCheckedChanged += (_, _) =>
        {
            // a container that removes itself cannot restart: the choice goes away (UI rule: hide what does not apply)
            _restartField.IsVisible = _autoRemove.IsChecked != true;
            if (_autoRemove.IsChecked == true)
            {
                _restart.SelectedIndex = 0;
            }
        };

        var general = FormFields.Column(
            FormFields.Field("Image", _image, nameof(RunSpec.Image), T("Ein Image dieser Engine oder eines aus einer Registry (es wird gezogen, wenn es fehlt).",
                "An image of this engine or one from a registry (it is pulled when it is missing).")),
            FormFields.Field("Name", _name, nameof(RunSpec.Name)),
            FormFields.Field(T("Befehl", "Command"), _command, nameof(RunSpec.Command), T("Wie in einer Shell: Wörter mit Leerzeichen in Anführungszeichen.",
                "As in a shell: words with spaces in quotation marks.")),
            _restartField,
            _autoRemove,
            _interactive,
            _pullAlways);
        var ports = FormFields.Column(
            Hint(T("Ein Port des Hosts zeigt auf einen Port im Container. Ohne Host-Port wählt Docker einen freien; „127.0.0.1“ als Adresse macht ihn nur auf diesem Rechner erreichbar.",
                "A port of the host points to a port in the container. Without a host port Docker picks a free one; “127.0.0.1” as the address makes it reachable only on this computer.")),
            FormFields.Field("Ports", _ports, nameof(RunSpec.Ports)));
        var environment = FormFields.Column(
            Hint(T("Umgebungsvariablen für das Programm im Container (z. B. POSTGRES_PASSWORD).", "Environment variables for the program in the container (e.g. POSTGRES_PASSWORD).")),
            FormFields.Field(T("Variablen", "Variables"), _environment, nameof(RunSpec.Environment)));
        var volumes = FormFields.Column(
            Hint(T("Ein Volume behält Daten, wenn der Container gelöscht wird; es wird angelegt, wenn es fehlt. Ein Ordner ist ein Pfad auf dem Rechner der Engine.",
                "A volume keeps data when the container is deleted; it is created when it is missing. A folder is a path on the engine’s computer.")),
            FormFields.Field(T("Volumes und Ordner", "Volumes and folders"), _mounts, nameof(RunSpec.Mounts)));
        var network = FormFields.Column(
            FormFields.Field(T("Netzwerk", "Network"), _network, nameof(RunSpec.Network), T("Container im selben Netzwerk erreichen sich über ihre Namen.",
                "Containers in the same network reach each other by their names.")),
            FormFields.Field("Hostname", _hostname, nameof(RunSpec.Hostname)));
        var advanced = FormFields.Column(
            FormFields.Field(T("Einstiegspunkt", "Entrypoint"), _entrypoint, nameof(RunSpec.Entrypoint)),
            FormFields.Field(T("Arbeitsverzeichnis", "Working directory"), _workingDirectory, nameof(RunSpec.WorkingDirectory)),
            FormFields.Field(T("Benutzer", "User"), _user, nameof(RunSpec.User)),
            FormFields.Field(T("Arbeitsspeicher (MB)", "Memory (MB)"), _memory, nameof(RunSpec.MemoryMegabytes), T("0: ohne Grenze.", "0: no limit.")),
            FormFields.Field("CPUs", _cpus, nameof(RunSpec.Cpus), T("0: ohne Grenze; 1,5 = anderthalb CPUs.", "0: no limit; 1.5 = one and a half CPUs.")),
            _privileged,
            FormFields.Field("Labels", _labels, nameof(RunSpec.Labels)));
        Tabs =
        [
            PageLayout.Tab(T("Allgemein", "General"), general),
            PageLayout.Tab("Ports", ports),
            PageLayout.Tab(T("Umgebung", "Environment"), environment),
            PageLayout.Tab("Volumes", volumes),
            PageLayout.Tab(T("Netzwerk", "Network"), network),
            PageLayout.Tab(T("Erweitert", "Advanced"), advanced),
        ];
    }

    public IReadOnlyList<TabItem> Tabs { get; }

    public AutoCompleteBox ImageBox => _image;

    /// <summary>"Nach dem Stoppen entfernen (--rm)".</summary>
    public CheckBox AutoRemoveBox => _autoRemove;

    /// <summary>The field "Neu starten" (hidden for a container that removes itself).</summary>
    public MatFormField RestartField => _restartField;

    public TextBox NameBox => _name;

    public RowsEditor<PortMapping> Ports => _ports;

    public RowsEditor<EnvironmentVariable> Environment => _environment;

    public RowsEditor<MountSpec> Mounts => _mounts;

    public void Load(RunSpec spec)
    {
        _image.Text = spec.Image;
        _name.Text = spec.Name;
        _command.Text = spec.Command;
        // with --rm the restart choice is hidden: it stays "Nie", so no error can stand at a field nobody sees
        _restart.SelectedIndex = spec.AutoRemove ? 0 : (int)spec.Restart;
        _autoRemove.IsChecked = spec.AutoRemove;
        _restartField.IsVisible = !spec.AutoRemove;
        _interactive.IsChecked = spec.Interactive;
        _pullAlways.IsChecked = spec.PullAlways;
        _ports.Values = spec.Ports.Count > 0 ? spec.Ports : [new PortMapping()];
        _environment.Values = spec.Environment;
        _mounts.Values = spec.Mounts;
        SetNetwork(spec.Network);
        _hostname.Text = spec.Hostname;
        _entrypoint.Text = spec.Entrypoint;
        _workingDirectory.Text = spec.WorkingDirectory;
        _user.Text = spec.User;
        _memory.Value = spec.MemoryMegabytes;
        _cpus.Value = (decimal)spec.Cpus;
        _privileged.IsChecked = spec.Privileged;
        _labels.Values = spec.Labels;
    }

    public RunSpec Read() => new()
    {
        Image = _image.Text ?? "",
        Name = _name.Text ?? "",
        Command = _command.Text ?? "",
        Restart = (RestartPolicy)Math.Max(0, _restart.SelectedIndex),
        AutoRemove = _autoRemove.IsChecked == true,
        Interactive = _interactive.IsChecked == true,
        PullAlways = _pullAlways.IsChecked == true,
        Ports = _ports.Values,
        Environment = _environment.Values,
        Mounts = _mounts.Values,
        Network = _network.SelectedIndex <= 0 ? "" : _network.SelectedItem as string ?? "",
        Hostname = _hostname.Text ?? "",
        Entrypoint = _entrypoint.Text ?? "",
        WorkingDirectory = _workingDirectory.Text ?? "",
        User = _user.Text ?? "",
        MemoryMegabytes = (int)(_memory.Value ?? 0),
        Cpus = (double)(_cpus.Value ?? 0),
        Privileged = _privileged.IsChecked == true,
        Labels = _labels.Values,
    };

    /// <summary>The images, volumes and networks of the engine as suggestions (quietly nothing when it does not answer).</summary>
    public async Task LoadChoicesAsync()
    {
        var chosen = _network.SelectedItem as string;
        try
        {
            var images = await ImageService.ListAsync();
            _image.ItemsSource = images.SelectMany(image => image.Tags).Order(StringComparer.OrdinalIgnoreCase).ToList();
            var volumes = await VolumeService.ListAsync();
            _volumes.Clear();
            _volumes.AddRange(volumes.Where(volume => !volume.IsAnonymous).Select(volume => volume.Name).Order(StringComparer.OrdinalIgnoreCase));
            var networks = await NetworkService.ListAsync();
            _network.ItemsSource = new[] { DefaultNetwork }.Concat(networks.Where(network => network.Name != "bridge").Select(network => network.Name).Order(StringComparer.OrdinalIgnoreCase)).ToList();
        }
        catch (BusinessException)
        {
            _network.ItemsSource ??= new[] { DefaultNetwork };
        }

        SetNetwork(chosen is null || chosen == DefaultNetwork ? _pendingNetwork : chosen);
    }

    /// <summary>The first choice of the field "Netzwerk": no network given (Docker's bridge).</summary>
    private static string DefaultNetwork => T("Standard (bridge)", "Default (bridge)");

    private string _pendingNetwork = "";

    private void SetNetwork(string network)
    {
        _pendingNetwork = network;
        var items = (_network.ItemsSource as IEnumerable<string>)?.ToList() ?? [DefaultNetwork];
        if (network.Length > 0 && !items.Contains(network))
        {
            items.Add(network);
            _network.ItemsSource = items;
        }

        _network.ItemsSource ??= items;
        _network.SelectedIndex = network.Length == 0 ? 0 : items.IndexOf(network);
    }

    private static TextBlock Hint(string text) => new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) }.Themed("MatText.Muted");
}

/// <summary>
/// "Container ausführen": the fields of <see cref="RunSpecEditor"/>, a template to start from, the progress of a pull, and the buttons Ausführen,
/// Als Vorlage speichern, Zurück. The business layer checks everything; an error shows at its field (on its tab).
/// </summary>
public sealed class RunForm : UserControl
{
    private readonly TextBlock _title = new() { Text = T("Container ausführen", "Run a container") };
    private readonly TextBlock _subtitle = new() { Text = T("Ein neuer Container aus einem Image. Fehlt das Image, wird es vorher gezogen.", "A new container from an image. If the image is missing, it is pulled first.") };
    private readonly InfoBar _message = new();
    private readonly TabControl _tabs = new();
    private readonly RunSpecEditor _editor = new();
    private readonly ComboBox _template = new() { MinWidth = 240, PlaceholderText = T("Aus einer Vorlage …", "From a template …") };
    private readonly ProgressBar _progress = new() { Maximum = 1, IsVisible = false, Height = 6, MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _progressText = new() { IsVisible = false };
    private readonly Button _runButton = PageLayout.Primary("play", T("Ausführen", "Run"));
    private readonly Button _templateButton = PageLayout.Button("template", T("Als Vorlage speichern", "Save as template"));
    private CancellationTokenSource? _running;

    public RunForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _tabs.ItemsSource = _editor.Tabs;
        _progress.Themed("MatProgress");
        _progressText.Themed("MatText.Muted");
        AutomationProperties.SetName(_template, T("Vorlage", "Template"));
        _template.SelectionChanged += (_, _) =>
        {
            if (_template.SelectedItem is TemplateChoice choice)
            {
                _editor.Load(choice.Template.Spec);
                _message.Show(F("Die Vorlage „{0}“ ist eingetragen.", "The template “{0}” is filled in.", choice.Template.Name), InfoSeverity.Info);
            }
        };

        _runButton.IsDefault = true;
        _runButton.Click += async (_, _) => await RunAsync();
        _templateButton.Click += (_, _) =>
        {
            if (Ui.WindowOf(this) is MainWindow window)
            {
                var spec = _editor.Read();
                window.ShowNewTemplate(spec, spec.Name.Length > 0 ? spec.Name : ImageInfo.SplitTag(spec.Image).Repository.Split('/')[^1]);
            }
        };
        var back = PageLayout.Back();
        back.Click += (_, _) =>
        {
            _running?.Cancel();
            Closed?.Invoke(this, null);
        };

        var header = PageLayout.Header(_title, _subtitle, _template);
        var body = new DockPanel();
        var progress = new StackPanel { Spacing = 6, Margin = new Thickness(0, 10, 0, 0), Children = { _progressText, _progress } };
        DockPanel.SetDock(progress, Dock.Bottom);
        body.Children.Add(progress);
        body.Children.Add(_tabs);
        Content = PageLayout.Form(header, _message, body, new ActionBar { Children = { _runButton, _templateButton, back } });
    }

    /// <summary>The form was left (the id of the started container, or null).</summary>
    public event EventHandler<string?>? Closed;

    public RunSpecEditor Editor => _editor;

    public TabControl Tabs => _tabs;

    public InfoBar Message => _message;

    public Button RunButton => _runButton;

    public void Load(RunSpec? spec)
    {
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _progress.IsVisible = _progressText.IsVisible = false;
        _editor.Load(spec ?? new RunSpec());
        _tabs.SelectedIndex = 0;
        _template.ItemsSource = TemplateService.List().Select(template => new TemplateChoice(template)).ToList();
        _template.SelectedIndex = -1;
        _template.IsVisible = TemplateService.List().Count > 0;
        _runButton.IsEnabled = AccessGuard.CanChange;
        _ = _editor.LoadChoicesAsync();
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _editor.ImageBox.Focus(), Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>Pulls when needed (the progress shows), creates and starts the container, then shows it.</summary>
    public async Task RunAsync()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        _runButton.IsEnabled = false;
        _running = new CancellationTokenSource();
        _progress.Value = 0;
        _progress.IsVisible = _progressText.IsVisible = true;
        _progressText.Text = T("Bereite vor …", "Preparing …");
        try
        {
            var progress = new Progress<PullProgress>(step =>
            {
                _progress.Value = step.Overall;
                _progressText.Text = step.LayerId is null ? step.Status : $"{step.Status} {step.LayerId}";
            });
            var id = await ContainerService.RunAsync(_editor.Read(), progress, _running.Token);
            _progress.IsVisible = _progressText.IsVisible = false;
            Closed?.Invoke(this, id);
        }
        catch (OperationCanceledException)
        {
            _progress.IsVisible = _progressText.IsVisible = false;
        }
        catch (BusinessException exception)
        {
            _progress.IsVisible = _progressText.IsVisible = false;
            PageLayout.ShowError(this, _tabs, _message, exception);
        }
        finally
        {
            _runButton.IsEnabled = AccessGuard.CanChange;
            _running = null;
        }
    }

    private sealed record TemplateChoice(RunTemplate Template)
    {
        public override string ToString() => Template.Name;
    }
}
