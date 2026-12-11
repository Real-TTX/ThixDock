using System.Net;
using System.Net.WebSockets;

namespace ThixDock.Core.Infrastructure.Docker;

/// <summary>
/// An environment of a MatDock. Every connection is a WebSocket to MatDock (<c>GET {address}/api/v1/device/environments/{id}/docker</c> with the
/// key of this computer), behind which MatDock runs "docker system dial-stdio" on the environment's host: the bytes of the Docker API go through
/// it as binary messages both ways, so HTTP keep-alive, the terminal of a container and the half close work as over SSH. What MatDock refuses
/// before the upgrade (no key, not an administrator, an environment that is gone or switched off) and why it ends a tunnel become
/// <see cref="LastError"/>.
/// </summary>
internal sealed class MatDockTransport(string address, long environmentId, Func<string?> key) : StreamTransport
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    private volatile string? _lastError;

    public override string? LastError => _lastError;

    /// <summary>The WebSocket of the tunnel (wss for https, ws for http).</summary>
    internal Uri TunnelAddress { get; } = TunnelOf(address, environmentId);

    /// <summary>Tests open the WebSocket themselves (a MatDock in memory): with the address and the key it would have been opened with.</summary>
    internal static Func<Uri, string, CancellationToken, Task<WebSocket>>? ConnectForTests { get; set; }

    public override HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        ConnectCallback = async (_, cancellationToken) => await ConnectAsync(cancellationToken),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
        // every connection is a command on MatDock's side (an SSH channel to the host): few of them, kept a while
        MaxConnectionsPerServer = 6,
        UseProxy = false,
    };

    public override async Task<Stream> ConnectAsync(CancellationToken cancellationToken)
    {
        var secret = key();
        if (string.IsNullOrEmpty(secret))
        {
            _lastError = "Dieser Computer ist bei MatDock nicht angemeldet – in der Verbindung „Im Browser anmelden“";
            throw new IOException(_lastError);
        }

        var socket = ConnectForTests is { } connect
            ? await connect(TunnelAddress, secret, cancellationToken)
            : await OpenAsync(secret, cancellationToken);
        _lastError = null;
        return new WebSocketTunnelStream(socket, reason => _lastError = reason);
    }

    private async Task<WebSocket> OpenAsync(string secret, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + secret);
        socket.Options.SetRequestHeader("User-Agent", CloudClient.UserAgent);
        socket.Options.CollectHttpResponseDetails = true;
        // a reverse proxy in front of MatDock ends a quiet connection (the events of an idle engine): a ping keeps it
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            await socket.ConnectAsync(TunnelAddress, timeout.Token);
            return socket;
        }
        catch (WebSocketException exception)
        {
            _lastError = socket.HttpStatusCode == 0 ? $"MatDock ist nicht erreichbar: {(exception.InnerException ?? exception).Message}" : Refusal(socket.HttpStatusCode);
            socket.Dispose();
            throw new IOException(_lastError, exception);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _lastError = "MatDock antwortet nicht";
            socket.Dispose();
            throw new IOException(_lastError);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>What MatDock's answer before the upgrade means (its own words are English and for its log).</summary>
    internal static string Refusal(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => "MatDock kennt diesen Computer nicht (mehr) – in der Verbindung neu anmelden",
        HttpStatusCode.Forbidden => "MatDock lässt diesen Computer nicht an die Umgebung: das dürfen nur Administratoren von MatDock",
        HttpStatusCode.NotFound => "MatDock kennt diese Umgebung nicht (mehr) – oder dieser MatDock ist zu alt für ThixDock",
        HttpStatusCode.Conflict => "die Umgebung ist in MatDock ausgeschaltet oder wird über einen anderen MatDock erreicht",
        _ => $"MatDock antwortet nicht wie erwartet (HTTP {(int)status})",
    };

    /// <summary>https://dock.example.com/matdock + 3 → wss://dock.example.com/matdock/api/v1/device/environments/3/docker.</summary>
    internal static Uri TunnelOf(string address, long environmentId)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var server) || server.Scheme is not ("https" or "http"))
        {
            // a record that fails the checks never reaches anything (RFC 6761: "invalid" never resolves)
            server = new Uri("https://invalid/");
        }

        var tunnel = new UriBuilder(server)
        {
            Scheme = server.Scheme == "https" ? "wss" : "ws",
            Path = $"{server.AbsolutePath.TrimEnd('/')}/api/v1/device/environments/{environmentId}/docker",
            Query = "",
            Fragment = "",
        };
        return tunnel.Uri;
    }
}

/// <summary>
/// The bytes of a WebSocket as a stream: a write is one binary message, a read takes what the messages bring (their borders mean nothing). A read
/// of nothing waits for data without taking it (the HTTP handler asks that way). <see cref="CloseWrite"/> sends the close: the other side ends the
/// input of dial-stdio and still sends the rest. The close of the other side is the end of the stream; its reason, when it is no normal end, goes
/// to <c>onError</c>. Disposing never waits: the close goes out in the background, then the socket goes.
/// </summary>
internal sealed class WebSocketTunnelStream(WebSocket socket, Action<string> onError) : Stream, IHalfClosable
{
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(2);

    private readonly byte[] _buffer = new byte[16 * 1024];
    private int _offset;
    private int _count;
    private bool _ended;
    private int _closeSent;
    private int _disposed;

    /// <summary>The end of the socket after <see cref="Stream.Dispose()"/> (tests); done before.</summary>
    internal Task Teardown { get; private set; } = Task.CompletedTask;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_count == 0 && !_ended)
        {
            if (!buffer.IsEmpty)
            {
                return await ReceiveAsync(buffer, cancellationToken);
            }

            // a read of nothing: wait until data is there and keep it for the next read
            _offset = 0;
            _count = await ReceiveAsync(_buffer, cancellationToken);
            return 0;
        }

        var taken = Math.Min(buffer.Length, _count);
        _buffer.AsMemory(_offset, taken).CopyTo(buffer);
        _offset += taken;
        _count -= taken;
        return taken;
    }

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return;
        }

        try
        {
            await socket.SendAsync(buffer, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            throw new IOException($"MatDock hat die Verbindung beendet: {exception.Message}", exception);
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>Ends what this side sends (the close of the WebSocket); what the other side still sends can be read to its end.</summary>
    public void CloseWrite()
    {
        if (Interlocked.Exchange(ref _closeSent, 1) == 0)
        {
            _ = SendCloseAsync();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            // never wait here: Dispose runs on the UI thread (closing a terminal) and inside cancellations (switching a tab)
            var sendClose = Interlocked.Exchange(ref _closeSent, 1) == 0;
            Teardown = Task.Run(async () =>
            {
                if (sendClose)
                {
                    await SendCloseAsync();
                }

                socket.Dispose();
            });
        }

        base.Dispose(disposing);
    }

    /// <summary>The bytes of the next message that has some; 0 when the other side closed (its reason, if it is no normal end, is reported).</summary>
    private async ValueTask<int> ReceiveAsync(Memory<byte> target, CancellationToken cancellationToken)
    {
        while (true)
        {
            ValueWebSocketReceiveResult result;
            try
            {
                result = await socket.ReceiveAsync(target, cancellationToken);
            }
            catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or InvalidOperationException)
            {
                throw new IOException($"MatDock hat die Verbindung beendet: {exception.Message}", exception);
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                _ended = true;
                if (socket.CloseStatus is { } status && status != WebSocketCloseStatus.NormalClosure && !string.IsNullOrWhiteSpace(socket.CloseStatusDescription))
                {
                    onError($"MatDock: {socket.CloseStatusDescription.Trim()}");
                }

                return 0;
            }

            if (result.Count > 0)
            {
                return result.Count;
            }
        }
    }

    /// <summary>The close frame, at most <see cref="CloseWait"/> long; a socket that is gone already needs none.</summary>
    private async Task SendCloseAsync()
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(CloseWait);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // the other side is gone already
        }
    }
}
