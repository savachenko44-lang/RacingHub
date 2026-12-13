namespace FFBeast.HidSharpTransport;

/// <summary>
/// Process-wide ownership registry keyed by device path. A new transport object
/// cannot bypass it: a path stays claimed until the owning channel confirms
/// physical completion (stream disposed and all tracked operations finished).
/// A failed physical release keeps the claim for the process lifetime (R2-05).
/// </summary>
internal static class DeviceOwnershipRegistry
{
    private static readonly HashSet<string> Claimed = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Sync = new();

    public static bool TryClaim(string devicePath)
    {
        lock (Sync) return Claimed.Add(devicePath);
    }

    public static void Release(string devicePath)
    {
        lock (Sync) Claimed.Remove(devicePath);
    }
}
