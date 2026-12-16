using System.Text;
using System.Text.RegularExpressions;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// Building an image (docker build): the checks of "Image bauen" (folder, Dockerfile, tag, stage, platform, build arguments, labels), what a Dockerfile
/// tells before a build (its stages, what only BuildKit can do) and the build itself with the context as a tar (<see cref="PackContext"/>).
/// </summary>
public static partial class ImageService
{
    /// <summary>The platforms the form offers (besides "the engine's own").</summary>
    public static readonly IReadOnlyList<string> BuildPlatforms = ["linux/amd64", "linux/arm64"];

    /// <summary>The platforms a build takes: Docker's names of the Linux platforms its images are made for.</summary>
    private static readonly HashSet<string> KnownPlatforms =
        ["linux/amd64", "linux/arm64", "linux/arm64/v8", "linux/arm/v7", "linux/arm/v6", "linux/386", "linux/ppc64le", "linux/s390x", "linux/riscv64"];

    /// <summary>
    /// The builder ThixDock asks the engine for – THE place to switch to BuildKit. It is the classic builder of dockerd, because BuildKit through
    /// the plain Engine API is not certain: <c>POST /build?version=2</c> takes the context tar of the request body, but "docker build" always opens
    /// a session next to it (<c>POST /session</c>, gRPC over the hijacked connection) that hands over the credentials of private base images,
    /// secrets and SSH, and whether Docker Desktop and the ThixDock engine's dockerd build without it was never checked against a real engine.
    /// To switch: return <see cref="BuilderKind.BuildKit"/> here (DockerClient then sends version=2), decode the progress in
    /// DockerClient.BuildImageAsync – JSON lines with id "moby.buildkit.trace" whose aux is a base64 protobuf moby.buildkit.v1.StatusResponse
    /// (vertexes = the steps, logs = their output) – and take the image id from the aux of id "moby.image.id".
    /// </summary>
    public static BuilderKind Builder => BuilderKind.Classic;

    /// <summary>
    /// docker build of <see cref="BuildInput.Folder"/> (the build context: every file, without what .dockerignore names) with its Dockerfile,
    /// tagged <see cref="BuildInput.Tag"/>, up to its stage, for its platform, with its build arguments and labels. The lines of the build go to
    /// <paramref name="onOutput"/>; returns the id of the image.
    /// </summary>
    public static async Task<string> BuildAsync(BuildInput input, Action<string>? onOutput = null, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        var request = CheckBuild(input);
        var folder = input.Folder.Trim();
        var context = await Task.Run(() => PackContext(folder, request.Dockerfile, cancellationToken), cancellationToken);
        await using (context)
        {
            return await EngineService.UseAsync(client => client.BuildImageAsync(context, request, onOutput ?? (_ => { }), cancellationToken), cancellationToken);
        }
    }

    /// <summary>Checks a build and turns it into what goes to the engine; an error names its field (a property of <see cref="BuildInput"/>).</summary>
    public static BuildRequest CheckBuild(BuildInput input)
    {
        var folder = input.Folder.Trim();
        if (folder.Length == 0 || !Directory.Exists(folder))
        {
            throw new BusinessException(T("Bitte einen Ordner wählen, der einen Dockerfile enthält.", "Please choose a folder that contains a Dockerfile."), nameof(BuildInput.Folder));
        }

        var dockerfile = DockerfileInContext(folder, input.Dockerfile);
        var tag = CheckBuildTag(input.Tag);
        var target = CheckTarget(input.Target, ReadDockerfile(folder, dockerfile).Stages);
        var platform = CheckPlatform(input.Platform);
        var buildArgs = CheckBuildArgs(input.BuildArgs);
        var labels = VolumeService.Pairs(input.Labels, nameof(BuildInput.Labels));
        return new BuildRequest(tag, dockerfile, target, platform, buildArgs, labels, input.Pull, input.NoCache, Builder);
    }

    /// <summary>
    /// What the Dockerfile in <paramref name="folder"/> tells (its stages, what only BuildKit can do); <see cref="DockerfileFacts.None"/> when there
    /// is none to read (yet).
    /// </summary>
    public static DockerfileFacts ReadDockerfile(string folder, string dockerfile)
    {
        folder = folder.Trim();
        if (folder.Length == 0)
        {
            return DockerfileFacts.None;
        }

        try
        {
            var file = new FileInfo(Path.Combine(folder, string.IsNullOrWhiteSpace(dockerfile) ? "Dockerfile" : dockerfile.Trim()));
            return file.Exists && file.Length <= 1_000_000 ? ParseDockerfile(File.ReadAllText(file.FullName)) : DockerfileFacts.None;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return DockerfileFacts.None;
        }
    }

    /// <summary>
    /// Reads a Dockerfile as Docker does: the parser directives at its top ("# syntax=", "# escape="), instructions over several lines (the escape
    /// character at the end), comments, and heredocs (their lines are no instructions). Returns its named stages in order, the first thing only
    /// BuildKit can do and whether it has a "# syntax=" directive – no BuildKit feature: the classic builder passes over that line.
    /// </summary>
    public static DockerfileFacts ParseDockerfile(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var index = 0;
        var escape = '\\';
        var syntax = false;
        string? feature = null;
        for (; index < lines.Length && Directive().Match(lines[index]) is { Success: true } directive; index++)
        {
            var name = directive.Groups["name"].Value.ToLowerInvariant();
            if (name == "syntax")
            {
                syntax = true;
            }
            else if (name == "escape" && directive.Groups["value"].Value.Trim() == "`")
            {
                escape = '`';
            }
        }

        var stages = new List<string>();
        var instruction = new StringBuilder();
        for (; index < lines.Length; index++)
        {
            var line = lines[index].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.EndsWith(escape))
            {
                instruction.Append(line[..^1]).Append(' ');
                continue;
            }

            var complete = instruction.Append(line).ToString().Trim();
            instruction.Clear();
            feature ??= BuildKitFeatureOf(complete);
            if (Stage().Match(complete) is { Success: true } stage && !stages.Contains(stage.Groups["name"].Value, StringComparer.OrdinalIgnoreCase))
            {
                stages.Add(stage.Groups["name"].Value);
            }

            if (HeredocInstruction().IsMatch(complete))
            {
                foreach (Match heredoc in Heredoc().Matches(complete))
                {
                    index = EndOfHeredoc(lines, index, heredoc.Groups["word"].Value, heredoc.Groups["dash"].Success);
                }
            }
        }

        return new DockerfileFacts(stages, feature, syntax);
    }

    /// <summary>The Dockerfile's path in the context ("./build/Dockerfile" → "build/Dockerfile"): the engine looks for it in the context it gets.</summary>
    private static string DockerfileInContext(string folder, string dockerfile)
    {
        dockerfile = string.IsNullOrWhiteSpace(dockerfile) ? "Dockerfile" : dockerfile.Trim().Replace('\\', '/');
        if (!File.Exists(Path.Combine(folder, dockerfile)))
        {
            throw new BusinessException(F("Im Ordner gibt es keinen „{0}“.", "The folder has no “{0}”.", dockerfile), nameof(BuildInput.Dockerfile));
        }

        var inContext = Path.GetRelativePath(Path.GetFullPath(folder), Path.GetFullPath(Path.Combine(folder, dockerfile))).Replace('\\', '/');
        if (inContext.StartsWith("../", StringComparison.Ordinal) || inContext == ".." || Path.IsPathRooted(inContext))
        {
            throw new BusinessException(F("Der „{0}“ muss im gewählten Ordner liegen.", "The “{0}” must be in the chosen folder.", dockerfile), nameof(BuildInput.Dockerfile));
        }

        return inContext;
    }

    private static string CheckBuildTag(string tag)
    {
        tag = CheckReference(tag, nameof(BuildInput.Tag));
        if (tag.Contains('@', StringComparison.Ordinal) || tag.StartsWith("sha256:", StringComparison.Ordinal))
        {
            throw new BusinessException(T("Ein Tag ist ein Name mit „:Version“, kein Digest.", "A tag is a name with “:version”, not a digest."), nameof(BuildInput.Tag));
        }

        return tag;
    }

    /// <summary>The stage to stop at: empty (the last one) or a stage of the Dockerfile (Docker compares their names without case).</summary>
    private static string CheckTarget(string target, IReadOnlyList<string> stages)
    {
        target = target.Trim();
        if (target.Length == 0)
        {
            return "";
        }

        if (!StageName().IsMatch(target))
        {
            throw new BusinessException(T("Eine Stufe heißt wie hinter „FROM … AS“: Buchstaben, Ziffern, „_“, „.“ und „-“, vorne ein Buchstabe.", "A stage is named as after “FROM … AS”: letters, digits, “_”, “.” and “-”, starting with a letter."), nameof(BuildInput.Target));
        }

        if (!stages.Contains(target, StringComparer.OrdinalIgnoreCase))
        {
            throw new BusinessException(stages.Count == 0
                ? F("Der Dockerfile hat keine Stufe mit Namen („FROM … AS name“) – „{0}“ gibt es nicht.", "The Dockerfile has no named stage (“FROM … AS name”) – “{0}” does not exist.", target)
                : F("Der Dockerfile hat keine Stufe „{0}“ (sondern {1}).", "The Dockerfile has no stage “{0}” (but {1}).", target,
                    string.Join(", ", stages.Select(stage => F("„{0}“", "“{0}”", stage)))), nameof(BuildInput.Target));
        }

        return target;
    }

    private static string CheckPlatform(string platform)
    {
        platform = platform.Trim().ToLowerInvariant();
        if (platform.Length > 0 && !KnownPlatforms.Contains(platform))
        {
            throw new BusinessException(T("Bitte eine Plattform wie linux/amd64 oder linux/arm64 wählen – leer baut für die Plattform der Engine.", "Please choose a platform like linux/amd64 or linux/arm64 – empty builds for the engine's platform."), nameof(BuildInput.Platform));
        }

        return platform;
    }

    /// <summary>Build arguments: the names an ARG of the Dockerfile can have (as a shell variable: letters, digits, "_"), each once.</summary>
    private static Dictionary<string, string> CheckBuildArgs(IReadOnlyList<EnvironmentVariable>? rows)
    {
        var pairs = VolumeService.Pairs(rows, nameof(BuildInput.BuildArgs));
        if (pairs.Keys.FirstOrDefault(name => !ArgumentName().IsMatch(name)) is { } wrong)
        {
            throw new BusinessException(F("„{0}“ ist kein Name für ein Build-Argument: Buchstaben, Ziffern und „_“, vorne keine Ziffer.", "“{0}” is not a name for a build argument: letters, digits and “_”, not starting with a digit.", wrong), nameof(BuildInput.BuildArgs));
        }

        return pairs;
    }

    /// <summary>What in one instruction only BuildKit can do (the classic builder fails on it), or null.</summary>
    private static string? BuildKitFeatureOf(string instruction)
    {
        if (RunFlag().Match(instruction) is { Success: true } run)
        {
            return $"RUN --{run.Groups["flag"].Value.ToLowerInvariant()}";
        }

        if (CopyFlag().Match(instruction) is { Success: true } copy)
        {
            return $"{copy.Groups["instruction"].Value.ToUpperInvariant()} --{copy.Groups["flag"].Value.ToLowerInvariant()}";
        }

        return HeredocInstruction().IsMatch(instruction) && Heredoc().IsMatch(instruction) ? "Heredocs (<<EOF)" : null;
    }

    /// <summary>The line that ends a heredoc ("EOF"; with "&lt;&lt;-" tabs before it are allowed); after the last line when it never ends.</summary>
    private static int EndOfHeredoc(string[] lines, int index, string word, bool stripTabs)
    {
        for (var next = index + 1; next < lines.Length; next++)
        {
            var line = stripTabs ? lines[next].TrimStart('\t') : lines[next];
            if (line.TrimEnd() == word)
            {
                return next;
            }
        }

        return lines.Length;
    }

    [GeneratedRegex(@"^#\s*(?<name>[a-zA-Z]+)\s*=\s*(?<value>.*)$")]
    private static partial Regex Directive();

    [GeneratedRegex(@"^FROM\s+(--\S+\s+)*\S+\s+AS\s+(?<name>\S+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Stage();

    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_.-]*$")]
    private static partial Regex StageName();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex ArgumentName();

    [GeneratedRegex(@"^RUN\s+(--\S+\s+)*--(?<flag>mount|network|security)[=\s]", RegexOptions.IgnoreCase)]
    private static partial Regex RunFlag();

    /// <summary>The flags of COPY/ADD dockerd's classic builder refuses ("the --chmod option requires BuildKit"); --chown and --from it knows.</summary>
    [GeneratedRegex(@"^(?<instruction>COPY|ADD)\s+(--\S+\s+)*--(?<flag>chmod|link|exclude|parents|checksum)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CopyFlag();

    [GeneratedRegex(@"^(RUN|COPY|ADD)\s", RegexOptions.IgnoreCase)]
    private static partial Regex HeredocInstruction();

    [GeneratedRegex(@"(?<!<)<<(?<dash>-)?\s*[""']?(?<word>[A-Za-z_][A-Za-z0-9_]*)[""']?")]
    private static partial Regex Heredoc();
}
