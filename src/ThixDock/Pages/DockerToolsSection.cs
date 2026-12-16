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
/// Einstellungen › Engine › "docker-Programm": whether docker, docker compose and docker buildx answer on this computer (with their version), and
/// "docker-Programme einrichten …" – Windows: from download.docker.com and GitHub, every file checked by its SHA-256, per user, the folder in the PATH;
/// macOS: with Homebrew. The steps go to a log in the section, "Abbrechen" ends them. Off under the policy DisableEngineSetup. Hidden where
/// ThixDock cannot set them up.
/// </summary>
public sealed class DockerToolsSection : StackPanel
{
    private readonly ToolRow _docker = new("docker", T("Das Programm für Terminals, Skripte und IDEs.", "The program for terminals, scripts and IDEs."));
    private readonly ToolRow _compose = new("docker compose", T("Plugin für Compose-Projekte (compose.yaml).", "Plugin for compose projects (compose.yaml)."));
    private readonly ToolRow _buildx = new("docker buildx", T("Plugin für Builds mit BuildKit.", "Plugin for builds with BuildKit."));
    private readonly InfoBar _message = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly LogView _log = new(T("Einrichtung der docker-Programme", "Setup of the docker programs")) { Height = 140, IsVisible = false, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _policyNote = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 8, 0, 0),
        Text = T("Die docker-Programme richtet ThixDock nicht ein: das ist durch eine Richtlinie deines Unternehmens abgeschaltet.", "ThixDock does not set up the docker programs: a policy of your organization turned this off."),
    };

    private readonly Button _installButton = PageLayout.Primary("download", T("docker-Programme einrichten …", "Set up docker programs …"));
    private readonly Button _checkButton = PageLayout.Button("refresh", T("Erneut prüfen", "Check again"));
    private readonly Button _cancelButton = PageLayout.Button("x", T("Abbrechen", "Cancel"));
    private CancellationTokenSource? _working;
    private bool _checking;

    public DockerToolsSection()
    {
        Margin = new Thickness(0, 20, 0, 0);
        var title = new TextBlock { Text = T("docker-Programm", "docker program") }.Themed("MatText.SectionTitle");
        var intro = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 8),
            Text = OperatingSystem.IsMacOS()
                ? T("docker, docker compose und docker buildx für Terminals, IDEs und Testcontainers – ThixDock installiert sie mit Homebrew.",
                    "docker, docker compose and docker buildx for terminals, IDEs and Testcontainers – ThixDock installs them with Homebrew.")
                : T("docker, docker compose und docker buildx für Terminals, IDEs und Testcontainers – ohne Docker Desktop. ThixDock lädt sie von "
                    + "download.docker.com und GitHub, prüft jede Datei (SHA-256) und richtet sie für dich ein, ohne Administratorrechte.",
                    "docker, docker compose and docker buildx for terminals, IDEs and Testcontainers – without Docker Desktop. ThixDock downloads them from "
                    + "download.docker.com and GitHub, checks every file (SHA-256) and sets them up for you, without administrator rights."),
        }.Themed("MatText.Muted");
        _policyNote.Themed("MatText.Muted");
        _buildx.Row.BorderThickness = new Thickness(0);

        _installButton.Click += async (_, _) => await AskAndInstallAsync();
        _checkButton.Click += async (_, _) => await CheckAsync();
        _cancelButton.Click += (_, _) => _working?.Cancel();

        Children.Add(title);
        Children.Add(intro);
        Children.Add(_docker.Row);
        Children.Add(_compose.Row);
        Children.Add(_buildx.Row);
        Children.Add(_policyNote);
        Children.Add(_message);
        Children.Add(_log);
        Children.Add(new ActionBar { Margin = new Thickness(0, 10, 0, 0), Children = { _installButton, _checkButton, _cancelButton } });

        IsVisible = DockerToolsService.IsSupported;
        AttachedToVisualTree += (_, _) =>
        {
            if (IsVisible && _docker.Version is null && !_checking)
            {
                _ = CheckAsync();
            }
        };
        UpdateButtons();
    }

    public Button InstallButton => _installButton;

    public Button CheckButton => _checkButton;

    public InfoBar Message => _message;

    public LogView Log => _log;

    public TextBlock PolicyNote => _policyNote;

    /// <summary>The rows of docker, docker compose and docker buildx (their version or "Nicht gefunden").</summary>
    public IReadOnlyList<ToolRow> Rows => [_docker, _compose, _buildx];

    /// <summary>Asks the programs for their versions again.</summary>
    public async Task CheckAsync()
    {
        if (_checking)
        {
            return;
        }

        _checking = true;
        UpdateButtons();
        try
        {
            Show(await DockerToolsService.CheckAsync());
        }
        finally
        {
            _checking = false;
            UpdateButtons();
        }
    }

    private async Task AskAndInstallAsync()
    {
        var message = OperatingSystem.IsMacOS()
            ? T("ThixDock installiert docker, docker-compose und docker-buildx mit Homebrew und trägt Homebrews Plugin-Ordner in ~/.docker/config.json ein "
                + "(alle anderen Einstellungen dort bleiben).",
                "ThixDock installs docker, docker-compose and docker-buildx with Homebrew and adds Homebrew’s plugin folder to ~/.docker/config.json "
                + "(all other settings there stay).")
            : F("ThixDock lädt das docker-Programm von download.docker.com sowie docker compose und docker buildx von GitHub und prüft jede Datei mit der "
                + "veröffentlichten SHA-256-Prüfsumme. Danach liegt docker.exe in {0} – dieser Ordner kommt in deinen PATH – und die "
                + "Plugins in {1}. Vorhandene Dateien dort werden ersetzt. Deinstallierst du ThixDock, gehen sie wieder.",
                "ThixDock downloads the docker program from download.docker.com and docker compose and docker buildx from GitHub and checks every file against the "
                + "published SHA-256 checksum. Then docker.exe is in {0} – this folder is added to your PATH – and the "
                + "plugins in {1}. Files already there are replaced. If you uninstall ThixDock, they go too.", DockerToolsService.BinFolder, DockerToolsService.PluginsFolder);
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("docker-Programme einrichten?", "Set up the docker programs?"), message, T("Einrichten", "Set up")))
        {
            return;
        }

        await InstallAsync();
    }

    /// <summary>Sets the programs up (after the question): the steps in the log, the result in the rows.</summary>
    internal async Task InstallAsync()
    {
        if (_working is not null)
        {
            return;
        }

        var working = _working = new CancellationTokenSource();
        _message.Hide();
        _log.Clear();
        _log.IsVisible = true;
        UpdateButtons();
        try
        {
            var status = await DockerToolsService.InstallAsync(new Progress<string>(line => _log.AppendLines(line)), working.Token);
            Show(status);
            _message.Show(status.IsComplete
                ? T("Die docker-Programme sind eingerichtet. Neue Terminals finden docker, docker compose und docker buildx.", "The docker programs are set up. New terminals find docker, docker compose and docker buildx.")
                : T("Eingerichtet – aber nicht jedes Programm antwortet schon. Öffne ein neues Terminal oder prüfe erneut.", "Set up – but not every program answers yet. Open a new terminal or check again."), status.IsComplete ? InfoSeverity.Success : InfoSeverity.Warning);
        }
        catch (OperationCanceledException)
        {
            _message.Show(T("Abgebrochen – es wurde nichts verändert, was nicht geprüft war.", "Canceled – nothing was changed that had not been checked."), InfoSeverity.Info);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            _working = null;
            working.Dispose();
            UpdateButtons();
        }
    }

    private void Show(DockerToolsStatus status)
    {
        _docker.Show(status.Docker.Version, status.DockerPath);
        _compose.Show(status.Compose.Version, null);
        _buildx.Show(status.Buildx.Version, null);
        _installButton.Content = new IconLabel { Icon = "download", Text = status.IsComplete ? T("docker-Programme erneuern …", "Renew docker programs …") : T("docker-Programme einrichten …", "Set up docker programs …") };
    }

    private void UpdateButtons()
    {
        var allowed = !AccessPolicy.IsEngineSetupDisabled;
        var working = _working is not null;
        _policyNote.IsVisible = !allowed;
        _installButton.IsEnabled = allowed && !working;
        _checkButton.IsEnabled = !working && !_checking;
        _cancelButton.IsVisible = working;
    }

    /// <summary>One program: its name, what it is for (or where it lives) and its version, or "Nicht gefunden" – a word, never only a colour.</summary>
    public sealed class ToolRow
    {
        private readonly string _purpose;
        private readonly MatIcon _icon = new() { Size = 16, VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
        private readonly TextBlock _state = new() { VerticalAlignment = VerticalAlignment.Center, Text = T("Wird geprüft …", "Checking …") };

        public ToolRow(string name, string purpose)
        {
            _purpose = purpose;
            Row = new MatSettingRow
            {
                Title = name,
                Description = purpose,
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _icon, _state } },
            };
        }

        public MatSettingRow Row { get; }

        public string? Version { get; private set; }

        public string StateText => _state.Text ?? "";

        public void Show(string? version, string? path)
        {
            Version = version;
            Row.Description = path is { Length: > 0 } ? $"{_purpose} ({path})" : _purpose;
            _state.Text = version is null ? T("Nicht gefunden", "Not found") : $"Version {version}";
            _icon.IsVisible = true;
            _icon.Icon = version is null ? "alert" : "check-circle";
            _icon.Use(MatIcon.ForegroundProperty, version is null ? "Mat.WarningText" : "Mat.SuccessText");
        }
    }
}
