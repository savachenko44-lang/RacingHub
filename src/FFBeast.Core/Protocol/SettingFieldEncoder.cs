using System.Buffers.Binary;

namespace FFBeast.Core.Protocol;

/// <summary>
/// Encoder for the single supported write format: generic output report 0xA3
/// with subcommand 0x14 (SettingFieldData). Encoding proves only wire
/// representability; it is NOT permission to write (admission is
/// FirmwareCompatibility's decision at the session layer, E6).
/// No encoders exist for Direct Control, DFU, Activation, ResetCenter or save:
/// those remain documentation-only in the MVP (H-04).
/// </summary>
public static class SettingFieldEncoder
{
    public const byte GenericReportId = 0xA3;
    public const byte SettingFieldSubcommand = 0x14;
    public const int ApiBufferLength = 65;

    public static byte[] Encode(FieldId id, int index, long value)
    {
        FieldDescriptor field = FieldCatalog.Get(id);
        if (field.License == LicenseRequirement.DenyAlways)
            throw new InvalidOperationException(
                $"Field {field.Name} ({id}) is DenyAlways and has no encoder in the MVP.");
        field.ValidateWireValue(index, value);

        byte[] buffer = new byte[ApiBufferLength];
        buffer[0] = GenericReportId;
        buffer[1] = SettingFieldSubcommand;
        buffer[2] = field.WireId;
        buffer[3] = (byte)index;
        switch (field.WireType)
        {
            case WireType.UInt8:
                buffer[4] = (byte)value;
                break;
            case WireType.Int8:
                buffer[4] = unchecked((byte)(sbyte)value);
                break;
            case WireType.UInt16:
                BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), (ushort)value);
                break;
        }
        return buffer;
    }

    /// <summary>Trial-only encoder for the write-only ResetCenterOnZ0 alias
    /// (E8.5.3 Light L-D). The public Encode refuses DenyAlways fields; this
    /// internal path is reachable only from the Core writer when an exact
    /// approved trial transition for field 41 was matched, and the channel
    /// boundary independently re-checks the trial admission token.</summary>
    internal static byte[] EncodeResetCenterOnZ0Trial(int index, long value)
    {
        if (index != 0 || value is not (0 or 1))
            throw new ArgumentOutOfRangeException(nameof(value), value,
                "ResetCenterOnZ0 trial encoding accepts only index 0 and values 0/1.");
        byte[] buffer = new byte[ApiBufferLength];
        buffer[0] = GenericReportId;
        buffer[1] = SettingFieldSubcommand;
        buffer[2] = (byte)FieldId.ResetCenterOnZ0;
        buffer[3] = (byte)index;
        buffer[4] = (byte)value;
        return buffer;
    }
}
