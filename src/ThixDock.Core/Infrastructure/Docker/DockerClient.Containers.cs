using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ThixDock.Core.Models;

namespace ThixDock.Core.Infrastructure.Docker;

/// <summary>The calls of the containers: list, inspect, start, stop …, create, logs, stats, the terminal (exec).</summary>
internal sealed partial class DockerClient
{
    public async Task<List<ContainerInfo>> ListContainersAsync(CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync("containers/json?all=true", cancellationToken);
        return document.RootElement.EnumerateArray().Select(ReadContainer).ToList();
    }

    internal static ContainerInfo ReadContainer(JsonElement element)
    {
        var name = element.Strings("Names").FirstOrDefault() ?? element.Str("Name");
        return new ContainerInfo
        {
            Id = element.Str("Id"),
            Name = name.TrimStart('/'),
            Image = element.Str("Image"),
            ImageId = element.Str("ImageID"),
            Command = element.Str("Command"),
            Created = element.UnixTime("Created"),
            State = ParseState(element.Str("State")),
            Status = element.Str("Status"),
            Ports = element.Arr("Ports")
                .Select(port => new PublishedPort(port.Str("IP"), port.Int("PublicPort"), port.Int("PrivatePort"), port.Str("Type") is { Length: > 0 } type ? type : "tcp"))
                // Docker lists a port once per address family (0.0.0.0 and ::): once is enough
                .DistinctBy(port => (port.HostPort, port.ContainerPort, port.Protocol))
                .OrderBy(port => port.ContainerPort)
                .ToList(),
            Labels = element.Map("Labels"),
            Networks = element.Obj("NetworkSettings").Keys("Networks"),
            Volumes = element.Arr("Mounts").Where(mount => mount.Str("Type") == "volume").Select(mount => mount.Str("Name")).Where(name => name.Length > 0).ToList(),
        };
    }

    internal static ContainerState ParseState(string state) => state.ToLowerInvariant() switch
    {
        "running" => ContainerState.Running,
        "paused" => ContainerState.Paused,
        "restarting" => ContainerState.Restarting,
        "removing" => ContainerState.Removing,
        "exited" => ContainerState.Exited,
        "dead" => ContainerState.Dead,
        _ => ContainerState.Created,
    };

    public async Task<ContainerDetails> InspectContainerAsync(string id, CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync($"containers/{Escape(id)}/json", cancellationToken);
        var root = document.RootElement;
        var state = root.Obj("State");
        var config = root.Obj("Config");
        var host = root.Obj("HostConfig");
        var settings = root.Obj("NetworkSettings");
        var ports = new List<PublishedPort>();
        if (settings.Prop("Ports") is { ValueKind: JsonValueKind.Object } portMap)
        {
            foreach (var port in portMap.EnumerateObject())
            {
                var (number, protocol) = SplitPort(port.Name);
                if (port.Value.ValueKind != JsonValueKind.Array || port.Value.GetArrayLength() == 0)
                {
                    ports.Add(new PublishedPort("", 0, number, protocol));
                    continue;
                }

                foreach (var binding in port.Value.EnumerateArray())
                {
                    ports.Add(new PublishedPort(binding.Str("HostIp"), int.TryParse(binding.Str("HostPort"), out var hostPort) ? hostPort : 0, number, protocol));
                }
            }
        }

        var restart = host.Obj("RestartPolicy").Str("Name") switch
        {
            "always" => RestartPolicy.Always,
            "unless-stopped" => RestartPolicy.UnlessStopped,
            "on-failure" => RestartPolicy.OnFailure,
            _ => RestartPolicy.No,
        };
        var info = new ContainerInfo
        {
            Id = root.Str("Id"),
            Name = root.Str("Name").TrimStart('/'),
            Image = config.Str("Image"),
            ImageId = root.Str("Image"),
            Command = new[] { root.Str("Path"), root.CommandLine("Args") }.Where(part => part.Length > 0).Aggregate("", (line, part) => line.Length == 0 ? part : line + " " + part),
            Created = root.Time("Created") ?? DateTimeOffset.MinValue,
            State = ParseState(state.Str("Status")),
            Status = StatusText(state),
            Ports = ports.DistinctBy(port => (port.HostPort, port.ContainerPort, port.Protocol)).OrderBy(port => port.ContainerPort).ToList(),
            Labels = config.Map("Labels"),
            Networks = settings.Keys("Networks"),
        };
        return new ContainerDetails
        {
            Info = info,
            StartedAt = state.Time("StartedAt"),
            FinishedAt = state.Time("FinishedAt"),
            ExitCode = state.Int("ExitCode"),
            Error = state.Str("Error"),
            OomKilled = state.Bool("OOMKilled"),
            RestartCount = root.Int("RestartCount"),
            Pid = state.Int("Pid"),
            Tty = config.Bool("Tty"),
            Hostname = config.Str("Hostname"),
            WorkingDirectory = config.Str("WorkingDir"),
            User = config.Str("User"),
            Entrypoint = config.CommandLine("Entrypoint"),
            Platform = root.Str("Platform"),
            Restart = restart,
            AutoRemove = host.Bool("AutoRemove"),
            Privileged = host.Bool("Privileged"),
            MemoryLimit = host.Long("Memory"),
            Cpus = host.Long("NanoCpus") / 1e9,
            Environment = config.Strings("Env").Select(SplitVariable).ToList(),
            Mounts = root.Arr("Mounts").Select(mount => new ContainerMount(mount.Str("Type"), mount.Str("Name"), mount.Str("Source"), mount.Str("Destination"), !mount.Bool("RW"))).ToList(),
            Networks = settings.Prop("Networks") is { ValueKind: JsonValueKind.Object } networks
                ? networks.EnumerateObject().Select(network => new ContainerNetwork(network.Name, network.Value.Str("IPAddress"), network.Value.Str("Gateway"), network.Value.Str("MacAddress"))).ToList()
                : [],
            Json = Indented(root),
        };
    }

    /// <summary>The state of an inspect in the words of "docker ps" ("Up", "Exited (1)").</summary>
    private static string StatusText(JsonElement state)
    {
        var status = state.Str("Status");
        var health = state.Obj("Health").Str("Status");
        return status switch
        {
            "running" => health.Length > 0 ? $"Up ({(health == "starting" ? "health: starting" : health)})" : "Up",
            "exited" => $"Exited ({state.Int("ExitCode")})",
            "paused" => "Up (Paused)",
            _ => status.Length > 0 ? char.ToUpperInvariant(status[0]) + status[1..] : "",
        };
    }

    internal static (int Number, string Protocol) SplitPort(string port)
    {
        var slash = port.IndexOf('/', StringComparison.Ordinal);
        var number = int.TryParse(slash >= 0 ? port[..slash] : port, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;
        return (number, slash >= 0 ? port[(slash + 1)..] : "tcp");
    }

    internal static EnvironmentVariable SplitVariable(string entry)
    {
        var equals = entry.IndexOf('=', StringComparison.Ordinal);
        return equals < 0 ? new EnvironmentVariable(entry, "") : new EnvironmentVariable(entry[..equals], entry[(equals + 1)..]);
    }

    public Task StartContainerAsync(string id, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, $"containers/{Escape(id)}/start", cancellationToken);

    public Task StopContainerAsync(string id, int timeoutSeconds, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, $"containers/{Escape(id)}/stop?t={timeoutSeconds}", cancellationToken, TimeSpan.FromSeconds(timeoutSeconds + 30));

    public Task RestartContainerAsync(string id, int timeoutSeconds, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, $"containers/{Escape(id)}/restart?t={timeoutSeconds}", cancellationToken, TimeSpan.FromSeconds(timeoutSeconds + 30));

    public Task KillContainerAsync(string id, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, $"containers/{Escape(id)}/kill", cancellationToken);

    public Task PauseContainerAsync(string id, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, $"containers/{Escape(id)}/pause", cancellationToken);

    public Task UnpauseContainerAsync(string id, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, $"containers/{Escape(id)}/unpause", cancellationToken);

    public Task RemoveContainerAsync(string id, bool force, bool removeVolumes, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Delete, $"containers/{Escape(id)}?force={(force ? "true" : "false")}&v={(removeVolumes ? "true" : "false")}", cancellationToken, TimeSpan.FromMinutes(2));

    public Task RenameContainerAsync(string id, string name, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, $"containers/{Escape(id)}/rename?name={Escape(name)}", cancellationToken);

    /// <summary>docker create: the body is built by the business layer (ContainerService.CreateBody); returns the id of the new container.</summary>
    public async Task<string> CreateContainerAsync(string name, JsonObject body, CancellationToken cancellationToken)
    {
        var path = name.Length > 0 ? $"containers/create?name={Escape(name)}" : "containers/create";
        using var document = await SendJsonAsync(HttpMethod.Post, path, body, cancellationToken);
        return document.RootElement.Str("Id");
    }

    /// <summary>
    /// docker container prune: every stopped container but the helpers of ThixDock (label thixdock.helper=true) – a helper is created and never
    /// started while a volume is read, and its owner (perhaps another ThixDock) removes it.
    /// </summary>
    public async Task<PruneResult> PruneContainersAsync(CancellationToken cancellationToken)
    {
        var filters = Escape("""{"label!":["thixdock.helper=true"]}""");
        using var document = await SendJsonAsync(HttpMethod.Post, $"containers/prune?filters={filters}", null, cancellationToken, TimeSpan.FromMinutes(5));
        return new PruneResult(document.RootElement.Arr("ContainersDeleted").Count(), document.RootElement.Long("SpaceReclaimed"));
    }

    /// <summary>
    /// docker logs: the last <paramref name="tail"/> lines (0: all), then – with <paramref name="follow"/> – every new one until the token ends it.
    /// Without a terminal (Tty) Docker frames stdout and stderr (8 bytes: stream, 0, 0, 0, length); with one it sends the plain text.
    /// With <paramref name="since"/> only the lines from that moment on (a container that starts again: what it writes now).
    /// </summary>
    public async Task ReadLogsAsync(string id, int tail, bool tty, bool follow, Action<IReadOnlyList<LogLine>> onLines, CancellationToken cancellationToken,
        DateTimeOffset? since = null)
    {
        var path = $"containers/{Escape(id)}/logs?stdout=true&stderr=true&timestamps=true&follow={(follow ? "true" : "false")}&tail={(tail > 0 ? tail.ToString(CultureInfo.InvariantCulture) : "all")}";
        if (since is { } from)
        {
            path += $"&since={UnixTime(from)}";
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var splitter = new LogSplitter();
        if (tty)
        {
            var buffer = new byte[16384];
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                Deliver(splitter.Add(buffer.AsSpan(0, read), isError: false), onLines);
            }
        }
        else
        {
            var header = new byte[8];
            while (await ReadExactlyAsync(stream, header, cancellationToken))
            {
                var length = (header[4] << 24) | (header[5] << 16) | (header[6] << 8) | header[7];
                var frame = new byte[length];
                if (!await ReadExactlyAsync(stream, frame, cancellationToken))
                {
                    break;
                }

                Deliver(splitter.Add(frame, isError: header[0] == 2), onLines);
            }
        }

        Deliver(splitter.Flush(), onLines);
    }

    /// <summary>A moment as the Engine API takes it in "since": seconds since 1970 with nine digits of fraction ("1764513120.250000000").</summary>
    internal static string UnixTime(DateTimeOffset time)
    {
        var ticks = time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        var seconds = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out var rest);
        return $"{seconds.ToString(CultureInfo.InvariantCulture)}.{(rest * 100).ToString("D9", CultureInfo.InvariantCulture)}";
    }

    private static void Deliver(List<LogLine> lines, Action<IReadOnlyList<LogLine>> onLines)
    {
        if (lines.Count > 0)
        {
            onLines(lines);
        }
    }

    private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    /// <summary>One measurement (Docker takes two samples a second apart, so the CPU share is there).</summary>
    public async Task<ContainerStats> GetStatsAsync(string id, CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync($"containers/{Escape(id)}/stats?stream=false", cancellationToken);
        return ReadStats(document.RootElement);
    }

    /// <summary>docker stats: a measurement about every second until the token ends it.</summary>
    public async Task WatchStatsAsync(string id, Action<ContainerStats> onStats, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"containers/{Escape(id)}/stats?stream=true");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await foreach (var element in JsonObjectsAsync(stream, cancellationToken))
        {
            onStats(ReadStats(element));
        }
    }

    /// <summary>The numbers of "docker stats" from the raw measurement (cgroup v1 and v2).</summary>
    internal static ContainerStats ReadStats(JsonElement root)
    {
        var cpu = root.Obj("cpu_stats");
        var previous = root.Obj("precpu_stats");
        var cpuDelta = cpu.Obj("cpu_usage").Double("total_usage") - previous.Obj("cpu_usage").Double("total_usage");
        var systemDelta = cpu.Double("system_cpu_usage") - previous.Double("system_cpu_usage");
        var cpus = cpu.Int("online_cpus") is > 0 and var online ? online : Math.Max(1, cpu.Obj("cpu_usage").Arr("percpu_usage").Count());
        var cpuPercent = cpuDelta > 0 && systemDelta > 0 ? cpuDelta / systemDelta * cpus * 100 : 0;

        var memory = root.Obj("memory_stats");
        var details = memory.Obj("stats");
        // like docker stats: the page cache that can be dropped does not count
        var cache = details.Long("inactive_file") is > 0 and var inactive ? inactive : details.Long("total_inactive_file");
        var usage = Math.Max(0, memory.Long("usage") - cache);

        long received = 0, sent = 0;
        if (root.Prop("networks") is { ValueKind: JsonValueKind.Object } networks)
        {
            foreach (var network in networks.EnumerateObject())
            {
                received += network.Value.Long("rx_bytes");
                sent += network.Value.Long("tx_bytes");
            }
        }

        long blockRead = 0, blockWritten = 0;
        foreach (var entry in root.Obj("blkio_stats").Arr("io_service_bytes_recursive"))
        {
            switch (entry.Str("op").ToLowerInvariant())
            {
                case "read":
                    blockRead += entry.Long("value");
                    break;
                case "write":
                    blockWritten += entry.Long("value");
                    break;
            }
        }

        return new ContainerStats
        {
            Read = root.Time("read") ?? DateTimeOffset.UtcNow,
            CpuPercent = Math.Round(cpuPercent, 2),
            MemoryUsage = usage,
            MemoryLimit = memory.Long("limit"),
            NetworkReceived = received,
            NetworkSent = sent,
            BlockRead = blockRead,
            BlockWritten = blockWritten,
            Processes = root.Obj("pids_stats").Int("current"),
        };
    }

    /// <summary>docker exec: prepares a process in the container (with a terminal); returns the id of the exec.</summary>
    public async Task<string> CreateExecAsync(string containerId, IReadOnlyList<string> command, bool tty, IReadOnlyList<string>? environment, CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["AttachStdin"] = true,
            ["AttachStdout"] = true,
            ["AttachStderr"] = true,
            ["Tty"] = tty,
            ["Cmd"] = new JsonArray(command.Select(part => (JsonNode)JsonValue.Create(part)!).ToArray()),
        };
        if (environment is { Count: > 0 })
        {
            body["Env"] = new JsonArray(environment.Select(entry => (JsonNode)JsonValue.Create(entry)!).ToArray());
        }

        using var document = await SendJsonAsync(HttpMethod.Post, $"containers/{Escape(containerId)}/exec", body, cancellationToken);
        return document.RootElement.Str("Id");
    }

    /// <summary>Starts a prepared exec and hands over the connection: what is written goes to the process, what it prints comes back.</summary>
    public Task<Stream> StartExecAsync(string execId, bool tty, CancellationToken cancellationToken) =>
        HijackAsync($"exec/{Escape(execId)}/start", new JsonObject { ["Detach"] = false, ["Tty"] = tty }, cancellationToken);

    public Task ResizeExecAsync(string execId, int columns, int rows, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, $"exec/{Escape(execId)}/resize?h={rows}&w={columns}", cancellationToken);

    /// <summary>The exit code of an exec that ended (null while it runs).</summary>
    public async Task<int?> ExecExitCodeAsync(string execId, CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync($"exec/{Escape(execId)}/json", cancellationToken);
        return document.RootElement.Bool("Running") ? null : document.RootElement.Int("ExitCode");
    }
}

/// <summary>Turns chunks of log text into lines ("2026-11-30T14:32:01.123456789Z text"); a line cut between two chunks waits for its end.</summary>
internal sealed class LogSplitter
{
    private readonly StringBuilder _out = new();
    private readonly StringBuilder _error = new();
    private readonly Decoder _outDecoder = Encoding.UTF8.GetDecoder();
    private readonly Decoder _errorDecoder = Encoding.UTF8.GetDecoder();

    public List<LogLine> Add(ReadOnlySpan<byte> bytes, bool isError)
    {
        var pending = isError ? _error : _out;
        var decoder = isError ? _errorDecoder : _outDecoder;
        var chars = new char[decoder.GetCharCount(bytes, flush: false)];
        decoder.GetChars(bytes, chars, flush: false);
        pending.Append(chars);
        var lines = new List<LogLine>();
        var text = pending.ToString();
        var start = 0;
        int newline;
        while ((newline = text.IndexOf('\n', start)) >= 0)
        {
            lines.Add(Parse(text[start..newline].TrimEnd('\r'), isError));
            start = newline + 1;
        }

        pending.Clear().Append(text, start, text.Length - start);
        return lines;
    }

    public List<LogLine> Flush()
    {
        var lines = new List<LogLine>();
        if (_out.Length > 0)
        {
            lines.Add(Parse(_out.ToString(), false));
            _out.Clear();
        }

        if (_error.Length > 0)
        {
            lines.Add(Parse(_error.ToString(), true));
            _error.Clear();
        }

        return lines;
    }

    internal static LogLine Parse(string line, bool isError)
    {
        var space = line.IndexOf(' ', StringComparison.Ordinal);
        if (space is > 18 and < 40 && line[4] == '-' && line[10] == 'T' &&
            DateTimeOffset.TryParse(line[..space], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
        {
            return new LogLine(time, line[(space + 1)..], isError);
        }

        return new LogLine(null, line, isError);
    }
}
