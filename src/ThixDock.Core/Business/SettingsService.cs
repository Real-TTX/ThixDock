using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// Reading and changing the settings of this computer. Every change is checked here (values, policy) before it is
/// saved; the UI only offers. <see cref="Changed"/> tells the app (theme, engine, tray) what is new.
/// </summary>
public static class SettingsService
{
    /// <summary>Raised after every saved change (any thread).</summary>
    public static event EventHandler<AppSettings>? Changed;

    public static AppSettings Get() => SettingsStore.Read();

    /// <summary>Changes general settings (not the cloud connection: <see cref="SyncService"/>; not the secrets: <see cref="SecretService"/>).</summary>
    public static AppSettings Update(Func<AppSettings, AppSettings> change)
    {
        AccessPolicy.EnsureConfigurationEditable();
        var current = SettingsStore.Read();
        var next = change(current) with
        {
            Cloud = current.Cloud,
            ProtectedSecrets = current.ProtectedSecrets,
            ConnectionFiles = current.ConnectionFiles,
            LocalEngines = current.LocalEngines,
            SelectedEngine = current.SelectedEngine,
        };
        Validate(next);
        return Save(_ => next);
    }

    private static readonly HashSet<string> WindowModes = new(StringComparer.Ordinal) { "Normal", "Maximized", "FullScreen" };

    /// <summary>Things the app remembers by itself (window place, size and mode, menu, the chosen engine): no configuration lock.</summary>
    public static AppSettings Remember(Func<AppSettings, AppSettings> change)
    {
        var current = SettingsStore.Read();
        var next = change(current);
        return Save(_ => current with
        {
            WindowWidth = Math.Clamp(next.WindowWidth, 720, 4000),
            WindowHeight = Math.Clamp(next.WindowHeight, 480, 3000),
            WindowX = next.WindowX,
            WindowY = next.WindowY,
            WindowMode = WindowModes.Contains(next.WindowMode) ? next.WindowMode : "Normal",
            IsSidebarCollapsed = next.IsSidebarCollapsed,
            SelectedEngine = next.SelectedEngine,
        });
    }

    /// <summary>This computer has settings of its own already (ThixDock ran here before).</summary>
    public static bool HasSavedSettings => SettingsStore.Exists;

    /// <summary>The install options are set (only <see cref="InstallerOptions"/>): no configuration lock, the setup is no configuration change.</summary>
    internal static void RememberInstallOptionsApplied()
    {
        if (!Get().InstallOptionsApplied)
        {
            Save(settings => settings with { InstallOptionsApplied = true });
        }
    }

    /// <summary>
    /// A start of a bundle that is not installed (only <see cref="InstallerOptions"/>): settings this run begins are marked, so they never count
    /// as an earlier installation. Settings that were there before stay as they are. No configuration lock.
    /// </summary>
    internal static void RememberTrialRun()
    {
        if (!SettingsStore.Exists)
        {
            Save(settings => settings with { CreatedByTrialRun = true });
        }
    }

    /// <summary>The cloud part (only <see cref="SyncService"/>).</summary>
    internal static AppSettings UpdateCloud(Func<CloudSettings, CloudSettings> change) =>
        Save(settings => settings with { Cloud = change(settings.Cloud) });

    /// <summary>The protected secrets (only <see cref="SecretService"/>).</summary>
    internal static AppSettings UpdateSecrets(Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> change) =>
        Save(settings => settings with { ProtectedSecrets = change(settings.ProtectedSecrets) });

    /// <summary>The files of the saved connections on this device (only <see cref="ConnectionService"/>): no configuration lock, like the secrets.</summary>
    internal static AppSettings UpdateConnectionFiles(Func<IReadOnlyDictionary<string, DeviceFiles>, IReadOnlyDictionary<string, DeviceFiles>> change) =>
        Save(settings => settings with { ConnectionFiles = change(settings.ConnectionFiles) });

    /// <summary>The added engines of this computer (only <see cref="LocalEngineService"/>, which checks the policy itself).</summary>
    internal static AppSettings UpdateLocalEngines(Func<IReadOnlyList<LocalEngine>, IReadOnlyList<LocalEngine>> change) =>
        Save(settings => settings with { LocalEngines = change(settings.LocalEngines) });

    private static AppSettings Save(Func<AppSettings, AppSettings> change)
    {
        var saved = SettingsStore.Update(change);
        Changed?.Invoke(null, saved);
        return saved;
    }

    private static void Validate(AppSettings settings)
    {
        if (!Enum.IsDefined(settings.Theme))
        {
            throw new BusinessException(T("Diese Auswahl gibt es nicht.", "This choice does not exist."));
        }

        if (!AppSettings.LogTailChoices.Contains(settings.LogTail))
        {
            throw new BusinessException(T("Diese Anzahl gibt es nicht.", "This number does not exist."), nameof(AppSettings.LogTail));
        }

        if (!AppSettings.StopTimeoutChoices.Contains(settings.StopTimeoutSeconds))
        {
            throw new BusinessException(T("Diese Wartezeit gibt es nicht.", "This waiting time does not exist."), nameof(AppSettings.StopTimeoutSeconds));
        }

        if (settings.EngineCpus is < 1 or > 64)
        {
            throw new BusinessException(T("Bitte zwischen 1 und 64 CPUs wählen.", "Please choose between 1 and 64 CPUs."), nameof(AppSettings.EngineCpus));
        }

        if (settings.EngineMemoryGb is < 1 or > 512)
        {
            throw new BusinessException(T("Bitte zwischen 1 und 512 GB Arbeitsspeicher wählen.", "Please choose between 1 and 512 GB of memory."), nameof(AppSettings.EngineMemoryGb));
        }

        if (settings.EngineDiskGb is < 10 or > 4096)
        {
            throw new BusinessException(T("Bitte zwischen 10 und 4096 GB Speicherplatz wählen.", "Please choose between 10 and 4096 GB of disk space."), nameof(AppSettings.EngineDiskGb));
        }

        var host = settings.BrowserHost.Trim();
        if (host.Length == 0 || Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            throw new BusinessException(T("Bitte einen Rechnernamen oder eine Adresse angeben (z. B. localhost).", "Please enter a computer name or an address (e.g. localhost)."), nameof(AppSettings.BrowserHost));
        }
    }
}
