using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Rendering;
using MatDesktop;

namespace ThixDock.Controls;

/// <summary>A part of a <see cref="SegmentedBar"/>: its name, its amount, the amount as the legend writes it and the tooltip.</summary>
public sealed record BarSegment(string Name, double Value, string ValueText, string Tip);

/// <summary>
/// One whole split into ordered parts (the scenes by status: Idee … Fertig) as the tall segmented bar of the data-viz method, with its
/// legend under it. Each part is its own block (4 px corners, a 2 px gap, width in proportion; a part at zero draws nothing) in a step of
/// an ordinal ramp of one hue (<see cref="ChartPaint.OrdinalStep"/>: the first part lightest), its name and share printed inside where they
/// fit, else its share, else nothing. The legend names every part in the order of the bar with its amount, so a colour never stands alone.
/// Every block has its tooltip, under the pointer and with the keyboard (focus, then ← →).
/// </summary>
public sealed class SegmentedBar : StackPanel
{
    private readonly Strip _strip;
    private readonly WrapPanel _legend = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
    private readonly List<Border> _swatches = [];
    private IReadOnlyList<BarSegment> _segments = [];

    public SegmentedBar()
    {
        _strip = new Strip(this);
        Children.Add(_strip);
        Children.Add(_legend);
        ActualThemeVariantChanged += (_, _) => Paint();
    }

    /// <summary>The palette index of the hue of the ramp (<see cref="DataColors"/>).</summary>
    public int ColorIndex { get; set; }

    /// <summary>The parts, in their order.</summary>
    public IReadOnlyList<BarSegment> Segments
    {
        get => _segments;
        set
        {
            _segments = value ?? [];
            _strip.Reset();
            BuildLegend();
        }
    }

    /// <summary>The part whose tooltip shows, or null.</summary>
    public int? HighlightedIndex => _strip.HighlightedIndex;

    /// <summary>The fill of a part in the mode shown now.</summary>
    internal IBrush FillOf(int index) => ChartPaint.OrdinalStep(this, ColorIndex, index, _segments.Count);

    private void BuildLegend()
    {
        _legend.Children.Clear();
        _swatches.Clear();
        foreach (var segment in _segments)
        {
            var swatch = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center };
            _swatches.Add(swatch);
            var item = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Margin = new Thickness(0, 0, 18, 6),
                Children =
                {
                    swatch,
                    new TextBlock { Text = segment.Name, VerticalAlignment = VerticalAlignment.Center, FontSize = MatTokens.Type.FsSm }.Use(TextBlock.ForegroundProperty, "Mat.Text"),
                    new TextBlock { Text = segment.ValueText, VerticalAlignment = VerticalAlignment.Center }.Themed("MatText.Muted"),
                },
            };
            AutomationProperties.SetName(item, segment.Tip);
            ToolTip.SetTip(item, segment.Tip);
            _legend.Children.Add(item);
        }

        Paint();
    }

    private void Paint()
    {
        for (var index = 0; index < _swatches.Count; index++)
        {
            _swatches[index].Background = FillOf(index);
        }

        _strip.InvalidateVisual();
    }

    /// <summary>The bar itself (drawn).</summary>
    private sealed class Strip : Control, ICustomHitTest
    {
        private const double Gap = 2;
        private readonly SegmentedBar _owner;
        private bool _keyboardFocus;

        public Strip(SegmentedBar owner)
        {
            _owner = owner;
            Focusable = true;
            FocusAdorner = null;
            Height = 28;
            ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        }

        public int? HighlightedIndex { get; private set; }

        private IReadOnlyList<BarSegment> Segments => _owner._segments;

        public void Reset()
        {
            HighlightedIndex = null;
            ToolTip.SetTip(this, null);
            AutomationProperties.SetName(this, string.Join(", ", Segments.Select(segment => segment.Tip)));
            InvalidateVisual();
        }

        public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            var blocks = Blocks();
            if (blocks.Count == 0)
            {
                context.DrawRectangle(ChartPaint.Brush(this, "Mat.Surface3"), null, new Rect(Bounds.Size), 4, 4);
                return;
            }

            var total = Segments.Sum(segment => segment.Value);
            foreach (var (index, rect) in blocks)
            {
                var segment = Segments[index];
                var fill = _owner.FillOf(index);
                context.DrawGeometry(fill, null, ChartPaint.BarGeometry(rect, 4, DataEnd.All));
                var share = $"{Math.Round(100 * segment.Value / total):0} %";
                if (Fitting(rect, ChartPaint.LabelOn(fill), $"{segment.Name} {share}", share) is { } label)
                {
                    context.DrawText(label, new Point(rect.Left + 8, rect.Top + (rect.Height - label.Height) / 2));
                }

                if (index == HighlightedIndex)
                {
                    context.DrawRectangle(null, new Pen(ChartPaint.Brush(this, "Mat.Text"), 2), rect.Deflate(1), 4, 4);
                }
            }

            if (_keyboardFocus && IsFocused)
            {
                context.DrawRectangle(null, new Pen(ChartPaint.Brush(this, "Mat.FocusRing"), 2), new Rect(Bounds.Size).Inflate(2), 6, 6);
            }
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var x = e.GetPosition(this).X;
            Highlight(Blocks().Where(block => x >= block.Rect.Left - Gap && x <= block.Rect.Right + Gap).Select(block => (int?)block.Index).FirstOrDefault());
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
                Highlight(HighlightedIndex ?? Blocks().Select(block => (int?)block.Index).FirstOrDefault());
                ToolTip.SetIsOpen(this, HighlightedIndex is not null);
            }

            InvalidateVisual();
        }

        protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs e)
        {
            base.OnLostFocus(e);
            _keyboardFocus = false;
            ToolTip.SetIsOpen(this, false);
            Highlight(null);
            InvalidateVisual();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            var shown = Blocks().Select(block => block.Index).ToList();
            if (shown.Count == 0 || e.Key is not (Key.Left or Key.Right))
            {
                return;
            }

            e.Handled = true;
            _keyboardFocus = true;
            var position = HighlightedIndex is { } current ? shown.IndexOf(current) : -1;
            position = Math.Clamp(position + (e.Key == Key.Left ? -1 : 1), 0, shown.Count - 1);
            Highlight(shown[position]);
            ToolTip.SetIsOpen(this, true);
        }

        private void Highlight(int? index)
        {
            if (index == HighlightedIndex)
            {
                return;
            }

            HighlightedIndex = index;
            ToolTip.SetTip(this, index is { } part ? Segments[part].Tip : null);
            AutomationProperties.SetHelpText(this, index is { } chosen ? Segments[chosen].Tip : null);
            InvalidateVisual();
        }

        /// <summary>The blocks of the parts that are not zero, left to right, a gap between them.</summary>
        private List<(int Index, Rect Rect)> Blocks()
        {
            var shown = Segments.Select((segment, index) => (segment, index)).Where(part => part.segment.Value > 0).ToList();
            var total = shown.Sum(part => part.segment.Value);
            var blocks = new List<(int, Rect)>();
            if (shown.Count == 0 || total <= 0)
            {
                return blocks;
            }

            var width = Math.Max(0, Bounds.Width - Gap * (shown.Count - 1));
            var x = 0.0;
            foreach (var (segment, index) in shown)
            {
                var blockWidth = width * segment.Value / total;
                blocks.Add((index, new Rect(x, 0, Math.Max(1, blockWidth), Bounds.Height)));
                x += blockWidth + Gap;
            }

            return blocks;
        }

        /// <summary>The longest of the labels that fits into the block with room on both sides, or null.</summary>
        private FormattedText? Fitting(Rect block, IBrush brush, params string[] candidates)
        {
            foreach (var candidate in candidates)
            {
                var text = ChartPaint.Text(this, candidate, MatTokens.Type.FsXs, brush, FontWeight.SemiBold);
                if (text.Width + 16 <= block.Width)
                {
                    return text;
                }
            }

            return null;
        }
    }
}
