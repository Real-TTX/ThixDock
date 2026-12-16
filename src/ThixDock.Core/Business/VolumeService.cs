using System.Text.RegularExpressions;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The volumes of the chosen engine: list (with the containers that mount them and – when asked – their sizes), details, create, remove, the
/// clean-up. Every change checks <see cref="AccessGuard.EnsureWritable"/> first.
/// </summary>
public static partial class VolumeService
{
    /// <summary>The drivers the form offers (the "local" driver also mounts NFS and CIFS shares through its options).</summary>
    public static IReadOnlyList<string> Drivers { get; } = ["local"];

    /// <summary>The volumes with the containers that use them; <paramref name="withSizes"/> asks "docker system df" for the sizes (slow on big engines).</summary>
    public static async Task<List<VolumeInfo>> ListAsync(bool withSizes = false, CancellationToken cancellationToken = default)
    {
        var volumes = await EngineService.UseAsync(client => client.ListVolumesAsync(cancellationToken), cancellationToken);
        var containers = await EngineService.UseAsync(client => client.ListContainersAsync(cancellationToken), cancellationToken);
        var users = await UsersAsync(containers, cancellationToken);
        var sizes = withSizes ? (await SystemService.GetDiskUsageAsync(cancellationToken)).VolumeSizes : new Dictionary<string, long>();
        return volumes.Select(volume => volume with
        {
            UsedBy = users.TryGetValue(volume.Name, out var names) ? names : [],
            Size = sizes.TryGetValue(volume.Name, out var size) ? size : volume.Size,
        }).ToList();
    }

    public static async Task<VolumeDetails> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        var volume = await EngineService.UseAsync(client => client.InspectVolumeAsync(name, cancellationToken), cancellationToken);
        var json = await EngineService.UseAsync(client => client.InspectVolumeJsonAsync(name, cancellationToken), cancellationToken);
        var containers = await EngineService.UseAsync(client => client.ListContainersAsync(cancellationToken), cancellationToken);
        var users = await UsersAsync(containers, cancellationToken);
        return new VolumeDetails(volume with { UsedBy = users.TryGetValue(name, out var names) ? names : [] }, json);
    }

    /// <summary>Which containers mount which volume (the list of the containers names their volumes).</summary>
    private static Task<Dictionary<string, List<string>>> UsersAsync(List<ContainerInfo> containers, CancellationToken cancellationToken)
    {
        var users = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var container in containers.Where(container => !IsHelper(container)))
        {
            foreach (var volume in container.Volumes)
            {
                if (!users.TryGetValue(volume, out var list))
                {
                    users[volume] = list = [];
                }

                list.Add(container.Name);
            }
        }

        _ = cancellationToken;
        return Task.FromResult(users);
    }

    public static async Task<VolumeInfo> CreateAsync(VolumeInput input, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        var name = input.Name.Trim();
        if (name.Length == 0)
        {
            throw new BusinessException(T("Bitte einen Namen angeben.", "Please enter a name."), nameof(VolumeInput.Name));
        }

        if (!IsValidName(name))
        {
            throw new BusinessException(T("Ein Volume-Name beginnt mit einem Buchstaben oder einer Ziffer, hat mindestens 2 Zeichen und enthält nur Buchstaben, Ziffern, „_“, „.“ und „-“.", "A volume name starts with a letter or a digit, has at least 2 characters and contains only letters, digits, “_”, “.” and “-”."), nameof(VolumeInput.Name));
        }

        var driver = string.IsNullOrWhiteSpace(input.Driver) ? "local" : input.Driver.Trim();
        var options = Pairs(input.Options, nameof(VolumeInput.Options));
        var labels = Pairs(input.Labels, nameof(VolumeInput.Labels));
        var existing = await EngineService.UseAsync(client => client.ListVolumesAsync(cancellationToken), cancellationToken);
        if (existing.Any(volume => volume.Name == name))
        {
            throw new BusinessException(F("Das Volume „{0}“ gibt es schon.", "The volume “{0}” already exists.", name), nameof(VolumeInput.Name));
        }

        return await EngineService.UseAsync(client => client.CreateVolumeAsync(name, driver, options, labels, cancellationToken), cancellationToken);
    }

    public static async Task RemoveAsync(IReadOnlyList<string> names, bool force = false, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        if (names.Count == 0)
        {
            throw new BusinessException(T("Bitte zuerst ein Volume wählen.", "Please choose a volume first."));
        }

        foreach (var name in names.Distinct())
        {
            await EngineService.UseAsync(client => client.RemoveVolumeAsync(name, force, cancellationToken), cancellationToken);
        }
    }

    /// <summary>docker volume prune: the unused anonymous volumes, or (<paramref name="allUnused"/>) every unused volume – their data is gone.</summary>
    public static async Task<PruneResult> PruneAsync(bool allUnused, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        // before Docker 23 (API 1.42) a prune always took every unused volume: "only the anonymous ones" cannot be kept to there
        if (!allUnused && !await EngineService.UseAsync(client => client.KnowsAllVolumesFilterAsync(cancellationToken), cancellationToken))
        {
            throw new BusinessException(T("Diese Engine ist älter als Docker 23 und kann nicht nur die anonymen Volumes entfernen – sie würde alle ungenutzten löschen. Wähle „Alle ungenutzten“, wenn das gewollt ist.", "This engine is older than Docker 23 and cannot remove only the anonymous volumes – it would delete all unused ones. Choose “All unused” if that is what you want."));
        }

        return await EngineService.UseAsync(client => client.PruneVolumesAsync(allUnused, cancellationToken), cancellationToken);
    }

    public static bool IsValidName(string name) => VolumeName().IsMatch(name);

    /// <summary>Keys and values of a form's rows (empty rows left out, keys unique).</summary>
    internal static Dictionary<string, string> Pairs(IReadOnlyList<EnvironmentVariable>? rows, string field)
    {
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows ?? [])
        {
            var key = row.Name.Trim();
            if (key.Length == 0 && row.Value.Trim().Length == 0)
            {
                continue;
            }

            if (key.Length == 0 || key.Any(char.IsWhiteSpace))
            {
                throw new BusinessException(T("Ein Schlüssel darf nicht leer sein und keine Leerzeichen enthalten.", "A key must not be empty and must not contain spaces."), field);
            }

            if (!pairs.TryAdd(key, row.Value.Trim()))
            {
                throw new BusinessException(F("„{0}“ steht zweimal da.", "“{0}” appears twice.", key), field);
            }
        }

        return pairs;
    }

    /// <summary>Docker's rule for names (RestrictedNamePattern): at least two characters.</summary>
    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]+$")]
    private static partial Regex VolumeName();
}
