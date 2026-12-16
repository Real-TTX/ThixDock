using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>Where a <see cref="FileBrowserView"/> reads and writes: a running container (<see cref="ContainerFileSource"/>) or a volume (<see cref="VolumeFileSource"/>).</summary>
public interface IFileSource
{
    /// <summary>What it is ("container:id", "volume:name"): a load of the same source keeps the folder shown.</summary>
    string Key { get; }

    /// <summary>Whether docker diff marks the entries (a container, not a volume).</summary>
    bool HasChanges { get; }

    /// <summary>Whether files can be uploaded and deleted in the browser (a volume takes them through its import).</summary>
    bool CanWrite { get; }

    Task<FileListing> ListAsync(string path, CancellationToken cancellationToken);

    Task DownloadAsync(string path, string targetFile, CancellationToken cancellationToken);

    Task<string> ReadTextAsync(string path, CancellationToken cancellationToken);

    Task UploadAsync(string directory, IReadOnlyList<string> files, CancellationToken cancellationToken);

    Task DeleteAsync(string path, CancellationToken cancellationToken);
}

/// <summary>The files of a running container.</summary>
public sealed class ContainerFileSource(string containerId) : IFileSource
{
    public string Key => "container:" + containerId;

    public bool HasChanges => true;

    public bool CanWrite => true;

    public Task<FileListing> ListAsync(string path, CancellationToken cancellationToken) => ContainerFileService.ListAsync(containerId, path, cancellationToken);

    public Task DownloadAsync(string path, string targetFile, CancellationToken cancellationToken) => ContainerFileService.DownloadAsync(containerId, path, targetFile, cancellationToken);

    public Task<string> ReadTextAsync(string path, CancellationToken cancellationToken) => ContainerFileService.ReadTextAsync(containerId, path, cancellationToken);

    public Task UploadAsync(string directory, IReadOnlyList<string> files, CancellationToken cancellationToken) =>
        ContainerFileService.UploadAsync(containerId, directory, files, cancellationToken);

    public Task DeleteAsync(string path, CancellationToken cancellationToken) => ContainerFileService.DeleteAsync(containerId, path, cancellationToken);
}

/// <summary>The data of a volume (read by a helper container; written through the import of the volume page).</summary>
public sealed class VolumeFileSource(string volume) : IFileSource
{
    public string Key => "volume:" + volume;

    public bool HasChanges => false;

    public bool CanWrite => false;

    public Task<FileListing> ListAsync(string path, CancellationToken cancellationToken) => VolumeService.ListFilesAsync(volume, path, cancellationToken);

    public Task DownloadAsync(string path, string targetFile, CancellationToken cancellationToken) => VolumeService.DownloadFileAsync(volume, path, targetFile, cancellationToken);

    public Task<string> ReadTextAsync(string path, CancellationToken cancellationToken) => VolumeService.ReadTextAsync(volume, path, cancellationToken);

    public Task UploadAsync(string directory, IReadOnlyList<string> files, CancellationToken cancellationToken) =>
        throw new BusinessException(T("Dateien kommen über „Importieren …“ in ein Volume.", "Files get into a volume through “Import …”."));

    public Task DeleteAsync(string path, CancellationToken cancellationToken) => throw new BusinessException(T("Ein Volume wird mit „Leeren …“ geleert.", "A volume is emptied with “Empty …”."));
}

/// <summary>
/// A file browser (the tab "Dateien" of a container, "Daten" of a volume; one code base): the path with "Nach oben" above, the toolbar (search,
/// filter, sort), the entries of the folder (folders first; changed and added ones marked), the actions below (Öffnen, Herunterladen …,
/// Hochladen …, Aktualisieren … Löschen); a small text file opens read-only in place of the list. Several of it work side by side.
/// </summary>
public sealed class FileBrowserView : UserControl
{
    private static string[] Sorts => [T("Nach Name", "By name"), T("Nach Größe", "By size"), T("Zuletzt geändert", "Last modified")];

    private readonly TextBox _path = new() { FontFamily = MatTheme.MonoFont() };
    private readonly Button _upButton = PageLayout.Button("arrow-up", T("Nach oben", "Up"));
    private readonly Button _goButton = PageLayout.Button("arrow-right", T("Öffnen", "Open"));
    private readonly ListToolbar _toolbar;
    private readonly InfoBar _note = new();
    private readonly InfoBar _message = new();
    private readonly DataTable _table;
    private readonly Button _openButton = PageLayout.Primary("folder-open", T("Öffnen", "Open"));
    private readonly Button _downloadButton = PageLayout.Button("download", T("Herunterladen …", "Download …"));
    private readonly Button _uploadButton = PageLayout.Button("upload", T("Hochladen …", "Upload …"));
    private readonly Button _refreshButton = PageLayout.Button("refresh", T("Aktualisieren", "Refresh"));
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly Grid _listPanel;
    private readonly TextBlock _viewerTitle = new() { VerticalAlignment = VerticalAlignment.Center, FontFamily = MatTheme.MonoFont() };
    private readonly LogView _viewer = new(T("Datei", "File"));
    private readonly Grid _viewerPanel;
    private IFileSource? _source;
    private FileListing? _listing;
    private CancellationTokenSource? _loading;
    private bool _busy;

    /// <summary>A browser; <paramref name="withChanges"/>: a column and a filter for what docker diff marks (a container, not a volume).</summary>
    public FileBrowserView(bool withChanges)
    {
        string[] filters = withChanges
            ? [T("Alle Einträge", "All entries"), T("Ordner", "Folders"), T("Dateien", "Files"), T("Geändert oder neu", "Changed or new")]
            : [T("Alle Einträge", "All entries"), T("Ordner", "Folders"), T("Dateien", "Files")];
        _toolbar = new ListToolbar(T("Dateien suchen", "Search files"), filters, Sorts);
        var columns = new List<TableColumn>
        {
            new TableColumn("Name", new GridLength(4, GridUnitType.Star), row => NameCell((FileEntry)row)),
            new TableColumn(T("Größe", "Size"), new GridLength(110), row => DataTable.Text(SizeText((FileEntry)row), muted: true), HorizontalAlignment.Right),
            new TableColumn(T("Rechte", "Permissions"), new GridLength(120), row => DataTable.Text(((FileEntry)row).ModeText, muted: true, mono: true)),
            new TableColumn(T("Geändert", "Modified"), new GridLength(150), row => DataTable.Text(((FileEntry)row).Modified is { } time ? Ui.FormatDateTime(time) : "–", muted: true)),
        };
        if (withChanges)
        {
            columns.Add(new TableColumn("Status", new GridLength(110), row => ChangeCell((FileEntry)row)));
        }

        _table = new DataTable(columns, T("Dateien", "Files"))
        {
            KeyOf = row => row is FileEntry entry ? entry.Path : row,
            EmptyText = T("Der Ordner ist leer.", "The folder is empty."),
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += async (_, row) =>
        {
            if (row is FileEntry entry)
            {
                await OpenAsync(entry);
            }
        };

        AutomationProperties.SetName(_path, T("Pfad", "Path"));
        _path.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await NavigateAsync(TypedPath());
            }
        };
        _upButton.Click += async (_, _) => await NavigateAsync(ContainerFileService.Parent(_listing?.Path ?? TypedPath()));
        _goButton.Click += async (_, _) => await NavigateAsync(TypedPath());
        _toolbar.Changed += (_, _) => Show();
        _openButton.Click += async (_, _) =>
        {
            if (_table.SelectedItem is FileEntry entry)
            {
                await OpenAsync(entry);
            }
        };
        _downloadButton.Click += async (_, _) => await DownloadAsync();
        _uploadButton.Click += async (_, _) => await UploadAsync();
        _refreshButton.Click += async (_, _) => await NavigateAsync(_listing?.Path ?? "/");
        _deleteButton.Click += async (_, _) => await DeleteAsync();

        var pathBar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 12, 0, 10) };
        _upButton.Margin = new Thickness(0, 0, 8, 0);
        _goButton.Margin = new Thickness(8, 0, 0, 0);
        pathBar.Children.Add(_upButton);
        Grid.SetColumn(_path, 1);
        pathBar.Children.Add(_path);
        Grid.SetColumn(_goButton, 2);
        pathBar.Children.Add(_goButton);

        _note.Margin = new Thickness(0, 0, 0, 10);
        _message.Margin = new Thickness(0, 0, 0, 10);
        _toolbar.Margin = new Thickness(0, 0, 0, 10);
        var actions = new ActionBar { Children = { _openButton, _downloadButton, _uploadButton, _refreshButton, _deleteButton }, Margin = new Thickness(0, 12, 0, 0) };
        _listPanel = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*,Auto") };
        foreach (var (control, row) in new (Control, int)[] { (pathBar, 0), (_toolbar, 1), (_note, 2), (_message, 3), (_table, 4), (actions, 5) })
        {
            Grid.SetRow(control, row);
            _listPanel.Children.Add(control);
        }

        var close = PageLayout.Button("back", T("Zurück zur Liste", "Back to the list"));
        close.Click += (_, _) => CloseViewer();
        var copy = PageLayout.Button("copy", T("Kopieren", "Copy"));
        copy.Click += async (_, _) => await Ui.CopyTextAsync(this, _viewer.Text);
        var viewerBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 12, 0, 10), Children = { close, copy, _viewerTitle } };
        _viewerPanel = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), IsVisible = false };
        _viewerPanel.Children.Add(viewerBar);
        Grid.SetRow(_viewer, 1);
        _viewerPanel.Children.Add(_viewer);

        _note.Hide();
        _message.Hide();
        Content = new Panel { Children = { _listPanel, _viewerPanel } };
        UpdateActions();
    }

    public TextBox PathBox => _path;

    public ListToolbar Toolbar => _toolbar;

    public DataTable Table => _table;

    /// <summary>What the folder is read from, or why there is nothing (a stopped container, an engine that refuses).</summary>
    public InfoBar Note => _note;

    /// <summary>What an action did or why it failed.</summary>
    public InfoBar Message => _message;

    public LogView Viewer => _viewer;

    public bool IsViewerOpen => _viewerPanel.IsVisible;

    public Button OpenButton => _openButton;

    public Button DownloadButton => _downloadButton;

    public Button UploadButton => _uploadButton;

    public Button DeleteButton => _deleteButton;

    /// <summary>The folder shown last (tests).</summary>
    public FileListing? Listing => _listing;

    /// <summary>Shows the files of <paramref name="source"/>: the root, or – the same source again – the folder shown.</summary>
    public void Load(IFileSource source, string? path = null)
    {
        var same = _source?.Key == source.Key;
        _source = source;
        _uploadButton.IsVisible = _deleteButton.IsVisible = source.CanWrite;
        _table.EmptyText = T("Der Ordner ist leer.", "The folder is empty.");
        if (!same)
        {
            _listing = null;
            _message.Hide();
            CloseViewer();
        }

        _ = NavigateAsync(path ?? (same ? _listing?.Path ?? "/" : "/"));
    }

    /// <summary>Nothing to show (a container that does not run): the message instead of the list.</summary>
    public void ShowUnavailable(string message)
    {
        _loading?.Cancel();
        _loading = null;
        _source = null;
        _listing = null;
        CloseViewer();
        _message.Hide();
        _note.Show(message, InfoSeverity.Info);
        _table.EmptyText = "";
        _table.Items = [];
        _path.Text = "";
        UpdateActions();
    }

    /// <summary>Ends a load that is still running (the page is left).</summary>
    public void Stop()
    {
        _loading?.Cancel();
        _loading = null;
    }

    /// <summary>What is typed in the path box, cleaned up (backslashes, "." and ".." of a person's typing).</summary>
    private string TypedPath() => ContainerFileService.NormalizePath(_path.Text ?? "/");

    /// <summary>
    /// Lists a folder (an older load still running is dropped). The path is taken as it is – a folder of the list keeps its name exactly, even
    /// " " or "a\b"; what a person typed comes through <see cref="TypedPath"/>.
    /// </summary>
    public async Task NavigateAsync(string path)
    {
        if (_source is not { } source)
        {
            return;
        }

        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        var directory = string.IsNullOrEmpty(path) ? "/" : path;
        _path.Text = directory;
        try
        {
            var listing = await source.ListAsync(directory, loading.Token);
            if (loading.IsCancellationRequested || _source != source)
            {
                return;
            }

            _listing = listing;
            _path.Text = listing.Path;
            if (listing.FromArchive && source.HasChanges)
            {
                _note.Show(T("Dieses Image hat keine Shell: ThixDock liest den Ordner aus seinem Archiv – bei großen Ordnern dauert das.",
                    "This image has no shell: ThixDock reads the folder from its archive – with large folders that takes a while."), InfoSeverity.Info);
            }
            else
            {
                _note.Hide();
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (BusinessException exception)
        {
            if (loading.IsCancellationRequested || _source != source)
            {
                return;
            }

            _note.Show(exception.Message, InfoSeverity.Warning);
            if (_listing?.Path != directory)
            {
                _path.Text = _listing?.Path ?? directory;
            }
        }
        finally
        {
            if (_loading == loading)
            {
                _loading = null;
            }
        }

        Show();
    }

    private void Show()
    {
        IEnumerable<FileEntry> shown = (_listing?.Entries ?? []).Where(entry => _toolbar.Matches(entry.Name));
        shown = _toolbar.FilterIndex switch
        {
            1 => shown.Where(entry => entry.IsDirectory),
            2 => shown.Where(entry => !entry.IsDirectory),
            3 => shown.Where(entry => entry.Change is FileChange.Changed or FileChange.Added),
            _ => shown,
        };
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderBy(entry => entry.IsDirectory ? 0 : 1).ThenByDescending(entry => entry.Size).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase),
            2 => shown.OrderByDescending(entry => entry.Modified ?? DateTimeOffset.MinValue).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase),
            _ => shown.OrderBy(entry => entry.IsDirectory ? 0 : 1).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase),
        };
        _table.Items = shown.Cast<object>().ToList();
        UpdateActions();
    }

    private void UpdateActions()
    {
        var selected = _table.SelectedItem as FileEntry;
        var one = selected is not null && _table.SelectedItems.Count == 1;
        var canChange = AccessGuard.CanChange && _source?.CanWrite == true;
        _upButton.IsEnabled = _listing is { Path: not "/" };
        _goButton.IsEnabled = _refreshButton.IsEnabled = _source is not null;
        _openButton.IsEnabled = one && !_busy;
        _downloadButton.IsEnabled = one && selected!.Kind is FileKind.File or FileKind.Directory && !_busy;
        _uploadButton.IsEnabled = canChange && _listing is not null && !_busy;
        _deleteButton.IsEnabled = canChange && one && !_busy;
    }

    private async Task OpenAsync(FileEntry entry)
    {
        if (entry.Kind is FileKind.Directory or FileKind.Link)
        {
            await NavigateAsync(entry.Path);
            return;
        }

        if (_source is not { } source)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var text = await source.ReadTextAsync(entry.Path, CancellationToken.None);
            _viewerTitle.Text = entry.Path;
            _viewer.SetText(text);
            _listPanel.IsVisible = false;
            _viewerPanel.IsVisible = true;
        });
    }

    /// <summary>Back from the text of a file to the list.</summary>
    public void CloseViewer()
    {
        _viewerPanel.IsVisible = false;
        _listPanel.IsVisible = true;
        _viewer.Clear();
    }

    private async Task DownloadAsync()
    {
        if (_source is not { } source || _table.SelectedItem is not FileEntry entry)
        {
            return;
        }

        var target = entry.IsDirectory
            ? await FileDialogs.SaveAsync(this, T("Ordner herunterladen", "Download folder"), entry.Name + ".tar.gz", T("Tar-Archiv", "Tar archive"), "*.tar.gz", "*.tgz", "*.tar")
            : await FileDialogs.SaveAsync(this, T("Datei herunterladen", "Download file"), entry.Name, T("Alle Dateien", "All files"), "*");
        if (string.IsNullOrEmpty(target))
        {
            return;
        }

        await RunAsync(async () =>
        {
            await source.DownloadAsync(entry.Path, target, CancellationToken.None);
            _message.Show(F("{0} ist gespeichert: {1}", "{0} is saved: {1}", entry.Name, target), InfoSeverity.Success);
        });
    }

    private async Task UploadAsync()
    {
        if (_source is not { } source || _listing is not { } listing)
        {
            return;
        }

        var files = await FileDialogs.OpenAsync(this, F("Dateien nach {0} hochladen", "Upload files to {0}", listing.Path), allowMultiple: true);
        if (files.Count == 0)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await source.UploadAsync(listing.Path, files, CancellationToken.None);
            _message.Show(F("{0} nach {1} hochgeladen.", "{0} uploaded to {1}.", Texts.Count(files.Count, T("Datei", "file"), T("Dateien", "files")), listing.Path), InfoSeverity.Success);
            await NavigateAsync(listing.Path);
        });
    }

    private async Task DeleteAsync()
    {
        if (_source is not { } source || _table.SelectedItem is not FileEntry entry)
        {
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), entry.IsDirectory ? T("Ordner löschen?", "Delete folder?") : T("Datei löschen?", "Delete file?"),
                F("{0} wird gelöscht{1}. Das lässt sich nicht rückgängig machen.", "{0} will be deleted{1}. This cannot be undone.",
                    entry.Path, entry.IsDirectory ? T(" – mit allem darin", " – with everything in it") : ""), T("Löschen", "Delete"), isDestructive: true))
        {
            return;
        }

        await RunAsync(async () =>
        {
            await source.DeleteAsync(entry.Path, CancellationToken.None);
            _message.Show(F("{0} wurde gelöscht.", "{0} was deleted.", entry.Name), InfoSeverity.Success);
            await NavigateAsync(_listing?.Path ?? "/");
        });
    }

    /// <summary>One action at a time; its error goes to the message.</summary>
    private async Task RunAsync(Func<Task> action)
    {
        _busy = true;
        UpdateActions();
        try
        {
            await action();
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            _busy = false;
            UpdateActions();
        }
    }

    private static Control NameCell(FileEntry entry)
    {
        var icon = entry.Kind switch
        {
            FileKind.Directory => "folder",
            FileKind.Link => "link",
            _ => "file",
        };
        var cell = DataTable.TwoLines(entry.Name, "", icon);
        AutomationProperties.SetName(cell, entry.Name);
        return cell;
    }

    private static string SizeText(FileEntry entry) => entry.Kind == FileKind.File ? Ui.FormatSize(entry.Size) : "–";

    private static Control ChangeCell(FileEntry entry) => entry.Change switch
    {
        FileChange.Added => DataTable.Badge(T("neu", "new")),
        FileChange.Changed => DataTable.Badge(T("geändert", "changed")),
        FileChange.Deleted => DataTable.Badge(T("gelöscht", "deleted")),
        _ => new Panel(),
    };
}
