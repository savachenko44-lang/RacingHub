using FFBeast.Core.Models;
using FFBeast.Core.Protocol;

namespace FFBeast.Core.Diagnostics;

/// <summary>Final outcome of one read-only probe run.</summary>
public enum ProbeOutcome
{
    /// <summary>All feature groups read, healthy channel, telemetry observed, physical release confirmed.</summary>
    Completed,

    /// <summary>All feature groups read and release confirmed, but no telemetry arrived in the observation window.</summary>
    CompletedNoTelemetry,

    /// <summary>At least one feature group was not read (timeout, protocol fault, disconnect, poison).</summary>
    Incomplete,

    /// <summary>No strict FFBeast vendor interface was enumerated.</summary>
    NoDevice,

    /// <summary>More than one strict FFBeast vendor interface was enumerated; the probe refuses to choose silently.</summary>
    AmbiguousDevice,

    /// <summary>The enumeration itself failed (the transport threw).</summary>
    EnumerationFailed,

    /// <summary>The channel could not be opened (the transport threw).</summary>
    OpenFailed,

    /// <summary>A blocking step exceeded its own bound; nothing may be assumed about its late completion.</summary>
    TimedOut,

    /// <summary>Data was collected, but physical release was not confirmed within the bound.</summary>
    ReleaseUnconfirmed,

    /// <summary>The channel disconnected during the run; partial data may be present, but diagnostics did not complete.</summary>
    Disconnected,

    /// <summary>The channel became poisoned (watchdog or outer bound); no further I/O is allowed.</summary>
    Poisoned,

    /// <summary>The run was cancelled by the caller.</summary>
    Cancelled,
}

/// <summary>Per-stage status. <see cref="Skipped"/> is used only after the channel became unusable.</summary>
public enum ProbeStatus
{
    Ok,
    Skipped,
    Timeout,
    Disconnected,
    Poisoned,
    ProtocolFault,
    Failed,
}

/// <summary>
/// How far the open attempt got. This is deliberately separate from the release state:
/// a probe that never held a channel must not claim that a device claim is retained (M-04).
/// </summary>
public enum ProbeOpenState
{
    /// <summary>Enumeration ended before any open attempt (no device, ambiguous, enumeration failure).</summary>
    NotAttempted,

    /// <summary>
    /// An open was attempted, but the probe never obtained a usable channel: the attempt failed
    /// or was cancelled, or a channel that arrived after the bound was disposed by cleanup.
    /// A late-open cleanup that has completed no longer reports <see cref="PendingLateOpen"/>.
    /// </summary>
    NotOpened,

    /// <summary>
    /// The open bound expired and the bounded cleanup wait expired too: the attempt was still
    /// outstanding when the report was composed, so its outcome and release are unknown.
    /// </summary>
    PendingLateOpen,

    /// <summary>The runner obtained a channel and used it.</summary>
    Opened,
}

/// <summary>Physical-release verification state (M-04).</summary>
public enum ProbeReleaseState
{
    /// <summary>No channel existed, so there was nothing to release; no claim is asserted.</summary>
    NotApplicable,

    /// <summary>
    /// A late open was still outstanding when the report was composed (the cleanup wait itself
    /// expired); its release is unverified.
    /// </summary>
    Pending,

    /// <summary>Physical release was confirmed within the bound.</summary>
    Confirmed,

    /// <summary>Release was not confirmed within the bound; the claim may be retained (R2-05).</summary>
    NotConfirmed,

    /// <summary>Dispose or the physical close reported an error; the physical state is unknown.</summary>
    Failed,
}

/// <summary>
/// Device identity safe for diagnostics: the raw device path is never stored here.
/// <see cref="PathFingerprint"/> is the irreversible short SHA-256 prefix (8 hex chars, H-06),
/// the same convention as the license diagnostic fingerprints.
/// </summary>
public sealed record ProbeDeviceSummary(
    string PathFingerprint,
    int VendorId,
    int ProductId,
    int? UsagePage,
    int? Usage,
    int InputReportLength,
    int OutputReportLength,
    int FeatureReportLength);

/// <summary>One feature-group read. <see cref="ApiBufferLength"/> is a length, never a payload dump.</summary>
public sealed record ProbeFeatureRead(
    byte ReportId,
    string Group,
    ProbeStatus Status,
    int? ApiBufferLength,
    string? Detail);

/// <summary>
/// Telemetry observed during the measurement window. Torque is normalized percent
/// (raw / 100, PROTOCOL_SPEC §6); it is never converted to N·m.
/// <see cref="PositionDegrees"/> is null when MotionRange is unknown.
/// <see cref="SamplesPerSecond"/> is the rate of samples actually received by the application
/// inside the measurement window, not a claimed hardware rate; null when fewer than two samples
/// were observed in that window.
/// </summary>
public sealed record ProbeTelemetrySummary(
    int SampleCount,
    TimeSpan Window,
    double? SamplesPerSecond,
    short? PositionRaw,
    short? TorqueRaw,
    double? TorquePercent,
    double? PositionDegrees,
    IReadOnlyList<short> TorqueGraph);

/// <summary>
/// One live-monitor frame (text prototype of the E8 monitoring screen). Live frames use every
/// sample received since subscription; the final measurement is a separate, later window (M-01).
/// </summary>
public sealed record ProbeLiveState(
    bool Connected,
    FirmwareVersion? FirmwareVersion,
    bool? IsRegistered,
    short PositionRaw,
    short TorqueRaw,
    double TorquePercent,
    double? PositionDegrees,
    int SampleCount,
    double? SamplesPerSecond,
    IReadOnlyList<short> TorqueGraph);

/// <summary>
/// Full diagnostic report. It deliberately contains no raw device path and no raw
/// license words: only lengths, Report IDs, parsed values and masked fingerprints.
/// Unknown values stay null (never a guessed number).
/// </summary>
public sealed record ProbeReport(
    ProbeOutcome Outcome,
    ProbeDeviceSummary? Device,
    IReadOnlyList<ProbeDeviceSummary> Candidates,
    IReadOnlyList<ProbeFeatureRead> FeatureReads,
    LicenseInfo? License,
    HardwareSettings? Hardware,
    EffectSettings? Effect,
    GpioSettings? Gpio,
    AdcSettings? Adc,
    ProbeTelemetrySummary? Telemetry,
    bool Disconnected,
    string? DisconnectDetail,
    bool Poisoned,
    ProbeOpenState OpenState,
    ProbeReleaseState ReleaseState,
    IReadOnlyList<string> Notes)
{
    /// <summary>True only for the two "data collected, healthy channel, device released" outcomes.</summary>
    public bool IsSuccess => Outcome is ProbeOutcome.Completed or ProbeOutcome.CompletedNoTelemetry;

    /// <summary>Convenience view of <see cref="ReleaseState"/>; true only for a confirmed physical release.</summary>
    public bool PhysicalReleaseConfirmed => ReleaseState == ProbeReleaseState.Confirmed;

    /// <summary>Convenience view of <see cref="ReleaseState"/>; true only for a reported release error.</summary>
    public bool PhysicalReleaseFailed => ReleaseState == ProbeReleaseState.Failed;

    /// <summary>Convenience view of <see cref="OpenState"/>; true only when the runner obtained a channel.</summary>
    public bool ChannelOpened => OpenState == ProbeOpenState.Opened;

    /// <summary>
    /// True only when this run actually held a channel and its physical release is not confirmed.
    /// A probe that never opened a device must not assert a retained claim (M-04).
    /// </summary>
    public bool HoldsUnreleasedClaim => OpenState == ProbeOpenState.Opened
        && ReleaseState is ProbeReleaseState.NotConfirmed or ProbeReleaseState.Failed;
}
