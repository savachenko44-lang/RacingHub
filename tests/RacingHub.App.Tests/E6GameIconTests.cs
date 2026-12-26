using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RacingHub.App.Settings;

namespace RacingHub.App.Tests;

/// <summary>E6: background EXE icon extraction, fallback, bounded cache,
/// concurrency/pending limits and cache invalidation on file changes. All
/// dummy EXE files live in unique temp folders and are never launched.</summary>
public sealed class E6GameIconTests
{
    private static string TempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static ImageSource FakeImage()
    {
        byte[] pixels = new byte[4 * 4 * 4];
        BitmapSource image = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, pixels, 16);
        image.Freeze();
        return image;
    }

    private static ImageSource? Request(GameIconService service, string path, int timeoutMs = 5000)
    {
        var tcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.RequestIcon(path, icon => tcs.TrySetResult(icon));
        Assert.True(tcs.Task.Wait(timeoutMs), "icon request timed out: " + path);
        return tcs.Task.Result;
    }

    private static ImageSource? WaitCompleted(TaskCompletionSource<ImageSource?> source, int timeoutMs = 5000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!source.Task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(20);
        }

        Assert.True(source.Task.IsCompleted, "icon request timed out");
        return source.Task.Result;
    }

    [Fact]
    public void IconService_ExtractsOffThread_CachesByPathAndFileIdentity()
    {
        string dir = TempDir("RacingHub-E6-icon-cache");
        try
        {
            string file = Path.Combine(dir, "dummy-game.exe");
            File.WriteAllText(file, "not a real exe");
            int callerThread = Environment.CurrentManagedThreadId;
            int extractorThread = 0;
            int calls = 0;
            ImageSource image = FakeImage();
            using var service = new GameIconService(
                action => action(),
                _ =>
                {
                    Interlocked.Increment(ref calls);
                    Volatile.Write(ref extractorThread, Environment.CurrentManagedThreadId);
                    return image;
                });

            Assert.Same(image, Request(service, file));
            Assert.NotEqual(callerThread, Volatile.Read(ref extractorThread));
            Assert.Equal(1, calls);

            // Same path + same file identity: cached, no new extraction.
            Assert.Same(image, Request(service, file));
            Assert.Equal(1, calls);

            // Changed file identity (write time + length): re-extracted.
            File.WriteAllText(file, "changed content with different length");
            File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddSeconds(3));
            Assert.Same(image, Request(service, file));
            Assert.Equal(2, calls);

            // Missing file: fallback null, extractor not called.
            string missing = Path.Combine(dir, "missing.exe");
            Assert.Null(Request(service, missing));
            Assert.Equal(2, calls);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void IconService_RejectsNetworkPaths_WithoutExtractorOrFileAccess()
    {
        int calls = 0;
        using var service = new GameIconService(
            action => action(),
            _ =>
            {
                Interlocked.Increment(ref calls);
                return FakeImage();
            });

        Assert.False(GameIconService.IsLocalExecutablePath(@"\\server\share\game.exe"));
        Assert.False(GameIconService.IsLocalExecutablePath(@"Z:\game.txt"));
        Assert.True(GameIconService.IsLocalExecutablePath(@"C:\Games\game.exe"));
        Assert.Null(Request(service, @"\\server\share\game.exe"));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void IconService_IsBoundedByCacheSizeAndConcurrency_AndLimitsPendingQueue()
    {
        string dir = TempDir("RacingHub-E6-icon-limits");
        try
        {
            string[] files = Enumerable.Range(0, 5)
                .Select(i => Path.Combine(dir, $"dummy{i}.exe"))
                .ToArray();
            foreach (string file in files)
            {
                File.WriteAllText(file, "dummy");
            }

            // Bounded LRU cache: max 2 identities, third evicts the first.
            int cacheCalls = 0;
            ImageSource image = FakeImage();
            using (var cacheService = new GameIconService(
                       action => action(),
                       _ =>
                       {
                           Interlocked.Increment(ref cacheCalls);
                           return image;
                       },
                       maxCacheEntries: 2,
                       maxPendingRequests: 2,
                       maxConcurrentExtractions: 1))
            {
                Request(cacheService, files[0]);
                Request(cacheService, files[1]);
                Request(cacheService, files[2]);
                Assert.Equal(3, cacheCalls);
                Request(cacheService, files[2]); // still cached
                Assert.Equal(3, cacheCalls);
                Request(cacheService, files[0]); // evicted -> extracted again
                Assert.Equal(4, cacheCalls);
            }

            // Concurrency limited to 1 and pending queue bounded to 2:
            // one in-flight + two pending = at most 3 processed requests.
            using var gate = new ManualResetEventSlim(false);
            using var firstStarted = new ManualResetEventSlim(false);
            int active = 0;
            int maxActive = 0;
            int extractorCalls = 0;
            int callbacks = 0;
            var callbackResults = new ConcurrentBag<(string Path, ImageSource? Icon)>();
            using var limited = new GameIconService(
                action => action(),
                _ =>
                {
                    int now = Interlocked.Increment(ref active);
                    InterlockedExtensions.Max(ref maxActive, now);
                    if (Interlocked.Increment(ref extractorCalls) == 1)
                    {
                        firstStarted.Set();
                    }

                    gate.Wait(5000, CancellationToken.None);
                    Interlocked.Decrement(ref active);
                    return image;
                },
                maxCacheEntries: 8,
                maxPendingRequests: 2,
                maxConcurrentExtractions: 1);

            for (int i = 0; i < files.Length; i++)
            {
                string requestedPath = files[i];
                limited.RequestIcon(requestedPath, icon =>
                {
                    callbackResults.Add((requestedPath, icon));
                    Interlocked.Increment(ref callbacks);
                });
                if (i == 0)
                {
                    Assert.True(firstStarted.Wait(5000, CancellationToken.None), "first extraction did not start");
                }
            }

            Thread.Sleep(120);
            gate.Set();
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (Volatile.Read(ref callbacks) < 5 && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(20);
            }

            Thread.Sleep(120);
            Assert.Equal(1, maxActive);
            Assert.Equal(3, extractorCalls);
            Assert.Equal(5, callbacks);
            Assert.Equal(
                files.OrderBy(p => p, StringComparer.OrdinalIgnoreCase),
                callbackResults.Select(r => r.Path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
            foreach (IGrouping<string, (string Path, ImageSource? Icon)> group in callbackResults.GroupBy(r => r.Path))
            {
                if (group.Key.Equals(files[1], StringComparison.OrdinalIgnoreCase)
                    || group.Key.Equals(files[2], StringComparison.OrdinalIgnoreCase))
                {
                    Assert.Null(group.Single().Icon);
                }
                else
                {
                    Assert.Same(image, group.Single().Icon);
                }
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void IconService_DefaultLimits_AreExact()
    {
        Assert.Equal(128, GameIconService.MaxCacheEntries);
        Assert.Equal(128, GameIconService.MaxPendingRequests);
        Assert.Equal(2, GameIconService.MaxConcurrentExtractions);
    }

    [Fact]
    public void IconService_LruCache_PromotesHitAndEvictsLeastRecentlyUsed()
    {
        string dir = TempDir("RacingHub-E6-icon-lru");
        try
        {
            string[] files = Enumerable.Range(0, 3)
                .Select(i => Path.Combine(dir, $"lru{i}.exe"))
                .ToArray();
            foreach (string file in files)
            {
                File.WriteAllText(file, "dummy");
            }

            int calls = 0;
            ImageSource image = FakeImage();
            using var service = new GameIconService(
                action => action(),
                _ =>
                {
                    Interlocked.Increment(ref calls);
                    return image;
                },
                maxCacheEntries: 2,
                maxPendingRequests: 8,
                maxConcurrentExtractions: 1);

            Request(service, files[0]);
            Request(service, files[1]);
            Assert.Equal(2, calls);

            // Cache hit promotes files[0] to most-recently-used.
            Assert.Same(image, Request(service, files[0]));
            Assert.Equal(2, calls);

            // files[2] evicts files[1] (now the least recently used), not files[0].
            Request(service, files[2]);
            Assert.Equal(3, calls);
            Assert.Same(image, Request(service, files[0]));
            Assert.Equal(3, calls);
            Request(service, files[1]);
            Assert.Equal(4, calls);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void IconService_CoalescedRequest_DiscardsStaleCompletionResult()
    {
        string dir = TempDir("RacingHub-E6-icon-stale");
        try
        {
            string blocker = Path.Combine(dir, "blocker.exe");
            string target = Path.Combine(dir, "target.exe");
            File.WriteAllText(blocker, "dummy");
            File.WriteAllText(target, "dummy");

            using var gate = new ManualResetEventSlim(false);
            using var blockStarted = new ManualResetEventSlim(false);
            int targetExtractions = 0;
            ImageSource image = FakeImage();
            var stale = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fresh = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var service = new GameIconService(
                action => action(),
                path =>
                {
                    if (path.Equals(blocker, StringComparison.OrdinalIgnoreCase))
                    {
                        blockStarted.Set();
                        gate.Wait(5000, CancellationToken.None);
                    }
                    else if (path.Equals(target, StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Increment(ref targetExtractions);
                    }

                    return image;
                },
                maxCacheEntries: 8,
                maxPendingRequests: 4,
                maxConcurrentExtractions: 1);

            service.RequestIcon(blocker, _ => { });
            Assert.True(blockStarted.Wait(5000, CancellationToken.None), "blocker extraction did not start");

            service.RequestIcon(target, icon => stale.TrySetResult(icon));
            service.RequestIcon(target, icon => fresh.TrySetResult(icon));
            gate.Set();

            Assert.Same(image, WaitCompleted(fresh));
            Thread.Sleep(150);
            Assert.Equal(1, targetExtractions);
            Assert.False(stale.Task.IsCompleted, "stale completion must be discarded");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void IconService_ConcurrencyLimit_AllowsExactlyConfiguredWorkers()
    {
        string dir = TempDir("RacingHub-E6-icon-concurrency");
        try
        {
            string[] files = Enumerable.Range(0, 3)
                .Select(i => Path.Combine(dir, $"parallel{i}.exe"))
                .ToArray();
            foreach (string file in files)
            {
                File.WriteAllText(file, "dummy");
            }

            using var gate = new ManualResetEventSlim(false);
            using var twoStarted = new ManualResetEventSlim(false);
            int active = 0;
            int maxActive = 0;
            int calls = 0;
            int callbacks = 0;
            ImageSource image = FakeImage();
            using var service = new GameIconService(
                action => action(),
                _ =>
                {
                    int now = Interlocked.Increment(ref active);
                    InterlockedExtensions.Max(ref maxActive, now);
                    if (Interlocked.Increment(ref calls) == 2)
                    {
                        twoStarted.Set();
                    }

                    gate.Wait(5000, CancellationToken.None);
                    Interlocked.Decrement(ref active);
                    return image;
                },
                maxCacheEntries: 8,
                maxPendingRequests: 8,
                maxConcurrentExtractions: 2);

            for (int i = 0; i < files.Length; i++)
            {
                service.RequestIcon(files[i], _ => Interlocked.Increment(ref callbacks));
            }

            Assert.True(twoStarted.Wait(5000, CancellationToken.None), "two extractions did not run concurrently");
            Thread.Sleep(120);
            Assert.Equal(2, maxActive);
            gate.Set();

            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (Volatile.Read(ref callbacks) < 3 && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(20);
            }

            Assert.Equal(3, callbacks);
            Assert.Equal(2, maxActive);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void IconService_RealExtraction_ReadsLocalExeIcon_AndFallsBackForInvalidFile()
    {
        string dir = TempDir("RacingHub-E6-icon-real");
        try
        {
            string source = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "notepad.exe");
            Assert.True(File.Exists(source), "notepad.exe not found for dummy icon copy");
            string dummyExe = Path.Combine(dir, "dummy-game.exe");
            File.Copy(source, dummyExe);

            string malformed = Path.Combine(dir, "broken.exe");
            File.WriteAllText(malformed, "not a PE image");

            using var service = new GameIconService(action => action());
            ImageSource? icon = Request(service, dummyExe);
            Assert.NotNull(icon);
            var bitmap = Assert.IsAssignableFrom<BitmapSource>(icon);
            Assert.True(bitmap.IsFrozen);
            Assert.True(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0);

            Assert.Null(Request(service, malformed));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void IconService_EmptyPath_UsesUiInvoker_AndSyncCacheHitSkipsExtraction()
    {
        string dir = TempDir("RacingHub-E6-icon-sync");
        try
        {
            string file = Path.Combine(dir, "sync.exe");
            File.WriteAllText(file, "dummy");
            int uiInvokerCalls = 0;
            int extractorCalls = 0;
            ImageSource image = FakeImage();
            using var service = new GameIconService(
                action =>
                {
                    Interlocked.Increment(ref uiInvokerCalls);
                    action();
                },
                _ =>
                {
                    Interlocked.Increment(ref extractorCalls);
                    return image;
                });

            bool? emptyCallback = null;
            service.RequestIcon("   ", icon => emptyCallback = icon is null);
            Assert.Equal(1, uiInvokerCalls);
            Assert.True(emptyCallback);
            Assert.Equal(0, extractorCalls);
            Assert.False(service.TryGetCachedIcon(file, out _));

            Assert.Same(image, Request(service, file));
            Assert.Equal(1, extractorCalls);
            Assert.True(service.TryGetCachedIcon(file, out ImageSource? cached));
            Assert.Same(image, cached);

            Assert.Same(image, Request(service, file));
            Assert.Equal(1, extractorCalls);

            File.WriteAllText(file, "changed content with different length");
            File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddSeconds(3));
            Assert.False(service.TryGetCachedIcon(file, out _));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void IconService_RequestDuringInFlightExtraction_CoalescesAndKeepsLatestCallback()
    {
        string dir = TempDir("RacingHub-E6-icon-inflight");
        try
        {
            string file = Path.Combine(dir, "inflight.exe");
            File.WriteAllText(file, "dummy");
            using var gate = new ManualResetEventSlim(false);
            using var started = new ManualResetEventSlim(false);
            int extractions = 0;
            ImageSource image = FakeImage();
            var stale = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fresh = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var service = new GameIconService(
                action => action(),
                _ =>
                {
                    Interlocked.Increment(ref extractions);
                    started.Set();
                    gate.Wait(5000, CancellationToken.None);
                    return image;
                },
                maxCacheEntries: 8,
                maxPendingRequests: 8,
                maxConcurrentExtractions: 1);

            service.RequestIcon(file, icon => stale.TrySetResult(icon));
            Assert.True(started.Wait(5000, CancellationToken.None), "extraction did not start");
            service.RequestIcon(file, icon => fresh.TrySetResult(icon));
            gate.Set();

            Assert.Same(image, WaitCompleted(fresh));
            Thread.Sleep(100);
            Assert.Equal(1, extractions);
            Assert.False(stale.Task.IsCompleted, "replaced in-flight callback must be discarded");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void IconService_SynchronousInvoker_DoesNotSwallowCallbackException()
    {
        using var service = new GameIconService(action => action());
        Assert.Throws<InvalidOperationException>(() =>
            service.RequestIcon("   ", _ => throw new InvalidOperationException("callback failure")));
    }

    [Fact]
    public void IconService_DisposeDuringExtraction_DoesNotPublishCallback()
    {
        string dir = TempDir("RacingHub-E6-icon-dispose");
        try
        {
            string file = Path.Combine(dir, "dispose.exe");
            File.WriteAllText(file, "dummy");
            using var gate = new ManualResetEventSlim(false);
            using var started = new ManualResetEventSlim(false);
            var service = new GameIconService(
                action => action(),
                _ =>
                {
                    started.Set();
                    gate.Wait(5000, CancellationToken.None);
                    return FakeImage();
                });
            int callbacks = 0;
            service.RequestIcon(file, _ => Interlocked.Increment(ref callbacks));
            Assert.True(started.Wait(5000, CancellationToken.None), "extraction did not start");
            service.Dispose();
            gate.Set();
            Thread.Sleep(200);
            Assert.Equal(0, Volatile.Read(ref callbacks));
            service.RequestIcon(file, _ => Interlocked.Increment(ref callbacks));
            Thread.Sleep(50);
            Assert.Equal(0, Volatile.Read(ref callbacks));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private static class InterlockedExtensions
    {
        public static void Max(ref int target, int value)
        {
            int current;
            while (value > (current = Volatile.Read(ref target)))
            {
                if (Interlocked.CompareExchange(ref target, value, current) == current)
                {
                    return;
                }
            }
        }
    }
}
