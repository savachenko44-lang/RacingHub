using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

public sealed class MainPageTests
{
    private static MainViewModel CreateVm()
    {
        var settings = new AppSettings();
        var loc = new LocalizationService("ru");
        return TestVms.Create(
            loc,
            "main",
            _ => { },
            _ => { },
            session: null,
            motorMaxTorqueNm: settings.MotorMaxTorqueNm,
            saveMotorTorque: _ => { });
    }

    private static SettingsSnapshot Snapshot(long motionRange = 540, long total = 65, long powerLimit = 50)
    {
        var hardware = new HardwareSettings
        {
            EncoderCPR = 4096,
            IntegralGain = 100,
            ProportionalGain = 10,
            ForceEnabled = 1,
            DebugTorque = 0,
            AmplifierGain = 1,
            CalibrationMagnitude = 5,
            CalibrationSpeed = 100,
            PowerLimit = (int)powerLimit,
            BrakingLimit = 30,
            PositionSmoothing = 0,
            SpeedBufferSize = 2,
            EncoderDirection = 1,
            ForceDirection = 1,
            PolePairs = 15,
            Raw = new RawPayload64(new byte[64]),
        };
        var effect = new EffectSettings
        {
            MotionRange = (int)motionRange,
            StaticDampeningStrength = 2,
            SoftStopDampeningStrength = 0,
            TotalEffectStrength = (int)total,
            IntegratedSpringStrength = 0,
            SoftStopRange = 10,
            SoftStopStrength = 100,
            DirectXConstantDirection = 1,
            DirectXSpringStrength = 0,
            DirectXConstantStrength = 100,
            DirectXPeriodicStrength = 30,
            DynamicDampeningStrength = 12,
            Raw = new RawPayload64(new byte[64]),
        };
        var gpio = new GpioSettings(0, new byte[10], new byte[32], 0, 0, 10, 2, new RawPayload64(new byte[64]));
        var adc = new AdcSettings(
            new ushort[3], new ushort[] { 32767, 32767, 32767 },
            new byte[3], new byte[3], new byte[] { 100, 100, 100 }, new byte[3],
            new RawPayload64(new byte[64]));
        return SettingsSnapshot.Capture(
            hardware, effect, gpio, adc, new FirmwareVersion(1, 26, 1, 1), isRegistered: true);
    }

    [Fact]
    public void TelemetryMath_AngleTorqueEstimate()
    {
        Assert.Equal(270.0, TelemetryMath.AngleDegrees(10000, 540));
        Assert.Equal(-270.0, TelemetryMath.AngleDegrees(-10000, 540));
        Assert.Null(TelemetryMath.AngleDegrees(10000, null));
        Assert.Null(TelemetryMath.AngleDegrees(10000, 0));
        Assert.Equal(12.34, TelemetryMath.TorquePercent(1234));
        Assert.Equal(7.5, TelemetryMath.EstimateTorqueNm(15.0, 50));
        Assert.Equal(3, TelemetryMath.RoundWholeDegrees(2.6));
        Assert.Equal(-3, TelemetryMath.RoundWholeDegrees(-2.6));
    }

    [Fact]
    public void Snapshot_UpdatesReadOnlyMainValuesAndEstimate()
    {
        MainViewModel vm = CreateVm();

        vm.ShowSnapshot(Snapshot());

        Assert.Equal(540, vm.MotionRangeValue);
        Assert.Equal("540°", vm.MotionValueText);
        Assert.Equal("65%", vm.TotalValueText);
        Assert.Equal("50%", vm.PowerValueText);
        Assert.Equal("≈7,5 Н·м", vm.EstimateText);
        Assert.Contains("PRO", vm.DeviceLicenseText);
        Assert.Contains("RC.26.1.1", vm.DeviceFirmwareText);
    }

    [Fact]
    public void Telemetry_AngleTextUsesSnapshotMotionRange()
    {
        MainViewModel vm = CreateVm();
        vm.ShowSnapshot(Snapshot(motionRange: 540));
        var state = new DeviceState
        {
            FirmwareVersion = new FirmwareVersion(1, 26, 1, 1),
            IsRegistered = true,
            PositionRaw = 10000, // +270 degrees at 540 range
            TorqueRaw = 6500,
        };
        Guid gen = Guid.NewGuid();

        vm.ApplyTelemetry(state, DateTimeOffset.UtcNow, gen);
        vm.RefreshLiveValues();

        Assert.Equal("270°", vm.AngleText);
        Assert.Equal(270.0, vm.LiveAngleDegrees);
        Assert.Single(vm.GraphSamples!);
        Assert.Equal(65.0, vm.GraphSamples![0].TorquePercent);
    }

    [Fact]
    public void Telemetry_WithoutMotionRange_AngleUnknown()
    {
        MainViewModel vm = CreateVm();
        var state = new DeviceState
        {
            FirmwareVersion = new FirmwareVersion(1, 26, 1, 1),
            IsRegistered = true,
            PositionRaw = 5000,
            TorqueRaw = 100,
        };
        Guid gen = Guid.NewGuid();

        vm.ApplyTelemetry(state, DateTimeOffset.UtcNow, gen);
        vm.RefreshLiveValues();

        Assert.Equal("—", vm.AngleText);
        Assert.Equal(0, vm.LiveAngleDegrees);
    }

    [Fact]
    public void MainPage_ControlsStayReadOnlyInE82()
    {
        MainViewModel vm = CreateVm();
        vm.ShowSnapshot(Snapshot());

        // E8.2 is read-only: Save never enabled, values only from snapshot/telemetry.
        Assert.False(vm.SaveEnabled);
        Assert.False(vm.IsDeviceConnected); // session is null in tests; App wires the real session
    }
}
