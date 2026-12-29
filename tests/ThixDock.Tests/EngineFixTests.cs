using System.Net;
using System.Net.Sockets;
using System.Text;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// The engine plumbing without a real engine: the loop that must not die, the stopped ThixDock engine that is not booted by a look, start and
/// stop that never stay half-way, the orderly stop of dockerd, the setup that leaves no broken distribution, the output of wsl.exe in UTF-16,
/// standard input of a program that ended early, compose without a shell in between, and the user data that keeps the engine's disk.
/// Every program is answered by <see cref="ProcessRunner.ForTests"/> – except harmless system programs (cmd, sh) where the real pipe matters.
/// </summary>
public sealed class EngineFixTests : IDisposable
{
    private readonly TestData _data = new();

    public void Dispose()
    {
        EngineService.Stop();
        _data.Dispose();
    }

    // ---- The loop and UseAsync (#10) ---------------------------------------------------------------------------------------

    [Fact]
    public async Task An_engine_that_answers_with_a_web_page_is_reported_and_the_loop_lives_on()
    {
        using var server = new WebPageServer();
        var input = new ConnectionInput("Webseite", ConnectionKind.Tcp, "127.0.0.1", server.Port);
        var connection = ConnectionService.Create(input);

        var probe = await Assert.ThrowsAsync<BusinessException>(() => ConnectionService.TestAsync(input));
        Assert.Contains("nicht wie eine Docker-Engine", probe.Message, StringComparison.Ordinal);

        EngineService.Select("connection:" + connection.Id.ToString("N"));
        var use = await Assert.ThrowsAsync<BusinessException>(() => ContainerService.ListAsync());
        Assert.Contains("nicht wie eine Docker-Engine", use.Message, StringComparison.Ordinal);

        EngineService.Start();
        await WaitFor(() => EngineService.Status is { State: EngineState.Unreachable } status && status.Message.Contains("nicht wie eine Docker-Engine", StringComparison.Ordinal));

        // the loop survived the JsonException: choosing another engine connects at once
        EngineService.Select(EngineService.DemoKey);
        await WaitFor(() => EngineService.Status is { State: EngineState.Running, Target.Key: EngineService.DemoKey });
    }

    /// <summary>Work of an earlier test that still asks the engine must not connect the next test to the world of the last one: its counters and switches would stand still.</summary>
    [Fact]
    public async Task A_fresh_demo_engine_is_the_one_that_answers_even_while_old_work_still_asks()
    {
        using var stop = new CancellationTokenSource();
        var late = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                EngineService.ClientFor(EngineService.DemoTarget);
            }
        });
        try
        {
            for (var round = 0; round < 200; round++)
            {
                EngineService.UseDemo(demoOnly: true);
                DemoEngine.Shared.IsDown = true;
                await Assert.ThrowsAsync<BusinessException>(() => EngineService.UseAsync(client => client.GetInfoAsync(CancellationToken.None)));
                DemoEngine.Shared.IsDown = false; // the old one would answer
            }
        }
        finally
        {
            stop.Cancel();
            await late;
        }
    }

    [Fact]
    public async Task Certificate_files_that_cannot_be_read_become_a_German_message()
    {
        var folder = Path.Combine(_data.Folder, "certs");
        Directory.CreateDirectory(folder);
        foreach (var file in new[] { "ca.pem", "cert.pem", "key.pem" })
        {
            File.WriteAllText(Path.Combine(folder, file), "-----BEGIN CERTIFICATE-----\nkaputt\n-----END CERTIFICATE-----\n");
        }

        var input = new ConnectionInput("Server", ConnectionKind.Tls, "127.0.0.1", 1, CertificateFolder: folder);
        var connection = ConnectionService.Create(input);
        var probe = await Assert.ThrowsAsync<BusinessException>(() => ConnectionService.TestAsync(input));
        Assert.Contains("Zertifikatsdateien", probe.Message, StringComparison.Ordinal);

        EngineService.Select("connection:" + connection.Id.ToString("N"));
        var use = await Assert.ThrowsAsync<BusinessException>(() => ContainerService.ListAsync());
        Assert.Contains("Zertifikatsdateien", use.Message, StringComparison.Ordinal);

        EngineService.Start();
        await WaitFor(() => EngineService.Status is { State: EngineState.Unreachable } status && status.Message.Contains("Zertifikatsdateien", StringComparison.Ordinal));
        EngineService.Select(EngineService.DemoKey);
        await WaitFor(() => EngineService.Status is { State: EngineState.Running, Target.Key: EngineService.DemoKey });
    }

    // ---- A stopped ThixDock engine is not booted by a look (#12) ------------------------------------------------------------

    [Fact]
    public async Task A_stopped_ThixDock_engine_is_not_connected_to()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // macOS: Colima's socket starts nothing, a look costs nothing
        }

        EngineService.UseDemo(demoOnly: false);
        ThixEngineService.UseStateForTests(ThixEngineState.Stopped);
        EngineService.Select(EngineService.ThixEngineKey);

        var error = await Assert.ThrowsAsync<BusinessException>(() => ContainerService.ListAsync());
        Assert.Equal("Die ThixDock-Engine ist gestoppt.", error.Message);
        await EngineService.ConnectOnceAsync();
        Assert.Equal(EngineState.Stopped, EngineService.Status.State);

        EngineService.Start();
        await WaitFor(() => EngineService.Status is { State: EngineState.Stopped, Target.Key: EngineService.ThixEngineKey });
    }

    // ---- Start and stop of the ThixDock engine (#11, #13, #15, #42) -------------------------------------------------------

    [Fact]
    public async Task A_cancelled_start_ends_stopped_not_starting()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the Windows start (dockerd in WSL); macOS runs colima
        }

        var calls = RecordPrograms();
        ThixEngineService.UseStateForTests(ThixEngineState.Stopped);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ThixEngineService.StartAsync(cancellationToken: cancel.Token));

        Assert.Equal(ThixEngineState.Stopped, ThixEngineService.State);
        Assert.Equal("Abgebrochen.", ThixEngineService.Message);
        Assert.Contains(calls, call => call.Contains("--exec") && call.Contains("/bin/sh") && call.Any(argument => argument.Contains("exec dockerd", StringComparison.Ordinal)));
        Assert.Contains(calls, call => call.Contains("--terminate"));
    }

    [Fact]
    public async Task Stopping_asks_dockerd_to_end_before_the_distribution_is_terminated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // macOS: "colima stop" stops in order by itself
        }

        var calls = RecordPrograms(running: true);
        ThixEngineService.UseStateForTests(ThixEngineState.Running);

        await ThixEngineService.StopAsync();

        Assert.Equal(ThixEngineState.Stopped, ThixEngineService.State);
        var graceful = calls.FindIndex(call => call.Contains("--exec") && call.Any(argument => argument.Contains("kill -TERM", StringComparison.Ordinal)));
        var terminate = calls.FindIndex(call => call.Contains("--terminate"));
        Assert.True(graceful >= 0, "dockerd gets SIGTERM");
        Assert.True(terminate > graceful, "the distribution is terminated only after dockerd was asked to end");
        Assert.DoesNotContain('\r', calls[graceful][^1]);
    }

    [Fact]
    public async Task A_dockerd_that_takes_too_long_is_terminated_anyway()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var calls = RecordPrograms(running: true, onStopScript: () => throw new OperationCanceledException()); // the time ran out
        ThixEngineService.UseStateForTests(ThixEngineState.Running);

        await ThixEngineService.StopAsync();

        Assert.Equal(ThixEngineState.Stopped, ThixEngineService.State);
        Assert.Contains(calls, call => call.Contains("--terminate"));
    }

    [Fact]
    public async Task A_cancelled_stop_ends_in_the_state_of_the_engine_not_stopping()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var cancel = new CancellationTokenSource();
        RecordPrograms(running: true, onStopScript: () =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        });
        ThixEngineService.UseStateForTests(ThixEngineState.Running);
        ThixEngineService.AnswersForTests = true;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ThixEngineService.StopAsync(cancel.Token));

        Assert.Equal(ThixEngineState.Running, ThixEngineService.State);
    }

    [Fact]
    public void Ending_ThixDock_stops_the_engine_off_the_waiting_thread()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var blocked = new BlockedContext();
        var stoppedOn = new List<SynchronizationContext?>();
        RecordPrograms(running: true, onStopScript: () => stoppedOn.Add(SynchronizationContext.Current));
        ThixEngineService.UseStateForTests(ThixEngineState.Running);

        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(blocked);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            ThixEngineService.StopOnExit();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "no wait for the blocked UI thread");
        Assert.Equal(ThixEngineState.Stopped, ThixEngineService.State);
        Assert.NotSame(blocked, Assert.Single(stoppedOn));
        Assert.Equal(0, blocked.Posted);
    }

    [FactNotOnLinux("ThixDock has no engine of its own on Linux")]
    public void An_update_leaves_the_engine_running()
    {
        var calls = RecordPrograms(running: true);
        ThixEngineService.UseStateForTests(ThixEngineState.Running);

        ThixEngineService.LeaveRunningOnExit();

        Assert.Equal(ThixEngineState.Running, ThixEngineService.State);
        Assert.Empty(calls);
        Assert.Null(ThixEngineService.PublishedPipe);
    }

    // ---- Setting up (#16, #20) ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_setup_cancelled_after_the_import_unregisters_the_distribution()
    {
        var tar = Path.Combine(_data.Folder, "alpine-minirootfs.tar");
        File.WriteAllBytes(tar, new byte[1024]);
        var calls = new List<string[]>();
        ProcessRunner.ForTests = (_, arguments) =>
        {
            calls.Add([.. arguments]);
            if (arguments.Contains("/bin/sh"))
            {
                throw new OperationCanceledException(); // "Abbrechen" while apk loads
            }

            return new ProcessResult(0, "", "");
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ThixEngineService.ImportDistributionAsync("wsl.exe", tar, null, CancellationToken.None));

        Assert.Contains(calls, call => call.Contains("--import"));
        Assert.Contains(calls, call => call.Contains("--exec") && !call.Contains("--"));
        Assert.Contains(calls, call => call.Contains("--unregister"));
        Assert.False(File.Exists(tar));
    }

    [Fact]
    public async Task A_setup_script_that_fails_unregisters_the_distribution()
    {
        var tar = Path.Combine(_data.Folder, "alpine-minirootfs.tar");
        File.WriteAllBytes(tar, new byte[1024]);
        var calls = new List<string[]>();
        ProcessRunner.ForTests = (_, arguments) =>
        {
            calls.Add([.. arguments]);
            return arguments.Contains("/bin/sh") ? new ProcessResult(1, "", "ERROR: unable to select packages") : new ProcessResult(0, "", "");
        };

        var error = await Assert.ThrowsAsync<BusinessException>(() => ThixEngineService.ImportDistributionAsync("wsl.exe", tar, null, CancellationToken.None));

        Assert.Contains("unable to select packages", error.Message, StringComparison.Ordinal);
        Assert.Single(calls, call => call.Contains("--unregister"));
        Assert.DoesNotContain(calls, call => call.Contains("--terminate"));
    }

    // ---- wsl.exe's UTF-16 (#17) and standard input (#18) -------------------------------------------------------------------

    [Fact]
    public void The_output_of_the_inbox_wsl_in_UTF16_is_read()
    {
        Assert.Equal("ThixDock\r\nUbuntu\r\n", ProcessRunner.Decode(Encoding.Unicode.GetBytes("ThixDock\r\nUbuntu\r\n")));
        Assert.Equal("ThixDock\r\n", ProcessRunner.Decode([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("ThixDock\r\n")]));
        Assert.Equal("Größe: 1 GB", ProcessRunner.Decode(Encoding.UTF8.GetBytes("Größe: 1 GB")));
        Assert.Equal("", ProcessRunner.Decode([]));

        // UTF-16 read as UTF-8 leaves a NUL between the letters: no part of a name
        Assert.Equal(["ThixDock", "Ubuntu"], ThixEngineService.ParseDistributionList("T\0h\0i\0x\0D\0o\0c\0k\0\r\0\n\0U\0b\0u\0n\0t\0u\0\r\0\n\0"));
        Assert.Equal(["ThixDock"], ThixEngineService.ParseDistributionList("ThixDock\r\n\r\n"));
    }

    [Fact]
    public async Task A_program_that_writes_UTF16_is_read_line_by_line()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // cmd /u writes UTF-16 like the inbox wsl.exe
        }

        ProcessRunner.ForTests = null;
        var lines = new List<string>();
        var result = await ProcessRunner.RunAsync("cmd.exe", ["/u", "/c", "echo Größe& echo zwei"], lines.Add);

        Assert.True(result.Succeeded);
        Assert.Equal(["Größe", "zwei"], lines.Select(line => line.Trim()));
    }

    [Fact]
    public async Task A_program_that_ends_before_it_read_its_input_returns_its_result()
    {
        ProcessRunner.ForTests = null;
        var input = new string('x', 4 * 1024 * 1024); // far more than a pipe holds
        var result = OperatingSystem.IsWindows()
            ? await ProcessRunner.RunAsync("cmd.exe", ["/c", "echo Permission denied (publickey) 1>&2 & exit 255"], standardInput: input)
            : await ProcessRunner.RunAsync("/bin/sh", ["-c", "echo 'Permission denied (publickey)' >&2; exit 255"], standardInput: input);

        Assert.Equal(255, result.ExitCode);
        Assert.Contains("Permission denied", result.Message, StringComparison.Ordinal);
    }

    // ---- Compose (#14, #20) ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Compose_in_WSL_gets_its_arguments_without_a_shell_in_between()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var calls = RecordPrograms();
        var target = new EngineTarget(EngineService.ThixEngineKey, "ThixDock-Engine", "", EngineSource.ThixEngine, new DockerEndpoint(EndpointKind.Wsl, ThixEngineService.DistributionName));
        await ComposeRunner.UpAsync(target, new StackDefinition { Name = "blog", Compose = "services: {}\n" }, null, CancellationToken.None);

        var call = Assert.Single(calls);
        Assert.Equal(["-d", "ThixDock", "-u", "root", "--exec", ComposeRunner.WslDocker, "compose", "--project-directory"], call.Take(8));
        Assert.DoesNotContain("--", call);
        Assert.Equal(ComposeRunner.WslPath(Path.Combine(AppPaths.StacksDirectory, "blog")), call[8]);

        Assert.Equal("/mnt/c/Users/O'Neil (Büro)/$HOME/stacks", ComposeRunner.WslPath(@"C:\Users\O'Neil (Büro)\$HOME\stacks"));
        Assert.Throws<BusinessException>(() => ComposeRunner.WslPath(@"\\server\share\ThixDock\stacks\blog"));
    }

    [Fact]
    public void Compose_on_this_computer_prefers_the_program_docker_compose_where_it_is_given()
    {
        string[] command = ["-p", "blog", "up", "-d", "--remove-orphans"];
        var (program, arguments) = ComposeRunner.LocalCompose("/opt/homebrew/bin/docker-compose", "/opt/homebrew/bin/docker", "/s/compose.yaml", command);
        Assert.Equal("/opt/homebrew/bin/docker-compose", program);
        Assert.Equal(["-f", "/s/compose.yaml", "-p", "blog", "up", "-d", "--remove-orphans"], arguments);

        (program, arguments) = ComposeRunner.LocalCompose(null, "/usr/local/bin/docker", "/s/compose.yaml", command);
        Assert.Equal("/usr/local/bin/docker", program);
        Assert.Equal(["compose", "-f", "/s/compose.yaml", "-p", "blog", "up", "-d", "--remove-orphans"], arguments);

        Assert.Throws<BusinessException>(() => ComposeRunner.LocalCompose(null, null, "/s/compose.yaml", command));
    }

    // ---- Uninstall and shortcuts (#41, #43) --------------------------------------------------------------------------------

    [Fact]
    public void Deleting_the_user_data_keeps_the_disk_of_a_registered_engine()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        DockStore.Close();
        var disk = Path.Combine(AppPaths.EngineDirectory, "disk", "ext4.vhdx");
        Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
        File.WriteAllText(disk, "containers, images, volumes");
        var database = Path.Combine(AppPaths.DataDirectory, "dock-test.db");
        File.WriteAllText(database, "data");
        var stacks = Path.Combine(AppPaths.DataDirectory, "stacks-test", "blog");
        Directory.CreateDirectory(stacks);

        InstallService.DeleteUserData(keepEngine: true);

        Assert.True(File.Exists(disk), "the engine stays until it is removed under Engines");
        Assert.False(File.Exists(database));
        Assert.False(Directory.Exists(stacks));

        InstallService.DeleteUserData(keepEngine: false);
        Assert.False(File.Exists(disk), "no engine registered: its folder is only data");
    }

    [Fact]
    public void The_shortcuts_describe_ThixDock()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Contains("Docker", InstallService.ShortcutDescription, StringComparison.Ordinal);
        Assert.DoesNotContain("Speicher", InstallService.ShortcutDescription, StringComparison.Ordinal);
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------------

    /// <summary>Every program call is recorded and answered "done"; "wsl --list --running" names the distribution when <paramref name="running"/>.</summary>
    private static List<string[]> RecordPrograms(bool running = false, Action? onStopScript = null)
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

            if (arguments.Any(argument => argument.Contains("kill -TERM", StringComparison.Ordinal)))
            {
                onStopScript?.Invoke();
            }

            return new ProcessResult(0, "", "");
        };
        return calls;
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"waited in vain; the engine says: {EngineService.Status.State} {EngineService.Status.Message}");
            await Task.Delay(50);
        }
    }

    /// <summary>The context of a UI thread that is blocked: whatever is posted to it never runs.</summary>
    private sealed class BlockedContext : SynchronizationContext
    {
        public int Posted;

        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref Posted);

        public override void Send(SendOrPostCallback d, object? state) => Interlocked.Increment(ref Posted);
    }

    /// <summary>A web server on this computer that answers every request with an HTML page (a reverse proxy where an engine was expected).</summary>
    private sealed class WebPageServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();

        public WebPageServer()
        {
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        private async Task ServeAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            var stream = client.GetStream();
                            var request = new StringBuilder();
                            var buffer = new byte[4096];
                            while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                            {
                                var read = await stream.ReadAsync(buffer, _stop.Token);
                                if (read == 0)
                                {
                                    return;
                                }

                                request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                            }

                            var body = "<!doctype html><html><body>Willkommen</body></html>";
                            var response = $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), _stop.Token);
                        }
                        catch (Exception exception) when (exception is IOException or OperationCanceledException or SocketException)
                        {
                        }
                    }
                });
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
