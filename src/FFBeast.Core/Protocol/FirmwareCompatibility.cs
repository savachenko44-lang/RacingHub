namespace FFBeast.Core.Protocol;

public enum WriteDenyReason
{
    None,
    DenyAlwaysField,
    EngineeringGatePending,
    UnknownFirmwareTuple,
    NotRegisteredLightPolicy,
    FieldNotYetInFirmware,
    DynamicDampeningNotConfirmedForRelease,
    MotionRangeOver1080RequiresPro2611,
    SemanticRangeNotConfirmed,
    UnknownField,
    InvalidProposedValue,
}

/// <summary>
/// Decision kind, structurally separating research candidacy from actual write admission (H-01):
/// <see cref="ResearchCandidate"/> means static catalog conditions pass for investigation;
/// only <see cref="WriteAdmitted"/> (exact-tuple, per-field trusted proof + concrete valid
/// index/value) may ever feed a write path. In E1 no production proof can be created
/// (see <see cref="WriteProof"/>), so admission is unreachable outside tests.
/// </summary>
public enum WriteDecisionKind
{
    Denied,
    ResearchCandidate,
    WriteAdmitted,
    /// <summary>E8.6 CalibrationSpeed Light exception (pinned to (1,26,1,1)+Light):
    /// a user attempt is allowed without any proof claim; the controller may not
    /// apply it on this firmware. Never returned for other fields/tuples/licenses.</summary>
    UnprovenAttempt,
}

/// <summary>How a field value takes effect after a user write (E8.6 UI/Core).</summary>
public enum FieldApplyMode
{
    /// <summary>Value applies immediately (read-back equals target).</summary>
    Immediate,
    /// <summary>Value applies only after Save (0x02) and the reboot it initiates.</summary>
    AfterSaveReboot,
    /// <summary>Light CalibrationSpeed attempt on (1,26,1,1): may be ignored by the controller.</summary>
    UnprovenAttempt,
    /// <summary>No proven application semantics for this field/license here.</summary>
    Unknown,
}

public readonly record struct WriteDecision(WriteDecisionKind Kind, WriteDenyReason Reason)
{
    public bool IsCandidate => Kind == WriteDecisionKind.ResearchCandidate;
    public bool IsAdmitted => Kind == WriteDecisionKind.WriteAdmitted;
    public bool IsAttemptable => Kind == WriteDecisionKind.UnprovenAttempt;

    public static WriteDecision Denied(WriteDenyReason reason) => new(WriteDecisionKind.Denied, reason);
    public static WriteDecision Candidate => new(WriteDecisionKind.ResearchCandidate, WriteDenyReason.None);
    public static WriteDecision Admitted => new(WriteDecisionKind.WriteAdmitted, WriteDenyReason.None);
    public static WriteDecision Attempt => new(WriteDecisionKind.UnprovenAttempt, WriteDenyReason.None);
}

/// <summary>
/// Per-field write proof for one exact firmware tuple and license state.
/// Construction is internal to FFBeast.Core (tests access it via InternalsVisibleTo):
/// production code outside Core cannot fabricate a proof, and until the E5–E7 bench gates
/// no Core code path creates one either. EvidenceSource must cite the confirming
/// observation (E5–E7 protocol record) - arbitrary strings from untrusted callers
/// can never reach this type.
/// </summary>
public sealed class WriteProof
{
    internal WriteProof(FieldId field, FirmwareVersion tuple, bool wasRegistered, string evidenceSource)
    {
        Field = field;
        Tuple = tuple;
        WasRegistered = wasRegistered;
        EvidenceSource = evidenceSource;
    }

    public FieldId Field { get; }
    public FirmwareVersion Tuple { get; }
    public bool WasRegistered { get; }
    public string EvidenceSource { get; }

    public bool Matches(FieldId field, FirmwareVersion version, bool isRegistered)
        => Field == field && Tuple.Equals(version) && WasRegistered == isRegistered
           && !string.IsNullOrWhiteSpace(EvidenceSource);
}

/// <summary>
/// Firmware/license write policy from FIRMWARE_COMPATIBILITY.md.
/// Evaluation is by canonical <see cref="FieldId"/> only: caller-supplied descriptors are not trusted (M-02).
/// The public constructor accepts no proofs, so production instances can never reach WriteAdmitted in E1;
/// the proof-accepting constructor is internal (tests only, via InternalsVisibleTo).
/// </summary>
public sealed class FirmwareCompatibility
{
    private readonly HashSet<FirmwareVersion> _knownTuples;
    private readonly Settings.ProofRegistry _registry;

    public FirmwareCompatibility(IEnumerable<FirmwareVersion>? knownTuples = null)
        : this(knownTuples, Settings.ProofRegistry.Baseline)
    {
    }

    internal FirmwareCompatibility(
        IEnumerable<FirmwareVersion>? knownTuples,
        IEnumerable<WriteProof>? proofs)
        : this(knownTuples, Settings.ProofRegistry.FromLegacyProofs(proofs ?? []))
    {
    }

    internal FirmwareCompatibility(
        IEnumerable<FirmwareVersion>? knownTuples,
        Settings.ProofRegistry registry)
    {
        _knownTuples = knownTuples is null ? [] : [.. knownTuples];
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    /// <summary>The proof registry consulted by this policy instance (baseline = E6/E7b exact transitions).</summary>
    internal Settings.ProofRegistry Registry => _registry;

    public bool IsKnownTuple(FirmwareVersion version) => _knownTuples.Contains(version);

    /// <summary>
    /// Hardware-confirmed READ semantics for DynamicDampeningStrength: exact tuple
    /// (1, 26, 1, 1) with PRO registration only. Confirmed 2026-12-09 on the real
    /// base: RAW offset 14 bytes 0C 00 decode to 12, matching the official
    /// configurator's visual 12% (see PROTOCOL_SPEC / E6_ADMISSION_PLAN П3).
    /// This confirms reading only — writing remains denied without a per-tuple proof.
    /// Every other tuple/license state stays unconfirmed (value unknown).
    /// </summary>
    public static bool IsDynamicDampeningReadConfirmed(FirmwareVersion version, bool isRegistered)
        => isRegistered && version == new FirmwareVersion(1, 26, 1, 1);

    /// <summary>
    /// The single hardware-verified firmware tuple+license state for bench trials:
    /// exact (1, 26, 1, 1) with PRO registration. Hardcoded by design — bench
    /// tools must refuse every other tuple/state instead of deriving trust from a
    /// loaded snapshot or fresh capture.
    /// </summary>
    public static bool IsVerifiedProTuple(FirmwareVersion version, bool isRegistered)
        => isRegistered && version == new FirmwareVersion(1, 26, 1, 1);

    /// <summary>Tuple whose write/read mechanisms are hardware-proven on either
    /// license (E8.5.2/E8.5.3). Display/diagnostic classification only — admission
    /// still goes through <see cref="Evaluate"/> per field. (E8.6 fix for the
    /// Diagnostics page previously misusing the PRO-only DynamicDampening
    /// read-confirmation predicate as the general compatibility status.)</summary>
    public static bool IsHardwareProvenTuple(FirmwareVersion version)
        => version.Equals(new FirmwareVersion(1, 26, 1, 1));

    /// <summary>
    /// Evaluates candidacy/admission for a field. A concrete <paramref name="index"/> and
    /// <paramref name="proposedValue"/> are required for admission: a proof alone never admits
    /// a missing or invalid value. Without them the result can be at most ResearchCandidate.
    /// </summary>
    public WriteDecision Evaluate(FieldId id, FirmwareVersion version, bool isRegistered, int? index = null, long? proposedValue = null)
    {
        if (!FieldCatalog.TryGet(id, out var field) || field is null)
            return WriteDecision.Denied(WriteDenyReason.UnknownField);

        if (field.License == LicenseRequirement.DenyAlways)
            return WriteDecision.Denied(WriteDenyReason.DenyAlwaysField);

        if (!IsKnownTuple(version))
            return WriteDecision.Denied(WriteDenyReason.UnknownFirmwareTuple);

        bool hasFieldProof = _registry.HasFieldProof(field.Id, version, isRegistered);
        bool hasValueProof = index is not null && proposedValue is not null
            && _registry.HasValueProof(field.Id, version, isRegistered, index.Value, proposedValue.Value);

        if (field.Id == FieldId.DynamicDampeningStrength && !hasFieldProof)
        {
            // Sources conflict even for RC.26.1.1 (E8.5.0 Q6), so the field stays
            // write-denied until a per-tuple bench proof exists in the registry.
            return WriteDecision.Denied(WriteDenyReason.DynamicDampeningNotConfirmedForRelease);
        }

        // MotionRange policy (E8.5.0 R-01, updated E8.6 PRO ranges): values over
        // 1080 are never admitted for Light (owner-approved Light cap 1080); for
        // PRO the owner-approved 180-2700 RangeAdmission (2700 read back after
        // Save in the shipped Setup, 2026-12-12) is the value proof below, so
        // >1080 admits only inside that range on the proven tuple.
        if (field.Id == FieldId.MotionRange && proposedValue is > 1080 && !isRegistered)
            return WriteDecision.Denied(WriteDenyReason.MotionRangeOver1080RequiresPro2611);

        // E8.6 Light CalibrationSpeed exception (pinned RC.26.1.1 Light only):
        // the user may attempt a write in the catalog percent range; no proof is
        // claimed and the controller is known to ignore it on this firmware.
        // The writer classifies a from-value read-back as a non-terminal
        // NotAppliedByController outcome for this attempt only.
        if (field.Id == FieldId.CalibrationSpeed && !isRegistered
            && version.Equals(new FirmwareVersion(1, 26, 1, 1))
            && index == 0 && proposedValue is >= 0 and <= 100)
            return WriteDecision.Attempt;

        // Light admission is proof-based (target policy, E8.5.1): without a
        // Light-scoped proof entry the verdict is the current Light policy denial.
        // A future Light proof entry would pass this gate by exact tuple+license match.
        if (!isRegistered && !hasFieldProof)
            return WriteDecision.Denied(WriteDenyReason.NotRegisteredLightPolicy);

        if (version.Triplet < field.IntroducedIn)
            return WriteDecision.Denied(WriteDenyReason.FieldNotYetInFirmware);

        // An exact-transition proof is itself bench evidence for that concrete
        // transition, so it bypasses the catalog-range gate (validation below
        // still applies); a RangeAdmission proof does the same within its range.
        if (!field.HasConfirmedSemanticRange && !hasValueProof)
            return WriteDecision.Denied(WriteDenyReason.SemanticRangeNotConfirmed);

        if (!hasFieldProof)
            return WriteDecision.Candidate;

        // A proof admits only a concrete, validated (index, value) pair.
        if (index is null || proposedValue is null)
            return WriteDecision.Candidate;

        try
        {
            // E8.6: a proof-backed value (exact transition or range admission) for a
            // field without a catalog semantic range is wire-validated only; the
            // proof entry itself — not a fabricated catalog range — is the admission
            // source. Fields with a confirmed range keep full semantic validation.
            if (hasValueProof && !field.HasConfirmedSemanticRange)
                field.ValidateWireValue(index.Value, proposedValue.Value);
            else
                field.ValidateSemanticValue(index.Value, proposedValue.Value);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
        {
            return WriteDecision.Denied(WriteDenyReason.InvalidProposedValue);
        }

        // An exact-transition proof never admits other values of the same field.
        if (!hasValueProof)
            return WriteDecision.Candidate;

        return WriteDecision.Admitted;
    }

    /// <summary>True when a RangeAdmission (not merely an exact transition) covers
    /// this field on the exact tuple+license — the UI editability gate for sliders.</summary>
    public bool HasRangeAdmission(FieldId id, FirmwareVersion version, bool isRegistered)
        => _registry.HasRangeProof(id, version, isRegistered);

    /// <summary>Application semantics for a field on an exact tuple+license (E8.6):
    /// proof-backed fields are Immediate unless listed as deferred; the Light
    /// CalibrationSpeed attempt is reported distinctly. Never inferred from a
    /// read-back alone — classification comes from hardware-proven behaviour.</summary>
    public FieldApplyMode GetApplyMode(FieldId id, FirmwareVersion version, bool isRegistered)
    {
        if (id is FieldId.ForceEnabled or FieldId.ResetCenterOnZ0)
            return FieldApplyMode.AfterSaveReboot;
        // PRO PinMode is deferred-application (proven idx2 0<->1/7, E8.5.3 T1/T2);
        // in Light only the FieldId 41 Z0 path is proven, PinMode itself stays Unknown.
        if (id == FieldId.PinMode && isRegistered)
            return FieldApplyMode.AfterSaveReboot;
        if (id == FieldId.CalibrationSpeed && !isRegistered && version.Equals(new FirmwareVersion(1, 26, 1, 1)))
            return FieldApplyMode.UnprovenAttempt;
        if (_registry.HasFieldProof(id, version, isRegistered))
            return FieldApplyMode.Immediate;
        return FieldApplyMode.Unknown;
    }
}
