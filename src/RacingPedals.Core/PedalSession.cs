using System.Collections.Concurrent;
using System.Globalization;

namespace RacingPedals.Core;

public enum PedalLinkState { Version, Stream, Ready, Changing, Refreshing, Incompatible }

public enum PedalSaveOutcome { Saved, ProvenRefused, NotConfirmed }

public enum PedalResultKind
{
    None,
    FirmwareError,
    FlashUnknownBlocked,
    CalibrationBusyBlocked,
    WaitApplyPending,
    QueryExhausted,
    GetBudgetExhausted,
    NoResponse,
    NoTelemetry,
    PortUnavailable,
    LinkClosed,
    IncompatibleProtocol,
    IncompatibleAxisRange,
    IncompatibleCalApi,
    CalibrationApiMissing,
    CalibrationAlreadyActive,
}

public sealed record PedalCommandResult(PedalResultKind Kind, string? Detail);

public sealed record PedalCalibrationStarted(string Op, char Channel, uint AttemptId);

public sealed record PedalCalibrationProgress(
    bool IsGas, bool ZeroKind, string Phase, int Stage, int Total, int Percent,
    bool Stable, int Range, int HoldMs, string Attempt, string RejectReason, uint AttemptId);

public sealed record PedalCalibrationCandidate(
    bool IsGas, bool ZeroKind, int CandidateZero, int CandidateSpan, uint AttemptId);

public sealed record PedalCalibrationSaveCompleted(bool IsGas, bool ZeroKind, PedalSaveOutcome Outcome);

/// <summary>
/// Pedals controller session: a faithful port of the original PedalsConfig
/// connection/calibration logic (LinkState machine, single addressed pending
/// request, q/a addressing, flex read-back recovery, GET budgets, preview and
/// CAL_SAVE verification) with the WinForms shell replaced by events and the
/// serial seam <see cref="IPedalsTransport"/>. No diagnostic journal or
/// exchange logging is done here (owner decision for E10): subscribers only
/// drive the page/dialogs. All state changes are serialized by one lock;
/// line handling runs on the link reader thread, commands may come from any
/// thread. Event handlers must be non-blocking (marshal to UI themselves).
/// </summary>
public sealed class PedalSession : IDisposable
{
    private sealed class PendingPreset
    {
        public string PresetName = "";
        public bool IsGas;
        public int[] RequestedPoints = new int[PedalProtocol.PointCount];
        public int ExpectedCurve;
        public Connection? Session;
    }

    private sealed class Connection(IPedalLink link)
    {
        public IPedalLink Link { get; } = link;
        public volatile bool Closing;
        public PedalLinkState State;
        public int FormatAttempts;
        public int? ApplySince, ResponseSince;
        public int LastTelemetry;
        public PendingPreset? PendingPreset;
        public bool HasPending;
        public string? PendingOp;
        public char PendingCh;
        public uint PendingQ, PendingA;
        public uint ConfirmedAttempt;
        public char AttemptCh;
        public bool AttemptKindZero;
        public string? LastSentCommand;
        public bool RecoveryActive;
        public int RecoveryCancelCount;
        public bool HasPendingGet;
        public uint PendingGetQ, PendingGetA;
        public int GetAttempts;
        public int GetSeqCount;
        public bool CancelQueued;
        public string? CancelOp;
        public bool CancelIsGas;
        public bool ReadBackTried;
        public uint ReadBackQ;
        public string? ReadBackOp;
        public string? ReadBackCancelOp;
        public bool ReadBackIsGas;
    }

    private readonly IPedalsTransport _transport;
    private readonly Func<string?> _loadLastPort;
    private readonly Action<string> _saveLastPort;
    private readonly Func<int> _tick;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _loopCts = new();
    private Timer? _timer;
    private bool _disposed;

    private Connection? _connection;
    private Connection? _closingConnection;
    private bool _searchingPort;
    private int _connectionAttempt;
    private bool _autoConnectSuppressed;
    private volatile bool _heartbeatEnabled;
    private int _lastPingTick;

    // Channel/config state (original form fields).
    private int _rawB, _rawT, _axisB, _axisT;
    private int _zeroB, _spanB, _zeroT, _spanT;
    private bool _validB, _validT;
    private int[] _customB = PedalProtocol.LinearPoints();
    private int[] _customT = PedalProtocol.LinearPoints();
    private int _dzB, _dzT, _curveB, _curveT;
    private int _csVal;
    private int _szB, _ssB, _szT, _ssT;
    private bool _savePending, _savePendingGas;
    private int _savedVal, _knownMask, _maxKnownMask, _genVal, _flashVal;
    private uint _revVal;
    private bool _calApiSupported;
    private bool _compatibleTelemetryReceived;
    private string? _firmwareVersion;
    private PedalSnapshot? _snapshot;

    // Calibration save verification state (original save-baseline fields).
    private int _saveExpectedZ, _saveExpectedS;
    private int _saveExpectedGen, _saveBaselineMaxKnown;
    private bool _saveKindZero;
    private bool _hasCommitExpected;
    private int _commitExpectedZ, _commitExpectedS, _commitExpectedSz, _commitExpectedSs;
    private bool _commitExpectedGas;
    private int _saveBaselineGen, _saveBaselineKnown, _saveBaselineSavedVal;
    private int _saveBaselineOtherZ, _saveBaselineOtherS, _saveBaselineSelfZ, _saveBaselineSelfS;
    private bool _hasStartBaseline;
    private bool _startBaselineGas;
    private int _startBaselineGen, _startBaselineKnown, _startBaselineMaxKnown, _startBaselineSavedVal;
    private int _startBaselineSelfZ, _startBaselineSelfS, _startBaselineOtherZ, _startBaselineOtherS;
    private uint _nextQ = 1;

    // Last queued SET values (original read the sliders at Apply time).
    private int _applyDzB, _applyDzT, _applyCurveB, _applyCurveT;

    public PedalSession(
        IPedalsTransport transport,
        Func<string?> loadLastPort,
        Action<string> saveLastPort,
        Func<int>? tickOverride = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _loadLastPort = loadLastPort ?? throw new ArgumentNullException(nameof(loadLastPort));
        _saveLastPort = saveLastPort ?? throw new ArgumentNullException(nameof(saveLastPort));
        _tick = tickOverride ?? (() => Environment.TickCount);
    }

    public event EventHandler? StateChanged;
    public event EventHandler<PedalSnapshot?>? SnapshotChanged;
    public event EventHandler<PedalCommandResult>? CommandResult;
    public event EventHandler<PedalCalibrationStarted>? CalibrationStarted;
    public event EventHandler<PedalCalibrationProgress>? CalibrationProgress;
    public event EventHandler<PedalCalibrationCandidate>? CalibrationCandidate;
    public event EventHandler<string>? CalibrationErrorLine;
    public event EventHandler<PedalCalibrationSaveCompleted>? CalibrationSaveCompleted;
    public event EventHandler? CalibrationClosedByDevice;
    public event EventHandler? CalibrationPreviewReady;
    public event EventHandler<(bool IsGas, string Name)>? PresetSelectionConfirmed;
    public event EventHandler? PortsChanged;

    /// <summary>Set by the calibration dialog while it awaits Preview
    /// (original checked its dialog objects). </summary>
    public bool AwaitingCalibrationPreview { get; set; }

    public PedalLinkState? State { get { lock (_sync) return _connection?.State; } }
    public string? PortName { get { lock (_sync) return _connection?.Link.PortName; } }
    public bool IsConnected { get { lock (_sync) return _connection is not null; } }
    public bool IsBusyClosing { get { lock (_sync) return _closingConnection is not null; } }
    public string? FirmwareVersion { get { lock (_sync) return _firmwareVersion; } }
    public PedalSnapshot? Snapshot { get { lock (_sync) return _snapshot; } }
    public bool AutoConnectSuppressed { get { lock (_sync) return _autoConnectSuppressed; } }
    public bool CalibrationApiSupported { get { lock (_sync) return _calApiSupported; } }
    public int CalibrationCs { get { lock (_sync) return _csVal; } }
    public bool CanEditDevice { get { lock (_sync) return _connection is not null && _connection.State == PedalLinkState.Ready; } }
    public bool DeviceControlsAvailable
    {
        get
        {
            lock (_sync)
                return _connection is not null && (_connection.State == PedalLinkState.Ready ||
                    _connection.State == PedalLinkState.Changing || _connection.State == PedalLinkState.Refreshing);
        }
    }
    public bool ApplyPending { get { lock (_sync) return _connection?.ApplySince.HasValue == true; } }

    /// <summary>True while a hardware command/calibration/save is actively in flight on a connected pedal.</summary>
    public bool HasActiveOperation
    {
        get
        {
            lock (_sync)
            {
                if (_connection is null)
                {
                    return false;
                }

                if (_connection.State == PedalLinkState.Changing || _connection.State == PedalLinkState.Refreshing)
                {
                    return true;
                }

                if (_connection.HasPending || _connection.HasPendingGet || _connection.ApplySince.HasValue)
                {
                    return true;
                }

                return _savePending || AwaitingCalibrationPreview || _csVal == 2;
            }
        }
    }

    private int Tick() => _tick();

    private static bool HasElapsed(int now, int? since, int delay)
        => since.HasValue && unchecked(now - since.Value) >= delay;

    private void RaiseState() => StateChanged?.Invoke(this, EventArgs.Empty);

    private void RaiseResult(PedalResultKind kind, string? detail = null)
        => CommandResult?.Invoke(this, new PedalCommandResult(kind, detail));

    private void PublishSnapshotLocked(bool isFullData)
    {
        var snap = new PedalSnapshot
        {
            Brake = new PedalChannelSnapshot
            {
                Raw = _rawB, Axis = _axisB, Zero = _zeroB, Span = _spanB,
                Deadzone = _dzB, Curve = _curveB, Valid = _validB, Points = (int[])_customB.Clone(),
            },
            Throttle = new PedalChannelSnapshot
            {
                Raw = _rawT, Axis = _axisT, Zero = _zeroT, Span = _spanT,
                Deadzone = _dzT, Curve = _curveT, Valid = _validT, Points = (int[])_customT.Clone(),
            },
            Cs = _csVal, Saved = _savedVal, KnownMask = _knownMask, MaxKnownMask = _maxKnownMask,
            Gen = _genVal, Flash = _flashVal, Rev = _revVal,
            SavedZeroBrake = _szB, SavedSpanBrake = _ssB, SavedZeroThrottle = _szT, SavedSpanThrottle = _ssT,
            CalApiSupported = _calApiSupported, CompatibleReceived = _compatibleTelemetryReceived,
            FirmwareVersion = _firmwareVersion, Proto = PedalProtocol.ProtocolVersion,
            IsFullData = isFullData,
        };
        _snapshot = snap;
        SnapshotChanged?.Invoke(this, snap);
    }

    // ---------------- lifecycle ----------------

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _timer is not null) return;
            _timer = new Timer(OnTimerTick, null, 16, 16);
        }
    }

    private void OnTimerTick(object? _)
    {
        try
        {
            int now = Tick();
            if (_heartbeatEnabled) MaybeHeartbeat(now);
            lock (_sync)
            {
                if (_connection is not null) ProcessConnectionTimers(_connection, now);
            }
        }
        catch
        {
            // Timer-thread must never crash the host; logic errors surface in tests calling the same paths directly.
        }
    }

    internal void ProcessTimersForTest()
    {
        lock (_sync)
        {
            if (_connection is not null) ProcessConnectionTimers(_connection, Tick());
        }
    }

    private void MaybeHeartbeat(int now)
    {
        lock (_sync)
        {
            var session = _connection;
            if (session is null || session.Closing || session.State == PedalLinkState.Incompatible) return;
            if (session.RecoveryActive) return;
            if (unchecked(now - _lastPingTick) < 1000) return;
            _lastPingTick = now;
            SendHeartbeatLocked(session);
        }
    }

    public void StartHeartbeat()
    {
        lock (_sync)
        {
            _heartbeatEnabled = true;
            _lastPingTick = Tick();
        }
    }

    public void StopHeartbeat()
    {
        lock (_sync) _heartbeatEnabled = false;
    }

    public async Task RunReconnectLoopAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_loopCts.Token, cancellationToken);
        while (!linked.IsCancellationRequested && !_disposed)
        {
            bool need;
            lock (_sync) need = !_autoConnectSuppressed && _connection is null && _closingConnection is null && !_searchingPort;
            if (need)
            {
                try { await Task.Run(TryAutoConnectOnce, linked.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }

            try { await Task.Delay(5000, linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    public IReadOnlyList<string> GetPortNames() => _transport.GetPortNames();

    private bool AutoConnectAttemptValid(int attempt)
    {
        lock (_sync)
            return !_disposed && !_autoConnectSuppressed && _connection is null && _closingConnection is null && attempt == _connectionAttempt;
    }

    /// <summary>One background probe pass (original TryAutoConnect body).</summary>
    public bool TryAutoConnectOnce()
    {
        int attempt;
        lock (_sync)
        {
            if (_disposed || _autoConnectSuppressed || _connection is not null || _closingConnection is not null || _searchingPort)
                return false;
            _searchingPort = true;
            attempt = _connectionAttempt;
        }

        string? chosen;
        try { chosen = AutoConnectProbe(); }
        finally { lock (_sync) _searchingPort = false; }

        if (!AutoConnectAttemptValid(attempt) || string.IsNullOrEmpty(chosen)) return false;
        PortsChanged?.Invoke(this, EventArgs.Empty);
        lock (_sync)
        {
            // E8 I-5: validate and land atomically; a manual disconnect that
            // slipped in after the probe must win over this auto-connect.
            if (attempt != _connectionAttempt || _autoConnectSuppressed)
                return false;
            return ConnectLocked(chosen, attempt);
        }
    }

    private string? AutoConnectProbe()
    {
        var candidates = _transport.FindCandidatePorts();
        if (candidates.Count == 0) return null;
        string? last = null;
        try { last = _loadLastPort(); } catch { }
        var ordered = new List<string>();
        if (!string.IsNullOrEmpty(last) && candidates.Any(x => string.Equals(x, last, StringComparison.OrdinalIgnoreCase)))
            ordered.Add(candidates.First(x => string.Equals(x, last, StringComparison.OrdinalIgnoreCase)));
        foreach (string c in candidates)
            if (!ordered.Exists(x => string.Equals(x, c, StringComparison.OrdinalIgnoreCase)))
                ordered.Add(c);
        foreach (string c in ordered)
            if (ProbePort(c) == PedalProbeResult.Ok) return c;
        return null;
    }

    /// <summary>Read-only handshake probe: opens the port, sends only GET.</summary>
    public PedalProbeResult ProbePort(string portName)
    {
        IPedalLink? link = null;
        try
        {
            link = _transport.Open(portName);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return PedalProbeResult.Busy;
        }
        catch
        {
            return PedalProbeResult.NoResponse;
        }

        var queue = new ConcurrentQueue<string>();
        using var got = new ManualResetEventSlim(false);
        EventHandler<string> onLine = (_, line) =>
        {
            if (line.StartsWith("DATA ", StringComparison.Ordinal))
            {
                queue.Enqueue(line);
                got.Set();
            }
        };
        link.LineReceived += onLine;
        try
        {
            if (!link.WriteLine("GET")) return PedalProbeResult.NoResponse;
            int started = Tick();
            while (!HasElapsed(Tick(), started, 1500))
            {
                while (queue.TryDequeue(out string? line))
                {
                    PedalProbeResult probed = PedalProtocol.ProbeData(line);
                    if (probed == PedalProbeResult.Ok) return PedalProbeResult.Ok;
                    if (probed == PedalProbeResult.Incompatible) return PedalProbeResult.Incompatible;
                }

                got.Wait(5);
                got.Reset();
            }

            return PedalProbeResult.NoResponse;
        }
        catch
        {
            return PedalProbeResult.NoResponse;
        }
        finally
        {
            link.LineReceived -= onLine;
            try { link.Dispose(); } catch { }
        }
    }

    /// <summary>Manual connect (also used by auto-connect after a successful probe).</summary>
    public bool Connect(string portName)
    {
        lock (_sync) return ConnectLocked(portName, null);
    }

    /// <summary>Caller must hold _sync. When <paramref name="autoAttempt"/> is
    /// set (auto-connect landing), the attempt is re-validated after Open so a
    /// manual disconnect issued during the open cannot be overridden.</summary>
    private bool ConnectLocked(string portName, int? autoAttempt)
    {
        if (_disposed || _connection is not null || _closingConnection is not null) return false;
        IPedalLink link;
        try { link = _transport.Open(portName); }
        catch (Exception)
        {
            RaiseResult(PedalResultKind.PortUnavailable, portName);
            RaiseState();
            return false;
        }

        if (autoAttempt is not null &&
            (autoAttempt.Value != _connectionAttempt || _autoConnectSuppressed))
        {
            try { link.Dispose(); } catch { }
            return false;
        }

        var session = new Connection(link);
        _connection = session;
        _autoConnectSuppressed = false;
        link.LineReceived += (_, line) => OnLinkLine(session, line);
        link.Closed += (_, _) => OnLinkClosed(session);
        RaiseState();
        SendWithTimeout(session, "GET");
        return true;
    }

    /// <summary>Manual disconnect: suppresses auto-reconnect until an explicit
    /// Connect or a new application start (original ToggleConnect branch).</summary>
    public void DisconnectManually()
    {
        lock (_sync)
        {
            ++_connectionAttempt;
            _autoConnectSuppressed = true;
        }

        Disconnect();
    }

    private void Disconnect()
    {
        IPedalLink? linkToDispose = null;
        Exception? raiseFault = null;
        lock (_sync)
        {
            // E8 O-5: a sent but unconfirmed calibration save keeps its
            // three-outcome contract at teardown instead of vanishing.
            bool savePending = _savePending;
            bool saveGas = _savePendingGas;
            bool saveZero = _saveKindZero;
            if (savePending) _savePending = false;
            // E8 F2: emit the outcome before the close-dialogs event so an
            // open dialog receives it first (FIFO on its dispatcher queue).
            if (savePending)
            {
                try
                {
                    CalibrationSaveCompleted?.Invoke(this,
                        new PedalCalibrationSaveCompleted(saveGas, saveZero, PedalSaveOutcome.NotConfirmed));
                }
                catch (Exception ex) { raiseFault ??= ex; }
            }

            // E9 N2: guard like the other Disconnect events below — a
            // subscriber fault must not abort teardown (E8 F1 contract).
            try { CloseCalibrationDialogsLocked(); } catch (Exception ex) { raiseFault ??= ex; }

            _csVal = 0;
            _szB = _ssB = _szT = _ssT = 0;
            _savedVal = _knownMask = _maxKnownMask = _genVal = _flashVal = 0;
            _revVal = 0;
            _calApiSupported = false;
            _savePending = false;
            _firmwareVersion = null;
            AwaitingCalibrationPreview = false;
            // E9 U15: a _START baseline belongs to its connection generation;
            // never carry it into a save on a later connection.
            _hasStartBaseline = false;
            _hasCommitExpected = false;
            var previous = _connection;
            _connection = null;
            if (previous is not null)
            {
                previous.Closing = true;
                previous.ApplySince = previous.ResponseSince = null;
                previous.HasPending = false;
                previous.HasPendingGet = false;
                previous.CancelQueued = false;
                previous.RecoveryActive = false;
                previous.RecoveryCancelCount = 0;
                previous.ConfirmedAttempt = 0;
                _closingConnection = previous;
                linkToDispose = previous.Link;
            }

            _validB = _validT = false;
            _compatibleTelemetryReceived = false;
            _axisB = _axisT = 0;
            _snapshot = null;
            // E8 I-6: raise inside the lock so a stale disconnect cannot be
            // delivered after a newer generation published fresh data.
            try { SnapshotChanged?.Invoke(this, null); } catch (Exception ex) { raiseFault ??= ex; }
            try { RaiseState(); } catch (Exception ex) { raiseFault ??= ex; }
        }

        // E8 I-4: dispose after this lock section; reader-initiated teardown
        // still holds the caller's outer lock, made safe by the transport's
        // self-join skip and the bounded join.
        if (linkToDispose is not null)
        {
            try { linkToDispose.Dispose(); } catch { }
        }

        if (raiseFault is not null) throw raiseFault;
    }

    private void OnLinkLine(Connection session, string line)
    {
        lock (_sync)
        {
            try { HandleLine(session, line); }
            catch (Exception ex)
            {
                // E8 I-3: a handler/subscriber fault is a session failure, not
                // a transport read failure. Tear the connection down through
                // the normal path (state stays consistent) and keep the fault
                // detail in the result instead of discarding it.
                try { ConnectionFailed(session, PedalResultKind.LinkClosed, ex.GetType().Name + ": " + ex.Message); }
                catch { /* secondary fault from teardown subscribers; cleanup already done under the lock */ }
            }
        }
    }

    private void OnLinkClosed(Connection session)
    {
        lock (_sync) FinishReader(session);
    }

    private void FinishReader(Connection session)
    {
        if (_connection == session)
        {
            // E8 F1: teardown must complete even if a subscriber faults;
            // the closing-clear and auto-reconnect kick below are unconditional.
            try { ConnectionFailed(session, PedalResultKind.LinkClosed, null); }
            catch { }
        }

        if (_closingConnection != session) return;
        _closingConnection = null;
        try { RaiseState(); }
        catch { }

        bool auto;
        lock (_sync) auto = !_disposed && !_autoConnectSuppressed;
        if (auto) _ = Task.Run(TryAutoConnectOnce);
    }

    private void ConnectionFailed(Connection session, PedalResultKind kind, string? detail)
    {
        // Caller holds _sync (or HandleLine path). Mirrors original ConnectionFailed.
        if (_connection != session) return;
        // E8 I-6: result before teardown events, all under _sync, so a
        // delayed stale result cannot land after a newer generation.
        // E8 F1: a subscriber fault must never skip the teardown itself.
        Exception? fault = null;
        try { RaiseResult(kind, detail); }
        catch (Exception ex) { fault = ex; }

        Disconnect();
        if (fault is not null) throw fault;
    }

    // ---------------- sending ----------------

    private bool SendWithTimeout(Connection session, string cmd)
    {
        if (session != _connection || session.Closing) return false;
        bool sent;
        try { sent = session.Link.WriteLine(cmd); }
        catch { sent = false; }

        if (!sent)
        {
            ConnectionFailed(session, PedalResultKind.LinkClosed, cmd);
            return false;
        }

        session.LastSentCommand = cmd;
        bool isPing = cmd == "PING";
        if (!isPing) session.ResponseSince = Tick();
        return true;
    }

    private uint NextQ()
    {
        if (_nextQ == 0)
        {
            RaiseResult(PedalResultKind.QueryExhausted);
            return 0;
        }

        uint q = _nextQ;
        _nextQ = q == uint.MaxValue ? 0 : q + 1;
        return q;
    }

    private static bool TryParseUintToken(string token, string key, out uint value)
    {
        value = 0;
        return token.StartsWith(key, StringComparison.Ordinal) &&
            uint.TryParse(token[key.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseAddressedCommand(string command, out string op, out char ch, out uint a, out uint q)
    {
        op = ""; ch = '?'; a = 0; q = 0;
        if (string.IsNullOrEmpty(command)) return false;
        string[] parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;
        string head = parts[0];
        bool isCal = head.StartsWith("CAL0_", StringComparison.Ordinal) ||
                     head.StartsWith("CALMAX_", StringComparison.Ordinal) ||
                     head == "CAL_SAVE";
        if (!isCal && head != "GET") return false;
        op = head;
        if (head == "GET")
        {
            uint qv = 0;
            bool ok = parts.Length == 2 && TryParseUintToken(parts[1], "q=", out qv) && qv != 0;
            q = qv; a = 0; ch = '?';
            return ok;
        }

        if (parts[1].Length != 1 || (parts[1][0] != 'B' && parts[1][0] != 'T')) return false;
        ch = parts[1][0];
        foreach (string token in parts)
        {
            if (TryParseUintToken(token, "a=", out uint v)) a = v;
            else if (TryParseUintToken(token, "q=", out uint v2)) q = v2;
        }

        return q != 0;
    }

    private bool NoteGetSent(Connection session)
    {
        if (session.GetSeqCount >= 3)
        {
            ConnectionFailed(session, PedalResultKind.GetBudgetExhausted, null);
            return false;
        }

        session.GetSeqCount++;
        return true;
    }

    private bool SendGetWithTimeout(Connection session)
    {
        if (session.HasPendingGet)
            return SendAddressedGet(session, session.PendingGetA);
        if (!NoteGetSent(session)) return false;
        return SendWithTimeout(session, "GET");
    }

    private bool SendAddressedGet(Connection session, uint expectedA)
    {
        if (session.HasPending) return false;
        if (!NoteGetSent(session)) return false;
        uint q = NextQ();
        if (q == 0)
        {
            session.HasPendingGet = false;
            session.ResponseSince = null;
            return false;
        }

        session.HasPendingGet = true;
        session.PendingGetQ = q;
        session.PendingGetA = expectedA;
        return SendWithTimeout(session, "GET q=" + q.ToString(CultureInfo.InvariantCulture));
    }

    private bool SendAddressedGetFlex(Connection session) => SendAddressedGet(session, uint.MaxValue);

    private static bool IsCalibrationOp(string? op)
        => op is not null && (op.StartsWith("CAL0_", StringComparison.Ordinal) ||
                              op.StartsWith("CALMAX_", StringComparison.Ordinal) ||
                              op == "CAL_SAVE");

    private static bool CalibrationCommandAllowed(string command)
    {
        return command == "PING" || command == "GET" || command.StartsWith("GET ", StringComparison.Ordinal) ||
               command == "STATUS" ||
               command.StartsWith("STREAM ", StringComparison.Ordinal) ||
               command.StartsWith("DIAG", StringComparison.Ordinal) ||
               command.StartsWith("CAL", StringComparison.Ordinal);
    }

    private bool FlashWriteAllowed(string command)
    {
        if (_flashVal != 1) return true;
        if (command.StartsWith("GET", StringComparison.Ordinal) || command == "PING" ||
            command.StartsWith("STREAM", StringComparison.Ordinal) ||
            command.StartsWith("DIAG", StringComparison.Ordinal) || command == "LOAD")
            return true;
        if (command.StartsWith("CAL", StringComparison.Ordinal) &&
            !command.StartsWith("CAL0_START", StringComparison.Ordinal) &&
            !command.StartsWith("CALMAX_START", StringComparison.Ordinal) &&
            !command.StartsWith("CAL_SAVE", StringComparison.Ordinal))
            return true;
        return false;
    }

    private bool CanEditLocked(Connection? c) => c is not null && c.State == PedalLinkState.Ready;

    private bool DeviceControlsAvailableLocked(Connection? c)
        => c is not null && (c.State == PedalLinkState.Ready || c.State == PedalLinkState.Changing || c.State == PedalLinkState.Refreshing);

    /// <summary>Original SendChange gate (without the WinForms drag flag,
    /// which is an editor-side concern). Caller must hold _sync.</summary>
    private bool SendChange(string command)
    {
        bool calibrationCommand = command.StartsWith("CAL", StringComparison.Ordinal);
        var connection = _connection;
        if (connection is null) return false;
        if (!CanEditLocked(connection) && !(calibrationCommand && DeviceControlsAvailableLocked(connection)))
            return false;
        if (_csVal == 2 && !CalibrationCommandAllowed(command))
        {
            RaiseResult(PedalResultKind.CalibrationBusyBlocked);
            return false;
        }

        if (!FlashWriteAllowed(command))
        {
            RaiseResult(PedalResultKind.FlashUnknownBlocked);
            return false;
        }

        bool addressed = TryParseAddressedCommand(command, out string pendingOp, out char pendingCh, out uint pendingA, out uint pendingQ);
        if (addressed && (connection.HasPending || connection.HasPendingGet))
        {
            if (pendingOp.EndsWith("_CANCEL", StringComparison.Ordinal))
            {
                connection.CancelQueued = true;
                connection.CancelOp = pendingOp;
                connection.CancelIsGas = pendingCh == 'T';
                return true;
            }

            return false;
        }

        // E10 acceptance re-audit D2: internal calibration cancels must not be
        // blocked by an armed apply edit (they are recovery operations, and
        // blocking one can strand the session in Changing until timeout).
        if (connection.ApplySince.HasValue && !pendingOp.EndsWith("_CANCEL", StringComparison.Ordinal))
        {
            RaiseResult(PedalResultKind.WaitApplyPending);
            return false;
        }

        if (addressed)
        {
            connection.HasPending = true;
            connection.PendingOp = pendingOp;
            connection.PendingCh = pendingCh;
            connection.PendingA = pendingA;
            connection.PendingQ = pendingQ;
            if (pendingOp.EndsWith("_START", StringComparison.Ordinal))
            {
                connection.ReadBackTried = false;
                connection.RecoveryCancelCount = 0;
                connection.RecoveryActive = false;
                _hasStartBaseline = true;
                _startBaselineGas = pendingCh == 'T';
                _startBaselineGen = _genVal;
                _startBaselineKnown = _knownMask;
                _startBaselineMaxKnown = _maxKnownMask;
                _startBaselineSavedVal = _savedVal;
                _startBaselineSelfZ = _startBaselineGas ? _szT : _szB;
                _startBaselineSelfS = _startBaselineGas ? _ssT : _ssB;
                _startBaselineOtherZ = _startBaselineGas ? _szB : _szT;
                _startBaselineOtherS = _startBaselineGas ? _ssB : _ssT;
                _hasCommitExpected = false;
            }
        }

        connection.State = PedalLinkState.Changing;
        RaiseState();
        bool sent = SendWithTimeout(connection, command);
        if (!sent && addressed) connection.HasPending = false;
        return sent;
    }

    private bool SendHeartbeatLocked(Connection? session)
    {
        if (session is null || session.Closing || session.State == PedalLinkState.Incompatible) return false;
        if (session.RecoveryActive) return false;
        bool sent;
        try { sent = session.Link.WriteLine("PING"); }
        catch { sent = false; }

        if (!sent) ConnectionFailed(session, PedalResultKind.LinkClosed, "PING");
        return sent;
    }

    // ---------------- public commands ----------------

    public bool QueueApply(int dzB, int dzT, int curveB, int curveT)
    {
        lock (_sync)
        {
            _applyDzB = dzB; _applyDzT = dzT; _applyCurveB = curveB; _applyCurveT = curveT;
            // E10 acceptance fix (B): a user edit made while a previous write is in
            // flight (Changing/Refreshing) is accepted into the SAME coalescing
            // storage above and armed on this connection; the timer sends only the
            // latest values once Ready. Never armed while disconnected, incompatible
            // or calibration-busy (cs==2) — those return false and schedule nothing.
            Connection? connection = _connection;
            if (connection is null || !DeviceControlsAvailableLocked(connection) || _csVal == 2) return false;
            connection.ApplySince = Tick();
            RaiseState();
            return true;
        }
    }

    private void ApplyLocked()
    {
        SendChange(PedalProtocol.ApplyCommand(_applyDzB, _applyDzT, _applyCurveB, _applyCurveT));
    }

    public bool SendSetCurve(bool isGas, int[] points, int curveMode)
    {
        if (points is null || points.Length != PedalProtocol.PointCount ||
            points.Any(p => p < 0 || p > PedalProtocol.AxisMax)) return false;
        lock (_sync) return SendChange(PedalProtocol.SetCurveCommand(isGas, points, curveMode));
    }

    public bool TryApplyPresetCurve(bool isGas, string name, int[] points)
    {
        lock (_sync)
        {
            if (!SendChange(PedalProtocol.SetCurveCommand(isGas, points, PedalProtocol.UserCurve)))
                return false;
            var connection = _connection;
            if (connection is null) return false;
            var pending = new PendingPreset
            {
                PresetName = name,
                IsGas = isGas,
                ExpectedCurve = PedalProtocol.UserCurve,
                Session = connection,
            };
            Array.Copy(points, pending.RequestedPoints, PedalProtocol.PointCount);
            connection.PendingPreset = pending;
            return true;
        }
    }

    public bool ResetCustomCurve(bool isGas)
        => SendSetCurve(isGas, PedalProtocol.LinearPoints(), PedalProtocol.UserCurve);

    /// <summary>`RESET` after the caller showed the original confirmation.</summary>
    public bool SendResetAll()
    {
        lock (_sync)
        {
            if (!CanEditLocked(_connection)) return false;
            return SendChange("RESET");
        }
    }

    /// <summary>`FORMAT` after the caller showed the original confirmation.</summary>
    public bool SendFormat()
    {
        lock (_sync)
        {
            if (!CanEditLocked(_connection)) return false;
            return SendChange("FORMAT");
        }
    }

    // ---------------- calibration commands ----------------

    private string? CalibrationStartCommand(bool zeroKind, bool isGas)
    {
        uint q = NextQ();
        if (q == 0) return null;
        string cmd = zeroKind ? "CAL0_START " : "CALMAX_START ";
        cmd += isGas ? "T" : "B";
        if (!zeroKind) cmd += isGas ? " MULTI" : " SINGLE";
        return cmd + " q=" + q.ToString(CultureInfo.InvariantCulture);
    }

    private string? CalibrationAttemptCommand(string op, bool isGas)
    {
        uint q = NextQ();
        if (q == 0) return null;
        uint a = _connection?.ConfirmedAttempt ?? 0;
        return op + " " + (isGas ? "T" : "B") + " a=" + a.ToString(CultureInfo.InvariantCulture) +
               " q=" + q.ToString(CultureInfo.InvariantCulture);
    }

    private string? CalibrationSaveCommand(bool zeroKind, bool isGas, int candidateZero, int candidateSpan)
    {
        int channelBit = isGas ? 2 : 1;
        if (_hasStartBaseline && _startBaselineGas == isGas)
        {
            _saveBaselineGen = _startBaselineGen;
            _saveBaselineKnown = _startBaselineKnown;
            _saveBaselineMaxKnown = _startBaselineMaxKnown;
            _saveBaselineSavedVal = _startBaselineSavedVal;
            _saveBaselineSelfZ = _startBaselineSelfZ;
            _saveBaselineSelfS = _startBaselineSelfS;
            _saveBaselineOtherZ = _startBaselineOtherZ;
            _saveBaselineOtherS = _startBaselineOtherS;
        }
        else
        {
            _saveBaselineGen = _genVal;
            _saveBaselineKnown = _knownMask;
            _saveBaselineMaxKnown = _maxKnownMask;
            _saveBaselineSavedVal = _savedVal;
            _saveBaselineSelfZ = isGas ? _szT : _szB;
            _saveBaselineSelfS = isGas ? _ssT : _ssB;
            _saveBaselineOtherZ = isGas ? _szB : _szT;
            _saveBaselineOtherS = isGas ? _ssB : _ssT;
        }

        bool channelKnown = (_saveBaselineKnown & channelBit) != 0;
        if (_hasCommitExpected && _commitExpectedGas == isGas)
        {
            _saveExpectedZ = _commitExpectedSz;
            _saveExpectedS = _commitExpectedSs;
        }
        else
        {
            int savedZero = _saveBaselineSelfZ;
            int savedSpan = _saveBaselineSelfS;
            int effectiveZero = isGas ? _zeroT : _zeroB;
            int topWork = candidateZero + candidateSpan;
            int factorySpan = isGas ? 450000 : 1500000;
            if (zeroKind)
            {
                _saveExpectedZ = candidateZero;
                _saveExpectedS = channelKnown ? savedZero + savedSpan - candidateZero : factorySpan;
            }
            else
            {
                _saveExpectedZ = channelKnown ? savedZero : effectiveZero;
                _saveExpectedS = topWork - _saveExpectedZ;
            }
        }

        int flagsAfter = zeroKind ? _saveBaselineMaxKnown : (_saveBaselineMaxKnown | channelBit);
        bool identicalPayload = _saveBaselineSavedVal == 1 &&
                                _saveBaselineSelfZ == _saveExpectedZ &&
                                _saveBaselineSelfS == _saveExpectedS &&
                                flagsAfter == _saveBaselineMaxKnown &&
                                channelKnown;
        _saveExpectedGen = identicalPayload ? _saveBaselineGen : ((_saveBaselineGen + 1) & 0xFFFF);
        _saveKindZero = zeroKind;
        uint q = NextQ();
        if (q == 0) return null;
        uint attemptA = _connection?.ConfirmedAttempt ?? 0;
        // E8 O-3: verification is armed in TrySaveCalibration only after the
        // send gates pass; building the command must not arm it.
        return "CAL_SAVE " + (isGas ? "T" : "B") + " " + _saveExpectedZ.ToString(CultureInfo.InvariantCulture) +
               " " + _saveExpectedS.ToString(CultureInfo.InvariantCulture) +
               " a=" + attemptA.ToString(CultureInfo.InvariantCulture) + " q=" + q.ToString(CultureInfo.InvariantCulture);
    }

    public bool TryStartCalibration(bool zeroKind, bool isGas)
    {
        lock (_sync)
        {
            if (!_calApiSupported)
            {
                RaiseResult(PedalResultKind.CalibrationApiMissing);
                return false;
            }

            if (_csVal == 2)
            {
                RaiseResult(PedalResultKind.CalibrationAlreadyActive);
                return false;
            }

            string? cmd = CalibrationStartCommand(zeroKind, isGas);
            return cmd is not null && SendChange(cmd);
        }
    }

    /// <summary>Sends an addressed attempt verb (…_COMMIT / …_RETRY / …_CANCEL).</summary>
    public bool TrySendCalibrationAttempt(string op, bool isGas)
    {
        lock (_sync)
        {
            string? cmd = CalibrationAttemptCommand(op, isGas);
            return cmd is not null && SendChange(cmd);
        }
    }

    public bool TrySaveCalibration(bool zeroKind, bool isGas, int candidateZero, int candidateSpan)
    {
        lock (_sync)
        {
            // E8 F4: the builder pre-computes expectation/baseline fields;
            // snapshot them so a rejected send cannot corrupt a save that
            // is already pending verification.
            var savedState = (_saveBaselineGen, _saveBaselineKnown, _saveBaselineMaxKnown,
                _saveBaselineSavedVal, _saveBaselineSelfZ, _saveBaselineSelfS,
                _saveBaselineOtherZ, _saveBaselineOtherS,
                _saveExpectedZ, _saveExpectedS, _saveExpectedGen, _saveKindZero);
            string? cmd = CalibrationSaveCommand(zeroKind, isGas, candidateZero, candidateSpan);
            bool sent = cmd is not null && SendChange(cmd);
            if (!sent)
            {
                (_saveBaselineGen, _saveBaselineKnown, _saveBaselineMaxKnown,
                    _saveBaselineSavedVal, _saveBaselineSelfZ, _saveBaselineSelfS,
                    _saveBaselineOtherZ, _saveBaselineOtherS,
                    _saveExpectedZ, _saveExpectedS, _saveExpectedGen, _saveKindZero) = savedState;
                return false;
            }

            // E8 O-3: arm only after every send gate passed. _sync is still
            // held, so no ACK or DATA can be processed before arming.
            _savePending = true;
            _savePendingGas = isGas;
            return sent;
        }
    }

    // ---------------- timers ----------------

    private void ProcessConnectionTimers(Connection session, int now)
    {
        if (session != _connection) return;
        if (HasElapsed(now, session.ApplySince, PedalProtocol.ApplyDelayMs))
        {
            if (CanEditLocked(session))
            {
                // Send attempt: ApplySince is cleared first, so a failed/timeout
                // response is NEVER retried automatically (recovery DATA decides).
                session.ApplySince = null;
                ApplyLocked();
                RaiseState();
            }
            else if (DeviceControlsAvailableLocked(session) && _csVal != 2)
            {
                // Previous write still in flight: this edit was never sent, so keep
                // it armed (latest values only) paced by the same delay.
                session.ApplySince = now;
            }
            else
            {
                // Disconnected/incompatible/calibration-busy: drop without sending,
                // so nothing fires unexpectedly after reconnect or calibration.
                session.ApplySince = null;
            }
        }

        if (session != _connection) return;
        if (HasElapsed(now, session.ResponseSince, PedalProtocol.ResponseTimeoutMs))
        {
            session.ResponseSince = null;
            // E10 acceptance fix: a response timeout is a failure of the in-flight
            // operation — drop any armed (never-sent) edit instead of sending it
            // after recovery. A fresh user edit after this point may arm again.
            session.ApplySince = null;
            bool recoveryRepeat = session.RecoveryActive &&
                session.PendingOp is not null && session.PendingOp.EndsWith("_CANCEL", StringComparison.Ordinal) &&
                session.RecoveryCancelCount < 2;
            if (session.HasPending && (!session.ReadBackTried || recoveryRepeat))
            {
                session.ReadBackTried = true;
                session.RecoveryActive = true;
                if (!recoveryRepeat) session.RecoveryCancelCount = 0;
                session.ReadBackOp = session.PendingOp;
                session.ReadBackQ = session.PendingQ;
                session.ReadBackIsGas = session.PendingCh == 'T';
                session.ReadBackCancelOp = session.PendingOp == "CAL_SAVE"
                    ? (_saveKindZero ? "CAL0_CANCEL" : "CALMAX_CANCEL")
                    : session.PendingOp!.StartsWith("CAL0_", StringComparison.Ordinal) ? "CAL0_CANCEL" : "CALMAX_CANCEL";
                session.HasPending = false;
                session.State = PedalLinkState.Refreshing;
                // E8 I-1: restore the original counter reset at recovery entry.
                // E8 I-3: send before raising so a subscriber fault on this
                // timer thread cannot strand the session without a pending GET.
                session.GetAttempts = 0;
                SendAddressedGetFlex(session);
                RaiseState();
                return;
            }

            if ((session.State == PedalLinkState.Version || session.State == PedalLinkState.Refreshing) &&
                session.GetAttempts < 2)
            {
                session.GetAttempts++;
                SendGetWithTimeout(session);
            }
            else
            {
                ConnectionFailed(session, PedalResultKind.NoResponse, null);
            }
        }
        else if (session.State == PedalLinkState.Ready && HasElapsed(now, session.LastTelemetry, PedalProtocol.TelemetryTimeoutMs))
        {
            ConnectionFailed(session, PedalResultKind.NoTelemetry, null);
        }
    }

    // ---------------- line handling (original HandleLine) ----------------

    private void HandleLine(Connection session, string line)
    {
        if (session != _connection || session.Closing || session.State == PedalLinkState.Incompatible) return;

        if (line == "PONG") return;

        // E10 acceptance re-audit D1: ANY explicit device error drops an armed
        // (never-sent) edit, so nothing is sent after recovery from an error via
        // the ERR-line paths (timeout/sensor/cal/addressed/generic). A fresh user
        // edit after the error may arm again. Timer-timeout and HandleChanging
        // error drops are the complementary paths.
        if (line.StartsWith("ERR", StringComparison.Ordinal)) session.ApplySince = null;

        if (line.StartsWith("CAL0_PROGRESS ", StringComparison.Ordinal) ||
            line.StartsWith("CALMAX_PROGRESS ", StringComparison.Ordinal))
        {
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 6)
            {
                string channel = parts[1];
                bool isGas = channel == "T";
                int stage = 0, total = 0, percent = 0, range = 0, hold = 0;
                bool stable = false;
                string phase = "", attempt = "none", rejectReason = "";
                uint attemptId = 0;
                bool hasAttemptId = false;
                // E8 O-9: a numeric field that is present but unparsable makes
                // the whole line corrupt; ignore it instead of zero-defaulting.
                bool numbersValid = true;
                for (int i = 2; i < parts.Length; i++)
                {
                    if (parts[i].StartsWith("stage="))
                    {
                        string[] st = parts[i][6..].Split('/');
                        numbersValid &= st.Length == 2 &&
                            int.TryParse(st[0], out stage) && int.TryParse(st[1], out total);
                    }
                    else if (parts[i].StartsWith("phase=")) phase = parts[i][6..];
                    else if (parts[i].StartsWith("pct=")) numbersValid &= int.TryParse(parts[i][4..], out percent);
                    else if (parts[i].StartsWith("stable="))
                    {
                        string stableText = parts[i][7..];
                        numbersValid &= stableText is "0" or "1";
                        stable = stableText == "1";
                    }
                    else if (parts[i].StartsWith("range=")) numbersValid &= int.TryParse(parts[i][6..], out range);
                    else if (parts[i].StartsWith("hold=")) numbersValid &= int.TryParse(parts[i][5..], out hold);
                    else if (parts[i].StartsWith("attempt=")) attempt = parts[i][8..];
                    else if (parts[i].StartsWith("reason=")) rejectReason = parts[i][7..];
                    else if (parts[i].StartsWith("a="))
                        hasAttemptId = uint.TryParse(parts[i][2..], NumberStyles.None, CultureInfo.InvariantCulture, out attemptId);
                }

                if (!numbersValid) return;

                bool zeroKind = line.StartsWith("CAL0_PROGRESS ", StringComparison.Ordinal);
                if (!hasAttemptId || attemptId != session.ConfirmedAttempt) return;
                if (channel.Length != 1 || channel[0] != session.AttemptCh) return;
                if (zeroKind != session.AttemptKindZero) return;
                CalibrationProgress?.Invoke(this, new PedalCalibrationProgress(
                    isGas, zeroKind, phase, stage, total, percent, stable, range, hold, attempt, rejectReason, attemptId));
            }

            return;
        }

        if (line.StartsWith("CAL0_CANDIDATE ", StringComparison.Ordinal) ||
            line.StartsWith("CALMAX_CANDIDATE ", StringComparison.Ordinal))
        {
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 4)
            {
                string channel = parts[1];
                bool isGas = channel == "T";
                int candidateZero = 0, candidateSpan = 0;
                uint attemptId = 0;
                bool hasAttemptId = false;
                bool parsedZero = false, parsedSpan = false;
                for (int i = 2; i < parts.Length; i++)
                {
                    if (parts[i].StartsWith("z=")) parsedZero = int.TryParse(parts[i][2..], out candidateZero);
                    else if (parts[i].StartsWith("s=")) parsedSpan = int.TryParse(parts[i][2..], out candidateSpan);
                    else if (parts[i].StartsWith("a="))
                        hasAttemptId = uint.TryParse(parts[i][2..], NumberStyles.None, CultureInfo.InvariantCulture, out attemptId);
                }

                // E8 O-9: a candidate without parsable coordinates is corrupt.
                if (!parsedZero || !parsedSpan) return;

                bool zeroKind = line.StartsWith("CAL0_CANDIDATE ", StringComparison.Ordinal);
                if (!hasAttemptId || attemptId != session.ConfirmedAttempt) return;
                if (channel.Length != 1 || channel[0] != session.AttemptCh) return;
                if (zeroKind != session.AttemptKindZero) return;
                CalibrationCandidate?.Invoke(this, new PedalCalibrationCandidate(isGas, zeroKind, candidateZero, candidateSpan, attemptId));
            }

            return;
        }

        if (line.StartsWith("CAL_ABORT ", StringComparison.Ordinal))
        {
            if (line.Length < 12 || (line[10] != 'B' && line[10] != 'T') || line[11] != ' ')
                return;
            char abortCh = line[10];
            var abortFields = PedalProtocol.ReadFields(line[12..]);
            if (abortFields is null ||
                !abortFields.TryGetValue("kind", out string? abortKind) ||
                !abortFields.TryGetValue("reason", out _) ||
                !abortFields.TryGetValue("a", out string? abortAText) ||
                !uint.TryParse(abortAText, NumberStyles.None, CultureInfo.InvariantCulture, out uint abortA))
                return;
            bool abortZeroKind = abortKind == "ZERO";
            if (!abortZeroKind && abortKind != "MAX") return;
            bool abortMatch = abortA == session.ConfirmedAttempt && abortCh == session.AttemptCh &&
                              abortZeroKind == session.AttemptKindZero;
            if (!abortMatch && session.RecoveryActive && abortA == session.ReadBackQ &&
                abortCh == (session.ReadBackIsGas ? 'T' : 'B') &&
                session.ReadBackOp is not null &&
                abortZeroKind == session.ReadBackOp.StartsWith("CAL0_", StringComparison.Ordinal))
                abortMatch = true;
            if (!abortMatch) return;
            session.ApplySince = null;
            session.HasPending = false;
            session.HasPendingGet = false;
            session.ResponseSince = null;
            session.RecoveryActive = false;
            session.RecoveryCancelCount = 0;
            session.CancelQueued = false;
            session.ConfirmedAttempt = 0;
            _hasCommitExpected = false;
            _savePending = false;
            CloseCalibrationDialogsLocked();
            if (session.State != PedalLinkState.Incompatible)
            {
                session.State = PedalLinkState.Refreshing;
                session.GetAttempts = 0;
                session.GetSeqCount = 0;
                RaiseState();
                SendAddressedGet(session, 0);
            }

            return;
        }

        if (line.StartsWith("ERR ", StringComparison.Ordinal) && line.IndexOf(" op=", StringComparison.Ordinal) >= 0)
        {
            HandleAddressedError(session, line);
            return;
        }

        if (line is "ERR timeout" or "ERR sensor" or "ERR heartbeat" or "ERR usb lost")
        {
            if (session.HasPending || session.HasPendingGet) return;
            session.ResponseSince = null;
            CloseCalibrationDialogsLocked();
            _csVal = 0;
            _savePending = false;
            session.State = PedalLinkState.Refreshing;
            RaiseState();
            SendGetWithTimeout(session);
            return;
        }

        if (line is "ERR early release" or "ERR unstable") return;

        if (line.StartsWith("ERR cal", StringComparison.Ordinal) ||
            line.StartsWith("ERR deprecated", StringComparison.Ordinal))
        {
            if (session.HasPending || session.HasPendingGet) return;
            session.ResponseSince = null;
            if (line.IndexOf("inactive", StringComparison.Ordinal) >= 0 ||
                line.IndexOf("busy", StringComparison.Ordinal) >= 0)
                CloseCalibrationDialogsLocked();
            else
                CalibrationErrorLine?.Invoke(this, line);
            if (session.State != PedalLinkState.Incompatible)
            {
                session.State = PedalLinkState.Refreshing;
                RaiseState();
                SendGetWithTimeout(session);
            }

            return;
        }

        if (line.StartsWith("DATA ", StringComparison.Ordinal))
        {
            HandleData(session, line);
            return;
        }

        if (line.StartsWith("STREAM ", StringComparison.Ordinal))
        {
            if (session.State == PedalLinkState.Ready &&
                ApplyTelemetry(PedalProtocol.ReadFields(line[7..]), full: false))
            {
                session.LastTelemetry = Tick();
                PublishSnapshotLocked(isFullData: false);
            }

            return;
        }

        bool ok = line == "OK" || line.StartsWith("OK ", StringComparison.Ordinal);
        bool error = line == "ERR" || line.StartsWith("ERR ", StringComparison.Ordinal);
        if (!ok && !error) return;

        if (session.State == PedalLinkState.Stream)
        {
            if (error)
            {
                ConnectionFailed(session, PedalResultKind.FirmwareError, line);
                return;
            }

            session.ResponseSince = null;
            session.State = PedalLinkState.Ready;
            session.LastTelemetry = Tick();
            RaiseState();
        }
        else if (session.State == PedalLinkState.Changing)
        {
            HandleChangingResult(session, line, ok, error);
        }
        else if (session.State == PedalLinkState.Refreshing && error)
        {
            if (session.HasPendingGet || session.HasPending) return;
            session.PendingPreset = null;
            // E9 N1: mirror the sibling Ready transitions — no request is
            // outstanding in Ready, so a stale ResponseSince must not fire
            // the response timer against a live session.
            session.ResponseSince = null;
            session.State = PedalLinkState.Ready;
            RaiseResult(PedalResultKind.FirmwareError, line);
            RaiseState();
        }
    }

    private void HandleAddressedError(Connection session, string line)
    {
        var errFields = PedalProtocol.ReadFields(line);
        string? errOp = null, errAText = null, errQText = null;
        uint errA = 0, errQ = 0;
        bool hasErrA = errFields is not null && errFields.TryGetValue("a", out errAText) &&
                       uint.TryParse(errAText, NumberStyles.None, CultureInfo.InvariantCulture, out errA);
        bool parsed = errFields is not null &&
                      errFields.TryGetValue("op", out errOp) &&
                      errFields.TryGetValue("q", out errQText) &&
                      uint.TryParse(errQText, NumberStyles.None, CultureInfo.InvariantCulture, out errQ);
        if (!parsed || errOp is null) return;
        errFields!.TryGetValue("ch", out string? errChText);

        if (errOp == "GET")
        {
            if (!session.HasPendingGet) return;
            bool flexErr = session.PendingGetA == uint.MaxValue;
            uint expectedGetA = session.PendingGetA;
            if (errQ != session.PendingGetQ ||
                (hasErrA && !(errA == expectedGetA ||
                  (flexErr && (errA == 0 || errA == session.ConfirmedAttempt || errA == session.ReadBackQ)))))
                return;
            session.HasPendingGet = false;
            session.ResponseSince = null;
            session.State = PedalLinkState.Refreshing;
            // E8 I-1: original counted GET errors toward the retry budget.
            session.GetAttempts++;
            RaiseState();
            SendAddressedGet(session, expectedGetA);
            return;
        }

        if (!session.HasPending || !hasErrA) return;
        uint expectedErrA = errOp.EndsWith("_START", StringComparison.Ordinal) ? 0 : session.PendingA;
        char errCh = errChText is { Length: 1 } ? errChText[0] : '?';
        if (errOp != session.PendingOp || errQ != session.PendingQ || errA != expectedErrA ||
            (session.PendingOp != "GET" && errCh != session.PendingCh))
            return;
        session.HasPending = false;
        session.ResponseSince = null;
        bool terminalSave = errOp == "CAL_SAVE";
        if (terminalSave) { _savePending = false; session.ConfirmedAttempt = 0; }
        if (!terminalSave && session.CancelQueued && session.ConfirmedAttempt != 0)
        {
            string queuedOp = session.CancelOp!;
            bool queuedGas = session.CancelIsGas;
            session.CancelQueued = false;
            string? cmd = CalibrationAttemptCommand(queuedOp, queuedGas);
            if (cmd is not null) SendChange(cmd);
            return;
        }

        if (errOp.EndsWith("_RETRY", StringComparison.Ordinal))
        {
            // Original: refused RETRY leaves Preview untouched (no dialog error).
        }
        else if (line.IndexOf("inactive", StringComparison.Ordinal) >= 0 ||
                 line.IndexOf("busy", StringComparison.Ordinal) >= 0)
        {
            CloseCalibrationDialogsLocked();
        }
        else
        {
            CalibrationErrorLine?.Invoke(this, line);
        }

        if (session.State != PedalLinkState.Incompatible)
        {
            session.State = PedalLinkState.Refreshing;
            // E8 I-1: original reset the retry counter on addressed ERR.
            session.GetAttempts = 0;
            RaiseState();
            SendAddressedGet(session, terminalSave ? 0 : session.ConfirmedAttempt);
        }
    }

    private void HandleData(Connection session, string line)
    {
        if (session.State != PedalLinkState.Version && session.State != PedalLinkState.Refreshing) return;
        bool connecting = session.State == PedalLinkState.Version;
        var fields = PedalProtocol.ReadFields(line[5..]);

        if (session.HasPendingGet)
        {
            bool earlyMatch = false;
            if (fields is not null)
            {
                bool flexEarly = session.PendingGetA == uint.MaxValue;
                earlyMatch = PedalProtocol.TryParseUintField(fields, "q", out uint dq) &&
                             PedalProtocol.TryParseUintField(fields, "a", out uint da) &&
                             dq == session.PendingGetQ &&
                             (da == session.PendingGetA ||
                              (flexEarly && (da == 0 || da == session.ConfirmedAttempt || da == session.ReadBackQ)));
            }

            if (!earlyMatch) return;
        }

        if (fields is null)
        {
            DataFormatFailure(session, "duplicate field");
            return;
        }

        bool hasVersion = fields.TryGetValue("ver", out string? version);
        bool hasProto = fields.TryGetValue("proto", out string? proto);
        if (!hasProto || string.IsNullOrEmpty(proto))
        {
            DataFormatFailure(session, "missing proto");
            return;
        }

        if (!PedalProtocol.IsValidVersion(proto))
        {
            DataFormatFailure(session, "invalid proto");
            return;
        }

        if (!hasVersion || !PedalProtocol.IsValidVersion(version))
        {
            DataFormatFailure(session, "invalid ver");
            return;
        }

        if (!PedalProtocol.TryPedal(fields, "B", true, out _) ||
            !PedalProtocol.TryPedal(fields, "T", true, out _))
        {
            DataFormatFailure(session, "invalid pedal");
            return;
        }

        if (proto != PedalProtocol.ProtocolVersion)
        {
            EnterIncompatibleLocked(session, PedalResultKind.IncompatibleProtocol, proto);
            return;
        }

        if (!fields.TryGetValue("axmax", out string? axmaxText) ||
            !int.TryParse(axmaxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int axmax))
        {
            DataFormatFailure(session, "missing axmax");
            return;
        }

        if (axmax != PedalProtocol.AxisMax)
        {
            EnterIncompatibleLocked(session, PedalResultKind.IncompatibleAxisRange, axmaxText);
            return;
        }

        if (fields.TryGetValue("calapi", out string? calapiText) &&
            int.TryParse(calapiText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int calapiVal) &&
            calapiVal != 1)
        {
            EnterIncompatibleLocked(session, PedalResultKind.IncompatibleCalApi, calapiText);
            return;
        }

        uint dataQ = 0, dataA = 0;
        bool hasDataQ = PedalProtocol.TryParseUintField(fields, "q", out dataQ);
        bool hasDataA = PedalProtocol.TryParseUintField(fields, "a", out dataA);
        bool flexGet = session.HasPendingGet && session.PendingGetA == uint.MaxValue;
        bool addressedMatch = session.HasPendingGet && hasDataQ && hasDataA &&
                              dataQ == session.PendingGetQ &&
                              (dataA == session.PendingGetA ||
                               (flexGet && (dataA == 0 || dataA == session.ConfirmedAttempt ||
                                            dataA == session.ReadBackQ)));
        bool allowCalibrationConfirm = (!session.HasPendingGet || addressedMatch) &&
                                       !(flexGet && hasDataA && dataA != 0);
        if (!ApplyTelemetry(fields, full: true, allowCalibrationConfirm))
        {
            DataFormatFailure(session, "invalid snapshot");
            return;
        }

        session.FormatAttempts = 0;
        _firmwareVersion = version;
        bool wasPendingGet = session.HasPendingGet;
        if (addressedMatch) session.HasPendingGet = false;
        session.LastTelemetry = Tick();
        if (wasPendingGet && !addressedMatch)
        {
            PublishSnapshotLocked(isFullData: true);
            return;
        }

        session.GetAttempts = 0;
        session.GetSeqCount = 0;
        session.ResponseSince = null;
        session.State = connecting ? PedalLinkState.Stream : PedalLinkState.Ready;

        if (addressedMatch && flexGet && hasDataA && dataA != 0)
        {
            session.ConfirmedAttempt = dataA;
            session.AttemptCh = session.ReadBackIsGas ? 'T' : 'B';
            if (session.ReadBackOp is not null && session.ReadBackOp.StartsWith("CAL", StringComparison.Ordinal))
                session.AttemptKindZero = session.ReadBackOp.StartsWith("CAL0_", StringComparison.Ordinal);
            if (session.RecoveryCancelCount >= 2)
            {
                session.RecoveryActive = false;
                // E8 F5: same NotConfirmed contract as the main flex branch.
                if (session.ReadBackOp == "CAL_SAVE" && _savePending)
                {
                    _savePending = false;
                    CalibrationSaveCompleted?.Invoke(this,
                        new PedalCalibrationSaveCompleted(_savePendingGas, _saveKindZero, PedalSaveOutcome.NotConfirmed));
                }
                else
                {
                    CalibrationErrorLine?.Invoke(this, "ERR cal stale ch=" + session.AttemptCh);
                }
                session.GetSeqCount = 0;
                session.State = PedalLinkState.Refreshing;
                RaiseState();
                PublishSnapshotLocked(isFullData: true);
                SendAddressedGetFlex(session);
                return;
            }

            session.RecoveryCancelCount++;
            string? cancelCmd = session.ReadBackCancelOp is not null
                ? CalibrationAttemptCommand(session.ReadBackCancelOp, session.ReadBackIsGas)
                : null;
            RaiseState();
            PublishSnapshotLocked(isFullData: true);
            if (cancelCmd is not null) SendChange(cancelCmd);
            if (session.ReadBackOp is not null &&
                (session.ReadBackOp.EndsWith("_COMMIT", StringComparison.Ordinal) ||
                 session.ReadBackOp == "CAL_SAVE"))
            {
                _hasCommitExpected = false;
                if (session.ReadBackOp == "CAL_SAVE")
                {
                    // E8 O-4: our own recovery cancel (sent above) ends the
                    // save; that is NotConfirmed, not a firmware refusal.
                    if (_savePending)
                    {
                        _savePending = false;
                        CalibrationSaveCompleted?.Invoke(this,
                            new PedalCalibrationSaveCompleted(_savePendingGas, _saveKindZero, PedalSaveOutcome.NotConfirmed));
                    }
                }
                else
                {
                    CalibrationErrorLine?.Invoke(this, "ERR cal stale ch=" + (session.ReadBackIsGas ? 'T' : 'B'));
                }
            }

            return;
        }

        if (addressedMatch && flexGet && hasDataA && dataA == 0 &&
            session.ReadBackOp is not null && session.ReadBackOp.EndsWith("_COMMIT", StringComparison.Ordinal))
        {
            _hasCommitExpected = false;
            CalibrationErrorLine?.Invoke(this, "ERR cal stale ch=" + (session.ReadBackIsGas ? 'T' : 'B'));
        }

        if (addressedMatch && hasDataA && dataA == 0) session.RecoveryActive = false;

        if (addressedMatch && session.CancelQueued)
        {
            session.CancelQueued = false;
            if (hasDataA && dataA != 0 && dataA == session.ConfirmedAttempt)
            {
                string queuedOp2 = session.CancelOp!;
                bool queuedGas2 = session.CancelIsGas;
                RaiseState();
                PublishSnapshotLocked(isFullData: true);
                string? queuedCmd = CalibrationAttemptCommand(queuedOp2, queuedGas2);
                if (queuedCmd is not null) SendChange(queuedCmd);
                return;
            }
        }

        RaiseState();
        PublishSnapshotLocked(isFullData: true);

        if (connecting)
        {
            try { _saveLastPort(session.Link.PortName); } catch { }
            RaiseResult(PedalResultKind.None);
            SendWithTimeout(session, "STREAM ON");
        }
    }

    private void DataFormatFailure(Connection session, string detail)
    {
        session.ApplySince = null;
        session.ResponseSince = null;
        session.FormatAttempts++;
        if (session.FormatAttempts < 3)
        {
            SendGetWithTimeout(session);
        }
        else
        {
            session.FormatAttempts = 0;
            ConnectionFailed(session, PedalResultKind.FirmwareError, "DATA: " + detail);
        }
    }

    private void HandleChangingResult(Connection session, string line, bool ok, bool error)
    {
        if (session.HasPending && line.IndexOf(" op=", StringComparison.Ordinal) < 0) return;

        string? matchedOp = null;
        bool terminalAttempt = false;
        if (ok && line.IndexOf(" op=", StringComparison.Ordinal) >= 0)
        {
            var ackFields = PedalProtocol.ReadFields(line);
            string? ackOp = null;
            uint ackA = 0, ackQ = 0;
            bool parsedAck = ackFields is not null &&
                             ackFields.TryGetValue("op", out ackOp) &&
                             ackFields.TryGetValue("a", out string? ackAText) &&
                             ackFields.TryGetValue("q", out string? ackQText) &&
                             uint.TryParse(ackAText, NumberStyles.None, CultureInfo.InvariantCulture, out ackA) &&
                             uint.TryParse(ackQText, NumberStyles.None, CultureInfo.InvariantCulture, out ackQ);
            if (!parsedAck || !session.HasPending) return;
            ackFields!.TryGetValue("ch", out string? ackChText);
            char ackCh = ackChText is { Length: 1 } ? ackChText[0] : '?';
            bool isStartOrRetry = ackOp!.EndsWith("_START", StringComparison.Ordinal) ||
                                  ackOp.EndsWith("_RETRY", StringComparison.Ordinal);
            uint expectedAckA = isStartOrRetry ? ackQ : session.PendingA;
            if (ackOp != session.PendingOp || ackQ != session.PendingQ ||
                ackA != expectedAckA ||
                (session.PendingOp != "GET" && ackCh != session.PendingCh))
                return;
            matchedOp = session.PendingOp;
            session.HasPending = false;
            if (isStartOrRetry)
            {
                session.ConfirmedAttempt = ackA;
                session.AttemptCh = session.PendingCh;
                session.AttemptKindZero = ackOp.StartsWith("CAL0_", StringComparison.Ordinal);
                CalibrationStarted?.Invoke(this, new PedalCalibrationStarted(ackOp, ackCh, ackA));
            }

            if (matchedOp.EndsWith("_COMMIT", StringComparison.Ordinal))
            {
                int cz = 0, csp = 0, csz = 0, css = 0;
                bool coordsOk = PedalProtocol.TryField(ackFields, "z", -7999999, 7999999, out cz) &&
                                PedalProtocol.TryField(ackFields, "s", 1000, 10000000, out csp) &&
                                PedalProtocol.TryField(ackFields, "sz", -7999999, 7999999, out csz) &&
                                PedalProtocol.TryField(ackFields, "ss", 1000, 10000000, out css);
                _hasCommitExpected = coordsOk;
                if (coordsOk)
                {
                    _commitExpectedZ = cz; _commitExpectedS = csp;
                    _commitExpectedSz = csz; _commitExpectedSs = css;
                    _commitExpectedGas = ackCh == 'T';
                }
            }

            terminalAttempt = matchedOp == "CAL_SAVE" ||
                              matchedOp.EndsWith("_CANCEL", StringComparison.Ordinal);
            if (!terminalAttempt && session.CancelQueued && session.ConfirmedAttempt != 0)
            {
                string queuedOp = session.CancelOp!;
                bool queuedGas = session.CancelIsGas;
                session.CancelQueued = false;
                string? cmd = CalibrationAttemptCommand(queuedOp, queuedGas);
                if (cmd is not null) SendChange(cmd);
                return;
            }
        }

        // E10 acceptance fix: a failed in-flight write drops any armed (never-sent)
        // edit — it must not be sent after the recovery read-back. The failed
        // command itself is likewise never retried automatically.
        if (error) session.ApplySince = null;
        RaiseResult(error ? PedalResultKind.FirmwareError : PedalResultKind.None, error ? line : null);
        if (error) _connection?.PendingPreset = null;
        session.State = PedalLinkState.Refreshing;
        session.GetAttempts = 0;
        RaiseState();
        if (matchedOp is not null && IsCalibrationOp(matchedOp))
            SendAddressedGet(session, terminalAttempt ? 0 : session.ConfirmedAttempt);
        else
            SendGetWithTimeout(session);
    }

    // ---------------- telemetry apply (original ApplyTelemetry) ----------------

    private bool ApplyTelemetry(Dictionary<string, string>? fields, bool full, bool allowCalibrationConfirm = true)
    {
        if (fields is null) return false;
        if (!PedalProtocol.TryPedal(fields, "B", full, out var brake) ||
            !PedalProtocol.TryPedal(fields, "T", full, out var throttle)) return false;

        int cs = 0, saved = 0, known = 0, maxknown = 0, gen = 0, flash = 0;
        uint rev = 0;
        int nszB = 0, nssB = 0, nszT = 0, nssT = 0;
        if (full)
        {
            if (!PedalProtocol.TryField(fields, "cs", 0, 2, out cs) ||
                !PedalProtocol.TryField(fields, "calapi", 1, 1, out _) ||
                !PedalProtocol.TryField(fields, "saved", 0, 1, out saved) ||
                !PedalProtocol.TryField(fields, "known", 0, 3, out known) ||
                !PedalProtocol.TryField(fields, "maxknown", 0, 3, out maxknown) ||
                !PedalProtocol.TryField(fields, "gen", 0, 65535, out gen) ||
                !PedalProtocol.TryField(fields, "flash", 0, 1, out flash) ||
                !PedalProtocol.TryParseUintField(fields, "rev", out rev) ||
                (saved == 0 && (known != 0 || maxknown != 0)) ||
                !PedalProtocol.TryField(fields, "szB", -7999999, 7999999, out nszB) ||
                !PedalProtocol.TryField(fields, "ssB", 1000, 10000000, out nssB) ||
                !PedalProtocol.TryField(fields, "szT", -7999999, 7999999, out nszT) ||
                !PedalProtocol.TryField(fields, "ssT", 1000, 10000000, out nssT))
                return false;
            long topB = (long)brake.Zero + brake.Span;
            long topT = (long)throttle.Zero + throttle.Span;
            long topSB = (long)nszB + nssB;
            long topST = (long)nszT + nssT;
            const long rawLimit = 8000000;
            if (!(topB > -rawLimit && topB < rawLimit && topT > -rawLimit && topT < rawLimit &&
                  topSB > -rawLimit && topSB < rawLimit && topST > -rawLimit && topST < rawLimit) ||
                (cs == 0 && saved == 1) || (cs == 1 && saved == 0) ||
                (saved == 0 && gen != 0))
                return false;
            if (saved == 0 && !(nszB == 0 && nssB == 1500000 && nszT == 0 && nssT == 450000))
                return false;
            bool hasQ = fields.ContainsKey("q"), hasA = fields.ContainsKey("a");
            if (hasQ != hasA) return false;
            if (hasQ && (!PedalProtocol.TryParseUintField(fields, "q", out _) ||
                         !PedalProtocol.TryParseUintField(fields, "a", out _)))
                return false;
        }

        if (full) _compatibleTelemetryReceived = true;

        if (full)
        {
            _csVal = cs;
            _savedVal = saved;
            _knownMask = known;
            _maxKnownMask = maxknown;
            _genVal = gen;
            _flashVal = flash;
            _revVal = rev;
            _calApiSupported = true;
            _szB = nszB; _ssB = nssB; _szT = nszT; _ssT = nssT;
        }

        if (full && allowCalibrationConfirm) VerifyCalibrationSave();
        if (full && allowCalibrationConfirm)
            ConfirmCalibrationPreview(brake.Zero, brake.Span, throttle.Zero, throttle.Span);

        _rawB = brake.Raw; _axisB = brake.Axis; _zeroB = brake.Zero; _validB = brake.Valid == 1;
        _rawT = throttle.Raw; _axisT = throttle.Axis; _zeroT = throttle.Zero; _validT = throttle.Valid == 1;

        if (full)
        {
            bool brakePointsChanged = !PedalProtocol.SamePoints(_customB, brake.Points);
            bool throttlePointsChanged = !PedalProtocol.SamePoints(_customT, throttle.Points);
            _spanB = brake.Span; _spanT = throttle.Span;
            if (brakePointsChanged) _customB = brake.Points!;
            if (throttlePointsChanged) _customT = throttle.Points!;
            _dzB = brake.Deadzone; _dzT = throttle.Deadzone;
            _curveB = brake.Curve; _curveT = throttle.Curve;
        }

        var connection = _connection;
        var pending = connection?.PendingPreset;
        if (pending is not null && full && pending.Session == connection)
        {
            int[] pedalPoints = pending.IsGas ? throttle.Points! : brake.Points!;
            int pedalCurve = pending.IsGas ? throttle.Curve : brake.Curve;
            bool pointsMatch = PedalProtocol.SamePoints(pedalPoints, pending.RequestedPoints);
            bool curveMatch = pedalCurve == pending.ExpectedCurve;
            if (pointsMatch && curveMatch)
                PresetSelectionConfirmed?.Invoke(this, (pending.IsGas, pending.PresetName));
            if (connection is not null) connection.PendingPreset = null;
        }

        return true;
    }

    private void VerifyCalibrationSave()
    {
        if (!_savePending) return;
        int actualZero = _savePendingGas ? _szT : _szB;
        int actualSpan = _savePendingGas ? _ssT : _ssB;
        int channelBit = _savePendingGas ? 2 : 1;
        int otherBit = _savePendingGas ? 1 : 2;
        bool maxMaskOk = ((_maxKnownMask & otherBit) == (_saveBaselineMaxKnown & otherBit)) &&
                         (_saveKindZero
                             ? ((_maxKnownMask & channelBit) == (_saveBaselineMaxKnown & channelBit))
                             : ((_maxKnownMask & channelBit) == channelBit));
        int actualOtherZ = _savePendingGas ? _szB : _szT;
        int actualOtherS = _savePendingGas ? _ssB : _ssT;
        bool neighborOk = actualOtherZ == _saveBaselineOtherZ && actualOtherS == _saveBaselineOtherS;
        bool knownOk = _knownMask == (_saveBaselineKnown | channelBit);
        bool saved = _csVal == 1 && _savedVal == 1 && _flashVal == 0 &&
                     _genVal == _saveExpectedGen &&
                     knownOk && maxMaskOk && neighborOk &&
                     actualZero == _saveExpectedZ && actualSpan == _saveExpectedS;
        bool provenRefused = !saved && _savedVal == _saveBaselineSavedVal && _flashVal == 0 &&
                             _genVal == _saveBaselineGen &&
                             _knownMask == _saveBaselineKnown &&
                             _maxKnownMask == _saveBaselineMaxKnown &&
                             actualZero == _saveBaselineSelfZ && actualSpan == _saveBaselineSelfS &&
                             actualOtherZ == _saveBaselineOtherZ && actualOtherS == _saveBaselineOtherS &&
                             _csVal == 1;
        _savePending = false;
        var outcome = saved ? PedalSaveOutcome.Saved
            : provenRefused ? PedalSaveOutcome.ProvenRefused
            : PedalSaveOutcome.NotConfirmed;
        CalibrationSaveCompleted?.Invoke(this, new PedalCalibrationSaveCompleted(
            _savePendingGas, _saveKindZero, outcome));
    }

    private void ConfirmCalibrationPreview(int effZeroB, int effSpanB, int effZeroT, int effSpanT)
    {
        if (_csVal != 2) return;
        if (!AwaitingCalibrationPreview) return;
        if (!_hasCommitExpected) return;
        int ez = _commitExpectedGas ? effZeroT : effZeroB;
        int es = _commitExpectedGas ? effSpanT : effSpanB;
        if (ez != _commitExpectedZ || es != _commitExpectedS)
        {
            _hasCommitExpected = false;
            CalibrationErrorLine?.Invoke(this, "ERR cal stale ch=" + (_commitExpectedGas ? "T" : "B"));
            return;
        }

        CalibrationPreviewReady?.Invoke(this, EventArgs.Empty);
    }

    private void CloseCalibrationDialogsLocked()
    {
        CalibrationClosedByDevice?.Invoke(this, EventArgs.Empty);
        _savePending = false;
    }

    // E9 U14: single O-6 incompatible transition (proto/axmax/calapi).
    // Order preserved verbatim: clear pending, close dialogs, result, state.
    // No fault guard here — a close-event fault falls to the OnLinkLine
    // I-3 teardown, exactly as at the three former inline sites.
    private void EnterIncompatibleLocked(Connection session, PedalResultKind kind, string? detail)
    {
        session.ApplySince = null;
        session.ResponseSince = null;
        session.State = PedalLinkState.Incompatible;
        session.HasPending = false;
        session.HasPendingGet = false;
        CloseCalibrationDialogsLocked();
        RaiseResult(kind, detail);
        RaiseState();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }

        try { _loopCts.Cancel(); } catch { }
        lock (_sync) { _timer?.Dispose(); _timer = null; }
        Disconnect();
        try { _loopCts.Dispose(); } catch { }
    }
}
