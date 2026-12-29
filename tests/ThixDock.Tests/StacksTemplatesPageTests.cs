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

/// <summary>The pages Stacks and Vorlagen driven like a user would, against the demo engine with the sample data (the stack "blog", three templates).</summary>
public sealed class StacksTemplatesPageTests
{
    private static readonly string? ShotFolder = Environment.GetEnvironmentVariable("THIXDOCK_SCREENSHOTS");

    [AvaloniaFact]
    public void The_stack_list_shows_the_kept_and_the_engines_stacks_deploys_blog_and_stops_monitoring()
    {
        using var data = new TestData();
        SampleData.Create();
        Connect();
        var window = Open();
        window.ShowStacks();
        var page = window.StacksPage;
        WaitUntil(window, () => page.Table.Items.Count >= 3);
        Assert.Equal(["blog", "monitoring", "shop"], page.Stacks.Select(stack => stack.Name));
        var blog = page.Stacks.Single(stack => stack.Name == "blog");
        Assert.NotNull(blog.Definition);
        Assert.False(blog.IsDeployed);
        Assert.True(page.Stacks.Single(stack => stack.Name == "shop").IsDeployed);
        Assert.Null(page.Stacks.Single(stack => stack.Name == "monitoring").Definition);
        Assert.Equal("Nicht bereitgestellt", StacksPage.ContainerWords(blog).Word);
        Save(window, "stacks");

        // the toolbar: kept only, only in the engine, search
        page.Toolbar.FilterIndex = 3;
        Settle(window);
        Assert.Equal("blog", Assert.Single(page.Table.Items.OfType<StackOverview>()).Name);
        page.Toolbar.FilterIndex = 4;
        Settle(window);
        Assert.Equal(["monitoring", "shop"], page.Table.Items.OfType<StackOverview>().Select(stack => stack.Name));
        page.Toolbar.FilterIndex = 0;
        page.Toolbar.Search.Text = "ghost";
        Settle(window);
        Assert.Equal("blog", Assert.Single(page.Table.Items.OfType<StackOverview>()).Name);
        page.Toolbar.Search.Text = "";
        Settle(window);

        // stop monitoring
        page.Table.SelectedItem = page.Table.Items.OfType<StackOverview>().Single(stack => stack.Name == "monitoring");
        Settle(window);
        Assert.True(page.StopButton.IsEnabled);
        Assert.False(page.DeployButton.IsEnabled);
        Assert.False(page.DeleteButton.IsEnabled);
        Click(page.StopButton);
        WaitUntil(window, () => page.Stacks.Single(stack => stack.Name == "monitoring").Running == 0);
        Assert.Equal(0, page.Stacks.Single(stack => stack.Name == "monitoring").Running);
        Assert.Equal("Der Stack „monitoring“ wurde gestoppt.", page.Message.Text);

        // deploy blog: the form shows the output of compose, then its containers
        page.Table.SelectedItem = page.Table.Items.OfType<StackOverview>().Single(stack => stack.Name == "blog");
        Settle(window);
        Assert.True(page.DeployButton.IsEnabled);
        Click(page.DeployButton);
        var form = page.Form;
        WaitUntil(window, () => !form.IsDeploying && form.Containers.Items.Count == 2);
        Assert.Contains("blog-ghost-1", form.Output.Text, StringComparison.Ordinal);
        Assert.Equal("Der Stack „blog“ ist bereitgestellt.", form.Message.Text);
        Save(window, "stack-deploy");
        form.Tabs.SelectedIndex = 3;
        Settle(window);
        Save(window, "stack-containers");
        var containers = Task.Run(() => ContainerService.ListAsync()).GetAwaiter().GetResult().Where(container => container.Stack == "blog").ToList();
        Assert.Equal(["blog-db-1", "blog-ghost-1"], containers.Select(container => container.Name).Order());
        Assert.All(containers, container => Assert.True(container.IsRunning));
        window.Close();
    }

    [AvaloniaFact]
    public void The_stack_form_shows_a_name_error_at_its_field_and_saves_a_new_stack()
    {
        using var data = new TestData();
        SampleData.Create();
        Connect();
        var window = Open();
        window.ShowStacks();
        var page = window.StacksPage;
        Settle(window);
        Click(page.NewButton);
        var form = page.Form;
        Settle(window);
        Assert.Equal(StackForm.ExampleCompose, form.ComposeEditor.Text);
        Assert.False(form.DeleteButton.IsVisible);
        form.Tabs.SelectedIndex = 1;
        Settle(window);
        Save(window, "stack-new");
        Avalonia.Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        try
        {
            Settle(window);
            Save(window, "stack-new-dark");
        }
        finally
        {
            Avalonia.Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Default;
        }

        form.NameBox.Text = "Blog";
        Click(form.SaveButton);
        WaitUntil(window, () => form.Tabs.SelectedIndex == 0 && FieldError(form, "Name") is not null);
        Assert.StartsWith("Der Name eines Stacks besteht aus kleinen Buchstaben", FieldError(form, "Name"), StringComparison.Ordinal);

        form.NameBox.Text = "web";
        form.DescriptionBox.Text = "Ein Webserver";
        form.EnvironmentBox.Text = "kein gleich";
        Click(form.SaveButton);
        WaitUntil(window, () => form.Tabs.SelectedIndex == 2 && FieldError(form, "Environment") is not null);
        Assert.Null(StackService.Find("web"));
        Save(window, "stack-environment-error");

        form.EnvironmentBox.Text = "PORT=8080";
        Click(form.SaveButton);
        WaitUntil(window, () => page.Content != form && page.Table.SelectedItem is StackOverview { Name: "web" });
        var saved = StackService.Find("web");
        Assert.NotNull(saved);
        Assert.Equal("Ein Webserver", saved.Description);
        Assert.Equal("PORT=8080\n", saved.Environment);
        Assert.Equal([("web", "nginx:1.27-alpine")], StackService.ServicesOf(saved.Compose));
        Assert.Equal("Der Stack „web“ ist gespeichert.", page.Message.Text);

        // a stack only the engine knows opens with its containers; saving would keep it
        window.ShowStacks("shop");
        WaitUntil(window, () => form.Containers.Items.Count == 4);
        Assert.Same(form, page.Content);
        Assert.True(form.NameBox.IsReadOnly);
        Assert.Null(form.Definition);
        Assert.False(form.DeleteButton.IsVisible);
        Assert.Equal("", form.ComposeEditor.Text);
        Save(window, "stack-engine-only");
        window.Close();
    }

    [AvaloniaFact]
    public void The_template_list_shows_the_samples_and_a_new_template_is_saved_from_a_spec()
    {
        using var data = new TestData();
        SampleData.Create();
        Connect();
        var window = Open();
        window.ShowTemplates();
        var page = window.TemplatesPage;
        Settle(window);
        Assert.Equal(["Alpine-Shell", "Postgres für die Entwicklung", "Statische Website"], page.Table.Items.OfType<RunTemplate>().Select(template => template.Name));
        Save(window, "templates");
        page.Toolbar.FilterIndex = 2;
        Settle(window);
        Assert.Equal(["Postgres für die Entwicklung", "Statische Website"], page.Table.Items.OfType<RunTemplate>().Select(template => template.Name));
        page.Toolbar.FilterIndex = 0;

        // "Als Vorlage speichern": the form filled from a spec
        window.ShowNewTemplate(new RunSpec { Image = "redis:7-alpine", Name = "cache", Ports = [new PortMapping { HostPort = 6379, ContainerPort = 6379 }] }, "cache");
        var form = page.Form;
        Settle(window);
        Assert.Same(form, page.Content);
        Assert.Equal("cache", form.NameBox.Text);
        Assert.Equal("redis:7-alpine", form.Editor.ImageBox.Text);
        Assert.False(form.DeleteButton.IsVisible);
        Save(window, "template-new");

        form.NameBox.Text = "Alpine-Shell";
        Click(form.SaveButton);
        WaitUntil(window, () => FieldError(form, "TemplateName") is not null);
        Assert.StartsWith("Eine Vorlage „Alpine-Shell“ gibt es schon", FieldError(form, "TemplateName"), StringComparison.Ordinal);

        form.NameBox.Text = "Redis";
        form.DescriptionBox.Text = "Ein Cache";
        Click(form.SaveButton);
        WaitUntil(window, () => page.Content != form);
        var saved = TemplateService.List().Single(template => template.Name == "Redis");
        Assert.Equal("redis:7-alpine", saved.Spec.Image);
        Assert.Equal(6379, Assert.Single(saved.Spec.Ports).HostPort);
        Assert.Equal(4, page.Table.Items.Count);
        Assert.Equal(saved.Id, (page.Table.SelectedItem as RunTemplate)?.Id);
        window.Close();
    }

    [AvaloniaFact]
    public void Running_a_template_opens_its_container()
    {
        using var data = new TestData();
        SampleData.Create();
        Connect();
        var window = Open();
        window.ShowTemplates();
        var page = window.TemplatesPage;
        Settle(window);
        page.Table.SelectedItem = page.Table.Items.OfType<RunTemplate>().Single(template => template.Name == "Postgres für die Entwicklung");
        Settle(window);
        Assert.True(page.RunButton.IsEnabled);
        Click(page.RunButton);
        var details = window.ContainersPage.Details;
        WaitUntil(window, () => details.Details?.Info.Name == "dev-postgres");
        Assert.Same(window.ContainersPage, window.CurrentPage);
        Assert.True(details.Details!.Info.IsRunning);
        Assert.Equal("postgres:16-alpine", details.Details.Info.Image);
        window.Close();
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    /// <summary>The demo engine is shown and answers.</summary>
    private static void Connect() => Task.Run(() => EngineService.ConnectOnceAsync()).GetAwaiter().GetResult();

    private static string? FieldError(Control root, string field) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root).OfType<MatFormField>()
            .FirstOrDefault(candidate => ThixDock.Controls.FormErrors.GetField(candidate) == field)?.Error;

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
}
