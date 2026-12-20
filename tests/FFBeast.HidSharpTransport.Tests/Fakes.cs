namespace FFBeast.HidSharpTransport.Tests;

/// <summary>Fake HidSharp device handle. No real HID access.</summary>
internal sealed class FakeDeviceHandle(HidDeviceSnapshot snapshot, FakeStreamHandle stream) : IHidSharpDeviceHandle
{
    public HidDeviceSnapshot Snapshot { get; set; } = snapshot;
    public string DevicePath => Snapshot.DevicePath;
    public int OpenCount { get; private set; }
    /// <summary>Optional factory so reopen-after-release gets a fresh stream instance.</summary>
    public Func<FakeStreamHandle>? StreamFactory { get; set; }

    public IHidSharpStreamHandle OpenStream()
    {
        OpenCount++;
        return StreamFactory?.Invoke() ?? stream;
    }
}

/// <summary>
/// Fake enumerator with a mutable device list and an observable hotplug event.
/// <see cref="ChangedSubscriberCount"/> makes subscription leaks directly assertable.
/// </summary>
internal sealed class FakeEnumerator(params IHidSharpDeviceHandle[] devices) : IHidSharpEnumerator
{
    private readonly object _sync = new();
    private readonly List<IHidSharpDeviceHandle> _devices = [.. devices];

    public int ChangedSubscriberCount
    {
        get { lock (_sync) return _changedSubscriberCount; }
    }

    private int _changedSubscriberCount;
    private EventHandler? _changed;

    public event EventHandler? Changed
    {
        add { lock (_sync) { _changed += value; _changedSubscriberCount++; } }
        remove { lock (_sync) { _changed -= value; _changedSubscriberCount--; } }
    }

    public IReadOnlyList<IHidSharpDeviceHandle> GetHidDevices()
    {
        lock (_sync) return [.. _devices];
    }

    public void RemoveDevice(string devicePath)
    {
        lock (_sync) _devices.RemoveAll(d => string.Equals(d.DevicePath, devicePath, StringComparison.Ordinal));
    }

    public void AddDevice(IHidSharpDeviceHandle device)
    {
        lock (_sync) _devices.Add(device);
    }

    public void ReplaceDevices(params IHidSharpDeviceHandle[] devices)
    {
        lock (_sync) { _devices.Clear(); _devices.AddRange(devices); }
    }

    /// <summary>Raises the hotplug notification the way HidSharp would (arbitrary thread).</summary>
    public void RaiseChanged()
    {
        EventHandler? handler;
        lock (_sync) handler = _changed;
        handler?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// Fake HidSharp stream: queued feature/input buffers, optional blocking
/// feature/read behaviour, full Dispose observability. Never touches hardware.
/// </summary>
internal sealed class FakeStreamHandle : IHidSharpStreamHandle
{
    private readonly Queue<byte[]> _featureResponses = new();
    private readonly Queue<byte[]> _inputBuffers = new();
    private readonly AutoResetEvent _inputAvailable = new(false);
    private readonly ManualResetEventSlim _featureGate = new(false);
    private readonly ManualResetEventSlim _disposeGate = new(false);
    private readonly ManualResetEventSlim _blockedReadGate = new(false);
    private readonly ManualResetEventSlim _writeGate = new(false);

    private int _readTimeout;
    public int ReadTimeout
    {
        get => _readTimeout;
        set
        {
            if (ThrowOnSetReadTimeout)
                throw new InvalidOperationException("FakeStream: simulated ReadTimeout setter failure.");
            _readTimeout = value;
        }
    }
    public bool ThrowOnSetReadTimeout { get; set; }
    public bool DisposeThrows { get; set; }
    /// <summary>When set, Dispose blocks until <see cref="ReleaseDispose"/> (models a hung driver Dispose).</summary>
    public bool BlockDispose { get; set; }
    public ManualResetEventSlim DisposeEntered { get; } = new(false);
    private readonly ManualResetEventSlim _disposeBlockGate = new(false);
    public void ReleaseDispose() => _disposeBlockGate.Set();
    /// <summary>When set, GetFeature throws this exception (after any block gate).</summary>
    public Exception? FeatureException { get; set; }
    public bool Disposed { get; private set; }
    public bool BlockFeature { get; set; }
    public bool ThrowOnRead { get; set; }
    /// <summary>When set, every Read throws this exception (e.g. TimeoutException / ObjectDisposedException semantics).</summary>
    public Exception? ReadException { get; set; }
    public bool BlockReadUntilDisposed { get; set; }
    /// <summary>When set, Read blocks (holding the channel gate) until ReleaseBlockedRead.</summary>
    public bool BlockReadUntilReleased { get; set; }
    /// <summary>When set, every Read immediately returns a fresh valid 65-byte 0xA3 report (continuous &gt;=500 Hz telemetry / backlog shape).</summary>
    public bool ContinuousTelemetry { get; set; }
    private int _continuousSeq;
    public ManualResetEventSlim ReadEntered { get; } = new(false);
    /// <summary>
    /// When set together with <see cref="BlockReadUntilDisposed"/>, the blocked read throws
    /// <see cref="ObjectDisposedException"/> once Dispose runs - the behaviour of the real
    /// Windows HidStream.
    /// </summary>
    public bool ReadThrowsAfterDispose { get; set; }
    /// <summary>When true, Dispose does not release a blocked GetFeature (models an operation ignoring Dispose).</summary>
    public bool IgnoreDisposeForFeature { get; set; }
    /// <summary>When true, Dispose does not release a blocked Read (models an operation ignoring Dispose).</summary>
    public bool IgnoreDisposeForRead { get; set; }
    public ManualResetEventSlim FeatureEntered { get; } = new(false);
    private int _featureActive;
    public int MaxFeatureConcurrency { get; private set; }
    public byte LastFeatureRequestId { get; private set; }

    public event EventHandler? Closed;

    public void EnqueueFeature(byte[] apiBuffer) => _featureResponses.Enqueue(apiBuffer);

    public void EnqueueInput(byte[] apiBuffer)
    {
        lock (_inputBuffers) _inputBuffers.Enqueue(apiBuffer);
        _inputAvailable.Set();
    }

    public void ReleaseFeature() => _featureGate.Set();

    /// <summary>Releases a Read blocked until disposal even when Dispose is being ignored.</summary>
    public void ReleaseRead() => _disposeGate.Set();

    /// <summary>Releases a Read blocked via BlockReadUntilReleased.</summary>
    public void ReleaseBlockedRead() => _blockedReadGate.Set();

    /// <summary>When set, Write blocks until ReleaseWrite (or Dispose).</summary>
    public bool BlockWrite { get; set; }
    /// <summary>When set, Write throws this exception after any block gate.</summary>
    public Exception? WriteException { get; set; }
    public ManualResetEventSlim WriteEntered { get; } = new(false);
    public List<byte[]> SentReports { get; } = [];

    /// <summary>Releases a blocked Write.</summary>
    public void ReleaseWrite() => _writeGate.Set();

    public void RaiseClosed() => Closed?.Invoke(this, EventArgs.Empty);

    public void GetFeature(Span<byte> buffer)
    {
        LastFeatureRequestId = buffer[0];
        int active = Interlocked.Increment(ref _featureActive);
        lock (this) MaxFeatureConcurrency = Math.Max(MaxFeatureConcurrency, active);
        FeatureEntered.Set();
        try
        {
            if (BlockFeature)
                _featureGate.Wait();
            if (FeatureException is not null)
                throw FeatureException;
            if (_featureResponses.Count == 0)
                throw new InvalidOperationException("FakeStream: no queued feature response.");
            byte[] response = _featureResponses.Dequeue();
            response.AsSpan().CopyTo(buffer);
        }
        finally
        {
            Interlocked.Decrement(ref _featureActive);
        }
    }

    public int ReadCount;
    public int Read(Span<byte> buffer)
    {
        Interlocked.Increment(ref ReadCount);
        ReadEntered.Set();
        if (BlockReadUntilReleased)
            _blockedReadGate.Wait();
        if (ThrowOnRead)
            throw new IOException("FakeStream: simulated read failure.");
        if (ReadException is not null)
            throw ReadException;
        if (ContinuousTelemetry)
        {
            int seq = Interlocked.Increment(ref _continuousSeq);
            byte[] item = new byte[65];
            item[0] = 0xA3;
            item[1] = (byte)seq;
            int copied = Math.Min(item.Length, buffer.Length);
            item.AsSpan(0, copied).CopyTo(buffer);
            return copied;
        }
        if (BlockReadUntilDisposed)
        {
            _disposeGate.Wait();
            if (!Disposed)
                return 0; // released manually without Dispose
            if (ReadThrowsAfterDispose)
                throw new ObjectDisposedException("FakeStream");
            return 0;
        }
        lock (_inputBuffers)
        {
            if (_inputBuffers.Count > 0)
            {
                byte[] item = _inputBuffers.Dequeue();
                item.AsSpan().CopyTo(buffer);
                return item.Length;
            }
        }
        _inputAvailable.WaitOne(50);
        lock (_inputBuffers)
        {
            if (_inputBuffers.Count > 0)
            {
                byte[] item = _inputBuffers.Dequeue();
                item.AsSpan().CopyTo(buffer);
                return item.Length;
            }
        }
        return 0;
    }

    public void Write(ReadOnlySpan<byte> buffer)
    {
        WriteEntered.Set();
        if (BlockWrite)
            _writeGate.Wait();
        if (WriteException is not null)
            throw WriteException;
        lock (this)
            SentReports.Add(buffer.ToArray());
    }

    public void Dispose()
    {
        DisposeEntered.Set();
        if (BlockDispose)
            _disposeBlockGate.Wait();
        Disposed = true;
        _writeGate.Set();
        if (!IgnoreDisposeForRead)
            _disposeGate.Set();
        if (!IgnoreDisposeForFeature)
            _featureGate.Set();
        _inputAvailable.Set();
        _blockedReadGate.Set();
        if (DisposeThrows)
            throw new IOException("FakeStream: simulated Dispose failure.");
    }
}
