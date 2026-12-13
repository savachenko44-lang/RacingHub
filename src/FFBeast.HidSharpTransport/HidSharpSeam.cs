namespace FFBeast.HidSharpTransport;

/// <summary>Plain-data snapshot of one enumerated HidSharp device. Testable without hardware.</summary>
internal sealed record HidDeviceSnapshot(
    int VendorId,
    int ProductId,
    string DevicePath,
    string? ProductName,
    IReadOnlyList<uint> CollectionUsageValues,
    int MaxInputReportLength,
    int MaxOutputReportLength,
    int MaxFeatureReportLength);

/// <summary>Test seam over HidSharp.HidDevice.</summary>
internal interface IHidSharpDeviceHandle
{
    /// <summary>Cheap identity used for presence checks (no descriptor I/O).</summary>
    string DevicePath { get; }
    HidDeviceSnapshot Snapshot { get; }
    IHidSharpStreamHandle OpenStream();
}

/// <summary>Test seam over HidSharp.HidStream. E6-0 adds only the generic output-report
/// Write used by the protected write path; there is deliberately no SetFeature here.</summary>
internal interface IHidSharpStreamHandle : IDisposable
{
    int ReadTimeout { get; set; }
    void GetFeature(Span<byte> buffer);
    int Read(Span<byte> buffer);
    void Write(ReadOnlySpan<byte> buffer);
    event EventHandler? Closed;
}

internal interface IHidSharpEnumerator
{
    IReadOnlyList<IHidSharpDeviceHandle> GetHidDevices();

    /// <summary>
    /// Device-list change notification (hotplug). Implementations must not hold a
    /// process-wide subscription on behalf of a channel: handlers are added/removed
    /// with the channel's lifetime, so a released channel cannot leak a subscription.
    /// Raised on an arbitrary thread; handlers must be non-blocking and exception-free.
    /// </summary>
    event EventHandler? Changed;
}
