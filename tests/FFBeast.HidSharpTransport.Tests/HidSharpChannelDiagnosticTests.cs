using System.Diagnostics;
using FFBeast.Core.Diagnostics;
using FFBeast.Core.Transport;

namespace FFBeast.HidSharpTransport.Tests;

/// <summary>
/// E5.1 B.1 diagnostic regression tests for the real HidSharpChannel via fake seams.
/// B3 (implemented after C-P2 evidence): a discard of a successfully completed
/// physical operation after a disconnect observed from another source does NOT
/// poison; these tests prove the diagnostic source trail for each disconnect origin.
/// </summary>
[Collection("ProcessWideState")]
public sealed class HidSharpChannelDiagnosticTests
{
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

    private static void AssertEvent(ProbeDiagnosticLog log, string name)
        => Assert.Contains(ProbeDiagnosticLog.MergedEvents(log.Snapshot()), e => e.Name == name);

    private static HidSharpTransportOptions DiagOptions(ProbeDiagnosticLog log, int featureTimeoutMs = 5000)
        => new() { FeatureTimeoutMs = featureTimeoutMs, TelemetryReadTimeoutMs = 50, DiagnosticSink = log };

    [Fact]
    public async Task MissingPathDuringGetFeature_EmitsDeviceListSourceAndDiscardDiagnostics()
    {
        string path = "path-diag-missing-" + Guid.NewGuid().ToString("N");
        var log = new ProbeDiagnosticLog();
        var stream = new FakeStreamHandle { BlockFeature = true, IgnoreDisposeForFeature = true };
        stream.EnqueueFeature(Buffer65(0x22, 5));
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var enumerator = new FakeEnumerator(device);
        var transport = new HidSharpTransport(enumerator, DiagOptions(log));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        var call = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        Assert.True(stream.FeatureEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        enumerator.RemoveDevice(path);
        enumerator.RaiseChanged();
        await Eventually(() =>
            ProbeDiagnosticLog.MergedEvents(log.Snapshot()).Any(e => e.Name == "disconnect.mark"),
            "disconnect.mark from missing path");

        stream.ReleaseFeature();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await call);

        // B3: physical GetFeature completed; discard after an externally observed
        // disconnect must not poison (no hung physical operation exists).
        Assert.False(channel.IsPoisoned);
        Assert.False(channel.IsConnected);
        Assert.DoesNotContain(ProbeDiagnosticLog.MergedEvents(log.Snapshot()), e => e.Name == "channel.poison");
        ProbeDiagnosticEvent noPoison = Single(log, "feature.discarded.no_poison");
        Assert.True((bool)noPoison.Fields["physicalCompleted"]!);
        Assert.Equal("device_list.missing_path", noPoison.Fields["disconnectSource"]);

        AssertEvent(log, "device_list.changed");
        AssertEvent(log, "device_list.presence_check");
        ProbeDiagnosticEvent presence = log.Snapshot().Events.Last(e => e.Name == "device_list.presence_check");
        Assert.False((bool)presence.Fields["present"]!);

        ProbeDiagnosticEvent mark = Single(log, "disconnect.mark");
        Assert.Equal("device_list.missing_path", mark.Fields["reason"]);

        ProbeDiagnosticEvent post = Single(log, "feature.postcheck.discarded_disconnected");
        Assert.Equal("device_list.missing_path", post.Fields["disconnectSource"]);

        AssertEvent(log, "feature.physical.begin");
        AssertEvent(log, "feature.physical.end");

        string json = log.ToJsonLines();
        Assert.DoesNotContain(path, json);
        Assert.DoesNotContain("path-diag-missing", json);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StreamClosedDuringGetFeature_EmitsClosedSourceAndDiscardDiagnostics()
    {
        string path = "path-diag-closed-" + Guid.NewGuid().ToString("N");
        var log = new ProbeDiagnosticLog();
        var stream = new FakeStreamHandle { BlockFeature = true, IgnoreDisposeForFeature = true };
        stream.EnqueueFeature(Buffer65(0x22, 5));
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(log));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        var call = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        Assert.True(stream.FeatureEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        stream.RaiseClosed();
        stream.ReleaseFeature();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await call);

        // B3: same discard semantics for the stream.closed source.
        Assert.False(channel.IsPoisoned);
        ProbeDiagnosticEvent noPoison2 = Single(log, "feature.discarded.no_poison");
        Assert.True((bool)noPoison2.Fields["physicalCompleted"]!);
        Assert.Equal("stream.closed", noPoison2.Fields["disconnectSource"]);

        AssertEvent(log, "stream.closed");
        ProbeDiagnosticEvent mark = Single(log, "disconnect.mark");
        Assert.Equal("stream.closed", mark.Fields["reason"]);
        ProbeDiagnosticEvent post = Single(log, "feature.postcheck.discarded_disconnected");
        Assert.Equal("stream.closed", post.Fields["disconnectSource"]);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReaderFault_EmitsReaderExceptionAndDisconnectMark()
    {
        string path = "path-diag-readerfault-" + Guid.NewGuid().ToString("N");
        var log = new ProbeDiagnosticLog();
        var stream = new FakeStreamHandle { ThrowOnRead = true };
        var candidate = new HidDeviceCandidate(0x045B, 0x59D7, path, 0xFF72, 0xA1, 65, 65, 65, "FFBeast Wheel");
        var channel = new HidSharpChannel(stream, candidate, DiagOptions(log));

        int raised = 0;
        channel.Disconnected += (_, _) => Interlocked.Increment(ref raised);
        channel.StartReader();
        await Eventually(() => Volatile.Read(ref raised) == 1, "disconnect raised");

        ProbeDiagnosticEvent rex = Single(log, "reader.exception");
        Assert.Equal("IOException", rex.Fields["exceptionType"]);
        Assert.Equal("reader.read", rex.Fields["exceptionSite"]);
        ProbeDiagnosticEvent mark = Single(log, "disconnect.mark");
        Assert.Equal("reader.exception", mark.Fields["reason"]);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReaderProtocolFault_EmitsProtocolFaultDiagnosticsWithActualId()
    {
        string path = "path-diag-proto-" + Guid.NewGuid().ToString("N");
        var log = new ProbeDiagnosticLog();
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(log));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int disconnected = 0;
        channel.Disconnected += (_, _) => Interlocked.Increment(ref disconnected);
        stream.EnqueueInput(Buffer65(0x01, 9));
        await Eventually(() => Volatile.Read(ref disconnected) == 1, "protocol fault disconnect");

        ProbeDiagnosticEvent fault = Single(log, "reader.protocol_fault");
        Assert.Equal(65, Convert.ToInt32(fault.Fields["n"]));
        Assert.Equal(65, Convert.ToInt32(fault.Fields["requestedLength"]));
        Assert.Equal(65, Convert.ToInt32(fault.Fields["returnedLength"]));
        Assert.Equal(65, Convert.ToInt32(fault.Fields["expectedLength"]));
        Assert.Equal(1, Convert.ToInt32(fault.Fields["actualReportId"]));
        Assert.Equal(0xA3, Convert.ToInt32(fault.Fields["expectedReportId"]));

        ProbeDiagnosticEvent mark = Single(log, "disconnect.mark");
        Assert.Equal("reader.protocol_fault", mark.Fields["reason"]);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task WatchdogTimeout_EmitsTimeoutAndPoisonDiagnostics_ThenLateCompletionReleases()
    {
        string path = "path-diag-watchdog-" + Guid.NewGuid().ToString("N");
        var log = new ProbeDiagnosticLog();
        var stream = new FakeStreamHandle { BlockFeature = true, IgnoreDisposeForFeature = true };
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device), DiagOptions(log, featureTimeoutMs: 300));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        Assert.Throws<TimeoutException>(() => channel.GetFeatureReport(0x22));
        Assert.True(channel.IsPoisoned);
        Assert.False(channel.IsConnected);
        Assert.False(channel.PhysicalCloseCompletion.IsCompleted);

        ProbeDiagnosticEvent timeout = Single(log, "feature.timeout");
        Assert.Equal("physical_wait", timeout.Fields["phase"]);
        Assert.Equal(0x22, Convert.ToInt32(timeout.Fields["reportId"]));
        Assert.True((bool)timeout.Fields["watchdogExpired"]!);

        ProbeDiagnosticEvent poison = Single(log, "channel.poison");
        Assert.Equal("feature.watchdog.physical_wait", poison.Fields["reason"]);

        ProbeDiagnosticEvent mark = Single(log, "disconnect.mark");
        Assert.Equal("feature.watchdog.physical_wait", mark.Fields["reason"]);

        stream.ReleaseFeature();
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(stream.Disposed);
    }
}
