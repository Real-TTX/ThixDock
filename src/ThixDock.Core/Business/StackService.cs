using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The stacks: compose projects. ThixDock keeps a stack's compose.yaml and .env (synced through the cloud) and starts it with "docker compose up"
/// where the engine lives (the docker program of this computer, in the WSL distribution of the ThixDock engine, or on the server over SSH). Every
/// compose project the engine runs shows here too; start, stop, restart and "down" (remove containers and networks, volumes only when asked) work
/// through the Engine API for all of them. On an environment of MatDock "compose up" is MatDock's (its stacks keep their files on its side):
/// ThixDock starts, stops and removes them there, but does not bring one up (<see cref="CanDeployOn"/>).
/// </summary>
public static partial class StackService
{
    private static string NoComposeOnMatDock =>
        T("Auf einer Umgebung von MatDock bringt MatDock die Stacks hoch – lege den Stack dort an. Starten, Stoppen und Entfernen gehen auch hier.", "On an environment of MatDock, MatDock brings the stacks up – create the stack there. Starting, stopping and removing work here too.");

    public static IReadOnlyList<StackDefinition> List() => DockStore.Load<StackDefinition>();

    /// <summary>Whether ThixDock can run "docker compose up" on this engine (not on an environment of MatDock: there is no docker program to reach it).</summary>
    public static bool CanDeployOn(EngineTarget? target) => target?.Endpoint.Kind != EndpointKind.MatDock;

    public static StackDefinition? Get(Guid id) => DockStore.Find<StackDefinition>(id);

    public static StackDefinition? Find(string name) => List().FirstOrDefault(stack => stack.Name == name);

    /// <summary>The kept stacks and the compose projects of the engine, by name.</summary>
    public static async Task<List<StackOverview>> ListAsync(CancellationToken cancellationToken = default)
    {
        var definitions = List();
        List<ContainerInfo> containers;
        try
        {
            containers = await ContainerService.ListAsync(cancellationToken);
        }
        catch (BusinessException) when (definitions.Count > 0 && !EngineService.Status.IsRunning)
        {
            containers = [];
        }

        var names = definitions.Select(stack => stack.Name).Concat(containers.Select(container => container.Stack)).Where(name => name.Length > 0).Distinct();
        return names
            .Select(name => new StackOverview(name, definitions.FirstOrDefault(stack => stack.Name == name), containers.Where(container => container.Stack == name).ToList()))
            .OrderBy(stack => stack.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static StackDefinition Create(StackInput input)
    {
        var checkedInput = Validate(input, null);
        var now = AppClock.Stamp();
        var stack = new StackDefinition
        {
            Name = checkedInput.Name,
            Compose = checkedInput.Compose,
            Environment = checkedInput.Environment,
            Description = checkedInput.Description,
            CreateDate = now,
            UpdateDate = now,
        };
        DockStore.Save(stack);
        DataEvents.Raise(EntityKind.Stack, stack.Id);
        return stack;
    }

    public static StackDefinition Update(Guid id, StackInput input)
    {
        var existing = Get(id) ?? throw new BusinessException(T("Diesen Stack gibt es nicht mehr.", "This stack no longer exists."));
        var checkedInput = Validate(input, id);
        var stack = existing with
        {
            Name = checkedInput.Name,
            Compose = checkedInput.Compose,
            Environment = checkedInput.Environment,
            Description = checkedInput.Description,
            UpdateDate = AppClock.Stamp(),
        };
        DockStore.Save(stack);
        DataEvents.Raise(EntityKind.Stack, id);
        return stack;
    }

    /// <summary>Forgets a kept stack (everywhere); what runs in the engine stays.</summary>
    public static void Delete(Guid id)
    {
        if (Get(id) is null)
        {
            throw new BusinessException(T("Diesen Stack gibt es nicht mehr.", "This stack no longer exists."));
        }

        DockStore.Delete(EntityKind.Stack, id, AppClock.Stamp(), keepTombstone: true);
        DataEvents.Raise(EntityKind.Stack, id);
    }

    // ---- In the engine ----------------------------------------------------------------------------------------------------

    /// <summary>docker compose up -d of a kept stack on the chosen engine; every line compose prints goes to <paramref name="onOutput"/>.</summary>
    public static async Task DeployAsync(Guid id, Action<string>? onOutput = null, CancellationToken cancellationToken = default)
    {
        var target = AccessGuard.EnsureWritable();
        var stack = Get(id) ?? throw new BusinessException(T("Diesen Stack gibt es nicht mehr.", "This stack no longer exists."));
        if (target.Source == EngineSource.Demo)
        {
            await DeployInDemoAsync(stack, onOutput, cancellationToken);
            return;
        }

        if (!CanDeployOn(target))
        {
            throw new BusinessException(NoComposeOnMatDock);
        }

        var result = await ComposeRunner.UpAsync(target, stack, onOutput, cancellationToken);
        if (!result.Succeeded)
        {
            throw new BusinessException(F("docker compose up ist fehlgeschlagen: {0}", "docker compose up failed: {0}", LastLines(result.Message)));
        }
    }

    public static async Task StartAsync(string name, CancellationToken cancellationToken = default) =>
        await ContainerService.StartAsync(await IdsOfAsync(name, cancellationToken), cancellationToken);

    public static async Task StopAsync(string name, CancellationToken cancellationToken = default) =>
        await ContainerService.StopAsync(await IdsOfAsync(name, running: true, cancellationToken), cancellationToken);

    public static async Task RestartAsync(string name, CancellationToken cancellationToken = default) =>
        await ContainerService.RestartAsync(await IdsOfAsync(name, cancellationToken), cancellationToken);

    /// <summary>docker compose down: the containers and networks of the project go; its volumes only with <paramref name="removeVolumes"/>.</summary>
    public static async Task DownAsync(string name, bool removeVolumes, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        var containers = (await ContainerService.ListAsync(cancellationToken)).Where(container => container.Stack == name).ToList();
        if (containers.Count > 0)
        {
            await ContainerService.RemoveAsync(containers.Select(container => container.Id).ToList(), removeVolumes, cancellationToken);
        }

        var networks = (await EngineService.UseAsync(client => client.ListNetworksAsync(cancellationToken), cancellationToken)).Where(network => network.Stack == name).ToList();
        foreach (var network in networks)
        {
            await EngineService.UseAsync(client => client.RemoveNetworkAsync(network.Id, cancellationToken), cancellationToken);
        }

        if (removeVolumes)
        {
            var volumes = (await EngineService.UseAsync(client => client.ListVolumesAsync(cancellationToken), cancellationToken)).Where(volume => volume.Stack == name).ToList();
            foreach (var volume in volumes)
            {
                await EngineService.UseAsync(client => client.RemoveVolumeAsync(volume.Name, false, cancellationToken), cancellationToken);
            }
        }
    }

    private static async Task<List<string>> IdsOfAsync(string name, CancellationToken cancellationToken) => await IdsOfAsync(name, false, cancellationToken);

    private static async Task<List<string>> IdsOfAsync(string name, bool running, CancellationToken cancellationToken)
    {
        var ids = (await ContainerService.ListAsync(cancellationToken))
            .Where(container => container.Stack == name && (!running || container.IsRunning))
            .Select(container => container.Id)
            .ToList();
        if (ids.Count == 0)
        {
            throw new BusinessException(running ? F("Im Stack „{0}“ läuft kein Container.", "No container is running in the stack “{0}”.", name) : F("Der Stack „{0}“ hat keine Container – starte ihn mit „Bereitstellen“.", "The stack “{0}” has no containers – start it with “Deploy”.", name));
        }

        return ids;
    }

    /// <summary>The demo engine has no compose program: every service with an image becomes a container with the labels compose would give it.</summary>
    private static async Task DeployInDemoAsync(StackDefinition stack, Action<string>? onOutput, CancellationToken cancellationToken)
    {
        var existing = await ContainerService.ListAsync(cancellationToken);
        foreach (var (service, image) in ServicesOf(stack.Compose))
        {
            var name = $"{stack.Name}-{service}-1";
            if (existing.Any(container => container.Name == name))
            {
                onOutput?.Invoke($" Container {name}  Running");
                continue;
            }

            await ImageService.PullAsync(image, null, cancellationToken);
            var body = ContainerService.CreateBody(new RunSpec { Image = image, Restart = RestartPolicy.UnlessStopped });
            body["Labels"] = new JsonObject { ["com.docker.compose.project"] = stack.Name, ["com.docker.compose.service"] = service };
            var id = await EngineService.UseAsync(client => client.CreateContainerAsync(name, body, cancellationToken), cancellationToken);
            await EngineService.UseAsync(client => client.StartContainerAsync(id, cancellationToken), cancellationToken);
            onOutput?.Invoke($" Container {name}  Started");
        }
    }

    /// <summary>The services of a compose file and their images (a small reading of the YAML: the keys under "services:" and their "image:").</summary>
    public static List<(string Service, string Image)> ServicesOf(string compose)
    {
        var services = new List<(string, string)>();
        var inServices = false;
        string? current = null;
        var serviceIndent = -1;
        foreach (var raw in compose.Replace("\r", "").Split('\n'))
        {
            if (raw.Trim().Length == 0 || raw.TrimStart().StartsWith('#'))
            {
                continue;
            }

            var indent = raw.Length - raw.TrimStart().Length;
            var line = raw.Trim();
            if (indent == 0)
            {
                inServices = line.StartsWith("services:", StringComparison.Ordinal);
                current = null;
                continue;
            }

            if (!inServices)
            {
                continue;
            }

            if (serviceIndent < 0)
            {
                serviceIndent = indent;
            }

            if (indent == serviceIndent && line.EndsWith(':'))
            {
                current = line.TrimEnd(':').Trim('"', '\'');
                services.Add((current, ""));
            }
            else if (current is not null && line.StartsWith("image:", StringComparison.Ordinal))
            {
                var image = line[6..].Trim().Trim('"', '\'');
                services[^1] = (current, image);
            }
        }

        return services.Where(service => service.Item2.Length > 0).ToList();
    }

    private static string LastLines(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        return string.Join(" · ", lines.TakeLast(3));
    }

    /// <summary>Checks the form: name of compose, a compose file with services, KEY=value lines in .env.</summary>
    internal static StackInput Validate(StackInput input, Guid? id)
    {
        var name = input.Name.Trim();
        if (name.Length == 0)
        {
            throw new BusinessException(T("Bitte einen Namen angeben.", "Please enter a name."), nameof(StackInput.Name));
        }

        if (!ProjectName().IsMatch(name))
        {
            throw new BusinessException(T("Der Name eines Stacks besteht aus kleinen Buchstaben, Ziffern, „-“ und „_“ und beginnt mit einem Buchstaben oder einer Ziffer.", "The name of a stack consists of lowercase letters, digits, “-” and “_” and starts with a letter or a digit."), nameof(StackInput.Name));
        }

        if (List().Any(other => other.Id != id && other.Name == name))
        {
            throw new BusinessException(F("Einen Stack „{0}“ gibt es schon.", "A stack “{0}” already exists.", name), nameof(StackInput.Name));
        }

        var compose = input.Compose.Replace("\r\n", "\n").Trim();
        if (compose.Length == 0)
        {
            throw new BusinessException(T("Bitte die Compose-Datei eintragen.", "Please enter the compose file."), nameof(StackInput.Compose));
        }

        if (!compose.Split('\n').Any(line => line.StartsWith("services:", StringComparison.Ordinal)))
        {
            throw new BusinessException(T("Eine Compose-Datei hat einen Abschnitt „services:“.", "A compose file has a section “services:”."), nameof(StackInput.Compose));
        }

        if (compose.Contains('\t', StringComparison.Ordinal))
        {
            throw new BusinessException(T("YAML wird mit Leerzeichen eingerückt, nicht mit Tabulatoren.", "YAML is indented with spaces, not with tabs."), nameof(StackInput.Compose));
        }

        var environment = input.Environment.Replace("\r\n", "\n").Trim();
        var lineNumber = 0;
        foreach (var line in environment.Split('\n'))
        {
            lineNumber++;
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var equals = trimmed.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0 || trimmed[..equals].Any(char.IsWhiteSpace))
            {
                throw new BusinessException(F("Zeile {0} der Umgebung ist kein „NAME=Wert“.", "Line {0} of the environment is not “NAME=value”.", lineNumber), nameof(StackInput.Environment));
            }
        }

        return new StackInput(name, compose + "\n", environment.Length > 0 ? environment + "\n" : "", input.Description.Trim());
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]*$")]
    private static partial Regex ProjectName();
}

/// <summary>
/// Runs "docker compose" where the engine is: in the WSL distribution of the ThixDock engine, on the server of an SSH connection (the files go
/// there first, into ~/.thixdock/stacks/&lt;name&gt;), or with the docker program of this computer (DOCKER_HOST set to the engine).
/// </summary>
internal static class ComposeRunner
{
    public static async Task<ProcessResult> UpAsync(EngineTarget target, StackDefinition stack, Action<string>? onOutput, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(AppPaths.StacksDirectory, stack.Name);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "compose.yaml"), stack.Compose, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(folder, ".env"), stack.Environment, cancellationToken);
        string[] up = ["compose", "-p", stack.Name, "up", "-d", "--remove-orphans"];
        onOutput?.Invoke($"docker compose -p {stack.Name} up -d …");

        switch (target.Endpoint.Kind)
        {
            case EndpointKind.Wsl:
            {
                // --exec: every argument reaches docker as it is; after "--" wsl.exe would hand the line to the distribution's shell, which reads
                // quotes, $ and parentheses of the folder (C:\Users\O'Neil) once more
                var wslFolder = WslPath(folder);
                return await ProcessRunner.RunAsync("wsl.exe", ["-d", target.Endpoint.Address, "-u", "root", "--exec", WslDocker, "compose", "--project-directory", wslFolder,
                    "-f", $"{wslFolder}/compose.yaml", .. up[1..]], onOutput, cancellationToken: cancellationToken);
            }

            case EndpointKind.Ssh:
            {
                var remote = $".thixdock/stacks/{stack.Name}";
                var ssh = DockerTransports.SshExecutable();
                var login = DockerTransports.SshArguments(target.Endpoint);
                login.RemoveRange(login.Count - 3, 3); // "… -- host" without "docker system dial-stdio"
                foreach (var (file, content) in new[] { ("compose.yaml", stack.Compose), (".env", stack.Environment) })
                {
                    var copy = await ProcessRunner.RunAsync(ssh, [.. login, "sh", "-c", $"'mkdir -p {remote} && cat > {remote}/{file}'"], standardInput: content,
                        cancellationToken: cancellationToken);
                    if (!copy.Succeeded)
                    {
                        return copy;
                    }
                }

                return await ProcessRunner.RunAsync(ssh, [.. login, "docker", "compose", "--project-directory", remote, "-f", $"{remote}/compose.yaml", .. up[1..]], onOutput,
                    cancellationToken: cancellationToken);
            }

            default:
            {
                var (program, arguments) = LocalCompose(OperatingSystem.IsMacOS() ? StandaloneComposeProgram() : null, DockerProgram(), Path.Combine(folder, "compose.yaml"), up[1..]);
                var environment = new Dictionary<string, string> { ["DOCKER_HOST"] = target.Endpoint.Text };
                if (target.Endpoint.Kind == EndpointKind.Tls)
                {
                    environment["DOCKER_TLS_VERIFY"] = "1";
                    environment["DOCKER_CERT_PATH"] = target.Endpoint.CertificateFolder;
                }

                return await ProcessRunner.RunAsync(program, arguments, onOutput, environment: environment, workingDirectory: folder, cancellationToken: cancellationToken);
            }
        }
    }

    /// <summary>The docker program of the ThixDock engine's distribution (Alpine's docker-cli; --exec looks in no PATH).</summary>
    internal const string WslDocker = "/usr/bin/docker";

    /// <summary>
    /// The compose of this computer: the program docker-compose when there is one to prefer (macOS: Homebrew's docker-compose puts its plugin
    /// where "docker compose" does not look on Apple silicon unless ~/.docker/config.json says so), else "docker compose".
    /// </summary>
    internal static (string Program, IReadOnlyList<string> Arguments) LocalCompose(string? standaloneCompose, string? docker, string composeFile, IReadOnlyList<string> command)
    {
        if (standaloneCompose is not null)
        {
            return (standaloneCompose, ["-f", composeFile, .. command]);
        }

        if (docker is null)
        {
            throw new BusinessException(T("Für Stacks auf dieser Engine braucht es das Programm docker mit compose auf diesem Computer (Einstellungen › Engine › „docker-Programme einrichten …“).", "Stacks on this engine need the docker program with compose on this computer (Settings › Engine › “Set up docker programs …”)."));
        }

        return (docker, ["compose", "-f", composeFile, .. command]);
    }

    /// <summary>
    /// "C:\Users\anna\x" → "/mnt/c/Users/anna/x". A folder on no drive (a network share \\server\share) has no such path in WSL: the data
    /// folder has to be on a drive for the ThixDock engine.
    /// </summary>
    internal static string WslPath(string windowsPath)
    {
        var full = OperatingSystem.IsWindows() ? Path.GetFullPath(windowsPath) : windowsPath;
        return WslPaths.ToWsl(full)
               ?? throw new BusinessException(F("Der Datenordner {0} liegt auf keinem Laufwerk: die ThixDock-Engine (WSL) erreicht nur Ordner auf einem Laufwerk wie C:.", "The data folder {0} is not on a drive: the ThixDock engine (WSL) reaches only folders on a drive like C:.", full));
    }

    /// <summary>The docker program: the one ThixDock set up (it is in the user PATH only for programs started after that), Docker Desktop's, Homebrew's.</summary>
    private static string? DockerProgram() => ProcessRunner.Find("docker",
        OperatingSystem.IsWindows() ? DockerToolsService.InstalledDocker : "/opt/homebrew/bin/docker",
        @"C:\Program Files\Docker\Docker\resources\bin\docker.exe", "/usr/local/bin/docker", "/opt/homebrew/bin/docker");

    private static string? StandaloneComposeProgram() => ProcessRunner.Find("docker-compose", "/opt/homebrew/bin/docker-compose", "/usr/local/bin/docker-compose");
}
