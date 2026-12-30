using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The accounts at container registries (Docker Hub, ghcr.io, an own registry): list, create, change, delete, sign-in test; the account that fits an
/// image signs a pull or push in (X-Registry-Auth). The account is synced, its password or token never: it stays on each device (SecretService) –
/// on another computer the account asks for it once. A password is kept together with the server it was given for: when the account names another
/// server (changed here or on another device), the password is not used and the account asks for one again.
/// </summary>
public static class RegistryService
{
    public const string DockerHub = "docker.io";

    public static IReadOnlyList<RegistryAccount> List() => DockStore.Load<RegistryAccount>();

    public static RegistryAccount? Get(Guid id) => DockStore.Find<RegistryAccount>(id);

    /// <summary>Whether this device knows the password of an account (for the server the account names now).</summary>
    public static bool HasPassword(Guid id) => Get(id) is { } account && (IsPasswordLocked(id) || PasswordFor(id, account.Server) is not null);

    internal static string SecretKey(Guid id) => $"registry:{id:N}";

    /// <summary>The password this device keeps for an account, when it was given for the server the account names now (tests).</summary>
    internal static string? PasswordOf(Guid id) => Get(id) is { } account ? PasswordFor(id, account.Server) : null;

    public static RegistryAccount Create(RegistryInput input)
    {
        var (server, userName) = Validate(input, null, passwordRequired: true);
        var now = AppClock.Stamp();
        var account = new RegistryAccount { Server = server, UserName = userName, Description = input.Description.Trim(), CreateDate = now, UpdateDate = now };
        SavePassword(account.Id, server, input.Password);
        DockStore.Save(account);
        DataEvents.Raise(EntityKind.Registry, account.Id);
        return account;
    }

    /// <summary>
    /// Changes an account; an empty password keeps the stored one. A new one is required when this device has none for the server of the form
    /// (none at all, or one given for another server).
    /// </summary>
    public static RegistryAccount Update(Guid id, RegistryInput input)
    {
        var existing = Get(id) ?? throw new BusinessException(T("Dieses Konto gibt es nicht mehr.", "This account no longer exists."));
        var (server, userName) = Validate(input, id, passwordRequired: !IsPasswordLocked(id) && PasswordFor(id, input.Server) is null);
        var account = existing with { Server = server, UserName = userName, Description = input.Description.Trim(), UpdateDate = AppClock.Stamp() };
        if (input.Password.Length > 0)
        {
            SavePassword(id, server, input.Password);
        }

        DockStore.Save(account);
        DataEvents.Raise(EntityKind.Registry, id);
        return account;
    }

    public static void Delete(Guid id)
    {
        if (Get(id) is null)
        {
            throw new BusinessException(T("Dieses Konto gibt es nicht mehr.", "This account no longer exists."));
        }

        SecretService.Forget(SecretKey(id));

        // always a tombstone: a delete made while signed out (or offline) still reaches the cloud with the next sign-in
        DockStore.Delete(EntityKind.Registry, id, AppClock.Stamp(), keepTombstone: true);
        DataEvents.Raise(EntityKind.Registry, id);
    }

    /// <summary>docker login through the chosen engine: whether the registry takes the account (an empty password: the stored one, if it was given for this server).</summary>
    public static async Task<string> TestAsync(RegistryInput input, Guid? id = null, CancellationToken cancellationToken = default)
    {
        var stored = id is { } known ? await Task.Run(() => PasswordFor(known, input.Server), cancellationToken) : null;
        var (server, userName) = Validate(input, id, passwordRequired: stored is null, checkDuplicate: false);
        var password = input.Password.Length > 0 ? input.Password : stored ?? "";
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
        if (account is null || PasswordFor(account.Id, account.Server) is not { } password)
        {
            return null;
        }

        var json = new JsonObject { ["username"] = account.UserName, ["password"] = password, ["serveraddress"] = AuthServer(registry) }.ToJsonString();
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Linux: a password is here, but its keyring is closed; a list asks nobody for the password of it.</summary>
    private static bool IsPasswordLocked(Guid id) => SecretService.Has(SecretKey(id)) && TokenStore.IsLocked(SecretKey(id));

    /// <summary>Keeps a password on this device together with the server it is for.</summary>
    private static void SavePassword(Guid id, string server, string password) =>
        SecretService.Save(SecretKey(id), new JsonObject { ["server"] = NormalizeServer(server), ["password"] = password }.ToJsonString());

    /// <summary>
    /// The password this device keeps for an account – only when it was given for <paramref name="server"/>. A password for another server (the
    /// account's server changed here or on another device) is never sent to this one; neither is one of an older version that kept no server.
    /// </summary>
    private static string? PasswordFor(Guid id, string server)
    {
        if (SecretService.Read(SecretKey(id)) is not { } secret)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(secret) is JsonObject stored
                   && stored["server"] is JsonValue storedServer && storedServer.TryGetValue<string>(out var forServer)
                   && stored["password"] is JsonValue storedPassword && storedPassword.TryGetValue<string>(out var password)
                   && forServer == NormalizeServer(server)
                ? password
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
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
            throw new BusinessException(T("Bitte die Adresse der Registry angeben, z. B. ghcr.io oder registry.example.com:5000 (leer: Docker Hub).", "Please enter the address of the registry, e.g. ghcr.io or registry.example.com:5000 (empty: Docker Hub)."), nameof(RegistryInput.Server));
        }

        var userName = input.UserName.Trim();
        if (userName.Length == 0)
        {
            throw new BusinessException(T("Bitte den Benutzernamen angeben.", "Please enter the user name."), nameof(RegistryInput.UserName));
        }

        if (passwordRequired && input.Password.Length == 0)
        {
            throw new BusinessException(T("Bitte das Passwort oder den Zugriffstoken angeben.", "Please enter the password or the access token."), nameof(RegistryInput.Password));
        }

        if (checkDuplicate && List().Any(other => other.Id != id && NormalizeServer(other.Server) == server))
        {
            throw new BusinessException(F("Für {0} gibt es schon ein Konto.", "An account for {0} already exists.", server), nameof(RegistryInput.Server));
        }

        return (server, userName);
    }
}
