using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ThixDock.Core.Models;

namespace ThixDock.Core.Infrastructure.Docker;

/// <summary>The engine answered with an error (its own message, in English).</summary>
public sealed class DockerApiException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;

    public bool IsNotFound => Status == HttpStatusCode.NotFound;

    public bool IsConflict => Status == HttpStatusCode.Conflict;
}

/// <summary>
/// The Docker Engine API (the same calls the docker program makes) over one transport. Plain HTTP/1.1 and JSON; the paths carry no version, so
/// the engine answers in its own (every engine since Docker 20 understands these calls; where an option came later – "all" of volume prune, API
/// 1.42 – the client asks the engine's API version first and leaves it out for an older one). Only the business layer uses this class.
/// The client owns its transport and disposes it (a TLS transport removes the stored client key). Split into parts: this file (the plumbing,
/// the system), Containers, Images, Resources (volumes, networks).
/// </summary>
internal sealed partial class DockerClient : IDisposable
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    private readonly IDockerTransport _transport;
    private readonly HttpClient _http;
    private readonly TimeSpan _callTimeout;
    private volatile string? _apiVersion;

    /// <param name="callTimeout">How long an ordinary call may take, its answer read to the end (tests; otherwise <see cref="CallTimeout"/>).</param>
    public DockerClient(IDockerTransport transport, TimeSpan? callTimeout = null)
    {
        _transport = transport;
        _callTimeout = callTimeout ?? CallTimeout;
        _http = new HttpClient(transport.CreateHandler(), disposeHandler: true)
        {
            BaseAddress = transport.BaseAddress,
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ThixDock", "1.0"));
    }

    /// <summary>What the process of an SSH or WSL connection said last (the reason it failed), or null.</summary>
    public string? TransportError => _transport.LastError;

    public void Dispose()
    {
        _http.Dispose();
        _transport.Dispose();
    }

    // ---- System --------------------------------------------------------------------------------------------------

    /// <summary>True when the engine answers "OK".</summary>
    public async Task<bool> PingAsync(CancellationToken cancellationToken)
    {
        using var timeout = Timed(cancellationToken, TimeSpan.FromSeconds(8));
        using var response = await _http.GetAsync("_ping", timeout.Token);
        return response.IsSuccessStatusCode;
    }

    /// <summary>docker info + docker version.</summary>
    public async Task<EngineInfo> GetInfoAsync(CancellationToken cancellationToken)
    {
        using var info = await GetJsonAsync("info", cancellationToken);
        using var version = await GetJsonAsync("version", cancellationToken);
        var i = info.RootElement;
        var v = version.RootElement;
        _apiVersion = v.Str("ApiVersion");
        return new EngineInfo
        {
            Name = i.Str("Name"),
            ServerVersion = v.Str("Version") is { Length: > 0 } serverVersion ? serverVersion : i.Str("ServerVersion"),
            ApiVersion = v.Str("ApiVersion"),
            OperatingSystem = i.Str("OperatingSystem"),
            OsType = i.Str("OSType"),
            Architecture = i.Str("Architecture"),
            KernelVersion = i.Str("KernelVersion"),
            Cpus = i.Int("NCPU"),
            Memory = i.Long("MemTotal"),
            StorageDriver = i.Str("Driver"),
            Containers = i.Int("Containers"),
            ContainersRunning = i.Int("ContainersRunning"),
            ContainersPaused = i.Int("ContainersPaused"),
            ContainersStopped = i.Int("ContainersStopped"),
            Images = i.Int("Images"),
            DockerRootDir = i.Str("DockerRootDir"),
        };
    }

    /// <summary>docker system df: what images, containers, volumes and the build cache take, and what of it nobody uses.</summary>
    public async Task<DiskUsage> GetDiskUsageAsync(CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync("system/df", cancellationToken, TimeSpan.FromMinutes(2));
        var root = document.RootElement;
        long images = 0, imagesFree = 0, containers = 0, containersFree = 0, volumes = 0, volumesFree = 0, cache = 0, cacheFree = 0;
        foreach (var image in root.Arr("Images"))
        {
            var size = image.Long("Size") - Math.Max(0, image.Long("SharedSize"));
            images += size;
            if (image.Long("Containers") == 0)
            {
                imagesFree += size;
            }
        }

        // the shared layers count once
        images = Math.Max(images, root.Long("LayersSize"));
        foreach (var container in root.Arr("Containers"))
        {
            var size = container.Long("SizeRw");
            containers += size;
            if (container.Str("State") != "running")
            {
                containersFree += size;
            }
        }

        var volumeSizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var volume in root.Arr("Volumes"))
        {
            var usage = volume.Obj("UsageData");
            var size = Math.Max(0, usage.Long("Size"));
            volumes += size;
            volumeSizes[volume.Str("Name")] = size;
            if (usage.Long("RefCount") == 0)
            {
                volumesFree += size;
            }
        }

        foreach (var record in root.Arr("BuildCache"))
        {
            cache += record.Long("Size");
            if (!record.Bool("InUse") && !record.Bool("Shared"))
            {
                cacheFree += record.Long("Size");
            }
        }

        return new DiskUsage
        {
            Images = images,
            ImagesReclaimable = Math.Min(imagesFree, images),
            Containers = containers,
            ContainersReclaimable = containersFree,
            Volumes = volumes,
            VolumesReclaimable = volumesFree,
            BuildCache = cache,
            BuildCacheReclaimable = cacheFree,
            VolumeSizes = volumeSizes,
        };
    }

    /// <summary>docker builder prune: the unused build cache.</summary>
    public async Task<PruneResult> PruneBuildCacheAsync(CancellationToken cancellationToken)
    {
        using var document = await SendJsonAsync(HttpMethod.Post, "build/prune", null, cancellationToken, TimeSpan.FromMinutes(10));
        return new PruneResult(document.RootElement.Arr("CachesDeleted").Count(), document.RootElement.Long("SpaceReclaimed"));
    }

    /// <summary>docker events: calls <paramref name="onEvent"/> for every event until <paramref name="cancellationToken"/> ends it or the connection breaks.</summary>
    public async Task WatchEventsAsync(Action<EngineEvent> onEvent, CancellationToken cancellationToken)
    {
        var filters = Uri.EscapeDataString("""{"type":["container","image","volume","network"]}""");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"events?filters={filters}");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await foreach (var element in JsonObjectsAsync(stream, cancellationToken))
        {
            var actor = element.Obj("Actor");
            var attributes = actor.Map("Attributes");
            var nanos = element.Long("timeNano");
            onEvent(new EngineEvent(
                element.Str("Type"),
                element.Str("Action") is { Length: > 0 } action ? action : element.Str("status"),
                actor.Str("ID") is { Length: > 0 } id ? id : element.Str("id"),
                attributes.GetValueOrDefault("name", ""),
                nanos > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(nanos / 1_000_000) : element.UnixTime("time"),
                attributes));
        }
    }

    /// <summary>docker login: the engine asks the registry whether the account is valid (nothing is stored there).</summary>
    public async Task<string> CheckAuthAsync(string server, string userName, string password, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["username"] = userName, ["password"] = password, ["serveraddress"] = server };
        using var document = await SendJsonAsync(HttpMethod.Post, "auth", body, cancellationToken);
        return document.RootElement.Str("Status");
    }

    // ---- Plumbing --------------------------------------------------------------------------------------------------

    private CancellationTokenSource Timed(CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(timeout ?? _callTimeout);
        return source;
    }

    private async Task<JsonDocument> GetJsonAsync(string path, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        using var timed = Timed(cancellationToken, timeout);
        using var response = await _http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, timed.Token);
        await EnsureSuccessAsync(response, timed.Token);
        await using var stream = await response.Content.ReadAsStreamAsync(timed.Token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: timed.Token);
    }

    /// <summary>The raw JSON of an answer (the "Inspect" tabs), indented.</summary>
    private static string Indented(JsonElement element) => JsonSerializer.Serialize(element, IndentedJson);

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Sends a request; the answer as JSON (an empty answer: an empty object).</summary>
    private async Task<JsonDocument> SendJsonAsync(HttpMethod method, string path, JsonNode? body, CancellationToken cancellationToken, TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var timed = Timed(cancellationToken, timeout);
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timed.Token);
        await EnsureSuccessAsync(response, timed.Token);
        var text = await response.Content.ReadAsStringAsync(timed.Token);
        return JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
    }

    /// <summary>A call that answers nothing worth reading (204/304: done or nothing to do).</summary>
    private async Task SendAsync(HttpMethod method, string path, CancellationToken cancellationToken, TimeSpan? timeout = null, JsonNode? body = null)
    {
        using var timed = Timed(cancellationToken, timeout);
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var response = await _http.SendAsync(request, timed.Token);
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            return;
        }

        await EnsureSuccessAsync(response, timed.Token);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.SwitchingProtocols)
        {
            return;
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        var message = text;
        try
        {
            using var document = JsonDocument.Parse(text);
            message = document.RootElement.Str("message");
        }
        catch (JsonException)
        {
        }

        throw new DockerApiException(response.StatusCode, string.IsNullOrWhiteSpace(message) ? $"{(int)response.StatusCode} {response.ReasonPhrase}" : message.Trim());
    }

    /// <summary>The JSON objects of a stream that sends one after another (events, stats, pull progress), each as it comes.</summary>
    private static async IAsyncEnumerable<JsonElement> JsonObjectsAsync(Stream stream, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var pending = new StringBuilder();
        var buffer = new char[8192];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
            {
                yield break;
            }

            pending.Append(buffer, 0, read);
            foreach (var json in TakeObjects(pending))
            {
                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(json);
                }
                catch (JsonException)
                {
                    continue;
                }

                using (document)
                {
                    yield return document.RootElement.Clone();
                }
            }
        }
    }

    /// <summary>Cuts the complete top-level JSON objects off the front of <paramref name="pending"/> (by braces outside strings).</summary>
    internal static List<string> TakeObjects(StringBuilder pending)
    {
        var objects = new List<string>();
        var depth = 0;
        var inString = false;
        var escaped = false;
        var start = -1;
        var consumed = 0;
        for (var index = 0; index < pending.Length; index++)
        {
            var c = pending[index];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    if (depth == 0)
                    {
                        start = index;
                    }

                    depth++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0 && start >= 0)
                    {
                        objects.Add(pending.ToString(start, index - start + 1));
                        consumed = index + 1;
                        start = -1;
                    }

                    break;
            }
        }

        pending.Remove(0, depth == 0 ? pending.Length : consumed);
        return objects;
    }

    /// <summary>
    /// A request that takes the connection over (the terminal of a container): the request is written by hand on a connection of its own, the
    /// answer's head is read up to the empty line, and from then on the stream carries the bytes of the process both ways.
    /// </summary>
    private async Task<Stream> HijackAsync(string path, JsonNode body, CancellationToken cancellationToken)
    {
        var stream = await _transport.ConnectAsync(cancellationToken);
        try
        {
            var json = Encoding.UTF8.GetBytes(body.ToJsonString());
            var host = _transport.BaseAddress.Authority;
            var head = Encoding.ASCII.GetBytes(
                $"POST /{path} HTTP/1.1\r\nHost: {host}\r\nUser-Agent: ThixDock/1.0\r\nContent-Type: application/json\r\nConnection: Upgrade\r\nUpgrade: tcp\r\nContent-Length: {json.Length}\r\n\r\n");
            await stream.WriteAsync(head, cancellationToken);
            await stream.WriteAsync(json, cancellationToken);
            await stream.FlushAsync(cancellationToken);

            var status = await ReadLineAsync(stream, cancellationToken);
            while ((await ReadLineAsync(stream, cancellationToken)).Length > 0)
            {
            }

            var parts = status.Split(' ', 3);
            if (parts.Length < 2 || parts[1] is not ("101" or "200"))
            {
                throw new DockerApiException(HttpStatusCode.BadGateway, $"The engine refused the terminal: {status}");
            }

            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    /// <summary>One line of an HTTP head, byte by byte (nothing of the raw stream after it is read).</summary>
    private static async Task<string> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one, cancellationToken) == 0)
            {
                throw new IOException("The engine closed the connection.");
            }

            if (one[0] == '\n')
            {
                return line.ToString().TrimEnd('\r');
            }

            line.Append((char)one[0]);
            if (line.Length > 8192)
            {
                throw new IOException("The answer of the engine is not HTTP.");
            }
        }
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);
}
