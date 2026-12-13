using HidSharp;

namespace FFBeast.HidSharpTransport;

/// <summary>Real HidSharp-backed device handle. Construction performs no I/O.</summary>
internal sealed class RealHidSharpDeviceHandle(HidDevice device) : IHidSharpDeviceHandle
{
    public string DevicePath => device.DevicePath;

    public HidDeviceSnapshot Snapshot
    {
        get
        {
            IReadOnlyList<uint> usages;
            try
            {
                var descriptor = device.GetReportDescriptor();
                usages = descriptor?.DeviceItems.FirstOrDefault()?.Usages.GetAllValues().ToList()
                         ?? [];
            }
            catch
            {
                usages = [];
            }
            return new HidDeviceSnapshot(
                device.VendorID, device.ProductID, device.DevicePath, SafeString(() => device.GetProductName()),
                usages,
                Safe(() => device.GetMaxInputReportLength(), -1),
                Safe(() => device.GetMaxOutputReportLength(), -1),
                Safe(() => device.GetMaxFeatureReportLength(), -1));
        }
    }

    public IHidSharpStreamHandle OpenStream() => new RealHidSharpStreamHandle(device.Open());

    private static string? SafeString(Func<string?> getter)
    {
        try { return getter(); } catch { return null; }
    }

    private static int Safe(Func<int> getter, int fallback)
    {
        try { return getter(); } catch { return fallback; }
    }
}

internal sealed class RealHidSharpStreamHandle : IHidSharpStreamHandle
{
    private readonly HidStream? _stream;
    private readonly Func<byte[], int> _readExact;
    private readonly Action<byte[]> _writeExact;

    internal RealHidSharpStreamHandle(HidStream stream)
    {
        _stream = stream;
        _readExact = stream.Read;
        _writeExact = stream.Write;
        stream.Closed += (_, e) => Closed?.Invoke(this, e);
    }

    // Test seam: supplies the exact-size read delegate without a real HidStream.
    internal RealHidSharpStreamHandle(Func<byte[], int> readExact)
        : this(readExact, _ => throw new NotSupportedException("Test seam without a write delegate."))
    {
    }

    internal RealHidSharpStreamHandle(Func<byte[], int> readExact, Action<byte[]> writeExact)
    {
        _stream = null;
        _readExact = readExact;
        _writeExact = writeExact;
    }

    public event EventHandler? Closed;

    public int ReadTimeout
    {
        get => _stream!.ReadTimeout;
        set => _stream!.ReadTimeout = value;
    }

    public void GetFeature(Span<byte> buffer)
    {
        byte[] copy = buffer.ToArray();
        _stream!.GetFeature(copy);
        copy.AsSpan().CopyTo(buffer);
    }

    public int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty)
            return 0;
        // Request exactly the caller's length from the underlying stream. HidSharp
        // passes the array length straight to ReadFile (Math.Max(count, max report)),
        // so an oversized intermediate buffer lets one Read return several coalesced
        // HID reports (observed n=195 for 65-byte reports, C-P2).
        // A return count outside [0, buffer.Length] violates the Stream.Read contract:
        // reject it loudly instead of clamping, so truncation can never masquerade as
        // a complete report. The channel treats this exception as a reader fault and
        // disconnects. The real HidSharp stream returns min(count, transferred), so
        // this is unreachable with the correct exact-size request.
        byte[] exact = new byte[buffer.Length];
        int n = _readExact(exact);
        if (n < 0 || n > buffer.Length)
            throw new InvalidOperationException(
                $"HidSharp stream violated the Read contract: returned {n} for requested {buffer.Length}.");
        if (n > 0)
            exact.AsSpan(0, n).CopyTo(buffer);
        return n;
    }

    public void Write(ReadOnlySpan<byte> buffer)
    {
        // Exact-size array: HidSharp forwards the array length as the WriteFile count.
        _writeExact(buffer.ToArray());
    }

    public void Dispose() => _stream?.Dispose();
}

/// <summary>
/// Real enumerator. The hotplug subscription is made lazily on the first channel
/// watcher and removed when the last watcher unsubscribes, so the process-wide
/// HidSharp <see cref="DeviceList.Changed"/> event never roots a transport/channel.
/// </summary>
internal sealed class RealHidSharpEnumerator : IHidSharpEnumerator
{
    private readonly object _sync = new();
    private EventHandler? _changed;
    private bool _subscribed;

    public IReadOnlyList<IHidSharpDeviceHandle> GetHidDevices()
        => DeviceList.Local.GetHidDevices()
            .Select(d => (IHidSharpDeviceHandle)new RealHidSharpDeviceHandle(d))
            .ToList();

    public event EventHandler? Changed
    {
        add
        {
            lock (_sync)
            {
                _changed += value;
                if (!_subscribed)
                {
                    DeviceList.Local.Changed += OnDeviceListChanged;
                    _subscribed = true;
                }
            }
        }
        remove
        {
            lock (_sync)
            {
                _changed -= value;
                if (_changed is null && _subscribed)
                {
                    DeviceList.Local.Changed -= OnDeviceListChanged;
                    _subscribed = false;
                }
            }
        }
    }

    private void OnDeviceListChanged(object? sender, EventArgs e)
    {
        EventHandler? handler;
        lock (_sync)
            handler = _changed;
        // Never let a channel handler fault the HidSharp device-list thread.
        try { handler?.Invoke(this, EventArgs.Empty); }
        catch { /* channel presence checks must not break hotplug delivery */ }
    }
}
