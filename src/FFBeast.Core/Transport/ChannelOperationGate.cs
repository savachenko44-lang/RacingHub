using System.Runtime.CompilerServices;

namespace FFBeast.Core.Transport;

/// <summary>
/// The single per-channel operation gate (E8.5.1-fix1 F-1/F-2, hardened in fix2 A-3):
/// all modifying operations (Write, Save, Reboot, Center, groups) over the same
/// channel instance serialize through one gate, regardless of how many writer or
/// session objects reference that channel. Contenders are rejected immediately
/// (Busy) rather than queued. The gate is deliberately NOT reentrant: nested
/// acquisition — including from callbacks on the owning thread such as D06
/// confirmation providers — must use the internal cycle entry points of the
/// already-authorized execution instead of acquiring again. Keyed by channel
/// reference identity via a conditional weak table (never keeps a channel alive).
/// </summary>
public sealed class ChannelOperationGate
{
    private static readonly ConditionalWeakTable<IFFBeastChannel, ChannelOperationGate> Gates = new();

    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public static ChannelOperationGate For(IFFBeastChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return Gates.GetValue(channel, static _ => new ChannelOperationGate());
    }

    /// <summary>Non-blocking acquire. False = Busy. Pair every successful acquire with <see cref="Release"/> (lease preferred).</summary>
    public bool TryAcquire() => _semaphore.Wait(0);

    public void Release() => _semaphore.Release();

    /// <summary>Acquires the gate as a lease held for a whole multi-phase operation; null when Busy.
    /// The lease releases exactly once on dispose, on any thread, including exceptional paths (using).</summary>
    public IDisposable? TryAcquireLease() => TryAcquire() ? new Lease(this) : null;

    private sealed class Lease(ChannelOperationGate gate) : IDisposable
    {
        private ChannelOperationGate? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
