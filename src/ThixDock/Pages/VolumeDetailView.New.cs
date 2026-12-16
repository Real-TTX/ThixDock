using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock.Pages;

/// <summary>
/// A new volume on the same page as an existing one (UI rule: one page per item): the tabs Allgemein (name, driver), Optionen (the options of
/// the driver: an NFS or CIFS share for "local") and Labels, the buttons Anlegen and Zurück. Docker cannot change a volume once it exists, so
/// after "Anlegen" the page shows the new volume (Übersicht, Inspect … Löschen). The business layer checks everything; an error shows at its
/// field (on its tab).
/// </summary>
public sealed partial class VolumeDetailView
{
    private readonly TextBox _nameBox = FormFields.TextBox(T("z. B. postgres-daten", "e.g. postgres-data"));
    private readonly ComboBox _driverBox = new() { MinWidth = 220, ItemsSource = VolumeService.Drivers, SelectedIndex = 0 };
    private readonly RowsEditor<EnvironmentVariable> _optionsEditor = Editors.KeyValues(T("Option hinzufügen", "Add option"), "option", T("Wert", "Value"));
    private readonly RowsEditor<EnvironmentVariable> _labelsEditor = Editors.KeyValues(T("Label hinzufügen", "Add label"), T("schlüssel", "key"), T("Wert", "Value"));
    private readonly Button _createButton = PageLayout.Primary("plus", T("Anlegen", "Create"));
    private TabItem[] _newTabs = [];
    private bool _isNew;

    /// <summary>True while the page shows a volume still to be created.</summary>
    public bool IsNew => _isNew;

    /// <summary>The tabs of a new volume: Allgemein, Optionen, Labels.</summary>
    public IReadOnlyList<TabItem> NewTabs => _newTabs;

    public TextBox NameBox => _nameBox;

    public ComboBox DriverBox => _driverBox;

    public RowsEditor<EnvironmentVariable> Options => _optionsEditor;

    public RowsEditor<EnvironmentVariable> Labels => _labelsEditor;

    public Button CreateButton => _createButton;

    /// <summary>Shows the page empty for a new volume.</summary>
    public void LoadNew()
    {
        _refreshTimer.Stop();
        _name = null;
        _details = null;
        _title.Text = T("Neues Volume", "New volume");
        _subtitle.Text = T("Ein Volume mit Namen für die Daten von Containern. Ohne Optionen liegt es auf der Festplatte der Engine.",
            "A named volume for the data of containers. Without options it lives on the engine’s disk.");
        _state.IsVisible = false;
        _message.Hide();
        _inspect.Clear();
        _facts.Facts = [];
        _users.Children.Clear();
        FormErrors.ShowError(this, null, "");
        _nameBox.Text = "";
        _driverBox.SelectedIndex = 0;
        _optionsEditor.Values = [];
        _labelsEditor.Values = [];
        ShowMode(isNew: true);
        _tabs.SelectedItem = _newTabs[0];
        _createButton.IsEnabled = AccessGuard.CanChange;
        Dispatcher.UIThread.Post(() => _nameBox.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>What the fields of a new volume hold.</summary>
    public VolumeInput Read() => new(_nameBox.Text ?? "", _driverBox.SelectedItem as string ?? "local", _optionsEditor.Values, _labelsEditor.Values);

    /// <summary>Creates the volume; the page then shows it.</summary>
    public async Task CreateAsync()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        _createButton.IsEnabled = false;
        try
        {
            var volume = await VolumeService.CreateAsync(Read());
            Load(volume.Name);
            _message.Show(F("Das Volume „{0}“ wurde angelegt.", "The volume “{0}” was created.", VolumesPage.Short(volume.Name)), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            PageLayout.ShowError(this, _tabs, _message, exception);
        }
        finally
        {
            _createButton.IsEnabled = AccessGuard.CanChange;
        }
    }

    /// <summary>The tabs of a new volume behind the tabs of an existing one (only one set shows) and the button Anlegen.</summary>
    private void BuildNewVolume()
    {
        AutomationProperties.SetName(_nameBox, "Name");
        AutomationProperties.SetName(_driverBox, T("Treiber", "Driver"));
        var general = FormFields.Column(
            FormFields.Field("Name", _nameBox, nameof(VolumeInput.Name), T("Buchstaben, Ziffern, „_“, „.“ und „-“; so nennst du es beim Ausführen eines Containers.",
                "Letters, digits, “_”, “.” and “-”; that is what you call it when you run a container.")),
            FormFields.Field(T("Treiber", "Driver"), _driverBox, nameof(VolumeInput.Driver), T("„local“ legt das Volume auf der Engine an – oder bindet mit Optionen eine Freigabe ein.",
                "“local” creates the volume on the engine – or mounts a share with options.")));
        var options = FormFields.Column(
            FormFields.Hint(T("Ohne Optionen liegt das Volume auf der Engine. Eine NFS-Freigabe: type=nfs, o=addr=192.168.1.10,rw, device=:/pfad/der/freigabe. " +
                              "Eine Windows-Freigabe (CIFS): type=cifs, o=addr=nas,username=…,password=…, device=//nas/freigabe.",
                "Without options the volume lives on the engine. An NFS share: type=nfs, o=addr=192.168.1.10,rw, device=:/path/of/the/share. " +
                "A Windows share (CIFS): type=cifs, o=addr=nas,username=…,password=…, device=//nas/share.")),
            FormFields.Field(T("Optionen", "Options"), _optionsEditor, nameof(VolumeInput.Options)));
        var labels = FormFields.Column(
            FormFields.Hint(T("Labels sind Notizen am Volume (Schlüssel = Wert), etwa für Skripte, die danach filtern.",
                "Labels are notes on the volume (key = value), for example for scripts that filter by them.")),
            FormFields.Field("Labels", _labelsEditor, nameof(VolumeInput.Labels)));
        _newTabs = [PageLayout.Tab(T("Allgemein", "General"), general), PageLayout.Tab(T("Optionen", "Options"), options), PageLayout.Tab("Labels", labels)];
        _tabs.ItemsSource = _tabs.Items.OfType<TabItem>().Concat(_newTabs).ToArray();

        _createButton.Click += async (_, _) => await CreateAsync();
        ShowMode(isNew: false);
    }

    /// <summary>Shows the tabs and buttons of a new volume or of an existing one and hides the others (UI rule: hide what does not apply).</summary>
    private void ShowMode(bool isNew)
    {
        _isNew = isNew;
        foreach (var tab in _tabs.Items.OfType<TabItem>())
        {
            tab.IsVisible = _newTabs.Contains(tab) == isNew;
        }

        _createButton.IsVisible = _createButton.IsDefault = isNew;
        _runButton.IsVisible = _exportButton.IsVisible = _importButton.IsVisible = _cloneButton.IsVisible = _emptyButton.IsVisible = _deleteButton.IsVisible = !isNew;
    }
}
