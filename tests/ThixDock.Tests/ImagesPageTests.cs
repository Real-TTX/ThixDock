using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Core.Business;
using ThixDock.Core.Models;
using ThixDock.Pages;

namespace ThixDock.Tests;

/// <summary>The page "Images" against the demo engine: the list with its toolbar, pull, tag, the details, Docker Hub and the build.</summary>
public sealed class ImagesPageTests
{
    private static readonly string? ShotFolder = Environment.GetEnvironmentVariable("THIXDOCK_SCREENSHOTS");

    [AvaloniaFact]
    public void The_list_shows_one_row_per_tag_and_the_filter_finds_the_untagged_image()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowImages();
        var page = window.ImagesPage;
        WaitUntil(window, () => page.Rows.Count > 0);
        Assert.Equal(12, page.Rows.Count);
        Assert.Single(page.Rows, row => row.Repository == "<none>");
        Assert.Contains(page.Rows, row => row.Reference == "nginx:1.27-alpine" && row.Info.Containers > 0);
        Save(window, "images");

        page.Toolbar.FilterIndex = 3;
        Settle(window);
        var dangling = Assert.Single(page.Rows);
        Assert.True(dangling.Info.IsDangling);
        Assert.Equal("<none>", dangling.Tag);

        page.Toolbar.FilterIndex = 0;
        page.Toolbar.Search.Text = "postgres";
        Settle(window);
        Assert.Equal("postgres:16-alpine", Assert.Single(page.Rows).Reference);

        page.Toolbar.Search.Text = "";
        page.Toolbar.SortIndex = 1;
        Settle(window);
        Assert.Equal("grafana/grafana:11.3.0", page.Rows[0].Reference);
        window.Close();
    }

    [AvaloniaFact]
    public void The_pull_form_shows_an_empty_reference_at_its_field_and_pulls_an_image_into_the_list()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowImages();
        var page = window.ImagesPage;
        WaitUntil(window, () => page.Rows.Count > 0);
        page.ShowPull();
        var form = page.PullForm;
        Settle(window);
        Click(form.PullButton);
        WaitUntil(window, () => FieldError(form, "Reference") is not null);
        Assert.StartsWith("Bitte ein Image angeben", FieldError(form, "Reference"), StringComparison.Ordinal);

        form.ReferenceBox.Text = "traefik:v3.2";
        Save(window, "image-pull");
        Click(form.PullButton);
        WaitUntil(window, () => page.Rows.Any(row => row.Reference == "traefik:v3.2"));
        Assert.Contains(page.Rows, row => row.Reference == "traefik:v3.2");
        Assert.Equal("„traefik:v3.2“ wurde gezogen.", page.Message.Text);
        Assert.Equal("traefik:v3.2", Assert.IsType<ImagesPage.ImageRow>(page.Table.SelectedItem).Reference);
        window.Close();
    }

    [AvaloniaFact]
    public void Tagging_gives_the_image_another_row()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowImages();
        var page = window.ImagesPage;
        WaitUntil(window, () => page.Rows.Count > 0);
        page.Table.SelectedItem = page.Rows.Single(row => row.Reference == "nginx:1.27-alpine");
        Settle(window);
        Assert.True(page.TagButton.IsEnabled);
        Click(page.TagButton);
        Settle(window);
        var form = page.TagForm;
        Assert.Equal("nginx:1.27-alpine", form.ReferenceBox.Text);

        form.ReferenceBox.Text = "Kaputt Name";
        Click(form.SaveButton);
        WaitUntil(window, () => FieldError(form, "Reference") is not null);
        Assert.NotNull(FieldError(form, "Reference"));

        form.ReferenceBox.Text = "registry.example.com:5000/web/nginx:stable";
        Save(window, "image-tag");
        Click(form.SaveButton);
        WaitUntil(window, () => page.Rows.Any(row => row.Reference == "registry.example.com:5000/web/nginx:stable"));
        var tagged = page.Rows.Single(row => row.Reference == "registry.example.com:5000/web/nginx:stable");
        Assert.Equal(page.Rows.Single(row => row.Reference == "nginx:1.27-alpine").Info.Id, tagged.Info.Id);
        Assert.Equal(13, page.Rows.Count);
        window.Close();
    }

    [AvaloniaFact]
    public void The_details_show_the_facts_the_layers_and_the_inspect()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        var postgres = Task.Run(() => ImageService.ListAsync()).GetAwaiter().GetResult().Single(image => image.Tags.Contains("postgres:16-alpine"));
        window.ShowImages(postgres.Id);
        var details = window.ImagesPage.Details;
        WaitUntil(window, () => details.Details is not null);
        Assert.Equal("postgres:16-alpine", details.Reference);
        Assert.Contains(details.Facts.Facts, fact => fact.Label == "Ports" && fact.Value == "5432/tcp");
        Assert.Contains(details.Facts.Facts, fact => fact.Label == "Volumes" && fact.Value == "/var/lib/postgresql/data");
        Assert.Contains(details.Facts.Facts, fact => fact.Label == "Architektur/OS" && fact.Value == "linux/amd64");
        Assert.DoesNotContain(details.Facts.Facts, fact => fact.Label == "Einstiegspunkt");
        Save(window, "image");

        details.ShowTab(ImageDetailView.LayersTab);
        Settle(window);
        Assert.Equal(6, details.Layers.Items.Count);
        Assert.Contains(details.Layers.Items.OfType<ImageLayer>(), layer => ImageDetailView.CommandOf(layer).StartsWith("CMD", StringComparison.Ordinal));
        Save(window, "image-layers");

        details.ShowTab(ImageDetailView.InspectTab);
        Settle(window);
        Assert.Contains("\"Id\"", details.Inspect.Text, StringComparison.Ordinal);
        window.Close();
    }

    [AvaloniaFact]
    public void The_Docker_Hub_search_finds_nginx_and_pulls_it()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowImages();
        var page = window.ImagesPage;
        WaitUntil(window, () => page.Rows.Count > 0);
        page.ShowHubSearch();
        var search = page.HubSearch;
        Settle(window);
        search.TermBox.Text = "n";
        _ = search.SearchAsync();
        WaitUntil(window, () => FieldError(search, "Term") is not null);
        Assert.StartsWith("Bitte mindestens zwei Zeichen", FieldError(search, "Term"), StringComparison.Ordinal);

        search.TermBox.Text = "nginx";
        _ = search.SearchAsync();
        WaitUntil(window, () => search.Results.Count > 0);
        var nginx = search.Results[0];
        Assert.Equal("nginx", nginx.Name);
        Assert.True(nginx.IsOfficial);
        Assert.Contains(search.Results, image => image.Name == "bitnami/nginx");
        search.Table.SelectedItem = nginx;
        Settle(window);
        Save(window, "image-hub");

        Assert.True(search.PullButton.IsEnabled);
        Click(search.PullButton);
        WaitUntil(window, () => page.Rows.Any(row => row.Reference == "nginx:latest"));
        Assert.Contains(page.Rows, row => row.Reference == "nginx:latest");
        window.Close();
    }

    [AvaloniaFact]
    public void The_build_form_streams_the_output_and_the_image_is_listed()
    {
        using var data = new TestData();
        Connect();
        var folder = Path.Combine(data.Folder, "app");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Dockerfile"), "FROM node:22-alpine\nCOPY . /app\nCMD [\"node\", \"server.js\"]\n");
        var window = Open();
        window.ShowImages();
        var page = window.ImagesPage;
        WaitUntil(window, () => page.Rows.Count > 0);
        page.ShowBuild();
        var form = page.BuildForm;
        Settle(window);
        Assert.Equal("Dockerfile", form.DockerfileBox.Text);
        Assert.False(form.Output.IsVisible);

        form.FolderBox.Text = folder;
        Click(form.BuildButton);
        WaitUntil(window, () => FieldError(form, "Tag") is not null);
        Assert.NotNull(FieldError(form, "Tag"));

        form.TagBox.Text = "my-app:1.0";
        Click(form.BuildButton);
        WaitUntil(window, () => form.Built is not null);
        Assert.Equal("my-app:1.0", form.Built);
        Assert.Contains("Successfully tagged my-app:1.0", form.Output.Text, StringComparison.Ordinal);
        Save(window, "image-build");

        page.ShowList(form.Built);
        WaitUntil(window, () => page.Rows.Any(row => row.Reference == "my-app:1.0"));
        Assert.Contains(page.Rows, row => row.Reference == "my-app:1.0");
        window.Close();
    }

    [AvaloniaFact]
    public void Pruning_removes_the_untagged_image()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowImages();
        var page = window.ImagesPage;
        WaitUntil(window, () => page.Rows.Count > 0);
        _ = page.PruneAsync(allUnused: false, ask: false);
        WaitUntil(window, () => page.Rows.Count == 11);
        Assert.DoesNotContain(page.Rows, row => row.Info.IsDangling);
        Assert.StartsWith("1 Image entfernt", page.Message.Text, StringComparison.Ordinal);
        window.Close();
    }

    // ---- helpers (as in UiTests) ----------------------------------------------------------------------------------------

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    /// <summary>The demo engine is shown and answers.</summary>
    private static void Connect() => Task.Run(() => EngineService.ConnectOnceAsync()).GetAwaiter().GetResult();

    private static string? FieldError(Control root, string field) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root).OfType<MatFormField>()
            .First(candidate => ThixDock.Controls.FormErrors.GetField(candidate) == field).Error;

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
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(5))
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
