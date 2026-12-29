using Avalonia.Threading;
using ThixDock.Core.Business;
using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock;

/// <summary>
/// When to look for updates and what to do with one: check shortly after start and every 6 hours (when enabled),
/// install on its own with "full auto update", otherwise only point to it (tray, settings). A full auto update never restarts ThixDock
/// under the hands of an author: while the window is open and was used in the last minutes, it waits and tries again later.
/// </summary>
internal static class UpdateCoordinator
{
    private static readonly DispatcherTimer Timer = new() { Interval = UpdateService.CheckInterval };

    /// <summary>How long the window has to be left alone before a full auto update installs while it is open.</summary>
    private static readonly TimeSpan QuietTime = TimeSpan.FromMinutes(10);

    private static int _notifiedFailedBuild;

    /// <summary>Raised on the UI thread with the newest result.</summary>
    public static event EventHandler<UpdateCheckResult>? Checked;

    public static void Start()
    {
        if (!UpdateService.CanUpdate)
        {
            return;
        }

        Timer.Tick += async (_, _) => await CheckInBackgroundAsync();
        Timer.Start();

        // The first check waits a bit: the sign-in has more important things to do.
        DispatcherTimer.RunOnce(() => _ = CheckInBackgroundAsync(), TimeSpan.FromSeconds(45));
    }

    public static async Task<UpdateCheckResult> CheckAsync()
    {
        var result = await UpdateService.CheckAsync();
        Checked?.Invoke(null, result);
        return result;
    }

    /// <summary>
    /// Downloads and starts the installation, then ends ThixDock; the update starts it again - with its window when the update was asked
    /// for there (<paramref name="showWindow"/>) or the window was open, else quietly in the tray. The ThixDock engine and its containers
    /// keep running through it.
    /// </summary>
    public static async Task InstallAsync(UpdateManifest manifest, IProgress<double>? progress = null, bool showWindow = false)
    {
        await UpdateService.DownloadAndStartInstallerAsync(manifest, progress, showWindowAfter: showWindow || App.Instance.IsMainWindowShown);
        App.Instance.ExitApplication(forUpdate: true);
    }

    /// <summary>Says once per version and run that the update did not install (the tray; the settings offer "Update installieren").</summary>
    private static void NotifyFailedOnce(UpdateManifest manifest)
    {
        if (_notifiedFailedBuild == manifest.BuildNumber)
        {
            return;
        }

        _notifiedFailedBuild = manifest.BuildNumber;
        App.Instance.Notify(T("Update nicht installiert", "Update not installed"),
            F("ThixDock {0} ließ sich nicht installieren. Einstellungen › Updates › „Update installieren“ versucht es erneut.", "ThixDock {0} could not be installed. Settings › Updates › “Install update” tries again.", manifest.Version), isWarning: true);
    }

    private static async Task CheckInBackgroundAsync()
    {
        // The new version could not start while the display of a Mac sleeps: the update waits for it, and this one works through the night.
        if (MatDesktop.MatDisplay.PostponeUntilOn(CheckInBackgroundAsync))
        {
            return;
        }

        var settings = SettingsService.Get();
        if (!settings.CheckForUpdates)
        {
            return;
        }

        try
        {
            var result = await CheckAsync();
            if (result is { IsUpdateAvailable: true, Manifest: { } manifest } && UpdateService.InstallsAutomatically(settings))
            {
                if (!result.CanInstall)
                {
                    return; // ThixDock may not replace itself here: the settings name the way, nothing is downloaded
                }

                if (UpdateService.FailedBefore(manifest))
                {
                    // installed before and the old version came back: no loop of downloads and restarts; the settings still offer it
                    Log.Warning($"Full auto update: {manifest.Version} failed to install before; not again for now");
                    NotifyFailedOnce(manifest);
                    return;
                }

                if (App.Instance.IsMainWindowShown && App.Instance.MainWindow is { } window && DateTime.UtcNow - window.LastActivity < QuietTime)
                {
                    // somebody is writing: the update waits until the window has been quiet for a while (or is hidden)
                    Log.Info($"Full auto update: {manifest.Version} waits while the window is in use");
                    DispatcherTimer.RunOnce(() => _ = CheckInBackgroundAsync(), QuietTime);
                    return;
                }

                Log.Info($"Full auto update: installing {manifest.Version}");
                await InstallAsync(manifest);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or Core.Models.BusinessException)
        {
            Log.Warning($"Automatic update failed: {exception.Message}");
        }
        catch (Exception exception)
        {
            // a timer callback: nothing may escape, but nothing may pass unnoticed either
            Log.Error("Automatic update failed", exception);
        }
    }
}
