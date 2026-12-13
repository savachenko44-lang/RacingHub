using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

[Collection("ProcessLockout")]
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

    /// <summary>E8.6-PRO-Periphery: the Core write gate follows the shipped
    /// Setup matrix — Analog only on Pin 1–3, and Braking PWM (8) stays
    /// blocked on every pin pending the owner's unlock decision (research
    /// presented; presence in Setup alone is not write proof). Denied
    /// attempts send no packet.</summary>
    [Fact]
    public void PinModeGate_BrakingPwmBlocked_AnalogOnlyPin1To3()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using FFBeastSession session = ConnectedDeferredSession(channel);
        int before = channel.SentReports.Count;

        Assert.False(session.TryBeginDeferredPinMode(7, 8).Ok); // Pin 8 Braking PWM: blocked
        Assert.False(session.TryBeginDeferredPinMode(3, 2).Ok); // Pin 4 Analog: not offered
        Assert.False(session.TryBeginDeferredPinMode(8, 2).Ok); // Z0 Analog: not offered
        Assert.Equal(before, channel.SentReports.Count);

        Assert.True(session.TryBeginDeferredPinMode(0, 2).Ok); // Pin 1 Analog: allowed
        Assert.True(session.TryBeginDeferredPinMode(7, 7).Ok); // Pin 8 Reset center: allowed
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
}
