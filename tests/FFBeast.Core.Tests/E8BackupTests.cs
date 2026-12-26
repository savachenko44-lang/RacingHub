using System.Text;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;

namespace FFBeast.Core.Tests;

/// <summary>E8 backup file format: captures only read values, metadata, strict
/// structural validation, atomic file save (temporary paths only).</summary>
public sealed class E8BackupTests
{
    private static readonly FirmwareVersion Fw2611 = new(1, 26, 1, 1);

    private static SettingsSnapshot Capture(bool registered = true)
        => SettingsSnapshot.CaptureFromBuffers(
            ProbeBuffers.Hardware(),
            ProbeBuffers.Effect(),
            ProbeBuffers.Gpio(),
            ProbeBuffers.Adc(),
            Fw2611,
            registered);

    [Fact]
    public void Capture_ContainsAllReadableValues_WithoutSynthesizedOrSensitiveData()
    {
        SettingsSnapshot snapshot = Capture();
        DeviceBackup backup = DeviceBackup.Capture(snapshot, new DateTimeOffset(2026, 12, 25, 17, 33, 10, TimeSpan.Zero));

        Assert.Equal(1, backup.FormatVersion);
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 17, 33, 10, TimeSpan.Zero), backup.CreatedAtUtc);
        Assert.Equal(DeviceBackup.ModelPro, backup.DeviceModel);
        Assert.Equal("1/26.1.1", backup.FirmwareVersion);

        int readable = snapshot.Values.Count(v => v.Value is not null);
        Assert.Equal(readable, backup.Values.Count);
        Assert.DoesNotContain(backup.Values, v => v.Field == FieldId.ResetCenterOnZ0);
        Assert.Contains(backup.Values, v => v.Field == FieldId.DynamicDampeningStrength && v.Value == 0xBEEF);
        Assert.Contains(backup.Values, v => v.Field == FieldId.AmplifierGain && v.Value == 1);
        Assert.Contains(backup.Values, v => v.Field == FieldId.PinMode && v.Index == 9);
        Assert.Contains(backup.Values, v => v.Field == FieldId.ButtonMode && v.Index == 31);
        Assert.Contains(backup.Values, v => v.Field == FieldId.AdcMinDeadZone && v.Index == 2);

        string json = backup.Serialize();
        Assert.Contains("\"formatVersion\": 1", json);
        Assert.Contains("\"deviceModel\": \"FFBeast PRO\"", json);
        Assert.DoesNotContain("rawDiagnostics", json);
        Assert.DoesNotContain("fingerprint", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SERIAL-SENTINEL", json);
        Assert.DoesNotContain("ResetCenterOnZ0", json);
    }

    [Fact]
    public void Capture_Light_RecordsLightModel_ButKeepsReadableFields()
    {
        SettingsSnapshot snapshot = Capture(registered: false);
        DeviceBackup backup = DeviceBackup.Capture(snapshot, DateTimeOffset.UnixEpoch);

        Assert.Equal(DeviceBackup.ModelLight, backup.DeviceModel);
        Assert.Equal(snapshot.Values.Count(v => v.Value is not null), backup.Values.Count);
        Assert.Contains(backup.Values, v => v.Field == FieldId.DynamicDampeningStrength);
    }

    [Fact]
    public void Serialize_Deserialize_RoundTripsMetadataAndValues()
    {
        DeviceBackup source = DeviceBackup.Capture(Capture(), new DateTimeOffset(2026, 12, 25, 18, 0, 0, TimeSpan.Zero));
        string json = source.Serialize();

        Assert.True(DeviceBackup.TryDeserialize(json, out DeviceBackup? loaded, out string? error), error);
        Assert.NotNull(loaded);
        Assert.Equal(source.FormatVersion, loaded!.FormatVersion);
        Assert.Equal(source.CreatedAtUtc, loaded.CreatedAtUtc);
        Assert.Equal(source.DeviceModel, loaded.DeviceModel);
        Assert.Equal(source.FirmwareVersion, loaded.FirmwareVersion);
        Assert.Equal(source.Values.Count, loaded.Values.Count);
        Assert.Equal(source.Values, loaded.Values);
    }

    [Theory]
    [InlineData("{", "invalid-json")]
    [InlineData("", "invalid-json")]
    [InlineData("null", "invalid-json")]
    public void Deserialize_CorruptedJson_IsRejected(string json, string expectedError)
    {
        Assert.False(DeviceBackup.TryDeserialize(json, out DeviceBackup? backup, out string? error));
        Assert.Null(backup);
        Assert.Equal(expectedError, error);
    }

    [Fact]
    public void Deserialize_UnsupportedVersion_IsRejectedBeforeAnyWrite()
    {
        string json = """
            {
              "formatVersion": 2,
              "createdAtUtc": "2026-12-25T17:00:00Z",
              "deviceModel": "FFBeast PRO",
              "firmwareVersion": "1/26.1.1",
              "values": [{ "field": "MotionRange", "index": 0, "value": 540 }]
            }
            """;

        Assert.False(DeviceBackup.TryDeserialize(json, out DeviceBackup? backup, out string? error));
        Assert.Null(backup);
        Assert.Equal("unsupported-version", error);
    }

    [Theory]
    [InlineData("""{"createdAtUtc":"2026-12-25T17:00:00Z","deviceModel":"FFBeast PRO","firmwareVersion":"1/26.1.1","values":[{"field":"MotionRange","index":0,"value":540}]}""", "invalid-format")]
    [InlineData("""{"formatVersion":1,"createdAtUtc":"2026-12-25T17:00:00Z","deviceModel":"FFBeast PRO","firmwareVersion":"1/26.1.1","values":[]}""", "empty-values")]
    [InlineData("""{"formatVersion":1,"createdAtUtc":"2026-12-25T17:00:00Z","deviceModel":"FFBeast PRO","firmwareVersion":"1/26.1.1","values":[{"field":"MotionRange","index":0,"value":540},{"field":"MotionRange","index":0,"value":600}]}""", "duplicate-field")]
    [InlineData("""{"formatVersion":1,"createdAtUtc":"2026-12-25T17:00:00Z","deviceModel":"FFBeast PRO","firmwareVersion":"1/26.1.1","values":[{"field":"PinMode","index":99,"value":1}]}""", "invalid-index-or-value")]
    [InlineData("""{"formatVersion":1,"createdAtUtc":"2026-12-25T17:00:00Z","deviceModel":"FFBeast PRO","firmwareVersion":"1/26.1.1","values":[{"field":"PowerLimit","index":0,"value":300}]}""", "invalid-index-or-value")]
    [InlineData("""{"formatVersion":1,"createdAtUtc":"2026-12-25T17:00:00Z","deviceModel":"FFBeast PRO","firmwareVersion":"1/26.1.1","values":[{"field":"ResetCenterOnZ0","index":0,"value":1}]}""", "write-only-field")]
    public void Deserialize_InvalidStructure_IsRejected(string json, string expectedError)
    {
        Assert.False(DeviceBackup.TryDeserialize(json, out DeviceBackup? backup, out string? error));
        Assert.Null(backup);
        Assert.Equal(expectedError, error);
    }

    [Fact]
    public void TrySaveAtomic_Load_RoundTrips_AndLeavesNoTempFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "racinghub-e8-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "backup.json");
            DeviceBackup source = DeviceBackup.Capture(Capture(), new DateTimeOffset(2026, 12, 25, 18, 0, 0, TimeSpan.Zero));
            Assert.True(source.TrySaveAtomic(path, out string? saveError), saveError);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));

            Assert.True(DeviceBackup.TryLoad(path, out DeviceBackup? loaded, out string? loadError), loadError);
            Assert.NotNull(loaded);
            Assert.Equal(source.Values, loaded!.Values);

            string largePath = Path.Combine(dir, "large.json");
            File.WriteAllBytes(largePath, Encoding.UTF8.GetBytes(new string(' ', DeviceBackup.MaxFileBytes + 10)));
            Assert.False(DeviceBackup.TryLoad(largePath, out _, out string? largeError));
            Assert.Equal("too-large", largeError);

            Assert.False(DeviceBackup.TryLoad(Path.Combine(dir, "missing.json"), out _, out string? ioError));
            Assert.Equal("io", ioError);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
