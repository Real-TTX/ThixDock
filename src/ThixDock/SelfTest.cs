using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using MatCloud.Contract;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock;

/// <summary>
/// "ThixDock.exe --self-test &lt;report file&gt;": the published program checks itself – everything trimming or single-file packaging could
/// break silently: JSON of settings, sync and update manifest, SQLite and the store of connections, templates and stacks, the Docker client against
/// the demo engine (containers, run, logs, stats, images, volumes, networks, the terminal), the protected token store, Windows shortcuts (COM) and
/// the windows of the app with their bindings. It runs in a fresh temporary data folder (Program sets it), never touches the user's data or a real
/// engine, writes a report and ends with exit code 0 (all passed) or 1. CI runs it on every Windows build.
/// </summary>
internal static class SelfTest
{
    public const string Argument = "--self-test";

    public static async Task<int> RunAsync(string reportPath)
    {
        // the checks look for German texts: the self test runs in German whatever the system says
        App.ApplyLanguage(MatDesktop.MatLanguage.German);
        var report = new StringBuilder($"ThixDock {AppInfo.Version} self test, data folder {AppPaths.DataDirectory}{Environment.NewLine}");
        var failures = 0;
        TokenStore.UseMemoryForTests(true);
        EngineService.UseDemo(demoOnly: true);
        ThixEngineService.UseStateForTests(ThixEngineState.Running);
        ProcessRunner.ForTests = (_, _) => new ProcessResult(0, "", "");

        async Task Check(string name, Func<Task<string>> check)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                var note = await check();
                report.AppendLine($"ok    {name} ({watch.ElapsedMilliseconds} ms){(note.Length > 0 ? " – " + note : "")}");
            }
            catch (Exception exception)
            {
                failures++;
                report.AppendLine($"FAIL  {name}: {exception}");
            }
        }

        await Check("settings (JSON)", () =>
        {
            SettingsService.Update(settings => settings with { LogTail = 1000, Theme = ThemeChoice.Dark });
            SettingsStore.Reset();
            var read = SettingsService.Get();
            Ensure(read is { LogTail: 1000, Theme: ThemeChoice.Dark }, "settings did not survive a save");
            return Task.FromResult("");
        });

        await Check("update manifest (JSON)", () =>
        {
            const string json = """{"version":"0.1.9-20261115","channel":"release","buildNumber":9,"setup":"ThixDockSetup.exe","sha256":"AB","packages":{"win-x64":{"file":"ThixDockSetup.exe","sha256":"AB"}}}""";
            var manifest = new HttpResponseMessage { Content = new StringContent(json, Encoding.UTF8, "application/json") }.Content
                .ReadFromJsonAsync<UpdateManifest>().GetAwaiter().GetResult();
            Ensure(manifest is { BuildNumber: 9 } && UpdateService.PackageFor(manifest, "win-x64")?.File == "ThixDockSetup.exe", "manifest not read");
            return Task.FromResult("");
        });

        await Check("MatCloud contract (JSON)", () =>
        {
            var now = DateTimeOffset.UtcNow;
            var item = new SyncItemDto { Collection = "stacks", Key = Guid.NewGuid().ToString("D"), Data = "{\"name\":\"x\"}", UpdatedAt = now, Revision = 3 };
            var json = JsonSerializer.Serialize(new SyncChangeSet([item], 3, false), CloudContract.Json);
            var back = JsonSerializer.Deserialize<SyncChangeSet>(json, CloudContract.Json);
            Ensure(back is { Latest: 3 } && back.Items[0].Key == item.Key, "change set not read back");
            Ensure(CloudApps.Find(CloudApps.Dock)?.Name == "ThixDock", "app id missing in the contract");
            return Task.FromResult("");
        });

        await Check("store (SQLite: connections, registries, templates, stacks)", () =>
        {
            SampleData.Create();
            Ensure(ConnectionService.List().Count == 3 && RegistryService.List().Count == 2 && TemplateService.List().Count == 3 && StackService.List().Count == 1, "samples missing");
            Ensure(RegistryService.AuthFor("ghcr.io/example/app:1") is { Length: > 20 }, "registry secret not read back");
            var stack = StackService.List()[0];
            Ensure(StackService.ServicesOf(stack.Compose).Count == 2, "compose services not read");
            return Task.FromResult("");
        });

        await Check("Docker client against the demo engine", async () =>
        {
            await EngineService.ConnectOnceAsync();
            Ensure(EngineService.Status.IsRunning, $"demo engine: {EngineService.Status.Message}");
            var containers = await ContainerService.ListAsync();
            Ensure(containers.Count >= 8 && containers.Any(container => container.Stack == "shop"), $"{containers.Count} containers");
            var id = await ContainerService.RunAsync(new RunSpec { Image = "alpine:3.21", Name = "self-test", Ports = [new PortMapping { HostPort = 18080, ContainerPort = 80 }] });
            var details = await ContainerService.GetAsync(id);
            Ensure(details.Info is { Name: "self-test", IsRunning: true } && details.Info.Ports.Any(port => port.HostPort == 18080), "run did not start it");
            var lines = new List<LogLine>();
            await ContainerService.ReadLogsAsync(containers.First(container => container.Name == "shop-web-1").Id, follow: false, chunk => lines.AddRange(chunk));
            Ensure(lines.Count > 10 && lines[^1].Time is not null, $"{lines.Count} log lines");
            var stats = await ContainerService.GetStatsAsync(id);
            Ensure(stats.MemoryUsage > 0, "no stats");
            var images = await ImageService.ListAsync();
            await ImageService.PullAsync("redis:7.4-alpine");
            var volumes = await VolumeService.ListAsync(withSizes: true);
            var networks = await NetworkService.ListAsync();
            Ensure(images.Count > 5 && volumes.Count > 3 && networks.Count >= 5, "lists incomplete");
            await using (var terminal = await ContainerService.OpenTerminalAsync(id, "", 80, 24))
            {
                await terminal.Stream.WriteAsync("pwd\r"u8.ToArray());
                var buffer = new byte[4096];
                var text = new StringBuilder();
                for (var round = 0; round < 20 && !text.ToString().Contains("/app\r\n", StringComparison.Ordinal); round++)
                {
                    using var timeout = new CancellationTokenSource(500);
                    try
                    {
                        var read = await terminal.Stream.ReadAsync(buffer, timeout.Token);
                        text.Append(Encoding.UTF8.GetString(buffer, 0, read));
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }

                Ensure(text.ToString().Contains("/app", StringComparison.Ordinal), "the terminal did not answer");
            }

            await ContainerService.RemoveAsync([id]);
            return $"{containers.Count} containers, {images.Count} images";
        });

        await Check("install options (installer.json, arguments)", () =>
        {
            Ensure(InstallerOptions.Config is { Autostart: not null, DesktopShortcut: not null, AutomaticUpdates: not null }, "installer.json not read");
            var request = InstallerOptions.Parse([InstallerOptions.QuietArgument, "--autostart=no", "--desktop-shortcut=yes"]);
            Ensure(request is { Action: SetupAction.Install, Choices: { Autostart: false, DesktopShortcut: true } }, "arguments not read");
            return Task.FromResult("");
        });

        await Check("token store", () =>
        {
            TokenStore.UseMemoryForTests(false);
            try
            {
                var stored = TokenStore.Save("self-test", "geheim");
                Ensure(TokenStore.Read("self-test", stored) == "geheim", "token not read back");
                TokenStore.Delete("self-test");
            }
            finally
            {
                TokenStore.UseMemoryForTests(true);
            }

            return Task.FromResult("");
        });

        if (OperatingSystem.IsWindows())
        {
            await Check("shortcut (COM)", () =>
            {
                var link = Path.Combine(AppPaths.DataDirectory, "ThixDock.lnk");
                Core.Platform.Windows.ShellLink.Write(link, App.ExecutablePath, AppPaths.DataDirectory, "Selbsttest", App.ExecutablePath);
                Ensure(File.Exists(link) && new FileInfo(link).Length > 0, "no .lnk written");
                return Task.FromResult("");
            });
        }

        await Check("windows and bindings", async () =>
        {
            var window = new MainWindow();
            window.ShowFromTray();
            await Settle();
            window.ShowOverview();
            await Settle();
            window.ShowContainers();
            await Settle();
            await window.ContainersPage.LoadAsync();
            Ensure(window.ContainersPage.Table.Items.Count >= 8, "no container listed");
            var shop = window.ContainersPage.Containers.First(container => container.Name == "shop-api-1");
            window.ShowContainers(shop.Id);
            await Settle();
            foreach (var tab in new[] { Pages.ContainerDetailView.LogsTab, Pages.ContainerDetailView.StatsTab, Pages.ContainerDetailView.TerminalTab, Pages.ContainerDetailView.FilesTab, Pages.ContainerDetailView.InspectTab })
            {
                window.ContainersPage.Details.ShowTab(tab);
                await Settle();
            }

            window.ContainersPage.Details.Leave();
            window.ShowRunForm(SampleData.RunSpec);
            await Settle();
            window.ShowImages();
            await Settle();
            window.ShowVolumes();
            await Settle();
            window.ShowNetworks();
            await Settle();
            window.ShowStacks();
            await Settle();
            window.ShowTemplates();
            await Settle();
            window.ShowEngines();
            await Settle();
            window.ShowRegistries();
            await Settle();
            window.ShowSettings();
            await Settle();
            window.ShowAbout();
            await Settle();
            if (OperatingSystem.IsWindows())
            {
                var setup = Setup.ThixDockSetup.Create(isUninstall: false, InstallService.IsInstalled, InstallService.InstalledVersion, InstallService.ProgramFolder, _ => Task.CompletedTask);
                setup.Show();
                await Settle();
                setup.Close();
            }

            ProblemReports.WriteHang(TimeSpan.FromSeconds(9), withDump: false);
            Dialogs.ProblemReportDialog.ShowUnseen()?.Close();
            window.IsExiting = true;
            window.Close();
            return "";
        });

        report.AppendLine(failures == 0 ? "PASSED" : $"FAILED ({failures})");
        await File.WriteAllTextAsync(reportPath, report.ToString(), Encoding.UTF8);

        // The temporary data folder goes again (unless the report was written into it).
        EngineService.UseDemo(demoOnly: false);
        DockStore.Close();
        if (!Path.GetFullPath(reportPath).StartsWith(Path.GetFullPath(AppPaths.DataDirectory), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Directory.Delete(AppPaths.DataDirectory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return failures == 0 ? 0 : 1;
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static async Task Settle()
    {
        for (var round = 0; round < 10; round++)
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            await Task.Delay(30);
        }
    }
}
