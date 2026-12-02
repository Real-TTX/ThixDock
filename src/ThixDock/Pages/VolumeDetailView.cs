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
/// The page of one volume (UI rule: one page per item): a new one (<see cref="LoadNew"/>, in VolumeDetailView.New.cs) or an existing one – a
/// volume cannot be changed, so it shows its facts: the header with its state, the tabs Übersicht (name, driver, mount point, created, size,
/// stack, options, labels and the containers that use it, as links), Daten (its files: browse, open, download) and Inspect (Docker's JSON); the
/// buttons "In neuem Container nutzen", Exportieren …, Importieren …, Klonen …, Leeren …, Zurück … Löschen (a new one: Anlegen, Zurück).
/// </summary>
public sealed partial class VolumeDetailView : UserControl
{
    public const string DataTab = "data";

    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly StatePill _state = new();
    private readonly InfoBar _message = new();
    private readonly TabControl _tabs = new();
    private readonly TabItem _overviewTab;
    private readonly TabItem _dataTab;
    private readonly MatFacts _facts = new();
    private readonly StackPanel _users = new() { Spacing = 4 };
    private readonly FileBrowserView _data = new(withChanges: false);
    private readonly LogView _inspect = new("Inspect");
    private readonly Button _runButton = PageLayout.Primary("play", "In neuem Container nutzen");
    private readonly Button _exportButton = PageLayout.Button("download", "Exportieren …");
    private readonly Button _importButton = PageLayout.Button("upload", "Importieren …");
    private readonly Button _cloneButton = PageLayout.Button("copy", "Klonen …");
    private readonly Button _emptyButton = PageLayout.Button("broom", "Leeren …");
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private VolumeDetails? _details;
    private string? _name;

    public VolumeDetailView()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _overviewTab = PageLayout.Tab("Übersicht", BuildOverview());
        _dataTab = PageLayout.Tab("Daten", _data, scroll: false);
        _tabs.ItemsSource = new[]
        {
            _overviewTab,
            _dataTab,
            PageLayout.Tab("Inspect", _inspect.With(view => view.Margin = new Thickness(0, 12, 0, 0)), scroll: false),
        };
        _tabs.SelectionChanged += (_, e) =>
        {
            if (e.Source == _tabs)
            {
                LoadData();
            }
        };

        ToolTip.SetTip(_runButton, "Startet alpine mit einer Shell; das Volume liegt dort unter /data.");
        ToolTip.SetTip(_exportButton, "Speichert alles im Volume als .tar.gz auf diesem Computer.");
        ToolTip.SetTip(_importButton, "Packt ein tar- oder tar.gz-Archiv in das Volume aus.");
        ToolTip.SetTip(_cloneButton, "Legt ein neues Volume mit einer Kopie der Daten an.");
        ToolTip.SetTip(_emptyButton, "Löscht alles im Volume; das Volume bleibt.");
        _runButton.Click += (_, _) =>
        {
            if (_details is { } details && Ui.WindowOf(this) is MainWindow window)
            {
                window.ShowRunForm(RunSpecFor(details.Volume.Name));
            }
        };
        _exportButton.Click += async (_, _) => await ExportAsync();
        _importButton.Click += async (_, _) => await ImportAsync();
        _cloneButton.Click += async (_, _) => await CloneAsync();
        _emptyButton.Click += async (_, _) => await EmptyAsync();
        var back = PageLayout.Back();
        back.Click += (_, _) => Closed?.Invoke(this, EventArgs.Empty);
        _deleteButton.Click += async (_, _) => await DeleteAsync();
        var actions = new ActionBar { Children = { _createButton, _runButton, _exportButton, _importButton, _cloneButton, _emptyButton, back, _deleteButton } };
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle, _state), _message, _tabs, actions);

        _refreshTimer.Tick += (_, _) =>
        {
            _refreshTimer.Stop();
            _ = LoadAsync();
        };
        EngineEvents.Happened += (_, engineEvent) =>
        {
            if (engineEvent.Type is "volume" or "container")
            {
                // the helpers of an action on the volume shown come and go: no reload for each of them
                Ui.Post(() =>
                {
                    if (!IsBusyHere)
                    {
                        ScheduleRefresh();
                    }
                });
            }
        };
        BuildNewVolume();
    }

    /// <summary>"Zurück" or the volume was deleted.</summary>
    public event EventHandler? Closed;

    public TabControl Tabs => _tabs;

    public InfoBar Message => _message;

    public MatFacts Facts => _facts;

    public LogView Inspect => _inspect;

    /// <summary>The tab "Daten".</summary>
    public FileBrowserView Data => _data;

    public Button RunButton => _runButton;

    public Button ExportButton => _exportButton;

    public Button ImportButton => _importButton;

    public Button CloneButton => _cloneButton;

    public Button EmptyButton => _emptyButton;

    public Button DeleteButton => _deleteButton;

    /// <summary>The links to the containers that use the volume (tests).</summary>
    public IReadOnlyList<Button> UserLinks => _users.Children.OfType<Button>().ToList();

    public VolumeDetails? Details => _details;

    /// <summary>Whether an export, import, clone or empty runs – for any volume (tests).</summary>
    internal bool IsBusy => _running.Count > 0;

    /// <summary>Whether an action runs for the volume the page shows (its buttons wait).</summary>
    private bool IsBusyHere => _name is { } name && _running.Contains(name);

    /// <summary>Whether the page still shows <paramref name="volume"/> (an action that ends speaks only to its own volume's page).</summary>
    private bool StillShowing(string volume) => !_isNew && _name == volume;

    public void Load(string name)
    {
        _name = name;
        _details = null;
        _title.Text = VolumesPage.Short(name);
        _subtitle.Text = "Volume";
        _state.IsVisible = false;
        _message.Hide();
        _inspect.Clear();
        _facts.Facts = [];
        _users.Children.Clear();
        ShowMode(isNew: false);
        _tabs.SelectedIndex = 0;
        _ = LoadAsync();
    }

    public void Refresh()
    {
        _ = LoadAsync();
        LoadData();
    }

    /// <summary>Shows a tab ("data", else the overview).</summary>
    public void ShowTab(string tab) => _tabs.SelectedItem = tab == DataTab ? _dataTab : _overviewTab;

    /// <summary>"In neuem Container nutzen": alpine with a shell, the volume at /data.</summary>
    internal static RunSpec RunSpecFor(string volume) => new()
    {
        Image = "alpine:3.21",
        Interactive = true,
        Mounts = [new MountSpec { Kind = MountKind.Volume, Source = volume, Target = "/data" }],
    };

    private void ScheduleRefresh()
    {
        if (_name is null || !IsVisible)
        {
            return;
        }

        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    /// <summary>The tab "Daten" shows the volume's files (read when it is shown).</summary>
    private void LoadData()
    {
        if (_tabs.SelectedItem == _dataTab && _name is { } name)
        {
            _data.Load(new VolumeFileSource(name));
        }
        else
        {
            _data.Stop();
        }
    }

    private async Task LoadAsync()
    {
        if (_name is not { } name)
        {
            return;
        }

        try
        {
            var details = await VolumeService.GetAsync(name);
            if (_name != name)
            {
                return;
            }

            _details = details;
            Show(details);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Warning);
            _runButton.IsEnabled = _exportButton.IsEnabled = _importButton.IsEnabled = _cloneButton.IsEnabled = _emptyButton.IsEnabled = _deleteButton.IsEnabled = false;
        }
    }

    private void Show(VolumeDetails details)
    {
        var volume = details.Volume;
        _title.Text = VolumesPage.Short(volume.Name);
        _subtitle.Text = volume.IsAnonymous ? $"Anonymes Volume · {volume.Driver}" : volume.Stack.Length > 0 ? $"Volume von Stack {volume.Stack} · {volume.Driver}" : $"Volume · {volume.Driver}";
        _state.IsVisible = true;
        _state.Show(volume.UsedBy.Count > 0 ? "In Verwendung" : "Unbenutzt", volume.UsedBy.Count > 0 ? "Mat.Success" : "Mat.TextFaint");

        var facts = new List<MatFact>
        {
            new("Name", volume.Name, IsMono: volume.IsAnonymous),
            new("Treiber", volume.Driver),
            new("Mountpoint", volume.Mountpoint.Length > 0 ? volume.Mountpoint : "–", IsMono: true),
            new("Angelegt", volume.Created is { } created ? Ui.FormatDateTime(created) : "–"),
            new("Größe", volume.Size >= 0 ? Ui.FormatSize(volume.Size) : "– (in der Liste mit „Größen messen“)"),
        };
        if (volume.Stack.Length > 0)
        {
            facts.Add(new MatFact("Stack", volume.Stack));
        }

        if (volume.Options.Count > 0)
        {
            facts.Add(new MatFact("Optionen", Pairs(volume.Options), IsMono: true));
        }

        if (volume.Labels.Count > 0)
        {
            facts.Add(new MatFact("Labels", Pairs(volume.Labels), IsMono: true));
        }

        _facts.Facts = facts;

        _users.Children.Clear();
        foreach (var container in volume.UsedBy.Order(StringComparer.OrdinalIgnoreCase))
        {
            var link = new Button { Content = new IconLabel { Icon = "box", Text = container }, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Left }.Themed("MatButton.Link");
            AutomationProperties.SetName(link, $"Container {container} öffnen");
            link.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowContainers(container);
            _users.Children.Add(link);
        }

        if (volume.UsedBy.Count == 0)
        {
            _users.Children.Add(new TextBlock { Text = "Kein Container nutzt dieses Volume." }.Themed("MatText.Muted"));
        }

        _inspect.SetText(details.Json);
        UpdateActions();
    }

    private void UpdateActions()
    {
        var canChange = AccessGuard.CanChange && _details is not null && !IsBusyHere;
        var unused = _details?.Volume.UsedBy.Count == 0;
        _runButton.IsEnabled = _exportButton.IsEnabled = _importButton.IsEnabled = _cloneButton.IsEnabled = _emptyButton.IsEnabled = canChange;
        _deleteButton.IsEnabled = canChange && unused;
        ToolTip.SetTip(_deleteButton, unused ? null : "Ein Volume in Verwendung lässt sich erst löschen, wenn seine Container gelöscht sind.");
    }

    private Control BuildOverview() => new StackPanel
    {
        MaxWidth = 900,
        HorizontalAlignment = HorizontalAlignment.Left,
        Margin = new Thickness(0, 12, 0, 0),
        Spacing = 14,
        Children =
        {
            _facts,
            Section("Verwendet von", "box", _users),
        },
    };

    internal static Border Section(string title, string icon, Control content)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 8) };
        header.Children.Add(new MatIcon { Icon = icon, Size = 15 }.Use(MatIcon.ForegroundProperty, "Mat.TextMuted"));
        header.Children.Add(new TextBlock { Text = title }.Themed("MatText.SectionTitle"));
        return new Border { Child = new StackPanel { Children = { header, content } } }.Themed("MatCard");
    }

    /// <summary>"key=value" lines.</summary>
    internal static string Pairs(IReadOnlyDictionary<string, string> pairs) => string.Join("\n", pairs.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));

    // Every action keeps the volume it started for (volume, shown): the page may show another volume or a new one when it ends.

    private async Task ExportAsync()
    {
        if (_details is not { } details)
        {
            return;
        }

        var volume = details.Volume.Name;
        var shown = VolumesPage.Short(volume);
        var target = await FileDialogs.SaveAsync(this, "Volume exportieren", $"{shown}.tar.gz", "Tar-Archiv (gzip)", "*.tar.gz", "*.tgz");
        if (string.IsNullOrEmpty(target))
        {
            return;
        }

        await RunAsync(volume, $"„{shown}“ wird exportiert …", async () =>
        {
            await VolumeService.ExportAsync(volume, target);
            ShowIfStill(volume, $"„{shown}“ ist exportiert: {target}");
        });
    }

    private async Task ImportAsync()
    {
        if (_details is not { } details)
        {
            return;
        }

        var volume = details.Volume.Name;
        var shown = VolumesPage.Short(volume);
        var files = await FileDialogs.OpenAsync(this, "Archiv in das Volume importieren", allowMultiple: false, "Tar-Archiv", "*.tar", "*.tar.gz", "*.tgz");
        if (files.Count == 0)
        {
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Archiv importieren?",
                $"{Path.GetFileName(files[0])} wird in „{shown}“ ausgepackt. Dateien gleichen Namens werden ersetzt, alle anderen bleiben.", "Importieren", icon: "upload"))
        {
            return;
        }

        await RunAsync(volume, $"{Path.GetFileName(files[0])} wird importiert …", async () =>
        {
            await VolumeService.ImportAsync(volume, files[0]);
            if (ShowIfStill(volume, $"{Path.GetFileName(files[0])} ist in „{shown}“ ausgepackt."))
            {
                LoadData();
            }
        });
    }

    private async Task CloneAsync()
    {
        if (_details is not { } details)
        {
            return;
        }

        var volume = details.Volume.Name;
        var shown = VolumesPage.Short(volume);
        var name = await NameDialog.AskAsync(Ui.WindowOf(this), "Volume klonen",
            $"Ein neues Volume bekommt eine Kopie von allem in „{shown}“. Nutzt ein Container das Volume gerade, stoppe ihn vorher, damit die Kopie stimmt.",
            "Name des neuen Volumes", $"{shown}-kopie", "Klonen", "copy");
        if (name is null)
        {
            return;
        }

        await RunAsync(volume, $"„{shown}“ wird nach „{name}“ kopiert …", async () =>
        {
            var clone = await VolumeService.CloneAsync(volume, name);
            if (!StillShowing(volume))
            {
                // the page shows another volume or a new one meanwhile: the clone is in the list, the page stays
                return;
            }

            Load(clone.Name);
            _message.Show($"„{clone.Name}“ ist eine Kopie von „{volume}“.", InfoSeverity.Success);
        });
    }

    private async Task EmptyAsync()
    {
        if (_details is not { } details)
        {
            return;
        }

        var volume = details.Volume.Name;
        var shown = VolumesPage.Short(volume);
        var users = details.Volume.UsedBy.Count > 0 ? $" Es wird von {string.Join(", ", details.Volume.UsedBy)} genutzt – stoppe die Container vorher." : "";
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Volume leeren?",
                $"Alles in „{shown}“ wird gelöscht; das Volume bleibt.{users} Das lässt sich nicht rückgängig machen.", "Leeren", isDestructive: true, icon: "broom"))
        {
            return;
        }

        await RunAsync(volume, $"„{shown}“ wird geleert …", async () =>
        {
            await VolumeService.EmptyAsync(volume);
            if (ShowIfStill(volume, $"„{shown}“ ist leer."))
            {
                LoadData();
            }
        });
    }

    /// <summary>The success of an action on <paramref name="volume"/>, only while the page shows it; true when shown.</summary>
    private bool ShowIfStill(string volume, string text)
    {
        if (!StillShowing(volume))
        {
            return false;
        }

        _message.Show(text, InfoSeverity.Success);
        return true;
    }

    /// <summary>
    /// One data action per volume at a time: the buttons of that volume wait, the message says what runs and how it ended – on the page of that
    /// volume only (the page may show another one or a new one by then).
    /// </summary>
    private async Task RunAsync(string volume, string running, Func<Task> action)
    {
        _running.Add(volume);
        UpdateActions();
        _message.Show(running, InfoSeverity.Info);
        try
        {
            await action();
        }
        catch (BusinessException exception)
        {
            if (StillShowing(volume))
            {
                _message.Show(exception.Message, InfoSeverity.Error);
            }
        }
        finally
        {
            _running.Remove(volume);
            UpdateActions();
        }
    }

    private async Task DeleteAsync()
    {
        if (_details is not { } details)
        {
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Volume löschen?",
                $"„{VolumesPage.Short(details.Volume.Name)}“ wird gelöscht – mit allen Daten darin. Das lässt sich nicht rückgängig machen.",
                "Löschen", isDestructive: true))
        {
            return;
        }

        try
        {
            await VolumeService.RemoveAsync([details.Volume.Name]);
            _name = null;
            Closed?.Invoke(this, EventArgs.Empty);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }
}
