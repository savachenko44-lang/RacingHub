using FFBeast.Core.Diagnostics;
using FFBeast.Probe.Minimal;

namespace FFBeast.Probe.Minimal.Tests;

public sealed class MinimalProbeCoreTests
{
    private static MinimalProbeOptions Opts(
        int enumerateMs = 1000, int openMs = 1000, int featureMs = 1000, int closeMs = 1000)
        => new()
        {
            EnumerateTimeout = TimeSpan.FromMilliseconds(enumerateMs),
            OpenTimeout = TimeSpan.FromMilliseconds(openMs),
            FeatureTimeout = TimeSpan.FromMilliseconds(featureMs),
            CloseTimeout = TimeSpan.FromMilliseconds(closeMs),
        };

    private static void AssertConsistent(MinimalProbeResult r)
    {
        bool success = r.Outcome == "Completed" && r.ReleaseConfirmed && r.PhysicalOpCompleted;
        Assert.Equal(success ? MinimalProbeCore.ExitSuccess : MinimalProbeCore.ExitFailure, r.ExitCode);
        if (r.ExitCode == MinimalProbeCore.ExitSuccess)
        {
            Assert.True(r.ReleaseConfirmed);
            Assert.True(r.PhysicalOpCompleted);
        }
    }

    private static ProbeDiagnosticEvent Single(ProbeDiagnosticLog log, string name)
        => ProbeDiagnosticLog.MergedEvents(log.Snapshot()).Single(e => e.Name == name);

    [Fact]
    public async Task Success_Reads025_ReleaseConfirmed_DiagnosticHasFirmwareTuple()
    {
        var stream = new FakeMinimalStream
        {
            GetFeatureBehavior = buf => LicenseBuffers.Fill(buf, LicenseBuffers.Valid025()),
        };
        var candidate = new FakeMinimalCandidate(() => Task.FromResult<IMinimalStream>(stream));
        var env = new FakeMinimalEnvironment(() => Task.FromResult<IReadOnlyList<IMinimalCandidate>>([candidate]));
        var log = new ProbeDiagnosticLog();

        MinimalProbeResult r = await MinimalProbeCore.RunOnceAsync(Opts(), env, log);

        Assert.Equal("Completed", r.Outcome);
        AssertConsistent(r);
        Assert.True(r.DeviceIdentified);
        Assert.True(r.Opened);
        Assert.True(r.PhysicalOpCompleted);
        Assert.True(r.ReleaseConfirmed);
        Assert.Equal("1.26.1.1", r.FirmwareVersion);
        Assert.True(r.IsRegistered);
        Assert.Equal(65, r.BufferAllocatedLength);
        Assert.False(r.LengthCheckAvailable);
        Assert.Equal(1, env.EnumerateCount);
        Assert.Equal(1, candidate.OpenCount);
        Assert.Equal(1, stream.GetFeatureCount);
        Assert.Equal(1, stream.DisposeCount);

        ProbeDiagnosticEvent decode = Single(log, "decode.ok");
        Assert.Equal(0x25, Convert.ToInt32(decode.Fields["reportId"]));
        Assert.True((bool)decode.Fields["isRegistered"]!);
        Assert.Equal(26, Convert.ToInt32(decode.Fields["fwMajor"]));
        Assert.Equal(1, Convert.ToInt32(decode.Fields["fwMinor"]));
        Assert.Equal(1, Convert.ToInt32(decode.Fields["fwPatch"]));
        Assert.Equal(1, Convert.ToInt32(decode.Fields["fwReleaseType"]));

        ProbeDiagnosticEvent featureEnd = Single(log, "feature.end");
        Assert.Equal(65, Convert.ToInt32(featureEnd.Fields["bufferAllocatedLength"]));
        Assert.False((bool)featureEnd.Fields["lengthCheckAvailable"]!);
        Assert.False(featureEnd.Fields.ContainsKey("actualLength"));

        ProbeDiagnosticEvent dispose = Single(log, "dispose.end");
        Assert.True((bool)dispose.Fields["confirmed"]!);
        Assert.True((bool)dispose.Fields["releaseConfirmed"]!);
        Assert.True((bool)dispose.Fields["physicalCompleted"]!);
        Assert.True((bool)dispose.Fields["disposeSucceeded"]!);

        string json = log.ToJsonLines();
        Assert.DoesNotContain("5EED0001", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("00112233", json);
    }

    [Fact]
    public async Task MultipleStrictCandidates_OpensNone()
    {
        var s1 = new FakeMinimalStream();
        var s2 = new FakeMinimalStream();
        var c1 = new FakeMinimalCandidate(() => Task.FromResult<IMinimalStream>(s1), "aaaaaaaa");
        var c2 = new FakeMinimalCandidate(() => Task.FromResult<IMinimalStream>(s2), "bbbbbbbb");
        var env = new FakeMinimalEnvironment(() => Task.FromResult<IReadOnlyList<IMinimalCandidate>>([c1, c2]));
        var log = new ProbeDiagnosticLog();

        MinimalProbeResult r = await MinimalProbeCore.RunOnceAsync(Opts(), env, log);

        Assert.Equal("AmbiguousDevice", r.Outcome);
        AssertConsistent(r);
        Assert.Equal(0, c1.OpenCount);
        Assert.Equal(0, c2.OpenCount);
        Assert.Equal(0, s1.GetFeatureCount + s2.GetFeatureCount);
        Assert.False(r.Opened);
        Assert.False(r.ReleaseConfirmed);
    }

    [Fact]
    public async Task HungGetFeature_SuccessfulDispose_ReleaseNotConfirmed_NoRetry()
    {
        using var gate = new ManualResetEventSlim(false);
        var stream = new FakeMinimalStream
        {
            GetFeatureBehavior = buf =>
            {
                gate.Wait();
                LicenseBuffers.Fill(buf, LicenseBuffers.Valid025());
            },
            // Dispose returns immediately (models HidSharp Dispose not cancelling GetFeature).
            DisposeBehavior = () => { },
        };
        var candidate = new FakeMinimalCandidate(() => Task.FromResult<IMinimalStream>(stream));
        var env = new FakeMinimalEnvironment(() => Task.FromResult<IReadOnlyList<IMinimalCandidate>>([candidate]));
        var log = new ProbeDiagnosticLog();

        MinimalProbeResult r = await MinimalProbeCore.RunOnceAsync(
            Opts(featureMs: 200, closeMs: 1000), env, log);

        Assert.Equal("FeatureTimeout", r.Outcome);
        AssertConsistent(r);
        Assert.True(r.Opened);
        Assert.False(r.PhysicalOpCompleted);
        Assert.False(r.ReleaseConfirmed);
        Assert.Contains("NOT confirmed", r.ReleaseNote);
        Assert.Equal(1, env.EnumerateCount);
        Assert.Equal(1, candidate.OpenCount);
        Assert.Equal(1, stream.GetFeatureCount);
        Assert.Equal(1, stream.DisposeCount);

        ProbeDiagnosticEvent dispose = Single(log, "dispose.end");
        Assert.True((bool)dispose.Fields["disposeSucceeded"]!);
        Assert.False((bool)dispose.Fields["physicalCompleted"]!);
        Assert.False((bool)dispose.Fields["releaseConfirmed"]!);
        Assert.False((bool)dispose.Fields["confirmed"]!);

        // Timeout must not be reported as observed late completion at the process boundary.
        Assert.Contains(ProbeDiagnosticLog.MergedEvents(log.Snapshot()),
            e => e.Name == "late_completion.not_observed" && e.Fields.TryGetValue("op", out var op) && (string)op! == "feature");
        Assert.DoesNotContain(ProbeDiagnosticLog.MergedEvents(log.Snapshot()),
            e => e.Name == "late_completion.observed");

        string json = log.ToJsonLines();
        Assert.Contains("\"releaseConfirmed\":false", json);

        gate.Set();
        await Task.Delay(150, TestContext.Current.CancellationToken);
        // Releasing after the bounded run must not retroactively claim observation.
        Assert.DoesNotContain(ProbeDiagnosticLog.MergedEvents(log.Snapshot()),
            e => e.Name == "late_completion.observed");
    }

    [Fact]
    public async Task FeatureFault_CompletedPhysicalOp_ReleaseConfirmedButReadFailed()
    {
        var stream = new FakeMinimalStream
        {
            GetFeatureBehavior = _ => throw new IOException("simulated physical fault"),
        };
        var candidate = new FakeMinimalCandidate(() => Task.FromResult<IMinimalStream>(stream));
        var env = new FakeMinimalEnvironment(() => Task.FromResult<IReadOnlyList<IMinimalCandidate>>([candidate]));
        var log = new ProbeDiagnosticLog();

        MinimalProbeResult r = await MinimalProbeCore.RunOnceAsync(Opts(), env, log);

        Assert.Equal("FeatureFailed", r.Outcome);
        AssertConsistent(r);
        Assert.True(r.PhysicalOpCompleted); // completed with fault != successful read
        Assert.True(r.ReleaseConfirmed);
        Assert.Null(r.FirmwareVersion);
        Assert.Equal(1, stream.DisposeCount);
    }

    [Fact]
    public async Task HungDispose_ReleaseNotConfirmed()
    {
        using var disposeGate = new ManualResetEventSlim(false);
        var stream = new FakeMinimalStream
        {
            GetFeatureBehavior = buf => LicenseBuffers.Fill(buf, LicenseBuffers.Valid025()),
            DisposeBehavior = () => disposeGate.Wait(),
        };
        var candidate = new FakeMinimalCandidate(() => Task.FromResult<IMinimalStream>(stream));
        var env = new FakeMinimalEnvironment(() => Task.FromResult<IReadOnlyList<IMinimalCandidate>>([candidate]));
        var log = new ProbeDiagnosticLog();

        MinimalProbeResult r = await MinimalProbeCore.RunOnceAsync(
            Opts(featureMs: 1000, closeMs: 200), env, log);

        Assert.Equal("ReleaseNotConfirmed", r.Outcome);
        AssertConsistent(r);
        Assert.True(r.PhysicalOpCompleted);
        Assert.False(r.ReleaseConfirmed);

        ProbeDiagnosticEvent dispose = Single(log, "dispose.end");
        Assert.False((bool)dispose.Fields["disposeSucceeded"]!);
        Assert.True((bool)dispose.Fields["physicalCompleted"]!);
        Assert.False((bool)dispose.Fields["releaseConfirmed"]!);

        disposeGate.Set();
    }

    [Fact]
    public async Task LateOpen_CompletesWithinLateWait_ClosedWithConfirmedRelease_NoFeatureRead()
    {
        var stream = new FakeMinimalStream
        {
            GetFeatureBehavior = buf => LicenseBuffers.Fill(buf, LicenseBuffers.Valid025()),
        };
        var candidate = new FakeMinimalCandidate(async () =>
        {
            await Task.Delay(400, TestContext.Current.CancellationToken);
            return (IMinimalStream)stream;
        });
        var env = new FakeMinimalEnvironment(() => Task.FromResult<IReadOnlyList<IMinimalCandidate>>([candidate]));
        var log = new ProbeDiagnosticLog();

        MinimalProbeResult r = await MinimalProbeCore.RunOnceAsync(
            Opts(openMs: 100, featureMs: 1000, closeMs: 2000), env, log);

        Assert.Equal("OpenTimeout", r.Outcome);
        AssertConsistent(r);
        Assert.True(r.Opened); // late stream was obtained and closed
        Assert.True(r.ReleaseConfirmed);
        Assert.False(r.PhysicalOpCompleted); // no feature operation was started
        Assert.Equal(0, stream.GetFeatureCount);
        Assert.Equal(1, stream.DisposeCount);
        Assert.Equal(1, candidate.OpenCount);
        Assert.Contains(ProbeDiagnosticLog.MergedEvents(log.Snapshot()), e => e.Name == "late_open.completed");
    }

    [Fact]
    public async Task LateOpen_StillPendingAfterBound_NotObserved_NoRetry()
    {
        var tcs = new TaskCompletionSource<IMinimalStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new FakeMinimalStream();
        var candidate = new FakeMinimalCandidate(() => tcs.Task);
        var env = new FakeMinimalEnvironment(() => Task.FromResult<IReadOnlyList<IMinimalCandidate>>([candidate]));
        var log = new ProbeDiagnosticLog();

        MinimalProbeResult r = await MinimalProbeCore.RunOnceAsync(
            Opts(openMs: 100, closeMs: 150), env, log);

        Assert.Equal("OpenTimeout", r.Outcome);
        AssertConsistent(r);
        Assert.False(r.Opened);
        Assert.False(r.ReleaseConfirmed);
        Assert.Equal(1, candidate.OpenCount);
        Assert.Contains(ProbeDiagnosticLog.MergedEvents(log.Snapshot()), e => e.Name == "late_open.not_observed");
        Assert.Contains("NOT confirmed", r.ReleaseNote);

        tcs.TrySetResult(stream); // cleanup: let the abandoned task finish; no dispose expected from core
    }

    [Fact]
    public async Task ReportIdMismatch_ReleaseConfirmed_OutcomePreserved()
    {
        var stream = new FakeMinimalStream
        {
            GetFeatureBehavior = buf =>
            {
                byte[] bad = LicenseBuffers.Valid025();
                bad[0] = 0x21;
                LicenseBuffers.Fill(buf, bad);
            },
        };
        var candidate = new FakeMinimalCandidate(() => Task.FromResult<IMinimalStream>(stream));
        var env = new FakeMinimalEnvironment(() => Task.FromResult<IReadOnlyList<IMinimalCandidate>>([candidate]));
        var log = new ProbeDiagnosticLog();

        MinimalProbeResult r = await MinimalProbeCore.RunOnceAsync(Opts(), env, log);

        Assert.Equal("ReportIdMismatch", r.Outcome);
        AssertConsistent(r);
        Assert.True(r.PhysicalOpCompleted);
        Assert.True(r.ReleaseConfirmed);
        Assert.Null(r.FirmwareVersion);
    }

    [Fact]
    public void TryParse_Minimal_AcceptsBoundsAndDiagLog_RejectsWriteFlags()
    {
        Assert.True(MinimalCommandLine.TryParse(
            ["--feature-timeout-seconds", "2", "--diag-log", "x.jsonl"],
            out var options, out var error), error);
        Assert.Equal(TimeSpan.FromSeconds(2), options.FeatureTimeout);
        Assert.Equal("x.jsonl", options.DiagnosticLogPath);

        Assert.False(MinimalCommandLine.TryParse(["--save-settings"], out _, out var unknownError));
        Assert.Contains("Unknown arg", unknownError);
        Assert.False(MinimalCommandLine.TryParse(["--diag-log"], out _, out var missingError));
        Assert.Contains("Missing value", missingError);
    }
}
