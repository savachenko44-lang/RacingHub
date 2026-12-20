using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;

namespace FFBeast.Core.Tests;

/// <summary>
/// DynamicDampeningStrength READ (E12.3/D6/R2): the field decodes from the fixed
/// Effect struct layout (offset 14, u16 LE) on every firmware tuple and license,
/// like every other fixed-layout field. Saved RAW vector from the E6-HW session
/// still decodes to 12; write admission stays license-gated downstream (Light
/// denied, PRO admitted/attempted with read-back verdict).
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

    [Fact]
    public void SavedRawVector_ParsesDynamic12WithNeighborsUnchanged()
    {
        byte[] api = E6EffectApiBuffer();

        var parsed = FeatureReportParser.ParseEffect(api);
        Assert.Equal(12, parsed.DynamicDampeningStrength);
        Assert.Equal(540, parsed.MotionRange);
        Assert.Equal(2, parsed.StaticDampeningStrength);
        Assert.Equal(0, parsed.SoftStopDampeningStrength);
        Assert.Equal(100, parsed.TotalEffectStrength);
        Assert.Equal(10, parsed.SoftStopRange);
        Assert.Equal(100, parsed.SoftStopStrength);
        Assert.Equal(-1, parsed.DirectXConstantDirection);
        Assert.Equal(100, parsed.DirectXConstantStrength);
        Assert.Equal(30, parsed.DirectXPeriodicStrength);
    }

    [Fact]
    public void SnapshotCapture_ReadsDynamicOnEveryTupleAndLicense()
    {
        byte[] effect = E6EffectApiBuffer();

        SettingsSnapshot confirmed = SettingsSnapshot.CaptureFromBuffers(
            ProbeBuffers.Hardware(), effect, ProbeBuffers.Gpio(), ProbeBuffers.Adc(), Fw2611, isRegistered: true);
        Assert.Equal(12, confirmed.GetValue(FieldId.DynamicDampeningStrength));

        SettingsSnapshot otherTuple = SettingsSnapshot.CaptureFromBuffers(
            ProbeBuffers.Hardware(), effect, ProbeBuffers.Gpio(), ProbeBuffers.Adc(), Fw2415, isRegistered: true);
        Assert.Equal(12, otherTuple.GetValue(FieldId.DynamicDampeningStrength));

        SettingsSnapshot unregistered = SettingsSnapshot.CaptureFromBuffers(
            ProbeBuffers.Hardware(), effect, ProbeBuffers.Gpio(), ProbeBuffers.Adc(), Fw2611, isRegistered: false);
        Assert.Equal(12, unregistered.GetValue(FieldId.DynamicDampeningStrength));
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
