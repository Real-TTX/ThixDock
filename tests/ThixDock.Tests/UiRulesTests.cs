using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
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
/// The UI rules the audit found broken, held: the Docker Hub search and the registries with the toolbar above (search, filter, sort), the
/// buttons positive to negative (Updates, the card of the ThixDock engine), no delete where it never applies (Docker's own networks), the
/// overview's "Image ziehen …" opening the form, the full auto update only together with the checks, and one page per volume and network
/// (create, then the same page shows it with Löschen). Against the demo engine and SampleData; the ThixDock engine is faked.
/// </summary>
public sealed class UiRulesTests
{
    private static readonly string? ShotFolder = Environment.GetEnvironmentVariable("THIXDOCK_SCREENSHOTS");

    [AvaloniaFact]
    public void The_Docker_Hub_search_has_the_toolbar_above_with_a_filter_and_a_sort_on_the_results()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowImages();
        var page = window.ImagesPage;
        page.ShowHubSearch();
        var search = page.HubSearch;
        Settle(window);
        Assert.Same(search.TermBox, search.Toolbar.Search);
        Assert.Equal(["Alle", "Nur offizielle"], search.Toolbar.Filter!.ItemsSource!.Cast<string>());
        Assert.Contains("Nach Name", search.Toolbar.Sort!.ItemsSource!.Cast<string>());
        Assert.Contains(search.SearchButton, search.Toolbar.Children);

        search.TermBox.Text = "nginx";
        Click(search.SearchButton);
        WaitUntil(window, () => search.Results.Count == 3);
        Assert.Equal(["nginx", "bitnami/nginx", "nginxinc/nginx-unprivileged"], search.Results.Select(image => image.Name));

        // the filter and the sort work on the results loaded – typing alone does not ask the Hub again
        search.Toolbar.FilterIndex = 1;
        Settle(window);
        Assert.Equal("nginx", Assert.Single(search.Results).Name);
        Assert.Contains(Texts(search), text => text.StartsWith("1 von 3", StringComparison.Ordinal));

        search.Toolbar.FilterIndex = 0;
        search.Toolbar.SortIndex = 2;
        Settle(window);
        Assert.Equal(["bitnami/nginx", "nginx", "nginxinc/nginx-unprivileged"], search.Results.Select(image => image.Name));

        search.TermBox.Text = "postgres";
        Settle(window);
        Assert.Equal(3, search.Results.Count);
        Save(window, "hub-toolbar");
        window.Close();
    }

    [AvaloniaFact]
    public void The_registries_toolbar_filters_by_registry_and_by_the_password_of_this_device()
    {
        using var data = new TestData();
        using var engine = FakeEngine(ThixEngineState.NotInstalled);
        SampleData.Create();
        Connect();
        var window = Open();
        window.ShowRegistries();
        var page = window.RegistriesPage;
        WaitUntil(window, () => page.Table.Items.Count == 2);
        Assert.Equal(RegistriesPage.Filters, page.Toolbar.Filter!.ItemsSource!.Cast<string>());

        page.Toolbar.FilterIndex = (int)RegistriesPage.RegistryFilter.DockerHub;
        Settle(window);
        Assert.True(Assert.Single(page.Table.Items.OfType<RegistryAccount>()).IsDockerHub);

        page.Toolbar.FilterIndex = (int)RegistriesPage.RegistryFilter.OtherRegistries;
        Settle(window);
        Assert.Equal("ghcr.io", Assert.Single(page.Table.Items.OfType<RegistryAccount>()).Server);

        page.Toolbar.FilterIndex = (int)RegistriesPage.RegistryFilter.WithPassword;
        Settle(window);
        Assert.Equal(2, page.Table.Items.Count);

        page.Toolbar.FilterIndex = (int)RegistriesPage.RegistryFilter.WithoutPassword;
        Settle(window);
        Assert.Empty(page.Table.Items);
        window.Close();
    }

    [AvaloniaFact]
    public void Update_installieren_comes_first_and_the_full_auto_update_needs_the_checks()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowSettings(SettingsPage.UpdatesTab);
        var settings = window.SettingsPage;
        Settle(window);

        var bar = Assert.IsType<ActionBar>(settings.InstallUpdateButton.Parent);
        Assert.True(bar.Children.IndexOf(settings.InstallUpdateButton) < bar.Children.IndexOf(settings.CheckUpdateButton));

        // checks on: the stored choice shows
        SettingsService.Update(current => current with { CheckForUpdates = true, InstallUpdatesAutomatically = true });
        Settle(window);
        Assert.True(settings.AutoInstallSwitch.IsChecked);
        Assert.True(UpdateService.InstallsAutomatically());

        // checks off: nothing installs by itself – the switch shows off, cannot be changed and says why; the stored choice stays
        SettingsService.Update(current => current with { CheckForUpdates = false });
        Settle(window);
        Assert.False(UpdateService.InstallsAutomatically());
        Assert.False(settings.AutoInstallSwitch.IsChecked);
        Assert.False(settings.AutoInstallSwitch.IsEnabled);
        Assert.Contains("Automatisch nach Updates suchen", settings.AutoInstallRow.Description, StringComparison.Ordinal);
        Assert.True(SettingsService.Get().InstallUpdatesAutomatically, "showing it off does not store it off");
        Save(window, "settings-updates");
        window.Close();
    }

    [AvaloniaFact]
    public void The_engine_card_puts_Abbrechen_after_the_neutral_buttons_and_Entfernen_last_with_its_gap()
    {
        using var data = new TestData();
        using var engine = FakeEngine(ThixEngineState.Running);
        Connect();
        var window = Open();
        window.ShowEngines();
        var card = window.EnginesPage.EngineCard;
        Settle(window);
        var bar = card.GetLogicalDescendants().OfType<ActionBar>().Single();
        var words = bar.Children.Select(child => (child as Button)?.Content is IconLabel label ? label.Text : "").ToList();
        Assert.True(words.IndexOf("Protokoll öffnen") < words.IndexOf("Abbrechen"));
        Assert.Same(card.RemoveButton, bar.Children[^1]);
        Assert.True(ActionBar.GetSeparated(card.RemoveButton));
        window.Close();
    }

    [AvaloniaFact]
    public void Image_ziehen_on_the_overview_opens_the_pull_form()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowOverview();
        WaitUntil(window, () => ButtonOf(window.OverviewPage, "Image ziehen …") is not null);
        Click(ButtonOf(window.OverviewPage, "Image ziehen …")!);
        Settle(window);
        Assert.Same(window.ImagesPage, window.CurrentPage);
        Assert.Same(window.ImagesPage.PullForm, window.ImagesPage.Content);
        window.Close();
    }

    [AvaloniaFact]
    public void Dockers_own_networks_show_no_delete_and_an_own_network_does()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowNetworks("bridge");
        var details = window.NetworksPage.Details;
        WaitUntil(window, () => details.Details?.Network.Name == "bridge");
        Assert.False(details.DeleteButton.IsVisible);

        window.ShowNetworks("shop_default");
        WaitUntil(window, () => details.Details?.Network.Name == "shop_default");
        Assert.True(details.DeleteButton.IsVisible);
        Assert.True(details.DeleteButton.IsEnabled);
        window.Close();
    }

    [AvaloniaFact]
    public void A_new_volume_is_created_and_shown_on_the_same_page_with_Loeschen()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowVolumes();
        var page = window.VolumesPage;
        page.ShowNew();
        var volume = page.Details;
        Settle(window);
        Assert.Same(volume, page.Content);
        Assert.True(volume.IsNew);
        Assert.Equal(["Allgemein", "Optionen", "Labels"], VisibleTabs(volume.Tabs));
        Assert.True(volume.CreateButton.IsVisible);
        Assert.False(volume.DeleteButton.IsVisible);
        Assert.False(volume.RunButton.IsVisible);
        Save(window, "volume-new");

        volume.NameBox.Text = "fotos";
        Click(volume.CreateButton);
        WaitUntil(window, () => volume.Details?.Volume.Name == "fotos");
        Assert.Same(volume, page.Content);
        Assert.False(volume.IsNew);
        Assert.Equal("Übersicht", VisibleTabs(volume.Tabs)[0]);
        Assert.DoesNotContain("Allgemein", VisibleTabs(volume.Tabs));
        Assert.False(volume.CreateButton.IsVisible);
        Assert.True(volume.DeleteButton.IsVisible);
        Assert.True(volume.DeleteButton.IsEnabled);
        Assert.Contains("angelegt", volume.Message.Text, StringComparison.Ordinal);

        // the same page again for the next new volume: empty, with its tabs
        page.ShowNew();
        Settle(window);
        Assert.True(volume.IsNew);
        Assert.Equal("", volume.NameBox.Text);
        Assert.Equal(["Allgemein", "Optionen", "Labels"], VisibleTabs(volume.Tabs));
        window.Close();
    }

    [AvaloniaFact]
    public void A_new_network_is_created_and_shown_on_the_same_page_with_Loeschen()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowNetworks();
        var page = window.NetworksPage;
        page.ShowNew();
        var network = page.Details;
        Settle(window);
        Assert.Same(network, page.Content);
        Assert.True(network.IsNew);
        Assert.Equal(["Allgemein", "Adressen", "Labels"], VisibleTabs(network.Tabs));
        Assert.False(network.DeleteButton.IsVisible);
        Assert.False(network.ParentField.IsVisible);
        network.DriverBox.SelectedItem = "macvlan";
        Settle(window);
        Assert.True(network.ParentField.IsVisible);
        network.DriverBox.SelectedItem = "bridge";
        Settle(window);
        Save(window, "network-new");

        network.NameBox.Text = "frontend";
        Click(network.CreateButton);
        WaitUntil(window, () => network.Details?.Network.Name == "frontend");
        Assert.Same(network, page.Content);
        Assert.False(network.IsNew);
        Assert.Equal(["Übersicht", "Container", "Inspect"], VisibleTabs(network.Tabs));
        Assert.False(network.CreateButton.IsVisible);
        Assert.True(network.DeleteButton.IsVisible);
        Assert.Contains("angelegt", network.Message.Text, StringComparison.Ordinal);

        // Zurück leads to the list, which has the new network
        Click(PageBack(network));
        WaitUntil(window, () => page.Networks.Any(item => item.Name == "frontend"));
        Assert.NotSame(network, page.Content);
        window.Close();
    }

    // ---- Helpers (as in EnginesRegistriesPageTests) ------------------------------------------------------------------------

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

    private static List<string> VisibleTabs(TabControl tabs) =>
        tabs.Items.OfType<TabItem>().Where(tab => tab.IsVisible).Select(tab => tab.Header?.ToString() ?? "").ToList();

    private static Button? ButtonOf(Control root, string text) =>
        root.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Content is IconLabel label && label.Text == text);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static Button PageBack(Control form) =>
        form.GetVisualDescendants().OfType<Button>().First(button => button.IsCancel && button.IsVisible);

    private static List<string> Texts(Control root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? "").ToList();

    private static void Connect() => Task.Run(() => EngineService.ConnectOnceAsync()).GetAwaiter().GetResult();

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
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            Settle(window);
        }
    }

    private static void Settle(Window window)
    {
        for (var round = 0; round < 8; round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(15);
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
