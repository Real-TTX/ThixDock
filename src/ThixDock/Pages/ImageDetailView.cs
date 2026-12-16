using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>
/// One image (its page with delete): the header (name, id, size, use), the tabs Übersicht (the facts: id, tags, size, created, platform, command,
/// entry point, working folder, user, ports, volumes – what the image does not set stays away – and its environment), Schichten (the layers of
/// docker history) and Inspect (Docker's JSON); the buttons Ausführen, Taggen …, Hochladen, Zurück … Löschen.
/// </summary>
public sealed class ImageDetailView : UserControl
{
    public const string OverviewTab = "overview";
    public const string LayersTab = "layers";
    public const string InspectTab = "inspect";

    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly ContentControl _use = new();
    private readonly InfoBar _message = new();
    private readonly TabControl _tabs = new();
    private readonly TabItem _overviewTab;
    private readonly TabItem _layersTab;
    private readonly TabItem _inspectTab;
    private readonly MatFacts _facts = new();
    private readonly StackPanel _environment = new() { Spacing = 2 };
    private readonly Border _environmentSection;
    private readonly DataTable _layers;
    private readonly LogView _inspect = new("Inspect");
    private readonly Button _runButton = PageLayout.Primary("play", T("Ausführen", "Run"));
    private readonly Button _tagButton = PageLayout.Button("tag", T("Taggen …", "Tag …"));
    private readonly Button _pushButton = PageLayout.Button("upload", T("Hochladen", "Push"));
    private readonly Button _deleteButton = PageLayout.Delete();
    private ImageDetails? _details;
    private string? _id;
    private string? _reference;
    private int _uses = -1;

    public ImageDetailView()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _layers = new DataTable(
        [
            new TableColumn(T("Befehl", "Command"), new GridLength(1, GridUnitType.Star), row => row is ImageLayer layer ? DataTable.Text(CommandOf(layer), mono: true) : new Panel()),
            new TableColumn(T("Größe", "Size"), new GridLength(110), row => row is ImageLayer layer ? DataTable.Text(layer.Size > 0 ? Ui.FormatSize(layer.Size) : "–", muted: layer.Size == 0) : new Panel()),
            new TableColumn(T("Erstellt", "Created"), new GridLength(140), row => row is ImageLayer layer ? DataTable.Text(Texts.Ago(layer.Created), muted: true) : new Panel()),
        ], T("Schichten", "Layers"))
        {
            EmptyText = T("Keine Schichten bekannt.", "No layers known."),
        };
        _layers.Margin = new Thickness(0, 12, 0, 0);
        _layers.List.SelectionMode = SelectionMode.Single;

        _environmentSection = Section(T("Umgebungsvariablen", "Environment variables"), "list", _environment);
        _overviewTab = PageLayout.Tab(T("Übersicht", "Overview"), new StackPanel
        {
            MaxWidth = 900,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 12, 0, 0),
            Spacing = 14,
            Children = { _facts, _environmentSection },
        });
        _layersTab = PageLayout.Tab(T("Schichten", "Layers"), _layers, scroll: false);
        _inspectTab = PageLayout.Tab("Inspect", _inspect.With(view => view.Margin = new Thickness(0, 12, 0, 0)), scroll: false);
        _tabs.ItemsSource = new[] { _overviewTab, _layersTab, _inspectTab };

        _runButton.IsDefault = true;
        _runButton.Click += (_, _) =>
        {
            if (_details is { } details)
            {
                (Ui.WindowOf(this) as MainWindow)?.ShowRunForm(new RunSpec { Image = _reference ?? details.Info.Id });
            }
        };
        _tagButton.Click += (_, _) =>
        {
            if (_details is { } details)
            {
                TagRequested?.Invoke(this, new TagRequest(details.Info, _reference ?? ""));
            }
        };
        _pushButton.Click += async (_, _) =>
        {
            if (_reference is { } reference)
            {
                await ImageActions.PushAsync(this, _message, reference);
            }
        };
        var back = PageLayout.Back();
        back.Click += (_, _) => Closed?.Invoke(this, EventArgs.Empty);
        _deleteButton.Click += async (_, _) => await DeleteAsync();

        var actions = new ActionBar { Children = { _runButton, _tagButton, _pushButton, back, _deleteButton } };
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle, _use), _message, _tabs, actions);
    }

    /// <summary>"Zurück" or the image was deleted.</summary>
    public event EventHandler? Closed;

    /// <summary>"Taggen …": the tag form for this image.</summary>
    public event EventHandler<TagRequest>? TagRequested;

    public TabControl Tabs => _tabs;

    public InfoBar Message => _message;

    public MatFacts Facts => _facts;

    public DataTable Layers => _layers;

    public LogView Inspect => _inspect;

    public ImageDetails? Details => _details;

    /// <summary>The tag the image is shown by (null: untagged).</summary>
    public string? Reference => _reference;

    /// <summary>Shows an image (by id or reference); <paramref name="reference"/> is the tag it was chosen by.</summary>
    public void Load(string id, string? reference = null)
    {
        _id = id;
        _reference = reference is { Length: > 0 } ? reference : null;
        _details = null;
        _uses = -1;
        _title.Text = reference is { Length: > 0 } ? reference : "Image";
        _subtitle.Text = "";
        _use.Content = null;
        _message.Hide();
        _inspect.Clear();
        _layers.Items = [];
        _tabs.SelectedItem = _overviewTab;
        _ = LoadAsync();
    }

    public void Refresh() => _ = LoadAsync();

    /// <summary>Shows a tab ("layers", "inspect").</summary>
    public void ShowTab(string tab) => _tabs.SelectedItem = tab switch
    {
        LayersTab => _layersTab,
        InspectTab => _inspectTab,
        _ => _overviewTab,
    };

    /// <summary>The page is left (nothing streams here; kept for the symmetry with the containers).</summary>
    public void Leave()
    {
    }

    private async Task LoadAsync()
    {
        if (_id is not { } id)
        {
            return;
        }

        try
        {
            var details = await ImageService.GetAsync(id);
            var listed = (await ImageService.ListAsync()).FirstOrDefault(image => image.Id == details.Info.Id);
            if (_id != id)
            {
                return;
            }

            _id = details.Info.Id;
            _details = details;
            _uses = listed?.Containers ?? -1;
            Show(details);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Warning);
            _runButton.IsEnabled = _tagButton.IsEnabled = _pushButton.IsEnabled = _deleteButton.IsEnabled = false;
        }
    }

    private void Show(ImageDetails details)
    {
        var info = details.Info;
        if (_reference is { } reference && !info.Tags.Contains(reference))
        {
            _reference = null;
        }

        _reference ??= info.IsDangling ? null : info.Tags[0];
        _title.Text = _reference ?? $"<none> · {info.ShortId}";
        _subtitle.Text = F("ID {0} · {1} · erstellt {2}", "ID {0} · {1} · created {2}", info.ShortId, Ui.FormatSize(info.Size), Texts.Ago(info.Created));
        _use.Content = _uses > 0 ? ImagesPage.UseCell(info with { Containers = _uses }) : null;

        var facts = new List<MatFact>
        {
            new("ID", info.Id, IsMono: true),
            new("Tags", info.IsDangling ? T("Ohne Tag", "Without a tag") : string.Join(", ", info.Tags)),
            new(T("Größe", "Size"), Ui.FormatSize(info.Size)),
            new(T("Erstellt", "Created"), Ui.FormatDateTime(info.Created)),
        };
        if (details.Architecture.Length > 0 || details.Os.Length > 0)
        {
            facts.Add(new MatFact(T("Architektur/OS", "Architecture/OS"), string.Join("/", new[] { details.Os, details.Architecture }.Where(part => part.Length > 0))));
        }

        if (details.Author.Length > 0)
        {
            facts.Add(new MatFact(T("Autor", "Author"), details.Author));
        }

        facts.Add(new MatFact(T("Befehl", "Command"), details.Command.Length > 0 ? details.Command : "–", IsMono: true));
        AddIfSet(facts, T("Einstiegspunkt", "Entrypoint"), details.Entrypoint, mono: true);
        AddIfSet(facts, T("Arbeitsverzeichnis", "Working directory"), details.WorkingDirectory, mono: true);
        AddIfSet(facts, T("Benutzer", "User"), details.User);
        AddIfSet(facts, "Ports", string.Join(", ", details.ExposedPorts), mono: true);
        AddIfSet(facts, "Volumes", string.Join(", ", details.Volumes), mono: true);
        _facts.Facts = facts;

        _environment.Children.Clear();
        foreach (var variable in details.Environment)
        {
            _environment.Children.Add(new SelectableTextBlock { Text = $"{variable.Name}={variable.Value}", FontFamily = MatTheme.MonoFont(), FontSize = MatTokens.Type.FsSm, TextWrapping = TextWrapping.Wrap });
        }

        _environmentSection.IsVisible = details.Environment.Count > 0;
        _layers.Items = details.Layers.Cast<object>().ToList();
        _inspect.SetText(details.Json);

        var canChange = AccessGuard.CanChange;
        _runButton.IsEnabled = _tagButton.IsEnabled = _deleteButton.IsEnabled = canChange;
        _pushButton.IsEnabled = canChange && _reference is not null;
    }

    private static void AddIfSet(List<MatFact> facts, string label, string value, bool mono = false)
    {
        if (value.Length > 0)
        {
            facts.Add(new MatFact(label, value, mono));
        }
    }

    /// <summary>The command of a layer without the shell Docker wraps it in ("/bin/sh -c #(nop) CMD …" → "CMD …").</summary>
    internal static string CommandOf(ImageLayer layer)
    {
        var command = layer.CreatedBy.Trim();
        foreach (var prefix in new[] { "/bin/sh -c #(nop) ", "/bin/sh -c #(nop)", "|1 /bin/sh -c " })
        {
            if (command.StartsWith(prefix, StringComparison.Ordinal))
            {
                command = command[prefix.Length..].Trim();
                break;
            }
        }

        if (command.StartsWith("/bin/sh -c ", StringComparison.Ordinal))
        {
            command = "RUN " + command[11..].Trim();
        }
        else if (command.StartsWith("RUN /bin/sh -c ", StringComparison.Ordinal))
        {
            command = "RUN " + command[15..].Trim();
        }

        if (command.EndsWith(" # buildkit", StringComparison.Ordinal))
        {
            command = command[..^11].Trim();
        }

        return command.Length > 0 ? command.ReplaceLineEndings(" ") : "–";
    }

    private static Border Section(string title, string icon, Control content)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 8) };
        header.Children.Add(new MatIcon { Icon = icon, Size = 15 }.Use(MatIcon.ForegroundProperty, "Mat.TextMuted"));
        header.Children.Add(new TextBlock { Text = title }.Themed("MatText.SectionTitle"));
        return new Border { Child = new StackPanel { Children = { header, content } } }.Themed("MatCard");
    }

    private async Task DeleteAsync()
    {
        if (_details is not { } details)
        {
            return;
        }

        var info = details.Info;
        var name = _reference ?? info.ShortId;
        var tags = info.Tags.Where(tag => tag != "<none>:<none>").ToList();
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Image löschen?", "Delete image?"),
                tags.Count > 1
                    ? F("Das Image „{0}“ wird gelöscht – mit allen {1} Tags ({2}).", "The image “{0}” will be deleted – with all {1} tags ({2}).", name, tags.Count, string.Join(", ", tags))
                    : F("Das Image „{0}“ wird gelöscht. Es lässt sich wieder ziehen oder bauen.", "The image “{0}” will be deleted. It can be pulled or built again.", name),
                T("Löschen", "Delete"), isDestructive: true))
        {
            return;
        }

        var force = false;
        if (_uses > 0)
        {
            if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Image wird verwendet", "Image is in use"),
                    F("{0} „{1}“. „Erzwingen“ löscht es trotzdem – gestoppte Container behalten es bis zum Löschen, laufende verhindern es weiterhin.",
                        "{0} “{1}”. “Force” deletes it anyway – stopped containers keep it until they are deleted, running ones still prevent it.",
                        Texts.Count(_uses, T("Container verwendet", "container uses"), T("Container verwenden", "containers use")), name),
                    T("Erzwingen", "Force"), isDestructive: true))
            {
                return;
            }

            force = true;
        }

        try
        {
            await ImageService.RemoveAsync(tags.Count > 0 ? tags : [info.Id], force);
            Closed?.Invoke(this, EventArgs.Empty);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
            await LoadAsync();
        }
    }

    /// <summary>The image to tag and the tag it is shown by.</summary>
    public sealed record TagRequest(ImageInfo Image, string Reference);
}
