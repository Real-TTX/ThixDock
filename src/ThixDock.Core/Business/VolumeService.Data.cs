using System.Text.Json.Nodes;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The data in a volume: browse and download, export to a .tar.gz, import a tar or tar.gz, clone into a new volume, empty. Docker has no call for
/// the files of a volume, so a helper container does it: busybox with the volume mounted, labelled <see cref="HelperLabel"/>, never in the lists.
/// Browse, download, export and import only create it (the archive calls work on a container that never ran); clone and empty start it once.
/// It is always removed afterwards, and helpers left behind (ThixDock ended meanwhile) are removed before the next one is created – each helper
/// carries its owner (<see cref="HelperOwnerLabel"/>), so one another ThixDock on the same engine uses is never taken. Every call
/// checks <see cref="AccessGuard.EnsureWritable"/> first: a helper is a container created on the engine.
/// </summary>
public static partial class VolumeService
{
    /// <summary>The label of the helper containers (value "true").</summary>
    public const string HelperLabel = "thixdock.helper";

    /// <summary>The image of the helpers: small, with sh, cp and rm.</summary>
    public const string HelperImage = "busybox:stable";

    /// <summary>Where the helper sees the volume.</summary>
    private const string HelperRoot = "/v";

    private static readonly SemaphoreSlim HelperGate = new(1, 1);
    private static readonly HashSet<string> ActiveHelpers = new(StringComparer.Ordinal);
    private static readonly TimeSpan HelperRunTimeout = TimeSpan.FromHours(2);

    /// <summary>The label with the ThixDock (this process: <see cref="InstanceId"/>) a helper belongs to.</summary>
    public const string HelperOwnerLabel = "thixdock.helper.owner";

    /// <summary>This ThixDock among others on the same engine.</summary>
    internal static readonly string InstanceId = Guid.NewGuid().ToString("N");

    /// <summary>How old a helper of another ThixDock must be before it counts as left behind (far longer than any export or copy).</summary>
    internal static readonly TimeSpan ForeignHelperGrace = TimeSpan.FromHours(24);

    /// <summary>Whether a container is a helper of ThixDock (the lists leave them out).</summary>
    public static bool IsHelper(ContainerInfo container) => container.Labels.TryGetValue(HelperLabel, out var value) && value == "true";

    /// <summary>The entries of a folder of the volume ("/" is its root), folders first.</summary>
    public static async Task<FileListing> ListFilesAsync(string volume, string path, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        var directory = ContainerFileService.EnginePath(path);
        await EnsureExistsAsync(volume, cancellationToken);
        var entries = await WithHelperAsync([$"{volume}:{HelperRoot}:ro"], ["true"], start: false,
            helper => ContainerFileService.ListByArchiveAsync(helper, InHelper(directory), cancellationToken, directory), cancellationToken);
        return new FileListing(directory, ContainerFileService.Sorted(entries), FromArchive: true);
    }

    /// <summary>Downloads a file of the volume (its content) or a folder (a tar archive, gzipped for .gz and .tgz).</summary>
    public static async Task DownloadFileAsync(string volume, string path, string targetFile, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        await EnsureExistsAsync(volume, cancellationToken);
        var inHelper = InHelper(ContainerFileService.EnginePath(path));
        await WithHelperAsync([$"{volume}:{HelperRoot}:ro"], ["true"], start: false, async helper =>
        {
            await ContainerFileService.DownloadPathAsync(helper, inHelper, targetFile, cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <summary>A small text file of the volume to read.</summary>
    public static async Task<string> ReadTextAsync(string volume, string path, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        await EnsureExistsAsync(volume, cancellationToken);
        var inHelper = InHelper(ContainerFileService.EnginePath(path));
        return await WithHelperAsync([$"{volume}:{HelperRoot}:ro"], ["true"], start: false,
            helper => ContainerFileService.ReadTextPathAsync(helper, inHelper, cancellationToken), cancellationToken);
    }

    /// <summary>Everything in the volume as a .tar.gz of this computer (the entries relative to the volume's root, so it unpacks anywhere).</summary>
    public static async Task ExportAsync(string volume, string targetFile, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        if (string.IsNullOrWhiteSpace(targetFile))
        {
            throw new BusinessException(T("Bitte eine Zieldatei wählen.", "Please choose a target file."));
        }

        await EnsureExistsAsync(volume, cancellationToken);
        await WithHelperAsync([$"{volume}:{HelperRoot}:ro"], ["true"], start: false, async helper =>
        {
            // a temporary file replaces the target only at the end: a failure keeps the export that was there
            await ContainerFileService.WriteLocalFileAsync(targetFile, target => EngineService.UseAsync(client =>
                client.GetArchiveAsync(helper, HelperRoot, (tar, token) => TarFiles.RebaseAsync(tar, target, gzip: true, token), cancellationToken), cancellationToken));
            return true;
        }, cancellationToken);
    }

    /// <summary>Unpacks a tar or tar.gz of this computer into the volume (files of the same name are replaced, the rest stays).</summary>
    public static async Task ImportAsync(string volume, string sourceFile, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        await EnsureExistsAsync(volume, cancellationToken);
        await using var tar = await TarFiles.OpenArchiveAsync(sourceFile, cancellationToken);
        await WithHelperAsync([$"{volume}:{HelperRoot}"], ["true"], start: false, async helper =>
        {
            await EngineService.UseAsync(client => client.PutArchiveAsync(helper, HelperRoot, tar, cancellationToken), cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <summary>A new volume <paramref name="newName"/> (driver local) with a copy of everything in <paramref name="volume"/>.</summary>
    public static async Task<VolumeInfo> CloneAsync(string volume, string newName, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        await EnsureExistsAsync(volume, cancellationToken);
        var clone = await CreateAsync(new VolumeInput(newName, "local", null, null), cancellationToken);
        try
        {
            await WithHelperAsync([$"{volume}:/from:ro", $"{clone.Name}:/to"], ["cp", "-a", "/from/.", "/to/"], start: true, _ => Task.FromResult(true), cancellationToken);
        }
        catch
        {
            try
            {
                await EngineService.UseAsync(client => client.RemoveVolumeAsync(clone.Name, force: true, CancellationToken.None));
            }
            catch (BusinessException)
            {
                // the half copy stays; the first error says what went wrong
            }

            throw;
        }

        return clone;
    }

    /// <summary>Deletes everything in the volume (the volume stays).</summary>
    public static async Task EmptyAsync(string volume, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        await EnsureExistsAsync(volume, cancellationToken);
        await WithHelperAsync([$"{volume}:{HelperRoot}"], ["sh", "-c", $"rm -rf {HelperRoot}/..?* {HelperRoot}/.[!.]* {HelperRoot}/*"], start: true,
            _ => Task.FromResult(true), cancellationToken);
    }

    // ---- The helper ---------------------------------------------------------------------------------------------------------

    /// <summary>"/a" of the volume is "/v/a" in the helper.</summary>
    private static string InHelper(string path) => path == "/" ? HelperRoot : HelperRoot + path;

    /// <summary>The volume must exist: a bind of a name that does not would create an empty volume of that name.</summary>
    private static Task EnsureExistsAsync(string volume, CancellationToken cancellationToken) =>
        EngineService.UseAsync(client => client.InspectVolumeAsync(volume, cancellationToken), cancellationToken);

    /// <summary>
    /// Creates a helper with <paramref name="binds"/>, runs it to its end when <paramref name="start"/> (a code other than 0 is an error with its
    /// last lines), hands it to <paramref name="use"/> and removes it in any case.
    /// </summary>
    private static async Task<T> WithHelperAsync<T>(IReadOnlyList<string> binds, IReadOnlyList<string> command, bool start, Func<string, Task<T>> use,
        CancellationToken cancellationToken)
    {
        var helper = await CreateHelperAsync(binds, command, cancellationToken);
        try
        {
            if (start)
            {
                await EngineService.UseAsync(client => client.StartContainerAsync(helper, cancellationToken), cancellationToken);
                var code = await EngineService.UseAsync(client => client.WaitContainerAsync(helper, HelperRunTimeout, cancellationToken), cancellationToken);
                if (code != 0)
                {
                    var log = await EngineService.UseAsync(client => client.ReadLogTailAsync(helper, 5, CancellationToken.None));
                    throw new BusinessException(F("Der Hilfscontainer endete mit Code {0}{1}", "The helper container ended with code {0}{1}", code, (log.Length > 0 ? $": {log}" : ".")));
                }
            }

            return await use(helper);
        }
        finally
        {
            await RemoveHelperAsync(helper);
        }
    }

    /// <summary>Removes the helpers left behind, then creates a new one (one at a time, so a cleanup never takes a helper that is in use).</summary>
    private static async Task<string> CreateHelperAsync(IReadOnlyList<string> binds, IReadOnlyList<string> command, CancellationToken cancellationToken)
    {
        await EnsureHelperImageAsync(cancellationToken);
        await HelperGate.WaitAsync(cancellationToken);
        try
        {
            await RemoveLeftoverHelpersAsync(cancellationToken);
            var body = new JsonObject
            {
                ["Image"] = HelperImage,
                ["Cmd"] = new JsonArray(command.Select(part => (JsonNode)part).ToArray()),
                ["Labels"] = new JsonObject { [HelperLabel] = "true", [HelperOwnerLabel] = InstanceId },
                ["NetworkDisabled"] = true,
                ["HostConfig"] = new JsonObject
                {
                    ["Binds"] = new JsonArray(binds.Select(bind => (JsonNode)bind).ToArray()),
                    ["NetworkMode"] = "none",
                },
            };
            var id = await EngineService.UseAsync(client => client.CreateContainerAsync("", body, cancellationToken), cancellationToken);
            lock (ActiveHelpers)
            {
                ActiveHelpers.Add(id);
            }

            return id;
        }
        finally
        {
            HelperGate.Release();
        }
    }

    private static async Task RemoveHelperAsync(string id)
    {
        try
        {
            await EngineService.UseAsync(client => client.RemoveContainerAsync(id, force: true, removeVolumes: true, CancellationToken.None));
        }
        catch (BusinessException exception)
        {
            // the next helper removes it
            Log.Warning($"Hilfscontainer {id}: {exception.Message}");
        }
        finally
        {
            lock (ActiveHelpers)
            {
                ActiveHelpers.Remove(id);
            }
        }
    }

    /// <summary>The helpers of an earlier run (ThixDock ended while one existed) – never one in use here or by another ThixDock (see <see cref="IsLeftover"/>).</summary>
    private static async Task RemoveLeftoverHelpersAsync(CancellationToken cancellationToken)
    {
        var containers = await EngineService.UseAsync(client => client.ListContainersAsync(cancellationToken), cancellationToken);
        var now = AppClock.UtcNow;
        foreach (var container in containers.Where(IsHelper))
        {
            bool active;
            lock (ActiveHelpers)
            {
                active = ActiveHelpers.Contains(container.Id);
            }

            if (!IsLeftover(container, active, now))
            {
                continue;
            }

            try
            {
                await EngineService.UseAsync(client => client.RemoveContainerAsync(container.Id, force: true, removeVolumes: true, cancellationToken), cancellationToken);
            }
            catch (BusinessException)
            {
                // gone meanwhile, or the engine refuses: the next attempt
            }
        }
    }

    /// <summary>Pulls the helper's image when the engine does not have it.</summary>
    private static async Task EnsureHelperImageAsync(CancellationToken cancellationToken)
    {
        var present = await EngineService.UseAsync(async client =>
        {
            try
            {
                await client.InspectImageAsync(HelperImage, cancellationToken);
                return true;
            }
            catch (DockerApiException exception) when (exception.IsNotFound)
            {
                return false;
            }
        }, cancellationToken);
        if (!present)
        {
            await ImageService.PullAsync(HelperImage, cancellationToken: cancellationToken);
        }
    }

    /// <summary>
    /// Whether a helper was left behind: one of this ThixDock that no call uses any more, or – another ThixDock on the same engine (a second
    /// computer, an own data folder) may use its helpers for hours (an export, a clone) – one of another or of no owner that does not run and
    /// is older than <see cref="ForeignHelperGrace"/>.
    /// </summary>
    internal static bool IsLeftover(ContainerInfo helper, bool activeHere, DateTimeOffset now)
    {
        if (helper.Labels.GetValueOrDefault(HelperOwnerLabel) == InstanceId)
        {
            return !activeHere;
        }

        var running = helper.State is ContainerState.Running or ContainerState.Paused or ContainerState.Restarting;
        return !running && now - helper.Created > ForeignHelperGrace;
    }
}
