using System.Globalization;
using System.Text;
using FFBeast.Core.Models;

namespace FFBeast.Core.Diagnostics;

/// <summary>
/// Text rendering of the E4 diagnostic report and of one live-monitor frame
/// (a text prototype of the E8 monitoring screen, validated on fake devices).
///
/// <para>
/// Privacy contract (H-06): only lengths, Report IDs, parsed values and masked
/// fingerprints are rendered. Raw device paths, raw SerialKey/DeviceId words and
/// license-group hex dumps are never printed, and torque is shown only as raw
/// counts and normalized percent - a torque unit is not defined by the protocol.
/// </para>
///
/// <para>
/// Honesty contract (M-04): the report never asserts a retained claim for a run that
/// never held a channel, distinguishes "open still pending" from "not opened", and
/// separates confirmed release, unconfirmed release and a release error. A late open whose
/// cleanup completed no longer prints as pending: it prints as not opened plus the verified
/// release state (E4.2).
/// </para>
/// </summary>
public static class ProbeTextReport
{
    private const string SparklineChars = " .:-=+*#%@";
    private const string RunSeparator = "----------------------------------------";

    /// <summary>Full diagnostic report. Every unknown value is printed as "unknown", never invented.</summary>
    public static string Format(ProbeReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var sb = new StringBuilder();

        sb.AppendLine("FFBeast Probe - read-only diagnostic report");
        sb.AppendLine("No write, save, reboot, activation or motor-control command exists in this tool.");
        sb.AppendLine(RunSeparator);
        sb.Append("Outcome: ").AppendLine(OutcomeText(report.Outcome));
        sb.Append("Release: ").Append(ReleaseText(report))
          .Append(" | disconnect: ").Append(report.Disconnected ? "yes" : "no")
          .Append(" | poisoned: ").Append(report.Poisoned ? "yes" : "no")
          .AppendLine();

        if (report.Device is { } device)
        {
            AppendDevice(sb, device);
            sb.Append("Channel: ").AppendLine(report.OpenState switch
            {
                ProbeOpenState.Opened => "opened and observed",
                ProbeOpenState.PendingLateOpen =>
                    "not handed to the probe; the late-open cleanup was still outstanding when the report was composed (see release state)",
                ProbeOpenState.NotOpened when report.ReleaseState == ProbeReleaseState.Confirmed =>
                    "not opened for diagnostics; a late channel was disposed and its physical release was confirmed",
                ProbeOpenState.NotOpened when report.ReleaseState is ProbeReleaseState.NotConfirmed or ProbeReleaseState.Failed =>
                    "not opened for diagnostics; a late channel was disposed but its release was not confirmed (see release state)",
                _ => "not opened (open failed or was cancelled; no I/O was performed)",
            });
        }
        else
        {
            sb.AppendLine("Device: none - the strict FFBeast vendor interface was not enumerated");
        }

        if (report.Candidates.Count > 1)
        {
            sb.AppendLine("Strict FFBeast candidates (masked; the probe refuses to choose silently):");
            foreach (ProbeDeviceSummary candidate in report.Candidates)
            {
                sb.Append("  path~").Append(candidate.PathFingerprint)
                  .Append(" VID=0x").Append(candidate.VendorId.ToString("X4", CultureInfo.InvariantCulture))
                  .Append(" PID=0x").Append(candidate.ProductId.ToString("X4", CultureInfo.InvariantCulture))
                  .Append(" usage=").AppendLine(FormatUsage(candidate.UsagePage, candidate.Usage));
            }
        }

        sb.AppendLine();
        sb.AppendLine("Feature groups (Report ID, buffer length, status):");
        if (report.FeatureReads.Count == 0)
            sb.AppendLine("  none attempted");
        foreach (ProbeFeatureRead read in report.FeatureReads)
        {
            sb.Append("  0x").Append(read.ReportId.ToString("X2", CultureInfo.InvariantCulture))
              .Append(' ').Append(read.Group.PadRight(24))
              .Append(' ').Append(read.Status.ToString().PadRight(13))
              .Append("len=").Append(read.ApiBufferLength?.ToString(CultureInfo.InvariantCulture) ?? "n/a");
            if (!string.IsNullOrEmpty(read.Detail))
                sb.Append("  (").Append(read.Detail).Append(')');
            sb.AppendLine();
        }

        sb.AppendLine();
        if (report.License is { } license)
        {
            sb.Append("License: firmware=").Append(license.FirmwareVersion)
              .Append(" registered=").Append(license.IsRegistered ? "yes" : "no")
              .Append(" serial~").Append(license.SerialKeyDiagnosticFingerprint)
              .Append(" device~").AppendLine(license.DeviceIdDiagnosticFingerprint);
            sb.AppendLine("  identifiers are masked: raw SerialKey/DeviceId words and license-group hex are never rendered.");
        }
        else
        {
            sb.AppendLine("License: unknown (0x25 group was not read)");
        }

        if (report.Hardware is { } hardware)
        {
            sb.AppendLine();
            sb.AppendLine("Hardware settings (raw wire values; no semantic assumptions beyond the documented enum):");
            sb.AppendLine($"  EncoderCPR={hardware.EncoderCPR} IGain={hardware.IntegralGain} PGain={hardware.ProportionalGain}");
            sb.AppendLine($"  ForceEnabled={hardware.ForceEnabled} DebugTorque={hardware.DebugTorque} AmplifierGain={hardware.AmplifierGain} (enum 0=80,1=40,2=20,3=10 documented)");
            sb.AppendLine($"  CalibrationMagnitude={hardware.CalibrationMagnitude} CalibrationSpeed={hardware.CalibrationSpeed}");
            sb.AppendLine($"  PowerLimit={hardware.PowerLimit} BrakingLimit={hardware.BrakingLimit}");
            sb.AppendLine($"  PositionSmoothing={hardware.PositionSmoothing} SpeedBufferSize={hardware.SpeedBufferSize}");
            sb.AppendLine($"  EncoderDirection={hardware.EncoderDirection} ForceDirection={hardware.ForceDirection} PolePairs={hardware.PolePairs}");
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("Hardware settings: unknown (0x21 group was not read)");
        }

        if (report.Effect is { } effect)
        {
            sb.AppendLine();
            sb.AppendLine("Effect settings (raw wire values; percent ranges only where documented):");
            sb.AppendLine($"  MotionRange={effect.MotionRange} StaticDampening={effect.StaticDampeningStrength} SoftStopDampening={effect.SoftStopDampeningStrength}");
            sb.AppendLine($"  TotalEffectStrength={effect.TotalEffectStrength} IntegratedSpring={effect.IntegratedSpringStrength}");
            sb.AppendLine($"  SoftStopRange={effect.SoftStopRange} SoftStopStrength={effect.SoftStopStrength}");
            sb.AppendLine($"  DirectXConstantDirection={effect.DirectXConstantDirection} DirectXSpring={effect.DirectXSpringStrength} " +
                          $"DirectXConstant={effect.DirectXConstantStrength} DirectXPeriodic={effect.DirectXPeriodicStrength}");
            sb.Append("  DynamicDampeningStrength=")
              .AppendLine(effect.DynamicDampeningStrength?.ToString(CultureInfo.InvariantCulture)
                          ?? "unknown (firmware tuple not confirmed; padding is not interpreted)");
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("Effect settings: unknown (0x22 group was not read)");
        }

        if (report.Gpio is { } gpio)
        {
            sb.AppendLine();
            sb.AppendLine("GPIO settings (raw values; unconfirmed enum semantics are not guessed):");
            sb.AppendLine($"  ExtensionMode={gpio.ExtensionMode} (raw; values above 1 are not confirmed, U8)");
            sb.AppendLine($"  SpiMode={gpio.SpiMode} SpiLatchMode={gpio.SpiLatchMode} SpiLatchDelay={gpio.SpiLatchDelay} SpiClkPulseLength={gpio.SpiClkPulseLength}");
            sb.AppendLine($"  PinModes=[{Join(gpio.PinModes)}]");
            sb.AppendLine($"  ButtonModes=[{Join(gpio.ButtonModes)}]");
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("GPIO settings: unknown (0xA1 group was not read)");
        }

        if (report.Adc is { } adc)
        {
            sb.AppendLine();
            sb.AppendLine("ADC settings (raw counts; semantic ranges cited in the catalog only):");
            sb.AppendLine($"  AxisMin=[{Join(adc.AxisMin)}] AxisMax=[{Join(adc.AxisMax)}]");
            sb.AppendLine($"  Smoothing=[{Join(adc.Smoothing)}] ToButtonLow=[{Join(adc.ToButtonLow)}] ToButtonHigh=[{Join(adc.ToButtonHigh)}] Invert=[{Join(adc.Invert)}]");
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("ADC settings: unknown (0xA2 group was not read)");
        }

        sb.AppendLine();
        if (report.Telemetry is { } telemetry && telemetry.SampleCount > 0)
        {
            sb.Append("Telemetry: samples=").Append(telemetry.SampleCount.ToString(CultureInfo.InvariantCulture))
              .Append(" window=").Append(telemetry.Window.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture)).Append(" ms")
              .Append(" rate=").Append(telemetry.SamplesPerSecond is { } rate
                  ? rate.ToString("0.0", CultureInfo.InvariantCulture) + " Hz received by the application"
                  : "unknown (insufficient samples)")
              .AppendLine();
            sb.Append("  position raw=").Append(telemetry.PositionRaw?.ToString(CultureInfo.InvariantCulture) ?? "unknown")
              .Append(" deg=").Append(telemetry.PositionDegrees is { } degrees
                  ? degrees.ToString("0.0", CultureInfo.InvariantCulture)
                  : "unknown (MotionRange unavailable)");
            sb.Append(" | torque raw=").Append(telemetry.TorqueRaw?.ToString(CultureInfo.InvariantCulture) ?? "unknown")
              .Append(" normalized=").Append(telemetry.TorquePercent is { } percent
                  ? percent.ToString("0.00", CultureInfo.InvariantCulture) + "%"
                  : "unknown")
              .AppendLine();
            sb.Append("  ffb graph: ").AppendLine(Sparkline(telemetry.TorqueGraph));
            sb.AppendLine("  rate is the application-received sample rate inside the measured window, not a hardware guarantee.");
        }
        else
        {
            sb.AppendLine(report.Telemetry is { } empty
                ? $"Telemetry: no samples in {empty.Window.TotalMilliseconds:0} ms (rate unknown)"
                : "Telemetry: not observed (observation was skipped or never started)");
        }

        if (report.Notes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Notes:");
            foreach (string note in report.Notes)
                sb.Append("  - ").AppendLine(note);
        }

        return sb.ToString();
    }

    /// <summary>
    /// One live-monitor frame. Position/torque are raw counts plus normalized percent;
    /// a torque unit is never derived. Missing derived values are printed as "unknown".
    /// The rate is the rate of frames received by the application, not a hardware claim.
    /// </summary>
    public static string FormatLiveFrame(ProbeLiveState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        string positionDegrees = state.PositionDegrees is { } degrees
            ? degrees.ToString("0.0", CultureInfo.InvariantCulture) + " deg"
            : "deg unknown (MotionRange unavailable)";

        string rate = state.SamplesPerSecond is { } samplesPerSecond
            ? samplesPerSecond.ToString("0.0", CultureInfo.InvariantCulture) + " Hz received"
            : "rate unknown (insufficient samples)";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"[{(state.Connected ? "connected" : "disconnected")}] fw={state.FirmwareVersion?.ToString() ?? "unknown"} " +
            $"registered={Legal(state.IsRegistered)} | position raw={state.PositionRaw} {positionDegrees} | " +
            $"torque raw={state.TorqueRaw} normalized={state.TorquePercent:0.00}% | rate={rate} samples={state.SampleCount} | " +
            $"ffb {Sparkline(state.TorqueGraph)}");
    }

    private static void AppendDevice(StringBuilder sb, ProbeDeviceSummary device)
    {
        sb.Append("Device: VID=0x").Append(device.VendorId.ToString("X4", CultureInfo.InvariantCulture))
          .Append(" PID=0x").Append(device.ProductId.ToString("X4", CultureInfo.InvariantCulture))
          .Append(" usage=").Append(FormatUsage(device.UsagePage, device.Usage))
          .Append(" path~").AppendLine(device.PathFingerprint);
        sb.Append("Caps: input=").Append(device.InputReportLength.ToString(CultureInfo.InvariantCulture))
          .Append(" output=").Append(device.OutputReportLength.ToString(CultureInfo.InvariantCulture))
          .Append(" feature=").AppendLine(device.FeatureReportLength.ToString(CultureInfo.InvariantCulture));
    }

    private static string OutcomeText(ProbeOutcome outcome) => outcome switch
    {
        ProbeOutcome.Completed => "Completed - all groups read, healthy channel, telemetry observed, physical release confirmed",
        ProbeOutcome.CompletedNoTelemetry => "Completed without telemetry - all groups read, healthy channel, physical release confirmed",
        ProbeOutcome.Incomplete => "Incomplete - at least one feature group was not read",
        ProbeOutcome.NoDevice => "No device - strict FFBeast vendor interface not found",
        ProbeOutcome.AmbiguousDevice => "Ambiguous device - several strict FFBeast interfaces found; refusing to choose silently",
        ProbeOutcome.EnumerationFailed => "Enumeration failed",
        ProbeOutcome.OpenFailed => "Open failed - no channel was created",
        ProbeOutcome.TimedOut => "Timed out - a blocking step exceeded its bound",
        ProbeOutcome.ReleaseUnconfirmed => "Release unconfirmed - diagnostics did not finish with a confirmed physical release",
        ProbeOutcome.Disconnected => "Disconnected - partial data only; diagnostics did not complete",
        ProbeOutcome.Poisoned => "Poisoned channel - diagnostics did not complete",
        ProbeOutcome.Cancelled => "Cancelled by the caller",
        _ => outcome.ToString(),
    };

    /// <summary>Release line derived from the explicit open/release states, never guessed (M-04).</summary>
    private static string ReleaseText(ProbeReport report) => report.ReleaseState switch
    {
        ProbeReleaseState.Confirmed => "confirmed",
        ProbeReleaseState.Failed => "error (physical state unknown; claim may be retained)",
        ProbeReleaseState.NotConfirmed => "not confirmed (device claim may be retained)",
        ProbeReleaseState.Pending => "unverified (a late open attempt is still outstanding)",
        ProbeReleaseState.NotApplicable => report.OpenState == ProbeOpenState.NotAttempted
            ? "not applicable (no open was attempted)"
            : "not applicable (no channel was created)",
        _ => report.ReleaseState.ToString(),
    };

    private static string Legal(bool? registered) => registered switch
    {
        true => "yes",
        false => "no",
        null => "unknown",
    };

    private static string FormatUsage(int? usagePage, int? usage)
    {
        if (usagePage is null || usage is null)
            return "unknown";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"0x{usagePage.Value:X4}:0x{usage.Value:X4}");
    }

    private static string Join<T>(IReadOnlyList<T> values)
        => string.Join(",", values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));

    /// <summary>ASCII sparkline over the observed torque samples; empty graph renders as "n/a".</summary>
    private static string Sparkline(IReadOnlyList<short> samples)
    {
        if (samples.Count == 0)
            return "n/a";

        short min = samples.Min();
        short max = samples.Max();
        int levels = SparklineChars.Length - 1;
        var sb = new StringBuilder(samples.Count);
        foreach (short sample in samples)
        {
            int index = min == max ? levels / 2 : (int)Math.Round((sample - min) * (double)levels / (max - min));
            sb.Append(SparklineChars[Math.Clamp(index, 0, levels)]);
        }
        return sb.ToString();
    }
}
