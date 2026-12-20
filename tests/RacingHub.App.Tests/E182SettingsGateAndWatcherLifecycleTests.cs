using RacingHub.App;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

/// <summary>E18.2: ApplyAppSetting accepts the known behavior flags
/// (including AutoApplyProfiles) and rejects unknown names instead of
/// silently succeeding; the VM setter rolls back on save failure.</summary>
public sealed class E182ApplyAppSettingTests
{
    [Theory]
    [InlineData(nameof(AppSettings.StartWithWindows))]
    [InlineData(nameof(AppSettings.StartInTray))]
    [InlineData(nameof(AppSettings.MinimizeToTray))]
    [InlineData(nameof(AppSettings.CloseToTray))]
    [InlineData(nameof(AppSettings.AutoApplyProfiles))]
    public void KnownNames_ApplyAndReturnTrue(string name)
    {
        var settings = new AppSettings();

        Assert.True(App.ApplyAppSetting(settings, name, true));

        bool value = name switch
        {
            nameof(AppSettings.StartWithWindows) => settings.StartWithWindows,
            nameof(AppSettings.StartInTray) => settings.StartInTray,
            nameof(AppSettings.MinimizeToTray) => settings.MinimizeToTray,
            nameof(AppSettings.CloseToTray) => settings.CloseToTray,
            nameof(AppSettings.AutoApplyProfiles) => settings.AutoApplyProfiles,
            _ => false,
        };
        Assert.True(value);
    }

    [Theory]
    [InlineData("NoSuchSetting")]
    [InlineData("")]
    [InlineData("autoapplyprofiles")] // names are exact, case-sensitive
    public void UnknownNames_ReturnFalseAndMutateNothing(string name)
    {
        var settings = new AppSettings { StartInTray = true };

        Assert.False(App.ApplyAppSetting(settings, name, true));

        Assert.True(settings.StartInTray);
        Assert.False(settings.StartWithWindows);
        Assert.False(settings.AutoApplyProfiles);
    }

    [Fact]
    public void AutoApplyProfilesSetter_SaveFailure_RollsBackMirror()
    {
        var calls = new List<(string Name, bool Value)>();
        var vm = new SettingsViewModel(new AppSettings(), (name, value) =>
        {
            calls.Add((name, value));
            return false;
        });

        vm.AutoApplyProfiles = true;

        Assert.False(vm.AutoApplyProfiles);
        Assert.Single(calls);
        Assert.Equal((nameof(AppSettings.AutoApplyProfiles), true), calls[0]);
    }

    [Fact]
    public void AutoApplyProfilesSetter_SaveSuccess_KeepsMirror()
    {
        var calls = new List<(string Name, bool Value)>();
        var vm = new SettingsViewModel(new AppSettings(), (name, value) =>
        {
            calls.Add((name, value));
            return true;
        });

        vm.AutoApplyProfiles = true;
        Assert.True(vm.AutoApplyProfiles);

        vm.AutoApplyProfiles = false;
        Assert.False(vm.AutoApplyProfiles);
        Assert.Equal(2, calls.Count);
        Assert.Equal((nameof(AppSettings.AutoApplyProfiles), false), calls[1]);

        // Same-value assignment does not re-save.
        vm.AutoApplyProfiles = false;
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public void MainViewModelSettings_RollbackThroughGateDelegate()
    {
        var loc = new LocalizationService("en");
        MainViewModel vm = TestVms.Create(
            loc, "settings", _ => { }, _ => { },
            saveAppSetting: (_, _) => false);

        vm.Settings.AutoApplyProfiles = true;

        Assert.False(vm.Settings.AutoApplyProfiles);
    }
}

/// <summary>E18.2 watcher lifecycle: rapid enable/disable toggling, a
/// disable landing mid-poll, and loop cancellation while a snapshot is in
/// flight. Fake source only; no real process enumeration.</summary>
public sealed class E182WatcherLifecycleTests
{
    private const string AcPath = @"C:\Games\ac\acs.exe";

    [Fact]
    public void RapidToggle_OffOn_ReseedsWithoutEdges()
    {
        var gameId = Guid.NewGuid();
        var watched = new List<WatchedGame> { new(gameId, AcPath, true) };
        var runningEvents = new List<IReadOnlyList<Guid>>();
        var edges = new List<GameLaunchEdge>();
        using var watcher = new GameProcessWatcher(_ => [AcPath], () => watched);
        watcher.RunningGamesChanged += ids => runningEvents.Add(ids);
        watcher.LaunchEdgeDetected += edges.Add;

        watcher.SetEnabled(true);
        GamePollResult seed = watcher.PollOnce();
        Assert.True(seed.WasSeed);
        Assert.Contains(gameId, seed.RunningGameIds);

        watcher.SetEnabled(false);
        Assert.Contains(runningEvents, e => e.Count == 0);

        // Fast off→on: must re-seed, never fire a launch edge for the
        // already-running game.
        watcher.SetEnabled(true);
        GamePollResult reseeded = watcher.PollOnce();
        Assert.True(reseeded.WasSeed);
        Assert.Empty(reseeded.Edges);
        Assert.Empty(edges);
        Assert.Contains(gameId, reseeded.RunningGameIds);
    }

    [Fact]
    public void DisableDuringSnapshot_TickDiscardedNoEdges()
    {
        var gameId = Guid.NewGuid();
        var watched = new List<WatchedGame> { new(gameId, AcPath, true) };
        var runningEvents = new List<IReadOnlyList<Guid>>();
        var edges = new List<GameLaunchEdge>();
        GameProcessWatcher watcher = null!;
        bool disableArmed = false;
        using var w = new GameProcessWatcher(
            _ =>
            {
                // Simulate the user turning the toggle off while the
                // (slow) process enumeration of this tick is running.
                if (disableArmed)
                {
                    watcher.SetEnabled(false);
                }

                return [AcPath];
            },
            () => watched);
        watcher = w;
        w.RunningGamesChanged += ids => runningEvents.Add(ids);
        w.LaunchEdgeDetected += edges.Add;

        w.SetEnabled(true);
        w.PollOnce(); // seed
        runningEvents.Clear();

        disableArmed = true;
        GamePollResult tick = w.PollOnce();

        Assert.False(tick.Applied);
        Assert.Empty(edges);
        // Only the disable itself reported (empty set); the discarded
        // tick must not resurrect the running game afterwards.
        Assert.Single(runningEvents);
        Assert.Empty(runningEvents[0]);
        Assert.False(w.PollOnce().Applied);
    }

    [Fact]
    public async Task RunLoop_SeedsImmediately_AndStopsOnCancellation()
    {
        var gameId = Guid.NewGuid();
        var watched = new List<WatchedGame> { new(gameId, AcPath, true) };
        using var seeded = new ManualResetEventSlim(false);
        using var watcher = new GameProcessWatcher(_ => [AcPath], () => watched);
        watcher.RunningGamesChanged += ids =>
        {
            if (ids.Contains(gameId))
            {
                seeded.Set();
            }
        };
        watcher.SetEnabled(true);

        using var cts = new CancellationTokenSource();
        Task loop = watcher.RunLoopAsync(cts.Token);

        Assert.True(
            seeded.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken),
            "loop seed tick did not report the running game");
        cts.Cancel();
        await loop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RunLoop_CancelDuringBlockedSnapshot_CompletesAfterRelease()
    {
        var gameId = Guid.NewGuid();
        var watched = new List<WatchedGame> { new(gameId, AcPath, true) };
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var watcher = new GameProcessWatcher(
            _ =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return [AcPath];
            },
            () => watched);
        watcher.SetEnabled(true);

        using var cts = new CancellationTokenSource();
        Task loop = watcher.RunLoopAsync(cts.Token);
        Assert.True(
            entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken),
            "loop never entered the snapshot source");

        // Shutdown while a poll is in flight: the stale tick is discarded
        // by epoch/token checks and the loop finishes once released.
        cts.Cancel();
        release.Set();
        await loop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }
}
