using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RacingPedals.Core;

namespace RacingHub.App.Views.Controls;

/// <summary>
/// 9-point curve editor ported from the original DrawCurve geometry:
/// deadzone-shifted nodes, DZ plateau at Y[0], drag-by-Y with commit on
/// mouse-up, keyboard editing, live marker with dashed guides.
/// </summary>
public sealed class PedalCurveEditor : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(int[]), typeof(PedalCurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.None, OnPointsChanged));

    public static readonly DependencyProperty CurveModeProperty = DependencyProperty.Register(
        nameof(CurveMode), typeof(int), typeof(PedalCurveEditor),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DeadzonePercentProperty = DependencyProperty.Register(
        nameof(DeadzonePercent), typeof(int), typeof(PedalCurveEditor),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    // Live-marker properties have no AffectsRender (E10-fix2 #3): they only
    // invalidate when the marker's pixel position actually changes, mirroring
    // the original UpdateCurveMarker compare. Span also feeds the deadzone
    // ratio, so it always invalidates via its callback below.
    public static readonly DependencyProperty SpanProperty = DependencyProperty.Register(
        nameof(Span), typeof(int), typeof(PedalCurveEditor),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.None, OnLivePropertyChanged));

    public static readonly DependencyProperty RawProperty = DependencyProperty.Register(
        nameof(Raw), typeof(int), typeof(PedalCurveEditor),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.None, OnLivePropertyChanged));

    public static readonly DependencyProperty ZeroProperty = DependencyProperty.Register(
        nameof(Zero), typeof(int), typeof(PedalCurveEditor),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.None, OnLivePropertyChanged));

    public static readonly DependencyProperty AxisProperty = DependencyProperty.Register(
        nameof(Axis), typeof(int), typeof(PedalCurveEditor),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.None, OnLivePropertyChanged));

    public static readonly DependencyProperty ValidProperty = DependencyProperty.Register(
        nameof(Valid), typeof(bool), typeof(PedalCurveEditor),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.None, OnLivePropertyChanged));

    public static readonly DependencyProperty CanEditProperty = DependencyProperty.Register(
        nameof(CanEdit), typeof(bool), typeof(PedalCurveEditor),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.None, OnLivePropertyChanged));

    public static readonly DependencyProperty ApplyPendingProperty = DependencyProperty.Register(
        nameof(ApplyPending), typeof(bool), typeof(PedalCurveEditor),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.None, OnLivePropertyChanged));

    /// <summary>E12.4 (D7): false after disconnect — the editor draws only the
    /// grid and axes (no curve, nodes or live marker). Display-only; the
    /// view model keeps the stored curve settings.</summary>
    public static readonly DependencyProperty HasDataProperty = DependencyProperty.Register(
        nameof(HasData), typeof(bool), typeof(PedalCurveEditor),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnLivePropertyChanged));

    private static void OnLivePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var editor = (PedalCurveEditor)d;
        if (e.Property == SpanProperty)
        {
            editor._lastMarkerKey = null;
            editor.InvalidateVisual();
            return;
        }

        var key = editor.MarkerPixelKey();
        if (!Nullable.Equals(key, editor._lastMarkerKey))
        {
            editor._lastMarkerKey = key;
            editor.InvalidateVisual();
        }
    }

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush), typeof(Brush), typeof(PedalCurveEditor),
        new FrameworkPropertyMetadata(Brushes.Lime, FrameworkPropertyMetadataOptions.AffectsRender));

    private static void OnPointsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var editor = (PedalCurveEditor)d;
        if (editor._dragIndex >= 0) return;
        int[] next = e.NewValue is int[] pts ? pts : PedalProtocol.LinearPoints();
        // E10-fix1 (#6): identical points (e.g. repeated STREAM snapshots) must
        // not churn the editor or invalidate rendering.
        if (PedalProtocol.SamePoints(editor._displayPoints, next)) return;
        editor._displayPoints = (int[])next.Clone();
        editor.InvalidateVisual();
    }

    public int[]? Points { get => (int[]?)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }
    public int CurveMode { get => (int)GetValue(CurveModeProperty); set => SetValue(CurveModeProperty, value); }
    public int DeadzonePercent { get => (int)GetValue(DeadzonePercentProperty); set => SetValue(DeadzonePercentProperty, value); }
    public int Span { get => (int)GetValue(SpanProperty); set => SetValue(SpanProperty, value); }
    public int Raw { get => (int)GetValue(RawProperty); set => SetValue(RawProperty, value); }
    public int Zero { get => (int)GetValue(ZeroProperty); set => SetValue(ZeroProperty, value); }
    public int Axis { get => (int)GetValue(AxisProperty); set => SetValue(AxisProperty, value); }
    public bool Valid { get => (bool)GetValue(ValidProperty); set => SetValue(ValidProperty, value); }
    public bool CanEdit { get => (bool)GetValue(CanEditProperty); set => SetValue(CanEditProperty, value); }
    public bool ApplyPending { get => (bool)GetValue(ApplyPendingProperty); set => SetValue(ApplyPendingProperty, value); }
    public bool HasData { get => (bool)GetValue(HasDataProperty); set => SetValue(HasDataProperty, value); }
    public Brush AccentBrush { get => (Brush)GetValue(AccentBrushProperty); set => SetValue(AccentBrushProperty, value); }

    /// <summary>(index, value) -> accepted. Wired by the page to the view model.</summary>
    public Func<int, int, bool>? PointCommitRequested { get; set; }

    public PedalCurveEditor()
    {
        // E11 (keyboard reachability): OnKeyDown editing is unreachable while
        // the element is not focusable — the Focus() call in the mouse handler
        // was a no-op. Focusable + a drawn focus ring make keyboard editing
        // actually usable (FrameworkElement has no IsTabStop in WPF; a
        // focusable element is a Tab stop under default TabNavigation).
        Focusable = true;
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        InvalidateVisual();
    }

    private int[] _displayPoints = PedalProtocol.LinearPoints();
    private int _dragIndex = -1;
    private int _dragOriginal;
    private double _dragStartY;
    private int _selectedIndex = -1;
    private (int X, int Y)? _lastMarkerKey;

    private (int X, int Y)? MarkerPixelKey()
    {
        // E10-fix3 #2 / E12.6 (C-1): the live marker is telemetry, not an edit
        // affordance. It stays visible whenever device data is present and
        // valid, independently of the Ready-only CanEdit command guard (which
        // locks editing during a write flight); otherwise every settings write
        // makes it blink. Editing and commands remain gated by CanEdit.
        if (!HasData || _dragIndex >= 0 || !Valid) return null;
        if (PedalProtocol.MarkerNormalized(Raw, Zero, Span, Axis) is not { } marker) return null;
        Rect plot = PlotRect();
        if (plot.Width <= 0 || plot.Height <= 0) return null;
        return ((int)Math.Round(marker.X * plot.Width), (int)Math.Round(marker.Y * plot.Height));
    }

    private bool IsUserMode => CurveMode == PedalProtocol.UserCurve;

    private bool NineMode => CurveMode == PedalProtocol.UserCurve || (CurveMode >= 1 && CurveMode <= 3);

    private Rect PlotRect()
    {
        double left = 36, top = 14, right = 12, bottom = 24;
        double w = Math.Max(0, ActualWidth - left - right);
        double h = Math.Max(0, ActualHeight - top - bottom);
        return new Rect(left, top, w, h);
    }

    private float DzRatio() => PedalProtocol.DeadzoneRatio(Span, DeadzonePercent);

    private Point NodePoint(int index, Rect plot)
    {
        var (nx, ny) = PedalProtocol.CurveNodeNormalized(index, _displayPoints[index], DzRatio());
        return new Point(plot.Left + nx * plot.Width, plot.Bottom - ny * plot.Height);
    }

    private List<Point> CurvePoints(Rect plot)
    {
        var pts = new List<Point>();
        float dz = DzRatio();
        if (NineMode)
        {
            Point first = NodePoint(0, plot);
            pts.Add(new Point(plot.Left, first.Y));
            for (int i = 0; i < PedalProtocol.PointCount; i++)
                pts.Add(NodePoint(i, plot));
        }
        else
        {
            const int steps = 100;
            for (int i = 0; i <= steps; i++)
            {
                float x = i / (float)steps;
                float yval;
                if (x <= dz) yval = 0f;
                else
                {
                    float u = Math.Clamp((x - dz) / (1f - dz), 0f, 1f);
                    yval = PedalProtocol.CurveShape(u, CurveMode);
                }

                pts.Add(new Point(plot.Left + x * plot.Width, plot.Bottom - yval * plot.Height));
            }
        }

        return pts;
    }

    private static Brush ResourceBrush(string key, Color fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    private static void DrawCachedLabel(DrawingContext dc, FormattedText ft, double x, double y, bool rightAlign = false, bool center = false)
    {
        double px = center ? x - ft.Width / 2 : rightAlign ? x - ft.Width : x;
        dc.DrawText(ft, new Point(px, y - ft.Height / 2));
    }

    // E22.2 D22-12: frozen pens/brushes and tick FormattedText are immutable
    // between renders; cache them keyed by the source resource brushes and
    // culture. Geometry still follows the live plot rectangle/points.
    private static readonly Pen GuidePen = CreateFrozenPen(new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)), 1,
        new DashStyle(new DoubleCollection { 4, 4 }, 0));
    private Pen? _gridPen;
    private Pen? _axisPen;
    private Pen? _outlinePen;
    private Pen? _linePen;
    private Pen? _markerPen;
    private Pen? _focusPen;
    private Brush? _fillBrush;
    private Brush? _cGridBrush;
    private Brush? _cLabelBrush;
    private Brush? _cAxisBrush;
    private Brush? _cAccentBrush;
    private Brush? _cTickBrush;
    private FormattedText[]? _tickLabels;
    private string? _cCulture;

    private static Pen CreateFrozenPen(Brush brush, double thickness, DashStyle? dash = null)
    {
        var pen = new Pen(brush, thickness);
        if (dash is not null)
        {
            pen.DashStyle = dash;
        }

        if (pen.CanFreeze)
        {
            pen.Freeze();
        }

        return pen;
    }

    private void EnsureRenderCache(Brush gridBrush, Brush labelBrush, Brush axisBrush)
    {
        if (_gridPen is null
            || !ReferenceEquals(_cGridBrush, gridBrush)
            || !ReferenceEquals(_cLabelBrush, labelBrush)
            || !ReferenceEquals(_cAxisBrush, axisBrush)
            || !ReferenceEquals(_cAccentBrush, AccentBrush))
        {
            _cGridBrush = gridBrush;
            _cLabelBrush = labelBrush;
            _cAxisBrush = axisBrush;
            _cAccentBrush = AccentBrush;
            _gridPen = CreateFrozenPen(gridBrush, 1);
            _axisPen = CreateFrozenPen(axisBrush, 1);
            _outlinePen = CreateFrozenPen(axisBrush, 2);
            // LineJoin is a mutable Pen property; set it before freezing.
            var linePen = new Pen(AccentBrush, 2) { LineJoin = PenLineJoin.Round };
            if (linePen.CanFreeze) linePen.Freeze();
            _linePen = linePen;
            _markerPen = CreateFrozenPen(AccentBrush, 2.5);
            _focusPen = new Pen(AccentBrush, 1) { DashStyle = new DashStyle(new DoubleCollection { 4, 3 }, 0) };
            if (_focusPen.CanFreeze) _focusPen.Freeze();
            _fillBrush = AccentBrush is SolidColorBrush scb
                ? new SolidColorBrush(Color.FromArgb(84, scb.Color.R, scb.Color.G, scb.Color.B))
                : AccentBrush;
            if (_fillBrush.CanFreeze) _fillBrush.Freeze();
        }

        string culture = CultureInfo.CurrentCulture.Name;
        if (_tickLabels is null
            || !ReferenceEquals(_cTickBrush, labelBrush)
            || _cCulture != culture)
        {
            _cTickBrush = labelBrush;
            _cCulture = culture;
            _tickLabels = new FormattedText[5];
            for (int i = 0; i < _tickLabels.Length; i++)
            {
                _tickLabels[i] = new FormattedText(
                    (i * 25).ToString(CultureInfo.InvariantCulture),
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"),
                    11,
                    labelBrush,
                    1.0);
            }
        }
    }

    /// <summary>Diagnostic counter for flicker regression tests (E10-fix2).</summary>
    internal int RenderCountForTest { get; private set; }

    protected override void OnRender(DrawingContext dc)
    {
        RenderCountForTest++;
        base.OnRender(dc);
        _lastMarkerKey = MarkerPixelKey();
        Rect plot = PlotRect();
        if (plot.Width <= 0 || plot.Height <= 0) return;

        Brush gridBrush = ResourceBrush("GridBrush", Color.FromRgb(0x1C, 0x28, 0x2F));
        Brush labelBrush = ResourceBrush("SecondaryTextBrush", Color.FromRgb(0xAA, 0xB9, 0xC0));
        Brush axisBrush = ResourceBrush("TextBrush", Color.FromRgb(0xDD, 0xE5, 0xE9));
        EnsureRenderCache(gridBrush, labelBrush, axisBrush);

        for (int i = 0; i <= 4; i++)
        {
            double x = plot.Left + i * plot.Width / 4;
            double y = plot.Bottom - i * plot.Height / 4;
            FormattedText tick = _tickLabels![i];
            dc.DrawLine(_gridPen!, new Point(x, plot.Top), new Point(x, plot.Bottom));
            dc.DrawLine(_gridPen!, new Point(plot.Left, y), new Point(plot.Right, y));
            if (i != 0) DrawCachedLabel(dc, tick, plot.Left - 6, y, rightAlign: true);
            DrawCachedLabel(dc, tick, x + plot.Width / 8 - plot.Width / 8 + (i == 4 ? -8 : 0), plot.Bottom + 14, center: true);
        }

        dc.DrawLine(_axisPen!, new Point(plot.Left, plot.Bottom), new Point(plot.Right, plot.Bottom));
        dc.DrawLine(_axisPen!, new Point(plot.Left, plot.Top), new Point(plot.Left, plot.Bottom));

        if (!HasData)
        {
            // E12.4 (D7): disconnected — grid and axes only, no stale curve.
            DrawFocusRing(dc);
            return;
        }

        List<Point> pts = CurvePoints(plot);
        // Fill under curve (alpha 65) - preserved from the original (E10 OQ-5).
        var fillGeo = new StreamGeometry();
        using (var ctx = fillGeo.Open())
        {
            ctx.BeginFigure(new Point(plot.Left, plot.Bottom), true, true);
            foreach (var p in pts) ctx.LineTo(p, true, false);
            ctx.LineTo(new Point(plot.Right, plot.Bottom), true, false);
        }

        fillGeo.Freeze();
        dc.DrawGeometry(_fillBrush!, null, fillGeo);

        var lineGeo = new StreamGeometry();
        using (var ctx = lineGeo.Open())
        {
            ctx.BeginFigure(pts[0], false, false);
            for (int i = 1; i < pts.Count; i++) ctx.LineTo(pts[i], true, false);
        }

        lineGeo.Freeze();
        dc.DrawGeometry(null, _linePen!, lineGeo);

        if (IsUserMode)
        {
            for (int i = 0; i < PedalProtocol.PointCount; i++)
            {
                Point c = NodePoint(i, plot);
                dc.DrawEllipse(AccentBrush, _outlinePen!, c, 8, 8);
                if (i == _selectedIndex)
                    dc.DrawEllipse(null, _outlinePen!, c, 11.5, 11.5);
            }
        }

        // Live marker. E10-fix3 / E12.6 (C-1): gated by HasData (early return
        // above), Valid and the drag state — never by the edit guard (see
        // MarkerPixelKey).
        if (_dragIndex < 0 && Valid &&
            PedalProtocol.MarkerNormalized(Raw, Zero, Span, Axis) is { } marker)
        {
            double mx = plot.Left + marker.X * plot.Width;
            double my = plot.Bottom - marker.Y * plot.Height;
            dc.DrawLine(GuidePen, new Point(mx, plot.Top), new Point(mx, plot.Bottom));
            dc.DrawLine(GuidePen, new Point(plot.Left, my), new Point(plot.Right, my));
            dc.DrawEllipse(_cAxisBrush!, _markerPen!, new Point(mx, my), 6.5, 6.5);
        }

        DrawFocusRing(dc);
    }

    private void DrawFocusRing(DrawingContext dc)
    {
        // Keyboard focus ring (E11): dashed accent border while the editor
        // holds keyboard focus, so Tab reachability is visible.
        if (IsKeyboardFocused && ActualWidth > 2 && ActualHeight > 2)
        {
            dc.DrawRectangle(null, _focusPen!, new Rect(0.5, 0.5, ActualWidth - 1, ActualHeight - 1));
        }
    }

    private bool TryHit(Point pos, out int best)
    {
        best = -1;
        Rect plot = PlotRect();
        if (plot.Width <= 0 || plot.Height <= 0) return false;
        double bestDist = 18;
        for (int i = 0; i < PedalProtocol.PointCount; i++)
        {
            Point c = NodePoint(i, plot);
            double d = Math.Sqrt((pos.X - c.X) * (pos.X - c.X) + (pos.Y - c.Y) * (pos.Y - c.Y));
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }

        return best >= 0;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ButtonState != MouseButtonState.Pressed || e.LeftButton != MouseButtonState.Pressed ||
            !CanEdit || ApplyPending || _dragIndex >= 0 || !IsUserMode) return;
        _selectedIndex = TryHit(e.GetPosition(this), out int best) ? best : -1;
        if (best >= 0)
        {
            _dragIndex = best;
            _dragOriginal = _displayPoints[best];
            _dragStartY = e.GetPosition(this).Y;
            CaptureMouse();
            Focus();
        }

        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragIndex < 0) return;
        Rect plot = PlotRect();
        if (plot.Height <= 0) return;
        Point pos = e.GetPosition(this);
        double delta = _dragStartY - pos.Y;
        int val;
        if (delta > 0 && pos.Y <= plot.Top) val = PedalProtocol.AxisMax;
        else if (delta < 0 && pos.Y >= plot.Bottom) val = 0;
        else
        {
            int increment = (int)Math.Round(delta * PedalProtocol.AxisMax / plot.Height, MidpointRounding.AwayFromZero);
            val = Math.Clamp(_dragOriginal + increment, 0, PedalProtocol.AxisMax);
        }

        if (_displayPoints[_dragIndex] == val) return;
        _displayPoints[_dragIndex] = val;
        InvalidateVisual();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragIndex < 0) return;
        int edited = _dragIndex;
        int value = _displayPoints[edited];
        _dragIndex = -1;
        ReleaseMouseCapture();
        if (value != _dragOriginal && PointCommitRequested is not null && !PointCommitRequested(edited, value))
            _displayPoints[edited] = _dragOriginal;
        InvalidateVisual();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_dragIndex >= 0)
        {
            _displayPoints[_dragIndex] = _dragOriginal;
            _dragIndex = -1;
            InvalidateVisual();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!CanEdit || ApplyPending || _dragIndex >= 0 || !IsUserMode) return;
        int index = _selectedIndex;
        if (index < 0 || index >= PedalProtocol.PointCount) return;
        int value;
        bool absolute = e.Key == Key.Home || e.Key == Key.End;
        if (absolute)
        {
            value = e.Key == Key.Home ? 0 : PedalProtocol.AxisMax;
        }
        else
        {
            int step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? PedalProtocol.AxisMax / 64 : 1;
            if (e.Key == Key.PageUp) step = PedalProtocol.AxisMax / 16;
            else if (e.Key == Key.PageDown) step = -PedalProtocol.AxisMax / 16;
            else if (e.Key == Key.Up) step = Math.Abs(step);
            else if (e.Key == Key.Down) step = -Math.Abs(step);
            else return;
            value = _displayPoints[index] + step;
        }

        value = Math.Clamp(value, 0, PedalProtocol.AxisMax);
        if (value == _displayPoints[index]) return;
        int old = _displayPoints[index];
        _displayPoints[index] = value;
        if (PointCommitRequested is not null && !PointCommitRequested(index, value))
            _displayPoints[index] = old;
        InvalidateVisual();
        e.Handled = true;
    }
}

/// <summary>Mini curve for curve-mode tiles (original DrawMiniCurve).</summary>
public sealed class MiniCurve : FrameworkElement
{
    public static readonly DependencyProperty ModeProperty = DependencyProperty.Register(
        nameof(Mode), typeof(int), typeof(MiniCurve),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(int[]), typeof(MiniCurve),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush), typeof(Brush), typeof(MiniCurve),
        new FrameworkPropertyMetadata(Brushes.Lime, FrameworkPropertyMetadataOptions.AffectsRender));

    public int Mode { get => (int)GetValue(ModeProperty); set => SetValue(ModeProperty, value); }
    public int[]? Points { get => (int[]?)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }
    public Brush AccentBrush { get => (Brush)GetValue(AccentBrushProperty); set => SetValue(AccentBrushProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) ? 60 : availableSize.Width;
        double h = double.IsInfinity(availableSize.Height) ? 34 : availableSize.Height;
        return new Size(w, h);
    }

    private Brush? _cachedAccentBrush;
    private Pen? _cachedPen;

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double left = 6, right = ActualWidth - 6, top = 3, bottom = ActualHeight - 3;
        if (right <= left || bottom <= top) return;
        if (_cachedPen is null || !ReferenceEquals(_cachedAccentBrush, AccentBrush))
        {
            _cachedAccentBrush = AccentBrush;
            var pen = new Pen(AccentBrush, 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round };
            if (pen.CanFreeze) pen.Freeze();
            _cachedPen = pen;
        }

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            if (Mode == 0)
            {
                ctx.BeginFigure(new Point(left, bottom), false, false);
                ctx.LineTo(new Point(right, top), true, false);
            }
            else
            {
                int[] pts = Points ?? PedalProtocol.LinearPoints();
                ctx.BeginFigure(new Point(left, bottom - pts[0] / (double)PedalProtocol.AxisMax * (bottom - top)), false, false);
                for (int i = 1; i < PedalProtocol.PointCount; i++)
                {
                    double x = left + (right - left) * i / (PedalProtocol.PointCount - 1);
                    double y = bottom - pts[i] / (double)PedalProtocol.AxisMax * (bottom - top);
                    ctx.LineTo(new Point(x, y), true, false);
                }
            }
        }

        geo.Freeze();
        dc.DrawGeometry(null, _cachedPen, geo);
    }
}
