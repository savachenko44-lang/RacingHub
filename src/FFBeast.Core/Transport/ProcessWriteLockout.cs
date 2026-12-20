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
    : InvalidOperationException($"Process-wide write lockout is latched ({reason}); writes are forbidden until a verified reconnect or application restart.")
{
    public WriteLockoutReason Reason { get; } = reason;
}

/// <summary>
/// Process-wide write lockout (M-6): once any physical release in this process is
/// unconfirmed/failed, no write may be attempted — on any transport instance
/// or device path, including a replugged device under a new path. The only
/// exception is the E6 verified-reconnect clear
/// (<see cref="TryClearAfterVerifiedReconnect"/>), called by the session after a
/// reconnect proves the old channel physically released and the fresh snapshot
/// matches the pre-fault device; the failed-release reasons
/// (<c>PhysicalReleaseFailed</c>/<c>FailedOpenCleanup</c>) are never clearable
/// in-process. The latch is deliberately independent of per-path claims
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

    /// <summary>Latches the lockout permanently for this process. Idempotent;
    /// first reason wins, except that a clearable PhysicalReleaseUnconfirmed
    /// latch escalates to a terminal failed-release reason when a late failure
    /// becomes known (never downgraded).</summary>
    public static void Latch(WriteLockoutReason reason)
    {
        lock (Sync)
        {
            if (!_latched)
            {
                _latched = true;
                _reason = reason;
                return;
            }

            if (_reason == WriteLockoutReason.PhysicalReleaseUnconfirmed
                && reason is WriteLockoutReason.PhysicalReleaseFailed or WriteLockoutReason.FailedOpenCleanup)
            {
                _reason = reason;
            }
        }
    }

    /// <summary>
    /// E6: clears the latch only for a session-verified reconnect (old channel
    /// physically released, fresh snapshot matched). Refuses while any writer
    /// scope is active and refuses permanently for the failed-release reasons —
    /// those keep the process-lifetime M-6 guarantee. Internal: product code
    /// reaches this only through <c>FFBeastSession</c>'s verified path.
    /// </summary>
    internal static bool TryClearAfterVerifiedReconnect()
    {
        lock (Sync)
        {
            if (!_latched || _activeWriters > 0)
                return false;
            if (_reason is WriteLockoutReason.PhysicalReleaseFailed or WriteLockoutReason.FailedOpenCleanup)
                return false;
            _latched = false;
            _reason = null;
            return true;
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
