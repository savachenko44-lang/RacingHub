using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using RacingHub.App.Localization;

namespace RacingHub.App.ViewModels;

/// <summary>One periphery editor row (pin/button): label + mode combo selection.</summary>
public partial class PeripheryRowVm : ObservableObject
{
    public PeripheryRowVm(string label, string valueText, int index, FieldId field,
        IReadOnlyList<string> options, IReadOnlyList<long> optionValues, bool isEditable)
    {
        Label = label;
        ValueText = valueText;
        Index = index;
        Field = field;
        Options = options;
        OptionValues = optionValues;
        IsEditable = isEditable;
    }

    public string Label { get; }
    public int Index { get; }
    public FieldId Field { get; }
    public IReadOnlyList<string> Options { get; }
    public IReadOnlyList<long> OptionValues { get; }
    public bool IsEditable { get; }

    internal Action<PeripheryRowVm>? ChangedCallback;

    [ObservableProperty] private string _valueText;
    [ObservableProperty] private int _selectedIndex = -1;

    partial void OnSelectedIndexChanged(int value)
    {
        if (value >= 0 && value < OptionValues.Count)
        {
            ChangedCallback?.Invoke(this);
        }
    }
}

/// <summary>
/// Adaptive periphery availability (owner decision 2026-12-10): the section is not
/// blocked wholesale by license. It is available when at least one periphery setting
/// was read into the snapshot; a disconnected/unknown state stays browsable.
/// A single missing value is never proof of unsupported hardware.
/// </summary>
public static class PeripheryAvailability
{
    public static bool IsAvailable(SettingsSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return true;
        }

        return snapshot.GetValue(FieldId.ExtensionMode) is not null
            || snapshot.GetValue(FieldId.PinMode, 0) is not null
            || snapshot.GetValue(FieldId.ButtonMode, 0) is not null
            || snapshot.GetValue(FieldId.SpiMode) is not null
            || snapshot.GetValue(FieldId.AdcMinDeadZone, 0) is not null;
    }
}

/// <summary>Display texts for periphery enum values (official Setup names; raw fallback).</summary>
public static class PeripheryModeTexts
{
    public static string PinMode(long value) => value switch
    {
        0 => "Disabled",
        1 => "Generic button",
        2 => "Analog",
        3 => "SPI CS",
        4 => "SPI SCK",
        5 => "SPI MISO",
        6 => "Enable effects switch",
        7 => "Reset center button",
        8 => "Braking PWM",
        9 => "Effect LED",
        10 => "Reboot",
        _ => value.ToString(),
    };

    public static string ExtensionMode(long value) => value switch
    {
        0 => "Disabled",
        1 => "Custom",
        2 => "SPI 3xCD4021",
        3 => "SPI 3xSN74HC165",
        4 => "SPI TMStyle",
        5 => "SPI VPC",
        _ => value.ToString(),
    };

    public static string SpiMode(long value) => $"Mode {value}";

    public static string SpiLatchMode(long value) => value switch
    {
        0 => "Latch UP",
        1 => "Latch DOWN",
        _ => value.ToString(),
    };

    public static string ButtonMode(long value) => value switch
    {
        0 => "None",
        1 => "Normal",
        2 => "Inverted",
        3 => "Pulse",
        4 => "PulseInverted",
        _ => value.ToString(),
    };
}

public partial class EffectsViewModel : ObservableObject
{
    [ObservableProperty] private double _motionRange;
    [ObservableProperty] private bool _hasMotionRange;
    [ObservableProperty] private double _totalEffect;
    [ObservableProperty] private bool _hasTotalEffect;
    [ObservableProperty] private double _integratedSpring;
    [ObservableProperty] private bool _hasIntegratedSpring;
    [ObservableProperty] private double _staticDampening;
    [ObservableProperty] private bool _hasStaticDampening;
    [ObservableProperty] private double _dynamicDampening;
    [ObservableProperty] private bool _hasDynamicDampening;
    [ObservableProperty] private double _softStopRange;
    [ObservableProperty] private bool _hasSoftStopRange;
    [ObservableProperty] private double _softStopStrength;
    [ObservableProperty] private bool _hasSoftStopStrength;
    [ObservableProperty] private double _softStopDampening;
    [ObservableProperty] private bool _hasSoftStopDampening;
    [ObservableProperty] private double _dxSpring;
    [ObservableProperty] private bool _hasDxSpring;
    [ObservableProperty] private double _dxConstant;
    [ObservableProperty] private bool _hasDxConstant;
    [ObservableProperty] private double _dxPeriodic;
    [ObservableProperty] private bool _hasDxPeriodic;
    [ObservableProperty] private bool _invertConstantOn;

    // E8.6 editability (range-admitted Immediate fields, plus the Light
    // CalibrationSpeed-style attempt where applicable) and PRO-lock display.
    [ObservableProperty] private bool _motionRangeEditable;
    [ObservableProperty] private bool _motionRangeProLocked;
    [ObservableProperty] private double _motionRangeMaximum = 1080;
    [ObservableProperty] private bool _totalEffectEditable;
    [ObservableProperty] private bool _totalEffectProLocked;
    [ObservableProperty] private bool _integratedSpringEditable;
    [ObservableProperty] private bool _integratedSpringProLocked;
    [ObservableProperty] private bool _staticDampeningEditable;
    [ObservableProperty] private bool _staticDampeningProLocked;
    [ObservableProperty] private bool _dynamicDampeningEditable;
    [ObservableProperty] private bool _dynamicDampeningProLocked;
    [ObservableProperty] private bool _softStopRangeEditable;
    [ObservableProperty] private bool _softStopRangeProLocked;
    [ObservableProperty] private bool _softStopStrengthEditable;
    [ObservableProperty] private bool _softStopStrengthProLocked;
    [ObservableProperty] private bool _softStopDampeningEditable;
    [ObservableProperty] private bool _softStopDampeningProLocked;
    [ObservableProperty] private bool _dxSpringEditable;
    [ObservableProperty] private bool _dxSpringProLocked;
    [ObservableProperty] private bool _dxConstantEditable;
    [ObservableProperty] private bool _dxConstantProLocked;
    [ObservableProperty] private bool _dxPeriodicEditable;
    [ObservableProperty] private bool _dxPeriodicProLocked;
    [ObservableProperty] private bool _invertConstantEditable;
    [ObservableProperty] private bool _invertConstantProLocked;

    private bool _editorsLocked;
    private SettingsSnapshot? _lastSnapshot;

    /// <summary>E8.6: while an app deferred operation is pending, immediate
    /// editors lock (their edits would ride along in the deferred Save).</summary>
    public void SetEditorsLocked(bool locked)
    {
        if (_editorsLocked == locked)
        {
            return;
        }
        _editorsLocked = locked;
        if (_lastSnapshot is not null)
        {
            Apply(_lastSnapshot);
        }
    }

    private static readonly FirmwareCompatibility Compatibility = new();

    /// <summary>E8.6 access classification for one slider field on this snapshot:
    /// editable only with a range admission (or the scoped Light attempt);
    /// PRO-locked when PRO-confirmed but unproven on Light.</summary>
    internal static (bool Editable, bool ProLocked) AccessFor(SettingsSnapshot? s, FieldId f)
    {
        if (s is null)
        {
            return (false, false);
        }
        FieldApplyMode mode = Compatibility.GetApplyMode(f, s.Firmware, s.IsRegistered);
        bool editable = mode == FieldApplyMode.UnprovenAttempt
            || (mode == FieldApplyMode.Immediate && Compatibility.HasRangeAdmission(f, s.Firmware, s.IsRegistered));
        bool proLocked = !s.IsRegistered && mode == FieldApplyMode.Unknown
            && Compatibility.GetApplyMode(f, s.Firmware, isRegistered: true) == FieldApplyMode.Immediate;
        return (editable, proLocked);
    }

    public string MotionRangeText => HasMotionRange ? $"{(long)MotionRange}°" : "—";
    public string TotalEffectText => HasTotalEffect ? $"{(long)TotalEffect}%" : "—";
    public string IntegratedSpringText => HasIntegratedSpring ? $"{(long)IntegratedSpring}%" : "—";
    public string StaticDampeningText => HasStaticDampening ? $"{(long)StaticDampening}%" : "—";
    public string DynamicDampeningText => HasDynamicDampening ? $"{(long)DynamicDampening}%" : "—";
    public string SoftStopRangeText => HasSoftStopRange ? $"{(long)SoftStopRange}°" : "—";
    public string SoftStopStrengthText => HasSoftStopStrength ? $"{(long)SoftStopStrength}%" : "—";
    public string SoftStopDampeningText => HasSoftStopDampening ? $"{(long)SoftStopDampening}%" : "—";
    public string DxSpringText => HasDxSpring ? $"{(long)DxSpring}%" : "—";
    public string DxConstantText => HasDxConstant ? $"{(long)DxConstant}%" : "—";
    public string DxPeriodicText => HasDxPeriodic ? $"{(long)DxPeriodic}%" : "—";

    public void Apply(SettingsSnapshot? snapshot)
    {
        _lastSnapshot = snapshot;
        MotionRange = Get(snapshot, FieldId.MotionRange, out bool mr); HasMotionRange = mr;
        TotalEffect = Get(snapshot, FieldId.TotalEffectStrength, out bool te); HasTotalEffect = te;
        IntegratedSpring = Get(snapshot, FieldId.IntegratedSpringStrength, out bool isv); HasIntegratedSpring = isv;
        StaticDampening = Get(snapshot, FieldId.StaticDampeningStrength, out bool sd); HasStaticDampening = sd;
        DynamicDampening = Get(snapshot, FieldId.DynamicDampeningStrength, out bool dd); HasDynamicDampening = dd;
        SoftStopRange = Get(snapshot, FieldId.SoftStopRange, out bool ssr); HasSoftStopRange = ssr;
        SoftStopStrength = Get(snapshot, FieldId.SoftStopStrength, out bool sss); HasSoftStopStrength = sss;
        SoftStopDampening = Get(snapshot, FieldId.SoftStopDampeningStrength, out bool ssd); HasSoftStopDampening = ssd;
        DxSpring = Get(snapshot, FieldId.DirectXSpringStrength, out bool dxs); HasDxSpring = dxs;
        DxConstant = Get(snapshot, FieldId.DirectXConstantStrength, out bool dxc); HasDxConstant = dxc;
        DxPeriodic = Get(snapshot, FieldId.DirectXPeriodicStrength, out bool dxp); HasDxPeriodic = dxp;
        InvertConstantOn = snapshot?.GetValue(FieldId.DirectXConstantDirection) == 1;
        (MotionRangeEditable, MotionRangeProLocked) = AccessFor(snapshot, FieldId.MotionRange);
        // Manual-input maximum by license (E8.6 PRO ranges): Light 1080,
        // PRO 2700 (owner-approved shipped Setup, read back after Save).
        // The slider range stays 180-1080 on both licenses (UI Maximum);
        // values above the slider range show the thumb at the far right.
        MotionRangeMaximum = snapshot is not null && snapshot.IsRegistered ? 2700 : 1080;
        (TotalEffectEditable, TotalEffectProLocked) = AccessFor(snapshot, FieldId.TotalEffectStrength);
        (IntegratedSpringEditable, IntegratedSpringProLocked) = AccessFor(snapshot, FieldId.IntegratedSpringStrength);
        (StaticDampeningEditable, StaticDampeningProLocked) = AccessFor(snapshot, FieldId.StaticDampeningStrength);
        (DynamicDampeningEditable, DynamicDampeningProLocked) = AccessFor(snapshot, FieldId.DynamicDampeningStrength);
        (SoftStopRangeEditable, SoftStopRangeProLocked) = AccessFor(snapshot, FieldId.SoftStopRange);
        (SoftStopStrengthEditable, SoftStopStrengthProLocked) = AccessFor(snapshot, FieldId.SoftStopStrength);
        (SoftStopDampeningEditable, SoftStopDampeningProLocked) = AccessFor(snapshot, FieldId.SoftStopDampeningStrength);
        (DxSpringEditable, DxSpringProLocked) = AccessFor(snapshot, FieldId.DirectXSpringStrength);
        (DxConstantEditable, DxConstantProLocked) = AccessFor(snapshot, FieldId.DirectXConstantStrength);
        (DxPeriodicEditable, DxPeriodicProLocked) = AccessFor(snapshot, FieldId.DirectXPeriodicStrength);
        (InvertConstantEditable, InvertConstantProLocked) = AccessFor(snapshot, FieldId.DirectXConstantDirection);
        if (_editorsLocked)
        {
            MotionRangeEditable = TotalEffectEditable = IntegratedSpringEditable = StaticDampeningEditable
                = DynamicDampeningEditable = SoftStopRangeEditable = SoftStopStrengthEditable
                = SoftStopDampeningEditable = DxSpringEditable = DxConstantEditable = DxPeriodicEditable
                = InvertConstantEditable = false;
        }
        RefreshTexts();
    }

    public void RefreshTexts()
    {
        foreach (string n in new[] { nameof(MotionRangeText), nameof(TotalEffectText), nameof(IntegratedSpringText),
            nameof(StaticDampeningText), nameof(DynamicDampeningText), nameof(SoftStopRangeText), nameof(SoftStopStrengthText),
            nameof(SoftStopDampeningText), nameof(DxSpringText), nameof(DxConstantText), nameof(DxPeriodicText) })
        {
            OnPropertyChanged(n);
        }
    }

    internal static double Get(SettingsSnapshot? s, FieldId f, out bool has)
    {
        long? v = s?.GetValue(f);
        has = v is not null;
        return v ?? 0;
    }
}

public partial class EngineeringViewModel : ObservableObject
{
    [ObservableProperty] private double _powerLimit;
    [ObservableProperty] private bool _hasPowerLimit;
    [ObservableProperty] private double _brakingLimit;
    [ObservableProperty] private bool _hasBrakingLimit;
    [ObservableProperty] private double? _polePairs;
    [ObservableProperty] private bool _enableForcesOn;
    [ObservableProperty] private double? _encoderCpr;
    [ObservableProperty] private bool _invertJoystickOn;
    [ObservableProperty] private bool _invertForceOn;
    [ObservableProperty] private double _pGain;
    [ObservableProperty] private bool _hasPGain;
    [ObservableProperty] private double _iGain;
    [ObservableProperty] private bool _hasIGain;
    [ObservableProperty] private double _positionSmoothing;
    [ObservableProperty] private bool _hasPositionSmoothing;
    [ObservableProperty] private double _speedBufferSize;
    [ObservableProperty] private bool _hasSpeedBufferSize;
    [ObservableProperty] private bool _debugForcesOn;
    [ObservableProperty] private double _calibrationMagnitude;
    [ObservableProperty] private bool _hasCalibrationMagnitude;
    [ObservableProperty] private double _calibrationSpeed;
    [ObservableProperty] private bool _hasCalibrationSpeed;

    [ObservableProperty] private bool _powerLimitEditable;
    [ObservableProperty] private bool _powerLimitProLocked;
    [ObservableProperty] private bool _brakingLimitEditable;
    [ObservableProperty] private bool _brakingLimitProLocked;
    [ObservableProperty] private bool _pGainEditable;
    [ObservableProperty] private bool _pGainProLocked;
    [ObservableProperty] private bool _iGainEditable;
    [ObservableProperty] private bool _iGainProLocked;
    [ObservableProperty] private bool _positionSmoothingEditable;
    [ObservableProperty] private bool _positionSmoothingProLocked;
    [ObservableProperty] private bool _speedBufferSizeEditable;
    [ObservableProperty] private bool _speedBufferSizeProLocked;
    [ObservableProperty] private bool _polePairsEditable;
    [ObservableProperty] private bool _polePairsProLocked;
    [ObservableProperty] private bool _encoderCprEditable;
    [ObservableProperty] private bool _encoderCprProLocked;
    [ObservableProperty] private bool _calibrationMagnitudeEditable;
    [ObservableProperty] private bool _calibrationMagnitudeProLocked;
    [ObservableProperty] private bool _calibrationSpeedEditable;
    [ObservableProperty] private bool _calibrationSpeedProLocked;
    [ObservableProperty] private bool _enableForcesEditable;
    [ObservableProperty] private bool _invertJoystickEditable;
    [ObservableProperty] private bool _invertJoystickProLocked;
    [ObservableProperty] private bool _invertForceEditable;
    [ObservableProperty] private bool _invertForceProLocked;
    [ObservableProperty] private bool _debugForcesEditable;
    [ObservableProperty] private bool _debugForcesProLocked;

    private bool _editorsLocked;
    private SettingsSnapshot? _lastSnapshot;

    public void SetEditorsLocked(bool locked)
    {
        if (_editorsLocked == locked)
        {
            return;
        }
        _editorsLocked = locked;
        if (_lastSnapshot is not null)
        {
            Apply(_lastSnapshot);
        }
    }

    public string PowerLimitText => HasPowerLimit ? $"{(long)PowerLimit}%" : "—";
    public string BrakingLimitText => HasBrakingLimit ? $"{(long)BrakingLimit}%" : "—";
    public string PGainText => HasPGain ? $"{(long)PGain}" : "—";
    public string IGainText => HasIGain ? $"{(long)IGain}" : "—";
    public string PositionSmoothingText => HasPositionSmoothing ? $"{(long)PositionSmoothing}%" : "—";
    public string SpeedBufferSizeText => HasSpeedBufferSize ? $"{(long)SpeedBufferSize}" : "—";
    public string CalibrationMagnitudeText => HasCalibrationMagnitude ? $"{(long)CalibrationMagnitude}%" : "—";
    public string CalibrationSpeedText => HasCalibrationSpeed ? $"{(long)CalibrationSpeed}%" : "—";
    public string PolePairsText => PolePairs is { } pp ? $"{(long)pp}" : "—";
    public string EncoderCprText => EncoderCpr is { } ec ? $"{(long)ec}" : "—";

    public void Apply(SettingsSnapshot? snapshot)
    {
        _lastSnapshot = snapshot;
        PowerLimit = EffectsViewModel.Get(snapshot, FieldId.PowerLimit, out bool pl); HasPowerLimit = pl;
        BrakingLimit = EffectsViewModel.Get(snapshot, FieldId.BrakingLimit, out bool bl); HasBrakingLimit = bl;
        PolePairs = snapshot?.GetValue(FieldId.PolePairs) is { } ppv ? ppv : null;
        EnableForcesOn = snapshot?.GetValue(FieldId.ForceEnabled) == 1;
        EncoderCpr = snapshot?.GetValue(FieldId.EncoderCPR) is { } ecv ? ecv : null;
        InvertJoystickOn = snapshot?.GetValue(FieldId.EncoderDirection) == 1;
        InvertForceOn = snapshot?.GetValue(FieldId.ForceDirection) == 1;
        PGain = EffectsViewModel.Get(snapshot, FieldId.PGain, out bool pg); HasPGain = pg;
        IGain = EffectsViewModel.Get(snapshot, FieldId.IGain, out bool ig); HasIGain = ig;
        PositionSmoothing = EffectsViewModel.Get(snapshot, FieldId.PositionSmoothing, out bool ps); HasPositionSmoothing = ps;
        SpeedBufferSize = EffectsViewModel.Get(snapshot, FieldId.SpeedBufferSize, out bool sb); HasSpeedBufferSize = sb;
        DebugForcesOn = snapshot?.GetValue(FieldId.DebugTorque) == 1;
        CalibrationMagnitude = EffectsViewModel.Get(snapshot, FieldId.CalibrationMagnitude, out bool cm); HasCalibrationMagnitude = cm;
        CalibrationSpeed = EffectsViewModel.Get(snapshot, FieldId.CalibrationSpeed, out bool cs); HasCalibrationSpeed = cs;
        (PowerLimitEditable, PowerLimitProLocked) = EffectsViewModel.AccessFor(snapshot, FieldId.PowerLimit);
        (BrakingLimitEditable, BrakingLimitProLocked) = EffectsViewModel.AccessFor(snapshot, FieldId.BrakingLimit);
        (PGainEditable, PGainProLocked) = EffectsViewModel.AccessFor(snapshot, FieldId.PGain);
        (IGainEditable, IGainProLocked) = EffectsViewModel.AccessFor(snapshot, FieldId.IGain);
        (PositionSmoothingEditable, PositionSmoothingProLocked) = EffectsViewModel.AccessFor(snapshot, FieldId.PositionSmoothing);
        (SpeedBufferSizeEditable, SpeedBufferSizeProLocked) = EffectsViewModel.AccessFor(snapshot, FieldId.SpeedBufferSize);
        (PolePairsEditable, PolePairsProLocked) = EffectsViewModel.AccessFor(snapshot, FieldId.PolePairs);
        (EncoderCprEditable, EncoderCprProLocked) = EffectsViewModel.AccessFor(snapshot, FieldId.EncoderCPR);
        (CalibrationMagnitudeEditable, CalibrationMagnitudeProLocked) = EffectsViewModel.AccessFor(snapshot, FieldId.CalibrationMagnitude);
        (CalibrationSpeedEditable, CalibrationSpeedProLocked) = EffectsViewModel.AccessFor(snapshot, FieldId.CalibrationSpeed);
        // ForceEnabled uses the deferred path (AfterSaveReboot): editable whenever
        // a snapshot is present; the session guards pending-operation conflicts.
        EnableForcesEditable = snapshot is not null;
        (InvertJoystickEditable, InvertJoystickProLocked) = EffectsViewModel.AccessFor(snapshot, FieldId.EncoderDirection);
        (InvertForceEditable, InvertForceProLocked) = EffectsViewModel.AccessFor(snapshot, FieldId.ForceDirection);
        (DebugForcesEditable, DebugForcesProLocked) = EffectsViewModel.AccessFor(snapshot, FieldId.DebugTorque);
        if (_editorsLocked)
        {
            PowerLimitEditable = BrakingLimitEditable = PGainEditable = IGainEditable
                = PositionSmoothingEditable = SpeedBufferSizeEditable = CalibrationMagnitudeEditable = CalibrationSpeedEditable
                = PolePairsEditable = EncoderCprEditable
                = InvertJoystickEditable = InvertForceEditable = DebugForcesEditable = false;
        }
        RefreshTexts();
    }

    public void RefreshTexts()
    {
        foreach (string n in new[] { nameof(PowerLimitText), nameof(BrakingLimitText), nameof(PGainText), nameof(IGainText),
            nameof(PositionSmoothingText), nameof(SpeedBufferSizeText), nameof(CalibrationMagnitudeText), nameof(CalibrationSpeedText),
            nameof(PolePairsText), nameof(EncoderCprText) })
        {
            OnPropertyChanged(n);
        }
    }
}

public partial class AxisViewModel : ObservableObject
{
    /// <summary>Snapshot index of this axis (0=Rx, 1=Ry, 2=Rz in struct order).</summary>
    public int Index { get; internal set; }

    [ObservableProperty] private bool _isEditable;
    [ObservableProperty] private double _lowerDeadZone;
    [ObservableProperty] private double _upperDeadZone;
    [ObservableProperty] private double _smoothing;
    [ObservableProperty] private double _buttonLow;
    [ObservableProperty] private double _buttonHigh;
    [ObservableProperty] private bool _invertOn;
    [ObservableProperty] private bool _hasValues;

    public string LowerText => HasValues ? $"{(long)LowerDeadZone}" : "—";
    public string UpperText => HasValues ? $"{(long)UpperDeadZone}" : "—";
    public string SmoothingText => HasValues ? $"{(long)Smoothing}" : "—";
    public string ButtonLowText => HasValues ? $"{(long)ButtonLow}" : "—";
    public string ButtonHighText => HasValues ? $"{(long)ButtonHigh}" : "—";

    partial void OnHasValuesChanged(bool value) => RefreshTexts();
    partial void OnLowerDeadZoneChanged(double value) => OnPropertyChanged(nameof(LowerText));
    partial void OnUpperDeadZoneChanged(double value) => OnPropertyChanged(nameof(UpperText));
    partial void OnSmoothingChanged(double value) => OnPropertyChanged(nameof(SmoothingText));
    partial void OnButtonLowChanged(double value) => OnPropertyChanged(nameof(ButtonLowText));
    partial void OnButtonHighChanged(double value) => OnPropertyChanged(nameof(ButtonHighText));

    public void RefreshTexts()
    {
        OnPropertyChanged(nameof(LowerText));
        OnPropertyChanged(nameof(UpperText));
        OnPropertyChanged(nameof(SmoothingText));
        OnPropertyChanged(nameof(ButtonLowText));
        OnPropertyChanged(nameof(ButtonHighText));
    }
}

public partial class PeripheryViewModel : ObservableObject
{
    public PeripheryViewModel()
    {
        Axes[0].Index = 0;
        Axes[1].Index = 1;
        Axes[2].Index = 2;
        Apply(null);
    }

    /// <summary>Raised when a row combo selection changes (PinMode deferred / ButtonMode immediate).</summary>
    public event Action<FieldId, int, long>? RowEditRequested;

    private bool _editorsLocked;

    public void SetEditorsLocked(bool locked)
    {
        if (_editorsLocked == locked)
        {
            return;
        }
        _editorsLocked = locked;
        if (_snapshot is not null)
        {
            Apply(_snapshot);
        }
    }

    public ObservableCollection<PeripheryRowVm> PinsLeft { get; } = [];
    public ObservableCollection<PeripheryRowVm> PinsRight { get; } = [];
    public ObservableCollection<PeripheryRowVm> Encoders { get; } = [];
    public ObservableCollection<PeripheryRowVm> Buttons1 { get; } = [];
    public ObservableCollection<PeripheryRowVm> Buttons2 { get; } = [];
    public ObservableCollection<PeripheryRowVm> Buttons3 { get; } = [];
    public ObservableCollection<PeripheryRowVm> Buttons4 { get; } = [];
    public AxisViewModel[] Axes { get; } = [new(), new(), new()];

    [ObservableProperty] private string _extensionModeText = "—";
    [ObservableProperty] private string _spiModeText = "—";
    [ObservableProperty] private string _spiLatchModeText = "—";
    [ObservableProperty] private string _spiLatchDelayText = "—";
    [ObservableProperty] private string _spiClkPulseLengthText = "—";
    [ObservableProperty] private double? _spiLatchDelayInput;
    [ObservableProperty] private double? _spiClkPulseLengthInput;
    [ObservableProperty] private int _extensionModeIndex;
    [ObservableProperty] private int _spiModeIndex;
    [ObservableProperty] private int _spiLatchModeIndex;
    [ObservableProperty] private bool _spiEditable;
    public IReadOnlyList<string> ExtensionModeOptions { get; } = ["Disabled", "Custom"];
    public IReadOnlyList<string> SpiModeOptions { get; } = ["Mode 0", "Mode 1", "Mode 2", "Mode 3"];
    public IReadOnlyList<string> SpiLatchModeOptions { get; } = ["Latch UP", "Latch DOWN"];
    [ObservableProperty] private string _selectedTab = "gpio";
    [ObservableProperty] private bool _isLight;
    [ObservableProperty] private bool _resetCenterZ0On;
    [ObservableProperty] private bool _resetCenterZ0Editable;

    // E8.6-PRO-Periphery availability from the Confirmed (device-applied)
    // snapshot: GPIO Buttons need a Generic-button pin, Analog Axes need an
    // Analog pin, Shift Register groups need ExtensionMode=Custom (RAM value).
    [ObservableProperty] private bool _buttonsTabAvailable;
    [ObservableProperty] private bool _analogTabAvailable;
    [ObservableProperty] private bool _gpioButtonsActive;
    [ObservableProperty] private bool _shiftRegisterActive;
    private SettingsSnapshot? _confirmedSnapshot;

    /// <summary>Tabs are shown for PRO or while disconnected/unknown (E8.6 Light hides them).</summary>
    public bool IsProOrDisconnected => _snapshot is null || _snapshot.IsRegistered;

    public bool IsPeripheryAvailable => PeripheryAvailability.IsAvailable(_snapshot);
    private SettingsSnapshot? _snapshot;

    [RelayCommand]
    private void SelectTab(string? key)
    {
        if (!string.IsNullOrEmpty(key))
        {
            SelectedTab = key;
        }
    }

    /// <summary>GPIO mode lists per shipped Setup matrix (owner-confirmed
    /// 2026-12-12): common modes for all ten pins, Generic button on Pin 1–8,
    /// Analog on Pin 1–3 only, Braking PWM on Pin 8 only (displayed; writing
    /// it stays blocked in Core pending the owner's unlock decision).</summary>
    private static long[] PinOptionsFor(int index) => index switch
    {
        <= 2 => [0, 1, 2, 3, 4, 5, 6, 7, 9, 10],
        <= 6 => [0, 1, 3, 4, 5, 6, 7, 9, 10],
        7 => [0, 1, 3, 4, 5, 6, 7, 8, 9, 10],
        _ => [0, 3, 4, 5, 6, 7, 9, 10],
    };

    public void Apply(SettingsSnapshot? snapshot, SettingsSnapshot? confirmedSnapshot = null)
    {
        _snapshot = snapshot;
        if (snapshot is null)
        {
            // Disconnect: a stale confirmed snapshot must never drive availability
            // for the next connection (values themselves clear to dashes below).
            _confirmedSnapshot = null;
        }
        else if (confirmedSnapshot is not null)
        {
            _confirmedSnapshot = confirmedSnapshot;
        }
        OnPropertyChanged(nameof(IsPeripheryAvailable));
        OnPropertyChanged(nameof(IsProOrDisconnected));
        IsLight = snapshot is not null && !snapshot.IsRegistered;
        ResetCenterZ0On = snapshot?.GetValue(FieldId.PinMode, 8) == 7;
        // The Z0 tab is the Light periphery surface: selectable/editable only on
        // Light. A Light→PRO transition in one process must not leave it selected.
        ResetCenterZ0Editable = snapshot is not null && !snapshot.IsRegistered;
        if (IsLight)
        {
            SelectedTab = "z0";
        }
        else if (snapshot is { IsRegistered: true } && SelectedTab == "z0")
        {
            SelectedTab = "gpio";
        }

        bool proEditable = snapshot is not null && snapshot.IsRegistered && !_editorsLocked;

        // Availability from the Confirmed (device-applied) snapshot only:
        // deferred staging (Desired) must not flip sections before Save.
        SettingsSnapshot? avail = _confirmedSnapshot ?? snapshot;
        bool hasGeneric = Enumerable.Range(0, 8).Any(i => avail?.GetValue(FieldId.PinMode, i) == 1);
        bool hasAnalog = Enumerable.Range(0, 10).Any(i => avail?.GetValue(FieldId.PinMode, i) == 2);
        bool spiCustom = avail?.GetValue(FieldId.ExtensionMode) == 1;
        ButtonsTabAvailable = hasGeneric || spiCustom;
        AnalogTabAvailable = hasAnalog;
        GpioButtonsActive = hasGeneric;
        ShiftRegisterActive = spiCustom;
        bool gpioButtonsEditable = proEditable && hasGeneric;
        bool shiftRegisterEditable = proEditable && spiCustom;
        bool axesEditable = proEditable && hasAnalog;

        Fill(PinsLeft, snapshot, FieldId.PinMode, 0, 4, i => $"Pin {i + 1}", PeripheryModeTexts.PinMode,
            PinOptionsFor, proEditable);
        Fill(PinsRight, snapshot, FieldId.PinMode, 4, 8, i => $"Pin {i + 1}", PeripheryModeTexts.PinMode,
            PinOptionsFor, proEditable);
        Fill(Encoders, snapshot, FieldId.PinMode, 8, 10, i => i == 8 ? "Z0" : "Z1", PeripheryModeTexts.PinMode,
            PinOptionsFor, proEditable);
        Fill(Buttons1, snapshot, FieldId.ButtonMode, 0, 8, i => $"Button {i + 1}", PeripheryModeTexts.ButtonMode,
            _ => [0, 1, 2], gpioButtonsEditable);
        Fill(Buttons2, snapshot, FieldId.ButtonMode, 8, 16, i => $"Button {i + 1}", PeripheryModeTexts.ButtonMode,
            _ => [0, 1, 2], shiftRegisterEditable);
        Fill(Buttons3, snapshot, FieldId.ButtonMode, 16, 24, i => $"Button {i + 1}", PeripheryModeTexts.ButtonMode,
            _ => [0, 1, 2], shiftRegisterEditable);
        Fill(Buttons4, snapshot, FieldId.ButtonMode, 24, 32, i => $"Button {i + 1}", PeripheryModeTexts.ButtonMode,
            _ => [0, 1, 2], shiftRegisterEditable);

        ExtensionModeText = Text(snapshot, FieldId.ExtensionMode, PeripheryModeTexts.ExtensionMode);
        SpiModeText = Text(snapshot, FieldId.SpiMode, PeripheryModeTexts.SpiMode);
        SpiLatchModeText = Text(snapshot, FieldId.SpiLatchMode, PeripheryModeTexts.SpiLatchMode);
        SpiLatchDelayText = Raw(snapshot, FieldId.SpiLatchDelay);
        SpiClkPulseLengthText = Raw(snapshot, FieldId.SpiClkPulseLength);
        ExtensionModeIndex = snapshot?.GetValue(FieldId.ExtensionMode) is { } em ? (int)em : -1;
        SpiModeIndex = snapshot?.GetValue(FieldId.SpiMode) is { } sm ? (int)sm : -1;
        SpiLatchModeIndex = snapshot?.GetValue(FieldId.SpiLatchMode) is { } lm ? (int)lm : -1;
        SpiLatchDelayInput = snapshot?.GetValue(FieldId.SpiLatchDelay) is { } delay ? delay : null;
        SpiClkPulseLengthInput = snapshot?.GetValue(FieldId.SpiClkPulseLength) is { } clk ? clk : null;
        SpiEditable = proEditable;

        for (int a = 0; a < 3; a++)
        {
            AxisViewModel axis = Axes[a];
            axis.LowerDeadZone = Val(snapshot, FieldId.AdcMinDeadZone, a);
            axis.UpperDeadZone = Val(snapshot, FieldId.AdcMaxDeadZone, a);
            axis.Smoothing = Val(snapshot, FieldId.AdcSmoothing, a);
            axis.ButtonLow = Val(snapshot, FieldId.AdcToButtonLow, a);
            axis.ButtonHigh = Val(snapshot, FieldId.AdcToButtonHigh, a);
            axis.InvertOn = snapshot?.GetValue(FieldId.AdcInvert, a) == 1;
            axis.HasValues = snapshot?.GetValue(FieldId.AdcMinDeadZone, a) is not null;
            axis.IsEditable = axesEditable;
        }
    }

    private static double Val(SettingsSnapshot? s, FieldId f, int index) => s?.GetValue(f, index) ?? 0;

    private static string Raw(SettingsSnapshot? s, FieldId f) => s?.GetValue(f)?.ToString() ?? "—";

    private static string Text(SettingsSnapshot? s, FieldId f, Func<long, string> map)
        => s?.GetValue(f) is { } v ? map(v) : "—";

    private void Fill(ObservableCollection<PeripheryRowVm> target, SettingsSnapshot? snapshot,
        FieldId field, int from, int to, Func<int, string> label, Func<long, string> map,
        Func<int, long[]> allowedForIndex, bool editable)
    {
        target.Clear();
        for (int i = from; i < to; i++)
        {
            long? current = snapshot?.GetValue(field, i);
            string valueText = current is { } v ? map(v) : "—";
            var values = new List<long>(allowedForIndex(i));
            var options = values.Select(map).ToList();
            int selected = -1;
            if (current is null)
            {
                // Disconnected/no value: dash sentinel keeps the combo showing "—".
                values.Insert(0, long.MinValue);
                options.Insert(0, "—");
                selected = 0;
            }
            else if (current is { } cur)
            {
                selected = values.IndexOf(cur);
                if (selected < 0)
                {
                    // Nonstandard current value (e.g. legacy Analog on Z1): keep it
                    // selectable/displayed as the sole extra option so Apply never
                    // silently rewrites it to a listed mode.
                    values.Insert(0, cur);
                    options.Insert(0, valueText);
                    selected = 0;
                }
            }
            var row = new PeripheryRowVm(label(i), valueText, i, field, options, values, editable)
            {
                SelectedIndex = selected,
            };
            row.ChangedCallback = r => RowEditRequested?.Invoke(r.Field, r.Index, r.OptionValues[r.SelectedIndex]);
            target.Add(row);
        }
    }
}
