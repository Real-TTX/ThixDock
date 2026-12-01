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
/// Öffnen … Löschen, Aufräumen), the details of one network (<see cref="NetworkDetailView"/>) and the form "Neues Netzwerk"
/// (<see cref="NetworkForm"/>). Docker's own networks (bridge, host, none) carry a badge and cannot be deleted. The list follows the events of
/// the engine (networks, and containers for who is in them).
/// </summary>
public sealed class NetworksPage : UserControl, IEnginePage
{
    private static readonly string[] Filters = ["Alle", "Eigene", "Von Docker"];
    private static readonly string[] Sorts = ["Nach Name", "Nach Treiber", "Zuletzt angelegt"];

    private readonly ListToolbar _toolbar = new("Netzwerke suchen", Filters, Sorts);
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _openButton = PageLayout.Button("eye", "Öffnen");
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly Button _pruneButton = PageLayout.Button("broom", "Aufräumen …");
    private readonly Control _listView;
    private readonly NetworkDetailView _details;
    private readonly NetworkForm _form;
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private List<NetworkInfo> _networks = [];
    private CancellationTokenSource? _loading;

    public NetworksPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn("Name", new GridLength(3, GridUnitType.Star), row => NameCell((NetworkInfo)row)),
            new TableColumn("Treiber", new GridLength(100), row => DataTable.Text(((NetworkInfo)row).Driver, muted: true)),
            new TableColumn("Subnetz", new GridLength(2, GridUnitType.Star), row => SubnetCell((NetworkInfo)row)),
            new TableColumn("Container", new GridLength(3, GridUnitType.Star), row => ContainersCell((NetworkInfo)row)),
            new TableColumn("Angelegt", new GridLength(120), row => DataTable.Text(((NetworkInfo)row).Created is { } created ? Texts.Ago(created) : "–", muted: true)),
        ], "Netzwerke")
        {
            KeyOf = row => ((NetworkInfo)row).Id,
            EmptyText = "Keine Netzwerke. Container im selben Netzwerk erreichen sich über ihre Namen – lege eines mit „Neues Netzwerk“ an.",
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, row) => ShowDetails(((NetworkInfo)row).Id);

        _details = new NetworkDetailView();
        _details.Closed += (_, _) => ShowList();
        _form = new NetworkForm();
        _form.Closed += (_, id) =>
        {
            ShowList();
            if (id is not null)
            {
                ShowDetails(id);
            }
        };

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

    public NetworkForm Form => _form;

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

    /// <summary>The form "Neues Netzwerk".</summary>
    public void ShowNew()
    {
        _details.Leave();
        Content = _form;
        _form.Load();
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
            ? $"{Texts.Count(_networks.Count, "Netzwerk", "Netzwerke")} · {own} eigene"
            : $"{list.Count} von {_networks.Count} Netzwerken";
        UpdateActions();
    }

    private Control BuildList()
    {
        var newButton = PageLayout.Primary("plus", "Neues Netzwerk");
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
        return PageLayout.List("Netzwerke",
            "Container im selben Netzwerk erreichen sich über ihre Namen. Ein Stack bekommt sein eigenes Netzwerk; bridge, host und none bringt Docker mit.",
            _toolbar, _message, _table, actions, _count);
    }

    private List<NetworkInfo> Selected() => _table.SelectedItems.OfType<NetworkInfo>().ToList();

    private void UpdateActions()
    {
        var selected = Selected();
        var canChange = AccessGuard.CanChange;
        _openButton.IsEnabled = selected.Count == 1;
        _deleteButton.IsEnabled = canChange && selected.Count > 0 && selected.All(network => !network.IsBuiltIn);
        ToolTip.SetTip(_deleteButton, selected.Any(network => network.IsBuiltIn) ? "bridge, host und none gehören zu Docker und lassen sich nicht löschen." : null);
        _pruneButton.IsEnabled = canChange && _networks.Any(network => !network.IsBuiltIn && network.Containers.Count == 0);
    }

    private async Task DeleteAsync()
    {
        var selected = Selected().Where(network => !network.IsBuiltIn).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var what = selected.Count == 1 ? $"„{selected[0].Name}“" : $"{selected.Count} Netzwerke";
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), selected.Count == 1 ? "Netzwerk löschen?" : "Netzwerke löschen?",
                $"{what} {(selected.Count == 1 ? "wird" : "werden")} gelöscht. Laufende Container darin müssen vorher getrennt oder gestoppt sein.",
                "Löschen", isDestructive: true))
        {
            return;
        }

        try
        {
            await NetworkService.RemoveAsync(selected.Select(network => network.Id).ToList());
            _message.Show(selected.Count == 1 ? $"{what} wurde gelöscht." : $"{what} wurden gelöscht.", InfoSeverity.Success);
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
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Unbenutzte Netzwerke entfernen?",
                $"{Texts.Count(unused, "eigenes Netzwerk ohne Container wird", "eigene Netzwerke ohne Container werden")} gelöscht. bridge, host und none von Docker bleiben.",
                "Entfernen", isDestructive: true))
        {
            return;
        }

        try
        {
            var result = await NetworkService.PruneAsync();
            _message.Show($"{Texts.Count(result.Count, "Netzwerk", "Netzwerke")} entfernt.", InfoSeverity.Success);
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
        : Lines(DataTable.Text(Texts.Count(network.Containers.Count, "Container", "Container")), string.Join(", ", network.Containers));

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
