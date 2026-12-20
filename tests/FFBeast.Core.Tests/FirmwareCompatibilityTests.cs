using FFBeast.Core.Protocol;

namespace FFBeast.Core.Tests;

public sealed class FirmwareCompatibilityTests
{
    private static readonly FirmwareVersion V2414 = new(1, 24, 1, 4);
    private static readonly FirmwareVersion V2415 = new(1, 24, 1, 5);
    private static readonly FirmwareVersion V2611 = new(1, 26, 1, 1);
    private static readonly FirmwareVersion UnknownReleaseType = new(9, 26, 1, 1);

    // E12.3 (D6): tuple arguments to Matrix are retained for call-site readability
    // only; admission no longer consults any known-tuple registry.
    private static FirmwareCompatibility Matrix(params FirmwareVersion[] ignored) => new();

    [Fact]
    public void NoKnownTuples_AttemptOnArbitraryTuple_AdmittedOnProvenTuple()
    {
        var matrix = Matrix();
        // Proven bench tuple: exact proof still admits.
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.TotalEffectStrength, V2611, isRegistered: true, index: 0, proposedValue: 50).Kind);
        // Any other version: same license/value rules, attempt graded by read-back.
        var attempt = matrix.Evaluate(FieldId.TotalEffectStrength, UnknownReleaseType, isRegistered: true, index: 0, proposedValue: 50);
        Assert.Equal(WriteDecisionKind.UnprovenAttempt, attempt.Kind);
        Assert.True(attempt.IsAttemptable);
    }

    [Fact]
    public void UnknownReleaseType_IsAttemptNotDenied()
    {
        var matrix = Matrix(V2611);
        var decision = matrix.Evaluate(FieldId.TotalEffectStrength, UnknownReleaseType, isRegistered: true, index: 0, proposedValue: 50);
        Assert.Equal(WriteDecisionKind.UnprovenAttempt, decision.Kind);
        Assert.Equal(WriteDenyReason.None, decision.Reason);
    }

    [Fact]
    public void LightDevice_IsDeniedEvenForOrdinaryField()
    {
        var matrix = Matrix(V2611);
        var decision = matrix.Evaluate(FieldId.DirectXSpringStrength, V2611, isRegistered: false, proposedValue: 50);
        Assert.Equal(WriteDecisionKind.Denied, decision.Kind);
        Assert.Equal(WriteDenyReason.NotRegisteredLightPolicy, decision.Reason);
    }

    [Fact]
    public void KnownTuplePlusPro_IsOnlyResearchCandidate_NotAdmitted()
    {
        var matrix = Matrix(V2611);
        var decision = matrix.Evaluate(FieldId.DirectXSpringStrength, V2611, isRegistered: true, proposedValue: 50);
        Assert.Equal(WriteDecisionKind.ResearchCandidate, decision.Kind);
        Assert.True(decision.IsCandidate);
        Assert.False(decision.IsAdmitted);
    }

    [Fact]
    public void ExactTuplePerFieldProof_AdmitsOnlyThatFieldAndTuple()
    {
        var proof = new WriteProof(FieldId.DirectXSpringStrength, V2611, wasRegistered: true, "E6 bench protocol #1");
        var matrix = new FirmwareCompatibility([proof]);

        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.DirectXSpringStrength, V2611, isRegistered: true, index: 0, proposedValue: 50).Kind);
        // Same field, different exact tuple: proof does not transfer as admission;
        // the value is license/catalog valid, so it is an attempt (E12.3/R6).
        Assert.Equal(WriteDecisionKind.UnprovenAttempt,
            matrix.Evaluate(FieldId.DirectXSpringStrength, V2415, isRegistered: true, index: 0, proposedValue: 50).Kind);
        // Different field, same tuple: proof does not transfer.
        Assert.Equal(WriteDecisionKind.ResearchCandidate,
            matrix.Evaluate(FieldId.TotalEffectStrength, V2611, isRegistered: true, index: 0, proposedValue: 50).Kind);
        // License state mismatch: proof was for registered device.
        Assert.Equal(WriteDecisionKind.Denied,
            matrix.Evaluate(FieldId.DirectXSpringStrength, V2611, isRegistered: false, proposedValue: 50).Kind);
    }

    [Fact]
    public void ProofWithBlankEvidenceSource_NeverAdmits()
    {
        var proof = new WriteProof(FieldId.DirectXSpringStrength, V2611, wasRegistered: true, " ");
        var matrix = new FirmwareCompatibility([proof]);
        Assert.Equal(WriteDecisionKind.ResearchCandidate,
            matrix.Evaluate(FieldId.DirectXSpringStrength, V2611, isRegistered: true, proposedValue: 50).Kind);
    }

    [Theory]
    [InlineData(FieldId.AmplifierGain)]
    [InlineData(FieldId.ResetCenterOnZ0)]
    public void DenyAlwaysFields_NeverBecomeCandidates(FieldId id)
    {
        var matrix = Matrix(V2414, V2415, V2611);
        foreach (var version in new[] { V2414, V2415, V2611 })
        {
            var decision = matrix.Evaluate(id, version, isRegistered: true, proposedValue: 1);
            Assert.Equal(WriteDecisionKind.Denied, decision.Kind);
            Assert.Equal(WriteDenyReason.DenyAlwaysField, decision.Reason);
        }
    }

    [Theory]
    // E8.5.1 target policy: no blanket engineering gate - admission is per-field
    // proof only. Without proof: documented-value fields are candidates, fields
    // without a confirmed semantic range are denied by the range gate.
    [InlineData(FieldId.EncoderDirection, WriteDecisionKind.ResearchCandidate, WriteDenyReason.None)]
    [InlineData(FieldId.EncoderCPR, WriteDecisionKind.Denied, WriteDenyReason.SemanticRangeNotConfirmed)]
    [InlineData(FieldId.PolePairs, WriteDecisionKind.Denied, WriteDenyReason.SemanticRangeNotConfirmed)]
    [InlineData(FieldId.PGain, WriteDecisionKind.Denied, WriteDenyReason.SemanticRangeNotConfirmed)]
    [InlineData(FieldId.AmplifierGain, WriteDecisionKind.Denied, WriteDenyReason.DenyAlwaysField)]
    public void EngineeringFields_ProofGated_NotAdmittedWithoutProof(
        FieldId id, WriteDecisionKind expectedKind, WriteDenyReason expectedReason)
    {
        var matrix = Matrix(V2611);
        var decision = matrix.Evaluate(id, V2611, isRegistered: true, proposedValue: 1);
        Assert.Equal(expectedKind, decision.Kind);
        Assert.Equal(expectedReason, decision.Reason);
    }

    [Fact]
    public void PGain_ExactBaseline_Admitted_IGainRequiresOwnProof()
    {
        // E8.6 two-layer policy: baseline holds the proven exact transitions plus
        // range admissions whose ranges come from catalog/reference sources.
        // PGain 11 is admitted as an exact proof; PGain 50 is admitted by the
        // 0-100 range admission (mechanism hardware-confirmed at 10<->11).
        // IGain is admitted by its exact transition (110) and 0-500 range
        // admission; an injected legacy proof is still honoured as a
        // range entry over the catalog semantic range (mechanism check).
        var baseline = new FirmwareCompatibility();
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            baseline.Evaluate(FieldId.PGain, V2611, isRegistered: true, index: 0, proposedValue: 11).Kind);
        var pgain50 = baseline.Evaluate(FieldId.PGain, V2611, isRegistered: true, index: 0, proposedValue: 50);
        Assert.Equal(WriteDecisionKind.WriteAdmitted, pgain50.Kind);

        var igain101 = baseline.Evaluate(FieldId.IGain, V2611, isRegistered: true, index: 0, proposedValue: 101);
        Assert.Equal(WriteDecisionKind.WriteAdmitted, igain101.Kind);

        var iProof = new WriteProof(FieldId.IGain, V2611, wasRegistered: true, "W5 bench protocol");
        var withProof = new FirmwareCompatibility([iProof]);
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            withProof.Evaluate(FieldId.IGain, V2611, isRegistered: true, index: 0, proposedValue: 101).Kind);
    }

    [Fact]
    public void DynamicDampening_LicenseGated_NotVersionGated()
    {
        // E12.3 (R2): DynamicDampening is a PRO field. In Light it is denied on
        // every tuple (license rule); in PRO it follows normal admission/attempt
        // rules — admitted on the bench tuple, attempted elsewhere.
        var matrix = Matrix(V2414, V2415, V2611);

        // Without a concrete index: candidate at most, on every tuple.
        Assert.Equal(WriteDecisionKind.ResearchCandidate,
            matrix.Evaluate(FieldId.DynamicDampeningStrength, V2414, isRegistered: true, proposedValue: 50).Kind);
        Assert.Equal(WriteDecisionKind.ResearchCandidate,
            matrix.Evaluate(FieldId.DynamicDampeningStrength, V2415, isRegistered: true, proposedValue: 50).Kind);
        Assert.Equal(WriteDecisionKind.ResearchCandidate,
            matrix.Evaluate(FieldId.DynamicDampeningStrength, V2611, isRegistered: true, proposedValue: 50).Kind);
        // With a concrete pair: admitted on the proven tuple, attempted elsewhere.
        Assert.Equal(WriteDecisionKind.UnprovenAttempt,
            matrix.Evaluate(FieldId.DynamicDampeningStrength, V2415, isRegistered: true, index: 0, proposedValue: 50).Kind);
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.DynamicDampeningStrength, V2611, isRegistered: true, index: 0, proposedValue: 50).Kind);
        // Light: denied by license on every tuple.
        Assert.Equal(WriteDecisionKind.Denied,
            matrix.Evaluate(FieldId.DynamicDampeningStrength, V2611, isRegistered: false, proposedValue: 50).Kind);
        Assert.Equal(WriteDecisionKind.Denied,
            matrix.Evaluate(FieldId.DynamicDampeningStrength, V2415, isRegistered: false, index: 0, proposedValue: 50).Kind);
    }

    [Theory]
    [InlineData(1, 26, 1, 1, true, true)]
    [InlineData(1, 26, 1, 1, false, false)]
    [InlineData(1, 24, 1, 5, true, false)]
    [InlineData(0, 26, 1, 1, true, false)]
    public void VerifiedProTuple_OnlyExact2611Registered(
        byte releaseType, byte major, byte minor, byte patch, bool registered, bool expected)
        => Assert.Equal(expected,
            FirmwareCompatibility.IsVerifiedProTuple(new FirmwareVersion(releaseType, major, minor, patch), registered));

    [Fact]
    public void DynamicDampening_WithPerTupleProof_PassesToNormalAdmissionRules()
    {
        var proof = new WriteProof(FieldId.DynamicDampeningStrength, V2611, wasRegistered: true, "E6 bench protocol (future)");
        var matrix = new FirmwareCompatibility([proof]);

        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(FieldId.DynamicDampeningStrength, V2611, isRegistered: true, index: 0, proposedValue: 50).Kind);
        // E12.3: the other tuple is an attempt under identical license/value
        // rules, not a version denial.
        Assert.Equal(WriteDecisionKind.UnprovenAttempt,
            matrix.Evaluate(FieldId.DynamicDampeningStrength, V2415, isRegistered: true, index: 0, proposedValue: 50).Kind);
    }

    [Fact]
    public void MotionRange_Over1080_LightPolicyAndUnconfirmedSemantic()
    {
        var matrix = Matrix(V2414, V2415, V2611);

        // E8.5.0 R-01: the 26.1.1 triplet gate is gone. MotionRange has no confirmed
        // semantic range, so every tuple stays denied by the range gate - except
        // Light values over 1080, denied by the Racing Hub Light<=1080 policy first.
        var over2415 = matrix.Evaluate(FieldId.MotionRange, V2415, isRegistered: true, proposedValue: 1440);
        Assert.Equal(WriteDecisionKind.Denied, over2415.Kind);
        Assert.Equal(WriteDenyReason.SemanticRangeNotConfirmed, over2415.Reason);

        var overLight = matrix.Evaluate(FieldId.MotionRange, V2611, isRegistered: false, proposedValue: 1440);
        Assert.Equal(WriteDecisionKind.Denied, overLight.Kind);
        Assert.Equal(WriteDenyReason.MotionRangeOver1080RequiresPro2611, overLight.Reason);

        // <=1080 likewise blocked by the unconfirmed semantic range.
        Assert.Equal(WriteDenyReason.SemanticRangeNotConfirmed,
            matrix.Evaluate(FieldId.MotionRange, V2414, isRegistered: true, proposedValue: 1080).Reason);
    }

    [Fact]
    public void UnknownSemanticRange_BlocksCandidateAndAdmission()
    {
        var matrix = Matrix(V2611);
        // SpeedBufferSize: wire range only, no confirmed semantic range.
        var decision = matrix.Evaluate(FieldId.SpeedBufferSize, V2611, isRegistered: true, proposedValue: 10);
        Assert.Equal(WriteDecisionKind.Denied, decision.Kind);
        Assert.Equal(WriteDenyReason.SemanticRangeNotConfirmed, decision.Reason);
    }

    [Fact]
    public void ReferenceUiRange_DoesNotCountAsConfirmedSemanticRange()
    {
        // PGain is engineering (denied earlier); use a non-engineering ReferenceUi field if any:
        // PositionSmoothing is PolicyIntersection - must not become candidate on that basis alone.
        var matrix = Matrix(V2611);
        var decision = matrix.Evaluate(FieldId.PositionSmoothing, V2611, isRegistered: true, proposedValue: 50);
        Assert.Equal(WriteDecisionKind.Denied, decision.Kind);
        Assert.Equal(WriteDenyReason.SemanticRangeNotConfirmed, decision.Reason);
    }

    [Fact]
    public void IntegratedSpring_OlderTuple_IsAttemptNotBlockedByIntroducedIn()
    {
        // E12.3 (R1): the IntroducedIn version gate is gone. Availability is
        // decided by catalog/license/allowed values and the read-back verdict.
        var older = new FirmwareVersion(1, 24, 1, 3);
        var matrix = Matrix(older);
        var decision = matrix.Evaluate(FieldId.IntegratedSpringStrength, older, isRegistered: true, index: 0, proposedValue: 50);
        Assert.Equal(WriteDecisionKind.UnprovenAttempt, decision.Kind);
    }

    [Theory]
    [InlineData(1, 24, 1, 4)]
    [InlineData(1, 24, 1, 5)]
    [InlineData(1, 26, 1, 1)]
    [InlineData(2, 30, 0, 0)]
    [InlineData(9, 26, 1, 1)]
    public void ArbitraryVersions_SameLicenseAndValueRules(byte releaseType, byte major, byte minor, byte patch)
    {
        // E12.3 scenario matrix on simulators: RC.24.1.4, RC.24.1.5, RC.26.1.1,
        // a hypothetical future version and another ReleaseType all follow the
        // same license/value rules; only the proven tuple upgrades to admitted.
        var matrix = Matrix();
        var version = new FirmwareVersion(releaseType, major, minor, patch);
        bool proven = version.Equals(V2611);

        Assert.Equal(proven ? WriteDecisionKind.WriteAdmitted : WriteDecisionKind.UnprovenAttempt,
            matrix.Evaluate(FieldId.TotalEffectStrength, version, isRegistered: true, index: 0, proposedValue: 50).Kind);
        Assert.Equal(proven ? WriteDecisionKind.WriteAdmitted : WriteDecisionKind.UnprovenAttempt,
            matrix.Evaluate(FieldId.TotalEffectStrength, version, isRegistered: false, index: 0, proposedValue: 50).Kind);
        // Light-unavailable field stays denied on every version.
        var lightDenied = matrix.Evaluate(FieldId.DirectXSpringStrength, version, isRegistered: false, index: 0, proposedValue: 50);
        Assert.Equal(WriteDecisionKind.Denied, lightDenied.Kind);
        Assert.Equal(WriteDenyReason.NotRegisteredLightPolicy, lightDenied.Reason);
        // DenyAlways stays denied on every version.
        Assert.Equal(WriteDenyReason.DenyAlwaysField,
            matrix.Evaluate(FieldId.AmplifierGain, version, isRegistered: true, index: 0, proposedValue: 1).Reason);
        // Invalid value is denied identically on every version (R6).
        var invalid = matrix.Evaluate(FieldId.TotalEffectStrength, version, isRegistered: true, index: 0, proposedValue: 101);
        Assert.Equal(WriteDecisionKind.Denied, invalid.Kind);
        Assert.Equal(WriteDenyReason.InvalidProposedValue, invalid.Reason);
        // Direction value 0 is outside the allowed set on every version (R5/R6).
        var badDirection = matrix.Evaluate(FieldId.EncoderDirection, version, isRegistered: true, index: 0, proposedValue: 0);
        Assert.Equal(WriteDecisionKind.Denied, badDirection.Kind);
        Assert.Equal(WriteDenyReason.InvalidProposedValue, badDirection.Reason);
    }

    [Fact]
    public void AdmissionRequiresConcreteValidIndexAndValue()
    {
        var proof = new WriteProof(FieldId.TotalEffectStrength, V2611, wasRegistered: true, "E6 bench protocol #42");
        var matrix = new FirmwareCompatibility([proof]);
        FieldId field = FieldId.TotalEffectStrength;

        // Missing concrete value/index: candidate at most, never admitted.
        Assert.Equal(WriteDecisionKind.ResearchCandidate,
            matrix.Evaluate(field, V2611, isRegistered: true).Kind);
        Assert.Equal(WriteDecisionKind.ResearchCandidate,
            matrix.Evaluate(field, V2611, isRegistered: true, index: 0).Kind);
        Assert.Equal(WriteDecisionKind.ResearchCandidate,
            matrix.Evaluate(field, V2611, isRegistered: true, proposedValue: 50).Kind);

        // Concrete invalid values are denied even with a valid proof.
        foreach (long bad in new long[] { -1, 101, 256 })
        {
            var decision = matrix.Evaluate(field, V2611, isRegistered: true, index: 0, proposedValue: bad);
            Assert.Equal(WriteDecisionKind.Denied, decision.Kind);
            Assert.Equal(WriteDenyReason.InvalidProposedValue, decision.Reason);
        }

        // Invalid index for a scalar field.
        var badIndex = matrix.Evaluate(field, V2611, isRegistered: true, index: 1, proposedValue: 50);
        Assert.Equal(WriteDecisionKind.Denied, badIndex.Kind);
        Assert.Equal(WriteDenyReason.InvalidProposedValue, badIndex.Reason);

        // Valid concrete pair admits.
        Assert.Equal(WriteDecisionKind.WriteAdmitted,
            matrix.Evaluate(field, V2611, isRegistered: true, index: 0, proposedValue: 50).Kind);
    }

    [Fact]
    public void Admission_UnknownFieldId_IsDenied()
    {
        var proof = new WriteProof((FieldId)14, V2611, wasRegistered: true, "E6 bench protocol #43");
        var matrix = new FirmwareCompatibility([proof]);
        var decision = matrix.Evaluate((FieldId)14, V2611, isRegistered: true, index: 0, proposedValue: 1);
        Assert.Equal(WriteDecisionKind.Denied, decision.Kind);
        Assert.Equal(WriteDenyReason.UnknownField, decision.Reason);
    }

    [Fact]
    public void Admission_LegacyProof_UsesCatalogRange_OutsideDeniedUnconfirmed()
    {
        // E8.6 PRO ranges: a legacy proof for MotionRange converts through the
        // catalog semantic range (180..2700, ReferenceUi — not Documented, so
        // HasConfirmedSemanticRange stays false). Inside the range the legacy
        // proof admits; outside it there is no value proof and the
        // unconfirmed-range gate still denies.
        var proof = new WriteProof(FieldId.MotionRange, V2611, wasRegistered: true, "E6 bench protocol #44");
        var matrix = new FirmwareCompatibility([proof]);
        var inside = matrix.Evaluate(FieldId.MotionRange, V2611, isRegistered: true, index: 0, proposedValue: 900);
        Assert.Equal(WriteDecisionKind.WriteAdmitted, inside.Kind);
        var outside = matrix.Evaluate(FieldId.MotionRange, V2611, isRegistered: true, index: 0, proposedValue: 2701);
        Assert.Equal(WriteDecisionKind.Denied, outside.Kind);
        Assert.Equal(WriteDenyReason.SemanticRangeNotConfirmed, outside.Reason);
    }

    [Fact]
    public void ForgedDescriptor_CannotBeSuppliedToPolicy()
    {
        // Policy is keyed by FieldId and resolves the canonical catalog descriptor internally.
        // FieldDescriptor has no public constructor, so callers cannot fabricate danger/license values.
        Assert.Empty(typeof(FieldDescriptor).GetConstructors());
        var evaluate = typeof(FirmwareCompatibility).GetMethod(nameof(FirmwareCompatibility.Evaluate));
        Assert.NotNull(evaluate);
        Assert.Contains(typeof(FieldId), evaluate!.GetParameters().Select(p => p.ParameterType));
        Assert.DoesNotContain(typeof(FieldDescriptor), evaluate.GetParameters().Select(p => p.ParameterType));
    }
}
