using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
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
/// The package "engine": the docker programs of this computer (what answers, setting them up from checked downloads, the user PATH, ~/.docker/config.json
/// on macOS, removing them), the configuration of dockerd of the ThixDock engine (daemon.json: checks, writing, the restart) and the policy of a person's
/// start and stop (R9) – with the device's own settings still starting and stopping the engine. Every program, download and the PATH are faked
/// (ProcessRunner.ForTests, <see cref="DockerToolsService.HttpHandlerForTests"/>, <see cref="UserPath.ForTests"/>): nothing touches the real computer.
/// </summary>
public sealed class EngineToolsTests
{
    private static readonly string? ShotFolder = Environment.GetEnvironmentVariable("THIXDOCK_SCREENSHOTS");
    private static readonly string Hash64 = new('a', 64);

    // ---- R9: a person's start and stop follow the policy ---------------------------------------------------------------

    [TheoryNotOnLinux("ThixDock has no engine of its own on Linux")]
    [InlineData("DisableEngineSetup")]
    [InlineData("ReadOnlyEngines")]
    public async Task A_persons_start_stop_and_restart_are_refused_under_the_policy(string policy)
    {
        using var data = new TestData();
        var calls = RecordPrograms();
        AccessPolicy.UsePolicyReaderForTests(name => name == policy);
        Assert.False(AccessPolicy.CanStartStopEngine);

        ThixEngineService.UseStateForTests(ThixEngineState.Stopped);
        var start = await Assert.ThrowsAsync<BusinessException>(() => ThixEngineService.StartAsync());
        Assert.Contains(policy, start.Message, StringComparison.Ordinal);
        Assert.Equal(ThixEngineState.Stopped, ThixEngineService.State);

        ThixEngineService.UseStateForTests(ThixEngineState.Running);
        await Assert.ThrowsAsync<BusinessException>(() => ThixEngineService.StopAsync());
        await Assert.ThrowsAsync<BusinessException>(() => ThixEngineService.RestartAsync());
        Assert.Equal(ThixEngineState.Running, ThixEngineService.State);
        Assert.Empty(calls);
    }

    [FactNotOnLinux("ThixDock has no engine of its own on Linux")]
    public async Task Without_a_policy_a_person_starts_and_stops_the_engine()
    {
        using var data = new TestData();
        RecordPrograms();
        SettingsService.Update(settings => settings with { PublishEnginePipe = false }); // no pipe of the real computer
        Assert.True(AccessPolicy.CanStartStopEngine);
        ThixEngineService.UseStateForTests(ThixEngineState.Stopped);
        ThixEngineService.AnswersForTests = true;

        await ThixEngineService.StartAsync();
        Assert.Equal(ThixEngineState.Running, ThixEngineService.State);

        await ThixEngineService.StopAsync();
        Assert.Equal(ThixEngineState.Stopped, ThixEngineService.State);
    }

    [Theory]
    [InlineData("DisableEngineSetup")]
    [InlineData("ReadOnlyEngines")]
    public void Ending_ThixDock_still_stops_the_engine_under_the_policy(string policy)
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the Windows stop (dockerd in WSL); macOS runs colima stop
        }

        using var data = new TestData();
        var calls = RecordPrograms(running: true);
        AccessPolicy.UsePolicyReaderForTests(name => name == policy);
        ThixEngineService.UseStateForTests(ThixEngineState.Running);
        Assert.True(SettingsService.Get().StopEngineOnExit);

        ThixEngineService.StopOnExit();

        Assert.Equal(ThixEngineState.Stopped, ThixEngineService.State);
        Assert.Contains(calls, call => call.Any(argument => argument.Contains("kill -TERM", StringComparison.Ordinal)));
        Assert.Contains(calls, call => call.Contains("--terminate"));
    }

    [FactNotOnLinux("ThixDock has no engine of its own on Linux")]
    public void Ending_ThixDock_leaves_the_engine_running_when_the_setting_says_so()
    {
        using var data = new TestData();
        var calls = RecordPrograms(running: true);
        SettingsService.Update(settings => settings with { StopEngineOnExit = false });
        ThixEngineService.UseStateForTests(ThixEngineState.Running);

        ThixEngineService.StopOnExit();

        Assert.Equal(ThixEngineState.Running, ThixEngineService.State);
        Assert.Empty(calls);
    }

    [FactNotOnLinux("ThixDock has no engine of its own on Linux")]
    public async Task The_start_with_ThixDock_follows_the_device_setting_under_the_policy()
    {
        using var data = new TestData();
        RecordPrograms(running: false);
        SettingsService.Update(settings => settings with { PublishEnginePipe = false });
        AccessPolicy.UsePolicyReaderForTests(name => name == "DisableEngineSetup");
        ThixEngineService.UseStateForTests(ThixEngineState.Stopped);
        ThixEngineService.AnswersForTests = true;

        await ThixEngineService.StartWithAppAsync();

        Assert.Equal(ThixEngineState.Running, ThixEngineService.State);
    }

    // ---- daemon.json ----------------------------------------------------------------------------------------------------

    [Fact]
    public void The_configuration_is_checked_before_dockerd_sees_it()
    {
        Assert.Equal("{\n  \"registry-mirrors\": [\"https://mirror.example.com\"]\n}\n",
            ThixEngineService.ValidateDaemonConfig("{\r\n  \"registry-mirrors\": [\"https://mirror.example.com\"]\r\n}  "));
        Assert.Equal("{}\n", ThixEngineService.ValidateDaemonConfig("{}"));

        foreach (var (text, words) in new[]
                 {
                     ("", "leer"),
                     ("   ", "leer"),
                     ("{ \"debug\": true, }", "kein gültiges JSON"),
                     ("{ // a comment\n }", "kein gültiges JSON"),
                     ("[\"debug\"]", "JSON-Objekt"),
                     ("\"debug\"", "JSON-Objekt"),
                     ("{ \"hosts\": [\"tcp://0.0.0.0:2375\"] }", "„hosts“"),
                     ("{ \"pidfile\": \"/tmp/d.pid\" }", "„pidfile“"),
                     ("{ \"debug\": true, \"debug\": false }", "doppelt"),
                 })
        {
            var exception = Assert.Throws<BusinessException>(() => ThixEngineService.ValidateDaemonConfig(text));
            Assert.Equal(DaemonConfigSection.Field, exception.Field);
            Assert.Contains(words, exception.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_configuration_is_read_from_the_distribution()
    {
        if (!OperatingSystem.IsWindows())
        {
            await Assert.ThrowsAsync<BusinessException>(() => ThixEngineService.ReadDaemonConfigAsync());
            return;
        }

        using var data = new TestData();
        var calls = new List<string[]>();
        var output = "{\n  \"debug\": true\n}\n";
        ProcessRunner.ForTests = (_, arguments) =>
        {
            calls.Add([.. arguments]);
            return new ProcessResult(0, output, "");
        };

        var notInstalled = await Assert.ThrowsAsync<BusinessException>(() => ThixEngineService.ReadDaemonConfigAsync());
        Assert.Contains("nicht eingerichtet", notInstalled.Message, StringComparison.Ordinal);

        ThixEngineService.UseStateForTests(ThixEngineState.Stopped);
        Assert.Equal("{\n  \"debug\": true\n}", await ThixEngineService.ReadDaemonConfigAsync());
        var read = Assert.Single(calls);
        Assert.Equal(["-d", "ThixDock", "-u", "root", "--exec", "/bin/sh", "-c"], read.Take(7));
        Assert.Contains("cat /etc/docker/daemon.json", read[^1], StringComparison.Ordinal);

        output = "";
        Assert.Equal("{}", await ThixEngineService.ReadDaemonConfigAsync());
    }

    [Fact]
    public async Task Writing_the_configuration_lets_dockerd_check_it_and_restarts_a_running_engine()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var data = new TestData();
        SettingsService.Update(settings => settings with { PublishEnginePipe = false });
        var calls = RecordPrograms(running: true);
        var inputs = new List<string?>();
        ProcessRunner.StandardInputForTests = input => inputs.Add(input);
        ThixEngineService.UseStateForTests(ThixEngineState.Running);
        ThixEngineService.AnswersForTests = true;
        var lines = new List<string>();

        var restarted = await ThixEngineService.WriteDaemonConfigAsync("{\r\n  \"insecure-registries\": [\"nas:5000\"]\r\n}", new SyncProgress(lines.Add));

        Assert.True(restarted);
        Assert.Equal(ThixEngineState.Running, ThixEngineService.State);
        var write = calls.FindIndex(call => call[^1].Contains("dockerd --validate --config-file /etc/docker/daemon.json.new", StringComparison.Ordinal));
        var stop = calls.FindIndex(call => call.Any(argument => argument.Contains("kill -TERM", StringComparison.Ordinal)));
        Assert.True(write >= 0, "dockerd checks the file before it replaces the old one");
        Assert.True(stop > write, "the engine restarts after the file is written");
        Assert.DoesNotContain('\r', calls[write][^1]);
        Assert.Contains("{\n  \"insecure-registries\": [\"nas:5000\"]\n}\n", inputs);
        Assert.Contains(lines, line => line.Contains("Starte", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_stopped_engine_gets_the_configuration_without_a_start()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var data = new TestData();
        var calls = RecordPrograms();
        ThixEngineService.UseStateForTests(ThixEngineState.Stopped);

        Assert.False(await ThixEngineService.WriteDaemonConfigAsync("{ \"debug\": true }"));

        Assert.Equal(ThixEngineState.Stopped, ThixEngineService.State);
        Assert.Single(calls);
    }

    [Fact]
    public async Task A_configuration_dockerd_refuses_is_shown_at_the_editor_and_nothing_restarts()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var data = new TestData();
        var calls = new List<string[]>();
        ProcessRunner.ForTests = (_, arguments) =>
        {
            calls.Add([.. arguments]);
            return arguments[^1].Contains("--validate", StringComparison.Ordinal)
                ? new ProcessResult(3, "", "unable to configure the Docker daemon: the following directives don't match any configuration option: mirrors")
                : new ProcessResult(0, "", "");
        };
        ThixEngineService.UseStateForTests(ThixEngineState.Running);

        var exception = await Assert.ThrowsAsync<BusinessException>(() => ThixEngineService.WriteDaemonConfigAsync("{ \"mirrors\": [] }"));

        Assert.Equal(DaemonConfigSection.Field, exception.Field);
        Assert.Contains("mirrors", exception.Message, StringComparison.Ordinal);
        Assert.Single(calls);
        Assert.Equal(ThixEngineState.Running, ThixEngineService.State);
    }

    [Theory]
    [InlineData("DisableEngineSetup")]
    [InlineData("ReadOnlyEngines")]
    public async Task The_configuration_is_not_written_under_the_policy(string policy)
    {
        using var data = new TestData();
        var calls = RecordPrograms();
        AccessPolicy.UsePolicyReaderForTests(name => name == policy);
        ThixEngineService.UseStateForTests(ThixEngineState.Running);

        await Assert.ThrowsAsync<BusinessException>(() => ThixEngineService.WriteDaemonConfigAsync("{}"));

        Assert.Empty(calls);
    }

    // ---- The docker programs: what answers --------------------------------------------------------------------------------

    [Theory]
    [InlineData("Docker version 29.10.1, build 0a9434d", "29.10.1")]
    [InlineData("v5.8.1\n", "5.8.1")]
    [InlineData("2.29.7-desktop.1", "2.29.7-desktop.1")]
    [InlineData("Docker Compose version v2.40.3", "2.40.3")]
    [InlineData("github.com/docker/buildx v0.39.1 4b8e5ca", "0.39.1")]
    [InlineData("github.com/docker/buildx 0.39.1+unknown", "0.39.1")]
    [InlineData("docker: 'compose' is not a docker command.", null)]
    [InlineData("", null)]
    public void The_version_is_read_from_what_a_program_prints(string output, string? version) =>
        Assert.Equal(version, DockerToolsService.ParseVersion(output));

    [Fact]
    public async Task The_check_asks_docker_compose_and_buildx_for_their_versions()
    {
        using var data = new TestData();
        var asked = new List<string>();
        ProcessRunner.ForTests = (program, arguments) =>
        {
            asked.Add($"{program} {string.Join(' ', arguments)}");
            return arguments[0] switch
            {
                "--version" => new ProcessResult(0, "Docker version 29.10.1, build 0a9434d\n", ""),
                "compose" => new ProcessResult(0, "5.8.1\n", ""),
                _ => new ProcessResult(1, "", "docker: 'buildx' is not a docker command."),
            };
        };

        var status = await DockerToolsService.CheckAsync();

        Assert.Equal(["docker --version", "docker compose version --short", "docker buildx version"], asked);
        Assert.Equal("29.10.1", status.Docker.Version);
        Assert.Equal("5.8.1", status.Compose.Version);
        Assert.False(status.Buildx.IsFound);
        Assert.False(status.IsComplete);
        Assert.Equal("docker", status.DockerPath);
    }

    // ---- Setting them up (Windows): only checked downloads ------------------------------------------------------------------

    [Fact]
    public void The_newest_docker_client_with_a_checksum_is_chosen()
    {
        const string index = """
            <a href="docker-29.10.1.zip">docker-29.10.1.zip</a>
            <a href="docker-cli_29.9.0.zip">docker-cli_29.9.0.zip</a> <a href="docker-cli_29.9.0.zip.sha256">docker-cli_29.9.0.zip.sha256</a>
            <a href="docker-cli_29.10.1.zip">docker-cli_29.10.1.zip</a> <a href="docker-cli_29.10.1.zip.sha256">docker-cli_29.10.1.zip.sha256</a>
            <a href="docker-cli_29.11.0.zip">docker-cli_29.11.0.zip</a>
            """;
        Assert.Equal("docker-cli_29.10.1.zip", DockerToolsService.LatestCliArchive(index));
        Assert.Null(DockerToolsService.LatestCliArchive("<a href=\"docker-28.0.0.zip\">docker-28.0.0.zip</a>"));
    }

    [Fact]
    public void A_checksum_is_found_by_the_name_of_its_file()
    {
        var other = new string('b', 64);
        Assert.Equal(Hash64, DockerToolsService.ParseChecksum($"{Hash64} *docker-cli_29.10.1.zip\n", "docker-cli_29.10.1.zip"));
        Assert.Equal(Hash64, DockerToolsService.ParseChecksum(
            $"{other}  buildx-v0.39.1.linux-amd64\n{Hash64.ToUpperInvariant()}  buildx-v0.39.1.windows-amd64.exe\n", "buildx-v0.39.1.windows-amd64.exe"));
        Assert.Equal(Hash64, DockerToolsService.ParseChecksum(Hash64 + "\n", "docker-compose-windows-x86_64.exe"));

        Assert.Throws<BusinessException>(() => DockerToolsService.ParseChecksum($"{other}  buildx-v0.39.1.linux-amd64\n{Hash64}  other.exe", "buildx-v0.39.1.windows-amd64.exe"));
        Assert.Throws<BusinessException>(() => DockerToolsService.ParseChecksum("<html>Not Found</html>", "docker-cli_29.10.1.zip"));
    }

    [Fact]
    public async Task Setting_up_places_the_checked_programs_and_adds_the_folder_to_the_user_path()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var data = new TestData();
        var path = new FakeUserPath(@"C:\Windows\system32;%USERPROFILE%\bin");
        UserPath.ForTests = path;
        var downloads = new FakeDownloads();
        DockerToolsService.HttpHandlerForTests = () => downloads;
        ProcessRunner.ForTests = AnsweringDocker;
        var lines = new List<string>();

        var status = await DockerToolsService.InstallAsync(new SyncProgress(lines.Add));

        Assert.True(status.IsComplete);
        Assert.Equal(downloads.Docker, File.ReadAllBytes(Path.Combine(DockerToolsService.BinFolder, "docker.exe")));
        Assert.Equal(downloads.Compose, File.ReadAllBytes(Path.Combine(DockerToolsService.PluginsFolder, "docker-compose.exe")));
        Assert.Equal(downloads.Buildx, File.ReadAllBytes(Path.Combine(DockerToolsService.PluginsFolder, "docker-buildx.exe")));
        Assert.Equal(3, File.ReadAllLines(Path.Combine(DockerToolsService.BinFolder, DockerToolsService.RecordFileName)).Length);
        Assert.Equal($@"C:\Windows\system32;%USERPROFILE%\bin;{DockerToolsService.BinFolder}", path.Value);
        Assert.Equal(1, path.Announcements);
        Assert.False(Directory.Exists(Path.Combine(data.Folder, "docker-download")), "no download is left behind");
        Assert.Equal(3, lines.Count(line => line.StartsWith("Geprüft (SHA-256)", StringComparison.Ordinal)));
        Assert.Contains(downloads.Asked, url => url == "https://api.github.com/repos/docker/compose/releases/latest");

        // a second time: the files are renewed, the PATH names the folder once
        await DockerToolsService.InstallAsync();
        Assert.Equal(1, path.Value!.Split(';').Count(entry => entry == DockerToolsService.BinFolder));
        Assert.Equal(1, path.Announcements);
    }

    [Theory]
    [InlineData("docker")]
    [InlineData("compose")]
    [InlineData("buildx")]
    public async Task A_download_that_differs_from_its_checksum_is_never_used(string tampered)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var data = new TestData();
        var path = new FakeUserPath(@"C:\Windows\system32");
        UserPath.ForTests = path;
        var downloads = new FakeDownloads { Tampered = tampered };
        DockerToolsService.HttpHandlerForTests = () => downloads;
        ProcessRunner.ForTests = AnsweringDocker;

        var exception = await Assert.ThrowsAsync<BusinessException>(() => DockerToolsService.InstallAsync());

        Assert.Contains("SHA-256 stimmt nicht", exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(DockerToolsService.BinFolder, "docker.exe")));
        Assert.False(Directory.Exists(DockerToolsService.PluginsFolder));
        Assert.Equal(@"C:\Windows\system32", path.Value);
        Assert.False(Directory.Exists(Path.Combine(data.Folder, "docker-download")));
    }

    [Fact]
    public async Task A_missing_checksum_stops_the_setup_before_any_download()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var data = new TestData();
        var downloads = new FakeDownloads { Index = "<a href=\"docker-cli_29.10.1.zip\">docker-cli_29.10.1.zip</a>" };
        DockerToolsService.HttpHandlerForTests = () => downloads;

        var exception = await Assert.ThrowsAsync<BusinessException>(() => DockerToolsService.InstallAsync());

        Assert.Contains("Prüfsumme", exception.Message, StringComparison.Ordinal);
        Assert.Equal([DockerToolsService.DockerStaticIndex], downloads.Asked);
    }

    [Fact]
    public async Task Buildx_is_checked_with_the_signed_checksums_when_checksums_txt_leaves_windows_out()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var data = new TestData();
        UserPath.ForTests = new FakeUserPath(@"C:\Windows\system32");
        var downloads = new FakeDownloads { SignedChecksumsOnly = true };
        DockerToolsService.HttpHandlerForTests = () => downloads;
        ProcessRunner.ForTests = AnsweringDocker;

        var status = await DockerToolsService.InstallAsync();

        Assert.True(status.IsComplete);
        Assert.Equal(downloads.Buildx, File.ReadAllBytes(Path.Combine(DockerToolsService.PluginsFolder, "docker-buildx.exe")));
        Assert.Contains(downloads.Asked, url => url.EndsWith("/v0.39.1/checksums-signed.txt", StringComparison.Ordinal));

        // neither file names it: the setup stops and places nothing unchecked
        var missing = new FakeDownloads { SignedChecksumsOnly = true, NoBuildxChecksum = true };
        DockerToolsService.HttpHandlerForTests = () => missing;
        File.Delete(Path.Combine(DockerToolsService.PluginsFolder, "docker-buildx.exe"));
        var exception = await Assert.ThrowsAsync<BusinessException>(() => DockerToolsService.InstallAsync());
        Assert.Contains("Prüfsumme", exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(DockerToolsService.PluginsFolder, "docker-buildx.exe")));
    }

    [Fact]
    public async Task The_docker_programs_are_not_set_up_under_the_policy()
    {
        using var data = new TestData();
        AccessPolicy.UsePolicyReaderForTests(name => name == "DisableEngineSetup");

        var exception = await Assert.ThrowsAsync<BusinessException>(() => DockerToolsService.InstallAsync());

        Assert.Contains("DisableEngineSetup", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Removing_takes_the_folder_out_of_the_path_and_only_the_files_thixdock_placed()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var data = new TestData();
        var path = new FakeUserPath(@"C:\Windows\system32");
        UserPath.ForTests = path;
        DockerToolsService.HttpHandlerForTests = () => new FakeDownloads();
        ProcessRunner.ForTests = AnsweringDocker;
        await DockerToolsService.InstallAsync();
        var compose = Path.Combine(DockerToolsService.PluginsFolder, "docker-compose.exe");
        File.WriteAllText(compose, "another program put its own compose here since");
        var log = new List<string>();

        DockerToolsService.RemoveInstalled(log.Add);

        Assert.Equal(@"C:\Windows\system32", path.Value);
        Assert.False(File.Exists(Path.Combine(DockerToolsService.BinFolder, "docker.exe")));
        Assert.False(File.Exists(Path.Combine(DockerToolsService.PluginsFolder, "docker-buildx.exe")));
        Assert.True(File.Exists(compose));
        Assert.False(File.Exists(Path.Combine(DockerToolsService.BinFolder, DockerToolsService.RecordFileName)));
        Assert.Single(log);

        // nothing set up: nothing to do, the PATH is not even read
        UserPath.ForTests = null;
        DockerToolsService.RemoveInstalled(log.Add);
        Assert.Single(log);
    }

    [Fact]
    public void The_user_path_gets_the_folder_once_and_loses_every_spelling_of_it()
    {
        Assert.Equal(@"C:\a;C:\b", UserPath.WithFolder(@"C:\a", @"C:\b"));
        Assert.Equal(@"C:\b", UserPath.WithFolder(null, @"C:\b"));
        Assert.Null(UserPath.WithFolder(@"C:\a;c:\B\", @"C:\b"));
        Assert.Equal(@"C:\a;D:\x", UserPath.WithFolder(@"C:\a;;", @"D:\x"));
        Assert.Equal(@"C:\a;C:\c", UserPath.WithoutFolder(@"C:\a;C:\B\;C:\c;c:\b", @"C:\b"));
        Assert.Null(UserPath.WithoutFolder(@"C:\a", @"C:\b"));
        Assert.Null(UserPath.WithoutFolder(null, @"C:\b"));
    }

    // ---- macOS: Homebrew's plugin folder in ~/.docker/config.json -----------------------------------------------------------

    [Fact]
    public void The_plugin_folder_joins_the_docker_configuration_and_every_other_key_stays()
    {
        const string folder = "/opt/homebrew/lib/docker/cli-plugins";
        var merged = DockerToolsService.MergeCliPluginsFolder("""{ "auths": { "ghcr.io": {} }, "credsStore": "osxkeychain", "cliPluginsExtraDirs": ["/usr/local/lib/docker/cli-plugins"] }""", folder)!;
        var root = JsonNode.Parse(merged)!.AsObject();
        Assert.Equal("osxkeychain", (string?)root["credsStore"]);
        Assert.NotNull(root["auths"]!["ghcr.io"]);
        Assert.Equal(["/usr/local/lib/docker/cli-plugins", folder], root["cliPluginsExtraDirs"]!.AsArray().Select(entry => (string?)entry));

        Assert.Null(DockerToolsService.MergeCliPluginsFolder(merged, folder + "/"));
        Assert.Equal([folder], JsonNode.Parse(DockerToolsService.MergeCliPluginsFolder(null, folder)!)!["cliPluginsExtraDirs"]!.AsArray().Select(entry => (string?)entry));
        Assert.Throws<BusinessException>(() => DockerToolsService.MergeCliPluginsFolder("{ \"auths\": ", folder));
        Assert.Throws<BusinessException>(() => DockerToolsService.MergeCliPluginsFolder("[]", folder));
        Assert.Throws<BusinessException>(() => DockerToolsService.MergeCliPluginsFolder("{ \"cliPluginsExtraDirs\": \"/x\" }", folder));
    }

    [Fact]
    public async Task Homebrews_prefix_names_the_plugin_folder_in_the_configuration_file()
    {
        using var data = new TestData();
        ProcessRunner.ForTests = (_, arguments) => arguments.SequenceEqual(["--prefix"]) ? new ProcessResult(0, "/usr/local\n", "") : new ProcessResult(0, "", "");
        File.WriteAllText(DockerToolsService.DockerConfigFile, "{ \"credsStore\": \"osxkeychain\" }");

        await DockerToolsService.ConfigureMacPluginsAsync("/usr/local/bin/brew", null, CancellationToken.None);
        var first = File.ReadAllText(DockerToolsService.DockerConfigFile);
        await DockerToolsService.ConfigureMacPluginsAsync("/usr/local/bin/brew", null, CancellationToken.None);

        var root = JsonNode.Parse(File.ReadAllText(DockerToolsService.DockerConfigFile))!;
        Assert.Equal("osxkeychain", (string?)root["credsStore"]);
        Assert.Equal(["/usr/local/lib/docker/cli-plugins"], root["cliPluginsExtraDirs"]!.AsArray().Select(entry => (string?)entry));
        Assert.Equal(first, File.ReadAllText(DockerToolsService.DockerConfigFile));
    }

    // ---- The page -------------------------------------------------------------------------------------------------------------

    [AvaloniaFact]
    public void The_engine_settings_show_the_docker_programs_and_set_them_up()
    {
        using var data = new TestData();
        ProcessRunner.ForTests = (_, arguments) => arguments[0] == "--version"
            ? new ProcessResult(0, "Docker version 29.10.1, build 0a9434d", "")
            : new ProcessResult(1, "", "not a docker command");
        var window = Open();
        window.ShowSettings(SettingsPage.EngineTab);
        var section = window.SettingsPage.DockerToolsSection;
        WaitUntil(window, () => section.Rows[0].Version is not null);
        Settle(window);
        if (!DockerToolsService.IsSupported)
        {
            Assert.False(section.IsVisible);
            window.Close();
            return;
        }

        Assert.True(section.IsVisible);
        Assert.Equal(["Version 29.10.1", "Nicht gefunden", "Nicht gefunden"], section.Rows.Select(row => row.StateText));
        Assert.Equal(["docker", "docker compose", "docker buildx"], section.Rows.Select(row => row.Row.Title));
        Assert.True(section.InstallButton.IsEnabled);
        Assert.False(section.PolicyNote.IsVisible);
        Assert.Equal("docker-Programme einrichten …", Label(section.InstallButton));
        Save(window, "engine-settings-docker");

        if (OperatingSystem.IsWindows())
        {
            UserPath.ForTests = new FakeUserPath(null);
            DockerToolsService.HttpHandlerForTests = () => new FakeDownloads();
            ProcessRunner.ForTests = AnsweringDocker;
            Dispatcher.UIThread.InvokeAsync(section.InstallAsync);
            WaitUntil(window, () => section.Message.IsVisible);
            Assert.Equal("check-circle", IconOf(section.Message));
            Assert.All(section.Rows, row => Assert.StartsWith("Version ", row.StateText, StringComparison.Ordinal));
            Assert.Equal("docker-Programme erneuern …", Label(section.InstallButton));
            Assert.True(section.Log.IsVisible);
        }

        window.Close();
    }

    [AvaloniaFact]
    public void The_policy_switches_the_setup_of_the_docker_programs_off()
    {
        using var data = new TestData();
        AccessPolicy.UsePolicyReaderForTests(name => name == "DisableEngineSetup");
        var window = Open();
        window.ShowSettings(SettingsPage.EngineTab);
        Settle(window, waitLonger: true);
        var section = window.SettingsPage.DockerToolsSection;
        if (DockerToolsService.IsSupported)
        {
            Assert.False(section.InstallButton.IsEnabled);
            Assert.True(section.PolicyNote.IsVisible);
            Assert.True(section.CheckButton.IsEnabled);
        }

        window.Close();
    }

    [AvaloniaFact]
    public void The_engine_configuration_is_edited_checked_and_saved_in_the_settings()
    {
        using var data = new TestData();
        SettingsService.Update(settings => settings with { PublishEnginePipe = false });
        var calls = RecordPrograms(running: true, daemonConfig: "{\n  \"debug\": true\n}\n");
        ThixEngineService.UseStateForTests(ThixEngineState.NotInstalled);
        var window = Open();
        window.ShowSettings(SettingsPage.EngineTab);
        Settle(window);
        var section = window.SettingsPage.DaemonConfigSection;
        Assert.False(section.IsVisible); // not set up: nothing to configure

        ThixEngineService.UseStateForTests(ThixEngineState.Running);
        ThixEngineService.AnswersForTests = true;
        window.ShowSettings(SettingsPage.EngineTab);
        section.Update();
        Settle(window);
        if (!ThixEngineService.CanEditDaemonConfig)
        {
            Assert.False(section.IsVisible); // macOS: Colima keeps it in colima.yaml
            window.Close();
            return;
        }

        Assert.True(section.IsVisible);
        Assert.False(section.IsEditing);
        Assert.True(section.EditButton.IsEnabled);
        Dispatcher.UIThread.InvokeAsync(section.OpenAsync);
        WaitUntil(window, () => section.IsEditing);
        Assert.Equal("{\n  \"debug\": true\n}", section.Editor.Text);
        Assert.Equal("Speichern und neu starten", Label(section.SaveButton));
        Save(window, "engine-settings-daemon");

        // a mistake is shown at the editor, nothing is written
        section.Editor.Text = "{ \"debug\": true, }";
        Dispatcher.UIThread.InvokeAsync(section.SaveAsync);
        WaitUntil(window, () => FieldError(section, DaemonConfigSection.Field) is { Length: > 0 });
        Assert.Contains("kein gültiges JSON", FieldError(section, DaemonConfigSection.Field), StringComparison.Ordinal);
        Assert.DoesNotContain(calls, call => call[^1].Contains("--validate", StringComparison.Ordinal));

        // a good one is written and the engine restarts
        section.Editor.Text = "{ \"registry-mirrors\": [\"https://mirror.example.com\"] }";
        Dispatcher.UIThread.InvokeAsync(section.SaveAsync);
        WaitUntil(window, () => section.Message.IsVisible);
        Assert.Equal("check-circle", IconOf(section.Message));
        Assert.Contains("neuen Konfiguration", section.Message.Text, StringComparison.Ordinal);
        Assert.True(string.IsNullOrEmpty(FieldError(section, DaemonConfigSection.Field)));
        Assert.Contains(calls, call => call[^1].Contains("--validate", StringComparison.Ordinal));
        Assert.Contains(calls, call => call.Any(argument => argument.Contains("kill -TERM", StringComparison.Ordinal)));
        Assert.Equal(ThixEngineState.Running, ThixEngineService.State);

        Click(section.CloseButton);
        Settle(window);
        Assert.False(section.IsEditing);
        Assert.True(section.EditButton.IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public void Read_only_engines_lock_the_configuration_and_the_start_and_stop_on_the_card()
    {
        using var data = new TestData();
        RecordPrograms();
        AccessPolicy.UsePolicyReaderForTests(name => name == "ReadOnlyEngines");
        ThixEngineService.UseStateForTests(ThixEngineState.Running);
        var window = Open();

        window.ShowSettings(SettingsPage.EngineTab);
        var section = window.SettingsPage.DaemonConfigSection;
        section.Update();
        Settle(window);
        if (ThixEngineService.CanEditDaemonConfig)
        {
            Assert.True(section.IsVisible);
            Assert.False(section.EditButton.IsEnabled);
        }

        window.ShowEngines();
        var card = window.EnginesPage.EngineCard;
        card.Refresh();
        Settle(window);
        if (ThixEngineService.IsSupported)
        {
            Assert.True(card.StopButton.IsVisible);
            Assert.False(card.StopButton.IsEnabled);
            Assert.False(card.RestartButton.IsEnabled);
            Assert.True(card.PolicyNote.IsVisible);
            Assert.Contains("Starten und Stoppen", card.PolicyNote.Text, StringComparison.Ordinal);
            Assert.True(card.RemoveButton.IsEnabled); // removing is DisableEngineSetup's, not ReadOnlyEngines'
        }

        window.Close();
    }

    [AvaloniaFact]
    public void The_tray_offers_start_and_stop_only_where_the_policy_allows_them()
    {
        using var data = new TestData();
        RecordPrograms();
        ThixEngineService.UseStateForTests(ThixEngineState.Running);
        Connect();
        using (var tray = new Tray.TrayIcon(App.Instance))
        {
            Assert.Equal(ThixEngineService.IsSupported, tray.Menu.Build().Any(entry => entry.Text == "ThixDock-Engine stoppen"));
        }

        foreach (var policy in new[] { "DisableEngineSetup", "ReadOnlyEngines" })
        {
            AccessPolicy.UsePolicyReaderForTests(name => name == policy);
            using var tray = new Tray.TrayIcon(App.Instance);
            Assert.DoesNotContain(tray.Menu.Build(), entry => entry.Text == "ThixDock-Engine stoppen");
        }
    }

    // ---- Helpers --------------------------------------------------------------------------------------------------------------

    /// <summary>Every program answered (wsl of the ThixDock engine): the calls are recorded; "--list --running" says whether the distribution runs.</summary>
    private static List<string[]> RecordPrograms(bool running = false, string daemonConfig = "")
    {
        var calls = new List<string[]>();
        ProcessRunner.ForTests = (_, arguments) =>
        {
            lock (calls)
            {
                calls.Add([.. arguments]);
            }

            if (arguments.Contains("--running"))
            {
                return new ProcessResult(running ? 0 : 1, running ? "ThixDock\r\n" : "", "");
            }

            return arguments.Count > 0 && arguments[^1].StartsWith("cat /etc/docker/daemon.json", StringComparison.Ordinal)
                ? new ProcessResult(0, daemonConfig, "")
                : new ProcessResult(0, "", "");
        };
        return calls;
    }

    /// <summary>A docker with compose and buildx that answer.</summary>
    private static ProcessResult AnsweringDocker(string program, IReadOnlyList<string> arguments) => arguments[0] switch
    {
        "--version" => new ProcessResult(0, "Docker version 29.10.1, build 0a9434d", ""),
        "compose" => new ProcessResult(0, "5.8.1", ""),
        "buildx" => new ProcessResult(0, "github.com/docker/buildx v0.39.1 4b8e5ca", ""),
        _ => new ProcessResult(0, "", ""),
    };

    /// <summary>download.docker.com and GitHub in memory: the index, the docker-cli zip, compose and buildx, each with its published checksum.</summary>
    private sealed class FakeDownloads : HttpMessageHandler
    {
        private static readonly bool Arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;

        public FakeDownloads()
        {
            using var zip = new MemoryStream();
            using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var entry = archive.CreateEntry("docker/docker.exe").Open())
                {
                    entry.Write(Docker);
                }

                using var readme = new StreamWriter(archive.CreateEntry("docker/README.md").Open());
                readme.Write("docker");
            }

            Zip = zip.ToArray();
            Index = """<a href="docker-cli_29.10.1.zip">docker-cli_29.10.1.zip</a> <a href="docker-cli_29.10.1.zip.sha256">docker-cli_29.10.1.zip.sha256</a>""";
        }

        public byte[] Docker { get; } = Encoding.UTF8.GetBytes("MZ docker 29.10.1");

        public byte[] Compose { get; } = Encoding.UTF8.GetBytes("MZ docker-compose 5.8.1");

        public byte[] Buildx { get; } = Encoding.UTF8.GetBytes("MZ docker-buildx 0.39.1");

        public byte[] Zip { get; }

        public string Index { get; set; }

        /// <summary>buildx since v0.39: checksums.txt leaves the Windows files out, only checksums-signed.txt names them.</summary>
        public bool SignedChecksumsOnly { get; set; }

        /// <summary>With <see cref="SignedChecksumsOnly"/>: checksums-signed.txt is missing too (404).</summary>
        public bool NoBuildxChecksum { get; set; }

        /// <summary>Which download comes back different from its checksum (docker, compose, buildx).</summary>
        public string? Tampered { get; set; }

        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            lock (Asked)
            {
                Asked.Add(url);
            }

            var composeFile = $"docker-compose-windows-{(Arm ? "aarch64" : "x86_64")}.exe";
            var buildxFile = $"buildx-v0.39.1.windows-{(Arm ? "arm64" : "amd64")}.exe";
            HttpResponseMessage response = url switch
            {
                DockerToolsService.DockerStaticIndex => Text(Index),
                DockerToolsService.DockerStaticIndex + "docker-cli_29.10.1.zip.sha256" => Text($"{Sha(Zip)} *docker-cli_29.10.1.zip\n"),
                DockerToolsService.DockerStaticIndex + "docker-cli_29.10.1.zip" => Bytes(Tampered == "docker" ? [.. Zip, 0] : Zip),
                "https://api.github.com/repos/docker/compose/releases/latest" => Text("""{ "tag_name": "v5.8.1", "name": "v5.8.1" }"""),
                "https://api.github.com/repos/docker/buildx/releases/latest" => Text("""{ "tag_name": "v0.39.1" }"""),
                _ when url == $"https://github.com/docker/compose/releases/download/v5.8.1/{composeFile}.sha256" => Text($"{Sha(Compose)} *{composeFile}\n"),
                _ when url == $"https://github.com/docker/compose/releases/download/v5.8.1/{composeFile}" => Bytes(Tampered == "compose" ? [.. Compose, 0] : Compose),
                "https://github.com/docker/buildx/releases/download/v0.39.1/checksums.txt" => SignedChecksumsOnly
                    ? Text($"{new string('c', 64)} *buildx-v0.39.1.linux-amd64\n")
                    : Text($"{new string('c', 64)}  buildx-v0.39.1.linux-amd64\n{Sha(Buildx)}  {buildxFile}\n"),
                "https://github.com/docker/buildx/releases/download/v0.39.1/checksums-signed.txt" when SignedChecksumsOnly && !NoBuildxChecksum =>
                    Text($"{new string('c', 64)} *buildx-v0.39.1.linux-amd64\n{Sha(Buildx)} *{buildxFile}\n"),
                _ when url == $"https://github.com/docker/buildx/releases/download/v0.39.1/{buildxFile}" => Bytes(Tampered == "buildx" ? [.. Buildx, 0] : Buildx),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
            return Task.FromResult(response);
        }

        private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

        private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

        private static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    }

    /// <summary>Progress that reports at once (Progress&lt;T&gt; posts to the pool: a test would read the lines too early).</summary>
    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    private static string Label(Button button) => button.Content is IconLabel label ? label.Text ?? "" : button.Content?.ToString() ?? "";

    private static string? IconOf(InfoBar bar) => ((DockPanel)bar.Child!).Children.OfType<MatIcon>().First().Icon;

    private static void Click(Button button) => button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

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
