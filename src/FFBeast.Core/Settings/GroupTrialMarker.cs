using System.Text;
using System.Text.Json;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;

namespace FFBeast.Core.Settings;

/// <summary>One exact sequential transition of a group trial.</summary>
public sealed record GroupTrialTransition(FieldId Field, int Index, long From, long To);

/// <summary>
/// Persistent record of an unfinished hardware group trial (E8.5.3 remaining
/// groups). Created atomically before the first mutating command, preserved on
/// interruption/terminal stops, blocks new mutating trials while present, and
/// removed only after Completed (full baseline re-verified after Save#2 and a
/// full power cycle) by the driver.
/// </summary>
public sealed record GroupTrialMarker(
    string PlanHash,
    string GroupName,
    string WaveId,
    IReadOnlyList<GroupTrialTransition> Transitions,
    int ReleaseType,
    int Major,
    int Minor,
    int Patch,
    bool IsRegistered,
    string? DeviceSerialFingerprint,
    string? DeviceIdFingerprint,
    string PreviewGeneration,
    IReadOnlyList<SettingsSnapshotValue> BaselineValues,
    string CreatedUtc)
{
    public FirmwareVersion Tuple => new((byte)ReleaseType, (byte)Major, (byte)Minor, (byte)Patch);

    public SettingsSnapshot ToBaselineSnapshot()
        => new()
        {
            FirmwareReleaseType = (byte)ReleaseType,
            FirmwareMajor = (byte)Major,
            FirmwareMinor = (byte)Minor,
            FirmwarePatch = (byte)Patch,
            IsRegistered = IsRegistered,
            DeviceSerialFingerprint = DeviceSerialFingerprint,
            DeviceIdFingerprint = DeviceIdFingerprint,
            Values = [.. BaselineValues],
        };
}

/// <summary>Storage for the unfinished group-trial marker (atomic create).</summary>
public interface IGroupTrialMarkerStore
{
    GroupTrialMarker? Load();
    bool TryCreate(GroupTrialMarker marker);
    bool Remove(string planHash);
}

/// <summary>Fail-closed blocking check for group markers (present or corrupt blocks).</summary>
public static class GroupTrialMarkerGuard
{
    public static bool HasBlockingMarker(IGroupTrialMarkerStore store, out GroupTrialMarker? marker)
    {
        ArgumentNullException.ThrowIfNull(store);
        try
        {
            marker = store.Load();
        }
        catch (Exception)
        {
            marker = null;
            return true;
        }

        return marker is not null;
    }
}

/// <summary>Single-file JSON group marker store (FileMode.CreateNew atomicity).</summary>
public sealed class FileGroupTrialMarkerStore : IGroupTrialMarkerStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;

    public FileGroupTrialMarkerStore(string path)
        => _path = string.IsNullOrWhiteSpace(path) ? throw new ArgumentException("Marker path is required.", nameof(path)) : path;

    public string Path => _path;

    public GroupTrialMarker? Load()
    {
        if (!File.Exists(_path))
            return null;
        MarkerDto dto = JsonSerializer.Deserialize<MarkerDto>(File.ReadAllText(_path))
            ?? throw new InvalidDataException("Group trial marker file is empty or corrupt; refusing to start.");
        return new GroupTrialMarker(
            dto.PlanHash, dto.GroupName, dto.WaveId,
            [.. dto.Transitions.Select(t => new GroupTrialTransition((FieldId)t.Field, t.Index, t.From, t.To))],
            dto.ReleaseType, dto.Major, dto.Minor, dto.Patch, dto.IsRegistered,
            dto.DeviceSerialFingerprint, dto.DeviceIdFingerprint, dto.PreviewGeneration,
            [.. dto.BaselineValues.Select(v => new SettingsSnapshotValue((FieldId)v.Field, v.Index, v.Value))],
            dto.CreatedUtc);
    }

    public bool TryCreate(GroupTrialMarker marker)
    {
        ArgumentNullException.ThrowIfNull(marker);
        string? directory = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var dto = new MarkerDto(
            marker.PlanHash, marker.GroupName, marker.WaveId,
            [.. marker.Transitions.Select(t => new TransitionDto((byte)t.Field, t.Index, t.From, t.To))],
            marker.ReleaseType, marker.Major, marker.Minor, marker.Patch, marker.IsRegistered,
            marker.DeviceSerialFingerprint, marker.DeviceIdFingerprint, marker.PreviewGeneration,
            [.. marker.BaselineValues.Select(v => new BaselineValueDto((byte)v.Field, v.Index, v.Value))],
            marker.CreatedUtc);
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(dto, JsonOptions));
        try
        {
            using var stream = new FileStream(_path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (IOException) when (File.Exists(_path))
        {
            return false;
        }
    }

    public bool Remove(string planHash)
    {
        GroupTrialMarker? current = Load();
        if (current is null || !string.Equals(current.PlanHash, planHash, StringComparison.OrdinalIgnoreCase))
            return false;
        File.Delete(_path);
        return !File.Exists(_path);
    }

    private sealed record MarkerDto(
        string PlanHash,
        string GroupName,
        string WaveId,
        IReadOnlyList<TransitionDto> Transitions,
        int ReleaseType,
        int Major,
        int Minor,
        int Patch,
        bool IsRegistered,
        string? DeviceSerialFingerprint,
        string? DeviceIdFingerprint,
        string PreviewGeneration,
        IReadOnlyList<BaselineValueDto> BaselineValues,
        string CreatedUtc);

    private sealed record TransitionDto(byte Field, int Index, long From, long To);

    private sealed record BaselineValueDto(byte Field, int Index, long? Value);
}
