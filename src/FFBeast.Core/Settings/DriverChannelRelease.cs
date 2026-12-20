using FFBeast.Core.Transport;

namespace FFBeast.Core.Settings;

/// <summary>
/// E21.2 D-14: single bounded physical-release contract for interactive trial
/// session drivers. Dispose must be paired with the shared bounded wait; an
/// unconfirmed/failed release latches the process-wide write lockout so no
/// driver can reopen or continue as if the old channel were released.
/// </summary>
internal static class DriverChannelRelease
{
    internal static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    internal const string UnconfirmedMessage =
        "Physical release of the channel was not confirmed; stopping, no further writes.";

    internal static async Task<bool> ReleaseAsync(IFFBeastChannel? channel)
    {
        if (channel is null)
        {
            return true;
        }

        bool released;
        try
        {
            channel.Dispose();
            released = await channel.WaitForPhysicalCloseAsync(Bound).ConfigureAwait(false);
        }
        catch
        {
            released = false;
        }

        if (!released || channel.PhysicalReleaseFailed)
        {
            ProcessWriteLockout.Latch(channel.PhysicalReleaseFailed
                ? WriteLockoutReason.PhysicalReleaseFailed
                : WriteLockoutReason.PhysicalReleaseUnconfirmed);
            return false;
        }

        return true;
    }
}
