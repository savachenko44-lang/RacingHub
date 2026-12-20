using System.IO;
using System.Windows.Threading;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;

namespace RacingHub.App.Tests;

/// <summary>E18.3: automatic preset application on a watcher launch edge —
/// shared flow reuse, Power Limit always excluded, no dialogs/flush/Save,
/// every skip condition journaled, no queue/retry. Fake HID only.</summary>
[Collection("WpfSta")]
public sealed class E183AutoApplyTests
{
    public E183AutoApplyTests() => ProcessWriteLockout.ResetForTests();

    private sealed class Harness(FakeHidChannel channel, FFBeastSession session, MainViewModel vm, string dir)
    {
        public FakeHidChannel Channel { get; } = channel;
        public FFBeastSession Session { get; } = session;
        public MainViewModel Vm { get; } = vm;
        public string Dir { get; } = dir;
        public int ConfirmDialogs { get; set; }
        public int PowerLimitDialogs { get; set; }
    }

    private static GameEntry GameEntryOf(string name, string path, Guid? presetId = null)
        => new() { Id = Guid.NewGuid(), Name = name, ExecutablePath = path, PresetId = presetId };

    private static void RunOnSta(
        bool registered,
        IReadOnlyList<DevicePreset> seedPresets,
        IReadOnlyList<GameEntry> games,
        Action<Harness> body)
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubE183Tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var channel = new FakeHidChannel(registered);
            var session = new FFBeastSession(new FakeHidTransport(channel));
            var store = new PresetStore(Path.Combine(dir, "presets.json"));
            Assert.True(store.TrySaveAll(seedPresets, out string? error), error);
            try
            {
                var loc = new LocalizationService("en");
                var initial = new AppSettings { Language = "en", Games = [.. games] };
                var vm = TestVms.Create(
                    loc, "main", _ => { }, _ => { }, session, 15.0, _ => { },
                    presetStore: store, initialAppSettings: initial, saveGames: _ => true);
                var harness = new Harness(channel, session, vm, dir);
                vm.ConfirmationDialogOverride = (_, _, _, _) =>
                {
                    harness.ConfirmDialogs++;
                    return true;
                };
                vm.PresetPowerLimitDialogOverride = (_, _) =>
                {
                    harness.PowerLimitDialogs++;
                    return PresetPowerLimitChoice.Change;
                };
                body(harness);
            }
            finally
            {
                try { session.Dispose(); } catch { }
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        });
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

    private static void Connect(Harness h)
    {
        Assert.True(Task.Run(() => h.Session.Connect()).Result);
        PumpUntil(() => h.Vm.IsDeviceConnected, "device connected + snapshot applied");
        PumpMs(300);
    }

    private static DevicePreset TotalAndPower(string name, long total, long power)
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.TotalEffectStrength, total),
            new(FieldId.PowerLimit, power),
        ]);

    /// <summary>Delivers one launch edge and pumps until the handler task completes.</summary>
    private static void DeliverEdge(Harness h, Guid gameId, Guid? presetIdAtEdge, bool ambiguous = false)
    {
        Task handled = h.Vm.HandleGameLaunchEdgeAsync(gameId, presetIdAtEdge, ambiguous);
        PumpUntil(() => handled.IsCompleted, "auto-apply edge handled");
        Assert.Null(handled.Exception);
    }

    private static void AssertJournal(Harness h, string key)
        => Assert.Contains(h.Vm.Diagnostics.VisibleEntries, e => e.MessageKey == key);

    private static void EnableAndMarkRunning(Harness h, params Guid[] runningIds)
    {
        h.Vm.Settings.AutoApplyProfiles = true;
        h.Vm.Games.SetRunningGameIds(runningIds);
    }

    [Fact]
    public void Success_SingleWrite_PowerLimitExcluded_NoDialogsNoSave()
    {
        DevicePreset preset = TotalAndPower("AutoMe", total: 65, power: 40); // seed: Total 100, PL 50
        GameEntry game = GameEntryOf("Assetto", @"C:\Games\ac\acs.exe", preset.Id);
        RunOnSta(registered: true, [preset], [game], h =>
        {
            Connect(h);
            EnableAndMarkRunning(h, game.Id);

            DeliverEdge(h, game.Id, preset.Id);

            Assert.Equal(
                [(FieldId.TotalEffectStrength, 65)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
            Assert.Equal(50, h.Channel.Visible[(FieldId.PowerLimit, 0)]); // PL untouched
            Assert.Equal(0, h.Channel.SaveCount); // RAM only, no Save & Reboot
            Assert.Equal(0, h.ConfirmDialogs);
            Assert.Equal(0, h.PowerLimitDialogs);
            Assert.Equal("ok", h.Vm.Presets.StatusKind); // PL exclusion is not an error
            AssertJournal(h, "Diag_MsgAutoApplyStarted");
            AssertJournal(h, "Diag_MsgPresetAppliedWithoutPowerLimit");
            Assert.False(h.Vm.Presets.Items[0].IsActive); // PL still differs
        });
    }

    [Fact]
    public void AlreadyMatches_NoWrites()
    {
        // Seed values: TotalEffectStrength 100, PowerLimit 50.
        DevicePreset preset = TotalAndPower("SameAsSeed", total: 100, power: 50);
        GameEntry game = GameEntryOf("Assetto", @"C:\Games\ac\acs.exe", preset.Id);
        RunOnSta(registered: true, [preset], [game], h =>
        {
            Connect(h);
            EnableAndMarkRunning(h, game.Id);

            DeliverEdge(h, game.Id, preset.Id);

            Assert.Empty(h.Channel.SentWrites);
            Assert.Equal(0, h.Channel.SaveCount);
            AssertJournal(h, "Diag_MsgPresetAlreadyMatches");
        });
    }

    [Fact]
    public void Partial_SecondFieldIgnored_HonestStop_NoRetryNoPowerLimit()
    {
        DevicePreset preset = DevicePreset.Create(Guid.NewGuid(), "AutoPartial",
        [
            new(FieldId.TotalEffectStrength, 65),
            new(FieldId.StaticDampeningStrength, 5),
            new(FieldId.PowerLimit, 40),
        ]);
        GameEntry game = GameEntryOf("Assetto", @"C:\Games\ac\acs.exe", preset.Id);
        RunOnSta(registered: true, [preset], [game], h =>
        {
            try
            {
                Connect(h);
                EnableAndMarkRunning(h, game.Id);
                h.Channel.IgnoreWritesForField = FieldId.StaticDampeningStrength;

                DeliverEdge(h, game.Id, preset.Id);
                PumpMs(800); // settle window: no retry may follow

                Assert.Equal(
                    [(FieldId.TotalEffectStrength, 65), (FieldId.StaticDampeningStrength, 5)],
                    h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
                Assert.DoesNotContain(h.Channel.SentWrites, w => w.Field == FieldId.PowerLimit);
                Assert.Equal(50, h.Channel.Visible[(FieldId.PowerLimit, 0)]);
                Assert.Equal(0, h.Channel.SaveCount);
                AssertJournal(h, "Diag_MsgPresetPartial");
            }
            finally
            {
                ProcessWriteLockout.ResetForTests();
            }
        });
    }

    [Fact]
    public void Skip_Disabled_NoWrite()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = GameEntryOf("Assetto", @"C:\Games\ac\acs.exe", preset.Id);
        RunOnSta(registered: true, [preset], [game], h =>
        {
            Connect(h);
            h.Vm.Games.SetRunningGameIds([game.Id]);
            // AutoApplyProfiles stays false (default).
            DeliverEdge(h, game.Id, preset.Id);
            Assert.Empty(h.Channel.SentWrites);
            AssertJournal(h, "Diag_MsgAutoApplySkippedDisabled");
        });
    }

    [Fact]
    public void Skip_Ambiguous_NoWrite()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = GameEntryOf("Assetto", @"C:\Games\ac\acs.exe", preset.Id);
        RunOnSta(registered: true, [preset], [game], h =>
        {
            Connect(h);
            EnableAndMarkRunning(h, game.Id);
            DeliverEdge(h, game.Id, preset.Id, ambiguous: true);
            Assert.Empty(h.Channel.SentWrites);
            AssertJournal(h, "Diag_MsgAutoApplySkippedAmbiguous");
        });
    }

    [Fact]
    public void Skip_GameEnded_NoWrite()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = GameEntryOf("Assetto", @"C:\Games\ac\acs.exe", preset.Id);
        RunOnSta(registered: true, [preset], [game], h =>
        {
            Connect(h);
            h.Vm.Settings.AutoApplyProfiles = true;
            // Game not marked running: it ended before dispatch.
            DeliverEdge(h, game.Id, preset.Id);
            Assert.Empty(h.Channel.SentWrites);
            AssertJournal(h, "Diag_MsgAutoApplySkippedGameEnded");
        });
    }

    [Fact]
    public void Skip_StaleBinding_AndUnknownGame_NoWrite()
    {
        DevicePreset presetA = TotalAndPower("AutoA", 65, 40);
        DevicePreset presetB = TotalAndPower("AutoB", 70, 60);
        GameEntry game = GameEntryOf("Assetto", @"C:\Games\ac\acs.exe", presetA.Id);
        RunOnSta(registered: true, [presetA, presetB], [game], h =>
        {
            Connect(h);
            EnableAndMarkRunning(h, game.Id);

            // Edge captured presetB, row is bound to presetA now.
            DeliverEdge(h, game.Id, presetB.Id);
            Assert.Empty(h.Channel.SentWrites);
            AssertJournal(h, "Diag_MsgAutoApplySkippedStaleBinding");

            // Unknown game id entirely.
            DeliverEdge(h, Guid.NewGuid(), presetA.Id);
            Assert.Empty(h.Channel.SentWrites);
        });
    }

    [Fact]
    public void Skip_AnotherBoundGameRunning_NoWrite()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry first = GameEntryOf("Assetto", @"C:\Games\ac\acs.exe", preset.Id);
        GameEntry second = GameEntryOf("LMU", @"C:\Games\lmu\LeMansUltimate.exe", preset.Id);
        RunOnSta(registered: true, [preset], [first, second], h =>
        {
            Connect(h);
            EnableAndMarkRunning(h, first.Id, second.Id);

            DeliverEdge(h, first.Id, preset.Id);

            Assert.Empty(h.Channel.SentWrites);
            AssertJournal(h, "Diag_MsgAutoApplySkippedAnotherRunning");
        });
    }

    [Fact]
    public void Skip_PresetMissing_NoWrite()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        var danglingId = Guid.NewGuid();
        GameEntry game = GameEntryOf("Assetto", @"C:\Games\ac\acs.exe", danglingId);
        RunOnSta(registered: true, [preset], [game], h =>
        {
            Connect(h);
            EnableAndMarkRunning(h, game.Id);

            DeliverEdge(h, game.Id, danglingId);

            Assert.Empty(h.Channel.SentWrites);
            AssertJournal(h, "Diag_MsgAutoApplySkippedPresetMissing");
        });
    }

    [Fact]
    public void Skip_Disconnected_NoWrite()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = GameEntryOf("Assetto", @"C:\Games\ac\acs.exe", preset.Id);
        RunOnSta(registered: true, [preset], [game], h =>
        {
            // Never connected.
            EnableAndMarkRunning(h, game.Id);

            DeliverEdge(h, game.Id, preset.Id);

            Assert.Empty(h.Channel.SentWrites);
            AssertJournal(h, "Diag_MsgAutoApplySkippedDisconnected");
        });
    }

    [Fact]
    public void Skip_BusyWhileManualApplyInFlight_ManualCompletesUnchanged()
    {
        DevicePreset preset = TotalAndPower("ManualFirst", 65, 40);
        GameEntry game = GameEntryOf("Assetto", @"C:\Games\ac\acs.exe", preset.Id);
        RunOnSta(registered: true, [preset], [game], h =>
        {
            Connect(h);
            EnableAndMarkRunning(h, game.Id);
            h.Channel.SendDelay = TimeSpan.FromSeconds(2);

            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ApplyPresetCommand.Execute(null);
            PumpMs(600); // manual flow is inside its (delayed) write now

            Task handled = h.Vm.HandleGameLaunchEdgeAsync(game.Id, preset.Id, ambiguous: false);
            Assert.True(handled.IsCompleted); // sync skip, no queue
            AssertJournal(h, "Diag_MsgAutoApplySkippedBusy");

            h.Channel.SendDelay = TimeSpan.Zero;
            PumpUntil(() => h.Channel.SentWrites.Count == 2, "manual apply completes (Total + PL)");
            PumpMs(500);

            // Exactly the manual writes (incl. PowerLimit=40 via E4 Change);
            // the auto edge added nothing.
            Assert.Equal(
                [(FieldId.TotalEffectStrength, 65), (FieldId.PowerLimit, 40)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
        });
    }

    [Fact]
    public void Skip_PendingEdits_NoFlushNoWrite()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = GameEntryOf("Assetto", @"C:\Games\ac\acs.exe", preset.Id);
        RunOnSta(registered: true, [preset], [game], h =>
        {
            Connect(h);
            EnableAndMarkRunning(h, game.Id);

            h.Vm.Effects.TotalEffect = 33; // queued edit, debounce not elapsed
            Task handled = h.Vm.HandleGameLaunchEdgeAsync(game.Id, preset.Id, ambiguous: false);

            Assert.True(handled.IsCompleted);
            // Not flushed by the auto path: nothing sent, device still at seed.
            Assert.Empty(h.Channel.SentWrites);
            Assert.Equal(100, h.Channel.Visible[(FieldId.TotalEffectStrength, 0)]);
            AssertJournal(h, "Diag_MsgAutoApplySkippedPendingEdits");
        });
    }

    [Fact]
    public void Skip_AfterTerminalFailureLockout_NoWrite()
    {
        DevicePreset preset = DevicePreset.Create(Guid.NewGuid(), "LatchMe",
        [
            new(FieldId.TotalEffectStrength, 65),
            new(FieldId.StaticDampeningStrength, 5),
            new(FieldId.PowerLimit, 40),
        ]);
        GameEntry game = GameEntryOf("Assetto", @"C:\Games\ac\acs.exe", preset.Id);
        RunOnSta(registered: true, [preset], [game], h =>
        {
            try
            {
                Connect(h);
                EnableAndMarkRunning(h, game.Id);
                h.Channel.IgnoreWritesForField = FieldId.StaticDampeningStrength;

                // Manual terminal failure latches the process lockout.
                h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
                h.Vm.ApplyPresetCommand.Execute(null);
                PumpUntil(() => h.Vm.Presets.StatusText.Contains("Partially applied"), "manual partial + lockout");
                PumpMs(500);

                h.Channel.IgnoreWritesForField = null;
                h.Channel.SentWrites.Clear();
                DeliverEdge(h, game.Id, preset.Id);

                Assert.Empty(h.Channel.SentWrites);
                AssertJournal(h, "Diag_MsgAutoApplySkippedLockout");
            }
            finally
            {
                ProcessWriteLockout.ResetForTests();
            }
        });
    }

    [Fact]
    public void DisconnectBeforeDispatch_Skips_ThenReconnectEdgeApplies()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = GameEntryOf("Assetto", @"C:\Games\ac\acs.exe", preset.Id);
        RunOnSta(registered: true, [preset], [game], h =>
        {
            Connect(h);
            EnableAndMarkRunning(h, game.Id);

            h.Channel.RaiseDisconnected();
            PumpUntil(() => !h.Vm.IsDeviceConnected, "disconnected state propagated");

            DeliverEdge(h, game.Id, preset.Id);
            Assert.Empty(h.Channel.SentWrites);
            AssertJournal(h, "Diag_MsgAutoApplySkippedDisconnected");

            // Reconnect under a new generation; a fresh edge applies normally.
            h.Channel.ReconnectAsNewGeneration();
            Assert.True(Task.Run(() => h.Session.Connect()).Result);
            PumpUntil(() => h.Vm.IsDeviceConnected, "reconnected");
            PumpMs(300);

            DeliverEdge(h, game.Id, preset.Id);
            Assert.Equal(
                [(FieldId.TotalEffectStrength, 65)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
        });
    }
}
