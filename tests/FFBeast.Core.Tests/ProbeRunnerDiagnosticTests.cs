using FFBeast.Core.Diagnostics;
using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

[Collection("ProcessWideState")]
public sealed class ProbeRunnerDiagnosticTests
{
    private static ProbeOptions Options(ProbeDiagnosticLog log, int telemetryMs = 50, int silenceMs = 20)
        => new()
        {
            TelemetryWindow = TimeSpan.FromMilliseconds(telemetryMs),
            TelemetrySilenceTimeout = TimeSpan.FromMilliseconds(silenceMs),
            PhysicalCloseTimeout = TimeSpan.FromMilliseconds(200),
            FeatureTimeout = TimeSpan.FromMilliseconds(200),
            EnumerateTimeout = TimeSpan.FromMilliseconds(200),
            OpenTimeout = TimeSpan.FromMilliseconds(200),
            DiagnosticSink = log,
        };

    private static List<ProbeDiagnosticEvent> Merged(ProbeDiagnosticLog log)
        => ProbeDiagnosticLog.MergedEvents(log.Snapshot()).ToList();

    private static void AssertEvent(ProbeDiagnosticLog log, string name)
        => Assert.Contains(Merged(log), e => e.Name == name);

    [Fact]
    public async Task GreenRun_EmitsMandatoryDiagnostics_WithFirmwareTupleAndOutcome()
    {
        var log = new ProbeDiagnosticLog();
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        ProbeBuffers.EnqueueFullSnapshot(channel);
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(log, telemetryMs: 100));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.True(report.IsSuccess);
        AssertEvent(log, "run.start");
        AssertEvent(log, "enumerate.end");
        AssertEvent(log, "open.begin");
        AssertEvent(log, "open.end");
        AssertEvent(log, "license.decoded");
        AssertEvent(log, "telemetry.begin");
        AssertEvent(log, "telemetry.end");
        AssertEvent(log, "run.end");

        var merged = Merged(log);
        Assert.Equal(5, merged.Count(e => e.Name == "feature.begin"));
        Assert.Equal(5, merged.Count(e => e.Name == "feature.result"));
        Assert.All(merged.Where(e => e.Name == "feature.result"), e =>
            Assert.Equal("Ok", e.Fields["status"]));

        ProbeDiagnosticEvent license = merged.Single(e => e.Name == "license.decoded");
        Assert.Equal(0x25, Convert.ToInt32(license.Fields["reportId"]));
        Assert.True((bool)license.Fields["isRegistered"]!);
        Assert.Equal(1, Convert.ToInt32(license.Fields["fwReleaseType"]));
        Assert.Equal(26, Convert.ToInt32(license.Fields["fwMajor"]));
        Assert.Equal(1, Convert.ToInt32(license.Fields["fwMinor"]));
        Assert.Equal(1, Convert.ToInt32(license.Fields["fwPatch"]));

        ProbeDiagnosticEvent end = merged.Single(e => e.Name == "run.end");
        Assert.Equal(report.Outcome.ToString(), end.Fields["outcome"]);
        Assert.Equal(report.ReleaseState.ToString(), end.Fields["releaseState"]);
        Assert.True((bool)end.Fields["connected"]!);

        string json = log.ToJsonLines();
        Assert.DoesNotContain(ProbeBuffers.RawPath, json);
        Assert.DoesNotContain("SERIAL-SENTINEL", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("5EED0001", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("5EED0002", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DisconnectDuringFirstFeature_EmitsMandatoryDiagnostics_WithoutLeakingIds()
    {
        // B3 is deferred: this locks currently observable runner-visible behavior for a disconnect+discard
        // exception path without changing production semantics. Positive diagnostic assertions ensure the
        // journal is never silently empty (H-04).
        var log = new ProbeDiagnosticLog();
        var channel = new DisconnectDuringFeatureChannel(ProbeBuffers.Candidate());
        ProbeBuffers.EnqueueFullSnapshot(channel.Inner);
        var transport = new SingleChannelTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(log));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.Disconnected, report.Outcome);
        Assert.False(report.IsSuccess);

        AssertEvent(log, "run.start");
        AssertEvent(log, "enumerate.end");
        AssertEvent(log, "open.end");
        AssertEvent(log, "feature.begin");
        AssertEvent(log, "run.end");

        var merged = Merged(log);
        ProbeDiagnosticEvent failed = merged.Single(e => e.Name == "feature.result" && Convert.ToInt32(e.Fields["reportId"]) == 0x25);
        Assert.Equal("Failed", failed.Fields["status"]);
        Assert.Equal("InvalidOperationException", failed.Fields["exceptionType"]);

        ProbeDiagnosticEvent end = merged.Single(e => e.Name == "run.end");
        Assert.Equal("Disconnected", end.Fields["outcome"]);

        string json = log.ToJsonLines();
        Assert.DoesNotContain(ProbeBuffers.RawPath, json);
        Assert.DoesNotContain("SERIAL-SENTINEL", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("5EED0001", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("5EED0002", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"type\":\"summary\"", json);
    }

    private sealed class SingleChannelTransport(IFFBeastChannel channel, HidDeviceCandidate candidate) : IFFBeastTransport
    {
        public IReadOnlyList<HidDeviceCandidate> EnumerateCandidates() => [candidate];
        public Task<IFFBeastChannel> OpenAsync(HidDeviceCandidate c, CancellationToken cancellationToken = default) => Task.FromResult(channel);
    }

    private sealed class DisconnectDuringFeatureChannel : IFFBeastChannel
    {
        public ProbeFakeChannel Inner { get; }
        public DisconnectDuringFeatureChannel(HidDeviceCandidate candidate) { Inner = new ProbeFakeChannel(candidate); }
        public HidDeviceCandidate Candidate => Inner.Candidate;
        public Guid SessionGeneration => Inner.SessionGeneration;
        public bool IsConnected => Inner.IsConnected;
        public bool IsPoisoned => Inner.IsPoisoned;
        public bool PhysicalReleaseFailed => Inner.PhysicalReleaseFailed;
        public bool HasTerminalDisconnect => Inner.HasTerminalDisconnect;
        public Task PhysicalCloseCompletion => Inner.PhysicalCloseCompletion;
        public event EventHandler? Disconnected { add => Inner.Disconnected += value; remove => Inner.Disconnected -= value; }
        public event EventHandler<HidInputReportEventArgs>? InputReceived { add => Inner.InputReceived += value; remove => Inner.InputReceived -= value; }
        public byte[] GetFeatureReport(byte reportId)
        {
            if (reportId == FeatureReportParser.FirmwareLicenseReportId)
            {
                Inner.Disconnect();
                throw new InvalidOperationException("Channel disconnected or was closed during the feature operation; result discarded.");
            }
            return Inner.GetFeatureReport(reportId);
        }
        public void Dispose() => Inner.Dispose();
    }
}
