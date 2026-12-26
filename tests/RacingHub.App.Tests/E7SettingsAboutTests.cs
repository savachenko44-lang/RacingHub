using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using RacingHub.App.Localization;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;

namespace RacingHub.App.Tests;

/// <summary>E7: approved two-column Settings layout and About fixes
/// (FFBeast Racing Hub name, auto-sizing buttons without clipped RU/EN text).
/// Diagnostics layout is intentionally unchanged and covered by its existing
/// regression tests plus the E7 visual comparison.</summary>
[Collection("WpfSta")]
public sealed class E7SettingsAboutTests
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

    private static Rect BoundsIn(FrameworkElement element, Visual ancestor)
    {
        GeneralTransform transform = element.TransformToAncestor(ancestor);
        return transform.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    }

    private static double MeasureTextWidth(TextBlock textBlock)
    {
        var formatted = new FormattedText(
            textBlock.Text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(textBlock.FontFamily, textBlock.FontStyle, textBlock.FontWeight, textBlock.FontStretch),
            textBlock.FontSize,
            Brushes.Black,
            VisualTreeHelper.GetDpi(textBlock).PixelsPerDip);
        return formatted.WidthIncludingTrailingWhitespace;
    }

    private static double MeasureButtonText(Button button, string text)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(button.FontFamily, button.FontStyle, button.FontWeight, button.FontStretch),
            button.FontSize,
            Brushes.Black,
            VisualTreeHelper.GetDpi(button).PixelsPerDip);
        return formatted.WidthIncludingTrailingWhitespace;
    }

    [Fact]
    public void SettingsPage_ApprovedTwoColumnLayout_RuEn_1280x720And1600x900_NoClipping()
    {
        StaTestHost.Run(() =>
        {
            foreach (string lang in new[] { "ru", "en" })
            {
                foreach ((int w, int h) in new[] { (1280, 720), (1600, 900) })
                {
                    var vm = TestVms.Create(new LocalizationService(lang), "settings", _ => { }, _ => { });
                    vm.WindowWidth = w;
                    vm.WindowHeight = h;
                    var page = new SettingsPage { DataContext = vm };
                    var window = new Window
                    {
                        Width = w,
                        Height = h,
                        Content = page,
                        Background = Brushes.Black,
                    };
                    try
                    {
                        window.Show();
                        PumpMs(250);
                        page.UpdateLayout();

                        TextBlock title = Descendants<TextBlock>(page).Single(t =>
                            t.IsVisible && t.Text == vm.Loc["Nav_Settings"]
                            && Math.Abs(t.FontSize - vm.PageTitleFontSize) < 0.01);
                        Assert.True(title.ActualWidth > 0);

                        // Language stays on top; only its dropdown remains (no games UI).
                        var languageCombo = Assert.IsType<ComboBox>(page.FindName("LanguageCombo"));
                        Assert.True(languageCombo.IsVisible);
                        Assert.Equal(lang == "ru" ? 0 : 1, languageCombo.SelectedIndex);
                        Assert.Single(Descendants<ComboBox>(page), c => c.IsVisible);
                        Assert.Null(page.FindName("AutoProfilesToggle"));
                        Assert.DoesNotContain(Descendants<Button>(page), b =>
                            b.IsVisible && System.Windows.Automation.AutomationProperties.GetName(b) is string name
                            && name.Contains("game", StringComparison.OrdinalIgnoreCase));

                        // Approved 42/58 columns, no stale third games column.
                        var appColumn = Assert.IsType<StackPanel>(page.FindName("AppManagementColumn"));
                        var hotkeysColumn = Assert.IsType<StackPanel>(page.FindName("HotkeysColumn"));
                        Assert.True(appColumn.ActualWidth > 200 && hotkeysColumn.ActualWidth > 300);
                        double hotkeysShare = hotkeysColumn.ActualWidth / (appColumn.ActualWidth + hotkeysColumn.ActualWidth);
                        Assert.InRange(hotkeysShare, 0.56, 0.60);
                        Rect appBounds = BoundsIn(appColumn, page);
                        Rect hotkeysBounds = BoundsIn(hotkeysColumn, page);
                        Assert.True(appBounds.Right < hotkeysBounds.Left, "columns must not overlap");
                        Assert.True(hotkeysBounds.Right <= page.ActualWidth + 0.5);

                        // Hierarchy: section headers (bold) > wheel-centering subtitle (white semibold + rule).
                        TextBlock appHeader = Descendants<TextBlock>(appColumn)
                            .Single(t => t.IsVisible && t.Text == vm.Loc["Settings_AppManagement"]);
                        TextBlock hotKeysHeader = Descendants<TextBlock>(hotkeysColumn)
                            .Single(t => t.IsVisible && t.Text == vm.Loc["Settings_Hotkeys"]);
                        Assert.Equal(FontWeights.Bold, appHeader.FontWeight);
                        Assert.Equal(FontWeights.Bold, hotKeysHeader.FontWeight);
                        Assert.Equal(vm.BlockFontSize, appHeader.FontSize, 2);
                        Assert.Equal(vm.BlockFontSize, hotKeysHeader.FontSize, 2);

                        var subtitle = Assert.IsType<TextBlock>(page.FindName("WheelCenterSectionTitle"));
                        var divider = Assert.IsType<Border>(page.FindName("WheelCenterSectionDivider"));
                        Assert.Equal(vm.Loc["Settings_WheelCenter"], subtitle.Text);
                        Assert.Equal(FontWeights.SemiBold, subtitle.FontWeight);
                        Assert.Equal(16.0, subtitle.FontSize, 2);
                        Assert.Equal(
                            ((SolidColorBrush)Application.Current!.FindResource("TextBrush")).Color,
                            ((SolidColorBrush)subtitle.Foreground).Color);
                        Assert.True(subtitle.FontSize < hotKeysHeader.FontSize,
                            $"subtitle {subtitle.FontSize} should be subordinate to header {hotKeysHeader.FontSize}");
                        Assert.True(divider.ActualWidth > 200 && divider.ActualHeight <= 1.5);
                        Assert.InRange(Math.Abs(divider.ActualWidth - hotkeysColumn.ActualWidth), 0, 1.5);
                        Assert.Equal(
                            ((SolidColorBrush)Application.Current.FindResource("BorderBrush")).Color,
                            ((SolidColorBrush)divider.Background).Color);
                        Rect subtitleBounds = BoundsIn(subtitle, page);
                        Rect dividerBounds = BoundsIn(divider, page);
                        Assert.True(dividerBounds.Top >= subtitleBounds.Bottom - 0.5,
                            "divider must sit under the wheel-centering subtitle");
                        Assert.InRange(Math.Abs(dividerBounds.Left - hotkeysBounds.Left), 0, 1.5);
                        Assert.InRange(Math.Abs(dividerBounds.Right - hotkeysBounds.Right), 0, 1.5);

                        // Four existing application toggles remain.
                        Assert.Equal(4, Descendants<RacingHub.App.Views.Controls.ToggleField>(appColumn)
                            .Count(t => t.IsVisible));

                        // Hotkey values and both Assign/delete rows fit in one line without clipping.
                        TextBlock[] notAssigned = Descendants<TextBlock>(hotkeysColumn)
                            .Where(t => t.IsVisible && t.Text == vm.Loc["Settings_WheelCenter_NotAssigned"])
                            .ToArray();
                        Assert.Equal(2, notAssigned.Length);
                        foreach (TextBlock value in notAssigned)
                        {
                            double textWidth = MeasureTextWidth(value);
                            Assert.True(textWidth <= value.ActualWidth + 0.5,
                                $"{lang} {w}x{h}: '{value.Text}' width {textWidth:0.0} > {value.ActualWidth:0.0}");
                            Assert.True(value.ActualHeight <= value.FontSize * 1.7,
                                $"{lang} {w}x{h}: '{value.Text}' wrapped to height {value.ActualHeight:0.0}");
                        }

                        Button[] assignButtons = Descendants<Button>(hotkeysColumn)
                            .Where(b => b.IsVisible && Equals(b.Content, vm.Loc["Settings_WheelCenter_Assign"]))
                            .ToArray();
                        Assert.Equal(2, assignButtons.Length);
                        foreach (Button button in assignButtons)
                        {
                            button.UpdateLayout();
                            string text = (string)button.Content;
                            double available = button.ActualWidth - button.BorderThickness.Left - button.BorderThickness.Right
                                               - button.Padding.Left - button.Padding.Right;
                            Assert.True(MeasureButtonText(button, text) <= available + 0.75,
                                $"{lang} {w}x{h}: Assign button text clipped");
                            Rect buttonBounds = BoundsIn(button, page);
                            Assert.True(buttonBounds.Right <= page.ActualWidth + 0.5);
                            Assert.True(buttonBounds.Right <= hotkeysBounds.Right + 0.5);
                        }

                        // Both clear-assignment buttons: square graphite style, 18 DIP centered trash icon.
                        Button clearKeyboard = Assert.IsType<Button>(page.FindName("ClearKeyboardAssignmentButton"));
                        Button clearController = Assert.IsType<Button>(page.FindName("ClearControllerAssignmentButton"));
                        Style secondaryWide = (Style)Application.Current.FindResource("SecondaryWideButton");
                        foreach ((Button clearButton, string tooltipKey, object expectedCommand) in new[]
                                 {
                                     (clearKeyboard, "Settings_WheelCenter_Clear", vm.Settings.ClearKeyboardAssignmentCommand),
                                     (clearController, "Settings_WheelCenter_Clear", vm.Settings.ClearControllerAssignmentCommand),
                                 })
                        {
                            clearButton.UpdateLayout();
                            Assert.Same(secondaryWide, clearButton.Style);
                            Assert.Equal(36, clearButton.Width, 1);
                            Assert.Equal(0, clearButton.Padding.Left, 1);
                            Assert.Equal(0, clearButton.Padding.Right, 1);
                            Assert.Equal(0, clearButton.Padding.Top, 1);
                            Assert.Equal(0, clearButton.Padding.Bottom, 1);
                            double assignHeight = clearButton == clearKeyboard ? assignButtons[0].ActualHeight : assignButtons[1].ActualHeight;
                            Assert.Equal(assignHeight, clearButton.ActualHeight, 1);
                            Assert.Equal(vm.Loc[tooltipKey], clearButton.ToolTip?.ToString());
                            Assert.Equal(vm.Loc[tooltipKey],
                                System.Windows.Automation.AutomationProperties.GetName(clearButton));
                            Assert.Same(expectedCommand, clearButton.Command);

                            var icon = Assert.IsType<System.Windows.Shapes.Path>(clearButton.Content);
                            Assert.Same(Application.Current.FindResource("TrashGeometry"), icon.Data);
                            Assert.Equal(18, icon.Width, 1);
                            Assert.Equal(18, icon.Height, 1);
                            Assert.Equal(HorizontalAlignment.Center, icon.HorizontalAlignment);
                            Assert.Equal(VerticalAlignment.Center, icon.VerticalAlignment);
                            Assert.NotNull(System.Windows.Data.BindingOperations.GetBinding(
                                icon, System.Windows.Shapes.Shape.StrokeProperty));
                            Rect buttonBounds = BoundsIn(clearButton, page);
                            Rect iconBounds = BoundsIn(icon, page);
                            Assert.True(iconBounds.Width > 0 && iconBounds.Height > 0);
                            Assert.InRange(Math.Abs((iconBounds.Left + iconBounds.Width / 2)
                                                    - (buttonBounds.Left + buttonBounds.Width / 2)), 0, 0.75);
                            Assert.InRange(Math.Abs((iconBounds.Top + iconBounds.Height / 2)
                                                    - (buttonBounds.Top + buttonBounds.Height / 2)), 0, 0.75);
                            Assert.True(iconBounds.Left >= buttonBounds.Left - 0.5
                                && iconBounds.Right <= buttonBounds.Right + 0.5
                                && iconBounds.Top >= buttonBounds.Top - 0.5
                                && iconBounds.Bottom <= buttonBounds.Bottom + 0.5,
                                $"{lang} {w}x{h}: clear icon clipped: icon={iconBounds} button={buttonBounds}");
                        }

                        // No content spills outside the page at either supported window size.
                        foreach (Button button in Descendants<Button>(page).Where(b => b.IsVisible))
                        {
                            Rect bounds = BoundsIn(button, page);
                            Assert.True(bounds.Right <= page.ActualWidth + 0.5,
                                $"{lang} {w}x{h}: button right {bounds.Right:0.0} > page {page.ActualWidth:0.0}");
                            Assert.True(bounds.Bottom <= page.ActualHeight + 0.5,
                                $"{lang} {w}x{h}: button bottom {bounds.Bottom:0.0} > page {page.ActualHeight:0.0}");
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
    public void AboutPage_ApprovedName_AutoSizingButtons_AndPreservedContent_RuEn()
    {
        StaTestHost.Run(() =>
        {
            Style secondaryWide = (Style)Application.Current!.FindResource("SecondaryWideButton");
            foreach (string lang in new[] { "ru", "en" })
            {
                foreach ((int w, int h) in new[] { (1280, 720), (1600, 900) })
                {
                    var vm = TestVms.Create(new LocalizationService(lang), "about", _ => { }, _ => { });
                    vm.WindowWidth = w;
                    vm.WindowHeight = h;
                    var page = new AboutPage { DataContext = vm };
                    var window = new Window
                    {
                        Width = w,
                        Height = h,
                        Content = page,
                        Background = Brushes.Black,
                    };
                    try
                    {
                        window.Show();
                        PumpMs(250);
                        page.UpdateLayout();

                        var appName = Assert.IsType<TextBlock>(page.FindName("AppNameText"));
                        Assert.Equal("FFBeast Racing Hub", appName.Text);
                        Assert.Equal(FontWeights.Bold, appName.FontWeight);
                        Assert.DoesNotContain(Descendants<TextBlock>(page),
                            t => t.Text.Contains("RACING HUB", StringComparison.Ordinal));

                        Assert.Contains(Descendants<TextBlock>(page),
                            t => t.IsVisible && t.Text == vm.About.VersionText);
                        Assert.Contains(Descendants<TextBlock>(page),
                            t => t.IsVisible && t.Text == vm.Loc["About_IndependentText"]);
                        Assert.Contains(Descendants<TextBlock>(page),
                            t => t.IsVisible && t.Text == vm.Loc["About_MitLink"]);
                        Assert.Contains(Descendants<TextBlock>(page),
                            t => t.IsVisible && t.Text == vm.Loc["About_ThirdPartyLink"]);

                        Button github = Assert.IsType<Button>(page.FindName("GitHubButton"));
                        Button updates = Assert.IsType<Button>(page.FindName("CheckUpdatesButton"));
                        Button support = Assert.IsType<Button>(page.FindName("SupportButton"));
                        Button[] buttons = [github, updates, support];

                        foreach (Button button in buttons)
                        {
                            button.UpdateLayout();
                            Assert.Same(secondaryWide, button.Style);
                            Assert.True(double.IsNaN(button.Width), "About buttons must auto-size");
                            Assert.True(button.MinWidth > 0);
                            Assert.True(button.ActualWidth + 0.5 >= button.MinWidth);
                            string text = Assert.IsType<string>(button.Content);
                            double available = button.ActualWidth - button.BorderThickness.Left - button.BorderThickness.Right
                                               - button.Padding.Left - button.Padding.Right;
                            Assert.True(MeasureButtonText(button, text) <= available + 0.75,
                                $"{lang} {w}x{h}: '{text}' clipped: text {MeasureButtonText(button, text):0.0} > available {available:0.0}");
                            Rect bounds = BoundsIn(button, page);
                            Assert.True(bounds.Right <= page.ActualWidth + 0.5);
                        }

                        Assert.Equal(buttons[0].ActualHeight, buttons[1].ActualHeight, 1);
                        Assert.Equal(buttons[0].ActualHeight, buttons[2].ActualHeight, 1);
                        Assert.InRange(Math.Abs(BoundsIn(github, page).Top - BoundsIn(updates, page).Top), 0, 0.5);
                        Assert.InRange(Math.Abs(BoundsIn(github, page).Top - BoundsIn(support, page).Top), 0, 0.5);
                        Assert.Same(vm.About.CheckUpdatesCommand, updates.Command);
                        Assert.True(github.IsEnabled && updates.IsEnabled && support.IsEnabled);
                    }
                    finally
                    {
                        window.Close();
                    }
                }
            }
        });
    }
}
