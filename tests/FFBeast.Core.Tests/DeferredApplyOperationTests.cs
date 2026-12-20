using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

/// <summary>
/// E8.5.3 §6 deferred-application tests on a stateful fake channel modelling
/// staged (invisible) writes: Save commits staged to flash and applies at
/// "reboot", a power cycle reloads flash. Covers full applied and not-applied
/// branches for ForceEnabled and PinMode[2], unexpected immediate apply,
/// third-value read-back with lockout, disconnect, device swap, wrong neighbor
/// diff, generation/approval/receipt binding, Preview-reset forbiddance,
/// concurrency, AttachChannel generation uniqueness and the session driver.
/// No hardware is touched.
/// </summary>
[Collection("ProcessWideState")]
public sealed class DeferredApplyOperationTests
{
    public DeferredApplyOperationTests() => ProcessWriteLockout.ResetForTests();

    private static readonly FirmwareVersion V2611 = new(1, 26, 1, 1);

    private static GroupSaveApproval Approve(string hash) => new(hash, true);

    private static GroupSaveVerificationAttestation Attest() => new(true);

    private static DeferredApplyOperation Operation(DeferredFakeChannel channel)
        => new(channel, new FirmwareCompatibility());

    private static (DeferredApplyOperation Op, DeferredApplyPlan Plan) Previewed(
        DeferredFakeChannel channel, DeferredScenario scenario)
    {
        DeferredApplyOperation op = Operation(channel);
        DeferredApplyPlan plan = op.Preview(scenario, DeferredApplyOperation.RequiredSafetyAttestationsFor(scenario));
        Assert.Equal(DeferredApplyStage.Previewed, op.CurrentStage);
        return (op, plan);
    }

    private static DeferredApplyResult WrittenDeferred(
        DeferredFakeChannel channel, DeferredScenario scenario,
        out DeferredApplyOperation op, out DeferredApplyPlan plan)
    {
        (op, plan) = Previewed(channel, scenario);
        DeferredApplyResult write = op.WriteDeferred(plan, Approve(plan.ApprovalHash));
        Assert.True(write.Completed, write.Detail);
        Assert.Equal(SettingsWriteOutcome.DeferredNotApplied, Assert.Single(write.WriteResults).Outcome);
        Assert.Equal(DeferredApplyStage.DeferredWrittenAwaitingSave, op.CurrentStage);
        return write;
    }

    private static DeferredApplyResult Save1Ok(
        DeferredApplyOperation op, DeferredApplyPlan plan, DeferredApplyResult write)
    {
        DeferredApplyResult save = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), write.WriteReceipt);
        Assert.True(save.Completed, save.Detail);
        Assert.Equal(SaveOutcome.SaveSent, save.Save!.Outcome);
        return save;
    }

    private static DeferredApplyResult BootAppliedOk(
        DeferredApplyOperation op, DeferredApplyPlan plan, DeferredApplyResult save1, DeferredFakeChannel channel)
    {
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult boot = op.VerifyAfterSaveBoot(plan, Attest(), save1.SaveReceipt);
        Assert.True(boot.Completed, boot.Detail);
        Assert.Equal("after-save-boot-applied", boot.PersistedReceipt!.Kind);
        return boot;
    }

    private static DeferredApplyResult PowerAppliedOk(
        DeferredApplyOperation op, DeferredApplyPlan plan, DeferredApplyResult boot, DeferredFakeChannel channel)
    {
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult power = op.VerifyAfterPowerCycle(plan, Attest(), boot.PersistedReceipt);
        Assert.True(power.Completed, power.Detail);
        Assert.Equal("after-power-cycle-applied", power.PersistedReceipt!.Kind);
        Assert.Equal(DeferredApplyStage.AppliedConfirmed, op.CurrentStage);
        return power;
    }

    private static DeferredApplyResult DriveToAppliedConfirmed(
        DeferredFakeChannel channel, DeferredScenario scenario,
        out DeferredApplyOperation op, out DeferredApplyPlan plan)
    {
        DeferredApplyResult write = WrittenDeferred(channel, scenario, out op, out plan);
        DeferredApplyResult save1 = Save1Ok(op, plan, write);
        DeferredApplyResult boot = BootAppliedOk(op, plan, save1, channel);
        return PowerAppliedOk(op, plan, boot, channel);
    }

    [Fact]
    public void Force_FullSuccess_DeferredRestore_Save2FinalBaseline()
    {
        var channel = new DeferredFakeChannel();
        DeferredApplyResult power = DriveToAppliedConfirmed(channel, DeferredScenario.ForceEnabled, out var op, out var plan);
        Assert.Equal(0, channel.ForceVisible); // applied value visible after boot/power

        DeferredApplyResult restore = op.RestoreDeferred(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal("deferred", restore.WriteReceipt!.ReadbackClass);
        Assert.Equal(0, channel.ForceVisible); // restore itself deferred: visible still applied value
        Assert.Equal(DeferredApplyStage.RestoredAwaitingSave2, op.CurrentStage);

        DeferredApplyResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.WriteReceipt);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Equal(1, channel.ForceVisible); // Save committed the staged restore
        Assert.Equal(2, channel.SaveSendCount);

        channel.ReconnectAsNewGeneration();
        DeferredApplyResult finalBoot = op.VerifyFinalAfterSave2Boot(plan, Attest(), save2.SaveReceipt);
        Assert.True(finalBoot.Completed, finalBoot.Detail);

        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult final = op.VerifyFinalAfterPowerCycle(plan, Attest(), finalBoot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.Equal(DeferredApplyStage.Completed, op.CurrentStage);
        Assert.Equal(1, channel.ForceVisible);
        Assert.Equal(2, channel.SentReports.Count); // apply packet + restore packet only
    }

    [Fact]
    public void Force_LightFullSuccess_DeferredCycleOnLightTuple()
    {
        var channel = new DeferredFakeChannel { Registered = false };
        DeferredApplyResult power = DriveToAppliedConfirmed(channel, DeferredScenario.ForceEnabled, out var op, out var plan);
        Assert.False(plan.IsRegistered);
        Assert.Equal(0, channel.ForceVisible);

        DeferredApplyResult restore = op.RestoreDeferred(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal("deferred", restore.WriteReceipt!.ReadbackClass);
        Assert.Equal(0, channel.ForceVisible);

        DeferredApplyResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.WriteReceipt);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Equal(1, channel.ForceVisible);
        Assert.Equal(2, channel.SaveSendCount);

        channel.ReconnectAsNewGeneration();
        DeferredApplyResult finalBoot = op.VerifyFinalAfterSave2Boot(plan, Attest(), save2.SaveReceipt);
        Assert.True(finalBoot.Completed, finalBoot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult final = op.VerifyFinalAfterPowerCycle(plan, Attest(), finalBoot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.Equal(DeferredApplyStage.Completed, op.CurrentStage);
        Assert.Equal(2, channel.SentReports.Count);
    }

    [Fact]
    public void ResetCenterOnZ0_LightFullSuccess_ProxyPinMode8()
    {
        var channel = new DeferredFakeChannel { Registered = false };
        DeferredApplyResult power = DriveToAppliedConfirmed(channel, DeferredScenario.ResetCenterOnZ0, out var op, out var plan);
        Assert.False(plan.IsRegistered);
        Assert.Equal(7, channel.PinVisible[8]); // alias proxy applied after Save/boot/power

        DeferredApplyResult restore = op.RestoreDeferred(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal("deferred", restore.WriteReceipt!.ReadbackClass);
        Assert.Equal(7, channel.PinVisible[8]); // restore itself deferred

        DeferredApplyResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.WriteReceipt);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Equal(0, channel.PinVisible[8]);
        Assert.Equal(2, channel.SaveSendCount);

        channel.ReconnectAsNewGeneration();
        DeferredApplyResult finalBoot = op.VerifyFinalAfterSave2Boot(plan, Attest(), save2.SaveReceipt);
        Assert.True(finalBoot.Completed, finalBoot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult final = op.VerifyFinalAfterPowerCycle(plan, Attest(), finalBoot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.Equal(DeferredApplyStage.Completed, op.CurrentStage);
        Assert.All(channel.PinVisible, v => Assert.Equal(0, v));
        Assert.Equal(2, channel.SentReports.Count); // 41 apply packet + 41 restore packet only
    }

    [Fact]
    public void CalibrationSpeed_LightDeferredFullSuccess()
    {
        var channel = new DeferredFakeChannel { Registered = false };
        channel.CalibrationSpeedVisible = channel.CalibrationSpeedFlash = 100;
        DeferredApplyResult power = DriveToAppliedConfirmed(channel, DeferredScenario.CalibrationSpeed, out var op, out var plan);
        Assert.False(plan.IsRegistered);
        Assert.Equal(50, channel.CalibrationSpeedVisible);

        DeferredApplyResult restore = op.RestoreDeferred(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal("deferred", restore.WriteReceipt!.ReadbackClass);
        Assert.Equal(50, channel.CalibrationSpeedVisible); // restore itself deferred

        DeferredApplyResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.WriteReceipt);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Equal(100, channel.CalibrationSpeedVisible);
        Assert.Equal(2, channel.SaveSendCount);

        channel.ReconnectAsNewGeneration();
        DeferredApplyResult finalBoot = op.VerifyFinalAfterSave2Boot(plan, Attest(), save2.SaveReceipt);
        Assert.True(finalBoot.Completed, finalBoot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult final = op.VerifyFinalAfterPowerCycle(plan, Attest(), finalBoot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.Equal(DeferredApplyStage.Completed, op.CurrentStage);
        Assert.Equal(100, channel.CalibrationSpeedVisible);
        Assert.Equal(100, channel.CalibrationSpeedFlash);
    }

    [Fact]
    public void PinMode_FullSuccess_ImmediateRestore_Save2WrongApprovalRefusedFirst()
    {
        var channel = new DeferredFakeChannel();
        DeferredApplyResult power = DriveToAppliedConfirmed(channel, DeferredScenario.PinMode, out var op, out var plan);
        Assert.Equal(1, channel.PinVisible[2]);

        channel.Behavior = DeferredFakeChannel.WriteBehavior.Immediate; // restore applies at once
        DeferredApplyResult restore = op.RestoreDeferred(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal("applied", restore.WriteReceipt!.ReadbackClass);
        Assert.Equal(0, channel.PinVisible[2]);

        DeferredApplyResult wrongSave2 = op.SendSave2(plan, Approve(plan.Save1ApprovalHash), restore.WriteReceipt);
        Assert.False(wrongSave2.Completed);
        Assert.Equal("owner-approval", wrongSave2.Stage);
        Assert.Equal(1, channel.SaveSendCount);
        Assert.Equal(DeferredApplyStage.RestoredAwaitingSave2, op.CurrentStage);

        DeferredApplyResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.WriteReceipt);
        Assert.True(save2.Completed, save2.Detail);

        channel.ReconnectAsNewGeneration();
        DeferredApplyResult finalBoot = op.VerifyFinalAfterSave2Boot(plan, Attest(), save2.SaveReceipt);
        Assert.True(finalBoot.Completed, finalBoot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult final = op.VerifyFinalAfterPowerCycle(plan, Attest(), finalBoot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.Equal(DeferredApplyStage.Completed, op.CurrentStage);
        Assert.All(channel.PinVisible, v => Assert.Equal(0, v));
        Assert.Equal(0, channel.ExtensionModeVisible);
    }

    [Fact]
    public void Force_NotAppliedBranch_ConcludesAfterPowerCycleWithoutRestore()
    {
        var channel = new DeferredFakeChannel { SaveDoesNotPersist = true };
        DeferredApplyResult write = WrittenDeferred(channel, DeferredScenario.ForceEnabled, out var op, out var plan);
        DeferredApplyResult save1 = Save1Ok(op, plan, write);

        channel.ReconnectAsNewGeneration();
        DeferredApplyResult boot = op.VerifyAfterSaveBoot(plan, Attest(), save1.SaveReceipt);
        Assert.True(boot.Completed, boot.Detail);
        Assert.Equal("after-save-boot-not-applied", boot.PersistedReceipt!.Kind);
        Assert.Equal(DeferredApplyStage.BootNotAppliedAwaitingPowerCycleVerify, op.CurrentStage);
        Assert.Equal(1, channel.ForceVisible);

        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult power = op.VerifyAfterPowerCycle(plan, Attest(), boot.PersistedReceipt);
        Assert.True(power.Completed, power.Detail);
        Assert.Equal("after-power-cycle-not-applied", power.PersistedReceipt!.Kind);
        Assert.Equal(DeferredApplyStage.NotAppliedConfirmed, op.CurrentStage);

        DeferredApplyResult restore = op.RestoreDeferred(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.False(restore.Completed);
        Assert.Equal("stage", restore.Stage);
        Assert.Single(channel.SentReports); // no restore packet ever sent
        Assert.Equal(1, channel.SaveSendCount);
    }

    [Fact]
    public void PinMode_NotAppliedBranch_NeighborsUnchanged()
    {
        var channel = new DeferredFakeChannel { SaveDoesNotPersist = true };
        DeferredApplyResult write = WrittenDeferred(channel, DeferredScenario.PinMode, out var op, out var plan);
        DeferredApplyResult save1 = Save1Ok(op, plan, write);

        channel.ReconnectAsNewGeneration();
        DeferredApplyResult boot = op.VerifyAfterSaveBoot(plan, Attest(), save1.SaveReceipt);
        Assert.True(boot.Completed, boot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult power = op.VerifyAfterPowerCycle(plan, Attest(), boot.PersistedReceipt);
        Assert.True(power.Completed, power.Detail);
        Assert.Equal(DeferredApplyStage.NotAppliedConfirmed, op.CurrentStage);
        Assert.All(channel.PinVisible, v => Assert.Equal(0, v));
    }

    [Fact]
    public void InitialImmediateApply_TerminalNoSave()
    {
        var channel = new DeferredFakeChannel { Behavior = DeferredFakeChannel.WriteBehavior.Immediate };
        (DeferredApplyOperation op, DeferredApplyPlan plan) = Previewed(channel, DeferredScenario.ForceEnabled);

        DeferredApplyResult write = op.WriteDeferred(plan, Approve(plan.ApprovalHash));

        Assert.False(write.Completed);
        Assert.Equal("unexpected-apply", write.Stage);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, Assert.Single(write.WriteResults).Outcome);
        Assert.Equal(DeferredApplyStage.Stopped, op.CurrentStage);
        Assert.Equal(0, channel.SaveSendCount);
        Assert.Equal(0, channel.ForceVisible); // applied visibly, but operation stopped without Save
    }

    [Fact]
    public void ThirdValueReadback_TerminalLockoutNoSave()
    {
        var channel = new DeferredFakeChannel { Behavior = DeferredFakeChannel.WriteBehavior.ThirdValue };
        (DeferredApplyOperation op, DeferredApplyPlan plan) = Previewed(channel, DeferredScenario.PinMode);

        DeferredApplyResult write = op.WriteDeferred(plan, Approve(plan.ApprovalHash));

        Assert.False(write.Completed);
        Assert.Equal(SettingsWriteOutcome.ReadbackMismatch, Assert.Single(write.WriteResults).Outcome);
        Assert.Equal(DeferredApplyStage.Stopped, op.CurrentStage);
        Assert.Single(channel.SentReports);
        Assert.Equal(0, channel.SaveSendCount);
    }

    [Fact]
    public void DisconnectAfterSend_TerminalNoSave()
    {
        var channel = new DeferredFakeChannel();
        channel.AfterWrite = (_, _) => channel.Disconnect();
        (DeferredApplyOperation op, DeferredApplyPlan plan) = Previewed(channel, DeferredScenario.ForceEnabled);

        DeferredApplyResult write = op.WriteDeferred(plan, Approve(plan.ApprovalHash));

        Assert.False(write.Completed);
        Assert.Equal(DeferredApplyStage.Stopped, op.CurrentStage);
        Assert.Single(channel.SentReports);
        Assert.Equal(0, channel.SaveSendCount);
    }

    [Fact]
    public void MissingApprovals_WriteAndSave1RefusedNothingSent()
    {
        var channel = new DeferredFakeChannel();
        (DeferredApplyOperation op, DeferredApplyPlan plan) = Previewed(channel, DeferredScenario.ForceEnabled);

        Assert.False(op.WriteDeferred(plan, Approve("00")).Completed);
        Assert.Empty(channel.SentReports);

        DeferredApplyResult write = op.WriteDeferred(plan, Approve(plan.ApprovalHash));
        Assert.True(write.Completed, write.Detail);

        DeferredApplyResult wrongSave = op.SendSave1(plan, Approve(plan.ApprovalHash), write.WriteReceipt);
        Assert.False(wrongSave.Completed);
        Assert.Equal("owner-approval", wrongSave.Stage);
        Assert.Equal(0, channel.SaveSendCount);
        Assert.Equal(DeferredApplyStage.DeferredWrittenAwaitingSave, op.CurrentStage);

        DeferredApplyResult noReceipt = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), null);
        Assert.False(noReceipt.Completed);
        Assert.Equal("write-receipt", noReceipt.Stage);
    }

    [Fact]
    public void RepeatedSave1AndSave2_RefusedNoSecondSend()
    {
        var channel = new DeferredFakeChannel();
        DeferredApplyResult write = WrittenDeferred(channel, DeferredScenario.ForceEnabled, out var op, out var plan);
        DeferredApplyResult save1 = Save1Ok(op, plan, write);

        DeferredApplyResult repeat = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), write.WriteReceipt);
        Assert.False(repeat.Completed);
        Assert.Equal("stage", repeat.Stage);
        Assert.Equal(1, channel.SaveSendCount);
    }

    [Fact]
    public void BootVerify_WrongNeighborDiff_TerminalNoRestore()
    {
        var channel = new DeferredFakeChannel();
        DeferredApplyResult write = WrittenDeferred(channel, DeferredScenario.ForceEnabled, out var op, out var plan);
        DeferredApplyResult save1 = Save1Ok(op, plan, write);

        channel.ReconnectAsNewGeneration();
        channel.PinVisible[5] = 2; // foreign change appears at boot
        DeferredApplyResult boot = op.VerifyAfterSaveBoot(plan, Attest(), save1.SaveReceipt);

        Assert.False(boot.Completed);
        Assert.Equal(DeferredApplyStage.Stopped, op.CurrentStage);
        Assert.Single(channel.SentReports);
    }

    [Fact]
    public void BootVerify_DeviceSwap_Terminal()
    {
        var channel = new DeferredFakeChannel();
        DeferredApplyResult write = WrittenDeferred(channel, DeferredScenario.ForceEnabled, out var op, out var plan);
        DeferredApplyResult save1 = Save1Ok(op, plan, write);

        channel.ReconnectAsNewGeneration();
        channel.SimulateDeviceSwap();
        DeferredApplyResult boot = op.VerifyAfterSaveBoot(plan, Attest(), save1.SaveReceipt);

        Assert.False(boot.Completed);
        Assert.Equal(DeferredApplyStage.Stopped, op.CurrentStage);
    }

    [Fact]
    public void BootVerify_SameGeneration_Terminal()
    {
        var channel = new DeferredFakeChannel();
        DeferredApplyResult write = WrittenDeferred(channel, DeferredScenario.ForceEnabled, out var op, out var plan);
        DeferredApplyResult save1 = Save1Ok(op, plan, write);

        DeferredApplyResult boot = op.VerifyAfterSaveBoot(plan, Attest(), save1.SaveReceipt);

        Assert.False(boot.Completed);
        Assert.Equal("generation", boot.Stage);
        Assert.Equal(DeferredApplyStage.Stopped, op.CurrentStage);
    }

    [Fact]
    public void PreviewReset_ForbiddenUnfinishedAndStopped_AllowedWhenPreviewed()
    {
        var channel = new DeferredFakeChannel();
        (DeferredApplyOperation op, _) = Previewed(channel, DeferredScenario.ForceEnabled);
        DeferredApplyPlan current = op.Preview(
            DeferredScenario.ForceEnabled, DeferredApplyOperation.RequiredSafetyAttestationsFor(DeferredScenario.ForceEnabled));
        Assert.Equal(DeferredApplyStage.Previewed, op.CurrentStage);

        DeferredApplyResult write = op.WriteDeferred(current, Approve(current.ApprovalHash));
        Assert.True(write.Completed, write.Detail);
        Assert.Throws<InvalidOperationException>(
            () => op.Preview(DeferredScenario.ForceEnabled, DeferredApplyOperation.RequiredSafetyAttestationsFor(DeferredScenario.ForceEnabled)));
        Assert.Equal(DeferredApplyStage.DeferredWrittenAwaitingSave, op.CurrentStage);

        var stoppedChannel = new DeferredFakeChannel { Behavior = DeferredFakeChannel.WriteBehavior.ThirdValue };
        (DeferredApplyOperation op2, DeferredApplyPlan plan2) = Previewed(stoppedChannel, DeferredScenario.PinMode);
        Assert.False(op2.WriteDeferred(plan2, Approve(plan2.ApprovalHash)).Completed);
        Assert.Equal(DeferredApplyStage.Stopped, op2.CurrentStage);
        Assert.Throws<InvalidOperationException>(
            () => op2.Preview(DeferredScenario.PinMode, DeferredApplyOperation.RequiredSafetyAttestationsFor(DeferredScenario.PinMode)));
    }

    [Fact]
    public async Task ConcurrentWriteDeferred_SinglePacketSent()
    {
        var channel = new DeferredFakeChannel();
        (DeferredApplyOperation op, DeferredApplyPlan plan) = Previewed(channel, DeferredScenario.ForceEnabled);
        GroupSaveApproval approval = Approve(plan.ApprovalHash);

        DeferredApplyResult[] results = await Task.WhenAll(
            Task.Run(() => op.WriteDeferred(plan, approval)),
            Task.Run(() => op.WriteDeferred(plan, approval)));

        Assert.Single(results, r => r.Completed);
        Assert.Single(results, r => !r.Completed);
        Assert.Single(channel.SentReports);
        Assert.Equal(0, channel.SaveSendCount);
    }

    [Fact]
    public void BusyGate_WriteRefusedNothingSentThenSucceeds()
    {
        var channel = new DeferredFakeChannel();
        (DeferredApplyOperation op, DeferredApplyPlan plan) = Previewed(channel, DeferredScenario.PinMode);

        using (IDisposable? gateLease = ChannelOperationGate.For(channel).TryAcquireLease())
        {
            Assert.NotNull(gateLease);
            DeferredApplyResult busy = op.WriteDeferred(plan, Approve(plan.ApprovalHash));
            Assert.False(busy.Completed);
            Assert.Equal("busy", busy.Stage);
        }

        Assert.Empty(channel.SentReports);
        Assert.Equal(DeferredApplyStage.Previewed, op.CurrentStage);

        DeferredApplyResult write = op.WriteDeferred(plan, Approve(plan.ApprovalHash));
        Assert.True(write.Completed, write.Detail);
        Assert.Single(channel.SentReports);
    }

    [Fact]
    public void AttachChannel_ValidCopyVerifies_SeenGenerationRefused()
    {
        var channel = new DeferredFakeChannel();
        DeferredApplyResult write = WrittenDeferred(channel, DeferredScenario.ForceEnabled, out var op, out var plan);
        DeferredApplyResult save1 = Save1Ok(op, plan, write);
        Guid previewGeneration = plan.PreviewGeneration;

        var reconnected = new DeferredFakeChannel();
        reconnected.CopyStateFrom(channel);
        op.AttachChannel(reconnected);

        var recycled = new DeferredFakeChannel();
        recycled.ForceGeneration(previewGeneration);
        Assert.Throws<ArgumentException>(() => op.AttachChannel(recycled));

        DeferredApplyResult boot = op.VerifyAfterSaveBoot(plan, Attest(), save1.SaveReceipt);
        Assert.True(boot.Completed, boot.Detail);
    }

    [Fact]
    public async Task Driver_ForceFullScenarioFakeTransport_Completes()
    {
        var channel = new DeferredFakeChannel();
        var prompts = new FakeDeferredPrompts(channel);
        var driver = new DeferredApplySessionDriver(
            channel,
            new FirmwareCompatibility(),
            () =>
            {
                channel.ReconnectAsNewGeneration();
                return Task.FromResult<IFFBeastChannel>(channel);
            },
            prompts);

        int exit = await driver.RunAsync(DeferredScenario.ForceEnabled);

        Assert.Equal(0, exit);
        Assert.Equal(2, channel.SaveSendCount);
        Assert.Equal(2, channel.SentReports.Count);
        Assert.Equal(1, channel.ForceVisible);
        Assert.Equal(2, prompts.PowerCycleConfirmations);
        Assert.Contains(prompts.Lines, l => l.Contains("full diff vs baseline (after deferred write (expected: visible baseline)): 0 field(s)"));
    }

    [Fact]
    public async Task Driver_PinModeNotAppliedFakeTransport_ConcludesWithoutRestore()
    {
        var channel = new DeferredFakeChannel { SaveDoesNotPersist = true };
        var prompts = new FakeDeferredPrompts(channel);
        var driver = new DeferredApplySessionDriver(
            channel,
            new FirmwareCompatibility(),
            () =>
            {
                channel.ReconnectAsNewGeneration();
                return Task.FromResult<IFFBeastChannel>(channel);
            },
            prompts);

        int exit = await driver.RunAsync(DeferredScenario.PinMode);

        Assert.Equal(0, exit);
        Assert.Equal(1, channel.SaveSendCount);
        Assert.Single(channel.SentReports);
        Assert.All(channel.PinVisible, v => Assert.Equal(0, v));
        Assert.Contains(prompts.Lines, l => l.Contains("NOT applied"));
    }

    [Fact]
    public void DeferredSaveSession_RequiresBoundReceipt_MismatchedIntentDeniedNothingSent()
    {
        var channel = new DeferredFakeChannel();
        DeferredApplyResult write = WrittenDeferred(channel, DeferredScenario.ForceEnabled, out var op, out var plan);
        SettingsSnapshot baseline = plan.ToBaselineSnapshot();
        var session = new SettingsSaveSession(channel);

        SaveResult mismatched = session.SendSaveAfterVerifyDeferred(
            baseline, [], [new ExpectedPersistedValue(FieldId.ForceEnabled, 0, 1)], write.WriteReceipt!);
        Assert.Equal(SaveOutcome.Denied, mismatched.Outcome);
        Assert.Equal(0, channel.SaveSendCount);

        SaveResult bound = session.SendSaveAfterVerifyDeferred(
            baseline, [], [new ExpectedPersistedValue(FieldId.ForceEnabled, 0, 0)], write.WriteReceipt!);
        Assert.Equal(SaveOutcome.SaveSent, bound.Outcome);
        Assert.Equal(1, channel.SaveSendCount);
        _ = op;
    }

    [Fact]
    public void OrdinarySaveSet_CannotPersistInvisibleStagedValue()
    {
        var channel = new DeferredFakeChannel();
        DeferredApplyResult write = WrittenDeferred(channel, DeferredScenario.ForceEnabled, out _, out var plan);
        _ = write;

        SaveResult ordinary = new SettingsSaveSession(channel).SendSaveAfterVerifySet(
            plan.ToBaselineSnapshot(), [new ExpectedPersistedValue(FieldId.ForceEnabled, 0, 0)]);

        Assert.NotEqual(SaveOutcome.SaveSent, ordinary.Outcome);
        Assert.Equal(0, channel.SaveSendCount);
    }

    [Fact]
    public void WriterDeferred_DirectionMismatchDeniedBeforeSend()
    {
        var channel = new DeferredFakeChannel();
        SettingsSnapshot snapshot = SettingsSnapshot.CaptureFromChannel(channel);
        var trial = new TrialAdmission("test", V2611, true,
        [
            new AuthorizedWriteTransition(FieldId.ForceEnabled, 0, 1, 0, true), // apply direction but flagged restore
        ]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(), trial);

        SettingsWriteResult result = writer.WriteDeferredForCycle(
            snapshot, FieldId.ForceEnabled, 0, targetValue: 0, isRestore: true, expectedDeferredReadback: 1);

        Assert.Equal(SettingsWriteOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void BootVerify_ClassifiesBySingleSnapshotCapture()
    {
        var channel = new DeferredFakeChannel();
        DeferredApplyResult write = WrittenDeferred(channel, DeferredScenario.PinMode, out var op, out var plan);
        DeferredApplyResult save1 = Save1Ok(op, plan, write);

        channel.ReconnectAsNewGeneration();
        int before = channel.FeatureReadCount;
        DeferredApplyResult boot = op.VerifyAfterSaveBoot(plan, Attest(), save1.SaveReceipt);

        Assert.True(boot.Completed, boot.Detail);
        Assert.Equal(5, channel.FeatureReadCount - before); // exactly one 5-report snapshot
    }

    [Fact]
    public async Task DriverMarker_CrashPreservesMarker_NewSessionBlocked()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-marker-" + Guid.NewGuid().ToString("N"));
        string markerPath = Path.Combine(dir, "marker.json");
        try
        {
            var channel = new DeferredFakeChannel();
            var prompts = new FakeDeferredPrompts(channel) { ThrowOnSave1Approval = true };
            var driver = new DeferredApplySessionDriver(
                channel, new FirmwareCompatibility(),
                () =>
                {
                    channel.ReconnectAsNewGeneration();
                    return Task.FromResult<IFFBeastChannel>(channel);
                },
                prompts, markerStore: new FileDeferredTrialMarkerStore(markerPath));

            await Assert.ThrowsAsync<InvalidOperationException>(() => driver.RunAsync(DeferredScenario.ForceEnabled));
            Assert.Single(channel.SentReports); // deferred write happened before the crash prompt
            Assert.NotNull(new FileDeferredTrialMarkerStore(markerPath).Load());

            var channel2 = new DeferredFakeChannel();
            var prompts2 = new FakeDeferredPrompts(channel2);
            var driver2 = new DeferredApplySessionDriver(
                channel2, new FirmwareCompatibility(),
                () => Task.FromResult<IFFBeastChannel>(channel2),
                prompts2, markerStore: new FileDeferredTrialMarkerStore(markerPath));
            int exit = await driver2.RunAsync(DeferredScenario.ForceEnabled);

            Assert.Equal(1, exit);
            Assert.Empty(channel2.SentReports);
            Assert.Equal(0, channel2.SaveSendCount);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task DriverMarker_RemovedOnlyOnCompletedConclusion()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-marker-" + Guid.NewGuid().ToString("N"));
        string markerPath = Path.Combine(dir, "marker.json");
        try
        {
            var channel = new DeferredFakeChannel();
            var prompts = new FakeDeferredPrompts(channel);
            var driver = new DeferredApplySessionDriver(
                channel, new FirmwareCompatibility(),
                () =>
                {
                    channel.ReconnectAsNewGeneration();
                    return Task.FromResult<IFFBeastChannel>(channel);
                },
                prompts, markerStore: new FileDeferredTrialMarkerStore(markerPath));

            int exit = await driver.RunAsync(DeferredScenario.ForceEnabled);

            Assert.Equal(0, exit);
            Assert.Null(new FileDeferredTrialMarkerStore(markerPath).Load());
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Recover_MatchingBaselineRemovesMarker_WrongStateAndNoConfirmationPreserve()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-marker-" + Guid.NewGuid().ToString("N"));
        string markerPath = Path.Combine(dir, "marker.json");
        try
        {
            var store = new FileDeferredTrialMarkerStore(markerPath);
            var origin = new DeferredFakeChannel();
            (_, DeferredApplyPlan plan) = Previewed(origin, DeferredScenario.ForceEnabled);
            Assert.True(store.TryCreate(DeferredTrialMarker.FromPlan(plan)));
            Assert.False(store.TryCreate(DeferredTrialMarker.FromPlan(plan))); // atomic create-new

            // Owner does not confirm recovery: marker preserved.
            var channelNo = new DeferredFakeChannel();
            var driverNo = new DeferredApplySessionDriver(
                channelNo, new FirmwareCompatibility(),
                () => Task.FromResult<IFFBeastChannel>(channelNo),
                new FakeDeferredPrompts(channelNo) { RecoveryAnswer = false }, markerStore: store);
            Assert.Equal(1, await driverNo.RunRecoverAsync());
            Assert.NotNull(store.Load());

            // Wrong visible state (Force already 0): recovery refused, marker preserved.
            var channelWrong = new DeferredFakeChannel { ForceVisible = 0, ForceFlash = 0 };
            var driverWrong = new DeferredApplySessionDriver(
                channelWrong, new FirmwareCompatibility(),
                () => Task.FromResult<IFFBeastChannel>(channelWrong),
                new FakeDeferredPrompts(channelWrong), markerStore: store);
            Assert.Equal(1, await driverWrong.RunRecoverAsync());
            Assert.NotNull(store.Load());

            // Exact baseline + owner confirmation: marker removed.
            var channelOk = new DeferredFakeChannel();
            var driverOk = new DeferredApplySessionDriver(
                channelOk, new FirmwareCompatibility(),
                () => Task.FromResult<IFFBeastChannel>(channelOk),
                new FakeDeferredPrompts(channelOk), markerStore: store);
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
    public async Task Driver_TerminalBootVerify_NoReconnectRetryLoop()
    {
        var channel = new DeferredFakeChannel();
        var prompts = new FakeDeferredPrompts(channel)
        {
            OnReconnectConfirmed = () => channel.SimulateDeviceSwap(),
        };
        var driver = new DeferredApplySessionDriver(
            channel, new FirmwareCompatibility(),
            () =>
            {
                channel.ReconnectAsNewGeneration();
                return Task.FromResult<IFFBeastChannel>(channel);
            },
            prompts);

        int exit = await driver.RunAsync(DeferredScenario.ForceEnabled);

        Assert.Equal(1, exit);
        Assert.Equal(1, prompts.ReconnectConfirmations); // terminal: no retry loop
        Assert.Equal(1, channel.SaveSendCount);
        Assert.Single(channel.SentReports);
    }

    [Fact]
    public async Task Driver_UnavailableBootVerify_RetriesOnlyAfterOwnerReconnect()
    {
        var channel = new DeferredFakeChannel();
        var prompts = new FakeDeferredPrompts(channel);
        int reopenCount = 0;
        var driver = new DeferredApplySessionDriver(
            channel, new FirmwareCompatibility(),
            () =>
            {
                reopenCount++;
                if (reopenCount == 1)
                {
                    channel.BumpGenerationOnly();
                    channel.Disconnect(); // attached but unavailable for the first verify
                }
                else
                {
                    channel.ReconnectAsNewGeneration();
                }

                return Task.FromResult<IFFBeastChannel>(channel);
            },
            prompts);

        int exit = await driver.RunAsync(DeferredScenario.ForceEnabled);

        Assert.Equal(0, exit);
        Assert.True(prompts.ReconnectConfirmations >= 2);
        Assert.Equal(2, channel.SaveSendCount);
    }

    [Fact]
    public async Task Driver_ReopenUnconfirmedRelease_StopsAndLatchesLockout()
    {
        var channel = new DeferredFakeChannel();
        channel.PhysicalCloseCompletionOverride = Task.FromException(new IOException("simulated unconfirmed release"));
        bool factoryCalled = false;
        var prompts = new FakeDeferredPrompts(channel);
        var driver = new DeferredApplySessionDriver(
            channel, new FirmwareCompatibility(),
            () =>
            {
                factoryCalled = true;
                channel.ReconnectAsNewGeneration();
                return Task.FromResult<IFFBeastChannel>(channel);
            },
            prompts);

        int exit = await driver.RunAsync(DeferredScenario.ForceEnabled);

        Assert.NotEqual(0, exit);
        Assert.False(factoryCalled);
        Assert.True(ProcessWriteLockout.IsLatched);
        Assert.Equal(WriteLockoutReason.PhysicalReleaseUnconfirmed, ProcessWriteLockout.Reason);
        Assert.Contains(prompts.Lines, line => line.Contains("Physical release", StringComparison.Ordinal));
        Assert.Equal(1, channel.SaveSendCount);
    }

    [Fact]
    public void MarkerGuard_BlocksOnPresentOrCorruptMarkerOnly()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-marker-" + Guid.NewGuid().ToString("N"));
        string markerPath = Path.Combine(dir, "marker.json");
        try
        {
            var store = new FileDeferredTrialMarkerStore(markerPath);
            Assert.False(DeferredTrialMarkerGuard.HasBlockingMarker(store, out DeferredTrialMarker? absent));
            Assert.Null(absent);

            var origin = new DeferredFakeChannel();
            (_, DeferredApplyPlan plan) = Previewed(origin, DeferredScenario.ForceEnabled);
            Assert.True(store.TryCreate(DeferredTrialMarker.FromPlan(plan)));
            Assert.True(DeferredTrialMarkerGuard.HasBlockingMarker(store, out DeferredTrialMarker? present));
            Assert.Equal(plan.ApprovalHash, present!.PlanHash);

            File.WriteAllText(markerPath, "not-json{{{");
            Assert.True(DeferredTrialMarkerGuard.HasBlockingMarker(store, out DeferredTrialMarker? corrupt));
            Assert.Null(corrupt); // corrupt marker blocks fail-closed
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Recover_WithoutFullPowerOffConfirmation_BlockedBeforeBaselineCheck()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-marker-" + Guid.NewGuid().ToString("N"));
        string markerPath = Path.Combine(dir, "marker.json");
        try
        {
            var store = new FileDeferredTrialMarkerStore(markerPath);
            var origin = new DeferredFakeChannel();
            (_, DeferredApplyPlan plan) = Previewed(origin, DeferredScenario.ForceEnabled);
            Assert.True(store.TryCreate(DeferredTrialMarker.FromPlan(plan)));

            var channel = new DeferredFakeChannel();
            var prompts = new FakeDeferredPrompts(channel) { PowerCycleAnswer = false };
            var driver = new DeferredApplySessionDriver(
                channel, new FirmwareCompatibility(),
                () => Task.FromResult<IFFBeastChannel>(channel),
                prompts, markerStore: store);

            int exit = await driver.RunRecoverAsync();

            Assert.Equal(1, exit);
            Assert.NotNull(store.Load());
            Assert.Equal(0, channel.FeatureReadCount); // no baseline check before power-off confirmation
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PinReset_FullSuccessDeferredRestore()
    {
        var channel = new DeferredFakeChannel();
        DeferredApplyResult power = DriveToAppliedConfirmed(channel, DeferredScenario.PinModeResetCenter, out var op, out var plan);
        Assert.Equal(7, channel.PinVisible[2]);
        Assert.All(channel.PinVisible.Where((_, i) => i != 2), v => Assert.Equal(0, v));

        DeferredApplyResult restore = op.RestoreDeferred(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal("deferred", restore.WriteReceipt!.ReadbackClass);
        Assert.Equal(7, channel.PinVisible[2]);

        DeferredApplyResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.WriteReceipt);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Equal(0, channel.PinVisible[2]);

        channel.ReconnectAsNewGeneration();
        DeferredApplyResult boot = op.VerifyFinalAfterSave2Boot(plan, Attest(), save2.SaveReceipt);
        Assert.True(boot.Completed, boot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult final = op.VerifyFinalAfterPowerCycle(plan, Attest(), boot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.Equal(DeferredApplyStage.Completed, op.CurrentStage);
        Assert.All(channel.PinVisible, v => Assert.Equal(0, v));
    }

    // E2 bench scenario (PIN8 hardware check executed 2026-12-14): the exact
    // PinMode[7] 0->8 transition through the same deferred/save/restore
    // receipts as the proven idx2 scenarios, now via the generic per-input
    // eligibility (value 8 admitted at idx7 only; separate gate test).
    [Fact]
    public void PinBrakingPwm_FullSuccessDeferredRestore()
    {
        var channel = new DeferredFakeChannel();
        DeferredApplyResult power = DriveToAppliedConfirmed(channel, DeferredScenario.PinModeBrakingPwm, out var op, out var plan);
        Assert.Equal(FieldId.PinMode, plan.Field);
        Assert.Equal(7, plan.Index);
        Assert.Equal(0, plan.From);
        Assert.Equal(8, plan.To);
        Assert.Equal("PIN8-BRAKING-PWM", plan.WaveId);
        Assert.Contains("pin8-no-external-load",
            DeferredApplyOperation.RequiredSafetyAttestationsFor(DeferredScenario.PinModeBrakingPwm));
        Assert.Equal(8, channel.PinVisible[7]);
        Assert.All(channel.PinVisible.Where((_, i) => i != 7), v => Assert.Equal(0, v));

        DeferredApplyResult restore = op.RestoreDeferred(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal("deferred", restore.WriteReceipt!.ReadbackClass);
        Assert.Equal(8, channel.PinVisible[7]); // restore itself deferred

        DeferredApplyResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.WriteReceipt);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Equal(0, channel.PinVisible[7]);
        Assert.Equal(2, channel.SaveSendCount); // exactly one Save per direction

        channel.ReconnectAsNewGeneration();
        DeferredApplyResult boot = op.VerifyFinalAfterSave2Boot(plan, Attest(), save2.SaveReceipt);
        Assert.True(boot.Completed, boot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult final = op.VerifyFinalAfterPowerCycle(plan, Attest(), boot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.Equal(DeferredApplyStage.Completed, op.CurrentStage);
        Assert.All(channel.PinVisible, v => Assert.Equal(0, v));
    }

    [Fact]
    public void PinBrakingPwm_PreviewRefused_WhenPin8NotDisabled()
    {
        var channel = new DeferredFakeChannel();
        channel.PinVisible[7] = 1; // baseline must be Disabled for the exact transition
        DeferredApplyOperation op = Operation(channel);

        Assert.Throws<InvalidOperationException>(() =>
            op.Preview(DeferredScenario.PinModeBrakingPwm,
                DeferredApplyOperation.RequiredSafetyAttestationsFor(DeferredScenario.PinModeBrakingPwm)));
    }

    // E2 review M1: the bench Braking PWM scenario is PRO/tuple-gated at
    // preview — Light (or any other tuple) never reaches a write.
    [Fact]
    public void PinBrakingPwm_PreviewRefused_OnLight()
    {
        var channel = new DeferredFakeChannel { Registered = false };
        DeferredApplyOperation op = Operation(channel);

        Assert.Throws<InvalidOperationException>(() =>
            op.Preview(DeferredScenario.PinModeBrakingPwm,
                DeferredApplyOperation.RequiredSafetyAttestationsFor(DeferredScenario.PinModeBrakingPwm)));
        Assert.Equal(DeferredApplyStage.NotPreviewed, op.CurrentStage);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void PinGeneric_ImmediateApplyBranch_ThenDeferredRestoreCompletes()
    {
        var channel = new DeferredFakeChannel { Behavior = DeferredFakeChannel.WriteBehavior.Immediate };
        (DeferredApplyOperation op, DeferredApplyPlan plan) = Previewed(channel, DeferredScenario.PinMode);

        DeferredApplyResult write = op.WriteDeferred(plan, Approve(plan.ApprovalHash));
        Assert.True(write.Completed, write.Detail);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, Assert.Single(write.WriteResults).Outcome);
        Assert.Equal("applied", write.WriteReceipt!.ReadbackClass);
        Assert.Equal(DeferredApplyStage.ImmediateWrittenAwaitingSave, op.CurrentStage);
        Assert.Equal(1, channel.PinVisible[2]);

        DeferredApplyResult save1 = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), write.WriteReceipt);
        Assert.True(save1.Completed, save1.Detail);
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult boot = op.VerifyAfterSaveBoot(plan, Attest(), save1.SaveReceipt);
        Assert.True(boot.Completed, boot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult power = op.VerifyAfterPowerCycle(plan, Attest(), boot.PersistedReceipt);
        Assert.True(power.Completed, power.Detail);

        channel.Behavior = DeferredFakeChannel.WriteBehavior.Deferred;
        DeferredApplyResult restore = op.RestoreDeferred(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal("deferred", restore.WriteReceipt!.ReadbackClass);

        DeferredApplyResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.WriteReceipt);
        Assert.True(save2.Completed, save2.Detail);
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult finalBoot = op.VerifyFinalAfterSave2Boot(plan, Attest(), save2.SaveReceipt);
        Assert.True(finalBoot.Completed, finalBoot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult final = op.VerifyFinalAfterPowerCycle(plan, Attest(), finalBoot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.All(channel.PinVisible, v => Assert.Equal(0, v));
    }

    [Fact]
    public void PinReset_ImmediateApplyBranch_Completes()
    {
        var channel = new DeferredFakeChannel { Behavior = DeferredFakeChannel.WriteBehavior.Immediate };
        (DeferredApplyOperation op, DeferredApplyPlan plan) = Previewed(channel, DeferredScenario.PinModeResetCenter);

        DeferredApplyResult write = op.WriteDeferred(plan, Approve(plan.ApprovalHash));
        Assert.True(write.Completed, write.Detail);
        Assert.Equal("applied", write.WriteReceipt!.ReadbackClass);
        Assert.Equal(7, channel.PinVisible[2]);

        DeferredApplyResult save1 = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), write.WriteReceipt);
        Assert.True(save1.Completed, save1.Detail);
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult boot = op.VerifyAfterSaveBoot(plan, Attest(), save1.SaveReceipt);
        Assert.True(boot.Completed, boot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult power = op.VerifyAfterPowerCycle(plan, Attest(), boot.PersistedReceipt);
        Assert.True(power.Completed, power.Detail);

        DeferredApplyResult restore = op.RestoreDeferred(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal("applied", restore.WriteReceipt!.ReadbackClass);
        DeferredApplyResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.WriteReceipt);
        Assert.True(save2.Completed, save2.Detail);
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult finalBoot = op.VerifyFinalAfterSave2Boot(plan, Attest(), save2.SaveReceipt);
        Assert.True(finalBoot.Completed, finalBoot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult final = op.VerifyFinalAfterPowerCycle(plan, Attest(), finalBoot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.All(channel.PinVisible, v => Assert.Equal(0, v));
    }

    [Fact]
    public void WriterDeferred_PinModeEligibilityBoundariesDenied()
    {
        var channel = new DeferredFakeChannel();
        SettingsSnapshot snapshot = SettingsSnapshot.CaptureFromChannel(channel);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(),
            new TrialAdmission("test", V2611, true, []));

        SettingsWriteResult direction = writer.WriteDeferredForCycle(
            snapshot, FieldId.PinMode, 2, targetValue: 7, isRestore: true, expectedDeferredReadback: 0);
        Assert.Equal(SettingsWriteOutcome.Denied, direction.Outcome);

        SettingsWriteResult wrongIndex = writer.WriteDeferredForCycle(
            snapshot, FieldId.PinMode, 3, targetValue: 7, isRestore: false, expectedDeferredReadback: 0);
        Assert.Equal(SettingsWriteOutcome.Denied, wrongIndex.Outcome);

        SettingsWriteResult wrongPair = writer.WriteDeferredForCycle(
            snapshot, FieldId.PinMode, 2, targetValue: 0, isRestore: false, expectedDeferredReadback: 7);
        Assert.Equal(SettingsWriteOutcome.Denied, wrongPair.Outcome);

        // E2 bench clause boundaries (idx7): direction flag must match the
        // exact transition, retarget 8->8 is refused, and the clause alone
        // admits nothing without a matching trial transition.
        SettingsWriteResult pin8WrongDirection = writer.WriteDeferredForCycle(
            snapshot, FieldId.PinMode, 7, targetValue: 8, isRestore: true, expectedDeferredReadback: 0);
        Assert.Equal(SettingsWriteOutcome.Denied, pin8WrongDirection.Outcome);

        SettingsWriteResult pin8Retarget = writer.WriteDeferredForCycle(
            snapshot, FieldId.PinMode, 7, targetValue: 8, isRestore: false, expectedDeferredReadback: 8);
        Assert.Equal(SettingsWriteOutcome.Denied, pin8Retarget.Outcome);

        SettingsWriteResult pin8NoTrial = writer.WriteDeferredForCycle(
            snapshot, FieldId.PinMode, 7, targetValue: 8, isRestore: false, expectedDeferredReadback: 0);
        Assert.Equal(SettingsWriteOutcome.Denied, pin8NoTrial.Outcome);

        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void PinGeneric_FullSuccessDeferredRestore()
    {
        var channel = new DeferredFakeChannel();
        DeferredApplyResult power = DriveToAppliedConfirmed(channel, DeferredScenario.PinMode, out var op, out var plan);
        Assert.Equal(1, channel.PinVisible[2]);

        DeferredApplyResult restore = op.RestoreDeferred(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal("deferred", restore.WriteReceipt!.ReadbackClass);

        DeferredApplyResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.WriteReceipt);
        Assert.True(save2.Completed, save2.Detail);
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult boot = op.VerifyFinalAfterSave2Boot(plan, Attest(), save2.SaveReceipt);
        Assert.True(boot.Completed, boot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredApplyResult final = op.VerifyFinalAfterPowerCycle(plan, Attest(), boot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.Equal(DeferredApplyStage.Completed, op.CurrentStage);
        Assert.All(channel.PinVisible, v => Assert.Equal(0, v));
        Assert.Equal(2, channel.SaveSendCount);
    }

    [Fact]
    public async Task Driver_PinResetImmediate_FakeTransportCompletes()
    {
        var channel = new DeferredFakeChannel { Behavior = DeferredFakeChannel.WriteBehavior.Immediate };
        var prompts = new FakeDeferredPrompts(channel);
        var driver = new DeferredApplySessionDriver(
            channel, new FirmwareCompatibility(),
            () =>
            {
                channel.ReconnectAsNewGeneration();
                return Task.FromResult<IFFBeastChannel>(channel);
            },
            prompts);

        int exit = await driver.RunAsync(DeferredScenario.PinModeResetCenter);

        Assert.Equal(0, exit);
        Assert.Equal(2, channel.SaveSendCount);
        Assert.Equal(2, channel.SentReports.Count);
        Assert.All(channel.PinVisible, v => Assert.Equal(0, v));
    }

    internal sealed class FakeDeferredPrompts(DeferredFakeChannel channel) : IGroupSavePrompts
    {
        public List<string> Lines { get; } = [];
        public int ReconnectConfirmations { get; private set; }
        public int PowerCycleConfirmations { get; private set; }

        public void Show(string line) => Lines.Add(line);

        public bool ConfirmSafetyAttestations() => true;

        public bool ThrowOnSave1Approval { get; set; }
        public bool RecoveryAnswer { get; set; } = true;
        public bool PowerCycleAnswer { get; set; } = true;
        public Action? OnReconnectConfirmed { get; set; }

        public string? AskStageApproval(string stageLabel, string expectedHash)
        {
            if (ThrowOnSave1Approval && stageLabel == "Save#1")
                throw new InvalidOperationException("Simulated host crash at Save#1 approval prompt.");
            return expectedHash;
        }

        public bool ConfirmReconnected(string afterWhat)
        {
            ReconnectConfirmations++;
            OnReconnectConfirmed?.Invoke();
            return true;
        }

        public bool ConfirmRecovery(string message) => RecoveryAnswer;

        public bool ConfirmResumeEntry(string detectedEntry) => ResumeEntryAnswer;

        public bool ResumeEntryAnswer { get; set; } = true;

        public bool ConfirmFullPowerCycle(string afterWhat)
        {
            PowerCycleConfirmations++;
            if (!PowerCycleAnswer)
                return false;
            channel.PowerCycle(); // owner physically power-cycles during this prompt
            return true;
        }
    }

    /// <summary>
    /// Stateful deferred fake: writes stage an invisible value (or apply
    /// immediately / third value by mode), Save commits staged to flash and
    /// applies it ("reboot"), a power cycle reloads flash into RAM.
    /// </summary>
    internal sealed class DeferredFakeChannel : IFFBeastChannel
    {
        public enum WriteBehavior
        {
            Deferred,
            Immediate,
            ThirdValue,
        }

        private bool _terminal;

        public DeferredFakeChannel(HidDeviceCandidate? candidate = null)
        {
            Candidate = candidate ?? ProbeBuffers.Candidate();
        }

        public long ForceVisible { get; set; } = 1;
        public long ForceFlash { get; set; } = 1;
        public long[] PinVisible { get; } = new long[10];
        public long[] PinFlash { get; } = new long[10];
        public long ExtensionModeVisible { get; set; }
        private long _extensionModeFlash;

        public long ExtensionModeFlash
        {
            get => _extensionModeFlash;
            set => _extensionModeFlash = value;
        }
        public long PolePairsVisible { get; set; } = 15;
        public long PolePairsFlash { get; set; } = 15;
        public long CprVisible { get; set; } = 4096;
        public long CprFlash { get; set; } = 4096;
        public long BrakingVisible { get; set; } = 30;
        public long BrakingFlash { get; set; } = 30;
        public long IntegratedVisible { get; set; }
        public long IntegratedFlash { get; set; }
        public long EncoderDirectionVisible { get; set; } = 1;
        public long EncoderDirectionFlash { get; set; } = 1;
        public long ForceDirectionVisible { get; set; } = 1;
        public long ForceDirectionFlash { get; set; } = 1;
        // Light-trial fields (defaults intentionally mirror ProbeBuffers defaults so
        // existing PRO tests keep their baseline; Light tests set the Light baseline).
        public bool Registered { get; set; } = true;

        /// <summary>E8.6 post-audit: firmware tuple reported in the license buffer
        /// (unknown-tuple and tuple-mismatch regression tests).</summary>
        public FirmwareVersion FirmwareTuple { get; set; } = new(1, 26, 1, 1);

        /// <summary>E8.6 post-audit: optional hook invoked inside generic sends
        /// (after authorization) for deterministic race control.</summary>
        public Action<byte>? GenericSendHook { get; set; }
        public long PowerLimitVisible { get; set; } = 80;
        public long PowerLimitFlash { get; set; } = 80;
        public long TotalEffectVisible { get; set; } = 80;
        public long TotalEffectFlash { get; set; } = 80;
        public long StaticDampeningVisible { get; set; } = 10;
        public long StaticDampeningFlash { get; set; } = 10;
        public long PGainVisible { get; set; } = 20;
        public long PGainFlash { get; set; } = 20;
        public long IGainVisible { get; set; } = 10;
        public long IGainFlash { get; set; } = 10;
        public long DebugTorqueVisible { get; set; }
        public long DebugTorqueFlash { get; set; }
        public long DirectXConstantDirectionVisible { get; set; } = -1;
        public long DirectXConstantDirectionFlash { get; set; } = -1;
        public long CalibrationMagnitudeVisible { get; set; } = 50;
        public long CalibrationMagnitudeFlash { get; set; } = 50;
        public long CalibrationSpeedVisible { get; set; } = 40;
        public long CalibrationSpeedFlash { get; set; } = 40;
        public long MotionRangeVisible { get; set; } = 900;
        public long MotionRangeFlash { get; set; } = 900;
        private readonly Dictionary<(FieldId Field, int Index), long> _staged = [];

        public WriteBehavior Behavior { get; set; } = WriteBehavior.Deferred;
        public bool SaveDoesNotPersist { get; set; }
        public Action<FieldId, int, long>? BeforeWriteHook { get; set; }
        public Action? SaveSendHook { get; set; }
        public Action<FieldId, long>? AfterWrite { get; set; }
        public uint SerialWord { get; set; } = 0x5EED0001;
        public List<byte[]> SentReports { get; } = [];
        public List<byte[]> SentSaveReports { get; } = [];
        public int SaveSendCount { get; private set; }

        public bool IsConnected { get; private set; } = true;
        public bool IsPoisoned { get; private set; }
        public bool PhysicalReleaseFailed { get; set; }
        public bool HasTerminalDisconnect => _terminal;
        public Guid SessionGeneration { get; private set; } = Guid.NewGuid();
        public Task PhysicalCloseCompletionOverride { get; set; } = Task.CompletedTask;

        public Task PhysicalCloseCompletion => PhysicalCloseCompletionOverride;
        public HidDeviceCandidate Candidate { get; }

        public event EventHandler<HidInputReportEventArgs>? InputReceived
        {
            add { }
            remove { }
        }

        public event EventHandler? Disconnected;

        public void BumpGenerationOnly() => SessionGeneration = Guid.NewGuid();

        public void ForceGeneration(Guid generation) => SessionGeneration = generation;

        public void ReconnectAsNewGeneration()
        {
            SessionGeneration = Guid.NewGuid();
            IsConnected = true;
            IsPoisoned = false;
            _terminal = false;
        }

        public void Disconnect()
        {
            IsConnected = false;
            _terminal = true;
        }

        /// <summary>Fix6-fix2: drops the link and raises <see cref="Disconnected"/>
        /// (session-level expected/unexpected disconnect tests).</summary>
        public void RaiseDisconnected()
        {
            IsConnected = false;
            _terminal = true;
            Disconnected?.Invoke(this, EventArgs.Empty);
        }

        public void SimulateDeviceSwap() => SerialWord = 0x0BAD0002;

        public void SeedStaged(FieldId field, int index, long value) => _staged[(field, index)] = value;

        public void PowerCycle()
        {
            ForceVisible = ForceFlash;
            Array.Copy(PinFlash, PinVisible, PinVisible.Length);
            ExtensionModeVisible = _extensionModeFlash;
            PolePairsVisible = PolePairsFlash;
            CprVisible = CprFlash;
            BrakingVisible = BrakingFlash;
            IntegratedVisible = IntegratedFlash;
            EncoderDirectionVisible = EncoderDirectionFlash;
            ForceDirectionVisible = ForceDirectionFlash;
            PowerLimitVisible = PowerLimitFlash;
            TotalEffectVisible = TotalEffectFlash;
            StaticDampeningVisible = StaticDampeningFlash;
            PGainVisible = PGainFlash;
            IGainVisible = IGainFlash;
            DebugTorqueVisible = DebugTorqueFlash;
            DirectXConstantDirectionVisible = DirectXConstantDirectionFlash;
            CalibrationMagnitudeVisible = CalibrationMagnitudeFlash;
            CalibrationSpeedVisible = CalibrationSpeedFlash;
            MotionRangeVisible = MotionRangeFlash;
            _staged.Clear();
        }

        public void CopyStateFrom(DeferredFakeChannel other)
        {
            ForceVisible = other.ForceVisible;
            ForceFlash = other.ForceFlash;
            Array.Copy(other.PinVisible, PinVisible, PinVisible.Length);
            Array.Copy(other.PinFlash, PinFlash, PinFlash.Length);
            ExtensionModeVisible = other.ExtensionModeVisible;
            _extensionModeFlash = other._extensionModeFlash;
            PolePairsVisible = other.PolePairsVisible;
            PolePairsFlash = other.PolePairsFlash;
            CprVisible = other.CprVisible;
            CprFlash = other.CprFlash;
            BrakingVisible = other.BrakingVisible;
            BrakingFlash = other.BrakingFlash;
            IntegratedVisible = other.IntegratedVisible;
            IntegratedFlash = other.IntegratedFlash;
            EncoderDirectionVisible = other.EncoderDirectionVisible;
            EncoderDirectionFlash = other.EncoderDirectionFlash;
            ForceDirectionVisible = other.ForceDirectionVisible;
            ForceDirectionFlash = other.ForceDirectionFlash;
            Registered = other.Registered;
            PowerLimitVisible = other.PowerLimitVisible; PowerLimitFlash = other.PowerLimitFlash;
            TotalEffectVisible = other.TotalEffectVisible; TotalEffectFlash = other.TotalEffectFlash;
            StaticDampeningVisible = other.StaticDampeningVisible; StaticDampeningFlash = other.StaticDampeningFlash;
            PGainVisible = other.PGainVisible; PGainFlash = other.PGainFlash;
            IGainVisible = other.IGainVisible; IGainFlash = other.IGainFlash;
            DebugTorqueVisible = other.DebugTorqueVisible; DebugTorqueFlash = other.DebugTorqueFlash;
            DirectXConstantDirectionVisible = other.DirectXConstantDirectionVisible;
            DirectXConstantDirectionFlash = other.DirectXConstantDirectionFlash;
            CalibrationMagnitudeVisible = other.CalibrationMagnitudeVisible;
            CalibrationMagnitudeFlash = other.CalibrationMagnitudeFlash;
            CalibrationSpeedVisible = other.CalibrationSpeedVisible; CalibrationSpeedFlash = other.CalibrationSpeedFlash;
            MotionRangeVisible = other.MotionRangeVisible; MotionRangeFlash = other.MotionRangeFlash;
            _staged.Clear();
            foreach ((var k, long v) in other._staged) _staged[k] = v;
            SerialWord = other.SerialWord;
        }

        public int FeatureReadCount { get; private set; }

        public byte[] GetFeatureReport(byte reportId)
        {
            FeatureReadCount++;
            if (!IsConnected)
                throw new InvalidOperationException("Fake channel: feature read while disconnected.");

            return reportId switch
            {
                FeatureReportParser.FirmwareLicenseReportId =>
                    ProbeBuffers.License(FirmwareTuple, serial1: SerialWord, registered: Registered),
                FeatureReportParser.HardwareSettingsReportId => HardwareBuffer(),
                FeatureReportParser.EffectSettingsReportId => EffectBuffer(),
                FeatureReportParser.GpioSettingsReportId => GpioBuffer(),
                FeatureReportParser.AdcSettingsReportId => ProbeBuffers.Adc(),
                _ => throw new ArgumentException($"Unknown report 0x{reportId:X2}."),
            };
        }

        private byte[] HardwareBuffer()
        {
            byte[] buffer = ProbeBuffers.Hardware();
            buffer[1 + 0] = (byte)CprVisible;
            buffer[1 + 1] = (byte)(CprVisible >> 8);
            buffer[1 + 5] = (byte)ForceVisible;
            buffer[1 + 11] = (byte)BrakingVisible;
            buffer[1 + 14] = unchecked((byte)(sbyte)EncoderDirectionVisible);
            buffer[1 + 15] = unchecked((byte)(sbyte)ForceDirectionVisible);
            buffer[1 + 16] = (byte)PolePairsVisible;
            buffer[1 + 2] = (byte)IGainVisible;
            buffer[1 + 3] = (byte)(IGainVisible >> 8);
            buffer[1 + 4] = (byte)PGainVisible;
            buffer[1 + 6] = (byte)DebugTorqueVisible;
            buffer[1 + 8] = (byte)CalibrationMagnitudeVisible;
            buffer[1 + 9] = (byte)CalibrationSpeedVisible;
            buffer[1 + 10] = (byte)PowerLimitVisible;
            return buffer;
        }

        private byte[] EffectBuffer()
        {
            byte[] buffer = ProbeBuffers.Effect();
            buffer[1 + 7] = (byte)IntegratedVisible;
            buffer[1 + 0] = (byte)MotionRangeVisible;
            buffer[1 + 1] = (byte)(MotionRangeVisible >> 8);
            buffer[1 + 2] = (byte)StaticDampeningVisible;
            buffer[1 + 3] = (byte)(StaticDampeningVisible >> 8);
            buffer[1 + 6] = (byte)TotalEffectVisible;
            buffer[1 + 10] = unchecked((byte)(sbyte)DirectXConstantDirectionVisible);
            return buffer;
        }

        private byte[] GpioBuffer()
        {
            byte[] buffer = ProbeBuffers.Gpio();
            buffer[1 + 0] = (byte)ExtensionModeVisible;
            for (int i = 0; i < 10; i++)
                buffer[1 + 1 + i] = (byte)PinVisible[i];
            return buffer;
        }

        private void ApplyVisible(FieldId field, int index, long value)
        {
            switch (field)
            {
                case FieldId.ForceEnabled: ForceVisible = value; break;
                case FieldId.PinMode: PinVisible[index] = value; break;
                case FieldId.ExtensionMode: ExtensionModeVisible = value; break;
                case FieldId.PolePairs: PolePairsVisible = value; break;
                case FieldId.EncoderCPR: CprVisible = value; break;
                case FieldId.BrakingLimit: BrakingVisible = value; break;
                case FieldId.IntegratedSpringStrength: IntegratedVisible = value; break;
                case FieldId.EncoderDirection: EncoderDirectionVisible = value; break;
                case FieldId.ForceDirection: ForceDirectionVisible = value; break;
                case FieldId.PowerLimit: PowerLimitVisible = value; break;
                case FieldId.TotalEffectStrength: TotalEffectVisible = value; break;
                case FieldId.StaticDampeningStrength: StaticDampeningVisible = value; break;
                case FieldId.PGain: PGainVisible = value; break;
                case FieldId.IGain: IGainVisible = value; break;
                case FieldId.DebugTorque: DebugTorqueVisible = value; break;
                case FieldId.DirectXConstantDirection: DirectXConstantDirectionVisible = value; break;
                case FieldId.CalibrationMagnitude: CalibrationMagnitudeVisible = value; break;
                case FieldId.CalibrationSpeed: CalibrationSpeedVisible = value; break;
                case FieldId.MotionRange: MotionRangeVisible = value; break;
                // Light Z0 alias hypothesis: field 41 drives PinMode[8] proxy.
                case FieldId.ResetCenterOnZ0: PinVisible[8] = value == 1 ? 7 : 0; break;
            }
        }

        private void ApplyFlash(FieldId field, int index, long value)
        {
            switch (field)
            {
                case FieldId.ForceEnabled: ForceFlash = value; break;
                case FieldId.PinMode: PinFlash[index] = value; break;
                case FieldId.ExtensionMode: _extensionModeFlash = value; break;
                case FieldId.PolePairs: PolePairsFlash = value; break;
                case FieldId.EncoderCPR: CprFlash = value; break;
                case FieldId.BrakingLimit: BrakingFlash = value; break;
                case FieldId.IntegratedSpringStrength: IntegratedFlash = value; break;
                case FieldId.EncoderDirection: EncoderDirectionFlash = value; break;
                case FieldId.ForceDirection: ForceDirectionFlash = value; break;
                case FieldId.PowerLimit: PowerLimitFlash = value; break;
                case FieldId.TotalEffectStrength: TotalEffectFlash = value; break;
                case FieldId.StaticDampeningStrength: StaticDampeningFlash = value; break;
                case FieldId.PGain: PGainFlash = value; break;
                case FieldId.IGain: IGainFlash = value; break;
                case FieldId.DebugTorque: DebugTorqueFlash = value; break;
                case FieldId.DirectXConstantDirection: DirectXConstantDirectionFlash = value; break;
                case FieldId.CalibrationMagnitude: CalibrationMagnitudeFlash = value; break;
                case FieldId.CalibrationSpeed: CalibrationSpeedFlash = value; break;
                case FieldId.MotionRange: MotionRangeFlash = value; break;
                case FieldId.ResetCenterOnZ0: PinFlash[8] = value == 1 ? 7 : 0; break;
            }
        }

        public void SendOutputReport(ReadOnlySpan<byte> apiBuffer, WriteAuthorization? authorization = null)
        {
            if (!IsConnected)
                throw new InvalidOperationException("Fake channel: send while disconnected.");
            FieldId wireField = (FieldId)apiBuffer[2];
            int wireIndex = apiBuffer[3];
            if (!FieldCatalog.TryGetByWireId(apiBuffer[2], out FieldDescriptor? descriptor) || descriptor is null)
                throw new ArgumentException("Unknown wire field.");
            long wireValue = descriptor.WireType switch
            {
                WireType.UInt8 => apiBuffer[4],
                WireType.Int8 => (sbyte)apiBuffer[4],
                _ => apiBuffer[4] | (apiBuffer[5] << 8),
            };
            if (authorization is null || !authorization.TryConsumeFor(this, wireField, wireIndex, wireValue))
                throw new InvalidOperationException("Fake channel: valid one-time write authorization required.");

            BeforeWriteHook?.Invoke(wireField, wireIndex, wireValue);
            SentReports.Add(apiBuffer.ToArray());
            switch (Behavior)
            {
                case WriteBehavior.Deferred:
                    _staged[(wireField, wireIndex)] = wireValue;
                    break;
                case WriteBehavior.Immediate:
                    ApplyVisible(wireField, wireIndex, wireValue);
                    break;
                case WriteBehavior.ThirdValue:
                    ApplyVisible(wireField, wireIndex, wireValue + 42);
                    break;
            }

            AfterWrite?.Invoke(wireField, wireValue);
        }

        public void SendSaveReport(ReadOnlySpan<byte> apiBuffer, SaveAuthorization? authorization = null)
        {
            if (!IsConnected)
                throw new InvalidOperationException("Fake channel: save while disconnected.");
            bool authorized = authorization is not null
                && (authorization.ExpectedSetHash.Length > 0
                    ? authorization.TryConsumeForSaveSet(this, authorization.ExpectedSetHash)
                    : authorization.TryConsumeForSave(this, authorization.ExpectedStaticDampening));
            if (!authorized)
                throw new InvalidOperationException("Fake channel: valid one-time Save authorization required.");

            SaveSendHook?.Invoke();
            SentSaveReports.Add(apiBuffer.ToArray());
            SaveSendCount++;
            if (_staged.Count > 0)
            {
                if (!SaveDoesNotPersist)
                {
                    foreach (((FieldId Field, int Index) key, long stagedValue) in _staged)
                    {
                        ApplyFlash(key.Field, key.Index, stagedValue);
                        ApplyVisible(key.Field, key.Index, stagedValue);
                    }
                    // Immediate visible edits ride the same Save into flash (device RAM semantics).
                    ForceFlash = ForceVisible;
                    Array.Copy(PinVisible, PinFlash, PinVisible.Length);
                    _extensionModeFlash = ExtensionModeVisible;
                    PolePairsFlash = PolePairsVisible;
                    CprFlash = CprVisible;
                    BrakingFlash = BrakingVisible;
                    IntegratedFlash = IntegratedVisible;
                    EncoderDirectionFlash = EncoderDirectionVisible;
                    ForceDirectionFlash = ForceDirectionVisible;
                    PowerLimitFlash = PowerLimitVisible;
                    TotalEffectFlash = TotalEffectVisible;
                    StaticDampeningFlash = StaticDampeningVisible;
                    PGainFlash = PGainVisible;
                    IGainFlash = IGainVisible;
                    DebugTorqueFlash = DebugTorqueVisible;
                    DirectXConstantDirectionFlash = DirectXConstantDirectionVisible;
                    CalibrationMagnitudeFlash = CalibrationMagnitudeVisible;
                    CalibrationSpeedFlash = CalibrationSpeedVisible;
                    MotionRangeFlash = MotionRangeVisible;
                }
            }
            else if (!SaveDoesNotPersist)
            {
                // No staged value: Save persists the current visible settings.
                ForceFlash = ForceVisible;
                Array.Copy(PinVisible, PinFlash, PinVisible.Length);
                _extensionModeFlash = ExtensionModeVisible;
                PolePairsFlash = PolePairsVisible;
                CprFlash = CprVisible;
                BrakingFlash = BrakingVisible;
                IntegratedFlash = IntegratedVisible;
                EncoderDirectionFlash = EncoderDirectionVisible;
                ForceDirectionFlash = ForceDirectionVisible;
                PowerLimitFlash = PowerLimitVisible;
                TotalEffectFlash = TotalEffectVisible;
                StaticDampeningFlash = StaticDampeningVisible;
                PGainFlash = PGainVisible;
                IGainFlash = IGainVisible;
                DebugTorqueFlash = DebugTorqueVisible;
                DirectXConstantDirectionFlash = DirectXConstantDirectionVisible;
                CalibrationMagnitudeFlash = CalibrationMagnitudeVisible;
                CalibrationSpeedFlash = CalibrationSpeedVisible;
                MotionRangeFlash = MotionRangeVisible;
            }

            _staged.Clear();
        }

        public List<byte> GenericCommands { get; } = [];

        /// <summary>Fix6-fix4 race reproduction: raise Disconnected synchronously
        /// inside the generic send (reader thread beating post-send handling).</summary>
        public bool DisconnectOnGenericSend { get; set; }

        /// <summary>Fix6-fix4: generic send throws (packet not sent).</summary>
        public bool ThrowOnGenericSend { get; set; }

        public void SendGenericCommandReport(ReadOnlySpan<byte> apiBuffer, GenericCommandAuthorization? authorization = null)
        {
            // Fix6-fix3: session ordinary-Reboot tests drive 0x01 through here.
            if (apiBuffer.Length != 65 || apiBuffer[0] != 0xA3 || apiBuffer[1] is not (0x01 or 0x03 or 0x04)
                || apiBuffer[2..].ToArray().Any(b => b != 0))
            {
                throw new ArgumentException("Fake channel: only exact 65-byte generic command reports are supported.");
            }

            if (authorization is null || !authorization.TryConsumeForCommand(this, apiBuffer[1]))
            {
                throw new InvalidOperationException("Fake channel: valid one-time generic command authorization required.");
            }

            GenericSendHook?.Invoke(apiBuffer[1]);

            if (ThrowOnGenericSend)
            {
                if (DisconnectOnGenericSend)
                {
                    RaiseDisconnected();
                }

                throw new InvalidOperationException("Fake channel: generic send failure.");
            }

            GenericCommands.Add(apiBuffer[1]);
            if (DisconnectOnGenericSend)
            {
                RaiseDisconnected();
            }
        }

        public void Dispose() => IsConnected = false;
    }
}
