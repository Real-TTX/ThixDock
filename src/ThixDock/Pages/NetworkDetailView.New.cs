using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock.Pages;

/// <summary>
/// A new network on the same page as an existing one (UI rule: one page per item): the tabs Allgemein (name, driver, the network card of the
/// host for macvlan/ipvlan, internal, attachable, IPv6), Adressen (subnet, gateway, range – only for a driver with an address space) and
/// Labels, the buttons Anlegen and Zurück. What does not apply to the driver chosen is hidden. Docker cannot change a network once it exists,
/// so after "Anlegen" the page shows the new network (Übersicht, Container, Inspect … Löschen). The business layer checks everything; an error
/// shows at its field (on its tab).
/// </summary>
public sealed partial class NetworkDetailView
{
    private readonly TextBox _nameBox = FormFields.TextBox("z. B. backend");
    private readonly ComboBox _driverBox = new() { MinWidth = 220, ItemsSource = NetworkService.Drivers, SelectedIndex = 0 };
    private readonly TextBox _parentBox = FormFields.TextBox("z. B. eth0", mono: true);
    private readonly CheckBox _internalBox = FormFields.Check("Intern: ohne Zugang nach draußen (nur die Container untereinander)");
    private readonly CheckBox _attachableBox = FormFields.Check("Anfügbar: auch einzelne Container dürfen sich verbinden (Swarm)");
    private readonly CheckBox _ipv6Box = FormFields.Check("IPv6 einschalten");
    private readonly TextBox _subnetBox = FormFields.TextBox("z. B. 172.30.0.0/16", mono: true);
    private readonly TextBox _gatewayBox = FormFields.TextBox("z. B. 172.30.0.1", mono: true);
    private readonly TextBox _rangeBox = FormFields.TextBox("z. B. 172.30.5.0/24", mono: true);
    private readonly RowsEditor<EnvironmentVariable> _labelsEditor = Editors.KeyValues("Label hinzufügen", "schlüssel", "Wert");
    private readonly Button _createButton = PageLayout.Primary("plus", "Anlegen");
    private MatFormField _parentField = null!;
    private TabItem _generalTab = null!;
    private TabItem _addressTab = null!;
    private TabItem[] _newTabs = [];
    private bool _isNew;

    /// <summary>True while the page shows a network still to be created.</summary>
    public bool IsNew => _isNew;

    /// <summary>The tabs of a new network: Allgemein, Adressen, Labels.</summary>
    public IReadOnlyList<TabItem> NewTabs => _newTabs;

    public TabItem GeneralTab => _generalTab;

    public TabItem AddressTab => _addressTab;

    public TextBox NameBox => _nameBox;

    public ComboBox DriverBox => _driverBox;

    public MatFormField ParentField => _parentField;

    public TextBox ParentBox => _parentBox;

    public TextBox SubnetBox => _subnetBox;

    public TextBox GatewayBox => _gatewayBox;

    public TextBox RangeBox => _rangeBox;

    public Button CreateButton => _createButton;

    /// <summary>Shows the page empty for a new network.</summary>
    public void LoadNew()
    {
        Leave();
        _details = null;
        _members = [];
        _title.Text = "Neues Netzwerk";
        _subtitle.Text = "Container in diesem Netzwerk erreichen sich über ihre Namen.";
        _badge.IsVisible = false;
        _message.Hide();
        _facts.Facts = [];
        _containers.Items = [];
        _inspect.Clear();
        FormErrors.ShowError(this, null, "");
        _nameBox.Text = "";
        _driverBox.SelectedIndex = 0;
        _parentBox.Text = "";
        _internalBox.IsChecked = _attachableBox.IsChecked = _ipv6Box.IsChecked = false;
        _subnetBox.Text = _gatewayBox.Text = _rangeBox.Text = "";
        _labelsEditor.Values = [];
        ShowMode(isNew: true);
        _tabs.SelectedItem = _generalTab;
        _createButton.IsEnabled = AccessGuard.CanChange;
        Dispatcher.UIThread.Post(() => _nameBox.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>What the fields of a new network hold; fields the driver does not take stay empty.</summary>
    public NetworkInput Read()
    {
        var driver = Driver;
        var addresses = NetworkService.HasAddressSpace(driver);
        return new NetworkInput(
            _nameBox.Text ?? "",
            driver,
            addresses ? _subnetBox.Text ?? "" : "",
            addresses ? _gatewayBox.Text ?? "" : "",
            addresses ? _rangeBox.Text ?? "" : "",
            NetworkService.HasParentInterface(driver) ? _parentBox.Text ?? "" : "",
            _internalBox.IsChecked == true,
            _attachableBox.IsChecked == true,
            _ipv6Box.IsChecked == true,
            _labelsEditor.Values);
    }

    /// <summary>Creates the network; the page then shows it.</summary>
    public async Task CreateAsync()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        _createButton.IsEnabled = false;
        try
        {
            var name = (_nameBox.Text ?? "").Trim();
            var id = await NetworkService.CreateAsync(Read());
            Load(id);
            _message.Show($"Das Netzwerk „{name}“ wurde angelegt.", InfoSeverity.Success);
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

    private string Driver => _driverBox.SelectedItem as string ?? "bridge";

    /// <summary>The tabs of a new network behind the tabs of an existing one (only one set shows) and the button Anlegen.</summary>
    private void BuildNewNetwork()
    {
        AutomationProperties.SetName(_nameBox, "Name");
        AutomationProperties.SetName(_driverBox, "Treiber");
        AutomationProperties.SetName(_parentBox, "Netzwerkkarte des Hosts");
        AutomationProperties.SetName(_subnetBox, "Subnetz");
        AutomationProperties.SetName(_gatewayBox, "Gateway");
        AutomationProperties.SetName(_rangeBox, "Bereich");
        _parentField = FormFields.Field("Netzwerkkarte des Hosts", _parentBox, nameof(NetworkInput.ParentInterface),
            "Die Container hängen direkt an dieser Karte und bekommen Adressen aus deinem Netz.");
        _driverBox.SelectionChanged += (_, _) => UpdateDriver();

        var general = FormFields.Column(
            FormFields.Field("Name", _nameBox, nameof(NetworkInput.Name)),
            FormFields.Field("Treiber", _driverBox, nameof(NetworkInput.Driver),
                "bridge: ein eigenes Netz auf der Engine (meist richtig). macvlan/ipvlan: Container im Netz des Hosts. overlay: über mehrere Engines (Swarm)."),
            _parentField,
            _internalBox,
            _attachableBox,
            _ipv6Box);
        var addresses = FormFields.Column(
            FormFields.Hint("Leer lassen: Docker wählt ein freies Subnetz. Gateway und Bereich müssen im Subnetz liegen; der Bereich begrenzt die Adressen der Container."),
            FormFields.Field("Subnetz", _subnetBox, nameof(NetworkInput.Subnet), "In CIDR-Schreibweise."),
            FormFields.Field("Gateway", _gatewayBox, nameof(NetworkInput.Gateway), "Leer: die erste Adresse des Subnetzes."),
            FormFields.Field("Bereich", _rangeBox, nameof(NetworkInput.IpRange), "Leer: das ganze Subnetz."));
        var labels = FormFields.Column(
            FormFields.Hint("Labels sind Notizen am Netzwerk (Schlüssel = Wert), etwa für Skripte, die danach filtern."),
            FormFields.Field("Labels", _labelsEditor, nameof(NetworkInput.Labels)));
        _generalTab = PageLayout.Tab("Allgemein", general);
        _addressTab = PageLayout.Tab("Adressen", addresses);
        _newTabs = [_generalTab, _addressTab, PageLayout.Tab("Labels", labels)];
        _tabs.ItemsSource = _tabs.Items.OfType<TabItem>().Concat(_newTabs).ToArray();

        _createButton.Click += async (_, _) => await CreateAsync();
        ShowMode(isNew: false);
    }

    /// <summary>Shows the tabs and buttons of a new network or of an existing one and hides the others (UI rule: hide what does not apply).</summary>
    private void ShowMode(bool isNew)
    {
        _isNew = isNew;
        foreach (var tab in _tabs.Items.OfType<TabItem>())
        {
            tab.IsVisible = _newTabs.Contains(tab) == isNew;
        }

        _createButton.IsVisible = _createButton.IsDefault = isNew;

        // Löschen shows once the network is loaded and is not one of Docker's own
        _deleteButton.IsVisible = false;
        UpdateDriver();
    }

    /// <summary>Hides what the driver does not take (UI rule): the network card of the host, the address space.</summary>
    private void UpdateDriver()
    {
        var driver = Driver;
        _parentField.IsVisible = NetworkService.HasParentInterface(driver);
        _addressTab.IsVisible = _isNew && NetworkService.HasAddressSpace(driver);
        if (!_addressTab.IsVisible && _tabs.SelectedItem == _addressTab)
        {
            _tabs.SelectedItem = _generalTab;
        }

        _attachableBox.IsVisible = driver != "overlay";
    }
}
