using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The containers of the chosen engine: list, details, start, stop, restart, pause, kill, remove, rename, run (from a RunSpec: pull when needed,
/// create, start), logs, stats, the terminal, the clean-up. Every change checks <see cref="AccessGuard.EnsureWritable"/> first.
/// </summary>
public static partial class ContainerService
{
    /// <summary>Tells the terminal's program its size (columns and rows of the view).</summary>
    public static Task ResizeTerminalAsync(ContainerTerminal terminal, int columns, int rows, CancellationToken cancellationToken = default) =>
        EngineService.UseAsync(client => client.ResizeExecAsync(terminal.ExecId, columns, rows, cancellationToken), cancellationToken);

    public const int MaxNameLength = 128;

    /// <summary>The containers of the engine (without the helpers of ThixDock: <see cref="VolumeService.HelperLabel"/>).</summary>
    public static async Task<List<ContainerInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        var containers = await EngineService.UseAsync(client => client.ListContainersAsync(cancellationToken), cancellationToken);
        return containers.Where(container => !VolumeService.IsHelper(container)).ToList();
    }

    public static Task<ContainerDetails> GetAsync(string id, CancellationToken cancellationToken = default) =>
        EngineService.UseAsync(client => client.InspectContainerAsync(id, cancellationToken), cancellationToken);

    public static Task StartAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default) =>
        ForEachAsync(ids, (client, id) => client.StartContainerAsync(id, cancellationToken), cancellationToken);

    public static Task StopAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
    {
        var timeout = SettingsService.Get().StopTimeoutSeconds;
        return ForEachAsync(ids, (client, id) => client.StopContainerAsync(id, timeout, cancellationToken), cancellationToken);
    }

    public static Task RestartAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
    {
        var timeout = SettingsService.Get().StopTimeoutSeconds;
        return ForEachAsync(ids, (client, id) => client.RestartContainerAsync(id, timeout, cancellationToken), cancellationToken);
    }

    public static Task PauseAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default) =>
        ForEachAsync(ids, (client, id) => client.PauseContainerAsync(id, cancellationToken), cancellationToken);

    public static Task UnpauseAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default) =>
        ForEachAsync(ids, (client, id) => client.UnpauseContainerAsync(id, cancellationToken), cancellationToken);

    public static Task KillAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default) =>
        ForEachAsync(ids, (client, id) => client.KillContainerAsync(id, cancellationToken), cancellationToken);

    /// <summary>Removes containers (running ones too: they are stopped first); with <paramref name="removeVolumes"/> also their anonymous volumes.</summary>
    public static Task RemoveAsync(IReadOnlyList<string> ids, bool removeVolumes = false, CancellationToken cancellationToken = default) =>
        ForEachAsync(ids, (client, id) => client.RemoveContainerAsync(id, force: true, removeVolumes, cancellationToken), cancellationToken);

    public static async Task RenameAsync(string id, string name, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        name = CheckName(name, required: true);
        await EngineService.UseAsync(client => client.RenameContainerAsync(id, name, cancellationToken), cancellationToken);
    }

    /// <summary>docker container prune: every stopped container.</summary>
    public static async Task<PruneResult> PruneAsync(CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        return await EngineService.UseAsync(client => client.PruneContainersAsync(cancellationToken), cancellationToken);
    }

    private static async Task ForEachAsync(IReadOnlyList<string> ids, Func<DockerClient, string, Task> action, CancellationToken cancellationToken)
    {
        AccessGuard.EnsureWritable();
        if (ids.Count == 0)
        {
            throw new BusinessException(T("Bitte zuerst einen Container wählen.", "Please choose a container first."));
        }

        var failures = new List<string>();
        foreach (var id in ids.Distinct())
        {
            try
            {
                await EngineService.UseAsync(client => action(client, id), cancellationToken);
            }
            catch (BusinessException exception) when (ids.Count > 1)
            {
                failures.Add(exception.Message);
            }
        }

        if (failures.Count > 0)
        {
            throw new BusinessException(failures.Count == 1 ? failures[0] : F("{0} von {1} Containern: {2}", "{0} of {1} containers: {2}", failures.Count, ids.Count, failures[0]));
        }
    }

    // ---- Run ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// docker run: checks the spec, pulls the image when it is not there (or always, when asked), creates the container and starts it.
    /// Returns the id of the new container.
    /// </summary>
    public static async Task<string> RunAsync(RunSpec spec, IProgress<PullProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        spec = Validate(spec);
        var images = await ImageService.ListAsync(cancellationToken);
        var reference = ImageService.Normalize(spec.Image);
        var present = images.Any(image => image.Tags.Any(tag => ImageService.Normalize(tag) == reference) || image.Id == spec.Image || image.ShortId == spec.Image);
        if (spec.PullAlways || !present)
        {
            await ImageService.PullAsync(spec.Image, progress, cancellationToken);
        }

        var body = CreateBody(spec, EngineService.Current);
        var id = await EngineService.UseAsync(client => client.CreateContainerAsync(spec.Name, body, cancellationToken), cancellationToken);
        try
        {
            await EngineService.UseAsync(client => client.StartContainerAsync(id, cancellationToken), cancellationToken);
        }
        catch (BusinessException exception)
        {
            throw new BusinessException(F("Der Container wurde angelegt, startet aber nicht: {0}", "The container was created but does not start: {0}", exception.Message));
        }

        return id;
    }

    /// <summary>Checks a spec and returns it cleaned (trimmed, empty rows left out). <paramref name="forTemplate"/>: the image is still required, the rest as for a run.</summary>
    public static RunSpec Validate(RunSpec spec, bool forTemplate = false)
    {
        var image = ImageService.CheckReference(spec.Image, nameof(RunSpec.Image));
        var name = CheckName(spec.Name, required: false);
        var ports = new List<PortMapping>();
        foreach (var port in spec.Ports.Where(port => port.ContainerPort != 0 || port.HostPort != 0))
        {
            if (port.ContainerPort is < 1 or > 65535 || port.HostPort is < 0 or > 65535)
            {
                throw new BusinessException(T("Ports liegen zwischen 1 und 65535.", "Ports are between 1 and 65535."), nameof(RunSpec.Ports));
            }

            var protocol = port.Protocol.Trim().ToLowerInvariant();
            if (protocol is not ("tcp" or "udp" or "sctp"))
            {
                throw new BusinessException(T("Das Protokoll ist tcp oder udp.", "The protocol is tcp or udp."), nameof(RunSpec.Ports));
            }

            var hostIp = port.HostIp.Trim();
            if (hostIp.Length > 0 && !System.Net.IPAddress.TryParse(hostIp, out _))
            {
                throw new BusinessException(F("„{0}“ ist keine IP-Adresse.", "“{0}” is not an IP address.", hostIp), nameof(RunSpec.Ports));
            }

            ports.Add(port with { Protocol = protocol, HostIp = hostIp });
        }

        var duplicate = ports.Where(port => port.HostPort > 0).GroupBy(port => (port.HostIp, port.HostPort, port.Protocol)).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
        {
            throw new BusinessException(F("Der Port {0} ist zweimal vergeben.", "The port {0} is used twice.", duplicate.Key.HostPort), nameof(RunSpec.Ports));
        }

        var environment = new List<EnvironmentVariable>();
        foreach (var variable in spec.Environment.Where(variable => variable.Name.Trim().Length > 0 || variable.Value.Length > 0))
        {
            var variableName = variable.Name.Trim();
            if (!VariableName().IsMatch(variableName))
            {
                throw new BusinessException(F("„{0}“ ist kein gültiger Name für eine Variable (Buchstaben, Ziffern, „_“, „.“, „-“).", "“{0}” is not a valid name for a variable (letters, digits, “_”, “.”, “-”).", variableName), nameof(RunSpec.Environment));
            }

            environment.Add(new EnvironmentVariable(variableName, variable.Value));
        }

        var mounts = new List<MountSpec>();
        foreach (var mount in spec.Mounts.Where(mount => mount.Source.Trim().Length > 0 || mount.Target.Trim().Length > 0))
        {
            var source = mount.Source.Trim();
            var target = mount.Target.Trim();
            if (source.Length == 0 || target.Length == 0)
            {
                throw new BusinessException(T("Ein Volume braucht eine Quelle und ein Ziel im Container.", "A volume needs a source and a target in the container."), nameof(RunSpec.Mounts));
            }

            if (!target.StartsWith('/'))
            {
                throw new BusinessException(F("Das Ziel „{0}“ muss ein absoluter Pfad im Container sein (z. B. /data).", "The target “{0}” must be an absolute path in the container (e.g. /data).", target), nameof(RunSpec.Mounts));
            }

            if (mount.Kind == MountKind.Volume && !VolumeService.IsValidName(source))
            {
                throw new BusinessException(F("„{0}“ ist kein gültiger Volume-Name (mindestens 2 Zeichen).", "“{0}” is not a valid volume name (at least 2 characters).", source), nameof(RunSpec.Mounts));
            }

            // Docker reads a source that is no absolute path as the name of a volume: "data" would become an empty new volume, not the folder
            if (mount.Kind == MountKind.Bind && !IsAbsoluteHostPath(source))
            {
                throw new BusinessException(F("Der Ordner „{0}“ muss ein absoluter Pfad auf dem Rechner der Engine sein (z. B. /srv/data, unter Windows auch C:\\Daten).", "The folder “{0}” must be an absolute path on the engine's computer (e.g. /srv/data, on Windows also C:\\Data).", source), nameof(RunSpec.Mounts));
            }

            mounts.Add(mount with { Source = source, Target = target });
        }

        if (spec.MemoryMegabytes is < 0 or > 1_048_576 || (spec.MemoryMegabytes is > 0 and < 6))
        {
            throw new BusinessException(T("Der Arbeitsspeicher liegt bei mindestens 6 MB.", "The memory is at least 6 MB."), nameof(RunSpec.MemoryMegabytes));
        }

        if (spec.Cpus is < 0 or > 512)
        {
            throw new BusinessException(T("Bitte eine CPU-Zahl zwischen 0 und 512.", "Please enter a number of CPUs between 0 and 512."), nameof(RunSpec.Cpus));
        }

        if (spec.AutoRemove && spec.Restart != RestartPolicy.No)
        {
            throw new BusinessException(T("Ein Container, der sich nach dem Stopp entfernt, kann nicht automatisch neu starten.", "A container that removes itself after stopping cannot restart automatically."), nameof(RunSpec.Restart));
        }

        // a command or entry point that does not split is an error at its field
        try
        {
            CommandLine.Split(spec.Command);
        }
        catch (BusinessException exception)
        {
            throw new BusinessException(exception.Message, nameof(RunSpec.Command));
        }

        try
        {
            CommandLine.Split(spec.Entrypoint);
        }
        catch (BusinessException exception)
        {
            throw new BusinessException(exception.Message, nameof(RunSpec.Entrypoint));
        }

        var labels = spec.Labels.Where(label => label.Name.Trim().Length > 0).Select(label => new EnvironmentVariable(label.Name.Trim(), label.Value)).ToList();
        return spec with
        {
            Image = image,
            Name = name,
            Command = spec.Command.Trim(),
            Entrypoint = spec.Entrypoint.Trim(),
            WorkingDirectory = spec.WorkingDirectory.Trim(),
            User = spec.User.Trim(),
            Hostname = spec.Hostname.Trim(),
            Network = spec.Network.Trim(),
            Ports = ports,
            Environment = environment,
            Mounts = mounts,
            Labels = labels,
        };
    }

    /// <summary>A container name: letters, digits, "_", ".", "-" (starting with a letter or digit); empty when not required.</summary>
    public static string CheckName(string name, bool required)
    {
        name = name.Trim().TrimStart('/');
        if (name.Length == 0)
        {
            if (required)
            {
                throw new BusinessException(T("Bitte einen Namen angeben.", "Please enter a name."), nameof(RunSpec.Name));
            }

            return "";
        }

        if (name.Length > MaxNameLength || !ContainerName().IsMatch(name))
        {
            throw new BusinessException(T("Ein Containername beginnt mit einem Buchstaben oder einer Ziffer, hat mindestens 2 Zeichen und enthält nur Buchstaben, Ziffern, „_“, „.“ und „-“.", "A container name starts with a letter or a digit, has at least 2 characters and contains only letters, digits, “_”, “.” and “-”."), nameof(RunSpec.Name));
        }

        return name;
    }

    /// <summary>
    /// The body of "docker create" for a checked spec (the JSON of the Engine API) for <paramref name="engine"/>: on the ThixDock engine of Windows a
    /// folder of a drive becomes its path in WSL (C:\src → /mnt/c/src), as Docker Desktop does it for its own engine. Every other engine gets the
    /// folder as it is (Docker Desktop translates it itself, another computer has its own paths).
    /// </summary>
    internal static JsonObject CreateBody(RunSpec spec, EngineTarget? engine = null)
    {
        var translate = SeesDrivesUnderMnt(engine);
        var exposed = new JsonObject();
        var bindings = new JsonObject();
        foreach (var port in spec.Ports)
        {
            var key = $"{port.ContainerPort}/{port.Protocol}";
            exposed[key] = new JsonObject();
            var list = bindings[key] as JsonArray ?? [];
            list.Add(new JsonObject { ["HostIp"] = port.HostIp, ["HostPort"] = port.HostPort > 0 ? port.HostPort.ToString(CultureInfo.InvariantCulture) : "" });
            bindings[key] = list;
        }

        var host = new JsonObject
        {
            ["PortBindings"] = bindings,
            ["Binds"] = new JsonArray(spec.Mounts.Select(mount => (JsonNode)$"{HostSource(mount, translate)}:{mount.Target}{(mount.ReadOnly ? ":ro" : "")}").ToArray()),
            ["RestartPolicy"] = new JsonObject
            {
                ["Name"] = spec.Restart switch
                {
                    RestartPolicy.Always => "always",
                    RestartPolicy.UnlessStopped => "unless-stopped",
                    RestartPolicy.OnFailure => "on-failure",
                    _ => "no",
                },
            },
            ["AutoRemove"] = spec.AutoRemove,
            ["Privileged"] = spec.Privileged,
        };
        if (spec.Network.Length > 0)
        {
            host["NetworkMode"] = spec.Network;
        }

        if (spec.MemoryMegabytes > 0)
        {
            host["Memory"] = spec.MemoryMegabytes * 1024L * 1024L;
        }

        if (spec.Cpus > 0)
        {
            host["NanoCpus"] = (long)(spec.Cpus * 1_000_000_000);
        }

        var labels = new JsonObject();
        foreach (var label in spec.Labels)
        {
            labels[label.Name] = label.Value;
        }

        var body = new JsonObject
        {
            ["Image"] = spec.Image,
            ["Env"] = new JsonArray(spec.Environment.Select(variable => (JsonNode)$"{variable.Name}={variable.Value}").ToArray()),
            ["ExposedPorts"] = exposed,
            ["Labels"] = labels,
            ["Tty"] = spec.Interactive,
            ["OpenStdin"] = spec.Interactive,
            ["HostConfig"] = host,
        };
        if (spec.Command.Length > 0)
        {
            body["Cmd"] = new JsonArray(CommandLine.Split(spec.Command).Select(part => (JsonNode)part).ToArray());
        }

        if (spec.Entrypoint.Length > 0)
        {
            body["Entrypoint"] = new JsonArray(CommandLine.Split(spec.Entrypoint).Select(part => (JsonNode)part).ToArray());
        }

        if (spec.WorkingDirectory.Length > 0)
        {
            body["WorkingDir"] = spec.WorkingDirectory;
        }

        if (spec.User.Length > 0)
        {
            body["User"] = spec.User;
        }

        if (spec.Hostname.Length > 0)
        {
            body["Hostname"] = spec.Hostname;
        }

        return body;
    }

    /// <summary>
    /// True for the ThixDock engine of Windows (dockerd in WSL): it sees the drives of Windows under /mnt and takes no "C:\…" in a bind. Not for a
    /// connection to another computer, Docker Desktop or the ThixDock engine of macOS (Colima mounts the folders of the Mac as they are).
    /// </summary>
    internal static bool SeesDrivesUnderMnt(EngineTarget? engine) =>
        engine is { Source: EngineSource.ThixEngine, Endpoint.Kind: EndpointKind.Wsl };

    /// <summary>The source of a bind as the engine takes it: a drive folder in its WSL path where the engine needs that.</summary>
    private static string HostSource(MountSpec mount, bool translate) =>
        translate && mount.Kind == MountKind.Bind && WslPaths.ToWsl(mount.Source) is { } wslPath ? wslPath : mount.Source;

    /// <summary>The spec of an existing container ("Als Vorlage speichern", "Duplizieren"): image, ports, variables, volumes … without its name.</summary>
    public static RunSpec SpecOf(ContainerDetails details) => SpecOf(details, EngineService.Current);

    /// <summary>
    /// The spec of a container of <paramref name="engine"/>: on the ThixDock engine of Windows a folder under /mnt/&lt;drive&gt; is shown as the folder
    /// of Windows again (/mnt/c/src → C:\src), the way it was given.
    /// </summary>
    internal static RunSpec SpecOf(ContainerDetails details, EngineTarget? engine) => new()
    {
        Image = details.Info.Image,
        Command = "",
        WorkingDirectory = "",
        User = details.User,
        Ports = ConfiguredPorts(details),
        // the variables of the image come again from the image
        Environment = details.Environment.Where(variable => variable.Name != "PATH").ToList(),
        Mounts = details.Mounts.Where(mount => mount.Type is "volume" or "bind" && mount.Name.Length + mount.Source.Length > 0)
            .Select(mount => new MountSpec
            {
                Kind = mount.Type == "bind" ? MountKind.Bind : MountKind.Volume,
                Source = mount.Type == "bind" ? ShownSource(mount.Source, engine) : mount.Name,
                Target = mount.Destination,
                ReadOnly = mount.ReadOnly,
            })
            .Where(mount => mount.Kind == MountKind.Bind || !(mount.Source.Length == 64 && mount.Source.All(char.IsAsciiHexDigit)))
            .ToList(),
        Network = details.Networks.Select(network => network.Name).FirstOrDefault(network => network is not ("bridge" or "default")) ?? "",
        Restart = details.Restart,
        AutoRemove = details.AutoRemove,
        Interactive = details.Tty,
        Privileged = details.Privileged,
        MemoryMegabytes = (int)(details.MemoryLimit / 1024 / 1024),
        Cpus = details.Cpus,
    };

    /// <summary>
    /// The ports a container was created with: HostConfig.PortBindings of its inspect (what "-p" asked for – a stopped container keeps it, while
    /// Docker empties NetworkSettings.Ports). A port the image only exposes has no binding and is left out: a copy must not publish it. An
    /// empty host port that is in the bindings is a deliberate random port and stays.
    /// </summary>
    private static List<PortMapping> ConfiguredPorts(ContainerDetails details)
    {
        if (PortBindingsOf(details.Json) is { } bindings)
        {
            return bindings;
        }

        // details without the inspect JSON: only what is published on a host port for sure
        return details.Info.Ports.Where(port => port.HostPort > 0 && port.ContainerPort > 0)
            .Select(port => new PortMapping { HostIp = AnyAddress(port.HostIp), HostPort = port.HostPort, ContainerPort = port.ContainerPort, Protocol = port.Protocol })
            .ToList();
    }

    /// <summary>HostConfig.PortBindings of an inspect as port rows (null: the JSON has no HostConfig).</summary>
    private static List<PortMapping>? PortBindingsOf(string json)
    {
        if (json.Length == 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("HostConfig", out var host) || host.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var ports = new List<PortMapping>();
            if (!host.TryGetProperty("PortBindings", out var map) || map.ValueKind != JsonValueKind.Object)
            {
                return ports;
            }

            foreach (var entry in map.EnumerateObject())
            {
                var slash = entry.Name.IndexOf('/', StringComparison.Ordinal);
                var protocol = slash < 0 ? "tcp" : entry.Name[(slash + 1)..];
                if (!int.TryParse(slash < 0 ? entry.Name : entry.Name[..slash], NumberStyles.None, CultureInfo.InvariantCulture, out var containerPort)
                    || entry.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var binding in entry.Value.EnumerateArray().Where(binding => binding.ValueKind == JsonValueKind.Object))
                {
                    ports.Add(new PortMapping
                    {
                        HostIp = AnyAddress(StringOf(binding, "HostIp")),
                        HostPort = int.TryParse(StringOf(binding, "HostPort"), NumberStyles.None, CultureInfo.InvariantCulture, out var hostPort) ? hostPort : 0,
                        ContainerPort = containerPort,
                        Protocol = protocol,
                    });
                }
            }

            return ports.Distinct().OrderBy(port => port.ContainerPort).ThenBy(port => port.HostPort).ToList();
        }
        catch (JsonException)
        {
            return null;
        }

        static string StringOf(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    }

    /// <summary>"0.0.0.0" and "::" are every address: the form leaves the address empty for them.</summary>
    private static string AnyAddress(string hostIp) => hostIp is "0.0.0.0" or "::" ? "" : hostIp;

    // ---- Logs, stats, terminal -------------------------------------------------------------------------------------------

    /// <summary>
    /// The log of a container: the last lines of the settings (0: all), with <paramref name="follow"/> every new one until the token ends it (or
    /// the container stops). With <paramref name="since"/> only what it wrote from that moment on.
    /// </summary>
    public static async Task ReadLogsAsync(string id, bool follow, Action<IReadOnlyList<LogLine>> onLines, int? tail = null, CancellationToken cancellationToken = default,
        DateTimeOffset? since = null)
    {
        var details = await GetAsync(id, cancellationToken);
        var lines = tail ?? SettingsService.Get().LogTail;
        await EngineService.UseAsync(client => client.ReadLogsAsync(id, lines, details.Tty, follow, onLines, cancellationToken, since), cancellationToken);
    }

    /// <summary>docker stats of one container until the token ends it.</summary>
    public static Task WatchStatsAsync(string id, Action<ContainerStats> onStats, CancellationToken cancellationToken = default) =>
        EngineService.UseAsync(client => client.WatchStatsAsync(id, onStats, cancellationToken), cancellationToken);

    /// <summary>One measurement (the list's CPU and memory).</summary>
    public static Task<ContainerStats> GetStatsAsync(string id, CancellationToken cancellationToken = default) =>
        EngineService.UseAsync(client => client.GetStatsAsync(id, cancellationToken), cancellationToken);

    /// <summary>How many measurements of <see cref="MeasureAsync"/> run at the same time (a real engine needs one or two seconds for each).</summary>
    public const int MaxMeasurementsAtOnce = 4;

    /// <summary>
    /// One measurement of each container of <paramref name="ids"/> (the running ones of the list): at most <see cref="MaxMeasurementsAtOnce"/> at a
    /// time, in the order given (the rows shown first); each goes to <paramref name="onStats"/> as soon as it is there. A container that stopped or
    /// went meanwhile is left out; an engine that does not answer ends the round with its message.
    /// </summary>
    public static async Task MeasureAsync(IReadOnlyList<string> ids, Action<string, ContainerStats> onStats, CancellationToken cancellationToken = default)
    {
        var queue = new Queue<string>(ids.Distinct());
        var failures = 0;
        BusinessException? last = null;

        async Task WorkAsync()
        {
            while (true)
            {
                string? id;
                lock (queue)
                {
                    if (!queue.TryDequeue(out id))
                    {
                        return;
                    }
                }

                try
                {
                    onStats(id, await GetStatsAsync(id, cancellationToken));
                }
                catch (BusinessException exception)
                {
                    Interlocked.Increment(ref failures);
                    last = exception;
                }
            }
        }

        var count = queue.Count;
        await Task.WhenAll(Enumerable.Range(0, Math.Min(MaxMeasurementsAtOnce, count)).Select(_ => WorkAsync()));
        if (count > 0 && failures == count && last is not null)
        {
            throw last;
        }
    }

    /// <summary>The shells tried for the terminal, in this order (bash first: it has the nicer line editing).</summary>
    public static IReadOnlyList<string> Shells { get; } = ["/bin/bash", "/bin/sh", "/bin/ash"];

    /// <summary>Opens a terminal in a running container: <paramref name="command"/> (empty: a shell of <see cref="Shells"/>) with a pseudo terminal.</summary>
    public static async Task<ContainerTerminal> OpenTerminalAsync(string id, string command, int columns, int rows, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        var details = await GetAsync(id, cancellationToken);
        if (!details.Info.IsRunning)
        {
            throw new BusinessException(T("Ein Terminal gibt es nur in einem laufenden Container.", "A terminal is only available in a running container."));
        }

        var parts = command.Trim().Length > 0 ? CommandLine.Split(command) : ["/bin/sh", "-c", "if [ -x /bin/bash ]; then exec /bin/bash; else exec /bin/sh; fi"];
        var environment = new[] { "TERM=xterm-256color", $"COLUMNS={columns}", $"LINES={rows}" };
        var execId = await EngineService.UseAsync(client => client.CreateExecAsync(id, parts, tty: true, environment, cancellationToken), cancellationToken);
        var stream = await EngineService.UseAsync(client => client.StartExecAsync(execId, tty: true, cancellationToken), cancellationToken);
        var terminal = new ContainerTerminal(execId, stream, command.Trim().Length > 0 ? command.Trim() : "shell");
        try
        {
            await ResizeTerminalAsync(terminal, columns, rows, cancellationToken);
        }
        catch (BusinessException)
        {
            // an exec that is not quite started yet does not take a size: the next resize will
        }
        catch
        {
            // cancelled or broken while opening: the connection must not stay open behind nobody's back
            await terminal.DisposeAsync();
            throw;
        }

        return terminal;
    }

    /// <summary>The source of a bind as the user gave it: on the ThixDock engine of Windows "/mnt/c/src" is "C:\src".</summary>
    private static string ShownSource(string source, EngineTarget? engine) =>
        SeesDrivesUnderMnt(engine) && WslPaths.ToWindows(source) is { } windowsPath ? windowsPath : source;

    /// <summary>
    /// A folder as Docker takes it in a bind: an absolute path of the engine's computer ("/srv/data"), or a drive path ("C:\data", "C:/data")
    /// that Docker Desktop and the ThixDock engine (<see cref="CreateBody"/>) translate. Relative paths, "./data" and "~/data" are none.
    /// </summary>
    private static bool IsAbsoluteHostPath(string source) => source.StartsWith('/') || WslPaths.IsDrivePath(source);

    /// <summary>Docker's rule for names (RestrictedNamePattern): at least two characters.</summary>
    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]+$")]
    private static partial Regex ContainerName();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_.-]*$")]
    private static partial Regex VariableName();
}
