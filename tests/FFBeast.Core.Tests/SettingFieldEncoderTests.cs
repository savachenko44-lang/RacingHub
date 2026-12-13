using FFBeast.Core.Protocol;

namespace FFBeast.Core.Tests;

public sealed class SettingFieldEncoderTests
{
    [Fact]
    public void Encode_PowerLimit_GoldenBytes()
    {
        byte[] encoded = SettingFieldEncoder.Encode(FieldId.PowerLimit, 0, 70);
        Assert.Equal(65, encoded.Length);
        Assert.Equal(0xA3, encoded[0]);
        Assert.Equal(0x14, encoded[1]);
        Assert.Equal(17, encoded[2]);
        Assert.Equal(0, encoded[3]);
        Assert.Equal(70, encoded[4]);
        Assert.True(encoded.AsSpan(5).ToArray().All(b => b == 0));
    }

    [Fact]
    public void Encode_MotionRange_U16LittleEndian()
    {
        byte[] encoded = SettingFieldEncoder.Encode(FieldId.MotionRange, 0, 900);
        Assert.Equal(5, encoded[2]);
        Assert.Equal(0x84, encoded[4]); // 900 = 0x0384 LE
        Assert.Equal(0x03, encoded[5]);
    }

    [Fact]
    public void Encode_EncoderDirection_MinusOneIs0xFF()
    {
        byte[] encoded = SettingFieldEncoder.Encode(FieldId.EncoderDirection, 0, -1);
        Assert.Equal(21, encoded[2]);
        Assert.Equal(0xFF, encoded[4]);
    }

    [Fact]
    public void Encode_IndexedPinMode_UsesIndexByte()
    {
        byte[] encoded = SettingFieldEncoder.Encode(FieldId.PinMode, 9, 10);
        Assert.Equal(28, encoded[2]);
        Assert.Equal(9, encoded[3]);
        Assert.Equal(10, encoded[4]);
    }

    [Fact]
    public void Encode_WireRepresentableBoundaryValues()
    {
        // Wire-only representability: semantic admission is a separate policy decision.
        Assert.Equal(255, SettingFieldEncoder.Encode(FieldId.PowerLimit, 0, 255)[4]);
        Assert.Equal(255, SettingFieldEncoder.Encode(FieldId.MotionRange, 0, 65535)[5]);
        Assert.Equal(0x80, SettingFieldEncoder.Encode(FieldId.EncoderDirection, 0, -128)[4]);
        Assert.Equal(0x7F, SettingFieldEncoder.Encode(FieldId.EncoderDirection, 0, 127)[4]);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(256)]
    public void Encode_UInt8Overflow_Throws(long value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => SettingFieldEncoder.Encode(FieldId.PowerLimit, 0, value));

    [Fact]
    public void Encode_UInt16Overflow_Throws()
        => Assert.Throws<ArgumentOutOfRangeException>(() => SettingFieldEncoder.Encode(FieldId.MotionRange, 0, 65536));

    [Theory]
    [InlineData(128)]
    [InlineData(-129)]
    public void Encode_Int8Overflow_Throws(long value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => SettingFieldEncoder.Encode(FieldId.EncoderDirection, 0, value));

    [Fact]
    public void Encode_UnknownFieldId_Throws()
        => Assert.Throws<ArgumentOutOfRangeException>(() => SettingFieldEncoder.Encode((FieldId)14, 0, 1));

    [Theory]
    [InlineData(FieldId.PowerLimit, 1)]
    [InlineData(FieldId.PinMode, 10)]
    [InlineData(FieldId.ButtonMode, 32)]
    [InlineData(FieldId.AdcMinDeadZone, 3)]
    public void Encode_BadIndex_Throws(FieldId id, int index)
        => Assert.Throws<ArgumentOutOfRangeException>(() => SettingFieldEncoder.Encode(id, index, 1));

    [Fact]
    public void Encode_DoesNotMutateReturnedBufferOnReEncode()
    {
        byte[] first = SettingFieldEncoder.Encode(FieldId.PowerLimit, 0, 10);
        byte[] second = SettingFieldEncoder.Encode(FieldId.PowerLimit, 0, 20);
        Assert.Equal(10, first[4]);
        Assert.Equal(20, second[4]);
    }

    [Theory]
    [InlineData(FieldId.AmplifierGain, 0, 1)]
    [InlineData(FieldId.ResetCenterOnZ0, 0, 1)]
    [InlineData(FieldId.AmplifierGain, 0, 0)]
    [InlineData(FieldId.ResetCenterOnZ0, 0, 0)]
    public void Encode_DenyAlwaysFields_AreExcludedFromMvpEncoder(FieldId id, int index, long value)
        => Assert.Throws<InvalidOperationException>(() => SettingFieldEncoder.Encode(id, index, value));

    [Theory]
    [InlineData(14)]
    [InlineData(40)]
    [InlineData(42)]
    [InlineData(44)]
    public void Encode_UnknownFieldIds_Throw(int wireId)
        => Assert.Throws<ArgumentOutOfRangeException>(() => SettingFieldEncoder.Encode((FieldId)wireId, 0, 1));

    public static IEnumerable<object[]> ReferenceCases()
    {
        // Independent literals from PROTOCOL_SPEC §5: wire id, index, value, literal value bytes.
        yield return Case(FieldId.DirectXConstantDirection, 0, 0, -1, [0xFF]);
        yield return Case(FieldId.DirectXSpringStrength, 1, 0, 70, [70]);
        yield return Case(FieldId.DirectXConstantStrength, 2, 0, 71, [71]);
        yield return Case(FieldId.DirectXPeriodicStrength, 3, 0, 72, [72]);
        yield return Case(FieldId.TotalEffectStrength, 4, 0, 80, [80]);
        yield return Case(FieldId.MotionRange, 5, 0, 900, [0x84, 0x03]);
        yield return Case(FieldId.SoftStopStrength, 6, 0, 81, [81]);
        yield return Case(FieldId.SoftStopRange, 7, 0, 12, [12]);
        yield return Case(FieldId.StaticDampeningStrength, 8, 0, 10, [0x0A, 0x00]);
        yield return Case(FieldId.SoftStopDampeningStrength, 9, 0, 20, [0x14, 0x00]);
        yield return Case(FieldId.DynamicDampeningStrength, 10, 0, 30, [0x1E, 0x00]);
        yield return Case(FieldId.ForceEnabled, 11, 0, 1, [1]);
        // AmplifierGain (13) intentionally absent: encoder refuses DenyAlways fields (E8.5.1).
        yield return Case(FieldId.CalibrationMagnitude, 15, 0, 80, [80]);
        yield return Case(FieldId.CalibrationSpeed, 16, 0, 60, [60]);
        yield return Case(FieldId.PowerLimit, 17, 0, 70, [70]);
        yield return Case(FieldId.BrakingLimit, 18, 0, 40, [40]);
        yield return Case(FieldId.PositionSmoothing, 19, 0, 25, [25]);
        yield return Case(FieldId.SpeedBufferSize, 20, 0, 8, [8]);
        yield return Case(FieldId.EncoderDirection, 21, 0, -1, [0xFF]);
        yield return Case(FieldId.ForceDirection, 22, 0, 1, [1]);
        yield return Case(FieldId.PolePairs, 23, 0, 7, [7]);
        yield return Case(FieldId.EncoderCPR, 24, 0, 4096, [0x00, 0x10]);
        yield return Case(FieldId.PGain, 25, 0, 45, [45]);
        yield return Case(FieldId.IGain, 26, 0, 300, [0x2C, 0x01]);
        yield return Case(FieldId.ExtensionMode, 27, 0, 1, [1]);
        yield return Case(FieldId.PinMode, 28, 1, 2, [2]);
        yield return Case(FieldId.ButtonMode, 29, 1, 2, [2]);
        yield return Case(FieldId.SpiMode, 30, 0, 3, [3]);
        yield return Case(FieldId.SpiLatchMode, 31, 0, 1, [1]);
        yield return Case(FieldId.SpiLatchDelay, 32, 0, 12, [12]);
        yield return Case(FieldId.SpiClkPulseLength, 33, 0, 14, [14]);
        yield return Case(FieldId.AdcMinDeadZone, 34, 1, 1000, [0xE8, 0x03]);
        yield return Case(FieldId.AdcMaxDeadZone, 35, 1, 2000, [0xD0, 0x07]);
        yield return Case(FieldId.AdcToButtonLow, 36, 1, 10, [10]);
        yield return Case(FieldId.AdcToButtonHigh, 37, 1, 90, [90]);
        yield return Case(FieldId.AdcSmoothing, 38, 1, 33, [33]);
        yield return Case(FieldId.AdcInvert, 39, 1, 1, [1]);
        yield return Case(FieldId.IntegratedSpringStrength, 43, 0, 55, [55]);
    }

    private static object[] Case(FieldId id, byte wireId, int index, long value, byte[] valueBytes)
        => [id, wireId, index, value, valueBytes];

    [Theory]
    [MemberData(nameof(ReferenceCases))]
    public void Encode_MatchesLiteralReferenceBytes(FieldId id, byte wireId, int index, long value, byte[] valueBytes)
    {
        byte[] expected = new byte[65];
        expected[0] = 0xA3;
        expected[1] = 0x14;
        expected[2] = wireId;
        expected[3] = (byte)index;
        valueBytes.CopyTo(expected, 4);

        byte[] actual = SettingFieldEncoder.Encode(id, index, value);

        Assert.True(expected.SequenceEqual(actual),
            $"Mismatch for {id}: expected {Convert.ToHexString(expected[..8])}… actual {Convert.ToHexString(actual[..8])}…");
    }
}
