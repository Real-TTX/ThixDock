using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>
/// The create/update page of a registry account: Registry (empty = Docker Hub), Benutzer, Passwort oder Zugriffstoken (stays on this device, never
/// synced; empty keeps the stored one), Beschreibung; the buttons Speichern, Anmelden testen, Zurück … Löschen. Errors show at their field.
/// </summary>
public sealed class RegistryForm : UserControl
{
    private const string PasswordHint = "Bleibt sicher auf diesem Gerät und wird nicht mit der ThixCloud abgeglichen – auf einem anderen Gerät fragt das Konto einmal danach.";

    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly InfoBar _message = new();
    private readonly TextBox _server = FormFields.TextBox("leer = Docker Hub", mono: true);
    private readonly TextBox _userName = FormFields.TextBox();
    private readonly TextBox _password = new() { PasswordChar = '•', RevealPassword = false };
    private readonly TextBox _description = FormFields.TextBox();
    private readonly MatFormField _passwordField;
    private readonly Button _saveButton = PageLayout.Primary("save", "Speichern");
    private readonly Button _testButton = PageLayout.Button("login", "Anmelden testen");
    private readonly Button _deleteButton = PageLayout.Delete();
    private Guid? _id;
    private CancellationTokenSource? _testing;

    public RegistryForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_password, "Passwort oder Zugriffstoken");
        _description.AcceptsReturn = true;
        _description.TextWrapping = TextWrapping.Wrap;
        _description.MinHeight = 64;
        _passwordField = FormFields.Field("Passwort oder Zugriffstoken", _password, nameof(RegistryInput.Password), PasswordHint);
        var fields = FormFields.Column(
            FormFields.Field("Registry", _server, nameof(RegistryInput.Server), "Die Adresse, z. B. ghcr.io oder registry.example.com:5000."),
            FormFields.Field("Benutzer", _userName, nameof(RegistryInput.UserName)),
            _passwordField,
            FormFields.Field("Beschreibung", _description, nameof(RegistryInput.Description)));
        var body = new ScrollViewer { Content = fields, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };

        _saveButton.IsDefault = true;
        _saveButton.Click += (_, _) => Save();
        _testButton.Click += async (_, _) => await TestAsync();
        _deleteButton.Click += async (_, _) => await DeleteAsync();
        var back = PageLayout.Back();
        back.Click += (_, _) => Close(null);

        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message, body,
            new ActionBar { Children = { _saveButton, _testButton, back, _deleteButton } });
    }

    /// <summary>The form was left (with what to say on the list, or null).</summary>
    public event EventHandler<string?>? Closed;

    public InfoBar Message => _message;

    public TextBox ServerBox => _server;

    public TextBox UserNameBox => _userName;

    public TextBox PasswordBox => _password;

    public MatFormField PasswordField => _passwordField;

    public TextBox DescriptionBox => _description;

    public Button SaveButton => _saveButton;

    public Button TestButton => _testButton;

    public Button DeleteButton => _deleteButton;

    /// <summary>The account being changed (null: a new one).</summary>
    public Guid? AccountId => _id;

    /// <summary>Fills the form: a new account (null) or the saved one (its password is never shown).</summary>
    public void Load(RegistryAccount? account)
    {
        _testing?.Cancel();
        _id = account?.Id;
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        _title.Text = account is null ? "Neues Konto" : $"Konto bei {RegistriesPage.ServerName(account)}";
        _subtitle.Text = account is null
            ? "Ein Konto bei einer Container-Registry: ThixDock meldet sich damit an, wenn es Images dieser Registry zieht oder hochlädt."
            : $"{account.UserName} · {account.Server}";
        _server.Text = account?.Server ?? "";
        _userName.Text = account?.UserName ?? "";
        _password.Text = "";
        _description.Text = account?.Description ?? "";
        var hasPassword = account is not null && RegistryService.HasPassword(account.Id);
        _password.Watermark = hasPassword ? "leer lassen behält das gespeicherte" : null;
        _passwordField.Hint = account is null
            ? PasswordHint
            : hasPassword
                ? $"Leer lassen behält das gespeicherte. {PasswordHint}"
                : $"Auf diesem Gerät fehlt es noch – bitte eintragen. {PasswordHint}";
        _deleteButton.IsVisible = account is not null;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => (account is null ? _server : _password).Focus(), Avalonia.Threading.DispatcherPriority.Loaded);
    }

    public RegistryInput Read() => new(_server.Text ?? "", _userName.Text ?? "", _password.Text ?? "", _description.Text ?? "");

    private void Save()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        try
        {
            var saved = _id is { } id ? RegistryService.Update(id, Read()) : RegistryService.Create(Read());
            Close($"Das Konto bei {RegistriesPage.ServerName(saved)} ist gespeichert.");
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
        _message.Show("Melde an …", InfoSeverity.Info);
        try
        {
            var status = await RegistryService.TestAsync(Read(), _id, testing.Token);
            if (!testing.IsCancellationRequested)
            {
                _message.Show($"Die Registry nimmt das Konto an ({status}).", InfoSeverity.Success);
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

    private async Task DeleteAsync()
    {
        if (_id is not { } id || RegistryService.Get(id) is not { } account)
        {
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Konto löschen?",
                $"Das Konto „{account.UserName}“ bei {RegistriesPage.ServerName(account)} wird auf allen deinen Geräten gelöscht, das Passwort auf diesem Gerät auch.", "Löschen",
                isDestructive: true))
        {
            return;
        }

        try
        {
            RegistryService.Delete(id);
            Close($"Das Konto bei {RegistriesPage.ServerName(account)} ist gelöscht.");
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
