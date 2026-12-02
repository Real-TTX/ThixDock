using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// The review fixes of the package "tools" (#8–#12): the record of the docker programs follows every placed file (a failure halfway still leaves
/// an uninstall that removes them, and no ".new" stays), ~/.docker/config.json keeps its mode and its link, daemon.json keeps a backup that comes
/// back when dockerd does not start with the new one, network failures and timeouts are German errors (not "Abgebrochen"), and the heavy part of
/// the setup runs off the UI thread. Downloads, programs and the PATH are faked: nothing touches the real computer or an engine.
/// </summary>
public sealed class ReviewFixesToolsTests
{
    private static string ComposeTarget => Path.Combine(DockerToolsService.PluginsFolder, "docker-compose.exe");

    private static string BuildxTarget => Path.Combine(DockerToolsService.PluginsFolder, "docker-buildx.exe");

    private static string RecordFile => Path.Combine(DockerToolsService.BinFolder, DockerToolsService.RecordFileName);

    // ---- #8: the record follows every placed file ------------------------------------------------------------------------

    [Fact]
    public async Task A_renewal_that_fails_at_buildx_still_records_the_new_compose_and_the_uninstall_removes_it()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the downloads and the record are Windows'; macOS uses Homebrew
        }

        using var data = new TestData();
        var downloads = new FakeDownloads();
        DockerToolsService.HttpHandlerForTests = () => downloads;
        ProcessRunner.ForTests = AnsweringDocker;
        await DockerToolsService.InstallAsync();

        // a newer compose, while a "docker build" runs docker-buildx.exe (Windows does not replace a running program)
        downloads.Compose = Encoding.UTF8.GetBytes("MZ docker-compose 5.9.0");
        BusinessException failure;
        using (new FileStream(BuildxTarget, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            failure = await Assert.ThrowsAsync<BusinessException>(() => DockerToolsService.InstallAsync());
        }

        Assert.Contains("docker-buildx.exe konnte nicht abgelegt werden", failure.Message, StringComparison.Ordinal);
        Assert.Equal(downloads.Compose, File.ReadAllBytes(ComposeTarget));
        Assert.False(File.Exists(BuildxTarget + ".new"), "the half placed copy goes again");
        var record = File.ReadAllLines(RecordFile);
        Assert.Equal(3, record.Length);
        Assert.Contains($"{Sha(downloads.Compose)} {ComposeTarget}", record);
        Assert.Contains($"{Sha(downloads.Buildx)} {BuildxTarget}", record);

        DockerToolsService.RemoveInstalled(_ => { });

        Assert.False(File.Exists(ComposeTarget), "the compose ThixDock placed goes with the uninstall");
        Assert.False(File.Exists(BuildxTarget));
        Assert.False(File.Exists(DockerToolsService.InstalledDocker));
    }

    [Fact]
    public async Task A_first_setup_that_fails_halfway_records_what_it_placed_and_leaves_a_foreign_plugin()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var data = new TestData();
        DockerToolsService.HttpHandlerForTests = () => new FakeDownloads();
        ProcessRunner.ForTests = AnsweringDocker;
        Directory.CreateDirectory(DockerToolsService.PluginsFolder);
        File.WriteAllText(BuildxTarget, "the buildx of another program, running");

        using (new FileStream(BuildxTarget, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAsync<BusinessException>(() => DockerToolsService.InstallAsync());
        }

        Assert.Equal(2, File.ReadAllLines(RecordFile).Length);
        Assert.False(File.Exists(BuildxTarget + ".new"));

        DockerToolsService.RemoveInstalled(_ => { });

        Assert.False(File.Exists(DockerToolsService.InstalledDocker));
        Assert.False(File.Exists(ComposeTarget));
        Assert.Equal("the buildx of another program, running", File.ReadAllText(BuildxTarget));
    }

    [Fact]
    public void The_uninstall_removes_a_copy_a_placement_left_behind()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var data = new TestData();
        Directory.CreateDirectory(DockerToolsService.PluginsFolder);
        File.WriteAllText(ComposeTarget + ".new", "half copied");
        File.WriteAllText(ComposeTarget, "not placed by ThixDock");

        DockerToolsService.RemoveInstalled(_ => { });

        Assert.False(File.Exists(ComposeTarget + ".new"));
        Assert.True(File.Exists(ComposeTarget), "without a record nothing else is touched");
    }

    // ---- #9: ~/.docker/config.json keeps its mode and its link -----------------------------------------------------------

    [Fact]
    public async Task The_docker_configuration_keeps_its_mode_and_a_new_one_is_only_the_users()
    {
        using var data = new TestData();
        ProcessRunner.ForTests = (_, arguments) => arguments.SequenceEqual(["--prefix"]) ? new ProcessResult(0, "/opt/homebrew\n", "") : new ProcessResult(0, "", "");
        var config = Path.Combine(data.Folder, "home", ".docker", "config.json");
        DockerToolsService.UseLocationsForTests(Path.Combine(data.Folder, "docker-bin"), Path.Combine(data.Folder, "cli-plugins"), config);

        // no ~/.docker yet: the folder and the file are made as the docker client makes them
        await DockerToolsService.ConfigureMacPluginsAsync("/opt/homebrew/bin/brew", null, CancellationToken.None);

        Assert.Contains("/opt/homebrew/lib/docker/cli-plugins", File.ReadAllText(config), StringComparison.Ordinal);
        Assert.False(File.Exists(config + ".thixdock"));
        if (OperatingSystem.IsWindows())
        {
            return; // Unix modes exist on macOS (CI runs this part there)
        }

        const UnixFileMode userOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(userOnly, File.GetUnixFileMode(config));
        Assert.Equal(userOnly | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(config)!));

        // an existing file keeps the mode it has
        File.WriteAllText(config, "{ \"auths\": { \"nas:5000\": { \"auth\": \"dTpw\" } } }");
        File.SetUnixFileMode(config, userOnly);
        File.WriteAllText(config + ".thixdock", "a leftover of an earlier run");
        File.SetUnixFileMode(config + ".thixdock", userOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        await DockerToolsService.ConfigureMacPluginsAsync("/opt/homebrew/bin/brew", null, CancellationToken.None);

        Assert.Equal(userOnly, File.GetUnixFileMode(config));
        Assert.NotNull(JsonNode.Parse(File.ReadAllText(config))!["auths"]!["nas:5000"]);
    }

    [Fact]
    public async Task A_docker_configuration_that_is_a_link_stays_a_link_and_its_target_is_written()
    {
        using var data = new TestData();
        ProcessRunner.ForTests = (_, arguments) => arguments.SequenceEqual(["--prefix"]) ? new ProcessResult(0, "/opt/homebrew\n", "") : new ProcessResult(0, "", "");
        var dotfiles = Path.Combine(data.Folder, "dotfiles", "docker-config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(dotfiles)!);
        File.WriteAllText(dotfiles, "{ \"credsStore\": \"osxkeychain\" }");
        File.Delete(DockerToolsService.DockerConfigFile);
        try
        {
            File.CreateSymbolicLink(DockerToolsService.DockerConfigFile, dotfiles);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return; // Windows without the right to make links (no developer mode)
        }

        await DockerToolsService.ConfigureMacPluginsAsync("/opt/homebrew/bin/brew", null, CancellationToken.None);

        Assert.NotNull(new FileInfo(DockerToolsService.DockerConfigFile).LinkTarget);
        var root = JsonNode.Parse(File.ReadAllText(dotfiles))!;
        Assert.Equal("osxkeychain", (string?)root["credsStore"]);
        Assert.Equal(["/opt/homebrew/lib/docker/cli-plugins"], root["cliPluginsExtraDirs"]!.AsArray().Select(entry => (string?)entry));
        Assert.NotEqual(DockerToolsService.DockerConfigFile, DockerToolsService.WrittenConfigFile(DockerToolsService.DockerConfigFile));
        Assert.False(File.Exists(dotfiles + ".thixdock"));
    }

    // ---- #10: daemon.json comes back when dockerd does not start with the new one ---------------------------------------------

    [Fact]
    public async Task A_configuration_dockerd_does_not_start_with_is_replaced_by_the_one_before()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // daemon.json is edited on Windows only
        }

        using var data = new TestData();
        SettingsService.Update(settings => settings with { PublishEnginePipe = false });
        const string working = "{\n  \"debug\": false\n}\n";
        var current = working;
        string? backup = null;
        string? input = null;
        var running = true;
        var calls = new List<string>();
        ProcessRunner.StandardInputForTests = text => input = text;
        ProcessRunner.ForTests = (_, arguments) =>
        {
            var script = arguments.Count > 0 ? arguments[^1] : "";
            lock (calls)
            {
                calls.Add(string.Join(' ', arguments));
            }

            if (arguments.Contains("--running"))
            {
                return new ProcessResult(running ? 0 : 1, running ? "ThixDock\r\n" : "", "");
            }

            if (arguments.Contains("--list"))
            {
                return new ProcessResult(0, "ThixDock\r\n", "");
            }

            if (script.Contains("dockerd --validate", StringComparison.Ordinal))
            {
                // --validate passes: the storage driver is only set up when dockerd starts
                backup = current;
                current = input!;
                return new ProcessResult(0, "", "");
            }

            if (script == ThixEngineService.RestoreConfigScript.ReplaceLineEndings("\n"))
            {
                current = backup!;
                backup = null;
                return new ProcessResult(0, "", "");
            }

            if (script.Contains("kill -TERM", StringComparison.Ordinal) || arguments.Contains("--terminate"))
            {
                running = false;
                ThixEngineService.AnswersForTests = false;
                return new ProcessResult(0, "", "");
            }

            if (arguments.Any(argument => argument.Contains("exec dockerd", StringComparison.Ordinal)))
            {
                if (current.Contains("zfs", StringComparison.Ordinal))
                {
                    return new ProcessResult(1, "", ""); // dockerd ends at once: no zfs on the ext4 of the distribution
                }

                running = true;
                ThixEngineService.AnswersForTests = true;
            }

            return new ProcessResult(0, "", "");
        };
        ThixEngineService.UseStateForTests(ThixEngineState.Running);
        ThixEngineService.AnswersForTests = true;

        var exception = await Assert.ThrowsAsync<BusinessException>(() => ThixEngineService.WriteDaemonConfigAsync("{ \"storage-driver\": \"zfs\" }"));

        Assert.Equal("DaemonConfig", exception.Field);
        Assert.Contains("vorige wiederhergestellt", exception.Message, StringComparison.Ordinal);
        Assert.Equal(working, current);
        var failedStart = calls.FindIndex(call => call.Contains("exec dockerd", StringComparison.Ordinal));
        var restore = calls.FindIndex(call => call.Contains("daemon.json.bak /etc/docker/daemon.json", StringComparison.Ordinal));
        Assert.True(failedStart >= 0 && restore > failedStart, "the configuration before comes back after dockerd ended with the new one");
        if (ProcessRunner.Find("wsl", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe")) is not null)
        {
            // the engine runs again with the configuration before
            Assert.Contains("läuft wieder", exception.Message, StringComparison.Ordinal);
            Assert.Equal(ThixEngineState.Running, ThixEngineService.State);
        }
    }

    [Fact]
    public void Writing_keeps_the_configuration_before_as_a_backup()
    {
        var script = ThixEngineService.WriteConfigScript;
        var backup = script.IndexOf("cp -p /etc/docker/daemon.json /etc/docker/daemon.json.bak", StringComparison.Ordinal);
        var replace = script.IndexOf("mv /etc/docker/daemon.json.new /etc/docker/daemon.json", StringComparison.Ordinal);
        Assert.True(backup > script.IndexOf("--validate", StringComparison.Ordinal), "only a checked configuration replaces the backup");
        Assert.True(replace > backup, "the backup is made before the new file replaces the old one");
        Assert.Contains("rm -f /etc/docker/daemon.json.bak", script, StringComparison.Ordinal);
    }

    // ---- #11: network failures and timeouts are errors in German, not "Abgebrochen" --------------------------------------------

    [Theory]
    [InlineData("dropped")]
    [InlineData("proxy")]
    [InlineData("timeout")]
    public async Task A_network_failure_is_a_business_error_and_nothing_is_placed(string failure)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var data = new TestData();
        var path = new FakeUserPath(@"C:\Windows\system32");
        UserPath.ForTests = path;
        DockerToolsService.HttpHandlerForTests = () => new FakeDownloads { Failure = failure };
        ProcessRunner.ForTests = AnsweringDocker;

        var exception = await Assert.ThrowsAsync<BusinessException>(() => DockerToolsService.InstallAsync());

        var expected = failure switch
        {
            "dropped" => "Der Download ist fehlgeschlagen",
            "proxy" => "keine lesbare Antwort",
            _ => "zu lange gedauert",
        };
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Abgebrochen", exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(DockerToolsService.InstalledDocker));
        Assert.Equal(@"C:\Windows\system32", path.Value);
        Assert.False(Directory.Exists(Path.Combine(data.Folder, "docker-download")));
    }

    [Fact]
    public async Task A_cancel_of_the_user_stays_a_cancel()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var data = new TestData();
        DockerToolsService.HttpHandlerForTests = () => new FakeDownloads();
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DockerToolsService.InstallAsync(cancellationToken: cancel.Token));
    }

    // ---- #12: the heavy work runs off the UI thread -----------------------------------------------------------------------------

    [AvaloniaFact]
    public void Placing_hashing_and_the_path_run_off_the_ui_thread()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var data = new TestData();
        var path = new FakeUserPath(null);
        UserPath.ForTests = path;
        DockerToolsService.HttpHandlerForTests = () => new FakeDownloads();
        ProcessRunner.ForTests = AnsweringDocker;
        var onUiThread = new Dictionary<string, bool>();
        var progress = new SyncProgress(line =>
        {
            lock (onUiThread)
            {
                onUiThread[line] = Dispatcher.UIThread.CheckAccess();
            }
        });
        Assert.True(Dispatcher.UIThread.CheckAccess());

        var install = DockerToolsService.InstallAsync(progress);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!install.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(install.GetAwaiter().GetResult().IsComplete);
        Assert.False(onUiThread["Lege die Programme ab …"], "copying and hashing never hold the UI thread");
        Assert.False(onUiThread[$"Nehme {DockerToolsService.BinFolder} in den PATH auf …"], "the PATH broadcast never holds the UI thread");
        Assert.Equal(1, path.Announcements);
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------------------

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>A docker with compose and buildx that answer.</summary>
    private static ProcessResult AnsweringDocker(string program, IReadOnlyList<string> arguments) => arguments[0] switch
    {
        "--version" => new ProcessResult(0, "Docker version 29.10.1, build 0a9434d", ""),
        "compose" => new ProcessResult(0, "5.8.1", ""),
        "buildx" => new ProcessResult(0, "github.com/docker/buildx v0.39.1 4b8e5ca", ""),
        _ => new ProcessResult(0, "", ""),
    };

    /// <summary>Progress that reports at once, on the thread that reports.</summary>
    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    /// <summary>
    /// download.docker.com and GitHub in memory (each file with its checksum); <see cref="Failure"/>: the connection drops in the middle of compose,
    /// a proxy answers GitHub's API with a page, or the index takes longer than the HttpClient waits.
    /// </summary>
    private sealed class FakeDownloads : HttpMessageHandler
    {
        private static readonly bool Arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;

        public FakeDownloads()
        {
            using var zip = new MemoryStream();
            using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var entry = archive.CreateEntry("docker/docker.exe").Open();
                entry.Write(Docker);
            }

            Zip = zip.ToArray();
        }

        public byte[] Docker { get; } = Encoding.UTF8.GetBytes("MZ docker 29.10.1");

        public byte[] Compose { get; set; } = Encoding.UTF8.GetBytes("MZ docker-compose 5.8.1");

        public byte[] Buildx { get; } = Encoding.UTF8.GetBytes("MZ docker-buildx 0.39.1");

        public byte[] Zip { get; }

        public string? Failure { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = request.RequestUri!.ToString();
            if (Failure == "timeout" && url == DockerToolsService.DockerStaticIndex)
            {
                throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 600 seconds elapsing.", new TimeoutException());
            }

            var composeFile = $"docker-compose-windows-{(Arm ? "aarch64" : "x86_64")}.exe";
            var buildxFile = $"buildx-v0.39.1.windows-{(Arm ? "arm64" : "amd64")}.exe";
            var composeUrl = $"https://github.com/docker/compose/releases/download/v5.8.1/{composeFile}";
            HttpResponseMessage response = url switch
            {
                DockerToolsService.DockerStaticIndex =>
                    Text("""<a href="docker-cli_29.10.1.zip">docker-cli_29.10.1.zip</a> <a href="docker-cli_29.10.1.zip.sha256">docker-cli_29.10.1.zip.sha256</a>"""),
                DockerToolsService.DockerStaticIndex + "docker-cli_29.10.1.zip.sha256" => Text($"{Sha(Zip)} *docker-cli_29.10.1.zip\n"),
                DockerToolsService.DockerStaticIndex + "docker-cli_29.10.1.zip" => Bytes(Zip),
                "https://api.github.com/repos/docker/compose/releases/latest" =>
                    Text(Failure == "proxy" ? "<html><body>Bitte im Gäste-WLAN anmelden</body></html>" : """{ "tag_name": "v5.8.1" }"""),
                "https://api.github.com/repos/docker/buildx/releases/latest" => Text("""{ "tag_name": "v0.39.1" }"""),
                _ when url == composeUrl + ".sha256" => Text($"{Sha(Compose)} *{composeFile}\n"),
                _ when url == composeUrl => Failure == "dropped"
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new DroppingStream(Compose)) }
                    : Bytes(Compose),
                "https://github.com/docker/buildx/releases/download/v0.39.1/checksums.txt" => Text($"{Sha(Buildx)}  {buildxFile}\n"),
                _ when url == $"https://github.com/docker/buildx/releases/download/v0.39.1/{buildxFile}" => Bytes(Buildx),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
            return Task.FromResult(response);
        }

        private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

        private static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    }

    /// <summary>A body that gives its first bytes and then loses the connection, as .NET reports it (HttpIOException, an IOException).</summary>
    private sealed class DroppingStream(byte[] bytes) : Stream
    {
        private bool _gave;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_gave)
            {
                throw new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.");
            }

            _gave = true;
            var length = Math.Min(Math.Min(count, bytes.Length), 4);
            Array.Copy(bytes, 0, buffer, offset, length);
            return length;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
