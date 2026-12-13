using System.Buffers.Binary;
using FFBeast.Core.Models;

namespace FFBeast.Core.Protocol;

/// <summary>
/// Parser for the documented telemetry fields of incoming report 0xA3
/// (PROTOCOL_SPEC §6). Bytes beyond offset 9 are not interpreted as confirmed
/// parameters (buttons/ADC claims are U5 and are ignored here).
/// No unit conversion beyond raw values: torque is never converted to N·m.
/// </summary>
public static class TelemetryParser
{
    public const byte TelemetryReportId = 0xA3;

    public static DeviceState Parse(ReadOnlySpan<byte> apiBuffer)
    {
        var p = HidReportBuffer.ExtractPayload(apiBuffer, TelemetryReportId);
        return new DeviceState
        {
            FirmwareVersion = new FirmwareVersion(p[0], p[1], p[2], p[3]),
            IsRegistered = p[4] != 0,
            PositionRaw = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(5, 2)),
            TorqueRaw = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(7, 2)),
        };
    }
}
