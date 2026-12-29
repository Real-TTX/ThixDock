using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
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
/// The files of containers and volumes against the demo engine: the tab "Dateien" (a folder listed by the shell in the container, from the archive
/// of an image without one, docker diff marks, download, upload, a text file to read, delete, a stopped container), the data of a volume through a
/// helper container that never stays (browse, download, export, import, clone, empty, leftovers removed), the mounts of the overview as links,
/// "Beenden erzwingen", deleting with the anonymous volumes, "Speichern" only on Übersicht, and the permission checks. Every file dialog is
/// answered (<see cref="FileDialogs.AnswerForTests"/>), every file stays in the test's own folder.
/// </summary>
public sealed class ContainerFilesTests
{
    private static readonly string? ShotFolder = Environment.GetEnvironmentVariable("THIXDOCK_SCREENSHOTS");

    // ---- Paths and the listing ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("", "/")]
    [InlineData("/", "/")]
    [InlineData("etc/nginx/", "/etc/nginx")]
    [InlineData(@"\etc\nginx", "/etc/nginx")]
    [InlineData("/etc/./nginx/../hosts", "/etc/hosts")]
    [InlineData("/../..", "/")]
    [InlineData("//var//log", "/var/log")]
    public void A_path_of_a_container_is_normalized(string path, string expected) => Assert.Equal(expected, ContainerFileService.NormalizePath(path));

    [Fact]
    public void Parent_and_combine_stay_inside_the_container()
    {
        Assert.Equal("/", ContainerFileService.Parent("/"));
        Assert.Equal("/", ContainerFileService.Parent("/etc"));
        Assert.Equal("/etc", ContainerFileService.Parent("/etc/nginx/"));
        Assert.Equal("/etc/nginx", ContainerFileService.Combine("/etc", "nginx"));
        Assert.Equal("/hosts", ContainerFileService.Combine("/", "hosts"));
    }

    [Fact]
    public void The_lines_of_stat_become_entries()
    {
        var output = "41ed|4096|1764512345|conf.d\n81a4|643|1764512000|nginx.conf\na1ff|12|1764512000|sh\n81a4|5|0|a|b.txt\n41ed|4096|1|.\ngarbage\n";
        var entries = ContainerFileService.ParseListing(output, "/etc/nginx");
        Assert.Equal(["conf.d", "nginx.conf", "sh", "a|b.txt"], entries.Select(entry => entry.Name));
        Assert.Equal(FileKind.Directory, entries[0].Kind);
        Assert.Equal("drwxr-xr-x", entries[0].ModeText);
        Assert.Equal("/etc/nginx/conf.d", entries[0].Path);
        Assert.Equal(643, entries[1].Size);
        Assert.Equal("-rw-r--r--", entries[1].ModeText);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1764512000), entries[1].Modified);
        Assert.Equal(FileKind.Link, entries[2].Kind);
        Assert.Null(entries[3].Modified);
    }

    [Fact]
    public void A_bind_of_the_engine_is_a_folder_of_this_computer_only_where_it_maps()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(@"C:\Users\anna\site", ContainerFileService.LocalPathOf("/mnt/c/Users/anna/site"));
            Assert.Equal(@"D:\data", ContainerFileService.LocalPathOf("/run/desktop/mnt/host/d/data"));
            Assert.Equal(@"C:\x", ContainerFileService.LocalPathOf("/host_mnt/c/x"));
            Assert.Equal(@"C:\data\www", ContainerFileService.LocalPathOf("C:/data/www"));
            Assert.Null(ContainerFileService.LocalPathOf("/srv/www"));
            Assert.Null(ContainerFileService.LocalPathOf("/mnt/wsl/docker"));
        }
        else
        {
            Assert.Equal("/Users/anna/site", ContainerFileService.LocalPathOf("/host_mnt/Users/anna/site"));
            Assert.Equal("/srv/www", ContainerFileService.LocalPathOf("/srv/www"));
        }

        Assert.Null(ContainerFileService.LocalPathOf(""));
    }

    // ---- The files of a container ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_folder_of_a_running_container_is_listed_with_what_changed()
    {
        using var data = new TestData();
        var web = await IdOf("shop-web-1");
        var root = await ContainerFileService.ListAsync(web, "/");
        Assert.False(root.FromArchive);
        Assert.Equal("/", root.Path);
        Assert.Contains(root.Entries, entry => entry is { Name: "etc", IsDirectory: true, Change: FileChange.Changed });
        Assert.True(root.Entries.TakeWhile(entry => entry.IsDirectory).Count() == root.Entries.Count(entry => entry.IsDirectory), "folders first");

        var nginx = await ContainerFileService.ListAsync(web, "/etc/nginx/");
        Assert.Equal("/etc/nginx", nginx.Path);
        Assert.Equal(["conf.d", "nginx.conf"], nginx.Entries.Select(entry => entry.Name));
        Assert.Equal(FileChange.None, nginx.Entries[1].Change);

        var tmp = await ContainerFileService.ListAsync(web, "/tmp");
        Assert.Equal(FileChange.Added, Assert.Single(tmp.Entries).Change);
        var etc = await ContainerFileService.ListAsync(web, "/etc");
        Assert.Equal(FileChange.Changed, etc.Entries.Single(entry => entry.Name == "hosts").Change);

        var missing = await Assert.ThrowsAsync<BusinessException>(() => ContainerFileService.ListAsync(web, "/does/not/exist"));
        Assert.Contains("kein Ordner", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_under_a_volume_shows_the_volume_and_an_image_without_a_shell_is_read_from_its_archive()
    {
        using var data = new TestData();
        var db = await IdOf("shop-db-1");
        var volume = await ContainerFileService.ListAsync(db, "/var/lib/postgresql/data");
        Assert.Contains(volume.Entries, entry => entry.Name == "PG_VERSION");

        await ImageService.PullAsync("gcr.io/distroless/static:nonroot");
        var id = await ContainerService.RunAsync(new RunSpec { Image = "gcr.io/distroless/static:nonroot", Name = "static" });
        var listing = await ContainerFileService.ListAsync(id, "/etc");
        Assert.True(listing.FromArchive);
        Assert.Contains(listing.Entries, entry => entry is { Name: "hosts", Kind: FileKind.File, Change: FileChange.Changed });
        Assert.Contains(listing.Entries, entry => entry.Name == "os-release");
        Assert.DoesNotContain(listing.Entries, entry => entry.Name.Contains('/', StringComparison.Ordinal));

        var refused = await Assert.ThrowsAsync<BusinessException>(() => ContainerFileService.DeleteAsync(id, "/etc/hosts"));
        Assert.Contains("kein rm", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stopped_container_says_its_files_are_there_only_while_it_runs()
    {
        using var data = new TestData();
        var adminer = await IdOf("adminer");
        var refused = await Assert.ThrowsAsync<BusinessException>(() => ContainerFileService.ListAsync(adminer, "/"));
        Assert.Equal(ContainerFileService.NotRunningMessage, refused.Message);
    }

    [Fact]
    public async Task Files_are_uploaded_read_downloaded_and_deleted()
    {
        using var data = new TestData();
        var web = await IdOf("shop-web-1");
        var source = Path.Combine(data.Folder, "upload");
        Directory.CreateDirectory(Path.Combine(source, "site"));
        File.WriteAllText(Path.Combine(source, "note.txt"), "Hallo Container\n");
        File.WriteAllText(Path.Combine(source, "site", "index.html"), "<h1>Neu</h1>\n");

        await ContainerFileService.UploadAsync(web, "/tmp", [Path.Combine(source, "note.txt"), Path.Combine(source, "site")]);
        var tmp = await ContainerFileService.ListAsync(web, "/tmp");
        Assert.Equal(["site", "note.txt", "session.lock"], tmp.Entries.Select(entry => entry.Name));
        Assert.All(tmp.Entries, entry => Assert.Equal(FileChange.Added, entry.Change));
        Assert.Equal("Hallo Container\n", await ContainerFileService.ReadTextAsync(web, "/tmp/note.txt"));
        Assert.Equal("<h1>Neu</h1>\n", await ContainerFileService.ReadTextAsync(web, "/tmp/site/index.html"));

        var file = Path.Combine(data.Folder, "nginx.conf");
        await ContainerFileService.DownloadAsync(web, "/etc/nginx/nginx.conf", file);
        Assert.StartsWith("user  nginx;", File.ReadAllText(file), StringComparison.Ordinal);

        var folder = Path.Combine(data.Folder, "nginx.tar.gz");
        await ContainerFileService.DownloadAsync(web, "/etc/nginx", folder);
        Assert.Contains("nginx/conf.d/default.conf", EntriesOf(folder));
        var plain = Path.Combine(data.Folder, "nginx.tar");
        await ContainerFileService.DownloadAsync(web, "/etc/nginx", plain);
        Assert.Contains("nginx/nginx.conf", EntriesOf(plain));

        var binary = await Assert.ThrowsAsync<BusinessException>(() => ContainerFileService.ReadTextAsync(web, "/bin/busybox"));
        Assert.Contains("keine Textdatei", binary.Message, StringComparison.Ordinal);
        var link = await Assert.ThrowsAsync<BusinessException>(() => ContainerFileService.DownloadAsync(web, "/bin/sh", Path.Combine(data.Folder, "sh")));
        Assert.Contains("/bin/busybox", link.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(data.Folder, "sh")));

        await ContainerFileService.DeleteAsync(web, "/tmp/site");
        Assert.DoesNotContain((await ContainerFileService.ListAsync(web, "/tmp")).Entries, entry => entry.Name == "site");
        await ContainerFileService.DeleteAsync(web, "/etc/os-release");
        var etc = await ContainerFileService.ListAsync(web, "/etc");
        Assert.DoesNotContain(etc.Entries, entry => entry.Name == "os-release");
        await Assert.ThrowsAsync<BusinessException>(() => ContainerFileService.DeleteAsync(web, "/"));
        await Assert.ThrowsAsync<BusinessException>(() => ContainerFileService.UploadAsync(web, "/tmp", [Path.Combine(source, "missing.txt")]));
    }

    [Fact]
    public async Task Upload_and_delete_are_refused_on_a_read_only_engine_but_reading_is_not()
    {
        using var data = new TestData();
        var web = await IdOf("shop-web-1");
        var note = Path.Combine(data.Folder, "note.txt");
        File.WriteAllText(note, "x");
        AccessPolicy.UsePolicyReaderForTests(name => name == "ReadOnlyEngines");
        Assert.Contains("ReadOnlyEngines", (await Assert.ThrowsAsync<BusinessException>(() => ContainerFileService.UploadAsync(web, "/tmp", [note]))).Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<BusinessException>(() => ContainerFileService.DeleteAsync(web, "/tmp/session.lock"));
        await Assert.ThrowsAsync<BusinessException>(() => VolumeService.ListFilesAsync("shop_db-data", "/"));
        await Assert.ThrowsAsync<BusinessException>(() => VolumeService.EmptyAsync("shop_db-data"));
        Assert.NotEmpty((await ContainerFileService.ListAsync(web, "/tmp")).Entries);
    }

    // ---- The data of a volume ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_volume_is_browsed_and_downloaded_through_a_helper_that_never_stays()
    {
        using var data = new TestData();
        var before = DemoEngine.Shared.ContainerNames;
        var root = await VolumeService.ListFilesAsync("shop_db-data", "/");
        Assert.Equal(["base", "pg_wal", "PG_VERSION", "postgresql.conf"], root.Entries.Select(entry => entry.Name));
        Assert.Equal("/PG_VERSION", root.Entries.Single(entry => entry.Name == "PG_VERSION").Path);
        Assert.Equal(["1"], (await VolumeService.ListFilesAsync("shop_db-data", "/base")).Entries.Select(entry => entry.Name));
        Assert.Equal("16\n", await VolumeService.ReadTextAsync("shop_db-data", "/PG_VERSION"));
        var target = Path.Combine(data.Folder, "PG_VERSION");
        await VolumeService.DownloadFileAsync("shop_db-data", "/PG_VERSION", target);
        Assert.Equal("16\n", File.ReadAllText(target));

        Assert.Equal(before, DemoEngine.Shared.ContainerNames);
        Assert.Contains(await ImageService.ListAsync(), image => image.Tags.Contains(VolumeService.HelperImage));

        // a name that is no volume is not made one by the helper
        await Assert.ThrowsAsync<BusinessException>(() => VolumeService.ListFilesAsync("no-such-volume", "/"));
        Assert.DoesNotContain(await VolumeService.ListAsync(), volume => volume.Name == "no-such-volume");
    }

    [Fact]
    public async Task A_helper_left_behind_is_removed_and_never_listed()
    {
        using var data = new TestData();
        // a helper of no owner counts as left behind only when it is old and does not run (another ThixDock may use a young one)
        AppClock.Pin(DateTimeOffset.UtcNow.AddDays(-2));
        var leftover = await ContainerService.RunAsync(new RunSpec
        {
            Image = "alpine:3.21",
            Name = "thixdock-helper-left",
            Mounts = [new MountSpec { Source = "mailpit-data", Target = "/v" }],
            Labels = [new EnvironmentVariable(VolumeService.HelperLabel, "true")],
        });
        AppClock.Pin(null);
        Assert.DoesNotContain(await ContainerService.ListAsync(), container => container.Id == leftover);
        Assert.DoesNotContain("thixdock-helper-left", (await VolumeService.GetAsync("mailpit-data")).Volume.UsedBy);
        Assert.Contains("thixdock-helper-left", DemoEngine.Shared.ContainerNames);

        await VolumeService.ListFilesAsync("mailpit-data", "/");
        Assert.DoesNotContain("thixdock-helper-left", DemoEngine.Shared.ContainerNames);
    }

    [Fact]
    public async Task A_volume_is_exported_imported_cloned_and_emptied()
    {
        using var data = new TestData();
        var export = Path.Combine(data.Folder, "uploads.tar.gz");
        await VolumeService.ExportAsync("shop_uploads", export);
        var entries = EntriesOf(export);
        Assert.Contains("README.txt", entries);
        Assert.Contains("products/1184.webp", entries);
        Assert.DoesNotContain(entries, entry => entry.StartsWith("v/", StringComparison.Ordinal) || entry == "v");

        await VolumeService.CreateAsync(new VolumeInput("restore"));
        await VolumeService.ImportAsync("restore", export);
        Assert.Equal(["products", "README.txt"], (await VolumeService.ListFilesAsync("restore", "/")).Entries.Select(entry => entry.Name));
        Assert.Equal("Bilder der Produkte, hochgeladen im Shop.\n", await VolumeService.ReadTextAsync("restore", "/README.txt"));

        var notAnArchive = Path.Combine(data.Folder, "note.txt");
        File.WriteAllText(notAnArchive, "kein Archiv, nur ein Satz, der lang genug ist, um wie etwas auszusehen.");
        var refused = await Assert.ThrowsAsync<BusinessException>(() => VolumeService.ImportAsync("restore", notAnArchive));
        Assert.Contains("kein tar", refused.Message, StringComparison.Ordinal);

        var clone = await VolumeService.CloneAsync("shop_uploads", "uploads-kopie");
        Assert.Equal("uploads-kopie", clone.Name);
        Assert.Equal(["1184.webp", "1185.webp"], (await VolumeService.ListFilesAsync("uploads-kopie", "/products")).Entries.Select(entry => entry.Name));
        var invalid = await Assert.ThrowsAsync<BusinessException>(() => VolumeService.CloneAsync("shop_uploads", "-kaputt"));
        Assert.Equal(nameof(VolumeInput.Name), invalid.Field);
        await Assert.ThrowsAsync<BusinessException>(() => VolumeService.CloneAsync("shop_uploads", "uploads-kopie"));

        await VolumeService.EmptyAsync("uploads-kopie");
        Assert.Empty((await VolumeService.ListFilesAsync("uploads-kopie", "/")).Entries);
        Assert.NotEmpty((await VolumeService.ListFilesAsync("shop_uploads", "/")).Entries);
        Assert.DoesNotContain(await ContainerService.ListAsync(), container => container.Image == VolumeService.HelperImage);
        Assert.DoesNotContain(DemoEngine.Shared.ContainerNames, name => name.StartsWith("demo_", StringComparison.Ordinal));
    }

    // ---- Kill, delete with the anonymous volumes ---------------------------------------------------------------------------------

    [Fact]
    public async Task Kill_ends_a_running_container_and_delete_takes_its_anonymous_volumes_when_asked()
    {
        using var data = new TestData();
        const string anonymous = "aa11bb22cc33dd44ee55ff6600112233445566778899aabbccddeeff00112233";
        var id = await ContainerService.RunAsync(new RunSpec
        {
            Image = "alpine:3.21",
            Name = "worker",
            Mounts = [new MountSpec { Source = anonymous, Target = "/cache" }, new MountSpec { Source = "worker-data", Target = "/data" }],
        });
        await ContainerService.KillAsync([id]);
        var killed = await ContainerService.GetAsync(id);
        Assert.False(killed.Info.IsRunning);
        Assert.Equal(137, killed.ExitCode);

        await ContainerService.RemoveAsync([id], removeVolumes: true);
        var volumes = await VolumeService.ListAsync();
        Assert.DoesNotContain(volumes, volume => volume.Name == anonymous);
        Assert.Contains(volumes, volume => volume.Name == "worker-data");
    }

    // ---- The pages ----------------------------------------------------------------------------------------------------------

    [AvaloniaFact]
    public void Speichern_is_only_on_the_overview_and_the_files_tab_browses_opens_downloads_uploads_and_deletes()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowContainers(Run(() => IdOf("shop-web-1")));
        var details = window.ContainersPage.Details;
        WaitUntil(window, () => details.Details is not null);
        Assert.True(details.SaveButton.IsVisible);
        Assert.True(details.SaveButton.IsDefault);
        details.ShowTab(ContainerDetailView.LogsTab);
        Settle(window);
        Assert.False(details.SaveButton.IsVisible);
        Assert.False(details.SaveButton.IsDefault);

        details.ShowTab(ContainerDetailView.FilesTab);
        var files = details.Files;
        WaitUntil(window, () => files.Listing is { Path: "/" });
        Assert.Contains(files.Table.Items.OfType<FileEntry>(), entry => entry.Name == "etc");
        Assert.False(details.SaveButton.IsVisible);

        files.PathBox.Text = "/etc/nginx";
        Run(() => files.NavigateAsync("/etc/nginx"));
        WaitUntil(window, () => files.Listing is { Path: "/etc/nginx" });
        Assert.Equal(["conf.d", "nginx.conf"], files.Table.Items.OfType<FileEntry>().Select(entry => entry.Name));
        Save(window, "container-files");

        files.Table.SelectedItem = files.Table.Items.OfType<FileEntry>().Single(entry => entry.Name == "nginx.conf");
        Settle(window);
        Assert.True(files.OpenButton.IsEnabled);
        Assert.True(files.DeleteButton.IsEnabled);
        Click(files.OpenButton);
        WaitUntil(window, () => files.IsViewerOpen);
        Assert.StartsWith("user  nginx;", files.Viewer.Text, StringComparison.Ordinal);

        files.CloseViewer();
        Assert.False(files.IsViewerOpen);
        var target = Path.Combine(data.Folder, "nginx.conf");
        FileDialogs.AnswerForTests = (kind, _) => kind == "save" ? [target] : [Path.Combine(data.Folder, "upload.txt")];
        try
        {
            File.WriteAllText(Path.Combine(data.Folder, "upload.txt"), "neu\n");
            WaitUntil(window, () => files.Listing is { Path: "/etc/nginx" } && files.Table.Items.Count > 0);
            files.Table.SelectedItem = files.Table.Items.OfType<FileEntry>().Single(entry => entry.Name == "nginx.conf");
            Settle(window);
            Click(files.DownloadButton);
            WaitUntil(window, () => File.Exists(target) && files.Message.IsVisible);
            Assert.StartsWith("user  nginx;", File.ReadAllText(target), StringComparison.Ordinal);

            Click(files.UploadButton);
            WaitUntil(window, () => files.Table.Items.OfType<FileEntry>().Any(entry => entry.Name == "upload.txt"));
            Assert.Equal(FileChange.Added, files.Table.Items.OfType<FileEntry>().Single(entry => entry.Name == "upload.txt").Change);
        }
        finally
        {
            FileDialogs.AnswerForTests = null;
        }

        files.Table.SelectedItem = files.Table.Items.OfType<FileEntry>().Single(entry => entry.Name == "upload.txt");
        Settle(window);
        Click(files.DeleteButton);
        Answer(window, "trash");
        WaitUntil(window, () => files.Table.Items.OfType<FileEntry>().All(entry => entry.Name != "upload.txt"));
        Assert.Contains("gelöscht", files.Message.Text, StringComparison.Ordinal);

        details.ShowTab(ContainerDetailView.OverviewTab);
        Settle(window);
        Assert.True(details.SaveButton.IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public void The_files_tab_of_a_stopped_container_says_why_it_is_empty()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowContainers(Run(() => IdOf("adminer")));
        var details = window.ContainersPage.Details;
        WaitUntil(window, () => details.Details is not null);
        Assert.False(details.KillButton.IsEnabled);
        details.ShowTab(ContainerDetailView.FilesTab);
        WaitUntil(window, () => details.Files.Note.IsVisible);
        Assert.Equal(ContainerFileService.NotRunningMessage, details.Files.Note.Text);
        Assert.Empty(details.Files.Table.Items);
        Assert.False(details.Files.UploadButton.IsEnabled);
        window.Close();
    }

    [AvaloniaFact]
    public void The_mounts_of_the_overview_open_the_volume_and_the_folder_of_this_computer()
    {
        using var data = new TestData();
        Connect();
        var site = Path.Combine(data.Folder, "site");
        Directory.CreateDirectory(site);
        var id = Run(() => ContainerService.RunAsync(new RunSpec
        {
            Image = "nginx:1.27-alpine",
            Name = "site",
            Mounts =
            [
                new MountSpec { Kind = MountKind.Bind, Source = site, Target = "/usr/share/nginx/html", ReadOnly = true },
                new MountSpec { Source = "mailpit-data", Target = "/data" },
                new MountSpec { Kind = MountKind.Bind, Source = OperatingSystem.IsWindows() ? @"C:\does\not\exist-thixdock" : "/does/not/exist-thixdock", Target = "/gone" },
            ],
        }));
        var window = Open();
        window.ShowContainers(id);
        var details = window.ContainersPage.Details;
        WaitUntil(window, () => details.MountLinks.Count == 2);
        var folder = details.MountLinks.Single(link => link.Content is IconLabel { Icon: "folder-open" });
        Assert.Equal(site, ((IconLabel)folder.Content!).Text);
        Click(folder);
        // Finder shows a folder chosen in its parent (a bundle is never started); Explorer opens it
        var shown = (OperatingSystem.IsMacOS() ? "reveal" : "open", site);
        WaitUntil(window, () => data.Actions.Contains(shown));
        Assert.Contains(shown, data.Actions);

        var volume = details.MountLinks.Single(link => link.Content is IconLabel { Icon: "hard-drive" });
        Click(volume);
        WaitUntil(window, () => window.VolumesPage.Details.Details?.Volume.Name == "mailpit-data");
        Assert.Equal("mailpit-data", window.VolumesPage.Details.Details!.Volume.Name);
        window.Close();
    }

    [AvaloniaFact]
    public void Beenden_erzwingen_kills_the_selection_and_delete_can_take_the_anonymous_volumes()
    {
        using var data = new TestData();
        Connect();
        const string anonymous = "bb11bb22cc33dd44ee55ff6600112233445566778899aabbccddeeff00112233";
        var id = Run(() => ContainerService.RunAsync(new RunSpec { Image = "alpine:3.21", Name = "worker", Mounts = [new MountSpec { Source = anonymous, Target = "/cache" }] }));
        var window = Open();
        window.ShowContainers();
        var page = window.ContainersPage;
        WaitUntil(window, () => page.Containers.Any(container => container.Id == id));
        page.Grouped.IsChecked = false;
        Settle(window);
        page.Table.SelectedItem = page.Table.Items.OfType<ContainersPage.ContainerRow>().Single(row => row.Info.Id == id);
        Settle(window);
        Assert.True(page.KillButton.IsEnabled);
        Click(page.KillButton);
        Answer(window, "power");
        WaitUntil(window, () => page.Containers.Any(container => container.Id == id && !container.IsRunning));
        Assert.Equal(137, Run(() => ContainerService.GetAsync(id)).ExitCode);
        Assert.Contains("beendet", page.Message.Text, StringComparison.Ordinal);

        window.ShowContainers(id);
        var details = page.Details;
        WaitUntil(window, () => details.Details is not null);
        Click(details.DeleteButton);
        WaitUntil(window, () => window.OwnedWindows.Count > 0);
        var dialog = Assert.Single(window.OwnedWindows);
        var option = dialog.GetVisualDescendants().OfType<CheckBox>().Single();
        option.IsChecked = true;
        Answer(window, "trash");
        WaitUntil(window, () => page.Containers.All(container => container.Id != id) && page.Content != details);
        Assert.DoesNotContain(Run(() => VolumeService.ListAsync()), volume => volume.Name == anonymous);
        window.Close();
    }

    [AvaloniaFact]
    public void The_volume_page_shows_its_data_and_exports_imports_clones_and_empties()
    {
        using var data = new TestData();
        Connect();
        var window = Open();
        window.ShowVolumes("shop_uploads");
        var details = window.VolumesPage.Details;
        WaitUntil(window, () => details.Details is not null);
        details.ShowTab(VolumeDetailView.DataTab);
        WaitUntil(window, () => details.Data.Listing is not null);
        Assert.Equal(["products", "README.txt"], details.Data.Table.Items.OfType<FileEntry>().Select(entry => entry.Name));
        Assert.False(details.Data.UploadButton.IsVisible);
        Assert.False(details.Data.DeleteButton.IsVisible);
        Save(window, "volume-data");

        var export = Path.Combine(data.Folder, "uploads.tar.gz");
        FileDialogs.AnswerForTests = (_, _) => [export];
        try
        {
            Click(details.ExportButton);
            WaitUntil(window, () => !details.IsBusy && File.Exists(export) && details.Message.Text?.Contains("exportiert", StringComparison.Ordinal) == true);
            Assert.Contains("README.txt", EntriesOf(export));

            Click(details.EmptyButton);
            Answer(window, "broom");
            WaitUntil(window, () => !details.IsBusy && details.Data.Listing is { Entries.Count: 0 });
            Assert.Contains("leer", details.Message.Text, StringComparison.Ordinal);

            Click(details.ImportButton);
            Answer(window, "upload");
            WaitUntil(window, () => !details.IsBusy && details.Data.Listing is { Entries.Count: 2 });
            Assert.Contains("ausgepackt", details.Message.Text, StringComparison.Ordinal);
        }
        finally
        {
            FileDialogs.AnswerForTests = null;
        }

        Click(details.CloneButton);
        WaitUntil(window, () => window.OwnedWindows.Count > 0);
        var dialog = Assert.Single(window.OwnedWindows);
        dialog.GetVisualDescendants().OfType<TextBox>().Single().Text = "uploads-backup";
        Answer(window, "copy");
        WaitUntil(window, () => details.Details?.Volume.Name == "uploads-backup");
        Assert.Contains("Kopie", details.Message.Text, StringComparison.Ordinal);
        Assert.Contains(Run(() => VolumeService.ListAsync()), volume => volume.Name == "uploads-backup");
        window.Close();
    }

    // ---- Helpers --------------------------------------------------------------------------------------------------------------

    private static async Task<string> IdOf(string name) => (await ContainerService.ListAsync()).Single(container => container.Name == name).Id;

    /// <summary>The names in a tar or tar.gz file (folders without their slash).</summary>
    private static List<string> EntriesOf(string file)
    {
        using var stream = File.OpenRead(file);
        var magic = new byte[2];
        stream.ReadExactly(magic);
        stream.Position = 0;
        using Stream content = magic is [0x1F, 0x8B] ? new GZipStream(stream, CompressionMode.Decompress) : stream;
        using var reader = new TarReader(content);
        var names = new List<string>();
        while (reader.GetNextEntry() is { } entry)
        {
            names.Add(entry.Name.TrimEnd('/'));
        }

        return names;
    }

    private static T Run<T>(Func<Task<T>> action) => Task.Run(action).GetAwaiter().GetResult();

    private static void Run(Func<Task> action)
    {
        var task = action();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }

        task.GetAwaiter().GetResult();
    }

    /// <summary>The demo engine is shown and answers.</summary>
    private static void Connect() => Task.Run(() => EngineService.ConnectOnceAsync()).GetAwaiter().GetResult();

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    /// <summary>Answers the open dialog with its button of that icon.</summary>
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
