using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;

namespace RacingHub.App.Tests;

/// <summary>E9 targeted regression tests for keyboard accessibility, High
/// Contrast tokens and synchronous icon-cache reuse.</summary>
[Collection("WpfSta")]
public sealed class E9RegressionTests
{
    private static void PumpMs(int ms) => UiTestSupport.PumpMs(ms);

    private static void RaisePreviewKey(UIElement target, Key key)
    {
        target.RaiseEvent(new KeyEventArgs(
            Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(target),
            0,
            key)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent,
        });
        PumpMs(50);
    }

    [Fact]
    public void ToggleField_IsKeyboardFocusable_TogglesWithSpaceAndEnter_AndHonoursDisabled()
    {
        StaTestHost.Run(() =>
        {
            var toggle = new ToggleField
            {
                LabelText = "Test",
                OnText = "On",
                OffText = "Off",
            };
            var window = new Window
            {
                Width = 400,
                Height = 120,
                Content = toggle,
                WindowStartupLocation = WindowStartupLocation.Manual,
            };
            try
            {
                window.Show();
                UiTestSupport.EnsureWindowActiveForWpf(window);
                PumpMs(100);

                Assert.True(toggle.Focusable);
                Assert.True(toggle.IsTabStop);
                Assert.NotNull(toggle.FocusVisualStyle);
                Assert.Same(Application.Current!.FindResource("ToggleFieldFocusVisual"),
                    toggle.FocusVisualStyle);
                Assert.True(toggle.Focus());
                UiTestSupport.PumpUntil(() => toggle.IsKeyboardFocused, "ToggleField receives keyboard focus");

                bool initial = toggle.Value;
                RaisePreviewKey(toggle, Key.Space);
                Assert.NotEqual(initial, toggle.Value);
                RaisePreviewKey(toggle, Key.Enter);
                Assert.Equal(initial, toggle.Value);

                toggle.IsEnabled = false;
                bool disabledValue = toggle.Value;
                RaisePreviewKey(toggle, Key.Space);
                Assert.Equal(disabledValue, toggle.Value);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void SettingsPage_ToggleFields_AreTabStops_AndKeyboardToggleUpdatesSetting()
    {
        StaTestHost.Run(() =>
        {
            var saved = new List<(string Name, bool Value)>();
            var initial = new AppSettings { Language = "en" };
            MainViewModel vm = TestVms.Create(
                new LocalizationService("en"),
                "settings",
                _ => { },
                _ => { },
                initialAppSettings: initial,
                saveAppSetting: (name, value) =>
                {
                    saved.Add((name, value));
                    return true;
                });
            var page = new SettingsPage { DataContext = vm };
            var window = new Window
            {
                Width = 1280,
                Height = 720,
                Content = page,
                WindowStartupLocation = WindowStartupLocation.Manual,
            };
            try
            {
                window.Show();
                UiTestSupport.EnsureWindowActiveForWpf(window);
                PumpMs(200);

                ToggleField[] toggles = Descendants<ToggleField>(page).Where(t => t.IsVisible).ToArray();
                Assert.Equal(4, toggles.Length);
                Assert.All(toggles, t =>
                {
                    Assert.True(t.Focusable);
                    Assert.True(t.IsTabStop);
                });

                ToggleField startWithWindows = toggles[0];
                Assert.False(vm.Settings.StartWithWindows);
                Assert.True(startWithWindows.Focus());
                UiTestSupport.PumpUntil(() => startWithWindows.IsKeyboardFocused,
                    "Settings ToggleField receives keyboard focus");
                RaisePreviewKey(startWithWindows, Key.Space);
                Assert.True(vm.Settings.StartWithWindows);
                Assert.True(startWithWindows.Value);
                Assert.Contains(saved, s => s.Name == nameof(AppSettings.StartWithWindows) && s.Value);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void HighContrast_HoverTextToken_UsesHighlightText_ForHoverSurfaces()
    {
        StaTestHost.Run(() =>
        {
            var hc = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/RacingHub;component/Resources/ColorsHC.xaml", UriKind.Absolute),
            };
            var hoverText = Assert.IsType<SolidColorBrush>(hc["HoverTextBrush"]);
            var hoverSurface = Assert.IsType<SolidColorBrush>(hc["SurfaceHoverBrush"]);
            var pressedSurface = Assert.IsType<SolidColorBrush>(hc["SurfacePressedBrush"]);
            Assert.Equal(SystemColors.HighlightTextColor, hoverText.Color);
            Assert.Equal(SystemColors.HighlightColor, hoverSurface.Color);
            Assert.Equal(SystemColors.HighlightColor, pressedSurface.Color);
        });
    }

    [Fact]
    public void GameIconCache_SyncHitAvoidsExtraExtractionOnPresenceRefresh()
    {
        StaTestHost.Run(() =>
        {
            string dir = TestIsolation.CreateTempDirectory("RacingHub-E9-icon-refresh");
            string exe = Path.Combine(dir, "dummy.exe");
            File.WriteAllText(exe, "not a real exe");
            byte[] pixels = new byte[4 * 4 * 4];
            BitmapSource image = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, pixels, 16);
            image.Freeze();
            int extractorCalls = 0;
            using var iconService = new GameIconService(
                action => action(),
                _ =>
                {
                    Interlocked.Increment(ref extractorCalls);
                    return image;
                });
            var game = new GameEntry
            {
                Id = Guid.NewGuid(),
                Name = "G1",
                ExecutablePath = exe,
            };
            MainViewModel vm = TestVms.Create(
                new LocalizationService("en"),
                "profiles",
                _ => { },
                _ => { },
                initialAppSettings: new AppSettings { Language = "en", Games = [game] },
                saveGames: _ => true,
                gameIconProvider: iconService);
            try
            {
                GameListItemViewModel item = vm.Games.Items.Single();
                UiTestSupport.PumpUntil(() => ReferenceEquals(item.Icon, image),
                    "initial icon loads through background request", 3000);
                Assert.Equal(1, extractorCalls);

                vm.Games.RefreshFilePresence();
                Assert.True(ReferenceEquals(item.Icon, image),
                    "cached icon must remain synchronously available on refresh");
                Thread.Sleep(80);
                Assert.Equal(1, extractorCalls);
            }
            finally
            {
                TestIsolation.DeleteDirectory(dir);
            }
        });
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
}
