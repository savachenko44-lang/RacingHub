using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

/// <summary>
/// E8.6 post-audit regression tests under the simplified model (owner decision
/// 2026-12-12): the controller is the only source of truth, deferred staging
/// lives only in session memory for the current connection, and disconnect /
/// reconnect never restores or replays anything. Guards that remain (tuple,
/// license, generation, common gate) keep their regression coverage here.
/// </summary>
[Collection("ProcessLockout")]
public sealed class E86PostAuditTests
{
    public E86PostAuditTests() => ProcessWriteLockout.ResetForTests();

    private static FFBeastSession NewSession(IFFBeastTransport transport)
        => new(transport);

    private sealed class SwitchTransport(DeferredApplyOperationTests.DeferredFakeChannel initial)
        : IFFBeastTransport
    {
        public DeferredApplyOperationTests.DeferredFakeChannel Current { get; set; } = initial;

        public IReadOnlyList<HidDeviceCandidate> EnumerateCandidates() => [Current.Candidate];

        public Task<IFFBeastChannel> OpenAsync(HidDeviceCandidate candidate, CancellationToken cancellationToken = default)
            => Task.FromResult<IFFBeastChannel>(Current);
    }

    [Fact]
    public void DisconnectClearsPending_NoPacketOnReconnectToOtherController()
    {
        // Simplified model: staged intent is forgotten on disconnect; reconnect
        // (even to a different controller) replays nothing and shows actuals.
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        var transport = new SwitchTransport(channel);
        using var session = NewSession(transport);
        Assert.True(session.Connect());
        Assert.True(session.TryBeginDeferred(DeferredScenario.ForceEnabled, 0).Ok);
        Assert.True(session.HasPendingDeferred);
        int packetsAfterStage = channel.SentReports.Count;

        channel.RaiseDisconnected();
        Assert.False(session.HasPendingDeferred);
        channel.SimulateDeviceSwap(); // different serial -> different fingerprints
        channel.ReconnectAsNewGeneration();
        Assert.True(session.Connect());

        Assert.Equal(packetsAfterStage, channel.SentReports.Count); // nothing replayed
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(1, session.Snapshot!.GetValue(FieldId.ForceEnabled)); // snapshot is truth
    }

    [Fact]
    public void UnknownFirmwareTuple_DeferredStageRefusedNoPacket()
    {
        // Deferred semantics are proven only for the admitted tuple.
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel
        {
            FirmwareTuple = new FirmwareVersion(3, 7, 7, 7),
        };
        using var session = NewSession(new SwitchTransport(channel));
        Assert.True(session.Connect());

        var result = session.TryBeginDeferred(DeferredScenario.ForceEnabled, 0);

        Assert.False(result.Ok);
        Assert.Equal("tuple", result.Stage);
        Assert.Empty(channel.SentReports);
        Assert.False(session.HasPendingDeferred);
    }

    [Fact]
    public void LicenseDowngradeAcrossReconnect_PendingDropped_NoPacketToLight()
    {
        // A PRO-staged PinMode intent does not survive the disconnect, so it can
        // never be replayed onto the same device now reporting Light.
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel { Registered = true };
        using var session = NewSession(new SwitchTransport(channel));
        Assert.True(session.Connect());
        Assert.True(session.TryBeginDeferredPinMode(0, 1).Ok);
        int packetsAfterStage = channel.SentReports.Count;

        channel.RaiseDisconnected();
        channel.Registered = false; // same device identity, Light license now
        channel.ReconnectAsNewGeneration();
        Assert.True(session.Connect());

        Assert.Equal(packetsAfterStage, channel.SentReports.Count);
        Assert.False(session.HasPendingDeferred);
    }

    [Fact]
    public void GateHeld_DeferredPacketRefusedBusy_StateRolledBackClean()
    {
        // The deferred packet observes the common channel gate; Busy is a
        // pre-send refusal that leaves no pending registration behind.
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        using var session = NewSession(new SwitchTransport(channel));
        Assert.True(session.Connect());
        var compat = new FirmwareCompatibility([new FirmwareVersion(1, 26, 1, 1)]);
        var writer = new SettingsWriter(channel, compat);
        using (IDisposable? lease = writer.TryAcquireExclusiveScope())
        {
            Assert.NotNull(lease);

            SettingsWriteResult immediate = session.TryWriteField(FieldId.PGain, 0, 30);
            Assert.Equal(SettingsWriteOutcome.Busy, immediate.Outcome);

            var deferred = session.TryBeginDeferred(DeferredScenario.ForceEnabled, 0);
            Assert.False(deferred.Ok);
            Assert.Equal("busy", deferred.Stage);
            Assert.Empty(channel.SentReports); // nothing crossed the gate
        }

        Assert.False(session.HasPendingDeferred);

        var after = session.TryBeginDeferred(DeferredScenario.ForceEnabled, 0);
        Assert.True(after.Ok, after.Detail);
        Assert.Single(channel.SentReports);
    }

    [Fact]
    public async Task RebootRace_ReconnectDuringIndeterminateSend_PendingClearedNoReplay()
    {
        // Reconnect during an indeterminate Reboot send: the disconnect clears
        // the in-memory pending list; the reconnect replays nothing.
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        using var session = NewSession(new SwitchTransport(channel));
        Assert.True(session.Connect());
        Assert.True(session.TryBeginDeferred(DeferredScenario.ForceEnabled, 0).Ok);
        int packetsAfterStage = channel.SentReports.Count;

        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        channel.GenericSendHook = _ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(15));
            channel.Disconnect(); // terminal latch, no event (send thread)
            throw new IOException("simulated drop during reboot send");
        };

        Task<GenericCommandResult> reboot = Task.Run(() => session.TryReboot());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
            "reboot send entered");

        channel.RaiseDisconnected();
        channel.ReconnectAsNewGeneration();
        Assert.True(session.Connect());
        Assert.False(session.HasPendingDeferred);

        release.Set();
        GenericCommandResult result = await reboot;
        Assert.Equal(GenericCommandOutcome.Disconnected, result.Outcome);
        Assert.False(session.HasPendingDeferred);
        Assert.Equal(packetsAfterStage, channel.SentReports.Count); // nothing replayed
        Assert.Equal(1, channel.ForceFlash); // nothing persisted
    }

    [Fact]
    public void UnsupportedTuple_SaveRefusedNoPacket_EvenWithNoChanges()
    {
        // Save availability requires a supported firmware tuple (core defense in
        // depth behind the VM gate): refused before anything is sent.
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel
        {
            FirmwareTuple = new FirmwareVersion(3, 7, 7, 7),
        };
        using var session = NewSession(new SwitchTransport(channel));
        Assert.True(session.Connect());

        Assert.Equal(SaveOutcome.Denied, session.TrySavePending().Outcome);
        Assert.Empty(channel.SentSaveReports);
    }

    [Fact]
    public void NoChangeSave_SentOnce_AndPendingAttemptsUnaffected()
    {
        // Clean-session Save is sent exactly once (Setup parity) and succeeds
        // when the live device still equals the full baseline.
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        using var session = NewSession(new SwitchTransport(channel));
        Assert.True(session.Connect());

        Assert.Equal(SaveOutcome.SaveSent, session.TrySavePending().Outcome);
        Assert.Equal(1, channel.SaveSendCount);
    }

    [Fact]
    public void StaleGeneration_AllPreparedOperationsRefusedWithoutSend()
    {
        // Operations prepared under a previous connection generation are refused
        // (no packet) after a generation change; current generation works.
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel
        {
            Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Immediate,
        };
        using var session = NewSession(new SwitchTransport(channel));
        Assert.True(session.Connect());
        Guid stale = session.CurrentGeneration;
        Assert.NotEqual(Guid.Empty, stale);
        channel.BumpGenerationOnly();

        Assert.Equal(SettingsWriteOutcome.DeviceChanged,
            session.TryWriteField(FieldId.PGain, 0, 30, expectedGeneration: stale).Outcome);
        Assert.Equal(GenericCommandOutcome.DeviceChanged, session.TrySwitchToDfu(stale).Outcome);
        Assert.Equal(GenericCommandOutcome.DeviceChanged, session.TryReboot(stale).Outcome);
        Assert.Equal(GenericCommandOutcome.DeviceChanged, session.TryResetCenter(stale).Outcome);

        var stage = session.TryBeginDeferred(DeferredScenario.ForceEnabled, 0, stale);
        Assert.False(stage.Ok);
        Assert.Equal("generation", stage.Stage);

        Assert.Empty(channel.SentReports);
        Assert.Empty(channel.GenericCommands);

        Guid current = session.CurrentGeneration;
        Assert.Equal(SettingsWriteOutcome.AppliedVerified,
            session.TryWriteField(FieldId.PGain, 0, 30, expectedGeneration: current).Outcome);
        Assert.Single(channel.SentReports);
    }
}
