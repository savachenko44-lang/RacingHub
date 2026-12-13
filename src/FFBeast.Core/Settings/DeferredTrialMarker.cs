using System.Text;
using System.Text.Json;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;

namespace FFBeast.Core.Settings;

/// <summary>
/// Persistent record of an unfinished hardware deferred trial (fix1 F2). The
/// marker is created atomically before the first mutating command of a trial,
/// survives process death/interruption/terminal stops, blocks any new deferred
/// trial while present, and is removed only after Completed or a confirmed
/// NotApplied conclusion (full-baseline power-cycle verification), or by the
/// explicit owner-confirmed recovery procedure. A visible-baseline match or a
/// simple reconnect never removes it automatically.
/// </summary>
public sealed record DeferredTrialMarker(
    string PlanHash,
    string Scenario,
    string WaveId,
    int Field,
    int Index,
    long From,
    long To,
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

    public static DeferredTrialMarker FromPlan(DeferredApplyPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new DeferredTrialMarker(
            plan.ApprovalHash, plan.Scenario.ToString(), plan.WaveId,
            (int)plan.Field, plan.Index, plan.From, plan.To,
            plan.Tuple.ReleaseType, plan.Tuple.Major, plan.Tuple.Minor, plan.Tuple.Patch,
            plan.IsRegistered, plan.DeviceSerialFingerprint, plan.DeviceIdFingerprint,
            plan.PreviewGeneration.ToString(), plan.BaselineValues,
            DateTime.UtcNow.ToString("O"));
    }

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

/// <summary>Fail-closed blocking check shared by all mutating trial modes:
/// an existing (or unreadable/corrupt) marker blocks every mutating mode;
/// read-only diagnostics do not consult this guard.</summary>
public static class DeferredTrialMarkerGuard
{
    public static bool HasBlockingMarker(IDeferredTrialMarkerStore store, out DeferredTrialMarker? marker)
    {
        ArgumentNullException.ThrowIfNull(store);
        try
        {
            marker = store.Load();
        }
        catch (Exception)
        {
            marker = null;
            return true; // corrupt/unreadable marker blocks fail-closed
        }

        return marker is not null;
    }
}

/// <summary>One append-only journal record of a deferred trial/resume. INTENT
/// records are written (and flushed to disk) BEFORE the corresponding packet/Save
/// is sent; RESULT records only after its verified outcome (WAL discipline).</summary>
public sealed record DeferredTrialJournalEntry(
    long Seq,
    string Kind,
    string PlanHash,
    string? Generation,
    string Detail,
    string CreatedUtc);

/// <summary>Append-only persistent journal bound to one marker plan hash.</summary>
public interface IDeferredTrialJournalStore
{
    IReadOnlyList<DeferredTrialJournalEntry> LoadAll();
    void Append(DeferredTrialJournalEntry entry);
}

/// <summary>JSON-lines file journal; appends flush to disk before returning.</summary>
public sealed class FileDeferredTrialJournalStore : IDeferredTrialJournalStore
{
    private readonly string _path;

    public FileDeferredTrialJournalStore(string path)
        => _path = string.IsNullOrWhiteSpace(path) ? throw new ArgumentException("Journal path is required.", nameof(path)) : path;

    public string Path => _path;

    /// <summary>Per-plan journal path beside the marker (fix1 A2): completed
    /// journals stay on disk for diagnostics without colliding with the next
    /// trial's journal.</summary>
    public static string PathForPlan(string markerPath, string planHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(markerPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(planHash);
        string directory = System.IO.Path.GetDirectoryName(markerPath) ?? ".";
        return System.IO.Path.Combine(directory, $"e853-deferred-journal-{planHash}.jsonl");
    }

    public IReadOnlyList<DeferredTrialJournalEntry> LoadAll()
    {
        if (!File.Exists(_path))
            return [];
        var result = new List<DeferredTrialJournalEntry>();
        foreach (string line in File.ReadLines(_path))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            DeferredTrialJournalEntry? entry = JsonSerializer.Deserialize<DeferredTrialJournalEntry>(line)
                ?? throw new InvalidDataException("Deferred trial journal contains an empty record; refusing to continue.");
            result.Add(entry);
        }

        return result;
    }

    public void Append(DeferredTrialJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string? directory = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry) + "\n");
        using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.None);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }
}

/// <summary>
/// Interprocess exclusive lock for one whole resume/deferred lifecycle
/// (fix1 A4): held from driver start until session end via an open
/// FileShare.None stream. A second holder fails acquisition immediately —
/// before any device command — instead of racing journal appends.
/// </summary>
public sealed class DeferredTrialInterprocessLock : IDisposable
{
    private FileStream? _stream;

    private DeferredTrialInterprocessLock(FileStream stream) => _stream = stream;

    public static bool TryAcquire(string lockPath, out DeferredTrialInterprocessLock? acquired)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockPath);
        string? directory = System.IO.Path.GetDirectoryName(lockPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        try
        {
            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            byte[] bytes = Encoding.UTF8.GetBytes($"{Environment.ProcessId}:{DateTime.UtcNow:O}\n");
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
            acquired = new DeferredTrialInterprocessLock(stream);
            return true;
        }
        catch (IOException)
        {
            acquired = null;
            return false;
        }
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
    }
}

/// <summary>Storage for the unfinished-trial marker. Implementations must make
/// creation atomic (fail if a marker already exists).</summary>
public interface IDeferredTrialMarkerStore
{
    /// <summary>Loads the current marker, or null when none exists.</summary>
    DeferredTrialMarker? Load();

    /// <summary>Atomically creates the marker; false when one already exists.</summary>
    bool TryCreate(DeferredTrialMarker marker);

    /// <summary>Removes the marker only when its plan hash matches.</summary>
    bool Remove(string planHash);
}

/// <summary>Single-file JSON marker store. Creation uses FileMode.CreateNew so a
/// pre-existing marker can never be silently overwritten.</summary>
public sealed class FileDeferredTrialMarkerStore : IDeferredTrialMarkerStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;

    public FileDeferredTrialMarkerStore(string path)
        => _path = string.IsNullOrWhiteSpace(path) ? throw new ArgumentException("Marker path is required.", nameof(path)) : path;

    public string Path => _path;

    public DeferredTrialMarker? Load()
    {
        if (!File.Exists(_path))
            return null;
        MarkerDto dto = JsonSerializer.Deserialize<MarkerDto>(File.ReadAllText(_path))
            ?? throw new InvalidDataException("Deferred trial marker file is empty or corrupt; refusing to start.");
        return new DeferredTrialMarker(
            dto.PlanHash, dto.Scenario, dto.WaveId, dto.Field, dto.Index, dto.From, dto.To,
            dto.ReleaseType, dto.Major, dto.Minor, dto.Patch, dto.IsRegistered,
            dto.DeviceSerialFingerprint, dto.DeviceIdFingerprint, dto.PreviewGeneration,
            [.. dto.BaselineValues.Select(v => new SettingsSnapshotValue((FieldId)v.Field, v.Index, v.Value))],
            dto.CreatedUtc);
    }

    public bool TryCreate(DeferredTrialMarker marker)
    {
        ArgumentNullException.ThrowIfNull(marker);
        string? directory = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var dto = new MarkerDto(
            marker.PlanHash, marker.Scenario, marker.WaveId, marker.Field, marker.Index, marker.From, marker.To,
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
        DeferredTrialMarker? current = Load();
        if (current is null || !string.Equals(current.PlanHash, planHash, StringComparison.OrdinalIgnoreCase))
            return false;
        File.Delete(_path);
        return !File.Exists(_path);
    }

    private sealed record MarkerDto(
        string PlanHash,
        string Scenario,
        string WaveId,
        int Field,
        int Index,
        long From,
        long To,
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

    private sealed record BaselineValueDto(byte Field, int Index, long? Value);
}
