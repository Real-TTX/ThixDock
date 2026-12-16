using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock.Pages;

/// <summary>
/// "Image bauen": the tabs Allgemein (a folder with a Dockerfile – the build context, without what .dockerignore names –, the Dockerfile, the tag,
/// the stage to stop at – offered from the Dockerfile's "FROM … AS name", hidden when it has none –, the platform, the switches "Basis-Images neu
/// ziehen" and "Ohne Cache", and which builder runs), Argumente (build arguments), Labels and Ausgabe (shown with the first build: its output live).
/// The business layer checks everything; an error shows at its field (on its tab).
/// </summary>
public sealed partial class BuildForm : UserControl
{
    private static string LastStage => T("Letzte Stufe", "Last stage");
    private static string EnginePlatform => T("Plattform der Engine", "The engine’s platform");

    private readonly TextBlock _title = new() { Text = T("Image bauen", "Build an image") };
    private readonly TextBlock _subtitle = new()
    {
        Text = T("Baut ein Image aus einem Ordner mit Dockerfile. Der ganze Ordner geht an die Engine – ohne das, was .dockerignore nennt.",
            "Builds an image from a folder with a Dockerfile. The whole folder goes to the engine – without what .dockerignore names."),
    };
    private readonly InfoBar _message = new();
    private readonly TabControl _tabs = new();
    private readonly TabItem _generalTab;
    private readonly TabItem _outputTab;
    private readonly TextBox _folder = FormFields.TextBox(T("Ordner mit dem Dockerfile", "Folder with the Dockerfile"));
    private readonly Button _chooseButton = PageLayout.Button("folder-open", T("Wählen …", "Choose …"));
    private readonly TextBox _dockerfile = FormFields.TextBox("Dockerfile", mono: true);
    private readonly TextBox _tag = FormFields.TextBox(T("z. B. meine-app:1.0", "e.g. my-app:1.0"));
    private readonly ComboBox _target = new() { MinWidth = 220, ItemsSource = new[] { LastStage }, SelectedIndex = 0 };
    private readonly MatFormField _targetField;
    private readonly ComboBox _platform = new() { MinWidth = 220, ItemsSource = new[] { EnginePlatform }.Concat(ImageService.BuildPlatforms).ToList(), SelectedIndex = 0 };
    private readonly CheckBox _pull = FormFields.Check(T("Basis-Images neu ziehen (die neueste Version ihrer Tags)", "Pull the base images again (the newest version of their tags)"));
    private readonly CheckBox _noCache = FormFields.Check(T("Ohne Cache (jeden Schritt neu ausführen)", "Without cache (run every step again)"));
    private readonly TextBlock _builder = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly InfoBar _feature = new();
    private readonly RowsEditor<EnvironmentVariable> _buildArgs = Editors.KeyValues(T("Argument hinzufügen", "Add argument"), "NAME", T("Wert", "Value"));
    private readonly RowsEditor<EnvironmentVariable> _labels = Editors.KeyValues(T("Label hinzufügen", "Add label"), T("schlüssel", "key"), T("Wert", "Value"));
    private readonly LogView _output = new(T("Ausgabe", "Output")) { MinHeight = 160 };
    private readonly Button _buildButton = PageLayout.Primary("wrench", T("Bauen", "Build"));
    private CancellationTokenSource? _building;
    private CancellationTokenSource? _reading;
    private Task _read = Task.CompletedTask;

    /// <summary>How long the form waits after a change of folder or Dockerfile before it reads the Dockerfile (typing a path reads it once).</summary>
    public static readonly TimeSpan ReadDelay = TimeSpan.FromMilliseconds(300);

    public BuildForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_folder, T("Ordner", "Folder"));
        AutomationProperties.SetName(_dockerfile, "Dockerfile");
        AutomationProperties.SetName(_tag, "Tag");
        AutomationProperties.SetName(_target, T("Stufe", "Stage"));
        AutomationProperties.SetName(_platform, T("Plattform", "Platform"));
        _builder.Themed("MatText.Muted");
        _builder.Text = ImageService.Builder == BuilderKind.BuildKit
            ? T("Es baut BuildKit.", "BuildKit builds.")
            : T("Es baut der klassische Builder der Engine, nicht BuildKit: RUN --mount, Heredocs (<<EOF) und COPY/ADD --chmod oder --link gehen damit nicht; „# syntax=“ übergeht er.",
                "The engine’s classic builder builds, not BuildKit: RUN --mount, heredocs (<<EOF) and COPY/ADD --chmod or --link do not work with it; it passes over “# syntax=”.");
        _chooseButton.Click += async (_, _) => await ChooseFolderAsync();
        _folder.TextChanged += (_, _) => ReadDockerfile();
        _dockerfile.TextChanged += (_, _) => ReadDockerfile();
        _buildButton.IsDefault = true;
        _buildButton.Click += async (_, _) => await BuildAsync();
        var back = PageLayout.Back();
        back.Click += (_, _) =>
        {
            _building?.Cancel();
            Closed?.Invoke(this, Built);
        };

        var folderRow = new DockPanel();
        DockPanel.SetDock(_chooseButton, Dock.Right);
        _chooseButton.Margin = new Thickness(8, 0, 0, 0);
        folderRow.Children.Add(_chooseButton);
        folderRow.Children.Add(_folder);
        _targetField = FormFields.Field(T("Stufe", "Stage"), _target, nameof(BuildInput.Target), T("Bis zu welcher Stufe („FROM … AS name“) gebaut wird.", "Up to which stage (“FROM … AS name”) it builds."));
        var platformField = FormFields.Field(T("Plattform", "Platform"), _platform, nameof(BuildInput.Platform), T("Eine fremde Plattform bildet die Engine nach (langsamer).", "The engine emulates a foreign platform (slower)."));
        _targetField.Width = platformField.Width = 330;
        _targetField.IsVisible = false; // until a Dockerfile with named stages is read
        _target.HorizontalAlignment = _platform.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        _generalTab = PageLayout.Tab(T("Allgemein", "General"), FormFields.Column(
            FormFields.Field(T("Ordner", "Folder"), folderRow, nameof(BuildInput.Folder)),
            FormFields.Field("Dockerfile", _dockerfile, nameof(BuildInput.Dockerfile), T("Der Pfad im Ordner; leer: „Dockerfile“.", "The path in the folder; empty: “Dockerfile”.")),
            _feature,
            FormFields.Field("Tag", _tag, nameof(BuildInput.Tag), T("Der Name des neuen Images mit „:Version“.", "The name of the new image with “:version”.")),
            new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 16, Children = { _targetField, platformField } },
            _pull,
            _noCache,
            _builder));
        _tabs.ItemsSource = new[]
        {
            _generalTab,
            PageLayout.Tab(T("Argumente", "Arguments"), FormFields.Column(
                Hint(T("Build-Argumente füllen die ARG-Zeilen des Dockerfiles (NAME = Wert). Sie stehen in der Historie des Images – keine Passwörter.",
                    "Build arguments fill the ARG lines of the Dockerfile (NAME = value). They stand in the image’s history – no passwords.")),
                FormFields.Field(T("Build-Argumente", "Build arguments"), _buildArgs, nameof(BuildInput.BuildArgs)))),
            PageLayout.Tab("Labels", FormFields.Column(
                Hint(T("Labels sind Notizen am Image (Schlüssel = Wert), etwa die Version oder die Quelle – zusätzlich zu den LABEL-Zeilen des Dockerfiles.",
                    "Labels are notes on the image (key = value), such as the version or the source – in addition to the LABEL lines of the Dockerfile.")),
                FormFields.Field("Labels", _labels, nameof(BuildInput.Labels)))),
            _outputTab = PageLayout.Tab(T("Ausgabe", "Output"), _output.With(view => view.Margin = new Thickness(0, 12, 0, 0)), scroll: false),
        };
        _outputTab.IsVisible = false;
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message, _tabs, new ActionBar { Children = { _buildButton, back } });
    }

    /// <summary>The form was left (the tag built, or null).</summary>
    public event EventHandler<string?>? Closed;

    public TabControl Tabs => _tabs;

    public TabItem OutputTab => _outputTab;

    public TextBox FolderBox => _folder;

    public TextBox DockerfileBox => _dockerfile;

    public TextBox TagBox => _tag;

    /// <summary>The stage to stop at: "Letzte Stufe" first, then the stages of the Dockerfile.</summary>
    public ComboBox TargetBox => _target;

    /// <summary>The field of the stage: hidden while the Dockerfile has no named stage.</summary>
    public MatFormField TargetField => _targetField;

    /// <summary>The platform: "Plattform der Engine" first, then <see cref="ImageService.BuildPlatforms"/>.</summary>
    public ComboBox PlatformBox => _platform;

    public CheckBox PullBox => _pull;

    public CheckBox NoCacheBox => _noCache;

    public RowsEditor<EnvironmentVariable> BuildArgs => _buildArgs;

    public RowsEditor<EnvironmentVariable> Labels => _labels;

    /// <summary>Which builder runs.</summary>
    public TextBlock BuilderNote => _builder;

    /// <summary>
    /// The warning when the Dockerfile needs what only BuildKit can do and BuildKit does not run – or the note that the classic builder passes
    /// over its "# syntax=" line.
    /// </summary>
    public InfoBar FeatureWarning => _feature;

    /// <summary>The latest reading of the Dockerfile (waits <see cref="ReadDelay"/>, reads in the background); done once its facts are shown or it was replaced.</summary>
    public Task DockerfileRead => _read;

    public LogView Output => _output;

    public InfoBar Message => _message;

    public Button BuildButton => _buildButton;

    /// <summary>The tag built last (null until a build succeeded).</summary>
    public string? Built { get; private set; }

    public void Load()
    {
        if (_building is not null)
        {
            return;
        }

        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _output.Clear();
        _outputTab.IsVisible = false;
        _tabs.SelectedItem = _generalTab;
        _dockerfile.Text = string.IsNullOrWhiteSpace(_dockerfile.Text) ? "Dockerfile" : _dockerfile.Text;
        ReadDockerfile();
        _buildButton.IsEnabled = AccessGuard.CanChange;
        Built = null;
        Dispatcher.UIThread.Post(() => _folder.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>The build the form asks for.</summary>
    public BuildInput Read() => new(
        (_folder.Text ?? "").Trim(),
        (_tag.Text ?? "").Trim(),
        _dockerfile.Text ?? "",
        _target.SelectedIndex > 0 ? _target.SelectedItem as string ?? "" : "",
        _platform.SelectedIndex > 0 ? _platform.SelectedItem as string ?? "" : "",
        _buildArgs.Values,
        _labels.Values,
        _pull.IsChecked == true,
        _noCache.IsChecked == true);

    /// <summary>Builds the image; the lines of the build come into the tab Ausgabe while it runs.</summary>
    public async Task BuildAsync()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        _buildButton.IsEnabled = false;
        var building = _building = new CancellationTokenSource();
        _output.Clear();
        _outputTab.IsVisible = true;
        _tabs.SelectedItem = _outputTab;
        var input = Read();
        try
        {
            await ImageService.BuildAsync(input, line => Dispatcher.UIThread.Post(() =>
            {
                if (!building.IsCancellationRequested)
                {
                    _output.AppendLines(line.TrimEnd('\r', '\n'));
                }
            }), building.Token);
            Built = ImageService.Normalize(input.Tag);
            _message.Show(F("Das Image „{0}“ ist gebaut.", "The image “{0}” is built.", Built), InfoSeverity.Success);
        }
        catch (OperationCanceledException)
        {
        }
        catch (BusinessException exception)
        {
            _outputTab.IsVisible = _output.LineCount > 0;
            if (!_outputTab.IsVisible)
            {
                _tabs.SelectedItem = _generalTab;
            }

            PageLayout.ShowError(this, _tabs, _message, exception);
        }
        finally
        {
            _buildButton.IsEnabled = AccessGuard.CanChange;
            _building = null;
        }
    }

    /// <summary>Tests: what reads the Dockerfile instead of <see cref="ImageService.ReadDockerfile"/> (to see when and on which thread it runs).</summary>
    internal static Func<string, string, DockerfileFacts>? ReadDockerfileForTests { get; set; }

    /// <summary>
    /// Reads the Dockerfile again after a change: <see cref="ReadDelay"/> later (a path typed character by character is read once, not once per
    /// character) and off the UI thread (a share or a drive that does not answer takes seconds). Only the answer for what the fields still say shows.
    /// </summary>
    private void ReadDockerfile()
    {
        _reading?.Cancel();
        var reading = _reading = new CancellationTokenSource();
        _read = ReadDockerfileAsync(_folder.Text ?? "", _dockerfile.Text ?? "", reading.Token);
    }

    private async Task ReadDockerfileAsync(string folder, string dockerfile, CancellationToken cancellationToken)
    {
        DockerfileFacts facts;
        try
        {
            await Task.Delay(ReadDelay, cancellationToken);
            var read = ReadDockerfileForTests ?? ImageService.ReadDockerfile;
            facts = await Task.Run(() => read(folder, dockerfile), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (cancellationToken.IsCancellationRequested || folder != (_folder.Text ?? "") || dockerfile != (_dockerfile.Text ?? ""))
        {
            return;
        }

        ShowDockerfile(facts);
    }

    /// <summary>Offers the stages of the Dockerfile (keeping the chosen one when it is still there) and warns of what the builder cannot do.</summary>
    private void ShowDockerfile(DockerfileFacts facts)
    {
        var chosen = _target.SelectedIndex > 0 ? _target.SelectedItem as string : null;
        var stages = new List<string> { LastStage };
        stages.AddRange(facts.Stages);
        if (!stages.Skip(1).SequenceEqual(((IEnumerable<string>?)_target.ItemsSource ?? []).Skip(1)))
        {
            _target.ItemsSource = stages;
            _target.SelectedIndex = chosen is null ? 0 : Math.Max(0, stages.FindIndex(stage => stage == chosen));
        }

        _targetField.IsVisible = facts.Stages.Count > 0;
        if (ImageService.Builder == BuilderKind.Classic && facts.BuildKitFeature is { } feature)
        {
            _feature.Show(F("Der Dockerfile nutzt „{0}“ – das kann nur BuildKit. Der klassische Builder der Engine bricht dort ab.",
                "The Dockerfile uses “{0}” – only BuildKit can do that. The engine’s classic builder stops there.", feature), InfoSeverity.Warning);
        }
        else if (ImageService.Builder == BuilderKind.Classic && facts.HasSyntaxDirective)
        {
            _feature.Show(T("Die Zeile „# syntax=“ wählt ein BuildKit-Frontend. Der klassische Builder übergeht sie und baut den Dockerfile wie gewohnt.",
                "The line “# syntax=” chooses a BuildKit frontend. The classic builder passes over it and builds the Dockerfile as usual."), InfoSeverity.Info);
        }
        else
        {
            _feature.Hide();
        }
    }

    private async Task ChooseFolderAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("Ordner mit dem Dockerfile wählen", "Choose the folder with the Dockerfile"), AllowMultiple = false });
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } path)
        {
            return;
        }

        _folder.Text = path;
        if (string.IsNullOrWhiteSpace(_tag.Text))
        {
            // the folder's name as a first guess: "My App" → "my-app:latest"
            var name = NotAllowed().Replace(Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).ToLowerInvariant(), "-").Trim('-', '.', '_');
            _tag.Text = name.Length > 0 ? $"{name}:latest" : "";
        }
    }

    private static TextBlock Hint(string text) => new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) }.Themed("MatText.Muted");

    [GeneratedRegex("[^a-z0-9._-]+")]
    private static partial Regex NotAllowed();
}
