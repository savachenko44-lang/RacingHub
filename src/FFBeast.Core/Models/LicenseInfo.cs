using System.Security.Cryptography;
using System.Text.Json.Serialization;
using FFBeast.Core.Protocol;

namespace FFBeast.Core.Models;

/// <summary>
/// License snapshot. Raw SerialKey/DeviceId words are never stored or exposed.
/// Internal device-identity comparison uses the full SHA-256 fingerprints, which are
/// internal-only and excluded from serialization; only the 8-character diagnostic
/// prefixes are public/diagnostic (H-03, E1.2).
/// </summary>
public sealed record LicenseInfo
{
    private LicenseInfo(FirmwareVersion firmwareVersion, bool isRegistered, string serialKeyFingerprint, string deviceIdFingerprint)
    {
        FirmwareVersion = firmwareVersion;
        IsRegistered = isRegistered;
        SerialKeyFingerprint = serialKeyFingerprint;
        DeviceIdFingerprint = deviceIdFingerprint;
    }

    public FirmwareVersion FirmwareVersion { get; }
    public bool IsRegistered { get; }

    /// <summary>Full SHA-256 hex (64 chars) for internal identity comparison. Internal only; never serialize/log.</summary>
    [JsonIgnore]
    internal string SerialKeyFingerprint { get; }
    /// <summary>Full SHA-256 hex (64 chars) for internal identity comparison. Internal only; never serialize/log.</summary>
    [JsonIgnore]
    internal string DeviceIdFingerprint { get; }

    /// <summary>Short diagnostic prefix (first 8 hex chars) — safe for logs/exports.</summary>
    [JsonInclude]
    public string SerialKeyDiagnosticFingerprint => SerialKeyFingerprint[..8];
    /// <summary>Short diagnostic prefix (first 8 hex chars) — safe for logs/exports.</summary>
    [JsonInclude]
    public string DeviceIdDiagnosticFingerprint => DeviceIdFingerprint[..8];

    /// <summary>Full-fingerprint device identity comparison without exposing the fingerprints.</summary>
    public bool HasSameDeviceIdentity(LicenseInfo? other)
        => other is not null
           && string.Equals(SerialKeyFingerprint, other.SerialKeyFingerprint, StringComparison.Ordinal)
           && string.Equals(DeviceIdFingerprint, other.DeviceIdFingerprint, StringComparison.Ordinal);

    public static LicenseInfo Create(
        FirmwareVersion firmwareVersion, bool isRegistered,
        IReadOnlyList<uint> serialKeyWords, IReadOnlyList<uint> deviceIdWords)
    {
        ArgumentNullException.ThrowIfNull(serialKeyWords);
        ArgumentNullException.ThrowIfNull(deviceIdWords);
        if (serialKeyWords.Count != 3) throw new ArgumentException("SerialKey must have exactly 3 words.", nameof(serialKeyWords));
        if (deviceIdWords.Count != 3) throw new ArgumentException("DeviceId must have exactly 3 words.", nameof(deviceIdWords));
        return new LicenseInfo(firmwareVersion, isRegistered, Fingerprint(serialKeyWords), Fingerprint(deviceIdWords));
    }

    private static string Fingerprint(IReadOnlyList<uint> words)
    {
        Span<byte> buffer = stackalloc byte[12];
        for (int i = 0; i < 3; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(i * 4, 4), words[i]);
        byte[] hash = SHA256.HashData(buffer);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Diagnostic form: masked short prefixes only, never full fingerprints or raw identifiers.</summary>
    public override string ToString()
        => $"LicenseInfo(Firmware={FirmwareVersion}, Registered={IsRegistered}, Serial~{SerialKeyDiagnosticFingerprint}, Device~{DeviceIdDiagnosticFingerprint})";
}
