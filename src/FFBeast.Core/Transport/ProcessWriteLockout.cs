namespace FFBeast.Core.Transport;

/// <summary>Why the process-wide write lockout latched.</summary>
public enum WriteLockoutReason
{
    /// <summary>Physical stream release failed with an exception; device state is unknown.</summary>
    PhysicalReleaseFailed,

    /// <summary>Physical release was not confirmed within its bound at close.</summary>
    PhysicalReleaseUnconfirmed,

    /// <summary>Failed-open cleanup could not dispose the stream; the claim is retained.</summary>
    FailedOpenCleanup,
}

/// <summary>Thrown when a write is attempted while the process-wide lockout is latched.</summary>
public sealed class WriteLockoutException(WriteLockoutReason reason)
    : InvalidOperationException($"Process-wide write lockout is latched ({reason}); writes are forbidden until the application is restarted.")
{
    public WriteLockoutReason Reason { get; } = reason;
}

/// <summary>
/// Process-wide write lockout (M-6): once any physical release in this process is
/// unconfirmed/failed, no write may be attempted again — on any transport instance
/// or device path, including a replugged device under a new path — until the
/// application restarts. The latch is deliberately independent of per-path claims
/// and of <c>IsPoisoned</c>; reads/diagnostics are not blocked.
///
/// Race exclusion: admission (<see cref="EnterWriteScope"/>) and <see cref="Latch"/>
/// take the same lock, so admission is atomic with respect to latching: a writer is
/// either admitted strictly before the latch or rejected after it. A future physical
/// send MUST hold the scope returned by <see cref="EnterWriteScope"/> across the
/// send itself. Latching while a scope is active does not retract that already
/// admitted command (it cannot be recalled), but blocks every subsequent writer.
/// </summary>
public static class ProcessWriteLockout
{
    private static readonly object Sync = new();
    private static bool _latched;
    private static WriteLockoutReason? _reason;
    private static int _activeWriters;

    public static bool IsLatched
    {
        get { lock (Sync) return _latched; }
    }

    public static WriteLockoutReason? Reason
    {
        get { lock (Sync) return _reason; }
    }

    /// <summary>Latches the lockout permanently for this process (first reason wins). Idempotent.</summary>
    public static void Latch(WriteLockoutReason reason)
    {
        lock (Sync)
        {
            if (!_latched)
            {
                _latched = true;
                _reason = reason;
            }
        }
    }

    /// <summary>Throws <see cref="WriteLockoutException"/> when latched; otherwise returns immediately.</summary>
    public static void ThrowIfLatched()
    {
        lock (Sync)
        {
            if (_latched)
                throw new WriteLockoutException(_reason!.Value);
        }
    }

    /// <summary>
    /// Atomically admits one writer if not latched and returns a scope that must be
    /// held across the physical send. Throws <see cref="WriteLockoutException"/> when latched.
    /// </summary>
    public static IDisposable EnterWriteScope()
    {
        lock (Sync)
        {
            if (_latched)
                throw new WriteLockoutException(_reason!.Value);
            _activeWriters++;
        }
        return new WriteScope();
    }

    /// <summary>Test-only reset; production code must never call this. The latch is for the process lifetime.</summary>
    internal static void ResetForTests()
    {
        lock (Sync)
        {
            _latched = false;
            _reason = null;
            _activeWriters = 0;
        }
    }

    private sealed class WriteScope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            lock (Sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                if (_activeWriters > 0)
                    _activeWriters--;
            }
        }
    }
}
