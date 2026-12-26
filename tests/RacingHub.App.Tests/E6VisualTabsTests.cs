using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.Tests.VisualVerification;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;

namespace RacingHub.App.Tests;

/// <summary>E6 visual follow-up: filled internal page tabs only on Profiles and
/// Base settings (Periphery untouched), plus real WPF screenshots of an unbound
/// game ComboBox while the binding confirmation dialog is pending (RU/EN).</summary>
[Collection("WpfSta")]
public sealed class E6VisualTabsTests
{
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

    private static Grid FindGameRow(DependencyObject root, string gameName)
        => Descendants<Grid>(root).First(g =>
            g.ContextMenu is not null
            && g.DataContext is GameListItemViewModel item
            && item.Name == gameName);

    private static ComboBox FindCombo(Grid row)
        => Descendants<ComboBox>(row).Single(c => c.Name == "GamePresetCombo");

    private static TextBlock FindPlaceholder(Grid row)
        => Descendants<TextBlock>(row).Single(t => t.Name == "PresetPlaceholderText");

    private static void SelectComboItemForVisual(ComboBox combo, Guid presetId)
    {
        PresetBindingOption option = combo.Items.OfType<PresetBindingOption>()
            .Single(o => o.Id == presetId);
        combo.SelectedItem = option;
        PumpMs(250);
    }

    private static DevicePreset Preset(string name, long power)
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.MotionRange, 540),
            new(FieldId.TotalEffectStrength, 100),
            new(FieldId.PowerLimit, power),
        ]);

    private static void RenderWindow(Window window, string path, int width, int height)
    {
        window.UpdateLayout();
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(window);
        using var stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        encoder.Save(stream);
        Assert.True(new FileInfo(path).Length > 5000, $"render too small: {path}");
    }

    private static void AssertFilledTabStyle(UIElement pageRoot, int expectedTabCount)
    {
        TabButton[] tabs = Descendants<TabButton>(pageRoot).ToArray();
        Assert.Equal(expectedTabCount, tabs.Length);
        Style expectedStyle = Assert.IsType<Style>(Application.Current!.FindResource("FilledTabButtonStyle"));
        Color active = ((SolidColorBrush)Application.Current.FindResource("ActiveSurfaceBrush")).Color;
        Color onAccent = ((SolidColorBrush)Application.Current.FindResource("OnAccentBrush")).Color;
        Color graphite = ((SolidColorBrush)Application.Current.FindResource("SurfaceRaisedBrush")).Color;
        Assert.All(tabs, tab =>
        {
            Assert.Same(expectedStyle, tab.Style);
            Assert.Equal(32, tab.ActualHeight, 1);
            Assert.Equal(32, tab.MinHeight, 1);
            Assert.Equal(tabs[0].ActualHeight, tab.ActualHeight, 1);
            tab.ApplyTemplate();
            var chrome = Assert.IsType<Border>(tab.Template.FindName("Chrome", tab));
            Assert.Equal(new CornerRadius(6), chrome.CornerRadius);
        });
        TabButton selected = Assert.Single(tabs, t => t.IsSelected);
        TabButton[] inactive = tabs.Where(t => !t.IsSelected).ToArray();
        Assert.Equal(expectedTabCount - 1, inactive.Length);
        Assert.Equal(active, ((SolidColorBrush)selected.Background).Color);
        Assert.Equal(onAccent, ((SolidColorBrush)selected.Foreground).Color);
        Assert.All(inactive, tab =>
            Assert.Equal(graphite, ((SolidColorBrush)tab.Background).Color));
    }

    [Fact]
    public void RenderE6FilledTabs_ProfilesAndBaseSettings_RuEn()
    {
        StaTestHost.Run(() =>
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "RacingHub-E6-tabs-visual-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string dummyExe = Path.Combine(tempDir, "Dummy Racing Game.exe");
            string sourceExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
            File.Copy(sourceExe, dummyExe);
            var results = new List<VisualRenderResult>();
            try
            {
                foreach (string language in new[] { "ru", "en" })
                {
                    DevicePreset p1 = Preset(language == "ru" ? "GT3 — базовый" : "GT3 — base", 50);
                    DevicePreset p2 = Preset(language == "ru" ? "Гиперкар — гонка" : "Hypercar — race", 80);
                    var settings = new AppSettings
                    {
                        Language = language,
                        Games =
                        [
                            new GameEntry
                            {
                                Id = Guid.NewGuid(),
                                Name = "Le Mans Ultimate",
                                ExecutablePath = dummyExe,
                                PresetId = p1.Id,
                                PowerLimitConsentPresetId = p1.Id,
                                PowerLimitConsentValue = 50,
                            },
                        ],
                    };

                    void Render(string page, string? profilesTab, string? baseTab, int width = 1280, int height = 720)
                    {
                        var scenario = new VisualScenario(
                            VisualLicense.Pro,
                            language,
                            page,
                            baseTab,
                            WidthDip: width,
                            HeightDip: height,
                            Stage: "E6-visual-tabs",
                            ProfilesTab: profilesTab,
                            InitialSettings: settings,
                            Configure: page == "profiles"
                                ? vm => vm.Presets.ReplacePresets([p1, p2], p1.Id)
                                : null);
                        results.Add(WpfVisualHarness.Render(scenario, ctx =>
                        {
                            DependencyObject root = page == "profiles"
                                ? Assert.Single(Descendants<ProfilesPage>(ctx.Window))
                                : Assert.Single(Descendants<BaseSettingsPage>(ctx.Window));
                            AssertFilledTabStyle((UIElement)root, page == "profiles" ? 2 : 3);
                            TabButton[] tabs = Descendants<TabButton>(ctx.Window).ToArray();
                            string expected = page == "profiles"
                                ? (profilesTab == "games" ? ctx.Vm.Loc["Profiles_Tab_Games"] : ctx.Vm.Loc["Profiles_Tab_Presets"])
                                : (baseTab == "engineering" ? ctx.Vm.Loc["Nav_Engineering"] : ctx.Vm.Loc["Nav_Effects"]);
                            Assert.Equal(expected, Assert.Single(tabs, t => t.IsSelected).Content);
                        }));
                    }

                    Render("profiles", "presets", null);
                    Render("profiles", "games", null);
                    Render("base-settings", null, "effects");
                    Render("base-settings", null, "engineering");
                }

                RenderWide("ru");
                RenderWide("en");

                void RenderWide(string language)
                {
                    // 1600x900 sanity shots for the two tab strips.
                    DevicePreset p1 = Preset("GT3 — base", 50);
                    DevicePreset p2 = Preset("Hypercar — race", 80);
                    var settings = new AppSettings { Language = language, Games = [] };
                    results.Add(WpfVisualHarness.Render(new VisualScenario(
                        VisualLicense.Pro, language, "profiles", null,
                        WidthDip: 1600, HeightDip: 900, Stage: "E6-visual-tabs",
                        ProfilesTab: "games", InitialSettings: settings,
                        Configure: vm => vm.Presets.ReplacePresets([p1, p2], p1.Id)),
                        ctx => AssertFilledTabStyle(Assert.Single(Descendants<ProfilesPage>(ctx.Window)), 2)));
                    results.Add(WpfVisualHarness.Render(new VisualScenario(
                        VisualLicense.Pro, language, "base-settings", "effects",
                        WidthDip: 1600, HeightDip: 900, Stage: "E6-visual-tabs",
                        InitialSettings: settings),
                        ctx => AssertFilledTabStyle(Assert.Single(Descendants<BaseSettingsPage>(ctx.Window)), 3)));
                }

                Assert.Equal(12, results.Count);
                Assert.All(results, r =>
                {
                    Assert.True(File.Exists(r.FilePath));
                    Assert.True(r.FileSizeBytes > 5000);
                });
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
            }
        });
    }

    [Fact]
    public void FilledTabButton_HoverPressedDisabledAndKeyboardFocus_States()
    {
        StaTestHost.Run(() =>
        {
            var active = new TabButton { Style = (Style)Application.Current!.FindResource("FilledTabButtonStyle"), Content = "Active", IsSelected = true };
            var inactive = new TabButton { Style = (Style)Application.Current.FindResource("FilledTabButtonStyle"), Content = "Inactive" };
            var disabled = new TabButton { Style = (Style)Application.Current.FindResource("FilledTabButtonStyle"), Content = "Disabled", IsEnabled = false };
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(active);
            panel.Children.Add(inactive);
            panel.Children.Add(disabled);
            var window = new Window
            {
                Width = 480,
                Height = 120,
                Content = panel,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            try
            {
                window.Show();
                UiTestSupport.EnsureWindowActiveForWpf(window);
                PumpMs(250);
                Color graphite = ((SolidColorBrush)Application.Current.FindResource("SurfaceRaisedBrush")).Color;
                Color hover = ((SolidColorBrush)Application.Current.FindResource("SurfaceHoverBrush")).Color;
                Color pressed = ((SolidColorBrush)Application.Current.FindResource("SurfacePressedBrush")).Color;
                Color activeColor = ((SolidColorBrush)Application.Current.FindResource("ActiveSurfaceBrush")).Color;
                Color onAccent = ((SolidColorBrush)Application.Current.FindResource("OnAccentBrush")).Color;
                Color secondary = ((SolidColorBrush)Application.Current.FindResource("SecondaryTextBrush")).Color;
                Assert.Equal(graphite, ((SolidColorBrush)inactive.Background).Color);
                Assert.Equal(activeColor, ((SolidColorBrush)active.Background).Color);
                Assert.Equal(onAccent, ((SolidColorBrush)active.Foreground).Color);
                Assert.Equal(secondary, ((SolidColorBrush)disabled.Foreground).Color);
                var disabledChrome = Assert.IsType<Border>(disabled.Template.FindName("Chrome", disabled));
                Assert.Equal(0.45, disabledChrome.Opacity, 2);

                Assert.True(inactive.Focus());
                PumpMs(100);
                Assert.True(inactive.IsKeyboardFocused);
                var focusRing = Assert.IsType<Border>(inactive.Template.FindName("FocusRing", inactive));
                Assert.Equal(Visibility.Visible, focusRing.Visibility);

                static void AssertTriggerBackground(ControlTemplate template, DependencyProperty property, Color expected)
                {
                    Trigger trigger = Assert.Single(
                        template.Triggers.OfType<Trigger>(),
                        t => t.Property == property && Equals(t.Value, true));
                    Setter setter = Assert.Single(
                        trigger.Setters.OfType<Setter>(),
                        s => s.Property == Control.BackgroundProperty);
                    Assert.Equal(expected, ((SolidColorBrush)setter.Value).Color);
                }

                // Hover and pressed triggers are preserved in the shared template;
                // disabled and keyboard focus are exercised live above.
                AssertTriggerBackground(inactive.Template, UIElement.IsMouseOverProperty, hover);
                AssertTriggerBackground(inactive.Template, ButtonBase.IsPressedProperty, pressed);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void RenderE6ComboUnboundSelectionDialog_RuEn()
    {
        StaTestHost.Run(() =>
        {
            string outputDirectory = TestIsolation.CreateTempDirectory("RacingHubVerification-E6-visual-tabs");
            foreach (string language in new[] { "ru", "en" })
            {
                DevicePreset p1 = Preset(language == "ru" ? "GT3 — базовый" : "GT3 — base", 50);
                DevicePreset p2 = Preset(language == "ru" ? "Гиперкар — гонка" : "Hypercar — race", 80);
                var game = new GameEntry
                {
                    Id = Guid.NewGuid(),
                    Name = "Le Mans Ultimate",
                    ExecutablePath = @"C:\Games\missing\lmu.exe",
                };
                var settings = new AppSettings { Language = language, Games = [game] };
                var channel = new FakeHidChannel(registered: true);
                var session = new FFBeastSession(new FakeHidTransport(channel));
                Assert.True(session.Connect());
                MainViewModel? vm = null;
                Window? window = null;
                try
                {
                    vm = TestVms.Create(
                        new LocalizationService(language),
                        "profiles",
                        _ => { },
                        _ => { },
                        session,
                        initialAppSettings: settings,
                        saveGames: _ => true);
                    vm.Presets.ReplacePresets([p1, p2], p1.Id);
                    vm.ShowSnapshot(session.Snapshot);
                    window = new MainWindow
                    {
                        DataContext = vm,
                        Width = 1280,
                        Height = 720,
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = 40,
                        Top = 40,
                        ShowInTaskbar = false,
                    };
                    MainViewModel liveVm = vm;
                    Window liveWindow = window;
                    string dialogPath = Path.Combine(outputDirectory, $"e6-combo-unbound-dialog-{language}-1280x720.png");
                    string restoredPath = Path.Combine(outputDirectory, $"e6-combo-unbound-restored-{language}-1280x720.png");
                    bool cancel = true;
                    liveVm.ConsentDialogProvider = _ =>
                    {
                        liveWindow.UpdateLayout();
                        Grid rowNow = FindGameRow(liveWindow, "Le Mans Ultimate");
                        ComboBox comboNow = FindCombo(rowNow);
                        TextBlock placeholderNow = FindPlaceholder(rowNow);
                        Assert.IsType<PresetBindingOption>(comboNow.SelectedItem);
                        Assert.NotEqual(Visibility.Visible, placeholderNow.Visibility);
                        Assert.False(placeholderNow.IsVisible);
                        RenderWindow(liveWindow, dialogPath, 1280, 720);
                        return cancel
                            ? new ConsentDialogResult(Cancelled: true, GrantConsent: false, Error: null)
                            : new ConsentDialogResult(Cancelled: false, GrantConsent: false, Error: null);
                    };

                    liveWindow.Show();
                    liveVm.NavigateCommand.Execute("profiles");
                    liveVm.SelectProfilesTabCommand.Execute("games");
                    PumpMs(450);
                    liveWindow.UpdateLayout();
                    Grid row = FindGameRow(liveWindow, "Le Mans Ultimate");
                    ComboBox combo = FindCombo(row);
                    TextBlock placeholder = FindPlaceholder(row);
                    Assert.Null(combo.SelectedItem);
                    Assert.Equal(Visibility.Visible, placeholder.Visibility);

                    // Cancel path: dialog state screenshot + restored placeholder screenshot.
                    SelectComboItemForVisual(combo, p2.Id);
                    Assert.True(File.Exists(dialogPath));
                    row = FindGameRow(liveWindow, "Le Mans Ultimate");
                    combo = FindCombo(row);
                    placeholder = FindPlaceholder(row);
                    Assert.Null(combo.SelectedItem);
                    Assert.Equal(Visibility.Visible, placeholder.Visibility);
                    RenderWindow(liveWindow, restoredPath, 1280, 720);

                    // Confirm path: selected preset replaces placeholder with no overlap.
                    cancel = false;
                    SelectComboItemForVisual(combo, p2.Id);
                    PumpMs(200);
                    row = FindGameRow(liveWindow, "Le Mans Ultimate");
                    combo = FindCombo(row);
                    placeholder = FindPlaceholder(row);
                    Assert.Equal(p2.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
                    Assert.Equal(Visibility.Collapsed, placeholder.Visibility);
                    Assert.Equal(p2.Id, liveVm.Games.Items.Single().PresetId);
                }
                finally
                {
                    try { window?.Close(); } catch { }
                    try { vm?.Dispose(); } catch { }
                    session.Dispose();
                }
            }
        });
    }
}
