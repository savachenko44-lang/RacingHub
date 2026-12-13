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

    /// <summary>Only the bench-proven tuple is an admitted firmware for product writes.</summary>
    private static readonly FirmwareVersion[] KnownTuples = [new(1, 26, 1, 1)];
    private readonly Dictionary<(FieldId Field, int Index), long> _pendingAttempts = [];
    private bool _manualDisconnected;
    private bool _disposed;

    // Fix6-fix2 expected-restart tracking: registered only on actually-sent
    // restart commands (never on button press), consumed by that channel's
    // disconnect, then watched until the controller returns or the deadline
    // expires (DFU has no return watch — it never reconnects on its own).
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
                    .Where(IsStrictVendorCandidate)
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

        RegisterExpectedDisconnect(ExpectedRestartKind.Dfu, channel);
        GenericCommandResult result = new SettingsWriter(channel, new FirmwareCompatibility(KnownTuples)).SendSwitchToDfu();
        if (result.Outcome != GenericCommandOutcome.Sent)
        {
            ClearExpectedDisconnect(channel);
        }

        if (result.Outcome == GenericCommandOutcome.Sent)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_channel, channel))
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

    /// <summary>E8.6 user write for one Immediate field (or the scoped Light
    /// CalibrationSpeed attempt): routes through the protected product writer
    /// (no trial admission). AfterSaveReboot fields are refused here — they use
    /// the deferred path, never the immediate writer. On AppliedVerified or
    /// NotAppliedByController the session snapshot is re-captured. Blocking HID
    /// call — must be made off the UI thread.</summary>
    public SettingsWriteResult TryWriteField(FieldId field, int index, long value, ISettingsConfirmation? confirmation = null, Guid expectedGeneration = default)
    {
        IFFBeastChannel channel;
        SettingsSnapshot current;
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
            current = Snapshot;
        }

        var compatibility = new FirmwareCompatibility(KnownTuples);
        FieldApplyMode mode = compatibility.GetApplyMode(field, current.Firmware, current.IsRegistered);
        if (mode is not (FieldApplyMode.Immediate or FieldApplyMode.UnprovenAttempt))
        {
            return new SettingsWriteResult(SettingsWriteOutcome.Denied, field, index,
                current.GetValue(field, index), value, null,
                $"field apply mode {mode} is not writable through the immediate path");
        }

        var writer = new SettingsWriter(channel, compatibility, trial: null, confirmation);
        SettingsWriteResult result = writer.WriteFieldAndVerify(current, field, index, value);
        lock (_sync)
        {
            if (ReferenceEquals(_channel, channel))
            {
                if (result.Outcome == SettingsWriteOutcome.NotAppliedByController)
                {
                    _pendingAttempts[(field, index)] = value;
                }
                else if (result.Outcome == SettingsWriteOutcome.AppliedVerified)
                {
                    _pendingAttempts.Remove((field, index));
                }
            }
        }
        if (result.Outcome is SettingsWriteOutcome.AppliedVerified or SettingsWriteOutcome.NotAppliedByController)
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
                // Writer already verified the post-write state; a failed re-capture
                // leaves the previous snapshot for the next reconnect to refresh.
            }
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

        return PresetPreflight.Evaluate(current, preset, new FirmwareCompatibility(KnownTuples));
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

        return PresetCapture.TryCapture(current, new FirmwareCompatibility(KnownTuples), name, id, out preset, out problemField);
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
    public PresetApplyResult TryApplyPreset(DevicePreset preset, Guid expectedGeneration = default)
    {
        ArgumentNullException.ThrowIfNull(preset);
        IFFBeastChannel channel;
        SettingsSnapshot current;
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
            current = Snapshot;
        }

        var compatibility = new FirmwareCompatibility(KnownTuples);
        PresetPreflightResult preflight = PresetPreflight.Evaluate(current, preset, compatibility);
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
        GroupWriteResult group = writer.ExecuteGroup(current, preflight.WriteOperations);

        lock (_sync)
        {
            if (ReferenceEquals(_channel, channel))
            {
                foreach (SettingsWriteResult result in group.Results)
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

        if (group.Results.Any(r => r.Outcome is SettingsWriteOutcome.AppliedVerified or SettingsWriteOutcome.NotAppliedByController))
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
                // Group results already carry the per-field verified outcomes; a
                // failed re-capture leaves the previous snapshot for reconnect.
            }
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
        SettingsSnapshot baseline;
        SettingsSnapshot current;
        List<DeferredOpState> ops;
        List<KeyValuePair<(FieldId Field, int Index), long>> attempts;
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
            channel = _channel;
            baseline = _baselineSnapshot;
            current = Snapshot;
            if (!KnownTuples.Contains(current.Firmware))
            {
                return new SaveResult(SaveOutcome.Denied, null, null,
                    $"firmware tuple {current.Firmware} is not supported for Save; nothing sent");
            }
            ops = [.. _pendingDeferred.Where(o => !o.CancelPending)];
            attempts = [.. _pendingAttempts];
        }

        if (ops.Count > 0)
        {
            return SaveDeferredCore(channel, baseline, current, ops, attempts);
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
            RegisterExpectedDisconnect(ExpectedRestartKind.Save, channel);
            SaveResult unchangedSave = new SettingsSaveSession(channel).SendSaveAfterVerifySet(baseline, unchangedExpected);
            if (unchangedSave.Outcome != SaveOutcome.SaveSent)
            {
                ClearExpectedDisconnect(channel);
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

        RegisterExpectedDisconnect(ExpectedRestartKind.Save, channel);
        SaveResult save = new SettingsSaveSession(channel).SendSaveAfterVerifySet(baseline, expected);
        if (save.Outcome == SaveOutcome.SaveSent)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_channel, channel))
                {
                    _pendingAttempts.Clear();
                }
            }
        }
        else
        {
            ClearExpectedDisconnect(channel);
        }
        return save;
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
        List<KeyValuePair<(FieldId Field, int Index), long>> attempts)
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

        RegisterExpectedDisconnect(ExpectedRestartKind.Save, channel);
        SaveResult save = new SettingsSaveSession(channel).SendSaveAfterVerifyDeferredMulti(baseline, visible, intent, receipts);
        if (save.Outcome == SaveOutcome.SaveSent)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_channel, channel))
                {
                    _pendingDeferred.Clear();
                    _pendingAttempts.Clear();
                }
            }
        }
        else
        {
            ClearExpectedDisconnect(channel);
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
    /// the snapshot field that displays them, for the UI's Desired layer. The
    /// device-confirmed <see cref="Snapshot"/> is never modified by staging:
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

    // Write gate per shipped-Setup matrix (owner-confirmed 2026-12-12):
    // Analog only on Pin 1-3; Braking PWM (8) stays blocked on every pin
    // pending the owner's unlock decision after safety research — the UI
    // still lists it for Pin 8, and selecting it is refused here with no
    // packet sent.
    private static bool IsAllowedPinModeSession(int index, long value)
        => index switch
        {
            >= 0 and <= 2 => value is 0 or 1 or 2 or 3 or 4 or 5 or 6 or 7 or 9 or 10,
            >= 3 and <= 7 => value is 0 or 1 or 3 or 4 or 5 or 6 or 7 or 9 or 10,
            _ => value is 0 or 3 or 4 or 5 or 6 or 7 or 9 or 10,
        };

    private bool DeferredOpFocusMatchesLocked(DeferredOpState op, long expected)
    {
        if (Snapshot is null)
        {
            return false;
        }
        long? focus = (FieldId)op.Field == FieldId.ResetCenterOnZ0
            ? (Snapshot.GetValue(FieldId.PinMode, 8) == 7 ? 1L : 0L)
            : Snapshot.GetValue((FieldId)op.Field, op.Index);
        return focus == expected;
    }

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

        // Common operation gate: the deferred packet serializes with every other
        // modifying operation on this channel, like all writer entry points.
        using IDisposable? lease = ChannelOperationGate.For(channel).TryAcquireLease();
        if (lease is null)
        {
            return new SettingsWriteResult(SettingsWriteOutcome.Busy, field, op.Index,
                current.GetValue(field, op.Index), target, null,
                "another settings operation is in progress; deferred write rejected as Busy");
        }

        var writer = new SettingsWriter(
            channel, new FirmwareCompatibility(KnownTuples),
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
        SettingsSnapshot current;
        DeferredOpState op;
        bool cancel = false;
        bool addedNewOp = false;
        DeferredOpState? rollbackPriorOp = null;
        lock (_sync)
        {
            if (_disposed || State != SessionConnectionState.Connected || _channel is null || Snapshot is null)
            {
                return new DeferredUiResult(false, "disconnected", "not connected");
            }
            channel = _channel;
            current = Snapshot;

            // Generation binding: the operation was prepared under a specific
            // connection; a generation change (device swap/reconnect) refuses it
            // before anything is tracked or sent. Guid.Empty = legacy/unbound.
            if (expectedGeneration != Guid.Empty && channel.SessionGeneration != expectedGeneration)
            {
                return new DeferredUiResult(false, "generation", "connection generation changed; deferred staging refused");
            }

            // Firmware binding: deferred semantics are proven only for the
            // admitted tuple(s); staging on any other firmware is refused up front.
            if (!KnownTuples.Contains(current.Firmware))
            {
                return new DeferredUiResult(false, "tuple", $"firmware tuple {current.Firmware} is not admitted for deferred writes");
            }

            long? focus = field == FieldId.ResetCenterOnZ0
                ? (current.GetValue(FieldId.PinMode, 8) == 7 ? 1L : 0L)
                : current.GetValue(field, index);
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
                if (desiredTo == focus.Value)
                {
                    return new DeferredUiResult(true, "noop", "already at requested value");
                }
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

        SettingsWriteResult result = SendDeferredPacket(channel, current, op, cancel);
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
                return new DeferredUiResult(false, "busy", result.Detail);
            }
            if (result.Outcome is SettingsWriteOutcome.DeferredNotApplied or SettingsWriteOutcome.AppliedVerified)
            {
                op.ReceiptClass = result.Outcome == SettingsWriteOutcome.AppliedVerified ? "applied" : "deferred";
                op.ReceiptGeneration = channel.SessionGeneration;
                if (cancel)
                {
                    _pendingDeferred.Remove(op);
                    return new DeferredUiResult(true, "deferred-cancelled", result.Detail);
                }
                op.StagedTo = op.To;
                return new DeferredUiResult(true, "deferred-written-awaiting-save", result.Detail);
            }

            // Genuine write failure: drop/restore the registration so nothing is
            // tracked as pending (the device may or may not hold a stage; the
            // residual RAM risk is documented, there is no local recovery state).
            RollbackStagedOp(op, addedNewOp, rollbackPriorOp);
            return new DeferredUiResult(false, "write", result.Detail);
        }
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
        return new SettingsWriter(channel, new FirmwareCompatibility(KnownTuples)).SendResetCenter();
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

        RegisterExpectedDisconnect(ExpectedRestartKind.Reboot, channel);
        GenericCommandResult result = new SettingsWriter(channel, new FirmwareCompatibility(KnownTuples)).SendReboot();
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

                if (ReferenceEquals(_channel, channel))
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
        else
        {
            // Not-Sent (incl. indeterminate Disconnected): pending in-memory
            // ops stay until the disconnect handling clears them; nothing is
            // restored or replayed on reconnect either way.
            ClearExpectedDisconnect(channel);
        }

        return result;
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
            channel.WaitForPhysicalCloseAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        catch
        {
            // Physical release state is owned by the channel contract; a failed
            // bounded wait leaves the claim latched there. Session stays disconnected.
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
    }

    private void ExpectDisconnectLocked(ExpectedRestartKind kind, IFFBeastChannel channel)
    {
        _expectedDisconnectKind = kind;
        _expectedDisconnectChannel = channel;
        _returnWatchKind = null;
        _returnDeadline = null;
    }

    /// <summary>Arms the expected-disconnect slot just before a restart command
    /// is sent (closing the race with a disconnect arriving during the send);
    /// cleared again when the command does not report Sent.</summary>
    private void RegisterExpectedDisconnect(ExpectedRestartKind kind, IFFBeastChannel channel)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_channel, channel) && State == SessionConnectionState.Connected)
            {
                ExpectDisconnectLocked(kind, channel);
            }
        }
    }

    private void ClearExpectedDisconnect(IFFBeastChannel channel)
    {
        lock (_sync)
        {
            // Only the attempt that just reported not-Sent can own the slot:
            // restart commands are serialized by the session callers.
            ClearExpectedRestartLocked();
        }
    }

    private ExpectedRestartKind? ConsumeExpectedDisconnectLocked(IFFBeastChannel channel)
    {
        if (_expectedDisconnectKind is not { } kind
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

        return kind;
    }

    private void ClearExpectedRestartLocked()
    {
        _expectedDisconnectKind = null;
        _expectedDisconnectChannel = null;
        _returnWatchKind = null;
        _returnDeadline = null;
    }

    /// <summary>Fix6-fix2: if an expected Save/Reboot restart has not returned
    /// within the deadline, count it as a disconnect and notify once. Called
    /// by the reconnect loop; internal for tests.</summary>
    internal void EvaluateExpectedReconnectDeadline()
    {
        ExpectedRestartKind? timedOut = null;
        lock (_sync)
        {
            if (_returnDeadline is { } deadline && _returnWatchKind is { } kind
                && DateTimeOffset.UtcNow >= deadline
                && State != SessionConnectionState.Connected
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

    private static bool IsStrictVendorCandidate(HidDeviceCandidate c) =>
        c.VendorId == HidTransportConstants.VendorId &&
        c.ProductId == HidTransportConstants.ProductId &&
        c.UsagePage == HidTransportConstants.VendorUsagePage &&
        c.Usage == HidTransportConstants.VendorUsage &&
        c.MaxInputReportLength == HidTransportConstants.ApiBufferLength &&
        c.MaxOutputReportLength == HidTransportConstants.ApiBufferLength &&
        c.MaxFeatureReportLength == HidTransportConstants.ApiBufferLength;
}
