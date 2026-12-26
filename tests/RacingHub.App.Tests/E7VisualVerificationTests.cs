using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FFBeast.Core.Models;
using RacingHub.App.Tests.VisualVerification;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;

namespace RacingHub.App.Tests;

/// <summary>E7 visual acceptance matrix: Settings, Diagnostics and About in
/// RU/EN at 1280x720 and 1600x900 DIP, rendered by the real WPF app with the
/// test-only fake PRO device and explicit temporary paths.</summary>
[Collection("WpfSta")]
public sealed class E7VisualVerificationTests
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

    private static void ConfigureDiagnostics(MainViewModel vm)
    {
        vm.Diagnostics.AddEntryDirect(DiagLevel.Info, "Diag_MsgAppStarted",
            new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        vm.Diagnostics.AddEntryDirect(DiagLevel.Info, "Diag_MsgUsbConnected",
            new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        vm.Diagnostics.AddEntryDirect(DiagLevel.Warn, "Diag_MsgParseErrors",
            new DateTimeOffset(2026, 12, 25, 12, 0, 1, TimeSpan.Zero));
        vm.Diagnostics.AddEntryDirect(DiagLevel.Info, "Diag_MsgUpdateCheckUpToDate",
            new DateTimeOffset(2026, 12, 25, 12, 0, 2, TimeSpan.Zero), "0.5.0");
    }

    [Fact]
    public void RenderE7Matrix_SettingsDiagnosticsAbout_RuEn_BothSizes()
    {
        StaTestHost.Run(() =>
        {
            var results = new List<VisualRenderResult>();
            foreach (string language in new[] { "ru", "en" })
            {
                foreach ((int width, int height) in new[] { (1280, 720), (1600, 900) })
                {
                    foreach (string page in new[] { "settings", "diagnostics", "about" })
                    {
                        results.Add(WpfVisualHarness.Render(new VisualScenario(
                            VisualLicense.Pro,
                            language,
                            page,
                            null,
                            WidthDip: width,
                            HeightDip: height,
                            Stage: "E7-final",
                            FileName: $"e7-{page}-{language}-{width}x{height}.png",
                            Configure: page == "diagnostics" ? ConfigureDiagnostics : null), ctx =>
                        {
                            MainViewModel vm = ctx.Vm;
                            if (page == "settings")
                            {
                                var settings = Assert.Single(Descendants<SettingsPage>(ctx.Window));
                                Assert.True(settings.IsVisible);
                                Assert.NotNull(settings.FindName("AppManagementColumn"));
                                Assert.NotNull(settings.FindName("HotkeysColumn"));
                                Assert.NotNull(settings.FindName("WheelCenterSectionTitle"));
                                Assert.NotNull(settings.FindName("WheelCenterSectionDivider"));
                                Assert.DoesNotContain(Descendants<ComboBox>(settings), c =>
                                    c.Name == "GamePresetCombo");
                            }
                            else if (page == "diagnostics")
                            {
                                var diagnostics = Assert.Single(Descendants<DiagnosticsPage>(ctx.Window));
                                Assert.True(diagnostics.IsVisible);
                                Assert.NotNull(diagnostics.FindName("LogList"));
                                Assert.NotNull(diagnostics.FindName("ReportProblemButton"));
                            }
                            else
                            {
                                var about = Assert.Single(Descendants<AboutPage>(ctx.Window));
                                Assert.True(about.IsVisible);
                                var appName = Assert.IsType<TextBlock>(about.FindName("AppNameText"));
                                Assert.Equal("FFBeast Racing Hub", appName.Text);
                                Assert.NotNull(vm.About.VersionText);
                            }

                            // Existing production shell: brand slot/nav/footer stay in place.
                            Assert.NotNull(ctx.Window.FindName("BrandLogoSlot"));
                            Assert.NotNull(ctx.Window.FindName("RootGrid"));
                        }));
                    }
                }
            }

            Assert.Equal(12, results.Count);
            Assert.Equal(12, results.Select(r => Path.GetFileName(r.FilePath))
                .Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.All(results, r =>
            {
                Assert.True(File.Exists(r.FilePath));
                Assert.True(r.FileSizeBytes > 5000, $"render too small: {r.FilePath}");
            });

            // Acceptance capture: only when explicitly requested by the operator
            // through an env var, copy the matrix to a persistent folder.
            string? captureDir = Environment.GetEnvironmentVariable("RACINGHUB_E7_CAPTURE_DIR");
            if (!string.IsNullOrWhiteSpace(captureDir))
            {
                Directory.CreateDirectory(captureDir);
                foreach (VisualRenderResult result in results)
                {
                    File.Copy(result.FilePath, Path.Combine(captureDir, Path.GetFileName(result.FilePath)), overwrite: true);
                }
            }
        });
    }
}
