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
/// "Neues Volume": the tabs Allgemein (name, driver), Optionen (the options of the driver: an NFS or CIFS share for "local") and Labels; the
/// buttons Anlegen and Zurück. The business layer checks everything; an error shows at its field (on its tab).
/// </summary>
public sealed class VolumeForm : UserControl
{
    private readonly TextBlock _title = new() { Text = "Neues Volume" };
    private readonly TextBlock _subtitle = new() { Text = "Ein Volume mit Namen für die Daten von Containern. Ohne Optionen liegt es auf der Festplatte der Engine." };
    private readonly InfoBar _message = new();
    private readonly TabControl _tabs = new();
    private readonly TextBox _name = FormFields.TextBox("z. B. postgres-daten");
    private readonly ComboBox _driver = new() { MinWidth = 220, ItemsSource = VolumeService.Drivers, SelectedIndex = 0 };
    private readonly RowsEditor<EnvironmentVariable> _options = Editors.KeyValues("Option hinzufügen", "option", "Wert");
    private readonly RowsEditor<EnvironmentVariable> _labels = Editors.KeyValues("Label hinzufügen", "schlüssel", "Wert");
    private readonly Button _createButton = PageLayout.Primary("plus", "Anlegen");

    public VolumeForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_name, "Name");
        AutomationProperties.SetName(_driver, "Treiber");
        var general = FormFields.Column(
            FormFields.Field("Name", _name, nameof(VolumeInput.Name), "Buchstaben, Ziffern, „_“, „.“ und „-“; so nennst du es beim Ausführen eines Containers."),
            FormFields.Field("Treiber", _driver, nameof(VolumeInput.Driver), "„local“ legt das Volume auf der Engine an – oder bindet mit Optionen eine Freigabe ein."));
        var options = FormFields.Column(
            Hint("Ohne Optionen liegt das Volume auf der Engine. Eine NFS-Freigabe: type=nfs, o=addr=192.168.1.10,rw, device=:/pfad/der/freigabe. " +
                 "Eine Windows-Freigabe (CIFS): type=cifs, o=addr=nas,username=…,password=…, device=//nas/freigabe."),
            FormFields.Field("Optionen", _options, nameof(VolumeInput.Options)));
        var labels = FormFields.Column(
            Hint("Labels sind Notizen am Volume (Schlüssel = Wert), etwa für Skripte, die danach filtern."),
            FormFields.Field("Labels", _labels, nameof(VolumeInput.Labels)));
        _tabs.ItemsSource = new[]
        {
            PageLayout.Tab("Allgemein", general),
            PageLayout.Tab("Optionen", options),
            PageLayout.Tab("Labels", labels),
        };

        _createButton.IsDefault = true;
        _createButton.Click += async (_, _) => await CreateAsync();
        var back = PageLayout.Back();
        back.Click += (_, _) => Closed?.Invoke(this, null);
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message, _tabs, new ActionBar { Children = { _createButton, back } });
    }

    /// <summary>The form was left (the name of the new volume, or null).</summary>
    public event EventHandler<string?>? Closed;

    public TabControl Tabs => _tabs;

    public InfoBar Message => _message;

    public TextBox NameBox => _name;

    public ComboBox DriverBox => _driver;

    public RowsEditor<EnvironmentVariable> Options => _options;

    public RowsEditor<EnvironmentVariable> Labels => _labels;

    public Button CreateButton => _createButton;

    public void Load()
    {
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _name.Text = "";
        _driver.SelectedIndex = 0;
        _options.Values = [];
        _labels.Values = [];
        _tabs.SelectedIndex = 0;
        _createButton.IsEnabled = AccessGuard.CanChange;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _name.Focus(), Avalonia.Threading.DispatcherPriority.Loaded);
    }

    public VolumeInput Read() => new(_name.Text ?? "", _driver.SelectedItem as string ?? "local", _options.Values, _labels.Values);

    public async Task CreateAsync()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        _createButton.IsEnabled = false;
        try
        {
            var volume = await VolumeService.CreateAsync(Read());
            Closed?.Invoke(this, volume.Name);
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

    private static TextBlock Hint(string text) => new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) }.Themed("MatText.Muted");
}
