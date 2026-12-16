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
/// "Volumes": the volumes of the engine shown – the toolbar above the table (search, in use / unused / anonymous, sort, "Größen messen"), the
/// actions below (Neues Volume, Öffnen … Löschen, Aufräumen) and the one page of a volume, new or existing (<see cref="VolumeDetailView"/>).
/// The list follows the events of the engine (volumes, and containers for what uses them).
/// </summary>
public sealed class VolumesPage : UserControl, IEnginePage
{
    private static string[] Filters => [T("Alle", "All"), T("In Verwendung", "In use"), T("Unbenutzt", "Unused"), T("Anonym", "Anonymous")];
    private static string[] Sorts => [T("Nach Name", "By name"), T("Nach Größe", "By size"), T("Zuletzt angelegt", "Last created")];

    private readonly ListToolbar _toolbar = new(T("Volumes suchen", "Search volumes"), Filters, Sorts);
    private readonly CheckBox _sizes = new() { Content = T("Größen messen", "Measure sizes") };
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _openButton = PageLayout.Button("eye", T("Öffnen", "Open"));
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly Button _pruneButton = PageLayout.Button("broom", T("Aufräumen …", "Clean up …"));
    private readonly Control _listView;
    private readonly VolumeDetailView _details;
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private List<VolumeInfo> _volumes = [];
    private CancellationTokenSource? _loading;

    public VolumesPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        ToolTip.SetTip(_sizes, T("Fragt Docker nach dem Platz jedes Volumes (docker system df) – bei vielen Daten dauert das.",
            "Asks Docker for the space of every volume (docker system df) – with a lot of data this takes a while."));
        _table = new DataTable(
        [
            new TableColumn("Name", new GridLength(3, GridUnitType.Star), row => NameCell((VolumeInfo)row)),
            new TableColumn(T("Treiber", "Driver"), new GridLength(100), row => DataTable.Text(((VolumeInfo)row).Driver, muted: true)),
            new TableColumn(T("Größe", "Size"), new GridLength(100), row => DataTable.Text(SizeText((VolumeInfo)row), muted: ((VolumeInfo)row).Size < 0)),
            new TableColumn(T("Verwendet von", "Used by"), new GridLength(3, GridUnitType.Star), row => DataTable.Text(UsersText((VolumeInfo)row), muted: true)),
            new TableColumn(T("Angelegt", "Created"), new GridLength(120), row => DataTable.Text(((VolumeInfo)row).Created is { } created ? Texts.Ago(created) : "–", muted: true)),
        ], "Volumes")
        {
            KeyOf = row => ((VolumeInfo)row).Name,
            EmptyText = T("Keine Volumes. Ein Volume behält Daten eines Containers, auch wenn der Container gelöscht wird – lege eines mit „Neues Volume“ an.",
                "No volumes. A volume keeps the data of a container, even when the container is deleted – create one with “New volume”."),
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, row) => ShowDetails(((VolumeInfo)row).Name);

        _details = new VolumeDetailView();
        _details.Closed += (_, _) => ShowList();

        _toolbar.AddExtra(_sizes);
        _sizes.IsCheckedChanged += (_, _) => _ = LoadAsync();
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
            if (engineEvent.Type is "volume" or "container")
            {
                Ui.Post(ScheduleRefresh);
            }
        };
        EngineService.StatusChanged += (_, _) => Ui.Post(ScheduleRefresh);
    }

    public DataTable Table => _table;

    public ListToolbar Toolbar => _toolbar;

    public CheckBox MeasureSizes => _sizes;

    public InfoBar Message => _message;

    public VolumeDetailView Details => _details;

    public Button OpenButton => _openButton;

    public Button DeleteButton => _deleteButton;

    public Button PruneButton => _pruneButton;

    /// <summary>The volumes loaded last (tests).</summary>
    public IReadOnlyList<VolumeInfo> Volumes => _volumes;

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
        Content = _listView;
        _ = LoadAsync();
    }

    public void ShowDetails(string volumeName)
    {
        Content = _details;
        _details.Load(volumeName);
    }

    /// <summary>The page of a volume, empty for a new one ("Neues Volume").</summary>
    public void ShowNew()
    {
        Content = _details;
        _details.LoadNew();
    }

    /// <summary>Loads the volumes of the engine (with their sizes when "Größen messen" is on; an older load still running is dropped).</summary>
    public async Task LoadAsync()
    {
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        try
        {
            var volumes = await VolumeService.ListAsync(_sizes.IsChecked == true, loading.Token);
            if (loading.IsCancellationRequested)
            {
                return;
            }

            _volumes = volumes;
            _message.Hide();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (BusinessException exception)
        {
            _volumes = [];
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

    /// <summary>The volumes after search, filter and sort.</summary>
    private void Show()
    {
        IEnumerable<VolumeInfo> shown = _volumes.Where(volume => _toolbar.Matches([volume.Name, volume.Driver, volume.Stack, .. volume.UsedBy]));
        shown = _toolbar.FilterIndex switch
        {
            1 => shown.Where(volume => volume.UsedBy.Count > 0),
            2 => shown.Where(volume => volume.UsedBy.Count == 0),
            3 => shown.Where(volume => volume.IsAnonymous),
            _ => shown,
        };
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderByDescending(volume => volume.Size).ThenBy(volume => volume.Name, StringComparer.OrdinalIgnoreCase),
            2 => shown.OrderByDescending(volume => volume.Created ?? DateTimeOffset.MinValue).ThenBy(volume => volume.Name, StringComparer.OrdinalIgnoreCase),
            _ => shown.OrderBy(volume => volume.IsAnonymous).ThenBy(volume => volume.Name, StringComparer.OrdinalIgnoreCase),
        };

        var list = shown.ToList();
        _table.Items = list.Cast<object>().ToList();
        var unused = _volumes.Count(volume => volume.UsedBy.Count == 0);
        var measured = _volumes.Where(volume => volume.Size >= 0).Sum(volume => volume.Size);
        _count.Text = list.Count == _volumes.Count
            ? $"{Texts.Count(_volumes.Count, T("Volume", "volume"), T("Volumes", "volumes"))} · {F("{0} unbenutzt", "{0} unused", unused)}{(_volumes.Any(volume => volume.Size >= 0) ? $" · {Ui.FormatSize(measured)}" : "")}"
            : F("{0} von {1} Volumes", "{0} of {1} volumes", list.Count, _volumes.Count);
        UpdateActions();
    }

    private Control BuildList()
    {
        var newButton = PageLayout.Primary("plus", T("Neues Volume", "New volume"));
        newButton.Click += (_, _) => ShowNew();
        _openButton.Click += (_, _) =>
        {
            if (Selected().FirstOrDefault() is { } volume)
            {
                ShowDetails(volume.Name);
            }
        };
        _deleteButton.Click += async (_, _) => await DeleteAsync();
        _pruneButton.Click += async (_, _) => await PruneAsync();

        var actions = new ActionBar { Children = { newButton, _openButton, _deleteButton, _pruneButton } };
        return PageLayout.List("Volumes",
            T("Volumes behalten die Daten der Container – auch wenn ein Container gelöscht und neu angelegt wird. Anonyme Volumes legt Docker selbst für ein Image an.",
                "Volumes keep the data of containers – even when a container is deleted and created again. Docker creates anonymous volumes itself for an image."),
            _toolbar, _message, _table, actions, _count);
    }

    private List<VolumeInfo> Selected() => _table.SelectedItems.OfType<VolumeInfo>().ToList();

    private void UpdateActions()
    {
        var selected = Selected();
        var canChange = AccessGuard.CanChange;
        _openButton.IsEnabled = selected.Count == 1;
        _deleteButton.IsEnabled = canChange && selected.Count > 0 && selected.All(volume => volume.UsedBy.Count == 0);
        ToolTip.SetTip(_deleteButton, selected.Any(volume => volume.UsedBy.Count > 0)
            ? T("Ein Volume in Verwendung lässt sich erst löschen, wenn seine Container gelöscht sind.", "A volume in use can only be deleted once its containers are deleted.")
            : null);
        _pruneButton.IsEnabled = canChange && _volumes.Any(volume => volume.UsedBy.Count == 0);
    }

    private async Task DeleteAsync()
    {
        var selected = Selected();
        if (selected.Count == 0)
        {
            return;
        }

        var what = selected.Count == 1 ? F("„{0}“", "“{0}”", Short(selected[0].Name)) : F("{0} Volumes", "{0} volumes", selected.Count);
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), selected.Count == 1 ? T("Volume löschen?", "Delete volume?") : T("Volumes löschen?", "Delete volumes?"),
                selected.Count == 1
                    ? F("{0} wird gelöscht – mit allen Daten darin. Das lässt sich nicht rückgängig machen.", "{0} will be deleted – with all the data in it. This cannot be undone.", what)
                    : F("{0} werden gelöscht – mit allen Daten darin. Das lässt sich nicht rückgängig machen.", "{0} will be deleted – with all the data in them. This cannot be undone.", what),
                T("Löschen", "Delete"), isDestructive: true))
        {
            return;
        }

        try
        {
            await VolumeService.RemoveAsync(selected.Select(volume => volume.Name).ToList());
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
        var unused = _volumes.Where(volume => volume.UsedBy.Count == 0).ToList();
        var allUnused = await VolumePruneDialog.AskAsync(Ui.WindowOf(this), unused.Count(volume => volume.IsAnonymous), unused.Count);
        if (allUnused is not { } all)
        {
            return;
        }

        try
        {
            var result = await VolumeService.PruneAsync(all);
            _message.Show(F("{0} entfernt, {1} frei.", "{0} removed, {1} freed.", Texts.Count(result.Count, T("Volume", "volume"), T("Volumes", "volumes")), Ui.FormatSize(result.SpaceReclaimed)),
                InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync();
    }

    private static Control NameCell(VolumeInfo volume) => volume.IsAnonymous
        ? DataTable.TwoLines(Short(volume.Name), T("Anonym", "Anonymous"), "hard-drive").With(cell => ToolTip.SetTip(cell, volume.Name))
        : DataTable.TwoLines(volume.Name, volume.Stack.Length > 0 ? $"Stack {volume.Stack}" : "", "hard-drive"); // the driver has a column of its own

    /// <summary>The size, or "–" while it is not measured.</summary>
    internal static string SizeText(VolumeInfo volume) => volume.Size >= 0 ? Ui.FormatSize(volume.Size) : "–";

    private static string UsersText(VolumeInfo volume) => volume.UsedBy.Count == 0 ? "–" : string.Join(", ", volume.UsedBy.Order(StringComparer.OrdinalIgnoreCase));

    /// <summary>An anonymous volume's 64 hex digits shortened to 12 (like an id).</summary>
    internal static string Short(string name) => name.Length == 64 && name.All(char.IsAsciiHexDigit) ? name[..12] : name;
}
