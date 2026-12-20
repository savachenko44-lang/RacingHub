using System.Buffers.Binary;
using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.HidSharpTransport;

/// <summary>
/// Read-only HidSharp channel, single owner of the stream.
///
/// Lifecycle:
/// Logical close (Dispose, disconnect, poison, device removal) is latched atomically
/// under the same lock that registers operations, so an operation either registers
/// before close (and is tracked to completion, including its gate wait and
/// finally-release) or is rejected. Logical close also suppresses pending telemetry:
/// no queued input report is delivered after the close is latched, while a terminal
/// <see cref="Disconnected"/> notification caused by a real disconnect is preserved.
/// Disposing the channel voluntarily never raises <see cref="Disconnected"/>.
///
/// Physical completion (stream disposed successfully AND reader and all tracked
/// operations finished) is the only signal that releases device ownership and frees
/// the gate/CTS; a throwing or hanging stream.Dispose leaves completion pending and
/// the claim retained (R2-05). Event handler exceptions are swallowed so they can
/// never break internal close/watchdog/ownership transitions. Handlers run on the
/// dispatcher thread (below), so even a blocking handler stalls only that thread.
///
/// GetFeatureReport is a blocking synchronous API: callers must dispatch it off
/// the UI thread. Its total watchdog (gate wait + operation) is bounded by
/// FeatureTimeoutMs; exceeding it poisons the channel. Cancellation of queued work
/// is honoured; cancelling a physical HID operation is never claimed.
///
/// External events are delivered by a dedicated dispatcher thread from a bounded
/// queue (128, telemetry drop-oldest), so handler behaviour can never stall the
/// reader loop, a watchdog return, or physical release. A handler that is already
/// running cannot be cancelled - it can only block its own dispatcher thread.
/// </summary>
public sealed class HidSharpChannel : IFFBeastChannel
{
    private readonly IHidSharpStreamHandle _stream;
    private readonly HidSharpTransportOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _physicalClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _opsLock = new();
    private readonly HashSet<Task> _activeOps = [];
    private readonly TaskCompletionSource _dispatcherCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<PendingEvent> _eventQueue = [];
    private readonly object _eventLock = new();
    private volatile bool _dispatcherStop;
    private int _disconnectState; // 0=none, 1=pending, 2=delivered (guarded by _eventLock)
    private volatile bool _logicalClosedVolatile;
    private const int EventQueueCapacity = 128;
    private const int ReaderBackoffMs = 10;
    private sealed record PendingEvent(byte[]? Buffer, Guid Generation, bool IsDisconnect);
    /// <summary>Reader completion signal, created before the reader can ever start (no assignment race).</summary>
    private readonly TaskCompletionSource _readerCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _readerStarted;
    private bool _logicalClosed;
    private Task[] _opsAtClose = [];
    private volatile bool _disposed;
    private volatile bool _connected = true;
    private volatile bool _poisoned;
    private volatile bool _physicalReleaseFailed;
    private int _disposeStarted;
    private int _physicalReleaseStarted;
    private int _physicalReleaseFailureRaised;
    private int _physicalReleaseStallRaised;
    private int _disconnectRaised;
    // Feature-priority signaling (S2): number of feature calls currently waiting for
    // the gate, guarded by _featureWaitLock. The event is reset on 0->1 and set on 1->0
    // under the same lock, so the reader's check-then-wait cannot lose a wakeup. The
    // reader parks on this event BEFORE acquiring the gate while any feature waits,
    // which deterministically prevents gate barging/starvation at high telemetry rates.
    private readonly object _featureWaitLock = new();
    private int _featureGateWaiters;
    private readonly ManualResetEventSlim _noFeatureGateWaiters = new(true);
    private readonly FFBeast.Core.Diagnostics.IProbeDiagnosticSink? _diag;
    private string? _disconnectSource;

    internal HidSharpChannel(IHidSharpStreamHandle stream, HidDeviceCandidate candidate, HidSharpTransportOptions? options = null)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        Candidate = candidate ?? throw new ArgumentNullException(nameof(candidate));
        _options = options ?? new HidSharpTransportOptions();
        _options.Validate();
        _diag = _options.DiagnosticSink;
        _stream.ReadTimeout = _options.TelemetryReadTimeoutMs;
        _stream.Closed += OnStreamClosed;
        SessionGeneration = Guid.NewGuid();
        var dispatcher = new Thread(DispatchLoop) { IsBackground = true, Name = "FFBeastChannelEvents" };
        dispatcher.Start();
        // Reader is intentionally NOT started here: the transport subscribes to
        // PhysicalClosed (claim release) and the device-list watcher first, then calls
        // StartReader, so an immediate disconnect cannot complete physical release unnoticed.
    }

    /// <summary>
    /// Starts the reader loop exactly once, completing the pre-registered completion
    /// signal when it ends. Called by the transport after subscribing to PhysicalClosed.
    /// On an already logically closed channel the reader never starts and the signal
    /// completes immediately.
    /// </summary>
    internal void StartReader()
    {
        if (Interlocked.Exchange(ref _readerStarted, 1) != 0)
            return;
        if (_logicalClosedVolatile || _disposed || !_connected)
        {
            _readerCompletion.TrySetResult();
            return;
        }
        try
        {
            Task.Run(() =>
            {
                try { RunReaderLoop(); }
                finally { _readerCompletion.TrySetResult(); }
            });
        }
        catch
        {
            _readerCompletion.TrySetResult();
            throw;
        }
    }

    public HidDeviceCandidate Candidate { get; }
    public Guid SessionGeneration { get; }
    public bool IsConnected => _connected && !_disposed;
    public bool IsPoisoned => _poisoned;
    public bool PhysicalReleaseFailed => _physicalReleaseFailed;
    /// <summary>Synchronous terminal-disconnect latch: set in <see cref="OnDisconnected"/> before the event is queued for dispatch; voluntary Dispose never sets it.</summary>
    public bool HasTerminalDisconnect => Volatile.Read(ref _disconnectRaised) != 0;
    public Task PhysicalCloseCompletion => _physicalClosed.Task;

    /// <summary>
    /// Completion signal for the dispatcher thread only (diagnostics/tests).
    /// It plays no role in physical release or device ownership: those are governed
    /// solely by <see cref="PhysicalCloseCompletion"/>. On a failed physical release the
    /// dispatcher is still stopped (nothing can be delivered after logical close).
    /// </summary>
    internal Task DispatcherCompletion => _dispatcherCompletion.Task;

    /// <summary>Raised only on confirmed physical completion (stream disposed + all tracked operations finished).</summary>
    internal event EventHandler? PhysicalClosed;

    /// <summary>
    /// Raised when physical release failed (dispose threw); the claim is retained and
    /// PhysicalCloseCompletion never completes. Used to release auxiliary subscriptions.
    /// </summary>
    internal event EventHandler? PhysicalReleaseFailure;

    public event EventHandler<HidInputReportEventArgs>? InputReceived;
    public event EventHandler? Disconnected;

    /// <summary>
    /// Called by the transport's device-list watcher when the device path disappears.
    /// No automatic reconnect is performed; the session sees a normal disconnect.
    /// </summary>
    internal void NotifyDeviceMissing()
    {
        if (_disposed) return;
        OnDisconnected("device_list.missing_path");
    }

    public byte[] GetFeatureReport(byte reportId)
    {
        ThrowIfUnavailable();
        TaskCompletionSource operation = RegisterOperation();
        bool gateHeld = false;
        bool watchdogExpired = false;
        // B3: set only for our own discard paths (physical op already completed, or
        // physical op never began because disconnect latched while waiting for the
        // gate). A stream-thrown InvalidOperationException never sets this.
        bool suppressPoisonClassification = false;
        bool discardPhysicalCompleted = false;
        Task? innerTask = null;
        try
        {
            long deadline = Environment.TickCount64 + _options.FeatureTimeoutMs;
            RegisterFeatureGateWaiter();
            bool gateAcquired;
            try
            {
                gateAcquired = _gate.Wait(Remaining(deadline), _shutdown.Token);
            }
            catch
            {
                UnregisterFeatureGateWaiter();
                throw;
            }
            UnregisterFeatureGateWaiter();
            if (!gateAcquired)
            {
                watchdogExpired = true;
                EmitDiag("feature.timeout", new System.Collections.Generic.Dictionary<string, object?> { ["reportId"] = reportId, ["phase"] = "gate_wait", ["timeoutMs"] = _options.FeatureTimeoutMs, ["watchdogExpired"] = true });
                Poison("feature.watchdog.gate_wait");
                throw new TimeoutException(
                    $"Feature report 0x{reportId:X2}: gate not acquired within {_options.FeatureTimeoutMs} ms (reader suspected hung; watchdog expired); channel poisoned.");
            }
            gateHeld = true;
            try
            {
                try { ThrowIfUnavailable(); }
                catch (InvalidOperationException) when (!_poisoned && !_disposed)
                {
                    // Disconnect latched by another source while waiting for the gate;
                    // no physical operation began, so this is not a hung-operation
                    // signal and must not poison (B3).
                    suppressPoisonClassification = true;
                    throw;
                }
                byte[] buffer = new byte[VendorRules.ExpectedApiBufferLength];
                buffer[0] = reportId;
                if (_diag is not null) EmitDiag("feature.physical.begin", new System.Collections.Generic.Dictionary<string, object?> { ["reportId"] = reportId });
                Task task = Task.Run(() => _stream.GetFeature(buffer.AsSpan()));
                innerTask = task;
                if (!task.Wait(Remaining(deadline)))
                {
                    watchdogExpired = true;
                    EmitDiag("feature.timeout", new System.Collections.Generic.Dictionary<string, object?> { ["reportId"] = reportId, ["phase"] = "physical_wait", ["timeoutMs"] = _options.FeatureTimeoutMs, ["watchdogExpired"] = true });
                    Poison("feature.watchdog.physical_wait");
                    throw new TimeoutException(
                        $"Feature report 0x{reportId:X2} did not complete within {_options.FeatureTimeoutMs} ms (watchdog expired); channel poisoned.");
                }
                task.GetAwaiter().GetResult();
                if (_diag is not null) EmitDiag("feature.physical.end", new System.Collections.Generic.Dictionary<string, object?> { ["reportId"] = reportId, ["connected"] = _connected, ["poisoned"] = _poisoned, ["disposed"] = _disposed });
                if (_disposed || _poisoned || !_connected)
                {
                    EmitDiag("feature.postcheck.discarded_disconnected", new System.Collections.Generic.Dictionary<string, object?> { ["reportId"] = reportId, ["connected"] = _connected, ["poisoned"] = _poisoned, ["disposed"] = _disposed, ["disconnectSource"] = _disconnectSource ?? string.Empty });
                    // B3: the physical operation completed successfully above; the
                    // disconnect came from another source (e.g. reader fault, device
                    // missing). Discarding the result is not evidence of a hung
                    // physical operation, so it must not additionally poison.
                    suppressPoisonClassification = true;
                    discardPhysicalCompleted = true;
                    throw new InvalidOperationException("Channel disconnected or was closed during the feature operation; result discarded.");
                }
                if (buffer[0] != reportId)
                {
                    EmitDiag("feature.report_id_mismatch", new System.Collections.Generic.Dictionary<string, object?> { ["reportId"] = reportId, ["actualReportId"] = buffer[0], ["expectedReportId"] = reportId });
                    OnDisconnected("feature.report_id_mismatch");
                    throw new InvalidDataException(
                        $"Feature report 0x{reportId:X2}: device returned Report ID 0x{buffer[0]:X2}; protocol error, result rejected.");
                }
                return buffer;
            }
            catch (TimeoutException ex)
            {
                // Our own watchdog expiry already poisoned (and scheduled physical release).
                // A physical TimeoutException from the stream is a disconnect-class fault.
                if (!watchdogExpired)
                    ClassifyFeatureFault(ex);
                throw;
            }
            catch (Exception ex)
            {
                Exception actual = ex is AggregateException agg && agg.InnerException is not null ? agg.InnerException : ex;
                if (suppressPoisonClassification)
                {
                    EmitDiag("feature.discarded.no_poison", new System.Collections.Generic.Dictionary<string, object?>
                    {
                        ["reportId"] = reportId,
                        ["disconnectSource"] = _disconnectSource ?? "unknown",
                        ["physicalCompleted"] = discardPhysicalCompleted,
                        ["connected"] = _connected,
                        ["poisoned"] = _poisoned,
                        ["disposed"] = _disposed,
                    });
                }
                else
                {
                    ClassifyFeatureFault(actual);
                }
                if (_disposed && actual is ObjectDisposedException or IOException)
                    throw new InvalidOperationException("Channel was closed during the feature operation.", actual);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(actual).Throw();
                throw; // unreachable
            }
        }
        finally
        {
            if (gateHeld)
            {
                try { _gate.Release(); } catch (ObjectDisposedException) { /* gate disposed only after all ops finish; defensive */ }
            }
            // The registered operation completes only when the inner physical task has
            // finished too - a timed-out caller must not unregister a still-running
            // physical operation (a write must never start while the old one is unconfirmed).
            if (innerTask is null || innerTask.IsCompleted)
                CompleteOperation(operation);
            else
                _ = innerTask.ContinueWith(_ => CompleteOperation(operation), TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Protected generic output-report send (E6-0): only the 65-byte 0xA3/0x14 shape is
    /// accepted. Admission is atomic at send time: the write-lockout scope is entered
    /// under the gate and held across the physical write, so a latch racing the send
    /// either strictly precedes admission (rejected, nothing sent) or follows an
    /// already-admitted command (later writers are blocked). Gate wait reuses the
    /// feature-priority signaling; physical completion is watchdog-bounded and the
    /// operation is tracked for physical release exactly like a feature read.
    /// No retry is ever performed here.
    /// </summary>
    public void SendOutputReport(ReadOnlySpan<byte> apiBuffer, WriteAuthorization? authorization = null)
    {
        if (apiBuffer.Length != VendorRules.ExpectedApiBufferLength || apiBuffer[0] != 0xA3 || apiBuffer[1] != 0x14)
            throw new ReportRefusedException("Only 65-byte generic output reports (Report ID 0xA3, subcommand 0x14) are supported.");
        (FieldId authorizedField, int authorizedIndex, long authorizedValue) = ValidateAuthorizedWrite(apiBuffer, authorization);
        if (authorization is null
            || !authorization.TryConsumeFor(this, authorizedField, authorizedIndex, authorizedValue))
        {
            // C-01: the physical path refuses unauthenticated/replayed sends even for
            // values inside the first-trial gate. Nothing reaches the stream.
            throw new InvalidOperationException(
                "A valid, unconsumed, channel-bound write authorization from SettingsWriteSession is required to send.");
        }

        ThrowIfUnavailable();
        TaskCompletionSource operation = RegisterOperation();
        bool gateHeld = false;
        bool watchdogExpired = false;
        bool suppressPoisonClassification = false;
        bool discardPhysicalCompleted = false;
        Task? innerTask = null;
        byte[] copy = apiBuffer.ToArray();
        try
        {
            long deadline = Environment.TickCount64 + _options.FeatureTimeoutMs;
            RegisterFeatureGateWaiter();
            bool gateAcquired;
            try
            {
                gateAcquired = _gate.Wait(Remaining(deadline), _shutdown.Token);
            }
            catch
            {
                UnregisterFeatureGateWaiter();
                throw;
            }
            UnregisterFeatureGateWaiter();
            if (!gateAcquired)
            {
                watchdogExpired = true;
                EmitDiag("write.timeout", new System.Collections.Generic.Dictionary<string, object?> { ["reportId"] = 0xA3, ["phase"] = "gate_wait", ["timeoutMs"] = _options.FeatureTimeoutMs, ["watchdogExpired"] = true });
                Poison("write.watchdog.gate_wait");
                throw new TimeoutException(
                    $"Output report 0xA3: gate not acquired within {_options.FeatureTimeoutMs} ms (watchdog expired); channel poisoned.");
            }
            gateHeld = true;
            try
            {
                try { ThrowIfUnavailable(); }
                catch (InvalidOperationException) when (!_poisoned && !_disposed)
                {
                    suppressPoisonClassification = true;
                    throw;
                }

                using var writeScope = ProcessWriteLockout.EnterWriteScope();
                if (_diag is not null) EmitDiag("write.physical.begin", new System.Collections.Generic.Dictionary<string, object?> { ["reportId"] = 0xA3 });
                Task task = Task.Run(() => _stream.Write(copy.AsSpan()));
                innerTask = task;
                if (!task.Wait(Remaining(deadline)))
                {
                    watchdogExpired = true;
                    // H-01: the physical send may still be in flight after this call
                    // returns and its scope is disposed. Latch the process-wide
                    // lockout immediately, before any late completion can be observed,
                    // so no other channel/instance can write in the indeterminate state.
                    ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseUnconfirmed);
                    EmitDiag("write.timeout", new System.Collections.Generic.Dictionary<string, object?> { ["reportId"] = 0xA3, ["phase"] = "physical_wait", ["timeoutMs"] = _options.FeatureTimeoutMs, ["watchdogExpired"] = true });
                    Poison("write.watchdog.physical_wait");
                    throw new TimeoutException(
                        $"Output report 0xA3 did not complete within {_options.FeatureTimeoutMs} ms (watchdog expired); channel poisoned.");
                }
                task.GetAwaiter().GetResult();
                if (_diag is not null) EmitDiag("write.physical.end", new System.Collections.Generic.Dictionary<string, object?> { ["connected"] = _connected, ["poisoned"] = _poisoned, ["disposed"] = _disposed, ["reportId"] = 0xA3 });
                if (_disposed || _poisoned || !_connected)
                {
                    EmitDiag("write.postcheck.discarded_disconnected", new System.Collections.Generic.Dictionary<string, object?> { ["reportId"] = 0xA3, ["connected"] = _connected, ["poisoned"] = _poisoned, ["disposed"] = _disposed, ["disconnectSource"] = _disconnectSource ?? string.Empty });
                    suppressPoisonClassification = true;
                    discardPhysicalCompleted = true;
                    throw new InvalidOperationException("Channel disconnected or was closed during the write operation; outcome unknown, result not confirmed.");
                }
            }
            catch (WriteLockoutException)
            {
                // Admission refused before any physical send; not a channel fault.
                throw;
            }
            catch (TimeoutException ex)
            {
                if (!watchdogExpired)
                    ClassifyWriteFault(ex);
                throw;
            }
            catch (Exception ex)
            {
                Exception actual = ex is AggregateException agg && agg.InnerException is not null ? agg.InnerException : ex;
                if (suppressPoisonClassification)
                {
                    EmitDiag("write.discarded.no_poison", new System.Collections.Generic.Dictionary<string, object?>
                    {
                        ["reportId"] = 0xA3,
                        ["disconnectSource"] = _disconnectSource ?? "unknown",
                        ["physicalCompleted"] = discardPhysicalCompleted,
                        ["connected"] = _connected,
                        ["poisoned"] = _poisoned,
                        ["disposed"] = _disposed,
                    });
                }
                else
                {
                    ClassifyWriteFault(actual);
                }
                if (_disposed && actual is ObjectDisposedException or IOException)
                    throw new InvalidOperationException("Channel was closed during the write operation.", actual);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(actual).Throw();
                throw; // unreachable
            }
        }
        finally
        {
            if (gateHeld)
            {
                try { _gate.Release(); } catch (ObjectDisposedException) { /* gate disposed only after all ops finish; defensive */ }
            }
            if (innerTask is null || innerTask.IsCompleted)
                CompleteOperation(operation);
            else
                _ = innerTask.ContinueWith(_ => CompleteOperation(operation), TaskScheduler.Default);
        }
    }

    /// <summary>
    /// C-01/M-01 hard gate at the physical boundary: a direct SendOutputReport call
    /// cannot bypass the Core writer's policy, because the channel itself decodes
    /// the generic report, refuses unknown/DenyAlways/semantically-invalid writes,
    /// and requires the one-time channel-bound authorization minted by the writer
    /// after its proof/stale/confirmation guards (E8.5.1 generalized gate; the
    /// former first-trial field whitelist was replaced by authorization-bound
    /// admission, with direction pairing enforced by the writer's guards).
    /// </summary>
    /// <summary>
    /// Protected Save send (E7b-0): only the exact 65-byte 0xA3/0x02 zero-payload shape
    /// and a valid one-time <see cref="SaveAuthorization"/> bound to this channel, its
    /// connection generation and the expected persisted set (legacy Static-only
    /// binding 2 or 3 remains accepted) may reach the device. Gate,
    /// lockout scope, watchdog and operation tracking mirror the setting-write path.
    /// A disconnect observed after the physical send has completed is the EXPECTED save
    /// path (the controller may reboot, or the owner power-cycles it next): the send is
    /// reported physically complete; persistence is verified by a later capture in a new
    /// invocation, never assumed here. A fault or watchdog during the physical send is
    /// undefined and latches the process lockout immediately.
    /// </summary>
    public void SendSaveReport(ReadOnlySpan<byte> apiBuffer, SaveAuthorization? authorization = null)
    {
        if (apiBuffer.Length != VendorRules.ExpectedApiBufferLength || apiBuffer[0] != 0xA3 || apiBuffer[1] != 0x02
            || apiBuffer[2..].ToArray().Any(b => b != 0))
        {
            throw new ReportRefusedException("Only the exact 65-byte Save report (Report ID 0xA3, subcommand 0x02, zero payload) is supported.");
        }
        bool authorized = authorization is not null
            && (authorization.ExpectedSetHash.Length > 0
                ? authorization.TryConsumeForSaveSet(this, authorization.ExpectedSetHash)
                : authorization.ExpectedStaticDampening is (2 or 3)
                    && authorization.TryConsumeForSave(this, authorization.ExpectedStaticDampening));
        if (!authorized)
        {
            throw new InvalidOperationException(
                "A valid, unconsumed, channel-bound Save authorization from the save session is required to send.");
        }

        SendGenericPhysical(apiBuffer, "save", "Save");
    }

    /// <summary>Shared physical send for Save/Reboot/Center generic reports (E8.5.1): gate, lockout scope, watchdog and tracking identical for all; a disconnect after physical completion is the expected path and is never claimed as persistence here.</summary>
    private void SendGenericPhysical(ReadOnlySpan<byte> apiBuffer, string diagPrefix, string diagLabel)
    {
        ThrowIfUnavailable();
        TaskCompletionSource operation = RegisterOperation();
        bool gateHeld = false;
        bool watchdogExpired = false;
        bool suppressPoisonClassification = false;
        Task? innerTask = null;
        byte[] copy = apiBuffer.ToArray();
        try
        {
            long deadline = Environment.TickCount64 + _options.FeatureTimeoutMs;
            RegisterFeatureGateWaiter();
            bool gateAcquired;
            try
            {
                gateAcquired = _gate.Wait(Remaining(deadline), _shutdown.Token);
            }
            catch
            {
                UnregisterFeatureGateWaiter();
                throw;
            }
            UnregisterFeatureGateWaiter();
            if (!gateAcquired)
            {
                watchdogExpired = true;
                EmitDiag("write.timeout", new System.Collections.Generic.Dictionary<string, object?> { ["reportId"] = 0xA3, ["phase"] = "gate_wait", ["timeoutMs"] = _options.FeatureTimeoutMs, ["watchdogExpired"] = true });
                Poison("write.watchdog.gate_wait");
                throw new TimeoutException(
                    diagLabel + " report 0xA3: gate not acquired within " + _options.FeatureTimeoutMs + " ms (watchdog expired); channel poisoned.");
            }
            gateHeld = true;
            try
            {
                try { ThrowIfUnavailable(); }
                catch (InvalidOperationException) when (!_poisoned && !_disposed)
                {
                    suppressPoisonClassification = true;
                    throw;
                }

                using var writeScope = ProcessWriteLockout.EnterWriteScope();
                if (_diag is not null) EmitDiag(diagPrefix + ".physical.begin", new System.Collections.Generic.Dictionary<string, object?> { ["reportId"] = 0xA3 });
                Task task = Task.Run(() => _stream.Write(copy.AsSpan()));
                innerTask = task;
                if (!task.Wait(Remaining(deadline)))
                {
                    watchdogExpired = true;
                    ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseUnconfirmed);
                    EmitDiag("write.timeout", new System.Collections.Generic.Dictionary<string, object?> { ["reportId"] = 0xA3, ["phase"] = "physical_wait", ["timeoutMs"] = _options.FeatureTimeoutMs, ["watchdogExpired"] = true });
                    Poison("write.watchdog.physical_wait");
                    throw new TimeoutException(
                        $"Save report 0xA3 did not complete within {_options.FeatureTimeoutMs} ms (watchdog expired); channel poisoned.");
                }
                task.GetAwaiter().GetResult();
                if (_diag is not null) EmitDiag(diagPrefix + ".physical.end", new System.Collections.Generic.Dictionary<string, object?> { ["connected"] = _connected, ["poisoned"] = _poisoned, ["disposed"] = _disposed, ["reportId"] = 0xA3 });
                if (_disposed || _poisoned || !_connected)
                {
                    // Physical send completed: a disconnect now is the expected save path
                    // (controller restart or owner power-cycle). Persistence is NOT
                    // claimed here; the caller verifies it after the next power-on.
                    EmitDiag(diagPrefix + ".expected_disconnect", new System.Collections.Generic.Dictionary<string, object?>
                    {
                        ["reportId"] = 0xA3,
                        ["disconnectSource"] = _disconnectSource ?? "unknown",
                        ["physicalCompleted"] = true,
                        ["connected"] = _connected,
                        ["poisoned"] = _poisoned,
                        ["disposed"] = _disposed,
                    });
                }
            }
            catch (WriteLockoutException)
            {
                throw;
            }
            catch (TimeoutException ex)
            {
                if (!watchdogExpired)
                    ClassifyWriteFault(ex);
                throw;
            }
            catch (Exception ex)
            {
                Exception actual = ex is AggregateException agg && agg.InnerException is not null ? agg.InnerException : ex;
                if (suppressPoisonClassification)
                {
                    EmitDiag("write.discarded.no_poison", new System.Collections.Generic.Dictionary<string, object?>
                    {
                        ["reportId"] = 0xA3,
                        ["disconnectSource"] = _disconnectSource ?? "unknown",
                        ["physicalCompleted"] = false,
                        ["connected"] = _connected,
                        ["poisoned"] = _poisoned,
                        ["disposed"] = _disposed,
                    });
                }
                else
                {
                    ClassifyWriteFault(actual);
                }
                if (_disposed && actual is ObjectDisposedException or IOException)
                    throw new InvalidOperationException("Channel was closed during the " + diagLabel + " operation.", actual);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(actual).Throw();
                throw; // unreachable
            }
        }
        finally
        {
            if (gateHeld)
            {
                try { _gate.Release(); } catch (ObjectDisposedException) { /* gate disposed only after all ops finish; defensive */ }
            }
            if (innerTask is null || innerTask.IsCompleted)
                CompleteOperation(operation);
            else
                _ = innerTask.ContinueWith(_ => CompleteOperation(operation), TaskScheduler.Default);
        }
    }

    /// <summary>Protected generic command send (E8.5.1): only the exact 65-byte 0xA3 shape with
    /// subcommand 0x01 (Reboot), 0x03 (DFU) or 0x04 (Reset Center) and zero payload, plus a valid
    /// one-time <see cref="GenericCommandAuthorization"/> bound to this channel, its
    /// connection generation and the exact command byte, may reach the device.
    /// </summary>
    public void SendGenericCommandReport(ReadOnlySpan<byte> apiBuffer, GenericCommandAuthorization? authorization = null)
    {
        if (apiBuffer.Length != VendorRules.ExpectedApiBufferLength || apiBuffer[0] != 0xA3
            || apiBuffer[1] is not (0x01 or 0x03 or 0x04) || apiBuffer[2..].ToArray().Any(b => b != 0))
        {
            throw new ReportRefusedException("Only the exact 65-byte generic command report (0xA3, subcommand 0x01, 0x03 or 0x04, zero payload) is supported.");
        }
        if (authorization is null || !authorization.TryConsumeForCommand(this, apiBuffer[1]))
        {
            throw new InvalidOperationException(
                "A valid, unconsumed, channel- and generation-bound generic command authorization from the settings writer is required to send.");
        }

        (string kind, string label) = apiBuffer[1] switch
        {
            0x01 => ("reboot", "Reboot"),
            0x03 => ("dfu", "DFU"),
            _ => ("center", "Center"),
        };
        SendGenericPhysical(apiBuffer, kind, label);
    }


    /// <summary>
    /// Decodes and boundary-validates an authorized write (E8.5.1 generalized gate):
    /// the field must exist, must not be DenyAlways, and the decoded value must be
    /// semantically valid for that field/index. Admission (proof/trial) is enforced
    /// by the Core writer before minting the one-time authorization; this boundary
    /// independently refuses undecodable, unknown-field, DenyAlways or semantically
    /// invalid reports before anything reaches the stream.
    /// </summary>
    private static (FieldId Field, int Index, long Value) ValidateAuthorizedWrite(
        ReadOnlySpan<byte> apiBuffer, WriteAuthorization? authorization)
    {
        byte wireId = apiBuffer[2];
        int index = apiBuffer[3];
        if (!FieldCatalog.TryGetByWireId(wireId, out FieldDescriptor? field) || field is null)
            throw new ReportRefusedException($"Unknown setting field wire ID {wireId}; write refused.");
        long value = field.WireType switch
        {
            WireType.UInt8 => apiBuffer[4],
            WireType.Int8 => (sbyte)apiBuffer[4],
            _ => BinaryPrimitives.ReadUInt16LittleEndian(apiBuffer.Slice(4, 2)),
        };
        // F-5: bytes after the encoded value must be zero (the Core encoder
        // zero-fills the 65-byte buffer); a nonzero tail is refused before send.
        int valueWidth = field.WireType == WireType.UInt16 ? 2 : 1;
        for (int i = 4 + valueWidth; i < apiBuffer.Length; i++)
        {
            if (apiBuffer[i] != 0)
            {
                throw new ReportRefusedException(
                    $"Field {field.Name} report has a nonzero trailing byte at offset {i}; write refused.");
            }
        }
        if (field.License == LicenseRequirement.DenyAlways)
        {
            // E8.5.3 Light L-D scoped exception: only the write-only ResetCenterOnZ0
            // alias trial (idx 0, values 0/1) with a Core-minted trial admission may
            // cross this boundary. Every other DenyAlways write stays refused here;
            // production policy (FirmwareCompatibility) still denies field 41.
            bool resetCenterTrial = field.Id == FieldId.ResetCenterOnZ0 && index == 0
                && value is 0 or 1 && authorization?.IsTrialAdmission == true;
            if (!resetCenterTrial)
            {
                throw new ReportRefusedException(
                    $"Field {field.Name} (wire {wireId}, index {index}, value {value}) is excluded from writing; write refused.");
            }
        }
        // E8.5.2-fix2 (+E8.6): fields with a confirmed catalog semantic range (or
        // allowed values) are always validated semantically. Fields whose catalog
        // range is Unknown are admitted at this boundary only with a trial
        // admission or a product-admitted value minted by the Core writer (wire
        // validation still applies); a self-computed hash or plain token never suffices.
        bool hasSemantic = field.Semantic is not null || !field.AllowedValues.IsDefaultOrEmpty;
        if (!hasSemantic && authorization?.IsTrialAdmission != true && authorization?.IsAdmittedValue != true)
        {
            throw new ReportRefusedException(
                $"Field {field.Name} (wire {wireId}, index {index}, value {value}) has no confirmed semantic range and no trial admission; write refused.");
        }
        try
        {
            // Fix6-fix4: a Core-minted trial admission for an exact trial
            // transition bypasses a non-Documented catalog editing range
            // (wire validation still applies), mirroring the writer's trial
            // confinement; Documented-confirmed ranges are always validated
            // semantically, trial token or not. The one-time trial token
            // cannot be self-computed.
            bool trialBypass = authorization?.IsTrialAdmission == true
                && !field.HasConfirmedSemanticRange;
            if (hasSemantic && !trialBypass)
            {
                field.ValidateSemanticValue(index, value);
            }
            else
            {
                field.ValidateWireValue(index, value);
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
        {
            throw new ReportRefusedException($"{field.Name} value {value} is semantically invalid; write refused.");
        }
        return (field.Id, index, value);
    }

    private void ClassifyWriteFault(Exception actual)
    {
        // Undefined physical outcome (partial/failed send): latch the process-wide
        // lockout in the transport layer itself, regardless of the calling session.
        ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseUnconfirmed);
        if (_disposed)
            return;
        var classifiedFields = new System.Collections.Generic.Dictionary<string, object?>(
            FFBeast.Core.Diagnostics.ProbeDiagnosticLog.ExceptionFields(actual, watchdogExpired: false, exceptionSite: "write.physical"));
        classifiedFields["connected"] = _connected;
        classifiedFields["poisoned"] = _poisoned;
        classifiedFields["disposed"] = _disposed;
        EmitDiag("write.exception.classified", classifiedFields);
        switch (actual)
        {
            case IOException:
                OnDisconnected("write.physical_fault.io");
                break;
            case TimeoutException:
                OnDisconnected("write.physical_fault.timeout");
                break;
            case ObjectDisposedException:
                OnDisconnected("write.physical_fault.object_disposed");
                break;
            default:
                Poison("write.physical_fault.default_poison");
                break;
        }
    }

    private void ClassifyFeatureFault(Exception actual)
    {
        if (_disposed)
            return; // deliberate close in progress: no fault classification, no spurious notification
        var classifiedFields = new System.Collections.Generic.Dictionary<string, object?>(
            FFBeast.Core.Diagnostics.ProbeDiagnosticLog.ExceptionFields(actual, watchdogExpired: false, exceptionSite: "feature.physical"));
        classifiedFields["connected"] = _connected;
        classifiedFields["poisoned"] = _poisoned;
        classifiedFields["disposed"] = _disposed;
        EmitDiag("feature.exception.classified", classifiedFields);
        switch (actual)
        {
            case IOException:
                OnDisconnected("feature.physical_fault.io");
                break;
            // A TimeoutException thrown by the physical operation itself is a
            // disconnect-class fault, NOT our watchdog expiry (which poisons).
            case TimeoutException:
                OnDisconnected("feature.physical_fault.timeout");
                break;
            case ObjectDisposedException:
                OnDisconnected("feature.physical_fault.object_disposed");
                break;
            default:
                Poison("feature.physical_fault.default_poison");
                break;
        }
    }

    private TaskCompletionSource RegisterOperation()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_opsLock)
        {
            if (_logicalClosed)
                throw new InvalidOperationException("Channel is closing or closed; operation registration rejected.");
            _activeOps.Add(tcs.Task);
        }
        return tcs;
    }

    private void CompleteOperation(TaskCompletionSource operation)
    {
        lock (_opsLock)
            _activeOps.Remove(operation.Task);
        operation.TrySetResult();
    }

    /// <summary>Atomically latches logical close against operation registration; snapshots tracked ops once and drops pending telemetry.</summary>
    private void BeginLogicalClose()
    {
        bool becameClosed = false;
        lock (_opsLock)
        {
            if (_logicalClosed) return;
            _logicalClosed = true;
            _logicalClosedVolatile = true;
            _opsAtClose = [.. _activeOps];
            becameClosed = true;
        }
        if (becameClosed)
        {
            DropPendingInputs();
            // E21.2 D-14: a channel logically closed before StartReader must
            // not keep physical release pending on a reader that never starts.
            if (Volatile.Read(ref _readerStarted) == 0)
                _readerCompletion.TrySetResult();
        }
    }

    private void DropPendingInputs()
    {
        lock (_eventLock)
            _eventQueue.RemoveAll(e => !e.IsDisconnect);
    }

    private void RegisterFeatureGateWaiter()
    {
        lock (_featureWaitLock)
        {
            _featureGateWaiters++;
            if (_featureGateWaiters == 1)
                _noFeatureGateWaiters.Reset();
        }
    }

    private void UnregisterFeatureGateWaiter()
    {
        lock (_featureWaitLock)
        {
            if (_featureGateWaiters > 0)
                _featureGateWaiters--;
            if (_featureGateWaiters == 0)
                _noFeatureGateWaiters.Set();
        }
    }

    /// <summary>
    /// Parks the reader (holding no gate) while any feature call waits for the gate.
    /// Wakes when the waiter count reaches zero or shutdown is cancelled. The reader
    /// re-checks the count under the same lock that mutates it, so no wakeup is lost.
    /// </summary>
    private void WaitForFeatureGateClear()
    {
        while (true)
        {
            lock (_featureWaitLock)
            {
                if (_featureGateWaiters == 0)
                    return;
            }
            _noFeatureGateWaiters.Wait(_shutdown.Token);
        }
    }

    private void RunReaderLoop()
    {
        byte[] buffer = new byte[VendorRules.ExpectedApiBufferLength];
        // Bounded evidence for the first successful reads only (no payload): proves on
        // hardware that an exact-size request returns one 65-byte report per Read.
        // Capped at 5 events per reader session, so steady telemetry cannot flood the log.
        int successfulReadsLogged = 0;
        while (!_shutdown.IsCancellationRequested && !_disposed && !_poisoned && _connected && !_logicalClosedVolatile)
        {
            int n;
            try
            {
                // S2: yield to a waiting feature call BEFORE touching the gate. Without
                // this, at high telemetry rates the reader releases and immediately
                // re-acquires the count (barging) and the feature waiter starves past
                // its watchdog (observed in C-P2 repeat: gate_wait timeout, no
                // feature.physical.begin). Parking here holds no gate/lock, so feature
                // acquisition, disconnect and physical release cannot deadlock on it.
                WaitForFeatureGateClear();
                _gate.Wait(_shutdown.Token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            if (_logicalClosedVolatile || _disposed || _poisoned)
            {
                // Logical close began while waiting for the gate: never start a new
                // physical read after close.
                _gate.Release();
                break;
            }
            try
            {
                n = _stream.Read(buffer.AsSpan());
            }
            catch (TimeoutException)
            {
                // Documented HidSharp ReadTimeout outcome on some platforms. No data is
                // not a disconnect; back off and retry. Real Windows semantics are
                // confirmed on E5 (H-05), but the adapter must not break on this shape.
                _gate.Release();
                Thread.Sleep(ReaderBackoffMs);
                continue;
            }
            catch (Exception ex)
            {
                _gate.Release();
                EmitDiag("reader.exception", new System.Collections.Generic.Dictionary<string, object?>(
                    FFBeast.Core.Diagnostics.ProbeDiagnosticLog.ExceptionFields(ex, watchdogExpired: false, exceptionSite: "reader.read")));
                OnDisconnected("reader.exception");
                break;
            }
            // The gate is still held here: length/Report ID are validated and a fault
            // latches disconnect BEFORE the gate is released, so a feature call waiting
            // for the gate can never begin a physical operation after a protocol
            // fault was detected (C-P2 race). OnDisconnected/EnqueueInput take only
            // _opsLock/_eventLock and never the gate, so this cannot deadlock; the
            // physical release it schedules runs on a background task and waits for
            // this reader thread to finish after the gate is released below.
            if (_disposed || _poisoned || !_connected) { _gate.Release(); break; }
            if (n == 0)
            {
                _gate.Release();
                // Stream read timeout (no data): not a disconnect. Yield before reacquiring.
                Thread.Sleep(ReaderBackoffMs);
                continue;
            }
            if (n != buffer.Length || buffer[0] != 0xA3)
            {
                // Protocol fault (H-07): never decode, stop the session in Unknown.
                EmitDiag("reader.protocol_fault", new System.Collections.Generic.Dictionary<string, object?> { ["n"] = n, ["requestedLength"] = buffer.Length, ["returnedLength"] = n, ["expectedLength"] = buffer.Length, ["actualReportId"] = n > 0 ? buffer[0] : -1, ["expectedReportId"] = 0xA3 });
                OnDisconnected("reader.protocol_fault");
                _gate.Release();
                break;
            }
            if (successfulReadsLogged < 5)
            {
                successfulReadsLogged++;
                if (_diag is not null) EmitDiag("reader.read_ok", new System.Collections.Generic.Dictionary<string, object?> { ["requestedLength"] = buffer.Length, ["returnedLength"] = n, ["actualReportId"] = buffer[0], ["expectedReportId"] = 0xA3 });
            }
            EnqueueInput((byte[])buffer.Clone());
            _gate.Release();
        }
    }

    private void SafeRaiseInput(HidInputReportEventArgs args)
    {
        try { InputReceived?.Invoke(this, args); }
        catch (Exception) { /* handler faults must never break reader/close/watchdog state */ }
    }

    /// <summary>
    /// Non-blocking telemetry enqueue onto the bounded dispatcher queue (oldest input
    /// dropped when full - telemetry is periodic state, latest wins). Reader loop and
    /// physical lifecycle never wait for external handlers. After logical close no new
    /// input may enter the queue.
    /// </summary>
    private void EnqueueInput(byte[] buffer)
    {
        lock (_eventLock)
        {
            if (_dispatcherStop || _logicalClosedVolatile) return;
            while (_eventQueue.Count >= EventQueueCapacity)
            {
                int oldest = _eventQueue.FindIndex(e => !e.IsDisconnect);
                if (oldest < 0) return;
                _eventQueue.RemoveAt(oldest);
            }
            _eventQueue.Add(new PendingEvent(buffer, SessionGeneration, false));
            Monitor.Pulse(_eventLock);
        }
    }

    private void EnqueueDisconnect()
    {
        lock (_eventLock)
        {
            // Terminal notification is preserved even if physical close already
            // requested dispatcher shutdown: the dispatcher exits only after
            // delivering a pending disconnect (state 1 -> 2).
            if (_disconnectState == 2) return;
            _disconnectState = 1;
            _eventQueue.RemoveAll(e => !e.IsDisconnect);
            _eventQueue.Add(new PendingEvent(null, SessionGeneration, true));
            Monitor.Pulse(_eventLock);
        }
    }

    private bool ShouldExitDispatcherLocked()
    {
        if (!_dispatcherStop) return false;
        if (_disconnectState == 1) return false; // terminal notification pending delivery
        if (_disconnectState == 2) return true;  // terminal notification delivered
        // State 0: exit only if no disconnect is in flight. _disconnectRaised is set
        // (atomically) before state becomes 1, closing the window between the
        // OnDisconnected entry and terminal registration.
        return Volatile.Read(ref _disconnectRaised) == 0;
    }

    private void DispatchLoop()
    {
        try
        {
            while (true)
            {
                PendingEvent item;
                lock (_eventLock)
                {
                    while (_eventQueue.Count == 0 && !ShouldExitDispatcherLocked())
                        Monitor.Wait(_eventLock);
                    if (ShouldExitDispatcherLocked())
                        return; // pending inputs dropped; a pending disconnect (state 1) is never dropped
                    if (_eventQueue.Count == 0)
                        continue;
                    item = _eventQueue[0];
                    _eventQueue.RemoveAt(0);
                }

                if (item.IsDisconnect)
                {
                    SafeRaiseDisconnected();
                    lock (_eventLock)
                    {
                        _disconnectState = 2;
                        Monitor.PulseAll(_eventLock);
                    }
                }
                else if (!_logicalClosedVolatile)
                {
                    // Logical close suppresses pending telemetry even for an item that was
                    // already dequeued; only the terminal disconnect remains deliverable.
                    SafeRaiseInput(new HidInputReportEventArgs(item.Buffer!, item.Generation));
                }
            }
        }
        finally
        {
            _dispatcherCompletion.TrySetResult();
        }
    }

    private void StopDispatcher()
    {
        lock (_eventLock)
        {
            _dispatcherStop = true;
            Monitor.PulseAll(_eventLock);
        }
    }

    private void SafeRaiseDisconnected()
    {
        try { Disconnected?.Invoke(this, EventArgs.Empty); }
        catch (Exception) { /* handler faults must never break internal close transitions */ }
    }

    private void OnStreamClosed(object? sender, EventArgs e)
    {
        EmitDiag("stream.closed", new System.Collections.Generic.Dictionary<string, object?> { ["connected"] = _connected, ["disposed"] = _disposed, ["poisoned"] = _poisoned });
        if (!_disposed)
            OnDisconnected("stream.closed");
    }

    private void OnDisconnected(string source = "unknown")
    {
        // Voluntary close must not produce a disconnect notification (M-1); the channel
        // is already being disposed, and physical ownership is handled by Dispose.
        if (_disposed) return;
        _connected = false;
        if (Interlocked.Exchange(ref _disconnectRaised, 1) != 0)
            return;
        _disconnectSource ??= source;
        EmitDiag("disconnect.mark", new System.Collections.Generic.Dictionary<string, object?> {
            ["reason"] = _disconnectSource,
            ["first"] = true,
            ["connected"] = _connected,
            ["poisoned"] = _poisoned,
            ["disposed"] = _disposed
        });
        // Atomically close operation registration and snapshot active operations
        // BEFORE any shutdown scheduling (all disconnect paths). EnqueueDisconnect marks
        // the terminal notification pending before the dispatcher may ever be stopped.
        BeginLogicalClose();
        // Queueing the terminal notification is a bounded non-blocking queue operation;
        // physical release is scheduled right after, still before any handler runs.
        EnqueueDisconnect();
        SchedulePhysicalRelease();
    }

    private void Poison(string reason = "poison")
    {
        if (_poisoned) return;
        _poisoned = true;
        EmitDiag("channel.poison", new System.Collections.Generic.Dictionary<string, object?> { ["reason"] = reason, ["poisoned"] = true, ["connected"] = _connected });
        // OnDisconnected performs the logical close and physical-release scheduling
        // exactly once; a concurrent real disconnect may already have done so.
        OnDisconnected(reason);
    }

    private void SchedulePhysicalRelease()
    {
        if (Interlocked.Exchange(ref _physicalReleaseStarted, 1) != 0)
            return;
        EmitDiag("physical_release.begin", new System.Collections.Generic.Dictionary<string, object?> { ["connected"] = _connected, ["poisoned"] = _poisoned, ["disposed"] = _disposed });
        _stream.Closed -= OnStreamClosed;
        Task<bool> physicalDispose = Task.Run(() =>
        {
            try { _stream.Dispose(); return true; }
            catch { return false; }
        });
        Task[] tracked = [physicalDispose, _readerCompletion.Task, .. _opsAtClose];
        _ = ObservePhysicalReleaseAsync(physicalDispose, tracked, TimeSpan.FromMilliseconds(_options.PhysicalReleaseTimeoutMs));
    }

    /// <summary>E21.2 D-14: watches the whole physical-release process with a
    /// bounded watchdog. If Dispose/reader/tracked operations do not finish in
    /// time, the process-wide lockout latches immediately (unknown physical
    /// state) without signalling completion or releasing the claim; logical
    /// resources (dispatcher/shutdown) are stopped right away. A late completion
    /// runs the normal completion path but never clears the latch; a late
    /// Dispose failure is recorded immediately as <see cref="PhysicalReleaseFailed"/>
    /// so the E6 verified clear cannot accept the channel.</summary>
    /// <summary>Internal auxiliary cleanup notification: raised once when the
    /// physical-release watchdog expires (claim stays retained, no release).</summary>
    internal event EventHandler? PhysicalReleaseStalled;

    private async Task ObservePhysicalReleaseAsync(Task<bool> physicalDispose, Task[] tracked, TimeSpan timeout)
    {
        // Observe Dispose failure independently of the slower reader/tracked ops:
        // PhysicalReleaseFailed must become visible as soon as Dispose fails.
        _ = ObservePhysicalDisposeAsync(physicalDispose);

        Task all = Task.WhenAll(tracked);
        var timeoutCts = new CancellationTokenSource();
        Task delay = Task.Delay(timeout, timeoutCts.Token);
        Task first;
        try
        {
            first = await Task.WhenAny(all, delay).ConfigureAwait(false);
        }
        finally
        {
            // Release the timer/CTS promptly even if tracked work never finishes.
            timeoutCts.Cancel();
            timeoutCts.Dispose();
        }

        bool timedOut = first != all && !all.IsCompleted;
        if (timedOut)
        {
            bool disposeFailed = physicalDispose.IsCompleted && !(physicalDispose.IsCompletedSuccessfully && physicalDispose.Result);
            // Physical state is unknown: latch process-wide write lockout now,
            // keep ownership, do not complete PhysicalCloseCompletion. Sleeping
            // tracked work must not keep the dispatcher alive forever.
            ProcessWriteLockout.Latch(disposeFailed || _physicalReleaseFailed
                ? WriteLockoutReason.PhysicalReleaseFailed
                : WriteLockoutReason.PhysicalReleaseUnconfirmed);
            EmitDiag("physical_release.timeout", new System.Collections.Generic.Dictionary<string, object?>
            {
                ["timeoutMs"] = timeout.TotalMilliseconds,
                ["confirmed"] = false,
                ["physicalReleaseFailed"] = _physicalReleaseFailed,
            });
            StopDispatcher();
            try { _shutdown.Cancel(); } catch { }
            if (Interlocked.Exchange(ref _physicalReleaseStallRaised, 1) == 0)
            {
                try { PhysicalReleaseStalled?.Invoke(this, EventArgs.Empty); }
                catch { /* subscription cleanup must not break the timeout path */ }
            }
        }

        try
        {
            await all.ConfigureAwait(false);
        }
        catch
        {
            // Tracked tasks signal completion rather than fault; keep the
            // completion path deterministic even for a contract-violating fake.
        }

        bool disposeSucceeded = physicalDispose.IsCompletedSuccessfully && physicalDispose.Result;
        if (!disposeSucceeded)
        {
            RaisePhysicalReleaseFailure();
            StopDispatcher();
            // Late completion path: safe to dispose synchronization primitives.
            DisposeQuietly(_shutdown);
            DisposeQuietly(_gate);
            DisposeQuietly(_noFeatureGateWaiters);
            return;
        }

        // Release the device claim BEFORE signalling completion, so awaiting
        // PhysicalCloseCompletion guarantees reopening is possible.
        EmitDiag("physical_release.end", new System.Collections.Generic.Dictionary<string, object?> { ["confirmed"] = true, ["physicalReleaseFailed"] = false });
        try { PhysicalClosed?.Invoke(this, EventArgs.Empty); }
        catch (Exception) { /* claim release is attempted by the subscriber; completion must still signal */ }
        _physicalClosed.TrySetResult();
        StopDispatcher();
        DisposeQuietly(_shutdown);
        DisposeQuietly(_gate);
        DisposeQuietly(_noFeatureGateWaiters);
    }

    private async Task ObservePhysicalDisposeAsync(Task<bool> physicalDispose)
    {
        bool succeeded = false;
        try
        {
            succeeded = await physicalDispose.ConfigureAwait(false);
        }
        catch
        {
            succeeded = false;
        }

        if (!succeeded)
        {
            RaisePhysicalReleaseFailure();
        }
    }

    private void RaisePhysicalReleaseFailure()
    {
        // Unknown physical state: retain ownership and never signal completion.
        // The claim (R2-05) is retained by the transport; the dispatcher and
        // shutdown are released promptly, and the remaining synchronization
        // primitives are released once tracked operations finish (or on late
        // failure if they are already done).
        _physicalReleaseFailed = true;
        if (Interlocked.Exchange(ref _physicalReleaseFailureRaised, 1) != 0)
        {
            return;
        }

        ProcessWriteLockout.Latch(WriteLockoutReason.PhysicalReleaseFailed);
        EmitDiag("physical_release.end", new System.Collections.Generic.Dictionary<string, object?> { ["confirmed"] = false, ["physicalReleaseFailed"] = true });
        try { PhysicalReleaseFailure?.Invoke(this, EventArgs.Empty); }
        catch { /* subscription cleanup must not break the failure transition */ }
        StopDispatcher();
        try { _shutdown.Cancel(); } catch { }
    }

    private static void DisposeQuietly(IDisposable disposable)
    {
        try { disposable.Dispose(); } catch { /* cleanup path: never throw from the continuation */ }
    }

    private void EmitDiag(string name, System.Collections.Generic.IReadOnlyDictionary<string, object?>? fields = null)
    {
        try { _diag?.Emit("HidSharpChannel", name, fields); } catch { /* diagnostics must never break transport */ }
    }

    private static int Remaining(long deadline)
    {
        long remaining = deadline - Environment.TickCount64;
        return remaining <= 0 ? 0 : (int)Math.Min(remaining, int.MaxValue);
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_poisoned)
            throw new InvalidOperationException("Channel is poisoned by a hung operation; reopen a new channel before further I/O.");
        if (!_connected)
            throw new InvalidOperationException("Channel is disconnected.");
    }

    /// <summary>
    /// Logical close: returns promptly, stops new operations/events and schedules
    /// physical release in the background. Safe concurrently and repeatedly.
    /// Does not wait for hung physical operations and does not claim they finished.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;
        EmitDiag("dispose.begin", new System.Collections.Generic.Dictionary<string, object?> { ["connected"] = _connected, ["poisoned"] = _poisoned });
        _disposed = true;
        _connected = false;
        BeginLogicalClose();
        try { _shutdown.Cancel(); } catch (ObjectDisposedException) { /* cleanup already finished */ }
        SchedulePhysicalRelease();
    }
}
