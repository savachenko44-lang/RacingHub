using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FFBeast.Core.Protocol;
using RacingHub.App.Localization;
using RacingHub.App.Tests.VisualVerification;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;

namespace RacingHub.App.Tests;

/// <summary>E5: layout and visual-regression checks for Periphery (Light/PRO,
/// RU/EN, all tabs, adaptive typography, disconnected readability) and Pedals
/// (adaptive bottom row, graph stretch, persistent 0% track, 0/intermediate/100%
/// fill). Rendering uses the test-only fake HID/pedal links and temporary paths.</summary>
[Collection("WpfSta")]
public sealed class E5PeripheryPedalsTests
{
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (T nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static T? Ancestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match) return match;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    private static Rect BoundsIn(FrameworkElement element, Visual ancestor)
    {
        GeneralTransform transform = element.TransformToAncestor(ancestor);
        return transform.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    }

    private static ContentControl CardOf(FrameworkElement element)
    {
        object panelCard = Application.Current!.FindResource("PanelCard");
        DependencyObject? node = VisualTreeHelper.GetParent(element);
        while (node is not null)
        {
            if (node is ContentControl content && ReferenceEquals(content.Style, panelCard))
            {
                return content;
            }
            node = VisualTreeHelper.GetParent(node);
        }
        throw new InvalidOperationException("PanelCard ancestor not found");
    }

    private static void EnablePeripheryTabs(FakeHidChannel channel)
    {
        channel.Visible[(FieldId.PinMode, 0)] = 1; // Generic button
        channel.Visible[(FieldId.PinMode, 1)] = 2; // Analog
        channel.Visible[(FieldId.ExtensionMode, 0)] = 1; // Custom shift registers
    }

    private static void RenderPeriphery(
        VisualLicense license, string lang, string? tab, Action<VisualRenderContext, PeripheryPage> inspect,
        bool disconnected = false, int width = 1280, int height = 720, bool enableTabs = false)
    {
        WpfVisualHarness.Render(new VisualScenario(
            license, lang, "periphery", null,
            WidthDip: width, HeightDip: height, Stage: "E5-check",
            PeripheryTab: tab, Disconnected: disconnected,
            ConfigureChannel: enableTabs ? EnablePeripheryTabs : null), ctx =>
        {
            var page = Assert.Single(Descendants<PeripheryPage>(ctx.Window));
            Assert.True(page.IsVisible);
            inspect(ctx, page);
        });
    }

    [Fact]
    public void Periphery_Light_RuEn_NoTabGap_AndZ0CardVisible()
    {
        StaTestHost.Run(() =>
        {
            foreach (string lang in new[] { "ru", "en" })
            {
                RenderPeriphery(VisualLicense.Light, lang, "z0", (ctx, page) =>
                {
                    MainViewModel vm = ctx.Vm;
                    TextBlock title = Assert.Single(Descendants<TextBlock>(page),
                        t => t.Text == vm.Loc["Nav_Periphery"] && Math.Abs(t.FontSize - vm.PageTitleFontSize) < 0.01);
                    ToggleField toggle = Assert.Single(Descendants<ToggleField>(page), t => t.IsVisible);
                    ContentControl card = CardOf(toggle);
                    Assert.True(card.IsVisible);

                    Rect titleBounds = BoundsIn(title, page);
                    Rect cardBounds = BoundsIn(card, page);
                    double gap = cardBounds.Top - titleBounds.Bottom;
                    Assert.True(gap >= 14 && gap <= 18,
                        $"{lang}: gap={gap:0.0} title={titleBounds} card={cardBounds}");

                    Assert.DoesNotContain(Descendants<Button>(page), b =>
                        b.IsVisible && b.Content is string s &&
                        (s == vm.Loc["Page_Periph_TabGpio"] || s == vm.Loc["Page_Periph_TabSpi"]
                         || s == vm.Loc["Page_Periph_TabButtons"] || s == vm.Loc["Page_Periph_TabAxes"]));
                    Assert.True(cardBounds.Right <= page.ActualWidth + 0.5);
                    Assert.True(cardBounds.Bottom <= page.ActualHeight + 0.5);
                });
            }
        });
    }

    [Fact]
    public void Periphery_Pro_RuEn_AllTabs_NoClippedHeaders_AndWithinPage()
    {
        StaTestHost.Run(() =>
        {
            foreach (string lang in new[] { "ru", "en" })
            {
                foreach (string tab in new[] { "gpio", "spi", "buttons", "axes" })
                {
                    RenderPeriphery(VisualLicense.Pro, lang, tab, (ctx, page) =>
                    {
                        MainViewModel vm = ctx.Vm;
                        Assert.Equal(tab, vm.Periphery.SelectedTab);

                        Button selectedTab = Assert.Single(Descendants<Button>(page), b =>
                            b.IsVisible && b.Content is string s && s == vm.Loc["Page_Periph_Tab" + tab switch
                            {
                                "gpio" => "Gpio",
                                "spi" => "Spi",
                                "buttons" => "Buttons",
                                _ => "Axes",
                            }]);
                        Assert.True(selectedTab.IsEnabled, $"{lang}/{tab}: selected tab disabled");
                        Assert.Equal(
                            ((SolidColorBrush)Application.Current!.FindResource("ActiveSurfaceBrush")).Color,
                            ((SolidColorBrush)selectedTab.Background).Color);

                        ContentControl[] visibleCards = Descendants<ContentControl>(page)
                            .Where(c => c.IsVisible && c.ActualHeight > 20 && c.ActualWidth > 20)
                            .ToArray();
                        Assert.NotEmpty(visibleCards);
                        foreach (ContentControl card in visibleCards)
                        {
                            Rect bounds = BoundsIn(card, page);
                            Assert.True(bounds.Right <= page.ActualWidth + 0.5,
                                $"{lang}/{tab}: card right {bounds.Right:0.0} > page {page.ActualWidth:0.0}");
                            Assert.True(bounds.Bottom <= page.ActualHeight + 0.5,
                                $"{lang}/{tab}: card bottom {bounds.Bottom:0.0} > page {page.ActualHeight:0.0}");
                        }

                        if (tab == "buttons")
                        {
                            string[] headerKeys =
                            [
                                "Page_Periph_Buttons18", "Page_Periph_Buttons916",
                                "Page_Periph_Buttons1724", "Page_Periph_Buttons2532",
                            ];
                            foreach (string key in headerKeys)
                            {
                                TextBlock header = Assert.Single(Descendants<TextBlock>(page),
                                    t => t.IsVisible && t.Text == vm.Loc[key]);
                                var formatted = new FormattedText(
                                    header.Text,
                                    System.Globalization.CultureInfo.CurrentCulture,
                                    FlowDirection.LeftToRight,
                                    new Typeface(header.FontFamily, header.FontStyle, header.FontWeight, header.FontStretch),
                                    header.FontSize,
                                    Brushes.White,
                                    1.0);
                                Assert.True(formatted.WidthIncludingTrailingWhitespace <= header.ActualWidth + 0.5,
                                    $"{lang}/{key}: text {formatted.WidthIncludingTrailingWhitespace:0.0} > width {header.ActualWidth:0.0}");
                                ContentControl card = CardOf(header);
                                Rect cardBounds = BoundsIn(card, page);
                                Rect textBounds = BoundsIn(header, page);
                                Assert.True(textBounds.Right <= cardBounds.Right - 4,
                                    $"{lang}/{key}: text right {textBounds.Right:0.0} too close to card right {cardBounds.Right:0.0}");
                            }
                        }
                    }, enableTabs: true);
                }
            }
        });
    }

    [Fact]
    public void AdaptiveTokens_DropdownFontSize_UsesViewModelWidthIndependentOfScreen()
    {
        StaTestHost.Run(() =>
        {
            MainViewModel vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { });
            try
            {
                vm.WindowWidth = 1280;
                vm.WindowHeight = 720;
                Assert.Equal(16.0, vm.DropdownFontSize, 2);

                vm.WindowWidth = 1600;
                vm.WindowHeight = 900;
                Assert.True(vm.DropdownFontSize > 16.0,
                    $"expected enlarged dropdown token at VM width 1600, got {vm.DropdownFontSize}");
                Assert.Equal(17.0, vm.DropdownFontSize, 2);

                vm.WindowWidth = 1920;
                vm.WindowHeight = 1032;
                Assert.Equal(18.0, vm.DropdownFontSize, 2);
            }
            finally
            {
                vm.Dispose();
            }
        });
    }

    [Theory]
    [InlineData("ru", "gpio")]
    [InlineData("ru", "buttons")]
    [InlineData("en", "gpio")]
    [InlineData("en", "buttons")]
    public void Periphery_Enlarged_ComboBoxesFollowAdaptiveDropdownFontSize(string lang, string tab)
    {
        StaTestHost.Run(() =>
        {
            RenderPeriphery(VisualLicense.Pro, lang, tab, (ctx, page) =>
            {
                MainViewModel vm = ctx.Vm;
                // Drive the adaptive token from the view-model contract instead
                // of relying on the physical test desktop size; this keeps the
                // visual binding integration check valid on any CI resolution.
                vm.WindowWidth = 1600;
                vm.WindowHeight = 900;
                ctx.Window.UpdateLayout();

                Assert.True(vm.DropdownFontSize > 16.0, $"expected enlarged dropdown token, got {vm.DropdownFontSize}");
                Assert.Equal(17.0, vm.DropdownFontSize, 2);
                ComboBox[] combos = Descendants<ComboBox>(page)
                    .Where(c => c.IsVisible && c.ActualWidth > 0 && c.ActualHeight > 0)
                    .ToArray();
                Assert.NotEmpty(combos);
                Assert.All(combos, c => Assert.Equal(vm.DropdownFontSize, c.FontSize, 2));
            }, width: 1600, height: 900, enableTabs: true);
        });
    }

    [Fact]
    public void Periphery_Light_Disconnected_FallsBackToVisibleTab_AndStaysReadable()
    {
        StaTestHost.Run(() =>
        {
            foreach (string lang in new[] { "ru", "en" })
            {
                RenderPeriphery(VisualLicense.Light, lang, "z0", (ctx, page) =>
                {
                    MainViewModel vm = ctx.Vm;
                    Assert.True(vm.Periphery.IsLight);
                    ToggleField z0Toggle = Assert.Single(Descendants<ToggleField>(page), t => t.IsVisible);
                    ContentControl z0Card = CardOf(z0Toggle);
                    Assert.True(z0Card.IsVisible);
                    Assert.DoesNotContain(Descendants<Button>(page), b =>
                        b.IsVisible && b.Content is string s &&
                        (s == vm.Loc["Page_Periph_TabGpio"] || s == vm.Loc["Page_Periph_TabSpi"]
                         || s == vm.Loc["Page_Periph_TabButtons"] || s == vm.Loc["Page_Periph_TabAxes"]));

                    // Disconnect after a confirmed Light snapshot: selection must not stay on
                    // a hidden Z0 surface and the page remains readable with a visible tab.
                    vm.ShowSnapshot(null);
                    ctx.Window.UpdateLayout();
                    Assert.False(vm.Periphery.IsLight);
                    Assert.True(vm.Periphery.IsProOrDisconnected);
                    Assert.Equal("gpio", vm.Periphery.SelectedTab);
                    Assert.True(page.IsVisible);
                    ContentControl[] cards = Descendants<ContentControl>(page)
                        .Where(c => c.IsVisible && c.ActualHeight > 20 && c.ActualWidth > 20)
                        .ToArray();
                    Assert.NotEmpty(cards);
                    foreach (ContentControl card in cards)
                    {
                        Rect bounds = BoundsIn(card, page);
                        Assert.True(bounds.Right <= page.ActualWidth + 0.5);
                        Assert.True(bounds.Bottom <= page.ActualHeight + 0.5);
                    }
                });
            }
        });
    }

    [Fact]
    public void Periphery_Disconnected_Pro_StaysReadable_AndAccessRulesHold()
    {
        StaTestHost.Run(() =>
        {
            RenderPeriphery(VisualLicense.Pro, "ru", "gpio", (ctx, page) =>
            {
                MainViewModel vm = ctx.Vm;
                Assert.False(vm.IsDeviceConnected);
                Assert.Equal("gpio", vm.Periphery.SelectedTab);
                Assert.True(vm.Periphery.IsProOrDisconnected);

                Button gpioTab = Assert.Single(Descendants<Button>(page),
                    b => b.IsVisible && b.Content is string s && s == vm.Loc["Page_Periph_TabGpio"]);
                Button spiTab = Assert.Single(Descendants<Button>(page),
                    b => b.IsVisible && b.Content is string s && s == vm.Loc["Page_Periph_TabSpi"]);
                Button buttonsTab = Assert.Single(Descendants<Button>(page),
                    b => b.IsVisible && b.Content is string s && s == vm.Loc["Page_Periph_TabButtons"]);
                Button axesTab = Assert.Single(Descendants<Button>(page),
                    b => b.IsVisible && b.Content is string s && s == vm.Loc["Page_Periph_TabAxes"]);
                Assert.True(gpioTab.IsEnabled);
                Assert.True(spiTab.IsEnabled);
                Assert.False(buttonsTab.IsEnabled);
                Assert.False(axesTab.IsEnabled);

                ContentControl[] cards = Descendants<ContentControl>(page)
                    .Where(c => c.IsVisible && c.ActualHeight > 20 && c.ActualWidth > 20)
                    .ToArray();
                Assert.NotEmpty(cards);
                foreach (ContentControl card in cards)
                {
                    Rect bounds = BoundsIn(card, page);
                    Assert.True(bounds.Right <= page.ActualWidth + 0.5);
                    Assert.True(bounds.Bottom <= page.ActualHeight + 0.5);
                }
            }, disconnected: true);
        });
    }

    private static (ProgressBar Brake, ProgressBar Gas) PedalBars(PedalsPage page)
    {
        ProgressBar[] bars = Descendants<ProgressBar>(page)
            .Where(b => b.IsVisible && b.ActualWidth > 0)
            .ToArray();
        Assert.Equal(2, bars.Length);
        Color brakeColor = ((SolidColorBrush)Application.Current!.FindResource("BrakeBrush")).Color;
        Color gasColor = ((SolidColorBrush)Application.Current.FindResource("GasBrush")).Color;
        ProgressBar brake = Assert.Single(bars, b => ((SolidColorBrush)b.Foreground).Color == brakeColor);
        ProgressBar gas = Assert.Single(bars, b => ((SolidColorBrush)b.Foreground).Color == gasColor);
        return (brake, gas);
    }

    private static (FrameworkElement Track, FrameworkElement Indicator, Border Chrome) BarParts(ProgressBar bar)
    {
        bar.ApplyTemplate();
        var track = Assert.IsAssignableFrom<FrameworkElement>(bar.Template.FindName("PART_Track", bar));
        var indicator = Assert.IsAssignableFrom<FrameworkElement>(bar.Template.FindName("PART_Indicator", bar));
        var chrome = Assert.IsType<Border>(bar.Template.FindName("TrackChrome", bar));
        return (track, indicator, chrome);
    }

    private static (Button BrakeSave, Button GasSave, ContentControl BrakeCard, ContentControl GasCard) PedalBottomRows(
        PedalsPage page, MainViewModel vm)
    {
        Button[] saveButtons = Descendants<Button>(page)
            .Where(b => b.IsVisible && b.Command is not null
                && ReferenceEquals(b.Command, vm.Pedals.SavePresetCommand)
                && b.Content is string s && s == vm.Loc["Page_Pedals_SavePreset"])
            .ToArray();
        Assert.Equal(2, saveButtons.Length);
        Button brake = Assert.Single(saveButtons, b => Equals(b.CommandParameter, "B"));
        Button gas = Assert.Single(saveButtons, b => Equals(b.CommandParameter, "T"));
        ContentControl brakeCard = CardOf(brake);
        ContentControl gasCard = CardOf(gas);
        return (brake, gas, brakeCard, gasCard);
    }

    [Fact]
    public void Pedals_ZeroPercent_TrackVisible_ValueAndResizeUpdateFill()
    {
        StaTestHost.Run(() =>
        {
            var graphHeights = new Dictionary<string, double>();
            WpfVisualHarness.Render(new VisualScenario(
                VisualLicense.Pro, "ru", "pedals", null,
                Stage: "E5-check", WithPedals: true,
                PedalBrakePercent: 0, PedalGasPercent: 0), ctx =>
            {
                MainViewModel vm = ctx.Vm;
                var page = Assert.Single(Descendants<PedalsPage>(ctx.Window));
                (ProgressBar brake, ProgressBar gas) = PedalBars(page);

                foreach (ProgressBar bar in new[] { brake, gas })
                {
                    (FrameworkElement track, FrameworkElement indicator, Border chrome) = BarParts(bar);
                    Assert.True(chrome.ActualWidth > 100 && chrome.ActualHeight >= 13,
                        $"track collapsed: {chrome.ActualWidth}x{chrome.ActualHeight}");
                    Assert.Equal(
                        ((SolidColorBrush)Application.Current!.FindResource("InputBrush")).Color,
                        ((SolidColorBrush)chrome.Background).Color);
                    Assert.Equal(
                        ((SolidColorBrush)Application.Current.FindResource("ControlBorderBrush")).Color,
                        ((SolidColorBrush)chrome.BorderBrush).Color);
                    Assert.Equal(new Thickness(1), chrome.BorderThickness);
                    Color background = ((SolidColorBrush)chrome.Background).Color;
                    Assert.True(background.R < 80 && background.G < 80 && background.B < 80,
                        $"track background too bright: {background}");
                    Assert.True(indicator.ActualWidth <= 0.5,
                        $"0% must have no coloured fill, got width {indicator.ActualWidth:0.0}");
                    Assert.True(track.ActualWidth > 0 && indicator.ActualHeight > 0);
                }

                // Standard Value updates must resize PART_Indicator without reconnect.
                vm.Pedals.Brake.AxisPercentValue = 50;
                vm.Pedals.Gas.AxisPercentValue = 100;
                ctx.Window.UpdateLayout();
                (FrameworkElement bTrack, FrameworkElement bIndicator, _) = BarParts(brake);
                (FrameworkElement gTrack, FrameworkElement gIndicator, _) = BarParts(gas);
                Assert.InRange(bIndicator.ActualWidth / bTrack.ActualWidth, 0.48, 0.52);
                Assert.True(gIndicator.ActualWidth >= gTrack.ActualWidth - 0.5,
                    $"100% fill {gIndicator.ActualWidth:0.0} < track {gTrack.ActualWidth:0.0}");

                vm.Pedals.Brake.AxisPercentValue = 0;
                ctx.Window.UpdateLayout();
                Assert.True(bIndicator.ActualWidth <= 0.5);

                foreach (string name in new[] { "BrakeEditor", "GasEditor" })
                {
                    var editor = Descendants<FrameworkElement>(page).Single(e => e.Name == name);
                    graphHeights[name] = editor.ActualHeight;
                    Assert.True(editor.ActualHeight >= vm.PedalsGraphMinHeight - 0.5,
                        $"{name}: height {editor.ActualHeight:0.0} < min {vm.PedalsGraphMinHeight:0.0}");
                }
            });

            var largeGraphHeights = new Dictionary<string, double>();
            WpfVisualHarness.Render(new VisualScenario(
                VisualLicense.Pro, "ru", "pedals", null,
                WidthDip: 1600, HeightDip: 900,
                Stage: "E5-check", WithPedals: true,
                PedalBrakePercent: 37, PedalGasPercent: 64), ctx =>
            {
                MainViewModel vm = ctx.Vm;
                var page = Assert.Single(Descendants<PedalsPage>(ctx.Window));
                (ProgressBar brake, ProgressBar gas) = PedalBars(page);
                (FrameworkElement bTrack, FrameworkElement bIndicator, _) = BarParts(brake);
                (FrameworkElement gTrack, FrameworkElement gIndicator, _) = BarParts(gas);
                Assert.InRange(bIndicator.ActualWidth / bTrack.ActualWidth, 0.35, 0.39);
                Assert.InRange(gIndicator.ActualWidth / gTrack.ActualWidth, 0.62, 0.66);

                foreach (string name in new[] { "BrakeEditor", "GasEditor" })
                {
                    var editor = Descendants<FrameworkElement>(page).Single(e => e.Name == name);
                    largeGraphHeights[name] = editor.ActualHeight;
                    Assert.True(editor.ActualHeight >= graphHeights[name] + 25,
                        $"{name}: graph did not grow with window: {graphHeights[name]:0.0} -> {editor.ActualHeight:0.0}");
                }
            });
        });
    }

    [Fact]
    public void Pedals_BottomRowsAligned_StandardBottomInset_NoOverlapOrClipping()
    {
        StaTestHost.Run(() =>
        {
            foreach (string lang in new[] { "ru", "en" })
            {
                foreach ((int width, int height) in new[] { (1280, 720), (1600, 900) })
                {
                    WpfVisualHarness.Render(new VisualScenario(
                        VisualLicense.Pro, lang, "pedals", null,
                        WidthDip: width, HeightDip: height,
                        Stage: "E5-check", WithPedals: true,
                        PedalBrakePercent: 37, PedalGasPercent: 64), ctx =>
                    {
                        MainViewModel vm = ctx.Vm;
                        var page = Assert.Single(Descendants<PedalsPage>(ctx.Window));
                        (Button brakeSave, Button gasSave, ContentControl brakeCard, ContentControl gasCard) =
                            PedalBottomRows(page, vm);

                        Rect brakeSaveRect = BoundsIn(brakeSave, page);
                        Rect gasSaveRect = BoundsIn(gasSave, page);
                        Rect brakeCardRect = BoundsIn(brakeCard, page);
                        Rect gasCardRect = BoundsIn(gasCard, page);

                        Assert.InRange(Math.Abs(brakeSaveRect.Top - gasSaveRect.Top), 0, 0.5);
                        Assert.InRange(Math.Abs(brakeCardRect.Top - gasCardRect.Top), 0, 0.5);
                        Assert.InRange(Math.Abs(brakeCardRect.Bottom - gasCardRect.Bottom), 0, 0.5);
                        Assert.InRange(Math.Abs(brakeCardRect.Height - gasCardRect.Height), 0, 0.5);

                        Border brakeChrome = Descendants<Border>(brakeCard).First(b => b.Name == "Chrome");
                        Border gasChrome = Descendants<Border>(gasCard).First(b => b.Name == "Chrome");
                        double expectedInset = vm.PanelPaddingFull.Left + brakeChrome.BorderThickness.Bottom;
                        double expectedGasInset = vm.PanelPaddingFull.Left + gasChrome.BorderThickness.Bottom;
                        Assert.Equal(expectedInset, expectedGasInset, 3);
                        double brakeBottomGap = brakeCardRect.Bottom - brakeSaveRect.Bottom;
                        double gasBottomGap = gasCardRect.Bottom - gasSaveRect.Bottom;
                        Assert.InRange(Math.Abs(brakeBottomGap - gasBottomGap), 0, 0.5);
                        Assert.True(brakeBottomGap >= expectedInset - 1.5 && brakeBottomGap <= expectedInset + 1.5,
                            $"{lang} {width}x{height}: gap={brakeBottomGap:0.00} expected={expectedInset:0.00} save={brakeSaveRect} card={brakeCardRect}");
                        Assert.True(brakeCardRect.Right <= page.ActualWidth + 0.5);
                        Assert.True(brakeCardRect.Bottom <= page.ActualHeight + 0.5);
                        Assert.True(gasCardRect.Right <= page.ActualWidth + 0.5);
                        Assert.True(gasCardRect.Bottom <= page.ActualHeight + 0.5);

                        foreach (string name in new[] { "BrakeEditor", "GasEditor" })
                        {
                            var editor = Descendants<FrameworkElement>(page).Single(e => e.Name == name);
                            Rect editorRect = BoundsIn(editor, page);
                            Button save = name == "BrakeEditor" ? brakeSave : gasSave;
                            Rect saveRect = BoundsIn(save, page);
                            Assert.True(editorRect.Bottom + 6 <= saveRect.Top,
                                $"{lang} {width}x{height} {name}: gap {saveRect.Top - editorRect.Bottom:0.0} too small");
                            Assert.True(editorRect.Width > 100 && editorRect.Height >= vm.PedalsGraphMinHeight - 0.5);
                        }
                    });
                }
            }
        });
    }
}
