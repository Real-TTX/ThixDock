namespace ThixDock.Core.Infrastructure;

/// <summary>
/// A failed write to a file of this computer (a full disk, a USB stick pulled) while the data comes from the engine. It is no IOException, so
/// EngineService.UseAsync passes it on instead of taking it for an engine that does not answer; the business layer turns it into
/// "… lässt sich nicht schreiben".
/// </summary>
internal sealed class LocalWriteException(Exception inner) : Exception(inner.Message, inner);

/// <summary>
/// A stream of this computer that reports its write errors as <see cref="LocalWriteException"/> (reading from the engine's stream keeps its own
/// errors). It never closes the stream it writes to.
/// </summary>
internal sealed class LocalWriteStream(Stream inner) : Stream
{
    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) => Guard(() => inner.Write(buffer, offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        try
        {
            inner.Write(buffer);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new LocalWriteException(exception);
        }
    }

    public override void WriteByte(byte value) => Guard(() => inner.WriteByte(value));

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            await inner.WriteAsync(buffer, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new LocalWriteException(exception);
        }
    }

    public override void Flush() => Guard(inner.Flush);

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        try
        {
            await inner.FlushAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new LocalWriteException(exception);
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    private static void Guard(Action write)
    {
        try
        {
            write();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new LocalWriteException(exception);
        }
    }
}
