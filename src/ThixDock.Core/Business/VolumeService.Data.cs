using System.Text.Json.Nodes;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The data in a volume: browse and download, export to a .tar.gz, import a tar or tar.gz, clone into a new volume, empty. Docker has no call for
/// the files of a volume, so a helper container does it: busybox with the volume mounted, labelled <see cref="HelperLabel"/>, never in the lists.
/// Browse, download, export and import only create it (the archive calls work on a container that never ran); clone and empty start it once.
/// It is always removed afterwards, and helpers left behind (ThixDock ended meanwhile) are removed before the next one is created. Every call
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

    /// <summary>Whether a container is a helper of ThixDock (the lists leave them out).</summary>
    public static bool IsHelper(ContainerInfo container) => container.Labels.TryGetValue(HelperLabel, out var value) && value == "true";

    /// <summary>The entries of a folder of the volume ("/" is its root), folders first.</summary>
    public static async Task<FileListing> ListFilesAsync(string volume, string path, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        var directory = ContainerFileService.NormalizePath(path);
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
        var inHelper = InHelper(ContainerFileService.NormalizePath(path));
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
        var inHelper = InHelper(ContainerFileService.NormalizePath(path));
        return await WithHelperAsync([$"{volume}:{HelperRoot}:ro"], ["true"], start: false,
            helper => ContainerFileService.ReadTextPathAsync(helper, inHelper, cancellationToken), cancellationToken);
    }

    /// <summary>Everything in the volume as a .tar.gz of this computer (the entries relative to the volume's root, so it unpacks anywhere).</summary>
    public static async Task ExportAsync(string volume, string targetFile, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        if (string.IsNullOrWhiteSpace(targetFile))
        {
            throw new BusinessException("Bitte eine Zieldatei wählen.");
        }

        await EnsureExistsAsync(volume, cancellationToken);
        try
        {
            await WithHelperAsync([$"{volume}:{HelperRoot}:ro"], ["true"], start: false, async helper =>
            {
                await using var target = File.Create(targetFile);
                await EngineService.UseAsync(client => client.GetArchiveAsync(helper, HelperRoot, (tar, token) => TarFiles.RebaseAsync(tar, target, gzip: true, token),
                    cancellationToken), cancellationToken);
                return true;
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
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
                    throw new BusinessException($"Der Hilfscontainer endete mit Code {code}{(log.Length > 0 ? $": {log}" : ".")}");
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
                ["Labels"] = new JsonObject { [HelperLabel] = "true" },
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

    /// <summary>The helpers of an earlier run (ThixDock ended while one existed): every labelled container that is not in use here.</summary>
    private static async Task RemoveLeftoverHelpersAsync(CancellationToken cancellationToken)
    {
        var containers = await EngineService.UseAsync(client => client.ListContainersAsync(cancellationToken), cancellationToken);
        foreach (var container in containers.Where(IsHelper))
        {
            lock (ActiveHelpers)
            {
                if (ActiveHelpers.Contains(container.Id))
                {
                    continue;
                }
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
