using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using FFBeast.Core.Diagnostics;
using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

/// <summary>
/// E4.1 probe scenario tests. Everything runs against read-only fakes; no real HID
/// is enumerated or opened, and no write path exists in the types under test.
/// </summary>
[Collection("ProcessWideState")]
public sealed class ProbeRunnerTests
{
    private static ProbeOptions Options(
        int telemetryMs = 300,
        int silenceMs = 100,
        int closeMs = 2000,
        int featureMs = 2000,
        int enumerateMs = 2000,
        int openMs = 2000)
        => new()
        {
            TelemetryWindow = TimeSpan.FromMilliseconds(telemetryMs),
            TelemetrySilenceTimeout = TimeSpan.FromMilliseconds(silenceMs),
            PhysicalCloseTimeout = TimeSpan.FromMilliseconds(closeMs),
            FeatureTimeout = TimeSpan.FromMilliseconds(featureMs),
            EnumerateTimeout = TimeSpan.FromMilliseconds(enumerateMs),
            OpenTimeout = TimeSpan.FromMilliseconds(openMs),
        };

    private static ProbeFakeTransport TransportWithSnapshot(ProbeFakeChannel channel)
    {
        ProbeBuffers.EnqueueFullSnapshot(channel);
        return new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
    }

    private static ProbeFakeTransport TransportWithTelemetry(int count, int intervalMs, bool disconnectAfter = false)
    {
        var channel = new ProbeFakeChannel(
            ProbeBuffers.Candidate(),
            FakePhysicalCloseMode.CompleteOnDispose)
        {
            TelemetryAfterFeatureReads = 5,
            TelemetryCount = count,
            TelemetryIntervalMs = intervalMs,
            DisconnectAfterTelemetry = disconnectAfter,
        };
        return TransportWithSnapshot(channel);
    }

    private static string ExpectedPathFingerprint(string path = ProbeBuffers.RawPath)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)).AsSpan(0, 4)).ToLowerInvariant();

    [Fact]
    public async Task Run_GreenScenario_CollectsAllGroupsAndTelemetry()
    {
        ProbeFakeTransport transport = TransportWithTelemetry(count: 10, intervalMs: 15);
        var live = new LiveCollector();
        var runner = new ProbeRunner(Options(telemetryMs: 400, silenceMs: 100));

        ProbeReport report = await runner.RunAsync(transport, live, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.Completed, report.Outcome);
        Assert.True(report.IsSuccess);
        Assert.False(report.Disconnected);
        Assert.False(report.Poisoned);
        Assert.Equal(ProbeOpenState.Opened, report.OpenState);
        Assert.Equal(ProbeReleaseState.Confirmed, report.ReleaseState);
        Assert.Single(report.Candidates);
        Assert.Equal(5, report.FeatureReads.Count);
        Assert.All(report.FeatureReads, read =>
        {
            Assert.Equal(ProbeStatus.Ok, read.Status);
            Assert.Equal(65, read.ApiBufferLength);
        });
        Assert.NotNull(report.License);
        Assert.NotNull(report.Hardware);
        Assert.NotNull(report.Effect);
        Assert.NotNull(report.Gpio);
        Assert.NotNull(report.Adc);
        Assert.Equal(0xBEEF, report.Effect.DynamicDampeningStrength); // 26.1.1+registered: hardware-confirmed read (E6 RAW analysis)

        Assert.NotNull(report.Telemetry);
        Assert.True(report.Telemetry.SampleCount >= 5);
        Assert.NotNull(report.Telemetry.SamplesPerSecond);
        Assert.True(report.Telemetry.SamplesPerSecond > 0);
        Assert.Equal(report.Telemetry.SampleCount, report.Telemetry.TorqueGraph.Count);
        Assert.True(report.Telemetry.Window > TimeSpan.Zero);
        Assert.Equal(
            report.Telemetry.PositionRaw!.Value * report.Effect.MotionRange / 20000.0,
            report.Telemetry.PositionDegrees!.Value,
            precision: 3);
        Assert.Equal(
            report.Telemetry.TorqueRaw!.Value / 100.0,
            report.Telemetry.TorquePercent!.Value,
            precision: 3);

        IReadOnlyList<ProbeLiveState> frames = live.Snapshot();
        Assert.NotEmpty(frames);
        string frameText = string.Join('\n', frames.Select(ProbeTextReport.FormatLiveFrame));
        Assert.Contains("normalized=", frameText);
        Assert.Contains("%", frameText);
        Assert.Contains("raw=", frameText);
        Assert.Contains("Hz received", frameText);
        Assert.DoesNotContain("N·m", frameText);
        Assert.DoesNotContain("Nm", frameText);
        Assert.DoesNotContain("Нм", frameText);

        string text = ProbeTextReport.Format(report);
        Assert.Contains("Outcome: Completed", text);
        Assert.Contains("DynamicDampeningStrength=48879", text); // 26.1.1+registered buffers: confirmed read
        Assert.Contains("received by the application", text);
        Assert.Contains("Release: confirmed", text);
    }

    [Fact]
    public async Task Run_ReportAndFrames_NeverExposeRawIdentifiers()
    {
        ProbeFakeTransport transport = TransportWithTelemetry(count: 3, intervalMs: 5);
        var live = new LiveCollector();
        var runner = new ProbeRunner(Options(telemetryMs: 200));

        ProbeReport report = await runner.RunAsync(transport, live, TestContext.Current.CancellationToken);
        string text = ProbeTextReport.Format(report);
        string frames = string.Join('\n', live.Snapshot().Select(ProbeTextReport.FormatLiveFrame));

        Assert.DoesNotContain(ProbeBuffers.RawPath, text);
        Assert.DoesNotContain("SERIAL-SENTINEL", text);
        Assert.DoesNotContain("5EED0001", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("5EED0002", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("5EED0011", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("5EED0012", text, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("path~", text);
        Assert.Contains("serial~", text);
        Assert.Contains($"path~{ExpectedPathFingerprint()}", text);
        Assert.Matches("path~[0-9a-f]{8}(?![0-9a-f])", text);
        Assert.Matches("serial~[0-9a-f]{8}(?![0-9a-f])", text);

        Assert.DoesNotContain(ProbeBuffers.RawPath, frames);
        Assert.DoesNotContain("SERIAL-SENTINEL", frames);
    }

    [Fact]
    public async Task Run_OtherFirmwareTuple_ReadsDynamicDampeningFromLayout()
    {
        // E12.3 (R2): firmware 24.1.5 decodes field 10 from the fixed layout too.
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        channel.EnqueueFeature(FeatureReportParser.FirmwareLicenseReportId, ProbeBuffers.License(new FirmwareVersion(1, 24, 1, 5)));
        channel.EnqueueFeature(FeatureReportParser.HardwareSettingsReportId, ProbeBuffers.Hardware());
        channel.EnqueueFeature(FeatureReportParser.EffectSettingsReportId, ProbeBuffers.Effect());
        channel.EnqueueFeature(FeatureReportParser.GpioSettingsReportId, ProbeBuffers.Gpio());
        channel.EnqueueFeature(FeatureReportParser.AdcSettingsReportId, ProbeBuffers.Adc());
        ProbeFakeTransport transport = new(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 50, silenceMs: 20));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.NotNull(report.Effect);
        Assert.Equal(0xBEEF, report.Effect.DynamicDampeningStrength);
        string text = ProbeTextReport.Format(report);
        Assert.Contains("DynamicDampeningStrength=48879", text);
    }

    [Fact]
    public async Task Run_ConfirmedFirmwareTuple_InterpretsDynamicDampening()
    {
        ProbeFakeTransport transport = TransportWithSnapshot(new ProbeFakeChannel(ProbeBuffers.Candidate()));
        var runner = new ProbeRunner(Options(telemetryMs: 50, silenceMs: 20));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.NotNull(report.Effect);
        Assert.Equal(0xBEEF, report.Effect.DynamicDampeningStrength);
        Assert.Contains("DynamicDampeningStrength=48879", ProbeTextReport.Format(report));
    }

    [Fact]
    public async Task Run_AdapterFeatureTimeout_PoisonsChannelAndSkipsRemainingReads()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        ProbeBuffers.EnqueueFullSnapshot(channel);
        channel.FeatureFaults[FeatureReportParser.FirmwareLicenseReportId] = new TimeoutException("watchdog");
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 50, silenceMs: 20));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.Poisoned, report.Outcome);
        Assert.False(report.IsSuccess);
        Assert.True(report.Poisoned);
        Assert.True(channel.IsPoisoned);
        Assert.Equal(ProbeReleaseState.Confirmed, report.ReleaseState);
        Assert.Equal(ProbeStatus.Timeout, report.FeatureReads[0].Status);
        Assert.All(report.FeatureReads.Skip(1), read => Assert.Equal(ProbeStatus.Skipped, read.Status));
        Assert.Single(channel.FeatureReadThreadIds); // no further reads after the timeout
        Assert.Null(report.Telemetry);
        Assert.Contains("treated as unusable", report.FeatureReads[0].Detail);
        Assert.Contains("Outcome: Poisoned", ProbeTextReport.Format(report));
    }

    [Fact]
    public async Task Run_ExternalFeatureTimeout_StopsObservationWithoutAdapterPoison()
    {
        // H-02: the probe's outer bound may fire before the adapter watchdog, so the channel
        // itself is healthy. The local poison flag must still stop telemetry observation and
        // every further HID request.
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate())
        {
            TelemetryAfterFeatureReads = 1,
            TelemetryCount = 50,
            TelemetryIntervalMs = 5,
            PoisonOnFeatureTimeout = false,
        };
        ProbeBuffers.EnqueueFullSnapshot(channel);
        channel.FeatureFaults[FeatureReportParser.GpioSettingsReportId] = new TimeoutException("outer bound");
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 200, silenceMs: 50));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.False(channel.IsPoisoned); // proves the adapter did not poison: this was the outer bound
        Assert.Equal(ProbeOutcome.Poisoned, report.Outcome);
        Assert.True(report.Poisoned);
        Assert.Null(report.Telemetry); // observation was never started
        Assert.Equal(4, channel.FeatureReadThreadIds.Count); // 0x25, 0x21, 0x22, 0xA1 only
        Assert.Contains(report.FeatureReads, r => r.ReportId == FeatureReportParser.GpioSettingsReportId && r.Status == ProbeStatus.Timeout);
        Assert.Contains(report.Notes, note => note.Contains("became unusable", StringComparison.Ordinal));
        Assert.Equal(ProbeReleaseState.Confirmed, report.ReleaseState);
    }

    [Fact]
    public async Task Run_PoisonedAfterLastFeatureRead_IsNeverReportedAsSuccess()
    {
        // H-01: all groups read, then the channel is poisoned. This is not a successful diagnostic.
        ProbeFakeChannel channel = null!;
        channel = new ProbeFakeChannel(ProbeBuffers.Candidate())
        {
            OnFeatureReadCompleted = count =>
            {
                if (count == 5)
                    channel.IsPoisoned = true;
            },
        };
        ProbeBuffers.EnqueueFullSnapshot(channel);
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 100, silenceMs: 50));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.Poisoned, report.Outcome);
        Assert.False(report.IsSuccess);
        Assert.True(report.Poisoned);
        Assert.Null(report.Telemetry);
        Assert.Equal(5, report.FeatureReads.Count);
        Assert.All(report.FeatureReads, read => Assert.Equal(ProbeStatus.Ok, read.Status));
        Assert.Equal(ProbeReleaseState.Confirmed, report.ReleaseState);
    }

    [Fact]
    public async Task Run_ProtocolFault_StopsWithoutFurtherReads()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        ProbeBuffers.EnqueueFullSnapshot(channel);
        channel.FeatureFaults[FeatureReportParser.FirmwareLicenseReportId] = new InvalidDataException("wrong report id");
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 50, silenceMs: 20));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.Incomplete, report.Outcome);
        Assert.False(report.IsSuccess);
        Assert.Equal(ProbeStatus.ProtocolFault, report.FeatureReads[0].Status);
        Assert.All(report.FeatureReads.Skip(1), read => Assert.Equal(ProbeStatus.Skipped, read.Status));
        Assert.Single(channel.FeatureReadThreadIds);
        Assert.Equal(ProbeReleaseState.Confirmed, report.ReleaseState);
    }

    [Fact]
    public async Task Run_DisconnectDuringTelemetry_IsNotReportedAsSuccess()
    {
        ProbeFakeTransport transport = TransportWithTelemetry(count: 5, intervalMs: 20, disconnectAfter: true);
        var runner = new ProbeRunner(Options(telemetryMs: 500, silenceMs: 100));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.Disconnected, report.Outcome);
        Assert.False(report.IsSuccess);
        Assert.True(report.Disconnected);
        Assert.NotNull(report.DisconnectDetail);
        Assert.NotNull(report.Telemetry);
        Assert.True(report.Telemetry.SampleCount > 0); // partial data is preserved
        Assert.Equal(ProbeReleaseState.Confirmed, report.ReleaseState);
        string text = ProbeTextReport.Format(report);
        Assert.Contains("Outcome: Disconnected", text);
        Assert.Contains("disconnect: yes", text);
    }

    [Fact]
    public async Task Run_DisconnectedBeforeFeatures_ReportsDisconnectedWithoutReads()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        ProbeBuffers.EnqueueFullSnapshot(channel);
        channel.Disconnect();
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 50, silenceMs: 20));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.Disconnected, report.Outcome);
        Assert.False(report.IsSuccess);
        Assert.True(report.Disconnected);
        Assert.Empty(channel.FeatureReadThreadIds);
        Assert.All(report.FeatureReads, read => Assert.Equal(ProbeStatus.Skipped, read.Status));
        Assert.Equal(ProbeReleaseState.Confirmed, report.ReleaseState);
    }

    [Fact]
    public async Task Run_VoluntaryDisposeAfterSuccess_StillReportsCompleted()
    {
        // Regression (C-P2-S2 hardware run): the real channel's Dispose drops
        // IsConnected; the runner must not reinterpret its own voluntary close as a
        // terminal disconnect. The fake now mirrors that (Dispose => !IsConnected).
        ProbeFakeTransport transport = TransportWithTelemetry(count: 10, intervalMs: 15);
        var runner = new ProbeRunner(Options(telemetryMs: 400, silenceMs: 100));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.Equal(1, transport.Channel.DisposeCount);
        Assert.False(transport.Channel.IsConnected); // realistic post-dispose state
        Assert.Equal(ProbeOutcome.Completed, report.Outcome);
        Assert.True(report.IsSuccess); // Program.cs maps IsSuccess to exit code 0
        Assert.False(report.Disconnected);
        Assert.False(report.Poisoned);
        Assert.Equal(ProbeReleaseState.Confirmed, report.ReleaseState);
        string text = ProbeTextReport.Format(report);
        Assert.Contains("Outcome: Completed", text);
        Assert.Contains("disconnect: no", text);
    }

    [Fact]
    public async Task Run_DisconnectLatchedBeforeClosingWithoutEvent_StillReportsDisconnected()
    {
        // Detection during closing must survive the fix: a disconnect latched before
        // the runner's voluntary Dispose (event not yet dispatched) is snapshotted
        // at finally entry and still classifies as Disconnected, never success.
        ProbeFakeChannel channel = null!;
        channel = new ProbeFakeChannel(ProbeBuffers.Candidate())
        {
            OnFeatureReadCompleted = count =>
            {
                if (count == 5)
                    channel.DisconnectWithoutEvent();
            },
        };
        ProbeBuffers.EnqueueFullSnapshot(channel);
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 120, silenceMs: 40));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.All(report.FeatureReads, read => Assert.Equal(ProbeStatus.Ok, read.Status)); // data preserved
        Assert.Equal(ProbeOutcome.Disconnected, report.Outcome);
        Assert.False(report.IsSuccess);
        Assert.True(report.Disconnected);
        Assert.Equal(ProbeReleaseState.Confirmed, report.ReleaseState);
    }

    [Fact]
    public async Task Run_DisconnectRaisedDuringClosing_StillReportsDisconnected()
    {
        // Real disconnect delivered while the runner is already in voluntary closing
        // (inside Dispose, before the realistic close transition): the Disconnected
        // handler stays subscribed through Dispose/physical wait, so the run must
        // classify as Disconnected even though all data was collected.
        ProbeFakeChannel channel = null!;
        channel = new ProbeFakeChannel(ProbeBuffers.Candidate())
        {
            TelemetryAfterFeatureReads = 5,
            TelemetryCount = 10,
            TelemetryIntervalMs = 15,
        };
        channel.OnDisposeStarting = () => channel.Disconnect();
        ProbeBuffers.EnqueueFullSnapshot(channel);
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 400, silenceMs: 100));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.All(report.FeatureReads, read => Assert.Equal(ProbeStatus.Ok, read.Status));
        Assert.Equal(ProbeOutcome.Disconnected, report.Outcome);
        Assert.False(report.IsSuccess);
        Assert.True(report.Disconnected);
        Assert.Equal(ProbeReleaseState.Confirmed, report.ReleaseState);
        Assert.Equal(1, channel.DisposeCount);
    }

    [Fact]
    public async Task Run_DisconnectLatchedSilentlyAtClosingEntry_StillReportsDisconnected()
    {
        // Delayed-delivery model: the latch becomes visible (!IsConnected, no event)
        // after the finally-entry snapshot point but before the dispose delegate
        // runs its own pre-Dispose snapshot. Simulated by latching silently from a
        // feature-completion hook is covered by the sibling test; here the latch
        // happens on a background transition right as telemetry ends, before closing.
        ProbeFakeChannel channel = null!;
        channel = new ProbeFakeChannel(ProbeBuffers.Candidate())
        {
            TelemetryAfterFeatureReads = 5,
            TelemetryCount = 10,
            TelemetryIntervalMs = 15,
            OnFeatureReadCompleted = count =>
            {
                if (count == 5)
                {
                    // Latch without event now; delivery would arrive later (during
                    // closing the runner is still subscribed, and the pre-Dispose
                    // snapshot inside the delegate also observes !IsConnected).
                    channel.DisconnectWithoutEvent();
                }
            },
        };
        ProbeBuffers.EnqueueFullSnapshot(channel);
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 120, silenceMs: 40));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.All(report.FeatureReads, read => Assert.Equal(ProbeStatus.Ok, read.Status));
        Assert.Equal(ProbeOutcome.Disconnected, report.Outcome);
        Assert.False(report.IsSuccess);
        Assert.True(report.Disconnected);
        Assert.Equal(ProbeReleaseState.Confirmed, report.ReleaseState);
    }

    [Fact]
    public async Task Run_UnconfirmedReleaseWithFullData_NeverReportsSuccess()
    {
        // Even with every group read and telemetry collected, an unconfirmed physical
        // release can never be a success (claim may be retained).
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate(), FakePhysicalCloseMode.NeverCompletes)
        {
            TelemetryAfterFeatureReads = 5,
            TelemetryCount = 10,
            TelemetryIntervalMs = 15,
        };
        ProbeBuffers.EnqueueFullSnapshot(channel);
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 400, silenceMs: 100, closeMs: 80));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.All(report.FeatureReads, read => Assert.Equal(ProbeStatus.Ok, read.Status));
        Assert.NotNull(report.Telemetry);
        Assert.True(report.Telemetry.SampleCount > 0);
        Assert.Equal(ProbeOutcome.ReleaseUnconfirmed, report.Outcome);
        Assert.False(report.IsSuccess);
        Assert.Equal(ProbeReleaseState.NotConfirmed, report.ReleaseState);
        Assert.True(report.HoldsUnreleasedClaim);
    }

    [Fact]
    public async Task Run_NoStrictCandidate_ReportsNoDeviceWithoutClaim()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        var transport = new ProbeFakeTransport(
            channel,
            ProbeBuffers.Candidate(usagePage: 0x0001, usage: 0x0004));
        var runner = new ProbeRunner(Options());

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.NoDevice, report.Outcome);
        Assert.Equal(0, transport.OpenCount);
        Assert.Null(report.Device);
        Assert.Empty(report.Candidates);
        Assert.Equal(ProbeOpenState.NotAttempted, report.OpenState);
        Assert.Equal(ProbeReleaseState.NotApplicable, report.ReleaseState);
        Assert.False(report.HoldsUnreleasedClaim);
        Assert.NotEmpty(report.Notes);

        string text = ProbeTextReport.Format(report);
        Assert.Contains("Release: not applicable", text);
        Assert.DoesNotContain("claim retained", text);
    }

    [Fact]
    public async Task Run_MultipleStrictCandidates_RefusesToChooseSilently()
    {
        const string secondPath = @"\\?\hid#vid_045b&pid_59d7&mi_00#SECOND-SENTINEL-AA11#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        var transport = new ProbeFakeTransport(
            channel,
            ProbeBuffers.Candidate(),
            ProbeBuffers.Candidate(path: secondPath));
        var runner = new ProbeRunner(Options());

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.AmbiguousDevice, report.Outcome);
        Assert.False(report.IsSuccess);
        Assert.Equal(0, transport.OpenCount);
        Assert.Null(report.Device);
        Assert.Equal(2, report.Candidates.Count);
        Assert.Equal(ProbeOpenState.NotAttempted, report.OpenState);
        Assert.Equal(ProbeReleaseState.NotApplicable, report.ReleaseState);
        Assert.NotEqual(report.Candidates[0].PathFingerprint, report.Candidates[1].PathFingerprint);

        string text = ProbeTextReport.Format(report);
        Assert.Contains($"path~{ExpectedPathFingerprint()}", text);
        Assert.Contains($"path~{ExpectedPathFingerprint(secondPath)}", text);
        Assert.DoesNotContain(ProbeBuffers.RawPath, text);
        Assert.DoesNotContain("SECOND-SENTINEL", text);
        Assert.DoesNotContain("claim retained", text);
    }

    [Fact]
    public async Task Run_SingleStrictCandidateAmongNoise_IsOpened()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        ProbeBuffers.EnqueueFullSnapshot(channel);
        var transport = new ProbeFakeTransport(
            channel,
            ProbeBuffers.Candidate(usagePage: 0x0001, usage: 0x0004),
            ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 50, silenceMs: 20));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.Equal(1, transport.OpenCount);
        Assert.NotNull(report.Device);
        Assert.Single(report.Candidates);
        Assert.Equal(ProbeOpenState.Opened, report.OpenState);
        Assert.Equal(ProbeOutcome.CompletedNoTelemetry, report.Outcome);
        Assert.True(report.IsSuccess);
    }

    [Fact]
    public void FeatureReportOrder_IsReadOnlyAndStable()
    {
        Assert.Equal<byte>([0x25, 0x21, 0x22, 0xA1, 0xA2], ProbeRunner.FeatureReportOrder);
        Assert.IsNotType<byte[]>(ProbeRunner.FeatureReportOrder);

        var mutable = Assert.IsAssignableFrom<IList<byte>>(ProbeRunner.FeatureReportOrder);
        Assert.Throws<NotSupportedException>(() => mutable[0] = 0xFF);
        Assert.Equal<byte>([0x25, 0x21, 0x22, 0xA1, 0xA2], ProbeRunner.FeatureReportOrder);
    }

    [Fact]
    public async Task Run_OpenFailure_ReportsOpenFailedWithoutAnyRead()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate())
        {
            OpenException = new IOException("claim refused"),
        };
        var runner = new ProbeRunner(Options(telemetryMs: 50, silenceMs: 20));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.OpenFailed, report.Outcome);
        Assert.Equal(ProbeOpenState.NotOpened, report.OpenState);
        Assert.Equal(ProbeReleaseState.NotApplicable, report.ReleaseState);
        Assert.False(report.HoldsUnreleasedClaim);
        Assert.NotNull(report.Device);
        Assert.Empty(report.FeatureReads);
        Assert.Equal(0, channel.FeatureReadCount);
        Assert.Equal(0, channel.DisposeCount);

        string text = ProbeTextReport.Format(report);
        Assert.Contains("Channel: not opened", text);
        Assert.Contains("Release: not applicable (no channel was created)", text);
        Assert.DoesNotContain("claim retained", text);
    }

    [Fact]
    public async Task Run_OpenTimeout_ReportsUnverifiedReleaseAndClosesLateChannel()
    {
        using var gate = new ManualResetEventSlim(false);
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate())
        {
            OpenGate = gate,
            IgnoreOpenCancellation = true,
        };
        var runner = new ProbeRunner(Options(openMs: 80, closeMs: 80, telemetryMs: 50, silenceMs: 20));

        var stopwatch = Stopwatch.StartNew();
        ProbeReport report;
        try
        {
            report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);
            stopwatch.Stop();

            Assert.Equal(ProbeOutcome.TimedOut, report.Outcome);
            Assert.Equal(ProbeOpenState.PendingLateOpen, report.OpenState);
            Assert.Equal(ProbeReleaseState.Pending, report.ReleaseState);
            Assert.False(report.PhysicalReleaseConfirmed);
            Assert.False(report.HoldsUnreleasedClaim); // never handed to the probe
            Assert.Empty(report.FeatureReads);
            Assert.Contains(report.Notes, note => note.Contains("still running", StringComparison.Ordinal));

            string text = ProbeTextReport.Format(report);
            Assert.Contains("Release: unverified", text);
            Assert.DoesNotContain("claim retained", text);
        }
        finally
        {
            gate.Set(); // release the abandoned blocking open thread
        }

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
        await channel.PhysicalCloseCompletion.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);
        Assert.Equal(1, channel.DisposeCount);
        Assert.True(channel.IsDisposed);
    }

    [Fact]
    public async Task Run_OpenTimeout_LateCleanupFailureIsReported()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            using var gate = new ManualResetEventSlim(false);
            var channel = new ProbeFakeChannel(ProbeBuffers.Candidate(), FakePhysicalCloseMode.ThrowOnDispose);
            var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate())
            {
                OpenGate = gate,
                IgnoreOpenCancellation = true,
            };
            var runner = new ProbeRunner(Options(openMs: 60, closeMs: 2000, telemetryMs: 50, silenceMs: 20));

            var run = runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);
            await Task.Delay(120, TestContext.Current.CancellationToken);
            gate.Set(); // the late open now returns a channel whose Dispose fails
            ProbeReport report = await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal(ProbeOutcome.TimedOut, report.Outcome);
            Assert.Equal(ProbeOpenState.NotOpened, report.OpenState);
            Assert.Equal(ProbeReleaseState.Failed, report.ReleaseState);
            Assert.Contains(report.Notes, note => note.Contains("Dispose failed", StringComparison.Ordinal));
            Assert.Contains("Release: error", ProbeTextReport.Format(report));
            Assert.True(ProcessWriteLockout.IsLatched);
            Assert.Equal(WriteLockoutReason.PhysicalReleaseFailed, ProcessWriteLockout.Reason);
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public async Task Run_OpenTimeout_LateChannelCleanedUpBeforeReport_ReportsNotOpenedConfirmed()
    {
        // E4.2: the cleanup of a late channel completed and its physical release was confirmed,
        // so the report must not claim that the open is still pending. The probe never used the
        // late channel, therefore the open state is NotOpened and the release is Confirmed.
        using var gate = new ManualResetEventSlim(false);
        using var started = new ManualResetEventSlim(false);
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate())
        {
            OpenGate = gate,
            OpenStarted = started,
            IgnoreOpenCancellation = true,
        };
        var runner = new ProbeRunner(Options(openMs: 40, closeMs: 2000, telemetryMs: 50, silenceMs: 20));

        Task<ProbeReport> run = runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);
        Assert.True(started.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        // Let the open bound expire while the bounded cleanup is waiting, then let the late
        // open return a channel; the cleanup disposes it and confirms physical release.
        await Task.Delay(200, TestContext.Current.CancellationToken);
        gate.Set();

        ProbeReport report = await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.TimedOut, report.Outcome);
        Assert.Equal(ProbeOpenState.NotOpened, report.OpenState);
        Assert.Equal(ProbeReleaseState.Confirmed, report.ReleaseState);
        Assert.True(report.PhysicalReleaseConfirmed);
        Assert.False(report.ChannelOpened);
        Assert.False(report.HoldsUnreleasedClaim);
        Assert.Equal(1, channel.DisposeCount);
        Assert.True(channel.IsDisposed);
        Assert.Contains(report.Notes, note => note.Contains("physical release was confirmed", StringComparison.Ordinal));

        string text = ProbeTextReport.Format(report);
        Assert.Contains("Release: confirmed", text);
        Assert.Contains("late channel was disposed", text);
        Assert.DoesNotContain("Release: unverified", text);
        Assert.DoesNotContain("still outstanding", text);
        Assert.DoesNotContain("claim retained", text);
    }

    [Fact]
    public async Task Run_EnumerationFailure_ReportsEnumerationFailed()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate())
        {
            EnumerateException = new InvalidOperationException("enumeration unavailable"),
        };
        var runner = new ProbeRunner(Options());

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.EnumerationFailed, report.Outcome);
        Assert.Equal(0, transport.OpenCount);
        Assert.Equal(ProbeReleaseState.NotApplicable, report.ReleaseState);
    }

    [Fact]
    public async Task Run_EnumerationTimeout_StopsWithoutOpening()
    {
        using var gate = new ManualResetEventSlim(false);
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate())
        {
            EnumerateGate = gate,
        };
        var runner = new ProbeRunner(Options(enumerateMs: 80));

        try
        {
            var stopwatch = Stopwatch.StartNew();
            ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);
            stopwatch.Stop();

            Assert.Equal(ProbeOutcome.TimedOut, report.Outcome);
            Assert.Equal(0, transport.OpenCount);
            Assert.Equal(ProbeReleaseState.NotApplicable, report.ReleaseState);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
        }
        finally
        {
            gate.Set(); // release the abandoned blocking enumeration thread
        }
    }

    [Fact]
    public async Task Run_PhysicalReleaseUnconfirmed_ReportsNotConfirmed()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate(), FakePhysicalCloseMode.NeverCompletes);
        ProbeBuffers.EnqueueFullSnapshot(channel);
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 50, silenceMs: 20, closeMs: 80));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.ReleaseUnconfirmed, report.Outcome);
        Assert.Equal(ProbeOpenState.Opened, report.OpenState);
        Assert.Equal(ProbeReleaseState.NotConfirmed, report.ReleaseState);
        Assert.True(report.HoldsUnreleasedClaim);
        Assert.Contains(report.Notes, note => note.Contains("claim may be retained", StringComparison.Ordinal));
        Assert.Contains("not confirmed (device claim may be retained)", ProbeTextReport.Format(report));
        Assert.Equal(1, channel.DisposeCount);
    }

    [Fact]
    public async Task Run_DisposeThrows_ReportsReleaseFailed()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate(), FakePhysicalCloseMode.ThrowOnDispose);
        ProbeBuffers.EnqueueFullSnapshot(channel);
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 50, silenceMs: 20, closeMs: 80));

        ProbeReport report = await runner.RunAsync(transport, live: null, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.ReleaseUnconfirmed, report.Outcome);
        Assert.Equal(ProbeReleaseState.Failed, report.ReleaseState);
        Assert.True(report.HoldsUnreleasedClaim);
        Assert.Contains(report.Notes, note => note.Contains("Dispose failed", StringComparison.Ordinal));
        Assert.Contains(report.Notes, note => note.Contains("Physical state is unknown", StringComparison.Ordinal));
        Assert.Contains("Release: error", ProbeTextReport.Format(report));
    }

    [Fact]
    public async Task Run_TelemetryBeforeWindow_IsExcludedFromMeasurement()
    {
        // M-01: samples received during the feature phase are live data, not the measured window.
        ProbeFakeChannel channel = null!;
        var live = new LiveCollector();
        channel = new ProbeFakeChannel(ProbeBuffers.Candidate())
        {
            OnFeatureReadCompleted = count =>
            {
                if (count == 5)
                    channel.EmitTelemetryFrames(3);
            },
        };
        ProbeBuffers.EnqueueFullSnapshot(channel);
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 120, silenceMs: 40));

        ProbeReport report = await runner.RunAsync(transport, live, TestContext.Current.CancellationToken);

        Assert.Equal(3, live.Snapshot().Count);
        Assert.Equal(ProbeOutcome.CompletedNoTelemetry, report.Outcome);
        Assert.NotNull(report.Telemetry);
        Assert.Equal(0, report.Telemetry.SampleCount);
        Assert.True(report.Telemetry.Window > TimeSpan.Zero);
        Assert.Null(report.Telemetry.SamplesPerSecond);
        Assert.Empty(report.Telemetry.TorqueGraph);
        Assert.Contains(report.Notes, note => note.Contains("No telemetry within", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Run_LiveConsumerThrows_RunStillCompletes()
    {
        ProbeFakeTransport transport = TransportWithTelemetry(count: 3, intervalMs: 10);
        var runner = new ProbeRunner(Options(telemetryMs: 120, silenceMs: 50));

        ProbeReport report = await runner.RunAsync(transport, new ThrowingProgress(), TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcome.Completed, report.Outcome);
        Assert.True(report.IsSuccess);
        Assert.Equal(ProbeReleaseState.Confirmed, report.ReleaseState);
    }

    [Fact]
    public async Task Run_BlockingHidCalls_NeverRunOnTheCallingThread()
    {
        var channel = new ProbeFakeChannel(ProbeBuffers.Candidate());
        ProbeBuffers.EnqueueFullSnapshot(channel);
        var transport = new ProbeFakeTransport(channel, ProbeBuffers.Candidate());
        var runner = new ProbeRunner(Options(telemetryMs: 50, silenceMs: 20));
        var result = new TaskCompletionSource<ProbeReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        int callingThreadId = 0;

        var callingThread = new Thread(() =>
        {
            callingThreadId = Environment.CurrentManagedThreadId;
            try
            {
                result.SetResult(runner.RunAsync(transport, live: null, CancellationToken.None).GetAwaiter().GetResult());
            }
            catch (Exception ex)
            {
                result.SetException(ex);
            }
        }, maxStackSize: 256 * 1024)
        {
            IsBackground = true,
        };

        callingThread.Start();
        ProbeReport report = await result.Task.WaitAsync(
            TimeSpan.FromSeconds(15),
            TestContext.Current.CancellationToken);

        Assert.True(report.IsSuccess);
        Assert.NotEqual(0, callingThreadId);
        Assert.NotEmpty(transport.EnumerateThreadIds);
        Assert.All(transport.EnumerateThreadIds, id => Assert.NotEqual(callingThreadId, id));
        Assert.All(transport.OpenThreadIds, id => Assert.NotEqual(callingThreadId, id));
        Assert.All(channel.FeatureReadThreadIds, id => Assert.NotEqual(callingThreadId, id));
        Assert.All(channel.DisposeThreadIds, id => Assert.NotEqual(callingThreadId, id));
    }

    [Fact]
    public async Task Run_CancelledBeforeStart_ReturnsCancelledWithoutOpening()
    {
        ProbeFakeTransport transport = TransportWithSnapshot(new ProbeFakeChannel(ProbeBuffers.Candidate()));
        var runner = new ProbeRunner(Options());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        ProbeReport report = await runner.RunAsync(transport, live: null, cts.Token);

        Assert.Equal(ProbeOutcome.Cancelled, report.Outcome);
        Assert.Equal(0, transport.OpenCount);
        Assert.Equal(ProbeOpenState.NotAttempted, report.OpenState);
        Assert.Equal(ProbeReleaseState.NotApplicable, report.ReleaseState);
    }

    [Fact]
    public async Task Run_CancelledDuringTelemetry_StillClosesWithinBound()
    {
        ProbeFakeTransport transport = TransportWithSnapshot(new ProbeFakeChannel(ProbeBuffers.Candidate()));
        var runner = new ProbeRunner(Options(telemetryMs: 5000, silenceMs: 5000, closeMs: 1000));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));

        var stopwatch = Stopwatch.StartNew();
        ProbeReport report = await runner.RunAsync(transport, live: null, cts.Token)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        stopwatch.Stop();

        Assert.Equal(ProbeOutcome.Cancelled, report.Outcome);
        Assert.Equal(ProbeReleaseState.Confirmed, report.ReleaseState);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AbandonedBlockingOperation_FaultAfterTimeout_IsObserved()
    {
        // E4.2: WaitAsync cannot stop a blocking call. Its eventual exception must be observed,
        // otherwise it would surface later as an unobserved task exception.
        using var started = new ManualResetEventSlim(false);
        using var gate = new ManualResetEventSlim(false);
        var observed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> operation = ProbeRunner.RunBlockingAsync<int>(
            () =>
            {
                started.Set();
                gate.Wait();
                throw new LateFaultException("late timeout fault");
            },
            TimeSpan.FromMilliseconds(60),
            CancellationToken.None,
            fault => observed.TrySetResult(fault));

        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<TimeoutException>(async () => await operation);
            Assert.False(observed.Task.IsCompleted); // the abandoned operation is still blocked
        }
        finally
        {
            gate.Set();
        }

        Exception late = await observed.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken);
        var aggregate = Assert.IsType<AggregateException>(late);
        Assert.IsType<LateFaultException>(aggregate.InnerException);
        Assert.Contains("late timeout fault", aggregate.InnerException!.Message);
    }

    [Fact]
    public async Task AbandonedBlockingOperation_FaultAfterCancellation_IsObserved()
    {
        using var started = new ManualResetEventSlim(false);
        using var gate = new ManualResetEventSlim(false);
        var observed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();

        Task<int> operation = ProbeRunner.RunBlockingAsync<int>(
            () =>
            {
                started.Set();
                gate.Wait();
                throw new LateFaultException("late cancellation fault");
            },
            TimeSpan.FromSeconds(30),
            cts.Token,
            fault => observed.TrySetResult(fault));

        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await operation);
            Assert.False(observed.Task.IsCompleted); // the abandoned operation is still blocked
        }
        finally
        {
            gate.Set();
        }

        Exception late = await observed.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken);
        var aggregate = Assert.IsType<AggregateException>(late);
        Assert.IsType<LateFaultException>(aggregate.InnerException);
        Assert.Contains("late cancellation fault", aggregate.InnerException!.Message);
    }

    [Fact]
    public void FormatLiveFrame_UsesNormalizedPercentAndExplicitUnknowns()
    {
        var state = new ProbeLiveState(
            Connected: true,
            FirmwareVersion: new FirmwareVersion(1, 26, 1, 1),
            IsRegistered: true,
            PositionRaw: 1000,
            TorqueRaw: 123,
            TorquePercent: 1.23,
            PositionDegrees: null,
            SampleCount: 3,
            SamplesPerSecond: null,
            TorqueGraph: [1, 2, 3]);

        string frame = ProbeTextReport.FormatLiveFrame(state);

        Assert.Contains("connected", frame);
        Assert.Contains("fw=1/26.1.1", frame);
        Assert.Contains("registered=yes", frame);
        Assert.Contains("position raw=1000", frame);
        Assert.Contains("deg unknown", frame);
        Assert.Contains("torque raw=123", frame);
        Assert.Contains("normalized=1.23%", frame);
        Assert.Contains("rate unknown", frame);
        Assert.Contains("ffb ", frame);
        Assert.DoesNotContain("N·m", frame);
        Assert.DoesNotContain("Nm", frame);
        Assert.DoesNotContain("Нм", frame);
    }

    private sealed class LiveCollector : IProgress<ProbeLiveState>
    {
        private readonly object _sync = new();
        private readonly List<ProbeLiveState> _states = [];

        public void Report(ProbeLiveState value)
        {
            lock (_sync)
            {
                _states.Add(value);
            }
        }

        public IReadOnlyList<ProbeLiveState> Snapshot()
        {
            lock (_sync)
            {
                return [.. _states];
            }
        }
    }

    private sealed class ThrowingProgress : IProgress<ProbeLiveState>
    {
        public void Report(ProbeLiveState value) => throw new InvalidOperationException("live consumer fault");
    }

    private sealed class LateFaultException(string message) : Exception(message);
}
