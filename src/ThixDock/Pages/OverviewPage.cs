using Avalonia;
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
/// "Übersicht": the engine shown (its state, version, system, CPUs and memory), tiles with the containers, images, volumes, networks and stacks,
/// what Docker keeps on disk (a bar by kind, what could go) with the clean-up, and what happened in the engine lately. Without an engine it says
/// how to get one (the ThixDock engine, another engine).
/// </summary>
public sealed class OverviewPage : UserControl, IEnginePage
{
    private readonly InfoBar _message = new();
    private readonly TextBlock _engineName = new() { FontWeight = FontWeight.SemiBold, FontSize = 18 };
    private readonly StatePill _engineState = new();
    private readonly MatFacts _engineFacts = new();
    private readonly Button _setUpButton = PageLayout.Primary("server", T("Engine einrichten …", "Set up an engine …"));
    private readonly StatTile _containers = new("box", T("Container", "Containers"));
    private readonly StatTile _images = new("layers", "Images");
    private readonly StatTile _volumes = new("hard-drive", "Volumes");
    private readonly StatTile _networks = new("network", T("Netzwerke", "Networks"));
    private readonly StatTile _stacks = new("grid", "Stacks");
    private readonly SegmentedBar _disk = new() { ColorIndex = 0 };
    private readonly TextBlock _diskText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox _cleanContainers = FormFields.Check(T("Gestoppte Container", "Stopped containers"));
    private readonly CheckBox _cleanImages = FormFields.Check(T("Images ohne Tag", "Images without a tag"));
    private readonly CheckBox _cleanAllImages = FormFields.Check(T("Alle Images, die kein Container nutzt", "All images no container uses"));
    private readonly CheckBox _cleanNetworks = FormFields.Check(T("Ungenutzte Netzwerke", "Unused networks"));
    private readonly CheckBox _cleanCache = FormFields.Check(T("Build-Cache", "Build cache"));
    private readonly CheckBox _cleanVolumes = FormFields.Check(T("Ungenutzte Volumes (ihre Daten sind dann weg)", "Unused volumes (their data is gone then)"));
    private readonly Button _cleanButton = PageLayout.Button("broom", T("Aufräumen …", "Clean up …"));
    private readonly StackPanel _events = new() { Spacing = 6 };
    private readonly List<EngineEvent> _recent = [];
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private readonly Control _content;
    private CancellationTokenSource? _loading;

    /// <summary>The last measurement of the disk usage (system/df: seconds on a big engine), for which engine and when it began.</summary>
    private Task<DiskUsage>? _diskMeasurement;
    private string? _diskEngine;
    private DateTime _diskStarted;

    /// <summary>A measurement serves the loads of this long; a clean-up or F5 measures again.</summary>
    private static readonly TimeSpan DiskMeasurementLifetime = TimeSpan.FromMinutes(1);

    public OverviewPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _cleanContainers.IsChecked = _cleanImages.IsChecked = _cleanNetworks.IsChecked = _cleanCache.IsChecked = true;
        _setUpButton.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowEngines();
        _cleanButton.Click += async (_, _) => await CleanUpAsync();
        _content = Build();
        Content = new ScrollViewer { Content = _content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        _refreshTimer.Tick += async (_, _) =>
        {
            _refreshTimer.Stop();
            await LoadAsync();
        };
        EngineEvents.Happened += (_, engineEvent) => Ui.Post(() =>
        {
            _recent.Insert(0, engineEvent);
            if (_recent.Count > 12)
            {
                _recent.RemoveAt(_recent.Count - 1);
            }

            ShowEvents();
            if (IsVisible)
            {
                _refreshTimer.Stop();
                _refreshTimer.Start();
            }
        });
        EngineService.StatusChanged += (_, _) => Ui.Post(() => _ = LoadAsync());
    }

    public InfoBar Message => _message;

    public StatTile ContainersTile => _containers;

    public StatTile ImagesTile => _images;

    public SegmentedBar Disk => _disk;

    public void Refresh() => _ = LoadAsync(measureDiskAgain: true);

    /// <summary>
    /// The engine and its numbers first, then what it keeps on disk – the tiles never wait for the measurement. Events of the engine load
    /// again (container started, image pulled …); they reuse the disk measurement of the last minute, a measurement still running is
    /// awaited rather than started a second time (a newer load never cancels it).
    /// </summary>
    public async Task LoadAsync(bool measureDiskAgain = false)
    {
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        var status = EngineService.Status;
        var target = status.Target ?? EngineService.Current;
        _engineName.Text = target?.Name ?? T("Keine Engine", "No engine");
        _setUpButton.IsVisible = target is null || status.State is EngineState.NotSetUp or EngineState.Stopped or EngineState.Unreachable;
        _setUpButton.Content = new IconLabel
        {
            Icon = "server",
            Text = status.State == EngineState.Stopped ? T("Engine starten …", "Start the engine …")
                : status.State == EngineState.Unreachable || !ThixEngineService.IsSupported ? "Engines …" : T("Engine einrichten …", "Set up an engine …"),
        };
        try
        {
            var overview = await SystemService.GetOverviewAsync(loading.Token);
            if (loading.IsCancellationRequested)
            {
                return;
            }

            _message.Hide();
            Show(overview, target);
            var measurement = MeasureDisk(target?.Key, measureDiskAgain);
            if (!measurement.IsCompleted)
            {
                ShowDiskMeasuring();
            }

            DiskUsage disk;
            try
            {
                disk = await measurement.WaitAsync(loading.Token);
            }
            catch (BusinessException exception)
            {
                // the numbers stand, only the disk usage is missing
                ShowDiskMissing(exception.Message);
                return;
            }

            if (!loading.IsCancellationRequested)
            {
                ShowDisk(disk);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (BusinessException exception)
        {
            _engineState.Show(status.State == EngineState.Connecting ? T("Verbinde …", "Connecting …") : T("Nicht verfügbar", "Not available"), status.State == EngineState.Connecting ? "Mat.Warning" : "Mat.Danger");
            _engineFacts.Facts = [new MatFact("Status", status.Message)];
            _message.Show(status.State is EngineState.NotSetUp or EngineState.Stopped ? status.Message : exception.Message, InfoSeverity.Warning);
            foreach (var tile in new[] { _containers, _images, _volumes, _networks, _stacks })
            {
                tile.Value = "–";
                tile.Detail = "";
            }

            _disk.Segments = [];
            _diskText.Text = "";
            _cleanButton.IsEnabled = false;
        }
    }

    private void Show(EngineOverview overview, EngineTarget? target)
    {
        var info = overview.Info;
        _engineState.Show(T("Läuft", "Running"), "Mat.Success");
        var facts = new List<MatFact>
        {
            new("Docker", $"{info.ServerVersion} (API {info.ApiVersion})"),
            new("System", $"{info.OperatingSystem} · {info.Architecture}"),
            new(T("Ressourcen", "Resources"), F("{0} CPUs · {1} Arbeitsspeicher", "{0} CPUs · {1} memory", info.Cpus, Ui.FormatSize(info.Memory))),
        };
        if (target is not null)
        {
            facts.Add(new MatFact(T("Verbunden über", "Connected through"), target.Endpoint.Text, IsMono: true));
        }

        if (target?.IsReadOnly == true || AccessPolicy.AreEnginesReadOnly)
        {
            facts.Add(new MatFact(T("Zugriff", "Access"), T("Nur ansehen", "Read only")));
        }

        _engineFacts.Facts = facts;

        var running = overview.Containers.Count(container => container.IsRunning);
        var failed = overview.Containers.Count(container => StatePill.Words(container).Token == "Mat.Danger");
        _containers.Value = Ui.FormatCount(overview.Containers.Count);
        _containers.SetDetail(failed > 0 ? F("{0} laufen · {1} mit Fehler", "{0} running · {1} with errors", running, failed) : F("{0} laufen", "{0} running", running),
            failed > 0 ? "alert" : running > 0 ? "check-circle" : null,
            failed > 0 ? "Mat.DangerText" : "Mat.SuccessText");
        _images.Value = Ui.FormatCount(overview.Images);
        _volumes.Value = Ui.FormatCount(overview.Volumes);
        _networks.Value = Ui.FormatCount(overview.Networks);
        _networks.Detail = T("mit bridge, host und none", "with bridge, host and none");
        _stacks.Value = Ui.FormatCount(Math.Max(overview.Stacks.Count, StackService.List().Count));
        _stacks.Detail = overview.Stacks.Count > 0 ? string.Join(", ", overview.Stacks.Take(3)) : T("Compose-Projekte", "Compose projects");

        _cleanButton.IsEnabled = AccessGuard.CanChange;
        ShowEvents();
    }

    /// <summary>The measurement of the disk usage for this engine: the running one, the one of the last minute, or a new one.</summary>
    private Task<DiskUsage> MeasureDisk(string? engine, bool again)
    {
        var sameEngine = _diskMeasurement is not null && _diskEngine == engine;
        if (sameEngine && !_diskMeasurement!.IsCompleted)
        {
            return _diskMeasurement;
        }

        if (sameEngine && !again && _diskMeasurement!.IsCompletedSuccessfully && DateTime.UtcNow - _diskStarted < DiskMeasurementLifetime)
        {
            return _diskMeasurement;
        }

        _diskEngine = engine;
        _diskStarted = DateTime.UtcNow;

        // no cancellation: a measurement runs to its end and serves the next load
        return _diskMeasurement = SystemService.GetDiskUsageAsync();
    }

    private void ShowDiskMeasuring()
    {
        _images.Detail = _volumes.Detail = T("Größe wird gemessen …", "Measuring size …");
        _disk.Segments = [];
        _diskText.Text = T("Docker misst gerade, was es auf der Festplatte belegt – bei vielen Images und Volumes dauert das einige Sekunden.",
            "Docker is measuring what it takes up on the disk – with many images and volumes that takes a few seconds.");
    }

    private void ShowDiskMissing(string message)
    {
        _images.Detail = _volumes.Detail = "";
        _disk.Segments = [];
        _diskText.Text = message;
    }

    private void ShowDisk(DiskUsage disk)
    {
        _images.Detail = Ui.FormatSize(disk.Images);
        _volumes.Detail = Ui.FormatSize(disk.Volumes);
        _disk.Segments =
        [
            new BarSegment("Images", disk.Images, Ui.FormatSize(disk.Images),
                F("Images: {0}, davon {1} ungenutzt", "Images: {0}, {1} of it unused", Ui.FormatSize(disk.Images), Ui.FormatSize(disk.ImagesReclaimable))),
            new BarSegment(T("Container", "Containers"), disk.Containers, Ui.FormatSize(disk.Containers), F("Container: {0}", "Containers: {0}", Ui.FormatSize(disk.Containers))),
            new BarSegment("Volumes", disk.Volumes, Ui.FormatSize(disk.Volumes),
                F("Volumes: {0}, davon {1} ungenutzt", "Volumes: {0}, {1} of it unused", Ui.FormatSize(disk.Volumes), Ui.FormatSize(disk.VolumesReclaimable))),
            new BarSegment(T("Build-Cache", "Build cache"), disk.BuildCache, Ui.FormatSize(disk.BuildCache), F("Build-Cache: {0}", "Build cache: {0}", Ui.FormatSize(disk.BuildCache))),
        ];
        _diskText.Text = F("Docker belegt {0}; {1} davon nutzt gerade nichts und ließe sich freigeben.", "Docker takes up {0}; {1} of it is not in use right now and could be freed.",
            Ui.FormatSize(disk.Total), Ui.FormatSize(disk.Reclaimable));
    }

    private void ShowEvents()
    {
        _events.Children.Clear();
        if (_recent.Count == 0)
        {
            _events.Children.Add(new TextBlock { Text = T("Seit dem Start ist in der Engine nichts passiert.", "Nothing has happened in the engine since the start.") }.Themed("MatText.Muted"));
            return;
        }

        foreach (var engineEvent in _recent)
        {
            // the time of the culture: "14:32:00", in English maybe "2:32:00 PM" (wider)
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions(IsGerman ? "70,*" : "90,*") };
            line.Children.Add(new TextBlock { Text = engineEvent.Time.ToLocalTime().ToString("T", MatLanguage.Culture) }.Themed("MatText.Muted"));
            var text = new TextBlock { Text = Describe(engineEvent), TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(text, 1);
            line.Children.Add(text);
            _events.Children.Add(line);
        }
    }

    /// <summary>An event in German words ("Container „web“ gestartet").</summary>
    internal static string Describe(EngineEvent engineEvent)
    {
        var kind = engineEvent.Type switch
        {
            "container" => "Container",
            "image" => "Image",
            "volume" => "Volume",
            "network" => T("Netzwerk", "Network"),
            _ => engineEvent.Type,
        };
        var name = engineEvent.Name.Length > 0 ? engineEvent.Name : engineEvent.Id.Length > 12 ? engineEvent.Id[..12] : engineEvent.Id;
        var action = engineEvent.Action.Split(':')[0] switch
        {
            "start" => T("gestartet", "started"),
            "stop" => T("gestoppt", "stopped"),
            "die" => engineEvent.Attributes.TryGetValue("exitCode", out var code) && code != "0" ? F("beendet (Code {0})", "ended (code {0})", code) : T("beendet", "ended"),
            "kill" => T("abgebrochen", "killed"),
            "restart" => T("neu gestartet", "restarted"),
            "pause" => T("pausiert", "paused"),
            "unpause" => T("fortgesetzt", "resumed"),
            "create" => T("angelegt", "created"),
            "destroy" or "delete" => T("gelöscht", "deleted"),
            "rename" => T("umbenannt", "renamed"),
            "pull" => T("gezogen", "pulled"),
            "push" => T("hochgeladen", "pushed"),
            "tag" => T("getaggt", "tagged"),
            "untag" => T("Tag entfernt", "tag removed"),
            "connect" => T("verbunden", "connected"),
            "disconnect" => T("getrennt", "disconnected"),
            "health_status" => T("Gesundheit geprüft", "health checked"),
            _ => engineEvent.Action,
        };
        return F("{0} „{1}“ {2}", "{0} “{1}” {2}", kind, name, action);
    }

    private Control Build()
    {
        var engineCard = new Border
        {
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Children = { new MatIcon { Icon = "server", Size = 20 }.Use(MatIcon.ForegroundProperty, "Mat.AccentText"), _engineName, _engineState } },
                    _engineFacts,
                    _setUpButton,
                },
            },
        }.Themed("MatCard");
        _setUpButton.HorizontalAlignment = HorizontalAlignment.Left;

        var tiles = new TilePanel { MinTileWidth = 170, Spacing = 12 };
        foreach (var (tile, show) in new (StatTile, Action<MainWindow>)[]
                 {
                     (_containers, window => window.ShowContainers()), (_images, window => window.ShowImages()), (_volumes, window => window.ShowVolumes()),
                     (_networks, window => window.ShowNetworks()), (_stacks, window => window.ShowStacks()),
                 })
        {
            var button = new Button { Content = tile, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch }.Themed("MatButton.Ghost");
            Avalonia.Automation.AutomationProperties.SetName(button, tile.Label);
            button.Click += (_, _) =>
            {
                if (Ui.WindowOf(this) is MainWindow window)
                {
                    show(window);
                }
            };
            tiles.Children.Add(button);
        }

        _diskText.Themed("MatText.Muted");
        var cleanOptions = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var check in new[] { _cleanContainers, _cleanImages, _cleanAllImages, _cleanNetworks, _cleanCache, _cleanVolumes })
        {
            check.Margin = new Thickness(0, 0, 18, 6);
            cleanOptions.Children.Add(check);
        }

        var diskCard = new Border
        {
            Child = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = T("Speicherplatz", "Disk space") }.Themed("MatText.SectionTitle"),
                    _diskText,
                    _disk,
                    cleanOptions,
                    new ActionBar { Children = { _cleanButton } },
                },
            },
        }.Themed("MatCard");

        var eventsCard = new Border
        {
            Child = new StackPanel { Spacing = 10, Children = { new TextBlock { Text = T("Zuletzt in der Engine", "Recently in the engine") }.Themed("MatText.SectionTitle"), _events } },
        }.Themed("MatCard");

        var run = PageLayout.Primary("plus", T("Container ausführen", "Run a container"));
        run.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowRunForm();
        var pull = PageLayout.Button("download", T("Image ziehen …", "Pull an image …"));
        pull.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowPullForm();

        ShowEvents();
        return new StackPanel
        {
            Margin = PageLayout.PageMargin,
            Spacing = 16,
            MaxWidth = 1100,
            HorizontalAlignment = HorizontalAlignment.Left,
            Children =
            {
                new TextBlock { Text = T("Übersicht", "Overview") }.Themed("MatText.PageTitle"),
                _message,
                engineCard,
                tiles,
                diskCard,
                eventsCard,
                new ActionBar { Children = { run, pull } },
            },
        };
    }

    private async Task CleanUpAsync()
    {
        var options = new CleanupOptions(
            _cleanContainers.IsChecked == true,
            _cleanImages.IsChecked == true || _cleanAllImages.IsChecked == true,
            _cleanAllImages.IsChecked == true,
            _cleanNetworks.IsChecked == true,
            _cleanCache.IsChecked == true,
            _cleanVolumes.IsChecked == true);
        var kinds = new[]
        {
            options.Containers ? T("gestoppte Container", "stopped containers") : null,
            options.AllUnusedImages ? T("alle ungenutzten Images", "all unused images") : options.Images ? T("Images ohne Tag", "images without a tag") : null,
            options.Networks ? T("ungenutzte Netzwerke", "unused networks") : null,
            options.BuildCache ? T("den Build-Cache", "the build cache") : null,
            options.Volumes ? T("ungenutzte Volumes mit ihren Daten", "unused volumes with their data") : null,
        }.OfType<string>().ToList();
        if (kinds.Count == 0)
        {
            _message.Show(T("Bitte mindestens eine Art wählen.", "Please choose at least one kind."), InfoSeverity.Info);
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Aufräumen?", "Clean up?"),
                F("ThixDock entfernt {0}. Das lässt sich nicht rückgängig machen.", "ThixDock removes {0}. This cannot be undone.", string.Join(", ", kinds)), T("Aufräumen", "Clean up"),
                isDestructive: true))
        {
            return;
        }

        _cleanButton.IsEnabled = false;
        try
        {
            var result = await SystemService.CleanUpAsync(options);
            await LoadAsync(measureDiskAgain: true);
            _message.Show(F("Aufgeräumt: {0} Container, {1} Images, {2} Netzwerke, {3} Volumes – {4} frei.", "Cleaned up: {0} containers, {1} images, {2} networks, {3} volumes – {4} freed.",
                    result.Containers, result.Images, result.Networks, result.Volumes, Ui.FormatSize(result.SpaceReclaimed)),
                InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }
}
