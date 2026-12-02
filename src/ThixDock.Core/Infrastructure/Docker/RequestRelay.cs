using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ThixDock.Core.Infrastructure.Docker;

/// <summary>
/// The way from the docker program to the engine through the pipe bridge: the bytes go on as they come, request by request (several on one
/// connection), and exactly one kind of request is read: "POST /containers/create" (with or without /v1.xx) gets its body changed by the given
/// function (the drive paths of its binds) and a new Content-Length. Everything else stays byte for byte; after a request that switches the
/// connection to a stream of its own (attach, exec, session, grpc, any Upgrade) and on any doubt about what comes (no HTTP, an unknown framing, a
/// head or body that is too big) the rest of the connection is copied as it is.
/// </summary>
internal sealed partial class RequestRelay
{
    private const int MaxHeadLength = 64 * 1024;
    private const int MaxLineLength = 4096;
    private const int MaxBodyLength = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions WriteOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Stream _from;
    private readonly Stream _to;
    private readonly Func<JsonNode?, bool> _changeCreateBody;
    private byte[] _buffer = new byte[32768];
    private int _start;
    private int _end;
    private bool _ended;

    private RequestRelay(Stream from, Stream to, Func<JsonNode?, bool> changeCreateBody)
    {
        _from = from;
        _to = to;
        _changeCreateBody = changeCreateBody;
    }

    private enum Framing
    {
        None,
        Length,
        Chunked,
    }

    private int Buffered => _end - _start;

    /// <summary>
    /// Relays until the end of <paramref name="from"/>: true when it ended (a read of nothing), false when a side broke or it was stopped – like a
    /// plain copy. <paramref name="changeCreateBody"/> changes the JSON of a create request and says whether it changed it.
    /// </summary>
    public static async Task<bool> RelayAsync(Stream from, Stream to, Func<JsonNode?, bool> changeCreateBody, CancellationToken cancellationToken)
    {
        var relay = new RequestRelay(from, to, changeCreateBody);
        try
        {
            return await relay.RunAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }

    private async Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var headLength = await ReadHeadAsync(cancellationToken);
            if (headLength == 0)
            {
                return true;
            }

            var request = headLength > 0 ? Request.Parse(_buffer.AsSpan(_start, headLength)) : null;
            if (request is null)
            {
                return await CopyRestAsync(cancellationToken);
            }

            var relayed = request.IsCreate
                ? await RelayCreateAsync(request, headLength, cancellationToken)
                : await ForwardAsync(headLength, cancellationToken) && await ForwardBodyAsync(request, cancellationToken);
            if (!relayed || request.SwitchesProtocol)
            {
                return await CopyRestAsync(cancellationToken);
            }
        }
    }

    // ---- The head --------------------------------------------------------------------------------------------------------------

    /// <summary>The length of the next request's head (up to its empty line); 0 at the end of the input; -1 when what comes is no request.</summary>
    private async Task<int> ReadHeadAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var pending = _buffer.AsSpan(_start, Buffered);
            if (!MayBeRequestLine(pending))
            {
                return -1;
            }

            var length = HeadLength(pending);
            if (length > 0)
            {
                return length;
            }

            if (pending.Length >= MaxHeadLength)
            {
                return -1;
            }

            if (!await FillAsync(cancellationToken))
            {
                return Buffered == 0 ? 0 : -1;
            }
        }
    }

    /// <summary>
    /// "POST /…" as far as it came: a method in capitals, a space and a path. Anything else (the bytes of a terminal after attach) goes on at once
    /// instead of waiting for a head that never comes.
    /// </summary>
    private static bool MayBeRequestLine(ReadOnlySpan<byte> pending)
    {
        var index = 0;
        while (index < pending.Length && pending[index] is >= (byte)'A' and <= (byte)'Z')
        {
            index++;
        }

        if (index == pending.Length)
        {
            return index <= 16;
        }

        if (index == 0 || index > 16 || pending[index] != (byte)' ')
        {
            return false;
        }

        return index + 1 == pending.Length || pending[index + 1] == (byte)'/';
    }

    /// <summary>The length up to and with the empty line that ends a head (LF LF or LF CR LF); 0 when it has not come yet.</summary>
    private static int HeadLength(ReadOnlySpan<byte> pending)
    {
        for (var index = 0; index < pending.Length; index++)
        {
            if (pending[index] != (byte)'\n')
            {
                continue;
            }

            if (index + 1 < pending.Length && pending[index + 1] == (byte)'\n')
            {
                return index + 2;
            }

            if (index + 2 < pending.Length && pending[index + 1] == (byte)'\r' && pending[index + 2] == (byte)'\n')
            {
                return index + 3;
            }
        }

        return 0;
    }

    // ---- Bodies ----------------------------------------------------------------------------------------------------------------

    /// <summary>A create request: its body is read whole, changed when it has drive paths, and goes on with its new length; else byte for byte.</summary>
    private async Task<bool> RelayCreateAsync(Request request, int headLength, CancellationToken cancellationToken)
    {
        if (request.Framing == Framing.None || (request.Framing == Framing.Length && request.ContentLength > MaxBodyLength))
        {
            return await ForwardAsync(headLength, cancellationToken) && await ForwardBodyAsync(request, cancellationToken);
        }

        byte[]? body;
        int rawLength;
        if (request.Framing == Framing.Length)
        {
            rawLength = (int)request.ContentLength;
            if (!await EnsureBufferedAsync(headLength + rawLength, cancellationToken))
            {
                return false;
            }

            body = _buffer.AsSpan(_start + headLength, rawLength).ToArray();
        }
        else
        {
            (body, rawLength) = await ReadChunkedAsync(headLength, cancellationToken);
            if (rawLength < 0)
            {
                return false;
            }
        }

        var changed = body is null ? null : ChangedBody(body);
        if (changed is null)
        {
            return await ForwardAsync(headLength + rawLength, cancellationToken);
        }

        await WriteAsync(request.WithContentLength(changed.Length), cancellationToken);
        await WriteAsync(changed, cancellationToken);
        _start += headLength + rawLength;
        return true;
    }

    /// <summary>
    /// The new JSON when the function changed it; null when it is no JSON or stays as it is. A JsonObject reads its properties only when asked:
    /// a key that comes twice throws then (ArgumentException) – any such doubt leaves the body as it came.
    /// </summary>
    private byte[]? ChangedBody(byte[] body)
    {
        try
        {
            var json = JsonNode.Parse(body);
            return _changeCreateBody(json) ? Encoding.UTF8.GetBytes(json!.ToJsonString(WriteOptions)) : null;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// A chunked body after the head, decoded – without taking it from the buffer. The body is null when it has trailers (it then goes on as it
    /// is); the length of the raw bytes is -1 when the chunks are broken, too big, or the input ended.
    /// </summary>
    private async Task<(byte[]? Body, int RawLength)> ReadChunkedAsync(int headLength, CancellationToken cancellationToken)
    {
        while (true)
        {
            var (state, body, rawLength) = DecodeChunked(_buffer.AsSpan(_start + headLength, Buffered - headLength));
            switch (state)
            {
                case ChunkedState.Complete:
                    return (body, rawLength);
                case ChunkedState.Invalid:
                    return (null, -1);
            }

            if (Buffered - headLength > MaxBodyLength + MaxHeadLength || !await FillAsync(cancellationToken))
            {
                return (null, -1);
            }
        }
    }

    private enum ChunkedState
    {
        Complete,
        NeedMore,
        Invalid,
    }

    private static (ChunkedState State, byte[]? Body, int RawLength) DecodeChunked(ReadOnlySpan<byte> data)
    {
        using var body = new MemoryStream();
        var position = 0;
        while (true)
        {
            var line = LineLength(data[position..]);
            if (line == 0)
            {
                return (ChunkedState.NeedMore, null, 0);
            }

            if (line < 0 || ChunkSize(data.Slice(position, line)) is not { } size || body.Length + size > MaxBodyLength)
            {
                return (ChunkedState.Invalid, null, 0);
            }

            position += line;
            if (size == 0)
            {
                return DecodeTrailers(data, position, body);
            }

            if (data.Length - position < size)
            {
                return (ChunkedState.NeedMore, null, 0);
            }

            body.Write(data.Slice(position, (int)size));
            position += (int)size;
            var end = LineLength(data[position..]);
            if (end == 0)
            {
                return (ChunkedState.NeedMore, null, 0);
            }

            if (end < 0 || !IsEmptyLine(data.Slice(position, end)))
            {
                return (ChunkedState.Invalid, null, 0);
            }

            position += end;
        }
    }

    private static (ChunkedState State, byte[]? Body, int RawLength) DecodeTrailers(ReadOnlySpan<byte> data, int position, MemoryStream body)
    {
        var trailers = false;
        while (true)
        {
            var line = LineLength(data[position..]);
            if (line == 0)
            {
                return (ChunkedState.NeedMore, null, 0);
            }

            if (line < 0)
            {
                return (ChunkedState.Invalid, null, 0);
            }

            var empty = IsEmptyLine(data.Slice(position, line));
            position += line;
            if (empty)
            {
                return (ChunkedState.Complete, trailers ? null : body.ToArray(), position);
            }

            trailers = true;
        }
    }

    /// <summary>The body of any other request goes on byte for byte; false when its framing breaks or the input ends in it.</summary>
    private async Task<bool> ForwardBodyAsync(Request request, CancellationToken cancellationToken) => request.Framing switch
    {
        Framing.Length => await ForwardLengthAsync(request.ContentLength, cancellationToken),
        Framing.Chunked => await ForwardChunkedAsync(cancellationToken),
        _ => true,
    };

    private async Task<bool> ForwardLengthAsync(long length, CancellationToken cancellationToken)
    {
        var remaining = length;
        while (remaining > 0)
        {
            if (Buffered == 0 && !await FillAsync(cancellationToken))
            {
                return false;
            }

            var part = (int)Math.Min(remaining, Buffered);
            await ForwardAsync(part, cancellationToken);
            remaining -= part;
        }

        return true;
    }

    private async Task<bool> ForwardChunkedAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await ReadLineAsync(cancellationToken);
            if (line < 0 || ChunkSize(_buffer.AsSpan(_start, line)) is not { } size)
            {
                return false;
            }

            await ForwardAsync(line, cancellationToken);
            if (size == 0)
            {
                return await ForwardTrailersAsync(cancellationToken);
            }

            if (!await ForwardLengthAsync(size, cancellationToken))
            {
                return false;
            }

            var end = await ReadLineAsync(cancellationToken);
            if (end < 0 || !IsEmptyLine(_buffer.AsSpan(_start, end)))
            {
                return false;
            }

            await ForwardAsync(end, cancellationToken);
        }
    }

    private async Task<bool> ForwardTrailersAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await ReadLineAsync(cancellationToken);
            if (line < 0)
            {
                return false;
            }

            var empty = IsEmptyLine(_buffer.AsSpan(_start, line));
            await ForwardAsync(line, cancellationToken);
            if (empty)
            {
                return true;
            }
        }
    }

    /// <summary>The length of the next line in the buffer with its LF (reading more when needed); -1 when it is too long or the input ends.</summary>
    private async Task<int> ReadLineAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = LineLength(_buffer.AsSpan(_start, Buffered));
            if (line != 0)
            {
                return line;
            }

            if (!await FillAsync(cancellationToken))
            {
                return -1;
            }
        }
    }

    /// <summary>The length of the first line with its LF; 0 when it has not ended yet; -1 when it is longer than a line of chunks can be.</summary>
    private static int LineLength(ReadOnlySpan<byte> data)
    {
        var end = data[..Math.Min(data.Length, MaxLineLength)].IndexOf((byte)'\n');
        if (end >= 0)
        {
            return end + 1;
        }

        return data.Length >= MaxLineLength ? -1 : 0;
    }

    private static bool IsEmptyLine(ReadOnlySpan<byte> line) => line is [(byte)'\n'] or [(byte)'\r', (byte)'\n'];

    /// <summary>The size of a chunk line ("1a3;ext=1\r\n"); null when it is none.</summary>
    private static long? ChunkSize(ReadOnlySpan<byte> line)
    {
        var text = Encoding.Latin1.GetString(line).TrimEnd('\n').TrimEnd('\r');
        var extension = text.IndexOf(';', StringComparison.Ordinal);
        var hex = (extension >= 0 ? text[..extension] : text).Trim();
        return hex.Length is > 0 and <= 8 && long.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var size) ? size : null;
    }

    // ---- The buffer ----------------------------------------------------------------------------------------------------------------

    /// <summary>Reads more of the input into the buffer; false at its end.</summary>
    private async Task<bool> FillAsync(CancellationToken cancellationToken)
    {
        if (_ended)
        {
            return false;
        }

        if (_start > 0)
        {
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, Buffered);
            _end -= _start;
            _start = 0;
        }

        if (_end == _buffer.Length)
        {
            Array.Resize(ref _buffer, _buffer.Length * 2);
        }

        var read = await _from.ReadAsync(_buffer.AsMemory(_end), cancellationToken);
        if (read == 0)
        {
            _ended = true;
            return false;
        }

        _end += read;
        return true;
    }

    private async Task<bool> EnsureBufferedAsync(int length, CancellationToken cancellationToken)
    {
        while (Buffered < length)
        {
            if (!await FillAsync(cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Sends the next <paramref name="length"/> bytes of the buffer as they are.</summary>
    private async Task<bool> ForwardAsync(int length, CancellationToken cancellationToken)
    {
        await WriteAsync(_buffer.AsMemory(_start, length), cancellationToken);
        _start += length;
        return true;
    }

    private async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        await _to.WriteAsync(bytes, cancellationToken);
        await _to.FlushAsync(cancellationToken);
    }

    /// <summary>What is in the buffer and everything after it goes on as it is.</summary>
    private async Task<bool> CopyRestAsync(CancellationToken cancellationToken)
    {
        if (Buffered > 0)
        {
            await ForwardAsync(Buffered, cancellationToken);
        }

        if (_ended)
        {
            return true;
        }

        var buffer = new byte[32768];
        int read;
        while ((read = await _from.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return true;
    }

    // ---- A request's head --------------------------------------------------------------------------------------------------------

    [GeneratedRegex(@"^(/v[0-9]+(\.[0-9]+)*)?/containers/create$")]
    private static partial Regex CreatePath();

    /// <summary>The requests after which the connection carries a stream of its own (docker attach, exec, build sessions).</summary>
    [GeneratedRegex(@"^(/v[0-9]+(\.[0-9]+)*)?/(containers/[^/]+/attach(/ws)?|exec/[^/]+/start|session|grpc)$")]
    private static partial Regex HijackPath();

    private sealed class Request
    {
        private Request(List<string> lines, Framing framing, long contentLength, bool isCreate, bool switchesProtocol)
        {
            Lines = lines;
            Framing = framing;
            ContentLength = contentLength;
            IsCreate = isCreate;
            SwitchesProtocol = switchesProtocol;
        }

        /// <summary>The request line and the header lines, without line ends.</summary>
        public List<string> Lines { get; }

        public Framing Framing { get; }

        public long ContentLength { get; }

        /// <summary>"POST /containers/create" with a plain body: the one request whose body is read.</summary>
        public bool IsCreate { get; }

        public bool SwitchesProtocol { get; }

        /// <summary>The head; null when anything in it is doubtful (then the rest of the connection is copied as it is).</summary>
        public static Request? Parse(ReadOnlySpan<byte> head)
        {
            var lines = Encoding.Latin1.GetString(head).Split('\n').Select(line => line.TrimEnd('\r')).ToList();
            while (lines.Count > 0 && lines[^1].Length == 0)
            {
                lines.RemoveAt(lines.Count - 1);
            }

            var requestLine = lines.Count > 0 ? lines[0].Split(' ') : [];
            if (requestLine.Length != 3 || !requestLine[1].StartsWith('/') || !requestLine[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            {
                return null;
            }

            var headers = new List<(string Name, string Value)>();
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':', StringComparison.Ordinal);
                if (colon <= 0 || line[..colon].Any(char.IsWhiteSpace))
                {
                    return null; // also a folded line (" more")
                }

                headers.Add((line[..colon], line[(colon + 1)..].Trim()));
            }

            var transferEncodings = Values(headers, "Transfer-Encoding");
            var lengths = Values(headers, "Content-Length").Distinct(StringComparer.Ordinal).ToList();
            Framing framing;
            long contentLength = 0;
            if (transferEncodings.Count > 0)
            {
                if (transferEncodings.Count != 1 || !transferEncodings[0].Equals("chunked", StringComparison.OrdinalIgnoreCase) || lengths.Count > 0)
                {
                    return null;
                }

                framing = Framing.Chunked;
            }
            else if (lengths.Count > 0)
            {
                if (lengths.Count != 1 || !long.TryParse(lengths[0], NumberStyles.None, CultureInfo.InvariantCulture, out contentLength))
                {
                    return null;
                }

                framing = contentLength > 0 ? Framing.Length : Framing.None;
            }
            else
            {
                framing = Framing.None;
            }

            var path = requestLine[1].Split('?')[0];
            var upgrade = Values(headers, "Upgrade").Count > 0
                          || Values(headers, "Connection").Any(value => value.Split(',').Any(token => token.Trim().Equals("upgrade", StringComparison.OrdinalIgnoreCase)));
            var switchesProtocol = upgrade || HijackPath().IsMatch(path);
            var isCreate = requestLine[0] == "POST" && CreatePath().IsMatch(path) && !switchesProtocol
                           && Values(headers, "Expect").Count == 0
                           && Values(headers, "Content-Encoding").All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase));
            return new Request(lines, framing, contentLength, isCreate, switchesProtocol);
        }

        /// <summary>The head with a body of <paramref name="length"/> bytes: Content-Length instead of chunks.</summary>
        public byte[] WithContentLength(int length)
        {
            var text = new StringBuilder();
            text.Append(Lines[0]).Append("\r\n");
            foreach (var line in Lines.Skip(1))
            {
                var name = line[..line.IndexOf(':', StringComparison.Ordinal)];
                if (!name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && !name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    text.Append(line).Append("\r\n");
                }
            }

            text.Append("Content-Length: ").Append(length.ToString(CultureInfo.InvariantCulture)).Append("\r\n\r\n");
            return Encoding.Latin1.GetBytes(text.ToString());
        }

        private static List<string> Values(List<(string Name, string Value)> headers, string name) =>
            headers.Where(header => header.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(header => header.Value).ToList();
    }
}
