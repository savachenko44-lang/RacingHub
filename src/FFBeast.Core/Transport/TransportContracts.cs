namespace FFBeast.Core.Transport;

/// <summary>
/// Wire-level constants shared by the Core and the transport adapters (H-07).
/// The value is the HID API buffer length including the Report ID byte; it is
/// validated against the device caps before any report is used.
/// </summary>
public static class HidTransportConstants
{
    /// <summary>Expected HID API buffer length including the Report ID byte (PROTOCOL_SPEC §1).</summary>
    public const int ApiBufferLength = 65;

    /// <summary>FFBeast vendor ID (PROTOCOL_SPEC §1).</summary>
    public const int VendorId = 0x045B;

    /// <summary>FFBeast product ID (PROTOCOL_SPEC §1).</summary>
    public const int ProductId = 0x59D7;

    /// <summary>Vendor HID usage page of interface 0 (PROTOCOL_SPEC §1).</summary>
    public const int VendorUsagePage = 0xFF72;

    /// <summary>Vendor HID usage of interface 0 (PROTOCOL_SPEC §1).</summary>
    public const int VendorUsage = 0xA1;
}

/// <summary>
/// One enumerated HID candidate. UsagePage/Usage are null when the report
/// descriptor could not be interpreted - such candidates can never be opened
/// as the vendor interface (strict selection, no fallback).
/// Report lengths are as reported by the device caps and include the Report ID byte.
/// </summary>
public sealed record HidDeviceCandidate(
    int VendorId,
    int ProductId,
    string DevicePath,
    int? UsagePage,
    int? Usage,
    int MaxInputReportLength,
    int MaxOutputReportLength,
    int MaxFeatureReportLength,
    string? ProductName);

/// <summary>
/// E9 U2: the single strict vendor-interface predicate. All seven conditions
/// (VID, PID, usage page, usage, and the three 65-byte report lengths) are
/// load-bearing — this is the admission definition of "the one strict
/// FFBeast vendor interface"; there is deliberately no partial variant.
/// Internal: bench tools keep their own copies (they are not part of the
/// product composition).
/// </summary>
internal static class StrictVendorCandidate
{
    public static bool Is(HidDeviceCandidate c) =>
        c.VendorId == HidTransportConstants.VendorId &&
        c.ProductId == HidTransportConstants.ProductId &&
        c.UsagePage == HidTransportConstants.VendorUsagePage &&
        c.Usage == HidTransportConstants.VendorUsage &&
        c.MaxInputReportLength == HidTransportConstants.ApiBufferLength &&
        c.MaxOutputReportLength == HidTransportConstants.ApiBufferLength &&
        c.MaxFeatureReportLength == HidTransportConstants.ApiBufferLength;
}

public sealed class HidInputReportEventArgs(byte[] apiBuffer, Guid generation) : EventArgs
{
    /// <summary>Copy of the full HID API buffer including Report ID byte.</summary>
    public byte[] ApiBuffer { get; } = apiBuffer;
    /// <summary>Generation of the channel that produced this event; stale-channel events carry an old generation.</summary>
    public Guid Generation { get; } = generation;
}

/// <summary>
/// Read-only HID channel. There are deliberately no write methods in E3:
/// no output reports, no feature writes.
///
/// Lifecycle contract:
/// <list type="bullet">
/// <item>Logical close (<see cref="IDisposable.Dispose"/> or a disconnect) returns promptly and is idempotent.
/// It stops new operations and suppresses pending telemetry; a terminal <see cref="Disconnected"/>
/// notification is preserved when the close is caused by a real disconnect.</item>
/// <item><see cref="PhysicalCloseCompletion"/> is the only signal that the device was physically released.
/// It never completes when the physical release is unconfirmed; use
/// <see cref="ChannelClose.WaitForPhysicalCloseAsync"/> (bounded wait) instead of awaiting it directly.</item>
/// <item>Device ownership is retained until <see cref="PhysicalCloseCompletion"/> completes. A failed release
/// keeps the device claimed; no new channel (and no write) may be created for it.</item>
/// </list>
/// </summary>
public interface IFFBeastChannel : IDisposable
{
    bool IsConnected { get; }
    /// <summary>True when an operation exceeded the adapter watchdog or failed unexpectedly; no further I/O is allowed on this channel.</summary>
    bool IsPoisoned { get; }
    /// <summary>True when physical stream release failed with an exception; ownership is retained and <see cref="PhysicalCloseCompletion"/> never completes.</summary>
    bool PhysicalReleaseFailed { get; }
    /// <summary>
    /// Synchronous latch of a terminal disconnect: true from the moment the channel
    /// internally terminates (before any event delivery), false after a voluntary
    /// <see cref="IDisposable.Dispose"/> alone. Consumers making final outcome
    /// decisions at close time MUST consult this latch instead of relying solely on
    /// the asynchronously delivered <see cref="Disconnected"/> event, whose handler
    /// may be unsubscribed before delivery. The default implementation returns false
    /// for legacy/test doubles only; production channels that can terminate MUST
    /// override it with their real latch state — a false default must never mask a
    /// real disconnect on a production channel.
    /// </summary>
    bool HasTerminalDisconnect => false;
    Guid SessionGeneration { get; }
    /// <summary>
    /// Completes only when physical release is confirmed (stream disposed and all tracked
    /// operations finished). Logical Dispose returning does NOT complete this task;
    /// a hung physical operation keeps it incomplete and the device claimed.
    /// Callers MUST use a bounded wait (<see cref="ChannelClose.WaitForPhysicalCloseAsync"/>);
    /// awaiting this task without a timeout can hang forever by contract.
    /// </summary>
    Task PhysicalCloseCompletion { get; }
    HidDeviceCandidate Candidate { get; }
    /// <summary>
    /// Blocking synchronous call: must be invoked off the UI thread (callers dispatch via Task.Run).
    /// Bounded by the adapter watchdog; timeout or gate starvation poisons the channel.
    /// A response whose Report ID differs from the request is a protocol fault: the channel
    /// is disconnected and <see cref="InvalidDataException"/> is thrown.
    /// </summary>
    byte[] GetFeatureReport(byte reportId);
    /// <summary>
    /// Sends one generic output report (0xA3, subcommand 0x14) through the protected
    /// write path. A one-time <see cref="WriteAuthorization"/> issued by the write
    /// session for this exact channel/operation is REQUIRED: a bare call without a
    /// valid, unconsumed authorization is refused before anything reaches the device.
    /// This default fails closed for read-only/test channels. Production channels
    /// additionally validate the exact 65-byte 0xA3/0x14 shape and first-trial field
    /// gate, check the process-wide write lockout atomically at send time, and gate
    /// the physical write like a feature operation (watchdog, tracking, B3 discard).
    /// </summary>
    void SendOutputReport(ReadOnlySpan<byte> apiBuffer, WriteAuthorization? authorization = null)
        => throw new NotSupportedException("This channel does not support output reports (read-only channel).");
    /// <summary>
    /// Sends the Save Settings command (generic report 0xA3, subcommand 0x02, zero
    /// payload) through the protected save path. Requires a one-time
    /// <see cref="SaveAuthorization"/> bound to this channel and the expected persisted
    /// StaticDampening value; this default fails closed for read-only/test channels.
    /// A disconnect after the physical send has completed is the expected save path
    /// (device may reboot) and is not treated as a failure by the production channel.
    /// </summary>
    void SendSaveReport(ReadOnlySpan<byte> apiBuffer, SaveAuthorization? authorization = null)
        => throw new NotSupportedException("This channel does not support Save commands (read-only channel).");
    /// <summary>
    /// Sends one generic command report (0xA3, subcommand 0x01 Reboot or 0x04
    /// Reset Center, zero payload). Requires a one-time
    /// <see cref="GenericCommandAuthorization"/> bound to this channel, its
    /// connection generation and the exact command byte; this default fails
    /// closed for read-only/test channels.
    /// </summary>
    void SendGenericCommandReport(ReadOnlySpan<byte> apiBuffer, GenericCommandAuthorization? authorization = null)
        => throw new NotSupportedException("This channel does not support generic commands (read-only channel).");
    event EventHandler<HidInputReportEventArgs>? InputReceived;
    /// <summary>
    /// Terminal disconnect notification, raised once by the event dispatcher when the channel is lost
    /// (read fault, stream Closed event, device removal). Never raised for a voluntary <see cref="IDisposable.Dispose"/>.
    /// A channel can disconnect between OpenAsync returning and the consumer subscribing, so after
    /// subscribing the consumer MUST also re-check <see cref="IsConnected"/> / <see cref="PhysicalCloseCompletion"/>.
    /// </summary>
    event EventHandler? Disconnected;
}

/// <summary>
/// Thrown by a production channel when a report is refused by boundary validation
/// (wrong report shape/length, unknown wire field, nonzero trailing byte,
/// unknown/DenyAlways field, semantically invalid value, or an Unknown-range
/// field without a trial admission) BEFORE anything reaches the stream. Callers
/// (the Core writer and Save/generic sessions) classify this as a pre-send
/// denial, not an undefined post-send outcome: nothing was sent and no lockout
/// latch applies.
/// </summary>
public sealed class ReportRefusedException(string message) : ArgumentException(message);

/// <summary>
/// Safe waiting helpers for the channel lifecycle. These are contracts, not conveniences:
/// E4 and later stages must not await physical close without a bound.
/// </summary>
public static class ChannelClose
{
    /// <summary>
    /// Waits for confirmed physical release for at most <paramref name="timeout"/>.
    /// Returns true when the release is confirmed, false when it is not confirmed within the timeout
    /// (the device claim is then retained and the channel must be treated as unusable/poisoned).
    /// E21.2 D-14: an unconfirmed release latches the process-wide write
    /// lockout (<see cref="ProcessWriteLockout"/>; PhysicalReleaseFailed when
    /// the channel reports a failed release, otherwise PhysicalReleaseUnconfirmed).
    /// </summary>
    /// <exception cref="OperationCanceledException">The wait itself was cancelled.</exception>
    public static async Task<bool> WaitForPhysicalCloseAsync(
        this IFFBeastChannel channel,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be positive; physical release never completes on failure, so an unbounded wait is forbidden.");

        try
        {
            await channel.PhysicalCloseCompletion.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Timeout or a faulted physical-close task both mean the release is
            // unconfirmed: latch process-wide lockout before returning false.
            ProcessWriteLockout.Latch(channel.PhysicalReleaseFailed
                ? WriteLockoutReason.PhysicalReleaseFailed
                : WriteLockoutReason.PhysicalReleaseUnconfirmed);
            return false;
        }
    }
}

/// <summary>
/// HID transport boundary. CancellationToken on OpenAsync cancels only the
/// not-yet-started open attempt; it never claims to cancel an in-flight
/// physical HID operation (see adapter semantics). If cancellation is observed
/// after the stream was opened, the transport disposes the channel it created,
/// so no channel/claim is leaked to the caller.
/// </summary>
public interface IFFBeastTransport
{
    IReadOnlyList<HidDeviceCandidate> EnumerateCandidates();
    Task<IFFBeastChannel> OpenAsync(HidDeviceCandidate candidate, CancellationToken cancellationToken = default);
}
