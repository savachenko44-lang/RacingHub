using System.Diagnostics;
using FFBeast.Core.Transport;

namespace FFBeast.HidSharpTransport.Tests;

[Collection("ProcessWideState")]
public sealed class HidSharpTransportTests
{
    private static HidDeviceSnapshot VendorSnapshot(string path, int featureLength = 65)
        => new(0x045B, 0x59D7, path, "FFBeast Wheel", [0xFF7200A1u], 65, 65, featureLength);

    private static HidDeviceSnapshot JoystickSnapshot(string path)
        => new(0x045B, 0x59D7, path, "FFBeast Joystick", [0x00010004u], 13, 0, 0);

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

    [Fact]
    public void Enumerate_MapsVendorAndJoystickUsages()
    {
        var transport = new HidSharpTransport(new FakeEnumerator(
            new FakeDeviceHandle(VendorSnapshot("path-vendor"), new FakeStreamHandle()),
            new FakeDeviceHandle(JoystickSnapshot("path-joy"), new FakeStreamHandle())));

        var candidates = transport.EnumerateCandidates();

        Assert.Equal(2, candidates.Count);
        var vendor = candidates.Single(c => c.DevicePath == "path-vendor");
        Assert.Equal(0xFF72, vendor.UsagePage);
        Assert.Equal(0xA1, vendor.Usage);
        var joy = candidates.Single(c => c.DevicePath == "path-joy");
        Assert.Equal(1, joy.UsagePage);
        Assert.Equal(4, joy.Usage);
    }

    [Fact]
    public async Task Open_VendorInterface_Succeeds_JoystickIsRefusedWithoutFallback()
    {
        var joyStream = new FakeStreamHandle();
        var joy = new FakeDeviceHandle(JoystickSnapshot("path-joy"), joyStream);
        var vendor = new FakeDeviceHandle(VendorSnapshot("path-vendor"), new FakeStreamHandle());
        var transport = new HidSharpTransport(new FakeEnumerator(joy, vendor));
        var candidates = transport.EnumerateCandidates();

        var joyCandidate = candidates.Single(c => c.DevicePath == "path-joy");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => transport.OpenAsync(joyCandidate, TestContext.Current.CancellationToken));
        Assert.Contains("non-vendor", ex.Message);
        Assert.Equal(0, joy.OpenCount);

        var vendorCandidate = candidates.Single(c => c.DevicePath == "path-vendor");
        var opened = await transport.OpenAsync(vendorCandidate, TestContext.Current.CancellationToken);
        Assert.Equal("path-vendor", opened.Candidate.DevicePath);
        Assert.Equal(1, vendor.OpenCount);
        opened.Dispose(); await opened.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Open_UsesExplicitCandidateWhenMultipleVendors()
    {
        var first = new FakeDeviceHandle(VendorSnapshot("path-a"), new FakeStreamHandle());
        var second = new FakeDeviceHandle(VendorSnapshot("path-b"), new FakeStreamHandle());
        var transport = new HidSharpTransport(new FakeEnumerator(first, second));
        var candidates = transport.EnumerateCandidates();
        Assert.Equal(2, candidates.Count(c => c.UsagePage == 0xFF72));

        var opened = await transport.OpenAsync(candidates.Single(c => c.DevicePath == "path-b"), TestContext.Current.CancellationToken);
        Assert.Equal("path-b", opened.Candidate.DevicePath);
        Assert.Equal(0, first.OpenCount);
        Assert.Equal(1, second.OpenCount);
        opened.Dispose(); await opened.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Open_WrongReportLengths_ThrowsDiagnostic()
    {
        var device = new FakeDeviceHandle(VendorSnapshot("path-vendor", featureLength: 64), new FakeStreamHandle());
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var candidate = transport.EnumerateCandidates().Single();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => transport.OpenAsync(candidate, TestContext.Current.CancellationToken));
        Assert.Contains("feature=64", ex.Message);
        Assert.Contains("65", ex.Message);
        Assert.Equal(0, device.OpenCount);
    }

    [Fact]
    public async Task Open_PreCancelledToken_DoesNotOpen()
    {
        var device = new FakeDeviceHandle(VendorSnapshot("path-vendor"), new FakeStreamHandle());
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var candidate = transport.EnumerateCandidates().Single();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => transport.OpenAsync(candidate, new CancellationToken(canceled: true)));
        Assert.Equal(0, device.OpenCount);
    }

    [Fact]
    public async Task Channel_GetFeature_ReturnsCopy_AndSetsReadTimeout()
    {
        var stream = new FakeStreamHandle();
        stream.EnqueueFeature(Buffer65(0x22, 42));
        var device = new FakeDeviceHandle(VendorSnapshot("path-vendor"), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device),
            new HidSharpTransportOptions { TelemetryReadTimeoutMs = 123 });
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        Assert.Equal(123, stream.ReadTimeout);
        byte[] result = channel.GetFeatureReport(0x22);
        Assert.Equal(0x22, stream.LastFeatureRequestId);
        Assert.Equal(42, result[1]);
        result[1] = 99;
        stream.EnqueueFeature(Buffer65(0x22, 43));
        Assert.Equal(43, channel.GetFeatureReport(0x22)[1]);
        channel.Dispose(); await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Channel_Telemetry_DeliversValidReport_AndDisconnectsOnWrongId()
    {
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot("path-vendor"), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int received = 0;
        byte[]? last = null;
        channel.InputReceived += (_, e) => { received++; last = e.ApiBuffer; };
        bool disconnected = false;
        channel.Disconnected += (_, _) => disconnected = true;

        stream.EnqueueInput(Buffer65(0xA3, 7));
        await Eventually(() => received == 1, "valid telemetry delivered");
        Assert.Equal(7, last![1]);

        stream.EnqueueInput(Buffer65(0x01, 9));
        await Eventually(() => disconnected, "wrong report id disconnects");
        Assert.False(channel.IsConnected);
        channel.Dispose(); await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Channel_ReadFailure_RaisesDisconnectedOnce()
    {
        string path = "path-readfail-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { ThrowOnRead = true };
        var candidate = new HidDeviceCandidate(0x045B, 0x59D7, path, 0xFF72, 0xA1, 65, 65, 65, "FFBeast Wheel");
        // Construct directly so the subscription precedes StartReader: a transport open
        // may disconnect before the caller can subscribe (documented: re-check state).
        var channel = new HidSharpChannel(stream, candidate);

        int raised = 0;
        channel.Disconnected += (_, _) => Interlocked.Increment(ref raised);
        channel.StartReader();
        await Eventually(() => Volatile.Read(ref raised) == 1, "disconnect raised");
        Assert.False(channel.IsConnected);
        Assert.Throws<InvalidOperationException>(() => channel.GetFeatureReport(0x22));
        channel.Dispose(); await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Channel_BlockedFeature_TimesOutAndPoisonsChannel()
    {
        var stream = new FakeStreamHandle { BlockFeature = true };
        var device = new FakeDeviceHandle(VendorSnapshot("path-vendor"), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device),
            new HidSharpTransportOptions { FeatureTimeoutMs = 2000, TelemetryReadTimeoutMs = 50 });
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        Assert.Throws<TimeoutException>(() => channel.GetFeatureReport(0x22));
        Assert.True(channel.IsPoisoned);
        Assert.False(channel.IsConnected);
        // No new operation may start on a poisoned channel.
        Assert.Throws<InvalidOperationException>(() => channel.GetFeatureReport(0x22));

        stream.ReleaseFeature();
        channel.Dispose(); await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task Channel_Dispose_UnblocksReader_AndIgnoresLateEvents()
    {
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot("path-vendor"), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device),
            new HidSharpTransportOptions());
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int received = 0;
        channel.InputReceived += (_, _) => received++;
        stream.EnqueueInput(Buffer65(0xA3, 1));
        await Eventually(() => received == 1, "first telemetry delivered");

        var sw = Stopwatch.StartNew();
        channel.Dispose(); await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Dispose took {sw.Elapsed}");
        channel.Dispose(); await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken); // idempotent

        stream.EnqueueInput(Buffer65(0xA3, 2));
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.Equal(1, received);
    }

    [Fact]
    public async Task Channel_DisposeWhileReaderBlocked_Completes()
    {
        var stream = new FakeStreamHandle { BlockReadUntilDisposed = true };
        var device = new FakeDeviceHandle(VendorSnapshot("path-vendor"), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device),
            new HidSharpTransportOptions());
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        var sw = Stopwatch.StartNew();
        channel.Dispose(); await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Dispose took {sw.Elapsed}");
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task Reopen_BlockedWhilePhysicalIncomplete_NewTransportCannotBypass()
    {
        string path = "path-reopen-" + Guid.NewGuid().ToString("N");
        var firstStream = new FakeStreamHandle { BlockFeature = true, IgnoreDisposeForFeature = true };
        var created = new List<FakeStreamHandle>();
        var device = new FakeDeviceHandle(VendorSnapshot(path), firstStream)
        {
            StreamFactory = () =>
            {
                var s = created.Count == 0 ? firstStream : new FakeStreamHandle();
                created.Add(s);
                return s;
            },
        };
        var enumerator = new FakeEnumerator(device);
        var transport1 = new HidSharpTransport(enumerator,
            new HidSharpTransportOptions { FeatureTimeoutMs = 2000, TelemetryReadTimeoutMs = 50 });
        var channel1 = await transport1.OpenAsync(transport1.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        Assert.Throws<TimeoutException>(() => channel1.GetFeatureReport(0x22));
        Assert.True(channel1.IsPoisoned);
        Assert.False(channel1.PhysicalCloseCompletion.IsCompleted);

        var transport2 = new HidSharpTransport(enumerator);
        var candidate2 = transport2.EnumerateCandidates().Single();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport2.OpenAsync(candidate2, TestContext.Current.CancellationToken));

        firstStream.ReleaseFeature();
        await channel1.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        channel1.Dispose();

        var channel2 = await transport2.OpenAsync(candidate2, TestContext.Current.CancellationToken);
        Assert.Equal(path, channel2.Candidate.DevicePath);
        Assert.NotEqual(channel1.SessionGeneration, channel2.SessionGeneration);
        channel2.Dispose();
        await channel2.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Dispose_ReturnsPromptly_WhenReadIgnoresDispose_UntilReleased()
    {
        string path = "path-blockread-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockReadUntilDisposed = true, IgnoreDisposeForRead = true };
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        var sw = Stopwatch.StartNew();
        channel.Dispose();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Logical Dispose took {sw.Elapsed}");
        Assert.False(channel.PhysicalCloseCompletion.IsCompleted);

        stream.ReleaseRead();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConcurrentGetFeatureCalls_AreSerializedOnStream()
    {
        string path = "path-serial-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockFeature = true };
        stream.EnqueueFeature(Buffer65(0x22, 1));
        stream.EnqueueFeature(Buffer65(0x22, 2));
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device),
            new HidSharpTransportOptions { FeatureTimeoutMs = 5000, TelemetryReadTimeoutMs = 50 });
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        var first = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        Assert.True(stream.FeatureEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        var second = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, stream.MaxFeatureConcurrency);

        stream.ReleaseFeature();
        byte[] a = await first;
        byte[] b = await second;
        Assert.Equal(new[] { (byte)1, (byte)2 }, new[] { a[1], b[1] }.OrderBy(v => v).ToArray());
        Assert.Equal(1, stream.MaxFeatureConcurrency);
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ClosedDuringFeature_DiscardsResult_AndNotifiesOnce()
    {
        string path = "path-closed-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockFeature = true, IgnoreDisposeForFeature = true };
        stream.EnqueueFeature(Buffer65(0x22, 5));
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device),
            new HidSharpTransportOptions { FeatureTimeoutMs = 5000, TelemetryReadTimeoutMs = 50 });
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int disconnected = 0;
        channel.Disconnected += (_, _) => disconnected++;
        var call = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        Assert.True(stream.FeatureEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        stream.RaiseClosed();
        stream.ReleaseFeature();

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await call);
        await Eventually(() => disconnected == 1, "disconnect delivered exactly once");
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Open_StaleCandidateSnapshotMismatch_IsRejected()
    {
        string path = "path-stale-" + Guid.NewGuid().ToString("N");
        var device = new FakeDeviceHandle(VendorSnapshot(path), new FakeStreamHandle());
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var candidate = transport.EnumerateCandidates().Single();

        device.Snapshot = VendorSnapshot(path, featureLength: 64);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.OpenAsync(candidate, TestContext.Current.CancellationToken));
        Assert.Contains("64", ex.Message);
        Assert.Equal(0, device.OpenCount);
    }

    [Fact]
    public async Task ReadTimeouts_DoNotDisconnect_AndLaterTelemetryStillDelivered()
    {
        string path = "path-timeout-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device),
            new HidSharpTransportOptions { TelemetryReadTimeoutMs = 50 });
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int received = 0;
        channel.InputReceived += (_, _) => received++;
        bool disconnected = false;
        channel.Disconnected += (_, _) => disconnected = true;

        await Task.Delay(250, TestContext.Current.CancellationToken);
        Assert.True(channel.IsConnected);
        Assert.False(disconnected);

        stream.EnqueueInput(Buffer65(0xA3, 3));
        await Eventually(() => received == 1, "telemetry after timeouts delivered");
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConcurrentDisposeCalls_AreIdempotentAndComplete()
    {
        string path = "path-race-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockFeature = true };
        stream.EnqueueFeature(Buffer65(0x22, 9));
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device),
            new HidSharpTransportOptions { FeatureTimeoutMs = 5000, TelemetryReadTimeoutMs = 50 });
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        var featureCall = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        Assert.True(stream.FeatureEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        var disposals = Enumerable.Range(0, 3)
            .Select(_ => Task.Run(channel.Dispose, TestContext.Current.CancellationToken))
            .ToArray();
        await Task.WhenAll(disposals).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        stream.ReleaseFeature();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<Exception>(async () => await featureCall);
    }

    [Fact]
    public async Task DisposeThrows_PhysicalStateUnknown_ClaimRetained()
    {
        string path = "path-dispose-throws-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { DisposeThrows = true };
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var enumerator = new FakeEnumerator(device);
        var transport = new HidSharpTransport(enumerator);
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        channel.Dispose();
        await Task.Delay(300, TestContext.Current.CancellationToken);

        Assert.False(channel.PhysicalCloseCompletion.IsCompleted);
        Assert.True(channel.PhysicalReleaseFailed);

        var transport2 = new HidSharpTransport(enumerator);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport2.OpenAsync(transport2.EnumerateCandidates().Single(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EventHandlerExceptions_DoNotBreakChannelOrClose()
    {
        string path = "path-handler-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        stream.EnqueueFeature(Buffer65(0x22, 3));
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int inputAttempts = 0;
        channel.InputReceived += (_, _) => { inputAttempts++; throw new InvalidOperationException("handler boom"); };
        int disconnectAttempts = 0;
        channel.Disconnected += (_, _) => { disconnectAttempts++; throw new InvalidOperationException("handler boom"); };

        stream.EnqueueInput(Buffer65(0xA3, 1));
        stream.EnqueueInput(Buffer65(0xA3, 2));
        await Eventually(() => inputAttempts == 2, "both telemetry handler calls attempted");
        Assert.True(channel.IsConnected);

        // Feature path unaffected by the throwing telemetry handler.
        Assert.Equal(3, channel.GetFeatureReport(0x22)[1]);

        stream.RaiseClosed();
        await Eventually(() => disconnectAttempts == 1, "disconnect handler attempted despite throwing");
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task BlockingInputHandler_DoesNotBlockFeatureOperation()
    {
        string path = "path-blocking-handler-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        stream.EnqueueFeature(Buffer65(0x22, 8));
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device),
            new HidSharpTransportOptions { FeatureTimeoutMs = 5000, TelemetryReadTimeoutMs = 50 });
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        using var handlerEntered = new ManualResetEventSlim(false);
        using var releaseHandler = new ManualResetEventSlim(false);
        channel.InputReceived += (_, _) =>
        {
            handlerEntered.Set();
            releaseHandler.Wait(TestContext.Current.CancellationToken);
        };

        stream.EnqueueInput(Buffer65(0xA3, 4));
        Assert.True(handlerEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        var feature = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        byte[] result = await feature.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(8, result[1]);

        releaseHandler.Set();
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task FeatureIOException_DisconnectsWithoutPoisoning()
    {
        string path = "path-io-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { FeatureException = new IOException("simulated device gone") };
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<IOException>(async () => await Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken));
        Assert.False(channel.IsPoisoned);
        Assert.False(channel.IsConnected);
        Assert.Throws<InvalidOperationException>(() => channel.GetFeatureReport(0x22));
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task FeatureUnexpectedException_PoisonsChannel()
    {
        string path = "path-unexpected-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { FeatureException = new InvalidOperationException("simulated unexpected") };
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken));
        Assert.True(channel.IsPoisoned);
        Assert.False(channel.IsConnected);
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task FailedOpenCleanup_SuccessfulDisposeReleasesClaim_ThrowingDisposeRetainsIt()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            // Case 1: ctor fails (ReadTimeout setter), stream Dispose succeeds -> claim released, reopen works.
            string path1 = "path-failopen-" + Guid.NewGuid().ToString("N");
            var stream1 = new FakeStreamHandle { ThrowOnSetReadTimeout = true };
            var device1 = new FakeDeviceHandle(VendorSnapshot(path1), stream1);
            var transport1 = new HidSharpTransport(new FakeEnumerator(device1));
            var candidate1 = transport1.EnumerateCandidates().Single();
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => transport1.OpenAsync(candidate1, TestContext.Current.CancellationToken));
            Assert.False(ProcessWriteLockout.IsLatched);
            stream1.ThrowOnSetReadTimeout = false;
            var reopened = await transport1.OpenAsync(candidate1, TestContext.Current.CancellationToken);
            reopened.Dispose();
            await reopened.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.False(ProcessWriteLockout.IsLatched);

            // Case 2: ctor fails and stream Dispose throws -> physical state unknown, claim retained.
            string path2 = "path-failopen2-" + Guid.NewGuid().ToString("N");
            var stream2 = new FakeStreamHandle { ThrowOnSetReadTimeout = true, DisposeThrows = true };
            var device2 = new FakeDeviceHandle(VendorSnapshot(path2), stream2);
            var transport2 = new HidSharpTransport(new FakeEnumerator(device2));
            var candidate2 = transport2.EnumerateCandidates().Single();
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => transport2.OpenAsync(candidate2, TestContext.Current.CancellationToken));
            Assert.True(ProcessWriteLockout.IsLatched);
            Assert.Equal(WriteLockoutReason.FailedOpenCleanup, ProcessWriteLockout.Reason);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => transport2.OpenAsync(candidate2, TestContext.Current.CancellationToken));
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public async Task ConcurrentDisposeDuringOperation_RegistrationIsAtomic()
    {
        string path = "path-atomic-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockFeature = true };
        stream.EnqueueFeature(Buffer65(0x22, 9));
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device),
            new HidSharpTransportOptions { FeatureTimeoutMs = 5000, TelemetryReadTimeoutMs = 50 });
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        var inFlight = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        Assert.True(stream.FeatureEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        var disposeTask = Task.Run(channel.Dispose, TestContext.Current.CancellationToken);
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        // Logical close has begun: new operations are rejected immediately, not queued behind the hung one.
        var rejected = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await rejected.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));

        stream.ReleaseFeature();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<Exception>(async () => await inFlight);
    }

    private static async Task ChannelPhysical(IFFBeastChannel channel)
        => await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

    [Fact]
    public async Task BlockingDisconnectedHandler_DoesNotPreventWatchdogErrorReturn()
    {
        string path = "path-blockdisc-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockFeature = true };
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device),
            new HidSharpTransportOptions { FeatureTimeoutMs = 300, TelemetryReadTimeoutMs = 50 });
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        using var handlerEntered = new ManualResetEventSlim(false);
        using var releaseHandler = new ManualResetEventSlim(false);
        channel.Disconnected += (_, _) =>
        {
            handlerEntered.Set();
            releaseHandler.Wait(TestContext.Current.CancellationToken);
        };

        var call = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        Assert.True(stream.FeatureEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<TimeoutException>(
            async () => await call.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        sw.Stop();

        Assert.Contains("watchdog", ex.Message);
        Assert.True(handlerEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken), "disconnect handler should be running (blocked) by now");
        Assert.False(releaseHandler.IsSet);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
        Assert.True(channel.IsPoisoned);

        releaseHandler.Set();
        stream.ReleaseFeature();
        channel.Dispose();
        await ChannelPhysical(channel);
    }

    [Fact]
    public async Task BlockingInputHandler_DoesNotPreventPhysicalRelease_OrReopen()
    {
        string path = "path-blockinput-" + Guid.NewGuid().ToString("N");
        var firstStream = new FakeStreamHandle();
        var created = new List<FakeStreamHandle>();
        var device = new FakeDeviceHandle(VendorSnapshot(path), firstStream)
        {
            StreamFactory = () =>
            {
                var s = created.Count == 0 ? firstStream : new FakeStreamHandle();
                created.Add(s);
                return s;
            },
        };
        var enumerator = new FakeEnumerator(device);
        var transport = new HidSharpTransport(enumerator);
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        using var handlerEntered = new ManualResetEventSlim(false);
        using var releaseHandler = new ManualResetEventSlim(false);
        Guid staleGeneration = channel.SessionGeneration;
        channel.InputReceived += (_, _) =>
        {
            handlerEntered.Set();
            releaseHandler.Wait(TestContext.Current.CancellationToken);
        };

        firstStream.EnqueueInput(Buffer65(0xA3, 1));
        Assert.True(handlerEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        channel.Dispose();
        // Physical release completes even though the external handler is still blocked.
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.False(releaseHandler.IsSet);

        var transport2 = new HidSharpTransport(enumerator);
        var channel2 = await transport2.OpenAsync(transport2.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
        Assert.NotEqual(staleGeneration, channel2.SessionGeneration);
        channel2.Dispose();
        await ChannelPhysical(channel2);

        releaseHandler.Set();
    }

    [Fact]
    public async Task OrdinaryDisconnect_AutoReleasesPhysicalResources()
    {
        string path = "path-ordinary-disc-" + Guid.NewGuid().ToString("N");
        var firstStream = new FakeStreamHandle();
        var created = new List<FakeStreamHandle>();
        var device = new FakeDeviceHandle(VendorSnapshot(path), firstStream)
        {
            StreamFactory = () =>
            {
                var s = created.Count == 0 ? firstStream : new FakeStreamHandle();
                created.Add(s);
                return s;
            },
        };
        var enumerator = new FakeEnumerator(device);
        var transport = new HidSharpTransport(enumerator);
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int disconnected = 0;
        channel.Disconnected += (_, _) => disconnected++;
        firstStream.ThrowOnRead = true;
        await Eventually(() => disconnected == 1, "disconnect delivered");
        Assert.False(channel.IsConnected);

        // No explicit Dispose call: ordinary disconnect initiates physical release itself.
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(firstStream.Disposed);

        var transport2 = new HidSharpTransport(enumerator);
        var channel2 = await transport2.OpenAsync(transport2.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
        channel2.Dispose();
        await ChannelPhysical(channel2);
    }

    [Fact]
    public async Task FeaturePhysicalTimeoutException_DisconnectsWithoutPoisoning()
    {
        string path = "path-phystimeout-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { FeatureException = new TimeoutException("physical timeout") };
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        var ex = await Assert.ThrowsAsync<TimeoutException>(
            async () => await Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken));
        Assert.Equal("physical timeout", ex.Message);
        Assert.False(channel.IsPoisoned);
        Assert.False(channel.IsConnected);
        channel.Dispose();
        await ChannelPhysical(channel);
    }

    [Fact]
    public async Task InstantDisconnectOnOpen_ClaimReleasedBeforePhysicalCompletionSignal()
    {
        string path = "path-instant-" + Guid.NewGuid().ToString("N");
        var firstStream = new FakeStreamHandle { ThrowOnRead = true };
        var created = new List<FakeStreamHandle>();
        var device = new FakeDeviceHandle(VendorSnapshot(path), firstStream)
        {
            StreamFactory = () =>
            {
                var s = created.Count == 0 ? firstStream : new FakeStreamHandle();
                created.Add(s);
                return s;
            },
        };
        var enumerator = new FakeEnumerator(device);
        var transport = new HidSharpTransport(enumerator);
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int disconnected = 0;
        channel.Disconnected += (_, _) => disconnected++;
        // State-based assertion: an instant disconnect may be raised before any
        // post-open subscription, so completion/connection state is the guarantee.
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.False(channel.IsConnected);

        // Ordinary disconnect initiated physical release itself; awaiting completion
        // must guarantee the claim is already released (no timing luck involved).
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        var channel2 = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
        Assert.NotEqual(channel.SessionGeneration, channel2.SessionGeneration);
        channel2.Dispose();
        await ChannelPhysical(channel2);
    }

    [Fact]
    public async Task TerminalDisconnect_PreservedWhenPhysicalCompletesWhileInputHandlerBlocked()
    {
        string path = "path-terminal-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        using var inputEntered = new ManualResetEventSlim(false);
        using var releaseInput = new ManualResetEventSlim(false);
        channel.InputReceived += (_, _) =>
        {
            inputEntered.Set();
            releaseInput.Wait(TestContext.Current.CancellationToken);
        };
        int disconnected = 0;
        channel.Disconnected += (_, _) => disconnected++;

        stream.EnqueueInput(Buffer65(0xA3, 1));
        Assert.True(inputEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        stream.RaiseClosed();
        channel.Dispose();

        // Physical completion happens while the disconnect notification is still queued
        // behind the blocked input handler - it must not be lost to dispatcher shutdown.
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(0, disconnected);

        releaseInput.Set();
        await Eventually(() => disconnected == 1, "terminal disconnect delivered after blocked handler");
    }

    [Fact]
    public async Task DisconnectDuringFeature_ClaimWaitsForFeature_ThenReopenImmediate()
    {
        string path = "path-discfeature-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockFeature = true, IgnoreDisposeForFeature = true };
        stream.EnqueueFeature(Buffer65(0x22, 5));
        var created = new List<FakeStreamHandle>();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream)
        {
            StreamFactory = () =>
            {
                var s = created.Count == 0 ? stream : new FakeStreamHandle();
                created.Add(s);
                return s;
            },
        };
        var enumerator = new FakeEnumerator(device);
        var transport = new HidSharpTransport(enumerator,
            new HidSharpTransportOptions { FeatureTimeoutMs = 5000, TelemetryReadTimeoutMs = 50 });
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        var call = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        Assert.True(stream.FeatureEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        stream.RaiseClosed();
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.False(channel.PhysicalCloseCompletion.IsCompleted,
            "claim must be retained while the in-flight feature operation is unfinished");

        stream.ReleaseFeature();
        await Assert.ThrowsAnyAsync<Exception>(async () => await call);
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        var channel2 = await new HidSharpTransport(enumerator).OpenAsync(
            new HidSharpTransport(enumerator).EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
        channel2.Dispose();
        await ChannelPhysical(channel2);
    }

    [Fact]
    public async Task ReaderWaitingOnGate_DoesNotStartReadAfterLogicalClose()
    {
        string path = "path-gaterace-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockFeature = true };
        stream.EnqueueFeature(Buffer65(0x22, 9));
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device),
            new HidSharpTransportOptions { FeatureTimeoutMs = 5000, TelemetryReadTimeoutMs = 50 });
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        var call = Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken);
        Assert.True(stream.FeatureEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        int readsAtClose = stream.ReadCount;

        channel.Dispose();
        stream.ReleaseFeature();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<Exception>(async () => await call);

        Assert.Equal(readsAtClose, stream.ReadCount);
    }

    [Fact]
    public async Task ClosedBeforeStartReader_ReaderNeverStarts_AndPhysicalCompletes()
    {
        string path = "path-prestart-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var candidate = new HidDeviceCandidate(0x045B, 0x59D7, path, 0xFF72, 0xA1, 65, 65, 65, "FFBeast Wheel");
        var channel = new HidSharpChannel(stream, candidate);

        stream.RaiseClosed();
        channel.StartReader();

        Assert.False(channel.IsConnected);
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(0, stream.ReadCount);
        channel.Dispose();
    }

    [Fact]
    public async Task ImmediateDisconnect_RepeatedOpenCycles_AlwaysReleaseClaim()
    {
        for (int i = 0; i < 20; i++)
        {
            string path = "path-imm-" + i + "-" + Guid.NewGuid().ToString("N");
            var firstStream = new FakeStreamHandle { ThrowOnRead = true };
            int createdCount = 0;
            var device = new FakeDeviceHandle(VendorSnapshot(path), firstStream)
            {
                StreamFactory = () => Interlocked.Increment(ref createdCount) == 1 ? firstStream : new FakeStreamHandle(),
            };
            var enumerator = new FakeEnumerator(device);
            var transport = new HidSharpTransport(enumerator);
            var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

            await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.False(channel.IsConnected);

            var channel2 = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
            channel2.Dispose();
            await channel2.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ConcurrentDisconnectAndDispose_CompletesWithoutHang()
    {
        for (int i = 0; i < 20; i++)
        {
            string path = "path-conc-" + i + "-" + Guid.NewGuid().ToString("N");
            var stream = new FakeStreamHandle();
            var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
            var transport = new HidSharpTransport(new FakeEnumerator(device));
            var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

            int disconnected = 0;
            channel.Disconnected += (_, _) => Interlocked.Increment(ref disconnected);

            using var start = new ManualResetEventSlim(false);
            var raise = Task.Run(() => { start.Wait(TestContext.Current.CancellationToken); stream.RaiseClosed(); }, TestContext.Current.CancellationToken);
            var dispose = Task.Run(() => { start.Wait(TestContext.Current.CancellationToken); channel.Dispose(); }, TestContext.Current.CancellationToken);
            start.Set();
            await Task.WhenAll(raise, dispose).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

            await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            channel.Dispose();
        }
    }

    [Fact]
    public async Task DisconnectFirst_ThenDispose_TerminalNotificationExactlyOnce()
    {
        // Deterministic version of the race: the disconnect is delivered and observed
        // BEFORE Dispose runs, so "exactly once" is a real assertion, not 0-or-1.
        for (int i = 0; i < 20; i++)
        {
            string path = "path-once-" + i + "-" + Guid.NewGuid().ToString("N");
            var stream = new FakeStreamHandle();
            var transport = new HidSharpTransport(new FakeEnumerator(new FakeDeviceHandle(VendorSnapshot(path), stream)));
            var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

            int disconnected = 0;
            channel.Disconnected += (_, _) => Interlocked.Increment(ref disconnected);

            stream.RaiseClosed();
            await Eventually(() => Volatile.Read(ref disconnected) == 1, "disconnect delivered before dispose");

            channel.Dispose();
            await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Equal(1, Volatile.Read(ref disconnected));
        }
    }

    private static async Task DispatcherDone(HidSharpChannel channel)
        => await channel.DispatcherCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

    [Fact]
    public async Task DispatcherCompletes_AfterOrdinaryDisconnect()
    {
        string path = "path-disp1-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var transport = new HidSharpTransport(new FakeEnumerator(new FakeDeviceHandle(VendorSnapshot(path), stream)));
        var channel = (HidSharpChannel)await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int disconnected = 0;
        channel.Disconnected += (_, _) => disconnected++;
        stream.RaiseClosed();

        await Eventually(() => disconnected == 1, "disconnect delivered");
        await DispatcherDone(channel);
        Assert.Equal(1, disconnected);
        channel.Dispose();
    }

    [Fact]
    public async Task DispatcherCompletes_AfterWatchdogAndNotification()
    {
        string path = "path-disp2-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockFeature = true };
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device),
            new HidSharpTransportOptions { FeatureTimeoutMs = 300, TelemetryReadTimeoutMs = 50 });
        var channel = (HidSharpChannel)await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int disconnected = 0;
        channel.Disconnected += (_, _) => disconnected++;
        Assert.Throws<TimeoutException>(() => channel.GetFeatureReport(0x22));
        Assert.True(channel.IsPoisoned);

        await Eventually(() => disconnected == 1, "watchdog disconnect delivered");
        await DispatcherDone(channel);
        stream.ReleaseFeature();
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DispatcherCompletes_AfterDispose()
    {
        string path = "path-disp3-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = (HidSharpChannel)await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await DispatcherDone(channel);
    }

    [Fact]
    public async Task DispatcherCompletes_AfterBlockedHandlerReleased()
    {
        string path = "path-disp4-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = (HidSharpChannel)await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        channel.InputReceived += (_, _) =>
        {
            entered.Set();
            release.Wait(TestContext.Current.CancellationToken);
        };

        stream.EnqueueInput(Buffer65(0xA3, 1));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.False(channel.DispatcherCompletion.IsCompleted);

        release.Set();
        await DispatcherDone(channel);
    }

    [Fact]
    public async Task TerminalExactlyOnce_WhenDisconnectGuaranteedFirst()
    {
        string path = "path-disp5-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = (HidSharpChannel)await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int disconnected = 0;
        channel.Disconnected += (_, _) => Interlocked.Increment(ref disconnected);

        stream.RaiseClosed();
        stream.RaiseClosed();
        await Eventually(() => Volatile.Read(ref disconnected) == 1, "exactly one terminal notification");
        await DispatcherDone(channel);
        Assert.Equal(1, Volatile.Read(ref disconnected));
        channel.Dispose();
    }

    [Fact]
    public async Task RepeatedCycles_NoLeftoverDispatcherThreads()
    {
        var completions = new List<Task>();
        for (int i = 0; i < 20; i++)
        {
            string path = "path-cycle-" + i + "-" + Guid.NewGuid().ToString("N");
            var stream = new FakeStreamHandle();
            var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
            var transport = new HidSharpTransport(new FakeEnumerator(device));
            var channel = (HidSharpChannel)await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
            completions.Add(channel.DispatcherCompletion);

            if (i % 2 == 0)
            {
                stream.RaiseClosed();
                await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            }
            else
            {
                channel.Dispose();
                await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            }
            channel.Dispose();
        }

        await Task.WhenAll(completions).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.All(completions, t => Assert.True(t.IsCompletedSuccessfully));
    }

    // ---------------------------------------------------------------------
    // E3.7 regression tests (audit H-1, H-2, M-1, M-2, M-3, M-4, M-5,
    // wrong report id/length, options validation, generation).
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ReadTimeoutException_IsTreatedAsNoData_NotDisconnect()
    {
        string path = "path-readtimeout-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { ReadException = new TimeoutException("HidStream read timeout") };
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device),
            new HidSharpTransportOptions { TelemetryReadTimeoutMs = 50 });
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int received = 0;
        int disconnected = 0;
        channel.InputReceived += (_, _) => received++;
        channel.Disconnected += (_, _) => disconnected++;

        await Task.Delay(250, TestContext.Current.CancellationToken);
        Assert.True(channel.IsConnected, "a read timeout must not be reported as disconnect");
        Assert.Equal(0, disconnected);
        Assert.True(stream.ReadCount > 1, "reader must keep retrying after timeouts");

        // Still functional: clearing the timeout lets telemetry through on the same channel.
        stream.ReadException = null;
        stream.EnqueueInput(Buffer65(0xA3, 6));
        await Eventually(() => received == 1, "telemetry after read timeout");
        Assert.True(channel.IsConnected);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReadObjectDisposedDuringVoluntaryDispose_DoesNotRaiseDisconnected()
    {
        string path = "path-dispose-read-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { BlockReadUntilDisposed = true, ReadThrowsAfterDispose = true };
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int disconnected = 0;
        channel.Disconnected += (_, _) => Interlocked.Increment(ref disconnected);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        // The reader saw ObjectDisposedException caused by our own Dispose: no fault.
        Assert.True(stream.Disposed);
        Assert.Equal(0, Volatile.Read(ref disconnected));
        Assert.False(channel.IsPoisoned);
    }

    [Fact]
    public async Task PendingTelemetryAtLogicalClose_IsNotDelivered_ButChannelClosesCleanly()
    {
        string path = "path-queued-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        int received = 0;
        int disconnected = 0;
        using var firstEntered = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        channel.InputReceived += (_, _) =>
        {
            if (Interlocked.Increment(ref received) == 1)
            {
                firstEntered.Set();
                releaseFirst.Wait(TestContext.Current.CancellationToken);
            }
        };
        channel.Disconnected += (_, _) => Interlocked.Increment(ref disconnected);

        stream.EnqueueInput(Buffer65(0xA3, 1));
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        // This report is queued behind the blocked handler and must be dropped at close.
        stream.EnqueueInput(Buffer65(0xA3, 2));
        await Task.Delay(150, TestContext.Current.CancellationToken);

        channel.Dispose();
        releaseFirst.Set();

        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await Task.Delay(150, TestContext.Current.CancellationToken);

        Assert.Equal(1, Volatile.Read(ref received));
        Assert.Equal(0, Volatile.Read(ref disconnected));
    }

    [Fact]
    public async Task DeviceRemovedFromList_RaisesDisconnected_WithoutAutoReconnect()
    {
        string path = "path-hotplug-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var enumerator = new FakeEnumerator(device);
        var transport = new HidSharpTransport(enumerator);
        var candidate = transport.EnumerateCandidates().Single();
        var channel = await transport.OpenAsync(candidate, TestContext.Current.CancellationToken);

        int disconnected = 0;
        channel.Disconnected += (_, _) => Interlocked.Increment(ref disconnected);

        enumerator.RemoveDevice(path);
        enumerator.RaiseChanged();

        await Eventually(() => Volatile.Read(ref disconnected) == 1, "device removal raises terminal disconnect");
        Assert.False(channel.IsConnected);
        Assert.Equal(1, device.OpenCount); // no automatic reconnect

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(stream.Disposed);
        Assert.Equal(0, enumerator.ChangedSubscriberCount);

        // Device is still absent: no fallback, open is refused.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.OpenAsync(candidate, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeviceListSubscription_IsReleasedAfterPhysicalClose()
    {
        string path = "path-sub-release-" + Guid.NewGuid().ToString("N");
        var enumerator = new FakeEnumerator(new FakeDeviceHandle(VendorSnapshot(path), new FakeStreamHandle()));
        var transport = new HidSharpTransport(enumerator);
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
        Assert.Equal(1, enumerator.ChangedSubscriberCount);

        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(0, enumerator.ChangedSubscriberCount);

        // A late hotplug notification into a released channel must be harmless.
        enumerator.RaiseChanged();
    }

    [Fact]
    public async Task DeviceListSubscription_IsReleasedAfterDisconnect()
    {
        string path = "path-sub-disc-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var enumerator = new FakeEnumerator(new FakeDeviceHandle(VendorSnapshot(path), stream));
        var transport = new HidSharpTransport(enumerator);
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
        Assert.Equal(1, enumerator.ChangedSubscriberCount);

        stream.RaiseClosed();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(0, enumerator.ChangedSubscriberCount);
    }

    [Fact]
    public async Task DeviceRemovedBetweenEnumerationAndSubscription_IsCaughtByPostSubscribeCheck()
    {
        // Deterministic model of the race: the device vanishes inside OpenStream(), i.e.
        // after the initial enumeration and before the DeviceList.Changed watcher exists.
        // The real HidSharp Changed event fires before the subscription and is lost, so
        // only the post-subscribe presence re-check can detect the removal.
        string path = "path-race-remove-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var enumerator = new FakeEnumerator();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream)
        {
            StreamFactory = () =>
            {
                enumerator.RemoveDevice(path); // no RaiseChanged: that is the lost event
                return stream;
            },
        };
        enumerator.AddDevice(device);
        var transport = new HidSharpTransport(enumerator);
        var candidate = transport.EnumerateCandidates().Single();

        var channel = await transport.OpenAsync(candidate, TestContext.Current.CancellationToken);

        // The channel must be classified as a normal disconnect, not stay "connected".
        Assert.False(channel.IsConnected);
        Assert.False(channel.IsPoisoned);
        Assert.Equal(0, enumerator.ChangedSubscriberCount);
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(stream.Disposed);

        // No automatic reconnect and no fallback: the device is still absent.
        Assert.Equal(1, device.OpenCount);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.OpenAsync(candidate, TestContext.Current.CancellationToken));
        channel.Dispose();
    }

    [Fact]
    public async Task Open_CancelledAfterStreamOpened_DisposesChannelAndReleasesClaim()
    {
        string path = "path-cancel-open-" + Guid.NewGuid().ToString("N");
        var stream1 = new FakeStreamHandle();
        var enumerator = new FakeEnumerator();
        int opened = 0;
        var cts = new CancellationTokenSource();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream1)
        {
            StreamFactory = () =>
            {
                int n = Interlocked.Increment(ref opened);
                if (n == 1)
                    cts.Cancel();
                return n == 1 ? stream1 : new FakeStreamHandle();
            },
        };
        enumerator.AddDevice(device);
        var transport = new HidSharpTransport(enumerator);
        var candidate = transport.EnumerateCandidates().Single();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => transport.OpenAsync(candidate, cts.Token));

        Assert.Equal(1, device.OpenCount);
        Assert.True(stream1.Disposed, "cancelled open must dispose the stream it created");
        Assert.Equal(0, enumerator.ChangedSubscriberCount);

        // Claim must be released: reopen with an un-cancelled token succeeds.
        var reopened = await transport.OpenAsync(candidate, CancellationToken.None);
        Assert.Equal(2, device.OpenCount);
        reopened.Dispose();
        await reopened.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Open_CancelledAfterStreamOpened_DisposeHangs_LatchesLockoutAndReturnsCancellation()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            string path = "path-cancel-hang-" + Guid.NewGuid().ToString("N");
            var stream = new FakeStreamHandle { BlockDispose = true };
            var enumerator = new FakeEnumerator();
            var cts = new CancellationTokenSource();
            var device = new FakeDeviceHandle(VendorSnapshot(path), stream)
            {
                StreamFactory = () =>
                {
                    cts.Cancel();
                    return stream;
                },
            };
            enumerator.AddDevice(device);
            var transport = new HidSharpTransport(enumerator, new HidSharpTransportOptions
            {
                FeatureTimeoutMs = 2000,
                TelemetryReadTimeoutMs = 50,
                PhysicalReleaseTimeoutMs = 150,
            });
            var candidate = transport.EnumerateCandidates().Single();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.OpenAsync(candidate, cts.Token));

            Assert.True(stream.DisposeEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            Assert.True(ProcessWriteLockout.IsLatched);
            Assert.Equal(WriteLockoutReason.PhysicalReleaseUnconfirmed, ProcessWriteLockout.Reason);
            Assert.Equal(0, enumerator.ChangedSubscriberCount);
            // Claim retained while release is unconfirmed.
            await Assert.ThrowsAsync<InvalidOperationException>(() => transport.OpenAsync(candidate, CancellationToken.None));
            stream.ReleaseDispose();
            await Eventually(() => stream.Disposed, "late release completes");
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public async Task Open_CleanupDisposeHangs_LatchesFailedOpenCleanup_DoesNotHang()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            string path = "path-cleanup-hang-" + Guid.NewGuid().ToString("N");
            var stream = new FakeStreamHandle { ThrowOnSetReadTimeout = true, BlockDispose = true };
            var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
            var transport = new HidSharpTransport(new FakeEnumerator(device), new HidSharpTransportOptions
            {
                FeatureTimeoutMs = 2000,
                TelemetryReadTimeoutMs = 50,
                PhysicalReleaseTimeoutMs = 150,
            });
            var candidate = transport.EnumerateCandidates().Single();

            await Assert.ThrowsAsync<InvalidOperationException>(() => transport.OpenAsync(candidate, CancellationToken.None));

            Assert.True(stream.DisposeEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            Assert.True(ProcessWriteLockout.IsLatched);
            Assert.Equal(WriteLockoutReason.FailedOpenCleanup, ProcessWriteLockout.Reason);
            // Claim retained: no successful reopen while physical state is unknown.
            await Assert.ThrowsAsync<InvalidOperationException>(() => transport.OpenAsync(candidate, CancellationToken.None));
            stream.ReleaseDispose();
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public async Task WaitForPhysicalClose_HungDispose_TimeoutLatchesUnconfirmed()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            string path = "path-wait-hang-" + Guid.NewGuid().ToString("N");
            var stream = new FakeStreamHandle { BlockDispose = true };
            var transport = new HidSharpTransport(new FakeEnumerator(new FakeDeviceHandle(VendorSnapshot(path), stream)));
            var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
            channel.Dispose();
            Assert.True(stream.DisposeEntered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

            Assert.False(await channel.WaitForPhysicalCloseAsync(TimeSpan.FromMilliseconds(150), TestContext.Current.CancellationToken));
            Assert.True(ProcessWriteLockout.IsLatched);
            Assert.Equal(WriteLockoutReason.PhysicalReleaseUnconfirmed, ProcessWriteLockout.Reason);
            Assert.False(channel.PhysicalReleaseFailed);

            stream.ReleaseDispose();
            await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.True(ProcessWriteLockout.IsLatched);
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public async Task GetFeature_WrongReportIdInResponse_ThrowsInvalidDataAndDisconnects()
    {
        string path = "path-wrongid-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
        int disconnected = 0;
        channel.Disconnected += (_, _) => Interlocked.Increment(ref disconnected);

        stream.EnqueueFeature(Buffer65(0x21, 1)); // requested 0x22
        await Assert.ThrowsAsync<InvalidDataException>(
            () => Task.Run(() => channel.GetFeatureReport(0x22), TestContext.Current.CancellationToken));

        Assert.False(channel.IsConnected);
        await Eventually(() => Volatile.Read(ref disconnected) == 1, "protocol fault raises one disconnect");
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Telemetry_WrongReportLength_DisconnectsWithoutDecoding()
    {
        string path = "path-short-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
        int received = 0;
        int disconnected = 0;
        channel.InputReceived += (_, _) => Interlocked.Increment(ref received);
        channel.Disconnected += (_, _) => Interlocked.Increment(ref disconnected);

        stream.EnqueueInput(new byte[10]);

        await Eventually(() => Volatile.Read(ref disconnected) == 1, "short report disconnects");
        Assert.Equal(0, Volatile.Read(ref received));
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Telemetry_EventCarriesSessionGeneration()
    {
        string path = "path-generation-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle();
        var device = new FakeDeviceHandle(VendorSnapshot(path), stream);
        var transport = new HidSharpTransport(new FakeEnumerator(device));
        var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
        Guid? generation = null;
        channel.InputReceived += (_, e) => generation = e.Generation;

        stream.EnqueueInput(Buffer65(0xA3, 1));
        await Eventually(() => generation is not null, "telemetry delivered");
        Assert.Equal(channel.SessionGeneration, generation);
        channel.Dispose();
        await channel.PhysicalCloseCompletion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Options_NonPositiveValues_AreRejected()
    {
        var enumerator = new FakeEnumerator();
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new HidSharpTransport(enumerator, new HidSharpTransportOptions { FeatureTimeoutMs = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new HidSharpTransport(enumerator, new HidSharpTransportOptions { TelemetryReadTimeoutMs = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new HidSharpTransport(enumerator, new HidSharpTransportOptions { TelemetryReadTimeoutMs = -5 }));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new HidSharpTransport(enumerator, new HidSharpTransportOptions { TelemetryReadTimeoutMs = Timeout.Infinite }));
    }

    [Fact]
    public async Task WaitForPhysicalClose_ReturnsTrueOnCompletion_AndFalseOnTimeout()
    {
        ProcessWriteLockout.ResetForTests();
        try
        {
            string path = "path-bounded-" + Guid.NewGuid().ToString("N");
            var stream = new FakeStreamHandle();
            var transport = new HidSharpTransport(new FakeEnumerator(new FakeDeviceHandle(VendorSnapshot(path), stream)));
            var channel = await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
            channel.Dispose();
            Assert.True(await channel.WaitForPhysicalCloseAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            Assert.False(ProcessWriteLockout.IsLatched);

            string path2 = "path-bounded-fail-" + Guid.NewGuid().ToString("N");
            var throwingStream = new FakeStreamHandle { DisposeThrows = true };
            var transport2 = new HidSharpTransport(new FakeEnumerator(new FakeDeviceHandle(VendorSnapshot(path2), throwingStream)));
            var failing = await transport2.OpenAsync(transport2.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);
            failing.Dispose();

            Assert.False(await failing.WaitForPhysicalCloseAsync(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken));
            Assert.True(failing.PhysicalReleaseFailed);
            Assert.True(ProcessWriteLockout.IsLatched);
            Assert.Equal(WriteLockoutReason.PhysicalReleaseFailed, ProcessWriteLockout.Reason);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => failing.WaitForPhysicalCloseAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
        }
        finally
        {
            ProcessWriteLockout.ResetForTests();
        }
    }

    [Fact]
    public async Task DisposeThrows_DispatcherStillCompletes()
    {
        string path = "path-dispose-throws-disp-" + Guid.NewGuid().ToString("N");
        var stream = new FakeStreamHandle { DisposeThrows = true };
        var transport = new HidSharpTransport(new FakeEnumerator(new FakeDeviceHandle(VendorSnapshot(path), stream)));
        var channel = (HidSharpChannel)await transport.OpenAsync(transport.EnumerateCandidates().Single(), TestContext.Current.CancellationToken);

        channel.Dispose();
        await Eventually(() => channel.PhysicalReleaseFailed, "physical release failure observed");
        await DispatcherDone(channel);
        Assert.False(channel.PhysicalCloseCompletion.IsCompleted);
        stream.DisposeThrows = false; // allow test cleanup to release nothing further
    }
}
