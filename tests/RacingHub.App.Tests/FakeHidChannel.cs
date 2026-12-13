using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace RacingHub.App.Tests;

/// <summary>
/// Stateful fake HID channel for production-chain integration tests (E8.6 fix3):
/// feature buffers are built from a value dictionary via the field catalog, so
/// reads/writes go through the real Core parsers/writer. Deferred fields
/// (ForceEnabled, PinMode, ResetCenterOnZ0 alias) stage invisibly until Save;
/// CalibrationSpeed is ignored in Light (firmware RC.26.1.1 behaviour).
/// </summary>
internal sealed class FakeHidChannel : IFFBeastChannel
{
    private readonly Dictionary<(FieldId Field, int Index), long> _staged = [];

    public FakeHidChannel(bool registered)
    {
        Registered = registered;
        Visible = Seed();
        Flash = new Dictionary<(FieldId, int), long>(Visible);
    }

    public bool Registered { get; set; }
    public Dictionary<(FieldId Field, int Index), long> Visible { get; }
    public Dictionary<(FieldId Field, int Index), long> Flash { get; private set; }
    public List<(FieldId Field, int Index, long Value)> SentWrites { get; } = [];
    public List<byte> GenericCommands { get; } = [];
    public int SaveCount { get; private set; }

    /// <summary>Fix5: optional delay inside SendOutputReport (writer thread) so
    /// tests can edit again while a previous write is still in flight.</summary>
    public TimeSpan SendDelay { get; set; } = TimeSpan.Zero;

    /// <summary>E9 stage 3: when set, writes to this field are recorded in
    /// SentWrites but not applied (read-back mismatch modeling for partial apply).</summary>
    public FieldId? IgnoreWritesForField { get; set; }

    public bool IsConnected { get; private set; } = true;
    public bool IsPoisoned => false;
    public bool PhysicalReleaseFailed => false;
    public bool HasTerminalDisconnect => false;
    public Guid SessionGeneration { get; private set; } = Guid.NewGuid();
    public Task PhysicalCloseCompletion => Task.CompletedTask;
    public HidDeviceCandidate Candidate { get; } = new(
        HidTransportConstants.VendorId,
        HidTransportConstants.ProductId,
        @"\\?\hid#vid_045b&pid_59d7&mi_00#9&2f1c0f4e&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}",
        HidTransportConstants.VendorUsagePage,
        HidTransportConstants.VendorUsage,
        HidTransportConstants.ApiBufferLength,
        HidTransportConstants.ApiBufferLength,
        HidTransportConstants.ApiBufferLength,
        ProductName: null);

    public event EventHandler<HidInputReportEventArgs>? InputReceived
    {
        add { }
        remove { }
    }

    public event EventHandler? Disconnected;

    /// <summary>Fix6-fix4 race reproduction: raise Disconnected synchronously
    /// inside a generic-command send.</summary>
    public bool DisconnectAfterGenericSend { get; set; }

    public void ReconnectAsNewGeneration()
    {
        SessionGeneration = Guid.NewGuid();
        IsConnected = true;
    }

    /// <summary>Simulates a Save reboot/power cycle: RAM reloads from flash.</summary>
    public void PowerCycle()
    {
        Visible.Clear();
        foreach ((var key, long value) in Flash)
        {
            Visible[key] = value;
        }
        _staged.Clear();
    }

    private static Dictionary<(FieldId, int), long> Seed()
    {
        var seed = new Dictionary<(FieldId, int), long>
        {
            [(FieldId.DirectXConstantDirection, 0)] = -1,
            [(FieldId.DirectXSpringStrength, 0)] = 0,
            [(FieldId.DirectXConstantStrength, 0)] = 100,
            [(FieldId.DirectXPeriodicStrength, 0)] = 30,
            [(FieldId.TotalEffectStrength, 0)] = 100,
            [(FieldId.MotionRange, 0)] = 540,
            [(FieldId.SoftStopStrength, 0)] = 100,
            [(FieldId.SoftStopRange, 0)] = 10,
            [(FieldId.StaticDampeningStrength, 0)] = 2,
            [(FieldId.SoftStopDampeningStrength, 0)] = 0,
            [(FieldId.DynamicDampeningStrength, 0)] = 12,
            [(FieldId.ForceEnabled, 0)] = 1,
            [(FieldId.DebugTorque, 0)] = 0,
            [(FieldId.AmplifierGain, 0)] = 0,
            [(FieldId.CalibrationMagnitude, 0)] = 5,
            [(FieldId.CalibrationSpeed, 0)] = 100,
            [(FieldId.PowerLimit, 0)] = 50,
            [(FieldId.BrakingLimit, 0)] = 30,
            [(FieldId.PositionSmoothing, 0)] = 0,
            [(FieldId.SpeedBufferSize, 0)] = 2,
            [(FieldId.EncoderDirection, 0)] = 1,
            [(FieldId.ForceDirection, 0)] = 1,
            [(FieldId.PolePairs, 0)] = 15,
            [(FieldId.EncoderCPR, 0)] = 4096,
            [(FieldId.PGain, 0)] = 10,
            [(FieldId.IGain, 0)] = 100,
            [(FieldId.ExtensionMode, 0)] = 0,
            [(FieldId.SpiMode, 0)] = 0,
            [(FieldId.SpiLatchMode, 0)] = 0,
            [(FieldId.SpiLatchDelay, 0)] = 10,
            [(FieldId.SpiClkPulseLength, 0)] = 2,
            [(FieldId.IntegratedSpringStrength, 0)] = 0,
        };
        for (int i = 0; i < 10; i++) seed[(FieldId.PinMode, i)] = 0;
        for (int i = 0; i < 32; i++) seed[(FieldId.ButtonMode, i)] = 1;
        for (int i = 0; i < 3; i++)
        {
            seed[(FieldId.AdcMinDeadZone, i)] = 0;
            seed[(FieldId.AdcMaxDeadZone, i)] = 32767;
            seed[(FieldId.AdcToButtonLow, i)] = 0;
            seed[(FieldId.AdcToButtonHigh, i)] = 100;
            seed[(FieldId.AdcSmoothing, i)] = 50;
            seed[(FieldId.AdcInvert, i)] = 0;
        }
        return seed;
    }

    private static byte ReportIdFor(StructGroup group) => group switch
    {
        StructGroup.Hardware => FeatureReportParser.HardwareSettingsReportId,
        StructGroup.Effect => FeatureReportParser.EffectSettingsReportId,
        StructGroup.Gpio => FeatureReportParser.GpioSettingsReportId,
        StructGroup.Adc => FeatureReportParser.AdcSettingsReportId,
        _ => 0,
    };

    private byte[] GroupBuffer(StructGroup group)
    {
        var buffer = new byte[HidTransportConstants.ApiBufferLength];
        buffer[0] = ReportIdFor(group);
        foreach (FieldDescriptor descriptor in FieldCatalog.All)
        {
            if (descriptor.Group != group || descriptor.StructOffset is null)
            {
                continue;
            }
            int wireSize = descriptor.WireType == WireType.UInt16 ? 2 : 1;
            int maxIndex = descriptor.IndexMax ?? 0;
            for (int index = descriptor.IndexMin ?? 0; index <= maxIndex; index++)
            {
                long value = Visible.TryGetValue((descriptor.Id, index), out long v) ? v : 0;
                int at = 1 + descriptor.StructOffset.Value + index * wireSize;
                if (descriptor.WireType == WireType.UInt16)
                {
                    buffer[at] = (byte)value;
                    buffer[at + 1] = (byte)(value >> 8);
                }
                else
                {
                    buffer[at] = unchecked((byte)value);
                }
            }
        }
        return buffer;
    }

    private byte[] LicenseBuffer()
    {
        var buffer = new byte[HidTransportConstants.ApiBufferLength];
        buffer[0] = FeatureReportParser.FirmwareLicenseReportId;
        buffer[1] = 1;
        buffer[2] = 26;
        buffer[3] = 1;
        buffer[4] = 1;
        void PutU32(int at, uint v)
        {
            buffer[at] = (byte)v;
            buffer[at + 1] = (byte)(v >> 8);
            buffer[at + 2] = (byte)(v >> 16);
            buffer[at + 3] = (byte)(v >> 24);
        }
        PutU32(1 + 4, Registered ? 0x5EED0001u : 0u);
        PutU32(1 + 8, Registered ? 0x5EED0002u : 0u);
        PutU32(1 + 12, Registered ? 0x5EED0003u : 0u);
        PutU32(1 + 16, 0x5EED0011u);
        PutU32(1 + 20, 0x5EED0012u);
        PutU32(1 + 24, 0x5EED0013u);
        buffer[1 + 28] = Registered ? (byte)1 : (byte)0;
        return buffer;
    }

    public byte[] GetFeatureReport(byte reportId)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("Fake channel: feature read while disconnected.");
        }
        return reportId switch
        {
            FeatureReportParser.FirmwareLicenseReportId => LicenseBuffer(),
            FeatureReportParser.HardwareSettingsReportId => GroupBuffer(StructGroup.Hardware),
            FeatureReportParser.EffectSettingsReportId => GroupBuffer(StructGroup.Effect),
            FeatureReportParser.GpioSettingsReportId => GroupBuffer(StructGroup.Gpio),
            FeatureReportParser.AdcSettingsReportId => GroupBuffer(StructGroup.Adc),
            _ => throw new ArgumentException($"Unknown report 0x{reportId:X2}."),
        };
    }

    public void SendOutputReport(ReadOnlySpan<byte> apiBuffer, WriteAuthorization? authorization = null)
    {
        if (SendDelay > TimeSpan.Zero)
        {
            Thread.Sleep(SendDelay);
        }
        if (!IsConnected)
        {
            throw new InvalidOperationException("Fake channel: send while disconnected.");
        }
        if (!FieldCatalog.TryGetByWireId(apiBuffer[2], out FieldDescriptor? descriptor) || descriptor is null)
        {
            throw new ArgumentException("Unknown wire field.");
        }
        FieldId field = descriptor.Id;
        int index = apiBuffer[3];
        long value = descriptor.WireType switch
        {
            WireType.UInt8 => apiBuffer[4],
            WireType.Int8 => (sbyte)apiBuffer[4],
            _ => apiBuffer[4] | (apiBuffer[5] << 8),
        };
        // Consumption (TryConsumeFor) is internal to Core and only the production
        // channel performs it; the fake requires a minted authorization object.
        if (authorization is null)
        {
            throw new InvalidOperationException("Fake channel: valid one-time write authorization required.");
        }
        SentWrites.Add((field, index, value));

        if (field == FieldId.ResetCenterOnZ0)
        {
            _staged[(FieldId.PinMode, 8)] = value == 1 ? 7 : 0;
            return;
        }
        if (field is FieldId.ForceEnabled or FieldId.PinMode)
        {
            _staged[(field, index)] = value;
            return;
        }
        if (field == FieldId.CalibrationSpeed && !Registered)
        {
            return; // RC.26.1.1 Light firmware ignores this write (proven on hardware).
        }
        if (IgnoreWritesForField == field)
        {
            return; // modeled controller non-application: read-back will mismatch.
        }
        Visible[(field, index)] = value;
    }

    public void SendSaveReport(ReadOnlySpan<byte> apiBuffer, SaveAuthorization? authorization = null)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("Fake channel: save while disconnected.");
        }
        bool authorized = authorization is not null;
        if (!authorized)
        {
            throw new InvalidOperationException("Fake channel: valid one-time Save authorization required.");
        }
        SaveCount++;
        foreach (((FieldId Field, int Index) key, long stagedValue) in _staged)
        {
            Visible[(key.Field, key.Index)] = stagedValue;
            Flash[(key.Field, key.Index)] = stagedValue;
        }
        Flash = new Dictionary<(FieldId, int), long>(Visible);
        _staged.Clear();
    }

    public void SendGenericCommandReport(ReadOnlySpan<byte> apiBuffer, GenericCommandAuthorization? authorization = null)
    {
        byte command = apiBuffer[1];
        if (authorization is null)
        {
            throw new InvalidOperationException("Fake channel: valid generic command authorization required.");
        }
        GenericCommands.Add(command);
        if (DisconnectAfterGenericSend)
        {
            IsConnected = false;
            Disconnected?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose() => IsConnected = false;
}

internal sealed class FakeHidTransport(FakeHidChannel channel) : IFFBeastTransport
{
    public IReadOnlyList<HidDeviceCandidate> EnumerateCandidates() => [channel.Candidate];

    public Task<IFFBeastChannel> OpenAsync(HidDeviceCandidate candidate, CancellationToken cancellationToken = default)
        => Task.FromResult<IFFBeastChannel>(channel);
}
