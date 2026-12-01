using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using MatDesktop;
using ThixDock.Core.Models;

namespace ThixDock.Controls;

/// <summary>
/// A long, growing text to read (the log of a container, the output of a pull, a build or compose, the JSON of an inspect): AvaloniaEdit shows only
/// what is on the screen, so 100 000 lines stay quick. Lines of the error output are red; with <see cref="Follow"/> it stays at the end while
/// lines come in. At most <see cref="MaxLines"/> are kept (the oldest go). Read-only, selectable, Strg+F searches.
/// </summary>
public sealed class LogView : Border
{
    private readonly TextEditor _editor = new()
    {
        IsReadOnly = true,
        ShowLineNumbers = false,
        WordWrap = false,
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        Padding = new Thickness(10, 8),
    };

    private readonly HashSet<int> _errorLines = [];
    private readonly ErrorColorizer _colorizer;
    private int _lines;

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
        _colorizer = new ErrorColorizer(this);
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

    public string Text => _editor.Text;

    public int LineCount => _lines;

    /// <summary>Whether line <paramref name="number"/> (from 1) of the document is coloured as error output (tests).</summary>
    internal bool IsErrorLine(int number) => _errorLines.Contains(number);

    public void Clear()
    {
        _editor.Document.Text = "";
        _errorLines.Clear();
        _lines = 0;
    }

    /// <summary>Shows a whole text (an inspect, a finished output).</summary>
    public void SetText(string text)
    {
        Clear();
        _editor.Document.Text = text;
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
            foreach (var part in Parts(line.Text))
            {
                if (!first)
                {
                    text.Append('\n');
                }

                first = false;
                if (line.IsError)
                {
                    _errorLines.Add(_lines + 1);
                }

                if (ShowTimes && line.Time is { } time)
                {
                    text.Append(time.ToLocalTime().ToString("dd.MM. HH:mm:ss  "));
                }

                text.Append(part);
                _lines++;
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
    /// </summary>
    internal static IEnumerable<string> Parts(string text)
    {
        foreach (var piece in text.Split('\n'))
        {
            var line = piece.TrimEnd('\r');
            var carriageReturn = line.LastIndexOf('\r');
            if (carriageReturn >= 0)
            {
                line = line[(carriageReturn + 1)..];
            }

            yield return line.Replace("\t", "    ", StringComparison.Ordinal);
        }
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
        var shifted = _errorLines.Where(line => line > drop).Select(line => line - drop).ToList();
        _errorLines.Clear();
        _errorLines.UnionWith(shifted);
        _lines = MaxLines;
    }

    /// <summary>Colours the lines of the error output in the danger colour of the theme.</summary>
    private sealed class ErrorColorizer(LogView owner) : DocumentColorizingTransformer
    {
        protected override void ColorizeLine(DocumentLine line)
        {
            if (!owner._errorLines.Contains(line.LineNumber) || line.Length == 0)
            {
                return;
            }

            var brush = owner.TryFindResource("Mat.DangerText", owner.ActualThemeVariant, out var value) && value is IBrush found ? found : null;
            if (brush is not null)
            {
                ChangeLinePart(line.Offset, line.EndOffset, element => element.TextRunProperties.SetForegroundBrush(brush));
            }
        }
    }
}
