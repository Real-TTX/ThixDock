namespace ThixDock.Core.Models;

/// <summary>
/// A terminal in a running container (docker exec -it): the stream carries the bytes both ways; ContainerService.ResizeTerminalAsync tells the
/// size. Disposing it ends the connection.
/// </summary>
public sealed class ContainerTerminal : IAsyncDisposable
{
    internal ContainerTerminal(string execId, Stream stream, string command)
    {
        ExecId = execId;
        Stream = stream;
        Command = command;
    }

    /// <summary>The exec of the engine this terminal talks to.</summary>
    internal string ExecId { get; }

    public Stream Stream { get; }

    /// <summary>The program that runs (sh, bash …).</summary>
    public string Command { get; }

    public ValueTask DisposeAsync() => Stream.DisposeAsync();
}
