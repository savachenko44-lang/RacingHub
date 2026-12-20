using System.Collections.Immutable;

namespace FFBeast.Core.Protocol;

/// <summary>
/// Static catalog of the 41 documented fields. Semantic ranges cite their source;
/// where official sources conflict (U6/U7/U8) the range is the policy intersection and
/// the conflict is recorded in <see cref="FieldDescriptor.EvidenceNote"/>.
/// </summary>
public static class FieldCatalog
{
    private static readonly FirmwareReleaseTriplet R2414 = new(24, 1, 4);
    private static readonly FirmwareReleaseTriplet R2415 = new(24, 1, 5);

    private static FieldDescriptor D(
        FieldId id, string name, WireType wire, StructGroup group, int? offset, string unit,
        SemanticRange? semantic, long[]? allowed, FieldDangerClass danger,
        LicenseRequirement license = LicenseRequirement.ProCandidate,
        FirmwareReleaseTriplet? introduced = null, int? indexMin = null, int? indexMax = null,
        string evidence = "")
        => new(id, name, wire, group, offset, unit, semantic,
            allowed is null ? ImmutableArray<long>.Empty : ImmutableArray.Create(allowed),
            danger, license, introduced ?? R2414, indexMin, indexMax, evidence);

    private static SemanticRange Pct() => new(0, 100, RangeSource.Documented);
    private static string NoEvidence => "Field-level license evidence: none in official sources (default-deny candidate only).";

    /// <summary>All 41 documented fields as an immutable array. Ids 14, 40, 42 and &gt;= 44 do not exist.</summary>
    public static ImmutableArray<FieldDescriptor> All { get; } = ImmutableArray.Create(new FieldDescriptor[]
    {
        D(FieldId.DirectXConstantDirection, "DirectXConstantDirection", WireType.Int8, StructGroup.Effect, 10, "dimensionless", null, [-1, 1], FieldDangerClass.Dangerous,
            evidence: "Docs: -1/+1. Rust UI effectively 0/1 (U6 conflict); 0 is rejected by validation until confirmed."),
        D(FieldId.DirectXSpringStrength, "DirectXSpringStrength", WireType.UInt8, StructGroup.Effect, 11, "%", Pct(), null, FieldDangerClass.Ordinary, evidence: NoEvidence),
        D(FieldId.DirectXConstantStrength, "DirectXConstantStrength", WireType.UInt8, StructGroup.Effect, 12, "%", Pct(), null, FieldDangerClass.Ordinary, evidence: NoEvidence),
        D(FieldId.DirectXPeriodicStrength, "DirectXPeriodicStrength", WireType.UInt8, StructGroup.Effect, 13, "%", Pct(), null, FieldDangerClass.Ordinary, evidence: NoEvidence),
        D(FieldId.TotalEffectStrength, "TotalEffectStrength", WireType.UInt8, StructGroup.Effect, 6, "%", Pct(), null, FieldDangerClass.Dangerous, evidence: NoEvidence),
        D(FieldId.MotionRange, "MotionRange", WireType.UInt16, StructGroup.Effect, 0, "deg", new SemanticRange(180, 2700, RangeSource.ReferenceUi), null, FieldDangerClass.Dangerous,
            evidence: "Owner-approved shipped Setup ranges (2026-12-12): min 180 both licenses; Light max 1080 (owner visual + policy cap), PRO max 2700 (set+saved in shipped Setup PRO, read back 2700 after Save). Semantic range here is the PRO editing bound; the Light 1080 cap is enforced by compatibility policy + Light RangeAdmission, not by this descriptor. Firmware-proven maximum beyond 2700 remains Unknown."),
        D(FieldId.SoftStopStrength, "SoftStopStrength", WireType.UInt8, StructGroup.Effect, 9, "%", Pct(), null, FieldDangerClass.Dangerous, evidence: NoEvidence),
        D(FieldId.SoftStopRange, "SoftStopRange", WireType.UInt8, StructGroup.Effect, 8, "deg", new SemanticRange(1, 45, RangeSource.ReferenceUi), null, FieldDangerClass.Dangerous,
            evidence: "Docs: degrees added on top of MotionRange. Owner-approved shipped Setup range 1-45 (2026-12-12) takes priority over repo-snapshot UI (0-255) and PitHouse (1-45 coincides); firmware maximum beyond the approved UI range remains Unknown."),
        D(FieldId.StaticDampeningStrength, "StaticDampeningStrength", WireType.UInt16, StructGroup.Effect, 2, "%", Pct(), null, FieldDangerClass.Ordinary, evidence: NoEvidence),
        D(FieldId.SoftStopDampeningStrength, "SoftStopDampeningStrength", WireType.UInt16, StructGroup.Effect, 4, "%", Pct(), null, FieldDangerClass.Dangerous, evidence: NoEvidence),
        D(FieldId.DynamicDampeningStrength, "DynamicDampeningStrength", WireType.UInt16, StructGroup.Effect, 14, "%", Pct(), null, FieldDangerClass.Dangerous,
            LicenseRequirement.ProOnlyCandidate, R2415,
            evidence: "Downloads RC.24.1.5: returned to PRO. C++ reference has no field (U2). E12.3/D6: bytes 14-15 are decoded from the fixed 64-byte layout on every tuple (no version gate); presence is the layout itself, validated by Report ID + length. Write admission stays license-gated (PRO) and read-back-verified; semantic read confirmed on hardware only for (1,26,1,1) PRO."),
        D(FieldId.ForceEnabled, "ForceEnabled", WireType.UInt8, StructGroup.Hardware, 5, "bool", null, [0, 1], FieldDangerClass.Dangerous, evidence: NoEvidence),
        D(FieldId.DebugTorque, "DebugTorque", WireType.UInt8, StructGroup.Hardware, 6, "bool", null, [0, 1], FieldDangerClass.Dangerous,
            evidence: "Setup docs ('debug force'): drives joystick axes with debug forces. E8.5.0/N10: ordinary diagnostic setting (owner definition, not a physical check); DenyAlways removed as permanent policy - admission still requires proof (E8.5.1), removal alone grants no write."),
        D(FieldId.AmplifierGain, "AmplifierGain", WireType.UInt8, StructGroup.Hardware, 7, "enum", null, [0, 1, 2, 3], FieldDangerClass.Engineering,
            LicenseRequirement.DenyAlways,
            evidence: "Docs enum 0=80,1=40,2=20,3=10. E8.5.0/N7 + Setup-as-reference (R2-04): absent in the original Setup UI for the observed tuple - excluded from write and not offered in Racing Hub until a separate owner decision; reading remains supported."),
        D(FieldId.CalibrationMagnitude, "CalibrationMagnitude", WireType.UInt8, StructGroup.Hardware, 8, "%", Pct(), null, FieldDangerClass.Dangerous, evidence: NoEvidence),
        D(FieldId.CalibrationSpeed, "CalibrationSpeed", WireType.UInt8, StructGroup.Hardware, 9, "%", Pct(), null, FieldDangerClass.Dangerous, evidence: NoEvidence),
        D(FieldId.PowerLimit, "PowerLimit", WireType.UInt8, StructGroup.Hardware, 10, "%", Pct(), null, FieldDangerClass.Dangerous, evidence: NoEvidence),
        D(FieldId.BrakingLimit, "BrakingLimit", WireType.UInt8, StructGroup.Hardware, 11, "%", Pct(), null, FieldDangerClass.Dangerous, evidence: NoEvidence),
        D(FieldId.PositionSmoothing, "PositionSmoothing", WireType.UInt8, StructGroup.Hardware, 12, "%", new SemanticRange(0, 100, RangeSource.PolicyIntersection), null, FieldDangerClass.Dangerous,
            evidence: "Docs struct comment 0-100% vs Rust UI max 255 (U7); policy uses the documented intersection."),
        D(FieldId.SpeedBufferSize, "SpeedBufferSize", WireType.UInt8, StructGroup.Hardware, 13, "samples", new SemanticRange(2, 32, RangeSource.ReferenceUi), null, FieldDangerClass.Dangerous,
            evidence: "Owner-approved shipped Setup PRO visual range 2-32 step 1 (2026-12-12); repo-snapshot UI showed 1-255 and PitHouse 2-32 — shipped binary wins. Docs describe the effect only qualitatively; firmware range beyond the approved UI range remains Unknown."),
        D(FieldId.EncoderDirection, "EncoderDirection", WireType.Int8, StructGroup.Hardware, 14, "dimensionless", null, [-1, 1], FieldDangerClass.Engineering,
            evidence: "Docs -1/+1; 0 rejected until confirmed (U6)."),
        D(FieldId.ForceDirection, "ForceDirection", WireType.Int8, StructGroup.Hardware, 15, "dimensionless", null, [-1, 1], FieldDangerClass.Engineering,
            evidence: "Docs -1/+1; 0 rejected until confirmed (U6)."),
        D(FieldId.PolePairs, "PolePairs", WireType.UInt8, StructGroup.Hardware, 16, "pairs", new SemanticRange(1, 99, RangeSource.ReferenceUi), null, FieldDangerClass.Engineering,
            evidence: "Owner-approved range 1-99 (2026-12-12, shipped Setup priority over repo snapshot 1-50 / PitHouse 1-99). Agreed Racing Hub limitation: values outside 1-99 are never written, truncated or converted."),
        D(FieldId.EncoderCPR, "EncoderCPR", WireType.UInt16, StructGroup.Hardware, 0, "imp/rev", new SemanticRange(1, 65535, RangeSource.ReferenceUi), null, FieldDangerClass.Engineering,
            evidence: "Owner-approved range 1-65535 (2026-12-12; wire u16 with Setup minimum 1 — 0 stays an engineering-gate concern and is never written/truncated)."),
        D(FieldId.PGain, "PGain", WireType.UInt8, StructGroup.Hardware, 4, "gain", new SemanticRange(0, 100, RangeSource.ReferenceUi), null, FieldDangerClass.Engineering,
            evidence: "Range from reference UI only, not firmware proof."),
        D(FieldId.IGain, "IGain", WireType.UInt16, StructGroup.Hardware, 2, "gain", new SemanticRange(0, 500, RangeSource.ReferenceUi), null, FieldDangerClass.Engineering,
            evidence: "Range from reference UI only, not firmware proof."),
        D(FieldId.ExtensionMode, "ExtensionMode", WireType.UInt8, StructGroup.Gpio, 0, "enum", null, [0, 1], FieldDangerClass.Engineering,
            evidence: "Docs/C++ enum 0=None,1=Custom; Rust/PitHouse expose 2-5, but original Setup (R2-04, RC.26.1.1 PRO) offers only Disabled/Custom - values >1 are not offered or written in Racing Hub."),
        D(FieldId.PinMode, "PinMode", WireType.UInt8, StructGroup.Gpio, 1, "enum", new SemanticRange(0, 10, RangeSource.Documented), null, FieldDangerClass.Engineering,
            indexMin: 0, indexMax: 9, evidence: "Docs PinModeEnum 0-10; indices 0-9. R2-04 shipped-Setup matrix (owner-confirmed 2026-12-12): per-input mode lists differ (Encoder Z0/Z1 exclude Analog and Generic button; Braking PWM (8) present only in the Pin 8 list, idx 7 — admitted for idx 7 after the PIN8 hardware proof 2026-12-14 (exact 0<->8 deferred transitions, flash-persisted, RC.26.1.1 PRO, MKS XDRIVE MINI V1.0); label-to-raw correspondence otherwise NOT proven (TGT-IDX)."),
        D(FieldId.ButtonMode, "ButtonMode", WireType.UInt8, StructGroup.Gpio, 11, "enum", null, [0, 1, 2], FieldDangerClass.Engineering,
            indexMin: 0, indexMax: 31, evidence: "Docs enum 0-4; values 3/4 marked 'Not implemented' in C++ reference - only 0-2 allowed. R2-04: Setup groups Gpio buttons 1-8 / Shift register 1-3 (9-16/17-24/25-32), modes Disabled/Normal/Inverted; raw-index correspondence not proven (TGT-IDX)."),
        D(FieldId.SpiMode, "SpiMode", WireType.UInt8, StructGroup.Gpio, 43, "enum", new SemanticRange(0, 3, RangeSource.Documented), null, FieldDangerClass.Engineering, evidence: "Docs enum 0-3."),
        D(FieldId.SpiLatchMode, "SpiLatchMode", WireType.UInt8, StructGroup.Gpio, 44, "enum", null, [0, 1], FieldDangerClass.Engineering, evidence: "Docs enum."),
        D(FieldId.SpiLatchDelay, "SpiLatchDelay", WireType.UInt8, StructGroup.Gpio, 45, "us", new SemanticRange(1, 10, RangeSource.ReferenceUi), null, FieldDangerClass.Engineering, evidence: "Docs: microseconds. Owner-approved shipped Setup range 1-10 (2026-12-12) takes priority over repo-snapshot UI default 0-100 and PitHouse 0-50; the historical 10->20 trial value remains exact-pair evidence outside the approved editing range."),
        D(FieldId.SpiClkPulseLength, "SpiClkPulseLength", WireType.UInt8, StructGroup.Gpio, 46, "us", new SemanticRange(1, 10, RangeSource.ReferenceUi), null, FieldDangerClass.Engineering, evidence: "Docs: microseconds. Owner-approved shipped Setup range 1-10 (2026-12-12) takes priority over repo-snapshot UI default 0-100 and PitHouse 0-50."),
        D(FieldId.AdcMinDeadZone, "AdcMinDeadZone", WireType.UInt16, StructGroup.Adc, 0, "counts", new SemanticRange(0, 32767, RangeSource.ReferenceUi), null, FieldDangerClass.Engineering,
            indexMin: 0, indexMax: 2, evidence: "Range from reference UI; naming min/deadzone conflicts (U7)."),
        D(FieldId.AdcMaxDeadZone, "AdcMaxDeadZone", WireType.UInt16, StructGroup.Adc, 6, "counts", new SemanticRange(0, 32767, RangeSource.ReferenceUi), null, FieldDangerClass.Engineering,
            indexMin: 0, indexMax: 2, evidence: "Range from reference UI."),
        D(FieldId.AdcToButtonLow, "AdcToButtonLow", WireType.UInt8, StructGroup.Adc, 15, "%", Pct(), null, FieldDangerClass.Engineering,
            indexMin: 0, indexMax: 2, evidence: "Docs: percent point; 0 disables."),
        D(FieldId.AdcToButtonHigh, "AdcToButtonHigh", WireType.UInt8, StructGroup.Adc, 18, "%", Pct(), null, FieldDangerClass.Engineering,
            indexMin: 0, indexMax: 2, evidence: "Docs: percent point; 100 disables."),
        D(FieldId.AdcSmoothing, "AdcSmoothing", WireType.UInt8, StructGroup.Adc, 12, "%", Pct(), null, FieldDangerClass.Engineering,
            indexMin: 0, indexMax: 2, evidence: "Docs: divide by 100 for normalized ratio."),
        D(FieldId.AdcInvert, "AdcInvert", WireType.UInt8, StructGroup.Adc, 21, "bool", null, [0, 1], FieldDangerClass.Engineering,
            indexMin: 0, indexMax: 2, evidence: "Docs: 0 or 1."),
        D(FieldId.ResetCenterOnZ0, "ResetCenterOnZ0", WireType.UInt8, StructGroup.None, null, "bool", null, null, FieldDangerClass.Engineering,
            LicenseRequirement.DenyAlways, evidence: "Write-only in references, absent from structs; encoder excluded from MVP (H-04)."),
        D(FieldId.IntegratedSpringStrength, "IntegratedSpringStrength", WireType.UInt8, StructGroup.Effect, 7, "%", Pct(), null, FieldDangerClass.Ordinary,
            evidence: "Introduced in RC.24.1.4 (Downloads). Field-level license evidence: none."),
    });

    public static FieldDescriptor Get(FieldId id)
        => All.FirstOrDefault(f => f.Id == id) ?? throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown field id.");

    public static bool TryGet(FieldId id, out FieldDescriptor? descriptor)
    {
        descriptor = All.FirstOrDefault(f => f.Id == id);
        return descriptor is not null;
    }

    public static bool TryGetByWireId(byte wireId, out FieldDescriptor? descriptor)
    {
        descriptor = All.FirstOrDefault(f => f.WireId == wireId);
        return descriptor is not null;
    }
}
