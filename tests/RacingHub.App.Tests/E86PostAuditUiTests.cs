using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Transport;
using RacingHub.App.Localization;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

/// <summary>
/// E8.6 post-audit UI regression tests (RC-D/RC-E + DeepSeek findings): real
/// MainViewModel + FFBeastSession over the stateful fake HID channel, one STA
/// thread with dispatcher pumping (StaTestHost pattern from ProductionChainTests).
/// </summary>
[Collection("WpfSta")]
public sealed class E86PostAuditUiTests
{
    private sealed class SwitchableTransport(FakeHidChannel initial) : IFFBeastTransport
    {
        public FakeHidChannel Current { get; set; } = initial;

        public IReadOnlyList<HidDeviceCandidate> EnumerateCandidates() => [Current.Candidate];

        public Task<IFFBeastChannel> OpenAsync(HidDeviceCandidate candidate, CancellationToken cancellationToken = default)
            => Task.FromResult<IFFBeastChannel>(Current);
    }

    private static string NewStatePath()
        => Path.Combine(Path.GetTempPath(), "e86-postaudit-ui-" + Guid.NewGuid().ToString("N") + ".json");

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    private static FFBeastSession NewSession(IFFBeastTransport transport)
    {
        FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
        return new FFBeastSession(transport);
    }

    private static void PumpUntil(Func<bool> condition, string what, int timeoutMs = 10000, Func<string>? dump = null)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        { Interval = TimeSpan.FromMilliseconds(40) };
        timer.Tick += (_, _) =>
        {
            if (condition() || DateTime.UtcNow > deadline) { timer.Stop(); frame.Continue = false; }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        Assert.True(condition(), $"timed out waiting for: {what}; {dump?.Invoke() ?? ""}");
    }

    private static void PumpMs(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void ConnectNow(FFBeastSession session, MainViewModel vm)
    {
        Assert.True(Task.Run(() => session.Connect()).Result, session.LastConnectError);
        PumpUntil(() => vm.IsDeviceConnected, "device connected");
    }

    /// <summary>Unsaved-changes footer indication (owner decision 2026-12-12):
    /// derived from the in-memory session-change tracking — appears after a
    /// session edit, survives page switches, yields to deferred/error priority,
    /// is NOT reset by a failed Save, and clears on save/reconnect cleanliness.</summary>
    [Fact]
    public void UnsavedNotification_Lifecycle_PriorityAndSaveFailureRetention()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = new MainViewModel(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            try
            {
                ConnectNow(session, vm);
                PumpMs(300);
                Assert.Equal(string.Empty, vm.SaveStatusText); // clean session: absent
                Assert.True(vm.SaveEnabled); // button itself always available

                vm.Engineering.PGain = 20;
                PumpUntil(() => channel.Visible[(FieldId.PGain, 0)] == 20, "PGain applied to device");
                PumpMs(500); // tick completes (snapshot recaptured, status re-derived)
                PumpUntil(() => vm.SaveStatusText == loc["Footer_UnsavedChanges"], "unsaved indication after edit");
                Assert.Equal("warn", vm.SaveStatusKind);

                vm.NavigateCommand.Execute("effects");
                PumpMs(300);
                Assert.Equal(loc["Footer_UnsavedChanges"], vm.SaveStatusText); // survives navigation
                vm.NavigateCommand.Execute("main");
                PumpMs(200);

                // Deferred staging has priority over the unsaved indication.
                vm.Periphery.ResetCenterZ0On = true;
                PumpUntil(() => vm.SaveStatusText == loc["Footer_DeferredPending"], "deferred priority");
                vm.Periphery.ResetCenterZ0On = false;
                PumpUntil(() => vm.SaveStatusText == loc["Footer_UnsavedChanges"], "unsaved returns after deferred cancel");

                // Failed Save (external device change): error wins, and the
                // session-change flag is retained while the session is valid.
                channel.Visible[(FieldId.PGain, 0)] = 999;
                vm.SavePendingCommand.Execute(null);
                PumpUntil(() => vm.SaveStatusText == loc["Footer_SaveFailed"], "save error priority");
                Assert.Equal("error", vm.SaveStatusKind);
                Assert.Equal(0, channel.SaveCount); // refused before send

                channel.Visible[(FieldId.PGain, 0)] = 20; // back to session truth
                vm.Effects.TotalEffect = 55;
                PumpUntil(() => vm.SaveStatusText == loc["Footer_UnsavedChanges"],
                    "unsaved indication retained after failed save",
                    dump: () => $"footer='{vm.SaveStatusText}' kind='{vm.SaveStatusKind}' snapPGain={session.Snapshot?.GetValue(FieldId.PGain)} snapTotal={session.Snapshot?.GetValue(FieldId.TotalEffectStrength)} devPGain={channel.Visible[(FieldId.PGain, 0)]} devTotal={channel.Visible[(FieldId.TotalEffectStrength, 0)]} sent=[{string.Join(",", channel.SentWrites.TakeLast(4).Select(w => $"{w.Field}={w.Value}"))}] journal=[{string.Join(" | ", vm.Diagnostics.VisibleEntries.Take(3).Select(e => e.Message))}]");

                vm.SavePendingCommand.Execute(null);
                PumpUntil(() => channel.SaveCount == 1, "save sent");
                PumpMs(300);
                session.DisconnectManually();
                PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
                channel.PowerCycle();
                channel.ReconnectAsNewGeneration();
                ConnectNow(session, vm);
                PumpUntil(() => vm.SaveStatusText == loc["Footer_Saved"], "Saved after reconnect");
                PumpUntil(() => vm.SaveStatusText == string.Empty, "footer cleared after Saved settles", 6000);
                Assert.Equal("neutral", vm.SaveStatusKind);
            }
            finally
            {
                try { session.Dispose(); } catch { }
            }
        });
    }

    [Fact]
    public void SavedMismatch_AfterReconnect_ShowsErrorNotSaved()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = new MainViewModel(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
                ConnectNow(session, vm);
                vm.Engineering.PGain = 20;
                PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
                PumpMs(300);
                vm.SavePendingCommand.Execute(null);
                PumpUntil(() => channel.SaveCount == 1, "Save sent");
                PumpMs(300);

                // Device reboots after Save but returns with the OLD value.
                channel.Visible[(FieldId.PGain, 0)] = 10;
                session.DisconnectManually();
                PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
                channel.ReconnectAsNewGeneration();
                ConnectNow(session, vm);
                PumpMs(500);

                Assert.Equal(10, session.Snapshot!.GetValue(FieldId.PGain));
                Assert.NotEqual(loc["Footer_Saved"], vm.SaveStatusText);
                Assert.Equal(loc["Footer_SaveFailed"], vm.SaveStatusText);
                Assert.Equal("error", vm.SaveStatusKind);
        });
    }

    /// <summary>Save &amp; Reboot scope (owner clarification 2026-12-12): success is
    /// judged ONLY by parameters changed in the current session. A deferred
    /// value staged by an earlier session and applied by the firmware on this
    /// Save is not a save failure; the UI shows all actual controller values.</summary>
    [Fact]
    public void SaveWithOrphanDeferred_ExpectedParamsSaved_OthersActualShown()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);

            // Previous session stages ForceEnabled=0 in device RAM and the app
            // closes without Save/Reboot (orphan stage remains in the device).
            using (var session1 = NewSession(new FakeHidTransport(channel)))
            {
                Assert.True(session1.Connect());
                Assert.True(session1.TryBeginDeferred(FFBeast.Core.Settings.DeferredScenario.ForceEnabled, 0).Ok);
            }
            channel.ReconnectAsNewGeneration();

            string path = NewStatePath();
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = new MainViewModel(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            try
            {
                ConnectNow(session, vm);
                Assert.True(vm.Engineering.EnableForcesOn); // visible snapshot still 1
                Assert.False(session.HasPendingDeferred); // orphan is not tracked

                vm.Engineering.PGain = 20; // the only change of THIS session
                PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
                PumpMs(300);
                vm.SavePendingCommand.Execute(null);
                PumpUntil(() => channel.SaveCount == 1, "Save sent");
                PumpMs(300);

                // Firmware persists RAM on Save — including the orphan stage.
                session.DisconnectManually();
                PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
                channel.PowerCycle();
                channel.ReconnectAsNewGeneration();
                ConnectNow(session, vm);
                PumpUntil(() => vm.SaveStatusText == loc["Footer_Saved"], "Saved despite orphan application");

                Assert.Equal("ok", vm.SaveStatusKind);
                Assert.Equal(20, vm.Engineering.PGain); // expected parameter saved
                Assert.Equal(20, session.Snapshot!.GetValue(FieldId.PGain));
                Assert.False(vm.Engineering.EnableForcesOn); // actual value shown
                Assert.Equal(0, session.Snapshot.GetValue(FieldId.ForceEnabled));
            }
            finally { TryDelete(path); }
        });
    }

    /// <summary>Save &amp; Reboot availability (Setup parity, owner decision
    /// 2026-12-12): with a supported controller connected and settings read,
    /// Save is active even with no session changes; executing it sends one Save
    /// and the post-reboot actuals verify as Saved.</summary>
    [Fact]
    public void CleanSave_AlwaysAvailableAndSent_WhenConnectedSupported()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = new MainViewModel(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            try
            {
                Assert.False(vm.SaveEnabled); // disconnected
                ConnectNow(session, vm);
                PumpMs(400);
                Assert.True(vm.SaveEnabled); // clean session, still available
                Assert.True(vm.SavePendingCommand.CanExecute(null));

                vm.SavePendingCommand.Execute(null);
                PumpUntil(() => channel.SaveCount == 1, "no-change Save sent");
                PumpMs(300);

                session.DisconnectManually();
                PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
                Assert.False(vm.SaveEnabled);
                channel.PowerCycle();
                channel.ReconnectAsNewGeneration();
                ConnectNow(session, vm);
                PumpUntil(() => vm.SaveStatusText == loc["Footer_Saved"], "Saved after clean save");
                Assert.Equal("ok", vm.SaveStatusKind);
                Assert.Equal(100, vm.Effects.TotalEffect); // actuals unchanged/shown
            }
            finally
            {
                try { session.Dispose(); } catch { }
            }
        });
    }

    [Fact]
    public void SavedMatch_AfterReconnect_ShowsSaved()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = new MainViewModel(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
                ConnectNow(session, vm);
                vm.Engineering.PGain = 20;
                PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
                PumpMs(300);
                vm.SavePendingCommand.Execute(null);
                PumpUntil(() => channel.SaveCount == 1, "Save sent");
                PumpMs(300);

                session.DisconnectManually();
                PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
                channel.ReconnectAsNewGeneration();
                ConnectNow(session, vm);
                PumpUntil(() => vm.SaveStatusText == loc["Footer_Saved"], "Saved shown after verified reconnect");
                Assert.Equal("ok", vm.SaveStatusKind);
        });
    }

    [Fact]
    public void PendingEdit_FlushedBeforeSave_NotLost()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var vm = new MainViewModel(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
                ConnectNow(session, vm);
                vm.Engineering.PGain = 20;
                PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
                PumpMs(300);

                vm.Effects.TotalEffect = 42; // queued only (700 ms debounce)
                PumpMs(150);
                vm.SavePendingCommand.Execute(null);
                PumpUntil(() => channel.SaveCount == 1, "Save sent");

                Assert.Contains(channel.SentWrites, w => w.Field == FieldId.TotalEffectStrength && w.Value == 42);

                session.DisconnectManually();
                PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
                channel.ReconnectAsNewGeneration();
                ConnectNow(session, vm);
                PumpMs(400);
                Assert.Equal(42, vm.Effects.TotalEffect);
        });
    }

    [Fact]
    public void DfuSwapDuringConfirmation_RefusedToNewDevice()
    {
        StaTestHost.Run(() =>
        {
            var a = new FakeHidChannel(registered: true);
            var b = new FakeHidChannel(registered: true);
            var transport = new SwitchableTransport(a);
            var session = NewSession(transport);
            bool swapped = false;
            var vm = new MainViewModel(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { },
                confirmDfu: () =>
                {
                    // Device swapped while the confirmation dialog is open.
                    session.DisconnectManually();
                    transport.Current = b;
                    swapped = session.Connect();
                    return true;
                });
                ConnectNow(session, vm);
                vm.SwitchToDfuCommand.Execute(null);
                PumpUntil(() => vm.Diagnostics.VisibleEntries.Any(e => e.MessageKey == "Diag_MsgDfuFailed"),
                    "DFU refusal journaled", 8000);

                Assert.True(swapped);
                Assert.Empty(a.GenericCommands);
                Assert.Empty(b.GenericCommands);
        });
    }

    [Fact]
    public void LightToPro_Z0TabResetAndNotEditable()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: false);
            using var session = NewSession(new FakeHidTransport(channel));
            var vm = new MainViewModel(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
                ConnectNow(session, vm);
                Assert.Equal("z0", vm.Periphery.SelectedTab);
                Assert.True(vm.Periphery.ResetCenterZ0Editable);

                session.DisconnectManually();
                PumpUntil(() => !vm.IsDeviceConnected, "disconnected");
                channel.Registered = true; // same process, device now reports PRO
                channel.ReconnectAsNewGeneration();
                ConnectNow(session, vm);

                Assert.Equal("gpio", vm.Periphery.SelectedTab);
                Assert.False(vm.Periphery.ResetCenterZ0Editable);
        });
    }

    [Fact]
    public void PeripheryAvailability_StaleConfirmedClearedOnDisconnect()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            channel.Visible[(FieldId.PinMode, 0)] = 1; // Generic button pin -> Buttons available
            using var session = NewSession(new FakeHidTransport(channel));
            var vm = new MainViewModel(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
                ConnectNow(session, vm);
                Assert.True(vm.Periphery.ButtonsTabAvailable);

                session.DisconnectManually();
                PumpUntil(() => !vm.IsDeviceConnected, "disconnected");
                PumpMs(300);

                Assert.False(vm.Periphery.ButtonsTabAvailable);
                Assert.False(vm.Periphery.AnalogTabAvailable);
        });
    }

    private static Button? FindButton(DependencyObject root, System.Windows.Input.ICommand command)
    {
        if (root is Button b && b.Command == command)
        {
            return b;
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindButton(VisualTreeHelper.GetChild(root, i), command) is { } found)
            {
                return found;
            }
        }
        return null;
    }

    /// <summary>Post-audit manual-acceptance diagnostic (issue 1): Center/Reboot
    /// buttons must follow connection + operation lifecycle. Their explicit
    /// IsEnabled bindings pointed at plain computed Can* properties that never
    /// raise PropertyChanged, freezing the local IsEnabled value (evaluated
    /// before connect) while command coercion could only force-disable.</summary>
    [Fact]
    public void CenterAndRebootButtons_EnableAfterConnect_AndRemainEnabledAfterCenter()
    {
        StaTestHost.Run(() =>
        {
            // Real buttons subscribe to CanExecuteChanged: command continuations
            // must resume on the dispatcher (as with a UI-thread button click),
            // otherwise NotifyCanExecuteChanged touches UI from a pool thread.
            var previousContext = System.Threading.SynchronizationContext.Current;
            System.Threading.SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var vm = new MainViewModel(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
            var window = new MainWindow { DataContext = vm };
            var mainPage = new RacingHub.App.Views.MainPage { DataContext = vm };
            var pageHost = new Window { Content = mainPage, Width = 900, Height = 650 };
            try
            {
                window.Show();
                pageHost.Show();
                PumpMs(400);

                Button? rebootButton = FindButton(window, vm.RebootDeviceCommand);
                Button? centerButton = FindButton(mainPage, vm.ResetCenterCommand);
                Assert.NotNull(rebootButton);
                Assert.NotNull(centerButton);

                ConnectNow(session, vm);
                PumpMs(500);
                Assert.True(vm.CanResetCenter && vm.CanRebootDevice,
                    $"vm Can* false after connect (center={vm.CanResetCenter} reboot={vm.CanRebootDevice})");
                Assert.True(centerButton!.IsEnabled, "Center button not enabled after connect");
                Assert.True(rebootButton!.IsEnabled, "Reboot button not enabled after connect");

                vm.ResetCenterCommand.Execute(null);
                PumpUntil(() => channel.GenericCommands.Contains(0x04), "center sent");
                PumpMs(500);
                Assert.True(centerButton.IsEnabled, "Center button stuck disabled after completed operation");

                session.DisconnectManually();
                PumpUntil(() => !vm.IsDeviceConnected, "disconnected");
                PumpMs(300);
                Assert.False(centerButton.IsEnabled, "Center button still enabled while disconnected");
                channel.ReconnectAsNewGeneration();
                ConnectNow(session, vm);
                PumpMs(500);
                Assert.True(centerButton.IsEnabled, "Center button not re-enabled after reconnect");
                Assert.True(rebootButton.IsEnabled, "Reboot button not re-enabled after reconnect");
            }
            finally
            {
                try { pageHost.Close(); } catch { }
                try { window.Close(); } catch { }
                System.Threading.SynchronizationContext.SetSynchronizationContext(previousContext);
            }
        });
    }

}
