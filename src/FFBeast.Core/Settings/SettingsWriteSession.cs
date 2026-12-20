using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Settings;

/// <summary>Outcome of one protected write-and-verify operation. Failures are terminal for that call: no retry, no automatic rollback.</summary>
public enum SettingsWriteOutcome
{
    AppliedVerified,
    Denied,
    StaleSnapshot,
    IncompatibleSnapshot,
    ReadbackMismatch,
    OtherFieldsChanged,
    IoFailed,
    LockedOut,
    Disconnected,
    /// <summary>This session already produced a terminal post-send failure; no further writes in this trial session.</summary>
    TrialTerminated,
    /// <summary>Another settings operation is currently executing; concurrent operations are rejected, never queued (E8.5.1 R2).</summary>
    Busy,
    /// <summary>Connection generation changed during the operation; the prepared write was invalidated before send (E8.5.1 R1).</summary>
    DeviceChanged,
    /// <summary>Required D06 confirmation was denied, unavailable, or invalidated by a state change (E8.5.1 R5).</summary>
    ConfirmationDenied,
    /// <summary>A nonstandard-for-the-reference value is present in the target array; conservative block until TGT-IDX/TGT-PIN closure (E8.5.1 R4).</summary>
    NonstandardSiblingValue,
    /// <summary>Deferred application observed inside a protected deferred operation only (E8.5.3 §6):
    /// the packet was sent, physical release is confirmed, and read-back equals the expected
    /// pre-write value by design. Never produced by ordinary write paths.</summary>
    DeferredNotApplied,
    /// <summary>E8.6 Light CalibrationSpeed unproven attempt only: packet sent, read-back
    /// equals the from-value, no other field changed; the controller did not apply the
    /// value on this firmware. Non-terminal by design for this scoped attempt.</summary>
    NotAppliedByController,
}

/// <summary>One owner-approved transition for a write session: exact field/index/from/to and direction (write vs separately authorized restore).</summary>
public readonly record struct AuthorizedWriteTransition(FieldId Field, int Index, long From, long To, bool IsRestore);

/// <summary>
/// Closed set of transition profiles a trial session may run. Callers cannot inject
/// arbitrary transitions: the profile selects a hardcoded, owner-approved set —
/// E6 static-dampening trial or E7a PGain trial. Unknown enum values are refused.
/// In E8.5.1 a profile is executed through the single generalized
/// <see cref="SettingsWriter"/> pipeline as a limited trial admission (decision 1.3):
/// there is no second, trial-only write implementation.
/// </summary>
public enum WriteTransitionProfile
{
    E6Static,
    E7aPGain,
}

/// <summary>Result of a single-field write-and-verify. Detail carries only safe tokens (field/policy/exception type names), never payloads or identifiers.</summary>
public sealed record SettingsWriteResult(
    SettingsWriteOutcome Outcome,
    FieldId Field,
    int Index,
    long? ExpectedBefore,
    long? TargetValue,
    long? ReadbackValue,
    string Detail);

/// <summary>
/// Trial facade over the single generalized <see cref="SettingsWriter"/> pipeline
/// (E8.5.1 decision 1.3). The profile's exact transitions become a limited
/// <see cref="TrialAdmission"/> bound to the proven bench tuple (1,26,1,1) PRO;
/// all guards, the one-time channel-bound authorization, single-send, read-back
/// and no-other-change verification are the shared writer's. Save (0x02) is
/// never sent here. All blocking channel calls must be dispatched off the UI
/// thread by the caller.
/// </summary>
public sealed class SettingsWriteSession
{
    private readonly SettingsWriter _writer;

    /// <summary>E6 first-trial transitions: StaticDampeningStrength write 2→3 and separately authorized restore 3→2.</summary>
    internal static IReadOnlyCollection<AuthorizedWriteTransition> E6StaticTransitions => new[]
    {
        new AuthorizedWriteTransition(FieldId.StaticDampeningStrength, 0, 2, 3, IsRestore: false),
        new AuthorizedWriteTransition(FieldId.StaticDampeningStrength, 0, 3, 2, IsRestore: true),
    };

    /// <summary>E7a first-trial transitions: PGain write 10→11 and separately authorized restore 11→10. IGain has no transition.</summary>
    internal static IReadOnlyCollection<AuthorizedWriteTransition> E7aPGainTransitions => new[]
    {
        new AuthorizedWriteTransition(FieldId.PGain, 0, 10, 11, IsRestore: false),
        new AuthorizedWriteTransition(FieldId.PGain, 0, 11, 10, IsRestore: true),
    };

    /// <param name="confirmation">E5: optional confirmation provider forwarded
    /// to the writer. Default null keeps the writer fail-closed for
    /// confirmation-required fields (PGain in the E7a profile); explicit bench
    /// callers that already obtained operator consent pass their own.</param>
    public SettingsWriteSession(
        IFFBeastChannel channel,
        FirmwareCompatibility compatibility,
        WriteTransitionProfile profile,
        ISettingsConfirmation? confirmation = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(compatibility);
        var trial = profile switch
        {
            WriteTransitionProfile.E6Static => new TrialAdmission(
                "E6Static", new FirmwareVersion(1, 26, 1, 1), true, E6StaticTransitions),
            WriteTransitionProfile.E7aPGain => new TrialAdmission(
                "E7aPGain", new FirmwareVersion(1, 26, 1, 1), true, E7aPGainTransitions),
            _ => throw new ArgumentOutOfRangeException(nameof(profile), profile, "Unknown write transition profile; refusing to construct a write session."),
        };
        _writer = new SettingsWriter(channel, compatibility, trial, confirmation);
    }

    /// <summary>Captures a full settings snapshot (license tuple/flag + four settings groups) via the channel.</summary>
    public SettingsSnapshot CaptureSnapshot() => _writer.CaptureSnapshot();

    /// <summary>
    /// Writes one approved field to <paramref name="targetValue"/> and verifies it by read-back,
    /// provided the device still matches <paramref name="expectedCurrent"/> for that field.
    /// </summary>
    public SettingsWriteResult WriteFieldAndVerify(
        SettingsSnapshot expectedCurrent, FieldId field, int index, long targetValue)
        => _writer.WriteFieldAndVerify(expectedCurrent, field, index, targetValue);

    /// <summary>
    /// Restores a field to its original value. This is an explicit, separate operation
    /// (own stale/policy/send/read-back guards) — never invoked automatically on failure.
    /// </summary>
    public SettingsWriteResult RestoreFieldAndVerify(
        SettingsSnapshot currentBeforeRestore, FieldId field, int index, long originalValue)
        => _writer.RestoreFieldAndVerify(currentBeforeRestore, field, index, originalValue);
}
