using System.Buffers.Binary;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;

namespace FFBeast.Core.Tests;

public sealed class FeatureParserTests
{
    private static byte[] ApiBuffer(byte reportId)
    {
        var buffer = new byte[65];
        buffer[0] = reportId;
        return buffer;
    }

    private static void PutU16(byte[] buffer, int payloadOffset, ushort value)
        => BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(1 + payloadOffset, 2), value);

    private static void PutU32(byte[] buffer, int payloadOffset, uint value)
        => BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1 + payloadOffset, 4), value);

    private static void PutI16(byte[] buffer, int payloadOffset, short value)
        => BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(1 + payloadOffset, 2), value);

    [Fact]
    public void ParseEffect_GoldenBuffer_DecodesAllFields()
    {
        var b = ApiBuffer(0x22);
        PutU16(b, 0, 900);      // MotionRange
        PutU16(b, 2, 10);       // StaticDampening
        PutU16(b, 4, 20);       // SoftStopDampening
        b[1 + 6] = 80;          // TotalEffectStrength
        b[1 + 7] = 5;           // IntegratedSpring
        b[1 + 8] = 15;          // SoftStopRange
        b[1 + 9] = 30;          // SoftStopStrength
        b[1 + 10] = 0xFF;       // DirectXConstantDirection = -1
        b[1 + 11] = 1;
        b[1 + 12] = 2;
        b[1 + 13] = 3;
        PutU16(b, 14, 40);      // DynamicDampening

        var fake = new FakeTransport();
        fake.EnqueueFeatureReport(0x22, b);
        var parsed = FeatureReportParser.ParseEffect(fake.GetFeatureReport(0x22), dynamicDampeningConfirmed: true);

        Assert.Equal(900, parsed.MotionRange);
        Assert.Equal(10, parsed.StaticDampeningStrength);
        Assert.Equal(20, parsed.SoftStopDampeningStrength);
        Assert.Equal(80, parsed.TotalEffectStrength);
        Assert.Equal(5, parsed.IntegratedSpringStrength);
        Assert.Equal(15, parsed.SoftStopRange);
        Assert.Equal(30, parsed.SoftStopStrength);
        Assert.Equal(-1, parsed.DirectXConstantDirection);
        Assert.Equal(1, parsed.DirectXSpringStrength);
        Assert.Equal(2, parsed.DirectXConstantStrength);
        Assert.Equal(3, parsed.DirectXPeriodicStrength);
        Assert.Equal(40, parsed.DynamicDampeningStrength);
        Assert.Equal(b.AsSpan(1), parsed.Raw.Span);
    }

    [Fact]
    public void ParseEffect_UnconfirmedDynamic_StaysUnknownEvenWithBytesPresent()
    {
        var b = ApiBuffer(0x22);
        PutU16(b, 14, 40);
        var parsed = FeatureReportParser.ParseEffect(b, dynamicDampeningConfirmed: false);
        Assert.Null(parsed.DynamicDampeningStrength);
    }

    [Fact]
    public void ParseHardware_GoldenBuffer_DecodesAllFields_WithIGainBeforePGain()
    {
        var b = ApiBuffer(0x21);
        PutU16(b, 0, 4096);     // EncoderCPR
        PutU16(b, 2, 300);      // IntegralGain comes BEFORE ProportionalGain in the struct
        b[1 + 4] = 45;          // ProportionalGain
        b[1 + 5] = 1;           // ForceEnabled
        b[1 + 6] = 0;           // DebugTorque
        b[1 + 7] = 2;           // AmplifierGain
        b[1 + 8] = 80;          // CalibrationMagnitude
        b[1 + 9] = 60;          // CalibrationSpeed
        b[1 + 10] = 70;         // PowerLimit
        b[1 + 11] = 40;         // BrakingLimit
        b[1 + 12] = 25;         // PositionSmoothing
        b[1 + 13] = 8;          // SpeedBufferSize
        b[1 + 14] = 0xFF;       // EncoderDirection = -1
        b[1 + 15] = 1;          // ForceDirection = +1
        b[1 + 16] = 7;          // PolePairs

        var parsed = FeatureReportParser.ParseHardware(b);

        Assert.Equal(4096, parsed.EncoderCPR);
        Assert.Equal(300, parsed.IntegralGain);
        Assert.Equal(45, parsed.ProportionalGain);
        Assert.Equal(1, parsed.ForceEnabled);
        Assert.Equal(0, parsed.DebugTorque);
        Assert.Equal(2, parsed.AmplifierGain);
        Assert.Equal(80, parsed.CalibrationMagnitude);
        Assert.Equal(60, parsed.CalibrationSpeed);
        Assert.Equal(70, parsed.PowerLimit);
        Assert.Equal(40, parsed.BrakingLimit);
        Assert.Equal(25, parsed.PositionSmoothing);
        Assert.Equal(8, parsed.SpeedBufferSize);
        Assert.Equal(-1, parsed.EncoderDirection);
        Assert.Equal(1, parsed.ForceDirection);
        Assert.Equal(7, parsed.PolePairs);
        Assert.Equal(b.AsSpan(1), parsed.Raw.Span);
    }

    [Fact]
    public void ParseLicense_GoldenBuffer_MasksIdentifiers()
    {
        var b = ApiBuffer(0x25);
        b[1 + 0] = 2; b[1 + 1] = 26; b[1 + 2] = 1; b[1 + 3] = 1;
        PutU32(b, 4, 0x01020304u); PutU32(b, 8, 0xA0B0C0D0u); PutU32(b, 12, 7u);
        PutU32(b, 16, 0x11223344u); PutU32(b, 20, 5u); PutU32(b, 24, 6u);
        b[1 + 28] = 1;

        var parsed = FeatureReportParser.ParseLicense(b);
        var expected = LicenseInfo.Create(new FirmwareVersion(2, 26, 1, 1), true,
            [0x01020304u, 0xA0B0C0D0u, 7u], [0x11223344u, 5u, 6u]);

        Assert.Equal(expected, parsed);
        Assert.Equal(new FirmwareVersion(2, 26, 1, 1), parsed.FirmwareVersion);
        Assert.True(parsed.IsRegistered);
        Assert.DoesNotContain(parsed.SerialKeyFingerprint, parsed.ToString());
    }

    [Fact]
    public void ParseGpio_GoldenBuffer_DecodesArrays()
    {
        var b = ApiBuffer(0xA1);
        b[1 + 0] = 1;
        for (int i = 0; i < 10; i++) b[1 + 1 + i] = (byte)(i % 11);
        for (int i = 0; i < 32; i++) b[1 + 11 + i] = (byte)(i % 5);
        b[1 + 43] = 2; b[1 + 44] = 1; b[1 + 45] = 12; b[1 + 46] = 14;

        var parsed = FeatureReportParser.ParseGpio(b);

        Assert.Equal(1, parsed.ExtensionMode);
        Assert.Equal(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 }, parsed.PinModes);
        Assert.Equal(32, parsed.ButtonModes.Length);
        Assert.Equal(4, parsed.ButtonModes[29]);
        Assert.Equal(2, parsed.SpiMode);
        Assert.Equal(1, parsed.SpiLatchMode);
        Assert.Equal(12, parsed.SpiLatchDelay);
        Assert.Equal(14, parsed.SpiClkPulseLength);
    }

    [Fact]
    public void ParseAdc_GoldenBuffer_DecodesArrays()
    {
        var b = ApiBuffer(0xA2);
        PutU16(b, 0, 10); PutU16(b, 2, 20); PutU16(b, 4, 30);
        PutU16(b, 6, 1000); PutU16(b, 8, 2000); PutU16(b, 10, 3000);
        b[1 + 12] = 1; b[1 + 13] = 2; b[1 + 14] = 3;
        b[1 + 15] = 4; b[1 + 16] = 5; b[1 + 17] = 6;
        b[1 + 18] = 90; b[1 + 19] = 91; b[1 + 20] = 92;
        b[1 + 21] = 1; b[1 + 22] = 0; b[1 + 23] = 1;

        var parsed = FeatureReportParser.ParseAdc(b);

        Assert.Equal(new ushort[] { 10, 20, 30 }, parsed.AxisMin);
        Assert.Equal(new ushort[] { 1000, 2000, 3000 }, parsed.AxisMax);
        Assert.Equal(new byte[] { 1, 2, 3 }, parsed.Smoothing);
        Assert.Equal(new byte[] { 4, 5, 6 }, parsed.ToButtonLow);
        Assert.Equal(new byte[] { 90, 91, 92 }, parsed.ToButtonHigh);
        Assert.Equal(new byte[] { 1, 0, 1 }, parsed.Invert);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(66)]
    [InlineData(128)]
    public void Parsers_RejectWrongApiBufferLength(int length)
    {
        byte[] b = new byte[length];
        if (length > 0) b[0] = 0x22;
        Assert.Throws<ArgumentException>(() => FeatureReportParser.ParseEffect(b, false));
        Assert.Throws<ArgumentException>(() => FeatureReportParser.ParseHardware(b));
        Assert.Throws<ArgumentException>(() => FeatureReportParser.ParseLicense(b));
        Assert.Throws<ArgumentException>(() => FeatureReportParser.ParseGpio(b));
        Assert.Throws<ArgumentException>(() => FeatureReportParser.ParseAdc(b));
        Assert.Throws<ArgumentException>(() => TelemetryParser.Parse(b));
    }

    [Fact]
    public void Parsers_RejectWrongReportId()
    {
        var hardwareBuffer = ApiBuffer(0x21);
        Assert.Throws<ArgumentException>(() => FeatureReportParser.ParseEffect(hardwareBuffer, false));
        var effectBuffer = ApiBuffer(0x22);
        Assert.Throws<ArgumentException>(() => FeatureReportParser.ParseHardware(effectBuffer));
        Assert.Throws<ArgumentException>(() => FeatureReportParser.ParseLicense(effectBuffer));
        Assert.Throws<ArgumentException>(() => FeatureReportParser.ParseGpio(effectBuffer));
        Assert.Throws<ArgumentException>(() => FeatureReportParser.ParseAdc(effectBuffer));
        Assert.Throws<ArgumentException>(() => TelemetryParser.Parse(effectBuffer));
    }

    [Fact]
    public void ParseTelemetry_GoldenBuffer_DecodesDocumentedFieldsOnly()
    {
        var b = ApiBuffer(0xA3);
        b[1 + 0] = 3; b[1 + 1] = 24; b[1 + 2] = 1; b[1 + 3] = 5;
        b[1 + 4] = 1;
        PutI16(b, 5, -5000);
        PutI16(b, 7, 7500);
        // Trailing bytes are not documented fields: filling them must not change decoding.
        for (int i = 9; i < 64; i++) b[1 + i] = 0xFF;

        var parsed = TelemetryParser.Parse(b);

        Assert.Equal(new FirmwareVersion(3, 24, 1, 5), parsed.FirmwareVersion);
        Assert.True(parsed.IsRegistered);
        Assert.Equal(-5000, parsed.PositionRaw);
        Assert.Equal(7500, parsed.TorqueRaw);
    }
}
