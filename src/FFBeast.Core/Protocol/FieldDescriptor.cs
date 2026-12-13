using System.Collections.Immutable;

namespace FFBeast.Core.Protocol;

/// <summary>
/// Semantic range of a field, kept separate from the wire-type range.
/// A wire range (e.g. UInt8 0..255) is never evidence of a semantic range (e.g. percent 0..100).
/// Only <see cref="RangeSource.Documented"/> ranges (or documented allowed-value sets) count as
/// confirmed for write admission; ReferenceUi/PolicyIntersection ranges are descriptive only.
/// </summary>
public readonly record struct SemanticRange(long Min, long Max, RangeSource Source);

/// <summary>
/// Single field descriptor. Instances are created only by FieldCatalog (internal constructor):
/// callers cannot fabricate a descriptor with altered danger class or license policy (M-02).
/// </summary>
public sealed class FieldDescriptor
{
    internal FieldDescriptor(
        FieldId id, string name, WireType wireType, StructGroup group, int? structOffset, string unit,
        SemanticRange? semantic, ImmutableArray<long> allowedValues, FieldDangerClass dangerClass,
        LicenseRequirement license, FirmwareReleaseTriplet introducedIn, int? indexMin, int? indexMax,
        string evidenceNote)
    {
        Id = id;
        Name = name;
        WireType = wireType;
        Group = group;
        StructOffset = structOffset;
        Unit = unit;
        Semantic = semantic;
        AllowedValues = allowedValues;
        DangerClass = dangerClass;
        License = license;
        IntroducedIn = introducedIn;
        IndexMin = indexMin;
        IndexMax = indexMax;
        EvidenceNote = evidenceNote;
    }

    public FieldId Id { get; }
    public byte WireId => (byte)Id;
    public string Name { get; }
    public WireType WireType { get; }
    public int? IndexMin { get; }
    public int? IndexMax { get; }
    public StructGroup Group { get; }
    public int? StructOffset { get; }
    public string Unit { get; }
    public SemanticRange? Semantic { get; }
    /// <summary>Documented discrete values (enums, booleans, directions). Empty = none documented.</summary>
    public ImmutableArray<long> AllowedValues { get; }
    public FieldDangerClass DangerClass { get; }
    public LicenseRequirement License { get; }
    public FirmwareReleaseTriplet IntroducedIn { get; }
    public string EvidenceNote { get; }

    public bool IsIndexed => IndexMin is not null;
    public long WireMin => WireType == WireType.Int8 ? sbyte.MinValue : 0;
    public long WireMax => WireType switch
    {
        WireType.UInt8 => byte.MaxValue,
        WireType.UInt16 => ushort.MaxValue,
        _ => sbyte.MaxValue,
    };

    /// <summary>True only for documented semantic ranges or documented allowed-value sets.</summary>
    public bool HasConfirmedSemanticRange
        => !AllowedValues.IsDefaultOrEmpty
           || Semantic is { Source: RangeSource.Documented };

    public void ValidateIndex(int index)
    {
        if (IsIndexed)
        {
            if (index < IndexMin!.Value || index > IndexMax!.Value)
                throw new ArgumentOutOfRangeException(nameof(index), index, $"Index out of range for field {Name}.");
        }
        else if (index != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"Field {Name} is not indexed; index must be 0.");
        }
    }

    /// <summary>
    /// Wire representability only (index + wire-type range). This is what the future E2 codec needs;
    /// passing it is NOT semantic permission to write the field.
    /// </summary>
    public void ValidateWireValue(int index, long value)
    {
        ValidateIndex(index);
        if (value < WireMin || value > WireMax)
            throw new ArgumentOutOfRangeException(nameof(value), value, $"Value outside wire range for field {Name}.");
    }

    /// <summary>
    /// Semantic admission check: wire range plus documented allowed values / semantic range.
    /// Throws <see cref="InvalidOperationException"/> when no confirmed semantic range exists,
    /// so an absent range can never be mistaken for permission.
    /// </summary>
    public void ValidateSemanticValue(int index, long value)
    {
        ValidateWireValue(index, value);
        if (!AllowedValues.IsDefaultOrEmpty)
        {
            if (!AllowedValues.Contains(value))
                throw new ArgumentOutOfRangeException(nameof(value), value, $"Value is not an allowed enum/direction value for field {Name}.");
        }
        else if (Semantic is { } range)
        {
            if (value < range.Min || value > range.Max)
                throw new ArgumentOutOfRangeException(nameof(value), value, $"Value outside semantic range for field {Name}.");
        }
        else
        {
            throw new InvalidOperationException(
                $"Field {Name} has no confirmed semantic range; a value cannot be admitted for writing.");
        }
    }
}
