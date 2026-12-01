using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock.Pages;

/// <summary>
/// "Neues Netzwerk": the tabs Allgemein (name, driver, the network card of the host for macvlan/ipvlan, internal, attachable, IPv6), Adressen
/// (subnet, gateway, range – only for a driver with an address space) and Labels; the buttons Anlegen and Zurück. What does not apply to the
/// driver chosen is hidden. The business layer checks everything; an error shows at its field (on its tab).
/// </summary>
public sealed class NetworkForm : UserControl
{
    private readonly TextBlock _title = new() { Text = "Neues Netzwerk" };
    private readonly TextBlock _subtitle = new() { Text = "Container in diesem Netzwerk erreichen sich über ihre Namen." };
    private readonly InfoBar _message = new();
    private readonly TabControl _tabs = new();
    private readonly TabItem _addressTab;
    private readonly TextBox _name = FormFields.TextBox("z. B. backend");
    private readonly ComboBox _driver = new() { MinWidth = 220, ItemsSource = NetworkService.Drivers, SelectedIndex = 0 };
    private readonly TextBox _parent = FormFields.TextBox("z. B. eth0", mono: true);
    private readonly MatFormField _parentField;
    private readonly CheckBox _internal = FormFields.Check("Intern: ohne Zugang nach draußen (nur die Container untereinander)");
    private readonly CheckBox _attachable = FormFields.Check("Anfügbar: auch einzelne Container dürfen sich verbinden (Swarm)");
    private readonly CheckBox _ipv6 = FormFields.Check("IPv6 einschalten");
    private readonly TextBox _subnet = FormFields.TextBox("z. B. 172.30.0.0/16", mono: true);
    private readonly TextBox _gateway = FormFields.TextBox("z. B. 172.30.0.1", mono: true);
    private readonly TextBox _range = FormFields.TextBox("z. B. 172.30.5.0/24", mono: true);
    private readonly RowsEditor<EnvironmentVariable> _labels = Editors.KeyValues("Label hinzufügen", "schlüssel", "Wert");
    private readonly Button _createButton = PageLayout.Primary("plus", "Anlegen");

    public NetworkForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_name, "Name");
        AutomationProperties.SetName(_driver, "Treiber");
        AutomationProperties.SetName(_parent, "Netzwerkkarte des Hosts");
        AutomationProperties.SetName(_subnet, "Subnetz");
        AutomationProperties.SetName(_gateway, "Gateway");
        AutomationProperties.SetName(_range, "Bereich");
        _parentField = FormFields.Field("Netzwerkkarte des Hosts", _parent, nameof(NetworkInput.ParentInterface),
            "Die Container hängen direkt an dieser Karte und bekommen Adressen aus deinem Netz.");
        _driver.SelectionChanged += (_, _) => UpdateDriver();

        var general = FormFields.Column(
            FormFields.Field("Name", _name, nameof(NetworkInput.Name)),
            FormFields.Field("Treiber", _driver, nameof(NetworkInput.Driver),
                "bridge: ein eigenes Netz auf der Engine (meist richtig). macvlan/ipvlan: Container im Netz des Hosts. overlay: über mehrere Engines (Swarm)."),
            _parentField,
            _internal,
            _attachable,
            _ipv6);
        var addresses = FormFields.Column(
            Hint("Leer lassen: Docker wählt ein freies Subnetz. Gateway und Bereich müssen im Subnetz liegen; der Bereich begrenzt die Adressen der Container."),
            FormFields.Field("Subnetz", _subnet, nameof(NetworkInput.Subnet), "In CIDR-Schreibweise."),
            FormFields.Field("Gateway", _gateway, nameof(NetworkInput.Gateway), "Leer: die erste Adresse des Subnetzes."),
            FormFields.Field("Bereich", _range, nameof(NetworkInput.IpRange), "Leer: das ganze Subnetz."));
        var labels = FormFields.Column(
            Hint("Labels sind Notizen am Netzwerk (Schlüssel = Wert), etwa für Skripte, die danach filtern."),
            FormFields.Field("Labels", _labels, nameof(NetworkInput.Labels)));
        _addressTab = PageLayout.Tab("Adressen", addresses);
        _tabs.ItemsSource = new[]
        {
            PageLayout.Tab("Allgemein", general),
            _addressTab,
            PageLayout.Tab("Labels", labels),
        };

        _createButton.IsDefault = true;
        _createButton.Click += async (_, _) => await CreateAsync();
        var back = PageLayout.Back();
        back.Click += (_, _) => Closed?.Invoke(this, null);
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message, _tabs, new ActionBar { Children = { _createButton, back } });
        UpdateDriver();
    }

    /// <summary>The form was left (the id of the new network, or null).</summary>
    public event EventHandler<string?>? Closed;

    public TabControl Tabs => _tabs;

    public TabItem AddressTab => _addressTab;

    public InfoBar Message => _message;

    public TextBox NameBox => _name;

    public ComboBox DriverBox => _driver;

    public MatFormField ParentField => _parentField;

    public TextBox ParentBox => _parent;

    public TextBox SubnetBox => _subnet;

    public TextBox GatewayBox => _gateway;

    public TextBox RangeBox => _range;

    public Button CreateButton => _createButton;

    public void Load()
    {
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _name.Text = "";
        _driver.SelectedIndex = 0;
        _parent.Text = "";
        _internal.IsChecked = _attachable.IsChecked = _ipv6.IsChecked = false;
        _subnet.Text = _gateway.Text = _range.Text = "";
        _labels.Values = [];
        _tabs.SelectedIndex = 0;
        _createButton.IsEnabled = AccessGuard.CanChange;
        UpdateDriver();
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _name.Focus(), Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>What the form holds; fields the driver does not take stay empty.</summary>
    public NetworkInput Read()
    {
        var driver = Driver;
        var addresses = NetworkService.HasAddressSpace(driver);
        return new NetworkInput(
            _name.Text ?? "",
            driver,
            addresses ? _subnet.Text ?? "" : "",
            addresses ? _gateway.Text ?? "" : "",
            addresses ? _range.Text ?? "" : "",
            NetworkService.HasParentInterface(driver) ? _parent.Text ?? "" : "",
            _internal.IsChecked == true,
            _attachable.IsChecked == true,
            _ipv6.IsChecked == true,
            _labels.Values);
    }

    public async Task CreateAsync()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        _createButton.IsEnabled = false;
        try
        {
            var id = await NetworkService.CreateAsync(Read());
            Closed?.Invoke(this, id);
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

    private string Driver => _driver.SelectedItem as string ?? "bridge";

    /// <summary>Hides what the driver does not take (UI rule): the network card of the host, the address space.</summary>
    private void UpdateDriver()
    {
        var driver = Driver;
        _parentField.IsVisible = NetworkService.HasParentInterface(driver);
        _addressTab.IsVisible = NetworkService.HasAddressSpace(driver);
        if (!_addressTab.IsVisible && _tabs.SelectedItem == _addressTab)
        {
            _tabs.SelectedIndex = 0;
        }

        _attachable.IsVisible = driver != "overlay";
    }

    private static TextBlock Hint(string text) => new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) }.Themed("MatText.Muted");
}
