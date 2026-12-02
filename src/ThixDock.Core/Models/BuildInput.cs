namespace ThixDock.Core.Models;

/// <summary>
/// What "Image bauen" asks for: the folder that is the build context, the Dockerfile in it, the tag, the stage to stop at (empty: the last one),
/// the platform (empty: the engine's own), build arguments and labels (NAME = value rows) and the switches "pull" and "no cache".
/// </summary>
public sealed record BuildInput(
    string Folder,
    string Tag,
    string Dockerfile = "Dockerfile",
    string Target = "",
    string Platform = "",
    IReadOnlyList<EnvironmentVariable>? BuildArgs = null,
    IReadOnlyList<EnvironmentVariable>? Labels = null,
    bool Pull = false,
    bool NoCache = false);

/// <summary>
/// A checked build as it goes to the engine: the Dockerfile as its path in the context ("/" between folders), the build arguments and labels
/// without empty rows, and the builder that runs it.
/// </summary>
public sealed record BuildRequest(
    string Tag,
    string Dockerfile,
    string Target,
    string Platform,
    IReadOnlyDictionary<string, string> BuildArgs,
    IReadOnlyDictionary<string, string> Labels,
    bool Pull,
    bool NoCache,
    BuilderKind Builder);

/// <summary>
/// What a Dockerfile tells before a build: its named stages (FROM … AS name), the first thing in it only BuildKit can do – the classic builder fails
/// on it – (or null), and whether it starts with a "# syntax=" directive (it picks BuildKit's frontend; the classic builder passes over it).
/// </summary>
public sealed record DockerfileFacts(IReadOnlyList<string> Stages, string? BuildKitFeature, bool HasSyntaxDirective = false)
{
    public static readonly DockerfileFacts None = new([], null);
}

/// <summary>The builder an engine runs a build with.</summary>
public enum BuilderKind
{
    /// <summary>The classic builder of dockerd (deprecated: no RUN --mount, no heredocs, no COPY/ADD --chmod or --link; "# syntax=" is ignored).</summary>
    Classic,

    /// <summary>BuildKit, the builder of "docker build" since Docker 23.</summary>
    BuildKit,
}
