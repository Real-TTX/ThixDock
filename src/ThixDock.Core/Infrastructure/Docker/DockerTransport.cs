using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Security;
using System.Net.Sockets;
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
}

/// <summary>Where an engine is: the kind of way and its address (pipe name, socket path, host, distribution).</summary>
public sealed record DockerEndpoint(EndpointKind Kind, string Address, int Port = 0, string UserName = "", string KeyFile = "", string CertificateFolder = "")
{
    /// <summary>The address as DOCKER_HOST writes it (npipe:////./pipe/docker_engine, unix:///var/run/docker.sock, tcp://host:2376, ssh://user@host).</summary>
    public string Text => Kind switch
    {
        EndpointKind.NamedPipe => $"npipe:////./pipe/{Address}",
        EndpointKind.UnixSocket => $"unix://{Address}",
        EndpointKind.Tcp or EndpointKind.Tls => $"tcp://{Address}:{Port}",
        EndpointKind.Ssh => $"ssh://{(UserName.Length > 0 ? UserName + "@" : "")}{Address}{(Port is > 0 and not 22 ? ":" + Port : "")}",
        EndpointKind.Wsl => $"wsl://{Address}",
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
    public static IDockerTransport Create(DockerEndpoint endpoint) => endpoint.Kind switch
    {
        EndpointKind.NamedPipe => new PipeTransport(endpoint.Address),
        EndpointKind.UnixSocket => new UnixSocketTransport(endpoint.Address),
        EndpointKind.Tcp => new TcpTransport(endpoint.Address, endpoint.Port, null),
        EndpointKind.Tls => new TcpTransport(endpoint.Address, endpoint.Port, endpoint.CertificateFolder),
        EndpointKind.Ssh => new ProcessTransport(SshExecutable(), SshArguments(endpoint)),
        EndpointKind.Wsl => new ProcessTransport("wsl.exe", ["-d", endpoint.Address, "-u", "root", "--", "docker", "system", "dial-stdio"]),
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
    /// changed host key refused (StrictHostKeyChecking=accept-new), then "docker system dial-stdio" on the server.
    /// </summary>
    public static List<string> SshArguments(DockerEndpoint endpoint)
    {
        var arguments = new List<string> { "-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-o", "StrictHostKeyChecking=accept-new", "-o", "ServerAliveInterval=30" };
        if (endpoint.Port is > 0 and not 22)
        {
            arguments.AddRange(["-p", endpoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        if (endpoint.KeyFile.Length > 0)
        {
            arguments.AddRange(["-i", endpoint.KeyFile, "-o", "IdentitiesOnly=yes"]);
        }

        arguments.Add(endpoint.UserName.Length > 0 ? $"{endpoint.UserName}@{endpoint.Address}" : endpoint.Address);
        arguments.AddRange(["--", "docker", "system", "dial-stdio"]);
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
    private readonly X509Certificate2? _clientCertificate;
    private readonly X509Certificate2? _authority;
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
                // Windows' TLS needs the key in a store-backed form
                _clientCertificate = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
            }

            if (File.Exists(ca))
            {
                _authority = X509CertificateLoader.LoadCertificateFromFile(ca);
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

    /// <summary>The engine's certificate must come from ca.pem when the folder has one (the engines' own authority); otherwise the system decides.</summary>
    private bool ValidateServer(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (_authority is null || certificate is null)
        {
            return errors == SslPolicyErrors.None;
        }

        using var custom = new X509Chain();
        custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        custom.ChainPolicy.CustomTrustStore.Add(_authority);
        custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        using var server = new X509Certificate2(certificate);
        // the name of a self-made engine certificate is often an address: the authority is what counts
        return custom.Build(server);
    }

    public override void Dispose()
    {
        _clientCertificate?.Dispose();
        _authority?.Dispose();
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

/// <summary>Every connection is a process (ssh, wsl) whose standard input and output carry the bytes to the engine.</summary>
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
            _lastError = $"{Path.GetFileName(executable)} wurde nicht gefunden.";
            throw new IOException(_lastError, exception);
        }

        return Task.FromResult<Stream>(new ProcessStream(process, error => _lastError = error));
    }
}

/// <summary>Reads what the process writes, writes what it reads; its error output goes to <c>onError</c> (and the log).</summary>
internal sealed class ProcessStream : Stream
{
    private readonly Process _process;
    private readonly Stream _output;
    private readonly Stream _input;
    private readonly StringBuilder _errors = new();

    public ProcessStream(Process process, Action<string> onError)
    {
        _process = process;
        _output = process.StandardOutput.BaseStream;
        _input = process.StandardInput.BaseStream;
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data))
            {
                return;
            }

            lock (_errors)
            {
                if (_errors.Length < 2000)
                {
                    _errors.AppendLine(e.Data.Trim());
                }

                onError(_errors.ToString().Trim());
            }

            Log.Warning($"{Path.GetFileName(process.StartInfo.FileName)}: {e.Data.Trim()}");
        };
        process.BeginErrorReadLine();
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush() => _input.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _input.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => _output.Read(buffer, offset, count);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _output.ReadAsync(buffer, cancellationToken);

    public override void Write(byte[] buffer, int offset, int count)
    {
        _input.Write(buffer, offset, count);
        _input.Flush();
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _input.WriteAsync(buffer, cancellationToken);
        await _input.FlushAsync(cancellationToken);
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try
            {
                _input.Dispose();
                if (!_process.WaitForExit(500))
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
            }

            _process.Dispose();
        }

        base.Dispose(disposing);
    }
}
