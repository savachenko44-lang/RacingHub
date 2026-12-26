using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using RacingHub.App.Tests.VisualVerification;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;

namespace RacingHub.App.Tests;

/// <summary>E8 visual acceptance: Backup &amp; Restore tab, RU/EN, real WPF render
/// over the fake PRO channel and isolated temporary paths.</summary>
[Collection("WpfSta")]
public sealed class E8VisualVerificationTests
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

    private static void AssertCardHeightsAndGraphiteButtons(BackupPage page)
    {
        var createCard = Assert.IsType<ContentControl>(page.FindName("CreateBackupCard"));
        var restoreCard = Assert.IsType<ContentControl>(page.FindName("RestoreBackupCard"));
        Assert.True(createCard.ActualHeight > 80);
        Assert.InRange(restoreCard.ActualHeight, createCard.ActualHeight - 0.5, createCard.ActualHeight + 0.5);

        var create = Assert.IsType<Button>(page.FindName("CreateBackupButton"));
        var restore = Assert.IsType<Button>(page.FindName("RestoreBackupButton"));
        Assert.Same(page.FindResource("SecondaryButton"), create.Style);
        Assert.Same(page.FindResource("SecondaryButton"), restore.Style);
    }

    [Fact]
    public void RenderE8BackupTab_SelectedFile_RuEn_1280x720()
    {
        StaTestHost.Run(() =>
        {
            string path = Path.Combine(TestIsolation.CreateTempDirectory("RacingHubE8Visual"), "backup.json");
            var backup = new DeviceBackup
            {
                FormatVersion = DeviceBackup.CurrentFormatVersion,
                CreatedAtUtc = new DateTimeOffset(2026, 12, 25, 12, 30, 0, TimeSpan.Zero),
                DeviceModel = DeviceBackup.ModelPro,
                FirmwareVersion = "1/26.1.1",
                Values =
                [
                    new DeviceBackupValue(FieldId.MotionRange, 0, 720),
                    new DeviceBackupValue(FieldId.StaticDampeningStrength, 0, 3),
                    new DeviceBackupValue(FieldId.PowerLimit, 0, 30),
                ],
            };
            Assert.True(backup.TrySaveAtomic(path, out string? error), error);

            var results = new List<VisualRenderResult>();
            foreach (string language in new[] { "ru", "en" })
            {
                results.Add(WpfVisualHarness.Render(new VisualScenario(
                    VisualLicense.Pro,
                    language,
                    "base-settings",
                    "backup",
                    WidthDip: 1280,
                    HeightDip: 720,
                    Stage: "E8-selected",
                    FileName: $"e8-backup-selected-{language}-1280x720.png",
                    Configure: vm =>
                    {
                        vm.BackupOpenFileDialogOverride = () => path;
                        vm.PickBackupFileCommand.Execute(null);
                    }), ctx =>
                {
                    MainViewModel vm = ctx.Vm;
                    var page = Assert.Single(Descendants<BackupPage>(ctx.Window));
                    Assert.True(vm.Backup.HasSelectedFile);
                    Assert.True(vm.Backup.HasFileInfo);
                    Assert.True(vm.Backup.CanRestore);
                    Assert.Contains("backup.json", vm.Backup.SelectedFileNameText);
                    Assert.Contains("FFBeast PRO", vm.Backup.FileModelText);
                    Assert.Contains("RC.26.1.1", vm.Backup.FileFirmwareText);
                    Assert.DoesNotContain(Descendants<TextBlock>(page), t => t.IsVisible
                        && (t.Text.Contains("Версия формата", StringComparison.OrdinalIgnoreCase)
                            || t.Text.Contains("Format version", StringComparison.OrdinalIgnoreCase)));
                    AssertCardHeightsAndGraphiteButtons(page);
                }));
            }

            Assert.Equal(2, results.Count);
            string? captureDir = Environment.GetEnvironmentVariable("RACINGHUB_E8_CAPTURE_DIR");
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

    [Fact]
    public void RenderE8BackupTab_RuEn_1280x720And1600x900()
    {
        StaTestHost.Run(() =>
        {
            var results = new List<VisualRenderResult>();
            foreach (string language in new[] { "ru", "en" })
            {
                foreach ((int width, int height) in new[] { (1280, 720), (1600, 900) })
                {
                    results.Add(WpfVisualHarness.Render(new VisualScenario(
                        VisualLicense.Pro,
                        language,
                        "base-settings",
                        "backup",
                        WidthDip: width,
                        HeightDip: height,
                        Stage: "E8",
                        FileName: $"e8-backup-{language}-{width}x{height}.png"), ctx =>
                    {
                        MainViewModel vm = ctx.Vm;
                        var page = Assert.Single(Descendants<BackupPage>(ctx.Window));
                        Assert.True(page.IsVisible);
                        Assert.NotNull(page.FindName("CreateBackupCard"));
                        Assert.NotNull(page.FindName("RestoreBackupCard"));
                        var create = Assert.IsType<Button>(page.FindName("CreateBackupButton"));
                        var pick = Assert.IsType<Button>(page.FindName("PickBackupButton"));
                        var restore = Assert.IsType<Button>(page.FindName("RestoreBackupButton"));
                        Assert.True(create.IsEnabled);
                        Assert.True(pick.IsEnabled);
                        Assert.False(restore.IsEnabled);
                        Assert.Equal(vm.Loc["Page_Backup_CreateButton"], create.Content);
                        Assert.Equal(vm.Loc["Page_Backup_RestoreButton"], restore.Content);
                        AssertCardHeightsAndGraphiteButtons(page);

                        var basePage = Assert.Single(Descendants<BaseSettingsPage>(ctx.Window));
                        var backupTab = Assert.IsType<TabButton>(basePage.FindName("BackupTabButton"));
                        Assert.True(backupTab.IsSelected);
                        Assert.Same(basePage.FindResource("FilledTabButtonStyle"), backupTab.Style);
                        Assert.Equal(vm.Loc["Nav_Backup"], backupTab.Content);
                    }));
                }
            }

            Assert.Equal(4, results.Count);
            Assert.All(results, r =>
            {
                Assert.True(File.Exists(r.FilePath), r.FilePath);
                Assert.True(r.FileSizeBytes > 5000, $"render too small: {r.FilePath}");
            });

            string? captureDir = Environment.GetEnvironmentVariable("RACINGHUB_E8_CAPTURE_DIR");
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
