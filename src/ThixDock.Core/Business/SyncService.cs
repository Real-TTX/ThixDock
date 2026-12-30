using MatCloud.Contract;

using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The connection to MatCloud (the general sync, see <see cref="SyncContract"/>, app "dock"): signing the device in (in the browser or with a password) and
/// out, and one background loop that keeps the projects the same on every device:
///   pull the changes of the account -> push local changes (projects, manuscripts, the world …) -> long poll.
/// A local change wakes the loop at once (<see cref="Kick"/>), a change elsewhere ends the long poll. Without network the
/// loop waits and tries again (2 s, 4 s ... 60 s); a removed device (401) signs out.
/// </summary>
public static class SyncService
{
    /// <summary>The cloud a sign-in starts with while none was used yet; a MatCloud of one's own is typed over it.</summary>
    public const string DefaultServerUrl = "https://matcloud.info";

    private const int LongPollSeconds = 25;
    private static string NotConnected => T("Nicht verbunden", "Not connected");
    private static string DisabledByPolicy => T("Durch Richtlinie deaktiviert", "Turned off by policy");

    /// <summary>Changes that come together (a form saves, a list deletes several) go up in one round, this long after the last of them.</summary>
    private static readonly TimeSpan LocalChangeDelay = TimeSpan.FromMilliseconds(300);

    private static readonly object Gate = new();
    private static readonly Timer LocalChangeTimer = new(_ => Kick());
    private static CancellationTokenSource? _stop;
    private static CancellationTokenSource _kick = new();
    private static Task? _loop;
    private static SyncStatus _status = new(CloudState.Off, NotConnected);

    static SyncService()
    {
        DataEvents.Changed += OnDataChanged;
    }

    /// <summary>Raised when <see cref="Status"/> changes (any thread).</summary>
    public static event EventHandler<SyncStatus>? StatusChanged;

    public static SyncStatus Status => _status;

    public static bool IsConnected => SettingsService.Get().Cloud.IsConnected;

    /// <summary>
    /// Signs this computer in at MatCloud in the browser (works with every account, also one of MatIdentity without a password): MatCloud
    /// answers a code, <paramref name="onCode"/> shows it, <paramref name="openAddress"/> opens the page where the person confirms it; then
    /// this waits until it is confirmed, refused or expired. Returns false when <paramref name="cancellationToken"/> ended the wait. The
    /// token that comes back is kept protected, every project of this computer goes up.
    /// </summary>
    public static async Task<bool> ConnectInBrowserAsync(string serverUrl, string deviceName, Action<DeviceLinkStart> onCode, Action<string> openAddress,
        CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureCloudAllowed();
        var url = NormalizeServerUrl(serverUrl);
        deviceName = CheckDeviceName(deviceName);
        if (IsConnected)
        {
            await DisconnectAsync();
        }

        SetStatus(new SyncStatus(CloudState.Connecting, T("Warte auf die Bestätigung im Browser …", "Waiting for the confirmation in the browser …")));
        DeviceLoginResponse login;
        try
        {
            using var client = CloudClient.Create(url, null);
            var start = await client.StartLinkAsync(deviceName, cancellationToken);
            onCode(start);
            openAddress(start.VerificationUrl);
            login = await client.WaitForLinkAsync(start, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetStatus(new SyncStatus(CloudState.Off, NotConnected));
            return false;
        }
        catch (Exception exception) when (exception is CloudException or HttpRequestException or TaskCanceledException or UriFormatException or System.Text.Json.JsonException)
        {
            SetStatus(new SyncStatus(CloudState.Off, NotConnected));
            throw SignInFailed(exception, url);
        }

        await CompleteSignInAsync(url, login);
        return true;
    }

    /// <summary>
    /// Signs this computer in at MatCloud with the user name and password of a local account. The password is used once and never stored;
    /// the device token that comes back is kept protected. Every project of this computer goes up.
    /// </summary>
    public static async Task ConnectAsync(string serverUrl, string userName, string password, string deviceName, CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureCloudAllowed();
        var url = NormalizeServerUrl(serverUrl);
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new BusinessException(T("Bitte den Benutzernamen angeben.", "Please enter the user name."), nameof(CloudSettings.UserName));
        }

        if (string.IsNullOrEmpty(password))
        {
            throw new BusinessException(T("Bitte das Passwort angeben.", "Please enter the password."), "Password");
        }

        deviceName = CheckDeviceName(deviceName);
        if (IsConnected)
        {
            await DisconnectAsync();
        }

        SetStatus(new SyncStatus(CloudState.Connecting, T("Verbinde …", "Connecting …")));
        DeviceLoginResponse login;
        try
        {
            using var client = CloudClient.Create(url, null);
            login = await client.LoginAsync(userName.Trim(), password, deviceName, cancellationToken);
        }
        catch (CloudException exception) when (exception.IsUnauthorized)
        {
            SetStatus(new SyncStatus(CloudState.Off, NotConnected));
            throw new BusinessException(T("Benutzername oder Passwort stimmen nicht.", "User name or password is wrong."), "Password");
        }
        catch (Exception exception) when (exception is CloudException or HttpRequestException or TaskCanceledException or UriFormatException or System.Text.Json.JsonException)
        {
            SetStatus(new SyncStatus(CloudState.Off, NotConnected));
            throw SignInFailed(exception, url);
        }

        await CompleteSignInAsync(url, login);
    }

    /// <summary>
    /// At start: the sign-in MatLauncher left when it installed ThixDock (<see cref="CloudHandoff"/>). While this computer is not connected,
    /// ThixDock fetches its own token with it and is connected without the browser; the hand-over is removed when it was used or had expired, and
    /// kept when the cloud did not answer (the next start tries again). Returns the account it signed in with, or null. Never throws.
    /// </summary>
    public static async Task<string?> ConnectFromLauncherAsync(CancellationToken cancellationToken = default)
    {
        if (IsConnected || AccessPolicy.IsCloudDisabled)
        {
            CloudHandoff.Remove(CloudApps.Dock);
            return null;
        }

        if (CloudHandoff.Find(CloudApps.Dock) is not { } handoff)
        {
            return null;
        }

        string url;
        DeviceLoginResponse? login;
        try
        {
            url = NormalizeServerUrl(handoff.ServerUrl);
            using var client = CloudClient.Create(url, null);
            login = await client.RedeemHandoffAsync(handoff, cancellationToken);
        }
        catch (BusinessException)
        {
            CloudHandoff.Remove(CloudApps.Dock);
            return null;
        }
        catch (Exception exception) when (exception is CloudException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Log.Warning($"The sign-in of MatLauncher could not be fetched ({exception.Message}); trying again at the next start");
            return null;
        }

        CloudHandoff.Remove(CloudApps.Dock);
        if (login is null || IsConnected)
        {
            Log.Info("The sign-in of MatLauncher was used or had expired");
            return null;
        }

        if (!IsUsableLogin(login))
        {
            Log.Warning("The sign-in of MatLauncher came back with an invalid token or user name");
            return null;
        }

        await CompleteSignInAsync(url, login);
        Log.Info("Connected with the sign-in of MatLauncher");
        return login.Account.DisplayName.Length > 0 ? login.Account.DisplayName : login.Account.UserName;
    }

    /// <summary>Signs this computer out (the cloud forgets the device); the projects stay on this computer.</summary>
    public static async Task DisconnectAsync()
    {
        var cloud = SettingsService.Get().Cloud;
        Stop();
        if (cloud.IsConnected && await Task.Run(() => ReadToken(cloud)) is { } token)
        {
            try
            {
                using var client = CloudClient.Create(cloud.ServerUrl, token);
                await client.LogoutAsync(CancellationToken.None);
            }
            catch (Exception exception) when (exception is CloudException or HttpRequestException or TaskCanceledException)
            {
                Log.Warning($"Logout at the cloud failed ({exception.Message}); signing out locally");
            }
        }

        Forget(cloud);
        SetStatus(new SyncStatus(CloudState.Off, NotConnected));
    }

    /// <summary>Starts the background loop when this computer is connected.</summary>
    public static void Start()
    {
        var cloud = SettingsService.Get().Cloud;
        if (!cloud.IsConnected || AccessPolicy.IsCloudDisabled)
        {
            SetStatus(new SyncStatus(CloudState.Off, AccessPolicy.IsCloudDisabled ? DisabledByPolicy : NotConnected));
            return;
        }

        lock (Gate)
        {
            if (_loop is { IsCompleted: false })
            {
                return;
            }

            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            _loop = Task.Run(() => RunAsync(token), token);
        }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            _stop?.Cancel();
            _stop = null;
            _kick.Cancel();
        }

        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
        }

        _loop = null;
    }

    /// <summary>Something changed here (or the network is back): sync now instead of waiting.</summary>
    public static void Kick()
    {
        lock (Gate)
        {
            _kick.Cancel();
        }
    }

    /// <summary>
    /// A connection, registry, template or stack changed on this computer: it goes up now instead of after the long poll (else a change made
    /// right before quitting would wait for the next start). Every kind of ThixDock's own rows is synced (<see cref="EntityKinds.Collection"/>);
    /// a change the sync itself brought from the cloud wakes nothing.
    /// </summary>
    private static void OnDataChanged(object? sender, DataChange change)
    {
        if (change.IsRemote)
        {
            return;
        }

        LocalChangeTimer.Change(LocalChangeDelay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The address as it is stored: http(s) ("https://" when it is missing), no trailing slash, no query.</summary>
    public static string NormalizeServerUrl(string serverUrl)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            throw new BusinessException(T("Bitte die Adresse der Cloud angeben.", "Please enter the address of the cloud."), nameof(CloudSettings.ServerUrl));
        }

        try
        {
            return MatCloudClient.NormalizeServerUrl(serverUrl);
        }
        catch (UriFormatException)
        {
            throw new BusinessException(T("Das ist keine gültige Adresse (z. B. https://matcloud.info).", "This is not a valid address (e.g. https://matcloud.info)."), nameof(CloudSettings.ServerUrl));
        }
    }

    private static string CheckDeviceName(string deviceName)
    {
        deviceName = string.IsNullOrWhiteSpace(deviceName) ? AppInfo.MachineName : deviceName.Trim();
        if (deviceName.Length > CloudContract.MaxDeviceNameLength)
        {
            throw new BusinessException(F("Der Gerätename ist zu lang (höchstens {0} Zeichen).", "The device name is too long (at most {0} characters).", CloudContract.MaxDeviceNameLength), nameof(CloudSettings.DeviceName));
        }

        return deviceName;
    }

    /// <summary>A failed sign-in for the person: the message of MatCloud at its field, or "not reachable" at the address.</summary>
    private static BusinessException SignInFailed(Exception exception, string url) => exception is CloudException cloudException
        ? new BusinessException(cloudException.Message, FieldOf(cloudException.Field))
        : new BusinessException(F("Die MatCloud ist unter {0} nicht erreichbar.", "MatCloud cannot be reached at {0}.", url), nameof(CloudSettings.ServerUrl));

    /// <summary>A field MatCloud names ("deviceName") as the form here names it ("DeviceName"); the app itself has no field.</summary>
    private static string? FieldOf(string? field) =>
        string.IsNullOrEmpty(field) || field == "app" ? null : char.ToUpperInvariant(field[0]) + field[1..];

    /// <summary>Keeps the sign-in (the token protected, the account in the settings), marks everything for upload and starts the loop.</summary>
    private static Task CompleteSignInAsync(string url, DeviceLoginResponse login)
    {
        if (!IsUsableLogin(login))
        {
            // nothing of it is stored: a line break in the token or the user name would be a second command of "security -i" on a Mac
            SetStatus(new SyncStatus(CloudState.Off, NotConnected));
            throw new BusinessException(T("Die MatCloud hat eine ungültige Anmeldung geschickt.", "MatCloud sent an invalid sign-in."), nameof(CloudSettings.ServerUrl));
        }

        var protectedToken = TokenStore.Save(AccountKey(url, login.Account.UserName), login.Token);
        SettingsService.UpdateCloud(_ => new CloudSettings
        {
            ServerUrl = url,
            UserName = login.Account.UserName,
            DisplayName = login.Account.DisplayName,
            DeviceName = login.Account.DeviceName,
            DeviceId = login.DeviceId,
            LastRevision = 0,
            ProtectedToken = protectedToken,
        });

        DockStore.MarkAllPending();
        Log.Info($"Connected to {url} as device {login.DeviceId}");
        Start();
        return Task.CompletedTask;
    }

    /// <summary>A sign-in the cloud sent that can be kept: a token, and neither it nor the user name holds a control character.</summary>
    private static bool IsUsableLogin(DeviceLoginResponse login) =>
        !string.IsNullOrEmpty(login.Token) && !TokenStore.HasControlCharacters(login.Token) &&
        login.Account?.UserName is { } userName && !TokenStore.HasControlCharacters(userName);

    private static async Task RunAsync(CancellationToken stopToken)
    {
        var delay = TimeSpan.FromSeconds(2);
        while (!stopToken.IsCancellationRequested)
        {
            // an administrator may switch the cloud off while ThixDock runs: from then on nothing leaves the computer
            if (AccessPolicy.IsCloudDisabled)
            {
                Log.Info("Sync stopped: the policy DisableCloud is set");
                SetStatus(new SyncStatus(CloudState.Off, DisabledByPolicy, _status.LastSync));
                return;
            }

            CancellationToken kickToken;
            lock (Gate)
            {
                if (_kick.IsCancellationRequested)
                {
                    _kick.Dispose();
                    _kick = new CancellationTokenSource();
                }

                kickToken = _kick.Token;
            }

            var cloud = SettingsService.Get().Cloud;
            var token = ReadToken(cloud);
            if (cloud.IsConnected && token is null && OperatingSystem.IsLinux() && await LinuxApp.WaitForKeyringAsync(stopToken,
                    () => SetStatus(new SyncStatus(CloudState.Offline, T("Schlüsselbund gesperrt – zum Entsperren die App neu starten", "Keyring locked – restart the app to unlock it"), _status.LastSync))))
            {
                continue; // still signed in: a computer that signs in without a password has a closed keyring
            }

            if (!cloud.IsConnected || token is null)
            {
                SignedOut(cloud, T("Der Zugang zur Cloud fehlt – bitte neu anmelden.", "The access to the cloud is missing – please sign in again."));
                return;
            }

            try
            {
                using var client = CloudClient.Create(cloud.ServerUrl, token);
                SetStatus(_status with { State = CloudState.Syncing, Message = T("Synchronisiere …", "Syncing …") });
                await RoundAsync(client, stopToken);
                if (AccessPolicy.IsCloudDisabled)
                {
                    continue; // no long poll either: the head of the loop stops
                }

                SetStatus(new SyncStatus(CloudState.Online, T("Synchronisiert", "Synced"), DateTimeOffset.Now));
                delay = TimeSpan.FromSeconds(2);

                if (DockStore.Pending(1).Count > 0)
                {
                    continue;
                }

                using var waitToken = CancellationTokenSource.CreateLinkedTokenSource(stopToken, kickToken);
                await client.WaitAsync(SettingsService.Get().Cloud.LastRevision, LongPollSeconds, waitToken.Token);
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (kickToken.IsCancellationRequested)
            {
                // a local change: next round right away
            }
            catch (CloudException exception) when (exception.IsUnauthorized)
            {
                SignedOut(cloud, T("Dieses Gerät wurde in der Cloud entfernt – bitte neu anmelden.", "This device was removed in the cloud – please sign in again."));
                return;
            }
            catch (Exception exception) when (exception is CloudException or HttpRequestException or TaskCanceledException or IOException or System.Text.Json.JsonException)
            {
                Log.Warning($"Sync: {exception.GetType().Name}: {exception.Message}");
                SetStatus(new SyncStatus(CloudState.Offline, exception is CloudException ? exception.Message : T("Cloud nicht erreichbar – neuer Versuch folgt", "Cloud cannot be reached – will try again"), _status.LastSync));
                try
                {
                    using var waitToken = CancellationTokenSource.CreateLinkedTokenSource(stopToken, kickToken);
                    await Task.Delay(delay, waitToken.Token);
                }
                catch (OperationCanceledException) when (!stopToken.IsCancellationRequested)
                {
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
            }
        }
    }

    /// <summary>Tests start disconnected.</summary>
    internal static void ResetForTests()
    {
        Stop();
        _status = new SyncStatus(CloudState.Off, NotConnected);
    }

    /// <summary>One round without the long poll (tests).</summary>
    internal static async Task SyncOnceAsync(CancellationToken cancellationToken = default)
    {
        var cloud = SettingsService.Get().Cloud;
        var token = ReadToken(cloud) ?? throw new InvalidOperationException("This computer is not connected.");
        using var client = CloudClient.Create(cloud.ServerUrl, token);
        await RoundAsync(client, cancellationToken);
    }

    /// <summary>
    /// pull the account's changes -> push local changes. Pulling first is how two writers of the same scene meet: a scene that changed here and
    /// elsewhere becomes two (DockSyncItems) before this computer could overwrite the other text.
    /// </summary>
    private static async Task RoundAsync(CloudClient client, CancellationToken cancellationToken)
    {
        // the policy DisableCloud: no pull and no push, also in a round that was asked for while it was set
        if (AccessPolicy.IsCloudDisabled)
        {
            return;
        }

        await PullAsync(client, cancellationToken);
        await PushAsync(client, cancellationToken);
    }

    private static async Task PushAsync(CloudClient client, CancellationToken cancellationToken)
    {
        for (var round = 0; round < 100; round++)
        {
            var pending = DockStore.Pending(SyncContract.MaxBatchSize);
            if (pending.Count == 0 || AccessPolicy.IsCloudDisabled)
            {
                return;
            }

            var batch = TakeBatch(pending);
            if (batch.Count == 0)
            {
                continue;
            }

            try
            {
                var response = await client.PushAsync(new SyncPushRequest(batch.Select(entry => entry.Item).ToList()), cancellationToken);
                ApplyPushResults(response, batch);
            }
            catch (CloudException exception) when (exception.StatusCode == System.Net.HttpStatusCode.BadRequest)
            {
                // the cloud refuses a whole push for one item it does not accept: one by one, the refused one stays here only
                foreach (var entry in batch)
                {
                    try
                    {
                        ApplyPushResults(await client.PushAsync(new SyncPushRequest([entry.Item]), cancellationToken), [entry]);
                    }
                    catch (CloudException single) when (single.StatusCode == System.Net.HttpStatusCode.BadRequest)
                    {
                        Log.Warning($"The cloud refused {entry.Row.Kind} {entry.Row.Id}: {single.Message}");
                        MarkLocalOnly(entry.Row);
                    }
                }
            }
        }
    }

    /// <summary>
    /// The items of one push for the pending rows. A row that cannot go up (too large for the cloud) stays on this computer only. A row deleted
    /// since <see cref="DockStore.Pending"/> was read has no data any more – it is no such row: its tombstone is pending and goes up as a
    /// delete in the next batch (marking it "local only" would lose the delete, and the other devices would keep the item for ever).
    /// </summary>
    internal static List<(PendingRow Row, SyncItemDto Item)> TakeBatch(IReadOnlyList<PendingRow> pending)
    {
        // a stack carries its compose file: the body of one push stays well below the limit of the cloud
        var batch = new List<(PendingRow Row, SyncItemDto Item)>();
        long bytes = 0;
        foreach (var row in pending)
        {
            var item = DockSyncItems.ToItem(row);
            if (item is null)
            {
                DockStore.SetLiveRowLocalOnly(row.Kind, row.Id);
                continue;
            }

            bytes += item.Data?.Length ?? 0;
            if (batch.Count > 0 && bytes > SyncContract.MaxPushBytes / 4)
            {
                break;
            }

            batch.Add((row, item));
        }

        return batch;
    }

    private static void ApplyPushResults(SyncPushResponse response, List<(PendingRow Row, SyncItemDto Item)> batch)
    {
        foreach (var result in response.Results)
        {
            var entry = batch.FirstOrDefault(candidate => candidate.Item.Collection == result.Collection && candidate.Item.Key == result.Key);
            if (entry.Item is null)
            {
                continue;
            }

            if (result.Applied || result.Current is null)
            {
                DockStore.SetSynced(entry.Row.Kind, entry.Row.Id, entry.Row.ClientUpdateDate);
            }
            else
            {
                // a newer change was there already: it wins here too (a scene text of this computer becomes a conflict copy)
                DockSyncItems.Apply(result.Current);
            }
        }
    }

    /// <summary>
    /// The refused row stays here only – the row as it was sent: deleted or changed during the push, it stays pending (marking a tombstone
    /// "local only" would lose the delete, as in <see cref="TakeBatch"/>).
    /// </summary>
    private static void MarkLocalOnly(PendingRow row) => DockStore.SetLocalOnlyIfUnchanged(row);

    /// <summary>Applies everything above the last revision.</summary>
    private static async Task PullAsync(CloudClient client, CancellationToken cancellationToken)
    {
        while (true)
        {
            var since = SettingsService.Get().Cloud.LastRevision;
            var changes = await client.GetChangesAsync(since, SyncContract.MaxBatchSize, cancellationToken);
            foreach (var item in changes.Items.OrderBy(DockSyncItems.OrderOf))
            {
                DockSyncItems.Apply(item);
            }

            var reached = changes.HasMore && changes.Items.Count > 0 ? changes.Items.Max(item => item.Revision) : Math.Max(changes.Latest, since);
            SettingsService.UpdateCloud(cloud => cloud with { LastRevision = Math.Max(cloud.LastRevision, reached) });
            if (!changes.HasMore || changes.Items.Count == 0)
            {
                return;
            }
        }
    }

    private static void SignedOut(CloudSettings cloud, string message)
    {
        Log.Warning($"Sync: signed out ({message})");
        Forget(cloud);
        SetStatus(new SyncStatus(CloudState.SignedOut, message));
    }

    private static void Forget(CloudSettings cloud)
    {
        if (cloud.ServerUrl.Length > 0)
        {
            TokenStore.Delete(AccountKey(cloud.ServerUrl, cloud.UserName));
        }

        SettingsService.UpdateCloud(current => new CloudSettings { ServerUrl = current.ServerUrl, UserName = current.UserName, DeviceName = current.DeviceName });
        // the deletes the cloud does not know yet stay and go up with the next sign-in (else the items would come back from the cloud)
        DockStore.RemoveSettledTombstones();
    }

    private static string? ReadToken(CloudSettings cloud) =>
        cloud.IsConnected ? TokenStore.Read(AccountKey(cloud.ServerUrl, cloud.UserName), cloud.ProtectedToken) : null;

    private static string AccountKey(string serverUrl, string userName) => $"{userName}@{serverUrl}";

    private static void SetStatus(SyncStatus status)
    {
        if (status == _status)
        {
            return;
        }

        _status = status;
        StatusChanged?.Invoke(null, status);
    }
}
