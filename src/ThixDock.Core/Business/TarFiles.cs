using System.Formats.Tar;
using System.IO.Compression;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The tar archives the engine reads and writes (docker cp): the entries of a folder from an archive's headers, one file out of an archive, an
/// archive of files of this computer, and an archive re-rooted at its folder (an export of a volume). Only the business layer uses it.
/// </summary>
internal static class TarFiles
{
    /// <summary>More entries than this in an archive read for a listing: the folder is too big to read without a shell.</summary>
    internal const int MaxListingEntries = 200_000;

    /// <summary>
    /// The entries right in the folder an archive holds (GET archive of a folder: its first entry is the folder itself, "data/", then
    /// "data/a", "data/b/c" …); only the headers count, the data of the files is skipped.
    /// </summary>
    public static async Task<List<FileEntry>> ReadListingAsync(Stream tar, string parentPath, CancellationToken cancellationToken)
    {
        var entries = new List<FileEntry>();
        await using var reader = new TarReader(tar, leaveOpen: true);
        string? root = null;
        var seen = 0;
        while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
        {
            if (entry.EntryType == TarEntryType.GlobalExtendedAttributes)
            {
                continue;
            }

            if (++seen > MaxListingEntries)
            {
                throw new BusinessException(T("Der Ordner ist zu groß, um ihn ohne Shell im Container zu lesen. Öffne einen Unterordner.", "The folder is too large to read without a shell in the container. Open a subfolder."));
            }

            var name = CleanName(entry.Name);
            if (root is null)
            {
                root = entry.EntryType == TarEntryType.Directory ? name : "";
                if (entry.EntryType == TarEntryType.Directory)
                {
                    continue;
                }
            }

            var relative = root.Length == 0 ? name : name.StartsWith(root + "/", StringComparison.Ordinal) ? name[(root.Length + 1)..] : "";
            if (relative.Length == 0 || relative.Contains('/', StringComparison.Ordinal))
            {
                continue;
            }

            entries.Add(new FileEntry(relative, ContainerFileService.Combine(parentPath, relative), KindOf(entry.EntryType), entry.Length,
                (int)entry.Mode & 0x1FF, entry.ModificationTime));
        }

        return entries;
    }

    /// <summary>The first regular file of an archive (GET archive of a file) into <paramref name="target"/>; false when there is none.</summary>
    public static async Task<bool> ExtractFileAsync(Stream tar, Stream target, CancellationToken cancellationToken)
    {
        await using var reader = new TarReader(tar, leaveOpen: true);
        while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
        {
            if (entry.EntryType == TarEntryType.GlobalExtendedAttributes)
            {
                continue;
            }

            if (KindOf(entry.EntryType) != FileKind.File || entry.EntryType == TarEntryType.HardLink)
            {
                continue;
            }

            if (entry.DataStream is { } data)
            {
                await data.CopyToAsync(target, cancellationToken);
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// An archive of files and folders of this computer, each under its own name (a folder with everything in it; links are kept as links,
    /// never followed). Written to a temporary file that goes away when the stream is closed.
    /// </summary>
    public static async Task<FileStream> CreateAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var file = TemporaryFile();
        try
        {
            await using (var writer = new TarWriter(file, TarEntryFormat.Pax, leaveOpen: true))
            {
                foreach (var path in paths)
                {
                    var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    await AddAsync(writer, full, Path.GetFileName(full), cancellationToken);
                }
            }

            file.Position = 0;
            return file;
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    private static async Task AddAsync(TarWriter writer, string path, string entryName, CancellationToken cancellationToken)
    {
        var attributes = File.GetAttributes(path);
        if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            await writer.WriteEntryAsync(path, entryName, cancellationToken);
            return;
        }

        await writer.WriteEntryAsync(path, entryName + "/", cancellationToken);
        foreach (var child in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal))
        {
            await AddAsync(writer, child, entryName + "/" + Path.GetFileName(child), cancellationToken);
        }
    }

    /// <summary>
    /// An archive of a folder ("v/", "v/a" …) as an archive of what is in it ("a" …), gzipped when <paramref name="gzip"/>: an export of a volume
    /// that unpacks into any folder.
    /// </summary>
    public static async Task RebaseAsync(Stream tar, Stream output, bool gzip, CancellationToken cancellationToken)
    {
        await using var compressed = gzip ? new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true) : null;
        await using var reader = new TarReader(tar, leaveOpen: true);
        await using var writer = new TarWriter(compressed ?? output, TarEntryFormat.Pax, leaveOpen: true);
        string? root = null;
        while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
        {
            if (entry.EntryType == TarEntryType.GlobalExtendedAttributes)
            {
                continue;
            }

            var name = CleanName(entry.Name);
            if (root is null)
            {
                root = entry.EntryType == TarEntryType.Directory ? name : "";
                if (entry.EntryType == TarEntryType.Directory)
                {
                    continue;
                }
            }

            var relative = Strip(name, root);
            if (relative.Length == 0)
            {
                continue;
            }

            var copy = entry.Format == TarEntryFormat.Pax ? entry : new PaxTarEntry(entry);
            copy.Name = entry.EntryType == TarEntryType.Directory ? relative + "/" : relative;
            if (entry.EntryType == TarEntryType.HardLink)
            {
                copy.LinkName = Strip(CleanName(entry.LinkName), root);
            }

            await writer.WriteEntryAsync(copy, cancellationToken);
        }
    }

    /// <summary>
    /// A tar or tar.gz file of this computer as a plain tar in a temporary file (it goes away when the stream is closed); a file that is no
    /// archive is a BusinessException.
    /// </summary>
    public static async Task<FileStream> OpenArchiveAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            throw new BusinessException(F("Die Datei {0} gibt es nicht.", "The file {0} does not exist.", path));
        }

        var file = TemporaryFile();
        try
        {
            await using (var source = File.OpenRead(path))
            {
                var magic = new byte[2];
                var read = await source.ReadAtLeastAsync(magic, 2, throwOnEndOfStream: false, cancellationToken);
                source.Position = 0;
                if (read == 2 && magic[0] == 0x1F && magic[1] == 0x8B)
                {
                    await using var unzipped = new GZipStream(source, CompressionMode.Decompress);
                    await unzipped.CopyToAsync(file, cancellationToken);
                }
                else
                {
                    await source.CopyToAsync(file, cancellationToken);
                }
            }

            file.Position = 0;
            await using (var reader = new TarReader(file, leaveOpen: true))
            {
                if (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is null)
                {
                    throw new InvalidDataException("empty");
                }
            }

            file.Position = 0;
            return file;
        }
        catch (Exception exception) when (exception is InvalidDataException or FormatException or EndOfStreamException)
        {
            await file.DisposeAsync();
            throw new BusinessException(F("{0} ist kein tar- oder tar.gz-Archiv.", "{0} is not a tar or tar.gz archive.", Path.GetFileName(path)));
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    private static FileStream TemporaryFile() => new(Path.Combine(Path.GetTempPath(), $"thixdock-{Guid.NewGuid():N}.tar"), FileMode.CreateNew, FileAccess.ReadWrite,
        FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);

    /// <summary>"./data/a/" → "data/a"; "/" and "." → "". A backslash stays: the engine's archives separate with "/", and Linux allows "\" in a name.</summary>
    internal static string CleanName(string name)
    {
        while (name.StartsWith("./", StringComparison.Ordinal))
        {
            name = name[2..];
        }

        name = name.Trim('/');
        return name == "." ? "" : name;
    }

    private static string Strip(string name, string root) =>
        root.Length == 0 ? name : name == root ? "" : name.StartsWith(root + "/", StringComparison.Ordinal) ? name[(root.Length + 1)..] : name;

    private static FileKind KindOf(TarEntryType type) => type switch
    {
        TarEntryType.Directory => FileKind.Directory,
        TarEntryType.SymbolicLink => FileKind.Link,
        TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile or TarEntryType.HardLink => FileKind.File,
        _ => FileKind.Other,
    };
}
