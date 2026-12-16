using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock.Pages;

/// <summary>
/// "Im Docker Hub suchen": the toolbar above the results (the search term – Enter or "Suchen" asks the Hub –, the filter Alle / Nur offizielle,
/// the sort), the results (name, description, stars, official), the buttons Ziehen (with the progress below the table), Ausführen and Zurück.
/// The engine searches (docker search), so it also works where only the engine reaches the Hub. Filter and sort work on the results already
/// loaded; typing alone does not ask the Hub.
/// </summary>
public sealed class HubSearchView : UserControl
{
    /// <summary>The filters of the toolbar: everything, or only the images Docker keeps itself.</summary>
    public static string[] Filters => [T("Alle", "All"), T("Nur offizielle", "Official only")];

    /// <summary>The sorts of the toolbar: official first, then by stars (the Hub's own order), by stars, by name.</summary>
    public static string[] Sorts => [T("Offizielle zuerst", "Official first"), T("Nach Sternen", "By stars"), T("Nach Name", "By name")];

    private readonly ListToolbar _toolbar = new(T("z. B. postgres, nginx, grafana/grafana", "e.g. postgres, nginx, grafana/grafana"), Filters, Sorts);
    private readonly Button _searchButton = PageLayout.Button("search", T("Suchen", "Search"));
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly ProgressBar _progress = new() { Maximum = 1, IsVisible = false, Height = 6, MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _progressText = new() { IsVisible = false };
    private readonly Button _pullButton = PageLayout.Primary("download", T("Ziehen", "Pull"));
    private readonly Button _runButton = PageLayout.Button("play", T("Ausführen", "Run"));
    private CancellationTokenSource? _working;
    private CancellationTokenSource? _searching;
    private IReadOnlyList<HubImage> _results = [];

    public HubSearchView()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _progress.Themed("MatProgress");
        _progressText.Themed("MatText.Muted");
        AutomationProperties.SetName(_toolbar.Search, T("Suchbegriff", "Search term"));
        _table = new DataTable(
        [
            new TableColumn("Name", new GridLength(2, GridUnitType.Star), row => row is HubImage image ? DataTable.TwoLines(image.Name, "", "image") : new Panel()),
            new TableColumn(T("Beschreibung", "Description"), new GridLength(4, GridUnitType.Star), row => row is HubImage image ? DataTable.Text(image.Description.Length > 0 ? image.Description : "–", muted: true) : new Panel()),
            new TableColumn(T("Sterne", "Stars"), new GridLength(100), row => row is HubImage image ? DataTable.Text(Ui.FormatCount(image.Stars)) : new Panel()),
            new TableColumn(T("Offiziell", "Official"), new GridLength(110), row => row is HubImage { IsOfficial: true } ? DataTable.Badge(T("Offiziell", "Official")) : DataTable.Text("–", muted: true)),
        ], T("Suchergebnisse", "Search results"))
        {
            KeyOf = row => row is HubImage image ? image.Name : row,
            EmptyText = T("Suche nach einem Namen – etwa „postgres“ oder „grafana“.", "Search for a name – such as “postgres” or “grafana”."),
        };
        _table.List.SelectionMode = SelectionMode.Single;
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += async (_, _) => await PullAsync();

        _toolbar.Search.KeyDown += async (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter)
            {
                e.Handled = true;
                await SearchAsync();
            }
        };
        _searchButton.Click += async (_, _) => await SearchAsync();
        _toolbar.AddExtra(_searchButton);
        _toolbar.Changed += (_, _) => Show();
        _pullButton.Click += async (_, _) => await PullAsync();
        _runButton.Click += (_, _) =>
        {
            if (_table.SelectedItem is HubImage image)
            {
                (Ui.WindowOf(this) as MainWindow)?.ShowRunForm(new RunSpec { Image = image.Name });
            }
        };
        var back = PageLayout.Back();
        back.Click += (_, _) =>
        {
            _working?.Cancel();
            _searching?.Cancel();
            Closed?.Invoke(this, null);
        };

        var body = new DockPanel();
        var progress = new StackPanel { Spacing = 6, Margin = new Thickness(0, 10, 0, 0), Children = { _progressText, _progress } };
        DockPanel.SetDock(progress, Dock.Bottom);
        body.Children.Add(progress);
        body.Children.Add(_table);
        Content = PageLayout.List(T("Im Docker Hub suchen", "Search Docker Hub"),
            T("Findet Images im Docker Hub. „Offiziell“ sind die Images, die Docker selbst pflegt. Ziehen lädt das Image auf die Engine; Ausführen startet gleich einen Container.",
                "Finds images in Docker Hub. “Official” are the images Docker maintains itself. Pull loads the image onto the engine; Run starts a container right away."),
            _toolbar, _message, body, new ActionBar { Children = { _pullButton, _runButton, back } }, _count);
        UpdateActions();
    }

    /// <summary>The view was left (the reference pulled, or null).</summary>
    public event EventHandler<string?>? Closed;

    public TextBox TermBox => _toolbar.Search;

    public ListToolbar Toolbar => _toolbar;

    public Button SearchButton => _searchButton;

    public DataTable Table => _table;

    public InfoBar Message => _message;

    public Button PullButton => _pullButton;

    public IReadOnlyList<HubImage> Results => _table.Items.OfType<HubImage>().ToList();

    public void Load()
    {
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _progress.IsVisible = _progressText.IsVisible = false;
        UpdateActions();
        Dispatcher.UIThread.Post(() => _toolbar.Search.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>Searches the Hub; a newer search (Enter again) replaces one still running, whose answer is dropped.</summary>
    public async Task SearchAsync()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        _searching?.Cancel();
        var searching = _searching = new CancellationTokenSource();
        var term = _toolbar.SearchText;
        _searchButton.IsEnabled = false;
        try
        {
            var results = await ImageService.SearchAsync(term, searching.Token);
            if (_searching != searching)
            {
                return;
            }

            _results = results;
            _table.EmptyText = F("Nichts gefunden für „{0}“.", "Nothing found for “{0}”.", term);
            Show();
        }
        catch (OperationCanceledException)
        {
        }
        catch (BusinessException exception) when (_searching == searching)
        {
            PageLayout.ShowError(this, null, _message, exception);
        }
        catch (BusinessException)
        {
            // a newer search replaced this one: its error does not matter any more
        }
        finally
        {
            if (_searching == searching)
            {
                _searching = null;
                _searchButton.IsEnabled = true;
                UpdateActions();
            }

            searching.Dispose();
        }
    }

    /// <summary>Pulls the selected image ("latest"), the progress below the table; then back to the list.</summary>
    public async Task PullAsync()
    {
        if (_table.SelectedItem is not HubImage image || _working is not null || !AccessGuard.CanChange)
        {
            return;
        }

        _message.Hide();
        var working = _working = new CancellationTokenSource();
        UpdateActions();
        _progress.Value = 0;
        _progress.IsVisible = _progressText.IsVisible = true;
        _progressText.Text = F("Ziehe „{0}“ …", "Pulling “{0}” …", image.Name);
        try
        {
            var progress = new Progress<PullProgress>(step =>
            {
                _progress.Value = step.Overall;
                _progressText.Text = step.LayerId is null ? step.Status : $"{step.Status} {step.LayerId}";
            });
            await ImageService.PullAsync(image.Name, progress, working.Token);
            _progress.IsVisible = _progressText.IsVisible = false;
            Closed?.Invoke(this, ImageService.Normalize(image.Name));
        }
        catch (OperationCanceledException)
        {
            _progress.IsVisible = _progressText.IsVisible = false;
        }
        catch (BusinessException exception)
        {
            _progress.IsVisible = _progressText.IsVisible = false;
            _message.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            _working = null;
            UpdateActions();
        }
    }

    /// <summary>The loaded results through the filter and in the order of the toolbar.</summary>
    private void Show()
    {
        var shown = _toolbar.FilterIndex == 1 ? _results.Where(image => image.IsOfficial) : _results;
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderByDescending(image => image.Stars).ThenBy(image => image.Name, StringComparer.OrdinalIgnoreCase),
            2 => shown.OrderBy(image => image.Name, StringComparer.OrdinalIgnoreCase),
            _ => shown.OrderByDescending(image => image.IsOfficial).ThenByDescending(image => image.Stars),
        };

        var list = shown.ToList();
        _table.Items = list.Cast<object>().ToList();
        _count.Text = list.Count == _results.Count
            ? Texts.Count(_results.Count, T("Treffer", "result"), T("Treffer", "results"))
            : F("{0} von {1} Treffern", "{0} of {1} results", list.Count, _results.Count);
        UpdateActions();
    }

    private void UpdateActions()
    {
        var chosen = _table.SelectedItem is HubImage;
        var canChange = AccessGuard.CanChange;
        _pullButton.IsEnabled = chosen && canChange && _working is null;
        _runButton.IsEnabled = chosen && canChange && _working is null;
    }
}
