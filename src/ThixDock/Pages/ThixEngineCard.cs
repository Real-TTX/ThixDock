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
/// The card "ThixDock-Engine" on top of the engines page: its state (dot and word), what it is on this system (Windows: a WSL 2 distribution,
/// macOS: a Colima machine), whether the computer can carry it, its disk and pipe, and the buttons of its state – Einrichten (the steps in a log
/// inside the card), WSL installieren …, Starten, Neu starten, Stoppen, Protokoll öffnen, Abbrechen (ends a running set-up or start) … Entfernen –
/// positive to negative, Entfernen with its gap. Hidden where the engine does not exist; setting up and removing are off under DisableEngineSetup,
/// starting, restarting and stopping also under ReadOnlyEngines (as the tray and the business layer decide: AccessPolicy.CanStartStopEngine).
/// </summary>
public sealed class ThixEngineCard : Border
{
    private readonly StatePill _state = new();
    private readonly TextBlock _description = new() { TextWrapping = TextWrapping.Wrap };
    private readonly MatIcon _requirementIcon = new() { Size = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
    private readonly TextBlock _requirementText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _requirement;
    private readonly MatFacts _facts = new();
    private readonly InfoBar _message = new();
    private readonly LogView _log = new(T("Einrichtung der ThixDock-Engine", "Setup of the ThixDock engine")) { Height = 150, IsVisible = false };
    private readonly TextBlock _policyNote = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Button _setUpButton = PageLayout.Primary("download", T("Einrichten", "Set up"));
    private readonly Button _installWslButton = PageLayout.Button("shield", T("WSL installieren …", "Install WSL …"));
    private readonly Button _prerequisiteLinkButton = PageLayout.Button("external", T("Homebrew installieren …", "Install Homebrew …"));
    private readonly Button _startButton = PageLayout.Primary("play", T("Starten", "Start"));
    private readonly Button _restartButton = PageLayout.Button("refresh", T("Neu starten", "Restart"));
    private readonly Button _stopButton = PageLayout.Button("stop", T("Stoppen", "Stop"));
    private readonly Button _cancelButton = PageLayout.Button("x", T("Abbrechen", "Cancel"));
    private readonly Button _logButton = PageLayout.Button("file-text", T("Protokoll öffnen", "Open log"));
    private readonly Button _removeButton = PageLayout.Delete(T("Entfernen …", "Remove …"));
    private EngineRequirements? _requirements;
    private CancellationTokenSource? _working;
    private bool _checking;

    public ThixEngineCard()
    {
        this.Themed("MatCard");
        _description.Themed("MatText.Muted");
        _policyNote.Themed("MatText.Muted");
        _description.Text = OperatingSystem.IsMacOS()
            ? T("Colima-Maschine „thixdock“", "Colima machine “thixdock”")
            : T("WSL-2-Distribution „ThixDock“ mit docker und docker compose (Alpine Linux)", "WSL 2 distribution “ThixDock” with docker and docker compose (Alpine Linux)");
        _requirement = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false, Children = { _requirementIcon, _requirementText } };
        _message.Margin = new Thickness(0);
        _log.Margin = new Thickness(0);

        _setUpButton.Click += async (_, _) => await RunAsync(
            (progress, token) => ThixEngineService.InstallAsync(progress, token), T("Die ThixDock-Engine ist eingerichtet und läuft.", "The ThixDock engine is set up and running."),
            T("Die Einrichtung wurde abgebrochen.", "The setup was cancelled."));
        _installWslButton.Click += async (_, _) => await InstallWslAsync();
        _prerequisiteLinkButton.Click += (_, _) =>
        {
            if (_requirements?.PrerequisiteAction is { Length: > 0 } action && action.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                Ui.OpenExternal(action);
            }
        };
        _startButton.Click += async (_, _) => await RunAsync(
            (progress, token) => ThixEngineService.StartAsync(progress, token), T("Die ThixDock-Engine läuft.", "The ThixDock engine is running."),
            T("Der Start wurde abgebrochen.", "The start was cancelled."));
        _restartButton.Click += async (_, _) => await RunAsync(
            (progress, token) => ThixEngineService.RestartAsync(progress, token), T("Die ThixDock-Engine wurde neu gestartet und läuft.", "The ThixDock engine was restarted and is running."),
            T("Der Neustart wurde abgebrochen.", "The restart was cancelled."));
        _stopButton.Click += async (_, _) => await RunAsync(
            (_, token) => ThixEngineService.StopAsync(token), T("Die ThixDock-Engine ist gestoppt.", "The ThixDock engine is stopped."), null, showLog: false);
        _cancelButton.Click += (_, _) => _working?.Cancel();
        _logButton.Click += (_, _) => Ui.OpenExternal(ThixEngineService.EngineLogFile);
        _removeButton.Click += async (_, _) => await RemoveAsync();

        var title = new TextBlock { Text = T("ThixDock-Engine", "ThixDock engine"), FontWeight = FontWeight.SemiBold, FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
        Child = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 14,
                    Children = { new MatIcon { Icon = "server", Size = 20, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.AccentText"), title, _state },
                },
                _description,
                _requirement,
                _facts,
                _message,
                _log,
                _policyNote,
                new ActionBar
                {
                    Children = { _setUpButton, _installWslButton, _prerequisiteLinkButton, _startButton, _restartButton, _stopButton, _logButton, _cancelButton, _removeButton },
                },
            },
        };

        IsVisible = ThixEngineService.IsSupported;
        ThixEngineService.StateChanged += (_, _) => Ui.Post(Update);
    }

    public StatePill State => _state;

    public InfoBar Message => _message;

    public LogView Log => _log;

    public Button SetUpButton => _setUpButton;

    public Button InstallWslButton => _installWslButton;

    public Button StartButton => _startButton;

    public Button StopButton => _stopButton;

    public Button RestartButton => _restartButton;

    public TextBlock PolicyNote => _policyNote;

    public Button RemoveButton => _removeButton;

    /// <summary>Shows the state again and checks the requirements once more (when the engine is not set up).</summary>
    public void Refresh()
    {
        IsVisible = ThixEngineService.IsSupported;
        if (!IsVisible)
        {
            return;
        }

        _requirements = null;
        Update();
    }

    private void Update()
    {
        if (!ThixEngineService.IsSupported)
        {
            IsVisible = false;
            return;
        }

        var state = ThixEngineService.State;
        _state.Show(Texts.ThixEngineStateOf(state), TokenOf(state));
        var working = _working is not null;
        var notInstalled = state == ThixEngineState.NotInstalled || state == ThixEngineState.Failed && !ThixEngineService.IsInstalled;
        if (notInstalled && _requirements is null && !_checking)
        {
            _ = CheckRequirementsAsync();
        }

        var setupAllowed = !AccessPolicy.IsEngineSetupDisabled;
        var requirementsMet = _requirements?.IsMet == true;
        _requirement.IsVisible = notInstalled && _requirements is not null;
        if (_requirements is { } requirements)
        {
            _requirementText.Text = requirements.Message;
            _requirementIcon.Icon = requirements.IsMet ? "check-circle" : "alert";
            _requirementIcon.Use(MatIcon.ForegroundProperty, requirements.IsMet ? "Mat.SuccessText" : "Mat.WarningText");
        }

        _facts.Facts = Facts(state);
        _facts.IsVisible = _facts.Facts.Count > 0;
        var startStopAllowed = AccessPolicy.CanStartStopEngine;
        _policyNote.IsVisible = !startStopAllowed;
        _policyNote.Text = setupAllowed
            ? T("Starten und Stoppen der ThixDock-Engine sind durch eine Richtlinie deines Unternehmens abgeschaltet (ThixDock zeigt nur an).",
                "Starting and stopping the ThixDock engine are turned off by a policy of your company (ThixDock only shows).")
            : T("Einrichten, Starten, Stoppen und Entfernen der ThixDock-Engine sind durch eine Richtlinie deines Unternehmens abgeschaltet.",
                "Setting up, starting, stopping and removing the ThixDock engine are turned off by a policy of your company.");

        _setUpButton.IsVisible = notInstalled || state == ThixEngineState.Installing;
        _setUpButton.IsEnabled = setupAllowed && requirementsMet && !working && state is ThixEngineState.NotInstalled or ThixEngineState.Failed;
        _installWslButton.IsVisible = notInstalled && _requirements is { IsMet: false, CanInstallPrerequisite: true, PrerequisiteAction: "wsl-install" };
        _installWslButton.IsEnabled = setupAllowed && !working;
        _prerequisiteLinkButton.IsVisible = notInstalled && _requirements is { IsMet: false } && _requirements.PrerequisiteAction.StartsWith("http", StringComparison.OrdinalIgnoreCase);
        _startButton.IsVisible = !notInstalled && state is ThixEngineState.Stopped or ThixEngineState.Failed or ThixEngineState.Starting;
        _startButton.IsEnabled = startStopAllowed && !working && state is ThixEngineState.Stopped or ThixEngineState.Failed;
        _restartButton.IsVisible = state == ThixEngineState.Running;
        _restartButton.IsEnabled = startStopAllowed && !working;
        _stopButton.IsVisible = state is ThixEngineState.Running or ThixEngineState.Stopping;
        _stopButton.IsEnabled = startStopAllowed && !working && state == ThixEngineState.Running;
        _cancelButton.IsVisible = working;
        _logButton.IsVisible = OperatingSystem.IsWindows() && !notInstalled;
        _removeButton.IsVisible = !notInstalled;
        _removeButton.IsEnabled = setupAllowed && !working && state is ThixEngineState.Stopped or ThixEngineState.Running or ThixEngineState.Failed;

        if (!working && state == ThixEngineState.Failed && ThixEngineService.Message.Length > 0 && !_message.IsVisible)
        {
            _message.Show(ThixEngineService.Message, InfoSeverity.Warning);
        }
    }

    private static List<MatFact> Facts(ThixEngineState state)
    {
        var facts = new List<MatFact>();
        if (state is ThixEngineState.NotInstalled or ThixEngineState.Installing)
        {
            return facts;
        }

        facts.Add(new MatFact(T("Adresse", "Address"), ThixEngineService.Endpoint.Text, IsMono: true));
        if (ThixEngineService.DiskSize() is var size and >= 0)
        {
            facts.Add(new MatFact(T("Speicherplatz", "Disk space"), Ui.FormatSize(size)));
        }

        if (ThixEngineService.PublishedPipe is { Length: > 0 } pipe)
        {
            facts.Add(new MatFact(T("Für das docker-Programm", "For the docker program"), $@"\\.\pipe\{pipe}", IsMono: true));
        }

        return facts;
    }

    private static string TokenOf(ThixEngineState state) => state switch
    {
        ThixEngineState.Running => "Mat.Success",
        ThixEngineState.Installing or ThixEngineState.Starting or ThixEngineState.Stopping or ThixEngineState.Removing => "Mat.Warning",
        ThixEngineState.Failed => "Mat.Danger",
        _ => "Mat.TextFaint",
    };

    private async Task CheckRequirementsAsync()
    {
        _checking = true;
        try
        {
            _requirements = await ThixEngineService.CheckRequirementsAsync();
        }
        catch (BusinessException exception)
        {
            _requirements = new EngineRequirements(false, exception.Message, false);
        }
        finally
        {
            _checking = false;
        }

        Update();
    }

    /// <summary>Runs a long step of the engine: its lines go to the log of the card, "Abbrechen" ends it.</summary>
    private async Task RunAsync(Func<IProgress<string>, CancellationToken, Task> action, string done, string? cancelled, bool showLog = true)
    {
        if (_working is not null)
        {
            return;
        }

        var working = _working = new CancellationTokenSource();
        _message.Hide();
        if (showLog)
        {
            _log.Clear();
            _log.IsVisible = true;
        }

        Update();
        try
        {
            await action(new Progress<string>(line => _log.AppendLines(line)), working.Token);
            _message.Show(done, InfoSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            _message.Show(cancelled ?? T("Abgebrochen.", "Canceled."), InfoSeverity.Info);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            _working = null;
            working.Dispose();
            _requirements = null;
            Update();
        }
    }

    private async Task InstallWslAsync()
    {
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("WSL installieren?", "Install WSL?"),
                T("Windows installiert das Windows-Subsystem für Linux (WSL). Dafür fragt Windows nach Administratorrechten; danach ist ein Neustart nötig. "
                  + "Richte die ThixDock-Engine nach dem Neustart hier ein.",
                    "Windows installs the Windows Subsystem for Linux (WSL). For that Windows asks for administrator rights; afterwards a restart is needed. "
                    + "Set up the ThixDock engine here after the restart."),
                T("Installieren", "Install")))
        {
            return;
        }

        try
        {
            ThixEngineService.InstallWsl();
            _message.Show(T("Die Installation von WSL läuft in einem eigenen Fenster. Starte den Computer danach neu.",
                "The installation of WSL runs in a window of its own. Restart the computer afterwards."), InfoSeverity.Info);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private async Task RemoveAsync()
    {
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("ThixDock-Engine entfernen?", "Remove the ThixDock engine?"),
                T("Die Engine wird mit allem darin gelöscht: alle Container, Images und Volumes dieser Engine gehen verloren. Das lässt sich nicht rückgängig machen.",
                    "The engine is deleted with everything in it: all containers, images and volumes of this engine are lost. This cannot be undone."),
                T("Entfernen", "Remove"), isDestructive: true))
        {
            return;
        }

        await RunAsync((_, token) => ThixEngineService.RemoveAsync(token), T("Die ThixDock-Engine ist entfernt.", "The ThixDock engine is removed."), null, showLog: false);
    }
}
