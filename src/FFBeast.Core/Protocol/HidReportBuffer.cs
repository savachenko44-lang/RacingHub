using FFBeast.Core.Transport;

namespace FFBeast.Core.Protocol;

/// <summary>
/// HID report buffer contract (H-07): the API buffer is exactly 65 bytes
/// (1 Report ID byte + 64 payload bytes) for this device. Length and Report ID
/// are validated before any decoding; anything else is a protocol error.
/// </summary>
internal static class HidReportBuffer
{
    public const int ApiLength = HidTransportConstants.ApiBufferLength;
    public const int PayloadLength = ApiLength - 1;

    public static ReadOnlySpan<byte> ExtractPayload(ReadOnlySpan<byte> apiBuffer, byte expectedReportId)
    {
        if (apiBuffer.Length != ApiLength)
            throw new ArgumentException(
                $"HID report buffer must be exactly {ApiLength} bytes (Report ID + {PayloadLength} payload), received {apiBuffer.Length}.",
                nameof(apiBuffer));
        if (apiBuffer[0] != expectedReportId)
            throw new ArgumentException(
                $"Unexpected Report ID 0x{apiBuffer[0]:X2}, expected 0x{expectedReportId:X2}.",
                nameof(apiBuffer));
        return apiBuffer[1..];
    }
}
