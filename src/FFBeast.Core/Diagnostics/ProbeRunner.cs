using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Diagnostics;

/// <summary>
/// Read-only diagnostic scenario (E4): enumerate → open → feature 0x25 → 0x21/0x22/0xA1/0xA2 →
/// telemetry → bounded close. The runner never writes to the device: the transport
/// contract exposes no write methods at this stage.
///
/// <para>
/// M-7: every blocking HID call (<c>EnumerateCandidates</c>, the <c>OpenAsync</c> invocation,
/// <c>GetFeatureReport</c>, <c>Dispose</c>) is started via <see cref="Task.Run(Func{Task})"/>
/// and awaited with a finite bound, so it never runs on the calling (UI) thread.
/// A blocking call that exceeds its bound cannot be cancelled (HidSharp has no
/// CancellationToken); it is abandoned, the channel is treated as unusable and physical
/// release is still awaited with a finite bound. A task that continues after its bound and
/// faults later is observed, so it never becomes an unobserved task exception (E4.2).
/// The process-wide write lockout for such cases remains the E6 requirement (M-6).
/// </para>
///
/// <para>
/// Success requires a healthy run: all five feature groups read, no disconnect, no poison,
/// and a confirmed physical release. A disconnect or poison never yields
/// <see cref="ProbeOutcome.Completed"/>; partial data is preserved and the outcome is
/// reported as non-success (H-01).
/// </para>
/// </summary>
public sealed class ProbeRunner
{
    private static readonly ReadOnlyCollection<byte> FeatureOrder = Array.AsReadOnly<byte>(
    [
        FeatureReportParser.FirmwareLicenseReportId,
        FeatureReportParser.HardwareSettingsReportId,
        FeatureReportParser.EffectSettingsReportId,
        FeatureReportParser.GpioSettingsReportId,
        FeatureReportParser.AdcSettingsReportId,
    ]);

    /// <summary>Documented feature groups in the order required by the E4 plan (read-only and not mutable by callers).</summary>
    public static IReadOnlyList<byte> FeatureReportOrder => FeatureOrder;

    private const int TorqueGraphLength = 64;

    private readonly ProbeOptions _options;
    private readonly FirmwareCompatibility _compatibility;

    /// <param name="compatibility">
    /// Confirmed-tuple registry used only to decide whether the bytes at payload offset 14
    /// of the effect group are semantically DynamicDampening. The default (empty) registry
    /// keeps the value Unknown - padding is never interpreted as a guessed number. E5 supplies
    /// the evidence that populates this registry.
    /// </param>
    public ProbeRunner(ProbeOptions? options = null, FirmwareCompatibility? compatibility = null)
    {
        _options = options ?? new ProbeOptions();
        _options.Validate();
        _compatibility = compatibility ?? new FirmwareCompatibility();
    }

    private void EmitDiag(string name, IReadOnlyDictionary<string, object?>? fields = null)
    {
        try { _options.DiagnosticSink?.Emit("ProbeRunner", name, fields); } catch { }
    }

    private ProbeReport Finish(ProbeReport report)
    {
        EmitDiag("run.end", new Dictionary<string, object?> {
            ["outcome"] = report.Outcome.ToString(),
            ["openState"] = report.OpenState.ToString(),
            ["releaseState"] = report.ReleaseState.ToString(),
            ["connected"] = !report.Disconnected,
            ["poisoned"] = report.Poisoned,
        });
        return report;
    }

    private static Dictionary<string, object?> SafeException(Exception ex, string site)
        => new(ProbeDiagnosticLog.ExceptionFields(ex, watchdogExpired: false, exceptionSite: site));

    public async Task<ProbeReport> RunAsync(
        IFFBeastTransport transport,
        IProgress<ProbeLiveState>? live = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transport);

        var notes = new List<string>();

        EmitDiag("run.start", new Dictionary<string, object?> {
            ["enumerateTimeoutMs"] = _options.EnumerateTimeout.TotalMilliseconds,
            ["openTimeoutMs"] = _options.OpenTimeout.TotalMilliseconds,
            ["featureTimeoutMs"] = _options.FeatureTimeout.TotalMilliseconds,
            ["closeTimeoutMs"] = _options.PhysicalCloseTimeout.TotalMilliseconds,
            ["telemetryWindowMs"] = _options.TelemetryWindow.TotalMilliseconds,
        });

        if (cancellationToken.IsCancellationRequested)
            return Finish(EmptyReport(ProbeOutcome.Cancelled, [], ProbeOpenState.NotAttempted, ProbeReleaseState.NotApplicable, notes));

        IReadOnlyList<HidDeviceCandidate> enumerated;
        try
        {
            enumerated = await RunBlockingAsync(
                transport.EnumerateCandidates,
                _options.EnumerateTimeout,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            EmitDiag("enumerate.error", SafeException(ex, "enumerate"));
            return Finish(EmptyReport(ProbeOutcome.Cancelled, [], ProbeOpenState.NotAttempted, ProbeReleaseState.NotApplicable, notes));
        }
        catch (TimeoutException ex)
        {
            EmitDiag("enumerate.timeout", SafeException(ex, "enumerate"));
            notes.Add($"Enumeration exceeded {_options.EnumerateTimeout.TotalMilliseconds:0} ms; the probe stopped without opening a device.");
            return Finish(EmptyReport(ProbeOutcome.TimedOut, [], ProbeOpenState.NotAttempted, ProbeReleaseState.NotApplicable, notes));
        }
        catch (Exception ex)
        {
            EmitDiag("enumerate.error", SafeException(ex, "enumerate"));
            notes.Add($"Enumeration failed ({ex.GetType().Name}); the probe stopped.");
            return Finish(EmptyReport(ProbeOutcome.EnumerationFailed, [], ProbeOpenState.NotAttempted, ProbeReleaseState.NotApplicable, notes));
        }

        // M-02: never choose silently between several strict controllers. E5 needs an
        // unambiguous selection or an explicit refusal with a masked candidate list.
        List<HidDeviceCandidate> strict = [.. enumerated.Where(IsStrictVendorCandidate)];
        List<ProbeDeviceSummary> summaries = [.. strict.Select(Summarize)];

        EmitDiag("enumerate.end", new Dictionary<string, object?> { ["count"] = enumerated.Count, ["strictCount"] = strict.Count });

        if (strict.Count == 0)
        {
            notes.Add(enumerated.Count == 0
                ? "No HID candidates were enumerated."
                : $"{enumerated.Count} HID candidate(s) enumerated, none matched the strict FFBeast vendor interface (VID/PID/usage/lengths).");
            return Finish(EmptyReport(ProbeOutcome.NoDevice, [], ProbeOpenState.NotAttempted, ProbeReleaseState.NotApplicable, notes));
        }

        if (strict.Count > 1)
        {
            notes.Add(
                $"{strict.Count} strict FFBeast vendor interfaces were enumerated; refusing to choose silently. " +
                "Masked candidates: " + string.Join(", ", summaries.Select(s => $"path~{s.PathFingerprint}")) + ".");
            return Finish(EmptyReport(ProbeOutcome.AmbiguousDevice, summaries, ProbeOpenState.NotAttempted, ProbeReleaseState.NotApplicable, notes));
        }

        HidDeviceCandidate candidate = strict[0];
        ProbeDeviceSummary device = summaries[0];

        // Open is invoked off the caller thread as well (M-7) and bounded. A late open
        // (after the bound or after cancellation) is cleaned up explicitly: any channel it
        // produced is disposed and its physical release is verified with a finite bound, and
        // the result is reflected in the report instead of being asserted as "closed" (H-03).
        EmitDiag("open.begin", new Dictionary<string, object?> { ["pathFingerprint"] = device.PathFingerprint });

        var openCts = new CancellationTokenSource();
        var linkedOpenCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, openCts.Token);
        Task<IFFBeastChannel> openTask = Task.Run(
            () => transport.OpenAsync(candidate, linkedOpenCts.Token),
            CancellationToken.None);

        IFFBeastChannel? channel;
        try
        {
            channel = await openTask.WaitAsync(_options.OpenTimeout, cancellationToken).ConfigureAwait(false);
            linkedOpenCts.Dispose();
            openCts.Dispose();
        }
        catch (TimeoutException ex)
        {
            EmitDiag("open.timeout", SafeException(ex, "open"));
            openCts.Cancel();
            LateOpenResult late = await AwaitLateOpenCleanupAsync(openTask, linkedOpenCts, openCts).ConfigureAwait(false);
            notes.Add($"Open exceeded {_options.OpenTimeout.TotalMilliseconds:0} ms; cancellation was requested.");
            notes.Add(late.Note);
            return Finish(EmptyReport(ProbeOutcome.TimedOut, summaries, late.OpenState, late.ReleaseState, notes) with { Device = device });
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            EmitDiag("open.error", SafeException(ex, "open"));
            openCts.Cancel();
            LateOpenResult late = await AwaitLateOpenCleanupAsync(openTask, linkedOpenCts, openCts).ConfigureAwait(false);
            notes.Add("Cancelled while opening the channel.");
            notes.Add(late.Note);
            return Finish(EmptyReport(ProbeOutcome.Cancelled, summaries, late.OpenState, late.ReleaseState, notes) with { Device = device });
        }
        catch (Exception ex)
        {
            EmitDiag("open.error", SafeException(ex, "open"));
            // The open task faulted: its exception was observed by the await above.
            linkedOpenCts.Dispose();
            openCts.Dispose();
            notes.Add($"Open failed ({ex.GetType().Name}); no data was requested and no channel was created.");
            return Finish(EmptyReport(ProbeOutcome.OpenFailed, summaries, ProbeOpenState.NotOpened, ProbeReleaseState.NotApplicable, notes) with { Device = device });
        }

        EmitDiag("open.end", new Dictionary<string, object?> { ["status"] = "ok" });

        var featureReads = new List<ProbeFeatureRead>(FeatureReportOrder.Count);
        var telemetryLock = new object();
        var liveSamples = new List<TelemetrySample>();
        var liveGraph = new List<short>(TorqueGraphLength);
        var windowSamples = new List<TelemetrySample>();
        var windowGraph = new List<short>(TorqueGraphLength);
        long windowStartTimestamp = 0;
        LicenseInfo? license = null;
        HardwareSettings? hardware = null;
        EffectSettings? effect = null;
        GpioSettings? gpio = null;
        AdcSettings? adc = null;
        FirmwareVersion? firmware = null;
        bool? registered = null;
        int? motionRange = null;
        int invalidTelemetryReports = 0;
        int disconnectedFlag = 0;
        int cancelledFlag = 0;
        bool poisoned = false;
        ProbeTelemetrySummary? telemetry = null;

        var disconnectSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        EventHandler onDisconnected = (_, _) =>
        {
            Interlocked.Exchange(ref disconnectedFlag, 1);
            disconnectSignal.TrySetResult();
        };

        EventHandler<HidInputReportEventArgs> onInput = (_, e) =>
        {
            DeviceState state;
            try
            {
                state = TelemetryParser.Parse(e.ApiBuffer);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                Interlocked.Increment(ref invalidTelemetryReports);
                return;
            }

            long timestamp = Stopwatch.GetTimestamp();
            ProbeLiveState frame;
            lock (telemetryLock)
            {
                liveSamples.Add(new TelemetrySample(timestamp, state.PositionRaw, state.TorqueRaw));
                AddGraphSample(liveGraph, state.TorqueRaw);

                // M-01: only samples received after the measurement window starts belong to
                // the final summary. Pre-window samples are still shown live but never counted
                // as the measured window.
                if (windowStartTimestamp != 0 && timestamp >= windowStartTimestamp)
                {
                    windowSamples.Add(new TelemetrySample(timestamp, state.PositionRaw, state.TorqueRaw));
                    AddGraphSample(windowGraph, state.TorqueRaw);
                }

                frame = new ProbeLiveState(
                    Connected: Volatile.Read(ref disconnectedFlag) == 0,
                    FirmwareVersion: firmware,
                    IsRegistered: registered,
                    PositionRaw: state.PositionRaw,
                    TorqueRaw: state.TorqueRaw,
                    TorquePercent: state.TorqueRaw / 100.0,
                    PositionDegrees: ToDegrees(state.PositionRaw, motionRange),
                    SampleCount: liveSamples.Count,
                    SamplesPerSecond: SamplesPerSecond(liveSamples),
                    TorqueGraph: liveGraph.ToArray());
            }

            // The event handler runs on the channel's dispatcher thread: a consumer
            // exception must never fault it, and it must never block HID progress.
            try
            {
                live?.Report(frame);
            }
            catch
            {
                // Diagnostic rendering is best-effort; the probe itself continues.
            }
        };

        channel.Disconnected += onDisconnected;
        channel.InputReceived += onInput;

        ProbeReleaseState releaseState;
        bool midRunDisconnect = false;
        try
        {
            // Contract: a channel can disconnect between OpenAsync returning and the
            // subscription; re-check after subscribing.
            if (!channel.IsConnected)
            {
                Interlocked.Exchange(ref disconnectedFlag, 1);
                disconnectSignal.TrySetResult();
                notes.Add("Channel was already disconnected when the subscription was attached.");
            }

            int index = 0;
            for (; index < FeatureReportOrder.Count; index++)
            {
                EmitDiag("feature.begin", new Dictionary<string, object?> { ["reportId"] = FeatureReportOrder[index] });
                if (Volatile.Read(ref disconnectedFlag) != 0)
                {
                    EmitDiag("feature.result", new Dictionary<string, object?> { ["reportId"] = FeatureReportOrder[index], ["status"] = "Skipped", ["elapsedMs"] = 0.0 });
                    featureReads.Add(Skipped(FeatureReportOrder[index], "not attempted: channel disconnected"));
                    continue;
                }

                if (channel.IsPoisoned)
                {
                    poisoned = true;
                    EmitDiag("feature.result", new Dictionary<string, object?> { ["reportId"] = FeatureReportOrder[index], ["status"] = "Poisoned", ["elapsedMs"] = 0.0 });
                    featureReads.Add(new ProbeFeatureRead(
                        FeatureReportOrder[index],
                        GroupName(FeatureReportOrder[index]),
                        ProbeStatus.Poisoned,
                        null,
                        "channel poisoned: no further I/O is allowed"));
                    continue;
                }

                byte[]? buffer;
                var featureSw = Stopwatch.StartNew();
                try
                {
                    buffer = await RunBlockingAsync(
                        () => channel.GetFeatureReport(FeatureReportOrder[index]),
                        _options.FeatureTimeout,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex)
                {
                    var f = new Dictionary<string, object?> { ["reportId"] = FeatureReportOrder[index], ["status"] = "Skipped", ["elapsedMs"] = featureSw.Elapsed.TotalMilliseconds };
                    foreach (var kv in SafeException(ex, "runner.feature")) f[kv.Key] = kv.Value;
                    EmitDiag("feature.result", f);
                    Interlocked.Exchange(ref cancelledFlag, 1);
                    featureReads.Add(Skipped(FeatureReportOrder[index], "cancelled while reading"));
                    break;
                }
                catch (TimeoutException ex)
                {
                    var f = new Dictionary<string, object?> { ["reportId"] = FeatureReportOrder[index], ["status"] = "Timeout", ["elapsedMs"] = featureSw.Elapsed.TotalMilliseconds };
                    foreach (var kv in SafeException(ex, "runner.feature")) f[kv.Key] = kv.Value;
                    EmitDiag("feature.result", f);
                    // H-02: the probe's outer bound may fire before the adapter watchdog, so
                    // this local flag - not only channel.IsPoisoned - must stop observation.
                    poisoned = true;
                    featureReads.Add(new ProbeFeatureRead(
                        FeatureReportOrder[index],
                        GroupName(FeatureReportOrder[index]),
                        ProbeStatus.Timeout,
                        null,
                        "read exceeded its bound; the channel is treated as unusable"));
                    break;
                }
                catch (InvalidDataException ex)
                {
                    var f = new Dictionary<string, object?> { ["reportId"] = FeatureReportOrder[index], ["status"] = "ProtocolFault", ["elapsedMs"] = featureSw.Elapsed.TotalMilliseconds };
                    foreach (var kv in SafeException(ex, "runner.feature")) f[kv.Key] = kv.Value;
                    EmitDiag("feature.result", f);
                    featureReads.Add(new ProbeFeatureRead(
                        FeatureReportOrder[index],
                        GroupName(FeatureReportOrder[index]),
                        ProbeStatus.ProtocolFault,
                        null,
                        "protocol fault: response Report ID did not match or the buffer was rejected"));
                    break;
                }
                catch (Exception ex)
                {
                    var f = new Dictionary<string, object?> { ["reportId"] = FeatureReportOrder[index], ["status"] = "Failed", ["elapsedMs"] = featureSw.Elapsed.TotalMilliseconds };
                    foreach (var kv in SafeException(ex, "runner.feature")) f[kv.Key] = kv.Value;
                    EmitDiag("feature.result", f);
                    featureReads.Add(new ProbeFeatureRead(
                        FeatureReportOrder[index],
                        GroupName(FeatureReportOrder[index]),
                        ProbeStatus.Failed,
                        null,
                        ex.GetType().Name));
                    if (channel.IsPoisoned)
                        poisoned = true;
                    break;
                }

                ProbeStatus status = ProbeStatus.Ok;
                string? detail = null;
                try
                {
                    if (buffer.Length != HidTransportConstants.ApiBufferLength)
                    {
                        status = ProbeStatus.ProtocolFault;
                        detail = $"unexpected API buffer length {buffer.Length} (expected {HidTransportConstants.ApiBufferLength})";
                    }
                    else
                    {
                        switch (FeatureReportOrder[index])
                        {
                            case FeatureReportParser.FirmwareLicenseReportId:
                                license = FeatureReportParser.ParseLicense(buffer);
                                lock (telemetryLock)
                                {
                                    firmware = license.FirmwareVersion;
                                    registered = license.IsRegistered;
                                }
                                EmitDiag("license.decoded", new Dictionary<string, object?> {
                                    ["reportId"] = FeatureReportParser.FirmwareLicenseReportId,
                                    ["isRegistered"] = license.IsRegistered,
                                    ["fwReleaseType"] = license.FirmwareVersion.ReleaseType,
                                    ["fwMajor"] = license.FirmwareVersion.Major,
                                    ["fwMinor"] = license.FirmwareVersion.Minor,
                                    ["fwPatch"] = license.FirmwareVersion.Patch,
                                });
                                break;
                            case FeatureReportParser.HardwareSettingsReportId:
                                hardware = FeatureReportParser.ParseHardware(buffer);
                                break;
                            case FeatureReportParser.EffectSettingsReportId:
                                bool dynamicDampeningConfirmed;
                                lock (telemetryLock)
                                {
                                    dynamicDampeningConfirmed = firmware is { } fw && registered == true
                                        && (FirmwareCompatibility.IsDynamicDampeningReadConfirmed(fw, isRegistered: true)
                                            || _compatibility.IsKnownTuple(fw));
                                }
                                effect = FeatureReportParser.ParseEffect(buffer, dynamicDampeningConfirmed);
                                lock (telemetryLock)
                                {
                                    motionRange = effect.MotionRange;
                                }
                                if (!dynamicDampeningConfirmed)
                                {
                                    notes.Add("DynamicDampeningStrength is reported as unknown: no confirmed firmware tuple in the catalog yet (E5 evidence required).");
                                }
                                break;
                            case FeatureReportParser.GpioSettingsReportId:
                                gpio = FeatureReportParser.ParseGpio(buffer);
                                break;
                            case FeatureReportParser.AdcSettingsReportId:
                                adc = FeatureReportParser.ParseAdc(buffer);
                                break;
                        }
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    status = ProbeStatus.ProtocolFault;
                    detail = $"payload rejected: {ex.Message}";
                }
                catch (Exception ex)
                {
                    status = ProbeStatus.Failed;
                    detail = ex.GetType().Name;
                }

                EmitDiag("feature.result", new Dictionary<string, object?> {
                    ["reportId"] = FeatureReportOrder[index],
                    ["status"] = status.ToString(),
                    ["elapsedMs"] = featureSw.Elapsed.TotalMilliseconds,
                    ["bufferAllocatedLength"] = buffer.Length,
                    ["lengthCheckAvailable"] = false,
                });

                featureReads.Add(new ProbeFeatureRead(
                    FeatureReportOrder[index],
                    GroupName(FeatureReportOrder[index]),
                    status,
                    buffer.Length,
                    detail));

                if (status != ProbeStatus.Ok)
                    break;
            }

            // Fill the tail that was never attempted so the report has one row per group.
            for (int tail = index + 1; tail < FeatureReportOrder.Count; tail++)
            {
                EmitDiag("feature.result", new Dictionary<string, object?> { ["reportId"] = FeatureReportOrder[tail], ["status"] = "Skipped", ["elapsedMs"] = 0.0 });
                featureReads.Add(Skipped(FeatureReportOrder[tail], "not attempted after an earlier failure"));
            }

            midRunDisconnect = Volatile.Read(ref disconnectedFlag) != 0;

            // Telemetry window. Measurement starts only here (M-01). A disconnect, cancellation
            // or a poisoned channel ends/skips observation; the outer timeout is a poison too (H-02).
            if (!midRunDisconnect
                && Volatile.Read(ref cancelledFlag) == 0
                && !poisoned
                && !channel.IsPoisoned)
            {
                EmitDiag("telemetry.begin", new Dictionary<string, object?> { ["windowMs"] = _options.TelemetryWindow.TotalMilliseconds });
                long telemetryStart;
                lock (telemetryLock)
                {
                    windowStartTimestamp = Stopwatch.GetTimestamp();
                    telemetryStart = windowStartTimestamp;
                }

                TimeSpan silence = _options.TelemetrySilenceTimeout < _options.TelemetryWindow
                    ? _options.TelemetrySilenceTimeout
                    : _options.TelemetryWindow;

                while (true)
                {
                    TimeSpan elapsed = Stopwatch.GetElapsedTime(telemetryStart);
                    if (elapsed >= _options.TelemetryWindow)
                        break;

                    TimeSpan remaining = _options.TelemetryWindow - elapsed;
                    int observed;
                    lock (telemetryLock)
                    {
                        observed = windowSamples.Count;
                    }

                    TimeSpan wait = observed == 0 && silence < remaining ? silence : remaining;
                    Task delay = Task.Delay(wait, cancellationToken);
                    Task completed = await Task.WhenAny(delay, disconnectSignal.Task).ConfigureAwait(false);

                    if (completed == disconnectSignal.Task)
                    {
                        notes.Add("Channel disconnected during telemetry observation.");
                        midRunDisconnect = true;
                        break;
                    }

                    try
                    {
                        await delay.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        Interlocked.Exchange(ref cancelledFlag, 1);
                        break;
                    }

                    lock (telemetryLock)
                    {
                        observed = windowSamples.Count;
                    }

                    if (observed == 0)
                    {
                        notes.Add($"No telemetry within {silence.TotalMilliseconds:0} ms; the window ended without samples.");
                        break;
                    }
                }

                TimeSpan window = Stopwatch.GetElapsedTime(telemetryStart);
                lock (telemetryLock)
                {
                    telemetry = BuildTelemetry(windowSamples, windowGraph, window, motionRange);
                }
                EmitDiag("telemetry.end", new Dictionary<string, object?> { ["sampleCount"] = telemetry.SampleCount, ["windowMs"] = window.TotalMilliseconds });

                if (invalidTelemetryReports > 0)
                    notes.Add($"{invalidTelemetryReports} telemetry report(s) were rejected by the Report ID/length contract and ignored.");
            }
            else if (midRunDisconnect)
            {
                notes.Add("Telemetry observation skipped: the channel was already disconnected.");
            }
            else if (Volatile.Read(ref cancelledFlag) != 0)
            {
                notes.Add("Telemetry observation skipped: the run was cancelled.");
            }
            else
            {
                notes.Add("Telemetry observation skipped: the channel became unusable (poisoned); no further I/O was attempted.");
            }
        }
        finally
        {
            // Snapshot terminal disconnect state BEFORE the voluntary Dispose below:
            // after Dispose, IsConnected is false on every real channel, so deriving
            // "disconnected" from it after closing would misclassify every successful
            // run (observed on hardware: full success reported as Disconnected).
            // A disconnect latched before this point — event delivered (flag) or not
            // yet dispatched (!IsConnected) — is captured here; the Disconnected
            // event itself remains the primary signal during the run.
            if (!channel.IsConnected)
                Interlocked.Exchange(ref disconnectedFlag, 1);

            // Disconnected stays subscribed through Dispose + physical wait (below):
            // a real disconnect latched/delivered during closing must still set the
            // flag. Only InputReceived is detached here (telemetry phase is over).
            channel.InputReceived -= onInput;

            // Logical close off the caller thread (M-7), then a mandatory bounded physical wait.
            bool disposeReturned = false;
            bool disposeFailed = false;
            try
            {
                await RunBlockingAsync(
                    () =>
                    {
                        // Repeat the terminal-state snapshot immediately before the
                        // voluntary Dispose: catches a disconnect latched after the
                        // finally-entry snapshot whose event is not yet delivered.
                        if (!channel.IsConnected)
                            Interlocked.Exchange(ref disconnectedFlag, 1);
                        channel.Dispose();
                        return true;
                    },
                    _options.PhysicalCloseTimeout,
                    CancellationToken.None).ConfigureAwait(false);
                disposeReturned = true;
            }
            catch (TimeoutException)
            {
                notes.Add($"Dispose did not return within {_options.PhysicalCloseTimeout.TotalMilliseconds:0} ms.");
            }
            catch (Exception ex)
            {
                disposeFailed = true;
                notes.Add($"Dispose failed ({ex.GetType().Name}); physical state is unknown.");
            }

            if (disposeFailed)
            {
                releaseState = ProbeReleaseState.Failed;
            }
            else
            {
                try
                {
                    bool confirmed = disposeReturned
                        && await channel.WaitForPhysicalCloseAsync(
                            _options.PhysicalCloseTimeout,
                            CancellationToken.None).ConfigureAwait(false);
                    releaseState = confirmed ? ProbeReleaseState.Confirmed : ProbeReleaseState.NotConfirmed;
                }
                catch (Exception ex)
                {
                    releaseState = ProbeReleaseState.NotConfirmed;
                    notes.Add($"Physical close wait failed ({ex.GetType().Name}); release is unverified.");
                }
            }

            // M-6: an unconfirmed/failed physical release latches the process-wide
            // write lockout (any later write in this process is refused, any path).
            if (releaseState == ProbeReleaseState.Failed)
                Transport.ProcessWriteLockout.Latch(Transport.WriteLockoutReason.PhysicalReleaseFailed);
            else if (releaseState == ProbeReleaseState.NotConfirmed)
                Transport.ProcessWriteLockout.Latch(Transport.WriteLockoutReason.PhysicalReleaseUnconfirmed);

            if (releaseState == ProbeReleaseState.Failed)
            {
                notes.Add("Physical state is unknown; the device may still be claimed and no re-open may be attempted (R2-05).");
            }
            else if (releaseState == ProbeReleaseState.NotConfirmed)
            {
                notes.Add(
                    $"Physical release was not confirmed within {_options.PhysicalCloseTimeout.TotalMilliseconds:0} ms; " +
                    "the device claim may be retained and no re-open may be attempted (R2-05).");
            }

            if (channel.IsPoisoned)
                poisoned = true;
            // NOTE: no post-Dispose !IsConnected check here — voluntary Dispose makes
            // IsConnected false by design. Disconnect state was snapshotted before
            // Dispose (finally entry + inside the dispose delegate) and via the
            // Disconnected event during the run and closing (handler still attached).
            channel.Disconnected -= onDisconnected;
            // Final classification consults the channel's synchronous disconnect
            // latch, so an event whose delivery raced the unsubscribe above (or is
            // still queued) cannot be lost: the latch was set when the disconnect
            // was latched internally, before any dispatch. Boundary remains the
            // channel contract: a disconnect suppressed after _disposed=true by a
            // voluntary close is superseded by that close and sets no latch.
            if (channel.HasTerminalDisconnect)
                Interlocked.Exchange(ref disconnectedFlag, 1);
            midRunDisconnect = Volatile.Read(ref disconnectedFlag) != 0;
        }

        bool allFeaturesOk = featureReads.Count == FeatureReportOrder.Count
            && featureReads.All(r => r.Status == ProbeStatus.Ok);

        bool cancelled = Volatile.Read(ref cancelledFlag) != 0;
        bool disconnected = Volatile.Read(ref disconnectedFlag) != 0 || midRunDisconnect;

        // H-01: a disconnect or a poisoned channel NEVER counts as a successful diagnostic,
        // even if all feature groups happened to be read before the channel was lost.
        ProbeOutcome outcome =
            releaseState is ProbeReleaseState.NotConfirmed or ProbeReleaseState.Failed ? ProbeOutcome.ReleaseUnconfirmed
            : cancelled ? ProbeOutcome.Cancelled
            : disconnected ? ProbeOutcome.Disconnected
            : poisoned ? ProbeOutcome.Poisoned
            : allFeaturesOk && telemetry is { SampleCount: > 0 } ? ProbeOutcome.Completed
            : allFeaturesOk ? ProbeOutcome.CompletedNoTelemetry
            : ProbeOutcome.Incomplete;

        return Finish(new ProbeReport(
            outcome,
            device,
            summaries,
            featureReads,
            license,
            hardware,
            effect,
            gpio,
            adc,
            telemetry,
            Disconnected: disconnected,
            DisconnectDetail: disconnected ? "channel reported a terminal disconnect" : null,
            Poisoned: poisoned,
            OpenState: ProbeOpenState.Opened,
            ReleaseState: releaseState,
            Notes: notes));
    }

    private static bool IsStrictVendorCandidate(HidDeviceCandidate c)
        => c.VendorId == HidTransportConstants.VendorId
           && c.ProductId == HidTransportConstants.ProductId
           && c.UsagePage == HidTransportConstants.VendorUsagePage
           && c.Usage == HidTransportConstants.VendorUsage
           && c.MaxInputReportLength == HidTransportConstants.ApiBufferLength
           && c.MaxOutputReportLength == HidTransportConstants.ApiBufferLength
           && c.MaxFeatureReportLength == HidTransportConstants.ApiBufferLength;

    private static ProbeDeviceSummary Summarize(HidDeviceCandidate c)
        => new(
            PathFingerprint: Fingerprint(c.DevicePath),
            VendorId: c.VendorId,
            ProductId: c.ProductId,
            UsagePage: c.UsagePage,
            Usage: c.Usage,
            InputReportLength: c.MaxInputReportLength,
            OutputReportLength: c.MaxOutputReportLength,
            FeatureReportLength: c.MaxFeatureReportLength);

    /// <summary>
    /// Irreversible short fingerprint (H-06, L-01): first 4 bytes of SHA-256 as 8 hex chars,
    /// matching the licence diagnostic prefix convention. The raw path never leaves this helper
    /// and the full internal SHA-256 identifiers of <c>LicenseInfo</c> are not shortened.
    /// </summary>
    private static string Fingerprint(string devicePath)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(devicePath));
        return Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
    }

    private static string GroupName(byte reportId) => reportId switch
    {
        FeatureReportParser.FirmwareLicenseReportId => "FirmwareLicense (0x25)",
        FeatureReportParser.HardwareSettingsReportId => "HardwareSettings (0x21)",
        FeatureReportParser.EffectSettingsReportId => "EffectSettings (0x22)",
        FeatureReportParser.GpioSettingsReportId => "GpioSettings (0xA1)",
        FeatureReportParser.AdcSettingsReportId => "AdcSettings (0xA2)",
        _ => $"Report 0x{reportId:X2}",
    };

    private static ProbeFeatureRead Skipped(byte reportId, string detail)
        => new(reportId, GroupName(reportId), ProbeStatus.Skipped, null, detail);

    private static double? ToDegrees(short positionRaw, int? motionRange)
        => motionRange is { } range ? positionRaw * range / 20000.0 : null;

    /// <summary>Application-received sample rate over the given samples; null when fewer than two.</summary>
    private static double? SamplesPerSecond(List<TelemetrySample> samples)
    {
        if (samples.Count < 2)
            return null;
        double seconds = Stopwatch.GetElapsedTime(samples[0].Timestamp, samples[^1].Timestamp).TotalSeconds;
        return seconds > 0 ? (samples.Count - 1) / seconds : null;
    }

    private static void AddGraphSample(List<short> graph, short value)
    {
        graph.Add(value);
        if (graph.Count > TorqueGraphLength)
            graph.RemoveAt(0);
    }

    private static ProbeTelemetrySummary BuildTelemetry(
        List<TelemetrySample> samples,
        List<short> graph,
        TimeSpan window,
        int? motionRange)
    {
        if (samples.Count == 0)
            return new ProbeTelemetrySummary(0, window, null, null, null, null, null, []);

        TelemetrySample last = samples[^1];
        return new ProbeTelemetrySummary(
            SampleCount: samples.Count,
            Window: window,
            SamplesPerSecond: SamplesPerSecond(samples),
            PositionRaw: last.PositionRaw,
            TorqueRaw: last.TorqueRaw,
            TorquePercent: last.TorqueRaw / 100.0,
            PositionDegrees: ToDegrees(last.PositionRaw, motionRange),
            TorqueGraph: graph.ToArray());
    }

    /// <summary>
    /// Runs a blocking operation off the calling thread and awaits it with a finite bound (M-7).
    /// If the bound expires or the wait is cancelled while the operation is still running, the
    /// operation is abandoned but its eventual fault is observed: the continuation reads
    /// <see cref="Task.Exception"/>, which marks the exception as observed and prevents an
    /// unobserved task exception from surfacing later (E4.2). The optional
    /// <paramref name="onLateFault"/> callback is a deterministic test seam; production callers
    /// pass <c>null</c> and observation still happens.
    /// </summary>
    internal static async Task<T> RunBlockingAsync<T>(
        Func<T> operation,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Action<Exception>? onLateFault = null)
    {
        Task<T> task = Task.Run(operation, CancellationToken.None);
        try
        {
            return await task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ObserveLateFault(task, onLateFault);
            throw;
        }
        catch (OperationCanceledException)
        {
            ObserveLateFault(task, onLateFault);
            throw;
        }
    }

    /// <summary>
    /// Attaches an observation continuation to an abandoned task. Reading
    /// <see cref="Task.Exception"/> is what marks a fault as observed; the continuation runs
    /// only if the task eventually faults, so a late failure is never silently lost.
    /// </summary>
    private static void ObserveLateFault(Task task, Action<Exception>? onLateFault)
    {
        _ = task.ContinueWith(
            static (completed, state) =>
            {
                Exception? fault = completed.Exception;
                if (fault is not null && state is Action<Exception> observer)
                    observer(fault);
            },
            onLateFault,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Waits for the abandoned open (bounded) and reflects what actually happened to it:
    /// a late channel is disposed and its physical release is verified, never merely asserted.
    /// If the attempt is still running after the bound, the report says so and the cleanup task
    /// keeps ownership of the CTSs so they are disposed when the attempt finally ends.
    /// </summary>
    private async Task<LateOpenResult> AwaitLateOpenCleanupAsync(
        Task<IFFBeastChannel> openTask,
        CancellationTokenSource linkedOpenCts,
        CancellationTokenSource openCts)
    {
        Task<LateOpenResult> cleanup = CleanupLateOpenAsync(openTask, linkedOpenCts, openCts);
        try
        {
            return await cleanup.WaitAsync(_options.PhysicalCloseTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new LateOpenResult(
                ProbeOpenState.PendingLateOpen,
                ProbeReleaseState.Pending,
                $"The abandoned open attempt was still running {_options.PhysicalCloseTimeout.TotalMilliseconds:0} ms after the bound; " +
                "no channel was handed to the probe and its release is unverified.");
        }
        catch (Exception ex)
        {
            return new LateOpenResult(
                ProbeOpenState.PendingLateOpen,
                ProbeReleaseState.Pending,
                $"The late-open cleanup failed ({ex.GetType().Name}); release is unverified.");
        }
    }

    private async Task<LateOpenResult> CleanupLateOpenAsync(
        Task<IFFBeastChannel> openTask,
        CancellationTokenSource linkedOpenCts,
        CancellationTokenSource openCts)
    {
        try
        {
            IFFBeastChannel channel;
            try
            {
                channel = await openTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The abandoned attempt ended without a channel: its exception is observed here.
                return new LateOpenResult(
                    ProbeOpenState.NotOpened,
                    ProbeReleaseState.NotApplicable,
                    ex is OperationCanceledException
                        ? "The abandoned open observed cancellation and created no channel."
                        : $"The abandoned open failed ({ex.GetType().Name}) and created no channel.");
            }

            bool disposeReturned = false;
            try
            {
                await RunBlockingAsync(
                    () => { channel.Dispose(); return true; },
                    _options.PhysicalCloseTimeout,
                    CancellationToken.None).ConfigureAwait(false);
                disposeReturned = true;
            }
            catch (TimeoutException)
            {
                return new LateOpenResult(
                    ProbeOpenState.NotOpened,
                    ProbeReleaseState.NotConfirmed,
                    $"The late channel's Dispose did not return within {_options.PhysicalCloseTimeout.TotalMilliseconds:0} ms; release is unverified.");
            }
            catch (Exception ex)
            {
                return new LateOpenResult(
                    ProbeOpenState.NotOpened,
                    ProbeReleaseState.Failed,
                    $"The late channel's Dispose failed ({ex.GetType().Name}); physical state is unknown.");
            }

            if (!disposeReturned)
            {
                return new LateOpenResult(
                    ProbeOpenState.NotOpened,
                    ProbeReleaseState.NotConfirmed,
                    "The late channel could not be disposed; release is unverified.");
            }

            try
            {
                bool confirmed = await channel.WaitForPhysicalCloseAsync(
                    _options.PhysicalCloseTimeout,
                    CancellationToken.None).ConfigureAwait(false);
                return confirmed
                    ? new LateOpenResult(
                        ProbeOpenState.NotOpened,
                        ProbeReleaseState.Confirmed,
                        "The late channel was disposed and physical release was confirmed; the probe never used it.")
                    : new LateOpenResult(
                        ProbeOpenState.NotOpened,
                        ProbeReleaseState.NotConfirmed,
                        "The late channel was disposed but physical release was not confirmed within the bound; it may be retained.");
            }
            catch (Exception ex)
            {
                return new LateOpenResult(
                    ProbeOpenState.NotOpened,
                    ProbeReleaseState.NotConfirmed,
                    $"The late channel's physical-close wait failed ({ex.GetType().Name}); release is unverified.");
            }
        }
        finally
        {
            // Dispose the CTSs only after the open attempt has been awaited by this method,
            // so a late transport can never touch an already-disposed token source.
            linkedOpenCts.Dispose();
            openCts.Dispose();
        }
    }

    private static ProbeReport EmptyReport(
        ProbeOutcome outcome,
        IReadOnlyList<ProbeDeviceSummary> candidates,
        ProbeOpenState openState,
        ProbeReleaseState releaseState,
        List<string> notes)
        => new(
            outcome,
            Device: null,
            Candidates: candidates,
            FeatureReads: [],
            License: null,
            Hardware: null,
            Effect: null,
            Gpio: null,
            Adc: null,
            Telemetry: null,
            Disconnected: false,
            DisconnectDetail: null,
            Poisoned: false,
            OpenState: openState,
            ReleaseState: releaseState,
            Notes: notes);

    private readonly record struct TelemetrySample(long Timestamp, short PositionRaw, short TorqueRaw);

    private readonly record struct LateOpenResult(
        ProbeOpenState OpenState,
        ProbeReleaseState ReleaseState,
        string Note);
}
