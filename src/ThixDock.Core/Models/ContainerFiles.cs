namespace ThixDock.Core.Models;

/// <summary>What a path in a container or a volume is.</summary>
public enum FileKind
{
    File,
    Directory,
    Link,

    /// <summary>A device, a pipe, a socket.</summary>
    Other,
}

/// <summary>What happened to a path since the container was created (docker diff); volumes have none.</summary>
public enum FileChange
{
    None,
    Changed,
    Added,
    Deleted,
}

/// <summary>One entry of a folder in a container or a volume.</summary>
/// <param name="Mode">The permission bits (0755).</param>
public sealed record FileEntry(string Name, string Path, FileKind Kind, long Size, int Mode, DateTimeOffset? Modified, FileChange Change = FileChange.None)
{
    public bool IsDirectory => Kind == FileKind.Directory;

    /// <summary>"rwxr-xr-x" with "d" or "l" in front.</summary>
    public string ModeText
    {
        get
        {
            var kind = Kind switch
            {
                FileKind.Directory => 'd',
                FileKind.Link => 'l',
                FileKind.Other => '?',
                _ => '-',
            };
            var bits = new char[10];
            bits[0] = kind;
            const string letters = "rwxrwxrwx";
            for (var index = 0; index < 9; index++)
            {
                bits[index + 1] = (Mode & (1 << (8 - index))) != 0 ? letters[index] : '-';
            }

            return new string(bits);
        }
    }
}

/// <summary>A folder of a container or a volume: its entries (folders first), and whether they were read from an archive (an image without a shell).</summary>
public sealed record FileListing(string Path, IReadOnlyList<FileEntry> Entries, bool FromArchive = false);

/// <summary>What the engine says about one path (HEAD /containers/{id}/archive).</summary>
public sealed record PathStat(string Name, long Size, FileKind Kind, int Mode, DateTimeOffset? Modified, string LinkTarget);
