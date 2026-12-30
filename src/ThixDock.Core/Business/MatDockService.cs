using System.Net;
using System.Text.Json;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// This computer at a MatDock, as ThixPaper at MatPaper: MatDock answers a code, the person allows this computer on MatDock's page in the browser
/// (only an administrator of MatDock may – the key opens the Docker API of its environments, as much as MatDock's own terminal), and this
/// computer gets a key of its own. The key stays on this device like the passwords of registries (<see cref="SecretService"/>: DPAPI /
/// Keychain), bound to the address of MatDock; never in a record, the cloud or a log. With it every environment of MatDock can be a connection
/// (<see cref="ConnectionKind.MatDock"/>, <see cref="ConnectionService"/>); its Docker API goes through <c>MatDockTransport</c>.
/// In MatDock the person sees the computer under Profile → Apps and can disconnect it there.
/// </summary>
public static class MatDockService
{
    /// <summary>The field of the form that shows what went wrong with the sign-in.</summary>
    public const string SignInField = "SignIn";

    /// <summary>A MatDock at this address (https://dock.example.com, also below a path), cleaned: no slash at the end, no query; null when it is none.</summary>
    public static string? Normalize(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || !Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || uri.Host.Length == 0 || uri.UserInfo.Length > 0)
        {
            return null;
        }

        // Uri writes scheme and host in small letters: one MatDock has one key, however its address was typed
        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    /// <summary>The address of MatDock from a form, cleaned, or a BusinessException at the field.</summary>
    public static string CheckAddress(string? address) =>
        Normalize(address) ?? throw new BusinessException(T("Gib die Adresse von MatDock an, z. B. https://dock.example.com.", "Enter the address of MatDock, e.g. https://dock.example.com."), nameof(ConnectionInput.Host));

    /// <summary>Plain http: the key and the Docker API go unencrypted through the network.</summary>
    public static bool IsUnencrypted(string? address) => Normalize(address)?.StartsWith("http:", StringComparison.Ordinal) == true;

    /// <summary>Whether this computer has a key for the MatDock at this address.</summary>
    public static bool IsSignedIn(string? address) => Normalize(address) is { } normalized && SecretService.Has(SecretKey(normalized));

    /// <summary>The key of this computer at a MatDock (null: none) – for the transport of its environments, asked at every connection.</summary>
    internal static string? KeyOf(string address) => Normalize(address) is { } normalized ? SecretService.Read(SecretKey(normalized)) : null;

    /// <summary>
    /// Starts the sign-in of this computer: MatDock answers a code; the person opens <see cref="MatDockDeviceStart.VerificationUrl"/> in the browser
    /// (signed in to MatDock as always) and allows this computer.
    /// </summary>
    public static async Task<MatDockDeviceStart> StartSignInAsync(string address, CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureRemoteEnginesAllowed();
        var url = CheckAddress(address);
        using var client = MatDockClient.Create(url, null);
        try
        {
            return await client.StartDeviceSignInAsync(AppInfo.MachineName, cancellationToken);
        }
        catch (MatDockApiException exception) when (exception.Status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            throw new BusinessException(T("Dieser MatDock kennt die Anmeldung von ThixDock noch nicht – er braucht ein Update.", "This MatDock does not know ThixDock's sign-in yet – it needs an update."), nameof(ConnectionInput.Host));
        }
        catch (MatDockApiException exception)
        {
            Log.Warning($"MatDock {url}: {exception.Message}");
            throw new BusinessException(F("MatDock hat die Anmeldung abgelehnt (HTTP {0}).", "MatDock refused the sign-in (HTTP {0}).", (int)exception.Status), nameof(ConnectionInput.Host));
        }
        catch (Exception exception) when (IsUnreachable(exception, cancellationToken))
        {
            throw new BusinessException(Unreachable(url, exception), nameof(ConnectionInput.Host));
        }
    }

    /// <summary>
    /// Waits until the person allowed this computer in the browser (or said no, or the code expired), keeps the key on this device and returns the
    /// name of the account in MatDock.
    /// </summary>
    public static async Task<string> WaitForSignInAsync(string address, MatDockDeviceStart start, CancellationToken cancellationToken = default)
    {
        var url = CheckAddress(address);
        using var client = MatDockClient.Create(url, null);
        // the real clock: a pinned one (pictures, tests) would never let the code expire
        var until = DateTime.UtcNow.AddSeconds(Math.Max(30, start.ExpiresIn));
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(SignInPollInterval ?? TimeSpan.FromSeconds(Math.Clamp(start.Interval, 1, 10)), cancellationToken);
            try
            {
                if (await client.PollDeviceSignInAsync(start.DeviceCode, cancellationToken) is { } token)
                {
                    SecretService.Save(SecretKey(url), token.Token);
                    EngineService.Kick();
                    return token.AccountName ?? "";
                }
            }
            catch (MatDockApiException exception)
            {
                throw new BusinessException(exception.Error switch
                {
                    "access_denied" => T("Die Anmeldung wurde in MatDock abgelehnt.", "The sign-in was refused in MatDock."),
                    "expired_token" => T("Die Anmeldung ist abgelaufen. Bitte noch einmal.", "The sign-in has expired. Please try again."),
                    _ => T("Die Anmeldung wurde abgelehnt oder ist abgelaufen. Bitte noch einmal.", "The sign-in was refused or has expired. Please try again."),
                }, SignInField);
            }
            catch (Exception exception) when (IsUnreachable(exception, cancellationToken))
            {
                // a short break of the network: ask again
            }
        }

        throw new BusinessException(T("Die Anmeldung ist abgelaufen. Bitte noch einmal.", "The sign-in has expired. Please try again."), SignInField);
    }

    /// <summary>Tests ask without the pause of MatDock's interval.</summary>
    internal static TimeSpan? SignInPollInterval { get; set; }

    /// <summary>
    /// The environments of MatDock this computer may connect and whose account it uses. A key MatDock does not know any more is forgotten here
    /// (the person disconnected the computer in MatDock): the form offers the sign-in again.
    /// </summary>
    public static async Task<MatDockEnvironments> EnvironmentsAsync(string address, CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureRemoteEnginesAllowed();
        var url = CheckAddress(address);
        var key = await Task.Run(() => KeyOf(url), cancellationToken) ?? throw new BusinessException(SignInFirst, SignInField);
        using var client = MatDockClient.Create(url, key);
        try
        {
            var answer = await client.GetEnvironmentsAsync(cancellationToken);
            return answer with { Environments = answer.Environments.OrderBy(environment => environment.Name, StringComparer.CurrentCultureIgnoreCase).ToList() };
        }
        catch (MatDockApiException exception) when (exception.Status == HttpStatusCode.Unauthorized)
        {
            SecretService.Forget(SecretKey(url));
            throw new BusinessException(T("MatDock kennt diesen Computer nicht mehr (in MatDock getrennt oder abgelaufen). Bitte neu anmelden.", "MatDock no longer knows this computer (disconnected in MatDock or expired). Please sign in again."), SignInField);
        }
        catch (MatDockApiException exception) when (exception.Status == HttpStatusCode.Forbidden)
        {
            throw new BusinessException(T("Nur Administratoren von MatDock können ThixDock mit den Umgebungen verbinden.", "Only administrators of MatDock can connect ThixDock to the environments."), SignInField);
        }
        catch (MatDockApiException exception) when (exception.Status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            throw new BusinessException(T("Dieser MatDock kennt ThixDock noch nicht – er braucht ein Update.", "This MatDock does not know ThixDock yet – it needs an update."), nameof(ConnectionInput.Host));
        }
        catch (MatDockApiException exception)
        {
            Log.Warning($"MatDock {url}: {exception.Message}");
            throw new BusinessException(F("MatDock nennt die Umgebungen nicht (HTTP {0}).", "MatDock does not name the environments (HTTP {0}).", (int)exception.Status), SignInField);
        }
        catch (JsonException)
        {
            throw new BusinessException(F("Unter {0} antwortet kein MatDock.", "No MatDock answers at {0}.", url), nameof(ConnectionInput.Host));
        }
        catch (Exception exception) when (IsUnreachable(exception, cancellationToken))
        {
            throw new BusinessException(Unreachable(url, exception), nameof(ConnectionInput.Host));
        }
    }

    /// <summary>
    /// After a connection to a MatDock went: when no connection of this device uses that MatDock any more, its key is forgotten here and – in the
    /// background, as far as MatDock answers – disconnected in MatDock (Profile → Apps).
    /// </summary>
    internal static void ForgetIfUnused(string address)
    {
        if (Normalize(address) is not { } url || DockStore.Load<EngineConnection>().Any(connection => connection.Kind == ConnectionKind.MatDock && Normalize(connection.Host) == url))
        {
            return;
        }

        // Linux: a closed keyring asks for its password first, and the window goes on meanwhile
        LastRevoke = TokenStore.IsLocked(SecretKey(url)) ? Task.Run(() => ForgetAsync(url)) : ForgetAsync(url);
    }

    private static Task ForgetAsync(string url)
    {
        if (KeyOf(url) is not { } key)
        {
            return Task.CompletedTask;
        }

        SecretService.Forget(SecretKey(url));
        return Task.Run(async () =>
        {
            try
            {
                using var client = MatDockClient.Create(url, key);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await client.RevokeAsync(timeout.Token);
            }
            catch (Exception exception) when (exception is MatDockApiException or HttpRequestException or OperationCanceledException)
            {
                Log.Info($"MatDock {url}: the key of this computer was not disconnected there ({exception.Message}); it can be removed in MatDock under Profile › Apps.");
            }
        });
    }

    /// <summary>The disconnect of the last <see cref="ForgetIfUnused"/> (tests wait for it).</summary>
    internal static Task LastRevoke { get; private set; } = Task.CompletedTask;

    private static string SignInFirst => T("Melde diesen Computer bei MatDock an: „Im Browser anmelden“.", "Sign in this computer to MatDock: “Sign in in the browser”.");

    private static string SecretKey(string normalizedAddress) => "matdock:" + normalizedAddress;

    private static bool IsUnreachable(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private static string Unreachable(string url, Exception exception) =>
        exception is OperationCanceledException ? F("MatDock unter {0} antwortet nicht.", "MatDock at {0} does not respond.", url) : F("MatDock unter {0} ist nicht erreichbar: {1}", "MatDock at {0} cannot be reached: {1}", url, exception.Message);
}
