using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RacingHub.App.Views.Controls;

/// <summary>
/// Main-page wheel visual (E3): the owner-provided raster is the only wheel
/// layer, scaled uniformly and rotated around its centre with a single
/// RotateTransform. The image is decoded for the target pixel size (DIP × DPI,
/// quantized and cached); telemetry angle changes only update the existing
/// transform and never recreate the image or trigger layout.
/// </summary>
public sealed class WheelImage : Image
{
    private const string WheelResourceUri = "pack://application:,,,/RacingHub;component/Assets/steering-wheel.png";
    private const int DecodeBucketPixels = 64;
    private const int MaxCachedSizes = 8;

    private static readonly object CacheLock = new();
    private static readonly Dictionary<int, BitmapSource> DecodedCache = [];
    private static readonly LinkedList<int> DecodeLru = [];
    private static readonly Dictionary<int, LinkedListNode<int>> DecodeLruNodes = [];
    private static int _sourcePixelWidth;
    private static int _decodeCount;

    internal static int DecodedCountForTests
    {
        get
        {
            lock (CacheLock)
            {
                return _decodeCount;
            }
        }
    }

    internal static int CachedFrameCountForTests
    {
        get
        {
            lock (CacheLock)
            {
                return DecodedCache.Count;
            }
        }
    }

    internal static void ResetDecodeCacheForTests()
    {
        lock (CacheLock)
        {
            DecodedCache.Clear();
            DecodeLru.Clear();
            DecodeLruNodes.Clear();
            _decodeCount = 0;
        }
    }

    public static readonly DependencyProperty TargetDiameterProperty =
        DependencyProperty.Register(
            nameof(TargetDiameter), typeof(double), typeof(WheelImage),
            new PropertyMetadata(354.0, OnTargetDiameterChanged));

    public static readonly DependencyProperty AngleDegreesProperty =
        DependencyProperty.Register(
            nameof(AngleDegrees), typeof(double), typeof(WheelImage),
            new PropertyMetadata(0.0, OnAngleChanged));

    public static readonly DependencyProperty MotionRangeDegreesProperty =
        DependencyProperty.Register(
            nameof(MotionRangeDegrees), typeof(double?), typeof(WheelImage),
            new PropertyMetadata(null, OnAngleChanged));

    private readonly RotateTransform _rotateTransform = new(0);

    public WheelImage()
    {
        Stretch = Stretch.Uniform;
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = _rotateTransform;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        SnapsToDevicePixels = true;
        Loaded += (_, _) => UpdateDecodedSource();
        SizeChanged += (_, e) => UpdateDecodedSource(e.NewSize);
    }

    public double TargetDiameter
    {
        get => (double)GetValue(TargetDiameterProperty);
        set => SetValue(TargetDiameterProperty, value);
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

    private static void OnTargetDiameterChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var wheel = (WheelImage)d;
        wheel.InvalidateMeasure();
        if (wheel.IsLoaded)
        {
            wheel.UpdateDecodedSource();
        }
    }

    private static void OnAngleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((WheelImage)d).UpdateRotation();

    private void UpdateRotation()
    {
        double clamp = MotionRangeDegrees is > 0 ? MotionRangeDegrees.Value / 2.0 : 270.0;
        double angle = Math.Clamp(AngleDegrees, -clamp, clamp);
        if (_rotateTransform.Angle != angle)
        {
            _rotateTransform.Angle = angle;
        }
    }

    protected override Size MeasureOverride(Size constraint)
    {
        double diameter = TargetDiameter;
        if (!double.IsInfinity(constraint.Width))
        {
            diameter = Math.Min(diameter, constraint.Width);
        }

        if (!double.IsInfinity(constraint.Height))
        {
            diameter = Math.Min(diameter, constraint.Height);
        }

        diameter = Math.Max(0, diameter);
        return new Size(diameter, diameter);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateDecodedSource();
    }

    private void UpdateDecodedSource(Size? sizeOverride = null)
    {
        double dip = sizeOverride is { } size
            ? Math.Min(size.Width, size.Height)
            : Math.Min(ActualWidth > 0 ? ActualWidth : RenderSize.Width,
                ActualHeight > 0 ? ActualHeight : RenderSize.Height);
        if (dip < 1)
        {
            // Loaded can fire before the first layout pass assigns ActualWidth;
            // decode at the requested target diameter instead of leaving the
            // wheel blank. A later real size change only decodes a new bucket.
            dip = TargetDiameter > 0 ? TargetDiameter : 354.0;
        }

        int bucket = ComputeDecodeBucket(dip);
        BitmapSource decoded = GetOrDecode(bucket);
        if (!ReferenceEquals(Source, decoded))
        {
            Source = decoded;
        }
    }

    private int ComputeDecodeBucket(double dipDiameter)
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double scale = Math.Max(dpi.DpiScaleX, dpi.DpiScaleY);
        int pixels = (int)Math.Ceiling(dipDiameter * scale);
        int bucket = ((Math.Max(1, pixels) + DecodeBucketPixels - 1) / DecodeBucketPixels) * DecodeBucketPixels;
        int sourceWidth = GetSourcePixelWidth();
        return Math.Min(sourceWidth, Math.Max(DecodeBucketPixels, bucket));
    }

    private static int GetSourcePixelWidth()
    {
        lock (CacheLock)
        {
            if (_sourcePixelWidth > 0)
            {
                return _sourcePixelWidth;
            }

            using Stream stream = OpenResourceStream();
            // Read only the image header (width) without decoding the full frame.
            BitmapDecoder decoder = BitmapDecoder.Create(
                stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            _sourcePixelWidth = decoder.Frames[0].PixelWidth;
            return _sourcePixelWidth;
        }
    }

    private static BitmapSource GetOrDecode(int pixelWidth)
    {
        lock (CacheLock)
        {
            if (DecodedCache.TryGetValue(pixelWidth, out BitmapSource? cached))
            {
                PromoteLocked(pixelWidth);
                return cached;
            }

            using Stream stream = OpenResourceStream();
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = stream;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = pixelWidth;
            bitmap.EndInit();
            bitmap.Freeze();
            _decodeCount++;

            DecodedCache[pixelWidth] = bitmap;
            PromoteLocked(pixelWidth);
            while (DecodeLru.Count > MaxCachedSizes)
            {
                LinkedListNode<int>? oldest = DecodeLru.First;
                if (oldest is null)
                {
                    break;
                }

                DecodeLru.RemoveFirst();
                DecodeLruNodes.Remove(oldest.Value);
                DecodedCache.Remove(oldest.Value);
            }

            return bitmap;
        }
    }

    private static void PromoteLocked(int pixelWidth)
    {
        if (DecodeLruNodes.TryGetValue(pixelWidth, out LinkedListNode<int>? node))
        {
            DecodeLru.Remove(node);
        }
        else
        {
            node = new LinkedListNode<int>(pixelWidth);
            DecodeLruNodes[pixelWidth] = node;
        }

        DecodeLru.AddLast(node);
    }

    private static Stream OpenResourceStream()
    {
        var uri = new Uri(WheelResourceUri, UriKind.Absolute);
        System.Windows.Resources.StreamResourceInfo? resource = Application.GetResourceStream(uri);
        if (resource is null)
        {
            throw new FileNotFoundException("Steering wheel resource not found.", WheelResourceUri);
        }

        return resource.Stream;
    }
}
