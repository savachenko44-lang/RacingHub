using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows.Threading;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

/// <summary>E21.2-B integration/UI tests (B1: D-18, D-09; B2: D-05, UI parts of
/// D-06/D-16): coalesced generation transitions, generation-bound engineering
/// consent, unified editor/command serialization, coalesced edits, generic
/// game/consent guards with post-dialog rechecks. Fake HID only; every file
/// store uses an explicit temporary path via TestVms.</summary>
[Collection("WpfSta")]
public sealed class E212BIntegrationTests
{
    public E212BIntegrationTests() => ProcessWriteLockout.ResetForTests();

    private static void PumpUntil(Func<bool> condition, string what, int timeoutMs = 10000, Func<string>? dump = null)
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
                timer.Stop();
                frame.Continue = false;
            }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        Assert.True(condition(), $"timed out waiting for: {what}; {dump?.Invoke() ?? ""}");
    }

    private static void PumpMs(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(ms),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void ConnectNow(FFBeastSession session, MainViewModel vm)
    {
        Assert.True(Task.Run(() => session.Connect()).Result, session.LastConnectError);
        PumpUntil(() => vm.IsDeviceConnected, "device connected");
    }

    /// <summary>Runs an STA test job with the production WPF dispatcher
    /// synchronization context so async command continuations stay on the UI
    /// dispatcher instead of racing UI collections from the thread pool.</summary>
    private static void RunWpf(Action body)
    {
        StaTestHost.Run(() =>
        {
            SynchronizationContext? previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try
            {
                body();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        });
    }

    private static IDictionary PendingEdits(MainViewModel vm)
        => (IDictionary)typeof(MainViewModel)
            .GetField("_pendingEdits", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(vm)!;

    private static bool DeferredInProgress(MainViewModel vm)
        => (bool)typeof(MainViewModel)
            .GetProperty("_deferredInProgress", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(vm)!;

    private static void SetEditInProgress(MainViewModel vm, bool value)
        => typeof(MainViewModel)
            .GetProperty("_editInProgress", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, value);

    private static bool PrivateBool(MainViewModel vm, string propertyName)
        => (bool)typeof(MainViewModel)
            .GetProperty(propertyName, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(vm)!;

    private static void SetPrivateFieldBool(MainViewModel vm, string fieldName, bool value)
        => typeof(MainViewModel)
            .GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, value);

    private static bool GetPrivateFieldBool(MainViewModel vm, string fieldName)
        => (bool)typeof(MainViewModel)
            .GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(vm)!;

    private static ConfirmationRequest Confirmation(FieldId field, Guid generation)
        => new(field, 0, 10, 20, new FirmwareVersion(1, 26, 1, 1), true, generation);

    // ---------------- D-18: coalesced Disconnected→Connected ----------------

    [Fact]
    public void CoalescedGenerationChange_ClearsOldUiAndPendingEdits_AppliesNewSnapshot()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);
            Assert.True(vm.Effects.TotalEffectEditable);

            // Queued edit from generation 1 (700 ms debounce not elapsed).
            vm.Effects.TotalEffect = 42;
            Assert.Single(PendingEdits(vm));
            Assert.Equal(42L, PendingEdits(vm).Values.Cast<long>().Single());
            Guid oldGeneration = session.CurrentGeneration;

            // Both state callbacks are queued from a background thread before
            // the dispatcher runs: when they execute, both observe only the
            // final Connected/new-generation state, so the intermediate
            // Disconnected state is never processed separately.
            channel.Visible[(FieldId.TotalEffectStrength, 0)] = 77;
            Task.Run(() =>
            {
                session.DisconnectManually();
                channel.ReconnectAsNewGeneration();
                Assert.True(session.Connect());
            }).Wait();
            Assert.NotEqual(oldGeneration, session.CurrentGeneration);

            PumpMs(250); // dispatcher processes the queued state callbacks

            Assert.Empty(PendingEdits(vm));
            Assert.DoesNotContain(channel.SentWrites, w => w.Field == FieldId.TotalEffectStrength);
            Assert.Equal(77, vm.Effects.TotalEffect);
            Assert.Equal(77, vm.TotalEffectValue);
            Assert.True(vm.Effects.TotalEffectEditable);
            Assert.True(vm.SaveEnabled);
            Assert.True(vm.IsDeviceConnected);

            PumpMs(1200); // debounce window passes: old edit must never be sent
            Assert.DoesNotContain(channel.SentWrites, w => w.Field == FieldId.TotalEffectStrength);
            Assert.Equal(77, session.Snapshot!.GetValue(FieldId.TotalEffectStrength));
        });
    }

    [Fact]
    public void QueuedEdit_UpdatesUnsavedFooterWithoutQuickPresetChurn()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);

            int revisionBefore = vm.QuickDisplayRevision;
            bool savedBefore = vm.SaveEnabled;
            vm.Effects.TotalEffect = 42;

            Assert.Single(PendingEdits(vm));
            Assert.Equal(revisionBefore, vm.QuickDisplayRevision);
            Assert.Equal(savedBefore, vm.SaveEnabled);
            Assert.Equal(loc["Footer_UnsavedChanges"], vm.SaveStatusText);
            Assert.Equal("warn", vm.SaveStatusKind);

            PumpUntil(() => channel.SentWrites.Any(w =>
                w.Field == FieldId.TotalEffectStrength && w.Value == 42), "queued edit sent");
            // Generic snapshot/footer refresh uses forcePush:false when the
            // quick-selector target did not change (empty test library -> Custom).
            Assert.Equal(revisionBefore, vm.QuickDisplayRevision);
        });
    }

    [Fact]
    public void SaveDuringEditInProgress_GenerationChangeDuringFlush_AbortsWithoutSave()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);

            SetEditInProgress(vm, true); // an in-flight field write from generation 1
            Assert.True(vm.SavePendingCommand.CanExecute(null));
            MethodInfo saveMethod = typeof(MainViewModel)
                .GetMethod("SavePendingAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var saveTask = (Task)saveMethod.Invoke(vm, null)!;
            PumpMs(150);
            Assert.False(saveTask.IsCompleted); // waiting for the in-flight edit

            channel.Visible[(FieldId.TotalEffectStrength, 0)] = 77;
            Task.Run(() =>
            {
                session.DisconnectManually();
                channel.ReconnectAsNewGeneration();
                Assert.True(session.Connect());
            }).Wait();

            PumpUntil(() => saveTask.IsCompleted, "Save aborted after generation change");
            SetEditInProgress(vm, false);
            PumpMs(150);

            Assert.Equal(0, channel.SaveCount); // never sent for the new generation
            Assert.DoesNotContain(channel.SentWrites, w => w.Field == FieldId.TotalEffectStrength);
            Assert.Equal(77, session.Snapshot!.GetValue(FieldId.TotalEffectStrength));
            Assert.Equal(77, vm.Effects.TotalEffect);
            Assert.True(vm.SaveEnabled);
            Assert.True(vm.Effects.TotalEffectEditable);
        });
    }

    [Fact]
    public void SaveDuringEditInProgress_BoundedWait_TimeoutReleasesSaveWithoutSending()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);
            vm.EditFlushWaitTimeoutOverride = TimeSpan.FromMilliseconds(150);
            try
            {
                SetEditInProgress(vm, true);
                MethodInfo saveMethod = typeof(MainViewModel)
                    .GetMethod("SavePendingAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var saveTask = (Task)saveMethod.Invoke(vm, null)!;
                PumpUntil(() => saveTask.IsCompleted, "Save timeout released", 3000);

                Assert.Equal(0, channel.SaveCount);
                Assert.Empty(channel.SentWrites);
                Assert.Equal(loc["Footer_SaveFailed"], vm.SaveStatusText);
                Assert.True(vm.SaveEnabled); // no stuck lock after the bounded wait
                Assert.True(vm.Effects.TotalEffectEditable);
            }
            finally
            {
                SetEditInProgress(vm, false);
                vm.EditFlushWaitTimeoutOverride = null;
            }
        });
    }

    [Fact]
    public void BrakingPwmWarning_ReconnectDuringDialog_DoesNotStageOnNewGeneration()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);

            int warnings = 0;
            bool swapped = false;
            vm.BrakingPwmWarningOverride = () =>
            {
                warnings++;
                session.DisconnectManually();
                channel.ReconnectAsNewGeneration();
                Assert.True(session.Connect());
                swapped = true;
                return true;
            };

            var pin8 = vm.Periphery.PinsRight[3];
            pin8.SelectedIndex = pin8.OptionValues.ToList().IndexOf(8);
            PumpMs(400);

            Assert.True(swapped);
            Assert.Equal(1, warnings);
            Assert.False(session.HasPendingDeferred);
            Assert.DoesNotContain(channel.SentWrites,
                w => w.Field == FieldId.PinMode && w.Index == 7 && w.Value == 8);
            Assert.Equal("Disabled", vm.Periphery.PinsRight[3].ValueText);
        });
    }

    // ---------------- D-09: engineering confirmation generation binding ----------------

    [Fact]
    public void EngineeringConfirmation_GenerationBound_ReconnectDuringDialogDoesNotLeak()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(200);

            Guid gen1 = session.CurrentGeneration;
            Assert.NotEqual(Guid.Empty, gen1);
            int dialogs = 0;
            vm.ConfirmationDialogOverride = (_, _, _, _) =>
            {
                dialogs++;
                // Reconnect while the dialog is open.
                session.DisconnectManually();
                channel.ReconnectAsNewGeneration();
                Assert.True(session.Connect());
                return true;
            };

            // Dialog returns true, but the generation changed under it: denied.
            Assert.Equal(ConfirmationDecision.Denied,
                vm.Confirm(Confirmation(FieldId.PGain, gen1)));
            Assert.Equal(1, dialogs);
            Guid gen2 = session.CurrentGeneration;
            Assert.NotEqual(gen1, gen2);

            // A stale-generation request is denied without any dialog.
            Assert.Equal(ConfirmationDecision.Denied,
                vm.Confirm(Confirmation(FieldId.PGain, gen1)));
            Assert.Equal(1, dialogs);

            // The new connection needs its own consent (old grant never leaks).
            Guid? grantGeneration = null;
            vm.ConfirmationDialogOverride = (_, _, _, _) =>
            {
                dialogs++;
                grantGeneration = gen2;
                return true;
            };
            Assert.Equal(ConfirmationDecision.Granted,
                vm.Confirm(Confirmation(FieldId.PGain, gen2)));
            Assert.Equal(2, dialogs);
            Assert.Equal(gen2, grantGeneration);

            // Latch is scoped to this generation.
            Assert.Equal(ConfirmationDecision.Granted,
                vm.Confirm(Confirmation(FieldId.IGain, gen2)));
            Assert.Equal(2, dialogs);

            // A later reconnect resets the latch; the old generation stays denied.
            session.DisconnectManually();
            channel.ReconnectAsNewGeneration();
            Assert.True(session.Connect());
            PumpMs(150);
            Guid gen3 = session.CurrentGeneration;
            Assert.NotEqual(gen2, gen3);

            Assert.Equal(ConfirmationDecision.Denied,
                vm.Confirm(Confirmation(FieldId.IGain, gen2)));
            Assert.Equal(2, dialogs);
            Assert.Equal(ConfirmationDecision.Granted,
                vm.Confirm(Confirmation(FieldId.IGain, gen3)));
            Assert.Equal(3, dialogs);
        });
    }

    // ---------------- D-05: unified editor/command serialization ----------------

    [Fact]
    public void SaveInFlight_LocksEditorsAndCommands_UnlocksAfterVerifiedReconnect()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var initial = new AppSettings
            {
                Language = "en",
                Games =
                [
                    new GameEntry { Id = Guid.NewGuid(), Name = "AC", ExecutablePath = @"C:\Games\ac.exe" },
                ],
            };
            int savedGames = 0;
            var vm = TestVms.Create(
                loc, "settings", _ => { }, _ => { },
                session, 15.0, _ => { },
                initialAppSettings: initial,
                saveGames: _ => { savedGames++; return true; });
            ConnectNow(session, vm);
            PumpMs(250);

            GameListItemViewModel gameRow = vm.Games.Items[0];
            Assert.True(vm.Effects.TotalEffectEditable);
            Assert.True(vm.Engineering.PGainEditable);
            Assert.True(vm.Periphery.PinsLeft[0].IsEditable);
            Assert.True(vm.SaveEnabled);
            Assert.True(vm.CanResetCenter);
            Assert.True(vm.CanRebootDevice);
            Assert.True(vm.Games.AddGameCommand.CanExecute(null));
            Assert.True(vm.Games.DeleteGameCommand.CanExecute(gameRow));
            Assert.True(vm.CanSwitchToDfu);

            int saveChanged = 0, centerChanged = 0, rebootChanged = 0, dfuChanged = 0, gamesAddChanged = 0;
            vm.SavePendingCommand.CanExecuteChanged += (_, _) => saveChanged++;
            vm.ResetCenterCommand.CanExecuteChanged += (_, _) => centerChanged++;
            vm.RebootDeviceCommand.CanExecuteChanged += (_, _) => rebootChanged++;
            vm.SwitchToDfuCommand.CanExecuteChanged += (_, _) => dfuChanged++;
            vm.Games.AddGameCommand.CanExecuteChanged += (_, _) => gamesAddChanged++;
            int saveChangedBefore = saveChanged, centerChangedBefore = centerChanged;
            int rebootChangedBefore = rebootChanged, dfuChangedBefore = dfuChanged;
            int gamesAddChangedBefore = gamesAddChanged;

            channel.SaveDelay = TimeSpan.FromMilliseconds(900);
            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveInProgress, "Save entered fake send");

            // While Save is in flight: editors locked, conflicting commands
            // unavailable, direct calls are rejected without dialogs or writes.
            Assert.False(vm.Effects.TotalEffectEditable);
            Assert.False(vm.Engineering.PGainEditable);
            Assert.False(vm.Periphery.PinsLeft[0].IsEditable);
            Assert.False(vm.SaveEnabled);
            Assert.False(vm.CanSavePending);
            Assert.False(vm.CanResetCenter);
            Assert.False(vm.CanRebootDevice);
            Assert.False(vm.CanSwitchToDfu);
            Assert.False(vm.Games.AddGameCommand.CanExecute(null));
            Assert.False(vm.Games.DeleteGameCommand.CanExecute(gameRow));
            Assert.True(saveChanged > saveChangedBefore, "SavePending CanExecuteChanged not raised on lock");
            Assert.True(centerChanged > centerChangedBefore, "Center CanExecuteChanged not raised on lock");
            Assert.True(rebootChanged > rebootChangedBefore, "Reboot CanExecuteChanged not raised on lock");
            Assert.True(dfuChanged > dfuChangedBefore, "DFU CanExecuteChanged not raised on lock");
            Assert.True(gamesAddChanged > gamesAddChangedBefore, "Games AddGame CanExecuteChanged not raised on lock");

            int dialogs = 0;
            vm.Games.EditDialogProvider = _ =>
            {
                dialogs++;
                return new GameEditResult("New", @"C:\Games\new.exe");
            };
            vm.ResetCenterCommand.Execute(null);
            vm.Games.AddGameCommand.Execute(null);
            PumpMs(100);
            Assert.Empty(channel.GenericCommands);
            Assert.Equal(0, dialogs);
            Assert.Equal(0, savedGames);

            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            PumpMs(150);
            Assert.Equal(loc["Footer_Saving"], vm.SaveStatusText);
            Assert.False(vm.Effects.TotalEffectEditable);
            Assert.False(vm.SaveEnabled);
            Assert.False(vm.CanResetCenter);

            int saveChangedLocked = saveChanged, centerChangedLocked = centerChanged;
            int rebootChangedLocked = rebootChanged, dfuChangedLocked = dfuChanged;
            int gamesAddChangedLocked = gamesAddChanged;

            // Finish the expected post-Save reboot; verification resolves.
            channel.RaiseDisconnected();
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
            channel.PowerCycle();
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_Saved"], "Saved after reconnect");
            PumpMs(200);
            channel.SaveDelay = TimeSpan.Zero;

            Assert.True(vm.Effects.TotalEffectEditable);
            Assert.True(vm.Engineering.PGainEditable);
            Assert.True(vm.Periphery.PinsLeft[0].IsEditable);
            Assert.True(vm.SaveEnabled);
            Assert.True(vm.CanResetCenter);
            Assert.True(vm.CanRebootDevice);
            Assert.True(vm.CanSwitchToDfu);
            Assert.True(vm.Games.AddGameCommand.CanExecute(null));
            Assert.True(vm.Games.DeleteGameCommand.CanExecute(vm.Games.Items[0]));
            Assert.True(saveChanged > saveChangedLocked, "SavePending CanExecuteChanged not raised on unlock");
            Assert.True(centerChanged > centerChangedLocked, "Center CanExecuteChanged not raised on unlock");
            Assert.True(rebootChanged > rebootChangedLocked, "Reboot CanExecuteChanged not raised on unlock");
            Assert.True(dfuChanged > dfuChangedLocked, "DFU CanExecuteChanged not raised on unlock");
            Assert.True(gamesAddChanged > gamesAddChangedLocked, "Games AddGame CanExecuteChanged not raised on unlock");

            // Commands recovered: adding a game works again.
            vm.Games.AddGameCommand.Execute(null);
            Assert.Equal(1, dialogs);
            Assert.Equal(1, savedGames);
            Assert.Equal(2, vm.Games.Items.Count);
        });
    }

    [Fact]
    public void PendingEdits_CoalesceToLastValue_FlushBeforeSave_NoStaleWrites()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);

            // Rapid slider edits coalesce; only the last value is queued.
            vm.Effects.TotalEffect = 41;
            vm.Effects.TotalEffect = 42;
            vm.Effects.TotalEffect = 43;
            Assert.Equal(43, vm.Effects.TotalEffect);
            Assert.Single(PendingEdits(vm));
            Assert.Equal(43L, PendingEdits(vm).Values.Cast<long>().Single());

            // Save flushes the coalesced edit first, then sends Save.
            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            Assert.Equal(new long[] { 43 },
                channel.SentWrites.Where(w => w.Field == FieldId.TotalEffectStrength).Select(w => w.Value).ToArray());

            channel.RaiseDisconnected();
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
            channel.PowerCycle();
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_Saved"], "Saved after reconnect");

            Assert.Equal(43, vm.Effects.TotalEffect);
            Assert.Equal(43, session.Snapshot!.GetValue(FieldId.TotalEffectStrength));
        });
    }

    [Fact]
    public void SetEditorsLocked_OnlyTogglesAvailability_PreservesPendingAndEditorValues()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);

            double pGain = vm.Engineering.PGain;
            vm.Effects.TotalEffect = 43; // pending, debounce not elapsed

            vm.Effects.SetEditorsLocked(true);
            vm.Engineering.SetEditorsLocked(true);
            vm.Periphery.SetEditorsLocked(true);
            Assert.False(vm.Effects.TotalEffectEditable);
            Assert.False(vm.Engineering.PGainEditable);
            Assert.False(vm.Periphery.PinsLeft[0].IsEditable);
            Assert.Equal(43, vm.Effects.TotalEffect); // pending value preserved, not reset
            Assert.Equal(pGain, vm.Engineering.PGain);
            Assert.Single(PendingEdits(vm));

            vm.Effects.SetEditorsLocked(false);
            vm.Engineering.SetEditorsLocked(false);
            vm.Periphery.SetEditorsLocked(false);
            Assert.True(vm.Effects.TotalEffectEditable);
            Assert.True(vm.Engineering.PGainEditable);
            Assert.True(vm.Periphery.PinsLeft[0].IsEditable);
            Assert.Equal(43, vm.Effects.TotalEffect);
            Assert.Equal(pGain, vm.Engineering.PGain);

            // The pending coalesced edit still reaches the device.
            PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.TotalEffectStrength && w.Value == 43),
                "pending edit applied after unlock");
            Assert.Equal(43, channel.Visible[(FieldId.TotalEffectStrength, 0)]);
        });
    }

    [Fact]
    public void ActiveDeferredStaging_DoesNotToggleVisualAvailability()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);

            Assert.True(vm.Engineering.EnableForcesEditable);
            Assert.True(vm.Periphery.PinsLeft[0].IsEditable);
            Assert.True(vm.SaveEnabled);
            Assert.True(vm.CanResetCenter);
            Assert.True(vm.CanRebootDevice);
            Assert.True(vm.CanSwitchToDfu);
            Assert.True(vm.Games.AddGameCommand.CanExecute(null));

            channel.SendDelay = TimeSpan.FromMilliseconds(900);
            vm.Engineering.EnableForcesOn = false; // starts deferred staging packet
            Assert.True(DeferredInProgress(vm));

            // E21.2-B v3: active short deferred staging is safety-serialized but
            // must not flip any visual IsEnabled/CanExecute.
            Assert.True(vm.Engineering.EnableForcesEditable);
            Assert.True(vm.Periphery.PinsLeft[0].IsEditable);
            Assert.True(vm.SaveEnabled);
            Assert.True(vm.CanResetCenter);
            Assert.True(vm.CanRebootDevice);
            Assert.True(vm.CanSwitchToDfu);
            Assert.True(vm.Games.AddGameCommand.CanExecute(null));
            Assert.True(vm.CanImportPreset);
            Assert.True(vm.CanManagePresetGameBindings);

            PumpUntil(() => session.HasPendingDeferred, "deferred staged");
            PumpUntil(() => !DeferredInProgress(vm), "deferred staging finished");
            PumpMs(150);
            channel.SendDelay = TimeSpan.Zero;

            Assert.True(vm.Engineering.EnableForcesEditable);
            Assert.True(vm.Periphery.PinsLeft[0].IsEditable);
            Assert.True(vm.SaveEnabled);
            Assert.True(vm.CanResetCenter);
            Assert.True(vm.CanRebootDevice);
            Assert.True(vm.CanSwitchToDfu);
            Assert.True(vm.Games.AddGameCommand.CanExecute(null));
        });
    }

    [Fact]
    public void ManualCommands_StayAvailableDuringInFlightEdit_AndRealConflictStillBlocks()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);

            using var gate = new ManualResetEventSlim(false);
            channel.SendGate = gate;
            channel.SendEntered = false;
            try
            {
                vm.Effects.TotalEffect = 43;
                PumpUntil(() => channel.SendEntered, "field write entered fake channel", 8000);
                Assert.True(PrivateBool(vm, "_editInProgress"));

                // No button flicker: manual command availability does not flip
                // while an ordinary field write is in flight.
                Assert.True(vm.CanResetCenter);
                Assert.True(vm.CanRebootDevice);
                Assert.True(vm.CanSwitchToDfu);
                Assert.True(vm.ResetCenterCommand.CanExecute(null));
                Assert.True(vm.RebootDeviceCommand.CanExecute(null));
                Assert.True(vm.SwitchToDfuCommand.CanExecute(null));
            }
            finally
            {
                gate.Set();
                channel.SendGate = null;
            }
            PumpUntil(() => !PrivateBool(vm, "_editInProgress"), "field write completed");
            PumpMs(150);
            Assert.True(vm.CanResetCenter);
            Assert.True(vm.CanRebootDevice);
            Assert.True(vm.CanSwitchToDfu);
        });
    }

    [Fact]
    public void ResetCenter_WhileInFlightEdit_WaitsThenSendsWithoutFlushingDebounceEdits()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);

            using var gate = new ManualResetEventSlim(false);
            channel.SendGate = gate;
            channel.SendEntered = false;
            try
            {
                vm.Effects.TotalEffect = 43;
                PumpUntil(() => channel.SendEntered, "field write entered fake channel", 8000);
                Assert.True(PrivateBool(vm, "_editInProgress"));

                vm.ResetCenterCommand.Execute(null);
                PumpMs(150);
                Assert.True(vm.IsCenterInProgress);
                Assert.Empty(channel.GenericCommands); // waiting, not dropped or sent concurrently
                // v3: no visual availability toggle, including own Center button.
                Assert.True(vm.Effects.TotalEffectEditable);
                Assert.True(vm.SaveEnabled);
                Assert.True(vm.CanResetCenter);
                Assert.True(vm.CanRebootDevice);
                Assert.True(vm.CanSwitchToDfu);
                Assert.True(vm.ResetCenterCommand.CanExecute(null));

                gate.Set();
                channel.SendGate = null;
            }
            finally
            {
                gate.Set();
                channel.SendGate = null;
            }

            PumpUntil(() => channel.GenericCommands.Contains((byte)0x04), "center sent after in-flight edit");
            PumpUntil(() => !vm.IsCenterInProgress, "center flag released");
            PumpMs(100);

            Assert.Contains(channel.SentWrites, w => w.Field == FieldId.TotalEffectStrength && w.Value == 43);
            Assert.True(vm.CanResetCenter);
            Assert.NotEqual(loc["Footer_SaveFailed"], vm.SaveStatusText);
        });
    }

    [Fact]
    public void Reboot_WhileInFlightEdit_WaitsThenSends_AndReleasesFlag()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);
            int confirmDialogs = 0;
            vm.ConfirmationDialogOverride = (_, _, _, _) => { confirmDialogs++; return true; };

            using var gate = new ManualResetEventSlim(false);
            channel.SendGate = gate;
            channel.SendEntered = false;
            try
            {
                vm.Effects.TotalEffect = 43;
                PumpUntil(() => channel.SendEntered, "field write entered fake channel", 8000);

                vm.RebootDeviceCommand.Execute(null);
                PumpMs(150);
                Assert.True(PrivateBool(vm, "_rebootInProgress"));
                Assert.Empty(channel.GenericCommands);
                Assert.True(vm.Effects.TotalEffectEditable);
                Assert.True(vm.SaveEnabled);
                Assert.True(vm.CanResetCenter);
                Assert.True(vm.CanRebootDevice);
                Assert.True(vm.CanSwitchToDfu);
                Assert.True(vm.RebootDeviceCommand.CanExecute(null));

                // Repeated click while active is rejected visibly, no second dialog/queue.
                vm.RebootDeviceCommand.Execute(null);
                PumpMs(80);
                Assert.Equal(1, confirmDialogs);
                Assert.Equal(loc["Footer_WaitOperation"], vm.FooterStatusText);
                Assert.Empty(channel.GenericCommands);

                gate.Set();
                channel.SendGate = null;
            }
            finally
            {
                gate.Set();
                channel.SendGate = null;
            }

            PumpUntil(() => channel.GenericCommands.Contains((byte)0x01), "Reboot sent after in-flight edit");
            PumpUntil(() => !PrivateBool(vm, "_rebootInProgress"), "Reboot flag released");
            Assert.Contains(channel.SentWrites, w => w.Field == FieldId.TotalEffectStrength && w.Value == 43);
            Assert.Contains(vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgRebootSent");
        });
    }

    [Fact]
    public void SwitchToDfu_WhileInFlightEdit_WaitsThenSends_AndReleasesFlag()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            int confirmDialogs = 0;
            var vm = TestVms.Create(
                loc, "engineering", _ => { }, _ => { },
                session, 15.0, _ => { },
                confirmDfu: () => { confirmDialogs++; return true; });
            ConnectNow(session, vm);
            PumpMs(250);

            using var gate = new ManualResetEventSlim(false);
            channel.SendGate = gate;
            channel.SendEntered = false;
            try
            {
                vm.Effects.TotalEffect = 43;
                PumpUntil(() => channel.SendEntered, "field write entered fake channel", 8000);

                vm.SwitchToDfuCommand.Execute(null);
                PumpMs(150);
                Assert.True(PrivateBool(vm, "_dfuInProgress"));
                Assert.Empty(channel.GenericCommands);
                Assert.True(vm.Effects.TotalEffectEditable);
                Assert.True(vm.SaveEnabled);
                Assert.True(vm.CanResetCenter);
                Assert.True(vm.CanRebootDevice);
                Assert.True(vm.CanSwitchToDfu);
                Assert.True(vm.SwitchToDfuCommand.CanExecute(null));

                vm.SwitchToDfuCommand.Execute(null);
                PumpMs(80);
                Assert.Equal(1, confirmDialogs);
                Assert.Equal(loc["Footer_WaitOperation"], vm.FooterStatusText);
                Assert.Empty(channel.GenericCommands);

                gate.Set();
                channel.SendGate = null;
            }
            finally
            {
                gate.Set();
                channel.SendGate = null;
            }

            PumpUntil(() => channel.GenericCommands.Contains((byte)0x03), "DFU sent after in-flight edit");
            PumpUntil(() => !PrivateBool(vm, "_dfuInProgress"), "DFU flag released");
            Assert.Contains(channel.SentWrites, w => w.Field == FieldId.TotalEffectStrength && w.Value == 43);
            Assert.Contains(vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgDfuSent");
        });
    }

    [Fact]
    public void ResetCenter_InFlightWaitTimeout_ReportsFailureAndReleasesFlag()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);
            vm.EditFlushWaitTimeoutOverride = TimeSpan.FromMilliseconds(150);
            try
            {
                SetEditInProgress(vm, true);
                vm.ResetCenterCommand.Execute(null);
                PumpUntil(() => vm.SaveStatusText == loc["Footer_SaveFailed"],
                    "center wait timeout failure footer", 3000);
                PumpUntil(() => !vm.IsCenterInProgress, "center flag released after timeout");
                Assert.Empty(channel.GenericCommands);
                Assert.Contains(vm.Diagnostics.VisibleEntries, e =>
                    e.MessageKey == "Diag_MsgCommandFailed"
                    && e.FormatArgs is { } args
                    && args.Any(a => a?.ToString() == "ResetCenter"));
            }
            finally
            {
                SetEditInProgress(vm, false);
                vm.EditFlushWaitTimeoutOverride = null;
            }
        });
    }

    [Fact]
    public void Reboot_InFlightWaitTimeout_ReportsFailureAndReleasesFlag()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);
            vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            vm.EditFlushWaitTimeoutOverride = TimeSpan.FromMilliseconds(150);
            try
            {
                SetEditInProgress(vm, true);
                vm.RebootDeviceCommand.Execute(null);
                PumpUntil(() => !PrivateBool(vm, "_rebootInProgress"),
                    "Reboot flag released after wait timeout", 3000);
                PumpMs(100);

                Assert.Empty(channel.GenericCommands);
                Assert.Equal(loc["Footer_SaveFailed"], vm.SaveStatusText);
                Assert.Contains(vm.Diagnostics.VisibleEntries, e =>
                    e.MessageKey == "Diag_MsgCommandFailed"
                    && e.FormatArgs is { } args
                    && args.Any(a => a?.ToString() == "Reboot"));
            }
            finally
            {
                SetEditInProgress(vm, false);
                vm.EditFlushWaitTimeoutOverride = null;
            }
        });
    }

    [Fact]
    public void SwitchToDfu_InFlightWaitTimeout_ReportsFailureAndReleasesFlag()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(
                loc, "engineering", _ => { }, _ => { },
                session, 15.0, _ => { },
                confirmDfu: () => true);
            ConnectNow(session, vm);
            PumpMs(250);
            vm.EditFlushWaitTimeoutOverride = TimeSpan.FromMilliseconds(150);
            try
            {
                SetEditInProgress(vm, true);
                vm.SwitchToDfuCommand.Execute(null);
                PumpUntil(() => !PrivateBool(vm, "_dfuInProgress"),
                    "DFU flag released after wait timeout", 3000);
                PumpMs(100);

                Assert.Empty(channel.GenericCommands);
                Assert.Contains(vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgDfuFailed");
            }
            finally
            {
                SetEditInProgress(vm, false);
                vm.EditFlushWaitTimeoutOverride = null;
            }
        });
    }

    [Fact]
    public void ResetCenter_GenerationChangeDuringWait_AbortsVisiblyWithoutSend()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);
            vm.EditFlushWaitTimeoutOverride = TimeSpan.FromSeconds(3);
            try
            {
                SetEditInProgress(vm, true);
                vm.ResetCenterCommand.Execute(null);
                PumpMs(100);
                Assert.True(vm.IsCenterInProgress);

                channel.Visible[(FieldId.TotalEffectStrength, 0)] = 77;
                Task.Run(() =>
                {
                    session.DisconnectManually();
                    channel.ReconnectAsNewGeneration();
                    Assert.True(session.Connect());
                }).Wait();
                PumpUntil(() => !vm.IsCenterInProgress, "center aborted on generation change", 4000);
                SetEditInProgress(vm, false);
                PumpMs(150);

                Assert.Empty(channel.GenericCommands);
                Assert.Contains(vm.Diagnostics.VisibleEntries, e =>
                    e.MessageKey == "Diag_MsgCommandFailed"
                    && e.FormatArgs is { } args
                    && args.Any(a => a?.ToString() == "ResetCenter"));
                Assert.Equal(77, vm.Effects.TotalEffect);
                Assert.True(vm.CanResetCenter);
            }
            finally
            {
                SetEditInProgress(vm, false);
                vm.EditFlushWaitTimeoutOverride = null;
            }
        });
    }

    [Fact]
    public void EditInProgress_IsExcludedFromHasConflictingOperation_ButIncludedInHasActiveOperation()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);

            using var gate = new ManualResetEventSlim(false);
            channel.SendGate = gate;
            channel.SendEntered = false;
            try
            {
                vm.Effects.TotalEffect = 43;
                PumpUntil(() => channel.SendEntered, "field write entered fake channel", 8000);
                Assert.True(PrivateBool(vm, "_editInProgress"));
                // Exact v2 semantics preserved: edit batch is not a safety
                // conflict for Save/Apply/manual commands (they wait for it),
                // but remains part of HasActiveOperation/HasNonEditActiveOperation.
                Assert.False(PrivateBool(vm, "HasConflictingOperation"));
                Assert.True(vm.HasActiveOperation);
                Assert.True(PrivateBool(vm, "HasNonEditActiveOperation"));
                Assert.True(PrivateBool(vm, "IsEditPipelineBlocked"));
                Assert.False(PrivateBool(vm, "IsEditorLocked"));
            }
            finally
            {
                gate.Set();
                channel.SendGate = null;
            }
            PumpUntil(() => !PrivateBool(vm, "_editInProgress"), "field write completed");
        });
    }

    [Fact]
    public void ShortOperationConflict_ShowsVisibleWait_NoAccumulation_AndEditsCoalesce()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);

            using var gate = new ManualResetEventSlim(false);
            channel.SendGate = gate;
            channel.SendEntered = false;
            try
            {
                vm.Engineering.EnableForcesOn = false;
                PumpUntil(() => channel.SendEntered, "deferred staging entered fake channel", 8000);
                Assert.True(DeferredInProgress(vm));

                // Visual availability stays stable while a conflicting short
                // command is rejected visibly (no wait/queue/accumulation).
                vm.ResetCenterCommand.Execute(null);
                PumpMs(80);
                Assert.Empty(channel.GenericCommands);
                Assert.False(vm.IsCenterInProgress);
                Assert.Equal(loc["Footer_WaitOperation"], vm.FooterStatusText);

                vm.SavePendingCommand.Execute(null);
                PumpMs(80);
                Assert.Equal(0, channel.SaveCount);
                Assert.False(PrivateBool(vm, "_saveInProgress"));

                // A queued coalesced edit during the same short operation is
                // accepted and waits for the operation to finish.
                vm.Effects.TotalEffect = 43;
                Assert.Equal(43, vm.Effects.TotalEffect);
                PumpMs(800); // timer tick fires while deferred staging is active
                Assert.DoesNotContain(channel.SentWrites, w => w.Field == FieldId.TotalEffectStrength);

                gate.Set();
                channel.SendGate = null;
            }
            finally
            {
                gate.Set();
                channel.SendGate = null;
            }

            PumpUntil(() => !DeferredInProgress(vm), "deferred staging finished");
            PumpUntil(() => vm.FooterStatusText != loc["Footer_WaitOperation"],
                "busy notification cleared after operation");
            PumpUntil(() => channel.SentWrites.Any(w =>
                    w.Field == FieldId.TotalEffectStrength && w.Value == 43),
                "coalesced edit applied after short operation", 8000);

            // The rejected click was not queued: still no Center or Save.
            Assert.DoesNotContain((byte)0x04, channel.GenericCommands);
            Assert.Equal(0, channel.SaveCount);

            // A fresh click now executes normally.
            vm.ResetCenterCommand.Execute(null);
            PumpUntil(() => channel.GenericCommands.Contains((byte)0x04), "fresh Center click executes");
        });
    }

    [Fact]
    public void ShortOperationConflict_GamesVisualAvailable_InternalGuardStillBlocksVisibly()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            int saved = 0;
            var initial = new AppSettings
            {
                Language = "en",
                Games =
                [
                    new GameEntry { Id = Guid.NewGuid(), Name = "AC", ExecutablePath = @"C:\Games\ac.exe" },
                ],
            };
            var vm = TestVms.Create(
                loc, "settings", _ => { }, _ => { },
                session, 15.0, _ => { },
                initialAppSettings: initial,
                saveGames: _ => { saved++; return true; });
            ConnectNow(session, vm);
            PumpMs(250);
            int dialogs = 0;
            vm.Games.EditDialogProvider = _ =>
            {
                dialogs++;
                return new GameEditResult("New", @"C:\Games\new.exe");
            };

            using var gate = new ManualResetEventSlim(false);
            channel.SendGate = gate;
            channel.SendEntered = false;
            try
            {
                vm.Engineering.EnableForcesOn = false;
                PumpUntil(() => channel.SendEntered, "deferred staging entered fake channel", 8000);
                Assert.True(DeferredInProgress(vm));
                Assert.True(vm.Games.AddGameCommand.CanExecute(null)); // visual stable

                vm.Games.AddGameCommand.Execute(null);
                PumpMs(80);
                Assert.Equal(0, dialogs); // internal safety guard not weakened
                Assert.Equal(0, saved);
                Assert.Equal(loc["Footer_WaitOperation"], vm.FooterStatusText);

                gate.Set();
                channel.SendGate = null;
            }
            finally
            {
                gate.Set();
                channel.SendGate = null;
            }

            PumpUntil(() => !DeferredInProgress(vm), "deferred staging finished");
            PumpUntil(() => vm.FooterStatusText != loc["Footer_WaitOperation"], "busy notification cleared");
            vm.Games.AddGameCommand.Execute(null);
            Assert.Equal(1, dialogs);
            Assert.Equal(1, saved);
        });
    }

    [Fact]
    public void PresetActualWrite_KeepsVisualAvailability_GuardsBlock_AndPendingEditSurvivesSnapshot()
    {
        RunWpf(() =>
        {
            string dir = TestIsolation.CreateTempDirectory("RacingHubPresetWriteLock");
            try
            {
                var store = new PresetStore(Path.Combine(dir, "presets.json"));
                DevicePreset preset = DevicePreset.Create(Guid.NewGuid(), "ApplyKeepVisual",
                [
                    new(FieldId.TotalEffectStrength, 65),
                    new(FieldId.PowerLimit, 50),
                ]);
                Assert.True(store.TrySaveAll([preset], out string? error), error);

                var channel = new FakeHidChannel(registered: true);
                using var session = new FFBeastSession(new FakeHidTransport(channel));
                var loc = new LocalizationService("en");
                var vm = TestVms.Create(
                    loc, "presets", _ => { }, _ => { },
                    session, 15.0, _ => { },
                    presetStore: store,
                    initialAppSettings: new AppSettings { Language = "en" });
                int gameDialogs = 0;
                vm.Games.EditDialogProvider = _ => { gameDialogs++; return null; };
                ConnectNow(session, vm);
                PumpMs(250);
                vm.Presets.SelectedItem = vm.Presets.Items[0];
                vm.ConfirmationDialogOverride = (_, _, _, _) => true;

                channel.SendDelay = TimeSpan.FromMilliseconds(900);
                channel.SendEntered = false;
                vm.ApplyPresetCommand.Execute(null);
                PumpUntil(() => channel.SendEntered, "preset write entered fake channel", 8000);
                Assert.True(PrivateBool(vm, "_presetOperationInProgress"));
                Assert.False(PrivateBool(vm, "IsEditorLocked"));
                Assert.True(vm.Effects.TotalEffectEditable);
                Assert.True(vm.Engineering.PowerLimitEditable);
                Assert.True(vm.Periphery.PinsLeft[0].IsEditable);
                Assert.True(vm.SaveEnabled);
                Assert.True(vm.CanResetCenter);
                Assert.True(vm.CanRebootDevice);
                Assert.True(vm.CanSwitchToDfu);
                Assert.True(vm.CanImportPreset);
                Assert.True(vm.CanManagePresetGameBindings);
                Assert.True(vm.Games.CanMutateGames);

                // Internal guards still reject conflicting commands immediately
                // with the existing wait notification; nothing extra is sent.
                vm.ApplyPresetCommand.Execute(null);
                vm.SavePendingCommand.Execute(null);
                vm.ResetCenterCommand.Execute(null);
                vm.Games.AddGameCommand.Execute(null);
                PumpMs(80);
                Assert.Equal(loc["Footer_WaitOperation"], vm.FooterStatusText);
                Assert.Equal(0, channel.SaveCount);
                Assert.Empty(channel.GenericCommands);
                Assert.Equal(0, gameDialogs);

                // A coalesced edit made during the preset write is queued and
                // survives the ShowSnapshot after TryApplyPreset: UI keeps 43
                // and the value is applied after the preset operation finishes.
                vm.Effects.TotalEffect = 43;
                Assert.Equal(43, vm.Effects.TotalEffect);
                Assert.Single(PendingEdits(vm));

                PumpUntil(() => !PrivateBool(vm, "_presetOperationInProgress"),
                    "preset write finished");
                // Deterministic proof that ShowSnapshot kept the pending desired
                // value/queue, before the debounced write can fire: block the
                // pending edit's own write at the fake channel.
                using var pendingGate = new ManualResetEventSlim(false);
                channel.SendDelay = TimeSpan.Zero;
                channel.SendGate = pendingGate;
                channel.SendEntered = false;
                try
                {
                    Assert.Equal(43, vm.Effects.TotalEffect); // ShowSnapshot kept pending desired value
                    Assert.Single(PendingEdits(vm));

                    Assert.True(vm.Effects.TotalEffectEditable);
                    Assert.True(vm.Engineering.PowerLimitEditable);
                    Assert.True(vm.Periphery.PinsLeft[0].IsEditable);
                    Assert.True(vm.SaveEnabled);
                    Assert.True(vm.CanResetCenter);
                    Assert.True(vm.CanRebootDevice);
                    Assert.True(vm.CanSwitchToDfu);
                    Assert.True(vm.CanImportPreset);
                    Assert.True(vm.CanManagePresetGameBindings);
                    Assert.True(vm.Games.CanMutateGames);

                    PumpUntil(() => channel.SendEntered, "pending edit write entered fake channel", 8000);
                    Assert.Equal(43, vm.Effects.TotalEffect);
                    Assert.DoesNotContain(channel.SentWrites,
                        w => w.Field == FieldId.TotalEffectStrength && w.Value == 43);
                }
                finally
                {
                    pendingGate.Set();
                    channel.SendGate = null;
                    channel.SendEntered = false;
                }
                PumpUntil(() => channel.SentWrites.Any(w =>
                        w.Field == FieldId.TotalEffectStrength && w.Value == 43)
                    && channel.Visible[(FieldId.TotalEffectStrength, 0)] == 43,
                    "pending edit applied after preset write", 8000);
                PumpUntil(() => vm.FooterStatusText != loc["Footer_WaitOperation"],
                    "wait notification cleared after preset operation");

                // CreatePreset capture/flush/file phase is not a visual lock.
                vm.PresetNameDialogOverride = (_, initial, _, _) => "CreatedWhileShort";
                using var gate = new ManualResetEventSlim(false);
                channel.SendGate = gate;
                channel.SendEntered = false;
                try
                {
                    // Hold an in-flight edit so CreatePreset awaits Flush while
                    // _presetOperationInProgress is true.
                    vm.Effects.TotalEffect = 44;
                    PumpUntil(() => channel.SendEntered, "edit write entered fake channel", 8000);
                    vm.CreatePresetCommand.Execute(null);
                    PumpMs(120);
                    Assert.True(PrivateBool(vm, "_presetOperationInProgress"));
                    Assert.True(vm.Effects.TotalEffectEditable);
                    Assert.True(vm.SaveEnabled);
                    Assert.True(vm.CanResetCenter);
                    Assert.True(vm.CanRebootDevice);
                    Assert.True(vm.CanSwitchToDfu);
                    Assert.True(vm.CanImportPreset);

                    gate.Set();
                    channel.SendGate = null;
                }
                finally
                {
                    gate.Set();
                    channel.SendGate = null;
                }
                PumpUntil(() => !PrivateBool(vm, "_presetOperationInProgress"),
                    "create preset finished", 8000);
                PumpMs(150);
                Assert.Contains(vm.Presets.Items, p => p.Name == "CreatedWhileShort");
            }
            finally
            {
                TestIsolation.DeleteDirectory(dir);
            }
        });
    }

    [Fact]
    public void ResetCenter_RepeatedClickWhileInProgress_IsRejectedVisibly_NoAccumulation()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);

            using var hookGate = new ManualResetEventSlim(false);
            vm.CenterBeforeSendTestHook = async () =>
            {
                while (!hookGate.IsSet)
                {
                    await Task.Delay(10).ConfigureAwait(true);
                }
            };
            try
            {
                vm.ResetCenterCommand.Execute(null);
                PumpUntil(() => vm.IsCenterInProgress, "center in progress");
                vm.ResetCenterCommand.Execute(null); // second click while active
                PumpMs(80);
                Assert.Equal(loc["Footer_WaitOperation"], vm.FooterStatusText);
                Assert.Empty(channel.GenericCommands);
            }
            finally
            {
                hookGate.Set();
                vm.CenterBeforeSendTestHook = null;
            }

            PumpUntil(() => channel.GenericCommands.Contains((byte)0x04), "center sent once");
            PumpUntil(() => !vm.IsCenterInProgress, "center finished");
            Assert.Equal(1, channel.GenericCommands.Count(c => c == 0x04));
            PumpUntil(() => vm.FooterStatusText != loc["Footer_WaitOperation"], "busy notification cleared");
        });
    }

    [Fact]
    public void PendingEdit_DoesNotFlushDuringConflictingOperation_AppliesAfterUnlock()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);

            vm.Effects.TotalEffect = 43; // debounce timer armed (700 ms)
            using var gate = new ManualResetEventSlim(false);
            channel.SendGate = gate;
            channel.SendEntered = false;
            try
            {
                vm.Engineering.EnableForcesOn = false; // deferred staging locks editors/commands
                PumpUntil(() => channel.SendEntered, "deferred send entered fake channel");
                Assert.True(DeferredInProgress(vm));

                PumpMs(800); // the 700 ms debounce tick fires while locked
                Assert.True(DeferredInProgress(vm));
                Assert.DoesNotContain(channel.SentWrites,
                    w => w.Field == FieldId.TotalEffectStrength && w.Value == 43);
                Assert.Single(PendingEdits(vm));
            }
            finally
            {
                gate.Set();
                channel.SendGate = null;
            }

            PumpUntil(() => !DeferredInProgress(vm), "deferred staging finished");

            // The lock edge restarts the debounce; the pending value is not lost.
            PumpUntil(() => channel.SentWrites.Any(w =>
                    w.Field == FieldId.TotalEffectStrength && w.Value == 43),
                "pending edit applied after unlock", 8000);
            Assert.Equal(43, channel.Visible[(FieldId.TotalEffectStrength, 0)]);
        });
    }

    [Fact]
    public void Periphery_UnlockRestoresCorrectButtonGroupAvailability()
    {
        StaTestHost.Run(() =>
        {
            // PRO with a Generic pin and no SPI Custom: Button 1-8 editable,
            // Button 9-32 (shift register) locked.
            var genericChannel = new FakeHidChannel(registered: true);
            genericChannel.Visible[(FieldId.PinMode, 0)] = 1;
            genericChannel.Visible[(FieldId.ExtensionMode, 0)] = 0;
            using (var session = new FFBeastSession(new FakeHidTransport(genericChannel)))
            {
                var vm = TestVms.Create(new LocalizationService("en"), "periphery", _ => { }, _ => { }, session, 15.0, _ => { });
                ConnectNow(session, vm);
                PumpMs(150);
                Assert.True(vm.Periphery.Buttons1[0].IsEditable);
                Assert.False(vm.Periphery.Buttons2[0].IsEditable);
                Assert.False(vm.Periphery.Buttons3[0].IsEditable);
                Assert.False(vm.Periphery.Buttons4[0].IsEditable);

                vm.Periphery.SetEditorsLocked(true);
                Assert.False(vm.Periphery.Buttons1[0].IsEditable);
                Assert.False(vm.Periphery.Buttons2[0].IsEditable);
                Assert.False(vm.Periphery.Buttons3[0].IsEditable);
                Assert.False(vm.Periphery.Buttons4[0].IsEditable);

                vm.Periphery.SetEditorsLocked(false);
                Assert.True(vm.Periphery.Buttons1[0].IsEditable);
                Assert.False(vm.Periphery.Buttons2[0].IsEditable);
                Assert.False(vm.Periphery.Buttons3[0].IsEditable);
                Assert.False(vm.Periphery.Buttons4[0].IsEditable);
            }

            // PRO with SPI Custom and no Generic pin: Button 9-32 editable,
            // Button 1-8 locked.
            var customChannel = new FakeHidChannel(registered: true);
            customChannel.Visible[(FieldId.ExtensionMode, 0)] = 1;
            using (var session = new FFBeastSession(new FakeHidTransport(customChannel)))
            {
                var vm = TestVms.Create(new LocalizationService("en"), "periphery", _ => { }, _ => { }, session, 15.0, _ => { });
                ConnectNow(session, vm);
                PumpMs(150);
                Assert.False(vm.Periphery.Buttons1[0].IsEditable);
                Assert.True(vm.Periphery.Buttons2[0].IsEditable);
                Assert.True(vm.Periphery.Buttons3[0].IsEditable);
                Assert.True(vm.Periphery.Buttons4[0].IsEditable);

                vm.Periphery.SetEditorsLocked(true);
                Assert.False(vm.Periphery.Buttons2[0].IsEditable);
                vm.Periphery.SetEditorsLocked(false);
                Assert.False(vm.Periphery.Buttons1[0].IsEditable);
                Assert.True(vm.Periphery.Buttons2[0].IsEditable);
                Assert.True(vm.Periphery.Buttons3[0].IsEditable);
                Assert.True(vm.Periphery.Buttons4[0].IsEditable);
            }
        });
    }

    [Fact]
    public void Lockout_IsIncludedInSafetyGuards_WithoutConflictWaitNotification()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            int saved = 0;
            int dialogs = 0;
            var initial = new AppSettings
            {
                Language = "en",
                Games =
                [
                    new GameEntry { Id = Guid.NewGuid(), Name = "AC", ExecutablePath = @"C:\Games\ac.exe" },
                ],
            };
            var vm = TestVms.Create(
                loc, "settings", _ => { }, _ => { },
                session, 15.0, _ => { },
                initialAppSettings: initial,
                saveGames: _ => { saved++; return true; });
            ConnectNow(session, vm);
            PumpMs(250);
            vm.Games.EditDialogProvider = _ => { dialogs++; return new GameEditResult("New", @"C:\Games\new.exe"); };

            SetPrivateFieldBool(vm, "_writeLockoutLatched", true);
            typeof(MainViewModel)
                .GetMethod("RefreshSaveState", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(vm, null);
            try
            {
                Assert.False(vm.CanResetCenter);
                Assert.False(vm.CanRebootDevice);
                Assert.False(vm.CanSwitchToDfu);
                Assert.False(vm.SaveEnabled);

                vm.SavePendingCommand.Execute(null); // direct execute: guard must block
                vm.Games.AddGameCommand.Execute(null);
                PumpMs(100);
                Assert.Equal(0, channel.SaveCount);
                Assert.Equal(0, dialogs);
                Assert.Equal(0, saved);
                Assert.NotEqual(loc["Footer_WaitOperation"], vm.FooterStatusText);
            }
            finally
            {
                SetPrivateFieldBool(vm, "_writeLockoutLatched", false);
            }
        });
    }

    [Fact]
    public void LockoutDuringOperation_AbortsFlush_AndStartsDeferredReconnectCycleWhenIdle()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);
            try
            {
                // A lockout observed while a preset operation is still in flight
                // defers the single reconnect cycle (existing behavior).
                PropertyInfo op = typeof(MainViewModel)
                    .GetProperty("_presetOperationInProgress", BindingFlags.NonPublic | BindingFlags.Instance)!;
                op.SetValue(vm, true);
                FFBeast.Core.Transport.ProcessWriteLockout.Latch(
                    FFBeast.Core.Transport.WriteLockoutReason.PhysicalReleaseUnconfirmed);
                typeof(MainViewModel)
                    .GetMethod("ObserveWriteLockout", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(vm, null);
                Assert.True(PrivateBool(vm, "IsEditorLocked"));
                Assert.False(GetPrivateFieldBool(vm, "_lockoutCycleStarted"));

                // Flush must refuse once the lockout is latched, so Create/Update/
                // Save/Apply cannot proceed to local or hardware writes.
                Guid gen = session.CurrentGeneration;
                var flush = (Task<bool>)typeof(MainViewModel)
                    .GetMethod("FlushPendingEditsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(vm, [gen])!;
                Assert.False(flush.GetAwaiter().GetResult());

                // Finishing the operation re-observes the deferred lockout and
                // starts the reconnect cycle (not stuck until a later refresh).
                op.SetValue(vm, false);
                Assert.True(GetPrivateFieldBool(vm, "_lockoutCycleStarted"));
                PumpUntil(() => !channel.IsConnected, "deferred lockout reconnect cycled the channel");
            }
            finally
            {
                FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
            }
        });
    }

    [Fact]
    public void ExternalFooterWaitNotification_IsNotClearedByEditPipelineEdges()
    {
        RunWpf(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(250);

            // Simulates App showing Footer_WaitOperation for a pedals-only close wait.
            vm.ShowFooterNotification("Footer_WaitOperation");
            SetEditInProgress(vm, true);
            SetEditInProgress(vm, false);
            PumpMs(80);
            Assert.Equal(loc["Footer_WaitOperation"], vm.FooterStatusText);
            vm.ClearFooterNotification();
        });
    }

    // ---------------- D-05: GamesViewModel guards/rechecks ----------------

    private sealed class GamesHarness
    {
        public GamesViewModel Vm { get; }
        public List<IReadOnlyList<GameEntry>> Saved { get; } = [];
        public bool Busy { get; set; }
        public bool SaveOk { get; set; } = true;
        public int EditDialogs { get; private set; }
        public int ConfirmDialogs { get; private set; }
        public int ConsentDialogs { get; private set; }
        public Action? OnEditDialog { get; set; }
        public Action? OnConfirmDialog { get; set; }
        public Action? OnConsentDialog { get; set; }
        public GameEditResult? EditResult { get; set; }
        public bool ConfirmResult { get; set; } = true;
        public ConsentDialogResult ConsentResult { get; set; } =
            new(Cancelled: false, GrantConsent: true, Error: null);

        public GamesHarness(IReadOnlyList<GameEntry> initial)
        {
            var loc = new LocalizationService("en");
            Vm = new GamesViewModel(loc, initial, games =>
            {
                if (!SaveOk)
                {
                    return false;
                }
                Saved.Add([.. games]);
                return true;
            })
            {
                EditDialogProvider = _ =>
                {
                    EditDialogs++;
                    OnEditDialog?.Invoke();
                    return EditResult;
                },
                ConfirmProvider = (_, _, _, _, _) =>
                {
                    ConfirmDialogs++;
                    OnConfirmDialog?.Invoke();
                    return ConfirmResult;
                },
                ConsentDialogProvider = _ =>
                {
                    ConsentDialogs++;
                    OnConsentDialog?.Invoke();
                    return ConsentResult;
                },
                PresetNameResolver = _ => "Preset",
                PresetInfoProvider = _ => ("Preset", 50),
                JournalProvider = (_, _) => { },
            };
            Vm.IsHostOperationBusy = () => Busy;
        }
    }

    [Fact]
    public void Games_WhenHostBusy_AllMutationsNoOp_PreserveDraftAndAvailability()
    {
        Guid p1 = Guid.NewGuid();
        Guid p2 = Guid.NewGuid();
        GameEntry game = new()
        {
            Id = Guid.NewGuid(),
            Name = "AC",
            ExecutablePath = @"C:\Games\ac.exe",
            PresetId = p1,
            PowerLimitConsentPresetId = p1,
            PowerLimitConsentValue = 50,
        };
        var h = new GamesHarness([game]);
        GameListItemViewModel row = h.Vm.Items[0];
        h.Vm.BeginEditGameCommand.Execute(row);
        row.EditName = "Draft";
        Assert.True(h.Vm.AddGameCommand.CanExecute(null));
        Assert.True(row.CanSaveEdit);
        Assert.True(h.Vm.SaveEditGameCommand.CanExecute(row));

        int addEvents = 0, saveEvents = 0, deleteEvents = 0, selectEvents = 0, manageEvents = 0, unbindEvents = 0;
        h.Vm.AddGameCommand.CanExecuteChanged += (_, _) => addEvents++;
        h.Vm.SaveEditGameCommand.CanExecuteChanged += (_, _) => saveEvents++;
        h.Vm.DeleteGameCommand.CanExecuteChanged += (_, _) => deleteEvents++;
        h.Vm.SelectGamePresetCommand.CanExecuteChanged += (_, _) => selectEvents++;
        h.Vm.ManagePowerLimitConsentCommand.CanExecuteChanged += (_, _) => manageEvents++;
        h.Vm.UnbindGamePresetCommand.CanExecuteChanged += (_, _) => unbindEvents++;
        h.Busy = true;
        h.Vm.NotifyHostOperationStateChanged();
        Assert.True(addEvents > 0 && saveEvents > 0 && deleteEvents > 0
            && selectEvents > 0 && manageEvents > 0 && unbindEvents > 0,
            "Games commands did not raise CanExecuteChanged on host busy edge");

        // Inline draft remains intact and navigation-independent while busy.
        Assert.True(row.IsEditing);
        Assert.Equal("Draft", row.EditName);
        Assert.False(h.Vm.AddGameCommand.CanExecute(null));
        Assert.False(h.Vm.SaveEditGameCommand.CanExecute(row));
        Assert.False(h.Vm.DeleteGameCommand.CanExecute(row));
        Assert.False(h.Vm.UnbindGamePresetCommand.CanExecute(row));
        Assert.False(h.Vm.ManagePowerLimitConsentCommand.CanExecute(row));

        h.Vm.AddGameCommand.Execute(null);
        h.Vm.SaveEditGameCommand.Execute(row);
        h.Vm.DeleteGameCommand.Execute(row);
        h.Vm.BindGameToPresetWithConsent(row, p2, "P2", 30, allowConsent: true);
        h.Vm.BindGameToPresetWithConsent(row, p2, "P2", 30, allowConsent: false);
        h.Vm.ManageGamePowerLimitConsent(row);
        h.Vm.RevokeGamePowerLimitConsent(row);
        h.Vm.BindGameToPreset(row, p2, "P2");
        h.Vm.UnbindGame(row);
        h.Vm.UnbindAllGamesFromPreset(p1, "P1");
        h.Vm.ClearBindingsForPreset(p1);
        h.Vm.SelectGamePresetCommand.Execute(new GamePresetBindingRequest(row, p2, "P2", 30));
        h.Vm.ManagePowerLimitConsentCommand.Execute(row);
        h.Vm.UnbindGamePresetCommand.Execute(row);

        Assert.Equal(0, h.EditDialogs);
        Assert.Equal(0, h.ConfirmDialogs);
        Assert.Equal(0, h.ConsentDialogs);
        Assert.Empty(h.Saved);
        Assert.Single(h.Vm.Items);
        Assert.True(row.IsEditing);
        Assert.Equal("Draft", row.EditName);
        Assert.Equal(p1, h.Vm.Items[0].PresetId);
        Assert.Equal(p1, h.Vm.Items[0].Entry.PowerLimitConsentPresetId);
        Assert.Equal(50, h.Vm.Items[0].Entry.PowerLimitConsentValue);
    }

    [Fact]
    public void Games_HostBecomingBusyDuringDialog_RechecksBeforeCommit()
    {
        Guid p1 = Guid.NewGuid();
        Guid p2 = Guid.NewGuid();
        GameEntry game = new()
        {
            Id = Guid.NewGuid(),
            Name = "AC",
            ExecutablePath = @"C:\Games\ac.exe",
            PresetId = p1,
            PowerLimitConsentPresetId = p1,
            PowerLimitConsentValue = 50,
        };
        var h = new GamesHarness([game]);
        GameListItemViewModel row = h.Vm.Items[0];

        // AddGame: host became busy while the edit dialog was open.
        h.EditResult = new GameEditResult("New", @"C:\Games\new.exe");
        h.OnEditDialog = () => h.Busy = true;
        h.Vm.AddGameCommand.Execute(null);
        Assert.Equal(1, h.EditDialogs);
        Assert.Empty(h.Saved);
        Assert.Single(h.Vm.Items);
        h.OnEditDialog = null;
        h.Busy = false;

        // DeleteGame: host became busy during confirmation.
        h.OnConfirmDialog = () => h.Busy = true;
        h.Vm.DeleteGameCommand.Execute(row);
        Assert.Equal(1, h.ConfirmDialogs);
        Assert.Empty(h.Saved);
        Assert.Single(h.Vm.Items);
        h.OnConfirmDialog = null;
        h.Busy = false;

        // Consent binding: host became busy while consent dialog was open.
        h.OnConsentDialog = () => h.Busy = true;
        Assert.Equal(GameBindingOutcome.Unchanged,
            h.Vm.BindGameToPresetWithConsent(row, p2, "P2", 30, allowConsent: true));
        Assert.Equal(1, h.ConsentDialogs);
        Assert.Empty(h.Saved);
        Assert.Equal(p1, row.PresetId);
        h.OnConsentDialog = null;
        h.Busy = false;

        // Replace-confirm binding path (without consent dialog).
        h.OnConfirmDialog = () => h.Busy = true;
        Assert.Equal(GameBindingOutcome.Unchanged,
            h.Vm.BindGameToPresetWithConsent(row, p2, "P2", 30, allowConsent: false));
        Assert.Equal(2, h.ConfirmDialogs);
        Assert.Empty(h.Saved);
        h.OnConfirmDialog = null;
        h.Busy = false;

        // Classic BindGameToPreset replace confirmation.
        h.OnConfirmDialog = () => h.Busy = true;
        Assert.Equal(GameBindingOutcome.Unchanged, h.Vm.BindGameToPreset(row, p2, "P2"));
        Assert.Equal(3, h.ConfirmDialogs);
        Assert.Empty(h.Saved);
        h.OnConfirmDialog = null;
        h.Busy = false;

        // UnbindAll confirmation.
        h.OnConfirmDialog = () => h.Busy = true;
        Assert.Equal(GameBindingOutcome.Unchanged,
            h.Vm.UnbindAllGamesFromPreset(p1, "P1"));
        Assert.Equal(4, h.ConfirmDialogs);
        Assert.Empty(h.Saved);
        h.OnConfirmDialog = null;
        h.Busy = false;

        // Manage existing consent dialog.
        h.OnConsentDialog = () => h.Busy = true;
        Assert.Equal(GameBindingOutcome.Unchanged, h.Vm.ManageGamePowerLimitConsent(row));
        Assert.Equal(2, h.ConsentDialogs);
        Assert.Empty(h.Saved);
        h.OnConsentDialog = null;
        h.Busy = false;

        // Not busy: the same operations commit normally again.
        h.EditResult = new GameEditResult("New", @"C:\Games\new.exe");
        h.Vm.AddGameCommand.Execute(null);
        Assert.Single(h.Saved);
        Assert.Equal(2, h.Vm.Items.Count);
    }

    [Fact]
    public void Games_HostBusyWithConsentError_PrefersBusyNoFalseErrorStatus()
    {
        Guid p1 = Guid.NewGuid();
        Guid p2 = Guid.NewGuid();
        GameEntry game = new()
        {
            Id = Guid.NewGuid(),
            Name = "AC",
            ExecutablePath = @"C:\Games\ac.exe",
            PresetId = p1,
            PowerLimitConsentPresetId = p1,
            PowerLimitConsentValue = 50,
        };
        var h = new GamesHarness([game]);
        GameListItemViewModel row = h.Vm.Items[0];

        h.OnConsentDialog = () => h.Busy = true;
        h.ConsentResult = new ConsentDialogResult(Cancelled: false, GrantConsent: false, Error: "boom");
        Assert.Equal(GameBindingOutcome.Unchanged,
            h.Vm.BindGameToPresetWithConsent(row, p2, "P2", 30, allowConsent: true));
        Assert.Equal(1, h.ConsentDialogs);
        h.Busy = false; // enter Manage and become busy while its dialog is open
        Assert.Equal(GameBindingOutcome.Unchanged, h.Vm.ManageGamePowerLimitConsent(row));
        Assert.Equal(2, h.ConsentDialogs);
        Assert.False(h.Vm.HasStatus);
        Assert.Equal(string.Empty, h.Vm.StatusText);
        Assert.Empty(h.Saved);
    }
}
