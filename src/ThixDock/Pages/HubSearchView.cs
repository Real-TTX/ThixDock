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
/// "Im Docker Hub suchen": a search term and "Suchen" above the results (name, description, stars, official), the buttons Ziehen (with the
/// progress below the table), Ausführen and Zurück. The engine searches (docker search), so it also works where only the engine reaches the Hub.
/// </summary>
public sealed class HubSearchView : UserControl
{
    private readonly TextBox _term = new() { Watermark = "z. B. postgres, nginx, grafana/grafana", Theme = Ui.Theme("MatSearchBox") };
    private readonly Button _searchButton = PageLayout.Button("search", "Suchen");
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly ProgressBar _progress = new() { Maximum = 1, IsVisible = false, Height = 6, MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _progressText = new() { IsVisible = false };
    private readonly Button _pullButton = PageLayout.Primary("download", "Ziehen");
    private readonly Button _runButton = PageLayout.Button("play", "Ausführen");
    private CancellationTokenSource? _working;
    private CancellationTokenSource? _searching;

    public HubSearchView()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _progress.Themed("MatProgress");
        _progressText.Themed("MatText.Muted");
        AutomationProperties.SetName(_term, "Suchbegriff");
        _table = new DataTable(
        [
            new TableColumn("Name", new GridLength(2, GridUnitType.Star), row => row is HubImage image ? DataTable.TwoLines(image.Name, "", "image") : new Panel()),
            new TableColumn("Beschreibung", new GridLength(4, GridUnitType.Star), row => row is HubImage image ? DataTable.Text(image.Description.Length > 0 ? image.Description : "–", muted: true) : new Panel()),
            new TableColumn("Sterne", new GridLength(100), row => row is HubImage image ? DataTable.Text(Ui.FormatCount(image.Stars)) : new Panel()),
            new TableColumn("Offiziell", new GridLength(110), row => row is HubImage { IsOfficial: true } ? DataTable.Badge("Offiziell") : DataTable.Text("–", muted: true)),
        ], "Suchergebnisse")
        {
            KeyOf = row => row is HubImage image ? image.Name : row,
            EmptyText = "Suche nach einem Namen – etwa „postgres“ oder „grafana“.",
        };
        _table.List.SelectionMode = SelectionMode.Single;
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += async (_, _) => await PullAsync();

        _term.KeyDown += async (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter)
            {
                e.Handled = true;
                await SearchAsync();
            }
        };
        _searchButton.Click += async (_, _) => await SearchAsync();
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

        var searchRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 0, 0, 18) };
        _term.Width = 320;
        searchRow.Children.Add(FormFields.Field("", _term, "Term").With(field => field.Margin = new Thickness(0)));
        _searchButton.VerticalAlignment = VerticalAlignment.Top;
        searchRow.Children.Add(_searchButton);

        var body = new DockPanel();
        var progress = new StackPanel { Spacing = 6, Margin = new Thickness(0, 10, 0, 0), Children = { _progressText, _progress } };
        DockPanel.SetDock(progress, Dock.Bottom);
        body.Children.Add(progress);
        body.Children.Add(_table);
        Content = PageLayout.List("Im Docker Hub suchen",
            "Findet Images im Docker Hub. „Offiziell“ sind die Images, die Docker selbst pflegt. Ziehen lädt das Image auf die Engine; Ausführen startet gleich einen Container.",
            searchRow, _message, body, new ActionBar { Children = { _pullButton, _runButton, back } }, _count);
        UpdateActions();
    }

    /// <summary>The view was left (the reference pulled, or null).</summary>
    public event EventHandler<string?>? Closed;

    public TextBox TermBox => _term;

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
        Dispatcher.UIThread.Post(() => _term.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>Searches the Hub; a newer search (Enter again) replaces one still running, whose answer is dropped.</summary>
    public async Task SearchAsync()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        _searching?.Cancel();
        var searching = _searching = new CancellationTokenSource();
        var term = (_term.Text ?? "").Trim();
        _searchButton.IsEnabled = false;
        try
        {
            var results = await ImageService.SearchAsync(term, searching.Token);
            if (_searching != searching)
            {
                return;
            }

            _table.Items = results.OrderByDescending(image => image.IsOfficial).ThenByDescending(image => image.Stars).Cast<object>().ToList();
            _table.EmptyText = $"Nichts gefunden für „{term}“.";
            _count.Text = Texts.Count(results.Count, "Treffer", "Treffer");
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
        _progressText.Text = $"Ziehe „{image.Name}“ …";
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

    private void UpdateActions()
    {
        var chosen = _table.SelectedItem is HubImage;
        var canChange = AccessGuard.CanChange;
        _pullButton.IsEnabled = chosen && canChange && _working is null;
        _runButton.IsEnabled = chosen && canChange && _working is null;
    }
}
