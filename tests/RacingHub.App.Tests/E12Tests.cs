using System.IO;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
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
/// E12.1: voluntary-support window (Monobank) — the About support button is
/// enabled and opens the dialog; the dialog fits the 1280x720 minimum in
/// RU/EN; the Monobank button opens the jar link through BrowserLauncher
/// (success hides the hint, failure shows it without throwing). No network
/// and no real browser launches in tests (launcher override seam).
/// </summary>
[Collection("WpfSta")]
public sealed class E12SupportTests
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

    private static MainViewModel CreateVm(LocalizationService loc)
    {
        var settings = new AppSettings { Language = loc.LanguageTag, SelectedPage = "main" };
        return TestVms.Create(
            loc, "main",
            selected => settings.SelectedPage = selected,
            lang => settings.Language = lang);
    }

    private static SupportDialog CreateDialog(LocalizationService loc) => new(
        loc["About_Support"],
        loc["About_SupportText"],
        loc["About_SupportThanks"],
        loc["About_SupportOpenFailed"],
        loc["Common_Close"]);

    private static void RenderToPng(Window window, double widthDip, double heightDip, string path)
    {
        window.Width = widthDip;
        window.Height = heightDip;
        window.UpdateLayout();
        int pxW = (int)Math.Round(widthDip);
        int pxH = (int)Math.Round(heightDip);
        var target = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
        target.Render(window);
        using var stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        encoder.Save(stream);
    }

    [Fact]
    public void SupportButton_EnabledAndOpensSupportDialog()
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService("ru");
            var vm = CreateVm(loc);
            var window = new Window { Width = 1280, Height = 720 }; // E12.2-fix1: hosts AboutPage below
            var about = new AboutPage { DataContext = vm };
            window.Content = about;
            window.Show();
            PumpMs(500);

            var button = (Button)about.FindName("SupportButton")!;
            Assert.True(button.IsEnabled);
            Assert.Equal("Поддержать разработку", button.Content.ToString());

            SupportDialog? seen = null;
            var closer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(150),
            };
            closer.Tick += (_, _) =>
            {
                foreach (Window open in Application.Current.Windows)
                {
                    if (open is SupportDialog dialog)
                    {
                        seen = dialog;
                        dialog.Close();
                    }
                }
            };
            closer.Start();
            try
            {
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            finally
            {
                closer.Stop();
            }

            Assert.NotNull(seen);
            Assert.Equal("Поддержать разработку", ((TextBlock)seen!.FindName("TitleText")!).Text);
            window.Close();
        });
    }

    [Fact]
    public void SupportDialog_RendersRuEn_FitsMinimumWindow()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E12");
            Directory.CreateDirectory(dir);

            foreach (string lang in new[] { "ru", "en" })
            {
                var loc = new LocalizationService(lang);
                var dialog = CreateDialog(loc);
                dialog.Show();
                PumpMs(400);

                // The modal must fit the 1280x720 minimum window in both languages.
                Assert.True(dialog.ActualWidth <= 1280, $"{lang}: width {dialog.ActualWidth}");
                Assert.True(dialog.ActualHeight <= 720, $"{lang}: height {dialog.ActualHeight}");

                var monobank = (Button)dialog.FindName("MonobankButton")!;
                // E12.1-fix1: Monobank is the only lime button; Close is the dark secondary style.
                Assert.Same(dialog.TryFindResource("FooterSaveButton"), monobank.Style);
                var closeButton = (Button)dialog.FindName("CloseButton")!;
                Assert.Same(dialog.TryFindResource("SecondaryWideButton"), closeButton.Style);
                Assert.True(monobank.IsEnabled);
                Assert.Equal(Visibility.Visible, monobank.Visibility);
                Assert.Equal("Monobank", System.Windows.Automation.AutomationProperties.GetName(monobank));
                var failed = (FrameworkElement)dialog.FindName("OpenFailedText")!;
                Assert.Equal(Visibility.Collapsed, failed.Visibility);

                string path = Path.Combine(dir, $"support-{lang}-1280x720.png");
                RenderToPng(dialog, dialog.ActualWidth, dialog.ActualHeight, path);
                Assert.True(new FileInfo(path).Length > 3000, $"render too small: {path}");
                dialog.Close();
            }
        });
    }

    [Fact]
    public void AboutPage_RendersAt1280x720And1600x900_RuEn()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E12");
            Directory.CreateDirectory(dir);

            foreach ((string lang, double w, double h) in new[]
            {
                ("ru", 1280.0, 720.0), ("en", 1280.0, 720.0),
                ("ru", 1600.0, 900.0), ("en", 1600.0, 900.0),
            })
            {
                var vm = CreateVm(new LocalizationService(lang));
                var window = new MainWindow { DataContext = vm, Width = w, Height = h };
                window.Show();
                vm.NavigateCommand.Execute("about");
                PumpMs(500);
                string path = Path.Combine(
                    dir, $"about-{lang}-{(int)w}x{(int)h}.png");
                RenderToPng(window, w, h, path);
                Assert.True(new FileInfo(path).Length > 5000, $"render too small: {path}");
                window.Close();
            }
        });
    }

    [Fact]
    public void MonobankClick_OpensJarLink_SuccessAndFailurePaths()
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService("en");
            var dialog = CreateDialog(loc);
            dialog.Show();
            PumpMs(300);

            var button = (Button)dialog.FindName("MonobankButton")!;
            var failed = (FrameworkElement)dialog.FindName("OpenFailedText")!;

            string? captured = null;
            try
            {
                BrowserLauncher.OpenOverride = url =>
                {
                    captured = url;
                    return true;
                };
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("https://send.monobank.ua/jar/6XMtasksAb", captured);
                Assert.Equal(SupportDialog.MonobankUrl, captured);
                Assert.Equal(Visibility.Collapsed, failed.Visibility);

                BrowserLauncher.OpenOverride = _ => false;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(Visibility.Visible, failed.Visibility);
            }
            finally
            {
                BrowserLauncher.OpenOverride = null;
            }

            dialog.Close();
        });
    }

    [Fact]
    public void BrowserLauncher_EmptyUrl_ReturnsFalseWithoutThrowing()
    {
        Assert.False(BrowserLauncher.TryOpen(string.Empty));
        Assert.False(BrowserLauncher.TryOpen("   "));
    }

    [Fact]
    public void SupportLocalization_RuEnTexts()
    {
        var ru = new LocalizationService("ru");
        var en = new LocalizationService("en");

        Assert.Equal("Поддержать разработку", ru["About_Support"]);
        Assert.Equal("Support development", en["About_Support"]);
        Assert.Contains("FFBeast Racing Hub — бесплатное приложение с открытым исходным кодом.", ru["About_SupportText"]);
        Assert.Contains("FFBeast Racing Hub is a free and open-source application.", en["About_SupportText"]);
        Assert.Contains("добровольно поддержать", ru["About_SupportText"]);
        Assert.Contains("you can support its development", en["About_SupportText"]);
        Assert.Equal("Спасибо за поддержку!", ru["About_SupportThanks"]);
        Assert.Equal("Thank you for your support!", en["About_SupportThanks"]);
        Assert.False(string.IsNullOrWhiteSpace(ru["About_SupportOpenFailed"]));
        Assert.False(string.IsNullOrWhiteSpace(en["About_SupportOpenFailed"]));
    }
}

/// <summary>Fake GitHub API transport for E12.2 tests (no real network).</summary>
internal sealed class FakeHttpHandler(HttpStatusCode statusCode, string body) : HttpMessageHandler
{
    public Uri? LastRequestUri { get; private set; }

    public string? LastUserAgent { get; private set; }

    public Exception? Failure { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastRequestUri = request.RequestUri;
        Trace.WriteLine($"FakeHttpHandler: {request.Method} {request.RequestUri}");
        LastUserAgent = request.Headers.UserAgent.ToString();
        if (Failure is not null)
        {
            return Task.FromException<HttpResponseMessage>(Failure);
        }

        var response = new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
            RequestMessage = request,
        };
        return Task.FromResult(response);
    }
}

/// <summary>
/// E12.2/E12.3: GitHub Releases update check on substituted API responses,
/// the latched menu notification, its geometry (bottom items must not move),
/// the details dialog and the activated GitHub button. Serialized with the
/// other STA tests because the handler/browser seams are process-wide.
/// </summary>
[Collection("WpfSta")]
public sealed class E12UpdateTests
{
    private static string ReleaseJson(string tag, string url)
        => "{\"tag_name\":\"" + tag + "\",\"html_url\":\"" + url + "\"}";

    private static string ReleaseUrl(string tag) => RepositoryInfo.Url + "/releases/tag/" + tag;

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

    /// <summary>Runs an async operation on the STA thread by pumping the dispatcher.</summary>
    private static void PumpUntilDone(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            PumpMs(25);
        }

        task.GetAwaiter().GetResult();
    }

    /// <summary>Waits (with dispatcher pumping) until the About check leaves the
    /// "checking" state — the HTTP part completes on a thread-pool thread, so
    /// task.IsCompleted alone is not a reliable signal from the STA thread.
    /// The caller must install the handler override BEFORE creating the VM,
    /// because the constructor already starts one fire-and-forget check.</summary>
    private static void RunCheckUntilSettled(MainViewModel vm)
    {
        Task task = vm.About.CheckUpdatesAsync();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (vm.About.IsCheckingUpdates && DateTime.UtcNow < deadline)
        {
            PumpMs(25);
        }

        Assert.False(vm.About.IsCheckingUpdates, "update check did not settle in time");
        PumpUntilDone(task);
        // The continuation that updates LatestVersion/IsUpdateStatusLink runs
        // back on this dispatcher after the await — pump once more so the
        // final property state is observable before asserting.
        PumpMs(100);
    }

    private static MainViewModel CreateVm(LocalizationService loc)
    {
        var settings = new AppSettings { Language = loc.LanguageTag, SelectedPage = "main" };
        return TestVms.Create(
            loc, "main",
            selected => settings.SelectedPage = selected,
            lang => settings.Language = lang);
    }

    private static async Task<UpdateCheckResult> CheckWith(FakeHttpHandler handler)
    {
        UpdateCheckService.HandlerOverride = handler;
        try
        {
            return await UpdateCheckService.CheckAsync();
        }
        finally
        {
            UpdateCheckService.HandlerOverride = null;
        }
    }

    [Fact]
    public async Task UpdateCheck_NewStableRelease_ReportsAvailableWithUrl()
    {
        var handler = new FakeHttpHandler(HttpStatusCode.OK, ReleaseJson("v0.5.1", ReleaseUrl("v0.5.1")));
        UpdateCheckResult result = await CheckWith(handler);

        Assert.Equal(UpdateCheckOutcome.UpdateAvailable, result.Outcome);
        Assert.Equal("0.5.1", result.LatestVersion);
        Assert.Equal(ReleaseUrl("v0.5.1"), result.ReleaseUrl);
        Assert.Equal(RepositoryInfo.LatestReleaseApiUrl, handler.LastRequestUri?.ToString());
        Assert.Contains("RacingHub", handler.LastUserAgent);
    }

    [Fact]
    public async Task UpdateCheck_StableEqualToCurrent_ReportsUpToDate()
    {
        // Current build is the stable 0.5.0 itself: the same tag is not an update
        // (prerelease precedence is covered directly by CompareVersions tests).
        var handler = new FakeHttpHandler(HttpStatusCode.OK, ReleaseJson("v0.5.0", ReleaseUrl("v0.5.0")));
        UpdateCheckResult result = await CheckWith(handler);
        Assert.Equal(UpdateCheckOutcome.UpToDate, result.Outcome);
        Assert.Null(result.LatestVersion);
    }

    [Fact]
    public async Task UpdateCheck_OlderOrEqualTag_ReportsUpToDate()
    {
        foreach (string tag in new[] { "v0.2.9", "v0.3.0-beta.1", "0.3.0-alpha", "v0.4.0-beta.1", "0.4.0-alpha", "v0.5.0-beta.1" })
        {
            var handler = new FakeHttpHandler(HttpStatusCode.OK, ReleaseJson(tag, ReleaseUrl(tag)));
            UpdateCheckResult result = await CheckWith(handler);
            Assert.Equal(UpdateCheckOutcome.UpToDate, result.Outcome);
        }
    }

    [Fact]
    public async Task UpdateCheck_NetworkAndPayloadFailures_FailedNeverThrow()
    {
        var throwing = new FakeHttpHandler(HttpStatusCode.OK, "{}")
        {
            Failure = new HttpRequestException("simulated network failure"),
        };
        Assert.Equal(UpdateCheckOutcome.Failed, (await CheckWith(throwing)).Outcome);

        foreach (string body in new[] { "not json", "{}", ReleaseJson("vX.Y", ReleaseUrl("vX.Y")) })
        {
            var handler = new FakeHttpHandler(HttpStatusCode.OK, body);
            Assert.Equal(UpdateCheckOutcome.Failed, (await CheckWith(handler)).Outcome);
        }

        var unauthorized = new FakeHttpHandler(HttpStatusCode.Unauthorized, "{}");
        Assert.Equal(UpdateCheckOutcome.Failed, (await CheckWith(unauthorized)).Outcome);
    }

    [Fact]
    public void CompareVersions_FollowsSemVerPrecedence()
    {
        Assert.True(UpdateCheckService.CompareVersions("1.0.0", "1.0.0-alpha") > 0);
        Assert.True(UpdateCheckService.CompareVersions("1.0.0-alpha", "1.0.0") < 0);
        Assert.True(UpdateCheckService.CompareVersions("1.0.0-alpha.1", "1.0.0-alpha") > 0);
        Assert.True(UpdateCheckService.CompareVersions("1.0.0-alpha.beta", "1.0.0-alpha.1") > 0);
        Assert.True(UpdateCheckService.CompareVersions("1.0.0-beta.2", "1.0.0-beta.1") > 0);
        Assert.True(UpdateCheckService.CompareVersions("1.0.0-beta.2", "1.0.0-beta.11") < 0);
        Assert.True(UpdateCheckService.CompareVersions("2.1.1", "2.1.0") > 0);
        Assert.Equal(0, UpdateCheckService.CompareVersions("1.0.0+build.5", "1.0.0"));
        Assert.Equal(0, UpdateCheckService.CompareVersions("0.4.0-beta.1", "0.4.0-beta.1"));
        Assert.Throws<FormatException>(() => UpdateCheckService.CompareVersions("vX.Y", "1.0.0"));
    }

    private static Button? FindButtonByContent(DependencyObject root, string content)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button b
                && (b.Content is string s && s == content
                    || b.Content is DependencyObject contentRoot && ContainsText(contentRoot, content)))
            {
                return b;
            }

            Button? found = FindButtonByContent(child, content);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static bool ContainsText(DependencyObject root, string text)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock tb && tb.Text == text)
            {
                return true;
            }

            if (ContainsText(child, text))
            {
                return true;
            }
        }

        return false;
    }

    private static double TopY(UIElement visual, UIElement ancestor)
        => visual.TranslatePoint(new Point(0, 0), ancestor).Y;

    [Fact]
    public void MenuBlock_AppearsLatched_AndBottomItemsDoNotMove()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E12");
            Directory.CreateDirectory(dir);

            double? diagnosticsCreviceYWithoutBlock = null;
            try
            {
                // --- baseline: no update (404) -> block hidden
                UpdateCheckService.HandlerOverride = new FakeHttpHandler(HttpStatusCode.NotFound, "{}");
                var vmClean = CreateVm(new LocalizationService("en"));
                RunCheckUntilSettled(vmClean);
                Assert.False(vmClean.HasUpdateAvailable);

                var windowClean = new MainWindow { DataContext = vmClean, Width = 1280, Height = 720 };
                windowClean.Show();
                PumpMs(600);
                var diagClean = FindButtonByContent(windowClean, "Diagnostics");
                Assert.NotNull(diagClean);
                diagnosticsCreviceYWithoutBlock = TopY(diagClean!, windowClean);
                var blockClean = (Button)windowClean.FindName("UpdateNotificationButton")!;
                Assert.Equal(Visibility.Collapsed, blockClean.Visibility);
                windowClean.Close();

                // --- update available: block visible directly above Diagnostics, latched
                UpdateCheckService.HandlerOverride = new FakeHttpHandler(
                    HttpStatusCode.OK, ReleaseJson("v0.5.1", ReleaseUrl("v0.5.1")));
                var loc = new LocalizationService("en");
                var vm = CreateVm(loc);
                RunCheckUntilSettled(vm);
                Assert.True(vm.HasUpdateAvailable);
                Assert.Equal("0.5.1", vm.AvailableUpdateVersion);
                Assert.Equal(ReleaseUrl("v0.5.1"), vm.AvailableReleaseUrl);
                Assert.Contains("v0.5.1", vm.AvailableUpdateText);

                var window = new MainWindow { DataContext = vm, Width = 1280, Height = 720 };
                window.Show();
                PumpMs(600);
                var block = (Button)window.FindName("UpdateNotificationButton")!;
                Assert.Equal(Visibility.Visible, block.Visibility);
                var diag = FindButtonByContent(window, "Diagnostics");
                Assert.NotNull(diag);
                Assert.True(TopY(block, window) < TopY(diag!, window), "block must sit above Diagnostics");
                // Bottom-anchored group: Diagnostics Y is unchanged by the block.
                Assert.Equal(diagnosticsCreviceYWithoutBlock!.Value, TopY(diag!, window), precision: 1);

                string path = Path.Combine(dir, "update-block-en-1280x720.png");
                window.UpdateLayout();
                var target = new RenderTargetBitmap(1280, 720, 96, 96, PixelFormats.Pbgra32);
                target.Render(window);
                using (var stream = File.Create(path))
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(target));
                    encoder.Save(stream);
                }
                window.Close();

                // Latch: a later neutral check must not dismiss the notification.
                UpdateCheckService.HandlerOverride = new FakeHttpHandler(
                    HttpStatusCode.OK, ReleaseJson("v0.2.9", ReleaseUrl("v0.2.9")));
                RunCheckUntilSettled(vm);
                Assert.True(vm.HasUpdateAvailable);
            }
            finally
            {
                UpdateCheckService.HandlerOverride = null;
            }
        });
    }

    [Fact]
    public void UpdateDialog_OpenReleaseUsesUrl_AndFailureShowsHint()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E12");
            Directory.CreateDirectory(dir);

            foreach (string lang in new[] { "ru", "en" })
            {
                var loc = new LocalizationService(lang);
                var dialog = new UpdateDialog(
                    loc["Update_DialogTitle"],
                    string.Format(System.Globalization.CultureInfo.InvariantCulture, loc["Update_CurrentVersion"], RacingHub.App.AppVersion.DisplayText),
                    string.Format(System.Globalization.CultureInfo.InvariantCulture, loc["Update_LatestVersion"], "v0.5.1"),
                    loc["Update_OpenRelease"],
                    loc["Update_OpenFailed"],
                    loc["Common_Close"],
                    ReleaseUrl("v0.5.1"));
                dialog.Show();
                PumpMs(400);

                Assert.True(dialog.ActualWidth <= 1280 && dialog.ActualHeight <= 720);
                var open = (Button)dialog.FindName("OpenReleaseButton")!;
                var failed = (FrameworkElement)dialog.FindName("OpenFailedText")!;

                string? captured = null;
                try
                {
                    BrowserLauncher.OpenOverride = url =>
                    {
                        captured = url;
                        return true;
                    };
                    open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(ReleaseUrl("v0.5.1"), captured);
                    Assert.Equal(Visibility.Collapsed, failed.Visibility);

                    BrowserLauncher.OpenOverride = _ => false;
                    open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(Visibility.Visible, failed.Visibility);
                }
                finally
                {
                    BrowserLauncher.OpenOverride = null;
                }

                string path = Path.Combine(dir, $"update-dialog-{lang}.png");
                dialog.UpdateLayout();
                var target = new RenderTargetBitmap((int)dialog.ActualWidth, (int)dialog.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                target.Render(dialog);
                using (var stream = File.Create(path))
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(target));
                    encoder.Save(stream);
                }
                dialog.Close();
            }
        });
    }

    /// <summary>E12.2-fix1 regression: header close crosses must be clickable on a
    /// real window — WindowChrome.IsHitTestVisibleInChrome must be True for the
    /// CaptionButton style they use (bare Buttons inside CaptionHeight area were
    /// swallowed by the chrome). Verified both by the flag and by an actual
    /// button click closing the dialog.</summary>
    [Fact]
    public void DialogCloseCrosses_AreClickableAndCloseWindows()
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService("en");
            Window[] dialogs =
            [
                new SupportDialog(
                    loc["About_Support"], loc["About_SupportText"], loc["About_SupportThanks"],
                    loc["About_SupportOpenFailed"], loc["Common_Close"]),
                new UpdateDialog(
                    loc["Update_DialogTitle"], "Current version: v0.5.0", "New version: v0.5.1",
                    loc["Update_OpenRelease"], loc["Update_OpenFailed"], loc["Common_Close"],
                    ReleaseUrl("v0.5.1")),
                new TextInfoDialog("MIT License", "body", loc["Common_Close"]),
            ];

            foreach (Window dialog in dialogs)
            {
                dialog.Show();
                PumpMs(250);
                Button? crossButton = FindChromeCross(dialog);
                Assert.NotNull(crossButton);
                Assert.True(System.Windows.Shell.WindowChrome.GetIsHitTestVisibleInChrome(crossButton!),
                    $"{dialog.GetType().Name}: close cross must set IsHitTestVisibleInChrome");
                // Regression (fix1 live check): CaptionButton does not right-align
                // by itself — without HorizontalAlignment the cross lands mid-header.
                Assert.Equal(HorizontalAlignment.Right, crossButton!.HorizontalAlignment);
                crossButton!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpMs(600);
                // Shown modeless in this test: Close() hides it; a modal ShowDialog
                // unloads it instead. Either way the window must no longer be visible.
                Assert.False(dialog.IsVisible, $"{dialog.GetType().Name}: cross click must close the window");
            }
        });
    }

    private static Button? FindChromeCross(Window window)
    {
        // The header cross is the direct Button child named via AutomationProperties "Close".
        foreach (Button b in FindAllButtons(window))
        {
            if (System.Windows.Automation.AutomationProperties.GetName(b) == "Close")
            {
                return b;
            }
        }

        return null;
    }

    private static IEnumerable<Button> FindAllButtons(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button b)
            {
                yield return b;
            }

            foreach (Button nested in FindAllButtons(child))
            {
                yield return nested;
            }
        }
    }

    /// <summary>E12.2-fix1: a failed check renders neutral (dot + text), not lime;
    /// lime stays reserved for up-to-date / update-available.</summary>
    [Fact]
    public async Task UpdateStatus_FailedIsNeutral_UpToDateAndAvailableAreLime()
    {
        var loc = new LocalizationService("en");
        var about = new AboutViewModel(loc);
        try
        {
            UpdateCheckService.HandlerOverride = new FakeHttpHandler(HttpStatusCode.NotFound, "{}");
            await about.CheckUpdatesAsync();
            Assert.Equal(UpdateCheckOutcome.Failed, await LastOutcome(about));
            Assert.True(about.IsUpdateStatusNeutral);
            Assert.False(about.IsUpdateStatusLink);

            UpdateCheckService.HandlerOverride = new FakeHttpHandler(
                HttpStatusCode.OK, ReleaseJson("v0.2.0", ReleaseUrl("v0.2.0")));
            await about.CheckUpdatesAsync();
            Assert.False(about.IsUpdateStatusNeutral);
            Assert.False(about.IsUpdateStatusLink);

            UpdateCheckService.HandlerOverride = new FakeHttpHandler(
                HttpStatusCode.OK, ReleaseJson("v0.5.1", ReleaseUrl("v0.5.1")));
            await about.CheckUpdatesAsync();
            Assert.False(about.IsUpdateStatusNeutral);
            Assert.True(about.IsUpdateStatusLink);
            Assert.Equal("0.5.1", about.LatestVersion);
        }
        finally
        {
            UpdateCheckService.HandlerOverride = null;
        }
    }

    private static async Task<UpdateCheckOutcome?> LastOutcome(AboutViewModel about)
    {
        // Reading back the private outcome through the public status text mapping.
        string text = about.UpdateStatusText;
        var loc = new LocalizationService("en");
        return text switch
        {
            _ when text == loc["About_UpdateFailed"] => UpdateCheckOutcome.Failed,
            _ when text == loc["About_UpdateUpToDate"] => UpdateCheckOutcome.UpToDate,
            _ when text == loc["About_UpdateAvailable"] => UpdateCheckOutcome.UpdateAvailable,
            _ => null,
        };
    }

    /// <summary>E12.2-fix1: the lime About status is a link (underline + hand
    /// cursor) and opens the shared UpdateDialog logic — no separate button.</summary>
    [Fact]
    public void AboutUpdateStatus_IsLinkWhenAvailable_OpensUpdateDialog()
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService("en");
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E12");
            Directory.CreateDirectory(dir);

            // Handler installed BEFORE the VM is created: the constructor's
            // fire-and-forget startup check must not race the real endpoint.
            var handler = new FakeHttpHandler(HttpStatusCode.OK, ReleaseJson("v0.5.1", ReleaseUrl("v0.5.1")));
            UpdateCheckService.HandlerOverride = handler;
            var vm = CreateVm(loc);
            try
            {
                RunCheckUntilSettled(vm);
                Assert.Equal(RepositoryInfo.LatestReleaseApiUrl, handler.LastRequestUri?.ToString());
                Assert.True(vm.About.IsUpdateStatusLink,
                    $"outcome text='{vm.About.UpdateStatusText}' latest='{vm.About.LatestVersion}' neutral={vm.About.IsUpdateStatusNeutral} failure='{UpdateCheckService.LastFailure}'");

                var window = new Window { Width = 1280, Height = 720 };
                var about = new AboutPage { DataContext = vm };
                window.Content = about;
                window.Show();
                PumpMs(500);

                var status = (TextBlock)about.FindName("UpdateStatusText")!;
                Assert.Equal("A newer version is available", status.Text);
                // The style trigger only applies once the visual tree is realized;
                // measure explicitly (tests run headless at 100% DPI).
                about.UpdateLayout();
                Assert.Equal(System.Windows.Input.Cursors.Hand, status.Cursor);
                Assert.NotNull(status.TextDecorations);
                Assert.Contains(status.TextDecorations!, d => d.Location == TextDecorationLocation.Underline);

                // Render for visual acceptance (EN/RU).
                var target = new RenderTargetBitmap(1280, 720, 96, 96, PixelFormats.Pbgra32);
                target.Render(window);
                using (var stream = File.Create(Path.Combine(dir, "about-update-link-en.png")))
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(target));
                    encoder.Save(stream);
                }

                UpdateDialog? seen = null;
                var closer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(150),
                };
                closer.Tick += (_, _) =>
                {
                    foreach (Window open in Application.Current.Windows)
                    {
                        if (open is UpdateDialog dialog)
                        {
                            seen = dialog;
                            dialog.Close();
                        }
                    }
                };
                // Simulate the full-suite STA host state: a previous test's
                // MainWindow was shown and closed, and Application.MainWindow
                // still points at that closed window. Regression: assigning it
                // as Owner throws, so ShowUpdateDialog must guard on IsVisible.
                var previousMainWindow = Application.Current!.MainWindow;
                var staleMain = new MainWindow { DataContext = vm };
                staleMain.Show();
                PumpMs(150);
                staleMain.Close();
                PumpMs(150);
                Application.Current.MainWindow = staleMain;

                closer.Start();
                try
                {
                    status.RaiseEvent(new MouseButtonEventArgs(
                        Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
                    // The modal ShowDialog pumps in a nested frame: give the
                    // closer tick time to observe and dismiss it.
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (seen is null && DateTime.UtcNow < deadline)
                    {
                        PumpMs(100);
                    }
                }
                finally
                {
                    closer.Stop();
                }

                Assert.NotNull(seen);
                Assert.Contains("v0.5.1", ((TextBlock)seen!.FindName("LatestVersionText")!).Text);
                window.Close();
                Application.Current!.MainWindow = previousMainWindow;
            }
            finally
            {
                UpdateCheckService.HandlerOverride = null;
            }
        });
    }

    [Fact]
    public void ReportProblemButton_EnabledAndOpensNewIssueUrl()
    {
        StaTestHost.Run(() =>
        {
            var page = new DiagnosticsPage { DataContext = CreateVm(new LocalizationService("en")) };
            var button = (Button)page.FindName("ReportProblemButton")!;
            Assert.True(button.IsEnabled);

            string? captured = null;
            try
            {
                BrowserLauncher.OpenOverride = url =>
                {
                    captured = url;
                    return true;
                };
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("https://github.com/savachenko44-lang/RacingHub/issues/new", captured);
                Assert.Equal(RepositoryInfo.NewIssueUrl, captured);
            }
            finally
            {
                BrowserLauncher.OpenOverride = null;
            }
        });
    }

    [Fact]
    public void GitHubButton_EnabledAndOpensRepositoryUrl()
    {
        StaTestHost.Run(() =>
        {
            var vm = CreateVm(new LocalizationService("en"));
            var about = new AboutPage { DataContext = vm };
            var button = (Button)about.FindName("GitHubButton")!;
            Assert.True(button.IsEnabled);

            string? captured = null;
            try
            {
                BrowserLauncher.OpenOverride = url =>
                {
                    captured = url;
                    return true;
                };
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("https://github.com/savachenko44-lang/RacingHub", captured);
                Assert.Equal(RepositoryInfo.Url, captured);
            }
            finally
            {
                BrowserLauncher.OpenOverride = null;
            }
        });
    }

    [Fact]
    public void UpdateLocalization_RuEnTexts()
    {
        var ru = new LocalizationService("ru");
        var en = new LocalizationService("en");

        Assert.Equal("Доступна версия v0.5.1", string.Format(System.Globalization.CultureInfo.InvariantCulture, ru["Menu_UpdateAvailable"], "v0.5.1"));
        Assert.Equal("Version v0.5.1 available", string.Format(System.Globalization.CultureInfo.InvariantCulture, en["Menu_UpdateAvailable"], "v0.5.1"));
        Assert.Equal("Доступна новая версия", ru["Update_DialogTitle"]);
        Assert.Equal("A newer version is available", en["Update_DialogTitle"]);
        Assert.Equal("Текущая версия: v0.5.0", string.Format(System.Globalization.CultureInfo.InvariantCulture, ru["Update_CurrentVersion"], "v0.5.0"));
        Assert.Equal("Current version: v0.5.0", string.Format(System.Globalization.CultureInfo.InvariantCulture, en["Update_CurrentVersion"], "v0.5.0"));
        Assert.Equal("Открыть страницу релиза", ru["Update_OpenRelease"]);
        Assert.Equal("Open release page", en["Update_OpenRelease"]);
        Assert.False(string.IsNullOrWhiteSpace(ru["Update_OpenFailed"]));
        Assert.False(string.IsNullOrWhiteSpace(en["Update_OpenFailed"]));
    }
}
