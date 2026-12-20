using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

[Collection("ProcessWideState")]
public sealed class FFBeastSessionTests
{
    public FFBeastSessionTests() => ProcessWriteLockout.ResetForTests();

    private static FFBeastSession NewSession(IFFBeastTransport transport)
        => new(transport);

    private static FFBeastSession NewSession(IFFBeastTransport transport, TimeSpan reconnectInterval)
        => new(transport, reconnectInterval);

    private static (ProbeFakeTransport Transport, ProbeFakeChannel Channel) CreateConnectedSetup()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        ProbeBuffers.EnqueueFullSnapshot(channel);
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        return (transport, channel);
    }

    [Fact]
    public void Connect_StrictSingleCandidate_CapturesSnapshotAndConnects()
    {
        (ProbeFakeTransport transport, _) = CreateConnectedSetup();
        using var session = NewSession(transport);

        bool ok = session.Connect();

        Assert.True(ok);
        Assert.Equal(SessionConnectionState.Connected, session.State);
        Assert.NotNull(session.Snapshot);
        Assert.Equal(900, session.Snapshot!.GetValue(FieldId.MotionRange));
        Assert.Equal(80, session.Snapshot.GetValue(FieldId.TotalEffectStrength));
        Assert.Equal(80, session.Snapshot.GetValue(FieldId.PowerLimit));
        Assert.Null(session.LastConnectError);
    }

    [Fact]
    public void Connect_NoCandidates_StaysDisconnectedWithoutOpen()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        var transport = new ProbeFakeTransport(channel);
        using var session = NewSession(transport);

        Assert.False(session.Connect());
        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.Equal("NoDevice", session.LastConnectError);
        Assert.Equal(0, transport.OpenCount);
    }

    [Fact]
    public void Connect_AmbiguousCandidates_RefusesWithoutOpen()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        var transport = new ProbeFakeTransport(
            channel,
            ProbeBuffers.Candidate(path: "path-a"),
            ProbeBuffers.Candidate(path: "path-b"));
        using var session = NewSession(transport);

        Assert.False(session.Connect());
        Assert.Equal("AmbiguousDevice", session.LastConnectError);
        Assert.Equal(0, transport.OpenCount);
    }

    [Fact]
    public void Connect_NonVendorCandidate_IsIgnored()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        var wrongUsage = ProbeBuffers.Candidate(usagePage: 0x0001);
        var transport = new ProbeFakeTransport(channel, wrongUsage);
        using var session = NewSession(transport);

        Assert.False(session.Connect());
        Assert.Equal("NoDevice", session.LastConnectError);
        Assert.Equal(0, transport.OpenCount);
    }

    [Fact]
    public void Connect_MalformedEffectReport_StaysDisconnectedWithoutWrites()
    {
        // E12.3 scenario matrix: an incorrect protocol (wrong Report ID in the
        // Effect group) still fails connect-closed on every firmware version;
        // no snapshot is accepted and nothing is sent.
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, ProbeBuffers.License(new FirmwareVersion(2, 30, 0, 0)));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId, ProbeBuffers.Hardware());
        byte[] malformedEffect = ProbeBuffers.Effect();
        malformedEffect[0] = 0x63; // not the Effect report id 0x22
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, malformedEffect);
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, ProbeBuffers.Gpio());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, ProbeBuffers.Adc());
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        using var session = NewSession(transport);

        Assert.False(session.Connect());
        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.Null(session.Snapshot);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Telemetry_ForwardsSamplesAndCountsPackets()
    {
        (ProbeFakeTransport transport, ProbeFakeChannel channel) = CreateConnectedSetup();
        using var session = NewSession(transport);
        var received = new List<DeviceState>();
        session.TelemetryReceived += (_, state) => received.Add(state);

        Assert.True(session.Connect());
        int emitted = channel.EmitTelemetryFrames(3, startPosition: 100, startTorque: 250);

        Assert.Equal(3, emitted);
        Assert.Equal(3, session.Counters.PacketsReceived);
        Assert.Equal(3, received.Count);
        Assert.Equal((short)100, received[0].PositionRaw);
        Assert.Equal((short)250, received[0].TorqueRaw);
    }

    [Fact]
    public void Telemetry_WithGeneration_ForwardsChannelGeneration()
    {
        (ProbeFakeTransport transport, ProbeFakeChannel channel) = CreateConnectedSetup();
        using var session = NewSession(transport);
        var packets = new List<TelemetryPacket>();
        session.TelemetryReceivedWithGeneration += (_, packet) => packets.Add(packet);

        Assert.True(session.Connect());
        int emitted = channel.EmitTelemetryFrames(3, startPosition: 100, startTorque: 250);

        Assert.Equal(3, emitted);
        Assert.Equal(3, packets.Count);
        Assert.Equal(session.CurrentGeneration, packets[0].Generation);
        Assert.Equal(session.CurrentGeneration, packets[1].Generation);
        Assert.Equal(session.CurrentGeneration, packets[2].Generation);
        Assert.Equal((short)100, packets[0].State.PositionRaw);
        Assert.Equal((short)250, packets[0].State.TorqueRaw);
    }

    [Fact]
    public void DisconnectEvent_SetsDisconnectedClearsSnapshotAndCounts()
    {
        (ProbeFakeTransport transport, ProbeFakeChannel channel) = CreateConnectedSetup();
        using var session = NewSession(transport);
        Assert.True(session.Connect());

        channel.Disconnect();

        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.Null(session.Snapshot);
        Assert.Equal(1, session.Counters.Disconnects);
    }

    // ---- Fix6-fix2: expected (command-bound) disconnects ----

    [Fact]
    public void ExpectedRestart_SaveSentDisconnect_DoesNotCount_TimeoutCountsOnce()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var expected = new List<ExpectedRestartKind>();
        var timeouts = new List<ExpectedRestartKind>();
        session.ExpectedDisconnect += (_, e) => expected.Add(e.Kind);
        session.ExpectedReconnectTimeout += (_, e) => timeouts.Add(e.Kind);
        session.ExpectedReturnTimeout = TimeSpan.FromMilliseconds(60);

        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Immediate;
        Assert.Equal(SettingsWriteOutcome.AppliedVerified,
            session.TryWriteField(FieldId.StaticDampeningStrength, 0, 3).Outcome);

        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        channel.RaiseDisconnected(); // device drops for the Save reboot
        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.Equal(0, session.Counters.Disconnects);
        Assert.Equal([ExpectedRestartKind.Save], expected);
        Assert.Empty(timeouts);

        Thread.Sleep(120);
        session.EvaluateExpectedReconnectDeadline();
        Assert.Equal(1, session.Counters.Disconnects);
        Assert.Equal([ExpectedRestartKind.Save], timeouts);

        session.EvaluateExpectedReconnectDeadline();
        Assert.Equal(1, session.Counters.Disconnects);
    }

    // E1: a restart command that never drops the connection must still time
    // out terminally (deadline armed at registration), exactly once.
    [Fact]
    public void ExpectedRestart_SaveSentNoDisconnect_TimeoutFiresOnce()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var expected = new List<ExpectedRestartKind>();
        var timeouts = new List<ExpectedRestartKind>();
        session.ExpectedDisconnect += (_, e) => expected.Add(e.Kind);
        session.ExpectedReconnectTimeout += (_, e) => timeouts.Add(e.Kind);
        session.ExpectedReturnTimeout = TimeSpan.FromMilliseconds(60);

        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Immediate;
        Assert.Equal(SettingsWriteOutcome.AppliedVerified,
            session.TryWriteField(FieldId.StaticDampeningStrength, 0, 3).Outcome);

        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        // No disconnect at all: still connected on the same generation.
        Assert.Equal(SessionConnectionState.Connected, session.State);
        Assert.Empty(expected);
        Assert.Empty(timeouts);
        Assert.Equal(0, session.Counters.Disconnects);

        Thread.Sleep(120);
        session.EvaluateExpectedReconnectDeadline();
        Assert.Equal([ExpectedRestartKind.Save], timeouts);
        Assert.Equal(1, session.Counters.Disconnects);

        session.EvaluateExpectedReconnectDeadline();
        Assert.Equal(1, session.Counters.Disconnects);
        Assert.Single(timeouts);
    }

    // E1: a manual disconnect after a sent Save clears the armed return
    // watch — no timeout event may fire afterwards.
    [Fact]
    public void ExpectedRestart_ManualDisconnectAfterSave_ClearsWatchNoTimeout()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var timeouts = new List<ExpectedRestartKind>();
        session.ExpectedReconnectTimeout += (_, e) => timeouts.Add(e.Kind);
        session.ExpectedReturnTimeout = TimeSpan.FromMilliseconds(60);

        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Immediate;
        Assert.Equal(SettingsWriteOutcome.AppliedVerified,
            session.TryWriteField(FieldId.StaticDampeningStrength, 0, 3).Outcome);
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);

        session.DisconnectManually();
        Thread.Sleep(120);
        session.EvaluateExpectedReconnectDeadline();
        Assert.Empty(timeouts);
        Assert.Equal(0, session.Counters.Disconnects);
    }

    [Fact]
    public void ExpectedRestart_RebootSent_DoesNotCount_TimeoutCounts()
    {
        (ProbeFakeTransport transport, _) = CreateConnectedSetup();
        using var session = NewSession(transport);
        var expected = new List<ExpectedRestartKind>();
        var timeouts = new List<ExpectedRestartKind>();
        session.ExpectedDisconnect += (_, e) => expected.Add(e.Kind);
        session.ExpectedReconnectTimeout += (_, e) => timeouts.Add(e.Kind);
        session.ExpectedReturnTimeout = TimeSpan.FromMilliseconds(60);
        Assert.True(session.Connect());

        Assert.Equal(GenericCommandOutcome.Sent, session.TryReboot().Outcome);
        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.Equal(0, session.Counters.Disconnects);
        Assert.Equal([ExpectedRestartKind.Reboot], expected);

        Thread.Sleep(120);
        session.EvaluateExpectedReconnectDeadline();
        Assert.Equal(1, session.Counters.Disconnects);
        Assert.Equal([ExpectedRestartKind.Reboot], timeouts);
    }

    [Fact]
    public void ExpectedRestart_DfuSent_DoesNotCount_AndNeverTimesOut()
    {
        (ProbeFakeTransport transport, _) = CreateConnectedSetup();
        using var session = NewSession(transport);
        var expected = new List<ExpectedRestartKind>();
        var timeouts = new List<ExpectedRestartKind>();
        session.ExpectedDisconnect += (_, e) => expected.Add(e.Kind);
        session.ExpectedReconnectTimeout += (_, e) => timeouts.Add(e.Kind);
        session.ExpectedReturnTimeout = TimeSpan.FromMilliseconds(60);
        Assert.True(session.Connect());

        Assert.Equal(GenericCommandOutcome.Sent, session.TrySwitchToDfu().Outcome);
        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.Equal(0, session.Counters.Disconnects);
        Assert.Equal([ExpectedRestartKind.Dfu], expected);

        Thread.Sleep(120);
        session.EvaluateExpectedReconnectDeadline();
        Assert.Equal(0, session.Counters.Disconnects);
        Assert.Empty(timeouts);
    }

    [Fact]
    public void ExpectedRestart_NoChangeSaveSent_RegistersExpectedDisconnect()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        using var session = ConnectedDeferredSession(channel);
        var expected = new List<ExpectedRestartKind>();
        session.ExpectedDisconnect += (_, e) => expected.Add(e.Kind);

        // No session changes: Save is still sent (Setup parity — device RAM may
        // hold changes from previous sessions), so the expected-restart watch
        // is armed bound to the actually-sent command.
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);

        channel.RaiseDisconnected();
        Assert.Equal(0, session.Counters.Disconnects); // expected, not unexpected
        Assert.Equal([ExpectedRestartKind.Save], expected);
    }

    // ---- Fix6-fix3: owner-confirmed ordinary reboot discards unsaved state ----

    [Fact]
    public void OrdinaryReboot_SentClearsDeferredAndPending_DoesNotRestageOnReconnect()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = false };
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        using FFBeastSession session = ConnectedDeferredSession(channel);
        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Immediate;
        Assert.Equal(SettingsWriteOutcome.AppliedVerified,
            session.TryWriteField(FieldId.StaticDampeningStrength, 0, 3).Outcome);

        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Deferred;
        var begin = session.TryBeginDeferred(DeferredScenario.ResetCenterOnZ0, 1);
        Assert.True(begin.Ok, begin.Detail);
        Assert.True(session.HasPendingDeferred);

        // Owner-confirmed ordinary reboot: unsaved immediate + deferred go away.
        Assert.Equal(GenericCommandOutcome.Sent, session.TryReboot().Outcome);
        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.False(session.HasPendingDeferred);

        // Device rebooted without Save: RAM reloads flash, nothing restages.
        channel.PowerCycle();
        ReconnectSession(session, channel);
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(2, channel.StaticDampeningVisible);
        Assert.Equal(0, channel.PinVisible[8]);
        Assert.Equal(session.BaselineSnapshot!.GetValue(FieldId.StaticDampeningStrength),
            session.Snapshot!.GetValue(FieldId.StaticDampeningStrength));

        // Repeated reboot with a fresh staged intent clears it again.
        var begin2 = session.TryBeginDeferred(DeferredScenario.ResetCenterOnZ0, 1);
        Assert.True(begin2.Ok, begin2.Detail);
        Assert.Equal(GenericCommandOutcome.Sent, session.TryReboot().Outcome);
        channel.PowerCycle();
        ReconnectSession(session, channel);
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(0, channel.PinVisible[8]);
    }

    [Fact]
    public void OrdinaryReboot_NotSent_AfterDisconnect_PendingAlreadyDropped_NoReplayOnReconnect()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = false };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var begin = session.TryBeginDeferred(DeferredScenario.ResetCenterOnZ0, 1);
        Assert.True(begin.Ok, begin.Detail);
        int packetsAfterStage = channel.SentReports.Count;

        // Drop the link without any reboot: the reboot command cannot be sent,
        // and the disconnect already dropped the in-memory pending intent.
        session.DisconnectManually();
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(GenericCommandOutcome.Disconnected, session.TryReboot().Outcome);

        // Reconnect replays nothing: the snapshot is the truth.
        channel.ReconnectAsNewGeneration();
        session.RestartAutoReconnect();
        Assert.True(session.Connect());
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(packetsAfterStage, channel.SentReports.Count);
    }

    // ---- Fix6-fix4: reboot race (disconnect during send) across deferred types ----

    [Fact]
    public void OrdinaryReboot_DisconnectDuringSend_MultiTargetLight_ClearsAll_NoRestage()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = false };
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        using FFBeastSession session = ConnectedDeferredSession(channel);
        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Immediate;
        Assert.Equal(SettingsWriteOutcome.AppliedVerified,
            session.TryWriteField(FieldId.StaticDampeningStrength, 0, 3).Outcome);

        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Deferred;
        Assert.True(session.TryBeginDeferred(DeferredScenario.ForceEnabled, 0).Ok);
        Assert.True(session.TryBeginDeferred(DeferredScenario.ResetCenterOnZ0, 1).Ok);
        Assert.True(session.HasPendingDeferred);

        // Race reproduction: the link drops synchronously inside the send,
        // before TryReboot's post-send handling can take its lock.
        channel.DisconnectOnGenericSend = true;
        Assert.Equal(GenericCommandOutcome.Sent, session.TryReboot().Outcome);
        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.Equal(0, session.Counters.Disconnects); // expected, consumed
        Assert.False(session.HasPendingDeferred);

        int reportsBeforeReconnect = channel.SentReports.Count;
        channel.PowerCycle();
        ReconnectSession(session, channel);
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(reportsBeforeReconnect, channel.SentReports.Count); // no restage packets
        Assert.Equal(1, channel.ForceVisible);
        Assert.Equal(0, channel.PinVisible[8]);
        Assert.Equal(2, channel.StaticDampeningVisible);
        Assert.Equal(1, session.Snapshot!.GetValue(FieldId.ForceEnabled));
        Assert.Equal(0, session.Snapshot.GetValue(FieldId.PinMode, 8));
    }

    [Fact]
    public void OrdinaryReboot_DisconnectDuringSend_PinModeProMultipleIndices_ClearsAll()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        Assert.True(session.TryBeginDeferredPinMode(2, 1).Ok);
        Assert.True(session.TryBeginDeferredPinMode(5, 7).Ok);
        Assert.True(session.HasPendingDeferred);

        channel.DisconnectOnGenericSend = true;
        Assert.Equal(GenericCommandOutcome.Sent, session.TryReboot().Outcome);
        Assert.False(session.HasPendingDeferred);

        int reportsBeforeReconnect = channel.SentReports.Count;
        channel.PowerCycle();
        ReconnectSession(session, channel);
        Assert.Equal(reportsBeforeReconnect, channel.SentReports.Count);
        Assert.Equal(0, channel.PinVisible[2]);
        Assert.Equal(0, channel.PinVisible[5]);
        Assert.Equal(0, session.Snapshot!.GetValue(FieldId.PinMode, 2));
        Assert.Equal(0, session.Snapshot.GetValue(FieldId.PinMode, 5));
    }

    [Fact]
    public void OrdinaryReboot_DisconnectDuringSend_ForcePro_Clears()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        Assert.True(session.TryBeginDeferred(DeferredScenario.ForceEnabled, 0).Ok);
        channel.DisconnectOnGenericSend = true;
        Assert.Equal(GenericCommandOutcome.Sent, session.TryReboot().Outcome);

        int reportsBeforeReconnect = channel.SentReports.Count;
        channel.PowerCycle();
        ReconnectSession(session, channel);
        Assert.Equal(reportsBeforeReconnect, channel.SentReports.Count);
        Assert.Equal(1, channel.ForceVisible);
        Assert.Equal(1, session.Snapshot!.GetValue(FieldId.ForceEnabled));
    }

    [Fact]
    public void OrdinaryReboot_IndeterminateOutcome_DisconnectClearsPending_NoReplay()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = false };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        Assert.True(session.TryBeginDeferred(DeferredScenario.ResetCenterOnZ0, 1).Ok);

        // Send throws after the link drops: outcome unconfirmed. The disconnect
        // drops the in-memory pending intent; nothing is parked or replayed.
        channel.ThrowOnGenericSend = true;
        channel.DisconnectOnGenericSend = true;
        Assert.Equal(GenericCommandOutcome.Disconnected, session.TryReboot().Outcome);
        Assert.False(session.HasPendingDeferred);

        int reportsBeforeReconnect = channel.SentReports.Count;
        channel.ReconnectAsNewGeneration();
        session.RestartAutoReconnect();
        Assert.True(session.Connect());
        Assert.Equal(reportsBeforeReconnect, channel.SentReports.Count);
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(0, session.Snapshot!.GetValue(FieldId.PinMode, 8));
        Assert.Empty(session.GetDeferredDesiredValues());
    }

    [Fact]
    public void OrdinaryReboot_SendThrowsChannelAlive_KeepsPendingInMemory_SaveStillWorks()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = false };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        Assert.True(session.TryBeginDeferred(DeferredScenario.ResetCenterOnZ0, 1).Ok);

        channel.ThrowOnGenericSend = true;
        Assert.NotEqual(GenericCommandOutcome.Sent, session.TryReboot().Outcome);
        Assert.Equal(SessionConnectionState.Connected, session.State);
        Assert.True(session.HasPendingDeferred); // same connection: intent intact

        channel.ThrowOnGenericSend = false;
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        ReconnectSession(session, channel);
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(7, channel.PinVisible[8]);
    }

    /// <summary>E8.6-PRO-Periphery + PIN8 hardware proof (2026-12-14): the Core
    /// write gate follows the shipped Setup matrix — Analog only on Pin 1–3,
    /// and Braking PWM (8) admitted only on Pin 8 (idx 7) after the exact
    /// 0&lt;-&gt;8 hardware transitions on RC.26.1.1 PRO; every other pin still
    /// refuses it. Denied attempts send no packet.</summary>
    [Fact]
    public void PinModeGate_BrakingPwmOnlyPin8_AnalogOnlyPin1To3()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        int before = channel.SentReports.Count;

        Assert.False(session.TryBeginDeferredPinMode(3, 8).Ok); // Pin 4 Braking PWM: not offered
        Assert.False(session.TryBeginDeferredPinMode(8, 8).Ok); // Z0 Braking PWM: not offered
        Assert.False(session.TryBeginDeferredPinMode(3, 2).Ok); // Pin 4 Analog: not offered
        Assert.False(session.TryBeginDeferredPinMode(8, 2).Ok); // Z0 Analog: not offered
        Assert.Equal(before, channel.SentReports.Count);

        Assert.True(session.TryBeginDeferredPinMode(0, 2).Ok); // Pin 1 Analog: allowed
        Assert.True(session.TryBeginDeferredPinMode(7, 8).Ok); // Pin 8 Braking PWM: allowed (hardware-proven)
        Assert.True(session.TryBeginDeferredPinMode(7, 7).Ok); // retarget Pin 8 Reset center: allowed
    }

    // E2 (RH-10): a device actually carrying Braking PWM on Pin 8 (e.g. set
    // via the original Setup) can be repaired back to an allowed mode through
    // the deferred path, and re-selecting the actual value cancels the stage
    // (retarget-to-baseline). No sibling lockout: packet carries only target.
    [Fact]
    public void PinModeRepair_NonstandardActual_StagesToAllowed_SaveApplies()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        channel.PinVisible[7] = 8; // device actually has Braking PWM on Pin 8
        using FFBeastSession session = ConnectedDeferredSession(channel);

        Assert.True(session.TryBeginDeferredPinMode(7, 0).Ok); // repair to Disabled
        Assert.True(session.HasPendingDeferred);
        Assert.Equal(0, session.GetDeferredDesiredValues()[(FieldId.PinMode, 7)]);

        // Re-selecting the actual value retargets to baseline (standard
        // deferred cancellation); staging the repair again then works.
        Assert.True(session.TryBeginDeferredPinMode(7, 8).Ok);
        Assert.False(session.HasPendingDeferred);
        Assert.True(session.TryBeginDeferredPinMode(7, 0).Ok);
        Assert.True(session.HasPendingDeferred);

        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        ReconnectSession(session, channel);
        Assert.All(channel.PinVisible, v => Assert.Equal(0, v)); // repaired, neighbors untouched
        Assert.False(session.HasPendingDeferred);
    }

    // Post-admission (owner decision 2026-12-14): Braking PWM at idx7 uses the
    // general deferred mechanism like every other PinMode mode — transitions
    // from arbitrary allowed from-values to 8 and back to other allowed modes
    // are admitted (no exact-pair-only restriction), same packet path.
    [Fact]
    public void PinBrakingPwm_GeneralTransitions_StagedFromGenericToBrakingToSpiCs()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        channel.PinVisible[7] = 1; // Generic button actually configured
        using FFBeastSession session = ConnectedDeferredSession(channel);

        Assert.True(session.TryBeginDeferredPinMode(7, 8).Ok); // Generic -> Braking PWM
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        ReconnectSession(session, channel);
        Assert.Equal(8, channel.PinVisible[7]);

        Assert.True(session.TryBeginDeferredPinMode(7, 3).Ok); // Braking PWM -> SPI CS
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        ReconnectSession(session, channel);
        Assert.Equal(3, channel.PinVisible[7]); // only idx7 changed throughout
        Assert.All(channel.PinVisible.Where((_, i) => i != 7), v => Assert.Equal(0, v));
    }

    [Fact]
    public async Task ReconnectLoop_ConnectsWhenDeviceAppears()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        ProbeBuffers.EnqueueFullSnapshot(channel);
        var transport = new ProbeFakeTransport(channel);
        using var session = NewSession(transport, TimeSpan.FromMilliseconds(20));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Task loop = session.RunReconnectLoopAsync(cts.Token);
        transport.Candidates.Add(ProbeBuffers.Candidate());

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (session.State != SessionConnectionState.Connected && !deadline.IsCancellationRequested)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.Equal(SessionConnectionState.Connected, session.State);
        cts.Cancel();
        await loop;
    }

    [Fact]
    public async Task ManualDisconnect_SuppressesReconnectAttempts()
    {
        (ProbeFakeTransport transport, _) = CreateConnectedSetup();
        using var session = NewSession(transport, TimeSpan.FromMilliseconds(20));
        Assert.True(session.Connect());
        int opensAfterConnect = transport.OpenCount;

        session.DisconnectManually();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Task loop = session.RunReconnectLoopAsync(cts.Token);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        cts.Cancel();
        await loop;

        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.Equal(opensAfterConnect, transport.OpenCount);
    }

    [Fact]
    public void Session_WriteSurface_IsExactlyTheGuardedE86Methods()
    {
        // E8.6 structural guard: the only write/save surface on FFBeastSession is
        // the guarded product path (writer/Save session via proof registry) plus
        // the pre-existing DFU exception. No ad-hoc Send* methods may appear.
        string[] methodNames = typeof(FFBeastSession).GetMethods()
            .Select(m => m.Name)
            .ToArray();
        string[] allowed = ["TryWriteField", "TrySavePending", "TryBeginDeferred", "TrySwitchToDfu", "TryApplyPreset"];
        string[] offenders = methodNames
            .Where(n => (n.Contains("Write") || n.Contains("Save") || n.Contains("SendOutput"))
                && !allowed.Contains(n))
            .ToArray();
        Assert.Empty(offenders);
        Assert.Contains("TryWriteField", methodNames);
        Assert.Contains("TrySavePending", methodNames);
        Assert.Contains("TryApplyPreset", methodNames);
    }

    private sealed class DeferredFakeTransport(DeferredApplyOperationTests.DeferredFakeChannel channel)
        : IFFBeastTransport
    {
        public IReadOnlyList<HidDeviceCandidate> EnumerateCandidates() => [channel.Candidate];

        public Task<IFFBeastChannel> OpenAsync(HidDeviceCandidate candidate, CancellationToken cancellationToken = default)
            => Task.FromResult<IFFBeastChannel>(channel);
    }

    [Fact]
    public void DeferredZ0_AppLifecycle_BeginSaveReconnectToggleBackSaveReconnect()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = false };
        var transport = new DeferredFakeTransport(channel);
        using var session = NewSession(transport);
        Assert.True(session.Connect());
        Assert.False(session.HasPendingDeferred);

        var begin = session.TryBeginDeferred(DeferredScenario.ResetCenterOnZ0, 1);
        Assert.True(begin.Ok, begin.Detail);
        Assert.True(session.HasPendingDeferred);

        // The single Save entry routes to the combined deferred Save while
        // staged intent exists in this connection.
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        Assert.False(session.HasPendingDeferred);

        session.DisconnectManually();
        channel.ReconnectAsNewGeneration();
        session.RestartAutoReconnect();
        Assert.True(session.Connect());
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(7, channel.PinVisible[8]);

        // Toggle back: a fresh opposite-direction deferred op, one combined Save.
        var back = session.TryBeginDeferred(DeferredScenario.ResetCenterOnZ0, 0);
        Assert.True(back.Ok, back.Detail);
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);

        session.DisconnectManually();
        channel.ReconnectAsNewGeneration();
        session.RestartAutoReconnect();
        Assert.True(session.Connect());
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(0, channel.PinVisible[8]);
    }

    [Fact]
    public void DeferredPinMode_AppLifecycle_BeginSaveReconnectToggleBack()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var begin = session.TryBeginDeferredPinMode(3, 1);
        Assert.True(begin.Ok, begin.Detail);
        Assert.True(session.HasPendingDeferred);
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);

        ReconnectSession(session, channel);
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(1, channel.PinVisible[3]);

        var back = session.TryBeginDeferredPinMode(3, 0);
        Assert.True(back.Ok, back.Detail);
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);

        ReconnectSession(session, channel);
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(0, channel.PinVisible[3]);
    }

    [Fact]
    public void DeferredCombinedSave_ForcePlusImmediateStatic_OneSave()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        using FFBeastSession session = ConnectedDeferredSession(channel);
        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Immediate;
        SettingsWriteResult write = session.TryWriteField(FieldId.StaticDampeningStrength, 0, 3);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, write.Outcome);

        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Deferred;
        var begin = session.TryBeginDeferred(DeferredScenario.ForceEnabled, 0);
        Assert.True(begin.Ok, begin.Detail);

        // One combined Save persists the immediate edit and the deferred intent.
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        Assert.Equal(1, channel.SaveSendCount);

        ReconnectSession(session, channel);
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(0, channel.ForceVisible);
        Assert.Equal(3, channel.StaticDampeningVisible);

        var back = session.TryBeginDeferred(DeferredScenario.ForceEnabled, 1);
        Assert.True(back.Ok, back.Detail);
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);

        ReconnectSession(session, channel);
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(1, channel.ForceVisible);
        Assert.Equal(3, channel.StaticDampeningVisible);
    }

    [Fact]
    public void DeferredMultiTarget_ForceAndZ0PlusImmediate_OneCombinedSave()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = false };
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var force = session.TryBeginDeferred(DeferredScenario.ForceEnabled, 0);
        Assert.True(force.Ok, force.Detail);
        var z0 = session.TryBeginDeferred(DeferredScenario.ResetCenterOnZ0, 1);
        Assert.True(z0.Ok, z0.Detail);
        Assert.True(session.HasPendingDeferred);

        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Immediate;
        Assert.Equal(SettingsWriteOutcome.AppliedVerified,
            session.TryWriteField(FieldId.StaticDampeningStrength, 0, 3).Outcome);
        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Deferred;

        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        Assert.Equal(1, channel.SaveSendCount);

        ReconnectSession(session, channel);
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(0, channel.ForceVisible);
        Assert.Equal(7, channel.PinVisible[8]);
        Assert.Equal(3, channel.StaticDampeningVisible);
    }

    [Fact]
    public void DeferredReconnect_ClearsPendingIntent_NoReplay_ThenManualRestageAndSaveWorks()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = false };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var begin = session.TryBeginDeferred(DeferredScenario.ForceEnabled, 0);
        Assert.True(begin.Ok, begin.Detail);
        int packetsAfterBegin = channel.SentReports.Count;

        // Reconnect (new generation): the pending intent is dropped, nothing is
        // replayed, and the snapshot shows the actual device value.
        ReconnectSession(session, channel);
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(packetsAfterBegin, channel.SentReports.Count);
        Assert.Equal(1, session.Snapshot!.GetValue(FieldId.ForceEnabled));

        // Manual re-stage in the new connection works and saves normally.
        Assert.True(session.TryBeginDeferred(DeferredScenario.ForceEnabled, 0).Ok);
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        ReconnectSession(session, channel);
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(0, channel.ForceVisible);
    }

    private static FFBeastSession ConnectedDeferredSession(
        DeferredApplyOperationTests.DeferredFakeChannel channel)
    {
        var transport = new DeferredFakeTransport(channel);
        var session = NewSession(transport);
        Assert.True(session.Connect());
        return session;
    }

    private static void ReconnectSession(FFBeastSession session, DeferredApplyOperationTests.DeferredFakeChannel channel)
    {
        session.DisconnectManually();
        channel.ReconnectAsNewGeneration();
        session.RestartAutoReconnect();
        Assert.True(session.Connect());
    }

    [Fact]
    public void TryWriteField_ForceEnabled_DeferredModeRefusedWithoutPacket()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = false };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        SettingsWriteResult result = session.TryWriteField(FieldId.ForceEnabled, 0, 0);
        Assert.Equal(SettingsWriteOutcome.Denied, result.Outcome);
        Assert.Empty(channel.SentReports);
    }

    // ---- E3/T3: genuine deferred write-failure rollback (product path) ----

    /// <summary>E3: a third-value read-back on a fresh staging packet is a
    /// genuine write failure: host registration is rolled back (nothing stays
    /// pending), no Save packet is sent, and the terminal writer outcome
    /// latches the process lockout (safe direction; recovery is E6).</summary>
    [Fact]
    public void DeferredStage_ThirdValueReadback_RollsBackPending_LatchesLockout_NoSavePacket()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.ThirdValue;
        using FFBeastSession session = ConnectedDeferredSession(channel);

        var result = session.TryBeginDeferredPinMode(2, 1);

        Assert.False(result.Ok);
        Assert.Equal("write", result.Stage);
        Assert.False(session.HasPendingDeferred);
        Assert.Empty(session.GetDeferredDesiredValues());
        Assert.Equal(0, channel.SaveSendCount);
        Assert.True(ProcessWriteLockout.IsLatched);
    }

    /// <summary>E3: a failed retarget restores the prior in-memory registration
    /// exactly (previous target still desired), rather than dropping the op.</summary>
    [Fact]
    public void DeferredRetarget_ThirdValueReadback_RestoresPriorRegistration()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        Assert.True(session.TryBeginDeferredPinMode(2, 1).Ok); // staged with Deferred behavior

        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.ThirdValue;
        var result = session.TryBeginDeferredPinMode(2, 7);

        Assert.False(result.Ok);
        Assert.Equal("write", result.Stage);
        Assert.True(session.HasPendingDeferred); // prior registration restored by rollback
        Assert.Equal(1, session.GetDeferredDesiredValues()[(FieldId.PinMode, 2)]);
        Assert.Equal(0, channel.SaveSendCount);
    }

    /// <summary>E3: a device disconnect consumed while the staging packet is
    /// in flight clears the pending registration (disconnect handler) and the
    /// staging call reports "disconnected" — nothing pending, no Save packet.</summary>
    [Fact]
    public void DeferredStage_DisconnectDuringSend_ClearsPending_NoSavePacket()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        channel.AfterWrite = (_, _) => channel.RaiseDisconnected();
        using FFBeastSession session = ConnectedDeferredSession(channel);

        var result = session.TryBeginDeferredPinMode(2, 1);

        Assert.False(result.Ok);
        Assert.Equal("disconnected", result.Stage);
        Assert.False(session.HasPendingDeferred);
        Assert.Empty(session.GetDeferredDesiredValues());
        Assert.Equal(0, channel.SaveSendCount);
    }

    /// <summary>E3: requesting the already-actual value stages nothing (noop
    /// contract the UI F1 presentation branch relies on): no packet, no pending.</summary>
    [Fact]
    public void DeferredStage_RequestedEqualsActual_NoopNoPacketNoPending()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);

        var result = session.TryBeginDeferredPinMode(2, 0); // PinMode[2] actual is 0

        Assert.True(result.Ok);
        Assert.Equal("noop", result.Stage);
        Assert.False(session.HasPendingDeferred);
        Assert.Empty(channel.SentReports);
    }

    // ---- E6: verified reconnect after a latched write error ----

    /// <summary>Transport double whose Open flips the shared fake channel to a
    /// fresh connected generation (models the production new-channel open).</summary>
    private sealed class ReconnectingDeferredTransport(
        DeferredApplyOperationTests.DeferredFakeChannel channel) : IFFBeastTransport
    {
        public IReadOnlyList<HidDeviceCandidate> EnumerateCandidates() => [channel.Candidate];

        public Task<IFFBeastChannel> OpenAsync(HidDeviceCandidate candidate, CancellationToken cancellationToken = default)
        {
            channel.ReconnectAsNewGeneration();
            return Task.FromResult<IFFBeastChannel>(channel);
        }
    }

    private static FFBeastSession ConnectedReconnectingSession(
        DeferredApplyOperationTests.DeferredFakeChannel channel)
    {
        var session = NewSession(new ReconnectingDeferredTransport(channel));
        Assert.True(session.Connect());
        return session;
    }

    [Fact]
    public void LockoutReconnect_VerifiedSameDevice_Clears_FailedCommandNotResent_NewWriteWorks()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.ThirdValue;
        using FFBeastSession session = ConnectedReconnectingSession(channel);

        SettingsWriteResult fault = session.TryWriteField(FieldId.StaticDampeningStrength, 0, 3);
        Assert.Equal(SettingsWriteOutcome.ReadbackMismatch, fault.Outcome);
        Assert.True(ProcessWriteLockout.IsLatched);
        Assert.Single(channel.SentReports);

        session.BeginLockoutReconnect();
        Assert.True(session.Connect()); // simulated auto-reconnect loop
        // Actual device state after the faulted packet (third value landed).
        Assert.Equal(45, session.Snapshot!.GetValue(FieldId.StaticDampeningStrength));

        Assert.True(session.TryClearLockoutAfterReconnect(out string token, TimeSpan.FromMilliseconds(200)), token);
        Assert.False(ProcessWriteLockout.IsLatched);
        Assert.Single(channel.SentReports); // failed command never resent

        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Immediate;
        SettingsWriteResult write = session.TryWriteField(FieldId.StaticDampeningStrength, 0, 2);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, write.Outcome);
        Assert.Equal(2, channel.SentReports.Count); // only the new user write
    }

    [Fact]
    public void LockoutReconnect_IdentityMismatch_KeepsLockout()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.ThirdValue;
        using FFBeastSession session = ConnectedReconnectingSession(channel);
        Assert.Equal(SettingsWriteOutcome.ReadbackMismatch,
            session.TryWriteField(FieldId.StaticDampeningStrength, 0, 3).Outcome);
        string beforeSerial = session.Snapshot!.DeviceSerialFingerprint!;

        channel.SimulateDeviceSwap();
        session.BeginLockoutReconnect();
        Assert.True(session.Connect());
        Assert.NotEqual(beforeSerial, session.Snapshot!.DeviceSerialFingerprint);

        Assert.False(session.TryClearLockoutAfterReconnect(out string token, TimeSpan.FromMilliseconds(200)));
        Assert.Equal("IdentityMismatch", token);
        Assert.True(ProcessWriteLockout.IsLatched);
    }

    [Fact]
    public void LockoutReconnect_UnconfirmedClose_KeepsLockout()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.ThirdValue;
        using FFBeastSession session = ConnectedReconnectingSession(channel);
        Assert.Equal(SettingsWriteOutcome.ReadbackMismatch,
            session.TryWriteField(FieldId.StaticDampeningStrength, 0, 3).Outcome);

        // Device drops and the loop reconnects; the old channel's physical
        // release never completes within the bound.
        channel.RaiseDisconnected();
        Assert.True(session.Connect());
        channel.PhysicalCloseCompletionOverride = new TaskCompletionSource().Task;

        Assert.False(session.TryClearLockoutAfterReconnect(out string token, TimeSpan.FromMilliseconds(150)));
        Assert.Equal("UnconfirmedClose", token);
        Assert.True(ProcessWriteLockout.IsLatched);
    }

    [Fact]
    public void LockoutReconnect_FailedRelease_KeepsLockout()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.ThirdValue;
        using FFBeastSession session = ConnectedReconnectingSession(channel);
        Assert.Equal(SettingsWriteOutcome.ReadbackMismatch,
            session.TryWriteField(FieldId.StaticDampeningStrength, 0, 3).Outcome);

        channel.RaiseDisconnected();
        Assert.True(session.Connect());
        channel.PhysicalReleaseFailed = true;

        Assert.False(session.TryClearLockoutAfterReconnect(out string token, TimeSpan.FromMilliseconds(150)));
        Assert.Equal("PhysicalReleaseFailed", token);
        Assert.True(ProcessWriteLockout.IsLatched);
    }

    [Fact]
    public void LockoutReconnect_DeferredFault_UniformVerifiedClear()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.ThirdValue;
        using FFBeastSession session = ConnectedReconnectingSession(channel);

        var result = session.TryBeginDeferredPinMode(2, 1);
        Assert.False(result.Ok);
        Assert.True(ProcessWriteLockout.IsLatched);
        int packetsAfterFault = channel.SentReports.Count;

        session.BeginLockoutReconnect();
        Assert.True(session.Connect());
        Assert.False(session.HasPendingDeferred);

        Assert.True(session.TryClearLockoutAfterReconnect(out string token, TimeSpan.FromMilliseconds(200)), token);
        Assert.False(ProcessWriteLockout.IsLatched);
        Assert.Equal(packetsAfterFault, channel.SentReports.Count); // nothing resent
    }

    /// <summary>E6/M1 regression: a deferred Begin (auto-reconnect won the
    /// race to a substituted controller) must not redefine the fault
    /// baseline — the clear still verifies against the original device.</summary>
    [Fact]
    public void LockoutReconnect_DeferredBeginAfterSubstitutedReconnect_BaselinePreserved()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.ThirdValue;
        using FFBeastSession session = ConnectedReconnectingSession(channel);
        Assert.Equal(SettingsWriteOutcome.ReadbackMismatch,
            session.TryWriteField(FieldId.StaticDampeningStrength, 0, 3).Outcome);
        string originalSerial = session.Snapshot!.DeviceSerialFingerprint!;

        // Device drops; the loop reconnects to a substituted controller
        // before the deferred Begin runs.
        channel.RaiseDisconnected();
        channel.SimulateDeviceSwap();
        Assert.True(session.Connect());
        Assert.NotEqual(originalSerial, session.Snapshot!.DeviceSerialFingerprint);

        session.BeginLockoutReconnect();
        Assert.True(session.Connect());

        Assert.False(session.TryClearLockoutAfterReconnect(out string token, TimeSpan.FromMilliseconds(200)));
        Assert.Equal("IdentityMismatch", token);
        Assert.True(ProcessWriteLockout.IsLatched);
    }

    /// <summary>E6/M2 regression: a generation flap during the close wait
    /// returns the retryable GenerationChanged token with the fault context
    /// retained; a second clear call against the stable snapshot succeeds.</summary>
    [Fact]
    public async Task LockoutReconnect_GenerationChangedDuringWait_RetrySucceeds()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.ThirdValue;
        using FFBeastSession session = ConnectedReconnectingSession(channel);
        Assert.Equal(SettingsWriteOutcome.ReadbackMismatch,
            session.TryWriteField(FieldId.StaticDampeningStrength, 0, 3).Outcome);

        channel.RaiseDisconnected();
        Assert.True(session.Connect());

        var closeTcs = new TaskCompletionSource();
        channel.PhysicalCloseCompletionOverride = closeTcs.Task;
        Task<bool> first = Task.Run(() => session.TryClearLockoutAfterReconnect(
            out string _, TimeSpan.FromSeconds(5)));
        Thread.Sleep(250); // let the first call capture its snapshot before the flap

        // Device flaps to another generation while the clear waits.
        channel.RaiseDisconnected();
        Assert.True(session.Connect());
        closeTcs.TrySetResult();

        Guid genBeforeRetry = session.CurrentGeneration;
        Assert.NotEqual(Guid.Empty, genBeforeRetry);
        Assert.False(await first);
        Assert.True(ProcessWriteLockout.IsLatched);

        // Context retained: the retry verifies against the stable snapshot.
        channel.PhysicalCloseCompletionOverride = Task.CompletedTask;
        Assert.True(session.TryClearLockoutAfterReconnect(out string token, TimeSpan.FromMilliseconds(200)), token);
        Assert.False(ProcessWriteLockout.IsLatched);
    }

    // ---- E21.2 A1 (D-16): expected-disconnect slot ownership ----

    [Fact]
    public async Task ExpectedRestart_ConcurrentSaveDuringRebootSend_BusyDoesNotOverwriteOrClearSlot()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var expected = new List<ExpectedRestartKind>();
        session.ExpectedDisconnect += (_, e) => expected.Add(e.Kind);

        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        channel.GenericSendHook = _ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(15));
        };
        channel.DisconnectOnGenericSend = true;

        Task<GenericCommandResult> reboot = Task.Run(() => session.TryReboot());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
            "reboot send entered");

        SaveResult save = session.TrySavePending();

        Assert.Equal(SaveOutcome.Busy, save.Outcome);
        Assert.Equal(0, channel.SaveSendCount);
        Assert.Empty(channel.SentSaveReports);

        release.Set();
        GenericCommandResult rebootResult = await reboot.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(GenericCommandOutcome.Sent, rebootResult.Outcome);
        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.Equal([ExpectedRestartKind.Reboot], expected);
        Assert.Equal(0, session.Counters.Disconnects);
    }

    [Fact]
    public void ExpectedRestart_SavePendingReservation_BlocksConcurrentRebootAndDfu_KeepsWatch()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var expected = new List<ExpectedRestartKind>();
        var timeouts = new List<ExpectedRestartKind>();
        session.ExpectedDisconnect += (_, e) => expected.Add(e.Kind);
        session.ExpectedReconnectTimeout += (_, e) => timeouts.Add(e.Kind);
        session.ExpectedReturnTimeout = TimeSpan.FromMilliseconds(60);

        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        Assert.Equal(1, channel.SaveSendCount);

        // Slot stays reserved after SaveSent until disconnect/timeout/reconnect.
        Assert.Equal(GenericCommandOutcome.Busy, session.TryReboot().Outcome);
        Assert.Equal(GenericCommandOutcome.Busy, session.TrySwitchToDfu().Outcome);
        Assert.Empty(channel.GenericCommands);
        Assert.Equal(1, channel.SaveSendCount);

        channel.RaiseDisconnected();
        Assert.Equal([ExpectedRestartKind.Save], expected);
        Assert.Equal(0, session.Counters.Disconnects);
        Assert.Empty(timeouts);

        for (int i = 0; i < 100 && timeouts.Count == 0; i++)
        {
            Thread.Sleep(10);
            session.EvaluateExpectedReconnectDeadline();
        }
        Assert.Equal([ExpectedRestartKind.Save], timeouts);
        Assert.Equal(1, session.Counters.Disconnects);
    }

    [Fact]
    public void ExpectedRestart_NonSentReboot_ReleasesOwnReservation_NextCommandWorks()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var expected = new List<ExpectedRestartKind>();
        session.ExpectedDisconnect += (_, e) => expected.Add(e.Kind);

        channel.ThrowOnGenericSend = true;
        GenericCommandResult failed = session.TryReboot();
        Assert.NotEqual(GenericCommandOutcome.Sent, failed.Outcome);
        Assert.Equal(SessionConnectionState.Connected, session.State);
        Assert.False(ProcessWriteLockout.IsLatched);

        channel.ThrowOnGenericSend = false;
        channel.DisconnectOnGenericSend = true;
        Assert.Equal(GenericCommandOutcome.Sent, session.TryReboot().Outcome);
        Assert.Equal([ExpectedRestartKind.Reboot], expected);
        Assert.Equal(0, session.Counters.Disconnects);
    }

    [Fact]
    public void ExpectedRestart_SavePreSendDenied_ReleasesOwnReservationAndRetrySucceeds()
    {
        (ProbeFakeTransport transport, ProbeFakeChannel channel) = CreateConnectedSetup();
        using FFBeastSession session = NewSession(transport);
        Assert.True(session.Connect());
        ProbeBuffers.EnqueueFullSnapshot(channel); // fresh capture for the denied Save

        channel.SaveException = new ReportRefusedException("simulated pre-send Save refusal");
        SaveResult denied = session.TrySavePending();

        Assert.Equal(SaveOutcome.Denied, denied.Outcome);
        Assert.Empty(channel.SentSaveReports);
        Assert.False(ProcessWriteLockout.IsLatched);
        Assert.Equal(SessionConnectionState.Connected, session.State);

        // The reservation was released: an immediate retry is not Busy and works.
        channel.SaveException = null;
        ProbeBuffers.EnqueueFullSnapshot(channel); // fresh capture for the retry
        SaveResult sent = session.TrySavePending();
        Assert.Equal(SaveOutcome.SaveSent, sent.Outcome);
        Assert.Single(channel.SentSaveReports);
    }

    // ---- E21.2 A2 (D-06/D-07): deferred serialization and snapshot recapture ----

    [Fact]
    public async Task DeferredStageHoldsGate_ConcurrentSaveBusy_NoSaveOfUnconfirmedIntent()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        channel.BeforeWriteHook = (_, _, _) =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(15));
        };

        Task<FFBeastSession.DeferredUiResult> stageTask = Task.Run(() => session.TryBeginDeferredPinMode(2, 1));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
            "deferred packet send entered");

        // Save runs while the deferred packet is still in flight: the common
        // gate is held by Stage, so Save must be refused before sending anything.
        SaveResult concurrentSave = session.TrySavePending();

        Assert.Equal(SaveOutcome.Busy, concurrentSave.Outcome);
        Assert.Equal(0, channel.SaveSendCount);
        Assert.Empty(channel.SentSaveReports);

        release.Set();
        var stage = await stageTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(stage.Ok, stage.Detail);
        Assert.True(session.HasPendingDeferred);
        Assert.Single(channel.SentReports);

        // After the confirmed deferred stage, Save sees the finalized pending op.
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        Assert.Equal(1, channel.SaveSendCount);
    }

    [Fact]
    public async Task SaveHoldsGate_ConcurrentDeferredStageBusy_NoRegistrationOrPacket()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        channel.SaveSendHook = () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(15));
        };

        Task<SaveResult> saveTask = Task.Run(() => session.TrySavePending());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
            "Save send entered");

        var stage = session.TryBeginDeferredPinMode(2, 1);

        Assert.False(stage.Ok);
        Assert.Equal("busy", stage.Stage);
        Assert.False(session.HasPendingDeferred);
        Assert.Empty(channel.SentReports);

        release.Set();
        SaveResult save = await saveTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(SaveOutcome.SaveSent, save.Outcome);
        Assert.Equal(1, channel.SaveSendCount);
        Assert.Empty(session.GetDeferredDesiredValues());
    }

    [Fact]
    public async Task DeferredRetargetAndCancelHoldGate_ConcurrentSaveBusy_UsesFinalConfirmedState()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        Assert.True(session.TryBeginDeferredPinMode(2, 1).Ok);

        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        channel.BeforeWriteHook = (_, _, _) =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(15));
        };

        // Retarget while a Save races: Save must be Busy and see no unconfirmed state.
        Task<FFBeastSession.DeferredUiResult> retargetTask = Task.Run(() => session.TryBeginDeferredPinMode(2, 7));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
            "retarget packet send entered");
        SaveResult saveDuringRetarget = session.TrySavePending();
        Assert.Equal(SaveOutcome.Busy, saveDuringRetarget.Outcome);
        Assert.Equal(0, channel.SaveSendCount);
        release.Set();
        var retarget = await retargetTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(retarget.Ok, retarget.Detail);
        Assert.Equal(7, session.GetDeferredDesiredValues()[(FieldId.PinMode, 2)]);

        // Cancel (retarget back to the device baseline) under the same race rules.
        entered.Reset();
        release.Reset();
        Task<FFBeastSession.DeferredUiResult> cancelTask = Task.Run(() => session.TryBeginDeferredPinMode(2, 0));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
            "cancel packet send entered");
        SaveResult saveDuringCancel = session.TrySavePending();
        Assert.Equal(SaveOutcome.Busy, saveDuringCancel.Outcome);
        Assert.Equal(0, channel.SaveSendCount);
        release.Set();
        var cancel = await cancelTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(cancel.Ok, cancel.Detail);
        Assert.Equal("deferred-cancelled", cancel.Stage);
        Assert.False(session.HasPendingDeferred);
        Assert.Empty(session.GetDeferredDesiredValues());

        // Save now proceeds without any stale deferred intent.
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        Assert.Equal(1, channel.SaveSendCount);
        Assert.Equal(0, channel.PinVisible[2]);
    }

    // ---- E21.2 A3 (D-14): unconfirmed physical release lockout ----

    [Fact]
    public void CleanupChannel_UnconfirmedPhysicalRelease_LatchesProcessLockout()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        channel.PhysicalCloseCompletionOverride = Task.FromException(new IOException("simulated unconfirmed physical release"));

        session.DisconnectManually();

        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.True(ProcessWriteLockout.IsLatched);
        Assert.Equal(WriteLockoutReason.PhysicalReleaseUnconfirmed, ProcessWriteLockout.Reason);
    }

    [Fact]
    public void CleanupChannel_FailedPhysicalRelease_LatchesFailedReason()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        channel.PhysicalReleaseFailed = true;
        channel.PhysicalCloseCompletionOverride = Task.FromException(new IOException("simulated failed physical release"));

        session.DisconnectManually();

        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.True(ProcessWriteLockout.IsLatched);
        Assert.Equal(WriteLockoutReason.PhysicalReleaseFailed, ProcessWriteLockout.Reason);
    }

    [Fact]
    public void TryReboot_UnconfirmedCleanup_LatchesProcessLockout()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        channel.PhysicalCloseCompletionOverride = Task.FromException(new IOException("simulated unconfirmed physical release"));

        GenericCommandResult result = session.TryReboot();

        Assert.Equal(GenericCommandOutcome.Sent, result.Outcome);
        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.True(ProcessWriteLockout.IsLatched);
        Assert.Equal(WriteLockoutReason.PhysicalReleaseUnconfirmed, ProcessWriteLockout.Reason);
    }

    [Fact]
    public void LockoutReconnect_LatePhysicalReleaseFailureAfterTimeout_CannotClearLockout()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        channel.StaticDampeningVisible = channel.StaticDampeningFlash = 2;
        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.ThirdValue;
        using FFBeastSession session = ConnectedReconnectingSession(channel);
        Assert.Equal(SettingsWriteOutcome.ReadbackMismatch,
            session.TryWriteField(FieldId.StaticDampeningStrength, 0, 3).Outcome);
        Assert.True(ProcessWriteLockout.IsLatched);

        channel.RaiseDisconnected();
        // Late physical-release failure observed after the lockout was latched.
        channel.PhysicalReleaseFailed = true;
        Assert.True(session.Connect());
        channel.PhysicalCloseCompletionOverride = Task.FromException(new IOException("late Dispose failure"));

        Assert.False(session.TryClearLockoutAfterReconnect(out string token, TimeSpan.FromMilliseconds(150)));
        Assert.Equal("PhysicalReleaseFailed", token);
        Assert.True(ProcessWriteLockout.IsLatched);
    }

    [Fact]
    public void DeferredImmediateAppliedVerified_RecapturesSnapshot_RetargetRefused_NextWriteAndSaveWork()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel
        {
            Registered = true,
            Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Immediate,
        };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        Assert.Equal(0, session.Snapshot!.GetValue(FieldId.PinMode, 2));
        Assert.Equal(0, session.BaselineSnapshot!.GetValue(FieldId.PinMode, 2));

        var stage = session.TryBeginDeferredPinMode(2, 1);

        Assert.True(stage.Ok, stage.Detail);
        Assert.Equal(1, session.Snapshot!.GetValue(FieldId.PinMode, 2));
        Assert.Equal(0, session.BaselineSnapshot!.GetValue(FieldId.PinMode, 2)); // baseline untouched

        // A following ordinary write must not be refused as StaleSnapshot.
        SettingsWriteResult next = session.TryWriteField(FieldId.TotalEffectStrength, 0, 70);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, next.Outcome);

        // E21.2 safety: an already-applied deferred op cannot be retargeted/cancelled
        // against the old from-value; refused before any packet (no ReadbackMismatch lockout).
        int packetsBeforeRetarget = channel.SentReports.Count;
        var retarget = session.TryBeginDeferredPinMode(2, 7);
        Assert.False(retarget.Ok);
        Assert.Equal("applied", retarget.Stage);
        var cancel = session.TryBeginDeferredPinMode(2, 0);
        Assert.False(cancel.Ok);
        Assert.Equal("applied", cancel.Stage);
        Assert.Equal(packetsBeforeRetarget, channel.SentReports.Count);
        Assert.Equal(1, session.Snapshot!.GetValue(FieldId.PinMode, 2));
        Assert.Equal(0, session.BaselineSnapshot!.GetValue(FieldId.PinMode, 2));
        Assert.False(ProcessWriteLockout.IsLatched);

        SettingsWriteResult afterRefusal = session.TryWriteField(FieldId.TotalEffectStrength, 0, 75);
        Assert.Equal(SettingsWriteOutcome.AppliedVerified, afterRefusal.Outcome);

        // The applied deferred op is still pending for the combined Save.
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        Assert.Equal(1, channel.SaveSendCount);
        Assert.Equal(1, channel.PinFlash[2]);
    }

    // ---- E21.2 audit follow-up: E1 indeterminate send, arm-before-send, lease ----

    [Fact]
    public async Task ExpectedRestart_DisconnectDuringSend_NonSentOutcome_KeepsE1ReturnWatch()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var expected = new List<ExpectedRestartKind>();
        var timeouts = new List<ExpectedRestartKind>();
        session.ExpectedDisconnect += (_, e) => expected.Add(e.Kind);
        session.ExpectedReconnectTimeout += (_, e) => timeouts.Add(e.Kind);
        session.ExpectedReturnTimeout = TimeSpan.FromMilliseconds(60);

        channel.ThrowOnGenericSend = true;
        channel.DisconnectOnGenericSend = true;
        GenericCommandResult result = await Task.Run(() => session.TryReboot())
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.NotEqual(GenericCommandOutcome.Sent, result.Outcome);
        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.Equal([ExpectedRestartKind.Reboot], expected);
        Assert.Equal(0, session.Counters.Disconnects);
        Assert.Empty(timeouts);

        for (int i = 0; i < 100 && timeouts.Count == 0; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
            session.EvaluateExpectedReconnectDeadline();
        }
        Assert.Equal([ExpectedRestartKind.Reboot], timeouts);
        Assert.Equal(1, session.Counters.Disconnects);
    }

    [Fact]
    public void ExpectedRestart_DisconnectDuringPreSendCapture_IsNotExpectedDisconnect()
    {
        int disconnectAtRead = -1;
        ProbeFakeChannel? channelRef = null;
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate())
        {
            OnFeatureReadCompleted = readCount =>
            {
                if (readCount == disconnectAtRead)
                {
                    channelRef!.Disconnect();
                }
            },
        };
        channelRef = channel;
        ProbeBuffers.EnqueueFullSnapshot(channel); // Connect capture
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        using FFBeastSession session = NewSession(transport);
        var expected = new List<ExpectedRestartKind>();
        session.ExpectedDisconnect += (_, e) => expected.Add(e.Kind);
        Assert.True(session.Connect());
        disconnectAtRead = channel.FeatureReadCount + 1; // first read of the fresh pre-Save capture
        ProbeBuffers.EnqueueFullSnapshot(channel); // fresh pre-Save capture

        SaveResult result = session.TrySavePending();

        Assert.NotEqual(SaveOutcome.SaveSent, result.Outcome);
        Assert.Empty(expected); // was not armed -> not an expected disconnect
        Assert.Equal(1, session.Counters.Disconnects);
        Assert.Equal(SessionConnectionState.Disconnected, session.State);
        Assert.Empty(channel.SentSaveReports);
        Assert.False(ProcessWriteLockout.IsLatched);
    }

    [Fact]
    public void ExpectedRestart_SaveSent_BlocksNonRestartOperationsUntilDisconnectOrTimeout()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        session.ExpectedReturnTimeout = TimeSpan.FromMilliseconds(60);
        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        Assert.Equal(1, channel.SaveSendCount);
        int packetsAfterSave = channel.SentReports.Count;
        int genericsAfterSave = channel.GenericCommands.Count;

        Assert.Equal(SaveOutcome.Busy, session.TrySavePending().Outcome);
        Assert.Equal(1, channel.SaveSendCount);
        Assert.Equal(GenericCommandOutcome.Busy, session.TryResetCenter().Outcome);
        SettingsWriteResult write = session.TryWriteField(FieldId.TotalEffectStrength, 0, 70);
        Assert.Equal(SettingsWriteOutcome.Busy, write.Outcome);
        var stage = session.TryBeginDeferredPinMode(2, 1);
        Assert.False(stage.Ok);
        Assert.Equal("busy", stage.Stage);
        var preset = DevicePreset.Create(Guid.NewGuid(), "P",
            [new PresetFieldValue(FieldId.TotalEffectStrength, 60)]);
        PresetApplyResult apply = session.TryApplyPreset(preset);
        Assert.Equal(PresetApplyOutcome.Failed, apply.Outcome);
        Assert.Contains(apply.Results, r => r.Outcome == SettingsWriteOutcome.Busy);
        Assert.Equal(packetsAfterSave, channel.SentReports.Count);
        Assert.Equal(genericsAfterSave, channel.GenericCommands.Count);
        Assert.False(session.HasPendingDeferred);

        // Timeout releases the reservation/lease; a fresh connection works again.
        var timeouts = new List<ExpectedRestartKind>();
        session.ExpectedReconnectTimeout += (_, e) => timeouts.Add(e.Kind);
        channel.RaiseDisconnected();
        for (int i = 0; i < 100 && timeouts.Count == 0; i++)
        {
            Thread.Sleep(10);
            session.EvaluateExpectedReconnectDeadline();
        }
        Assert.Equal([ExpectedRestartKind.Save], timeouts);
        channel.ReconnectAsNewGeneration();
        Assert.True(session.Connect());
        Assert.Equal(GenericCommandOutcome.Sent, session.TryResetCenter().Outcome);
    }

    [Fact]
    public void StageNoopAndAlreadyStaged_ReturnBusyWhileGateIsHeld_ThenIdempotentWhenFree()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var writer = new SettingsWriter(channel, new FirmwareCompatibility());

        using (IDisposable? lease = writer.TryAcquireExclusiveScope())
        {
            Assert.NotNull(lease);
            var held = session.TryBeginDeferredPinMode(2, 0);
            Assert.False(held.Ok);
            Assert.Equal("busy", held.Stage);
        }

        var noop = session.TryBeginDeferredPinMode(2, 0);
        Assert.True(noop.Ok);
        Assert.Equal("noop", noop.Stage);

        Assert.True(session.TryBeginDeferredPinMode(2, 1).Ok);
        using (IDisposable? lease = writer.TryAcquireExclusiveScope())
        {
            Assert.NotNull(lease);
            var held = session.TryBeginDeferredPinMode(2, 1);
            Assert.False(held.Ok);
            Assert.Equal("busy", held.Stage);
        }

        var already = session.TryBeginDeferredPinMode(2, 1);
        Assert.True(already.Ok);
        Assert.Equal("deferred-written-awaiting-save", already.Stage);
    }

    [Fact]
    public async Task WriteAndPreset_ContendWithHeldDeferredGate_ReturnBusyWithoutStaleSnapshot()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        channel.BeforeWriteHook = (_, _, _) =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(15));
        };
        try
        {
            Task<FFBeastSession.DeferredUiResult> stageTask = Task.Run(() => session.TryBeginDeferredPinMode(2, 1));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            int packets = channel.SentReports.Count;

            SettingsWriteResult write = session.TryWriteField(FieldId.TotalEffectStrength, 0, 70);
            Assert.Equal(SettingsWriteOutcome.Busy, write.Outcome);
            var preset = DevicePreset.Create(Guid.NewGuid(), "P",
                [new PresetFieldValue(FieldId.TotalEffectStrength, 60)]);
            PresetApplyResult apply = session.TryApplyPreset(preset);
            Assert.Equal(PresetApplyOutcome.Failed, apply.Outcome);
            Assert.Contains(apply.Results, r => r.Outcome == SettingsWriteOutcome.Busy);
            Assert.Equal(packets, channel.SentReports.Count);

            release.Set();
            var stage = await stageTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(stage.Ok, stage.Detail);

            channel.BeforeWriteHook = null;
            channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Immediate;
            SettingsWriteResult after = session.TryWriteField(FieldId.TotalEffectStrength, 0, 70);
            Assert.Equal(SettingsWriteOutcome.AppliedVerified, after.Outcome);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public void ExpectedRestart_RebootPreSendDenied_ReleasesReservationAndRetryWorks()
    {
        (ProbeFakeTransport transport, ProbeFakeChannel channel) = CreateConnectedSetup();
        using FFBeastSession session = NewSession(transport);
        Assert.True(session.Connect());

        channel.GenericException = new ReportRefusedException("simulated pre-send Reboot refusal");
        GenericCommandResult denied = session.TryReboot();

        Assert.Equal(GenericCommandOutcome.Denied, denied.Outcome);
        Assert.Empty(channel.SentReports);
        Assert.False(ProcessWriteLockout.IsLatched);
        Assert.Equal(SessionConnectionState.Connected, session.State);

        channel.GenericException = null;
        Assert.Equal(GenericCommandOutcome.Sent, session.TryReboot().Outcome);
        Assert.Single(channel.SentReports);
    }

    [Fact]
    public async Task ExpectedRestart_DisconnectDuringSend_DelayedEvent_KeepsExpectedSlotAndE1Watch()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        using FFBeastSession session = ConnectedDeferredSession(channel);
        var expected = new List<ExpectedRestartKind>();
        session.ExpectedDisconnect += (_, e) => expected.Add(e.Kind);
        session.ExpectedReturnTimeout = TimeSpan.FromMilliseconds(500);

        channel.ThrowOnGenericSend = true;
        channel.GenericSendHook = _ => channel.Disconnect(); // terminal latch, event not delivered yet
        GenericCommandResult result = await Task.Run(() => session.TryReboot())
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.NotEqual(GenericCommandOutcome.Sent, result.Outcome);
        Assert.Empty(expected); // event still pending
        Assert.Equal(0, session.Counters.Disconnects);

        channel.RaiseDisconnected();
        Assert.Equal([ExpectedRestartKind.Reboot], expected);
        Assert.Equal(0, session.Counters.Disconnects);
        Assert.Equal(SessionConnectionState.Disconnected, session.State);
    }

    [Fact]
    public void ExpectedRestart_DfuSent_ReleasesReservationAndGateLease()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        Assert.Equal(GenericCommandOutcome.Sent, session.TrySwitchToDfu().Outcome);
        // DFU has no return watch: Sent releases its reservation and gate lease.
        using IDisposable? lease = new SettingsWriter(channel, new FirmwareCompatibility()).TryAcquireExclusiveScope();
        Assert.NotNull(lease);
    }
}
