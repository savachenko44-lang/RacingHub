using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;

namespace FFBeast.Core.Tests;

/// <summary>E6 prep-4/5: snapshot capture/JSON, diff dispositions, restore plan, stale guard, wire shape.</summary>
public sealed class SettingsSnapshotTests
{
    private static readonly FirmwareVersion Fw2611 = new(1, 26, 1, 1);

    private static SettingsSnapshot CaptureCurrent()
        => SettingsSnapshot.CaptureFromBuffers(
            ProbeBuffers.Hardware(),
            ProbeBuffers.Effect(),
            ProbeBuffers.Gpio(),
            ProbeBuffers.Adc(),
            Fw2611,
            isRegistered: true);

    private static SettingsSnapshot ReplaceValue(SettingsSnapshot snapshot, FieldId field, int index, long? value)
    {
        var copy = new SettingsSnapshot
        {
            SchemaVersion = snapshot.SchemaVersion,
            FirmwareReleaseType = snapshot.FirmwareReleaseType,
            FirmwareMajor = snapshot.FirmwareMajor,
            FirmwareMinor = snapshot.FirmwareMinor,
            FirmwarePatch = snapshot.FirmwarePatch,
            IsRegistered = snapshot.IsRegistered,
            Values = [.. snapshot.Values.Select(v => v.Field == field && v.Index == index ? v with { Value = value } : v)],
            RawDiagnostics = new Dictionary<string, string>(snapshot.RawDiagnostics, StringComparer.Ordinal),
        };
        return copy;
    }

    [Fact]
    public void Capture_RoundTripsJson_WithSchemaFirmwareAndCompatibilityId()
    {
        SettingsSnapshot snapshot = CaptureCurrent();
        string json = snapshot.Serialize();

        Assert.Contains("\"schemaVersion\": 1", json);
        Assert.Contains("1/26.1.1:registered", snapshot.CompatibilityId);
        // No license-group raw data and no device path/serial material in a settings snapshot.
        Assert.DoesNotContain("SERIAL-SENTINEL", json);
        Assert.DoesNotContain(ProbeBuffers.RawPath, json);
        // Masked fingerprint property names may contain "serial"; raw words must not appear.
        Assert.DoesNotContain("SERIAL-SENTINEL", json);

        SettingsSnapshot loaded = SettingsSnapshot.Deserialize(json);
        Assert.Equal(snapshot.CompatibilityId, loaded.CompatibilityId);
        Assert.Equal(Fw2611, loaded.Firmware);
        Assert.True(loaded.IsRegistered);
        Assert.Equal(snapshot.GetValue(FieldId.StaticDampeningStrength), loaded.GetValue(FieldId.StaticDampeningStrength));
        Assert.Equal(snapshot.Values.Count, loaded.Values.Count);
        Assert.Equal(0xBEEF, loaded.GetValue(FieldId.DynamicDampeningStrength)); // 26.1.1+registered: confirmed read
    }

    [Fact]
    public void Diff_SingleFieldAllowlist_RestoresOnlyApprovedField()
    {
        SettingsSnapshot current = CaptureCurrent();
        SettingsSnapshot target = ReplaceValue(current, FieldId.StaticDampeningStrength, 0, current.GetValue(FieldId.StaticDampeningStrength) + 1);
        target = ReplaceValue(target, FieldId.DirectXPeriodicStrength, 0, target.GetValue(FieldId.DirectXPeriodicStrength) + 1);

        SettingsRestorePlan plan = SettingsDiffer.BuildRestorePlan(
            current, target, allowedFields: [FieldId.StaticDampeningStrength]);

        SettingsDiffEntry approved = Assert.Single(plan.RestorableEntries);
        Assert.Equal(FieldId.StaticDampeningStrength, approved.Field);
        Assert.Equal(0, approved.Index);
        SettingsDiffEntry other = Assert.Single(plan.Entries, e => e.Field == FieldId.DirectXPeriodicStrength);
        Assert.Equal(SettingsDiffDisposition.ExcludedNotApproved, other.Disposition);
        Assert.True(plan.ValidateAgainst(current));
    }

    [Fact]
    public void Diff_DynamicDampening_IsAlwaysExcluded()
    {
        SettingsSnapshot current = CaptureCurrent();
        SettingsSnapshot target = ReplaceValue(current, FieldId.DynamicDampeningStrength, 0, 42);

        SettingsRestorePlan plan = SettingsDiffer.BuildRestorePlan(current, target);

        SettingsDiffEntry entry = Assert.Single(plan.Entries);
        Assert.Equal(SettingsDiffDisposition.ExcludedDynamicDampening, entry.Disposition);
        Assert.Empty(plan.RestorableEntries);
    }

    [Fact]
    public void Diff_EngineeringField_IsExcludedFromRestorePlan()
    {
        SettingsSnapshot current = CaptureCurrent();
        SettingsSnapshot target = ReplaceValue(current, FieldId.IGain, 0, 200);

        SettingsRestorePlan plan = SettingsDiffer.BuildRestorePlan(current, target);

        SettingsDiffEntry entry = Assert.Single(plan.Entries);
        Assert.Equal(SettingsDiffDisposition.ExcludedEngineering, entry.Disposition);
        Assert.Empty(plan.RestorableEntries);
    }

    [Fact]
    public void Diff_CompatibilityMismatch_Throws()
    {
        SettingsSnapshot current = CaptureCurrent();
        SettingsSnapshot otherFirmware = CaptureCurrent();
        otherFirmware.FirmwareMajor = 24;

        Assert.Throws<InvalidOperationException>(() => SettingsDiffer.Diff(current, otherFirmware));
    }

    [Fact]
    public void RestorePlan_StaleGuard_DetectsChangedCurrentValue()
    {
        SettingsSnapshot current = CaptureCurrent();
        long original = current.GetValue(FieldId.StaticDampeningStrength)!.Value;
        SettingsSnapshot target = ReplaceValue(current, FieldId.StaticDampeningStrength, 0, original + 1);
        SettingsRestorePlan plan = SettingsDiffer.BuildRestorePlan(current, target);

        SettingsSnapshot moved = ReplaceValue(current, FieldId.StaticDampeningStrength, 0, original + 5);

        Assert.False(plan.ValidateAgainst(moved));
        Assert.Single(plan.StaleEntries(moved));
        Assert.True(plan.ValidateAgainst(current));
    }

    [Fact]
    public void SaveAtomic_ReplacesContentAndLeavesNoTempFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "racinghub-snapshot-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "snapshot.json");
            SettingsSnapshot first = CaptureCurrent();
            first.SaveAtomic(path);
            SettingsSnapshot second = ReplaceValue(first, FieldId.StaticDampeningStrength, 0, 3);
            second.SaveAtomic(path);

            SettingsSnapshot loaded = SettingsSnapshot.Load(path);
            Assert.Equal(3, loaded.GetValue(FieldId.StaticDampeningStrength));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void StaticDampening_WireShapeAndSemanticRange_Verified()
    {
        // Owner-approved first field candidates: wire ID 8, u16 LE value at bytes 4-5,
        // index 0, documented 0-100% semantic range; read-back via Effect parser.
        FieldDescriptor field = FieldCatalog.Get(FieldId.StaticDampeningStrength);
        Assert.Equal(8, field.WireId);
        Assert.Equal(WireType.UInt16, field.WireType);
        field.ValidateSemanticValue(0, 3); // must not throw

        byte[] encoded = SettingFieldEncoder.Encode(FieldId.StaticDampeningStrength, index: 0, value: 3);
        Assert.Equal(65, encoded.Length);
        Assert.Equal(0xA3, encoded[0]);
        Assert.Equal(0x14, encoded[1]);
        Assert.Equal(8, encoded[2]);
        Assert.Equal(0, encoded[3]);
        Assert.Equal(3, encoded[4]);
        Assert.Equal(0, encoded[5]);

        byte[] effectBuffer = ProbeBuffers.Effect();
        effectBuffer[1 + 2] = 3; // StaticDampeningStrength payload offset 2 (u16 LE low byte)
        effectBuffer[1 + 3] = 0;
        var parsed = FeatureReportParser.ParseEffect(effectBuffer, dynamicDampeningConfirmed: false);
        Assert.Equal(3, parsed.StaticDampeningStrength);
    }
}
