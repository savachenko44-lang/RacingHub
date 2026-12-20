using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Settings;

/// <summary>Outcome of a Save send or a post-power-cycle persistence verification.</summary>
public enum SaveOutcome
{
    /// <summary>Physical Save send completed (persistence not yet proven until power-cycle verify).</summary>
    SaveSent,
    /// <summary>After a full power cycle the device matches the expected persisted state.</summary>
    Verified,
    /// <summary>Persistence could not be confirmed (wrong value, changed device, or undefined send result).</summary>
    Unconfirmed,
    Denied,
    IncompatibleSnapshot,
    IdentityMismatch,
    UnexpectedSettingsDiff,
    IoFailed,
    LockedOut,
    Disconnected,
    /// <summary>Another modifying operation is in progress on the shared channel gate; Save rejected without sending (E8.5.1-fix1 F-1).</summary>
    Busy,
}

/// <summary>Result of a Save send / persistence verification. Detail carries only safe tokens.</summary>
public sealed record SaveResult(SaveOutcome Outcome, long? ExpectedStatic, long? ObservedStatic, string Detail);

/// <summary>One expected persisted value of a generalized Save set (E8.5.1 R6).</summary>
public sealed record ExpectedPersistedValue(FieldId Field, int Index, long Value);

/// <summary>
/// Protected Save session (E7b-0, emulator-verified; no hardware use yet).
///
/// Send path: full fresh capture first — device identity (masked fingerprints),
/// compatibility, and the complete settings diff against the original snapshot must
/// match the expected post-write state exactly (only StaticDampening may differ, and
/// only to the expected persisted value) — then lockout/disconnect re-checks, one
/// minted one-time <see cref="SaveAuthorization"/>, exactly one physical Save send.
/// A disconnect after the physical send completes is the expected save path
/// (controller reboot / owner power cycle) and yields <see cref="SaveOutcome.SaveSent"/>;
/// persistence itself is only ever established by <see cref="VerifySavedAfterPowerCycle"/>
/// in a separate invocation after a full power cycle. Any fault/timeout during the
/// physical send is undefined: process lockout (transport) + <see cref="SaveOutcome.Unconfirmed"/>.
/// No retry, no second send, no other field is ever written by this session.
/// </summary>
public sealed class SettingsSaveSession
{
    private readonly IFFBeastChannel _channel;

    public SettingsSaveSession(IFFBeastChannel channel)
        => _channel = channel ?? throw new ArgumentNullException(nameof(channel));

    public SettingsSnapshot CaptureSnapshot() => SettingsSnapshot.CaptureFromChannel(_channel);

    /// <summary>Builds the exact 65-byte Save report (0xA3, subcommand 0x02, zero payload).</summary>
    public static byte[] BuildSaveReport()
    {
        byte[] report = new byte[65];
        report[0] = 0xA3;
        report[1] = 0x02;
        return report;
    }

    /// <summary>
    /// Verifies the live device against <paramref name="original"/> at the expected
    /// persisted StaticDampening value and sends exactly one Save command.
    /// Expected diff: for 3 exactly one entry (Static 2→3); for 2 zero entries.
    /// </summary>
    public SaveResult SendSaveAfterVerify(SettingsSnapshot original, long expectedStatic)
    {
        ChannelOperationGate gate = ChannelOperationGate.For(_channel);
        if (!gate.TryAcquire())
        {
            return new SaveResult(SaveOutcome.Busy, expectedStatic, null,
                "another settings operation is in progress; Save rejected as Busy");
        }

        try
        {
            return SendSaveAfterVerifyCore(original, expectedStatic);
        }
        finally
        {
            gate.Release();
        }
    }

    private SaveResult SendSaveAfterVerifyCore(SettingsSnapshot original, long expectedStatic, Func<bool>? armBeforeSend = null)
    {
        ArgumentNullException.ThrowIfNull(original);
        SaveResult Result(SaveOutcome outcome, long? observed, string detail)
            => new(outcome, expectedStatic, observed, detail);

        // Explicit domain guard (not only diff shape): only persisted values 3 (first
        // Save) and 2 (restore Save) exist in this trial, and the original snapshot
        // must be the captured baseline with Static=2.
        if (expectedStatic is not (2 or 3))
            return Result(SaveOutcome.Denied, null, "expectedStatic must be 2 or 3 for this trial");
        if (original.GetValue(FieldId.StaticDampeningStrength, 0) != 2)
            return Result(SaveOutcome.Denied, original.GetValue(FieldId.StaticDampeningStrength, 0), "original snapshot StaticDampeningStrength must be 2");

        if (_channel.HasTerminalDisconnect || !_channel.IsConnected)
            return Result(SaveOutcome.Disconnected, null, "channel disconnected before Save");
        try
        {
            ProcessWriteLockout.ThrowIfLatched();
        }
        catch (WriteLockoutException ex)
        {
            return Result(SaveOutcome.LockedOut, null, $"write lockout latched ({ex.Reason})");
        }

        SettingsSnapshot fresh;
        try
        {
            fresh = CaptureSnapshot();
        }
        catch (Exception ex)
        {
            return MapFailure(ex, "capture before Save", expectedStatic);
        }

        if (!SameIdentity(original, fresh))
            return Result(SaveOutcome.IdentityMismatch, fresh.GetValue(FieldId.StaticDampeningStrength, 0), "device fingerprints do not match the snapshot");
        if (fresh.CompatibilityId != original.CompatibilityId)
            return Result(SaveOutcome.IncompatibleSnapshot, fresh.GetValue(FieldId.StaticDampeningStrength, 0), "firmware/license compatibility changed since snapshot");

        // Explicit actual-value check (not only diff shape): live Static must equal the expected persisted value.
        if (fresh.GetValue(FieldId.StaticDampeningStrength, 0) != expectedStatic)
        {
            return Result(SaveOutcome.UnexpectedSettingsDiff, fresh.GetValue(FieldId.StaticDampeningStrength, 0),
                $"live StaticDampeningStrength is not the expected pre-Save value {expectedStatic}");
        }

        var diff = SettingsDiffer.Diff(original, fresh);
        bool diffOk = expectedStatic == 3
            ? diff.Count == 1 && diff[0].Field == FieldId.StaticDampeningStrength && diff[0].Index == 0
              && diff[0].CurrentValue == 2 && diff[0].TargetValue == 3
            : diff.Count == 0;
        if (!diffOk)
        {
            return Result(SaveOutcome.UnexpectedSettingsDiff, fresh.GetValue(FieldId.StaticDampeningStrength, 0),
                $"live settings do not match the expected pre-Save state ({diff.Count} differing field(s))");
        }

        try
        {
            ProcessWriteLockout.ThrowIfLatched();
        }
        catch (WriteLockoutException ex)
        {
            return Result(SaveOutcome.LockedOut, expectedStatic, $"write lockout latched ({ex.Reason})");
        }
        if (_channel.HasTerminalDisconnect || !_channel.IsConnected)
            return Result(SaveOutcome.Disconnected, expectedStatic, "channel disconnected before Save send");

        var authorization = new SaveAuthorization(_channel, expectedStatic);
        if (armBeforeSend is not null && !armBeforeSend())
        {
            return Result(SaveOutcome.Disconnected, null, "connection/state changed before Save send");
        }
        try
        {
            _channel.SendSaveReport(BuildSaveReport(), authorization);
        }
        catch (ReportRefusedException ex)
        {
            // Pre-send boundary refusal (nothing reached the stream): Denied,
            // not an undefined post-send outcome; no lockout latch.
            return Result(SaveOutcome.Denied, null, $"channel refused Save before send ({ex.GetType().Name})");
        }
        catch (Exception ex)
        {
            return MapFailure(ex, "Save send", expectedStatic);
        }

        // Physical send completed. A disconnect now (reboot/power cycle) is expected
        // and is NOT a failure here; persistence is proven only by a later verify.
        return Result(SaveOutcome.SaveSent, expectedStatic, "Save physically sent; persistence unconfirmed until post-power-cycle verification");
    }

    /// <summary>
    /// Verifies persistence after a full owner power cycle, in a fresh invocation.
    /// Calling this method does not by itself prove that a physical power cycle occurred;
    /// attestation of the power cycle is the caller's procedure (E8.5.3, F-6):
    /// identity + compatibility must match the original snapshot and the settings diff
    /// must be exactly the expected one (Static 2→3 for the first Save, zero for the final).
    /// </summary>
    public SaveResult VerifySavedAfterPowerCycle(SettingsSnapshot original, long expectedStatic)
    {
        ArgumentNullException.ThrowIfNull(original);
        SaveResult Result(SaveOutcome outcome, long? observed, string detail)
            => new(outcome, expectedStatic, observed, detail);

        if (expectedStatic is not (2 or 3))
            return Result(SaveOutcome.Unconfirmed, null, "expectedStatic must be 2 or 3 for this trial");
        if (original.GetValue(FieldId.StaticDampeningStrength, 0) != 2)
            return Result(SaveOutcome.Unconfirmed, original.GetValue(FieldId.StaticDampeningStrength, 0), "original snapshot StaticDampeningStrength must be 2");

        SettingsSnapshot fresh;
        try
        {
            fresh = CaptureSnapshot();
        }
        catch (Exception ex)
        {
            return MapFailure(ex, "post-power-cycle capture", expectedStatic);
        }

        long? observedStatic = fresh.GetValue(FieldId.StaticDampeningStrength, 0);
        if (observedStatic != expectedStatic)
            return Result(SaveOutcome.Unconfirmed, observedStatic, $"observed StaticDampeningStrength {observedStatic} != expected persisted {expectedStatic}");
        if (!SameIdentity(original, fresh))
            return Result(SaveOutcome.Unconfirmed, observedStatic, "device fingerprints do not match the snapshot after power cycle");
        if (fresh.CompatibilityId != original.CompatibilityId)
            return Result(SaveOutcome.Unconfirmed, observedStatic, "firmware/license compatibility changed after power cycle");

        var diff = SettingsDiffer.Diff(original, fresh);
        bool ok = expectedStatic == 3
            ? diff.Count == 1 && diff[0].Field == FieldId.StaticDampeningStrength && diff[0].Index == 0
              && diff[0].CurrentValue == 2 && diff[0].TargetValue == 3
            : diff.Count == 0;
        return ok
            ? Result(SaveOutcome.Verified, observedStatic, "persisted value and all other settings match expectations after power cycle")
            : Result(SaveOutcome.Unconfirmed, observedStatic, $"post-power-cycle diff is {diff.Count} field(s), expected {(expectedStatic == 3 ? "exactly StaticDampeningStrength 2->3" : "zero diff")}");
    }

    /// <summary>
    /// Generalized Save (E8.5.1 R6): sends exactly one Save (0x02) after verifying
    /// that the live device equals the original snapshot plus exactly the expected
    /// persisted set. The authorization is bound to this channel, its connection
    /// generation and a hash of the expected set. Persistence is still established
    /// only by <see cref="VerifySavedAfterPowerCycle(SettingsSnapshot, IReadOnlyList{ExpectedPersistedValue})"/>
    /// after reconnect/power-cycle — never by the send itself.
    /// </summary>
    public SaveResult SendSaveAfterVerifySet(
        SettingsSnapshot original, IReadOnlyList<ExpectedPersistedValue> expected)
        => SendSaveAfterVerifyCore(original, expected, expected);

    /// <summary>E21.2: caller already holds the shared ChannelOperationGate lease
    /// (FFBeastSession restart cycle); optional callback arms the session's
    /// expected-restart reservation immediately before the physical Send.</summary>
    internal SaveResult SendSaveAfterVerifySetForCycle(
        SettingsSnapshot original, IReadOnlyList<ExpectedPersistedValue> expected, Func<bool>? armBeforeSend = null)
        => SendSaveAfterVerifySetCore(original, expected, expected, armBeforeSend);

    internal SaveResult SendSaveAfterVerifyDeferredMultiForCycle(
        SettingsSnapshot original,
        IReadOnlyList<ExpectedPersistedValue> visibleExpected,
        IReadOnlyList<ExpectedPersistedValue> persistedIntent,
        IReadOnlyList<DeferredWriteReceipt> receipts,
        Func<bool>? armBeforeSend = null)
        => SendSaveAfterVerifySetCore(original, visibleExpected, persistedIntent, armBeforeSend);

    /// <summary>
    /// Deferred Save (E8.5.3 §6): sends exactly one Save after verifying that the
    /// live <em>visible</em> snapshot equals the original plus exactly
    /// <paramref name="visibleExpected"/> (possibly empty for a not-yet-applied
    /// deferred value), while the one-time authorization is bound to the
    /// <paramref name="persistedIntent"/> set the Save is meant to persist.
    /// Same gate/capture/identity/diff/lockout checks as the set variant; used
    /// only by the protected deferred operation with its actual write receipt.
    /// </summary>
    internal SaveResult SendSaveAfterVerifyDeferred(
        SettingsSnapshot original,
        IReadOnlyList<ExpectedPersistedValue> visibleExpected,
        IReadOnlyList<ExpectedPersistedValue> persistedIntent,
        DeferredWriteReceipt receipt)
    {
        // Fix1 F1: the deferred Save is bound to the actual deferred-write receipt
        // at this boundary — not merely to the caller's expected visible snapshot.
        // The receipt must describe exactly the single persisted intent, match the
        // original snapshot identity/tuple, and belong to the current connection
        // generation, and this internal entry is reachable only from Core's
        // protected deferred operation. NOTE (E8.6 post-audit RC-B): an ordinary
        // set Save WOULD persist an invisibly staged RAM value, because visible
        // expectations cannot see it — so the session layer denies ordinary Save
        // whenever any deferred state exists, and only this receipt-bound entry
        // may save a staged intent.
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(visibleExpected);
        ArgumentNullException.ThrowIfNull(persistedIntent);
        ArgumentNullException.ThrowIfNull(receipt);
        // Light L-D: for the write-only ResetCenterOnZ0 trial the persisted intent
        // is expressed through its PinMode[8] proxy (To=1 -> 7, To=0 -> 0); that
        // exact translation binds the same receipt.
        // E8.6 combined Save: the intent may additionally carry already-visible
        // immediate edits; every non-receipt intent entry must match a visible one.
        bool MatchesReceiptIntent(ExpectedPersistedValue e)
            => (e.Field == receipt.Field && e.Index == receipt.Index && e.Value == receipt.To)
                || (receipt.Field == FieldId.ResetCenterOnZ0
                    && e.Field == FieldId.PinMode && e.Index == 8
                    && e.Value == (receipt.To == 1 ? 7 : 0));
        bool intentMatches = persistedIntent.Count >= 1
            && persistedIntent.Any(MatchesReceiptIntent)
            && persistedIntent.All(e => MatchesReceiptIntent(e)
                || visibleExpected.Any(v => v.Field == e.Field && v.Index == e.Index && v.Value == e.Value));
        bool receiptBound = intentMatches
            && receipt.PlanHash.Length > 0
            && string.Equals(receipt.DeviceSerialFingerprint, original.DeviceSerialFingerprint, StringComparison.Ordinal)
            && string.Equals(receipt.DeviceIdFingerprint, original.DeviceIdFingerprint, StringComparison.Ordinal)
            && receipt.DeviceSerialFingerprint is { Length: > 0 }
            && receipt.DeviceIdFingerprint is { Length: > 0 }
            && receipt.Tuple.Equals(original.Firmware)
            && receipt.GenerationAtWrite == _channel.SessionGeneration;
        if (!receiptBound)
        {
            return new SaveResult(SaveOutcome.Denied, null, null,
                "deferred Save refused: write receipt does not bind this intent/device/generation; nothing sent");
        }

        return SendSaveAfterVerifyCore(original, visibleExpected, persistedIntent);
    }

    /// <summary>
    /// Multi-target deferred Save (E8.6 app path): like <see cref="SendSaveAfterVerifyDeferred"/>
    /// but bound to several actual write receipts — every persisted-intent entry must
    /// match exactly one receipt (or its ResetCenterOnZ0 proxy translation) or be an
    /// already-visible immediate edit, and every receipt must match an intent entry,
    /// the original identity/tuple and the current connection generation.
    /// </summary>
    internal SaveResult SendSaveAfterVerifyDeferredMulti(
        SettingsSnapshot original,
        IReadOnlyList<ExpectedPersistedValue> visibleExpected,
        IReadOnlyList<ExpectedPersistedValue> persistedIntent,
        IReadOnlyList<DeferredWriteReceipt> receipts)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(visibleExpected);
        ArgumentNullException.ThrowIfNull(persistedIntent);
        ArgumentNullException.ThrowIfNull(receipts);
        bool MatchesReceipt(ExpectedPersistedValue e, DeferredWriteReceipt receipt)
            => (e.Field == receipt.Field && e.Index == receipt.Index && e.Value == receipt.To)
                || (receipt.Field == FieldId.ResetCenterOnZ0
                    && e.Field == FieldId.PinMode && e.Index == 8
                    && e.Value == (receipt.To == 1 ? 7 : 0));
        bool ReceiptBound(DeferredWriteReceipt receipt)
            => persistedIntent.Any(e => MatchesReceipt(e, receipt))
                && receipt.PlanHash.Length > 0
                && string.Equals(receipt.DeviceSerialFingerprint, original.DeviceSerialFingerprint, StringComparison.Ordinal)
                && string.Equals(receipt.DeviceIdFingerprint, original.DeviceIdFingerprint, StringComparison.Ordinal)
                && receipt.DeviceSerialFingerprint is { Length: > 0 }
                && receipt.DeviceIdFingerprint is { Length: > 0 }
                && receipt.Tuple.Equals(original.Firmware)
                && receipt.GenerationAtWrite == _channel.SessionGeneration;
        bool bound = receipts.Count > 0
            && persistedIntent.Count >= 1
            && receipts.All(ReceiptBound)
            && persistedIntent.All(e => receipts.Any(r => MatchesReceipt(e, r))
                || visibleExpected.Any(v => v.Field == e.Field && v.Index == e.Index && v.Value == e.Value));
        if (!bound)
        {
            return new SaveResult(SaveOutcome.Denied, null, null,
                "deferred Save refused: write receipts do not bind this intent/device/generation; nothing sent");
        }

        return SendSaveAfterVerifyCore(original, visibleExpected, persistedIntent);
    }

    /// <summary>
    /// Cross-session deferred Save for the protected resume operation (E8.5.3 §6
    /// continuation): identical visible/intent semantics to
    /// <see cref="SendSaveAfterVerifyDeferred"/>, but the binding record is the
    /// persistent journal RESULT_RESTORE entry of the original attempt instead
    /// of an in-memory receipt (which cannot survive the interrupted session).
    /// Internal only; validates the journal entry's plan, kind, class detail and
    /// generation presence before delegating to the shared core.
    /// </summary>
    internal SaveResult SendSaveAfterVerifyDeferredJournal(
        SettingsSnapshot original,
        IReadOnlyList<ExpectedPersistedValue> visibleExpected,
        IReadOnlyList<ExpectedPersistedValue> persistedIntent,
        DeferredTrialJournalEntry restoreResult,
        string expectedPlanHash,
        FieldId expectedField,
        int expectedIndex,
        long expectedIntentValue,
        string expectedClass)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(visibleExpected);
        ArgumentNullException.ThrowIfNull(persistedIntent);
        ArgumentNullException.ThrowIfNull(restoreResult);
        // Fix1 A3: the journal record binds the exact transition, result class and
        // visible shape — an arbitrary intent or a mismatched class is refused
        // here at the Save boundary, not only in the calling operation.
        bool classShapeOk = expectedClass == "applied"
            ? visibleExpected.Count == 0
            : expectedClass == "deferred"
                && visibleExpected.Count == 1
                && ((visibleExpected[0].Field == expectedField
                        && visibleExpected[0].Index == expectedIndex
                        && visibleExpected[0].Value != expectedIntentValue)
                    // Light L-D proxy shape: visible PinMode[8]=7 while intent is 0.
                    || (expectedField == FieldId.ResetCenterOnZ0
                        && visibleExpected[0].Field == FieldId.PinMode
                        && visibleExpected[0].Index == 8
                        && visibleExpected[0].Value == 7
                        && expectedIntentValue == 0));
        bool bound = restoreResult.Kind == "RESULT_RESTORE"
            && string.Equals(restoreResult.PlanHash, expectedPlanHash, StringComparison.OrdinalIgnoreCase)
            && restoreResult.Detail == $"class={expectedClass}"
            && Guid.TryParse(restoreResult.Generation, out Guid restoreGeneration)
            && restoreGeneration != Guid.Empty
            && original.DeviceSerialFingerprint is { Length: > 0 }
            && original.DeviceIdFingerprint is { Length: > 0 }
            && persistedIntent.Count == 1
            && ((persistedIntent[0].Field == expectedField
                    && persistedIntent[0].Index == expectedIndex
                    && persistedIntent[0].Value == expectedIntentValue)
                || (expectedField == FieldId.ResetCenterOnZ0
                    && persistedIntent[0].Field == FieldId.PinMode
                    && persistedIntent[0].Index == 8
                    && persistedIntent[0].Value == (expectedIntentValue == 1 ? 7 : 0)))
            && classShapeOk;
        if (!bound)
        {
            return new SaveResult(SaveOutcome.Denied, null, null,
                "deferred resume Save refused: journal RESULT_RESTORE does not bind this exact intent/class/plan; nothing sent");
        }

        return SendSaveAfterVerifyCore(original, visibleExpected, persistedIntent);
    }

    private SaveResult SendSaveAfterVerifyCore(
        SettingsSnapshot original,
        IReadOnlyList<ExpectedPersistedValue> expected,
        IReadOnlyList<ExpectedPersistedValue> persistedIntent)
    {
        ChannelOperationGate gate = ChannelOperationGate.For(_channel);
        if (!gate.TryAcquire())
        {
            return new SaveResult(SaveOutcome.Busy, null, null,
                "another settings operation is in progress; Save rejected as Busy");
        }

        try
        {
            return SendSaveAfterVerifySetCore(original, expected, persistedIntent);
        }
        finally
        {
            gate.Release();
        }
    }

    private SaveResult SendSaveAfterVerifySetCore(
        SettingsSnapshot original,
        IReadOnlyList<ExpectedPersistedValue> expected,
        IReadOnlyList<ExpectedPersistedValue> persistedIntent,
        Func<bool>? armBeforeSend = null)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(persistedIntent);
        SaveResult Result(SaveOutcome outcome, long? observed, string detail)
            => new(outcome, null, observed, detail);

        if (persistedIntent.Count == 0
            || persistedIntent.GroupBy(e => (e.Field, e.Index)).Any(g => g.Count() > 1)
            || expected.GroupBy(e => (e.Field, e.Index)).Any(g => g.Count() > 1))
        {
            return Result(SaveOutcome.Denied, null, "expected persisted set must be non-empty with unique field/index entries");
        }

        try
        {
            ProcessWriteLockout.ThrowIfLatched();
        }
        catch (WriteLockoutException ex)
        {
            return Result(SaveOutcome.LockedOut, null, $"write lockout latched ({ex.Reason})");
        }

        if (_channel.HasTerminalDisconnect || !_channel.IsConnected)
        {
            return Result(SaveOutcome.Disconnected, null, "channel disconnected before Save");
        }

        SettingsSnapshot fresh;
        try
        {
            fresh = CaptureSnapshot();
        }
        catch (Exception ex)
        {
            return MapFailure(ex, "capture before Save (set)", null);
        }

        if (!SameIdentity(original, fresh))
        {
            return Result(SaveOutcome.IdentityMismatch, null, "device fingerprints do not match the snapshot");
        }

        if (fresh.CompatibilityId != original.CompatibilityId)
        {
            return Result(SaveOutcome.IncompatibleSnapshot, null, "firmware/license compatibility changed since snapshot");
        }

        foreach (ExpectedPersistedValue e in expected)
        {
            if (fresh.GetValue(e.Field, e.Index) != e.Value)
            {
                return Result(SaveOutcome.UnexpectedSettingsDiff, fresh.GetValue(e.Field, e.Index),
                    $"live {e.Field}[{e.Index}] is not the expected pre-Save value {e.Value}");
            }
        }

        if (!DiffMatchesExpected(original, fresh, expected))
        {
            return Result(SaveOutcome.UnexpectedSettingsDiff, null,
                "live settings do not match the expected pre-Save state (diff differs from expected set)");
        }

        try
        {
            ProcessWriteLockout.ThrowIfLatched();
        }
        catch (WriteLockoutException ex)
        {
            return Result(SaveOutcome.LockedOut, null, $"write lockout latched ({ex.Reason})");
        }

        if (_channel.HasTerminalDisconnect || !_channel.IsConnected)
        {
            return Result(SaveOutcome.Disconnected, null, "channel disconnected before Save send");
        }

        var authorization = new SaveAuthorization(_channel, _channel.SessionGeneration, ComputeExpectedSetHash(persistedIntent));
        if (armBeforeSend is not null && !armBeforeSend())
        {
            return Result(SaveOutcome.Disconnected, null, "connection/state changed before Save send");
        }
        try
        {
            _channel.SendSaveReport(BuildSaveReport(), authorization);
        }
        catch (ReportRefusedException ex)
        {
            // Pre-send boundary refusal (nothing reached the stream): Denied,
            // not an undefined post-send outcome; no lockout latch.
            return Result(SaveOutcome.Denied, null, $"channel refused Save before send ({ex.GetType().Name})");
        }
        catch (Exception ex)
        {
            return MapFailure(ex, "Save send (set)", null);
        }

        return Result(SaveOutcome.SaveSent, null, "Save physically sent; persistence unconfirmed until post-power-cycle verification");
    }

    /// <summary>
    /// Generalized post-power-cycle verification (E8.5.1 R6). Calling this method does
    /// not by itself prove a physical power cycle occurred — attestation belongs to
    /// the caller's E8.5.3 procedure (F-6). Identity and
    /// compatibility must match the original snapshot, every expected value must
    /// be present, and the full diff must equal exactly the expected set.
    /// Criteria are identical in strictness to the Static-only verification.
    /// </summary>
    public SaveResult VerifySavedAfterPowerCycle(
        SettingsSnapshot original, IReadOnlyList<ExpectedPersistedValue> expected)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(expected);
        SaveResult Result(SaveOutcome outcome, string detail)
            => new(outcome, null, null, detail);

        if (expected.Count == 0
            || expected.GroupBy(e => (e.Field, e.Index)).Any(g => g.Count() > 1))
        {
            return Result(SaveOutcome.Unconfirmed, "expected persisted set must be non-empty with unique field/index entries");
        }

        SettingsSnapshot fresh;
        try
        {
            fresh = CaptureSnapshot();
        }
        catch (Exception ex)
        {
            return MapFailure(ex, "post-power-cycle capture (set)", null);
        }

        foreach (ExpectedPersistedValue e in expected)
        {
            if (fresh.GetValue(e.Field, e.Index) != e.Value)
            {
                return Result(SaveOutcome.Unconfirmed,
                    $"observed {e.Field}[{e.Index}] {fresh.GetValue(e.Field, e.Index)} != expected persisted {e.Value}");
            }
        }

        if (!SameIdentity(original, fresh))
        {
            return Result(SaveOutcome.Unconfirmed, "device fingerprints do not match the snapshot after power cycle");
        }

        if (fresh.CompatibilityId != original.CompatibilityId)
        {
            return Result(SaveOutcome.Unconfirmed, "firmware/license compatibility changed after power cycle");
        }

        return DiffMatchesExpected(original, fresh, expected)
            ? Result(SaveOutcome.Verified, "persisted set and all other settings match expectations after power cycle")
            : Result(SaveOutcome.Unconfirmed, "post-power-cycle diff does not equal the expected persisted set");
    }

    private static bool DiffMatchesExpected(
        SettingsSnapshot original, SettingsSnapshot fresh, IReadOnlyList<ExpectedPersistedValue> expected)
    {
        var diff = SettingsDiffer.Diff(original, fresh);
        var expectedDiff = expected
            .Where(e => original.GetValue(e.Field, e.Index) != e.Value)
            .ToList();
        if (diff.Count != expectedDiff.Count)
        {
            return false;
        }

        return diff.All(d => expectedDiff.Any(e =>
            e.Field == d.Field && e.Index == d.Index && d.TargetValue == e.Value));
    }

    private static string ComputeExpectedSetHash(IEnumerable<ExpectedPersistedValue> expected)
        => string.Join(";", expected
            .OrderBy(e => (byte)e.Field).ThenBy(e => e.Index)
            .Select(e => $"{(byte)e.Field}:{e.Index}={e.Value}"));

    private static bool SameIdentity(SettingsSnapshot expected, SettingsSnapshot actual)
        => expected.DeviceSerialFingerprint is not null
           && string.Equals(expected.DeviceSerialFingerprint, actual.DeviceSerialFingerprint, StringComparison.Ordinal)
           && string.Equals(expected.DeviceIdFingerprint, actual.DeviceIdFingerprint, StringComparison.Ordinal);

    private SaveResult MapFailure(Exception ex, string phase, long? expectedStatic)
    {
        if (ex is WriteLockoutException lockout)
            return new SaveResult(SaveOutcome.LockedOut, expectedStatic, null, $"write lockout latched ({lockout.Reason}) during {phase}");
        if (_channel.HasTerminalDisconnect || !_channel.IsConnected)
            return new SaveResult(SaveOutcome.Disconnected, expectedStatic, null, $"channel disconnected during {phase} ({ex.GetType().Name})");
        // A fault during/around the physical send leaves persistence undefined.
        return new SaveResult(SaveOutcome.Unconfirmed, expectedStatic, null, $"{phase} failed: {ex.GetType().Name}");
    }
}
