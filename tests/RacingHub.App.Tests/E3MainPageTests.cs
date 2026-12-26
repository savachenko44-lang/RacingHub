using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Windows.Threading;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;

namespace RacingHub.App.Tests;

/// <summary>E3 Main page: raster wheel, rotation range, quick preset list,
/// full-width FFB graph, removals, localization and High Contrast.</summary>
[Collection("WpfSta")]
public sealed class E3MainPageTests
{
    private static void PumpMs(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(ms),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static MainViewModel CreateVm(string lang = "ru")
    {
        var settings = new AppSettings { Language = lang, SelectedPage = "main" };
        return TestVms.Create(
            new LocalizationService(lang),
            "main",
            selected => settings.SelectedPage = selected,
            language => settings.Language = language);
    }

    private static T? FindByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is FrameworkElement fe && fe.FindName(name) is T byName)
        {
            return byName;
        }

        if (root is T candidate && candidate.Name == name)
        {
            return candidate;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            T? found = FindByName<T>(VisualTreeHelper.GetChild(root, i), name);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (T nested in Descendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    private static Rect BoundsIn(FrameworkElement element, Visual ancestor)
    {
        GeneralTransform transform = element.TransformToAncestor(ancestor);
        return transform.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    }

    private static void InvokeButton(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        var invoke = (IInvokeProvider)peer.GetPattern(PatternInterface.Invoke);
        Assert.NotNull(invoke);
        invoke!.Invoke();
    }

    /// <summary>E7: real-OS cursor tests need an interactive desktop and a
    /// fully visible, active window. In headless/non-interactive sessions or
    /// when another window covers the target, the test is skipped explicitly
    /// instead of moving the cursor to an unrelated desktop point.</summary>
    private static void RequireInteractiveWindow(Window window)
    {
        if (!Environment.UserInteractive)
        {
            Assert.Skip("Real-cursor test skipped: non-interactive desktop session.");
        }

        if (PresentationSource.FromVisual(window)?.CompositionTarget is null)
        {
            Assert.Fail("Real-cursor test requires a composed visible window.");
        }

        double left = window.Left;
        double top = window.Top;
        double width = window.ActualWidth;
        double height = window.ActualHeight;
        double screenLeft = SystemParameters.VirtualScreenLeft;
        double screenTop = SystemParameters.VirtualScreenTop;
        double screenRight = screenLeft + SystemParameters.VirtualScreenWidth;
        double screenBottom = screenTop + SystemParameters.VirtualScreenHeight;
        if (left < screenLeft || top < screenTop || left + width > screenRight || top + height > screenBottom)
        {
            Assert.Skip("Real-cursor test skipped: window does not fit the virtual screen bounds.");
        }

        UiTestSupport.EnsureRealInputForeground(window);
    }

    private static void TypeText(UIElement target, string text)
    {
        var composition = new TextComposition(InputManager.Current, target, text);
        TextCompositionManager.StartComposition(composition);
    }

    [Fact]
    public void MainPage_Layout_At1280x720_RasterWheelRangeListAndFullWidthGraph()
    {
        StaTestHost.Run(() =>
        {
            var vm = CreateVm("ru");
            var window = new MainWindow { DataContext = vm };
            try
            {
                window.Show();
                PumpMs(150);
                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
                PumpMs(300);

                MainPage page = Descendants<MainPage>(window).Single();
                var wheel = (WheelImage?)page.FindName("MainWheelImage");
                var rangeField = (SliderField?)page.FindName("MainMotionRangeField");
                var list = (ItemsControl?)page.FindName("QuickPresetItems");
                var graph = (FfbGraph?)page.FindName("MainFfbGraph");
                var center = (Button?)page.FindName("CenterButton");
                Assert.NotNull(wheel);
                Assert.NotNull(rangeField);
                Assert.NotNull(list);
                Assert.NotNull(graph);
                Assert.NotNull(center);
                Assert.NotNull(wheel!.Source);

                Assert.Equal(wheel.ActualWidth, wheel.ActualHeight, 1);
                Assert.True(wheel.ActualWidth > 200, $"wheel diameter {wheel.ActualWidth}");
                Assert.IsType<RotateTransform>(wheel.RenderTransform);
                Assert.Equal(new Point(0.5, 0.5), wheel.RenderTransformOrigin);

                Rect pageBounds = new(0, 0, page.ActualWidth, page.ActualHeight);
                Rect wheelBounds = BoundsIn(wheel, page);
                Rect rangeBounds = BoundsIn(rangeField!, page);
                Rect centerBounds = BoundsIn(center!, page);
                Rect graphBounds = BoundsIn(graph!, page);
                Assert.True(pageBounds.Contains(wheelBounds), $"wheel outside page: {wheelBounds}");
                Assert.True(pageBounds.Contains(rangeBounds), $"range outside page: {rangeBounds}");
                Assert.True(pageBounds.Contains(graphBounds), $"graph outside page: {graphBounds}");
                Assert.True(rangeBounds.Top >= wheelBounds.Bottom - 1, "range must be below the wheel");
                Assert.True(centerBounds.Left > wheelBounds.Left + wheelBounds.Width * 0.5,
                    "angle/center block must be to the right of the wheel");
                Assert.True(graphBounds.Top > rangeBounds.Bottom, "graph must be below the upper area");
                Assert.True(graphBounds.Width > page.ActualWidth * 0.85,
                    $"graph must span the lower area width ({graphBounds.Width} of {page.ActualWidth})");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void WheelImage_PositiveAngleRotatesClockwise_AndTelemetryDoesNotRecreateSource()
    {
        StaTestHost.Run(() =>
        {
            var wheel = new WheelImage
            {
                Width = 260,
                Height = 260,
                TargetDiameter = 260,
                MotionRangeDegrees = 540,
                AngleDegrees = 0,
            };
            var host = new Window
            {
                Width = 300,
                Height = 300,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                Content = wheel,
            };
            try
            {
                host.Show();
                PumpMs(200);
                var rotate = Assert.IsType<RotateTransform>(wheel.RenderTransform);
                Assert.Equal(new Point(0.5, 0.5), wheel.RenderTransformOrigin);
                object? source = wheel.Source;
                Assert.NotNull(source);
                double width = wheel.ActualWidth;
                double height = wheel.ActualHeight;

                (double cx, double cy) BlueCentroid()
                {
                    wheel.UpdateLayout();
                    var rtb = new RenderTargetBitmap(260, 260, 96, 96, PixelFormats.Pbgra32);
                    rtb.Render(wheel);
                    int stride = 260 * 4;
                    var pixels = new byte[stride * 260];
                    var converted = new FormatConvertedBitmap(rtb, PixelFormats.Bgra32, null, 0);
                    converted.CopyPixels(pixels, stride, 0);
                    double sumX = 0, sumY = 0;
                    int count = 0;
                    for (int y = 0; y < 260; y++)
                    {
                        for (int x = 0; x < 260; x++)
                        {
                            int i = (y * 260 + x) * 4;
                            byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2], a = pixels[i + 3];
                            if (a > 200 && b > 170 && b > r + 70 && g > 50)
                            {
                                sumX += x;
                                sumY += y;
                                count++;
                            }
                        }
                    }

                    Assert.True(count > 50, $"blue marker pixels={count}");
                    return (sumX / count, sumY / count);
                }

                (double cx0, double cy0) = BlueCentroid();
                Assert.InRange(cx0, 110, 150);
                Assert.True(cy0 < 80, $"angle 0 blue marker must be at the top, y={cy0:F1}");

                wheel.AngleDegrees = 90;
                PumpMs(50);
                Assert.Equal(90, rotate.Angle, 3);
                Assert.Same(source, wheel.Source);
                Assert.Equal(width, wheel.ActualWidth, 3);
                Assert.Equal(height, wheel.ActualHeight, 3);

                (double cx90, double cy90) = BlueCentroid();
                Assert.True(cx90 > 180, $"positive 90° must rotate clockwise to the right, x={cx90:F1}");
                Assert.InRange(cy90, 110, 150);

                // Same decoded size reuses the cached bitmap; another control does
                // not force a decode/recreate of this image.
                var second = new WheelImage { Width = 260, Height = 260, TargetDiameter = 260 };
                second.Measure(new Size(260, 260));
                second.Arrange(new Rect(0, 0, 260, 260));
                var sourceField = typeof(WheelImage).GetMethod("UpdateDecodedSource",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                sourceField.Invoke(second, new object?[] { null });
                Assert.Same(source, second.Source);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void WheelImage_SingleInitialDecode_AngleDoesNotDecode_AndCacheIsBoundedLru()
    {
        StaTestHost.Run(() =>
        {
            WheelImage.ResetDecodeCacheForTests();
            var wheel = new WheelImage
            {
                Width = 260,
                Height = 260,
                TargetDiameter = 260,
                MotionRangeDegrees = 540,
            };
            wheel.Measure(new Size(260, 260));
            wheel.Arrange(new Rect(0, 0, 260, 260));
            Assert.Equal(0, WheelImage.DecodedCountForTests);

            var host = new Window
            {
                Width = 300,
                Height = 300,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                Content = wheel,
            };
            try
            {
                host.Show();
                PumpMs(250);
                int afterShow = WheelImage.DecodedCountForTests;
                Assert.Equal(1, afterShow);
                object? source = wheel.Source;
                Assert.NotNull(source);

                wheel.AngleDegrees = 90;
                wheel.AngleDegrees = -90;
                wheel.AngleDegrees = 45;
                PumpMs(80);
                Assert.Equal(afterShow, WheelImage.DecodedCountForTests);
                Assert.Same(source, wheel.Source);

                // Same decoded bucket: reuse, no extra decode.
                wheel.Width = 300;
                wheel.Height = 300;
                PumpMs(100);
                Assert.Equal(afterShow, WheelImage.DecodedCountForTests);

                // Distinct buckets populate the bounded LRU cache (max 8).
                foreach (double size in new[] { 400.0, 500.0, 600.0, 700.0, 800.0, 900.0, 1000.0, 1100.0 })
                {
                    wheel.Width = size;
                    wheel.Height = size;
                    PumpMs(60);
                }

                Assert.True(WheelImage.CachedFrameCountForTests <= 8,
                    $"decoded cache grew to {WheelImage.CachedFrameCountForTests}");
                Assert.True(WheelImage.DecodedCountForTests <= 1 + 8,
                    $"unexpected decode count {WheelImage.DecodedCountForTests}");
            }
            finally
            {
                host.Close();
                WheelImage.ResetDecodeCacheForTests();
            }
        });
    }

    [Fact]
    public void MainPage_RemovedElementsAbsent_AndDisconnectedStateNeutral()
    {
        StaTestHost.Run(() =>
        {
            var vm = CreateVm("en");
            var page = new MainPage { DataContext = vm };
            var window = new Window { Content = page, Width = 1100, Height = 800 };
            try
            {
                window.Show();
                PumpMs(250);

                Assert.Empty(Descendants<ComboBox>(page));
                Assert.DoesNotContain(Descendants<Button>(page), b => (b.Content as string) is "360°" or "540°" or "720°" or "900°");
                Assert.Null(page.FindName("TorqueSettingsButton"));
                Assert.Null(page.FindName("MotionRangeTextBox"));
                Assert.DoesNotContain(Descendants<SteeringWheel>(page), _ => true);
                Assert.Single(Descendants<SliderField>(page));

                var loc = vm.Loc;
                Assert.DoesNotContain(Descendants<TextBlock>(page), t => t.Text == loc["Page_Main_TotalFfb"]);
                Assert.DoesNotContain(Descendants<TextBlock>(page), t => t.Text == loc["Page_Main_PowerLimit"]);

                var range = (SliderField?)page.FindName("MainMotionRangeField");
                var center = (Button?)page.FindName("CenterButton");
                Assert.NotNull(range);
                Assert.NotNull(center);
                Assert.False(range!.IsEnabled);
                Assert.False(center!.IsEnabled);
                Assert.Contains(Descendants<TextBlock>(range), t => t.Text == "—" && t.Visibility == Visibility.Visible);

                var customState = (Border?)page.FindName("QuickCustomState");
                Assert.NotNull(customState);
                Assert.Equal(Visibility.Visible, customState!.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MainPage_EmptyList_ShowsMessage_AndManageLinkNavigatesToProfiles()
    {
        StaTestHost.Run(() =>
        {
            var vm = CreateVm("en");
            var window = new MainWindow { DataContext = vm };
            try
            {
                window.Show();
                PumpMs(150);
                vm.NavigateCommand.Execute("main");
                PumpMs(300);

                MainPage page = Descendants<MainPage>(window).Single();
                TextBlock empty = Descendants<TextBlock>(page).Single(t => t.Text == vm.Loc["Page_Main_NoPresets"]);
                Assert.Equal(Visibility.Visible, empty.Visibility);

                // Even after the session-local Profiles tab was switched to Games,
                // the Main link opens Profiles → Presets explicitly.
                vm.NavigateCommand.Execute("profiles");
                vm.SelectProfilesTabCommand.Execute("games");
                vm.NavigateCommand.Execute("main");
                PumpMs(200);
                var manage = (Button?)page.FindName("ManagePresetsButton");
                Assert.NotNull(manage);
                InvokeButton(manage!);
                PumpMs(200);
                Assert.Equal("profiles", vm.SelectedPageKey);
                Assert.Equal("presets", vm.ProfilesTab);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MainPage_LongPresetName_TrimsWithTooltip_AndNoActiveTextDuplication()
    {
        StaTestHost.Run(() =>
        {
            var vm = CreateVm("en");
            string longName = "Endurance Prototype Championship Setup With A Very Long Preset Name 2026";
            var preset = DevicePreset.Create(Guid.NewGuid(), longName,
                [new PresetFieldValue(FFBeast.Core.Protocol.FieldId.TotalEffectStrength, 42)]);
            vm.Presets.ReplacePresets([preset], selectId: null);
            var page = new MainPage { DataContext = vm };
            var window = new Window { Content = page, Width = 1100, Height = 800 };
            try
            {
                window.Show();
                PumpMs(250);

                TextBlock row = Descendants<TextBlock>(page).Single(t => t.Text == longName);
                Assert.Equal(TextTrimming.CharacterEllipsis, row.TextTrimming);
                Assert.Equal(longName, row.ToolTip);
                Assert.DoesNotContain(Descendants<TextBlock>(page), t => t.Text == "Matches base");
                Assert.DoesNotContain(Descendants<TextBlock>(page), t => t.Text == "Совпадает с базой");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData("ru", "Центрировать", "Диапазон вращения", "Текущий угол")]
    [InlineData("en", "Center", "Rotation range", "Current angle")]
    public void MainPage_Localization_UsesApprovedLabels(
        string lang, string center, string range, string angle)
    {
        StaTestHost.Run(() =>
        {
            var vm = CreateVm(lang);
            var page = new MainPage { DataContext = vm };
            var window = new Window { Content = page, Width = 1100, Height = 800 };
            try
            {
                window.Show();
                PumpMs(250);

                var texts = Descendants<TextBlock>(page).Select(t => t.Text).ToHashSet();
                Assert.Contains(center, texts);
                Assert.Contains(range, texts);
                Assert.Contains(angle, texts);
                Assert.DoesNotContain("🔒", texts);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MainPage_MotionRangeBox_RealMouseHitAndKeyboardEntry_UpdatesSliderAndDevice()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { }, session);
            Assert.True(Task.Run(() => session.Connect()).Result);
            var connectFrame = new DispatcherFrame();
            var connectTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(40),
            };
            connectTimer.Tick += (_, _) =>
            {
                if (vm.IsDeviceConnected || DateTime.UtcNow > DateTime.MaxValue)
                {
                    connectTimer.Stop();
                    connectFrame.Continue = false;
                }
            };
            connectTimer.Start();
            var connectDeadline = DateTime.UtcNow.AddSeconds(10);
            while (!vm.IsDeviceConnected && DateTime.UtcNow < connectDeadline)
            {
                PumpMs(50);
            }
            Assert.True(vm.IsDeviceConnected, "device connected");

            var window = new MainWindow
            {
                DataContext = vm,
                Width = 1280,
                Height = 720,
                Left = 100,
                Top = 100,
                WindowStartupLocation = WindowStartupLocation.Manual,
            };
            try
            {
                window.Show();
                PumpMs(500);
                MainPage page = Descendants<MainPage>(window).Single();
                var field = (SliderField?)page.FindName("MainMotionRangeField");
                Assert.NotNull(field);
                var box = (NumericValueBox?)FindByName<NumericValueBox>(field!, "ValueTextBox");
                var slider = (Slider?)FindByName<Slider>(field!, "ValueSlider");
                Assert.NotNull(box);
                Assert.NotNull(slider);
                Assert.True(box!.IsVisible, "numeric box must be visible while connected");
                Assert.True(box.IsEnabled, "numeric box must be editable while connected");
                box.UpdateLayout();
                Assert.True(box.ActualWidth > 20 && box.ActualHeight > 20,
                    $"numeric box size {box.ActualWidth}x{box.ActualHeight}");

                Point center = box.TranslatePoint(new Point(box.ActualWidth / 2, box.ActualHeight / 2), window);
                HitTestResult? hit = VisualTreeHelper.HitTest(window, center);
                Assert.NotNull(hit);
                DependencyObject? hitNode = hit!.VisualHit;
                bool descendsFromBox = false;
                for (DependencyObject? node = hitNode; node is not null; node = VisualTreeHelper.GetParent(node))
                {
                    if (ReferenceEquals(node, box))
                    {
                        descendsFromBox = true;
                        break;
                    }
                }

                Assert.True(descendsFromBox,
                    $"numeric box centre hit {hitNode?.GetType().Name ?? "null"} instead of box {box.Name}");

                // Real OS left click at the box centre must give keyboard focus.
                RequireInteractiveWindow(window);
                Point screenCenter = box.PointToScreen(new Point(box.ActualWidth / 2, box.ActualHeight / 2));
                UiTestSupport.RealLeftClick(window, screenCenter);
                UiTestSupport.PumpUntil(() => box.IsKeyboardFocused, "real mouse click focuses numeric box", 3000);
                Assert.True(box.IsKeyboardFocused,
                    $"real mouse click did not focus numeric box (active={window.IsActive}, point={screenCenter}, focused={Keyboard.FocusedElement?.GetType().Name})");
                Assert.Equal(box.Text.Length, box.SelectionLength);

                // Keyboard text input + Enter commits through the real UI binding.
                TypeText(box, "720");
                PumpMs(100);
                Assert.Equal("720", box.Text);
                box.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(box), 0, Key.Enter)
                {
                    RoutedEvent = UIElement.KeyDownEvent,
                    Source = box,
                });
                PumpMs(300);
                Assert.Equal(720, vm.Effects.MotionRange);
                Assert.Equal(720, slider!.Value);
                Assert.False(box.IsKeyboardFocused, "Enter must release keyboard focus");
                Assert.Equal(0, box.SelectionLength);

                static void PumpUntilCondition(Func<bool> condition, int timeoutMs = 5000)
                {
                    var frame = new DispatcherFrame();
                    var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                    var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
                    {
                        Interval = TimeSpan.FromMilliseconds(40),
                    };
                    timer.Tick += (_, _) =>
                    {
                        if (condition() || DateTime.UtcNow > deadline)
                        {
                            timer.Stop();
                            frame.Continue = false;
                        }
                    };
                    timer.Start();
                    Dispatcher.PushFrame(frame);
                    Assert.True(condition(), "timed out waiting for condition");
                }

                PumpUntilCondition(() => channel.SentWrites.Any(w =>
                    w.Field == FFBeast.Core.Protocol.FieldId.MotionRange && w.Value == 720));

                // Slider -> box sync stays live after the manual commit.
                slider.Value = 600;
                PumpMs(200);
                Assert.Equal("600", box.Text);
                Assert.Equal(600, vm.Effects.MotionRange);
                PumpUntilCondition(() => channel.SentWrites.Any(w =>
                    w.Field == FFBeast.Core.Protocol.FieldId.MotionRange && w.Value == 600));

                // Out-of-range typed input is rejected (no value change).
                UiTestSupport.RealLeftClick(window, box.PointToScreen(new Point(box.ActualWidth / 2, box.ActualHeight / 2)));
                UiTestSupport.PumpUntil(() => box.IsKeyboardFocused, "box refocuses for the second edit", 3000);
                Assert.True(box.IsKeyboardFocused, "box must refocus for the second edit");
                box.SelectAll();
                TypeText(box, "9999");
                PumpMs(100);
                Assert.Equal(600, vm.Effects.MotionRange);

                // Valid edit committed by focus loss updates VM and slider.
                box.SelectAll();
                TypeText(box, "540");
                PumpMs(100);
                box.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent) { Source = box });
                PumpMs(200);
                Assert.Equal(540, vm.Effects.MotionRange);
                Assert.Equal(540, slider.Value);
                Assert.Equal("540", box.Text);
                PumpUntilCondition(() => channel.SentWrites.Any(w =>
                    w.Field == FFBeast.Core.Protocol.FieldId.MotionRange && w.Value == 540));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MainPage_MotionRangeBox_FreeCardClick_CommitsOnce_AndClearsFocus()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { }, session);
            Assert.True(Task.Run(() => session.Connect()).Result);
            var connectDeadline = DateTime.UtcNow.AddSeconds(10);
            while (!vm.IsDeviceConnected && DateTime.UtcNow < connectDeadline)
            {
                PumpMs(50);
            }
            Assert.True(vm.IsDeviceConnected, "device connected");

            var window = new MainWindow
            {
                DataContext = vm,
                Width = 1280,
                Height = 720,
                Left = 100,
                Top = 100,
                WindowStartupLocation = WindowStartupLocation.Manual,
            };
            try
            {
                window.Show();
                PumpMs(400);
                RequireInteractiveWindow(window);
                MainPage page = Descendants<MainPage>(window).Single();
                var field = (SliderField?)page.FindName("MainMotionRangeField");
                var wheelCard = (ContentControl?)page.FindName("WheelCard");
                var presetCard = (ContentControl?)page.FindName("PresetCard");
                Assert.NotNull(field);
                Assert.NotNull(wheelCard);
                Assert.NotNull(presetCard);
                var box = (NumericValueBox?)FindByName<NumericValueBox>(field!, "ValueTextBox");
                Assert.NotNull(box);
                Assert.True(box!.IsVisible && box.IsEnabled,
                    $"box visibility={box.IsVisible} enabled={box.IsEnabled} connected={vm.IsDeviceConnected} editable={vm.Effects.MotionRangeEditable}");
                Assert.True(box.ActualWidth > 20 && box.ActualHeight > 20,
                    $"box size {box.ActualWidth}x{box.ActualHeight}");

                static void PumpUntil(Func<bool> condition, string what, int timeoutMs = 5000)
                {
                    var frame = new DispatcherFrame();
                    var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
                    {
                        Interval = TimeSpan.FromMilliseconds(40),
                    };
                    var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                    timer.Tick += (_, _) =>
                    {
                        if (condition() || DateTime.UtcNow > deadline)
                        {
                            timer.Stop();
                            frame.Continue = false;
                        }
                    };
                    timer.Start();
                    Dispatcher.PushFrame(frame);
                    Assert.True(condition(), $"timed out waiting for: {what}");
                }

                int MotionWriteCount(long value) => channel.SentWrites.Count(w =>
                    w.Field == FFBeast.Core.Protocol.FieldId.MotionRange && w.Value == value);

                void FocusAndType(string text)
                {
                    UiTestSupport.EnsureRealInputForeground(window);
                    box!.UpdateLayout();
                    Point localCenter = new(box.ActualWidth / 2, box.ActualHeight / 2);
                    HitTestResult? hit = VisualTreeHelper.HitTest(window,
                        box.TranslatePoint(localCenter, window));
                    Assert.NotNull(hit);
                    bool descends = false;
                    for (DependencyObject? n = hit!.VisualHit; n is not null; n = VisualTreeHelper.GetParent(n))
                    {
                        if (ReferenceEquals(n, box))
                        {
                            descends = true;
                            break;
                        }
                    }

                    Assert.True(descends,
                        $"box centre hit {hit.VisualHit?.GetType().Name} instead of box before typing {text}");
                    UiTestSupport.RealLeftClick(window, box.PointToScreen(localCenter));
                    UiTestSupport.PumpUntil(() => box.IsKeyboardFocused, $"box focused before typing {text}", 3000);
                    Assert.True(box.IsKeyboardFocused,
                        $"box not focused before typing {text} (active={window.IsActive}, focused={Keyboard.FocusedElement?.GetType().Name}, point={box.PointToScreen(localCenter)})");
                    TypeText(box, text);
                    UiTestSupport.PumpUntil(() => box.Text == text, $"box text '{text}'", 2000);
                    Assert.Equal(text, box.Text);
                }

                void RealClickFreeCardArea(ContentControl card)
                {
                    card.UpdateLayout();
                    Point screen = card.PointToScreen(new Point(card.ActualWidth - 30, 18));
                    UiTestSupport.RealLeftClick(window, screen);
                }

                // Free area of the current card (left/wheel card).
                FocusAndType("720");
                RealClickFreeCardArea(wheelCard!);
                PumpUntil(() => vm.Effects.MotionRange == 720 && MotionWriteCount(720) == 1,
                    "value 720 committed by current-card click");
                Assert.False(box!.IsKeyboardFocused, "focus must leave the box after current-card click");
                PumpMs(1800); // beyond the edit debounce: no duplicate/delayed write
                Assert.Equal(1, MotionWriteCount(720));

                // Free area of the neighbouring card (right/presets card, ScrollViewer area).
                FocusAndType("600");
                RealClickFreeCardArea(presetCard!);
                PumpUntil(() => vm.Effects.MotionRange == 600 && MotionWriteCount(600) == 1,
                    "value 600 committed by neighbouring-card click");
                Assert.False(box.IsKeyboardFocused, "focus must leave the box after neighbouring-card click");
                Assert.Equal("600", box.Text);
                PumpMs(1800);
                Assert.Equal(1, MotionWriteCount(600));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData("ru")]
    [InlineData("en")]
    public void MainPage_InlineRotationRange_AlignsLabelSliderFieldOnOneRow_WithUsableTrack(string lang)
    {
        StaTestHost.Run(() =>
        {
            var vm = CreateVm(lang);
            var window = new MainWindow { DataContext = vm };
            try
            {
                window.Show();
                PumpMs(150);
                window.Width = window.MinWidth;
                window.Height = window.MinHeight;
                PumpMs(300);

                MainPage page = Descendants<MainPage>(window).Single();
                var field = (SliderField?)page.FindName("MainMotionRangeField");
                Assert.NotNull(field);
                Assert.True(field!.InlineLabel);
                Assert.Equal(140, field.LabelColumnWidth);
                var slider = (Slider?)FindByName<Slider>(field, "ValueSlider");
                Assert.NotNull(slider);
                TextBlock label = Descendants<TextBlock>(field).Single(t => t.Text == vm.Loc["Page_Main_RotationRange"]);
                TextBlock dash = Descendants<TextBlock>(field).Single(t => t.Text == "—" && t.Visibility == Visibility.Visible);
                Assert.Equal(vm.FooterFontSize, label.FontSize, 3);
                Assert.Equal(
                    ((SolidColorBrush)Application.Current!.FindResource("SecondaryTextBrush")).Color,
                    ((SolidColorBrush)label.Foreground).Color);

                Rect labelBounds = BoundsIn(label, page);
                Rect sliderBounds = BoundsIn(slider!, page);
                Rect dashBounds = BoundsIn(dash, page);
                Assert.True(labelBounds.Right <= sliderBounds.Left + 1, "slider must follow the label column");
                Assert.InRange(sliderBounds.Left - labelBounds.Right, 12, 16);
                Assert.True(sliderBounds.Right <= dashBounds.Left + 1, "value column must follow the slider");
                double labelCenter = labelBounds.Top + labelBounds.Height / 2;
                double sliderCenter = sliderBounds.Top + sliderBounds.Height / 2;
                double fieldCenter = dashBounds.Top + dashBounds.Height / 2;
                Assert.InRange(Math.Abs(labelCenter - sliderCenter), 0, 2.5);
                Assert.InRange(Math.Abs(sliderCenter - fieldCenter), 0, 2.5);
                Assert.True(slider!.ActualWidth >= 180,
                    $"slider width {slider.ActualWidth} at 1280x720 ({lang})");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void SliderField_InlineVariant_AlignsColumnsAcrossParameterGroup()
    {
        StaTestHost.Run(() =>
        {
            var first = new SliderField
            {
                InlineLabel = true,
                LabelText = "Short",
                Minimum = 0,
                Maximum = 100,
                Value = 20,
                LabelFontSize = 13,
                ValueFontSize = 16,
                ValueBoxWidth = 90,
                ValueBoxHeight = 36,
            };
            var second = new SliderField
            {
                InlineLabel = true,
                LabelText = "A much longer parameter name",
                Minimum = 0,
                Maximum = 100,
                Value = 40,
                LabelFontSize = 13,
                ValueFontSize = 16,
                ValueBoxWidth = 90,
                ValueBoxHeight = 36,
            };
            var stack = new StackPanel { Width = 520 };
            stack.Children.Add(first);
            stack.Children.Add(second);
            var window = new Window { Content = stack, Width = 560, Height = 240 };
            try
            {
                window.Show();
                PumpMs(250);
                Slider slider1 = FindByName<Slider>(first, "ValueSlider")!;
                Slider slider2 = FindByName<Slider>(second, "ValueSlider")!;
                NumericValueBox box1 = FindByName<NumericValueBox>(first, "ValueTextBox")!;
                NumericValueBox box2 = FindByName<NumericValueBox>(second, "ValueTextBox")!;
                double s1 = slider1.TranslatePoint(new Point(0, 0), stack).X;
                double s2 = slider2.TranslatePoint(new Point(0, 0), stack).X;
                double b1 = box1.TranslatePoint(new Point(0, 0), stack).X;
                double b2 = box2.TranslatePoint(new Point(0, 0), stack).X;
                Assert.Equal(s1, s2, 1);
                Assert.Equal(b1, b2, 1);
                Assert.Equal(90, box1.ActualWidth, 1);
                Assert.Equal(90, box2.ActualWidth, 1);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MainPage_QuickPresetRows_ActiveBlueAndCheck_KeyboardFocusRingInsideBounds()
    {
        StaTestHost.Run(() =>
        {
            var vm = CreateVm("en");
            var preset = DevicePreset.Create(Guid.NewGuid(), "LMGT3",
                [new PresetFieldValue(FFBeast.Core.Protocol.FieldId.TotalEffectStrength, 42)]);
            vm.Presets.ReplacePresets([preset], selectId: null);
            var page = new MainPage { DataContext = vm };
            var window = new Window { Content = page, Width = 1100, Height = 800 };
            try
            {
                window.Show();
                PumpMs(250);
                var items = (ItemsControl?)page.FindName("QuickPresetItems");
                Assert.NotNull(items);
                NavButton row = Descendants<NavButton>(items!).Single();
                PresetListItemViewModel item = vm.Presets.Items.Single();
                item.IsActive = true;
                PumpMs(120);
                row.ApplyTemplate();
                var chrome = (Border?)row.Template.FindName("Chrome", row);
                var ring = (Border?)row.Template.FindName("FocusRing", row);
                Assert.NotNull(chrome);
                Assert.NotNull(ring);
                Assert.Equal(new CornerRadius(6), chrome!.CornerRadius);
                Assert.Equal(new CornerRadius(6), ring!.CornerRadius);
                Assert.Equal(new Thickness(0), ring.Margin);
                Assert.Equal(2, ring.BorderThickness.Left);
                Assert.Equal(Visibility.Collapsed, ring.Visibility);
                Assert.Null(row.FocusVisualStyle);
                Assert.Equal(
                    ((SolidColorBrush)Application.Current!.FindResource("ActiveSurfaceBrush")).Color,
                    ((SolidColorBrush)chrome.Background).Color);
                Assert.Equal(
                    ((SolidColorBrush)Application.Current.FindResource("OnAccentBrush")).Color,
                    ((SolidColorBrush)ring.BorderBrush).Color);
                Assert.Contains(Descendants<System.Windows.Shapes.Path>(row),
                    p => ReferenceEquals(p.Data, Application.Current.FindResource("CheckGeometry")));
                Assert.DoesNotContain(Descendants<TextBlock>(row), t => t.Text == "Matches base");

                row.IsKeyboardFocusVisible = true;
                Assert.Equal(Visibility.Visible, ring.Visibility);
                row.IsKeyboardFocusVisible = false;
                Assert.Equal(Visibility.Collapsed, ring.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MainPage_HighContrast_SwapsTextToSystemColor_AndKeepsWheelUntouched()
    {
        StaTestHost.Run(() =>
        {
            var app = StaTestHost.EnsureApplication();
            ResourceDictionary colors = app.Resources.MergedDictionaries
                .First(d => d.Source?.OriginalString.EndsWith("Colors.xaml", StringComparison.Ordinal) == true);
            Uri? original = colors.Source;
            colors.Source = new Uri("pack://application:,,,/RacingHub;component/Resources/ColorsHC.xaml", UriKind.Absolute);

            var vm = CreateVm("ru");
            var window = new MainWindow { DataContext = vm };
            try
            {
                window.Show();
                PumpMs(300);
                MainPage page = Descendants<MainPage>(window).Single();
                var wheel = (WheelImage?)page.FindName("MainWheelImage");
                var graph = (FfbGraph?)page.FindName("MainFfbGraph");
                Assert.NotNull(wheel);
                Assert.NotNull(graph);
                Assert.NotNull(wheel!.Source);
                Assert.Null(wheel.Effect);
                Assert.Null(graph!.Effect);

                Color systemText = SystemColors.WindowTextColor;
                Assert.Contains(Descendants<TextBlock>(page),
                    tb => tb.Foreground is SolidColorBrush brush && brush.Color == systemText);
            }
            finally
            {
                window.Close();
                colors.Source = original;
            }
        });
    }
}
