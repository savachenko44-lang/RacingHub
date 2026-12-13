using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;

namespace FFBeast.Core.Settings;

/// <summary>One decoded field value inside a settings snapshot. Values are the source
/// of truth for diff/restore planning; raw payloads are kept only for diagnostics.</summary>
public sealed record SettingsSnapshotValue(FieldId Field, int Index, long? Value);

/// <summary>
/// Backup snapshot of the four settings groups (0x21/0x22/0xA1/0xA2) for E6 pre-write
/// capture and manual restore planning. License group 0x25 raw data is never included:
/// only the firmware tuple and registration flag are recorded. This type only captures,
/// serializes, diffs and plans — it performs no writes and no automatic restore.
/// </summary>
public sealed class SettingsSnapshot
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public byte FirmwareReleaseType { get; set; }
    public byte FirmwareMajor { get; set; }
    public byte FirmwareMinor { get; set; }
    public byte FirmwarePatch { get; set; }
    public bool IsRegistered { get; set; }

    /// <summary>Compatibility identifier derived from tuple + license state, e.g. "1/26.1.1:registered".</summary>
    public string CompatibilityId => $"{Firmware}:{CompatibilityLicenseSuffix}";

    private string CompatibilityLicenseSuffix => IsRegistered ? "registered" : "unregistered";

    public FirmwareVersion Firmware => new(FirmwareReleaseType, FirmwareMajor, FirmwareMinor, FirmwarePatch);

    /// <summary>Masked 8-hex device fingerprints (diagnostic prefixes only; never raw serial/license words, never full hashes).</summary>
    public string? DeviceSerialFingerprint { get; set; }
    public string? DeviceIdFingerprint { get; set; }

    public List<SettingsSnapshotValue> Values { get; set; } = [];

    /// <summary>Group name -> hex payload (64 bytes). Diagnostics/comparison only; never a restore source.</summary>
    public Dictionary<string, string> RawDiagnostics { get; set; } = new(StringComparer.Ordinal);

    public static string ComputeCompatibilityId(FirmwareVersion firmware, bool isRegistered)
        => $"{firmware}:{(isRegistered ? "registered" : "unregistered")}";

    public static SettingsSnapshot Capture(
        HardwareSettings hardware,
        EffectSettings effect,
        GpioSettings gpio,
        AdcSettings adc,
        FirmwareVersion firmware,
        bool isRegistered)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        ArgumentNullException.ThrowIfNull(effect);
        ArgumentNullException.ThrowIfNull(gpio);
        ArgumentNullException.ThrowIfNull(adc);

        var snapshot = new SettingsSnapshot
        {
            FirmwareReleaseType = firmware.ReleaseType,
            FirmwareMajor = firmware.Major,
            FirmwareMinor = firmware.Minor,
            FirmwarePatch = firmware.Patch,
            IsRegistered = isRegistered,
            RawDiagnostics = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["hardware"] = Convert.ToHexString(hardware.Raw.Span),
                ["effect"] = Convert.ToHexString(effect.Raw.Span),
                ["gpio"] = Convert.ToHexString(gpio.Raw.Span),
                ["adc"] = Convert.ToHexString(adc.Raw.Span),
            },
        };

        foreach (FieldDescriptor field in FieldCatalog.All)
        {
            int first = field.IndexMin ?? 0;
            int last = field.IndexMax ?? first;
            for (int index = first; index <= last; index++)
                snapshot.Values.Add(new SettingsSnapshotValue(field.Id, index, ExtractValue(field.Id, index, hardware, effect, gpio, adc)));
        }
        return snapshot;
    }

    /// <summary>Captures from raw 65-byte API buffers. DynamicDampening is read only for the
    /// hardware-confirmed tuple/license (see FirmwareCompatibility.IsDynamicDampeningReadConfirmed);
    /// otherwise it stays null/unknown and is never interpreted from padding.</summary>
    public static SettingsSnapshot CaptureFromBuffers(
        ReadOnlySpan<byte> hardwareApiBuffer,
        ReadOnlySpan<byte> effectApiBuffer,
        ReadOnlySpan<byte> gpioApiBuffer,
        ReadOnlySpan<byte> adcApiBuffer,
        FirmwareVersion firmware,
        bool isRegistered)
        => Capture(
            FeatureReportParser.ParseHardware(hardwareApiBuffer),
            FeatureReportParser.ParseEffect(effectApiBuffer,
                dynamicDampeningConfirmed: FirmwareCompatibility.IsDynamicDampeningReadConfirmed(firmware, isRegistered)),
            FeatureReportParser.ParseGpio(gpioApiBuffer),
            FeatureReportParser.ParseAdc(adcApiBuffer),
            firmware,
            isRegistered);

    public long? GetValue(FieldId field, int index = 0)
        => Values.FirstOrDefault(v => v.Field == field && v.Index == index)?.Value;

    /// <summary>Captures a snapshot through a channel (license tuple/flag + masked fingerprints + four groups).</summary>
    public static SettingsSnapshot CaptureFromChannel(Transport.IFFBeastChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        Models.LicenseInfo license = FeatureReportParser.ParseLicense(
            channel.GetFeatureReport(FeatureReportParser.FirmwareLicenseReportId));
        SettingsSnapshot snapshot = CaptureFromBuffers(
            channel.GetFeatureReport(FeatureReportParser.HardwareSettingsReportId),
            channel.GetFeatureReport(FeatureReportParser.EffectSettingsReportId),
            channel.GetFeatureReport(FeatureReportParser.GpioSettingsReportId),
            channel.GetFeatureReport(FeatureReportParser.AdcSettingsReportId),
            license.FirmwareVersion,
            license.IsRegistered);
        snapshot.DeviceSerialFingerprint = license.SerialKeyDiagnosticFingerprint;
        snapshot.DeviceIdFingerprint = license.DeviceIdDiagnosticFingerprint;
        return snapshot;
    }

    public string Serialize()
        => JsonSerializer.Serialize(this, JsonOptions);

    public static SettingsSnapshot Deserialize(string json)
        => JsonSerializer.Deserialize<SettingsSnapshot>(json, JsonOptions)
           ?? throw new InvalidOperationException("Settings snapshot JSON deserialized to null.");

    public static SettingsSnapshot Load(string path)
        => Deserialize(File.ReadAllText(path));

    /// <summary>Atomic save: temp file in the same directory, flush to disk, then replace.
    /// A failure mid-write leaves any previous snapshot file untouched.</summary>
    public void SaveAtomic(string path)
    {
        string fullPath = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(directory);
        string tempPath = Path.Combine(directory, "." + Path.GetFileName(fullPath) + ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(Serialize());
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private static long? ExtractValue(FieldId id, int index, HardwareSettings hw, EffectSettings fx, GpioSettings gpio, AdcSettings adc)
        => id switch
        {
            // Effect group
            FieldId.MotionRange => fx.MotionRange,
            FieldId.StaticDampeningStrength => fx.StaticDampeningStrength,
            FieldId.SoftStopDampeningStrength => fx.SoftStopDampeningStrength,
            FieldId.TotalEffectStrength => fx.TotalEffectStrength,
            FieldId.IntegratedSpringStrength => fx.IntegratedSpringStrength,
            FieldId.SoftStopRange => fx.SoftStopRange,
            FieldId.SoftStopStrength => fx.SoftStopStrength,
            FieldId.DirectXConstantDirection => fx.DirectXConstantDirection,
            FieldId.DirectXSpringStrength => fx.DirectXSpringStrength,
            FieldId.DirectXConstantStrength => fx.DirectXConstantStrength,
            FieldId.DirectXPeriodicStrength => fx.DirectXPeriodicStrength,
            FieldId.DynamicDampeningStrength => fx.DynamicDampeningStrength,
            // Hardware group
            FieldId.EncoderCPR => hw.EncoderCPR,
            FieldId.IGain => hw.IntegralGain,
            FieldId.PGain => hw.ProportionalGain,
            FieldId.ForceEnabled => hw.ForceEnabled,
            FieldId.DebugTorque => hw.DebugTorque,
            FieldId.AmplifierGain => hw.AmplifierGain,
            FieldId.CalibrationMagnitude => hw.CalibrationMagnitude,
            FieldId.CalibrationSpeed => hw.CalibrationSpeed,
            FieldId.PowerLimit => hw.PowerLimit,
            FieldId.BrakingLimit => hw.BrakingLimit,
            FieldId.PositionSmoothing => hw.PositionSmoothing,
            FieldId.SpeedBufferSize => hw.SpeedBufferSize,
            FieldId.EncoderDirection => hw.EncoderDirection,
            FieldId.ForceDirection => hw.ForceDirection,
            FieldId.PolePairs => hw.PolePairs,
            // GPIO group
            FieldId.ExtensionMode => gpio.ExtensionMode,
            FieldId.PinMode => gpio.PinModes[index],
            FieldId.ButtonMode => gpio.ButtonModes[index],
            FieldId.SpiMode => gpio.SpiMode,
            FieldId.SpiLatchMode => gpio.SpiLatchMode,
            FieldId.SpiLatchDelay => gpio.SpiLatchDelay,
            FieldId.SpiClkPulseLength => gpio.SpiClkPulseLength,
            // ADC group
            FieldId.AdcMinDeadZone => adc.AxisMin[index],
            FieldId.AdcMaxDeadZone => adc.AxisMax[index],
            FieldId.AdcSmoothing => adc.Smoothing[index],
            FieldId.AdcToButtonLow => adc.ToButtonLow[index],
            FieldId.AdcToButtonHigh => adc.ToButtonHigh[index],
            FieldId.AdcInvert => adc.Invert[index],
            // Write-only field: no readable value exists.
            FieldId.ResetCenterOnZ0 => null,
            _ => null,
        };
}

/// <summary>Disposition of one differing field between two snapshots.</summary>
public enum SettingsDiffDisposition
{
    /// <summary>Eligible for a (future, separately confirmed) restore write.</summary>
    Restorable,

    /// <summary>Current or target value is unknown (null) — never restored by guesswork.</summary>
    ExcludedUnknownValue,

    /// <summary>DynamicDampeningStrength: semantics unconfirmed — always excluded in E6.</summary>
    ExcludedDynamicDampening,

    /// <summary>Engineering/engineering-special field: excluded from E6 restore plans.</summary>
    ExcludedEngineering,

    /// <summary>DenyAlways field.</summary>
    ExcludedDenyAlways,

    /// <summary>No confirmed semantic range in the catalog.</summary>
    ExcludedSemanticUnconfirmed,

    /// <summary>Not in the caller-supplied single-field allowlist for this operation.</summary>
    ExcludedNotApproved,
}

/// <summary>One differing field between a current and a target snapshot.</summary>
public sealed record SettingsDiffEntry(
    FieldId Field,
    int Index,
    long? CurrentValue,
    long? TargetValue,
    SettingsDiffDisposition Disposition,
    bool RequiresExtraConfirmation);

/// <summary>
/// A restore plan: diff entries plus the restorable subset. Building a plan performs
/// no writes; execution (E6 write session) is a separate, confirmed step that must
/// re-validate against a fresh snapshot (stale guard) before every field.
/// </summary>
public sealed class SettingsRestorePlan
{
    public required string CompatibilityId { get; init; }
    public required IReadOnlyList<SettingsDiffEntry> Entries { get; init; }

    public IReadOnlyList<SettingsDiffEntry> RestorableEntries
        => [.. Entries.Where(e => e.Disposition == SettingsDiffDisposition.Restorable)];

    /// <summary>True when every restorable entry still matches the plan's assumption about the current value.</summary>
    public bool ValidateAgainst(SettingsSnapshot current)
        => StaleEntries(current).Count == 0;

    /// <summary>Restorable entries whose current value no longer matches the plan (device changed since planning).</summary>
    public IReadOnlyList<SettingsDiffEntry> StaleEntries(SettingsSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return [.. RestorableEntries.Where(e => current.GetValue(e.Field, e.Index) != e.CurrentValue)];
    }
}

/// <summary>Field-level diff and restore-plan building over decoded snapshot values.</summary>
public static class SettingsDiffer
{
    public static IReadOnlyList<SettingsDiffEntry> Diff(
        SettingsSnapshot current,
        SettingsSnapshot target,
        IReadOnlyCollection<FieldId>? allowedFields = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(target);
        if (current.Firmware != target.Firmware || current.IsRegistered != target.IsRegistered)
        {
            throw new InvalidOperationException(
                $"Snapshot compatibility mismatch: current {current.CompatibilityId} vs target {target.CompatibilityId}; diff across firmware/license states is refused.");
        }

        var result = new List<SettingsDiffEntry>();
        foreach (FieldDescriptor field in FieldCatalog.All)
        {
            int first = field.IndexMin ?? 0;
            int last = field.IndexMax ?? first;
            for (int index = first; index <= last; index++)
            {
                long? currentValue = current.GetValue(field.Id, index);
                long? targetValue = target.GetValue(field.Id, index);
                if (currentValue == targetValue)
                    continue;
                result.Add(new SettingsDiffEntry(
                    field.Id, index, currentValue, targetValue,
                    Classify(field, currentValue, targetValue, allowedFields),
                    field.DangerClass == FieldDangerClass.Dangerous));
            }
        }
        return result;
    }

    public static SettingsRestorePlan BuildRestorePlan(
        SettingsSnapshot current,
        SettingsSnapshot target,
        IReadOnlyCollection<FieldId>? allowedFields = null)
        => new()
        {
            CompatibilityId = current.CompatibilityId,
            Entries = Diff(current, target, allowedFields),
        };

    private static SettingsDiffDisposition Classify(
        FieldDescriptor field, long? currentValue, long? targetValue, IReadOnlyCollection<FieldId>? allowedFields)
    {
        if (field.Id == FieldId.DynamicDampeningStrength)
            return SettingsDiffDisposition.ExcludedDynamicDampening;
        if (field.License == LicenseRequirement.DenyAlways)
            return SettingsDiffDisposition.ExcludedDenyAlways;
        if (field.DangerClass is FieldDangerClass.Engineering or FieldDangerClass.EngineeringSpecial)
            return SettingsDiffDisposition.ExcludedEngineering;
        if (currentValue is null || targetValue is null)
            return SettingsDiffDisposition.ExcludedUnknownValue;
        if (allowedFields is not null && !allowedFields.Contains(field.Id))
            return SettingsDiffDisposition.ExcludedNotApproved;
        if (!field.HasConfirmedSemanticRange)
            return SettingsDiffDisposition.ExcludedSemanticUnconfirmed;
        return SettingsDiffDisposition.Restorable;
    }
}
