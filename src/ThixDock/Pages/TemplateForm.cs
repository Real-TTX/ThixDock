using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>
/// The create/update page of a template: the tab Vorlage (name, description) and the tabs of the run form (<see cref="RunSpecEditor"/>); the
/// buttons Speichern, Ausführen (saves, then starts a container from it with the progress of a pull), Zurück … Löschen. The business layer checks
/// everything; an error shows at its field (on its tab).
/// </summary>
public sealed class TemplateForm : UserControl
{
    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly InfoBar _message = new();
    private readonly TabControl _tabs = new();
    private readonly RunSpecEditor _editor = new();
    private readonly TextBox _name = FormFields.TextBox(T("z. B. Postgres für die Entwicklung", "e.g. Postgres for development"));
    private readonly TextBox _description = FormFields.TextBox(T("Wofür die Vorlage da ist", "What the template is for"));
    private readonly ProgressBar _progress = new() { Maximum = 1, Height = 6, MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _progressText = new();
    private readonly StackPanel _note = new() { Spacing = 6, Margin = new Thickness(0, 10, 0, 0), IsVisible = false };
    private readonly Button _saveButton = PageLayout.Primary("save", T("Speichern", "Save"));
    private readonly Button _runButton = PageLayout.Button("play", T("Ausführen", "Run"));
    private readonly Button _deleteButton = PageLayout.Delete();
    private RunTemplate? _template;
    private CancellationTokenSource? _running;

    public TemplateForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_name, T("Name der Vorlage", "Name of the template"));
        AutomationProperties.SetName(_description, T("Beschreibung", "Description"));
        _progress.Themed("MatProgress");
        _progressText.Themed("MatText.Muted");
        _note.Children.AddRange([_progressText, _progress]);

        var general = FormFields.Column(
            FormFields.Field("Name", _name, "TemplateName", T("So heißt die Vorlage in der Liste und unter „Container ausführen“.", "What the template is called in the list and under “Run a container”.")),
            FormFields.Field(T("Beschreibung", "Description"), _description, "Description"));
        _tabs.ItemsSource = new[] { PageLayout.Tab(T("Vorlage", "Template"), general) }.Concat(_editor.Tabs).ToList();

        _saveButton.IsDefault = true;
        _saveButton.Click += (_, _) =>
        {
            if (Save() is { } template)
            {
                Closed?.Invoke(this, new TemplateFormResult(F("Die Vorlage „{0}“ ist gespeichert.", "The template “{0}” is saved.", template.Name), template.Id));
            }
        };
        ToolTip.SetTip(_runButton, T("Speichert die Vorlage und startet einen Container aus ihr.", "Saves the template and starts a container from it."));
        _runButton.Click += async (_, _) => await RunAsync();
        var back = PageLayout.Back();
        back.Click += (_, _) =>
        {
            _running?.Cancel();
            Closed?.Invoke(this, null);
        };
        _deleteButton.Click += async (_, _) => await DeleteAsync();

        var body = new DockPanel();
        DockPanel.SetDock(_note, Dock.Bottom);
        body.Children.Add(_note);
        body.Children.Add(_tabs);
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message, body, new ActionBar { Children = { _saveButton, _runButton, back, _deleteButton } });
    }

    /// <summary>The form was left: what to tell on the list (and which template to select), or null ("Zurück").</summary>
    public event EventHandler<TemplateFormResult?>? Closed;

    /// <summary>A container was started from the template (its id).</summary>
    public event EventHandler<string>? Started;

    public RunSpecEditor Editor => _editor;

    public TabControl Tabs => _tabs;

    public InfoBar Message => _message;

    public TextBox NameBox => _name;

    public TextBox DescriptionBox => _description;

    public Button SaveButton => _saveButton;

    public Button RunButton => _runButton;

    public Button DeleteButton => _deleteButton;

    /// <summary>The template shown (null: a new one).</summary>
    public RunTemplate? Current => _template;

    /// <summary>Shows a template, or a new one filled from <paramref name="spec"/> and <paramref name="name"/>.</summary>
    public void Load(RunTemplate? template, RunSpec? spec = null, string name = "")
    {
        _running?.Cancel();
        _template = template;
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _note.IsVisible = false;
        _name.Text = template?.Name ?? name;
        _description.Text = template?.Description ?? "";
        _editor.Load(template?.Spec ?? spec ?? new RunSpec());
        _title.Text = template is null ? T("Neue Vorlage", "New template") : template.Name;
        _subtitle.Text = template is null
            ? T("Ein gespeichertes „Container ausführen“: Image, Ports, Variablen, Volumes … – auf allen Geräten der Cloud gleich.",
                "A saved “Run a container”: image, ports, variables, volumes … – the same on every device of the cloud.")
            : template.Description.Length > 0 ? template.Description : T("Vorlage für „Container ausführen“", "Template for “Run a container”");
        _deleteButton.IsVisible = template is not null;
        _tabs.SelectedIndex = 0;
        UpdateActions();
        _ = _editor.LoadChoicesAsync();
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _name.Focus(), Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>The page is left: a running start is cancelled.</summary>
    public void Leave() => _running?.Cancel();

    /// <summary>Creates or updates the template; null when the business layer refused it (the error shows at its field).</summary>
    public RunTemplate? Save()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        try
        {
            var name = _name.Text ?? "";
            var description = _description.Text ?? "";
            var spec = _editor.Read();
            var template = _template is null ? TemplateService.Create(name, description, spec) : TemplateService.Update(_template.Id, name, description, spec);
            _template = template;
            _title.Text = template.Name;
            _subtitle.Text = template.Description.Length > 0 ? template.Description : T("Vorlage für „Container ausführen“", "Template for “Run a container”");
            _deleteButton.IsVisible = true;
            return template;
        }
        catch (BusinessException exception)
        {
            PageLayout.ShowError(this, _tabs, _message, exception);
            return null;
        }
    }

    /// <summary>Saves, then starts a container from the template (pulling the image when needed; the progress shows).</summary>
    public async Task RunAsync()
    {
        if (_running is not null || Save() is not { } template)
        {
            return;
        }

        var running = _running = new CancellationTokenSource();
        _progress.Value = 0;
        _note.IsVisible = true;
        _progressText.Text = T("Bereite vor …", "Preparing …");
        UpdateActions();
        try
        {
            var progress = new Progress<PullProgress>(step =>
            {
                _progress.Value = step.Overall;
                _progressText.Text = step.LayerId is null ? step.Status : $"{step.Status} {step.LayerId}";
            });
            var id = await TemplateService.RunAsync(template.Id, progress, running.Token);
            _note.IsVisible = false;
            Started?.Invoke(this, id);
        }
        catch (OperationCanceledException)
        {
            _note.IsVisible = false;
        }
        catch (BusinessException exception)
        {
            _note.IsVisible = false;
            PageLayout.ShowError(this, _tabs, _message, exception);
        }
        finally
        {
            _running = null;
            UpdateActions();
        }
    }

    private async Task DeleteAsync()
    {
        if (_template is not { } template)
        {
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Vorlage löschen?", "Delete template?"),
                F("Die Vorlage „{0}“ wird gelöscht – auf allen Geräten der Cloud. Container, die aus ihr gestartet wurden, bleiben.",
                    "The template “{0}” will be deleted – on every device of the cloud. Containers started from it stay.", template.Name), T("Löschen", "Delete"), isDestructive: true))
        {
            return;
        }

        try
        {
            TemplateService.Delete(template.Id);
            Closed?.Invoke(this, new TemplateFormResult(F("Die Vorlage „{0}“ ist gelöscht.", "The template “{0}” is deleted.", template.Name), null));
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private void UpdateActions()
    {
        var running = _running is not null;
        _saveButton.IsEnabled = !running;
        _runButton.IsEnabled = !running && AccessGuard.CanChange;
        _deleteButton.IsEnabled = !running;
    }
}

/// <summary>What the template form tells its list when it closes: a message, and the template to select (or none).</summary>
public sealed record TemplateFormResult(string Message, Guid? Select);
