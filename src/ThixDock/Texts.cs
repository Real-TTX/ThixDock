using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock;

/// <summary>The words (German and English) the pages show for the values of the models (one place, so every page says the same).</summary>
internal static class Texts
{
    public static string RestartOf(RestartPolicy policy) => policy switch
    {
        RestartPolicy.Always => T("Immer", "Always"),
        RestartPolicy.UnlessStopped => T("Außer nach Stopp", "Unless stopped"),
        RestartPolicy.OnFailure => T("Bei Fehler", "On failure"),
        _ => T("Nie", "Never"),
    };

    public static IReadOnlyList<string> RestartChoices => Enum.GetValues<RestartPolicy>().Select(RestartOf).ToList();

    public static string SourceOf(EngineSource source) => source switch
    {
        EngineSource.ThixEngine => T("ThixDock-Engine", "ThixDock engine"),
        EngineSource.Local => T("Dieser Computer", "This computer"),
        EngineSource.Connection => T("Verbindung", "Connection"),
        _ => "Demo",
    };

    public static string ThixEngineStateOf(ThixEngineState state) => state switch
    {
        ThixEngineState.NotInstalled => T("Nicht eingerichtet", "Not set up"),
        ThixEngineState.Installing => T("Wird eingerichtet …", "Setting up …"),
        ThixEngineState.Stopped => T("Gestoppt", "Stopped"),
        ThixEngineState.Starting => T("Startet …", "Starting …"),
        ThixEngineState.Running => T("Läuft", "Running"),
        ThixEngineState.Stopping => T("Wird gestoppt …", "Stopping …"),
        ThixEngineState.Removing => T("Wird entfernt …", "Removing …"),
        ThixEngineState.Failed => T("Fehler", "Error"),
        _ => T("Nicht verfügbar", "Not available"),
    };

    /// <summary>"1 Container", "12 Container" / "1 Image", "3 Images" …</summary>
    public static string Count(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{Ui.FormatCount(count)} {many}";

    /// <summary>"vor 3 Min." / "vor 2 Std." / "vor 5 Tagen" / "am 12.11.2025" (English: "3 min ago" …, the date in the culture's short pattern).</summary>
    public static string Ago(DateTimeOffset time)
    {
        var span = Core.Infrastructure.AppClock.UtcNow - time.ToUniversalTime();
        if (span.TotalSeconds < 60)
        {
            return T("gerade eben", "just now");
        }

        if (span.TotalMinutes < 60)
        {
            return F("vor {0} Min.", "{0} min ago", (int)span.TotalMinutes);
        }

        if (span.TotalHours < 48)
        {
            return F("vor {0} Std.", "{0} h ago", (int)span.TotalHours);
        }

        return span.TotalDays < 60 ? F("vor {0} Tagen", "{0} days ago", (int)span.TotalDays) : F("am {0:d}", "on {0:d}", time.ToLocalTime());
    }
}
