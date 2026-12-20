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

    /// <summary>E5: PGain edits require the shared engineering confirmation;
    /// these E1/E3 regression flows grant it silently (dialog behavior itself
    /// is covered in ProductionChainTests).</summary>
    private static void GrantEngineeringConfirmation(MainViewModel vm)
        => vm.ConfirmationDialogOverride = (_, _, _, _) => true;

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
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            try
            {
                ConnectNow(session, vm);
                PumpMs(300);
                Assert.Equal(string.Empty, vm.SaveStatusText); // clean session: absent
                Assert.True(vm.SaveEnabled); // button itself always available

                GrantEngineeringConfirmation(vm); // E5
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
                channel.RaiseDisconnected(); // device reboot after Save (E1)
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
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
                ConnectNow(session, vm);
                GrantEngineeringConfirmation(vm); // E5
                vm.Engineering.PGain = 20;
                PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
                PumpMs(300);
                vm.SavePendingCommand.Execute(null);
                PumpUntil(() => channel.SaveCount == 1, "Save sent");
                PumpMs(300);

                // Device reboots after Save but returns with the OLD value.
                channel.Visible[(FieldId.PGain, 0)] = 10;
                channel.RaiseDisconnected(); // device reboot after Save (E1)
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
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            try
            {
                ConnectNow(session, vm);
                Assert.True(vm.Engineering.EnableForcesOn); // visible snapshot still 1
                Assert.False(session.HasPendingDeferred); // orphan is not tracked

                GrantEngineeringConfirmation(vm); // E5
                vm.Engineering.PGain = 20; // the only change of THIS session
                PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
                PumpMs(300);
                vm.SavePendingCommand.Execute(null);
                PumpUntil(() => channel.SaveCount == 1, "Save sent");
                PumpMs(300);

                // Firmware persists RAM on Save — including the orphan stage.
                channel.RaiseDisconnected(); // device reboot after Save (E1)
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
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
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

                channel.RaiseDisconnected(); // device reboot after Save (E1)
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
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
                ConnectNow(session, vm);
                GrantEngineeringConfirmation(vm); // E5
                vm.Engineering.PGain = 20;
                PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
                PumpMs(300);
                vm.SavePendingCommand.Execute(null);
                PumpUntil(() => channel.SaveCount == 1, "Save sent");
                PumpMs(300);

                channel.RaiseDisconnected(); // device reboot after Save (E1)
                PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
                channel.ReconnectAsNewGeneration();
                ConnectNow(session, vm);
                PumpUntil(() => vm.SaveStatusText == loc["Footer_Saved"], "Saved shown after verified reconnect");
                Assert.Equal("ok", vm.SaveStatusKind);
        });
    }

    // ---- E1: Save confirmation terminal states (owner-approved project) ----

    /// <summary>E1: Save sent but the device never drops (no reboot) — the
    /// armed return deadline lapses while still Connected and the operation
    /// ends terminally as failed; a later manual reconnect must not resolve
    /// the dead pending into a retroactive "Saved", and no repeat Save is sent.</summary>
    [Fact]
    public void SaveNoDisconnect_TimeoutTerminatesAsFailed_AndLateReconnectNotSaved()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            session.ExpectedReturnTimeout = TimeSpan.FromMilliseconds(120);
            GrantEngineeringConfirmation(vm); // E5
            vm.Engineering.PGain = 20;
            PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
            PumpMs(300);
            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            PumpMs(300);
            Assert.Equal(loc["Footer_Saving"], vm.SaveStatusText); // pending, no disconnect yet

            Thread.Sleep(200);
            session.EvaluateExpectedReconnectDeadline();
            PumpUntil(() => vm.SaveStatusText == loc["Footer_SaveFailed"], "terminal failure after timeout");
            Assert.Equal("error", vm.SaveStatusKind);
            Assert.Equal(1, channel.SaveCount); // no automatic repeat Save

            channel.RaiseDisconnected();
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after timeout");
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpMs(500);
            Assert.NotEqual(loc["Footer_Saved"], vm.SaveStatusText);
            Assert.NotEqual("ok", vm.SaveStatusKind);
            Assert.True(vm.SavePendingCommand.CanExecute(null));
        });
    }

    /// <summary>E1: expected reboot disconnect consumed but the controller
    /// never returns — the timeout ends the operation as failed (not endless
    /// "Saving..."), and a late reconnect does not show "Saved" retroactively.</summary>
    [Fact]
    public void SaveTimeoutNoReconnect_TerminalFailed_AndLateReconnectNotSaved()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            session.ExpectedReturnTimeout = TimeSpan.FromMilliseconds(120);
            GrantEngineeringConfirmation(vm); // E5
            vm.Engineering.PGain = 20;
            PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
            PumpMs(300);
            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            PumpMs(300);

            channel.RaiseDisconnected(); // expected reboot disconnect consumed
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
            Thread.Sleep(200);
            session.EvaluateExpectedReconnectDeadline();
            PumpUntil(() => vm.SaveStatusText == loc["Footer_SaveFailed"], "terminal failure after timeout");
            Assert.Equal("error", vm.SaveStatusKind);
            Assert.Equal(1, channel.SaveCount);

            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpMs(500);
            Assert.NotEqual(loc["Footer_Saved"], vm.SaveStatusText);
            Assert.NotEqual("ok", vm.SaveStatusKind);
            Assert.True(vm.SavePendingCommand.CanExecute(null));
        });
    }

    /// <summary>E1: a manual (application-initiated) disconnect after Save
    /// cancels the pending confirmation — a later reconnect with matching
    /// values must not show "Saved".</summary>
    [Fact]
    public void ManualDisconnectAfterSave_CancelsPending_NoSavedOnReconnect()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            GrantEngineeringConfirmation(vm); // E5
            vm.Engineering.PGain = 20;
            PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
            PumpMs(300);
            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            PumpMs(300);

            session.DisconnectManually();
            PumpUntil(() => !vm.IsDeviceConnected, "manual disconnect after save");
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpMs(500);

            Assert.NotEqual(loc["Footer_Saved"], vm.SaveStatusText); // values match, but no reboot proof
            Assert.NotEqual("ok", vm.SaveStatusKind);
            Assert.Equal(string.Empty, vm.SaveStatusText); // cancelled pending leaves no hanging "Saving..."
            Assert.True(vm.SavePendingCommand.CanExecute(null)); // Save no longer blocked
        });
    }

    /// <summary>E1: the controller comes back incompatible (firmware tuple —
    /// hence CompatibilityId — changed, fingerprints unchanged): confirmation
    /// fails, never "Saved".</summary>
    [Fact]
    public void IncompatibleControllerAfterReconnect_NotSaved()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            GrantEngineeringConfirmation(vm); // E5
            vm.Engineering.PGain = 20;
            PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
            PumpMs(300);
            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            PumpMs(300);

            channel.RaiseDisconnected();
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
            channel.FirmwarePatch = 2; // incompatible return: CompatibilityId changes, fingerprints stay
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_SaveFailed"], "failure on incompatible return");

            Assert.Equal("error", vm.SaveStatusKind);
            Assert.NotEqual(loc["Footer_Saved"], vm.SaveStatusText);
        });
    }

    /// <summary>E1: a clean Save (no session changes) no longer confirms
    /// vacuously — a foreign value change after reboot fails confirmation
    /// (UI expected = full baseline set, mirroring the Core send side).</summary>
    [Fact]
    public void CleanSaveForeignChangeAfterReboot_NotSaved()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(400);
            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "clean Save sent");
            PumpMs(300);

            channel.Visible[(FieldId.TotalEffectStrength, 0)] = 55; // foreign change
            channel.RaiseDisconnected();
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_SaveFailed"], "failure on foreign change");

            Assert.Equal("error", vm.SaveStatusKind);
            Assert.NotEqual(loc["Footer_Saved"], vm.SaveStatusText);
        });
    }

    /// <summary>E1: without a snapshot to capture the expected set from, Save
    /// aborts before sending (fail-closed) instead of leaving an
    /// unresolvable pending confirmation behind.</summary>
    [Fact]
    public void SaveWithNullSnapshot_AbortsWithoutSending()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            session.DisconnectManually(); // Snapshot becomes null
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected");

            vm.SavePendingCommand.Execute(null);
            PumpMs(500);

            Assert.Equal(0, channel.SaveCount);
            Assert.Equal(loc["Footer_SaveFailed"], vm.SaveStatusText);
            Assert.Equal("error", vm.SaveStatusKind);
            // The new fail-closed abort branch, not a Core refusal: the journal
            // detail names the missing snapshot (Core would say "not connected").
            Assert.Contains(vm.Diagnostics.VisibleEntries, e =>
                e.MessageKey == "Diag_MsgSaveFailed"
                && e.FormatArgs is { } args
                && args.Any(a => a?.ToString()?.Contains("no snapshot") == true));
        });
    }

    /// <summary>E1: an incomplete (failing) capture on the reconnect after
    /// Save neither confirms nor loses the pending reboot verification — it
    /// resolves only on the next full snapshot.</summary>
    [Fact]
    public void IncompleteCaptureOnReconnect_PendingSurvivesUntilFullSnapshot()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            GrantEngineeringConfirmation(vm); // E5
            vm.Engineering.PGain = 20;
            PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
            PumpMs(300);
            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            PumpMs(300);

            channel.RaiseDisconnected(); // expected reboot disconnect consumed
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");

            // Reconnect attempt with a failing capture (channel still down).
            Assert.False(Task.Run(() => session.Connect()).Result, session.LastConnectError);
            PumpMs(400);
            Assert.Equal(loc["Footer_Saving"], vm.SaveStatusText); // pending, not resolved
            Assert.NotEqual(loc["Footer_Saved"], vm.SaveStatusText);

            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_Saved"], "Saved on full snapshot");
            Assert.Equal("ok", vm.SaveStatusKind);
        });
    }

    /// <summary>E1 review M1: the reboot disconnect is consumed by the session
    /// synchronously during the Save send, before the VM assigns its pending
    /// verification — the in-flight latch must still let the legitimate Save
    /// confirm on reconnect (no false failure).</summary>
    [Fact]
    public void DisconnectDuringSaveSend_Reconnect_StillSaved()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true) { DisconnectDuringSaveSend = true };
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            GrantEngineeringConfirmation(vm); // E5
            vm.Engineering.PGain = 20;
            PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
            PumpMs(300);
            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            PumpUntil(() => !vm.IsDeviceConnected, "device dropped during send");
            PumpMs(500); // assignment point runs after the consumed disconnect

            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_Saved"], "Saved despite disconnect during send");
            Assert.Equal("ok", vm.SaveStatusKind);
            Assert.Equal(1, channel.SaveCount);
        });
    }

    /// <summary>E1: a different device (serial fingerprint changed) returns
    /// after Save with matching values — confirmation must fail on identity,
    /// never show "Saved".</summary>
    [Fact]
    public void WrongDeviceAfterReconnect_NotSaved()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            GrantEngineeringConfirmation(vm); // E5
            vm.Engineering.PGain = 20;
            PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
            PumpMs(300);
            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            PumpMs(300);

            channel.RaiseDisconnected();
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
            channel.SerialWord = 0x0BADF00Du; // another controller answers
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_SaveFailed"], "failure on wrong device");

            Assert.Equal("error", vm.SaveStatusKind);
            Assert.NotEqual(loc["Footer_Saved"], vm.SaveStatusText);
        });
    }

    // ---- E2: out-of-range actuals display + repair (RH-10) ----

    /// <summary>E2: an actual value above the slider range is shown as-is
    /// (number), the thumb pins at the edge, and opening/applying the snapshot
    /// writes nothing (no passive clamp/write past the debounce window).</summary>
    [Fact]
    public void InitialOutOfRangeSnapshot_ShownAsIs_NoPassiveWrites()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            channel.Visible[(FieldId.TotalEffectStrength, 0)] = 150; // above the 0..100 slider range
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(1200); // well past the 700 ms edit debounce

            Assert.Equal(150, vm.Effects.TotalEffect);
            Assert.Equal(150, session.Snapshot!.GetValue(FieldId.TotalEffectStrength));
            Assert.DoesNotContain(channel.SentWrites, w => w.Field == FieldId.TotalEffectStrength);
            Assert.Empty(channel.SentWrites);
        });
    }

    /// <summary>E2: a device actually carrying Braking PWM on Pin 8 can be
    /// repaired through the UI deferred path (select Disabled) and Save
    /// applies it; neighbors stay untouched and no extra Save is sent.</summary>
    [Fact]
    public void Pin8NonstandardActual_RepairedViaUiDeferredSave()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            channel.Visible[(FieldId.PinMode, 7)] = 8; // Pin 8 = Braking PWM on the device
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);

            var pin8 = vm.Periphery.PinsRight[3];
            Assert.Equal("Braking PWM", pin8.ValueText); // actual shown neutrally
            pin8.SelectedIndex = pin8.OptionValues.ToList().IndexOf(0); // Disabled = repair target
            PumpUntil(() => session.HasPendingDeferred, "repair staged");
            PumpMs(300);
            Assert.Equal(0, session.GetDeferredDesiredValues()[(FieldId.PinMode, 7)]); // staged repair intent

            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            PumpMs(300);
            channel.RaiseDisconnected();
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_Saved"], "Saved after repair");

            Assert.Equal(0, session.Snapshot!.GetValue(FieldId.PinMode, 7));
            Assert.Equal(1, channel.SaveCount);
        });
    }

    // ---- E2 follow-up: Braking PWM entry warning (owner decision) ----

    /// <summary>Confirming the warning stages Braking PWM through the standard
    /// deferred mechanism (one staging packet, invisible until Save).</summary>
    [Fact]
    public void BrakingPwmSelection_Confirm_StagesDeferred()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);
            int warnings = 0;
            vm.BrakingPwmWarningOverride = () => { warnings++; return true; };

            var pin8 = vm.Periphery.PinsRight[3];
            pin8.SelectedIndex = pin8.OptionValues.ToList().IndexOf(8);
            PumpUntil(() => session.HasPendingDeferred, "Braking PWM staged after confirmation");

            Assert.Equal(1, warnings);
            Assert.Equal(8, session.GetDeferredDesiredValues()[(FieldId.PinMode, 7)]);
            Assert.Contains(channel.SentWrites, w => w.Field == FieldId.PinMode && w.Index == 7 && w.Value == 8);
        });
    }

    /// <summary>Cancelling the warning keeps the previous mode, stages nothing
    /// and sends no PinMode packet to the controller.</summary>
    [Fact]
    public void BrakingPwmSelection_Cancel_KeepsPreviousMode_NoWrite()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);
            int warnings = 0;
            vm.BrakingPwmWarningOverride = () => { warnings++; return false; };

            var pin8 = vm.Periphery.PinsRight[3];
            pin8.SelectedIndex = pin8.OptionValues.ToList().IndexOf(8);
            PumpMs(500);

            Assert.Equal(1, warnings);
            Assert.False(session.HasPendingDeferred);
            Assert.DoesNotContain(channel.SentWrites, w => w.Field == FieldId.PinMode && w.Index == 7);
            Assert.Equal("Disabled", vm.Periphery.PinsRight[3].ValueText); // previous mode preserved
        });
    }

    /// <summary>The warning is not session-latched: a repeated selection of
    /// Braking PWM after a cancel warns again (and still writes nothing).</summary>
    [Fact]
    public void BrakingPwmSelection_RepeatAfterCancel_WarnsAgain()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);
            int warnings = 0;
            vm.BrakingPwmWarningOverride = () => { warnings++; return false; };

            var pin8 = vm.Periphery.PinsRight[3];
            pin8.SelectedIndex = pin8.OptionValues.ToList().IndexOf(8);
            PumpMs(400);
            Assert.Equal(1, warnings);

            var pin8Again = vm.Periphery.PinsRight[3]; // rows rebuilt by the cancel ShowSnapshot
            pin8Again.SelectedIndex = pin8Again.OptionValues.ToList().IndexOf(8);
            PumpMs(500);

            Assert.Equal(2, warnings);
            Assert.False(session.HasPendingDeferred);
            Assert.DoesNotContain(channel.SentWrites, w => w.Field == FieldId.PinMode && w.Index == 7);
        });
    }

    /// <summary>With Braking PWM already installed on the device, selecting it
    /// again (cancel of a staged repair) shows no warning.</summary>
    [Fact]
    public void BrakingPwmAlreadyInstalled_Reselecting8_NoWarning()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            channel.Visible[(FieldId.PinMode, 7)] = 8; // already installed on the device
            using var session = NewSession(new FakeHidTransport(channel));
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);
            int warnings = 0;
            vm.BrakingPwmWarningOverride = () => { warnings++; return true; };

            var pin8 = vm.Periphery.PinsRight[3];
            Assert.Equal("Braking PWM", pin8.ValueText);
            pin8.SelectedIndex = pin8.OptionValues.ToList().IndexOf(0); // stage repair to Disabled
            PumpUntil(() => session.HasPendingDeferred, "repair staged");
            Assert.Equal(0, warnings); // leaving 8 never warns

            var pin8Again = vm.Periphery.PinsRight[3];
            pin8Again.SelectedIndex = pin8Again.OptionValues.ToList().IndexOf(8); // back to installed 8
            PumpUntil(() => !session.HasPendingDeferred, "repair cancelled by reselection");

            Assert.Equal(0, warnings);
        });
    }

    [Fact]
    public void PendingEdit_FlushedBeforeSave_NotLost()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
                ConnectNow(session, vm);
                GrantEngineeringConfirmation(vm); // E5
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
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { },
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
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
                ConnectNow(session, vm);
                Assert.Equal("z0", vm.Periphery.SelectedTab);
                Assert.True(vm.Periphery.ResetCenterZ0Editable);

                session.DisconnectManually();
                PumpUntil(() => !vm.IsDeviceConnected, "disconnected");
                // E12.4 (D8): Light + Z0 selected → GPIO after disconnect.
                Assert.Equal("gpio", vm.Periphery.SelectedTab);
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
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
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
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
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

    // ---- E3: deferred lifecycle presentation + UI disconnect/fault matrix (RH-09) ----

    /// <summary>E3/T1: a device-initiated disconnect with deferred intent staged
    /// through the UI drops the intent everywhere (session pending, Desired
    /// layer, footer) and the reconnect shows actual values with no replay
    /// packets and no Save.</summary>
    [Fact]
    public void DeferredStaged_DeviceDisconnect_ClearsUiState_NoReplayOnReconnect()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);

            vm.Engineering.EnableForcesOn = false; // stage ForceEnabled=0 via the deferred toggle path
            PumpUntil(() => vm.SaveStatusText == loc["Footer_DeferredPending"], "deferred pending footer");
            vm.Periphery.ResetCenterZ0On = true; // stage Z0 (PinMode[8] proxy)
            PumpUntil(() => session.GetDeferredDesiredValues().ContainsKey((FieldId.PinMode, 8)), "Z0 staged");
            var pin8 = vm.Periphery.PinsRight[3];
            pin8.SelectedIndex = pin8.OptionValues.ToList().IndexOf(1); // stage Generic on Pin 8
            PumpUntil(() => session.GetDeferredDesiredValues().ContainsKey((FieldId.PinMode, 7)), "PinMode staged");
            PumpMs(300);
            Assert.True(session.HasPendingDeferred);
            Assert.Equal(3, session.GetDeferredDesiredValues().Count);
            Assert.Equal(0, session.GetDeferredDesiredValues()[(FieldId.ForceEnabled, 0)]);
            Assert.Equal(7, session.GetDeferredDesiredValues()[(FieldId.PinMode, 8)]);
            Assert.Equal(1, session.GetDeferredDesiredValues()[(FieldId.PinMode, 7)]);
            Assert.Equal(1, session.Snapshot!.GetValue(FieldId.ForceEnabled)); // confirmed unchanged
            int writesAfterStage = channel.SentWrites.Count;

            channel.RaiseDisconnected(); // device drops before any Save
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected");
            PumpMs(300);

            Assert.False(session.HasPendingDeferred);
            Assert.Empty(session.GetDeferredDesiredValues());
            Assert.Equal(string.Empty, vm.SaveStatusText); // deferred footer cleared with the condition
            Assert.Equal("neutral", vm.SaveStatusKind);

            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpMs(400);

            Assert.Equal(1, session.Snapshot!.GetValue(FieldId.ForceEnabled)); // actual shown
            Assert.Equal(0, session.Snapshot.GetValue(FieldId.PinMode, 8));
            Assert.Equal(0, session.Snapshot.GetValue(FieldId.PinMode, 7));
            Assert.True(vm.Engineering.EnableForcesOn);
            Assert.Equal(writesAfterStage, channel.SentWrites.Count); // nothing replayed
            Assert.Equal(0, channel.SaveCount);
            Assert.Equal(string.Empty, vm.SaveStatusText);
        });
    }

    /// <summary>E3/T2a: staged deferred + Save sent + device never drops (no
    /// reboot) — the armed return deadline ends the operation terminally.
    /// Core cleared the pending list on SaveSent (before reboot proof); the
    /// late reconnect shows flash actuals and must never resolve to "Saved",
    /// and no repeat Save is sent.</summary>
    [Fact]
    public void DeferredSave_NoDisconnectTimeout_TerminalFailed_LateReconnectShowsActual()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            session.ExpectedReturnTimeout = TimeSpan.FromMilliseconds(120);

            vm.Engineering.EnableForcesOn = false;
            PumpUntil(() => vm.SaveStatusText == loc["Footer_DeferredPending"], "deferred staged");

            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            PumpMs(300);
            Assert.Equal(loc["Footer_Saving"], vm.SaveStatusText);

            Thread.Sleep(200);
            session.EvaluateExpectedReconnectDeadline();
            PumpUntil(() => vm.SaveStatusText == loc["Footer_SaveFailed"], "terminal failure after timeout");
            Assert.Equal("error", vm.SaveStatusKind);
            Assert.False(session.HasPendingDeferred); // cleared by Core on SaveSent, before reboot proof
            Assert.Empty(session.GetDeferredDesiredValues());
            Assert.Equal(1, channel.SaveCount); // no automatic repeat Save

            channel.RaiseDisconnected();
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after timeout");
            channel.PowerCycle(); // flash holds the fake-applied deferred value
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpMs(500);

            Assert.NotEqual(loc["Footer_Saved"], vm.SaveStatusText); // never retroactively Saved
            Assert.NotEqual("ok", vm.SaveStatusKind);
            Assert.Equal(string.Empty, vm.SaveStatusText); // F2: stale timeout error cleared on reconnect
            Assert.Equal("neutral", vm.SaveStatusKind);
            Assert.Equal(0, session.Snapshot!.GetValue(FieldId.ForceEnabled)); // actuals shown
            Assert.Equal(1, channel.SaveCount);
        });
    }

    /// <summary>E3/T2b (match): staged deferred + disconnect consumed during
    /// the Save send itself — the legitimate Save still confirms on reconnect
    /// when actuals match the expected set including the deferred intent.</summary>
    [Fact]
    public void DeferredSave_DisconnectDuringSaveSend_MatchingActual_Saved()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true) { DisconnectDuringSaveSend = true };
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);

            vm.Engineering.EnableForcesOn = false;
            PumpUntil(() => vm.SaveStatusText == loc["Footer_DeferredPending"], "deferred staged");

            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            PumpUntil(() => !vm.IsDeviceConnected, "device dropped during send");
            PumpMs(500); // in-flight assignment point runs after the consumed disconnect

            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_Saved"], "Saved on matching actuals incl. deferred");

            Assert.Equal("ok", vm.SaveStatusKind);
            Assert.Equal(0, session.Snapshot!.GetValue(FieldId.ForceEnabled));
            Assert.Equal(1, channel.SaveCount);
        });
    }

    /// <summary>E3/T2b (mismatch): same disconnect-during-Save-send flow, but
    /// the device returns with the OLD value — confirmation must fail, never
    /// "Saved", even though the deferred intent was part of the expected set.</summary>
    [Fact]
    public void DeferredSave_DisconnectDuringSaveSend_MismatchedActual_NotSaved()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true) { DisconnectDuringSaveSend = true };
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);

            vm.Engineering.EnableForcesOn = false;
            PumpUntil(() => vm.SaveStatusText == loc["Footer_DeferredPending"], "deferred staged");

            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            PumpUntil(() => !vm.IsDeviceConnected, "device dropped during send");
            PumpMs(500);

            channel.Visible[(FieldId.ForceEnabled, 0)] = 1; // device returns with the OLD value
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_SaveFailed"], "failure on mismatched actual");

            Assert.Equal("error", vm.SaveStatusKind);
            Assert.NotEqual(loc["Footer_Saved"], vm.SaveStatusText);
            Assert.Equal(1, channel.SaveCount);
        });
    }

    /// <summary>E3/T3 (UI variant): a genuine failure of the staging packet
    /// (third-value read-back) rolls the intent back, restores the actual
    /// value in the editors and surfaces the error footer — no pending
    /// journal entry, no Save packet.</summary>
    [Fact]
    public void DeferredStage_WriteFailure_RolledBack_FooterError_DesiredRestored()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true)
            {
                DeferredMismatchForField = FieldId.ForceEnabled,
            };
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);
            Assert.True(vm.Engineering.EnableForcesOn);

            try
            {
                vm.Engineering.EnableForcesOn = false;
                // E6: a terminal staging failure latches the write lockout, so
                // the footer shows the lockout (not the generic save failure)
                // and the deferred editor stays locked until reconnect+verify.
                PumpUntil(() => vm.SaveStatusText == loc["Footer_WriteLockout"], "lockout footer after failed staging");
                Assert.Equal("error", vm.SaveStatusKind);
                Assert.False(vm.Engineering.EnableForcesEditable);
                Assert.Contains(vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgWriteLockout");
                Assert.False(session.HasPendingDeferred); // rollback removed the registration
                Assert.Empty(session.GetDeferredDesiredValues());
                // E6: the lockout handler cycles the channel in the background,
                // so by assertion time the session is disconnected and the
                // editor shows the disconnected state (desired layer empty).
                Assert.Equal(0, channel.SaveCount);
                Assert.DoesNotContain(vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgDeferredPending");
            }
            finally
            {
                // The terminal writer outcome latched the process lockout by design;
                // reset test-only state so later tests in this process start clean
                // even when an assertion above fails.
                FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
            }
        });
    }

    /// <summary>E3/T4a: ForceEnabled through the VM — stage (deferred footer),
    /// cancel by toggling back (cancelled journal, footer clears), re-stage,
    /// Save and reconnect shows the persisted actual.</summary>
    [Fact]
    public void ForceEnabledUiLifecycle_StageCancelRestageSave()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);
            Assert.True(vm.Engineering.EnableForcesOn);

            vm.Engineering.EnableForcesOn = false;
            PumpUntil(() => vm.SaveStatusText == loc["Footer_DeferredPending"], "staged");
            Assert.Equal(0, session.GetDeferredDesiredValues()[(FieldId.ForceEnabled, 0)]);
            Assert.Equal(1, session.Snapshot!.GetValue(FieldId.ForceEnabled));

            vm.Engineering.EnableForcesOn = true; // back to actual = cancel before Save
            PumpUntil(() => !session.HasPendingDeferred, "cancelled");
            PumpMs(400);
            Assert.Contains(vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgDeferredCancelled");
            Assert.Equal(string.Empty, vm.SaveStatusText);
            Assert.True(vm.Engineering.EnableForcesOn);

            vm.Engineering.EnableForcesOn = false; // re-stage in the same connection
            PumpUntil(() => vm.SaveStatusText == loc["Footer_DeferredPending"], "re-staged");

            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            PumpMs(300);
            channel.RaiseDisconnected();
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
            channel.PowerCycle();
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_Saved"], "Saved after reconnect");

            Assert.Equal(0, session.Snapshot!.GetValue(FieldId.ForceEnabled));
            Assert.False(vm.Engineering.EnableForcesOn);
            Assert.Equal(1, channel.SaveCount);
        });
    }

    /// <summary>E3/T4b: staged intent is dropped on disconnect and the
    /// reconnect shows a divergent third actual value (not the baseline, not
    /// the staged intent) with no replay packets.</summary>
    [Fact]
    public void DeferredStaged_ReconnectWithDivergentActual_ShowsActualNoReplay()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);

            var pin8 = vm.Periphery.PinsRight[3];
            pin8.SelectedIndex = pin8.OptionValues.ToList().IndexOf(1); // stage Generic on Pin 8
            PumpUntil(() => session.HasPendingDeferred, "staged");
            Assert.Equal(1, session.GetDeferredDesiredValues()[(FieldId.PinMode, 7)]);

            channel.RaiseDisconnected();
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected");
            PumpMs(300);
            int writesBeforeReconnect = channel.SentWrites.Count;

            channel.Visible[(FieldId.PinMode, 7)] = 3; // device actually returns SPI CS (third value)
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpMs(400);

            Assert.Equal(3, session.Snapshot!.GetValue(FieldId.PinMode, 7)); // actual, not baseline(0)/staged(1)
            Assert.False(session.HasPendingDeferred);
            Assert.Empty(session.GetDeferredDesiredValues());
            Assert.Equal(writesBeforeReconnect, channel.SentWrites.Count); // no replay
            Assert.Equal(0, channel.SaveCount);
        });
    }

    /// <summary>E3/T4c: partial cancel at UI level — stage Force+Z0, cancel
    /// only Z0 (footer stays pending for the remaining intent), one combined
    /// Save persists only the remaining target.</summary>
    [Fact]
    public void DeferredPartialCancel_SavePersistsRemainingOnly()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);

            vm.Engineering.EnableForcesOn = false;
            PumpUntil(() => session.GetDeferredDesiredValues().ContainsKey((FieldId.ForceEnabled, 0)), "Force staged");
            vm.Periphery.ResetCenterZ0On = true;
            PumpUntil(() => session.GetDeferredDesiredValues().ContainsKey((FieldId.PinMode, 8)), "Z0 staged");

            vm.Periphery.ResetCenterZ0On = false; // cancel only Z0
            PumpUntil(() => !session.GetDeferredDesiredValues().ContainsKey((FieldId.PinMode, 8)), "Z0 cancelled");
            PumpMs(300);
            Assert.True(session.HasPendingDeferred); // Force intent remains
            Assert.Equal(loc["Footer_DeferredPending"], vm.SaveStatusText);

            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent");
            PumpMs(300);
            channel.RaiseDisconnected();
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
            channel.PowerCycle();
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_Saved"], "Saved after reconnect");

            Assert.Equal(0, session.Snapshot!.GetValue(FieldId.ForceEnabled)); // persisted
            Assert.Equal(0, session.Snapshot.GetValue(FieldId.PinMode, 8)); // cancelled: stays Disabled
            Assert.Equal(1, channel.SaveCount);
        });
    }

    /// <summary>E3/T5+F1: PinMode cancel presentation — re-selecting the actual
    /// mode cancels the stage and is journaled as CANCELLED (never as a second
    /// pending entry), and the footer reflects that nothing remains pending.</summary>
    [Fact]
    public void PinModeCancel_JournalCanceledNotPending_FooterCleared()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);

            var pin8 = vm.Periphery.PinsRight[3];
            pin8.SelectedIndex = pin8.OptionValues.ToList().IndexOf(1); // stage Generic
            PumpUntil(() => session.HasPendingDeferred, "staged");
            PumpMs(300);
            int pendingEntries = vm.Diagnostics.VisibleEntries.Count(e => e.MessageKey == "Diag_MsgDeferredPending");
            Assert.Equal(1, pendingEntries);

            var pin8Again = vm.Periphery.PinsRight[3]; // rows rebuilt by the staging ShowSnapshot
            pin8Again.SelectedIndex = pin8Again.OptionValues.ToList().IndexOf(0); // back to actual Disabled = cancel
            PumpUntil(() => !session.HasPendingDeferred, "cancelled");
            PumpMs(400);

            Assert.Contains(vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgDeferredCancelled");
            Assert.Equal(pendingEntries,
                vm.Diagnostics.VisibleEntries.Count(e => e.MessageKey == "Diag_MsgDeferredPending")); // no false pending entry
            Assert.Equal(string.Empty, vm.SaveStatusText); // nothing real remains pending
            Assert.Empty(session.GetDeferredDesiredValues());
            int cancelledEntries = vm.Diagnostics.VisibleEntries.Count(e => e.MessageKey == "Diag_MsgDeferredCancelled");
            int pin7Writes = channel.SentWrites.Count(w => w.Field == FieldId.PinMode && w.Index == 7);

            // Noop presentation (F1): re-confirming the already-actual option
            // stages nothing and must journal neither pending nor cancelled.
            // A combo cannot re-fire for the same index, so move the row
            // silently away and back with the callback detached, then invoke
            // the restored callback as a user re-confirmation would.
            var noopRow = vm.Periphery.PinsRight[3];
            var callback = noopRow.ChangedCallback;
            Assert.NotNull(callback);
            noopRow.ChangedCallback = null;
            noopRow.SelectedIndex = noopRow.OptionValues.ToList().IndexOf(1);
            noopRow.SelectedIndex = noopRow.OptionValues.ToList().IndexOf(0); // actual Disabled
            noopRow.ChangedCallback = callback;
            callback!.Invoke(noopRow);
            PumpMs(500);

            Assert.False(session.HasPendingDeferred);
            Assert.Equal(pendingEntries,
                vm.Diagnostics.VisibleEntries.Count(e => e.MessageKey == "Diag_MsgDeferredPending"));
            Assert.Equal(cancelledEntries,
                vm.Diagnostics.VisibleEntries.Count(e => e.MessageKey == "Diag_MsgDeferredCancelled"));
            Assert.Equal(pin7Writes, channel.SentWrites.Count(w => w.Field == FieldId.PinMode && w.Index == 7)); // no packet
            Assert.Equal(string.Empty, vm.SaveStatusText);
        });
    }

    /// <summary>E3/T5+F1 (multi-target): cancelling only the PinMode intent
    /// while another deferred intent (ForceEnabled) remains staged keeps the
    /// deferred footer and the other intent's Desired value.</summary>
    [Fact]
    public void PinModeCancel_WithOtherDeferredPending_FooterStaysPending()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);

            vm.Engineering.EnableForcesOn = false; // Force intent stays staged throughout
            PumpUntil(() => session.GetDeferredDesiredValues().ContainsKey((FieldId.ForceEnabled, 0)), "Force staged");

            var pin8 = vm.Periphery.PinsRight[3];
            pin8.SelectedIndex = pin8.OptionValues.ToList().IndexOf(1); // stage Generic on Pin 8
            PumpUntil(() => session.GetDeferredDesiredValues().ContainsKey((FieldId.PinMode, 7)), "PinMode staged");
            PumpMs(300);

            var pin8Again = vm.Periphery.PinsRight[3];
            pin8Again.SelectedIndex = pin8Again.OptionValues.ToList().IndexOf(0); // cancel PinMode only
            PumpUntil(() => !session.GetDeferredDesiredValues().ContainsKey((FieldId.PinMode, 7)), "PinMode cancelled");
            PumpMs(300);

            Assert.True(session.HasPendingDeferred); // Force intent remains
            Assert.Equal(0, session.GetDeferredDesiredValues()[(FieldId.ForceEnabled, 0)]);
            Assert.Equal(loc["Footer_DeferredPending"], vm.SaveStatusText);
            Assert.Contains(vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgDeferredCancelled");
        });
    }

    /// <summary>E3/T5+F2: a stale error footer from a previous connection is
    /// cleared by a successful new connection (no unfinished Save verification),
    /// while the journal keeps the error history. The footer is NOT cleared
    /// merely by disconnecting.</summary>
    [Fact]
    public void StaleErrorFooter_ClearedOnReconnect_JournalHistoryKept()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);

            // Produce a terminal error footer: Save refused pre-send by a foreign change.
            GrantEngineeringConfirmation(vm); // E5
            vm.Engineering.PGain = 20;
            PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.PGain && w.Value == 20), "PGain applied");
            PumpMs(300);
            channel.Visible[(FieldId.PGain, 0)] = 999;
            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_SaveFailed"], "error footer");
            Assert.Equal("error", vm.SaveStatusKind);
            Assert.Equal(0, channel.SaveCount);
            Assert.Contains(vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgSaveFailed");

            channel.RaiseDisconnected();
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected");
            PumpMs(300);
            Assert.Equal(loc["Footer_SaveFailed"], vm.SaveStatusText); // disconnect alone does not clear

            channel.Visible[(FieldId.PGain, 0)] = 10; // device truth at reconnect
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpMs(500);

            Assert.Equal(string.Empty, vm.SaveStatusText); // F2: stale error cleared on new connection
            Assert.Equal("neutral", vm.SaveStatusKind);
            Assert.Contains(vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgSaveFailed"); // history kept
        });
    }

    /// <summary>E3/T5: pre-send Save failure with deferred intent staged —
    /// nothing is sent, the intent is retained, and once a later successful
    /// edit clears the error transient the deferred warning returns; the
    /// retry then saves normally.</summary>
    [Fact]
    public void DeferredSave_PresendFailure_PendingRetained_WarningReturnsAfterErrorClears()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);

            vm.Engineering.EnableForcesOn = false;
            PumpUntil(() => vm.SaveStatusText == loc["Footer_DeferredPending"], "deferred staged");

            channel.Visible[(FieldId.PGain, 0)] = 999; // foreign change: combined Save must refuse pre-send
            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_SaveFailed"], "pre-send failure");
            Assert.Equal("error", vm.SaveStatusKind);
            Assert.Equal(0, channel.SaveCount); // nothing sent
            Assert.True(session.HasPendingDeferred); // intent retained
            Assert.Equal(0, session.GetDeferredDesiredValues()[(FieldId.ForceEnabled, 0)]);

            channel.Visible[(FieldId.PGain, 0)] = 10; // session truth restored
            vm.Effects.TotalEffect = 55; // successful edit ends the error transient
            PumpUntil(() => channel.SentWrites.Any(w => w.Field == FieldId.TotalEffectStrength && w.Value == 55), "edit applied");
            PumpUntil(() => vm.SaveStatusText == loc["Footer_DeferredPending"], "deferred warning returns");

            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => channel.SaveCount == 1, "Save sent on retry");
            PumpMs(300);
            channel.RaiseDisconnected();
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after save");
            channel.PowerCycle();
            channel.ReconnectAsNewGeneration();
            ConnectNow(session, vm);
            PumpUntil(() => vm.SaveStatusText == loc["Footer_Saved"], "Saved after retry");

            Assert.Equal(0, session.Snapshot!.GetValue(FieldId.ForceEnabled));
            Assert.Equal(55, vm.Effects.TotalEffect);
            Assert.Equal(1, channel.SaveCount);
        });
    }

    /// <summary>E3/T5+F3(+F4 policy): deferred toggles honor the editor lock
    /// (suppressed while locked, editable otherwise), and merely staging a
    /// deferred intent does NOT lock editors (immediate edits ride the same
    /// combined Save by design).</summary>
    [Fact]
    public void DeferredToggles_EditorsLockedSuppressEditable_StagingDoesNotLock()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: false); // Light: Z0 toggle is the editable surface
            using var session = NewSession(new FakeHidTransport(channel));
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { }, session, 15.0, _ => { });
            ConnectNow(session, vm);
            PumpMs(300);

            Assert.True(vm.Engineering.EnableForcesEditable);
            Assert.True(vm.Periphery.ResetCenterZ0Editable);

            vm.Engineering.SetEditorsLocked(true);
            vm.Periphery.SetEditorsLocked(true);
            PumpMs(200);
            Assert.False(vm.Engineering.EnableForcesEditable);
            Assert.False(vm.Periphery.ResetCenterZ0Editable);

            vm.Engineering.SetEditorsLocked(false);
            vm.Periphery.SetEditorsLocked(false);
            PumpMs(200);
            Assert.True(vm.Engineering.EnableForcesEditable);
            Assert.True(vm.Periphery.ResetCenterZ0Editable);

            vm.Engineering.EnableForcesOn = false; // stage: editors must stay unlocked
            PumpUntil(() => session.HasPendingDeferred, "deferred staged");
            PumpMs(300);
            Assert.True(vm.Engineering.EnableForcesEditable);
        });
    }

    // ---- E6: write-lockout lock -> auto-reconnect -> verified clear ----

    /// <summary>E6 happy path: a latched write fault locks editors, cycles the
    /// channel through the existing auto-reconnect, shows the actual values
    /// of the fresh snapshot and unlocks only after the verified clear; the
    /// recovered footer auto-clears after ~5s and nothing is resent.</summary>
    [Fact]
    public void WriteLockout_LatchedFault_LocksEditors_ReconnectVerifiedClearsWithActuals()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true)
            {
                IgnoreWritesForField = FieldId.PGain, // device never applies: read-back mismatch -> latch
            };
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            try
            {
                ConnectNow(session, vm);
                PumpMs(300);
                GrantEngineeringConfirmation(vm);

                vm.Engineering.PGain = 20;
                PumpUntil(() => vm.SaveStatusText == loc["Footer_WriteLockout"], "lockout footer after fault");
                Assert.Equal("error", vm.SaveStatusKind);
                Assert.False(vm.Engineering.PGainEditable);
                Assert.False(vm.SaveEnabled);
                Assert.Contains(vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgWriteLockout");
                Assert.Single(channel.SentWrites); // only the faulted attempt

                // The single reconnect cycle runs in the background.
                PumpUntil(() => !channel.IsConnected, "fault channel cycled");
                PumpMs(300);
                Assert.Equal(loc["Footer_WriteLockout"], vm.SaveStatusText); // disconnect does not erase it

                channel.Visible[(FieldId.PGain, 0)] = 77; // actual device state while away
                channel.ReconnectAsNewGeneration();
                ConnectNow(session, vm);

                PumpUntil(() => vm.SaveStatusText == loc["Footer_WriteLockoutRecovered"],
                    "recovered footer after verified reconnect",
                    dump: () => $"text={vm.SaveStatusText} kind={vm.SaveStatusKind} latch={FFBeast.Core.Transport.ProcessWriteLockout.IsLatched}");
                Assert.False(FFBeast.Core.Transport.ProcessWriteLockout.IsLatched);
                Assert.True(vm.Engineering.PGainEditable);
                Assert.Equal(77, vm.Engineering.PGain); // factual value shown
                Assert.Single(channel.SentWrites); // recovery resent nothing
                Assert.Contains(vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgRecoverySucceeded");

                // Temporary recovered status auto-clears (~5s) without a new action.
                PumpUntil(() => vm.SaveStatusText != loc["Footer_WriteLockoutRecovered"],
                    "recovered footer auto-clears", timeoutMs: 9000);
                Assert.Equal(string.Empty, vm.SaveStatusText);

                channel.IgnoreWritesForField = null;
                vm.Engineering.PGain = 30;
                PumpUntil(() => channel.SentWrites.Count == 2
                    && channel.Visible[(FieldId.PGain, 0)] == 30, "new write after recovery");
            }
            finally
            {
                FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
            }
        });
    }

    /// <summary>E6 failure path: reconnect with a different controller keeps
    /// the lock (terminal footer + journal), actuals are still shown.</summary>
    [Fact]
    public void WriteLockout_IdentityMismatchAfterReconnect_KeepsLock()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true)
            {
                IgnoreWritesForField = FieldId.PGain,
            };
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            try
            {
                ConnectNow(session, vm);
                PumpMs(300);
                GrantEngineeringConfirmation(vm);

                vm.Engineering.PGain = 20;
                PumpUntil(() => vm.SaveStatusText == loc["Footer_WriteLockout"], "lockout footer after fault");
                PumpUntil(() => !channel.IsConnected, "fault channel cycled");

                channel.Visible[(FieldId.PGain, 0)] = 77;
                channel.SerialWord = 0x0BAD0002u; // substituted controller
                channel.ReconnectAsNewGeneration();
                ConnectNow(session, vm);

                PumpUntil(() => vm.SaveStatusText == loc["Footer_WriteLockoutLocked"],
                    "terminal lockout footer after identity mismatch",
                    dump: () => $"text={vm.SaveStatusText} latch={FFBeast.Core.Transport.ProcessWriteLockout.IsLatched}");
                Assert.True(FFBeast.Core.Transport.ProcessWriteLockout.IsLatched);
                Assert.False(vm.Engineering.PGainEditable);
                Assert.False(vm.SaveEnabled);
                Assert.Equal(77, vm.Engineering.PGain); // actuals shown read-only
                Assert.Single(channel.SentWrites);
                Assert.Contains(vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgRecoveryFailed");
            }
            finally
            {
                FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
            }
        });
    }

    /// <summary>E6 scope guard: a pre-send refusal (stale snapshot) is not a
    /// critical error — no lockout, no reconnect cycle, plain error footer.</summary>
    [Fact]
    public void WriteLockout_PresendDenial_DoesNotLockOrCycle()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = NewSession(new FakeHidTransport(channel));
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { });
            try
            {
                ConnectNow(session, vm);
                PumpMs(300);
                GrantEngineeringConfirmation(vm);

                channel.Visible[(FieldId.PGain, 0)] = 999; // foreign change -> stale refusal, nothing sent
                vm.Engineering.PGain = 20;
                PumpUntil(() => vm.SaveStatusText == loc["Footer_SaveFailed"], "generic stale-error footer");
                PumpMs(400);

                Assert.False(FFBeast.Core.Transport.ProcessWriteLockout.IsLatched);
                Assert.True(channel.IsConnected); // no reconnect cycle
                Assert.True(vm.IsDeviceConnected);
                Assert.Empty(channel.SentWrites);
                Assert.DoesNotContain(vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgWriteLockout");
            }
            finally
            {
                FFBeast.Core.Transport.ProcessWriteLockout.ResetForTests();
            }
        });
    }

}
