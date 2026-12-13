namespace FFBeast.Core.Diagnostics;

/// <summary>
/// Bounds for the read-only diagnostic probe (E4). Every value must be positive and no
/// larger than <see cref="MaxTimeout"/>: the probe may never start an unbounded HID wait,
/// physical release is only ever awaited with a finite bound (E3.7 M-3 contract), and an
/// arbitrary TimeSpan (including values beyond the runtime's wait limit or produced from
/// NaN/Infinity CLI input) must be rejected before any HID access happens (M-03).
///
/// <para>
/// <see cref="FeatureTimeout"/> is the probe's own outer hard bound around one
/// <c>GetFeatureReport</c> call. The adapter's watchdog (<c>HidSharpTransportOptions.FeatureTimeoutMs</c>,
/// default 2 s) is expected to fire first and to mark the channel poisoned; the outer bound
/// exists only so that a broken adapter cannot hang the probe. The console host additionally
/// rejects a <see cref="FeatureTimeout"/> that does not exceed that watchdog.
/// </para>
/// </summary>
public sealed record ProbeOptions
{
    /// <summary>Upper bound accepted for any probe timeout (10 minutes).</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Bound for the blocking device enumeration (run off the caller thread).</summary>
    public TimeSpan EnumerateTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Bound for opening the channel (blocking HidSharp open is run off the caller thread).</summary>
    public TimeSpan OpenTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Outer hard bound for one blocking feature read; must exceed the adapter watchdog.</summary>
    public TimeSpan FeatureTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Measurement window for telemetry, measured from the end of the feature snapshot (M-01).</summary>
    public TimeSpan TelemetryWindow { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>If no telemetry sample arrives within this time, observation ends with an explicit "no telemetry" note.</summary>
    public TimeSpan TelemetrySilenceTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Bound for the physical release wait after logical close (never an unbounded await).</summary>
    public TimeSpan PhysicalCloseTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Optional E5.1 diagnostic sink (bounded, in-memory). Null disables diagnostics.</summary>
    public IProbeDiagnosticSink? DiagnosticSink { get; init; }

    /// <summary>Optional diagnostic log path for the console host (--diag-log). Null disables file export.</summary>
    public string? DiagnosticLogPath { get; init; }

    internal void Validate()
    {
        ValidatePositive(nameof(EnumerateTimeout), EnumerateTimeout);
        ValidatePositive(nameof(OpenTimeout), OpenTimeout);
        ValidatePositive(nameof(FeatureTimeout), FeatureTimeout);
        ValidatePositive(nameof(TelemetryWindow), TelemetryWindow);
        ValidatePositive(nameof(TelemetrySilenceTimeout), TelemetrySilenceTimeout);
        ValidatePositive(nameof(PhysicalCloseTimeout), PhysicalCloseTimeout);
        if (DiagnosticLogPath is not null && string.IsNullOrWhiteSpace(DiagnosticLogPath))
            throw new ArgumentException("DiagnosticLogPath must be non-empty when set.", nameof(DiagnosticLogPath));
    }

    private static void ValidatePositive(string name, TimeSpan value)
    {
        if (value <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be positive.");
        if (value > MaxTimeout)
            throw new ArgumentOutOfRangeException(
                name,
                value,
                $"{name} must not exceed {MaxTimeout.TotalSeconds:0} s; unbounded or overflow-sized waits are forbidden.");
    }
}

