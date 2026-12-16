using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The docker programs of this computer – docker, docker compose and docker buildx – which terminals, IDEs and Testcontainers use (Docker Desktop
/// brings them; without it nobody does):
///   Windows: the docker client from download.docker.com (docker-cli_&lt;version&gt;.zip, checked by the .sha256 published next to it) in
///            %LOCALAPPDATA%\Programs\ThixDock\bin, which goes into the user PATH; compose and buildx from their GitHub releases (checked by
///            the .sha256 / checksums.txt of the release) in %USERPROFILE%\.docker\cli-plugins. Per user, no administrator. Nothing is placed
///            before all three downloads are checked; a file whose SHA-256 differs is never run or kept. The uninstall removes them again
///            (<see cref="RemoveInstalled"/>) – only the files whose SHA-256 is still the one ThixDock placed.
///   macOS:   docker, docker-compose and docker-buildx from Homebrew, and Homebrew's plugin folder in "cliPluginsExtraDirs" of
///            ~/.docker/config.json (the other keys stay), so "docker compose" and "docker buildx" find them.
/// Setting them up needs the policy to allow it (DisableEngineSetup). Tests give the downloads (<see cref="HttpHandlerForTests"/>), the
/// folders (<see cref="UseLocationsForTests"/>), the user PATH (<see cref="UserPath.ForTests"/>) and the programs (ProcessRunner.ForTests).
/// </summary>
public static partial class DockerToolsService
{
    internal const string DockerStaticIndex = "https://download.docker.com/win/static/stable/x86_64/";
    internal const string GitHubApi = "https://api.github.com/repos";
    internal const string GitHubDownloads = "https://github.com";

    /// <summary>What ThixDock placed (SHA-256 and path per line), in the bin folder: the uninstall removes exactly these files.</summary>
    internal const string RecordFileName = "thixdock-installed.txt";

    private static TestLocations? _locations;

    /// <summary>Tests: answers instead of download.docker.com and GitHub.</summary>
    internal static Func<HttpMessageHandler>? HttpHandlerForTests { get; set; }

    /// <summary>Windows: where docker.exe goes (in ThixDock's program folder, so it leaves with ThixDock).</summary>
    public static string BinFolder => _locations?.BinFolder
        ?? (OperatingSystem.IsWindows()
            ? Path.Combine(InstallService.ProgramFolder, "bin")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppInfo.ProductName, "bin"));

    /// <summary>Where the docker client looks for its plugins: $DOCKER_CONFIG/cli-plugins, else ~/.docker/cli-plugins.</summary>
    public static string PluginsFolder => _locations?.PluginsFolder ?? Path.Combine(DockerConfigFolder(), "cli-plugins");

    /// <summary>The configuration of the docker client (~/.docker/config.json).</summary>
    public static string DockerConfigFile => _locations?.ConfigFile ?? Path.Combine(DockerConfigFolder(), "config.json");

    private static string RecordFile => Path.Combine(BinFolder, RecordFileName);

    /// <summary>Whether this computer can get the programs from ThixDock (Windows and macOS).</summary>
    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    // ---- What is there ----------------------------------------------------------------------------------------------

    /// <summary>Which docker programs answer and with which version (docker --version, docker compose version, docker buildx version).</summary>
    public static async Task<DockerToolsStatus> CheckAsync(CancellationToken cancellationToken = default)
    {
        var docker = DockerProgram();
        if (docker is null)
        {
            return new DockerToolsStatus(new DockerTool("docker", null), new DockerTool("docker compose", null), new DockerTool("docker buildx", null), null);
        }

        var client = await VersionOfAsync(docker, ["--version"], cancellationToken);
        var compose = await VersionOfAsync(docker, ["compose", "version", "--short"], cancellationToken);
        var buildx = await VersionOfAsync(docker, ["buildx", "version"], cancellationToken);
        return new DockerToolsStatus(new DockerTool("docker", client), new DockerTool("docker compose", compose), new DockerTool("docker buildx", buildx),
            client is null ? null : docker);
    }

    /// <summary>The docker program ThixDock placed (Windows), whether or not it is there.</summary>
    public static string InstalledDocker => Path.Combine(BinFolder, "docker.exe");

    /// <summary>
    /// The docker program a terminal would run: the one ThixDock placed, Docker Desktop's, Homebrew's, else the first in PATH. Tests (the programs
    /// are faked) call it by its name – never a program of the real computer.
    /// </summary>
    internal static string? DockerProgram()
    {
        if (ProcessRunner.ForTests is not null)
        {
            return "docker";
        }

        return OperatingSystem.IsWindows()
            ? ProcessRunner.Find("docker", InstalledDocker, @"C:\Program Files\Docker\Docker\resources\bin\docker.exe")
            : ProcessRunner.Find("docker", "/opt/homebrew/bin/docker", "/usr/local/bin/docker");
    }

    private static async Task<string?> VersionOfAsync(string docker, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var result = await ProcessRunner.RunAsync(docker, arguments, environment: MacEnvironment(), cancellationToken: timeout.Token).ConfigureAwait(false);
            return result.Succeeded ? ParseVersion(result.Output) : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// The version in what a docker program prints: "Docker version 29.1.2, build abc" → 29.1.2, "v2.40.3" → 2.40.3,
    /// "github.com/docker/buildx v0.30.1 abc" → 0.30.1; null when there is none.
    /// </summary>
    internal static string? ParseVersion(string output)
    {
        var match = VersionPattern().Match(output);
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex(@"(?<![\w.])v?(\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z][0-9A-Za-z.\-]*)?)")]
    private static partial Regex VersionPattern();

    // ---- Setting up ---------------------------------------------------------------------------------------------------

    /// <summary>Sets the docker programs up (every step goes to <paramref name="progress"/>) and says what is there afterwards.</summary>
    public static async Task<DockerToolsStatus> InstallAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureEngineSetupAllowed();
        if (OperatingSystem.IsWindows())
        {
            // on a worker thread: extracting, copying ~170 MB, hashing and the PATH broadcast never hold the UI thread (the progress still
            // reaches the UI: a Progress<T> posts to the context it was made on)
            await Task.Run(() => InstallWindowsAsync(progress, cancellationToken), cancellationToken);
        }
        else if (OperatingSystem.IsMacOS())
        {
            await InstallMacAsync(progress, cancellationToken);
        }
        else
        {
            throw new BusinessException(T("ThixDock richtet die docker-Programme unter Windows und macOS ein.", "ThixDock sets up the docker programs on Windows and macOS."));
        }

        return await CheckAsync(cancellationToken);
    }

    private static async Task InstallWindowsAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var staging = Path.Combine(AppPaths.DataDirectory, "docker-download");
        DeleteFolderQuietly(staging);
        Directory.CreateDirectory(staging);
        using var http = CreateHttpClient();
        try
        {
            var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;

            // the docker client: download.docker.com publishes a .sha256 next to each docker-cli zip (x86_64 only; Windows on Arm emulates it)
            progress?.Report(T("Suche das aktuelle docker-Programm (download.docker.com) …", "Looking for the current docker program (download.docker.com) …"));
            var archive = LatestCliArchive(await http.GetStringAsync(DockerStaticIndex, cancellationToken))
                          ?? throw new BusinessException(T("download.docker.com nennt kein docker-Programm mit Prüfsumme – ThixDock lädt nichts Ungeprüftes.", "download.docker.com names no docker program with a checksum – ThixDock downloads nothing unchecked."));
            var archiveHash = ParseChecksum(await http.GetStringAsync(DockerStaticIndex + archive + ".sha256", cancellationToken), archive);
            var zip = await DownloadCheckedAsync(http, DockerStaticIndex + archive, archiveHash, Path.Combine(staging, archive), progress, cancellationToken);
            var docker = ExtractDocker(zip, Path.Combine(staging, "docker.exe"));

            // compose: each file of the release has its own .sha256
            var composeTag = await LatestReleaseAsync(http, "docker/compose", cancellationToken);
            var composeFile = $"docker-compose-windows-{(arm ? "aarch64" : "x86_64")}.exe";
            var composeUrl = $"{GitHubDownloads}/docker/compose/releases/download/{composeTag}/{composeFile}";
            var composeHash = ParseChecksum(await http.GetStringAsync(composeUrl + ".sha256", cancellationToken), composeFile);
            var compose = await DownloadCheckedAsync(http, composeUrl, composeHash, Path.Combine(staging, "docker-compose.exe"), progress, cancellationToken);

            // buildx: the release has a checksums.txt and a checksums-signed.txt (since v0.39 only the second names the Windows files)
            var buildxTag = await LatestReleaseAsync(http, "docker/buildx", cancellationToken);
            var buildxFile = $"buildx-{buildxTag}.windows-{(arm ? "arm64" : "amd64")}.exe";
            var buildxRelease = $"{GitHubDownloads}/docker/buildx/releases/download/{buildxTag}";
            var buildxHash = await ReleaseChecksumAsync(http, buildxRelease, ["checksums.txt", "checksums-signed.txt"], buildxFile, cancellationToken);
            var buildx = await DownloadCheckedAsync(http, $"{buildxRelease}/{buildxFile}", buildxHash, Path.Combine(staging, "docker-buildx.exe"), progress, cancellationToken);

            // all three are checked: only now anything is placed – each file goes into the record as soon as it is in place, so a failure
            // halfway (a plugin that runs right now) still leaves a record of everything placed, which the uninstall removes
            progress?.Report(T("Lege die Programme ab …", "Placing the programs …"));
            Place(docker, InstalledDocker);
            Place(compose, ComposePlugin);
            Place(buildx, BuildxPlugin);

            progress?.Report(F("Nehme {0} in den PATH auf …", "Adding {0} to the PATH …", BinFolder));
            UserPath.AddFolder(BinFolder);
            progress?.Report(T("Fertig: neue Terminals finden docker, docker compose und docker buildx.", "Done: new terminals find docker, docker compose and docker buildx."));
            Log.Info($"docker programs set up: {archive}, compose {composeTag}, buildx {buildxTag}");
        }
        catch (HttpRequestException exception)
        {
            throw new BusinessException(F("Der Download ist fehlgeschlagen: {0}", "The download failed: {0}", exception.Message));
        }
        catch (IOException exception)
        {
            // HttpIOException: the connection ended in the middle of a file; or the disk is full while saving it
            throw new BusinessException(F("Der Download ist fehlgeschlagen: {0}", "The download failed: {0}", exception.Message));
        }
        catch (JsonException)
        {
            throw new BusinessException(T("GitHub hat keine lesbare Antwort geschickt – fängt ein Proxy oder eine Anmeldeseite im Netz die Anfrage ab?", "GitHub sent no readable answer – is a proxy or a sign-in page in the network catching the request?"));
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // nobody cancelled: the time of the HttpClient ran out
            throw new BusinessException(F("Der Download hat zu lange gedauert und wurde abgebrochen – prüfe die Internetverbindung und versuche es noch einmal ({0}).", "The download took too long and was canceled – check the internet connection and try again ({0}).", exception.Message));
        }
        finally
        {
            // a cancel, a wrong checksum or any failure leaves no download behind
            DeleteFolderQuietly(staging);
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var http = HttpHandlerForTests is { } handler ? new HttpClient(handler(), disposeHandler: true) : new HttpClient();
        http.Timeout = TimeSpan.FromMinutes(10);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ThixDock");
        return http;
    }

    /// <summary>The newest docker-cli_&lt;version&gt;.zip of the index that has its .sha256 next to it (null: none).</summary>
    internal static string? LatestCliArchive(string indexHtml)
    {
        var newest = CliChecksumPattern().Matches(indexHtml)
            .Select(match => Version.TryParse(match.Groups[1].Value, out var version) ? version : null)
            .OfType<Version>()
            .OrderDescending()
            .FirstOrDefault();
        return newest is null ? null : $"docker-cli_{newest}.zip";
    }

    [GeneratedRegex(@"docker-cli_(\d+\.\d+\.\d+)\.zip\.sha256")]
    private static partial Regex CliChecksumPattern();

    /// <summary>
    /// The SHA-256 of <paramref name="fileName"/> in a checksum file ("&lt;hash&gt; *file" or "&lt;hash&gt;  file" per line, as sha256sum writes;
    /// a file with only the hash counts for that one file).
    /// </summary>
    internal static string ParseChecksum(string text, string fileName)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            var match = ChecksumLinePattern().Match(line);
            if (match.Success && (match.Groups[2].Value.Length == 0 && lines.Length == 1 || string.Equals(match.Groups[2].Value, fileName, StringComparison.Ordinal)))
            {
                return match.Groups[1].Value.ToLowerInvariant();
            }
        }

        throw new BusinessException(F("Für {0} ist keine Prüfsumme veröffentlicht – ThixDock lädt nichts Ungeprüftes.", "No checksum is published for {0} – ThixDock downloads nothing unchecked.", fileName));
    }

    /// <summary>
    /// The SHA-256 of <paramref name="fileName"/> from the first of the release's checksum files that names it (a missing file or one without the
    /// name: the next); none names it → the refusal of <see cref="ParseChecksum"/>.
    /// </summary>
    internal static async Task<string> ReleaseChecksumAsync(HttpClient http, string release, IReadOnlyList<string> checksumFiles, string fileName, CancellationToken cancellationToken)
    {
        for (var index = 0; index < checksumFiles.Count; index++)
        {
            var last = index == checksumFiles.Count - 1;
            using var response = await http.GetAsync($"{release}/{checksumFiles[index]}", cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                continue;
            }

            response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            try
            {
                return ParseChecksum(text, fileName);
            }
            catch (BusinessException) when (!last)
            {
                // not named here: the next file
            }
        }

        throw new BusinessException(F("Für {0} ist keine Prüfsumme veröffentlicht – ThixDock lädt nichts Ungeprüftes.", "No checksum is published for {0} – ThixDock downloads nothing unchecked.", fileName));
    }

    [GeneratedRegex(@"^([0-9A-Fa-f]{64})(?:\s+\*?(\S+))?$")]
    private static partial Regex ChecksumLinePattern();

    /// <summary>The tag of the newest release of a GitHub repository ("v1.2.3"; anything else is refused – it becomes part of an address).</summary>
    private static async Task<string> LatestReleaseAsync(HttpClient http, string repository, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{GitHubApi}/{repository}/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var tag = document.RootElement.TryGetProperty("tag_name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? "" : "";
        if (!ReleaseTagPattern().IsMatch(tag))
        {
            throw new BusinessException(F("GitHub nennt für {0} keine gültige Version („{1}“).", "GitHub names no valid version for {0} (“{1}”).", repository, tag));
        }

        return tag;
    }

    [GeneratedRegex(@"^v\d+\.\d+\.\d+$")]
    private static partial Regex ReleaseTagPattern();

    /// <summary>Downloads into the file and checks its SHA-256: a file that differs is deleted at once (never run, never kept).</summary>
    private static async Task<string> DownloadCheckedAsync(HttpClient http, string url, string sha256, string target, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        progress?.Report(F("Lade {0} …", "Downloading {0} …", url));
        await using (var download = await http.GetStreamAsync(url, cancellationToken))
        await using (var file = File.Create(target))
        {
            await download.CopyToAsync(file, cancellationToken);
        }

        string actual;
        await using (var check = File.OpenRead(target))
        {
            actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(check, cancellationToken));
        }

        if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(target);
            throw new BusinessException(F("{0} ist nicht die veröffentlichte Datei (SHA-256 stimmt nicht) – ThixDock verwendet sie nicht.", "{0} is not the published file (SHA-256 does not match) – ThixDock does not use it.", Path.GetFileName(new Uri(url).AbsolutePath)));
        }

        progress?.Report(F("Geprüft (SHA-256): {0}", "Checked (SHA-256): {0}", Path.GetFileName(new Uri(url).AbsolutePath)));
        return target;
    }

    /// <summary>docker.exe out of the checked zip (wherever in it it is: the path of the entry is never used).</summary>
    private static string ExtractDocker(string zip, string target)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zip);
            var entry = archive.Entries
                .Where(candidate => string.Equals(candidate.Name, "docker.exe", StringComparison.OrdinalIgnoreCase))
                .OrderBy(candidate => candidate.FullName.Length)
                .FirstOrDefault() ?? throw new BusinessException(T("Im Archiv von download.docker.com ist kein docker.exe.", "The archive from download.docker.com contains no docker.exe."));
            entry.ExtractToFile(target, overwrite: true);
            return target;
        }
        catch (InvalidDataException exception)
        {
            throw new BusinessException(F("Das Archiv von download.docker.com ist beschädigt: {0}", "The archive from download.docker.com is damaged: {0}", exception.Message));
        }
    }

    private static string ComposePlugin => Path.Combine(PluginsFolder, "docker-compose.exe");

    private static string BuildxPlugin => Path.Combine(PluginsFolder, "docker-buildx.exe");

    /// <summary>Every file ThixDock places (Windows).</summary>
    private static string[] PlacedFiles => [InstalledDocker, ComposePlugin, BuildxPlugin];

    /// <summary>
    /// Puts the file in place and records it at once (a program that runs right now keeps its file: then the user is told, and the half-copied
    /// "&lt;file&gt;.new" goes again).
    /// </summary>
    private static void Place(string source, string target)
    {
        var next = target + ".new";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, next, overwrite: true);
            File.Move(next, target, overwrite: true);
            Record(target);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DeleteFileQuietly(next);
            throw new BusinessException(F("{0} konnte nicht abgelegt werden – läuft es gerade? ({1})", "{0} could not be placed – is it running right now? ({1})", Path.GetFileName(target), exception.Message));
        }
    }

    /// <summary>The record gets (or renews) the line of this file: its SHA-256 as it is now; the lines of the other files stay.</summary>
    private static void Record(string file)
    {
        string hash;
        using (var stream = File.OpenRead(file))
        {
            hash = Convert.ToHexStringLower(SHA256.HashData(stream));
        }

        var lines = ReadRecord()
            .Where(entry => !string.Equals(entry.File, file, StringComparison.OrdinalIgnoreCase))
            .Select(entry => $"{entry.Hash} {entry.File}")
            .Append($"{hash} {file}")
            .ToList();
        Directory.CreateDirectory(BinFolder);
        File.WriteAllLines(RecordFile, lines);
    }

    /// <summary>The lines of the record (SHA-256, a space, the path); none when there is no record.</summary>
    private static List<(string Hash, string File)> ReadRecord()
    {
        if (!File.Exists(RecordFile))
        {
            return [];
        }

        return [.. File.ReadAllLines(RecordFile)
            .Where(line => line.IndexOf(' ', StringComparison.Ordinal) == 64)
            .Select(line => (line[..64], line[65..]))];
    }

    // ---- macOS --------------------------------------------------------------------------------------------------------

    private static async Task InstallMacAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var brew = BrewPath() ?? throw new BusinessException(T("Homebrew fehlt. Installiere es von brew.sh – danach richtet ThixDock die docker-Programme ein.", "Homebrew is missing. Install it from brew.sh – then ThixDock sets up the docker programs."));
        progress?.Report(T("Installiere docker, docker-compose und docker-buildx mit Homebrew …", "Installing docker, docker-compose and docker-buildx with Homebrew …"));
        var install = await ProcessRunner.RunAsync(brew, ["install", "docker", "docker-compose", "docker-buildx"], line => progress?.Report(line),
            environment: MacEnvironment(), cancellationToken: cancellationToken);
        if (!install.Succeeded)
        {
            throw new BusinessException(F("Homebrew konnte die docker-Programme nicht installieren: {0}", "Homebrew could not install the docker programs: {0}", install.Message));
        }

        await ConfigureMacPluginsAsync(brew, progress, cancellationToken);
    }

    /// <summary>
    /// macOS: Homebrew puts the plugins (compose, buildx) in its own folder, where "docker compose" looks only when ~/.docker/config.json names it
    /// in "cliPluginsExtraDirs". It is added there; every other key of the file stays. The file keeps its mode (registry logins may be in it: a new
    /// one is 0600, a new ~/.docker 0700, as the docker client makes them), and a config.json that is a link (dotfiles) stays a link: its target
    /// is written.
    /// </summary>
    internal static async Task ConfigureMacPluginsAsync(string brew, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var prefix = await ProcessRunner.RunAsync(brew, ["--prefix"], environment: MacEnvironment(), cancellationToken: cancellationToken);
        var root = prefix.Succeeded && prefix.Output.Trim().StartsWith('/') ? prefix.Output.Trim() : Path.GetDirectoryName(Path.GetDirectoryName(brew)) ?? "/opt/homebrew";
        var folder = root.TrimEnd('/') + "/lib/docker/cli-plugins";
        var file = WrittenConfigFile(DockerConfigFile);
        var existing = File.Exists(file) ? await File.ReadAllTextAsync(file, cancellationToken) : null;
        if (MergeCliPluginsFolder(existing, folder) is not { } merged)
        {
            return;
        }

        progress?.Report(F("Trage {0} in {1} ein …", "Adding {0} to {1} …", folder, file));
        var directory = Path.GetDirectoryName(file)!;
        if (!Directory.Exists(directory))
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(directory);
            }
            else
            {
                Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        var next = file + ".thixdock";
        File.Delete(next); // a leftover of an earlier run: the new file is created with the mode below
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using (var stream = new FileStream(next, options))
        await using (var writer = new StreamWriter(stream))
        {
            await writer.WriteAsync(merged.AsMemory(), cancellationToken);
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(next, File.Exists(file) ? File.GetUnixFileMode(file) : UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(next, file, overwrite: true);
    }

    /// <summary>The file that is written for the docker configuration: the configuration itself, or – when it is a link – the file the link ends at.</summary>
    internal static string WrittenConfigFile(string file)
    {
        try
        {
            var info = new FileInfo(file);
            return info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target ? target.FullName : file;
        }
        catch (IOException exception)
        {
            Log.Warning($"Could not follow the link {file}: {exception.Message}");
            return file;
        }
    }

    /// <summary>
    /// The docker configuration with <paramref name="folder"/> in "cliPluginsExtraDirs" (every other key as it was), or null when it is there
    /// already. A file that is no JSON object is never overwritten.
    /// </summary>
    internal static string? MergeCliPluginsFolder(string? json, string folder)
    {
        JsonObject root;
        try
        {
            root = string.IsNullOrWhiteSpace(json)
                ? []
                : JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                  ?? throw new BusinessException(F("{0} ist kein JSON-Objekt – ThixDock ändert die Datei nicht.", "{0} is not a JSON object – ThixDock does not change the file.", DockerConfigFile));
        }
        catch (JsonException exception)
        {
            throw new BusinessException(F("{0} ist kein gültiges JSON ({1}) – ThixDock ändert die Datei nicht.", "{0} is not valid JSON ({1}) – ThixDock does not change the file.", DockerConfigFile, exception.Message));
        }

        var folders = root["cliPluginsExtraDirs"];
        if (folders is not null and not JsonArray)
        {
            throw new BusinessException(F("„cliPluginsExtraDirs“ in {0} ist keine Liste – ThixDock ändert die Datei nicht.", "“cliPluginsExtraDirs” in {0} is not a list – ThixDock does not change the file.", DockerConfigFile));
        }

        var list = folders as JsonArray ?? [];
        if (list.Any(entry => entry is JsonValue value && value.TryGetValue<string>(out var text) && string.Equals(text.TrimEnd('/'), folder.TrimEnd('/'), StringComparison.Ordinal)))
        {
            return null;
        }

        list.Add(folder);
        root["cliPluginsExtraDirs"] = list;
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    // ---- Removing -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Windows, when ThixDock is uninstalled: the bin folder leaves the user PATH, and the files ThixDock placed go – each only while its SHA-256 is
    /// still the one ThixDock wrote (a plugin another program put there since stays). Nothing happens when ThixDock never set them up.
    /// </summary>
    public static void RemoveInstalled(Action<string> log)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // a placement that ended halfway may have left its copy beside the file ("<file>.new" is only ever ThixDock's)
        foreach (var leftover in PlacedFiles.Select(file => file + ".new").Where(File.Exists))
        {
            DeleteFileQuietly(leftover);
        }

        if (!File.Exists(RecordFile))
        {
            return;
        }

        UserPath.RemoveFolder(BinFolder);
        foreach (var (hash, file) in ReadRecord())
        {
            if (File.Exists(file) && HashOf(file) == hash)
            {
                DeleteFileQuietly(file);
            }
        }

        DeleteFileQuietly(RecordFile);
        log(T("docker-Programme entfernt (und der Ordner aus dem PATH)", "docker programs removed (and the folder from the PATH)"));
    }

    private static string? HashOf(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---- Plumbing -----------------------------------------------------------------------------------------------------

    private static string DockerConfigFolder() =>
        Environment.GetEnvironmentVariable("DOCKER_CONFIG") is { Length: > 0 } folder
            ? folder
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker");

    private static string? BrewPath() => ProcessRunner.Find("brew", "/opt/homebrew/bin/brew", "/usr/local/bin/brew");

    /// <summary>macOS: Homebrew's folder, which a program started from the Finder does not have in its PATH.</summary>
    private static Dictionary<string, string>? MacEnvironment() => OperatingSystem.IsMacOS()
        ? new Dictionary<string, string> { ["PATH"] = "/opt/homebrew/bin:/usr/local/bin:" + Environment.GetEnvironmentVariable("PATH") }
        : null;

    private static void DeleteFileQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not delete {path}: {exception.Message}");
        }
    }

    private static void DeleteFolderQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not delete {path}: {exception.Message}");
        }
    }

    /// <summary>Tests: the bin folder, the plugin folder and the docker configuration somewhere else; null = the real places.</summary>
    internal static void UseLocationsForTests(string? binFolder, string? pluginsFolder = null, string? configFile = null) =>
        _locations = binFolder is null ? null : new TestLocations(binFolder, pluginsFolder ?? Path.Combine(binFolder, "cli-plugins"),
            configFile ?? Path.Combine(binFolder, "config.json"));

    private sealed record TestLocations(string BinFolder, string PluginsFolder, string ConfigFile);
}
