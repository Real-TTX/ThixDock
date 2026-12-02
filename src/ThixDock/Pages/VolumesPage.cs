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
/// actions below (Neues Volume, Öffnen … Löschen, Aufräumen), the details of one volume (<see cref="VolumeDetailView"/>) and the form
/// "Neues Volume" (<see cref="VolumeForm"/>). The list follows the events of the engine (volumes, and containers for what uses them).
/// </summary>
public sealed class VolumesPage : UserControl, IEnginePage
{
    private static readonly string[] Filters = ["Alle", "In Verwendung", "Unbenutzt", "Anonym"];
    private static readonly string[] Sorts = ["Nach Name", "Nach Größe", "Zuletzt angelegt"];

    private readonly ListToolbar _toolbar = new("Volumes suchen", Filters, Sorts);
    private readonly CheckBox _sizes = new() { Content = "Größen messen" };
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _openButton = PageLayout.Button("eye", "Öffnen");
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly Button _pruneButton = PageLayout.Button("broom", "Aufräumen …");
    private readonly Control _listView;
    private readonly VolumeDetailView _details;
    private readonly VolumeForm _form;
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private List<VolumeInfo> _volumes = [];
    private CancellationTokenSource? _loading;

    public VolumesPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        ToolTip.SetTip(_sizes, "Fragt Docker nach dem Platz jedes Volumes (docker system df) – bei vielen Daten dauert das.");
        _table = new DataTable(
        [
            new TableColumn("Name", new GridLength(3, GridUnitType.Star), row => NameCell((VolumeInfo)row)),
            new TableColumn("Treiber", new GridLength(100), row => DataTable.Text(((VolumeInfo)row).Driver, muted: true)),
            new TableColumn("Größe", new GridLength(100), row => DataTable.Text(SizeText((VolumeInfo)row), muted: ((VolumeInfo)row).Size < 0)),
            new TableColumn("Verwendet von", new GridLength(3, GridUnitType.Star), row => DataTable.Text(UsersText((VolumeInfo)row), muted: true)),
            new TableColumn("Angelegt", new GridLength(120), row => DataTable.Text(((VolumeInfo)row).Created is { } created ? Texts.Ago(created) : "–", muted: true)),
        ], "Volumes")
        {
            KeyOf = row => ((VolumeInfo)row).Name,
            EmptyText = "Keine Volumes. Ein Volume behält Daten eines Containers, auch wenn der Container gelöscht wird – lege eines mit „Neues Volume“ an.",
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, row) => ShowDetails(((VolumeInfo)row).Name);

        _details = new VolumeDetailView();
        _details.Closed += (_, _) => ShowList();
        _form = new VolumeForm();
        _form.Closed += (_, name) =>
        {
            ShowList();
            if (name is not null)
            {
                ShowDetails(name);
            }
        };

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

    public VolumeForm Form => _form;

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

    /// <summary>The form "Neues Volume".</summary>
    public void ShowNew()
    {
        Content = _form;
        _form.Load();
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
            ? $"{Texts.Count(_volumes.Count, "Volume", "Volumes")} · {unused} unbenutzt{(_volumes.Any(volume => volume.Size >= 0) ? $" · {Ui.FormatSize(measured)}" : "")}"
            : $"{list.Count} von {_volumes.Count} Volumes";
        UpdateActions();
    }

    private Control BuildList()
    {
        var newButton = PageLayout.Primary("plus", "Neues Volume");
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
            "Volumes behalten die Daten der Container – auch wenn ein Container gelöscht und neu angelegt wird. Anonyme Volumes legt Docker selbst für ein Image an.",
            _toolbar, _message, _table, actions, _count);
    }

    private List<VolumeInfo> Selected() => _table.SelectedItems.OfType<VolumeInfo>().ToList();

    private void UpdateActions()
    {
        var selected = Selected();
        var canChange = AccessGuard.CanChange;
        _openButton.IsEnabled = selected.Count == 1;
        _deleteButton.IsEnabled = canChange && selected.Count > 0 && selected.All(volume => volume.UsedBy.Count == 0);
        ToolTip.SetTip(_deleteButton, selected.Any(volume => volume.UsedBy.Count > 0) ? "Ein Volume in Verwendung lässt sich erst löschen, wenn seine Container gelöscht sind." : null);
        _pruneButton.IsEnabled = canChange && _volumes.Any(volume => volume.UsedBy.Count == 0);
    }

    private async Task DeleteAsync()
    {
        var selected = Selected();
        if (selected.Count == 0)
        {
            return;
        }

        var what = selected.Count == 1 ? $"„{Short(selected[0].Name)}“" : $"{selected.Count} Volumes";
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), selected.Count == 1 ? "Volume löschen?" : "Volumes löschen?",
                $"{what} {(selected.Count == 1 ? "wird" : "werden")} gelöscht – mit allen Daten darin. Das lässt sich nicht rückgängig machen.",
                "Löschen", isDestructive: true))
        {
            return;
        }

        try
        {
            await VolumeService.RemoveAsync(selected.Select(volume => volume.Name).ToList());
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
        var unused = _volumes.Where(volume => volume.UsedBy.Count == 0).ToList();
        var allUnused = await VolumePruneDialog.AskAsync(Ui.WindowOf(this), unused.Count(volume => volume.IsAnonymous), unused.Count);
        if (allUnused is not { } all)
        {
            return;
        }

        try
        {
            var result = await VolumeService.PruneAsync(all);
            _message.Show($"{Texts.Count(result.Count, "Volume", "Volumes")} entfernt, {Ui.FormatSize(result.SpaceReclaimed)} frei.", InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync();
    }

    private static Control NameCell(VolumeInfo volume) => volume.IsAnonymous
        ? DataTable.TwoLines(Short(volume.Name), "Anonym", "hard-drive").With(cell => ToolTip.SetTip(cell, volume.Name))
        : DataTable.TwoLines(volume.Name, volume.Stack.Length > 0 ? $"Stack {volume.Stack}" : "", "hard-drive"); // the driver has a column of its own

    /// <summary>The size, or "–" while it is not measured.</summary>
    internal static string SizeText(VolumeInfo volume) => volume.Size >= 0 ? Ui.FormatSize(volume.Size) : "–";

    private static string UsersText(VolumeInfo volume) => volume.UsedBy.Count == 0 ? "–" : string.Join(", ", volume.UsedBy.Order(StringComparer.OrdinalIgnoreCase));

    /// <summary>An anonymous volume's 64 hex digits shortened to 12 (like an id).</summary>
    internal static string Short(string name) => name.Length == 64 && name.All(char.IsAsciiHexDigit) ? name[..12] : name;
}
