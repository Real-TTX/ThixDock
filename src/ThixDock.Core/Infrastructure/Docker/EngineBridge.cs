using System.IO.Pipes;
using System.Runtime.Versioning;

namespace ThixDock.Core.Infrastructure.Docker;

/// <summary>
/// Windows: serves the ThixDock engine on the named pipe the docker program looks for (\\.\pipe\docker_engine) – so "docker ps" in any terminal
/// talks to it, like with Docker Desktop. Every connection to the pipe gets its own connection to the engine (WSL, docker system dial-stdio), and
/// the bytes go both ways until one side closes. Only while the pipe is free (Docker Desktop not running) and the setting is on.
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
            var server = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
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
                var up = CopyAsync(client, engine, done.Token);
                var down = CopyAsync(engine, client, done.Token);
                await Task.WhenAny(up, down);
                await done.CancelAsync();
            }
        }
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken cancellationToken)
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
