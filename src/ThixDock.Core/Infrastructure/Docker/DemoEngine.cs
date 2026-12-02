using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace ThixDock.Core.Infrastructure.Docker;

/// <summary>
/// A Docker engine in memory: the API calls ThixDock makes, answered from a small sample world (two compose stacks "shop" and "monitoring",
/// some single containers, their images, volumes and networks). It draws the pictures (snapshots), runs the self test and the UI tests without a
/// real engine, and is "Demo" in the engine list of a development build (THIXDOCK_DEMO=1). Start, stop, create, remove, pull … change the world
/// and raise events like a real engine; the terminal is a tiny shell. Times follow <see cref="AppClock"/> (pinned in the pictures).
/// </summary>
internal sealed partial class DemoEngine : IDockerTransport
{
    private static DemoEngine _shared = new();

    private readonly object _gate = new();
    private readonly List<DemoContainer> _containers = [];
    private readonly List<DemoImage> _images = [];
    private readonly List<JsonObject> _volumes = [];
    private readonly List<JsonObject> _networks = [];
    private readonly List<Channel<string>> _eventListeners = [];
    private readonly Dictionary<string, string> _execs = [];
    private int _counter = 100;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _logReads = new(StringComparer.Ordinal);
    private int _statsRequests;
    private int _statsRunning;
    private int _mostStatsAtOnce;

    public DemoEngine()
    {
        Seed();
    }

    /// <summary>The demo engine every demo endpoint talks to.</summary>
    public static DemoEngine Shared => _shared;

    /// <summary>A fresh sample world (tests, each snapshot run).</summary>
    public static DemoEngine Restart() => _shared = new DemoEngine();

    public Uri BaseAddress { get; } = new("http://demo/");

    public string? LastError => null;

    /// <summary>When true the engine does not answer (the "unreachable" state in tests).</summary>
    public bool IsDown { get; set; }

    /// <summary>The names of the containers (tests).</summary>
    public IReadOnlyList<string> ContainerNames
    {
        get
        {
            lock (_gate)
            {
                return _containers.Select(container => container.Name).ToList();
            }
        }
    }

    /// <summary>The query of the last build (POST /build: t, dockerfile, target, platform, buildargs, labels, pull, nocache, version …), decoded (tests).</summary>
    public IReadOnlyDictionary<string, string>? LastBuild { get; private set; }

    /// <summary>While set, "wait for a container" answers only when it completes (a long copy of a helper, tests).</summary>
    public TaskCompletionSource? HoldWaitForTests { get; set; }

    public HttpMessageHandler CreateHandler() => new DemoHandler(this);

    public Task<Stream> ConnectAsync(CancellationToken cancellationToken) => Task.FromResult<Stream>(new DemoShellStream(this));

    public void Dispose()
    {
    }

    // ---- The sample world --------------------------------------------------------------------------------------------

    private static DateTimeOffset Now => AppClock.UtcNow;

    private void Seed()
    {
        AddImage("nginx:1.27-alpine", 47_900_000, days: 21, cmd: ["nginx", "-g", "daemon off;"], ports: ["80/tcp"]);
        AddImage("ghcr.io/example/shop-api:2.4.1", 212_400_000, days: 3, cmd: ["dotnet", "Shop.Api.dll"], ports: ["5000/tcp"]);
        AddImage("postgres:16-alpine", 274_600_000, days: 35, cmd: ["postgres"], ports: ["5432/tcp"], volumes: ["/var/lib/postgresql/data"]);
        AddImage("redis:7.4-alpine", 41_300_000, days: 28, cmd: ["redis-server"], ports: ["6379/tcp"], volumes: ["/data"]);
        AddImage("grafana/grafana:11.3.0", 476_200_000, days: 40, cmd: [], ports: ["3000/tcp"]);
        AddImage("prom/prometheus:v2.55.1", 295_100_000, days: 44, cmd: ["--config.file=/etc/prometheus/prometheus.yml"], ports: ["9090/tcp"]);
        AddImage("axllent/mailpit:v1.21", 34_800_000, days: 12, cmd: [], ports: ["1025/tcp", "8025/tcp"]);
        AddImage("adminer:4.8.1", 118_300_000, days: 90, cmd: ["php", "-S", "[::]:8080"], ports: ["8080/tcp"]);
        AddImage("alpine:3.21", 7_800_000, days: 60, cmd: ["/bin/sh"], ports: []);
        AddImage("node:22-alpine", 158_700_000, days: 9, cmd: ["node"], ports: []);
        AddImage("mcr.microsoft.com/dotnet/aspnet:10.0", 228_600_000, days: 14, cmd: [], ports: []);
        _images.Add(new DemoImage(NewId(), [], Now.AddDays(-5), 208_900_000, [], [], [])); // left behind by a newer shop-api

        AddNetwork("bridge", "bridge", "172.17.0.0/16", "172.17.0.1", builtIn: true);
        AddNetwork("host", "host", "", "", builtIn: true);
        AddNetwork("none", "null", "", "", builtIn: true);
        AddNetwork("shop_default", "bridge", "172.20.0.0/16", "172.20.0.1", stack: "shop");
        AddNetwork("monitoring_default", "bridge", "172.21.0.0/16", "172.21.0.1", stack: "monitoring");

        AddVolume("shop_db-data", "shop");
        AddVolume("shop_uploads", "shop");
        AddVolume("monitoring_grafana-data", "monitoring");
        AddVolume("monitoring_prometheus-data", "monitoring");
        AddVolume("mailpit-data", "");
        AddVolume("3f1b6c8a9d2e4f50718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8", "");

        AddContainer("shop-web-1", "nginx:1.27-alpine", "shop", "web", hours: 26, ports: [(8080, 80)], network: "shop_default", mounts: []);
        AddContainer("shop-api-1", "ghcr.io/example/shop-api:2.4.1", "shop", "api", hours: 26, ports: [(5000, 5000)], network: "shop_default", mounts: [("shop_uploads", "/app/uploads")],
            env: ["ASPNETCORE_ENVIRONMENT=Production", "ConnectionStrings__Shop=Host=db;Database=shop;Username=shop", "Redis__Host=cache"]);
        AddContainer("shop-db-1", "postgres:16-alpine", "shop", "db", hours: 26, ports: [], network: "shop_default", mounts: [("shop_db-data", "/var/lib/postgresql/data")],
            env: ["POSTGRES_DB=shop", "POSTGRES_USER=shop", "POSTGRES_PASSWORD=********"], health: "healthy");
        AddContainer("shop-cache-1", "redis:7.4-alpine", "shop", "cache", hours: 26, ports: [], network: "shop_default", mounts: []);
        AddContainer("monitoring-grafana-1", "grafana/grafana:11.3.0", "monitoring", "grafana", hours: 74, ports: [(3000, 3000)], network: "monitoring_default",
            mounts: [("monitoring_grafana-data", "/var/lib/grafana")]);
        AddContainer("monitoring-prometheus-1", "prom/prometheus:v2.55.1", "monitoring", "prometheus", hours: 74, ports: [(9090, 9090)], network: "monitoring_default",
            mounts: [("monitoring_prometheus-data", "/prometheus")]);
        AddContainer("mailpit", "axllent/mailpit:v1.21", "", "", hours: 5, ports: [(8025, 8025), (1025, 1025)], network: "bridge", mounts: [("mailpit-data", "/data")]);
        var adminer = AddContainer("adminer", "adminer:4.8.1", "", "", hours: 50, ports: [(8081, 8080)], network: "bridge", mounts: []);
        adminer.State = "exited";
        adminer.FinishedAt = Now.AddDays(-2).AddHours(-3);
        var job = AddContainer("nightly-report", "node:22-alpine", "", "", hours: 9, ports: [], network: "bridge", mounts: [], command: ["node", "report.js"]);
        job.State = "exited";
        job.ExitCode = 1;
        job.FinishedAt = Now.AddHours(-8);
    }

    private void AddImage(string tag, long size, int days, string[] cmd, string[] ports, string[]? volumes = null) =>
        _images.Add(new DemoImage(NewId(), [tag], Now.AddDays(-days), size, cmd, ports, volumes ?? []));

    private void AddNetwork(string name, string driver, string subnet, string gateway, bool builtIn = false, string stack = "")
    {
        var labels = new JsonObject();
        if (stack.Length > 0)
        {
            labels["com.docker.compose.project"] = stack;
            labels["com.docker.compose.network"] = "default";
        }

        _networks.Add(new JsonObject
        {
            ["Name"] = name,
            ["Id"] = NewId()[7..],
            ["Created"] = Now.AddDays(builtIn ? -120 : -30).ToString("O", CultureInfo.InvariantCulture),
            ["Scope"] = "local",
            ["Driver"] = driver,
            ["EnableIPv6"] = false,
            ["Internal"] = false,
            ["Attachable"] = false,
            ["IPAM"] = new JsonObject { ["Driver"] = "default", ["Config"] = subnet.Length > 0 ? new JsonArray(new JsonObject { ["Subnet"] = subnet, ["Gateway"] = gateway }) : new JsonArray() },
            ["Options"] = new JsonObject(),
            ["Labels"] = labels,
        });
    }

    private void AddVolume(string name, string stack)
    {
        var labels = new JsonObject();
        if (stack.Length > 0)
        {
            labels["com.docker.compose.project"] = stack;
            labels["com.docker.compose.volume"] = name[(stack.Length + 1)..];
        }

        _volumes.Add(new JsonObject
        {
            ["Name"] = name,
            ["Driver"] = "local",
            ["Mountpoint"] = $"/var/lib/docker/volumes/{name}/_data",
            ["CreatedAt"] = Now.AddDays(-30).ToString("O", CultureInfo.InvariantCulture),
            ["Scope"] = "local",
            ["Labels"] = labels,
            ["Options"] = new JsonObject(),
        });
    }

    private DemoContainer AddContainer(string name, string image, string stack, string service, int hours, (int Host, int Container)[] ports, string network,
        (string Volume, string Target)[] mounts, string[]? env = null, string health = "", string[]? command = null)
    {
        var labels = new Dictionary<string, string>();
        if (stack.Length > 0)
        {
            labels["com.docker.compose.project"] = stack;
            labels["com.docker.compose.service"] = service;
            labels["com.docker.compose.container-number"] = "1";
        }

        var imageId = _images.FirstOrDefault(candidate => candidate.Tags.Contains(image))?.Id ?? NewId();
        var container = new DemoContainer
        {
            Id = NewId()[7..],
            Name = name,
            Image = image,
            ImageId = imageId,
            Created = Now.AddHours(-hours - 1),
            StartedAt = Now.AddHours(-hours),
            State = "running",
            Ports = ports.Select(port => (port.Host, port.Container, "tcp")).ToList(),
            Labels = labels,
            Env = ["PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin", .. env ?? []],
            Mounts = mounts.Select(mount => (mount.Volume, mount.Target)).ToList(),
            Network = network,
            Health = health,
            Command = command ?? _images.FirstOrDefault(candidate => candidate.Tags.Contains(image))?.Cmd ?? [],
            Restart = stack.Length > 0 ? "unless-stopped" : "no",
        };
        _containers.Add(container);
        return container;
    }

    private string NewId()
    {
        _counter++;
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"thixdock-demo-{_counter}"));
        return "sha256:" + Convert.ToHexStringLower(bytes);
    }

    // ---- The API --------------------------------------------------------------------------------------------------

    private sealed class DemoHandler(DemoEngine engine) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (engine.IsDown)
            {
                throw new HttpRequestException("The demo engine is down.");
            }

            if (request.Method == HttpMethod.Put)
            {
                var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
                return engine.HandlePut(request.RequestUri!, bytes);
            }

            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return await engine.HandleAsync(request.Method, request.RequestUri!, body, cancellationToken);
        }
    }

    private static HttpResponseMessage Json(JsonNode node, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Empty(HttpStatusCode status = HttpStatusCode.NoContent) => new(status) { Content = new StringContent("") };

    private static HttpResponseMessage Error(HttpStatusCode status, string message) => Json(new JsonObject { ["message"] = message }, status);

    private static HttpResponseMessage StreamOf(Stream stream, string type = "application/json")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
        return response;
    }

    private async Task<HttpResponseMessage> HandleAsync(HttpMethod method, Uri uri, string body, CancellationToken cancellationToken)
    {
        var path = uri.AbsolutePath.Trim('/');
        if (path.StartsWith('v') && path.IndexOf('/', StringComparison.Ordinal) is > 1 and var slash && char.IsDigit(path[1]))
        {
            path = path[(slash + 1)..];
        }

        var parts = path.Split('/').Select(Uri.UnescapeDataString).ToArray();
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var get = method == HttpMethod.Get;
        var post = method == HttpMethod.Post;
        var delete = method == HttpMethod.Delete;
        await Task.Yield();
        if (get && parts is ["containers", _, "stats"] && query["stream"] == "false")
        {
            await MeasureAsync(cancellationToken);
        }

        if (post && parts is ["containers", _, "wait"] && HoldWaitForTests is { } hold)
        {
            await hold.Task.WaitAsync(cancellationToken);
        }

        if (get && parts is ["containers", var logId, "logs"])
        {
            await DelayLogAsync(logId, cancellationToken);
        }

        lock (_gate)
        {
            switch (parts)
            {
                case ["_ping"]:
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("OK") };
                case ["info"] when get:
                    return Json(Info());
                case ["version"] when get:
                    return Json(new JsonObject { ["Version"] = "28.5.1", ["ApiVersion"] = "1.51", ["Os"] = "linux", ["Arch"] = "amd64", ["KernelVersion"] = "6.6.87.2-microsoft-standard-WSL2" });
                case ["system", "df"] when get:
                    return Json(DiskUsage());
                case ["build", "prune"] when post:
                    return Json(new JsonObject { ["CachesDeleted"] = new JsonArray("a", "b", "c"), ["SpaceReclaimed"] = 412_000_000 });
                case ["events"] when get:
                    return StreamOf(EventStream(cancellationToken));

                case ["containers", "json"] when get:
                    return Json(new JsonArray(_containers.Select(container => (JsonNode)container.Summary(this)).ToArray()));
                case ["containers", "create"] when post:
                    return CreateContainer(query["name"] ?? "", body);
                case ["containers", "prune"] when post:
                    return PruneContainers(query["filters"]);
                case ["containers", var id, "json"] when get:
                    return Find(id) is { } inspected ? Json(inspected.Inspect(this)) : NoSuchContainer(id);
                case ["containers", var id, "logs"] when get:
                    return Find(id) is { } logged ? StreamOf(new MemoryStream(Logs(logged, query["tail"], query["since"])), "application/vnd.docker.multiplexed-stream") : NoSuchContainer(id);
                case ["containers", var id, "stats"] when get:
                    return Find(id) is { } measured
                        ? query["stream"] == "false" ? Json(Stats(measured, 0)) : StreamOf(StatsStream(measured, cancellationToken))
                        : NoSuchContainer(id);
                case ["containers", var id, "archive"] when get || method == HttpMethod.Head:
                    return Archive(id, query["path"] ?? "/", headOnly: !get);
                case ["containers", var id, "changes"] when get:
                    return Changes(id);
                case ["containers", var id, "wait"] when post:
                    return Wait(id);
                case ["containers", var id, "start"] when post && IsHelperContainer(id):
                    return RunHelper(id);
                case ["containers", var id, "exec"] when post:
                    return CreateExec(id, body);
                case ["containers", var id, var action] when post:
                    return ContainerAction(id, action, query);
                case ["containers", var id] when delete:
                    return RemoveContainer(id, query["force"] == "true", query["v"] == "true");
                case ["exec", var id, "resize"] when post:
                    return _execs.ContainsKey(id) ? Empty(HttpStatusCode.Created) : Error(HttpStatusCode.NotFound, "No such exec instance");
                case ["exec", var id, "json"] when get:
                    return _execs.ContainsKey(id) ? Json(new JsonObject { ["Running"] = false, ["ExitCode"] = _execExitCodes.GetValueOrDefault(id) }) : Error(HttpStatusCode.NotFound, "No such exec instance");

                case ["images", "json"] when get:
                    return Json(new JsonArray(_images.Select(image => (JsonNode)image.Summary(UsersOf(image))).ToArray()));
                case ["images", "create"] when post:
                    return Pull(query["fromImage"] ?? "", query["tag"]);
                case ["images", "search"] when get:
                    return Json(Search(query["term"] ?? ""));
                case ["images", "prune"] when post:
                    return PruneImages(query["filters"]?.Contains("false", StringComparison.Ordinal) == true);
                case ["build"] when post:
                    LastBuild = query.AllKeys.OfType<string>().ToDictionary(key => key, key => query[key] ?? "");
                    return Build(query["t"] ?? "");
                case ["images", .. var rest] when rest.Length >= 2 && rest[^1] is "json" or "history" && get:
                    return FindImage(string.Join('/', rest[..^1])) is { } image
                        ? Json(rest[^1] == "json" ? image.Inspect() : image.History())
                        : Error(HttpStatusCode.NotFound, $"No such image: {string.Join('/', rest[..^1])}");
                case ["images", .. var rest] when rest.Length >= 2 && rest[^1] == "tag" && post:
                    return Tag(string.Join('/', rest[..^1]), query["repo"] ?? "", query["tag"] ?? "latest");
                case ["images", .. var rest] when rest.Length >= 2 && rest[^1] == "push" && post:
                    return Push(string.Join('/', rest[..^1]));
                case ["images", .. var rest] when rest.Length >= 1 && delete:
                    return RemoveImage(string.Join('/', rest), query["force"] == "true");

                case ["volumes"] when get:
                    return Json(new JsonObject { ["Volumes"] = new JsonArray(_volumes.Select(volume => volume.DeepClone()).ToArray()), ["Warnings"] = new JsonArray() });
                case ["volumes", "create"] when post:
                    return CreateVolume(body);
                case ["volumes", "prune"] when post:
                    return PruneVolumes(query["filters"]?.Contains("all", StringComparison.Ordinal) == true);
                case ["volumes", var name] when get:
                    return FindVolume(name) is { } volume ? Json(volume.DeepClone()) : Error(HttpStatusCode.NotFound, $"get {name}: no such volume");
                case ["volumes", var name] when delete:
                    return RemoveVolume(name);

                case ["networks"] when get:
                    return Json(new JsonArray(_networks.Select(network => network.DeepClone()).ToArray()));
                case ["networks", "create"] when post:
                    return CreateNetwork(body);
                case ["networks", "prune"] when post:
                    return PruneNetworks();
                case ["networks", var id] when get:
                    return FindNetwork(id) is { } network ? Json(NetworkWithContainers(network)) : Error(HttpStatusCode.NotFound, $"network {id} not found");
                case ["networks", var id, "connect" or "disconnect"] when post:
                    return ConnectNetwork(id, parts[2] == "connect", body);
                case ["networks", var id] when delete:
                    return RemoveNetwork(id);
            }
        }

        return Error(HttpStatusCode.NotFound, $"page not found: {method} {path}");
    }

    private JsonObject Info() => new()
    {
        ["ID"] = "DEMO",
        ["Name"] = "thixdock-demo",
        ["ServerVersion"] = "28.5.1",
        ["OperatingSystem"] = "Alpine Linux v3.22 (ThixDock-Engine)",
        ["OSType"] = "linux",
        ["Architecture"] = "x86_64",
        ["KernelVersion"] = "6.6.87.2-microsoft-standard-WSL2",
        ["NCPU"] = 8,
        ["MemTotal"] = 16_646_975_488L,
        ["Driver"] = "overlay2",
        ["DockerRootDir"] = "/var/lib/docker",
        ["Containers"] = _containers.Count,
        ["ContainersRunning"] = _containers.Count(container => container.State == "running"),
        ["ContainersPaused"] = _containers.Count(container => container.State == "paused"),
        ["ContainersStopped"] = _containers.Count(container => container.State is "exited" or "created" or "dead"),
        ["Images"] = _images.Count,
    };

    private JsonObject DiskUsage()
    {
        var volumeSizes = new[] { 612_000_000L, 1_840_000_000L, 84_000_000L, 2_310_000_000L, 12_400_000L, 3_200_000L };
        return new JsonObject
        {
            ["LayersSize"] = _images.Sum(image => image.Size),
            ["Images"] = new JsonArray(_images.Select(image => (JsonNode)new JsonObject { ["Size"] = image.Size, ["SharedSize"] = 0, ["Containers"] = UsersOf(image) }).ToArray()),
            ["Containers"] = new JsonArray(_containers.Select(container => (JsonNode)new JsonObject { ["SizeRw"] = 1_800_000L + container.Name.Length * 210_000L, ["State"] = container.State }).ToArray()),
            ["Volumes"] = new JsonArray(_volumes.Select((volume, index) => (JsonNode)new JsonObject
            {
                ["Name"] = volume["Name"]!.GetValue<string>(),
                ["UsageData"] = new JsonObject
                {
                    ["Size"] = volumeSizes[index % volumeSizes.Length],
                    ["RefCount"] = _containers.Count(container => container.Mounts.Any(mount => mount.Volume == volume["Name"]!.GetValue<string>())),
                },
            }).ToArray()),
            ["BuildCache"] = new JsonArray(
                new JsonObject { ["Size"] = 312_000_000L, ["InUse"] = false, ["Shared"] = false },
                new JsonObject { ["Size"] = 100_000_000L, ["InUse"] = false, ["Shared"] = false },
                new JsonObject { ["Size"] = 58_000_000L, ["InUse"] = true, ["Shared"] = false }),
        };
    }

    private int UsersOf(DemoImage image) => _containers.Count(container => container.ImageId == image.Id);

    private DemoContainer? Find(string id) =>
        _containers.FirstOrDefault(container => container.Id == id || container.Name == id || (id.Length >= 6 && container.Id.StartsWith(id, StringComparison.Ordinal)));

    private static HttpResponseMessage NoSuchContainer(string id) => Error(HttpStatusCode.NotFound, $"No such container: {id}");

    private DemoImage? FindImage(string reference)
    {
        var withTag = reference.Contains(':', StringComparison.Ordinal) && !reference.StartsWith("sha256:", StringComparison.Ordinal) ? reference : reference + ":latest";
        return _images.FirstOrDefault(image => image.Id == reference || image.Id == "sha256:" + reference
                                               || (reference.Length >= 6 && image.Id[7..].StartsWith(reference.Replace("sha256:", ""), StringComparison.Ordinal))
                                               || image.Tags.Contains(reference) || image.Tags.Contains(withTag));
    }

    private JsonObject? FindVolume(string name) => _volumes.FirstOrDefault(volume => volume["Name"]!.GetValue<string>() == name);

    private JsonObject? FindNetwork(string id) => _networks.FirstOrDefault(network =>
        network["Name"]!.GetValue<string>() == id || network["Id"]!.GetValue<string>() == id || (id.Length >= 6 && network["Id"]!.GetValue<string>().StartsWith(id, StringComparison.Ordinal)));

    private void Raise(string type, string action, string id, string name, Dictionary<string, string>? attributes = null)
    {
        var attributeNode = new JsonObject { ["name"] = name };
        foreach (var (key, value) in attributes ?? [])
        {
            attributeNode[key] = value;
        }

        var line = new JsonObject
        {
            ["Type"] = type,
            ["Action"] = action,
            ["Actor"] = new JsonObject { ["ID"] = id, ["Attributes"] = attributeNode },
            ["time"] = Now.ToUnixTimeSeconds(),
            ["timeNano"] = Now.ToUnixTimeMilliseconds() * 1_000_000,
        }.ToJsonString() + "\n";
        foreach (var listener in _eventListeners.ToList())
        {
            listener.Writer.TryWrite(line);
        }
    }

    private Stream EventStream(CancellationToken cancellationToken)
    {
        var channel = Channel.CreateUnbounded<string>();
        _eventListeners.Add(channel);
        cancellationToken.Register(() =>
        {
            lock (_gate)
            {
                _eventListeners.Remove(channel);
            }

            channel.Writer.TryComplete();
        });
        return new ChannelStream(channel.Reader);
    }

    // ---- Containers -----------------------------------------------------------------------------------------------

    private HttpResponseMessage ContainerAction(string id, string action, System.Collections.Specialized.NameValueCollection query)
    {
        if (Find(id) is not { } container)
        {
            return NoSuchContainer(id);
        }

        switch (action)
        {
            case "start":
                if (container.State == "running")
                {
                    return Empty(HttpStatusCode.NotModified);
                }

                container.State = "running";
                container.StartedAt = Now;
                container.ExitCode = 0;
                Raise("container", "start", container.Id, container.Name);
                return Empty();
            case "stop":
            case "kill":
                if (container.State != "running" && container.State != "paused")
                {
                    return action == "stop" ? Empty(HttpStatusCode.NotModified) : Error(HttpStatusCode.Conflict, $"Container {id} is not running");
                }

                container.State = "exited";
                container.ExitCode = action == "kill" ? 137 : 0;
                container.FinishedAt = Now;
                Raise("container", action, container.Id, container.Name);
                Raise("container", "die", container.Id, container.Name, new Dictionary<string, string> { ["exitCode"] = container.ExitCode.ToString(CultureInfo.InvariantCulture) });
                if (container.AutoRemove)
                {
                    _containers.Remove(container);
                    Raise("container", "destroy", container.Id, container.Name);
                }

                return Empty();
            case "restart":
                container.State = "running";
                container.StartedAt = Now;
                Raise("container", "restart", container.Id, container.Name);
                return Empty();
            case "pause":
                if (container.State != "running")
                {
                    return Error(HttpStatusCode.Conflict, $"Container {id} is not running");
                }

                container.State = "paused";
                Raise("container", "pause", container.Id, container.Name);
                return Empty();
            case "unpause":
                if (container.State != "paused")
                {
                    return Error(HttpStatusCode.InternalServerError, $"Container {id} is not paused");
                }

                container.State = "running";
                Raise("container", "unpause", container.Id, container.Name);
                return Empty();
            case "rename":
                var name = query["name"] ?? "";
                if (_containers.Any(other => other.Name == name && other != container))
                {
                    return Error(HttpStatusCode.Conflict, $"Conflict. The container name \"/{name}\" is already in use by container \"{_containers.First(other => other.Name == name).Id}\".");
                }

                container.Name = name;
                Raise("container", "rename", container.Id, name);
                return Empty();
            default:
                return Error(HttpStatusCode.NotFound, $"page not found: {action}");
        }
    }

    private HttpResponseMessage RemoveContainer(string id, bool force, bool removeVolumes = false)
    {
        if (Find(id) is not { } container)
        {
            return NoSuchContainer(id);
        }

        if (container.State is "running" or "paused" && !force)
        {
            return Error(HttpStatusCode.Conflict, $"cannot remove container \"/{container.Name}\": container is running: stop the container before removing or force remove");
        }

        _containers.Remove(container);
        Raise("container", "destroy", container.Id, container.Name);
        if (removeVolumes)
        {
            RemoveAnonymousVolumes(container);
        }

        return Empty();
    }

    private HttpResponseMessage CreateContainer(string name, string body)
    {
        var request = JsonNode.Parse(body)!.AsObject();
        var imageName = request["Image"]?.GetValue<string>() ?? "";
        if (FindImage(imageName) is not { } image)
        {
            return Error(HttpStatusCode.NotFound, $"No such image: {imageName}");
        }

        if (name.Length > 0 && _containers.Any(container => container.Name == name))
        {
            return Error(HttpStatusCode.Conflict, $"Conflict. The container name \"/{name}\" is already in use.");
        }

        var host = request["HostConfig"] as JsonObject;
        var ports = new List<(int, int, string)>();
        if (host?["PortBindings"] is JsonObject bindings)
        {
            foreach (var (port, value) in bindings)
            {
                var (number, protocol) = DockerClient.SplitPort(port);
                var hostPort = value is JsonArray { Count: > 0 } array && int.TryParse(array[0]?["HostPort"]?.GetValue<string>(), out var parsed) ? parsed : 32768 + _counter;
                ports.Add((hostPort, number, protocol));
            }
        }

        var mounts = new List<(string, string)>();
        foreach (var bind in (host?["Binds"] as JsonArray ?? []).Select(node => node?.GetValue<string>() ?? ""))
        {
            var pieces = bind.Split(':').ToList();
            if (pieces.Count >= 3 && pieces[0].Length == 1 && char.IsAsciiLetter(pieces[0][0]))
            {
                // a drive path "C:\data:/data": the drive belongs to the source
                pieces[1] = pieces[0] + ":" + pieces[1];
                pieces.RemoveAt(0);
            }

            if (pieces.Count >= 2)
            {
                mounts.Add((pieces[0], pieces[1]));
                if (!pieces[0].Contains('/', StringComparison.Ordinal) && !pieces[0].Contains('\\', StringComparison.Ordinal) && FindVolume(pieces[0]) is null)
                {
                    AddVolume(pieces[0], "");
                }
            }
        }

        var container = new DemoContainer
        {
            Id = NewId()[7..],
            Name = name.Length > 0 ? name : $"demo_{_counter}",
            Image = imageName,
            ImageId = image.Id,
            Created = Now,
            State = "created",
            Ports = ports,
            Labels = (request["Labels"] as JsonObject ?? []).ToDictionary(pair => pair.Key, pair => pair.Value?.GetValue<string>() ?? ""),
            Env = (request["Env"] as JsonArray ?? []).Select(node => node?.GetValue<string>() ?? "").ToList(),
            Mounts = mounts,
            Network = host?["NetworkMode"]?.GetValue<string>() is { Length: > 0 } network && network != "default" ? network : "bridge",
            Command = (request["Cmd"] as JsonArray)?.Select(node => node?.GetValue<string>() ?? "").ToArray() ?? image.Cmd,
            Restart = host?["RestartPolicy"]?["Name"]?.GetValue<string>() ?? "no",
            AutoRemove = host?["AutoRemove"]?.GetValue<bool>() ?? false,
            Tty = request["Tty"]?.GetValue<bool>() ?? false,
        };
        _containers.Add(container);
        Raise("container", "create", container.Id, container.Name);
        return Json(new JsonObject { ["Id"] = container.Id, ["Warnings"] = new JsonArray() }, HttpStatusCode.Created);
    }

    /// <summary>docker container prune; the filter "label!" (key=value) keeps the containers with that label.</summary>
    private HttpResponseMessage PruneContainers(string? filters)
    {
        var kept = (filters is { Length: > 0 } ? JsonNode.Parse(filters)?["label!"] as JsonArray : null)?.Select(node => node?.GetValue<string>() ?? "").ToList() ?? [];
        var stopped = _containers.Where(container => container.State is "exited" or "created" or "dead"
                                                     && !kept.Any(label => label.Split('=', 2) is var pair && container.Labels.TryGetValue(pair[0], out var value)
                                                                                                              && (pair.Length == 1 || value == pair[1]))).ToList();
        foreach (var container in stopped)
        {
            _containers.Remove(container);
            Raise("container", "destroy", container.Id, container.Name);
        }

        return Json(new JsonObject { ["ContainersDeleted"] = new JsonArray(stopped.Select(container => (JsonNode)container.Id).ToArray()), ["SpaceReclaimed"] = stopped.Count * 2_400_000L });
    }

    private HttpResponseMessage CreateExec(string id, string body)
    {
        if (Find(id) is not { } container)
        {
            return NoSuchContainer(id);
        }

        if (container.State != "running")
        {
            return Error(HttpStatusCode.Conflict, $"Container {container.Id} is not running");
        }

        var execId = NewId()[7..];
        _execs[execId] = container.Name;
        NoteExec(execId, container, body);
        return Json(new JsonObject { ["Id"] = execId }, HttpStatusCode.Created);
    }

    /// <summary>The log of a container: what such a program would write, ending at "now" (multiplexed frames, stdout and a little stderr).</summary>
    private static byte[] Logs(DemoContainer container, string? tail, string? since = null)
    {
        var lines = DemoLog(container);
        if (double.TryParse(since, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            var from = DateTimeOffset.UnixEpoch.AddTicks((long)(seconds * TimeSpan.TicksPerSecond));
            lines = lines.Where(line => line.Time >= from).ToList();
        }

        if (int.TryParse(tail, out var count) && count > 0 && count < lines.Count)
        {
            lines = lines[^count..];
        }

        using var output = new MemoryStream();
        foreach (var (time, text, isError) in lines)
        {
            var payload = Encoding.UTF8.GetBytes($"{time.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffffff00Z} {text}\n");
            output.WriteByte(isError ? (byte)2 : (byte)1);
            output.Write([0, 0, 0]);
            output.Write([(byte)(payload.Length >> 24), (byte)(payload.Length >> 16), (byte)(payload.Length >> 8), (byte)payload.Length]);
            output.Write(payload);
        }

        return output.ToArray();
    }

    private static List<(DateTimeOffset Time, string Text, bool IsError)> DemoLog(DemoContainer container)
    {
        var start = container.StartedAt;
        var end = container.State == "running" ? Now : container.FinishedAt ?? Now;
        var lines = new List<(DateTimeOffset, string, bool)>();
        var image = container.Image;
        if (image.StartsWith("nginx", StringComparison.Ordinal))
        {
            lines.Add((start, "/docker-entrypoint.sh: Configuration complete; ready for start up", false));
            lines.Add((start.AddSeconds(1), "2026/11/29 12:31:02 [notice] 1#1: nginx/1.27.3", false));
            string[] paths = ["/", "/api/products?page=1", "/static/app.4f1c.js", "/api/cart", "/images/hero.webp", "/api/products/1184", "/favicon.ico", "/api/checkout"];
            for (var index = 0; index < 60; index++)
            {
                var time = end.AddSeconds(-(60 - index) * 37);
                var status = index % 17 == 5 ? 404 : index % 23 == 11 ? 502 : 200;
                lines.Add((time, $"172.20.0.1 - - [{time.UtcDateTime:dd/MMM/yyyy:HH:mm:ss} +0000] \"GET {paths[index % paths.Length]} HTTP/1.1\" {status} {1200 + index * 73} \"-\" \"Mozilla/5.0\"", status >= 500));
            }
        }
        else if (image.StartsWith("postgres", StringComparison.Ordinal))
        {
            lines.Add((start, "PostgreSQL init process complete; ready for start up.", false));
            lines.Add((start.AddSeconds(2), "LOG:  starting PostgreSQL 16.6 on x86_64-pc-linux-musl", false));
            lines.Add((start.AddSeconds(2), "LOG:  listening on IPv4 address \"0.0.0.0\", port 5432", false));
            lines.Add((start.AddSeconds(3), "LOG:  database system is ready to accept connections", false));
            for (var index = 0; index < 20; index++)
            {
                lines.Add((end.AddMinutes(-(20 - index) * 31), $"LOG:  checkpoint complete: wrote {14 + index * 3} buffers (0.1%); write={(1.2 + index * 0.1).ToString("0.000", CultureInfo.InvariantCulture)} s", false));
            }
        }
        else if (container.ExitCode != 0)
        {
            lines.Add((start, "> report@1.0.0 start", false));
            lines.Add((start.AddSeconds(1), "Reading orders of yesterday …", false));
            lines.Add((start.AddSeconds(4), "Error: connect ECONNREFUSED 172.17.0.1:5432", true));
            lines.Add((start.AddSeconds(4), "    at TCPConnectWrap.afterConnect [as oncomplete] (node:net:1611:16)", true));
        }
        else
        {
            for (var index = 0; index < 30; index++)
            {
                // coloured like most programs write their level (ANSI SGR): green info, a yellow warning now and then
                var level = index % 9 == 4 ? "\u001b[1;33mwarn\u001b[0m" : "\u001b[32minfo\u001b[0m";
                lines.Add((end.AddMinutes(-(30 - index) * 7), $"level={level} msg=\"{container.Name}: request handled\" duration={(index % 7 + 2) * 3}ms", false));
            }
        }

        return lines.Where(line => line.Item1 <= end).ToList();
    }

    private static JsonObject Stats(DemoContainer container, int tick)
    {
        var running = container.State == "running";
        var seed = container.Name.Aggregate(0, (sum, c) => sum + c);
        var cpu = running ? (seed % 9 + 1) * 0.8 + Math.Sin(tick + seed) * 0.6 : 0;
        const long system = 1_000_000_000_000;
        var memory = running ? (40L + seed % 300) * 1024 * 1024 + tick * 120_000L : 0;
        return new JsonObject
        {
            ["read"] = Now.ToString("O", CultureInfo.InvariantCulture),
            ["cpu_stats"] = new JsonObject { ["cpu_usage"] = new JsonObject { ["total_usage"] = (long)(system * cpu / 100 / 8) + 5_000_000 }, ["system_cpu_usage"] = system * 2, ["online_cpus"] = 8 },
            ["precpu_stats"] = new JsonObject { ["cpu_usage"] = new JsonObject { ["total_usage"] = 5_000_000 }, ["system_cpu_usage"] = system },
            ["memory_stats"] = new JsonObject { ["usage"] = memory, ["limit"] = 16_646_975_488L, ["stats"] = new JsonObject { ["inactive_file"] = 0 } },
            ["networks"] = new JsonObject { ["eth0"] = new JsonObject { ["rx_bytes"] = running ? seed * 91_000L + tick * 4_200 : 0, ["tx_bytes"] = running ? seed * 37_000L + tick * 1_900 : 0 } },
            ["blkio_stats"] = new JsonObject
            {
                ["io_service_bytes_recursive"] = new JsonArray(
                    new JsonObject { ["op"] = "read", ["value"] = seed * 12_000L },
                    new JsonObject { ["op"] = "write", ["value"] = seed * 8_000L + tick * 1_000 }),
            },
            ["pids_stats"] = new JsonObject { ["current"] = running ? seed % 20 + 1 : 0 },
        };
    }

    /// <summary>How long the log of a container (by name) takes to answer – a big json-file log, a slow connection (tests; set before reading).</summary>
    public Dictionary<string, TimeSpan> LogDelays { get; } = [];

    /// <summary>How often the log of a container (by name) was asked for (tests).</summary>
    public int LogReadsOf(string name) => _logReads.GetValueOrDefault(name);

    private async Task DelayLogAsync(string id, CancellationToken cancellationToken)
    {
        string? name;
        lock (_gate)
        {
            name = Find(id)?.Name;
        }

        if (name is null)
        {
            return;
        }

        _logReads.AddOrUpdate(name, 1, (_, count) => count + 1);
        if (LogDelays.TryGetValue(name, out var delay))
        {
            await Task.Delay(delay, cancellationToken);
        }
    }

    /// <summary>How long one measurement (stats?stream=false) takes – a real engine needs one or two seconds (tests).</summary>
    public TimeSpan StatsDelay { get; set; }

    /// <summary>How many measurements were asked for (tests).</summary>
    public int StatsRequests => _statsRequests;

    /// <summary>The most measurements that ran at the same time (tests).</summary>
    public int MostStatsAtOnce => _mostStatsAtOnce;

    private async Task MeasureAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _statsRequests);
        var running = Interlocked.Increment(ref _statsRunning);
        int most;
        while (running > (most = Volatile.Read(ref _mostStatsAtOnce)) && Interlocked.CompareExchange(ref _mostStatsAtOnce, running, most) != most)
        {
        }

        try
        {
            if (StatsDelay > TimeSpan.Zero)
            {
                await Task.Delay(StatsDelay, cancellationToken);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _statsRunning);
        }
    }

    private static Stream StatsStream(DemoContainer container, CancellationToken cancellationToken)
    {
        var channel = Channel.CreateUnbounded<string>();
        _ = Task.Run(async () =>
        {
            for (var tick = 0; !cancellationToken.IsCancellationRequested; tick++)
            {
                channel.Writer.TryWrite(Stats(container, tick).ToJsonString() + "\n");
                try
                {
                    await Task.Delay(1000, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            channel.Writer.TryComplete();
        }, CancellationToken.None);
        return new ChannelStream(channel.Reader);
    }

    // ---- Images -----------------------------------------------------------------------------------------------------

    private HttpResponseMessage Pull(string image, string? tag)
    {
        if (image.Length == 0)
        {
            return Error(HttpStatusCode.BadRequest, "image name is empty");
        }

        var reference = image.Contains('@', StringComparison.Ordinal) ? image : $"{image}:{(string.IsNullOrEmpty(tag) ? "latest" : tag)}";
        if (image.Contains("does-not-exist", StringComparison.Ordinal))
        {
            return Error(HttpStatusCode.NotFound, $"pull access denied for {image}, repository does not exist or may require 'docker login'");
        }

        var lines = new StringBuilder();
        lines.Append(new JsonObject { ["status"] = $"Pulling from {image}", ["id"] = tag ?? "latest" }.ToJsonString()).Append('\n');
        string[] layers = ["a1b2c3d4e5f6", "0f9e8d7c6b5a", "1122aabbccdd"];
        foreach (var layer in layers)
        {
            lines.Append(new JsonObject { ["status"] = "Pulling fs layer", ["id"] = layer }.ToJsonString()).Append('\n');
        }

        foreach (var layer in layers)
        {
            for (var step = 1; step <= 4; step++)
            {
                lines.Append(new JsonObject { ["status"] = "Downloading", ["id"] = layer, ["progressDetail"] = new JsonObject { ["current"] = step * 2_500_000, ["total"] = 10_000_000 } }.ToJsonString()).Append('\n');
            }

            lines.Append(new JsonObject { ["status"] = "Pull complete", ["id"] = layer }.ToJsonString()).Append('\n');
        }

        lines.Append(new JsonObject { ["status"] = $"Status: Downloaded newer image for {reference}" }.ToJsonString()).Append('\n');
        var existing = FindImage(reference);
        if (existing is null)
        {
            _images.Add(new DemoImage(NewId(), [reference], Now, 30_000_000, ["/bin/sh"], [], []));
        }

        Raise("image", "pull", reference, reference);
        return StreamOf(new MemoryStream(Encoding.UTF8.GetBytes(lines.ToString())));
    }

    private HttpResponseMessage Push(string reference)
    {
        if (FindImage(reference) is null)
        {
            return Error(HttpStatusCode.NotFound, $"An image does not exist locally with the tag: {reference}");
        }

        var lines = new StringBuilder();
        lines.Append(new JsonObject { ["status"] = "Preparing", ["id"] = "a1b2c3d4e5f6" }.ToJsonString()).Append('\n');
        lines.Append(new JsonObject { ["status"] = "Pushed", ["id"] = "a1b2c3d4e5f6" }.ToJsonString()).Append('\n');
        Raise("image", "push", reference, reference);
        return StreamOf(new MemoryStream(Encoding.UTF8.GetBytes(lines.ToString())));
    }

    private HttpResponseMessage Tag(string source, string repository, string tag)
    {
        if (FindImage(source) is not { } image)
        {
            return Error(HttpStatusCode.NotFound, $"No such image: {source}");
        }

        var reference = $"{repository}:{tag}";
        foreach (var other in _images)
        {
            other.Tags.Remove(reference);
        }

        image.Tags.Add(reference);
        Raise("image", "tag", image.Id, reference);
        return Empty(HttpStatusCode.Created);
    }

    private HttpResponseMessage RemoveImage(string reference, bool force)
    {
        if (FindImage(reference) is not { } image)
        {
            return Error(HttpStatusCode.NotFound, $"No such image: {reference}");
        }

        if (_containers.FirstOrDefault(container => container.ImageId == image.Id) is { } user && !force)
        {
            return Error(HttpStatusCode.Conflict, $"conflict: unable to delete {image.Id[7..19]} (must be forced) - image is being used by stopped container {user.Id[..12]}");
        }

        if (image.Tags.Count > 1 && image.Tags.Contains(reference))
        {
            image.Tags.Remove(reference);
            Raise("image", "untag", image.Id, reference);
            return Json(new JsonArray(new JsonObject { ["Untagged"] = reference }));
        }

        _images.Remove(image);
        Raise("image", "delete", image.Id, reference);
        return Json(new JsonArray(new JsonObject { ["Untagged"] = reference }, new JsonObject { ["Deleted"] = image.Id }));
    }

    private HttpResponseMessage PruneImages(bool allUnused)
    {
        var gone = _images.Where(image => (allUnused || image.Tags.Count == 0) && UsersOf(image) == 0).ToList();
        foreach (var image in gone)
        {
            _images.Remove(image);
            Raise("image", "delete", image.Id, image.Tags.FirstOrDefault() ?? image.Id);
        }

        return Json(new JsonObject { ["ImagesDeleted"] = new JsonArray(gone.Select(image => (JsonNode)new JsonObject { ["Deleted"] = image.Id }).ToArray()), ["SpaceReclaimed"] = gone.Sum(image => image.Size) });
    }

    private HttpResponseMessage Build(string tag)
    {
        var reference = tag.Contains(':', StringComparison.Ordinal) ? tag : tag + ":latest";
        var image = new DemoImage(NewId(), [reference], Now, 96_000_000, ["node", "server.js"], ["3000/tcp"], []);
        foreach (var other in _images)
        {
            other.Tags.Remove(reference);
        }

        _images.Add(image);
        var lines = new StringBuilder();
        foreach (var step in new[] { "Step 1/4 : FROM node:22-alpine", " ---> 9c8f2e1a7b3d", "Step 2/4 : COPY . /app", "Step 3/4 : RUN npm ci", "Step 4/4 : CMD [\"node\", \"server.js\"]" })
        {
            lines.Append(new JsonObject { ["stream"] = step + "\n" }.ToJsonString()).Append('\n');
        }

        lines.Append(new JsonObject { ["aux"] = new JsonObject { ["ID"] = image.Id } }.ToJsonString()).Append('\n');
        lines.Append(new JsonObject { ["stream"] = $"Successfully tagged {reference}\n" }.ToJsonString()).Append('\n');
        Raise("image", "tag", image.Id, reference);
        return StreamOf(new MemoryStream(Encoding.UTF8.GetBytes(lines.ToString())));
    }

    private static JsonArray Search(string term)
    {
        (string Name, string Description, int Stars, bool Official)[] catalog =
        [
            ("nginx", "Official build of Nginx.", 20800, true),
            ("postgres", "The PostgreSQL object-relational database system.", 14100, true),
            ("redis", "Redis is the world's fastest data platform.", 13000, true),
            ("node", "Node.js is a JavaScript-based platform for server-side applications.", 13700, true),
            ("alpine", "A minimal Docker image based on Alpine Linux.", 11300, true),
            ("grafana/grafana", "The official Grafana docker container", 3400, false),
            ("traefik", "Traefik, The Cloud Native Edge Router", 3300, true),
            ("mariadb", "MariaDB Server is a high performing open source relational database.", 6000, true),
            ("nginxinc/nginx-unprivileged", "Unprivileged NGINX Dockerfiles", 170, false),
            ("bitnami/nginx", "Bitnami container image for NGINX", 200, false),
        ];
        return new JsonArray(catalog.Where(entry => entry.Name.Contains(term, StringComparison.OrdinalIgnoreCase) || entry.Description.Contains(term, StringComparison.OrdinalIgnoreCase))
            .Select(entry => (JsonNode)new JsonObject { ["name"] = entry.Name, ["description"] = entry.Description, ["star_count"] = entry.Stars, ["is_official"] = entry.Official })
            .ToArray());
    }

    // ---- Volumes and networks ---------------------------------------------------------------------------------------

    private HttpResponseMessage CreateVolume(string body)
    {
        var request = JsonNode.Parse(body)!.AsObject();
        var name = request["Name"]?.GetValue<string>() is { Length: > 0 } given ? given : Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        if (FindVolume(name) is { } existing)
        {
            return Json(existing.DeepClone(), HttpStatusCode.Created);
        }

        AddVolume(name, "");
        var volume = FindVolume(name)!;
        volume["Driver"] = request["Driver"]?.GetValue<string>() ?? "local";
        volume["Labels"] = request["Labels"]?.DeepClone() ?? new JsonObject();
        volume["Options"] = request["DriverOpts"]?.DeepClone() ?? new JsonObject();
        volume["CreatedAt"] = Now.ToString("O", CultureInfo.InvariantCulture);
        Raise("volume", "create", name, name);
        return Json(volume.DeepClone(), HttpStatusCode.Created);
    }

    private HttpResponseMessage RemoveVolume(string name)
    {
        if (FindVolume(name) is not { } volume)
        {
            return Error(HttpStatusCode.NotFound, $"get {name}: no such volume");
        }

        if (_containers.FirstOrDefault(container => container.Mounts.Any(mount => mount.Volume == name)) is { } user)
        {
            return Error(HttpStatusCode.Conflict, $"remove {name}: volume is in use - [{user.Id}]");
        }

        _volumes.Remove(volume);
        Raise("volume", "destroy", name, name);
        return Empty();
    }

    private HttpResponseMessage PruneVolumes(bool all)
    {
        var gone = _volumes.Where(volume =>
        {
            var name = volume["Name"]!.GetValue<string>();
            var anonymous = name.Length == 64;
            return (all || anonymous) && !_containers.Any(container => container.Mounts.Any(mount => mount.Volume == name));
        }).ToList();
        foreach (var volume in gone)
        {
            _volumes.Remove(volume);
            Raise("volume", "destroy", volume["Name"]!.GetValue<string>(), volume["Name"]!.GetValue<string>());
        }

        return Json(new JsonObject { ["VolumesDeleted"] = new JsonArray(gone.Select(volume => (JsonNode)volume["Name"]!.GetValue<string>()).ToArray()), ["SpaceReclaimed"] = gone.Count * 3_200_000L });
    }

    private JsonObject NetworkWithContainers(JsonObject network)
    {
        var copy = network.DeepClone().AsObject();
        var containers = new JsonObject();
        var index = 2;
        foreach (var container in _containers.Where(container => container.Network == network["Name"]!.GetValue<string>() && container.State == "running"))
        {
            var subnet = network["IPAM"]?["Config"] is JsonArray { Count: > 0 } config ? config[0]?["Subnet"]?.GetValue<string>() ?? "" : "";
            var prefix = subnet.Length > 0 ? string.Join('.', subnet.Split('.').Take(3)) : "172.17.0";
            containers[container.Id] = new JsonObject { ["Name"] = container.Name, ["IPv4Address"] = $"{prefix}.{index++}/16" };
        }

        copy["Containers"] = containers;
        return copy;
    }

    private HttpResponseMessage CreateNetwork(string body)
    {
        var request = JsonNode.Parse(body)!.AsObject();
        var name = request["Name"]?.GetValue<string>() ?? "";
        if (FindNetwork(name) is not null)
        {
            return Error(HttpStatusCode.Conflict, $"network with name {name} already exists");
        }

        var config = request["IPAM"]?["Config"] is JsonArray { Count: > 0 } entries ? entries[0] : null;
        AddNetwork(name, request["Driver"]?.GetValue<string>() ?? "bridge", config?["Subnet"]?.GetValue<string>() ?? "172.22.0.0/16", config?["Gateway"]?.GetValue<string>() ?? "172.22.0.1");
        var network = FindNetwork(name)!;
        network["Internal"] = request["Internal"]?.GetValue<bool>() ?? false;
        network["Attachable"] = request["Attachable"]?.GetValue<bool>() ?? false;
        network["EnableIPv6"] = request["EnableIPv6"]?.GetValue<bool>() ?? false;
        network["Labels"] = request["Labels"]?.DeepClone() ?? new JsonObject();
        network["Options"] = request["Options"]?.DeepClone() ?? new JsonObject();
        network["Created"] = Now.ToString("O", CultureInfo.InvariantCulture);
        Raise("network", "create", network["Id"]!.GetValue<string>(), name);
        return Json(new JsonObject { ["Id"] = network["Id"]!.GetValue<string>(), ["Warning"] = "" }, HttpStatusCode.Created);
    }

    private HttpResponseMessage RemoveNetwork(string id)
    {
        if (FindNetwork(id) is not { } network)
        {
            return Error(HttpStatusCode.NotFound, $"network {id} not found");
        }

        var name = network["Name"]!.GetValue<string>();
        if (name is "bridge" or "host" or "none")
        {
            return Error(HttpStatusCode.Forbidden, $"{name} is a pre-defined network and cannot be removed");
        }

        if (_containers.Any(container => container.Network == name && container.State == "running"))
        {
            return Error(HttpStatusCode.Forbidden, $"error while removing network: network {name} id {network["Id"]} has active endpoints");
        }

        _networks.Remove(network);
        Raise("network", "destroy", network["Id"]!.GetValue<string>(), name);
        return Empty();
    }

    private HttpResponseMessage ConnectNetwork(string id, bool connect, string body)
    {
        if (FindNetwork(id) is not { } network)
        {
            return Error(HttpStatusCode.NotFound, $"network {id} not found");
        }

        var containerId = JsonNode.Parse(body)?["Container"]?.GetValue<string>() ?? "";
        if (Find(containerId) is not { } container)
        {
            return NoSuchContainer(containerId);
        }

        container.Network = connect ? network["Name"]!.GetValue<string>() : "bridge";
        Raise("network", connect ? "connect" : "disconnect", network["Id"]!.GetValue<string>(), network["Name"]!.GetValue<string>(), new Dictionary<string, string> { ["container"] = container.Id });
        return Empty(HttpStatusCode.OK);
    }

    private HttpResponseMessage PruneNetworks()
    {
        var gone = _networks.Where(network =>
        {
            var name = network["Name"]!.GetValue<string>();
            return name is not ("bridge" or "host" or "none") && !_containers.Any(container => container.Network == name);
        }).ToList();
        foreach (var network in gone)
        {
            _networks.Remove(network);
            Raise("network", "destroy", network["Id"]!.GetValue<string>(), network["Name"]!.GetValue<string>());
        }

        return Json(new JsonObject { ["NetworksDeleted"] = new JsonArray(gone.Select(network => (JsonNode)network["Name"]!.GetValue<string>()).ToArray()) });
    }

    // ---- The records of the world ------------------------------------------------------------------------------------

    private sealed class DemoContainer
    {
        public string Id { get; init; } = "";

        public string Name { get; set; } = "";

        public string Image { get; init; } = "";

        public string ImageId { get; init; } = "";

        public DateTimeOffset Created { get; init; }

        public DateTimeOffset StartedAt { get; set; }

        public DateTimeOffset? FinishedAt { get; set; }

        public string State { get; set; } = "created";

        public int ExitCode { get; set; }

        public List<(int Host, int Container, string Protocol)> Ports { get; init; } = [];

        public Dictionary<string, string> Labels { get; init; } = [];

        public List<string> Env { get; init; } = [];

        public List<(string Volume, string Target)> Mounts { get; init; } = [];

        public string Network { get; set; } = "bridge";

        public string Health { get; init; } = "";

        public string[] Command { get; init; } = [];

        public string Restart { get; init; } = "no";

        public bool AutoRemove { get; init; }

        public bool Tty { get; init; }

        private string StatusText() => State switch
        {
            "running" => $"Up {Ago(StartedAt)}{(Health.Length > 0 ? $" ({Health})" : "")}",
            "paused" => $"Up {Ago(StartedAt)} (Paused)",
            "exited" => $"Exited ({ExitCode}) {Ago(FinishedAt ?? Now)} ago",
            _ => "Created",
        };

        private static string Ago(DateTimeOffset time)
        {
            var span = Now - time;
            return span.TotalMinutes < 1 ? "Less than a second" : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} minutes" : span.TotalDays < 2 ? $"{(int)span.TotalHours} hours" : $"{(int)span.TotalDays} days";
        }

        private JsonArray PortArray() => new(Ports.SelectMany(port => port.Host > 0
            ? new JsonNode[] { new JsonObject { ["IP"] = "0.0.0.0", ["PrivatePort"] = port.Container, ["PublicPort"] = port.Host, ["Type"] = port.Protocol } }
            : [new JsonObject { ["PrivatePort"] = port.Container, ["Type"] = port.Protocol }]).ToArray());

        private JsonObject LabelObject()
        {
            var labels = new JsonObject();
            foreach (var (key, value) in Labels)
            {
                labels[key] = value;
            }

            return labels;
        }

        public JsonObject Summary(DemoEngine engine) => new()
        {
            ["Id"] = Id,
            ["Names"] = new JsonArray("/" + Name),
            ["Image"] = Image,
            ["ImageID"] = ImageId,
            ["Command"] = string.Join(' ', Command),
            ["Created"] = Created.ToUnixTimeSeconds(),
            ["Ports"] = PortArray(),
            ["Labels"] = LabelObject(),
            ["State"] = State,
            ["Status"] = StatusText(),
            ["NetworkSettings"] = new JsonObject { ["Networks"] = new JsonObject { [Network] = new JsonObject { ["IPAddress"] = State == "running" ? "172.20.0." + (Name.Length % 200 + 2) : "" } } },
            ["Mounts"] = new JsonArray(Mounts.Select(mount => (JsonNode)new JsonObject { ["Type"] = "volume", ["Name"] = mount.Volume, ["Destination"] = mount.Target, ["RW"] = true }).ToArray()),
        };

        public JsonObject Inspect(DemoEngine engine)
        {
            var bindings = new JsonObject();
            foreach (var (host, container, protocol) in Ports)
            {
                bindings[$"{container}/{protocol}"] = host > 0 ? new JsonArray(new JsonObject { ["HostIp"] = "0.0.0.0", ["HostPort"] = host.ToString(CultureInfo.InvariantCulture) }) : null;
            }

            var running = State == "running";
            return new JsonObject
            {
                ["Id"] = Id,
                ["Created"] = Created.ToString("O", CultureInfo.InvariantCulture),
                ["Path"] = Command.FirstOrDefault() ?? "",
                ["Args"] = new JsonArray(Command.Skip(1).Select(part => (JsonNode)part).ToArray()),
                ["State"] = new JsonObject
                {
                    ["Status"] = State,
                    ["Running"] = running,
                    ["Paused"] = State == "paused",
                    ["Pid"] = running ? 1000 + Name.Length * 17 : 0,
                    ["ExitCode"] = ExitCode,
                    ["Error"] = "",
                    ["OOMKilled"] = false,
                    ["StartedAt"] = StartedAt.ToString("O", CultureInfo.InvariantCulture),
                    ["FinishedAt"] = (FinishedAt ?? DateTimeOffset.MinValue).ToString("O", CultureInfo.InvariantCulture),
                    ["Health"] = Health.Length > 0 ? new JsonObject { ["Status"] = Health } : null,
                },
                ["Image"] = ImageId,
                ["Name"] = "/" + Name,
                ["RestartCount"] = 0,
                ["Platform"] = "linux",
                ["HostConfig"] = new JsonObject
                {
                    ["RestartPolicy"] = new JsonObject { ["Name"] = Restart, ["MaximumRetryCount"] = 0 },
                    ["AutoRemove"] = AutoRemove,
                    ["NetworkMode"] = Network,
                    ["Privileged"] = false,
                    ["Memory"] = 0,
                    ["NanoCpus"] = 0,
                    ["PortBindings"] = bindings.DeepClone(),
                },
                ["Mounts"] = new JsonArray(Mounts.Select(mount => (JsonNode)new JsonObject
                {
                    ["Type"] = mount.Volume.Contains('/', StringComparison.Ordinal) || mount.Volume.Contains('\\', StringComparison.Ordinal) ? "bind" : "volume",
                    ["Name"] = mount.Volume,
                    ["Source"] = IsBindSource(mount.Volume) ? mount.Volume : $"/var/lib/docker/volumes/{mount.Volume}/_data",
                    ["Destination"] = mount.Target,
                    ["RW"] = true,
                }).ToArray()),
                ["Config"] = new JsonObject
                {
                    ["Hostname"] = Id[..12],
                    ["User"] = "",
                    ["Tty"] = Tty,
                    ["Env"] = new JsonArray(Env.Select(entry => (JsonNode)entry).ToArray()),
                    ["Cmd"] = new JsonArray(Command.Select(part => (JsonNode)part).ToArray()),
                    ["Image"] = Image,
                    ["WorkingDir"] = Image.Contains("shop-api", StringComparison.Ordinal) ? "/app" : "",
                    ["Entrypoint"] = null,
                    ["Labels"] = LabelObject(),
                },
                ["NetworkSettings"] = new JsonObject
                {
                    ["Ports"] = bindings,
                    ["Networks"] = new JsonObject
                    {
                        [Network] = new JsonObject
                        {
                            ["IPAddress"] = running ? "172.20.0." + (Name.Length % 200 + 2) : "",
                            ["Gateway"] = running ? "172.20.0.1" : "",
                            ["MacAddress"] = running ? "02:42:ac:14:00:0" + Name.Length % 10 : "",
                        },
                    },
                },
            };
        }
    }

    private sealed record DemoImage(string Id, List<string> Tags, DateTimeOffset Created, long Size, string[] Cmd, string[] Ports, string[] Volumes)
    {
        public JsonObject Summary(int containers) => new()
        {
            ["Id"] = Id,
            ["RepoTags"] = new JsonArray(Tags.Select(tag => (JsonNode)tag).ToArray()),
            ["RepoDigests"] = new JsonArray(Tags.Select(tag => (JsonNode)$"{ImageInfoRepository(tag)}@sha256:{Id[7..]}").ToArray()),
            ["Created"] = Created.ToUnixTimeSeconds(),
            ["Size"] = Size,
            ["SharedSize"] = -1,
            ["Containers"] = containers,
            ["Labels"] = new JsonObject(),
        };

        private static string ImageInfoRepository(string tag) => Models.ImageInfo.SplitTag(tag).Repository;

        public JsonObject Inspect()
        {
            var exposed = new JsonObject();
            foreach (var port in Ports)
            {
                exposed[port] = new JsonObject();
            }

            var volumes = new JsonObject();
            foreach (var volume in Volumes)
            {
                volumes[volume] = new JsonObject();
            }

            return new JsonObject
            {
                ["Id"] = Id,
                ["RepoTags"] = new JsonArray(Tags.Select(tag => (JsonNode)tag).ToArray()),
                ["RepoDigests"] = new JsonArray(),
                ["Created"] = Created.ToString("O", CultureInfo.InvariantCulture),
                ["Architecture"] = "amd64",
                ["Os"] = "linux",
                ["Author"] = "",
                ["Size"] = Size,
                ["Config"] = new JsonObject
                {
                    ["Env"] = new JsonArray("PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"),
                    ["Cmd"] = new JsonArray(Cmd.Select(part => (JsonNode)part).ToArray()),
                    ["ExposedPorts"] = exposed,
                    ["Volumes"] = volumes,
                    ["WorkingDir"] = "",
                    ["Labels"] = new JsonObject(),
                },
            };
        }

        public JsonArray History()
        {
            (string By, double Share)[] steps =
            [
                ("/bin/sh -c #(nop)  CMD [\"" + string.Join("\", \"", Cmd) + "\"]", 0),
                ("/bin/sh -c #(nop)  EXPOSE " + string.Join(' ', Ports), 0),
                ("RUN /bin/sh -c set -eux; apk add --no-cache ca-certificates tzdata # buildkit", 0.18),
                ("COPY docker-entrypoint.sh / # buildkit", 0.002),
                ("RUN /bin/sh -c set -eux; install the application # buildkit", 0.71),
                ("/bin/sh -c #(nop) ADD file:5758b97d8301c84a2 in / ", 0.108),
            ];
            return new JsonArray(steps.Select((step, index) => (JsonNode)new JsonObject
            {
                ["Id"] = index == 0 ? Id : "<missing>",
                ["Created"] = Created.AddMinutes(-index * 3).ToUnixTimeSeconds(),
                ["CreatedBy"] = step.By,
                ["Size"] = (long)(Size * step.Share),
                ["Comment"] = index == steps.Length - 1 ? "" : "buildkit.dockerfile.v0",
                ["Tags"] = index == 0 ? new JsonArray(Tags.Select(tag => (JsonNode)tag).ToArray()) : null,
            }).ToArray());
        }
    }

    /// <summary>A stream that reads the texts a channel brings (events, stats) until it is completed.</summary>
    private sealed class ChannelStream(ChannelReader<string> reader) : Stream
    {
        private byte[] _pending = [];
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_offset >= _pending.Length)
            {
                try
                {
                    if (!await reader.WaitToReadAsync(cancellationToken))
                    {
                        return 0;
                    }
                }
                catch (ChannelClosedException)
                {
                    return 0;
                }

                if (reader.TryRead(out var text))
                {
                    _pending = Encoding.UTF8.GetBytes(text);
                    _offset = 0;
                }
            }

            var count = Math.Min(buffer.Length, _pending.Length - _offset);
            _pending.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// The terminal of a demo container: it reads the HTTP head of the exec start, answers 101 and then behaves like a small shell (a prompt, the
    /// typed characters echoed, a few commands: ls, pwd, whoami, hostname, echo, date, exit).
    /// </summary>
    private sealed class DemoShellStream : Stream
    {
        private readonly DemoEngine _engine;
        private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
        private readonly ChannelStream _reader;
        private readonly StringBuilder _head = new();
        private readonly StringBuilder _line = new();
        private bool _upgraded;
        private string _container = "demo";
        private MemoryStream? _direct;

        public DemoShellStream(DemoEngine engine)
        {
            _engine = engine;
            _reader = new ChannelStream(_output.Reader);
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => _direct is { } direct ? direct.Read(buffer, offset, count) : _reader.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _direct is { } direct ? direct.ReadAsync(buffer, cancellationToken) : _reader.ReadAsync(buffer, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count) => Take(Encoding.UTF8.GetString(buffer, offset, count));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Take(Encoding.UTF8.GetString(buffer.Span));
            return ValueTask.CompletedTask;
        }

        private string Prompt => $"\u001b[1;32m{_container}\u001b[0m:\u001b[1;34m/app\u001b[0m# ";

        private void Take(string text)
        {
            if (!_upgraded)
            {
                _head.Append(text);
                var all = _head.ToString();
                var end = all.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end < 0)
                {
                    return;
                }

                var path = all.Split(' ', 3)[1];
                var execId = path.Split('/').ElementAtOrDefault(2) ?? "";
                lock (_engine._gate)
                {
                    _container = _engine._execs.GetValueOrDefault(execId, "demo");
                }

                _upgraded = true;
                if (_engine.RunCommandExec(execId) is { } answer)
                {
                    // a command without a terminal: its framed output, then the end
                    _direct = new MemoryStream([.. "HTTP/1.1 101 UPGRADED\r\nContent-Type: application/vnd.docker.multiplexed-stream\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"u8, .. answer]);
                    return;
                }

                _output.Writer.TryWrite("HTTP/1.1 101 UPGRADED\r\nContent-Type: application/vnd.docker.raw-stream\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n");
                _output.Writer.TryWrite(Prompt);
                // the body (the JSON of the start) follows the head and is not typed input
                return;
            }

            if (text.StartsWith('{'))
            {
                return;
            }

            foreach (var c in text)
            {
                switch (c)
                {
                    case '\r':
                    case '\n':
                        _output.Writer.TryWrite("\r\n");
                        Run(_line.ToString().Trim());
                        _line.Clear();
                        break;
                    case '\u007f':
                    case '\b':
                        if (_line.Length > 0)
                        {
                            _line.Length--;
                            _output.Writer.TryWrite("\b \b");
                        }

                        break;
                    case '\u0003':
                        _line.Clear();
                        _output.Writer.TryWrite("^C\r\n" + Prompt);
                        break;
                    default:
                        if (!char.IsControl(c))
                        {
                            _line.Append(c);
                            _output.Writer.TryWrite(c.ToString());
                        }

                        break;
                }
            }
        }

        private void Run(string command)
        {
            var answer = command switch
            {
                "" => "",
                "exit" => null,
                "ls" => "appsettings.json  Shop.Api.dll  uploads  wwwroot\r\n",
                "pwd" => "/app\r\n",
                "whoami" => "root\r\n",
                "hostname" => _container + "\r\n",
                "date" => AppClock.UtcNow.ToString("ddd MMM d HH:mm:ss 'UTC' yyyy", CultureInfo.InvariantCulture) + "\r\n",
                _ when command.StartsWith("echo ", StringComparison.Ordinal) => command[5..] + "\r\n",
                _ => $"sh: {command.Split(' ')[0]}: not found\r\n",
            };
            if (answer is null)
            {
                _output.Writer.TryWrite("exit\r\n");
                _output.Writer.TryComplete();
                return;
            }

            _output.Writer.TryWrite(answer + Prompt);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _output.Writer.TryComplete();
            base.Dispose(disposing);
        }
    }
}
