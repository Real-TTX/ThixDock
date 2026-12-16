using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;
using ThixDock.Core.Models;

namespace ThixDock.Controls;

/// <summary>
/// The state of a container (or an engine) as a dot and a word: running green, paused and restarting amber, exited with an error red, stopped grey.
/// The colour never stands alone: the word says it too.
/// </summary>
public sealed class StatePill : StackPanel
{
    private readonly Ellipse _dot = new() { Width = 9, Height = 9, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _word = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

    public StatePill()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 8;
        Children.Add(_dot);
        Children.Add(_word);
    }

    public string Word => _word.Text ?? "";

    /// <summary>Shows a word with the colour token of its kind ("Mat.Success", "Mat.Warning", "Mat.Danger", "Mat.TextFaint").</summary>
    public StatePill Show(string word, string colorToken)
    {
        _word.Text = word;
        _dot.Use(Shape.FillProperty, colorToken);
        AutomationProperties.SetName(this, word);
        return this;
    }

    /// <summary>The state of a container ("Läuft", "Pausiert", "Beendet (1)" …).</summary>
    public static StatePill Of(ContainerInfo container)
    {
        var pill = new StatePill();
        var (word, token) = Words(container);
        return pill.Show(word, token);
    }

    public static (string Word, string Token) Words(ContainerInfo container) => container.State switch
    {
        ContainerState.Running when container.Health == "unhealthy" => (T("Läuft · ungesund", "Running · unhealthy"), "Mat.Danger"),
        ContainerState.Running when container.Health == "starting" => (T("Läuft · prüft", "Running · checking"), "Mat.Warning"),
        ContainerState.Running => (T("Läuft", "Running"), "Mat.Success"),
        ContainerState.Paused => (T("Pausiert", "Paused"), "Mat.Warning"),
        ContainerState.Restarting => (T("Startet neu", "Restarting"), "Mat.Warning"),
        ContainerState.Removing => (T("Wird entfernt", "Removing"), "Mat.Warning"),
        ContainerState.Created => (T("Angelegt", "Created"), "Mat.TextFaint"),
        ContainerState.Dead => (T("Defekt", "Dead"), "Mat.Danger"),
        _ => ExitCode(container.Status) is { } code and not 0 and not 137 and not 143 ? (F("Beendet ({0})", "Exited ({0})", code), "Mat.Danger") : (T("Gestoppt", "Stopped"), "Mat.TextFaint"),
    };

    /// <summary>The exit code in Docker's status ("Exited (1) 3 hours ago" → 1).</summary>
    public static int? ExitCode(string status)
    {
        var open = status.IndexOf('(', StringComparison.Ordinal);
        var close = status.IndexOf(')', StringComparison.Ordinal);
        return status.StartsWith("Exited", StringComparison.Ordinal) && open > 0 && close > open && int.TryParse(status[(open + 1)..close], out var code) ? code : null;
    }
}
