using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using MatDesktop;

namespace ThixDock.Controls;

/// <summary>A bar of a <see cref="BarChart"/>: its value, the label under it (empty: none) and its tooltip (the value first, then the details).</summary>
public sealed record ChartBar(double Value, string AxisLabel, string TipValue, string TipDetail);

/// <summary>
/// A column chart of one series (words per day, …), drawn after the data-viz method: thin bars (at most 24 px) with a rounded data end that
/// stand square on one baseline, negative values below it in the second colour, hairline grid lines with clean numbers, an optional dashed
/// reference line with its label (a daily goal), sparse labels under the bars, the highest and the last value written at their tips.
/// Every bar has its tooltip – under the pointer and with the keyboard (focus, then ← → Pos1 Ende). The colours are the data palette
/// (<see cref="DataColors"/>) and MatDesktop's theme, read again when the theme changes. One instance per place; nothing is static.
/// </summary>
public sealed class BarChart : Control, ICustomHitTest
{
    private const double FontSize = MatTokens.Type.FsXs;
    private const double MaxBarWidth = 24;
    private const double BarRadius = 4;
    private const double TopRoom = 22;
    private const double AxisBand = 24;

    private IReadOnlyList<ChartBar> _bars = [];
    private double? _referenceValue;
    private string? _referenceLabel;
    private bool _keyboardFocus;
    private string? _summary;

    public BarChart()
    {
        Focusable = true;
        FocusAdorner = null;
        MinHeight = 160;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>The bars from left to right.</summary>
    public IReadOnlyList<ChartBar> Bars
    {
        get => _bars;
        set
        {
            _bars = value ?? [];
            if (HighlightedIndex is { } index && index >= _bars.Count)
            {
                HighlightedIndex = null;
            }

            InvalidateVisual();
        }
    }

    /// <summary>A value marked by a dashed line across the chart (null: none).</summary>
    public double? ReferenceValue
    {
        get => _referenceValue;
        set
        {
            _referenceValue = value;
            InvalidateVisual();
        }
    }

    /// <summary>The words at the reference line ("Tagesziel 600").</summary>
    public string? ReferenceLabel
    {
        get => _referenceLabel;
        set
        {
            _referenceLabel = value;
            InvalidateVisual();
        }
    }

    /// <summary>The palette index of positive bars (<see cref="DataColors"/>).</summary>
    public int PositiveColor { get; set; }

    /// <summary>The palette index of negative bars.</summary>
    public int NegativeColor { get; set; } = 7;

    /// <summary>The bar whose tooltip shows (under the pointer or chosen with the keyboard), or null.</summary>
    public int? HighlightedIndex { get; private set; }

    /// <summary>What the chart shows in one sentence (the help text for a screen reader while no bar is chosen).</summary>
    public string? Summary
    {
        get => _summary;
        set
        {
            _summary = value;
            if (HighlightedIndex is null)
            {
                AutomationProperties.SetHelpText(this, value);
            }
        }
    }

    /// <summary>Shows the tooltip of a bar (null hides it).</summary>
    public void Highlight(int? index)
    {
        var next = index is { } value && _bars.Count > 0 ? Math.Clamp(value, 0, _bars.Count - 1) : (int?)null;
        if (next == HighlightedIndex)
        {
            return;
        }

        HighlightedIndex = next;
        AutomationProperties.SetHelpText(this, next is { } bar ? $"{_bars[bar].TipValue}, {_bars[bar].TipDetail.Replace('\n', ' ')}" : Summary);
        InvalidateVisual();
    }

    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_bars.Count == 0 || Bounds.Width < 40 || Bounds.Height < 60)
        {
            return;
        }

        var layout = LayoutChart();
        var dark = ChartPaint.IsDark(this);
        var muted = ChartPaint.Brush(this, "Mat.TextMuted");
        var text = ChartPaint.Brush(this, "Mat.Text");
        var surface = ChartPaint.Brush(this, "Mat.Surface");
        var plot = layout.Plot;

        if (HighlightedIndex is { } highlighted)
        {
            context.DrawRectangle(ChartPaint.Brush(this, "Mat.Surface3"), null, new Rect(plot.Left + highlighted * layout.Slot, plot.Top, layout.Slot, plot.Height), 3, 3);
        }

        // the grid: hairlines at clean numbers, the zero line a step stronger
        var grid = new Pen(ChartPaint.Brush(this, "Mat.Border"), 1);
        var baseline = new Pen(ChartPaint.Brush(this, "Mat.BorderStrong"), 1);
        foreach (var tick in layout.Ticks)
        {
            var y = Snap(layout.Y(tick));
            context.DrawLine(tick == 0 ? baseline : grid, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = ChartPaint.Text(this, ChartPaint.Number(tick), FontSize, muted);
            context.DrawText(label, new Point(plot.Left - 8 - label.Width, y - label.Height / 2));
        }

        // the bars: square on the baseline, rounded at their value
        var zero = layout.Y(0);
        for (var index = 0; index < _bars.Count; index++)
        {
            var value = _bars[index].Value;
            if (value == 0)
            {
                continue;
            }

            var x = plot.Left + index * layout.Slot + (layout.Slot - layout.BarWidth) / 2;
            var top = layout.Y(value);
            var rect = value > 0 ? new Rect(x, top, layout.BarWidth, Math.Max(1, zero - top)) : new Rect(x, zero, layout.BarWidth, Math.Max(1, top - zero));
            var fill = DataColors.Brush(value > 0 ? PositiveColor : NegativeColor, dark);
            context.DrawGeometry(fill, null, ChartPaint.BarGeometry(rect, BarRadius, value > 0 ? DataEnd.Top : DataEnd.Bottom));
        }

        // the reference line (a goal) with its label at the right end, above the line
        var referenceBox = default(Rect);
        if (_referenceValue is { } reference)
        {
            var y = Snap(layout.Y(reference));
            var dashed = new Pen(muted, 1.5, new DashStyle([4, 3], 0));
            context.DrawLine(dashed, new Point(plot.Left, y), new Point(plot.Right, y));
            if (!string.IsNullOrEmpty(_referenceLabel))
            {
                var label = ChartPaint.Text(this, _referenceLabel, FontSize, muted, FontWeight.SemiBold);
                referenceBox = new Rect(plot.Right - label.Width - 8, y - label.Height - 4, label.Width + 8, label.Height + 2);
                context.DrawRectangle(surface, null, referenceBox, 3, 3);
                context.DrawText(label, new Point(referenceBox.Left + 4, referenceBox.Top + 1));
            }
        }

        // direct labels, sparingly: the highest value and the last one
        var labelled = new List<int>();
        var highest = Enumerable.Range(0, _bars.Count).MaxBy(index => _bars[index].Value);
        if (_bars[highest].Value > 0)
        {
            labelled.Add(highest);
        }

        if (_bars[^1].Value != 0 && !labelled.Contains(_bars.Count - 1))
        {
            labelled.Add(_bars.Count - 1);
        }

        foreach (var index in labelled)
        {
            var value = _bars[index].Value;
            var label = ChartPaint.Text(this, ChartPaint.Number(value), FontSize, text, FontWeight.SemiBold);
            var center = plot.Left + (index + 0.5) * layout.Slot;
            var y = value > 0 ? layout.Y(value) - label.Height - 2 : layout.Y(value) + 2;
            var box = new Rect(Math.Clamp(center - label.Width / 2, 0, Bounds.Width - label.Width), y, label.Width, label.Height);
            if (!box.Intersects(referenceBox) && box.Top >= 0 && box.Bottom <= plot.Bottom + 1)
            {
                context.DrawText(label, box.TopLeft);
            }
        }

        // the labels under the bars, as many as fit
        var lastRight = double.NegativeInfinity;
        for (var index = 0; index < _bars.Count; index++)
        {
            if (string.IsNullOrEmpty(_bars[index].AxisLabel))
            {
                continue;
            }

            var label = ChartPaint.Text(this, _bars[index].AxisLabel, FontSize, muted);
            var left = Math.Clamp(plot.Left + (index + 0.5) * layout.Slot - label.Width / 2, 0, Bounds.Width - label.Width);
            if (left < lastRight + 8)
            {
                continue;
            }

            context.DrawText(label, new Point(left, plot.Bottom + 6));
            lastRight = left + label.Width;
        }

        if (HighlightedIndex is { } tipIndex)
        {
            DrawTip(context, layout, tipIndex, text, muted, surface);
        }

        if (_keyboardFocus && IsFocused)
        {
            context.DrawRectangle(null, new Pen(ChartPaint.Brush(this, "Mat.FocusRing"), 2), new Rect(Bounds.Size).Deflate(1), 6, 6);
        }
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 480 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 220 : Math.Min(220, availableSize.Height));

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_bars.Count == 0)
        {
            return;
        }

        var layout = LayoutChart();
        var x = e.GetPosition(this).X;
        Highlight(x < layout.Plot.Left || x > layout.Plot.Right ? null : (int)((x - layout.Plot.Left) / layout.Slot));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (!_keyboardFocus)
        {
            Highlight(null);
        }
    }

    protected override void OnGotFocus(GotFocusEventArgs e)
    {
        base.OnGotFocus(e);
        _keyboardFocus = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional;
        if (_keyboardFocus)
        {
            Highlight(HighlightedIndex ?? _bars.Count - 1);
        }

        InvalidateVisual();
    }

    protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        _keyboardFocus = false;
        Highlight(null);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_bars.Count == 0)
        {
            return;
        }

        int? next = e.Key switch
        {
            Key.Left => (HighlightedIndex ?? _bars.Count) - 1,
            Key.Right => (HighlightedIndex ?? -1) + 1,
            Key.Home => 0,
            Key.End => _bars.Count - 1,
            _ => null,
        };
        if (next is { } index)
        {
            e.Handled = true;
            _keyboardFocus = true;
            Highlight(index);
        }
    }

    /// <summary>The tooltip of a bar: the value strong, the details muted, beside the bar (left of it near the right edge).</summary>
    private void DrawTip(DrawingContext context, ChartLayout layout, int index, IBrush? text, IBrush? muted, IBrush? surface)
    {
        var bar = _bars[index];
        var lines = new List<FormattedText> { ChartPaint.Text(this, bar.TipValue, MatTokens.Type.FsSm, text, FontWeight.SemiBold) };
        lines.AddRange(bar.TipDetail.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => ChartPaint.Text(this, line, FontSize, muted)));
        var width = lines.Max(line => line.Width) + 20;
        var height = lines.Sum(line => line.Height) + 2 * (lines.Count - 1) + 14;
        var slotLeft = layout.Plot.Left + index * layout.Slot;
        var left = slotLeft + layout.Slot + 6;
        if (left + width > Bounds.Width)
        {
            left = slotLeft - 6 - width;
        }

        var anchor = layout.Y(Math.Max(0, bar.Value));
        var top = Math.Clamp(anchor - height / 2, 0, Math.Max(0, Bounds.Height - height));
        var box = new Rect(Math.Max(0, left), top, width, height);
        context.DrawRectangle(surface, new Pen(ChartPaint.Brush(this, "Mat.BorderStrong"), 1), box, 6, 6);
        var y = box.Top + 7;
        foreach (var line in lines)
        {
            context.DrawText(line, new Point(box.Left + 10, y));
            y += line.Height + 2;
        }
    }

    /// <summary>Where everything goes: the scale with its clean ticks, the plot and the width of a bar.</summary>
    private ChartLayout LayoutChart()
    {
        var low = Math.Min(0, _bars.Min(bar => bar.Value));
        var high = Math.Max(0, _bars.Max(bar => bar.Value));
        if (_referenceValue is { } reference)
        {
            low = Math.Min(low, reference);
            high = Math.Max(high, reference);
        }

        if (high - low <= 0)
        {
            high = low + 100;
        }

        var step = NiceStep((high - low) / 4);
        var min = Math.Floor(low / step) * step;
        var max = Math.Ceiling(high / step) * step;
        var ticks = new List<double>();
        for (var tick = min; tick <= max + step / 2; tick += step)
        {
            ticks.Add(Math.Round(tick, 6));
        }

        var gutter = ticks.Max(tick => ChartPaint.Text(this, ChartPaint.Number(tick), FontSize, null).Width) + 12;
        var plot = new Rect(gutter, TopRoom, Math.Max(10, Bounds.Width - gutter - 4), Math.Max(10, Bounds.Height - TopRoom - AxisBand));
        var slot = plot.Width / _bars.Count;
        var barWidth = Math.Max(1, Math.Min(MaxBarWidth, Math.Min(slot * 0.72, slot - 2)));
        return new ChartLayout(plot, slot, barWidth, min, max, ticks);
    }

    /// <summary>1, 2, 2.5 or 5 times a power of ten, at least 1 (the values are counts).</summary>
    private static double NiceStep(double rough)
    {
        if (rough <= 1)
        {
            return 1;
        }

        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        var residual = rough / magnitude;
        var nice = residual <= 1 ? 1 : residual <= 2 ? 2 : residual <= 2.5 ? 2.5 : residual <= 5 ? 5 : 10;
        return Math.Max(1, nice * magnitude);
    }

    private static double Snap(double y) => Math.Round(y) + 0.5;

    private sealed record ChartLayout(Rect Plot, double Slot, double BarWidth, double Min, double Max, IReadOnlyList<double> Ticks)
    {
        public double Y(double value) => Plot.Bottom - (value - Min) / (Max - Min) * Plot.Height;
    }
}
