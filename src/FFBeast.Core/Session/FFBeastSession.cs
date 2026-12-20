using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Session;

public enum SessionConnectionState
{
    Disconnected,
    Connecting,
    Connected,
}

/// <summary>Fix6-fix2: a restart-causing command that was actually sent
/// (Save 0x02, Reboot 0x01, DFU 0x03). The disconnect it causes is expected
/// and must not count as an unexpected disconnect.</summary>
public enum ExpectedRestartKind
{
    Save,
    Reboot,
    Dfu,
}

public sealed class ExpectedDisconnectEventArgs(ExpectedRestartKind kind) : EventArgs
{
    public ExpectedRestartKind Kind { get; } = kind;
}

/// <summary>One telemetry sample together with the generation of the channel that
/// produced it. The generation belongs to the sample and must not be replaced by
/// the current generation later (e.g. after a reconnect).</summary>
public readonly record struct TelemetryPacket(DeviceState State, Guid Generation);

/// <summary>Session counters exposed to diagnostics (E8.4). Identifiers are never counted or stored here.</summary>
public sealed class SessionCounters
{
    private long _packetsReceived;
    private long _telemetryParseErrors;
    private long _disconnects;

    public long PacketsReceived => Interlocked.Read(ref _packetsReceived);
    public long TelemetryParseErrors => Interlocked.Read(ref _telemetryParseErrors);
    public long Disconnects => Interlocked.Read(ref _disconnects);

    internal void IncrementPackets() => Interlocked.Increment(ref _packetsReceived);
    internal void IncrementParseErrors() => Interlocked.Increment(ref _telemetryParseErrors);
    internal void IncrementDisconnects() => Interlocked.Increment(ref _disconnects);
}

/// <summary>
/// Device session for the UI (E8.2 read path; E8.6 protected write path):
/// strict single-candidate connect, full settings snapshot capture, telemetry
/// forwarding and auto-reconnect. Writes go only through <see cref="TryWriteField"/>
/// / <see cref="TryApplyPreset"/> / <see cref="TrySavePending"/> (product writer + generalized Save session,
/// proof-gated by FirmwareCompatibility) — never ad-hoc reports. The generic
/// DFU exception is <see cref="TrySwitchToDfu"/> (owner-confirmed by the UI).
/// Blocking HID calls must be made off the UI thread by the caller (M-7):
/// <see cref="Connect"/> is synchronous/blocking; <see cref="RunReconnectLoopAsync"/> performs it on a background task.
/// </summary>
public sealed class FFBeastSession : IDisposable
{
    private readonly IFFBeastTransport _transport;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _loopCts = new();
    private IFFBeastChannel? _channel;
    private SettingsSnapshot? _baselineSnapshot;

    // E6: last disconnected/cycled channel + its snapshot, retained so a
    // post-reconnect clear can prove the old channel physically released and
    // the fresh snapshot belongs to the same device. Cleared on a verdict.
    private IFFBeastChannel? _faultedChannel;
    private SettingsSnapshot? _faultedSnapshot;
    private Guid _faultedGeneration;

    // E12.3 (D6): no firmware-tuple whitelist. Product writes are admitted/
    // attempted by license+catalog+read-back rules on any tuple whose protocol
    // parses correctly at connect; the bench-proven tuple only upgrades the
    // verdict from attempt to admitted inside FirmwareCompatibility.
    private readonly Dictionary<(FieldId Field, int Index), long> _pendingAttempts = [];
    private bool _manualDisconnected;
    private bool _disposed;

    // Fix6-fix2/E21.2 D-16 expected-restart tracking: one restart command
    // (Save/Reboot/DFU) reserves the single expected-disconnect slot through
    // an owner token; a concurrent restart command is refused as Busy without
    // overwriting or clearing the active reservation. The slot is consumed by
    // that channel's disconnect, then watched until the controller returns or
    // the deadline expires (DFU has no return watch — it never reconnects on
    // its own).
    private enum RestartAcquisition
    {
        Acquired,
        Busy,
        Disconnected,
        DeviceChanged,
    }

    private sealed class ExpectedRestartReservation(
        ExpectedRestartKind kind, IFFBeastChannel channel, Guid generation, IDisposable lease)
    {
        public ExpectedRestartKind Kind { get; } = kind;
        public IFFBeastChannel Channel { get; } = channel;
        public Guid Generation { get; } = generation;
        public IDisposable Lease { get; } = lease;
    }

    private ExpectedRestartReservation? _expectedRestartReservation;
    private ExpectedRestartKind? _expectedDisconnectKind;
    private IFFBeastChannel? _expectedDisconnectChannel;
    private ExpectedRestartKind? _returnWatchKind;
    private DateTimeOffset? _returnDeadline;

    public FFBeastSession(IFFBeastTransport transport, TimeSpan? reconnectDelay = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        ReconnectDelay = reconnectDelay ?? TimeSpan.FromSeconds(2);
    }

    public TimeSpan ReconnectDelay { get; }

    public SessionConnectionState State { get; private set; } = SessionConnectionState.Disconnected;

    /// <summary>Latest full snapshot captured at connect; null while disconnected.</summary>
    public SettingsSnapshot? Snapshot { get; private set; }

    /// <summary>Baseline snapshot accepted at connect (dirty/save reference, E8.6 T2);
    /// null while disconnected. Reset on every successful (re)connect capture.</summary>
    public SettingsSnapshot? BaselineSnapshot
    {
        get { lock (_sync) return _baselineSnapshot; }
    }

    /// <summary>Connection generation of the currently open channel (RC-D), or
    /// Guid.Empty while disconnected. Callers capture it when an operation is
    /// prepared (button click, dialog open) and pass it back as the expected
    /// generation; a changed generation refuses execution without sending.</summary>
    public Guid CurrentGeneration
    {
        get { lock (_sync) return _channel?.SessionGeneration ?? Guid.Empty; }
    }

    /// <summary>True while a Light CalibrationSpeed attempt is waiting for Save
    /// (device value unchanged; Save still must be sent like in the original Setup).</summary>
    public bool HasPendingAttempts
    {
        get { lock (_sync) return _pendingAttempts.Count > 0; }
    }

    /// <summary>Copy of Light CalibrationSpeed attempt targets pending in this
    /// connection (for post-Save verification scope: attempts are parameters
    /// the user changed in this session whose device value must be unchanged
    /// after the Save reboot).</summary>
    public IReadOnlyDictionary<(FieldId Field, int Index), long> GetPendingAttemptValues()
    {
        lock (_sync) return new Dictionary<(FieldId, int), long>(_pendingAttempts);
    }

    /// <summary>Safe token describing the last connect outcome (no identifiers, no exception messages).</summary>
    public string? LastConnectError { get; private set; }

    public SessionCounters Counters { get; } = new();

    public event EventHandler? StateChanged;
    public event EventHandler<DeviceState>? TelemetryReceived;

    /// <summary>Telemetry sample with the generation of the producing channel.
    /// Prefer this over <see cref="TelemetryReceived"/> when the sample's connection
    /// generation must be preserved (wheel-centering admission/hold).</summary>
    public event EventHandler<TelemetryPacket>? TelemetryReceivedWithGeneration;

    /// <summary>Raised when a disconnect bound to an actually-sent restart
    /// command (Save/Reboot/DFU) occurs; such disconnects do not increment
    /// <see cref="SessionCounters.Disconnects"/>.</summary>
    public event EventHandler<ExpectedDisconnectEventArgs>? ExpectedDisconnect;

    /// <summary>Raised once when the controller does not return within
    /// <see cref="ExpectedReturnTimeout"/> after an expected Save/Reboot
    /// disconnect; the disconnect counter is incremented at that point.</summary>
    public event EventHandler<ExpectedDisconnectEventArgs>? ExpectedReconnectTimeout;

    /// <summary>Return deadline after an expected Save/Reboot disconnect.</summary>
    internal TimeSpan ExpectedReturnTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Blocking connect: enumerates candidates, requires exactly one strict vendor match,
    /// opens it, captures a full snapshot. Returns false (state stays Disconnected) otherwise.
    /// Must be called off the UI thread.
    /// </summary>
    public bool Connect()
    {
        lock (_sync)
        {
            if (_disposed || State == SessionConnectionState.Connected)
            {
                return State == SessionConnectionState.Connected;
            }

            SetState(SessionConnectionState.Connecting);
            IFFBeastChannel? opened = null;
            try
            {
                IReadOnlyList<HidDeviceCandidate> candidates = _transport.EnumerateCandidates()
                    .Where(StrictVendorCandidate.Is)
                    .ToList();
                if (candidates.Count == 0)
                {
                    LastConnectError = "NoDevice";
                    SetState(SessionConnectionState.Disconnected);
                    return false;
                }

                if (candidates.Count > 1)
                {
                    LastConnectError = "AmbiguousDevice";
                    SetState(SessionConnectionState.Disconnected);
                    return false;
                }

                opened = _transport.OpenAsync(candidates[0]).GetAwaiter().GetResult();
                _channel = opened;
                opened.InputReceived += OnInputReceived;
                opened.Disconnected += OnChannelDisconnected;

                if (opened.HasTerminalDisconnect || !opened.IsConnected || opened.IsPoisoned)
                {
                    CleanupChannel(opened);
                    LastConnectError = "DisconnectedDuringOpen";
                    SetState(SessionConnectionState.Disconnected);
                    return false;
                }

                Snapshot = SettingsSnapshot.CaptureFromChannel(opened);
                _baselineSnapshot = Snapshot;
                _pendingAttempts.Clear();
                _pendingDeferred.Clear(); // fresh connection: snapshot is the truth, nothing is restored
                // E6: a stale fault context survives only while latched.
                if (!ProcessWriteLockout.IsLatched)
                {
                    _faultedChannel = null;
                    _faultedSnapshot = null;
                    _faultedGeneration = Guid.Empty;
                }
                ClearExpectedRestartLocked(); // controller returned in time
                LastConnectError = null;
                SetState(SessionConnectionState.Connected);
                return true;
            }
            catch (Exception ex)
            {
                if (opened is not null)
                {
                    CleanupChannel(opened);
                }

                LastConnectError = ex.GetType().Name;
                SetState(SessionConnectionState.Disconnected);
                return false;
            }
        }
    }

    /// <summary>Auto-connect/reconnect loop for the UI host (runs Connect on a background thread via Task.Run inside).</summary>
    public async Task RunReconnectLoopAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_loopCts.Token, cancellationToken);
        while (!linked.IsCancellationRequested)
        {
            bool manual;
            lock (_sync)
            {
                manual = _manualDisconnected || _disposed;
            }

            EvaluateExpectedReconnectDeadline();

            if (!manual && State != SessionConnectionState.Connected)
            {
                await Task.Run(Connect, linked.Token).ConfigureAwait(false);
            }

            try
            {
                await Task.Delay(ReconnectDelay, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Manual disconnect: suppresses auto-reconnect until <see cref="RestartAutoReconnect"/> or a new session.</summary>
    public void DisconnectManually()
    {
        lock (_sync)
        {
            _manualDisconnected = true;
            ClearExpectedRestartLocked();
            if (_channel is { } channel)
            {
                CleanupChannel(channel);
            }

            Snapshot = null;
            SetState(SessionConnectionState.Disconnected);
        }
    }

    public void RestartAutoReconnect()
    {
        lock (_sync)
        {
            _manualDisconnected = false;
        }
    }

    /// <summary>
    /// E6: begins the single reconnect cycle after a latched write error.
    /// Captures the current channel/snapshot as the fault context (when still
    /// connected), then cycles exactly through the existing manual-disconnect
    /// and auto-reconnect mechanisms — the reconnect loop remains responsible
    /// for re-opening and capturing actual settings, including while the
    /// controller is temporarily unavailable. Blocking (channel cleanup wait);
    /// must be called off the UI thread.
    /// </summary>
    public void BeginLockoutReconnect()
    {
        lock (_sync)
        {
            // E6/M1: the fault baseline is captured once per latch episode
            // (disconnect handler or here, whichever comes first) and never
            // overwritten — a reconnect that raced ahead of this deferred
            // Begin must not redefine the device the clear verifies against.
            if (_faultedChannel is null && _channel is not null && Snapshot is not null)
            {
                _faultedChannel = _channel;
                _faultedSnapshot = Snapshot;
                _faultedGeneration = _channel.SessionGeneration;
            }
        }

        DisconnectManually();
        RestartAutoReconnect();
    }

    /// <summary>
    /// E6: after the auto-reconnect loop captured a fresh snapshot, verifies
    /// the preconditions for clearing the process write lockout: old channel
    /// physically released (bounded wait, existing 5s default), fresh
    /// generation, and identity + compatibility equal to the fault snapshot.
    /// On success the lockout is cleared and the fault context dropped; on
    /// failure the lockout stays latched. <paramref name="failureToken"/> is a
    /// safe diagnostics token (never identifiers). Blocking; off UI thread.
    /// </summary>
    public bool TryClearLockoutAfterReconnect(out string failureToken, TimeSpan? closeBound = null)
    {
        failureToken = "";
        IFFBeastChannel? faultChannel;
        SettingsSnapshot? faultSnapshot;
        Guid faultGeneration;
        SettingsSnapshot? fresh;
        Guid freshGeneration;
        lock (_sync)
        {
            faultChannel = _faultedChannel;
            faultSnapshot = _faultedSnapshot;
            faultGeneration = _faultedGeneration;
            fresh = Snapshot;
            freshGeneration = _channel?.SessionGeneration ?? Guid.Empty;
            if (State != SessionConnectionState.Connected || _channel is null || fresh is null)
            {
                failureToken = "NotConnected";
                return false;
            }
        }

        string localFailure = "";
        bool Fail(string token, bool clearContext = true)
        {
            localFailure = token;
            if (clearContext)
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_faultedChannel, faultChannel))
                    {
                        _faultedChannel = null;
                        _faultedSnapshot = null;
                        _faultedGeneration = Guid.Empty;
                    }
                }
            }

            return false;
        }

        if (faultChannel is null || faultSnapshot is null)
        {
            Fail("NoFaultChannel");
            failureToken = localFailure;
            return false;
        }

        if (faultSnapshot.DeviceSerialFingerprint is not { Length: > 0 }
            || faultSnapshot.DeviceIdFingerprint is not { Length: > 0 })
        {
            Fail("IdentityMismatch");
            failureToken = localFailure;
            return false;
        }

        TimeSpan bound = closeBound is { } requested && requested > TimeSpan.Zero
            ? requested
            : TimeSpan.FromSeconds(5);
        bool confirmed;
        try
        {
            confirmed = faultChannel.WaitForPhysicalCloseAsync(bound).GetAwaiter().GetResult()
                && !faultChannel.PhysicalReleaseFailed;
        }
        catch
        {
            confirmed = false;
            ProcessWriteLockout.Latch(faultChannel.PhysicalReleaseFailed
                ? WriteLockoutReason.PhysicalReleaseFailed
                : WriteLockoutReason.PhysicalReleaseUnconfirmed);
        }

        if (!confirmed)
        {
            Fail(faultChannel.PhysicalReleaseFailed ? "PhysicalReleaseFailed" : "UnconfirmedClose");
            failureToken = localFailure;
            return false;
        }

        if (freshGeneration == Guid.Empty || freshGeneration == faultGeneration)
        {
            Fail("SameGeneration");
            failureToken = localFailure;
            return false;
        }

        if (!string.Equals(fresh!.DeviceSerialFingerprint, faultSnapshot.DeviceSerialFingerprint, StringComparison.Ordinal)
            || !string.Equals(fresh.DeviceIdFingerprint, faultSnapshot.DeviceIdFingerprint, StringComparison.Ordinal))
        {
            Fail("IdentityMismatch");
            failureToken = localFailure;
            return false;
        }

        if (!string.Equals(fresh.CompatibilityId, faultSnapshot.CompatibilityId, StringComparison.Ordinal))
        {
            Fail("CompatibilityMismatch");
            failureToken = localFailure;
            return false;
        }

        lock (_sync)
        {
            if (State != SessionConnectionState.Connected || _channel is null
                || _channel.SessionGeneration != freshGeneration
                || !ReferenceEquals(Snapshot, fresh))
            {
                Fail("GenerationChanged", clearContext: false);
                failureToken = localFailure;
                return false;
            }

            if (!ProcessWriteLockout.TryClearAfterVerifiedReconnect())
            {
                Fail("LockoutActive");
                failureToken = localFailure;
                return false;
            }

            _faultedChannel = null;
            _faultedSnapshot = null;
            _faultedGeneration = Guid.Empty;
            return true;
        }
    }

    /// <summary>
    /// The single mutating exception to this session's read-only contract:
    /// sends Switch-to-DFU (0x03) through the protected writer on the current
    /// channel. The caller (UI) is responsible for explicit owner confirmation
    /// before invoking this. On a sent outcome the channel is cleaned up and the
    /// session becomes Disconnected (the reconnect loop will reconnect after the
    /// owner power-cycles the device back to normal firmware).
    /// Blocking HID call — must be made off the UI thread.
    /// </summary>
    public GenericCommandResult TrySwitchToDfu(Guid expectedGeneration = default)
    {
        IFFBeastChannel channel;
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || _channel is null)
            {
                return new GenericCommandResult(GenericCommandOutcome.Disconnected, 0x03, "not connected");
            }
            if (expectedGeneration != Guid.Empty && _channel.SessionGeneration != expectedGeneration)
            {
                return new GenericCommandResult(GenericCommandOutcome.DeviceChanged, 0x03,
                    "connection generation changed since confirmation; DFU refused");
            }

            channel = _channel;
        }

        RestartAcquisition acquisition = TryAcquireRestartReservation(
            ExpectedRestartKind.Dfu, channel, expectedGeneration, out ExpectedRestartReservation? reservation);
        if (acquisition != RestartAcquisition.Acquired)
        {
            return acquisition switch
            {
                RestartAcquisition.Busy => new GenericCommandResult(GenericCommandOutcome.Busy, 0x03,
                    "another restart command is in progress; DFU rejected as Busy"),
                RestartAcquisition.DeviceChanged => new GenericCommandResult(GenericCommandOutcome.DeviceChanged, 0x03,
                    "connection generation changed; DFU refused"),
                _ => new GenericCommandResult(GenericCommandOutcome.Disconnected, 0x03, "not connected"),
            };
        }

        try
        {
            GenericCommandResult result = new SettingsWriter(channel, new FirmwareCompatibility())
                .SendGenericForCycle(0x03, () => TryArmExpectedRestart(reservation));

            if (result.Outcome == GenericCommandOutcome.Sent)
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_channel, channel) && channel.SessionGeneration == reservation!.Generation)
                    {
                        CleanupChannel(channel);
                        Snapshot = null;
                        // CleanupChannel unsubscribed the disconnect handler, so
                        // consume the expectation here (DFU expects no return).
                        if (ConsumeExpectedDisconnectLocked(channel) is { } kind)
                        {
                            ExpectedDisconnect?.Invoke(this, new ExpectedDisconnectEventArgs(kind));
                        }

                        SetState(SessionConnectionState.Disconnected);
                    }
                }
            }

            return result;
        }
        finally
        {
            // DFU has no return watch: once Sent/consumed (or failed) the
            // reservation and gate lease are released immediately.
            ReleaseExpectedRestart(reservation);
        }
    }

    /// <summary>E8.6 user write for one Immediate field (or the scoped Light
    /// CalibrationSpeed attempt): routes through the protected product writer
    /// (no trial admission). AfterSaveReboot fields are refused here — they use
    /// the deferred path, never the immediate writer. On AppliedVerified or
    /// NotAppliedByController the session snapshot is re-captured. Blocking HID
    /// call — must be made off the UI thread.</summary>
    public SettingsWriteResult TryWriteField(FieldId field, int index, long value, ISettingsConfirmation? confirmation = null, Guid expectedGeneration = default)
    {
        IFFBeastChannel channel;
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || _channel is null || Snapshot is null)
            {
                return new SettingsWriteResult(SettingsWriteOutcome.Disconnected, field, index, null, value, null, "not connected");
            }
            if (expectedGeneration != Guid.Empty && _channel.SessionGeneration != expectedGeneration)
            {
                return new SettingsWriteResult(SettingsWriteOutcome.DeviceChanged, field, index, null, value, null,
                    "connection generation changed; prepared write refused");
            }
            channel = _channel;
        }

        // E21.2: serialize the whole write cycle (snapshot read -> writer
        // send/read-back -> attempt bookkeeping -> recapture) under the common
        // channel gate, matching deferred/Save operations.
        using IDisposable? lease = ChannelOperationGate.For(channel).TryAcquireLease();
        if (lease is null)
        {
            return new SettingsWriteResult(SettingsWriteOutcome.Busy, field, index, null, value, null,
                "another settings operation is in progress; concurrent operation rejected");
        }

        SettingsSnapshot current;
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || !ReferenceEquals(_channel, channel) || Snapshot is null)
            {
                return new SettingsWriteResult(SettingsWriteOutcome.Disconnected, field, index, null, value, null, "not connected");
            }
            if (expectedGeneration != Guid.Empty && channel.SessionGeneration != expectedGeneration)
            {
                return new SettingsWriteResult(SettingsWriteOutcome.DeviceChanged, field, index, null, value, null,
                    "connection generation changed; prepared write refused");
            }
            current = Snapshot;
        }

        var compatibility = new FirmwareCompatibility();
        FieldApplyMode mode = compatibility.GetApplyMode(field, current.Firmware, current.IsRegistered);
        if (mode is not (FieldApplyMode.Immediate or FieldApplyMode.UnprovenAttempt))
        {
            return new SettingsWriteResult(SettingsWriteOutcome.Denied, field, index,
                current.GetValue(field, index), value, null,
                $"field apply mode {mode} is not writable through the immediate path");
        }

        var writer = new SettingsWriter(channel, compatibility, trial: null, confirmation);
        SettingsWriteResult result = writer.WriteForCycle(current, field, index, value, isRestore: false);
        RecordWriteResults(channel, [result]);
        if (result.Outcome is SettingsWriteOutcome.AppliedVerified or SettingsWriteOutcome.NotAppliedByController)
        {
            TryRecaptureSnapshot(channel);
        }
        return result;
    }

    /// <summary>E9 preset preflight against the current confirmed snapshot (no HID
    /// access beyond the already-captured snapshot). Null while disconnected.
    /// Pure evaluation for display; <see cref="TryApplyPreset"/> always re-evaluates
    /// under its own lock/generation binding before sending anything.</summary>
    public PresetPreflightResult? EvaluatePreset(DevicePreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        SettingsSnapshot current;
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || _channel is null || Snapshot is null)
            {
                return null;
            }

            current = Snapshot;
        }

        return PresetPreflight.Evaluate(current, preset, new FirmwareCompatibility());
    }

    /// <summary>E9: captures a preset from the current confirmed snapshot (fields
    /// available on this license/tuple — PRO normally all 13, Light its 5 admitted
    /// fields). False while disconnected, when nothing is capturable, or when an
    /// available field's current value is unknown/catalog-invalid (then
    /// <paramref name="problemField"/> identifies it and no preset is produced).</summary>
    public bool TryCapturePreset(string name, Guid id, out DevicePreset? preset, out FieldId? problemField)
    {
        preset = null;
        problemField = null;
        SettingsSnapshot current;
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || _channel is null || Snapshot is null)
            {
                return false;
            }

            current = Snapshot;
        }

        return PresetCapture.TryCapture(current, new FirmwareCompatibility(), name, id, out preset, out problemField);
    }

    /// <summary>E9 preset application: re-runs the full preflight against the current
    /// confirmed snapshot (generation-bound like <see cref="TryWriteField"/>), then
    /// writes only the present, license-available, differing fields through the
    /// existing grouped writer (<see cref="SettingsWriter.ExecuteGroup"/>): one gate
    /// lease, per-field fresh capture/policy/stale/read-back guards, stop at the
    /// first non-verified write, no retry, no automatic rollback, never Save.
    /// License-unavailable present fields are skipped (reported in the preflight),
    /// MotionRange is clamped to the license ceiling for the write only. Blocking
    /// HID call — must be made off the UI thread.</summary>
    /// <param name="includePowerLimit">E4: false applies the preset without its
    /// PowerLimit (user explicitly kept the current value before any write; the
    /// stored preset is never mutated). Defaults to true (previous behavior).</param>
    public PresetApplyResult TryApplyPreset(DevicePreset preset, Guid expectedGeneration = default, bool includePowerLimit = true)
    {
        ArgumentNullException.ThrowIfNull(preset);
        IFFBeastChannel channel;
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || _channel is null || Snapshot is null)
            {
                return new PresetApplyResult(PresetApplyOutcome.Disconnected, null, [], "not connected");
            }
            if (expectedGeneration != Guid.Empty && _channel.SessionGeneration != expectedGeneration)
            {
                return new PresetApplyResult(PresetApplyOutcome.DeviceChanged, null, [],
                    "connection generation changed; prepared preset application refused");
            }
            channel = _channel;
        }

        // E21.2: serialize preflight + grouped write + recapture under the
        // common channel gate so the snapshot and result bookkeeping are exact.
        using IDisposable? lease = ChannelOperationGate.For(channel).TryAcquireLease();
        if (lease is null)
        {
            var busy = new SettingsWriteResult(SettingsWriteOutcome.Busy, default, 0, null, null, null,
                "another settings operation is in progress; group rejected as Busy");
            return new PresetApplyResult(PresetApplyOutcome.Failed, null, [busy], $"Busy: {busy.Detail}");
        }

        SettingsSnapshot current;
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || !ReferenceEquals(_channel, channel) || Snapshot is null)
            {
                return new PresetApplyResult(PresetApplyOutcome.Disconnected, null, [], "not connected");
            }
            if (expectedGeneration != Guid.Empty && channel.SessionGeneration != expectedGeneration)
            {
                return new PresetApplyResult(PresetApplyOutcome.DeviceChanged, null, [],
                    "connection generation changed; prepared preset application refused");
            }
            current = Snapshot;
        }

        var compatibility = new FirmwareCompatibility();
        PresetPreflightResult preflight = PresetPreflight.Evaluate(current, preset, compatibility, includePowerLimit);
        if (!preflight.CanApply)
        {
            return new PresetApplyResult(PresetApplyOutcome.PreflightDenied, preflight, [],
                "preflight blocked: an applicable preset change is not admissible");
        }
        if (preflight.WriteOperations.Count == 0)
        {
            return new PresetApplyResult(PresetApplyOutcome.NoChanges, preflight, [], "no applicable changes");
        }

        var writer = new SettingsWriter(channel, compatibility);
        GroupWriteResult group = writer.ExecuteGroupForCycle(current, preflight.WriteOperations);

        RecordWriteResults(channel, group.Results);

        if (group.Results.Any(r => r.Outcome is SettingsWriteOutcome.AppliedVerified or SettingsWriteOutcome.NotAppliedByController))
        {
            TryRecaptureSnapshot(channel);
        }

        if (group.Completed)
        {
            return new PresetApplyResult(PresetApplyOutcome.Applied, preflight, group.Results, "applied");
        }

        SettingsWriteResult? failed = group.Results.FirstOrDefault(r => r.Outcome != SettingsWriteOutcome.AppliedVerified);
        string detail = failed is null ? "failed" : $"{failed.Outcome}: {failed.Detail}";
        PresetApplyOutcome outcome = group.Results.Any(r => r.Outcome == SettingsWriteOutcome.AppliedVerified)
            ? PresetApplyOutcome.PartiallyApplied
            : PresetApplyOutcome.Failed;
        return new PresetApplyResult(outcome, preflight, group.Results, detail);
    }

    // E9 U5: pending-attempt bookkeeping shared by the single-field and
    // preset-group write paths. Semantics preserved verbatim from both
    // former inline sites: only on the same channel generation;
    // NotAppliedByController records the attempted target, AppliedVerified
    // clears it. The writer's Result factory always sets TargetValue to the
    // requested target, so result.TargetValue is the former single-site
    // `value` at that call site.
    private void RecordWriteResults(IFFBeastChannel channel, IReadOnlyList<SettingsWriteResult> results)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_channel, channel))
            {
                foreach (SettingsWriteResult result in results)
                {
                    if (result.Outcome == SettingsWriteOutcome.NotAppliedByController && result.TargetValue is { } target)
                    {
                        _pendingAttempts[(result.Field, result.Index)] = target;
                    }
                    else if (result.Outcome == SettingsWriteOutcome.AppliedVerified)
                    {
                        _pendingAttempts.Remove((result.Field, result.Index));
                    }
                }
            }
        }
    }

    // E9 U5: post-write snapshot re-capture shared by both write paths. The
    // writer already verified the post-write state; a failed re-capture
    // leaves the previous snapshot for the next reconnect to refresh.
    private void TryRecaptureSnapshot(IFFBeastChannel channel)
    {
        try
        {
            SettingsSnapshot fresh = SettingsSnapshot.CaptureFromChannel(channel);
            lock (_sync)
            {
                if (ReferenceEquals(_channel, channel))
                {
                    Snapshot = fresh;
                }
            }
        }
        catch
        {
        }
    }

    /// <summary>E8.6 Save of pending Immediate-field edits: sends exactly one Save
    /// (0x02) after verifying the live device equals the connection baseline plus
    /// exactly the pending set. The controller reboot from Save disconnects the
    /// channel; the reconnect loop then captures the new baseline. Blocking HID
    /// call — must be made off the UI thread.</summary>
    /// <summary>E8.6 Save of all pending edits in this connection (single entry):
    /// staged deferred operations go through the one combined deferred Save
    /// together with immediate edits and CalibrationSpeed attempts accumulated
    /// since the connection baseline; with nothing staged, exactly one ordinary
    /// Save is sent after verifying the live device equals the baseline plus
    /// exactly the pending set — or, with no session changes at all, after
    /// verifying the live device still equals the full baseline (Setup parity:
    /// device RAM may hold changes from previous sessions). The controller reboot from Save disconnects the
    /// channel; the reconnect loop captures the new baseline — the snapshot is
    /// the truth and nothing is restored, replayed or persisted locally.
    /// Blocking HID call — must be made off the UI thread.</summary>
    public SaveResult TrySavePending(Guid expectedGeneration = default)
    {
        IFFBeastChannel channel;
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || _channel is null
                || Snapshot is null || _baselineSnapshot is null)
            {
                return new SaveResult(SaveOutcome.Disconnected, null, null, "not connected");
            }
            if (expectedGeneration != Guid.Empty && _channel.SessionGeneration != expectedGeneration)
            {
                return new SaveResult(SaveOutcome.Denied, null, null, "connection generation changed; Save refused");
            }
            if (_expectedRestartReservation is not null || _returnWatchKind is not null)
            {
                return new SaveResult(SaveOutcome.Busy, null, null,
                    "another restart command is in progress; Save rejected as Busy");
            }
            channel = _channel;
        }

        // E21.2 D-06/D-16: hold the shared channel gate from BEFORE reading the
        // baseline/snapshot/pending state through Save verification/completion
        // and pending cleanup. After SaveSent the reservation keeps this lease
        // until disconnect/timeout/reconnect so no later modifying operation can
        // run against a controller that is already restarting.
        IDisposable? lease = ChannelOperationGate.For(channel).TryAcquireLease();
        if (lease is null)
        {
            return new SaveResult(SaveOutcome.Busy, null, null,
                "another settings operation is in progress; Save rejected as Busy");
        }

        bool leaseTransferred = false;
        try
        {
            ExpectedRestartReservation activeReservation;
            SettingsSnapshot baseline;
            SettingsSnapshot current;
            List<DeferredOpState> ops;
            List<KeyValuePair<(FieldId Field, int Index), long>> attempts;
            lock (_sync)
            {
                if (_disposed || State != SessionConnectionState.Connected || !ReferenceEquals(_channel, channel)
                    || Snapshot is null || _baselineSnapshot is null)
                {
                    return new SaveResult(SaveOutcome.Disconnected, null, null, "not connected");
                }
                if (expectedGeneration != Guid.Empty && channel.SessionGeneration != expectedGeneration)
                {
                    return new SaveResult(SaveOutcome.Denied, null, null, "connection generation changed; Save refused");
                }
                if (_expectedRestartReservation is not null || _returnWatchKind is not null)
                {
                    return new SaveResult(SaveOutcome.Busy, null, null,
                        "another restart command is in progress; Save rejected as Busy");
                }
                baseline = _baselineSnapshot;
                current = Snapshot;
                // E12.3 (D6/R7): Save is allowed on any firmware tuple with a correct
                // protocol; identity/compatibility/verify-set checks below still gate it.
                ops = [.. _pendingDeferred.Where(o => !o.CancelPending)];
                attempts = [.. _pendingAttempts];
                activeReservation = new ExpectedRestartReservation(
                    ExpectedRestartKind.Save, channel, channel.SessionGeneration, lease);
                _expectedRestartReservation = activeReservation;
                leaseTransferred = true;
            }

            bool keepReservation = false;
            try
            {
                if (ops.Count > 0)
                {
                    SaveResult deferredSave = SaveDeferredCore(
                        channel, baseline, current, ops, attempts, activeReservation);
                    keepReservation = deferredSave.Outcome == SaveOutcome.SaveSent;
                    return deferredSave;
                }

                IReadOnlyList<SettingsDiffEntry> diff = SettingsDiffer.Diff(baseline, current);
                if (diff.Count == 0 && attempts.Count == 0)
                {
                    // No-change Save (original-Setup parity, owner decision 2026-12-12):
                    // the device RAM may hold changes from previous sessions that this
                    // session cannot see, so Save is sent even with an empty session
                    // diff. The expected set is the full baseline value set, so the save
                    // core still verifies identity/compatibility/no-foreign-diff under
                    // the gate before sending exactly one Save; post-reboot actuals
                    // become the truth.
                    var unchangedExpected = baseline.Values
                        .Where(v => v.Value is not null)
                        .Select(v => new ExpectedPersistedValue(v.Field, v.Index, v.Value!.Value))
                        .ToList();
                    SaveResult unchangedSave = new SettingsSaveSession(channel)
                        .SendSaveAfterVerifySetForCycle(
                            baseline, unchangedExpected, () => TryArmExpectedRestart(activeReservation));
                    if (unchangedSave.Outcome == SaveOutcome.SaveSent)
                    {
                        keepReservation = true;
                        lock (_sync)
                        {
                            if (ReferenceEquals(_channel, channel)
                                && channel.SessionGeneration == activeReservation.Generation)
                            {
                                _pendingAttempts.Clear();
                            }
                        }
                    }
                    return unchangedSave;
                }

                var expected = new List<ExpectedPersistedValue>(diff.Count + attempts.Count);
                var covered = new HashSet<(FieldId, int)>();
                foreach (SettingsDiffEntry entry in diff)
                {
                    if (entry.TargetValue is not long target)
                    {
                        return new SaveResult(SaveOutcome.Denied, null, null, "pending entry has no current value");
                    }
                    expected.Add(new ExpectedPersistedValue(entry.Field, entry.Index, target));
                    covered.Add((entry.Field, entry.Index));
                }

                // Light CalibrationSpeed attempt-only Save (mirrors original Setup: Save is
                // sent even though the device value never changed): include the attempt with
                // its current device value so the visible-set verification passes unchanged.
                foreach ((FieldId field, int index) in attempts.Select(a => a.Key))
                {
                    if (covered.Contains((field, index)))
                    {
                        continue;
                    }
                    if (current.GetValue(field, index) is not long deviceValue)
                    {
                        return new SaveResult(SaveOutcome.Denied, null, null, "attempted field has no current value");
                    }
                    expected.Add(new ExpectedPersistedValue(field, index, deviceValue));
                }

                SaveResult save = new SettingsSaveSession(channel)
                    .SendSaveAfterVerifySetForCycle(
                        baseline, expected, () => TryArmExpectedRestart(activeReservation));
                if (save.Outcome == SaveOutcome.SaveSent)
                {
                    keepReservation = true;
                    lock (_sync)
                    {
                        if (ReferenceEquals(_channel, channel)
                            && channel.SessionGeneration == activeReservation.Generation)
                        {
                            _pendingAttempts.Clear();
                        }
                    }
                }
                return save;
            }
            finally
            {
                if (!keepReservation)
                {
                    ReleaseExpectedRestart(activeReservation);
                }
            }
        }
        finally
        {
            if (!leaseTransferred)
            {
                lease.Dispose();
            }
        }
    }

    /// <summary>Combined deferred Save for operations staged in this connection
    /// (receipts bound to this device/generation via the in-memory ops). On
    /// SaveSent the pending list is cleared; the disconnect/reconnect snapshot
    /// then becomes the new truth. On any other outcome pending ops stay.</summary>
    private SaveResult SaveDeferredCore(
        IFFBeastChannel channel,
        SettingsSnapshot baseline,
        SettingsSnapshot current,
        List<DeferredOpState> ops,
        List<KeyValuePair<(FieldId Field, int Index), long>> attempts,
        ExpectedRestartReservation reservation)
    {
        var extras = new List<ExpectedPersistedValue>();
        foreach (SettingsDiffEntry entry in SettingsDiffer.Diff(baseline, current))
        {
            bool isDeferredField = ops.Any(o => o.Field == (int)entry.Field && o.Index == entry.Index)
                || (entry.Field == FieldId.PinMode && entry.Index == 8
                    && ops.Any(o => o.Field == (int)FieldId.ResetCenterOnZ0));
            if (isDeferredField && entry.TargetValue is long deferredVisible
                && current.GetValue(entry.Field, entry.Index) == entry.TargetValue)
            {
                // Visible value of a deferred field: from-value (deferred class) is
                // not an extra; applied-class value is already the intent entry.
                continue;
            }
            if (entry.TargetValue is long target)
            {
                extras.Add(new ExpectedPersistedValue(entry.Field, entry.Index, target));
            }
        }
        foreach ((FieldId f, int i) in attempts.Select(a => a.Key))
        {
            if (extras.Any(e => e.Field == f && e.Index == i) || ops.Any(o => o.Field == (int)f && o.Index == i))
            {
                continue;
            }
            if (current.GetValue(f, i) is long deviceValue)
            {
                extras.Add(new ExpectedPersistedValue(f, i, deviceValue));
            }
        }

        string planHash = Guid.NewGuid().ToString("N");
        var receipts = new List<DeferredWriteReceipt>();
        var visible = new List<ExpectedPersistedValue>(extras);
        var intent = new List<ExpectedPersistedValue>(extras);
        foreach (DeferredOpState op in ops)
        {
            var scenario = Enum.TryParse<DeferredScenario>(op.Scenario, out DeferredScenario sc)
                ? sc
                : DeferredScenario.ForceEnabled;
            receipts.Add(new DeferredWriteReceipt(
                planHash, "apply", scenario, (FieldId)op.Field, op.Index, op.From, op.To,
                op.ReceiptClass, op.ReceiptClass == "applied" ? op.To : op.From,
                baseline.DeviceSerialFingerprint, baseline.DeviceIdFingerprint,
                baseline.Firmware,
                op.ReceiptGeneration));
            ExpectedPersistedValue intentEntry = DeferredExpected((FieldId)op.Field, op.Index, op.To);
            if (op.ReceiptClass == "applied" && !visible.Any(e => e.Field == intentEntry.Field && e.Index == intentEntry.Index))
            {
                visible.Add(intentEntry);
            }
            if (!intent.Any(e => e.Field == intentEntry.Field && e.Index == intentEntry.Index))
            {
                intent.Add(intentEntry);
            }
        }

        SaveResult save = new SettingsSaveSession(channel).SendSaveAfterVerifyDeferredMultiForCycle(
            baseline, visible, intent, receipts, () => TryArmExpectedRestart(reservation));
        if (save.Outcome == SaveOutcome.SaveSent)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_channel, channel)
                    && channel.SessionGeneration == reservation.Generation)
                {
                    _pendingDeferred.Clear();
                    _pendingAttempts.Clear();
                }
            }
        }
        return save;
    }

    // ---- E8.6 app-level deferred writes (ForceEnabled / ResetCenterOnZ0 / PinMode) ----
    // Simplified model (owner decision 2026-12-12): the controller is the only
    // source of truth. Deferred packets live in device RAM and in this session's
    // memory for the CURRENT connection only: several targets may be staged
    // together and ordinary immediate edits ride the same combined Save. Every
    // disconnect/reconnect/close discards the in-memory pending list; nothing is
    // restored, replayed or persisted locally (a leftover
    // e86-deferred-state.json from older builds is completely ignored).

    /// <summary>Result of one app-level deferred stage call.</summary>
    public sealed record DeferredUiResult(bool Ok, string Stage, string Detail);

    private sealed class DeferredOpState
    {
        public string Scenario { get; set; } = "";
        public int Field { get; set; }
        public int Index { get; set; }
        public long From { get; set; }
        public long To { get; set; }
        /// <summary>Last staged value intended for the device (equals To unless a cancel is in flight).</summary>
        public long StagedTo { get; set; }
        public bool CancelPending { get; set; }
        public bool IsRestoreDirection { get; set; }
        public string ReceiptClass { get; set; } = "deferred";
        public Guid ReceiptGeneration { get; set; }
    }

    private readonly List<DeferredOpState> _pendingDeferred = [];

    /// <summary>True while deferred operations are staged in this connection.</summary>
    public bool HasPendingDeferred
    {
        get { lock (_sync) return _pendingDeferred.Count > 0; }
    }

    /// <summary>Desired (staged) values of pending deferred operations, keyed by
    /// the snapshot field that displays them, for the UI's Desired layer.
    /// Staging itself never mutates the device-confirmed <see cref="Snapshot"/>
    /// (an immediate AppliedVerified outcome refreshes it via recapture):
    /// ResetCenterOnZ0 maps to its PinMode[8] proxy (7/0), ForceEnabled and PRO
    /// PinMode map to their own fields. A cancel-pending op displays its From
    /// value until the cancel packet completes and the op is removed.</summary>
    public IReadOnlyDictionary<(FieldId Field, int Index), long> GetDeferredDesiredValues()
    {
        lock (_sync)
        {
            var result = new Dictionary<(FieldId, int), long>();
            foreach (DeferredOpState op in _pendingDeferred)
            {
                long effective = op.CancelPending ? op.From : op.StagedTo;
                if ((FieldId)op.Field == FieldId.ResetCenterOnZ0)
                {
                    result[(FieldId.PinMode, 8)] = effective == 1 ? 7L : 0L;
                }
                else
                {
                    result[((FieldId)op.Field, op.Index)] = effective;
                }
            }
            return result;
        }
    }

    private static (FieldId Field, int Index, long From, long To) DeferredSpec(DeferredScenario scenario)
        => scenario switch
        {
            DeferredScenario.ForceEnabled => (FieldId.ForceEnabled, 0, 1, 0),
            DeferredScenario.ResetCenterOnZ0 => (FieldId.ResetCenterOnZ0, 0, 0, 1),
            DeferredScenario.PinMode => (FieldId.PinMode, 2, 0, 1),
            DeferredScenario.PinModeResetCenter => (FieldId.PinMode, 2, 0, 7),
            DeferredScenario.CalibrationSpeed => (FieldId.CalibrationSpeed, 0, 100, 50),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown deferred scenario."),
        };

    private static ExpectedPersistedValue DeferredExpected(FieldId field, int index, long value)
        => field == FieldId.ResetCenterOnZ0
            ? new ExpectedPersistedValue(FieldId.PinMode, 8, value == 1 ? 7 : 0)
            : new ExpectedPersistedValue(field, index, value);

    // Write gate per shipped-Setup matrix — single definition in
    // PinModePolicy (E9 U4); this check point is unchanged.
    private static bool IsAllowedPinModeSession(int index, long value)
        => PinModePolicy.IsAllowed(index, value);

    private static TrialAdmission DeferredTrialAdmission(
        FirmwareVersion tuple, bool isRegistered, IEnumerable<DeferredOpState> ops)
    {
        var transitions = new List<AuthorizedWriteTransition>();
        foreach (DeferredOpState op in ops)
        {
            var field = (FieldId)op.Field;
            transitions.Add(new AuthorizedWriteTransition(field, op.Index, op.From, op.To, false));
            transitions.Add(new AuthorizedWriteTransition(field, op.Index, op.From, op.To, true));
            transitions.Add(new AuthorizedWriteTransition(field, op.Index, op.To, op.From, true));
            transitions.Add(new AuthorizedWriteTransition(field, op.Index, op.From, op.From, true));
        }
        return new TrialAdmission("E8.6-APP", tuple, isRegistered, transitions.Distinct().ToList());
    }

    private SettingsWriteResult SendDeferredPacket(
        IFFBeastChannel channel, SettingsSnapshot current, DeferredOpState op, bool cancel)
    {
        var field = (FieldId)op.Field;
        long target = cancel ? op.From : op.To;
        // Generation binding: an op staged under another connection can never be
        // sent (pending ops are cleared on disconnect; this is defense in depth
        // for same-object generation bumps).
        if (op.ReceiptGeneration != Guid.Empty && op.ReceiptGeneration != channel.SessionGeneration)
        {
            return new SettingsWriteResult(SettingsWriteOutcome.Denied, field, op.Index,
                current.GetValue(field, op.Index), target, null,
                "deferred write refused: operation belongs to a previous connection; nothing sent");
        }

        // E21.2 D-06: the caller (StageDeferredOp) holds the shared
        // ChannelOperationGate lease across registration, this send,
        // classification and recapture; no second gate acquisition here.
        var writer = new SettingsWriter(
            channel, new FirmwareCompatibility(),
            DeferredTrialAdmission(current.Firmware, current.IsRegistered, [op]));
        return cancel
            ? writer.WriteDeferredForCycle(current, field, op.Index, op.From, isRestore: true, expectedDeferredReadback: op.StagedTo)
            : writer.WriteDeferredForCycle(current, field, op.Index, op.To, isRestore: op.IsRestoreDirection, expectedDeferredReadback: op.From);
    }

    /// <summary>Stage (or re-target/cancel) one deferred field value. Ordinary
    /// immediate edits remain available throughout and ride the combined Save.
    /// Blocking HID call — off the UI thread.</summary>
    public DeferredUiResult TryBeginDeferred(DeferredScenario scenario, long desiredTo, Guid expectedGeneration = default)
    {
        (FieldId field, int index, _, _) = DeferredSpec(scenario);
        bool restoreDirection = scenario switch
        {
            DeferredScenario.ForceEnabled => desiredTo == 1,
            DeferredScenario.ResetCenterOnZ0 => desiredTo == 0,
            _ => false,
        };
        return StageDeferredOp(field, index, desiredTo, scenario.ToString(), restoreDirection, expectedGeneration);
    }

    /// <summary>E8.6 generic PRO PinMode deferred begin/retarget/cancel
    /// (AfterSaveReboot): per-input Setup lists, PRO-only, multiple pins may be
    /// staged before the one combined Save. Blocking HID call.</summary>
    public DeferredUiResult TryBeginDeferredPinMode(int index, long toValue, Guid expectedGeneration = default)
    {
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || _channel is null || Snapshot is null)
            {
                return new DeferredUiResult(false, "disconnected", "not connected");
            }
            if (Snapshot.IsRegistered != true)
            {
                return new DeferredUiResult(false, "license", "PinMode deferred writes are PRO-only in the app path");
            }
        }
        if (index is < 0 or > 9 || !IsAllowedPinModeSession(index, toValue))
        {
            return new DeferredUiResult(false, "value", "PinMode value is not in the original Setup list for this input");
        }
        return StageDeferredOp(FieldId.PinMode, index, toValue, nameof(DeferredScenario.PinMode), isRestoreDirection: false, expectedGeneration);
    }

    private DeferredUiResult StageDeferredOp(
        FieldId field, int index, long desiredTo, string scenarioName, bool isRestoreDirection, Guid expectedGeneration)
    {
        IFFBeastChannel channel;
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || _channel is null || Snapshot is null)
            {
                return new DeferredUiResult(false, "disconnected", "not connected");
            }
            channel = _channel;

            // Generation binding: the operation was prepared under a specific
            // connection; a generation change (device swap/reconnect) refuses it
            // before anything is tracked or sent. Guid.Empty = legacy/unbound.
            if (expectedGeneration != Guid.Empty && channel.SessionGeneration != expectedGeneration)
            {
                return new DeferredUiResult(false, "generation", "connection generation changed; deferred staging refused");
            }
        }

        // E21.2 D-06: hold the shared channel-operation gate across the
        // registration/mutation, physical packet send, classification and
        // snapshot recapture. Save/Reboot/DFU/other writers use the same
        // non-reentrant gate: a concurrent Save either wins the gate before
        // any deferred registration (so the op is refused as Busy and never
        // tracked) or observes the held lease and returns Busy without
        // sending. Pending state is therefore only ever consumed after its
        // packet outcome is confirmed.
        using IDisposable? lease = ChannelOperationGate.For(channel).TryAcquireLease();
        if (lease is null)
        {
            return new DeferredUiResult(false, "busy",
                "another settings operation is in progress; deferred write rejected as Busy");
        }

        SettingsSnapshot current;
        DeferredOpState op;
        bool cancel = false;
        bool addedNewOp = false;
        DeferredOpState? rollbackPriorOp = null;
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || !ReferenceEquals(_channel, channel) || Snapshot is null)
            {
                return new DeferredUiResult(false, "disconnected", "channel changed during staging");
            }
            current = Snapshot;
            if (expectedGeneration != Guid.Empty && channel.SessionGeneration != expectedGeneration)
            {
                return new DeferredUiResult(false, "generation", "connection generation changed; deferred staging refused");
            }

            DeferredUiResult? recheck = EvaluateDeferredPrecheckLocked(field, index, desiredTo);
            if (recheck is not null)
            {
                return recheck;
            }

            // E12.3 (D6/R7): deferred staging is allowed on any firmware tuple
            // with a correct protocol; the packet still goes through the writer
            // guards and the outcome is only claimed after read-back/Save checks.

            long? focus = DeferredFocus(current, field, index);
            if (focus is null)
            {
                return new DeferredUiResult(false, "preview", $"{field}[{index}] value unavailable");
            }

            DeferredOpState? existing = _pendingDeferred.FirstOrDefault(o => o.Field == (int)field && o.Index == index);
            if (existing is not null)
            {
                rollbackPriorOp = new DeferredOpState
                {
                    Scenario = existing.Scenario,
                    Field = existing.Field,
                    Index = existing.Index,
                    From = existing.From,
                    To = existing.To,
                    StagedTo = existing.StagedTo,
                    CancelPending = existing.CancelPending,
                    IsRestoreDirection = existing.IsRestoreDirection,
                    ReceiptClass = existing.ReceiptClass,
                    ReceiptGeneration = existing.ReceiptGeneration,
                };
                if (desiredTo == existing.To && !existing.CancelPending)
                {
                    return new DeferredUiResult(true, "deferred-written-awaiting-save", "already staged");
                }
                if (desiredTo == existing.From)
                {
                    existing.CancelPending = true;
                    cancel = true;
                }
                else
                {
                    existing.To = desiredTo;
                    existing.StagedTo = desiredTo;
                    existing.CancelPending = false;
                    existing.IsRestoreDirection = isRestoreDirection;
                }
                op = existing;
            }
            else
            {
                op = new DeferredOpState
                {
                    Scenario = scenarioName,
                    Field = (int)field,
                    Index = index,
                    From = focus.Value,
                    To = desiredTo,
                    StagedTo = desiredTo,
                    IsRestoreDirection = isRestoreDirection,
                    ReceiptClass = "deferred",
                    ReceiptGeneration = channel.SessionGeneration,
                };
                _pendingDeferred.Add(op);
                addedNewOp = true;
            }

            op.ReceiptGeneration = channel.SessionGeneration;
            op.ReceiptClass = "deferred";
        }

        SettingsWriteResult result;
        try
        {
            result = SendDeferredPacket(channel, current, op, cancel);
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_channel, channel) && _pendingDeferred.Contains(op))
                {
                    RollbackStagedOp(op, addedNewOp, rollbackPriorOp);
                }
            }
            return new DeferredUiResult(false, "write", ex.GetType().Name);
        }

        DeferredUiResult uiResult;
        bool recaptureSnapshot = false;
        lock (_sync)
        {
            if (!ReferenceEquals(_channel, channel) || !_pendingDeferred.Contains(op))
            {
                return new DeferredUiResult(false, "disconnected", "channel changed during staging");
            }
            if (result.Outcome == SettingsWriteOutcome.Busy)
            {
                // Pre-send refusal by the common gate: restore the exact pre-call
                // in-memory registration; contention never wedges pending state.
                RollbackStagedOp(op, addedNewOp, rollbackPriorOp);
                uiResult = new DeferredUiResult(false, "busy", result.Detail);
            }
            else if (result.Outcome is SettingsWriteOutcome.DeferredNotApplied or SettingsWriteOutcome.AppliedVerified)
            {
                op.ReceiptClass = result.Outcome == SettingsWriteOutcome.AppliedVerified ? "applied" : "deferred";
                op.ReceiptGeneration = channel.SessionGeneration;
                recaptureSnapshot = result.Outcome == SettingsWriteOutcome.AppliedVerified;
                if (cancel)
                {
                    _pendingDeferred.Remove(op);
                    uiResult = new DeferredUiResult(true, "deferred-cancelled", result.Detail);
                }
                else
                {
                    op.StagedTo = op.To;
                    uiResult = new DeferredUiResult(true, "deferred-written-awaiting-save", result.Detail);
                }
            }
            else
            {
                // Genuine write failure: drop/restore the registration so nothing is
                // tracked as pending (the device may or may not hold a stage; the
                // residual RAM risk is documented, there is no local recovery state).
                RollbackStagedOp(op, addedNewOp, rollbackPriorOp);
                uiResult = new DeferredUiResult(false, "write", result.Detail);
            }
        }

        if (recaptureSnapshot)
        {
            // E21.2 D-07: an immediately-applied deferred write changes the
            // device truth; refresh the confirmed Snapshot under the same lease
            // so subsequent writes/presets/UI never work from the stale from-value.
            // BaselineSnapshot is intentionally left unchanged.
            TryRecaptureSnapshot(channel);
        }

        return uiResult;
    }

    private static long? DeferredFocus(SettingsSnapshot current, FieldId field, int index)
        => field == FieldId.ResetCenterOnZ0
            ? (current.GetValue(FieldId.PinMode, 8) == 7 ? 1L : 0L)
            : current.GetValue(field, index);

    /// <summary>Caller holds _sync. Pure read-only early outcomes shared by the
    /// pre-gate and under-gate checks.</summary>
    private DeferredUiResult? EvaluateDeferredPrecheckLocked(FieldId field, int index, long desiredTo)
    {
        SettingsSnapshot? current = Snapshot;
        if (current is null)
        {
            return new DeferredUiResult(false, "disconnected", "not connected");
        }

        long? focus = DeferredFocus(current, field, index);
        if (focus is null)
        {
            return new DeferredUiResult(false, "preview", $"{field}[{index}] value unavailable");
        }

        DeferredOpState? existing = _pendingDeferred.FirstOrDefault(o => o.Field == (int)field && o.Index == index);
        if (existing is null)
        {
            return desiredTo == focus.Value
                ? new DeferredUiResult(true, "noop", "already at requested value")
                : null;
        }

        if (desiredTo == existing.To && !existing.CancelPending)
        {
            return new DeferredUiResult(true, "deferred-written-awaiting-save", "already staged");
        }

        if (existing.ReceiptClass == "applied" && (desiredTo != existing.To || existing.CancelPending))
        {
            // E21.2 D-07: after an immediately-applied deferred write the
            // confirmed snapshot equals the applied target; retarget/cancel
            // against the old from-value cannot be staged safely without
            // risking a terminal read-back mismatch. Save or reconnect first.
            return new DeferredUiResult(false, "applied",
                "deferred value is already applied; save or reconnect before changing it again");
        }

        return null;
    }

    /// <summary>Restores pre-call in-memory registration after a refused/failed
    /// staging packet: removes a newly added op or restores prior field values
    /// of an existing one. Caller holds _sync.</summary>
    private void RollbackStagedOp(DeferredOpState op, bool addedNewOp, DeferredOpState? rollbackPriorOp)
    {
        if (addedNewOp)
        {
            _pendingDeferred.Remove(op);
        }
        else if (rollbackPriorOp is not null)
        {
            op.To = rollbackPriorOp.To;
            op.StagedTo = rollbackPriorOp.StagedTo;
            op.CancelPending = rollbackPriorOp.CancelPending;
            op.IsRestoreDirection = rollbackPriorOp.IsRestoreDirection;
            op.ReceiptClass = rollbackPriorOp.ReceiptClass;
            op.ReceiptGeneration = rollbackPriorOp.ReceiptGeneration;
        }
    }

    /// <summary>One combined Save for every staged deferred op plus immediate
    /// edits and CalibrationSpeed attempts accumulated since the connection
    /// baseline. Blocking HID call — off the UI thread.</summary>
    /// <summary>E8.6: Reset Center (0x04, RAM-only, no Save). Blocking — off UI thread.</summary>
    public GenericCommandResult TryResetCenter(Guid expectedGeneration = default)
    {
        IFFBeastChannel channel;
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || _channel is null)
            {
                return new GenericCommandResult(GenericCommandOutcome.Disconnected, 0x04, "not connected");
            }
            if (expectedGeneration != Guid.Empty && _channel.SessionGeneration != expectedGeneration)
            {
                return new GenericCommandResult(GenericCommandOutcome.DeviceChanged, 0x04,
                    "connection generation changed; Reset Center refused");
            }
            channel = _channel;
        }
        return new SettingsWriter(channel, new FirmwareCompatibility()).SendResetCenter();
    }

    /// <summary>E8.6: Reboot (0x01, no Save). On sent, the channel is cleaned up and
    /// the session disconnects; the reconnect loop captures the fresh baseline.
    /// Blocking HID call — off the UI thread.</summary>
    public GenericCommandResult TryReboot(Guid expectedGeneration = default)
    {
        IFFBeastChannel channel;
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || _channel is null)
            {
                return new GenericCommandResult(GenericCommandOutcome.Disconnected, 0x01, "not connected");
            }
            if (expectedGeneration != Guid.Empty && _channel.SessionGeneration != expectedGeneration)
            {
                return new GenericCommandResult(GenericCommandOutcome.DeviceChanged, 0x01,
                    "connection generation changed since confirmation; Reboot refused");
            }
            channel = _channel;
        }

        RestartAcquisition acquisition = TryAcquireRestartReservation(
            ExpectedRestartKind.Reboot, channel, expectedGeneration, out ExpectedRestartReservation? reservation);
        if (acquisition != RestartAcquisition.Acquired)
        {
            return acquisition switch
            {
                RestartAcquisition.Busy => new GenericCommandResult(GenericCommandOutcome.Busy, 0x01,
                    "another restart command is in progress; Reboot rejected as Busy"),
                RestartAcquisition.DeviceChanged => new GenericCommandResult(GenericCommandOutcome.DeviceChanged, 0x01,
                    "connection generation changed; Reboot refused"),
                _ => new GenericCommandResult(GenericCommandOutcome.Disconnected, 0x01, "not connected"),
            };
        }

        bool keepReservation = false;
        try
        {
            GenericCommandResult result = new SettingsWriter(channel, new FirmwareCompatibility())
                .SendGenericForCycle(0x01, () => TryArmExpectedRestart(reservation));
            keepReservation = result.Outcome == GenericCommandOutcome.Sent;
            if (result.Outcome == GenericCommandOutcome.Sent)
            {
                // Discard ALL unsaved changes (incl. every staged deferred op)
                // unconditionally — the channel may already be gone (disconnect
                // consumed during the send), and that must not skip the clear.
                // The reboot itself makes the device reload flash, so no staged
                // RAM value survives on the device either.
                lock (_sync)
                {
                    _pendingDeferred.Clear();

                    if (ReferenceEquals(_channel, channel) && channel.SessionGeneration == reservation!.Generation)
                    {
                        CleanupChannel(channel);
                        Snapshot = null;
                        if (ConsumeExpectedDisconnectLocked(channel) is { } kind)
                        {
                            ExpectedDisconnect?.Invoke(this, new ExpectedDisconnectEventArgs(kind));
                        }

                        SetState(SessionConnectionState.Disconnected);
                    }
                }
            }

            return result;
        }
        finally
        {
            // Not-Sent (incl. indeterminate Disconnected): pending in-memory
            // ops stay until the disconnect handling clears them; nothing is
            // restored or replayed on reconnect either way. Only our own
            // reservation is released.
            if (!keepReservation)
            {
                ReleaseExpectedRestart(reservation);
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _manualDisconnected = true;
            ClearExpectedRestartLocked();
            if (_channel is { } channel)
            {
                CleanupChannel(channel);
            }

            Snapshot = null;
            SetState(SessionConnectionState.Disconnected);
        }

        _loopCts.Cancel();
        _loopCts.Dispose();
    }

    private void CleanupChannel(IFFBeastChannel channel)
    {
        channel.InputReceived -= OnInputReceived;
        channel.Disconnected -= OnChannelDisconnected;
        if (ReferenceEquals(_channel, channel))
        {
            _channel = null;
            _baselineSnapshot = null;
            _pendingAttempts.Clear();
            _pendingDeferred.Clear();
        }

        try
        {
            channel.Dispose();
            bool released = channel.WaitForPhysicalCloseAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (!released || channel.PhysicalReleaseFailed)
            {
                // E21.2 D-14: unconfirmed/failed physical release latches the
                // process-wide write lockout; the channel contract owns the claim.
                ProcessWriteLockout.Latch(channel.PhysicalReleaseFailed
                    ? WriteLockoutReason.PhysicalReleaseFailed
                    : WriteLockoutReason.PhysicalReleaseUnconfirmed);
            }
        }
        catch
        {
            // Physical release state is owned by the channel contract; a failed
            // bounded wait or fault leaves the claim retained and latches lockout.
            ProcessWriteLockout.Latch(channel.PhysicalReleaseFailed
                ? WriteLockoutReason.PhysicalReleaseFailed
                : WriteLockoutReason.PhysicalReleaseUnconfirmed);
        }
    }

    private void OnInputReceived(object? sender, HidInputReportEventArgs e)
    {
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || !ReferenceEquals(sender, _channel))
            {
                return;
            }
        }

        DeviceState state;
        try
        {
            state = TelemetryParser.Parse(e.ApiBuffer);
        }
        catch (Exception)
        {
            Counters.IncrementParseErrors();
            return;
        }

        Counters.IncrementPackets();
        TelemetryReceived?.Invoke(this, state);
        TelemetryReceivedWithGeneration?.Invoke(this, new TelemetryPacket(state, e.Generation));
    }

    /// <summary>E21.2 D-16: acquires the shared channel-operation gate lease and
    /// reserves the single expected-restart slot for this exact channel and
    /// generation. A busy slot (another command pending or awaiting reconnect/
    /// timeout) or a busy channel gate refuses the new command without touching
    /// the active reservation. The expected-disconnect itself is armed only
    /// immediately before the physical send (see <see cref="TryArmExpectedRestart"/>),
    /// so a disconnect during pre-send capture/validation is not misclassified
    /// as an expected restart.</summary>
    private RestartAcquisition TryAcquireRestartReservation(
        ExpectedRestartKind kind,
        IFFBeastChannel channel,
        Guid expectedGeneration,
        out ExpectedRestartReservation? reservation)
    {
        reservation = null;
        Guid generation;
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || !ReferenceEquals(_channel, channel))
            {
                return RestartAcquisition.Disconnected;
            }
            generation = channel.SessionGeneration;
            if (expectedGeneration != Guid.Empty && generation != expectedGeneration)
            {
                return RestartAcquisition.DeviceChanged;
            }
            if (_expectedRestartReservation is not null || _returnWatchKind is not null)
            {
                return RestartAcquisition.Busy;
            }
        }

        IDisposable? lease = ChannelOperationGate.For(channel).TryAcquireLease();
        if (lease is null)
        {
            return RestartAcquisition.Busy;
        }

        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || !ReferenceEquals(_channel, channel))
            {
                lease.Dispose();
                return RestartAcquisition.Disconnected;
            }
            if (channel.SessionGeneration != generation)
            {
                lease.Dispose();
                return RestartAcquisition.DeviceChanged;
            }
            if (_expectedRestartReservation is not null || _returnWatchKind is not null)
            {
                lease.Dispose();
                return RestartAcquisition.Busy;
            }
            var token = new ExpectedRestartReservation(kind, channel, generation, lease);
            _expectedRestartReservation = token;
            reservation = token;
            return RestartAcquisition.Acquired;
        }
    }

    /// <summary>Arms the expected-disconnect/return watch immediately before the
    /// physical restart send, while the reservation still owns the gate lease.
    /// E1: the return watch is armed at send time so a command that never drops
    /// the connection still times out terminally; DFU has no return watch.</summary>
    private bool TryArmExpectedRestart(ExpectedRestartReservation? reservation)
    {
        if (reservation is null)
        {
            return false;
        }

        lock (_sync)
        {
            if (!ReferenceEquals(_expectedRestartReservation, reservation)
                || _disposed || State != SessionConnectionState.Connected
                || !ReferenceEquals(_channel, reservation.Channel)
                || reservation.Channel.SessionGeneration != reservation.Generation
                || reservation.Channel.HasTerminalDisconnect
                || !reservation.Channel.IsConnected)
            {
                return false;
            }

            _expectedDisconnectKind = reservation.Kind;
            _expectedDisconnectChannel = reservation.Channel;
            if (reservation.Kind != ExpectedRestartKind.Dfu)
            {
                _returnWatchKind = reservation.Kind;
                _returnDeadline = DateTimeOffset.UtcNow + ExpectedReturnTimeout;
            }
            else
            {
                _returnWatchKind = null;
                _returnDeadline = null;
            }
            return true;
        }
    }

    /// <summary>Releases only this command's own reservation; never clears a
    /// slot owned by another restart command. If the expected disconnect was
    /// already consumed during an indeterminate send (Save/Reboot return watch
    /// armed), the reservation and its E1 deadline are preserved until
    /// reconnect/timeout/manual close.</summary>
    private void ReleaseExpectedRestart(ExpectedRestartReservation? reservation)
    {
        if (reservation is null)
        {
            return;
        }

        lock (_sync)
        {
            if (!ReferenceEquals(_expectedRestartReservation, reservation))
            {
                return;
            }

            bool consumedAwaitingReturn = reservation.Kind != ExpectedRestartKind.Dfu
                && _expectedDisconnectKind is null
                && _returnWatchKind is not null;
            // Production channel latches terminal disconnect synchronously but
            // delivers Disconnected asynchronously: an armed command whose send
            // failed after the channel terminal latch must keep its slot until
            // that event consumes it (otherwise the real disconnect becomes
            // unexpected and the E1 deadline is lost).
            bool terminalDisconnectPending = _expectedDisconnectKind is { } kind
                && kind == reservation.Kind
                && reservation.Channel.HasTerminalDisconnect;
            if (consumedAwaitingReturn || terminalDisconnectPending)
            {
                return;
            }

            ClearExpectedRestartLocked();
        }
    }

    private ExpectedRestartKind? ConsumeExpectedDisconnectLocked(IFFBeastChannel channel)
    {
        if (_expectedRestartReservation is not { } reservation
            || !ReferenceEquals(reservation.Channel, channel)
            || channel.SessionGeneration != reservation.Generation
            || _expectedDisconnectKind is not { } kind
            || kind != reservation.Kind
            || !ReferenceEquals(_expectedDisconnectChannel, channel))
        {
            return null;
        }

        _expectedDisconnectKind = null;
        _expectedDisconnectChannel = null;
        if (kind != ExpectedRestartKind.Dfu)
        {
            _returnWatchKind = kind;
            _returnDeadline = DateTimeOffset.UtcNow + ExpectedReturnTimeout;
        }
        else
        {
            _returnWatchKind = null;
            _returnDeadline = null;
        }

        return kind;
    }

    private void ClearExpectedRestartLocked()
    {
        ExpectedRestartReservation? reservation = _expectedRestartReservation;
        _expectedRestartReservation = null;
        _expectedDisconnectKind = null;
        _expectedDisconnectChannel = null;
        _returnWatchKind = null;
        _returnDeadline = null;
        reservation?.Lease.Dispose();
    }

    /// <summary>Fix6-fix2: if an expected Save/Reboot restart has not returned
    /// within the deadline, count it as a disconnect and notify once. Called
    /// by the reconnect loop; internal for tests.</summary>
    internal void EvaluateExpectedReconnectDeadline()
    {
        ExpectedRestartKind? timedOut = null;
        lock (_sync)
        {
            // E1: no State condition — if the connection never dropped, the
            // session is still Connected on the old generation when the
            // deadline lapses, and that must time out too. A successful
            // reconnect clears the watch in Connect, so a Connected state
            // here means the expected restart never happened.
            if (_returnDeadline is { } deadline && _returnWatchKind is { } kind
                && DateTimeOffset.UtcNow >= deadline
                && !_manualDisconnected && !_disposed)
            {
                timedOut = kind;
                ClearExpectedRestartLocked();
            }
        }

        if (timedOut is { } timedOutKind)
        {
            Counters.IncrementDisconnects();
            ExpectedReconnectTimeout?.Invoke(this, new ExpectedDisconnectEventArgs(timedOutKind));
        }
    }

    private void OnChannelDisconnected(object? sender, EventArgs e)
    {
        bool raise = false;
        ExpectedRestartKind? expected = null;
        lock (_sync)
        {
            if (ReferenceEquals(sender, _channel) && State == SessionConnectionState.Connected)
            {
                raise = true;
                // E6/M1: retain the first disconnected channel + snapshot of
                // this latch episode (never overwritten afterwards) so a
                // verified clear after reconnect can prove physical release
                // and same-device identity (snapshot is cleared below).
                if (_faultedChannel is null)
                {
                    _faultedChannel = (IFFBeastChannel)sender!;
                    _faultedSnapshot = Snapshot;
                    _faultedGeneration = _faultedChannel.SessionGeneration;
                }
                Snapshot = null;
                _baselineSnapshot = null;
                _pendingAttempts.Clear();
                _pendingDeferred.Clear();
                _channel = null;
                expected = ConsumeExpectedDisconnectLocked((IFFBeastChannel)sender!);
            }
        }

        if (raise)
        {
            if (expected is { } kind)
            {
                // Bound to an actually-sent restart command: not an unexpected
                // disconnect (no counter increment); the return watch decides
                // later whether the restart failed to come back.
                ExpectedDisconnect?.Invoke(this, new ExpectedDisconnectEventArgs(kind));
            }
            else
            {
                Counters.IncrementDisconnects();
            }

            SetState(SessionConnectionState.Disconnected);
        }
    }

    private void SetState(SessionConnectionState state)
    {
        if (State == state)
        {
            return;
        }

        State = state;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

}
