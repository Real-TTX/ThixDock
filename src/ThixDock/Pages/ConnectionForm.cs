using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>
/// The create/update page of a connection to the engine of another computer: the tabs Allgemein (name, kind, computer or the address of MatDock,
/// port, "Nur ansehen", description) and Zugang (only the fields of the kind: SSH user and key file, the warning of plain TCP, the certificate
/// folder of TLS, the sign-in at MatDock and its environment – <see cref="MatDockAccess"/>); the buttons Speichern, Testen, Zurück … Löschen.
/// The business layer checks everything; an error shows at its field (on its tab).
/// </summary>
public sealed class ConnectionForm : UserControl
{
    private static readonly ConnectionKind[] Kinds = [ConnectionKind.Ssh, ConnectionKind.Tcp, ConnectionKind.Tls, ConnectionKind.MatDock];

    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly InfoBar _message = new();
    private readonly TabControl _tabs = new();
    private readonly TextBox _name = FormFields.TextBox(T("z. B. Webserver", "e.g. Web server"));
    private readonly ComboBox _kind = new() { MinWidth = 220, ItemsSource = Kinds.Select(ConnectionService.KindName).ToList(), SelectedIndex = 0 };
    private readonly TextBox _host = FormFields.TextBox(T("z. B. server.example.com oder 192.168.1.20", "e.g. server.example.com or 192.168.1.20"));
    private readonly NumericUpDown _port = new() { Minimum = 0, Maximum = 65535, Increment = 1, FormatString = "0", MinWidth = 180, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly CheckBox _readOnly = FormFields.Check(T("Nur ansehen: ThixDock ändert auf dieser Engine nichts (z. B. ein Produktionsserver)",
        "Read only: ThixDock changes nothing on this engine (e.g. a production server)"));
    private readonly TextBox _description = FormFields.TextBox();
    private readonly TextBox _userName = FormFields.TextBox(T("Leer: dein Benutzername auf diesem Computer", "Empty: your user name on this computer"));
    private readonly TextBox _keyFile = FormFields.TextBox(T("Leer: der SSH-Agent und die Schlüssel in ~/.ssh", "Empty: the SSH agent and the keys in ~/.ssh"), mono: true);
    private readonly TextBox _certificateFolder = FormFields.TextBox(T("Ordner mit ca.pem, cert.pem und key.pem", "Folder with ca.pem, cert.pem and key.pem"), mono: true);
    private readonly MatFormField _hostField;
    private readonly MatFormField _portField;
    private readonly MatFormField _userNameField;
    private readonly MatFormField _keyFileField;
    private readonly MatFormField _certificateField;
    private readonly MatDockAccess _matDock;
    private readonly TabItem _accessTab;
    private readonly InfoBar _tcpWarning = new();
    private readonly TextBlock _sshNote = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
    private readonly Button _saveButton = PageLayout.Primary("save", T("Speichern", "Save"));
    private readonly Button _testButton = PageLayout.Button("plug", T("Testen", "Test"));
    private readonly Button _deleteButton = PageLayout.Delete();
    private Guid? _id;
    private CancellationTokenSource? _testing;

    public ConnectionForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_kind, T("Art", "Kind"));
        AutomationProperties.SetName(_port, "Port");
        _description.AcceptsReturn = true;
        _description.TextWrapping = TextWrapping.Wrap;
        _description.MinHeight = 64;
        _sshNote.Themed("MatText.Muted");
        _sshNote.Text = T("ThixDock spricht über SSH mit dem docker-Programm des Servers (docker system dial-stdio): dort muss docker installiert sein, "
                          + "und der Benutzer muss es nutzen dürfen (Gruppe docker). Angemeldet wird mit dem SSH-Agenten oder dem Schlüssel – ein Passwort fragt ThixDock nicht.",
            "ThixDock talks over SSH to the docker program of the server (docker system dial-stdio): docker must be installed there, "
            + "and the user must be allowed to use it (group docker). Sign-in is with the SSH agent or the key – ThixDock does not ask for a password.");
        _tcpWarning.Show(T("TCP ist unverschlüsselt: Wer das Netzwerk mitlesen kann, kann die Engine steuern. Nur in einem vertrauenswürdigen Netzwerk nutzen – besser SSH oder TCP mit TLS.",
                "TCP is not encrypted: whoever can read the network can control the engine. Use it only in a trusted network – better SSH or TCP with TLS."),
            InfoSeverity.Warning);

        _userNameField = FormFields.Field(T("Benutzer", "User"), _userName, nameof(ConnectionInput.UserName));
        _keyFileField = FormFields.Field(T("Schlüsseldatei", "Key file"), PickerRow(_keyFile, T("Schlüsseldatei wählen", "Choose key file"), PickKeyFileAsync), nameof(ConnectionInput.KeyFile),
            T("Ein privater Schlüssel auf diesem Computer (z. B. ~/.ssh/id_ed25519). Die Datei bleibt auf diesem Gerät.",
                "A private key on this computer (e.g. ~/.ssh/id_ed25519). The file stays on this device."));
        _certificateField = FormFields.Field(T("Zertifikatsordner", "Certificate folder"),
            PickerRow(_certificateFolder, T("Zertifikatsordner wählen", "Choose certificate folder"), PickCertificateFolderAsync),
            nameof(ConnectionInput.CertificateFolder),
            T("Der Ordner mit ca.pem, cert.pem und key.pem (so legen docker-machine und die Docker-Anleitung sie an). Er bleibt auf diesem Gerät.",
                "The folder with ca.pem, cert.pem and key.pem (as docker-machine and Docker’s guide create them). It stays on this device."));
        _hostField = FormFields.Field(T("Rechner", "Computer"), _host, nameof(ConnectionInput.Host));
        _portField = FormFields.Field("Port", _port, nameof(ConnectionInput.Port));
        _matDock = new MatDockAccess(() => _host.Text ?? "", exception => PageLayout.ShowError(this, _tabs, _message, exception), _message.Show);
        _matDock.EnvironmentChosen += (_, environment) =>
        {
            if (string.IsNullOrWhiteSpace(_name.Text))
            {
                _name.Text = environment.Name;
            }
        };

        var general = FormFields.Column(
            FormFields.Field("Name", _name, nameof(ConnectionInput.Name)),
            FormFields.Field(T("Art", "Kind"), _kind, nameof(ConnectionInput.Kind),
                T("SSH braucht auf dem Server nichts zu öffnen; TCP und TLS sprechen die Docker-API direkt an; MatDock reicht die Engine einer seiner Umgebungen durch.",
                    "SSH needs nothing opened on the server; TCP and TLS talk to the Docker API directly; MatDock passes on the engine of one of its environments.")),
            _hostField,
            _portField,
            _readOnly,
            FormFields.Field(T("Beschreibung", "Description"), _description, nameof(ConnectionInput.Description)));
        var access = FormFields.Column(_sshNote, _userNameField, _keyFileField, _tcpWarning, _certificateField, _matDock);
        _accessTab = PageLayout.Tab(T("Zugang", "Access"), access);
        _tabs.ItemsSource = new[] { PageLayout.Tab(T("Allgemein", "General"), general), _accessTab };
        _tabs.SelectionChanged += async (_, args) =>
        {
            // MatDock is asked for its environments when they are to be seen (the selections of the lists on the tabs bubble up here too)
            if (args.Source == _tabs && Kind == ConnectionKind.MatDock && _tabs.SelectedItem == _accessTab)
            {
                await _matDock.RefreshAsync();
            }
        };
        _host.TextChanged += (_, _) => _matDock.AddressChanged();
        _kind.SelectionChanged += (_, _) => ShowKind();

        _saveButton.IsDefault = true;
        _saveButton.Click += (_, _) => Save();
        _testButton.Click += async (_, _) => await TestAsync();
        _deleteButton.Click += async (_, _) => await DeleteAsync();
        var back = PageLayout.Back();
        back.Click += (_, _) => Close(null);

        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message, _tabs,
            new ActionBar { Children = { _saveButton, _testButton, back, _deleteButton } });
        ShowKind();
    }

    /// <summary>The form was left (with what to say on the list, or null).</summary>
    public event EventHandler<string?>? Closed;

    public TabControl Tabs => _tabs;

    public InfoBar Message => _message;

    public TextBox NameBox => _name;

    public ComboBox KindBox => _kind;

    public TextBox HostBox => _host;

    public NumericUpDown PortBox => _port;

    public CheckBox ReadOnlyBox => _readOnly;

    public TextBox UserNameBox => _userName;

    public MatFormField UserNameField => _userNameField;

    public MatFormField KeyFileField => _keyFileField;

    public MatFormField CertificateField => _certificateField;

    public InfoBar TcpWarning => _tcpWarning;

    public MatFormField HostField => _hostField;

    public MatFormField PortField => _portField;

    public MatDockAccess MatDock => _matDock;

    public Button SaveButton => _saveButton;

    public Button TestButton => _testButton;

    public Button DeleteButton => _deleteButton;

    /// <summary>The connection being changed (null: a new one).</summary>
    public Guid? ConnectionId => _id;

    /// <summary>Fills the form: a new connection (null) or the saved one.</summary>
    public void Load(EngineConnection? connection)
    {
        _testing?.Cancel();
        _id = connection?.Id;
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _title.Text = connection is null ? T("Neue Verbindung", "New connection") : F("Verbindung „{0}“", "Connection “{0}”", connection.Name);
        _subtitle.Text = connection is null
            ? T("Die Docker-Engine eines anderen Computers (ein Server, ein NAS, eine VM). Die Verbindung gilt auf allen deinen Geräten; Schlüssel und Zertifikate bleiben Dateien des Geräts.",
                "The Docker engine of another computer (a server, a NAS, a VM). The connection applies on all your devices; keys and certificates stay files of the device.")
            : $"{ConnectionService.KindName(connection.Kind)} · {ConnectionService.EndpointOf(connection).Text}";
        _name.Text = connection?.Name ?? "";
        _kind.SelectedIndex = Array.IndexOf(Kinds, connection?.Kind ?? ConnectionKind.Ssh);
        _host.Text = connection?.Host ?? "";
        _port.Value = connection is { Port: > 0 } ? connection.Port : null;
        _readOnly.IsChecked = connection?.IsReadOnly == true;
        _description.Text = connection?.Description ?? "";
        _userName.Text = connection?.UserName ?? "";
        _keyFile.Text = connection?.KeyFile ?? "";
        _certificateFolder.Text = connection?.CertificateFolder ?? "";
        _matDock.Load(connection);
        _deleteButton.IsVisible = connection is not null;
        _tabs.SelectedIndex = 0;
        ShowKind();

        // a connection of another device has none of its files here (they stay files of each device): say what this device still needs
        if (connection is not null && ConnectionService.ProblemOf(connection) is { } problem)
        {
            _message.Show(problem, InfoSeverity.Warning);
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() => _name.Focus(), Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>What the form says now.</summary>
    public ConnectionInput Read() => new(
        _name.Text ?? "",
        Kind,
        _host.Text ?? "",
        (int)(_port.Value ?? 0),
        _userName.Text ?? "",
        _keyFile.Text ?? "",
        _certificateFolder.Text ?? "",
        _readOnly.IsChecked == true,
        _description.Text ?? "",
        _matDock.EnvironmentId,
        _matDock.EnvironmentName);

    private ConnectionKind Kind => Kinds[Math.Clamp(_kind.SelectedIndex, 0, Kinds.Length - 1)];

    /// <summary>Only the fields of the chosen kind (UI rule: hide what does not apply); the port shows the usual one of the kind.</summary>
    private void ShowKind()
    {
        var kind = Kind;
        _sshNote.IsVisible = _userNameField.IsVisible = _keyFileField.IsVisible = kind == ConnectionKind.Ssh;
        _tcpWarning.IsVisible = kind == ConnectionKind.Tcp;
        _certificateField.IsVisible = kind == ConnectionKind.Tls;
        _matDock.IsVisible = kind == ConnectionKind.MatDock;
        _portField.IsVisible = kind != ConnectionKind.MatDock;
        if (kind == ConnectionKind.MatDock)
        {
            _hostField.Label = T("Adresse von MatDock", "Address of MatDock");
            _hostField.Hint = T("Die Adresse, unter der du MatDock im Browser öffnest.", "The address at which you open MatDock in the browser.");
            _host.Watermark = T("z. B. https://dock.example.com", "e.g. https://dock.example.com");
            return;
        }

        _hostField.Label = T("Rechner", "Computer");
        _hostField.Hint = T("Nur der Name oder die Adresse, ohne ssh:// oder tcp://.", "Only the name or the address, without ssh:// or tcp://.");
        _host.Watermark = T("z. B. server.example.com oder 192.168.1.20", "e.g. server.example.com or 192.168.1.20");
        var usual = new EngineConnection { Kind = kind }.EffectivePort;
        _port.Watermark = F("{0} (üblich)", "{0} (usual)", usual);
    }

    private void Save()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        try
        {
            var input = Read();
            var saved = _id is { } id ? ConnectionService.Update(id, input) : ConnectionService.Create(input);
            Close(F("Die Verbindung „{0}“ ist gespeichert.", "The connection “{0}” is saved.", saved.Name));
        }
        catch (BusinessException exception)
        {
            PageLayout.ShowError(this, _tabs, _message, exception);
        }
    }

    private async Task TestAsync()
    {
        FormErrors.ShowError(this, null, "");
        _testing?.Cancel();
        var testing = _testing = new CancellationTokenSource();
        _testButton.IsEnabled = false;
        _message.Show(T("Verbinde …", "Connecting …"), InfoSeverity.Info);
        try
        {
            var info = await ConnectionService.TestAsync(Read(), testing.Token);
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
                PageLayout.ShowError(this, _tabs, _message, exception);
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

    private async Task DeleteAsync()
    {
        if (_id is not { } id)
        {
            return;
        }

        var name = _name.Text ?? "";
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Verbindung löschen?", "Delete connection?"),
                F("Die Verbindung „{0}“ wird auf allen deinen Geräten gelöscht. Die Engine auf dem anderen Computer bleibt, wie sie ist.",
                    "The connection “{0}” will be deleted on all your devices. The engine on the other computer stays as it is.", name),
                T("Löschen", "Delete"), isDestructive: true))
        {
            return;
        }

        try
        {
            ConnectionService.Delete(id);
            Close(F("Die Verbindung „{0}“ ist gelöscht.", "The connection “{0}” is deleted.", name));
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
        _matDock.Stop();
        Closed?.Invoke(this, done);
    }

    /// <summary>A path in a text box with "Wählen …" beside it.</summary>
    private static Grid PickerRow(TextBox box, string name, Func<Task> pick)
    {
        AutomationProperties.SetName(box, name);
        var button = PageLayout.Button("folder-open", T("Wählen …", "Choose …"));
        AutomationProperties.SetName(button, name);
        button.Click += async (_, _) => await pick();
        button.Margin = new Thickness(8, 0, 0, 0);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(box);
        Grid.SetColumn(button, 1);
        row.Children.Add(button);
        return row;
    }

    private async Task PickKeyFileAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage)
        {
            return;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = T("Schlüsseldatei wählen", "Choose key file"), AllowMultiple = false });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
        {
            _keyFile.Text = path;
        }
    }

    private async Task PickCertificateFolderAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("Ordner mit ca.pem, cert.pem und key.pem wählen", "Choose the folder with ca.pem, cert.pem and key.pem"), AllowMultiple = false });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
        {
            _certificateFolder.Text = path;
        }
    }
}
