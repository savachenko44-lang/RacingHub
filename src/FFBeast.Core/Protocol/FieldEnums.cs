namespace FFBeast.Core.Protocol;

/// <summary>Documented setting field identifiers. 14, 40, 42 and values &gt;= 44 are undefined.</summary>
public enum FieldId : byte
{
    DirectXConstantDirection = 0,
    DirectXSpringStrength = 1,
    DirectXConstantStrength = 2,
    DirectXPeriodicStrength = 3,
    TotalEffectStrength = 4,
    MotionRange = 5,
    SoftStopStrength = 6,
    SoftStopRange = 7,
    StaticDampeningStrength = 8,
    SoftStopDampeningStrength = 9,
    DynamicDampeningStrength = 10,
    ForceEnabled = 11,
    DebugTorque = 12,
    AmplifierGain = 13,
    CalibrationMagnitude = 15,
    CalibrationSpeed = 16,
    PowerLimit = 17,
    BrakingLimit = 18,
    PositionSmoothing = 19,
    SpeedBufferSize = 20,
    EncoderDirection = 21,
    ForceDirection = 22,
    PolePairs = 23,
    EncoderCPR = 24,
    PGain = 25,
    IGain = 26,
    ExtensionMode = 27,
    PinMode = 28,
    ButtonMode = 29,
    SpiMode = 30,
    SpiLatchMode = 31,
    SpiLatchDelay = 32,
    SpiClkPulseLength = 33,
    AdcMinDeadZone = 34,
    AdcMaxDeadZone = 35,
    AdcToButtonLow = 36,
    AdcToButtonHigh = 37,
    AdcSmoothing = 38,
    AdcInvert = 39,
    ResetCenterOnZ0 = 41,
    IntegratedSpringStrength = 43,
}

public enum WireType
{
    UInt8,
    UInt16,
    Int8,
}

public enum StructGroup
{
    Effect,
    Hardware,
    Gpio,
    Adc,
    None,
}

public enum FieldDangerClass
{
    Ordinary,
    Dangerous,
    Engineering,
    EngineeringSpecial,
}

public enum LicenseRequirement
{
    UnknownDeny,
    ProCandidate,
    ProOnlyCandidate,
    DenyAlways,
}

public enum RangeSource
{
    Documented,
    DocumentedWithConflict,
    ReferenceUi,
    PolicyIntersection,
    Unknown,
}
