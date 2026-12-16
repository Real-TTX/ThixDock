using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>
/// "Netzwerke": the networks of the engine shown – the toolbar above the table (search, own / Docker's, sort), the actions below (Neues Netzwerk,
/// Öffnen … Löschen, Aufräumen) and the one page of a network, new or existing (<see cref="NetworkDetailView"/>). Docker's own networks
/// (bridge, host, none) carry a badge and cannot be deleted. The list follows the events of the engine (networks, and containers for who is in
/// them).
/// </summary>
public sealed class NetworksPage : UserControl, IEnginePage
{
    private static string[] Filters => [T("Alle", "All"), T("Eigene", "Own"), T("Von Docker", "Docker’s")];
    private static string[] Sorts => [T("Nach Name", "By name"), T("Nach Treiber", "By driver"), T("Zuletzt angelegt", "Last created")];

    private readonly ListToolbar _toolbar = new(T("Netzwerke suchen", "Search networks"), Filters, Sorts);
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _openButton = PageLayout.Button("eye", T("Öffnen", "Open"));
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly Button _pruneButton = PageLayout.Button("broom", T("Aufräumen …", "Clean up …"));
    private readonly Control _listView;
    private readonly NetworkDetailView _details;
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private List<NetworkInfo> _networks = [];
    private CancellationTokenSource? _loading;

    public NetworksPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn("Name", new GridLength(3, GridUnitType.Star), row => NameCell((NetworkInfo)row)),
            new TableColumn(T("Treiber", "Driver"), new GridLength(100), row => DataTable.Text(((NetworkInfo)row).Driver, muted: true)),
            new TableColumn(T("Subnetz", "Subnet"), new GridLength(2, GridUnitType.Star), row => SubnetCell((NetworkInfo)row)),
            new TableColumn(T("Container", "Containers"), new GridLength(3, GridUnitType.Star), row => ContainersCell((NetworkInfo)row)),
            new TableColumn(T("Angelegt", "Created"), new GridLength(120), row => DataTable.Text(((NetworkInfo)row).Created is { } created ? Texts.Ago(created) : "–", muted: true)),
        ], T("Netzwerke", "Networks"))
        {
            KeyOf = row => ((NetworkInfo)row).Id,
            EmptyText = T("Keine Netzwerke. Container im selben Netzwerk erreichen sich über ihre Namen – lege eines mit „Neues Netzwerk“ an.",
                "No networks. Containers in the same network reach each other by their names – create one with “New network”."),
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, row) => ShowDetails(((NetworkInfo)row).Id);

        _details = new NetworkDetailView();
        _details.Closed += (_, _) => ShowList();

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
            if (engineEvent.Type is "network" or "container")
            {
                Ui.Post(ScheduleRefresh);
            }
        };
        EngineService.StatusChanged += (_, _) => Ui.Post(ScheduleRefresh);
    }

    public DataTable Table => _table;

    public ListToolbar Toolbar => _toolbar;

    public InfoBar Message => _message;

    public NetworkDetailView Details => _details;

    public Button OpenButton => _openButton;

    public Button DeleteButton => _deleteButton;

    public Button PruneButton => _pruneButton;

    /// <summary>The networks loaded last (tests).</summary>
    public IReadOnlyList<NetworkInfo> Networks => _networks;

    public void Refresh()
    {
        if (Content == _listView)
        {
            _ = LoadAsync();
        }
        else if (Content == _details)
        {
            _details.Refresh();
        }
    }

    public void ShowList()
    {
        _details.Leave();
        Content = _listView;
        _ = LoadAsync();
    }

    public void ShowDetails(string networkId)
    {
        Content = _details;
        _details.Load(networkId);
    }

    /// <summary>The page of a network, empty for a new one ("Neues Netzwerk").</summary>
    public void ShowNew()
    {
        Content = _details;
        _details.LoadNew();
    }

    /// <summary>Loads the networks of the engine (an older load still running is dropped).</summary>
    public async Task LoadAsync()
    {
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        try
        {
            var networks = await NetworkService.ListAsync(loading.Token);
            if (loading.IsCancellationRequested)
            {
                return;
            }

            _networks = networks;
            _message.Hide();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (BusinessException exception)
        {
            _networks = [];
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

    /// <summary>The networks after search, filter and sort.</summary>
    private void Show()
    {
        IEnumerable<NetworkInfo> shown = _networks.Where(network => _toolbar.Matches([network.Name, network.ShortId, network.Driver, network.Subnet, network.Stack, .. network.Containers]));
        shown = _toolbar.FilterIndex switch
        {
            1 => shown.Where(network => !network.IsBuiltIn),
            2 => shown.Where(network => network.IsBuiltIn),
            _ => shown,
        };
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderBy(network => network.Driver, StringComparer.OrdinalIgnoreCase).ThenBy(network => network.Name, StringComparer.OrdinalIgnoreCase),
            2 => shown.OrderByDescending(network => network.Created ?? DateTimeOffset.MinValue).ThenBy(network => network.Name, StringComparer.OrdinalIgnoreCase),
            _ => shown.OrderBy(network => network.Name, StringComparer.OrdinalIgnoreCase),
        };

        var list = shown.ToList();
        _table.Items = list.Cast<object>().ToList();
        var own = _networks.Count(network => !network.IsBuiltIn);
        _count.Text = list.Count == _networks.Count
            ? $"{Texts.Count(_networks.Count, T("Netzwerk", "network"), T("Netzwerke", "networks"))} · {F("{0} eigene", "{0} own", own)}"
            : F("{0} von {1} Netzwerken", "{0} of {1} networks", list.Count, _networks.Count);
        UpdateActions();
    }

    private Control BuildList()
    {
        var newButton = PageLayout.Primary("plus", T("Neues Netzwerk", "New network"));
        newButton.Click += (_, _) => ShowNew();
        _openButton.Click += (_, _) =>
        {
            if (Selected().FirstOrDefault() is { } network)
            {
                ShowDetails(network.Id);
            }
        };
        _deleteButton.Click += async (_, _) => await DeleteAsync();
        _pruneButton.Click += async (_, _) => await PruneAsync();

        var actions = new ActionBar { Children = { newButton, _openButton, _deleteButton, _pruneButton } };
        return PageLayout.List(T("Netzwerke", "Networks"),
            T("Container im selben Netzwerk erreichen sich über ihre Namen. Ein Stack bekommt sein eigenes Netzwerk; bridge, host und none bringt Docker mit.",
                "Containers in the same network reach each other by their names. A stack gets a network of its own; bridge, host and none come with Docker."),
            _toolbar, _message, _table, actions, _count);
    }

    private List<NetworkInfo> Selected() => _table.SelectedItems.OfType<NetworkInfo>().ToList();

    private void UpdateActions()
    {
        var selected = Selected();
        var canChange = AccessGuard.CanChange;
        _openButton.IsEnabled = selected.Count == 1;
        _deleteButton.IsEnabled = canChange && selected.Count > 0 && selected.All(network => !network.IsBuiltIn);
        ToolTip.SetTip(_deleteButton, selected.Any(network => network.IsBuiltIn)
            ? T("bridge, host und none gehören zu Docker und lassen sich nicht löschen.", "bridge, host and none belong to Docker and cannot be deleted.")
            : null);
        _pruneButton.IsEnabled = canChange && _networks.Any(network => !network.IsBuiltIn && network.Containers.Count == 0);
    }

    private async Task DeleteAsync()
    {
        var selected = Selected().Where(network => !network.IsBuiltIn).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var what = selected.Count == 1 ? F("„{0}“", "“{0}”", selected[0].Name) : F("{0} Netzwerke", "{0} networks", selected.Count);
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), selected.Count == 1 ? T("Netzwerk löschen?", "Delete network?") : T("Netzwerke löschen?", "Delete networks?"),
                selected.Count == 1
                    ? F("{0} wird gelöscht. Laufende Container darin müssen vorher getrennt oder gestoppt sein.",
                        "{0} will be deleted. Running containers in it must be disconnected or stopped first.", what)
                    : F("{0} werden gelöscht. Laufende Container darin müssen vorher getrennt oder gestoppt sein.",
                        "{0} will be deleted. Running containers in them must be disconnected or stopped first.", what),
                T("Löschen", "Delete"), isDestructive: true))
        {
            return;
        }

        try
        {
            await NetworkService.RemoveAsync(selected.Select(network => network.Id).ToList());
            _message.Show(selected.Count == 1 ? F("{0} wurde gelöscht.", "{0} was deleted.", what) : F("{0} wurden gelöscht.", "{0} were deleted.", what), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync();
    }

    private async Task PruneAsync()
    {
        var unused = _networks.Count(network => !network.IsBuiltIn && network.Containers.Count == 0);
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Unbenutzte Netzwerke entfernen?", "Remove unused networks?"),
                F("{0} gelöscht. bridge, host und none von Docker bleiben.", "{0} deleted. Docker’s bridge, host and none stay.",
                    Texts.Count(unused, T("eigenes Netzwerk ohne Container wird", "own network without containers will be"), T("eigene Netzwerke ohne Container werden", "own networks without containers will be"))),
                T("Entfernen", "Remove"), isDestructive: true))
        {
            return;
        }

        try
        {
            var result = await NetworkService.PruneAsync();
            _message.Show(F("{0} entfernt.", "{0} removed.", Texts.Count(result.Count, T("Netzwerk", "network"), T("Netzwerke", "networks"))), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync();
    }

    private static Control NameCell(NetworkInfo network)
    {
        var cell = DataTable.TwoLines(network.Name, network.Stack.Length > 0 ? $"{network.ShortId} · Stack {network.Stack}" : network.ShortId, "network");
        if (network.IsBuiltIn && cell.Children[0] is StackPanel top)
        {
            top.Children.Add(DataTable.Badge("Docker"));
        }

        return cell;
    }

    private static Control SubnetCell(NetworkInfo network) => network.Subnet.Length == 0
        ? DataTable.Text("–", muted: true)
        : Lines(DataTable.Text(network.Subnet, mono: true), network.Gateway.Length > 0 ? $"Gateway {network.Gateway}" : "");

    private static Control ContainersCell(NetworkInfo network) => network.Containers.Count == 0
        ? DataTable.Text("–", muted: true)
        : Lines(DataTable.Text(Texts.Count(network.Containers.Count, T("Container", "container"), T("Container", "containers"))), string.Join(", ", network.Containers));

    /// <summary>A cell with a muted line under it.</summary>
    private static StackPanel Lines(TextBlock first, string second)
    {
        var panel = new StackPanel { Spacing = 2, Children = { first } };
        if (second.Length > 0)
        {
            panel.Children.Add(new TextBlock { Text = second, FontSize = MatTokens.Type.FsXs, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis }.Themed("MatText.Muted"));
        }

        return panel;
    }
}
