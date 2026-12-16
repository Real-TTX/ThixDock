using Avalonia.Controls;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;
using ThixDock.Dialogs;

namespace ThixDock.Pages;

/// <summary>
/// "Registries": the accounts at container registries (Docker Hub, ghcr.io, an own one) with the toolbar above (search; filter: Docker Hub /
/// other registries / with or without the password on this device; sort) and the actions below (Neues Konto, Bearbeiten, Anmelden testen …
/// Löschen); an account opens in its create/update page (<see cref="RegistryForm"/>). The accounts
/// are the same on every device, their passwords are not: the column "Passwort" says whether this device knows it.
/// </summary>
public sealed class RegistriesPage : UserControl, IEnginePage
{
    /// <summary>The filters of the toolbar, in the order of <see cref="RegistryFilter"/>.</summary>
    public static string[] Filters =>
        [T("Alle Konten", "All accounts"), "Docker Hub", T("Andere Registries", "Other registries"), T("Mit Passwort", "With password"), T("Ohne Passwort", "Without password")];

    private static string[] Sorts => [T("Nach Registry", "By registry"), T("Nach Benutzer", "By user")];

    private readonly ListToolbar _toolbar = new(T("Konten suchen", "Search accounts"), Filters, Sorts);
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _newButton = PageLayout.Primary("plus", T("Neues Konto", "New account"));
    private readonly Button _editButton = PageLayout.Button("edit", T("Bearbeiten", "Edit"));
    private readonly Button _testButton = PageLayout.Button("login", T("Anmelden testen", "Test sign-in"));
    private readonly Button _deleteButton = PageLayout.Delete();
    private readonly Control _listView;
    private readonly RegistryForm _form = new();
    private List<RegistryAccount> _accounts = [];
    private CancellationTokenSource? _testing;

    public RegistriesPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn("Registry", new GridLength(3, GridUnitType.Star), row => DataTable.TwoLines(ServerName((RegistryAccount)row), ((RegistryAccount)row).Description, "registry")),
            new TableColumn(T("Benutzer", "User"), new GridLength(2, GridUnitType.Star), row => DataTable.Text(((RegistryAccount)row).UserName)),
            new TableColumn(T("Passwort", "Password"), new GridLength(2, GridUnitType.Star), row => PasswordCell((RegistryAccount)row)),
        ], T("Registry-Konten", "Registry accounts"))
        {
            KeyOf = row => ((RegistryAccount)row).Id,
            EmptyText = T("Noch kein Konto. Lege eins an, um private Images zu ziehen oder Images hochzuladen.", "No account yet. Create one to pull private images or to push images."),
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, row) => ShowAccount(((RegistryAccount)row).Id);
        _toolbar.Changed += (_, _) => Show();
        _form.Closed += (_, done) =>
        {
            ShowList();
            if (done is not null)
            {
                _message.Show(done, InfoSeverity.Success);
            }
        };
        _listView = BuildList();
        Content = _listView;

        DataEvents.Changed += (_, change) =>
        {
            if (change.Kind == EntityKind.Registry)
            {
                Ui.Post(OnAccountsChanged);
            }
        };
        Load();
    }

    public DataTable Table => _table;

    public ListToolbar Toolbar => _toolbar;

    public InfoBar Message => _message;

    public RegistryForm Form => _form;

    public Button NewButton => _newButton;

    public Button EditButton => _editButton;

    public Button TestButton => _testButton;

    public Button DeleteButton => _deleteButton;

    /// <summary>The accounts shown last (tests).</summary>
    public IReadOnlyList<RegistryAccount> Accounts => _accounts;

    public void Refresh()
    {
        if (Content == _listView)
        {
            Load();
        }
    }

    public void ShowList()
    {
        Content = _listView;
        Load();
    }

    public void ShowNewAccount()
    {
        _form.Load(null);
        Content = _form;
    }

    public void ShowAccount(Guid id)
    {
        if (RegistryService.Get(id) is not { } account)
        {
            _message.Show(T("Dieses Konto gibt es nicht mehr.", "This account no longer exists."), InfoSeverity.Warning);
            Load();
            return;
        }

        _form.Load(account);
        Content = _form;
    }

    /// <summary>"Docker Hub" for docker.io, else the address.</summary>
    internal static string ServerName(RegistryAccount account) => account.IsDockerHub ? "Docker Hub" : account.Server;

    public void Load()
    {
        _accounts = RegistryService.List().ToList();
        Show();
    }

    private void OnAccountsChanged()
    {
        if (Content == _form && _form.AccountId is { } id && RegistryService.Get(id) is null)
        {
            ShowList();
            _message.Show(T("Das Konto wurde auf einem anderen Gerät gelöscht.", "The account was deleted on another device."), InfoSeverity.Info);
            return;
        }

        if (Content == _listView)
        {
            Load();
        }
    }

    private void Show()
    {
        IEnumerable<RegistryAccount> shown = _accounts.Where(account => _toolbar.Matches(ServerName(account), account.Server, account.UserName, account.Description));
        shown = (RegistryFilter)_toolbar.FilterIndex switch
        {
            RegistryFilter.DockerHub => shown.Where(account => account.IsDockerHub),
            RegistryFilter.OtherRegistries => shown.Where(account => !account.IsDockerHub),
            RegistryFilter.WithPassword => shown.Where(account => RegistryService.HasPassword(account.Id)),
            RegistryFilter.WithoutPassword => shown.Where(account => !RegistryService.HasPassword(account.Id)),
            _ => shown,
        };
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderBy(account => account.UserName, StringComparer.CurrentCultureIgnoreCase).ThenBy(ServerName, StringComparer.CurrentCultureIgnoreCase),
            _ => shown.OrderBy(ServerName, StringComparer.CurrentCultureIgnoreCase).ThenBy(account => account.UserName, StringComparer.CurrentCultureIgnoreCase),
        };

        var list = shown.ToList();
        _table.Items = list.Cast<object>().ToList();
        _count.Text = list.Count == _accounts.Count
            ? Texts.Count(_accounts.Count, T("Konto", "account"), T("Konten", "accounts"))
            : F("{0} von {1} Konten", "{0} of {1} accounts", list.Count, _accounts.Count);
        UpdateActions();
    }

    private Control BuildList()
    {
        _newButton.Click += (_, _) => ShowNewAccount();
        _editButton.Click += (_, _) =>
        {
            if (Selected() is { } account)
            {
                ShowAccount(account.Id);
            }
        };
        _testButton.Click += async (_, _) => await TestAsync();
        _deleteButton.Click += async (_, _) => await DeleteAsync();

        var actions = new ActionBar { Children = { _newButton, _editButton, _testButton, _deleteButton } };
        return PageLayout.List("Registries",
            T("Deine Konten bei Container-Registries. ThixDock meldet sich damit an, wenn es Images einer Registry zieht oder hochlädt. Die Konten gelten auf allen deinen "
              + "Geräten, Passwörter und Zugriffstoken bleiben auf dem Gerät, auf dem du sie eingibst.",
                "Your accounts at container registries. ThixDock signs in with them when it pulls or pushes images of a registry. The accounts apply on all your "
                + "devices, passwords and access tokens stay on the device where you enter them."),
            _toolbar, _message, _table, actions, _count);
    }

    private RegistryAccount? Selected() => _table.SelectedItem as RegistryAccount;

    private void UpdateActions()
    {
        var selected = Selected();
        _editButton.IsEnabled = selected is not null;
        _testButton.IsEnabled = selected is not null && _testing is null;
        _deleteButton.IsEnabled = selected is not null;
    }

    private async Task TestAsync()
    {
        if (Selected() is not { } account)
        {
            return;
        }

        var testing = _testing = new CancellationTokenSource();
        UpdateActions();
        _message.Show(F("Melde bei {0} an …", "Signing in to {0} …", ServerName(account)), InfoSeverity.Info);
        try
        {
            var status = await RegistryService.TestAsync(new RegistryInput(account.Server, account.UserName, ""), account.Id, testing.Token);
            _message.Show(F("{0} nimmt das Konto „{1}“ an ({2}).", "{0} accepts the account “{1}” ({2}).", ServerName(account), account.UserName, status), InfoSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            _message.Hide();
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Field == nameof(RegistryInput.Password)
                ? F("Auf diesem Gerät fehlt das Passwort von „{0}“ bei {1}. Trage es unter „Bearbeiten“ ein.",
                    "This device is missing the password of “{0}” at {1}. Enter it under “Edit”.", account.UserName, ServerName(account))
                : $"{ServerName(account)}: {exception.Message}", InfoSeverity.Error);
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
        if (Selected() is not { } account)
        {
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Konto löschen?", "Delete account?"),
                F("Das Konto „{0}“ bei {1} wird auf allen deinen Geräten gelöscht, das Passwort auf diesem Gerät auch.",
                    "The account “{0}” at {1} will be deleted on all your devices, and the password on this device too.", account.UserName, ServerName(account)),
                T("Löschen", "Delete"),
                isDestructive: true))
        {
            return;
        }

        try
        {
            RegistryService.Delete(account.Id);
            _message.Show(F("Das Konto bei {0} ist gelöscht.", "The account at {0} is deleted.", ServerName(account)), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        Load();
    }

    private static Control PasswordCell(RegistryAccount account) => RegistryService.HasPassword(account.Id)
        ? DataTable.Badge(T("Auf diesem Gerät", "On this device"))
        : DataTable.Text(T("Fehlt auf diesem Gerät", "Missing on this device"), muted: true);

    /// <summary>The filters of the toolbar (<see cref="Filters"/>): the registry, and whether this device knows the password.</summary>
    public enum RegistryFilter
    {
        All,
        DockerHub,
        OtherRegistries,
        WithPassword,
        WithoutPassword,
    }
}
