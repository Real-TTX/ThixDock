using System.Text;
using System.Text.Json.Nodes;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The accounts at container registries (Docker Hub, ghcr.io, an own registry): list, create, change, delete, sign-in test; the account that fits an
/// image signs a pull or push in (X-Registry-Auth). The account is synced, its password or token never: it stays on each device (SecretService) –
/// on another computer the account asks for it once.
/// </summary>
public static class RegistryService
{
    public const string DockerHub = "docker.io";

    public static IReadOnlyList<RegistryAccount> List() => DockStore.Load<RegistryAccount>();

    public static RegistryAccount? Get(Guid id) => DockStore.Find<RegistryAccount>(id);

    /// <summary>Whether this device knows the password of an account.</summary>
    public static bool HasPassword(Guid id) => SecretService.Has(SecretKey(id));

    internal static string SecretKey(Guid id) => $"registry:{id:N}";

    public static RegistryAccount Create(RegistryInput input)
    {
        var (server, userName) = Validate(input, null, passwordRequired: true);
        var now = AppClock.Stamp();
        var account = new RegistryAccount { Server = server, UserName = userName, Description = input.Description.Trim(), CreateDate = now, UpdateDate = now };
        SecretService.Save(SecretKey(account.Id), input.Password);
        DockStore.Save(account);
        DataEvents.Raise(EntityKind.Registry, account.Id);
        return account;
    }

    /// <summary>Changes an account; an empty password keeps the stored one (a new one is required when this device has none).</summary>
    public static RegistryAccount Update(Guid id, RegistryInput input)
    {
        var existing = Get(id) ?? throw new BusinessException("Dieses Konto gibt es nicht mehr.");
        var (server, userName) = Validate(input, id, passwordRequired: !HasPassword(id));
        var account = existing with { Server = server, UserName = userName, Description = input.Description.Trim(), UpdateDate = AppClock.Stamp() };
        if (input.Password.Length > 0)
        {
            SecretService.Save(SecretKey(id), input.Password);
        }

        DockStore.Save(account);
        DataEvents.Raise(EntityKind.Registry, id);
        return account;
    }

    public static void Delete(Guid id)
    {
        if (Get(id) is null)
        {
            throw new BusinessException("Dieses Konto gibt es nicht mehr.");
        }

        SecretService.Forget(SecretKey(id));
        DockStore.Delete(EntityKind.Registry, id, AppClock.Stamp(), keepTombstone: SyncService.IsConnected);
        DataEvents.Raise(EntityKind.Registry, id);
    }

    /// <summary>docker login through the chosen engine: whether the registry takes the account (an empty password: the stored one).</summary>
    public static async Task<string> TestAsync(RegistryInput input, Guid? id = null, CancellationToken cancellationToken = default)
    {
        var (server, userName) = Validate(input, id, passwordRequired: id is null || !HasPassword(id.Value), checkDuplicate: false);
        var password = input.Password.Length > 0 ? input.Password : SecretService.Read(SecretKey(id!.Value)) ?? "";
        var status = await EngineService.UseAsync(client => client.CheckAuthAsync(AuthServer(server), userName, password, cancellationToken), cancellationToken);
        return status.Length > 0 ? status : "Login Succeeded";
    }

    /// <summary>The registry of an image: "ghcr.io" of "ghcr.io/team/app:1", "docker.io" of "nginx" or "team/app".</summary>
    public static string RegistryOf(string reference)
    {
        var slash = reference.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0)
        {
            return DockerHub;
        }

        var first = reference[..slash];
        return first.Contains('.', StringComparison.Ordinal) || first.Contains(':', StringComparison.Ordinal) || first == "localhost" ? NormalizeServer(first) : DockerHub;
    }

    /// <summary>The X-Registry-Auth for a pull or push of <paramref name="reference"/> (base64url JSON), or null when no account of this device fits.</summary>
    public static string? AuthFor(string reference)
    {
        var registry = RegistryOf(reference);
        var account = List().FirstOrDefault(candidate => NormalizeServer(candidate.Server) == registry);
        if (account is null || SecretService.Read(SecretKey(account.Id)) is not { } password)
        {
            return null;
        }

        var json = new JsonObject { ["username"] = account.UserName, ["password"] = password, ["serveraddress"] = AuthServer(registry) }.ToJsonString();
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Docker Hub signs in at its index; every other registry at its own address.</summary>
    private static string AuthServer(string server) => server == DockerHub ? "https://index.docker.io/v1/" : server;

    /// <summary>"https://Registry.example.com/" → "registry.example.com"; Docker Hub's names → "docker.io".</summary>
    public static string NormalizeServer(string server)
    {
        server = server.Trim().ToLowerInvariant();
        foreach (var scheme in new[] { "https://", "http://" })
        {
            if (server.StartsWith(scheme, StringComparison.Ordinal))
            {
                server = server[scheme.Length..];
            }
        }

        server = server.TrimEnd('/');
        if (server.EndsWith("/v1", StringComparison.Ordinal) || server.EndsWith("/v2", StringComparison.Ordinal))
        {
            server = server[..^3];
        }

        return server is "" or "docker.io" or "index.docker.io" or "registry-1.docker.io" or "hub.docker.com" ? DockerHub : server;
    }

    private static (string Server, string UserName) Validate(RegistryInput input, Guid? id, bool passwordRequired, bool checkDuplicate = true)
    {
        var server = NormalizeServer(input.Server);
        if (server.Contains(' ', StringComparison.Ordinal) || server.Contains('/', StringComparison.Ordinal) || Uri.CheckHostName(server.Split(':')[0]) == UriHostNameType.Unknown)
        {
            throw new BusinessException("Bitte die Adresse der Registry angeben, z. B. ghcr.io oder registry.example.com:5000 (leer: Docker Hub).", nameof(RegistryInput.Server));
        }

        var userName = input.UserName.Trim();
        if (userName.Length == 0)
        {
            throw new BusinessException("Bitte den Benutzernamen angeben.", nameof(RegistryInput.UserName));
        }

        if (passwordRequired && input.Password.Length == 0)
        {
            throw new BusinessException("Bitte das Passwort oder den Zugriffstoken angeben.", nameof(RegistryInput.Password));
        }

        if (checkDuplicate && List().Any(other => other.Id != id && NormalizeServer(other.Server) == server))
        {
            throw new BusinessException($"Für {server} gibt es schon ein Konto.", nameof(RegistryInput.Server));
        }

        return (server, userName);
    }
}
