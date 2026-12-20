using System.Buffers.Binary;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

/// <summary>E7b-0 emulator tests for the protected Save session (no hardware).</summary>
[Collection("ProcessWideState")]
public sealed class SettingsSaveSessionTests
{
    // Per-test instance: guarantee a clean process-wide barrier at each test start.
    public SettingsSaveSessionTests() => ProcessWriteLockout.ResetForTests();

    private static readonly FirmwareVersion Fw2611 = new(1, 26, 1, 1);

    private static byte[] EffectWithStatic(int staticValue)
    {
        byte[] buffer = ProbeBuffers.Effect();
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(1 + 2, 2), (ushort)staticValue);
        return buffer;
    }

    private static void EnqueueSnapshot(ProbeFakeChannel channel, int staticValue, uint serial1 = 0x5EED0001)
    {
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, ProbeBuffers.License(Fw2611, serial1: serial1));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId, ProbeBuffers.Hardware());
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, EffectWithStatic(staticValue));
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, ProbeBuffers.Gpio());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, ProbeBuffers.Adc());
    }

    private static SettingsWriteSession WriteSession(ProbeFakeChannel channel)
        => new(channel,
            new FirmwareCompatibility(),
            WriteTransitionProfile.E6Static);

    [Fact]
    public void SendSaveAfterVerifiedWrite_SendsOnceAndReportsSaveSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        // Captures: original(2), write-fresh(2), write-readback(2->patched 3),
        // save-fresh(2->patched 3)
        for (int i = 0; i < 4; i++)
            EnqueueSnapshot(channel, staticValue: 2);
        var writeSession = new SettingsWriteSession(
            channel,
            new FirmwareCompatibility([new WriteProof(FieldId.StaticDampeningStrength, Fw2611, wasRegistered: true, "E6-0 emulator protocol")]),
            WriteTransitionProfile.E6Static);
        SettingsSnapshot original = writeSession.CaptureSnapshot();
        SettingsWriteResult write = writeSession.WriteFieldAndVerify(original, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, write.Outcome);

        var saveSession = new SettingsSaveSession(channel);
        SaveResult sent = saveSession.SendSaveAfterVerify(original, expectedStatic: 3);

        Assert.Equal(SaveOutcome.SaveSent, sent.Outcome);
        Assert.Single(channel.SentSaveReports);
        Assert.Equal(0xA3, channel.SentSaveReports[0][0]);
        Assert.Equal(0x02, channel.SentSaveReports[0][1]);
        Assert.All(channel.SentSaveReports[0][2..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void SendSave_ExpectedStaticOutsideTrialValues_DeniedAndNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2);
        var saveSession = new SettingsSaveSession(channel);
        SettingsSnapshot original = saveSession.CaptureSnapshot();

        SaveResult result = saveSession.SendSaveAfterVerify(original, expectedStatic: 4);

        Assert.Equal(SaveOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentSaveReports);
    }

    [Fact]
    public void SendAndVerify_OriginalStaticNotTwo_RefusedAndNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        var saveSession = new SettingsSaveSession(channel);
        // Original snapshot whose Static is 3 (not the captured original 2): both paths must refuse.
        SettingsSnapshot wrongOriginal = SettingsSnapshot.CaptureFromBuffers(
            ProbeBuffers.Hardware(), EffectWithStatic(3), ProbeBuffers.Gpio(), ProbeBuffers.Adc(), Fw2611, isRegistered: true);

        SaveResult send = saveSession.SendSaveAfterVerify(wrongOriginal, expectedStatic: 3);
        Assert.Equal(SaveOutcome.Denied, send.Outcome);

        SaveResult verify = saveSession.VerifySavedAfterPowerCycle(wrongOriginal, expectedStatic: 3);
        Assert.Equal(SaveOutcome.Unconfirmed, verify.Outcome);
        Assert.Empty(channel.SentSaveReports);
    }

    [Fact]
    public void Verify_ExpectedStaticOutsideTrialValues_Unconfirmed()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2);
        var saveSession = new SettingsSaveSession(channel);
        SettingsSnapshot original = saveSession.CaptureSnapshot();

        SaveResult result = saveSession.VerifySavedAfterPowerCycle(original, expectedStatic: 4);

        Assert.Equal(SaveOutcome.Unconfirmed, result.Outcome);
    }

    [Fact]
    public void SendSave_WhenDeviceStillAtOriginal_UnconfirmedNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2); // original
        EnqueueSnapshot(channel, staticValue: 2); // fresh: still 2, expected diff 2->3 missing
        var saveSession = new SettingsSaveSession(channel);
        SettingsSnapshot original = saveSession.CaptureSnapshot();

        SaveResult result = saveSession.SendSaveAfterVerify(original, expectedStatic: 3);

        Assert.Equal(SaveOutcome.UnexpectedSettingsDiff, result.Outcome);
        Assert.Empty(channel.SentSaveReports);
    }

    [Fact]
    public void SendSave_OtherFieldAlsoChanged_ReportsUnexpectedDiffAndSendsNothing()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2);
        // fresh capture: static=3 AND periodic differs
        byte[] effect = EffectWithStatic(3);
        effect[1 + 13] = (byte)(effect[1 + 13] + 1);
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, ProbeBuffers.License(Fw2611));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId, ProbeBuffers.Hardware());
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, effect);
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, ProbeBuffers.Gpio());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, ProbeBuffers.Adc());
        var saveSession = new SettingsSaveSession(channel);
        SettingsSnapshot original = saveSession.CaptureSnapshot();

        SaveResult result = saveSession.SendSaveAfterVerify(original, expectedStatic: 3);

        Assert.Equal(SaveOutcome.UnexpectedSettingsDiff, result.Outcome);
        Assert.Empty(channel.SentSaveReports);
    }

    [Fact]
    public void SendSave_DeviceIdentityMismatch_RefusedAndNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2, serial1: 0x11111111); // original identity A
        EnqueueSnapshot(channel, staticValue: 3, serial1: 0x22222222); // fresh identity B, static=3
        var saveSession = new SettingsSaveSession(channel);
        SettingsSnapshot original = saveSession.CaptureSnapshot();

        SaveResult result = saveSession.SendSaveAfterVerify(original, expectedStatic: 3);

        Assert.Equal(SaveOutcome.IdentityMismatch, result.Outcome);
        Assert.Empty(channel.SentSaveReports);
    }

    [Fact]
    public void SendSave_PhysicalDisconnectAfterSend_StillSaveSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { DisconnectAfterSaveSend = true };
        EnqueueSnapshot(channel, staticValue: 2);
        EnqueueSnapshot(channel, staticValue: 3);
        var saveSession = new SettingsSaveSession(channel);
        SettingsSnapshot original = saveSession.CaptureSnapshot();

        SaveResult result = saveSession.SendSaveAfterVerify(original, expectedStatic: 3);

        Assert.Equal(SaveOutcome.SaveSent, result.Outcome);
        Assert.Single(channel.SentSaveReports);
        Assert.True(channel.HasTerminalDisconnect);
    }

    [Fact]
    public void SendSave_PhysicalFault_UnconfirmedAndNothingRecordedAsSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { SaveException = new IOException("simulated save failure") };
        EnqueueSnapshot(channel, staticValue: 2);
        EnqueueSnapshot(channel, staticValue: 3);
        var saveSession = new SettingsSaveSession(channel);
        SettingsSnapshot original = saveSession.CaptureSnapshot();

        SaveResult result = saveSession.SendSaveAfterVerify(original, expectedStatic: 3);

        Assert.Equal(SaveOutcome.Unconfirmed, result.Outcome);
        Assert.Empty(channel.SentSaveReports);
    }

    [Fact]
    public void SendSave_PreSendReportRefused_DeniedWithoutLockout()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate())
        {
            SaveException = new ReportRefusedException("simulated pre-send Save refusal"),
        };
        EnqueueSnapshot(channel, staticValue: 2); // original
        EnqueueSnapshot(channel, staticValue: 3); // fresh pre-Save
        var saveSession = new SettingsSaveSession(channel);
        SettingsSnapshot original = saveSession.CaptureSnapshot();

        SaveResult result = saveSession.SendSaveAfterVerify(original, expectedStatic: 3);

        Assert.Equal(SaveOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentSaveReports);
        Assert.False(ProcessWriteLockout.IsLatched);
    }

    [Fact]
    public void VerifyAfterPowerCycle_Static3OnlyDiff_Verified_FinalZeroDiff_Verified()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2); // original capture
        EnqueueSnapshot(channel, staticValue: 3); // after power cycle: persisted 3
        EnqueueSnapshot(channel, staticValue: 2); // after restore+power cycle: back to 2
        EnqueueSnapshot(channel, staticValue: 2); // (spare capture, if needed)
        var saveSession = new SettingsSaveSession(channel);
        SettingsSnapshot original = saveSession.CaptureSnapshot();

        SaveResult verified3 = saveSession.VerifySavedAfterPowerCycle(original, expectedStatic: 3);
        Assert.Equal(SaveOutcome.Verified, verified3.Outcome);
        Assert.Equal(3, verified3.ObservedStatic);

        SaveResult verifiedFinal = saveSession.VerifySavedAfterPowerCycle(original, expectedStatic: 2);
        Assert.Equal(SaveOutcome.Verified, verifiedFinal.Outcome);
        Assert.Equal(2, verifiedFinal.ObservedStatic);
    }

    [Fact]
    public void VerifyAfterPowerCycle_ValueLost_Unconfirmed()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2);
        EnqueueSnapshot(channel, staticValue: 2); // power cycle lost the save (still 2, expected 3)
        var saveSession = new SettingsSaveSession(channel);
        SettingsSnapshot original = saveSession.CaptureSnapshot();

        SaveResult result = saveSession.VerifySavedAfterPowerCycle(original, expectedStatic: 3);

        Assert.Equal(SaveOutcome.Unconfirmed, result.Outcome);
    }
}
