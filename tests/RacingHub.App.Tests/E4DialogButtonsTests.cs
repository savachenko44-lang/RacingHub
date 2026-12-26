using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RacingHub.App.Localization;
using RacingHub.App.Views;

namespace RacingHub.App.Tests;

/// <summary>E4 visual follow-up: every action button in every application
/// dialog uses a minimum width and expands with its RU/EN content; rendered
/// PNGs are saved for inspection.</summary>
[Collection("WpfSta")]
public sealed class E4DialogButtonsTests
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

    private static double MeasureButtonText(Button button, string text)
    {
        var typeface = new Typeface(button.FontFamily, button.FontStyle, button.FontWeight, button.FontStretch);
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            button.FontSize,
            Brushes.Black,
            VisualTreeHelper.GetDpi(button).PixelsPerDip);
        return formatted.WidthIncludingTrailingWhitespace;
    }

    private static bool TryGetActionText(Button button, out string text)
    {
        if (button.Content is string s && !string.IsNullOrWhiteSpace(s))
        {
            text = s;
            return true;
        }

        if (button.Content is DependencyObject)
        {
            TextBlock? label = Descendants<TextBlock>(button)
                .FirstOrDefault(t => t.IsVisible && !string.IsNullOrWhiteSpace(t.Text));
            if (label is not null)
            {
                text = label.Text;
                return true;
            }
        }

        text = string.Empty;
        return false;
    }

    private static double MeasureContentWidth(Button button, string text)
    {
        if (button.Content is FrameworkElement content && button.Content is not string)
        {
            return content.DesiredSize.Width;
        }

        return MeasureButtonText(button, text);
    }

    private static void AssertButtonsFit(Window dialog, string dialogName, string lang, bool allowFixedWidth = false)
    {
        dialog.UpdateLayout();
        Button[] buttons = Descendants<Button>(dialog)
            .Where(b => b.IsVisible && TryGetActionText(b, out _))
            .ToArray();
        Assert.NotEmpty(buttons);

        Style[] allowedStyles =
        [
            (Style)Application.Current!.FindResource("PrimaryButton"),
            (Style)Application.Current.FindResource("SecondaryButton"),
            (Style)Application.Current.FindResource("SecondaryWideButton"),
            (Style)Application.Current.FindResource("FooterSaveButton"),
            (Style)Application.Current.FindResource("LanguageButton"),
            (Style)Application.Current.FindResource("LanguageButtonRu"),
            (Style)Application.Current.FindResource("LanguageButtonEn"),
            (Style)Application.Current.FindResource(typeof(Button)),
        ];
        Thickness[] allowedPaddings =
        [
            new(14, 4, 14, 4),
            new(14, 2, 14, 2),
            new(8, 4, 8, 4),
            new(10, 2, 10, 2),
        ];

        foreach (Button button in buttons)
        {
            Assert.True(TryGetActionText(button, out string text));
            button.ApplyTemplate();
            double textWidth = MeasureContentWidth(button, text);
            double available = button.ActualWidth
                - button.BorderThickness.Left - button.BorderThickness.Right
                - button.Padding.Left - button.Padding.Right;
            Assert.True(
                textWidth <= available + 0.75,
                $"{dialogName}/{lang}: '{text}' width {textWidth:0.0} > available {available:0.0} (button {button.ActualWidth:0.0})");
            Assert.True(button.ActualWidth + 0.5 >= button.MinWidth,
                $"{dialogName}/{lang}: '{text}' width {button.ActualWidth:0.0} below MinWidth {button.MinWidth:0.0}");
            if (!allowFixedWidth)
            {
                Assert.True(double.IsNaN(button.Width),
                    $"{dialogName}/{lang}: '{text}' must auto-size instead of fixed Width={button.Width}");
                double minimumMinWidth = dialogName == "welcome" ? 48 : 110;
                Assert.True(button.MinWidth >= minimumMinWidth,
                    $"{dialogName}/{lang}: '{text}' MinWidth {button.MinWidth} below concrete minimum {minimumMinWidth}");
            }
            else
            {
                Assert.True(!double.IsNaN(button.Width) && button.Width > 0,
                    $"{dialogName}/{lang}: '{text}' fixed-width contract needs positive Width (got {button.Width})");
            }

            Style? effectiveStyle = button.Style ?? button.TryFindResource(typeof(Button)) as Style;
            Assert.NotNull(effectiveStyle);
            Assert.Contains(effectiveStyle!, allowedStyles);
            Assert.Contains(button.Padding, allowedPaddings);
            Assert.True(button.ActualHeight >= 30 && (button.Height >= 30 || button.MinHeight >= 30),
                $"{dialogName}/{lang}: '{text}' needs concrete height >= 30 (Height={button.Height}, MinHeight={button.MinHeight}, Actual={button.ActualHeight})");
            if (!double.IsNaN(button.Height))
            {
                double expectedHeight = Math.Max(button.Height, button.MinHeight);
                Assert.InRange(button.ActualHeight, expectedHeight - 1, expectedHeight + 1);
            }
        }
    }

    private static void RenderPng(Window dialog, string path)
    {
        dialog.UpdateLayout();
        int width = (int)Math.Ceiling(Math.Max(1, dialog.ActualWidth));
        int height = (int)Math.Ceiling(Math.Max(1, dialog.ActualHeight));
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(dialog);
        using var stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        encoder.Save(stream);
        Assert.True(new FileInfo(path).Length > 3000, $"render too small: {path}");
    }

    [Theory]
    [InlineData("ru")]
    [InlineData("en")]
    public void AllDialogs_RuEn_ActionButtonsUseMinWidthAndFitTheirText(string lang)
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService(lang);
            string dfuMessage = loc["Page_Eng_DfuConfirmMessage"];
            Assert.DoesNotContain("USB", dfuMessage, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("24", dfuMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(lang == "ru" ? "Продолжить?" : "Continue?", dfuMessage, StringComparison.Ordinal);
            string dir = Path.Combine(
                Path.GetTempPath(), "RacingHubVerification-E4", "dialogs");
            Directory.CreateDirectory(dir);
            string samplePreset = lang == "ru"
                ? "Очень длинное название пресета для проверки"
                : "Very long preset name for layout verification";

            var dialogs = new (string Name, Func<Window> Create, bool AllowFixedWidth)[]
            {
                ("confirm-engineering", () => new ConfirmDialog(
                    loc["Confirm_EngTitle"],
                    loc["Confirm_EngMessage"] + "\n\n" + loc["Confirm_EngMessage2"],
                    loc["Common_Continue"], loc["Common_Cancel"],
                    showWarningIcon: true, cancelIsDefault: true), false),
                ("confirm-dfu", () => new ConfirmDialog(
                    loc["Dialog_Dfu_Title"], loc["Page_Eng_DfuConfirmMessage"],
                    loc["Dialog_Dfu_Confirm"], loc["Common_Cancel"]), false),
                ("confirm-reboot", () => new ConfirmDialog(
                    loc["Footer_Reboot"], loc["Dialog_RebootUnsavedMessage"],
                    loc["Common_Apply"], loc["Common_Cancel"]), false),
                ("confirm-save-preset", () => new ConfirmDialog(
                    loc["Dialog_PresetUpdate_Title"],
                    string.Format(CultureInfo.InvariantCulture, loc["Dialog_PresetUpdate_Message"], samplePreset),
                    loc["Dialog_PresetUpdate_Confirm"], loc["Common_Cancel"]), false),
                ("confirm-delete", () => new ConfirmDialog(
                    loc["Dialog_PresetDelete_Title"],
                    string.Format(CultureInfo.InvariantCulture, loc["Dialog_PresetDelete_Message"], samplePreset),
                    loc["Dialog_PresetDelete_Confirm"], loc["Common_Cancel"], danger: true), false),
                ("power-limit-choice", () => new PowerLimitChoiceDialog(
                    loc["Dialog_PresetPowerLimit_Title"],
                    loc["Dialog_PresetPowerLimit_Question"] + "\n"
                        + string.Format(CultureInfo.InvariantCulture, loc["Dialog_PresetPowerLimit_Current"], 50) + "\n"
                        + string.Format(CultureInfo.InvariantCulture, loc["Dialog_PresetPowerLimit_Preset"], 80),
                    loc["Dialog_PresetPowerLimit_KeepCurrent"], loc["Dialog_PresetPowerLimit_Change"]), false),
                ("preset-consent-bind", () => new PresetPowerLimitConsentDialog(
                    loc["Consent_Dialog_Title"],
                    string.Format(CultureInfo.InvariantCulture, loc["Consent_GameLabel"], "Assetto Corsa Competizione"),
                    string.Format(CultureInfo.InvariantCulture, loc["Consent_PresetReplacedLabel"], "Preset A", "Preset B"),
                    40, loc["Consent_CheckboxText"], loc["Consent_HintText"],
                    loc["Common_Cancel"], loc["Consent_Apply"], false), false),
                ("preset-consent-manage", () => new PresetPowerLimitConsentDialog(
                    loc["Consent_Dialog_Title_Manage"],
                    string.Format(CultureInfo.InvariantCulture, loc["Consent_GameLabel"], "Assetto Corsa Competizione"),
                    string.Format(CultureInfo.InvariantCulture, loc["Consent_PresetLabel"], "Preset A"),
                    40, loc["Consent_CheckboxText"], loc["Consent_HintText"],
                    loc["Common_Cancel"], loc["Consent_Save"], true), false),
                ("text-input", () => new TextInputDialog(
                    loc["Dialog_PresetCreate_Title"], loc["Dialog_Preset_NameLabel"], "My preset",
                    loc["Dialog_PresetCreate_Confirm"], loc["Common_Cancel"],
                    hintText: loc["Dialog_PresetCreate_Hint"]), false),
                ("game-edit", () => new GameEditDialog(
                    loc["Dialog_GameEdit_Title"], loc["Dialog_Game_NameLabel"], "Example Game",
                    loc["Dialog_Game_PathLabel"], @"C:\Games\example.exe",
                    loc["Dialog_Game_Confirm"], loc["Common_Cancel"], loc["Dialog_Game_Browse"],
                    loc["Dialog_Game_NameInvalid"], loc["Dialog_Game_PathInvalid"], loc["Dialog_Game_PathDuplicate"],
                    _ => true, _ => true, () => null), false),
                ("update", () => new UpdateDialog(
                    loc["Update_DialogTitle"],
                    string.Format(CultureInfo.InvariantCulture, loc["Update_CurrentVersion"], RacingHub.App.AppVersion.DisplayText),
                    string.Format(CultureInfo.InvariantCulture, loc["Update_LatestVersion"], "v0.5.1"),
                    loc["Update_OpenRelease"], loc["Update_OpenFailed"], loc["Common_Close"],
                    "https://example.invalid/release"), false),
                ("support", () => new SupportDialog(
                    loc["About_Support"], loc["About_SupportText"], loc["About_SupportThanks"],
                    loc["About_SupportOpenFailed"], loc["Common_Close"]), false),
                ("text-info", () => new TextInfoDialog("MIT License", "License text", loc["Common_Close"], compact: true), false),
                ("welcome", () => new WelcomeDialog
                {
                    DataContext = TestVms.Create(loc, "main", _ => { }, _ => { }),
                }, false),
                ("pedals-settings", () => new PedalsSettingsDialog(TestVms.CreatePedals(loc, null)), false),
                ("calibration", () => new CalibrationDialog(TestVms.CreatePedals(loc, null), isGas: false, zeroKind: true), true),
            };

            foreach ((string name, Func<Window> create, bool allowFixedWidth) in dialogs)
            {
                Window dialog = create();
                try
                {
                    dialog.Show();
                    PumpMs(180);
                    dialog.UpdateLayout();
                    AssertButtonsFit(dialog, name, lang, allowFixedWidth);
                    if (name == "support")
                    {
                        var monobank = Assert.IsType<Button>(dialog.FindName("MonobankButton"));
                        Assert.True(monobank.IsVisible && monobank.IsEnabled);
                        Assert.True(TryGetActionText(monobank, out string monobankText));
                        Assert.Equal("Monobank", monobankText);
                        Assert.True(monobank.ActualWidth >= 240,
                            $"{lang}: MonobankButton width {monobank.ActualWidth:0.0} < 240");
                    }
                    RenderPng(dialog, Path.Combine(dir, $"e4-dialog-{name}-{lang}.png"));
                }
                finally
                {
                    try { dialog.Close(); } catch { }
                }
            }
        });
    }

    [Fact]
    public void ConfirmDialog_ClippedTexts_ExpandBeyondMinimumWidth()
    {
        StaTestHost.Run(() =>
        {
            foreach (string lang in new[] { "ru", "en" })
            {
                var loc = new LocalizationService(lang);
                foreach ((string name, string title, string message, string confirm) in new[]
                         {
                             ("dfu", loc["Dialog_Dfu_Title"], loc["Page_Eng_DfuConfirmMessage"], loc["Dialog_Dfu_Confirm"]),
                             ("engineering", loc["Confirm_EngTitle"], loc["Confirm_EngMessage"], loc["Common_Continue"]),
                         })
                {
                    var dialog = new ConfirmDialog(
                        title, message, confirm, loc["Common_Cancel"],
                        showWarningIcon: name != "dfu");
                    try
                    {
                        dialog.Show();
                        PumpMs(150);
                        dialog.UpdateLayout();
                        var confirmButton = (Button)dialog.FindName("ConfirmButton")!;
                        Assert.Equal(confirm, confirmButton.Content);
                        AssertButtonsFit(dialog, "confirm-" + name, lang);
                    }
                    finally
                    {
                        try { dialog.Close(); } catch { }
                    }
                }
            }
        });
    }

    [Theory]
    [InlineData(
        "ru",
        "Переход в DFU",
        "Перейти в DFU",
        "Перейти в DFU",
        "Контроллер перейдёт в режим DFU (загрузчик STM32) и исчезнет из приложения. Прошивка не изменяется. Для возврата в обычный режим выключите и снова включите питание базы.\n\nПродолжить?")]
    [InlineData(
        "en",
        "Enter DFU",
        "Enter DFU",
        "Switch to DFU",
        "The controller will enter DFU mode (STM32 bootloader) and disappear from the application. The firmware will remain unchanged. To return to normal mode, power the wheelbase off and back on.\n\nContinue?")]
    public void DfuConfirmation_UsesApprovedExactTexts_AndProductionDialogWithoutWarningIcon(
        string lang, string expectedTitle, string expectedButton, string expectedConfirm, string expectedMessage)
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService(lang);
            Assert.Equal(expectedTitle, loc["Dialog_Dfu_Title"]);
            Assert.Equal(expectedButton, loc["Page_Eng_DfuButton"]);
            Assert.Equal(expectedConfirm, loc["Dialog_Dfu_Confirm"]);
            Assert.Equal(expectedMessage, loc["Page_Eng_DfuConfirmMessage"]);

            var dialog = new ConfirmDialog(
                loc["Dialog_Dfu_Title"],
                loc["Page_Eng_DfuConfirmMessage"],
                loc["Dialog_Dfu_Confirm"],
                loc["Common_Cancel"]);
            try
            {
                dialog.Show();
                PumpMs(150);
                dialog.UpdateLayout();
                Assert.Equal(expectedTitle, ((TextBlock)dialog.FindName("TitleText")!).Text);
                Assert.Equal(expectedMessage, ((TextBlock)dialog.FindName("MessageText")!).Text);
                Assert.Equal(expectedConfirm, ((Button)dialog.FindName("ConfirmButton")!).Content);
                Assert.Equal(Visibility.Collapsed, ((Grid)dialog.FindName("WarningIcon")!).Visibility);
                AssertButtonsFit(dialog, "confirm-dfu", lang);
            }
            finally
            {
                try { dialog.Close(); } catch { }
            }
        });
    }
}
