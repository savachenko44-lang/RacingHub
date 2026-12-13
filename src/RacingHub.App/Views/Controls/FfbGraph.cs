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
            new PropertyMetadata(15.0, OnSamplesChanged));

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

    private static void OnSamplesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((FfbGraph)d).InvalidateVisual();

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

        var gridPen = new Pen(gridBrush, 1);
        var zeroPen = new Pen(borderBrush, 1);
        foreach (double pct in new[] { 100.0, 50.0, 0.0, -50.0, -100.0 })
        {
            double y = YFor(pct);
            dc.DrawLine(pct == 0 ? zeroPen : gridPen, new Point(left, y), new Point(right, y));
        }

        // Vertical time gridlines every 5 seconds of the 20 s window.
        foreach (double ageSec in new[] { 5.0, 10.0, 15.0 })
        {
            double x = right - plotW * (ageSec / 20.0);
            dc.DrawLine(gridPen, new Point(x, top), new Point(x, bottom));
        }

        string secondUnit = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? "с" : "s";
        // Percent labels vertically centered exactly on their grid lines.
        DrawLabelCentered(dc, "100%", left - 4, YFor(100), secondaryBrush, TextAlignment.Right);
        DrawLabelCentered(dc, "50%", left - 4, YFor(50), secondaryBrush, TextAlignment.Right);
        DrawLabelCentered(dc, "0%", left - 4, YFor(0), secondaryBrush, TextAlignment.Right);
        DrawLabelCentered(dc, "-50%", left - 4, YFor(-50), secondaryBrush, TextAlignment.Right);
        DrawLabelCentered(dc, "-100%", left - 4, YFor(-100), secondaryBrush, TextAlignment.Right);
        // All five time divisions labeled in their own reserved strip below the plot.
        foreach (double ageSec in new[] { 20.0, 15.0, 10.0, 5.0, 0.0 })
        {
            double x = right - plotW * (ageSec / 20.0);
            TextAlignment align = ageSec == 20.0 ? TextAlignment.Left : ageSec == 0.0 ? TextAlignment.Right : TextAlignment.Center;
            string lab = ageSec == 0.0 ? $"0{secondUnit}" : $"-{ageSec:0}{secondUnit}";
            DrawLabel(dc, lab, x, bottom + 3, secondaryBrush, align);
        }

        IReadOnlyList<FfbSample>? samples = Samples;
        if (samples is null || samples.Count == 0)
        {
            return;
        }

        DateTimeOffset newest = samples[^1].Timestamp;
        double windowSeconds = 20.0;

        var accentFill = accentBrush.Clone();
        accentFill.Opacity = 0.35;
        var dangerFill = dangerBrush.Clone();
        dangerFill.Opacity = 0.35;
        var accentPen = new Pen(accentBrush, 1);
        var dangerPen = new Pen(dangerBrush, 1);
        double zeroY = YFor(0);

        int columns = Math.Max(1, (int)Math.Floor(plotW));
        int index = 0;
        for (int col = 0; col < columns; col++)
        {
            double colStartSec = windowSeconds - (col + 1) / (double)columns * windowSeconds;
            double colEndSec = windowSeconds - col / (double)columns * windowSeconds;
            double min = double.PositiveInfinity;
            double max = double.NegativeInfinity;

            while (index < samples.Count)
            {
                double age = (newest - samples[index].Timestamp).TotalSeconds;
                if (age > colEndSec)
                {
                    index++;
                    continue;
                }

                if (age <= colStartSec)
                {
                    break;
                }

                double v = Math.Clamp(samples[index].TorquePercent, -100, 100);
                min = Math.Min(min, v);
                max = Math.Max(max, v);
                index++;
            }

            if (double.IsInfinity(min))
            {
                continue;
            }

            double x = left + col + 0.5;
            if (max > 0)
            {
                double yTop = YFor(max);
                dc.DrawRectangle(accentFill, null, new Rect(x - 0.5, yTop, 1, zeroY - yTop));
                dc.DrawLine(accentPen, new Point(x, yTop), new Point(x, zeroY));
            }

            if (min < 0)
            {
                double yBot = YFor(min);
                dc.DrawRectangle(dangerFill, null, new Rect(x - 0.5, zeroY, 1, yBot - zeroY));
                dc.DrawLine(dangerPen, new Point(x, zeroY), new Point(x, yBot));
            }
        }
    }

    private void DrawLabelCentered(DrawingContext dc, string text, double x, double centerY, Brush brush, TextAlignment alignment)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            LabelFontSize,
            brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            TextAlignment = alignment,
        };
        dc.DrawText(formatted, new Point(x, centerY - (formatted.Height / 2)));
    }

    private void DrawLabel(DrawingContext dc, string text, double x, double y, Brush brush, TextAlignment alignment)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            LabelFontSize,
            brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            TextAlignment = alignment,
        };
        dc.DrawText(formatted, new Point(x, y));
    }
}
