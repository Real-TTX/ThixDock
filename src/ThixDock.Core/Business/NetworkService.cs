using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The networks of the chosen engine: list, details with the containers in them, create (bridge, macvlan, ipvlan, overlay; the address space only
/// where the driver has one), remove, connect and disconnect a container, the clean-up. Every change checks <see cref="AccessGuard.EnsureWritable"/> first.
/// </summary>
public static partial class NetworkService
{
    /// <summary>The drivers the form offers.</summary>
    public static IReadOnlyList<string> Drivers { get; } = ["bridge", "macvlan", "ipvlan", "overlay"];

    /// <summary>Whether a driver takes subnet, gateway and range (the form hides them otherwise).</summary>
    public static bool HasAddressSpace(string driver) => driver is "bridge" or "macvlan" or "ipvlan" or "overlay";

    /// <summary>Whether a driver hangs on an interface of the host (the field "Parent").</summary>
    public static bool HasParentInterface(string driver) => driver is "macvlan" or "ipvlan";

    public static async Task<List<NetworkInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        var networks = await EngineService.UseAsync(client => client.ListNetworksAsync(cancellationToken), cancellationToken);
        var containers = await EngineService.UseAsync(client => client.ListContainersAsync(cancellationToken), cancellationToken);
        return networks.Select(network => network with
        {
            Containers = containers.Where(container => container.Networks.Contains(network.Name)).Select(container => container.Name).Order(StringComparer.OrdinalIgnoreCase).ToList(),
        }).ToList();
    }

    public static async Task<NetworkDetails> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        var (network, json) = await EngineService.UseAsync(client => client.InspectNetworkAsync(id, cancellationToken), cancellationToken);
        return new NetworkDetails(network, json);
    }

    public static async Task<string> CreateAsync(NetworkInput input, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        var body = CreateBody(input);
        var name = body["Name"]!.GetValue<string>();
        var existing = await EngineService.UseAsync(client => client.ListNetworksAsync(cancellationToken), cancellationToken);
        if (existing.Any(network => network.Name == name))
        {
            throw new BusinessException(F("Das Netzwerk „{0}“ gibt es schon.", "The network “{0}” already exists.", name), nameof(NetworkInput.Name));
        }

        return await EngineService.UseAsync(client => client.CreateNetworkAsync(body, cancellationToken), cancellationToken);
    }

    /// <summary>Checks the form and builds the body of "docker network create".</summary>
    internal static JsonObject CreateBody(NetworkInput input)
    {
        var name = input.Name.Trim();
        if (name.Length == 0)
        {
            throw new BusinessException(T("Bitte einen Namen angeben.", "Please enter a name."), nameof(NetworkInput.Name));
        }

        if (!NetworkName().IsMatch(name))
        {
            throw new BusinessException(T("Ein Netzwerkname beginnt mit einem Buchstaben oder einer Ziffer und enthält nur Buchstaben, Ziffern, „_“, „.“ und „-“.", "A network name starts with a letter or a digit and contains only letters, digits, “_”, “.” and “-”."), nameof(NetworkInput.Name));
        }

        if (name is "bridge" or "host" or "none")
        {
            throw new BusinessException(T("Diesen Namen hat schon ein Netzwerk von Docker.", "A network of Docker already has this name."), nameof(NetworkInput.Name));
        }

        var driver = input.Driver.Trim();
        if (!Drivers.Contains(driver))
        {
            throw new BusinessException(T("Diesen Treiber gibt es nicht.", "This driver does not exist."), nameof(NetworkInput.Driver));
        }

        var body = new JsonObject
        {
            ["Name"] = name,
            ["Driver"] = driver,
            ["Internal"] = input.Internal,
            ["Attachable"] = input.Attachable || driver == "overlay",
            ["EnableIPv6"] = input.EnableIpv6,
            ["CheckDuplicate"] = true,
        };

        var subnet = input.Subnet.Trim();
        var gateway = input.Gateway.Trim();
        var range = input.IpRange.Trim();
        if (HasAddressSpace(driver) && (subnet.Length > 0 || gateway.Length > 0 || range.Length > 0))
        {
            if (!TryParseSubnet(subnet, out var network, out var prefix))
            {
                throw new BusinessException(T("Bitte ein Subnetz in CIDR-Schreibweise angeben (z. B. 172.30.0.0/16).", "Please enter a subnet in CIDR notation (e.g. 172.30.0.0/16)."), nameof(NetworkInput.Subnet));
            }

            var config = new JsonObject { ["Subnet"] = subnet };
            if (gateway.Length > 0)
            {
                if (!IPAddress.TryParse(gateway, out var address) || !Contains(network, prefix, address))
                {
                    throw new BusinessException(F("Das Gateway muss eine Adresse im Subnetz {0} sein.", "The gateway must be an address in the subnet {0}.", subnet), nameof(NetworkInput.Gateway));
                }

                config["Gateway"] = gateway;
            }

            if (range.Length > 0)
            {
                if (!TryParseSubnet(range, out var rangeNetwork, out var rangePrefix) || rangePrefix < prefix || !Contains(network, prefix, rangeNetwork))
                {
                    throw new BusinessException(F("Der Adressbereich muss im Subnetz {0} liegen (CIDR, z. B. 172.30.5.0/24).", "The address range must be in the subnet {0} (CIDR, e.g. 172.30.5.0/24).", subnet), nameof(NetworkInput.IpRange));
                }

                config["IPRange"] = range;
            }

            body["IPAM"] = new JsonObject { ["Driver"] = "default", ["Config"] = new JsonArray(config) };
        }

        var options = new JsonObject();
        if (HasParentInterface(driver))
        {
            var parent = input.ParentInterface.Trim();
            if (parent.Length == 0)
            {
                throw new BusinessException(T("macvlan und ipvlan brauchen die Netzwerkkarte des Hosts (z. B. eth0).", "macvlan and ipvlan need the host's network interface (e.g. eth0)."), nameof(NetworkInput.ParentInterface));
            }

            if (parent.Any(char.IsWhiteSpace))
            {
                throw new BusinessException(T("Der Name der Netzwerkkarte enthält keine Leerzeichen.", "The name of the network interface contains no spaces."), nameof(NetworkInput.ParentInterface));
            }

            options["parent"] = parent;
        }

        body["Options"] = options;
        var labels = new JsonObject();
        foreach (var (key, value) in VolumeService.Pairs(input.Labels, nameof(NetworkInput.Labels)))
        {
            labels[key] = value;
        }

        body["Labels"] = labels;
        return body;
    }

    public static async Task RemoveAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        if (ids.Count == 0)
        {
            throw new BusinessException(T("Bitte zuerst ein Netzwerk wählen.", "Please choose a network first."));
        }

        foreach (var id in ids.Distinct())
        {
            await EngineService.UseAsync(client => client.RemoveNetworkAsync(id, cancellationToken), cancellationToken);
        }
    }

    public static async Task ConnectAsync(string networkId, string containerId, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        await EngineService.UseAsync(client => client.ConnectNetworkAsync(networkId, containerId, cancellationToken), cancellationToken);
    }

    public static async Task DisconnectAsync(string networkId, string containerId, CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        await EngineService.UseAsync(client => client.DisconnectNetworkAsync(networkId, containerId, cancellationToken), cancellationToken);
    }

    /// <summary>docker network prune: every network no container uses (Docker's own stay).</summary>
    public static async Task<PruneResult> PruneAsync(CancellationToken cancellationToken = default)
    {
        AccessGuard.EnsureWritable();
        return await EngineService.UseAsync(client => client.PruneNetworksAsync(cancellationToken), cancellationToken);
    }

    internal static bool TryParseSubnet(string text, out IPAddress network, out int prefix)
    {
        network = IPAddress.None;
        prefix = 0;
        var slash = text.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0 || !IPAddress.TryParse(text[..slash], out var address) || !int.TryParse(text[(slash + 1)..], out prefix))
        {
            return false;
        }

        var bits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (prefix < 0 || prefix > bits)
        {
            return false;
        }

        network = address;
        return true;
    }

    internal static bool Contains(IPAddress network, int prefix, IPAddress address)
    {
        if (network.AddressFamily != address.AddressFamily)
        {
            return false;
        }

        var networkBytes = network.GetAddressBytes();
        var addressBytes = address.GetAddressBytes();
        for (var bit = 0; bit < prefix; bit++)
        {
            var mask = (byte)(0x80 >> (bit % 8));
            if ((networkBytes[bit / 8] & mask) != (addressBytes[bit / 8] & mask))
            {
                return false;
            }
        }

        return true;
    }

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$")]
    private static partial Regex NetworkName();
}
