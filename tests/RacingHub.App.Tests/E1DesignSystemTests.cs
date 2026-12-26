using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RacingHub.App.Localization;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;

namespace RacingHub.App.Tests;

/// <summary>
/// E1 design-system verification: semantic tokens/contrast, a test-only WPF
/// control gallery (never shipped in the product UI), High Contrast without
/// shadows/gradients and visual snapshots for owner pre-acceptance.
/// </summary>
[Collection("WpfSta")]
public sealed class E1DesignSystemTests
{
    private static string VerificationDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E1");
        Directory.CreateDirectory(dir);
        return dir;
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

    private static void SavePng(Window window, int w, int h, string path)
    {
        window.UpdateLayout();
        var target = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        target.Render(window);
        using FileStream stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        encoder.Save(stream);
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

    private static Color SolidToken(ResourceDictionary dict, string key)
    {
        if (dict[key] is SolidColorBrush solid)
        {
            return solid.Color;
        }

        throw new InvalidOperationException($"{key} is not a solid brush");
    }

    private static IEnumerable<Color> TokenColors(ResourceDictionary dict, string key) => dict[key] switch
    {
        SolidColorBrush solid => [solid.Color],
        GradientBrush gradient => gradient.GradientStops.Select(stop => stop.Color).ToArray(),
        _ => throw new InvalidOperationException($"{key} is not a brush"),
    };

    private static double RelativeLuminance(Color c)
    {
        static double Channel(byte value)
        {
            double s = value / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    private static double Contrast(Color a, Color b)
    {
        double la = RelativeLuminance(a);
        double lb = RelativeLuminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static Window BuildGallery()
    {
        var app = StaTestHost.EnsureApplication();
        Style Style(string key) => (Style)app.FindResource(key);

        var root = new Grid
        {
            Margin = new Thickness(20),
            Background = (Brush)app.FindResource("BackgroundBrush"),
        };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new TextBlock
        {
            Text = "FFBeast Racing Hub — E1 control kit",
            Style = Style("PageTitleText"),
            FontSize = 22,
        };
        Grid.SetColumnSpan(header, 3);
        root.Children.Add(header);

        var left = new ContentControl { Style = Style("PanelCard"), Padding = new Thickness(18) };
        var leftStack = new StackPanel();
        leftStack.Children.Add(new TextBlock { Text = "Buttons and inputs", Style = Style("SectionTitleText"), Margin = new Thickness(0, 0, 0, 12) });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        buttons.Children.Add(new Button { Content = "Primary", Style = Style("PrimaryButton"), Width = 110, Height = 34, Margin = new Thickness(0, 0, 8, 0) });
        buttons.Children.Add(new Button { Content = "Secondary", Style = Style("SecondaryButton"), Width = 110, Height = 34, Margin = new Thickness(0, 0, 8, 0) });
        buttons.Children.Add(new Button { Content = "Disabled", Style = Style("PrimaryButton"), Width = 100, Height = 34, IsEnabled = false });
        leftStack.Children.Add(buttons);

        leftStack.Children.Add(new TextBlock { Text = "Text field", Style = Style("CaptionText"), Margin = new Thickness(0, 0, 0, 4) });
        leftStack.Children.Add(new TextBox { Text = "FFBeast Racing Hub", Height = 34, Margin = new Thickness(0, 0, 0, 12), Padding = new Thickness(10, 0, 10, 0), VerticalContentAlignment = VerticalAlignment.Center });
        leftStack.Children.Add(new TextBlock { Text = "Numeric editor", Style = Style("CaptionText"), Margin = new Thickness(0, 0, 0, 4) });
        leftStack.Children.Add(new NumericValueBox { Value = 42, Minimum = 0, Maximum = 100, Width = 110, Height = 34, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12), FontSize = 18 });
        leftStack.Children.Add(new TextBlock { Text = "Dropdown", Style = Style("CaptionText"), Margin = new Thickness(0, 0, 0, 4) });
        var combo = new ComboBox { Style = Style("WheelComboBox"), Width = 250, Height = 34, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12) };
        combo.Items.Add("Пользовательские настройки");
        combo.Items.Add("LMGT3");
        combo.SelectedIndex = 0;
        leftStack.Children.Add(combo);
        leftStack.Children.Add(new CheckBox { Content = "Allow Power Limit change", IsChecked = true, Margin = new Thickness(0, 0, 0, 10) });
        leftStack.Children.Add(new CheckBox { Content = "Unchecked option", IsChecked = false, Margin = new Thickness(0, 0, 0, 12) });
        leftStack.Children.Add(new ToggleField
        {
            LabelText = "Auto-apply presets", Value = true, OnText = "On", OffText = "Off",
            LabelFontSize = 16, TextSize = 13, TrackWidth = 56, TrackHeight = 28, ThumbSize = 20,
            Margin = new Thickness(0, 0, 0, 12),
        });
        leftStack.Children.Add(new SliderField
        {
            LabelText = "Total FFB strength", Value = 65, Minimum = 0, Maximum = 100,
            LabelFontSize = 16, ValueFontSize = 18, ValueBoxWidth = 96, ValueBoxHeight = 34,
            TrackHeight = 6, ThumbSize = 18,
        });
        left.Content = leftStack;
        Grid.SetRow(left, 2);
        Grid.SetColumn(left, 0);
        root.Children.Add(left);

        var right = new ContentControl { Style = Style("PanelCard"), Padding = new Thickness(18) };
        var rightStack = new StackPanel();
        rightStack.Children.Add(new TextBlock { Text = "Tabs, list, table and graph", Style = Style("SectionTitleText"), Margin = new Thickness(0, 0, 0, 8) });
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        tabs.Children.Add(new TabButton { Content = "Effects", IsSelected = true });
        tabs.Children.Add(new TabButton { Content = "Engineering" });
        tabs.Children.Add(new TabButton { Content = "Backup", IsEnabled = false });
        rightStack.Children.Add(tabs);

        var list = new ScrollViewer { Height = 92, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 10) };
        var listBox = new ListBox { SelectedIndex = 0, Height = 86 };
        foreach (string item in new[] { "LMGT3 — LMU / iRacing", "Hypercar — LMU", "GT3 — iRacing / ACC", "MX-5 — iRacing", "Default — base preset", "Rally — DiRT" })
        {
            listBox.Items.Add(item);
        }
        list.Content = listBox;
        rightStack.Children.Add(list);

        var table = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var tableHeader = new Border { Style = Style("TableHeaderBorder") };
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void AddCell(Grid g, string text, int col, Style style)
        {
            var cell = new TextBlock { Text = text, Style = style };
            Grid.SetColumn(cell, col);
            g.Children.Add(cell);
        }
        AddCell(headerGrid, "Parameter", 0, Style("TableHeaderText"));
        AddCell(headerGrid, "Base", 1, Style("TableHeaderText"));
        AddCell(headerGrid, "Preset", 2, Style("TableHeaderText"));
        tableHeader.Child = headerGrid;
        table.Children.Add(tableHeader);
        foreach ((string name, string baseValue, string presetValue, bool differs) in new[]
                 {
                     ("Total FFB", "100%", "100%", false),
                     ("Motion range", "540°", "900°", true),
                     ("Power limit", "50%", "80%", true),
                 })
        {
            var row = new Border { Style = Style("TableRowBorder") };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            AddCell(g, name, 0, Style("TableCellText"));
            AddCell(g, baseValue, 1, Style("TableCellText"));
            AddCell(g, presetValue, 2, differs ? Style("TableDifferingText") : Style("TableCellText"));
            row.Child = g;
            table.Children.Add(row);
        }
        rightStack.Children.Add(table);

        var graph = new FfbGraph { Height = 130, LabelFontSize = 11, Margin = new Thickness(0, 0, 0, 8) };
        var samples = new List<FfbSample>();
        DateTimeOffset t0 = DateTimeOffset.Now.AddSeconds(-20);
        for (int i = 0; i < 220; i++)
        {
            double torque = Math.Sin(i * 0.21) * 46 + Math.Sin(i * 0.67) * 18 + (i % 37 == 0 ? 30 : 0);
            samples.Add(new FfbSample(t0.AddMilliseconds(i * 90), torque));
        }
        graph.Samples = samples;
        rightStack.Children.Add(graph);
        right.Content = rightStack;
        Grid.SetRow(right, 2);
        Grid.SetColumn(right, 2);
        root.Children.Add(right);

        return new Window
        {
            Title = "E1 Control Kit (test-only)",
            Width = 1280,
            Height = 800,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = (Brush)app.FindResource("BackgroundBrush"),
            FontFamily = new FontFamily("Segoe UI"),
            Content = root,
        };
    }

    [Fact]
    public void Tokens_DarkAndHc_KeyParityAndContrast()
    {
        StaTestHost.Run(() =>
        {
            var dark = new ResourceDictionary { Source = new Uri("pack://application:,,,/RacingHub;component/Resources/Colors.xaml", UriKind.Absolute) };
            var hc = new ResourceDictionary { Source = new Uri("pack://application:,,,/RacingHub;component/Resources/ColorsHC.xaml", UriKind.Absolute) };

            Assert.Equal(
                dark.Keys.Cast<object>().Select(k => k.ToString()!).Order().ToArray(),
                hc.Keys.Cast<object>().Select(k => k.ToString()!).Order().ToArray());
            Assert.All(hc.Keys.Cast<object>(), key => Assert.IsAssignableFrom<Brush>(hc[key]));

            Color text = SolidToken(dark, "TextBrush");
            Color secondary = SolidToken(dark, "SecondaryTextBrush");
            Color onAccent = SolidToken(dark, "OnAccentBrush");
            Color accent = SolidToken(dark, "AccentBrush");
            Color success = SolidToken(dark, "SuccessBrush");
            Color warning = SolidToken(dark, "WarningBrush");
            Color danger = SolidToken(dark, "DangerBrush");
            Color[] surfaces =
            [
                SolidToken(dark, "BackgroundBrush"),
                SolidToken(dark, "SurfaceRaisedBrush"),
                SolidToken(dark, "InputBrush"),
                .. TokenColors(dark, "PanelBrush"),
            ];

            foreach (Color surface in surfaces)
            {
                Assert.True(Contrast(text, surface) >= 4.5, $"text contrast {Contrast(text, surface):F2} on {surface}");
                Assert.True(Contrast(secondary, surface) >= 4.5, $"secondary contrast {Contrast(secondary, surface):F2} on {surface}");
                Assert.True(Contrast(success, surface) >= 4.5, $"success contrast {Contrast(success, surface):F2} on {surface}");
                Assert.True(Contrast(warning, surface) >= 4.5, $"warning contrast {Contrast(warning, surface):F2} on {surface}");
                Assert.True(Contrast(danger, surface) >= 4.5, $"danger contrast {Contrast(danger, surface):F2} on {surface}");
                Assert.True(Contrast(accent, surface) >= 4.5, $"accent contrast {Contrast(accent, surface):F2} on {surface}");
            }

            foreach (Color accentSurface in TokenColors(dark, "ActiveSurfaceBrush").Concat(TokenColors(dark, "AccentGradientBrush")))
            {
                Assert.True(Contrast(onAccent, accentSurface) >= 4.5, $"on-accent contrast {Contrast(onAccent, accentSurface):F2} on {accentSurface}");
            }

            // High Contrast: every value is solid (no gradients), and panel
            // elevation dictionary has a no-effect replacement.
            Assert.All(hc.Keys.Cast<object>(), key => Assert.IsType<SolidColorBrush>(hc[key]));
            var elevationHc = new ResourceDictionary { Source = new Uri("pack://application:,,,/RacingHub;component/Resources/ElevationHC.xaml", UriKind.Absolute) };
            Assert.True(elevationHc.Contains("PanelShadowLayerStyle"));
        });
    }

    [Fact]
    public void ControlGallery_Dark_RendersSnapshot()
    {
        StaTestHost.Run(() =>
        {
            _ = StaTestHost.EnsureApplication();
            Window window = BuildGallery();
            window.Show();
            try
            {
                PumpMs(350);
                string path = Path.Combine(VerificationDir(), "e1-gallery-dark-1280x800.png");
                SavePng(window, 1280, 800, path);
                Assert.True(new FileInfo(path).Length > 8000, path);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ControlGallery_HighContrast_NoShadowOrGradient_RendersSnapshot()
    {
        StaTestHost.Run(() =>
        {
            var app = StaTestHost.EnsureApplication();
            var dicts = app.Resources.MergedDictionaries;
            int colorsIndex = 0;
            int elevationIndex = 4;
            int controlsIndex = 5;
            ResourceDictionary colors = dicts[colorsIndex];
            ResourceDictionary elevation = dicts[elevationIndex];
            ResourceDictionary controls = dicts[controlsIndex];
            Uri? originalColors = colors.Source;
            Uri? originalElevation = elevation.Source;
            ResourceDictionary? hcControls = null;
            try
            {
                colors.Source = new Uri("pack://application:,,,/RacingHub;component/Resources/ColorsHC.xaml", UriKind.Absolute);
                elevation.Source = new Uri("pack://application:,,,/RacingHub;component/Resources/ElevationHC.xaml", UriKind.Absolute);
                dicts.RemoveAt(controlsIndex);
                hcControls = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/RacingHub;component/Resources/Controls.xaml", UriKind.Absolute),
                };
                dicts.Add(hcControls);

                Assert.IsType<SolidColorBrush>(app.TryFindResource("PanelBrush"));
                Assert.IsType<SolidColorBrush>(app.TryFindResource("AccentGradientBrush"));
                Assert.IsType<SolidColorBrush>(app.TryFindResource("GraphFillBrush"));

                Window window = BuildGallery();
                window.Show();
                try
                {
                    PumpMs(300);
                    var cards = Descendants<ContentControl>(window).Where(c => c.Style == app.TryFindResource("PanelCard")).ToList();
                    Assert.NotEmpty(cards);
                    foreach (var card in cards)
                    {
                        card.ApplyTemplate();
                        var shadow = card.Template.FindName("ShadowLayer", card) as Border;
                        Assert.NotNull(shadow);
                        Assert.Equal(Visibility.Collapsed, shadow.Visibility);
                    }

                    Assert.DoesNotContain(
                        Descendants<FrameworkElement>(window),
                        fe => fe.Effect is DropShadowEffect or BlurEffect);

                    string path = Path.Combine(VerificationDir(), "e1-gallery-hc-1280x800.png");
                    SavePng(window, 1280, 800, path);
                    Assert.True(new FileInfo(path).Length > 8000, path);
                }
                finally
                {
                    window.Close();
                }
            }
            finally
            {
                // Restore the dark theme and rebuild style dictionaries so deferred
                // StaticResource references resolve against the dark palette again.
                if (hcControls is not null)
                {
                    dicts.Remove(hcControls);
                }
                colors.Source = originalColors;
                elevation.Source = originalElevation;
                dicts[1] = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/RacingHub;component/Resources/Typography.xaml", UriKind.Absolute),
                };
                dicts[3] = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/RacingHub;component/Resources/Styles/Icons.xaml", UriKind.Absolute),
                };
                dicts.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/RacingHub;component/Resources/Controls.xaml", UriKind.Absolute),
                });
            }
        });
    }

    [Fact]
    public void NavButton_FocusRing_MatchesPillAndDoesNotShowForMouseFocus()
    {
        StaTestHost.Run(() =>
        {
            _ = StaTestHost.EnsureApplication();
            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { });
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
            window.Show();
            try
            {
                PumpMs(250);
                var navButtons = Descendants<NavButton>(window).ToList();
                // Pedals stays hidden until discovered; the four main and three
                // service items of the approved E2 menu are present.
                Assert.Equal(7, navButtons.Count);
                Assert.Equal(
                    ["main", "base-settings", "periphery", "profiles", "diagnostics", "settings", "about"],
                    navButtons.Select(b => b.CommandParameter as string).ToArray());
                var selected = navButtons.Single(b => b.CommandParameter as string == "main" && b.IsEnabled);
                var other = navButtons.Single(b => b.CommandParameter as string == "settings");
                selected.ApplyTemplate();
                other.ApplyTemplate();

                var chrome = (Border)selected.Template.FindName("Chrome", selected);
                var ring = (Border)selected.Template.FindName("FocusRing", selected);
                Assert.Equal(new CornerRadius(6), chrome.CornerRadius);
                Assert.Equal(new CornerRadius(6), ring.CornerRadius);
                Assert.Equal(new Thickness(0), ring.Margin);
                Assert.Equal(Visibility.Collapsed, ring.Visibility);
                Assert.Null(selected.FocusVisualStyle);
                Assert.False(selected.IsKeyboardFocusVisible);

                // Keyboard focus shows a pill-shaped ring; selected uses the
                // on-accent (white/HighlightText) brush so High Contrast stays visible.
                selected.IsKeyboardFocusVisible = true;
                Assert.Equal(Visibility.Visible, ring.Visibility);
                Assert.Equal(
                    ((SolidColorBrush)Application.Current!.FindResource("OnAccentBrush")).Color,
                    ((SolidColorBrush)ring.BorderBrush).Color);

                other.IsKeyboardFocusVisible = true;
                other.ApplyTemplate();
                var otherRing = (Border)other.Template.FindName("FocusRing", other);
                Assert.Equal(Visibility.Visible, otherRing.Visibility);
                Assert.Equal(
                    ((SolidColorBrush)Application.Current!.FindResource("FocusBrush")).Color,
                    ((SolidColorBrush)otherRing.BorderBrush).Color);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Shell_SelectedPages_DarkRuEn_SavePngs()
    {
        StaTestHost.Run(() =>
        {
            _ = StaTestHost.EnsureApplication();
            string dir = VerificationDir();
            foreach (string lang in new[] { "ru", "en" })
            {
                var loc = new LocalizationService(lang);
                var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, null);
                var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
                window.Show();
                try
                {
                    foreach (string page in new[] { "main", "settings", "profiles", "base-settings", "periphery" })
                    {
                        vm.NavigateCommand.Execute(page);
                        PumpMs(220);
                        string file = Path.Combine(dir, $"e1-shell-{lang}-{page}-1280x800.png");
                        SavePng(window, 1280, 800, file);
                        Assert.True(new FileInfo(file).Length > 8000, file);
                    }
                }
                finally
                {
                    window.Close();
                }
            }
        });
    }
}
