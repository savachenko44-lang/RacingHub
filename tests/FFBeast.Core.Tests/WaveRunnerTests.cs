using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

/// <summary>
/// E8.5.2 substep 0: generic wave-runner tests on fake transport only.
/// Covers read-only preview generation, immutable manifest approval hash,
/// baseline revalidation, group execution with explicit restore, stop-on-failure
/// without automatic rollback, W5 deferred fields, MotionRange cap and W7 Center.
/// No hardware is touched.
/// </summary>
[Collection("ProcessWideState")]
public sealed class WaveRunnerTests
{
    public WaveRunnerTests() => ProcessWriteLockout.ResetForTests();

    private static readonly FirmwareVersion V2611 = new(1, 26, 1, 1);

    private static Dictionary<FieldId, long> DefaultState() => new()
    {
        [FieldId.StaticDampeningStrength] = 2,
        [FieldId.DirectXSpringStrength] = 1,
        [FieldId.DirectXConstantStrength] = 2,
        [FieldId.DirectXPeriodicStrength] = 3,
        [FieldId.IntegratedSpringStrength] = 0,
        [FieldId.MotionRange] = 900,
        [FieldId.TotalEffectStrength] = 80,
        [FieldId.SoftStopStrength] = 30,
        [FieldId.SoftStopRange] = 15,
        [FieldId.SoftStopDampeningStrength] = 20,
        [FieldId.DirectXConstantDirection] = -1,
        [FieldId.PGain] = 10,
        [FieldId.BrakingLimit] = 70,
        [FieldId.PowerLimit] = 80,
    };

    private static byte[] EffectFromState(Dictionary<FieldId, long> s)
    {
        byte[] buffer = ProbeBuffers.Effect();
        void U16(int offset, long value)
        {
            buffer[1 + offset] = (byte)value;
            buffer[1 + offset + 1] = (byte)(value >> 8);
        }

        U16(0, s[FieldId.MotionRange]);
        U16(2, s[FieldId.StaticDampeningStrength]);
        U16(4, s[FieldId.SoftStopDampeningStrength]);
        buffer[1 + 6] = (byte)s[FieldId.TotalEffectStrength];
        buffer[1 + 7] = (byte)s[FieldId.IntegratedSpringStrength];
        buffer[1 + 8] = (byte)s[FieldId.SoftStopRange];
        buffer[1 + 9] = (byte)s[FieldId.SoftStopStrength];
        buffer[1 + 10] = unchecked((byte)(sbyte)s[FieldId.DirectXConstantDirection]);
        buffer[1 + 11] = (byte)s[FieldId.DirectXSpringStrength];
        buffer[1 + 12] = (byte)s[FieldId.DirectXConstantStrength];
        buffer[1 + 13] = (byte)s[FieldId.DirectXPeriodicStrength];
        return buffer;
    }

    private static void EnqueueState(ProbeFakeChannel channel, Dictionary<FieldId, long> s)
    {
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, ProbeBuffers.License(V2611));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId,
            HardwareWith((int)s[FieldId.PGain], (int)s[FieldId.BrakingLimit], (int)s[FieldId.PowerLimit]));
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, EffectFromState(s));
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, GpioWithPinModes());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, ProbeBuffers.Adc());
    }

    private static byte[] HardwareWith(int pgain, int braking, int power = 80)
    {
        byte[] buffer = ProbeBuffers.Hardware();
        buffer[1 + 4] = (byte)pgain;
        buffer[1 + 10] = (byte)power;
        buffer[1 + 11] = (byte)braking;
        return buffer;
    }

    private static void EnqueueW4State(
        ProbeFakeChannel channel, long calibrationMagnitude, long calibrationSpeed,
        long forceEnabled = 1, long debugTorque = 0)
    {
        byte[] hardware = HardwareWith(10, 70);
        hardware[1 + 5] = (byte)forceEnabled;
        hardware[1 + 6] = (byte)debugTorque;
        hardware[1 + 8] = (byte)calibrationMagnitude;
        hardware[1 + 9] = (byte)calibrationSpeed;
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, ProbeBuffers.License(V2611));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId, hardware);
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, EffectFromState(DefaultState()));
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, GpioWithPinModes());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, ProbeBuffers.Adc());
    }

    private static void EnqueueW5State(
        ProbeFakeChannel channel, long pgain, long igain, long positionSmoothing, long speedBufferSize)
    {
        byte[] hardware = HardwareWith((int)pgain, 70);
        hardware[1 + 2] = (byte)igain;
        hardware[1 + 3] = (byte)(igain >> 8);
        hardware[1 + 12] = (byte)positionSmoothing;
        hardware[1 + 13] = (byte)speedBufferSize;
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, ProbeBuffers.License(V2611));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId, hardware);
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, EffectFromState(DefaultState()));
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, GpioWithPinModes());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, ProbeBuffers.Adc());
    }

    private sealed class W6State
    {
        public long[] AdcMin = [0, 0, 0];
        public long[] AdcMax = [32767, 32767, 32767];
        public long[] AdcSmoothing = [50, 50, 50];
        public long[] AdcLow = [0, 0, 0];
        public long[] AdcHigh = [100, 100, 100];
        public long[] AdcInvert = [0, 0, 0];
        public long[] PinModes = new long[10];
        public long[] ButtonModes = Enumerable.Repeat(1L, 32).ToArray();
        public long ExtensionMode;
        public long SpiMode;
        public long SpiLatchMode;
        public long SpiLatchDelay = 10;
        public long SpiClkPulseLength = 2;
    }

    private static void EnqueueW6State(ProbeFakeChannel channel, W6State state)
    {
        byte[] gpio = ProbeBuffers.Gpio();
        gpio[1 + 0] = (byte)state.ExtensionMode;
        for (int i = 0; i < 10; i++)
        {
            gpio[1 + 1 + i] = (byte)state.PinModes[i];
        }

        for (int i = 0; i < 32; i++)
        {
            gpio[1 + 11 + i] = (byte)state.ButtonModes[i];
        }

        gpio[1 + 43] = (byte)state.SpiMode;
        gpio[1 + 44] = (byte)state.SpiLatchMode;
        gpio[1 + 45] = (byte)state.SpiLatchDelay;
        gpio[1 + 46] = (byte)state.SpiClkPulseLength;

        byte[] adc = ProbeBuffers.Adc();
        for (int axis = 0; axis < 3; axis++)
        {
            adc[1 + axis * 2] = (byte)state.AdcMin[axis];
            adc[1 + axis * 2 + 1] = (byte)(state.AdcMin[axis] >> 8);
            adc[1 + 6 + axis * 2] = (byte)state.AdcMax[axis];
            adc[1 + 6 + axis * 2 + 1] = (byte)(state.AdcMax[axis] >> 8);
            adc[1 + 12 + axis] = (byte)state.AdcSmoothing[axis];
            adc[1 + 15 + axis] = (byte)state.AdcLow[axis];
            adc[1 + 18 + axis] = (byte)state.AdcHigh[axis];
            adc[1 + 21 + axis] = (byte)state.AdcInvert[axis];
        }

        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, ProbeBuffers.License(V2611));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId, HardwareWith(10, 70));
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, EffectFromState(DefaultState()));
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, gpio);
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, adc);
    }

    private static WaveExecutionResult ExecuteGroupCycle(
        WaveRunner runner, ProbeFakeChannel channel, WaveManifest manifest, W6State state,
        Action<W6State, WavePlannedTransition, long> setValue)
    {
        EnqueueW6State(channel, state); // revalidation
        foreach (WavePlannedTransition t in manifest.GroupTransitions)
        {
            EnqueueW6State(channel, state); // fresh
            setValue(state, t, t.To);
            EnqueueW6State(channel, state); // read-back
        }

        EnqueueW6State(channel, state); // post-group verification
        foreach (WavePlannedTransition t in manifest.GroupTransitions.Reverse())
        {
            EnqueueW6State(channel, state); // fresh
            setValue(state, t, t.From);
            EnqueueW6State(channel, state); // read-back
        }

        EnqueueW6State(channel, state); // post-restore verification
        EnqueueW6State(channel, state); // final verification
        return runner.Execute(manifest, Approval(manifest));
    }

    private static WaveManifest PreviewEngineering(WaveRunner runner, string wave)
        => runner.Preview(wave, new WavePreviewOptions
        {
            SafePowerStageDisableConfirmed = true,
            OperatorAttestations = Attested(wave).OperatorAttestations,
        });

    private static byte[] GpioWithPinModes()
    {
        byte[] buffer = ProbeBuffers.Gpio();
        buffer[1 + 0] = 0;
        for (int i = 0; i < 10; i++)
        {
            buffer[1 + 1 + i] = 0;
        }

        return buffer;
    }

    // E5: PGain/IGain (and PolePairs/EncoderCPR) writes require confirmation;
    // wave executions in these tests are operator-approved, so the runner gets
    // an explicit granting provider (the slot defaults to fail-closed).
    private sealed class GrantingConfirmation : ISettingsConfirmation
    {
        public ConfirmationDecision Confirm(ConfirmationRequest request) => ConfirmationDecision.Granted;
    }

    private static WaveRunner Runner(ProbeFakeChannel channel)
        => new(channel, new FirmwareCompatibility(), new GrantingConfirmation());

    private static WaveApproval Approval(WaveManifest manifest) => new(manifest.ApprovalHash, OwnerConfirmed: true);

    private static WavePreviewOptions Attested(string wave) => new()
    {
        OperatorAttestations = wave switch
        {
            "W1-A" => ["wheel-stationary", "hands-off"],
            "W1-B" => ["wheel-stationary", "hands-off", "integrated-spring-separate-cycle-acknowledged"],
            "W2-A" => ["wheel-stationary", "hands-off", "power-reduction-order-acknowledged"],
            "W2-B" => ["wheel-stationary", "hands-off"],
            "W2-C" => ["wheel-stationary", "hands-off"],
            "W3" => ["wheel-stationary", "hands-off"],
            "W4-A" => ["wheel-stationary", "hands-off", "no-calibration-launch"],
            "W4-B" => ["wheel-stationary", "hands-off", "no-hand-force-check", "forceenabled-readback-not-proof-acknowledged"],
            "W4-C" => ["wheel-stationary", "hands-off", "no-hand-force-check"],
            "W5-A" => ["wheel-stationary", "hands-off"],
            "W5-B" => ["wheel-stationary", "hands-off", "power-stage-disable-confirmed"],
            "W5-C" => ["wheel-stationary", "hands-off", "power-stage-disable-confirmed"],
            "W5-D" => ["wheel-stationary", "hands-off", "power-stage-disable-confirmed"],
            "W5-E" => ["wheel-stationary", "hands-off", "power-stage-disable-confirmed"],
            "W6-A" => ["wheel-stationary", "hands-off"],
            "W6-B" => ["wheel-stationary", "hands-off"],
            "W6-C" => ["wheel-stationary", "hands-off"],
            "W6-D1" => ["wheel-stationary", "hands-off"],
            "W7" => ["position-readings-sequence"],
            _ => ["wheel-stationary", "hands-off"],
        },
    };

    private static WaveManifest PreviewAttested(WaveRunner runner, string wave) => runner.Preview(wave, Attested(wave));

    [Fact]
    public void Preview_W1A_BuildsGroupOnlyAndStableHash()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        Dictionary<FieldId, long> state = DefaultState();
        EnqueueState(channel, state); // preview capture
        WaveRunner runner = Runner(channel);

        WaveManifest manifest = PreviewAttested(runner, "W1-A");

        Assert.Equal("W1-A", manifest.WaveId);
        Assert.False(manifest.IsCenter);
        Assert.Equal(
            [FieldId.StaticDampeningStrength, FieldId.DirectXSpringStrength, FieldId.DirectXConstantStrength, FieldId.DirectXPeriodicStrength],
            manifest.GroupTransitions.Select(t => t.Field).ToArray());
        Assert.Empty(manifest.SingleTransitions);
        Assert.Empty(manifest.Deferred);
        Assert.Equal(2, manifest.GroupTransitions[0].From);
        Assert.Equal(3, manifest.GroupTransitions[0].To);
        Assert.Equal(manifest.ComputeHash(), manifest.ApprovalHash);
        Assert.Empty(channel.SentReports); // preview sends nothing
    }

    [Fact]
    public void Execute_W1A_HappyPath_RestoresBaselineAndSendsExactly8Packets()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        WaveRunner runner = Runner(channel);

        EnqueueState(channel, state); // preview capture
        WaveManifest manifest = PreviewAttested(runner, "W1-A");

        EnqueueState(channel, state); // execution revalidation capture
        // Group writes: fresh + read-back per operation.
        foreach (WavePlannedTransition t in manifest.GroupTransitions)
        {
            EnqueueState(channel, state);
            state[t.Field] = t.To;
            EnqueueState(channel, state);
        }

        EnqueueState(channel, state); // post-group verification capture
        // Restore group: fresh + read-back per operation (reverse order).
        foreach (WavePlannedTransition t in manifest.GroupTransitions.Reverse())
        {
            EnqueueState(channel, state);
            state[t.Field] = t.From;
            EnqueueState(channel, state);
        }

        EnqueueState(channel, state); // runner post-restore-group verification capture
        EnqueueState(channel, state); // final verification capture

        WaveExecutionResult result = runner.Execute(manifest, Approval(manifest));

        Assert.True(result.Completed, result.ReportText);
        Assert.Equal(8, channel.SentReports.Count); // 4 group + 4 restore; IntegratedSpring is W1-B, not here
        Assert.Contains("Flash persistence: not tested", result.ReportText);
    }

    [Fact]
    public void Execute_BaselineChangedAfterPreview_RefusedNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        WaveRunner runner = Runner(channel);
        EnqueueState(channel, state);
        WaveManifest manifest = PreviewAttested(runner, "W1-A");

        state[FieldId.StaticDampeningStrength] = 9; // device changed since preview
        EnqueueState(channel, state); // execution revalidation capture

        WaveExecutionResult result = runner.Execute(manifest, Approval(manifest));

        Assert.False(result.Completed);
        Assert.Equal("preview-revalidation", result.Stage);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Execute_TamperedManifest_RefusedByHashNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        WaveRunner runner = Runner(channel);
        EnqueueState(channel, state);
        WaveManifest manifest = PreviewAttested(runner, "W1-A");

        var tamperedTransitions = manifest.GroupTransitions.Select((t, i) => i == 0 ? t with { To = 99 } : t).ToList();
        string recomputed = WaveManifest.ComputeHash(
            manifest.WaveId, manifest.IsCenter, manifest.Tuple, manifest.IsRegistered,
            manifest.DeviceSerialFingerprint, manifest.DeviceIdFingerprint, manifest.PreviewGeneration,
            manifest.SafePowerStageAttested, manifest.BrakingJustification, manifest.SafetyAttestations,
            manifest.BaselineValues, tamperedTransitions, manifest.SingleTransitions,
            manifest.Deferred, manifest.NoOps);
        var tampered = new WaveManifest(
            manifest.WaveId, manifest.IsCenter, manifest.Tuple, manifest.IsRegistered,
            manifest.DeviceSerialFingerprint, manifest.DeviceIdFingerprint, manifest.PreviewGeneration,
            manifest.SafePowerStageAttested, manifest.BrakingJustification, manifest.SafetyAttestations,
            manifest.BaselineValues, tamperedTransitions,
            manifest.SingleTransitions, manifest.Deferred, manifest.NoOps, recomputed);

        WaveExecutionResult result = runner.Execute(tampered, Approval(tampered));

        // A-1: even with a correctly recomputed hash, a manifest that does not
        // match the approved wave catalog is refused before any send.
        Assert.False(result.Completed);
        Assert.Equal("catalog-conformance", result.Stage);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Execute_GroupReadbackMismatch_StopsWithoutRestorePackets()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        WaveRunner runner = Runner(channel);
        EnqueueState(channel, state); // preview
        WaveManifest manifest = PreviewAttested(runner, "W1-A");

        EnqueueState(channel, state); // revalidation
        // op1 Static 2->3 ok
        EnqueueState(channel, state);
        state[FieldId.StaticDampeningStrength] = 3;
        EnqueueState(channel, state);
        // op2 DXSpring fresh ok, read-back wrong (value stays 1 instead of 50)
        EnqueueState(channel, state);
        EnqueueState(channel, state);

        WaveExecutionResult result = runner.Execute(manifest, Approval(manifest));

        Assert.False(result.Completed);
        Assert.Equal("write-group", result.Stage);
        Assert.Equal(2, channel.SentReports.Count); // op1 + op2 sends only; no restore, no op3/op4
    }

    [Fact]
    public void Preview_W5A_EngineeringFieldsDeferredGroupOnly()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueW5State(channel, 10, 100, 0, 2);
        WaveRunner runner = Runner(channel);

        WaveManifest manifest = runner.Preview("W5-A");
        Assert.Empty(manifest.SingleTransitions);
        Assert.Equal(4, manifest.Deferred.Count);
        Assert.Contains(manifest.Deferred, d => d.Field == FieldId.EncoderDirection);
        Assert.Contains(manifest.Deferred, d => d.Field == FieldId.ForceDirection);
        Assert.Contains(manifest.Deferred, d => d.Field == FieldId.PolePairs);
        Assert.Contains(manifest.Deferred, d => d.Field == FieldId.EncoderCPR);
        Assert.Contains(manifest.GroupTransitions, t => t.Field == FieldId.PGain);
        Assert.Contains(manifest.GroupTransitions, t => t.Field == FieldId.IGain);
        Assert.Contains(manifest.GroupTransitions, t => t.Field == FieldId.PositionSmoothing);
        Assert.Contains(manifest.GroupTransitions, t => t.Field == FieldId.SpeedBufferSize);
    }

    [Theory]
    [InlineData("W5-B", FieldId.EncoderDirection, -1, 1)]
    [InlineData("W5-C", FieldId.ForceDirection, 1, -1)]
    [InlineData("W5-D", FieldId.PolePairs, 7, 8)]
    [InlineData("W5-E", FieldId.EncoderCPR, 8192, 8191)]
    public void Preview_W5BE_EachContainsOnlyItsEngineeringSingle(string wave, FieldId field, long from, long to)
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshotForPreview(channel);

        WaveManifest manifest = PreviewEngineering(Runner(channel), wave);

        Assert.Empty(manifest.GroupTransitions);
        Assert.Empty(manifest.Deferred);
        WavePlannedTransition single = Assert.Single(manifest.SingleTransitions);
        Assert.Equal(field, single.Field);
        Assert.Equal(from, single.From);
        Assert.Equal(to, single.To);
        Assert.Contains("power-stage-disable-confirmed", manifest.SafetyAttestations);
        Assert.Contains("power-stage-disable-confirmed", WaveCatalog.RequiredSafetyConditions(manifest));
    }

    [Fact]
    public void Preview_W5BE_WithoutPowerStageConfirmation_RefusedNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        foreach (string wave in new[] { "W5-B", "W5-C", "W5-D", "W5-E" })
        {
            EnqueueSnapshotForPreview(channel);
            Assert.ThrowsAny<InvalidOperationException>(() => Runner(channel).Preview(wave));
        }

        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Preview_CombinedW5_Unavailable()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshotForPreview(channel);

        Assert.ThrowsAny<ArgumentException>(() => Runner(channel).Preview("W5"));
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Execute_W5CrossApproval_RefusedOwnerApproval()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        WaveRunner runner = Runner(channel);

        EnqueueW5State(channel, 10, 100, 0, 2);
        WaveManifest manifestA = PreviewAttested(runner, "W5-A");
        EnqueueW5State(channel, 10, 100, 0, 2);
        WaveManifest manifestB = PreviewEngineering(runner, "W5-B");
        EnqueueW5State(channel, 10, 100, 0, 2);
        WaveManifest manifestE = PreviewEngineering(runner, "W5-E");

        foreach ((WaveManifest manifest, WaveManifest other) in new[]
                 {
                     (manifestB, manifestA), (manifestE, manifestA), (manifestA, manifestB), (manifestA, manifestE),
                 })
        {
            WaveExecutionResult result = runner.Execute(manifest, Approval(other));
            Assert.False(result.Completed);
            Assert.Equal("owner-approval", result.Stage);
        }

        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Execute_W5A_HappyPath_EightPacketsRestored()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        WaveRunner runner = Runner(channel);
        long pgain = 10, igain = 100, smoothing = 0, speedBuffer = 2;

        EnqueueW5State(channel, pgain, igain, smoothing, speedBuffer); // preview capture
        WaveManifest manifest = PreviewAttested(runner, "W5-A");
        Assert.Equal(4, manifest.GroupTransitions.Count);
        Assert.Equal(
            [FieldId.PGain, FieldId.IGain, FieldId.PositionSmoothing, FieldId.SpeedBufferSize],
            manifest.GroupTransitions.Select(t => t.Field).ToArray());
        Assert.Equal([10L, 100L, 0L, 2L], manifest.GroupTransitions.Select(t => t.From).ToArray());
        Assert.Equal([11L, 110L, 10L, 4L], manifest.GroupTransitions.Select(t => t.To).ToArray());

        void Set(FieldId field, long value)
        {
            switch (field)
            {
                case FieldId.PGain: pgain = value; break;
                case FieldId.IGain: igain = value; break;
                case FieldId.PositionSmoothing: smoothing = value; break;
                case FieldId.SpeedBufferSize: speedBuffer = value; break;
            }
        }

        EnqueueW5State(channel, pgain, igain, smoothing, speedBuffer); // revalidation
        foreach (WavePlannedTransition t in manifest.GroupTransitions)
        {
            EnqueueW5State(channel, pgain, igain, smoothing, speedBuffer); // fresh
            if (t.Field is FieldId.PGain or FieldId.IGain)
            {
                EnqueueW5State(channel, pgain, igain, smoothing, speedBuffer); // recheck after confirmation (E5)
            }

            Set(t.Field, t.To);
            EnqueueW5State(channel, pgain, igain, smoothing, speedBuffer); // read-back
        }

        EnqueueW5State(channel, pgain, igain, smoothing, speedBuffer); // post-group verification
        foreach (WavePlannedTransition t in manifest.GroupTransitions.Reverse())
        {
            EnqueueW5State(channel, pgain, igain, smoothing, speedBuffer); // fresh
            if (t.Field is FieldId.PGain or FieldId.IGain)
            {
                EnqueueW5State(channel, pgain, igain, smoothing, speedBuffer); // recheck after confirmation (E5)
            }

            Set(t.Field, t.From);
            EnqueueW5State(channel, pgain, igain, smoothing, speedBuffer); // read-back
        }

        EnqueueW5State(channel, pgain, igain, smoothing, speedBuffer); // post-restore verification
        EnqueueW5State(channel, pgain, igain, smoothing, speedBuffer); // final verification

        WaveExecutionResult result = runner.Execute(manifest, Approval(manifest));

        Assert.True(result.Completed, result.ReportText);
        Assert.Equal(8, channel.SentReports.Count); // 4 writes + 4 restores
        Assert.Equal(25, channel.SentReports[0][2]); // PGain wire id
        Assert.Equal(20, channel.SentReports[4][2]); // first restore: SpeedBufferSize (reverse order)
    }

    private static void EnqueueSnapshotForPreview(ProbeFakeChannel channel)
    {
        Dictionary<FieldId, long> state = DefaultState();
        EnqueueState(channel, state);
    }

    [Fact]
    public void Preview_W3_MotionRangeOverCap_Refused()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        Dictionary<FieldId, long> state = DefaultState();
        state[FieldId.MotionRange] = 1000;
        EnqueueState(channel, state);

        Assert.Throws<InvalidOperationException>(() => Runner(channel).Preview("W3"));
    }

    [Fact]
    public void Execute_W7Center_SendsOnceSettingsUnchanged()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        WaveRunner runner = Runner(channel);
        EnqueueState(channel, state); // preview capture
        WaveManifest manifest = PreviewAttested(runner, "W7");
        Assert.True(manifest.IsCenter);

        EnqueueState(channel, state); // execution revalidation capture
        EnqueueState(channel, state); // writer post-send capture (best-effort)
        EnqueueState(channel, state); // runner post-Center verification capture

        WaveExecutionResult sent = runner.Execute(manifest, Approval(manifest));

        // A-6 (simplified W7): sending Center alone never completes W7; exactly
        // one command is sent in the session, no power-cycle is involved.
        Assert.False(sent.Completed);
        Assert.Equal("center-sent-awaiting-readings", sent.Stage);
        Assert.Single(channel.SentReports);
        Assert.Equal(0x04, channel.SentReports[0][1]);
        Assert.Empty(channel.SentSaveReports);

        // A second Center in the same session is refused: single-command trial.
        WaveExecutionResult second = runner.Execute(manifest, Approval(manifest));
        Assert.False(second.Completed);
        Assert.Equal("center-already-sent", second.Stage);
        Assert.Single(channel.SentReports);

        // Without the send receipt, verification can never complete W7 (A-6).
        WaveExecutionResult noReceipt = runner.VerifyCenterAfterReadings(
            manifest, Approval(manifest), null, "axis=512", "axis=498");
        Assert.False(noReceipt.Completed);
        Assert.Equal("center-receipt", noReceipt.Stage);

        // Missing either operator reading: still not completed, no capture consumed.
        WaveExecutionResult missing = runner.VerifyCenterAfterReadings(
            manifest, Approval(manifest), sent.CenterReceipt, "axis=512", null);
        Assert.False(missing.Completed);
        Assert.Equal("center-awaiting-readings", missing.Stage);

        EnqueueState(channel, state); // same-session verification capture (settings unchanged)
        WaveExecutionResult verified = runner.VerifyCenterAfterReadings(
            manifest, Approval(manifest), sent.CenterReceipt, "axis=512", "axis=498");

        Assert.True(verified.Completed, verified.ReportText);
        Assert.Single(channel.SentReports); // verify is read-only: no further packets
    }

    // ---- fix1: JSON round-trip, device binding, catalog deviations, busy -----

    [Fact]
    public void Manifest_JsonRoundTrip_PreservesContentAndHash()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        Dictionary<FieldId, long> state = DefaultState();
        EnqueueState(channel, state);
        WaveManifest manifest = Runner(channel).Preview("W2-A", Attested("W2-A"));

        WaveManifest restored = WaveManifest.FromJson(manifest.ToJson());

        Assert.Equal(manifest.ApprovalHash, restored.ApprovalHash);
        Assert.Equal(manifest.ComputeHash(), restored.ComputeHash());
        Assert.Equal(manifest.GroupTransitions, restored.GroupTransitions);
        Assert.Equal(manifest.SingleTransitions, restored.SingleTransitions);
        Assert.Equal(manifest.Deferred, restored.Deferred);
        Assert.Equal(manifest.BaselineValues, restored.BaselineValues);
    }

    [Fact]
    public void Execute_NoOwnerApproval_RefusedNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        WaveRunner runner = Runner(channel);
        EnqueueState(channel, state);
        WaveManifest manifest = PreviewAttested(runner, "W1-A");

        WaveExecutionResult result = runner.Execute(manifest, new WaveApproval(manifest.ApprovalHash, OwnerConfirmed: false));

        Assert.False(result.Completed);
        Assert.Equal("owner-approval", result.Stage);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Execute_ForeignDeviceSameSettings_RefusedByDeviceBinding()
    {
        var channelA = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        EnqueueState(channelA, state);
        WaveManifest manifest = PreviewAttested(Runner(channelA), "W1-A");

        // Device B (new runner/session): identical settings/tuple/license,
        // different serial fingerprint. Session binding refuses first (fix2 A-2);
        // the device-fingerprint check is the second layer behind it.
        var channelB = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        EnqueueStateWithLicense(channelB, state, serial1: 0x11111111);
        WaveExecutionResult result = Runner(channelB).Execute(manifest, Approval(manifest));

        Assert.False(result.Completed);
        Assert.Equal("session-binding", result.Stage);
        Assert.Empty(channelB.SentReports);
    }

    private static void EnqueueStateWithLicense(ProbeFakeChannel channel, Dictionary<FieldId, long> s, uint serial1)
    {
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId,
            ProbeBuffers.License(V2611, serial1: serial1));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId,
            HardwareWith((int)s[FieldId.PGain], (int)s[FieldId.BrakingLimit], (int)s[FieldId.PowerLimit]));
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, EffectFromState(s));
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, GpioWithPinModes());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, ProbeBuffers.Adc());
    }

    [Fact]
    public async Task Execute_GateHeldExternally_BusyNothingSent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        WaveRunner runner = Runner(channel);
        EnqueueState(channel, state);
        WaveManifest manifest = PreviewAttested(runner, "W1-A");

        // The gate is reentrant for its owning thread (runner phases nest); hold
        // it from a background thread to simulate an external operation in flight.
        var holder = new E851Tests.GateHolder(channel);
        await holder.Acquired.WaitAsync(ct);
        WaveExecutionResult result;
        try
        {
            result = runner.Execute(manifest, Approval(manifest));
        }
        finally
        {
            holder.Release();
            await holder.Completion.WaitAsync(ct);
        }

        Assert.False(result.Completed);
        Assert.Equal("busy", result.Stage);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Preview_W2A_CompositionAndBrakingAlwaysDeferred()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        Dictionary<FieldId, long> state = DefaultState();
        WaveRunner runner = Runner(channel);

        EnqueueState(channel, state);
        WaveManifest manifest = PreviewAttested(runner, "W2-A");

        // Group part only, in reduction order; everything else is Deferred.
        Assert.Equal(
            [FieldId.PowerLimit, FieldId.TotalEffectStrength, FieldId.SoftStopStrength],
            manifest.GroupTransitions.Select(t => t.Field).ToArray());
        Assert.Empty(manifest.SingleTransitions);
        Assert.Contains(manifest.Deferred, d => d.Field == FieldId.BrakingLimit);
        Assert.Contains(manifest.Deferred, d => d.Field == FieldId.SoftStopDampeningStrength);
        Assert.Contains(manifest.Deferred, d => d.Field == FieldId.DirectXConstantDirection);

        // Even with target+justification options, BrakingLimit stays Deferred in W2-A
        // until a separate owner decision (owner instruction 2026-12-11).
        EnqueueState(channel, state);
        WaveManifest withOptions = runner.Preview("W2-A", new WavePreviewOptions
        {
            BrakingLimitTarget = 80,
            BrakingLimitJustification = "increase allowed dissipation headroom; wheel stationary (test justification)",
        });
        Assert.Contains(withOptions.Deferred, d => d.Field == FieldId.BrakingLimit);
        Assert.DoesNotContain(withOptions.SingleTransitions, t => t.Field == FieldId.BrakingLimit);
    }

    [Fact]
    public void Preview_W2B_OnlySoftStopDampeningSingle()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        Dictionary<FieldId, long> state = DefaultState();
        EnqueueState(channel, state);

        WaveManifest manifest = PreviewAttested(Runner(channel), "W2-B");

        Assert.Empty(manifest.GroupTransitions);
        WavePlannedTransition single = Assert.Single(manifest.SingleTransitions);
        Assert.Equal(FieldId.SoftStopDampeningStrength, single.Field);
        Assert.Equal(20, single.From);
        Assert.Equal(5, single.To); // owner-minimal step (W2-B: baseline -> 5% only)
    }

    [Fact]
    public void Preview_W2C_OnlyDirectionFlipSingle()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        Dictionary<FieldId, long> state = DefaultState();
        EnqueueState(channel, state);

        WaveManifest manifest = PreviewAttested(Runner(channel), "W2-C");

        Assert.Empty(manifest.GroupTransitions);
        WavePlannedTransition single = Assert.Single(manifest.SingleTransitions);
        Assert.Equal(FieldId.DirectXConstantDirection, single.Field);
        Assert.Equal(-1, single.From);
        Assert.Equal(1, single.To);
    }

    [Fact]
    public void Execute_W2BWithW2AApproval_RefusedOwnerApproval()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        WaveRunner runner = Runner(channel);
        EnqueueState(channel, state);
        WaveManifest manifestA = PreviewAttested(runner, "W2-A");
        EnqueueState(channel, state);
        WaveManifest manifestB = PreviewAttested(runner, "W2-B");

        // Independent approvals: W2-A's hash cannot authorize W2-B.
        WaveExecutionResult result = runner.Execute(manifestB, Approval(manifestA));

        Assert.False(result.Completed);
        Assert.Equal("owner-approval", result.Stage);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Execute_W2A_HappyPath_SixPacketsRestored()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        WaveRunner runner = Runner(channel);
        EnqueueState(channel, state); // preview capture
        WaveManifest manifest = PreviewAttested(runner, "W2-A");

        EnqueueState(channel, state); // revalidation
        foreach (WavePlannedTransition t in manifest.GroupTransitions)
        {
            EnqueueState(channel, state);
            state[t.Field] = t.To;
            EnqueueState(channel, state);
        }

        EnqueueState(channel, state); // post-group verification
        foreach (WavePlannedTransition t in manifest.GroupTransitions.Reverse())
        {
            EnqueueState(channel, state);
            state[t.Field] = t.From;
            EnqueueState(channel, state);
        }

        EnqueueState(channel, state); // post-restore verification
        EnqueueState(channel, state); // final verification

        WaveExecutionResult result = runner.Execute(manifest, Approval(manifest));

        Assert.True(result.Completed, result.ReportText);
        Assert.Equal(6, channel.SentReports.Count); // 3 writes + 3 restores
        Assert.Equal(FieldId.PowerLimit.ToString(), ((FieldId)channel.SentReports[0][2]).ToString());
        Assert.Equal(6, channel.SentReports[3][2]); // first restore packet: SoftStopStrength (reverse order)
    }

    [Fact]
    public void Preview_W4A_GroupOnly_ForceEnabledAndDebugDeferred()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        byte[] hardware = HardwareWith(10, 70);
        hardware[1 + 5] = 0; // ForceEnabled Off in baseline
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, ProbeBuffers.License(V2611));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId, hardware);
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, EffectFromState(DefaultState()));
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, GpioWithPinModes());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, ProbeBuffers.Adc());

        WaveManifest manifest = Runner(channel).Preview("W4-A");

        Assert.Equal(2, manifest.GroupTransitions.Count);
        Assert.Contains(manifest.GroupTransitions, t => t.Field == FieldId.CalibrationMagnitude);
        Assert.Contains(manifest.GroupTransitions, t => t.Field == FieldId.CalibrationSpeed);
        Assert.Contains(manifest.Deferred, d => d.Field == FieldId.ForceEnabled);
        Assert.Contains(manifest.Deferred, d => d.Field == FieldId.DebugTorque);
        Assert.Empty(manifest.SingleTransitions);

        // W4-B alone never enables forces from an Off baseline either.
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, ProbeBuffers.License(V2611));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId, hardware);
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, EffectFromState(DefaultState()));
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, GpioWithPinModes());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, ProbeBuffers.Adc());
        Assert.ThrowsAny<InvalidOperationException>(() => Runner(channel).Preview("W4-B"));
    }

    [Fact]
    public void Preview_W4B_OnlyForceEnabledSingle()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueW4State(channel, 50, 40, forceEnabled: 1, debugTorque: 0);

        WaveManifest manifest = PreviewAttested(Runner(channel), "W4-B");

        Assert.Empty(manifest.GroupTransitions);
        WavePlannedTransition single = Assert.Single(manifest.SingleTransitions);
        Assert.Equal(FieldId.ForceEnabled, single.Field);
        Assert.Equal(1, single.From);
        Assert.Equal(0, single.To);
        Assert.Empty(manifest.Deferred);
    }

    [Fact]
    public void Preview_W4C_OnlyDebugTorqueSingle()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueW4State(channel, 50, 40, forceEnabled: 1, debugTorque: 0);

        WaveManifest manifest = PreviewAttested(Runner(channel), "W4-C");

        Assert.Empty(manifest.GroupTransitions);
        WavePlannedTransition single = Assert.Single(manifest.SingleTransitions);
        Assert.Equal(FieldId.DebugTorque, single.Field);
        Assert.Equal(0, single.From);
        Assert.Equal(1, single.To);
        Assert.Empty(manifest.Deferred);
    }

    [Fact]
    public void Preview_CombinedW4_Unavailable()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueW4State(channel, 50, 40);

        Assert.ThrowsAny<ArgumentException>(() => Runner(channel).Preview("W4"));
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Execute_W4CrossApproval_RefusedOwnerApproval()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        WaveRunner runner = Runner(channel);

        EnqueueW4State(channel, 50, 40);
        WaveManifest manifestA = PreviewAttested(runner, "W4-A");
        EnqueueW4State(channel, 50, 40);
        WaveManifest manifestB = PreviewAttested(runner, "W4-B");
        EnqueueW4State(channel, 50, 40);
        WaveManifest manifestC = PreviewAttested(runner, "W4-C");

        // Independent sub-wave approvals: no hash authorizes another sub-wave.
        foreach ((WaveManifest manifest, WaveManifest other) in new[]
                 {
                     (manifestB, manifestA), (manifestC, manifestA), (manifestA, manifestB), (manifestA, manifestC),
                 })
        {
            WaveExecutionResult result = runner.Execute(manifest, Approval(other));
            Assert.False(result.Completed);
            Assert.Equal("owner-approval", result.Stage);
        }

        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Execute_W4A_HappyPath_FourPacketsRestored()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        WaveRunner runner = Runner(channel);
        long calibrationMagnitude = 50;
        long calibrationSpeed = 40;

        EnqueueW4State(channel, calibrationMagnitude, calibrationSpeed); // preview capture
        WaveManifest manifest = PreviewAttested(runner, "W4-A");
        Assert.Equal(2, manifest.GroupTransitions.Count);

        EnqueueW4State(channel, calibrationMagnitude, calibrationSpeed); // revalidation
        foreach (WavePlannedTransition t in manifest.GroupTransitions)
        {
            EnqueueW4State(channel, calibrationMagnitude, calibrationSpeed); // fresh
            if (t.Field == FieldId.CalibrationMagnitude)
            {
                calibrationMagnitude = t.To;
            }
            else
            {
                calibrationSpeed = t.To;
            }

            EnqueueW4State(channel, calibrationMagnitude, calibrationSpeed); // read-back
        }

        EnqueueW4State(channel, calibrationMagnitude, calibrationSpeed); // post-group verification
        foreach (WavePlannedTransition t in manifest.GroupTransitions.Reverse())
        {
            EnqueueW4State(channel, calibrationMagnitude, calibrationSpeed); // fresh
            if (t.Field == FieldId.CalibrationMagnitude)
            {
                calibrationMagnitude = t.From;
            }
            else
            {
                calibrationSpeed = t.From;
            }

            EnqueueW4State(channel, calibrationMagnitude, calibrationSpeed); // read-back
        }

        EnqueueW4State(channel, calibrationMagnitude, calibrationSpeed); // post-restore verification
        EnqueueW4State(channel, calibrationMagnitude, calibrationSpeed); // final verification

        WaveExecutionResult result = runner.Execute(manifest, Approval(manifest));

        Assert.True(result.Completed, result.ReportText);
        Assert.Equal(4, channel.SentReports.Count); // 2 writes + 2 restores
        Assert.Equal(15, channel.SentReports[0][2]); // CalibrationMagnitude wire id
        Assert.Equal(16, channel.SentReports[2][2]); // first restore: CalibrationSpeed (reverse order)
    }

    [Fact]
    public void Preview_W6A_AdcIdx1GroupOnlyExactTransitions()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueW6State(channel, new W6State());

        WaveManifest manifest = PreviewAttested(Runner(channel), "W6-A");

        Assert.Empty(manifest.SingleTransitions);
        Assert.Equal(
            [FieldId.AdcMinDeadZone, FieldId.AdcMaxDeadZone, FieldId.AdcSmoothing,
             FieldId.AdcToButtonLow, FieldId.AdcToButtonHigh, FieldId.AdcInvert],
            manifest.GroupTransitions.Select(t => t.Field).ToArray());
        Assert.All(manifest.GroupTransitions, t => Assert.Equal(1, t.Index));
        Assert.Equal([0L, 32767L, 50L, 0L, 100L, 0L], manifest.GroupTransitions.Select(t => t.From).ToArray());
        Assert.Equal([100L, 32700L, 60L, 20L, 90L, 1L], manifest.GroupTransitions.Select(t => t.To).ToArray());
        Assert.Contains(manifest.Deferred, d => d.Field == FieldId.PinMode);
        Assert.Contains(manifest.Deferred, d => d.Field == FieldId.ButtonMode);
        Assert.Contains(manifest.Deferred, d => d.Field == FieldId.ExtensionMode);
    }

    [Fact]
    public void Preview_W6B_PinModeGroupOnly()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueW6State(channel, new W6State());

        WaveManifest manifest = PreviewAttested(Runner(channel), "W6-B");

        Assert.Empty(manifest.SingleTransitions);
        Assert.Equal(2, manifest.GroupTransitions.Count);
        Assert.Contains(manifest.GroupTransitions, t => t.Field == FieldId.PinMode && t.Index == 2 && t.From == 0 && t.To == 1);
        Assert.Contains(manifest.GroupTransitions, t => t.Field == FieldId.PinMode && t.Index == 8 && t.From == 0 && t.To == 3);
    }

    [Fact]
    public void Preview_W6C_ButtonModeGroupOnly()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueW6State(channel, new W6State());

        WaveManifest manifest = PreviewAttested(Runner(channel), "W6-C");

        Assert.Empty(manifest.SingleTransitions);
        Assert.Equal(2, manifest.GroupTransitions.Count);
        Assert.Contains(manifest.GroupTransitions, t => t.Field == FieldId.ButtonMode && t.Index == 4 && t.From == 1 && t.To == 2);
        Assert.Contains(manifest.GroupTransitions, t => t.Field == FieldId.ButtonMode && t.Index == 31 && t.From == 1 && t.To == 2);
    }

    [Fact]
    public void Preview_W6D1_SpiParamsOnlyExtensionDeferred()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueW6State(channel, new W6State());

        WaveManifest manifest = PreviewAttested(Runner(channel), "W6-D1");

        Assert.Empty(manifest.SingleTransitions);
        Assert.Equal(
            [FieldId.SpiMode, FieldId.SpiLatchMode, FieldId.SpiLatchDelay, FieldId.SpiClkPulseLength],
            manifest.GroupTransitions.Select(t => t.Field).ToArray());
        Assert.DoesNotContain(manifest.GroupTransitions, t => t.Field == FieldId.ExtensionMode);
        Assert.Contains(manifest.Deferred, d => d.Field == FieldId.ExtensionMode);
    }

    [Fact]
    public void Preview_W6D2_DeferredOnlyRefused()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueW6State(channel, new W6State());

        Assert.ThrowsAny<InvalidOperationException>(() => Runner(channel).Preview("W6-D2"));
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Preview_CombinedW6_Unavailable()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        foreach (string wave in new[] { "W6", "W6-D" })
        {
            EnqueueW6State(channel, new W6State());
            Assert.ThrowsAny<ArgumentException>(() => Runner(channel).Preview(wave));
        }

        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Execute_W6CrossApproval_RefusedOwnerApproval()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        WaveRunner runner = Runner(channel);

        EnqueueW6State(channel, new W6State());
        WaveManifest manifestA = PreviewAttested(runner, "W6-A");
        EnqueueW6State(channel, new W6State());
        WaveManifest manifestB = PreviewAttested(runner, "W6-B");
        EnqueueW6State(channel, new W6State());
        WaveManifest manifestC = PreviewAttested(runner, "W6-C");
        EnqueueW6State(channel, new W6State());
        WaveManifest manifestD = PreviewAttested(runner, "W6-D1");

        foreach ((WaveManifest manifest, WaveManifest other) in new[]
                 {
                     (manifestB, manifestA), (manifestC, manifestA), (manifestD, manifestA),
                     (manifestA, manifestD), (manifestC, manifestB),
                 })
        {
            WaveExecutionResult result = runner.Execute(manifest, Approval(other));
            Assert.False(result.Completed);
            Assert.Equal("owner-approval", result.Stage);
        }

        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Execute_W6A_HappyPath_TwelvePacketsNeighborsUnchanged()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        WaveRunner runner = Runner(channel);
        var state = new W6State();
        EnqueueW6State(channel, state); // preview capture
        WaveManifest manifest = PreviewAttested(runner, "W6-A");

        WaveExecutionResult result = ExecuteGroupCycle(runner, channel, manifest, state, (s, t, v) =>
        {
            switch (t.Field)
            {
                case FieldId.AdcMinDeadZone: s.AdcMin[t.Index] = v; break;
                case FieldId.AdcMaxDeadZone: s.AdcMax[t.Index] = v; break;
                case FieldId.AdcSmoothing: s.AdcSmoothing[t.Index] = v; break;
                case FieldId.AdcToButtonLow: s.AdcLow[t.Index] = v; break;
                case FieldId.AdcToButtonHigh: s.AdcHigh[t.Index] = v; break;
                case FieldId.AdcInvert: s.AdcInvert[t.Index] = v; break;
            }
        });

        Assert.True(result.Completed, result.ReportText); // final full diff=0 incl. neighbors idx0/idx2
        Assert.Equal(12, channel.SentReports.Count);
        Assert.Equal(34, channel.SentReports[0][2]); // AdcMinDeadZone wire id
        Assert.Equal(39, channel.SentReports[6][2]); // first restore: AdcInvert (reverse order)
        Assert.Equal([0L, 32767L, 50L, 0L, 100L, 0L],
            [state.AdcMin[0], state.AdcMax[0], state.AdcSmoothing[0], state.AdcLow[0], state.AdcHigh[0], state.AdcInvert[0]]);
        Assert.Equal([0L, 32767L, 50L, 0L, 100L, 0L],
            [state.AdcMin[2], state.AdcMax[2], state.AdcSmoothing[2], state.AdcLow[2], state.AdcHigh[2], state.AdcInvert[2]]);
    }

    [Fact]
    public void Execute_W6B_HappyPath_FourPackets()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        WaveRunner runner = Runner(channel);
        var state = new W6State();
        EnqueueW6State(channel, state);
        WaveManifest manifest = PreviewAttested(runner, "W6-B");

        WaveExecutionResult result = ExecuteGroupCycle(runner, channel, manifest, state,
            (s, t, v) => s.PinModes[t.Index] = v);

        Assert.True(result.Completed, result.ReportText);
        Assert.Equal(4, channel.SentReports.Count);
        Assert.Equal(28, channel.SentReports[0][2]); // PinMode wire id
        Assert.Equal(8, channel.SentReports[2][3]); // first restore packet: PinMode idx8 (reverse)
    }

    [Fact]
    public void Execute_W6C_HappyPath_FourPackets()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        WaveRunner runner = Runner(channel);
        var state = new W6State();
        EnqueueW6State(channel, state);
        WaveManifest manifest = PreviewAttested(runner, "W6-C");

        WaveExecutionResult result = ExecuteGroupCycle(runner, channel, manifest, state,
            (s, t, v) => s.ButtonModes[t.Index] = v);

        Assert.True(result.Completed, result.ReportText);
        Assert.Equal(4, channel.SentReports.Count);
        Assert.Equal(29, channel.SentReports[0][2]); // ButtonMode wire id
        Assert.Equal(31, channel.SentReports[2][3]); // first restore packet: ButtonMode idx31 (reverse)
        Assert.All(state.ButtonModes, v => Assert.Equal(1, v));
    }

    [Fact]
    public void Execute_W6D1_HappyPath_EightPacketsExtensionUntouched()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        WaveRunner runner = Runner(channel);
        var state = new W6State();
        EnqueueW6State(channel, state);
        WaveManifest manifest = PreviewAttested(runner, "W6-D1");

        WaveExecutionResult result = ExecuteGroupCycle(runner, channel, manifest, state, (s, t, v) =>
        {
            switch (t.Field)
            {
                case FieldId.ExtensionMode: s.ExtensionMode = v; break; // never in W6-D1 manifest
                case FieldId.SpiMode: s.SpiMode = v; break;
                case FieldId.SpiLatchMode: s.SpiLatchMode = v; break;
                case FieldId.SpiLatchDelay: s.SpiLatchDelay = v; break;
                case FieldId.SpiClkPulseLength: s.SpiClkPulseLength = v; break;
            }
        });

        Assert.True(result.Completed, result.ReportText);
        Assert.Equal(8, channel.SentReports.Count);
        Assert.Equal(33, channel.SentReports[4][2]); // first restore: SpiClkPulseLength (reverse order)
        Assert.DoesNotContain(channel.SentReports, p => p[2] == 27); // ExtensionMode never written
        Assert.Equal(0, state.ExtensionMode);
        Assert.All(state.PinModes, v => Assert.Equal(0, v));
    }

    [Fact]
    public void Preview_W5_PGainOutsideProvenPair_IsDeferred()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        Dictionary<FieldId, long> state = DefaultState();
        state[FieldId.PGain] = 20;
        EnqueueState(channel, state);

        WaveManifest manifest = Runner(channel).Preview("W5-A");

        Assert.Contains(manifest.Deferred, d => d.Field == FieldId.PGain);
        Assert.DoesNotContain(manifest.GroupTransitions, t => t.Field == FieldId.PGain);
    }

    [Fact]
    public void Preview_W1A_NoOpTransitionListedAndExcludedFromGroup()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        Dictionary<FieldId, long> state = DefaultState();
        state[FieldId.StaticDampeningStrength] = 3; // already at W1 target
        EnqueueState(channel, state);

        WaveManifest manifest = Runner(channel).Preview("W1-A");

        Assert.Contains(manifest.NoOps, n => n.Field == FieldId.StaticDampeningStrength && n.Value == 3);
        Assert.DoesNotContain(manifest.GroupTransitions, t => t.Field == FieldId.StaticDampeningStrength);
    }

    // ---- fix2: session binding (A-2), safety attestations (A-4) ----------------

    [Fact]
    public void Execute_FromLoadedJson_RefusedSessionBinding()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        WaveRunner runner = Runner(channel);
        EnqueueState(channel, state);
        WaveManifest manifest = PreviewAttested(runner, "W1-A");

        WaveManifest loaded = WaveManifest.FromJson(manifest.ToJson());
        var freshRunner = new WaveRunner(channel, new FirmwareCompatibility());
        WaveExecutionResult result = freshRunner.Execute(loaded, Approval(loaded));

        Assert.False(result.Completed);
        Assert.Equal("session-binding", result.Stage);
        Assert.Empty(channel.SentReports);
    }

    private sealed class FlipChannel(ProbeFakeChannel inner) : IFFBeastChannel
    {
        private Guid _generation = inner.SessionGeneration;
        public Guid SessionGeneration => _generation;
        public void FlipGeneration() => _generation = Guid.NewGuid();
        public bool IsConnected => inner.IsConnected;
        public bool IsPoisoned => inner.IsPoisoned;
        public bool PhysicalReleaseFailed => inner.PhysicalReleaseFailed;
        public bool HasTerminalDisconnect => inner.HasTerminalDisconnect;
        public Task PhysicalCloseCompletion => inner.PhysicalCloseCompletion;
        public HidDeviceCandidate Candidate => inner.Candidate;
        public byte[] GetFeatureReport(byte reportId) => inner.GetFeatureReport(reportId);
        public void SendOutputReport(ReadOnlySpan<byte> apiBuffer, WriteAuthorization? authorization = null)
            => inner.SendOutputReport(apiBuffer, authorization);
        public void SendSaveReport(ReadOnlySpan<byte> apiBuffer, SaveAuthorization? authorization = null)
            => inner.SendSaveReport(apiBuffer, authorization);
        public void SendGenericCommandReport(ReadOnlySpan<byte> apiBuffer, GenericCommandAuthorization? authorization = null)
            => inner.SendGenericCommandReport(apiBuffer, authorization);
        public event EventHandler<HidInputReportEventArgs>? InputReceived
        {
            add => inner.InputReceived += value;
            remove => inner.InputReceived -= value;
        }
        public event EventHandler? Disconnected
        {
            add => inner.Disconnected += value;
            remove => inner.Disconnected -= value;
        }
        public void Dispose() => inner.Dispose();
    }

    [Fact]
    public void Execute_GenerationFlipAfterPreview_RefusedSessionBinding()
    {
        var inner = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        var channel = new FlipChannel(inner);
        Dictionary<FieldId, long> state = DefaultState();
        EnqueueState(inner, state); // preview capture (through wrapper, same queue)
        var runner = new WaveRunner(channel, new FirmwareCompatibility());
        WaveManifest manifest = PreviewAttested(runner, "W1-A");

        channel.FlipGeneration(); // reconnect of the same device/settings
        WaveExecutionResult result = runner.Execute(manifest, Approval(manifest));

        Assert.False(result.Completed);
        Assert.Equal("session-binding", result.Stage);
        Assert.Empty(inner.SentReports);
    }

    [Fact]
    public void Execute_MissingSafetyAttestation_RefusedNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        WaveRunner runner = Runner(channel);
        EnqueueState(channel, state);
        WaveManifest manifest = runner.Preview("W1-A"); // no attestations recorded

        WaveExecutionResult result = runner.Execute(manifest, Approval(manifest));

        Assert.False(result.Completed);
        Assert.Equal("safety-attestation", result.Stage);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Preview_W1B_OnlyIntegratedSpringSingle()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        Dictionary<FieldId, long> state = DefaultState();
        EnqueueState(channel, state);

        WaveManifest manifest = PreviewAttested(Runner(channel), "W1-B");

        Assert.Equal("W1-B", manifest.WaveId);
        Assert.Empty(manifest.GroupTransitions);
        WavePlannedTransition single = Assert.Single(manifest.SingleTransitions);
        Assert.Equal(FieldId.IntegratedSpringStrength, single.Field);
        Assert.Equal(0, single.From);
        Assert.Equal(5, single.To); // owner-minimal step (W1-B: 0->5% only)
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void CombinedW1AndW2_NoLongerExist()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueState(channel, DefaultState());

        Assert.Throws<ArgumentOutOfRangeException>(() => Runner(channel).Preview("W1"));
        EnqueueState(channel, DefaultState());
        Assert.Throws<ArgumentOutOfRangeException>(() => Runner(channel).Preview("W2"));
    }

    [Fact]
    public void Execute_W1B_HappyPath_SingleCycleRestored()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        WaveRunner runner = Runner(channel);
        EnqueueState(channel, state); // preview capture
        WaveManifest manifest = PreviewAttested(runner, "W1-B");
        WavePlannedTransition single = manifest.SingleTransitions.Single();

        EnqueueState(channel, state); // revalidation
        EnqueueState(channel, state); // write fresh
        state[FieldId.IntegratedSpringStrength] = single.To;
        EnqueueState(channel, state); // write read-back
        EnqueueState(channel, state); // runner post-write verification capture
        EnqueueState(channel, state); // restore fresh
        state[FieldId.IntegratedSpringStrength] = single.From;
        EnqueueState(channel, state); // restore read-back
        EnqueueState(channel, state); // final verification capture

        WaveExecutionResult result = runner.Execute(manifest, Approval(manifest));

        Assert.True(result.Completed, result.ReportText);
        Assert.Equal(2, channel.SentReports.Count); // write + restore only
        Assert.Equal(43, channel.SentReports[0][2]);
    }

    [Fact]
    public void Execute_W1BWithW1AApproval_RefusedOwnerApproval()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        WaveRunner runner = Runner(channel);
        EnqueueState(channel, state);
        WaveManifest manifestA = PreviewAttested(runner, "W1-A");
        EnqueueState(channel, state);
        WaveManifest manifestB = PreviewAttested(runner, "W1-B");

        // W1-A and W1-B have independent approvals: A's hash cannot authorize B.
        WaveExecutionResult result = runner.Execute(manifestB, Approval(manifestA));

        Assert.False(result.Completed);
        Assert.Equal("owner-approval", result.Stage);
        Assert.Empty(channel.SentReports);
    }

    // ---- fix2: Unknown-range trial transitions (E8.5.2 W3 fix) ----------------

    private static SettingsWriter TrialWriter(ProbeFakeChannel channel, params AuthorizedWriteTransition[] transitions)
        => new(channel, new FirmwareCompatibility(),
            new TrialAdmission("W-test", V2611, true, transitions));

    [Fact]
    public void Trial_MotionRangeUnknownRange_WriteAndRestoreAppliedVerified()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        state[FieldId.MotionRange] = 540;
        var writer = TrialWriter(channel,
            new AuthorizedWriteTransition(FieldId.MotionRange, 0, 540, 720, false),
            new AuthorizedWriteTransition(FieldId.MotionRange, 0, 720, 540, true));
        EnqueueState(channel, state); // expected capture
        SettingsSnapshot expected = writer.CaptureSnapshot();

        EnqueueState(channel, state); // fresh
        state[FieldId.MotionRange] = 720;
        EnqueueState(channel, state); // read-back
        SettingsWriteResult write = writer.WriteFieldAndVerify(expected, FieldId.MotionRange, 0, 720);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, write.Outcome);

        EnqueueState(channel, state); // after-write snapshot for restore expectation
        SettingsSnapshot afterWrite = writer.CaptureSnapshot();
        EnqueueState(channel, state); // restore fresh
        state[FieldId.MotionRange] = 540;
        EnqueueState(channel, state); // restore read-back
        SettingsWriteResult restore = writer.RestoreFieldAndVerify(afterWrite, FieldId.MotionRange, 0, 540);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, restore.Outcome);
        Assert.Equal(2, channel.SentReports.Count);
    }

    [Fact]
    public void Trial_SoftStopRangeUnknownRange_WriteAndRestoreAppliedVerified()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        state[FieldId.SoftStopRange] = 10;
        var writer = TrialWriter(channel,
            new AuthorizedWriteTransition(FieldId.SoftStopRange, 0, 10, 20, false),
            new AuthorizedWriteTransition(FieldId.SoftStopRange, 0, 20, 10, true));
        EnqueueState(channel, state);
        SettingsSnapshot expected = writer.CaptureSnapshot();

        EnqueueState(channel, state);
        state[FieldId.SoftStopRange] = 20;
        EnqueueState(channel, state);
        SettingsWriteResult write = writer.WriteFieldAndVerify(expected, FieldId.SoftStopRange, 0, 20);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, write.Outcome);

        EnqueueState(channel, state);
        SettingsSnapshot afterWrite = writer.CaptureSnapshot();
        EnqueueState(channel, state);
        state[FieldId.SoftStopRange] = 10;
        EnqueueState(channel, state);
        SettingsWriteResult restore = writer.RestoreFieldAndVerify(afterWrite, FieldId.SoftStopRange, 0, 10);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, restore.Outcome);
        Assert.Equal(2, channel.SentReports.Count);
    }

    [Fact]
    public void UnknownRangeField_WithoutTrial_DeniedNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        state[FieldId.MotionRange] = 540;
        var writer = new SettingsWriter(channel, new FirmwareCompatibility());
        EnqueueState(channel, state);
        SettingsSnapshot expected = writer.CaptureSnapshot();
        EnqueueState(channel, state); // fresh

        // E8.6 PRO ranges: MotionRange 720 is range-admitted; 2701 is outside
        // every admission (range ends 2700, pairs end at 720) and stays denied.
        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.MotionRange, 0, 2701);

        Assert.Equal(SettingsWriteOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void UnknownRangeTrial_TargetOutsideApprovedTransition_DeniedNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        state[FieldId.MotionRange] = 540;
        var writer = TrialWriter(channel,
            new AuthorizedWriteTransition(FieldId.MotionRange, 0, 540, 720, false),
            new AuthorizedWriteTransition(FieldId.MotionRange, 0, 720, 540, true));
        EnqueueState(channel, state);
        SettingsSnapshot expected = writer.CaptureSnapshot();
        EnqueueState(channel, state); // fresh

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.MotionRange, 0, 721);

        Assert.Equal(SettingsWriteOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void KnownRangeField_TrialTransitionBeyondDocumentedRange_StillDenied()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        Dictionary<FieldId, long> state = DefaultState();
        // DynamicDampening read-back from ProbeBuffers defaults to 0xBEEF = 48879 on 2611/PRO.
        var writer = TrialWriter(channel,
            new AuthorizedWriteTransition(FieldId.DynamicDampeningStrength, 0, 48879, 150, false));
        EnqueueState(channel, state);
        SettingsSnapshot expected = writer.CaptureSnapshot();
        EnqueueState(channel, state); // fresh

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.DynamicDampeningStrength, 0, 150);

        Assert.Equal(SettingsWriteOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }
}

/// <summary>Serializes lockout-sensitive test classes (process-wide write lockout is shared state).</summary>
[CollectionDefinition("ProcessWideState", DisableParallelization = true)]
public sealed class ProcessLockoutCollection
{
}
