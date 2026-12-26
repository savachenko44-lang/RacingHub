namespace FFBeast.Core.Protocol;

public enum WriteDenyReason
{
    None,
    DenyAlwaysField,
    EngineeringGatePending,
    NotRegisteredLightPolicy,
    DynamicDampeningNotConfirmedForRelease,
    MotionRangeOver1080RequiresPro2611,
    SemanticRangeNotConfirmed,
    UnknownField,
    InvalidProposedValue,
}

/// <summary>
/// Decision kind, structurally separating research candidacy from actual write admission (H-01):
/// <see cref="ResearchCandidate"/> means static catalog conditions pass for investigation;
/// <see cref="WriteAdmitted"/> (bench-proven exact tuple, per-field trusted proof + concrete
/// valid index/value) feeds the product write path with proven semantics.
/// <see cref="UnprovenAttempt"/> (E12.3/D6) feeds the same write path under the same
/// value/transition rules on any firmware tuple, but no application is claimed:
/// the outcome is decided solely by read-back (applied / not applied / terminal).
/// </summary>
public enum WriteDecisionKind
{
    Denied,
    ResearchCandidate,
    WriteAdmitted,
    /// <summary>E12.3 attempt: catalog/license/value/transition rules pass, but no
    /// exact-tuple bench proof covers this tuple. The controller may or may not
    /// apply the value; read-back is the only verdict. Guards (stale snapshot,
    /// confirmation, lockout, other-fields-changed) apply unchanged.</summary>
    UnprovenAttempt,
}

/// <summary>How a field value takes effect after a user write (E8.6 UI/Core).</summary>
public enum FieldApplyMode
{
    /// <summary>Value applies immediately (read-back equals target).</summary>
    Immediate,
    /// <summary>Value applies only after Save (0x02) and the reboot it initiates.</summary>
    AfterSaveReboot,
    /// <summary>Attempt without exact-tuple proof (e.g. Light CalibrationSpeed):
    /// the controller may ignore the value; read-back decides.</summary>
    UnprovenAttempt,
    /// <summary>The field is not available for this license.</summary>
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
/// E12.3 (D6): admission no longer depends on the firmware version number. Field
/// availability is license-scoped (catalog + proof registry entries per license,
/// tuple-insensitive); exact-tuple bench proof upgrades an attempt to a proven
/// admission. The public constructor accepts no proofs; the proof-accepting
/// constructor is internal (tests/bench tools only, via InternalsVisibleTo).
/// </summary>
public sealed class FirmwareCompatibility
{
    private readonly Settings.ProofRegistry _registry;

    public FirmwareCompatibility()
        : this(Settings.ProofRegistry.Baseline)
    {
    }

    internal FirmwareCompatibility(IEnumerable<WriteProof>? proofs)
        : this(Settings.ProofRegistry.FromLegacyProofs(proofs ?? []))
    {
    }

    internal FirmwareCompatibility(Settings.ProofRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    /// <summary>The proof registry consulted by this policy instance (baseline = E6/E7b exact transitions).</summary>
    internal Settings.ProofRegistry Registry => _registry;

    /// <summary>
    /// The single hardware-verified firmware tuple+license state for bench trials:
    /// exact (1, 26, 1, 1) with PRO registration. Hardcoded by design — bench
    /// tools must refuse every other tuple/state instead of deriving trust from a
    /// loaded snapshot or fresh capture.
    /// </summary>
    public static bool IsVerifiedProTuple(FirmwareVersion version, bool isRegistered)
        => isRegistered && version == new FirmwareVersion(1, 26, 1, 1);

    /// <summary>
    /// Evaluates candidacy/admission/attempt for a field. A concrete <paramref name="index"/> and
    /// <paramref name="proposedValue"/> are required for admission or attempt: a proof alone never
    /// admits a missing or invalid value. Without them the result can be at most ResearchCandidate.
    /// The firmware <paramref name="version"/> never blocks by itself (E12.3/D6): it only selects
    /// proven admission (exact bench tuple) versus attempt (any other tuple, same rules).
    /// </summary>
    public WriteDecision Evaluate(FieldId id, FirmwareVersion version, bool isRegistered, int? index = null, long? proposedValue = null)
    {
        if (!FieldCatalog.TryGet(id, out var field) || field is null)
            return WriteDecision.Denied(WriteDenyReason.UnknownField);

        if (field.License == LicenseRequirement.DenyAlways)
            return WriteDecision.Denied(WriteDenyReason.DenyAlwaysField);

        // E12.3 (D6/R1): no firmware-version gate. The version selects only
        // proven admission (exact bench tuple below). Actual availability is
        // decided by catalog existence, license, allowed values and read-back.
        bool exactFieldProof = _registry.HasFieldProof(field.Id, version, isRegistered);
        bool exactValueProof = index is not null && proposedValue is not null
            && _registry.HasValueProof(field.Id, version, isRegistered, index.Value, proposedValue.Value);
        bool licFieldProof = _registry.HasFieldProofForLicense(field.Id, isRegistered);
        bool licValueProof = index is not null && proposedValue is not null
            && _registry.HasValueProofForLicense(field.Id, isRegistered, index.Value, proposedValue.Value);

        // DynamicDampening is a PRO field (Downloads RC.24.1.5): write-denied in
        // Light on every tuple; PRO follows the normal proof/attempt rules below.
        if (field.Id == FieldId.DynamicDampeningStrength && !isRegistered)
            return WriteDecision.Denied(WriteDenyReason.DynamicDampeningNotConfirmedForRelease);

        // MotionRange policy (E8.5.0 R-01, updated E8.6 PRO ranges): values over
        // 1080 are never admitted for Light (owner-approved Light cap 1080); for
        // PRO the owner-approved 180-2700 RangeAdmission is the value proof, so
        // >1080 is admissible/attemptable only inside that range.
        if (field.Id == FieldId.MotionRange && proposedValue is > 1080 && !isRegistered)
            return WriteDecision.Denied(WriteDenyReason.MotionRangeOver1080RequiresPro2611);

        // Light CalibrationSpeed has no Light proof entry: the user may attempt
        // a write in the catalog percent range on any tuple (E8.6 exception,
        // generalized); the writer classifies a from-value read-back as the
        // non-terminal NotAppliedByController outcome. Validation below applies
        // unchanged (index/value must still be concrete and valid).
        bool lightCalibrationAttempt = field.Id == FieldId.CalibrationSpeed && !isRegistered;

        // Light availability is license-scoped and tuple-insensitive: without a
        // Light proof entry for the field the verdict is the Light policy denial.
        if (!isRegistered && !licFieldProof && !lightCalibrationAttempt)
            return WriteDecision.Denied(WriteDenyReason.NotRegisteredLightPolicy);

        // A proof-backed value (exact transition or license range admission) is
        // bench/catalog evidence for that value, so it bypasses the confirmed-
        // range gate (validation below still applies) on every tuple.
        if (!field.HasConfirmedSemanticRange && !exactValueProof && !licValueProof)
            return WriteDecision.Denied(WriteDenyReason.SemanticRangeNotConfirmed);

        if (!licFieldProof && !exactFieldProof && !lightCalibrationAttempt)
        {
            // PRO field without any proof basis (e.g. a future catalog field):
            // research candidate only, never admitted or attempted.
            return WriteDecision.Candidate;
        }

        // Admission/attempt requires a concrete, validated (index, value) pair.
        if (index is null || proposedValue is null)
            return WriteDecision.Candidate;

        try
        {
            // E8.6: a proof-backed value (exact transition or range admission) for a
            // field without a catalog semantic range is wire-validated only; the
            // proof entry itself — not a fabricated catalog range — is the admission
            // source. Fields with a confirmed range keep full semantic validation.
            // The same validation applies to admitted and attempt verdicts (R6).
            if ((exactValueProof || licValueProof) && !field.HasConfirmedSemanticRange)
                field.ValidateWireValue(index.Value, proposedValue.Value);
            else
                field.ValidateSemanticValue(index.Value, proposedValue.Value);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
        {
            return WriteDecision.Denied(WriteDenyReason.InvalidProposedValue);
        }

        if (exactValueProof)
            return WriteDecision.Admitted;

        // E12.3 attempt: same license/value/transition rules as admission, but
        // no exact-tuple bench proof. The writer still runs every guard and
        // classifies solely by read-back; the transition gate in the writer
        // applies the license-scoped rules, so attempt never bypasses them.
        return WriteDecision.Attempt;
    }

    /// <summary>True when a RangeAdmission (not merely an exact transition) covers
    /// this field for this license (E12.3: tuple-insensitive; the version
    /// parameter is retained for call-site symmetry and no longer gates) —
    /// the UI editability gate for sliders.</summary>
    public bool HasRangeAdmission(FieldId id, FirmwareVersion version, bool isRegistered)
        => _registry.HasRangeProofForLicense(id, isRegistered);

    /// <summary>Application semantics for a field on this license (E8.6, E12.3):
    /// license-available fields are Immediate unless listed as deferred; the
    /// Light CalibrationSpeed attempt is reported distinctly on every tuple.
    /// Classification is by license/catalog policy, never inferred from a
    /// single read-back; the firmware version no longer participates.</summary>
    /// <summary>Per-input PinMode allowed-value policy shared with the protected
    /// deferred PinMode write path; used by backup preflight without allowing a
    /// disallowed value to reach the writer.</summary>
    public static bool IsPinModeAllowed(int index, long value)
        => Settings.PinModePolicy.IsAllowed(index, value);

    public FieldApplyMode GetApplyMode(FieldId id, FirmwareVersion version, bool isRegistered)
    {
        if (id is FieldId.ForceEnabled or FieldId.ResetCenterOnZ0)
            return FieldApplyMode.AfterSaveReboot;
        // PRO PinMode is deferred-application (proven idx2 0<->1/7, E8.5.3 T1/T2);
        // in Light only the FieldId 41 Z0 path is admitted, PinMode itself stays Unknown.
        if (id == FieldId.PinMode && isRegistered)
            return FieldApplyMode.AfterSaveReboot;
        if (id == FieldId.CalibrationSpeed && !isRegistered)
            return FieldApplyMode.UnprovenAttempt;
        if (_registry.HasFieldProofForLicense(id, isRegistered))
            return FieldApplyMode.Immediate;
        return FieldApplyMode.Unknown;
    }
}
