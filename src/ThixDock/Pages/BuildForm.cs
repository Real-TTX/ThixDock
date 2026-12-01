using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock.Pages;

/// <summary>
/// "Image bauen": a folder with a Dockerfile (the build context, without what .dockerignore names), the Dockerfile, the tag and the switches
/// "Basis-Images neu ziehen" and "Ohne Cache"; "Bauen" streams the output of the build into a log below the fields.
/// </summary>
public sealed partial class BuildForm : UserControl
{
    private readonly TextBlock _title = new() { Text = "Image bauen" };
    private readonly TextBlock _subtitle = new() { Text = "Baut ein Image aus einem Ordner mit Dockerfile. Der ganze Ordner geht an die Engine – ohne das, was .dockerignore nennt." };
    private readonly InfoBar _message = new();
    private readonly TextBox _folder = FormFields.TextBox("Ordner mit dem Dockerfile");
    private readonly Button _chooseButton = PageLayout.Button("folder-open", "Wählen …");
    private readonly TextBox _dockerfile = FormFields.TextBox("Dockerfile", mono: true);
    private readonly TextBox _tag = FormFields.TextBox("z. B. meine-app:1.0");
    private readonly CheckBox _pull = FormFields.Check("Basis-Images neu ziehen (die neueste Version ihrer Tags)");
    private readonly CheckBox _noCache = FormFields.Check("Ohne Cache (jeden Schritt neu ausführen)");
    private readonly LogView _output = new("Ausgabe") { IsVisible = false, MinHeight = 160 };
    private readonly Button _buildButton = PageLayout.Primary("wrench", "Bauen");
    private CancellationTokenSource? _building;

    public BuildForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_folder, "Ordner");
        AutomationProperties.SetName(_dockerfile, "Dockerfile");
        AutomationProperties.SetName(_tag, "Tag");
        _chooseButton.Click += async (_, _) => await ChooseFolderAsync();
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
        var fields = FormFields.Column(
            FormFields.Field("Ordner", folderRow, "Folder"),
            FormFields.Field("Dockerfile", _dockerfile, "Dockerfile", "Der Pfad im Ordner; leer: „Dockerfile“."),
            FormFields.Field("Tag", _tag, "Tag", "Der Name des neuen Images mit „:Version“."),
            _pull,
            _noCache);
        var body = new DockPanel();
        DockPanel.SetDock(fields, Dock.Top);
        body.Children.Add(fields);
        _output.Margin = new Thickness(0, 6, 0, 0);
        body.Children.Add(_output);
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message, body, new ActionBar { Children = { _buildButton, back } });
    }

    /// <summary>The form was left (the tag built, or null).</summary>
    public event EventHandler<string?>? Closed;

    public TextBox FolderBox => _folder;

    public TextBox DockerfileBox => _dockerfile;

    public TextBox TagBox => _tag;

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
        _output.IsVisible = false;
        _dockerfile.Text = string.IsNullOrWhiteSpace(_dockerfile.Text) ? "Dockerfile" : _dockerfile.Text;
        _buildButton.IsEnabled = AccessGuard.CanChange;
        Built = null;
        Dispatcher.UIThread.Post(() => _folder.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>Builds the image; the lines of the build come into the output while it runs.</summary>
    public async Task BuildAsync()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        _buildButton.IsEnabled = false;
        var building = _building = new CancellationTokenSource();
        _output.Clear();
        _output.IsVisible = true;
        var tag = (_tag.Text ?? "").Trim();
        try
        {
            await ImageService.BuildAsync((_folder.Text ?? "").Trim(), tag, _dockerfile.Text ?? "", _pull.IsChecked == true, _noCache.IsChecked == true,
                line => Dispatcher.UIThread.Post(() =>
                {
                    if (!building.IsCancellationRequested)
                    {
                        _output.AppendLines(line.TrimEnd('\r', '\n'));
                    }
                }), building.Token);
            Built = ImageService.Normalize(tag);
            _message.Show($"Das Image „{Built}“ ist gebaut.", InfoSeverity.Success);
        }
        catch (OperationCanceledException)
        {
        }
        catch (BusinessException exception)
        {
            _output.IsVisible = _output.LineCount > 0;
            PageLayout.ShowError(this, null, _message, exception);
        }
        finally
        {
            _buildButton.IsEnabled = AccessGuard.CanChange;
            _building = null;
        }
    }

    private async Task ChooseFolderAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Ordner mit dem Dockerfile wählen", AllowMultiple = false });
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

    [GeneratedRegex("[^a-z0-9._-]+")]
    private static partial Regex NotAllowed();
}
