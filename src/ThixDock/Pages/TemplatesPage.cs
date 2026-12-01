using Avalonia;
using Avalonia.Controls;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>
/// "Vorlagen": the saved "run a container" configurations (synced through the cloud) – the toolbar above the table (search, filter, sort), the
/// actions below (Neue Vorlage, Ausführen, Bearbeiten, Im Formular öffnen … Löschen) and the create/update page of one template
/// (<see cref="TemplateForm"/>). A started container opens on the page Container. The list follows the changes of the templates (also from the cloud).
/// </summary>
public sealed class TemplatesPage : UserControl, IEnginePage
{
    private static readonly string[] Filters = ["Alle", "Mit Ports", "Mit Volumes"];
    private static readonly string[] Sorts = ["Nach Name", "Zuletzt geändert"];

    private readonly ListToolbar _toolbar = new("Vorlagen suchen", Filters, Sorts);
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _newButton = PageLayout.Primary("plus", "Neue Vorlage");
    private readonly Button _runButton = PageLayout.Button("play", "Ausführen");
    private readonly Button _editButton = PageLayout.Button("edit", "Bearbeiten");
    private readonly Button _openFormButton = PageLayout.Button("external", "Im Formular öffnen");
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly Control _listView;
    private readonly TemplateForm _form = new();
    private IReadOnlyList<RunTemplate> _templates = [];
    private CancellationTokenSource? _running;

    public TemplatesPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn("Name", new GridLength(3, GridUnitType.Star), row => DataTable.TwoLines(((RunTemplate)row).Name, ((RunTemplate)row).Description, "template")),
            new TableColumn("Image", new GridLength(2, GridUnitType.Star), row => DataTable.Text(((RunTemplate)row).Spec.Image, muted: true)),
            new TableColumn("Ports", new GridLength(2, GridUnitType.Star), row => DataTable.Text(PortsText(((RunTemplate)row).Spec), muted: true, mono: true)),
            new TableColumn("Geändert", new GridLength(130), row => DataTable.Text(Texts.Ago(((RunTemplate)row).UpdateDate), muted: true)),
        ], "Vorlagen")
        {
            KeyOf = row => ((RunTemplate)row).Id,
            EmptyText = "Keine Vorlagen. Lege eine mit „Neue Vorlage“ an – oder speichere ein ausgefülltes „Container ausführen“ mit „Als Vorlage speichern“.",
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, row) => ShowForm((RunTemplate)row);

        _form.Closed += (_, result) =>
        {
            if (result is not null)
            {
                _message.Show(result.Message, InfoSeverity.Success);
            }
            else
            {
                _message.Hide();
            }

            ShowList();
            if (result?.Select is { } id && _templates.FirstOrDefault(template => template.Id == id) is { } saved)
            {
                _table.SelectedItem = saved;
            }
        };
        _form.Started += (_, id) => OpenContainer(id);

        _toolbar.Changed += (_, _) => Show();
        _listView = BuildList();
        Content = _listView;

        EngineService.StatusChanged += (_, _) => Ui.Post(UpdateActions);
        DataEvents.Changed += (_, change) =>
        {
            if (change.Kind == EntityKind.Template)
            {
                Ui.Post(Load);
            }
        };
    }

    public DataTable Table => _table;

    public ListToolbar Toolbar => _toolbar;

    public InfoBar Message => _message;

    public TemplateForm Form => _form;

    public Button NewButton => _newButton;

    public Button RunButton => _runButton;

    public Button EditButton => _editButton;

    public Button OpenFormButton => _openFormButton;

    public Button DeleteButton => _deleteButton;

    /// <summary>The templates loaded last (tests).</summary>
    public IReadOnlyList<RunTemplate> Templates => _templates;

    public void Refresh()
    {
        if (Content == _listView)
        {
            Load();
        }
    }

    public void ShowList()
    {
        _form.Leave();
        Content = _listView;
        Load();
    }

    /// <summary>The form of a new template, filled from a spec (from "Als Vorlage speichern").</summary>
    public void ShowNew(RunSpec spec, string name)
    {
        Content = _form;
        _form.Load(null, spec, name);
    }

    /// <summary>The templates of this computer (they are ThixDock's own data: no engine needed).</summary>
    private void Load()
    {
        _templates = TemplateService.List();
        Show();
    }

    private void Show()
    {
        IEnumerable<RunTemplate> shown = _templates.Where(template => _toolbar.Matches(template.Name, template.Description, template.Spec.Image));
        shown = _toolbar.FilterIndex switch
        {
            1 => shown.Where(template => template.Spec.Ports.Count > 0),
            2 => shown.Where(template => template.Spec.Mounts.Count > 0),
            _ => shown,
        };
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderByDescending(template => template.UpdateDate),
            _ => shown.OrderBy(template => template.Name, StringComparer.CurrentCultureIgnoreCase),
        };

        var list = shown.ToList();
        _table.Items = list.Cast<object>().ToList();
        _count.Text = list.Count == _templates.Count
            ? Texts.Count(_templates.Count, "Vorlage", "Vorlagen")
            : $"{list.Count} von {_templates.Count} Vorlagen";
        UpdateActions();
    }

    private Control BuildList()
    {
        _newButton.Click += (_, _) => ShowNew(new RunSpec(), "");
        _runButton.Click += async (_, _) => await RunAsync();
        _editButton.Click += (_, _) =>
        {
            if (Selected() is { } template)
            {
                ShowForm(template);
            }
        };
        _openFormButton.Click += (_, _) =>
        {
            if (Selected() is { } template && Ui.WindowOf(this) is MainWindow window)
            {
                window.ShowRunForm(template.Spec);
            }
        };
        ToolTip.SetTip(_openFormButton, "„Container ausführen“ mit den Werten der Vorlage – zum Anpassen vor dem Start.");
        _deleteButton.Click += async (_, _) => await DeleteAsync();

        var actions = new ActionBar { Children = { _newButton, _runButton, _editButton, _openFormButton, _deleteButton } };
        return PageLayout.List("Vorlagen",
            "Gespeicherte Formulare für „Container ausführen“: ein Container mit Image, Ports, Variablen und Volumes – mit einem Klick, auf jedem Gerät der Cloud.",
            _toolbar, _message, _table, actions, _count);
    }

    private void ShowForm(RunTemplate template)
    {
        Content = _form;
        _form.Load(template);
    }

    private RunTemplate? Selected() => _table.SelectedItems.Count == 1 ? _table.SelectedItem as RunTemplate : null;

    private void UpdateActions()
    {
        var one = Selected() is not null;
        _runButton.IsEnabled = one && _running is null && AccessGuard.CanChange;
        _editButton.IsEnabled = one;
        _openFormButton.IsEnabled = one;
        _deleteButton.IsEnabled = one;
    }

    /// <summary>Starts a container from the chosen template (pulling the image when needed), then shows it.</summary>
    private async Task RunAsync()
    {
        if (Selected() is not { } template || _running is not null)
        {
            return;
        }

        var running = _running = new CancellationTokenSource();
        UpdateActions();
        _message.Show($"„{template.Name}“ wird gestartet …", InfoSeverity.Info);
        try
        {
            var progress = new Progress<PullProgress>(step =>
            {
                if (!running.IsCancellationRequested)
                {
                    _message.Show($"„{template.Name}“: {step.Status}{(step.Overall > 0 ? $" ({step.Overall:P0})" : "")}", InfoSeverity.Info);
                }
            });
            var id = await TemplateService.RunAsync(template.Id, progress, running.Token);
            running.Cancel();
            _message.Show($"Ein Container aus „{template.Name}“ läuft.", InfoSeverity.Success);
            OpenContainer(id);
        }
        catch (OperationCanceledException)
        {
            _message.Hide();
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            _running = null;
            UpdateActions();
        }
    }

    private async Task DeleteAsync()
    {
        if (Selected() is not { } template)
        {
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Vorlage löschen?",
                $"Die Vorlage „{template.Name}“ wird gelöscht – auf allen Geräten der Cloud. Container, die aus ihr gestartet wurden, bleiben.", "Löschen", isDestructive: true))
        {
            return;
        }

        try
        {
            TemplateService.Delete(template.Id);
            _message.Show($"Die Vorlage „{template.Name}“ ist gelöscht.", InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        Load();
    }

    private void OpenContainer(string id)
    {
        if (Ui.WindowOf(this) is MainWindow window)
        {
            if (Content != _listView)
            {
                _form.Leave();
                Content = _listView;
                Load();
            }

            window.ShowContainers(id);
        }
    }

    /// <summary>"127.0.0.1:5432:5432, 8080:80/udp", or "–".</summary>
    internal static string PortsText(RunSpec spec)
    {
        if (spec.Ports.Count == 0)
        {
            return "–";
        }

        return string.Join(", ", spec.Ports.Select(port =>
            $"{(port.HostIp.Length > 0 ? port.HostIp + ":" : "")}{(port.HostPort > 0 ? port.HostPort + ":" : "")}{port.ContainerPort}{(port.Protocol == "tcp" ? "" : "/" + port.Protocol)}"));
    }
}
