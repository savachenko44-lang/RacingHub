using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

/// <summary>
/// Remaining-group trial tests (E8.5.3 §10 groups 1/2) on the stateful fake
/// channel: sequential writes with per-field approvals and full-snapshot checks,
/// common Save persistence, reverse restore, journal uncertain-entry refusal,
/// marker store atomicity and the full driver cycle. No hardware.
/// </summary>
[Collection("ProcessWideState")]
public sealed class GroupTrialOperationTests
{
    public GroupTrialOperationTests() => ProcessWriteLockout.ResetForTests();

    private static readonly FirmwareVersion V2611 = new(1, 26, 1, 1);

    private static GroupSaveApproval Approve(string hash) => new(hash, true);

    private static GroupSaveVerificationAttestation Attest() => new(true);

    private sealed class MemoryJournalStore : IDeferredTrialJournalStore
    {
        public List<DeferredTrialJournalEntry> Entries { get; } = [];

        public IReadOnlyList<DeferredTrialJournalEntry> LoadAll() => [.. Entries];

        public void Append(DeferredTrialJournalEntry entry) => Entries.Add(entry);
    }

    private static DeferredApplyOperationTests.DeferredFakeChannel ImmediateChannel()
        => new() { Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Immediate };

    private static (GroupTrialOperation Op, GroupTrialPlan Plan) Previewed(
        DeferredApplyOperationTests.DeferredFakeChannel channel, GroupTrialKind kind, MemoryJournalStore journal)
    {
        var op = new GroupTrialOperation(channel, new FirmwareCompatibility(), _ => journal);
        GroupTrialPlan plan = op.Preview(kind, GroupTrialOperation.RequiredSafetyAttestationsFor(kind));
        Assert.Equal(GroupTrialStage.Previewed, op.CurrentStage);
        return (op, plan);
    }

    private static void WriteAll(GroupTrialOperation op, GroupTrialPlan plan)
    {
        while (op.CurrentStage is GroupTrialStage.Previewed or GroupTrialStage.Writing)
        {
            GroupTrialTransition t = plan.Transitions[op.NextWriteIndex];
            GroupTrialResult result = op.WriteNext(plan, Approve(plan.FieldWriteHash(t)));
            Assert.True(result.Completed, result.Detail);
            Assert.Equal(SettingsWriteOutcome.AppliedVerified, Assert.Single(result.WriteResults).Outcome);
        }

        Assert.Equal(GroupTrialStage.WrittenAwaitingSave, op.CurrentStage);
    }

    private static DeferredSaveReceipt SaveOk(GroupTrialOperation op, GroupTrialPlan plan)
    {
        GroupTrialResult save = op.SaveCommon(plan, Approve(plan.Save1ApprovalHash));
        Assert.True(save.Completed, save.Detail);
        Assert.Equal(SaveOutcome.SaveSent, save.Save!.Outcome);
        return save.SaveReceipt!;
    }

    private static void BootAndPowerOk(
        GroupTrialOperation op, GroupTrialPlan plan, DeferredSaveReceipt saveReceipt,
        DeferredApplyOperationTests.DeferredFakeChannel channel)
    {
        channel.ReconnectAsNewGeneration();
        GroupTrialResult boot = op.VerifyBoot(plan, Attest(), saveReceipt);
        Assert.True(boot.Completed, boot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        GroupTrialResult power = op.VerifyPower(plan, Attest(), boot.PersistedReceipt);
        Assert.True(power.Completed, power.Detail);
        Assert.Equal(GroupTrialStage.PersistedConfirmed, op.CurrentStage);
    }

    private static void RestoreAllAndSave2(
        GroupTrialOperation op, GroupTrialPlan plan,
        DeferredApplyOperationTests.DeferredFakeChannel channel)
    {
        while (op.CurrentStage is GroupTrialStage.PersistedConfirmed or GroupTrialStage.Restoring)
        {
            GroupTrialTransition t = plan.Transitions[plan.Transitions.Count - 1 - op.NextRestoreIndex];
            GroupTrialResult restore = op.RestoreNext(plan, Approve(plan.FieldRestoreHash(t)));
            Assert.True(restore.Completed, restore.Detail);
        }

        Assert.Equal(GroupTrialStage.RestoredAwaitingSave2, op.CurrentStage);
        GroupTrialResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash));
        Assert.True(save2.Completed, save2.Detail);
        Assert.Equal(SaveOutcome.SaveSent, save2.Save!.Outcome);

        channel.ReconnectAsNewGeneration();
        GroupTrialResult boot = op.VerifyFinalBoot(plan, Attest(), save2.SaveReceipt);
        Assert.True(boot.Completed, boot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        GroupTrialResult final = op.VerifyFinalPower(plan, Attest(), boot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.Equal(GroupTrialStage.Completed, op.CurrentStage);
    }

    [Fact]
    public void Group1_FullSuccess_WithForceZeroBaseline()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = ImmediateChannel();
        channel.ForceVisible = 0;
        channel.ForceFlash = 0;
        var journal = new MemoryJournalStore();
        (GroupTrialOperation op, GroupTrialPlan plan) = Previewed(channel, GroupTrialKind.Group1, journal);

        GroupTrialTransition polePairs = plan.Transitions[0];
        GroupTrialResult wrong = op.WriteNext(plan, Approve("00"));
        Assert.False(wrong.Completed);
        Assert.Equal("owner-approval", wrong.Stage);
        Assert.Empty(channel.SentReports);

        WriteAll(op, plan);
        Assert.Equal(16, channel.PolePairsVisible);
        Assert.Equal(4095, channel.CprVisible);
        Assert.Equal(0, channel.ForceVisible); // untouched baseline field
        Assert.Equal(2, channel.SentReports.Count);

        DeferredSaveReceipt save = SaveOk(op, plan);
        BootAndPowerOk(op, plan, save, channel);
        Assert.Equal(16, channel.PolePairsFlash);
        Assert.Equal(4095, channel.CprFlash);

        RestoreAllAndSave2(op, plan, channel);
        Assert.Equal(15, channel.PolePairsVisible);
        Assert.Equal(4096, channel.CprVisible);
        Assert.Equal(0, channel.ForceVisible);
        Assert.Equal(15, channel.PolePairsFlash);
        Assert.Equal(4096, channel.CprFlash);
        Assert.Equal(2, channel.SaveSendCount);
        Assert.Equal(4, channel.SentReports.Count);

        string[] kinds = [.. journal.Entries.Select(e => e.Kind)];
        Assert.True(Array.IndexOf(kinds, "INTENT_WRITE") < Array.IndexOf(kinds, "RESULT_WRITE"));
        Assert.True(Array.IndexOf(kinds, "INTENT_SAVE") < Array.IndexOf(kinds, "RESULT_SAVE"));
        Assert.Equal("COMPLETED", kinds[^1]);
    }

    [Fact]
    public void Group2_FullSuccess_SequentialOrderAndReverseRestore()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = ImmediateChannel();
        var journal = new MemoryJournalStore();
        (GroupTrialOperation op, GroupTrialPlan plan) = Previewed(channel, GroupTrialKind.Group2, journal);

        WriteAll(op, plan);
        Assert.Equal(20, channel.BrakingVisible);
        Assert.Equal(5, channel.IntegratedVisible);
        Assert.Equal(-1, channel.EncoderDirectionVisible);
        Assert.Equal(-1, channel.ForceDirectionVisible);
        Assert.Equal(1, channel.ExtensionModeVisible);

        DeferredSaveReceipt save = SaveOk(op, plan);
        BootAndPowerOk(op, plan, save, channel);
        RestoreAllAndSave2(op, plan, channel);

        Assert.Equal(30, channel.BrakingVisible);
        Assert.Equal(0, channel.IntegratedVisible);
        Assert.Equal(1, channel.EncoderDirectionVisible);
        Assert.Equal(1, channel.ForceDirectionVisible);
        Assert.Equal(0, channel.ExtensionModeVisible);

        byte[] sentFields = [.. channel.SentReports.Select(r => r[2])];
        byte[] expectedOrder =
        [
            (byte)FieldId.BrakingLimit, (byte)FieldId.IntegratedSpringStrength,
            (byte)FieldId.EncoderDirection, (byte)FieldId.ForceDirection, (byte)FieldId.ExtensionMode,
            (byte)FieldId.ExtensionMode, (byte)FieldId.ForceDirection,
            (byte)FieldId.EncoderDirection, (byte)FieldId.IntegratedSpringStrength, (byte)FieldId.BrakingLimit,
        ];
        Assert.Equal(expectedOrder, sentFields);
        Assert.Equal(2, channel.SaveSendCount);
    }

    [Fact]
    public void UncertainWriteIntent_RefusedNoResend()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = ImmediateChannel();
        var journal = new MemoryJournalStore();
        (GroupTrialOperation _, GroupTrialPlan plan) = Previewed(channel, GroupTrialKind.Group1, journal);
        GroupTrialMarker marker = plan.ToMarker();
        journal.Append(new DeferredTrialJournalEntry(
            1, "ENTRY_VALIDATED", marker.PlanHash, Guid.NewGuid().ToString(), "entry=FreshBaseline", DateTime.UtcNow.ToString("O")));
        journal.Append(new DeferredTrialJournalEntry(
            2, "INTENT_WRITE", marker.PlanHash, Guid.NewGuid().ToString(),
            "transition=PolePairs[0] 15->16", DateTime.UtcNow.ToString("O")));

        var resumeOp = new GroupTrialOperation(
            channel, new FirmwareCompatibility(), _ => journal, resumeMarker: marker);
        GroupTrialResult validation = resumeOp.ValidateEntry();

        Assert.False(validation.Completed);
        Assert.Equal("uncertain-write", validation.Stage);
        Assert.Equal(GroupTrialStage.Stopped, resumeOp.CurrentStage);
        Assert.Empty(channel.SentReports);
        Assert.Equal(0, channel.SaveSendCount);
    }

    [Fact]
    public async Task DriverGroup1_FullFakeCycle_RemovesMarkerOnCompletedOnly()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-group-" + Guid.NewGuid().ToString("N"));
        try
        {
            string markerPath = Path.Combine(dir, "group-marker.json");
            DeferredApplyOperationTests.DeferredFakeChannel channel = ImmediateChannel();
            channel.ForceVisible = 0;
            channel.ForceFlash = 0;
            var journal = new MemoryJournalStore();
            var prompts = new DeferredApplyOperationTests.FakeDeferredPrompts(channel);
            var driver = new GroupTrialSessionDriver(
                channel, new FirmwareCompatibility(),
                () =>
                {
                    channel.ReconnectAsNewGeneration();
                    return Task.FromResult<IFFBeastChannel>(channel);
                },
                prompts,
                new FileGroupTrialMarkerStore(markerPath),
                _ => journal);

            int exit = await driver.RunAsync(GroupTrialKind.Group1);

            Assert.Equal(0, exit);
            Assert.Null(new FileGroupTrialMarkerStore(markerPath).Load());
            Assert.Equal(2, channel.SaveSendCount);
            Assert.Equal(15, channel.PolePairsVisible);
            Assert.Equal(4096, channel.CprVisible);
            Assert.Contains(journal.Entries, e => e.Kind == "COMPLETED");
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task DriverGroup1_ReopenUnconfirmedRelease_StopsAndLatchesLockout()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-group-" + Guid.NewGuid().ToString("N"));
        try
        {
            string markerPath = Path.Combine(dir, "group-marker.json");
            DeferredApplyOperationTests.DeferredFakeChannel channel = ImmediateChannel();
            channel.ForceVisible = 0;
            channel.ForceFlash = 0;
            channel.PhysicalCloseCompletionOverride = Task.FromException(new IOException("simulated unconfirmed release"));
            bool factoryCalled = false;
            var journal = new MemoryJournalStore();
            var prompts = new DeferredApplyOperationTests.FakeDeferredPrompts(channel);
            var driver = new GroupTrialSessionDriver(
                channel, new FirmwareCompatibility(),
                () =>
                {
                    factoryCalled = true;
                    channel.ReconnectAsNewGeneration();
                    return Task.FromResult<IFFBeastChannel>(channel);
                },
                prompts,
                new FileGroupTrialMarkerStore(markerPath),
                _ => journal);

            int exit = await driver.RunAsync(GroupTrialKind.Group1);

            Assert.NotEqual(0, exit);
            Assert.False(factoryCalled);
            Assert.True(ProcessWriteLockout.IsLatched);
            Assert.Equal(WriteLockoutReason.PhysicalReleaseUnconfirmed, ProcessWriteLockout.Reason);
            Assert.Contains(prompts.Lines, line => line.Contains("Physical release", StringComparison.Ordinal));
            Assert.NotNull(new FileGroupTrialMarkerStore(markerPath).Load());
            Assert.Equal(1, channel.SaveSendCount);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Group2Short_FullSuccess_NoExtensionMode()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = ImmediateChannel();
        var journal = new MemoryJournalStore();
        (GroupTrialOperation op, GroupTrialPlan plan) = Previewed(channel, GroupTrialKind.Group2Short, journal);
        Assert.Equal(4, plan.Transitions.Count);
        Assert.DoesNotContain(plan.Transitions, t => t.Field == FieldId.ExtensionMode);

        WriteAll(op, plan);
        DeferredSaveReceipt save = SaveOk(op, plan);
        BootAndPowerOk(op, plan, save, channel);
        RestoreAllAndSave2(op, plan, channel);

        byte[] sentFields = [.. channel.SentReports.Select(r => r[2])];
        byte[] expectedOrder =
        [
            (byte)FieldId.BrakingLimit, (byte)FieldId.IntegratedSpringStrength,
            (byte)FieldId.EncoderDirection, (byte)FieldId.ForceDirection,
            (byte)FieldId.ForceDirection, (byte)FieldId.EncoderDirection,
            (byte)FieldId.IntegratedSpringStrength, (byte)FieldId.BrakingLimit,
        ];
        Assert.Equal(expectedOrder, sentFields);
        Assert.Equal(0, channel.ExtensionModeVisible);
        Assert.Equal(30, channel.BrakingVisible);
    }

    [Fact]
    public async Task GroupRecover_RemovesMarkerOnlyAfterPowerConfirmAndBaselineMatch()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-group-recover-" + Guid.NewGuid().ToString("N"));
        try
        {
            string markerPath = Path.Combine(dir, "group-marker.json");
            var store = new FileGroupTrialMarkerStore(markerPath);
            DeferredApplyOperationTests.DeferredFakeChannel origin = ImmediateChannel();
            (_, GroupTrialPlan plan) = Previewed(origin, GroupTrialKind.Group1, new MemoryJournalStore());
            Assert.True(store.TryCreate(plan.ToMarker()));

            // No power-off confirmation: refused before any capture, marker preserved.
            var channelNo = new DeferredApplyOperationTests.DeferredFakeChannel();
            var driverNo = new GroupTrialSessionDriver(
                channelNo, new FirmwareCompatibility(),
                () => Task.FromResult<IFFBeastChannel>(channelNo),
                new DeferredApplyOperationTests.FakeDeferredPrompts(channelNo) { PowerCycleAnswer = false },
                store, _ => new MemoryJournalStore());
            Assert.Equal(1, await driverNo.RunRecoverAsync());
            Assert.Equal(0, channelNo.FeatureReadCount);
            Assert.NotNull(store.Load());

            // Wrong state (BrakingLimit differs in RAM and flash): refused, preserved.
            var channelWrong = new DeferredApplyOperationTests.DeferredFakeChannel
            {
                BrakingVisible = 20,
                BrakingFlash = 20,
            };
            var driverWrong = new GroupTrialSessionDriver(
                channelWrong, new FirmwareCompatibility(),
                () => Task.FromResult<IFFBeastChannel>(channelWrong),
                new DeferredApplyOperationTests.FakeDeferredPrompts(channelWrong),
                store, _ => new MemoryJournalStore());
            Assert.Equal(1, await driverWrong.RunRecoverAsync());
            Assert.NotNull(store.Load());

            // Baseline + both confirmations: marker removed.
            var channelOk = new DeferredApplyOperationTests.DeferredFakeChannel();
            var driverOk = new GroupTrialSessionDriver(
                channelOk, new FirmwareCompatibility(),
                () => Task.FromResult<IFFBeastChannel>(channelOk),
                new DeferredApplyOperationTests.FakeDeferredPrompts(channelOk),
                store, _ => new MemoryJournalStore());
            Assert.Equal(0, await driverOk.RunRecoverAsync());
            Assert.Null(store.Load());
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void GroupExt_FullSuccess_AndPreviewRefusesNonZeroBaseline()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = ImmediateChannel();
        channel.ForceVisible = 0;
        channel.ForceFlash = 0;
        var journal = new MemoryJournalStore();
        (GroupTrialOperation op, GroupTrialPlan plan) = Previewed(channel, GroupTrialKind.GroupExt, journal);
        Assert.Single(plan.Transitions);
        Assert.Equal(FieldId.ExtensionMode, plan.Transitions[0].Field);
        Assert.Equal(1, plan.Transitions[0].To);

        WriteAll(op, plan);
        Assert.Equal(1, channel.ExtensionModeVisible);
        DeferredSaveReceipt save = SaveOk(op, plan);
        BootAndPowerOk(op, plan, save, channel);
        Assert.Equal(1, channel.ExtensionModeFlash);
        RestoreAllAndSave2(op, plan, channel);
        Assert.Equal(0, channel.ExtensionModeVisible);
        Assert.Equal(0, channel.ForceVisible);
        Assert.Equal(2, channel.SaveSendCount);

        var wrongBaseline = ImmediateChannel();
        wrongBaseline.ExtensionModeVisible = 1;
        var wrongOp = new GroupTrialOperation(wrongBaseline, new FirmwareCompatibility(), _ => new MemoryJournalStore());
        Assert.Throws<InvalidOperationException>(() => wrongOp.Preview(
            GroupTrialKind.GroupExt, GroupTrialOperation.RequiredSafetyAttestationsFor(GroupTrialKind.GroupExt)));
    }

    [Fact]
    public void GroupMarkerStore_AtomicCreateLoadRemove()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-group-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(dir, "marker.json");
            var store = new FileGroupTrialMarkerStore(path);
            DeferredApplyOperationTests.DeferredFakeChannel channel = ImmediateChannel();
            (_, GroupTrialPlan plan) = Previewed(channel, GroupTrialKind.Group1, new MemoryJournalStore());
            GroupTrialMarker marker = plan.ToMarker();

            Assert.True(store.TryCreate(marker));
            Assert.False(store.TryCreate(marker));
            Assert.True(GroupTrialMarkerGuard.HasBlockingMarker(store, out GroupTrialMarker? loaded));
            Assert.Equal(marker.PlanHash, loaded!.PlanHash);
            Assert.Equal(93, loaded.BaselineValues.Count);
            Assert.False(store.Remove("wrong-hash"));
            Assert.True(store.Remove(marker.PlanHash));
            Assert.Null(store.Load());
            Assert.False(GroupTrialMarkerGuard.HasBlockingMarker(store, out _));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    // ---- E8.5.3 Light trials (fake Light baseline; no PRO evidence is reused) ----

    private static DeferredApplyOperationTests.DeferredFakeChannel LightChannel()
    {
        var channel = ImmediateChannel();
        channel.Registered = false;
        channel.PowerLimitVisible = channel.PowerLimitFlash = 50;
        channel.TotalEffectVisible = channel.TotalEffectFlash = 100;
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        channel.PGainVisible = channel.PGainFlash = 10;
        channel.IGainVisible = channel.IGainFlash = 100;
        channel.DebugTorqueVisible = channel.DebugTorqueFlash = 0;
        channel.DirectXConstantDirectionVisible = channel.DirectXConstantDirectionFlash = -1;
        channel.CalibrationMagnitudeVisible = channel.CalibrationMagnitudeFlash = 5;
        channel.CalibrationSpeedVisible = channel.CalibrationSpeedFlash = 100;
        channel.MotionRangeVisible = channel.MotionRangeFlash = 540;
        channel.BrakingVisible = channel.BrakingFlash = 30;
        channel.PolePairsVisible = channel.PolePairsFlash = 15;
        channel.CprVisible = channel.CprFlash = 4096;
        channel.EncoderDirectionVisible = channel.EncoderDirectionFlash = 1;
        channel.ForceDirectionVisible = channel.ForceDirectionFlash = 1;
        return channel;
    }

    [Fact]
    public void LightPreview_RefusedOnProDevice()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = LightChannel();
        channel.Registered = true;
        var op = new GroupTrialOperation(channel, new FirmwareCompatibility(), _ => new MemoryJournalStore());
        Assert.Throws<InvalidOperationException>(() => op.Preview(
            GroupTrialKind.LightA, GroupTrialOperation.RequiredSafetyAttestationsFor(GroupTrialKind.LightA)));
        Assert.Empty(channel.SentReports);
        Assert.Equal(0, channel.SaveSendCount);
    }

    [Fact]
    public void LightA_FullPersistedCycle_OnFakeLight()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = LightChannel();
        var journal = new MemoryJournalStore();
        (GroupTrialOperation op, GroupTrialPlan plan) = Previewed(channel, GroupTrialKind.LightA, journal);
        Assert.False(plan.IsRegistered);
        Assert.False(plan.IsRamOnly);

        WriteAll(op, plan);
        Assert.Equal(30, channel.PowerLimitVisible);
        Assert.Equal(50, channel.TotalEffectVisible);
        Assert.Equal(3, channel.StaticDampeningVisible);
        Assert.Equal(11, channel.PGainVisible);
        Assert.Equal(110, channel.IGainVisible);

        DeferredSaveReceipt save = SaveOk(op, plan);
        BootAndPowerOk(op, plan, save, channel);
        Assert.Equal(30, channel.PowerLimitFlash);

        RestoreAllAndSave2(op, plan, channel);
        Assert.Equal(50, channel.PowerLimitVisible);
        Assert.Equal(100, channel.TotalEffectVisible);
        Assert.Equal(2, channel.StaticDampeningVisible);
        Assert.Equal(10, channel.PGainVisible);
        Assert.Equal(100, channel.IGainVisible);
        Assert.Equal(2, channel.SaveSendCount);
        Assert.Equal("COMPLETED", journal.Entries[^1].Kind);
    }

    [Fact]
    public void LightM1_FullPersistedCycle_DebugAndCalibrationPersisted()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = LightChannel();
        var journal = new MemoryJournalStore();
        (GroupTrialOperation op, GroupTrialPlan plan) = Previewed(channel, GroupTrialKind.LightM1, journal);
        Assert.False(plan.IsRamOnly);
        Assert.Equal(9, plan.Transitions.Count);
        Assert.DoesNotContain(plan.Transitions, t => t.Field == FieldId.CalibrationSpeed);

        WriteAll(op, plan);
        Assert.Equal(30, channel.PowerLimitVisible);
        Assert.Equal(1, channel.DebugTorqueVisible);
        Assert.Equal(1, channel.DirectXConstantDirectionVisible);
        Assert.Equal(10, channel.CalibrationMagnitudeVisible);
        Assert.Equal(100, channel.CalibrationSpeedVisible); // untouched (excluded)

        DeferredSaveReceipt save = SaveOk(op, plan);
        BootAndPowerOk(op, plan, save, channel);
        Assert.Equal(1, channel.DebugTorqueFlash);
        Assert.Equal(1, channel.DirectXConstantDirectionFlash);

        RestoreAllAndSave2(op, plan, channel);
        Assert.Equal(50, channel.PowerLimitVisible);
        Assert.Equal(30, channel.BrakingVisible);
        Assert.Equal(30, channel.BrakingFlash);
        Assert.Equal(0, channel.DebugTorqueVisible);
        Assert.Equal(2, channel.SaveSendCount);
        Assert.Equal("COMPLETED", journal.Entries[^1].Kind);
    }

    [Fact]
    public void LightB_RamOnlyCycle_NoSaveSent()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = LightChannel();
        var journal = new MemoryJournalStore();
        (GroupTrialOperation op, GroupTrialPlan plan) = Previewed(channel, GroupTrialKind.LightB, journal);
        Assert.True(plan.IsRamOnly);

        WriteAll(op, plan);
        Assert.Equal(1, channel.DebugTorqueVisible);
        GroupTrialResult saveAttempt = op.SaveCommon(plan, Approve(plan.Save1ApprovalHash));
        Assert.False(saveAttempt.Completed);
        Assert.Equal(0, channel.SaveSendCount);

        while (op.CurrentStage is GroupTrialStage.WrittenAwaitingSave or GroupTrialStage.Restoring)
        {
            GroupTrialTransition t = plan.Transitions[plan.Transitions.Count - 1 - op.NextRestoreIndex];
            GroupTrialResult restore = op.RestoreNext(plan, Approve(plan.FieldRestoreHash(t)));
            Assert.True(restore.Completed, restore.Detail);
        }

        Assert.Equal(GroupTrialStage.RestoredAwaitingSave2, op.CurrentStage);
        GroupTrialResult done = op.CompleteRamOnly(plan, Approve(plan.RamCompleteHash));
        Assert.True(done.Completed, done.Detail);
        Assert.Equal(GroupTrialStage.Completed, op.CurrentStage);
        Assert.Equal(0, channel.SaveSendCount);
        Assert.Equal(0, channel.DebugTorqueVisible);
        Assert.Equal(-1, channel.DirectXConstantDirectionVisible);
        Assert.Equal(30, channel.BrakingVisible);
        Assert.Equal(5, channel.CalibrationMagnitudeVisible);
        Assert.Equal(100, channel.CalibrationSpeedVisible);
        Assert.Equal("COMPLETED", journal.Entries[^1].Kind);
        Assert.Equal("ram-only baseline diff=0", journal.Entries[^1].Detail);
    }

    [Fact]
    public void LightMotionProbe_RamOnly_AndLightMotionPersisted()
    {
        // RAM-only probe 540->1080 then restore, no Save.
        DeferredApplyOperationTests.DeferredFakeChannel probeChannel = LightChannel();
        var probeJournal = new MemoryJournalStore();
        var probeOp = new GroupTrialOperation(probeChannel, new FirmwareCompatibility(), _ => probeJournal);
        GroupTrialPlan probePlan = probeOp.PreviewMotion(1080, ramOnlyProbe: true,
            GroupTrialOperation.RequiredSafetyAttestationsFor(GroupTrialKind.LightMotionProbe));
        Assert.True(probePlan.IsRamOnly);
        WriteAll(probeOp, probePlan);
        Assert.Equal(1080, probeChannel.MotionRangeVisible);
        while (probeOp.CurrentStage is GroupTrialStage.WrittenAwaitingSave or GroupTrialStage.Restoring)
        {
            GroupTrialTransition t = probePlan.Transitions[probePlan.Transitions.Count - 1 - probeOp.NextRestoreIndex];
            Assert.True(probeOp.RestoreNext(probePlan, Approve(probePlan.FieldRestoreHash(t))).Completed);
        }
        Assert.True(probeOp.CompleteRamOnly(probePlan, Approve(probePlan.RamCompleteHash)).Completed);
        Assert.Equal(540, probeChannel.MotionRangeVisible);
        Assert.Equal(0, probeChannel.SaveSendCount);

        // Persisted candidate 540->1080 with one Save pair.
        DeferredApplyOperationTests.DeferredFakeChannel channel = LightChannel();
        var journal = new MemoryJournalStore();
        var op = new GroupTrialOperation(channel, new FirmwareCompatibility(), _ => journal);
        GroupTrialPlan plan = op.PreviewMotion(1080, ramOnlyProbe: false,
            GroupTrialOperation.RequiredSafetyAttestationsFor(GroupTrialKind.LightMotion));
        Assert.False(plan.IsRamOnly);
        WriteAll(op, plan);
        DeferredSaveReceipt save = SaveOk(op, plan);
        BootAndPowerOk(op, plan, save, channel);
        Assert.Equal(1080, channel.MotionRangeFlash);
        RestoreAllAndSave2(op, plan, channel);
        Assert.Equal(540, channel.MotionRangeVisible);
        Assert.Equal(540, channel.MotionRangeFlash);
        Assert.Equal(2, channel.SaveSendCount);
    }

    [Fact]
    public void LightMotion_CandidateValidation()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = LightChannel();
        var op = new GroupTrialOperation(channel, new FirmwareCompatibility(), _ => new MemoryJournalStore());
        Assert.Throws<ArgumentOutOfRangeException>(() => op.PreviewMotion(540, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => op.PreviewMotion(70000, false));
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void RawDynamicDampeningBytes_ExtractedRegardlessOfConfirmation()
    {
        byte[] buffer = ProbeBuffers.Effect(dynamicDampening: 12);
        (byte b14, byte b15, ushort value) = FeatureReportParser.ReadRawDynamicDampeningBytes(buffer);
        Assert.Equal(0x0C, b14);
        Assert.Equal(0x00, b15);
        Assert.Equal(12, value);
        // E12.3 (R2): model parse decodes the fixed layout on every tuple/license.
        FFBeast.Core.Models.EffectSettings parsed = FeatureReportParser.ParseEffect(buffer);
        Assert.Equal(12, parsed.DynamicDampeningStrength);
    }
}
