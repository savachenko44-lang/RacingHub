using RacingHub.App;

namespace RacingHub.App.Tests;

/// <summary>Fix5-fix1: the cross-build single-instance guard. Mutex ownership is
/// thread-affine, so the competing acquire runs on a pool thread (a second
/// process in production). Unique names keep the test isolated from any real
/// Racing Hub instance and from parallel tests.</summary>
public sealed class SingleInstanceTests
{
    [Fact]
    public async Task SecondAcquireFromAnotherThreadFails_AndSignalReachesListener()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string mutexName = "Local\\RacingHub-Test-" + suffix;
        string eventName = mutexName + "-Activate";

        Assert.True(SingleInstanceGuard.TryAcquire(mutexName, eventName, out SingleInstanceGuard? guard));
        using var signaled = new ManualResetEventSlim();
        guard!.Listen(() => signaled.Set());

        bool secondAcquired = await Task.Run(() =>
        {
            bool ok = SingleInstanceGuard.TryAcquire(mutexName, eventName, out SingleInstanceGuard? second);
            second?.Dispose();
            return ok;
        });
        Assert.False(secondAcquired);

        SingleInstanceGuard.SignalExisting(eventName);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!signaled.IsSet && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
        Assert.True(signaled.IsSet, "activation signal did not reach the listener");

        guard.Dispose();
        Assert.True(SingleInstanceGuard.TryAcquire(mutexName, eventName, out SingleInstanceGuard? regained));
        regained!.Dispose();
    }
}
