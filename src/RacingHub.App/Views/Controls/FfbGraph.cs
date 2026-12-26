using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace RacingHub.App.Views.Controls;

/// <summary>One telemetry sample for <see cref="FfbGraph"/> (torque percent, −100..+100).</summary>
public readonly record struct FfbSample(DateTimeOffset Timestamp, double TorquePercent);

/// <summary>
/// FFB graph: ±100% over a rolling 20 second window, peaks preserved per pixel
/// column. E1 visual styling: single accent curve (2 DIP) with soft static area
/// fill, muted grid and a distinct zero line. History, sample intake and
/// redraw behaviour are unchanged; redrawn from a ring-buffer snapshot.
/// </summary>
public sealed class FfbGraph : FrameworkElement
{
    public static readonly DependencyProperty SamplesProperty =
        DependencyProperty.Register(
            nameof(Samples), typeof(IReadOnlyList<FfbSample>), typeof(FfbGraph),
            new PropertyMetadata(null, OnSamplesChanged));

    public static readonly DependencyProperty LabelFontSizeProperty =
        DependencyProperty.Register(
            nameof(LabelFontSize), typeof(double), typeof(FfbGraph),
            new PropertyMetadata(15.0, OnLabelFontSizeChanged));

    // E10 review B-1: a font-size change must only invalidate the visual; it must
    // NOT go through the sample-append path (which would read it as a null chunk
    // and wipe the rolling history on every vertical resize).
    private static void OnLabelFontSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((FfbGraph)d).InvalidateVisual();

    public FfbGraph()
    {
        MinHeight = 80;
    }

    public IReadOnlyList<FfbSample>? Samples
    {
        get => (IReadOnlyList<FfbSample>?)GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public double LabelFontSize
    {
        get => (double)GetValue(LabelFontSizeProperty);
        set => SetValue(LabelFontSizeProperty, value);
    }

    // E10 П-2: the view model hands this graph only the samples received since the
    // previous tick (small chunks); the rolling 20 s history lives here, pruned on
    // append. Setting Samples to null clears the history (no telemetry).
    private readonly Queue<FfbSample> _history = [];
    private DateTimeOffset _historyNewest = DateTimeOffset.MinValue;

    private static void OnSamplesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var graph = (FfbGraph)d;
        graph.AppendSamples(e.NewValue as IReadOnlyList<FfbSample>);
        graph.InvalidateVisual();
    }

    private void AppendSamples(IReadOnlyList<FfbSample>? chunk)
    {
        if (chunk is null)
        {
            _history.Clear();
            _historyNewest = DateTimeOffset.MinValue;
            return;
        }

        foreach (FfbSample sample in chunk)
        {
            _history.Enqueue(sample);
        }

        if (chunk.Count > 0)
        {
            _historyNewest = chunk[^1].Timestamp;
            while (_history.Count > 0 && _historyNewest - _history.Peek().Timestamp > TimeSpan.FromSeconds(20))
            {
                _history.Dequeue();
            }
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo) =>
        InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 80 || h < 40)
        {
            return;
        }

        var graphBrush = (Brush)TryFindResource("GraphBrush")!;
        var gridBrush = (Brush)TryFindResource("GridBrush")!;
        var borderBrush = (Brush)TryFindResource("BorderBrush")!;
        var secondaryBrush = (Brush)TryFindResource("SecondaryTextBrush")!;
        var accentBrush = (Brush)TryFindResource("AccentBrush")!;
        var zeroBrush = TryFindResource("GraphZeroBrush") as Brush ?? borderBrush;
        var fillBrush = TryFindResource("GraphFillBrush") as Brush ?? accentBrush;

        EnsureRenderCache(gridBrush, borderBrush, secondaryBrush, accentBrush, zeroBrush, fillBrush);

        // E3: derive the left margin from the widest percent label instead of
        // reserving a fixed oversized gutter; the plot keeps a small, readable
        // leading/gap and gains the reclaimed width. Drawing algorithm unchanged.
        double maxLabelWidth = 0;
        foreach (FormattedText label in _pctLabels!)
        {
            maxLabelWidth = Math.Max(maxLabelWidth, label.WidthIncludingTrailingWhitespace);
        }

        double left = Math.Max(30, Math.Ceiling(maxLabelWidth) + 6);
        double right = w - 6;
        double top = 4;
        double bottom = h - 24;

        // Plot background only inside the plot area; axis labels sit on the panel background.
        var plotRect = new Rect(left, top, right - left, bottom - top);
        dc.DrawRectangle(graphBrush, null, plotRect);
        double plotW = plotRect.Width;
        double plotH = plotRect.Height;
        if (plotW <= 0 || plotH <= 0)
        {
            return;
        }

        double YFor(double percent) => top + (100 - Math.Clamp(percent, -100, 100)) / 200.0 * plotH;

        Pen gridPen = _gridPen!;
        Pen zeroPen = _zeroPen!;
        foreach (double pct in GridPercents)
        {
            double y = YFor(pct);
            dc.DrawLine(pct == 0 ? zeroPen : gridPen, new Point(left, y), new Point(right, y));
        }

        // Vertical time gridlines every 5 seconds of the 20 s window.
        foreach (double ageSec in TimeAges)
        {
            double x = right - plotW * (ageSec / 20.0);
            dc.DrawLine(gridPen, new Point(x, top), new Point(x, bottom));
        }

        // Percent labels vertically centered exactly on their grid lines (cached texts).
        for (int i = 0; i < LabelPercents.Length; i++)
        {
            FormattedText formatted = _pctLabels![i];
            dc.DrawText(formatted, new Point(left - 4, YFor(LabelPercents[i]) - (formatted.Height / 2)));
        }

        // All five time divisions labeled in their own reserved strip below the plot.
        for (int i = 0; i < LabelAges.Length; i++)
        {
            double x = right - plotW * (LabelAges[i] / 20.0);
            dc.DrawText(_timeLabels![i], new Point(x, bottom + 3));
        }

        if (_history.Count == 0)
        {
            return;
        }

        DateTimeOffset newest = _historyNewest;
        const double windowSeconds = 20.0;
        double zeroY = YFor(0);

        int columns = Math.Max(1, (int)Math.Floor(plotW));
        int col = 0;
        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        var ranges = new List<ColumnRange>();
        foreach (FfbSample sample in _history)
        {
            if (col >= columns)
            {
                break;
            }

            double age = (newest - sample.Timestamp).TotalSeconds;
            while (col < columns)
            {
                double colStartSec = windowSeconds - (col + 1) / (double)columns * windowSeconds;
                if (age > colStartSec)
                {
                    break;
                }

                CollectColumn(col, min, max, ranges);
                min = double.PositiveInfinity;
                max = double.NegativeInfinity;
                col++;
            }

            if (col >= columns)
            {
                break;
            }

            double colEndSec = windowSeconds - col / (double)columns * windowSeconds;
            if (age > colEndSec)
            {
                continue;
            }

            double v = Math.Clamp(sample.TorquePercent, -100, 100);
            min = Math.Min(min, v);
            max = Math.Max(max, v);
        }

        if (col < columns)
        {
            CollectColumn(col, min, max, ranges);
        }

        if (ranges.Count == 0)
        {
            return;
        }

        // Blue gradient area fill between the signal and the zero line:
        // strongest next to the curve and fading to transparent at zero.
        // Positive and negative envelopes use the same gradient token (reversed
        // for the lower half); frozen brushes and no blur/glow effects.
        DrawAreaFill(dc, ranges, left, zeroY, YFor);

        // One continuous accent curve over the column envelopes. Vertical
        // segments inside a column preserve peaks exactly as before.
        var line = new StreamGeometry();
        using (StreamGeometryContext ctx = line.Open())
        {
            bool started = false;
            for (int i = 0; i < ranges.Count; i++)
            {
                ColumnRange range = ranges[i];
                double x = left + range.Column + 0.5;
                var high = new Point(x, YFor(range.Hi));
                if (!started)
                {
                    ctx.BeginFigure(high, false, false);
                    started = true;
                }
                else
                {
                    ctx.LineTo(high, true, false);
                }

                if (range.Lo < range.Hi)
                {
                    ctx.LineTo(new Point(x, YFor(range.Lo)), true, false);
                }
            }
        }

        line.Freeze();
        dc.DrawGeometry(null, _accentPen!, line);
    }

    private readonly record struct ColumnRange(int Column, double Lo, double Hi);

    private void DrawAreaFill(
        DrawingContext dc, List<ColumnRange> ranges, double left, double zeroY, Func<double, double> yFor)
    {
        Brush positiveFill = _accentFill!;
        Brush negativeFill = _accentFillNegative!;
        for (int i = 0; i < ranges.Count; i++)
        {
            ColumnRange a = ranges[i];
            if (i + 1 < ranges.Count)
            {
                ColumnRange b = ranges[i + 1];
                int span = b.Column - a.Column;
                if (span <= 0)
                {
                    continue;
                }

                // Fill every pixel column between sample columns with the
                // linearly interpolated envelope, matching the polyline above
                // it (no gaps/stripes, no per-frame geometry allocation).
                for (int column = a.Column; column < b.Column; column++)
                {
                    double t = (column - a.Column) / (double)span;
                    double hi = a.Hi + (b.Hi - a.Hi) * t;
                    double lo = a.Lo + (b.Lo - a.Lo) * t;
                    DrawFillColumn(dc, column, lo, hi, left, zeroY, yFor, positiveFill, negativeFill);
                }
            }
            else
            {
                DrawFillColumn(dc, a.Column, a.Lo, a.Hi, left, zeroY, yFor, positiveFill, negativeFill);
            }
        }
    }

    private static void DrawFillColumn(
        DrawingContext dc, int column, double lo, double hi,
        double left, double zeroY, Func<double, double> yFor,
        Brush positiveFill, Brush negativeFill)
    {
        double x = left + column;
        if (hi > 0)
        {
            double yTop = yFor(hi);
            dc.DrawRectangle(positiveFill, null, new Rect(x, yTop, 1, zeroY - yTop));
        }

        if (lo < 0)
        {
            double yBottom = yFor(lo);
            dc.DrawRectangle(negativeFill, null, new Rect(x, zeroY, 1, yBottom - zeroY));
        }
    }

    private static void CollectColumn(int col, double lo, double hi, List<ColumnRange> ranges)
    {
        if (double.IsInfinity(lo))
        {
            return;
        }

        ranges.Add(new ColumnRange(col, lo, hi));
    }

    // E10 П-2 / E22.2 D22-12: pens/fills/label texts are immutable between
    // renders; cache frozen instances separately so a label font-size change
    // rebuilds only FormattedText labels, never pens/fills/brushes.
    private static readonly double[] GridPercents = [100.0, 50.0, 0.0, -50.0, -100.0];
    private static readonly double[] TimeAges = [5.0, 10.0, 15.0];
    private static readonly int[] LabelPercents = [100, 50, 0, -50, -100];
    private static readonly int[] LabelAges = [20, 15, 10, 5, 0];

    private Pen? _gridPen;
    private Pen? _zeroPen;
    private Pen? _accentPen;
    private Brush? _accentFill;
    private Brush? _accentFillNegative;
    private Brush? _cGrid;
    private Brush? _cBorder;
    private Brush? _cAccent;
    private Brush? _cZero;
    private Brush? _cFill;
    private FormattedText[]? _pctLabels;
    private FormattedText[]? _timeLabels;
    private Brush? _cSecondary;
    private double _cFontSize = double.NaN;
    private double _cDpi = double.NaN;
    private string? _cSecondUnit;

    private void EnsureRenderCache(
        Brush gridBrush, Brush borderBrush, Brush secondaryBrush,
        Brush accentBrush, Brush zeroBrush, Brush fillBrush)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        string secondUnit = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? "с" : "s";
        EnsurePensCache(gridBrush, borderBrush, accentBrush, zeroBrush, fillBrush);
        EnsureLabelCache(secondaryBrush, dpi, secondUnit);
    }

    private void EnsurePensCache(
        Brush gridBrush, Brush borderBrush, Brush accentBrush, Brush zeroBrush, Brush fillBrush)
    {
        if (_gridPen is not null
            && ReferenceEquals(_cGrid, gridBrush)
            && ReferenceEquals(_cBorder, borderBrush)
            && ReferenceEquals(_cAccent, accentBrush)
            && ReferenceEquals(_cZero, zeroBrush)
            && ReferenceEquals(_cFill, fillBrush))
        {
            return;
        }

        _cGrid = gridBrush;
        _cBorder = borderBrush;
        _cAccent = accentBrush;
        _cZero = zeroBrush;
        _cFill = fillBrush;

        _gridPen = Frozen(new Pen(gridBrush, 1));
        _zeroPen = Frozen(new Pen(zeroBrush, 1.2));
        _accentPen = Frozen(new Pen(accentBrush, 2)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        });

        _accentFill = FrozenBrush(fillBrush);
        if (fillBrush is LinearGradientBrush gradient)
        {
            // Positive columns run top(line) -> bottom(zero); negative columns
            // run top(zero) -> bottom(line), so reuse the token with reversed
            // endpoints. The Brush class treats (0,0)-(0,1) as the rect bounds.
            var reversed = gradient.Clone();
            reversed.StartPoint = gradient.EndPoint;
            reversed.EndPoint = gradient.StartPoint;
            _accentFillNegative = FrozenBrush(reversed);
        }
        else
        {
            _accentFillNegative = _accentFill;
        }
    }

    private static Brush FrozenBrush(Brush brush)
    {
        if (brush.IsFrozen)
        {
            return brush;
        }

        Brush clone = brush.Clone();
        clone.Freeze();
        return clone;
    }

    private void EnsureLabelCache(Brush secondaryBrush, double dpi, string secondUnit)
    {
        if (_pctLabels is not null
            && ReferenceEquals(_cSecondary, secondaryBrush)
            && _cFontSize == LabelFontSize
            && _cDpi == dpi
            && _cSecondUnit == secondUnit)
        {
            return;
        }

        _cSecondary = secondaryBrush;
        _cFontSize = LabelFontSize;
        _cDpi = dpi;
        _cSecondUnit = secondUnit;

        var typeface = new Typeface("Segoe UI");
        FormattedText Make(string textValue, TextAlignment alignment) => new(
            textValue,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            LabelFontSize,
            secondaryBrush,
            dpi)
        {
            TextAlignment = alignment,
        };

        _pctLabels =
        [
            Make("100%", TextAlignment.Right),
            Make("50%", TextAlignment.Right),
            Make("0%", TextAlignment.Right),
            Make("-50%", TextAlignment.Right),
            Make("-100%", TextAlignment.Right),
        ];
        _timeLabels =
        [
            Make($"-20{secondUnit}", TextAlignment.Left),
            Make($"-15{secondUnit}", TextAlignment.Center),
            Make($"-10{secondUnit}", TextAlignment.Center),
            Make($"-5{secondUnit}", TextAlignment.Center),
            Make($"0{secondUnit}", TextAlignment.Right),
        ];
    }

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        if (!freezable.IsFrozen)
        {
            freezable.Freeze();
        }

        return freezable;
    }
}
