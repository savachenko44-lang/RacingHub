using System.Buffers.Binary;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

/// <summary>E6-0 emulator tests for the protected write session. No hardware, no real HID.</summary>
[Collection("ProcessWideState")]
public sealed class SettingsWriteSessionTests
{
    // Per-test instance: guarantee a clean process-wide barrier at each test start.
    public SettingsWriteSessionTests() => ProcessWriteLockout.ResetForTests();

    private static readonly FirmwareVersion Fw2611 = new(1, 26, 1, 1);

    private static byte[] EffectWithStatic(int staticValue)
    {
        byte[] buffer = ProbeBuffers.Effect();
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(1 + 2, 2), (ushort)staticValue);
        return buffer;
    }

    private static void EnqueueSnapshot(ProbeFakeChannel channel, int staticValue, FirmwareVersion? firmware = null)
    {
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, ProbeBuffers.License(firmware ?? Fw2611));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId, ProbeBuffers.Hardware());
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, EffectWithStatic(staticValue));
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, ProbeBuffers.Gpio());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, ProbeBuffers.Adc());
    }

    private static void EnqueueSnapshotWithEffect(ProbeFakeChannel channel, byte[] effectBuffer)
    {
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, ProbeBuffers.License(Fw2611));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId, ProbeBuffers.Hardware());
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, effectBuffer);
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, ProbeBuffers.Gpio());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, ProbeBuffers.Adc());
    }

    private static FirmwareCompatibility CompatibilityWithStaticProof()
        => new([new WriteProof(FieldId.StaticDampeningStrength, Fw2611, wasRegistered: true, "E6-0 emulator protocol")]);

    private static SettingsWriteSession Session(ProbeFakeChannel channel, WriteTransitionProfile profile = WriteTransitionProfile.E6Static)
        => new(channel, CompatibilityWithStaticProof(), profile);

    // E5: PGain writes now require confirmation in the product writer; the
    // E7a bench session receives an explicit granting provider (the default
    // remains fail-closed when none is supplied).
    private sealed class GrantingConfirmation : ISettingsConfirmation
    {
        public ConfirmationDecision Confirm(ConfirmationRequest request) => ConfirmationDecision.Granted;
    }

    private static void EnqueueSnapshotPGain10(ProbeFakeChannel channel)
    {
        byte[] hardware = ProbeBuffers.Hardware();
        hardware[1 + 4] = 10; // PGain payload offset 4 (device snapshot value)
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, ProbeBuffers.License(Fw2611));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId, hardware);
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, EffectWithStatic(2));
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, ProbeBuffers.Gpio());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, ProbeBuffers.Adc());
    }

    private static SettingsSnapshot CloneWith(SettingsSnapshot source, FieldId field, int index, long? value)
        => new()
        {
            SchemaVersion = source.SchemaVersion,
            FirmwareReleaseType = source.FirmwareReleaseType,
            FirmwareMajor = source.FirmwareMajor,
            FirmwareMinor = source.FirmwareMinor,
            FirmwarePatch = source.FirmwarePatch,
            IsRegistered = source.IsRegistered,
            Values = [.. source.Values.Select(v => v.Field == field && v.Index == index ? v with { Value = value } : v)],
            RawDiagnostics = new Dictionary<string, string>(source.RawDiagnostics, StringComparer.Ordinal),
        };

    [Fact]
    public void WriteThenRestore_EmulatorCycle_VerifiesReadbackAndSingleField()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        // Captures needed: expected(2) + fresh(2) + readback(queued 2, fake patches to 3)
        // + restore-current(queued 2 -> patched 3) + restore-fresh + restore-readback
        for (int i = 0; i < 6; i++)
            EnqueueSnapshot(channel, staticValue: 2);
        SettingsWriteSession session = Session(channel);

        SettingsSnapshot expected = session.CaptureSnapshot();
        Assert.Equal(2, expected.GetValue(FieldId.StaticDampeningStrength));

        SettingsWriteResult write = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, write.Outcome);
        Assert.Equal(2, write.ExpectedBefore);
        Assert.Equal(3, write.ReadbackValue);
        Assert.Single(channel.SentReports);
        byte[] sent = channel.SentReports[0];
        Assert.Equal(0xA3, sent[0]);
        Assert.Equal(0x14, sent[1]);
        Assert.Equal(8, sent[2]);
        Assert.Equal(3, sent[4]);

        // Restore is a separate explicit operation (no automatic rollback anywhere).
        SettingsSnapshot afterWrite = session.CaptureSnapshot();
        Assert.Equal(3, afterWrite.GetValue(FieldId.StaticDampeningStrength));
        SettingsWriteResult restore = session.RestoreFieldAndVerify(afterWrite, FieldId.StaticDampeningStrength, index: 0, originalValue: 2);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, restore.Outcome);
        Assert.Equal(2, restore.ReadbackValue);
        Assert.Equal(2, channel.SentReports.Count);
    }

    [Fact]
    public void PGain_WriteAndRestore_EmulatorCycle_VerifiesReadback()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        // Captures: expected(10) + fresh(10) + recheck-after-confirmation(10, E5)
        // + readback(queued 10 -> patched 11) + restore-current(queued 10 -> patched 11)
        // + restore-fresh + restore-recheck(11) + restore-readback(patched 10)
        for (int i = 0; i < 8; i++)
            EnqueueSnapshotPGain10(channel);
        var compatibility = new FirmwareCompatibility([new WriteProof(FieldId.PGain, Fw2611, wasRegistered: true, "E7a-0 emulator protocol")]);
        var session = new SettingsWriteSession(channel, compatibility, WriteTransitionProfile.E7aPGain, new GrantingConfirmation());
        SettingsSnapshot expected = session.CaptureSnapshot();
        Assert.Equal(10, expected.GetValue(FieldId.PGain));

        SettingsWriteResult write = session.WriteFieldAndVerify(expected, FieldId.PGain, index: 0, targetValue: 11);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, write.Outcome);
        Assert.Equal(11, write.ReadbackValue);
        Assert.Single(channel.SentReports);
        Assert.Equal((byte)FieldId.PGain, channel.SentReports[0][2]);

        SettingsSnapshot afterWrite = session.CaptureSnapshot();
        Assert.Equal(11, afterWrite.GetValue(FieldId.PGain));
        SettingsWriteResult restore = session.RestoreFieldAndVerify(afterWrite, FieldId.PGain, index: 0, originalValue: 10);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, restore.Outcome);
        Assert.Equal(10, restore.ReadbackValue);
        Assert.Equal(2, channel.SentReports.Count);
    }

    [Fact]
    public void PGain_WrongTransitionValue_DeniedBySessionTransitionGate()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshotPGain10(channel); // expected (PGain=10)
        EnqueueSnapshotPGain10(channel); // fresh (PGain=10)
        var compatibility = new FirmwareCompatibility([new WriteProof(FieldId.PGain, Fw2611, wasRegistered: true, "E7a-0 emulator protocol")]);
        var session = new SettingsWriteSession(channel, compatibility, WriteTransitionProfile.E7aPGain);
        SettingsSnapshot expected = session.CaptureSnapshot();

        SettingsWriteResult result = session.WriteFieldAndVerify(expected, FieldId.PGain, index: 0, targetValue: 12);

        Assert.Equal(SettingsWriteOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Write_PGainUnderE6Profile_DeniedByClosedTransitionSet()
    {
        // Profiles are closed: an E6Static session cannot be widened to PGain even with a proof.
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshotPGain10(channel);
        SettingsWriteSession session = Session(channel, WriteTransitionProfile.E6Static);
        SettingsSnapshot expected = session.CaptureSnapshot();

        SettingsWriteResult result = session.WriteFieldAndVerify(expected, FieldId.PGain, index: 0, targetValue: 11);

        Assert.Equal(SettingsWriteOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Write_DynamicDampening_DeniedByPolicy_NothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2); // expected capture
        EnqueueSnapshot(channel, staticValue: 2); // fresh capture
        var session = new SettingsWriteSession(
            channel,
            new FirmwareCompatibility(),
            WriteTransitionProfile.E6Static);
        SettingsSnapshot expected = session.CaptureSnapshot();

        SettingsWriteResult result = session.WriteFieldAndVerify(expected, FieldId.DynamicDampeningStrength, index: 0, targetValue: 50);

        Assert.Equal(SettingsWriteOutcome.Denied, result.Outcome);
        Assert.Contains("not in session allowlist", result.Detail); // Dynamic has no approved transition in any profile
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Write_FieldNotInAllowlist_DeniedAndNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2);
        SettingsWriteSession session = Session(channel);
        SettingsSnapshot expected = session.CaptureSnapshot();

        SettingsWriteResult result = session.WriteFieldAndVerify(expected, FieldId.DirectXPeriodicStrength, index: 0, targetValue: 31);

        Assert.Equal(SettingsWriteOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Write_UnknownField_DeniedAndNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2);
        SettingsWriteSession session = Session(channel);
        SettingsSnapshot expected = session.CaptureSnapshot();

        SettingsWriteResult result = session.WriteFieldAndVerify(expected, (FieldId)14, index: 0, targetValue: 1);

        Assert.Equal(SettingsWriteOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Write_StaleSnapshot_RefusedAndNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2); // expected
        EnqueueSnapshot(channel, staticValue: 2); // fresh before write
        SettingsWriteSession session = Session(channel);
        SettingsSnapshot expected = CloneWith(session.CaptureSnapshot(), FieldId.StaticDampeningStrength, 0, 999);

        SettingsWriteResult result = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);

        Assert.Equal(SettingsWriteOutcome.StaleSnapshot, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Write_IncompatibleSnapshot_RefusedAndNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2); // expected (1.26.1.1)
        EnqueueSnapshot(channel, staticValue: 2); // fresh (1.26.1.1)
        SettingsWriteSession session = Session(channel);
        SettingsSnapshot expected = session.CaptureSnapshot();
        expected.FirmwareMajor = 24; // incompatible tuple in the expected snapshot

        SettingsWriteResult result = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);

        Assert.Equal(SettingsWriteOutcome.IncompatibleSnapshot, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Write_ReadbackMismatch_StopsWithoutAutomaticRollback()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
            EnqueueSnapshot(channel, staticValue: 2);
            EnqueueSnapshot(channel, staticValue: 2);
            EnqueueSnapshot(channel, staticValue: 2); // read-back still shows 2
            SettingsWriteSession session = Session(channel);
            SettingsSnapshot expected = session.CaptureSnapshot();

            SettingsWriteResult result = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);

            Assert.Equal(SettingsWriteOutcome.ReadbackMismatch, result.Outcome);
            Assert.Equal(2, result.ReadbackValue);
            Assert.Single(channel.SentReports); // exactly one send: no retry, no rollback send
            Assert.True(ProcessWriteLockout.IsLatched); // H-02: trial terminated process-wide

            SettingsWriteResult second = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);
            Assert.Equal(SettingsWriteOutcome.TrialTerminated, second.Outcome);
            Assert.Single(channel.SentReports);
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public void Write_OtherFieldChangedDuringWrite_TerminatesTrial()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
            byte[] readbackEffect = EffectWithStatic(2);
            readbackEffect[1 + 13] = 31; // DirectXPeriodicStrength differs at read-back
            EnqueueSnapshot(channel, staticValue: 2); // expected
            EnqueueSnapshot(channel, staticValue: 2); // fresh
            EnqueueSnapshotWithEffect(channel, readbackEffect); // read-back (static patched to 3 by emulator)
            SettingsWriteSession session = Session(channel);
            SettingsSnapshot expected = session.CaptureSnapshot();

            SettingsWriteResult result = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);

            Assert.Equal(SettingsWriteOutcome.OtherFieldsChanged, result.Outcome);
            Assert.Single(channel.SentReports);
            SettingsWriteResult second = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);
            Assert.Equal(SettingsWriteOutcome.TrialTerminated, second.Outcome);
            Assert.Single(channel.SentReports);
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public void Write_StaleOtherField_RefusedBeforeSend()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2); // expected capture
        EnqueueSnapshot(channel, staticValue: 2); // fresh capture (periodic differs via expected clone below)
        SettingsWriteSession session = Session(channel);
        SettingsSnapshot expected = session.CaptureSnapshot();
        int idx = expected.Values.FindIndex(v => v.Field == FieldId.DirectXPeriodicStrength);
        expected.Values[idx] = expected.Values[idx] with { Value = expected.Values[idx].Value + 1 };

        SettingsWriteResult result = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);

        Assert.Equal(SettingsWriteOutcome.StaleSnapshot, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Write_WrongTransitionDirection_DeniedAndNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 3); // expected: already 3
        EnqueueSnapshot(channel, staticValue: 3); // fresh: 3
        EnqueueSnapshot(channel, staticValue: 3); // restore fresh capture
        EnqueueSnapshot(channel, staticValue: 3); // restore read-back (fake patches applied 2)
        SettingsWriteSession session = Session(channel);
        SettingsSnapshot expected = session.CaptureSnapshot();

        // Write direction is only 2->3; 3->2 is the separately-authorized restore call.
        SettingsWriteResult wrongWay = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 2);
        Assert.Equal(SettingsWriteOutcome.Denied, wrongWay.Outcome);
        Assert.Empty(channel.SentReports);

        // And restore direction is only 3->2.
        SettingsWriteResult wrongRestore = session.RestoreFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, originalValue: 2);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, wrongRestore.Outcome); // 3->2 via Restore is the authorized direction (fake applies)
        Assert.Single(channel.SentReports);
    }

    [Fact]
    public void Write_CompatibilityChangesAfterReadback_NotVerifiedAndTrialTerminated()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
            EnqueueSnapshot(channel, staticValue: 2); // expected 26.1.1
            EnqueueSnapshot(channel, staticValue: 2); // fresh 26.1.1
            EnqueueSnapshot(channel, staticValue: 2, firmware: new FirmwareVersion(1, 24, 1, 5)); // read-back device tuple changed
            SettingsWriteSession session = Session(channel);
            SettingsSnapshot expected = session.CaptureSnapshot();

            SettingsWriteResult result = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);

            Assert.Equal(SettingsWriteOutcome.IncompatibleSnapshot, result.Outcome);
            Assert.Single(channel.SentReports);
            SettingsWriteResult second = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);
            Assert.Equal(SettingsWriteOutcome.TrialTerminated, second.Outcome);
            Assert.Single(channel.SentReports);
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public void Write_LockoutLatchedDuringReadback_SuccessNotClaimed()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            ProbeFakeChannel channel = null!;
            channel = new ProbeFakeChannel(ProbeBuffers.Candidate())
            {
                // Feature reads: expected capture 1-5, fresh capture 6-10, read-back license = 11.
                OnFeatureReadCompleted = count =>
                {
                    if (count == 11)
                        ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseFailed);
                },
            };
            EnqueueSnapshot(channel, staticValue: 2);
            EnqueueSnapshot(channel, staticValue: 2);
            EnqueueSnapshot(channel, staticValue: 2);
            SettingsWriteSession session = Session(channel);
            SettingsSnapshot expected = session.CaptureSnapshot();

            SettingsWriteResult result = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);

            Assert.Equal(SettingsWriteOutcome.LockedOut, result.Outcome);
            Assert.Single(channel.SentReports);
            SettingsWriteResult second = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);
            Assert.Equal(SettingsWriteOutcome.TrialTerminated, second.Outcome);
            Assert.Single(channel.SentReports);
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public void Write_LockoutLatched_RefusedAndNothingSent()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseFailed);
            var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
            EnqueueSnapshot(channel, staticValue: 2);
            SettingsWriteSession session = Session(channel);
            SettingsSnapshot expected = session.CaptureSnapshot();

            SettingsWriteResult result = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);

            Assert.Equal(SettingsWriteOutcome.LockedOut, result.Outcome);
            Assert.Empty(channel.SentReports);
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public void Write_DisconnectedChannel_RefusedAndNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2);
        SettingsWriteSession session = Session(channel);
        SettingsSnapshot expected = session.CaptureSnapshot();
        channel.Disconnect();

        SettingsWriteResult result = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);

        Assert.Equal(SettingsWriteOutcome.Disconnected, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Write_PreSendReportRefused_DeniedWithoutLockout_RetryWorks()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate())
        {
            SendException = new ReportRefusedException("simulated pre-send boundary refusal"),
        };
        EnqueueSnapshot(channel, staticValue: 2); // expected capture
        EnqueueSnapshot(channel, staticValue: 2); // fresh before write
        var writeSession = Session(channel);
        SettingsSnapshot original = writeSession.CaptureSnapshot();

        SettingsWriteResult denied = writeSession.WriteFieldAndVerify(
            original, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);

        Assert.Equal(SettingsWriteOutcome.Denied, denied.Outcome);
        Assert.Empty(channel.SentReports);
        Assert.False(ProcessWriteLockout.IsLatched);

        // A pre-send denial must not terminate the writer session: retry works.
        channel.SendException = null;
        EnqueueSnapshot(channel, staticValue: 2); // fresh before retry
        EnqueueSnapshot(channel, staticValue: 2); // read-back (patched to 3 by the fake)
        SettingsWriteResult retried = writeSession.WriteFieldAndVerify(
            original, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);

        Assert.Equal(SettingsWriteOutcome.AppliedVerified, retried.Outcome);
        Assert.Single(channel.SentReports);
        Assert.False(ProcessWriteLockout.IsLatched);
    }

    [Fact]
    public void Write_PostSendArgumentException_NotDeniedAndLatchesTerminalLockout()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate())
        {
            SendException = new ArgumentException("simulated post-send stream fault"),
        };
        EnqueueSnapshot(channel, staticValue: 2); // expected capture
        EnqueueSnapshot(channel, staticValue: 2); // fresh before write
        var writeSession = Session(channel);
        SettingsSnapshot original = writeSession.CaptureSnapshot();

        SettingsWriteResult result = writeSession.WriteFieldAndVerify(
            original, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);

        Assert.NotEqual(SettingsWriteOutcome.Denied, result.Outcome);
        Assert.Equal(SettingsWriteOutcome.IoFailed, result.Outcome);
        Assert.True(ProcessWriteLockout.IsLatched);
    }

    [Fact]
    public void Write_SendIOException_ReportedOnceWithoutRetry()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { SendException = new IOException("simulated send failure") };
            EnqueueSnapshot(channel, staticValue: 2);
            EnqueueSnapshot(channel, staticValue: 2);
            SettingsWriteSession session = Session(channel);
            SettingsSnapshot expected = session.CaptureSnapshot();

            SettingsWriteResult result = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);

            Assert.Equal(SettingsWriteOutcome.IoFailed, result.Outcome);
            Assert.Contains("IOException", result.Detail);
            Assert.Empty(channel.SentReports);

            // Terminal send failure also terminates the trial (H-02).
            SettingsWriteResult second = session.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, index: 0, targetValue: 3);
            Assert.Equal(SettingsWriteOutcome.TrialTerminated, second.Outcome);
            Assert.Empty(channel.SentReports);
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }
}
