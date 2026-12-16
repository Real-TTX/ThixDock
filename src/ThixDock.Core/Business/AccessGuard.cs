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
        var target = EngineService.Current ?? throw new BusinessException(T("Es ist keine Docker-Engine eingerichtet.", "No Docker engine is set up."));
        if (AccessPolicy.AreEnginesReadOnly)
        {
            throw new BusinessException(T("Änderungen an Engines wurden von einem Administrator gesperrt (Richtlinie ReadOnlyEngines): ThixDock zeigt nur an.", "Changes to engines have been locked by an administrator (policy ReadOnlyEngines): ThixDock only shows them."));
        }

        if (target.IsReadOnly)
        {
            throw new BusinessException(F("„{0}“ ist nur zum Ansehen verbunden. Ändere das in der Verbindung, um dort etwas zu starten, zu stoppen oder zu löschen.", "“{0}” is connected read only. Change this in the connection to start, stop or delete something there.", target.Name));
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
            return T("Diesen Containernamen gibt es schon.", "This container name already exists.");
        }

        if (message.Contains("port is already allocated", StringComparison.OrdinalIgnoreCase) || message.Contains("address already in use", StringComparison.OrdinalIgnoreCase))
        {
            return F("Der Port ist schon belegt ({0}).", "The port is already in use ({0}).", message);
        }

        if (message.Contains("pull access denied", StringComparison.OrdinalIgnoreCase) || message.Contains("manifest unknown", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not found: manifest", StringComparison.OrdinalIgnoreCase))
        {
            return F("Das Image wurde nicht gefunden oder braucht eine Anmeldung an der Registry ({0}).", "The image was not found or needs a sign-in to the registry ({0}).", message);
        }

        if (message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) || message.Contains("authentication required", StringComparison.OrdinalIgnoreCase))
        {
            return F("Die Registry hat die Anmeldung abgelehnt ({0}).", "The registry refused the sign-in ({0}).", message);
        }

        if (message.Contains("is being used by", StringComparison.OrdinalIgnoreCase) || message.Contains("volume is in use", StringComparison.OrdinalIgnoreCase)
            || message.Contains("has active endpoints", StringComparison.OrdinalIgnoreCase))
        {
            return F("Wird noch verwendet ({0}).", "Still in use ({0}).", message);
        }

        if (message.Contains("container is running", StringComparison.OrdinalIgnoreCase))
        {
            return T("Der Container läuft noch – stoppe ihn zuerst oder lösche ihn erzwungen.", "The container is still running – stop it first or force delete it.");
        }

        if (message.Contains("is not running", StringComparison.OrdinalIgnoreCase))
        {
            return T("Der Container läuft nicht.", "The container is not running.");
        }

        if (message.Contains("pre-defined network", StringComparison.OrdinalIgnoreCase))
        {
            return T("Die Netzwerke bridge, host und none gehören zu Docker und lassen sich nicht löschen.", "The networks bridge, host and none belong to Docker and cannot be deleted.");
        }

        return exception.Status switch
        {
            HttpStatusCode.NotFound => F("Nicht gefunden: {0}", "Not found: {0}", message),
            HttpStatusCode.Conflict => F("Konflikt: {0}", "Conflict: {0}", message),
            HttpStatusCode.Forbidden => F("Nicht erlaubt: {0}", "Not allowed: {0}", message),
            _ => F("Die Engine meldet: {0}", "The engine reports: {0}", message),
        };
    }
}
