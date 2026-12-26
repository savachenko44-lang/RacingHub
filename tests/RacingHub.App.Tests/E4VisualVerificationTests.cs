using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;
using RacingHub.App.Tests.VisualVerification;

namespace RacingHub.App.Tests;

/// <summary>E4: real WPF screenshots for Light and PRO via the test-only fake
/// HID channel, at 1280x720 DIP in RU/EN, with accessibility and layout checks.</summary>
[Collection("WpfSta")]
public sealed class E4VisualVerificationTests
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

    [Fact]
    public void RenderMatrix_LightPro_RuEn_MainEffectsEngineering_At1280x720()
    {
        StaTestHost.Run(() =>
        {
        var results = new List<VisualRenderResult>();
        foreach (VisualLicense license in new[] { VisualLicense.Light, VisualLicense.Pro })
        {
            foreach (string language in new[] { "ru", "en" })
            {
                var scenarios = new[]
                {
                    new VisualScenario(license, language, "main", null,
                        Configure: vm => ConfigureMainPresets(vm, language)),
                    new VisualScenario(license, language, "base-settings", "effects"),
                    new VisualScenario(license, language, "base-settings", "engineering"),
                };

                foreach (VisualScenario scenario in scenarios)
                {
                    VisualRenderResult result = WpfVisualHarness.Render(scenario, ctx =>
                    {
                        MainViewModel vm = ctx.Vm;
                        string expectedLicense = license == VisualLicense.Pro ? "PRO" : "Light";
                        Assert.Contains(expectedLicense, vm.DeviceLicenseText);
                        Assert.True(vm.IsDeviceConnected);

                        if (scenario.PageKey == "main")
                        {
                            var page = Assert.Single(Descendants<MainPage>(ctx.Window));
                            var range = Assert.IsType<SliderField>(page.FindName("MainMotionRangeField"));
                            Assert.True(range.IsVisible);
                            Assert.True(vm.WindowWidth > 0);
                            AssertMainPresetCards(page, vm);
                        }
                        else if (scenario.BaseTab == "effects")
                        {
                            var page = Assert.Single(Descendants<EffectsPage>(ctx.Window));
                            SliderField[] fields = Descendants<SliderField>(page).ToArray();
                            Assert.Equal(10, fields.Length);
                            Assert.All(fields, f => Assert.True(f.ActualWidth > 0 && f.ActualHeight > 0));
                            Assert.Single(fields.Select(f => f.LabelColumnWidth).Distinct());

                            foreach (string cardName in new[] { "MainEffectsCard", "SoftStopCard", "DirectXCard" })
                            {
                                var card = Assert.IsType<ContentControl>(page.FindName(cardName));
                                Assert.True(card.ActualWidth > 200 && card.ActualHeight > 80,
                                    $"{cardName} collapsed: {card.ActualWidth}x{card.ActualHeight}");
                            }

                            var soft = Assert.IsType<ContentControl>(page.FindName("SoftStopCard"));
                            var dx = Assert.IsType<ContentControl>(page.FindName("DirectXCard"));
                            Assert.InRange(soft.ActualHeight, dx.ActualHeight - 1, dx.ActualHeight + 1);

                            var dynamicField = Assert.IsType<SliderField>(page.FindName("DynamicDampeningField"));
                            if (license == VisualLicense.Light)
                            {
                                Assert.True(dynamicField.IsProLocked);
                                Assert.False(dynamicField.IsEnabled);
                            }
                            else
                            {
                                Assert.False(dynamicField.IsProLocked);
                                Assert.True(dynamicField.IsEnabled);
                            }
                        }
                        else
                        {
                            var page = Assert.Single(Descendants<EngineeringPage>(ctx.Window));
                            Assert.Equal(8, Descendants<SliderField>(page).Count());
                            var basePage = Assert.Single(Descendants<BaseSettingsPage>(ctx.Window));
                            var scroll = Assert.IsType<ScrollViewer>(basePage.FindName("TabScroll"));
                            Assert.True(scroll.ScrollableHeight <= 1.0,
                                $"Engineering must fit without scrolling at 1280x720: scrollable={scroll.ScrollableHeight:0.0}");
                            foreach (string cardName in new[] { "MotorCard", "EncoderCard", "CalibrationCard", "ControllerCard", "ServiceCard" })
                            {
                                var card = Assert.IsType<ContentControl>(page.FindName(cardName));
                                Assert.True(card.ActualWidth > 200 && card.ActualHeight > 40,
                                    $"{cardName} collapsed: {card.ActualWidth}x{card.ActualHeight}");
                                Point top = card.TranslatePoint(new Point(0, 0), scroll);
                                Point bottom = card.TranslatePoint(new Point(0, card.ActualHeight), scroll);
                                Assert.True(top.Y >= -1 && bottom.Y <= scroll.ActualHeight + 1,
                                    $"{cardName} outside viewport: {top.Y:0.0}..{bottom.Y:0.0} of {scroll.ActualHeight:0.0}");
                            }

                            var speedField = Assert.IsType<SliderField>(page.FindName("SpeedBufferSizeField"));
                            if (license == VisualLicense.Light)
                            {
                                Assert.True(speedField.IsProLocked);
                                Assert.False(speedField.IsEnabled);
                            }
                            else
                            {
                                Assert.False(speedField.IsProLocked);
                                Assert.True(speedField.IsEnabled);
                            }
                        }
                    });

                    Assert.True(File.Exists(result.FilePath));
                    Assert.Equal(1280, result.PixelWidth);
                    Assert.Equal(720, result.PixelHeight);
                    results.Add(result);
                }
            }
        }

        Assert.Equal(12, results.Count);
        Assert.Equal(12, results.Select(r => r.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(results, r => Assert.True(r.FileSizeBytes > 5000));
        });
    }

    private static DevicePreset QuickPreset(string name, long motion, long total, long power)
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.MotionRange, motion),
            new(FieldId.TotalEffectStrength, total),
            new(FieldId.IntegratedSpringStrength, 0),
            new(FieldId.StaticDampeningStrength, 2),
            new(FieldId.DynamicDampeningStrength, 12),
            new(FieldId.SoftStopRange, 10),
            new(FieldId.SoftStopStrength, 100),
            new(FieldId.SoftStopDampeningStrength, 0),
            new(FieldId.DirectXSpringStrength, 0),
            new(FieldId.DirectXConstantStrength, 100),
            new(FieldId.DirectXPeriodicStrength, 30),
            new(FieldId.DirectXConstantDirection, -1),
            new(FieldId.PowerLimit, power),
        ]);

    private static void ConfigureMainPresets(MainViewModel vm, string lang)
    {
        bool ru = lang == "ru";
        DevicePreset active = QuickPreset(ru ? "GT3 — базовая настройка" : "GT3 — base setup", 540, 100, 50);
        DevicePreset longBound = QuickPreset(
            ru ? "Нюрбургринг 24 часа — выносливость" : "Nürburgring 24 Hours — Endurance", 900, 75, 80);
        DevicePreset longName = QuickPreset(
            ru ? "Чемпионат по выносливости — длинное название пресета для проверки 2026"
               : "Endurance Prototype Championship Setup With A Very Long Preset Name 2026",
            1080, 95, 100);
        DevicePreset unbound = QuickPreset(ru ? "Дрифт — короткая база" : "Drift — short base", 720, 60, 65);
        vm.Presets.ReplacePresets([active, longBound, longName, unbound], selectId: null);
        vm.Presets.UpdateGameBindings(
        [
            new GameBindingSnapshot(Guid.NewGuid(), "Le Mans Ultimate", active.Id),
            new GameBindingSnapshot(Guid.NewGuid(),
                ru ? "Assetto Corsa Competizione — гонка на выносливость 24 часа"
                   : "Assetto Corsa Competizione — 24 Hours Endurance Race", longBound.Id),
            new GameBindingSnapshot(Guid.NewGuid(), "iRacing", longBound.Id),
            new GameBindingSnapshot(Guid.NewGuid(), "rFactor 2", longName.Id),
        ]);
    }

    private static Rect BoundsIn(FrameworkElement element, Visual ancestor)
    {
        GeneralTransform transform = element.TransformToAncestor(ancestor);
        return transform.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    }

    private static void AssertMainPresetCards(MainPage page, MainViewModel vm)
    {
        var items = Assert.IsAssignableFrom<ItemsControl>(page.FindName("QuickPresetItems"));
        NavButton[] rows = Descendants<NavButton>(items).ToArray();
        Assert.Equal(vm.Presets.Items.Count, rows.Length);
        Assert.Equal(4, rows.Length);

        PresetListItemViewModel activeItem = Assert.Single(vm.Presets.Items, i => i.IsActive);
        NavButton activeRow = Assert.Single(rows, r => ReferenceEquals(r.CommandParameter, activeItem));
        activeRow.ApplyTemplate();
        var chrome = Assert.IsType<Border>(activeRow.Template.FindName("Chrome", activeRow));
        Assert.Equal(
            ((SolidColorBrush)Application.Current!.FindResource("ActiveSurfaceBrush")).Color,
            ((SolidColorBrush)chrome.Background).Color);

        System.Windows.Shapes.Path check = Assert.Single(
            Descendants<System.Windows.Shapes.Path>(activeRow), p =>
                ReferenceEquals(p.Data, Application.Current.FindResource("CheckGeometry")));
        Assert.Equal(Visibility.Visible, check.Visibility);
        Assert.Equal(24, check.Width, 1);
        Assert.Equal(24, check.Height, 1);
        Assert.Equal(
            ((SolidColorBrush)Application.Current.FindResource("OnAccentBrush")).Color,
            ((SolidColorBrush)check.Stroke).Color);
        Rect checkBounds = BoundsIn(check, page);
        Rect rowBounds = BoundsIn(activeRow, page);
        Assert.InRange(Math.Abs((checkBounds.Top + checkBounds.Height / 2) - (rowBounds.Top + rowBounds.Height / 2)), 0, 2);
        Assert.True(checkBounds.Right <= rowBounds.Right, "active check exceeds card bounds");

        TextBlock[] visibleTexts = Descendants<TextBlock>(activeRow)
            .Where(t => t.Visibility == Visibility.Visible && t.Text.Length > 0)
            .ToArray();
        Assert.All(visibleTexts, t => Assert.True(
            BoundsIn(t, page).Right <= checkBounds.Left - 4,
            $"active check overlaps text '{t.Text}': textRight={BoundsIn(t, page).Right:0.0} checkLeft={checkBounds.Left:0.0}"));
        Assert.DoesNotContain(visibleTexts, t =>
            t.Text is "Активный" or "Active" or "Совпадает с базой" or "Matches base");

        foreach (PresetListItemViewModel item in vm.Presets.Items)
        {
            NavButton row = Assert.Single(rows, r => ReferenceEquals(r.CommandParameter, item));
            TextBlock name = Assert.Single(Descendants<TextBlock>(row), t => t.Text == item.Name);
            Assert.Equal(TextTrimming.CharacterEllipsis, name.TextTrimming);
            Assert.Equal(item.Name, name.ToolTip);
            Assert.Equal(vm.PresetFontSize, name.FontSize, 2);
            TextBlock summary = Assert.Single(Descendants<TextBlock>(row), t => t.Text == item.SummaryText);
            Assert.Equal(item.SummaryText, summary.ToolTip);
            Assert.Equal(vm.QuickPresetSecondaryFontSize, summary.FontSize, 2);
            Assert.InRange(vm.FooterFontSize - summary.FontSize, 1, 2);
            Assert.Contains("°", item.SummaryText);
            Assert.Contains("FFB ", item.SummaryText);
            Assert.Contains("%", item.SummaryText);
            Assert.Contains("PL ", item.SummaryText);

            if (item.HasBoundGames)
            {
                TextBlock game = Assert.Single(Descendants<TextBlock>(row), t => t.Text == item.BoundGamesText);
                Assert.True(game.IsVisible);
                Assert.Equal(item.BoundGamesToolTip, game.ToolTip);
                Assert.Equal(TextTrimming.CharacterEllipsis, game.TextTrimming);
                Assert.Equal(summary.FontSize, game.FontSize, 2);
            }
            else
            {
                Assert.DoesNotContain(Descendants<TextBlock>(row).Where(t => t.IsVisible),
                    t => t.Text == item.BoundGamesText && item.BoundGamesText.Length > 0);
            }
        }

        ScrollViewer scroll = Assert.Single(Descendants<ScrollViewer>(Assert.IsType<ListBox>(items)));
        Assert.Equal(ScrollBarVisibility.Auto, scroll.VerticalScrollBarVisibility);
        Assert.Equal(ScrollBarVisibility.Disabled, scroll.HorizontalScrollBarVisibility);
    }
}
