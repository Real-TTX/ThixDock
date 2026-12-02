using Avalonia;
using Avalonia.Automation;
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
/// "Lokale Engine hinzufügen" – the quick add of an engine of this computer, and the update page of an added one. New: the engines found here
/// as tiles (Docker Desktop, Podman, Colima … – also Docker Desktop installed but not running), each with "Hinzufügen" (added, ThixDock shows it
/// at once); under them an own address (name, pipe or socket) with Hinzufügen, Testen, Zurück. An added one: name and address with Speichern,
/// Testen, Zurück … Entfernen. The business layer checks everything (<see cref="LocalEngineService"/>); an error shows at its field.
/// </summary>
public sealed class LocalEngineForm : UserControl
{
    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly InfoBar _message = new();
    private readonly TextBlock _foundTitle = new() { Text = "Auf diesem Computer" };
    private readonly TextBlock _foundNote = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TilePanel _found = new() { MinTileWidth = 260, Spacing = 12 };
    private readonly TextBlock _ownTitle = new() { Text = "Eigene Adresse" };
    private readonly TextBox _name = FormFields.TextBox("z. B. Docker Desktop");
    private readonly TextBox _address = FormFields.TextBox(OperatingSystem.IsWindows()
        ? "z. B. dockerDesktopLinuxEngine oder npipe:////./pipe/docker_engine"
        : "z. B. /var/run/docker.sock oder ~/.colima/default/docker.sock", mono: true);
    private readonly StackPanel _quickAdd;
    private readonly Button _saveButton = PageLayout.Primary("plus", "Hinzufügen");
    private readonly Button _testButton = PageLayout.Button("plug", "Testen");
    private readonly Button _removeButton = PageLayout.Delete("Entfernen");
    private readonly List<Button> _addButtons = [];
    private Guid? _id;
    private CancellationTokenSource? _testing;

    public LocalEngineForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _foundTitle.Themed("MatText.SectionTitle");
        _ownTitle.Themed("MatText.SectionTitle");
        _foundNote.Themed("MatText.Muted");
        AutomationProperties.SetName(_address, "Adresse");

        var fields = FormFields.Column(
            FormFields.Field("Name", _name, nameof(LocalEngineInput.Name)),
            FormFields.Field("Adresse", _address, nameof(LocalEngineInput.Address), OperatingSystem.IsWindows()
                ? "Die Named Pipe der Engine: ihr Name, \\\\.\\pipe\\… oder npipe://…. Andere Computer erreichst du über „Neue Verbindung“."
                : "Der Socket der Engine: der ganze Pfad oder unix://…. Andere Computer erreichst du über „Neue Verbindung“."));
        fields.Margin = new Thickness(0);
        _quickAdd = new StackPanel { Spacing = 10, Children = { _foundTitle, _foundNote, _found } };
        var body = new StackPanel { Spacing = 10, Margin = new Thickness(0, 12, 0, 0), Children = { _quickAdd, _ownTitle, fields } };
        _ownTitle.Margin = new Thickness(0, 14, 0, 0);

        _saveButton.IsDefault = true;
        _saveButton.Click += (_, _) => Save();
        _testButton.Click += async (_, _) => await TestAsync();
        _removeButton.Click += async (_, _) => await RemoveAsync();
        var back = PageLayout.Back();
        back.Click += (_, _) => Close(null);

        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message,
            new ScrollViewer { Content = body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled },
            new ActionBar { Children = { _saveButton, _testButton, back, _removeButton } });
    }

    /// <summary>The page was left (with what to say on the list, or null).</summary>
    public event EventHandler<string?>? Closed;

    public InfoBar Message => _message;

    public TextBox NameBox => _name;

    public TextBox AddressBox => _address;

    public Button SaveButton => _saveButton;

    public Button TestButton => _testButton;

    public Button RemoveButton => _removeButton;

    /// <summary>The "Hinzufügen" buttons of the offered engines, in the order of the tiles (tests).</summary>
    public IReadOnlyList<Button> AddButtons => _addButtons;

    /// <summary>The offered engines as shown (tests).</summary>
    public IReadOnlyList<LocalEngineCandidate> Candidates { get; private set; } = [];

    /// <summary>The added engine being changed (null: the quick add).</summary>
    public Guid? EngineId => _id;

    /// <summary>Fills the page: the quick add (null) or an added engine.</summary>
    public void Load(LocalEngine? engine)
    {
        _testing?.Cancel();
        _id = engine?.Id;
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _title.Text = engine is null ? "Lokale Engine hinzufügen" : $"Lokale Engine „{engine.Name}“";
        _subtitle.Text = engine is null
            ? "Eine Docker-Engine dieses Computers in die Liste: sie bleibt dort unter ihrem Namen, auch wenn sie gerade nicht läuft. Sie gilt nur auf diesem Gerät."
            : $"{LocalEngineService.EndpointOf(engine).Text} · nur auf diesem Gerät";
        _name.Text = engine?.Name ?? "";
        _address.Text = engine is null ? "" : LocalEngineService.EndpointOf(engine).Text;
        _quickAdd.IsVisible = engine is null;
        _ownTitle.IsVisible = engine is null;
        _saveButton.Content = engine is null ? new IconLabel { Icon = "plus", Text = "Hinzufügen" } : new IconLabel { Icon = "save", Text = "Speichern" };
        _removeButton.IsVisible = engine is not null;
        if (engine is null)
        {
            ShowCandidates();
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() => (engine is null && _addButtons.FirstOrDefault(button => button.IsEnabled) is { } first ? first : (Control)_name).Focus(),
            Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>What the form says now.</summary>
    public LocalEngineInput Read() => new(_name.Text ?? "", _address.Text ?? "");

    /// <summary>The engines found here as tiles; an added one says so instead of offering itself again.</summary>
    private void ShowCandidates()
    {
        Candidates = LocalEngineService.Candidates();
        _found.Children.Clear();
        _addButtons.Clear();
        _foundNote.Text = Candidates.Count == 0
            ? "ThixDock findet auf diesem Computer keine Docker-Engine (Docker Desktop, Podman, Colima, OrbStack, Rancher Desktop). Läuft eine unter einer "
              + "anderen Adresse, trag sie unten ein – oder richte die ThixDock-Engine ein."
            : "Ein Klick auf „Hinzufügen“ nimmt die Engine in die Liste, und ThixDock zeigt sie gleich.";
        foreach (var candidate in Candidates)
        {
            _found.Children.Add(Tile(candidate));
        }
    }

    private Border Tile(LocalEngineCandidate candidate)
    {
        var name = new TextBlock { Text = candidate.Name, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var title = new DockPanel { Children = { new MatIcon { Icon = "server", Size = 16, Margin = new Thickness(0, 0, 8, 0) }.Use(MatIcon.ForegroundProperty, "Mat.AccentText"), name } };
        DockPanel.SetDock(title.Children[0], Dock.Left);
        var address = new TextBlock { Text = candidate.Address, FontFamily = MatTheme.MonoFont(), FontSize = MatTokens.Type.FsXs, TextTrimming = TextTrimming.CharacterEllipsis };
        address.Themed("MatText.Muted");
        ToolTip.SetTip(address, candidate.Address);
        var state = new StatePill().Show(candidate.IsRunning ? "Läuft" : candidate.Description, candidate.IsRunning ? "Mat.Success" : "Mat.TextFaint");
        Control action;
        if (candidate.IsAdded)
        {
            action = DataTable.Badge("In der Liste");
        }
        else
        {
            var add = PageLayout.Button("plus", "Hinzufügen");
            AutomationProperties.SetName(add, $"{candidate.Name} hinzufügen");
            add.IsEnabled = !AccessPolicy.IsConfigurationLocked;
            add.Click += (_, _) => QuickAdd(candidate);
            _addButtons.Add(add);
            action = add;
        }

        action.HorizontalAlignment = HorizontalAlignment.Left;
        action.Margin = new Thickness(0, 4, 0, 0);
        return new Border
        {
            Padding = new Thickness(MatTokens.Size.Space4, 14),
            Child = new StackPanel { Spacing = 6, Children = { title, address, state, action } },
        }.Themed("MatCard");
    }

    /// <summary>The quick add: in the list and shown at once.</summary>
    private void QuickAdd(LocalEngineCandidate candidate)
    {
        try
        {
            var engine = LocalEngineService.Add(candidate);
            EngineService.Select(LocalEngineService.KeyOf(engine));
            Close($"„{engine.Name}“ ist in der Liste – ThixDock zeigt sie jetzt.");
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private void Save()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        try
        {
            if (_id is { } id)
            {
                var saved = LocalEngineService.Update(id, Read());
                Close($"„{saved.Name}“ ist gespeichert.");
                return;
            }

            var engine = LocalEngineService.Create(Read());
            EngineService.Select(LocalEngineService.KeyOf(engine));
            Close($"„{engine.Name}“ ist in der Liste – ThixDock zeigt sie jetzt.");
        }
        catch (BusinessException exception)
        {
            PageLayout.ShowError(this, null, _message, exception);
        }
    }

    private async Task TestAsync()
    {
        FormErrors.ShowError(this, null, "");
        _testing?.Cancel();
        var testing = _testing = new CancellationTokenSource();
        _testButton.IsEnabled = false;
        _message.Show("Verbinde …", InfoSeverity.Info);
        try
        {
            var info = await LocalEngineService.TestAsync(Read(), testing.Token);
            if (!testing.IsCancellationRequested)
            {
                _message.Show(EnginesPage.Answer(info), InfoSeverity.Success);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (BusinessException exception)
        {
            if (!testing.IsCancellationRequested)
            {
                _message.Hide();
                PageLayout.ShowError(this, null, _message, exception);
            }
        }
        finally
        {
            _testButton.IsEnabled = true;
            if (_testing == testing)
            {
                _testing = null;
            }
        }
    }

    private async Task RemoveAsync()
    {
        if (_id is not { } id)
        {
            return;
        }

        var name = LocalEngineService.Get(id)?.Name ?? _name.Text ?? "";
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Aus der Liste entfernen?",
                $"ThixDock nimmt „{name}“ aus der Liste. Die Engine selbst bleibt, wie sie ist – solange sie läuft, findet ThixDock sie weiter.", "Entfernen",
                isDestructive: true))
        {
            return;
        }

        try
        {
            LocalEngineService.Remove(id);
            Close($"„{name}“ ist aus der Liste entfernt.");
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private void Close(string? done)
    {
        _testing?.Cancel();
        _testing = null;
        Closed?.Invoke(this, done);
    }
}
