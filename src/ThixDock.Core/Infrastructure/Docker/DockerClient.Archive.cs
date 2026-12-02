using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ThixDock.Core.Models;

namespace ThixDock.Core.Infrastructure.Docker;

/// <summary>What a command run in a container without a terminal printed, and how it ended.</summary>
internal sealed record ExecOutput(int ExitCode, string Output, string Error);

/// <summary>
/// The files of a container: stat, read and write paths as tar archives (docker cp), what changed since the container was created (docker diff),
/// a command whose output is read to the end (docker exec without a terminal), and waiting for a container to end (docker wait).
/// </summary>
internal sealed partial class DockerClient
{
    /// <summary>The longest output of a command that is kept (a listing of a huge folder is cut there).</summary>
    private const int MaxExecOutput = 32 * 1024 * 1024;

    /// <summary>HEAD /containers/{id}/archive: name, size, mode and time of a path (the engine sends it base64 JSON in a header).</summary>
    public async Task<PathStat> StatPathAsync(string id, string path, CancellationToken cancellationToken)
    {
        using var timed = Timed(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Head, $"containers/{Escape(id)}/archive?path={Escape(path)}");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timed.Token);
        await EnsureSuccessAsync(response, timed.Token);
        var header = response.Headers.TryGetValues("X-Docker-Container-Path-Stat", out var values) ? values.FirstOrDefault() ?? "" : "";
        return ReadPathStat(header);
    }

    /// <summary>The header X-Docker-Container-Path-Stat: base64 of {"name","size","mode","mtime","linkTarget"} (mode is Go's os.FileMode).</summary>
    internal static PathStat ReadPathStat(string header)
    {
        if (header.Length == 0)
        {
            throw new DockerApiException(System.Net.HttpStatusCode.BadGateway, "The engine sent no stat of the path.");
        }

        using var document = JsonDocument.Parse(Convert.FromBase64String(header));
        var root = document.RootElement;
        var mode = root.Prop("mode") is { ValueKind: JsonValueKind.Number } number && number.TryGetUInt32(out var value) ? value : 0u;
        return new PathStat(
            root.Str("name"),
            root.Long("size"),
            KindOfGoMode(mode),
            (int)(mode & 0x1FF),
            root.Time("mtime"),
            root.Str("linkTarget"));
    }

    /// <summary>The type bits of Go's os.FileMode (ModeDir = 1 &lt;&lt; 31, ModeSymlink = 1 &lt;&lt; 27, device, pipe, socket …).</summary>
    private static FileKind KindOfGoMode(uint mode)
    {
        if ((mode & 0x8000_0000u) != 0)
        {
            return FileKind.Directory;
        }

        if ((mode & (1u << 27)) != 0)
        {
            return FileKind.Link;
        }

        const uint special = (1u << 26) | (1u << 25) | (1u << 24) | (1u << 21);
        return (mode & special) != 0 ? FileKind.Other : FileKind.File;
    }

    /// <summary>GET /containers/{id}/archive: the path as a tar archive (a folder with everything in it), handed to <paramref name="read"/> as it comes.</summary>
    public async Task GetArchiveAsync(string id, string path, Func<Stream, CancellationToken, Task> read, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"containers/{Escape(id)}/archive?path={Escape(path)}");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await read(stream, cancellationToken);
    }

    /// <summary>PUT /containers/{id}/archive: unpacks a tar archive into the folder <paramref name="directory"/> (a file never replaces a folder).</summary>
    public async Task PutArchiveAsync(string id, string directory, Stream tar, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"containers/{Escape(id)}/archive?path={Escape(directory)}&noOverwriteDirNonDir=true");
        request.Content = new StreamContent(tar);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");
        if (tar.CanSeek)
        {
            request.Content.Headers.ContentLength = tar.Length - tar.Position;
        }

        using var response = await _http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>docker diff: the paths changed (0), added (1) or deleted (2) since the container was created.</summary>
    public async Task<Dictionary<string, FileChange>> GetChangesAsync(string id, CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync($"containers/{Escape(id)}/changes", cancellationToken);
        var changes = new Dictionary<string, FileChange>(StringComparer.Ordinal);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return changes;
        }

        foreach (var change in document.RootElement.EnumerateArray())
        {
            changes[change.Str("Path")] = change.Int("Kind") switch
            {
                1 => FileChange.Added,
                2 => FileChange.Deleted,
                _ => FileChange.Changed,
            };
        }

        return changes;
    }

    /// <summary>
    /// docker exec without a terminal: runs <paramref name="command"/> in the running container and reads what it prints to the end (stdout and
    /// stderr come framed: 8 bytes – stream, 0, 0, 0, length). Text the engine writes unframed (an exec that cannot start) counts as stderr.
    /// </summary>
    public async Task<ExecOutput> RunExecAsync(string containerId, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timed = Timed(cancellationToken, timeout);
        var body = new JsonObject
        {
            ["AttachStdin"] = false,
            ["AttachStdout"] = true,
            ["AttachStderr"] = true,
            ["Tty"] = false,
            ["Cmd"] = new JsonArray(command.Select(part => (JsonNode)JsonValue.Create(part)!).ToArray()),
        };
        string execId;
        using (var created = await SendJsonAsync(HttpMethod.Post, $"containers/{Escape(containerId)}/exec", body, timed.Token))
        {
            execId = created.RootElement.Str("Id");
        }

        var output = new MemoryStream();
        var error = new MemoryStream();
        await using (var stream = await HijackAsync($"exec/{Escape(execId)}/start", new JsonObject { ["Detach"] = false, ["Tty"] = false }, timed.Token))
        {
            await ReadFramesAsync(stream, output, error, timed.Token);
        }

        // the stream ends a moment before the engine notes the exit code
        int? exitCode = null;
        for (var attempt = 0; attempt < 40 && exitCode is null; attempt++)
        {
            exitCode = await ExecExitCodeAsync(execId, timed.Token);
            if (exitCode is null)
            {
                await Task.Delay(50, timed.Token);
            }
        }

        return new ExecOutput(exitCode ?? -1, Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length), Encoding.UTF8.GetString(error.GetBuffer(), 0, (int)error.Length));
    }

    private static async Task ReadFramesAsync(Stream stream, MemoryStream output, MemoryStream error, CancellationToken cancellationToken)
    {
        var header = new byte[8];
        while (await ReadExactlyAsync(stream, header, cancellationToken))
        {
            if (header[0] is not (0 or 1 or 2) || header[1] != 0 || header[2] != 0 || header[3] != 0)
            {
                // no frame: plain text of the engine up to the end
                error.Write(header);
                await CopyCappedAsync(stream, error, cancellationToken);
                return;
            }

            var length = (header[4] << 24) | (header[5] << 16) | (header[6] << 8) | header[7];
            var frame = new byte[length];
            if (!await ReadExactlyAsync(stream, frame, cancellationToken))
            {
                return;
            }

            var target = header[0] == 2 ? error : output;
            if (target.Length + length <= MaxExecOutput)
            {
                target.Write(frame);
            }
        }
    }

    private static async Task CopyCappedAsync(Stream source, MemoryStream target, CancellationToken cancellationToken)
    {
        var buffer = new byte[16384];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (target.Length + read <= MaxExecOutput)
            {
                target.Write(buffer, 0, read);
            }
        }
    }

    /// <summary>docker wait: blocks until the container ends; its exit code.</summary>
    public async Task<int> WaitContainerAsync(string id, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var document = await SendJsonAsync(HttpMethod.Post, $"containers/{Escape(id)}/wait", null, cancellationToken, timeout);
        return document.RootElement.Int("StatusCode");
    }

    /// <summary>The last lines a container wrote (the reason a helper failed).</summary>
    public async Task<string> ReadLogTailAsync(string id, int lines, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        await ReadLogsAsync(id, lines, tty: false, follow: false, received =>
        {
            foreach (var line in received)
            {
                text.AppendLine(line.Text);
            }
        }, cancellationToken);
        return text.ToString().Trim();
    }
}
