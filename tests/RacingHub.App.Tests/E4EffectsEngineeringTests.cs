using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FFBeast.Core.Protocol;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;
using RacingHub.App.Tests.VisualVerification;

namespace RacingHub.App.Tests;

/// <summary>E4: FFB Effects and Engineering redesign, unified inline grid,
/// Torque UI removal and reusable Light/PRO visual verification.</summary>
[Collection("WpfSta")]
public sealed class E4EffectsEngineeringTests
{
    private static readonly string[] EffectFieldNames =
    [
        "TotalEffectField", "IntegratedSpringField", "StaticDampeningField", "DynamicDampeningField",
        "SoftStopRangeField", "SoftStopStrengthField", "SoftStopDampeningField",
        "DxSpringField", "DxConstantField", "DxPeriodicField",
    ];

    private static readonly string[] EngineeringSliderNames =
    [
        "PowerLimitField", "BrakingLimitField", "CalibrationMagnitudeField", "CalibrationSpeedField",
        "PGainField", "IGainField", "PositionSmoothingField", "SpeedBufferSizeField",
    ];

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

    private static double MeasureTextWidth(TextBlock label)
    {
        var typeface = new Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch);
        var text = new FormattedText(
            label.Text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            label.FontSize,
            Brushes.Black,
            VisualTreeHelper.GetDpi(label).PixelsPerDip);
        return text.WidthIncludingTrailingWhitespace;
    }

    private static void AssertInlineLabel(SliderField field, double expectedColumnWidth)
    {
        Assert.True(field.InlineLabel, $"{field.Name ?? field.LabelText}: InlineLabel must be true");
        Assert.Equal(expectedColumnWidth, field.LabelColumnWidth, 3);

        TextBlock label = Descendants<TextBlock>(field).Single(t =>
            t.Visibility == Visibility.Visible && t.Text == field.LabelText);
        Assert.Equal(field.LabelText, label.ToolTip?.ToString());
        Assert.Equal(TextTrimming.CharacterEllipsis, label.TextTrimming);
        double textWidth = MeasureTextWidth(label);
        Assert.True(
            textWidth <= expectedColumnWidth - 4 + 0.75,
            $"{field.Name}: '{field.LabelText}' width {textWidth:0.0} exceeds label column {expectedColumnWidth - 4:0.0}");
    }

    private static void AssertUniformTrackWidths(IEnumerable<SliderField> fields)
    {
        Slider[] sliders = fields
            .Select(f => (Slider)f.FindName("ValueSlider")!)
            .ToArray();
        Assert.NotEmpty(sliders);
        double expected = sliders[0].ActualWidth;
        Assert.True(expected > 80, $"slider track too short: {expected:0.0}");
        foreach (Slider slider in sliders)
        {
            Assert.InRange(slider.ActualWidth, expected - 1.0, expected + 1.0);
        }
    }

    [Theory]
    [InlineData("ru")]
    [InlineData("en")]
    public void EffectsPage_AllParametersInlineAndAligned_At1280x720(string lang)
    {
        StaTestHost.Run(() =>
        WpfVisualHarness.Render(
            new VisualScenario(VisualLicense.Pro, lang, "base-settings", "effects"),
            ctx =>
            {
                var page = Assert.Single(Descendants<EffectsPage>(ctx.Window));
                MainViewModel vm = ctx.Vm;

                var fields = EffectFieldNames
                    .Select(name => Assert.IsType<SliderField>(page.FindName(name)))
                    .ToArray();
                Assert.Equal(10, Descendants<SliderField>(page).Count());
                Assert.DoesNotContain(Descendants<SliderField>(page),
                    f => f.LabelText == vm.Loc["Page_Main_MotionRange"]
                        || f.LabelText == vm.Loc["Page_Main_RotationRange"]);

                foreach (SliderField field in fields)
                {
                    AssertInlineLabel(field, vm.EffectsLabelColumnWidth);
                    Assert.Equal(vm.E83ValueBoxWidth, field.ValueBoxWidth, 3);
                    var box = Assert.IsType<NumericValueBox>(field.FindName("ValueTextBox"));
                    Assert.InRange(box.ActualWidth, vm.E83ValueBoxWidth - 1, vm.E83ValueBoxWidth + 1);
                }

                Assert.Equal("100", fields[0].Maximum.ToString(CultureInfo.InvariantCulture));
                Assert.Equal(1, fields[4].Minimum);
                Assert.Equal(45, fields[4].Maximum);

                AssertUniformTrackWidths(fields);

                // Top section spans the page and holds two equal columns.
                var mainCard = Assert.IsType<ContentControl>(page.FindName("MainEffectsCard"));
                var softCard = Assert.IsType<ContentControl>(page.FindName("SoftStopCard"));
                var dxCard = Assert.IsType<ContentControl>(page.FindName("DirectXCard"));
                Assert.True(mainCard.ActualWidth > softCard.ActualWidth * 1.8,
                    $"main width {mainCard.ActualWidth}, bottom card width {softCard.ActualWidth}");
                Assert.InRange(softCard.ActualWidth, dxCard.ActualWidth - 1, dxCard.ActualWidth + 1);
                Assert.InRange(softCard.ActualHeight, dxCard.ActualHeight - 1, dxCard.ActualHeight + 1);
                Rect softTitle = BoundsIn(Descendants<TextBlock>(softCard)
                    .First(t => t.Text == vm.Loc["Page_Effects_SoftStop"]), page);
                Rect dxTitle = BoundsIn(Descendants<TextBlock>(dxCard)
                    .First(t => t.Text == vm.Loc["Page_Effects_DirectX"]), page);
                Assert.InRange(Math.Abs(softTitle.Top - dxTitle.Top), 0, 1);

                // DirectX toggle is aligned with the numeric field's right edge.
                var toggle = Assert.IsType<ToggleField>(page.FindName("InvertConstantToggle"));
                var pill = Assert.IsType<Grid>(toggle.FindName("PillGrid"));
                NumericValueBox dxBox = Assert.IsType<NumericValueBox>(fields[9].FindName("ValueTextBox"));
                Rect pillBounds = BoundsIn(pill, page);
                Rect boxBounds = BoundsIn(dxBox, page);
                Assert.InRange(Math.Abs(pillBounds.Right - boxBounds.Right), 0, 1.5);
            }));
    }

    [Theory]
    [InlineData("ru")]
    [InlineData("en")]
    public void EngineeringPage_AllGroupsInlineGridAndControls_At1280x720(string lang)
    {
        StaTestHost.Run(() =>
        WpfVisualHarness.Render(
            new VisualScenario(VisualLicense.Pro, lang, "base-settings", "engineering"),
            ctx =>
            {
                var page = Assert.Single(Descendants<EngineeringPage>(ctx.Window));
                MainViewModel vm = ctx.Vm;

                foreach (string cardName in new[] { "MotorCard", "EncoderCard", "CalibrationCard", "ControllerCard", "ServiceCard" })
                {
                    var card = Assert.IsType<ContentControl>(page.FindName(cardName));
                    Assert.True(card.ActualHeight > 40 && card.ActualWidth > 200,
                        $"{cardName}: empty or collapsed card {card.ActualWidth}x{card.ActualHeight}");
                }

                var fields = EngineeringSliderNames
                    .Select(name => Assert.IsType<SliderField>(page.FindName(name)))
                    .ToArray();
                Assert.Equal(8, Descendants<SliderField>(page).Count());
                foreach (SliderField field in fields)
                {
                    AssertInlineLabel(field, vm.EngineeringLabelColumnWidth);
                    Assert.Equal(vm.E83ValueBoxWidth, field.ValueBoxWidth, 3);
                    var box = Assert.IsType<NumericValueBox>(field.FindName("ValueTextBox"));
                    Assert.InRange(box.ActualWidth, vm.E83ValueBoxWidth - 1, vm.E83ValueBoxWidth + 1);
                }

                AssertUniformTrackWidths(fields);

                // Numeric-only editors keep the existing NumericValueBox semantics.
                var poleBox = Assert.IsType<NumericValueBox>(page.FindName("PolePairsBox"));
                var cprBox = Assert.IsType<NumericValueBox>(page.FindName("EncoderCprBox"));
                Assert.Equal(1, poleBox.Minimum);
                Assert.Equal(99, poleBox.Maximum);
                Assert.Equal(1, cprBox.Minimum);
                Assert.Equal(65535, cprBox.Maximum);
                Assert.InRange(poleBox.ActualWidth, vm.E83ValueBoxWidth - 1, vm.E83ValueBoxWidth + 1);
                Assert.InRange(cprBox.ActualWidth, vm.E83ValueBoxWidth - 1, vm.E83ValueBoxWidth + 1);

                foreach (string key in new[] { "Page_Eng_PolePairs", "Page_Eng_EncoderCpr" })
                {
                    TextBlock label = Descendants<TextBlock>(page).Single(t =>
                        t.Visibility == Visibility.Visible && t.Text == vm.Loc[key]);
                    Assert.True(
                        MeasureTextWidth(label) <= vm.EngineeringLabelColumnWidth - 4 + 0.75,
                        $"'{label.Text}' exceeds Engineering label column");
                    Assert.Equal(label.Text, label.ToolTip?.ToString());
                }

                void AssertToggleAligned(string toggleName, FrameworkElement referenceBox)
                {
                    var toggle = Assert.IsType<ToggleField>(page.FindName(toggleName));
                    var pill = Assert.IsType<Grid>(toggle.FindName("PillGrid"));
                    Rect pillBounds = BoundsIn(pill, page);
                    Rect boxBounds = BoundsIn(referenceBox, page);
                    Assert.InRange(Math.Abs(pillBounds.Right - boxBounds.Right), 0, 1.5);
                }

                AssertToggleAligned("EnableForcesToggle", poleBox);
                AssertToggleAligned("InvertJoystickToggle", cprBox);
                AssertToggleAligned("InvertForceToggle", cprBox);
                AssertToggleAligned("DebugForcesToggle",
                    Assert.IsType<NumericValueBox>(fields[7].FindName("ValueTextBox")));

                Assert.Equal("%", vm.Engineering.PowerLimitText[^1..]);
                Assert.Empty(Descendants<ComboBox>(page));
                Assert.DoesNotContain(Descendants<TextBlock>(page), t =>
                    t.Visibility == Visibility.Visible
                    && (t.Text.Contains("Н·м", StringComparison.OrdinalIgnoreCase)
                        || t.Text.Contains("Nm", StringComparison.OrdinalIgnoreCase)
                        || t.Text.Contains('≈')));

                Button dfuButton = Assert.Single(Descendants<Button>(page),
                    b => Equals(b.Command, vm.SwitchToDfuCommand));
                Assert.Equal(vm.Loc["Page_Eng_DfuButton"], dfuButton.Content);
                Assert.Equal(lang == "ru" ? "Перейти в DFU" : "Enter DFU", dfuButton.Content);
                var dfuTypeface = new Typeface(dfuButton.FontFamily, dfuButton.FontStyle, dfuButton.FontWeight, dfuButton.FontStretch);
                var dfuText = new FormattedText(
                    dfuButton.Content!.ToString()!,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    dfuTypeface,
                    dfuButton.FontSize,
                    Brushes.Black,
                    VisualTreeHelper.GetDpi(dfuButton).PixelsPerDip);
                Assert.True(dfuText.WidthIncludingTrailingWhitespace <= dfuButton.ActualWidth - 20,
                    $"DFU button text {dfuText.WidthIncludingTrailingWhitespace:0.0} does not fit {dfuButton.ActualWidth:0.0}");
                Assert.False(string.IsNullOrWhiteSpace(vm.Loc["Page_Eng_DfuConfirmMessage"]));
            }));
    }

    [Fact]
    public void TorqueDialogAndEstimateUiCodeRemoved_ProfileValueStillRoundTrips()
    {
        Assert.Null(typeof(EffectsPage).Assembly.GetType("RacingHub.App.Views.TorqueDialog"));
        Assert.Null(typeof(MainViewModel).GetProperty("EstimateText"));
        Assert.Null(typeof(MainViewModel).GetProperty("MotorMaxTorqueNm"));
        Assert.Null(typeof(TelemetryMath).GetMethod("EstimateTorqueNm"));

        string path = Path.Combine(Path.GetTempPath(), "racinghub-e4-torque-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var settings = new AppSettings { Language = "en", SelectedPage = "main", MotorMaxTorqueNm = 20 };
            Assert.True(AppSettingsStore.TrySave(settings, path, out string? error, out _), error);
            AppSettings loaded = AppSettingsStore.LoadWithRecovery(path).Settings;
            Assert.Equal(20, loaded.MotorMaxTorqueNm);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void LightState_ShowsProLocksWithoutLayoutSpecialCases()
    {
        StaTestHost.Run(() =>
        {
            var scenarios = new[]
            {
                new VisualScenario(VisualLicense.Light, "en", "base-settings", "effects"),
                new VisualScenario(VisualLicense.Light, "en", "base-settings", "engineering"),
            };

            foreach (VisualScenario scenario in scenarios)
            {
                WpfVisualHarness.Render(scenario, ctx =>
                {
                MainViewModel vm = ctx.Vm;
                Assert.False(vm.SessionIsRegisteredForTests());
                if (scenario.BaseTab == "effects")
                {
                    Assert.True(vm.Effects.DynamicDampeningProLocked);
                    var page = Assert.Single(Descendants<EffectsPage>(ctx.Window));
                    var field = Assert.IsType<SliderField>(page.FindName("DynamicDampeningField"));
                    Assert.True(field.IsProLocked);
                    var box = Assert.IsType<NumericValueBox>(field.FindName("ValueTextBox"));
                    Assert.False(box.IsVisible);
                    Assert.Contains(Descendants<TextBlock>(field), t =>
                        t.Visibility == Visibility.Visible && t.Text.Contains("PRO", StringComparison.Ordinal));
                }
                    else
                    {
                        Assert.True(vm.Engineering.SpeedBufferSizeProLocked);
                        var page = Assert.Single(Descendants<EngineeringPage>(ctx.Window));
                        var field = Assert.IsType<SliderField>(page.FindName("SpeedBufferSizeField"));
                        Assert.True(field.IsProLocked);
                        var box = Assert.IsType<NumericValueBox>(field.FindName("ValueTextBox"));
                        Assert.False(box.IsVisible);
                        Assert.Contains(Descendants<TextBlock>(field), t =>
                            t.Visibility == Visibility.Visible && t.Text.Contains("PRO", StringComparison.Ordinal));
                    }
                });
            }
        });
    }
}

internal static class E4TestExtensions
{
    public static bool SessionIsRegisteredForTests(this MainViewModel vm) =>
        vm.DeviceLicenseText.Contains("PRO", StringComparison.Ordinal)
        && !vm.DeviceLicenseText.Contains("Light", StringComparison.Ordinal);
}
