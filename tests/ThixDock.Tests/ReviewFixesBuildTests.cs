using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Models;
using ThixDock.Pages;

namespace ThixDock.Tests;

/// <summary>
/// The review fixes of building images: the snapshot's sample folder never takes over or deletes a folder of the user, the build form reads its
/// Dockerfile after a pause and off the UI thread (only the answer for what the fields still say shows), "# syntax=" is a note and no abort, and
/// COPY/ADD --chmod (like --link, --parents, --exclude) is a flag only BuildKit takes.
/// </summary>
public sealed class ReviewFixesBuildTests
{
    // ---- #22: the snapshot's sample folder is its own ------------------------------------------------------------------------

    [AvaloniaFact]
    public void The_snapshot_sample_never_overwrites_or_deletes_a_folder_that_was_there()
    {
        using var data = new TestData();
        var root = Directory.CreateDirectory(Path.Combine(data.Folder, "shared")).FullName;

        // a project of the user named like the sample, and even a folder named like the snapshot's own
        var project = Directory.CreateDirectory(Path.Combine(root, "shop-web")).FullName;
        File.WriteAllText(Path.Combine(project, "Dockerfile"), "FROM mine\n");
        var taken = Directory.CreateDirectory(Path.Combine(root, "thixdock-snapshot")).FullName;
        File.WriteAllText(Path.Combine(taken, "notes.txt"), "keep");

        var sample = Snapshot.SampleBuildFolder(root);
        Assert.Equal("shop-web", Path.GetFileName(sample));
        var own = Path.GetDirectoryName(sample)!;
        Assert.StartsWith("thixdock-snapshot-", Path.GetFileName(own), StringComparison.Ordinal);
        Assert.Equal(root, Path.GetDirectoryName(own));
        Assert.Contains("AS build", File.ReadAllText(Path.Combine(sample, "Dockerfile")), StringComparison.Ordinal);

        Snapshot.RemoveSampleFolders();
        Assert.False(Directory.Exists(own));
        Assert.Equal("FROM mine\n", File.ReadAllText(Path.Combine(project, "Dockerfile")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(taken, "notes.txt")));
        Assert.Equal(["shop-web", "thixdock-snapshot"], Directory.GetFileSystemEntries(root).Select(Path.GetFileName).Order());

        // a second removal removes nothing more
        Snapshot.RemoveSampleFolders();
        Assert.True(Directory.Exists(project));
        Assert.True(Directory.Exists(taken));
    }

    [AvaloniaFact]
    public void Where_nothing_is_taken_the_sample_keeps_its_fixed_path_and_goes_again()
    {
        using var data = new TestData();
        var root = Directory.CreateDirectory(Path.Combine(data.Folder, "shared")).FullName;
        var sample = Snapshot.SampleBuildFolder(root);
        Assert.Equal(Path.Combine(root, "thixdock-snapshot", "shop-web"), sample);

        Snapshot.RemoveSampleFolders();
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    // ---- #23: the snapshot test leaves nothing behind (UiTests.The_snapshot_draws_every_window_in_light_and_dark_at_its_natural_size
    //      renders with its own sample root and checks that it is empty afterwards; Render removes the samples in a finally) -----------

    // ---- #24: the build form reads its Dockerfile after a pause and in the background --------------------------------------------

    [AvaloniaFact]
    public void Typing_a_path_reads_the_Dockerfile_once_off_the_UI_thread()
    {
        using var data = new TestData();
        var folder = App(data, "FROM alpine AS base\nFROM base AS final\n", "app");
        var reads = new ConcurrentQueue<(string Folder, bool OnUiThread)>();
        BuildForm.ReadDockerfileForTests = (path, dockerfile) =>
        {
            reads.Enqueue((path, Dispatcher.UIThread.CheckAccess()));
            return ImageService.ReadDockerfile(path, dockerfile);
        };
        try
        {
            var (window, form) = Show();
            reads.Clear(); // the empty folder of the opened form

            // character by character, as a person types (a UNC path would ask the network for every one of them)
            for (var length = 1; length <= folder.Length; length++)
            {
                form.FolderBox.Text = folder[..length];
            }

            Assert.Empty(reads); // nothing is read while the person types
            Assert.False(form.TargetField.IsVisible);

            WaitForDockerfile(window, form);
            var read = Assert.Single(reads);
            Assert.Equal(folder, read.Folder);
            Assert.False(read.OnUiThread);
            Assert.True(form.TargetField.IsVisible);
            Assert.Equal(["Letzte Stufe", "base", "final"], form.TargetBox.Items.OfType<string>());
            window.Close();
        }
        finally
        {
            BuildForm.ReadDockerfileForTests = null;
        }
    }

    [AvaloniaFact]
    public void A_slow_answer_for_an_old_path_does_not_replace_the_newer_one()
    {
        using var data = new TestData();
        var slow = App(data, "FROM alpine AS old\n", "slow");
        var fast = App(data, "FROM alpine AS new\n", "fast");
        using var gate = new ManualResetEventSlim();
        var started = new ManualResetEventSlim();
        BuildForm.ReadDockerfileForTests = (path, dockerfile) =>
        {
            if (path == slow)
            {
                started.Set();
                gate.Wait(TimeSpan.FromSeconds(10)); // a share that does not answer
            }

            return ImageService.ReadDockerfile(path, dockerfile);
        };
        try
        {
            var (window, form) = Show();
            form.FolderBox.Text = slow;
            Settle(window);
            var slowRead = form.DockerfileRead;
            WaitUntil(window, () => started.IsSet);
            Assert.True(started.IsSet);
            Assert.False(slowRead.IsCompleted);

            // the window still answers while the old path is read; the person goes on to another folder
            form.FolderBox.Text = fast;
            WaitForDockerfile(window, form);
            Assert.Equal(["Letzte Stufe", "new"], form.TargetBox.Items.OfType<string>());

            gate.Set();
            WaitUntil(window, () => slowRead.IsCompleted);
            Settle(window);
            Assert.True(slowRead.IsCompleted);
            Assert.Equal(["Letzte Stufe", "new"], form.TargetBox.Items.OfType<string>());
            window.Close();
        }
        finally
        {
            gate.Set();
            started.Dispose();
            BuildForm.ReadDockerfileForTests = null;
        }
    }

    // ---- #25: "# syntax=" is a note, no abort --------------------------------------------------------------------------------

    [Fact]
    public void A_syntax_directive_is_no_BuildKit_feature()
    {
        var syntaxOnly = ImageService.ParseDockerfile("# syntax=docker/dockerfile:1\nFROM alpine\nRUN echo hi\n");
        Assert.Null(syntaxOnly.BuildKitFeature);
        Assert.True(syntaxOnly.HasSyntaxDirective);

        // the instruction that really fails is named, not the harmless line above it
        var mount = ImageService.ParseDockerfile("# syntax=docker/dockerfile:1\nFROM alpine\nRUN --mount=type=cache,target=/root/.cache pip install x\n");
        Assert.Equal("RUN --mount", mount.BuildKitFeature);
        Assert.True(mount.HasSyntaxDirective);

        Assert.False(ImageService.ParseDockerfile("FROM alpine\n").HasSyntaxDirective);
        Assert.False(ImageService.ParseDockerfile("FROM alpine\n# syntax=docker/dockerfile:1\n").HasSyntaxDirective); // no directive below an instruction
        Assert.False(DockerfileFacts.None.HasSyntaxDirective);
    }

    [AvaloniaFact]
    public void The_form_notes_a_syntax_directive_and_warns_only_of_what_fails()
    {
        using var data = new TestData();
        var syntax = App(data, "# syntax=docker/dockerfile:1\nFROM alpine\nCOPY . /app\n", "syntax");
        var chmod = App(data, "# syntax=docker/dockerfile:1\nFROM alpine\nCOPY --chmod=755 run.sh /run.sh\n", "chmod");
        var (window, form) = Show();
        Assert.Contains("„# syntax=“ übergeht er", form.BuilderNote.Text, StringComparison.Ordinal);
        Assert.Contains("--chmod", form.BuilderNote.Text, StringComparison.Ordinal);

        form.FolderBox.Text = syntax;
        WaitForDockerfile(window, form);
        Assert.True(form.FeatureWarning.IsVisible);
        Assert.Equal(InfoSeverity.Info, form.FeatureWarning.Severity);
        Assert.Contains("übergeht", form.FeatureWarning.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("bricht", form.FeatureWarning.Text, StringComparison.Ordinal);

        form.FolderBox.Text = chmod;
        WaitForDockerfile(window, form);
        Assert.Equal(InfoSeverity.Warning, form.FeatureWarning.Severity);
        Assert.Contains("„COPY --chmod“", form.FeatureWarning.Text, StringComparison.Ordinal);
        Assert.Contains("bricht dort ab", form.FeatureWarning.Text, StringComparison.Ordinal);
        window.Close();
    }

    // ---- #26: the flags of COPY/ADD only BuildKit takes ----------------------------------------------------------------------

    [Theory]
    [InlineData("FROM alpine\nCOPY --chmod=755 a /a\n", "COPY --chmod")]
    [InlineData("FROM alpine\nADD --chown=1 --chmod=644 a /a\n", "ADD --chmod")]
    [InlineData("FROM alpine\ncopy --CHMOD=0755 a /a\n", "COPY --chmod")]
    [InlineData("FROM alpine\nCOPY --link a /a\n", "COPY --link")]
    [InlineData("FROM alpine\nCOPY --parents ./x/a /a/\n", "COPY --parents")]
    [InlineData("FROM alpine\nCOPY --exclude=*.md . /app\n", "COPY --exclude")]
    [InlineData("FROM alpine\nADD --checksum=sha256:abc https://example.com/x /x\n", "ADD --checksum")]
    [InlineData("FROM alpine\nCOPY --chown=app:app . /app\n", null)]
    [InlineData("FROM alpine AS build\nFROM alpine\nCOPY --from=build /a /a\n", null)]
    public void COPY_and_ADD_flags_only_BuildKit_takes_are_found(string dockerfile, string? feature) =>
        Assert.Equal(feature, ImageService.ParseDockerfile(dockerfile).BuildKitFeature);

    // ---- helpers ---------------------------------------------------------------------------------------------------------------

    private static string App(TestData data, string dockerfile, string name)
    {
        var folder = Path.Combine(data.Folder, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Dockerfile"), dockerfile);
        return folder;
    }

    private static (Window Window, BuildForm Form) Show()
    {
        var form = new BuildForm();
        var window = new Window { Content = form, Width = 1000, Height = 800 };
        window.Show();
        form.Load();
        WaitForDockerfile(window, form);
        return (window, form);
    }

    private static void WaitForDockerfile(Window window, BuildForm form)
    {
        Settle(window);
        WaitUntil(window, () => form.DockerfileRead.IsCompleted);
        Settle(window);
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
}
