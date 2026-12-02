using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ThixDock.Core.Models;

namespace ThixDock.Core.Infrastructure.Docker;

/// <summary>The calls of the images: list, inspect with history, pull, push, tag, remove, search, prune, build.</summary>
internal sealed partial class DockerClient
{
    public async Task<List<ImageInfo>> ListImagesAsync(CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync("images/json?all=false", cancellationToken);
        return document.RootElement.EnumerateArray().Select(ReadImage).ToList();
    }

    internal static ImageInfo ReadImage(JsonElement element) => new()
    {
        Id = element.Str("Id"),
        Tags = element.Strings("RepoTags").Where(tag => tag != "<none>:<none>").ToList(),
        Digests = element.Strings("RepoDigests"),
        Created = element.Prop("Created") is { ValueKind: JsonValueKind.String } ? element.Time("Created") ?? DateTimeOffset.MinValue : element.UnixTime("Created"),
        Size = element.Long("Size"),
        Containers = element.Prop("Containers") is { ValueKind: JsonValueKind.Number } ? element.Int("Containers") : -1,
        Labels = element.Map("Labels"),
    };

    public async Task<ImageDetails> InspectImageAsync(string id, CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync($"images/{Escape(id)}/json", cancellationToken);
        using var history = await GetJsonAsync($"images/{Escape(id)}/history", cancellationToken);
        var root = document.RootElement;
        var config = root.Obj("Config");
        var info = ReadImage(root) with { Created = root.Time("Created") ?? DateTimeOffset.MinValue };
        return new ImageDetails
        {
            Info = info,
            Architecture = root.Str("Architecture") + (root.Str("Variant") is { Length: > 0 } variant ? "/" + variant : ""),
            Os = root.Str("Os"),
            Author = root.Str("Author"),
            Command = config.CommandLine("Cmd"),
            Entrypoint = config.CommandLine("Entrypoint"),
            WorkingDirectory = config.Str("WorkingDir"),
            User = config.Str("User"),
            ExposedPorts = config.Keys("ExposedPorts"),
            Volumes = config.Keys("Volumes"),
            Environment = config.Strings("Env").Select(SplitVariable).ToList(),
            Layers = history.RootElement.EnumerateArray()
                .Select(layer => new ImageLayer(layer.Str("Id"), layer.UnixTime("Created"), layer.Str("CreatedBy"), layer.Long("Size"), layer.Str("Comment")))
                .ToList(),
            Json = Indented(root),
        };
    }

    /// <summary>
    /// docker pull: <paramref name="reference"/> like "nginx:1.27" or "ghcr.io/team/app@sha256:…"; <paramref name="registryAuth"/> is the X-Registry-Auth of an
    /// account (or null). The progress of every layer goes to <paramref name="progress"/>; an error of the stream is thrown.
    /// </summary>
    public async Task PullImageAsync(string reference, string? registryAuth, IProgress<PullProgress>? progress, CancellationToken cancellationToken)
    {
        var (repository, tag) = ImageInfo.SplitTag(reference);
        var path = reference.Contains('@', StringComparison.Ordinal)
            ? $"images/create?fromImage={Escape(reference)}"
            : $"images/create?fromImage={Escape(repository)}&tag={Escape(tag)}";
        await StreamProgressAsync(HttpMethod.Post, path, registryAuth, progress, cancellationToken);
    }

    /// <summary>docker push of a tag (the registry is in its name; Docker Hub without).</summary>
    public async Task PushImageAsync(string reference, string? registryAuth, IProgress<PullProgress>? progress, CancellationToken cancellationToken)
    {
        var (repository, tag) = ImageInfo.SplitTag(reference);
        await StreamProgressAsync(HttpMethod.Post, $"images/{Escape(repository)}/push?tag={Escape(tag)}", registryAuth ?? "e30=", progress, cancellationToken);
    }

    private async Task StreamProgressAsync(HttpMethod method, string path, string? registryAuth, IProgress<PullProgress>? progress, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (registryAuth is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Registry-Auth", registryAuth);
        }

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var layers = new Dictionary<string, (long Current, long Total, bool Done)>();
        var last = new PullProgress("", null, 0, 0, 0);
        await foreach (var element in JsonObjectsAsync(stream, cancellationToken))
        {
            var error = element.Str("error");
            if (error.Length > 0)
            {
                throw new DockerApiException(HttpStatusCode.BadRequest, error.Trim());
            }

            var status = element.Str("status");
            var id = element.Str("id");
            var detail = element.Obj("progressDetail");
            long current = detail.Long("current"), total = detail.Long("total");
            if (IsLayer(id, status))
            {
                var known = layers.GetValueOrDefault(id);
                var done = status is "Pull complete" or "Already exists" or "Layer already exists" or "Pushed" || status.StartsWith("Mounted from", StringComparison.Ordinal);
                layers[id] = done
                    ? (Math.Max(known.Total, known.Current), Math.Max(known.Total, known.Current), true)
                    : (total > 0 ? current : known.Current, total > 0 ? Math.Max(total, known.Total) : known.Total, false);
            }

            var sumTotal = layers.Values.Where(layer => layer.Total > 0).Sum(layer => layer.Total);
            var overall = layers.Count == 0 ? 0
                : sumTotal > 0 ? (double)layers.Values.Sum(layer => layer.Done ? Math.Max(layer.Total, 1) : layer.Current) / Math.Max(sumTotal, 1)
                : (double)layers.Values.Count(layer => layer.Done) / layers.Count;
            last = new PullProgress(status, id.Length > 0 ? id : null, current, total, Math.Clamp(overall, 0, 1));
            progress?.Report(last);
        }

        // the stream ended without an error: done, also when there was nothing to load (an image that is up to date)
        if (last.Overall < 1)
        {
            progress?.Report(last with { LayerId = null, Current = 0, Total = 0, Overall = 1 });
        }
    }

    /// <summary>
    /// A line about a layer: an id that is no digest, and not the line that names the tag ({"status":"Pulling from library/nginx","id":"latest"})
    /// or the repository of a push.
    /// </summary>
    private static bool IsLayer(string id, string status) =>
        id.Length > 0
        && !id.Contains(':', StringComparison.Ordinal)
        && !status.StartsWith("Pulling from", StringComparison.Ordinal)
        && !status.StartsWith("The push refers to", StringComparison.Ordinal);

    /// <summary>docker rmi; returns how many tags and layers went.</summary>
    public async Task<int> RemoveImageAsync(string id, bool force, CancellationToken cancellationToken)
    {
        using var timed = Timed(cancellationToken, TimeSpan.FromMinutes(2));
        using var response = await _http.DeleteAsync($"images/{Escape(id)}?force={(force ? "true" : "false")}", timed.Token);
        await EnsureSuccessAsync(response, timed.Token);
        var text = await response.Content.ReadAsStringAsync(timed.Token);
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "[]" : text);
        return document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.GetArrayLength() : 0;
    }

    public Task TagImageAsync(string id, string repository, string tag, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, $"images/{Escape(id)}/tag?repo={Escape(repository)}&tag={Escape(tag)}", cancellationToken);

    /// <summary>docker search (Docker Hub, through the engine).</summary>
    public async Task<List<HubImage>> SearchImagesAsync(string term, int limit, CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync($"images/search?term={Escape(term)}&limit={limit}", cancellationToken);
        return document.RootElement.EnumerateArray()
            .Select(item => new HubImage(item.Str("name"), item.Str("description"), item.Int("star_count"), item.Bool("is_official")))
            .ToList();
    }

    /// <summary>docker image prune; <paramref name="allUnused"/>: every image no container uses, otherwise only the untagged ones.</summary>
    public async Task<PruneResult> PruneImagesAsync(bool allUnused, CancellationToken cancellationToken)
    {
        var filters = Escape(allUnused ? """{"dangling":["false"]}""" : """{"dangling":["true"]}""");
        using var document = await SendJsonAsync(HttpMethod.Post, $"images/prune?filters={filters}", null, cancellationToken, TimeSpan.FromMinutes(10));
        return new PruneResult(document.RootElement.Arr("ImagesDeleted").Count(), document.RootElement.Long("SpaceReclaimed"));
    }

    /// <summary>
    /// docker build: <paramref name="context"/> is the build context as a tar, <paramref name="build"/> says how to build it; every line the build
    /// prints goes to <paramref name="onOutput"/>. Returns the id of the image.
    /// </summary>
    public async Task<string> BuildImageAsync(Stream context, BuildRequest build, Action<string> onOutput, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildPath(build)) { Content = new StreamContent(context) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-tar");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var imageId = "";
        await foreach (var element in JsonObjectsAsync(stream, cancellationToken))
        {
            var error = element.Str("error");
            if (error.Length > 0)
            {
                throw new DockerApiException(HttpStatusCode.BadRequest, error.Trim());
            }

            // BuildKit's progress (aux = base64 protobuf) is not decoded yet: see ImageService.Builder
            if (element.Str("id") == "moby.buildkit.trace")
            {
                continue;
            }

            if (element.Obj("aux").Str("ID") is { Length: > 0 } id)
            {
                imageId = id;
            }

            var text = element.Str("stream") is { Length: > 0 } line ? line : element.Str("status");
            foreach (var part in text.Split('\n'))
            {
                if (part.TrimEnd().Length > 0)
                {
                    onOutput(part.TrimEnd());
                }
            }
        }

        return imageId;
    }

    /// <summary>
    /// The address of a build: tag, Dockerfile, the intermediate containers removed, and only what differs from Docker's defaults – the builder
    /// (version=2 = BuildKit), the stage, the platform, build arguments and labels (JSON objects), pull and no cache.
    /// </summary>
    internal static string BuildPath(BuildRequest build)
    {
        var path = new StringBuilder($"build?t={Escape(build.Tag)}&dockerfile={Escape(build.Dockerfile)}&rm=true&forcerm=true");
        if (build.Builder == BuilderKind.BuildKit)
        {
            path.Append("&version=2");
        }

        if (build.Target.Length > 0)
        {
            path.Append("&target=").Append(Escape(build.Target));
        }

        if (build.Platform.Length > 0)
        {
            path.Append("&platform=").Append(Escape(build.Platform));
        }

        if (build.BuildArgs.Count > 0)
        {
            path.Append("&buildargs=").Append(Escape(JsonOf(build.BuildArgs)));
        }

        if (build.Labels.Count > 0)
        {
            path.Append("&labels=").Append(Escape(JsonOf(build.Labels)));
        }

        path.Append(build.Pull ? "&pull=true" : "").Append(build.NoCache ? "&nocache=true" : "");
        return path.ToString();
    }

    private static string JsonOf(IReadOnlyDictionary<string, string> pairs)
    {
        var json = new JsonObject();
        foreach (var (key, value) in pairs)
        {
            json[key] = value;
        }

        return json.ToJsonString();
    }
}
