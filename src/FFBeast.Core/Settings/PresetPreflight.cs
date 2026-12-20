using FFBeast.Core.Protocol;

namespace FFBeast.Core.Settings;

/// <summary>Per-field preflight classification for a preset application (E9).</summary>
public enum PresetFieldKind
{
    /// <summary>Field not present in the preset.</summary>
    Absent,
    /// <summary>Present, applicable, and the effective target already equals the device value.</summary>
    NoChange,
    /// <summary>Present, applicable, and a write is required (admitted, Immediate).</summary>
    Write,
    /// <summary>Present but unavailable on the current license/tuple (or unknown there).
    /// Expected and non-blocking; journaled as information, never as an error.</summary>
    SkipUnavailable,
    /// <summary>Present and applicable, but the change is not admissible (unknown current
    /// value of an applicable field, candidate-only proof, unknown tuple, …).
    /// Blocks the whole application before any packet is sent.</summary>
    Blocked,
    /// <summary>E4: PowerLimit only — present and differing, but deliberately
    /// excluded from this application by the user's explicit choice ("keep
    /// current") before any write. Never written, never blocks the rest, and
    /// (while differing) the preset does not count as matching.</summary>
    ExcludedByUser,
}

/// <summary>Preflight verdict for one preset-universe field. <see cref="Detail"/> is a
/// safe token for diagnostics/UI mapping ("clamped", "license-unavailable",
/// "unknown-current", a <see cref="WriteDenyReason"/> name, …) — never device data.</summary>
public sealed record PresetFieldDecision(
    FieldId Field,
    long? StoredTarget,
    long? EffectiveTarget,
    long? CurrentValue,
    PresetFieldKind Kind,
    WriteDenyReason? DenyReason,
    string Detail);

/// <summary>Full preflight outcome over all 13 preset fields (absent fields included
/// as <see cref="PresetFieldKind.Absent"/> for compare displays).</summary>
public sealed class PresetPreflightResult
{
    internal PresetPreflightResult(IReadOnlyList<PresetFieldDecision> fields)
    {
        Fields = fields;
        WriteOperations = fields
            .Where(f => f.Kind == PresetFieldKind.Write)
            .Select(f => new GroupWriteOperation(f.Field, 0, f.CurrentValue!.Value, f.EffectiveTarget!.Value))
            .ToList();
    }

    public IReadOnlyList<PresetFieldDecision> Fields { get; }

    /// <summary>Ordered writes for <c>SettingsWriter.ExecuteGroup</c> (preset order,
    /// PowerLimit last by construction of the field set).</summary>
    public IReadOnlyList<GroupWriteOperation> WriteOperations { get; }

    /// <summary>True when no field is <see cref="PresetFieldKind.Blocked"/>.</summary>
    public bool CanApply => BlockedCount == 0;

    /// <summary>Current device state already matches the preset's applicable values:
    /// at least one applicable field, no pending writes, nothing blocked. Absent and
    /// license-unavailable fields do not affect the verdict; MotionRange compares by
    /// its clamped effective value. E4: a user-excluded differing PowerLimit also
    /// keeps the verdict false — the preset as stored is not fully matched.</summary>
    public bool IsMatch => ApplicableCount > 0 && WriteCount == 0 && BlockedCount == 0 && ExcludedByUserCount == 0;

    public int ApplicableCount => Fields.Count(f => f.Kind is PresetFieldKind.Write or PresetFieldKind.NoChange);
    public int WriteCount => Fields.Count(f => f.Kind == PresetFieldKind.Write);
    public int NoChangeCount => Fields.Count(f => f.Kind == PresetFieldKind.NoChange);
    public int BlockedCount => Fields.Count(f => f.Kind == PresetFieldKind.Blocked);
    public int ExcludedByUserCount => Fields.Count(f => f.Kind == PresetFieldKind.ExcludedByUser);
    public int SkippedCount => Fields.Count(f => f.Kind == PresetFieldKind.SkipUnavailable);
    public int AbsentCount => Fields.Count(f => f.Kind == PresetFieldKind.Absent);

    /// <summary>True when a present MotionRange target exceeds the current license
    /// maximum and was clamped for application (stored preset value unchanged).</summary>
    public bool MotionRangeClamped => Fields.Any(f =>
        f.Field == FieldId.MotionRange && f.StoredTarget is { } stored && f.EffectiveTarget is { } effective && stored != effective);
}

/// <summary>Outcome of a preset application attempt at session level.</summary>
public enum PresetApplyOutcome
{
    /// <summary>All required writes applied and verified by read-back.</summary>
    Applied,
    /// <summary>Nothing to write: every applicable preset value already matches
    /// (or every present field is license-unavailable). Zero packets.</summary>
    NoChanges,
    /// <summary>Preflight blocked at least one applicable change; zero packets sent.</summary>
    PreflightDenied,
    /// <summary>Part of the writes applied and verified, then stopped at a failure.
    /// No automatic rollback; the session snapshot shows the actual device state.</summary>
    PartiallyApplied,
    /// <summary>Execution was attempted but no write verified (first-field denial,
    /// stale snapshot, Busy, …).</summary>
    Failed,
    Disconnected,
    DeviceChanged,
}

/// <summary>Result of <c>FFBeastSession.TryApplyPreset</c>. <paramref name="Detail"/> carries
/// only safe tokens (outcome/reason names), never payloads or identifiers.</summary>
public sealed record PresetApplyResult(
    PresetApplyOutcome Outcome,
    PresetPreflightResult? Preflight,
    IReadOnlyList<SettingsWriteResult> Results,
    string Detail);

/// <summary>
/// Pure preflight for applying a preset to a confirmed snapshot (E9, owner decisions
/// 2026-12-12). Only fields present in the preset and available on the current
/// license/tuple are considered for writing; absent and license-unavailable fields
/// are skipped without error. A blocked applicable change (unknown current value of
/// an applicable field, candidate-only proof, unknown firmware tuple, …) blocks the
/// whole application. MotionRange is clamped to the license maximum for the
/// application only (Light 1080 / PRO 2700); the stored preset value is untouched.
/// No HID access — evaluation only.
/// </summary>
public static class PresetPreflight
{
    /// <summary>License ceiling applied to a stored MotionRange target at apply time.
    /// The 180 minimum is guaranteed by preset/file validation (catalog range).</summary>
    public static long EffectiveMotionRange(long storedTarget, bool isRegistered)
        => Math.Min(storedTarget, isRegistered ? 2700 : 1080);

    /// <param name="includePowerLimit">E4: false excludes PowerLimit from this
    /// evaluation's writes (user chose "keep current" before any write; the
    /// stored preset is never mutated). Exclusion applies regardless of
    /// admission or unknown-current classification — an excluded differing
    /// PowerLimit never blocks the rest. Defaults to true so every existing
    /// caller keeps its previous behavior.</param>
    public static PresetPreflightResult Evaluate(
        SettingsSnapshot snapshot,
        DevicePreset preset,
        FirmwareCompatibility compatibility,
        bool includePowerLimit = true)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(compatibility);

        var decisions = new List<PresetFieldDecision>(PresetFieldSet.All.Length);
        foreach (FieldId field in PresetFieldSet.All)
        {
            long? current = snapshot.GetValue(field, 0);
            long? stored = preset.GetValue(field);
            if (stored is null)
            {
                decisions.Add(new PresetFieldDecision(field, null, null, current, PresetFieldKind.Absent, null, ""));
                continue;
            }

            long effective = field == FieldId.MotionRange
                ? EffectiveMotionRange(stored.Value, snapshot.IsRegistered)
                : stored.Value;
            bool clamped = effective != stored.Value;

            // E4: an explicitly kept PowerLimit is excluded wholesale — it is
            // never written, never blocks the rest, and (current null counts
            // as differing) reports ExcludedByUser so reporting stays honest.
            // An equal PowerLimit falls through to the normal NoChange path.
            if (!includePowerLimit && field == FieldId.PowerLimit && current != effective)
            {
                decisions.Add(new PresetFieldDecision(field, stored, effective, current,
                    PresetFieldKind.ExcludedByUser, null, "excluded-by-user"));
                continue;
            }

            if (current is null)
            {
                WriteDecision verdict = compatibility.Evaluate(field, snapshot.Firmware, snapshot.IsRegistered, 0, effective);
                // E12.3: an attemptable field with unknown current value blocks the
                // same way an admitted one does (no from-value to verify against);
                // license-denied fields stay expected skips.
                decisions.Add(verdict.IsAdmitted || verdict.IsAttemptable
                    ? new PresetFieldDecision(field, stored, effective, null, PresetFieldKind.Blocked, null, "unknown-current")
                    : new PresetFieldDecision(field, stored, effective, null, PresetFieldKind.SkipUnavailable, verdict.Reason, "license-unavailable"));
                continue;
            }

            if (current.Value == effective)
            {
                decisions.Add(new PresetFieldDecision(field, stored, effective, current, PresetFieldKind.NoChange, null, clamped ? "clamped" : ""));
                continue;
            }

            WriteDecision decision = compatibility.Evaluate(field, snapshot.Firmware, snapshot.IsRegistered, 0, effective);
            FieldApplyMode mode = compatibility.GetApplyMode(field, snapshot.Firmware, snapshot.IsRegistered);
            // E12.3: an attemptable Immediate field is written like an admitted
            // one; the group stops at the first not-applied result and the
            // snapshot afterwards shows the controller's actual values.
            if ((decision.IsAdmitted || decision.IsAttemptable) && mode == FieldApplyMode.Immediate)
            {
                decisions.Add(new PresetFieldDecision(field, stored, effective, current, PresetFieldKind.Write, null, clamped ? "clamped" : ""));
            }
            else if (decision.Reason is WriteDenyReason.NotRegisteredLightPolicy or WriteDenyReason.DynamicDampeningNotConfirmedForRelease)
            {
                decisions.Add(new PresetFieldDecision(field, stored, effective, current, PresetFieldKind.SkipUnavailable, decision.Reason, "license-unavailable"));
            }
            else
            {
                string detail = decision.Kind == WriteDecisionKind.ResearchCandidate
                    ? "candidate-not-admitted"
                    : decision.IsAttemptable
                        ? "attempt-not-admitted"
                        : decision.IsAdmitted
                            ? "mode-not-immediate"
                            : decision.Reason.ToString();
                decisions.Add(new PresetFieldDecision(field, stored, effective, current, PresetFieldKind.Blocked, decision.Reason, detail));
            }
        }

        return new PresetPreflightResult(decisions);
    }
}
