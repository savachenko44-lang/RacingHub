using System.Globalization;
using FFBeast.Core.Diagnostics;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Probe.Minimal;

/// <summary>Minimal stream seam mirroring HidSharp's void GetFeature (no transferred length).</summary>
public interface IMinimalStream : IDisposable
{
    void GetFeature(Span<byte> buffer);
}

public interface IMinimalCandidate
{
    int VendorId { get; }
    int ProductId { get; }
    int UsagePage { get; }
    int Usage { get; }
    int MaxInput { get; }
    int MaxOutput { get; }
    int MaxFeature { get; }
    string Fingerprint { get; }
    bool IsStrict { get; }
    Task<IMinimalStream> OpenAsync();
}

public interface IMinimalEnvironment
{
    Task<IReadOnlyList<IMinimalCandidate>> EnumerateAsync();
}

public sealed record MinimalProbeOptions
{
    public TimeSpan EnumerateTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan OpenTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan FeatureTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan CloseTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public string? DiagnosticLogPath { get; init; }
}

public sealed record MinimalProbeResult(
    int ExitCode,
    string Outcome,
    string Message,
    string? DeviceFingerprint,
    bool DeviceIdentified,
    bool Opened,
    bool PhysicalOpCompleted,
    bool ReleaseConfirmed,
    string? ReleaseNote,
    string? FirmwareVersion,
    bool? IsRegistered,
    TimeSpan Elapsed,
    ProbeDiagnosticSnapshot? Diagnostic,
    int? BufferAllocatedLength = null,
    bool LengthCheckAvailable = false);

public static class MinimalCommandLine
{
    public static bool TryParse(string[] args, out MinimalProbeOptions options, out string? error)
    {
        options = new MinimalProbeOptions();
        error = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "--enumerate-timeout-seconds":
                case "--open-timeout-seconds":
                case "--feature-timeout-seconds":
                case "--close-timeout-seconds":
                    if (i + 1 >= args.Length) { error = $"Missing value for {a}"; return false; }
                    i++;
                    if (!double.TryParse(args[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                        || !double.IsFinite(seconds) || seconds <= 0 || seconds > 600)
                    { error = $"Invalid seconds for {a}"; return false; }
                    var ts = TimeSpan.FromSeconds(seconds);
                    options = a switch
                    {
                        "--enumerate-timeout-seconds" => options with { EnumerateTimeout = ts },
                        "--open-timeout-seconds" => options with { OpenTimeout = ts },
                        "--feature-timeout-seconds" => options with { FeatureTimeout = ts },
                        "--close-timeout-seconds" => options with { CloseTimeout = ts },
                        _ => options
                    };
                    break;
                case "--diag-log":
                    if (i + 1 >= args.Length) { error = "Missing value for --diag-log"; return false; }
                    i++;
                    if (string.IsNullOrWhiteSpace(args[i])) { error = "Invalid path for --diag-log"; return false; }
                    options = options with { DiagnosticLogPath = args[i] };
                    break;
                default:
                    error = $"Unknown arg: {a}";
                    return false;
            }
        }
        return true;
    }
}

/// <summary>
/// E5.1 minimal read-only core: strict identify -> open -> one 0x25 GetFeature -> close.
/// No background reader, no DeviceList watcher, no writes, no automatic retry/reopen.
/// Release is confirmed only when every started physical operation has completed
/// (successfully or with a fault) AND Dispose completed within its bound (C-01).
/// </summary>
public static class MinimalProbeCore
{
    public const int ExitSuccess = 0;
    public const int ExitFailure = 2;

    private sealed record CloseResult(bool ReleaseConfirmed, bool DisposeSucceeded, string Note);

    public static async Task<MinimalProbeResult> RunOnceAsync(MinimalProbeOptions options, IMinimalEnvironment env, IProbeDiagnosticSink diag)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(env);
        ArgumentNullException.ThrowIfNull(diag);

        diag.Emit("MinimalProbe", "run.start", new Dictionary<string, object?> {
            ["enumerateTimeoutMs"] = options.EnumerateTimeout.TotalMilliseconds,
            ["openTimeoutMs"] = options.OpenTimeout.TotalMilliseconds,
            ["featureTimeoutMs"] = options.FeatureTimeout.TotalMilliseconds,
            ["closeTimeoutMs"] = options.CloseTimeout.TotalMilliseconds,
        });

        // ---- Enumerate (bounded, single attempt) ----
        IReadOnlyList<IMinimalCandidate> candidates;
        Task<IReadOnlyList<IMinimalCandidate>> enumTask = env.EnumerateAsync();
        try
        {
            candidates = await enumTask.WaitAsync(options.EnumerateTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            diag.Emit("MinimalProbe", "enumerate.timeout", SafeEx(ex, "enumerate", false));
            ObserveStillRunning(enumTask, "enumerate", diag);
            return Finish(Fail("EnumerateTimeout", "Enumeration exceeded bound; no device opened."), diag);
        }
        catch (Exception ex)
        {
            diag.Emit("MinimalProbe", "enumerate.error", SafeEx(ex, "enumerate", false));
            return Finish(Fail("EnumerateFailed", $"Enumeration failed ({ex.GetType().Name})."), diag);
        }

        diag.Emit("MinimalProbe", "enumerate.end", new Dictionary<string, object?> { ["strictCount"] = candidates.Count });
        if (candidates.Count == 0)
            return Finish(Fail("NoDevice", "No strict FFBeast vendor interface found. No device opened."), diag);
        if (candidates.Count > 1)
        {
            var fps = string.Join(",", candidates.Select(c => c.Fingerprint));
            diag.Emit("MinimalProbe", "enumerate.ambiguous", new Dictionary<string, object?> { ["count"] = candidates.Count });
            return Finish(Fail("AmbiguousDevice", $"Multiple strict candidates ({candidates.Count}); refusing to open any. fingerprints={fps}"), diag);
        }

        var candidate = candidates[0];
        string fingerprint = candidate.Fingerprint;
        Console.WriteLine($"Candidate: VID=0x{candidate.VendorId:X4} PID=0x{candidate.ProductId:X4} usage=0x{candidate.UsagePage:X4}:0x{candidate.Usage:X4} path~{fingerprint} caps(in/out/feat)={candidate.MaxInput}/{candidate.MaxOutput}/{candidate.MaxFeature}");

        // ---- Open (bounded, single attempt) ----
        Task<IMinimalStream> openTask = candidate.OpenAsync();
        IMinimalStream stream;
        try
        {
            stream = await openTask.WaitAsync(options.OpenTimeout).ConfigureAwait(false);
            diag.Emit("MinimalProbe", "open.end", new Dictionary<string, object?> { ["status"] = "ok" });
        }
        catch (TimeoutException ex)
        {
            diag.Emit("MinimalProbe", "open.timeout", SafeEx(ex, "open", false));
            var late = await HandleLateOpenAsync(openTask, options, diag).ConfigureAwait(false);
            return Finish(Fail("OpenTimeout",
                $"Open exceeded bound. {late.Note} Automatic retry/reopen is forbidden.",
                fingerprint: fingerprint, deviceIdentified: true, opened: late.OpenedLate,
                physicalCompleted: false, releaseConfirmed: late.ReleaseConfirmed, releaseNote: late.Note), diag);
        }
        catch (Exception ex)
        {
            diag.Emit("MinimalProbe", "open.error", SafeEx(ex, "open", false));
            return Finish(Fail("OpenFailed", $"Open failed ({ex.GetType().Name}).",
                fingerprint: fingerprint, deviceIdentified: true), diag);
        }

        // ---- One 0x25 GetFeature (bounded wait; task completion tracked separately) ----
        bool physicalCompleted = false;
        bool releaseConfirmed = false;
        string? releaseNote = null;
        byte[] buffer = new byte[HidTransportConstants.ApiBufferLength];
        buffer[0] = FeatureReportParser.FirmwareLicenseReportId;
        Exception? opError = null;
        bool opTimedOut = false;
        try
        {
            var readTask = Task.Run(() => { stream.GetFeature(buffer.AsSpan()); return buffer; });
            try
            {
                buffer = await readTask.WaitAsync(options.FeatureTimeout).ConfigureAwait(false);
                physicalCompleted = true;
                diag.Emit("MinimalProbe", "feature.end", new Dictionary<string, object?> {
                    ["status"] = "ok",
                    ["actualReportId"] = buffer.Length > 0 ? (int)buffer[0] : -1,
                    ["bufferAllocatedLength"] = buffer.Length,
                    ["expectedLength"] = HidTransportConstants.ApiBufferLength,
                    ["lengthCheckAvailable"] = false,
                });
            }
            catch (TimeoutException ex)
            {
                opError = ex;
                opTimedOut = true;
                // Race: task may have completed just as the bound expired.
                physicalCompleted = readTask.IsCompleted;
                if (physicalCompleted && !readTask.IsFaulted && !readTask.IsCanceled)
                {
                    // Completed successfully at the boundary; treat as completed physical op
                    // but still a timeout outcome (wait bound exceeded).
                    diag.Emit("MinimalProbe", "feature.timeout", SafeEx(ex, "feature", true));
                }
                else if (physicalCompleted)
                {
                    diag.Emit("MinimalProbe", "feature.timeout", SafeEx(ex, "feature", true));
                    ObserveStillRunning(readTask, "feature", diag);
                }
                else
                {
                    diag.Emit("MinimalProbe", "feature.timeout", SafeEx(ex, "feature", true));
                    ObserveStillRunning(readTask, "feature", diag);
                }
            }
            catch (Exception ex)
            {
                opError = ex;
                // Faulted task = physical operation completed (with error), not a successful read.
                physicalCompleted = true;
                diag.Emit("MinimalProbe", "feature.error", SafeEx(ex, "feature", false));
            }
        }
        finally
        {
            var close = await CloseBoundedAsync(stream, options.CloseTimeout, diag, physicalCompleted).ConfigureAwait(false);
            releaseConfirmed = close.ReleaseConfirmed;
            releaseNote = close.Note;
        }

        int? allocatedLength = buffer.Length;
        if (opError is not null)
        {
            string outcome = opTimedOut ? "FeatureTimeout" : "FeatureFailed";
            string msg = releaseConfirmed
                ? $"Feature read failed ({opError.GetType().Name}); physical operation completed={physicalCompleted}; release confirmed. No automatic retry."
                : $"Feature read failed ({opError.GetType().Name}); physical operation completed={physicalCompleted}; release NOT confirmed ({releaseNote}). Further hardware runs forbidden until separate decision.";
            return Finish(Fail(outcome, msg,
                fingerprint: fingerprint, deviceIdentified: true, opened: true,
                physicalCompleted: physicalCompleted, releaseConfirmed: releaseConfirmed,
                releaseNote: releaseNote, bufferAllocatedLength: allocatedLength, lengthCheckAvailable: false), diag);
        }

        if (!releaseConfirmed)
        {
            return Finish(Fail("ReleaseNotConfirmed",
                $"Read completed but release was not confirmed ({releaseNote}). Further hardware runs forbidden until separate decision.",
                fingerprint: fingerprint, deviceIdentified: true, opened: true,
                physicalCompleted: physicalCompleted, releaseConfirmed: false,
                releaseNote: releaseNote, bufferAllocatedLength: allocatedLength, lengthCheckAvailable: false), diag);
        }

        // Length honesty (M-01): HidSharp GetFeature is void; transferred length is unavailable.
        // Available checks: allocated buffer length (by construction), enumeration caps, Report ID, decode.
        if (buffer.Length != HidTransportConstants.ApiBufferLength)
        {
            return Finish(Fail("BadLength",
                $"Allocated buffer length {buffer.Length} (expected {HidTransportConstants.ApiBufferLength}); HidSharp void GetFeature does not report transferred length.",
                fingerprint: fingerprint, deviceIdentified: true, opened: true,
                physicalCompleted: physicalCompleted, releaseConfirmed: releaseConfirmed,
                releaseNote: releaseNote, bufferAllocatedLength: allocatedLength, lengthCheckAvailable: false), diag);
        }
        if (buffer[0] != FeatureReportParser.FirmwareLicenseReportId)
        {
            return Finish(Fail("ReportIdMismatch", $"Report ID mismatch: expected 0x25 got 0x{buffer[0]:X2}.",
                fingerprint: fingerprint, deviceIdentified: true, opened: true,
                physicalCompleted: physicalCompleted, releaseConfirmed: releaseConfirmed,
                releaseNote: releaseNote, bufferAllocatedLength: allocatedLength, lengthCheckAvailable: false), diag);
        }

        LicenseInfo license;
        try
        {
            license = FeatureReportParser.ParseLicense(buffer);
        }
        catch (Exception ex)
        {
            diag.Emit("MinimalProbe", "decode.error", SafeEx(ex, "decode", false));
            return Finish(Fail("DecodeFailed", $"0x25 decode failed ({ex.GetType().Name}).",
                fingerprint: fingerprint, deviceIdentified: true, opened: true,
                physicalCompleted: physicalCompleted, releaseConfirmed: releaseConfirmed,
                releaseNote: releaseNote, bufferAllocatedLength: allocatedLength, lengthCheckAvailable: false), diag);
        }

        diag.Emit("MinimalProbe", "decode.ok", new Dictionary<string, object?> {
            ["reportId"] = 0x25,
            ["isRegistered"] = license.IsRegistered,
            ["fwMajor"] = (int)license.FirmwareVersion.Major,
            ["fwMinor"] = (int)license.FirmwareVersion.Minor,
            ["fwPatch"] = (int)license.FirmwareVersion.Patch,
            ["fwReleaseType"] = (int)license.FirmwareVersion.ReleaseType,
        });

        var ok = new MinimalProbeResult(
            ExitSuccess,
            "Completed",
            $"0x25 OK. firmware={FormatVersion(license.FirmwareVersion)} isRegistered={license.IsRegistered} serial~{license.SerialKeyDiagnosticFingerprint} device~{license.DeviceIdDiagnosticFingerprint} (allocated buffer {buffer.Length} bytes; transferred length unavailable via void GetFeature; Report ID and decode validated)",
            fingerprint,
            true,
            true,
            physicalCompleted,
            releaseConfirmed,
            releaseNote,
            FormatVersion(license.FirmwareVersion),
            license.IsRegistered,
            TimeSpan.Zero,
            null,
            buffer.Length,
            false);
        return Finish(ok, diag);
    }

    private static MinimalProbeResult Finish(MinimalProbeResult r, IProbeDiagnosticSink diag)
    {
        diag.Emit("MinimalProbe", "run.end", new Dictionary<string, object?> {
            ["outcome"] = r.Outcome,
            ["confirmed"] = r.ReleaseConfirmed,
            ["physicalCompleted"] = r.PhysicalOpCompleted,
        });
        return r;
    }

    private static Dictionary<string, object?> SafeEx(Exception ex, string site, bool watchdogExpired)
        => new(ProbeDiagnosticLog.ExceptionFields(ex, watchdogExpired: watchdogExpired, exceptionSite: site));

    private static void ObserveStillRunning(Task task, string op, IProbeDiagnosticSink diag)
    {
        // M-02: never claim late observation after the process boundary. If the task is
        // already completed, record that fact; otherwise record not-observed only.
        if (task.IsFaulted)
        {
            var ex = task.Exception?.GetBaseException();
            if (ex is not null)
            {
                var f = new Dictionary<string, object?> { ["op"] = op };
                foreach (var kv in SafeEx(ex, op, false)) f[kv.Key] = kv.Value;
                diag.Emit("MinimalProbe", "late_fault.observed", f);
            }
            return;
        }
        if (task.IsCompleted)
        {
            diag.Emit("MinimalProbe", "late_completion.observed", new Dictionary<string, object?> { ["op"] = op, ["status"] = task.IsCanceled ? "canceled" : "completed" });
            return;
        }
        diag.Emit("MinimalProbe", "late_completion.not_observed", new Dictionary<string, object?> { ["op"] = op, ["status"] = "still_running_at_process_boundary" });
    }

    private sealed record LateOpenOutcome(bool OpenedLate, bool ReleaseConfirmed, string Note);

    private static async Task<LateOpenOutcome> HandleLateOpenAsync(Task<IMinimalStream> openTask, MinimalProbeOptions options, IProbeDiagnosticSink diag)
    {
        // H-01/M-02: bounded wait, no fire-and-forget background ownership.
        try
        {
            IMinimalStream stream = await openTask.WaitAsync(options.CloseTimeout).ConfigureAwait(false);
            diag.Emit("MinimalProbe", "late_open.completed", new Dictionary<string, object?> { ["status"] = "opened" });
            // No feature operation was started on the late stream, so its only physical
            // operation is Dispose itself.
            var close = await CloseBoundedAsync(stream, options.CloseTimeout, diag, physicalCompletedForRelease: true).ConfigureAwait(false);
            return new LateOpenOutcome(true, close.ReleaseConfirmed,
                close.ReleaseConfirmed
                    ? "Late open completed and was closed with confirmed release."
                    : "Late open completed but release NOT confirmed; further hardware runs forbidden until separate decision.");
        }
        catch (TimeoutException)
        {
            diag.Emit("MinimalProbe", "late_open.not_observed", new Dictionary<string, object?> { ["status"] = "still_running_after_bounded_wait" });
            return new LateOpenOutcome(false, false, "Late open still pending after bounded wait; release NOT confirmed; further hardware runs forbidden until separate decision.");
        }
        catch (Exception ex)
        {
            diag.Emit("MinimalProbe", "late_open.failed", SafeEx(ex, "open", false));
            return new LateOpenOutcome(false, false, $"Late open failed ({ex.GetType().Name}); no channel to release.");
        }
    }

    private static async Task<CloseResult> CloseBoundedAsync(IMinimalStream stream, TimeSpan timeout, IProbeDiagnosticSink diag, bool physicalCompletedForRelease)
    {
        // C-01: Dispose success alone never confirms release. HidSharp Dispose does not
        // cancel/wait a synchronous HidD_GetFeature; the OS handle stays referenced
        // (refcount) until the physical operation finishes. Release therefore requires
        // BOTH physical completion (or no physical op started) AND Dispose success.
        var disposeTask = Task.Run(() => { stream.Dispose(); return true; });
        bool disposeSucceeded;
        string note;
        try
        {
            await disposeTask.WaitAsync(timeout).ConfigureAwait(false);
            disposeSucceeded = true;
            note = physicalCompletedForRelease
                ? "Dispose completed within bound after physical operation completion."
                : "Dispose completed within bound but physical GetFeature is still running; release NOT confirmed.";
        }
        catch (TimeoutException ex)
        {
            disposeSucceeded = false;
            note = "Dispose did not complete within bound; physical release NOT confirmed.";
            diag.Emit("MinimalProbe", "dispose.timeout", SafeEx(ex, "dispose", false));
            ObserveStillRunning(disposeTask, "dispose", diag);
        }
        catch (Exception ex)
        {
            disposeSucceeded = false;
            note = $"Dispose failed ({ex.GetType().Name}); physical release NOT confirmed.";
            diag.Emit("MinimalProbe", "dispose.error", SafeEx(ex, "dispose", false));
        }

        bool releaseConfirmed = physicalCompletedForRelease && disposeSucceeded;
        diag.Emit("MinimalProbe", "dispose.end", new Dictionary<string, object?> {
            ["confirmed"] = releaseConfirmed,
            ["disposeSucceeded"] = disposeSucceeded,
            ["physicalCompleted"] = physicalCompletedForRelease,
            ["releaseConfirmed"] = releaseConfirmed,
        });
        if (!physicalCompletedForRelease && disposeSucceeded)
        {
            // Already captured in note; keep dispose.end as the single release evaluation record.
        }
        return new CloseResult(releaseConfirmed, disposeSucceeded, note);
    }

    private static MinimalProbeResult Fail(
        string outcome, string message,
        string? fingerprint = null, bool deviceIdentified = false, bool opened = false,
        bool physicalCompleted = false, bool releaseConfirmed = false, string? releaseNote = null,
        string? firmware = null, bool? isRegistered = null,
        int? bufferAllocatedLength = null, bool lengthCheckAvailable = false)
        => new(ExitFailure, outcome, message, fingerprint, deviceIdentified, opened,
            physicalCompleted, releaseConfirmed, releaseNote, firmware, isRegistered,
            TimeSpan.Zero, null, bufferAllocatedLength, lengthCheckAvailable);

    private static string FormatVersion(FirmwareVersion v) => $"{v.ReleaseType}.{v.Major}.{v.Minor}.{v.Patch}";
}
