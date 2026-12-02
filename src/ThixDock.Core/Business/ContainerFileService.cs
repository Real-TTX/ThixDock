using System.Globalization;
using System.Text;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;
using ThixDock.Core.Platform;

namespace ThixDock.Core.Business;

/// <summary>
/// The files of a running container (the tab "Dateien"): a folder's entries with what changed since the container was created, download a file
/// or a folder, show a small text file, upload files into a folder, delete; and the folders of this computer a container mounts (bind mounts),
/// opened in Explorer or Finder. A folder is listed by a shell in the container (sh and stat, as in every image with busybox or coreutils); an
/// image without a shell is read from the headers of the folder's archive. Upload and delete check <see cref="AccessGuard.EnsureWritable"/> first.
/// </summary>
public static class ContainerFileService
{
    /// <summary>The largest file that is shown as text (bigger ones are downloaded).</summary>
    public const long MaxTextSize = 1024 * 1024;

    internal const string NotRunningMessage = "Der Container läuft nicht – seine Dateien gibt es hier nur, solange er läuft. Starte ihn, um sie zu sehen.";

    private static readonly TimeSpan ListTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DeleteTimeout = TimeSpan.FromMinutes(30);

    /// <summary>The script that lists a folder: one line "mode in hex|size|modified (seconds)|name" per entry, hidden ones too; exit 3: no folder.</summary>
    private const string ListScript = "cd -- \"$1\" || exit 3; stat -c '%f|%s|%Y|%n' -- .[!.]* ..?* * 2>/dev/null; exit 0";

    /// <summary>The entries of a folder of a running container (folders first), each marked when it changed since the container was created.</summary>
    public static async Task<FileListing> ListAsync(string containerId, string path, CancellationToken cancellationToken = default)
    {
        var directory = NormalizePath(path);
        await EnsureRunningAsync(containerId, cancellationToken);
        var changes = await ChangesAsync(containerId, cancellationToken);
        var entries = await ListByShellAsync(containerId, directory, cancellationToken);
        var fromArchive = entries is null;
        entries ??= await ListByArchiveAsync(containerId, directory, cancellationToken);
        var marked = entries.Select(entry => changes.TryGetValue(entry.Path, out var change) ? entry with { Change = change } : entry);
        return new FileListing(directory, Sorted(marked), fromArchive);
    }

    /// <summary>Downloads a file (its content) or a folder (a tar archive, gzipped when the name ends in .gz or .tgz) to <paramref name="targetFile"/>.</summary>
    public static Task DownloadAsync(string containerId, string path, string targetFile, CancellationToken cancellationToken = default) =>
        DownloadPathAsync(containerId, NormalizePath(path), targetFile, cancellationToken);

    /// <summary>A small text file (up to <see cref="MaxTextSize"/>) to read.</summary>
    public static async Task<string> ReadTextAsync(string containerId, string path, CancellationToken cancellationToken = default)
    {
        await EnsureRunningAsync(containerId, cancellationToken);
        return await ReadTextPathAsync(containerId, NormalizePath(path), cancellationToken);
    }

    /// <summary>Copies files and folders of this computer into the folder <paramref name="directory"/> of the container (same names are replaced).</summary>
    public static async Task UploadAsync(string containerId, string directory, IReadOnlyList<string> localPaths, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        directory = NormalizePath(directory);
        if (localPaths.Count == 0)
        {
            throw new BusinessException("Bitte zuerst Dateien wählen.");
        }

        if (localPaths.FirstOrDefault(local => !File.Exists(local) && !Directory.Exists(local)) is { } missing)
        {
            throw new BusinessException($"{missing} gibt es nicht.");
        }

        await EnsureRunningAsync(containerId, cancellationToken);
        await using var tar = await TarFiles.CreateAsync(localPaths, cancellationToken);
        await EngineService.UseAsync(client => client.PutArchiveAsync(containerId, directory, tar, cancellationToken), cancellationToken);
    }

    /// <summary>Deletes a file or a folder (with everything in it) in a running container.</summary>
    public static async Task DeleteAsync(string containerId, string path, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        path = NormalizePath(path);
        if (path == "/")
        {
            throw new BusinessException("Das Wurzelverzeichnis lässt sich nicht löschen.");
        }

        await EnsureRunningAsync(containerId, cancellationToken);
        var result = await EngineService.UseAsync(client => client.RunExecAsync(containerId, ["rm", "-rf", "--", path], DeleteTimeout, cancellationToken), cancellationToken);
        if (IsMissingProgram(result))
        {
            throw new BusinessException("Dieses Image hat kein rm – ohne Programme im Container lässt sich dort nichts löschen.");
        }

        if (result.ExitCode != 0)
        {
            throw new BusinessException($"{path} wurde nicht gelöscht: {FirstLine(result.Error, $"Code {result.ExitCode}")}");
        }
    }

    // ---- Folders of this computer -----------------------------------------------------------------------------------------

    /// <summary>
    /// The folder or file of this computer a bind mount shows (on an engine of this computer and when it exists here), or null: "/mnt/c/x" of the
    /// ThixDock engine and "/run/desktop/mnt/host/c/x" of Docker Desktop are "C:\x" on Windows; on macOS the path is the same.
    /// </summary>
    public static string? HostPathOf(ContainerMount mount)
    {
        if (mount.Type != "bind" || EngineService.Current is not { } target || target.IsRemote || LocalPathOf(mount.Source) is not { } path)
        {
            return null;
        }

        return Directory.Exists(path) || File.Exists(path) ? path : null;
    }

    /// <summary>Opens the folder of a bind mount in Explorer or Finder (a file: the folder around it with the file chosen).</summary>
    public static void OpenHostPath(ContainerMount mount)
    {
        var path = HostPathOf(mount) ?? throw new BusinessException($"{mount.Source} gibt es auf diesem Computer nicht.");
        if (Directory.Exists(path))
        {
            FileSystemActions.Open(path);
        }
        else
        {
            FileSystemActions.Reveal(path);
        }
    }

    /// <summary>The path of this computer for a source of a bind as the engine shows it (null: none of this computer).</summary>
    internal static string? LocalPathOf(string source)
    {
        if (source.Length == 0)
        {
            return null;
        }

        if (!OperatingSystem.IsWindows())
        {
            const string desktopPrefix = "/host_mnt/";
            return source.StartsWith(desktopPrefix, StringComparison.Ordinal) ? "/" + source[desktopPrefix.Length..] : source.StartsWith('/') ? source : null;
        }

        if (source.Length >= 3 && char.IsAsciiLetter(source[0]) && source[1] == ':' && source[2] is '\\' or '/')
        {
            return source.Replace('/', '\\');
        }

        foreach (var prefix in new[] { "/run/desktop/mnt/host/", "/mnt/host/", "/host_mnt/", "/mnt/" })
        {
            if (!source.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = source[prefix.Length..];
            if (rest.Length == 0 || !char.IsAsciiLetter(rest[0]) || (rest.Length > 1 && rest[1] != '/'))
            {
                return null;
            }

            return $"{char.ToUpperInvariant(rest[0])}:\\{rest[Math.Min(rest.Length, 2)..].Replace('/', '\\')}";
        }

        return null;
    }

    // ---- Paths ----------------------------------------------------------------------------------------------------------

    /// <summary>A path of the container as "/a/b": slashes, no "." or "..", no slash at the end; empty is "/".</summary>
    public static string NormalizePath(string path)
    {
        var parts = new List<string>();
        foreach (var part in (path ?? "").Trim().Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part)
            {
                case ".":
                    break;
                case "..":
                    if (parts.Count > 0)
                    {
                        parts.RemoveAt(parts.Count - 1);
                    }

                    break;
                default:
                    parts.Add(part);
                    break;
            }
        }

        return "/" + string.Join('/', parts);
    }

    /// <summary>The folder a path is in ("/" stays "/").</summary>
    public static string Parent(string path)
    {
        path = NormalizePath(path);
        var slash = path.LastIndexOf('/');
        return slash <= 0 ? "/" : path[..slash];
    }

    public static string Combine(string directory, string name) => NormalizePath(directory.TrimEnd('/') + "/" + name);

    // ---- Shared with the volumes --------------------------------------------------------------------------------------------

    /// <summary>A file or folder of a container (also one that never ran: the helper of a volume) to a file of this computer.</summary>
    internal static async Task DownloadPathAsync(string containerId, string path, string targetFile, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(targetFile))
        {
            throw new BusinessException("Bitte eine Zieldatei wählen.");
        }

        var stat = await EngineService.UseAsync(client => client.StatPathAsync(containerId, path, cancellationToken), cancellationToken);
        if (stat.Kind == FileKind.Link)
        {
            throw new BusinessException($"{path} ist eine Verknüpfung{(stat.LinkTarget.Length > 0 ? $" auf {stat.LinkTarget}" : "")} – lade ihr Ziel herunter.");
        }

        try
        {
            await using var target = File.Create(targetFile);
            if (stat.Kind == FileKind.Directory)
            {
                var gzip = targetFile.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) || targetFile.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);
                await EngineService.UseAsync(client => client.GetArchiveAsync(containerId, path, (tar, token) => gzip ? GzipAsync(tar, target, token) : tar.CopyToAsync(target, token),
                    cancellationToken), cancellationToken);
                return;
            }

            var found = false;
            await EngineService.UseAsync(client => client.GetArchiveAsync(containerId, path, async (tar, token) => found = await TarFiles.ExtractFileAsync(tar, target, token),
                cancellationToken), cancellationToken);
            if (!found)
            {
                throw new BusinessException($"{path} ist keine Datei, die sich herunterladen lässt.");
            }
        }
        catch (Exception exception) when (exception is not BusinessException and (IOException or UnauthorizedAccessException))
        {
            TryDelete(targetFile);
            throw new BusinessException($"{targetFile} lässt sich nicht schreiben: {exception.Message}");
        }
        catch
        {
            TryDelete(targetFile);
            throw;
        }
    }

    internal static async Task<string> ReadTextPathAsync(string containerId, string path, CancellationToken cancellationToken)
    {
        var stat = await EngineService.UseAsync(client => client.StatPathAsync(containerId, path, cancellationToken), cancellationToken);
        if (stat.Kind != FileKind.File)
        {
            throw new BusinessException($"{path} ist keine Datei.");
        }

        if (stat.Size > MaxTextSize)
        {
            throw new BusinessException($"{path} ist {Math.Round(stat.Size / 1024.0 / 1024.0, 1).ToString(CultureInfo.GetCultureInfo("de-DE"))} MB groß – lade die Datei herunter, um sie anzusehen.");
        }

        using var content = new MemoryStream();
        await EngineService.UseAsync(client => client.GetArchiveAsync(containerId, path, (tar, token) => TarFiles.ExtractFileAsync(tar, content, token), cancellationToken), cancellationToken);
        var bytes = content.ToArray();
        if (bytes.Contains((byte)0))
        {
            throw new BusinessException($"{path} ist keine Textdatei – lade sie herunter, um sie zu öffnen.");
        }

        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>The entries of a folder from the headers of its archive (a container without a shell, the helper of a volume).</summary>
    internal static async Task<List<FileEntry>> ListByArchiveAsync(string containerId, string directory, CancellationToken cancellationToken, string? shownPath = null)
    {
        var stat = await EngineService.UseAsync(client => client.StatPathAsync(containerId, directory, cancellationToken), cancellationToken);
        if (stat.Kind != FileKind.Directory)
        {
            throw new BusinessException($"{shownPath ?? directory} ist kein Ordner.");
        }

        var entries = new List<FileEntry>();
        await EngineService.UseAsync(client => client.GetArchiveAsync(containerId, directory, async (tar, token) => entries = await TarFiles.ReadListingAsync(tar, shownPath ?? directory, token),
            cancellationToken), cancellationToken);
        return entries;
    }

    internal static List<FileEntry> Sorted(IEnumerable<FileEntry> entries) =>
        entries.OrderBy(entry => entry.IsDirectory ? 0 : 1).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ThenBy(entry => entry.Name, StringComparer.Ordinal).ToList();

    // ---- Inside ----------------------------------------------------------------------------------------------------------

    private static async Task EnsureRunningAsync(string containerId, CancellationToken cancellationToken)
    {
        var details = await ContainerService.GetAsync(containerId, cancellationToken);
        if (!details.Info.IsRunning)
        {
            throw new BusinessException(NotRunningMessage);
        }
    }

    /// <summary>docker diff by path (an engine that cannot tell: no marks).</summary>
    private static async Task<Dictionary<string, FileChange>> ChangesAsync(string containerId, CancellationToken cancellationToken)
    {
        try
        {
            return await EngineService.UseAsync(client => client.GetChangesAsync(containerId, cancellationToken), cancellationToken);
        }
        catch (BusinessException)
        {
            return [];
        }
    }

    /// <summary>The entries by sh and stat in the container; null when the image has no shell (the archive has to do).</summary>
    private static async Task<List<FileEntry>?> ListByShellAsync(string containerId, string directory, CancellationToken cancellationToken)
    {
        ExecOutput result;
        try
        {
            result = await EngineService.UseAsync(client => client.RunExecAsync(containerId, ["sh", "-c", ListScript, "thixdock", directory], ListTimeout, cancellationToken), cancellationToken);
        }
        catch (BusinessException exception) when (IsMissingProgram(exception.Message))
        {
            return null;
        }

        if (IsMissingProgram(result))
        {
            return null;
        }

        if (result.ExitCode == 3)
        {
            throw new BusinessException($"{directory} ist kein Ordner oder lässt sich nicht lesen.");
        }

        if (result.ExitCode != 0)
        {
            throw new BusinessException($"Der Ordner {directory} lässt sich nicht lesen: {FirstLine(result.Error, $"Code {result.ExitCode}")}");
        }

        return ParseListing(result.Output, directory);
    }

    /// <summary>The lines of <see cref="ListScript"/> as entries ("41ed|4096|1764512345|conf.d").</summary>
    internal static List<FileEntry> ParseListing(string output, string directory)
    {
        var entries = new List<FileEntry>();
        foreach (var line in output.Split('\n'))
        {
            var parts = line.TrimEnd('\r').Split('|', 4);
            if (parts.Length < 4 || parts[3] is "" or "." or ".." || parts[3].Contains('/', StringComparison.Ordinal)
                || !uint.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var mode))
            {
                continue;
            }

            var kind = (mode & 0xF000) switch
            {
                0x4000 => FileKind.Directory,
                0x8000 => FileKind.File,
                0xA000 => FileKind.Link,
                _ => FileKind.Other,
            };
            long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);
            DateTimeOffset? modified = long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;
            entries.Add(new FileEntry(parts[3], Combine(directory, parts[3]), kind, size, (int)(mode & 0x1FF), modified));
        }

        return entries;
    }

    /// <summary>The program is not in the image (an image without a shell: "executable file not found", exit 126/127).</summary>
    private static bool IsMissingProgram(ExecOutput result) =>
        result.Output.Length == 0 && (result.ExitCode is 126 or 127 || IsMissingProgram(result.Error));

    private static bool IsMissingProgram(string message) =>
        message.Contains("executable file not found", StringComparison.OrdinalIgnoreCase)
        || message.Contains("no such file or directory: unknown", StringComparison.OrdinalIgnoreCase)
        || message.Contains("OCI runtime exec failed", StringComparison.OrdinalIgnoreCase);

    private static string FirstLine(string text, string fallback) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? fallback;

    private static async Task GzipAsync(Stream source, Stream target, CancellationToken cancellationToken)
    {
        await using var gzip = new System.IO.Compression.GZipStream(target, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true);
        await source.CopyToAsync(gzip, cancellationToken);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
