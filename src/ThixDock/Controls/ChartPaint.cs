using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;

namespace ThixDock.Controls;

/// <summary>Where a bar ends in its value (rounded there); <see cref="All"/> rounds every corner (a block of a segmented bar).</summary>
internal enum DataEnd
{
    Top,
    Bottom,
    Right,
    All,
}

/// <summary>
/// What the drawn charts (<see cref="BarChart"/>, <see cref="SegmentedBar"/>) share: the brushes of MatDesktop's theme for the mode the
/// control shows now, text in the font of the window, the label colour that reads best on a filled mark and the shape of a bar. Nothing
/// here is a colour of its own: the chrome comes from the <c>Mat.*</c> resources, the data from <see cref="DataColors"/>.
/// </summary>
internal static class ChartPaint
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    /// <summary>The brush of a theme resource (<c>Mat.TextMuted</c>) in the mode of <paramref name="control"/>; null when there is none.</summary>
    public static IBrush? Brush(Control control, string key) =>
        control.TryFindResource(key, control.ActualThemeVariant, out var value) && value is IBrush brush ? brush : null;

    /// <summary>Whether <paramref name="control"/> shows the dark mode.</summary>
    public static bool IsDark(Control control) => control.ActualThemeVariant == ThemeVariant.Dark;

    /// <summary>A text in the font of the window around <paramref name="control"/>.</summary>
    public static FormattedText Text(Control control, string text, double size, IBrush? brush, FontWeight weight = FontWeight.Normal) =>
        new(text, German, FlowDirection.LeftToRight, new Typeface(TextElement.GetFontFamily(control), FontStyle.Normal, weight), size, brush);

    /// <summary>The label colour of the palette (near-black or white) with the higher contrast on <paramref name="fill"/>.</summary>
    public static IBrush LabelOn(IBrush? fill)
    {
        var light = DataColors.LabelOnFill(dark: false);
        var dark = DataColors.LabelOnFill(dark: true);
        if (fill is not ISolidColorBrush solid || light is not ISolidColorBrush lightLabel || dark is not ISolidColorBrush darkLabel)
        {
            return dark;
        }

        var background = Luminance(solid.Color);
        return Contrast(background, Luminance(lightLabel.Color)) >= Contrast(background, Luminance(darkLabel.Color)) ? light : dark;
    }

    /// <summary>
    /// Step <paramref name="step"/> of <paramref name="count"/> of an ordinal ramp (ordered stages: idea … final) in one hue of the data palette:
    /// the first steps mixed toward the surface, the last toward the ink (near-black in light mode, white in dark mode). The ends were checked
    /// with the validator of the data-viz method for four steps: the lightest clears 2:1 on the surface, neighbours stay apart.
    /// </summary>
    public static IBrush OrdinalStep(Control control, int colorIndex, int step, int count)
    {
        var dark = IsDark(control);
        var hue = DataColors.Of(colorIndex, dark);
        var t = count <= 1 ? 0 : -0.45 + 0.85 * Math.Clamp(step, 0, count - 1) / (count - 1);
        var target = t < 0
            ? Brush(control, "Mat.Surface") is ISolidColorBrush surface ? surface.Color : hue
            : DataColors.LabelOnFill(dark) is ISolidColorBrush ink ? ink.Color : hue;
        var amount = Math.Abs(t);
        byte Mix(byte from, byte to) => (byte)Math.Round(from + (to - from) * amount);
        return new ImmutableSolidColorBrush(new Color(255, Mix(hue.R, target.R), Mix(hue.G, target.G), Mix(hue.B, target.B)));
    }

    /// <summary>A bar: the corners at its data end rounded (radius <paramref name="radius"/>), square where it stands on the baseline.</summary>
    public static Geometry BarGeometry(Rect rect, double radius, DataEnd dataEnd)
    {
        var r = Math.Max(0, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2));
        var (topLeft, topRight, bottomRight, bottomLeft) = dataEnd switch
        {
            DataEnd.Top => (r, r, 0.0, 0.0),
            DataEnd.Bottom => (0.0, 0.0, r, r),
            DataEnd.Right => (0.0, r, r, 0.0),
            _ => (r, r, r, r),
        };
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(rect.Left + topLeft, rect.Top), true);
            context.LineTo(new Point(rect.Right - topRight, rect.Top));
            Corner(context, topRight, new Point(rect.Right, rect.Top + topRight));
            context.LineTo(new Point(rect.Right, rect.Bottom - bottomRight));
            Corner(context, bottomRight, new Point(rect.Right - bottomRight, rect.Bottom));
            context.LineTo(new Point(rect.Left + bottomLeft, rect.Bottom));
            Corner(context, bottomLeft, new Point(rect.Left, rect.Bottom - bottomLeft));
            context.LineTo(new Point(rect.Left, rect.Top + topLeft));
            Corner(context, topLeft, new Point(rect.Left + topLeft, rect.Top));
            context.EndFigure(true);
        }

        return geometry;
    }

    /// <summary>"12.345" (German thousands); "−120" with a real minus.</summary>
    public static string Number(double value) => value < 0 ? "−" + (-value).ToString("N0", German) : value.ToString("N0", German);

    private static void Corner(StreamGeometryContext context, double radius, Point end)
    {
        if (radius > 0)
        {
            context.ArcTo(end, new Size(radius, radius), 0, false, SweepDirection.Clockwise);
        }
    }

    private static double Luminance(Color color)
    {
        static double Channel(byte value)
        {
            var c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    private static double Contrast(double first, double second) => (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
}
