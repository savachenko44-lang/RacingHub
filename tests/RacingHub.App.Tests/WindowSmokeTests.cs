using System.IO;
using System.Reflection;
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

namespace RacingHub.App.Tests;

/// <summary>
/// Startup regression guard (stage4-fix1): constructing the shell window and
/// every main page must not throw XAML/style errors. The published stage4 EXE
/// crashed at MainWindow.InitializeComponent because a TextBox carried a
/// TextBlock-targeted style; unit tests never instantiated the views.
/// Runs on the shared STA host thread (see StaTestHost).
/// </summary>
[Collection("WpfSta")]
public sealed class WindowSmokeTests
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

    [Fact]
    public void MainWindow_AndAllPages_ConstructAndShowOnSta()
    {
        StaTestHost.Run(() =>
        {
            var settings = new AppSettings { Language = "ru", SelectedPage = "main" };
            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(
                loc,
                "main",
                selected => settings.SelectedPage = selected,
                lang => settings.Language = lang);

            var window = new MainWindow { DataContext = vm };

            // Instantiate every main page explicitly as well (lazy templates
            // must not hide XAML errors from the test run).
            UserControl[] pages =
            [
                new MainPage { DataContext = vm },
                new BaseSettingsPage { DataContext = vm },
                new EffectsPage { DataContext = vm },
                new EngineeringPage { DataContext = vm },
                new BackupPage { DataContext = vm },
                new PeripheryPage { DataContext = vm },
                new DiagnosticsPage { DataContext = vm },
                new AboutPage { DataContext = vm },
                new ProfilesPage { DataContext = vm },
                new PresetsPage { DataContext = vm },
                new GamesPage { DataContext = vm },
                new SettingsPage { DataContext = vm },
                new PedalsPage { DataContext = vm },
            ];
            Assert.All(pages, p => Assert.NotNull(p));

            window.Show();
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(700),
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);

            Assert.True(window.IsVisible);
            window.Close();
        });
    }

    /// <summary>E15.2/E10: a window hidden in the tray must gate live visual
    /// work exactly like a minimized window, and showing it again lifts the gate.</summary>
    [Fact]
    public void MainWindow_Hidden_PushesMinimizedToViewModel()
    {
        StaTestHost.Run(() =>
        {
            var settings = new AppSettings { Language = "ru", SelectedPage = "main" };
            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(
                loc,
                "main",
                selected => settings.SelectedPage = selected,
                lang => settings.Language = lang);
            var window = new MainWindow { DataContext = vm };

            bool ReadMinimized() => (bool)typeof(MainViewModel)
                .GetField("_isWindowMinimized", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(vm)!;

            window.Show();
            PumpMs(300);
            Assert.False(ReadMinimized());

            window.Hide();
            PumpMs(300);
            Assert.True(ReadMinimized());

            window.Show();
            PumpMs(300);
            Assert.False(ReadMinimized());

            window.Close();
        });
    }

    [Fact]
    public void MainWindow_StandardFrame_BrandHeader_AndNoCustomCaptionButtons()
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { });
            var window = new MainWindow { DataContext = vm };

            Assert.Null(System.Windows.Shell.WindowChrome.GetWindowChrome(window));
            Assert.Null(window.FindName("MaximizeRestoreButton"));
            Assert.NotNull(window.FindName("BrandLogoSlot"));
            window.Show();
            PumpMs(150);

            static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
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

            var brand = Descendants<TextBlock>(window)
                .Where(t => t.Text == "FFBeast Racing Hub")
                .ToList();
            Assert.Single(brand);
            Assert.True(brand[0].FontSize >= 22, $"Brand font size {brand[0].FontSize}");
            Assert.Contains(Descendants<TextBlock>(window), t => t.Text == "Racing Pedals");
            Assert.Contains(Descendants<TextBlock>(window), t => t.Text == "FFBeast");

            vm.SetLanguageCommand.Execute("en");
            PumpMs(100);
            Assert.True(window.IsVisible);
            window.Close();
        });
    }

    [Fact]
    public void MainWindow_EffectiveMinimumSize_RestoresClient1280x720_AndTokensFollowClient()
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { });
            var window = new MainWindow
            {
                DataContext = vm,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = 100,
                ShowInTaskbar = false,
            };
            window.Show();
            PumpMs(150);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            PumpMs(150);

            var root = (FrameworkElement)window.Content;
            Assert.True(window.MinWidth > 1280, $"MinWidth={window.MinWidth}");
            Assert.True(window.MinHeight > 720, $"MinHeight={window.MinHeight}");
            Assert.InRange(root.ActualWidth, 1278.5, 1281.5);
            Assert.InRange(root.ActualHeight, 718.5, 721.5);
            Assert.Equal(root.ActualWidth, vm.WindowWidth, 3);
            Assert.Equal(root.ActualHeight, vm.WindowHeight, 3);
            Assert.Equal(240, vm.MenuWidth);
            Assert.Equal(138, vm.GraphPanelHeight);

            window.Width = 1700;
            window.Height = 920;
            PumpMs(150);
            Assert.Equal(root.ActualWidth, vm.WindowWidth, 3);
            Assert.Equal(root.ActualHeight, vm.WindowHeight, 3);
            Assert.True(vm.WindowWidth < window.ActualWidth,
                $"client {vm.WindowWidth} should be smaller than outer {window.ActualWidth}");
            window.Close();
        });
    }

    /// <summary>E15.3: the compact welcome dialog constructs in the existing
    /// dialog style, its four temporary toggles default off, and switching
    /// language through the existing command retranslates it live.</summary>
    [Fact]
    public void WelcomeDialog_DefaultsOff_AndLanguageSwitchRetranslates()
    {
        StaTestHost.Run(() =>
        {
            var settings = new AppSettings { Language = "ru", SelectedPage = "main" };
            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(
                loc,
                "main",
                selected => settings.SelectedPage = selected,
                lang => settings.Language = lang);
            var dialog = new WelcomeDialog { DataContext = vm };

            Assert.False(dialog.StartWithWindows);
            Assert.False(dialog.StartInTray);
            Assert.False(dialog.MinimizeToTray);
            Assert.False(dialog.CloseToTray);

            dialog.Show();
            PumpMs(300);
            var title = (TextBlock)dialog.FindName("WelcomeTitleText")!;
            var start = (Button)dialog.FindName("StartButton")!;
            Assert.Equal("Добро пожаловать", title.Text);
            Assert.Equal("Начать работу", start.Content);

            vm.SetLanguageCommand.Execute("en");
            PumpMs(300);
            Assert.Equal("Welcome", title.Text);
            Assert.Equal("Get started", start.Content);

            // Two-way toggles: interaction changes the Window DP and must be
            // read back through the same property (dialog-local, no saves).
            dialog.StartInTray = true;
            Assert.True(dialog.StartInTray);
            dialog.MinimizeToTray = true;
            Assert.True(dialog.MinimizeToTray);
            dialog.CloseToTray = true;
            Assert.True(dialog.CloseToTray);
            dialog.StartWithWindows = true;
            Assert.True(dialog.StartWithWindows);

            dialog.Close();
        });
    }

    /// <summary>E15.3-fix: the greeting is shown over an already visible main
    /// window (owner = main, disabled while open). Closing the greeting via
    /// the cancel path must not shut the app down or hide the main window.</summary>
    [Fact]
    public void WelcomeDialog_ModalOverMainWindow_CancelKeepsMainWindowOpen()
    {
        StaTestHost.Run(() =>
        {
            var settings = new AppSettings { Language = "ru", SelectedPage = "main" };
            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(
                loc,
                "main",
                selected => settings.SelectedPage = selected,
                lang => settings.Language = lang);
            var main = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
            main.IsEnabled = false;
            main.Show();
            PumpMs(200);

            var dialog = new WelcomeDialog { DataContext = vm, Owner = main };
            var closed = false;
            ModalTestGuard.Result result = ModalTestGuard.ShowModal(dialog, d =>
            {
                var cancel = (Button)d.FindName("CancelButton")!;
                cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                closed = true;
            });

            Assert.Null(result.Failure);
            Assert.False(result.TimedOut, "welcome dialog did not close within timeout");
            Assert.True(closed);
            Assert.False(dialog.DialogResult == true);
            Assert.False(dialog.IsVisible);
            Assert.True(main.IsVisible);
            main.IsEnabled = true;
            main.Close();
        });
    }

    /// <summary>E15.3-fix: compact 460×400 layout keeps the content inside the
    /// window without clipping (RU/EN texts and four toggles).</summary>
    [Fact]
    public void WelcomeDialog_CompactSize_FitsContent()
    {
        StaTestHost.Run(() =>
        {
            var settings = new AppSettings { Language = "ru", SelectedPage = "main" };
            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(
                loc,
                "main",
                selected => settings.SelectedPage = selected,
                lang => settings.Language = lang);

            foreach (string language in new[] { "ru", "en" })
            {
                var dialog = new WelcomeDialog { DataContext = vm };
                dialog.Width = 460;
                dialog.Height = 400;
                dialog.Show();
                PumpMs(200);
                Assert.Equal(460, dialog.Width);
                Assert.Equal(400, dialog.Height);

                var content = (FrameworkElement)dialog.FindName("ContentPanel")!;
                Point? contentBottom = content.TranslatePoint(new Point(0, content.ActualHeight), dialog);
                Assert.True(contentBottom is not null && contentBottom.Value.Y <= dialog.ActualHeight + 1,
                    $"{language}: content bottom {contentBottom?.Y} exceeds dialog {dialog.ActualHeight}");

                dialog.Close();
            }
        });
    }

    /// <summary>Fix2: the engineering-confirmation dialog shows the yellow
    /// warning triangle; the plain confirmation dialogs keep it hidden.</summary>
    [Fact]
    public void ConfirmDialog_WarningIconOnlyWhenRequested()
    {
        StaTestHost.Run(() =>
        {
            var withIcon = new ConfirmDialog("Title", "Message", "Continue", "Cancel", showWarningIcon: true);
            var iconA = (FrameworkElement)withIcon.FindName("WarningIcon")!;
            Assert.Equal(Visibility.Visible, iconA.Visibility);

            var plain = new ConfirmDialog("Title", "Message", "Apply", "Cancel");
            var iconB = (FrameworkElement)plain.FindName("WarningIcon")!;
            Assert.Equal(Visibility.Collapsed, iconB.Visibility);

            // Fix3: the warning dialog sizes height to content so the second
            // paragraph is never clipped; plain dialogs keep the fixed 250.
            const string longWarning =
                "Неправильные значения инженерных параметров могут привести к нестабильной работе двигателя, колебаниям, резким рывкам руля и повреждению оборудования.\n\n" +
                "Продолжайте только в том случае, если понимаете назначение изменяемых параметров."; // E5 approved text
            var warning = new ConfirmDialog("Изменение инженерных настроек", longWarning, "Продолжить", "Отмена", showWarningIcon: true);
            warning.Show();
            PumpMs(300);
            var messageA = (FrameworkElement)warning.FindName("MessageText")!;
            double messageBottom = messageA.TranslatePoint(new Point(0, messageA.ActualHeight), warning).Y;
            Assert.True(warning.ActualHeight >= 250 && messageBottom <= warning.ActualHeight,
                $"warning dialog clips message: height={warning.ActualHeight} messageBottom={messageBottom}");
            warning.Close();

            plain.Show();
            PumpMs(200);
            Assert.Equal(250, plain.ActualHeight);
            plain.Close();
        });
    }

    /// <summary>E2 follow-up: opt-in safe default — Cancel is the default
    /// button (Enter/Esc/close all cancel); dialogs without the opt-in keep
    /// their previous button defaults unchanged.</summary>
    [Fact]
    public void ConfirmDialog_CancelIsDefaultOnlyWhenRequested()
    {
        StaTestHost.Run(() =>
        {
            var braking = new ConfirmDialog("Title", "Message", "Continue", "Cancel",
                showWarningIcon: true, cancelIsDefault: true);
            var cancelA = (Button)braking.FindName("CancelButton")!;
            var confirmA = (Button)braking.FindName("ConfirmButton")!;
            Assert.True(cancelA.IsDefault);
            Assert.True(cancelA.IsCancel);
            Assert.False(confirmA.IsDefault);

            var plain = new ConfirmDialog("Title", "Message", "Apply", "Cancel");
            var cancelB = (Button)plain.FindName("CancelButton")!;
            var confirmB = (Button)plain.FindName("ConfirmButton")!;
            Assert.False(cancelB.IsDefault);
            Assert.False(confirmB.IsDefault);
            Assert.True(cancelB.IsCancel); // Esc-as-cancel is the pre-existing behavior
        });
    }

    /// <summary>E5: the actual engineering-confirmation dialog as the VM shows
    /// it (warning icon, Cancel as Enter default) — RU/EN visual renders for
    /// owner inspection, saved under %TEMP%\RacingHubVerification-E5.</summary>
    [Fact]
    public void EngineeringConfirmDialog_RendersRuEn_SavePngs()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E5");
            Directory.CreateDirectory(dir);

            void Render(string locTag, string fileName)
            {
                var loc = new LocalizationService(locTag);
                var dialog = new ConfirmDialog(
                    loc["Confirm_EngTitle"],
                    loc["Confirm_EngMessage"] + "\n\n" + loc["Confirm_EngMessage2"],
                    loc["Common_Continue"], loc["Common_Cancel"],
                    showWarningIcon: true, cancelIsDefault: true);
                var cancel = (Button)dialog.FindName("CancelButton")!;
                Assert.True(cancel.IsDefault); // E5: Enter = Cancel
                Assert.True(cancel.IsCancel);

                dialog.Show();
                PumpMs(400);
                dialog.UpdateLayout();
                var message = (FrameworkElement)dialog.FindName("MessageText")!;
                double messageBottom = message.TranslatePoint(new Point(0, message.ActualHeight), dialog).Y;
                Assert.True(messageBottom <= dialog.ActualHeight,
                    $"engineering dialog clips message ({locTag}): height={dialog.ActualHeight} messageBottom={messageBottom}");

                var target = new RenderTargetBitmap((int)dialog.ActualWidth, (int)dialog.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                target.Render(dialog);
                string path = Path.Combine(dir, fileName);
                using (var stream = File.Create(path))
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(target));
                    encoder.Save(stream);
                }

                dialog.Close();
                Assert.True(new FileInfo(path).Length > 3000, $"render too small: {fileName}");
            }

            Render("ru", "engineering-dialog-ru.png");
            Render("en", "engineering-dialog-en.png");
        });
    }

    /// <summary>E4: the Power Limit choice dialog — safe Enter default on
    /// "keep current", warning icon always shown, Esc maps to Cancel (never
    /// to Keep), and RU/EN visual renders for inspection.</summary>
    [Fact]
    public void PowerLimitChoiceDialog_KeepIsDefault_EscCancels_RendersRuEn()
    {
        StaTestHost.Run(() =>
        {
            var dialog = new PowerLimitChoiceDialog(
                "Ограничение мощности",
                "Изменить ограничение мощности при применении пресета?\nТекущее значение: 50%\nЗначение пресета: 80%",
                "Оставить текущий", "Изменить");

            var keep = (Button)dialog.FindName("KeepCurrentButton")!;
            var change = (Button)dialog.FindName("ChangeButton")!;
            Assert.True(keep.IsDefault); // Enter = safe choice (no power change)
            Assert.False(keep.IsCancel);
            Assert.False(change.IsDefault);
            Assert.False(change.IsCancel); // Esc can never land on either button
            Assert.Equal(PresetPowerLimitChoice.Cancel, dialog.Choice);
            var icon = (FrameworkElement)dialog.FindName("WarningIcon")!;
            Assert.Equal(Visibility.Visible, icon.Visibility);

            dialog.Show();
            PumpMs(300);
            // E4 review Major-1: the Enter default is pinned by actual focus
            // (the caption close button precedes KeepCurrent in tab order).
            Assert.Same(keep, Keyboard.FocusedElement);
            dialog.UpdateLayout();
            var message = (FrameworkElement)dialog.FindName("MessageText")!;
            double messageBottom = message.TranslatePoint(new Point(0, message.ActualHeight), dialog).Y;
            Assert.True(messageBottom <= dialog.ActualHeight,
                $"power limit dialog clips message: height={dialog.ActualHeight} messageBottom={messageBottom}");

            // Esc dismissal: the handler records Cancel first; assigning
            // DialogResult on a merely-shown (non-modal) window then throws —
            // the recorded choice is the behavioral pin.
            Assert.Throws<InvalidOperationException>(() =>
                dialog.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog), 0, Key.Escape)
                {
                    RoutedEvent = Window.PreviewKeyDownEvent,
                }));
            Assert.Equal(PresetPowerLimitChoice.Cancel, dialog.Choice);

            // Activating the focused KeepCurrent button records KeepCurrent
            // (DialogResult assignment throws on a merely-shown window, as
            // with Esc above; the recorded choice is the pin).
            Assert.Throws<InvalidOperationException>(() =>
                keep.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)));
            Assert.Equal(PresetPowerLimitChoice.KeepCurrent, dialog.Choice);

            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E4");
            Directory.CreateDirectory(dir);

            void Render(PowerLimitChoiceDialog d, string fileName)
            {
                d.UpdateLayout();
                var target = new RenderTargetBitmap((int)d.ActualWidth, (int)d.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                target.Render(d);
                string path = Path.Combine(dir, fileName);
                using var stream = File.Create(path);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(target));
                encoder.Save(stream);
                Assert.True(new FileInfo(path).Length > 3000, $"render too small: {fileName}");
            }

            Render(dialog, "powerlimit-dialog-ru.png");
            dialog.Close();

            var dialogEn = new PowerLimitChoiceDialog(
                "Power limit",
                "Change the power limit when applying the preset?\nCurrent value: 50%\nPreset value: 80%",
                "Keep current", "Change");
            dialogEn.Show();
            PumpMs(300);
            Render(dialogEn, "powerlimit-dialog-en.png");
            dialogEn.Close();
        });
    }

    /// <summary>Visual verification renders (fix4): every main page in disconnected,
    /// Light and PRO states over the fake HID session chain, saved as PNGs under
    /// %TEMP%\RacingHubVerification-fix4 for owner/AI inspection.</summary>
    [Fact]
    public void RenderPages_DisconnectedLightPro_SavePngs()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-fix4");
            Directory.CreateDirectory(dir);

            var loc = new LocalizationService("ru");
            MainViewModel MakeVm(FFBeast.Core.Session.FFBeastSession? session)
                => TestVms.Create(loc, "main", _ => { }, _ => { }, session);

            void Render(MainViewModel vm, string pageKey, string fileName, string? baseTab = null)
            {
                var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
                window.Show();
                vm.NavigateCommand.Execute(pageKey);
                if (baseTab is not null)
                {
                    vm.SelectBaseTabCommand.Execute(baseTab);
                }
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(900),
                };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    frame.Continue = false;
                };
                timer.Start();
                Dispatcher.PushFrame(frame);
                window.UpdateLayout();

                double scale = 96.0 / 72.0;
                // Render at a fixed 1280x800 DIP surface for comparable screenshots.
                window.Width = 1280;
                window.Height = 800;
                window.UpdateLayout();
                var target = new RenderTargetBitmap(1280, 800, 96, 96, PixelFormats.Pbgra32);
                target.Render(window);
                string path = Path.Combine(dir, fileName);
                using (var stream = File.Create(path))
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(target));
                    encoder.Save(stream);
                }
                window.Close();
                Assert.True(new FileInfo(path).Length > 5000, $"render too small: {fileName}");
                _ = scale;
            }

            // Disconnected (no session/snapshot): dashes, grey disabled controls.
            Render(MakeVm(null), "main", "disconnected-main.png");
            var enLoc = new LocalizationService("en");
            var enVm = TestVms.Create(enLoc, "main", _ => { }, _ => { }, null);
            Render(enVm, "main", "disconnected-en-main.png");
            Render(MakeVm(null), "periphery", "disconnected-periphery.png");

            foreach (bool registered in new[] { false, true })
            {
                string tag = registered ? "pro" : "light";
                var channel = new FakeHidChannel(registered);
                var session = new FFBeast.Core.Session.FFBeastSession(new FakeHidTransport(channel));
                using var _ = session;
                Assert.True(session.Connect());
                var vm = MakeVm(session);
                vm.ShowSnapshot(session.Snapshot);
                Render(vm, "main", $"{tag}-main.png");
                Render(vm, "base-settings", $"{tag}-effects.png", "effects");
                Render(vm, "base-settings", $"{tag}-engineering.png", "engineering");
                Render(vm, "periphery", $"{tag}-periphery.png");
                Render(vm, "diagnostics", $"{tag}-diagnostics.png");
            }
        });
    }
}
