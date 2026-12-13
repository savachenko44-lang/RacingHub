using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;

namespace FFBeast.Core.Tests;

/// <summary>
/// DynamicDampeningStrength READ confirmation (2026-12-09 hardware analysis):
/// saved RAW Effect payload from the E6-HW session decodes offset 14 u16 LE = 12,
/// matching the owner-visible configurator value 12%. Reading is enabled only for
/// exact tuple (1,26,1,1) with PRO registration; writing stays denied/excluded.
/// </summary>
public sealed class DynamicDampeningReadTests
{
    private static readonly FirmwareVersion Fw2611 = new(1, 26, 1, 1);
    private static readonly FirmwareVersion Fw2415 = new(1, 24, 1, 5);

    // Saved RAW Effect payload from E6-HW snapshot-original.json (rawDiagnostics.effect):
    // 1C02 0200 0000 64 00 0A 64 FF 00 64 1E 0C00 then zero padding to 64 bytes.
    private static byte[] E6EffectApiBuffer()
    {
        byte[] payload = new byte[64];
        byte[] head = Convert.FromHexString("1C020200000064000A64FF00641E0C00");
        head.CopyTo(payload, 0);
        byte[] api = new byte[65];
        api[0] = FeatureReportParser.EffectSettingsReportId;
        payload.CopyTo(api, 1);
        return api;
    }

    [Theory]
    [InlineData(1, 26, 1, 1, true, true)]
    [InlineData(1, 26, 1, 1, false, false)]
    [InlineData(1, 24, 1, 5, true, false)]
    [InlineData(0, 26, 1, 1, true, false)]
    [InlineData(1, 26, 1, 2, true, false)]
    public void ReadConfirmation_OnlyExactConfirmedTupleWithPro(
        byte releaseType, byte major, byte minor, byte patch, bool registered, bool expected)
        => Assert.Equal(expected,
            FirmwareCompatibility.IsDynamicDampeningReadConfirmed(new FirmwareVersion(releaseType, major, minor, patch), registered));

    [Fact]
    public void SavedRawVector_ParsesDynamic12WithNeighborsUnchanged()
    {
        byte[] api = E6EffectApiBuffer();

        var confirmed = FeatureReportParser.ParseEffect(api, dynamicDampeningConfirmed: true);
        Assert.Equal(12, confirmed.DynamicDampeningStrength);
        Assert.Equal(540, confirmed.MotionRange);
        Assert.Equal(2, confirmed.StaticDampeningStrength);
        Assert.Equal(0, confirmed.SoftStopDampeningStrength);
        Assert.Equal(100, confirmed.TotalEffectStrength);
        Assert.Equal(10, confirmed.SoftStopRange);
        Assert.Equal(100, confirmed.SoftStopStrength);
        Assert.Equal(-1, confirmed.DirectXConstantDirection);
        Assert.Equal(100, confirmed.DirectXConstantStrength);
        Assert.Equal(30, confirmed.DirectXPeriodicStrength);

        var unconfirmed = FeatureReportParser.ParseEffect(api, dynamicDampeningConfirmed: false);
        Assert.Null(unconfirmed.DynamicDampeningStrength);
        Assert.Equal(540, unconfirmed.MotionRange);
    }

    [Fact]
    public void SnapshotCapture_ReadsDynamicOnlyForConfirmedTupleAndLicense()
    {
        byte[] effect = E6EffectApiBuffer();

        SettingsSnapshot confirmed = SettingsSnapshot.CaptureFromBuffers(
            ProbeBuffers.Hardware(), effect, ProbeBuffers.Gpio(), ProbeBuffers.Adc(), Fw2611, isRegistered: true);
        Assert.Equal(12, confirmed.GetValue(FieldId.DynamicDampeningStrength));

        SettingsSnapshot wrongTuple = SettingsSnapshot.CaptureFromBuffers(
            ProbeBuffers.Hardware(), effect, ProbeBuffers.Gpio(), ProbeBuffers.Adc(), Fw2415, isRegistered: true);
        Assert.Null(wrongTuple.GetValue(FieldId.DynamicDampeningStrength));

        SettingsSnapshot unregistered = SettingsSnapshot.CaptureFromBuffers(
            ProbeBuffers.Hardware(), effect, ProbeBuffers.Gpio(), ProbeBuffers.Adc(), Fw2611, isRegistered: false);
        Assert.Null(unregistered.GetValue(FieldId.DynamicDampeningStrength));
    }

    [Fact]
    public void Diff_IncludesReadableValue_ButRestoreAlwaysExcludesDynamic()
    {
        SettingsSnapshot current = SettingsSnapshot.CaptureFromBuffers(
            ProbeBuffers.Hardware(), E6EffectApiBuffer(), ProbeBuffers.Gpio(), ProbeBuffers.Adc(), Fw2611, isRegistered: true);

        byte[] changedEffect = E6EffectApiBuffer();
        changedEffect[1 + 14] = 20; // DynamicDampening 12 -> 20 at payload offset 14
        changedEffect[1 + 15] = 0;
        SettingsSnapshot target = SettingsSnapshot.CaptureFromBuffers(
            ProbeBuffers.Hardware(), changedEffect, ProbeBuffers.Gpio(), ProbeBuffers.Adc(), Fw2611, isRegistered: true);

        SettingsRestorePlan plan = SettingsDiffer.BuildRestorePlan(current, target);

        SettingsDiffEntry entry = Assert.Single(plan.Entries);
        Assert.Equal(FieldId.DynamicDampeningStrength, entry.Field);
        Assert.Equal(12, entry.CurrentValue);
        Assert.Equal(20, entry.TargetValue);
        Assert.Equal(SettingsDiffDisposition.ExcludedDynamicDampening, entry.Disposition);
        Assert.Empty(plan.RestorableEntries);
    }
}
