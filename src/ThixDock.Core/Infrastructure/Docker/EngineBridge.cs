using System.IO.Pipes;
using System.Runtime.Versioning;

namespace ThixDock.Core.Infrastructure.Docker;

/// <summary>
/// Windows: serves the ThixDock engine on the named pipe the docker program looks for (\\.\pipe\docker_engine) – so "docker ps" in any terminal
/// talks to it, like with Docker Desktop. Every connection to the pipe gets its own connection to the engine (WSL, docker system dial-stdio), and
/// the bytes go both ways until one side closes. When the client only ends its input (piped stdin of "docker exec -i"), the engine's input ends
/// too and its answer still goes back to the client. Only while the pipe is free (Docker Desktop not running) and the setting is on.
/// Like Docker Desktop, "docker run -v C:\src:/app" and the binds of compose work: the one request "POST /containers/create" gets the drive paths
/// of its binds as WSL sees them (C:\src → /mnt/c/src, <see cref="RequestRelay"/>, <see cref="WslPaths"/>); every other byte goes on as it is.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class EngineBridge : IDisposable
{
    private readonly string _pipeName;
    private readonly Func<CancellationToken, Task<Stream>> _connect;
    private readonly CancellationTokenSource _stop = new();

    private EngineBridge(string pipeName, Func<CancellationToken, Task<Stream>> connect)
    {
        _pipeName = pipeName;
        _connect = connect;
    }

    public string PipeName => _pipeName;

    /// <summary>Starts serving; null when the pipe exists already (another engine has it).</summary>
    public static EngineBridge? TryStart(string pipeName, Func<CancellationToken, Task<Stream>> connect)
    {
        if (File.Exists($@"\\.\pipe\{pipeName}"))
        {
            return null;
        }

        var bridge = new EngineBridge(pipeName, connect);
        _ = Task.Run(bridge.AcceptAsync);
        Log.Info($"Engine bridge serves \\\\.\\pipe\\{pipeName}");
        return bridge;
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            // message mode, like dockerd's own pipe: only then can the docker program end its input on its own (a message of zero bytes)
            var server = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Message, PipeOptions.Asynchronous);
            try
            {
                await server.WaitForConnectionAsync(_stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
            {
                await server.DisposeAsync();
                if (exception is IOException)
                {
                    Log.Warning($"Engine bridge: {exception.Message}");
                    await Task.Delay(1000);
                    continue;
                }

                return;
            }

            _ = Task.Run(() => PumpAsync(server));
        }
    }

    private async Task PumpAsync(NamedPipeServerStream client)
    {
        await using (client)
        {
            Stream engine;
            try
            {
                engine = await _connect(_stop.Token);
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException)
            {
                Log.Warning($"Engine bridge: no connection to the engine ({exception.Message})");
                return;
            }

            await using (engine)
            {
                using var done = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                var up = RequestRelay.RelayAsync(client, engine, WslPaths.TranslateCreateBody, done.Token);
                var down = CopyAsync(engine, client, done.Token);
                if (await Task.WhenAny(up, down) == up && await up && client.IsConnected)
                {
                    // the client only ended its input (docker exec -i < file): the engine learns it, and its answer still comes back until it
                    // ends – or until the client hangs up
                    (engine as IHalfClosable)?.CloseWrite();
                    await Task.WhenAny(down, WaitForHangUpAsync(client, done.Token));
                }

                await done.CancelAsync();
            }
        }
    }

    /// <summary>Copies until the end of <paramref name="from"/>: true when it ended (a read of nothing), false when a side broke or it was stopped.</summary>
    private static async Task<bool> CopyAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        var buffer = new byte[32768];
        try
        {
            int read;
            while ((read = await from.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                await to.FlushAsync(cancellationToken);
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>Returns when the client closes the pipe (after its input ended nothing more comes from it).</summary>
    private static async Task WaitForHangUpAsync(NamedPipeServerStream client, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        try
        {
            while (client.IsConnected)
            {
                // what still comes is dropped: the engine's input has ended
                _ = await client.ReadAsync(buffer, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
