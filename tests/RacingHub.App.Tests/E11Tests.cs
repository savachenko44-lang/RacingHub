using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;
using RacingPedals.Core;

namespace RacingHub.App.Tests;

/// <summary>
/// E11 stage 2/4/6: adaptive-token clamps at and beyond the control sizes,
/// placement edge cases (negative virtual origin, overlap boundary, DIP work
/// area smaller than the minimum window), corrupt-settings fallback and
/// repeated fake-session connect/dispose cycles. No hardware is touched.
/// </summary>
public sealed class E11GeometryTests
{
    private static MainViewModel CreateVm()
    {
        var settings = new AppSettings { Language = "ru", SelectedPage = "main" };
        return TestVms.Create(
            new LocalizationService("ru"), "main",
            _ => settings.SelectedPage = _,
            lang => settings.Language = lang);
    }

    [Fact]
    public void Tokens_ClampBelowAndAboveControlPoints()
    {
        MainViewModel vm = CreateVm();

        vm.WindowWidth = 800;
        vm.WindowHeight = 400;
        Assert.Equal(240, vm.MenuWidth);
        Assert.Equal(260, vm.WheelDiameter);
        Assert.Equal(138, vm.GraphPanelHeight);

        vm.WindowWidth = 4000;
        vm.WindowHeight = 3000;
        Assert.Equal(260, vm.MenuWidth);
        Assert.Equal(354, vm.WheelDiameter);
        Assert.Equal(216, vm.GraphPanelHeight);
    }

    [Fact]
    public void Tokens_IntermediateSizeInterpolates()
    {
        MainViewModel vm = CreateVm();
        vm.WindowWidth = 1600;
        vm.WindowHeight = 900;

        // WidthFactor = (1600-1280)/640 = 0.5 (exact at 1/32 quantization);
        // HeightFactor raw (900-720)/312 * 32 = 18.46 quantizes to 18/32 = 9/16,
        // so GraphPanelHeight = 138 + 78 * 9/16 = 181.875 (endpoints 138/216 unchanged).
        Assert.Equal(250, vm.MenuWidth);
        Assert.Equal(181.875, vm.GraphPanelHeight);
    }

    [Fact]
    public void Placement_NegativeVirtualOrigin_UsableAndClampedInside()
    {
        var settings = new AppSettings
        {
            HasWindowPlacement = true,
            WindowLeft = -1800, WindowTop = 100, WindowWidth = 1280, WindowHeight = 720,
            WindowMaximized = false,
        };
        Assert.True(AppSettingsStore.IsPlacementUsable(settings, -1920, 0, 3840, 1080));

        var clamped = AppSettingsStore.ClampPlacement(
            left: -5000, top: -50, width: 800, height: 600,
            areaLeft: -1920, areaTop: 0, areaWidth: 3840, areaHeight: 1080,
            minWidth: 1280, minHeight: 720);
        Assert.Equal(-1920, clamped.Left);
        Assert.Equal(0, clamped.Top);
        Assert.Equal(1280, clamped.Width);
        Assert.Equal(720, clamped.Height);
    }

    [Fact]
    public void Placement_OverlapBoundary_IsExactly120x80()
    {
        AppSettings At(double left, double top) => new()
        {
            HasWindowPlacement = true,
            WindowLeft = left, WindowTop = top, WindowWidth = 1280, WindowHeight = 720,
        };

        // Overlap 120x80 is usable; one DIP less on either axis is not.
        Assert.True(AppSettingsStore.IsPlacementUsable(At(1800, 1000), 0, 0, 1920, 1080));
        Assert.False(AppSettingsStore.IsPlacementUsable(At(1801, 1000), 0, 0, 1920, 1080));
        Assert.False(AppSettingsStore.IsPlacementUsable(At(1800, 1001), 0, 0, 1920, 1080));
    }

    [Fact]
    public void Placement_DipAreaSmallerThanMinimum_KeepsRequestedSizeAndFirstLaunchFitsArea()
    {
        // 200% scale on a 1920x1080 panel leaves ~960x516 DIP of work area:
        // below the 1280x720 minimum, so clamp keeps the requested size
        // (documented limitation of the resolution x scale combination).
        var clamped = AppSettingsStore.ClampPlacement(
            left: 0, top: 0, width: 1280, height: 720,
            areaLeft: 0, areaTop: 0, areaWidth: 960, areaHeight: 516,
            minWidth: 1280, minHeight: 720);
        Assert.Equal((0.0, 0.0, 1280.0, 720.0), clamped);

        var first = AppSettingsStore.ComputeFirstLaunchPlacement(0, 0, 960, 516);
        Assert.Equal((0.0, 0.0, 960.0, 516.0), first);
    }

    [Fact]
    public void Settings_CorruptOrMissingFile_FallsBackToDefaults()
    {
        string missing = Path.Combine(Path.GetTempPath(), "racinghub-e11-missing-" + Guid.NewGuid().ToString("N") + ".json");
        Assert.Equal("ru", AppSettingsStore.LoadWithRecovery(missing).Settings.Language);

        string corrupt = Path.Combine(Path.GetTempPath(), "racinghub-e11-corrupt-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(corrupt, "{ not json ");
            AppSettingsLoadResult result = AppSettingsStore.LoadWithRecovery(corrupt);
            Assert.Equal(AppSettingsLoadStatus.Corrupt, result.Status);
            Assert.False(string.IsNullOrEmpty(result.CorruptPath));
            Assert.True(File.Exists(result.CorruptPath!));
            Assert.True(File.Exists(corrupt));
            Assert.Equal("ru", result.Settings.Language);
        }
        finally
        {
            if (File.Exists(corrupt))
            {
                File.Delete(corrupt);
            }
        }
    }

    [Fact]
    public void LoadWithRecovery_CorruptWithValidBackup_RestoresBackupAndQuarantinesMain()
    {
        string path = Path.Combine(Path.GetTempPath(), "racinghub-e11-backup-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            const string corrupt = "{ not json ";
            File.WriteAllText(path, corrupt);
            File.WriteAllText(path + ".bak", "{\"schemaVersion\":1,\"Language\":\"en\",\"SelectedPage\":\"diagnostics\"}");

            AppSettingsLoadResult result = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Corrupt, result.Status);
            Assert.True(result.HasValidBackup);
            Assert.False(result.BlocksWrites);
            Assert.Equal("en", result.Settings.Language);
            Assert.Equal("diagnostics", result.Settings.SelectedPage);
            Assert.False(string.IsNullOrEmpty(result.CorruptPath));
            Assert.True(File.Exists(result.CorruptPath!));
            // The damaged main is preserved, not rewritten; the backup is intact.
            Assert.Equal(corrupt, File.ReadAllText(path));
            Assert.True(File.Exists(path + ".bak"));

            Assert.True(AppSettingsStore.RestoreBackup(path + ".bak", path, out string? restoreError), restoreError);
            AppSettingsLoadResult restored = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, restored.Status);
            Assert.Equal("en", restored.Settings.Language);
        }
        finally
        {
            foreach (string file in new[] { path, path + ".bak" })
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }
    }

    [Fact]
    public void TrySave_BacksUpPreviousVersion_AndRefusesInvalidOrUnsupportedMain()
    {
        string path = Path.Combine(Path.GetTempPath(), "racinghub-e11-save-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            AppSettings first = new() { Language = "ru", SelectedPage = "main" };
            Assert.True(AppSettingsStore.TrySave(first, path, out string? firstError, out _), firstError);
            Assert.False(File.Exists(path + ".bak"));

            AppSettings second = new() { Language = "en", SelectedPage = "diagnostics" };
            Assert.True(AppSettingsStore.TrySave(second, path, out string? secondError, out _), secondError);

            AppSettingsLoadResult current = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, current.Status);
            Assert.Equal("diagnostics", current.Settings.SelectedPage);
            Assert.True(File.Exists(path + ".bak"));
            Assert.Contains("\"main\"", File.ReadAllText(path + ".bak"));

            // A corrupt main is never overwritten by an ordinary save.
            const string corrupt = "{ not json ";
            File.WriteAllText(path, corrupt);
            Assert.False(AppSettingsStore.TrySave(new AppSettings { Language = "en" }, path, out string? error, out _));
            Assert.Equal("main-invalid", error);
            Assert.Equal(corrupt, File.ReadAllText(path));

            // An unsupported schema is refused without touching the file.
            const string unsupported = "{\"schemaVersion\":2}";
            File.WriteAllText(path, unsupported);
            Assert.False(AppSettingsStore.TrySave(new AppSettings { Language = "en" }, path, out error, out _));
            Assert.Equal("main-unsupported", error);
            Assert.Equal(unsupported, File.ReadAllText(path));
        }
        finally
        {
            foreach (string file in new[] { path, path + ".bak" })
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }
    }

    [Fact]
    public void LoadWithRecovery_DoesNotRewriteFile_AndSavePreservesUnknownFields()
    {
        string path = Path.Combine(Path.GetTempPath(), "racinghub-e11-unknown-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            // 0.3.0-shaped file (no schemaVersion) plus unknown future fields.
            const string json = "{\"Language\":\"en\",\"SelectedPage\":\"main\",\"MotorMaxTorqueNm\":20," +
                                "\"CustomFuture\":{\"x\":1},\"FutureFlag\":true}";
            File.WriteAllText(path, json);
            byte[] before = File.ReadAllBytes(path);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.Equal("en", loaded.Settings.Language);
            Assert.Equal(20, loaded.Settings.MotorMaxTorqueNm);
            // Loading never rewrites the file (no silent migration write).
            Assert.Equal(before, File.ReadAllBytes(path));

            Assert.True(AppSettingsStore.TrySave(loaded.Settings, path, out string? saveError, out _), saveError);

            AppSettingsLoadResult reloaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, reloaded.Status);
            Assert.NotNull(reloaded.Settings.ExtensionData);
            Assert.Equal(1, reloaded.Settings.ExtensionData!["CustomFuture"].GetProperty("x").GetInt32());
            Assert.True(reloaded.Settings.ExtensionData["FutureFlag"].GetBoolean());
            // The previous version (with unknown fields) was kept as the backup.
            Assert.Contains("CustomFuture", File.ReadAllText(path + ".bak"));
        }
        finally
        {
            foreach (string file in new[] { path, path + ".bak" })
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }
    }

    private static void AssertE15Defaults(AppSettings settings)
    {
        Assert.False(settings.HasCompletedFirstRun);
        Assert.False(settings.StartWithWindows);
        Assert.False(settings.StartInTray);
        Assert.False(settings.MinimizeToTray);
        Assert.False(settings.CloseToTray);
    }

    private static void AssertNoE15ExtensionDuplicates(AppSettings settings)
    {
        foreach (string name in new[]
                 {
                     "HasCompletedFirstRun", "StartWithWindows", "StartInTray", "MinimizeToTray", "CloseToTray",
                 })
        {
            Assert.False(settings.ExtensionData?.ContainsKey(name) ?? false, name);
        }
    }

    [Theory]
    [InlineData("{\"Language\":\"en\",\"SelectedPage\":\"main\",\"MotorMaxTorqueNm\":20}")] // 0.3.0: no schemaVersion
    [InlineData("{\"schemaVersion\":1,\"Language\":\"en\",\"SelectedPage\":\"main\",\"MotorMaxTorqueNm\":20}")] // E13
    public void Settings_E15Fields_MissingInLegacyFiles_DefaultFalse(string json)
    {
        string path = Path.Combine(Path.GetTempPath(), "racinghub-e15-legacy-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, json);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.Equal(1, loaded.Settings.SchemaVersion);
            AssertE15Defaults(loaded.Settings);
            AssertNoE15ExtensionDuplicates(loaded.Settings);

            Assert.True(AppSettingsStore.TrySave(loaded.Settings, path, out string? saveError, out _), saveError);
            Assert.Contains("\"HasCompletedFirstRun\": false", File.ReadAllText(path));

            AppSettingsLoadResult reloaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, reloaded.Status);
            AssertE15Defaults(reloaded.Settings);
            AssertNoE15ExtensionDuplicates(reloaded.Settings);
        }
        finally
        {
            foreach (string file in new[] { path, path + ".bak" })
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }
    }

    [Fact]
    public void Settings_E15Fields_Roundtrip_AndNotDuplicatedInExtensionData()
    {
        string path = Path.Combine(Path.GetTempPath(), "racinghub-e15-roundtrip-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            const string json = "{\"schemaVersion\":1,\"Language\":\"ru\",\"SelectedPage\":\"main\"," +
                                "\"HasCompletedFirstRun\":true,\"StartWithWindows\":true,\"StartInTray\":false," +
                                "\"MinimizeToTray\":true,\"CloseToTray\":false,\"CustomFuture\":1}";
            File.WriteAllText(path, json);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.True(loaded.Settings.HasCompletedFirstRun);
            Assert.True(loaded.Settings.StartWithWindows);
            Assert.False(loaded.Settings.StartInTray);
            Assert.True(loaded.Settings.MinimizeToTray);
            Assert.False(loaded.Settings.CloseToTray);
            AssertNoE15ExtensionDuplicates(loaded.Settings);

            Assert.True(AppSettingsStore.TrySave(loaded.Settings, path, out string? saveError, out _), saveError);

            AppSettingsLoadResult reloaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, reloaded.Status);
            Assert.True(reloaded.Settings.HasCompletedFirstRun);
            Assert.True(reloaded.Settings.StartWithWindows);
            Assert.False(reloaded.Settings.StartInTray);
            Assert.True(reloaded.Settings.MinimizeToTray);
            Assert.False(reloaded.Settings.CloseToTray);
            AssertNoE15ExtensionDuplicates(reloaded.Settings);
            Assert.NotNull(reloaded.Settings.ExtensionData);
            Assert.Equal(1, reloaded.Settings.ExtensionData!["CustomFuture"].GetInt32());
        }
        finally
        {
            foreach (string file in new[] { path, path + ".bak" })
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }
    }

    [Fact]
    public void Settings_E15Fields_InvalidType_DefaultFalseWithWarning()
    {
        string path = Path.Combine(Path.GetTempPath(), "racinghub-e15-invalid-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            const string json = "{\"schemaVersion\":1,\"Language\":\"ru\",\"SelectedPage\":\"main\"," +
                                "\"HasCompletedFirstRun\":1,\"StartWithWindows\":\"yes\",\"StartInTray\":true}";
            File.WriteAllText(path, json);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.False(loaded.Settings.HasCompletedFirstRun);
            Assert.False(loaded.Settings.StartWithWindows);
            Assert.True(loaded.Settings.StartInTray);
            Assert.Contains(loaded.Warnings, w => w.Contains("HasCompletedFirstRun"));
            Assert.Contains(loaded.Warnings, w => w.Contains("StartWithWindows"));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Theory]
    [InlineData(AppSettingsLoadStatus.Missing, false, true)]
    [InlineData(AppSettingsLoadStatus.Missing, true, false)]
    [InlineData(AppSettingsLoadStatus.Ok, false, false)]
    [InlineData(AppSettingsLoadStatus.Corrupt, false, false)]
    [InlineData(AppSettingsLoadStatus.UnsupportedSchema, false, false)]
    [InlineData(AppSettingsLoadStatus.ReadError, false, false)]
    public void FirstRun_NeedsWelcome_OnlyForMissingUncompletedProfile(
        AppSettingsLoadStatus status, bool hasCompletedFirstRun, bool expected)
    {
        // E15.3: only a clean install (no settings file, flag never
        // persisted) shows the welcome; updates, .bak restores and
        // corrupt/unsupported recoveries never do.
        Assert.Equal(expected, FirstRunPolicy.NeedsWelcome(status, hasCompletedFirstRun));
    }

    [Theory]
    [InlineData("ru", "ru")]
    [InlineData("ru-RU", "ru")]
    [InlineData("RU-ru", "ru")]
    [InlineData("en-US", "en")]
    [InlineData("de-DE", "en")]
    [InlineData("fr-FR", "en")]
    [InlineData("", "en")]
    [InlineData(null, "en")]
    public void FirstRun_SelectInitialLanguage_RussianOnlyMapsToRu(string? cultureName, string expected)
    {
        Assert.Equal(expected, LocalizationService.SelectInitialLanguage(cultureName));
    }

    [Fact]
    public void Autostart_BuildRunValue_QuotesPathWithSpaces()
    {
        const string path = @"C:\My Apps\Racing Hub\RacingHub.exe";

        Assert.Equal("\"" + path + "\"", AutostartRegistration.BuildRunValue(path));
        Assert.Equal("RacingHub", AutostartRegistration.ValueName);
    }

    [Fact]
    public void Autostart_TryRegister_EmptyPath_FailsWithoutTouchingRegistry()
    {
        // Guard path only: real registry writes are covered by manual
        // acceptance, never by automated tests on the developer machine.
        Assert.False(AutostartRegistration.TryRegister(null, out string? error));
        Assert.Equal("autostart-path-empty", error);
        Assert.False(AutostartRegistration.TryRegister("  ", out error));
        Assert.Equal("autostart-path-empty", error);
        // B-4: a dotnet-host process path must never reach the registry.
        Assert.False(AutostartRegistration.TryRegister(@"C:\dotnet\dotnet.exe", out error));
        Assert.Equal("autostart-path-invalid", error);
    }

    [Fact]
    public void LoadWithRecovery_SchemaVersionBeyondInt32_IsUnsupportedAndUntouched()
    {
        string path = Path.Combine(Path.GetTempPath(), "racinghub-e11-hugeschema-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            const string json = "{\"schemaVersion\":9999999999}";
            File.WriteAllText(path, json);

            AppSettingsLoadResult result = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.UnsupportedSchema, result.Status);
            Assert.True(result.BlocksWrites);
            Assert.Equal(json, File.ReadAllText(path));

            Assert.False(AppSettingsStore.TrySave(new AppSettings(), path, out string? error, out _));
            Assert.Equal("main-unsupported", error);
            Assert.Equal(json, File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void HasActiveOperation_PresetFlagEdges_LockoutAndDisconnectedDoNotBlock()
    {
        MainViewModel vm = CreateVm(); // no session: controller disconnected
        int events = 0;
        vm.ActiveOperationChanged += (_, _) => events++;
        Assert.False(vm.HasActiveOperation);

        // The preset-library operation blocks close even while disconnected,
        // and its setter reports both edges (audit B P1-1).
        SetCloseFlag(vm, "_presetOperationInProgress", true);
        Assert.True(vm.HasActiveOperation);
        Assert.Equal(1, events);
        SetCloseFlag(vm, "_presetOperationInProgress", false);
        Assert.False(vm.HasActiveOperation);
        Assert.Equal(2, events);

        // Transient hardware flags require a live connection; a latched
        // write lockout alone never blocks close.
        SetCloseFlag(vm, "_dfuInProgress", true);
        Assert.False(vm.HasActiveOperation);
        SetCloseFlag(vm, "_dfuInProgress", false);
        SetCloseFlag(vm, "_writeLockoutLatched", true);
        Assert.False(vm.HasActiveOperation);
    }

    private static void SetCloseFlag(MainViewModel vm, string name, bool value)
    {
        var property = typeof(MainViewModel).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic);
        if (property is not null)
        {
            property.SetValue(vm, value);
            return;
        }

        typeof(MainViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, value);
    }

    [Fact]
    public void TelemetryBurst_5000Samples_PruneToGraphWindow()
    {
        MainViewModel vm = CreateVm();
        var state = new DeviceState
        {
            FirmwareVersion = new FirmwareVersion(1, 26, 1, 1),
            IsRegistered = true,
            PositionRaw = 0,
            TorqueRaw = 1000,
        };
        var t0 = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        Guid gen = Guid.NewGuid();
        for (int i = 0; i < 5000; i++)
        {
            vm.ApplyTelemetry(state, t0.AddMilliseconds(2 * i), gen);
        }

        vm.RefreshLiveValues();
        Assert.Equal(5000, vm.GraphSamples!.Count);

        vm.ApplyTelemetry(state, t0.AddSeconds(31), gen);
        vm.RefreshLiveValues();
        Assert.Single(vm.GraphSamples!);
    }

    [Fact]
    public void SessionCycles_FakeConnectDispose_StableSnapshots()
    {
        for (int i = 0; i < 25; i++)
        {
            var channel = new FakeHidChannel(registered: i % 2 == 0);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            Assert.True(session.Connect(), session.LastConnectError);
            Assert.NotNull(session.Snapshot);
            Assert.Equal(i % 2 == 0, session.Snapshot!.IsRegistered);
        }
    }
}

/// <summary>
/// E11 stage 2/5: full-page render matrix (RU/EN at 1280x720 and 1600x900)
/// saved under %TEMP%\RacingHubVerification-E11 for visual review, High
/// Contrast dictionary parity/rendering, and keyboard reachability of the
/// pedal curve editor (its OnKeyDown needs a focusable element).
/// </summary>
[Collection("WpfSta")]
public sealed class E11StaTests
{
    private static void PumpMs(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(ms),
        };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (object? child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dep)
            {
                if (dep is T typed)
                {
                    yield return typed;
                }

                foreach (T nested in Descendants<T>(dep))
                {
                    yield return nested;
                }
            }
        }
    }

    private static void RenderToPng(Window window, int w, int h, string path)
    {
        window.UpdateLayout();
        var target = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        target.Render(window);
        using var stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        encoder.Save(stream);
        Assert.True(new FileInfo(path).Length > 5000, $"render too small: {path}");
    }

    [Fact]
    public void ColorsHc_HasExactlySameKeysAsDarkColors()
    {
        StaTestHost.Run(() =>
        {
            _ = StaTestHost.EnsureApplication();
            var dark = Application.Current!.Resources.MergedDictionaries[0];
            var hc = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/RacingHub;component/Resources/ColorsHC.xaml", UriKind.Absolute),
            };

            string[] KeySet(ResourceDictionary dict) =>
                dict.Keys.Cast<object>().Select(k => k.ToString()!).Order().ToArray();

            Assert.Equal(KeySet(dark), KeySet(hc));
            Assert.All(hc.Keys.Cast<object>(), key => Assert.IsAssignableFrom<Brush>(hc[key]));
        });
    }

    [Fact]
    public void PedalCurveEditor_IsKeyboardFocusable_AndArrowKeyCommits()
    {
        StaTestHost.Run(() =>
        {
            int[] points = PedalProtocol.LinearPoints();
            var editor = new PedalCurveEditor
            {
                Width = 436,
                Height = 238,
                Points = points,
                CurveMode = PedalProtocol.UserCurve,
                CanEdit = true,
            };
            var window = new Window { Content = editor, Width = 460, Height = 270 };
            try
            {
                window.Show();
                PumpMs(200);
                window.UpdateLayout();

                Assert.True(editor.Focusable, "curve editor must be keyboard-focusable");
                Assert.True(editor.Focus());
                Assert.True(editor.IsKeyboardFocused);

                FieldInfo? field = typeof(PedalCurveEditor).GetField(
                    "_selectedIndex", BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.NotNull(field);
                field!.SetValue(editor, 4);

                (int Index, int Value)? committed = null;
                editor.PointCommitRequested = (index, value) =>
                {
                    committed = (index, value);
                    return true;
                };

                var key = new KeyEventArgs(
                    Keyboard.PrimaryDevice, PresentationSource.FromVisual(editor), 0, Key.Up)
                {
                    RoutedEvent = UIElement.KeyDownEvent,
                    Source = editor,
                };
                editor.RaiseEvent(key);

                Assert.Equal((4, points[4] + 1), committed);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void PedalCurveEditor_HasDataFalse_InvalidatesWithNullMarkerKey()
    {
        // R-M1: HasData must force re-render even when the marker key is null
        // (CanEdit=false), otherwise a stale curve could survive a disconnect.
        StaTestHost.Run(() =>
        {
            var editor = new PedalCurveEditor
            {
                Width = 436,
                Height = 238,
                Points = PedalProtocol.LinearPoints(),
                CurveMode = PedalProtocol.UserCurve,
                HasData = true,
                CanEdit = false, // marker key null, but the curve is still drawn
            };
            var window = new Window { Content = editor, Width = 460, Height = 270 };
            try
            {
                window.Show();
                PumpMs(150);
                window.UpdateLayout();
                Assert.True(editor.RenderCountForTest > 0);

                int before = editor.RenderCountForTest;
                editor.HasData = false;
                window.UpdateLayout();

                Assert.True(editor.RenderCountForTest > before,
                    "HasData=false must invalidate/re-render even when the marker key is null");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void PedalCurveEditor_LiveMarker_VisibleWithoutCanEdit_WhenDataValid()
    {
        // E12.6 (C-1): the live telemetry marker is independent of the
        // Ready-only edit guard. With device data present and valid it must
        // stay visible even while CanEdit=false (a write is in flight); it
        // disappears only when there is no data or the sample is invalid.
        // Editing/command locking (CanEdit) is unchanged.
        StaTestHost.Run(() =>
        {
            var editor = new PedalCurveEditor
            {
                Width = 436,
                Height = 238,
                Points = PedalProtocol.LinearPoints(),
                CurveMode = PedalProtocol.UserCurve,
                HasData = true,
                Valid = true,
                CanEdit = false, // write in flight / edit locked
                Span = 1000,
                Zero = 0,
                Axis = 32767,
                Raw = 5000,
            };
            var window = new Window { Content = editor, Width = 460, Height = 270 };
            try
            {
                window.Show();
                PumpMs(150);
                window.UpdateLayout();

                MethodInfo marker = typeof(PedalCurveEditor).GetMethod(
                    "MarkerPixelKey", BindingFlags.NonPublic | BindingFlags.Instance)!;
                Assert.NotNull(marker);

                Assert.False(editor.CanEdit);
                Assert.NotNull(marker.Invoke(editor, null)); // visible with CanEdit=false

                editor.Valid = false;
                Assert.Null(marker.Invoke(editor, null));    // no valid sample -> no marker

                editor.Valid = true;
                editor.HasData = false;
                Assert.Null(marker.Invoke(editor, null));    // disconnected -> no marker
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void RenderMatrix_AllPagesRuEn_SavePngs()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E11");
            Directory.CreateDirectory(dir);
            string[] pages = ["main", "base-settings", "periphery", "profiles", "diagnostics", "about"];

            foreach (string lang in new[] { "ru", "en" })
            {
                foreach ((int w, int h) in new[] { (1280, 720), (1600, 900) })
                {
                    var loc = new LocalizationService(lang);
                    var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, null);
                    var window = new MainWindow { DataContext = vm, Width = w, Height = h };
                    window.Show();
                    try
                    {
                        foreach (string page in pages)
                        {
                            vm.NavigateCommand.Execute(page);
                            PumpMs(250);
                            window.UpdateLayout();

                            // Footer Save button must stay inside the client area.
                            var save = Descendants<Button>(window)
                                .FirstOrDefault(b => Equals(b.Command, vm.SavePendingCommand));
                            Assert.NotNull(save);
                            Assert.Contains(Descendants<TextBlock>(save!), tb => tb.Text == vm.SaveButtonText);
                            Point bottomRight = save!.TranslatePoint(
                                new Point(save.ActualWidth, save.ActualHeight), window);
                            Assert.True(bottomRight.Y <= h + 1 && bottomRight.X <= w + 1,
                                $"{lang} {page} {w}x{h}: save button at {bottomRight} outside window");

                            string file = $"e11-{lang}-{page}-{w}x{h}.png";
                            RenderToPng(window, w, h, Path.Combine(dir, file));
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
    public void HcRender_MainAndEffects_SavePngs()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E11");
            Directory.CreateDirectory(dir);
            // Real HC startup merges ColorsHC instead of Colors at application
            // level (App.xaml.cs), so swap the app-level dictionary source for
            // the duration of this test and restore it afterwards. A
            // window-local merged dictionary cannot override brushes already
            // captured by application-level styles.
            var app = StaTestHost.EnsureApplication();
            ResourceDictionary colorsDict = app.Resources.MergedDictionaries[0];
            Uri? originalSource = colorsDict.Source;
            colorsDict.Source = new Uri(
                "pack://application:,,,/RacingHub;component/Resources/ColorsHC.xaml", UriKind.Absolute);

            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, null);
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 720 };
            window.Show();
            try
            {
                foreach (string page in new[] { "main", "base-settings" })
                {
                    vm.NavigateCommand.Execute(page);
                    if (page == "base-settings")
                    {
                        vm.SelectBaseTabCommand.Execute("effects");
                    }
                    PumpMs(300);
                    RenderToPng(window, 1280, 720, Path.Combine(dir, $"e11-hc-{page}-1280x720.png"));
                }

                // At least one text element must resolve its foreground from the
                // HC dictionary (system WindowText color), not the dark theme.
                Color systemText = SystemColors.WindowTextColor;
                bool found = Descendants<TextBlock>(window).Any(tb =>
                    tb.Foreground is SolidColorBrush brush && brush.Color == systemText);
                Assert.True(found, "no TextBlock resolved foreground from ColorsHC");
            }
            finally
            {
                window.Close();
                colorsDict.Source = originalSource;
            }
        });
    }
}
