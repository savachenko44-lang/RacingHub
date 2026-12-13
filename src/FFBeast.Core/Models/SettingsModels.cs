namespace FFBeast.Core.Models;

public sealed record EffectSettings
{
    public required int MotionRange { get; init; }
    public required int StaticDampeningStrength { get; init; }
    public required int SoftStopDampeningStrength { get; init; }
    public required int TotalEffectStrength { get; init; }
    public required int IntegratedSpringStrength { get; init; }
    public required int SoftStopRange { get; init; }
    public required int SoftStopStrength { get; init; }
    public required sbyte DirectXConstantDirection { get; init; }
    public required int DirectXSpringStrength { get; init; }
    public required int DirectXConstantStrength { get; init; }
    public required int DirectXPeriodicStrength { get; init; }

    /// <summary>
    /// Null when the firmware tuple is not confirmed to carry this field.
    /// Padding bytes must never be surfaced here as a guessed value.
    /// </summary>
    public required int? DynamicDampeningStrength { get; init; }
    public required RawPayload64 Raw { get; init; }
}

public sealed record HardwareSettings
{
    public required int EncoderCPR { get; init; }
    public required int IntegralGain { get; init; }
    public required int ProportionalGain { get; init; }
    public required int ForceEnabled { get; init; }
    public required int DebugTorque { get; init; }
    public required int AmplifierGain { get; init; }
    public required int CalibrationMagnitude { get; init; }
    public required int CalibrationSpeed { get; init; }
    public required int PowerLimit { get; init; }
    public required int BrakingLimit { get; init; }
    public required int PositionSmoothing { get; init; }
    public required int SpeedBufferSize { get; init; }
    public required sbyte EncoderDirection { get; init; }
    public required sbyte ForceDirection { get; init; }
    public required int PolePairs { get; init; }
    public required RawPayload64 Raw { get; init; }
}
