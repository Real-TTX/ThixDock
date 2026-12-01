using System.Net;
using ThixDock.Core.Infrastructure.Docker;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The permission checks on engines. Every service of the business layer calls them before it changes something in an engine – whatever the UI
/// shows, hides or disables:
///   - the policy ReadOnlyEngines makes every engine read-only;
///   - a connection marked "Nur ansehen" (a production server) is read-only;
///   - an engine must be chosen at all.
/// </summary>
public static class AccessGuard
{
    /// <summary>Whether the chosen engine may be changed (for the UI: it disables what would be refused anyway).</summary>
    public static bool CanChange => AccessPolicy.AreEnginesReadOnly is false && EngineService.Current is { IsReadOnly: false };

    /// <summary>The chosen engine, when it may be changed; otherwise a BusinessException that says why.</summary>
    public static EngineTarget EnsureWritable()
    {
        var target = EngineService.Current ?? throw new BusinessException("Es ist keine Docker-Engine eingerichtet.");
        if (AccessPolicy.AreEnginesReadOnly)
        {
            throw new BusinessException("Änderungen an Engines wurden von einem Administrator gesperrt (Richtlinie ReadOnlyEngines): ThixDock zeigt nur an.");
        }

        if (target.IsReadOnly)
        {
            throw new BusinessException($"„{target.Name}“ ist nur zum Ansehen verbunden. Ändere das in der Verbindung, um dort etwas zu starten, zu stoppen oder zu löschen.");
        }

        return target;
    }
}

/// <summary>The engine's own messages, with a German sentence in front where the case is common.</summary>
internal static class DockerMessages
{
    public static string Translate(DockerApiException exception)
    {
        var message = exception.Message;
        if (message.Contains("is already in use", StringComparison.OrdinalIgnoreCase) && message.Contains("container name", StringComparison.OrdinalIgnoreCase))
        {
            return "Diesen Containernamen gibt es schon.";
        }

        if (message.Contains("port is already allocated", StringComparison.OrdinalIgnoreCase) || message.Contains("address already in use", StringComparison.OrdinalIgnoreCase))
        {
            return $"Der Port ist schon belegt ({message}).";
        }

        if (message.Contains("pull access denied", StringComparison.OrdinalIgnoreCase) || message.Contains("manifest unknown", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not found: manifest", StringComparison.OrdinalIgnoreCase))
        {
            return $"Das Image wurde nicht gefunden oder braucht eine Anmeldung an der Registry ({message}).";
        }

        if (message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) || message.Contains("authentication required", StringComparison.OrdinalIgnoreCase))
        {
            return $"Die Registry hat die Anmeldung abgelehnt ({message}).";
        }

        if (message.Contains("is being used by", StringComparison.OrdinalIgnoreCase) || message.Contains("volume is in use", StringComparison.OrdinalIgnoreCase)
            || message.Contains("has active endpoints", StringComparison.OrdinalIgnoreCase))
        {
            return $"Wird noch verwendet ({message}).";
        }

        if (message.Contains("container is running", StringComparison.OrdinalIgnoreCase))
        {
            return "Der Container läuft noch – stoppe ihn zuerst oder lösche ihn erzwungen.";
        }

        if (message.Contains("is not running", StringComparison.OrdinalIgnoreCase))
        {
            return "Der Container läuft nicht.";
        }

        if (message.Contains("pre-defined network", StringComparison.OrdinalIgnoreCase))
        {
            return "Die Netzwerke bridge, host und none gehören zu Docker und lassen sich nicht löschen.";
        }

        return exception.Status switch
        {
            HttpStatusCode.NotFound => $"Nicht gefunden: {message}",
            HttpStatusCode.Conflict => $"Konflikt: {message}",
            HttpStatusCode.Forbidden => $"Nicht erlaubt: {message}",
            _ => $"Die Engine meldet: {message}",
        };
    }
}
