using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

/// <summary>
/// E8.5.1 infrastructure tests on fake transport only (no HID): proof registry,
/// generalized writer, connection-generation binding (R1), Busy serialization
/// (R2), exact vs range proof (R3) and packet-exact assertions. The former
/// nonstandard-sibling guard (R4) was removed in E2 (RH-10): single-index
/// packets never retransmit neighbors, so nonstandard actuals no longer block
/// writes — see the E2 sibling tests below. D06 token re-validation (R5),
/// generalized Save (R6).
/// </summary>
[Collection("ProcessWideState")]
public sealed class E851Tests
{
    public E851Tests() => ProcessWriteLockout.ResetForTests();
    private static readonly FirmwareVersion V2611 = new(1, 26, 1, 1);

    // ---- helpers -----------------------------------------------------------

    private static byte[] EffectWithStatic(int staticValue, int pgainUnused = 0)
    {
        _ = pgainUnused;
        byte[] buffer = ProbeBuffers.Effect();
        buffer[1 + 2] = (byte)staticValue;
        buffer[1 + 3] = (byte)(staticValue >> 8);
        return buffer;
    }

    private static byte[] HardwareWith(int pgain, int braking = 70, int amplifierGain = 1)
    {
        byte[] buffer = ProbeBuffers.Hardware(amplifierGain: amplifierGain);
        buffer[1 + 4] = (byte)pgain;
        buffer[1 + 11] = (byte)braking;
        return buffer;
    }

    private static byte[] GpioWithPinModes(params byte[] pinModes)
    {
        byte[] buffer = ProbeBuffers.Gpio();
        buffer[1 + 0] = 0; // ExtensionMode Disabled (standard)
        for (int i = 0; i < 10; i++)
        {
            buffer[1 + 1 + i] = i < pinModes.Length ? pinModes[i] : (byte)0;
        }

        return buffer;
    }

    private static void EnqueueSnapshot(
        ProbeFakeChannel channel, int staticValue = 2, int pgain = 10, int braking = 70,
        byte[]? gpioBuffer = null, bool registered = true, byte[]? adcBuffer = null,
        FirmwareVersion? firmware = null)
    {
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId,
            ProbeBuffers.License(firmware ?? V2611, registered: registered));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId,
            HardwareWith(pgain, braking));
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, EffectWithStatic(staticValue));
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, gpioBuffer ?? GpioWithPinModes());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, adcBuffer ?? ProbeBuffers.Adc());
    }

    private static byte[] AdcWith(FieldId field, int index, long value)
    {
        byte[] buffer = ProbeBuffers.Adc();
        (int offset, int width) = field switch
        {
            FieldId.AdcMinDeadZone => (0, 2),
            FieldId.AdcMaxDeadZone => (6, 2),
            FieldId.AdcSmoothing => (12, 1),
            FieldId.AdcToButtonLow => (15, 1),
            FieldId.AdcToButtonHigh => (18, 1),
            FieldId.AdcInvert => (21, 1),
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        if (width == 2)
        {
            int at = 1 + offset + index * 2;
            buffer[at] = (byte)value;
            buffer[at + 1] = (byte)(value >> 8);
        }
        else
        {
            buffer[1 + offset + index] = (byte)value;
        }

        return buffer;
    }

    private static FirmwareCompatibility MatrixWithRegistry(params ProofEntry[] entries)
        => new(new ProofRegistry(entries));

    // ---- proof registry (R3) ----------------------------------------------

    [Fact]
    public void Registry_BaselineExactTransitions_DoNotAdmitOtherValues()
    {
        // E8.6 two-layer baseline: exact transitions admit their proven values;
        // range-admitted fields (Static 0-100 catalog, PGain 0-100 reference,
        // EncoderCPR 1-65535 owner-approved PRO ranges) admit inside their
        // range; values outside every admission still refuse.
        var matrix = new FirmwareCompatibility();

        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.StaticDampeningStrength, V2611, true, 0, 3).Kind);
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.StaticDampeningStrength, V2611, true, 0, 50).Kind);
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.PGain, V2611, true, 0, 11).Kind);
        var pgain50 = matrix.Evaluate(FieldId.PGain, V2611, true, 0, 50);
        Assert.Equal(WriteDecisionKind.WriteAdmitted, pgain50.Kind);
        var cprOther = matrix.Evaluate(FieldId.EncoderCPR, V2611, true, 0, 4000);
        Assert.Equal(WriteDecisionKind.WriteAdmitted, cprOther.Kind); // 1-65535 range admission
        var spiBelowMin = matrix.Evaluate(FieldId.SpiLatchDelay, V2611, true, 0, 0);
        Assert.Equal(WriteDecisionKind.Denied, spiBelowMin.Kind);
        Assert.Equal(WriteDenyReason.SemanticRangeNotConfirmed, spiBelowMin.Reason);
    }

    [Fact]
    public void Registry_RangeAdmission_AdmitsOnlyInsideRangeAndLicenseScope()
    {
        var registry = new ProofRegistry(
        [
            ProofEntry.Range(FieldId.BrakingLimit, V2611, true, 0, 100, "W2 group bench (fake for E8.5.1 tests)"),
        ]);
        var matrix = MatrixWithRegistryVia(registry);

        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.BrakingLimit, V2611, true, 0, 80).Kind);
        Assert.Equal(WriteDecisionKind.Denied,
            matrix.Evaluate(FieldId.BrakingLimit, V2611, true, 0, 101).Kind);
        // PRO proof never applies to Light.
        Assert.Equal(WriteDecisionKind.Denied,
            matrix.Evaluate(FieldId.BrakingLimit, V2611, false, 0, 80).Kind);
    }

    private static FirmwareCompatibility MatrixWithRegistryVia(ProofRegistry registry)
        => new(registry);

    // ---- generalized writer: product exact path ----------------------------

    [Fact]
    public void Writer_StaticExactBaseline_AppliedVerifiedSinglePacket()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2); // expected
        EnqueueSnapshot(channel, staticValue: 2); // fresh
        EnqueueSnapshot(channel, staticValue: 3); // read-back
        var writer = new SettingsWriter(channel, new FirmwareCompatibility());
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, 0, 3);

        Assert.Equal(SettingsWriteOutcome.AppliedVerified, result.Outcome);
        Assert.Single(channel.SentReports);
        byte[] packet = channel.SentReports[0];
        Assert.Equal(0xA3, packet[0]);
        Assert.Equal(0x14, packet[1]);
        Assert.Equal(8, packet[2]);
        Assert.Equal(0, packet[3]);
        Assert.Equal(3, packet[4]);
    }

    [Fact]
    public void Writer_TrialGrant_OutsideExactScope_DeniedNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2); // expected
        EnqueueSnapshot(channel, staticValue: 2); // fresh
        var trial = new TrialAdmission("W1-test", V2611, true,
            [new AuthorizedWriteTransition(FieldId.StaticDampeningStrength, 0, 2, 3, false)]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(), trial);
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, 0, 50);

        Assert.Equal(SettingsWriteOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    // ---- D06 + Busy + generation (R1/R2/R5) --------------------------------

    /// <summary>Holds the shared channel gate on a background thread until released (Busy tests).</summary>
    internal sealed class GateHolder
    {
        private readonly ManualResetEventSlim _acquired = new(false);
        private readonly ManualResetEventSlim _release = new(false);
        private readonly Task _task;

        public GateHolder(IFFBeastChannel channel)
        {
            _task = Task.Run(() =>
            {
                using IDisposable? lease = ChannelOperationGate.For(channel).TryAcquireLease();
                _acquired.Set();
                _release.Wait();
            });
        }

        public Task Acquired => Task.Run(() => _acquired.Wait());
        public Task Completion => _task;
        public void Release() => _release.Set();
    }

    private sealed class BlockingConfirmation : ISettingsConfirmation
    {
        private readonly ManualResetEventSlim _entered = new(false);
        private readonly ManualResetEventSlim _release = new(false);
        public Task Entered => Task.Run(() => _entered.Wait());
        public void Release() => _release.Set();
        public ConfirmationDecision Confirm(ConfirmationRequest request)
        {
            _entered.Set();
            _release.Wait(TimeSpan.FromSeconds(30));
            return ConfirmationDecision.Granted;
        }
    }

    [Fact]
    public async Task Writer_ConcurrentOperation_IsBusy_NotQueued()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, braking: 70); // expected
        EnqueueSnapshot(channel, braking: 70); // fresh
        EnqueueSnapshot(channel, braking: 70); // recheck after confirmation
        EnqueueSnapshot(channel, braking: 80); // read-back
        var registry = new ProofRegistry(
        [
            ProofEntry.Range(FieldId.BrakingLimit, V2611, true, 0, 100, "W2 group bench (fake for E8.5.1 tests)"),
        ]);
        var confirmation = new BlockingConfirmation();
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(registry),
            confirmation: confirmation);
        SettingsSnapshot expected = writer.CaptureSnapshot();

        Task<SettingsWriteResult> outer = Task.Run(
            () => writer.WriteFieldAndVerify(expected, FieldId.BrakingLimit, 0, 80));
        await confirmation.Entered;

        SettingsWriteResult busy = writer.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, 0, 3);
        Assert.Equal(SettingsWriteOutcome.Busy, busy.Outcome);
        Assert.Empty(channel.SentReports);

        confirmation.Release();
        SettingsWriteResult result = await outer;
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, result.Outcome);
        Assert.Single(channel.SentReports);
    }

    private sealed class GenerationFlipChannel(ProbeFakeChannel inner) : IFFBeastChannel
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

    private sealed class FlippingConfirmation(GenerationFlipChannel channel) : ISettingsConfirmation
    {
        public ConfirmationDecision Confirm(ConfirmationRequest request)
        {
            channel.FlipGeneration();
            return ConfirmationDecision.Granted;
        }
    }

    [Fact]
    public void Writer_GenerationFlipDuringConfirmation_InvalidatesWithoutSend()
    {
        var inner = new ProbeFakeChannel(ProbeBuffers.Candidate());
        var channel = new GenerationFlipChannel(inner);
        EnqueueSnapshot(inner, braking: 70); // expected
        EnqueueSnapshot(inner, braking: 70); // fresh
        EnqueueSnapshot(inner, braking: 70); // recheck after (invalidating) confirmation
        var registry = new ProofRegistry(
        [
            ProofEntry.Range(FieldId.BrakingLimit, V2611, true, 0, 100, "W2 group bench (fake for E8.5.1 tests)"),
        ]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(registry),
            confirmation: new FlippingConfirmation(channel));
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.BrakingLimit, 0, 80);

        Assert.Equal(SettingsWriteOutcome.ConfirmationDenied, result.Outcome);
        Assert.Empty(inner.SentReports);
    }

    [Fact]
    public void Writer_D06ConfirmationDenied_NothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, braking: 70);
        EnqueueSnapshot(channel, braking: 70);
        var registry = new ProofRegistry(
        [
            ProofEntry.Range(FieldId.BrakingLimit, V2611, true, 0, 100, "W2 group bench (fake for E8.5.1 tests)"),
        ]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(registry),
            confirmation: new FixedConfirmation(ConfirmationDecision.Denied));
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.BrakingLimit, 0, 80);

        Assert.Equal(SettingsWriteOutcome.ConfirmationDenied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    private sealed class FixedConfirmation(ConfirmationDecision decision) : ISettingsConfirmation
    {
        public ConfirmationDecision Confirm(ConfirmationRequest request) => decision;
    }

    /// <summary>E5: recording confirmation provider (mutable decision so one
    /// writer can deny then grant in the retry test).</summary>
    private sealed class CountingConfirmation : ISettingsConfirmation
    {
        public ConfirmationDecision Decision { get; set; } = ConfirmationDecision.Denied;
        public List<ConfirmationRequest> Requests { get; } = [];

        public ConfirmationDecision Confirm(ConfirmationRequest request)
        {
            Requests.Add(request);
            return Decision;
        }
    }

    // ---- E5: five-field shared confirmation set ----------------------------

    /// <summary>E5: the confirmation set is exactly the five owner-approved
    /// engineering fields; representative non-set fields stay unconfirmed.</summary>
    [Fact]
    public void ConfirmationFields_Requires_ExactlyTheFive()
    {
        Assert.True(SettingsConfirmationFields.Requires(FieldId.BrakingLimit));
        Assert.True(SettingsConfirmationFields.Requires(FieldId.PolePairs));
        Assert.True(SettingsConfirmationFields.Requires(FieldId.EncoderCPR));
        Assert.True(SettingsConfirmationFields.Requires(FieldId.PGain));
        Assert.True(SettingsConfirmationFields.Requires(FieldId.IGain));

        Assert.False(SettingsConfirmationFields.Requires(FieldId.EncoderDirection));
        Assert.False(SettingsConfirmationFields.Requires(FieldId.ForceDirection));
        Assert.False(SettingsConfirmationFields.Requires(FieldId.StaticDampeningStrength));
        Assert.False(SettingsConfirmationFields.Requires(FieldId.PowerLimit));
        Assert.False(SettingsConfirmationFields.Requires(FieldId.TotalEffectStrength));
        Assert.False(SettingsConfirmationFields.Requires(FieldId.MotionRange));
    }

    private static DeferredApplyOperationTests.DeferredFakeChannel ImmediateChannel(Action<DeferredApplyOperationTests.DeferredFakeChannel> seed)
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel
        {
            Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Immediate,
            Registered = true,
        };
        seed(channel);
        return channel;
    }

    /// <summary>E5: for every confirmation field, a denying provider is asked
    /// exactly once with the exact bound request and nothing is sent; a
    /// non-confirmation control field writes without any ask.</summary>
    [Theory]
    [InlineData(FieldId.BrakingLimit, 70, 80)]
    [InlineData(FieldId.PolePairs, 15, 16)]
    [InlineData(FieldId.EncoderCPR, 4096, 4095)]
    [InlineData(FieldId.PGain, 10, 11)]
    [InlineData(FieldId.IGain, 100, 110)]
    public void Writer_ConfirmDeny_BlocksAllFive_ExactlyOneBoundRequest(FieldId field, long from, long to)
    {
        var channel = ImmediateChannel(c =>
        {
            c.BrakingVisible = 70;
            c.PolePairsVisible = 15;
            c.CprVisible = 4096;
            c.PGainVisible = 10;
            c.IGainVisible = 100;
        });
        var counting = new CountingConfirmation { Decision = ConfirmationDecision.Denied };
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(), confirmation: counting);
        SettingsSnapshot expected = writer.CaptureSnapshot();
        Assert.Equal(from, expected.GetValue(field, 0));

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, field, 0, to);

        Assert.Equal(SettingsWriteOutcome.ConfirmationDenied, result.Outcome);
        Assert.Empty(channel.SentReports);
        ConfirmationRequest request = Assert.Single(counting.Requests);
        Assert.Equal(field, request.Field);
        Assert.Equal(0, request.Index);
        Assert.Equal(from, request.From);
        Assert.Equal(to, request.To);
        Assert.Equal(V2611, request.Tuple);
        Assert.True(request.IsRegistered);
        Assert.Equal(channel.SessionGeneration, request.Generation);
    }

    /// <summary>E5: without any provider, a PGain write fails closed
    /// (ConfirmationDenied, nothing sent) — the pre-E5 silent success is gone.</summary>
    [Fact]
    public void Writer_PGainWithoutProvider_DeniedNothingSent()
    {
        var channel = ImmediateChannel(c => c.PGainVisible = 10);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility());
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.PGain, 0, 11);

        Assert.Equal(SettingsWriteOutcome.ConfirmationDenied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    /// <summary>E5: a control field never asks the provider and writes
    /// normally with the same counting provider attached.</summary>
    [Fact]
    public void Writer_NonConfirmationField_NeverAsked_Applies()
    {
        var channel = ImmediateChannel(c => c.StaticDampeningVisible = 2);
        var counting = new CountingConfirmation { Decision = ConfirmationDecision.Denied };
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(), confirmation: counting);
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, 0, 3);

        Assert.Equal(SettingsWriteOutcome.AppliedVerified, result.Outcome);
        Assert.Empty(counting.Requests);
        Assert.Single(channel.SentReports);
    }

    /// <summary>E5: denial does not latch anything in Core — the same field
    /// retried with a grant applies exactly once (second ask).</summary>
    [Fact]
    public void Writer_DeniedThenGranted_RetrySameFieldAppliesOnce()
    {
        var channel = ImmediateChannel(c => c.PGainVisible = 10);
        var counting = new CountingConfirmation { Decision = ConfirmationDecision.Denied };
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(), confirmation: counting);
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult denied = writer.WriteFieldAndVerify(expected, FieldId.PGain, 0, 11);
        Assert.Equal(SettingsWriteOutcome.ConfirmationDenied, denied.Outcome);
        Assert.Empty(channel.SentReports);

        counting.Decision = ConfirmationDecision.Granted;
        SettingsWriteResult granted = writer.WriteFieldAndVerify(expected, FieldId.PGain, 0, 11);

        Assert.Equal(SettingsWriteOutcome.AppliedVerified, granted.Outcome);
        Assert.Single(channel.SentReports);
        Assert.Equal(2, counting.Requests.Count);
    }

    // ---- nonstandard sibling guard (R4) ------------------------------------

    // E2 (RH-10): the nonstandard-sibling block is gone — the 0x14 packet
    // carries only the target index, so a nonstandard neighbor neither
    // retransmits nor blocks; the previous asserting test
    // (Writer_NonstandardSibling_BlocksEvenRestoringWrite) is rewritten to
    // the approved semantics: independent and restoring writes both apply,
    // one single-index packet each, neighbors unchanged in read-back.
    [Fact]
    public void Writer_NonstandardSibling_RestoringAndIndependentWritesApply()
    {
        byte[] gpio = GpioWithPinModes(0, 0, 0, 0, 0, 0, 0, 0, 2, 0); // Z0 = Analog (nonstandard for Setup)
        byte[] gpioAfterOther = GpioWithPinModes(0, 0, 0, 0, 0, 0, 0, 0, 2, 3);
        byte[] gpioAfterRestore = GpioWithPinModes(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, gpioBuffer: gpio); // expected
        EnqueueSnapshot(channel, gpioBuffer: gpio); // fresh (other-index write)
        EnqueueSnapshot(channel, gpioBuffer: gpioAfterOther); // read-back
        EnqueueSnapshot(channel, gpioBuffer: gpio); // fresh (restoring write; scripted device state)
        EnqueueSnapshot(channel, gpioBuffer: gpioAfterRestore); // read-back
        var trial = new TrialAdmission("W6-test", V2611, true,
        [
            new AuthorizedWriteTransition(FieldId.PinMode, 9, 0, 3, false),
            new AuthorizedWriteTransition(FieldId.PinMode, 8, 2, 0, false),
        ]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(), trial);
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult otherIndex = writer.WriteFieldAndVerify(expected, FieldId.PinMode, 9, 3);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, otherIndex.Outcome);

        SettingsWriteResult restoring = writer.WriteFieldAndVerify(expected, FieldId.PinMode, 8, 0);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, restoring.Outcome);

        Assert.Equal(2, channel.SentReports.Count);
        byte[] first = channel.SentReports[0];
        Assert.Equal(28, first[2]); // PinMode wire id, target index only
        Assert.Equal(9, first[3]);
        Assert.Equal(3, first[4]);
        byte[] second = channel.SentReports[1];
        Assert.Equal(28, second[2]);
        Assert.Equal(8, second[3]);
        Assert.Equal(0, second[4]);
    }

    // E2 follow-up (2026-12-14): the PIN8 hardware proof is recorded as exact
    // transitions in the baseline registry — PRO idx7 values 0/8 admitted,
    // Light and other pins unchanged (no field proof there).
    [Fact]
    public void PinModeBrakingPwm_ProofScopedToIdx7Pro()
    {
        var matrix = new FirmwareCompatibility();

        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.PinMode, V2611, true, 7, 8).Kind);
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.PinMode, V2611, true, 7, 0).Kind);
        Assert.NotEqual(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.PinMode, V2611, true, 3, 8).Kind);
        Assert.Equal(WriteDenyReason.NotRegisteredLightPolicy,
            matrix.Evaluate(FieldId.PinMode, V2611, false, 7, 8).Reason);
    }

    [Fact]
    public void Writer_ExtensionModeNonstandardActual_RepairApplies()
    {
        byte[] gpio = GpioWithPinModes();
        gpio[1 + 0] = 3; // ExtensionMode actual outside the offered {0,1}
        byte[] gpioAfter = (byte[])gpio.Clone();
        gpioAfter[1 + 0] = 1;
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, gpioBuffer: gpio); // expected
        EnqueueSnapshot(channel, gpioBuffer: gpio); // fresh
        EnqueueSnapshot(channel, gpioBuffer: gpioAfter); // read-back
        var trial = new TrialAdmission("W6-test", V2611, true,
            [new AuthorizedWriteTransition(FieldId.ExtensionMode, 0, 3, 1, false)]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(), trial);
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.ExtensionMode, 0, 1);

        Assert.Equal(SettingsWriteOutcome.AppliedVerified, result.Outcome);
        Assert.Single(channel.SentReports);
        byte[] packet = channel.SentReports[0];
        Assert.Equal(27, packet[2]); // ExtensionMode wire id
        Assert.Equal(0, packet[3]);
        Assert.Equal(1, packet[4]);
    }

    // ---- group execution (R2/1.1) ------------------------------------------

    [Fact]
    public void Group_HappyPath_AppliesSequentiallyAndCompletes()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2, pgain: 10); // expected
        EnqueueSnapshot(channel, staticValue: 2, pgain: 10); // op1 fresh
        EnqueueSnapshot(channel, staticValue: 3, pgain: 10); // op1 read-back
        EnqueueSnapshot(channel, staticValue: 3, pgain: 10); // op2 fresh
        EnqueueSnapshot(channel, staticValue: 3, pgain: 10); // op2 recheck after confirmation (E5)
        EnqueueSnapshot(channel, staticValue: 3, pgain: 11); // op2 read-back
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(),
            confirmation: new FixedConfirmation(ConfirmationDecision.Granted), journal: null); // E5: PGain now requires confirmation
        SettingsSnapshot expected = writer.CaptureSnapshot();

        GroupWriteResult group = writer.ExecuteGroup(expected,
        [
            new GroupWriteOperation(FieldId.StaticDampeningStrength, 0, 2, 3),
            new GroupWriteOperation(FieldId.PGain, 0, 10, 11),
        ]);

        Assert.True(group.Completed);
        Assert.Equal(2, group.Results.Count);
        Assert.All(group.Results, r => Assert.Equal(SettingsWriteOutcome.AppliedVerified, r.Outcome));
        Assert.Equal(2, channel.SentReports.Count);
    }

    [Fact]
    public void Group_StopsAtFirstFailure_NoFurtherSendsNoRollback()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2, pgain: 10); // expected
        EnqueueSnapshot(channel, staticValue: 2, pgain: 10); // op1 fresh
        EnqueueSnapshot(channel, staticValue: 3, pgain: 10); // op1 read-back
        EnqueueSnapshot(channel, staticValue: 3, pgain: 10); // op2 fresh (policy denies PGain 101 before send; 99 is in-range since E8.6)
        var writer = new SettingsWriter(channel, new FirmwareCompatibility());
        SettingsSnapshot expected = writer.CaptureSnapshot();

        GroupWriteResult group = writer.ExecuteGroup(expected,
        [
            new GroupWriteOperation(FieldId.StaticDampeningStrength, 0, 2, 3),
            new GroupWriteOperation(FieldId.PGain, 0, 10, 101),
            new GroupWriteOperation(FieldId.PGain, 0, 10, 11),
        ]);

        Assert.False(group.Completed);
        Assert.Equal(1, group.FailedIndex);
        Assert.Equal(2, group.Results.Count);
        Assert.Equal(SettingsWriteOutcome.Denied, group.Results[1].Outcome);
        Assert.Single(channel.SentReports); // only op1 was sent; op3 never attempted
    }

    // ---- generalized Save (R6) ---------------------------------------------

    [Fact]
    public void SaveGeneralized_SendAndVerifyAfterPowerCycle()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2, pgain: 10); // original
        var session = new SettingsSaveSession(channel);
        SettingsSnapshot original = session.CaptureSnapshot();
        EnqueueSnapshot(channel, staticValue: 3, pgain: 10); // pre-Save fresh

        SaveResult sent = session.SendSaveAfterVerifySet(original,
            [new ExpectedPersistedValue(FieldId.StaticDampeningStrength, 0, 3)]);
        Assert.Equal(SaveOutcome.SaveSent, sent.Outcome);

        EnqueueSnapshot(channel, staticValue: 3, pgain: 10); // post-power-cycle fresh
        SaveResult verified = session.VerifySavedAfterPowerCycle(original,
            [new ExpectedPersistedValue(FieldId.StaticDampeningStrength, 0, 3)]);
        Assert.Equal(SaveOutcome.Verified, verified.Outcome);
    }

    [Fact]
    public void SaveGeneralized_PreSendReportRefused_DeniedWithoutLockout()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate())
        {
            SaveException = new ReportRefusedException("simulated pre-send Save refusal"),
        };
        EnqueueSnapshot(channel, staticValue: 2); // original
        EnqueueSnapshot(channel, staticValue: 3); // fresh pre-Save
        var session = new SettingsSaveSession(channel);
        SettingsSnapshot original = session.CaptureSnapshot();

        SaveResult result = session.SendSaveAfterVerifySet(original,
            [new ExpectedPersistedValue(FieldId.StaticDampeningStrength, 0, 3)]);

        Assert.Equal(SaveOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentSaveReports);
        Assert.False(ProcessWriteLockout.IsLatched);
    }

    [Fact]
    public void GenericCommand_PreSendReportRefused_DeniedWithoutLockout()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate())
        {
            GenericException = new ReportRefusedException("simulated pre-send command refusal"),
        };
        var writer = new SettingsWriter(channel, new FirmwareCompatibility());

        GenericCommandResult result = writer.SendReboot();

        Assert.Equal(GenericCommandOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentReports);
        Assert.False(ProcessWriteLockout.IsLatched);
    }

    [Fact]
    public void SaveGeneralized_WrongExpectedSet_Unconfirmed()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2, pgain: 10);
        var session = new SettingsSaveSession(channel);
        SettingsSnapshot original = session.CaptureSnapshot();
        EnqueueSnapshot(channel, staticValue: 3, pgain: 11); // PGain also changed - not in expected set

        SaveResult sent = session.SendSaveAfterVerifySet(original,
            [new ExpectedPersistedValue(FieldId.StaticDampeningStrength, 0, 3)]);

        Assert.Equal(SaveOutcome.UnexpectedSettingsDiff, sent.Outcome);
    }

    // ---- journal (no secrets) ----------------------------------------------

    private sealed class CollectingJournal : ISettingsOperationJournal
    {
        public List<SettingsOperationEvent> Events { get; } = [];
        public void Record(SettingsOperationEvent e) => Events.Add(e);
    }

    [Fact]
    public void Writer_JournalRecordsOperationWithoutDeviceIdentifiers()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2);
        EnqueueSnapshot(channel, staticValue: 2);
        EnqueueSnapshot(channel, staticValue: 3);
        var journal = new CollectingJournal();
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(), journal: journal);
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, 0, 3);

        Assert.Equal(SettingsWriteOutcome.AppliedVerified, result.Outcome);
        Assert.NotEmpty(journal.Events);
        string serialized = string.Join("\n", journal.Events.Select(e => e.ToString()));
        Assert.DoesNotContain("SERIAL-SENTINEL", serialized);
        Assert.DoesNotContain("5EED", serialized);
    }

    // ---- E8.5.1-fix1: generic commands (F-3) --------------------------------

    [Fact]
    public void Writer_Reboot_ExactPacketOnce_NoSaveAfter()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        // Reboot has no snapshot reads; the post-send capture is best-effort and
        // its failure (device gone) must not change the send outcome.
        channel.DisconnectAfterGenericSend = true;
        var writer = new SettingsWriter(channel, new FirmwareCompatibility());

        GenericCommandResult result = writer.SendReboot();

        Assert.Equal(GenericCommandOutcome.Sent, result.Outcome);
        Assert.Single(channel.SentReports);
        byte[] packet = channel.SentReports[0];
        Assert.Equal(0xA3, packet[0]);
        Assert.Equal(0x01, packet[1]);
        Assert.All(packet[2..], b => Assert.Equal(0, b));
        Assert.Empty(channel.SentSaveReports);
    }

    [Fact]
    public void Writer_Center_ExactPacketOnce_NoSaveOrRebootAfter()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2); // post-send capture (device stays)
        var writer = new SettingsWriter(channel, new FirmwareCompatibility());

        GenericCommandResult result = writer.SendResetCenter();

        Assert.Equal(GenericCommandOutcome.Sent, result.Outcome);
        Assert.Single(channel.SentReports);
        byte[] packet = channel.SentReports[0];
        Assert.Equal(0xA3, packet[0]);
        Assert.Equal(0x04, packet[1]);
        Assert.All(packet[2..], b => Assert.Equal(0, b));
        Assert.Empty(channel.SentSaveReports);
    }

    [Fact]
    public void Writer_Dfu_ExactPacketOnce_NoSaveOrRebootOrReadbackClaim()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        // No snapshot enqueued: after a DFU send the device leaves app firmware,
        // the writer's post-send capture fails and must not change the outcome.
        var writer = new SettingsWriter(channel, new FirmwareCompatibility());

        GenericCommandResult result = writer.SendSwitchToDfu();

        Assert.Equal(GenericCommandOutcome.Sent, result.Outcome);
        Assert.Equal(0x03, result.Command);
        Assert.Single(channel.SentReports);
        byte[] packet = channel.SentReports[0];
        Assert.Equal(0xA3, packet[0]);
        Assert.Equal(0x03, packet[1]);
        Assert.All(packet[2..], b => Assert.Equal(0, b));
        Assert.Empty(channel.SentSaveReports);
    }

    [Fact]
    public void Writer_Dfu_DisconnectedChannel_NoPacketSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        channel.Disconnect();
        var writer = new SettingsWriter(channel, new FirmwareCompatibility());

        GenericCommandResult result = writer.SendSwitchToDfu();

        Assert.Equal(GenericCommandOutcome.Disconnected, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public async Task Writer_TwoInstancesSameChannel_SecondIsBusy()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, braking: 70); // expected
        EnqueueSnapshot(channel, braking: 70); // fresh
        EnqueueSnapshot(channel, braking: 70); // recheck after confirmation
        EnqueueSnapshot(channel, braking: 80); // read-back
        var registry = new ProofRegistry(
        [
            ProofEntry.Range(FieldId.BrakingLimit, V2611, true, 0, 100, "W2 group bench (fake for E8.5.1 tests)"),
        ]);
        var compat = new FirmwareCompatibility(registry);
        var confirmation = new BlockingConfirmation();
        var writer1 = new SettingsWriter(channel, compat, confirmation: confirmation);
        var writer2 = new SettingsWriter(channel, compat, confirmation: new FixedConfirmation(ConfirmationDecision.Granted));
        SettingsSnapshot expected = writer1.CaptureSnapshot();

        Task<SettingsWriteResult> outer = Task.Run(
            () => writer1.WriteFieldAndVerify(expected, FieldId.BrakingLimit, 0, 80));
        await confirmation.Entered;

        // A second writer instance over the same channel shares the gate (F-2).
        SettingsWriteResult busy = writer2.WriteFieldAndVerify(expected, FieldId.BrakingLimit, 0, 80);
        Assert.Equal(SettingsWriteOutcome.Busy, busy.Outcome);

        // Save over the same channel is also serialized behind the writer (F-1).
        var saveSession = new SettingsSaveSession(channel);
        SaveResult saveBusy = saveSession.SendSaveAfterVerifySet(expected,
            [new ExpectedPersistedValue(FieldId.StaticDampeningStrength, 0, 3)]);
        Assert.Equal(SaveOutcome.Busy, saveBusy.Outcome);

        confirmation.Release();
        SettingsWriteResult result = await outer;
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, result.Outcome);
        Assert.Single(channel.SentReports);
        Assert.Empty(channel.SentSaveReports);
    }

    // ---- D06 state change after confirmation (R5 дополнение) -----------------

    [Fact]
    public void Writer_D06StateChangeAfterConfirmation_InvalidatedNoSend()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, braking: 70); // expected
        EnqueueSnapshot(channel, braking: 70); // fresh
        EnqueueSnapshot(channel, braking: 90); // recheck after grant: device changed
        var registry = new ProofRegistry(
        [
            ProofEntry.Range(FieldId.BrakingLimit, V2611, true, 0, 100, "W2 group bench (fake for E8.5.1 tests)"),
        ]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(registry),
            confirmation: new FixedConfirmation(ConfirmationDecision.Granted));
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.BrakingLimit, 0, 80);

        Assert.Equal(SettingsWriteOutcome.ConfirmationDenied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    // ---- group post-send failure (дополнение матрицы) ------------------------

    [Fact]
    public void Group_PostSendReadbackMismatch_StopsGroup_TwoPacketsOnly()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        EnqueueSnapshot(channel, staticValue: 2, pgain: 10); // expected
        EnqueueSnapshot(channel, staticValue: 2, pgain: 10); // op1 fresh
        EnqueueSnapshot(channel, staticValue: 3, pgain: 10); // op1 read-back
        EnqueueSnapshot(channel, staticValue: 3, pgain: 10); // op2 fresh
        EnqueueSnapshot(channel, staticValue: 3, pgain: 10); // op2 recheck after confirmation (E5)
        EnqueueSnapshot(channel, staticValue: 3, pgain: 99); // op2 read-back mismatch (sent, wrong value)
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(),
            confirmation: new FixedConfirmation(ConfirmationDecision.Granted)); // E5: PGain now requires confirmation
        SettingsSnapshot expected = writer.CaptureSnapshot();

        GroupWriteResult group = writer.ExecuteGroup(expected,
        [
            new GroupWriteOperation(FieldId.StaticDampeningStrength, 0, 2, 3),
            new GroupWriteOperation(FieldId.PGain, 0, 10, 11),
            new GroupWriteOperation(FieldId.PGain, 0, 11, 10),
        ]);

        Assert.False(group.Completed);
        Assert.Equal(1, group.FailedIndex);
        Assert.Equal(SettingsWriteOutcome.ReadbackMismatch, group.Results[1].Outcome);
        Assert.Equal(2, channel.SentReports.Count); // both sends happened; third op never attempted; no rollback packet
    }

    // ---- isolation: Button 5 vs Button 8 (TGT-IDX конкретный сценарий) -------

    // E2 (RH-10): a nonstandard sibling ButtonMode no longer blocks an
    // independent index write (single-index packet; read-back shows the
    // sibling unchanged).
    [Fact]
    public void Writer_ButtonIndexIsolation_NonstandardButton8DoesNotBlockButton5Write()
    {
        byte[] gpio = GpioWithPinModes();
        gpio[1 + 11 + 7] = 3; // ButtonMode index 7 ("Button 8") = Pulse: nonstandard for Setup reference
        byte[] gpioAfter = (byte[])gpio.Clone();
        gpioAfter[1 + 11 + 4] = 2; // ButtonMode index 4 ("Button 5"): 1 -> 2, index 7 stays 3
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, gpioBuffer: gpio); // expected
        EnqueueSnapshot(channel, gpioBuffer: gpio); // fresh
        EnqueueSnapshot(channel, gpioBuffer: gpioAfter); // read-back
        // GpioWithPinModes defaults all ButtonMode bytes from ProbeBuffers.Gpio()
        // pattern (i % 3): index 4 starts at 1.
        var trial = new TrialAdmission("W6-test", V2611, true,
            [new AuthorizedWriteTransition(FieldId.ButtonMode, 4, 1, 2, false)]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(), trial);
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.ButtonMode, 4, 2);

        Assert.Equal(SettingsWriteOutcome.AppliedVerified, result.Outcome);
        Assert.Single(channel.SentReports);
        byte[] packet = channel.SentReports[0];
        Assert.Equal(29, packet[2]); // ButtonMode wire id, target index only
        Assert.Equal(4, packet[3]);
        Assert.Equal(2, packet[4]);
    }

    // ---- MotionRange boundaries (дополнение матрицы) --------------------------

    [Fact]
    public void MotionRange_Boundaries1080And1081_ByLicense()
    {
        var matrix = new FirmwareCompatibility();

        // Light: 1080 is admitted by the E8.6 Light range admission (<=1080);
        // 1081 is denied specifically by the Light<=1080 policy reason.
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.MotionRange, V2611, false, 0, 1080).Kind);
        Assert.Equal(WriteDenyReason.MotionRangeOver1080RequiresPro2611,
            matrix.Evaluate(FieldId.MotionRange, V2611, false, 0, 1081).Reason);

        // PRO (E8.6 PRO ranges): 180-2700 range admission — 1080/1081/2700 admit,
        // 2701 denies as unconfirmed (no value proof beyond the approved range).
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.MotionRange, V2611, true, 0, 1080).Kind);
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.MotionRange, V2611, true, 0, 1081).Kind);
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.MotionRange, V2611, true, 0, 2700).Kind);
        Assert.Equal(WriteDenyReason.SemanticRangeNotConfirmed,
            matrix.Evaluate(FieldId.MotionRange, V2611, true, 0, 2701).Reason);
    }

    // ---- E8.5.1-fix1: покрытие пробелов аудита ------------------------------

    [Fact]
    public async Task CrossTypeBusy_AllMutatingCommandsShareChannelGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2); // expected capture only; Busy paths consume nothing
        var writer = new SettingsWriter(channel, new FirmwareCompatibility());
        var saveSession = new SettingsSaveSession(channel);
        SettingsSnapshot expected = writer.CaptureSnapshot();

        // Hold the shared gate from a background thread (the gate is reentrant for
        // the owning thread by design, so same-thread holding would nest).
        var holder = new GateHolder(channel);
        await holder.Acquired.WaitAsync(ct);
        try
        {
            Assert.Equal(SettingsWriteOutcome.Busy,
                writer.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, 0, 3).Outcome);
            Assert.Equal(SaveOutcome.Busy,
                saveSession.SendSaveAfterVerifySet(expected,
                    [new ExpectedPersistedValue(FieldId.StaticDampeningStrength, 0, 3)]).Outcome);
            Assert.Equal(GenericCommandOutcome.Busy, writer.SendReboot().Outcome);
            Assert.Equal(GenericCommandOutcome.Busy, writer.SendResetCenter().Outcome);
            Assert.False(writer.ExecuteGroup(expected,
                [new GroupWriteOperation(FieldId.StaticDampeningStrength, 0, 2, 3)]).Completed);
        }
        finally
        {
            holder.Release();
            await holder.Completion.WaitAsync(ct);
        }

        Assert.Empty(channel.SentReports);
        Assert.Empty(channel.SentSaveReports);
    }

    [Fact]
    public void LegacySaveAuthorization_GenerationFlipAfterMint_Refused()
    {
        var inner = new ProbeFakeChannel(ProbeBuffers.Candidate());
        var channel = new GenerationFlipChannel(inner);

        var legacy = new SaveAuthorization(channel, expectedStaticDampening: 3);
        channel.FlipGeneration();
        Assert.False(legacy.TryConsumeForSave(channel, 3));

        var freshLegacy = new SaveAuthorization(channel, expectedStaticDampening: 3);
        Assert.True(freshLegacy.TryConsumeForSave(channel, 3));

        var setToken = new SaveAuthorization(channel, channel.SessionGeneration, "8:0=3");
        channel.FlipGeneration();
        Assert.False(setToken.TryConsumeForSaveSet(channel, "8:0=3"));
    }

    [Fact]
    public void Writer_ButtonModeHappyPath_OnlyTargetIndexChanges()
    {
        byte[] gpioBefore = GpioWithPinModes();
        byte[] gpioAfter = GpioWithPinModes();
        gpioAfter[1 + 11 + 4] = 2; // ButtonMode index 4 ("Button 5"): 1 -> 2
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        EnqueueSnapshot(channel, gpioBuffer: gpioBefore); // expected
        EnqueueSnapshot(channel, gpioBuffer: gpioBefore); // fresh
        EnqueueSnapshot(channel, gpioBuffer: gpioAfter);  // read-back
        EnqueueSnapshot(channel, gpioBuffer: gpioAfter);  // verification capture below
        long from = 1; // GpioWithPinModes pattern: button index i holds i % 3
        var trial = new TrialAdmission("W6-test", V2611, true,
            [new AuthorizedWriteTransition(FieldId.ButtonMode, 4, from, 2, false)]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(), trial);
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.ButtonMode, 4, 2);

        Assert.Equal(SettingsWriteOutcome.AppliedVerified, result.Outcome);
        Assert.Single(channel.SentReports);
        byte[] packet = channel.SentReports[0];
        Assert.Equal(29, packet[2]);
        Assert.Equal(4, packet[3]);
        Assert.Equal(2, packet[4]);

        SettingsSnapshot after = writer.CaptureSnapshot();
        Assert.Equal(2, after.GetValue(FieldId.ButtonMode, 4));
        Assert.Equal(1, after.GetValue(FieldId.ButtonMode, 7)); // "Button 8" unchanged (7 % 3)
        Assert.Equal(2, after.GetValue(FieldId.ButtonMode, 5)); // neighbour also unchanged (5 % 3)
    }

    [Theory]
    // field, from (ADC buffer default at index 1), to
    [InlineData(FieldId.AdcMinDeadZone, 101, 202)]
    [InlineData(FieldId.AdcMaxDeadZone, 901, 1000)]
    [InlineData(FieldId.AdcSmoothing, 6, 50)]
    [InlineData(FieldId.AdcToButtonLow, 11, 20)]
    [InlineData(FieldId.AdcToButtonHigh, 21, 90)]
    [InlineData(FieldId.AdcInvert, 1, 0)]
    public void Writer_AdcIndexIsolation_EachFieldAppliedVerified(FieldId field, long from, long to)
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        EnqueueSnapshot(channel); // expected (default ADC buffer)
        EnqueueSnapshot(channel); // fresh
        EnqueueSnapshot(channel, adcBuffer: AdcWith(field, 1, to)); // read-back
        EnqueueSnapshot(channel, adcBuffer: AdcWith(field, 1, to)); // verification capture
        var trial = new TrialAdmission("W6-test", V2611, true,
            [new AuthorizedWriteTransition(field, 1, from, to, false)]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(), trial);
        SettingsSnapshot expected = writer.CaptureSnapshot();
        Assert.Equal(from, expected.GetValue(field, 1));

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, field, 1, to);

        Assert.Equal(SettingsWriteOutcome.AppliedVerified, result.Outcome);
        Assert.Single(channel.SentReports);
        byte[] packet = channel.SentReports[0];
        Assert.Equal((byte)field, packet[2]);
        Assert.Equal(1, packet[3]);

        SettingsSnapshot after = writer.CaptureSnapshot();
        Assert.Equal(to, after.GetValue(field, 1));
        // Neighbouring indices of every ADC field are unchanged.
        foreach (FieldId f in new[]
                 {
                     FieldId.AdcMinDeadZone, FieldId.AdcMaxDeadZone, FieldId.AdcSmoothing,
                     FieldId.AdcToButtonLow, FieldId.AdcToButtonHigh, FieldId.AdcInvert,
                 })
        {
            foreach (int idx in new[] { 0, 2 })
            {
                long expectedNeighbour = f == field && idx == 1
                    ? to
                    : expected.GetValue(f, idx)!.Value;
                Assert.Equal(expectedNeighbour, after.GetValue(f, idx));
            }
        }
    }

    [Theory]
    [InlineData(FieldId.AdcSmoothing, 6, 101)]
    [InlineData(FieldId.AdcToButtonLow, 11, 101)]
    [InlineData(FieldId.AdcInvert, 1, 2)]
    public void Writer_AdcInvalidTarget_DeniedNothingSent(FieldId field, long from, long to)
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate()) { ApplyWritesToReadback = false };
        EnqueueSnapshot(channel); // expected
        EnqueueSnapshot(channel); // fresh
        var trial = new TrialAdmission("W6-test", V2611, true,
            [new AuthorizedWriteTransition(field, 1, from, to, false)]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(), trial);
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, field, 1, to);

        Assert.Equal(SettingsWriteOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    // E2 (RH-10): a nonstandard ADC sibling no longer blocks an independent
    // index write; read-back keeps the sibling's nonstandard value untouched.
    [Fact]
    public void Writer_AdcNonstandardSibling_DoesNotBlockWrite()
    {
        byte[] adc = AdcWith(FieldId.AdcSmoothing, 2, 200); // index 2 smoothing > 100: nonstandard
        byte[] adcAfter = (byte[])adc.Clone();
        adcAfter[1 + 12 + 1] = 50; // AdcSmoothing index 1: 6 -> 50, index 2 stays 200
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, adcBuffer: adc); // expected
        EnqueueSnapshot(channel, adcBuffer: adc); // fresh
        EnqueueSnapshot(channel, adcBuffer: adcAfter); // read-back
        var trial = new TrialAdmission("W6-test", V2611, true,
            [new AuthorizedWriteTransition(FieldId.AdcSmoothing, 1, 6, 50, false)]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(), trial);
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.AdcSmoothing, 1, 50);

        Assert.Equal(SettingsWriteOutcome.AppliedVerified, result.Outcome);
        Assert.Single(channel.SentReports);
        byte[] packet = channel.SentReports[0];
        Assert.Equal((byte)FieldId.AdcSmoothing, packet[2]);
        Assert.Equal(1, packet[3]);
        Assert.Equal(50, packet[4]);
    }

    [Fact]
    public void Writer_D06WithoutProvider_DeniedNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, braking: 70);
        EnqueueSnapshot(channel, braking: 70);
        var registry = new ProofRegistry(
        [
            ProofEntry.Range(FieldId.BrakingLimit, V2611, true, 0, 100, "W2 group bench (fake for E8.5.1 tests)"),
        ]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(registry));
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.BrakingLimit, 0, 80);

        Assert.Equal(SettingsWriteOutcome.ConfirmationDenied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    private sealed class ThrowingConfirmation : ISettingsConfirmation
    {
        public ConfirmationDecision Confirm(ConfirmationRequest request)
            => throw new InvalidOperationException("provider failure (test)");
    }

    [Fact]
    public void Writer_D06ProviderThrows_DeniedNothingSent()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, braking: 70);
        EnqueueSnapshot(channel, braking: 70);
        var registry = new ProofRegistry(
        [
            ProofEntry.Range(FieldId.BrakingLimit, V2611, true, 0, 100, "W2 group bench (fake for E8.5.1 tests)"),
        ]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(registry),
            confirmation: new ThrowingConfirmation());
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.BrakingLimit, 0, 80);

        Assert.Equal(SettingsWriteOutcome.ConfirmationDenied, result.Outcome);
        Assert.Empty(channel.SentReports);

        // A-3: the gate was released despite the provider exception - a later
        // operation (baseline proof writer over the same channel) proceeds normally.
        EnqueueSnapshot(channel, staticValue: 2); // fresh for Static write
        EnqueueSnapshot(channel, staticValue: 3); // read-back
        var baselineWriter = new SettingsWriter(channel, new FirmwareCompatibility());
        SettingsWriteResult after = baselineWriter.WriteFieldAndVerify(expected, FieldId.StaticDampeningStrength, 0, 3);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, after.Outcome);
    }

    private sealed class NestedWriteConfirmation(Func<SettingsWriteResult> nestedWrite) : ISettingsConfirmation
    {
        public SettingsWriteResult? NestedOutcome { get; private set; }

        public ConfirmationDecision Confirm(ConfirmationRequest request)
        {
            NestedOutcome = nestedWrite();
            return ConfirmationDecision.Granted;
        }
    }

    [Fact]
    public void Writer_NestedWriteFromConfirmationCallback_IsBusyOuterCompletes()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, braking: 70); // expected
        EnqueueSnapshot(channel, braking: 70); // fresh
        EnqueueSnapshot(channel, braking: 70); // recheck after confirmation
        EnqueueSnapshot(channel, braking: 80); // read-back
        var registry = new ProofRegistry(
        [
            ProofEntry.Range(FieldId.BrakingLimit, V2611, true, 0, 100, "W2 group bench (fake for E8.5.1 tests)"),
        ]);
        var compat = new FirmwareCompatibility(registry);
        SettingsWriter? secondWriter = null;
        SettingsSnapshot? expectedRef = null;
        var confirmation = new NestedWriteConfirmation(
            () => secondWriter!.WriteFieldAndVerify(expectedRef!, FieldId.StaticDampeningStrength, 0, 3));
        var writer = new SettingsWriter(channel, compat, confirmation: confirmation);
        secondWriter = new SettingsWriter(channel, compat);
        SettingsSnapshot expected = writer.CaptureSnapshot();
        expectedRef = expected;

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.BrakingLimit, 0, 80);

        // A-3: same-thread callbacks get no reentrant privilege - nested write is Busy.
        Assert.Equal(SettingsWriteOutcome.Busy, confirmation.NestedOutcome!.Outcome);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, result.Outcome);
        Assert.Single(channel.SentReports);
    }

    [Fact]
    public void Writer_D06NeighbourChangeAfterConfirmation_InvalidatedNoSend()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, staticValue: 2, braking: 70); // expected
        EnqueueSnapshot(channel, staticValue: 2, braking: 70); // fresh
        EnqueueSnapshot(channel, staticValue: 3, braking: 70); // recheck: neighbouring Static changed
        var registry = new ProofRegistry(
        [
            ProofEntry.Range(FieldId.BrakingLimit, V2611, true, 0, 100, "W2 group bench (fake for E8.5.1 tests)"),
        ]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(registry),
            confirmation: new FixedConfirmation(ConfirmationDecision.Granted));
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.BrakingLimit, 0, 80);

        Assert.Equal(SettingsWriteOutcome.ConfirmationDenied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Writer_D06TupleChangeAfterConfirmation_InvalidatedNoSend()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        EnqueueSnapshot(channel, braking: 70); // expected (26.1.1 registry range proof)
        EnqueueSnapshot(channel, braking: 70); // fresh
        EnqueueSnapshot(channel, braking: 70, firmware: new FirmwareVersion(1, 24, 1, 4)); // recheck: tuple changed
        var registry = new ProofRegistry(
        [
            ProofEntry.Range(FieldId.BrakingLimit, V2611, true, 0, 100, "W2 group bench (fake for E8.5.1 tests)"),
        ]);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility(registry),
            confirmation: new FixedConfirmation(ConfirmationDecision.Granted));
        SettingsSnapshot expected = writer.CaptureSnapshot();

        SettingsWriteResult result = writer.WriteFieldAndVerify(expected, FieldId.BrakingLimit, 0, 80);

        Assert.Equal(SettingsWriteOutcome.ConfirmationDenied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Group_DisconnectAfterSend_StopsGroupLockoutNoFurtherSends()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate())
        {
            ApplyWritesToReadback = false,
            DisconnectAfterWriteSend = true,
        };
        EnqueueSnapshot(channel, staticValue: 2, pgain: 10); // expected
        EnqueueSnapshot(channel, staticValue: 2, pgain: 10); // op1 fresh; send disconnects, no read-back capture
        var writer = new SettingsWriter(channel, new FirmwareCompatibility());
        SettingsSnapshot expected = writer.CaptureSnapshot();

        GroupWriteResult group = writer.ExecuteGroup(expected,
        [
            new GroupWriteOperation(FieldId.StaticDampeningStrength, 0, 2, 3),
            new GroupWriteOperation(FieldId.PGain, 0, 10, 11),
        ]);

        Assert.False(group.Completed);
        Assert.Equal(0, group.FailedIndex);
        Assert.Equal(SettingsWriteOutcome.Disconnected, group.Results[0].Outcome);
        Assert.Single(channel.SentReports); // exactly the first send; no retry, no rollback packet
        Assert.True(ProcessWriteLockout.IsLatched);
    }
}
