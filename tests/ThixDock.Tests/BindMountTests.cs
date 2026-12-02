using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// Folders of Windows in the binds of the ThixDock engine (dockerd in WSL), the way Docker Desktop takes them: the paths (WslPaths), the body of
/// "docker create" per engine (ContainerService.CreateBody, SpecOf back), and the pipe bridge for the docker program that rewrites exactly the
/// requests "POST /containers/create" and passes every other byte on as it came (RequestRelay with a fake engine, never a real one).
/// </summary>
public sealed class BindMountTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private static readonly EngineTarget ThixEngineOfWindows =
        new("thixdock", "ThixDock-Engine", "", EngineSource.ThixEngine, new DockerEndpoint(EndpointKind.Wsl, "ThixDock"));

    private readonly TestData _data = new();

    public void Dispose() => _data.Dispose();

    // ---- The paths ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(@"C:\Users\anna\src", "/mnt/c/Users/anna/src")]
    [InlineData(@"c:\Users\anna\src", "/mnt/c/Users/anna/src")]
    [InlineData("D:/data/web", "/mnt/d/data/web")]
    [InlineData(@"E:\Meine Projekte\Büro (alt)\app", "/mnt/e/Meine Projekte/Büro (alt)/app")]
    [InlineData(@"C:\src\", "/mnt/c/src")]
    [InlineData(@"C:\", "/mnt/c")]
    [InlineData("z:/", "/mnt/z")]
    public void A_drive_folder_becomes_its_path_in_wsl(string windowsPath, string wslPath)
    {
        Assert.True(WslPaths.IsDrivePath(windowsPath));
        Assert.Equal(wslPath, WslPaths.ToWsl(windowsPath));
    }

    [Theory]
    [InlineData(@"\\wsl$\Ubuntu\home\anna")]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\anna")]
    [InlineData(@"\\server\share\data")]
    [InlineData("//server/share/data")]
    [InlineData("data")]
    [InlineData("shop_db-data")]
    [InlineData("./data")]
    [InlineData("~/data")]
    [InlineData("/srv/www")]
    [InlineData("C:")]
    [InlineData("C:data")]
    [InlineData("1:/data")]
    [InlineData("")]
    public void A_share_a_volume_or_a_relative_path_is_no_drive_folder(string path)
    {
        Assert.False(WslPaths.IsDrivePath(path));
        Assert.Null(WslPaths.ToWsl(path));
    }

    [Theory]
    [InlineData("/mnt/c/Users/anna/src", @"C:\Users\anna\src")]
    [InlineData("/mnt/d/Meine Projekte/app", @"D:\Meine Projekte\app")]
    [InlineData("/mnt/c", @"C:\")]
    [InlineData("/mnt/c/", @"C:\")]
    public void A_folder_under_mnt_is_shown_as_the_folder_of_windows(string wslPath, string windowsPath)
    {
        Assert.Equal(windowsPath, WslPaths.ToWindows(wslPath));
        Assert.Equal(wslPath.TrimEnd('/'), WslPaths.ToWsl(windowsPath));
    }

    [Theory]
    [InlineData("/mnt/wsl/shared")]
    [InlineData("/mnt/data")]
    [InlineData("/mnt/")]
    [InlineData("/mnt/C/src")]
    [InlineData("/srv/www")]
    [InlineData("/var/lib/docker/volumes/data/_data")]
    public void A_linux_folder_stays_a_linux_folder(string path) => Assert.Null(WslPaths.ToWindows(path));

    [Theory]
    [InlineData(@"C:\src:/app", "/mnt/c/src:/app")]
    [InlineData(@"C:\src:/app:ro", "/mnt/c/src:/app:ro")]
    [InlineData("c:/Users/anna/web:/usr/share/nginx/html:ro,z", "/mnt/c/Users/anna/web:/usr/share/nginx/html:ro,z")]
    [InlineData(@"D:\Meine Projekte\app:/app", "/mnt/d/Meine Projekte/app:/app")]
    public void A_bind_with_a_drive_folder_gets_the_path_of_wsl(string bind, string translated) => Assert.Equal(translated, WslPaths.TranslateBind(bind));

    [Theory]
    [InlineData("data:/data")]
    [InlineData("/srv/www:/www:ro")]
    [InlineData(@"\\wsl$\Ubuntu\home\anna:/home")]
    [InlineData(@"C:\src")]
    [InlineData("/app")]
    public void A_bind_without_a_drive_folder_stays_as_it_is(string bind) => Assert.Null(WslPaths.TranslateBind(bind));

    [Fact]
    public void The_body_of_a_create_request_gets_the_drive_folders_of_its_binds_and_mounts_translated()
    {
        var body = JsonNode.Parse("""
            {
              "Image": "nginx",
              "Env": ["SOURCE=C:\\src"],
              "HostConfig": {
                "Binds": ["C:\\src:/app:ro", "data:/data", "/srv/www:/www", 42],
                "Mounts": [
                  { "Type": "bind", "Source": "D:/Meine Projekte/web", "Target": "/web" },
                  { "Type": "volume", "Source": "C:\\not-a-folder", "Target": "/v" },
                  { "Type": "bind", "Source": "\\\\wsl$\\Ubuntu\\home", "Target": "/home" },
                  { "Type": "npipe", "Source": "\\\\.\\pipe\\docker_engine", "Target": "\\\\.\\pipe\\docker_engine" }
                ]
              }
            }
            """);

        Assert.True(WslPaths.TranslateCreateBody(body));

        var host = body!["HostConfig"]!;
        Assert.Equal(["/mnt/c/src:/app:ro", "data:/data", "/srv/www:/www", "42"], host["Binds"]!.AsArray().Select(node => node!.ToJsonString().Trim('"')));
        var mounts = host["Mounts"]!.AsArray();
        Assert.Equal("/mnt/d/Meine Projekte/web", mounts[0]!["Source"]!.GetValue<string>());
        Assert.Equal(@"C:\not-a-folder", mounts[1]!["Source"]!.GetValue<string>());
        Assert.Equal(@"\\wsl$\Ubuntu\home", mounts[2]!["Source"]!.GetValue<string>());
        Assert.Equal(@"\\.\pipe\docker_engine", mounts[3]!["Source"]!.GetValue<string>());
        // only the binds: a variable that names a folder is the container's own business
        Assert.Equal(@"SOURCE=C:\src", body["Env"]![0]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""{"Image":"nginx"}""")]
    [InlineData("""{"Image":"nginx","HostConfig":{"Binds":["data:/data"],"Mounts":[{"Type":"volume","Source":"data","Target":"/d"}]}}""")]
    [InlineData("""{"HostConfig":{"Binds":null,"Mounts":"x"}}""")]
    [InlineData("""{"HostConfig":[]}""")]
    [InlineData("[]")]
    [InlineData("null")]
    public void A_create_body_without_drive_folders_is_left_alone(string json) => Assert.False(WslPaths.TranslateCreateBody(JsonNode.Parse(json)));

    // ---- docker create from the run form, per engine -----------------------------------------------------------------------------

    [Fact]
    public void The_thixdock_engine_of_windows_gets_the_drive_folders_as_wsl_sees_them()
    {
        var host = HostConfigOf(ContainerService.CreateBody(ContainerService.Validate(SpecWithFolders()), ThixEngineOfWindows));

        Assert.Equal(["/mnt/c/Users/anna/src:/app:ro", "/mnt/d/Meine Projekte/web:/web", "db-data:/var/lib/db", "/srv/www:/www"], Binds(host));
    }

    [Theory]
    [InlineData("desktop")]
    [InlineData("pipe")]
    [InlineData("ssh")]
    [InlineData("tcp")]
    [InlineData("thixdock-macos")]
    [InlineData("demo")]
    [InlineData("none")]
    public void Every_other_engine_gets_the_folder_as_it_was_given(string engine)
    {
        var host = HostConfigOf(ContainerService.CreateBody(ContainerService.Validate(SpecWithFolders()), EngineOf(engine)));

        Assert.Equal([@"C:\Users\anna\src:/app:ro", "D:/Meine Projekte/web:/web", "db-data:/var/lib/db", "/srv/www:/www"], Binds(host));
    }

    [Fact]
    public void A_share_goes_to_the_thixdock_engine_unchanged()
    {
        // the run form refuses it (no absolute path of the engine's computer) – the body itself never makes something else of it
        var spec = new RunSpec { Image = "nginx", Mounts = [new MountSpec { Kind = MountKind.Bind, Source = @"\\server\share\web", Target = "/web" }] };
        Assert.Equal("Mounts", Assert.Throws<BusinessException>(() => ContainerService.Validate(spec)).Field);

        Assert.Equal([@"\\server\share\web:/web"], Binds(HostConfigOf(ContainerService.CreateBody(spec, ThixEngineOfWindows))));
    }

    [Fact]
    public void Duplicate_and_template_show_the_folder_of_windows_again()
    {
        var details = new ContainerDetails
        {
            Info = new ContainerInfo { Image = "nginx:1.27" },
            Mounts =
            [
                new ContainerMount("bind", "", "/mnt/c/Users/anna/src", "/app", true),
                new ContainerMount("bind", "", "/mnt/d/Meine Projekte/web", "/web", false),
                new ContainerMount("volume", "db-data", "/var/lib/docker/volumes/db-data/_data", "/var/lib/db", false),
                new ContainerMount("bind", "", "/srv/www", "/www", false),
                new ContainerMount("bind", "", "/mnt/wsl/shared", "/shared", false),
            ],
        };

        var onWindows = ContainerService.SpecOf(details, ThixEngineOfWindows);
        Assert.Equal([@"C:\Users\anna\src", @"D:\Meine Projekte\web", "db-data", "/srv/www", "/mnt/wsl/shared"], onWindows.Mounts.Select(mount => mount.Source));
        Assert.True(onWindows.Mounts[0].ReadOnly);
        Assert.Equal(MountKind.Volume, onWindows.Mounts[2].Kind);

        // and the copy runs again with the same folders
        Assert.Equal(["/mnt/c/Users/anna/src:/app:ro", "/mnt/d/Meine Projekte/web:/web", "db-data:/var/lib/db", "/srv/www:/www", "/mnt/wsl/shared:/shared"],
            Binds(HostConfigOf(ContainerService.CreateBody(ContainerService.Validate(onWindows), ThixEngineOfWindows))));

        // another engine has a real folder /mnt/c of its own
        var elsewhere = ContainerService.SpecOf(details, EngineOf("desktop"));
        Assert.Equal("/mnt/c/Users/anna/src", elsewhere.Mounts[0].Source);
    }

    [Fact]
    public async Task A_container_with_a_folder_of_wsl_comes_back_from_the_engine_as_the_folder_of_windows()
    {
        // the demo engine stands in for dockerd: what CreateBody sends the ThixDock engine, inspect gives back
        var spec = ContainerService.Validate(new RunSpec
        {
            Image = "nginx:1.27",
            Name = "web-src",
            Mounts = [new MountSpec { Kind = MountKind.Bind, Source = "/mnt/c/Users/anna/src", Target = "/usr/share/nginx/html" }],
        });
        var id = await ContainerService.RunAsync(spec);

        var details = await ContainerService.GetAsync(id);
        var bind = Assert.Single(details.Mounts);
        Assert.Equal("bind", bind.Type);
        Assert.Equal("/mnt/c/Users/anna/src", bind.Source);
        Assert.Equal(@"C:\Users\anna\src", Assert.Single(ContainerService.SpecOf(details, ThixEngineOfWindows).Mounts).Source);
        // shown on the demo engine itself: no translation
        Assert.Equal("/mnt/c/Users/anna/src", Assert.Single(ContainerService.SpecOf(details).Mounts).Source);
    }

    [Fact]
    public void A_drive_folder_and_a_linux_folder_are_both_absolute_in_the_run_form()
    {
        foreach (var source in new[] { @"C:\src", "C:/src", "/srv/www" })
        {
            var spec = ContainerService.Validate(new RunSpec { Image = "nginx", Mounts = [new MountSpec { Kind = MountKind.Bind, Source = source, Target = "/app" }] });
            Assert.Equal(source, Assert.Single(spec.Mounts).Source);
        }

        foreach (var source in new[] { "src", "./src", "~/src", @"\\server\share" })
        {
            var spec = new RunSpec { Image = "nginx", Mounts = [new MountSpec { Kind = MountKind.Bind, Source = source, Target = "/app" }] };
            Assert.Equal("Mounts", Assert.Throws<BusinessException>(() => ContainerService.Validate(spec)).Field);
        }
    }

    // ---- The relay of the pipe bridge ----------------------------------------------------------------------------------------------

    private const string Ping = "GET /_ping HTTP/1.1\r\nHost: api.moby.localhost\r\nUser-Agent: Docker-Client/28.5.1 (windows)\r\n\r\n";

    private const string ListContainers = "GET /v1.51/containers/json?all=1 HTTP/1.1\r\nHost: api.moby.localhost\r\n\r\n";

    private const string CreateJson = """{"Image":"nginx","Env":["A=C:\\x"],"HostConfig":{"Binds":["C:\\Users\\anna\\src:/app:ro","data:/data"],"Mounts":[{"Type":"bind","Source":"D:/Meine Projekte/web","Target":"/web"}]}}""";

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(65536)]
    public async Task The_relay_rewrites_a_create_request_between_others_on_one_connection(int piece)
    {
        var input = Ping + Create("/v1.51/containers/create?name=web", CreateJson) + ListContainers + Ping;

        var output = await RelayAsync(input, piece);

        Assert.StartsWith(Ping, output, StringComparison.Ordinal);
        Assert.EndsWith(ListContainers + Ping, output, StringComparison.Ordinal);
        var (head, body) = SplitRequest(output[Ping.Length..^(ListContainers.Length + Ping.Length)]);
        Assert.Equal("POST /v1.51/containers/create?name=web HTTP/1.1", head[0]);
        Assert.Contains("Content-Type: application/json", head);
        Assert.Equal(Encoding.UTF8.GetByteCount(body).ToString(CultureInfo.InvariantCulture), ContentLength(head));
        AssertTranslated(body);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(65536)]
    public async Task A_chunked_create_body_is_translated_and_goes_on_with_a_length(int piece)
    {
        var bytes = Encoding.UTF8.GetBytes(CreateJson);
        var half = bytes.Length / 2;
        var chunks = $"{half:x};note=1\r\n{CreateJson[..half]}\r\n{bytes.Length - half:X}\r\n{CreateJson[half..]}\r\n0\r\n\r\n";
        var input = "POST /containers/create HTTP/1.1\r\nHost: api.moby.localhost\r\nTransfer-Encoding: chunked\r\nContent-Type: application/json\r\n\r\n" + chunks + Ping;

        var output = await RelayAsync(input, piece);

        Assert.EndsWith(Ping, output, StringComparison.Ordinal);
        var (head, body) = SplitRequest(output[..^Ping.Length]);
        Assert.Equal("POST /containers/create HTTP/1.1", head[0]);
        Assert.DoesNotContain(head, line => line.StartsWith("Transfer-Encoding", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(Encoding.UTF8.GetByteCount(body).ToString(CultureInfo.InvariantCulture), ContentLength(head));
        AssertTranslated(body);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(65536)]
    public async Task Every_other_request_goes_on_byte_for_byte(int piece)
    {
        // a build context is binary and may hold anything – also the words of a create request
        var context = "\0\u0001binary POST /containers/create HTTP/1.1\r\n\r\n{\"HostConfig\":{\"Binds\":[\"C:\\\\x:/x\"]}}\u00ff";
        var input = Ping
                    + "HEAD /_ping HTTP/1.1\r\nHost: api.moby.localhost\r\n\r\n"
                    + "POST /v1.51/containers/0123abcd/start HTTP/1.1\r\nHost: api.moby.localhost\r\nContent-Length: 0\r\n\r\n"
                    + Create("/v1.51/containers/0123abcd/update", """{"Binds":["C:\\src:/app"]}""")
                    + Create("/v1.51/containers/create/extra", CreateJson)
                    + "GET /v1.51/containers/create HTTP/1.1\r\nHost: api.moby.localhost\r\n\r\n"
                    + $"POST /v1.51/build?t=web HTTP/1.1\r\nHost: api.moby.localhost\r\nTransfer-Encoding: chunked\r\nContent-Type: application/x-tar\r\n\r\n{Encoding.UTF8.GetByteCount(context):x}\r\n{context}\r\n0\r\n\r\n"
                    + "DELETE /v1.51/containers/0123abcd?force=1 HTTP/1.1\r\nHost: api.moby.localhost\r\n\r\n"
                    + ListContainers;

        Assert.Equal(input, await RelayAsync(input, piece));
    }

    [Theory]
    [InlineData("""{ "Image": "nginx", "HostConfig": { "Binds": [ "data:/data", "/srv/www:/www" ] } }""")]
    [InlineData("""{"Image":"nginx","HostConfig":{"Binds":["C:\\src:/app"]""")]
    [InlineData("""{"HostConfig":{"Binds":["C:\\src:/app"]},"HostConfig":{"Binds":["C:\\src:/app"]}}""")]
    [InlineData("not json at all")]
    public async Task A_create_request_with_nothing_to_translate_or_any_doubt_goes_on_as_it_came(string json)
    {
        var input = Create("/v1.51/containers/create", json) + Ping;

        Assert.Equal(input, await RelayAsync(input, 4));
    }

    [Fact]
    public async Task A_create_request_with_a_framing_of_doubt_and_everything_after_it_goes_on_as_it_came()
    {
        var body = CreateJson;
        var length = Encoding.UTF8.GetByteCount(body);
        foreach (var head in new[]
                 {
                     $"POST /containers/create HTTP/1.1\r\nContent-Length: {length}\r\nContent-Length: {length + 1}\r\n\r\n",
                     $"POST /containers/create HTTP/1.1\r\nContent-Length: {length}\r\nTransfer-Encoding: chunked\r\n\r\n",
                     $"POST /containers/create HTTP/1.1\r\nTransfer-Encoding: gzip, chunked\r\n\r\n",
                     $"POST /containers/create HTTP/1.1\r\nContent-Length: {length}\r\n folded: header\r\n\r\n",
                     $"POST /containers/create HTTP/2.0\r\nContent-Length: {length}\r\n\r\n",
                 })
        {
            var input = head + body + Create("/containers/create", CreateJson);
            Assert.Equal(input, await RelayAsync(input, 6));
        }

        // a gzipped body or one waiting for 100-continue is not read either – but the next request is again
        foreach (var header in new[] { "Content-Encoding: gzip", "Expect: 100-continue" })
        {
            var input = $"POST /containers/create HTTP/1.1\r\n{header}\r\nContent-Length: {length}\r\n\r\n{body}";
            Assert.Equal(input, await RelayAsync(input, 6));
        }
    }

    [Fact]
    public async Task A_create_request_cut_short_goes_on_as_far_as_it_came()
    {
        var create = Create("/containers/create", CreateJson);
        foreach (var cut in new[] { 10, create.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4, create.Length - 5 })
        {
            Assert.Equal(create[..cut], await RelayAsync(create[..cut], 4));
        }

        var chunked = $"POST /containers/create HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n{Encoding.UTF8.GetByteCount(CreateJson):x}\r\n{CreateJson}\r\n";
        Assert.Equal(chunked, await RelayAsync(chunked, 4));
    }

    [Theory]
    [InlineData("POST /v1.51/exec/0123abcd/start HTTP/1.1\r\nHost: api.moby.localhost\r\nConnection: Upgrade\r\nUpgrade: tcp\r\nContent-Type: application/json\r\nContent-Length: 27\r\n\r\n{\"Detach\":false,\"Tty\":true}")]
    [InlineData("POST /v1.51/containers/0123abcd/attach?stream=1&stdin=1&stdout=1 HTTP/1.1\r\nHost: api.moby.localhost\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n")]
    [InlineData("POST /v1.51/containers/0123abcd/attach?stream=1&stdin=1 HTTP/1.1\r\nHost: api.moby.localhost\r\n\r\n")]
    [InlineData("POST /session HTTP/1.1\r\nHost: api.moby.localhost\r\nUpgrade: h2c\r\nConnection: Upgrade\r\nX-Docker-Expose-Session-Uuid: abc\r\n\r\n")]
    [InlineData("POST /grpc HTTP/1.1\r\nHost: api.moby.localhost\r\nUpgrade: h2c\r\nConnection: Upgrade\r\n\r\n")]
    public async Task After_an_upgrade_the_connection_is_a_stream_of_its_own_and_goes_on_as_it_came(string upgrade)
    {
        // what the terminal types after the upgrade may look like anything – even like a create request
        var input = upgrade + Create("/containers/create", CreateJson) + "ls -la\r\n\u0003exit\r\n";

        Assert.Equal(input, await RelayAsync(input, 3));
    }

    [Theory]
    [InlineData("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n")]
    [InlineData("\u0016\u0003\u0001\u0002\u0000\u0001\u0000\u0001\u00fc\u0003\u0003")]
    [InlineData("hello\n")]
    [InlineData("\r\n")]
    public async Task What_is_no_http_goes_on_as_it_came(string start)
    {
        var input = start + Create("/containers/create", CreateJson);

        Assert.Equal(input, await RelayAsync(input, 2));
    }

    [Fact]
    public async Task The_utf8_of_a_create_body_stays_whole()
    {
        var json = """{"Image":"nginx","Labels":{"owner":"Jürgen Müller ✓"},"HostConfig":{"Binds":["C:\\Büro\\Daten:/data"]}}""";

        var (_, body) = SplitRequest(await RelayAsync(Create("/containers/create", json), 1));

        var root = JsonNode.Parse(body)!;
        Assert.Equal("Jürgen Müller ✓", root["Labels"]!["owner"]!.GetValue<string>());
        Assert.Equal("/mnt/c/Büro/Daten:/data", root["HostConfig"]!["Binds"]![0]!.GetValue<string>());
    }

    // ---- The pipe bridge itself (Windows) -------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_docker_program_reaches_the_engine_through_the_pipe_with_wsl_folders()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var name = "thixdock-test-" + Guid.NewGuid().ToString("N");
        var engine = new RecordingEngine("HTTP/1.1 201 Created\r\nContent-Length: 2\r\n\r\n{}");
        using var bridge = EngineBridge.TryStart(name, _ => Task.FromResult<Stream>(engine));
        Assert.NotNull(bridge);

        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None);
        await client.ConnectAsync(5000);
        client.Write(Encoding.UTF8.GetBytes(Ping + Create("/v1.51/containers/create", CreateJson) + ListContainers));
        // the docker program ends its input: a message of zero bytes (go-winio's CloseWrite)
        Assert.True(WriteFile(client.SafePipeHandle, [], 0, out _, IntPtr.Zero));

        var answer = await Task.Run(() => ReadToEnd(client)).WaitAsync(Patience);
        Assert.Equal("HTTP/1.1 201 Created\r\nContent-Length: 2\r\n\r\n{}", answer);
        await engine.Disposed.Task.WaitAsync(Patience);

        var received = engine.Received;
        Assert.StartsWith(Ping, received, StringComparison.Ordinal);
        Assert.EndsWith(ListContainers, received, StringComparison.Ordinal);
        var (head, body) = SplitRequest(received[Ping.Length..^ListContainers.Length]);
        Assert.Equal("POST /v1.51/containers/create HTTP/1.1", head[0]);
        AssertTranslated(body);
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------------------

    /// <summary>The engines that take a folder as it is given.</summary>
    private static EngineTarget? EngineOf(string key) => key switch
    {
        // Docker Desktop translates the drive folders itself
        "desktop" => new EngineTarget(key, "Docker Desktop", "", EngineSource.Local, new DockerEndpoint(EndpointKind.NamedPipe, "dockerDesktopLinuxEngine")),
        // the pipe the ThixDock engine publishes: there the bridge translates (else a Docker service of Windows that takes the folder itself)
        "pipe" => new EngineTarget(key, "docker_engine", "", EngineSource.Local, new DockerEndpoint(EndpointKind.NamedPipe, "docker_engine"), LocalEngineId: Guid.NewGuid()),
        // another computer has folders of its own
        "ssh" => new EngineTarget(key, "Server", "", EngineSource.Connection, new DockerEndpoint(EndpointKind.Ssh, "server", UserName: "anna"), Guid.NewGuid()),
        "tcp" => new EngineTarget(key, "NAS", "", EngineSource.Connection, new DockerEndpoint(EndpointKind.Tcp, "nas", 2375), Guid.NewGuid()),
        // the ThixDock engine of macOS: Colima mounts the folders of the Mac as they are
        "thixdock-macos" => new EngineTarget(key, "ThixDock-Engine", "", EngineSource.ThixEngine, new DockerEndpoint(EndpointKind.UnixSocket, "/Users/anna/.colima/thixdock/docker.sock")),
        "demo" => new EngineTarget(key, "Demo", "", EngineSource.Demo, new DockerEndpoint(EndpointKind.Demo, "demo")),
        _ => null,
    };

    private static RunSpec SpecWithFolders() => new()
    {
        Image = "nginx:1.27",
        Mounts =
        [
            new MountSpec { Kind = MountKind.Bind, Source = @"C:\Users\anna\src", Target = "/app", ReadOnly = true },
            new MountSpec { Kind = MountKind.Bind, Source = "D:/Meine Projekte/web", Target = "/web" },
            new MountSpec { Kind = MountKind.Volume, Source = "db-data", Target = "/var/lib/db" },
            new MountSpec { Kind = MountKind.Bind, Source = "/srv/www", Target = "/www" },
        ],
    };

    private static JsonElement HostConfigOf(JsonObject body) => JsonDocument.Parse(body.ToJsonString()).RootElement.GetProperty("HostConfig");

    private static List<string?> Binds(JsonElement host) => host.GetProperty("Binds").EnumerateArray().Select(bind => bind.GetString()).ToList();

    private static string Create(string path, string json) =>
        $"POST {path} HTTP/1.1\r\nHost: api.moby.localhost\r\nUser-Agent: Docker-Client/28.5.1 (windows)\r\nContent-Length: {Encoding.UTF8.GetByteCount(json)}\r\nContent-Type: application/json\r\n\r\n{json}";

    private static void AssertTranslated(string body)
    {
        var root = JsonNode.Parse(body)!;
        var host = root["HostConfig"]!;
        Assert.Equal("/mnt/c/Users/anna/src:/app:ro", host["Binds"]![0]!.GetValue<string>());
        Assert.Equal("data:/data", host["Binds"]![1]!.GetValue<string>());
        Assert.Equal("/mnt/d/Meine Projekte/web", host["Mounts"]![0]!["Source"]!.GetValue<string>());
        Assert.Equal(@"A=C:\x", root["Env"]![0]!.GetValue<string>());
        Assert.Equal("nginx", root["Image"]!.GetValue<string>());
    }

    private static (List<string> Head, string Body) SplitRequest(string request)
    {
        var end = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(end > 0, "no head");
        return (request[..end].Split("\r\n").ToList(), request[(end + 4)..]);
    }

    private static string? ContentLength(List<string> head) =>
        head.Where(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Select(line => line["Content-Length:".Length..].Trim()).SingleOrDefault();

    /// <summary>The relay from a client that sends <paramref name="input"/> in pieces of <paramref name="piece"/> bytes; what reached the engine.</summary>
    private static async Task<string> RelayAsync(string input, int piece)
    {
        var bytes = Encoding.UTF8.GetBytes(input);
        using var engine = new MemoryStream();
        Assert.True(await RequestRelay.RelayAsync(new PiecewiseStream(bytes, piece), engine, WslPaths.TranslateCreateBody, CancellationToken.None).WaitAsync(Patience));
        return Encoding.UTF8.GetString(engine.ToArray());
    }

    private static string ReadToEnd(Stream stream)
    {
        using var answer = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            answer.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(answer.ToArray());
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool WriteFile(SafeHandle handle, byte[] buffer, int count, out int written, IntPtr overlapped);

    /// <summary>A client that sends its bytes in pieces – the way a pipe delivers them – and then ends.</summary>
    private sealed class PiecewiseStream(byte[] bytes, int piece) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var length = Math.Min(Math.Min(piece, buffer.Length), bytes.Length - _position);
            bytes.AsSpan(_position, length).CopyTo(buffer);
            _position += length;
            return length;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return Read(buffer.Span);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A fake engine: keeps what came, and answers once the client's input ended.</summary>
    private sealed class RecordingEngine(string answer) : Stream, IHalfClosable
    {
        private readonly MemoryStream _received = new();
        private readonly TaskCompletionSource _inputEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly MemoryStream _answer = new(Encoding.UTF8.GetBytes(answer));

        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Received
        {
            get
            {
                lock (_received)
                {
                    return Encoding.UTF8.GetString(_received.ToArray());
                }
            }
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public void CloseWrite() => _inputEnded.TrySetResult();

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _inputEnded.Task.WaitAsync(cancellationToken);
            lock (_answer)
            {
                return _answer.Read(buffer.Span);
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_received)
            {
                _received.Write(buffer.Span);
            }

            return ValueTask.CompletedTask;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed.TrySetResult();
            base.Dispose(disposing);
        }
    }
}
