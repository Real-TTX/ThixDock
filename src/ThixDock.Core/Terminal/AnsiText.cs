using System.Globalization;
using System.Text;

namespace ThixDock.Core.Terminal;

/// <summary>The style of log text: one of the 16 base colours of <see cref="TerminalPalette"/> (or <see cref="AnsiText.DefaultColor"/>) and bold.</summary>
public readonly record struct AnsiStyle(int Color, bool Bold)
{
    public static AnsiStyle Default { get; } = new(AnsiText.DefaultColor, false);

    public bool IsDefault => Color == AnsiText.DefaultColor && !Bold;
}

/// <summary>A piece of plain text in one style: <see cref="Start"/> and <see cref="Length"/> count characters of the plain text.</summary>
public readonly record struct AnsiRun(int Start, int Length, AnsiStyle Style);

/// <summary>A text without its escape sequences, the styled pieces of it, and the style in effect at its end (for the next piece of the same entry).</summary>
public sealed record AnsiResult(string Text, IReadOnlyList<AnsiRun> Runs, AnsiStyle End);

/// <summary>
/// The colours programs write into their logs (npm, Spring, uvicorn, Rails …): SGR sequences "ESC[…m" read as foreground colour (30–37,
/// 90–97, 39), bold (1, 22) and reset (0); 256 colours and true colour (38;5;n, 38;2;r;g;b) become the nearest of the 16 base colours.
/// Backgrounds, underline, italics and every other escape sequence (CSI, OSC, two-character escapes) are dropped, so the text that is left is
/// what a person reads – and what a copy gives.
/// </summary>
public static class AnsiText
{
    public const char Escape = '\u001b';

    /// <summary>The colour of the text around (the theme's).</summary>
    public const int DefaultColor = -1;

    /// <summary>Whether the text has any escape sequence (the quick way past <see cref="Parse"/>).</summary>
    public static bool HasEscapes(string text) => text.Contains(Escape, StringComparison.Ordinal);

    /// <summary>The text without any escape sequence.</summary>
    public static string Strip(string text) => HasEscapes(text) ? Parse(text, AnsiStyle.Default).Text : text;

    /// <summary>Reads <paramref name="text"/> starting in style <paramref name="start"/>: the plain text and its pieces that are not in the default style.</summary>
    public static AnsiResult Parse(string text, AnsiStyle start)
    {
        if (!HasEscapes(text))
        {
            return new AnsiResult(text, start.IsDefault || text.Length == 0 ? [] : [new AnsiRun(0, text.Length, start)], start);
        }

        var plain = new StringBuilder(text.Length);
        var runs = new List<AnsiRun>();
        var style = start;
        var runStart = 0;
        var index = 0;
        while (index < text.Length)
        {
            var character = text[index];
            if (character != Escape)
            {
                plain.Append(character);
                index++;
                continue;
            }

            var next = index + 1 < text.Length ? text[index + 1] : '\0';
            if (next == '[')
            {
                var end = index + 2;
                while (end < text.Length && text[end] is < '@' or > '~')
                {
                    end++;
                }

                if (end < text.Length && text[end] == 'm')
                {
                    var changed = Apply(style, text.AsSpan(index + 2, end - index - 2));
                    if (changed != style)
                    {
                        Close(runs, runStart, plain.Length, style);
                        runStart = plain.Length;
                        style = changed;
                    }
                }

                index = Math.Min(text.Length, end + 1);
            }
            else if (next == ']')
            {
                // OSC (a window title, a link): up to BEL or ESC \
                var end = index + 2;
                while (end < text.Length && text[end] != '\u0007' && !(text[end] == Escape && end + 1 < text.Length && text[end + 1] == '\\'))
                {
                    end++;
                }

                index = end >= text.Length ? text.Length : text[end] == '\u0007' ? end + 1 : end + 2;
            }
            else
            {
                // ESC and one character (ESC 7, ESC =, ESC ( B …), or a lone ESC at the end
                index = Math.Min(text.Length, index + (next is '(' or ')' ? 3 : 2));
            }
        }

        Close(runs, runStart, plain.Length, style);
        return new AnsiResult(plain.ToString(), runs, style);
    }

    /// <summary>
    /// A colour of the palette made readable on the log's background: on a light one too light colours (yellow, white, the bright ones) are
    /// darkened, on a dark one too dark ones (black, dark blue) lightened – the hue stays.
    /// </summary>
    public static uint Readable(uint rgb, bool darkBackground)
    {
        for (var step = 0; step < 12; step++)
        {
            var luminance = Luminance(rgb);
            if (darkBackground ? luminance >= 0.22 : luminance <= 0.28)
            {
                break;
            }

            rgb = darkBackground ? Mix(rgb, 0xFFFFFF, 0.18) : Mix(rgb, 0x000000, 0.15);
        }

        return rgb;
    }

    /// <summary>The nearest of the 16 base colours to a colour 0…255 or a true colour.</summary>
    internal static int Nearest(uint rgb)
    {
        var best = 0;
        var bestDistance = long.MaxValue;
        for (var color = 0; color < 16; color++)
        {
            var candidate = TerminalPalette.Rgb(color, isForeground: true);
            long red = (int)((rgb >> 16) & 0xFF) - (int)((candidate >> 16) & 0xFF);
            long green = (int)((rgb >> 8) & 0xFF) - (int)((candidate >> 8) & 0xFF);
            long blue = (int)(rgb & 0xFF) - (int)(candidate & 0xFF);
            var distance = 3 * red * red + 4 * green * green + 2 * blue * blue;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = color;
            }
        }

        return best;
    }

    private static void Close(List<AnsiRun> runs, int start, int end, AnsiStyle style)
    {
        if (end > start && !style.IsDefault)
        {
            runs.Add(new AnsiRun(start, end - start, style));
        }
    }

    /// <summary>The style after the parameters of one SGR sequence ("1;32", "38;5;208", "" = reset).</summary>
    private static AnsiStyle Apply(AnsiStyle style, ReadOnlySpan<char> parameters)
    {
        var codes = new List<int>();
        foreach (var part in parameters.ToString().Split(';', ':'))
        {
            codes.Add(int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? code : 0);
        }

        for (var index = 0; index < codes.Count; index++)
        {
            var code = codes[index];
            switch (code)
            {
                case 0:
                    style = AnsiStyle.Default;
                    break;
                case 1:
                    style = style with { Bold = true };
                    break;
                case 22:
                    style = style with { Bold = false };
                    break;
                case >= 30 and <= 37:
                    style = style with { Color = code - 30 };
                    break;
                case >= 90 and <= 97:
                    style = style with { Color = code - 90 + 8 };
                    break;
                case 39:
                    style = style with { Color = DefaultColor };
                    break;
                case 38 or 48:
                    var (color, used) = Extended(codes, index + 1);
                    if (code == 38 && color is { } chosen)
                    {
                        style = style with { Color = chosen };
                    }

                    index += used;
                    break;
            }
        }

        return style;
    }

    /// <summary>"5;n" or "2;r;g;b" after 38/48: the nearest base colour and how many codes it took.</summary>
    private static (int? Color, int Used) Extended(List<int> codes, int index)
    {
        if (index >= codes.Count)
        {
            return (null, 0);
        }

        if (codes[index] == 5 && index + 1 < codes.Count)
        {
            var value = Math.Clamp(codes[index + 1], 0, 255);
            return (value < 16 ? value : Nearest(TerminalPalette.Rgb(value, isForeground: true)), 2);
        }

        if (codes[index] == 2 && index + 3 < codes.Count)
        {
            var rgb = ((uint)Math.Clamp(codes[index + 1], 0, 255) << 16) | ((uint)Math.Clamp(codes[index + 2], 0, 255) << 8) | (uint)Math.Clamp(codes[index + 3], 0, 255);
            return (Nearest(rgb), 4);
        }

        return (null, 1);
    }

    private static double Luminance(uint rgb)
    {
        static double Channel(uint value)
        {
            var share = value / 255.0;
            return share <= 0.03928 ? share / 12.92 : Math.Pow((share + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel((rgb >> 16) & 0xFF) + 0.7152 * Channel((rgb >> 8) & 0xFF) + 0.0722 * Channel(rgb & 0xFF);
    }

    private static uint Mix(uint rgb, uint toward, double share)
    {
        static uint Part(uint from, uint to, double share) => (uint)Math.Round(from + (to - from * 1.0) * share);
        return (Part((rgb >> 16) & 0xFF, (toward >> 16) & 0xFF, share) << 16) | (Part((rgb >> 8) & 0xFF, (toward >> 8) & 0xFF, share) << 8) | Part(rgb & 0xFF, toward & 0xFF, share);
    }
}
