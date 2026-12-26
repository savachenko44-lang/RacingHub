using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RacingHub.App.Settings;

/// <summary>
/// Test seam for game EXE icon loading. Production uses
/// <see cref="GameIconService"/>; tests may replace it with a deterministic
/// implementation that never calls the shell.
/// </summary>
public interface IGameIconProvider : IDisposable
{
    /// <summary>Requests the icon for an executable path. The callback is
    /// invoked through the UI marshaller supplied by the owner, with null
    /// when the file is missing, not a local path, or has no usable icon.</summary>
    void RequestIcon(string executablePath, Action<ImageSource?> completed);

    /// <summary>Synchronous cache lookup used when rebuilding game rows so a
    /// known icon can be shown immediately without a background request or a
    /// placeholder flicker. Providers without a cache return false.</summary>
    bool TryGetCachedIcon(string executablePath, out ImageSource? icon)
    {
        icon = null;
        return false;
    }
}

/// <summary>
/// E6 background game-icon loader. Reads the icon resource directly from a
/// local EXE (ExtractIconEx; no type association, no process launch, no
/// network access), caches bounded results by path + file identity, and
/// limits concurrency and pending requests. All file metadata and extraction
/// work runs on worker threads; results are published through the UI invoker.
/// </summary>
internal sealed class GameIconService : IGameIconProvider
{
    internal const int MaxCacheEntries = 128;
    internal const int MaxPendingRequests = 128;
    internal const int MaxConcurrentExtractions = 2;

    private sealed record PendingRequest(string Path, Action<ImageSource?> Completed);

    private sealed record CacheEntry(
        long WriteTimeUtcTicks,
        long Length,
        ImageSource? Icon);

    private readonly object _gate = new();
    private readonly Dictionary<string, PendingRequest> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _pendingOrder = new();
    private readonly Dictionary<string, PendingRequest> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _lru = [];
    private readonly Dictionary<string, LinkedListNode<string>> _lruNodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Action<Action> _uiInvoker;
    private readonly Func<string, ImageSource?> _extractor;
    private readonly int _maxCacheEntries;
    private readonly int _maxPendingRequests;
    private readonly int _maxConcurrentExtractions;
    private Task[]? _workers;
    private bool _disposed;

    public GameIconService(
        Action<Action> uiInvoker,
        Func<string, ImageSource?>? extractor = null,
        int maxCacheEntries = MaxCacheEntries,
        int maxPendingRequests = MaxPendingRequests,
        int maxConcurrentExtractions = MaxConcurrentExtractions)
    {
        _uiInvoker = uiInvoker ?? throw new ArgumentNullException(nameof(uiInvoker));
        _extractor = extractor ?? ExtractExecutableIcon;
        _maxCacheEntries = Math.Max(1, maxCacheEntries);
        _maxPendingRequests = Math.Max(1, maxPendingRequests);
        _maxConcurrentExtractions = Math.Max(1, maxConcurrentExtractions);
    }

    public bool TryGetCachedIcon(string executablePath, out ImageSource? icon)
    {
        icon = null;
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return false;
        }

        // Cache miss must not touch the disk or DriveInfo on the UI thread.
        lock (_gate)
        {
            if (_disposed || !_cache.ContainsKey(executablePath))
            {
                return false;
            }
        }

        // Only previously validated local cached paths reach the identity check.
        long writeTicks;
        long length;
        try
        {
            var info = new FileInfo(executablePath);
            if (info.Exists)
            {
                writeTicks = info.LastWriteTimeUtc.Ticks;
                length = info.Length;
            }
            else
            {
                writeTicks = 0;
                length = 0;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (_cache.TryGetValue(executablePath, out CacheEntry? cached)
                && cached.WriteTimeUtcTicks == writeTicks
                && cached.Length == length)
            {
                PromoteCacheLocked(executablePath);
                icon = cached.Icon;
                return true;
            }
        }

        return false;
    }

    public void RequestIcon(string executablePath, Action<ImageSource?> completed)
    {
        ArgumentNullException.ThrowIfNull(completed);
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            Publish(completed, null);
            return;
        }

        PendingRequest? evicted = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // Coalesce repeated requests for the same path (list rebuilds,
            // visibility refreshes): only the latest completion is kept.
            if (_pending.ContainsKey(executablePath))
            {
                _pending[executablePath] = new PendingRequest(executablePath, completed);
                EnsureWorkersLocked();
                return;
            }

            if (_inFlight.ContainsKey(executablePath))
            {
                _inFlight[executablePath] = new PendingRequest(executablePath, completed);
                return;
            }

            if (_pending.Count >= _maxPendingRequests)
            {
                // Bounded pending queue: drop the oldest queued path and report
                // null to its caller so the UI never waits forever for it.
                while (_pendingOrder.Count > 0)
                {
                    string oldest = _pendingOrder.Dequeue();
                    if (_pending.Remove(oldest, out PendingRequest? removed))
                    {
                        evicted = removed;
                        break;
                    }
                }
            }

            _pending[executablePath] = new PendingRequest(executablePath, completed);
            _pendingOrder.Enqueue(executablePath);
            EnsureWorkersLocked();
            _signal.Release();
        }

        if (evicted is not null)
        {
            Publish(evicted.Completed, null);
        }
    }

    private void Publish(Action<ImageSource?> completed, ImageSource? icon)
    {
        bool callbackStarted = false;
        try
        {
            _uiInvoker(() =>
            {
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }
                }

                callbackStarted = true;
                completed(icon);
            });
        }
        catch (Exception ex) when (!callbackStarted
                                       && ex is InvalidOperationException
                                           or OperationCanceledException
                                           or ObjectDisposedException
                                           or TaskCanceledException)
        {
            // Dispatcher may be shutting down during application exit; callback
            // exceptions (synchronous test invoker) are not swallowed.
        }
    }

    private void EnsureWorkersLocked()
    {
        if (_workers is not null)
        {
            return;
        }

        CancellationToken token = _cts.Token;
        _workers = new Task[_maxConcurrentExtractions];
        for (int i = 0; i < _workers.Length; i++)
        {
            _workers[i] = Task.Run(() => WorkerLoopAsync(token));
        }
    }

    private async Task WorkerLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }

            PendingRequest? request = null;
            lock (_gate)
            {
                while (_pendingOrder.Count > 0)
                {
                    string path = _pendingOrder.Dequeue();
                    if (_pending.Remove(path, out PendingRequest? found))
                    {
                        request = found;
                        _inFlight[path] = found;
                        break;
                    }
                }
            }

            if (request is null)
            {
                continue;
            }

            ImageSource? icon;
            try
            {
                icon = LoadIcon(request.Path, token);
            }
            catch (OperationCanceledException)
            {
                lock (_gate)
                {
                    _inFlight.Remove(request.Path);
                }

                return;
            }
            catch
            {
                icon = null;
            }

            Action<ImageSource?> completed = request.Completed;
            bool publish;
            lock (_gate)
            {
                if (_inFlight.TryGetValue(request.Path, out PendingRequest? latest))
                {
                    completed = latest.Completed;
                    _inFlight.Remove(request.Path);
                }

                publish = !_disposed && !token.IsCancellationRequested;
            }

            if (!publish)
            {
                return;
            }

            Publish(completed, icon);
        }
    }

    private ImageSource? LoadIcon(string path, CancellationToken token)
    {
        if (!IsLocalExecutablePath(path))
        {
            return null;
        }

        long writeTicks;
        long length;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return CacheResult(path, 0, 0, null);
            }

            writeTicks = info.LastWriteTimeUtc.Ticks;
            length = info.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }

        if (token.IsCancellationRequested)
        {
            return null;
        }

        lock (_gate)
        {
            if (_cache.TryGetValue(path, out CacheEntry? cached)
                && cached.WriteTimeUtcTicks == writeTicks
                && cached.Length == length)
            {
                PromoteCacheLocked(path);
                return cached.Icon;
            }
        }

        ImageSource? extracted = null;
        try
        {
            extracted = _extractor(path);
        }
        catch
        {
            extracted = null;
        }

        if (token.IsCancellationRequested)
        {
            return null;
        }

        if (extracted is Freezable freezable && freezable.CanFreeze && !freezable.IsFrozen)
        {
            freezable.Freeze();
        }

        return CacheResult(path, writeTicks, length, extracted);
    }

    private ImageSource? CacheResult(string path, long writeTicks, long length, ImageSource? icon)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            _cache[path] = new CacheEntry(writeTicks, length, icon);
            PromoteCacheLocked(path);

            while (_cache.Count > _maxCacheEntries)
            {
                LinkedListNode<string>? oldest = _lru.First;
                if (oldest is null)
                {
                    break;
                }

                string oldestPath = oldest.Value;
                _lru.RemoveFirst();
                _lruNodes.Remove(oldestPath);
                _cache.Remove(oldestPath);
            }
        }

        return icon;
    }

    private void PromoteCacheLocked(string path)
    {
        if (_lruNodes.TryGetValue(path, out LinkedListNode<string>? node))
        {
            _lru.Remove(node);
        }
        else
        {
            node = new LinkedListNode<string>(path);
            _lruNodes[path] = node;
        }

        _lru.AddLast(node);
    }

    /// <summary>
    /// Only drive-rooted local executable paths are eligible. UNC paths and
    /// network drives are rejected before any file/shell access so icon loading
    /// can never perform a network read.
    /// </summary>
    internal static bool IsLocalExecutablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length < 4)
        {
            return false;
        }

        if (!char.IsLetter(path[0]) || path[1] != ':' || path[2] != '\\')
        {
            return false;
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            string? root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root))
            {
                return false;
            }

            return new DriveInfo(root).DriveType != DriveType.Network;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Extracts the first icon resource directly from the EXE via shell32
    /// ExtractIconEx (not the file-type association) and converts it into a
    /// frozen WPF bitmap. Every HICON is destroyed in finally.
    /// </summary>
    private static ImageSource? ExtractExecutableIcon(string path)
    {
        IntPtr large = IntPtr.Zero;
        IntPtr small = IntPtr.Zero;
        try
        {
            uint count = ExtractIconEx(path, 0, out large, out small, 1);
            if (count == 0)
            {
                return null;
            }

            IntPtr handle = large != IntPtr.Zero ? large : small;
            if (handle == IntPtr.Zero)
            {
                return null;
            }

            BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
                handle,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            if (source.CanFreeze)
            {
                source.Freeze();
            }

            return source;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (large != IntPtr.Zero)
            {
                _ = DestroyIcon(large);
            }

            if (small != IntPtr.Zero)
            {
                _ = DestroyIcon(small);
            }
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(
        string lpszFile,
        int nIconIndex,
        out IntPtr phiconLarge,
        out IntPtr phiconSmall,
        uint nIcons);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public void Dispose()
    {
        Task[]? workers;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pending.Clear();
            _pendingOrder.Clear();
            _inFlight.Clear();
            _cache.Clear();
            _lru.Clear();
            _lruNodes.Clear();
            workers = _workers;
            _workers = null;
        }

        try
        {
            _cts.Cancel();
        }
        catch
        {
            // best effort
        }

        try
        {
            _signal.Dispose();
        }
        catch
        {
            // best effort
        }

        try
        {
            _cts.Dispose();
        }
        catch
        {
            // best effort
        }

        // Workers observe the cancellation token; do not block UI teardown on
        // an in-flight synchronous shell call.
        _ = workers;
    }
}
