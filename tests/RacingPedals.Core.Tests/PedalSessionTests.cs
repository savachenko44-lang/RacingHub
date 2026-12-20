using RacingPedals.Core;

namespace RacingPedals.Core.Tests;

public sealed class PedalSessionTests
{
    private sealed class Harness : IDisposable
    {
        public int Now;
        public FakePedalsTransport Transport { get; } = new();
        public string? SavedPort;
        public PedalSession Session { get; }
        public List<PedalCalibrationStarted> Started { get; } = [];
        public List<PedalCalibrationCandidate> Candidates { get; } = [];
        public List<PedalCalibrationSaveCompleted> Saves { get; } = [];
        public List<PedalCommandResult> Results { get; } = [];
        public List<PedalCalibrationProgress> Progress { get; } = [];
        public List<string> Errors { get; } = [];
        public List<PedalSnapshot?> Snapshots { get; } = [];
        public int PreviewReadyCount;
        public int ClosedByDeviceCount;

        public Harness()
        {
            Session = new PedalSession(Transport, () => SavedPort, p => SavedPort = p, () => Now);
            Session.CalibrationStarted += (_, e) => Started.Add(e);
            Session.CalibrationCandidate += (_, e) => Candidates.Add(e);
            Session.CalibrationSaveCompleted += (_, e) => Saves.Add(e);
            Session.CommandResult += (_, e) => Results.Add(e);
            Session.CalibrationPreviewReady += (_, _) => PreviewReadyCount++;
            Session.CalibrationProgress += (_, e) => Progress.Add(e);
            Session.CalibrationErrorLine += (_, e) => Errors.Add(e);
            Session.CalibrationClosedByDevice += (_, _) => ClosedByDeviceCount++;
            Session.SnapshotChanged += (_, e) => Snapshots.Add(e);
        }

        public FakePedalLink ConnectReady()
        {
            Assert.True(Session.Connect("COM3"));
            var link = Transport.LastLink!;
            Assert.Contains("GET", link.Written);
            link.Inject(PedalTestData.FullData());
            Assert.Contains("STREAM ON", link.Written);
            link.Inject("OK");
            Assert.Equal(PedalLinkState.Ready, Session.State);
            Assert.True(Session.CanEditDevice);
            return link;
        }

        public void Dispose() => Session.Dispose();
    }

    [Fact]
    public void Handshake_ValidData_ThenReadyAndLastPortSaved()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.Equal("COM3", h.SavedPort);
        Assert.NotNull(h.Session.Snapshot);
        Assert.True(h.Session.Snapshot!.CompatibleReceived);
        Assert.Equal(1500000, h.Session.Snapshot.Brake.Span);

        link.Inject(PedalTestData.Stream(axB: 32768, rawB: 750000));
        Assert.Equal(32768, h.Session.Snapshot.Brake.Axis);
    }

    [Fact]
    public void Handshake_IncompatibleProtocol_BlocksEditing()
    {
        using var h = new Harness();
        Assert.True(h.Session.Connect("COM3"));
        var link = h.Transport.LastLink!;
        link.Inject(PedalTestData.FullData().Replace("proto=2.0.0", "proto=1.2.5"));
        Assert.Equal(PedalLinkState.Incompatible, h.Session.State);
        Assert.False(Session_CanEdit(h.Session));
        Assert.Contains(h.Results, r => r.Kind == PedalResultKind.IncompatibleProtocol);
    }

    private static bool Session_CanEdit(PedalSession s) => s.CanEditDevice;

    [Fact]
    public void DeadzoneApply_Debounced400ms_SendsCombinedSet()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        int before = link.Written.Length;
        Assert.True(h.Session.QueueApply(dzB: 5, dzT: 3, curveB: 0, curveT: 4));
        h.Now += 399;
        h.Session.ProcessTimersForTest();
        Assert.Equal(before, link.Written.Length);

        h.Now += 1;
        h.Session.ProcessTimersForTest();
        Assert.Contains("SET dzB=5 dzT=3 curveB=0 curveT=4", link.Written);
    }

    [Fact]
    public void CalibrationZero_FullCycle_SaveConfirmedByAddressedGet()
    {
        using var h = new Harness();
        var link = h.ConnectReady();

        Assert.True(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        Assert.Contains("CAL0_START B q=1", link.Written);
        link.Inject("OK op=CAL0_START ch=B a=1 q=1");
        Assert.Single(h.Started);
        Assert.Equal(1u, h.Started[0].AttemptId);
        // Addressed confirmation GET follows the ACK.
        Assert.Contains("GET q=2", link.Written);
        link.Inject(PedalTestData.FullData(extra: " q=2 a=1", cs: 2));

        link.Inject("CAL0_CANDIDATE B z=100 s=1499900 a=1");
        var candidate = Assert.Single(h.Candidates);
        Assert.Equal(100, candidate.CandidateZero);

        Assert.True(h.Session.TrySendCalibrationAttempt("CAL0_COMMIT", isGas: false));
        Assert.Contains("CAL0_COMMIT B a=1 q=3", link.Written);
        link.Inject("OK op=CAL0_COMMIT ch=B a=1 q=3 z=100 s=1499900 sz=100 ss=1499900");
        Assert.Contains("GET q=4", link.Written);

        h.Session.AwaitingCalibrationPreview = true;
        link.Inject(PedalTestData.FullData(extra: " q=4 a=1", cs: 2, zB: 100, sB: 1499900));
        Assert.Equal(1, h.PreviewReadyCount);

        Assert.True(h.Session.TrySaveCalibration(zeroKind: true, isGas: false, candidateZero: 100, candidateSpan: 1499900));
        Assert.Contains("CAL_SAVE B 100 1499900 a=1 q=5", link.Written);
        link.Inject("OK op=CAL_SAVE ch=B a=1 q=5");
        Assert.Contains("GET q=6", link.Written);

        link.Inject(PedalTestData.FullData(
            extra: " q=6 a=0", cs: 1, gen: 8, zB: 100, sB: 1499900, szB: 100, ssB: 1499900));
        var save = Assert.Single(h.Saves);
        Assert.Equal(PedalSaveOutcome.Saved, save.Outcome);
        Assert.False(save.IsGas);
        Assert.True(save.ZeroKind);
    }

    [Fact]
    public void CalibrationSave_UnchangedSnapshot_IsProvenRefused()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        link.Inject("OK op=CAL0_START ch=B a=1 q=1");
        link.Inject(PedalTestData.FullData(extra: " q=2 a=1", cs: 2));
        link.Inject("CAL0_CANDIDATE B z=100 s=1499900 a=1");
        Assert.True(h.Session.TrySendCalibrationAttempt("CAL0_COMMIT", isGas: false));
        link.Inject("OK op=CAL0_COMMIT ch=B a=1 q=3 z=100 s=1499900 sz=100 ss=1499900");
        h.Session.AwaitingCalibrationPreview = true;
        link.Inject(PedalTestData.FullData(extra: " q=4 a=1", cs: 2, zB: 100, sB: 1499900));
        Assert.True(h.Session.TrySaveCalibration(zeroKind: true, isGas: false, 100, 1499900));
        link.Inject("OK op=CAL_SAVE ch=B a=1 q=5");
        // Flash kept the old record entirely (gen/baseline pairs unchanged).
        link.Inject(PedalTestData.FullData(extra: " q=6 a=0", cs: 1, gen: 7));
        var save = Assert.Single(h.Saves);
        Assert.Equal(PedalSaveOutcome.ProvenRefused, save.Outcome);
    }

    [Fact]
    public void StaleCandidate_Ignored()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        link.Inject("OK op=CAL0_START ch=B a=1 q=1");
        link.Inject(PedalTestData.FullData(extra: " q=2 a=1", cs: 2));
        link.Inject("CAL0_CANDIDATE B z=100 s=1499900 a=99");
        Assert.Empty(h.Candidates);
        link.Inject("CAL0_CANDIDATE T z=100 s=1499900 a=1");
        Assert.Empty(h.Candidates);
    }

    [Fact]
    public void PresetSelection_ConfirmedOnlyByFullData()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        var confirmed = new List<(bool, string)>();
        h.Session.PresetSelectionConfirmed += (_, e) => confirmed.Add(e);

        int[] points = [0, 1000, 2000, 3000, 4000, 5000, 6000, 7000, 65535];
        Assert.True(h.Session.TryApplyPresetCurve(false, "Mine", points));
        Assert.Contains(link.Written, w => w.StartsWith("SETCURVE B 0,1000,"));

        string custom = string.Join(",", points);
        link.Inject(PedalTestData.Stream());
        Assert.Empty(confirmed);
        link.Inject("OK");
        link.Inject(PedalTestData.FullData(cB: 4, customB: custom));
        Assert.Single(confirmed);
        Assert.Equal((false, "Mine"), confirmed[0]);
    }

    [Fact]
    public void ManualDisconnect_SuppressesAutoConnect()
    {
        using var h = new Harness();
        h.ConnectReady();
        h.Session.DisconnectManually();
        Assert.True(h.Session.AutoConnectSuppressed);
        Assert.False(h.Session.TryAutoConnectOnce());
    }

    private static void WaitClosingFinished(PedalSession session)
    {
        long deadline = Environment.TickCount64 + 2000;
        while (session.IsBusyClosing && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(10);
        }

        Assert.False(session.IsBusyClosing);
    }

    [Fact]
    public void Dispose_ThenTryAutoConnectOnce_DoesNotProbeOrOpen()
    {
        var h = new Harness();
        h.ConnectReady();
        int opens = 0;
        h.Transport.OpenInterceptor = _ => Interlocked.Increment(ref opens);
        h.Session.Dispose();
        WaitClosingFinished(h.Session);

        Assert.False(h.Session.TryAutoConnectOnce());
        Assert.Equal(0, Volatile.Read(ref opens));

        h.Session.Dispose();
    }

    [Fact]
    public void Dispose_AsyncLinkClose_DoesNotScheduleAutoConnect()
    {
        var h = new Harness();
        h.ConnectReady();
        int opens = 0;
        h.Transport.OpenInterceptor = _ => Interlocked.Increment(ref opens);
        h.Session.Dispose();
        WaitClosingFinished(h.Session);

        // The fake link raises Closed asynchronously; FinishReader must not
        // schedule an auto-connect probe after disposal.
        Thread.Sleep(300);
        Assert.Equal(0, Volatile.Read(ref opens));
    }

    [Fact]
    public void Probe_OkAndIncompatible_AndBusy()
    {
        using var h = new Harness();
        h.Transport.AutoDataReply = PedalTestData.FullData();
        var realClock = new PedalSession(h.Transport, () => null, _ => { });
        Assert.Equal(PedalProbeResult.Ok, realClock.ProbePort("COM3"));

        h.Transport.AutoDataReply = PedalTestData.FullData().Replace("proto=2.0.0", "proto=9.9.9");
        Assert.Equal(PedalProbeResult.Incompatible, realClock.ProbePort("COM3"));

        h.Transport.OpenFailures["COM9"] = "busy";
        Assert.Equal(PedalProbeResult.Busy, realClock.ProbePort("COM9"));
        realClock.Dispose();
    }

    [Fact]
    public void ResetAndFormat_SendOriginalCommands()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.SendResetAll());
        Assert.Contains("RESET", link.Written);
        link.Inject("OK");
        link.Inject(PedalTestData.FullData());
        Assert.True(h.Session.SendFormat());
        Assert.Contains("FORMAT", link.Written);
    }

    [Fact]
    public void PhysicalClose_DisconnectsSession()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        link.SimulateClose();
        bool disconnected = false;
        for (int i = 0; i < 200 && !disconnected; i++)
        {
            Thread.Sleep(5);
            disconnected = !h.Session.IsConnected;
        }

        Assert.True(disconnected);
    }

    // ---- E8 (RH-13/RH-14): restored original scenarios + regression tests ----

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 3000)
    {
        int waited = 0;
        while (!condition() && waited < timeoutMs)
        {
            Thread.Sleep(5);
            waited += 5;
        }

        Assert.True(condition(), "condition not met within timeout");
    }

    private static uint LastAddressedGetQ(FakePedalLink link)
    {
        for (int i = link.Written.Length - 1; i >= 0; i--)
        {
            string w = link.Written[i];
            if (w.StartsWith("GET q=", StringComparison.Ordinal) &&
                uint.TryParse(w[6..], out uint q))
                return q;
        }

        throw new InvalidOperationException("no addressed GET written");
    }

    /// <summary>Drives a zero calibration to Preview (SAVE not yet sent).</summary>
    private static FakePedalLink DriveZeroToPreview(Harness h)
    {
        var link = h.ConnectReady();
        Assert.True(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        link.Inject("OK op=CAL0_START ch=B a=1 q=1");
        link.Inject(PedalTestData.FullData(extra: " q=2 a=1", cs: 2));
        link.Inject("CAL0_CANDIDATE B z=100 s=1499900 a=1");
        Assert.Single(h.Candidates);
        Assert.True(h.Session.TrySendCalibrationAttempt("CAL0_COMMIT", isGas: false));
        link.Inject("OK op=CAL0_COMMIT ch=B a=1 q=3 z=100 s=1499900 sz=100 ss=1499900");
        h.Session.AwaitingCalibrationPreview = true;
        link.Inject(PedalTestData.FullData(extra: " q=4 a=1", cs: 2, zB: 100, sB: 1499900));
        Assert.Equal(1, h.PreviewReadyCount);
        return link;
    }

    [Fact]
    public void E8_GetAttempts_GetErrorIncrementsCounter()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        h.Transport.Candidates.Clear();

        // Addressed confirmation GET after START; two addressed GET errors
        // must count toward the retry budget (original :3201, lost in port).
        Assert.True(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        link.Inject("OK op=CAL0_START ch=B a=1 q=1");
        uint getQ = LastAddressedGetQ(link);
        link.Inject($"ERR op=GET ch=B a=1 q={getQ}");
        getQ = LastAddressedGetQ(link);
        link.Inject($"ERR op=GET ch=B a=1 q={getQ}");
        Assert.True(h.Session.IsConnected);

        // Budget exhausted by the counter: the next response timeout is a
        // NoResponse disconnect. Without the increment the retry branch
        // would instead run into the GET-sequence budget
        // (GetBudgetExhausted) — the kinds distinguish the restored counter.
        h.Now += 1000;
        h.Session.ProcessTimersForTest();
        Assert.False(h.Session.IsConnected);
        Assert.Contains(h.Results, r => r.Kind == PedalResultKind.NoResponse);
        Assert.DoesNotContain(h.Results, r => r.Kind == PedalResultKind.GetBudgetExhausted);
    }

    // E8 F3 (test fidelity note): this pins the reentrant interleaving where
    // the manual disconnect lands inside the landing Open on the same thread.
    // A cross-thread DisconnectManually during Open instead blocks on _sync
    // and disconnects right after the transient landing; the final state
    // (manual disconnect wins) is the same, closed by the atomic
    // validate+land lock and the post-Open attempt revalidation.
    [Fact]
    public void E8_ManualDisconnectDuringAutoConnectOpen_ManualWins()
    {
        using var h = new Harness();
        h.Transport.AutoDataReply = PedalTestData.FullData();
        // Open #1 = probe; Open #2 = landing connect.
        h.Transport.OpenInterceptor = n =>
        {
            if (n == 2) h.Session.DisconnectManually();
        };

        Assert.False(h.Session.TryAutoConnectOnce());
        Assert.False(h.Session.IsConnected);
        Assert.True(h.Session.AutoConnectSuppressed);
    }

    [Fact]
    public void E8_HandlerException_DisconnectsSessionAndPreservesFault()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        h.Transport.Candidates.Clear();
        int armed = 1;
        h.Session.SnapshotChanged += (_, snap) =>
        {
            if (snap is not null && Interlocked.Exchange(ref armed, 0) == 1)
                throw new InvalidOperationException("boom-test");
        };

        // Must not throw out of line delivery; the session tears down cleanly.
        link.Inject(PedalTestData.Stream(axB: 1234));
        Assert.False(h.Session.IsConnected);
        Assert.Contains(h.Results, r => r.Kind == PedalResultKind.LinkClosed &&
            (r.Detail?.Contains("InvalidOperationException", StringComparison.Ordinal) ?? false));
    }

    [Fact]
    public void E8_DisconnectClearsFirmwareVersion()
    {
        using var h = new Harness();
        h.ConnectReady();
        Assert.Equal("2.0.0", h.Session.FirmwareVersion);
        h.Session.DisconnectManually();
        Assert.Null(h.Session.FirmwareVersion);
    }

    // E8 F6: deterministic version of the stale-event ordering guarantee.
    // The null-snapshot handler blocks mid-delivery; a concurrent Connect
    // must stay blocked on the session lock (events are raised under _sync)
    // instead of completing and publishing a fresh generation ahead of the
    // stale null.
    [Fact]
    public void E8_DisconnectEventsRaisedUnderLock_StaleNullCannotFollowFreshData()
    {
        using var h = new Harness();
        h.ConnectReady();
        h.Transport.Candidates.Clear();

        var handlerEntered = new ManualResetEventSlim(false);
        var gate = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        h.Session.SnapshotChanged += (_, snap) =>
        {
            if (snap is null)
            {
                handlerEntered.Set();
                while (!gate.IsSet && !cancellation.IsCancellationRequested)
                    Thread.Sleep(5);
            }
        };

        void WaitFor(ManualResetEventSlim ev, string what)
        {
            int waited = 0;
            while (!ev.IsSet && waited < 10000 && !cancellation.IsCancellationRequested)
            {
                Thread.Sleep(5);
                waited += 5;
            }

            Assert.True(ev.IsSet, $"{what} not signalled within timeout");
        }

        var disconnectThread = new Thread(() => h.Session.DisconnectManually()) { IsBackground = true };
        Thread? connectThread = null;
        try
        {
            disconnectThread.Start();
            WaitFor(handlerEntered, "disconnect handler");

            var connectAttempted = new ManualResetEventSlim(false);
            var connectDone = new ManualResetEventSlim(false);
            connectThread = new Thread(() =>
            {
                connectAttempted.Set();
                try { h.Session.Connect("COM3"); }
                finally { connectDone.Set(); }
            })
            { IsBackground = true };
            connectThread.Start();
            WaitFor(connectAttempted, "connect attempt");

            // The concurrent Connect must stay blocked on _sync while the
            // null delivery is in progress (poll ~1 s without completing).
            int blockedMs = 0;
            while (!connectDone.IsSet && blockedMs < 1000)
            {
                Thread.Sleep(10);
                blockedMs += 10;
            }

            Assert.False(connectDone.IsSet,
                "concurrent Connect completed while disconnect events were still raising");
        }
        finally
        {
            gate.Set();
        }

        WaitUntil(() => !disconnectThread.IsAlive);
        WaitUntil(() => connectThread is null || !connectThread.IsAlive);

        if (!h.Session.IsConnected)
        {
            WaitUntil(() => !h.Session.IsBusyClosing);
            Assert.True(h.Session.Connect("COM3"));
        }

        var link2 = h.Transport.LastLink!;
        link2.Inject(PedalTestData.FullData());
        link2.Inject("OK");
        Assert.Equal(PedalLinkState.Ready, h.Session.State);

        int lastNull = h.Snapshots.FindLastIndex(s => s is null);
        int lastData = h.Snapshots.FindLastIndex(s => s is not null);
        Assert.True(lastNull >= 0 && lastNull < lastData,
            $"snapshot order: lastNull={lastNull} lastData={lastData}");
        Assert.NotNull(h.Snapshots[^1]);
    }

    // E8 F1 regression: a subscriber fault during teardown must not skip
    // FinishReader completion; the session must not stay bricked in
    // "closing" (Connect refused forever) and must reconnect cleanly.
    [Fact]
    public void E8_TeardownSubscriberFault_ClosingCompletesAndReconnectWorks()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        h.Transport.Candidates.Clear();
        int armed = 1;
        h.Session.SnapshotChanged += (_, snap) =>
        {
            if (snap is null && Interlocked.Exchange(ref armed, 0) == 1)
                throw new InvalidOperationException("teardown-boom");
        };

        link.SimulateClose();
        WaitUntil(() => !h.Session.IsConnected && !h.Session.IsBusyClosing);

        Assert.True(h.Session.Connect("COM3"));
        var link2 = h.Transport.LastLink!;
        link2.Inject(PedalTestData.FullData());
        link2.Inject("OK");
        Assert.Equal(PedalLinkState.Ready, h.Session.State);
    }

    // E8 F4 regression: a rejected second save must not overwrite the
    // expectation/baseline fields of a save already pending verification.
    [Fact]
    public void E8_RejectedSecondSave_DoesNotCorruptPendingVerification()
    {
        using var h = new Harness();
        var link = DriveZeroToPreview(h);
        Assert.True(h.Session.TrySaveCalibration(zeroKind: true, isGas: false, 100, 1499900));
        uint saveQ = uint.Parse(link.Written.Last(w => w.StartsWith("CAL_SAVE B", StringComparison.Ordinal)).Split("q=")[^1]);

        Assert.False(h.Session.TrySaveCalibration(zeroKind: false, isGas: true, 500, 400000));

        link.Inject($"OK op=CAL_SAVE ch=B a=1 q={saveQ}");
        uint getQ = LastAddressedGetQ(link);
        link.Inject(PedalTestData.FullData(
            extra: $" q={getQ} a=0", cs: 1, gen: 8, zB: 100, sB: 1499900, szB: 100, ssB: 1499900));
        var save = Assert.Single(h.Saves);
        Assert.Equal(PedalSaveOutcome.Saved, save.Outcome);
        Assert.False(save.IsGas);
        Assert.True(save.ZeroKind);
    }

    [Fact]
    public void E8_SaveCalibrationRejectedSend_DoesNotArmVerification()
    {
        using var h = new Harness();
        Assert.False(h.Session.TrySaveCalibration(zeroKind: true, isGas: false, 100, 1499900));
        h.ConnectReady();
        h.Now += 2000;
        h.Session.ProcessTimersForTest();
        Assert.Empty(h.Saves);
    }

    [Fact]
    public void E8_SaveAckLost_RecoveryCancel_YieldsNotConfirmedNotProvenRefused()
    {
        using var h = new Harness();
        var link = DriveZeroToPreview(h);
        Assert.True(h.Session.TrySaveCalibration(zeroKind: true, isGas: false, 100, 1499900));

        // ACK lost: timeout -> flex read-back GET.
        h.Now += 1000;
        h.Session.ProcessTimersForTest();
        uint flexQ = LastAddressedGetQ(link);
        // Firmware still holds the active attempt (a=1): recovery cancels it.
        link.Inject(PedalTestData.FullData(extra: $" q={flexQ} a=1", cs: 2));
        Assert.Contains(link.Written, w => w.StartsWith("CAL0_CANCEL B a=1 q=", StringComparison.Ordinal));
        var save = Assert.Single(h.Saves);
        Assert.Equal(PedalSaveOutcome.NotConfirmed, save.Outcome);

        // Cancel completes; baseline DATA must not produce ProvenRefused.
        uint cancelQ = uint.Parse(link.Written[^1].Split("q=")[^1]);
        link.Inject($"OK op=CAL0_CANCEL ch=B a=1 q={cancelQ}");
        uint getQ = LastAddressedGetQ(link);
        link.Inject(PedalTestData.FullData(extra: $" q={getQ} a=0", cs: 1, gen: 7));
        Assert.Single(h.Saves);
        Assert.Equal(PedalSaveOutcome.NotConfirmed, h.Saves[0].Outcome);
    }

    [Fact]
    public void E8_DisconnectDuringSavePending_EmitsNotConfirmed()
    {
        using var h = new Harness();
        var link = DriveZeroToPreview(h);
        Assert.True(h.Session.TrySaveCalibration(zeroKind: true, isGas: false, 100, 1499900));
        h.Transport.Candidates.Clear();
        link.SimulateClose();

        WaitUntil(() => h.Saves.Count == 1 && !h.Session.IsConnected);
        Assert.Equal(PedalSaveOutcome.NotConfirmed, h.Saves[0].Outcome);
    }

    [Fact]
    public void E8_IncompatibleDuringCalibration_ClosesDialogsKeepsState()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        link.Inject("OK op=CAL0_START ch=B a=1 q=1");
        uint getQ = LastAddressedGetQ(link);

        link.Inject(PedalTestData.FullData(extra: $" q={getQ} a=1", cs: 2)
            .Replace("proto=2.0.0", "proto=9.9.9"));
        Assert.Equal(PedalLinkState.Incompatible, h.Session.State);
        Assert.Equal(1, h.ClosedByDeviceCount);
        Assert.False(h.Session.CanEditDevice);

        // Zombie check: later valid DATA is still ignored, state preserved.
        link.Inject(PedalTestData.FullData());
        Assert.Equal(PedalLinkState.Incompatible, h.Session.State);
    }

    [Fact]
    public void E8_CorruptedCalibrationNumbers_IgnoredNotZeroed()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        link.Inject("OK op=CAL0_START ch=B a=1 q=1");
        link.Inject(PedalTestData.FullData(extra: " q=2 a=1", cs: 2));

        link.Inject("CAL0_CANDIDATE B z=abc s=1499900 a=1");
        link.Inject("CAL0_CANDIDATE B z=100 s=xyz a=1");
        Assert.Empty(h.Candidates);

        link.Inject("CAL0_PROGRESS B stage=1/2 phase=HOLD pct=abc stable=1 range=10 hold=5 attempt=try a=1");
        Assert.Empty(h.Progress);

        link.Inject("CAL0_CANDIDATE B z=100 s=1499900 a=1");
        Assert.Single(h.Candidates);
    }

    [Fact]
    public void E8_ResponseTimeout_RetriesGetThenDisconnects()
    {
        using var h = new Harness();
        Assert.True(h.Session.Connect("COM3"));
        var link = h.Transport.LastLink!;
        h.Transport.Candidates.Clear();

        h.Now += 1000;
        h.Session.ProcessTimersForTest();
        h.Now += 1000;
        h.Session.ProcessTimersForTest();
        Assert.True(h.Session.IsConnected);
        h.Now += 1000;
        h.Session.ProcessTimersForTest();

        Assert.Equal(3, link.Written.Count(w => w == "GET"));
        Assert.False(h.Session.IsConnected);
        Assert.Contains(h.Results, r => r.Kind == PedalResultKind.NoResponse);
    }

    [Fact]
    public void E8_TelemetryTimeout_Disconnects()
    {
        using var h = new Harness();
        h.ConnectReady();
        h.Transport.Candidates.Clear();
        h.Now += 2000;
        h.Session.ProcessTimersForTest();
        Assert.False(h.Session.IsConnected);
        Assert.Contains(h.Results, r => r.Kind == PedalResultKind.NoTelemetry);
    }

    // ---- E9: N1/N2/U14/U15 ----

    // E9 N1 regression: Refreshing -> generic ERR -> Ready must clear the
    // plain-GET ResponseSince; otherwise the response timer tears down a
    // live Ready session as NoResponse even while STREAM telemetry flows.
    [Fact]
    public void E9_RefreshingGenericErr_TelemetryKeepsSessionAlive()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        h.Transport.Candidates.Clear();

        Assert.True(h.Session.QueueApply(dzB: 5, dzT: 3, curveB: 0, curveT: 4));
        h.Now += 400;
        h.Session.ProcessTimersForTest();
        Assert.Equal(PedalLinkState.Changing, h.Session.State);

        link.Inject("OK");
        Assert.Equal(PedalLinkState.Refreshing, h.Session.State);

        link.Inject("ERR rejected");
        Assert.Equal(PedalLinkState.Ready, h.Session.State);
        Assert.Contains(h.Results, r => r.Kind == PedalResultKind.FirmwareError);

        link.Inject(PedalTestData.Stream());
        h.Now += 1000;
        h.Session.ProcessTimersForTest();
        Assert.True(h.Session.IsConnected);
        Assert.Equal(PedalLinkState.Ready, h.Session.State);

        // Telemetry timeout semantics preserved.
        h.Now += 2000;
        h.Session.ProcessTimersForTest();
        Assert.False(h.Session.IsConnected);
        Assert.Contains(h.Results, r => r.Kind == PedalResultKind.NoTelemetry);
    }

    // E9 N2 regression: a CalibrationClosedByDevice subscriber fault during
    // Disconnect must not abort teardown (raiseFault pattern, E8 F1 class).
    [Fact]
    public void E9_DisconnectCloseDialogsFault_TeardownCompletesAndReconnectWorks()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        h.Transport.Candidates.Clear();
        int armed = 1;
        h.Session.CalibrationClosedByDevice += (_, _) =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
                throw new InvalidOperationException("close-boom");
        };

        Assert.Throws<InvalidOperationException>(() => h.Session.DisconnectManually());
        WaitUntil(() => !h.Session.IsConnected && !h.Session.IsBusyClosing);
        Assert.Null(h.Session.FirmwareVersion);
        Assert.Null(h.Session.Snapshot);
        Assert.False(link.IsOpen);

        Assert.True(h.Session.Connect("COM3"));
        var link2 = h.Transport.LastLink!;
        link2.Inject(PedalTestData.FullData());
        link2.Inject("OK");
        Assert.Equal(PedalLinkState.Ready, h.Session.State);
    }

    // E9 N2 regression (persistent fault, reader-initiated path): teardown
    // completes and the session reconnects despite the throwing subscriber.
    [Fact]
    public void E9_ReaderCloseDialogsFault_ClosingCompletesAndReconnectWorks()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        h.Transport.Candidates.Clear();
        EventHandler thrower = (_, _) =>
            throw new InvalidOperationException("close-boom-persistent");
        h.Session.CalibrationClosedByDevice += thrower;

        try
        {
            link.SimulateClose();
            WaitUntil(() => !h.Session.IsConnected && !h.Session.IsBusyClosing);

            Assert.True(h.Session.Connect("COM3"));
            var link2 = h.Transport.LastLink!;
            link2.Inject(PedalTestData.FullData());
            link2.Inject("OK");
            Assert.Equal(PedalLinkState.Ready, h.Session.State);
        }
        finally
        {
            // Unsubscribe (also on failure paths) so the harness Dispose,
            // which surfaces teardown faults after completion by design,
            // stays clean and cannot mask the original failure.
            h.Session.CalibrationClosedByDevice -= thrower;
        }
    }

    // E9 U14 characterization: axmax mismatch closes calibration dialogs and
    // latches Incompatible (session-level; protocol-level tests existed).
    [Fact]
    public void E9_IncompatibleAxmaxDuringCalibration_ClosesDialogsKeepsState()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        link.Inject("OK op=CAL0_START ch=B a=1 q=1");
        uint getQ = LastAddressedGetQ(link);

        link.Inject(PedalTestData.FullData(extra: $" q={getQ} a=1", cs: 2)
            .Replace("axmax=65535", "axmax=1234"));
        Assert.Equal(PedalLinkState.Incompatible, h.Session.State);
        Assert.Equal(1, h.ClosedByDeviceCount);
        Assert.False(h.Session.CanEditDevice);
        Assert.Contains(h.Results, r => r.Kind == PedalResultKind.IncompatibleAxisRange && r.Detail == "1234");

        link.Inject(PedalTestData.FullData());
        Assert.Equal(PedalLinkState.Incompatible, h.Session.State);
    }

    // E9 U14 characterization: calapi=0 closes calibration dialogs and
    // latches Incompatible (session-level).
    [Fact]
    public void E9_IncompatibleCalApiDuringCalibration_ClosesDialogsKeepsState()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        link.Inject("OK op=CAL0_START ch=B a=1 q=1");
        uint getQ = LastAddressedGetQ(link);

        link.Inject(PedalTestData.FullData(extra: $" q={getQ} a=1", cs: 2)
            .Replace("calapi=1", "calapi=0"));
        Assert.Equal(PedalLinkState.Incompatible, h.Session.State);
        Assert.Equal(1, h.ClosedByDeviceCount);
        Assert.False(h.Session.CanEditDevice);
        Assert.Contains(h.Results, r => r.Kind == PedalResultKind.IncompatibleCalApi && r.Detail == "0");

        link.Inject(PedalTestData.FullData());
        Assert.Equal(PedalLinkState.Incompatible, h.Session.State);
    }

    // E9 U15 regression: a _START baseline from a previous connection must
    // not leak into a save on a new connection that never sent _START; the
    // fresh device baseline (gen=9, ssB=1400000 on conn2) must be used.
    [Fact]
    public void E9_SaveWithoutStartOnNewConnection_UsesFreshBaselineNotStaleStart()
    {
        using var h = new Harness();
        var link1 = h.ConnectReady();
        Assert.True(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        Assert.Contains(link1.Written, w => w.StartsWith("CAL0_START B", StringComparison.Ordinal));
        h.Session.DisconnectManually();
        WaitUntil(() => !h.Session.IsConnected && !h.Session.IsBusyClosing);

        Assert.True(h.Session.Connect("COM3"));
        var link2 = h.Transport.LastLink!;
        link2.Inject(PedalTestData.FullData(gen: 9, ssB: 1400000));
        link2.Inject("OK");
        Assert.Equal(PedalLinkState.Ready, h.Session.State);

        Assert.True(h.Session.TrySaveCalibration(zeroKind: true, isGas: false, candidateZero: 100, candidateSpan: 1499900));
        // Fresh baseline: expectedS = 0 + 1400000 - 100; stale would be 1499900.
        Assert.Contains(link2.Written, w => w.StartsWith("CAL_SAVE B 100 1399900", StringComparison.Ordinal));
        uint saveQ = uint.Parse(link2.Written.Last(w => w.StartsWith("CAL_SAVE B", StringComparison.Ordinal)).Split("q=")[^1]);

        link2.Inject($"OK op=CAL_SAVE ch=B a=0 q={saveQ}");
        uint getQ = LastAddressedGetQ(link2);
        link2.Inject(PedalTestData.FullData(
            extra: $" q={getQ} a=0", cs: 1, gen: 10, zB: 100, sB: 1399900, szB: 100, ssB: 1399900));
        var save = Assert.Single(h.Saves);
        Assert.Equal(PedalSaveOutcome.Saved, save.Outcome);
    }

    [Fact]
    public void E8_CorruptData_ThreeTimes_DisconnectsFirmwareError()
    {
        using var h = new Harness();
        Assert.True(h.Session.Connect("COM3"));
        var link = h.Transport.LastLink!;
        h.Transport.Candidates.Clear();

        for (int i = 0; i < 3; i++)
            link.Inject(PedalTestData.FullData(dB: 31));

        Assert.False(h.Session.IsConnected);
        Assert.Contains(h.Results, r => r.Kind == PedalResultKind.FirmwareError &&
            (r.Detail?.StartsWith("DATA:", StringComparison.Ordinal) ?? false));
    }

    [Fact]
    public void E8_FlashUnknown_BlocksSetAndCalibrationStart()
    {
        using var h = new Harness();
        Assert.True(h.Session.Connect("COM3"));
        var link = h.Transport.LastLink!;
        link.Inject(PedalTestData.FullData(flash: 1));
        link.Inject("OK");
        Assert.Equal(PedalLinkState.Ready, h.Session.State);

        Assert.True(h.Session.QueueApply(dzB: 5, dzT: 3, curveB: 0, curveT: 4));
        h.Now += 400;
        h.Session.ProcessTimersForTest();
        Assert.DoesNotContain(link.Written, w => w.StartsWith("SET dzB=", StringComparison.Ordinal));
        Assert.Contains(h.Results, r => r.Kind == PedalResultKind.FlashUnknownBlocked);

        Assert.False(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
    }

    [Fact]
    public void E8_SaveCalibration_GenMismatch_YieldsNotConfirmed()
    {
        using var h = new Harness();
        var link = DriveZeroToPreview(h);
        Assert.True(h.Session.TrySaveCalibration(zeroKind: true, isGas: false, 100, 1499900));
        link.Inject("OK op=CAL_SAVE ch=B a=1 q=5");
        uint getQ = LastAddressedGetQ(link);
        link.Inject(PedalTestData.FullData(
            extra: $" q={getQ} a=0", cs: 1, gen: 99, zB: 100, sB: 1499900, szB: 100, ssB: 1499900));
        var save = Assert.Single(h.Saves);
        Assert.Equal(PedalSaveOutcome.NotConfirmed, save.Outcome);
    }

    [Fact]
    public void E8_DisconnectDuringWrite_ReportsLinkLossWithoutOutcome()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.QueueApply(dzB: 5, dzT: 3, curveB: 0, curveT: 4));
        h.Now += 400;
        h.Session.ProcessTimersForTest();
        Assert.Contains(link.Written, w => w.StartsWith("SET dzB=", StringComparison.Ordinal));
        Assert.Equal(PedalLinkState.Changing, h.Session.State);

        h.Transport.Candidates.Clear();
        link.SimulateClose();
        WaitUntil(() => !h.Session.IsConnected);
        Assert.Null(h.Session.Snapshot);
        Assert.Empty(h.Saves);
        Assert.Contains(h.Results, r => r.Kind == PedalResultKind.LinkClosed);
    }

    [Fact]
    public void E8_DisconnectDuringCalibration_ClosesDialogs()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        link.Inject("OK op=CAL0_START ch=B a=1 q=1");
        link.Inject(PedalTestData.FullData(extra: " q=2 a=1", cs: 2));

        h.Transport.Candidates.Clear();
        link.SimulateClose();
        WaitUntil(() => !h.Session.IsConnected && h.ClosedByDeviceCount == 1);
    }

    [Fact]
    public void E8_DebouncedSet_DisconnectBeforeFire_NeverSentAfterReconnect()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.QueueApply(dzB: 7, dzT: 3, curveB: 0, curveT: 4));

        h.Transport.Candidates.Clear();
        link.SimulateClose();
        WaitUntil(() => !h.Session.IsConnected);
        h.Now += 1000;
        h.Session.ProcessTimersForTest();

        Assert.True(h.Session.Connect("COM3"));
        var link2 = h.Transport.LastLink!;
        link2.Inject(PedalTestData.FullData());
        link2.Inject("OK");
        Assert.Equal(PedalLinkState.Ready, h.Session.State);
        h.Now += 1000;
        h.Session.ProcessTimersForTest();
        Assert.DoesNotContain(link.Written, w => w.StartsWith("SET dzB=", StringComparison.Ordinal));
        Assert.DoesNotContain(link2.Written, w => w.StartsWith("SET dzB=", StringComparison.Ordinal));
    }

    // ---- E10 acceptance fix (B): QueueApply during flight ----

    [Fact]
    public void E10Fix_QueueApplyDuringChanging_AppliedAfterReady_LatestOnly()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.QueueApply(dzB: 5, dzT: 3, curveB: 0, curveT: 4));
        h.Now += 400;
        h.Session.ProcessTimersForTest();
        Assert.Contains("SET dzB=5 dzT=3 curveB=0 curveT=4", link.Written);
        Assert.Equal(PedalLinkState.Changing, h.Session.State);

        // Edits during flight are accepted into the same coalescing storage.
        Assert.True(h.Session.QueueApply(dzB: 7, dzT: 3, curveB: 0, curveT: 4));
        Assert.True(h.Session.QueueApply(dzB: 9, dzT: 4, curveB: 2, curveT: 1));
        h.Now += 400;
        h.Session.ProcessTimersForTest();
        Assert.DoesNotContain(link.Written, w => w.Contains("dzB=7") || w.Contains("dzB=9"));

        link.Inject("OK");
        Assert.Equal(PedalLinkState.Refreshing, h.Session.State);
        h.Now += 400;
        h.Session.ProcessTimersForTest();
        Assert.DoesNotContain(link.Written, w => w.Contains("dzB=9"));

        link.Inject(PedalTestData.FullData(dB: 5, dT: 3, cB: 0, cT: 4));
        Assert.Equal(PedalLinkState.Ready, h.Session.State);
        h.Now += 400;
        h.Session.ProcessTimersForTest();
        // Exactly one follow-up SET, with the latest values only (never dzB=7).
        Assert.Contains("SET dzB=9 dzT=4 curveB=2 curveT=1", link.Written);
        Assert.DoesNotContain(link.Written, w => w.Contains("dzB=7"));
        Assert.Equal(2, link.Written.Count(w => w.StartsWith("SET dzB=", StringComparison.Ordinal)));
    }

    [Fact]
    public void E10Fix_FailedWrite_ArmedEditDropped_NoAutomaticResend()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.QueueApply(dzB: 5, dzT: 3, curveB: 0, curveT: 4));
        h.Now += 400;
        h.Session.ProcessTimersForTest();
        Assert.Contains("SET dzB=5 dzT=3 curveB=0 curveT=4", link.Written);
        Assert.Equal(PedalLinkState.Changing, h.Session.State);

        // New edit armed during flight, then the in-flight SET fails.
        Assert.True(h.Session.QueueApply(dzB: 7, dzT: 3, curveB: 0, curveT: 4));
        link.Inject("ERR");
        Assert.Equal(PedalLinkState.Refreshing, h.Session.State);

        // Recovery DATA reports device truth (old values); no resend may follow.
        link.Inject(PedalTestData.FullData(dB: 2, dT: 0));
        Assert.Equal(PedalLinkState.Ready, h.Session.State);
        h.Now += 2000;
        h.Session.ProcessTimersForTest();
        Assert.DoesNotContain(link.Written, w => w.Contains("dzB=7"));
        Assert.Single(link.Written, w => w.StartsWith("SET dzB=", StringComparison.Ordinal));
    }

    [Fact]
    public void E10Fix_GetTimeoutAfterOk_ArmedEditDropped_NoSendAfterRecovery()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.QueueApply(dzB: 5, dzT: 3, curveB: 0, curveT: 4));
        h.Now += 400;
        h.Session.ProcessTimersForTest();
        Assert.Contains("SET dzB=5 dzT=3 curveB=0 curveT=4", link.Written);

        link.Inject("OK");
        Assert.Equal(PedalLinkState.Refreshing, h.Session.State);
        // New edit armed during Refreshing; the read-back GET then times out.
        Assert.True(h.Session.QueueApply(dzB: 7, dzT: 3, curveB: 0, curveT: 4));
        h.Now += PedalProtocol.ResponseTimeoutMs + 1;
        h.Session.ProcessTimersForTest();

        link.Inject(PedalTestData.FullData(dB: 5, dT: 3, cB: 0, cT: 4));
        Assert.Equal(PedalLinkState.Ready, h.Session.State);
        h.Now += 2000;
        h.Session.ProcessTimersForTest();
        Assert.DoesNotContain(link.Written, w => w.Contains("dzB=7"));
        Assert.Single(link.Written, w => w.StartsWith("SET dzB=", StringComparison.Ordinal));
    }

    [Fact]
    public void E10Fix_ArmedEdit_ManualDisconnectDrops_NoSend()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.QueueApply(dzB: 5, dzT: 3, curveB: 0, curveT: 4));
        h.Now += 400;
        h.Session.ProcessTimersForTest();
        Assert.Equal(PedalLinkState.Changing, h.Session.State);
        Assert.True(h.Session.QueueApply(dzB: 7, dzT: 3, curveB: 0, curveT: 4));

        h.Session.DisconnectManually();
        h.Now += 2000;
        h.Session.ProcessTimersForTest();
        Assert.DoesNotContain(link.Written, w => w.Contains("dzB=7"));
    }

    [Fact]
    public void E10Fix_ArmedEdit_LinkLossDrops_NoSendAfterReconnect()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.QueueApply(dzB: 5, dzT: 3, curveB: 0, curveT: 4));
        h.Now += 400;
        h.Session.ProcessTimersForTest();
        Assert.Equal(PedalLinkState.Changing, h.Session.State);
        Assert.True(h.Session.QueueApply(dzB: 7, dzT: 3, curveB: 0, curveT: 4));

        h.Transport.Candidates.Clear();
        link.SimulateClose();
        WaitUntil(() => !h.Session.IsConnected);
        h.Now += 2000;
        h.Session.ProcessTimersForTest();

        Assert.True(h.Session.Connect("COM3"));
        var link2 = h.Transport.LastLink!;
        link2.Inject(PedalTestData.FullData());
        link2.Inject("OK");
        Assert.Equal(PedalLinkState.Ready, h.Session.State);
        h.Now += 2000;
        h.Session.ProcessTimersForTest();
        Assert.DoesNotContain(link2.Written, w => w.StartsWith("SET dzB=", StringComparison.Ordinal));
    }

    [Fact]
    public void E10Fix_ArmedApply_BlocksCalibrationStart_ThenSucceedsAfterFlush()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.QueueApply(dzB: 5, dzT: 3, curveB: 0, curveT: 4));

        Assert.False(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        Assert.DoesNotContain(link.Written, w => w.StartsWith("CAL0_START", StringComparison.Ordinal));
        Assert.Contains(h.Results, r => r.Kind == PedalResultKind.WaitApplyPending);

        h.Now += 400;
        h.Session.ProcessTimersForTest();
        Assert.Contains("SET dzB=5 dzT=3 curveB=0 curveT=4", link.Written);
        link.Inject("OK");
        link.Inject(PedalTestData.FullData(dB: 5, dT: 3, cB: 0, cT: 4));
        Assert.Equal(PedalLinkState.Ready, h.Session.State);

        Assert.True(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        Assert.Contains(link.Written, w => w.StartsWith("CAL0_START B q=", StringComparison.Ordinal));
    }

    [Fact]
    public void E10Fix_QueueApplyDuringCalibration_NotArmed()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        link.Inject("OK op=CAL0_START ch=B a=1 q=1");
        link.Inject(PedalTestData.FullData(extra: " q=2 a=1", cs: 2));

        Assert.False(h.Session.QueueApply(dzB: 9, dzT: 3, curveB: 0, curveT: 4));
        Assert.False(h.Session.ApplyPending);
        int before = link.Written.Length;
        h.Now += 2000;
        h.Session.ProcessTimersForTest();
        Assert.Equal(before, link.Written.Length);
    }

    [Fact]
    public void E10Fix_ArmedEdit_IncompatibleTransition_NoSend()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.QueueApply(dzB: 5, dzT: 3, curveB: 0, curveT: 4));
        h.Now += 400;
        h.Session.ProcessTimersForTest();
        Assert.Equal(PedalLinkState.Changing, h.Session.State);
        Assert.True(h.Session.QueueApply(dzB: 7, dzT: 3, curveB: 0, curveT: 4));

        link.Inject("OK");
        Assert.Equal(PedalLinkState.Refreshing, h.Session.State);
        link.Inject(PedalTestData.FullData(dB: 5, dT: 3, cB: 0, cT: 4).Replace("proto=2.0.0", "proto=1.2.5"));
        Assert.Equal(PedalLinkState.Incompatible, h.Session.State);

        h.Now += 2000;
        h.Session.ProcessTimersForTest();
        Assert.DoesNotContain(link.Written, w => w.Contains("dzB=7"));
    }

    [Fact]
    public void E10Fix_ErrTimeoutLine_ArmedEditDropped_NoSendAfterRecovery()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.QueueApply(dzB: 5, dzT: 3, curveB: 0, curveT: 4));
        h.Now += 400;
        h.Session.ProcessTimersForTest();
        Assert.Equal(PedalLinkState.Changing, h.Session.State);
        Assert.True(h.Session.QueueApply(dzB: 7, dzT: 3, curveB: 0, curveT: 4));

        // Explicit device error line (not timer timeout): armed edit must drop.
        link.Inject("ERR timeout");
        Assert.Equal(PedalLinkState.Refreshing, h.Session.State);
        Assert.False(h.Session.ApplyPending);
        link.Inject(PedalTestData.FullData(dB: 2, dT: 0));
        Assert.Equal(PedalLinkState.Ready, h.Session.State);
        h.Now += 2000;
        h.Session.ProcessTimersForTest();
        Assert.DoesNotContain(link.Written, w => w.Contains("dzB=7"));
        Assert.Single(link.Written, w => w.StartsWith("SET dzB=", StringComparison.Ordinal));
    }

    [Fact]
    public void E10Fix_ArmedApply_DoesNotBlockCalibrationCancel()
    {
        using var h = new Harness();
        var link = h.ConnectReady();
        Assert.True(h.Session.TryStartCalibration(zeroKind: true, isGas: false));
        Assert.Contains(link.Written, w => w.StartsWith("CAL0_START B q=", StringComparison.Ordinal));

        // Edit armed while CAL0_START is in flight (cs not yet known).
        Assert.True(h.Session.QueueApply(dzB: 7, dzT: 3, curveB: 0, curveT: 4));
        // Cancel queued while START pending; on START ACK it must be sent despite
        // the armed apply (re-audit D2: _CANCEL exempt from WaitApplyPending gate).
        Assert.True(h.Session.TrySendCalibrationAttempt("CAL0_CANCEL", isGas: false));
        link.Inject("OK op=CAL0_START ch=B a=1 q=1");
        Assert.Single(h.Started);
        Assert.Contains(link.Written, w => w.Contains("CAL0_CANCEL B"));
    }
}
