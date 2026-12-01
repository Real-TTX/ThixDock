using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using MatDesktop;

namespace ThixDock.Controls;

/// <summary>
/// A live line of the last minute (CPU, memory, network of a container): the newest value at the right, a soft area under the line, the scale at
/// the left (0 and the top), the latest value written in the corner. The colour is one of the data palette (<see cref="DataColors"/>); the label
/// says what it is, so the colour never stands alone.
/// </summary>
public sealed class LineChart : Control
{
    private readonly List<double> _values = [];

    public LineChart()
    {
        Height = 120;
        ClipToBounds = true;
    }

    /// <summary>How many values the line keeps (one per second: a minute).</summary>
    public int Capacity { get; set; } = 60;

    /// <summary>The palette index of the line.</summary>
    public int ColorIndex { get; set; }

    /// <summary>The top of the scale at least (100 for percent); it grows with the values.</summary>
    public double Minimum { get; set; } = 1;

    /// <summary>How a value is written ("12,5 %", "312 MB").</summary>
    public Func<double, string> Format { get; set; } = value => value.ToString("0.#");

    public string Label { get; set; } = "";

    public IReadOnlyList<double> Values => _values;

    public void Add(double value)
    {
        _values.Add(Math.Max(0, value));
        if (_values.Count > Capacity)
        {
            _values.RemoveAt(0);
        }

        AutomationProperties.SetName(this, $"{Label}: {Format(value)}");
        InvalidateVisual();
    }

    public void Clear()
    {
        _values.Clear();
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        var muted = ChartPaint.Brush(this, "Mat.TextMuted");
        var line = ChartPaint.Brush(this, "Mat.Border") ?? muted;
        var top = Math.Max(Minimum, _values.Count > 0 ? _values.Max() * 1.15 : Minimum);
        const double left = 4;
        const double topMargin = 22;
        var plot = new Rect(left, topMargin, Math.Max(1, bounds.Width - left - 4), Math.Max(1, bounds.Height - topMargin - 4));

        if (line is not null)
        {
            context.DrawLine(new Pen(line, 1), plot.BottomLeft, plot.BottomRight);
            context.DrawLine(new Pen(line, 1, new DashStyle([3, 3], 0)), plot.TopLeft, plot.TopRight);
        }

        var scale = ChartPaint.Text(this, Format(top), MatTokens.Type.FsXs, muted);
        context.DrawText(scale, new Point(plot.Right - scale.Width, plot.Top - scale.Height - 2));
        var label = ChartPaint.Text(this, Label + (_values.Count > 0 ? "  " + Format(_values[^1]) : ""), MatTokens.Type.FsSm, ChartPaint.Brush(this, "Mat.Text"), FontWeight.SemiBold);
        context.DrawText(label, new Point(plot.Left, 0));

        if (_values.Count < 2)
        {
            return;
        }

        var step = plot.Width / (Capacity - 1);
        var start = plot.Right - (_values.Count - 1) * step;
        var points = _values.Select((value, index) => new Point(start + index * step, plot.Bottom - value / top * plot.Height)).ToList();
        var area = new StreamGeometry();
        using (var geometry = area.Open())
        {
            geometry.BeginFigure(new Point(points[0].X, plot.Bottom), true);
            foreach (var point in points)
            {
                geometry.LineTo(point);
            }

            geometry.LineTo(new Point(points[^1].X, plot.Bottom));
            geometry.EndFigure(true);
        }

        context.DrawGeometry(DataColors.Soft(ColorIndex), null, area);
        var stroke = new StreamGeometry();
        using (var geometry = stroke.Open())
        {
            geometry.BeginFigure(points[0], false);
            foreach (var point in points.Skip(1))
            {
                geometry.LineTo(point);
            }

            geometry.EndFigure(false);
        }

        context.DrawGeometry(null, new Pen(DataColors.Brush(ColorIndex), 2, lineJoin: PenLineJoin.Round), stroke);
    }
}
