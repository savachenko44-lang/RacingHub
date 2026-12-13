using System.IO;
using System.Windows;
using System.Windows.Controls;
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
            var vm = new MainViewModel(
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
                new EffectsPage { DataContext = vm },
                new EngineeringPage { DataContext = vm },
                new PeripheryPage { DataContext = vm },
                new DiagnosticsPage { DataContext = vm },
                new AboutPage { DataContext = vm },
                new PresetsPage { DataContext = vm },
                new PedalsPage { DataContext = vm },
                new PlaceholderPage { DataContext = vm },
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
                "Неправильные настройки энкодера, количества пар полюсов или тормозного резистора могут привести к неконтролируемому движению руля или повреждению оборудования.\n\n" +
                "Повторное предупреждение в рамках текущего подключения не отображается";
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
                => new(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });

            void Render(MainViewModel vm, string pageKey, string fileName)
            {
                var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
                window.Show();
                vm.NavigateCommand.Execute(pageKey);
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
            var enVm = new MainViewModel(enLoc, "main", _ => { }, _ => { }, null, 15.0, _ => { });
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
                Render(vm, "effects", $"{tag}-effects.png");
                Render(vm, "engineering", $"{tag}-engineering.png");
                Render(vm, "periphery", $"{tag}-periphery.png");
                Render(vm, "diagnostics", $"{tag}-diagnostics.png");
            }
        });
    }
}
