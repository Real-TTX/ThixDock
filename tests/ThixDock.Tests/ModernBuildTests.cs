using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MatDesktop;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;
using ThixDock.Pages;

namespace ThixDock.Tests;

/// <summary>
/// "Image bauen" with build arguments, a stage, a platform, labels, pull and no cache: what a Dockerfile tells (stages, what only BuildKit can do),
/// the checks of the business layer and their fields, the permission check, the address the engine gets (recorded by the demo engine), the builder
/// that runs, and the form driven like a user would.
/// </summary>
public sealed class ModernBuildTests
{
    private const string MultiStage = """
        # syntax=docker/dockerfile:1
        ARG NODE_VERSION=22
        FROM node:${NODE_VERSION}-alpine AS deps
        COPY package.json .
        FROM --platform=$BUILDPLATFORM node:22-alpine as Build
        RUN npm ci \
            && npm run build
        FROM nginx:1.27-alpine
        COPY --from=build /app/dist /usr/share/nginx/html
        """;

    // ---- What a Dockerfile tells ------------------------------------------------------------------------------------------

    [Fact]
    public void The_stages_of_a_Dockerfile_are_its_FROM_AS_names_in_order()
    {
        var facts = ImageService.ParseDockerfile(MultiStage);
        Assert.Equal(["deps", "Build"], facts.Stages);
        Assert.Null(facts.BuildKitFeature); // "# syntax=" only picks BuildKit's frontend: the classic builder passes over it
        Assert.True(facts.HasSyntaxDirective);

        Assert.Empty(ImageService.ParseDockerfile("FROM alpine:3.21\nRUN echo hi\n").Stages);
        Assert.Null(ImageService.ParseDockerfile("FROM alpine:3.21\nRUN echo hi\n").BuildKitFeature);

        // an instruction over several lines, comments in between, the escape character of Windows Dockerfiles, a stage named twice
        var continued = ImageService.ParseDockerfile("FROM \\\n  alpine:3.21 \\\n# a comment\n  AS base\nFROM base AS BASE\nFROM base AS test\n");
        Assert.Equal(["base", "test"], continued.Stages);
        var windows = ImageService.ParseDockerfile("# escape=`\r\nFROM mcr.microsoft.com/windows/nanoserver `\r\n  AS win\r\nRUN dir c:\\\r\n");
        Assert.Equal(["win"], windows.Stages);
        Assert.Null(windows.BuildKitFeature);
    }

    [Theory]
    [InlineData("FROM alpine\nRUN --mount=type=cache,target=/root/.cache pip install x\n", "RUN --mount")]
    [InlineData("FROM alpine\nRUN --network=none make\n", "RUN --network")]
    [InlineData("FROM alpine\nCOPY --link app /app\n", "COPY --link")]
    [InlineData("FROM alpine\nADD --checksum=sha256:abc https://example.com/x /x\n", "ADD --checksum")]
    [InlineData("FROM alpine\nRUN <<EOF\napk add curl\nEOF\n", "Heredocs (<<EOF)")]
    [InlineData("#syntax=docker/dockerfile:1.7\nFROM alpine\n", null)]
    [InlineData("FROM alpine\nRUN cat <<<\"text\"\nCOPY --chown=app . /app\n", null)]
    [InlineData("FROM alpine\n# syntax=docker/dockerfile:1 (no directive below an instruction)\n", null)]
    public void What_only_BuildKit_can_do_is_found(string dockerfile, string? feature) =>
        Assert.Equal(feature, ImageService.ParseDockerfile(dockerfile).BuildKitFeature);

    [Fact]
    public void The_lines_of_a_heredoc_are_no_instructions()
    {
        var facts = ImageService.ParseDockerfile("FROM alpine AS one\nRUN <<-SCRIPT\n\tFROM alpine AS nothing\n\tSCRIPT\nFROM alpine AS two\n");
        Assert.Equal(["one", "two"], facts.Stages);
    }

    [Fact]
    public void A_folder_without_a_Dockerfile_tells_nothing()
    {
        using var data = new TestData();
        Assert.Same(DockerfileFacts.None, ImageService.ReadDockerfile("", "Dockerfile"));
        Assert.Same(DockerfileFacts.None, ImageService.ReadDockerfile(data.Folder, "Dockerfile"));
        Assert.Same(DockerfileFacts.None, ImageService.ReadDockerfile(Path.Combine(data.Folder, "missing"), "Dockerfile"));
        var folder = App(data, MultiStage);
        Assert.Equal(["deps", "Build"], ImageService.ReadDockerfile(folder, "  ").Stages);
    }

    // ---- The checks of the business layer ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("", "Tag")]
    [InlineData("app@sha256:0123456789012345678901234567890123456789012345678901234567890123", "Tag")]
    [InlineData("sha256:0123456789012345678901234567890123456789012345678901234567890123", "Tag")]
    public void A_tag_is_a_name_with_a_version_never_a_digest(string tag, string field)
    {
        using var data = new TestData();
        var folder = App(data, MultiStage);
        Assert.Equal(field, Assert.Throws<BusinessException>(() => ImageService.CheckBuild(new BuildInput(folder, tag))).Field);
    }

    [Fact]
    public void The_stage_must_be_one_of_the_Dockerfile()
    {
        using var data = new TestData();
        var folder = App(data, MultiStage);
        Assert.Equal("Build", ImageService.CheckBuild(new BuildInput(folder, "app:1", Target: " Build ")).Target);
        Assert.Equal("BUILD", ImageService.CheckBuild(new BuildInput(folder, "app:1", Target: "BUILD")).Target);

        var unknown = Assert.Throws<BusinessException>(() => ImageService.CheckBuild(new BuildInput(folder, "app:1", Target: "release")));
        Assert.Equal(nameof(BuildInput.Target), unknown.Field);
        Assert.Contains("„deps“, „Build“", unknown.Message, StringComparison.Ordinal);
        Assert.Equal(nameof(BuildInput.Target), Assert.Throws<BusinessException>(() => ImageService.CheckBuild(new BuildInput(folder, "app:1", Target: "two words"))).Field);

        var single = App(data, "FROM alpine\n", "single");
        Assert.Contains("keine Stufe mit Namen", Assert.Throws<BusinessException>(() => ImageService.CheckBuild(new BuildInput(single, "app:1", Target: "deps"))).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("linux/amd64", "linux/amd64")]
    [InlineData(" Linux/ARM64 ", "linux/arm64")]
    [InlineData("linux/arm/v7", "linux/arm/v7")]
    [InlineData("", "")]
    public void A_platform_is_one_Docker_knows(string platform, string expected)
    {
        using var data = new TestData();
        Assert.Equal(expected, ImageService.CheckBuild(new BuildInput(App(data, MultiStage), "app:1", Platform: platform)).Platform);
    }

    [Theory]
    [InlineData("windows/amd64")]
    [InlineData("amd64")]
    [InlineData("linux/amd64,linux/arm64")]
    public void Another_platform_is_refused_at_its_field(string platform)
    {
        using var data = new TestData();
        var error = Assert.Throws<BusinessException>(() => ImageService.CheckBuild(new BuildInput(App(data, MultiStage), "app:1", Platform: platform)));
        Assert.Equal(nameof(BuildInput.Platform), error.Field);
    }

    [Fact]
    public void Build_arguments_and_labels_leave_out_empty_rows_and_refuse_wrong_names()
    {
        using var data = new TestData();
        var folder = App(data, MultiStage);
        var request = ImageService.CheckBuild(new BuildInput(folder, "app:1",
            BuildArgs: [new("NODE_VERSION", "22"), new("", ""), new("_private2", "a b")],
            Labels: [new("org.opencontainers.image.version", "1.0"), new(" ", " ")]));
        Assert.Equal(new Dictionary<string, string> { ["NODE_VERSION"] = "22", ["_private2"] = "a b" }, request.BuildArgs);
        Assert.Equal(new Dictionary<string, string> { ["org.opencontainers.image.version"] = "1.0" }, request.Labels);
        Assert.Equal(BuilderKind.Classic, request.Builder);

        foreach (var wrong in new[] { "1ST", "MY-ARG", "with space", "A=B" })
        {
            var error = Assert.Throws<BusinessException>(() => ImageService.CheckBuild(new BuildInput(folder, "app:1", BuildArgs: [new(wrong, "x")])));
            Assert.Equal(nameof(BuildInput.BuildArgs), error.Field);
        }

        Assert.Equal(nameof(BuildInput.BuildArgs), Assert.Throws<BusinessException>(() => ImageService.CheckBuild(new BuildInput(folder, "app:1", BuildArgs: [new("A", "1"), new("A", "2")]))).Field);
        Assert.Equal(nameof(BuildInput.BuildArgs), Assert.Throws<BusinessException>(() => ImageService.CheckBuild(new BuildInput(folder, "app:1", BuildArgs: [new("", "value")]))).Field);
        Assert.Equal(nameof(BuildInput.Labels), Assert.Throws<BusinessException>(() => ImageService.CheckBuild(new BuildInput(folder, "app:1", Labels: [new("my label", "x")]))).Field);
    }

    [Fact]
    public async Task A_read_only_engine_builds_nothing()
    {
        using var data = new TestData();
        var folder = App(data, MultiStage);
        AccessPolicy.UsePolicyReaderForTests(name => name == "ReadOnlyEngines");
        var refused = await Assert.ThrowsAsync<BusinessException>(() => ImageService.BuildAsync(new BuildInput(folder, "app:1")));
        Assert.Contains("ReadOnlyEngines", refused.Message, StringComparison.Ordinal);
        Assert.Null(DemoEngine.Shared.LastBuild);
    }

    // ---- What the engine gets ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_engine_gets_the_stage_the_platform_the_arguments_and_the_labels()
    {
        using var data = new TestData();
        var folder = App(data, MultiStage);
        Directory.CreateDirectory(Path.Combine(folder, "docker"));
        File.WriteAllText(Path.Combine(folder, "docker", "Dockerfile.prod"), MultiStage);
        var lines = new List<string>();
        var id = await ImageService.BuildAsync(new BuildInput(folder, "shop-web:2.0", @".\docker\Dockerfile.prod", Target: "deps", Platform: "linux/arm64",
            BuildArgs: [new("NODE_VERSION", "20"), new("GREETING", "Grüß \"dich\" & tschüss")], Labels: [new("team", "shop")], Pull: true, NoCache: true), lines.Add);
        Assert.StartsWith("sha256:", id, StringComparison.Ordinal);
        Assert.Contains("Successfully tagged shop-web:2.0", lines);

        var query = DemoEngine.Shared.LastBuild!;
        Assert.Equal("shop-web:2.0", query["t"]);
        Assert.Equal("docker/Dockerfile.prod", query["dockerfile"]);
        Assert.Equal("deps", query["target"]);
        Assert.Equal("linux/arm64", query["platform"]);
        Assert.Equal("true", query["pull"]);
        Assert.Equal("true", query["nocache"]);
        Assert.False(query.ContainsKey("version")); // the classic builder: Docker's default
        Assert.Equal(new Dictionary<string, string> { ["NODE_VERSION"] = "20", ["GREETING"] = "Grüß \"dich\" & tschüss" },
            JsonSerializer.Deserialize<Dictionary<string, string>>(query["buildargs"]));
        Assert.Equal(new Dictionary<string, string> { ["team"] = "shop" }, JsonSerializer.Deserialize<Dictionary<string, string>>(query["labels"]));
        Assert.Contains(await ImageService.ListAsync(), image => image.Tags.Contains("shop-web:2.0"));
    }

    [Fact]
    public async Task A_plain_build_sends_only_what_differs_from_Dockers_defaults()
    {
        using var data = new TestData();
        await ImageService.BuildAsync(new BuildInput(App(data, "FROM alpine\n"), "plain:1"));
        Assert.Equal(["t", "dockerfile", "rm", "forcerm"], DemoEngine.Shared.LastBuild!.Keys);
    }

    [Fact]
    public void BuildKit_is_asked_for_with_version_2()
    {
        var empty = new Dictionary<string, string>();
        var classic = new BuildRequest("app:1", "Dockerfile", "", "", empty, empty, false, false, BuilderKind.Classic);
        Assert.Equal("build?t=app%3A1&dockerfile=Dockerfile&rm=true&forcerm=true", DockerClient.BuildPath(classic));
        Assert.Equal("build?t=app%3A1&dockerfile=Dockerfile&rm=true&forcerm=true&version=2", DockerClient.BuildPath(classic with { Builder = BuilderKind.BuildKit }));
        Assert.Equal(BuilderKind.Classic, ImageService.Builder);
    }

    // ---- The form ---------------------------------------------------------------------------------------------------------

    [AvaloniaFact]
    public void The_form_offers_the_stages_and_builds_with_arguments_labels_and_platform()
    {
        using var data = new TestData();
        Connect();
        var single = App(data, "FROM alpine:3.21\nCMD [\"sh\"]\n", "single");
        var folder = App(data, MultiStage);
        var window = Open();
        window.ShowImages();
        var page = window.ImagesPage;
        WaitUntil(window, () => page.Rows.Count > 0);
        page.ShowBuild();
        var form = page.BuildForm;
        Settle(window);
        Assert.False(form.TargetField.IsVisible);
        Assert.Contains("klassische Builder", form.BuilderNote.Text, StringComparison.Ordinal);
        Assert.Equal(["Plattform der Engine", "linux/amd64", "linux/arm64"], form.PlatformBox.Items.OfType<string>());

        form.FolderBox.Text = single;
        WaitForDockerfile(window, form);
        Assert.False(form.TargetField.IsVisible);
        Assert.False(form.FeatureWarning.IsVisible);

        form.FolderBox.Text = folder;
        WaitForDockerfile(window, form);
        Assert.True(form.TargetField.IsVisible);
        Assert.Equal(["Letzte Stufe", "deps", "Build"], form.TargetBox.Items.OfType<string>());
        Assert.True(form.FeatureWarning.IsVisible); // a note only: the classic builder passes over "# syntax="
        Assert.Equal(ThixDock.Controls.InfoSeverity.Info, form.FeatureWarning.Severity);
        Assert.Contains("„# syntax=“", form.FeatureWarning.Text, StringComparison.Ordinal);

        form.TagBox.Text = "shop-web:2.0";
        form.TargetBox.SelectedItem = "Build";
        form.PlatformBox.SelectedItem = "linux/arm64";
        form.NoCacheBox.IsChecked = true;
        form.BuildArgs.Values = [new EnvironmentVariable("NODE_VERSION", "20")];
        form.Labels.Values = [new EnvironmentVariable("team", "shop")];
        Save(window, "image-build-general");
        Click(form.BuildButton);
        WaitUntil(window, () => form.Built is not null);
        Assert.Equal("shop-web:2.0", form.Built);
        Assert.Same(form.OutputTab, form.Tabs.SelectedItem);
        Assert.Contains("Successfully tagged shop-web:2.0", form.Output.Text, StringComparison.Ordinal);
        var query = DemoEngine.Shared.LastBuild!;
        Assert.Equal("Build", query["target"]);
        Assert.Equal("linux/arm64", query["platform"]);
        Assert.Equal("true", query["nocache"]);
        Assert.False(query.ContainsKey("pull"));
        Assert.Contains("NODE_VERSION", query["buildargs"], StringComparison.Ordinal);
        Assert.Contains("team", query["labels"], StringComparison.Ordinal);
        Save(window, "image-build-output");

        // another Dockerfile without that stage: the choice goes back to the last stage
        form.FolderBox.Text = single;
        WaitForDockerfile(window, form);
        Assert.Equal("", form.Read().Target);
        window.Close();
    }

    [AvaloniaFact]
    public void A_wrong_build_argument_shows_at_its_field_on_its_tab()
    {
        using var data = new TestData();
        Connect();
        var folder = App(data, "FROM alpine:3.21\nARG VERSION\n");
        var window = Open();
        window.ShowImages();
        var page = window.ImagesPage;
        WaitUntil(window, () => page.Rows.Count > 0);
        page.ShowBuild();
        var form = page.BuildForm;
        Settle(window);
        form.FolderBox.Text = folder;
        form.TagBox.Text = "app:1";
        form.BuildArgs.Values = [new EnvironmentVariable("MY-VERSION", "1")];
        Click(form.BuildButton);
        WaitUntil(window, () => FieldError(form, nameof(BuildInput.BuildArgs)) is not null);
        Assert.Equal("Argumente", Assert.IsType<TabItem>(form.Tabs.SelectedItem).Header);
        Assert.Contains("„MY-VERSION“", FieldError(form, nameof(BuildInput.BuildArgs)), StringComparison.Ordinal);
        Assert.False(form.OutputTab.IsVisible);
        Assert.Null(DemoEngine.Shared.LastBuild);
        Save(window, "image-build-arguments");
        window.Close();
    }

    [AvaloniaFact]
    public void A_Dockerfile_with_RUN_mount_is_warned_of_and_two_forms_keep_their_own_stages()
    {
        using var data = new TestData();
        var cached = App(data, "FROM python:3.13 AS base\nRUN --mount=type=cache,target=/root/.cache pip install flask\n", "cached");
        var staged = App(data, MultiStage);
        var first = new BuildForm();
        var second = new BuildForm();
        var window = new Window { Content = new StackPanel { Children = { first, second } } };
        window.Show();
        first.Load();
        second.Load();
        first.FolderBox.Text = cached;
        second.FolderBox.Text = staged;
        WaitForDockerfile(window, first);
        WaitForDockerfile(window, second);
        Assert.Contains("„RUN --mount“", first.FeatureWarning.Text, StringComparison.Ordinal);
        Assert.Equal(["Letzte Stufe", "base"], first.TargetBox.Items.OfType<string>());
        Assert.Equal(["Letzte Stufe", "deps", "Build"], second.TargetBox.Items.OfType<string>());
        window.Close();
    }

    // ---- helpers (as in ImagesPageTests) ------------------------------------------------------------------------------------

    /// <summary>A folder with a Dockerfile and a file of the app (in the test's own data folder).</summary>
    private static string App(TestData data, string dockerfile, string name = "app")
    {
        var folder = Path.Combine(data.Folder, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Dockerfile"), dockerfile);
        File.WriteAllText(Path.Combine(folder, "package.json"), "{}");
        return folder;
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

    /// <summary>Waits until the form has read its Dockerfile (it reads after a pause and in the background).</summary>
    private static void WaitForDockerfile(Window window, BuildForm form)
    {
        Settle(window);
        WaitUntil(window, () => form.DockerfileRead.IsCompleted);
        Settle(window);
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
        if (Environment.GetEnvironmentVariable("THIXDOCK_SCREENSHOTS") is not { } folder)
        {
            return;
        }

        Directory.CreateDirectory(folder);
        frame.Save(Path.Combine(folder, $"{name}.png"));
    }
}
