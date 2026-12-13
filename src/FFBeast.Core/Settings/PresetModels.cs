using System.Collections.Immutable;
using FFBeast.Core.Protocol;

namespace FFBeast.Core.Settings;

/// <summary>
/// The preset field universe (owner decisions 2026-12-12, E9): exactly these 13
/// fields may appear in a preset, in this order (compare-table order and apply
/// order; PowerLimit last). A concrete preset holds a non-empty subset.
/// </summary>
public static class PresetFieldSet
{
    public static ImmutableArray<FieldId> All { get; } = ImmutableArray.Create(
        FieldId.MotionRange,
        FieldId.TotalEffectStrength,
        FieldId.IntegratedSpringStrength,
        FieldId.StaticDampeningStrength,
        FieldId.DynamicDampeningStrength,
        FieldId.SoftStopRange,
        FieldId.SoftStopStrength,
        FieldId.SoftStopDampeningStrength,
        FieldId.DirectXSpringStrength,
        FieldId.DirectXConstantStrength,
        FieldId.DirectXPeriodicStrength,
        FieldId.DirectXConstantDirection,
        FieldId.PowerLimit);

    private static readonly HashSet<FieldId> Set = [.. All];

    public static bool IsPresetField(FieldId field) => Set.Contains(field);
}

/// <summary>One captured preset value (index is always 0 for preset fields).</summary>
public readonly record struct PresetFieldValue(FieldId Field, long Value);

/// <summary>
/// One user preset: a name plus a non-empty subset of <see cref="PresetFieldSet"/>
/// with catalog-valid values. The same format serves Light and PRO; license
/// applicability is decided only at preflight/application time
/// (<see cref="PresetPreflight"/>), never stored in the preset.
/// Values are stored in <see cref="PresetFieldSet"/> order.
/// </summary>
public sealed class DevicePreset
{
    private DevicePreset(Guid id, string name, ImmutableArray<PresetFieldValue> values)
    {
        Id = id;
        Name = name;
        Values = values;
    }

    public Guid Id { get; }
    public string Name { get; }
    public ImmutableArray<PresetFieldValue> Values { get; }

    /// <summary>Name rule shared by capture/file/library validation: trimmed,
    /// 1–80 characters, no control characters.</summary>
    public static bool IsValidName(string? name, out string trimmed)
    {
        trimmed = name?.Trim() ?? string.Empty;
        return trimmed.Length is >= 1 and <= 80 && !trimmed.Any(char.IsControl);
    }

    /// <summary>Creates a validated preset. Throws <see cref="ArgumentException"/>
    /// on an invalid name, an empty value set, a field outside the preset universe,
    /// a duplicate field, or a value outside the catalog semantic range.</summary>
    public static DevicePreset Create(Guid id, string name, IEnumerable<PresetFieldValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (!IsValidName(name, out string trimmed))
        {
            throw new ArgumentException("Preset name is empty or invalid.", nameof(name));
        }

        var list = values.ToList();
        if (list.Count == 0)
        {
            throw new ArgumentException("A preset must contain at least one field value.", nameof(values));
        }

        var seen = new HashSet<FieldId>();
        foreach (PresetFieldValue value in list)
        {
            if (!PresetFieldSet.IsPresetField(value.Field) || !seen.Add(value.Field))
            {
                throw new ArgumentException(
                    $"Preset value for field {value.Field} is a duplicate or outside the preset field set.",
                    nameof(values));
            }

            try
            {
                FieldCatalog.Get(value.Field).ValidateSemanticValue(0, value.Value);
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
            {
                throw new ArgumentException(
                    $"Preset value {value.Value} is outside the catalog range for field {value.Field}.",
                    nameof(values));
            }
        }

        var byField = list.ToDictionary(v => v.Field);
        ImmutableArray<PresetFieldValue> ordered = ImmutableArray.Create(
            PresetFieldSet.All.Where(byField.ContainsKey).Select(field => byField[field]).ToArray());
        return new DevicePreset(id, trimmed, ordered);
    }

    public bool Contains(FieldId field) => Values.Any(v => v.Field == field);

    public long? GetValue(FieldId field)
    {
        foreach (PresetFieldValue value in Values)
        {
            if (value.Field == field)
            {
                return value.Value;
            }
        }

        return null;
    }

    /// <summary>Same preset under a new (validated) name; Id and values unchanged.</summary>
    public DevicePreset WithName(string name)
    {
        if (!IsValidName(name, out string trimmed))
        {
            throw new ArgumentException("Preset name is empty or invalid.", nameof(name));
        }

        return new DevicePreset(Id, trimmed, Values);
    }

    /// <summary>Update merge (owner decision 2026-12-12): captured values overwrite
    /// or add their fields; preset fields not present in the capture are preserved.
    /// Name and Id always come from this preset.</summary>
    public DevicePreset MergedWith(DevicePreset captured)
    {
        ArgumentNullException.ThrowIfNull(captured);
        var byField = Values.ToDictionary(v => v.Field);
        foreach (PresetFieldValue value in captured.Values)
        {
            byField[value.Field] = value;
        }

        return new DevicePreset(
            Id,
            Name,
            ImmutableArray.Create(
                PresetFieldSet.All.Where(byField.ContainsKey).Select(field => byField[field]).ToArray()));
    }
}

/// <summary>Captures a preset from a confirmed snapshot (owner clarification
/// 2026-12-12): fields unavailable on the snapshot's license/tuple are skipped
/// as normal (Light captures its 5 admitted fields; DynamicDampening unknown in
/// Light is expected). But an <b>available</b> field whose current value is
/// unknown or catalog-invalid <b>fails the whole capture</b> and reports that
/// field via <paramref name="problemField"/> — a silently incomplete preset is
/// never produced, no defaults are substituted and catalog ranges are never
/// widened. An empty capture (nothing available) also fails, with no problem
/// field. On failure the caller must leave any existing preset untouched.</summary>
public static class PresetCapture
{
    public static bool TryCapture(
        SettingsSnapshot snapshot,
        FirmwareCompatibility compatibility,
        string name,
        Guid id,
        out DevicePreset? preset,
        out FieldId? problemField)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(compatibility);
        preset = null;
        problemField = null;
        if (!DevicePreset.IsValidName(name, out _))
        {
            return false;
        }

        var captured = new List<PresetFieldValue>();
        foreach (FieldId field in PresetFieldSet.All)
        {
            bool available = compatibility.HasRangeAdmission(field, snapshot.Firmware, snapshot.IsRegistered)
                || compatibility.GetApplyMode(field, snapshot.Firmware, snapshot.IsRegistered) == FieldApplyMode.Immediate;
            if (!available)
            {
                continue; // unavailable on this license/tuple — expected skip, never an error.
            }

            long? value = snapshot.GetValue(field, 0);
            if (value is null)
            {
                problemField = field; // available but unknown: fail the whole capture.
                return false;
            }

            try
            {
                FieldCatalog.Get(field).ValidateSemanticValue(0, value.Value);
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
            {
                problemField = field; // available but catalog-invalid: fail, never substitute/widen.
                return false;
            }

            captured.Add(new PresetFieldValue(field, value.Value));
        }

        if (captured.Count == 0)
        {
            return false;
        }

        preset = DevicePreset.Create(id, name, captured);
        return true;
    }
}
