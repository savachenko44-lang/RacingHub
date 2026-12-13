using System.Security.Cryptography;
using System.Text;
using FFBeast.Core.Transport;

namespace FFBeast.HidSharpTransport;

/// <summary>Strict vendor-interface rules. No fallback to any other interface, ever.</summary>
internal static class VendorRules
{
    public const int VendorId = HidTransportConstants.VendorId;
    public const int ProductId = HidTransportConstants.ProductId;
    public const int VendorUsagePage = HidTransportConstants.VendorUsagePage;
    public const int VendorUsage = HidTransportConstants.VendorUsage;
    public const int ExpectedApiBufferLength = HidTransportConstants.ApiBufferLength;

    public static uint UsageValue(int usagePage, int usage) => (uint)((usagePage << 16) | usage);

    public static HidDeviceCandidate ToCandidate(HidDeviceSnapshot s)
    {
        int? page = null;
        int? usage = null;
        if (s.CollectionUsageValues.Contains(UsageValue(VendorUsagePage, VendorUsage)))
        {
            page = VendorUsagePage;
            usage = VendorUsage;
        }
        else if (s.CollectionUsageValues.Count > 0)
        {
            // Classification only: this candidate is shown but can never be opened as
            // the vendor interface (ValidateOpenable rejects it, no fallback).
            uint first = s.CollectionUsageValues[0];
            page = (int)(first >> 16);
            usage = (int)(first & 0xFFFF);
        }
        return new HidDeviceCandidate(
            s.VendorId, s.ProductId, s.DevicePath, page, usage,
            s.MaxInputReportLength, s.MaxOutputReportLength, s.MaxFeatureReportLength, s.ProductName);
    }

    public static bool IsVendorCandidate(HidDeviceCandidate c)
        => c.VendorId == VendorId && c.ProductId == ProductId
           && c.UsagePage == VendorUsagePage && c.Usage == VendorUsage;

    /// <summary>Throws with a precise diagnostic unless the candidate is the one strict vendor interface with 65-byte buffers.</summary>
    public static void ValidateOpenable(HidDeviceCandidate c)
    {
        if (c.VendorId != VendorId || c.ProductId != ProductId)
            throw new InvalidOperationException(
                $"Not an FFBeast wheelbase candidate: VID=0x{c.VendorId:X4} PID=0x{c.ProductId:X4} (expected {VendorId:X4}/{ProductId:X4}).");
        if (c.UsagePage != VendorUsagePage || c.Usage != VendorUsage)
            throw new InvalidOperationException(
                $"Refusing to open non-vendor interface (usage page={(c.UsagePage?.ToString() ?? "unknown")}, usage={(c.Usage?.ToString() ?? "unknown")}); expected page 0xFF72 usage 0xA1. No fallback is performed.");
        if (c.MaxInputReportLength != ExpectedApiBufferLength
            || c.MaxOutputReportLength != ExpectedApiBufferLength
            || c.MaxFeatureReportLength != ExpectedApiBufferLength)
            throw new InvalidOperationException(
                $"Incompatible HID report lengths: input={c.MaxInputReportLength}, output={c.MaxOutputReportLength}, feature={c.MaxFeatureReportLength}; expected {ExpectedApiBufferLength} bytes (incl. Report ID) for all.");
        if (string.IsNullOrWhiteSpace(c.DevicePath))
            throw new InvalidOperationException("Candidate has no device path.");
    }

    /// <summary>
    /// Irreversible short fingerprint for diagnostics (H-06): device paths may contain
    /// USB serials/instance identifiers, so exception messages must never carry the raw path.
    /// </summary>
    public static string Fingerprint(string devicePath)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(devicePath));
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }
}
