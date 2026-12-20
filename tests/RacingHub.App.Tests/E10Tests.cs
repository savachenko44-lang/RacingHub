using System.Collections;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;
using RacingPedals.Core;

namespace RacingHub.App.Tests;

/// <summary>E10 П-6: resize token notifications only for the factor group that changed.</summary>
public sealed class E10ResizeTokenTests
{
    private static MainViewModel CreateVm()
    {
        var settings = new AppSettings { Language = "ru", SelectedPage = "main" };
        return TestVms.Create(
            new LocalizationService("ru"), "main",
            _ => settings.SelectedPage = _,
            lang => settings.Language = lang);
    }

    [Fact]
    public void Tokens_OnlyChangedFactorGroupRaised()
    {
        MainViewModel vm = CreateVm();
        vm.WindowWidth = 1280;
        vm.WindowHeight = 720;
        var names = new List<string>();
        vm.PropertyChanged += (_, e) => names.Add(e.PropertyName ?? string.Empty);

        vm.WindowWidth = 1920;
        Assert.Contains(nameof(vm.MenuWidth), names);
        Assert.Contains(nameof(vm.WheelIndicatorWidth), names);
        Assert.DoesNotContain(nameof(vm.GraphPanelHeight), names);
        Assert.DoesNotContain(nameof(vm.GraphLabelFontSize), names);
        Assert.DoesNotContain(nameof(vm.PresetRowHeight), names);
        Assert.DoesNotContain(nameof(vm.PedalsGraphMinHeight), names);

        names.Clear();
        vm.WindowHeight = 1032;
        Assert.Contains(nameof(vm.GraphPanelHeight), names);
        Assert.Contains(nameof(vm.GraphLabelFontSize), names);
        Assert.DoesNotContain(nameof(vm.MenuWidth), names);
        Assert.DoesNotContain(nameof(vm.WheelDiameter), names);
    }

    [Fact]
    public void TokenLists_Disjoint_Complete_AndResolvable()
    {
        static string[] Names(string field) =>
            (string[])typeof(MainViewModel).GetField(field, BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic)!
                .GetValue(null)!;
        string[] width = Names("WidthTokenNames");
        string[] height = Names("HeightTokenNames");

        Assert.Empty(width.Intersect(height));
        foreach (string name in width.Concat(height))
        {
            Assert.True(typeof(MainViewModel).GetProperty(name) is not null, $"token property missing: {name}");
        }

        Assert.Equal(
            new HashSet<string> { nameof(MainViewModel.GraphPanelHeight), nameof(MainViewModel.GraphLabelFontSize), nameof(MainViewModel.PresetRowHeight) },
            height.ToHashSet());
        Assert.Equal(new HashSet<string> { nameof(MainViewModel.MenuWidth), nameof(MainViewModel.MenuFontSize), nameof(MainViewModel.FooterFontSize), nameof(MainViewModel.PageTitleFontSize), nameof(MainViewModel.BlockFontSize), nameof(MainViewModel.ValueFontSize), nameof(MainViewModel.AngleFontSize), nameof(MainViewModel.SegmentButtonHeight), nameof(MainViewModel.SegmentFontSize), nameof(MainViewModel.ValueBoxHeight), nameof(MainViewModel.ValueBoxWidth), nameof(MainViewModel.SliderTrackHeight), nameof(MainViewModel.SliderThumbSize), nameof(MainViewModel.WheelDiameter), nameof(MainViewModel.GraphTitleFontSize), nameof(MainViewModel.PresetComboWidth), nameof(MainViewModel.PresetComboHeight), nameof(MainViewModel.PresetFontSize), nameof(MainViewModel.CenterButtonWidth), nameof(MainViewModel.CenterButtonHeight), nameof(MainViewModel.ContentPadding), nameof(MainViewModel.WheelPanelPadding), nameof(MainViewModel.E83ValueBoxWidth), nameof(MainViewModel.DropdownWidth), nameof(MainViewModel.ButtonsDropdownWidth), nameof(MainViewModel.DropdownFontSize), nameof(MainViewModel.ToggleTrackWidth), nameof(MainViewModel.ToggleTrackHeight), nameof(MainViewModel.ToggleThumbSize), nameof(MainViewModel.ToggleTextSize), nameof(MainViewModel.PanelGapWidth), nameof(MainViewModel.TabsHeight), nameof(MainViewModel.PanelPaddingFull), nameof(MainViewModel.FirstFieldTopMargin), nameof(MainViewModel.SliderRowBottomMargin), nameof(MainViewModel.ToggleTopMargin), nameof(MainViewModel.ControlRowBottomMargin), nameof(MainViewModel.SpiRowBottomMargin), nameof(MainViewModel.ButtonsRowBottomMargin), nameof(MainViewModel.AxesRowBottomMargin), nameof(MainViewModel.PanelStackTopMargin), nameof(MainViewModel.SpiFirstRowMargin), nameof(MainViewModel.AxesFirstTopMargin), nameof(MainViewModel.LogAreaHeight), nameof(MainViewModel.AboutLogoDiameter), nameof(MainViewModel.AboutButtonWidth), nameof(MainViewModel.DiagRowBottomMargin), nameof(MainViewModel.ServiceButtonTopMargin), nameof(MainViewModel.PresetCardHeight), nameof(MainViewModel.PresetCardTitleFontSize), nameof(MainViewModel.PresetValueColumnWidth), nameof(MainViewModel.PresetButtonHeight), nameof(MainViewModel.PresetPanelPadding), nameof(MainViewModel.WheelIndicatorWidth), nameof(MainViewModel.AngleIndicatorLeftWidth), nameof(MainViewModel.AngleIndicatorRightWidth) }, width.ToHashSet());
        var pedalWidth = PedalTokenNames("PedalWidthTokenNames");
        var pedalHeight = PedalTokenNames("PedalHeightTokenNames");
        Assert.Equal(new HashSet<string> { nameof(MainViewModel.PedalsAxisFontSize), nameof(MainViewModel.PedalsTileHeight), nameof(MainViewModel.PedalsSavePresetWidth), nameof(MainViewModel.PedalsResetCurveWidth) }, pedalWidth.ToHashSet());
        Assert.Equal(new HashSet<string> { nameof(MainViewModel.PedalsGraphMinHeight) }, pedalHeight.ToHashSet());

        // Token groups stay disjoint: every token belongs to exactly one group.
        Assert.Empty(width.Intersect(height));
        Assert.Empty(width.Intersect(pedalWidth));
        Assert.Empty(height.Intersect(pedalHeight));
        Assert.Empty(pedalWidth.Intersect(pedalHeight));

        foreach (string name in width.Concat(height).Concat(pedalWidth).Concat(pedalHeight))
        {
            Assert.True(typeof(MainViewModel).GetProperty(name) is not null, $"token property missing: {name}");
        }
    }

    [Fact]
    public void PedalTokens_NotifyOnlyAtPedalStepBoundaries()
    {
        // E12.2-fix1: pedal tokens quantize to 1/16 independently of the global
        // 1/32: a 4 px width step stays inside one pedal quantum (40 px), so no
        // pedal token is raised until the pedal factor boundary is crossed.
        MainViewModel vm = CreateVm();
        vm.WindowWidth = 1280;
        vm.WindowHeight = 720;
        var names = new List<string>();
        vm.PropertyChanged += (_, e) => names.Add(e.PropertyName ?? string.Empty);

        vm.WindowWidth = 1284; // pedal factor*16 = 0.1 -> still quantum 0
        Assert.DoesNotContain(nameof(vm.PedalsAxisFontSize), names);
        Assert.DoesNotContain(nameof(vm.PedalsTileHeight), names);
        Assert.DoesNotContain(nameof(vm.PedalsGraphMinHeight), names);

        names.Clear();
        vm.WindowWidth = 1320; // pedal factor*16 = 1.0 -> pedal quantum 1
        Assert.Contains(nameof(vm.PedalsAxisFontSize), names);
        Assert.Contains(nameof(vm.PedalsTileHeight), names);
        Assert.Contains(nameof(vm.PedalsSavePresetWidth), names);
        Assert.Contains(nameof(vm.PedalsResetCurveWidth), names);

        names.Clear();
        vm.WindowHeight = 724; // pedal height factor*16 = 0.205 -> still quantum 0
        Assert.DoesNotContain(nameof(vm.PedalsGraphMinHeight), names);

        names.Clear();
        vm.WindowHeight = 739; // pedal height factor*16 = 1.215 -> quantum 1
        Assert.Contains(nameof(vm.PedalsGraphMinHeight), names);
    }

    private static string[] PedalTokenNames(string field) =>
        (string[])typeof(MainViewModel).GetField(field, BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null)!;

    [Fact]
    public void Tokens_ClampedResizeRaisesNoTokenNotifications()
    {
        MainViewModel vm = CreateVm();
        vm.WindowWidth = 1920;
        vm.WindowHeight = 1032;
        var names = new List<string>();
        vm.PropertyChanged += (_, e) => names.Add(e.PropertyName ?? string.Empty);

        vm.WindowWidth = 2560;
        Assert.DoesNotContain(nameof(vm.MenuWidth), names);
        Assert.DoesNotContain(nameof(vm.WheelIndicatorWidth), names);

        names.Clear();
        vm.WindowHeight = 1400;
        Assert.DoesNotContain(nameof(vm.GraphPanelHeight), names);
    }

    [Fact]
    public void QuantizedFactors_NotifyOnlyAtStepBoundaries()
    {
        // E22.2 D22-01: global quantization is 1/32. A width step stays inside
        // one quantum for 20px (640/32); height for 9.75px (312/32); token
        // notifications fire only when the quantized factor changes.
        MainViewModel vm = CreateVm();
        vm.WindowWidth = 1280;
        vm.WindowHeight = 720;
        var names = new List<string>();
        vm.PropertyChanged += (_, e) => names.Add(e.PropertyName ?? string.Empty);

        vm.WindowWidth = 1285; // raw factor*32 = 0.25 -> still quantum 0
        Assert.DoesNotContain(nameof(vm.MenuWidth), names);
        Assert.DoesNotContain(nameof(vm.WheelDiameter), names);

        names.Clear();
        vm.WindowWidth = 1290; // raw factor*32 = 0.5 -> quantum 1 (away from zero)
        Assert.Contains(nameof(vm.MenuWidth), names);
        Assert.Contains(nameof(vm.WheelDiameter), names);

        names.Clear();
        vm.WindowHeight = 722; // raw factor*32 ~= 0.205 -> still quantum 0
        Assert.DoesNotContain(nameof(vm.GraphPanelHeight), names);

        names.Clear();
        vm.WindowHeight = 725; // raw factor*32 ~= 0.513 -> quantum 1
        Assert.Contains(nameof(vm.GraphPanelHeight), names);
    }
}

/// <summary>E10: horizontal angle indicator fill math for arbitrary configured ranges.</summary>
public sealed class E10IndicatorTests
{
    private static MainViewModel CreateVm()
    {
        var settings = new AppSettings { Language = "ru", SelectedPage = "main" };
        var vm = TestVms.Create(
            new LocalizationService("ru"), "main",
            _ => settings.SelectedPage = _,
            lang => settings.Language = lang);
        vm.WindowWidth = 1920; // WidthFactor 1 -> indicator width 230, half 115
        return vm;
    }

    [Fact]
    public void Indicator_FillMath_540Range()
    {
        MainViewModel vm = CreateVm();
        vm.MotionRangeValue = 540;
        Assert.Equal(230, vm.WheelIndicatorWidth);

        vm.LiveAngleDegrees = 135;
        Assert.Equal(57.5, vm.AngleIndicatorRightWidth);
        Assert.Equal(0, vm.AngleIndicatorLeftWidth);

        vm.LiveAngleDegrees = 270;
        Assert.Equal(115, vm.AngleIndicatorRightWidth);

        vm.LiveAngleDegrees = -270;
        Assert.Equal(115, vm.AngleIndicatorLeftWidth);
        Assert.Equal(0, vm.AngleIndicatorRightWidth);

        vm.LiveAngleDegrees = 0;
        Assert.Equal(0, vm.AngleIndicatorLeftWidth);
        Assert.Equal(0, vm.AngleIndicatorRightWidth);
    }

    [Fact]
    public void Indicator_NotificationsOnAngleAndRangeChange()
    {
        MainViewModel vm = CreateVm();
        vm.MotionRangeValue = 540;
        var names = new List<string>();
        vm.PropertyChanged += (_, e) => names.Add(e.PropertyName ?? string.Empty);

        vm.LiveAngleDegrees = 135;
        Assert.Contains(nameof(vm.AngleIndicatorRightWidth), names);
        Assert.Contains(nameof(vm.AngleIndicatorLeftWidth), names);

        names.Clear();
        vm.MotionRangeValue = 720;
        Assert.Contains(nameof(vm.AngleIndicatorRightWidth), names);
    }

    [Fact]
    public void Indicator_CustomRangeAndNoRange()
    {
        MainViewModel vm = CreateVm();
        vm.MotionRangeValue = 180;
        vm.LiveAngleDegrees = 90;
        Assert.Equal(115, vm.AngleIndicatorRightWidth);

        vm.MotionRangeValue = 2700;
        vm.LiveAngleDegrees = 1350;
        Assert.Equal(115, vm.AngleIndicatorRightWidth);

        vm.MotionRangeValue = null;
        Assert.Equal(0, vm.AngleIndicatorLeftWidth);
        Assert.Equal(0, vm.AngleIndicatorRightWidth);
    }
}

/// <summary>E10 П-3/П-2: hidden-page gating, chunk publishing and exact rate.</summary>
public sealed class E10LiveValuesTests
{
    private static MainViewModel CreateVm()
    {
        var settings = new AppSettings { Language = "ru", SelectedPage = "main" };
        var vm = TestVms.Create(
            new LocalizationService("ru"), "main",
            _ => settings.SelectedPage = _,
            lang => settings.Language = lang);
        vm.MotionRangeValue = 540;
        return vm;
    }

    private static DeviceState State(short raw) => new()
    {
        FirmwareVersion = new FirmwareVersion(1, 26, 1, 1),
        IsRegistered = true,
        TorqueRaw = 5000,
        PositionRaw = raw,
    };

    [Fact]
    public void RefreshLiveValues_Hidden_RestoresFreshOnReturn()
    {
        MainViewModel vm = CreateVm();
        var t0 = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        int i = 0;
        Guid gen = Guid.NewGuid();
        void Feed(short raw, int count)
        {
            for (int k = 0; k < count; k++, i++)
            {
                vm.ApplyTelemetry(State(raw), t0.AddMilliseconds(2 * i), gen);
            }
        }

        Feed(5000, 100);
        vm.RefreshLiveValues();
        Assert.Equal(100, vm.GraphSamples!.Count);
        Assert.Equal(135, vm.LiveAngleDegrees);

        var firstChunk = vm.GraphSamples;
        Feed(-5000, 50);
        vm.SelectedPageKey = "effects";
        vm.RefreshLiveValues();
        Assert.Same(firstChunk, vm.GraphSamples);
        Assert.Equal(135, vm.LiveAngleDegrees);

        vm.SelectedPageKey = "diagnostics";
        vm.RefreshLiveValues();
        Assert.Same(firstChunk, vm.GraphSamples);
        Assert.Equal(135, vm.LiveAngleDegrees);
        Assert.NotEqual("—", vm.Diagnostics.TelemetryRateText);

        Feed(-5000, 25);
        vm.SetWindowMinimized(true);
        vm.SelectedPageKey = "main";
        vm.RefreshLiveValues();
        Assert.Same(firstChunk, vm.GraphSamples);
        Assert.Equal(135, vm.LiveAngleDegrees);

        vm.SetWindowMinimized(false);
        vm.RefreshLiveValues();
        Assert.Equal(75, vm.GraphSamples!.Count);
        Assert.Equal(-135, vm.LiveAngleDegrees);
    }

    [Fact]
    public void RefreshLiveValues_FutureTimestampDoesNotStarveLaterSamples()
    {
        // Re-audit A: newest must track the last enqueued sample (pre-E10 semantics),
        // not max-ever; a future-dated first sample must not prune all normal ones.
        MainViewModel vm = CreateVm();
        var t0 = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        Guid gen = Guid.NewGuid();
        vm.ApplyTelemetry(State(0), t0.AddSeconds(100), gen);
        for (int i = 0; i < 10; i++)
        {
            vm.ApplyTelemetry(State(5000), t0.AddMilliseconds(2 * i), gen);
        }

        vm.RefreshLiveValues();
        Assert.NotNull(vm.GraphSamples);
        Assert.Equal(11, vm.GraphSamples!.Count);
        Assert.Equal(135, vm.LiveAngleDegrees);
    }

    [Fact]
    public void RefreshLiveValues_RateIsExactRecentCount()
    {
        MainViewModel vm = CreateVm();
        var t0 = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        Guid gen = Guid.NewGuid();
        for (int i = 0; i < 500; i++)
        {
            vm.ApplyTelemetry(State(0), t0.AddMilliseconds(2 * i), gen);
        }

        vm.RefreshLiveValues();
        Assert.StartsWith("100", vm.Diagnostics.TelemetryRateText);
    }
}

/// <summary>E10 П-2/П-9/gear: graph chunk history, wheel cache invalidation, gear button.</summary>
[Collection("WpfSta")]
public sealed class E10VisualControlTests
{
    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, System.Windows.Threading.Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(ms),
        };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static int HistoryCount(FfbGraph graph) =>
        ((ICollection)graph.GetType().GetField("_history", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(graph)!).Count;

    private static void Render(FrameworkElement element, int w, int h)
    {
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(element);
    }

    [Fact]
    public void FfbGraph_ChunksAppendToHistory_AndNullClears()
    {
        StaTestHost.Run(() =>
        {
            var t0 = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
            FfbSample[] Chunk(int from, int count) =>
                Enumerable.Range(from, count).Select(i => new FfbSample(t0.AddMilliseconds(2 * i), i)).ToArray();

            var graph = new FfbGraph { Width = 400, Height = 90 };
            graph.Samples = Chunk(0, 5);
            Assert.Equal(5, HistoryCount(graph));
            graph.Samples = Chunk(5, 5);
            Assert.Equal(10, HistoryCount(graph));

            // Review B-1 regression: font-size changes (vertical resizes) must not wipe history.
            graph.LabelFontSize = 20;
            Assert.Equal(10, HistoryCount(graph));

            graph.Measure(new System.Windows.Size(400, 90));
            graph.Arrange(new System.Windows.Rect(0, 0, 400, 90));
            Render(graph, 400, 90);

            graph.Samples = null;
            Assert.Equal(0, HistoryCount(graph));
            Render(graph, 400, 90);
        });
    }

    [Fact]
    public void SteeringWheel_CacheRebuildsOnResourceColorChange()
    {
        StaTestHost.Run(() =>
        {
            var wheel = new SteeringWheel
            {
                Width = 354, Height = 354, Diameter = 354,
                AngleDegrees = 0, MotionRangeDegrees = 540,
            };
            wheel.Measure(new System.Windows.Size(354, 354));
            wheel.Arrange(new System.Windows.Rect(0, 0, 354, 354));
            // RenderTargetBitmap does not re-run OnRender for a disconnected element;
            // invoke it directly against a DrawingVisual context instead.
            static void RenderDirect(SteeringWheel w)
            {
                var dv = new System.Windows.Media.DrawingVisual();
                using DrawingContext dc = dv.RenderOpen();
                typeof(SteeringWheel).GetMethod("OnRender", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(w, [dc]);
            }

            RenderDirect(wheel);

            FieldInfo cacheField = typeof(SteeringWheel).GetField("_cache", BindingFlags.Instance | BindingFlags.NonPublic)!;
            object? before = cacheField.GetValue(wheel);
            Assert.NotNull(before);

            // Unchanged resources: same cache instance, frozen pens/brushes.
            RenderDirect(wheel);
            Assert.Same(before, cacheField.GetValue(wheel));
            var rimPen = (Pen)before!.GetType().GetProperty("Rim")!.GetValue(before)!;
            Assert.True(rimPen.IsFrozen);
            var hubBrush = (Brush)before.GetType().GetProperty("Hub")!.GetValue(before)!;
            Assert.True(hubBrush.IsFrozen);

            object? original = Application.Current!.Resources["BorderBrush"];
            try
            {
                Application.Current.Resources["BorderBrush"] = new SolidColorBrush(Colors.Red);
                wheel.AngleDegrees = 10;
                RenderDirect(wheel);
                Assert.NotSame(before, cacheField.GetValue(wheel));
            }
            finally
            {
                if (original is not null)
                {
                    Application.Current.Resources["BorderBrush"] = original;
                }
            }

            // Small-size (legacy) path still renders.
            wheel.Diameter = 100;
            wheel.Width = 100;
            wheel.Height = 100;
            wheel.Measure(new System.Windows.Size(100, 100));
            wheel.Arrange(new System.Windows.Rect(0, 0, 100, 100));
            RenderDirect(wheel);
        });
    }

    [Fact]
    public void SteeringWheel_ModeFollowsTargetDiameter_WhenHeightCapped()
    {
        StaTestHost.Run(() =>
        {
            static void RenderDirect(SteeringWheel w)
            {
                var dv = new System.Windows.Media.DrawingVisual();
                using DrawingContext dc = dv.RenderOpen();
                typeof(SteeringWheel).GetMethod("OnRender", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(w, [dc]);
            }

            static object? CacheOf(SteeringWheel w) =>
                typeof(SteeringWheel).GetField("_cache", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(w);

            // Main wheel: target diameter 354 but available height only 120 (<160).
            // Mode must follow the target diameter -> detailed cache is built.
            var main = new SteeringWheel
            {
                Width = 354, Height = 120, Diameter = 354,
                AngleDegrees = 0, MotionRangeDegrees = 540,
            };
            main.Measure(new System.Windows.Size(354, 120));
            main.Arrange(new System.Windows.Rect(0, 0, 354, 120));
            RenderDirect(main);
            Assert.NotNull(CacheOf(main));

            // About mini-wheel: target diameter 100 stays on legacy simple path.
            var mini = new SteeringWheel
            {
                Width = 100, Height = 100, Diameter = 100,
                AngleDegrees = 0, MotionRangeDegrees = 540,
            };
            mini.Measure(new System.Windows.Size(100, 100));
            mini.Arrange(new System.Windows.Rect(0, 0, 100, 100));
            RenderDirect(mini);
            Assert.Null(CacheOf(mini));
        });
    }

    [Fact]
    public void SteeringWheel_MarkerRotatesWithWheel()
    {
        StaTestHost.Run(() =>
        {
            static (double Cx, double Cy) MarkerCentroid(double angle)
            {
                var wheel = new SteeringWheel
                {
                    Width = 354, Height = 354, Diameter = 354,
                    AngleDegrees = angle, MotionRangeDegrees = 540,
                };
                var canvas = new System.Windows.Controls.Canvas { Width = 354, Height = 354 };
                canvas.Children.Add(wheel);
                canvas.Measure(new System.Windows.Size(354, 354));
                canvas.Arrange(new System.Windows.Rect(0, 0, 354, 354));
                var rtb = new RenderTargetBitmap(354, 354, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(canvas);

                int stride = 354 * 4;
                var pixels = new byte[stride * 354];
                var converted = new FormatConvertedBitmap(rtb, PixelFormats.Bgra32, null, 0);
                converted.CopyPixels(pixels, stride, 0);
                int limeCount = 0;
                double sumX = 0, sumY = 0;
                for (int y = 0; y < 354; y++)
                {
                    for (int x = 0; x < 354; x++)
                    {
                        int i = (y * 354 + x) * 4;
                        byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                        if (g > 200 && r > 110 && b < 90)
                        {
                            limeCount++;
                            sumX += x;
                            sumY += y;
                        }
                    }
                }

                Assert.True(limeCount > 100, $"angle={angle} marker pixels={limeCount}");
                return (sumX / limeCount, sumY / limeCount);
            }

            (double cx0, double cy0) = MarkerCentroid(0);
            Assert.InRange(cx0, 177 - 20, 177 + 20);
            Assert.True(cy0 < 45, $"angle0 marker centroid y={cy0:F1} (expected near top rim)");

            (double cx90, double cy90) = MarkerCentroid(90);
            Assert.True(cx90 > 310, $"angle90 marker centroid x={cx90:F1} (expected near right rim)");
            Assert.InRange(cy90, 177 - 25, 177 + 25);

            (double cx180, double cy180) = MarkerCentroid(180);
            Assert.InRange(cx180, 177 - 20, 177 + 20);
            Assert.True(cy180 > 310, $"angle180 marker centroid y={cy180:F1} (expected near bottom rim)");
        });
    }

    [Fact]
    public void TorqueButton_HasGearGeometryContent_AndPreservedSize()
    {
        StaTestHost.Run(() =>
        {
            var settings = new AppSettings { Language = "ru", SelectedPage = "main" };
            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(loc, "main", _ => settings.SelectedPage = _, _ => { });
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 720 };
            window.Show();
            Pump(400);

            Button? button = null;
            var stack = new Stack<DependencyObject>();
            stack.Push(window);
            while (stack.Count > 0)
            {
                DependencyObject node = stack.Pop();
                if (node is Button b && b.Name == "TorqueSettingsButton")
                {
                    button = b;
                }

                int count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++)
                {
                    stack.Push(VisualTreeHelper.GetChild(node, i));
                }
            }

            Assert.NotNull(button);
            Assert.Equal(36, button!.Width);
            Assert.Equal(36, button.Height);
            Canvas gear = Assert.IsType<Canvas>(button.Content);
            Assert.True(gear.Children.Count >= 3, $"gear children={gear.Children.Count}");
            Assert.Contains(gear.Children.OfType<System.Windows.Shapes.Path>(), p => p.Data is not null);
            Assert.Contains(gear.Children.OfType<System.Windows.Shapes.Ellipse>(), e => e.Width == 18);
            Assert.NotNull(button.ToolTip);
            // Standard system frame: minimum outer size includes non-client area
            // so that the client area stays at least 1280x720 DIP.
            Assert.True(window.MinWidth > 1280, $"MinWidth={window.MinWidth}");
            Assert.True(window.MinHeight > 720, $"MinHeight={window.MinHeight}");
            var client = (FrameworkElement)window.Content;
            Assert.True(client.ActualWidth >= 1278.5, $"client width={client.ActualWidth}");
            Assert.True(client.ActualHeight >= 718.5, $"client height={client.ActualHeight}");
            window.Close();
        });
    }

    [Fact]
    public void CalibrationPreview_AllCombos_CircleNotClipped()
    {
        StaTestHost.Run(() =>
        {
            foreach (string lang in new[] { "ru", "en" })
            foreach (bool gas in new[] { false, true })
            foreach (bool zero in new[] { true, false })
            {
                var loc = new LocalizationService(lang);
                var pedals = TestVms.CreatePedals(loc, null);
                var dialog = new CalibrationDialog(pedals, gas, zero);
                dialog.Show();
                Pump(250);
                typeof(CalibrationDialog).GetMethod("EnterPreview", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(dialog, null);
                Pump(100);
                dialog.UpdateLayout();

                var mark = (FrameworkElement)dialog.FindName("PreviewMark")!;
                var panel = (Grid)dialog.FindName("PreviewPanel")!;
                double rowH = panel.RowDefinitions[0].ActualHeight;
                Assert.True(rowH >= mark.ActualHeight + 4,
                    $"{lang} gas={gas} zero={zero}: circle row {rowH:F1} < mark {mark.ActualHeight:F1}+4");

                var rtb = new RenderTargetBitmap(540, 290, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(dialog);
                var converted = new FormatConvertedBitmap(rtb, PixelFormats.Bgra32, null, 0);
                int stride = 540 * 4;
                var pixels = new byte[stride * 290];
                converted.CopyPixels(pixels, stride, 0);
                int minX = int.MaxValue, maxX = 0, minY = int.MaxValue, maxY = 0, topRow = 0;
                for (int y = 0; y < 290; y++)
                {
                    for (int x = 0; x < 540; x++)
                    {
                        int i = (y * 540 + x) * 4;
                        byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                        if (g > 200 && r > 110 && b < 90)
                        {
                            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                            if (y < minY) { minY = y; topRow = 1; }
                            else if (y == minY) { topRow++; }
                            maxY = Math.Max(maxY, y);
                        }
                    }
                }

                int bboxW = maxX - minX + 1, bboxH = maxY - minY + 1;
                Assert.True(bboxW >= 98 && bboxH >= 98,
                    $"{lang} gas={gas} zero={zero}: lime bbox {bboxW}x{bboxH} (clipped circle was ~102x87 / ~102x65)");
                Assert.True(topRow <= 20,
                    $"{lang} gas={gas} zero={zero}: flat-cut top row width {topRow}px (tangent expected)");
                dialog.Close();
            }
        });
    }

    [Fact]
    public void CalibrationRefusedAndSaved_LayoutNotClipped()
    {
        StaTestHost.Run(() =>
        {
            foreach (PedalSaveOutcome outcome in new[] { PedalSaveOutcome.ProvenRefused, PedalSaveOutcome.Saved })
            {
                var loc = new LocalizationService("ru");
                var pedals = TestVms.CreatePedals(loc, null);
                var dialog = new CalibrationDialog(pedals, isGas: true, zeroKind: false);
                dialog.Show();
                Pump(250);
                MethodInfo enterPreview = typeof(CalibrationDialog).GetMethod("EnterPreview", BindingFlags.Instance | BindingFlags.NonPublic)!;
                MethodInfo enterOutcome = typeof(CalibrationDialog).GetMethod("EnterSavedOutcome", BindingFlags.Instance | BindingFlags.NonPublic)!;
                enterPreview.Invoke(dialog, null);
                enterOutcome.Invoke(dialog, [outcome]);
                Pump(100);
                dialog.UpdateLayout();

                var mark = (FrameworkElement)dialog.FindName("PreviewMark")!;
                var panel = (Grid)dialog.FindName("PreviewPanel")!;
                Assert.True(panel.RowDefinitions[0].ActualHeight >= mark.ActualHeight + 4,
                    $"gas-max {outcome}: row {panel.RowDefinitions[0].ActualHeight:F1} < mark {mark.ActualHeight:F1}+4");
                dialog.Close();
            }
        });
    }
}

/// <summary>E10 П-4: constant STREAM does not re-run session-state reconciliation; DATA does.</summary>
[Collection("WpfSta")]
public sealed class E10PedalsUiTests
{
    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, System.Windows.Threading.Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(ms),
        };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    [Fact]
    public void ConstantStream_SkipsSessionRefresh_DataRefreshes()
    {
        StaTestHost.Run(() =>
        {
            var transport = new FakePedalsTransport();
            var session = new PedalSession(transport, () => null, _ => { });
            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, null, 15.0, _ => { }, pedalsSession: session);
            session.Start();
            Assert.True(session.Connect("COM3"));
            FakePedalLink link = transport.LastLink!;
            link.Inject(PedalTestDataUi.FullData(axB: 1000));
            link.Inject("OK");
            Assert.Equal(PedalLinkState.Ready, session.State);
            Pump(300);

            int before = vm.Pedals.SessionStateRefreshCountForTests;
            for (int i = 0; i < 20; i++)
            {
                link.Inject(PedalTestDataUi.Stream(axB: 1000));
            }

            Pump(200);
            Assert.Equal(1000, vm.Pedals.Brake.Axis);
            Assert.Equal(before, vm.Pedals.SessionStateRefreshCountForTests);

            link.Inject(PedalTestDataUi.Stream(axB: 20000));
            Pump(200);
            Assert.Equal(20000, vm.Pedals.Brake.Axis);
            Assert.Equal(before, vm.Pedals.SessionStateRefreshCountForTests);

            // DATA snapshots are only handled while Version/Refreshing: drive the
            // session to Refreshing via ERR, settle, then deliver DATA.
            link.Inject("ERR timeout");
            Pump(200);
            int beforeData = vm.Pedals.SessionStateRefreshCountForTests;
            link.Inject(PedalTestDataUi.FullData(axB: 20000));
            Pump(200);
            Assert.True(vm.Pedals.SessionStateRefreshCountForTests > beforeData,
                $"expected session refresh after DATA, count={vm.Pedals.SessionStateRefreshCountForTests} before={beforeData}");
            session.Dispose();
        });
    }

    private static (MainViewModel Vm, PedalSession Session, FakePedalLink Link) MakeReady()
    {
        var transport = new FakePedalsTransport();
        var session = new PedalSession(transport, () => null, _ => { });
        var loc = new LocalizationService("ru");
        var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, null, 15.0, _ => { }, pedalsSession: session);
        session.Start();
        Assert.True(session.Connect("COM3"));
        FakePedalLink link = transport.LastLink!;
        link.Inject(PedalTestDataUi.FullData());
        link.Inject("OK");
        Assert.Equal(PedalLinkState.Ready, session.State);
        Pump(300);
        return (vm, session, link);
    }

    [Fact]
    public void MidFlightDeadzoneEdit_SurvivesIntermediateData_AppliedAfterReady()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, link) = MakeReady();
            int transitions = 0;
            vm.Pedals.Brake.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PedalChannelViewModel.ControlsEnabled)) transitions++;
            };
            vm.Pedals.Gas.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PedalChannelViewModel.ControlsEnabled)) transitions++;
            };
            Assert.Equal(2, vm.Pedals.Brake.Deadzone);

            vm.Pedals.Brake.Deadzone = 5;
            Thread.Sleep(500);
            session.ProcessTimersForTest();
            Assert.Equal(PedalLinkState.Changing, session.State);
            Pump(150);
            Assert.True(vm.Pedals.Brake.ControlsEnabled);
            Assert.Equal(0, transitions);

            // Newer edit while the SET is in flight: armed, not lost.
            vm.Pedals.Brake.Deadzone = 7;
            link.Inject("OK");
            Pump(100);
            Assert.Equal(PedalLinkState.Refreshing, session.State);
            link.Inject(PedalTestDataUi.FullData(dB: 5));
            Pump(150);
            Assert.Equal(PedalLinkState.Ready, session.State);
            // A2: confirming DATA for the previous SET must not roll the edit back.
            Assert.Equal(7, vm.Pedals.Brake.Deadzone);
            Assert.Equal(0, transitions);

            Thread.Sleep(500);
            session.ProcessTimersForTest();
            Assert.Contains(link.Written, w => w.StartsWith("SET dzB=7", StringComparison.Ordinal));
            link.Inject("OK");
            link.Inject(PedalTestDataUi.FullData(dB: 7));
            Pump(150);
            Assert.Equal(7, vm.Pedals.Brake.Deadzone);
            Assert.Equal(0, transitions);
            session.Dispose();
        });
    }

    [Fact]
    public void FailedWrite_ArmedEditDropped_DeviceTruthRestored()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, link) = MakeReady();
            vm.Pedals.Brake.Deadzone = 5;
            vm.Pedals.Gas.Deadzone = 3;
            Thread.Sleep(500);
            session.ProcessTimersForTest();
            Assert.Equal(PedalLinkState.Changing, session.State);
            Assert.Contains(link.Written, w => w.StartsWith("SET dzB=5 dzT=3", StringComparison.Ordinal));

            // Newer brake edit armed during the flight, then the SET fails.
            vm.Pedals.Brake.Deadzone = 7;
            link.Inject("ERR");
            Pump(150);
            Assert.Equal(PedalLinkState.Refreshing, session.State);
            link.Inject(PedalTestDataUi.FullData(dB: 2, dT: 0));
            Pump(200);
            Assert.Equal(PedalLinkState.Ready, session.State);
            // Controller truth restored for BOTH channels (A2 must not hide it
            // once the armed edit was dropped by the failure).
            Assert.Equal(2, vm.Pedals.Brake.Deadzone);
            Assert.Equal(0, vm.Pedals.Gas.Deadzone);

            Thread.Sleep(600);
            session.ProcessTimersForTest();
            Assert.Single(link.Written, w => w.StartsWith("SET dzB=", StringComparison.Ordinal));
            Assert.DoesNotContain(link.Written, w => w.Contains("dzB=7"));
            session.Dispose();
        });
    }

    [Fact]
    public void SelectCurveDuringFlight_PreservedAndApplied()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, link) = MakeReady();
            Assert.Equal(4, vm.Pedals.Brake.CurveMode);
            vm.Pedals.Brake.Deadzone = 5;
            Thread.Sleep(500);
            session.ProcessTimersForTest();
            Assert.Equal(PedalLinkState.Changing, session.State);

            // Tile click during flight: applied optimistically and queued, not lost.
            vm.Pedals.SelectCurveCommand.Execute("B2");
            Assert.Equal(2, vm.Pedals.Brake.CurveMode);

            link.Inject("OK");
            link.Inject(PedalTestDataUi.FullData(cB: 4, dB: 5));
            Pump(150);
            Assert.Equal(PedalLinkState.Ready, session.State);
            Assert.Equal(2, vm.Pedals.Brake.CurveMode);

            Thread.Sleep(500);
            session.ProcessTimersForTest();
            Assert.Contains(link.Written, w => w.Contains("curveB=2"));
            link.Inject("OK");
            link.Inject(PedalTestDataUi.FullData(cB: 2, dB: 5));
            Pump(150);
            Assert.Equal(2, vm.Pedals.Brake.CurveMode);
            session.Dispose();
        });
    }
}
