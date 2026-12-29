using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>
/// One container (its update page: the name can be changed): the header with its state, the tabs Übersicht (name, image, ports as links, networks,
/// volumes and folders as links, variables), Logs (live, with times, follow, search with Strg+F), Statistik (CPU, memory, network, disk of the last
/// minute), Terminal (a shell in the container), Dateien (the files of a running container) and Inspect (Docker's JSON); the buttons Speichern
/// (only on Übersicht: it saves the name), Starten/Stoppen, Beenden erzwingen, Neu starten, Pausieren, Duplizieren, Als Vorlage speichern,
/// Zurück … Löschen. Only the tab that shows streams from the engine.
/// </summary>
public sealed class ContainerDetailView : UserControl
{
    public const string OverviewTab = "overview";
    public const string LogsTab = "logs";
    public const string StatsTab = "stats";
    public const string TerminalTab = "terminal";
    public const string FilesTab = "files";
    public const string InspectTab = "inspect";

    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly StatePill _state = new();
    private readonly InfoBar _message = new();
    private readonly TabControl _tabs = new();
    private readonly TabItem _overviewTab;
    private readonly TabItem _logsTab;
    private readonly TabItem _statsTab;
    private readonly TabItem _terminalTab;
    private readonly TabItem _filesTab;
    private readonly TabItem _inspectTab;
    private readonly FileBrowserView _files = new(withChanges: true);
    private readonly TextBox _name = new();
    private readonly MatFacts _facts = new();
    private readonly StackPanel _ports = new() { Spacing = 4 };
    private readonly StackPanel _networks = new() { Spacing = 4 };
    private readonly StackPanel _mounts = new() { Spacing = 4 };
    private readonly StackPanel _environment = new() { Spacing = 2 };
    private readonly LogPanel _logPanel = new("Logs");
    private readonly LineChart _cpu = new() { Label = "CPU", ColorIndex = 0, Minimum = 100 };
    private readonly LineChart _memory = new() { Label = T("Arbeitsspeicher", "Memory"), ColorIndex = 6 };
    private readonly LineChart _network = new() { Label = T("Netzwerk (empfangen + gesendet pro Sekunde)", "Network (received + sent per second)"), ColorIndex = 2 };
    private readonly LineChart _disk = new() { Label = T("Festplatte (gelesen + geschrieben pro Sekunde)", "Disk (read + written per second)"), ColorIndex = 1 };
    private readonly TextBlock _statsNote = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TerminalView _terminal = new() { MinHeight = 320 };
    private readonly TextBox _terminalCommand = new() { Watermark = T("Shell (bash oder sh)", "Shell (bash or sh)"), Width = 260 };
    private readonly Button _connectButton = PageLayout.Primary("terminal", T("Verbinden", "Connect"));
    private readonly Button _disconnectButton = PageLayout.Button("x", T("Trennen", "Disconnect"));
    private readonly LogView _inspect = new("Inspect");
    private readonly Button _saveButton = PageLayout.Primary("save", T("Speichern", "Save"));
    private readonly Button _startStopButton = PageLayout.Button("play", T("Starten", "Start"));
    private readonly Button _killButton = PageLayout.Button("power", T("Beenden erzwingen", "Kill"));
    private readonly Button _restartButton = PageLayout.Button("refresh", T("Neu starten", "Restart"));
    private readonly Button _pauseButton = PageLayout.Button("pause", T("Pausieren", "Pause"));
    private readonly Button _duplicateButton = PageLayout.Button("copy", T("Duplizieren", "Duplicate"));
    private readonly Button _templateButton = PageLayout.Button("template", T("Als Vorlage speichern", "Save as template"));
    private readonly Button _deleteButton = PageLayout.Delete();
    private ContainerDetails? _details;
    private Dictionary<ContainerMount, string> _hostPaths = [];
    private string? _id;
    private CancellationTokenSource? _stream;
    private CancellationTokenSource? _opening;
    private ContainerTerminal? _session;
    private bool _suspended;
    private ContainerStats? _lastStats;

    public ContainerDetailView()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_name, "Name");
        _overviewTab = PageLayout.Tab(T("Übersicht", "Overview"), BuildOverview());
        _logPanel.TimesChanged += (_, _) => StartStreams();
        _logsTab = PageLayout.Tab("Logs", _logPanel, scroll: false);
        _statsTab = PageLayout.Tab(T("Statistik", "Stats"), BuildStats());
        _terminalTab = PageLayout.Tab("Terminal", BuildTerminal(), scroll: false);
        _filesTab = PageLayout.Tab(T("Dateien", "Files"), _files, scroll: false);
        _inspectTab = PageLayout.Tab("Inspect", _inspect.With(view => view.Margin = new Thickness(0, 12, 0, 0)), scroll: false);
        _tabs.ItemsSource = new[] { _overviewTab, _logsTab, _statsTab, _terminalTab, _filesTab, _inspectTab };
        _tabs.SelectionChanged += (_, e) =>
        {
            if (e.Source == _tabs)
            {
                // "Speichern" saves the name: only on the tab with the name, and only there Enter means it
                var overview = _tabs.SelectedItem == _overviewTab;
                _saveButton.IsVisible = overview;
                _saveButton.IsDefault = overview;
                StartStreams();
            }
        };

        _saveButton.Click += async (_, _) => await RenameAsync();
        _saveButton.IsDefault = true;
        _killButton.Click += async (_, _) => await KillAsync();
        _startStopButton.Click += async (_, _) =>
        {
            if (_details?.Info is { } info)
            {
                var stoppable = IsStoppable(info);
                await ActAsync(stoppable ? ids => ContainerService.StopAsync(ids) : ids => ContainerService.StartAsync(ids), stoppable ? T("gestoppt", "stopped") : T("gestartet", "started"));
            }
        };
        _restartButton.Click += async (_, _) => await ActAsync(ids => ContainerService.RestartAsync(ids), T("neu gestartet", "restarted"));
        _pauseButton.Click += async (_, _) =>
        {
            if (_details?.Info.State == ContainerState.Paused)
            {
                await ActAsync(ids => ContainerService.UnpauseAsync(ids), T("fortgesetzt", "resumed"));
            }
            else
            {
                await ActAsync(ids => ContainerService.PauseAsync(ids), T("pausiert", "paused"));
            }
        };
        _duplicateButton.Click += (_, _) =>
        {
            if (_details is { } details)
            {
                RunRequested?.Invoke(this, ContainerService.SpecOf(details));
            }
        };
        _templateButton.Click += (_, _) =>
        {
            if (_details is { } details && Ui.WindowOf(this) is MainWindow window)
            {
                window.ShowNewTemplate(ContainerService.SpecOf(details), details.Info.Name);
            }
        };
        var back = PageLayout.Back();
        back.Click += (_, _) => Closed?.Invoke(this, EventArgs.Empty);
        _deleteButton.Click += async (_, _) => await DeleteAsync();

        var actions = new ActionBar { Children = { _saveButton, _startStopButton, _killButton, _restartButton, _pauseButton, _duplicateButton, _templateButton, back, _deleteButton } };
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle, _state), _message, _tabs, actions);
        EngineEvents.Happened += (_, engineEvent) =>
        {
            if (engineEvent.Type == "container" && _id is { } id && (engineEvent.Id == id || engineEvent.Id.StartsWith(id, StringComparison.Ordinal))
                && engineEvent.Action is "start" or "die" or "pause" or "unpause" or "rename" or "restart" or "destroy")
            {
                Ui.Post(() => _ = LoadAsync(keepTab: true));
            }
        };
    }

    /// <summary>"Zurück" or the container was deleted.</summary>
    public event EventHandler? Closed;

    /// <summary>"Duplizieren": the run form with this container's spec.</summary>
    public event EventHandler<RunSpec>? RunRequested;

    public TabControl Tabs => _tabs;

    public InfoBar Message => _message;

    public TextBox NameBox => _name;

    public MatFacts Facts => _facts;

    public LogView Logs => _logPanel.View;

    public LogPanel LogPanel => _logPanel;

    public TerminalView Terminal => _terminal;

    public LogView Inspect => _inspect;

    /// <summary>The tab "Dateien".</summary>
    public FileBrowserView Files => _files;

    public Button SaveButton => _saveButton;

    public Button KillButton => _killButton;

    public Button DeleteButton => _deleteButton;

    /// <summary>The volumes and folders of the overview that open something (tests).</summary>
    public IReadOnlyList<Button> MountLinks => _mounts.Children.OfType<StackPanel>().SelectMany(line => line.Children.OfType<Button>()).ToList();

    public LineChart CpuChart => _cpu;

    public ContainerDetails? Details => _details;

    /// <summary>Whether a log or stats stream or a terminal is open or opening (tests).</summary>
    internal bool IsStreaming => _stream is not null || _opening is not null || _session is not null;

    /// <summary>Whether a terminal session is open (tests).</summary>
    internal bool HasTerminal => _session is not null;

    public void Load(string id)
    {
        Leave();
        _id = id;
        _details = null;
        _hostPaths = [];
        _title.Text = "Container";
        _subtitle.Text = "";
        _message.Hide();
        _logPanel.View.Clear();
        _terminal.Buffer.Feed("\u001b[2J\u001b[H");
        _tabs.SelectedItem = _overviewTab;
        _ = LoadAsync(keepTab: false);
    }

    /// <summary>Shows the container again (F5, back on the page); after <see cref="Suspend"/> the tab shown streams again.</summary>
    public void Refresh()
    {
        var resume = _suspended;
        _suspended = false;
        _ = LoadAsync(keepTab: !resume);
    }

    /// <summary>Shows a tab ("logs", "terminal" …).</summary>
    public void ShowTab(string tab) => _tabs.SelectedItem = tab switch
    {
        LogsTab => _logsTab,
        StatsTab => _statsTab,
        TerminalTab => _terminalTab,
        FilesTab => _filesTab,
        InspectTab => _inspectTab,
        _ => _overviewTab,
    };

    /// <summary>
    /// The view is left for good (back to the list, the run form, another container): the streams end, the terminal closes, and the container is
    /// forgotten, so events of the engine no longer reload it or open streams nobody sees.
    /// </summary>
    public void Leave()
    {
        StopStreams();
        _id = null;
        _suspended = false;
    }

    /// <summary>
    /// The window shows another page or went to the tray: the streams end and the terminal closes, but the container stays chosen; nothing streams
    /// again until <see cref="Refresh"/> (the page is shown again).
    /// </summary>
    public void Suspend()
    {
        StopStreams();
        _suspended = true;
    }

    private void StopStreams()
    {
        _stream?.Cancel();
        _stream = null;
        _opening?.Cancel();
        _opening = null;
        _files.Stop();
        _ = CloseTerminalAsync();
    }

    /// <summary>Running, restarting or paused: the button stops it (else it starts it).</summary>
    private static bool IsStoppable(ContainerInfo info) => info.IsRunning || info.State == ContainerState.Paused;

    private async Task LoadAsync(bool keepTab)
    {
        if (_id is not { } id)
        {
            return;
        }

        try
        {
            var details = await ContainerService.GetAsync(id);
            if (_id != id)
            {
                return;
            }

            // opened by its name (a volume's users, a link): from now on the full id, the one the events of the engine carry
            _id = details.Info.Id;
            var restart = _details is null || details.Info.State != _details.Info.State;
            _details = details;
            Show(details);
            if (restart || !keepTab)
            {
                StartStreams();
            }

            // the folders of this computer are checked in the background (a drive of the network that is gone waits for seconds): links then
            var hostPaths = await ContainerFileService.HostPathsAsync(details.Mounts);
            if (ReferenceEquals(_details, details))
            {
                _hostPaths = details.Mounts.Zip(hostPaths).Where(pair => pair.Second is not null).ToDictionary(pair => pair.First, pair => pair.Second!);
                ShowMounts(details);
            }
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Warning);
            _saveButton.IsEnabled = _startStopButton.IsEnabled = _killButton.IsEnabled = _restartButton.IsEnabled = _pauseButton.IsEnabled = _deleteButton.IsEnabled = false;
        }
    }

    private void Show(ContainerDetails details)
    {
        var info = details.Info;
        _title.Text = info.Name;
        _subtitle.Text = info.Stack.Length > 0 ? F("{0} · Stack {1}, Dienst {2}", "{0} · stack {1}, service {2}", info.Image, info.Stack, info.Service) : info.Image;
        var (word, token) = StatePill.Words(info);
        _state.Show(word, token);
        if (!_name.IsFocused)
        {
            _name.Text = info.Name;
        }

        var facts = new List<MatFact>
        {
            new("ID", info.ShortId, IsMono: true),
            new("Image", info.Image),
            new("Status", info.Status),
            new(T("Erstellt", "Created"), Ui.FormatDateTime(info.Created)),
        };
        if (details.StartedAt is { } started)
        {
            facts.Add(new MatFact(info.IsRunning ? T("Läuft seit", "Running since") : T("Zuletzt gestartet", "Last started"), Ui.FormatDateTime(started)));
        }

        if (!info.IsRunning && details.FinishedAt is { } finished)
        {
            facts.Add(new MatFact(T("Beendet", "Ended"), F("{0} (Code {1}{2})", "{0} (code {1}{2})", Ui.FormatDateTime(finished), details.ExitCode, details.OomKilled ? T(", Speicher voll", ", out of memory") : "")));
        }

        if (details.Error.Length > 0)
        {
            facts.Add(new MatFact(T("Fehler", "Error"), details.Error));
        }

        facts.Add(new MatFact(T("Befehl", "Command"), info.Command.Length > 0 ? info.Command : "–", IsMono: true));
        if (details.Entrypoint.Length > 0)
        {
            facts.Add(new MatFact(T("Einstiegspunkt", "Entrypoint"), details.Entrypoint, IsMono: true));
        }

        facts.Add(new MatFact(T("Neu starten", "Restart"), Texts.RestartOf(details.Restart) + (details.RestartCount > 0 ? F(" ({0}× bisher)", " ({0}× so far)", details.RestartCount) : "")));
        if (details.MemoryLimit > 0 || details.Cpus > 0)
        {
            facts.Add(new MatFact(T("Grenzen", "Limits"), string.Join(" · ", new[]
            {
                details.MemoryLimit > 0 ? F("{0} Speicher", "{0} memory", Ui.FormatSize(details.MemoryLimit)) : "",
                details.Cpus > 0 ? $"{details.Cpus:0.##} CPUs" : "",
            }.Where(part => part.Length > 0))));
        }

        _facts.Facts = facts;

        _ports.Children.Clear();
        var host = SettingsService.Get().BrowserHost;
        foreach (var port in info.Ports)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            line.Children.Add(new TextBlock { Text = port.HostPort > 0 ? $"{(port.HostIp is "" or "0.0.0.0" or "::" ? "" : port.HostIp + ":")}{port.HostPort} → {port.ContainerPort}/{port.Protocol}" : F("{0}/{1} (nicht veröffentlicht)", "{0}/{1} (not published)", port.ContainerPort, port.Protocol), FontFamily = MatTheme.MonoFont(), VerticalAlignment = VerticalAlignment.Center });
            if (port.Address(host) is { } address && info.IsRunning)
            {
                var open = new Button { Content = new IconLabel { Icon = "external", Text = address } }.Themed("MatButton.Link");
                open.Click += (_, _) => Ui.OpenExternal(address);
                line.Children.Add(open);
            }

            _ports.Children.Add(line);
        }

        if (info.Ports.Count == 0)
        {
            _ports.Children.Add(new TextBlock { Text = T("Keine Ports veröffentlicht.", "No ports published.") }.Themed("MatText.Muted"));
        }

        _networks.Children.Clear();
        foreach (var network in details.Networks)
        {
            _networks.Children.Add(new TextBlock { Text = network.IpAddress.Length > 0 ? $"{network.Name} · {network.IpAddress}" : network.Name });
        }

        ShowMounts(details);

        _environment.Children.Clear();
        foreach (var variable in details.Environment)
        {
            _environment.Children.Add(new SelectableTextBlock { Text = $"{variable.Name}={variable.Value}", FontFamily = MatTheme.MonoFont(), FontSize = MatTokens.Type.FsSm, TextWrapping = TextWrapping.Wrap });
        }

        _inspect.SetText(details.Json);
        var canChange = AccessGuard.CanChange;
        var stoppable = IsStoppable(info);
        _startStopButton.Content = new IconLabel { Icon = stoppable ? "stop" : "play", Text = stoppable ? T("Stoppen", "Stop") : T("Starten", "Start") };
        _pauseButton.Content = new IconLabel { Icon = info.State == ContainerState.Paused ? "play" : "pause", Text = info.State == ContainerState.Paused ? T("Fortsetzen", "Resume") : T("Pausieren", "Pause") };
        _saveButton.IsEnabled = _startStopButton.IsEnabled = _restartButton.IsEnabled = _deleteButton.IsEnabled = canChange;
        _killButton.IsEnabled = canChange && info.IsRunning;
        _pauseButton.IsEnabled = canChange && info.State is ContainerState.Running or ContainerState.Paused;
        _connectButton.IsEnabled = canChange && info.IsRunning;
        _name.IsEnabled = canChange;
    }

    private Control BuildOverview()
    {
        var nameField = FormFields.Field("Name", _name, nameof(RunSpec.Name), T("Ein neuer Name wird mit „Speichern“ übernommen.", "A new name takes effect with “Save”."));
        return new StackPanel
        {
            MaxWidth = 900,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 12, 0, 0),
            Spacing = 14,
            Children =
            {
                new StackPanel { MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Left, Children = { nameField } },
                _facts,
                Section("Ports", "external", _ports),
                Section(T("Netzwerke", "Networks"), "network", _networks),
                Section("Volumes", "hard-drive", _mounts),
                Section(T("Umgebungsvariablen", "Environment variables"), "list", _environment),
            },
        };
    }

    /// <summary>The mounts of the overview with the folders of this computer known so far (<see cref="_hostPaths"/>, checked in the background).</summary>
    private void ShowMounts(ContainerDetails details)
    {
        _mounts.Children.Clear();
        foreach (var mount in details.Mounts)
        {
            _mounts.Children.Add(MountLine(mount, _hostPaths.GetValueOrDefault(mount)));
        }

        if (details.Mounts.Count == 0)
        {
            _mounts.Children.Add(new TextBlock { Text = T("Keine Volumes.", "No volumes.") }.Themed("MatText.Muted"));
        }
    }

    /// <summary>
    /// A mount of the overview: a volume opens its page, a folder of this computer opens in Explorer or Finder (only when the engine is on this
    /// computer and the folder is there: <paramref name="hostPath"/>); anything else is text.
    /// </summary>
    private Control MountLine(ContainerMount mount, string? hostPath)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var target = new TextBlock { Text = $"→ {mount.Destination}{(mount.ReadOnly ? T(" (nur lesen)", " (read only)") : "")}", VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        if (mount.Type == "volume" && mount.Name.Length > 0)
        {
            var volume = new Button { Content = new IconLabel { Icon = "hard-drive", Text = $"Volume {VolumesPage.Short(mount.Name)}" }, Padding = new Thickness(0) }.Themed("MatButton.Link");
            AutomationProperties.SetName(volume, F("Volume {0} öffnen", "Open volume {0}", mount.Name));
            volume.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowVolumes(mount.Name);
            line.Children.Add(volume);
        }
        else if (hostPath is not null)
        {
            var folder = new Button { Content = new IconLabel { Icon = "folder-open", Text = hostPath }, Padding = new Thickness(0) }.Themed("MatButton.Link");
            ToolTip.SetTip(folder, OperatingSystem.IsMacOS() ? T("Im Finder zeigen", "Show in Finder") : OperatingSystem.IsLinux() ? T("Im Dateimanager zeigen", "Show in the file manager") : T("Im Explorer öffnen", "Open in Explorer"));
            AutomationProperties.SetName(folder, F("Ordner {0} öffnen", "Open folder {0}", hostPath));
            folder.Click += async (_, _) =>
            {
                try
                {
                    await ContainerFileService.OpenHostPathAsync(mount);
                }
                catch (BusinessException exception)
                {
                    _message.Show(exception.Message, InfoSeverity.Warning);
                }
            };
            line.Children.Add(folder);
        }
        else
        {
            line.Children.Add(new TextBlock { Text = mount.Type == "volume" ? "Volume" : mount.Source, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        }

        line.Children.Add(target);
        return line;
    }

    private static Border Section(string title, string icon, Control content)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 8) };
        header.Children.Add(new MatIcon { Icon = icon, Size = 15 }.Use(MatIcon.ForegroundProperty, "Mat.TextMuted"));
        header.Children.Add(new TextBlock { Text = title }.Themed("MatText.SectionTitle"));
        return new Border { Child = new StackPanel { Children = { header, content } } }.Themed("MatCard");
    }

    private Control BuildStats()
    {
        _statsNote.Themed("MatText.Muted");
        _memory.Format = value => Ui.FormatSize((long)value);
        _network.Format = value => Ui.FormatSize((long)value) + "/s";
        _disk.Format = value => Ui.FormatSize((long)value) + "/s";
        _cpu.Format = value => value.ToString("0.0", MatLanguage.Culture) + " %";
        var grid = new TilePanel { MinTileWidth = 380, Spacing = 14 };
        foreach (var chart in new[] { _cpu, _memory, _network, _disk })
        {
            grid.Children.Add(new Border { Child = chart, Padding = new Thickness(14, 12) }.Themed("MatCard"));
        }

        return new StackPanel { Margin = new Thickness(0, 12, 0, 0), Spacing = 12, Children = { _statsNote, grid } };
    }

    private Control BuildTerminal()
    {
        AutomationProperties.SetName(_terminalCommand, T("Befehl", "Command"));
        _terminalCommand.KeyDown += async (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter)
            {
                e.Handled = true;
                await OpenTerminalAsync();
            }
        };
        _connectButton.Click += async (_, _) => await OpenTerminalAsync();
        _disconnectButton.Click += async (_, _) => await CloseTerminalAsync();
        _disconnectButton.IsEnabled = false;
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 12, 0, 10), Children = { _terminalCommand, _connectButton, _disconnectButton } };
        var frame = new Border { Child = _terminal, Padding = new Thickness(8), ClipToBounds = true }.Themed("MatCard");
        _terminal.Input += bytes =>
        {
            if (_session is { } session)
            {
                _ = WriteAsync(session, bytes);
            }
        };
        _terminal.GridChanged += (columns, rows) =>
        {
            if (_session is { } session)
            {
                _ = ResizeAsync(session, columns, rows);
            }
        };
        var dock = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        dock.Children.Add(bar);
        dock.Children.Add(frame);
        return dock;
    }

    /// <summary>Streams what the tab shown needs: the log (follows a running container), the stats (of a running one).</summary>
    private void StartStreams()
    {
        _stream?.Cancel();
        _stream = null;
        if (_id is not { } id || _details is not { } details || _suspended)
        {
            return;
        }

        var stream = _stream = new CancellationTokenSource();
        if (_tabs.SelectedItem == _logsTab)
        {
            _logPanel.Restart();
            _ = StreamLogsAsync(id, details.Info.IsRunning, stream.Token);
        }
        else if (_tabs.SelectedItem == _statsTab)
        {
            foreach (var chart in new[] { _cpu, _memory, _network, _disk })
            {
                chart.Clear();
            }

            _lastStats = null;
            _statsNote.Text = details.Info.IsRunning
                ? T("Werte der letzten Minute, jede Sekunde neu.", "Values of the last minute, new every second.")
                : T("Der Container läuft nicht – Statistiken gibt es nur von laufenden Containern.", "The container is not running – there are stats only for running containers.");
            if (details.Info.IsRunning)
            {
                _ = StreamStatsAsync(id, stream.Token);
            }
        }
        else if (_tabs.SelectedItem == _terminalTab && _session is null && details.Info.IsRunning && AccessGuard.CanChange)
        {
            _ = OpenTerminalAsync();
        }
        else if (_tabs.SelectedItem == _filesTab)
        {
            if (details.Info.IsRunning)
            {
                _files.Load(new ContainerFileSource(id));
            }
            else
            {
                _files.ShowUnavailable(ContainerFileService.NotRunningMessage);
            }
        }
    }

    private async Task StreamLogsAsync(string id, bool follow, CancellationToken cancellationToken)
    {
        try
        {
            await ContainerService.ReadLogsAsync(id, follow, lines => Dispatcher.UIThread.Post(() =>
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    _logPanel.View.Append(lines);
                }
            }), cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (BusinessException exception) when (!cancellationToken.IsCancellationRequested)
        {
            Ui.Post(() => _message.Show(exception.Message, InfoSeverity.Warning));
        }
    }

    private async Task StreamStatsAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            await ContainerService.WatchStatsAsync(id, stats => Dispatcher.UIThread.Post(() =>
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    AddStats(stats);
                }
            }), cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (BusinessException exception) when (!cancellationToken.IsCancellationRequested)
        {
            Ui.Post(() => _statsNote.Text = exception.Message);
        }
    }

    /// <summary>Ends the streams and empties the charts (the pictures fill them with a minute of their own).</summary>
    internal void ClearStats()
    {
        _stream?.Cancel();
        _stream = null;
        foreach (var chart in new[] { _cpu, _memory, _network, _disk })
        {
            chart.Clear();
        }

        _lastStats = null;
    }

    /// <summary>A measurement into the charts (network and disk as rates since the last one).</summary>
    internal void AddStats(ContainerStats stats)
    {
        _cpu.Add(stats.CpuPercent);
        _memory.Minimum = Math.Max(1, stats.MemoryLimit > 0 ? Math.Min(stats.MemoryLimit, stats.MemoryUsage * 2) : stats.MemoryUsage);
        _memory.Add(stats.MemoryUsage);
        if (_lastStats is { } last)
        {
            var seconds = Math.Max(0.5, (stats.Read - last.Read).TotalSeconds);
            _network.Add(Math.Max(0, stats.NetworkReceived + stats.NetworkSent - last.NetworkReceived - last.NetworkSent) / seconds);
            _disk.Add(Math.Max(0, stats.BlockRead + stats.BlockWritten - last.BlockRead - last.BlockWritten) / seconds);
        }

        _lastStats = stats;
        _statsNote.Text = F("{0} Prozesse · {1} von {2} Speicher ({3:0.#} %) · Netzwerk gesamt ↓ {4} ↑ {5}",
            "{0} processes · {1} of {2} memory ({3:0.#} %) · network total ↓ {4} ↑ {5}",
            stats.Processes, Ui.FormatSize(stats.MemoryUsage), Ui.FormatSize(stats.MemoryLimit), stats.MemoryPercent, Ui.FormatSize(stats.NetworkReceived), Ui.FormatSize(stats.NetworkSent));
    }

    /// <summary>
    /// Opens a shell – one at a time: while one is opening, nothing else opens. A session that arrives after the view was left, suspended or
    /// switched to another container is closed at once instead of being shown.
    /// </summary>
    private async Task OpenTerminalAsync()
    {
        if (_id is not { } id || _suspended || _session is not null || _opening is not null)
        {
            return;
        }

        var opening = _opening = new CancellationTokenSource();
        _connectButton.IsEnabled = false;
        _terminal.Buffer.Feed("\u001b[2J\u001b[H");
        try
        {
            var session = await ContainerService.OpenTerminalAsync(id, _terminalCommand.Text ?? "", Math.Max(20, _terminal.Columns), Math.Max(5, _terminal.Rows), opening.Token);
            if (_opening != opening || _id != id || _suspended)
            {
                await session.DisposeAsync();
                return;
            }

            _session = session;
            _disconnectButton.IsEnabled = true;
            _terminal.Focus();
            _ = PumpAsync(session);
        }
        catch (OperationCanceledException)
        {
        }
        catch (BusinessException exception) when (_opening == opening)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
        catch (BusinessException)
        {
            // the view was left meanwhile: nobody waits for this terminal
        }
        finally
        {
            if (_opening == opening)
            {
                _opening = null;
                _connectButton.IsEnabled = _session is null && _details?.Info.IsRunning == true && AccessGuard.CanChange;
            }

            opening.Dispose();
        }
    }

    /// <summary>What the program in the container prints goes to the terminal until it ends.</summary>
    private async Task PumpAsync(ContainerTerminal session)
    {
        var buffer = new byte[16384];
        try
        {
            int read;
            while ((read = await session.Stream.ReadAsync(buffer)) > 0)
            {
                _terminal.Receive(buffer[..read]);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }

        Ui.Post(() =>
        {
            if (_session == session)
            {
                _session = null;
                _terminal.Receive(Encoding.UTF8.GetBytes(T("\r\n\u001b[2m[Verbindung beendet]\u001b[0m\r\n", "\r\n\u001b[2m[Connection closed]\u001b[0m\r\n")));
                _disconnectButton.IsEnabled = false;
                _connectButton.IsEnabled = _details?.Info.IsRunning == true && AccessGuard.CanChange;
            }
        });
        await session.DisposeAsync();
    }

    private static async Task WriteAsync(ContainerTerminal session, byte[] bytes)
    {
        try
        {
            await session.Stream.WriteAsync(bytes);
            await session.Stream.FlushAsync();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
        }
    }

    private static async Task ResizeAsync(ContainerTerminal session, int columns, int rows)
    {
        try
        {
            await ContainerService.ResizeTerminalAsync(session, columns, rows);
        }
        catch (BusinessException)
        {
        }
    }

    private async Task CloseTerminalAsync()
    {
        if (_session is not { } session)
        {
            return;
        }

        _session = null;
        await session.DisposeAsync();
        _disconnectButton.IsEnabled = false;
        _connectButton.IsEnabled = _details?.Info.IsRunning == true && AccessGuard.CanChange;
    }

    private async Task RenameAsync()
    {
        if (_details is not { } details)
        {
            return;
        }

        var name = (_name.Text ?? "").Trim();
        FormErrors.ShowError(this, null, "");
        if (name == details.Info.Name)
        {
            _message.Show(T("Nichts geändert.", "Nothing changed."), InfoSeverity.Info);
            return;
        }

        try
        {
            await ContainerService.RenameAsync(details.Info.Id, name);
            _message.Show(F("Der Container heißt jetzt „{0}“.", "The container is now called “{0}”.", name), InfoSeverity.Success);
            await LoadAsync(keepTab: true);
        }
        catch (BusinessException exception)
        {
            PageLayout.ShowError(this, _tabs, _message, exception);
        }
    }

    private async Task ActAsync(Func<IReadOnlyList<string>, Task> action, string done)
    {
        if (_details is not { } details)
        {
            return;
        }

        try
        {
            await action([details.Info.Id]);
            _message.Show(F("„{0}“ wurde {1}.", "“{0}” was {1}.", details.Info.Name, done), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync(keepTab: true);
    }

    /// <summary>"Beenden erzwingen": docker kill (SIGKILL) for a container that does not react to "Stoppen".</summary>
    private async Task KillAsync()
    {
        if (_details is not { } details || !details.Info.IsRunning)
        {
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Beenden erzwingen?", "Kill?"), ContainersPage.KillQuestion(ContainersPage.Quoted(details.Info.Name), 1), T("Beenden erzwingen", "Kill"), isDestructive: true, icon: "power"))
        {
            return;
        }

        await ActAsync(ids => ContainerService.KillAsync(ids), T("beendet", "killed"));
    }

    private async Task DeleteAsync()
    {
        if (_details is not { } details)
        {
            return;
        }

        var (confirmed, withVolumes) = await ConfirmDialog.AskWithOptionAsync(Ui.WindowOf(this), T("Container löschen?", "Delete container?"),
            F("„{0}“ wird gelöscht{1}. Volumes mit Namen bleiben erhalten, ebenso das Image.", "“{0}” will be deleted{1}. Volumes with a name are kept, and so is the image.",
                details.Info.Name, details.Info.IsRunning ? T(" – er wird vorher gestoppt", " – it is stopped first") : ""),
            T("Löschen", "Delete"), ContainersPage.AnonymousVolumesOption, isDestructive: true);
        if (!confirmed)
        {
            return;
        }

        try
        {
            StopStreams();
            await ContainerService.RemoveAsync([details.Info.Id], removeVolumes: withVolumes);
            Leave();
            Closed?.Invoke(this, EventArgs.Empty);
        }
        catch (BusinessException exception)
        {
            // the container is still there: its tab streams again
            _message.Show(exception.Message, InfoSeverity.Error);
            StartStreams();
        }
    }
}
