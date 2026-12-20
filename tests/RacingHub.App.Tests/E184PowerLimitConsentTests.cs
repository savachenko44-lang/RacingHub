using System.IO;
using System.Windows;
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

/// <summary>E18.4: Power Limit consent model — storage/load/rollback,
/// invalidation rules, both binding entry points, revoke, and the
/// auto-apply effect (PL included last with valid consent, excluded
/// without). Fake hardware and temp storage only; all UI work on the STA
/// host.</summary>
[Collection("WpfSta")]
public sealed class E184PowerLimitConsentTests
{
    public E184PowerLimitConsentTests() => ProcessWriteLockout.ResetForTests();

    private const string AcPath = @"C:\Games\ac\acs.exe";
    private const string LmuPath = @"C:\Games\lmu\LeMansUltimate.exe";

    private static GameEntry Game(string name, string path, Guid? presetId = null,
        Guid? consentPreset = null, long? consentValue = null)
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

    private sealed class Harness : IDisposable
    {
        public FakeHidChannel Channel { get; init; } = null!;
        public FFBeastSession Session { get; init; } = null!;
        public MainViewModel Vm { get; init; } = null!;
        public string Dir { get; init; } = "";
        public string SettingsPath { get; init; } = "";
        public bool SaveOk { get; init; } = true;
        public int ConsentDialogs { get; set; }
        public List<string> JournalKeys { get; } = [];
        public Func<int> SaveGamesCallCount { get; init; } = () => 0;

        public List<GameEntry> GamesNow => Vm.Games.Items.Select(g => g.Entry).ToList();

        public void Dispose()
        {
            try { Session.Dispose(); } catch { }
            try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
        }
    }

    private static Harness CreateHarness(
        IReadOnlyList<DevicePreset> presets,
        IReadOnlyList<GameEntry> games,
        bool consentGrant,
        bool saveOk = true,
        Func<IReadOnlyList<GameEntry>, bool>? saveGamesOverride = null,
        bool omitSaveGames = false)
    {
        string dir = Path.Combine(Path.GetTempPath(), "RacingHubE184Tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string settingsPath = Path.Combine(dir, "settings.json");
        string presetsPath = Path.Combine(dir, "presets.json");

        var store = new PresetStore(presetsPath);
        Assert.True(store.TrySaveAll(presets, out string? presetError), presetError);

        var settings = new AppSettings
        {
            Language = "en",
            Games = [.. games],
            AutoApplyProfiles = true,
        };
        Assert.True(AppSettingsStore.TrySave(settings, settingsPath, out string? settingsError, out _), settingsError);
        var loaded = AppSettingsStore.LoadWithRecovery(settingsPath);
        Assert.True(loaded.Status is AppSettingsLoadStatus.Ok or AppSettingsLoadStatus.Missing,
            loaded.Warnings.Count > 0 ? loaded.Warnings[0] : "load");

        var channel = new FakeHidChannel(registered: true);
        var session = new FFBeastSession(new FakeHidTransport(channel));
        var loc = new LocalizationService("en");
        int saveGamesCalls = 0;
        var vm = TestVms.Create(
            loc,
            "main",
            _ => { },
            _ => { },
            session,
            15.0,
            _ => { },
            presetStore: store,
            initialAppSettings: loaded.Settings,
            saveAppSetting: (_, _) => true,
            saveGames: omitSaveGames ? null : gamesList =>
            {
                saveGamesCalls++;
                if (saveGamesOverride is not null)
                {
                    return saveGamesOverride(gamesList);
                }

                if (!saveOk)
                {
                    return false;
                }

                var updated = new AppSettings
                {
                    Language = "en",
                    Games = [.. gamesList],
                    AutoApplyProfiles = true,
                };
                return AppSettingsStore.TrySave(updated, settingsPath, out _, out _);
            });

        var harness = new Harness
        {
            Channel = channel,
            Session = session,
            Vm = vm,
            Dir = dir,
            SettingsPath = settingsPath,
            SaveOk = saveOk,
            SaveGamesCallCount = () => saveGamesCalls,
        };
        vm.ConsentDialogProvider = _ =>
        {
            harness.ConsentDialogs++;
            return new ConsentDialogResult(
                Cancelled: false,
                GrantConsent: consentGrant,
                Error: null);
        };
        vm.Games.JournalProvider = (key, _) => harness.JournalKeys.Add(key);
        return harness;
    }

    private static void RunTest(
        IReadOnlyList<DevicePreset> presets,
        IReadOnlyList<GameEntry> games,
        bool consentGrant,
        Action<Harness> body,
        bool saveOk = true,
        Func<IReadOnlyList<GameEntry>, bool>? saveGamesOverride = null,
        bool omitSaveGames = false)
    {
        StaTestHost.Run(() =>
        {
            using var h = CreateHarness(presets, games, consentGrant, saveOk, saveGamesOverride, omitSaveGames);
            body(h);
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
        PumpUntil(() => h.Vm.IsDeviceConnected, "device connected");
        PumpMs(250);
    }

    private static void DeliverEdge(Harness h, Guid gameId, Guid? presetIdAtEdge)
    {
        Task handled = h.Vm.HandleGameLaunchEdgeAsync(gameId, presetIdAtEdge, ambiguous: false);
        PumpUntil(() => handled.IsCompleted, "edge handled");
        Assert.Null(handled.Exception);
    }

    private static void AssertJournal(Harness h, string key)
        => Assert.Contains(h.Vm.Diagnostics.VisibleEntries, e => e.MessageKey == key);

    private static DevicePreset PresetWithPowerLimit(DevicePreset preset, long power)
        => DevicePreset.Create(preset.Id, preset.Name,
            preset.Values.Select(v => v.Field == FieldId.PowerLimit
                ? new(FieldId.PowerLimit, power)
                : v).ToList());

    private static DevicePreset PresetRenamed(DevicePreset preset, string name)
        => DevicePreset.Create(preset.Id, name, [.. preset.Values]);

    // ---- storage / load / round trip ----

    [Fact]
    public void Consent_RoundTrip_PersistsAndLoads()
    {
        DevicePreset preset = Preset("RoundTrip", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        string dir = Path.Combine(Path.GetTempPath(), "RacingHubE184RoundTrip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            var settings = new AppSettings { Language = "en", Games = [game] };
            Assert.True(AppSettingsStore.TrySave(settings, path, out _, out _));

            var loaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.True(loaded.Status is AppSettingsLoadStatus.Ok or AppSettingsLoadStatus.Missing);
            GameEntry stored = Assert.Single(loaded.Settings.Games);
            Assert.Equal(preset.Id, stored.PowerLimitConsentPresetId);
            Assert.Equal(40, stored.PowerLimitConsentValue);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void CorruptedConsent_IsIgnored_FailsClosed()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RacingHubE184Corrupt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            File.WriteAllText(path, """
                {
                  "schemaVersion": 1,
                  "Language": "en",
                  "Games": [
                    {
                      "Id": "11111111-1111-1111-1111-111111111111",
                      "Name": "Assetto",
                      "ExecutablePath": "C:\\Games\\ac\\acs.exe",
                      "PresetId": "22222222-2222-2222-2222-222222222222",
                      "PowerLimitConsentPresetId": "not-a-guid",
                      "PowerLimitConsentValue": 40
                    }
                  ]
                }
                """);

            var loaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.True(loaded.Status is AppSettingsLoadStatus.Ok or AppSettingsLoadStatus.Missing);
            GameEntry stored = Assert.Single(loaded.Settings.Games);
            Assert.Null(stored.PowerLimitConsentPresetId);
            Assert.Null(stored.PowerLimitConsentValue);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void LegacySettingsWithoutConsent_LoadsClean()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RacingHubE184Legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            File.WriteAllText(path, """{"schemaVersion":1,"Language":"en","AutoApplyProfiles":true,"Games":[]}""");
            var loaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.True(loaded.Status is AppSettingsLoadStatus.Ok or AppSettingsLoadStatus.Missing);
            Assert.Empty(loaded.Settings.Games);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    // ---- binding entry points and revoke ----

    [Fact]
    public void BindWithConsent_SavesAnd_RevokeClears()
    {
        DevicePreset preset = Preset("WithConsent", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            GameListItemViewModel row = h.Vm.Games.Items.Single();

            var outcome = h.Vm.Games.BindGameToPresetWithConsent(
                row, preset.Id, preset.Name, 40, allowConsent: true);

            Assert.Equal(GameBindingOutcome.Saved, outcome);
            GameEntry stored = Assert.Single(h.GamesNow);
            Assert.Equal(preset.Id, stored.PowerLimitConsentPresetId);
            Assert.Equal(40, stored.PowerLimitConsentValue);

            var revoke = h.Vm.Games.RevokeGamePowerLimitConsent(row);
            Assert.Equal(GameBindingOutcome.Saved, revoke);
            stored = Assert.Single(h.GamesNow);
            Assert.Null(stored.PowerLimitConsentPresetId);
            Assert.Null(stored.PowerLimitConsentValue);
        });
    }

    [Fact]
    public void BindRebindWithoutCheckbox_RevokesExistingConsent()
    {
        DevicePreset presetA = Preset("A", 65, 40);
        DevicePreset presetB = Preset("B", 70, 50);
        GameEntry game = Game("Assetto", AcPath, presetA.Id, presetA.Id, 40);
        RunTest([presetA, presetB], [game], consentGrant: false, h =>
        {
            GameListItemViewModel row = h.Vm.Games.Items.Single();

            var outcome = h.Vm.Games.BindGameToPresetWithConsent(
                row, presetB.Id, presetB.Name, 50, allowConsent: true);

            Assert.Equal(GameBindingOutcome.Saved, outcome);
            GameEntry stored = Assert.Single(h.GamesNow);
            Assert.Equal(presetB.Id, stored.PresetId);
            Assert.Null(stored.PowerLimitConsentPresetId);
            Assert.Null(stored.PowerLimitConsentValue);
        });
    }

    [Fact]
    public void BindRebindSamePresetWithConsent_RestoresExplicitConsent()
    {
        DevicePreset preset = Preset("Same", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            GameListItemViewModel row = h.Vm.Games.Items.Single();
            h.Vm.Games.UnbindGame(row);
            var outcome = h.Vm.Games.BindGameToPresetWithConsent(
                row, preset.Id, preset.Name, 40, allowConsent: true);

            Assert.Equal(GameBindingOutcome.Saved, outcome);
            GameEntry stored = Assert.Single(h.GamesNow);
            Assert.Equal(preset.Id, stored.PowerLimitConsentPresetId);
            Assert.Equal(40, stored.PowerLimitConsentValue);
        });
    }

    [Fact]
    public void BindSaveFailure_RollsBackBindingAndConsent()
    {
        DevicePreset preset = Preset("FailSave", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            GameListItemViewModel row = h.Vm.Games.Items.Single();
            var outcome = h.Vm.Games.BindGameToPresetWithConsent(
                row, preset.Id, preset.Name, 40, allowConsent: true);

            Assert.Equal(GameBindingOutcome.Failed, outcome);
            // Rolled back: the previous binding and consent stay intact.
            GameEntry stored = Assert.Single(h.GamesNow);
            Assert.Equal(preset.Id, stored.PresetId);
            Assert.Equal(preset.Id, stored.PowerLimitConsentPresetId);
            Assert.Equal(40, stored.PowerLimitConsentValue);
        }, saveOk: false);
    }

    [Fact]
    public void BindCancel_LeavesBindingAndConsentUntouched()
    {
        DevicePreset preset = Preset("CancelMe", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            h.Vm.ConsentDialogProvider = _ => new ConsentDialogResult(Cancelled: true, GrantConsent: false, Error: null);
            GameListItemViewModel row = h.Vm.Games.Items.Single();
            var outcome = h.Vm.Games.BindGameToPresetWithConsent(
                row, preset.Id, preset.Name, 40, allowConsent: true);

            Assert.Equal(GameBindingOutcome.Cancelled, outcome);
            GameEntry stored = Assert.Single(h.GamesNow);
            Assert.Equal(preset.Id, stored.PresetId);
            Assert.Equal(preset.Id, stored.PowerLimitConsentPresetId);
            Assert.Equal(40, stored.PowerLimitConsentValue);
        });
    }

    [Fact]
    public void GamesPageEntryPoint_SelectGamePreset_OpensDialogAndSavesConsent()
    {
        DevicePreset preset = Preset("PageBind", 65, 40);
        GameEntry game = Game("Assetto", AcPath);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            GameListItemViewModel row = h.Vm.Games.Items.Single();
            h.Vm.Games.SelectGamePresetCommand.Execute(
                new GamePresetBindingRequest(row, preset.Id, preset.Name, 40));

            Assert.Equal(1, h.ConsentDialogs);
            GameEntry stored = Assert.Single(h.GamesNow);
            Assert.Equal(preset.Id, stored.PresetId);
            Assert.Equal(preset.Id, stored.PowerLimitConsentPresetId);
            Assert.Equal(40, stored.PowerLimitConsentValue);
        });
    }

    [Fact]
    public void PresetMenuEntryPoint_TogglePresetGame_OpensDialogAndSavesConsent()
    {
        DevicePreset preset = Preset("MenuBind", 65, 40);
        GameEntry game = Game("Assetto", AcPath);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            GameListItemViewModel row = h.Vm.Games.Items.Single();
            h.Vm.TogglePresetGameCommand.Execute(
                new PresetGameBindingRequest(preset.Id, preset.Name, row.Id, 40));

            Assert.Equal(1, h.ConsentDialogs);
            GameEntry stored = Assert.Single(h.GamesNow);
            Assert.Equal(preset.Id, stored.PresetId);
            Assert.Equal(preset.Id, stored.PowerLimitConsentPresetId);
            Assert.Equal(40, stored.PowerLimitConsentValue);
        });
    }

    [Fact]
    public void ManagePermission_ShowsCurrentState_GrantAndRevokePersist()
    {
        DevicePreset preset = Preset("ManageMe", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id); // no consent yet
        RunTest([preset], [game], consentGrant: false, h =>
        {
            PresetPowerLimitConsentRequest? seen = null;
            bool? answer = false;
            h.Vm.ConsentDialogProvider = request =>
            {
                seen = request;
                return new ConsentDialogResult(Cancelled: false, GrantConsent: answer == true, Error: null);
            };

            GameListItemViewModel row = h.Vm.Games.Items.Single();

            // Grant through manage dialog: initially unchecked (no valid consent).
            h.Vm.Games.ManageGamePowerLimitConsent(row);
            Assert.NotNull(seen);
            Assert.True(seen!.ManageExisting);
            Assert.False(seen.InitialConsentChecked);
            Assert.Equal(40, seen.PowerLimit);
            Assert.Null(h.GamesNow.Single().PowerLimitConsentValue);

            answer = true;
            h.Vm.Games.ManageGamePowerLimitConsent(row);
            Assert.Equal(40, h.Vm.Games.Items.Single().Entry.PowerLimitConsentValue);

            // Now the dialog opens pre-checked; unchecking persists revocation.
            answer = false;
            PresetPowerLimitConsentRequest? second = null;
            h.Vm.ConsentDialogProvider = request =>
            {
                second = request;
                return new ConsentDialogResult(Cancelled: false, GrantConsent: false, Error: null);
            };
            h.Vm.Games.ManageGamePowerLimitConsent(row);
            Assert.NotNull(second);
            Assert.True(second!.InitialConsentChecked);
            Assert.Null(h.GamesNow.Single().PowerLimitConsentValue);
        });
    }

    [Fact]
    public void ConsentDialog_Layout_RuEn_WrapsAt480_NoClipping_CheckboxStyled()
    {
        StaTestHost.Run(() =>
        {
            foreach (string tag in new[] { "ru", "en" })
            {
                var loc = new LocalizationService(tag);
                var dialog = new PresetPowerLimitConsentDialog(
                    loc["Consent_Dialog_Title"],
                    string.Format(loc["Consent_GameLabel"], "Очень длинное название игры для проверки переноса"),
                    string.Format(loc["Consent_PresetReplacedLabel"], "Старый пресет", "Preset with a rather long name"),
                    40,
                    loc["Consent_CheckboxText"],
                    loc["Consent_HintText"],
                    loc["Common_Cancel"],
                    loc["Consent_Apply"],
                    initialChecked: false);
                Assert.Equal(480, dialog.Width);
                dialog.Show();
                try
                {
                    PumpMs(150);
                    dialog.UpdateLayout();
                    Assert.True(dialog.ActualWidth <= 482, $"width={dialog.ActualWidth}");
                    Assert.True(dialog.ActualHeight is > 200 and < 700, $"height={dialog.ActualHeight}");

                    FrameworkElement hint = (FrameworkElement)dialog.FindName("HintText")!;
                    Assert.True(hint.ActualWidth <= 440, $"hint width={hint.ActualWidth}");
                    Assert.True(hint.ActualHeight > 20, $"hint height={hint.ActualHeight}");

                    System.Windows.Controls.CheckBox box =
                        (System.Windows.Controls.CheckBox)dialog.FindName("AllowConsent")!;
                    Assert.False(box.IsChecked == true);
                    Assert.NotNull(box.Style);
                }
                finally
                {
                    dialog.Close();
                }
            }
        });
    }

    [Fact]
    public void RealShowConsentDialog_BindingAndManage_PersistThroughGate()
    {
        DevicePreset preset = Preset("RealDialog", 65, 40);
        GameEntry game = Game("Assetto", AcPath);
        RunTest([preset], [game], consentGrant: false, h =>
        {
            h.Vm.ConsentDialogProvider = h.Vm.ShowConsentDialog;

            // Binding mode: real modal opens, checkbox true, Apply clicked.
            bool? seenChecked = null;
            string? seenPresetLine = null;
            var outcome = RunWithRealDialog(
                dialog =>
                {
                    var cb = (System.Windows.Controls.CheckBox)dialog.FindName("AllowConsent")!;
                    seenChecked = cb.IsChecked;
                    seenPresetLine = ((System.Windows.Controls.TextBlock)dialog.FindName("PresetText")!).Text;
                    cb.IsChecked = true;
                    ClickButton(dialog, "ApplyButton");
                },
                () => h.Vm.Games.BindGameToPresetWithConsent(
                    h.Vm.Games.Items.Single(), preset.Id, preset.Name, 40, allowConsent: true));

            Assert.Equal(GameBindingOutcome.Saved, outcome);
            Assert.False(seenChecked); // binding dialog defaults unchecked
            Assert.Equal("Preset: RealDialog", seenPresetLine);
            GameEntry afterBind = Assert.Single(h.GamesNow);
            Assert.Equal(preset.Id, afterBind.PowerLimitConsentPresetId);
            Assert.Equal(40, afterBind.PowerLimitConsentValue);

            // Manage mode: real modal opens pre-checked; uncheck + Save revokes.
            bool? manageChecked = null;
            string? manageTitle = null;
            var manageOutcome = RunWithRealDialog(
                dialog =>
                {
                    manageChecked = ((System.Windows.Controls.CheckBox)dialog.FindName("AllowConsent")!).IsChecked;
                    manageTitle = dialog.TitleText.Text;
                    ((System.Windows.Controls.CheckBox)dialog.FindName("AllowConsent")!).IsChecked = false;
                    ClickButton(dialog, "ApplyButton");
                },
                () => h.Vm.Games.ManageGamePowerLimitConsent(h.Vm.Games.Items.Single()));

            Assert.Equal(GameBindingOutcome.Saved, manageOutcome);
            Assert.True(manageChecked);
            Assert.Equal(h.Vm.Loc["Consent_Dialog_Title_Manage"], manageTitle);
            Assert.Null(Assert.Single(h.GamesNow).PowerLimitConsentValue);
        });
    }

    private static void ClickButton(Window dialog, string name)
        => ((System.Windows.Controls.Button)dialog.FindName(name)!)
            .RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    /// <summary>Runs an operation that opens the real modal consent dialog on
    /// the STA thread, clicks it via a dispatcher timer, with a 5 s watchdog
    /// and guaranteed cleanup.</summary>
    private static T RunWithRealDialog<T>(Action<PresetPowerLimitConsentDialog> click, Func<T> operation)
    {
        bool handled = false;
        bool timedOut = false;
        Exception? failure = null;
        var timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(25),
        };
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(5000);
        timer.Tick += (_, _) =>
        {
            var dialog = System.Windows.Application.Current?.Windows
                .OfType<PresetPowerLimitConsentDialog>()
                .FirstOrDefault(w => w.IsLoaded);
            try
            {
                if (dialog is not null && !handled)
                {
                    handled = true;
                    click(dialog);
                }
                else if (DateTime.UtcNow > deadline)
                {
                    timedOut = true;
                    timer.Stop();
                    dialog?.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                timer.Stop();
                try { dialog?.Close(); } catch { }
            }
        };
        timer.Start();
        try
        {
            T result = operation();
            Assert.Null(failure);
            Assert.False(timedOut, "real modal dialog did not close within timeout");
            return result;
        }
        finally
        {
            timer.Stop();
            foreach (PresetPowerLimitConsentDialog open in System.Windows.Application.Current?.Windows
                .OfType<PresetPowerLimitConsentDialog>().ToArray() ?? [])
            {
                try { open.Close(); } catch { }
            }
        }
    }

    // ---- invalidation rules ----

    [Fact]
    public void PresetPowerLimitChange_InvalidatesConsent_AndRevertDoesNotRestore()
    {
        DevicePreset preset = Preset("Mutable", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            // Grant through the binding so the consent persists via the gate.
            h.Vm.Games.BindGameToPresetWithConsent(
                h.Vm.Games.Items.Single(), preset.Id, preset.Name, 40, allowConsent: true);
            Assert.Equal(40, h.GamesNow.Single().PowerLimitConsentValue);

            // Exercise the real preset-edit invalidation helper: a changed
            // Power Limit clears the consent and persists the games write.
            DevicePreset updated = PresetWithPowerLimit(preset, 55);
            Assert.True(h.Vm.InvalidateConsentsForPresetPowerLimit([updated], out bool revokedChanged));
            Assert.True(revokedChanged);
            GameEntry after = Assert.Single(h.GamesNow);
            Assert.Null(after.PowerLimitConsentPresetId);
            Assert.Null(after.PowerLimitConsentValue);

            // Simulate the successful preset save that follows invalidation.
            h.Vm.Presets.ReplacePresets([updated], selectId: preset.Id);

            // Reverting the preset value (55 -> 40) must NOT restore the
            // invalidated consent (re-granting needs an explicit dialog).
            DevicePreset reverted = PresetWithPowerLimit(preset, 40);
            Assert.True(h.Vm.InvalidateConsentsForPresetPowerLimit([reverted], out bool revokedRevert));
            Assert.False(revokedRevert);
            Assert.False(h.Vm.HasValidPowerLimitConsentForTest(game.Id, reverted));
            Assert.Null(Assert.Single(h.GamesNow).PowerLimitConsentPresetId);
            AppSettingsLoadResult disk = AppSettingsStore.LoadWithRecovery(h.SettingsPath);
            Assert.Null(disk.Settings.Games.Single().PowerLimitConsentPresetId);
        });
    }

    [Fact]
    public void PresetRenameOrOtherParameterChange_KeepsConsent()
    {
        DevicePreset preset = Preset("RenameMe", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            DevicePreset renamed = PresetRenamed(preset, "Renamed");
            h.Vm.Presets.ReplacePresets([renamed], selectId: preset.Id);

            Assert.True(h.Vm.HasValidPowerLimitConsentForTest(game.Id, renamed));
            Assert.Equal(preset.Id, h.GamesNow.Single().PowerLimitConsentPresetId);
        });
    }

    [Fact]
    public void PresetPowerLimitChange_InvalidatesAllBoundConsents_RegardlessOfStoredValue()
    {
        DevicePreset p1 = Preset("P1", 65, 40);
        DevicePreset p2 = Preset("P2", 65, 40);
        GameEntry stale = Game("Stale", AcPath, p1.Id, p1.Id, 33);
        GameEntry exact = Game("Exact", LmuPath, p1.Id, p1.Id, 40);
        GameEntry other = Game("Other", @"C:\Games\iR\iRacing.exe", p2.Id, p2.Id, 40);
        RunTest([p1, p2], [stale, exact, other], consentGrant: true, h =>
        {
            DevicePreset updated = PresetWithPowerLimit(p1, 55);
            Assert.True(h.Vm.InvalidateConsentsForPresetPowerLimit([updated, p2], out bool revoked));
            Assert.True(revoked);
            Assert.Equal(1, h.SaveGamesCallCount());

            List<GameEntry> live = h.GamesNow;
            Assert.Null(live.Single(g => g.Id == stale.Id).PowerLimitConsentPresetId);
            Assert.Null(live.Single(g => g.Id == stale.Id).PowerLimitConsentValue);
            Assert.Null(live.Single(g => g.Id == exact.Id).PowerLimitConsentPresetId);
            Assert.Null(live.Single(g => g.Id == exact.Id).PowerLimitConsentValue);
            Assert.Equal(p2.Id, live.Single(g => g.Id == other.Id).PowerLimitConsentPresetId);
            Assert.Equal(40, live.Single(g => g.Id == other.Id).PowerLimitConsentValue);

            AppSettingsLoadResult disk = AppSettingsStore.LoadWithRecovery(h.SettingsPath);
            Assert.Equal(AppSettingsLoadStatus.Ok, disk.Status);
            Assert.Null(disk.Settings.Games.Single(g => g.Id == stale.Id).PowerLimitConsentPresetId);
            Assert.Null(disk.Settings.Games.Single(g => g.Id == exact.Id).PowerLimitConsentPresetId);
            Assert.Equal(40, disk.Settings.Games.Single(g => g.Id == other.Id).PowerLimitConsentValue);
        });
    }

    [Fact]
    public void PresetPowerLimitChange_NoSaveDelegate_FailsClosedAndKeepsLiveEntries()
    {
        DevicePreset preset = Preset("P1", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            GameEntry liveBefore = h.Vm.Games.Items.Single().Entry;
            DevicePreset updated = PresetWithPowerLimit(preset, 55);
            Assert.False(h.Vm.InvalidateConsentsForPresetPowerLimit([updated], out bool revoked));
            Assert.False(revoked);
            Assert.Same(liveBefore, h.Vm.Games.Items.Single().Entry);
            Assert.Equal(preset.Id, liveBefore.PowerLimitConsentPresetId);
            Assert.Equal(40, liveBefore.PowerLimitConsentValue);
        }, omitSaveGames: true);
    }

    [Fact]
    public void PresetPowerLimitUpdate_GamesSaveReturnsFalse_AbortsPresetAndKeepsLiveEntries()
    {
        DevicePreset preset = Preset("P1", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            Connect(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items.Single();
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            GameEntry liveBefore = h.Vm.Games.Items.Single().Entry;

            h.Vm.UpdatePresetCommand.Execute(null);
            PumpUntil(() => h.Vm.Presets.StatusText == h.Vm.Loc["Page_Presets_Error_ConsentsSaveFailed"], "games save failure status");

            Assert.Equal(1, h.SaveGamesCallCount());
            Assert.Same(liveBefore, h.Vm.Games.Items.Single().Entry);
            Assert.Equal(preset.Id, liveBefore.PowerLimitConsentPresetId);
            Assert.Equal(40, liveBefore.PowerLimitConsentValue);
            Assert.Equal(40, h.Vm.Presets.Items.Single().Preset.GetValue(FieldId.PowerLimit));

            PresetStore.LoadResult presetsDisk = new PresetStore(Path.Combine(h.Dir, "presets.json")).Load();
            Assert.False(presetsDisk.Failed);
            Assert.Equal(40, presetsDisk.Presets.Single().GetValue(FieldId.PowerLimit));
            AppSettingsLoadResult settingsDisk = AppSettingsStore.LoadWithRecovery(h.SettingsPath);
            Assert.Equal(AppSettingsLoadStatus.Ok, settingsDisk.Status);
            Assert.Equal(preset.Id, settingsDisk.Settings.Games.Single().PowerLimitConsentPresetId);
            Assert.Equal(40, settingsDisk.Settings.Games.Single().PowerLimitConsentValue);

            AssertJournal(h, "Diag_MsgPresetConsentsSaveFailed");
            Assert.DoesNotContain(h.Vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgPresetUpdated");
        }, saveOk: false);
    }

    [Fact]
    public void PresetPowerLimitUpdate_GamesSaveThrows_AbortsPresetAndKeepsLiveEntries()
    {
        DevicePreset preset = Preset("P1", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            Connect(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items.Single();
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            GameEntry liveBefore = h.Vm.Games.Items.Single().Entry;

            h.Vm.UpdatePresetCommand.Execute(null);
            PumpUntil(() => h.Vm.Presets.StatusText == h.Vm.Loc["Page_Presets_Error_ConsentsSaveFailed"], "games save exception status");

            Assert.Equal(1, h.SaveGamesCallCount());
            Assert.Same(liveBefore, h.Vm.Games.Items.Single().Entry);
            Assert.Equal(preset.Id, liveBefore.PowerLimitConsentPresetId);
            Assert.Equal(40, liveBefore.PowerLimitConsentValue);
            Assert.Equal(40, h.Vm.Presets.Items.Single().Preset.GetValue(FieldId.PowerLimit));

            PresetStore.LoadResult presetsDisk = new PresetStore(Path.Combine(h.Dir, "presets.json")).Load();
            Assert.False(presetsDisk.Failed);
            Assert.Equal(40, presetsDisk.Presets.Single().GetValue(FieldId.PowerLimit));
            AppSettingsLoadResult settingsDisk = AppSettingsStore.LoadWithRecovery(h.SettingsPath);
            Assert.Equal(preset.Id, settingsDisk.Settings.Games.Single().PowerLimitConsentPresetId);
            AssertJournal(h, "Diag_MsgPresetConsentsSaveFailed");
        }, saveGamesOverride: _ => throw new InvalidOperationException("simulated games save failure"));
    }

    [Fact]
    public void PresetPowerLimitUpdate_PresetSaveConflict_KeepsRevokedConsents_PartialResultNoRetry()
    {
        DevicePreset preset = Preset("P1", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            Connect(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items.Single();
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;

            // External change after the store baseline -> next preset save is rejected.
            DevicePreset extra = Preset("Extra", 70, 30);
            Assert.True(
                new PresetStore(Path.Combine(h.Dir, "presets.json")).TrySaveAll([preset, extra], out string? conflictError),
                conflictError);

            h.Vm.UpdatePresetCommand.Execute(null);
            PumpUntil(() => h.Vm.Presets.StatusText == h.Vm.Loc["Page_Presets_Partial_ConsentsRevoked"], "partial result status");

            Assert.Equal(1, h.SaveGamesCallCount());
            Assert.Null(h.GamesNow.Single().PowerLimitConsentPresetId);
            Assert.Null(h.GamesNow.Single().PowerLimitConsentValue);

            AppSettingsLoadResult settingsDisk = AppSettingsStore.LoadWithRecovery(h.SettingsPath);
            Assert.Equal(AppSettingsLoadStatus.Ok, settingsDisk.Status);
            Assert.Null(settingsDisk.Settings.Games.Single().PowerLimitConsentPresetId);
            Assert.Null(settingsDisk.Settings.Games.Single().PowerLimitConsentValue);

            PresetStore.LoadResult presetsDisk = new PresetStore(Path.Combine(h.Dir, "presets.json")).Load();
            Assert.False(presetsDisk.Failed);
            Assert.Equal(40, presetsDisk.Presets.Single(p => p.Id == preset.Id).GetValue(FieldId.PowerLimit));
            Assert.Contains(presetsDisk.Presets, p => p.Name == "Extra");
            Assert.Equal(40, h.Vm.Presets.Items.Single(i => i.Id == preset.Id).Preset.GetValue(FieldId.PowerLimit));
            Assert.Contains(h.Vm.Presets.Items, i => i.Name == "Extra");
            Assert.False(h.Vm.HasValidPowerLimitConsentForTest(game.Id, preset));

            AssertJournal(h, "Diag_MsgPresetSavePartialConsentsRevoked");
            AssertJournal(h, "Diag_MsgPresetExternalChangeReloaded");
            Assert.DoesNotContain(h.Vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgPresetUpdated");
        });
    }

    [Fact]
    public void PresetPowerLimitUpdate_PresetLoadFailed_KeepsRevokedConsents_PartialResult()
    {
        DevicePreset preset = Preset("P1", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            Connect(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items.Single();
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;

            // External corruption makes the next preset save reload-fail.
            File.WriteAllText(Path.Combine(h.Dir, "presets.json"), "{ not valid json");

            h.Vm.UpdatePresetCommand.Execute(null);
            PumpUntil(() => h.Vm.Presets.StatusText == h.Vm.Loc["Page_Presets_Partial_ConsentsRevoked"], "partial result status");

            Assert.Equal(1, h.SaveGamesCallCount());
            Assert.Null(h.GamesNow.Single().PowerLimitConsentPresetId);
            AppSettingsLoadResult settingsDisk = AppSettingsStore.LoadWithRecovery(h.SettingsPath);
            Assert.Equal(AppSettingsLoadStatus.Ok, settingsDisk.Status);
            Assert.Null(settingsDisk.Settings.Games.Single().PowerLimitConsentPresetId);
            Assert.True(h.Vm.Presets.StoreLoadFailed);
            AssertJournal(h, "Diag_MsgPresetSavePartialConsentsRevoked");
            AssertJournal(h, "Diag_MsgPresetSaveFailed");
        });
    }

    [Fact]
    public void PresetRenameDuplicateAndNonPowerLimitUpdate_KeepConsent()
    {
        DevicePreset preset = Preset("P1", 65, 50);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 50);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items.Single();
            h.Vm.PresetNameDialogOverride = (_, _, _, _) => "Renamed";
            h.Vm.RenamePresetCommand.Execute(null);
            Assert.Equal("Renamed", h.Vm.Presets.Items.Single().Name);
            Assert.Equal(preset.Id, h.GamesNow.Single().PowerLimitConsentPresetId);
            Assert.Equal(50, h.GamesNow.Single().PowerLimitConsentValue);
            Assert.Equal(0, h.SaveGamesCallCount());

            h.Vm.PresetNameDialogOverride = (_, initial, _, _) => initial;
            h.Vm.DuplicatePresetCommand.Execute(null);
            Assert.Equal(2, h.Vm.Presets.Items.Count);
            Assert.Equal(preset.Id, h.GamesNow.Single().PowerLimitConsentPresetId);
            Assert.Equal(50, h.GamesNow.Single().PowerLimitConsentValue);
            Assert.Equal(0, h.SaveGamesCallCount());

            AppSettingsLoadResult afterLocal = AppSettingsStore.LoadWithRecovery(h.SettingsPath);
            Assert.Equal(preset.Id, afterLocal.Settings.Games.Single().PowerLimitConsentPresetId);
            Assert.Equal(50, afterLocal.Settings.Games.Single().PowerLimitConsentValue);

            // Update from the connected fake device: TotalEffectStrength changes
            // (65 -> 100) while Power Limit stays 50 -> consent stays valid.
            Connect(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items.Single(i => i.Id == preset.Id);
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.UpdatePresetCommand.Execute(null);
            PumpUntil(() => h.Vm.Presets.StatusText.Contains("Renamed"), "preset updated");

            DevicePreset updated = h.Vm.Presets.Items.Single(i => i.Id == preset.Id).Preset;
            Assert.Equal(100, updated.GetValue(FieldId.TotalEffectStrength));
            Assert.Equal(50, updated.GetValue(FieldId.PowerLimit));
            Assert.Equal(preset.Id, h.GamesNow.Single().PowerLimitConsentPresetId);
            Assert.Equal(50, h.GamesNow.Single().PowerLimitConsentValue);
            Assert.Equal(0, h.SaveGamesCallCount());

            AppSettingsLoadResult afterUpdate = AppSettingsStore.LoadWithRecovery(h.SettingsPath);
            Assert.Equal(preset.Id, afterUpdate.Settings.Games.Single().PowerLimitConsentPresetId);
            Assert.Equal(50, afterUpdate.Settings.Games.Single().PowerLimitConsentValue);
            Assert.True(h.Vm.HasValidPowerLimitConsentForTest(game.Id, updated));
        });
    }

    [Fact]
    public void Unbind_ClearsConsent()
    {
        DevicePreset preset = Preset("Unbind", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            GameListItemViewModel row = h.Vm.Games.Items.Single();
            h.Vm.Games.UnbindGame(row);
            GameEntry afterUnbind = Assert.Single(h.GamesNow);
            Assert.Null(afterUnbind.PresetId);
            Assert.Null(afterUnbind.PowerLimitConsentPresetId);
            Assert.Null(afterUnbind.PowerLimitConsentValue);
        });
    }

    [Fact]
    public void PresetDeletion_ClearsConsentsOfBoundGames()
    {
        DevicePreset preset = Preset("DeleteMe", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.DeletePresetCommand.Execute(h.Vm.Presets.Items[0]);
            GameEntry stored = Assert.Single(h.GamesNow);
            Assert.Null(stored.PresetId);
            Assert.Null(stored.PowerLimitConsentPresetId);
        });
    }

    // ---- auto-apply effect ----

    [Fact]
    public void AutoApply_WithValidConsent_SendsPowerLimitLast()
    {
        DevicePreset preset = Preset("AutoConsent", 65, 40); // seed Total 100, PL 50
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            Connect(h);
            h.Vm.Games.SetRunningGameIds([game.Id]);

            DeliverEdge(h, game.Id, preset.Id);

            Assert.Equal(
                [(FieldId.TotalEffectStrength, 65), (FieldId.PowerLimit, 40)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
            Assert.Equal(0, h.Channel.SaveCount);
            Assert.Equal(65, h.Channel.Visible[(FieldId.TotalEffectStrength, 0)]);
            Assert.Equal(40, h.Channel.Visible[(FieldId.PowerLimit, 0)]);
        });
    }

    [Fact]
    public void AutoApply_WithoutConsent_ExcludesPowerLimit()
    {
        DevicePreset preset = Preset("AutoNoConsent", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id);
        RunTest([preset], [game], consentGrant: false, h =>
        {
            Connect(h);
            h.Vm.Games.SetRunningGameIds([game.Id]);

            DeliverEdge(h, game.Id, preset.Id);

            Assert.Equal(
                [(FieldId.TotalEffectStrength, 65)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
            Assert.DoesNotContain(h.Channel.SentWrites, w => w.Field == FieldId.PowerLimit);
        });
    }

    [Fact]
    public void AutoApply_ReconnectWithConsent_SendsPowerLimit()
    {
        DevicePreset preset = Preset("AutoReconnect", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            Connect(h);
            h.Vm.Games.SetRunningGameIds([game.Id]);

            // Generation change while the consent is intact: the flow must
            // re-read consent live and Core still guards the generation.
            h.Channel.ReconnectAsNewGeneration();
            Assert.True(Task.Run(() => h.Session.Connect()).Result);
            PumpUntil(() => h.Vm.IsDeviceConnected, "reconnected");
            PumpMs(250);

            DeliverEdge(h, game.Id, preset.Id);
            Assert.Contains(h.Channel.SentWrites, w => w.Field == FieldId.PowerLimit);
        });
    }

    [Fact]
    public void ManagingConsent_DoesNotTouchHardware()
    {
        DevicePreset preset = Preset("NoWrites", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id, preset.Id, 40);
        RunTest([preset], [game], consentGrant: true, h =>
        {
            Connect(h);
            long before = h.Channel.SentWrites.Count;
            h.Vm.Games.RevokeGamePowerLimitConsent(h.Vm.Games.Items.Single());
            Assert.Equal(before, h.Channel.SentWrites.Count);
            Assert.Equal(0, h.Channel.SaveCount);
        });
    }

    // ---- manual regression ----

    [Fact]
    public void ManualApply_StillUsesDialogAndPowerLimit()
    {
        DevicePreset preset = Preset("Manual", 65, 40);
        GameEntry game = Game("Assetto", AcPath, preset.Id);
        RunTest([preset], [game], consentGrant: false, h =>
        {
            Connect(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Change;

            h.Vm.ApplyPresetCommand.Execute(null);
            PumpUntil(() => h.Channel.SentWrites.Count == 2, "manual writes");
            PumpMs(300);

            Assert.Equal(
                [(FieldId.TotalEffectStrength, 65), (FieldId.PowerLimit, 40)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
            Assert.Single(h.Vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgPresetApplied");
        });
    }
}
