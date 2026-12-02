using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>
/// "Engines": the card of the ThixDock engine on top (<see cref="ThixEngineCard"/>), then every engine ThixDock can show – this computer's (found
/// or added), the ThixDock engine, the saved connections – with the toolbar above (search, filter, sort) and the actions below (Verwenden, Lokale
/// Engine hinzufügen, Neue Verbindung, Bearbeiten, Testen … Löschen). "Lokale Engine hinzufügen" is the quick add (<see cref="LocalEngineForm"/>),
/// which also changes an added engine; a connection opens in its create/update page (<see cref="ConnectionForm"/>). The list follows the engine,
/// the added engines, the connections (also from the cloud) and the ThixDock engine.
/// </summary>
public sealed class EnginesPage : UserControl, IEnginePage
{
    private static readonly string[] Filters = ["Alle", "Dieser Computer", "Verbindungen"];
    private static readonly string[] Sorts = ["Nach Name", "Nach Art"];

    private readonly ListToolbar _toolbar = new("Engines suchen", Filters, Sorts);
    private readonly TextBlock _remoteNote = new() { Text = "Verbindungen zu anderen Computern sind durch eine Richtlinie abgeschaltet.", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly ThixEngineCard _card = new();
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _useButton = PageLayout.Primary("check", "Verwenden");
    private readonly Button _addLocalButton = PageLayout.Button("server", "Lokale Engine hinzufügen");
    private readonly Button _newButton = PageLayout.Button("plus", "Neue Verbindung");
    private readonly Button _editButton = PageLayout.Button("edit", "Bearbeiten");
    private readonly Button _testButton = PageLayout.Button("plug", "Testen");
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly Control _listView;
    private readonly ConnectionForm _form = new();
    private readonly LocalEngineForm _localForm = new();
    private List<EngineTarget> _targets = [];
    private CancellationTokenSource? _testing;

    public EnginesPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn("Name", new GridLength(3, GridUnitType.Star), row => NameCell((EngineTarget)row)),
            new TableColumn("Art", new GridLength(130), row => DataTable.Text(Texts.SourceOf(((EngineTarget)row).Source), muted: true)),
            new TableColumn("Adresse", new GridLength(3, GridUnitType.Star), row => DataTable.Text(((EngineTarget)row).Endpoint.Text, muted: true, mono: true)),
            new TableColumn("Zustand", new GridLength(3, GridUnitType.Star), row => StateCell((EngineTarget)row)),
        ], "Engines")
        {
            KeyOf = row => ((EngineTarget)row).Key,
            EmptyText = "Keine Engine gefunden. Richte die ThixDock-Engine ein, füge eine Engine dieses Computers hinzu oder lege eine Verbindung zu einem anderen Computer an.",
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, row) =>
        {
            if (row is EngineTarget { ConnectionId: { } id })
            {
                ShowConnection(id);
            }
            else if (row is EngineTarget { LocalEngineId: { } localId } && !AccessPolicy.IsConfigurationLocked)
            {
                ShowLocalEngine(localId);
            }
            else
            {
                Use();
            }
        };

        _remoteNote.Themed("MatText.Muted");
        _toolbar.AddExtra(_remoteNote);
        _toolbar.Changed += (_, _) => Show();
        _form.Closed += (_, done) =>
        {
            ShowList();
            if (done is not null)
            {
                _message.Show(done, InfoSeverity.Success);
            }
        };
        _localForm.Closed += (_, done) =>
        {
            ShowList();
            if (done is not null)
            {
                _message.Show(done, InfoSeverity.Success);
            }
        };
        _listView = BuildList();
        Content = _listView;

        EngineService.StatusChanged += (_, _) => Ui.Post(() =>
        {
            if (Content == _listView)
            {
                Load();
            }
        });
        LocalEngineService.Changed += (_, _) => Ui.Post(() =>
        {
            if (Content == _localForm && _localForm.EngineId is { } id && LocalEngineService.Get(id) is null)
            {
                ShowList();
            }
            else if (Content == _listView)
            {
                Load();
            }
        });
        DataEvents.Changed += (_, change) =>
        {
            if (change.Kind == EntityKind.Connection)
            {
                Ui.Post(OnConnectionsChanged);
            }
        };
        Load();
    }

    public DataTable Table => _table;

    public ListToolbar Toolbar => _toolbar;

    public InfoBar Message => _message;

    public ThixEngineCard EngineCard => _card;

    public ConnectionForm Form => _form;

    public Button UseButton => _useButton;

    public Button AddLocalButton => _addLocalButton;

    public LocalEngineForm LocalForm => _localForm;

    public Button NewButton => _newButton;

    public Button EditButton => _editButton;

    public Button TestButton => _testButton;

    public Button DeleteButton => _deleteButton;

    public TextBlock RemoteNote => _remoteNote;

    /// <summary>The engines shown last (tests).</summary>
    public IReadOnlyList<EngineTarget> Targets => _targets;

    public void Refresh()
    {
        if (Content == _listView)
        {
            _card.Refresh();
            Load();
        }
    }

    public void ShowList()
    {
        Content = _listView;
        _card.Refresh();
        Load();
    }

    /// <summary>The form of a new connection.</summary>
    public void ShowNewConnection()
    {
        if (AccessPolicy.AreRemoteEnginesDisabled)
        {
            return;
        }

        _form.Load(null);
        Content = _form;
    }

    /// <summary>The quick add of an engine of this computer.</summary>
    public void ShowAddLocalEngine()
    {
        if (AccessPolicy.IsConfigurationLocked)
        {
            _message.Show("Die Einstellungen wurden von einem Administrator gesperrt: Engines lassen sich nicht hinzufügen.", InfoSeverity.Info);
            return;
        }

        _localForm.Load(null);
        Content = _localForm;
    }

    /// <summary>The page of an added engine of this computer.</summary>
    public void ShowLocalEngine(Guid id)
    {
        if (AccessPolicy.IsConfigurationLocked)
        {
            _message.Show("Die Einstellungen wurden von einem Administrator gesperrt: Engines lassen sich nicht ändern.", InfoSeverity.Info);
            return;
        }

        if (LocalEngineService.Get(id) is not { } engine)
        {
            _message.Show("Diese Engine ist nicht mehr in der Liste.", InfoSeverity.Warning);
            Load();
            return;
        }

        _localForm.Load(engine);
        Content = _localForm;
    }

    /// <summary>The form of a saved connection.</summary>
    public void ShowConnection(Guid id)
    {
        if (ConnectionService.Get(id) is not { } connection)
        {
            _message.Show("Diese Verbindung gibt es nicht mehr.", InfoSeverity.Warning);
            Load();
            return;
        }

        _form.Load(connection);
        Content = _form;
    }

    /// <summary>"Docker 28.5.1 auf Ubuntu 24.04 (x86_64), 4 CPUs, 7,8 GB" – what a tested engine said about itself.</summary>
    internal static string Answer(EngineInfo info)
    {
        var system = info.OperatingSystem.Length > 0 ? $" auf {info.OperatingSystem}{(info.Architecture.Length > 0 ? $" ({info.Architecture})" : "")}" : "";
        var resources = info.Cpus > 0 ? $", {info.Cpus} CPUs, {Ui.FormatSize(info.Memory)} Arbeitsspeicher" : "";
        return $"Die Engine antwortet: Docker {info.ServerVersion}{system}{resources}.";
    }

    /// <summary>Reads the engines again and shows them.</summary>
    public void Load()
    {
        _targets = EngineService.Targets().ToList();
        Show();
    }

    private void OnConnectionsChanged()
    {
        if (Content == _form && _form.ConnectionId is { } id && ConnectionService.Get(id) is null)
        {
            // deleted elsewhere (another device through the cloud)
            ShowList();
            _message.Show("Die Verbindung wurde auf einem anderen Gerät gelöscht.", InfoSeverity.Info);
            return;
        }

        if (Content == _listView)
        {
            Load();
        }
    }

    /// <summary>The engines after search, filter and sort.</summary>
    private void Show()
    {
        IEnumerable<EngineTarget> shown = _targets.Where(target => _toolbar.Matches(target.Name, target.Description, target.Endpoint.Text, Texts.SourceOf(target.Source)));
        shown = _toolbar.FilterIndex switch
        {
            1 => shown.Where(target => target.Source != EngineSource.Connection),
            2 => shown.Where(target => target.Source == EngineSource.Connection),
            _ => shown,
        };
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderBy(target => SourceOrder(target.Source)).ThenBy(target => target.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => shown.OrderBy(target => target.Name, StringComparer.CurrentCultureIgnoreCase),
        };

        var list = shown.ToList();
        _table.Items = list.Cast<object>().ToList();
        _count.Text = list.Count == _targets.Count ? Texts.Count(_targets.Count, "Engine", "Engines") : $"{list.Count} von {_targets.Count} Engines";
        _remoteNote.IsVisible = AccessPolicy.AreRemoteEnginesDisabled;
        UpdateActions();
    }

    private static int SourceOrder(EngineSource source) => source switch
    {
        EngineSource.ThixEngine => 0,
        EngineSource.Local => 1,
        EngineSource.Demo => 2,
        _ => 3,
    };

    private Control BuildList()
    {
        _useButton.Click += (_, _) => Use();
        _addLocalButton.Click += (_, _) => ShowAddLocalEngine();
        _newButton.Click += (_, _) => ShowNewConnection();
        _editButton.Click += (_, _) =>
        {
            if (Selected() is { ConnectionId: { } id })
            {
                ShowConnection(id);
            }
            else if (Selected() is { LocalEngineId: { } localId })
            {
                ShowLocalEngine(localId);
            }
        };
        _testButton.Click += async (_, _) => await TestAsync();
        _deleteButton.Click += async (_, _) => await DeleteAsync();

        var actions = new ActionBar { Children = { _useButton, _addLocalButton, _newButton, _editButton, _testButton, _deleteButton } };
        return PageLayout.List("Engines",
            "Die Docker-Engines, die ThixDock zeigen kann: die eigene ThixDock-Engine, die Engines dieses Computers (Docker Desktop und Co. findet ThixDock selbst; "
            + "mit „Lokale Engine hinzufügen“ bleiben sie unter ihrem Namen in der Liste) und deine Verbindungen zu anderen Computern. "
            + "Mit „Verwenden“ zeigen alle Seiten die gewählte Engine.",
            _toolbar, _message, _table, actions, _count, _card);
    }

    private EngineTarget? Selected() => _table.SelectedItem as EngineTarget;

    private void UpdateActions()
    {
        var selected = Selected();
        var remoteAllowed = !AccessPolicy.AreRemoteEnginesDisabled;
        var isConnection = selected?.Source == EngineSource.Connection && selected.ConnectionId is not null;
        var isAdded = selected?.LocalEngineId is not null;
        var configurable = !AccessPolicy.IsConfigurationLocked;
        _useButton.IsEnabled = selected is not null && selected.Key != EngineService.Current?.Key;
        _addLocalButton.IsEnabled = configurable;
        _newButton.IsEnabled = remoteAllowed;
        _editButton.IsEnabled = (isConnection && remoteAllowed) || (isAdded && configurable);
        _testButton.IsEnabled = _testing is null
                                && ((isConnection && remoteAllowed) || selected?.Source == EngineSource.Local
                                    || (selected?.Source == EngineSource.ThixEngine && ThixEngineService.IsRunning));
        _deleteButton.IsEnabled = (isConnection && remoteAllowed) || (isAdded && configurable);

        // an added engine leaves the list ("Entfernen" – the engine stays); a connection is deleted on every device
        if (_deleteButton.Content is IconLabel deleteLabel)
        {
            deleteLabel.Text = isAdded ? "Entfernen" : "Löschen";
        }
    }

    private void Use()
    {
        if (Selected() is not { } target)
        {
            return;
        }

        try
        {
            EngineService.Select(target.Key);
            _message.Show($"ThixDock zeigt jetzt „{target.Name}“.", InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        Load();
    }

    private async Task TestAsync()
    {
        if (Selected() is not { } target)
        {
            return;
        }

        var testing = _testing = new CancellationTokenSource();
        UpdateActions();
        _message.Show($"Verbinde mit „{target.Name}“ …", InfoSeverity.Info);
        try
        {
            var info = target.ConnectionId is { } id && ConnectionService.Get(id) is { } connection
                ? await ConnectionService.TestAsync(new ConnectionInput(connection.Name, connection.Kind, connection.Host, connection.Port, connection.UserName,
                    connection.KeyFile, connection.CertificateFolder, connection.IsReadOnly, connection.Description), testing.Token)
                : await EngineService.TestAsync(target.Key, testing.Token);
            _message.Show($"„{target.Name}“: {Answer(info)}", InfoSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            _message.Hide();
        }
        catch (BusinessException exception)
        {
            _message.Show($"„{target.Name}“: {exception.Message}", InfoSeverity.Error);
        }
        finally
        {
            _testing = null;
            testing.Dispose();
            UpdateActions();
        }
    }

    private async Task DeleteAsync()
    {
        if (Selected() is { LocalEngineId: { } localId } added)
        {
            await RemoveLocalAsync(localId, added.Name);
            return;
        }

        if (Selected() is not { ConnectionId: { } id } target)
        {
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Verbindung löschen?",
                $"Die Verbindung „{target.Name}“ wird auf allen deinen Geräten gelöscht. Die Engine auf dem anderen Computer bleibt, wie sie ist.", "Löschen",
                isDestructive: true))
        {
            return;
        }

        try
        {
            ConnectionService.Delete(id);
            _message.Show($"Die Verbindung „{target.Name}“ ist gelöscht.", InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        Load();
    }

    private async Task RemoveLocalAsync(Guid id, string name)
    {
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Aus der Liste entfernen?",
                $"ThixDock nimmt „{name}“ aus der Liste. Die Engine selbst bleibt, wie sie ist – solange sie läuft, findet ThixDock sie weiter.", "Entfernen",
                isDestructive: true))
        {
            return;
        }

        try
        {
            LocalEngineService.Remove(id);
            _message.Show($"„{name}“ ist aus der Liste entfernt.", InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        Load();
    }

    private static Control NameCell(EngineTarget target) => DataTable.TwoLines(target.Name, target.Description, target.Source switch
    {
        EngineSource.Connection => "plug",
        EngineSource.Demo => "box",
        _ => "server",
    });

    /// <summary>The chosen engine: its state and "Gewählt"; the others "–"; a connection only to look at: "Nur ansehen".</summary>
    private static Control StateCell(EngineTarget target)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (target.Key == EngineService.Current?.Key)
        {
            var status = EngineService.Status;
            var (word, token) = status.Target?.Key == target.Key ? Words(status) : ("Verbinde …", "Mat.Warning");
            var pill = new StatePill().Show(word, token);
            pill.Margin = new Thickness(0, 0, 10, 0);
            pill.VerticalAlignment = VerticalAlignment.Center;
            ToolTip.SetTip(pill, status.Message.Length > 0 ? status.Message : null);
            panel.Children.Add(pill);
            panel.Children.Add(DataTable.Badge("Gewählt", soft: false).With(badge => badge.Margin = new Thickness(0, 0, 6, 0)));
        }
        else
        {
            panel.Children.Add(DataTable.Text("–", muted: true).With(text => text.Margin = new Thickness(0, 0, 10, 0)));
        }

        if (target.IsReadOnly)
        {
            panel.Children.Add(DataTable.Badge("Nur ansehen"));
        }

        return panel;
    }

    private static (string Word, string Token) Words(EngineStatus status) => status.State switch
    {
        EngineState.Running when status.Info is { ServerVersion.Length: > 0 } info => ($"Läuft · Docker {info.ServerVersion}", "Mat.Success"),
        EngineState.Running => ("Läuft", "Mat.Success"),
        EngineState.Connecting => ("Verbinde …", "Mat.Warning"),
        EngineState.Stopped => ("Gestoppt", "Mat.TextFaint"),
        EngineState.NotSetUp => ("Nicht eingerichtet", "Mat.TextFaint"),
        EngineState.Unreachable => ("Nicht erreichbar", "Mat.Danger"),
        _ => ("…", "Mat.TextFaint"),
    };
}
