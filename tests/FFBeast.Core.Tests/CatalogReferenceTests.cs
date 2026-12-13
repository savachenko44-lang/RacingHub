using FFBeast.Core.Protocol;

namespace FFBeast.Core.Tests;

/// <summary>
/// Independent reference table transcribed from PROTOCOL_SPEC.md §2/§5 and
/// FIRMWARE_COMPATIBILITY.md §2–§3. Expected values are literals in this file;
/// they are never generated from the catalog under test (M-03).
/// Semantic encoding: "none" | "min..max:Source" | "allowed:v1,v2".
/// </summary>
public sealed class CatalogReferenceTests
{
    private sealed record Expected(
        FieldId Id, string Name, WireType Wire, int IndexMin, int IndexMax,
        StructGroup Group, int Offset, string Unit, string Semantic,
        FieldDangerClass Danger, LicenseRequirement License, string Introduced)
    {
        // IndexMin/Max = -1 means scalar. Offset = -1 means none.
    }

    private const string Intro2414 = "24.1.4";
    private const string Intro2415 = "24.1.5";
    private const LicenseRequirement Cand = LicenseRequirement.ProCandidate;

    private static readonly Expected[] Reference =
    [
        new(FieldId.DirectXConstantDirection, "DirectXConstantDirection", WireType.Int8, -1, -1, StructGroup.Effect, 10, "dimensionless", "allowed:-1,1", FieldDangerClass.Dangerous, Cand, Intro2414),
        new(FieldId.DirectXSpringStrength, "DirectXSpringStrength", WireType.UInt8, -1, -1, StructGroup.Effect, 11, "%", "0..100:Documented", FieldDangerClass.Ordinary, Cand, Intro2414),
        new(FieldId.DirectXConstantStrength, "DirectXConstantStrength", WireType.UInt8, -1, -1, StructGroup.Effect, 12, "%", "0..100:Documented", FieldDangerClass.Ordinary, Cand, Intro2414),
        new(FieldId.DirectXPeriodicStrength, "DirectXPeriodicStrength", WireType.UInt8, -1, -1, StructGroup.Effect, 13, "%", "0..100:Documented", FieldDangerClass.Ordinary, Cand, Intro2414),
        new(FieldId.TotalEffectStrength, "TotalEffectStrength", WireType.UInt8, -1, -1, StructGroup.Effect, 6, "%", "0..100:Documented", FieldDangerClass.Dangerous, Cand, Intro2414),
        new(FieldId.MotionRange, "MotionRange", WireType.UInt16, -1, -1, StructGroup.Effect, 0, "deg", "180..2700:ReferenceUi", FieldDangerClass.Dangerous, Cand, Intro2414),
        new(FieldId.SoftStopStrength, "SoftStopStrength", WireType.UInt8, -1, -1, StructGroup.Effect, 9, "%", "0..100:Documented", FieldDangerClass.Dangerous, Cand, Intro2414),
        new(FieldId.SoftStopRange, "SoftStopRange", WireType.UInt8, -1, -1, StructGroup.Effect, 8, "deg", "1..45:ReferenceUi", FieldDangerClass.Dangerous, Cand, Intro2414),
        new(FieldId.StaticDampeningStrength, "StaticDampeningStrength", WireType.UInt16, -1, -1, StructGroup.Effect, 2, "%", "0..100:Documented", FieldDangerClass.Ordinary, Cand, Intro2414),
        new(FieldId.SoftStopDampeningStrength, "SoftStopDampeningStrength", WireType.UInt16, -1, -1, StructGroup.Effect, 4, "%", "0..100:Documented", FieldDangerClass.Dangerous, Cand, Intro2414),
        new(FieldId.DynamicDampeningStrength, "DynamicDampeningStrength", WireType.UInt16, -1, -1, StructGroup.Effect, 14, "%", "0..100:Documented", FieldDangerClass.Dangerous, LicenseRequirement.ProOnlyCandidate, Intro2415),
        new(FieldId.ForceEnabled, "ForceEnabled", WireType.UInt8, -1, -1, StructGroup.Hardware, 5, "bool", "allowed:0,1", FieldDangerClass.Dangerous, Cand, Intro2414),
        new(FieldId.DebugTorque, "DebugTorque", WireType.UInt8, -1, -1, StructGroup.Hardware, 6, "bool", "allowed:0,1", FieldDangerClass.Dangerous, Cand, Intro2414),
        new(FieldId.AmplifierGain, "AmplifierGain", WireType.UInt8, -1, -1, StructGroup.Hardware, 7, "enum", "allowed:0,1,2,3", FieldDangerClass.Engineering, LicenseRequirement.DenyAlways, Intro2414),
        new(FieldId.CalibrationMagnitude, "CalibrationMagnitude", WireType.UInt8, -1, -1, StructGroup.Hardware, 8, "%", "0..100:Documented", FieldDangerClass.Dangerous, Cand, Intro2414),
        new(FieldId.CalibrationSpeed, "CalibrationSpeed", WireType.UInt8, -1, -1, StructGroup.Hardware, 9, "%", "0..100:Documented", FieldDangerClass.Dangerous, Cand, Intro2414),
        new(FieldId.PowerLimit, "PowerLimit", WireType.UInt8, -1, -1, StructGroup.Hardware, 10, "%", "0..100:Documented", FieldDangerClass.Dangerous, Cand, Intro2414),
        new(FieldId.BrakingLimit, "BrakingLimit", WireType.UInt8, -1, -1, StructGroup.Hardware, 11, "%", "0..100:Documented", FieldDangerClass.Dangerous, Cand, Intro2414),
        new(FieldId.PositionSmoothing, "PositionSmoothing", WireType.UInt8, -1, -1, StructGroup.Hardware, 12, "%", "0..100:PolicyIntersection", FieldDangerClass.Dangerous, Cand, Intro2414),
        new(FieldId.SpeedBufferSize, "SpeedBufferSize", WireType.UInt8, -1, -1, StructGroup.Hardware, 13, "samples", "2..32:ReferenceUi", FieldDangerClass.Dangerous, Cand, Intro2414),
        new(FieldId.EncoderDirection, "EncoderDirection", WireType.Int8, -1, -1, StructGroup.Hardware, 14, "dimensionless", "allowed:-1,1", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.ForceDirection, "ForceDirection", WireType.Int8, -1, -1, StructGroup.Hardware, 15, "dimensionless", "allowed:-1,1", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.PolePairs, "PolePairs", WireType.UInt8, -1, -1, StructGroup.Hardware, 16, "pairs", "1..99:ReferenceUi", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.EncoderCPR, "EncoderCPR", WireType.UInt16, -1, -1, StructGroup.Hardware, 0, "imp/rev", "1..65535:ReferenceUi", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.PGain, "PGain", WireType.UInt8, -1, -1, StructGroup.Hardware, 4, "gain", "0..100:ReferenceUi", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.IGain, "IGain", WireType.UInt16, -1, -1, StructGroup.Hardware, 2, "gain", "0..500:ReferenceUi", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.ExtensionMode, "ExtensionMode", WireType.UInt8, -1, -1, StructGroup.Gpio, 0, "enum", "allowed:0,1", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.PinMode, "PinMode", WireType.UInt8, 0, 9, StructGroup.Gpio, 1, "enum", "0..10:Documented", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.ButtonMode, "ButtonMode", WireType.UInt8, 0, 31, StructGroup.Gpio, 11, "enum", "allowed:0,1,2", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.SpiMode, "SpiMode", WireType.UInt8, -1, -1, StructGroup.Gpio, 43, "enum", "0..3:Documented", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.SpiLatchMode, "SpiLatchMode", WireType.UInt8, -1, -1, StructGroup.Gpio, 44, "enum", "allowed:0,1", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.SpiLatchDelay, "SpiLatchDelay", WireType.UInt8, -1, -1, StructGroup.Gpio, 45, "us", "1..10:ReferenceUi", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.SpiClkPulseLength, "SpiClkPulseLength", WireType.UInt8, -1, -1, StructGroup.Gpio, 46, "us", "1..10:ReferenceUi", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.AdcMinDeadZone, "AdcMinDeadZone", WireType.UInt16, 0, 2, StructGroup.Adc, 0, "counts", "0..32767:ReferenceUi", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.AdcMaxDeadZone, "AdcMaxDeadZone", WireType.UInt16, 0, 2, StructGroup.Adc, 6, "counts", "0..32767:ReferenceUi", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.AdcToButtonLow, "AdcToButtonLow", WireType.UInt8, 0, 2, StructGroup.Adc, 15, "%", "0..100:Documented", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.AdcToButtonHigh, "AdcToButtonHigh", WireType.UInt8, 0, 2, StructGroup.Adc, 18, "%", "0..100:Documented", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.AdcSmoothing, "AdcSmoothing", WireType.UInt8, 0, 2, StructGroup.Adc, 12, "%", "0..100:Documented", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.AdcInvert, "AdcInvert", WireType.UInt8, 0, 2, StructGroup.Adc, 21, "bool", "allowed:0,1", FieldDangerClass.Engineering, Cand, Intro2414),
        new(FieldId.ResetCenterOnZ0, "ResetCenterOnZ0", WireType.UInt8, -1, -1, StructGroup.None, -1, "bool", "none", FieldDangerClass.Engineering, LicenseRequirement.DenyAlways, Intro2414),
        new(FieldId.IntegratedSpringStrength, "IntegratedSpringStrength", WireType.UInt8, -1, -1, StructGroup.Effect, 7, "%", "0..100:Documented", FieldDangerClass.Ordinary, Cand, Intro2414),
    ];

    private static string SemanticOf(FieldDescriptor f)
    {
        if (!f.AllowedValues.IsDefaultOrEmpty)
            return "allowed:" + string.Join(",", f.AllowedValues.OrderBy(v => v));
        return f.Semantic is { } s ? $"{s.Min}..{s.Max}:{s.Source}" : "none";
    }

    [Fact]
    public void Catalog_MatchesIndependentReferenceTable()
    {
        Assert.Equal(41, Reference.Length);
        Assert.Equal(Reference.Length, FieldCatalog.All.Length);
        foreach (var e in Reference)
        {
            var f = FieldCatalog.Get(e.Id);
            Assert.Equal(e.Name, f.Name);
            Assert.Equal(e.Wire, f.WireType);
            Assert.Equal(e.IndexMin < 0 ? null : e.IndexMin, f.IndexMin);
            Assert.Equal(e.IndexMax < 0 ? null : e.IndexMax, f.IndexMax);
            Assert.Equal(e.Group, f.Group);
            Assert.Equal(e.Offset < 0 ? null : e.Offset, f.StructOffset);
            Assert.Equal(e.Unit, f.Unit);
            Assert.Equal(e.Semantic, SemanticOf(f));
            Assert.Equal(e.Danger, f.DangerClass);
            Assert.Equal(e.License, f.License);
            Assert.Equal(e.Introduced, $"{f.IntroducedIn.Major}.{f.IntroducedIn.Minor}.{f.IntroducedIn.Patch}");
            Assert.False(string.IsNullOrWhiteSpace(f.EvidenceNote));
        }
    }
}
