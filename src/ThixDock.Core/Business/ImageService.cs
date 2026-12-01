using System.Formats.Tar;
using System.Text.RegularExpressions;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The images of the chosen engine: list, details with layers, pull (with the registry account that fits), tag, push, remove, search in Docker Hub,
/// the clean-up and building from a folder with a Dockerfile. Every change checks <see cref="AccessGuard.EnsureWritable"/> first.
/// </summary>
public static partial class ImageService
{
    public static Task<List<ImageInfo>> ListAsync(CancellationToken cancellationToken = default) =>
        EngineService.UseAsync(client => client.ListImagesAsync(cancellationToken), cancellationToken);

    public static Task<ImageDetails> GetAsync(string id, CancellationToken cancellationToken = default) =>
        EngineService.UseAsync(client => client.InspectImageAsync(id, cancellationToken), cancellationToken);

    /// <summary>docker pull; the account of the registry of the image signs in when there is one.</summary>
    public static async Task PullAsync(string reference, IProgress<PullProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        reference = CheckReference(reference, "Reference");
        var auth = RegistryService.AuthFor(reference);
        await EngineService.UseAsync(client => client.PullImageAsync(reference, auth, progress, cancellationToken), cancellationToken);
    }

    /// <summary>docker push of a tag; needs the account of its registry.</summary>
    public static async Task PushAsync(string reference, IProgress<PullProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        reference = CheckReference(reference, "Reference");
        var auth = RegistryService.AuthFor(reference)
                   ?? throw new BusinessException($"Für {RegistryService.RegistryOf(reference)} ist kein Registry-Konto eingerichtet (Registries › Neues Konto).", "Reference");
        await EngineService.UseAsync(client => client.PushImageAsync(reference, auth, progress, cancellationToken), cancellationToken);
    }

    /// <summary>docker tag: gives an image another name (e.g. for a push to an own registry).</summary>
    public static async Task TagAsync(string id, string reference, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        reference = CheckReference(reference, "Reference");
        if (reference.Contains('@', StringComparison.Ordinal))
        {
            throw new BusinessException("Ein Tag ist ein Name mit „:Version“, kein Digest.", "Reference");
        }

        var (repository, tag) = ImageInfo.SplitTag(reference);
        await EngineService.UseAsync(client => client.TagImageAsync(id, repository, tag, cancellationToken), cancellationToken);
    }

    /// <summary>docker rmi of images (or tags); <paramref name="force"/> also when stopped containers use them.</summary>
    public static async Task<int> RemoveAsync(IReadOnlyList<string> references, bool force = false, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        if (references.Count == 0)
        {
            throw new BusinessException("Bitte zuerst ein Image wählen.");
        }

        var removed = 0;
        foreach (var reference in references.Distinct())
        {
            removed += await EngineService.UseAsync(client => client.RemoveImageAsync(reference, force, cancellationToken), cancellationToken);
        }

        return removed;
    }

    public static async Task<List<HubImage>> SearchAsync(string term, CancellationToken cancellationToken = default)
    {
        term = term.Trim();
        if (term.Length < 2)
        {
            throw new BusinessException("Bitte mindestens zwei Zeichen eingeben.", "Term");
        }

        return await EngineService.UseAsync(client => client.SearchImagesAsync(term, 25, cancellationToken), cancellationToken);
    }

    /// <summary>docker image prune: the untagged images, or (<paramref name="allUnused"/>) every image no container uses.</summary>
    public static async Task<PruneResult> PruneAsync(bool allUnused, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        return await EngineService.UseAsync(client => client.PruneImagesAsync(allUnused, cancellationToken), cancellationToken);
    }

    /// <summary>A reference as Docker writes it in full: "nginx" → "nginx:latest" (to compare tags).</summary>
    public static string Normalize(string reference)
    {
        reference = reference.Trim();
        if (reference.StartsWith("docker.io/library/", StringComparison.Ordinal))
        {
            reference = reference[18..];
        }
        else if (reference.StartsWith("docker.io/", StringComparison.Ordinal))
        {
            reference = reference[10..];
        }

        if (reference.Contains('@', StringComparison.Ordinal) || reference.StartsWith("sha256:", StringComparison.Ordinal))
        {
            return reference;
        }

        var (repository, tag) = ImageInfo.SplitTag(reference);
        return $"{repository}:{tag}";
    }

    /// <summary>A reference of an image ("nginx", "nginx:1.27", "ghcr.io/team/app:2.0", "name@sha256:…"); the error goes to <paramref name="field"/>.</summary>
    public static string CheckReference(string reference, string field)
    {
        reference = reference.Trim();
        if (reference.Length == 0)
        {
            throw new BusinessException("Bitte ein Image angeben (z. B. nginx:latest).", field);
        }

        if (reference.StartsWith("sha256:", StringComparison.Ordinal) || HexId().IsMatch(reference))
        {
            return reference;
        }

        if (!Reference().IsMatch(reference))
        {
            throw new BusinessException("Ein Image-Name besteht aus kleinen Buchstaben, Ziffern und „/ . - _“, dahinter optional „:Version“ (z. B. nginx:1.27).", field);
        }

        return reference;
    }

    // ---- Build -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// docker build of <paramref name="folder"/> (the build context: every file, without what .dockerignore names) with its Dockerfile, tagged
    /// <paramref name="tag"/>. The lines of the build go to <paramref name="onOutput"/>; returns the id of the image.
    /// </summary>
    public static async Task<string> BuildAsync(string folder, string tag, string dockerfile = "Dockerfile", bool pull = false, bool noCache = false,
        Action<string>? onOutput = null, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            throw new BusinessException("Bitte einen Ordner wählen, der einen Dockerfile enthält.", "Folder");
        }

        dockerfile = string.IsNullOrWhiteSpace(dockerfile) ? "Dockerfile" : dockerfile.Trim().Replace('\\', '/');
        if (!File.Exists(Path.Combine(folder, dockerfile)))
        {
            throw new BusinessException($"Im Ordner gibt es keinen „{dockerfile}“.", "Dockerfile");
        }

        // the engine looks for the Dockerfile in the context it gets: its path there ("./build/Dockerfile" → "build/Dockerfile")
        var inContext = Path.GetRelativePath(Path.GetFullPath(folder), Path.GetFullPath(Path.Combine(folder, dockerfile))).Replace('\\', '/');
        if (inContext.StartsWith("../", StringComparison.Ordinal) || inContext == ".." || Path.IsPathRooted(inContext))
        {
            throw new BusinessException($"Der „{dockerfile}“ muss im gewählten Ordner liegen.", "Dockerfile");
        }

        dockerfile = inContext;
        tag = CheckReference(tag, "Tag");
        var context = await Task.Run(() => PackContext(folder, dockerfile, cancellationToken), cancellationToken);
        await using (context)
        {
            return await EngineService.UseAsync(client => client.BuildImageAsync(context, tag, dockerfile, pull, noCache, onOutput ?? (_ => { }), cancellationToken), cancellationToken);
        }
    }

    /// <summary>
    /// The build context as a tar in memory (a temporary file when large), honouring .dockerignore. The chosen Dockerfile (its path in the
    /// context, "/" between folders) and .dockerignore always go along, even when .dockerignore names them – as the docker program does.
    /// </summary>
    internal static Stream PackContext(string folder, string dockerfile, CancellationToken cancellationToken)
    {
        // Windows and macOS find the Dockerfile whatever the case of its name: so does the comparison
        var names = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var alwaysKept = new HashSet<string>([dockerfile.Replace('\\', '/'), ".dockerignore"], names);
        var ignore = DockerIgnore.Read(Path.Combine(folder, ".dockerignore"));
        var target = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        using (var tar = new TarWriter(target, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
                if (!alwaysKept.Contains(relative) && ignore.IsIgnored(relative))
                {
                    continue;
                }

                tar.WriteEntry(file, relative);
            }
        }

        target.Position = 0;
        return target;
    }

    [GeneratedRegex("^([a-z0-9]+([._-][a-z0-9]+)*(:[0-9]+)?/)?[a-z0-9]+([._-]+[a-z0-9]+)*(/[a-z0-9]+([._-]+[a-z0-9]+)*)*(:[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})?(@sha256:[a-f0-9]{64})?$")]
    private static partial Regex Reference();

    [GeneratedRegex("^[a-f0-9]{12,64}$")]
    private static partial Regex HexId();
}

/// <summary>The rules of a .dockerignore (globs with *, ** and ?, "!" to take a file back in; the last matching rule wins).</summary>
internal sealed class DockerIgnore
{
    private readonly List<(Regex Pattern, bool Exclude)> _rules = [];

    public static DockerIgnore Read(string path)
    {
        var ignore = new DockerIgnore();
        if (File.Exists(path))
        {
            foreach (var raw in File.ReadAllLines(path))
            {
                ignore.Add(raw);
            }
        }

        return ignore;
    }

    public void Add(string line)
    {
        line = line.Trim();
        if (line.Length == 0 || line.StartsWith('#'))
        {
            return;
        }

        var exclude = !line.StartsWith('!');
        var pattern = (exclude ? line : line[1..]).Trim().Replace('\\', '/').TrimStart('/').TrimEnd('/');
        if (pattern.StartsWith("./", StringComparison.Ordinal))
        {
            pattern = pattern[2..];
        }

        var regex = "^" + Regex.Escape(pattern).Replace(@"\*\*/", "(.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]") + "(/.*)?$";
        _rules.Add((new Regex(regex, RegexOptions.CultureInvariant), exclude));
    }

    public bool IsIgnored(string relativePath)
    {
        var ignored = false;
        foreach (var (pattern, exclude) in _rules)
        {
            if (pattern.IsMatch(relativePath))
            {
                ignored = exclude;
            }
        }

        return ignored;
    }
}
