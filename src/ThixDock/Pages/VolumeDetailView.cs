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
/// stack, options, labels and the containers that use it, as links) and Inspect (Docker's JSON); the buttons "In neuem Container nutzen",
/// Zurück … Löschen.
/// </summary>
public sealed partial class VolumeDetailView : UserControl
{
    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly StatePill _state = new();
    private readonly InfoBar _message = new();
    private readonly TabControl _tabs = new();
    private readonly MatFacts _facts = new();
    private readonly StackPanel _users = new() { Spacing = 4 };
    private readonly LogView _inspect = new("Inspect");
    private readonly Button _runButton = PageLayout.Primary("play", "In neuem Container nutzen");
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private VolumeDetails? _details;
    private string? _name;

    public VolumeDetailView()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _tabs.ItemsSource = new[]
        {
            PageLayout.Tab("Übersicht", BuildOverview()),
            PageLayout.Tab("Inspect", _inspect.With(view => view.Margin = new Thickness(0, 12, 0, 0)), scroll: false),
        };

        ToolTip.SetTip(_runButton, "Startet alpine mit einer Shell; das Volume liegt dort unter /data.");
        _runButton.Click += (_, _) =>
        {
            if (_details is { } details && Ui.WindowOf(this) is MainWindow window)
            {
                window.ShowRunForm(RunSpecFor(details.Volume.Name));
            }
        };
        var back = PageLayout.Back();
        back.Click += (_, _) => Closed?.Invoke(this, EventArgs.Empty);
        _deleteButton.Click += async (_, _) => await DeleteAsync();
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle, _state), _message, _tabs, new ActionBar { Children = { _createButton, _runButton, back, _deleteButton } });

        _refreshTimer.Tick += (_, _) =>
        {
            _refreshTimer.Stop();
            _ = LoadAsync();
        };
        EngineEvents.Happened += (_, engineEvent) =>
        {
            if (engineEvent.Type is "volume" or "container")
            {
                Ui.Post(ScheduleRefresh);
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

    public Button RunButton => _runButton;

    public Button DeleteButton => _deleteButton;

    /// <summary>The links to the containers that use the volume (tests).</summary>
    public IReadOnlyList<Button> UserLinks => _users.Children.OfType<Button>().ToList();

    public VolumeDetails? Details => _details;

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

    public void Refresh() => _ = LoadAsync();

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
            _runButton.IsEnabled = _deleteButton.IsEnabled = false;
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
        var canChange = AccessGuard.CanChange;
        _runButton.IsEnabled = canChange;
        _deleteButton.IsEnabled = canChange && volume.UsedBy.Count == 0;
        ToolTip.SetTip(_deleteButton, volume.UsedBy.Count > 0 ? "Ein Volume in Verwendung lässt sich erst löschen, wenn seine Container gelöscht sind." : null);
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
