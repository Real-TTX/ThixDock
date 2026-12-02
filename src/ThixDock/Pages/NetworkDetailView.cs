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
/// The page of one network (UI rule: one page per item): a new one (<see cref="LoadNew"/>, in NetworkDetailView.New.cs) or an existing one –
/// a network cannot be changed, only who is in it: the header, the tabs Übersicht (driver, address space, switches, labels), Container (the
/// containers in it: open, disconnect, connect another) and Inspect (Docker's JSON); the buttons Zurück … Löschen. Docker's own networks
/// (bridge, host, none) cannot be deleted, so they show no Löschen; host and none take no other containers.
/// </summary>
public sealed partial class NetworkDetailView : UserControl
{
    public const string OverviewTab = "overview";
    public const string ContainersTab = "containers";
    public const string InspectTab = "inspect";

    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly Border _badge = DataTable.Badge("Docker");
    private readonly InfoBar _message = new();
    private readonly TabControl _tabs = new();
    private readonly TabItem _overviewTab;
    private readonly TabItem _containersTab;
    private readonly TabItem _inspectTab;
    private readonly MatFacts _facts = new();
    private readonly DataTable _containers;
    private readonly ComboBox _connectBox = new() { MinWidth = 240, PlaceholderText = "Container verbinden …" };
    private readonly Button _connectButton = PageLayout.Button("link", "Verbinden");
    private readonly Button _openContainerButton = PageLayout.Button("eye", "Öffnen");
    private readonly Button _disconnectButton = PageLayout.Button("x", "Trennen");
    private readonly ActionBar _containerActions;
    private readonly LogView _inspect = new("Inspect");
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private NetworkDetails? _details;
    private List<ContainerInfo> _members = [];
    private string? _id;

    public NetworkDetailView()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _containers = new DataTable(
        [
            new TableColumn("Name", new GridLength(3, GridUnitType.Star), row => DataTable.TwoLines(((ContainerInfo)row).Name, ((ContainerInfo)row).ImageName, "box")),
            new TableColumn("Status", new GridLength(2, GridUnitType.Star), row => StatePill.Of((ContainerInfo)row)),
            new TableColumn("Stack", new GridLength(2, GridUnitType.Star), row => DataTable.Text(((ContainerInfo)row).Stack.Length > 0 ? ((ContainerInfo)row).Stack : "–", muted: true)),
        ], "Container im Netzwerk")
        {
            KeyOf = row => ((ContainerInfo)row).Id,
            EmptyText = "Kein Container ist in diesem Netzwerk.",
        };
        _containers.SelectionChanged += (_, _) => UpdateContainerActions();
        _containers.RowActivated += (_, row) => (Ui.WindowOf(this) as MainWindow)?.ShowContainers(((ContainerInfo)row).Id);
        AutomationProperties.SetName(_connectBox, "Container verbinden");
        _connectBox.SelectionChanged += (_, _) => UpdateContainerActions();
        _connectButton.Click += async (_, _) => await ConnectAsync();
        _openContainerButton.Click += (_, _) =>
        {
            if (_containers.SelectedItem is ContainerInfo container)
            {
                (Ui.WindowOf(this) as MainWindow)?.ShowContainers(container.Id);
            }
        };
        _disconnectButton.Click += async (_, _) => await DisconnectAsync();
        _containerActions = new ActionBar { Margin = new Thickness(0, 12, 0, 0), Children = { _connectBox, _connectButton, _openContainerButton, _disconnectButton } };

        _overviewTab = PageLayout.Tab("Übersicht", BuildOverview());
        _containersTab = PageLayout.Tab("Container", BuildContainers(), scroll: false);
        _inspectTab = PageLayout.Tab("Inspect", _inspect.With(view => view.Margin = new Thickness(0, 12, 0, 0)), scroll: false);
        _tabs.ItemsSource = new[] { _overviewTab, _containersTab, _inspectTab };

        var back = PageLayout.Back();
        back.Click += (_, _) => Closed?.Invoke(this, EventArgs.Empty);
        _deleteButton.Click += async (_, _) => await DeleteAsync();
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle, _badge), _message, _tabs, new ActionBar { Children = { _createButton, back, _deleteButton } });

        _refreshTimer.Tick += (_, _) =>
        {
            _refreshTimer.Stop();
            _ = LoadAsync();
        };
        EngineEvents.Happened += (_, engineEvent) =>
        {
            if (engineEvent.Type is "network" or "container")
            {
                Ui.Post(ScheduleRefresh);
            }
        };
        BuildNewNetwork();
    }

    /// <summary>"Zurück" or the network was deleted.</summary>
    public event EventHandler? Closed;

    public TabControl Tabs => _tabs;

    public InfoBar Message => _message;

    public MatFacts Facts => _facts;

    public DataTable Containers => _containers;

    public ComboBox ConnectBox => _connectBox;

    public Button ConnectButton => _connectButton;

    public Button DisconnectButton => _disconnectButton;

    public LogView Inspect => _inspect;

    public Button DeleteButton => _deleteButton;

    public NetworkDetails? Details => _details;

    public void Load(string id)
    {
        _id = id;
        _details = null;
        _members = [];
        _title.Text = "Netzwerk";
        _subtitle.Text = "";
        _badge.IsVisible = false;
        _message.Hide();
        _facts.Facts = [];
        _containers.Items = [];
        _inspect.Clear();
        ShowMode(isNew: false);
        _tabs.SelectedItem = _overviewTab;
        _ = LoadAsync();
    }

    public void Refresh() => _ = LoadAsync();

    /// <summary>Shows a tab ("overview", "containers", "inspect").</summary>
    public void ShowTab(string tab) => _tabs.SelectedItem = tab switch
    {
        ContainersTab => _containersTab,
        InspectTab => _inspectTab,
        _ => _overviewTab,
    };

    /// <summary>The page is left: no more refreshes.</summary>
    public void Leave()
    {
        _refreshTimer.Stop();
        _id = null;
    }

    private void ScheduleRefresh()
    {
        if (_id is null || !IsVisible)
        {
            return;
        }

        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    private async Task LoadAsync()
    {
        if (_id is not { } id)
        {
            return;
        }

        try
        {
            var details = await NetworkService.GetAsync(id);
            var containers = await ContainerService.ListAsync();
            if (_id != id)
            {
                return;
            }

            _details = details;
            Show(details, containers);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Warning);
            _deleteButton.IsEnabled = _connectButton.IsEnabled = _disconnectButton.IsEnabled = false;
        }
    }

    private void Show(NetworkDetails details, List<ContainerInfo> containers)
    {
        var network = details.Network;
        _title.Text = network.Name;
        _subtitle.Text = network.Stack.Length > 0 ? $"Netzwerk von Stack {network.Stack} · {network.Driver}" : $"Netzwerk · {network.Driver}";
        _badge.IsVisible = network.IsBuiltIn;
        ToolTip.SetTip(_badge, network.IsBuiltIn ? "Gehört zu Docker und lässt sich nicht löschen." : null);

        var facts = new List<MatFact>
        {
            new("Name", network.Name),
            new("ID", network.ShortId, IsMono: true),
            new("Treiber", network.Driver),
            new("Bereich", network.Scope.Length > 0 ? network.Scope : "–"),
        };
        if (network.Subnet.Length > 0)
        {
            facts.Add(new MatFact("Subnetz", network.Subnet, IsMono: true));
            facts.Add(new MatFact("Gateway", network.Gateway.Length > 0 ? network.Gateway : "–", IsMono: true));
        }

        facts.Add(new MatFact("Intern", network.Internal ? "Ja – ohne Zugang nach draußen" : "Nein"));
        facts.Add(new MatFact("Anfügbar", network.Attachable ? "Ja" : "Nein"));
        facts.Add(new MatFact("IPv6", network.EnableIpv6 ? "Ja" : "Nein"));
        facts.Add(new MatFact("Angelegt", network.Created is { } created ? Ui.FormatDateTime(created) : "–"));
        if (network.Stack.Length > 0)
        {
            facts.Add(new MatFact("Stack", network.Stack));
        }

        if (network.Options.Count > 0)
        {
            facts.Add(new MatFact("Optionen", VolumeDetailView.Pairs(network.Options), IsMono: true));
        }

        if (network.Labels.Count > 0)
        {
            facts.Add(new MatFact("Labels", VolumeDetailView.Pairs(network.Labels), IsMono: true));
        }

        _facts.Facts = facts;

        _members = containers.Where(container => container.Networks.Contains(network.Name)).OrderBy(container => container.Name, StringComparer.OrdinalIgnoreCase).ToList();
        _containers.Items = _members.Cast<object>().ToList();
        _containersTab.Header = _members.Count > 0 ? $"Container ({_members.Count})" : "Container";

        var chosen = (_connectBox.SelectedItem as ContainerChoice)?.Container.Id;
        var others = containers.Where(container => !container.Networks.Contains(network.Name)).OrderBy(container => container.Name, StringComparer.OrdinalIgnoreCase).Select(container => new ContainerChoice(container)).ToList();
        _connectBox.ItemsSource = others;
        _connectBox.SelectedItem = others.FirstOrDefault(choice => choice.Container.Id == chosen);

        // host and none take no other containers: connecting and disconnecting do not apply there
        var takesContainers = network.Name is not ("host" or "none");
        _connectBox.IsVisible = _connectButton.IsVisible = _disconnectButton.IsVisible = takesContainers;
        _inspect.SetText(details.Json);
        // Docker's own networks can never be deleted: no Löschen at all (the badge says why), not a red button that never works
        _deleteButton.IsVisible = !network.IsBuiltIn;
        _deleteButton.IsEnabled = AccessGuard.CanChange;
        UpdateContainerActions();
    }

    private Control BuildOverview() => new StackPanel
    {
        MaxWidth = 900,
        HorizontalAlignment = HorizontalAlignment.Left,
        Margin = new Thickness(0, 12, 0, 0),
        Spacing = 14,
        Children = { _facts },
    };

    private Control BuildContainers()
    {
        var dock = new DockPanel { Margin = new Thickness(0, 12, 0, 10) };
        DockPanel.SetDock(_containerActions, Dock.Bottom);
        dock.Children.Add(_containerActions);
        dock.Children.Add(_containers);
        return dock;
    }

    private void UpdateContainerActions()
    {
        var canChange = AccessGuard.CanChange && _details is not null;
        _connectBox.IsEnabled = canChange && _connectBox.ItemCount > 0;
        _connectButton.IsEnabled = canChange && _connectBox.SelectedItem is ContainerChoice;
        _openContainerButton.IsEnabled = _containers.SelectedItem is ContainerInfo;
        _disconnectButton.IsEnabled = canChange && _containers.SelectedItem is ContainerInfo;
    }

    private async Task ConnectAsync()
    {
        if (_details is not { } details || _connectBox.SelectedItem is not ContainerChoice choice)
        {
            return;
        }

        try
        {
            await NetworkService.ConnectAsync(details.Network.Id, choice.Container.Id);
            _connectBox.SelectedItem = null;
            _message.Show($"„{choice.Container.Name}“ ist jetzt im Netzwerk „{details.Network.Name}“.", InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync();
    }

    private async Task DisconnectAsync()
    {
        if (_details is not { } details || _containers.SelectedItem is not ContainerInfo container)
        {
            return;
        }

        try
        {
            await NetworkService.DisconnectAsync(details.Network.Id, container.Id);
            _message.Show($"„{container.Name}“ wurde vom Netzwerk „{details.Network.Name}“ getrennt.", InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync();
    }

    private async Task DeleteAsync()
    {
        if (_details is not { } details || details.Network.IsBuiltIn)
        {
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Netzwerk löschen?",
                $"„{details.Network.Name}“ wird gelöscht. Laufende Container darin müssen vorher getrennt oder gestoppt sein.",
                "Löschen", isDestructive: true))
        {
            return;
        }

        try
        {
            await NetworkService.RemoveAsync([details.Network.Id]);
            Leave();
            Closed?.Invoke(this, EventArgs.Empty);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    /// <summary>A container in the "Container verbinden …" choice.</summary>
    private sealed record ContainerChoice(ContainerInfo Container)
    {
        public override string ToString() => Container.Name;
    }
}
