using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using MatDesktop;
using ThixDock.Core.Models;
using ThixDock.Core.Terminal;

namespace ThixDock.Controls;

/// <summary>
/// A long, growing text to read (the log of a container or a whole stack, the output of a pull, a build or compose, the JSON of an inspect):
/// AvaloniaEdit shows only what is on the screen, so 100 000 lines stay quick. Lines of the error output are red; the colours and bold text
/// programs write with escape sequences (ANSI SGR) show as colours of the terminal palette made readable on the theme's background, and the
/// sequences themselves never reach the text (a copy gives plain text). A merged log puts the source of every line in front of it ("web | …"),
/// each source in its colour of the data palette. With <see cref="Follow"/> it stays at the end while lines come in. At most
/// <see cref="MaxLines"/> are kept (the oldest go). Read-only, selectable, Strg+F searches.
/// </summary>
public sealed class LogView : Border
{
    private const string SourceSeparator = " | ";

    private static readonly Dictionary<(int Color, bool Bold, bool Dark), IBrush> AnsiBrushes = [];

    private readonly TextEditor _editor = new()
    {
        IsReadOnly = true,
        ShowLineNumbers = false,
        WordWrap = false,
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        Padding = new Thickness(10, 8),
    };

    // keyed by the absolute number of a line (the lines dropped so far + its number in the document): dropping the oldest lines never rewrites them
    private readonly HashSet<long> _errorLines = [];
    private readonly Dictionary<long, LineMarks> _marks = [];
    private readonly Dictionary<string, int> _sourceColors = new(StringComparer.Ordinal);
    private readonly LineColorizer _colorizer;
    private int _sourceWidth;
    private int _lines;
    private long _dropped;

    public LogView(string name)
    {
        this.Themed("MatCard");
        Padding = new Thickness(0);
        ClipToBounds = true;
        _editor.FontFamily = MatTheme.MonoFont();
        _editor.FontSize = MatTokens.Type.FsSm;
        _editor.Use(TextEditor.ForegroundProperty, "Mat.Text");
        _editor.Background = null;
        _editor.Options.EnableHyperlinks = true;
        _editor.Options.AllowScrollBelowDocument = false;
        _colorizer = new LineColorizer(this);
        _editor.TextArea.TextView.LineTransformers.Add(_colorizer);
        AutomationProperties.SetName(_editor, name);
        Child = _editor;
    }

    public TextEditor Editor => _editor;

    /// <summary>Stay at the end while lines come in.</summary>
    public bool Follow { get; set; } = true;

    public int MaxLines { get; set; } = 50_000;

    /// <summary>Show the time of a line in front of it.</summary>
    public bool ShowTimes { get; set; }

    /// <summary>The text shown – plain, without escape sequences.</summary>
    public string Text => _editor.Text;

    public int LineCount => _lines;

    /// <summary>Whether line <paramref name="number"/> (from 1) of the document is coloured as error output (tests).</summary>
    internal bool IsErrorLine(int number) => _errorLines.Contains(_dropped + number);

    /// <summary>The coloured pieces of line <paramref name="number"/> (from 1; offsets within the line, tests).</summary>
    internal IReadOnlyList<AnsiRun> RunsOf(int number) => _marks.TryGetValue(_dropped + number, out var marks) ? marks.Runs : [];

    /// <summary>How many lines carry an error mark or marks (tests: what goes with the oldest lines goes from these too).</summary>
    internal int MarkedLineCount => _errorLines.Count + _marks.Count;

    /// <summary>The palette index of a source of a merged log, or null when it has none yet (tests).</summary>
    internal int? SourceColorOf(string source) => _sourceColors.TryGetValue(source, out var index) ? index : null;

    /// <summary>
    /// The sources of a merged log in a fixed order: each gets its colour of the data palette (in this order) and the names are padded to the
    /// longest, so the lines start in one column. A source that is not named here gets the next colour when its first line comes.
    /// </summary>
    public void UseSources(IEnumerable<string> sources)
    {
        _sourceColors.Clear();
        _sourceWidth = 0;
        foreach (var source in sources.Where(source => source.Length > 0).Distinct())
        {
            AddSource(source);
        }
    }

    public void Clear()
    {
        _editor.Document.Text = "";
        _errorLines.Clear();
        _marks.Clear();
        _lines = 0;
        _dropped = 0;
    }

    /// <summary>Shows a whole text (an inspect, a finished output).</summary>
    public void SetText(string text)
    {
        Clear();
        _editor.Document.Text = AnsiText.Strip(text);
        _lines = _editor.Document.LineCount;
        _editor.ScrollToHome();
    }

    /// <summary>Adds lines of a log (on the UI thread).</summary>
    public void Append(IReadOnlyList<LogLine> lines)
    {
        if (lines.Count == 0)
        {
            return;
        }

        var text = new StringBuilder();
        var first = _lines == 0;
        foreach (var line in lines)
        {
            // a colour set in one piece of an entry goes on in the next (an entry with \n inside); every entry starts plain
            var style = AnsiStyle.Default;
            foreach (var (dropped, raw) in Parts(line.Text))
            {
                if (!first)
                {
                    text.Append('\n');
                }

                first = false;
                _lines++;
                if (line.IsError)
                {
                    _errorLines.Add(_dropped + _lines);
                }

                var start = text.Length;
                var sourceLength = 0;
                if (line.Source.Length > 0)
                {
                    if (!_sourceColors.ContainsKey(line.Source))
                    {
                        AddSource(line.Source);
                    }

                    sourceLength = _sourceWidth;
                    text.Append(line.Source.PadRight(_sourceWidth)).Append(SourceSeparator);
                }

                if (ShowTimes && line.Time is { } time)
                {
                    text.Append(time.ToLocalTime().ToString("dd.MM. HH:mm:ss  "));
                }

                if (dropped.Length > 0)
                {
                    style = AnsiText.Parse(dropped, style).End;
                }

                var parsed = AnsiText.Parse(raw, style);
                style = parsed.End;
                var offset = text.Length - start;
                text.Append(parsed.Text);
                if (sourceLength > 0 || parsed.Runs.Count > 0)
                {
                    var runs = offset == 0 ? parsed.Runs : parsed.Runs.Select(run => run with { Start = run.Start + offset }).ToList();
                    _marks[_dropped + _lines] = new LineMarks(line.Source, sourceLength, runs);
                }
            }
        }

        _editor.Document.Insert(_editor.Document.TextLength, text.ToString());
        Trim();
        if (Follow)
        {
            _editor.ScrollToEnd();
        }
    }

    /// <summary>Adds plain lines (the output of a program).</summary>
    public void AppendLines(params string[] lines) => Append(lines.Select(line => new LogLine(null, line, false)).ToList());

    /// <summary>
    /// The lines of the document one entry becomes, so that every line counted is one line of the editor (which breaks at \r as well): a progress
    /// line rewritten with \r ("10%\r50%\r100%") shows what a terminal would show at its end ("100%"); a \n inside an entry starts a new line.
    /// <c>Dropped</c> is what the \r overwrote: its escape sequences still set the colour of the rest.
    /// </summary>
    internal static IEnumerable<(string Dropped, string Line)> Parts(string text)
    {
        foreach (var piece in text.Split('\n'))
        {
            var line = piece.TrimEnd('\r');
            var dropped = "";
            var carriageReturn = line.LastIndexOf('\r');
            if (carriageReturn >= 0)
            {
                dropped = line[..carriageReturn];
                line = line[(carriageReturn + 1)..];
            }

            yield return (dropped, line.Replace("\t", "    ", StringComparison.Ordinal));
        }
    }

    private void AddSource(string source)
    {
        _sourceColors[source] = _sourceColors.Count % DataPalette.Count;
        _sourceWidth = Math.Max(_sourceWidth, source.Length);
    }

    private void Trim()
    {
        if (_lines <= MaxLines)
        {
            return;
        }

        var drop = _lines - MaxLines;
        var end = _editor.Document.GetLineByNumber(drop + 1).Offset;
        _editor.Document.Remove(0, end);

        // only the dropped lines lose their marks: the work is the lines dropped, not the lines kept
        for (var line = _dropped + 1; line <= _dropped + drop; line++)
        {
            _errorLines.Remove(line);
            _marks.Remove(line);
        }

        _dropped += drop;
        _lines = MaxLines;
    }

    /// <summary>The brush of a colour of the terminal palette (bold shows the bright one), readable on the background of the theme.</summary>
    private static IBrush AnsiBrush(int color, bool bold, bool dark)
    {
        if (!AnsiBrushes.TryGetValue((color, bold, dark), out var brush))
        {
            var rgb = AnsiText.Readable(TerminalPalette.Rgb(color, isForeground: true, bold), dark);
            brush = new ImmutableSolidColorBrush(new Color(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            AnsiBrushes[(color, bold, dark)] = brush;
        }

        return brush;
    }

    /// <summary>What a line has besides its text: the source in front of it (padded to <c>SourceLength</c>) and its coloured pieces.</summary>
    private sealed record LineMarks(string Source, int SourceLength, IReadOnlyList<AnsiRun> Runs);

    /// <summary>
    /// Colours a line: the error output in the danger colour of the theme, the pieces of its escape sequences in their colours (bold in bold), the
    /// source in front in its colour of the data palette. Only the lines on the screen are coloured.
    /// </summary>
    private sealed class LineColorizer(LogView owner) : DocumentColorizingTransformer
    {
        protected override void ColorizeLine(DocumentLine line)
        {
            if (line.Length == 0)
            {
                return;
            }

            var number = owner._dropped + line.LineNumber;
            if (owner._errorLines.Contains(number)
                && owner.TryFindResource("Mat.DangerText", owner.ActualThemeVariant, out var value) && value is IBrush danger)
            {
                ChangeLinePart(line.Offset, line.EndOffset, element => element.TextRunProperties.SetForegroundBrush(danger));
            }

            if (!owner._marks.TryGetValue(number, out var marks))
            {
                return;
            }

            var dark = owner.ActualThemeVariant == ThemeVariant.Dark;
            if (marks.SourceLength > 0 && owner._sourceColors.TryGetValue(marks.Source, out var index))
            {
                var sourceBrush = DataColors.Brush(index, dark);
                ChangeLinePart(line.Offset, Math.Min(line.EndOffset, line.Offset + marks.SourceLength), element =>
                {
                    element.TextRunProperties.SetForegroundBrush(sourceBrush);
                    element.TextRunProperties.SetTypeface(Bold(element.TextRunProperties.Typeface));
                });
            }

            ColorRuns(line, marks.Runs, dark);
        }

        /// <summary>
        /// The pieces of the escape sequences in one pass over the elements of the line: the runs are in order and never overlap, so each element
        /// is visited once (ChangeLinePart per run would scan the line from its start every time – a line of thousands of colours froze the
        /// window). An element that cannot be split and only partly lies in a run stays as it is, like ChangeLinePart leaves it.
        /// </summary>
        private void ColorRuns(DocumentLine line, IReadOnlyList<AnsiRun> runs, bool dark)
        {
            var elements = CurrentElements;
            var lineStart = line.Offset - CurrentContext.VisualLine.FirstDocumentLine.Offset; // relative to the visual line
            var index = 0;
            foreach (var run in runs)
            {
                var start = lineStart + run.Start;
                var end = lineStart + Math.Min(line.Length, run.Start + run.Length);
                if (start >= end)
                {
                    continue;
                }

                var style = run.Style;
                var brush = style.Color == AnsiText.DefaultColor ? null : AnsiBrush(style.Color, style.Bold, dark);
                while (index < elements.Count && elements[index].RelativeTextOffset + elements[index].DocumentLength <= start)
                {
                    index++;
                }

                for (; index < elements.Count && elements[index].RelativeTextOffset < end; index++)
                {
                    var element = elements[index];
                    if (element.RelativeTextOffset < start)
                    {
                        // the first part stays before the run; the next round takes the second
                        TrySplit(elements, index, start);
                        continue;
                    }

                    if (element.RelativeTextOffset + element.DocumentLength > end && !TrySplit(elements, index, end))
                    {
                        break;
                    }

                    if (brush is not null)
                    {
                        element.TextRunProperties.SetForegroundBrush(brush);
                    }

                    if (style.Bold)
                    {
                        element.TextRunProperties.SetTypeface(Bold(element.TextRunProperties.Typeface));
                    }
                }
            }
        }

        /// <summary>Splits the element at <paramref name="index"/> at a text offset (relative to the visual line) inside it, when it can be split there.</summary>
        private static bool TrySplit(IList<VisualLineElement> elements, int index, int relativeOffset)
        {
            var element = elements[index];
            var column = element.GetVisualColumn(relativeOffset);
            if (!element.CanSplit || column <= element.VisualColumn || column >= element.VisualColumn + element.VisualLength)
            {
                return false;
            }

            element.Split(column, elements, index);
            return true;
        }

        private static Typeface Bold(Typeface typeface) => new(typeface.FontFamily, typeface.Style, FontWeight.Bold, typeface.Stretch);
    }
}
