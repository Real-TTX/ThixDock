using ThixDock.Core.Infrastructure;

namespace ThixDock.Core.Business;

/// <summary>
/// What ThixDock does for itself when it starts and when it ends (the engines and the sync have their own services). The app calls
/// these; the files, the LaunchAgent and the database are the business layer's.
/// </summary>
public static class AppLifecycle
{
    /// <summary>
    /// At the start of the application: macOS has no setup, so the first start of an installed bundle applies the install options of
    /// installer.json (autostart, automatic updates) once, and a LaunchAgent written for another place of the bundle is written again for
    /// this one. Nothing here may stop the start: a failure is only logged.
    /// </summary>
    public static void Started(string executablePath, Action<string> log)
    {
        try
        {
            InstallerOptions.ApplyOnFirstStart(executablePath, log);
            AutostartService.RepairEntry(executablePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"The install options of the first start could not be applied: {exception.Message}");
        }
    }

    /// <summary>At the end of the application: closes the database of ThixDock's own rows.</summary>
    public static void Ended() => DockStore.Close();
}
