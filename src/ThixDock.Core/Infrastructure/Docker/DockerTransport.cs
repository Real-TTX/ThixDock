using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ThixDock.Core.Infrastructure.Docker;

/// <summary>How ThixDock reaches a Docker engine.</summary>
public enum EndpointKind
{
    /// <summary>Windows: a named pipe of this computer (\\.\pipe\docker_engine).</summary>
    NamedPipe,

    /// <summary>macOS / Linux: a Unix socket of this computer (/var/run/docker.sock, ~/.colima/…/docker.sock).</summary>
    UnixSocket,

    /// <summary>The Docker API over TCP without encryption.</summary>
    Tcp,

    /// <summary>The Docker API over TCP with TLS and client certificates.</summary>
    Tls,

    /// <summary>Over SSH: the docker program of the server relays ("docker system dial-stdio").</summary>
    Ssh,

    /// <summary>Windows: a WSL distribution of this computer; its docker program relays ("docker system dial-stdio").</summary>
    Wsl,

    /// <summary>The engine in memory of the pictures, the self test and the tests (<see cref="DemoEngine"/>).</summary>
    Demo,

    /// <summary>An environment of a MatDock: MatDock relays "docker system dial-stdio" of its host through a WebSocket (<see cref="MatDockTransport"/>).</summary>
    MatDock,
}

/// <summary>
/// Where an engine is: the kind of way and its address (pipe name, socket path, host, distribution, the address of MatDock). Never a secret: the
/// key of a MatDock is handed to its transport separately (<see cref="DockerTransports.Create"/>).
/// </summary>
/// <param name="EnvironmentId">MatDock: the id of the environment.</param>
public sealed record DockerEndpoint(EndpointKind Kind, string Address, int Port = 0, string UserName = "", string KeyFile = "", string CertificateFolder = "",
    long EnvironmentId = 0)
{
    /// <summary>
    /// The address as DOCKER_HOST writes it (npipe:////./pipe/docker_engine, unix:///var/run/docker.sock, tcp://host:2376, ssh://user@host); an
    /// environment of MatDock has none: its address in MatDock (https://dock.example.com/environments/3).
    /// </summary>
    public string Text => Kind switch
    {
        EndpointKind.NamedPipe => $"npipe:////./pipe/{Address}",
        EndpointKind.UnixSocket => $"unix://{Address}",
        EndpointKind.Tcp or EndpointKind.Tls => $"tcp://{Address}:{Port}",
        EndpointKind.Ssh => $"ssh://{(UserName.Length > 0 ? UserName + "@" : "")}{Address}{(Port is > 0 and not 22 ? ":" + Port : "")}",
        EndpointKind.Wsl => $"wsl://{Address}",
        EndpointKind.MatDock => $"{Address.TrimEnd('/')}/environments/{EnvironmentId}",
        _ => "demo://",
    };

    /// <summary>Reads a DOCKER_HOST value; null when it is none ThixDock knows.</summary>
    public static DockerEndpoint? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        value = value.Trim();
        if (value.StartsWith("npipe://", StringComparison.OrdinalIgnoreCase))
        {
            var name = value[8..].Replace('\\', '/').TrimStart('/');
            var pipe = name.StartsWith("./pipe/", StringComparison.OrdinalIgnoreCase) ? name[7..] : name;
            return pipe.Length > 0 ? new DockerEndpoint(EndpointKind.NamedPipe, pipe) : null;
        }

        if (value.StartsWith("unix://", StringComparison.OrdinalIgnoreCase))
        {
            return new DockerEndpoint(EndpointKind.UnixSocket, value[7..]);
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return null;
        }

        return uri.Scheme switch
        {
            "tcp" or "http" => new DockerEndpoint(uri.Port == 2376 ? EndpointKind.Tls : EndpointKind.Tcp, uri.Host, uri.Port > 0 ? uri.Port : 2375),
            "https" => new DockerEndpoint(EndpointKind.Tls, uri.Host, uri.Port > 0 ? uri.Port : 2376),
            "ssh" => new DockerEndpoint(EndpointKind.Ssh, uri.Host, uri.Port > 0 ? uri.Port : 22, Uri.UnescapeDataString(uri.UserInfo)),
            "wsl" => new DockerEndpoint(EndpointKind.Wsl, uri.Host),
            _ => null,
        };
    }

    /// <summary>The engine of DOCKER_HOST with the TLS settings the docker program reads beside it (DOCKER_TLS_VERIFY, DOCKER_CERT_PATH); null without one.</summary>
    public static DockerEndpoint? FromEnvironment() => FromDockerHost(
        Environment.GetEnvironmentVariable("DOCKER_HOST"),
        Environment.GetEnvironmentVariable("DOCKER_TLS_VERIFY"),
        Environment.GetEnvironmentVariable("DOCKER_CERT_PATH"));

    /// <summary>
    /// Like the docker program: TLS when DOCKER_TLS_VERIFY is set (any value), whatever the port (without a port 2376); the certificates
    /// (ca.pem, cert.pem, key.pem) come from DOCKER_CERT_PATH, otherwise from ~/.docker. Port 2376 alone still means TLS.
    /// </summary>
    internal static DockerEndpoint? FromDockerHost(string? host, string? tlsVerify, string? certPath)
    {
        var endpoint = Parse(host);
        if (endpoint is null || endpoint.Kind is not (EndpointKind.Tcp or EndpointKind.Tls))
        {
            return endpoint;
        }

        var verify = !string.IsNullOrEmpty(tlsVerify);
        if (!verify && endpoint.Kind != EndpointKind.Tls)
        {
            return endpoint;
        }

        var port = endpoint.Port;
        if (verify && Uri.TryCreate(host!.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == "tcp" && uri.Port <= 0)
        {
            port = 2376;
        }

        var folder = string.IsNullOrWhiteSpace(certPath) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker") : certPath.Trim();
        return endpoint with { Kind = EndpointKind.Tls, Port = port, CertificateFolder = folder };
    }
}

/// <summary>A connection whose sending side can end on its own (half-close): the engine learns that no more input comes and still answers.</summary>
internal interface IHalfClosable
{
    void CloseWrite();
}

/// <summary>
/// One way to an engine: the HTTP handler the API calls go through, and a raw connection for the calls that take the connection over
/// (the terminal of a container). A process transport (SSH, WSL) keeps what the process wrote to its error output (<see cref="LastError"/>).
/// </summary>
internal interface IDockerTransport : IDisposable
{
    /// <summary>The address the HTTP requests name (http://docker for pipes, sockets and processes).</summary>
    Uri BaseAddress { get; }

    HttpMessageHandler CreateHandler();

    Task<Stream> ConnectAsync(CancellationToken cancellationToken);

    /// <summary>What went wrong last (ssh: "Permission denied"), or null.</summary>
    string? LastError { get; }
}

/// <summary>Makes the transport of an endpoint.</summary>
internal static class DockerTransports
{
    /// <param name="matDockKey">
    /// The key of this computer at a MatDock by its address (null: none), asked at every connection: a new sign-in counts at once. Only an
    /// environment of MatDock needs it.
    /// </param>
    public static IDockerTransport Create(DockerEndpoint endpoint, Func<string, string?>? matDockKey = null) => endpoint.Kind switch
    {
        EndpointKind.NamedPipe => new PipeTransport(endpoint.Address),
        EndpointKind.UnixSocket => new UnixSocketTransport(endpoint.Address),
        EndpointKind.Tcp => new TcpTransport(endpoint.Address, endpoint.Port, null),
        EndpointKind.Tls => new TcpTransport(endpoint.Address, endpoint.Port, endpoint.CertificateFolder),
        EndpointKind.Ssh => new ProcessTransport(SshExecutable(), SshArguments(endpoint)),
        EndpointKind.Wsl => new ProcessTransport("wsl.exe", ["-d", endpoint.Address, "-u", "root", "--exec", "/usr/bin/docker", "system", "dial-stdio"]),
        EndpointKind.MatDock => new MatDockTransport(endpoint.Address, endpoint.EnvironmentId, () => matDockKey?.Invoke(endpoint.Address)),
        _ => DemoEngine.Shared,
    };

    /// <summary>The SSH client of the system (Windows: OpenSSH of System32, which "ssh" alone may not find from a GUI process).</summary>
    public static string SshExecutable()
    {
        if (OperatingSystem.IsWindows())
        {
            var system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe");
            return File.Exists(system) ? system : "ssh.exe";
        }

        return File.Exists("/usr/bin/ssh") ? "/usr/bin/ssh" : "ssh";
    }

    /// <summary>
    /// ssh without questions (BatchMode: keys or the agent, never a password prompt nobody sees), a new host is accepted at the first connection and a
    /// changed host key refused (StrictHostKeyChecking=accept-new), only errors on its error output (LogLevel=ERROR: no "Permanently added" warning
    /// that would read like the reason of a later failure), then "docker system dial-stdio" on the server.
    /// </summary>
    public static List<string> SshArguments(DockerEndpoint endpoint)
    {
        var arguments = new List<string>
        {
            "-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-o", "StrictHostKeyChecking=accept-new", "-o", "LogLevel=ERROR", "-o", "ServerAliveInterval=30",
        };
        if (endpoint.Port is > 0 and not 22)
        {
            arguments.AddRange(["-p", endpoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        if (endpoint.KeyFile.Length > 0)
        {
            arguments.AddRange(["-i", endpoint.KeyFile, "-o", "IdentitiesOnly=yes"]);
        }

        if (endpoint.UserName.Length > 0)
        {
            arguments.AddRange(["-l", endpoint.UserName]);
        }

        // "--" ends ssh's options: neither host nor user can become one (a host "-oProxyCommand=…")
        arguments.AddRange(["--", endpoint.Address, "docker", "system", "dial-stdio"]);
        return arguments;
    }
}

/// <summary>A transport whose HTTP connections are streams it opens itself (pipe, socket, process).</summary>
internal abstract class StreamTransport : IDockerTransport
{
    public virtual Uri BaseAddress { get; } = new("http://docker/");

    public virtual string? LastError => null;

    public virtual HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        ConnectCallback = async (_, cancellationToken) => await ConnectAsync(cancellationToken),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        MaxConnectionsPerServer = 16,
        UseProxy = false,
    };

    public abstract Task<Stream> ConnectAsync(CancellationToken cancellationToken);

    public virtual void Dispose()
    {
    }
}

internal sealed class PipeTransport(string pipeName) : StreamTransport
{
    public override async Task<Stream> ConnectAsync(CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(5000, cancellationToken);
            return pipe;
        }
        catch (TimeoutException exception)
        {
            await pipe.DisposeAsync();
            throw new IOException($"The pipe {pipeName} did not answer.", exception);
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }
}

internal sealed class UnixSocketTransport(string path) : StreamTransport
{
    public override async Task<Stream> ConnectAsync(CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>TCP, with TLS when a certificate folder is given (ca.pem: the authority of the engine, cert.pem + key.pem: this client).</summary>
internal sealed class TcpTransport : StreamTransport
{
    private readonly string _host;
    private readonly int _port;
    private static readonly Oid ServerAuthentication = new("1.3.6.1.5.5.7.3.1");

    private readonly X509Certificate2? _clientCertificate;
    private readonly X509Certificate2Collection _authorities = [];
    private readonly bool _useTls;

    public TcpTransport(string host, int port, string? certificateFolder)
    {
        _host = host;
        _port = port;
        _useTls = certificateFolder is not null;
        if (certificateFolder is { Length: > 0 })
        {
            var cert = Path.Combine(certificateFolder, "cert.pem");
            var key = Path.Combine(certificateFolder, "key.pem");
            var ca = Path.Combine(certificateFolder, "ca.pem");
            if (File.Exists(cert) && File.Exists(key))
            {
                using var pem = X509Certificate2.CreateFromPemFile(cert, key);
                // Windows' TLS needs the key in a store-backed form (in the user's key store; Dispose deletes it again)
                _clientCertificate = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.UserKeySet);
            }

            if (File.Exists(ca))
            {
                // every certificate of ca.pem is an authority, like the docker program reads it
                _authorities.ImportFromPemFile(ca);
            }
        }

        BaseAddress = new Uri($"{(_useTls ? "https" : "http")}://{host}:{port}/");
    }

    public override Uri BaseAddress { get; }

    public override HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        UseProxy = false,
        SslOptions = SslOptions(),
    };

    public override async Task<Stream> ConnectAsync(CancellationToken cancellationToken)
    {
        var client = new TcpClient();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(_host, _port, timeout.Token);
            Stream stream = client.GetStream();
            if (!_useTls)
            {
                return new OwningStream(stream, client);
            }

            var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(SslOptions(), cancellationToken);
            return new OwningStream(ssl, client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private SslClientAuthenticationOptions SslOptions() => new()
    {
        TargetHost = _host,
        ClientCertificates = _clientCertificate is null ? null : [_clientCertificate],
        RemoteCertificateValidationCallback = ValidateServer,
    };

    /// <summary>
    /// The engine's certificate must come from ca.pem when the folder has one (the engines' own authority); otherwise the system decides. Either way
    /// it must name the engine (its host name, or its address when the engine is reached by address) and be meant for a server (EKU serverAuth):
    /// the same authority usually signs the client certificates too, and none of them may stand in for the engine.
    /// </summary>
    internal bool ValidateServer(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null)
        {
            return false;
        }

        if (_authorities.Count == 0)
        {
            return errors == SslPolicyErrors.None;
        }

        if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
        {
            return false;
        }

        using var custom = new X509Chain();
        custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        custom.ChainPolicy.CustomTrustStore.AddRange(_authorities);
        custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        custom.ChainPolicy.ApplicationPolicy.Add(ServerAuthentication);
        if (chain is not null)
        {
            // the intermediate authorities the engine sent along
            custom.ChainPolicy.ExtraStore.AddRange(chain.ChainPolicy.ExtraStore);
            foreach (var element in chain.ChainElements)
            {
                custom.ChainPolicy.ExtraStore.Add(element.Certificate);
            }
        }

        using var server = new X509Certificate2(certificate);
        return custom.Build(server);
    }

    public override void Dispose()
    {
        _clientCertificate?.Dispose();
        foreach (var authority in _authorities)
        {
            authority.Dispose();
        }
    }
}

/// <summary>A stream that also disposes what it came from (the TCP client).</summary>
internal sealed class OwningStream(Stream inner, IDisposable owner) : Stream
{
    public override bool CanRead => inner.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => inner.CanWrite;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => inner.WriteAsync(buffer, cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
            owner.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// Every connection is a process (ssh, wsl) whose standard input and output carry the bytes to the engine. <see cref="LastError"/> is what the
/// process of a failed connection said; a connection that gets an answer clears it again.
/// </summary>
internal sealed class ProcessTransport(string executable, IReadOnlyList<string> arguments) : StreamTransport
{
    private volatile string? _lastError;

    public override string? LastError => _lastError;

    public override HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        ConnectCallback = async (_, cancellationToken) => await ConnectAsync(cancellationToken),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
        // every connection is a process: few of them, kept a while
        MaxConnectionsPerServer = 6,
        UseProxy = false,
    };

    public override Task<Stream> ConnectAsync(CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new IOException($"{Path.GetFileName(executable)} could not be started.");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            _lastError = F("{0} wurde nicht gefunden.", "{0} was not found.", Path.GetFileName(executable));
            throw new IOException(_lastError, exception);
        }

        return Task.FromResult<Stream>(new ProcessStream(process, error => _lastError = error, () => _lastError = null));
    }
}

/// <summary>
/// Reads what the process writes, writes what it reads; its error output goes to <c>onError</c> (and the log; warnings only to the log), its first
/// answer to <c>onAnswer</c>. When the output ends or the input breaks, the stream first waits a moment for the process to end, so that its last
/// error lines are known before the caller asks why. <see cref="CloseWrite"/> ends only the input (dial-stdio passes the end on to the engine).
/// Disposing never waits for the process: it ends in the background (<see cref="Teardown"/>), killed when it does not end by itself.
/// </summary>
internal sealed class ProcessStream : Stream, IHalfClosable
{
    private static readonly TimeSpan ExitWait = TimeSpan.FromMilliseconds(500);

    private readonly Process _process;
    private readonly Stream _output;
    private readonly Stream _input;
    private readonly StringBuilder _errors = new();
    private readonly Action? _onAnswer;
    private int _answered;
    private int _inputClosed;
    private int _disposed;

    public ProcessStream(Process process, Action<string> onError, Action? onAnswer = null)
    {
        _process = process;
        _onAnswer = onAnswer;
        _output = process.StandardOutput.BaseStream;
        _input = process.StandardInput.BaseStream;
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data))
            {
                return;
            }

            var line = e.Data.Trim();
            Log.Warning($"{Path.GetFileName(process.StartInfo.FileName)}: {line}");
            if (line.StartsWith("Warning:", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            lock (_errors)
            {
                if (_errors.Length < 2000)
                {
                    _errors.AppendLine(line);
                }

                onError(_errors.ToString().Trim());
            }
        };
        process.BeginErrorReadLine();
    }

    /// <summary>The end of the process after <see cref="Stream.Dispose()"/> (tests); done before.</summary>
    internal Task Teardown { get; private set; } = Task.CompletedTask;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush() => _input.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _input.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count == 0)
        {
            return _output.Read(buffer, offset, count);
        }

        int read;
        try
        {
            read = _output.Read(buffer, offset, count);
        }
        catch (IOException)
        {
            WaitForExit();
            throw;
        }

        if (!Received(read))
        {
            WaitForExit();
        }

        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            // a read of nothing (the HTTP handler waits for data this way) says nothing about the end
            return await _output.ReadAsync(buffer, cancellationToken);
        }

        int read;
        try
        {
            read = await _output.ReadAsync(buffer, cancellationToken);
        }
        catch (IOException)
        {
            await WaitForExitAsync();
            throw;
        }

        if (!Received(read))
        {
            await WaitForExitAsync();
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
    {
        try
        {
            _input.Write(buffer, offset, count);
            _input.Flush();
        }
        catch (IOException)
        {
            WaitForExit();
            throw;
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            await _input.WriteAsync(buffer, cancellationToken);
            await _input.FlushAsync(cancellationToken);
        }
        catch (IOException)
        {
            await WaitForExitAsync();
            throw;
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>Ends the input of the process only; what it still writes can be read to its end.</summary>
    public void CloseWrite()
    {
        if (Interlocked.Exchange(ref _inputClosed, 1) != 0)
        {
            return;
        }

        try
        {
            _input.Dispose();
        }
        catch (IOException)
        {
            // the process is gone already
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            // never wait here: Dispose runs on the UI thread (closing a terminal) and inside cancellations (switching a tab)
            CloseWrite();
            Teardown = Task.Run(EndProcessAsync);
        }

        base.Dispose(disposing);
    }

    /// <summary>True when bytes came (the first ones: the process answers); false at the end of the output.</summary>
    private bool Received(int read)
    {
        if (read == 0)
        {
            return false;
        }

        if (Interlocked.Exchange(ref _answered, 1) == 0)
        {
            _onAnswer?.Invoke();
        }

        return true;
    }

    private void WaitForExit()
    {
        try
        {
            _process.WaitForExit(ExitWait);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception)
        {
        }
    }

    /// <summary>Waits a moment for the process to end and its error output to be read (both within <see cref="ExitWait"/>).</summary>
    private async Task WaitForExitAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(ExitWait);
            await _process.WaitForExitAsync(timeout.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception)
        {
        }
    }

    /// <summary>The process ends by itself (its input is closed) or is killed after <see cref="ExitWait"/>; then its handles go.</summary>
    private async Task EndProcessAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(ExitWait);
            try
            {
                await _process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException or System.ComponentModel.Win32Exception)
        {
        }
        finally
        {
            try
            {
                // the process holds no end of the pipe any more: no read waits on it
                _output.Dispose();
            }
            catch (IOException)
            {
            }

            _process.Dispose();
        }
    }
}
