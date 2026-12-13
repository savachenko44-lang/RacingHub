using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FFBeast.Core.Settings;

/// <summary>Persistent lifecycle of one first-hardware-trial (see E6_ADMISSION_PLAN / E7B_PLAN).</summary>
public enum WriteTrialState
{
    Captured,
    WritePending,
    WriteVerified,
    RestorePending,
    Restored,
    // E7b save-cycle extension (own marker storage in the SaveTrial tool):
    SavePending,
    SavedConfirmed,
    RestoreWriteVerified,
    RestoreSavePending,
    SaveUnconfirmed,
    // Sent is recorded only after the physical send completed AND release was confirmed;
    // verification is allowed only from the corresponding Sent state (never from Pending).
    SaveSent,
    RestoreSaveSent,
}

/// <summary>
/// Cross-process trial marker stored next to the snapshot file. Pending states are
/// saved atomically BEFORE the corresponding physical send; verified/restored are
/// saved only after successful read-back AND confirmed physical release. Any crash,
/// error or undefined outcome therefore leaves the marker in a pending state, which
/// blocks every subsequent write/restore/capture in later WriteTrial processes
/// (the in-memory process lockout alone cannot survive process exit). The marker
/// carries only masked device fingerprints — never raw serial/license data.
/// </summary>
public sealed class WriteTrialStateRecord
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public WriteTrialState State { get; set; }
    public string CompatibilityId { get; set; } = "";
    public string? DeviceSerialFingerprint { get; set; }
    public string? DeviceIdFingerprint { get; set; }
    /// <summary>Full path of the one snapshot this trial is bound to (anti-bypass: another --snapshot path is refused).</summary>
    public string SnapshotPath { get; set; } = "";
    /// <summary>SHA-256 of the snapshot file at capture time; a replaced/edited snapshot file is refused.</summary>
    public string SnapshotSha256 { get; set; } = "";
}

/// <summary>Atomic persistence + exclusive inter-process lock for <see cref="WriteTrialStateRecord"/>.</summary>
public static class WriteTrialStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string StatePathFor(string snapshotPath) => snapshotPath + ".trial-state.json";

    public static string LockPathFor(string snapshotPath) => snapshotPath + ".trial-state.lock";

    /// <summary>Single fixed storage directory for the first-trial marker, independent of --snapshot path.</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RacingHub", "WriteTrial");

    public static string DefaultStatePath => Path.Combine(DefaultDirectory, "first-trial-state.json");

    public static string DefaultLockPath => Path.Combine(DefaultDirectory, "first-trial-state.lock");

    /// <summary>Binds a record to one snapshot file (full path + its SHA-256 at capture time).</summary>
    public static void BindSnapshot(WriteTrialStateRecord record, string snapshotPath)
    {
        ArgumentNullException.ThrowIfNull(record);
        record.SnapshotPath = Path.GetFullPath(snapshotPath);
        byte[] bytes = File.ReadAllBytes(record.SnapshotPath);
        record.SnapshotSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    }

    /// <summary>Acquires the exclusive lock at an explicit lock path (used with <see cref="DefaultLockPath"/>).</summary>
    public static IDisposable AcquireLockAt(string lockPath)
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(lockPath));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    /// <summary>Allowed transitions (plus Captured→Captured for a harmless re-capture before any write).</summary>
    public static bool IsTransitionAllowed(WriteTrialState from, WriteTrialState to)
        => (from, to) switch
        {
            (WriteTrialState.Captured, WriteTrialState.Captured) => true,
            (WriteTrialState.Captured, WriteTrialState.WritePending) => true,
            (WriteTrialState.WritePending, WriteTrialState.WriteVerified) => true,
            (WriteTrialState.WriteVerified, WriteTrialState.RestorePending) => true,
            (WriteTrialState.RestorePending, WriteTrialState.Restored) => true,
            // E7b save cycle (SaveTrial storage only; E6/E7a markers never enter these states)
            (WriteTrialState.WriteVerified, WriteTrialState.SavePending) => true,
            (WriteTrialState.SavePending, WriteTrialState.SaveSent) => true,
            (WriteTrialState.SavePending, WriteTrialState.SaveUnconfirmed) => true,
            (WriteTrialState.SaveSent, WriteTrialState.SavedConfirmed) => true,
            (WriteTrialState.SavedConfirmed, WriteTrialState.RestorePending) => true,
            (WriteTrialState.RestorePending, WriteTrialState.RestoreWriteVerified) => true,
            (WriteTrialState.RestoreWriteVerified, WriteTrialState.RestoreSavePending) => true,
            (WriteTrialState.RestoreSavePending, WriteTrialState.RestoreSaveSent) => true,
            (WriteTrialState.RestoreSavePending, WriteTrialState.SaveUnconfirmed) => true,
            (WriteTrialState.RestoreSaveSent, WriteTrialState.Restored) => true,
            _ => false,
        };

    /// <summary>Loads the marker, or null when no trial has been captured yet. Corrupt JSON throws (fail closed).</summary>
    public static WriteTrialStateRecord? Load(string statePath)
    {
        if (!File.Exists(statePath))
            return null;
        return JsonSerializer.Deserialize<WriteTrialStateRecord>(File.ReadAllText(statePath), JsonOptions)
            ?? throw new InvalidOperationException("Write-trial state file deserialized to null.");
    }

    /// <summary>Atomically replaces the marker (temp file + flush + replace), like snapshot saving.</summary>
    public static void SaveAtomic(string statePath, WriteTrialStateRecord record)
    {
        string fullPath = Path.GetFullPath(statePath);
        string directory = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(directory);
        string tempPath = Path.Combine(directory, "." + Path.GetFileName(fullPath) + ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record, JsonOptions));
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

    /// <summary>
    /// Acquires the exclusive per-trial inter-process lock (held for the whole tool run).
    /// Throws <see cref="IOException"/> when another WriteTrial process holds it.
    /// </summary>
    public static IDisposable AcquireLock(string snapshotPath)
    {
        string lockPath = LockPathFor(snapshotPath);
        string? directory = Path.GetDirectoryName(Path.GetFullPath(lockPath));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }
}
