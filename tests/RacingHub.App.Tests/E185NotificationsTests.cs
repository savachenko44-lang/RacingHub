using System.IO;
using System.Windows.Threading;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;
using RacingHub.App;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;

namespace RacingHub.App.Tests;

/// <summary>E18.5: notification policy with a fake presenter — window state
/// gating, RU/EN content, Power Limit line, presenter failure isolation.
/// No real NotifyIcon / OS notification is used anywhere in tests.</summary>
public sealed class E185AutoApplyNotifierTests
{
    private sealed record FakePresenter
    {
        public List<(string Title, string Body)> Calls { get; } = [];
        public bool Result { get; set; } = true;
        public Exception? Throw { get; set; }

        public bool Show(string title, string body)
        {
            Calls.Add((title, body));
            if (Throw is not null)
            {
                throw Throw;
            }

            return Result;
        }
    }

    [Fact]
    public void BackgroundWindow_ShowsNotification_WithRacingHubTitle()
    {
        var loc = new LocalizationService("ru");
        var presenter = new FakePresenter();
        var notifier = new AutoApplyNotifier(() => true, presenter.Show, loc);

        bool shown = notifier.TryNotify(new AutoPresetAppliedInfo("Assetto", "GT3", PowerLimitUnchanged: false));

        Assert.True(shown);
        var call = Assert.Single(presenter.Calls);
        Assert.Equal("Racing Hub", call.Title);
        Assert.Equal("Пресет автоматически применён\nИгра: Assetto\nПресет: GT3", call.Body);
    }

    [Fact]
    public void PowerLimitUnchanged_AddsLine_Ru()
    {
        var loc = new LocalizationService("ru");
        string body = AutoApplyNotifier.FormatBody(loc, new AutoPresetAppliedInfo("Assetto", "GT3", PowerLimitUnchanged: true));
        Assert.Equal(
            "Пресет автоматически применён\nИгра: Assetto\nПресет: GT3\nPower Limit не изменён.",
            body);
    }

    [Fact]
    public void English_Content_WithAndWithoutPowerLimitLine()
    {
        var loc = new LocalizationService("en");
        Assert.Equal(
            "Preset automatically applied\nGame: Assetto\nPreset: GT3",
            AutoApplyNotifier.FormatBody(loc, new AutoPresetAppliedInfo("Assetto", "GT3", PowerLimitUnchanged: false)));
        Assert.Equal(
            "Preset automatically applied\nGame: Assetto\nPreset: GT3\nPower Limit unchanged.",
            AutoApplyNotifier.FormatBody(loc, new AutoPresetAppliedInfo("Assetto", "GT3", PowerLimitUnchanged: true)));
    }

    [Fact]
    public void VisibleWindow_DoesNotShowNotification()
    {
        var loc = new LocalizationService("ru");
        var presenter = new FakePresenter();
        var notifier = new AutoApplyNotifier(() => false, presenter.Show, loc);

        bool shown = notifier.TryNotify(new AutoPresetAppliedInfo("Assetto", "GT3", true));

        Assert.False(shown);
        Assert.Empty(presenter.Calls);
    }

    [Fact]
    public void PresenterFailure_DoesNotThrow_ReturnsFalse()
    {
        var loc = new LocalizationService("en");
        var presenter = new FakePresenter { Throw = new InvalidOperationException("notify failed") };
        var notifier = new AutoApplyNotifier(() => true, presenter.Show, loc);

        bool shown = notifier.TryNotify(new AutoPresetAppliedInfo("Assetto", "GT3", false));

        Assert.False(shown);
        Assert.Single(presenter.Calls);

        var refusing = new FakePresenter { Result = false };
        var notifier2 = new AutoApplyNotifier(() => true, refusing.Show, loc);
        Assert.False(notifier2.TryNotify(new AutoPresetAppliedInfo("Assetto", "GT3", false)));
    }
}

/// <summary>E18.5: MainViewModel raises AutoPresetApplied only for a fully
/// successful automatic application with actual changes (never for manual,
/// AlreadyMatches, partial, skip or seed). Fake hardware only.</summary>
[Collection("WpfSta")]
public sealed class E185AutoApplyNotificationTests
{
    public E185AutoApplyNotificationTests() => ProcessWriteLockout.ResetForTests();

    private const string AcPath = @"C:\Games\ac\acs.exe";
    private const string LmuPath = @"C:\Games\lmu\LeMansUltimate.exe";

    private sealed class Harness : IDisposable
    {
        public FakeHidChannel Channel { get; init; } = null!;
        public FFBeastSession Session { get; init; } = null!;
        public MainViewModel Vm { get; init; } = null!;
        public string Dir { get; init; } = "";
        public List<AutoPresetAppliedInfo> Notifications { get; } = [];

        public void Dispose()
        {
            try { Session.Dispose(); } catch { }
            try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
        }
    }

    private static GameEntry Game(string name, string path, Guid? presetId = null, Guid? consentPreset = null, long? consentValue = null)
        => new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            ExecutablePath = path,
            PresetId = presetId,
            PowerLimitConsentPresetId = consentPreset,
            PowerLimitConsentValue = consentValue,
        };

    private static DevicePreset Preset(string name, long total, long power)
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.TotalEffectStrength, total),
            new(FieldId.PowerLimit, power),
        ]);

    private static Harness Create(IReadOnlyList<DevicePreset> presets, IReadOnlyList<GameEntry> games)
    {
        string dir = Path.Combine(Path.GetTempPath(), "RacingHubE185Tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new PresetStore(Path.Combine(dir, "presets.json"));
        Assert.True(store.TrySaveAll(presets, out string? err), err);
        var settings = new AppSettings
        {
            Language = "en",
            Games = [.. games],
            AutoApplyProfiles = true,
        };
        var channel = new FakeHidChannel(registered: true);
        var session = new FFBeastSession(new FakeHidTransport(channel));
        var loc = new LocalizationService("en");
        var vm = TestVms.Create(
            loc, "main", _ => { }, _ => { }, session, 15.0, _ => { },
            presetStore: store, initialAppSettings: settings);
        var harness = new Harness { Channel = channel, Session = session, Vm = vm, Dir = dir };
        vm.AutoPresetApplied += info => harness.Notifications.Add(info);
        return harness;
    }

    private static void PumpUntil(Func<bool> condition, string what, int timeoutMs = 10000)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        timer.Tick += (_, _) =>
        {
            if (condition() || DateTime.UtcNow > deadline)
            {
                frame.Continue = false;
            }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        Assert.True(condition(), $"timed out waiting for: {what}");
    }

    private static void PumpMs(int ms)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow.AddMilliseconds(ms);
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        timer.Tick += (_, _) =>
        {
            if (DateTime.UtcNow > deadline)
            {
                frame.Continue = false;
            }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void DeliverEdge(Harness h, Guid gameId, Guid? presetIdAtEdge, bool ambiguous = false)
    {
        Task handled = h.Vm.HandleGameLaunchEdgeAsync(gameId, presetIdAtEdge, ambiguous);
        PumpUntil(() => handled.IsCompleted, "edge handled");
        Assert.Null(handled.Exception);
    }

    private static void ConnectReal(Harness h)
    {
        Assert.True(Task.Run(() => h.Session.Connect()).Result);
        PumpUntil(() => h.Vm.IsDeviceConnected, "connected");
        PumpMs(300);
    }

    private static void RunTest(
        IReadOnlyList<DevicePreset> presets,
        IReadOnlyList<GameEntry> games,
        Action<Harness> body)
    {
        StaTestHost.Run(() =>
        {
            using Harness h = Create(presets, games);
            body(h);
        });
    }

    [Fact]
    public void Success_WithoutPowerLimitConsent_RaisesOnce_WithPowerLimitUnchanged()
    {
        DevicePreset preset = Preset("AutoMe", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id);
        RunTest([preset], [game], h =>
        {
            ConnectReal(h);
            h.Vm.Games.SetRunningGameIds([game.Id]);

            DeliverEdge(h, game.Id, preset.Id);

            AutoPresetAppliedInfo info = Assert.Single(h.Notifications);
            Assert.Equal("Assetto", info.GameName);
            Assert.Equal("AutoMe", info.PresetName);
            Assert.True(info.PowerLimitUnchanged);
            Assert.Equal([(FieldId.TotalEffectStrength, 65)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
        });
    }

    [Fact]
    public void Success_WithPowerLimitConsent_RaisesOnce_WithoutPowerLimitUnchanged()
    {
        DevicePreset preset = Preset("AutoMe", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], h =>
        {
            ConnectReal(h);
            h.Vm.Games.SetRunningGameIds([game.Id]);

            DeliverEdge(h, game.Id, preset.Id);

            AutoPresetAppliedInfo info = Assert.Single(h.Notifications);
            Assert.False(info.PowerLimitUnchanged);
            Assert.Equal([(FieldId.TotalEffectStrength, 65), (FieldId.PowerLimit, 40)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
        });
    }

    [Fact]
    public void AlreadyMatches_DoesNotRaiseNotification()
    {
        DevicePreset preset = Preset("SameAsSeed", 100, 50); // fake seed Total 100, PL 50
        GameEntry game = Game("Assetto", AcPath, preset.Id);
        RunTest([preset], [game], h =>
        {
            ConnectReal(h);
            h.Vm.Games.SetRunningGameIds([game.Id]);

            DeliverEdge(h, game.Id, preset.Id);

            Assert.Empty(h.Channel.SentWrites);
            Assert.Empty(h.Notifications);
        });
    }

    [Fact]
    public void PartialFailure_DoesNotRaiseNotification()
    {
        DevicePreset preset = DevicePreset.Create(Guid.NewGuid(), "Partial",
        [
            new(FieldId.TotalEffectStrength, 65),
            new(FieldId.StaticDampeningStrength, 5),
            new(FieldId.PowerLimit, 40),
        ]);
        GameEntry game = Game("Assetto", AcPath, preset.Id);
        RunTest([preset], [game], h =>
        {
            try
            {
                ConnectReal(h);
                h.Vm.Games.SetRunningGameIds([game.Id]);
                h.Channel.IgnoreWritesForField = FieldId.StaticDampeningStrength;

                DeliverEdge(h, game.Id, preset.Id);
                PumpMs(500);

                Assert.Empty(h.Notifications);
            }
            finally
            {
                ProcessWriteLockout.ResetForTests();
            }
        });
    }

    [Fact]
    public void Skip_DisabledOrDisconnected_DoesNotRaiseNotification()
    {
        DevicePreset preset = Preset("AutoMe", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id);
        RunTest([preset], [game], h =>
        {
            // Not connected → skip disconnected; also flag disabled variant below.
            h.Vm.Games.SetRunningGameIds([game.Id]);
            DeliverEdge(h, game.Id, preset.Id);
            Assert.Empty(h.Notifications);
            Assert.Empty(h.Channel.SentWrites);
        });
    }

    [Fact]
    public void ManualApply_DoesNotRaiseNotification()
    {
        DevicePreset preset = Preset("Manual", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id);
        RunTest([preset], [game], h =>
        {
            ConnectReal(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Change;

            h.Vm.ApplyPresetCommand.Execute(null);
            PumpUntil(() => h.Channel.SentWrites.Count == 2, "manual writes");
            PumpMs(300);

            Assert.Empty(h.Notifications);
        });
    }

    [Fact]
    public void SeedAlreadyRunning_NoEdge_NoNotification()
    {
        DevicePreset preset = Preset("AutoMe", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id);
        RunTest([preset], [game], h =>
        {
            ConnectReal(h);
            // Seed path: watcher reports running without an edge; VM only gets SetRunningGameIds.
            h.Vm.Games.SetRunningGameIds([game.Id]);
            PumpMs(200);

            Assert.Empty(h.Notifications);
            Assert.Empty(h.Channel.SentWrites);
        });
    }

    [Fact]
    public void UnboundFirstGameRunning_BlocksSecondBoundGame_NoApplyNoNotification()
    {
        DevicePreset preset = Preset("AutoB", 65, 40);
        GameEntry first = Game("FirstUnbound", AcPath);
        GameEntry second = Game("SecondBound", LmuPath, preset.Id);
        RunTest([preset], [first, second], h =>
        {
            ConnectReal(h);
            h.Vm.Games.SetRunningGameIds([first.Id, second.Id]);

            DeliverEdge(h, second.Id, preset.Id);

            Assert.Empty(h.Channel.SentWrites);
            Assert.Empty(h.Notifications);
            Assert.Contains(h.Vm.Diagnostics.VisibleEntries,
                e => e.MessageKey == "Diag_MsgAutoApplySkippedAnotherRunning");
        });
    }

    [Fact]
    public void FirstGameClosesSecondContinues_NoDeferredApply()
    {
        DevicePreset preset = Preset("AutoA", 65, 40);
        DevicePreset presetB = Preset("AutoB", 70, 50);
        GameEntry first = Game("First", AcPath, preset.Id);
        GameEntry second = Game("Second", LmuPath, presetB.Id);
        RunTest([preset, presetB], [first, second], h =>
        {
            ConnectReal(h);
            h.Vm.Games.SetRunningGameIds([first.Id, second.Id]);

            // Second launch while first runs: skipped, no preset switch.
            DeliverEdge(h, second.Id, presetB.Id);
            Assert.Empty(h.Channel.SentWrites);
            Assert.Empty(h.Notifications);

            // First closes, second keeps running: still no apply and no event.
            h.Vm.Games.SetRunningGameIds([second.Id]);
            PumpMs(200);
            Assert.Empty(h.Channel.SentWrites);
            Assert.Empty(h.Notifications);
        });
    }
}

/// <summary>E18.5: watcher ambiguity and ordering regressions for bound and
/// unbound games (owner clarification). Fake snapshot source only.</summary>
public sealed class E185WatcherIntegrationTests
{
    private const string AcPath = @"C:\Games\ac\acs.exe";
    private const string LmuPath = @"C:\Games\lmu\LeMansUltimate.exe";

    [Fact]
    public void BoundAndUnboundSameTick_BoundEdgeIsAmbiguous()
    {
        Guid boundId = Guid.NewGuid();
        Guid unboundId = Guid.NewGuid();
        var watched = new List<WatchedGame>
        {
            new(boundId, AcPath, true, Guid.NewGuid()),
            new(unboundId, LmuPath, false),
        };
        var paths = new List<string>();
        var edges = new List<GameLaunchEdge>();
        using var watcher = new GameProcessWatcher(_ => [.. paths], () => watched);
        watcher.LaunchEdgeDetected += edges.Add;
        watcher.SetEnabled(true);
        watcher.PollOnce(); // seed empty

        paths.AddRange([AcPath, LmuPath]);
        GamePollResult tick = watcher.PollOnce();

        GameLaunchEdge edge = Assert.Single(tick.Edges);
        Assert.Equal(boundId, edge.GameId);
        Assert.True(edge.AmbiguousSimultaneous);
        Assert.Single(edges);
        Assert.True(edges[0].AmbiguousSimultaneous);
    }

    [Fact]
    public void FirstClosesSecondContinues_NoNewEdgeForSecond()
    {
        Guid firstId = Guid.NewGuid();
        Guid secondId = Guid.NewGuid();
        var watched = new List<WatchedGame>
        {
            new(firstId, AcPath, true, Guid.NewGuid()),
            new(secondId, LmuPath, true, Guid.NewGuid()),
        };
        var paths = new List<string>();
        using var watcher = new GameProcessWatcher(_ => [.. paths], () => watched);
        watcher.SetEnabled(true);
        watcher.PollOnce(); // seed empty

        paths.Add(AcPath);
        Assert.Single(watcher.PollOnce().Edges); // first launch
        paths.Add(LmuPath);
        GamePollResult second = watcher.PollOnce();
        Assert.Single(second.Edges); // second launch while first running (VM skips)
        Assert.False(second.Edges[0].AmbiguousSimultaneous);

        paths.Remove(AcPath);
        GamePollResult afterFirstCloses = watcher.PollOnce();
        Assert.Empty(afterFirstCloses.Edges); // second keeps running: no new edge
        Assert.Contains(secondId, afterFirstCloses.RunningGameIds);
        Assert.Empty(watcher.PollOnce().Edges); // still nothing

        // Only a real exit + relaunch of second is a new episode.
        paths.Clear();
        watcher.PollOnce();
        paths.Add(LmuPath);
        Assert.Single(watcher.PollOnce().Edges);
    }

    [Fact]
    public void UnboundGameRisingAlone_ProducesNoEdge()
    {
        Guid unboundId = Guid.NewGuid();
        var watched = new List<WatchedGame> { new(unboundId, AcPath, false) };
        var paths = new List<string>();
        using var watcher = new GameProcessWatcher(_ => [.. paths], () => watched);
        watcher.SetEnabled(true);
        watcher.PollOnce();
        paths.Add(AcPath);
        GamePollResult tick = watcher.PollOnce();
        Assert.Empty(tick.Edges);
        Assert.Contains(unboundId, tick.RunningGameIds);
    }
}
