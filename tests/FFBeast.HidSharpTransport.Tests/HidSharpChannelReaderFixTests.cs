using System.Diagnostics;
using FFBeast.Core.Diagnostics;
using FFBeast.Core.Transport;

namespace FFBeast.HidSharpTransport.Tests;

/// <summary>
/// C-P2 regression tests: (1) the real stream seam must request exactly the caller's
/// buffer length (never an oversized intermediate buffer that lets one Read return
/// several coalesced 65-byte HID reports, observed as n=195); (2) a reader protocol
/// fault is latched under the gate so a waiting feature call cannot begin physical
/// I/O afterwards; (3) bounded requested/returned diagnostics on protocol fault;
/// (4) S2 feature priority: a continuous telemetry reader must yield the gate to a
/// waiting feature call instead of starving it past its watchdog (C-P2 repeat).
/// </summary>
[Collection("ProcessWideState")]
public sealed class HidSharpChannelReaderFixTests
{
    // Per-test instance: guarantee a clean process-wide barrier at each test start.
    public HidSharpChannelReaderFixTests() => FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();

    private static HidDeviceSnapshot VendorSnapshot(string path)
        => new(0x045B, 0x59D7, path, "FFBeast Wheel", [0xFF7200A1u], 65, 65, 65);

    private static byte[] Buffer65(byte reportId, byte marker = 0)
    {
        var b = new byte[65];
        b[0] = reportId;
        b[1] = marker;
        return b;
    }

    private static async Task Eventually(Func<bool> condition, string because)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(3))
                throw new TimeoutException($"Condition not met: {because}");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private static ProbeDiagnosticEvent Single(ProbeDiagnosticLog log, string name)
        => ProbeDiagnosticLog.MergedEvents(log.Snapshot()).Single(e => e.Name == name);

    private static HidSharpTransportOptions DiagOptions(ProbeDiagnosticLog log, int featureTimeoutMs = 5000)
        => new() { FeatureTimeoutMs = featureTimeoutMs, TelemetryReadTimeoutMs = 50, DiagnosticSink = log };

    [Theory]
    [InlineData(10)]
    [InlineData(65)]
    public void SeamRead_RequestsExactlyCallerBufferLength(int callerLength)
    {
        int requested = -1;
        var handle = new RealHidSharpStreamHandle(exact =>
        {
            requested = exact.Length;
            exact.AsSpan().Fill(0xA3);
            return exact.Length;
        });

        byte[] caller = new byte[callerLength];
        int n = handle.Read(caller.AsSpan());

        Assert.Equal(callerLength, requested);
        Assert.Equal(callerLength, n);
        Assert.All(caller, b => Assert.Equal(0xA3, b));
    }

    [Theory]
    [InlineData(195)]
    [InlineData(-1)]
    public void SeamRead_RejectsReturnCountOutsideCallerBufferLength(int badReturn)
    {
        // A misbehaving delegate reporting a count outside [0, buffer.Length] (the old
        // C-P2 shape: 195 returned for a 65-byte destination, or a negative count)
        // violates the Stream.Read contract. The seam must reject it loudly rather
        // than clamp/truncate, so a contract violation can never masquerade as a
        // complete report; the channel surfaces this as a reader fault disconnect.
        var handle = new RealHidSharpStreamHandle(exact =>
        {
            exact.AsSpan().Fill(0xA3);
            return badReturn;
        });

        byte[] caller = new byte[65];
        Assert.Throws<InvalidOperationException>(() => handle.Read(caller.AsSpan()));
    }

    [Fact]
    public async Task ReaderSuccessfulReads_LogsOnlyFirstFiveReadOkDiagnostics()
    {
        string path = "path-cp2-readok-" + Guid.NewGuid().ToString("N");
        var log = new ProbeDiagnosticLog();
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(log));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int received = 0;
        channel.InputReceived += (_, _) => Interlocked.Increment(ref received);
        for (byte marker = 1; marker <= 7; marker++)
            stream.EnqueueInput(Buffer65(0xA3, marker));
        await Eventually(() => Volatile.Read(ref received) == 7, "seven telemetry reports delivered");

        // Bounded: exactly the first five successful reads are logged, each with
        // requested/returned lengths and Report ID, and never any payload.
        var readOk = ProbeDiagnosticLog.MergedEvents(log.Snapshot()).Where(e => e.Name == "reader.read_ok").ToList();
        Assert.Equal(5, readOk.Count);
        Assert.All(readOk, e =>
        {
            Assert.Equal(65, Convert.ToInt32(e.Fields["requestedLength"]));
            Assert.Equal(65, Convert.ToInt32(e.Fields["returnedLength"]));
            Assert.Equal(0xA3, Convert.ToInt32(e.Fields["actualReportId"]));
        });

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReaderProtocolFault_LatchedUnderGate_FeaturePhysicalNeverBeginsAfterFault()
    {
        string path = "path-cp2-gate-" + Guid.NewGuid().ToString("N");
        var log = new ProbeDiagnosticLog();
        var stream = new FakeStreamHandle { BlockReadUntilReleased = true };
        stream.EnqueueInput(Buffer65(0x01, 9)); // wrong Report ID: reader protocol fault
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(log));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        // Reader holds the gate inside the blocked Read; the feature call waits for it.
        Assert.True(stream.ReadEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        var call = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        await Task.Delay(150, TestContext.Current.CancellationToken);

        stream.ReleaseBlockedRead();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await call);

        // Physical feature I/O never began after the fault was detected.
        Assert.False(stream.FeatureEntered.IsSet);
        Assert.DoesNotContain(ProbeDiagnosticLog.MergedEvents(log.Snapshot()), e => e.Name == "feature.physical.begin");
        Assert.False(channel.IsConnected);
        // B3 gate-wait branch: no physical op began and none hung, so no poison.
        Assert.False(channel.IsPoisoned);
        ProbeDiagnosticEvent noPoison = Single(log, "feature.discarded.no_poison");
        Assert.False((bool)noPoison.Fields["physicalCompleted"]!);
        Assert.Equal("reader.protocol_fault", noPoison.Fields["disconnectSource"]);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReaderShortRead_ProtocolFaultDiagnosticsCarryRequestedAndReturnedLengths()
    {
        string path = "path-cp2-short-" + Guid.NewGuid().ToString("N");
        var log = new ProbeDiagnosticLog();
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(log));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int disconnected = 0;
        channel.Disconnected += (_, _) => Interlocked.Increment(ref disconnected);

        byte[] shortReport = new byte[10];
        shortReport[0] = 0xA3;
        stream.EnqueueInput(shortReport);
        await Eventually(() => Volatile.Read(ref disconnected) == 1, "protocol fault disconnect");

        ProbeDiagnosticEvent fault = Single(log, "reader.protocol_fault");
        Assert.Equal(65, Convert.ToInt32(fault.Fields["requestedLength"]));
        Assert.Equal(10, Convert.ToInt32(fault.Fields["returnedLength"]));
        Assert.Equal(10, Convert.ToInt32(fault.Fields["n"]));
        Assert.Equal(0xA3, Convert.ToInt32(fault.Fields["actualReportId"]));

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ContinuousTelemetry_FeatureCompletesWithoutGateStarvation_AndTelemetryResumes()
    {
        string path = "path-s2-continuous-" + Guid.NewGuid().ToString("N");
        var log = new ProbeDiagnosticLog();
        var stream = new FakeStreamHandle { ContinuousTelemetry = true };
        stream.EnqueueFeature(Buffer65(0x22, 7));
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(log, featureTimeoutMs: 1000));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int received = 0;
        channel.InputReceived += (_, _) => Interlocked.Increment(ref received);
        await Eventually(() => Volatile.Read(ref received) >= 10, "continuous telemetry flowing");

        // Without S2 this starves: the reader re-acquires the gate every iteration
        // and the feature call dies with a gate_wait watchdog TimeoutException.
        byte[] result = await Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(0x22, result[0]);
        Assert.Equal(7, result[1]);
        Assert.False(channel.IsPoisoned);
        Assert.True(channel.IsConnected);
        AssertEvent(log, "feature.physical.begin");
        Assert.DoesNotContain(ProbeDiagnosticLog.MergedEvents(log.Snapshot()),
            e => e.Name == "feature.timeout" && (string)e.Fields["phase"]! == "gate_wait");

        // Reader resumes telemetry automatically after the feature completes.
        int atFeature = Volatile.Read(ref received);
        await Eventually(() => Volatile.Read(ref received) > atFeature + 5, "telemetry resumed after feature");

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ContinuousTelemetry_MultipleSimultaneousFeatureWaiters_AllComplete_AndTelemetryResumes()
    {
        string path = "path-s2-multi-" + Guid.NewGuid().ToString("N");
        var log = new ProbeDiagnosticLog();
        var stream = new FakeStreamHandle { ContinuousTelemetry = true };
        // Same Report ID for both: physical order between the two waiters is unspecified.
        stream.EnqueueFeature(Buffer65(0x22, 2));
        stream.EnqueueFeature(Buffer65(0x22, 3));
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(log, featureTimeoutMs: 2000));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int received = 0;
        channel.InputReceived += (_, _) => Interlocked.Increment(ref received);
        await Eventually(() => Volatile.Read(ref received) >= 10, "continuous telemetry flowing");

        Task<byte[]> first = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        Task<byte[]> second = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        byte[][] results = await Task.WhenAll(first, second)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.All(results, r => Assert.Equal(0x22, r[0]));
        Assert.Equal(new[] { (byte)2, (byte)3 }, results.Select(r => r[1]).OrderBy(m => m).ToArray());
        Assert.False(channel.IsPoisoned);
        Assert.True(channel.IsConnected);

        int atFeatures = Volatile.Read(ref received);
        await Eventually(() => Volatile.Read(ref received) > atFeatures + 5, "telemetry resumed after features");

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ContinuousTelemetry_DisconnectDuringBlockedFeature_CompletesReleaseWithoutPoisonOrHang()
    {
        string path = "path-s2-disconnect-" + Guid.NewGuid().ToString("N");
        var log = new ProbeDiagnosticLog();
        var stream = new FakeStreamHandle { ContinuousTelemetry = true, BlockFeature = true, IgnoreDisposeForFeature = true };
        stream.EnqueueFeature(Buffer65(0x22, 5));
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(log, featureTimeoutMs: 5000));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int received = 0;
        channel.InputReceived += (_, _) => Interlocked.Increment(ref received);
        await Eventually(() => Volatile.Read(ref received) >= 5, "continuous telemetry flowing");

        var call = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        Assert.True(stream.FeatureEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        // Disconnect while the feature holds the gate and the reader is yielded/parked.
        stream.RaiseClosed();
        stream.ReleaseFeature();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await call);

        // B3 + S2 interaction: discard after disconnect, no poison, and the parked
        // reader wakes/exits so physical release completes within the bound.
        Assert.False(channel.IsPoisoned);
        Assert.False(channel.IsConnected);
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    private static FFBeast.Core.Transport.WriteAuthorization TokenFor(
        object channel, long value = 3, FFBeast.Core.Protocol.FieldId field = FFBeast.Core.Protocol.FieldId.StaticDampeningStrength)
        => new(channel, field, index: 0, value, expectedBefore: value == 3 ? 2 : value == 11 ? 10 : 3);

    private static byte[] GenericReport(byte subcommand = 0x14, byte wireId = 8)
    {
        byte[] b = new byte[65];
        b[0] = 0xA3;
        b[1] = subcommand;
        b[2] = wireId;
        b[3] = 0;
        b[4] = 3;
        b[5] = 0;
        return b;
    }

    [Fact]
    public async Task SendOutputReport_ValidGenericReport_ReachesStreamAndChannelStaysHealthy()
    {
        string path = "path-write-ok-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        byte[] report = GenericReport();
        channel.SendOutputReport(report, TokenFor(channel));

        Assert.Single(stream.SentReports);
        Assert.Equal(report, stream.SentReports[0]);
        Assert.True(channel.IsConnected);
        Assert.False(channel.IsPoisoned);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendOutputReport_WrongShape_RejectedBeforeStream()
    {
        string path = "path-write-shape-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        Assert.Throws<ReportRefusedException>(() => channel.SendOutputReport(GenericReport(subcommand: 0x10)));
        Assert.Throws<ReportRefusedException>(() => channel.SendOutputReport(new byte[10]));
        Assert.Throws<ReportRefusedException>(() => channel.SendOutputReport(GenericReport(wireId: 255))); // unknown wire field
        Assert.Throws<ReportRefusedException>(() => channel.SendSaveReport(new byte[10]));
        Assert.Throws<ReportRefusedException>(() => channel.SendGenericCommandReport(new byte[10]));
        Assert.Empty(stream.SentReports);
        Assert.False(channel.IsPoisoned);
        Assert.False(FFBeast.Core.Transport.ProcessWriteLockout.IsLatched);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendOutputReport_LockoutLatched_ThrowsAndSendsNothing()
    {
        FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
        try
        {
            string path = "path-write-lockout-" + Guid.NewGuid().ToString("N");
            var stream = new FakeStreamHandle();
            var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
            var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
            var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

            FFBeast.Core.Transport.ProcessWriteLockout.Latch(FFBeast.Core.Transport.WriteLockoutReason.PhysicalReleaseFailed);
            Assert.Throws<FFBeast.Core.Transport.WriteLockoutException>(() => channel.SendOutputReport(GenericReport(), TokenFor(channel)));
            Assert.Empty(stream.SentReports);

            channel.Dispose();
            await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Empty(stream.SentReports);
        }
        finally
        {
            FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public async Task SendOutputReport_PhysicalTimeout_PoisonsChannel()
    {
        string path = "path-write-timeout-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockWrite = true };
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog(), featureTimeoutMs: 300));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<TimeoutException>(async () =>
            await Task.Run(() => channel.SendOutputReport(GenericReport(), TokenFor(channel)), TestContext.Current.CancellationToken));
        Assert.True(channel.IsPoisoned);

        stream.ReleaseWrite();
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendOutputReport_UnauthorizedFieldOrValue_RejectedBeforeStream()
    {
        string path = "path-write-unauth-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        // C-01/E8.5.1: the channel boundary requires a valid one-time authorization
        // for every report; semantically valid reports without one are refused
        // before the stream (admission policy itself lives in the Core writer).
        Assert.Throws<InvalidOperationException>(() => channel.SendOutputReport(GenericReport(wireId: 3)));
        byte[] wrongValue = GenericReport();
        wrongValue[4] = 50;
        Assert.Throws<InvalidOperationException>(() => channel.SendOutputReport(wrongValue));
        Assert.Empty(stream.SentReports);
        Assert.False(channel.IsPoisoned);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendOutputReport_AfterPhysicalWatchdog_LockoutLatchedAndSecondChannelBlocked()
    {
        FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
        try
        {
            string path1 = "path-write-h01a-" + Guid.NewGuid().ToString("N");
            var stream1 = new FakeStreamHandle { BlockWrite = true };
            var device1 = new FakeDeviceHandle(VendorSnapshot(path1), stream1);
            var transport1 = new HidSharpTransport(new FakeEnumerator(device1), DiagOptions(new ProbeDiagnosticLog(), featureTimeoutMs: 300));
            var channel1 = await transport1.OpenAsync(transport1.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

            await Assert.ThrowsAsync<TimeoutException>(async () =>
                await Task.Run(() => channel1.SendOutputReport(GenericReport(), TokenFor(channel1)), TestContext.Current.CancellationToken));
            Assert.True(channel1.IsPoisoned);
            // H-01: latched immediately at watchdog, while the physical write may still run.
            Assert.True(FFBeast.Core.Transport.ProcessWriteLockout.IsLatched);

            stream1.ReleaseWrite();
            channel1.Dispose();
            await channel1.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.True(FFBeast.Core.Transport.ProcessWriteLockout.IsLatched); // late completion does not unlatch

            // A different transport instance/device path in the same process is still blocked.
            string path2 = "path-write-h01b-" + Guid.NewGuid().ToString("N");
            var stream2 = new FakeStreamHandle();
            var device2 = new FakeDeviceHandle(VendorSnapshot(path2), stream2);
            var transport2 = new HidSharpTransport(new FakeEnumerator(device2), DiagOptions(new ProbeDiagnosticLog()));
            var channel2 = await transport2.OpenAsync(transport2.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

            Assert.Throws<FFBeast.Core.Transport.WriteLockoutException>(() => channel2.SendOutputReport(GenericReport(), TokenFor(channel2)));
            Assert.Empty(stream2.SentReports);

            channel2.Dispose();
            await channel2.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
        finally
        {
            FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public async Task SendOutputReport_WithoutOrReusedAuthorization_RejectedBeforeStream()
    {
        string path = "path-write-auth-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        // No token at all: even an otherwise approved first-trial value cannot send.
        Assert.Throws<InvalidOperationException>(() => channel.SendOutputReport(GenericReport()));
        Assert.Empty(stream.SentReports);

        // One-time token: first send consumes it, replay is refused.
        var token = TokenFor(channel);
        channel.SendOutputReport(GenericReport(), token);
        Assert.Single(stream.SentReports);
        Assert.Throws<InvalidOperationException>(() => channel.SendOutputReport(GenericReport(), token));
        Assert.Single(stream.SentReports);
        Assert.False(channel.IsPoisoned);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendOutputReport_AuthorizationForAnotherChannel_RejectedBeforeStream()
    {
        string path1 = "path-write-auth1-" + Guid.NewGuid().ToString("N");
        string path2 = "path-write-auth2-" + Guid.NewGuid().ToString("N");
        var stream1 = new FakeStreamHandle();
        var stream2 = new FakeStreamHandle();
        var transport = new HidSharpTransport(
            new FakeEnumerator(new FakeDeviceHandle(VendorSnapshot(path1), stream1), new FakeDeviceHandle(VendorSnapshot(path2), stream2)),
            DiagOptions(new ProbeDiagnosticLog()));
        var candidates = transport.EnumerateCandidates();
        var channel1 = await transport.OpenAsync(candidates.Single(c => c.DevicePath == path1), TestContext.Current.CancellationToken);
        var channel2 = await transport.OpenAsync(candidates.Single(c => c.DevicePath == path2), TestContext.Current.CancellationToken);

        Assert.Throws<InvalidOperationException>(() => channel2.SendOutputReport(GenericReport(), TokenFor(channel1)));
        Assert.Empty(stream2.SentReports);

        channel1.Dispose();
        await channel1.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        channel2.Dispose();
        await channel2.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendOutputReport_PGainAndIGain_AuthorizedSucceed()
    {
        string path = "path-write-pgain-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        byte[] pgain = GenericReport(wireId: (byte)FFBeast.Core.Protocol.FieldId.PGain);
        pgain[4] = 11;
        channel.SendOutputReport(pgain, TokenFor(channel, value: 11, field: FFBeast.Core.Protocol.FieldId.PGain));
        Assert.Single(stream.SentReports);

        // E8.5.1 generalized boundary: any semantically valid field with a valid
        // one-time authorization reaches the stream; admission (proof/trial) is
        // enforced by the Core writer before minting the authorization.
        byte[] igain = GenericReport(wireId: (byte)FFBeast.Core.Protocol.FieldId.IGain);
        igain[4] = 101;
        channel.SendOutputReport(igain,
            TokenFor(channel, value: 101, field: FFBeast.Core.Protocol.FieldId.IGain));
        Assert.Equal(2, stream.SentReports.Count);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendOutputReport_TokenWithWrongGeneration_RejectedBeforeStream()
    {
        string path = "path-write-expbefore-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        // E8.5.1 R1: an authorization minted under a different connection
        // generation is refused at the boundary; nothing reaches the stream.
        byte[] pgainRestore = GenericReport(wireId: (byte)FFBeast.Core.Protocol.FieldId.PGain);
        pgainRestore[4] = 10;
        var wrongGeneration = new FFBeast.Core.Transport.WriteAuthorization(
            channel, FFBeast.Core.Protocol.FieldId.PGain, index: 0, value: 10, expectedBefore: 11,
            generation: Guid.NewGuid());
        Assert.Throws<InvalidOperationException>(() => channel.SendOutputReport(pgainRestore, wrongGeneration));
        Assert.Empty(stream.SentReports);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    private static byte[] SaveReport()
    {
        byte[] b = new byte[65];
        b[0] = 0xA3;
        b[1] = 0x02;
        return b;
    }

    private static FFBeast.Core.Transport.SaveAuthorization SaveTokenFor(object channel, long expectedStatic = 3)
        => new(channel, expectedStatic);

    [Fact]
    public async Task SendGenericCommand_ExactPacketsOnce_TokenBoundAndSingleUse()
    {
        string path = "path-generic-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        // Reboot (0x01) with a valid token: exactly one exact packet reaches the stream.
        byte[] reboot = GenericReport(subcommand: 0x01, wireId: 0);
        reboot[4] = 0; // zero payload (helper defaults byte 4 to 3)
        channel.SendGenericCommandReport(reboot,
            new FFBeast.Core.Transport.GenericCommandAuthorization(channel, channel.SessionGeneration, 0x01));
        Assert.Single(stream.SentReports);
        Assert.Equal(0x01, stream.SentReports[0][1]);

        // Replayed token is refused; a token minted for another command is refused.
        var token = new FFBeast.Core.Transport.GenericCommandAuthorization(channel, channel.SessionGeneration, 0x04);
        byte[] center = GenericReport(subcommand: 0x04, wireId: 0);
        center[4] = 0;
        channel.SendGenericCommandReport(center, token);
        Assert.Equal(2, stream.SentReports.Count);
        Assert.Throws<InvalidOperationException>(() => channel.SendGenericCommandReport(center, token));
        Assert.Throws<InvalidOperationException>(() => channel.SendGenericCommandReport(reboot,
            new FFBeast.Core.Transport.GenericCommandAuthorization(channel, channel.SessionGeneration, 0x04)));
        Assert.Throws<InvalidOperationException>(() => channel.SendGenericCommandReport(reboot,
            new FFBeast.Core.Transport.GenericCommandAuthorization(channel, Guid.NewGuid(), 0x01)));
        Assert.Equal(2, stream.SentReports.Count);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendGenericCommandReport_DfuValidToken_SendsExactPacketOnce()
    {
        string path = "path-generic-dfu-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        byte[] dfu = GenericReport(subcommand: 0x03, wireId: 0);
        dfu[4] = 0; // zero payload (helper defaults byte 4 to 3)
        var token = new FFBeast.Core.Transport.GenericCommandAuthorization(channel, channel.SessionGeneration, 0x03);
        channel.SendGenericCommandReport(dfu, token);

        Assert.Single(stream.SentReports);
        Assert.Equal(0xA3, stream.SentReports[0][0]);
        Assert.Equal(0x03, stream.SentReports[0][1]);
        Assert.All(stream.SentReports[0][2..], b => Assert.Equal(0, b));
        Assert.Throws<InvalidOperationException>(() => channel.SendGenericCommandReport(dfu, token));
        Assert.Single(stream.SentReports);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendOutputReport_NonzeroTrailingByte_RejectedBeforeStream()
    {
        string path = "path-write-tail-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        byte[] report = GenericReport(); // Static u16 value 3 at bytes 4..5
        report[40] = 0x7F; // nonzero trailing byte (F-5)
        Assert.Throws<ReportRefusedException>(() => channel.SendOutputReport(report, TokenFor(channel)));
        Assert.Empty(stream.SentReports);
        Assert.False(channel.IsPoisoned);
        Assert.False(FFBeast.Core.Transport.ProcessWriteLockout.IsLatched);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendSaveReport_ValidToken_SendsAndStaysHealthy()
    {
        string path = "path-save-ok-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        channel.SendSaveReport(SaveReport(), SaveTokenFor(channel));

        Assert.Single(stream.SentReports);
        Assert.Equal(0x02, stream.SentReports[0][1]);
        Assert.True(channel.IsConnected);
        Assert.False(channel.IsPoisoned);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendSaveReport_WithoutToken_RejectedBeforeStream()
    {
        string path = "path-save-notoken-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        Assert.Throws<InvalidOperationException>(() => channel.SendSaveReport(SaveReport()));
        Assert.Empty(stream.SentReports);
        Assert.False(channel.IsPoisoned);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendSaveReport_DisconnectAfterPhysicalCompletion_IsExpectedSuccess()
    {
        string path = "path-save-reboot-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockWrite = true };
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        Task send = Task.Run(() => channel.SendSaveReport(SaveReport(), SaveTokenFor(channel)), TestContext.Current.CancellationToken);
        Assert.True(stream.WriteEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        stream.RaiseClosed(); // device reboots after save while physical write completes
        stream.ReleaseWrite();

        await send.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken); // must not throw
        Assert.Single(stream.SentReports);
        Assert.False(channel.IsPoisoned);
        Assert.False(FFBeast.Core.Transport.ProcessWriteLockout.IsLatched);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendSaveReport_PhysicalWatchdog_LatchesLockoutImmediately()
    {
        string path = "path-save-watchdog-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockWrite = true };
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog(), featureTimeoutMs: 300));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<TimeoutException>(async () =>
            await Task.Run(() => channel.SendSaveReport(SaveReport(), SaveTokenFor(channel)), TestContext.Current.CancellationToken));
        Assert.True(channel.IsPoisoned);
        Assert.True(FFBeast.Core.Transport.ProcessWriteLockout.IsLatched);

        stream.ReleaseWrite();
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(FFBeast.Core.Transport.ProcessWriteLockout.IsLatched); // late completion does not unlatch
    }

    [Fact]
    public async Task SendSaveReport_DisconnectBeforeSend_RefusedAndNothingSent()
    {
        string path = "path-save-premature-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        stream.RaiseClosed(); // terminal disconnect latched BEFORE any send attempt
        Assert.True(channel.HasTerminalDisconnect);

        Assert.Throws<InvalidOperationException>(() => channel.SendSaveReport(SaveReport(), SaveTokenFor(channel)));
        Assert.Empty(stream.SentReports);
        Assert.False(channel.IsPoisoned);
        Assert.False(FFBeast.Core.Transport.ProcessWriteLockout.IsLatched);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task SendOutputReport_PostSendArgumentException_StillLatchesLockout()
    {
        FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
        try
        {
            string path = "path-post-send-argex-" + Guid.NewGuid().ToString("N");
            var stream = new FakeStreamHandle { WriteException = new ArgumentException("simulated post-send stream fault") };
            var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
            var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
            var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

            await Assert.ThrowsAsync<ArgumentException>(() =>
                Task.Run(() => channel.SendOutputReport(GenericReport(), TokenFor(channel)), TestContext.Current.CancellationToken));

            Assert.True(FFBeast.Core.Transport.ProcessWriteLockout.IsLatched);
            Assert.False(channel.IsConnected);
            Assert.True(stream.WriteEntered.IsSet);

            channel.Dispose();
            await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
        finally
        {
            FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public async Task DisposeHangs_ReleaseWatchdog_LatchesLockout_LateReleaseDoesNotClear()
    {
        FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
        string path = "path-hang-dispose-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockDispose = true };
        var enumerator = new FakeEnumerator(new FakeDeviceHandle(VendorSnapshot(path), stream));
        var options = new HidSharpTransportOptions
        {
            FeatureTimeoutMs = 2000,
            TelemetryReadTimeoutMs = 50,
            PhysicalReleaseTimeoutMs = 150,
            DiagnosticSink = new ProbeDiagnosticLog(),
        };
        var transport = new HidSharpTransport(enumerator, options);
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
        try
        {
            channel.Dispose();
            Assert.True(stream.DisposeEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

            await Eventually(() => FFBeast.Core.Transport.ProcessWriteLockout.IsLatched, "release watchdog latches lockout");
            Assert.Equal(FFBeast.Core.Transport.WriteLockoutReason.PhysicalReleaseUnconfirmed,
                FFBeast.Core.Transport.ProcessWriteLockout.Reason);
            Assert.False(channel.PhysicalReleaseFailed);
            Assert.False(channel.PhysicalCloseCompletion.IsCompleted);

            // Claim retained: reopening the same path is refused while release is unconfirmed.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken));

            stream.ReleaseDispose();
            await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.True(stream.Disposed);
            Assert.True(FFBeast.Core.Transport.ProcessWriteLockout.IsLatched); // late success never clears automatically
        }
        finally
        {
            stream.ReleaseDispose();
            FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public async Task DisposeHangsThenThrows_LateFailure_KeepsLockoutAndMarksPhysicalReleaseFailed()
    {
        FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
        string path = "path-hang-throw-dispose-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockDispose = true, DisposeThrows = true };
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), new HidSharpTransportOptions
        {
            FeatureTimeoutMs = 2000,
            TelemetryReadTimeoutMs = 50,
            PhysicalReleaseTimeoutMs = 150,
        });
        var channel = (HidSharpChannel)await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
        try
        {
            channel.Dispose();
            Assert.True(stream.DisposeEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            await Eventually(() => FFBeast.Core.Transport.ProcessWriteLockout.IsLatched, "release watchdog latches lockout");

            stream.ReleaseDispose();
            // Wait for the failure handler to finish latch/event/dispatcher transition
            // before the test resets the process-wide lockout.
            await channel.DispatcherCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            await Eventually(() => channel.PhysicalReleaseFailed, "late Dispose failure observed");

            Assert.False(channel.PhysicalCloseCompletion.IsCompleted);
            Assert.True(FFBeast.Core.Transport.ProcessWriteLockout.IsLatched);
            Assert.Equal(FFBeast.Core.Transport.WriteLockoutReason.PhysicalReleaseFailed,
                FFBeast.Core.Transport.ProcessWriteLockout.Reason);
            // Ownership stays retained after a failed physical release.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken));
        }
        finally
        {
            stream.ReleaseDispose();
            FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
        }
    }

    private static void AssertEvent(ProbeDiagnosticLog log, string name)
        => Assert.Contains(ProbeDiagnosticLog.MergedEvents(log.Snapshot()), e => e.Name == name);

    [Fact]
    public async Task HasTerminalDisconnect_LatchesSynchronouslyOnRealDisconnect()
    {
        string path = "path-latch-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        Assert.False(channel.HasTerminalDisconnect);
        stream.RaiseClosed();
        // Synchronous latch: visible immediately, without waiting for dispatcher delivery.
        Assert.True(channel.HasTerminalDisconnect);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PhysicalReleaseFailure_LatchesProcessWriteLockout()
    {
        FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
        try
        {
            string path = "path-lockout-" + Guid.NewGuid().ToString("N");
            var stream = new FakeStreamHandle { DisposeThrows = true };
            var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
            var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
            var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

            channel.Dispose();

            await Eventually(() => FFBeast.Core.Transport.ProcessWriteLockout.IsLatched, "write lockout latched after failed physical release");
            // Reason not asserted here: parallel classes in this assembly may latch
            // first with FailedOpenCleanup (first reason wins process-wide by design).
            Assert.True(channel.PhysicalReleaseFailed);
        }
        finally
        {
            FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public async Task HasTerminalDisconnect_StaysFalseAfterVoluntaryDispose()
    {
        string path = "path-latch-voluntary-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(new ProbeDiagnosticLog()));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        Assert.False(channel.HasTerminalDisconnect);
        Assert.False(channel.IsConnected); // voluntary close drops connected, never the latch
    }
}
