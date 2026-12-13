using FFBeast.Core.Diagnostics;

namespace FFBeast.HidSharpTransport;

/// <summary>
/// Adapter tuning. Values are validated on construction: every timeout must be
/// positive, because a zero/negative value would poison a healthy channel or make
/// a hung read undetectable.
/// </summary>
public sealed record HidSharpTransportOptions
{
    /// <summary>Watchdog bound for a whole feature operation including gate wait (ms). HidSharp timeout applicability to GetFeature is not assumed; this is our own bound.</summary>
    public int FeatureTimeoutMs { get; init; } = 2000;

    /// <summary>
    /// Stream ReadTimeout handed to HidSharp (ms); also bounds each telemetry read.
    /// HidSharp returning 0 from Read and HidSharp throwing <see cref="TimeoutException"/>
    /// are both treated as timeout/no-data following the documented ReadTimeout contract;
    /// the exact Windows semantics are NOT source-verified and must be confirmed on E5.
    /// Other exceptions and the <c>Closed</c> event are disconnect (H-05).
    /// </summary>
    public int TelemetryReadTimeoutMs { get; init; } = 250;

    /// <summary>Optional E5.1 diagnostic sink (bounded, in-memory only). Null disables diagnostics.</summary>
    public IProbeDiagnosticSink? DiagnosticSink { get; init; }

    internal void Validate()
    {
        if (FeatureTimeoutMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(FeatureTimeoutMs), FeatureTimeoutMs, "FeatureTimeoutMs must be positive.");
        if (TelemetryReadTimeoutMs <= 0 || TelemetryReadTimeoutMs == Timeout.Infinite)
            throw new ArgumentOutOfRangeException(nameof(TelemetryReadTimeoutMs), TelemetryReadTimeoutMs, "TelemetryReadTimeoutMs must be a positive finite value.");
    }
}
