using FFBeast.Core.Protocol;

namespace FFBeast.Core.Tests;

public sealed class FieldCatalogTests
{
    private static FieldDescriptor F(FieldId id) => FieldCatalog.Get(id);

    [Fact]
    public void Catalog_ContainsExactly41UniqueFields()
    {
        Assert.Equal(41, FieldCatalog.All.Length);
        Assert.Equal(41, FieldCatalog.All.Select(f => f.WireId).Distinct().Count());
        Assert.Equal(41, FieldCatalog.All.Select(f => f.Id).Distinct().Count());
        Assert.Equal(41, Enum.GetValues<FieldId>().Length);
    }

    [Theory]
    [InlineData(14)]
    [InlineData(40)]
    [InlineData(42)]
    [InlineData(44)]
    [InlineData(255)]
    public void UnknownWireIds_AreRejected(byte wireId)
    {
        Assert.False(FieldCatalog.TryGetByWireId(wireId, out var descriptor));
        Assert.Null(descriptor);
    }

    [Fact]
    public void EveryEnumValue_HasDescriptor()
    {
        foreach (FieldId id in Enum.GetValues<FieldId>())
            Assert.True(FieldCatalog.TryGet(id, out _), $"Missing descriptor for {id}.");
    }

    [Theory]
    [InlineData(FieldId.PinMode, 0, 9)]
    [InlineData(FieldId.ButtonMode, 0, 31)]
    [InlineData(FieldId.AdcMinDeadZone, 0, 2)]
    [InlineData(FieldId.AdcMaxDeadZone, 0, 2)]
    [InlineData(FieldId.AdcToButtonLow, 0, 2)]
    [InlineData(FieldId.AdcToButtonHigh, 0, 2)]
    [InlineData(FieldId.AdcSmoothing, 0, 2)]
    [InlineData(FieldId.AdcInvert, 0, 2)]
    public void IndexedFields_HaveDocumentedIndexRanges(FieldId id, int min, int max)
    {
        var f = F(id);
        Assert.Equal(min, f.IndexMin);
        Assert.Equal(max, f.IndexMax);
        f.ValidateIndex(min);
        f.ValidateIndex(max);
        Assert.Throws<ArgumentOutOfRangeException>(() => f.ValidateIndex(max + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => f.ValidateIndex(min - 1));
    }

    [Fact]
    public void ScalarFields_RequireIndexZero()
    {
        var f = F(FieldId.MotionRange);
        Assert.Null(f.IndexMin);
        f.ValidateIndex(0);
        Assert.Throws<ArgumentOutOfRangeException>(() => f.ValidateIndex(1));
    }

    [Theory]
    [InlineData(FieldId.MotionRange, FieldDangerClass.Dangerous)]
    [InlineData(FieldId.SoftStopStrength, FieldDangerClass.Dangerous)]
    [InlineData(FieldId.SoftStopRange, FieldDangerClass.Dangerous)]
    [InlineData(FieldId.SoftStopDampeningStrength, FieldDangerClass.Dangerous)]
    [InlineData(FieldId.DynamicDampeningStrength, FieldDangerClass.Dangerous)]
    [InlineData(FieldId.PositionSmoothing, FieldDangerClass.Dangerous)]
    [InlineData(FieldId.SpeedBufferSize, FieldDangerClass.Dangerous)]
    [InlineData(FieldId.StaticDampeningStrength, FieldDangerClass.Ordinary)]
    [InlineData(FieldId.TotalEffectStrength, FieldDangerClass.Dangerous)]
    [InlineData(FieldId.ForceEnabled, FieldDangerClass.Dangerous)]
    [InlineData(FieldId.EncoderCPR, FieldDangerClass.Engineering)]
    [InlineData(FieldId.PolePairs, FieldDangerClass.Engineering)]
    [InlineData(FieldId.AmplifierGain, FieldDangerClass.Engineering)]
    [InlineData(FieldId.DebugTorque, FieldDangerClass.Dangerous)]
    public void DangerClassification_MatchesRevision2_1(FieldId id, FieldDangerClass expected)
        => Assert.Equal(expected, F(id).DangerClass);

    [Fact]
    public void DebugTorqueAndResetCenterOnZ0_AreNeverWritable()
    {
        // E8.5.1 target (N10/E8.5.0): DebugTorque DenyAlways is removed as permanent
        // policy (admission still requires proof); ResetCenterOnZ0 stays excluded.
        Assert.NotEqual(LicenseRequirement.DenyAlways, F(FieldId.DebugTorque).License);
        Assert.Equal(LicenseRequirement.DenyAlways, F(FieldId.ResetCenterOnZ0).License);
        Assert.Equal(FieldDangerClass.Dangerous, F(FieldId.DebugTorque).DangerClass);
    }

    [Fact]
    public void AmplifierGain_IsExcludedFromWrite_ByOwnerDecision()
    {
        Assert.Equal(LicenseRequirement.DenyAlways, F(FieldId.AmplifierGain).License);
    }

    [Fact]
    public void DynamicDampening_IsProOnlyCandidate_From2415()
    {
        var f = F(FieldId.DynamicDampeningStrength);
        Assert.Equal(LicenseRequirement.ProOnlyCandidate, f.License);
        Assert.Equal(new FirmwareReleaseTriplet(24, 1, 5), f.IntroducedIn);
        Assert.Equal(14, f.StructOffset);
    }

    [Theory]
    [InlineData(FieldId.TotalEffectStrength, 100)]
    [InlineData(FieldId.PowerLimit, 100)]
    [InlineData(FieldId.DynamicDampeningStrength, 100)]
    public void PercentFields_SemanticRangeIsDocumented0To100(FieldId id, int max)
    {
        var f = F(id);
        Assert.NotNull(f.Semantic);
        Assert.Equal(0, f.Semantic!.Value.Min);
        Assert.Equal(max, f.Semantic.Value.Max);
        Assert.Equal(RangeSource.Documented, f.Semantic.Value.Source);
        f.ValidateSemanticValue(0, max);
        Assert.Throws<ArgumentOutOfRangeException>(() => f.ValidateSemanticValue(0, max + 1));
        // Wire validation is separate: 101 is representable on the wire but not semantically admitted.
        f.ValidateWireValue(0, max + 1);
    }

    [Fact]
    public void WireRange_IsNotSemanticRange()
    {
        // PowerLimit wire type allows 255, semantic percent range caps at 100.
        var f = F(FieldId.PowerLimit);
        Assert.Equal(255, f.WireMax);
        f.ValidateWireValue(0, 200);
        Assert.Throws<ArgumentOutOfRangeException>(() => f.ValidateSemanticValue(0, 200));
        // EncoderCPR owner-approved semantic range 1..65535 (ReferenceUi, not
        // Documented-confirmed): wire validation passes at wire max, the
        // semantic range still refuses 0 (Setup minimum 1).
        var cpr = F(FieldId.EncoderCPR);
        Assert.Equal(new SemanticRange(1, 65535, RangeSource.ReferenceUi), cpr.Semantic);
        cpr.ValidateWireValue(0, 65535);
        Assert.Throws<ArgumentOutOfRangeException>(() => cpr.ValidateWireValue(0, 65536));
        cpr.ValidateSemanticValue(0, 4096);
        Assert.Throws<ArgumentOutOfRangeException>(() => cpr.ValidateSemanticValue(0, 0));
    }

    [Theory]
    [InlineData(FieldId.EncoderDirection, -1)]
    [InlineData(FieldId.EncoderDirection, 1)]
    [InlineData(FieldId.ForceDirection, -1)]
    [InlineData(FieldId.DirectXConstantDirection, 1)]
    public void DirectionFields_AcceptOnlyDocumentedValues(FieldId id, long value)
        => F(id).ValidateSemanticValue(0, value);

    [Theory]
    [InlineData(FieldId.EncoderDirection, 0)]
    [InlineData(FieldId.ForceDirection, 0)]
    [InlineData(FieldId.DirectXConstantDirection, 0)]
    [InlineData(FieldId.EncoderDirection, 2)]
    public void DirectionFields_RejectZeroAndOthersUntilConfirmed(FieldId id, long value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => F(id).ValidateSemanticValue(0, value));

    [Fact]
    public void AmplifierGain_OnlyEnumValues()
    {
        var f = F(FieldId.AmplifierGain);
        f.ValidateSemanticValue(0, 0);
        f.ValidateSemanticValue(0, 3);
        Assert.Throws<ArgumentOutOfRangeException>(() => f.ValidateSemanticValue(0, 4));
    }

    [Fact]
    public void PositionSmoothing_UsesPolicyIntersectionNotWireRange()
    {
        var f = F(FieldId.PositionSmoothing);
        Assert.Equal(RangeSource.PolicyIntersection, f.Semantic!.Value.Source);
        Assert.Equal(100, f.Semantic.Value.Max);
        Assert.False(f.HasConfirmedSemanticRange);
        Assert.Throws<ArgumentOutOfRangeException>(() => f.ValidateSemanticValue(0, 255));
    }

    [Fact]
    public void Catalog_IsImmutableAgainstCastMutation()
    {
        var before = FieldCatalog.All[0];
        object all = FieldCatalog.All;
        if (all is System.Collections.IList list)
        {
            Assert.Throws<NotSupportedException>(() => list[0] = before);
        }
        Assert.Same(before, FieldCatalog.All[0]);

        var direction = F(FieldId.EncoderDirection);
        object allowed = direction.AllowedValues;
        if (allowed is System.Collections.IList allowedList)
        {
            Assert.Throws<NotSupportedException>(() => allowedList[0] = 0L);
        }
        Assert.Equal([-1L, 1L], direction.AllowedValues.ToArray());
    }

    [Fact]
    public void MotionRange_HasOwnerApprovedSemanticRange()
    {
        // E8.6 PRO ranges: 180..2700 is the owner-approved shipped-Setup PRO
        // editing bound (2700 read back after Save); ReferenceUi source keeps
        // HasConfirmedSemanticRange false — admission still goes through the
        // proof registry (PRO range / Light cap), not the catalog alone.
        var range = F(FieldId.MotionRange).Semantic;
        Assert.Equal(new SemanticRange(180, 2700, RangeSource.ReferenceUi), range);
        Assert.False(F(FieldId.MotionRange).HasConfirmedSemanticRange);
    }

    [Fact]
    public void IntegratedSpring_IntroducedIn2414()
        => Assert.Equal(new FirmwareReleaseTriplet(24, 1, 4), F(FieldId.IntegratedSpringStrength).IntroducedIn);

    [Fact]
    public void ShortStructOffsets_MatchProtocolSpec()
    {
        Assert.Equal(0, F(FieldId.MotionRange).StructOffset);
        Assert.Equal(2, F(FieldId.IGain).StructOffset);
        Assert.Equal(4, F(FieldId.PGain).StructOffset);
        Assert.Equal(0, F(FieldId.EncoderCPR).StructOffset);
        Assert.Null(F(FieldId.ResetCenterOnZ0).StructOffset);
    }
}
