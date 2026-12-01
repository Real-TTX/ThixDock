using ThixDock.Core.Business;
using ThixDock.Core.Models;

namespace ThixDock;

/// <summary>The German words the pages show for the values of the models (one place, so every page says the same).</summary>
internal static class Texts
{
    public static string RestartOf(RestartPolicy policy) => policy switch
    {
        RestartPolicy.Always => "Immer",
        RestartPolicy.UnlessStopped => "Außer nach Stopp",
        RestartPolicy.OnFailure => "Bei Fehler",
        _ => "Nie",
    };

    public static IReadOnlyList<string> RestartChoices { get; } = Enum.GetValues<RestartPolicy>().Select(RestartOf).ToList();

    public static string SourceOf(EngineSource source) => source switch
    {
        EngineSource.ThixEngine => "ThixDock-Engine",
        EngineSource.Local => "Dieser Computer",
        EngineSource.Connection => "Verbindung",
        _ => "Demo",
    };

    public static string ThixEngineStateOf(ThixEngineState state) => state switch
    {
        ThixEngineState.NotInstalled => "Nicht eingerichtet",
        ThixEngineState.Installing => "Wird eingerichtet …",
        ThixEngineState.Stopped => "Gestoppt",
        ThixEngineState.Starting => "Startet …",
        ThixEngineState.Running => "Läuft",
        ThixEngineState.Stopping => "Wird gestoppt …",
        ThixEngineState.Removing => "Wird entfernt …",
        ThixEngineState.Failed => "Fehler",
        _ => "Nicht verfügbar",
    };

    /// <summary>"1 Container", "12 Container" / "1 Image", "3 Images" …</summary>
    public static string Count(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{Ui.FormatCount(count)} {many}";

    /// <summary>"vor 3 Minuten" / "vor 2 Stunden" / "vor 5 Tagen" / "am 12.11.2025".</summary>
    public static string Ago(DateTimeOffset time)
    {
        var span = Core.Infrastructure.AppClock.UtcNow - time.ToUniversalTime();
        if (span.TotalSeconds < 60)
        {
            return "gerade eben";
        }

        if (span.TotalMinutes < 60)
        {
            return $"vor {(int)span.TotalMinutes} Min.";
        }

        if (span.TotalHours < 48)
        {
            return $"vor {(int)span.TotalHours} Std.";
        }

        return span.TotalDays < 60 ? $"vor {(int)span.TotalDays} Tagen" : $"am {time.ToLocalTime():dd.MM.yyyy}";
    }
}
