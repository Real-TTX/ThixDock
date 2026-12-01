using System.Text.Json;
using System.Text.Json.Nodes;
using ThixDock.Core.Models;

namespace ThixDock.Core.Infrastructure.Docker;

/// <summary>The calls of the volumes and the networks.</summary>
internal sealed partial class DockerClient
{
    // ---- Volumes ---------------------------------------------------------------------------------------------------

    public async Task<List<VolumeInfo>> ListVolumesAsync(CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync("volumes", cancellationToken);
        return document.RootElement.Arr("Volumes").Select(ReadVolume).ToList();
    }

    internal static VolumeInfo ReadVolume(JsonElement element) => new()
    {
        Name = element.Str("Name"),
        Driver = element.Str("Driver"),
        Mountpoint = element.Str("Mountpoint"),
        Created = element.Time("CreatedAt"),
        Scope = element.Str("Scope"),
        Labels = element.Map("Labels"),
        Options = element.Map("Options"),
        Size = element.Obj("UsageData").Prop("Size") is { ValueKind: JsonValueKind.Number } size && size.GetInt64() >= 0 ? size.GetInt64() : -1,
    };

    public async Task<VolumeInfo> InspectVolumeAsync(string name, CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync($"volumes/{Escape(name)}", cancellationToken);
        return ReadVolume(document.RootElement) with { };
    }

    public async Task<string> InspectVolumeJsonAsync(string name, CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync($"volumes/{Escape(name)}", cancellationToken);
        return Indented(document.RootElement);
    }

    public async Task<VolumeInfo> CreateVolumeAsync(string name, string driver, IReadOnlyDictionary<string, string> options, IReadOnlyDictionary<string, string> labels,
        CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["Name"] = name,
            ["Driver"] = driver,
            ["DriverOpts"] = ToObject(options),
            ["Labels"] = ToObject(labels),
        };
        using var document = await SendJsonAsync(HttpMethod.Post, "volumes/create", body, cancellationToken);
        return ReadVolume(document.RootElement);
    }

    public Task RemoveVolumeAsync(string name, bool force, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Delete, $"volumes/{Escape(name)}?force={(force ? "true" : "false")}", cancellationToken);

    /// <summary>
    /// docker volume prune; <paramref name="allUnused"/>: also named volumes (otherwise only the anonymous ones, like Docker 23+). The filter "all"
    /// came with API 1.42 (Docker 23): an older engine refuses it ("Invalid filter 'all'") and prunes every unused volume without it anyway.
    /// </summary>
    public async Task<PruneResult> PruneVolumesAsync(bool allUnused, CancellationToken cancellationToken)
    {
        var path = allUnused && await KnowsAllVolumesFilterAsync(cancellationToken) ? $"volumes/prune?filters={Escape("""{"all":["true"]}""")}" : "volumes/prune";
        using var document = await SendJsonAsync(HttpMethod.Post, path, null, cancellationToken, TimeSpan.FromMinutes(10));
        return new PruneResult(document.RootElement.Arr("VolumesDeleted").Count(), document.RootElement.Long("SpaceReclaimed"));
    }

    /// <summary>True when the engine's API is 1.42 or newer (or its version cannot be read: then the engine is asked as it is).</summary>
    internal async Task<bool> KnowsAllVolumesFilterAsync(CancellationToken cancellationToken) =>
        !Version.TryParse(await ApiVersionAsync(cancellationToken), out var version) || version >= new Version(1, 42);

    /// <summary>The API version of the engine (read with its info, otherwise asked once).</summary>
    private async Task<string> ApiVersionAsync(CancellationToken cancellationToken)
    {
        if (_apiVersion is { } known)
        {
            return known;
        }

        using var version = await GetJsonAsync("version", cancellationToken);
        return _apiVersion = version.RootElement.Str("ApiVersion");
    }

    // ---- Networks --------------------------------------------------------------------------------------------------

    public async Task<List<NetworkInfo>> ListNetworksAsync(CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync("networks", cancellationToken);
        return document.RootElement.EnumerateArray().Select(ReadNetwork).ToList();
    }

    internal static NetworkInfo ReadNetwork(JsonElement element)
    {
        var config = element.Obj("IPAM").Arr("Config").FirstOrDefault(entry => entry.Str("Subnet").Contains('.', StringComparison.Ordinal));
        if (config.ValueKind != JsonValueKind.Object)
        {
            config = element.Obj("IPAM").Arr("Config").FirstOrDefault();
        }

        return new NetworkInfo
        {
            Id = element.Str("Id"),
            Name = element.Str("Name"),
            Driver = element.Str("Driver"),
            Scope = element.Str("Scope"),
            Created = element.Time("Created"),
            Internal = element.Bool("Internal"),
            Attachable = element.Bool("Attachable"),
            EnableIpv6 = element.Bool("EnableIPv6"),
            Subnet = config.ValueKind == JsonValueKind.Object ? config.Str("Subnet") : "",
            Gateway = config.ValueKind == JsonValueKind.Object ? config.Str("Gateway") : "",
            Labels = element.Map("Labels"),
            Options = element.Map("Options"),
            Containers = element.Prop("Containers") is { ValueKind: JsonValueKind.Object } containers
                ? containers.EnumerateObject().Select(container => container.Value.Str("Name")).Where(name => name.Length > 0).Order(StringComparer.OrdinalIgnoreCase).ToList()
                : [],
        };
    }

    public async Task<(NetworkInfo Network, string Json)> InspectNetworkAsync(string id, CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync($"networks/{Escape(id)}", cancellationToken);
        return (ReadNetwork(document.RootElement), Indented(document.RootElement));
    }

    /// <summary>docker network create; the body is built by the business layer (NetworkService); returns the id.</summary>
    public async Task<string> CreateNetworkAsync(JsonObject body, CancellationToken cancellationToken)
    {
        using var document = await SendJsonAsync(HttpMethod.Post, "networks/create", body, cancellationToken);
        return document.RootElement.Str("Id");
    }

    public Task RemoveNetworkAsync(string id, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Delete, $"networks/{Escape(id)}", cancellationToken);

    public Task ConnectNetworkAsync(string networkId, string containerId, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, $"networks/{Escape(networkId)}/connect", cancellationToken, body: new JsonObject { ["Container"] = containerId });

    public Task DisconnectNetworkAsync(string networkId, string containerId, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, $"networks/{Escape(networkId)}/disconnect", cancellationToken, body: new JsonObject { ["Container"] = containerId, ["Force"] = true });

    public async Task<PruneResult> PruneNetworksAsync(CancellationToken cancellationToken)
    {
        using var document = await SendJsonAsync(HttpMethod.Post, "networks/prune", null, cancellationToken, TimeSpan.FromMinutes(2));
        return new PruneResult(document.RootElement.Arr("NetworksDeleted").Count(), 0);
    }

    private static JsonObject ToObject(IReadOnlyDictionary<string, string> values)
    {
        var node = new JsonObject();
        foreach (var (key, value) in values)
        {
            node[key] = value;
        }

        return node;
    }
}
