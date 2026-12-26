using RacingHub.App;

namespace RacingHub.App.Tests;

/// <summary>Fix5-fix1: the cross-build single-instance guard. Mutex ownership is
/// thread-affine, so the competing acquire must run on a dedicated different
/// OS thread (a second process in production). Unique names keep the test
/// isolated from any real Racing Hub instance and from parallel tests.</summary>
public sealed class SingleInstanceTests
{
    [Theory]
    [InlineData("FFBeast Racing Hub", true)]
    [InlineData("Racing Hub", true)]
    [InlineData("Other window", false)]
    [InlineData(null, false)]
    public void ExistingInstanceFinder_MatchesCurrentAndLegacyTitles(string? title, bool expected)
    {
        Assert.Equal(expected, ExistingInstanceFinder.IsRacingHubWindowTitle(title));
    }

    [Fact]
    public void SecondAcquireFromAnotherThreadFails_AndSignalReachesListener()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string mutexName = "Local\\RacingHub-Test-" + suffix;
        string eventName = mutexName + "-Activate";

        int ownerThreadId = Environment.CurrentManagedThreadId;
        Assert.True(SingleInstanceGuard.TryAcquire(mutexName, eventName, out SingleInstanceGuard? guard));
        using var signaled = new ManualResetEventSlim();
        guard!.Listen(() => signaled.Set());

        bool secondAcquired = true;
        int competitorThreadId = ownerThreadId;
        Exception? competitorError = null;
        using var competitorDone = new ManualResetEventSlim();
        var competitor = new Thread(() =>
        {
            try
            {
                competitorThreadId = Environment.CurrentManagedThreadId;
                bool ok = SingleInstanceGuard.TryAcquire(mutexName, eventName, out SingleInstanceGuard? second);
                second?.Dispose();
                secondAcquired = ok;
            }
            catch (Exception ex)
            {
                competitorError = ex;
            }
            finally
            {
                competitorDone.Set();
            }
        })
        {
            IsBackground = true,
            Name = "SingleInstanceTestCompetitor",
        };
        competitor.Start();
        Assert.True(competitorDone.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken),
            "competitor thread did not finish");
        Assert.True(competitor.Join(TimeSpan.FromSeconds(5)), "competitor thread did not join");
        Assert.Null(competitorError);
        Assert.NotEqual(ownerThreadId, competitorThreadId);
        Assert.False(secondAcquired);

        SingleInstanceGuard.SignalExisting(eventName);
        Assert.True(signaled.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken),
            "activation signal did not reach the listener");

        guard.Dispose();
        Assert.True(SingleInstanceGuard.TryAcquire(mutexName, eventName, out SingleInstanceGuard? regained));
        regained!.Dispose();
    }
}
