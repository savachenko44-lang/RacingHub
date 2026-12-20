using System.Windows;
using System.Windows.Media;

namespace RacingHub.App.Views.Controls;

/// <summary>
/// Steering wheel indicator for the Main page (approved E10 v2 design): rim thickness
/// is 28/354 of the diameter, a prominent centre marker spanning the full rim
/// thickness, and static-gradient volume (local exception for the wheel only — the
/// rest of the interface stays flat). Rendered diameter is capped by the available
/// space so the wheel never overflows its panel at intermediate window sizes. All
/// elements (including logo and marker) rotate together through the rotation transform.
/// Geometries/pens/brushes are cached frozen in the reference (1000x1000) space and
/// rebuilt only when a palette resource colour changes (theme / High Contrast).
/// Below 160 DIP the legacy simple drawing is used (About page mini-wheel).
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

    private const double ReferenceOuterRadius = 489.0;
    private const double DetailedMinDiameter = 160.0;
    private static readonly double[] SimpleSpokeDegrees = [205.0, 335.0, 90.0];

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

        // E22.2: choose the rendering mode by the requested target diameter,
        // not by a temporarily height-capped actual diameter. The main wheel
        // (Diameter token 260-354) therefore stays detailed at every allowed
        // window size; the About mini-wheel (Diameter 76-104) stays legacy.
        if (Diameter < DetailedMinDiameter)
        {
            RenderSimple(dc, borderBrush, accentBrush, cx, cy, radius, rimThickness, diameter, angle);
            return;
        }

        RenderDetailed(dc, cx, cy, diameter, radius, rimThickness, angle);
    }

    /// <summary>Legacy flat drawing, preserved for the small About-page wheel.
    /// E22.2 D22-12: pens and marker geometry are cached between renders; only
    /// a source brush, thickness or geometry change rebuilds them.</summary>
    private Brush? _simpleBorderBrush;
    private Brush? _simpleAccentBrush;
    private double _simpleRimThickness = double.NaN;
    private Pen? _simpleRimPen;
    private Pen? _simpleSpokePen;
    private RectangleGeometry? _simpleMarkerGeometry;
    private double _simpleMarkerCx = double.NaN;
    private double _simpleMarkerCy = double.NaN;
    private double _simpleMarkerRadius = double.NaN;
    private double _simpleMarkerRim = double.NaN;
    private double _simpleMarkerWidth = double.NaN;

    private void RenderSimple(
        DrawingContext dc, Brush borderBrush, Brush accentBrush,
        double cx, double cy, double radius, double rimThickness, double diameter, double angle)
    {
        dc.PushTransform(new RotateTransform(angle, cx, cy));

        if (_simpleRimPen is null || !ReferenceEquals(_simpleBorderBrush, borderBrush) || _simpleRimThickness != rimThickness)
        {
            _simpleBorderBrush = borderBrush;
            _simpleRimThickness = rimThickness;
            var rimPen = new Pen(borderBrush, rimThickness);
            var spokePen = new Pen(borderBrush, rimThickness * 1.35)
            {
                StartLineCap = PenLineCap.Flat,
                EndLineCap = PenLineCap.Flat,
            };
            _simpleRimPen = rimPen.CanFreeze ? Frozen(rimPen) : rimPen;
            _simpleSpokePen = spokePen.CanFreeze ? Frozen(spokePen) : spokePen;
        }

        dc.DrawEllipse(null, _simpleRimPen, new Point(cx, cy), radius, radius);
        foreach (double deg in SimpleSpokeDegrees)
        {
            double rad = deg * Math.PI / 180.0;
            var end = new Point(cx + radius * Math.Cos(rad), cy + radius * Math.Sin(rad));
            dc.DrawLine(_simpleSpokePen, new Point(cx, cy), end);
        }

        dc.DrawEllipse(borderBrush, null, new Point(cx, cy), radius * 0.26, radius * 0.26);

        double markerWidth = Math.Max(14, diameter * (18.0 / 354.0));
        if (_simpleMarkerGeometry is null
            || !ReferenceEquals(_simpleAccentBrush, accentBrush)
            || _simpleMarkerCx != cx || _simpleMarkerCy != cy || _simpleMarkerRadius != radius
            || _simpleMarkerRim != rimThickness || _simpleMarkerWidth != markerWidth)
        {
            var markerRect = new Rect(cx - markerWidth / 2, cy - radius - (rimThickness / 2), markerWidth, rimThickness);
            _simpleMarkerGeometry = Frozen(new RectangleGeometry(markerRect, 4, 4));
            _simpleAccentBrush = accentBrush;
            _simpleMarkerCx = cx;
            _simpleMarkerCy = cy;
            _simpleMarkerRadius = radius;
            _simpleMarkerRim = rimThickness;
            _simpleMarkerWidth = markerWidth;
        }

        dc.DrawGeometry(accentBrush, null, _simpleMarkerGeometry);

        dc.Pop();
    }

    // ---- Detailed (E10 v2) rendering, cached in reference coordinates ----

    private CachedPens? _cache;
    private (Color, Color, Color, Color, Color) _cacheKey;
    private bool _hasCacheKey;
    private RectangleGeometry? _markerGeometry;
    private double _markerCx = double.NaN;
    private double _markerCy = double.NaN;
    private double _markerDiameter = double.NaN;

    private sealed record CachedPens(
        StreamGeometry Stem,
        StreamGeometry Spokes,
        StreamGeometry HubArc,
        StreamGeometry Logo,
        Brush StemFill,
        Brush SpokeFill,
        Pen SpokeStroke,
        Pen SpokeHighlight,
        Pen RimEdge,
        Pen Rim,
        Pen InnerRing,
        Pen OuterThin,
        Brush HubBase,
        Brush HubEdge,
        Brush Hub,
        Pen HubArcPen,
        Brush LogoBrush);

    private void RenderDetailed(
        DrawingContext dc, double cx, double cy, double diameter, double radius, double rimThickness, double angle)
    {
        var borderBrush = (Brush)TryFindResource("BorderBrush")!;
        var gridBrush = (Brush)TryFindResource("GridBrush")!;
        var secondaryBrush = (Brush)TryFindResource("SecondaryTextBrush")!;
        var textBrush = (Brush)TryFindResource("TextBrush")!;
        var accentBrush = (Brush)TryFindResource("AccentBrush")!;
        CachedPens cache = EnsureCache(borderBrush, gridBrush, secondaryBrush, textBrush, accentBrush);

        double scale = ((diameter / 2) - 2) / ReferenceOuterRadius;
        // Fresh transforms per render (review S2): geometries/pens/brushes are cached,
        // but transform instances are never mutated after being pushed.
        var rotateTransform = new RotateTransform(angle, cx, cy);
        var scaleTransform = new MatrixTransform(new Matrix(scale, 0, 0, scale, cx - 500 * scale, cy - 500 * scale));

        var centre = new Point(500, 500);
        dc.PushTransform(rotateTransform);
        dc.PushTransform(scaleTransform);
        dc.DrawGeometry(cache.StemFill, null, cache.Stem);
        dc.DrawGeometry(cache.SpokeFill, cache.SpokeStroke, cache.Spokes);
        dc.DrawLine(cache.SpokeHighlight, new Point(94, 404), new Point(500, 470));
        dc.DrawLine(cache.SpokeHighlight, new Point(500, 470), new Point(906, 404));
        dc.DrawEllipse(null, cache.RimEdge, centre, 446, 446);
        dc.DrawEllipse(null, cache.Rim, centre, 446, 446);
        dc.DrawEllipse(null, cache.InnerRing, centre, 408, 408);
        dc.DrawEllipse(null, cache.OuterThin, centre, 482, 482);
        dc.DrawEllipse(cache.HubBase, null, centre, 165, 165);
        dc.DrawEllipse(cache.HubEdge, null, centre, 164, 164);
        dc.DrawEllipse(cache.Hub, null, centre, 156, 156);
        dc.DrawGeometry(null, cache.HubArcPen, cache.HubArc);
        dc.DrawGeometry(cache.LogoBrush, null, cache.Logo);
        dc.Pop();

        // Centre marker: existing size/colour/geometry, rotated with the wheel.
        if (_markerGeometry is null || _markerCx != cx || _markerCy != cy || _markerDiameter != diameter)
        {
            double markerWidth = Math.Max(14, diameter * (18.0 / 354.0));
            var markerRect = new Rect(cx - markerWidth / 2, cy - radius - (rimThickness / 2), markerWidth, rimThickness);
            _markerGeometry = Frozen(new RectangleGeometry(markerRect, 4, 4));
            _markerCx = cx;
            _markerCy = cy;
            _markerDiameter = diameter;
        }

        dc.DrawGeometry(accentBrush, null, _markerGeometry);
        dc.Pop();
    }

    private CachedPens EnsureCache(Brush borderBrush, Brush gridBrush, Brush secondaryBrush, Brush textBrush, Brush accentBrush)
    {
        var key = (
            SolidColor(borderBrush, Color.FromRgb(0x40, 0x53, 0x5E)),
            SolidColor(gridBrush, Color.FromRgb(0x1C, 0x28, 0x2F)),
            SolidColor(secondaryBrush, Color.FromRgb(0xAA, 0xB9, 0xC0)),
            SolidColor(textBrush, Color.FromRgb(0xDD, 0xE5, 0xE9)),
            SolidColor(accentBrush, Color.FromRgb(0xA7, 0xF6, 0x17)));
        if (_hasCacheKey && _cache is not null && key.Equals(_cacheKey))
        {
            return _cache;
        }

        (Color border, Color grid, Color secondary, Color text, _) = key;

        StreamGeometry Geo(string data) => Frozen((StreamGeometry)StreamGeometry.Parse(data));

        var rimEdgeBrush = Frozen(new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            [
                new GradientStop(Mix(border, Colors.White, 0.50), 0),
                new GradientStop(Mix(border, Colors.White, 0.18), 0.25),
                new GradientStop(Shade(border, 0.75), 0.7),
                new GradientStop(Shade(border, 0.45), 1),
            ],
        });
        var rimBrush = Frozen(new LinearGradientBrush
        {
            StartPoint = new Point(0.2, 0),
            EndPoint = new Point(0.7, 1),
            GradientStops =
            [
                new GradientStop(Mix(border, Colors.White, 0.32), 0),
                new GradientStop(Shade(border, 1.08), 0.18),
                new GradientStop(Shade(border, 0.82), 0.55),
                new GradientStop(Mix(border, Colors.White, 0.10), 0.85),
                new GradientStop(Shade(border, 0.68), 1),
            ],
        });

        _cache = new CachedPens(
            Stem: Geo("M443 614 L557 614 L546 930 L454 930 Z"),
            Spokes: Geo("M85 402 L500 467 L915 402 L922 503 L500 572 L78 503 Z"),
            HubArc: Geo("M350 456 A156 156 0 0 1 650 456"),
            Logo: Geo(
                "M423 447 Q500 379 579 434 Q507 406 423 447 Z " +
                "M419 462 H496 Q522 462 513 484 L504 499 Q495 510 470 510 L491 540 H461 L438 511 H422 L408 540 H380 L403 494 H473 Q483 494 487 486 Q490 477 481 477 H412 Z " +
                "M527 462 H553 L537 491 H584 L600 462 H627 L590 540 H563 L578 509 H530 L514 540 H487 Z " +
                "M426 561 Q500 592 583 550 Q515 616 426 561 Z"),
            StemFill: Frozen(new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0.4),
                GradientStops =
                [
                    new GradientStop(Shade(border, 0.70), 0),
                    new GradientStop(Mix(border, Colors.White, 0.18), 0.12),
                    new GradientStop(border, 0.5),
                    new GradientStop(Shade(border, 0.88), 0.9),
                    new GradientStop(Shade(border, 0.62), 1),
                ],
            }),
            SpokeFill: Frozen(new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0.12, 1),
                GradientStops =
                [
                    new GradientStop(Mix(border, Colors.White, 0.38), 0),
                    new GradientStop(Mix(border, Colors.White, 0.15), 0.08),
                    new GradientStop(border, 0.38),
                    new GradientStop(Shade(border, 0.80), 0.85),
                    new GradientStop(Shade(border, 0.55), 1),
                ],
            }),
            SpokeStroke: Frozen(new Pen(Frozen(new SolidColorBrush(Shade(grid, 0.9))), 5)),
            SpokeHighlight: Frozen(new Pen(Frozen(new SolidColorBrush(secondary) { Opacity = 0.48 }), 3)),
            RimEdge: Frozen(new Pen(rimEdgeBrush, 86)),
            Rim: Frozen(new Pen(rimBrush, 74)),
            InnerRing: Frozen(new Pen(Frozen(new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops =
                [
                    new GradientStop(Shade(grid, 1.25), 0),
                    new GradientStop(Shade(border, 0.65), 0.45),
                    new GradientStop(Mix(border, Colors.White, 0.35), 1),
                ],
            }), 5)),
            OuterThin: Frozen(new Pen(rimEdgeBrush, 3)),
            HubBase: Frozen(new SolidColorBrush(Shade(grid, 1.35))),
            HubEdge: rimEdgeBrush,
            Hub: Frozen(new RadialGradientBrush
            {
                Center = new Point(0.37, 0.12),
                GradientOrigin = new Point(0.37, 0.12),
                RadiusX = 0.95,
                RadiusY = 0.95,
                GradientStops =
                [
                    new GradientStop(Mix(border, Colors.White, 0.30), 0),
                    new GradientStop(Mix(border, Colors.White, 0.08), 0.3),
                    new GradientStop(Shade(border, 0.78), 0.65),
                    new GradientStop(Shade(border, 0.58), 1),
                ],
            }),
            HubArcPen: Frozen(new Pen(Frozen(new SolidColorBrush(secondary) { Opacity = 0.35 }), 3)),
            LogoBrush: Frozen(new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops =
                [
                    new GradientStop(text, 0),
                    new GradientStop(secondary, 1),
                ],
            }));
        _cacheKey = key;
        _hasCacheKey = true;
        return _cache;
    }

    private static Color SolidColor(Brush brush, Color fallback) =>
        brush is SolidColorBrush solid ? solid.Color : fallback;

    private static Color Shade(Color color, double factor) => Color.FromRgb(
        (byte)Math.Clamp(color.R * factor, 0, 255),
        (byte)Math.Clamp(color.G * factor, 0, 255),
        (byte)Math.Clamp(color.B * factor, 0, 255));

    private static Color Mix(Color color, Color other, double t) => Color.FromRgb(
        (byte)Math.Round(color.R + (other.R - color.R) * t),
        (byte)Math.Round(color.G + (other.G - color.G) * t),
        (byte)Math.Round(color.B + (other.B - color.B) * t));

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        if (!freezable.IsFrozen)
        {
            freezable.Freeze();
        }

        return freezable;
    }
}
