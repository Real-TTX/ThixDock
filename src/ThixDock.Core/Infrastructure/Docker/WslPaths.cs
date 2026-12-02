using System.Text.Json.Nodes;

namespace ThixDock.Core.Infrastructure.Docker;

/// <summary>
/// Folders of Windows as the ThixDock engine (dockerd in WSL) sees them: "C:\Users\anna\x" is "/mnt/c/Users/anna/x" there. Docker Desktop
/// translates the drive paths of a bind itself; a plain dockerd splits "C:\x:/app" at its colons and refuses it. Only drive paths are translated:
/// a share (\\server\share, \\wsl$\…) has no path under /mnt, and a name without a drive is a volume.
/// </summary>
internal static class WslPaths
{
    private const string MountRoot = "/mnt/";

    /// <summary>"C:\x", "C:/x", "c:\": an absolute path on a drive of Windows.</summary>
    public static bool IsDrivePath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';

    /// <summary>"C:\Users\anna\x" → "/mnt/c/Users/anna/x", "C:\" → "/mnt/c"; null when the path is on no drive.</summary>
    public static string? ToWsl(string windowsPath)
    {
        if (!IsDrivePath(windowsPath))
        {
            return null;
        }

        var rest = windowsPath[2..].Replace('\\', '/').TrimEnd('/');
        return $"{MountRoot}{char.ToLowerInvariant(windowsPath[0])}{rest}";
    }

    /// <summary>"/mnt/c/Users/anna/x" → "C:\Users\anna\x", "/mnt/c" → "C:\"; null when the path is no folder of a drive.</summary>
    public static string? ToWindows(string wslPath)
    {
        if (!wslPath.StartsWith(MountRoot, StringComparison.Ordinal) || wslPath.Length < MountRoot.Length + 1 || !char.IsAsciiLetterLower(wslPath[MountRoot.Length]))
        {
            return null;
        }

        var rest = wslPath[(MountRoot.Length + 1)..];
        if (rest.Length > 0 && rest[0] != '/')
        {
            return null; // /mnt/data is no drive
        }

        var folder = rest.Trim('/').Replace('/', '\\');
        return $"{char.ToUpperInvariant(wslPath[MountRoot.Length])}:\\{folder}";
    }

    /// <summary>
    /// A bind of HostConfig.Binds with a drive path ("C:\src:/app:ro") with the path of WSL ("/mnt/c/src:/app:ro"); null when there is nothing to
    /// translate (a volume, a path of Linux, no target).
    /// </summary>
    public static string? TranslateBind(string bind)
    {
        if (!IsDrivePath(bind))
        {
            return null;
        }

        // the drive's colon is the second character: the next one ends the folder
        var end = bind.IndexOf(':', 2);
        if (end < 0 || ToWsl(bind[..end]) is not { } source)
        {
            return null;
        }

        return source + bind[end..];
    }

    /// <summary>
    /// The body of "POST /containers/create" with the drive paths of HostConfig.Binds and of the binds in HostConfig.Mounts translated. True when
    /// something changed.
    /// </summary>
    public static bool TranslateCreateBody(JsonNode? body)
    {
        if (body is not JsonObject root || root["HostConfig"] is not JsonObject host)
        {
            return false;
        }

        var changed = false;
        if (host["Binds"] is JsonArray binds)
        {
            for (var index = 0; index < binds.Count; index++)
            {
                if (binds[index] is JsonValue value && value.TryGetValue<string>(out var bind) && TranslateBind(bind) is { } translated)
                {
                    binds[index] = translated;
                    changed = true;
                }
            }
        }

        if (host["Mounts"] is JsonArray mounts)
        {
            foreach (var mount in mounts.OfType<JsonObject>())
            {
                if (mount["Type"] is JsonValue type && type.TryGetValue<string>(out var kind) && string.Equals(kind, "bind", StringComparison.OrdinalIgnoreCase)
                    && mount["Source"] is JsonValue source && source.TryGetValue<string>(out var path) && ToWsl(path) is { } translated)
                {
                    mount["Source"] = translated;
                    changed = true;
                }
            }
        }

        return changed;
    }
}
