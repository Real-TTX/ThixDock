using System.Collections.Concurrent;
using System.Formats.Tar;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ThixDock.Controls;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;
using ThixDock.Pages;

namespace ThixDock.Tests;

/// <summary>
/// The review fixes of the files of containers and volumes: paths of the engine's names kept as they are (" ", "a\b"; "." and ".." refused), the
/// list script that never shows a failure as an empty folder, helpers of another ThixDock never removed (and never pruned), macOS shows a bind
/// folder in Finder instead of starting a bundle, a download or export that fails keeps the file that was there, a write error of this computer
/// is no "engine unreachable", the bind folders are checked away from the UI thread, and the actions of a volume page stay with their volume.
/// </summary>
public sealed class ReviewFixesFilesTests
{
    // ---- #1: paths of the engine's names --------------------------------------------------------------------------------------

    [Fact]
    public void A_path_built_from_the_engines_names_keeps_them_and_refuses_dot_segments()
    {
        Assert.Equal("/app/data/ ", ContainerFileService.Combine("/app/data", " "));
        Assert.Equal(@"/app/logs\app.log", ContainerFileService.Combine("/app", @"logs\app.log"));
        Assert.Equal("/x", ContainerFileService.Combine("/", "x"));
        Assert.Equal("/app/data/ ", ContainerFileService.EnginePath("/app/data/ "));
        Assert.Equal(@"/app/old\..", ContainerFileService.EnginePath(@"/app/old\.."));
        Assert.Equal("/a/b", ContainerFileService.EnginePath("//a//b/"));
        Assert.Equal("/", ContainerFileService.EnginePath(""));
        Assert.Throws<BusinessException>(() => ContainerFileService.EnginePath("/app/data/x/.."));
        Assert.Throws<BusinessException>(() => ContainerFileService.EnginePath("/app/./data"));
        Assert.Equal("/app/data", ContainerFileService.Parent("/app/data/ "));

        var entries = ContainerFileService.ParseListing("81a4|1|1764512000| \n81a4|1|1764512000|old\\..\n", "/app/data");
        Assert.Equal(["/app/data/ ", @"/app/data/old\.."], entries.Select(entry => entry.Path));

        // what a person types is still cleaned up
        Assert.Equal("/etc/hosts", ContainerFileService.NormalizePath(@" \etc\nginx\..\hosts "));
    }

    [Fact]
    public async Task Deleting_a_file_named_with_a_space_deletes_only_that_file_never_its_folder()
    {
        using var data = new TestData();
        var web = await IdOf("shop-web-1");
        await PutAsync(web, "/tmp", ("keep/ ", "nur ein Leerzeichen\n"), ("keep/other.txt", "bleibt\n"));

        var keep = await ContainerFileService.ListAsync(web, "/tmp/keep");
        var space = keep.Entries.Single(entry => entry.Name == " ");
        Assert.Equal("/tmp/keep/ ", space.Path);

        await ContainerFileService.DeleteAsync(web, space.Path);

        var after = await ContainerFileService.ListAsync(web, "/tmp/keep");
        Assert.Equal(["other.txt"], after.Entries.Select(entry => entry.Name));
        await Assert.ThrowsAsync<BusinessException>(() => ContainerFileService.DeleteAsync(web, "/tmp/keep/x/.."));
        Assert.Contains((await ContainerFileService.ListAsync(web, "/tmp")).Entries, entry => entry.Name == "keep");
    }

    // ---- #2: the list script ----------------------------------------------------------------------------------------------------

    [Fact]
    public void The_list_script_lists_big_folders_in_portions_and_passes_on_failures()
    {
        Assert.Contains("find . -mindepth 1 -maxdepth 1 -exec stat -c '%f|%s|%Y|%n' -- {} +", ContainerFileService.ListScript, StringComparison.Ordinal);
        Assert.Contains("[ -r . ] || exit 4", ContainerFileService.ListScript, StringComparison.Ordinal);
        Assert.Contains("command -v stat >/dev/null 2>&1 || exit 127", ContainerFileService.ListScript, StringComparison.Ordinal);
        Assert.Contains("[ $s -ge 126 ] && exit $s", ContainerFileService.ListScript, StringComparison.Ordinal);
    }

    [Fact]
    public void What_the_list_script_answers_is_never_an_empty_folder_for_a_failure()
    {
        // find writes "./name"
        var listed = ContainerFileService.ReadListing(new ExecOutput(0, "41ed|4096|1764512345|./conf.d\n81a4|643|1764512000|./nginx.conf\n", ""), "/etc/nginx");
        Assert.Equal(["/etc/nginx/conf.d", "/etc/nginx/nginx.conf"], listed!.Select(entry => entry.Path));

        // a folder without read rights
        Assert.Contains("Leserechte", Assert.Throws<BusinessException>(() => ContainerFileService.ReadListing(new ExecOutput(4, "", ""), "/root")).Message, StringComparison.Ordinal);

        // no stat, or a stat that could not start (too many names for one command line): the archive is read instead
        Assert.Null(ContainerFileService.ReadListing(new ExecOutput(127, "", ""), "/srv"));
        Assert.Null(ContainerFileService.ReadListing(new ExecOutput(126, "", ""), "/var/lib/php/sessions"));

        // entries deleted between find and stat: the others are the listing
        var busy = ContainerFileService.ReadListing(new ExecOutput(1, "81a4|10|1764512000|./sess_a\n", "stat: can't stat './sess_b': No such file or directory\n"), "/tmp");
        Assert.Equal(["sess_a"], busy!.Select(entry => entry.Name));

        // any other failure is an error
        Assert.Throws<BusinessException>(() => ContainerFileService.ReadListing(new ExecOutput(1, "81a4|10|1764512000|./a\n", "stat: can't stat './b': Permission denied\n"), "/tmp"));
        Assert.Throws<BusinessException>(() => ContainerFileService.ReadListing(new ExecOutput(1, "", "find: unrecognized: -mindepth\n"), "/tmp"));
    }

    // ---- #3: helpers of another ThixDock ------------------------------------------------------------------------------------------

    [Fact]
    public void Only_own_idle_helpers_and_old_stopped_foreign_ones_count_as_left_behind()
    {
        var now = DateTimeOffset.UtcNow;
        ContainerInfo Helper(string? owner, ContainerState state, TimeSpan age) => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            State = state,
            Created = now - age,
            Labels = owner is null
                ? new Dictionary<string, string> { [VolumeService.HelperLabel] = "true" }
                : new Dictionary<string, string> { [VolumeService.HelperLabel] = "true", [VolumeService.HelperOwnerLabel] = owner },
        };

        Assert.True(VolumeService.IsLeftover(Helper(VolumeService.InstanceId, ContainerState.Created, TimeSpan.FromMinutes(1)), activeHere: false, now));
        Assert.False(VolumeService.IsLeftover(Helper(VolumeService.InstanceId, ContainerState.Created, TimeSpan.FromMinutes(1)), activeHere: true, now));

        // another ThixDock: an export (created, never started) or a clone (running) of hours is in use
        Assert.False(VolumeService.IsLeftover(Helper("other", ContainerState.Created, TimeSpan.FromHours(5)), activeHere: false, now));
        Assert.False(VolumeService.IsLeftover(Helper("other", ContainerState.Running, TimeSpan.FromDays(3)), activeHere: false, now));
        Assert.True(VolumeService.IsLeftover(Helper("other", ContainerState.Exited, TimeSpan.FromDays(2)), activeHere: false, now));
        Assert.True(VolumeService.IsLeftover(Helper(null, ContainerState.Created, TimeSpan.FromDays(2)), activeHere: false, now));
        Assert.False(VolumeService.IsLeftover(Helper(null, ContainerState.Exited, TimeSpan.FromHours(1)), activeHere: false, now));
    }

    [Fact]
    public async Task A_helper_another_thixdock_uses_survives_browsing_and_container_prune()
    {
        using var data = new TestData();
        await ImageService.PullAsync(VolumeService.HelperImage);
        var body = new JsonObject
        {
            ["Image"] = VolumeService.HelperImage,
            ["Cmd"] = new JsonArray("true"),
            ["Labels"] = new JsonObject { [VolumeService.HelperLabel] = "true", [VolumeService.HelperOwnerLabel] = "another-thixdock" },
            ["HostConfig"] = new JsonObject { ["Binds"] = new JsonArray("shop_uploads:/v:ro") },
        };
        await EngineService.UseAsync(client => client.CreateContainerAsync("foreign-export", body, CancellationToken.None));

        await VolumeService.ListFilesAsync("mailpit-data", "/");
        Assert.Contains("foreign-export", DemoEngine.Shared.ContainerNames);

        await ContainerService.PruneAsync();
        Assert.Contains("foreign-export", DemoEngine.Shared.ContainerNames);
        Assert.DoesNotContain("adminer", DemoEngine.Shared.ContainerNames); // the stopped containers of the engine are pruned
    }

    // ---- #4: Finder never starts a bundle -----------------------------------------------------------------------------------

    [Fact]
    public void A_bind_folder_is_shown_in_finder_on_macos_and_opened_in_explorer_elsewhere()
    {
        using var data = new TestData();
        var bundle = Path.Combine(data.Folder, "Tool.app");
        Directory.CreateDirectory(bundle);

        ContainerFileService.ShowHostPath(bundle, isDirectory: true, macOS: true);
        ContainerFileService.ShowHostPath(bundle, isDirectory: true, macOS: false);
        Assert.Equal([("reveal", bundle), ("open", bundle)], data.Actions);

        data.Actions.Clear();
        ContainerFileService.OpenHostPath(new ContainerMount("bind", "", bundle, "/opt/tool", ReadOnly: false));
        Assert.Equal([(OperatingSystem.IsMacOS() ? "reveal" : "open", bundle)], data.Actions);
    }

    // ---- #5 and #6: the file of this computer ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_download_that_fails_keeps_the_file_that_was_there_and_leaves_no_half_one()
    {
        using var data = new TestData();
        var web = await IdOf("shop-web-1");
        var target = Path.Combine(data.Folder, "backup.tar.gz");
        File.WriteAllText(target, "die alte Sicherung");

        await Assert.ThrowsAsync<BusinessException>(() => ContainerFileService.WriteLocalFileAsync(target, async stream =>
        {
            await stream.WriteAsync("halb"u8.ToArray());
            await EngineService.UseAsync(client => client.GetArchiveAsync(web, "/does/not/exist", (tar, token) => tar.CopyToAsync(stream, token), CancellationToken.None));
        }));
        Assert.Equal("die alte Sicherung", File.ReadAllText(target));
        Assert.False(File.Exists(target + ContainerFileService.PartSuffix));

        // a volume export that works replaces it, with nothing left beside it
        await VolumeService.ExportAsync("shop_uploads", target);
        Assert.NotEqual("die alte Sicherung", File.ReadAllText(target, Encoding.Latin1));
        Assert.Equal([target], Directory.GetFiles(data.Folder, "backup*"));
        var file = Path.Combine(data.Folder, "nginx.conf");
        File.WriteAllText(file, "alt");
        await ContainerFileService.DownloadAsync(web, "/etc/nginx/nginx.conf", file);
        Assert.StartsWith("user  nginx;", File.ReadAllText(file), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_write_error_of_this_computer_is_no_engine_that_does_not_answer()
    {
        using var data = new TestData();
        var web = await IdOf("shop-web-1");

        // inside the engine's call the error stays a write error (UseAsync would make an IOException "nicht erreichbar" and kick the engine)
        var failing = new LocalWriteStream(new FullDisk());
        await Assert.ThrowsAsync<LocalWriteException>(() => EngineService.UseAsync(client =>
            client.GetArchiveAsync(web, "/etc/nginx", (tar, token) => tar.CopyToAsync(failing, token), CancellationToken.None)));

        var target = Path.Combine(data.Folder, "nginx.tar");
        var refused = await Assert.ThrowsAsync<BusinessException>(() => ContainerFileService.WriteLocalFileAsync(target, _ =>
            EngineService.UseAsync(client => client.GetArchiveAsync(web, "/etc/nginx", (tar, token) => tar.CopyToAsync(failing, token), CancellationToken.None))));
        Assert.Contains("lässt sich nicht schreiben", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Auf dem Datenträger ist nicht genug Speicherplatz", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("erreichbar", refused.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ContainerFileService.PartSuffix));
    }

    // ---- #7: the bind folders away from the UI thread ----------------------------------------------------------------------------

    [AvaloniaFact]
    public void The_details_check_the_bind_folders_away_from_the_ui_thread()
    {
        using var data = new TestData();
        Connect();
        var site = Path.Combine(data.Folder, "site");
        Directory.CreateDirectory(site);
        var id = Run(() => ContainerService.RunAsync(new RunSpec
        {
            Image = "nginx:1.27-alpine",
            Name = "site",
            Mounts = [new MountSpec { Kind = MountKind.Bind, Source = site, Target = "/usr/share/nginx/html" }],
        }));
        var onUiThread = new ConcurrentBag<bool>();
        ContainerFileService.ExistsForTests = path =>
        {
            onUiThread.Add(Dispatcher.UIThread.CheckAccess());
            return Directory.Exists(path) || File.Exists(path);
        };
        try
        {
            var window = Open();
            window.ShowContainers(id);
            var details = window.ContainersPage.Details;
            WaitUntil(window, () => details.MountLinks.Count == 1);
            var folder = Assert.Single(details.MountLinks);
            Click(folder);
            WaitUntil(window, () => data.Actions.Count > 0);
            Assert.NotEmpty(data.Actions);
            Assert.NotEmpty(onUiThread);
            Assert.DoesNotContain(true, onUiThread);
            window.Close();
        }
        finally
        {
            ContainerFileService.ExistsForTests = null;
        }
    }

    // ---- #27: the actions of a volume page stay with their volume ----------------------------------------------------------------

    [AvaloniaFact]
    public void Emptying_a_volume_that_ends_after_the_page_moved_on_never_reports_on_the_other_volume()
    {
        using var data = new TestData();
        Connect();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DemoEngine.Shared.HoldWaitForTests = hold;
        try
        {
            var window = Open();
            window.ShowVolumes("shop_uploads");
            var details = window.VolumesPage.Details;
            WaitUntil(window, () => details.Details?.Volume.Name == "shop_uploads");
            Click(details.EmptyButton);
            Answer(window, "broom");
            WaitUntil(window, () => details.IsBusy);
            Assert.True(details.IsBusy);

            window.ShowVolumes("shop_db-data");
            WaitUntil(window, () => details.Details?.Volume.Name == "shop_db-data");
            Assert.True(details.EmptyButton.IsEnabled, "the other volume's buttons do not wait for the action of the first");

            hold.SetResult();
            WaitUntil(window, () => !details.IsBusy);
            Assert.False(details.IsBusy);
            Assert.Equal("shop_db-data", details.Details?.Volume.Name);
            Assert.DoesNotContain("ist leer", details.Message.Text ?? "", StringComparison.Ordinal);
            Assert.Empty(Run(() => VolumeService.ListFilesAsync("shop_uploads", "/")).Entries);
            Assert.NotEmpty(Run(() => VolumeService.ListFilesAsync("shop_db-data", "/")).Entries);
            window.Close();
        }
        finally
        {
            hold.TrySetResult();
            DemoEngine.Shared.HoldWaitForTests = null;
        }
    }

    [AvaloniaFact]
    public void A_clone_that_ends_while_a_new_volume_is_typed_never_takes_over_the_page()
    {
        using var data = new TestData();
        Connect();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DemoEngine.Shared.HoldWaitForTests = hold;
        try
        {
            var window = Open();
            window.ShowVolumes("shop_uploads");
            var details = window.VolumesPage.Details;
            WaitUntil(window, () => details.Details?.Volume.Name == "shop_uploads");
            Click(details.CloneButton);
            WaitUntil(window, () => window.OwnedWindows.Count > 0);
            Assert.Single(window.OwnedWindows).GetVisualDescendants().OfType<TextBox>().Single().Text = "uploads-spaeter";
            Answer(window, "copy");
            WaitUntil(window, () => details.IsBusy);
            Assert.True(details.IsBusy);

            window.VolumesPage.ShowNew();
            Settle(window);
            details.NameBox.Text = "mein-volume";

            hold.SetResult();
            WaitUntil(window, () => !details.IsBusy);
            Settle(window);
            Assert.False(details.IsBusy);
            Assert.True(details.IsNew);
            Assert.Equal("mein-volume", details.NameBox.Text);
            Assert.Null(details.Details);
            Assert.Contains(Run(() => VolumeService.ListAsync()), volume => volume.Name == "uploads-spaeter");
            window.Close();
        }
        finally
        {
            hold.TrySetResult();
            DemoEngine.Shared.HoldWaitForTests = null;
        }
    }

    // ---- Helpers --------------------------------------------------------------------------------------------------------------

    /// <summary>A file of this computer on a full disk.</summary>
    private sealed class FullDisk : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("Auf dem Datenträger ist nicht genug Speicherplatz.");

        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("Auf dem Datenträger ist nicht genug Speicherplatz.");

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("Auf dem Datenträger ist nicht genug Speicherplatz."));
    }

    private static async Task<string> IdOf(string name) => (await ContainerService.ListAsync()).Single(container => container.Name == name).Id;

    /// <summary>Puts files into a folder of a container as the engine would get them (names exactly as given).</summary>
    private static async Task PutAsync(string containerId, string directory, params (string Name, string Content)[] files)
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) });
            }
        }

        tar.Position = 0;
        await EngineService.UseAsync(client => client.PutArchiveAsync(containerId, directory, tar, CancellationToken.None));
    }

    private static T Run<T>(Func<Task<T>> action) => Task.Run(action).GetAwaiter().GetResult();

    private static void Connect() => Task.Run(() => EngineService.ConnectOnceAsync()).GetAwaiter().GetResult();

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Answer(MainWindow window, string icon)
    {
        WaitUntil(window, () => window.OwnedWindows.Count > 0);
        var dialog = Assert.Single(window.OwnedWindows);
        var button = dialog.GetVisualDescendants().OfType<Button>().First(candidate => candidate.Content is IconLabel label && label.Icon == icon);
        Click(button);
        Settle(window);
    }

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
}
