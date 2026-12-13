using FFBeast.Core.Models;
using FFBeast.Core.Protocol;

namespace FFBeast.Core.Tests;

public sealed class ModelTests
{
    [Fact]
    public void FirmwareVersion_EqualityIncludesReleaseType()
    {
        Assert.Equal(new FirmwareVersion(1, 26, 1, 1), new FirmwareVersion(1, 26, 1, 1));
        Assert.NotEqual(new FirmwareVersion(1, 26, 1, 1), new FirmwareVersion(2, 26, 1, 1));
        Assert.NotEqual(new FirmwareVersion(1, 26, 1, 1), new FirmwareVersion(1, 26, 1, 2));
    }

    [Fact]
    public void RawPayload64_RequiresExactly64Bytes_AndCopies()
    {
        var source = new byte[64];
        source[0] = 7;
        var raw = new RawPayload64(source);
        source[0] = 99;
        Assert.Equal(7, raw.Span[0]);
        Assert.Throws<ArgumentException>(() => new RawPayload64(new byte[63]));
        Assert.Throws<ArgumentException>(() => new RawPayload64(new byte[65]));
    }

    [Fact]
    public void RawPayload64_DefaultIsExplicitlyInvalid()
    {
        var raw = default(RawPayload64);
        Assert.False(raw.IsValid);
        Assert.Equal(0, raw.Length);
        Assert.Equal(0, raw.Span.Length);
        Assert.Throws<InvalidOperationException>(() => raw.ToArray());
    }

    [Fact]
    public void LicenseInfo_StoresOnlyFingerprints()
    {
        var version = new FirmwareVersion(1, 26, 1, 1);
        var a = LicenseInfo.Create(version, true, [0xDEAD0001u, 2u, 3u], [4u, 5u, 6u]);
        var b = LicenseInfo.Create(version, true, [0xDEAD0001u, 2u, 3u], [4u, 5u, 6u]);
        var c = LicenseInfo.Create(version, true, [0xDEAD0002u, 2u, 3u], [4u, 5u, 6u]);

        Assert.Equal(a.SerialKeyFingerprint, b.SerialKeyFingerprint);
        Assert.NotEqual(a.SerialKeyFingerprint, c.SerialKeyFingerprint);
        // Full SHA-256 hex for internal identity; short form only for diagnostics.
        Assert.Equal(64, a.SerialKeyFingerprint.Length);
        Assert.Equal(64, a.DeviceIdFingerprint.Length);
        Assert.Equal(8, a.SerialKeyDiagnosticFingerprint.Length);
        Assert.StartsWith(a.SerialKeyDiagnosticFingerprint, a.SerialKeyFingerprint);
        Assert.StartsWith(a.DeviceIdDiagnosticFingerprint, a.DeviceIdFingerprint);
        // Neither full fingerprints nor raw identifier words leak into diagnostic output.
        string diagnostic = a.ToString();
        Assert.DoesNotContain(a.SerialKeyFingerprint, diagnostic);
        Assert.DoesNotContain(a.DeviceIdFingerprint, diagnostic);
        Assert.DoesNotContain("dead0001", diagnostic, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(a.SerialKeyDiagnosticFingerprint, diagnostic);
        Assert.True(a.IsRegistered);
        Assert.Throws<ArgumentException>(() => LicenseInfo.Create(version, true, [1u, 2u], [4u, 5u, 6u]));
    }

    [Fact]
    public void LicenseInfo_SerializationExcludesFullFingerprints()
    {
        var version = new FirmwareVersion(1, 26, 1, 1);
        var info = LicenseInfo.Create(version, true, [0xDEAD0001u, 2u, 3u], [4u, 5u, 6u]);

        string json = System.Text.Json.JsonSerializer.Serialize(info);

        Assert.DoesNotContain(info.SerialKeyFingerprint, json);
        Assert.DoesNotContain(info.DeviceIdFingerprint, json);
        Assert.DoesNotContain("dead0001", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(info.SerialKeyDiagnosticFingerprint, json);
        Assert.Contains(info.DeviceIdDiagnosticFingerprint, json);
    }

    [Fact]
    public void LicenseInfo_HasSameDeviceIdentity_UsesFullFingerprints()
    {
        var version = new FirmwareVersion(1, 26, 1, 1);
        var a = LicenseInfo.Create(version, true, [7u, 8u, 9u], [10u, 11u, 12u]);
        var same = LicenseInfo.Create(version, false, [7u, 8u, 9u], [10u, 11u, 12u]);
        var different = LicenseInfo.Create(version, true, [7u, 8u, 9u], [10u, 11u, 13u]);

        Assert.True(a.HasSameDeviceIdentity(same));
        Assert.False(a.HasSameDeviceIdentity(different));
        Assert.False(a.HasSameDeviceIdentity(null));
    }

    [Fact]
    public void EffectSettings_DynamicDampeningCanBeUnknown()
    {
        var unknown = new EffectSettings
        {
            MotionRange = 900, StaticDampeningStrength = 0, SoftStopDampeningStrength = 0,
            TotalEffectStrength = 50, IntegratedSpringStrength = 0, SoftStopRange = 10,
            SoftStopStrength = 0, DirectXConstantDirection = 1, DirectXSpringStrength = 0,
            DirectXConstantStrength = 0, DirectXPeriodicStrength = 0,
            DynamicDampeningStrength = null, Raw = new RawPayload64(new byte[64]),
        };
        Assert.Null(unknown.DynamicDampeningStrength);

        var known = unknown with { DynamicDampeningStrength = 25 };
        Assert.Equal(25, known.DynamicDampeningStrength);
    }

    [Fact]
    public void GpioSettings_DefensivelyCopiesArraysAndValidatesLengths()
    {
        var pins = new byte[10];
        var buttons = new byte[32];
        var gpio = new GpioSettings(1, pins, buttons, 0, 0, 10, 10, new RawPayload64(new byte[64]));
        pins[0] = 9;
        buttons[0] = 9;
        Assert.Equal(0, gpio.PinModes[0]);
        Assert.Equal(0, gpio.ButtonModes[0]);
        Assert.Throws<ArgumentException>(() => new GpioSettings(1, new byte[9], buttons, 0, 0, 0, 0, new RawPayload64(new byte[64])));
        Assert.Throws<ArgumentException>(() => new GpioSettings(1, pins, new byte[31], 0, 0, 0, 0, new RawPayload64(new byte[64])));
    }

    [Fact]
    public void AdcSettings_DefensivelyCopiesArraysAndValidatesLengths()
    {
        var min = new ushort[] { 1, 2, 3 };
        var adc = new AdcSettings(min, new ushort[3], new byte[3], new byte[3], new byte[3], new byte[3], new RawPayload64(new byte[64]));
        min[0] = 99;
        Assert.Equal(1, adc.AxisMin[0]);
        Assert.Throws<ArgumentException>(() => new AdcSettings(new ushort[2], new ushort[3], new byte[3], new byte[3], new byte[3], new byte[3], new RawPayload64(new byte[64])));
    }
}
