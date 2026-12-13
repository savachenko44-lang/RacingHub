using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;
using RacingPedals.Core;

namespace RacingHub.App.Tests;

/// <summary>
/// E11 stage 2/4/6: adaptive-token clamps at and beyond the control sizes,
/// placement edge cases (negative virtual origin, overlap boundary, DIP work
/// area smaller than the minimum window), corrupt-settings fallback and
/// repeated fake-session connect/dispose cycles. No hardware is touched.
/// </summary>
public sealed class E11GeometryTests
{
    private static MainViewModel CreateVm()
    {
        var settings = new AppSettings { Language = "ru", SelectedPage = "main" };
        return new MainViewModel(
            new LocalizationService("ru"), "main",
            _ => settings.SelectedPage = _,
            lang => settings.Language = lang);
    }

    [Fact]
    public void Tokens_ClampBelowAndAboveControlPoints()
    {
        MainViewModel vm = CreateVm();

        vm.WindowWidth = 800;
        vm.WindowHeight = 400;
        Assert.Equal(240, vm.MenuWidth);
        Assert.Equal(260, vm.WheelDiameter);
        Assert.Equal(138, vm.GraphPanelHeight);

        vm.WindowWidth = 4000;
        vm.WindowHeight = 3000;
        Assert.Equal(260, vm.MenuWidth);
        Assert.Equal(354, vm.WheelDiameter);
        Assert.Equal(216, vm.GraphPanelHeight);
    }

    [Fact]
    public void Tokens_IntermediateSizeInterpolates()
    {
        MainViewModel vm = CreateVm();
        vm.WindowWidth = 1600;
        vm.WindowHeight = 900;

        // WidthFactor = (1600-1280)/640 = 0.5; HeightFactor = (900-720)/312.
        Assert.Equal(250, vm.MenuWidth);
        Assert.Equal(183, vm.GraphPanelHeight);
    }

    [Fact]
    public void Placement_NegativeVirtualOrigin_UsableAndClampedInside()
    {
        var settings = new AppSettings
        {
            HasWindowPlacement = true,
            WindowLeft = -1800, WindowTop = 100, WindowWidth = 1280, WindowHeight = 720,
            WindowMaximized = false,
        };
        Assert.True(AppSettingsStore.IsPlacementUsable(settings, -1920, 0, 3840, 1080));

        var clamped = AppSettingsStore.ClampPlacement(
            left: -5000, top: -50, width: 800, height: 600,
            areaLeft: -1920, areaTop: 0, areaWidth: 3840, areaHeight: 1080,
            minWidth: 1280, minHeight: 720);
        Assert.Equal(-1920, clamped.Left);
        Assert.Equal(0, clamped.Top);
        Assert.Equal(1280, clamped.Width);
        Assert.Equal(720, clamped.Height);
    }

    [Fact]
    public void Placement_OverlapBoundary_IsExactly120x80()
    {
        AppSettings At(double left, double top) => new()
        {
            HasWindowPlacement = true,
            WindowLeft = left, WindowTop = top, WindowWidth = 1280, WindowHeight = 720,
        };

        // Overlap 120x80 is usable; one DIP less on either axis is not.
        Assert.True(AppSettingsStore.IsPlacementUsable(At(1800, 1000), 0, 0, 1920, 1080));
        Assert.False(AppSettingsStore.IsPlacementUsable(At(1801, 1000), 0, 0, 1920, 1080));
        Assert.False(AppSettingsStore.IsPlacementUsable(At(1800, 1001), 0, 0, 1920, 1080));
    }

    [Fact]
    public void Placement_DipAreaSmallerThanMinimum_KeepsRequestedSizeAndFirstLaunchFitsArea()
    {
        // 200% scale on a 1920x1080 panel leaves ~960x516 DIP of work area:
        // below the 1280x720 minimum, so clamp keeps the requested size
        // (documented limitation of the resolution x scale combination).
        var clamped = AppSettingsStore.ClampPlacement(
            left: 0, top: 0, width: 1280, height: 720,
            areaLeft: 0, areaTop: 0, areaWidth: 960, areaHeight: 516,
            minWidth: 1280, minHeight: 720);
        Assert.Equal((0.0, 0.0, 1280.0, 720.0), clamped);

        var first = AppSettingsStore.ComputeFirstLaunchPlacement(0, 0, 960, 516);
        Assert.Equal((0.0, 0.0, 960.0, 516.0), first);
    }

    [Fact]
    public void Settings_CorruptOrMissingFile_FallsBackToDefaults()
    {
        string missing = Path.Combine(Path.GetTempPath(), "racinghub-e11-missing-" + Guid.NewGuid().ToString("N") + ".json");
        Assert.Equal("ru", AppSettingsStore.Load(missing).Language);

        string corrupt = Path.Combine(Path.GetTempPath(), "racinghub-e11-corrupt-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(corrupt, "{ not json ");
            Assert.Equal("ru", AppSettingsStore.Load(corrupt).Language);
        }
        finally
        {
            if (File.Exists(corrupt))
            {
                File.Delete(corrupt);
            }
        }
    }

    [Fact]
    public void TelemetryBurst_5000Samples_PruneToGraphWindow()
    {
        MainViewModel vm = CreateVm();
        var state = new DeviceState
        {
            FirmwareVersion = new FirmwareVersion(1, 26, 1, 1),
            IsRegistered = true,
            PositionRaw = 0,
            TorqueRaw = 1000,
        };
        var t0 = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < 5000; i++)
        {
            vm.ApplyTelemetry(state, t0.AddMilliseconds(2 * i));
        }

        vm.RefreshLiveValues();
        Assert.Equal(5000, vm.GraphSamples!.Count);

        vm.ApplyTelemetry(state, t0.AddSeconds(31));
        vm.RefreshLiveValues();
        Assert.Single(vm.GraphSamples!);
    }

    [Fact]
    public void SessionCycles_FakeConnectDispose_StableSnapshots()
    {
        for (int i = 0; i < 25; i++)
        {
            var channel = new FakeHidChannel(registered: i % 2 == 0);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            Assert.True(session.Connect(), session.LastConnectError);
            Assert.NotNull(session.Snapshot);
            Assert.Equal(i % 2 == 0, session.Snapshot!.IsRegistered);
        }
    }
}

/// <summary>
/// E11 stage 2/5: full-page render matrix (RU/EN at 1280x720 and 1600x900)
/// saved under %TEMP%\RacingHubVerification-E11 for visual review, High
/// Contrast dictionary parity/rendering, and keyboard reachability of the
/// pedal curve editor (its OnKeyDown needs a focusable element).
/// </summary>
[Collection("WpfSta")]
public sealed class E11StaTests
{
    private static void PumpMs(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(ms),
        };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (object? child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dep)
            {
                if (dep is T typed)
                {
                    yield return typed;
                }

                foreach (T nested in Descendants<T>(dep))
                {
                    yield return nested;
                }
            }
        }
    }

    private static void RenderToPng(Window window, int w, int h, string path)
    {
        window.UpdateLayout();
        var target = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        target.Render(window);
        using var stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        encoder.Save(stream);
        Assert.True(new FileInfo(path).Length > 5000, $"render too small: {path}");
    }

    [Fact]
    public void ColorsHc_HasExactlySameKeysAsDarkColors()
    {
        StaTestHost.Run(() =>
        {
            _ = StaTestHost.EnsureApplication();
            var dark = Application.Current!.Resources.MergedDictionaries[0];
            var hc = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/RacingHub;component/Resources/ColorsHC.xaml", UriKind.Absolute),
            };

            string[] KeySet(ResourceDictionary dict) =>
                dict.Keys.Cast<object>().Select(k => k.ToString()!).Order().ToArray();

            Assert.Equal(KeySet(dark), KeySet(hc));
            Assert.All(hc.Keys.Cast<object>(), key => Assert.IsAssignableFrom<Brush>(hc[key]));
        });
    }

    [Fact]
    public void PedalCurveEditor_IsKeyboardFocusable_AndArrowKeyCommits()
    {
        StaTestHost.Run(() =>
        {
            int[] points = PedalProtocol.LinearPoints();
            var editor = new PedalCurveEditor
            {
                Width = 436,
                Height = 238,
                Points = points,
                CurveMode = PedalProtocol.UserCurve,
                CanEdit = true,
            };
            var window = new Window { Content = editor, Width = 460, Height = 270 };
            try
            {
                window.Show();
                PumpMs(200);
                window.UpdateLayout();

                Assert.True(editor.Focusable, "curve editor must be keyboard-focusable");
                Assert.True(editor.Focus());
                Assert.True(editor.IsKeyboardFocused);

                FieldInfo? field = typeof(PedalCurveEditor).GetField(
                    "_selectedIndex", BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.NotNull(field);
                field!.SetValue(editor, 4);

                (int Index, int Value)? committed = null;
                editor.PointCommitRequested = (index, value) =>
                {
                    committed = (index, value);
                    return true;
                };

                var key = new KeyEventArgs(
                    Keyboard.PrimaryDevice, PresentationSource.FromVisual(editor), 0, Key.Up)
                {
                    RoutedEvent = UIElement.KeyDownEvent,
                    Source = editor,
                };
                editor.RaiseEvent(key);

                Assert.Equal((4, points[4] + 1), committed);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void RenderMatrix_AllPagesRuEn_SavePngs()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E11");
            Directory.CreateDirectory(dir);
            string[] pages = ["main", "effects", "engineering", "periphery", "presets", "diagnostics", "about"];

            foreach (string lang in new[] { "ru", "en" })
            {
                foreach ((int w, int h) in new[] { (1280, 720), (1600, 900) })
                {
                    var loc = new LocalizationService(lang);
                    var vm = new MainViewModel(loc, "main", _ => { }, _ => { }, null, 15.0, _ => { });
                    var window = new MainWindow { DataContext = vm, Width = w, Height = h };
                    window.Show();
                    try
                    {
                        foreach (string page in pages)
                        {
                            vm.NavigateCommand.Execute(page);
                            PumpMs(250);
                            window.UpdateLayout();

                            // Footer Save button must stay inside the client area.
                            var save = Descendants<Button>(window)
                                .FirstOrDefault(b => Equals(b.Content, vm.SaveButtonText));
                            Assert.NotNull(save);
                            Point bottomRight = save!.TranslatePoint(
                                new Point(save.ActualWidth, save.ActualHeight), window);
                            Assert.True(bottomRight.Y <= h + 1 && bottomRight.X <= w + 1,
                                $"{lang} {page} {w}x{h}: save button at {bottomRight} outside window");

                            string file = $"e11-{lang}-{page}-{w}x{h}.png";
                            RenderToPng(window, w, h, Path.Combine(dir, file));
                        }
                    }
                    finally
                    {
                        window.Close();
                    }
                }
            }
        });
    }

    [Fact]
    public void HcRender_MainAndEffects_SavePngs()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E11");
            Directory.CreateDirectory(dir);
            // Real HC startup merges ColorsHC instead of Colors at application
            // level (App.xaml.cs), so swap the app-level dictionary source for
            // the duration of this test and restore it afterwards. A
            // window-local merged dictionary cannot override brushes already
            // captured by application-level styles.
            var app = StaTestHost.EnsureApplication();
            ResourceDictionary colorsDict = app.Resources.MergedDictionaries[0];
            Uri? originalSource = colorsDict.Source;
            colorsDict.Source = new Uri(
                "pack://application:,,,/RacingHub;component/Resources/ColorsHC.xaml", UriKind.Absolute);

            var loc = new LocalizationService("ru");
            var vm = new MainViewModel(loc, "main", _ => { }, _ => { }, null, 15.0, _ => { });
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 720 };
            window.Show();
            try
            {
                foreach (string page in new[] { "main", "effects" })
                {
                    vm.NavigateCommand.Execute(page);
                    PumpMs(300);
                    RenderToPng(window, 1280, 720, Path.Combine(dir, $"e11-hc-{page}-1280x720.png"));
                }

                // At least one text element must resolve its foreground from the
                // HC dictionary (system WindowText color), not the dark theme.
                Color systemText = SystemColors.WindowTextColor;
                bool found = Descendants<TextBlock>(window).Any(tb =>
                    tb.Foreground is SolidColorBrush brush && brush.Color == systemText);
                Assert.True(found, "no TextBlock resolved foreground from ColorsHC");
            }
            finally
            {
                window.Close();
                colorsDict.Source = originalSource;
            }
        });
    }
}
