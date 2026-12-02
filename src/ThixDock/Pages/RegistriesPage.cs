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
    public static readonly string[] Filters = ["Alle Konten", "Docker Hub", "Andere Registries", "Mit Passwort", "Ohne Passwort"];

    private static readonly string[] Sorts = ["Nach Registry", "Nach Benutzer"];

    private readonly ListToolbar _toolbar = new("Konten suchen", Filters, Sorts);
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _newButton = PageLayout.Primary("plus", "Neues Konto");
    private readonly Button _editButton = PageLayout.Button("edit", "Bearbeiten");
    private readonly Button _testButton = PageLayout.Button("login", "Anmelden testen");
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
            new TableColumn("Benutzer", new GridLength(2, GridUnitType.Star), row => DataTable.Text(((RegistryAccount)row).UserName)),
            new TableColumn("Passwort", new GridLength(2, GridUnitType.Star), row => PasswordCell((RegistryAccount)row)),
        ], "Registry-Konten")
        {
            KeyOf = row => ((RegistryAccount)row).Id,
            EmptyText = "Noch kein Konto. Lege eins an, um private Images zu ziehen oder Images hochzuladen.",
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
            _message.Show("Dieses Konto gibt es nicht mehr.", InfoSeverity.Warning);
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
            _message.Show("Das Konto wurde auf einem anderen Gerät gelöscht.", InfoSeverity.Info);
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
        _count.Text = list.Count == _accounts.Count ? Texts.Count(_accounts.Count, "Konto", "Konten") : $"{list.Count} von {_accounts.Count} Konten";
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
            "Deine Konten bei Container-Registries. ThixDock meldet sich damit an, wenn es Images einer Registry zieht oder hochlädt. Die Konten gelten auf allen deinen "
            + "Geräten, Passwörter und Zugriffstoken bleiben auf dem Gerät, auf dem du sie eingibst.",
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
        _message.Show($"Melde bei {ServerName(account)} an …", InfoSeverity.Info);
        try
        {
            var status = await RegistryService.TestAsync(new RegistryInput(account.Server, account.UserName, ""), account.Id, testing.Token);
            _message.Show($"{ServerName(account)} nimmt das Konto „{account.UserName}“ an ({status}).", InfoSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            _message.Hide();
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Field == nameof(RegistryInput.Password)
                ? $"Auf diesem Gerät fehlt das Passwort von „{account.UserName}“ bei {ServerName(account)}. Trage es unter „Bearbeiten“ ein."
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

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Konto löschen?",
                $"Das Konto „{account.UserName}“ bei {ServerName(account)} wird auf allen deinen Geräten gelöscht, das Passwort auf diesem Gerät auch.", "Löschen",
                isDestructive: true))
        {
            return;
        }

        try
        {
            RegistryService.Delete(account.Id);
            _message.Show($"Das Konto bei {ServerName(account)} ist gelöscht.", InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        Load();
    }

    private static Control PasswordCell(RegistryAccount account) => RegistryService.HasPassword(account.Id)
        ? DataTable.Badge("Auf diesem Gerät")
        : DataTable.Text("Fehlt auf diesem Gerät", muted: true);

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
