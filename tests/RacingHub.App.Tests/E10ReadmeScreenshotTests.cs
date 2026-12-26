using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using RacingHub.App.Settings;
using RacingHub.App.Tests.VisualVerification;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;

namespace RacingHub.App.Tests;

/// <summary>
/// E10 README screenshot capture for FFBeast Racing Hub 0.5.0. Renders real
/// WPF pages over the fake PRO HID channel and fake Racing Pedals transport
/// with isolated temporary paths; the real %LOCALAPPDATA%\RacingHub profile is
/// never used. Images are copied to RACINGHUB_E10_SCREENSHOTS_DIR only when
/// explicitly requested by the operator.
/// </summary>
[Collection("WpfSta")]
public sealed class E10ReadmeScreenshotTests
{
    private static readonly TimeSpan TelemetryOriginOffset = TimeSpan.Zero;
    private static readonly DateTimeOffset TelemetryOrigin = new(2026, 12, 26, 12, 0, 0, TelemetryOriginOffset);

    private static DevicePreset Preset(
        Guid id,
        string name,
        long motionRange,
        long totalEffect,
        long dynamicDampening,
        long powerLimit)
        => DevicePreset.Create(id, name,
        [
            new(FieldId.MotionRange, motionRange),
            new(FieldId.TotalEffectStrength, totalEffect),
            new(FieldId.IntegratedSpringStrength, 0),
            new(FieldId.StaticDampeningStrength, 2),
            new(FieldId.DynamicDampeningStrength, dynamicDampening),
            new(FieldId.SoftStopRange, 10),
            new(FieldId.SoftStopStrength, 100),
            new(FieldId.SoftStopDampeningStrength, 0),
            new(FieldId.DirectXSpringStrength, 0),
            new(FieldId.DirectXConstantStrength, 100),
            new(FieldId.DirectXPeriodicStrength, 30),
            new(FieldId.DirectXConstantDirection, -1),
            new(FieldId.PowerLimit, powerLimit),
        ]);

    private sealed record DemoData(
        DevicePreset Lmgt3,
        DevicePreset Hypercar,
        DevicePreset Mx5,
        string EnExe,
        string Am2Exe,
        string IrExe);

    private static DemoData CreateDemoData(string tempDir)
    {
        // Deterministic demonstration presets. LMGT3 equals the fake PRO seed
        // (540 / 100 / 2 / 12 / 10 / 100 / 30 / -1 / 50) so it is shown active.
        var lmgt3 = Preset(Guid.NewGuid(), "LMGT3", 540, 100, 12, 50);
        var hypercar = Preset(Guid.NewGuid(), "Hypercar", 720, 90, 20, 80);
        var mx5 = Preset(Guid.NewGuid(), "MX-5 Cup", 900, 65, 8, 40);

        // One deterministic, pre-verified icon-bearing fixture is copied to all
        // demo EXE paths. Do not depend on optional system apps (mspaint/Paint,
        // Windows Store aliases, etc.) whose icon resources differ by image.
        string fixture = CreateVerifiedIconFixture(tempDir);
        string enExe = Path.Combine(tempDir, "LeMansUltimate.exe");
        string am2Exe = Path.Combine(tempDir, "AMS2.exe");
        string irExe = Path.Combine(tempDir, "iRacingUI.exe");
        File.Copy(fixture, enExe, overwrite: true);
        File.Copy(fixture, am2Exe, overwrite: true);
        File.Copy(fixture, irExe, overwrite: true);

        return new DemoData(lmgt3, hypercar, mx5, enExe, am2Exe, irExe);
    }

    private static string CreateVerifiedIconFixture(string tempDir)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string notepad = Path.Combine(windows, "notepad.exe");
        if (!File.Exists(notepad))
        {
            throw new InvalidOperationException("notepad.exe not found for deterministic icon fixture: " + notepad);
        }

        string fixture = Path.Combine(tempDir, "icon-fixture.exe");
        File.Copy(notepad, fixture, overwrite: true);

        using var service = new GameIconService(action => action());
        using var completed = new ManualResetEventSlim(false);
        ImageSource? extracted = null;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        service.RequestIcon(fixture, icon =>
        {
            extracted = icon;
            completed.Set();
        });

        const int fixtureTimeoutMs = 10000;
        bool finished = completed.Wait(fixtureTimeoutMs);
        stopwatch.Stop();
        Assert.True(finished,
            $"Deterministic icon fixture extraction timed out after {stopwatch.ElapsedMilliseconds} ms " +
            $"(limit {fixtureTimeoutMs} ms): {fixture}");
        Assert.NotNull(extracted);
        Console.WriteLine(
            $"[E10] Deterministic icon fixture verified: {fixture} " +
            $"({new FileInfo(fixture).Length} bytes, extraction {stopwatch.ElapsedMilliseconds} ms)");
        return fixture;
    }

    private static string DescribeGameIcons(IEnumerable<GameListItemViewModel> items)
    {
        var lines = new List<string> { "Game icon diagnostics:" };
        foreach (GameListItemViewModel item in items)
        {
            bool exists = false;
            long length = 0;
            try
            {
                var info = new FileInfo(item.ExecutablePath);
                exists = info.Exists;
                if (exists)
                {
                    length = info.Length;
                }
            }
            catch (Exception ex)
            {
                lines.Add($"  {item.Name}: file probe failed ({ex.GetType().Name}: {ex.Message})");
            }

            lines.Add(
                $"  {item.Name}: HasIcon={item.HasIcon}, Icon={(item.Icon is null ? "null" : item.Icon.GetType().Name)}, " +
                $"Exists={exists}, Length={length}, Path={item.ExecutablePath}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static AppSettings CreateGamesSettings(DemoData data) => new()
    {
        Language = "en",
        AutoApplyProfiles = true,
        Games =
        [
            new GameEntry
            {
                Id = Guid.NewGuid(),
                Name = "Le Mans Ultimate",
                ExecutablePath = data.EnExe,
                PresetId = data.Lmgt3.Id,
                PowerLimitConsentPresetId = data.Lmgt3.Id,
                PowerLimitConsentValue = 50,
            },
            new GameEntry
            {
                Id = Guid.NewGuid(),
                Name = "Automobilista 2",
                ExecutablePath = data.Am2Exe,
                PresetId = data.Hypercar.Id,
            },
            new GameEntry
            {
                Id = Guid.NewGuid(),
                Name = "iRacing",
                ExecutablePath = data.IrExe,
                PresetId = data.Mx5.Id,
            },
        ],
    };

    private static AppSettings CreateSettingsPageSettings() => new()
    {
        Language = "en",
        StartWithWindows = true,
        StartInTray = false,
        MinimizeToTray = true,
        CloseToTray = true,
        WheelCenterKeyboardHotkey = "Ctrl+Alt+K",
        WheelCenterControllerDeviceId = "device-demo",
        WheelCenterControllerButton = 5,
    };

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

    private static void PumpUntil(
        Func<bool> condition,
        string what,
        Func<string>? diagnostics = null,
        int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException(ComposeTimeoutMessage(what, diagnostics));
            }
            PumpMs(25);
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException(ComposeTimeoutMessage(what, diagnostics));
            }
        }
    }

    private static string ComposeTimeoutMessage(string what, Func<string>? diagnostics)
    {
        if (diagnostics is null)
        {
            return what;
        }

        try
        {
            return what + Environment.NewLine + diagnostics();
        }
        catch (Exception ex)
        {
            return what + Environment.NewLine + $"Diagnostics failed: {ex.GetType().Name}: {ex.Message}";
        }
    }

    private static void FeedFullMainPageTelemetry(VisualRenderContext ctx)
    {
        // Continue the harness's deterministic history up to a full 20-second
        // non-uniform FFB window and finish at 45 degrees (540 deg range:
        // 1667 * 540 / 20000 = 45.009 -> "45 deg") and 35% torque.
        Guid generation = ctx.Session.CurrentGeneration;
        var firmware = new FirmwareVersion(1, 26, 1, 1);
        int index = 0;
        for (double t = 2.44; t <= 20.0; t += 0.02, index++)
        {
            short torque = (short)(2200 + Math.Sin(t * 1.7) * 1200 + Math.Cos(t * 0.45) * 520);
            short position = (short)(1650 + Math.Sin(t * 0.65) * 280);
            ctx.Vm.ApplyTelemetry(
                new DeviceState
                {
                    FirmwareVersion = firmware,
                    IsRegistered = true,
                    PositionRaw = position,
                    TorqueRaw = torque,
                },
                TelemetryOrigin.AddSeconds(t),
                generation);
        }

        ctx.Vm.ApplyTelemetry(
            new DeviceState
            {
                FirmwareVersion = firmware,
                IsRegistered = true,
                PositionRaw = 1667,
                TorqueRaw = 3500,
            },
            TelemetryOrigin.AddSeconds(20.02),
            generation);
        ctx.Vm.RefreshLiveValues();
        PumpMs(250);
        ctx.Window.UpdateLayout();
    }

    private static DeviceBackup CreateDemoBackup()
        => new()
        {
            FormatVersion = DeviceBackup.CurrentFormatVersion,
            CreatedAtUtc = new DateTimeOffset(2026, 12, 26, 12, 30, 0, TimeSpan.Zero),
            DeviceModel = DeviceBackup.ModelPro,
            FirmwareVersion = "1/26.1.1",
            Values =
            [
                new DeviceBackupValue(FieldId.MotionRange, 0, 720),
                new DeviceBackupValue(FieldId.TotalEffectStrength, 0, 100),
                new DeviceBackupValue(FieldId.DynamicDampeningStrength, 0, 20),
                new DeviceBackupValue(FieldId.PowerLimit, 0, 80),
            ],
        };

    [Fact]
    public void RenderReadmeSet_0_5_0_English_1600x900_FromIsolatedDemoData()
    {
        StaTestHost.Run(() =>
        {
            string tempDir = TestIsolation.CreateTempDirectory("RacingHub-E10-readme-shots");
            DemoData data = CreateDemoData(tempDir);
            string backupPath = Path.Combine(tempDir, "FFBeast-PRO-backup-2026-12-26.json");
            Assert.True(CreateDemoBackup().TrySaveAtomic(backupPath, out string? backupError), backupError);

            try
            {
                var results = new Dictionary<string, VisualRenderResult>(StringComparer.OrdinalIgnoreCase);

                VisualRenderResult Render(
                    string fileName,
                    string page,
                    string? baseTab = null,
                    string? profilesTab = null,
                    AppSettings? settings = null,
                    Action<MainViewModel>? configure = null,
                    Action<VisualRenderContext>? inspect = null,
                    bool withPedals = false,
                    int? pedalBrake = null,
                    int? pedalGas = null)
                {
                    var harnessScenario = new VisualScenario(
                        VisualLicense.Pro,
                        "en",
                        page,
                        baseTab,
                        WidthDip: 1600,
                        HeightDip: 900,
                        Stage: "E10-readme",
                        FileName: fileName,
                        Configure: configure,
                        ProfilesTab: profilesTab,
                        InitialSettings: settings,
                        WithPedals: withPedals,
                        PedalBrakePercent: pedalBrake,
                        PedalGasPercent: pedalGas);
                    VisualRenderResult result = WpfVisualHarness.Render(harnessScenario, ctx =>
                    {
                        if (page == "main")
                        {
                            FeedFullMainPageTelemetry(ctx);
                            Assert.Equal("45°", ctx.Vm.AngleText);
                        }
                        inspect?.Invoke(ctx);
                    });
                    Assert.Equal(1600, result.PixelWidth);
                    Assert.Equal(900, result.PixelHeight);
                    Assert.True(result.FileSizeBytes > 5000, $"render too small: {result.FilePath}");
                    results[fileName] = result;
                    return result;
                }

                // 1. Main page: live wheel (45 deg), full 20 s FFB graph, quick presets.
                Render(
                    "main.png",
                    "main",
                    settings: CreateGamesSettings(data),
                    configure: vm =>
                    {
                        vm.Presets.ReplacePresets([data.Lmgt3, data.Hypercar, data.Mx5], selectId: null);
                    },
                    inspect: ctx =>
                    {
                        Assert.True(ctx.Vm.IsDeviceConnected);
                        Assert.NotNull(ctx.Vm.QuickSelectedPreset);
                        Assert.Equal(data.Lmgt3.Id, ctx.Vm.QuickSelectedPreset!.Id);
                    });

                // 2. Base Settings -> FFB Effects.
                Render("effects.png", "base-settings", baseTab: "effects");

                // 3. Profiles -> Presets: Hypercar selected for comparison, LMGT3 active.
                Render(
                    "presets.png",
                    "profiles",
                    profilesTab: "presets",
                    settings: CreateGamesSettings(data),
                    configure: vm =>
                    {
                        vm.Presets.ReplacePresets([data.Lmgt3, data.Hypercar, data.Mx5], data.Hypercar.Id);
                    },
                    inspect: ctx =>
                    {
                        Assert.Contains(ctx.Vm.Presets.Items, i => i.IsActive && i.Name == "LMGT3");
                        Assert.Equal("Hypercar", ctx.Vm.Presets.SelectedItem?.Name);
                        Assert.Contains(ctx.Vm.Presets.Rows, r => r.IsDiffering);
                    });

                // 4. Profiles -> Games: local EXE icons, inline bindings and consent.
                Render(
                    "games.png",
                    "profiles",
                    profilesTab: "games",
                    settings: CreateGamesSettings(data),
                    configure: vm =>
                    {
                        vm.Presets.ReplacePresets([data.Lmgt3, data.Hypercar, data.Mx5], data.Hypercar.Id);
                    },
                    inspect: ctx =>
                    {
                        PumpUntil(
                            () => ctx.Vm.Games.Items.Count == 3 && ctx.Vm.Games.Items.All(i => i.HasIcon),
                            "all demo game icons should be extracted from temporary dummy EXE files",
                            () => DescribeGameIcons(ctx.Vm.Games.Items));
                        PumpMs(150);
                        ctx.Window.UpdateLayout();
                    });

                // 5. Base Settings -> Backup & Restore with a selected demo backup file.
                Render(
                    "backup.png",
                    "base-settings",
                    baseTab: "backup",
                    configure: vm =>
                    {
                        vm.BackupOpenFileDialogOverride = () => backupPath;
                        vm.PickBackupFileCommand.Execute(null);
                    },
                    inspect: ctx =>
                    {
                        Assert.True(ctx.Vm.Backup.HasSelectedFile);
                        Assert.True(ctx.Vm.Backup.HasFileInfo);
                        Assert.True(ctx.Vm.Backup.CanRestore);
                    });

                // 6. Settings page (no games): language, startup/tray, centering.
                Render(
                    "settings.png",
                    "settings",
                    settings: CreateSettingsPageSettings(),
                    configure: vm => vm.Settings.SetWheelCenterControllerDeviceName("device-demo", "Fanatec Button Box"),
                    inspect: ctx =>
                    {
                        Assert.Equal("Ctrl+Alt+K", ctx.Vm.Settings.WheelCenterKeyboardHotkey);
                        Assert.Equal(6, ctx.Vm.Settings.WheelCenterControllerButtonDisplay ?? 0);
                        Assert.Contains("Fanatec Button Box", ctx.Vm.Settings.WheelCenterControllerNameSuffix);
                    });

                // 7. Racing Pedals: configured live readings 56% brake / 25% gas.
                Render(
                    "pedals.png",
                    "pedals",
                    withPedals: true,
                    pedalBrake: 56,
                    pedalGas: 25,
                    inspect: ctx =>
                    {
                        Assert.Equal("56", ctx.Vm.Pedals.Brake.AxisPercentText.Replace("%", string.Empty).Trim());
                        Assert.Equal("25", ctx.Vm.Pedals.Gas.AxisPercentText.Replace("%", string.Empty).Trim());
                    });

                Assert.Equal(7, results.Count);
                string? captureDir = Environment.GetEnvironmentVariable("RACINGHUB_E10_SCREENSHOTS_DIR");
                if (!string.IsNullOrWhiteSpace(captureDir))
                {
                    Directory.CreateDirectory(captureDir);
                    foreach ((string fileName, VisualRenderResult result) in results)
                    {
                        File.Copy(result.FilePath, Path.Combine(captureDir, fileName), overwrite: true);
                    }
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        });
    }
}
