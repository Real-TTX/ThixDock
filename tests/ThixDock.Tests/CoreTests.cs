using System.Text;
using System.Text.Json;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// The business layer on its own data folder against the demo engine: the engines and their choice, containers (run, start, stop, remove,
/// logs, stats, terminal), images, volumes, networks, stacks, templates, connections, registries, the permission checks and the plain helpers
/// (command lines, references, .dockerignore, JSON streams, the Alpine release file).
/// </summary>
public sealed class CoreTests : IDisposable
{
    private readonly TestData _data = new();

    public void Dispose() => _data.Dispose();

    [Fact]
    public async Task The_demo_engine_answers_like_a_real_one()
    {
        await EngineService.ConnectOnceAsync();
        Assert.Equal(EngineState.Running, EngineService.Status.State);
        Assert.Equal("28.5.1", EngineService.Status.Info!.ServerVersion);
        var containers = await ContainerService.ListAsync();
        Assert.Equal(4, containers.Count(container => container.Stack == "shop"));
        var web = containers.Single(container => container.Name == "shop-web-1");
        Assert.Equal("web", web.Service);
        Assert.Equal(8080, Assert.Single(web.Ports).HostPort);
        Assert.Equal("http://localhost:8080", web.Ports[0].Address("localhost"));
        var report = containers.Single(container => container.Name == "nightly-report");
        Assert.Equal(ContainerState.Exited, report.State);
        Assert.StartsWith("Exited (1)", report.Status, StringComparison.Ordinal);
        var details = await ContainerService.GetAsync(containers.Single(container => container.Name == "shop-db-1").Id);
        Assert.Contains(details.Environment, variable => variable.Name == "POSTGRES_DB" && variable.Value == "shop");
        Assert.Equal("shop_db-data", Assert.Single(details.Mounts).Name);
        Assert.Equal("Up (healthy)", details.Info.Status);
    }

    [Fact]
    public async Task Running_a_container_pulls_its_image_creates_and_starts_it()
    {
        var steps = new List<PullProgress>();
        var id = await ContainerService.RunAsync(new RunSpec
        {
            Image = "traefik:v3.2",
            Name = "proxy",
            Ports = [new PortMapping { HostPort = 8000, ContainerPort = 80 }, new PortMapping()],
            Environment = [new EnvironmentVariable("TZ", "Europe/Berlin"), new EnvironmentVariable("", "")],
            Mounts = [new MountSpec { Source = "proxy-data", Target = "/data" }],
            Restart = RestartPolicy.UnlessStopped,
        }, new SynchronousProgress<PullProgress>(steps.Add));
        Assert.NotEmpty(steps);
        Assert.Equal(1.0, steps[^1].Overall, 3);
        var details = await ContainerService.GetAsync(id);
        Assert.True(details.Info.IsRunning);
        Assert.Equal(RestartPolicy.UnlessStopped, details.Restart);
        Assert.Contains(await VolumeService.ListAsync(), volume => volume.Name == "proxy-data" && volume.UsedBy.Contains("proxy"));
        Assert.Contains(await ImageService.ListAsync(), image => image.Tags.Contains("traefik:v3.2"));

        await ContainerService.StopAsync([id]);
        Assert.False((await ContainerService.GetAsync(id)).Info.IsRunning);
        await ContainerService.StartAsync([id]);
        await ContainerService.PauseAsync([id]);
        Assert.Equal(ContainerState.Paused, (await ContainerService.GetAsync(id)).Info.State);
        await ContainerService.UnpauseAsync([id]);
        await ContainerService.RenameAsync(id, "edge");
        Assert.Equal("edge", (await ContainerService.GetAsync(id)).Info.Name);
        await ContainerService.RemoveAsync([id]);
        Assert.DoesNotContain(await ContainerService.ListAsync(), container => container.Id == id);
    }

    [Fact]
    public void The_run_form_is_checked_by_the_business_layer()
    {
        static string? FieldOf(RunSpec spec) => Assert.Throws<BusinessException>(() => ContainerService.Validate(spec)).Field;
        Assert.Equal("Image", FieldOf(new RunSpec()));
        Assert.Equal("Image", FieldOf(new RunSpec { Image = "Nginx Latest" }));
        Assert.Equal("Name", FieldOf(new RunSpec { Image = "nginx", Name = "-web" }));
        Assert.Equal("Ports", FieldOf(new RunSpec { Image = "nginx", Ports = [new PortMapping { HostPort = 8080, ContainerPort = 70000 }] }));
        Assert.Equal("Ports", FieldOf(new RunSpec { Image = "nginx", Ports = [new PortMapping { HostPort = 80, ContainerPort = 80 }, new PortMapping { HostPort = 80, ContainerPort = 81 }] }));
        Assert.Equal("Environment", FieldOf(new RunSpec { Image = "nginx", Environment = [new EnvironmentVariable("1ABC", "x")] }));
        Assert.Equal("Mounts", FieldOf(new RunSpec { Image = "nginx", Mounts = [new MountSpec { Source = "data", Target = "relative" }] }));
        Assert.Equal("Restart", FieldOf(new RunSpec { Image = "nginx", AutoRemove = true, Restart = RestartPolicy.Always }));
        Assert.Equal("Command", FieldOf(new RunSpec { Image = "nginx", Command = "sh -c 'open" }));

        var checkedSpec = ContainerService.Validate(new RunSpec { Image = " ghcr.io/team/app:2.0 ", Name = " web ", Ports = [new PortMapping()] });
        Assert.Equal("ghcr.io/team/app:2.0", checkedSpec.Image);
        Assert.Equal("web", checkedSpec.Name);
        Assert.Empty(checkedSpec.Ports);
    }

    [Fact]
    public void The_body_of_docker_create_carries_everything_of_the_spec()
    {
        var body = ContainerService.CreateBody(ContainerService.Validate(new RunSpec
        {
            Image = "nginx",
            Command = "nginx -g 'daemon off;'",
            Ports = [new PortMapping { HostIp = "127.0.0.1", HostPort = 8080, ContainerPort = 80 }],
            Environment = [new EnvironmentVariable("A", "b=c")],
            Mounts = [new MountSpec { Kind = MountKind.Bind, Source = "/srv/www", Target = "/usr/share/nginx/html", ReadOnly = true }],
            Network = "web",
            MemoryMegabytes = 512,
            Cpus = 1.5,
            Interactive = true,
        }));
        var json = JsonDocument.Parse(body.ToJsonString()).RootElement;
        Assert.Equal(["nginx", "-g", "daemon off;"], json.GetProperty("Cmd").EnumerateArray().Select(part => part.GetString()));
        Assert.Equal("A=b=c", json.GetProperty("Env")[0].GetString());
        var host = json.GetProperty("HostConfig");
        Assert.Equal("8080", host.GetProperty("PortBindings").GetProperty("80/tcp")[0].GetProperty("HostPort").GetString());
        Assert.Equal("127.0.0.1", host.GetProperty("PortBindings").GetProperty("80/tcp")[0].GetProperty("HostIp").GetString());
        Assert.Equal("/srv/www:/usr/share/nginx/html:ro", host.GetProperty("Binds")[0].GetString());
        Assert.Equal("web", host.GetProperty("NetworkMode").GetString());
        Assert.Equal(512L * 1024 * 1024, host.GetProperty("Memory").GetInt64());
        Assert.Equal(1_500_000_000L, host.GetProperty("NanoCpus").GetInt64());
        Assert.True(json.GetProperty("Tty").GetBoolean());
    }

    [Fact]
    public async Task Logs_stats_and_the_terminal_come_from_the_container()
    {
        var web = (await ContainerService.ListAsync()).Single(container => container.Name == "shop-web-1");
        var lines = new List<LogLine>();
        await ContainerService.ReadLogsAsync(web.Id, follow: false, lines.AddRange, tail: 20);
        Assert.Equal(20, lines.Count);
        Assert.All(lines, line => Assert.NotNull(line.Time));
        Assert.Contains(lines, line => line.IsError);

        var stats = await ContainerService.GetStatsAsync(web.Id);
        Assert.InRange(stats.CpuPercent, 0.1, 800);
        Assert.True(stats.MemoryUsage > 0 && stats.MemoryLimit > stats.MemoryUsage);

        await using var terminal = await ContainerService.OpenTerminalAsync(web.Id, "", 80, 24);
        await terminal.Stream.WriteAsync("hostname\r"u8.ToArray());
        var text = new StringBuilder();
        var buffer = new byte[4096];
        while (!text.ToString().Contains("shop-web-1\r\n", StringComparison.Ordinal))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var read = await terminal.Stream.ReadAsync(buffer, timeout.Token);
            Assert.True(read > 0);
            text.Append(Encoding.UTF8.GetString(buffer, 0, read));
        }
    }

    [Fact]
    public async Task Images_volumes_and_networks_are_made_and_removed_and_refuse_what_is_in_use()
    {
        await ImageService.TagAsync("nginx:1.27-alpine", "registry.example.com:5000/web/nginx:stable");
        Assert.Contains(await ImageService.ListAsync(), image => image.Tags.Contains("registry.example.com:5000/web/nginx:stable"));
        var inUse = await Assert.ThrowsAsync<BusinessException>(() => ImageService.RemoveAsync(["postgres:16-alpine"]));
        Assert.Contains("verwendet", inUse.Message, StringComparison.Ordinal);
        Assert.Equal(1, (await ImageService.PruneAsync(allUnused: false)).Count);
        Assert.NotEmpty(await ImageService.SearchAsync("nginx"));

        var volume = await VolumeService.CreateAsync(new VolumeInput("backups", Labels: [new EnvironmentVariable("team", "ops")]));
        Assert.Equal("ops", volume.Labels["team"]);
        Assert.Equal("Name", (await Assert.ThrowsAsync<BusinessException>(() => VolumeService.CreateAsync(new VolumeInput("backups")))).Field);
        await Assert.ThrowsAsync<BusinessException>(() => VolumeService.RemoveAsync(["shop_db-data"]));
        await VolumeService.RemoveAsync(["backups"]);

        var bridge = Assert.Throws<BusinessException>(() => NetworkService.CreateBody(new NetworkInput("lan", "macvlan", "192.168.1.0/24", "192.168.1.1")));
        Assert.Equal("ParentInterface", bridge.Field);
        Assert.Equal("Gateway", Assert.Throws<BusinessException>(() => NetworkService.CreateBody(new NetworkInput("web", Subnet: "172.30.0.0/16", Gateway: "10.0.0.1"))).Field);
        Assert.Equal("IpRange", Assert.Throws<BusinessException>(() => NetworkService.CreateBody(new NetworkInput("web", Subnet: "172.30.0.0/16", IpRange: "172.31.0.0/24"))).Field);
        var id = await NetworkService.CreateAsync(new NetworkInput("web", Subnet: "172.30.0.0/16", Gateway: "172.30.0.1"));
        var network = (await NetworkService.GetAsync(id)).Network;
        Assert.Equal(("172.30.0.0/16", "172.30.0.1"), (network.Subnet, network.Gateway));
        await Assert.ThrowsAsync<BusinessException>(() => NetworkService.RemoveAsync(["bridge"]));
        await NetworkService.RemoveAsync([id]);
    }

    [Fact]
    public async Task A_stack_runs_its_services_and_goes_down_with_its_containers_and_networks()
    {
        var stack = StackService.Create(new StackInput("blog", SampleData.BlogCompose, "DB_PASSWORD=x"));
        Assert.Equal([("ghost", "ghost:5-alpine"), ("db", "mysql:8.4")], StackService.ServicesOf(stack.Compose));
        await StackService.DeployAsync(stack.Id);
        var overview = (await StackService.ListAsync()).Single(candidate => candidate.Name == "blog");
        Assert.Equal(2, overview.Running);
        Assert.Equal(stack.Id, overview.Definition!.Id);
        await StackService.StopAsync("blog");
        Assert.Equal(0, (await StackService.ListAsync()).Single(candidate => candidate.Name == "blog").Running);
        await StackService.DownAsync("shop", removeVolumes: false);
        Assert.DoesNotContain(await ContainerService.ListAsync(), container => container.Stack == "shop");
        Assert.DoesNotContain(await NetworkService.ListAsync(), network => network.Name == "shop_default");
        Assert.Contains(await VolumeService.ListAsync(), volume => volume.Name == "shop_db-data");

        Assert.Equal("Name", Assert.Throws<BusinessException>(() => StackService.Create(new StackInput("Blog", SampleData.BlogCompose))).Field);
        Assert.Equal("Compose", Assert.Throws<BusinessException>(() => StackService.Create(new StackInput("other", "version: 3"))).Field);
        Assert.Equal("Environment", Assert.Throws<BusinessException>(() => StackService.Create(new StackInput("other", SampleData.BlogCompose, "NO VALUE"))).Field);
    }

    [Fact]
    public void Connections_registries_and_templates_are_checked_and_kept()
    {
        Assert.Equal("Host", Assert.Throws<BusinessException>(() => ConnectionService.Create(new ConnectionInput("Server", ConnectionKind.Ssh, "ssh://host"))).Field);
        Assert.Equal("CertificateFolder", Assert.Throws<BusinessException>(() => ConnectionService.Create(new ConnectionInput("Server", ConnectionKind.Tls, "host"))).Field);
        var connection = ConnectionService.Create(new ConnectionInput("Server", ConnectionKind.Ssh, "host.example.com", 2222, "deploy", CertificateFolder: "ignored"));
        Assert.Equal("", connection.CertificateFolder);
        Assert.Equal("ssh://deploy@host.example.com:2222", ConnectionService.EndpointOf(connection).Text);
        Assert.Contains(EngineService.Targets(), target => target.ConnectionId == connection.Id);
        Assert.Equal("Name", Assert.Throws<BusinessException>(() => ConnectionService.Create(new ConnectionInput("server", ConnectionKind.Tcp, "other"))).Field);

        var hub = RegistryService.Create(new RegistryInput("https://index.docker.io/v1/", "anna", "secret"));
        Assert.Equal("docker.io", hub.Server);
        Assert.Equal("Password", Assert.Throws<BusinessException>(() => RegistryService.Create(new RegistryInput("ghcr.io", "anna", ""))).Field);
        var auth = RegistryService.AuthFor("nginx:latest")!;
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(auth.Replace('-', '+').Replace('_', '/')));
        Assert.Contains("\"password\":\"secret\"", json, StringComparison.Ordinal);
        Assert.Null(RegistryService.AuthFor("ghcr.io/team/app"));
        RegistryService.Update(hub.Id, new RegistryInput("docker.io", "anna2", ""));
        Assert.True(RegistryService.HasPassword(hub.Id));
        RegistryService.Delete(hub.Id);
        Assert.False(RegistryService.HasPassword(hub.Id));

        var template = TemplateService.Create("Web", "", new RunSpec { Image = "nginx" });
        Assert.Equal("TemplateName", Assert.Throws<BusinessException>(() => TemplateService.Create("web", "", new RunSpec { Image = "nginx" })).Field);
        Assert.Equal("Image", Assert.Throws<BusinessException>(() => TemplateService.Update(template.Id, "Web", "", new RunSpec())).Field);
    }

    [Fact]
    public async Task A_read_only_engine_and_the_policies_refuse_every_change()
    {
        var nas = ConnectionService.Create(new ConnectionInput("NAS", ConnectionKind.Tcp, "nas.example.com", IsReadOnly: true));
        EngineService.Select("connection:" + nas.Id.ToString("N"));
        Assert.False(AccessGuard.CanChange);
        await Assert.ThrowsAsync<BusinessException>(() => ContainerService.StartAsync(["web"]));
        await Assert.ThrowsAsync<BusinessException>(() => VolumeService.CreateAsync(new VolumeInput("x")));

        EngineService.Select(EngineService.DemoKey);
        Assert.True(AccessGuard.CanChange);
        AccessPolicy.UsePolicyReaderForTests(name => name == "ReadOnlyEngines");
        var refused = await Assert.ThrowsAsync<BusinessException>(() => ImageService.PullAsync("nginx"));
        Assert.Contains("ReadOnlyEngines", refused.Message, StringComparison.Ordinal);
        AccessPolicy.UsePolicyReaderForTests(name => name == "DisableRemoteEngines");
        Assert.Throws<BusinessException>(() => ConnectionService.Create(new ConnectionInput("Other", ConnectionKind.Tcp, "other")));
        Assert.DoesNotContain(EngineService.Targets(), target => target.Source == EngineSource.Connection);
        AccessPolicy.UsePolicyReaderForTests(name => name == "DisableEngineSetup");
        await Assert.ThrowsAsync<BusinessException>(() => ThixEngineService.InstallAsync());
    }

    [Fact]
    public async Task An_engine_that_does_not_answer_says_so_in_German()
    {
        DemoEngine.Shared.IsDown = true;
        var error = await Assert.ThrowsAsync<BusinessException>(() => ContainerService.ListAsync());
        Assert.Contains("nicht erreichbar", error.Message, StringComparison.Ordinal);
        await EngineService.ConnectOnceAsync();
        Assert.Equal(EngineState.Unreachable, EngineService.Status.State);
        DemoEngine.Shared.IsDown = false;
        await EngineService.ConnectOnceAsync();
        Assert.True(EngineService.Status.IsRunning);
    }

    [Fact]
    public void Command_lines_references_and_endpoints_are_read_like_docker_reads_them()
    {
        Assert.Equal(["nginx", "-g", "daemon off;"], CommandLine.Split("nginx -g 'daemon off;'"));
        Assert.Equal(["sh", "-c", "echo \"hi\""], CommandLine.Split("sh -c \"echo \\\"hi\\\"\""));
        Assert.Equal("nginx -g 'daemon off;'", CommandLine.Join(["nginx", "-g", "daemon off;"]));

        Assert.Equal(("registry:5000/team/app", "1.0"), ImageInfo.SplitTag("registry:5000/team/app:1.0"));
        Assert.Equal(("registry:5000/team/app", "latest"), ImageInfo.SplitTag("registry:5000/team/app"));
        Assert.Equal("nginx:latest", ImageService.Normalize("docker.io/library/nginx"));
        Assert.Equal("ghcr.io", RegistryService.RegistryOf("ghcr.io/team/app:1"));
        Assert.Equal("docker.io", RegistryService.RegistryOf("team/app"));
        Assert.Throws<BusinessException>(() => ImageService.CheckReference("Team/App", "Image"));

        Assert.Equal(new DockerEndpoint(EndpointKind.NamedPipe, "docker_engine"), DockerEndpoint.Parse("npipe:////./pipe/docker_engine"));
        Assert.Equal(new DockerEndpoint(EndpointKind.UnixSocket, "/var/run/docker.sock"), DockerEndpoint.Parse("unix:///var/run/docker.sock"));
        Assert.Equal(new DockerEndpoint(EndpointKind.Ssh, "host", 22, "me"), DockerEndpoint.Parse("ssh://me@host"));
        Assert.Equal(EndpointKind.Tls, DockerEndpoint.Parse("tcp://host:2376")!.Kind);
        Assert.Equal(["-T", "-o", "BatchMode=yes"], DockerTransports.SshArguments(new DockerEndpoint(EndpointKind.Ssh, "host", 2222, "me", "C:/keys/id")).Take(3));
        Assert.Equal(["-p", "2222"], DockerTransports.SshArguments(new DockerEndpoint(EndpointKind.Ssh, "host", 2222, "me")).SkipWhile(part => part != "-p").Take(2));
        Assert.Equal(["-l", "me", "--", "host", "docker", "system", "dial-stdio"], DockerTransports.SshArguments(new DockerEndpoint(EndpointKind.Ssh, "host", 2222, "me")).TakeLast(7));
        Assert.Equal("/mnt/c/Users/anna/AppData/stacks/blog", ComposeRunner.WslPath(@"C:\Users\anna\AppData\stacks\blog"));
    }

    [Fact]
    public void The_streams_of_the_engine_are_cut_into_objects_and_lines()
    {
        var pending = new StringBuilder("""{"status":"a {b}"}{"status":"c\"}"}{"part""");
        var objects = DockerClient.TakeObjects(pending);
        Assert.Equal(["""{"status":"a {b}"}""", """{"status":"c\"}"}"""], objects);
        Assert.Equal("""{"part""", pending.ToString());

        var splitter = new LogSplitter();
        Assert.Empty(splitter.Add("2026-11-30T13:00:00.123456789Z first part"u8, isError: false));
        var lines = splitter.Add(" ends\n2026-11-30T13:00:01Z second\n"u8, isError: false);
        Assert.Equal(["first part ends", "second"], lines.Select(line => line.Text));
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 13, 0, 1, TimeSpan.Zero), lines[1].Time);

        using var stats = JsonDocument.Parse("""
            {"read":"2026-11-30T13:00:00Z","cpu_stats":{"cpu_usage":{"total_usage":300},"system_cpu_usage":2000,"online_cpus":4},
             "precpu_stats":{"cpu_usage":{"total_usage":100},"system_cpu_usage":1000},
             "memory_stats":{"usage":1000,"limit":4000,"stats":{"inactive_file":200}},
             "networks":{"eth0":{"rx_bytes":10,"tx_bytes":20},"eth1":{"rx_bytes":1,"tx_bytes":2}},
             "blkio_stats":{"io_service_bytes_recursive":[{"op":"Read","value":7},{"op":"Write","value":9}]},"pids_stats":{"current":3}}
            """);
        var sample = DockerClient.ReadStats(stats.RootElement);
        Assert.Equal(80, sample.CpuPercent);
        Assert.Equal(800, sample.MemoryUsage);
        Assert.Equal((11, 22, 7, 9, 3), (sample.NetworkReceived, sample.NetworkSent, sample.BlockRead, sample.BlockWritten, sample.Processes));
    }

    [Fact]
    public void A_dockerignore_leaves_out_what_it_names_and_a_build_context_is_a_tar()
    {
        var ignore = new DockerIgnore();
        foreach (var rule in new[] { "node_modules", "**/*.log", "*.tmp", "!keep.tmp", "# comment" })
        {
            ignore.Add(rule);
        }

        Assert.True(ignore.IsIgnored("node_modules/lodash/index.js"));
        Assert.True(ignore.IsIgnored("logs/app.log"));
        Assert.True(ignore.IsIgnored("cache.tmp"));
        Assert.False(ignore.IsIgnored("keep.tmp"));
        Assert.False(ignore.IsIgnored("src/app.js"));

        var folder = Path.Combine(_data.Folder, "context");
        Directory.CreateDirectory(Path.Combine(folder, "node_modules"));
        File.WriteAllText(Path.Combine(folder, "Dockerfile"), "FROM alpine");
        File.WriteAllText(Path.Combine(folder, ".dockerignore"), "node_modules");
        File.WriteAllText(Path.Combine(folder, "app.js"), "1");
        File.WriteAllText(Path.Combine(folder, "node_modules", "x.js"), "2");
        using var context = ImageService.PackContext(folder, "Dockerfile", CancellationToken.None);
        using var reader = new System.Formats.Tar.TarReader(context);
        var names = new List<string>();
        while (reader.GetNextEntry() is { } entry)
        {
            names.Add(entry.Name);
        }

        Assert.Equal(new[] { ".dockerignore", "Dockerfile", "app.js" }.Order(StringComparer.Ordinal), names.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_alpine_release_file_names_the_mini_root_file_system()
    {
        const string yaml = """
            -
              title: "Standard"
              flavor: alpine-standard
              file: alpine-standard-3.22.2-x86_64.iso
              sha256: aaaa
            -
              title: "Mini root filesystem"
              flavor: alpine-minirootfs
              file: alpine-minirootfs-3.22.2-x86_64.tar.gz
              size: 3653470
              sha256: 4f1d2b3e
            """;
        Assert.Equal(("alpine-minirootfs-3.22.2-x86_64.tar.gz", "4f1d2b3e"), ThixEngineService.MiniRootFileSystem(yaml));
        Assert.Throws<BusinessException>(() => ThixEngineService.MiniRootFileSystem("- flavor: alpine-minirootfs\n  file: ../../evil.tar.gz\n  sha256: 1"));
        Assert.Contains("docker-cli-compose", ThixEngineService.SetupScript, StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_are_checked_by_the_business_layer()
    {
        Assert.Equal("LogTail", Assert.Throws<BusinessException>(() => SettingsService.Update(settings => settings with { LogTail = 7 })).Field);
        Assert.Equal("BrowserHost", Assert.Throws<BusinessException>(() => SettingsService.Update(settings => settings with { BrowserHost = "" })).Field);
        Assert.Equal("EngineCpus", Assert.Throws<BusinessException>(() => SettingsService.Update(settings => settings with { EngineCpus = 0 })).Field);
        SettingsService.Update(settings => settings with { BrowserHost = "server.local", StopTimeoutSeconds = 30 });
        SettingsStore.Reset();
        Assert.Equal(("server.local", 30), (SettingsService.Get().BrowserHost, SettingsService.Get().StopTimeoutSeconds));
        AccessPolicy.UsePolicyReaderForTests(name => name == "LockConfiguration");
        Assert.Throws<BusinessException>(() => SettingsService.Update(settings => settings with { LogTail = 100 }));
    }

    [Fact]
    public void The_window_place_and_mode_are_remembered_and_a_strange_mode_is_normal()
    {
        Assert.Equal((null, null, "Normal"), (SettingsService.Get().WindowX, SettingsService.Get().WindowY, SettingsService.Get().WindowMode));

        SettingsService.Remember(settings => settings with { WindowX = -1800, WindowY = 120, WindowMode = "Maximized" });
        Assert.Equal((-1800, 120, "Maximized"), (SettingsService.Get().WindowX, SettingsService.Get().WindowY, SettingsService.Get().WindowMode));

        SettingsService.Remember(settings => settings with { WindowMode = "Minimized" });
        Assert.Equal("Normal", SettingsService.Get().WindowMode);
    }

    /// <summary>A progress that reports at once (Progress&lt;T&gt; posts to the thread pool).</summary>
    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
