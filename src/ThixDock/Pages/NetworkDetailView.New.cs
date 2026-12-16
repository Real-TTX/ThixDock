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
    private readonly TextBox _nameBox = FormFields.TextBox(T("z. B. backend", "e.g. backend"));
    private readonly ComboBox _driverBox = new() { MinWidth = 220, ItemsSource = NetworkService.Drivers, SelectedIndex = 0 };
    private readonly TextBox _parentBox = FormFields.TextBox(T("z. B. eth0", "e.g. eth0"), mono: true);
    private readonly CheckBox _internalBox = FormFields.Check(T("Intern: ohne Zugang nach draußen (nur die Container untereinander)", "Internal: no access to the outside (only the containers among themselves)"));
    private readonly CheckBox _attachableBox = FormFields.Check(T("Anfügbar: auch einzelne Container dürfen sich verbinden (Swarm)", "Attachable: single containers may connect too (Swarm)"));
    private readonly CheckBox _ipv6Box = FormFields.Check(T("IPv6 einschalten", "Turn on IPv6"));
    private readonly TextBox _subnetBox = FormFields.TextBox(T("z. B. 172.30.0.0/16", "e.g. 172.30.0.0/16"), mono: true);
    private readonly TextBox _gatewayBox = FormFields.TextBox(T("z. B. 172.30.0.1", "e.g. 172.30.0.1"), mono: true);
    private readonly TextBox _rangeBox = FormFields.TextBox(T("z. B. 172.30.5.0/24", "e.g. 172.30.5.0/24"), mono: true);
    private readonly RowsEditor<EnvironmentVariable> _labelsEditor = Editors.KeyValues(T("Label hinzufügen", "Add label"), T("schlüssel", "key"), T("Wert", "Value"));
    private readonly Button _createButton = PageLayout.Primary("plus", T("Anlegen", "Create"));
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
        _title.Text = T("Neues Netzwerk", "New network");
        _subtitle.Text = T("Container in diesem Netzwerk erreichen sich über ihre Namen.", "Containers in this network reach each other by their names.");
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
            _message.Show(F("Das Netzwerk „{0}“ wurde angelegt.", "The network “{0}” was created.", name), InfoSeverity.Success);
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
        AutomationProperties.SetName(_driverBox, T("Treiber", "Driver"));
        AutomationProperties.SetName(_parentBox, T("Netzwerkkarte des Hosts", "Network card of the host"));
        AutomationProperties.SetName(_subnetBox, T("Subnetz", "Subnet"));
        AutomationProperties.SetName(_gatewayBox, "Gateway");
        AutomationProperties.SetName(_rangeBox, T("Bereich", "Range"));
        _parentField = FormFields.Field(T("Netzwerkkarte des Hosts", "Network card of the host"), _parentBox, nameof(NetworkInput.ParentInterface),
            T("Die Container hängen direkt an dieser Karte und bekommen Adressen aus deinem Netz.", "The containers hang directly on this card and get addresses from your network."));
        _driverBox.SelectionChanged += (_, _) => UpdateDriver();

        var general = FormFields.Column(
            FormFields.Field("Name", _nameBox, nameof(NetworkInput.Name)),
            FormFields.Field(T("Treiber", "Driver"), _driverBox, nameof(NetworkInput.Driver),
                T("bridge: ein eigenes Netz auf der Engine (meist richtig). macvlan/ipvlan: Container im Netz des Hosts. overlay: über mehrere Engines (Swarm).",
                    "bridge: a network of its own on the engine (mostly right). macvlan/ipvlan: containers in the host’s network. overlay: across several engines (Swarm).")),
            _parentField,
            _internalBox,
            _attachableBox,
            _ipv6Box);
        var addresses = FormFields.Column(
            FormFields.Hint(T("Leer lassen: Docker wählt ein freies Subnetz. Gateway und Bereich müssen im Subnetz liegen; der Bereich begrenzt die Adressen der Container.",
                "Leave empty: Docker chooses a free subnet. Gateway and range must lie in the subnet; the range limits the addresses of the containers.")),
            FormFields.Field(T("Subnetz", "Subnet"), _subnetBox, nameof(NetworkInput.Subnet), T("In CIDR-Schreibweise.", "In CIDR notation.")),
            FormFields.Field("Gateway", _gatewayBox, nameof(NetworkInput.Gateway), T("Leer: die erste Adresse des Subnetzes.", "Empty: the first address of the subnet.")),
            FormFields.Field(T("Bereich", "Range"), _rangeBox, nameof(NetworkInput.IpRange), T("Leer: das ganze Subnetz.", "Empty: the whole subnet.")));
        var labels = FormFields.Column(
            FormFields.Hint(T("Labels sind Notizen am Netzwerk (Schlüssel = Wert), etwa für Skripte, die danach filtern.",
                "Labels are notes on the network (key = value), for example for scripts that filter by them.")),
            FormFields.Field("Labels", _labelsEditor, nameof(NetworkInput.Labels)));
        _generalTab = PageLayout.Tab(T("Allgemein", "General"), general);
        _addressTab = PageLayout.Tab(T("Adressen", "Addresses"), addresses);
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
