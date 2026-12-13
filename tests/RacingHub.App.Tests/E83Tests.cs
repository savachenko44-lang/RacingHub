using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using RacingHub.App.Localization;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

public sealed class E83Tests
{
    private static SettingsSnapshot Snapshot(bool registered = true, int? dynamicDampening = 12)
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
            PowerLimit = 50,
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
            MotionRange = 540,
            StaticDampeningStrength = 2,
            SoftStopDampeningStrength = 0,
            TotalEffectStrength = 100,
            IntegratedSpringStrength = 0,
            SoftStopRange = 10,
            SoftStopStrength = 100,
            DirectXConstantDirection = -1,
            DirectXSpringStrength = 0,
            DirectXConstantStrength = 100,
            DirectXPeriodicStrength = 30,
            DynamicDampeningStrength = dynamicDampening,
            Raw = new RawPayload64(new byte[64]),
        };
        byte[] pins = [0, 0, 0, 0, 0, 0, 0, 0, 2, 2];
        byte[] buttons = Enumerable.Repeat((byte)1, 32).ToArray();
        var gpio = new GpioSettings(0, pins, buttons, 0, 0, 10, 2, new RawPayload64(new byte[64]));
        var adc = new AdcSettings(
            new ushort[3], new ushort[] { 32767, 32767, 32767 },
            new byte[] { 50, 50, 50 }, new byte[3], new byte[] { 100, 100, 100 }, new byte[3],
            new RawPayload64(new byte[64]));
        return SettingsSnapshot.Capture(
            hardware, effect, gpio, adc, new FirmwareVersion(1, 26, 1, 1), registered);
    }

    private static MainViewModel CreateVm()
    {
        var loc = new LocalizationService("ru");
        return new MainViewModel(
            loc, "main", _ => { }, _ => { },
            session: null, motorMaxTorqueNm: 15.0, saveMotorTorque: _ => { });
    }

    [Fact]
    public void Effects_MapsSnapshotValuesReadOnly()
    {
        var vm = new EffectsViewModel();
        vm.Apply(Snapshot());

        Assert.Equal(540, vm.MotionRange);
        Assert.Equal("540°", vm.MotionRangeText);
        Assert.Equal("100%", vm.TotalEffectText);
        Assert.Equal("2%", vm.StaticDampeningText);
        Assert.Equal("12%", vm.DynamicDampeningText);
        Assert.Equal("10°", vm.SoftStopRangeText);
        Assert.False(vm.InvertConstantOn); // direction -1 = not inverted (mockup051 demo)
    }

    [Fact]
    public void Effects_DynamicDampeningUnknownWhenSnapshotHasNull()
    {
        var vm = new EffectsViewModel();
        vm.Apply(Snapshot(dynamicDampening: null));

        Assert.False(vm.HasDynamicDampening);
        Assert.Equal("—", vm.DynamicDampeningText);
    }

    [Fact]
    public void Engineering_MapsSnapshotAndToggles()
    {
        var vm = new EngineeringViewModel();
        vm.Apply(Snapshot());

        Assert.Equal("50%", vm.PowerLimitText);
        Assert.Equal("15", vm.PolePairsText);
        Assert.Equal("4096", vm.EncoderCprText);
        Assert.True(vm.EnableForcesOn);
        Assert.True(vm.InvertJoystickOn);
        Assert.True(vm.InvertForceOn);
        Assert.False(vm.DebugForcesOn);
        Assert.Equal("100", vm.IGainText);
        Assert.Equal("2", vm.SpeedBufferSizeText);
    }

    [Fact]
    public void Periphery_MapsPinsButtonsSpiAndAxes()
    {
        var vm = new PeripheryViewModel();
        vm.Apply(Snapshot());

        Assert.Equal(4, vm.PinsLeft.Count);
        Assert.Equal("Pin 1", vm.PinsLeft[0].Label);
        Assert.Equal("Disabled", vm.PinsLeft[0].ValueText);
        Assert.Equal(4, vm.PinsRight.Count);
        Assert.Equal("Pin 8", vm.PinsRight[3].Label);
        Assert.Equal(2, vm.Encoders.Count);
        Assert.Equal("Z0", vm.Encoders[0].Label);
        Assert.Equal("Analog", vm.Encoders[0].ValueText);
        Assert.Equal("Analog", vm.Encoders[1].ValueText);

        Assert.Equal(8, vm.Buttons1.Count);
        Assert.Equal(32, vm.Buttons1.Count + vm.Buttons2.Count + vm.Buttons3.Count + vm.Buttons4.Count);
        Assert.Equal("Button 32", vm.Buttons4[7].Label);
        Assert.Equal("Normal", vm.Buttons4[7].ValueText);

        Assert.Equal("Disabled", vm.ExtensionModeText);
        Assert.Equal("Mode 0", vm.SpiModeText);
        Assert.Equal("Latch UP", vm.SpiLatchModeText);
        Assert.Equal("10", vm.SpiLatchDelayText);
        Assert.Equal("2", vm.SpiClkPulseLengthText);

        Assert.Equal(32767, vm.Axes[0].UpperDeadZone);
        Assert.Equal("50", vm.Axes[2].SmoothingText);
        Assert.False(vm.Axes[1].InvertOn);
    }

    private static SettingsSnapshot SnapshotWithPins(byte[] pins, byte extensionMode = 0)
    {
        var hardware = new HardwareSettings
        {
            EncoderCPR = 4096, IntegralGain = 100, ProportionalGain = 10, ForceEnabled = 1,
            DebugTorque = 0, AmplifierGain = 1, CalibrationMagnitude = 5, CalibrationSpeed = 100,
            PowerLimit = 50, BrakingLimit = 30, PositionSmoothing = 0, SpeedBufferSize = 2,
            EncoderDirection = 1, ForceDirection = 1, PolePairs = 15,
            Raw = new RawPayload64(new byte[64]),
        };
        var effect = new EffectSettings
        {
            MotionRange = 540, StaticDampeningStrength = 2, SoftStopDampeningStrength = 0,
            TotalEffectStrength = 100, IntegratedSpringStrength = 0, SoftStopRange = 10,
            SoftStopStrength = 100, DirectXConstantDirection = -1, DirectXSpringStrength = 0,
            DirectXConstantStrength = 100, DirectXPeriodicStrength = 30, DynamicDampeningStrength = 12,
            Raw = new RawPayload64(new byte[64]),
        };
        var gpio = new GpioSettings(extensionMode, pins, Enumerable.Repeat((byte)1, 32).ToArray(), 0, 0, 10, 2, new RawPayload64(new byte[64]));
        var adc = new AdcSettings(new ushort[3], new ushort[] { 32767, 32767, 32767 },
            new byte[3], new byte[3], new byte[] { 100, 100, 100 }, new byte[3], new RawPayload64(new byte[64]));
        return SettingsSnapshot.Capture(hardware, effect, gpio, adc, new FirmwareVersion(1, 26, 1, 1), true);
    }

    /// <summary>E8.6-PRO-Periphery: shipped-Setup GPIO matrix (owner-confirmed
    /// 2026-12-12) — common modes everywhere, Generic on Pin 1–8, Analog on
    /// Pin 1–3 only, Braking PWM on Pin 8 only (displayed, write-gated in Core).</summary>
    [Fact]
    public void Periphery_PinOptionLists_MatchOwnerMatrix()
    {
        var vm = new PeripheryViewModel();
        vm.Apply(SnapshotWithPins(new byte[10]));

        Assert.Equal(new long[] { 0, 1, 2, 3, 4, 5, 6, 7, 9, 10 }, vm.PinsLeft[0].OptionValues); // Pin 1: 10
        Assert.Equal(new long[] { 0, 1, 2, 3, 4, 5, 6, 7, 9, 10 }, vm.PinsLeft[2].OptionValues); // Pin 3: 10
        Assert.Equal(new long[] { 0, 1, 3, 4, 5, 6, 7, 9, 10 }, vm.PinsLeft[3].OptionValues);    // Pin 4: 9, no Analog
        Assert.Equal(new long[] { 0, 1, 3, 4, 5, 6, 7, 9, 10 }, vm.PinsRight[2].OptionValues);   // Pin 7: 9
        Assert.Equal(new long[] { 0, 1, 3, 4, 5, 6, 7, 8, 9, 10 }, vm.PinsRight[3].OptionValues); // Pin 8: 10 incl. Braking PWM
        Assert.Equal(new long[] { 0, 3, 4, 5, 6, 7, 9, 10 }, vm.Encoders[0].OptionValues);        // Z0: 8
        Assert.Equal(new long[] { 0, 3, 4, 5, 6, 7, 9, 10 }, vm.Encoders[1].OptionValues);        // Z1: 8
        Assert.Contains("Braking PWM", vm.PinsRight[3].Options);

        // A current value outside the offered list (legacy Analog on Z0/Z1 in
        // the default snapshot) is preserved as an extra displayed option —
        // never silently normalized to a listed mode.
        var legacy = new PeripheryViewModel();
        legacy.Apply(Snapshot());
        Assert.Equal(2, legacy.Encoders[0].OptionValues[0]);
        Assert.Equal(0, legacy.Encoders[0].SelectedIndex);
        Assert.Equal("Analog", legacy.Encoders[0].ValueText);
    }

    /// <summary>Availability is derived from the Confirmed snapshot only:
    /// deferred staging (Desired) must not flip sections before Save.</summary>
    [Fact]
    public void Periphery_Availability_FromConfirmedNotDesired()
    {
        var vm = new PeripheryViewModel();
        var confirmedNone = SnapshotWithPins(new byte[10]);
        byte[] desiredPins = new byte[10];
        desiredPins[1] = 1; // Pin 2 Generic (staged only)
        desiredPins[9] = 2; // Z1 Analog (staged only)
        var desiredStaged = SnapshotWithPins(desiredPins);

        vm.Apply(desiredStaged, confirmedNone);
        Assert.False(vm.ButtonsTabAvailable);
        Assert.False(vm.AnalogTabAvailable);
        Assert.False(vm.Buttons1[0].IsEditable);
        Assert.False(vm.Axes[0].IsEditable);

        // Confirmed Generic + Analog + SPI Custom: everything active.
        byte[] activePins = new byte[10];
        activePins[1] = 1;
        activePins[9] = 2;
        var confirmedActive = SnapshotWithPins(activePins, extensionMode: 1);
        vm.Apply(confirmedNone, confirmedActive);
        Assert.True(vm.ButtonsTabAvailable);
        Assert.True(vm.AnalogTabAvailable);
        Assert.True(vm.GpioButtonsActive);
        Assert.True(vm.ShiftRegisterActive);
        Assert.True(vm.Buttons1[0].IsEditable);
        Assert.True(vm.Buttons2[0].IsEditable); // Shift Register via SPI Custom
        Assert.True(vm.Axes[0].IsEditable);

        // SPI Custom alone (no Generic): tab available via Shift Register,
        // GPIO group stays grey, Analog stays unavailable.
        var confirmedSpiOnly = SnapshotWithPins(new byte[10], extensionMode: 1);
        vm.Apply(confirmedNone, confirmedSpiOnly);
        Assert.True(vm.ButtonsTabAvailable);
        Assert.False(vm.AnalogTabAvailable);
        Assert.False(vm.GpioButtonsActive);
        Assert.True(vm.ShiftRegisterActive);
        Assert.False(vm.Buttons1[0].IsEditable);
        Assert.True(vm.Buttons2[0].IsEditable);
    }

    [Fact]
    public void PeripheryModeTexts_OfficialSetupNames()
    {
        Assert.Equal("Disabled", PeripheryModeTexts.PinMode(0));
        Assert.Equal("Generic button", PeripheryModeTexts.PinMode(1));
        Assert.Equal("Analog", PeripheryModeTexts.PinMode(2));
        Assert.Equal("SPI CS", PeripheryModeTexts.PinMode(3));
        Assert.Equal("Reset center button", PeripheryModeTexts.PinMode(7));
        Assert.Equal("Reboot", PeripheryModeTexts.PinMode(10));
        Assert.Equal("Normal", PeripheryModeTexts.ButtonMode(1));
        Assert.Equal("Latch UP", PeripheryModeTexts.SpiLatchMode(0));
        Assert.Equal("Latch DOWN", PeripheryModeTexts.SpiLatchMode(1));
    }

    [Fact]
    public void PeripheryAvailability_AdaptiveRules()
    {
        // Read successfully (PRO or Light): settings are displayed -> available.
        Assert.True(PeripheryAvailability.IsAvailable(Snapshot(registered: true)));
        Assert.True(PeripheryAvailability.IsAvailable(Snapshot(registered: false)));
        // No snapshot yet (disconnected): page stays browsable with unknown values.
        Assert.True(PeripheryAvailability.IsAvailable(null));
        // Snapshot present but no periphery value read: nothing available -> section unavailable.
        Assert.False(PeripheryAvailability.IsAvailable(new SettingsSnapshot()));
    }

    [Fact]
    public void MainVm_PropagatesSnapshotToE83PagesAndNav()
    {
        MainViewModel vm = CreateVm();
        vm.ShowSnapshot(Snapshot(dynamicDampening: null));

        Assert.Equal("540°", vm.Effects.MotionRangeText);
        Assert.Equal("—", vm.Effects.DynamicDampeningText);
        Assert.Equal("4096", vm.Engineering.EncoderCprText);
        Assert.Equal("Analog", vm.Periphery.Encoders[0].ValueText);
        Assert.True(vm.Pages.First(p => p.Key == "periphery").IsEnabled);

        vm.ShowSnapshot(new SettingsSnapshot());
        Assert.False(vm.Pages.First(p => p.Key == "periphery").IsEnabled);
        Assert.Equal("—", vm.Periphery.Encoders[0].ValueText);
    }
}
