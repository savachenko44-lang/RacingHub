using System.Globalization;
using System.IO;
using System.Windows.Threading;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;
using RacingHub.App.Localization;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

/// <summary>E8 pure restore-plan tests: actual availability/dependencies/order.</summary>
public sealed class E8BackupPlanTests
{
    private static SettingsSnapshot SnapshotFromChannel(FakeHidChannel channel)
        => SettingsSnapshot.CaptureFromBuffers(
            channel.GetFeatureReport(FeatureReportParser.HardwareSettingsReportId),
            channel.GetFeatureReport(FeatureReportParser.EffectSettingsReportId),
            channel.GetFeatureReport(FeatureReportParser.GpioSettingsReportId),
            channel.GetFeatureReport(FeatureReportParser.AdcSettingsReportId),
            new FirmwareVersion(1, 26, 1, 1),
            channel.Registered);

    private static DeviceBackup FileWith(SettingsSnapshot snapshot, params (FieldId Field, int Index, long Value)[] changes)
    {
        DeviceBackup source = DeviceBackup.Capture(snapshot, DateTimeOffset.UnixEpoch);
        var map = source.Values.ToDictionary(v => (v.Field, v.Index));
        foreach ((FieldId field, int index, long value) in changes)
        {
            map[(field, index)] = new DeviceBackupValue(field, index, value);
        }

        return new DeviceBackup
        {
            FormatVersion = DeviceBackup.CurrentFormatVersion,
            CreatedAtUtc = source.CreatedAtUtc,
            DeviceModel = source.DeviceModel,
            FirmwareVersion = source.FirmwareVersion,
            Values = [.. map.Values],
        };
    }

    [Fact]
    public void Plan_OrdersDependencies_AndPowerLimitLast()
    {
        var channel = new FakeHidChannel(registered: true);
        SettingsSnapshot current = SnapshotFromChannel(channel);
        DeviceBackup file = FileWith(current,
            (FieldId.PowerLimit, 0, 30),
            (FieldId.SoftStopRange, 0, 20),
            (FieldId.MotionRange, 0, 720),
            (FieldId.ExtensionMode, 0, 1),
            (FieldId.ButtonMode, 8, 2),
            (FieldId.ForceEnabled, 0, 0));

        BackupRestorePlan plan = BackupViewModel.BuildPlan(current, file);
        List<BackupRestoreItem> writes = plan.Writes.ToList();

        Assert.Equal(BackupRestoreKind.WriteImmediate, writes.Single(i => i.Field == FieldId.MotionRange).Kind);
        Assert.Equal(BackupRestoreKind.WriteImmediate, writes.Single(i => i.Field == FieldId.ExtensionMode).Kind);
        Assert.Equal(BackupRestoreKind.WriteImmediate, writes.Single(i => i.Field == FieldId.ButtonMode && i.Index == 8).Kind);
        Assert.Equal(BackupRestoreKind.DeferredForceEnabled, writes.Single(i => i.Field == FieldId.ForceEnabled).Kind);
        Assert.True(writes.FindIndex(i => i.Field == FieldId.PowerLimit) < writes.FindIndex(i => i.Field == FieldId.ForceEnabled));
        Assert.Equal(FieldId.ForceEnabled, writes[^1].Field);
        Assert.True(writes.FindIndex(i => i.Field == FieldId.MotionRange) < writes.FindIndex(i => i.Field == FieldId.SoftStopRange));
        Assert.True(writes.FindIndex(i => i.Field == FieldId.ExtensionMode) < writes.FindIndex(i => i.Field == FieldId.ButtonMode));
    }

    [Fact]
    public void Plan_Light_ClassifiesUnavailable_DeferredProxy_AndAttempt()
    {
        var channel = new FakeHidChannel(registered: false);
        SettingsSnapshot current = SnapshotFromChannel(channel);
        DeviceBackup file = FileWith(current,
            (FieldId.DynamicDampeningStrength, 0, 50),
            (FieldId.MotionRange, 0, 2700),
            (FieldId.PinMode, 8, 7),
            (FieldId.PinMode, 0, 1),
            (FieldId.ForceEnabled, 0, 0),
            (FieldId.ButtonMode, 8, 2),
            (FieldId.CalibrationSpeed, 0, 50));

        BackupRestorePlan plan = BackupViewModel.BuildPlan(current, file);

        BackupRestoreItem dynamic = plan.Items.Single(i => i.Field == FieldId.DynamicDampeningStrength);
        Assert.Equal(BackupRestoreKind.Unavailable, dynamic.Kind);
        Assert.Equal("Backup_Reason_Unavailable", dynamic.ReasonKey);

        BackupRestoreItem motion = plan.Items.Single(i => i.Field == FieldId.MotionRange);
        Assert.Equal(BackupRestoreKind.Unavailable, motion.Kind);

        BackupRestoreItem z0 = plan.Items.Single(i => i.Field == FieldId.PinMode && i.Index == 8);
        Assert.Equal(BackupRestoreKind.DeferredResetCenterOnZ0, z0.Kind);

        BackupRestoreItem pin0 = plan.Items.Single(i => i.Field == FieldId.PinMode && i.Index == 0);
        Assert.Equal(BackupRestoreKind.Unavailable, pin0.Kind);
        Assert.Equal("Backup_Reason_PinModeUnavailable", pin0.ReasonKey);

        BackupRestoreItem force = plan.Items.Single(i => i.Field == FieldId.ForceEnabled);
        Assert.Equal(BackupRestoreKind.DeferredForceEnabled, force.Kind);

        BackupRestoreItem button = plan.Items.Single(i => i.Field == FieldId.ButtonMode && i.Index == 8);
        Assert.Equal(BackupRestoreKind.Unavailable, button.Kind);
        Assert.Equal("Backup_Reason_Unavailable", button.ReasonKey);

        BackupRestoreItem calibration = plan.Items.Single(i => i.Field == FieldId.CalibrationSpeed);
        Assert.Equal(BackupRestoreKind.WriteAttempt, calibration.Kind);
    }

    [Fact]
    public void Plan_Pro_DisallowedPerInputPinMode_IsUnavailableInvalidValue()
    {
        var channel = new FakeHidChannel(registered: true);
        SettingsSnapshot current = SnapshotFromChannel(channel);
        DeviceBackup file = FileWith(current, (FieldId.PinMode, 0, 8));

        BackupRestorePlan plan = BackupViewModel.BuildPlan(current, file);

        BackupRestoreItem pin = plan.Items.Single(i => i.Field == FieldId.PinMode && i.Index == 0);
        Assert.Equal(BackupRestoreKind.Unavailable, pin.Kind);
        Assert.Equal("Backup_Reason_InvalidValue", pin.ReasonKey);
    }

    [Fact]
    public void Plan_Pro_PeripheryDependency_WithoutCustomShiftRegister_IsUnavailable()
    {
        var channel = new FakeHidChannel(registered: true);
        SettingsSnapshot current = SnapshotFromChannel(channel);
        DeviceBackup file = FileWith(current, (FieldId.ButtonMode, 8, 2));

        BackupRestorePlan plan = BackupViewModel.BuildPlan(current, file);

        BackupRestoreItem button = plan.Items.Single(i => i.Field == FieldId.ButtonMode && i.Index == 8);
        Assert.Equal(BackupRestoreKind.Unavailable, button.Kind);
        Assert.Equal("Backup_Reason_PeripheryUnavailable", button.ReasonKey);
    }

    [Fact]
    public void Plan_ProBrakingPwm_IsDeferred_AndFlaggedInPlan()
    {
        var channel = new FakeHidChannel(registered: true);
        SettingsSnapshot current = SnapshotFromChannel(channel);
        DeviceBackup file = FileWith(current, (FieldId.PinMode, 7, 8));

        BackupRestorePlan plan = BackupViewModel.BuildPlan(current, file);

        Assert.True(plan.HasBrakingPwmTransition);
        Assert.Equal(BackupRestoreKind.DeferredPinMode, plan.Items.Single(i => i.Field == FieldId.PinMode && i.Index == 7).Kind);
        Assert.Null(plan.PowerLimitWrite);
    }
}

/// <summary>E8 UI/integration over real MainViewModel + FFBeastSession + FakeHidChannel;
/// explicit temporary paths only (TestIsolation), no real profile/device.</summary>
[Collection("WpfSta")]
public sealed class E8BackupTests
{
    private sealed class GrantAllConfirmation : ISettingsConfirmation
    {
        public ConfirmationDecision Confirm(ConfirmationRequest request) => ConfirmationDecision.Granted;
    }

    private sealed class Harness : IDisposable
    {
        public required FakeHidChannel Channel { get; init; }
        public required FFBeastSession Session { get; init; }
        public required MainViewModel Vm { get; init; }
        public required LocalizationService Loc { get; init; }
        public required string Directory { get; init; }

        public void Dispose()
        {
            try { Vm.Dispose(); } catch { }
            try { Session.Dispose(); } catch { }
            ProcessWriteLockout.ResetForTests();
        }
    }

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

    private static void PumpUntil(Func<bool> condition, string what, int timeoutMs = 10000)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(30),
        };
        timer.Tick += (_, _) =>
        {
            if (condition() || DateTime.UtcNow > deadline) { timer.Stop(); frame.Continue = false; }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        Assert.True(condition(), $"timed out waiting for: {what}");
    }

    private static Harness CreateHarness(bool registered = true, string language = "ru", byte firmwarePatch = 1)
    {
        ProcessWriteLockout.ResetForTests();
        var channel = new FakeHidChannel(registered) { FirmwarePatch = firmwarePatch };
        var session = new FFBeastSession(new FakeHidTransport(channel));
        var loc = new LocalizationService(language);
        MainViewModel vm = TestVms.Create(loc, "base-settings", _ => { }, _ => { }, session);
        Assert.True(Task.Run(() => session.Connect()).Result, session.LastConnectError);
        PumpUntil(() => vm.IsDeviceConnected, "connected and snapshot applied");
        vm.SelectBaseTabCommand.Execute("backup");
        return new Harness
        {
            Channel = channel,
            Session = session,
            Vm = vm,
            Loc = loc,
            Directory = TestIsolation.CreateTempDirectory("RacingHubE8"),
        };
    }

    private static DeviceBackup FileWith(SettingsSnapshot snapshot, params (FieldId Field, int Index, long Value)[] changes)
    {
        DeviceBackup source = DeviceBackup.Capture(snapshot, new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var map = source.Values.ToDictionary(v => (v.Field, v.Index));
        foreach ((FieldId field, int index, long value) in changes)
        {
            map[(field, index)] = new DeviceBackupValue(field, index, value);
        }

        return new DeviceBackup
        {
            FormatVersion = DeviceBackup.CurrentFormatVersion,
            CreatedAtUtc = source.CreatedAtUtc,
            DeviceModel = source.DeviceModel,
            FirmwareVersion = source.FirmwareVersion,
            Values = [.. map.Values],
        };
    }

    private static string SaveBackup(DeviceBackup backup, string path)
    {
        Assert.True(backup.TrySaveAtomic(path, out string? error), error);
        return path;
    }

    private static void ApplySetupWrite(Harness h, FieldId field, int index, long value)
    {
        Guid generation = h.Session.CurrentGeneration;
        SettingsWriteResult result = Task.Run(() =>
            h.Session.TryWriteField(field, index, value, new GrantAllConfirmation(), generation)).Result;
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, result.Outcome);
    }

    private static void SelectBackup(Harness h, string path)
    {
        h.Vm.BackupOpenFileDialogOverride = () => path;
        h.Vm.PickBackupFileCommand.Execute(null);
        Assert.True(h.Vm.Backup.HasSelectedFile, h.Vm.Backup.RestoreStatusText);
        Assert.True(h.Vm.Backup.CanRestore);
    }

    private static void StartRestore(Harness h)
    {
        h.Vm.RestoreBackupCommand.Execute(null);
        PumpUntil(() => !h.Vm.Backup.IsBusy && (h.Vm.Backup.HasRestoreResult || h.Vm.Backup.RestoreStatusText.Length > 0),
            "restore finished");
    }

    [Fact]
    public void CreateBackup_WritesJson_FromConfirmedSnapshot_NoDeviceWrites()
    {
        StaTestHost.Run(() =>
        {
            using Harness h = CreateHarness();
            string path = Path.Combine(h.Directory, "created.json");
            h.Vm.BackupSaveFileDialogOverride = _ => path;
            h.Vm.BackupClockOverride = () => new DateTimeOffset(2026, 12, 25, 17, 33, 10, TimeSpan.Zero);

            h.Vm.CreateBackupCommand.Execute(null);

            Assert.True(File.Exists(path));
            Assert.Equal("ok", h.Vm.Backup.CreateStatusKind);
            Assert.Equal(h.Loc["Page_Backup_CreateSuccess"], h.Vm.Backup.CreateStatusText);
            Assert.Empty(h.Channel.SentWrites);
            Assert.Equal(0, h.Channel.SaveCount);

            Assert.True(DeviceBackup.TryLoad(path, out DeviceBackup? loaded, out string? error), error);
            Assert.NotNull(loaded);
            Assert.Equal(DeviceBackup.ModelPro, loaded!.DeviceModel);
            Assert.Equal("1/26.1.1", loaded.FirmwareVersion);
            Assert.Equal(new DateTimeOffset(2026, 12, 25, 17, 33, 10, TimeSpan.Zero), loaded.CreatedAtUtc);
            Assert.Equal(h.Session.Snapshot!.Values.Count(v => v.Value is not null), loaded.Values.Count);
            Assert.DoesNotContain(loaded.Values, v => v.Field == FieldId.ResetCenterOnZ0);
        });
    }

    [Fact]
    public void Restore_CommonConfirmationOnly_CoversPowerLimitAndEngineering_RestoresAll_NoSave()
    {
        StaTestHost.Run(() =>
        {
            using Harness h = CreateHarness();
            string path = Path.Combine(h.Directory, "initial.json");
            var createdAt = new DateTimeOffset(2026, 12, 25, 17, 33, 10, TimeSpan.Zero);
            h.Vm.BackupClockOverride = () => createdAt;
            h.Vm.BackupSaveFileDialogOverride = _ => path;
            h.Vm.CreateBackupCommand.Execute(null);
            Assert.True(File.Exists(path));

            ApplySetupWrite(h, FieldId.StaticDampeningStrength, 0, 3);
            ApplySetupWrite(h, FieldId.MotionRange, 0, 720);
            ApplySetupWrite(h, FieldId.SoftStopRange, 0, 20);
            ApplySetupWrite(h, FieldId.PowerLimit, 0, 30);
            ApplySetupWrite(h, FieldId.PGain, 0, 20);

            string? message = null;
            int dialogs = 0;
            h.Vm.ConfirmationDialogOverride = (_, msg, _, _) =>
            {
                dialogs++;
                message = msg;
                return true;
            };
            h.Vm.PresetPowerLimitDialogOverride = (_, _) => throw new InvalidOperationException("PowerLimit dialog must not be shown");
            h.Vm.BrakingPwmWarningOverride = () => throw new InvalidOperationException("Braking PWM dialog must not be shown");
            SelectBackup(h, path);

            StartRestore(h);

            Assert.Equal(1, dialogs);
            Assert.NotNull(message);
            Assert.Contains("Power Limit", message);
            Assert.Contains(createdAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), message);
            Assert.Contains(h.Loc["Dialog_BackupRestore_Includes"], message);
            Assert.Equal("ok", h.Vm.Backup.RestoreStatusKind);
            Assert.Equal(h.Loc["Page_Backup_RestoreSuccess"], h.Vm.Backup.RestoreStatusText);
            Assert.Empty(h.Vm.Backup.RestoreIssues);
            Assert.Equal(2, h.Channel.Visible[(FieldId.StaticDampeningStrength, 0)]);
            Assert.Equal(540, h.Channel.Visible[(FieldId.MotionRange, 0)]);
            Assert.Equal(10, h.Channel.Visible[(FieldId.SoftStopRange, 0)]);
            Assert.Equal(50, h.Channel.Visible[(FieldId.PowerLimit, 0)]);
            Assert.Equal(10, h.Channel.Visible[(FieldId.PGain, 0)]);
            Assert.Equal(0, h.Channel.SaveCount);
            Assert.Empty(h.Channel.GenericCommands);
            Assert.Equal(FieldId.PowerLimit, h.Channel.SentWrites[^1].Field);
        });
    }

    [Fact]
    public void Restore_CancelInSingleDialog_SendsNothing()
    {
        StaTestHost.Run(() =>
        {
            using Harness h = CreateHarness();
            ApplySetupWrite(h, FieldId.StaticDampeningStrength, 0, 3);
            DeviceBackup backup = DeviceBackup.Capture(h.Session.Snapshot!, new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
            backup = FileWith(h.Session.Snapshot!, (FieldId.StaticDampeningStrength, 0, 2));
            string path = SaveBackup(backup, Path.Combine(h.Directory, "cancel.json"));
            int writesBefore = h.Channel.SentWrites.Count;
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => false;
            SelectBackup(h, path);

            h.Vm.RestoreBackupCommand.Execute(null);
            PumpUntil(() => h.Vm.Backup.RestoreStatusText == h.Loc["Page_Backup_RestoreCancelled"], "restore cancelled");

            Assert.Equal(writesBefore, h.Channel.SentWrites.Count);
            Assert.Equal(3, h.Channel.Visible[(FieldId.StaticDampeningStrength, 0)]);
            Assert.Equal(0, h.Channel.SaveCount);
        });
    }

    [Fact]
    public void PickBackup_InvalidOrUnsupportedFile_IsRejectedBeforeAnyWrite()
    {
        StaTestHost.Run(() =>
        {
            using Harness h = CreateHarness();
            string badPath = Path.Combine(h.Directory, "bad.json");
            File.WriteAllText(badPath, "{ not json");
            h.Vm.BackupOpenFileDialogOverride = () => badPath;
            h.Vm.PickBackupFileCommand.Execute(null);
            Assert.False(h.Vm.Backup.HasSelectedFile);
            Assert.False(h.Vm.Backup.CanRestore);
            Assert.Equal("error", h.Vm.Backup.RestoreStatusKind);
            Assert.Equal(h.Loc["Page_Backup_Error_Invalid"], h.Vm.Backup.RestoreStatusText);

            string versionPath = Path.Combine(h.Directory, "v2.json");
            File.WriteAllText(versionPath, """
                {"formatVersion":2,"createdAtUtc":"2026-12-25T12:00:00Z","deviceModel":"FFBeast PRO","firmwareVersion":"1/26.1.1","values":[{"field":"MotionRange","index":0,"value":540}]}
                """);
            h.Vm.BackupOpenFileDialogOverride = () => versionPath;
            h.Vm.PickBackupFileCommand.Execute(null);
            Assert.False(h.Vm.Backup.HasSelectedFile);
            Assert.Equal(h.Loc["Page_Backup_Error_Unsupported"], h.Vm.Backup.RestoreStatusText);
            Assert.Empty(h.Channel.SentWrites);
            Assert.Equal(0, h.Channel.SaveCount);
        });
    }

    [Fact]
    public void Restore_Light_PartialContinues_ReportsUnavailableAndNotApplied()
    {
        StaTestHost.Run(() =>
        {
            SettingsSnapshot proSource;
            var proChannel = new FakeHidChannel(registered: true);
            proSource = SettingsSnapshot.CaptureFromBuffers(
                proChannel.GetFeatureReport(FeatureReportParser.HardwareSettingsReportId),
                proChannel.GetFeatureReport(FeatureReportParser.EffectSettingsReportId),
                proChannel.GetFeatureReport(FeatureReportParser.GpioSettingsReportId),
                proChannel.GetFeatureReport(FeatureReportParser.AdcSettingsReportId),
                new FirmwareVersion(1, 26, 1, 1), true);
            DeviceBackup backup = FileWith(proSource,
                (FieldId.StaticDampeningStrength, 0, 5),
                (FieldId.PowerLimit, 0, 30),
                (FieldId.DirectXSpringStrength, 0, 33),
                (FieldId.MotionRange, 0, 2700),
                (FieldId.CalibrationSpeed, 0, 50));
            string path = SaveBackup(backup, Path.Combine(TestIsolation.CreateTempDirectory("RacingHubE8Light"), "light.json"));

            using Harness h = CreateHarness(registered: false, language: "en");
            h.Vm.ConfirmationDialogOverride = (_, msg, _, _) =>
            {
                Assert.Contains(h.Loc["Dialog_BackupRestore_Includes"], msg);
                return true;
            };
            SelectBackup(h, path);
            StartRestore(h);

            Assert.Equal("warn", h.Vm.Backup.RestoreStatusKind);
            Assert.Equal(h.Loc["Page_Backup_RestorePartial"], h.Vm.Backup.RestoreStatusText);
            Assert.NotEmpty(h.Vm.Backup.RestoreIssues);
            Assert.Equal(5, h.Channel.Visible[(FieldId.StaticDampeningStrength, 0)]);
            Assert.Equal(30, h.Channel.Visible[(FieldId.PowerLimit, 0)]);
            Assert.Equal(0, h.Channel.Visible[(FieldId.DirectXSpringStrength, 0)]);
            Assert.Equal(540, h.Channel.Visible[(FieldId.MotionRange, 0)]);
            Assert.Equal(100, h.Channel.Visible[(FieldId.CalibrationSpeed, 0)]);
            Assert.Equal(0, h.Channel.SaveCount);
            Assert.Contains(h.Vm.Backup.RestoreIssues, l => l.Text.Contains("Calibration", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(h.Vm.Backup.RestoreIssues, l => l.Text.Contains("Spring", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public void Restore_ProDeferredFields_AreStaged_NotConfirmed_NoSave()
    {
        StaTestHost.Run(() =>
        {
            using Harness h = CreateHarness(registered: true, language: "en");
            DeviceBackup backup = FileWith(h.Session.Snapshot!,
                (FieldId.ForceEnabled, 0, 0),
                (FieldId.PinMode, 2, 1));
            string path = SaveBackup(backup, Path.Combine(h.Directory, "deferred.json"));
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            SelectBackup(h, path);
            StartRestore(h);

            Assert.Equal("warn", h.Vm.Backup.RestoreStatusKind);
            Assert.Contains(h.Vm.Backup.RestoreIssues, l => l.Text.Contains("deferred", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(1, h.Channel.Visible[(FieldId.ForceEnabled, 0)]);
            Assert.Equal(0, h.Channel.Visible[(FieldId.PinMode, 2)]);
            Assert.Contains(h.Channel.SentWrites, w => w.Field == FieldId.ForceEnabled);
            Assert.Contains(h.Channel.SentWrites, w => w.Field == FieldId.PinMode && w.Index == 2);
            Assert.Equal(0, h.Channel.SaveCount);
            Assert.Empty(h.Channel.GenericCommands);
        });
    }

    [Fact]
    public void Restore_LightResetCenterZ0Proxy_IsStagedAsDeferred_NotConfirmed()
    {
        StaTestHost.Run(() =>
        {
            using Harness h = CreateHarness(registered: false, language: "en");
            DeviceBackup backup = FileWith(h.Session.Snapshot!, (FieldId.PinMode, 8, 7));
            string path = SaveBackup(backup, Path.Combine(h.Directory, "z0.json"));
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            SelectBackup(h, path);
            StartRestore(h);

            Assert.Equal("warn", h.Vm.Backup.RestoreStatusKind);
            Assert.Contains(h.Vm.Backup.RestoreIssues, l => l.Text.Contains("Z0", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(0, h.Channel.Visible[(FieldId.PinMode, 8)]);
            Assert.Contains(h.Channel.SentWrites, w => w.Field == FieldId.ResetCenterOnZ0 && w.Value == 1);
            Assert.Equal(0, h.Channel.SaveCount);
        });
    }

    [Fact]
    public void Restore_FirmwareMismatch_DoesNotBlock()
    {
        StaTestHost.Run(() =>
        {
            using Harness h = CreateHarness(registered: true, language: "en");
            DeviceBackup source = FileWith(h.Session.Snapshot!, (FieldId.StaticDampeningStrength, 0, 5));
            DeviceBackup backup = new()
            {
                FormatVersion = source.FormatVersion,
                CreatedAtUtc = source.CreatedAtUtc,
                DeviceModel = source.DeviceModel,
                FirmwareVersion = "1/25.1.1",
                Values = source.Values,
            };
            string path = SaveBackup(backup, Path.Combine(h.Directory, "oldfw.json"));
            string? message = null;
            h.Vm.ConfirmationDialogOverride = (_, msg, _, _) => { message = msg; return true; };
            SelectBackup(h, path);
            StartRestore(h);

            Assert.Equal("ok", h.Vm.Backup.RestoreStatusKind);
            Assert.Equal(5, h.Channel.Visible[(FieldId.StaticDampeningStrength, 0)]);
            Assert.Contains("RC.25.1.1", message);
            Assert.Contains(h.Loc["Dialog_BackupRestore_FirmwareDiff"], message);
        });
    }

    [Fact]
    public void Restore_DisconnectMidOperation_StopsImmediately_NoRetryNoSave()
    {
        StaTestHost.Run(() =>
        {
            using Harness h = CreateHarness(registered: true, language: "en");
            DeviceBackup backup = FileWith(h.Session.Snapshot!,
                (FieldId.StaticDampeningStrength, 0, 5),
                (FieldId.PowerLimit, 0, 30));
            string path = SaveBackup(backup, Path.Combine(h.Directory, "disconnect.json"));
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Channel.DisconnectAfterSentWrites = 1;
            SelectBackup(h, path);
            StartRestore(h);

            Assert.Equal("warn", h.Vm.Backup.RestoreStatusKind);
            Assert.NotEmpty(h.Vm.Backup.RestoreIssues);
            Assert.Single(h.Channel.SentWrites);
            Assert.Equal(0, h.Channel.SaveCount);
            Assert.Empty(h.Channel.GenericCommands);
        });
    }

    [Fact]
    public void Restore_ExtensionModeNotApplied_SkipsDependentShiftRegisterButtons()
    {
        StaTestHost.Run(() =>
        {
            using Harness h = CreateHarness(registered: true, language: "en", firmwarePatch: 2);
            h.Channel.IgnoreWritesForField = FieldId.ExtensionMode;
            DeviceBackup backup = FileWith(h.Session.Snapshot!,
                (FieldId.ExtensionMode, 0, 1),
                (FieldId.ButtonMode, 8, 2));
            string path = SaveBackup(backup, Path.Combine(h.Directory, "dependency.json"));
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            SelectBackup(h, path);
            StartRestore(h);

            Assert.Equal("warn", h.Vm.Backup.RestoreStatusKind);
            Assert.Contains(h.Vm.Backup.RestoreIssues, l => l.Text.Contains("Extension", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(h.Vm.Backup.RestoreIssues, l => l.Text.Contains("Button", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(h.Channel.SentWrites, w => w.Field == FieldId.ButtonMode && w.Index == 8);
            Assert.Contains(h.Channel.SentWrites, w => w.Field == FieldId.ExtensionMode);
            Assert.Equal(0, h.Channel.SaveCount);
        });
    }

    [Fact]
    public void Restore_GenerationReplacedAfterLastWrite_DoesNotPublishSuccess()
    {
        StaTestHost.Run(() =>
        {
            using Harness h = CreateHarness(registered: true, language: "en");
            DeviceBackup backup = FileWith(h.Session.Snapshot!, (FieldId.StaticDampeningStrength, 0, 5));
            string path = SaveBackup(backup, Path.Combine(h.Directory, "generation.json"));
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.BackupBeforeFinalVerifyHook = () => h.Channel.ReconnectAsNewGeneration();
            SelectBackup(h, path);
            StartRestore(h);

            Assert.False(h.Vm.Backup.HasRestoreResult);
            Assert.Equal(h.Loc["Page_Backup_Error_StateChanged"], h.Vm.Backup.RestoreStatusText);
            Assert.NotEqual(h.Loc["Page_Backup_RestoreSuccess"], h.Vm.Backup.RestoreStatusText);
            Assert.Equal(0, h.Channel.SaveCount);
        });
    }

    [Fact]
    public void Restore_DisconnectAfterLastWrite_PublishesPartial_NotSuccess()
    {
        StaTestHost.Run(() =>
        {
            using Harness h = CreateHarness(registered: true, language: "en");
            DeviceBackup backup = FileWith(h.Session.Snapshot!, (FieldId.StaticDampeningStrength, 0, 5));
            string path = SaveBackup(backup, Path.Combine(h.Directory, "final-disconnect.json"));
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.BackupBeforeFinalVerifyHook = () => h.Session.DisconnectManually();
            SelectBackup(h, path);
            StartRestore(h);

            Assert.True(h.Vm.Backup.HasRestoreResult);
            Assert.Equal("warn", h.Vm.Backup.RestoreStatusKind);
            Assert.Equal(h.Loc["Page_Backup_RestorePartial"], h.Vm.Backup.RestoreStatusText);
            Assert.NotEmpty(h.Vm.Backup.RestoreIssues);
            Assert.Equal(0, h.Channel.SaveCount);
        });
    }

    [Fact]
    public void Restore_LockoutOrPendingDeferred_RefusesBeforeWrites()
    {
        StaTestHost.Run(() =>
        {
            using Harness h = CreateHarness(registered: true, language: "en");
            DeviceBackup backup = FileWith(h.Session.Snapshot!, (FieldId.StaticDampeningStrength, 0, 5));
            string path = SaveBackup(backup, Path.Combine(h.Directory, "blocked.json"));
            SelectBackup(h, path);
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;

            ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseFailed);
            h.Vm.RestoreBackupCommand.Execute(null);
            PumpUntil(() => h.Vm.Backup.RestoreStatusText == h.Loc["Page_Backup_Error_StateChanged"], "lockout refused");
            Assert.Empty(h.Channel.SentWrites);

            ProcessWriteLockout.ResetForTests();
        });
    }

    [Fact]
    public void Restore_PendingDeferred_IsRefusedBeforeWrites()
    {
        StaTestHost.Run(() =>
        {
            using Harness h = CreateHarness(registered: true, language: "en");
            DeviceBackup backup = FileWith(h.Session.Snapshot!, (FieldId.StaticDampeningStrength, 0, 5));
            string path = SaveBackup(backup, Path.Combine(h.Directory, "pending.json"));
            SelectBackup(h, path);

            Guid generation = h.Session.CurrentGeneration;
            var staged = h.Session.TryBeginDeferred(DeferredScenario.ForceEnabled, 0, generation);
            Assert.True(staged.Ok, staged.Detail);
            int writesBefore = h.Channel.SentWrites.Count;
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;

            h.Vm.RestoreBackupCommand.Execute(null);
            PumpUntil(() => h.Vm.Backup.RestoreStatusText == h.Loc["Page_Backup_Error_PendingDeferred"], "pending deferred refused");
            Assert.Equal(writesBefore, h.Channel.SentWrites.Count);
            Assert.Equal(0, h.Channel.SaveCount);
        });
    }
}
