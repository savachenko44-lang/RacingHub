using FFBeast.Core.Protocol;

namespace FFBeast.Core.Transport;

/// <summary>
/// One-time admission capability for a single physical generic-output send.
/// Issued only by <see cref="FFBeast.Core.Settings.SettingsWriteSession"/> after its
/// compatibility/stale/policy/transition guards pass, bound to one channel instance
/// and one exact (field, index, value) operation, and consumed atomically by the
/// producing channel at send time. Direct channel callers cannot mint one (the
/// constructor is internal to FFBeast.Core), so a bare
/// <c>SendOutputReport(report)</c> call can never reach the device.
/// </summary>
public sealed class WriteAuthorization
{
    private int _consumed;

    internal WriteAuthorization(
        object channelIdentity, FieldId field, int index, long value, long expectedBefore,
        Guid generation = default, bool isTrialAdmission = false, bool isAdmittedValue = false)
    {
        ChannelIdentity = channelIdentity ?? throw new ArgumentNullException(nameof(channelIdentity));
        Field = field;
        Index = index;
        Value = value;
        ExpectedBefore = expectedBefore;
        Generation = generation;
        IsTrialAdmission = isTrialAdmission;
        IsAdmittedValue = isAdmittedValue;
    }

    /// <summary>
    /// True when this authorization was minted for an exact owner-approved trial
    /// transition (E8.5.2-fix2 A-1): the channel boundary uses it — and only it —
    /// to admit a field whose catalog semantic range is Unknown, after wire
    /// validation. Minting requires Core-internal access plus the writer's
    /// trial-match check, so it cannot be forged by direct channel callers.
    /// </summary>
    internal bool IsTrialAdmission { get; }

    /// <summary>E8.6: true when minted for a product-admitted value (proof-backed
    /// exact/range admission, or the scoped Light CalibrationSpeed attempt). The
    /// channel boundary uses it — like the trial flag — to admit a field whose
    /// catalog semantic range is Unknown, after wire validation. Minting still
    /// requires the writer's admission checks, so it cannot be forged externally.</summary>
    internal bool IsAdmittedValue { get; }

    /// <summary>The exact channel instance this authorization was issued for (reference identity).</summary>
    internal object ChannelIdentity { get; }

    /// <summary>Connection generation the operation was prepared under (E8.5.1 R1); Guid.Empty = legacy/unbound.</summary>
    internal Guid Generation { get; }

    public FieldId Field { get; }
    public int Index { get; }
    public long Value { get; }
    public long ExpectedBefore { get; }

    public bool IsConsumed => Volatile.Read(ref _consumed) != 0;

    /// <summary>
    /// Atomically consumes the authorization iff it was issued for this channel
    /// instance and this exact operation. Returns false (already consumed, wrong
    /// channel, or mismatched operation) without consuming.
    /// </summary>
    internal bool TryConsumeFor(object channelIdentity, FieldId field, int index, long value)
    {
        if (!ReferenceEquals(ChannelIdentity, channelIdentity)
            || Field != field || Index != index || Value != value)
        {
            return false;
        }

        if (Generation != Guid.Empty
            && channelIdentity is IFFBeastChannel channel
            && channel.SessionGeneration != Generation)
        {
            return false;
        }
        return Interlocked.CompareExchange(ref _consumed, 1, 0) == 0;
    }
}

/// <summary>
/// One-time admission capability for a single Save (0x02) command, issued only by
/// the save session after full-snapshot and device-identity verification. Bound to
/// one channel instance and one expected persisted StaticDampening value; consumed
/// atomically by the producing channel at send time. A bare SendSaveReport call
/// without a valid token can never reach the device.
/// </summary>
public sealed class SaveAuthorization
{
    private int _consumed;

    internal SaveAuthorization(object channelIdentity, long expectedStaticDampening)
    {
        ChannelIdentity = channelIdentity ?? throw new ArgumentNullException(nameof(channelIdentity));
        ExpectedStaticDampening = expectedStaticDampening;
        // F-4: the legacy Static-only authorization is generation-bound too when
        // minted through a real channel (generation captured at mint time).
        Generation = channelIdentity is IFFBeastChannel channel ? channel.SessionGeneration : Guid.Empty;
    }

    internal SaveAuthorization(object channelIdentity, Guid generation, string expectedSetHash)
    {
        ChannelIdentity = channelIdentity ?? throw new ArgumentNullException(nameof(channelIdentity));
        Generation = generation;
        ExpectedSetHash = expectedSetHash ?? throw new ArgumentNullException(nameof(expectedSetHash));
    }

    internal object ChannelIdentity { get; }

    /// <summary>The StaticDampeningStrength value that must be persisted by this Save (legacy Static-only binding).</summary>
    public long ExpectedStaticDampening { get; }

    /// <summary>Connection generation the Save was prepared under (E8.5.1 R1); Guid.Empty = legacy/unbound.</summary>
    internal Guid Generation { get; }

    /// <summary>Hash of the generalized expected persisted set (E8.5.1 R6); empty for legacy Static-only authorizations.</summary>
    internal string ExpectedSetHash { get; } = string.Empty;

    internal bool TryConsumeForSaveSet(object channelIdentity, string expectedSetHash)
    {
        if (!ReferenceEquals(ChannelIdentity, channelIdentity)
            || string.IsNullOrEmpty(ExpectedSetHash)
            || !string.Equals(ExpectedSetHash, expectedSetHash, StringComparison.Ordinal))
        {
            return false;
        }

        if (Generation != Guid.Empty
            && channelIdentity is IFFBeastChannel channel
            && channel.SessionGeneration != Generation)
        {
            return false;
        }

        return Interlocked.CompareExchange(ref _consumed, 1, 0) == 0;
    }

    public bool IsConsumed => Volatile.Read(ref _consumed) != 0;

    internal bool TryConsumeForSave(object channelIdentity, long expectedStaticDampening)
    {
        if (!ReferenceEquals(ChannelIdentity, channelIdentity)
            || ExpectedStaticDampening != expectedStaticDampening)
        {
            return false;
        }

        if (Generation != Guid.Empty
            && channelIdentity is IFFBeastChannel channel
            && channel.SessionGeneration != Generation)
        {
            return false;
        }
        return Interlocked.CompareExchange(ref _consumed, 1, 0) == 0;
    }
}

/// <summary>
/// One-time admission capability for a single generic command (Reboot 0x01 or
/// Reset Center 0x04), issued only by the settings writer after its guards pass,
/// bound to one channel instance, its connection generation and the exact
/// command byte. Direct channel callers cannot mint one.
/// </summary>
public sealed class GenericCommandAuthorization
{
    private int _consumed;

    internal GenericCommandAuthorization(object channelIdentity, Guid generation, byte command)
    {
        ChannelIdentity = channelIdentity ?? throw new ArgumentNullException(nameof(channelIdentity));
        Generation = generation;
        Command = command;
    }

    internal object ChannelIdentity { get; }
    internal Guid Generation { get; }
    internal byte Command { get; }

    public bool IsConsumed => Volatile.Read(ref _consumed) != 0;

    internal bool TryConsumeForCommand(object channelIdentity, byte command)
    {
        if (!ReferenceEquals(ChannelIdentity, channelIdentity) || Command != command)
        {
            return false;
        }

        if (Generation != Guid.Empty
            && channelIdentity is IFFBeastChannel channel
            && channel.SessionGeneration != Generation)
        {
            return false;
        }

        return Interlocked.CompareExchange(ref _consumed, 1, 0) == 0;
    }
}
