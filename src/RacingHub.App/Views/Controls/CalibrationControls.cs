using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace RacingHub.App.Views.Controls;

internal static class CalibrationDrawing
{
    public static Brush Resource(string key, Color fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    public static FormattedText Text(string text, double size, Brush brush)
        => Text(text, size, brush, FontWeights.Normal);

    public static FormattedText Text(string text, double size, Brush brush, FontWeight weight)
        => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal),
            size, brush, 1.0);
}

/// <summary>Hold countdown ring (original CountdownRing): local 50 ms
/// decrement from the firmware hold remainder, accent arc + seconds.</summary>
public sealed class CountdownRing : FrameworkElement
{
    private readonly DispatcherTimer _anim;
    private int _remainingMs;
    private int _totalMs;
    private bool _active;

    public CountdownRing()
    {
        _anim = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _anim.Tick += (_, _) => Animate();
    }

    public Brush AccentBrush { get; set; } = Brushes.Lime;

    public string UnitText { get; set; } = "сек.";

    public void StartHold(int remaining, int total)
    {
        _remainingMs = Math.Max(0, remaining);
        _totalMs = total > 0 ? total : Math.Max(1, _remainingMs);
        _active = true;
        if (!_anim.IsEnabled) _anim.Start();
        InvalidateVisual();
    }

    public void Reset()
    {
        if (!_active && _remainingMs == 0) return;
        _active = false;
        _remainingMs = 0;
        _anim.Stop();
        InvalidateVisual();
    }

    private void Animate()
    {
        if (!_active || _remainingMs <= 0)
        {
            _anim.Stop();
            return;
        }

        _remainingMs = Math.Max(0, _remainingMs - 50);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double d = Math.Min(ActualWidth, ActualHeight);
        if (d < 16) return;
        double cx = ActualWidth / 2, cy = ActualHeight / 2;
        double thick = 8;
        double r = Math.Max(1, (d - 2 * (thick / 2 + 3)) / 2);
        var trackPen = new Pen(CalibrationDrawing.Resource("BorderBrush", Color.FromRgb(0x2F, 0x34, 0x3C)), thick);
        dc.DrawEllipse(null, trackPen, new Point(cx, cy), r, r);

        if (_active && _totalMs > 0)
        {
            double fraction = Math.Clamp(_remainingMs / (double)_totalMs, 0f, 1f);
            if (fraction > 0)
            {
                double startAngle = -Math.PI / 2;
                double sweep = 2 * Math.PI * fraction;
                var start = new Point(cx + r * Math.Cos(startAngle), cy + r * Math.Sin(startAngle));
                var end = new Point(cx + r * Math.Cos(startAngle + sweep), cy + r * Math.Sin(startAngle + sweep));
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(start, false, false);
                    ctx.ArcTo(end, new Size(r, r), 0, sweep > Math.PI, SweepDirection.Clockwise, true, false);
                }

                geo.Freeze();
                dc.DrawGeometry(null, new Pen(AccentBrush, thick)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                }, geo);
            }

            var textBrush = CalibrationDrawing.Resource("TextBrush", Color.FromRgb(0xF0, 0xF2, 0xF5));
            string caption = (_remainingMs / 1000.0).ToString("0.0", CultureInfo.CurrentCulture);
            var main = CalibrationDrawing.Text(caption, Math.Max(16, d * 0.19), textBrush, FontWeights.Bold);
            var unit = CalibrationDrawing.Text(UnitText, Math.Max(9, d * 0.075), textBrush, FontWeights.Bold);
            double totalW = main.Width + unit.Width + 2;
            dc.DrawText(main, new Point(cx - totalW / 2, cy - main.Height / 2));
            dc.DrawText(unit, new Point(cx - totalW / 2 + main.Width + 2, cy - unit.Height / 2 + d * 0.03));
        }
    }
}

/// <summary>Result check/cross mark (original ResultMark, flattened for Hub).</summary>
public sealed class ResultMarkControl : FrameworkElement
{
    public static readonly DependencyProperty CrossProperty = DependencyProperty.Register(
        nameof(Cross), typeof(bool), typeof(ResultMarkControl),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MarkBrushProperty = DependencyProperty.Register(
        nameof(MarkBrush), typeof(Brush), typeof(ResultMarkControl),
        new FrameworkPropertyMetadata(Brushes.Lime, FrameworkPropertyMetadataOptions.AffectsRender));

    public bool Cross { get => (bool)GetValue(CrossProperty); set => SetValue(CrossProperty, value); }
    public Brush MarkBrush { get => (Brush)GetValue(MarkBrushProperty); set => SetValue(MarkBrushProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double d = Math.Min(ActualWidth, ActualHeight);
        if (d < 16) return;
        double cx = ActualWidth / 2, cy = ActualHeight / 2;
        double r = (d - 8) / 2;
        var pen = new Pen(MarkBrush, Math.Max(2.5, d * 0.06))
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        dc.DrawEllipse(null, pen, new Point(cx, cy), r, r);
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            if (Cross)
            {
                double m = r * 0.56;
                ctx.BeginFigure(new Point(cx - m, cy - m), false, false);
                ctx.LineTo(new Point(cx + m, cy + m), true, false);
                ctx.BeginFigure(new Point(cx + m, cy - m), false, false);
                ctx.LineTo(new Point(cx - m, cy + m), true, false);
            }
            else
            {
                ctx.BeginFigure(new Point(cx - r * 0.52, cy), false, false);
                ctx.LineTo(new Point(cx - r * 0.12, cy + r * 0.4), true, false);
                ctx.LineTo(new Point(cx + r * 0.56, cy - r * 0.44), true, false);
            }
        }

        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }
}

/// <summary>Attempt segments (original AttemptStrip): done=filled check,
/// active=outline (red cross when rejected), pending=dark outline.</summary>
public sealed class AttemptStripControl : FrameworkElement
{
    private int _total = 1;
    private int _completed;
    private int _activeIndex = -1;
    private bool _rejected;

    public Brush AccentBrush { get; set; } = Brushes.Lime;

    public void Set(int total, int completed, int activeIndex, bool rejected)
    {
        total = Math.Max(1, total);
        completed = Math.Clamp(completed, 0, total);
        if (_total == total && _completed == completed && _activeIndex == activeIndex && _rejected == rejected) return;
        _total = total;
        _completed = completed;
        _activeIndex = activeIndex;
        _rejected = rejected;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualWidth < 8 || ActualHeight < 8) return;
        double diameter = Math.Min(ActualHeight - 4, Math.Max(8, (ActualWidth - (_total - 1) * 8) / _total));
        if (diameter < 6) diameter = Math.Max(6, ActualHeight - 4);
        double spacing = _total > 1 ? Math.Max(diameter, (ActualWidth - diameter) / (_total - 1)) : 0;
        double y = ActualHeight / 2;
        var borderBrush = CalibrationDrawing.Resource("BorderBrush", Color.FromRgb(0x2F, 0x34, 0x3C));
        var successBrush = CalibrationDrawing.Resource("SuccessBrush", Color.FromRgb(0x35, 0xD0, 0x7F));
        var dangerBrush = CalibrationDrawing.Resource("DangerBrush", Color.FromRgb(0xFF, 0x6B, 0x7A));

        for (int i = 0; i < _total; i++)
        {
            var center = new Point(diameter / 2 + i * spacing, y);
            bool done = i < _completed;
            bool activeDot = i == _activeIndex && !done;
            if (done)
            {
                dc.DrawEllipse(successBrush, null, center, diameter / 2, diameter / 2);
                var checkPen = new Pen(CalibrationDrawing.Resource("BackgroundBrush", Color.FromRgb(0x08, 0x13, 0x21)), 2)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round,
                };
                var geo = new StreamGeometry();
                using var ctx = geo.Open();
                double r = diameter / 2;
                ctx.BeginFigure(new Point(center.X - r * 0.48, center.Y), false, false);
                ctx.LineTo(new Point(center.X - r * 0.12, center.Y + r * 0.36), true, false);
                ctx.LineTo(new Point(center.X + r * 0.52, center.Y - r * 0.36), true, false);
                geo.Freeze();
                dc.DrawGeometry(null, checkPen, geo);
            }
            else if (activeDot)
            {
                var pen = new Pen(_rejected ? dangerBrush : AccentBrush, 2.5);
                dc.DrawEllipse(null, pen, center, diameter / 2, diameter / 2);
                if (_rejected)
                {
                    double m = diameter * 0.17;
                    var xPen = new Pen(dangerBrush, 2)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                    };
                    dc.DrawLine(xPen, new Point(center.X - m, center.Y - m), new Point(center.X + m, center.Y + m));
                    dc.DrawLine(xPen, new Point(center.X + m, center.Y - m), new Point(center.X - m, center.Y + m));
                }
            }
            else
            {
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(38, 0x2F, 0x34, 0x3C)),
                    new Pen(borderBrush, 1.5), center, diameter / 2, diameter / 2);
            }
        }
    }
}

/// <summary>Thin horizontal level bar (original CalBar).</summary>
public sealed class CalBarControl : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(int), typeof(CalBarControl),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush), typeof(Brush), typeof(CalBarControl),
        new FrameworkPropertyMetadata(Brushes.Lime, FrameworkPropertyMetadataOptions.AffectsRender));

    public int Value { get => (int)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public Brush FillBrush { get => (Brush)GetValue(FillBrushProperty); set => SetValue(FillBrushProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth, h = Math.Min(ActualHeight - 2, 14);
        if (w < 4 || h < 2) return;
        double y = (ActualHeight - h) / 2;
        var track = CalibrationDrawing.Resource("GridBrush", Color.FromRgb(0x1B, 0x1E, 0x24));
        dc.DrawRoundedRectangle(track, null, new Rect(0, y, w, h), h / 2, h / 2);
        int v = Math.Clamp(Value, 0, 100);
        if (v > 0)
        {
            double fw = (w - 2) * v / 100.0;
            dc.DrawRoundedRectangle(FillBrush, null, new Rect(1, y + 1, Math.Max(2, fw), h - 2), (h - 2) / 2, (h - 2) / 2);
        }
    }
}

/// <summary>Flat pedal illustration for calibration Prepare (mock artwork,
/// no gradients per Hub design system).</summary>
public sealed class PedalArtControl : FrameworkElement
{
    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush), typeof(Brush), typeof(PedalArtControl),
        new FrameworkPropertyMetadata(Brushes.Lime, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush AccentBrush { get => (Brush)GetValue(AccentBrushProperty); set => SetValue(AccentBrushProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double unit = Math.Min(ActualWidth / 126.0, ActualHeight / 150.0);
        if (unit <= 0) return;
        double ox = (ActualWidth - 126 * unit) / 2;
        double oy = (ActualHeight - 150 * unit) / 2;
        var matrix = new Matrix();
        matrix.Translate(ox, oy);
        matrix.Scale(unit, unit);
        dc.PushTransform(new MatrixTransform(matrix));
        try
        {
            var panel = CalibrationDrawing.Resource("PanelBrush", Color.FromRgb(0x11, 0x13, 0x17));
            var textBrush = CalibrationDrawing.Resource("TextBrush", Color.FromRgb(0xF0, 0xF2, 0xF5));

            // Base plate (mock coordinates in a 126x150 box).
            dc.DrawRoundedRectangle(AccentBrush, null, new Rect(17, 125, 92, 12), 4, 4);
            dc.DrawEllipse(textBrush, null, new Point(38, 131), 3, 3);
            dc.DrawEllipse(textBrush, null, new Point(88, 131), 3, 3);
            // Spring.
            var springPen = new Pen(textBrush, 2) { StartLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            var spring = new StreamGeometry();
            using (var ctx = spring.Open())
            {
                ctx.BeginFigure(new Point(84, 46), false, false);
                ctx.LineTo(new Point(90, 54), true, false);
                ctx.LineTo(new Point(80, 62), true, false);
                ctx.LineTo(new Point(90, 70), true, false);
                ctx.LineTo(new Point(80, 78), true, false);
                ctx.LineTo(new Point(90, 86), true, false);
                ctx.LineTo(new Point(84, 94), true, false);
            }

            spring.Freeze();
            dc.DrawGeometry(null, springPen, spring);
            // Arm.
            dc.DrawLine(new Pen(textBrush, 9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
                new Point(70, 34), new Point(50, 78));
            dc.DrawLine(new Pen(AccentBrush, 2.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
                new Point(66, 36), new Point(47, 76));
            // Bracket + pivot.
            dc.DrawRoundedRectangle(panel, new Pen(AccentBrush, 2.5), new Rect(58, 12, 24, 30), 5, 5);
            dc.DrawEllipse(textBrush, new Pen(AccentBrush, 1.5), new Point(70, 27), 6, 6);
            // Pad (tilted plate with grip lines).
            var pad = new StreamGeometry();
            using (var ctx = pad.Open())
            {
                ctx.BeginFigure(new Point(24, 66), true, true);
                ctx.LineTo(new Point(70, 56), true, false);
                ctx.LineTo(new Point(82, 94), true, false);
                ctx.LineTo(new Point(32, 104), true, false);
            }

            pad.Freeze();
            dc.DrawGeometry(panel, new Pen(AccentBrush, 2.5) { LineJoin = PenLineJoin.Round }, pad);
            var gripPen = new Pen(new SolidColorBrush(Color.FromArgb(160, 8, 14, 18)), 2.5);
            for (int i = 0; i < 3; i++)
            {
                double t = 0.25 + i * 0.25;
                dc.DrawLine(gripPen,
                    new Point(28 + 44 * t, 72 - 8 * t),
                    new Point(36 + 44 * t, 100 - 10 * t));
            }
        }
        finally
        {
            dc.Pop();
        }
    }
}
