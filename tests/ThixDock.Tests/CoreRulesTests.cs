using System.Diagnostics;
using MatCloud.Contract;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// The fixes of the core and platform rules: the UI opens addresses through the system actions of Core, "--configure" respects a locked
/// configuration, the first start of a Mac bundle applies installer.json once, the LaunchAgent of a removed bundle removes itself, a failed
/// update is not installed again in a loop, a local change wakes the sync, the policy DisableCloud stops a running sync, a delete during a push
/// is not lost, and the Keychain gets the token through the input of "security", never its command line. Nothing here touches the real
/// computer: the autostart lives in memory or in the test folder, the cloud is <see cref="FakeCloud"/>.
/// </summary>
public sealed class CoreRulesTests : IDisposable
{
    private const string Server = "https://cloud.example.test";
    private const string MacExecutable = "/Applications/ThixDock.app/Contents/MacOS/ThixDock";
    private const string DiskImageExecutable = "/Volumes/ThixDock/ThixDock.app/Contents/MacOS/ThixDock";

    private readonly TestData _data = new();
    private readonly FakeCloud _cloud = new();

    public CoreRulesTests()
    {
        AppInfo.Pin("1.0.0", "release", 10, "ANNA-PC");
    }

    public void Dispose()
    {
        AutostartService.UseLaunchAgentFolderForTests(null);
        AutostartService.UseInMemoryEntry(null);
        AppInfo.Pin(null);
        _data.Dispose();
    }

    // ---- R10/R11: the UI asks Core ----------------------------------------------------------------------------------

    [Fact]
    public void The_ui_opens_an_address_through_the_system_actions_of_core()
    {
        Ui.OpenExternal("https://hub.docker.com/_/nginx");

        Assert.Contains(("open", "https://hub.docker.com/_/nginx"), _data.Actions);
    }

    [Fact]
    public void The_end_of_the_app_closes_the_database_through_the_business_layer()
    {
        TemplateService.Create("Nginx", "", new RunSpec { Image = "nginx:alpine" });

        AppLifecycle.Ended();

        // closed and opened again on the next use: nothing was lost
        Assert.Equal("Nginx", Assert.Single(TemplateService.List()).Name);
    }

    // ---- R15: --configure and the policy ----------------------------------------------------------------------------

    [Fact]
    public void Configure_keeps_the_autostart_the_updates_and_the_tray_of_a_locked_configuration()
    {
        AutostartService.UseInMemoryEntry(false);
        AccessPolicy.UsePolicyReaderForTests(name => name == "LockConfiguration");
        var log = new List<string>();

        InstallerOptions.Apply(new InstallChoices(Autostart: true, AutomaticUpdates: false, MinimizeToTray: false), MacExecutable, log.Add);

        Assert.False(AutostartService.IsEnabled());
        Assert.True(SettingsService.Get().InstallUpdatesAutomatically);
        Assert.True(SettingsService.Get().MinimizeToTray);
        Assert.Equal(3, log.Count(line => line.Contains("LockConfiguration", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_setup_installs_the_autostart_also_under_a_locked_configuration()
    {
        AutostartService.UseInMemoryEntry(false);
        AccessPolicy.UsePolicyReaderForTests(name => name == "LockConfiguration");

        InstallerOptions.Apply(new InstallChoices(Autostart: true), MacExecutable, _ => { }, isInstall: true);

        Assert.True(AutostartService.IsEnabled());
    }

    [Fact]
    public void Configure_without_a_lock_changes_both()
    {
        AutostartService.UseInMemoryEntry(false);

        InstallerOptions.Apply(new InstallChoices(Autostart: true, AutomaticUpdates: false), MacExecutable, _ => { });

        Assert.True(AutostartService.IsEnabled());
        Assert.False(SettingsService.Get().InstallUpdatesAutomatically);
        Assert.True(SettingsService.Get().InstallOptionsApplied);
    }

    // ---- R18: the first start of a Mac bundle -----------------------------------------------------------------------

    [Fact]
    public void The_first_start_applies_the_defaults_of_installer_json_once()
    {
        AutostartService.UseInMemoryEntry(false);
        Assert.False(SettingsService.HasSavedSettings);
        var log = new List<string>();

        InstallerOptions.ApplyDefaultsOnce(MacExecutable, log.Add);

        Assert.False(AutostartService.IsEnabled(), "installer.json: no autostart");
        Assert.True(SettingsService.Get().InstallUpdatesAutomatically);
        Assert.True(SettingsService.Get().MinimizeToTray);
        Assert.True(SettingsService.Get().InstallOptionsApplied);
        Assert.Contains(log, line => line.StartsWith("Erster Start", StringComparison.Ordinal));
        Assert.Contains("Kein Autostart", log);
        Assert.Contains("Läuft nach dem Schließen im Tray weiter", log);

        // the user turns the autostart on: the next start keeps it so
        AutostartService.Enable(MacExecutable);
        log.Clear();
        InstallerOptions.ApplyDefaultsOnce(MacExecutable, log.Add);
        Assert.True(AutostartService.IsEnabled());
        Assert.Empty(log);
    }

    [Fact]
    public void A_thixdock_that_ran_here_before_keeps_its_options_at_the_first_start_of_this_version()
    {
        AutostartService.UseInMemoryEntry(false);
        SettingsService.Update(settings => settings with { InstallUpdatesAutomatically = false });

        InstallerOptions.ApplyDefaultsOnce(MacExecutable, _ => { });

        Assert.False(AutostartService.IsEnabled());
        Assert.False(SettingsService.Get().InstallUpdatesAutomatically);
        Assert.True(SettingsService.Get().InstallOptionsApplied);
    }

    [Fact]
    public void Only_a_bundle_that_stays_where_it_is_counts_as_installed()
    {
        Assert.True(MacAppBundle.IsInstalledLocation("/Applications/ThixDock.app"));
        Assert.True(MacAppBundle.IsInstalledLocation("/Users/anna/Applications/ThixDock.app"));
        Assert.False(MacAppBundle.IsInstalledLocation("/Volumes/ThixDock/ThixDock.app"));
        Assert.False(MacAppBundle.IsInstalledLocation("/private/var/folders/xy/T/AppTranslocation/1234/d/ThixDock.app"));

        // not a Mac: the first start changes nothing
        if (OperatingSystem.IsWindows())
        {
            AutostartService.UseInMemoryEntry(false);
            InstallerOptions.ApplyOnFirstStart(MacExecutable, _ => { });
            Assert.False(AutostartService.IsEnabled());
            Assert.False(SettingsService.Get().InstallOptionsApplied);
        }
    }

    // ---- R19: the LaunchAgent of a removed bundle -------------------------------------------------------------------

    [Fact]
    public void The_launch_agent_starts_the_bundle_only_while_it_is_there_and_removes_itself_otherwise()
    {
        AutostartService.UseLaunchAgentFolderForTests(_data.Folder);
        var plist = AutostartService.LaunchAgent(MacExecutable);

        Assert.Contains("<string>/bin/sh</string>", plist);
        Assert.Contains($"<string>{AutostartService.StartOrRemoveLine}</string>", plist);
        Assert.Contains($"<string>{MacExecutable}</string>", plist);
        Assert.Contains($"<string>{AutostartService.StartupArgument}</string>", plist);
        Assert.Contains($"<string>{AutostartService.LaunchAgentFile}</string>", plist);
        Assert.Contains("<key>AssociatedBundleIdentifiers</key>", plist);
        Assert.Contains("rm -f \"$3\"", AutostartService.StartOrRemoveLine);
    }

    [Fact]
    public void The_line_of_the_launch_agent_runs_the_program_or_removes_the_file()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the line is for launchd's /bin/sh: CI checks it on macOS
        }

        var agent = Path.Combine(_data.Folder, "agent.plist");
        File.WriteAllText(agent, "x");
        RunLine("/usr/bin/true", agent);
        Assert.True(File.Exists(agent), "the program is there: it runs, the file stays");

        RunLine(Path.Combine(_data.Folder, "gone", "ThixDock"), agent);
        Assert.False(File.Exists(agent), "the program is gone: the file goes");
    }

    [Fact]
    public void A_launch_agent_of_another_place_is_written_again_for_the_installed_bundle()
    {
        AutostartService.UseLaunchAgentFolderForTests(_data.Folder);

        // no LaunchAgent: the start writes none
        AutostartService.RepairLaunchAgent(MacExecutable);
        Assert.False(File.Exists(AutostartService.LaunchAgentFile));

        // written from the disk image (or by an older ThixDock): the bundle in "Programme" takes it over
        File.WriteAllText(AutostartService.LaunchAgentFile, AutostartService.LaunchAgent(DiskImageExecutable));
        AutostartService.RepairLaunchAgent(MacExecutable);
        Assert.Equal(AutostartService.LaunchAgent(MacExecutable), File.ReadAllText(AutostartService.LaunchAgentFile));

        // started from the disk image: the LaunchAgent of the installed bundle stays
        AutostartService.RepairLaunchAgent(DiskImageExecutable);
        Assert.Equal(AutostartService.LaunchAgent(MacExecutable), File.ReadAllText(AutostartService.LaunchAgentFile));
    }

    // ---- R17: a failed update is not installed again in a loop --------------------------------------------------------

    [Fact]
    public void A_version_that_failed_to_install_waits_for_a_newer_one_or_some_hours()
    {
        AppClock.Pin(new DateTimeOffset(2026, 11, 30, 14, 32, 0, TimeSpan.Zero));
        var next = Manifest(11);
        Assert.False(UpdateService.FailedBefore(next), "never tried");

        UpdateService.RememberAttempt(next);
        // the old build 10 started again: the installation failed
        Assert.True(UpdateService.FailedBefore(next));
        Assert.False(UpdateService.FailedBefore(Manifest(12)), "a newer version is tried at once");

        AppClock.Pin(new DateTimeOffset(2026, 11, 30, 14, 32, 0, TimeSpan.Zero) + UpdateService.RetryFailedAfter + TimeSpan.FromMinutes(1));
        Assert.False(UpdateService.FailedBefore(next), "after some hours it tries again");
    }

    [Fact]
    public void A_build_that_runs_the_installed_version_forgets_the_attempt()
    {
        UpdateService.RememberAttempt(Manifest(11));
        AppInfo.Pin("1.0.1", "release", 11, "ANNA-PC");

        Assert.False(UpdateService.FailedBefore(Manifest(11)));
        Assert.Empty(Directory.GetFiles(AppPaths.UpdateDirectory, "update-attempt"));

        // a broken marker never stops the updates
        File.WriteAllText(Path.Combine(AppPaths.UpdateDirectory, "update-attempt"), "kaputt");
        AppInfo.Pin("1.0.0", "release", 10, "ANNA-PC");
        Assert.False(UpdateService.FailedBefore(Manifest(11)));
    }

    [Fact]
    public void The_packages_of_earlier_updates_go_before_the_next_download()
    {
        Directory.CreateDirectory(AppPaths.UpdateDirectory);
        foreach (var name in new[] { "ThixDockSetup.exe", "ThixDockSetup-41.1.exe", "ThixDock-macOS-arm64-42.1.zip", "update-attempt", "replace-app.sh" })
        {
            File.WriteAllText(Path.Combine(AppPaths.UpdateDirectory, name), "x");
        }

        UpdateService.RemoveOldPackages("ThixDock-macOS-arm64-42.1.zip");

        var left = Directory.GetFiles(AppPaths.UpdateDirectory).Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(new List<string> { "ThixDock-macOS-arm64-42.1.zip", "replace-app.sh", "update-attempt" }, left);
        Assert.True(UpdateService.IsSafeFileName("ThixDockSetup-43.2.exe"));
    }

    // ---- R20/R21: the sync wakes on a local change and stops for the policy ------------------------------------------

    [Fact]
    public async Task A_local_change_goes_up_at_once_instead_of_after_the_long_poll()
    {
        // the long poll of this cloud only ends when the loop is woken: without the wake-up nothing would go up
        CloudClient.HandlerForTests = () => new EndlessLongPoll(_cloud);
        await SyncService.ConnectAsync(Server, FakeCloud.UserName, FakeCloud.Password, "ANNA-PC");
        await WaitUntil(() => SyncService.Status.State == CloudState.Online);

        var template = TemplateService.Create("Redis", "", new RunSpec { Image = "redis:7" });

        await WaitUntil(() => _cloud.Live("templates").Any(item => item.Key == template.Id.ToString("D")));
    }

    [Fact]
    public async Task The_policy_DisableCloud_stops_a_running_sync()
    {
        CloudClient.HandlerForTests = () => new EndlessLongPoll(_cloud);
        await SyncService.ConnectAsync(Server, FakeCloud.UserName, FakeCloud.Password, "ANNA-PC");
        await WaitUntil(() => SyncService.Status.State == CloudState.Online);

        AccessPolicy.UsePolicyReaderForTests(name => name == "DisableCloud");
        TemplateService.Create("Redis", "", new RunSpec { Image = "redis:7" });

        await WaitUntil(() => SyncService.Status.State == CloudState.Off);
        Assert.Equal("Durch Richtlinie deaktiviert", SyncService.Status.Message);
        Assert.Empty(_cloud.Live("templates"));

        // a round asked for while the policy is set sends nothing either
        await SyncService.SyncOnceAsync();
        Assert.Empty(_cloud.Live("templates"));
    }

    // ---- R22: a delete during a push --------------------------------------------------------------------------------

    [Fact]
    public async Task A_row_deleted_while_the_push_reads_it_still_sends_its_delete()
    {
        CloudClient.HandlerForTests = () => _cloud;
        var template = TemplateService.Create("Postgres", "", new RunSpec { Image = "postgres:16-alpine" });
        await SyncService.ConnectAsync(Server, FakeCloud.UserName, FakeCloud.Password, "ANNA-PC");
        SyncService.Stop(); // step by step from here
        await SyncService.SyncOnceAsync();
        Assert.Single(_cloud.Live("templates"));

        // changed (pending), the push takes the pending rows – and the row is deleted before it reads its data
        TemplateService.Update(template.Id, "Postgres 17", "", new RunSpec { Image = "postgres:17-alpine" });
        var pending = DockStore.Pending(SyncContract.MaxBatchSize);
        TemplateService.Delete(template.Id);
        var batch = SyncService.TakeBatch(pending);

        Assert.Empty(batch);
        var tombstone = DockStore.StateOf(EntityKind.Template, template.Id);
        Assert.True(tombstone is { IsDeleted: true, State: SyncState.Pending }, "the tombstone still waits for the cloud");

        await SyncService.SyncOnceAsync();
        Assert.Empty(_cloud.Live("templates"));
        Assert.True(_cloud.Items[("templates", template.Id.ToString("D"))].IsDeleted);
    }

    // ---- R25: the Keychain ------------------------------------------------------------------------------------------

    [Fact]
    public void The_keychain_gets_the_token_through_the_input_of_security_quoted()
    {
        var command = TokenStore.KeychainAddCommand("anna@https://cloud.example.test", "to\"k\\en 1");

        // the secret hex-encoded (-X): nothing in it can end the word or the line (ReviewFixesCoreTests)
        Assert.Equal("add-generic-password -U -a \"anna@https://cloud.example.test\" -s \"info.schmoldt.thixdock.cloud\" -X 746f226b5c656e2031", command);
        Assert.True(TokenStore.IsSecurityError("security: SecKeychainItemCreateFromContent (<default>): The user name or passphrase you entered is not correct."));
        Assert.False(TokenStore.IsSecurityError(""));
    }

    private static UpdateManifest Manifest(int buildNumber) =>
        new($"1.0.{buildNumber}", "release", buildNumber, "ThixDockSetup.exe", "AB", DateTimeOffset.UtcNow);

    private static void RunLine(string program, string agent)
    {
        var startInfo = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        foreach (var argument in new[] { "-c", AutostartService.StartOrRemoveLine, "ThixDock", program, AutostartService.StartupArgument, agent })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        process.WaitForExit();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "waited 10 s in vain");
            await Task.Delay(20);
        }
    }

    /// <summary>The cloud, but its long poll never answers by itself: it only ends when the sync loop cancels it.</summary>
    private sealed class EndlessLongPoll(FakeCloud cloud) : DelegatingHandler(cloud)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == SyncContract.Wait)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
