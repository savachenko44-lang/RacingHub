using System.IO;
using System.Linq;
using System.Windows.Threading;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Transport;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using FFBeast.Core.Settings;

namespace RacingHub.App.Tests;

/// <summary>E17.4: preset-delete cascade, partial result, restart state, delete-game
/// rollback and identity/inheritance regressions. All file scenarios use isolated
/// temp profiles; no real device/settings files are touched.</summary>
[Collection("WpfSta")]
public sealed class E17CascadeTests
{
    private sealed class Harness : IDisposable
    {
        public string Dir { get; }
        public PresetStore Store { get; }
        public string SettingsPath { get; }
        public string Language { get; }
        public MainViewModel Vm { get; }
        public List<IReadOnlyList<GameEntry>> SettingsWrites { get; } = [];
        public int SettingsWriteCount { get; private set; }
        public bool SettingsSaveOk { get; set; } = true;
        public bool ConfirmResult { get; set; } = true;
        public List<(string Title, string Message)> Confirmations { get; } = [];
        public FakeHidChannel? Channel { get; }
        public FFBeastSession? Session { get; }

        private Harness(
            string dir,
            PresetStore store,
            string settingsPath,
            string language,
            MainViewModel vm,
            FakeHidChannel? channel,
            FFBeastSession? session)
        {
            Dir = dir;
            Store = store;
            SettingsPath = settingsPath;
            Language = language;
            Vm = vm;
            Channel = channel;
            Session = session;
        }

        public static Harness Create(
            string language,
            IReadOnlyList<DevicePreset> presets,
            IReadOnlyList<GameEntry> games,
            bool connect = true,
            bool settingsSaveOk = true)
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubE174-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);

            var store = new PresetStore(Path.Combine(dir, "presets.json"));
            Assert.True(store.TrySaveAll(presets, out string? presetError), presetError);

            string settingsPath = Path.Combine(dir, "settings.json");
            var initialSettings = new AppSettings { Language = language, Games = [.. games] };
            Assert.True(AppSettingsStore.TrySave(initialSettings, settingsPath, out string? settingsError, out _), settingsError);

            FakeHidChannel? channel = connect ? new FakeHidChannel(true) : null;
            FFBeastSession? session = channel is null ? null : new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService(language);
            Harness? harness = null;

            var vm = TestVms.Create(
                loc,
                "presets",
                _ => { },
                _ => { },
                session,
                15.0,
                _ => { },
                presetStore: store,
                initialAppSettings: initialSettings,
                saveGames: games =>
                {
                    harness!.SettingsWrites.Add([.. games]);
                    harness!.SettingsWriteCount++;
                    if (!harness!.SettingsSaveOk)
                    {
                        return false;
                    }

                    var settings = new AppSettings { Language = harness!.Language, Games = [.. games] };
                    return AppSettingsStore.TrySave(settings, harness!.SettingsPath, out _, out _);
                });

            harness = new Harness(dir, store, settingsPath, language, vm, channel, session)
            {
                SettingsSaveOk = settingsSaveOk,
            };

            vm.ConfirmationDialogOverride = (title, message, _, _) =>
            {
                harness.Confirmations.Add((title, message));
                return harness.ConfirmResult;
            };

            if (session is not null)
            {
                Assert.True(Task.Run(() => session.Connect()).Result);
                PumpUntil(() => vm.IsDeviceConnected, "device connected");
                PumpMs(150);
            }

            return harness;
        }

        public void Dispose()
        {
            try { Session?.Dispose(); } catch { }
            try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
        }
    }

    private static DevicePreset FullPreset(string name, long total = 65, long power = 50)
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.MotionRange, 540),
            new(FieldId.TotalEffectStrength, total),
            new(FieldId.IntegratedSpringStrength, 0),
            new(FieldId.StaticDampeningStrength, 2),
            new(FieldId.DynamicDampeningStrength, 12),
            new(FieldId.SoftStopRange, 10),
            new(FieldId.SoftStopStrength, 100),
            new(FieldId.SoftStopDampeningStrength, 0),
            new(FieldId.DirectXSpringStrength, 0),
            new(FieldId.DirectXConstantStrength, 100),
            new(FieldId.DirectXPeriodicStrength, 30),
            new(FieldId.DirectXConstantDirection, -1),
            new(FieldId.PowerLimit, power),
        ]);

    private static GameEntry Game(string name, string path, Guid? presetId = null)
        => new() { Id = Guid.NewGuid(), Name = name, ExecutablePath = path, PresetId = presetId };

    private static GameListItemViewModel Game(MainViewModel vm, string name)
        => vm.Games.Items.Single(i => i.Name == name);

    private static PresetListItemViewModel Preset(MainViewModel vm, string name)
        => vm.Presets.Items.Single(p => p.Name == name);

    private static List<GameEntry> ReadSettingsGames(string path)
    {
        AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);
        Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
        return loaded.Settings.Games;
    }

    private static List<DevicePreset> ReadPresets(string path)
    {
        PresetStore.LoadResult loaded = new PresetStore(path).Load();
        Assert.False(loaded.Failed);
        return loaded.Presets.ToList();
    }

    private static bool HasJournal(MainViewModel vm, string key)
        => vm.Diagnostics.VisibleEntries.Any(e => e.MessageKey == key);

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

    private static void PumpUntil(Func<bool> condition, string what, int timeoutMs = 8000)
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

    private static GameEntry[] CascadeGames(Guid p1, Guid p2)
        =>
        [
            Game("G1", @"C:\Games\g1.exe", p1),
            Game("G2", @"C:\Games\g2.exe", p1),
            Game("G3", @"C:\Games\g3.exe", p1),
            Game("G4", @"C:\Games\g4.exe", p1),
            Game("G5", @"C:\Games\g5.exe", p1),
            Game("G6", @"C:\Games\g6.exe", p2),
        ];

    [Theory]
    [InlineData("ru")]
    [InlineData("en")]
    public void DeleteBoundPreset_ConfirmationListsGames_Shortens_And_ClearsBindings(string language)
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            using Harness h = Harness.Create(language, [p1, p2], CascadeGames(p1.Id, p2.Id));

            int writesBefore = h.Channel!.SentWrites.Count;
            h.Vm.DeletePresetCommand.Execute(Preset(h.Vm, "P1"));

            Assert.Single(h.Confirmations);
            string message = h.Confirmations[0].Message;
            Assert.Contains("P1", message, StringComparison.Ordinal);
            Assert.Contains("G1", message, StringComparison.Ordinal);
            Assert.Contains("G2", message, StringComparison.Ordinal);
            Assert.Contains("G3", message, StringComparison.Ordinal);
            Assert.Contains(language == "ru" ? "и ещё 2" : "and 2 more", message, StringComparison.Ordinal);
            Assert.DoesNotContain("G4", message, StringComparison.Ordinal);
            Assert.DoesNotContain("G5", message, StringComparison.Ordinal);

            Assert.DoesNotContain(ReadPresets(h.Store.FilePath), p => p.Id == p1.Id);
            Assert.Contains(ReadPresets(h.Store.FilePath), p => p.Id == p2.Id);

            Assert.Equal(1, h.SettingsWriteCount);
            GameListItemViewModel g1 = Game(h.Vm, "G1");
            Assert.Null(g1.PresetId);
            Assert.Null(Game(h.Vm, "G5").PresetId);
            Assert.Equal(p2.Id, Game(h.Vm, "G6").PresetId);

            IReadOnlyList<GameEntry> saved = h.SettingsWrites.Single();
            Assert.Null(saved.Single(g => g.Id == g1.Id).PresetId);
            Assert.Equal(p2.Id, saved.Single(g => g.Name == "G6").PresetId);

            List<GameEntry> onDisk = ReadSettingsGames(h.SettingsPath);
            Assert.Null(onDisk.Single(g => g.Name == "G1").PresetId);
            Assert.Equal(p2.Id, onDisk.Single(g => g.Name == "G6").PresetId);

            Assert.True(HasJournal(h.Vm, "Diag_MsgPresetDeleted"));
            Assert.False(HasJournal(h.Vm, "Diag_MsgPresetDeletePartial"));
            Assert.Equal(string.Empty, h.Vm.Presets.StatusText);
            Assert.Equal(string.Empty, h.Vm.Games.StatusText);
            Assert.Equal(writesBefore, h.Channel!.SentWrites.Count);
        });
    }

    [Fact]
    public void DeleteBoundPreset_PresetsSaveFailure_KeepsBindings_AndDoesNotWriteSettings()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            using Harness h = Harness.Create("en", [p1, p2], CascadeGames(p1.Id, p2.Id));

            // External conflict: the next presets.json save must be rejected,
            // reloaded and must not touch settings.json.
            DevicePreset extra = FullPreset("Extra");
            Assert.True(new PresetStore(h.Store.FilePath).TrySaveAll(
                [p1, p2, extra],
                out string? conflictError),
                conflictError);

            int writesBefore = h.Channel!.SentWrites.Count;
            h.Vm.DeletePresetCommand.Execute(Preset(h.Vm, "P1"));

            Assert.Single(h.Confirmations);
            Assert.Empty(h.SettingsWrites);
            Assert.Equal(0, h.SettingsWriteCount);

            List<GameEntry> onDisk = ReadSettingsGames(h.SettingsPath);
            Assert.Equal(p1.Id, onDisk.Single(g => g.Name == "G1").PresetId);
            Assert.Equal(p1.Id, onDisk.Single(g => g.Name == "G5").PresetId);
            Assert.Equal(p2.Id, onDisk.Single(g => g.Name == "G6").PresetId);

            Assert.Equal(p1.Id, Game(h.Vm, "G1").PresetId);
            Assert.Equal(p1.Id, Game(h.Vm, "G5").PresetId);
            Assert.Contains(h.Vm.Presets.Items, p => p.Id == p1.Id);
            Assert.True(HasJournal(h.Vm, "Diag_MsgPresetExternalChangeReloaded"));
            Assert.False(HasJournal(h.Vm, "Diag_MsgPresetDeletePartial"));
            Assert.Equal(writesBefore, h.Channel!.SentWrites.Count);
        });
    }

    [Theory]
    [InlineData("ru")]
    [InlineData("en")]
    public void DeleteBoundPreset_SettingsSaveFailure_PartialJournal_KeepsMemoryAndFileBindings(string language)
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            using Harness h = Harness.Create(language, [p1, p2], CascadeGames(p1.Id, p2.Id), settingsSaveOk: false);

            int writesBefore = h.Channel!.SentWrites.Count;
            h.Vm.DeletePresetCommand.Execute(Preset(h.Vm, "P1"));

            Assert.Single(h.Confirmations);
            // Preset deletion succeeded; the settings cleanup failed.
            Assert.DoesNotContain(ReadPresets(h.Store.FilePath), p => p.Id == p1.Id);

            // The settings write was attempted once, but the file still has the
            // old bindings; in-memory entries must also remain unchanged.
            Assert.Equal(1, h.SettingsWriteCount);
            List<GameEntry> onDisk = ReadSettingsGames(h.SettingsPath);
            Assert.Equal(p1.Id, onDisk.Single(g => g.Name == "G1").PresetId);
            Assert.Equal(p1.Id, onDisk.Single(g => g.Name == "G5").PresetId);
            Assert.Equal(p2.Id, onDisk.Single(g => g.Name == "G6").PresetId);

            Assert.Equal(p1.Id, Game(h.Vm, "G1").PresetId);
            Assert.Equal(p1.Id, Game(h.Vm, "G5").PresetId);
            Assert.Equal(p2.Id, Game(h.Vm, "G6").PresetId);

            Assert.True(HasJournal(h.Vm, "Diag_MsgPresetDeleted"));
            Assert.True(HasJournal(h.Vm, "Diag_MsgPresetDeletePartial"));
            Assert.Equal(string.Empty, h.Vm.Presets.StatusText);
            Assert.Equal(string.Empty, h.Vm.Games.StatusText);
            Assert.Single(h.Confirmations);

            string notFound = language == "ru" ? "Пресет не найден" : "Preset not found";
            Assert.Contains(notFound, Game(h.Vm, "G1").StateText, StringComparison.Ordinal);
            Assert.Contains(notFound, Game(h.Vm, "G5").StateText, StringComparison.Ordinal);
            Assert.Equal(writesBefore, h.Channel!.SentWrites.Count);
        });
    }

    [Theory]
    [InlineData("ru")]
    [InlineData("en")]
    public void DeleteBoundPreset_AfterPartial_Restart_FailClosed_AndManualUnbind(string language)
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            using Harness h = Harness.Create(language, [p1, p2], CascadeGames(p1.Id, p2.Id), settingsSaveOk: false);
            h.Vm.DeletePresetCommand.Execute(Preset(h.Vm, "P1"));
            Assert.True(HasJournal(h.Vm, "Diag_MsgPresetDeletePartial"));

            // Simulate the process restart with the intermediate file state:
            // presets.json lacks P1, settings.json still has the dangling bindings.
            var restartStore = new PresetStore(h.Store.FilePath);
            AppSettingsLoadResult loadedSettings = AppSettingsStore.LoadWithRecovery(h.SettingsPath);
            Assert.Equal(AppSettingsLoadStatus.Ok, loadedSettings.Status);
            var restartWrites = new List<IReadOnlyList<GameEntry>>();
            MainViewModel restart = TestVms.Create(
                new LocalizationService(language),
                "presets",
                _ => { },
                _ => { },
                session: null,
                15.0,
                _ => { },
                presetStore: restartStore,
                initialAppSettings: loadedSettings.Settings,
                saveGames: games =>
                {
                    restartWrites.Add([.. games]);
                    var settings = new AppSettings { Language = language, Games = [.. games] };
                    return AppSettingsStore.TrySave(settings, h.SettingsPath, out _, out _);
                });

            Assert.Empty(restartWrites); // no startup save/cleanup/restore
            Assert.DoesNotContain(restart.Presets.Items, p => p.Id == p1.Id);
            Assert.Equal(p1.Id, Game(restart, "G1").PresetId);
            Assert.Equal(p1.Id, Game(restart, "G5").PresetId);
            string notFound = language == "ru" ? "Пресет не найден" : "Preset not found";
            Assert.Contains(notFound, Game(restart, "G1").StateText, StringComparison.Ordinal);
            Assert.Contains(notFound, Game(restart, "G5").StateText, StringComparison.Ordinal);

            // Manual resolution only: unbind one game and verify the single
            // settings write removes just that dangling binding.
            restart.Games.UnbindGame(Game(restart, "G1"));
            Assert.Single(restartWrites);
            List<GameEntry> onDisk = ReadSettingsGames(h.SettingsPath);
            Assert.Null(onDisk.Single(g => g.Name == "G1").PresetId);
            Assert.Equal(p1.Id, onDisk.Single(g => g.Name == "G5").PresetId);
            Assert.Equal(p2.Id, onDisk.Single(g => g.Name == "G6").PresetId);
        });
    }

    [Fact]
    public void GamesSave_Failure_DoesNotCommitCandidate_OrPoisonNextSave()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            using Harness h = Harness.Create("en", [p1, p2],
            [
                Game("G1", @"C:\Games\g1.exe"),
                Game("G2", @"C:\Games\g2.exe"),
            ]);

            h.SettingsSaveOk = false;
            Assert.Equal(GameBindingOutcome.Failed, h.Vm.Games.BindGameToPreset(Game(h.Vm, "G1"), p1.Id, "P1"));
            Assert.Null(Game(h.Vm, "G1").PresetId);
            Assert.Null(ReadSettingsGames(h.SettingsPath).Single(g => g.Name == "G1").PresetId);

            h.SettingsSaveOk = true;
            Assert.Equal(GameBindingOutcome.Saved, h.Vm.Games.BindGameToPreset(Game(h.Vm, "G2"), p2.Id, "P2"));
            Assert.Equal(p2.Id, Game(h.Vm, "G2").PresetId);
            Assert.Null(Game(h.Vm, "G1").PresetId);

            List<GameEntry> onDisk = ReadSettingsGames(h.SettingsPath);
            Assert.Equal(p2.Id, onDisk.Single(g => g.Name == "G2").PresetId);
            Assert.Null(onDisk.Single(g => g.Name == "G1").PresetId);
            Assert.Equal(2, h.SettingsWriteCount);
        });
    }

    [Fact]
    public void DeleteBoundPreset_Cancelled_KeepsPresetBindings_AndWritesNothing()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            using Harness h = Harness.Create("en", [p1, p2], CascadeGames(p1.Id, p2.Id));

            int writesBefore = h.Channel!.SentWrites.Count;
            h.ConfirmResult = false;
            h.Vm.DeletePresetCommand.Execute(Preset(h.Vm, "P1"));

            Assert.Single(h.Confirmations);
            Assert.Contains(h.Vm.Presets.Items, p => p.Id == p1.Id);
            Assert.Equal(p1.Id, Game(h.Vm, "G1").PresetId);
            Assert.Equal(p1.Id, Game(h.Vm, "G5").PresetId);
            Assert.Empty(h.SettingsWrites);
            Assert.Equal(0, h.SettingsWriteCount);
            Assert.False(HasJournal(h.Vm, "Diag_MsgPresetDeletePartial"));
            Assert.Equal(writesBefore, h.Channel!.SentWrites.Count);
        });
    }

    [Fact]
    public void DeleteUnboundPreset_UsesGenericMessage_AndDoesNotWriteSettings()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            GameEntry g1 = Game("G1", @"C:\Games\g1.exe", p2.Id);
            using Harness h = Harness.Create("en", [p1, p2], [g1]);

            h.Vm.DeletePresetCommand.Execute(Preset(h.Vm, "P1"));

            Assert.Single(h.Confirmations);
            Assert.DoesNotContain("is bound to these games", h.Confirmations[0].Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("привязан к играм", h.Confirmations[0].Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(ReadPresets(h.Store.FilePath), p => p.Id == p1.Id);
            Assert.Empty(h.SettingsWrites);
            Assert.Equal(0, h.SettingsWriteCount);
            List<GameEntry> onDisk = ReadSettingsGames(h.SettingsPath);
            Assert.Equal(p2.Id, onDisk.Single(g => g.Name == "G1").PresetId);
            Assert.False(HasJournal(h.Vm, "Diag_MsgPresetDeletePartial"));
        });
    }

    [Fact]
    public void DeleteGame_Bound_SavesOnce_RemovesGameAndBinding_KeepsOtherBindings()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            using Harness h = Harness.Create("en", [p1, p2],
            [
                Game("G1", @"C:\Games\g1.exe", p1.Id),
                Game("G2", @"C:\Games\g2.exe", p2.Id),
                Game("G3", @"C:\Games\g3.exe"),
            ]);

            int writesBefore = h.Channel!.SentWrites.Count;
            h.Vm.Games.DeleteGameCommand.Execute(Game(h.Vm, "G1"));

            Assert.Single(h.Confirmations);
            Assert.Contains("G1", h.Confirmations[0].Message, StringComparison.Ordinal);
            Assert.Contains("P1", h.Confirmations[0].Message, StringComparison.Ordinal);

            Assert.Equal(1, h.SettingsWriteCount);
            Assert.DoesNotContain(h.SettingsWrites.Single(), g => g.Name == "G1");
            List<GameEntry> onDisk = ReadSettingsGames(h.SettingsPath);
            Assert.DoesNotContain(onDisk, g => g.Name == "G1");
            Assert.Equal(p2.Id, onDisk.Single(g => g.Name == "G2").PresetId);
            Assert.Null(onDisk.Single(g => g.Name == "G3").PresetId);
            Assert.Contains(h.Vm.Presets.Items, p => p.Id == p1.Id);
            Assert.Contains(h.Vm.Presets.Items, p => p.Id == p2.Id);
            Assert.Equal(string.Empty, h.Vm.Games.StatusText);
            Assert.Equal(writesBefore, h.Channel!.SentWrites.Count);
        });
    }

    [Fact]
    public void DeleteGame_SaveFailure_KeepsGameAndBinding_AndShowsError()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            using Harness h = Harness.Create("en", [p1], [Game("G1", @"C:\Games\g1.exe", p1.Id)], settingsSaveOk: false);

            int writesBefore = h.Channel!.SentWrites.Count;
            h.Vm.Games.DeleteGameCommand.Execute(Game(h.Vm, "G1"));

            Assert.Single(h.Confirmations);
            Assert.Equal(1, h.SettingsWriteCount);
            Assert.Equal(p1.Id, Game(h.Vm, "G1").PresetId);
            Assert.Single(h.Vm.Games.Items);
            Assert.Equal("error", h.Vm.Games.StatusKind);
            Assert.False(HasJournal(h.Vm, "Diag_MsgPresetDeletePartial"));
            Assert.Equal(p1.Id, ReadSettingsGames(h.SettingsPath).Single(g => g.Name == "G1").PresetId);
            Assert.Equal(writesBefore, h.Channel!.SentWrites.Count);
        });
    }

    [Fact]
    public void EditGame_ChangeExe_Bound_KeepsBinding_WithoutConfirmation()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            using Harness h = Harness.Create("en", [p1], [Game("G1", @"C:\Games\old.exe", p1.Id)]);

            int writesBefore = h.Channel!.SentWrites.Count;
            GameListItemViewModel item = Game(h.Vm, "G1");
            h.Vm.Games.BeginEditGameCommand.Execute(item);
            item.EditPath = @"D:\Games\new.exe";
            h.Vm.Games.SaveEditGameCommand.Execute(item);

            Assert.Empty(h.Confirmations);
            Assert.Equal(@"D:\Games\new.exe", Game(h.Vm, "G1").ExecutablePath);
            Assert.Equal(p1.Id, Game(h.Vm, "G1").PresetId);
            Assert.Equal(1, h.SettingsWriteCount);
            Assert.Equal(p1.Id, ReadSettingsGames(h.SettingsPath).Single(g => g.Name == "G1").PresetId);
            Assert.Equal(writesBefore, h.Channel!.SentWrites.Count);
        });
    }

    [Fact]
    public void RenamePreset_KeepsIdAndBindings_AndDoesNotWriteSettings()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            using Harness h = Harness.Create("en", [p1, p2], [Game("G1", @"C:\Games\g1.exe", p1.Id)]);

            h.Vm.PresetNameDialogOverride = (_, _, _, _) => "P1 Renamed";
            int writesBefore = h.Channel!.SentWrites.Count;
            h.Vm.RenamePresetCommand.Execute(Preset(h.Vm, "P1"));

            PresetListItemViewModel renamed = Preset(h.Vm, "P1 Renamed");
            Assert.Equal(p1.Id, renamed.Id);
            Assert.Equal(p1.Id, Game(h.Vm, "G1").PresetId);
            Assert.Contains("P1 Renamed", Game(h.Vm, "G1").StateText, StringComparison.Ordinal);
            Assert.Empty(h.SettingsWrites);
            Assert.Equal(0, h.SettingsWriteCount);
            Assert.Contains(ReadPresets(h.Store.FilePath), p => p.Id == p1.Id && p.Name == "P1 Renamed");
            Assert.Equal(writesBefore, h.Channel!.SentWrites.Count);
        });
    }

    [Fact]
    public void UpdatePreset_KeepsIdAndBindings_AndDoesNotWriteSettings()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            using Harness h = Harness.Create("en", [p1, p2], [Game("G1", @"C:\Games\g1.exe", p1.Id)]);

            h.Vm.Presets.SelectedItem = Preset(h.Vm, "P1");
            int writesBefore = h.Channel!.SentWrites.Count;
            h.Vm.UpdatePresetCommand.Execute(null);
            PumpUntil(() => HasJournal(h.Vm, "Diag_MsgPresetUpdated"), "preset update journal");

            PresetListItemViewModel updated = Preset(h.Vm, "P1");
            Assert.Equal(p1.Id, updated.Id);
            Assert.Equal(p1.Id, Game(h.Vm, "G1").PresetId);
            Assert.Empty(h.SettingsWrites);
            Assert.Equal(0, h.SettingsWriteCount);
            Assert.Contains(ReadPresets(h.Store.FilePath), p => p.Id == p1.Id);
            Assert.Equal(writesBefore, h.Channel!.SentWrites.Count);
        });
    }

    [Fact]
    public void DuplicateAndImport_Preset_DoNotInheritBindings()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            using Harness h = Harness.Create("en", [p1], [Game("G1", @"C:\Games\g1.exe", p1.Id)]);

            h.Vm.PresetNameDialogOverride = (_, initial, _, _) => initial;
            h.Vm.DuplicatePresetCommand.Execute(Preset(h.Vm, "P1"));
            PresetListItemViewModel copy = h.Vm.Presets.Items.Single(p => p.Id != p1.Id);
            Assert.NotEqual(p1.Id, copy.Id);
            Assert.False(copy.HasBoundGames);
            Assert.Equal(p1.Id, Game(h.Vm, "G1").PresetId);

            string importPath = Path.Combine(h.Dir, "import.json");
            Assert.True(h.Store.TryWritePresetFile(importPath, FullPreset("Imported"), out string? importError), importError);
            h.Vm.ImportFileDialogOverride = () => importPath;
            h.Vm.ImportPresetCommand.Execute(null);
            PresetListItemViewModel imported = h.Vm.Presets.Items.Single(p => p.Name == "Imported");
            Assert.NotEqual(p1.Id, imported.Id);
            Assert.False(imported.HasBoundGames);
            Assert.Equal(p1.Id, Game(h.Vm, "G1").PresetId);
            Assert.Empty(h.SettingsWrites);
        });
    }
}