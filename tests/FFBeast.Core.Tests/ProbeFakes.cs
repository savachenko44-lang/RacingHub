using System.Buffers.Binary;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

/// <summary>
/// Test-only read-only transport double for the E4 probe. It exposes no write API at all,
/// records the thread of every blocking call (M-7 observability) and never touches HID.
/// </summary>
internal sealed class ProbeFakeTransport : IFFBeastTransport
{
    public ProbeFakeTransport(ProbeFakeChannel channel, params HidDeviceCandidate[] candidates)
    {
        Channel = channel;
        Candidates = [.. candidates];
    }

    public ProbeFakeChannel Channel { get; }
    public List<HidDeviceCandidate> Candidates { get; }
    public List<int> EnumerateThreadIds { get; } = [];
    public List<int> OpenThreadIds { get; } = [];
    public int EnumerateCount { get; private set; }
    public int OpenCount { get; private set; }
    public Exception? EnumerateException { get; init; }
    public Exception? OpenException { get; init; }

    /// <summary>Optional gate to model a hung blocking enumeration; tests must release it.</summary>
    public ManualResetEventSlim? EnumerateGate { get; init; }

    /// <summary>Optional gate to model a hung blocking open; tests must release it.</summary>
    public ManualResetEventSlim? OpenGate { get; init; }

    /// <summary>Optional signal set when the blocking open has started (before waiting on <see cref="OpenGate"/>).</summary>
    public ManualResetEventSlim? OpenStarted { get; init; }

    /// <summary>When true the open ignores cancellation after the gate and still yields a channel.</summary>
    public bool IgnoreOpenCancellation { get; init; }

    public IReadOnlyList<HidDeviceCandidate> EnumerateCandidates()
    {
        EnumerateCount++;
        EnumerateThreadIds.Add(Environment.CurrentManagedThreadId);
        EnumerateGate?.Wait();
        if (EnumerateException is not null)
            throw EnumerateException;
        return Candidates;
    }

    public Task<IFFBeastChannel> OpenAsync(HidDeviceCandidate candidate, CancellationToken cancellationToken = default)
    {
        OpenCount++;
        OpenThreadIds.Add(Environment.CurrentManagedThreadId);
        OpenStarted?.Set();
        OpenGate?.Wait();
        if (!IgnoreOpenCancellation)
            cancellationToken.ThrowIfCancellationRequested();
        if (OpenException is not null)
            throw OpenException;
        return Task.FromResult<IFFBeastChannel>(Channel);
    }
}

internal enum FakePhysicalCloseMode
{
    CompleteOnDispose,
    NeverCompletes,
    ThrowOnDispose,
}

/// <summary>Test-only read-only channel double. No output/feature write path exists.</summary>
internal sealed class ProbeFakeChannel : IFFBeastChannel
{
    private readonly Dictionary<byte, Queue<byte[]>> _featureResponses = [];
    private readonly object _sync = new();
    private readonly TaskCompletionSource _physicalClose = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private EventHandler? _disconnected;
    private EventHandler<HidInputReportEventArgs>? _inputReceived;
    private int _featureReadCount;
    private int _telemetryStarted;
    private bool _disposed;
    private bool _terminalDisconnectLatched;

    public ProbeFakeChannel(
        HidDeviceCandidate candidate,
        FakePhysicalCloseMode physicalClose = FakePhysicalCloseMode.CompleteOnDispose)
    {
        Candidate = candidate;
        PhysicalCloseMode = physicalClose;
    }

    public HidDeviceCandidate Candidate { get; }
    public FakePhysicalCloseMode PhysicalCloseMode { get; }
    public Guid SessionGeneration { get; } = Guid.NewGuid();
    public bool IsConnected { get; private set; } = true;
    public bool IsPoisoned { get; set; }
    public bool PhysicalReleaseFailed { get; private set; }
    /// <summary>Honest latch (not the interface default): set by Disconnect/DisconnectWithoutEvent, never by voluntary Dispose.</summary>
    public bool HasTerminalDisconnect => _terminalDisconnectLatched;
    public Task PhysicalCloseCompletion => _physicalClose.Task;
    public bool IsDisposed => _disposed;

    public List<int> FeatureReadThreadIds { get; } = [];
    public List<int> DisposeThreadIds { get; } = [];
    public int DisposeCount { get; private set; }
    public int FeatureReadCount => _featureReadCount;

    /// <summary>Exception thrown by the next/selected feature read; a TimeoutException poisons the channel by default.</summary>
    public Dictionary<byte, Exception> FeatureFaults { get; } = [];

    /// <summary>Captured generic output reports sent through the E6-0 write path (emulator).</summary>
    public List<byte[]> SentReports { get; } = [];

    /// <summary>When set, SendOutputReport throws this exception (after capture check) and applies nothing.</summary>
    public Exception? SendException { get; set; }

    /// <summary>When true (default), a StaticDampeningStrength write is reflected in subsequent Effect read-backs (emulator device state).</summary>
    public bool ApplyWritesToReadback { get; set; } = true;

    /// <summary>Captured Save reports sent through the E7b-0 save path (emulator).</summary>
    public List<byte[]> SentSaveReports { get; } = [];

    /// <summary>When set, SendSaveReport throws this exception and applies nothing.</summary>
    public Exception? SaveException { get; set; }

    /// <summary>When set, SendGenericCommandReport throws this exception and records nothing.</summary>
    public Exception? GenericException { get; set; }

    /// <summary>When true, the emulator disconnects right after a successful Save send (device reboot after save).</summary>
    public bool DisconnectAfterSaveSend { get; set; }

    /// <summary>When set, a setting-write send disconnects the fake after recording (models post-send disconnect).</summary>
    public bool DisconnectAfterWriteSend { get; set; }

    private int? _staticDampeningOverride;
    private int? _pGainOverride;

    /// <summary>
    /// When true (default, models the adapter watchdog) a TimeoutException also poisons the channel.
    /// When false it models the probe's outer bound firing before the adapter watchdog (H-02).
    /// </summary>
    public bool PoisonOnFeatureTimeout { get; init; } = true;

    /// <summary>Invoked synchronously after each successful feature read with the running read count.</summary>
    public Action<int>? OnFeatureReadCompleted { get; init; }

    /// <summary>Auto-emitted telemetry: starts after this many successful feature reads (0 = never).</summary>
    public int TelemetryAfterFeatureReads { get; init; }
    public int TelemetryCount { get; init; }
    public int TelemetryIntervalMs { get; init; } = 10;
    public short TelemetryStartPosition { get; init; } = 1000;
    public short TelemetryStartTorque { get; init; } = 123;
    public bool DisconnectAfterTelemetry { get; init; }
    public FirmwareVersion TelemetryFirmware { get; init; } = new(1, 26, 1, 1);
    public bool TelemetryRegistered { get; init; } = true;

    public event EventHandler? Disconnected
    {
        add { lock (_sync) _disconnected += value; }
        remove { lock (_sync) _disconnected -= value; }
    }

    public event EventHandler<HidInputReportEventArgs>? InputReceived
    {
        add { lock (_sync) _inputReceived += value; }
        remove { lock (_sync) _inputReceived -= value; }
    }

    public void EnqueueFeature(byte reportId, ReadOnlySpan<byte> apiBuffer)
    {
        lock (_sync)
        {
            if (!_featureResponses.TryGetValue(reportId, out Queue<byte[]>? queue))
                _featureResponses[reportId] = queue = new Queue<byte[]>();
            queue.Enqueue(apiBuffer.ToArray());
        }
    }

    public byte[] GetFeatureReport(byte reportId)
    {
        FeatureReadThreadIds.Add(Environment.CurrentManagedThreadId);

        if (!IsConnected)
            throw new InvalidOperationException("Fake channel: feature read while disconnected.");
        if (IsPoisoned)
            throw new InvalidOperationException("Fake channel: feature read on a poisoned channel.");

        if (FeatureFaults.Remove(reportId, out Exception? fault))
        {
            if (fault is TimeoutException && PoisonOnFeatureTimeout)
                IsPoisoned = true;
            throw fault;
        }

        byte[] buffer;
        lock (_sync)
        {
            if (!_featureResponses.TryGetValue(reportId, out Queue<byte[]>? queue) || queue.Count == 0)
                throw new InvalidOperationException($"Fake channel: no scripted response for report 0x{reportId:X2}.");
            buffer = queue.Dequeue();
        }

        _featureReadCount++;
        OnFeatureReadCompleted?.Invoke(_featureReadCount);
        MaybeStartTelemetry();
        if (reportId == FeatureReportParser.EffectSettingsReportId && _staticDampeningOverride is { } applied)
        {
            byte[] patched = (byte[])buffer.Clone();
            BinaryPrimitives.WriteUInt16LittleEndian(patched.AsSpan(1 + 2, 2), (ushort)applied);
            return patched;
        }
        if (reportId == FeatureReportParser.HardwareSettingsReportId && _pGainOverride is { } pApplied)
        {
            byte[] patched = (byte[])buffer.Clone();
            patched[1 + 4] = (byte)pApplied; // PGain payload offset 4 (u8)
            return patched;
        }
        return buffer;
    }

    public void SendOutputReport(ReadOnlySpan<byte> apiBuffer, WriteAuthorization? authorization = null)
    {
        if (!IsConnected)
            throw new InvalidOperationException("Fake channel: send while disconnected.");
        if (IsPoisoned)
            throw new InvalidOperationException("Fake channel: send on a poisoned channel.");
        FieldId wireField = apiBuffer.Length > 2 ? (FieldId)apiBuffer[2] : FieldId.StaticDampeningStrength;
        int wireIndex = apiBuffer.Length > 3 ? apiBuffer[3] : 0;
        long wireValue = 0;
        if (apiBuffer.Length >= 6
            && FieldCatalog.TryGetByWireId(apiBuffer[2], out FieldDescriptor? wireDescriptor)
            && wireDescriptor is not null)
        {
            wireValue = wireDescriptor.WireType switch
            {
                WireType.UInt8 => apiBuffer[4],
                WireType.Int8 => (sbyte)apiBuffer[4],
                _ => BinaryPrimitives.ReadUInt16LittleEndian(apiBuffer.Slice(4, 2)),
            };
        }
        if (authorization is null
            || !authorization.TryConsumeFor(this, wireField, wireIndex, wireValue))
        {
            throw new InvalidOperationException("Fake channel: valid one-time write authorization required.");
        }
        if (SendException is not null)
            throw SendException;

        byte[] copy = apiBuffer.ToArray();
        SentReports.Add(copy);
        if (DisconnectAfterWriteSend)
        {
            Disconnect();
            return;
        }
        if (ApplyWritesToReadback
            && copy.Length == 65
            && copy[0] == 0xA3 && copy[1] == 0x14
            && copy[2] == (byte)FieldId.StaticDampeningStrength)
        {
            _staticDampeningOverride = BinaryPrimitives.ReadUInt16LittleEndian(copy.AsSpan(4, 2));
        }
        if (ApplyWritesToReadback
            && copy.Length == 65
            && copy[0] == 0xA3 && copy[1] == 0x14
            && copy[2] == (byte)FieldId.PGain)
        {
            _pGainOverride = copy[4];
        }
    }

    public void SendSaveReport(ReadOnlySpan<byte> apiBuffer, SaveAuthorization? authorization = null)
    {
        if (!IsConnected)
            throw new InvalidOperationException("Fake channel: save while disconnected.");
        if (IsPoisoned)
            throw new InvalidOperationException("Fake channel: save on a poisoned channel.");
        bool authorized = authorization is not null
            && (authorization.ExpectedSetHash.Length > 0
                ? authorization.TryConsumeForSaveSet(this, authorization.ExpectedSetHash)
                : authorization.TryConsumeForSave(this, authorization.ExpectedStaticDampening));
        if (!authorized)
            throw new InvalidOperationException("Fake channel: valid one-time Save authorization required.");
        if (SaveException is not null)
            throw SaveException;
        SentSaveReports.Add(apiBuffer.ToArray());
        if (DisconnectAfterSaveSend)
            Disconnect();
    }

    /// <summary>When set, a generic command send disconnects the fake after recording (models Reboot).</summary>
    public bool DisconnectAfterGenericSend { get; set; }

    public void SendGenericCommandReport(ReadOnlySpan<byte> apiBuffer, GenericCommandAuthorization? authorization = null)
    {
        if (!IsConnected)
            throw new InvalidOperationException("Fake channel: generic command while disconnected.");
        if (IsPoisoned)
            throw new InvalidOperationException("Fake channel: generic command on a poisoned channel.");
        if (apiBuffer.Length != 65 || apiBuffer[0] != 0xA3 || apiBuffer[1] is not (0x01 or 0x03 or 0x04)
            || apiBuffer[2..].ToArray().Any(b => b != 0))
        {
            throw new ArgumentException("Fake channel: only exact 65-byte generic command reports are supported.");
        }
        if (authorization is null || !authorization.TryConsumeForCommand(this, apiBuffer[1]))
            throw new InvalidOperationException("Fake channel: valid one-time generic command authorization required.");
        if (GenericException is not null)
            throw GenericException;
        SentReports.Add(apiBuffer.ToArray());
        if (DisconnectAfterGenericSend)
            Disconnect();
    }

    public void Disconnect()
    {
        bool raise;
        lock (_sync)
        {
            if (!IsConnected)
                return;
            IsConnected = false;
            _terminalDisconnectLatched = true;
            raise = true;
        }

        if (raise)
            _disconnected?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Optional hook invoked inside Dispose before the realistic close transition (models events racing voluntary close).</summary>
    public Action? OnDisposeStarting { get; set; }

    /// <summary>Drops IsConnected without raising Disconnected (models a disconnect whose event the dispatcher has not delivered yet).</summary>
    public void DisconnectWithoutEvent()
    {
        lock (_sync)
        {
            IsConnected = false;
            _terminalDisconnectLatched = true;
        }
    }

    public void Dispose()
    {
        DisposeCount++;
        DisposeThreadIds.Add(Environment.CurrentManagedThreadId);

        if (_disposed)
            return;

        OnDisposeStarting?.Invoke();
        _disposed = true;
        // Realistic channel: voluntary Dispose always drops IsConnected (as the real
        // HidSharpChannel does). Runner classification must not read this as a
        // terminal disconnect (regression from the C-P2-S2 hardware run).
        lock (_sync)
            IsConnected = false;

        if (PhysicalCloseMode == FakePhysicalCloseMode.ThrowOnDispose)
        {
            PhysicalReleaseFailed = true;
            throw new InvalidOperationException("Fake channel: Dispose failed; physical state unknown.");
        }

        if (PhysicalCloseMode == FakePhysicalCloseMode.CompleteOnDispose)
            _physicalClose.TrySetResult();
    }

    private void MaybeStartTelemetry()
    {
        if (TelemetryCount <= 0 || TelemetryAfterFeatureReads <= 0 || _featureReadCount < TelemetryAfterFeatureReads)
            return;
        if (Interlocked.Exchange(ref _telemetryStarted, 1) != 0)
            return;

        _ = Task.Run(EmitTelemetry);
    }

    /// <summary>
    /// Emits telemetry synchronously on the calling thread (deterministic pre-window bursts
    /// for M-01 tests). Returns the number of frames emitted before a disconnect/dispose.
    /// </summary>
    public int EmitTelemetryFrames(int count, short startPosition = 1000, short startTorque = 123)
    {
        int emitted = 0;
        for (int i = 0; i < count; i++)
        {
            if (!IsConnected || _disposed)
                break;

            byte[] buffer = ProbeBuffers.Telemetry(
                TelemetryFirmware,
                TelemetryRegistered,
                (short)(startPosition + i),
                (short)(startTorque + i));

            _inputReceived?.Invoke(this, new HidInputReportEventArgs(buffer, SessionGeneration));
            emitted++;
        }
        return emitted;
    }

    private void EmitTelemetry()
    {
        for (int i = 0; i < TelemetryCount; i++)
        {
            if (!IsConnected || _disposed)
                return;

            byte[] buffer = ProbeBuffers.Telemetry(
                TelemetryFirmware,
                TelemetryRegistered,
                (short)(TelemetryStartPosition + i * 10),
                (short)(TelemetryStartTorque + i * 5));

            _inputReceived?.Invoke(this, new HidInputReportEventArgs(buffer, SessionGeneration));

            if (i + 1 < TelemetryCount && TelemetryIntervalMs > 0)
                Thread.Sleep(TelemetryIntervalMs);
        }

        if (DisconnectAfterTelemetry)
            Disconnect();
    }
}

internal static class ProbeBuffers
{
    public const string RawPath = @"\\?\hid#vid_045b&pid_59d7&mi_00#9&2f1c0f4e&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}\SERIAL-SENTINEL-7F3A9C";

    public static HidDeviceCandidate Candidate(
        string? path = null,
        int? usagePage = HidTransportConstants.VendorUsagePage,
        int? usage = HidTransportConstants.VendorUsage)
        => new(
            HidTransportConstants.VendorId,
            HidTransportConstants.ProductId,
            path ?? RawPath,
            usagePage,
            usage,
            HidTransportConstants.ApiBufferLength,
            HidTransportConstants.ApiBufferLength,
            HidTransportConstants.ApiBufferLength,
            ProductName: null);

    public static byte[] Api(byte reportId)
    {
        var buffer = new byte[HidTransportConstants.ApiBufferLength];
        buffer[0] = reportId;
        return buffer;
    }

    public static byte[] License(
        FirmwareVersion version,
        uint serial1 = 0x5EED0001,
        uint serial2 = 0x5EED0002,
        uint serial3 = 0x5EED0003,
        uint device1 = 0x5EED0011,
        uint device2 = 0x5EED0012,
        uint device3 = 0x5EED0013,
        bool registered = true)
    {
        byte[] buffer = Api(FeatureReportParser.FirmwareLicenseReportId);
        buffer[1] = version.ReleaseType;
        buffer[2] = version.Major;
        buffer[3] = version.Minor;
        buffer[4] = version.Patch;
        PutU32(buffer, 4, serial1);
        PutU32(buffer, 8, serial2);
        PutU32(buffer, 12, serial3);
        PutU32(buffer, 16, device1);
        PutU32(buffer, 20, device2);
        PutU32(buffer, 24, device3);
        buffer[1 + 28] = registered ? (byte)1 : (byte)0;
        return buffer;
    }

    public static byte[] Hardware(ushort encoderCpr = 8192, int motionRange = 0, int amplifierGain = 1)
    {
        byte[] buffer = Api(FeatureReportParser.HardwareSettingsReportId);
        PutU16(buffer, 0, encoderCpr);
        PutU16(buffer, 2, 10);
        buffer[1 + 4] = 20;
        buffer[1 + 5] = 1;
        buffer[1 + 6] = 0;
        buffer[1 + 7] = (byte)amplifierGain;
        buffer[1 + 8] = 50;
        buffer[1 + 9] = 40;
        buffer[1 + 10] = 80;
        buffer[1 + 11] = 70;
        buffer[1 + 12] = 10;
        buffer[1 + 13] = 4;
        buffer[1 + 14] = 0xFF; // -1
        buffer[1 + 15] = 1;
        buffer[1 + 16] = 7;
        return buffer;
    }

    public static byte[] Effect(ushort motionRange = 900, ushort dynamicDampening = 0xBEEF)
    {
        byte[] buffer = Api(FeatureReportParser.EffectSettingsReportId);
        PutU16(buffer, 0, motionRange);
        PutU16(buffer, 2, 10);
        PutU16(buffer, 4, 20);
        buffer[1 + 6] = 80;
        buffer[1 + 7] = 5;
        buffer[1 + 8] = 15;
        buffer[1 + 9] = 30;
        buffer[1 + 10] = 0xFF; // -1
        buffer[1 + 11] = 1;
        buffer[1 + 12] = 2;
        buffer[1 + 13] = 3;
        PutU16(buffer, 14, dynamicDampening);
        return buffer;
    }

    public static byte[] Gpio()
    {
        byte[] buffer = Api(FeatureReportParser.GpioSettingsReportId);
        buffer[1 + 0] = 5; // raw value; semantics above 1 unconfirmed (U8)
        for (int i = 0; i < 10; i++) buffer[1 + 1 + i] = (byte)i;
        for (int i = 0; i < 32; i++) buffer[1 + 11 + i] = (byte)(i % 3);
        buffer[1 + 43] = 2;
        buffer[1 + 44] = 1;
        buffer[1 + 45] = 10;
        buffer[1 + 46] = 5;
        return buffer;
    }

    public static byte[] Adc()
    {
        byte[] buffer = Api(FeatureReportParser.AdcSettingsReportId);
        for (int axis = 0; axis < 3; axis++)
        {
            PutU16(buffer, axis * 2, (ushort)(100 + axis));
            PutU16(buffer, 6 + axis * 2, (ushort)(900 + axis));
        }
        for (int axis = 0; axis < 3; axis++)
        {
            buffer[1 + 12 + axis] = (byte)(5 + axis);
            buffer[1 + 15 + axis] = (byte)(10 + axis);
            buffer[1 + 18 + axis] = (byte)(20 + axis);
            buffer[1 + 21 + axis] = (byte)(axis % 2);
        }
        return buffer;
    }

    public static byte[] Telemetry(FirmwareVersion version, bool registered, short position, short torque)
    {
        byte[] buffer = Api(TelemetryParser.TelemetryReportId);
        buffer[1] = version.ReleaseType;
        buffer[2] = version.Major;
        buffer[3] = version.Minor;
        buffer[4] = version.Patch;
        buffer[1 + 4] = registered ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(1 + 5, 2), position);
        BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(1 + 7, 2), torque);
        return buffer;
    }

    public static void EnqueueFullSnapshot(ProbeFakeChannel channel)
    {
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, License(new FirmwareVersion(1, 26, 1, 1)));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId, Hardware());
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, Effect());
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, Gpio());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, Adc());
    }

    private static void PutU16(byte[] buffer, int payloadOffset, ushort value)
        => BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(1 + payloadOffset, 2), value);

    private static void PutU32(byte[] buffer, int payloadOffset, uint value)
        => BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1 + payloadOffset, 4), value);
}
