using System.Formats.Tar;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ThixDock.Core.Models;

namespace ThixDock.Core.Infrastructure.Docker;

/// <summary>
/// The files of the demo world: every container has a small file system of its own (by its image), every volume one too; a path under a volume's
/// mount point is in the volume. The archive calls (stat, get, put), docker diff, exec without a terminal (the listing script and rm of
/// ContainerFileService; an image named "distroless" has no shell) and the helpers of VolumeService (cp and rm) work on it.
/// </summary>
internal sealed partial class DemoEngine
{
    private readonly Dictionary<string, DemoFiles> _fileSystems = [];
    private readonly Dictionary<string, (string Container, string[] Command, bool Tty)> _execCommands = [];
    private readonly Dictionary<string, int> _execExitCodes = [];

    private static bool IsBindSource(string source) => source.Contains('/', StringComparison.Ordinal) || source.Contains('\\', StringComparison.Ordinal);

    private bool IsHelperContainer(string id) => Find(id) is { } container && container.Labels.GetValueOrDefault("thixdock.helper") == "true";

    // ---- Archive ----------------------------------------------------------------------------------------------------------

    private HttpResponseMessage Archive(string id, string path, bool headOnly)
    {
        if (Find(id) is not { } container)
        {
            return NoSuchContainer(id);
        }

        var (files, inner) = Resolve(container, path);
        if (!files.Entries.TryGetValue(inner, out var file))
        {
            return Error(HttpStatusCode.NotFound, $"Could not find the file {path} in container {id}");
        }

        var response = headOnly ? Empty(HttpStatusCode.OK) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(TarOf(files, inner, Normalize(path) == "/" ? "." : NameOf(Normalize(path)))) };
        var mode = file.Kind switch
        {
            FileKind.Directory => 0x8000_0000u | (uint)file.Mode,
            FileKind.Link => (1u << 27) | 0x1FFu,
            _ => (uint)file.Mode,
        };
        var stat = new JsonObject
        {
            ["name"] = NameOf(inner),
            ["size"] = file.Content.LongLength,
            ["mode"] = mode,
            ["mtime"] = file.Modified.ToString("O", CultureInfo.InvariantCulture),
            ["linkTarget"] = file.LinkTarget,
        };
        response.Headers.TryAddWithoutValidation("X-Docker-Container-Path-Stat", Convert.ToBase64String(Encoding.UTF8.GetBytes(stat.ToJsonString())));
        return response;
    }

    /// <summary>PUT /containers/{id}/archive: unpacks the tar into the folder.</summary>
    private HttpResponseMessage HandlePut(Uri uri, byte[] body)
    {
        var path = uri.AbsolutePath.Trim('/');
        var parts = path.Split('/').Select(Uri.UnescapeDataString).ToArray();
        if (parts is not ["containers", var id, "archive"])
        {
            return Error(HttpStatusCode.NotFound, $"page not found: PUT {path}");
        }

        var directory = System.Web.HttpUtility.ParseQueryString(uri.Query)["path"] ?? "/";
        lock (_gate)
        {
            if (Find(id) is not { } container)
            {
                return NoSuchContainer(id);
            }

            var (files, inner) = Resolve(container, directory);
            if (!files.Entries.TryGetValue(inner, out var target) || target.Kind != FileKind.Directory)
            {
                return Error(HttpStatusCode.NotFound, $"Could not find the file {directory} in container {id}");
            }

            try
            {
                using var reader = new TarReader(new MemoryStream(body));
                while (reader.GetNextEntry(copyData: true) is { } entry)
                {
                    var name = entry.Name.Replace('\\', '/').Trim('/');
                    if (name is "" or ".")
                    {
                        continue;
                    }

                    var full = Normalize(inner + "/" + name);
                    switch (entry.EntryType)
                    {
                        case TarEntryType.Directory:
                            files.AddDirectory(full, Now);
                            break;
                        case TarEntryType.SymbolicLink:
                            files.AddLink(full, entry.LinkName, Now);
                            break;
                        default:
                            using (var content = new MemoryStream())
                            {
                                entry.DataStream?.CopyTo(content);
                                files.AddFile(full, content.ToArray(), (int)entry.Mode & 0x1FF, Now);
                            }

                            break;
                    }
                }
            }
            catch (InvalidDataException exception)
            {
                return Error(HttpStatusCode.BadRequest, exception.Message);
            }

            return Empty(HttpStatusCode.OK);
        }
    }

    /// <summary>docker diff of the container's own file system (volumes have none).</summary>
    private HttpResponseMessage Changes(string id)
    {
        if (Find(id) is not { } container)
        {
            return NoSuchContainer(id);
        }

        var files = ContainerFiles(container);
        return Json(new JsonArray(files.Changes.OrderBy(change => change.Key, StringComparer.Ordinal)
            .Select(change => (JsonNode)new JsonObject { ["Path"] = change.Key, ["Kind"] = change.Value }).ToArray()));
    }

    /// <summary>The archive of a path as Docker sends it: the folder itself under its name (<paramref name="root"/>), then everything in it.</summary>
    private static byte[] TarOf(DemoFiles files, string path, string root)
    {
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var key in files.Below(path))
            {
                var file = files.Entries[key];
                var name = key == path ? root : root + key[(path == "/" ? 0 : path.Length)..];
                var entry = file.Kind switch
                {
                    FileKind.Directory => new PaxTarEntry(TarEntryType.Directory, name + "/"),
                    FileKind.Link => new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = file.LinkTarget },
                    _ => new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(file.Content) },
                };
                entry.Mode = (UnixFileMode)(file.Kind == FileKind.Link ? 0x1FF : file.Mode);
                entry.ModificationTime = file.Modified;
                writer.WriteEntry(entry);
            }
        }

        return output.ToArray();
    }

    // ---- Exec without a terminal ---------------------------------------------------------------------------------------------

    private void NoteExec(string execId, DemoContainer container, string body)
    {
        var request = JsonNode.Parse(body.Length > 0 ? body : "{}")!.AsObject();
        var command = (request["Cmd"] as JsonArray ?? []).Select(node => node?.GetValue<string>() ?? "").ToArray();
        _execCommands[execId] = (container.Id, command, request["Tty"]?.GetValue<bool>() ?? false);
    }

    /// <summary>The framed output of a command run without a terminal (null: a terminal, the tiny shell answers).</summary>
    private byte[]? RunCommandExec(string execId)
    {
        lock (_gate)
        {
            if (!_execCommands.TryGetValue(execId, out var exec) || exec.Tty || Find(exec.Container) is not { } container)
            {
                return null;
            }

            if (container.Image.Contains("distroless", StringComparison.Ordinal))
            {
                _execExitCodes[execId] = 127;
                return Encoding.UTF8.GetBytes($"OCI runtime exec failed: exec failed: unable to start container process: exec: \"{exec.Command.FirstOrDefault()}\": executable file not found in $PATH: unknown\r\n");
            }

            var (code, output, error) = exec.Command switch
            {
                ["sh", "-c", var script, _, var directory] when script.StartsWith("cd -- ", StringComparison.Ordinal) => ListFolder(container, directory),
                ["rm", "-rf", "--", var path] => DeletePath(container, path),
                _ => (127, "", $"sh: {exec.Command.FirstOrDefault()}: not found\n"),
            };
            _execExitCodes[execId] = code;
            return [.. Frame(1, output), .. Frame(2, error)];
        }
    }

    private (int Code, string Output, string Error) ListFolder(DemoContainer container, string directory)
    {
        var (files, inner) = Resolve(container, directory);
        if (!files.Entries.TryGetValue(inner, out var folder) || folder.Kind != FileKind.Directory)
        {
            return (3, "", $"sh: cd: can't cd to {directory}: No such file or directory\n");
        }

        var lines = new StringBuilder();
        foreach (var key in files.Children(inner))
        {
            var file = files.Entries[key];
            var type = file.Kind switch
            {
                FileKind.Directory => 0x4000,
                FileKind.Link => 0xA000,
                _ => 0x8000,
            };
            var mode = type | (file.Kind == FileKind.Link ? 0x1FF : file.Mode);
            lines.Append(CultureInfo.InvariantCulture, $"{mode:x}|{file.Content.Length}|{file.Modified.ToUnixTimeSeconds()}|{NameOf(key)}\n");
        }

        return (0, lines.ToString(), "");
    }

    private (int Code, string Output, string Error) DeletePath(DemoContainer container, string path)
    {
        var (files, inner) = Resolve(container, path);
        files.Remove(inner);
        return (0, "", "");
    }

    private static byte[] Frame(byte stream, string text)
    {
        if (text.Length == 0)
        {
            return [];
        }

        var payload = Encoding.UTF8.GetBytes(text);
        return [stream, 0, 0, 0, (byte)(payload.Length >> 24), (byte)(payload.Length >> 16), (byte)(payload.Length >> 8), (byte)payload.Length, .. payload];
    }

    // ---- The helpers of VolumeService ---------------------------------------------------------------------------------------

    /// <summary>A helper started: it copies (cp -a /from/. /to/) or empties (sh -c "rm -rf /v/…") and ends at once.</summary>
    private HttpResponseMessage RunHelper(string id)
    {
        var container = Find(id)!;
        switch (container.Command)
        {
            case ["cp", "-a", var from, var to]:
                var (source, sourcePath) = Resolve(container, from.TrimEnd('.', '/'));
                var (target, targetPath) = Resolve(container, to.TrimEnd('/'));
                foreach (var key in source.Below(sourcePath).Where(key => key != sourcePath))
                {
                    var file = source.Entries[key];
                    var copy = Normalize(targetPath + "/" + key[(sourcePath == "/" ? 0 : sourcePath.Length)..]);
                    target.Put(copy, file);
                }

                break;
            case ["sh", "-c", var script] when script.StartsWith("rm -rf ", StringComparison.Ordinal):
                foreach (var pattern in script["rm -rf ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    var (files, folder) = Resolve(container, pattern[..pattern.LastIndexOf('/')]);
                    foreach (var child in files.Children(folder).ToList())
                    {
                        files.Remove(child);
                    }
                }

                break;
        }

        container.State = "exited";
        container.ExitCode = 0;
        container.StartedAt = Now;
        container.FinishedAt = Now;
        Raise("container", "start", container.Id, container.Name);
        Raise("container", "die", container.Id, container.Name, new Dictionary<string, string> { ["exitCode"] = "0" });
        return Empty();
    }

    private HttpResponseMessage Wait(string id) =>
        Find(id) is { } container ? Json(new JsonObject { ["StatusCode"] = container.ExitCode, ["Error"] = null }) : NoSuchContainer(id);

    /// <summary>docker rm -v: the anonymous volumes of the container go with it (named ones stay).</summary>
    private void RemoveAnonymousVolumes(DemoContainer container)
    {
        foreach (var (volume, _) in container.Mounts.Where(mount => mount.Volume.Length == 64 && mount.Volume.All(char.IsAsciiHexDigit)))
        {
            if (FindVolume(volume) is { } record && !_containers.Any(other => other.Mounts.Any(mount => mount.Volume == volume)))
            {
                _volumes.Remove(record);
                _fileSystems.Remove("volume:" + volume);
                Raise("volume", "destroy", volume, volume);
            }
        }
    }

    // ---- The file systems --------------------------------------------------------------------------------------------------

    /// <summary>The file system and the path in it of a path of a container: under a volume's mount point it is the volume's.</summary>
    private (DemoFiles Files, string Path) Resolve(DemoContainer container, string path)
    {
        path = Normalize(path);
        foreach (var (volume, target) in container.Mounts.OrderByDescending(mount => mount.Target.Length))
        {
            var mountPoint = Normalize(target);
            if (IsBindSource(volume) || (path != mountPoint && !path.StartsWith(mountPoint + "/", StringComparison.Ordinal)))
            {
                continue;
            }

            return (VolumeFiles(volume), path == mountPoint ? "/" : path[mountPoint.Length..]);
        }

        return (ContainerFiles(container), path);
    }

    private DemoFiles ContainerFiles(DemoContainer container)
    {
        if (_fileSystems.TryGetValue("container:" + container.Id, out var files))
        {
            return files;
        }

        var created = container.Created;
        files = new DemoFiles();
        foreach (var folder in new[] { "/bin", "/etc", "/home", "/root", "/tmp", "/usr/bin", "/usr/lib", "/var/log" })
        {
            files.AddDirectory(folder, created);
        }

        files.AddFile("/bin/busybox", [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0], 0x1ED, created);
        files.AddLink("/bin/sh", "/bin/busybox", created);
        foreach (var (_, target) in container.Mounts)
        {
            files.AddDirectory(Normalize(target), created);
        }

        files.AddFile("/etc/hostname", Encoding.UTF8.GetBytes(container.Id[..12] + "\n"), 0x1A4, created);
        files.AddFile("/etc/hosts", Encoding.UTF8.GetBytes($"127.0.0.1\tlocalhost\n172.20.0.{container.Name.Length % 200 + 2}\t{container.Id[..12]}\n"), 0x1A4, created);
        files.AddFile("/etc/os-release", "NAME=\"Alpine Linux\"\nID=alpine\nVERSION_ID=3.21.0\nPRETTY_NAME=\"Alpine Linux v3.21\"\n"u8.ToArray(), 0x1A4, created);
        if (container.Image.StartsWith("nginx", StringComparison.Ordinal))
        {
            files.AddFile("/etc/nginx/nginx.conf", "user  nginx;\nworker_processes  auto;\n\nevents {\n    worker_connections  1024;\n}\n\nhttp {\n    include       /etc/nginx/mime.types;\n    sendfile        on;\n    include /etc/nginx/conf.d/*.conf;\n}\n"u8.ToArray(), 0x1A4, created);
            files.AddFile("/etc/nginx/conf.d/default.conf", "server {\n    listen       80;\n    location / {\n        root   /usr/share/nginx/html;\n        index  index.html;\n    }\n}\n"u8.ToArray(), 0x1A4, created);
            files.AddFile("/usr/share/nginx/html/index.html", "<!DOCTYPE html>\n<html><head><title>Shop</title></head><body><h1>Shop</h1></body></html>\n"u8.ToArray(), 0x1A4, created);
        }
        else
        {
            files.AddFile("/app/appsettings.json", "{\n  \"Logging\": { \"LogLevel\": { \"Default\": \"Information\" } },\n  \"AllowedHosts\": \"*\"\n}\n"u8.ToArray(), 0x1A4, created);
            files.AddFile("/app/Shop.Api.dll", [0x4D, 0x5A, 0x90, 0, 3, 0, 0, 0, 4, 0, 0, 0], 0x1A4, created);
            files.AddDirectory("/app/wwwroot", created);
        }

        // what the running program wrote: docker diff shows it
        files.StartTracking();
        files.AddFile("/tmp/session.lock", Encoding.UTF8.GetBytes("1\n"), 0x1A4, container.StartedAt);
        files.AddFile("/etc/hosts", Encoding.UTF8.GetBytes($"127.0.0.1\tlocalhost\n172.20.0.{container.Name.Length % 200 + 2}\t{container.Id[..12]} {container.Name}\n"), 0x1A4, container.StartedAt);
        _fileSystems["container:" + container.Id] = files;
        return files;
    }

    private DemoFiles VolumeFiles(string volume)
    {
        if (_fileSystems.TryGetValue("volume:" + volume, out var files))
        {
            return files;
        }

        files = new DemoFiles();
        var created = Now.AddDays(-30);
        if (volume.EndsWith("db-data", StringComparison.Ordinal))
        {
            files.AddFile("/PG_VERSION", "16\n"u8.ToArray(), 0x180, created);
            files.AddFile("/postgresql.conf", "listen_addresses = '*'\nmax_connections = 100\nshared_buffers = 128MB\n"u8.ToArray(), 0x180, created);
            files.AddFile("/base/1/1259", new byte[8192], 0x180, created);
            files.AddDirectory("/pg_wal", created);
        }
        else if (volume.EndsWith("uploads", StringComparison.Ordinal))
        {
            files.AddFile("/README.txt", "Bilder der Produkte, hochgeladen im Shop.\n"u8.ToArray(), 0x1A4, created);
            files.AddFile("/products/1184.webp", [0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50], 0x1A4, created.AddDays(12));
            files.AddFile("/products/1185.webp", [0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50], 0x1A4, created.AddDays(14));
        }
        else if (volume.StartsWith("monitoring", StringComparison.Ordinal) || volume == "mailpit-data")
        {
            files.AddFile(volume.Contains("prometheus", StringComparison.Ordinal) ? "/wal/00000001" : "/data.db", new byte[4096], 0x1A4, created);
        }

        _fileSystems["volume:" + volume] = files;
        return files;
    }

    private static string Normalize(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }
            }
            else if (part != ".")
            {
                parts.Add(part);
            }
        }

        return "/" + string.Join('/', parts);
    }

    private static string NameOf(string path) => path == "/" ? "/" : path[(path.LastIndexOf('/') + 1)..];

    private static string ParentOf(string path) => path.LastIndexOf('/') is > 0 and var slash ? path[..slash] : "/";

    private sealed record DemoFile(FileKind Kind, byte[] Content, int Mode, DateTimeOffset Modified, string LinkTarget = "");

    /// <summary>One file system: the paths ("/" is there always) and – after <see cref="StartTracking"/> – what changed (docker diff: 0 changed, 1 added, 2 deleted).</summary>
    private sealed class DemoFiles
    {
        private bool _tracking;

        public DemoFiles()
        {
            Entries["/"] = new DemoFile(FileKind.Directory, [], 0x1ED, Now.AddDays(-60));
        }

        public SortedDictionary<string, DemoFile> Entries { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, int> Changes { get; } = new(StringComparer.Ordinal);

        public void StartTracking() => _tracking = true;

        public IEnumerable<string> Children(string folder) => Entries.Keys.Where(key => key != "/" && ParentOf(key) == folder).ToList();

        /// <summary>The path and everything under it, parents before children.</summary>
        public IEnumerable<string> Below(string path) =>
            Entries.Keys.Where(key => key == path || key.StartsWith(path == "/" ? "/" : path + "/", StringComparison.Ordinal)).ToList();

        public void AddDirectory(string path, DateTimeOffset time)
        {
            if (Entries.TryGetValue(path, out var existing) && existing.Kind == FileKind.Directory)
            {
                return;
            }

            Put(path, new DemoFile(FileKind.Directory, [], 0x1ED, time));
        }

        public void AddFile(string path, byte[] content, int mode, DateTimeOffset time) => Put(path, new DemoFile(FileKind.File, content, mode == 0 ? 0x1A4 : mode, time));

        public void AddLink(string path, string target, DateTimeOffset time) => Put(path, new DemoFile(FileKind.Link, [], 0x1FF, time, target));

        public void Put(string path, DemoFile file)
        {
            var parent = ParentOf(path);
            if (!Entries.ContainsKey(parent))
            {
                AddDirectory(parent, file.Modified);
            }

            Note(path, Entries.ContainsKey(path) ? 0 : 1);
            Entries[path] = file;
        }

        public void Remove(string path)
        {
            if (path == "/" || !Entries.ContainsKey(path))
            {
                return;
            }

            foreach (var key in Below(path))
            {
                Entries.Remove(key);
                if (_tracking)
                {
                    if (Changes.GetValueOrDefault(key, -1) == 1)
                    {
                        Changes.Remove(key);
                    }
                    else
                    {
                        Changes[key] = 2;
                    }
                }
            }

            Note(ParentOf(path), 0);
        }

        private void Note(string path, int kind)
        {
            if (!_tracking || path == "/")
            {
                return;
            }

            if (!Changes.TryGetValue(path, out var known) || known != 1)
            {
                Changes[path] = kind;
            }

            for (var parent = ParentOf(path); parent != "/"; parent = ParentOf(parent))
            {
                Changes.TryAdd(parent, 0);
            }
        }
    }
}
