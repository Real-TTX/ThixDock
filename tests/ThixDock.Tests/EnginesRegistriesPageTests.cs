using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;
using ThixDock.Pages;

namespace ThixDock.Tests;

/// <summary>
/// The engines page (the card of the ThixDock engine, the list of engines, the connection form) and the registries page (the accounts and their
/// form) driven like a user would – against the demo engine and SampleData; the ThixDock engine is faked (no real WSL or Colima runs).
/// </summary>
public sealed class EnginesRegistriesPageTests
{
    private static readonly string? ShotFolder = Environment.GetEnvironmentVariable("THIXDOCK_SCREENSHOTS");

    [AvaloniaFact]
    public void The_engine_list_shows_the_demo_and_the_connections_with_the_nas_only_to_look_at()
    {
        using var data = new TestData();
        using var engine = FakeEngine(ThixEngineState.NotInstalled);
        SampleData.Create();
        Connect();
        var window = Open();
        window.ShowEngines();
        var page = window.EnginesPage;
        WaitUntil(window, () => page.Table.Items.Count == 4);
        Assert.Equal(["Demo", "NAS im Keller", "Staging", "Webserver"], page.Table.Items.OfType<EngineTarget>().Select(target => target.Name));
        Assert.Equal("NAS im Keller", Assert.Single(page.Targets, target => target.IsReadOnly).Name);
        Settle(window, waitLonger: true);
        Assert.Equal(1, Texts(page.Table).Count(text => text == "Nur ansehen"));
        Assert.Contains("Gewählt", Texts(page.Table));
        Assert.Contains("tcp://192.168.1.20:2375", Texts(page.Table));
        Save(window, "engines");

        // the toolbar: the filter of connections and the search
        page.Toolbar.FilterIndex = 2;
        Settle(window);
        Assert.Equal(3, page.Table.Items.Count);
        page.Toolbar.FilterIndex = 1;
        Settle(window);
        Assert.Equal("Demo", Assert.Single(page.Table.Items.OfType<EngineTarget>()).Name);
        page.Toolbar.FilterIndex = 0;
        page.Toolbar.Search.Text = "staging";
        Settle(window);
        Assert.Equal("Staging", Assert.Single(page.Table.Items.OfType<EngineTarget>()).Name);

        // only connections can be edited and deleted
        page.Toolbar.Search.Text = "";
        page.Table.SelectedItem = page.Targets.Single(target => target.Name == "Demo");
        Settle(window);
        Assert.False(page.EditButton.IsEnabled);
        Assert.False(page.DeleteButton.IsEnabled);
        Assert.False(page.UseButton.IsEnabled); // the demo is the one shown
        window.Close();
    }

    [AvaloniaFact]
    public void The_thixdock_engine_card_offers_to_set_it_up_when_it_is_not_installed()
    {
        using var data = new TestData();
        using var engine = FakeEngine(ThixEngineState.NotInstalled);
        Connect();
        var window = Open();
        window.ShowEngines();
        var card = window.EnginesPage.EngineCard;
        Settle(window, waitLonger: true);
        if (!ThixEngineService.IsSupported)
        {
            Assert.False(card.IsVisible);
            window.Close();
            return;
        }

        Assert.True(card.IsVisible);
        Assert.Equal("Nicht eingerichtet", card.State.Word);
        Assert.True(card.SetUpButton.IsVisible);
        Assert.False(card.StartButton.IsVisible);
        Assert.False(card.RemoveButton.IsVisible);
        Save(window, "engines-not-installed");

        // set up and running: stop, the log, remove – no setup any more
        ThixEngineService.UseStateForTests(ThixEngineState.Running);
        window.EnginesPage.Refresh();
        Settle(window);
        Assert.Equal("Läuft", card.State.Word);
        Assert.False(card.SetUpButton.IsVisible);
        Assert.True(card.StopButton.IsVisible);
        Assert.True(card.RemoveButton.IsVisible);
        Save(window, "engines-running");
        window.Close();
    }

    [AvaloniaFact]
    public void The_connection_form_shows_only_the_fields_of_its_kind()
    {
        using var data = new TestData();
        using var engine = FakeEngine(ThixEngineState.NotInstalled);
        Connect();
        var window = Open();
        window.ShowEngines();
        var page = window.EnginesPage;
        Click(page.NewButton);
        Settle(window);
        var form = page.Form;
        Assert.Same(form, page.Content);
        Assert.False(form.DeleteButton.IsVisible);

        Assert.Equal(0, form.KindBox.SelectedIndex); // SSH
        Assert.True(form.UserNameField.IsVisible);
        Assert.True(form.KeyFileField.IsVisible);
        Assert.False(form.TcpWarning.IsVisible);
        Assert.False(form.CertificateField.IsVisible);
        Assert.Equal("22 (üblich)", form.PortBox.Watermark);
        form.Tabs.SelectedIndex = 1;
        Settle(window);
        Save(window, "connection-ssh");

        form.KindBox.SelectedIndex = 1; // TCP
        Settle(window);
        Save(window, "connection-tcp");
        Assert.False(form.UserNameField.IsVisible);
        Assert.False(form.KeyFileField.IsVisible);
        Assert.True(form.TcpWarning.IsVisible);
        Assert.False(form.CertificateField.IsVisible);
        Assert.Equal("2375 (üblich)", form.PortBox.Watermark);

        form.KindBox.SelectedIndex = 2; // TLS
        form.Tabs.SelectedIndex = 1;
        Settle(window);
        Assert.False(form.UserNameField.IsVisible);
        Assert.False(form.TcpWarning.IsVisible);
        Assert.True(form.CertificateField.IsVisible);
        Save(window, "connection-tls");
        window.Close();
    }

    [AvaloniaFact]
    public void A_host_with_a_scheme_shows_the_error_at_the_host_and_a_new_connection_is_listed_and_used()
    {
        using var data = new TestData();
        using var engine = FakeEngine(ThixEngineState.NotInstalled);
        Connect();
        var window = Open();
        window.ShowEngines();
        var page = window.EnginesPage;
        Click(page.NewButton);
        var form = page.Form;
        form.NameBox.Text = "Testserver";
        form.KindBox.SelectedIndex = 1;
        form.HostBox.Text = "ssh://x";
        form.Tabs.SelectedIndex = 1;
        Settle(window);
        Click(form.SaveButton);
        WaitUntil(window, () => form.Tabs.SelectedIndex == 0 && FieldError(form, "Host") is not null);
        Assert.StartsWith("Bitte nur den Rechner angeben", FieldError(form, "Host"), StringComparison.Ordinal);
        Save(window, "connection-error");

        form.HostBox.Text = "127.0.0.1";
        form.PortBox.Value = 9;
        Click(form.SaveButton);
        WaitUntil(window, () => page.Content != form);
        Assert.Contains("„Testserver“ ist gespeichert", page.Message.Text, StringComparison.Ordinal);
        var created = Assert.Single(page.Targets, target => target.Name == "Testserver");
        Assert.Equal("tcp://127.0.0.1:9", created.Endpoint.Text);

        page.Table.SelectedItem = created;
        Settle(window);
        Assert.True(page.EditButton.IsEnabled);
        Assert.True(page.UseButton.IsEnabled);
        Click(page.UseButton);
        Settle(window);
        Assert.Equal(created.Key, EngineService.Current?.Key);
        Assert.Contains("Testserver", page.Message.Text, StringComparison.Ordinal);

        // the form of a saved connection has its values and the delete button
        Click(page.EditButton);
        Settle(window);
        Assert.Equal("127.0.0.1", form.HostBox.Text);
        Assert.Equal(1, form.KindBox.SelectedIndex);
        Assert.True(form.DeleteButton.IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public void The_registries_list_shows_both_accounts_with_their_password_on_this_device()
    {
        using var data = new TestData();
        using var engine = FakeEngine(ThixEngineState.NotInstalled);
        SampleData.Create();
        Connect();
        var window = Open();
        window.ShowRegistries();
        var page = window.RegistriesPage;
        WaitUntil(window, () => page.Table.Items.Count == 2);
        Assert.Equal(["Docker Hub", "ghcr.io"], page.Table.Items.OfType<RegistryAccount>().Select(RegistriesPage.ServerName));
        Settle(window, waitLonger: true);
        Assert.Equal(2, Texts(page.Table).Count(text => text == "Auf diesem Gerät"));
        Save(window, "registries");

        page.Toolbar.SortIndex = 1;
        Settle(window);
        Assert.Equal(["anna", "anna-example"], page.Table.Items.OfType<RegistryAccount>().Select(account => account.UserName));
        page.Toolbar.Search.Text = "ghcr";
        Settle(window);
        Assert.Equal("ghcr.io", Assert.Single(page.Table.Items.OfType<RegistryAccount>()).Server);
        window.Close();
    }

    [AvaloniaFact]
    public void A_new_account_without_a_password_shows_the_error_at_the_password_and_editing_keeps_it()
    {
        using var data = new TestData();
        using var engine = FakeEngine(ThixEngineState.NotInstalled);
        SampleData.Create();
        Connect();
        var window = Open();
        window.ShowRegistries();
        var page = window.RegistriesPage;
        Click(page.NewButton);
        var form = page.Form;
        Assert.Same(form, page.Content);
        form.ServerBox.Text = "registry.example.com:5000";
        form.UserNameBox.Text = "deploy";
        Settle(window);
        Click(form.SaveButton);
        WaitUntil(window, () => FieldError(form, "Password") is not null);
        Assert.StartsWith("Bitte das Passwort", FieldError(form, "Password"), StringComparison.Ordinal);
        Save(window, "registry-error");

        // editing: an empty password keeps the stored one
        Click(PageBack(form));
        Settle(window);
        var ghcr = page.Accounts.Single(account => account.Server == "ghcr.io");
        page.Table.SelectedItem = ghcr;
        Settle(window);
        Click(page.EditButton);
        Settle(window);
        Assert.Equal("ghcr.io", form.ServerBox.Text);
        Assert.Equal("", form.PasswordBox.Text);
        Assert.True(form.DeleteButton.IsVisible);
        form.DescriptionBox.Text = "Images der Firma (CI)";
        Click(form.SaveButton);
        WaitUntil(window, () => page.Content != form);
        Assert.Equal("Images der Firma (CI)", RegistryService.Get(ghcr.Id)!.Description);
        Assert.True(RegistryService.HasPassword(ghcr.Id));
        Assert.Equal("ghp_example_token", SecretService.Read(RegistryService.SecretKey(ghcr.Id)));
        window.Close();
    }

    // ---- Helpers (as in UiTests) -------------------------------------------------------------------------------------------

    /// <summary>The ThixDock engine in a state, every program answered by a fake (no real wsl or colima); back to normal on dispose.</summary>
    private static IDisposable FakeEngine(ThixEngineState state)
    {
        ProcessRunner.ForTests = (_, _) => new ProcessResult(0, "", "");
        ThixEngineService.UseStateForTests(state);
        return new Restore(() =>
        {
            ThixEngineService.UseStateForTests(null);
            ProcessRunner.ForTests = null;
        });
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static Button PageBack(Control form) =>
        form.GetVisualDescendants().OfType<Button>().First(button => button.IsCancel);

    private static List<string> Texts(Control root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? "").ToList();

    private static void Connect() => Task.Run(() => EngineService.ConnectOnceAsync()).GetAwaiter().GetResult();

    private static string? FieldError(Control root, string field) =>
        root.GetVisualDescendants().OfType<MatFormField>().FirstOrDefault(candidate => FormErrors.GetField(candidate) == field)?.Error;

    private static MainWindow Open(double width = 1360, double height = 860)
    {
        SettingsService.Remember(settings => settings with { WindowWidth = width, WindowHeight = height });
        var window = new MainWindow { Width = width, Height = height };
        window.ShowFromTray();
        window.Width = width;
        window.Height = height;
        Settle(window);
        return window;
    }

    private static void WaitUntil(Window window, Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            Settle(window);
        }
    }

    private static void Settle(Window window, bool waitLonger = false)
    {
        for (var round = 0; round < (waitLonger ? 30 : 8); round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(waitLonger ? 30 : 15);
        }

        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void Save(Window window, string name)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (ShotFolder is null)
        {
            return;
        }

        Directory.CreateDirectory(ShotFolder);
        frame.Save(Path.Combine(ShotFolder, $"{name}.png"));
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}
