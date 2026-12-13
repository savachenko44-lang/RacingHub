using FFBeast.Core.Protocol;

namespace FFBeast.Core.Models;

/// <summary>Documented telemetry fields only (version, registered, raw position/torque).</summary>
public sealed record DeviceState
{
    public required FirmwareVersion FirmwareVersion { get; init; }
    public required bool IsRegistered { get; init; }
    public required short PositionRaw { get; init; }
    public required short TorqueRaw { get; init; }
}

/// <summary>One full read snapshot. Construction is E2 (parsers); E1 defines the shape only.</summary>
public sealed record DeviceSnapshot
{
    public required FirmwareVersion FirmwareVersion { get; init; }
    public required LicenseInfo License { get; init; }
    public required EffectSettings Effect { get; init; }
    public required HardwareSettings Hardware { get; init; }
    public required GpioSettings Gpio { get; init; }
    public required AdcSettings Adc { get; init; }
}
