using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

/// <summary>
/// E8.5.3 protected group-Save operation tests on a stateful fake channel only.
/// Covers the full successful cycle (write without restore, Save#1, reboot and
/// power-cycle verification on new generations, restore with PowerLimit last,
/// Save#2, final baseline), missing approvals/attestations, write failure,
/// disconnect, device swap, wrong diff and wrong-stage restore. No hardware.
/// </summary>
[Collection("ProcessLockout")]
public sealed class GroupSaveOperationTests
{
    public GroupSaveOperationTests() => ProcessWriteLockout.ResetForTests();

    private static readonly FirmwareVersion V2611 = new(1, 26, 1, 1);

    private static readonly string[] Attestations =
        ["wheel-stationary", "hands-off", "power-reduction-order-acknowledged"];

    private static GroupSaveApproval Approve(string hash) => new(hash, true);

    private static GroupSaveVerificationAttestation Attest() => new(true);

    private static GroupSaveOperation Operation(GroupSaveFakeChannel channel)
        => new(channel, new FirmwareCompatibility([V2611]));

    private static void AssertBaseline(GroupSaveFakeChannel channel)
    {
        Assert.Equal(50, channel.State[FieldId.PowerLimit]);
        Assert.Equal(2, channel.State[FieldId.StaticDampeningStrength]);
        Assert.Equal(0, channel.State[FieldId.DirectXSpringStrength]);
        Assert.Equal(100, channel.State[FieldId.DirectXConstantStrength]);
        Assert.Equal(30, channel.State[FieldId.DirectXPeriodicStrength]);
        Assert.Equal(100, channel.State[FieldId.TotalEffectStrength]);
        Assert.Equal(100, channel.State[FieldId.SoftStopStrength]);
        Assert.Equal(0, channel.State[FieldId.SoftStopDampeningStrength]);
        Assert.Equal(12, channel.State[FieldId.DynamicDampeningStrength]);
        Assert.Equal(0, channel.State[FieldId.PositionSmoothing]);
        Assert.Equal(2, channel.State[FieldId.SpeedBufferSize]);
    }

    private static void AssertTestValues(GroupSaveFakeChannel channel)
    {
        Assert.Equal(30, channel.State[FieldId.PowerLimit]);
        Assert.Equal(3, channel.State[FieldId.StaticDampeningStrength]);
        Assert.Equal(50, channel.State[FieldId.DirectXSpringStrength]);
        Assert.Equal(50, channel.State[FieldId.DirectXConstantStrength]);
        Assert.Equal(60, channel.State[FieldId.DirectXPeriodicStrength]);
        Assert.Equal(50, channel.State[FieldId.TotalEffectStrength]);
        Assert.Equal(50, channel.State[FieldId.SoftStopStrength]);
        Assert.Equal(5, channel.State[FieldId.SoftStopDampeningStrength]);
        Assert.Equal(50, channel.State[FieldId.DynamicDampeningStrength]);
        Assert.Equal(10, channel.State[FieldId.PositionSmoothing]);
        Assert.Equal(4, channel.State[FieldId.SpeedBufferSize]);
    }

    /// <summary>Drives a fresh operation to WrittenAwaitingSave1 and returns the pieces.</summary>
    private static (GroupSaveOperation Op, GroupSavePlan Plan, GroupSaveResult Write)
        WrittenOperation(GroupSaveFakeChannel channel)
    {
        GroupSaveOperation op = Operation(channel);
        GroupSavePlan plan = op.Preview(Attestations);
        GroupSaveResult write = op.WriteGroup(plan, Approve(plan.ApprovalHash));
        Assert.True(write.Completed, write.Detail);
        Assert.Equal(GroupSaveStage.WrittenAwaitingSave1, op.CurrentStage);
        return (op, plan, write);
    }

    private static GroupSaveResult SendSave1Ok(GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult write)
    {
        GroupSaveResult save = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), write.WriteReceipt);
        Assert.True(save.Completed, save.Detail);
        Assert.Equal(FFBeast.Core.Settings.SaveOutcome.SaveSent, save.Save!.Outcome);
        return save;
    }

    private static GroupSaveResult RebootVerifiedOk(
        GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult save1, GroupSaveFakeChannel channel)
    {
        channel.ReconnectAsNewGeneration();
        GroupSaveResult reboot = op.VerifyPersistedAfterSaveReboot(plan, Attest(), save1.SaveReceipt);
        Assert.True(reboot.Completed, reboot.Detail);
        return reboot;
    }

    /// <summary>Drives a fresh operation to PersistedConfirmed (after Save#1 reboot + power cycle).</summary>
    private static (GroupSaveOperation Op, GroupSavePlan Plan, GroupSaveResult Power) PersistedOperation(
        GroupSaveFakeChannel channel)
    {
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult write) = WrittenOperation(channel);
        GroupSaveResult save1 = SendSave1Ok(op, plan, write);
        GroupSaveResult reboot = RebootVerifiedOk(op, plan, save1, channel);
        channel.ReconnectAsNewGeneration();
        GroupSaveResult power = op.VerifyPersistedAfterPowerCycle(plan, Attest(), reboot.PersistedReceipt);
        Assert.True(power.Completed, power.Detail);
        Assert.Equal(GroupSaveStage.PersistedConfirmed, op.CurrentStage);
        return (op, plan, power);
    }

    /// <summary>Drives a fresh operation to RestoredAwaitingSave2.</summary>
    private static (GroupSaveOperation Op, GroupSavePlan Plan, GroupSaveResult Restore) RestoredOperation(
        GroupSaveFakeChannel channel)
    {
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult power) = PersistedOperation(channel);
        GroupSaveResult restore = op.RestoreGroup(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal(GroupSaveStage.RestoredAwaitingSave2, op.CurrentStage);
        return (op, plan, restore);
    }

    /// <summary>Drives a fresh operation to Save2SentAwaitingRebootVerify.</summary>
    private static (GroupSaveOperation Op, GroupSavePlan Plan, GroupSaveResult Save2) Save2SentOperation(
        GroupSaveFakeChannel channel)
    {
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult restore) = RestoredOperation(channel);
        GroupSaveResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.RestoreReceipt);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Equal(2, channel.SaveSendCount);
        return (op, plan, save2);
    }

    [Fact]
    public void FullCycle_WriteNoRestore_Save1RebootPowerCycle_RestorePowerLimitLast_Save2FinalBaseline()
    {
        var channel = new GroupSaveFakeChannel();
        GroupSaveOperation op = Operation(channel);
        GroupSavePlan plan = op.Preview(Attestations);

        Assert.Equal(11, plan.Transitions.Count);
        Assert.Equal(FieldId.PowerLimit, plan.Transitions[0].Field); // PowerLimit first (restored last)
        Assert.Equal(FieldId.SpeedBufferSize, plan.Transitions[^1].Field);
        Assert.NotEqual(plan.ApprovalHash, plan.Save1ApprovalHash);
        Assert.NotEqual(plan.Save1ApprovalHash, plan.Save2ApprovalHash);
        Assert.Equal(GroupSaveStage.Previewed, op.CurrentStage);

        GroupSaveResult write = op.WriteGroup(plan, Approve(plan.ApprovalHash));
        Assert.True(write.Completed, write.Detail);
        Assert.Equal("written-awaiting-save1", write.Stage);
        Assert.Equal(GroupSaveStage.WrittenAwaitingSave1, op.CurrentStage);
        Assert.Equal(11, channel.SentReports.Count);
        Assert.Equal((byte)FieldId.PowerLimit, channel.SentReports[0][2]);
        Assert.Equal(30, channel.SentReports[0][4]);
        AssertTestValues(channel);
        Assert.Equal(0, channel.SaveSendCount);

        GroupSaveResult save1 = SendSave1Ok(op, plan, write);
        Assert.Equal(1, channel.SaveSendCount);
        Assert.Equal(GroupSaveStage.Save1SentAwaitingRebootVerify, op.CurrentStage);

        GroupSaveResult reboot = RebootVerifiedOk(op, plan, save1, channel);
        Assert.Equal("after-save-reboot", reboot.PersistedReceipt!.Kind);
        Assert.Equal(GroupSaveStage.RebootVerifiedAwaitingPowerCycleVerify, op.CurrentStage);

        channel.ReconnectAsNewGeneration();
        GroupSaveResult power = op.VerifyPersistedAfterPowerCycle(plan, Attest(), reboot.PersistedReceipt);
        Assert.True(power.Completed, power.Detail);
        Assert.Equal("after-power-cycle", power.PersistedReceipt!.Kind);
        Assert.Equal(GroupSaveStage.PersistedConfirmed, op.CurrentStage);

        GroupSaveResult restore = op.RestoreGroup(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal(GroupSaveStage.RestoredAwaitingSave2, op.CurrentStage);
        Assert.Equal(22, channel.SentReports.Count);
        // PowerLimit restored last (first write of restore is SpeedBufferSize, last is PowerLimit=50).
        Assert.Equal((byte)FieldId.SpeedBufferSize, channel.SentReports[11][2]);
        Assert.Equal((byte)FieldId.PowerLimit, channel.SentReports[^1][2]);
        Assert.Equal(50, channel.SentReports[^1][4]);
        AssertBaseline(channel);

        GroupSaveResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.RestoreReceipt);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Equal(2, channel.SaveSendCount);
        Assert.Equal(GroupSaveStage.Save2SentAwaitingRebootVerify, op.CurrentStage);

        channel.ReconnectAsNewGeneration();
        GroupSaveResult finalReboot = op.VerifyFinalAfterSaveReboot(plan, Attest(), save2.SaveReceipt);
        Assert.True(finalReboot.Completed, finalReboot.Detail);
        Assert.Equal(GroupSaveStage.RebootVerifiedAwaitingFinalPowerCycleVerify, op.CurrentStage);

        channel.ReconnectAsNewGeneration();
        GroupSaveResult final = op.VerifyFinalAfterPowerCycle(plan, Attest(), finalReboot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.Equal(GroupSaveStage.Completed, op.CurrentStage);
        AssertBaseline(channel);
    }

    [Fact]
    public void Preview_RefusesWhenBaselineDiffersFromAgreedGroup()
    {
        var channel = new GroupSaveFakeChannel();
        channel.State[FieldId.PowerLimit] = 40;
        GroupSaveOperation op = Operation(channel);

        Assert.Throws<InvalidOperationException>(() => op.Preview(Attestations));
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Write_WithoutApprovalOrAttestations_SendsNothing()
    {
        var channel = new GroupSaveFakeChannel();
        GroupSaveOperation op = Operation(channel);
        GroupSavePlan plan = op.Preview(Attestations);

        GroupSaveResult wrongHash = op.WriteGroup(plan, Approve("00"));
        Assert.False(wrongHash.Completed);
        Assert.Equal("owner-approval", wrongHash.Stage);

        GroupSaveResult notConfirmed = op.WriteGroup(plan, new GroupSaveApproval(plan.ApprovalHash, OwnerConfirmed: false));
        Assert.False(notConfirmed.Completed);

        Assert.Empty(channel.SentReports);
        Assert.Equal(GroupSaveStage.Previewed, op.CurrentStage);
        AssertBaseline(channel);

        // Preview without required attestations: write refused, nothing sent.
        var channel2 = new GroupSaveFakeChannel();
        GroupSaveOperation op2 = Operation(channel2);
        GroupSavePlan plan2 = op2.Preview();
        GroupSaveResult refused = op2.WriteGroup(plan2, Approve(plan2.ApprovalHash));
        Assert.False(refused.Completed);
        Assert.Equal("safety-attestation", refused.Stage);
        Assert.Empty(channel2.SentReports);
    }

    [Fact]
    public void Save1_WithoutSeparateApprovalOrBeforeWrite_SendsNothing()
    {
        var channel = new GroupSaveFakeChannel();
        GroupSaveOperation op = Operation(channel);
        GroupSavePlan plan = op.Preview(Attestations);

        GroupSaveResult early = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), null);
        Assert.False(early.Completed);
        Assert.Equal(0, channel.SaveSendCount);

        GroupSaveResult write = op.WriteGroup(plan, Approve(plan.ApprovalHash));
        Assert.True(write.Completed, write.Detail);

        // Plan hash is not the Save#1 stage hash.
        GroupSaveResult reused = op.SendSave1(plan, Approve(plan.ApprovalHash), write.WriteReceipt);
        Assert.False(reused.Completed);
        Assert.Equal("owner-approval", reused.Stage);

        GroupSaveResult noReceipt = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), null);
        Assert.False(noReceipt.Completed);
        Assert.Equal("write-receipt", noReceipt.Stage);

        Assert.Equal(0, channel.SaveSendCount);
        Assert.Equal(GroupSaveStage.WrittenAwaitingSave1, op.CurrentStage);
    }

    [Fact]
    public void Write_ReadbackMismatch_StopsWithoutRestoreOrSave()
    {
        var channel = new GroupSaveFakeChannel { ApplyWrites = false };
        GroupSaveOperation op = Operation(channel);
        GroupSavePlan plan = op.Preview(Attestations);

        GroupSaveResult write = op.WriteGroup(plan, Approve(plan.ApprovalHash));

        Assert.False(write.Completed);
        Assert.Equal("write-group", write.Stage);
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);
        Assert.Single(channel.SentReports); // PowerLimit attempted once, then stop
        Assert.Equal(0, channel.SaveSendCount);

        GroupSaveResult save = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), write.WriteReceipt);
        Assert.False(save.Completed);
        Assert.Equal(0, channel.SaveSendCount);
        Assert.Single(channel.SentReports);
    }

    [Fact]
    public void Write_UnexpectedSiblingDiff_StopsWithoutRestoreOrSave()
    {
        var channel = new GroupSaveFakeChannel();
        channel.AfterWrite = (field, _) =>
        {
            if (field == FieldId.StaticDampeningStrength)
                channel.State[FieldId.TotalEffectStrength] = 999;
        };
        GroupSaveOperation op = Operation(channel);
        GroupSavePlan plan = op.Preview(Attestations);

        GroupSaveResult write = op.WriteGroup(plan, Approve(plan.ApprovalHash));

        Assert.False(write.Completed);
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);
        Assert.Equal(0, channel.SaveSendCount);
        Assert.True(channel.SentReports.Count < 11);
    }

    [Fact]
    public void Write_DisconnectMidGroup_StopsWithoutFurtherSendsOrSave()
    {
        var channel = new GroupSaveFakeChannel();
        channel.AfterWrite = (field, _) =>
        {
            if (field == FieldId.PowerLimit)
                channel.Disconnect();
        };
        GroupSaveOperation op = Operation(channel);
        GroupSavePlan plan = op.Preview(Attestations);

        GroupSaveResult write = op.WriteGroup(plan, Approve(plan.ApprovalHash));

        Assert.False(write.Completed);
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);
        Assert.Single(channel.SentReports);
        Assert.Equal(0, channel.SaveSendCount);
    }

    [Fact]
    public void VerifyAfterReboot_DisconnectedChannel_NoAutoRetry_ExplicitRetryAfterReconnectSucceeds()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult write) = WrittenOperation(channel);
        GroupSaveResult save1 = SendSave1Ok(op, plan, write);

        // Generation changed but channel still down: verification cannot capture.
        channel.BumpGenerationOnly();
        channel.Disconnect();
        GroupSaveResult failed = op.VerifyPersistedAfterSaveReboot(plan, Attest(), save1.SaveReceipt);
        Assert.False(failed.Completed);
        Assert.Equal(GroupSaveStage.Save1SentAwaitingRebootVerify, op.CurrentStage);
        Assert.Equal(11, channel.SentReports.Count);
        Assert.Equal(1, channel.SaveSendCount);

        channel.ReconnectAsNewGeneration();
        GroupSaveResult reboot = op.VerifyPersistedAfterSaveReboot(plan, Attest(), save1.SaveReceipt);
        Assert.True(reboot.Completed, reboot.Detail);
        Assert.Equal(GroupSaveStage.RebootVerifiedAwaitingPowerCycleVerify, op.CurrentStage);
    }

    [Fact]
    public void VerifyAfterReboot_SameGeneration_RefusedTerminalNoRestore()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult write) = WrittenOperation(channel);
        GroupSaveResult save1 = SendSave1Ok(op, plan, write);

        GroupSaveResult verify = op.VerifyPersistedAfterSaveReboot(plan, Attest(), save1.SaveReceipt);

        Assert.False(verify.Completed);
        Assert.Equal("generation", verify.Stage);
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);
        Assert.Equal(11, channel.SentReports.Count);
    }

    [Fact]
    public void VerifyAfterReboot_DeviceSwap_StopsWithoutRestore()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult write) = WrittenOperation(channel);
        GroupSaveResult save1 = SendSave1Ok(op, plan, write);

        channel.ReconnectAsNewGeneration();
        channel.SimulateDeviceSwap();
        GroupSaveResult verify = op.VerifyPersistedAfterSaveReboot(plan, Attest(), save1.SaveReceipt);

        Assert.False(verify.Completed);
        Assert.Equal("verify-persisted", verify.Stage);
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);
        Assert.Equal(11, channel.SentReports.Count); // no restore sends
        Assert.Equal(1, channel.SaveSendCount);
    }

    [Fact]
    public void VerifyAfterReboot_WrongPersistedValue_StopsWithoutRestore()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult write) = WrittenOperation(channel);
        GroupSaveResult save1 = SendSave1Ok(op, plan, write);

        channel.ReconnectAsNewGeneration();
        channel.State[FieldId.StaticDampeningStrength] = 99;
        GroupSaveResult verify = op.VerifyPersistedAfterSaveReboot(plan, Attest(), save1.SaveReceipt);

        Assert.False(verify.Completed);
        Assert.Equal("verify-persisted", verify.Stage);
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);
        Assert.Equal(11, channel.SentReports.Count);
    }

    [Fact]
    public void Restore_BeforePowerCycleConfirmation_RefusedNothingSent()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult write) = WrittenOperation(channel);
        GroupSaveResult save1 = SendSave1Ok(op, plan, write);
        GroupSaveResult reboot = RebootVerifiedOk(op, plan, save1, channel);

        GroupSaveResult restore = op.RestoreGroup(plan, Approve(plan.RestoreApprovalHash), reboot.PersistedReceipt);

        Assert.False(restore.Completed);
        Assert.Equal("stage", restore.Stage);
        Assert.Equal(11, channel.SentReports.Count);
        AssertTestValues(channel);
    }

    [Fact]
    public void FinalRebootVerify_WrongBaselineAfterSave2_Stops()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult write) = WrittenOperation(channel);
        GroupSaveResult save1 = SendSave1Ok(op, plan, write);
        GroupSaveResult reboot = RebootVerifiedOk(op, plan, save1, channel);
        channel.ReconnectAsNewGeneration();
        GroupSaveResult power = op.VerifyPersistedAfterPowerCycle(plan, Attest(), reboot.PersistedReceipt);
        Assert.True(power.Completed, power.Detail);
        GroupSaveResult restore = op.RestoreGroup(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.True(restore.Completed, restore.Detail);
        GroupSaveResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.RestoreReceipt);
        Assert.True(save2.Completed, save2.Detail);

        channel.ReconnectAsNewGeneration();
        channel.State[FieldId.PowerLimit] = 77;
        GroupSaveResult final = op.VerifyFinalAfterSaveReboot(plan, Attest(), save2.SaveReceipt);

        Assert.False(final.Completed);
        Assert.Equal("verify-final", final.Stage);
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);
        Assert.Equal(2, channel.SaveSendCount);
    }

    [Fact]
    public void ExternalChangeBeforeSave1_SaveRefusedNothingSentTerminal()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult write) = WrittenOperation(channel);

        channel.State[FieldId.PowerLimit] = 99; // third-party modification between stages
        GroupSaveResult save = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), write.WriteReceipt);

        Assert.False(save.Completed);
        Assert.Equal("save1-send", save.Stage);
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);
        Assert.Equal(0, channel.SaveSendCount);
    }

    [Fact]
    public void ExternalChangeBeforeSave2_SaveRefusedNothingSentTerminal()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult restore) = RestoredOperation(channel);

        channel.State[FieldId.StaticDampeningStrength] = 9; // third-party modification after restore
        GroupSaveResult save = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.RestoreReceipt);

        Assert.False(save.Completed);
        Assert.Equal("save2-send", save.Stage);
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);
        Assert.Equal(1, channel.SaveSendCount); // only Save#1 ever sent
    }

    [Fact]
    public void GenerationChangedBeforeSave1_RefusedTerminalNothingSent()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult write) = WrittenOperation(channel);

        channel.BumpGenerationOnly();
        GroupSaveResult save = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), write.WriteReceipt);

        Assert.False(save.Completed);
        Assert.Equal("session-binding", save.Stage);
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);
        Assert.Equal(0, channel.SaveSendCount);
    }

    [Fact]
    public async Task ConcurrentSendSave1_ExactlyOneSaveSent()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult write) = WrittenOperation(channel);
        GroupSaveApproval approval = Approve(plan.Save1ApprovalHash);

        GroupSaveResult[] results = await Task.WhenAll(
            Task.Run(() => op.SendSave1(plan, approval, write.WriteReceipt)),
            Task.Run(() => op.SendSave1(plan, approval, write.WriteReceipt)));

        Assert.Single(results, r => r.Completed);
        Assert.Single(results, r => !r.Completed);
        Assert.Equal(1, channel.SaveSendCount);
    }

    [Fact]
    public void BusyGate_WriteAndSave1_RefusedNothingSentThenSucceedsAfterRelease()
    {
        var channel = new GroupSaveFakeChannel();
        GroupSaveOperation op = Operation(channel);
        GroupSavePlan plan = op.Preview(Attestations);

        using (IDisposable? gateLease = ChannelOperationGate.For(channel).TryAcquireLease())
        {
            Assert.NotNull(gateLease);
            GroupSaveResult busyWrite = op.WriteGroup(plan, Approve(plan.ApprovalHash));
            Assert.False(busyWrite.Completed);
            Assert.Equal("busy", busyWrite.Stage);
        }

        Assert.Empty(channel.SentReports);
        Assert.Equal(GroupSaveStage.Previewed, op.CurrentStage);

        GroupSaveResult write = op.WriteGroup(plan, Approve(plan.ApprovalHash));
        Assert.True(write.Completed, write.Detail);

        using (IDisposable? gateLease = ChannelOperationGate.For(channel).TryAcquireLease())
        {
            Assert.NotNull(gateLease);
            GroupSaveResult busySave = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), write.WriteReceipt);
            Assert.False(busySave.Completed);
            Assert.Equal("busy", busySave.Stage);
            Assert.Equal(0, channel.SaveSendCount);
        }

        Assert.Equal(GroupSaveStage.WrittenAwaitingSave1, op.CurrentStage);
        GroupSaveResult save = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), write.WriteReceipt);
        Assert.True(save.Completed, save.Detail);
        Assert.Equal(1, channel.SaveSendCount);
    }

    [Fact]
    public void DeviceSwapBeforeSave1_SaveRefusedNothingSent()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult write) = WrittenOperation(channel);

        channel.SimulateDeviceSwap();
        GroupSaveResult save = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), write.WriteReceipt);

        Assert.False(save.Completed);
        Assert.Equal("save1-send", save.Stage);
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);
        Assert.Equal(0, channel.SaveSendCount);
    }

    [Fact]
    public void DeviceSwapAtRestore_StopsNoRestoreSends()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult power) = PersistedOperation(channel);

        channel.SimulateDeviceSwap();
        GroupSaveResult restore = op.RestoreGroup(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);

        Assert.False(restore.Completed);
        Assert.Equal("device-binding", restore.Stage);
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);
        Assert.Equal(11, channel.SentReports.Count);
    }

    [Fact]
    public void RepeatedSave1AndSave2_AfterSuccess_RefusedNoSecondSend()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult write) = WrittenOperation(channel);
        GroupSaveResult save1 = SendSave1Ok(op, plan, write);
        Assert.Equal(1, channel.SaveSendCount);

        GroupSaveResult repeat1 = op.SendSave1(plan, Approve(plan.Save1ApprovalHash), write.WriteReceipt);
        Assert.False(repeat1.Completed);
        Assert.Equal("stage", repeat1.Stage);
        Assert.Equal(1, channel.SaveSendCount);

        GroupSaveResult reboot = RebootVerifiedOk(op, plan, save1, channel);
        channel.ReconnectAsNewGeneration();
        GroupSaveResult power = op.VerifyPersistedAfterPowerCycle(plan, Attest(), reboot.PersistedReceipt);
        Assert.True(power.Completed, power.Detail);
        GroupSaveResult restore = op.RestoreGroup(plan, Approve(plan.RestoreApprovalHash), power.PersistedReceipt);
        Assert.True(restore.Completed, restore.Detail);
        GroupSaveResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.RestoreReceipt);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Equal(2, channel.SaveSendCount);

        GroupSaveResult repeat2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.RestoreReceipt);
        Assert.False(repeat2.Completed);
        Assert.Equal("stage", repeat2.Stage);
        Assert.Equal(2, channel.SaveSendCount);
    }

    [Fact]
    public void ReusedStageApproval_Save1HashForSave2Refused()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult restore) = RestoredOperation(channel);

        GroupSaveResult reused = op.SendSave2(plan, Approve(plan.Save1ApprovalHash), restore.RestoreReceipt);
        Assert.False(reused.Completed);
        Assert.Equal("owner-approval", reused.Stage);
        Assert.Equal(1, channel.SaveSendCount);
        Assert.Equal(GroupSaveStage.RestoredAwaitingSave2, op.CurrentStage);

        GroupSaveResult save2 = op.SendSave2(plan, Approve(plan.Save2ApprovalHash), restore.RestoreReceipt);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Equal(2, channel.SaveSendCount);
    }

    [Fact]
    public void PreviewReset_UnfinishedOperationForbidden_RePreviewWhenPreviewedAllowed()
    {
        var channel = new GroupSaveFakeChannel();
        GroupSaveOperation op = Operation(channel);
        GroupSavePlan first = op.Preview(Attestations);
        GroupSavePlan second = op.Preview(Attestations); // still Previewed: nothing sent yet, allowed
        Assert.Equal(GroupSaveStage.Previewed, op.CurrentStage);
        Assert.Equal(first.PreviewGeneration, second.PreviewGeneration);

        GroupSaveResult write = op.WriteGroup(second, Approve(second.ApprovalHash));
        Assert.True(write.Completed, write.Detail);

        Assert.Throws<InvalidOperationException>(() => op.Preview(Attestations));
        Assert.Equal(GroupSaveStage.WrittenAwaitingSave1, op.CurrentStage);
        Assert.Equal(11, channel.SentReports.Count);

        // Also forbidden at RestoredAwaitingSave2 (flash still holds test values).
        var channel2 = new GroupSaveFakeChannel();
        (GroupSaveOperation op2, _, _) = RestoredOperation(channel2);
        Assert.Throws<InvalidOperationException>(() => op2.Preview(Attestations));
        Assert.Equal(GroupSaveStage.RestoredAwaitingSave2, op2.CurrentStage);
    }

    [Fact]
    public void FinalPowerCycle_WithoutSeparateConfirmationRefused_AndWithoutGenerationChangeTerminal()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult save2) = Save2SentOperation(channel);

        GroupSaveResult noAttestReboot = op.VerifyFinalAfterSaveReboot(
            plan, new GroupSaveVerificationAttestation(false), save2.SaveReceipt);
        Assert.False(noAttestReboot.Completed);
        Assert.Equal("attestation", noAttestReboot.Stage);
        Assert.Equal(GroupSaveStage.Save2SentAwaitingRebootVerify, op.CurrentStage);

        channel.ReconnectAsNewGeneration();
        GroupSaveResult reboot = op.VerifyFinalAfterSaveReboot(plan, Attest(), save2.SaveReceipt);
        Assert.True(reboot.Completed, reboot.Detail);
        Assert.Equal(GroupSaveStage.RebootVerifiedAwaitingFinalPowerCycleVerify, op.CurrentStage);
        Assert.NotEqual(GroupSaveStage.Completed, op.CurrentStage);

        GroupSaveResult noAttestPower = op.VerifyFinalAfterPowerCycle(
            plan, new GroupSaveVerificationAttestation(false), reboot.PersistedReceipt);
        Assert.False(noAttestPower.Completed);
        Assert.Equal("attestation", noAttestPower.Stage);
        Assert.Equal(GroupSaveStage.RebootVerifiedAwaitingFinalPowerCycleVerify, op.CurrentStage);

        // Confirmed in words but no new generation (e.g. USB reconnect alone is not
        // treated as a power cycle; the caller must actually power-cycle and reconnect).
        GroupSaveResult sameGen = op.VerifyFinalAfterPowerCycle(plan, Attest(), reboot.PersistedReceipt);
        Assert.False(sameGen.Completed);
        Assert.Equal("generation", sameGen.Stage);
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);
    }

    [Fact]
    public void AttachChannel_WrongCandidateSameGenerationAndWrongStageRefused_ValidAttachVerifies()
    {
        var channel = new GroupSaveFakeChannel();
        GroupSaveOperation op = Operation(channel);
        GroupSavePlan plan = op.Preview(Attestations);

        var other = new GroupSaveFakeChannel();
        Assert.Throws<InvalidOperationException>(() => op.AttachChannel(other)); // Previewed stage

        GroupSaveResult write = op.WriteGroup(plan, Approve(plan.ApprovalHash));
        Assert.True(write.Completed, write.Detail);
        GroupSaveResult save1 = SendSave1Ok(op, plan, write);

        var badCandidateChannel = new GroupSaveFakeChannel(ProbeBuffers.Candidate(usagePage: 0x1234));
        Assert.Throws<ArgumentException>(() => op.AttachChannel(badCandidateChannel));

        Assert.Throws<ArgumentException>(() => op.AttachChannel(channel)); // same generation/instance

        var reconnected = new GroupSaveFakeChannel();
        foreach ((FieldId field, long value) in channel.State)
            reconnected.State[field] = value;
        op.AttachChannel(reconnected);

        GroupSaveResult reboot = op.VerifyPersistedAfterSaveReboot(plan, Attest(), save1.SaveReceipt);
        Assert.True(reboot.Completed, reboot.Detail);
        Assert.Equal(GroupSaveStage.RebootVerifiedAwaitingPowerCycleVerify, op.CurrentStage);
    }

    [Fact]
    public void Preview_FromStoppedForbidden()
    {
        var channel = new GroupSaveFakeChannel { ApplyWrites = false };
        GroupSaveOperation op = Operation(channel);
        GroupSavePlan plan = op.Preview(Attestations);
        GroupSaveResult write = op.WriteGroup(plan, Approve(plan.ApprovalHash));
        Assert.False(write.Completed);
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);

        // Same instance can never relaunch from Stopped with unconfirmed flash state.
        Assert.Throws<InvalidOperationException>(() => op.Preview(Attestations));
        Assert.Equal(GroupSaveStage.Stopped, op.CurrentStage);
    }

    [Fact]
    public void AttachChannel_GenerationSeenEarlierRefused()
    {
        var channel = new GroupSaveFakeChannel();
        (GroupSaveOperation op, GroupSavePlan plan, GroupSaveResult write) = WrittenOperation(channel);
        GroupSaveResult save1 = SendSave1Ok(op, plan, write);

        var second = new GroupSaveFakeChannel();
        Guid secondGeneration = second.SessionGeneration;
        foreach ((FieldId field, long value) in channel.State)
            second.State[field] = value;
        op.AttachChannel(second);

        var recycled = new GroupSaveFakeChannel();
        recycled.ForceGeneration(secondGeneration); // generation already seen by this operation
        Assert.Throws<ArgumentException>(() => op.AttachChannel(recycled));
    }

    [Fact]
    public async Task Driver_FullScenarioFakeTransport_CompletesWithPerStageApprovals()
    {
        var channel = new GroupSaveFakeChannel();
        var prompts = new FakeGroupSavePrompts();
        var driver = new GroupSaveSessionDriver(
            channel,
            new FirmwareCompatibility([V2611]),
            () =>
            {
                channel.ReconnectAsNewGeneration();
                return Task.FromResult<IFFBeastChannel>(channel);
            },
            prompts);

        int exit = await driver.RunAsync();

        Assert.Equal(0, exit);
        Assert.Equal(2, channel.SaveSendCount);
        Assert.Equal(22, channel.SentReports.Count);
        AssertBaseline(channel);
        Assert.Contains(prompts.Lines, l => l.Contains("PowerLimit[0] 50->30"));
        Assert.Contains(prompts.Lines, l => l.Contains("full diff vs baseline (after write): 11 field(s)"));
        Assert.Contains(prompts.Lines, l => l.Contains("full diff vs baseline (after restore): 0 field(s)"));
        Assert.Contains(prompts.ApprovalStages, s => s == "write");
        Assert.Contains(prompts.ApprovalStages, s => s == "Save#1");
        Assert.Contains(prompts.ApprovalStages, s => s == "restore");
        Assert.Contains(prompts.ApprovalStages, s => s == "Save#2");
        Assert.Equal(2, prompts.PowerCycleConfirmations);
        Assert.Equal(2, prompts.ReconnectConfirmations);
    }

    [Fact]
    public async Task Driver_WrongSave1Approval_StopsAfterWriteNothingFurtherSent()
    {
        var channel = new GroupSaveFakeChannel();
        var prompts = new FakeGroupSavePrompts { RejectStageLabel = "Save#1" };
        var driver = new GroupSaveSessionDriver(
            channel,
            new FirmwareCompatibility([V2611]),
            () =>
            {
                channel.ReconnectAsNewGeneration();
                return Task.FromResult<IFFBeastChannel>(channel);
            },
            prompts);

        int exit = await driver.RunAsync();

        Assert.Equal(2, exit);
        Assert.Equal(11, channel.SentReports.Count); // write happened, Save#1 never sent
        Assert.Equal(0, channel.SaveSendCount);
    }

    [Fact]
    public async Task Driver_NoSafetyAttestation_NothingSent()
    {
        var channel = new GroupSaveFakeChannel();
        var prompts = new FakeGroupSavePrompts { Safety = false };
        var driver = new GroupSaveSessionDriver(
            channel,
            new FirmwareCompatibility([V2611]),
            () => Task.FromResult<IFFBeastChannel>(channel),
            prompts);

        int exit = await driver.RunAsync();

        Assert.Equal(2, exit);
        Assert.Empty(channel.SentReports);
        Assert.Equal(0, channel.SaveSendCount);
    }

    private sealed class FakeGroupSavePrompts : IGroupSavePrompts
    {
        public List<string> Lines { get; } = [];
        public List<string> ApprovalStages { get; } = [];
        public bool Safety { get; set; } = true;
        public string? RejectStageLabel { get; set; }
        public int ReconnectConfirmations { get; private set; }
        public int PowerCycleConfirmations { get; private set; }

        public void Show(string line) => Lines.Add(line);

        public bool ConfirmSafetyAttestations() => Safety;

        public string? AskStageApproval(string stageLabel, string expectedHash)
        {
            ApprovalStages.Add(stageLabel);
            return RejectStageLabel == stageLabel ? "wrong-hash" : expectedHash;
        }

        public bool ConfirmReconnected(string afterWhat)
        {
            ReconnectConfirmations++;
            Lines.Add($"ConfirmReconnected({afterWhat})");
            return true;
        }

        public bool ConfirmFullPowerCycle(string afterWhat)
        {
            PowerCycleConfirmations++;
            Lines.Add($"ConfirmFullPowerCycle({afterWhat})");
            return true;
        }

        public bool ConfirmRecovery(string message) => false;

        public bool ConfirmResumeEntry(string detectedEntry) => true;
    }

    /// <summary>
    /// Stateful fake channel: feature reads are built from current state, output
    /// writes consume the one-time writer authorization and apply to state, Save
    /// consumes its set authorization. Generation/reconnect/device identity are
    /// controllable for the reboot, power-cycle and swap scenarios.
    /// </summary>
    private sealed class GroupSaveFakeChannel : IFFBeastChannel
    {
        private bool _terminal;

        public GroupSaveFakeChannel(HidDeviceCandidate? candidate = null)
        {
            Candidate = candidate ?? ProbeBuffers.Candidate();
            State[FieldId.PowerLimit] = 50;
            State[FieldId.StaticDampeningStrength] = 2;
            State[FieldId.DirectXSpringStrength] = 0;
            State[FieldId.DirectXConstantStrength] = 100;
            State[FieldId.DirectXPeriodicStrength] = 30;
            State[FieldId.TotalEffectStrength] = 100;
            State[FieldId.SoftStopStrength] = 100;
            State[FieldId.SoftStopDampeningStrength] = 0;
            State[FieldId.DynamicDampeningStrength] = 12;
            State[FieldId.PositionSmoothing] = 0;
            State[FieldId.SpeedBufferSize] = 2;
        }

        public Dictionary<FieldId, long> State { get; } = [];
        public List<byte[]> SentReports { get; } = [];
        public List<byte[]> SentSaveReports { get; } = [];
        public int SaveSendCount { get; private set; }
        public bool ApplyWrites { get; set; } = true;
        public Action<FieldId, long>? AfterWrite { get; set; }
        public uint SerialWord { get; set; } = 0x5EED0001;

        public bool IsConnected { get; private set; } = true;
        public bool IsPoisoned { get; private set; }
        public bool PhysicalReleaseFailed => false;
        public bool HasTerminalDisconnect => _terminal;
        public Guid SessionGeneration { get; private set; } = Guid.NewGuid();
        public Task PhysicalCloseCompletion => Task.CompletedTask;
        public HidDeviceCandidate Candidate { get; }

        public event EventHandler<HidInputReportEventArgs>? InputReceived
        {
            add { }
            remove { }
        }

        public event EventHandler? Disconnected
        {
            add { }
            remove { }
        }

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

        public void SimulateDeviceSwap() => SerialWord = 0x0BAD0002;

        public byte[] GetFeatureReport(byte reportId)
        {
            if (!IsConnected)
                throw new InvalidOperationException("Fake channel: feature read while disconnected.");

            return reportId switch
            {
                FeatureReportParser.FirmwareLicenseReportId =>
                    ProbeBuffers.License(new FirmwareVersion(1, 26, 1, 1), serial1: SerialWord),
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
            buffer[1 + 4] = 10; // PGain default
            buffer[1 + 10] = (byte)State[FieldId.PowerLimit];
            buffer[1 + 12] = (byte)State[FieldId.PositionSmoothing];
            buffer[1 + 13] = (byte)State[FieldId.SpeedBufferSize];
            return buffer;
        }

        private byte[] EffectBuffer()
        {
            byte[] buffer = ProbeBuffers.Effect();
            void U16(int offset, long value)
            {
                buffer[1 + offset] = (byte)value;
                buffer[1 + offset + 1] = (byte)(value >> 8);
            }

            U16(2, State[FieldId.StaticDampeningStrength]);
            U16(4, State[FieldId.SoftStopDampeningStrength]);
            U16(14, State[FieldId.DynamicDampeningStrength]);
            buffer[1 + 6] = (byte)State[FieldId.TotalEffectStrength];
            buffer[1 + 9] = (byte)State[FieldId.SoftStopStrength];
            buffer[1 + 11] = (byte)State[FieldId.DirectXSpringStrength];
            buffer[1 + 12] = (byte)State[FieldId.DirectXConstantStrength];
            buffer[1 + 13] = (byte)State[FieldId.DirectXPeriodicStrength];
            return buffer;
        }

        private static byte[] GpioBuffer()
        {
            byte[] buffer = ProbeBuffers.Gpio();
            buffer[1 + 0] = 0;
            for (int i = 0; i < 10; i++)
                buffer[1 + 1 + i] = 0;
            return buffer;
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

            SentReports.Add(apiBuffer.ToArray());
            if (ApplyWrites && State.ContainsKey(wireField))
                State[wireField] = wireValue;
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

            SentSaveReports.Add(apiBuffer.ToArray());
            SaveSendCount++;
        }

        public void SendGenericCommandReport(ReadOnlySpan<byte> apiBuffer, GenericCommandAuthorization? authorization = null)
            => throw new NotSupportedException("Generic commands are not used by the group Save operation.");

        public void Dispose() => IsConnected = false;
    }
}
