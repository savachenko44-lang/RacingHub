using System.Collections.Immutable;
using FFBeast.Core.Protocol;

namespace FFBeast.Core.Settings;

/// <summary>Kind of a proof-registry entry (E8.5.1 R3): a physically observed exact
/// transition, or a justified admission range built from protocol + semantic +
/// Setup-reference limits plus group bench evidence.</summary>
public enum ProofKind
{
    ExactTransition,
    RangeAdmission,
}

/// <summary>
/// One immutable proof entry: exact firmware tuple + license state + field scope.
/// Construction is internal to FFBeast.Core: production callers cannot fabricate
/// entries; entries are added by code changes after owner-approved bench waves.
/// An ExactTransition entry never implies a range; a RangeAdmission entry never
/// claims each value was physically exercised.
/// </summary>
public sealed class ProofEntry
{
    internal ProofEntry(
        ProofKind kind, FieldId field, FirmwareVersion tuple, bool isRegistered,
        int? index, long? from, long? to, long min, long max,
        ImmutableArray<long> allowedValues, string evidence)
    {
        Kind = kind;
        Field = field;
        Tuple = tuple;
        IsRegistered = isRegistered;
        Index = index;
        From = from;
        To = to;
        Min = min;
        Max = max;
        AllowedValues = allowedValues;
        Evidence = evidence;
    }

    public ProofKind Kind { get; }
    public FieldId Field { get; }
    public FirmwareVersion Tuple { get; }
    public bool IsRegistered { get; }
    /// <summary>Exact index for index-scoped entries; null = any catalog index of the field.</summary>
    public int? Index { get; }
    public long? From { get; }
    public long? To { get; }
    public long Min { get; }
    public long Max { get; }
    public ImmutableArray<long> AllowedValues { get; }
    public string Evidence { get; }

    internal static ProofEntry Exact(
        FieldId field, FirmwareVersion tuple, bool isRegistered, int index, long from, long to, string evidence)
        => new(ProofKind.ExactTransition, field, tuple, isRegistered, index, from, to, to, to, [], evidence);

    internal static ProofEntry Range(
        FieldId field, FirmwareVersion tuple, bool isRegistered, long min, long max, string evidence, int? index = null)
        => new(ProofKind.RangeAdmission, field, tuple, isRegistered, index, null, null, min, max, [], evidence);

    internal static ProofEntry Values(
        FieldId field, FirmwareVersion tuple, bool isRegistered, long[] allowedValues, string evidence, int? index = null)
        => new(ProofKind.RangeAdmission, field, tuple, isRegistered, index, null, null,
            long.MinValue, long.MaxValue, ImmutableArray.Create(allowedValues), evidence);

    public bool MatchesField(FieldId field, FirmwareVersion tuple, bool isRegistered)
        => Field == field && Tuple.Equals(tuple) && IsRegistered == isRegistered;

    public bool MatchesValue(FieldId field, FirmwareVersion tuple, bool isRegistered, int index, long value)
    {
        if (!MatchesField(field, tuple, isRegistered))
        {
            return false;
        }

        if (Kind == ProofKind.ExactTransition)
        {
            return Index == index && To == value;
        }

        if (Index is not null && Index.Value != index)
        {
            return false;
        }

        return !AllowedValues.IsDefaultOrEmpty
            ? AllowedValues.Contains(value)
            : value >= Min && value <= Max;
    }

    public bool MatchesTransition(
        FieldId field, FirmwareVersion tuple, bool isRegistered, int index, long from, long to)
        => Kind == ProofKind.ExactTransition
           && MatchesField(field, tuple, isRegistered)
           && Index == index && From == from && To == to;

    // E12.3 (D6): license-scoped matching ignoring the firmware tuple. The
    // registry entries remain bench evidence recorded on the proven tuple;
    // product admission on other tuples uses field+license availability and
    // is judged by attempt+read-back (see FirmwareCompatibility.Evaluate).
    // Exact-tuple matching above is unchanged for bench/trial paths.
    public bool MatchesFieldForLicense(FieldId field, bool isRegistered)
        => Field == field && IsRegistered == isRegistered;

    public bool MatchesValueForLicense(FieldId field, bool isRegistered, int index, long value)
    {
        if (!MatchesFieldForLicense(field, isRegistered))
        {
            return false;
        }

        if (Kind == ProofKind.ExactTransition)
        {
            return Index == index && To == value;
        }

        if (Index is not null && Index.Value != index)
        {
            return false;
        }

        return !AllowedValues.IsDefaultOrEmpty
            ? AllowedValues.Contains(value)
            : value >= Min && value <= Max;
    }

    public bool MatchesTransitionForLicense(
        FieldId field, bool isRegistered, int index, long from, long to)
        => Kind == ProofKind.ExactTransition
           && MatchesFieldForLicense(field, isRegistered)
           && Index == index && From == from && To == to;
}

/// <summary>
/// Immutable per-field proof registry (E8.5.1; E8.6 two-layer admission).
/// Baseline contains the hardware-proven exact transitions from E6/E7b,
/// E8.5.2 waves and the E8.5.3 Light cycle, scoped to the exact tuple
/// (1,26,1,1) per license, plus RangeAdmission entries whose evidence cites
/// the range source separately from the mechanism proof points. No external
/// file is trusted.
/// </summary>
public sealed class ProofRegistry
{
    private static readonly FirmwareVersion BenchTuple = new(1, 26, 1, 1);

    internal ProofRegistry(IEnumerable<ProofEntry> entries)
        => Entries = ImmutableArray.Create([.. entries]);

    public ImmutableArray<ProofEntry> Entries { get; }

    /// <summary>Baseline registry built into Core. E6/E7b exact pairs first, then the
    /// E8.5.2/E8.5.3 hardware-proven exact transitions and range admissions (E8.6,
    /// two-layer policy: mechanism from hardware trials per license; range from the
    /// catalog/Setup sources cited in each entry's evidence — tested points are never
    /// presented as proof of the whole range).</summary>
    public static ProofRegistry Baseline { get; } = BuildBaseline();

    private static ProofRegistry BuildBaseline()
    {
        var entries = new List<ProofEntry>
        {
            ProofEntry.Exact(FieldId.StaticDampeningStrength, BenchTuple, true, 0, 2, 3,
                "E6/E7b hardware: StaticDampeningStrength 2->3 write+read-back+visual, persisted through Save+power-cycle (RC.26.1.1 PRO)"),
            ProofEntry.Exact(FieldId.StaticDampeningStrength, BenchTuple, true, 0, 3, 2,
                "E6/E7b hardware: StaticDampeningStrength 3->2 restore write+read-back, persisted through Save+power-cycle (RC.26.1.1 PRO)"),
            ProofEntry.Exact(FieldId.PGain, BenchTuple, true, 0, 10, 11,
                "E6 hardware: PGain 10->11 write+read-back+visual (RC.26.1.1 PRO)"),
            ProofEntry.Exact(FieldId.PGain, BenchTuple, true, 0, 11, 10,
                "E6 hardware: PGain 11->10 restore write+read-back (RC.26.1.1 PRO)"),
        };

        void Pair(FieldId field, long a, long b, bool registered, string source, bool flashPersisted = true)
        {
            string lic = registered ? "PRO" : "Light";
            string kind = flashPersisted ? "FlashPersisted" : "RAM-verified write+read-back+restore (flash persistence not separately proven)";
            entries.Add(ProofEntry.Exact(field, BenchTuple, registered, 0, a, b,
                $"{source}: {field} {a}->{b} {kind} (RC.26.1.1 {lic})"));
            entries.Add(ProofEntry.Exact(field, BenchTuple, registered, 0, b, a,
                $"{source}: {field} {b}->{a} restore {kind} (RC.26.1.1 {lic})"));
        }
        void Range(FieldId field, long min, long max, bool registered, string evidence)
            => entries.Add(ProofEntry.Range(field, BenchTuple, registered, min, max, evidence));
        void Values(FieldId field, long[] values, bool registered, string evidence)
            => entries.Add(ProofEntry.Values(field, BenchTuple, registered, values, evidence));

        const string ProSrc = "E8.5.2/E8.5.3 hardware";
        // RAM-only proven in PRO waves (no Save in those cycles): mechanism admission
        // must not be withheld for lack of FlashPersisted (owner decision, E8.6 stage 2).
        Pair(FieldId.DirectXConstantDirection, -1, 1, true, ProSrc, flashPersisted: false);
        Pair(FieldId.DirectXSpringStrength, 0, 50, true, ProSrc);
        Pair(FieldId.DirectXConstantStrength, 100, 50, true, ProSrc);
        Pair(FieldId.DirectXPeriodicStrength, 30, 60, true, ProSrc);
        Pair(FieldId.TotalEffectStrength, 100, 50, true, ProSrc);
        Pair(FieldId.MotionRange, 540, 720, true, ProSrc, flashPersisted: false);
        Pair(FieldId.SoftStopStrength, 100, 50, true, ProSrc);
        Pair(FieldId.SoftStopRange, 10, 20, true, ProSrc, flashPersisted: false);
        Pair(FieldId.SoftStopDampeningStrength, 0, 5, true, ProSrc);
        Pair(FieldId.DynamicDampeningStrength, 12, 50, true, ProSrc);
        Pair(FieldId.ForceEnabled, 1, 0, true, ProSrc);
        Pair(FieldId.DebugTorque, 0, 1, true, ProSrc, flashPersisted: false);
        Pair(FieldId.CalibrationMagnitude, 5, 10, true, ProSrc, flashPersisted: false);
        Pair(FieldId.CalibrationSpeed, 100, 50, true, ProSrc, flashPersisted: false);
        Pair(FieldId.PowerLimit, 50, 30, true, ProSrc);
        Pair(FieldId.BrakingLimit, 30, 20, true, ProSrc);
        Pair(FieldId.PositionSmoothing, 0, 10, true, ProSrc);
        Pair(FieldId.SpeedBufferSize, 2, 4, true, ProSrc);
        Pair(FieldId.EncoderDirection, 1, -1, true, ProSrc);
        Pair(FieldId.ForceDirection, 1, -1, true, ProSrc);
        Pair(FieldId.PolePairs, 15, 16, true, ProSrc);
        Pair(FieldId.EncoderCPR, 4096, 4095, true, ProSrc);
        Pair(FieldId.IGain, 100, 110, true, ProSrc, flashPersisted: false);
        Pair(FieldId.IntegratedSpringStrength, 0, 5, true, ProSrc);

        foreach (FieldId f in new[]
        {
            FieldId.DirectXSpringStrength, FieldId.DirectXConstantStrength, FieldId.DirectXPeriodicStrength,
            FieldId.TotalEffectStrength, FieldId.SoftStopStrength, FieldId.StaticDampeningStrength,
            FieldId.SoftStopDampeningStrength, FieldId.CalibrationMagnitude, FieldId.CalibrationSpeed,
            FieldId.PowerLimit, FieldId.BrakingLimit, FieldId.IntegratedSpringStrength,
        })
            Range(f, 0, 100, true, "range 0-100 catalog documented; mechanism hardware-confirmed at exact transitions (RC.26.1.1 PRO)");
        Values(FieldId.DirectXConstantDirection, [-1, 1], true, "allowed values {-1,1} catalog; mechanism hardware-confirmed (RC.26.1.1 PRO)");
        Values(FieldId.ForceEnabled, [0, 1], true, "allowed values {0,1} catalog; mechanism hardware-confirmed deferred (RC.26.1.1 PRO)");
        Values(FieldId.DebugTorque, [0, 1], true, "allowed values {0,1} catalog; mechanism hardware-confirmed (RC.26.1.1 PRO)");
        // E12.3 R5: both directions carry exact entries above; a Values entry
        // (like DirectXConstantDirection) makes the -1/1 set range-admitted so
        // the UI editability gate (HasRangeAdmission) allows editing. License
        // availability and catalog allowed-values remain the admission rules.
        Values(FieldId.EncoderDirection, [-1, 1], true, "allowed values {-1,1} catalog; mechanism hardware-confirmed at exact transitions (RC.26.1.1 PRO)");
        Values(FieldId.ForceDirection, [-1, 1], true, "allowed values {-1,1} catalog; mechanism hardware-confirmed at exact transitions (RC.26.1.1 PRO)");
        Range(FieldId.PGain, 0, 100, true, "range 0-100 reference UI; mechanism hardware-confirmed at 10<->11 (RC.26.1.1 PRO)");
        Range(FieldId.IGain, 0, 500, true, "range 0-500 reference UI; mechanism hardware-confirmed at 100<->110 (RC.26.1.1 PRO)");
        Range(FieldId.PositionSmoothing, 0, 100, true, "range 0-100 policy intersection (catalog); mechanism hardware-confirmed at 0<->10 (RC.26.1.1 PRO)");
        Range(FieldId.DynamicDampeningStrength, 0, 100, true, "range 0-100 catalog documented; mechanism + persistence hardware-confirmed at 12<->50 incl. Save cycles (RC.26.1.1 PRO); Light remains locked (no Light proof)");

        // E8.6 PRO Range & Units Correction (owner-approved shipped-Setup ranges
        // 2026-12-12): mechanism proven at the exact pairs above; intermediate
        // values are admitted by the approved range, not claimed as tested.
        Range(FieldId.MotionRange, 180, 2700, true, "range 180-2700 owner-approved shipped Setup PRO; 2700 set+saved in original Setup and read back (hardware 2026-12-12); mechanism hardware-confirmed at 540<->720 (RC.26.1.1 PRO)");
        Range(FieldId.SoftStopRange, 1, 45, true, "range 1-45 owner-approved shipped Setup; mechanism hardware-confirmed at 10<->20 (RC.26.1.1 PRO)");
        Range(FieldId.SpeedBufferSize, 2, 32, true, "range 2-32 owner-approved shipped Setup PRO visual 2026-12-12; mechanism hardware-confirmed at 2<->4 (RC.26.1.1 PRO)");
        Range(FieldId.PolePairs, 1, 99, true, "range 1-99 owner-approved; mechanism hardware-confirmed at 15<->16 (RC.26.1.1 PRO)");
        Range(FieldId.EncoderCPR, 1, 65535, true, "range 1-65535 owner-approved (wire u16, Setup min 1); mechanism hardware-confirmed at 4096<->4095 (RC.26.1.1 PRO)");

        // E8.6 periphery (PRO): SPI/ButtonMode/ADC mechanisms proven in W6 waves.
        Pair(FieldId.ExtensionMode, 0, 1, true, "E8.5.3 hardware");
        Pair(FieldId.SpiMode, 0, 1, true, ProSrc, flashPersisted: false);
        Pair(FieldId.SpiLatchMode, 0, 1, true, ProSrc, flashPersisted: false);
        Pair(FieldId.SpiLatchDelay, 10, 20, true, ProSrc, flashPersisted: false);
        Pair(FieldId.SpiClkPulseLength, 2, 5, true, ProSrc, flashPersisted: false);
        Range(FieldId.SpiLatchDelay, 1, 10, true, "range 1-10 owner-approved shipped Setup; mechanism hardware-confirmed at 10<->20 RAM (RC.26.1.1 PRO); the 20 endpoint remains exact-pair evidence outside the approved editing range");
        Range(FieldId.SpiClkPulseLength, 1, 10, true, "range 1-10 owner-approved shipped Setup; mechanism hardware-confirmed at 2<->5 RAM (RC.26.1.1 PRO)");
        Values(FieldId.ExtensionMode, [0, 1], true, "allowed values {0=Disabled,1=Custom} original Setup (RC.26.1.1 PRO); mechanism hardware-confirmed");
        Range(FieldId.SpiMode, 0, 3, true, "range 0-3 catalog documented; mechanism hardware-confirmed at 0<->1 (RC.26.1.1 PRO)");
        Values(FieldId.SpiLatchMode, [0, 1], true, "allowed values {0,1} catalog; mechanism hardware-confirmed at 0<->1 (RC.26.1.1 PRO)");
        Values(FieldId.ButtonMode, [0, 1, 2], true, "allowed write values {0,1,2} catalog (3/4 not implemented); mechanism hardware-confirmed at idx4/idx31 1<->2 (RC.26.1.1 PRO)");
        Range(FieldId.AdcMinDeadZone, 0, 32767, true, "range 0-32767 reference UI; mechanism hardware-confirmed at idx1 (RC.26.1.1 PRO)");
        Range(FieldId.AdcMaxDeadZone, 0, 32767, true, "range 0-32767 reference UI; mechanism hardware-confirmed at idx1 (RC.26.1.1 PRO)");
        Range(FieldId.AdcToButtonLow, 0, 100, true, "range 0-100 catalog documented; mechanism hardware-confirmed at idx1 (RC.26.1.1 PRO)");
        Range(FieldId.AdcToButtonHigh, 0, 100, true, "range 0-100 catalog documented; mechanism hardware-confirmed at idx1 (RC.26.1.1 PRO)");
        Range(FieldId.AdcSmoothing, 0, 100, true, "range 0-100 catalog documented; mechanism hardware-confirmed at idx1 (RC.26.1.1 PRO)");
        Values(FieldId.AdcInvert, [0, 1], true, "allowed values {0,1} catalog; mechanism hardware-confirmed at idx1 (RC.26.1.1 PRO)");

        // E2 follow-up (2026-12-14): Braking PWM exact transitions at Pin 8
        // (idx 7) hardware-proven on MKS XDRIVE MINI V1.0 (RC.26.1.1 PRO):
        // deferred apply, Save+boot applied with single-field diff, persisted
        // through a full power cycle, restore to baseline; original Setup
        // visually confirmed Pin 8 = Braking PWM. Product admission of value
        // 8 remains per-input-list based (idx 7 only), like every other
        // PinMode mode; these entries record the exact hardware evidence.
        entries.Add(ProofEntry.Exact(FieldId.PinMode, BenchTuple, true, 7, 0, 8,
            "PIN8 hardware check 2026-12-14: PinMode[7] 0->8 deferred apply, Save+boot applied single-field diff, persisted through full power cycle (RC.26.1.1 PRO, MKS XDRIVE MINI V1.0)"));
        entries.Add(ProofEntry.Exact(FieldId.PinMode, BenchTuple, true, 7, 8, 0,
            "PIN8 hardware check 2026-12-14: PinMode[7] 8->0 deferred restore, Save+boot baseline diff=0, persisted through full power cycle (RC.26.1.1 PRO, MKS XDRIVE MINI V1.0)"));

        const string LightSrc = "E8.5.3 Light hardware";
        Pair(FieldId.DirectXConstantDirection, -1, 1, false, LightSrc);
        Pair(FieldId.TotalEffectStrength, 100, 50, false, LightSrc);
        Pair(FieldId.MotionRange, 540, 1080, false, LightSrc);
        Pair(FieldId.StaticDampeningStrength, 2, 3, false, LightSrc);
        Pair(FieldId.ForceEnabled, 1, 0, false, LightSrc);
        Pair(FieldId.DebugTorque, 0, 1, false, LightSrc);
        Pair(FieldId.CalibrationMagnitude, 5, 10, false, LightSrc);
        Pair(FieldId.PowerLimit, 50, 30, false, LightSrc);
        Pair(FieldId.BrakingLimit, 30, 20, false, LightSrc);
        Pair(FieldId.EncoderDirection, 1, -1, false, LightSrc);
        Pair(FieldId.ForceDirection, 1, -1, false, LightSrc);
        Pair(FieldId.PolePairs, 15, 16, false, LightSrc);
        Pair(FieldId.EncoderCPR, 4096, 4095, false, LightSrc);
        Pair(FieldId.PGain, 10, 11, false, LightSrc);
        Pair(FieldId.IGain, 100, 110, false, LightSrc);

        foreach (FieldId f in new[]
        {
            FieldId.TotalEffectStrength, FieldId.StaticDampeningStrength, FieldId.CalibrationMagnitude,
            FieldId.PowerLimit, FieldId.BrakingLimit,
        })
            Range(f, 0, 100, false, "range 0-100 catalog documented; mechanism hardware-confirmed at exact transitions (RC.26.1.1 Light)");
        Values(FieldId.DirectXConstantDirection, [-1, 1], false, "allowed values {-1,1} catalog; mechanism hardware-confirmed (RC.26.1.1 Light)");
        Values(FieldId.ForceEnabled, [0, 1], false, "allowed values {0,1} catalog; mechanism hardware-confirmed deferred (RC.26.1.1 Light)");
        Values(FieldId.DebugTorque, [0, 1], false, "allowed values {0,1} catalog; mechanism hardware-confirmed (RC.26.1.1 Light)");
        Values(FieldId.EncoderDirection, [-1, 1], false, "allowed values {-1,1} catalog; mechanism hardware-confirmed at exact transitions (RC.26.1.1 Light)");
        Values(FieldId.ForceDirection, [-1, 1], false, "allowed values {-1,1} catalog; mechanism hardware-confirmed at exact transitions (RC.26.1.1 Light)");
        Range(FieldId.PGain, 0, 100, false, "range 0-100 reference UI; mechanism hardware-confirmed at 10<->11 (RC.26.1.1 Light)");
        Range(FieldId.IGain, 0, 500, false, "range 0-500 reference UI; mechanism hardware-confirmed at 100<->110 (RC.26.1.1 Light)");
        Range(FieldId.MotionRange, 180, 1080, false,
            "upper bound 1080 original Setup Light visual (owner 2026-12-11); lower bound 180 is the Racing Hub conservative slider minimum (reference range corroboration only, not Setup-established); mechanism hardware-confirmed at 540<->1080");
        Range(FieldId.PolePairs, 1, 99, false, "range 1-99 owner-approved; mechanism hardware-confirmed at 15<->16 (RC.26.1.1 Light)");
        Range(FieldId.EncoderCPR, 1, 65535, false, "range 1-65535 owner-approved (wire u16, Setup min 1); mechanism hardware-confirmed at 4096<->4095 (RC.26.1.1 Light)");

        return new ProofRegistry(entries);
    }

    internal static ProofRegistry FromLegacyProofs(IEnumerable<WriteProof> proofs)
    {
        var entries = new List<ProofEntry>();
        foreach (WriteProof proof in proofs)
        {
            if (!FieldCatalog.TryGet(proof.Field, out FieldDescriptor? field) || field is null)
            {
                continue;
            }

            entries.Add(!field.AllowedValues.IsDefaultOrEmpty
                ? ProofEntry.Values(proof.Field, proof.Tuple, proof.WasRegistered,
                    [.. field.AllowedValues], proof.EvidenceSource)
                : field.Semantic is { } semantic
                    ? ProofEntry.Range(proof.Field, proof.Tuple, proof.WasRegistered,
                        semantic.Min, semantic.Max, proof.EvidenceSource)
                    : ProofEntry.Range(proof.Field, proof.Tuple, proof.WasRegistered,
                        1, 0, proof.EvidenceSource)); // empty interval: legacy proof never bypasses an unconfirmed range
        }

        return new ProofRegistry(entries);
    }

    internal bool HasFieldProof(FieldId field, FirmwareVersion tuple, bool isRegistered)
        => Entries.Any(e => e.MatchesField(field, tuple, isRegistered));

    internal bool HasValueProof(FieldId field, FirmwareVersion tuple, bool isRegistered, int index, long value)
        => Entries.Any(e => e.MatchesValue(field, tuple, isRegistered, index, value));

    internal bool HasExactTransition(
        FieldId field, FirmwareVersion tuple, bool isRegistered, int index, long from, long to)
        => Entries.Any(e => e.MatchesTransition(field, tuple, isRegistered, index, from, to));

    internal bool HasRangeProof(FieldId field, FirmwareVersion tuple, bool isRegistered)
        => Entries.Any(e => e.Kind == ProofKind.RangeAdmission && e.MatchesField(field, tuple, isRegistered));

    internal bool HasRangeValueProof(FieldId field, FirmwareVersion tuple, bool isRegistered, int index, long value)
        => Entries.Any(e => e.Kind == ProofKind.RangeAdmission && e.MatchesValue(field, tuple, isRegistered, index, value));

    internal bool HasExactEntryFor(FieldId field, FirmwareVersion tuple, bool isRegistered)
        => Entries.Any(e => e.Kind == ProofKind.ExactTransition
                            && e.MatchesField(field, tuple, isRegistered));

    // E12.3 (D6): tuple-insensitive counterparts for product admission.
    internal bool HasFieldProofForLicense(FieldId field, bool isRegistered)
        => Entries.Any(e => e.MatchesFieldForLicense(field, isRegistered));

    internal bool HasValueProofForLicense(FieldId field, bool isRegistered, int index, long value)
        => Entries.Any(e => e.MatchesValueForLicense(field, isRegistered, index, value));

    internal bool HasRangeProofForLicense(FieldId field, bool isRegistered)
        => Entries.Any(e => e.Kind == ProofKind.RangeAdmission
                            && e.MatchesFieldForLicense(field, isRegistered));

    internal bool HasRangeValueProofForLicense(FieldId field, bool isRegistered, int index, long value)
        => Entries.Any(e => e.Kind == ProofKind.RangeAdmission
                            && e.MatchesValueForLicense(field, isRegistered, index, value));

    internal bool HasExactTransitionForLicense(
        FieldId field, bool isRegistered, int index, long from, long to)
        => Entries.Any(e => e.MatchesTransitionForLicense(field, isRegistered, index, from, to));

    internal bool HasExactEntryForLicense(FieldId field, bool isRegistered)
        => Entries.Any(e => e.Kind == ProofKind.ExactTransition
                            && e.MatchesFieldForLicense(field, isRegistered));
}
