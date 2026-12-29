using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MatDesktop;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;
using ThixDock.Pages;

namespace ThixDock.Tests;

/// <summary>
/// The pages "Volumes" and "Netzwerke" against the demo engine: the lists with their toolbar, the forms with their errors at the field, creating,
/// deleting, the details (set THIXDOCK_SCREENSHOTS to a folder to keep the pictures).
/// </summary>
public sealed class VolumesNetworksPageTests
{
    private static readonly string? ShotFolder = Environment.GetEnvironmentVariable("THIXDOCK_SCREENSHOTS");

    [AvaloniaFact]
    public void The_volumes_are_listed_and_the_filter_shows_the_anonymous_one()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowVolumes();
        var page = window.VolumesPage;
        WaitUntil(window, () => page.Table.Items.Count > 0);
        Assert.Equal(6, page.Table.Items.Count);
        Assert.Contains(page.Volumes, volume => volume.Name == "shop_db-data" && volume.UsedBy.Contains("shop-db-1"));
        Save(window, "volumes");

        page.Toolbar.FilterIndex = 3;
        Settle(window);
        Assert.True(Assert.IsType<VolumeInfo>(Assert.Single(page.Table.Items)).IsAnonymous);

        page.Toolbar.FilterIndex = 0;
        page.Toolbar.Search.Text = "shop";
        Settle(window);
        Assert.Equal(["shop_db-data", "shop_uploads"], page.Table.Items.OfType<VolumeInfo>().Select(volume => volume.Name));

        // a volume in use cannot be deleted
        page.Table.SelectedItem = page.Table.Items[0];
        Settle(window);
        Assert.True(page.OpenButton.IsEnabled);
        Assert.False(page.DeleteButton.IsEnabled);
        window.Close();
    }

    [AvaloniaFact]
    public void The_volume_form_shows_an_invalid_name_at_its_field_and_creates_the_volume()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowVolumes();
        var page = window.VolumesPage;
        page.ShowNew();
        var form = page.Details;
        Settle(window);
        form.NameBox.Text = "-kaputt";
        form.Tabs.SelectedItem = form.NewTabs[2];
        Click(form.CreateButton);
        WaitUntil(window, () => form.Tabs.SelectedItem == form.NewTabs[0] && FieldError(form, "Name") is not null);
        Assert.StartsWith("Ein Volume-Name beginnt", FieldError(form, "Name"), StringComparison.Ordinal);

        form.NameBox.Text = "backup-daten";
        form.Options.Values = [new EnvironmentVariable("type", "nfs"), new EnvironmentVariable("device", ":/export")];
        Save(window, "volume-form");
        Click(form.CreateButton);
        var details = page.Details;
        WaitUntil(window, () => details.Details?.Volume.Name == "backup-daten");
        Assert.Equal("local", details.Facts.ValueOf("Treiber"));
        Assert.Equal("device=:/export\ntype=nfs", details.Facts.ValueOf("Optionen"));
        Assert.True(details.DeleteButton.IsEnabled);
        Save(window, "volume");
        window.Close();
    }

    [AvaloniaFact]
    public void An_unused_volume_is_deleted_after_the_question_and_a_used_one_links_its_containers()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowVolumes("shop_db-data");
        var details = window.VolumesPage.Details;
        WaitUntil(window, () => details.Details is not null);
        Assert.False(details.DeleteButton.IsEnabled);
        Assert.Contains(details.UserLinks, link => link.Content is IconLabel { Text: "shop-db-1" });

        window.ShowVolumes();
        var page = window.VolumesPage;
        page.ShowList();
        WaitUntil(window, () => page.Table.Items.Count == 6);
        page.Toolbar.FilterIndex = 2;
        Settle(window);
        var unused = Assert.IsType<VolumeInfo>(Assert.Single(page.Table.Items));
        page.Table.SelectedItem = unused;
        Settle(window);
        Assert.True(page.DeleteButton.IsEnabled);
        Click(page.DeleteButton);
        Confirm(window);
        WaitUntil(window, () => page.Volumes.Count == 5);
        Assert.DoesNotContain(page.Volumes, volume => volume.Name == unused.Name);
        Assert.Contains("gelöscht", page.Message.Text, StringComparison.Ordinal);
        window.Close();
    }

    [AvaloniaFact]
    public void The_networks_are_listed_and_dockers_own_cannot_be_deleted()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowNetworks();
        var page = window.NetworksPage;
        WaitUntil(window, () => page.Table.Items.Count > 0);
        Assert.Equal(5, page.Table.Items.Count);
        Save(window, "networks");

        page.Toolbar.FilterIndex = 2;
        Settle(window);
        Assert.Equal(["bridge", "host", "none"], page.Table.Items.OfType<NetworkInfo>().Select(network => network.Name));
        page.Table.SelectedItem = page.Table.Items.OfType<NetworkInfo>().Single(network => network.Name == "bridge");
        Settle(window);
        Assert.True(page.OpenButton.IsEnabled);
        Assert.False(page.DeleteButton.IsEnabled);

        page.Toolbar.FilterIndex = 1;
        Settle(window);
        Assert.Equal(["monitoring_default", "shop_default"], page.Table.Items.OfType<NetworkInfo>().Select(network => network.Name));
        window.Close();
    }

    [AvaloniaFact]
    public void The_network_form_shows_the_parent_only_for_macvlan_and_the_gateway_error_at_its_field_and_creates_the_network()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowNetworks();
        var page = window.NetworksPage;
        page.ShowNew();
        var form = page.Details;
        Settle(window);
        Assert.False(form.ParentField.IsVisible);
        Assert.True(form.AddressTab.IsVisible);
        form.DriverBox.SelectedItem = "macvlan";
        Settle(window);
        Assert.True(form.ParentField.IsVisible);
        form.DriverBox.SelectedItem = "bridge";
        Settle(window);
        Assert.False(form.ParentField.IsVisible);

        form.NameBox.Text = "backend";
        form.SubnetBox.Text = "172.30.0.0/16";
        form.GatewayBox.Text = "10.0.0.1";
        Click(form.CreateButton);
        WaitUntil(window, () => form.Tabs.SelectedItem == form.AddressTab && FieldError(form, "Gateway") is not null);
        Assert.StartsWith("Das Gateway muss", FieldError(form, "Gateway"), StringComparison.Ordinal);
        Save(window, "network-form");

        form.GatewayBox.Text = "172.30.0.1";
        Click(form.CreateButton);
        var details = page.Details;
        WaitUntil(window, () => details.Details?.Network.Name == "backend");
        Assert.Equal("172.30.0.0/16", details.Facts.ValueOf("Subnetz"));
        Assert.Equal("172.30.0.1", details.Facts.ValueOf("Gateway"));
        Assert.True(details.DeleteButton.IsEnabled);
        window.Close();
    }

    [AvaloniaFact]
    public void The_network_details_list_the_containers_in_it_and_bridge_cannot_be_deleted()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowNetworks("shop_default");
        var details = window.NetworksPage.Details;
        WaitUntil(window, () => details.Details is not null && details.Containers.Items.Count > 0);
        Assert.Equal(["shop-api-1", "shop-cache-1", "shop-db-1", "shop-web-1"], details.Containers.Items.OfType<ContainerInfo>().Select(container => container.Name));
        Assert.DoesNotContain(details.ConnectBox.Items.OfType<object>(), choice => choice.ToString()!.StartsWith("shop-", StringComparison.Ordinal));
        details.ShowTab(NetworkDetailView.ContainersTab);
        Settle(window);
        Save(window, "network");

        window.ShowNetworks("bridge");
        WaitUntil(window, () => details.Details?.Network.Name == "bridge");
        Assert.False(details.DeleteButton.IsVisible);
        window.Close();
    }

    /// <summary>The demo engine is shown and answers.</summary>
    private static void Connect() => Task.Run(() => EngineService.ConnectOnceAsync()).GetAwaiter().GetResult();

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    /// <summary>Answers the open question (ConfirmDialog) with its first button.</summary>
    private static void Confirm(MainWindow window)
    {
        WaitUntil(window, () => window.OwnedWindows.Count > 0);
        var dialog = Assert.Single(window.OwnedWindows);
        var confirm = dialog.GetVisualDescendants().OfType<Button>().First(button => button.Content is IconLabel { Icon: "trash" });
        Click(confirm);
        Settle(window);
    }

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

    /// <summary>Runs the dispatcher until the condition holds (background work), at most five seconds.</summary>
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
}
