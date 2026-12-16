using System.Text.RegularExpressions;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The engines of this computer the user added ("Lokale Engine hinzufügen", a quick add like "Add environment"): what the quick add offers (the
/// engines found on this computer and Docker Desktop when it is installed but not running), add one with a click, an own pipe or socket, change,
/// remove, test. Settings of this device (<see cref="AppSettings.LocalEngines"/>), never synced. An added engine stays in the list under its name
/// even while it does not run; it has the key of the found one ("local:" + its address), so choosing it survives adding it. Changes need the
/// configuration not to be locked (policy LockConfiguration); other computers stay "Neue Verbindung".
/// </summary>
public static partial class LocalEngineService
{
    public const int MaxNameLength = 80;

    /// <summary>Raised after an engine was added, changed or removed (any thread).</summary>
    public static event EventHandler? Changed;

    /// <summary>Tests and pictures: the engines installed on this computer instead of looking at the disk.</summary>
    internal static Func<IReadOnlyList<(string Name, string Address)>>? InstalledForTests { get; set; }

    public static IReadOnlyList<LocalEngine> List() => SettingsService.Get().LocalEngines;

    public static LocalEngine? Get(Guid id) => List().FirstOrDefault(engine => engine.Id == id);

    /// <summary>The key of the engine in the list (and in the settings' chosen engine): the same as the found one at that address.</summary>
    public static string KeyOf(LocalEngine engine) => "local:" + EndpointOf(engine).Text;

    /// <summary>How the engine is reached. An address that fails the checks (only a hand-edited settings file has one) points at no engine.</summary>
    public static DockerEndpoint EndpointOf(LocalEngine engine)
    {
        try
        {
            return ParseAddress(engine.Address);
        }
        catch (BusinessException)
        {
            return OperatingSystem.IsWindows()
                ? new DockerEndpoint(EndpointKind.NamedPipe, "thixdock-invalid-address")
                : new DockerEndpoint(EndpointKind.UnixSocket, "/nonexistent/thixdock-invalid-address.sock");
        }
    }

    /// <summary>
    /// What the quick add offers: every engine found on this computer (it runs: its pipe or socket is there) and the ones installed but not
    /// running (Docker Desktop; on macOS also OrbStack), each marked when it is in the list already.
    /// </summary>
    public static IReadOnlyList<LocalEngineCandidate> Candidates()
    {
        var added = List().Select(EndpointOf).ToList();
        bool IsAdded(DockerEndpoint endpoint) => added.Any(other => EngineService.SameEndpoint(other, endpoint));
        var found = EngineService.DetectedLocal().Where(target => target.Endpoint.Kind is EndpointKind.NamedPipe or EndpointKind.UnixSocket).ToList();
        var candidates = found
            .Select(target => new LocalEngineCandidate(target.Name, target.Endpoint.Text, target.Description, IsRunning: true, IsAdded(target.Endpoint)))
            .ToList();
        foreach (var (name, address) in Installed())
        {
            var endpoint = ParseAddress(address);
            if (found.All(target => !EngineService.SameEndpoint(target.Endpoint, endpoint)))
            {
                candidates.Add(new LocalEngineCandidate(name, endpoint.Text, T("Installiert, läuft gerade nicht", "Installed, not running right now"), IsRunning: false, IsAdded(endpoint)));
            }
        }

        return candidates;
    }

    /// <summary>The quick add: adds an offered engine under its name (with " 2" … when an added engine has that name already).</summary>
    public static LocalEngine Add(LocalEngineCandidate candidate)
    {
        var names = List().Select(engine => engine.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var name = candidate.Name;
        for (var number = 2; names.Contains(name); number++)
        {
            name = $"{candidate.Name} {number}";
        }

        return Create(new LocalEngineInput(name, candidate.Address));
    }

    public static LocalEngine Create(LocalEngineInput input)
    {
        AccessPolicy.EnsureConfigurationEditable();
        var (name, endpoint) = Validate(input, null);
        var engine = new LocalEngine { Name = name, Address = endpoint.Text };
        SettingsService.UpdateLocalEngines(engines => [.. engines, engine]);
        Changed?.Invoke(null, EventArgs.Empty);
        return engine;
    }

    public static LocalEngine Update(Guid id, LocalEngineInput input)
    {
        AccessPolicy.EnsureConfigurationEditable();
        var existing = Get(id) ?? throw new BusinessException(T("Diese Engine ist nicht mehr in der Liste.", "This engine is no longer in the list."));
        var (name, endpoint) = Validate(input, id);
        var engine = existing with { Name = name, Address = endpoint.Text };
        SettingsService.UpdateLocalEngines(engines => engines.Select(other => other.Id == id ? engine : other).ToList());

        // a new address is a new key: the chosen engine follows it
        if (SettingsService.Get().SelectedEngine == KeyOf(existing) && KeyOf(existing) != KeyOf(engine))
        {
            SettingsService.Remember(settings => settings with { SelectedEngine = KeyOf(engine) });
        }

        Changed?.Invoke(null, EventArgs.Empty);
        EngineService.Kick();
        return engine;
    }

    /// <summary>Takes the engine off the list; the engine itself (Docker Desktop …) stays as it is – while it runs, ThixDock still finds it.</summary>
    public static void Remove(Guid id)
    {
        AccessPolicy.EnsureConfigurationEditable();
        if (Get(id) is null)
        {
            throw new BusinessException(T("Diese Engine ist nicht mehr in der Liste.", "This engine is no longer in the list."));
        }

        SettingsService.UpdateLocalEngines(engines => engines.Where(engine => engine.Id != id).ToList());
        Changed?.Invoke(null, EventArgs.Empty);
        EngineService.Kick();
    }

    /// <summary>Tries the address of the form (without saving it): what the engine says about itself.</summary>
    public static Task<EngineInfo> TestAsync(LocalEngineInput input, CancellationToken cancellationToken = default) =>
        EngineService.ProbeAsync(ParseAddress(input.Address), cancellationToken);

    /// <summary>
    /// The address of an engine of this computer. Windows: a named pipe – its name ("dockerDesktopLinuxEngine"), \\.\pipe\… or npipe:////./pipe/….
    /// macOS / Linux: a Unix socket – its full path ("/var/run/docker.sock", "~/.colima/default/docker.sock") or unix://…. Other computers (tcp://,
    /// ssh://) are refused: they are a connection.
    /// </summary>
    internal static DockerEndpoint ParseAddress(string address)
    {
        var text = address.Trim();
        if (text.Length == 0)
        {
            throw new BusinessException(OperatingSystem.IsWindows()
                ? T("Bitte die Pipe der Engine angeben, z. B. dockerDesktopLinuxEngine.", "Please enter the engine's pipe, e.g. dockerDesktopLinuxEngine.")
                : T("Bitte den Socket der Engine angeben, z. B. /var/run/docker.sock.", "Please enter the engine's socket, e.g. /var/run/docker.sock."), nameof(LocalEngineInput.Address));
        }

        var isPipe = text.StartsWith("npipe:", StringComparison.OrdinalIgnoreCase);
        var isSocket = text.StartsWith("unix:", StringComparison.OrdinalIgnoreCase);
        if (!isPipe && !isSocket && text.Contains("://", StringComparison.Ordinal))
        {
            throw new BusinessException(T("Das ist die Adresse eines anderen Computers: dafür gibt es „Neue Verbindung“ (SSH, TCP oder TLS).", "This is the address of another computer: use “New connection” for it (SSH, TCP or TLS)."), nameof(LocalEngineInput.Address));
        }

        if (OperatingSystem.IsWindows())
        {
            if (isSocket)
            {
                throw new BusinessException(T("Unter Windows erreicht ThixDock eine Engine über eine Named Pipe, z. B. npipe:////./pipe/docker_engine.", "On Windows ThixDock reaches an engine through a named pipe, e.g. npipe:////./pipe/docker_engine."), nameof(LocalEngineInput.Address));
            }

            var name = isPipe ? DockerEndpoint.Parse(text)?.Address ?? "" : StripPipePrefix(text);
            if (!PipeName().IsMatch(name))
            {
                throw new BusinessException(T("Der Name einer Pipe besteht aus Buchstaben, Ziffern, „_“, „.“ und „-“, z. B. dockerDesktopLinuxEngine.", "The name of a pipe consists of letters, digits, “_”, “.” and “-”, e.g. dockerDesktopLinuxEngine."), nameof(LocalEngineInput.Address));
            }

            return new DockerEndpoint(EndpointKind.NamedPipe, CanonicalPipeName(name));
        }

        if (isPipe)
        {
            throw new BusinessException(T("Named Pipes gibt es nur unter Windows: hier ist es ein Socket, z. B. /var/run/docker.sock.", "Named pipes exist only on Windows: here it is a socket, e.g. /var/run/docker.sock."), nameof(LocalEngineInput.Address));
        }

        // unix:///var/run/docker.sock (as DOCKER_HOST writes it) or unix:/var/run/docker.sock
        var path = !isSocket ? text : text.StartsWith("unix://", StringComparison.OrdinalIgnoreCase) ? text[7..] : text[5..];
        if (path.StartsWith("~/", StringComparison.Ordinal))
        {
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        }

        if (!path.StartsWith('/') || path.Contains('\0') || path.Length > 1000)
        {
            throw new BusinessException(T("Bitte den ganzen Pfad zum Socket angeben, z. B. /var/run/docker.sock oder ~/.colima/default/docker.sock.", "Please enter the full path to the socket, e.g. /var/run/docker.sock or ~/.colima/default/docker.sock."), nameof(LocalEngineInput.Address));
        }

        return new DockerEndpoint(EndpointKind.UnixSocket, Path.GetFullPath(path));
    }

    /// <summary>Checks the form and returns the clean name and the endpoint.</summary>
    private static (string Name, DockerEndpoint Endpoint) Validate(LocalEngineInput input, Guid? id)
    {
        var name = input.Name.Trim();
        if (name.Length == 0)
        {
            throw new BusinessException(T("Bitte einen Namen angeben.", "Please enter a name."), nameof(LocalEngineInput.Name));
        }

        if (name.Length > MaxNameLength)
        {
            throw new BusinessException(F("Der Name ist zu lang (höchstens {0} Zeichen).", "The name is too long (at most {0} characters).", MaxNameLength), nameof(LocalEngineInput.Name));
        }

        var others = List().Where(engine => engine.Id != id).ToList();
        if (others.Any(engine => string.Equals(engine.Name, name, StringComparison.CurrentCultureIgnoreCase)))
        {
            throw new BusinessException(F("Eine Engine „{0}“ ist schon in der Liste.", "An engine “{0}” is already in the list.", name), nameof(LocalEngineInput.Name));
        }

        var endpoint = ParseAddress(input.Address);
        if (others.FirstOrDefault(engine => EngineService.SameEndpoint(EndpointOf(engine), endpoint)) is { } same)
        {
            throw new BusinessException(F("Diese Engine ist schon in der Liste: „{0}“.", "This engine is already in the list: “{0}”.", same.Name), nameof(LocalEngineInput.Address));
        }

        if (IsThixEngine(endpoint))
        {
            throw new BusinessException(T("Das ist die ThixDock-Engine – sie steht schon in der Liste.", "This is the ThixDock engine – it is already in the list."), nameof(LocalEngineInput.Address));
        }

        return (name, endpoint);
    }

    /// <summary>The ThixDock engine's own socket (macOS) or the pipe it serves while it is free (Windows: docker_engine through EngineBridge).</summary>
    private static bool IsThixEngine(DockerEndpoint endpoint) =>
        endpoint == ThixEngineService.Endpoint
        || (endpoint.Kind == EndpointKind.NamedPipe && string.Equals(endpoint.Address, ThixEngineService.PublishedPipe, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Windows ignores the case of a pipe's name: "dockerdesktoplinuxengine" is Docker Desktop's pipe. The name takes the spelling of a pipe found
    /// on this computer or a known one, so an added engine has the key of the found one and is never listed twice.
    /// </summary>
    private static string CanonicalPipeName(string name)
    {
        string[] known = ["dockerDesktopLinuxEngine", "docker_engine", "podman-machine-default"];
        return EngineService.DetectedLocal().Where(target => target.Endpoint.Kind == EndpointKind.NamedPipe).Select(target => target.Endpoint.Address)
                   .Concat(known)
                   .FirstOrDefault(pipe => string.Equals(pipe, name, StringComparison.OrdinalIgnoreCase))
               ?? name;
    }

    private static string StripPipePrefix(string text)
    {
        var name = text.Replace('/', '\\');
        return name.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase) ? name[9..] : text;
    }

    /// <summary>The engines installed on this computer that the quick add offers even when they do not run.</summary>
    private static IReadOnlyList<(string Name, string Address)> Installed()
    {
        if (InstalledForTests is { } installed)
        {
            return installed();
        }

        var found = new List<(string Name, string Address)>();
        if (OperatingSystem.IsWindows())
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (File.Exists(Path.Combine(programs, "Docker", "Docker", "Docker Desktop.exe")))
            {
                found.Add(("Docker Desktop", "npipe:////./pipe/dockerDesktopLinuxEngine"));
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (Directory.Exists("/Applications/Docker.app"))
            {
                found.Add(("Docker Desktop", "unix://" + Path.Combine(home, ".docker", "run", "docker.sock")));
            }

            if (Directory.Exists("/Applications/OrbStack.app"))
            {
                found.Add(("OrbStack", "unix://" + Path.Combine(home, ".orbstack", "run", "docker.sock")));
            }
        }

        return found;
    }

    /// <summary>A pipe's name: letters, digits, "_", "." and "-", at most 200.</summary>
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,199}$")]
    private static partial Regex PipeName();
}
