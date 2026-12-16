using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>
/// "Images": the images of the engine shown, one row per tag (an untagged image is one row "&lt;none&gt;") – the toolbar above the table (search,
/// use, sort), the actions below (Image ziehen, Ausführen, Öffnen, Taggen, Hochladen, Bauen, Im Docker Hub suchen … Löschen, Aufräumen), the details
/// of one image (<see cref="ImageDetailView"/>) and the forms of the page: pull (<see cref="PullForm"/>), tag (<see cref="TagForm"/>), build
/// (<see cref="BuildForm"/>) and the search in Docker Hub (<see cref="HubSearchView"/>). The list follows the events of the engine.
/// </summary>
public sealed class ImagesPage : UserControl, IEnginePage
{
    private static string[] Filters => [T("Alle Images", "All images"), T("In Verwendung", "In use"), T("Unbenutzt", "Unused"), T("Ohne Tag", "Without a tag")];
    private static string[] Sorts => [T("Nach Name", "By name"), T("Nach Größe", "By size"), T("Zuletzt erstellt", "Newest first")];

    private readonly ListToolbar _toolbar = new(T("Images suchen", "Search images"), Filters, Sorts);
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _pullButton = PageLayout.Primary("download", T("Image ziehen …", "Pull an image …"));
    private readonly Button _runButton = PageLayout.Button("play", T("Ausführen", "Run"));
    private readonly Button _openButton = PageLayout.Button("eye", T("Öffnen", "Open"));
    private readonly Button _tagButton = PageLayout.Button("tag", T("Taggen …", "Tag …"));
    private readonly Button _pushButton = PageLayout.Button("upload", T("Hochladen", "Push"));
    private readonly Button _buildButton = PageLayout.Button("wrench", T("Bauen …", "Build …"));
    private readonly Button _hubButton = PageLayout.Button("search", T("Im Docker Hub suchen …", "Search Docker Hub …"));
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly Button _pruneButton = PageLayout.Button("broom", T("Aufräumen …", "Clean up …"));
    private readonly Control _listView;
    private readonly ImageDetailView _details = new();
    private readonly PullForm _pullForm = new();
    private readonly TagForm _tagForm = new();
    private readonly BuildForm _buildForm = new();
    private readonly HubSearchView _hubSearch = new();
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private List<ImageInfo> _images = [];
    private CancellationTokenSource? _loading;
    private Control? _tagReturn;
    private string? _selectAfterLoad;
    private bool _loadFailed;

    public ImagesPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn("Repository", new GridLength(4, GridUnitType.Star), row => row is ImageRow image ? DataTable.TwoLines(image.Repository, image.Info.ShortId, "image") : new Panel()),
            new TableColumn("Tag", new GridLength(2, GridUnitType.Star), row => row is ImageRow image ? DataTable.Text(image.Tag, muted: image.Info.IsDangling) : new Panel()),
            new TableColumn(T("Größe", "Size"), new GridLength(110), row => row is ImageRow image ? DataTable.Text(Ui.FormatSize(image.Info.Size)) : new Panel()),
            new TableColumn(T("Erstellt", "Created"), new GridLength(130), row => row is ImageRow image ? DataTable.Text(Texts.Ago(image.Info.Created), muted: true) : new Panel()),
            new TableColumn(T("Verwendung", "Usage"), new GridLength(160), row => row is ImageRow image ? UseCell(image.Info) : new Panel()),
        ], "Images")
        {
            KeyOf = row => row is ImageRow image ? image.Key : row,
            EmptyText = T("Keine Images. Ziehe eines mit „Image ziehen“, suche im Docker Hub oder baue eines aus einem Ordner mit Dockerfile.",
                "No images. Pull one with “Pull an image”, search Docker Hub or build one from a folder with a Dockerfile."),
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, row) =>
        {
            if (row is ImageRow image)
            {
                ShowDetails(image.Info.Id, image.Reference);
            }
        };

        _details.Closed += (_, _) => ShowList();
        _details.TagRequested += (_, request) => ShowTag(request.Image, request.Reference, returnTo: _details);
        _pullForm.Closed += (_, reference) => ShowList(reference, reference is null ? null : F("„{0}“ wurde gezogen.", "“{0}” was pulled.", reference));
        _tagForm.Closed += (_, reference) =>
        {
            if (_tagReturn == _details && reference is not null)
            {
                Content = _details;
                _details.Refresh();
                _details.Message.Show(F("Das Image heißt jetzt auch „{0}“.", "The image is now also called “{0}”.", reference), InfoSeverity.Success);
            }
            else if (_tagReturn == _details)
            {
                Content = _details;
            }
            else
            {
                ShowList(reference, reference is null ? null : F("Das Image heißt jetzt auch „{0}“.", "The image is now also called “{0}”.", reference));
            }
        };
        _buildForm.Closed += (_, reference) => ShowList(reference, null);
        _hubSearch.Closed += (_, reference) => ShowList(reference, reference is null ? null : F("„{0}“ wurde gezogen.", "“{0}” was pulled.", reference));

        _toolbar.Changed += (_, _) => Show();
        _listView = BuildList();
        Content = _listView;

        _refreshTimer.Tick += async (_, _) =>
        {
            _refreshTimer.Stop();
            if (Content == _listView)
            {
                await LoadAsync();
            }
            else if (Content == _details)
            {
                _details.Refresh();
            }
        };
        EngineEvents.Happened += (_, engineEvent) =>
        {
            if (engineEvent.Type == "image")
            {
                Ui.Post(ScheduleRefresh);
            }
        };
        EngineService.StatusChanged += (_, _) => Ui.Post(ScheduleRefresh);
    }

    public DataTable Table => _table;

    public ListToolbar Toolbar => _toolbar;

    public InfoBar Message => _message;

    public ImageDetailView Details => _details;

    public PullForm PullForm => _pullForm;

    public TagForm TagForm => _tagForm;

    public BuildForm BuildForm => _buildForm;

    public HubSearchView HubSearch => _hubSearch;

    public Button RunButton => _runButton;

    public Button TagButton => _tagButton;

    public Button PushButton => _pushButton;

    public Button DeleteButton => _deleteButton;

    /// <summary>The images loaded last (tests).</summary>
    public IReadOnlyList<ImageInfo> Images => _images;

    /// <summary>The rows shown (after search, filter and sort).</summary>
    public IReadOnlyList<ImageRow> Rows => _table.Items.OfType<ImageRow>().ToList();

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

    /// <summary>The list again; <paramref name="select"/> (a reference) is chosen once loaded, <paramref name="success"/> shows above it.</summary>
    public void ShowList(string? select = null, string? success = null)
    {
        _details.Leave();
        Content = _listView;
        if (success is not null)
        {
            _message.Show(success, InfoSeverity.Success);
        }

        _selectAfterLoad = select;
        _ = LoadAsync();
    }

    /// <summary>The details of an image (by id or reference).</summary>
    public void ShowDetails(string imageId) => ShowDetails(imageId, null);

    public void ShowDetails(string imageId, string? reference)
    {
        Content = _details;
        _details.Load(imageId, reference);
    }

    /// <summary>The form "Image ziehen" (with a reference filled in when given).</summary>
    public void ShowPull(string? reference = null)
    {
        _details.Leave();
        Content = _pullForm;
        _pullForm.Load(reference);
    }

    /// <summary>The form "Image taggen" for an image (the tag it was chosen by).</summary>
    public void ShowTag(ImageInfo image, string reference, Control? returnTo = null)
    {
        _tagReturn = returnTo;
        Content = _tagForm;
        _tagForm.Load(image, reference);
    }

    public void ShowBuild()
    {
        _details.Leave();
        Content = _buildForm;
        _buildForm.Load();
    }

    public void ShowHubSearch()
    {
        _details.Leave();
        Content = _hubSearch;
        _hubSearch.Load();
    }

    /// <summary>Loads the images of the engine (an older load still running is dropped).</summary>
    public async Task LoadAsync()
    {
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        try
        {
            var images = await ImageService.ListAsync(loading.Token);
            if (loading.IsCancellationRequested)
            {
                return;
            }

            _images = images;
            if (_loadFailed)
            {
                _loadFailed = false;
                _message.Hide();
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (BusinessException exception)
        {
            _images = [];
            _loadFailed = true;
            _message.Show(exception.Message, InfoSeverity.Warning);
        }

        Show();
        if (_selectAfterLoad is { } select)
        {
            _selectAfterLoad = null;
            var normalized = ImageService.Normalize(select);
            if (Rows.FirstOrDefault(row => row.Reference == normalized || row.Reference == select || row.Info.Id == select) is { } row)
            {
                _table.SelectedItem = row;
            }
        }
    }

    /// <summary>docker image prune: the untagged images, or every image no container uses (after asking).</summary>
    public async Task PruneAsync(bool allUnused, bool ask = true)
    {
        var count = allUnused ? _images.Count(image => image.Containers == 0) : _images.Count(image => image.IsDangling && image.Containers <= 0);
        var (title, text) = allUnused
            ? (T("Unbenutzte Images entfernen?", "Remove unused images?"),
                F("{0} gelöscht – auch solche mit Tag. Sie lassen sich wieder ziehen.", "{0} deleted – also ones with a tag. They can be pulled again.",
                    Texts.Count(count, T("Image, das kein Container verwendet, wird", "image no container uses will be"), T("Images, die kein Container verwendet, werden", "images no container uses will be"))))
            : (T("Images ohne Tag entfernen?", "Remove images without a tag?"),
                F("{0} gelöscht (Reste älterer Versionen nach einem Pull oder Build). Images mit Tag bleiben.", "{0} deleted (leftovers of older versions after a pull or build). Images with a tag stay.",
                    Texts.Count(count, T("Image ohne Tag wird", "image without a tag will be"), T("Images ohne Tag werden", "images without a tag will be"))));
        if (ask && !await ConfirmDialog.AskAsync(Ui.WindowOf(this), title, text, T("Entfernen", "Remove"), isDestructive: true))
        {
            return;
        }

        try
        {
            var result = await ImageService.PruneAsync(allUnused);
            _message.Show(F("{0} entfernt, {1} frei.", "{0} removed, {1} freed.", Texts.Count(result.Count, T("Image", "image"), T("Images", "images")), Ui.FormatSize(result.SpaceReclaimed)), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync();
    }

    private void ScheduleRefresh()
    {
        if ((Content != _listView && Content != _details) || !IsVisible)
        {
            return;
        }

        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    /// <summary>The rows (one per tag) after search, filter and sort.</summary>
    private void Show()
    {
        IEnumerable<ImageRow> shown = _images.SelectMany(ImageRow.Of).Where(row => _toolbar.Matches(row.Repository, row.Tag, row.Info.ShortId, row.Reference));
        shown = _toolbar.FilterIndex switch
        {
            1 => shown.Where(row => row.Info.Containers > 0),
            2 => shown.Where(row => row.Info.Containers == 0),
            3 => shown.Where(row => row.Info.IsDangling),
            _ => shown,
        };
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderByDescending(row => row.Info.Size).ThenBy(row => row.Reference, StringComparer.OrdinalIgnoreCase),
            2 => shown.OrderByDescending(row => row.Info.Created).ThenBy(row => row.Reference, StringComparer.OrdinalIgnoreCase),
            _ => shown.OrderBy(row => row.Info.IsDangling).ThenBy(row => row.Repository, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.Tag, StringComparer.OrdinalIgnoreCase),
        };

        var rows = shown.ToList();
        var total = _images.Sum(image => Math.Max(1, image.Tags.Count));
        _table.Items = rows.Cast<object>().ToList();
        _count.Text = rows.Count == total
            ? $"{Texts.Count(total, T("Image", "image"), T("Images", "images"))} · {Ui.FormatSize(_images.Sum(image => image.Size))}"
            : F("{0} von {1} Images", "{0} of {1} images", rows.Count, total);
        UpdateActions();
    }

    private Control BuildList()
    {
        _pullButton.Click += (_, _) => ShowPull();
        _runButton.Click += (_, _) =>
        {
            if (SelectedRows() is [var row])
            {
                (Ui.WindowOf(this) as MainWindow)?.ShowRunForm(new RunSpec { Image = row.RunReference });
            }
        };
        _openButton.Click += (_, _) =>
        {
            if (SelectedRows() is [var row])
            {
                ShowDetails(row.Info.Id, row.Reference);
            }
        };
        _tagButton.Click += (_, _) =>
        {
            if (SelectedRows() is [var row])
            {
                ShowTag(row.Info, row.Reference);
            }
        };
        _pushButton.Click += async (_, _) =>
        {
            if (SelectedRows() is [{ Reference.Length: > 0 } row])
            {
                await ImageActions.PushAsync(this, _message, row.Reference);
            }
        };
        _buildButton.Click += (_, _) => ShowBuild();
        _hubButton.Click += (_, _) => ShowHubSearch();
        _deleteButton.Click += async (_, _) => await DeleteAsync();
        _pruneButton.Click += (_, _) => OpenPruneMenu();

        var actions = new ActionBar { Children = { _pullButton, _runButton, _openButton, _tagButton, _pushButton, _buildButton, _hubButton, _deleteButton, _pruneButton } };
        return PageLayout.List("Images",
            T("Die Images der gewählten Engine – eine Zeile je Tag. Aus einem Image startest du einen Container; Images ohne Tag sind Reste älterer Versionen und lassen sich aufräumen.",
                "The images of the chosen engine – one row per tag. From an image you start a container; images without a tag are leftovers of older versions and can be cleaned up."),
            _toolbar, _message, _table, actions, _count);
    }

    /// <summary>"Aufräumen …": only the untagged images, or every image no container uses.</summary>
    private void OpenPruneMenu()
    {
        var menu = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedLeft };
        var dangling = new MenuItem { Header = T("Images ohne Tag entfernen …", "Remove images without a tag …"), Icon = new MatIcon { Icon = "broom", Size = 14 } };
        dangling.Click += async (_, _) => await PruneAsync(allUnused: false);
        var unused = new MenuItem { Header = T("Alle unbenutzten Images entfernen …", "Remove all unused images …"), Icon = new MatIcon { Icon = "trash", Size = 14 } };
        unused.Click += async (_, _) => await PruneAsync(allUnused: true);
        menu.Items.Add(dangling);
        menu.Items.Add(unused);
        menu.ShowAt(_pruneButton);
    }

    private List<ImageRow> SelectedRows() => _table.SelectedItems.OfType<ImageRow>().ToList();

    private void UpdateActions()
    {
        var selected = SelectedRows();
        var canChange = AccessGuard.CanChange;
        var one = selected.Count == 1;
        _pullButton.IsEnabled = _buildButton.IsEnabled = canChange;
        _runButton.IsEnabled = one && canChange;
        _openButton.IsEnabled = one;
        _tagButton.IsEnabled = one && canChange;
        _pushButton.IsEnabled = one && canChange && !selected[0].Info.IsDangling;
        _deleteButton.IsEnabled = canChange && selected.Count > 0;
        _pruneButton.IsEnabled = canChange && _images.Count > 0;
    }

    private async Task DeleteAsync()
    {
        var selected = SelectedRows();
        if (selected.Count == 0)
        {
            return;
        }

        var what = selected.Count == 1 ? ContainersPage.Quoted(selected[0].Name) : F("{0} Images", "{0} images", selected.Count);
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Images löschen?", "Delete images?"),
                selected.Count == 1
                    ? F("{0} wird gelöscht. Hat ein Image noch weitere Tags, verliert es nur den gewählten.", "{0} will be deleted. If an image has more tags, it only loses the chosen one.", what)
                    : F("{0} werden gelöscht. Hat ein Image noch weitere Tags, verliert es nur den gewählten.", "{0} will be deleted. If an image has more tags, it only loses the chosen one.", what),
                T("Löschen", "Delete"), isDestructive: true))
        {
            return;
        }

        var used = selected.Where(row => row.Info.Containers > 0).Select(row => row.Name).Distinct().ToList();
        var force = false;
        if (used.Count > 0)
        {
            var names = string.Join(", ", used.Select(ContainersPage.Quoted));
            if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Image wird verwendet", "Image is in use"),
                    used.Count == 1
                        ? F("{0} wird noch von Containern verwendet. „Erzwingen“ löscht trotzdem – gestoppte Container behalten ihr Image bis zum Löschen, laufende verhindern es weiterhin.",
                            "{0} is still used by containers. “Force” deletes it anyway – stopped containers keep their image until they are deleted, running ones still prevent it.", names)
                        : F("{0} werden noch von Containern verwendet. „Erzwingen“ löscht trotzdem – gestoppte Container behalten ihr Image bis zum Löschen, laufende verhindern es weiterhin.",
                            "{0} are still used by containers. “Force” deletes them anyway – stopped containers keep their image until they are deleted, running ones still prevent it.", names),
                    T("Erzwingen", "Force"), isDestructive: true))
            {
                return;
            }

            force = true;
        }

        _message.Show($"{what} …", InfoSeverity.Info);
        try
        {
            await ImageService.RemoveAsync(selected.Select(row => row.DeleteReference).ToList(), force);
            _message.Show(selected.Count == 1 ? F("{0} wurde gelöscht.", "{0} was deleted.", what) : F("{0} wurden gelöscht.", "{0} were deleted.", what), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        await LoadAsync();
    }

    /// <summary>"In Verwendung · 2" as a badge, or a muted dash.</summary>
    internal static Control UseCell(ImageInfo image) => image.Containers > 0
        ? DataTable.Badge(F("In Verwendung · {0}", "In use · {0}", image.Containers))
        : DataTable.Text("–", muted: true);

    /// <summary>A tag of an image in the table (an untagged image: one row with an empty <see cref="Reference"/>).</summary>
    public sealed record ImageRow(ImageInfo Info, string Reference)
    {
        public string Repository => Reference.Length == 0 ? "<none>" : ImageInfo.SplitTag(Reference).Repository;

        public string Tag => Reference.Length == 0 ? "<none>" : ImageInfo.SplitTag(Reference).Tag;

        /// <summary>The tag, or the short id of an untagged image.</summary>
        public string Name => Reference.Length > 0 ? Reference : Info.ShortId;

        /// <summary>What a container is started from: the tag, or the id.</summary>
        public string RunReference => Reference.Length > 0 ? Reference : Info.Id;

        /// <summary>What "Löschen" removes: the tag (the image goes with its last tag), or the image itself.</summary>
        public string DeleteReference => Reference.Length > 0 ? Reference : Info.Id;

        public string Key => Info.Id + "|" + Reference;

        public static IEnumerable<ImageRow> Of(ImageInfo image) => image.IsDangling
            ? [new ImageRow(image, "")]
            : image.Tags.Where(tag => tag != "<none>:<none>").Select(tag => new ImageRow(image, tag));
    }
}

/// <summary>What the list and the details of an image both do.</summary>
internal static class ImageActions
{
    /// <summary>Asks, then pushes a tag to its registry with the progress in <paramref name="message"/> (no account: the error says where to add one).</summary>
    public static async Task PushAsync(Control owner, InfoBar message, string reference)
    {
        var registry = RegistryService.RegistryOf(reference);
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(owner), T("Image hochladen?", "Push image?"),
                F("„{0}“ wird zu {1} hochgeladen – mit dem Registry-Konto, das dafür eingerichtet ist (Registries).",
                    "“{0}” will be pushed to {1} – with the registry account set up for it (Registries).", reference, registry), T("Hochladen", "Push")))
        {
            return;
        }

        message.Show(F("„{0}“ wird hochgeladen …", "Pushing “{0}” …", reference), InfoSeverity.Info);
        try
        {
            var progress = new Progress<PullProgress>(step =>
                message.Show(F("„{0}“ wird hochgeladen … {1}{2} ({3:0%})", "Pushing “{0}” … {1}{2} ({3:0%})", reference, step.Status, step.LayerId is null ? "" : " " + step.LayerId, step.Overall),
                    InfoSeverity.Info));
            await ImageService.PushAsync(reference, progress);
            message.Show(F("„{0}“ wurde zu {1} hochgeladen.", "“{0}” was pushed to {1}.", reference, registry), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            message.Show(exception.Message, InfoSeverity.Error);
        }
    }
}
