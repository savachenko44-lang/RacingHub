using System.Globalization;

namespace FFBeast.Core.Diagnostics;

/// <summary>
/// Parsing and validation of the probe command line (M-03). Kept in Core so it is unit-testable
/// without HID: invalid arguments (NaN, Infinity, zero, negative, overflow-sized, unknown option,
/// or a feature bound that does not exceed the adapter watchdog) must fail with a controlled
/// message before any device is enumerated or opened.
/// </summary>
public static class ProbeCommandLine
{
    /// <summary>
    /// Parses <paramref name="args"/>. <paramref name="adapterWatchdog"/> is the transport's own
    /// feature watchdog; the outer probe bound must be strictly larger so the adapter poisons a
    /// stuck channel before the probe abandons its wait.
    /// </summary>
    public static bool TryParse(
        IReadOnlyList<string> args,
        TimeSpan adapterWatchdog,
        out ProbeOptions options,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);

        options = new ProbeOptions();
        error = null;

        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--telemetry-seconds":
                    if (!TryReadSeconds(args, ref i, nameof(ProbeOptions.TelemetryWindow), out double telemetrySeconds, out error))
                        return false;
                    options = options with { TelemetryWindow = FromSeconds(telemetrySeconds) };
                    break;
                case "--close-timeout-seconds":
                    if (!TryReadSeconds(args, ref i, nameof(ProbeOptions.PhysicalCloseTimeout), out double closeSeconds, out error))
                        return false;
                    options = options with { PhysicalCloseTimeout = FromSeconds(closeSeconds) };
                    break;
                case "--feature-timeout-seconds":
                    if (!TryReadSeconds(args, ref i, nameof(ProbeOptions.FeatureTimeout), out double featureSeconds, out error))
                        return false;
                    options = options with { FeatureTimeout = FromSeconds(featureSeconds) };
                    break;
                case "--diag-log":
                    if (i + 1 >= args.Count)
                    {
                        error = "Missing value after --diag-log.";
                        return false;
                    }
                    i++;
                    if (string.IsNullOrWhiteSpace(args[i]))
                    {
                        error = "Invalid path for --diag-log.";
                        return false;
                    }
                    options = options with { DiagnosticLogPath = args[i] };
                    break;
                default:
                    error = $"Unknown argument: {args[i]}";
                    return false;
            }
        }

        try
        {
            options.Validate();
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }

        if (adapterWatchdog > TimeSpan.Zero && options.FeatureTimeout <= adapterWatchdog)
        {
            error =
                $"--feature-timeout-seconds must exceed the adapter feature watchdog " +
                $"({adapterWatchdog.TotalSeconds:0.###} s); otherwise the probe could abandon a " +
                "healthy channel before the adapter's own poisoning logic runs.";
            return false;
        }

        return true;
    }

    private static bool TryReadSeconds(
        IReadOnlyList<string> args,
        ref int index,
        string optionName,
        out double seconds,
        out string? error)
    {
        seconds = 0;
        error = null;
        if (index + 1 >= args.Count)
        {
            error = $"Missing value after {args[index]}.";
            return false;
        }

        index++;
        if (!double.TryParse(args[index], NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)
            || !double.IsFinite(seconds)
            || seconds <= 0)
        {
            error = $"Invalid positive number of seconds for {optionName}: {args[index]}";
            return false;
        }

        if (seconds > ProbeOptions.MaxTimeout.TotalSeconds)
        {
            error =
                $"Value for {optionName} is too large ({args[index]}); the maximum is " +
                $"{ProbeOptions.MaxTimeout.TotalSeconds:0} s, because unbounded waits are forbidden.";
            return false;
        }

        return true;
    }

    private static TimeSpan FromSeconds(double seconds) => TimeSpan.FromSeconds(seconds);
}
