using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FFBeast.Core.Protocol;

namespace FFBeast.Core.Settings;

/// <summary>One readable base setting stored in a backup file. ResetCenterOnZ0 is
/// write-only and is never present (its readable proxy is PinMode[8]).</summary>
public sealed record DeviceBackupValue(FieldId Field, int Index, long Value);

/// <summary>
/// E8 backup file: format version 1, snapshot metadata (creation date, model,
/// firmware) and every readable settings value at capture time. Metadata is
/// identification only and is never restored. The type performs no device I/O.
/// </summary>
public sealed class DeviceBackup
{
    public const int CurrentFormatVersion = 1;
    public const int MaxFileBytes = 1024 * 1024;
    public const string ModelPro = "FFBeast PRO";
    public const string ModelLight = "FFBeast Light";

    public required int FormatVersion { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required string DeviceModel { get; init; }
    public required string FirmwareVersion { get; init; }
    public required IReadOnlyList<DeviceBackupValue> Values { get; init; }

    /// <summary>Captures only actually read (non-null) values from a confirmed
    /// snapshot; unread parameters are omitted, never synthesized.</summary>
    public static DeviceBackup Capture(SettingsSnapshot snapshot, DateTimeOffset? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var values = new List<DeviceBackupValue>();
        foreach (FieldDescriptor field in FieldCatalog.All)
        {
            int first = field.IndexMin ?? 0;
            int last = field.IndexMax ?? first;
            for (int index = first; index <= last; index++)
            {
                long? value = snapshot.GetValue(field.Id, index);
                if (value is not null)
                {
                    values.Add(new DeviceBackupValue(field.Id, index, value.Value));
                }
            }
        }

        return new DeviceBackup
        {
            FormatVersion = CurrentFormatVersion,
            CreatedAtUtc = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime(),
            DeviceModel = snapshot.IsRegistered ? ModelPro : ModelLight,
            FirmwareVersion = snapshot.Firmware.ToString(),
            Values = values,
        };
    }

    public string Serialize()
    {
        var dto = new BackupDto
        {
            FormatVersion = FormatVersion,
            CreatedAtUtc = CreatedAtUtc,
            DeviceModel = DeviceModel,
            FirmwareVersion = FirmwareVersion,
            Values = [.. Values.Select(v => new BackupValueDto
            {
                Field = v.Field,
                Index = v.Index,
                Value = v.Value,
            })],
        };
        return JsonSerializer.Serialize(dto, JsonOptions);
    }

    public static DeviceBackup DeserializeOrThrow(string json)
    {
        if (!TryDeserialize(json, out DeviceBackup? backup, out string? error))
        {
            throw new InvalidOperationException($"Invalid backup file ({error}).");
        }

        return backup!;
    }

    public static bool TryDeserialize(string? json, out DeviceBackup? backup, out string? error)
    {
        backup = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "invalid-json";
            return false;
        }

        BackupDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<BackupDto>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            error = "invalid-json";
            return false;
        }

        if (dto is null)
        {
            error = "invalid-json";
            return false;
        }

        if (dto.FormatVersion is null)
        {
            error = "invalid-format";
            return false;
        }

        if (dto.FormatVersion != CurrentFormatVersion)
        {
            error = "unsupported-version";
            return false;
        }

        if (dto.CreatedAtUtc is null || string.IsNullOrWhiteSpace(dto.DeviceModel)
            || string.IsNullOrWhiteSpace(dto.FirmwareVersion))
        {
            error = "invalid-format";
            return false;
        }

        if (dto.Values is null || dto.Values.Count == 0)
        {
            error = "empty-values";
            return false;
        }

        var values = new List<DeviceBackupValue>(dto.Values.Count);
        var seen = new HashSet<(FieldId, int)>();
        foreach (BackupValueDto item in dto.Values)
        {
            if (item is null || item.Field is null || item.Index is null || item.Value is null)
            {
                error = "invalid-format";
                return false;
            }

            FieldId field = item.Field.Value;
            int index = item.Index.Value;
            long value = item.Value.Value;
            if (!FieldCatalog.TryGet(field, out FieldDescriptor? descriptor) || descriptor is null)
            {
                error = "unknown-field";
                return false;
            }

            if (field == FieldId.ResetCenterOnZ0 || descriptor.Group == StructGroup.None)
            {
                error = "write-only-field";
                return false;
            }

            try
            {
                descriptor.ValidateIndex(index);
                descriptor.ValidateWireValue(index, value);
            }
            catch (ArgumentOutOfRangeException)
            {
                error = "invalid-index-or-value";
                return false;
            }

            if (!seen.Add((field, index)))
            {
                error = "duplicate-field";
                return false;
            }

            values.Add(new DeviceBackupValue(field, index, value));
        }

        backup = new DeviceBackup
        {
            FormatVersion = CurrentFormatVersion,
            CreatedAtUtc = dto.CreatedAtUtc.Value.ToUniversalTime(),
            DeviceModel = dto.DeviceModel.Trim(),
            FirmwareVersion = dto.FirmwareVersion.Trim(),
            Values = values,
        };
        return true;
    }

    public static bool TryLoad(string path, out DeviceBackup? backup, out string? error)
    {
        backup = null;
        error = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = "io";
                return false;
            }

            if (info.Length > MaxFileBytes)
            {
                error = "too-large";
                return false;
            }

            return TryDeserialize(File.ReadAllText(path, Encoding.UTF8), out backup, out error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            error = "io";
            return false;
        }
    }

    /// <summary>Atomic save: temp file in the destination directory, flush to
    /// disk, then replace. Any previous file stays intact on failure.</summary>
    public bool TrySaveAtomic(string path, out string? error)
    {
        error = null;
        string? tempPath = null;
        try
        {
            string fullPath = Path.GetFullPath(path);
            string directory = Path.GetDirectoryName(fullPath) ?? ".";
            Directory.CreateDirectory(directory);
            tempPath = Path.Combine(directory, "." + Path.GetFileName(fullPath) + ".tmp-" + Guid.NewGuid().ToString("N"));
            byte[] bytes = Encoding.UTF8.GetBytes(Serialize());
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
            tempPath = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            error = "io";
            return false;
        }
        finally
        {
            if (tempPath is not null)
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) },
    };

    private sealed class BackupDto
    {
        public int? FormatVersion { get; set; }
        public DateTimeOffset? CreatedAtUtc { get; set; }
        public string? DeviceModel { get; set; }
        public string? FirmwareVersion { get; set; }
        public List<BackupValueDto>? Values { get; set; }
    }

    private sealed class BackupValueDto
    {
        public FieldId? Field { get; set; }
        public int? Index { get; set; }
        public long? Value { get; set; }
    }
}
