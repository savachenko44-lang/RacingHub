using System.Windows;
using System.Windows.Media;

namespace RacingHub.App.Views.Controls;

/// <summary>
/// Steering wheel indicator for the Main page (approved mocks): rim thickness is
/// 28/354 of the diameter, wide spokes, prominent hub, lime marker spanning the
/// full rim thickness. Rendered diameter is capped by the available space so the
/// wheel never overflows its panel at intermediate window sizes.
/// </summary>
public sealed class SteeringWheel : FrameworkElement
{
    public static readonly DependencyProperty AngleDegreesProperty =
        DependencyProperty.Register(
            nameof(AngleDegrees), typeof(double), typeof(SteeringWheel),
            new PropertyMetadata(0.0, OnAngleChanged));

    public static readonly DependencyProperty MotionRangeDegreesProperty =
        DependencyProperty.Register(
            nameof(MotionRangeDegrees), typeof(double?), typeof(SteeringWheel),
            new PropertyMetadata(null, OnAngleChanged));

    /// <summary>Target outer diameter in DIP (token-driven); capped by available space.</summary>
    public static readonly DependencyProperty DiameterProperty =
        DependencyProperty.Register(
            nameof(Diameter), typeof(double), typeof(SteeringWheel),
            new PropertyMetadata(354.0, OnAngleChanged));

    public SteeringWheel()
    {
        MinWidth = 120;
        MinHeight = 120;
    }

    public double AngleDegrees
    {
        get => (double)GetValue(AngleDegreesProperty);
        set => SetValue(AngleDegreesProperty, value);
    }

    public double? MotionRangeDegrees
    {
        get => (double?)GetValue(MotionRangeDegreesProperty);
        set => SetValue(MotionRangeDegreesProperty, value);
    }

    public double Diameter
    {
        get => (double)GetValue(DiameterProperty);
        set => SetValue(DiameterProperty, value);
    }

    private static void OnAngleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((SteeringWheel)d).InvalidateVisual();

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) ? Diameter : Math.Min(Diameter, availableSize.Width);
        double h = double.IsInfinity(availableSize.Height) ? Diameter : Math.Min(Diameter, availableSize.Height);
        return new Size(w, h);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 24 || h < 24)
        {
            return;
        }

        var borderBrush = (Brush)TryFindResource("BorderBrush")!;
        var accentBrush = (Brush)TryFindResource("AccentBrush")!;

        double diameter = Math.Min(Diameter, Math.Min(w, h));
        double rimThickness = diameter * (28.0 / 354.0);
        double radius = (diameter / 2) - (rimThickness / 2) - 2;
        if (radius <= 10)
        {
            return;
        }

        double cx = w / 2;
        double cy = h / 2;
        double clamp = MotionRangeDegrees is > 0 ? MotionRangeDegrees.Value / 2.0 : 270.0;
        double angle = Math.Clamp(AngleDegrees, -clamp, clamp);

        dc.PushTransform(new RotateTransform(angle, cx, cy));

        var rimPen = new Pen(borderBrush, rimThickness);
        dc.DrawEllipse(null, rimPen, new Point(cx, cy), radius, radius);

        var spokePen = new Pen(borderBrush, rimThickness * 1.35) { StartLineCap = PenLineCap.Flat, EndLineCap = PenLineCap.Flat };
        foreach (double deg in new[] { 205.0, 335.0, 90.0 })
        {
            double rad = deg * Math.PI / 180.0;
            var end = new Point(cx + radius * Math.Cos(rad), cy + radius * Math.Sin(rad));
            dc.DrawLine(spokePen, new Point(cx, cy), end);
        }

        dc.DrawEllipse(borderBrush, null, new Point(cx, cy), radius * 0.26, radius * 0.26);

        double markerWidth = Math.Max(14, diameter * (18.0 / 354.0));
        var markerRect = new Rect(cx - markerWidth / 2, cy - radius - (rimThickness / 2), markerWidth, rimThickness);
        dc.DrawGeometry(accentBrush, null, new RectangleGeometry(markerRect, 4, 4));

        dc.Pop();
    }
}
