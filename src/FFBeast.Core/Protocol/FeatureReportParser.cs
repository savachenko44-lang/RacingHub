using System.Buffers.Binary;
using FFBeast.Core.Models;

namespace FFBeast.Core.Protocol;

/// <summary>
/// Pure parsers for feature reports. Input is the full 65-byte HID API buffer;
/// length and Report ID are checked before decoding (PROTOCOL_SPEC §2).
/// All multi-byte values are little-endian at the documented payload offsets.
/// </summary>
public static class FeatureReportParser
{
    public const byte HardwareSettingsReportId = 0x21;
    public const byte EffectSettingsReportId = 0x22;
    public const byte FirmwareLicenseReportId = 0x25;
    public const byte GpioSettingsReportId = 0xA1;
    public const byte AdcSettingsReportId = 0xA2;

    private static ushort U16(ReadOnlySpan<byte> p, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(offset, 2));
    private static uint U32(ReadOnlySpan<byte> p, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(offset, 4));
    private static sbyte I8(ReadOnlySpan<byte> p, int offset) => (sbyte)p[offset];

    /// <summary>
    /// Parses the Effect report. E12.3 (D6/R2): field 10 (DynamicDampeningStrength,
    /// u16 at payload offset 14) is decoded on every tuple, like every other
    /// fixed-layout field (e.g. IntegratedSpringStrength, introduced in RC.24.1.4
    /// and always decoded). The protocol carries no presence/capability flag for
    /// field 10, so presence is the fixed 64-byte struct layout itself, validated
    /// by Report ID + length in <see cref="HidReportBuffer.ExtractPayload"/>;
    /// write admission remains license-gated and read-back-verified downstream.
    /// </summary>
    public static EffectSettings ParseEffect(ReadOnlySpan<byte> apiBuffer)
    {
        var p = HidReportBuffer.ExtractPayload(apiBuffer, EffectSettingsReportId);
        return new EffectSettings
        {
            MotionRange = U16(p, 0),
            StaticDampeningStrength = U16(p, 2),
            SoftStopDampeningStrength = U16(p, 4),
            TotalEffectStrength = p[6],
            IntegratedSpringStrength = p[7],
            SoftStopRange = p[8],
            SoftStopStrength = p[9],
            DirectXConstantDirection = I8(p, 10),
            DirectXSpringStrength = p[11],
            DirectXConstantStrength = p[12],
            DirectXPeriodicStrength = p[13],
            DynamicDampeningStrength = U16(p, 14),
            Raw = new RawPayload64(p),
        };
    }

    /// <summary>E8.5.3 Light L-0 (read-only diagnostic): raw UInt16 LE at Effect
    /// payload offset 14-15. E12.3/D6 removed the version read-confirmation gate,
    /// so the snapshot decodes the field on every tuple; this helper is retained
    /// only to expose the raw bytes for bench classification and never admits a
    /// value into the snapshot model by itself.</summary>
    public static (byte Byte14, byte Byte15, ushort Value) ReadRawDynamicDampeningBytes(ReadOnlySpan<byte> effectApiBuffer)
    {
        var p = HidReportBuffer.ExtractPayload(effectApiBuffer, EffectSettingsReportId);
        return (p[14], p[15], U16(p, 14));
    }

    public static HardwareSettings ParseHardware(ReadOnlySpan<byte> apiBuffer)
    {
        var p = HidReportBuffer.ExtractPayload(apiBuffer, HardwareSettingsReportId);
        return new HardwareSettings
        {
            EncoderCPR = U16(p, 0),
            IntegralGain = U16(p, 2),
            ProportionalGain = p[4],
            ForceEnabled = p[5],
            DebugTorque = p[6],
            AmplifierGain = p[7],
            CalibrationMagnitude = p[8],
            CalibrationSpeed = p[9],
            PowerLimit = p[10],
            BrakingLimit = p[11],
            PositionSmoothing = p[12],
            SpeedBufferSize = p[13],
            EncoderDirection = I8(p, 14),
            ForceDirection = I8(p, 15),
            PolePairs = p[16],
            Raw = new RawPayload64(p),
        };
    }

    public static LicenseInfo ParseLicense(ReadOnlySpan<byte> apiBuffer)
    {
        var p = HidReportBuffer.ExtractPayload(apiBuffer, FirmwareLicenseReportId);
        var version = new FirmwareVersion(p[0], p[1], p[2], p[3]);
        uint[] serial = [U32(p, 4), U32(p, 8), U32(p, 12)];
        uint[] device = [U32(p, 16), U32(p, 20), U32(p, 24)];
        bool isRegistered = p[28] != 0;
        // Raw identifier words exist only inside this call; the model keeps masked fingerprints.
        return LicenseInfo.Create(version, isRegistered, serial, device);
    }

    public static GpioSettings ParseGpio(ReadOnlySpan<byte> apiBuffer)
    {
        var p = HidReportBuffer.ExtractPayload(apiBuffer, GpioSettingsReportId);
        return new GpioSettings(
            extensionMode: p[0],
            pinModes: p.Slice(1, 10).ToArray(),
            buttonModes: p.Slice(11, 32).ToArray(),
            spiMode: p[43],
            spiLatchMode: p[44],
            spiLatchDelay: p[45],
            spiClkPulseLength: p[46],
            raw: new RawPayload64(p));
    }

    public static AdcSettings ParseAdc(ReadOnlySpan<byte> apiBuffer)
    {
        var p = HidReportBuffer.ExtractPayload(apiBuffer, AdcSettingsReportId);
        return new AdcSettings(
            axisMin: [U16(p, 0), U16(p, 2), U16(p, 4)],
            axisMax: [U16(p, 6), U16(p, 8), U16(p, 10)],
            smoothing: p.Slice(12, 3).ToArray(),
            toButtonLow: p.Slice(15, 3).ToArray(),
            toButtonHigh: p.Slice(18, 3).ToArray(),
            invert: p.Slice(21, 3).ToArray(),
            raw: new RawPayload64(p));
    }
}
