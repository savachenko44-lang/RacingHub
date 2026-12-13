using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

/// <summary>
/// E8.6 two-layer admission tests: catalog/Setup ranges for mechanism-confirmed
/// fields, the scoped Light CalibrationSpeed attempt (no proof claim, non-terminal
/// NotAppliedByController outcome), and apply-mode classification. Fake transport
/// only; no hardware.
/// </summary>
[Collection("ProcessLockout")]
public sealed class E86PolicyTests
{
    private static readonly FirmwareVersion V2611 = new(1, 26, 1, 1);
    private static readonly FirmwareVersion V2415 = new(1, 24, 1, 5);

    public E86PolicyTests() => ProcessWriteLockout.ResetForTests();

    private static FirmwareCompatibility Matrix() => new([V2611, V2415]);

    [Fact]
    public void CalibrationSpeed_Light2611_IsUnprovenAttempt_ProIsAdmitted()
    {
        var matrix = Matrix();
        WriteDecision light = matrix.Evaluate(FieldId.CalibrationSpeed, V2611, isRegistered: false, index: 0, proposedValue: 50);
        Assert.Equal(WriteDecisionKind.UnprovenAttempt, light.Kind);
        Assert.True(light.IsAttemptable);
        Assert.False(light.IsAdmitted);

        // Out of catalog percent range and other tuples/licenses: no attempt.
        Assert.Equal(WriteDecisionKind.Denied,
            matrix.Evaluate(FieldId.CalibrationSpeed, V2611, isRegistered: false, index: 0, proposedValue: 101).Kind);
        Assert.Equal(WriteDecisionKind.Denied,
            matrix.Evaluate(FieldId.CalibrationSpeed, V2415, isRegistered: false, index: 0, proposedValue: 50).Kind);

        // PRO: mechanism + catalog range admission.
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.CalibrationSpeed, V2611, isRegistered: true, index: 0, proposedValue: 50).Kind);
    }

    [Fact]
    public void CalibrationSpeed_LightAttempt_WriterNotAppliedIsNonTerminal()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = false };
        channel.CalibrationSpeedVisible = channel.CalibrationSpeedFlash = 100;
        // DeferredFakeChannel default Behavior=Deferred stages the packet without
        // applying it: read-back stays 100, exactly the Light firmware behaviour.
        SettingsSnapshot expected = SettingsSnapshot.CaptureFromChannel(channel);
        var writer = new SettingsWriter(channel, Matrix());

        SettingsWriteResult first = writer.WriteFieldAndVerify(expected, FieldId.CalibrationSpeed, 0, 50);
        Assert.Equal(SettingsWriteOutcome.NotAppliedByController, first.Outcome);
        Assert.Equal(100, first.ReadbackValue);
        Assert.Single(channel.SentReports);

        // Non-terminal: a second attempt in the same writer session is not
        // TrialTerminated/LockedOut and classifies the same way.
        SettingsSnapshot expected2 = SettingsSnapshot.CaptureFromChannel(channel);
        SettingsWriteResult second = writer.WriteFieldAndVerify(expected2, FieldId.CalibrationSpeed, 0, 60);
        Assert.Equal(SettingsWriteOutcome.NotAppliedByController, second.Outcome);
    }

    [Fact]
    public void MotionRange_LightRangeAdmission_AndCap()
    {
        var matrix = Matrix();
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.MotionRange, V2611, isRegistered: false, index: 0, proposedValue: 720).Kind);
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.MotionRange, V2611, isRegistered: false, index: 0, proposedValue: 1080).Kind);
        WriteDecision over = matrix.Evaluate(FieldId.MotionRange, V2611, isRegistered: false, index: 0, proposedValue: 1081);
        Assert.Equal(WriteDecisionKind.Denied, over.Kind);
        Assert.Equal(WriteDenyReason.MotionRangeOver1080RequiresPro2611, over.Reason);
        // Below the Racing Hub slider minimum (180): no range proof.
        Assert.Equal(WriteDecisionKind.Denied,
            matrix.Evaluate(FieldId.MotionRange, V2611, isRegistered: false, index: 0, proposedValue: 100).Kind);
        // PRO (E8.6 PRO ranges): range admission 180-2700 — 1080 and the
        // read-back-confirmed 2700 admit; 2701 and below-minimum deny.
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.MotionRange, V2611, isRegistered: true, index: 0, proposedValue: 1080).Kind);
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.MotionRange, V2611, isRegistered: true, index: 0, proposedValue: 2700).Kind);
        Assert.Equal(WriteDecisionKind.Denied,
            matrix.Evaluate(FieldId.MotionRange, V2611, isRegistered: true, index: 0, proposedValue: 2701).Kind);
        Assert.Equal(WriteDecisionKind.Denied,
            matrix.Evaluate(FieldId.MotionRange, V2611, isRegistered: true, index: 0, proposedValue: 179).Kind);
    }

    /// <summary>E8.6 PRO ranges: owner-approved shipped-Setup bounds admit at
    /// min/max and deny just outside, per license mechanism proof.</summary>
    [Fact]
    public void ApprovedRanges_LicenseBounds()
    {
        var matrix = Matrix();
        void Admitted(FieldId f, bool pro, long v)
            => Assert.Equal(WriteDecisionKind.WriteAdmitted,
                matrix.Evaluate(f, V2611, pro, 0, v).Kind);
        void Denied(FieldId f, bool pro, long v)
            => Assert.Equal(WriteDecisionKind.Denied,
                matrix.Evaluate(f, V2611, pro, 0, v).Kind);

        // SoftStopRange 1-45 PRO only (no Light mechanism proof).
        Admitted(FieldId.SoftStopRange, true, 1);
        Admitted(FieldId.SoftStopRange, true, 45);
        Denied(FieldId.SoftStopRange, true, 0);
        Denied(FieldId.SoftStopRange, true, 46);
        Denied(FieldId.SoftStopRange, false, 10);

        // SpeedBufferSize 2-32 PRO (unlocked from exact-only); Light locked.
        Admitted(FieldId.SpeedBufferSize, true, 2);
        Admitted(FieldId.SpeedBufferSize, true, 32);
        Denied(FieldId.SpeedBufferSize, true, 1);
        Denied(FieldId.SpeedBufferSize, true, 33);
        Denied(FieldId.SpeedBufferSize, false, 2);

        // PolePairs / EncoderCPR: both licenses (mechanism proven on each).
        foreach (bool pro in new[] { true, false })
        {
            Admitted(FieldId.PolePairs, pro, 1);
            Admitted(FieldId.PolePairs, pro, 99);
            Denied(FieldId.PolePairs, pro, 0);
            Denied(FieldId.PolePairs, pro, 100);
            Admitted(FieldId.EncoderCPR, pro, 1);
            Admitted(FieldId.EncoderCPR, pro, 65535);
            Denied(FieldId.EncoderCPR, pro, 0);
        }

        // DynamicDampening 0-100 PRO (mechanism + persistence hardware-confirmed);
        // Light stays locked (no Light proof, compat gate denies).
        Admitted(FieldId.DynamicDampeningStrength, true, 0);
        Admitted(FieldId.DynamicDampeningStrength, true, 100);
        Denied(FieldId.DynamicDampeningStrength, true, 101);
        Denied(FieldId.DynamicDampeningStrength, false, 50);

        // SPI delays 1-10 PRO; the historical 10->20 delay pair stays admitted
        // as exact-pair evidence outside the approved editing range.
        Admitted(FieldId.SpiLatchDelay, true, 1);
        Admitted(FieldId.SpiLatchDelay, true, 10);
        Admitted(FieldId.SpiLatchDelay, true, 20);
        Denied(FieldId.SpiLatchDelay, true, 0);
        Denied(FieldId.SpiLatchDelay, true, 11);
        Admitted(FieldId.SpiClkPulseLength, true, 1);
        Admitted(FieldId.SpiClkPulseLength, true, 10);
        Denied(FieldId.SpiClkPulseLength, true, 0);
        Denied(FieldId.SpiClkPulseLength, true, 11);
        Denied(FieldId.SpiLatchDelay, false, 5);
    }

    [Fact]
    public void RangeAdmission_ScopesByLicenseAndTuple()
    {
        var matrix = Matrix();
        // StaticDampening: range-admitted on both licenses (mechanism confirmed both).
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.StaticDampeningStrength, V2611, true, 0, 42).Kind);
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.StaticDampeningStrength, V2611, false, 0, 42).Kind);
        // DirectXSpring: PRO range only; Light has no mechanism proof.
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.DirectXSpringStrength, V2611, true, 0, 42).Kind);
        Assert.Equal(WriteDecisionKind.Denied,
            matrix.Evaluate(FieldId.DirectXSpringStrength, V2611, false, 0, 42).Kind);
        // Other tuple: no proofs at all (catalog range alone only reaches candidacy).
        Assert.Equal(WriteDecisionKind.ResearchCandidate,
            matrix.Evaluate(FieldId.StaticDampeningStrength, V2415, true, 0, 42).Kind);
    }

    [Fact]
    public void MotionRange_LightOver1080_WriterDeniesNothingSent()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = false };
        channel.MotionRangeVisible = channel.MotionRangeFlash = 540;
        SettingsSnapshot expected = SettingsSnapshot.CaptureFromChannel(channel);
        var writer = new SettingsWriter(channel, Matrix());
        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.MotionRange, 0, 1081);
        Assert.Equal(SettingsWriteOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void ApplyMode_Classification()
    {
        var matrix = Matrix();
        Assert.Equal(FieldApplyMode.AfterSaveReboot, matrix.GetApplyMode(FieldId.ForceEnabled, V2611, false));
        Assert.Equal(FieldApplyMode.AfterSaveReboot, matrix.GetApplyMode(FieldId.ResetCenterOnZ0, V2611, false));
        Assert.Equal(FieldApplyMode.UnprovenAttempt, matrix.GetApplyMode(FieldId.CalibrationSpeed, V2611, false));
        Assert.Equal(FieldApplyMode.Immediate, matrix.GetApplyMode(FieldId.CalibrationSpeed, V2611, true));
        Assert.Equal(FieldApplyMode.Immediate, matrix.GetApplyMode(FieldId.StaticDampeningStrength, V2611, false));
        Assert.Equal(FieldApplyMode.Unknown, matrix.GetApplyMode(FieldId.DirectXSpringStrength, V2611, false));
    }
}
