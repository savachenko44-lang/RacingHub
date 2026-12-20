using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace RacingHub.App.Views.Controls;

/// <summary>One telemetry sample for <see cref="FfbGraph"/> (torque percent, −100..+100).</summary>
public readonly record struct FfbSample(DateTimeOffset Timestamp, double TorquePercent);

/// <summary>
/// FFB graph (mock 01): ±100% over a rolling 20 second window, peaks preserved per
/// pixel column, positive values lime and negative red with translucent fill.
/// Redrawn by the view model at up to ~30-60 FPS from a ring-buffer snapshot;
/// telemetry input itself arrives at device rate on a background thread.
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
        var dangerBrush = (Brush)TryFindResource("DangerBrush")!;

        double left = 44;
        double right = w - 8;
        double top = 4;
        double bottom = h - 24;

        // Plot background only inside the plot area; axis labels sit on the panel background.
        dc.DrawRectangle(graphBrush, null, new Rect(left, top, right - left, bottom - top));
        double plotW = right - left;
        double plotH = bottom - top;
        if (plotW <= 0 || plotH <= 0)
        {
            return;
        }

        double YFor(double percent) => top + (100 - Math.Clamp(percent, -100, 100)) / 200.0 * plotH;

        EnsureRenderCache(gridBrush, borderBrush, secondaryBrush, accentBrush, dangerBrush);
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
        Brush accentFill = _accentFill!;
        Brush dangerFill = _dangerFill!;
        Pen accentPen = _accentPen!;
        Pen dangerPen = _dangerPen!;
        double zeroY = YFor(0);

        int columns = Math.Max(1, (int)Math.Floor(plotW));
        int col = 0;
        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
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

                FlushColumn(dc, col, min, max, left, top, plotH, zeroY, accentFill, dangerFill, accentPen, dangerPen);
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
            FlushColumn(dc, col, min, max, left, top, plotH, zeroY, accentFill, dangerFill, accentPen, dangerPen);
        }
    }

    private static void FlushColumn(
        DrawingContext dc, int col, double lo, double hi,
        double left, double top, double plotH, double zeroY,
        Brush accentFill, Brush dangerFill, Pen accentPen, Pen dangerPen)
    {
        if (double.IsInfinity(lo))
        {
            return;
        }

        double YFor(double percent) => top + (100 - Math.Clamp(percent, -100, 100)) / 200.0 * plotH;
        double x = left + col + 0.5;
        if (hi > 0)
        {
            double yTop = YFor(hi);
            dc.DrawRectangle(accentFill, null, new Rect(x - 0.5, yTop, 1, zeroY - yTop));
            dc.DrawLine(accentPen, new Point(x, yTop), new Point(x, zeroY));
        }

        if (lo < 0)
        {
            double yBot = YFor(lo);
            dc.DrawRectangle(dangerFill, null, new Rect(x - 0.5, zeroY, 1, yBot - zeroY));
            dc.DrawLine(dangerPen, new Point(x, zeroY), new Point(x, yBot));
        }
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
    private Pen? _dangerPen;
    private Brush? _accentFill;
    private Brush? _dangerFill;
    private Brush? _cGrid;
    private Brush? _cBorder;
    private Brush? _cAccent;
    private Brush? _cDanger;
    private FormattedText[]? _pctLabels;
    private FormattedText[]? _timeLabels;
    private Brush? _cSecondary;
    private double _cFontSize = double.NaN;
    private double _cDpi = double.NaN;
    private string? _cSecondUnit;

    private void EnsureRenderCache(Brush gridBrush, Brush borderBrush, Brush secondaryBrush, Brush accentBrush, Brush dangerBrush)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        string secondUnit = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? "с" : "s";
        EnsurePensCache(gridBrush, borderBrush, accentBrush, dangerBrush);
        EnsureLabelCache(secondaryBrush, dpi, secondUnit);
    }

    private void EnsurePensCache(Brush gridBrush, Brush borderBrush, Brush accentBrush, Brush dangerBrush)
    {
        if (_gridPen is not null
            && ReferenceEquals(_cGrid, gridBrush)
            && ReferenceEquals(_cBorder, borderBrush)
            && ReferenceEquals(_cAccent, accentBrush)
            && ReferenceEquals(_cDanger, dangerBrush))
        {
            return;
        }

        _cGrid = gridBrush;
        _cBorder = borderBrush;
        _cAccent = accentBrush;
        _cDanger = dangerBrush;

        _gridPen = Frozen(new Pen(gridBrush, 1));
        _zeroPen = Frozen(new Pen(borderBrush, 1));
        _accentPen = Frozen(new Pen(accentBrush, 1));
        _dangerPen = Frozen(new Pen(dangerBrush, 1));

        var accentFill = (Brush)accentBrush.Clone();
        accentFill.Opacity = 0.35;
        _accentFill = Frozen(accentFill);
        var dangerFill = (Brush)dangerBrush.Clone();
        dangerFill.Opacity = 0.35;
        _dangerFill = Frozen(dangerFill);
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
