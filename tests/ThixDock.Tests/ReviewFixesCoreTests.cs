using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using MatCloud.Contract;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// The review fixes of the core package: a try of the Mac bundle from the disk image does not keep the first start from "Programme" from
/// applying installer.json, nothing the cloud sends becomes a second command of "security -i", the clean-up of the update channel never deletes
/// a file the manifest in the release names, and a row deleted while the cloud refuses its push still sends its delete. Nothing here touches
/// the real computer: autostart in memory, the cloud is <see cref="FakeCloud"/>, the channel script runs on text files of the test folder.
/// </summary>
public sealed class ReviewFixesCoreTests : IDisposable
{
    private const string Server = "https://cloud.example.test";
    private const string MacExecutable = "/Applications/ThixDock.app/Contents/MacOS/ThixDock";
    private const string DiskImageExecutable = "/Volumes/ThixDock/ThixDock.app/Contents/MacOS/ThixDock";
    private const string TranslocatedExecutable = "/private/var/folders/xy/T/AppTranslocation/1234/d/ThixDock.app/Contents/MacOS/ThixDock";

    private readonly TestData _data = new();
    private readonly FakeCloud _cloud = new();

    public ReviewFixesCoreTests()
    {
        AppInfo.Pin("1.0.0", "release", 10, "ANNA-PC");
    }

    public void Dispose()
    {
        AutostartService.UseInMemoryEntry(null);
        AppInfo.Pin(null);
        _data.Dispose();
    }

    // ---- #13: the first start from "Programme" after a try from the disk image ------------------------------------

    [Fact]
    public void A_try_from_the_disk_image_does_not_keep_the_first_installed_start_from_applying_the_defaults()
    {
        AutostartService.UseInMemoryEntry(false);

        // opened from the disk image (and once straight from the download): nothing applied, the settings it begins are marked
        InstallerOptions.ApplyOnFirstStartOfBundle(DiskImageExecutable, _ => { });
        Assert.True(SettingsService.HasSavedSettings);
        Assert.True(SettingsService.Get().CreatedByTrialRun);
        SettingsService.Remember(settings => settings with { WindowWidth = 1000, IsSidebarCollapsed = true });
        InstallerOptions.ApplyOnFirstStartOfBundle(TranslocatedExecutable, _ => { });
        Assert.False(AutostartService.IsEnabled());
        Assert.False(SettingsService.Get().InstallOptionsApplied);

        // dragged into "Programme" and started there: the defaults of installer.json come, once
        var log = new List<string>();
        InstallerOptions.ApplyOnFirstStartOfBundle(MacExecutable, log.Add);

        Assert.False(AutostartService.IsEnabled(), "installer.json: no autostart");
        Assert.True(SettingsService.Get().InstallUpdatesAutomatically);
        Assert.True(SettingsService.Get().InstallOptionsApplied);
        Assert.Contains(log, line => line.StartsWith("Erster Start", StringComparison.Ordinal));
        Assert.Contains("Kein Autostart", log);
        Assert.Equal(1000, SettingsService.Get().WindowWidth);
    }

    [Fact]
    public void A_try_from_the_disk_image_after_an_installation_keeps_what_the_user_chose()
    {
        AutostartService.UseInMemoryEntry(false);
        SettingsService.Update(settings => settings with { InstallUpdatesAutomatically = false }); // an earlier installed ThixDock

        InstallerOptions.ApplyOnFirstStartOfBundle(DiskImageExecutable, _ => { });
        Assert.False(SettingsService.Get().CreatedByTrialRun);

        InstallerOptions.ApplyOnFirstStartOfBundle(MacExecutable, _ => { });
        Assert.False(AutostartService.IsEnabled());
        Assert.False(SettingsService.Get().InstallUpdatesAutomatically);
        Assert.True(SettingsService.Get().InstallOptionsApplied);
    }

    // ---- #14: security -i ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("abc\ndelete-keychain /Users/anna/Library/Keychains/login.keychain-db")]
    [InlineData("abc\rdelete-generic-password -s other")]
    [InlineData("abc\0def")]
    [InlineData("abc\tdef")]
    public void A_value_with_a_control_character_never_reaches_security(string value)
    {
        var asSecret = Assert.Throws<InvalidOperationException>(() => TokenStore.KeychainAddCommand("anna@https://cloud.example.test", value));
        var asAccount = Assert.Throws<InvalidOperationException>(() => TokenStore.KeychainAddCommand(value + "@https://cloud.example.test", "token"));

        // the value (it may be the secret) is never part of the message
        Assert.DoesNotContain("def", asSecret.Message + asAccount.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("delete-", asSecret.Message + asAccount.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_secret_goes_to_security_hex_encoded_on_one_line()
    {
        const string secret = "to\"k\\en 1 -w \"x\" ä";

        var command = TokenStore.KeychainAddCommand("an\"na@https://cloud.example.test", secret);

        const string prefix = "add-generic-password -U -a \"an\\\"na@https://cloud.example.test\" -s \"info.schmoldt.thixdock.cloud\" -X ";
        Assert.StartsWith(prefix, command, StringComparison.Ordinal);
        var hex = command[prefix.Length..];
        Assert.Matches("^[0-9a-f]+$", hex);
        Assert.Equal(secret, Encoding.UTF8.GetString(Convert.FromHexString(hex)));
        Assert.DoesNotContain('\n', command);
    }

    [Fact]
    public async Task A_sign_in_whose_token_holds_a_line_break_is_refused_and_nothing_is_kept()
    {
        CloudClient.HandlerForTests = () => new LoginAnswer(_cloud, new DeviceLoginResponse(
            "x\ndelete-keychain /Users/anna/Library/Keychains/login.keychain-db", 7,
            new AccountInfo(FakeCloud.UserName, FakeCloud.DisplayName, "ANNA-PC", CloudApps.Dock, "test")));

        var error = await Assert.ThrowsAsync<BusinessException>(() => SyncService.ConnectAsync(Server, FakeCloud.UserName, FakeCloud.Password, "ANNA-PC"));

        Assert.Equal("Die MatCloud hat eine ungültige Anmeldung geschickt.", error.Message);
        Assert.False(SyncService.IsConnected);
        Assert.Equal("", SettingsService.Get().Cloud.ProtectedToken);
        Assert.Null(TokenStore.Read($"{FakeCloud.UserName}@{Server}", "test"));
        Assert.Equal(CloudState.Off, SyncService.Status.State);
    }

    [Fact]
    public async Task A_sign_in_whose_user_name_holds_a_line_break_is_refused()
    {
        CloudClient.HandlerForTests = () => new LoginAnswer(_cloud, new DeviceLoginResponse("token-1", 7,
            new AccountInfo("anna\ndelete-generic-password -s other", FakeCloud.DisplayName, "ANNA-PC", CloudApps.Dock, "test")));

        await Assert.ThrowsAsync<BusinessException>(() => SyncService.ConnectAsync(Server, FakeCloud.UserName, FakeCloud.Password, "ANNA-PC"));

        Assert.False(SyncService.IsConnected);
    }

    // ---- #15: the clean-up of the update channel -------------------------------------------------------------------

    [Fact]
    public void A_rerun_of_an_older_run_neither_publishes_nor_deletes_what_the_manifest_names()
    {
        if (Bash() is not { } bash)
        {
            return; // no bash of its own on this computer (never the WSL one): CI has it on every runner
        }

        // the channel has build 52; a re-run of run 50 must not publish over it
        var newer = Manifest("newer.json", 52, "52.1");
        Assert.Equal("52", RunChannelScript(bash, "", "published-build", newer));
        Assert.Equal("0", RunChannelScript(bash, "", "published-build", Path.Combine(_data.Folder, "none.json")));

        // a re-run of the newest build (50, attempt 2): its own packages and the manifest's stay, also when the others are newer by number
        var assets = string.Join('\n', Packages("50.2").Concat(Packages("51.1")).Concat(Packages("52.1"))
            .Concat(["ThixDockSetup.exe", "thixdock-update.json"]));
        var live = Manifest("live.json", 50, "50.2");
        var obsolete = RunChannelScript(bash, assets, "cleanup", live, "50.2").Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.All(Packages("50.2"), name => Assert.DoesNotContain(name, obsolete));
        Assert.All(Packages("52.1"), name => Assert.DoesNotContain(name, obsolete)); // the newest other build
        Assert.Equal(Packages("51.1").Order(), obsolete.Order());

        // the manifest in the release names an older build than this run (another run won meanwhile): its files stay too
        var other = Manifest("other.json", 51, "51.1");
        obsolete = RunChannelScript(bash, assets, "cleanup", other, "52.1").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.All(Packages("51.1"), name => Assert.DoesNotContain(name, obsolete));
        Assert.All(Packages("52.1"), name => Assert.DoesNotContain(name, obsolete));
        Assert.Equal(Packages("50.2").Order(), obsolete.Order());

        // a normal run: this build and the one before stay
        obsolete = RunChannelScript(bash, assets, "cleanup", newer, "52.1").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(Packages("50.2").Order(), obsolete.Order());

        // no manifest to compare with: nothing goes
        Assert.Equal("", RunChannelScript(bash, assets, "cleanup", Path.Combine(_data.Folder, "none.json"), "52.1"));
    }

    /// <summary>The packages of one build in the channel: the ones the manifest names and the disk images the store on thixapps.de links.</summary>
    private static string[] Packages(string id) =>
    [
        $"ThixDockSetup-{id}.exe", $"ThixDock-macOS-arm64-{id}.zip", $"ThixDock-macOS-x64-{id}.zip",
        $"ThixDock-macOS-arm64-{id}.dmg", $"ThixDock-macOS-x64-{id}.dmg",
    ];

    /// <summary>A manifest as the CI writes it (the heredoc of "Write update manifest").</summary>
    private string Manifest(string name, int build, string id)
    {
        var path = Path.Combine(_data.Folder, name);
        File.WriteAllText(path, $$"""
            {
              "version": "nightly-{{build}}-20261202",
              "channel": "nightly",
              "buildNumber": {{build}},
              "setup": "ThixDockSetup-{{id}}.exe",
              "sha256": "00",
              "installer": { "autostart": { "default": true }, "fileTypes": [] },
              "packages": {
                "win-x64": { "file": "ThixDockSetup-{{id}}.exe", "sha256": "00" },
                "osx-arm64": { "file": "ThixDock-macOS-arm64-{{id}}.zip", "sha256": "00" },
                "osx-x64": { "file": "ThixDock-macOS-x64-{{id}}.zip", "sha256": "00" }
              }
            }
            """.Replace("\r\n", "\n"));
        return path;
    }

    /// <summary>A bash of its own: Git's on Windows (never System32\bash.exe, which is WSL), /bin/bash elsewhere.</summary>
    private static string? Bash()
    {
        var candidate = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe")
            : "/bin/bash";
        return File.Exists(candidate) ? candidate : null;
    }

    private static string RunChannelScript(string bash, string input, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(bash)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(Path.Combine(Repository.Root, "scripts", "update-channel.sh").Replace('\\', '/'));
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument.Replace('\\', '/'));
        }

        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            process.StandardInput.Write(input + "\n");
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // the script had its answer without reading the input, and was gone already
        }

        Assert.True(process.WaitForExit(30_000), "the channel script did not end");
        Assert.True(process.ExitCode == 0, $"the channel script failed ({process.ExitCode}): {errors.Result}");
        return output.Result.Replace("\r\n", "\n").Trim();
    }

    // ---- #16: a delete while the cloud refuses the push ------------------------------------------------------------

    [Fact]
    public async Task A_row_deleted_while_the_cloud_refuses_its_push_still_sends_its_delete()
    {
        CloudClient.HandlerForTests = () => _cloud;
        var template = TemplateService.Create("Postgres", "", new RunSpec { Image = "postgres:16-alpine" });
        await SyncService.ConnectAsync(Server, FakeCloud.UserName, FakeCloud.Password, "ANNA-PC");
        SyncService.Stop(); // step by step from here
        await SyncService.SyncOnceAsync();
        Assert.Single(_cloud.Live("templates"));

        // the edit goes up; the cloud refuses the batch and then the single item – and the user deletes the template meanwhile
        TemplateService.Update(template.Id, "Postgres 17", "", new RunSpec { Image = "postgres:17-alpine" });
        var pushes = 0;
        CloudClient.HandlerForTests = () => new RefusingPush(_cloud, () =>
        {
            pushes++;
            if (pushes == 2)
            {
                Thread.Sleep(5);
                TemplateService.Delete(template.Id);
            }

            return pushes <= 2;
        });

        await SyncService.SyncOnceAsync();

        Assert.True(pushes > 2, "the tombstone went up after the refused edit");
        Assert.True(_cloud.Items[("templates", template.Id.ToString("D"))].IsDeleted);
        Assert.Empty(_cloud.Live("templates"));
        Assert.Null(DockStore.StateOf(EntityKind.Template, template.Id)); // the cloud has the delete: the tombstone went
    }

    [Fact]
    public async Task A_refused_row_that_did_not_change_stays_here_only_and_so_does_a_refused_delete()
    {
        CloudClient.HandlerForTests = () => _cloud;
        var template = TemplateService.Create("Postgres", "", new RunSpec { Image = "postgres:16-alpine" });
        await SyncService.ConnectAsync(Server, FakeCloud.UserName, FakeCloud.Password, "ANNA-PC");
        SyncService.Stop();
        await SyncService.SyncOnceAsync();

        CloudClient.HandlerForTests = () => new RefusingPush(_cloud, () => true);
        TemplateService.Update(template.Id, "Postgres 17", "", new RunSpec { Image = "postgres:17-alpine" });
        await SyncService.SyncOnceAsync();
        Assert.Equal(SyncState.LocalOnly, DockStore.StateOf(EntityKind.Template, template.Id)?.State);

        // a delete the cloud refuses does not go up again and again
        TemplateService.Delete(template.Id);
        Assert.Equal(SyncState.Pending, DockStore.StateOf(EntityKind.Template, template.Id)?.State);
        await SyncService.SyncOnceAsync();
        Assert.True(DockStore.StateOf(EntityKind.Template, template.Id) is { IsDeleted: true, State: SyncState.LocalOnly });
    }

    /// <summary>The cloud, but it answers the sign-in with <paramref name="login"/> (what a malicious or broken server could send).</summary>
    private sealed class LoginAnswer(FakeCloud cloud, DeviceLoginResponse login) : DelegatingHandler(cloud)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == CloudContract.DeviceLogin)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(login, options: CloudContract.Json) };
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>The cloud, but a push is answered 400 while <paramref name="refuse"/> says so (it runs during the round trip of each push).</summary>
    private sealed class RefusingPush(FakeCloud cloud, Func<bool> refuse) : DelegatingHandler(cloud)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == SyncContract.Push && refuse())
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = JsonContent.Create(new ApiError("Dieser Eintrag wird nicht angenommen."), options: CloudContract.Json),
                };
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
