using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Tests;

/// <summary>
/// The Docker client's plumbing without a real engine: the pipe bridge and its half-close, the process connections (with harmless programs of the
/// system: sort, ping/sleep, a script – never wsl, colima or ssh), TLS checks, an engine that hangs, DOCKER_HOST, pull progress and old engines.
/// </summary>
public sealed class ClientFixTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private readonly TestData _data = new();

    public void Dispose() => _data.Dispose();

    // ---- The pipe bridge -------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_bridge_passes_the_end_of_the_input_on_and_still_returns_the_answer()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var name = "thixdock-test-" + Guid.NewGuid().ToString("N");
        var engine = new UppercaseAtEndEngine();
        using var bridge = EngineBridge.TryStart(name, _ => Task.FromResult<Stream>(engine));
        Assert.NotNull(bridge);

        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None);
        await client.ConnectAsync(5000);
        // like dockerd's pipe: the docker program (go-winio) can end its input only on a pipe in message mode
        Assert.True(GetNamedPipeInfo(client.SafePipeHandle, out var flags, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
        Assert.Equal(PipeTypeMessage, flags & PipeTypeMessage);
        client.Write("hello\n"u8);
        // what go-winio's CloseWrite does: a message of zero bytes
        Assert.True(WriteFile(client.SafePipeHandle, [], 0, out _, IntPtr.Zero));

        var answer = await Task.Run(() => ReadToEnd(client)).WaitAsync(Patience);
        Assert.Equal("HELLO\n", answer);
        Assert.True(engine.HalfClosed);
        await engine.Disposed.Task.WaitAsync(Patience);
    }

    [Fact]
    public async Task A_client_that_hangs_up_ends_its_bridge_connection()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var name = "thixdock-test-" + Guid.NewGuid().ToString("N");
        var engine = new UppercaseAtEndEngine();
        using var bridge = EngineBridge.TryStart(name, _ => Task.FromResult<Stream>(engine));
        Assert.NotNull(bridge);

        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None);
        await client.ConnectAsync(5000);
        client.Write("hello\n"u8);
        await client.DisposeAsync();

        await engine.Disposed.Task.WaitAsync(Patience);
        Assert.False(engine.HalfClosed);
    }

    // ---- Process connections (ssh, wsl) --------------------------------------------------------------------------------

    [Fact]
    public async Task A_process_connection_ends_only_its_input_and_the_answer_still_comes()
    {
        var sort = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "sort.exe") : "/usr/bin/sort";
        using var transport = new ProcessTransport(sort, []);
        var stream = await transport.ConnectAsync(CancellationToken.None);
        // enough plain text that Windows' sort does not take it for UTF-16
        await stream.WriteAsync(Encoding.ASCII.GetBytes("banana bread\r\napple pie\r\ncherry cake\r\n"));
        // sort answers only at the end of its input
        ((IHalfClosable)stream).CloseWrite();
        using (var reader = new StreamReader(stream, leaveOpen: true))
        {
            var text = await reader.ReadToEndAsync().WaitAsync(Patience);
            Assert.Equal("apple pie\nbanana bread\ncherry cake\n", text.Replace("\r\n", "\n", StringComparison.Ordinal));
        }

        await stream.DisposeAsync();
        await ((ProcessStream)stream).Teardown.WaitAsync(Patience);
    }

    [Fact]
    public async Task Disposing_a_process_connection_neither_waits_for_the_process_nor_keeps_its_output()
    {
        var (program, arguments) = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "PING.EXE"), new[] { "-n", "30", "127.0.0.1" })
            : ("/bin/sleep", ["30"]);
        using var transport = new ProcessTransport(program, arguments);
        var stream = (ProcessStream)await transport.ConnectAsync(CancellationToken.None);

        // the process does not end when its input closes: before, Dispose waited 500 ms and killed it on the caller's (the UI) thread
        var watch = Stopwatch.StartNew();
        stream.Dispose();
        watch.Stop();
        Assert.True(watch.ElapsedMilliseconds < 300, $"Dispose took {watch.ElapsedMilliseconds} ms");

        // it is killed in the background, and the read end of its output goes with it
        await stream.Teardown.WaitAsync(Patience);
        Assert.Throws<ObjectDisposedException>(() => stream.Read(new byte[1], 0, 1));
    }

    [Fact]
    public async Task The_error_of_a_process_connection_is_its_own_without_warnings_and_known_when_it_fails()
    {
        var folder = Path.Combine(_data.Folder, "engine");
        Directory.CreateDirectory(folder);
        string program;
        string[] arguments;
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(folder, "engine.cmd");
            File.WriteAllText(script, string.Join("\r\n",
                "@echo off",
                "if exist \"%~dp0ok\" goto answer",
                "echo Warning: Permanently added 'example' (ED25519) to the list of known hosts. 1>&2",
                "echo boom: permission denied 1>&2",
                "exit /b 255",
                ":answer",
                "set /p line=",
                "echo HTTP/1.1 200 OK",
                "echo Content-Length: 2",
                "echo.",
                "<nul set /p =OK",
                ""));
            program = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            arguments = ["/d", "/c", script];
        }
        else
        {
            var script = Path.Combine(folder, "engine.sh");
            File.WriteAllText(script, string.Join("\n",
                "if [ -f \"$(dirname \"$0\")/ok\" ]; then",
                "  read line",
                "  printf 'HTTP/1.1 200 OK\\r\\nContent-Length: 2\\r\\n\\r\\nOK'",
                "  exit 0",
                "fi",
                "echo \"Warning: Permanently added 'example' (ED25519) to the list of known hosts.\" >&2",
                "echo \"boom: permission denied\" >&2",
                "exit 255",
                ""));
            program = "/bin/sh";
            arguments = [script];
        }

        using var client = new DockerClient(new ProcessTransport(program, arguments));
        // the failure comes only after the error output of the process is read: the reason is known, the ssh warning is not it
        await Assert.ThrowsAnyAsync<Exception>(() => client.PingAsync(CancellationToken.None));
        Assert.Equal("boom: permission denied", client.TransportError);

        // a connection that gets an answer clears the old reason
        File.WriteAllText(Path.Combine(folder, "ok"), "");
        Assert.True(await client.PingAsync(CancellationToken.None));
        Assert.Null(client.TransportError);
    }

    [Fact]
    public void Ssh_prints_only_errors()
    {
        var arguments = DockerTransports.SshArguments(new DockerEndpoint(EndpointKind.Ssh, "host", 22, "me"));
        Assert.Contains("LogLevel=ERROR", arguments);
        Assert.Equal(["-l", "me", "--", "host", "docker", "system", "dial-stdio"], arguments.TakeLast(7));
    }

    // ---- TLS -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Tls_reaches_an_engine_whose_certificate_names_its_address()
    {
        using var authority = Authority("CN=Engines CA");
        using var server = Leaf("CN=engine", authority, ServerAuthentication, address: IPAddress.Loopback);
        var folder = CertificateFolder(authority);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serve = Task.Run(async () =>
            {
                using var socket = await listener.AcceptTcpClientAsync();
                await using var ssl = new SslStream(socket.GetStream());
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = server });
                await ssl.WriteAsync("OK"u8.ToArray());
            });

            using var transport = new TcpTransport("127.0.0.1", port, folder);
            await using var stream = await transport.ConnectAsync(CancellationToken.None).WaitAsync(Patience);
            var answer = new byte[2];
            await stream.ReadExactlyAsync(answer).AsTask().WaitAsync(Patience);
            Assert.Equal("OK", Encoding.ASCII.GetString(answer));
            await serve.WaitAsync(Patience);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void Tls_takes_only_a_server_certificate_of_the_authority_that_names_the_engine()
    {
        using var authority = Authority("CN=Engines CA");
        using var server = Leaf("CN=engine", authority, ServerAuthentication, address: IPAddress.Loopback);
        using var clientOnly = Leaf("CN=client", authority, ClientAuthentication, address: null);
        using var stranger = Authority("CN=Someone else");
        using var foreign = Leaf("CN=engine", stranger, ServerAuthentication, address: IPAddress.Loopback);
        using var intermediate = Leaf("CN=Engines intermediate", authority, null, address: null, isAuthority: true);
        using var fromIntermediate = Leaf("CN=engine", intermediate, ServerAuthentication, address: IPAddress.Loopback);
        using var transport = new TcpTransport("127.0.0.1", 2376, CertificateFolder(authority));
        const SslPolicyErrors untrusted = SslPolicyErrors.RemoteCertificateChainErrors;

        Assert.True(transport.ValidateServer(this, server, null, untrusted));
        // a client certificate of the same authority (clientAuth only) must not pass for the engine
        Assert.False(transport.ValidateServer(this, clientOnly, null, untrusted));
        // the name check stays
        Assert.False(transport.ValidateServer(this, server, null, untrusted | SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(transport.ValidateServer(this, foreign, null, untrusted));
        Assert.False(transport.ValidateServer(this, null, null, SslPolicyErrors.RemoteCertificateNotAvailable));

        // an engine certificate of an intermediate authority: the engine sends the intermediate along
        Assert.False(transport.ValidateServer(this, fromIntermediate, null, untrusted));
        using var sent = new X509Chain();
        sent.ChainPolicy.ExtraStore.Add(intermediate);
        Assert.True(transport.ValidateServer(this, fromIntermediate, sent, untrusted));

        // without ca.pem the system decides
        using var system = new TcpTransport("127.0.0.1", 2376, "");
        Assert.True(system.ValidateServer(this, server, null, SslPolicyErrors.None));
        Assert.False(system.ValidateServer(this, server, null, untrusted));
    }

    // ---- An engine that hangs ------------------------------------------------------------------------------------------

    /// <summary>
    /// The list measures its containers in rounds, the next one begins when the last is over: a measurement the engine never answers (or stops
    /// answering halfway) ends at the time limit of a call, on every way to an engine, and gives its connection back. Without that one container
    /// that hangs would keep the numbers of all the others from ever changing again.
    /// </summary>
    [Theory]
    [InlineData("tcp", false)]
    [InlineData("tcp", true)]
    [InlineData("tls", false)]
    [InlineData("tls", true)]
    [InlineData("pipe", false)]
    [InlineData("pipe", true)]
    [InlineData("socket", false)]
    [InlineData("socket", true)]
    [InlineData("process", false)]
    [InlineData("process", true)]
    [InlineData("matdock", false)]
    [InlineData("matdock", true)]
    public async Task A_measurement_the_engine_never_answers_ends_at_the_time_limit(string way, bool answersHalf)
    {
        // on a busy computer half a second may be over before the engine even has the request: then once more, with more time
        if (!await EndsAtTheLimitAsync(way, answersHalf, TimeSpan.FromMilliseconds(500)))
        {
            Assert.True(await EndsAtTheLimitAsync(way, answersHalf, TimeSpan.FromSeconds(10)), "the engine never got the request");
        }
    }

    /// <summary>One measurement with this time limit, and what the test says about it; false when the limit was over before the engine had the request.</summary>
    private async Task<bool> EndsAtTheLimitAsync(string way, bool answersHalf, TimeSpan limit)
    {
        using var engine = new HangingEngine(answersHalf);
        using var client = new DockerClient(await TransportToAsync(engine, way), limit);

        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetStatsAsync("web", CancellationToken.None).WaitAsync(Patience));

        Assert.True(watch.Elapsed >= limit - TimeSpan.FromMilliseconds(50), $"it ended after {watch.ElapsedMilliseconds} ms already: the engine did not hang");
        if (way == "process")
        {
            return true; // an engine of its own, which cannot tell
        }

        if (!engine.Request.Task.IsCompleted)
        {
            return false;
        }

        // the connection that hangs is closed, not kept
        Assert.Equal("GET /containers/web/stats?stream=false HTTP/1.1", await engine.Request.Task);
        await engine.HungUp.Task.WaitAsync(Patience);
        return true;
    }

    /// <summary>A way to <paramref name="engine"/>; a process is an engine of its own that hangs the same way.</summary>
    private async Task<IDockerTransport> TransportToAsync(HangingEngine engine, string way)
    {
        switch (way)
        {
            case "tcp":
                return new TcpTransport("127.0.0.1", engine.Listen(stream => Task.FromResult<Stream>(stream)), null);

            case "tls":
                using (var authority = Authority("CN=Engines CA"))
                {
                    var server = engine.Owns(Leaf("CN=engine", authority, ServerAuthentication, address: IPAddress.Loopback));
                    var port = engine.Listen(async stream =>
                    {
                        var ssl = new SslStream(stream);
                        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = server });
                        return ssl;
                    });
                    return new TcpTransport("127.0.0.1", port, CertificateFolder(authority));
                }

            case "pipe":
                var name = "thixdock-test-" + Guid.NewGuid().ToString("N");
                var pipe = engine.Owns(new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous));
                engine.Serve(async () =>
                {
                    await pipe.WaitForConnectionAsync();
                    return pipe;
                });
                return new PipeTransport(name);

            case "socket":
                var path = Path.Combine(Path.GetTempPath(), $"thixdock-{Guid.NewGuid():N}"[..20] + ".sock"); // a socket's path is at most 104 characters on a Mac
                var socket = engine.Owns(new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified));
                socket.Bind(new UnixDomainSocketEndPoint(path));
                socket.Listen();
                engine.Serve(async () => new NetworkStream(await socket.AcceptAsync(), ownsSocket: true));
                return new UnixSocketTransport(path);

            case "process":
                var (program, arguments) = HangingProgram(engine.AnswersHalf);
                return new ProcessTransport(program, arguments);

            case "matdock":
                var (near, far) = await MatDockTests.WebSocketPairAsync();
                MatDockTransport.ConnectForTests = (_, _, _) => Task.FromResult(near);
                engine.Serve(() => Task.FromResult<Stream>(new WebSocketTunnelStream(far, _ => { })));
                return new MatDockTransport("https://dock.example.com", 1, () => "mdk_test");

            default:
                throw new ArgumentOutOfRangeException(nameof(way), way, null);
        }
    }

    /// <summary>A program that takes the first line of a request and then says nothing more for a minute (killed long before); it does not end with its input.</summary>
    private (string Program, string[] Arguments) HangingProgram(bool answersHalf)
    {
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(_data.Folder, "hangs.cmd");
            File.WriteAllText(script, string.Join("\r\n",
                "@echo off",
                "set /p line=",
                answersHalf ? "echo HTTP/1.1 200 OK& echo Content-Length: 4000& echo.& <nul set /p ={" : "rem no answer",
                "ping -n 60 127.0.0.1 >nul",
                ""));
            return (Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", script]);
        }

        var file = Path.Combine(_data.Folder, "hangs.sh");
        File.WriteAllText(file, string.Join("\n",
            "read line",
            answersHalf ? @"printf 'HTTP/1.1 200 OK\r\nContent-Length: 4000\r\n\r\n{'" : ": no answer",
            "sleep 60",
            ""));
        return ("/bin/sh", [file]);
    }

    // ---- DOCKER_HOST ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Docker_host_takes_tls_from_docker_tls_verify_and_the_certificates_from_docker_cert_path()
    {
        var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker");
        Assert.Equal(new DockerEndpoint(EndpointKind.Tls, "build", 2376, CertificateFolder: @"C:\certs\build"),
            DockerEndpoint.FromDockerHost("tcp://build:2376", "1", @"C:\certs\build"));
        // TLS on another port: DOCKER_TLS_VERIFY decides, not the port
        Assert.Equal(new DockerEndpoint(EndpointKind.Tls, "build", 2377, CertificateFolder: home), DockerEndpoint.FromDockerHost("tcp://build:2377", "1", null));
        Assert.Equal(new DockerEndpoint(EndpointKind.Tls, "build", 2376, CertificateFolder: home), DockerEndpoint.FromDockerHost("tcp://build", "1", ""));
        // port 2376 alone still means TLS, with the certificates of ~/.docker
        Assert.Equal(new DockerEndpoint(EndpointKind.Tls, "build", 2376, CertificateFolder: home), DockerEndpoint.FromDockerHost("tcp://build:2376", null, null));
        Assert.Equal(new DockerEndpoint(EndpointKind.Tcp, "build", 2375), DockerEndpoint.FromDockerHost("tcp://build:2375", null, null));
        Assert.Equal(new DockerEndpoint(EndpointKind.NamedPipe, "docker_engine"), DockerEndpoint.FromDockerHost("npipe:////./pipe/docker_engine", "1", null));
        Assert.Null(DockerEndpoint.FromDockerHost(null, "1", null));
    }

    // ---- The client --------------------------------------------------------------------------------------------------

    [Fact]
    public void A_client_disposes_its_transport()
    {
        var transport = new FakeTransport(_ => new HttpResponseMessage(HttpStatusCode.OK));
        new DockerClient(transport).Dispose();
        Assert.True(transport.IsDisposed);
    }

    [Fact]
    public async Task Pull_progress_does_not_count_the_tag_and_ends_at_100_percent()
    {
        var upToDate = await PullStepsAsync(
            """{"status":"Pulling from library/nginx","id":"latest"}""",
            """{"status":"Digest: sha256:0123"}""",
            """{"status":"Status: Image is up to date for nginx:latest"}""");
        Assert.Equal(1.0, upToDate[^1].Overall, 3);
        Assert.Equal("Status: Image is up to date for nginx:latest", upToDate[^1].Status);

        var existing = await PullStepsAsync(
            """{"status":"Pulling from library/nginx","id":"latest"}""",
            """{"status":"Already exists","id":"a1b2c3"}""",
            """{"status":"Already exists","id":"d4e5f6"}""");
        // before: the tag counted as a layer that never finished (2 of 3)
        Assert.Equal(1.0, existing[2].Overall, 3);

        var pushed = await PullStepsAsync(
            """{"status":"The push refers to repository [docker.io/team/app]"}""",
            """{"status":"Mounted from library/nginx","id":"a1b2c3"}""",
            """{"status":"Preparing","id":"d4e5f6"}""");
        Assert.Equal(0.5, pushed[2].Overall, 3);
        Assert.Equal(1.0, pushed[^1].Overall, 3);
    }

    [Fact]
    public async Task Pruning_all_volumes_leaves_out_the_filter_an_older_engine_refuses()
    {
        foreach (var (apiVersion, expectFilter) in new[] { ("1.41", false), ("1.42", true), ("1.51", true) })
        {
            var transport = new FakeTransport(request =>
            {
                var path = request.RequestUri!.AbsolutePath.Trim('/');
                if (path == "version")
                {
                    return JsonAnswer($$"""{"ApiVersion":"{{apiVersion}}"}""");
                }

                // like Docker 20.10: volume prune knows only label filters
                return request.RequestUri.Query.Contains("filters", StringComparison.Ordinal) && apiVersion == "1.41"
                    ? JsonAnswer("""{"message":"Invalid filter 'all'"}""", HttpStatusCode.BadRequest)
                    : JsonAnswer("""{"VolumesDeleted":["data","cache"],"SpaceReclaimed":2048}""");
            });
            using var client = new DockerClient(transport);
            var result = await client.PruneVolumesAsync(allUnused: true, CancellationToken.None);
            Assert.Equal(2, result.Count);
            var prune = Assert.Single(transport.Requests, path => path.StartsWith("/volumes/prune", StringComparison.Ordinal));
            Assert.Equal(expectFilter, prune.Contains("filters", StringComparison.Ordinal));

            // the version is asked once
            await client.PruneVolumesAsync(allUnused: true, CancellationToken.None);
            Assert.Single(transport.Requests, path => path == "/version");
        }
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private static readonly Oid ServerAuthentication = new("1.3.6.1.5.5.7.3.1");
    private static readonly Oid ClientAuthentication = new("1.3.6.1.5.5.7.3.2");

    private const uint PipeTypeMessage = 4;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeInfo(SafeHandle handle, out uint flags, IntPtr outBufferSize, IntPtr inBufferSize, IntPtr maxInstances);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(SafeHandle handle, byte[] buffer, int count, out int written, IntPtr overlapped);

    private static string ReadToEnd(Stream stream)
    {
        var text = new StringBuilder();
        var buffer = new byte[1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            text.Append(Encoding.UTF8.GetString(buffer, 0, read));
        }

        return text.ToString();
    }

    private static async Task<List<PullProgress>> PullStepsAsync(params string[] lines)
    {
        var body = string.Join("\n", lines) + "\n";
        var steps = new List<PullProgress>();
        using var client = new DockerClient(new FakeTransport(_ => JsonAnswer(body)));
        await client.PullImageAsync("nginx:latest", null, new ListProgress(steps), CancellationToken.None);
        return steps;
    }

    private static HttpResponseMessage JsonAnswer(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private string CertificateFolder(X509Certificate2 authority)
    {
        var folder = Path.Combine(_data.Folder, "certs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "ca.pem"), authority.ExportCertificatePem());
        return folder;
    }

    private static X509Certificate2 Authority(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    /// <summary>A certificate signed by <paramref name="issuer"/>, its key kept in a form a TLS server can use.</summary>
    private static X509Certificate2 Leaf(string subject, X509Certificate2 issuer, Oid? usage, IPAddress? address, bool isAuthority = false)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(isAuthority, false, 0, isAuthority));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            isAuthority ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign : X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        if (usage is not null)
        {
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([usage], false));
        }

        if (address is not null)
        {
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(address);
            request.CertificateExtensions.Add(names.Build());
        }

        var serial = RandomNumberGenerator.GetBytes(8);
        // within the issuer's time (an intermediate made a moment earlier ends a moment earlier)
        var notAfter = new DateTimeOffset(issuer.NotAfter.ToUniversalTime()).AddHours(-1);
        using var certificate = request.Create(issuer, DateTimeOffset.UtcNow.AddHours(-1), notAfter, serial);
        using var withKey = certificate.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
    }

    private sealed class ListProgress(List<PullProgress> steps) : IProgress<PullProgress>
    {
        public void Report(PullProgress value) => steps.Add(value);
    }

    /// <summary>A transport whose answers come from a function; it remembers the paths asked and whether it was disposed.</summary>
    private sealed class FakeTransport(Func<HttpRequestMessage, HttpResponseMessage> answer) : IDockerTransport
    {
        public List<string> Requests { get; } = [];

        public bool IsDisposed { get; private set; }

        public Uri BaseAddress { get; } = new("http://fake/");

        public string? LastError => null;

        public HttpMessageHandler CreateHandler() => new Handler(this, answer);

        public Task<Stream> ConnectAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public void Dispose() => IsDisposed = true;

        private sealed class Handler(FakeTransport owner, Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                lock (owner.Requests)
                {
                    owner.Requests.Add(request.RequestUri!.PathAndQuery);
                }

                return Task.FromResult(answer(request));
            }
        }
    }

    /// <summary>
    /// An engine that takes one request and never answers it – or sends the head and the first bytes of an answer and nothing more. It notes the
    /// request and that the client hung up.
    /// </summary>
    private sealed class HangingEngine(bool answersHalf) : IDisposable
    {
        private readonly List<IDisposable> _owned = [];

        public bool AnswersHalf => answersHalf;

        /// <summary>The first line of the request.</summary>
        public TaskCompletionSource<string> Request { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The client closed the connection.</summary>
        public TaskCompletionSource HungUp { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public T Owns<T>(T part) where T : IDisposable
        {
            _owned.Add(part);
            return part;
        }

        /// <summary>Serves the first connection to a free port of this computer, which it returns.</summary>
        public int Listen(Func<Stream, Task<Stream>> open)
        {
            var listener = Owns(new TcpListener(IPAddress.Loopback, 0));
            listener.Start();
            Serve(async () => await open((await listener.AcceptTcpClientAsync()).GetStream()));
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        public void Serve(Func<Task<Stream>> connect) => _ = Task.Run(async () =>
        {
            try
            {
                await using var stream = await connect();
                var buffer = new byte[4096];
                var request = new StringBuilder();
                while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await stream.ReadAsync(buffer);
                    if (read == 0)
                    {
                        return;
                    }

                    request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                Request.TrySetResult(request.ToString().Split("\r\n")[0]);
                if (answersHalf)
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 4000\r\n\r\n{\"cpu_stats\":"));
                    await stream.FlushAsync();
                }

                while (await stream.ReadAsync(buffer) > 0)
                {
                }
            }
            catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
            {
                // the client went, or the test is over
            }
            finally
            {
                HungUp.TrySetResult();
            }
        });

        public void Dispose() => _owned.ForEach(part => part.Dispose());
    }

    /// <summary>An engine connection that answers only at the end of its input: what it got, in capitals.</summary>
    private sealed class UppercaseAtEndEngine : Stream, IHalfClosable
    {
        private readonly MemoryStream _received = new();
        private readonly TaskCompletionSource _inputEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private MemoryStream? _answer;

        public bool HalfClosed { get; private set; }

        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public void CloseWrite()
        {
            HalfClosed = true;
            _inputEnded.TrySetResult();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _inputEnded.Task.WaitAsync(cancellationToken);
            lock (_received)
            {
                _answer ??= new MemoryStream(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(_received.ToArray()).ToUpperInvariant()));
                return _answer.Read(buffer.Span);
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_received)
            {
                _received.Write(buffer, offset, count);
            }
        }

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
            _inputEnded.TrySetException(new ObjectDisposedException(nameof(UppercaseAtEndEngine)));
            Disposed.TrySetResult();
            base.Dispose(disposing);
        }
    }
}
