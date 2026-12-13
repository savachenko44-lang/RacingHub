using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Settings;

/// <summary>Confirmation decision returned by an <see cref="ISettingsConfirmation"/> implementation.</summary>
public enum ConfirmationDecision
{
    Granted,
    Denied,
}

/// <summary>
/// One D06 confirmation request bound to a concrete device generation, session
/// state and field/index/from→to transition (E8.5.1 R5). The writer re-validates
/// the snapshot, generation and policy after a grant; any change invalidates it.
/// </summary>
public sealed record ConfirmationRequest(
    FieldId Field,
    int Index,
    long From,
    long To,
    FirmwareVersion Tuple,
    bool IsRegistered,
    Guid Generation);

/// <summary>Confirmation hook for the shared engineering-confirmation fields
/// {18,23,24} (E8.6 PRO ranges owner decision 2026-12-12 supersedes the N2
/// five-field D06 set for directions). Core contract only; UI dialogs are E8.6.</summary>
public interface ISettingsConfirmation
{
    ConfirmationDecision Confirm(ConfirmationRequest request);
}

/// <summary>Field set requiring explicit confirmation: BrakingLimit, PolePairs,
/// EncoderCPR — one shared warning per connection in the UI. EncoderDirection
/// and ForceDirection edits proceed without a dialog (owner decision
/// 2026-12-12); all other safety gates still apply.</summary>
public static class SettingsConfirmationFields
{
    public static bool Requires(FieldId field)
        => field is FieldId.BrakingLimit or FieldId.PolePairs or FieldId.EncoderCPR;
}

/// <summary>
/// One journal event for a settings operation. Deliberately carries no device
/// identity, license key material or raw HID payloads (E8.5.1 §2.5).
/// </summary>
public sealed record SettingsOperationEvent(
    string OperationId,
    string Kind,
    string Phase,
    FieldId Field,
    int Index,
    long? From,
    long? To,
    FirmwareVersion Tuple,
    bool IsRegistered,
    string Outcome,
    string Detail);

/// <summary>Sink for settings-operation journal events. Implementations must not persist secrets.</summary>
public interface ISettingsOperationJournal
{
    void Record(SettingsOperationEvent operationEvent);
}

/// <summary>
/// Limited trial admission for one owner-approved bench wave (E8.5.1 §1.1):
/// exact fields/indices/from→to values bound to one exact firmware tuple and
/// license state. Minted only inside Core; never added to the permanent proof
/// registry and never exposed through the UI. A trial admission lets the single
/// writer pipeline perform that exact transition on a bench device so the wave
/// can produce the evidence a permanent proof entry later requires.
/// </summary>
public sealed class TrialAdmission
{
    internal TrialAdmission(
        string waveId, FirmwareVersion tuple, bool isRegistered,
        IReadOnlyCollection<AuthorizedWriteTransition> transitions)
    {
        WaveId = waveId;
        Tuple = tuple;
        IsRegistered = isRegistered;
        Transitions = transitions;
    }

    public string WaveId { get; }
    public FirmwareVersion Tuple { get; }
    public bool IsRegistered { get; }
    public IReadOnlyCollection<AuthorizedWriteTransition> Transitions { get; }

    internal bool Matches(
        FirmwareVersion tuple, bool isRegistered, FieldId field, int index, long from, long to, bool isRestore)
        => Tuple.Equals(tuple) && IsRegistered == isRegistered
           && Transitions.Contains(new AuthorizedWriteTransition(field, index, from, to, isRestore));
}

/// <summary>Outcome of a generic command send (Reboot/Center).</summary>
public enum GenericCommandOutcome
{
    Sent,
    Denied,
    Busy,
    DeviceChanged,
    LockedOut,
    Disconnected,
    IoFailed,
}

/// <summary>Result of one generic command send. Sent = physical send completed only.</summary>
public sealed record GenericCommandResult(GenericCommandOutcome Outcome, byte Command, string Detail);

/// <summary>One operation of a group (wave) execution: exact field/index/from→to.</summary>
public sealed record GroupWriteOperation(FieldId Field, int Index, long From, long To);

/// <summary>Result of a group execution: per-operation results up to the stop point.</summary>
public sealed record GroupWriteResult(
    bool Completed,
    int FailedIndex,
    IReadOnlyList<SettingsWriteResult> Results);

/// <summary>
/// The single generalized settings writer (E8.5.1): one pipeline for product
/// proof admissions and owner-approved trial admissions, used by trial tools
/// and (in E8.6) by the app. Sequence per call mirrors the proven E6 session:
/// gate → generation capture → fresh capture → compatibility → policy/trial
/// check on the fresh snapshot → stale full-diff guard → nonstandard-sibling
/// guard → D06 confirmation with re-validation → encode → lockout/generation
/// re-checks → one-time authorization → exactly one send → read-back → exact
/// value match → no-other-change verification. No retry, no automatic rollback;
/// restore is a separate explicit operation. Save is never sent here.
/// All blocking channel calls must be dispatched off the UI thread by the caller.
/// </summary>
public sealed class SettingsWriter
{
    private readonly IFFBeastChannel _channel;
    private readonly FirmwareCompatibility _compatibility;
    private readonly TrialAdmission? _trial;
    private readonly ISettingsConfirmation? _confirmation;
    private readonly ISettingsOperationJournal? _journal;
    // Shared per-channel gate (E8.5.1-fix1 F-2): every writer/session object over
    // the same channel instance contends on this one semaphore.
    private ChannelOperationGate Gate => ChannelOperationGate.For(_channel);
    private bool _terminated;

    public SettingsWriter(
        IFFBeastChannel channel,
        FirmwareCompatibility compatibility,
        TrialAdmission? trial = null,
        ISettingsConfirmation? confirmation = null,
        ISettingsOperationJournal? journal = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _compatibility = compatibility ?? throw new ArgumentNullException(nameof(compatibility));
        _trial = trial;
        _confirmation = confirmation;
        _journal = journal;
    }

    public SettingsSnapshot CaptureSnapshot() => SettingsSnapshot.CaptureFromChannel(_channel);

    /// <summary>Acquires the exclusive per-channel scope for a whole multi-phase operation
    /// (E8.5.1-fix1 A-3); null when another operation already holds the gate (Busy).</summary>
    public IDisposable? TryAcquireExclusiveScope() => Gate.TryAcquireLease();

    /// <summary>Single write for a caller already holding the exclusive scope (runner cycle): no gate re-acquisition.</summary>
    internal SettingsWriteResult WriteForCycle(
        SettingsSnapshot expectedCurrent, FieldId field, int index, long targetValue, bool isRestore)
        => WriteCoreLocked(expectedCurrent, field, index, targetValue, isRestore);

    /// <summary>Restore for a caller already holding the exclusive scope (runner cycle): no gate re-acquisition.</summary>
    internal SettingsWriteResult RestoreForCycle(
        SettingsSnapshot currentBeforeRestore, FieldId field, int index, long originalValue)
        => WriteCoreLocked(currentBeforeRestore, field, index, originalValue, isRestore: true);

    /// <summary>
    /// Deferred-application write for a caller already holding the exclusive scope
    /// (E8.5.3 §6 protected operation only). Uses the identical pipeline and guards
    /// as <see cref="WriteForCycle"/>; only the post-send classification differs:
    /// read-back equal to <paramref name="expectedDeferredReadback"/> (the exact
    /// from-value of an agreed transition) yields <see cref="SettingsWriteOutcome.DeferredNotApplied"/>
    /// without the terminal lockout latch, because the send completed, release is
    /// confirmed and non-application is the defined expected outcome. Eligibility is
    /// restricted to the exact agreed transitions (ForceEnabled 1↔0,
    /// PinMode[2] 0↔1); anything else is refused before capture/send. Every other
    /// post-send deviation keeps the existing terminal classification and latch.
    /// </summary>
    /// <summary>Original-Setup per-input PinMode lists (R2-04): ordinary pins include
    /// Generic/Analog; encoder Z0/Z1 exclude them; Braking PWM (8) is in neither list.</summary>
    // Agreed per-input matrix (owner-confirmed 2026-12-12, identical to the
    // session/UI lists): Analog (2) only on Pin 1-3 (indices 0-2); Generic (1)
    // only on indices 0-7; Z0/Z1 (8-9) exclude both; Braking PWM (8) on no pin.
    private static bool IsAllowedPinModeValue(int index, long value)
        => index switch
        {
            >= 0 and <= 2 => value is 0 or 1 or 2 or 3 or 4 or 5 or 6 or 7 or 9 or 10,
            >= 3 and <= 7 => value is 0 or 1 or 3 or 4 or 5 or 6 or 7 or 9 or 10,
            _ => value is 0 or 3 or 4 or 5 or 6 or 7 or 9 or 10,
        };

    private static bool IsAllowedPinModeFrom(int index, long from) => true; // current visible value may be nonstandard; stale guard verifies it

    internal SettingsWriteResult WriteDeferredForCycle(
        SettingsSnapshot expectedCurrent, FieldId field, int index, long targetValue, bool isRestore, long expectedDeferredReadback)
    {
        ArgumentNullException.ThrowIfNull(expectedCurrent);
        // Fix1 F3: direction must match the flag exactly — apply is (from->to,
        // isRestore:false), restore is (to->from, isRestore:true) per field.
        bool eligible = field == FieldId.ForceEnabled && index == 0
                && ((!isRestore && expectedDeferredReadback == 1 && targetValue == 0)
                    || (isRestore && expectedDeferredReadback == 0 && targetValue == 1))
            || field == FieldId.PinMode && index == 2
                && ((!isRestore && expectedDeferredReadback == 0 && targetValue is 1 or 7)
                    || (isRestore && targetValue == 0 && expectedDeferredReadback is 1 or 7))
            // E8.6 generic PRO PinMode deferred path (any index): per-input allowed
            // sets from the original Setup lists (Braking PWM=8 absent; Z0/Z1 without
            // Generic/Analog). Retarget-to-baseline (target == from) is the pre-Save
            // cancellation write and is allowed when the from-value itself is allowed.
            || field == FieldId.PinMode && index is >= 0 and <= 9
                && IsAllowedPinModeValue(index, targetValue)
                && ((!isRestore && IsAllowedPinModeFrom(index, expectedDeferredReadback))
                    || (isRestore && IsAllowedPinModeValue(index, expectedDeferredReadback)))
            // E8.5.3 Light L-D trial only: write-only ResetCenterOnZ0 alias whose
            // observable proxy in snapshots is PinMode[8] (0=off, 7=CenterReset).
            || field == FieldId.ResetCenterOnZ0 && index == 0
                && ((!isRestore && expectedDeferredReadback == 0 && targetValue == 1)
                    || (isRestore && expectedDeferredReadback == 1 && targetValue == 0))
            // Light CalibrationSpeed deferred probe (100<->50 exact pair only).
            || field == FieldId.CalibrationSpeed && index == 0
                && ((!isRestore && expectedDeferredReadback == 100 && targetValue == 50)
                    || (isRestore && expectedDeferredReadback == 50 && targetValue == 100));
        if (!eligible)
        {
            return new SettingsWriteResult(SettingsWriteOutcome.Denied, field, index,
                expectedCurrent.GetValue(field, index), targetValue, null,
                "deferred write refused: transition is not an agreed ForceEnabled/PinMode[2] deferred transition");
        }

        return WriteCoreLocked(expectedCurrent, field, index, targetValue, isRestore, deferredReadbackValue: expectedDeferredReadback);
    }


    public SettingsWriteResult WriteFieldAndVerify(
        SettingsSnapshot expectedCurrent, FieldId field, int index, long targetValue)
        => WriteFieldAndVerify(expectedCurrent, field, index, targetValue, isRestore: false);

    public SettingsWriteResult RestoreFieldAndVerify(
        SettingsSnapshot currentBeforeRestore, FieldId field, int index, long originalValue)
        => WriteFieldAndVerify(currentBeforeRestore, field, index, originalValue, isRestore: true);

    private SettingsWriteResult WriteFieldAndVerify(
        SettingsSnapshot expectedCurrent, FieldId field, int index, long targetValue, bool isRestore)
    {
        ArgumentNullException.ThrowIfNull(expectedCurrent);
        if (!Gate.TryAcquire())
        {
            var busy = new SettingsWriteResult(SettingsWriteOutcome.Busy, field, index,
                expectedCurrent.GetValue(field, index), targetValue, null,
                "another settings operation is in progress; concurrent operation rejected");
            Emit("write", "busy", field, index, busy.ExpectedBefore, targetValue, expectedCurrent, busy.Outcome.ToString(), busy.Detail);
            return busy;
        }

        try
        {
            return WriteCoreLocked(expectedCurrent, field, index, targetValue, isRestore);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Executes a group of writes under exclusive gate ownership (R2): the group
    /// snapshots the device up front (via each operation's own guards), applies
    /// operations sequentially, and stops at the first non-verified result —
    /// remaining operations are never sent and no automatic rollback occurs.
    /// After each success the expected group snapshot is advanced by exactly the
    /// confirmed target change; foreign changes never become the new baseline.
    /// </summary>
    public GroupWriteResult ExecuteGroup(
        SettingsSnapshot expectedStart, IReadOnlyList<GroupWriteOperation> operations, bool isRestore = false)
    {
        using IDisposable? lease = Gate.TryAcquireLease();
        if (lease is null)
        {
            var busy = new SettingsWriteResult(SettingsWriteOutcome.Busy,
                operations.Count > 0 ? operations[0].Field : default,
                operations.Count > 0 ? operations[0].Index : 0,
                null, operations.Count > 0 ? operations[0].To : null, null,
                "another settings operation is in progress; group rejected as Busy");
            return new GroupWriteResult(false, 0, [busy]);
        }

        return ExecuteGroupCore(expectedStart, operations, isRestore);
    }

    internal GroupWriteResult ExecuteGroupForCycle(
        SettingsSnapshot expectedStart, IReadOnlyList<GroupWriteOperation> operations, bool isRestore = false)
        => ExecuteGroupCore(expectedStart, operations, isRestore);

    private GroupWriteResult ExecuteGroupCore(
        SettingsSnapshot expectedStart, IReadOnlyList<GroupWriteOperation> operations, bool isRestore)
    {
        var results = new List<SettingsWriteResult>();
        SettingsSnapshot working = expectedStart;
        for (int i = 0; i < operations.Count; i++)
        {
            GroupWriteOperation op = operations[i];
            if (working.GetValue(op.Field, op.Index) != op.From)
            {
                var stale = new SettingsWriteResult(SettingsWriteOutcome.StaleSnapshot, op.Field, op.Index,
                    working.GetValue(op.Field, op.Index), op.To, null,
                    "group expected-from value does not match the working snapshot; group stopped before send");
                results.Add(stale);
                Emit("group", "stopped", op.Field, op.Index, op.From, op.To, working, stale.Outcome.ToString(), stale.Detail);
                return new GroupWriteResult(false, i, results);
            }

            SettingsWriteResult result = WriteCoreLocked(working, op.Field, op.Index, op.To, isRestore);
            results.Add(result);
            if (result.Outcome != SettingsWriteOutcome.AppliedVerified)
            {
                Emit("group", "stopped", op.Field, op.Index, op.From, op.To, working, result.Outcome.ToString(), result.Detail);
                return new GroupWriteResult(false, i, results);
            }

            working = CloneWithValue(working, op.Field, op.Index, op.To);
        }

        return new GroupWriteResult(true, -1, results);
    }

    private SettingsWriteResult WriteCoreLocked(
        SettingsSnapshot expectedCurrent, FieldId field, int index, long targetValue, bool isRestore, long? deferredReadbackValue = null)
    {
        SettingsWriteResult Result(SettingsWriteOutcome outcome, long? expectedBefore, long? readback, string detail)
            => new(outcome, field, index, expectedBefore, targetValue, readback, detail);

        SettingsWriteResult Finish(SettingsWriteResult result, SettingsSnapshot snapshot, string phase)
        {
            Emit("write", phase, field, index, result.ExpectedBefore, targetValue, snapshot, result.Outcome.ToString(), result.Detail);
            return result;
        }

        if (_terminated)
        {
            return Finish(Result(SettingsWriteOutcome.TrialTerminated, expectedCurrent.GetValue(field, index), null,
                "writer session terminated by an earlier post-send failure; no further writes in this session"), expectedCurrent, "terminated");
        }

        if (!FieldCatalog.TryGet(field, out FieldDescriptor? descriptor) || descriptor is null)
        {
            return Finish(Result(SettingsWriteOutcome.Denied, null, null, "unknown field"), expectedCurrent, "precheck");
        }

        if (_channel.HasTerminalDisconnect || !_channel.IsConnected)
        {
            return Finish(Result(SettingsWriteOutcome.Disconnected, expectedCurrent.GetValue(field, index), null,
                "channel disconnected before write"), expectedCurrent, "precheck");
        }

        Guid generation = _channel.SessionGeneration;

        try
        {
            ProcessWriteLockout.ThrowIfLatched();
        }
        catch (WriteLockoutException ex)
        {
            return Finish(Result(SettingsWriteOutcome.LockedOut, expectedCurrent.GetValue(field, index), null,
                $"write lockout latched ({ex.Reason})"), expectedCurrent, "precheck");
        }

        // Trial allowlist gate runs before any capture (proven E6 session order):
        // a trial-configured writer never widens beyond its exact transitions.
        if (_trial is not null && !_trial.Transitions.Any(t => t.Field == field))
        {
            return Finish(Result(SettingsWriteOutcome.Denied, expectedCurrent.GetValue(field, index), null,
                "field not in session allowlist"), expectedCurrent, "precheck");
        }

        SettingsSnapshot fresh;
        try
        {
            fresh = CaptureSnapshot();
        }
        catch (Exception ex)
        {
            return Finish(MapFailure(ex, "capture before write", field, index, expectedCurrent.GetValue(field, index), targetValue, terminal: false, expectedCurrent), expectedCurrent, "capture");
        }

        if (fresh.CompatibilityId != expectedCurrent.CompatibilityId)
        {
            return Finish(Result(SettingsWriteOutcome.IncompatibleSnapshot, expectedCurrent.GetValue(field, index), null,
                $"compatibility mismatch: expected {expectedCurrent.CompatibilityId}, device {fresh.CompatibilityId}"), fresh, "capture");
        }

        long? expectedBefore = expectedCurrent.GetValue(field, index);

        // E8.5.3 Light L-D: ResetCenterOnZ0 (41) is write-only and absent from every
        // snapshot (always null). Inside an exact 41 trial its effective from-value
        // is the PinMode[8] proxy (7 => state 1, otherwise 0); production policy
        // (DenyAlways) is unchanged and only a matching trial transition passes.
        bool isResetCenterTrial = field == FieldId.ResetCenterOnZ0 && index == 0
            && _trial is not null
            && _trial.Transitions.Any(t => t.Field == field && t.Index == index);
        long? effectiveExpectedBefore = isResetCenterTrial
            ? (fresh.GetValue(FieldId.PinMode, 8) == 7 ? 1L : 0L)
            : expectedBefore;

        WriteDecision decision = _compatibility.Evaluate(field, fresh.Firmware, fresh.IsRegistered, index, targetValue);
        bool trialMatches = effectiveExpectedBefore is not null
            && _trial is not null
            && _trial.Matches(fresh.Firmware, fresh.IsRegistered, field, index, effectiveExpectedBefore.Value, targetValue, isRestore);
        // Preliminary admission for guard ordering (proven E6 session order:
        // policy check before the stale guard; the exact trial/product transition
        // gate below runs after the stale guard and is what confines a trial
        // session to its transitions - product proof alone never widens it).
        bool admitted = trialMatches || decision.IsAdmitted || decision.IsAttemptable;

        if (!admitted)
        {
            return Finish(Result(SettingsWriteOutcome.Denied, expectedBefore, null,
                $"policy denied: {decision.Reason}"), fresh, "policy");
        }

        // Semantic validation. Fields with a confirmed catalog range/value set are
        // validated without exception, trial or not (E8.5.1-fix2). For fields whose
        // catalog semantic range is Unknown (no semantic range and no allowed-value
        // set), a trial admission may proceed on wire validation only: the exact
        // owner-approved trial transition is the authorization, and inventing a
        // catalog range would disguise Unknown as knowledge. All other guards
        // (policy/trial exactness, stale diff, sibling, D06, lockout, read-back)
        // apply unchanged.
        // Fix6-fix4 (PRO ranges): an exact trial transition also bypasses a
        // ReferenceUi catalog range (product editing policy), e.g. the
        // historical SpiLatchDelay 10->20 trial value outside the approved
        // 1-10 editing range — trialMatches already confines the write to
        // that exact transition, and product admissions still validate
        // semantically below.
        bool unknownSemanticTrial = (trialMatches || decision.IsAdmitted || decision.IsAttemptable)
            && !descriptor.HasConfirmedSemanticRange
            && (descriptor.Semantic is null || trialMatches)
            && descriptor.AllowedValues.IsDefaultOrEmpty;
        try
        {
            if (unknownSemanticTrial)
            {
                descriptor.ValidateWireValue(index, targetValue);
            }
            else
            {
                descriptor.ValidateSemanticValue(index, targetValue);
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
        {
            return Finish(Result(SettingsWriteOutcome.Denied, expectedBefore, null,
                $"value not admissible for field: {ex.GetType().Name}"), fresh, "policy");
        }

        int preDiffCount = SettingsDiffer.Diff(expectedCurrent, fresh).Count;
        if (effectiveExpectedBefore is null || preDiffCount > 0)
        {
            return Finish(Result(SettingsWriteOutcome.StaleSnapshot, expectedBefore, fresh.GetValue(field, index),
                $"device settings differ from the expected snapshot in {preDiffCount} field(s); write refused"), fresh, "stale");
        }

        // Exact gate after the stale guard (proven E6 session order): a trial
        // writer proceeds only on its exact trial transitions; a product writer
        // with an ExactTransition entry proceeds only on that exact transition
        // — unless the value is covered by a RangeAdmission for this
        // tuple+license (E8.6 two-layer policy: mechanism proven by trials,
        // range from catalog/Setup). Fields with no exact entry are unaffected.
        // (Bug found E8.6 fix3: range values of exact-bearing fields were denied
        // here despite Evaluate admitting them — every ordinary user edit failed.)
        bool transitionOk = trialMatches
            || (_trial is null
                && (_compatibility.Registry.HasRangeValueProof(field, fresh.Firmware, fresh.IsRegistered, index, targetValue)
                    || !_compatibility.Registry.HasExactEntryFor(field, fresh.Firmware, fresh.IsRegistered)
                    || _compatibility.Registry.HasExactTransition(field, fresh.Firmware, fresh.IsRegistered, index, effectiveExpectedBefore.Value, targetValue)));
        if (!transitionOk)
        {
            return Finish(Result(SettingsWriteOutcome.Denied, expectedBefore, null,
                $"transition {effectiveExpectedBefore.Value}->{targetValue} is not authorized for this session/proof; write refused"), fresh, "policy");
        }

        string? nonstandard = FindNonstandardSibling(fresh, field);
        if (nonstandard is not null)
        {
            return Finish(Result(SettingsWriteOutcome.NonstandardSiblingValue, expectedBefore, fresh.GetValue(field, index),
                $"nonstandard value present ({nonstandard}); conservative block until TGT-IDX/TGT-PIN closure"), fresh, "sibling-guard");
        }

        if (generation != _channel.SessionGeneration)
        {
            return Finish(Result(SettingsWriteOutcome.DeviceChanged, expectedBefore, null,
                "connection generation changed during operation; prepared write invalidated"), fresh, "generation");
        }

        // D06 confirmation (E8.5.1 contract; UI in E8.6), bound to this exact
        // operation. After a grant the device state is re-validated in full.
        if (SettingsConfirmationFields.Requires(field))
        {
            if (_confirmation is null)
            {
                return Finish(Result(SettingsWriteOutcome.ConfirmationDenied, expectedBefore, null,
                    "D06 confirmation is required but no confirmation provider is configured"), fresh, "confirmation");
            }

            var request = new ConfirmationRequest(field, index, effectiveExpectedBefore.Value, targetValue,
                fresh.Firmware, fresh.IsRegistered, generation);
            ConfirmationDecision answer;
            try
            {
                answer = _confirmation.Confirm(request);
            }
            catch (Exception ex)
            {
                return Finish(Result(SettingsWriteOutcome.ConfirmationDenied, expectedBefore, null,
                    $"confirmation provider failed: {ex.GetType().Name}"), fresh, "confirmation");
            }

            if (answer != ConfirmationDecision.Granted)
            {
                return Finish(Result(SettingsWriteOutcome.ConfirmationDenied, expectedBefore, null,
                    "confirmation denied; nothing sent"), fresh, "confirmation");
            }

            SettingsSnapshot rechecked;
            try
            {
                rechecked = CaptureSnapshot();
            }
            catch (Exception ex)
            {
                return Finish(MapFailure(ex, "re-capture after confirmation", field, index, expectedBefore, targetValue, terminal: false, fresh), fresh, "confirmation");
            }

            WriteDecision again = _compatibility.Evaluate(field, rechecked.Firmware, rechecked.IsRegistered, index, targetValue);
            bool stillAdmitted = again.IsAdmitted || again.IsAttemptable || trialMatches;
            if (generation != _channel.SessionGeneration
                || rechecked.CompatibilityId != fresh.CompatibilityId
                || rechecked.GetValue(field, index) != expectedBefore
                || SettingsDiffer.Diff(expectedCurrent, rechecked).Count > 0
                || !stillAdmitted)
            {
                return Finish(Result(SettingsWriteOutcome.ConfirmationDenied, expectedBefore, rechecked.GetValue(field, index),
                    "state changed after confirmation; confirmation invalidated, nothing sent"), rechecked, "confirmation");
            }

            fresh = rechecked;
        }

        byte[] encoded;
        try
        {
            encoded = isResetCenterTrial
                ? SettingFieldEncoder.EncodeResetCenterOnZ0Trial(index, targetValue)
                : SettingFieldEncoder.Encode(field, index, targetValue);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return Finish(Result(SettingsWriteOutcome.Denied, expectedBefore, null,
                $"not encodable: {ex.GetType().Name}"), fresh, "encode");
        }

        try
        {
            ProcessWriteLockout.ThrowIfLatched();
        }
        catch (WriteLockoutException ex)
        {
            return Finish(Result(SettingsWriteOutcome.LockedOut, expectedBefore, null,
                $"write lockout latched ({ex.Reason})"), fresh, "pre-send");
        }

        if (_channel.HasTerminalDisconnect || !_channel.IsConnected)
        {
            return Finish(Result(SettingsWriteOutcome.Disconnected, expectedBefore, null,
                "channel disconnected before send"), fresh, "pre-send");
        }

        if (generation != _channel.SessionGeneration)
        {
            return Finish(Result(SettingsWriteOutcome.DeviceChanged, expectedBefore, null,
                "connection generation changed before send; prepared write invalidated"), fresh, "generation");
        }

        var authorization = new WriteAuthorization(
            _channel, field, index, targetValue, effectiveExpectedBefore.Value, generation,
            isTrialAdmission: trialMatches,
            isAdmittedValue: decision.IsAdmitted || decision.IsAttemptable);
        try
        {
            _channel.SendOutputReport(encoded, authorization);
        }
        catch (ReportRefusedException ex)
        {
            // Pre-send boundary refusal (nothing reached the stream): a policy
            // denial, not an undefined post-send outcome - no lockout latch.
            return Finish(Result(SettingsWriteOutcome.Denied, expectedBefore, null,
                $"channel refused packet before send ({ex.GetType().Name})"), fresh, "send");
        }
        catch (Exception ex)
        {
            return Finish(MapFailure(ex, "send", field, index, expectedBefore, targetValue, terminal: true, fresh), fresh, "send");
        }

        if (_channel.HasTerminalDisconnect || !_channel.IsConnected)
        {
            return Finish(TerminateTrial(SettingsWriteOutcome.Disconnected, field, index, expectedBefore, targetValue, null,
                "channel disconnected after send; outcome unconfirmed, read-back not attempted"), fresh, "post-send");
        }

        SettingsSnapshot after;
        try
        {
            after = CaptureSnapshot();
        }
        catch (Exception ex)
        {
            return Finish(MapFailure(ex, "read-back capture", field, index, expectedBefore, targetValue, terminal: true, fresh), fresh, "read-back");
        }

        if (_channel.HasTerminalDisconnect || !_channel.IsConnected)
        {
            return Finish(TerminateTrial(SettingsWriteOutcome.Disconnected, field, index, expectedBefore, targetValue, after.GetValue(field, index),
                "channel disconnected after read-back; success not claimed"), after, "post-send");
        }

        long? readback = after.GetValue(field, index);
        bool deferredNotApplied = deferredReadbackValue.HasValue && readback == deferredReadbackValue.Value;
        // E8.6 scoped attempt outcome: CalibrationSpeed on Light RC.26.1.1 read back
        // unchanged. Classified below (after compatibility/lockout/other-change checks
        // pass) as the non-terminal NotAppliedByController, never as AppliedVerified.
        bool attemptNotApplied = decision.IsAttemptable && !deferredReadbackValue.HasValue
            && readback is not null && readback == effectiveExpectedBefore;
        if (isResetCenterTrial && deferredReadbackValue.HasValue)
        {
            // Field 41 has no snapshot value (readback stays null); the defined
            // deferred outcome is that the PinMode[8] proxy is unchanged.
            // Fix5: the unchanged proxy is the pre-write visible value
            // (effectiveExpectedBefore), NOT deferredReadbackValue — for a
            // pre-Save cancel the latter is the staged To (1) while the visible
            // proxy still equals From (0), which misclassified every cancel as
            // ReadbackMismatch and wedged the deferred state in Failed.
            long expectedProxy = effectiveExpectedBefore == 1 ? 7 : 0;
            deferredNotApplied = readback is null && after.GetValue(FieldId.PinMode, 8) == expectedProxy;
        }
        if (readback != targetValue && !deferredNotApplied && !attemptNotApplied)
        {
            return Finish(TerminateTrial(SettingsWriteOutcome.ReadbackMismatch, field, index, expectedBefore, targetValue, readback,
                "read-back does not match target; no automatic rollback performed"), after, "read-back");
        }

        if (after.CompatibilityId != fresh.CompatibilityId)
        {
            return Finish(TerminateTrial(SettingsWriteOutcome.IncompatibleSnapshot, field, index, expectedBefore, targetValue, readback,
                $"compatibility changed during write: before {fresh.CompatibilityId}, after {after.CompatibilityId}"), after, "compat");
        }

        try
        {
            ProcessWriteLockout.ThrowIfLatched();
        }
        catch (WriteLockoutException ex)
        {
            return Finish(TerminateTrial(SettingsWriteOutcome.LockedOut, field, index, expectedBefore, targetValue, readback,
                $"write lockout latched ({ex.Reason}) during verification; success not claimed"), after, "verify");
        }

        int otherChanges = SettingsDiffer.Diff(fresh, after).Count(e => e.Field != field || e.Index != index);
        if (otherChanges > 0)
        {
            return Finish(TerminateTrial(SettingsWriteOutcome.OtherFieldsChanged, field, index, expectedBefore, targetValue, readback,
                $"{otherChanges} other field(s) changed during write"), after, "verify");
        }

        if (deferredNotApplied)
        {
            // Defined deferred outcome (protected operation only): send completed,
            // release confirmed, no other field changed above — classification is
            // not a failure, so the terminal lockout latch intentionally does not apply.
            return Finish(Result(SettingsWriteOutcome.DeferredNotApplied, expectedBefore, readback,
                "deferred: read-back equals expected from-value; application deferred to Save/boot inside protected operation"), after, "deferred");
        }

        if (attemptNotApplied)
        {
            return Finish(Result(SettingsWriteOutcome.NotAppliedByController, expectedBefore, readback,
                "attempt only (Light CalibrationSpeed): controller did not apply the value; read-back equals from-value"), after, "attempt-not-applied");
        }

        return Finish(Result(SettingsWriteOutcome.AppliedVerified, expectedBefore, readback,
            "write applied and verified by read-back"), after, "verified");
    }

    /// <summary>
    /// Conservative nonstandard-sibling guard (R4): if the fresh array for the
    /// target field contains any value outside the reference-Setup admissible set
    /// for this tuple, the write is blocked — including when the target element
    /// itself is the nonstandard one. There is no restoring-write exception.
    /// </summary>
    private static string? FindNonstandardSibling(SettingsSnapshot fresh, FieldId field)
    {
        switch (field)
        {
            case FieldId.PinMode:
                for (int i = 0; i <= 9; i++)
                {
                    long? v = fresh.GetValue(field, i);
                    if (v is null)
                    {
                        continue;
                    }

                    bool ok = i >= 8
                        ? v is 0 or 3 or 4 or 5 or 6 or 7 or 9 or 10
                        : v is 0 or 1 or 2 or 3 or 4 or 5 or 6 or 7 or 9 or 10;
                    if (!ok)
                    {
                        return $"{field} index {i} = {v}";
                    }
                }

                return null;
            case FieldId.ButtonMode:
                for (int i = 0; i <= 31; i++)
                {
                    long? v = fresh.GetValue(field, i);
                    if (v is not null and not (0 or 1 or 2))
                    {
                        return $"{field} index {i} = {v}";
                    }
                }

                return null;
            case FieldId.AdcMinDeadZone:
            case FieldId.AdcMaxDeadZone:
                return null; // any wire value is representable; range admission is the proof gate
            case FieldId.AdcToButtonLow:
            case FieldId.AdcToButtonHigh:
            case FieldId.AdcSmoothing:
                for (int i = 0; i <= 2; i++)
                {
                    long? v = fresh.GetValue(field, i);
                    if (v is not null and not (>= 0 and <= 100))
                    {
                        return $"{field} index {i} = {v}";
                    }
                }

                return null;
            case FieldId.AdcInvert:
                for (int i = 0; i <= 2; i++)
                {
                    long? v = fresh.GetValue(field, i);
                    if (v is not null and not (0 or 1))
                    {
                        return $"{field} index {i} = {v}";
                    }
                }

                return null;
            case FieldId.ExtensionMode:
                long? ext = fresh.GetValue(field, 0);
                return ext is not null and not (0 or 1) ? $"{field} = {ext}" : null;
            default:
                return null;
        }
    }

    private static SettingsSnapshot CloneWithValue(SettingsSnapshot source, FieldId field, int index, long value)
    {
        var clone = new SettingsSnapshot
        {
            SchemaVersion = source.SchemaVersion,
            FirmwareReleaseType = source.FirmwareReleaseType,
            FirmwareMajor = source.FirmwareMajor,
            FirmwareMinor = source.FirmwareMinor,
            FirmwarePatch = source.FirmwarePatch,
            IsRegistered = source.IsRegistered,
            DeviceSerialFingerprint = source.DeviceSerialFingerprint,
            DeviceIdFingerprint = source.DeviceIdFingerprint,
            RawDiagnostics = new Dictionary<string, string>(source.RawDiagnostics, StringComparer.Ordinal),
            Values =
            [
                .. source.Values.Select(v => v.Field == field && v.Index == index
                    ? new SettingsSnapshotValue(v.Field, v.Index, value)
                    : v),
            ],
        };
        return clone;
    }

    /// <summary>Outcome of a generic command send (Reboot/Center). Sent means the physical send completed; it never claims persistence or application.</summary>
    public GenericCommandResult SendReboot() => SendGenericCommand(0x01);

    /// <summary>Sends Reset Center (0x04, RAM-only target behavior): no Save and no Reboot are sent by this operation.</summary>
    public GenericCommandResult SendResetCenter() => SendGenericCommand(0x04);

    /// <summary>Sends Switch to DFU mode (0x03): the controller leaves the application
    /// firmware for the STM32 DFU bootloader. Sent means the physical send completed;
    /// no firmware flashing is performed by this operation.</summary>
    public GenericCommandResult SendSwitchToDfu() => SendGenericCommand(0x03);

    /// <summary>Builds the exact 65-byte generic command report (0xA3, subcommand, zero payload).</summary>
    public static byte[] BuildGenericReport(byte subcommand)
    {
        var buffer = new byte[65];
        buffer[0] = 0xA3;
        buffer[1] = subcommand;
        return buffer;
    }

    private GenericCommandResult SendGenericCommand(byte subcommand)
    {
        using IDisposable? lease = Gate.TryAcquireLease();
        if (lease is null)
        {
            return new GenericCommandResult(GenericCommandOutcome.Busy, subcommand,
                "another settings operation is in progress");
        }

        return SendGenericCore(subcommand);
    }

    internal GenericCommandResult SendGenericForCycle(byte subcommand) => SendGenericCore(subcommand);

    private GenericCommandResult SendGenericCore(byte subcommand)
    {
        string kind = subcommand switch { 0x01 => "reboot", 0x03 => "dfu", _ => "center" };
        GenericCommandResult Done(GenericCommandOutcome outcome, string detail, SettingsSnapshot? snapshot = null)
        {
            if (snapshot is not null)
            {
                Emit(kind, "send", default, 0, null, null, snapshot, outcome.ToString(), detail);
            }

            return new GenericCommandResult(outcome, subcommand, detail);
        }
        if (_terminated)
        {
            return Done(GenericCommandOutcome.Denied, "writer session terminated by an earlier post-send failure");
        }

        if (_channel.HasTerminalDisconnect || !_channel.IsConnected)
        {
            return Done(GenericCommandOutcome.Disconnected, "channel disconnected before command");
        }

        try
        {
            ProcessWriteLockout.ThrowIfLatched();
        }
        catch (WriteLockoutException ex)
        {
            return Done(GenericCommandOutcome.LockedOut, $"write lockout latched ({ex.Reason})");
        }

        Guid generation = _channel.SessionGeneration;
        if (generation != _channel.SessionGeneration)
        {
            return Done(GenericCommandOutcome.DeviceChanged, "connection generation changed before command");
        }

        var authorization = new GenericCommandAuthorization(_channel, generation, subcommand);
        try
        {
            _channel.SendGenericCommandReport(BuildGenericReport(subcommand), authorization);
        }
        catch (WriteLockoutException ex)
        {
            return Done(GenericCommandOutcome.LockedOut, $"write lockout latched ({ex.Reason}) during send");
        }
        catch (Exception ex)
        {
            if (_channel.HasTerminalDisconnect || !_channel.IsConnected)
            {
                _terminated = true;
                ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseUnconfirmed);
                return Done(GenericCommandOutcome.Disconnected, $"channel disconnected during send ({ex.GetType().Name}); outcome unconfirmed");
            }

            return Done(GenericCommandOutcome.IoFailed, $"send failed: {ex.GetType().Name}");
        }

        // Physical send completed. For Reboot/DFU a following disconnect is
        // the designed path: a post-send capture cannot succeed reliably,
        // is not needed for protocol correctness (outcome is the physical
        // send), and only widens the disconnect race window in the session
        // (fix6-fix4 — actual settings are read after reconnect). Center
        // keeps its diagnostic capture (device stays connected).
        SettingsSnapshot? after = null;
        if (subcommand == 0x04)
        {
            try
            {
                after = CaptureSnapshot();
            }
            catch
            {
                // A failed diagnostic capture does not change the send outcome.
            }
        }

        return Done(GenericCommandOutcome.Sent, "command physically sent; application/persistence not claimed", after);
    }

    private SettingsWriteResult TerminateTrial(
        SettingsWriteOutcome outcome, FieldId field, int index, long? expectedBefore, long targetValue, long? readback, string detail)
    {
        _terminated = true;
        ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseUnconfirmed);
        return new SettingsWriteResult(outcome, field, index, expectedBefore, targetValue, readback, detail);
    }

    private SettingsWriteResult MapFailure(
        Exception ex, string phase, FieldId field, int index, long? expectedBefore, long targetValue, bool terminal, SettingsSnapshot snapshotForJournal)
    {
        SettingsWriteResult Build(SettingsWriteOutcome outcome, string detail)
            => terminal
                ? TerminateTrial(outcome, field, index, expectedBefore, targetValue, null, detail)
                : new SettingsWriteResult(outcome, field, index, expectedBefore, targetValue, null, detail);

        if (ex is WriteLockoutException lockout)
        {
            return Build(SettingsWriteOutcome.LockedOut, $"write lockout latched ({lockout.Reason}) during {phase}");
        }

        if (_channel.HasTerminalDisconnect || !_channel.IsConnected)
        {
            return Build(SettingsWriteOutcome.Disconnected, $"channel disconnected during {phase} ({ex.GetType().Name})");
        }

        return Build(SettingsWriteOutcome.IoFailed, $"{phase} failed: {ex.GetType().Name}");
    }

    private void Emit(
        string kind, string phase, FieldId field, int index, long? from, long? to,
        SettingsSnapshot snapshot, string outcome, string detail)
    {
        if (_journal is null)
        {
            return;
        }

        try
        {
            _journal.Record(new SettingsOperationEvent(
                Guid.NewGuid().ToString("N"), kind, phase, field, index, from, to,
                snapshot.Firmware, snapshot.IsRegistered, outcome, detail));
        }
        catch
        {
            // Journaling must never change the outcome of a hardware operation.
        }
    }
}
