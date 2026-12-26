using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RacingHub.App.Localization;
using RacingHub.App.Tests.VisualVerification;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;

namespace RacingHub.App.Tests;

/// <summary>
/// E9-fix targeted visual regressions: readable selected text in HubTextBox
/// (including High Contrast tokens and dialog/search fields), localized and
/// unclipped preset-name dialog text, and unclipped Pedals action buttons.
/// Uses only standalone dialogs or the test-only fake session through
/// <see cref="WpfVisualHarness"/>; never touches the real user profile.
/// </summary>
[Collection("WpfSta")]
public sealed class E9VisualFixTests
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

    private static Color TokenColor(string key)
        => ((SolidColorBrush)Application.Current!.FindResource(key)).Color;

    private static RenderTargetBitmap RenderWindow(Window window)
    {
        window.UpdateLayout();
        int width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        int height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(window);
        return target;
    }

    private static (int SurfacePixels, int GlyphPixels) CountSelectionPixels(
        Window window, FrameworkElement element, Color surface, Color glyph)
    {
        window.UpdateLayout();
        int w = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var target = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        target.Render(window);
        var pixels = new byte[w * h * 4];
        target.CopyPixels(pixels, w * 4, 0);

        Rect bounds = element.TransformToAncestor(window)
            .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        int x0 = Math.Clamp((int)Math.Floor(bounds.Left), 0, w - 1);
        int y0 = Math.Clamp((int)Math.Floor(bounds.Top), 0, h - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(bounds.Right), 0, w);
        int y1 = Math.Clamp((int)Math.Ceiling(bounds.Bottom), 0, h);

        int surfacePixels = 0;
        int glyphPixels = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int i = (y * w + x) * 4;
                if (pixels[i + 3] != 255)
                {
                    continue;
                }

                if (pixels[i + 2] == surface.R && pixels[i + 1] == surface.G && pixels[i] == surface.B)
                {
                    surfacePixels++;
                }
                else if (pixels[i + 2] == glyph.R && pixels[i + 1] == glyph.G && pixels[i] == glyph.B)
                {
                    glyphPixels++;
                }
            }
        }

        return (surfacePixels, glyphPixels);
    }

    private static void SavePng(RenderTargetBitmap target, string path)
    {
        using FileStream stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        encoder.Save(stream);
        Assert.True(new FileInfo(path).Length > 3000, $"render too small: {path}");
    }

    private static double MeasureText(Button button, string text)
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

    [Fact]
    public void HubTextBox_ManualAndSelectAll_RendersGlyphsOnSelectionSurface_RuEnAndHc()
    {
        StaTestHost.Run(() =>
        {
            var app = StaTestHost.EnsureApplication();
            ResourceDictionary colorsDict = app.Resources.MergedDictionaries[0];
            Uri? originalSource = colorsDict.Source;
            try
            {
                foreach (string lang in new[] { "ru", "en" })
                {
                    string sample = lang == "ru" ? "Мой пресет" : "My preset";
                    var textBox = new TextBox
                    {
                        Text = sample,
                        Width = 320,
                        Height = 36,
                        FontSize = 15,
                        Padding = new Thickness(10, 0, 10, 0),
                        VerticalContentAlignment = VerticalAlignment.Center,
                    };
                    var window = new Window
                    {
                        Content = textBox,
                        Width = 380,
                        Height = 90,
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        ShowInTaskbar = false,
                    };
                    try
                    {
                        UiTestSupport.EnsureWindowActiveForWpf(window);
                        textBox.Focus();
                        UiTestSupport.PumpUntil(() => textBox.IsKeyboardFocused, "HubTextBox focus");

                        // Manual partial selection.
                        textBox.Select(0, 4);
                        UiTestSupport.PumpMs(120);
                        (int partialSurface, int partialGlyphs) = CountSelectionPixels(
                            window, textBox, TokenColor("ActiveSurfaceBrush"), TokenColor("OnAccentBrush"));
                        Assert.True(partialSurface >= 100,
                            $"{lang}: manual selection surface too small: {partialSurface}");
                        Assert.True(partialGlyphs >= 10,
                            $"{lang}: selected glyphs must render in OnAccentBrush, found {partialGlyphs}");

                        // Ctrl+A path (select all command).
                        ApplicationCommands.SelectAll.Execute(null, textBox);
                        UiTestSupport.PumpMs(120);
                        Assert.Equal(sample.Length, textBox.SelectionLength);
                        (int allSurface, int allGlyphs) = CountSelectionPixels(
                            window, textBox, TokenColor("ActiveSurfaceBrush"), TokenColor("OnAccentBrush"));
                        Assert.True(allSurface >= 300, $"{lang}: select-all surface too small: {allSurface}");
                        Assert.True(allGlyphs >= 30,
                            $"{lang}: select-all glyphs must render in OnAccentBrush, found {allGlyphs}");
                    }
                    finally
                    {
                        window.Close();
                    }
                }

                // High Contrast tokens: selection uses system Highlight /
                // HighlightText colours, not hard-coded dark-theme colours.
                colorsDict.Source = new Uri(
                    "pack://application:,,,/RacingHub;component/Resources/ColorsHC.xaml", UriKind.Absolute);
                var hcBox = new TextBox
                {
                    Text = "Preset",
                    Width = 320,
                    Height = 36,
                    FontSize = 15,
                    Padding = new Thickness(10, 0, 10, 0),
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                var hcWindow = new Window
                {
                    Content = hcBox,
                    Width = 380,
                    Height = 90,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    ShowInTaskbar = false,
                };
                try
                {
                    UiTestSupport.EnsureWindowActiveForWpf(hcWindow);
                    hcBox.Focus();
                    UiTestSupport.PumpUntil(() => hcBox.IsKeyboardFocused, "HC HubTextBox focus");
                    hcBox.SelectAll();
                    UiTestSupport.PumpMs(120);
                    Color hcSurface = SystemColors.HighlightColor;
                    Color hcGlyph = SystemColors.HighlightTextColor;
                    (int surfacePixels, int glyphPixels) = CountSelectionPixels(
                        hcWindow, hcBox, hcSurface, hcGlyph);
                    Assert.True(surfacePixels >= 150,
                        $"HC selection must paint system HighlightColor, found {surfacePixels}");
                    Assert.True(glyphPixels >= 15,
                        $"HC selected glyphs must paint system HighlightTextColor, found {glyphPixels}");
                }
                finally
                {
                    hcWindow.Close();
                }
            }
            finally
            {
                colorsDict.Source = originalSource;
            }
        });
    }

    [Fact]
    public void PresetNameDialog_RuEn_UsesLocalizedLabel_AndDoesNotClipHintOrSelection()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E9-fix");
            Directory.CreateDirectory(dir);
            foreach (string lang in new[] { "ru", "en" })
            {
                var loc = new LocalizationService(lang);
                string expectedLabel = lang == "ru" ? "Название пресета" : "Preset name";
                Assert.Equal(expectedLabel, loc["Dialog_Preset_NameLabel"]);
                var variants = new (string Kind, string TitleKey, string ConfirmKey, string? HintKey, string Initial)[]
                {
                    ("create", "Dialog_PresetCreate_Title", "Dialog_PresetCreate_Confirm", "Dialog_PresetCreate_Hint", string.Empty),
                    ("duplicate", "Dialog_PresetDuplicate_Title", "Dialog_PresetDuplicate_Confirm", null, lang == "ru" ? "Мой пресет (копия)" : "My preset (copy)"),
                    ("rename", "Dialog_PresetRename_Title", "Dialog_PresetRename_Confirm", null, lang == "ru" ? "Мой пресет" : "My preset"),
                };
                foreach ((string kind, string titleKey, string confirmKey, string? hintKey, string initial) in variants)
                {
                    string? hintText = hintKey is null ? null : loc[hintKey];
                    var dialog = new TextInputDialog(
                        loc[titleKey],
                        loc["Dialog_Preset_NameLabel"],
                        initial,
                        loc[confirmKey],
                        loc["Common_Cancel"],
                        hintText: hintText,
                        errorText: loc["Dialog_Preset_NameInvalid"]);
                    try
                    {
                        UiTestSupport.EnsureWindowActiveForWpf(dialog);
                        var nameBox = Assert.IsType<TextBox>(dialog.FindName("NameBox"));
                        if (kind == "create")
                        {
                            nameBox.Text = lang == "ru" ? "Мой пресет" : "My preset";
                        }
                        nameBox.Focus();
                        nameBox.SelectAll();
                        UiTestSupport.PumpMs(150);
                        dialog.UpdateLayout();

                        var label = Assert.IsType<TextBlock>(dialog.FindName("LabelText"));
                        var hint = Assert.IsType<TextBlock>(dialog.FindName("HintText"));
                        var apply = Assert.IsType<Button>(dialog.FindName("ApplyButton"));
                        var cancel = Assert.IsType<Button>(dialog.FindName("CancelButton"));
                        Assert.Equal(expectedLabel, label.Text);
                        Assert.Equal(loc[titleKey], ((TextBlock)dialog.FindName("TitleText")!).Text);
                        Assert.Equal(hintText ?? string.Empty, hint.Text);

                        Rect applyBounds = apply.TransformToAncestor(dialog)
                            .TransformBounds(new Rect(0, 0, apply.ActualWidth, apply.ActualHeight));
                        Rect cancelBounds = cancel.TransformToAncestor(dialog)
                            .TransformBounds(new Rect(0, 0, cancel.ActualWidth, cancel.ActualHeight));
                        double buttonsTop = Math.Min(applyBounds.Top, cancelBounds.Top);
                        if (hintText is not null)
                        {
                            Rect hintBounds = hint.TransformToAncestor(dialog)
                                .TransformBounds(new Rect(0, 0, hint.ActualWidth, hint.ActualHeight));
                            Assert.True(hint.ActualHeight >= 30,
                                $"{lang}/{kind}: hint collapsed or clipped: actual height {hint.ActualHeight:0.0}");
                            Assert.True(hintBounds.Bottom <= buttonsTop - 4,
                                $"{lang}/{kind}: hint bottom {hintBounds.Bottom:0.0} clips into buttons top {buttonsTop:0.0}");
                            Assert.True(hintBounds.Bottom <= dialog.ActualHeight - 1,
                                $"{lang}/{kind}: hint bottom {hintBounds.Bottom:0.0} outside dialog {dialog.ActualHeight:0.0}");
                        }
                        Assert.True(dialog.ActualHeight >= dialog.MinHeight - 0.5,
                            $"{lang}/{kind}: dialog height {dialog.ActualHeight:0.0} below MinHeight {dialog.MinHeight:0.0}");

                        (int surface, int glyphs) = CountSelectionPixels(
                            dialog, nameBox, TokenColor("ActiveSurfaceBrush"), TokenColor("OnAccentBrush"));
                        Assert.True(surface >= 150 && glyphs >= 15,
                            $"{lang}/{kind}: dialog selection unreadable (surface={surface}, glyphs={glyphs})");
                        if (kind == "create")
                        {
                            SavePng(RenderWindow(dialog), Path.Combine(dir, $"e9fix-preset-{kind}-{lang}.png"));
                        }
                    }
                    finally
                    {
                        dialog.Close();
                    }
                }
            }
        });
    }

    [Fact]
    public void GameEditDialog_RuEn_FieldsLocalized_AndBothTextFieldsSelectionReadable()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E9-fix");
            Directory.CreateDirectory(dir);
            foreach (string lang in new[] { "ru", "en" })
            {
                var loc = new LocalizationService(lang);
                var dialog = new GameEditDialog(
                    loc["Dialog_GameEdit_Title"],
                    loc["Dialog_Game_NameLabel"],
                    lang == "ru" ? "Моя игра" : "My game",
                    loc["Dialog_Game_PathLabel"],
                    @"C:\Games\example.exe",
                    loc["Dialog_Game_Confirm"],
                    loc["Common_Cancel"],
                    loc["Dialog_Game_Browse"],
                    loc["Dialog_Game_NameInvalid"],
                    loc["Dialog_Game_PathInvalid"],
                    loc["Dialog_Game_PathDuplicate"],
                    _ => true,
                    _ => true,
                    () => null);
                try
                {
                    UiTestSupport.EnsureWindowActiveForWpf(dialog);
                    var nameBox = Assert.IsType<TextBox>(dialog.FindName("NameBox"));
                    var pathBox = Assert.IsType<TextBox>(dialog.FindName("PathBox"));
                    Assert.Equal(loc["Dialog_Game_NameLabel"], ((TextBlock)dialog.FindName("NameLabelText")!).Text);
                    Assert.Equal(loc["Dialog_Game_PathLabel"], ((TextBlock)dialog.FindName("PathLabelText")!).Text);
                    Assert.Equal(loc["Dialog_GameEdit_Title"], ((TextBlock)dialog.FindName("TitleText")!).Text);

                    nameBox.Focus();
                    nameBox.SelectAll();
                    UiTestSupport.PumpMs(120);
                    (int nameSurface, int nameGlyphs) = CountSelectionPixels(
                        dialog, nameBox, TokenColor("ActiveSurfaceBrush"), TokenColor("OnAccentBrush"));
                    Assert.True(nameSurface >= 150 && nameGlyphs >= 15,
                        $"{lang}: game name selection unreadable (surface={nameSurface}, glyphs={nameGlyphs})");

                    pathBox.Focus();
                    pathBox.Select(0, 10);
                    UiTestSupport.PumpMs(120);
                    (int pathSurface, int pathGlyphs) = CountSelectionPixels(
                        dialog, pathBox, TokenColor("ActiveSurfaceBrush"), TokenColor("OnAccentBrush"));
                    Assert.True(pathSurface >= 80 && pathGlyphs >= 10,
                        $"{lang}: game path selection unreadable (surface={pathSurface}, glyphs={pathGlyphs})");
                    SavePng(RenderWindow(dialog), Path.Combine(dir, $"e9fix-game-dialog-{lang}.png"));
                }
                finally
                {
                    dialog.Close();
                }
            }
        });
    }

    [Fact]
    public void PedalsPage_RuEn_ButtonsFitTheirText_AllWindowSizes()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E9-fix");
            Directory.CreateDirectory(dir);
            foreach (string lang in new[] { "ru", "en" })
            {
                foreach ((int width, int height) in new[] { (1280, 720), (1600, 900) })
                {
                    VisualRenderResult rendered = WpfVisualHarness.Render(new VisualScenario(
                        VisualLicense.Pro, lang, "pedals", null,
                        WidthDip: width, HeightDip: height,
                        Stage: "E9-fix", WithPedals: true,
                        PedalBrakePercent: 37, PedalGasPercent: 64), ctx =>
                    {
                        var page = Assert.Single(Descendants<PedalsPage>(ctx.Window));
                        var buttons = Descendants<Button>(page).Where(b => b.IsVisible).ToArray();
                        Assert.NotEmpty(buttons);
                        foreach (Button button in buttons)
                        {
                            button.ApplyTemplate();
                            if (button.Content is string text && !string.IsNullOrWhiteSpace(text))
                            {
                                double textWidth = MeasureText(button, text);
                                double available = button.ActualWidth
                                    - button.BorderThickness.Left - button.BorderThickness.Right
                                    - button.Padding.Left - button.Padding.Right;
                                Assert.True(textWidth <= available + 0.75,
                                    $"{lang} {width}x{height}: '{text}' width {textWidth:0.0} > available {available:0.0} (button {button.ActualWidth:0.0})");
                            }
                            else if (button.Content is FrameworkElement)
                            {
                                foreach (TextBlock label in Descendants<TextBlock>(button)
                                             .Where(t => t.IsVisible && !string.IsNullOrWhiteSpace(t.Text)))
                                {
                                    double labelWidth = MeasureText(button, label.Text)
                                        * (label.FontSize / button.FontSize);
                                    double available = button.ActualWidth
                                        - button.BorderThickness.Left - button.BorderThickness.Right
                                        - button.Padding.Left - button.Padding.Right;
                                    Rect labelBounds = label.TransformToAncestor(button)
                                        .TransformBounds(new Rect(0, 0, label.ActualWidth, label.ActualHeight));
                                    Assert.True(labelWidth <= available + 1.0,
                                        $"{lang} {width}x{height}: tile label '{label.Text}' width {labelWidth:0.0} > available {available:0.0}");
                                    Assert.True(labelBounds.Left >= -0.5
                                        && labelBounds.Right <= button.ActualWidth + 0.5,
                                        $"{lang} {width}x{height}: tile label '{label.Text}' outside button");
                                }
                            }
                        }
                    });
                    File.Copy(rendered.FilePath, Path.Combine(dir, $"e9fix-pedals-{lang}-{width}x{height}.png"), overwrite: true);
                }
            }
        });
    }

    [Fact]
    public void PresetsSearchAndGamesInlineEdit_SelectionReadable_AndScreenshots()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E9-fix");
            Directory.CreateDirectory(dir);
            foreach (string lang in new[] { "ru", "en" })
            {
                VisualRenderResult presetsRendered = WpfVisualHarness.Render(new VisualScenario(
                    VisualLicense.Pro, lang, "profiles", null,
                    WidthDip: 1280, HeightDip: 720,
                    ProfilesTab: "presets", Stage: "E9-fix"), ctx =>
                {
                    var page = Assert.Single(Descendants<RacingHub.App.Views.PresetsPage>(ctx.Window));
                    var search = Assert.Single(Descendants<TextBox>(page), t => t.IsVisible);
                    search.Text = lang == "ru" ? "тестовый" : "test";
                    search.Focus();
                    UiTestSupport.PumpMs(100);
                    search.Select(0, 4);
                    UiTestSupport.PumpMs(150);
                    (int surface, int glyphs) = CountSelectionPixels(
                        ctx.Window, search, TokenColor("ActiveSurfaceBrush"), TokenColor("OnAccentBrush"));
                    Assert.True(surface >= 100 && glyphs >= 10,
                        $"{lang}: preset search selection unreadable (surface={surface}, glyphs={glyphs})");
                });
                File.Copy(presetsRendered.FilePath,
                    Path.Combine(dir, $"e9fix-presets-search-{lang}-1280x720.png"), overwrite: true);

                var game = new RacingHub.App.Settings.GameEntry
                {
                    Id = Guid.NewGuid(),
                    Name = lang == "ru" ? "Моя игра" : "My game",
                    ExecutablePath = @"C:\Games\example.exe",
                };
                var settings = new RacingHub.App.Settings.AppSettings
                {
                    Language = lang,
                    Games = [game],
                };
                VisualRenderResult gamesRendered = WpfVisualHarness.Render(new VisualScenario(
                    VisualLicense.Pro, lang, "profiles", null,
                    WidthDip: 1280, HeightDip: 720,
                    ProfilesTab: "games", Stage: "E9-fix", InitialSettings: settings), ctx =>
                {
                    var page = Assert.Single(Descendants<RacingHub.App.Views.GamesPage>(ctx.Window));
                    ctx.Vm.Games.BeginEditGameCommand.Execute(ctx.Vm.Games.Items[0]);
                    UiTestSupport.PumpMs(150);
                    TextBox[] fields = Descendants<TextBox>(page).Where(t => t.IsVisible).ToArray();
                    Assert.Equal(2, fields.Length);
                    fields[0].Focus();
                    fields[0].SelectAll();
                    UiTestSupport.PumpMs(120);
                    (int nameSurface, int nameGlyphs) = CountSelectionPixels(
                        ctx.Window, fields[0], TokenColor("ActiveSurfaceBrush"), TokenColor("OnAccentBrush"));
                    Assert.True(nameSurface >= 150 && nameGlyphs >= 15,
                        $"{lang}: inline game name selection unreadable (surface={nameSurface}, glyphs={nameGlyphs})");

                    fields[1].Focus();
                    fields[1].Select(0, 8);
                    UiTestSupport.PumpMs(120);
                    (int pathSurface, int pathGlyphs) = CountSelectionPixels(
                        ctx.Window, fields[1], TokenColor("ActiveSurfaceBrush"), TokenColor("OnAccentBrush"));
                    Assert.True(pathSurface >= 60 && pathGlyphs >= 8,
                        $"{lang}: inline game path selection unreadable (surface={pathSurface}, glyphs={pathGlyphs})");
                });
                File.Copy(gamesRendered.FilePath,
                    Path.Combine(dir, $"e9fix-games-inline-{lang}-1280x720.png"), overwrite: true);
            }
        });
    }
}
