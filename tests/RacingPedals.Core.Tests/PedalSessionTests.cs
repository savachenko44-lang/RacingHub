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
        public int PreviewReadyCount;

        public Harness()
        {
            Session = new PedalSession(Transport, () => SavedPort, p => SavedPort = p, () => Now);
            Session.CalibrationStarted += (_, e) => Started.Add(e);
            Session.CalibrationCandidate += (_, e) => Candidates.Add(e);
            Session.CalibrationSaveCompleted += (_, e) => Saves.Add(e);
            Session.CommandResult += (_, e) => Results.Add(e);
            Session.CalibrationPreviewReady += (_, _) => PreviewReadyCount++;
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
}
