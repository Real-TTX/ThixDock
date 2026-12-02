using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>
/// Einstellungen › Engine › "Engine-Konfiguration": the configuration of dockerd in the ThixDock engine (/etc/docker/daemon.json) in a JSON editor –
/// registry mirrors, insecure registries, DNS, address pools, log options. "Speichern und neu starten" lets ThixEngineService check it (JSON, an
/// object, none of ThixDock's own keys), dockerd check it (--validate), writes it and restarts a running engine in order. Windows only (macOS:
/// Colima keeps dockerd's configuration in its colima.yaml), only while the engine is set up; off under DisableEngineSetup and ReadOnlyEngines.
/// </summary>
public sealed class DaemonConfigSection : StackPanel
{
    public const string Field = "DaemonConfig";

    private readonly TextEditor _editor = new()
    {
        ShowLineNumbers = true,
        WordWrap = false,
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        Padding = new Thickness(8, 8),
        Height = 260,
    };

    private readonly StackPanel _editorPanel = new() { IsVisible = false, Margin = new Thickness(0, 8, 0, 0) };
    private readonly InfoBar _message = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly LogView _log = new("Neustart der ThixDock-Engine") { Height = 120, IsVisible = false, Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBlock _policyNote = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 8),
        Text = "Die Engine-Konfiguration ist durch eine Richtlinie deines Unternehmens gesperrt.",
    };

    private readonly Button _editButton = PageLayout.Button("edit", "Engine-Konfiguration bearbeiten …");
    private readonly Button _saveButton = PageLayout.Primary("save", "Speichern und neu starten");
    private readonly Button _closeButton = PageLayout.Button("x", "Schließen");
    private readonly ActionBar _openActions;
    private bool _working;

    public DaemonConfigSection()
    {
        Margin = new Thickness(0, 20, 0, 0);
        var title = new TextBlock { Text = "Engine-Konfiguration" }.Themed("MatText.SectionTitle");
        var intro = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 8),
            Text = $"Die Konfiguration von dockerd in der ThixDock-Engine ({ThixEngineService.DaemonConfigPath}): Registry-Spiegel, unsichere Registries, "
                   + "DNS, Adressbereiche, Log-Optionen. Beim Speichern prüft dockerd sie; eine laufende Engine startet danach neu – ihre Container stoppen dabei kurz.",
        }.Themed("MatText.Muted");
        _policyNote.Themed("MatText.Muted");

        AutomationProperties.SetName(_editor, "Engine-Konfiguration");
        _editor.FontFamily = MatTheme.MonoFont();
        _editor.FontSize = MatTokens.Type.FsSm;
        _editor.Background = null;
        _editor.Use(TextEditor.ForegroundProperty, "Mat.Text");
        _editor.Use(TextEditor.LineNumbersForegroundProperty, "Mat.TextFaint");
        _editor.Options.ConvertTabsToSpaces = true;
        _editor.Options.IndentationSize = 2;
        _editor.Options.AllowScrollBelowDocument = false;
        _editor.TextArea.TextView.Margin = new Thickness(10, 0, 0, 0);
        var frame = new Border { Padding = new Thickness(0), ClipToBounds = true, Child = _editor }.Themed("MatCard");
        var field = FormFields.Field("daemon.json", frame, Field, "JSON wie in der Dokumentation von dockerd, z. B. { \"registry-mirrors\": [\"https://mirror.example.com\"] }");

        _editButton.Click += async (_, _) => await OpenAsync();
        _saveButton.Click += async (_, _) => await AskAndSaveAsync();
        _closeButton.Click += (_, _) => Close();

        _editorPanel.Children.Add(field);
        _editorPanel.Children.Add(_log);
        _editorPanel.Children.Add(new ActionBar { Children = { _saveButton, _closeButton } });
        _openActions = new ActionBar { Children = { _editButton } };

        Children.Add(title);
        Children.Add(intro);
        Children.Add(_policyNote);
        Children.Add(_openActions);
        Children.Add(_message);
        Children.Add(_editorPanel);

        ThixEngineService.StateChanged += (_, _) => Ui.Post(Update);
        Update();
    }

    public Button EditButton => _editButton;

    public Button SaveButton => _saveButton;

    public Button CloseButton => _closeButton;

    public TextEditor Editor => _editor;

    public InfoBar Message => _message;

    public bool IsEditing => _editorPanel.IsVisible;

    /// <summary>Shown where the configuration can be edited (Windows, the engine set up); the buttons follow the policy and the engine's state.</summary>
    public void Update()
    {
        IsVisible = ThixEngineService.CanEditDaemonConfig && ThixEngineService.IsInstalled;
        var allowed = AccessPolicy.CanStartStopEngine;
        var busy = ThixEngineService.State is ThixEngineState.Installing or ThixEngineState.Removing or ThixEngineState.Starting or ThixEngineState.Stopping;
        _policyNote.IsVisible = !allowed;
        _openActions.IsVisible = !_editorPanel.IsVisible;
        _editButton.IsEnabled = allowed && !_working;
        _saveButton.IsEnabled = allowed && !_working && !busy;
        _saveButton.Content = new IconLabel { Icon = "save", Text = ThixEngineService.State == ThixEngineState.Running ? "Speichern und neu starten" : "Speichern" };
        _closeButton.IsEnabled = !_working;
    }

    /// <summary>Reads the configuration from the engine and shows the editor.</summary>
    internal async Task OpenAsync()
    {
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _working = true;
        Update();
        try
        {
            _editor.Text = await ThixEngineService.ReadDaemonConfigAsync();
            _editorPanel.IsVisible = true;
            _log.IsVisible = false;
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            _working = false;
            Update();
        }
    }

    private void Close()
    {
        _editorPanel.IsVisible = false;
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        Update();
    }

    private async Task AskAndSaveAsync()
    {
        if (ThixEngineService.State == ThixEngineState.Running
            && !await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Engine neu starten?",
                "Die ThixDock-Engine startet mit der neuen Konfiguration neu. Ihre laufenden Container stoppen dabei und starten danach wieder, wenn ihre "
                + "Neustart-Regel das sagt.", "Speichern und neu starten"))
        {
            return;
        }

        await SaveAsync();
    }

    /// <summary>Checks and writes the configuration and restarts a running engine (after the question).</summary>
    internal async Task SaveAsync()
    {
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _working = true;
        _log.Clear();
        Update();
        try
        {
            var restarted = await ThixEngineService.WriteDaemonConfigAsync(_editor.Text ?? "", new Progress<string>(line =>
            {
                _log.IsVisible = true;
                _log.AppendLines(line);
            }));
            _message.Show(restarted
                ? "Gespeichert – die ThixDock-Engine läuft mit der neuen Konfiguration."
                : "Gespeichert – die Konfiguration gilt beim nächsten Start der ThixDock-Engine.", InfoSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            _message.Show("Abgebrochen.", InfoSeverity.Info);
        }
        catch (BusinessException exception)
        {
            if (!FormErrors.ShowError(this, exception.Field, exception.Message))
            {
                _message.Show(exception.Message, InfoSeverity.Error);
            }
        }
        finally
        {
            _working = false;
            Update();
        }
    }
}
