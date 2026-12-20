using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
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

/// <summary>E21.1 integration tests: D-01 consent persistence through the
/// production App save core and a temporary settings file; D-02/D-03 startup
/// recovery outcome mapping and real WPF dialog close semantics; D-04
/// fail-closed auto-apply blocks (dialogs / pending deferred). No App instance,
/// no real profile, fake HID only.</summary>
[Collection("WpfSta")]
public sealed class E211IntegrationTests
{
    public E211IntegrationTests() => ProcessWriteLockout.ResetForTests();

    // ---------------- D-01: production consent save core ----------------

    private static string NewTempDir()
        => Path.Combine(Path.GetTempPath(), "RacingHubE211-" + Guid.NewGuid().ToString("N"));

    private static void DeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup only.
        }
    }

    private static GameEntry Entry(string name, Guid? presetId = null, Guid? consentPresetId = null, long? consentValue = null)
        => new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            ExecutablePath = $@"C:\Games\{name}\{name}.exe",
            PresetId = presetId,
            PowerLimitConsentPresetId = consentPresetId,
            PowerLimitConsentValue = consentValue,
        };

    private static bool SaveGames(
        AppSettings settings,
        object gate,
        string path,
        IReadOnlyList<GameEntry> games,
        out string? error,
        out IReadOnlyList<string> warnings)
        => App.TrySaveGamesWithConsentCore(
            settings,
            gate,
            () => false,
            () => { },
            games,
            s =>
            {
                bool ok = AppSettingsStore.TrySave(s, path, out string? saveError, out IReadOnlyList<string> saveWarnings);
                return new SettingsSaveResult(ok, saveError, saveWarnings);
            },
            out error,
            out warnings);

    [Fact]
    public void ConsentCore_FirstBindingWithConsent_PersistsAndSurvivesReload()
    {
        string dir = NewTempDir();
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            GameEntry original = Entry("GameA");
            var settings = new AppSettings { Language = "ru", Games = [original] };
            Assert.True(AppSettingsStore.TrySave(settings, path, out _, out _));

            Guid presetId = Guid.NewGuid();
            GameEntry candidate = Entry("GameA", presetId, presetId, 40);
            candidate.Id = original.Id;

            Assert.True(SaveGames(settings, new object(), path, [candidate], out string? error, out _), error);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            GameEntry saved = Assert.Single(loaded.Settings.Games);
            Assert.Equal(presetId, saved.PresetId);
            Assert.Equal(presetId, saved.PowerLimitConsentPresetId);
            Assert.Equal(40, saved.PowerLimitConsentValue);
            Assert.Contains("\"PowerLimitConsentValue\": 40", File.ReadAllText(path));
        }
        finally
        {
            DeleteDir(dir);
        }
    }

    [Fact]
    public void ConsentCore_RebindWithNewConsent_PreservesNewConsentInFile()
    {
        string dir = NewTempDir();
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            Guid oldPreset = Guid.NewGuid();
            Guid newPreset = Guid.NewGuid();
            GameEntry original = Entry("GameA", oldPreset, oldPreset, 30);
            var settings = new AppSettings { Language = "ru", Games = [original] };
            Assert.True(AppSettingsStore.TrySave(settings, path, out _, out _));

            GameEntry candidate = Entry("GameA", newPreset, newPreset, 55);
            candidate.Id = original.Id;

            Assert.True(SaveGames(settings, new object(), path, [candidate], out string? error, out _), error);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);
            GameEntry saved = Assert.Single(loaded.Settings.Games);
            Assert.Equal(newPreset, saved.PresetId);
            Assert.Equal(newPreset, saved.PowerLimitConsentPresetId);
            Assert.Equal(55, saved.PowerLimitConsentValue);
        }
        finally
        {
            DeleteDir(dir);
        }
    }

    [Fact]
    public void ConsentCore_RebindWithoutConsent_ClearsOldConsentInFile()
    {
        string dir = NewTempDir();
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            Guid oldPreset = Guid.NewGuid();
            Guid newPreset = Guid.NewGuid();
            GameEntry original = Entry("GameA", oldPreset, oldPreset, 30);
            var settings = new AppSettings { Language = "ru", Games = [original] };
            Assert.True(AppSettingsStore.TrySave(settings, path, out _, out _));

            GameEntry candidate = Entry("GameA", newPreset);
            candidate.Id = original.Id;

            Assert.True(SaveGames(settings, new object(), path, [candidate], out string? error, out _), error);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);
            GameEntry saved = Assert.Single(loaded.Settings.Games);
            Assert.Equal(newPreset, saved.PresetId);
            Assert.Null(saved.PowerLimitConsentPresetId);
            Assert.Null(saved.PowerLimitConsentValue);
        }
        finally
        {
            DeleteDir(dir);
        }
    }

    [Fact]
    public void ConsentCore_UnchangedBinding_KeepsAndUpdatesConsent()
    {
        string dir = NewTempDir();
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            Guid presetId = Guid.NewGuid();
            GameEntry original = Entry("GameA", presetId, presetId, 30);
            var settings = new AppSettings { Language = "ru", Games = [original] };
            Assert.True(AppSettingsStore.TrySave(settings, path, out _, out _));

            // Manage-permission flow: same binding, new value granted.
            GameEntry candidate = Entry("GameA", presetId, presetId, 70);
            candidate.Id = original.Id;
            Assert.True(SaveGames(settings, new object(), path, [candidate], out string? error, out _), error);

            GameEntry saved = Assert.Single(AppSettingsStore.LoadWithRecovery(path).Settings.Games);
            Assert.Equal(presetId, saved.PowerLimitConsentPresetId);
            Assert.Equal(70, saved.PowerLimitConsentValue);
        }
        finally
        {
            DeleteDir(dir);
        }
    }

    [Fact]
    public void ConsentCore_StaleConsentForDifferentPreset_RejectedBeforeMutation()
    {
        string dir = NewTempDir();
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            Guid preset1 = Guid.NewGuid();
            Guid preset2 = Guid.NewGuid();
            GameEntry original = Entry("GameA", preset1, preset1, 30);
            var settings = new AppSettings { Language = "ru", Games = [original] };
            Assert.True(AppSettingsStore.TrySave(settings, path, out _, out _));
            string before = File.ReadAllText(path);

            // Rebind to preset2 while carrying preset1's consent must never persist.
            GameEntry candidate = Entry("GameA", preset2, preset1, 30);
            candidate.Id = original.Id;
            Assert.False(SaveGames(settings, new object(), path, [candidate], out string? error, out _));
            Assert.Equal("invalid", error);
            Assert.Equal(before, File.ReadAllText(path));
            Assert.Equal(preset1, Assert.Single(settings.Games).PresetId);
            Assert.Equal(preset1, Assert.Single(settings.Games).PowerLimitConsentPresetId);
        }
        finally
        {
            DeleteDir(dir);
        }
    }

    [Fact]
    public void ConsentCore_FailedSave_RollsBackGamesAndLeavesFileIntact()
    {
        string dir = NewTempDir();
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            Guid presetId = Guid.NewGuid();
            GameEntry original = Entry("GameA", presetId, presetId, 30);
            var settings = new AppSettings { Language = "ru", Games = [original] };
            Assert.True(AppSettingsStore.TrySave(settings, path, out _, out _));
            string before = File.ReadAllText(path);

            GameEntry candidate = Entry("GameA", presetId, presetId, 80);
            candidate.Id = original.Id;
            bool ok = App.TrySaveGamesWithConsentCore(
                settings,
                new object(),
                () => false,
                () => { },
                [candidate],
                _ => new SettingsSaveResult(false, "backup-failed", []),
                out string? error,
                out _);
            Assert.False(ok);
            Assert.Equal("backup-failed", error);
            Assert.Equal(30, Assert.Single(settings.Games).PowerLimitConsentValue);
            Assert.Equal(before, File.ReadAllText(path));
        }
        finally
        {
            DeleteDir(dir);
        }
    }

    // ---------------- D-02 / D-03: recovery outcome ----------------

    [Theory]
    [InlineData(ConfirmDialogOutcome.Confirmed, true, "Restore")]
    [InlineData(ConfirmDialogOutcome.Cancelled, true, "Defaults")]
    [InlineData(ConfirmDialogOutcome.Dismissed, true, "Exit")]
    [InlineData(ConfirmDialogOutcome.Confirmed, false, "Defaults")]
    [InlineData(ConfirmDialogOutcome.Cancelled, false, "Exit")]
    [InlineData(ConfirmDialogOutcome.Dismissed, false, "Exit")]
    public void RecoveryOutcomeMapping_OnlyExplicitButtonsChangeFiles(
        ConfirmDialogOutcome outcome, bool hasBackup, string expected)
        => Assert.Equal(expected, App.MapRecoveryDialogOutcome(outcome, hasBackup).ToString());

    private static ConfirmDialogOutcome ShowAndCloseRecoveryDialog(Action<ConfirmDialog> closeAction, int timeoutMs = 5000)
    {
        ConfirmDialogOutcome outcome = ConfirmDialogOutcome.Dismissed;
        StaTestHost.Run(() =>
        {
            var dialog = new ConfirmDialog("Settings", "Damaged", "Restore", "Use defaults",
                showWarningIcon: true, compact: true, escapeDismisses: true);
            bool handled = false;
            bool timedOut = false;
            Exception? failure = null;
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            var timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher.CurrentDispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(25),
            };
            timer.Tick += (_, _) =>
            {
                try
                {
                    if (!handled && dialog.IsLoaded)
                    {
                        handled = true;
                        closeAction(dialog);
                    }

                    if (DateTime.UtcNow > deadline && dialog.IsLoaded)
                    {
                        timedOut = true;
                        timer.Stop();
                        dialog.Close();
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                    timer.Stop();
                    try { if (dialog.IsLoaded) dialog.Close(); } catch { }
                }
            };
            timer.Start();
            try
            {
                dialog.ShowDialog();
                outcome = dialog.Outcome;
            }
            finally
            {
                timer.Stop();
                try { if (dialog.IsLoaded) dialog.Close(); } catch { }
            }

            Assert.Null(failure);
            Assert.False(timedOut, "recovery dialog did not close within timeout");
        });
        return outcome;
    }

    private static void ClickDialogButton(ConfirmDialog dialog, string name)
    {
        var button = (Button)dialog.FindName(name)!;
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    [Fact]
    public void RecoveryDialog_RestoreButton_Confirmed()
    {
        ConfirmDialogOutcome outcome = ShowAndCloseRecoveryDialog(d => ClickDialogButton(d, "ConfirmButton"));
        Assert.Equal(ConfirmDialogOutcome.Confirmed, outcome);
        Assert.Equal(App.RecoveryChoice.Restore, App.MapRecoveryDialogOutcome(outcome, hasBackup: true));
    }

    [Fact]
    public void RecoveryDialog_DefaultsButton_Cancelled()
    {
        ConfirmDialogOutcome outcome = ShowAndCloseRecoveryDialog(d => ClickDialogButton(d, "CancelButton"));
        Assert.Equal(ConfirmDialogOutcome.Cancelled, outcome);
        Assert.Equal(App.RecoveryChoice.Defaults, App.MapRecoveryDialogOutcome(outcome, hasBackup: true));
        Assert.Equal(App.RecoveryChoice.Exit, App.MapRecoveryDialogOutcome(outcome, hasBackup: false));
    }

    [Fact]
    public void RecoveryDialog_CaptionCloseButton_DismissedExit()
    {
        ConfirmDialogOutcome outcome = ShowAndCloseRecoveryDialog(d => ClickDialogButton(d, "CaptionCloseButton"));
        Assert.Equal(ConfirmDialogOutcome.Dismissed, outcome);
        Assert.Equal(App.RecoveryChoice.Exit, App.MapRecoveryDialogOutcome(outcome, hasBackup: true));
        Assert.Equal(App.RecoveryChoice.Exit, App.MapRecoveryDialogOutcome(outcome, hasBackup: false));
    }

    [Fact]
    public void RecoveryDialog_WindowCloseLikeAltF4_DismissedExit()
    {
        ConfirmDialogOutcome outcome = ShowAndCloseRecoveryDialog(d => d.Close());
        Assert.Equal(ConfirmDialogOutcome.Dismissed, outcome);
        Assert.Equal(App.RecoveryChoice.Exit, App.MapRecoveryDialogOutcome(outcome, hasBackup: true));
    }

    [Fact]
    public void RecoveryDialog_Escape_DismissedExit()
    {
        ConfirmDialogOutcome outcome = ShowAndCloseRecoveryDialog(d =>
        {
            var source = PresentationSource.FromVisual(d);
            Assert.NotNull(source);
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, source!, 0, Key.Escape)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
            };
            d.RaiseEvent(args);
            Assert.True(args.Handled);
        });
        Assert.Equal(ConfirmDialogOutcome.Dismissed, outcome);
        Assert.Equal(App.RecoveryChoice.Exit, App.MapRecoveryDialogOutcome(outcome, hasBackup: true));
    }

    [Fact]
    public void DefaultConfirmDialog_EscapeStillCancelsButtonSemantics()
    {
        // Existing dialogs keep Esc->Cancel button semantics (IsCancel=true);
        // only the recovery dialog opts into Esc = dismissed.
        StaTestHost.Run(() =>
        {
            var dialog = new ConfirmDialog("Title", "Message", "Apply", "Cancel");
            var cancel = (Button)dialog.FindName("CancelButton")!;
            Assert.True(cancel.IsCancel);
            dialog.Close();
        });
    }

    // ---------------- D-04: auto-apply blocks ----------------

    private sealed class Harness(FakeHidChannel channel, FFBeastSession session, MainViewModel vm, string dir)
    {
        public FakeHidChannel Channel { get; } = channel;
        public FFBeastSession Session { get; } = session;
        public MainViewModel Vm { get; } = vm;
        public string Dir { get; } = dir;
        public int ConfirmDialogs { get; set; }
        public int PowerLimitDialogs { get; set; }
    }

    private static DevicePreset TotalAndPower(string name, long total, long power)
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.TotalEffectStrength, total),
            new(FieldId.PowerLimit, power),
        ]);

    private static void RunAutoApplyOnSta(
        bool registered,
        IReadOnlyList<DevicePreset> seedPresets,
        IReadOnlyList<GameEntry> games,
        Action<Harness> body,
        Func<IReadOnlyList<GameEntry>, bool>? saveGames = null)
    {
        StaTestHost.Run(() =>
        {
            string dir = NewTempDir();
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
                    presetStore: store, initialAppSettings: initial, saveGames: saveGames ?? (_ => true));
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
                DeleteDir(dir);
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
        timer.Stop();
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
        timer.Stop();
    }

    private static void ConnectAndArm(Harness h, Guid gameId)
    {
        Assert.True(Task.Run(() => h.Session.Connect()).Result);
        PumpUntil(() => h.Vm.IsDeviceConnected, "device connected + snapshot applied");
        PumpMs(300);
        h.Vm.Settings.AutoApplyProfiles = true;
        h.Vm.Games.SetRunningGameIds([gameId]);
    }

    private static void DeliverEdge(Harness h, Guid gameId, Guid presetId, bool ambiguous = false)
    {
        Task handled = h.Vm.HandleGameLaunchEdgeAsync(gameId, presetId, ambiguous);
        PumpUntil(() => handled.IsCompleted, "auto-apply edge handled");
        Assert.Null(handled.Exception);
    }

    private static void AssertJournal(Harness h, string key)
        => Assert.Contains(h.Vm.Diagnostics.VisibleEntries, e => e.MessageKey == key);

    [Fact]
    public void Skip_BlockingDialogProvider_NoWritesNoDialogsNoSave()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = Entry("Assetto", preset.Id);
        RunAutoApplyOnSta(registered: true, [preset], [game], h =>
        {
            ConnectAndArm(h, game.Id);
            h.Vm.HasBlockingDialogProvider = () => true;

            DeliverEdge(h, game.Id, preset.Id);

            Assert.Empty(h.Channel.SentWrites);
            Assert.Equal(0, h.Channel.SaveCount);
            Assert.Equal(0, h.ConfirmDialogs);
            Assert.Equal(0, h.PowerLimitDialogs);
            Assert.Equal(100, h.Channel.Visible[(FieldId.TotalEffectStrength, 0)]);
            AssertJournal(h, "Diag_MsgAutoApplySkippedDialog");
        });
    }

    [Fact]
    public void Skip_BlockingDialogProviderMissing_FailClosedNoWrites()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = Entry("Assetto", preset.Id);
        RunAutoApplyOnSta(registered: true, [preset], [game], h =>
        {
            ConnectAndArm(h, game.Id);
            h.Vm.HasBlockingDialogProvider = null;

            DeliverEdge(h, game.Id, preset.Id);

            Assert.Empty(h.Channel.SentWrites);
            AssertJournal(h, "Diag_MsgAutoApplySkippedDialog");
        });
    }

    [Fact]
    public void Skip_BlockingDialogProviderThrows_FailClosedNoWrites()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = Entry("Assetto", preset.Id);
        RunAutoApplyOnSta(registered: true, [preset], [game], h =>
        {
            ConnectAndArm(h, game.Id);
            h.Vm.HasBlockingDialogProvider = () => throw new InvalidOperationException("dialog check failed");

            DeliverEdge(h, game.Id, preset.Id);

            Assert.Empty(h.Channel.SentWrites);
            AssertJournal(h, "Diag_MsgAutoApplySkippedDialog");
        });
    }

    [Fact]
    public void Skip_NativeFileDialogOpen_NoWrites()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = Entry("Assetto", preset.Id);
        RunAutoApplyOnSta(registered: true, [preset], [game], h =>
        {
            ConnectAndArm(h, game.Id);
            h.Vm.HasBlockingDialogProvider = () => false;
            h.Vm.HasNativeFileDialogOpen = true;
            try
            {
                DeliverEdge(h, game.Id, preset.Id);
            }
            finally
            {
                h.Vm.HasNativeFileDialogOpen = false;
            }

            Assert.Empty(h.Channel.SentWrites);
            AssertJournal(h, "Diag_MsgAutoApplySkippedDialog");
        });
    }

    [Fact]
    public void Skip_PendingDeferred_NoWritesDeferredStaysPendingNoSave()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = Entry("Assetto", preset.Id);
        RunAutoApplyOnSta(registered: true, [preset], [game], h =>
        {
            ConnectAndArm(h, game.Id);

            // Stage ForceEnabled=0 via the real deferred toggle path; the fake
            // channel keeps it staged (invisible) until Save.
            h.Vm.Engineering.EnableForcesOn = false;
            PumpUntil(() => h.Session.HasPendingDeferred, "ForceEnabled staged");
            h.Channel.SentWrites.Clear();

            DeliverEdge(h, game.Id, preset.Id);

            Assert.Empty(h.Channel.SentWrites); // no preset write, no flush, no Save
            Assert.Equal(0, h.Channel.SaveCount);
            Assert.True(h.Session.HasPendingDeferred);
            Assert.Equal(100, h.Channel.Visible[(FieldId.TotalEffectStrength, 0)]);
            AssertJournal(h, "Diag_MsgAutoApplySkippedDeferred");
        });
    }

    [Fact]
    public void Skip_BlockedEdge_IsFinal_NewEdgeRequiredAfterUnblock()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = Entry("Assetto", preset.Id);
        RunAutoApplyOnSta(registered: true, [preset], [game], h =>
        {
            ConnectAndArm(h, game.Id);
            h.Vm.HasBlockingDialogProvider = () => true;

            DeliverEdge(h, game.Id, preset.Id);
            Assert.Empty(h.Channel.SentWrites);

            // Unblock: no queued/delayed application and no retry happens.
            h.Vm.HasBlockingDialogProvider = () => false;
            PumpMs(1200);
            Assert.Empty(h.Channel.SentWrites);
            Assert.Equal(100, h.Channel.Visible[(FieldId.TotalEffectStrength, 0)]);

            // A fresh edge applies normally.
            DeliverEdge(h, game.Id, preset.Id);
            Assert.Equal(
                [(FieldId.TotalEffectStrength, 65)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
        });
    }

    [Fact]
    public void ManualApply_NotAffectedByBlockingDialogProvider()
    {
        DevicePreset preset = TotalAndPower("ManualMe", 65, 40);
        GameEntry game = Entry("Assetto", preset.Id);
        RunAutoApplyOnSta(registered: true, [preset], [game], h =>
        {
            ConnectAndArm(h, game.Id);
            h.Vm.HasBlockingDialogProvider = () => true;

            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ApplyPresetCommand.Execute(null);
            PumpUntil(() => h.Channel.SentWrites.Count == 2, "manual apply completes (Total + PL)");
            PumpMs(300);

            Assert.Equal(
                [(FieldId.TotalEffectStrength, 65), (FieldId.PowerLimit, 40)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
            Assert.Equal(0, h.Channel.SaveCount);
        });
    }

    // ---------------- E21.1-fix: inline edit blocks auto-apply ----------------

    [Fact]
    public void Skip_InlineGameEdit_DraftPreservedAcrossNavigation_NoRetroactiveApply()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = Entry("Assetto", preset.Id);
        RunAutoApplyOnSta(registered: true, [preset], [game], h =>
        {
            ConnectAndArm(h, game.Id);
            GameListItemViewModel row = h.Vm.Games.Items.Single(i => i.Id == game.Id);
            h.Vm.Games.BeginEditGameCommand.Execute(row);
            row.EditName = "Assetto Edited";
            row.EditPath = @"C:\Games\AssettoEdited\AssettoEdited.exe";
            Assert.True(row.IsEditing);
            Assert.True(h.Vm.Games.HasActiveInlineEdit);

            DeliverEdge(h, game.Id, preset.Id);
            Assert.Empty(h.Channel.SentWrites);
            Assert.Equal(0, h.Channel.SaveCount);
            AssertJournal(h, "Diag_MsgAutoApplySkippedGameEditing");

            // Navigation away and back keeps the draft and the block.
            h.Vm.NavigateCommand.Execute("main");
            PumpMs(100);
            h.Vm.NavigateCommand.Execute("settings");
            PumpMs(100);
            GameListItemViewModel restored = h.Vm.Games.Items.Single(i => i.Id == game.Id);
            Assert.True(restored.IsEditing);
            Assert.Equal("Assetto Edited", restored.EditName);
            Assert.Equal(@"C:\Games\AssettoEdited\AssettoEdited.exe", restored.EditPath);
            Assert.True(h.Vm.Games.HasActiveInlineEdit);

            DeliverEdge(h, game.Id, preset.Id);
            Assert.Empty(h.Channel.SentWrites);

            // Cancel ends the edit session; the skipped launch is not retried,
            // a fresh edge applies normally.
            h.Vm.Games.CancelEditGameCommand.Execute(restored);
            Assert.False(h.Vm.Games.HasActiveInlineEdit);
            PumpMs(1200);
            Assert.Empty(h.Channel.SentWrites);

            DeliverEdge(h, game.Id, preset.Id);
            Assert.Equal(
                [(FieldId.TotalEffectStrength, 65)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
        });
    }

    [Fact]
    public void Skip_InlineGameEdit_FailedSaveStaysBlocked_SaveThenNewEdgeApplies()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = Entry("Assetto", preset.Id);
        bool allowSave = false;
        RunAutoApplyOnSta(registered: true, [preset], [game], h =>
        {
            ConnectAndArm(h, game.Id);
            GameListItemViewModel row = h.Vm.Games.Items.Single(i => i.Id == game.Id);
            h.Vm.Games.BeginEditGameCommand.Execute(row);
            row.EditName = "Assetto Renamed";
            row.EditPath = @"C:\Games\AssettoRenamed\AssettoRenamed.exe";

            h.Vm.Games.SaveEditGameCommand.Execute(row);
            Assert.True(row.IsEditing);
            Assert.True(h.Vm.Games.HasActiveInlineEdit);

            DeliverEdge(h, game.Id, preset.Id);
            Assert.Empty(h.Channel.SentWrites);
            AssertJournal(h, "Diag_MsgAutoApplySkippedGameEditing");

            allowSave = true;
            h.Vm.Games.SaveEditGameCommand.Execute(row);
            GameListItemViewModel saved = h.Vm.Games.Items.Single(i => i.Id == game.Id);
            Assert.False(saved.IsEditing);
            Assert.False(h.Vm.Games.HasActiveInlineEdit);
            Assert.Equal("Assetto Renamed", saved.Name);

            PumpMs(1200);
            Assert.Empty(h.Channel.SentWrites); // skipped launch not retried

            DeliverEdge(h, game.Id, preset.Id);
            Assert.Equal(
                [(FieldId.TotalEffectStrength, 65)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
        }, saveGames: _ => allowSave);
    }

    [Fact]
    public void Skip_InlineGameEdit_ListRebuildByOtherOperation_PreservesDraftAndBlock()
    {
        DevicePreset preset = TotalAndPower("AutoMe", 65, 40);
        GameEntry game = Entry("Assetto", preset.Id);
        RunAutoApplyOnSta(registered: true, [preset], [game], h =>
        {
            ConnectAndArm(h, game.Id);
            GameListItemViewModel row = h.Vm.Games.Items.Single(i => i.Id == game.Id);
            h.Vm.Games.BeginEditGameCommand.Execute(row);
            row.EditName = "Draft Name";

            h.Vm.Games.EditDialogProvider = _ => new GameEditResult("Other", @"C:\Games\Other\Other.exe");
            h.Vm.Games.AddGameCommand.Execute(null);
            Assert.Equal(2, h.Vm.Games.Items.Count);

            GameListItemViewModel restored = h.Vm.Games.Items.Single(i => i.Id == game.Id);
            Assert.True(restored.IsEditing);
            Assert.Equal("Draft Name", restored.EditName);
            Assert.True(h.Vm.Games.HasActiveInlineEdit);

            DeliverEdge(h, game.Id, preset.Id);
            Assert.Empty(h.Channel.SentWrites);
            AssertJournal(h, "Diag_MsgAutoApplySkippedGameEditing");
        });
    }

    // ---------------- E21.1-fix: presets local status lifecycle ----------------

    [Fact]
    public void PresetsTransientStatus_AutoHidesAfterFiveSeconds_NewMessageGetsFullInterval()
    {
        StaTestHost.Run(() =>
        {
            var vm = new PresetsViewModel(new LocalizationService("en"));
            try
            {
                vm.SetStatus("Diag_MsgPresetCreated", "ok", "First");
                Assert.Equal("ok", vm.StatusKind);
                Assert.Contains("First", vm.StatusText);

                PumpMs(3000);
                Assert.Contains("First", vm.StatusText); // not yet 5 s

                vm.SetStatus("Diag_MsgPresetUpdated", "ok", "Second");
                PumpMs(3000); // 3 s after the second message; the old timer would fire at 5 s
                Assert.Contains("Second", vm.StatusText);
                Assert.Equal("ok", vm.StatusKind);

                PumpMs(2500); // 5.5 s after the second message
                Assert.Equal(string.Empty, vm.StatusText);
                Assert.Equal("neutral", vm.StatusKind);
            }
            finally
            {
                vm.Dispose();
            }
        });
    }

    [Fact]
    public void PresetsStatus_AllKindsAutoHide_ErrorsWarningsNeutralIncluded()
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService("en");
            var errorVm = new PresetsViewModel(loc);
            var warningVm = new PresetsViewModel(loc);
            var neutralVm = new PresetsViewModel(loc);
            try
            {
                errorVm.SetStatus("Page_Presets_Error_SaveFailed", "error");
                warningVm.SetStatus("Page_Presets_ApplyPartial", "warn", 1, 2);
                neutralVm.SetStatus("Page_Presets_ImportCancelled", "neutral");

                PumpMs(3000);
                Assert.NotEqual(string.Empty, errorVm.StatusText);
                Assert.NotEqual(string.Empty, warningVm.StatusText);
                Assert.NotEqual(string.Empty, neutralVm.StatusText);

                PumpMs(2500);
                Assert.Equal(string.Empty, errorVm.StatusText);
                Assert.Equal("neutral", errorVm.StatusKind);
                Assert.Equal(string.Empty, warningVm.StatusText);
                Assert.Equal("neutral", warningVm.StatusKind);
                Assert.Equal(string.Empty, neutralVm.StatusText);
                Assert.Equal("neutral", neutralVm.StatusKind);
            }
            finally
            {
                errorVm.Dispose();
                warningVm.Dispose();
                neutralVm.Dispose();
            }
        });
    }

    [Fact]
    public void PresetsStatus_StaleTimerCannotClearNewerError()
    {
        StaTestHost.Run(() =>
        {
            var vm = new PresetsViewModel(new LocalizationService("en"));
            try
            {
                vm.SetStatus("Diag_MsgPresetCreated", "ok", "First");
                PumpMs(3000);
                vm.SetStatus("Page_Presets_Error_SaveFailed", "error");
                PumpMs(3000); // 3 s after the newer error; old timer would fire at 5 s from "First"
                Assert.Equal("error", vm.StatusKind);
                Assert.NotEqual(string.Empty, vm.StatusText);

                PumpMs(2500); // 5.5 s after the newer error — its own timer hides it
                Assert.Equal(string.Empty, vm.StatusText);
                Assert.Equal("neutral", vm.StatusKind);
            }
            finally
            {
                vm.Dispose();
            }
        });
    }

    [Fact]
    public void PresetsStatus_LanguageSwitch_ClearsAnyType_AndNavigationKeepsStatus()
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(loc, "presets", _ => { }, _ => { });
            try
            {
                vm.Presets.SetStatus("Diag_MsgPresetCreated", "ok", "X");
                vm.NavigateCommand.Execute("main");
                vm.NavigateCommand.Execute("presets");
                Assert.NotEqual(string.Empty, vm.Presets.StatusText);

                string[] languages = ["en", "ru", "en", "ru"];
                (string Key, string Kind, object[] Args)[] messages =
                [
                    ("Diag_MsgPresetCreated", "ok", ["X"]),
                    ("Page_Presets_Error_SaveFailed", "error", []),
                    ("Page_Presets_ApplyPartial", "warn", [1, 2]),
                    ("Page_Presets_ImportCancelled", "neutral", []),
                ];

                loc.SetLanguage(languages[0]);
                Assert.Equal(string.Empty, vm.Presets.StatusText);

                for (int i = 0; i < messages.Length; i++)
                {
                    vm.Presets.SetStatus(messages[i].Key, messages[i].Kind, messages[i].Args);
                    Assert.NotEqual(string.Empty, vm.Presets.StatusText);
                    loc.SetLanguage(languages[(i + 1) % languages.Length]);
                    Assert.Equal(string.Empty, vm.Presets.StatusText);
                    Assert.Equal("neutral", vm.Presets.StatusKind);
                }
            }
            finally
            {
                vm.Presets.Dispose();
            }
        });
    }

    [Fact]
    public void PresetsStatus_SelectionChangeDoesNotRestartTimer()
    {
        StaTestHost.Run(() =>
        {
            var vm = new PresetsViewModel(new LocalizationService("en"));
            try
            {
                DevicePreset a = DevicePreset.Create(Guid.NewGuid(), "A", [new PresetFieldValue(FieldId.TotalEffectStrength, 50)]);
                DevicePreset b = DevicePreset.Create(Guid.NewGuid(), "B", [new PresetFieldValue(FieldId.TotalEffectStrength, 60)]);
                vm.ReplacePresets([a, b], a.Id);
                vm.SetStatus("Diag_MsgPresetCreated", "ok", "A");

                PumpMs(2500);
                vm.SelectedItem = vm.Items.Single(i => i.Id == b.Id); // selection change, not a restart
                PumpMs(2000); // 4.5 s total: still visible
                Assert.NotEqual(string.Empty, vm.StatusText);
                PumpMs(1500); // 6 s total: cleared by the original 5 s timer
                Assert.Equal(string.Empty, vm.StatusText);
            }
            finally
            {
                vm.Dispose();
            }
        });
    }

    [Fact]
    public void PresetsStatus_DisposeStopsTimer()
    {
        StaTestHost.Run(() =>
        {
            var vm = new PresetsViewModel(new LocalizationService("en"));
            vm.SetStatus("Diag_MsgPresetCreated", "ok", "A");
            vm.Dispose();
            PumpMs(5600);
            Assert.NotEqual(string.Empty, vm.StatusText); // stopped timer never cleared it
        });
    }

    private static T? FindDescendant<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T element && element.Name == name)
            {
                return element;
            }

            if (FindDescendant<T>(child, name) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static Button? FindButtonByContent(DependencyObject root, object content)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is Button button && Equals(button.Content, content))
            {
                return button;
            }

            if (FindButtonByContent(child, content) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    [Fact]
    public void PresetsStatus_LayoutStable_AndLongMessagesNotClipped_AtBothSizesRuEn()
    {
        const string longLabels =
            "MotionRange, TotalEffectStrength, IntegratedSpringStrength, StaticDampeningStrength, " +
            "DynamicDampeningStrength, SoftStopRange, SoftStopStrength, SoftStopDampeningStrength, " +
            "DirectXSpringStrength, DirectXConstantStrength, DirectXPeriodicStrength, " +
            "DirectXConstantDirection, PowerLimit";

        StaTestHost.Run(() =>
        {
            foreach (string lang in new[] { "ru", "en" })
            {
                foreach ((int width, int height) in new[] { (1280, 720), (1920, 1032) })
                {
                    var loc = new LocalizationService(lang);
                    var vm = TestVms.Create(loc, "main", _ => { }, _ => { });
                    var window = new MainWindow { DataContext = vm, Width = width, Height = height };
                    try
                    {
                        window.Show();
                        vm.NavigateCommand.Execute("presets");
                        PumpMs(250);
                        window.UpdateLayout();

                        var slot = FindDescendant<Grid>(window, "PresetStatusSlot");
                        var text = FindDescendant<TextBlock>(window, "PresetStatusText");
                        var apply = FindButtonByContent(window, loc["Page_Presets_Apply"]);
                        Assert.NotNull(slot);
                        Assert.NotNull(text);
                        Assert.NotNull(apply);
                        double baselineButtonY = apply!.TranslatePoint(new Point(0, 0), window).Y;
                        double baselineSlotHeight = slot!.ActualHeight;

                        string longName = new(lang == "ru" ? 'П' : 'W', 80);
                        (string Key, string Kind, object[] Args)[] messages =
                        [
                            ("Diag_MsgPresetAppliedWithoutPowerLimit", "ok", [longName]),
                            ("Page_Presets_Blocked", "error", [longLabels]),
                            ("Page_Presets_ImportCancelled", "neutral", []),
                        ];

                        foreach ((string key, string kind, object[] args) in messages)
                        {
                            vm.Presets.SetStatus(key, kind, args);
                            window.UpdateLayout();
                            PumpMs(50);
                            window.UpdateLayout();

                            Assert.Equal(baselineSlotHeight, slot.ActualHeight);
                            double buttonY = apply.TranslatePoint(new Point(0, 0), window).Y;
                            Assert.True(Math.Abs(buttonY - baselineButtonY) < 0.5,
                                $"{lang} {width}x{height} {key}: button shifted {baselineButtonY} -> {buttonY}");

                            // Measure the same wrapped text unconstrained in height:
                            // it must fit inside the reserved slot without clipping.
                            var probe = new TextBlock
                            {
                                FontFamily = text!.FontFamily,
                                FontSize = text.FontSize,
                                TextWrapping = TextWrapping.Wrap,
                                Text = text.Text,
                            };
                            probe.Measure(new Size(text.ActualWidth, double.PositiveInfinity));
                            Assert.True(text.ActualWidth > 0);
                            Assert.True(probe.DesiredSize.Height <= slot.ActualHeight + 0.5,
                                $"{lang} {width}x{height} {key}: needs {probe.DesiredSize.Height:F1} DIP, slot {slot.ActualHeight:F1}");
                            Assert.True(text.ActualHeight <= probe.DesiredSize.Height + 0.5);

                            vm.Presets.ClearStatus();
                            window.UpdateLayout();
                            Assert.Equal(baselineSlotHeight, slot.ActualHeight);
                            Assert.True(Math.Abs(apply.TranslatePoint(new Point(0, 0), window).Y - baselineButtonY) < 0.5,
                                $"{lang} {width}x{height} {key}: button shifted after clear");
                        }
                    }
                    finally
                    {
                        vm.Presets.Dispose();
                        window.Close();
                    }
                }
            }
        });
    }
}
