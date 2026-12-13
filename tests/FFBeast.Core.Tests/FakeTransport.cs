namespace FFBeast.Core.Tests;

/// <summary>
/// Test-only transport double (approved architecture: FakeTransport lives in tests).
/// Queues scripted 65-byte API buffers per Report ID, captures sent buffers,
/// and can simulate disconnect. It performs no validation itself - parsers under
/// test must reject malformed buffers - and never touches real HID.
/// </summary>
public sealed class FakeTransport
{
    private readonly Dictionary<byte, Queue<byte[]>> _featureResponses = [];

    public List<byte[]> SentReports { get; } = [];
    public bool IsConnected { get; private set; } = true;

    public event EventHandler? Disconnected;
    public event EventHandler<byte[]>? InputReceived;

    public void EnqueueFeatureReport(byte reportId, ReadOnlySpan<byte> apiBuffer)
    {
        if (!_featureResponses.TryGetValue(reportId, out var queue))
            _featureResponses[reportId] = queue = new Queue<byte[]>();
        queue.Enqueue(apiBuffer.ToArray());
    }

    public byte[] GetFeatureReport(byte reportId)
    {
        if (!IsConnected)
            throw new InvalidOperationException("FakeTransport: feature read while disconnected.");
        if (!_featureResponses.TryGetValue(reportId, out var queue) || queue.Count == 0)
            throw new InvalidOperationException($"FakeTransport: no queued feature report 0x{reportId:X2}.");
        return queue.Dequeue();
    }

    public void SendOutputReport(ReadOnlySpan<byte> apiBuffer)
    {
        if (!IsConnected)
            throw new InvalidOperationException("FakeTransport: send while disconnected.");
        SentReports.Add(apiBuffer.ToArray());
    }

    public void EmitInputReport(ReadOnlySpan<byte> apiBuffer)
    {
        if (!IsConnected)
            throw new InvalidOperationException("FakeTransport: telemetry generation while disconnected is prohibited; use EmitLateInputReport to model a delayed event explicitly.");
        InputReceived?.Invoke(this, apiBuffer.ToArray());
    }

    /// <summary>
    /// Explicitly models a delayed/late event arriving after disconnect (race modelling in tests).
    /// Ordinary generation while disconnected must use <see cref="EmitInputReport"/>, which throws.
    /// </summary>
    public void EmitLateInputReport(ReadOnlySpan<byte> apiBuffer)
        => InputReceived?.Invoke(this, apiBuffer.ToArray());

    public void Disconnect()
    {
        if (!IsConnected) return;
        IsConnected = false;
        Disconnected?.Invoke(this, EventArgs.Empty);
    }

    public void Connect() => IsConnected = true;
}
