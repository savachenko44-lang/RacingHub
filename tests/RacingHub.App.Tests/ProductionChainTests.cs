using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using RacingHub.App.Localization;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

/// <summary>
/// Production-chain integration tests (E8.6 fix3 diagnosis): real MainViewModel
/// + FFBeastSession over a stateful fake HID channel. A user edit on a VM
/// property must produce a correct HID packet through the protected writer,
/// and a successful read-back must keep the edited value in the UI (and synced
/// across pages). Runs entirely on one STA thread with dispatcher pumping.
/// </summary>
[Collection("WpfSta")]
public sealed class ProductionChainTests
{
    private sealed class Harness(FakeHidChannel channel, FFBeastSession session, MainViewModel vm)
    {
        public FakeHidChannel Channel { get; } = channel;
        public FFBeastSession Session { get; } = session;
        public MainViewModel Vm { get; } = vm;
    }

    private static void RunOnSta(bool registered, Action<Harness> body) => StaTestHost.Run(() =>
    {
        var channel = new FakeHidChannel(registered);
        var session = new FFBeastSession(new FakeHidTransport(channel));
        try
        {
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session);
            body(new Harness(channel, session, vm));
        }
        finally
        {
            try { session.Dispose(); } catch { }
        }
    });

    private static void PumpUntil(Func<bool> condition, string what, int timeoutMs = 8000, Func<string>? dump = null)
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

    private static string JournalDump(MainViewModel vm)
        => string.Join(" | ", vm.Diagnostics.VisibleEntries.Take(6).Select(e => $"{e.LevelText} {e.Message}"));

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

    private static void Connect(Harness h)
    {
        Assert.True(Task.Run(() => h.Session.Connect()).Result);
        PumpUntil(() => h.Vm.IsDeviceConnected, "device connected + snapshot applied");
    }

    private static void EditExpectApplied(Harness h, Action setValue, FieldId field, int index, long value, Func<double> readBack)
    {
        int before = h.Channel.SentWrites.Count;
        setValue();
        PumpMs(300);
        var vmType = typeof(MainViewModel);
        int pendingCount = ((System.Collections.IDictionary)vmType.GetField("_pendingEdits", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(h.Vm)!).Count;
        bool applying = (bool)vmType.GetField("_applyingSnapshot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(h.Vm)!;
        var editTimer = vmType.GetField("_editTimer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(h.Vm) as DispatcherTimer;
        Assert.True(pendingCount > 0,
            $"edit was not queued: pending={pendingCount} applyingSnapshot={applying} timerEnabled={editTimer?.IsEnabled} timerInterval={editTimer?.Interval} journal=[{JournalDump(h.Vm)}]");
        PumpMs(4000);
        bool inProgress = (bool)vmType.GetField("_editInProgressBacking", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(h.Vm)!;
        int pendingNow = ((System.Collections.IDictionary)vmType.GetField("_pendingEdits", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(h.Vm)!).Count;
        Assert.True(
            h.Channel.SentWrites.Skip(before).Any(w => w.Field == field && w.Index == index && w.Value == value),
            $"packet for {field}={value}; journal=[{JournalDump(h.Vm)}]; footer='{h.Vm.SaveStatusText}'; sentTotal={h.Channel.SentWrites.Count}; pendingNow={pendingNow}; editInProgress={inProgress}; timerNull={editTimer is null}; timerEnabled={editTimer?.IsEnabled}; appCurrent={Application.Current is not null}");
        PumpMs(1200); // debounce + write + refresh settle
        Assert.Equal(value, (long)Math.Round(readBack()));
        Assert.Equal(value, h.Session.Snapshot!.GetValue(field, index));
    }

    [Fact]
    public void Disconnect_CancelsPendingEdits_AndDisablesControls()
    {
        RunOnSta(registered: false, h =>
        {
            Connect(h);
            Assert.True(h.Vm.Effects.TotalEffectEditable);
            h.Vm.Effects.TotalEffect = 42; // queued, debounce not yet elapsed
            PumpMs(150);

            h.Session.DisconnectManually();
            PumpUntil(() => !h.Vm.IsDeviceConnected, "disconnect applied");

            var pending = (System.Collections.IDictionary)typeof(MainViewModel)
                .GetField("_pendingEdits", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(h.Vm)!;
            Assert.Empty(pending);
            Assert.False(h.Vm.SaveEnabled);
            Assert.False(h.Vm.CanResetCenter);
            Assert.False(h.Vm.CanRebootDevice);
            Assert.False(h.Vm.Effects.TotalEffectEditable);
            Assert.False(h.Vm.Effects.MotionRangeEditable);
            Assert.Equal("—", h.Vm.Effects.TotalEffectText);
            PumpMs(1200); // debounce window passes: nothing may be sent now
            Assert.DoesNotContain(h.Channel.SentWrites, w => w.Field == FieldId.TotalEffectStrength);
        });
    }

    private static T? FindByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is FrameworkElement fe && fe.FindName(name) is T byName)
        {
            return byName;
        }
        if (root is T candidate && candidate.Name == name)
        {
            return candidate;
        }
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = FindByName<T>(System.Windows.Media.VisualTreeHelper.GetChild(root, i), name);
            if (found is not null)
            {
                return found;
            }
        }
        return null;
    }

    [Fact]
    public void SliderField_ManualEntry_CommitsSyncsThumb_InvalidReverts()
    {
        StaTestHost.Run(() =>
        {
            var field = new RacingHub.App.Views.Controls.SliderField
            {
                Minimum = 180,
                Maximum = 1080,
                Value = 540,
            };
            var textBox = FindByName<TextBox>(field, "ValueTextBox");
            var slider = FindByName<Slider>(field, "ValueSlider");
            Assert.NotNull(textBox);
            Assert.NotNull(slider);
            Assert.True(slider!.IsMoveToPointEnabled);

            // RelativeSource ancestor bindings need a real visual tree.
            var window = new Window { Content = field, Width = 440, Height = 140 };
            window.Show();
            PumpMs(300);
            textBox!.Focus();
            textBox.Text = "720";
            textBox.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
            Assert.Equal(720, field.Value);
            Assert.True(slider!.Value == 720,
                $"slider thumb not synced: slider={slider.Value} min={slider.Minimum} max={slider.Maximum} field={field.Value}");

            textBox.Focus();
            textBox.Text = "9999"; // out of range: must revert without changing Value
            textBox.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
            Assert.Equal(720, field.Value);
            Assert.Equal("720", textBox.Text);

            window.Close();
            Assert.True(RacingHub.App.Views.Controls.SliderField.TryParseInRange("1080", 180, 1080, out double ok) && ok == 1080);
            Assert.False(RacingHub.App.Views.Controls.SliderField.TryParseInRange("1081", 180, 1080, out _));
            Assert.False(RacingHub.App.Views.Controls.SliderField.TryParseInRange("", 180, 1080, out _));
            Assert.True(RacingHub.App.Views.Controls.SliderField.IsAcceptableCandidate("72", 180, 1080, finalCommit: false));
            Assert.False(RacingHub.App.Views.Controls.SliderField.IsAcceptableCandidate("9999", 180, 1080, finalCommit: false));
        });
    }

    [Fact]
    public void ToggleField_ClickFlips_AndDisconnectedShowsDash()
    {
        StaTestHost.Run(() =>
        {
            var toggle = new RacingHub.App.Views.Controls.ToggleField();
            var pill = FindByName<FrameworkElement>(toggle, "PillGrid");
            Assert.NotNull(pill);
            var args = new System.Windows.Input.MouseButtonEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent,
                Source = pill,
            };
            pill!.RaiseEvent(args);
            Assert.True(toggle.Value);

            toggle.IsDisconnected = true;
            var dash = FindByName<TextBlock>(toggle, "DashTextBlock");
            var onText = FindByName<TextBlock>(toggle, "OnTextBlock");
            var offText = FindByName<TextBlock>(toggle, "OffTextBlock");
            Assert.NotNull(dash);
            Assert.Equal(Visibility.Visible, dash!.Visibility);
            Assert.Equal(Visibility.Collapsed, onText!.Visibility);
            Assert.Equal(Visibility.Collapsed, offText!.Visibility);
        });
    }

    [Fact]
    public void CenterAndMotionRange_CommandsReachFakeHid()
    {
        RunOnSta(registered: false, h =>
        {
            Connect(h);
            h.Vm.ResetCenterCommand.Execute(null);
            PumpUntil(() => h.Channel.GenericCommands.Contains(0x04), "ResetCenter packet 0x04 sent");
            Assert.Contains(h.Vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgCenterSent");

            h.Vm.Effects.MotionRange = 720;
            PumpUntil(() => h.Channel.SentWrites.Any(w => w.Field == FieldId.MotionRange && w.Value == 720),
                "MotionRange packet");
            PumpMs(1200);
            Assert.Equal(720, h.Vm.Effects.MotionRange);
            Assert.Equal(720, h.Vm.MotionRangeValue);
        });
    }

    [Fact]
    public void DirectSessionWrite_TotalEffect_ReachesFakeHid()
    {
        RunOnSta(registered: false, h =>
        {
            Connect(h);
            var result = h.Session.TryWriteField(FieldId.TotalEffectStrength, 0, 42);
            Assert.True(result.Outcome == SettingsWriteOutcome.AppliedVerified,
                $"direct write outcome={result.Outcome} detail={result.Detail}");
            Assert.Contains(h.Channel.SentWrites, w => w.Field == FieldId.TotalEffectStrength && w.Value == 42);
        });
    }

    [Fact]
    public void LightChain_AllAvailableMainSettings_ReachFakeHidAndStick()
    {
        RunOnSta(registered: false, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;
            vm.ConfirmationDialogOverride = (_, _, _, _) => true; // E5: PGain/IGain grant (dialog behavior covered by the dedicated E5 tests)

            EditExpectApplied(h, () => vm.Effects.MotionRange = 720, FieldId.MotionRange, 0, 720, () => vm.Effects.MotionRange);
            EditExpectApplied(h, () => vm.Effects.TotalEffect = 42, FieldId.TotalEffectStrength, 0, 42, () => vm.Effects.TotalEffect);
            EditExpectApplied(h, () => vm.Effects.StaticDampening = 5, FieldId.StaticDampeningStrength, 0, 5, () => vm.Effects.StaticDampening);
            EditExpectApplied(h, () => vm.Engineering.PowerLimit = 30, FieldId.PowerLimit, 0, 30, () => vm.Engineering.PowerLimit);
            EditExpectApplied(h, () => vm.Engineering.PGain = 11, FieldId.PGain, 0, 11, () => vm.Engineering.PGain);
            EditExpectApplied(h, () => vm.Engineering.IGain = 110, FieldId.IGain, 0, 110, () => vm.Engineering.IGain);
            EditExpectApplied(h, () => vm.Engineering.CalibrationMagnitude = 10, FieldId.CalibrationMagnitude, 0, 10, () => vm.Engineering.CalibrationMagnitude);
            EditExpectApplied(h, () => vm.Effects.InvertConstantOn = true, FieldId.DirectXConstantDirection, 0, 1, () => vm.Effects.InvertConstantOn ? 1 : -1);

            // Cross-page sync: main-page mirrors must follow the edits above.
            Assert.Equal(720, vm.MotionRangeValue);
            Assert.Equal(42, vm.TotalEffectValue);
            Assert.Equal(30, vm.PowerLimitValue);

            // CalibrationSpeed in Light: packet sent, device ignores it, UI reverts
            // to the actual value and journals the outcome.
            int before = h.Channel.SentWrites.Count;
            vm.Engineering.CalibrationSpeed = 50;
            PumpUntil(() => h.Channel.SentWrites.Skip(before).Any(w => w.Field == FieldId.CalibrationSpeed && w.Value == 50),
                "CalibrationSpeed packet sent");
            PumpMs(1200);
            Assert.Equal(100, vm.Engineering.CalibrationSpeed);
            Assert.Contains(vm.Diagnostics.VisibleEntries,
                e => e.MessageKey == "Diag_MsgWriteNotApplied" && e.Message.StartsWith("CalibrationSpeed: requested 50,"));
        });
    }

    [Fact]
    public void ProChain_AllAvailableMainSettings_ReachFakeHidAndStick()
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;
            vm.ConfirmationDialogOverride = (_, _, _, _) => true; // E5: PGain/IGain grant (dialog behavior covered by the dedicated E5 tests)

            EditExpectApplied(h, () => vm.Effects.MotionRange = 720, FieldId.MotionRange, 0, 720, () => vm.Effects.MotionRange);
            EditExpectApplied(h, () => vm.Effects.TotalEffect = 50, FieldId.TotalEffectStrength, 0, 50, () => vm.Effects.TotalEffect);
            EditExpectApplied(h, () => vm.Effects.IntegratedSpring = 5, FieldId.IntegratedSpringStrength, 0, 5, () => vm.Effects.IntegratedSpring);
            EditExpectApplied(h, () => vm.Effects.StaticDampening = 3, FieldId.StaticDampeningStrength, 0, 3, () => vm.Effects.StaticDampening);
            EditExpectApplied(h, () => vm.Effects.DynamicDampening = 50, FieldId.DynamicDampeningStrength, 0, 50, () => vm.Effects.DynamicDampening);
            EditExpectApplied(h, () => vm.Effects.SoftStopStrength = 50, FieldId.SoftStopStrength, 0, 50, () => vm.Effects.SoftStopStrength);
            EditExpectApplied(h, () => vm.Effects.SoftStopDampening = 5, FieldId.SoftStopDampeningStrength, 0, 5, () => vm.Effects.SoftStopDampening);
            EditExpectApplied(h, () => vm.Effects.DxSpring = 50, FieldId.DirectXSpringStrength, 0, 50, () => vm.Effects.DxSpring);
            EditExpectApplied(h, () => vm.Effects.DxConstant = 50, FieldId.DirectXConstantStrength, 0, 50, () => vm.Effects.DxConstant);
            EditExpectApplied(h, () => vm.Effects.DxPeriodic = 60, FieldId.DirectXPeriodicStrength, 0, 60, () => vm.Effects.DxPeriodic);
            EditExpectApplied(h, () => vm.Engineering.PowerLimit = 30, FieldId.PowerLimit, 0, 30, () => vm.Engineering.PowerLimit);
            EditExpectApplied(h, () => vm.Engineering.PGain = 11, FieldId.PGain, 0, 11, () => vm.Engineering.PGain);
            EditExpectApplied(h, () => vm.Engineering.IGain = 110, FieldId.IGain, 0, 110, () => vm.Engineering.IGain);
            EditExpectApplied(h, () => vm.Engineering.PositionSmoothing = 10, FieldId.PositionSmoothing, 0, 10, () => vm.Engineering.PositionSmoothing);
            EditExpectApplied(h, () => vm.Engineering.CalibrationMagnitude = 10, FieldId.CalibrationMagnitude, 0, 10, () => vm.Engineering.CalibrationMagnitude);
            EditExpectApplied(h, () => vm.Engineering.CalibrationSpeed = 50, FieldId.CalibrationSpeed, 0, 50, () => vm.Engineering.CalibrationSpeed);
            EditExpectApplied(h, () => vm.Effects.InvertConstantOn = true, FieldId.DirectXConstantDirection, 0, 1, () => vm.Effects.InvertConstantOn ? 1 : -1);
            EditExpectApplied(h, () => vm.Engineering.DebugForcesOn = true, FieldId.DebugTorque, 0, 1, () => vm.Engineering.DebugForcesOn ? 1 : 0);

            Assert.Equal(720, vm.MotionRangeValue);
            Assert.Equal(50, vm.TotalEffectValue);
            Assert.Equal(30, vm.PowerLimitValue);
        });
    }

    // ---- E8.6 fix5: long mixed sequences over one app session ----

    [Fact]
    public void LongSequence_Light_ImmediateDeferredCancelRestageSaveReconnect_StaysSynced()
    {
        RunOnSta(registered: false, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;

            // SpeedBuffer baseline on the fake device is 2 (never edited by anyone).
            Assert.Equal(2, vm.Engineering.SpeedBufferSize);
            Assert.True(vm.Engineering.SpeedBufferSizeProLocked);
            Assert.False(vm.Engineering.SpeedBufferSizeEditable);

            EditExpectApplied(h, () => vm.Effects.TotalEffect = 42,
                FieldId.TotalEffectStrength, 0, 42, () => vm.Effects.TotalEffect);

            // Deferred Z0 on: Desired shows the staged value, Confirmed stays 0.
            vm.Periphery.ResetCenterZ0On = true;
            PumpUntil(() => h.Session.HasPendingDeferred, "Z0 staged");
            PumpMs(600);
            Assert.True(vm.Periphery.ResetCenterZ0On);
            Assert.Equal(0, h.Session.Snapshot!.GetValue(FieldId.PinMode, 8));

            // Ordinary edit while deferred is pending rides the same session.
            EditExpectApplied(h, () => vm.Effects.TotalEffect = 55,
                FieldId.TotalEffectStrength, 0, 55, () => vm.Effects.TotalEffect);
            Assert.True(vm.Periphery.ResetCenterZ0On);
            Assert.Equal(2, vm.Engineering.SpeedBufferSize);

            // Page/tab switches must not lose or revert anything.
            vm.NavigateCommand.Execute("base-settings");
            vm.SelectBaseTabCommand.Execute("effects");
            PumpMs(200);
            vm.SelectBaseTabCommand.Execute("engineering");
            PumpMs(200);
            vm.NavigateCommand.Execute("main");
            PumpMs(200);
            Assert.Equal(55, vm.Effects.TotalEffect);
            Assert.True(vm.Periphery.ResetCenterZ0On);

            // Toggle the deferred value back to the original: cancel before Save.
            vm.Periphery.ResetCenterZ0On = false;
            PumpUntil(() => !h.Session.HasPendingDeferred, "Z0 cancel completed");
            PumpMs(500);
            Assert.False(vm.Periphery.ResetCenterZ0On);
            Assert.Equal(55, vm.Effects.TotalEffect);

            // Stage it again, then Save & Reboot (simulated power cycle + reconnect).
            vm.Periphery.ResetCenterZ0On = true;
            PumpUntil(() => h.Session.HasPendingDeferred, "Z0 restaged");
            PumpMs(500);
            Assert.True(vm.Periphery.ResetCenterZ0On);
            Assert.True(vm.SaveEnabled);

            vm.SavePendingCommand.Execute(null);
            PumpUntil(() => h.Channel.SaveCount == 1, "one Save sent");
            PumpMs(500);
            Assert.False(h.Session.HasPendingDeferred);

            h.Session.DisconnectManually();
            PumpUntil(() => !vm.IsDeviceConnected, "disconnect after Save");
            h.Channel.PowerCycle();
            h.Channel.ReconnectAsNewGeneration();
            h.Session.RestartAutoReconnect();
            Assert.True(Task.Run(() => h.Session.Connect()).Result);
            PumpUntil(() => vm.IsDeviceConnected, "reconnect after Save");
            PumpMs(900);

            Assert.False(h.Session.HasPendingDeferred);
            Assert.True(vm.Periphery.ResetCenterZ0On);
            Assert.Equal(7, h.Session.Snapshot!.GetValue(FieldId.PinMode, 8));
            Assert.Equal(55, vm.Effects.TotalEffect);

            // SpeedBuffer survived the whole sequence untouched (value + no packets).
            Assert.Equal(2, vm.Engineering.SpeedBufferSize);
            Assert.DoesNotContain(h.Channel.SentWrites, w => w.Field == FieldId.SpeedBufferSize);

            // Exact packet audit: no extra or repeated HID writes.
            Assert.Equal(new long[] { 42, 55 },
                h.Channel.SentWrites.Where(w => w.Field == FieldId.TotalEffectStrength).Select(w => w.Value).ToArray());
            Assert.Equal(new long[] { 1, 0, 1 },
                h.Channel.SentWrites.Where(w => w.Field == FieldId.ResetCenterOnZ0).Select(w => w.Value).ToArray());
            Assert.Equal(1, h.Channel.SaveCount);
        });
    }

    [Fact]
    public void SlowWrite_NewEditDuringFlight_IsNotLost_NoExtraWrites()
    {
        RunOnSta(registered: false, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;
            h.Channel.SendDelay = TimeSpan.FromMilliseconds(900);

            vm.Effects.TotalEffect = 42;
            PumpMs(1500); // debounce (700 ms) elapsed; first write is in flight (900 ms send)
            vm.Effects.TotalEffect = 77; // newer edit before the first write completes
            PumpMs(300);
            Assert.Equal(77, vm.Effects.TotalEffect); // Desired already shows the newer value

            PumpUntil(() => h.Session.Snapshot!.GetValue(FieldId.TotalEffectStrength) == 77,
                "second write applied",
                dump: () => $"sent=[{string.Join(",", h.Channel.SentWrites.Where(w => w.Field == FieldId.TotalEffectStrength).Select(w => w.Value))}] vm={vm.Effects.TotalEffect} session={h.Session.Snapshot?.GetValue(FieldId.TotalEffectStrength)} journal=[{JournalDump(vm)}]");
            PumpMs(1500);
            h.Channel.SendDelay = TimeSpan.Zero;

            Assert.Equal(77, vm.Effects.TotalEffect);
            Assert.Equal(77, vm.TotalEffectValue);
            Assert.Equal(new long[] { 42, 77 },
                h.Channel.SentWrites.Where(w => w.Field == FieldId.TotalEffectStrength).Select(w => w.Value).ToArray());
        });
    }

    [Fact]
    public void AppRestart_DropsPendingIntent_NoPacketsOnConnect()
    {
        RunOnSta(registered: false, h =>
        {
            Connect(h);
            h.Vm.Periphery.ResetCenterZ0On = true;
            PumpUntil(() => h.Session.HasPendingDeferred, "Z0 staged",
                dump: () => $"vmZ0={h.Vm.Periphery.ResetCenterZ0On} connected={h.Vm.IsDeviceConnected} sentZ0=[{string.Join(",", h.Channel.SentWrites.Where(w => w.Field == FieldId.ResetCenterOnZ0).Select(w => w.Value))}] journal=[{JournalDump(h.Vm)}]");
            PumpMs(500);
            Assert.True(h.Vm.Periphery.ResetCenterZ0On);

            // Full app restart: old session disposed, new session + VM over the
            // same fake channel. Under the simplified model the controller is
            // the only source of truth: nothing is restored or replayed.
            h.Session.DisconnectManually();
            PumpUntil(() => !h.Vm.IsDeviceConnected, "first session disconnected");
            h.Session.Dispose();

            var session2 = new FFBeastSession(new FakeHidTransport(h.Channel));
            var vm2 = TestVms.Create(new LocalizationService("en"), "main",
                _ => { }, _ => { }, session2);
            h.Channel.ReconnectAsNewGeneration();
            int writesBeforeConnect = h.Channel.SentWrites.Count;
            Assert.True(Task.Run(() => session2.Connect()).Result);
            PumpUntil(() => vm2.IsDeviceConnected, "second session connected");
            PumpMs(800);

            Assert.False(vm2.Periphery.ResetCenterZ0On); // actual snapshot value (0)
            Assert.Equal(0, session2.Snapshot!.GetValue(FieldId.PinMode, 8));
            Assert.False(session2.HasPendingDeferred);
            Assert.Equal(writesBeforeConnect, h.Channel.SentWrites.Count); // zero replay packets
            Assert.Equal(0, h.Channel.SaveCount);
            Assert.Empty(h.Channel.GenericCommands);
            Assert.Equal(0, h.Channel.Visible[(FieldId.PinMode, 8)]);

            session2.Dispose();
        });
    }

    [Fact]
    public void SpeedBuffer_Pro_NotProLocked_ActualValueShown()
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            Assert.Equal(2, h.Vm.Engineering.SpeedBufferSize);
            Assert.False(h.Vm.Engineering.SpeedBufferSizeProLocked);
            // E8.6 PRO ranges: 2-32 range admission unlocks editing in PRO.
            Assert.True(h.Vm.Engineering.SpeedBufferSizeEditable);
        });
    }

    private static List<TextBlock> FindTextBlocks(DependencyObject root)
    {
        var found = new List<TextBlock>();
        if (root is TextBlock tb)
        {
            found.Add(tb);
        }
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            found.AddRange(FindTextBlocks(System.Windows.Media.VisualTreeHelper.GetChild(root, i)));
        }
        return found;
    }

    [Fact]
    public void SliderField_VisibilityPipeline_DisconnectedDashAndProLockExclusive()
    {
        StaTestHost.Run(() =>
        {
            var field = new RacingHub.App.Views.Controls.SliderField
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
            };
            var window = new Window { Content = field, Width = 440, Height = 140 };
            window.Show();
            PumpMs(300);

            var textBox = FindByName<TextBox>(field, "ValueTextBox")!;
            var blocks = FindTextBlocks(field);
            var dash = blocks.First(b => b.Text == "—");
            var pro = blocks.First(b => b.Text.Contains("PRO"));

            // Connected, unlocked: number only.
            Assert.Equal(Visibility.Visible, textBox.Visibility);
            Assert.Equal(Visibility.Collapsed, dash.Visibility);
            Assert.Equal(Visibility.Collapsed, pro.Visibility);

            // Connected, PRO-locked: lock only.
            field.IsProLocked = true;
            PumpMs(250);
            Assert.Equal(Visibility.Collapsed, textBox.Visibility);
            Assert.Equal(Visibility.Collapsed, dash.Visibility);
            Assert.Equal(Visibility.Visible, pro.Visibility);

            // Disconnected (even PRO-locked): dash only — never "0" over "—".
            field.IsDisconnected = true;
            PumpMs(250);
            Assert.Equal(Visibility.Collapsed, textBox.Visibility);
            Assert.Equal(Visibility.Visible, dash.Visibility);
            Assert.Equal(Visibility.Collapsed, pro.Visibility);

            window.Close();
        });
    }

    [Fact]
    public void SliderField_FocusMouseUpSelectsAll_CollapsedLostFocusSyncsThumb()
    {
        StaTestHost.Run(() =>
        {
            var field = new RacingHub.App.Views.Controls.SliderField
            {
                Minimum = 0,
                Maximum = 100,
                Value = 50,
            };
            var window = new Window { Content = field, Width = 440, Height = 140 };
            window.Show();
            PumpMs(300);

            var textBox = FindByName<TextBox>(field, "ValueTextBox")!;
            var slider = FindByName<Slider>(field, "ValueSlider")!;

            // Mouse click that focuses the box: selection survives the click.
            slider.Focus();
            PumpMs(150);
            Assert.False(textBox.IsFocused);
            textBox.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseDownEvent,
                Source = textBox,
            });
            textBox.Focus();
            textBox.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseUpEvent,
                Source = textBox,
            });
            PumpMs(150);
            Assert.True(textBox.IsFocused);
            Assert.Equal(textBox.Text.Length, textBox.SelectionLength);

            // LostFocus commit while visible syncs the thumb immediately.
            textBox.Text = "72";
            PumpMs(100);
            Assert.True(textBox.IsFocused, $"textbox not focused before focus move (text='{textBox.Text}')");
            slider.Focus(); // real focus transfer, as a click on the slider would do
            PumpMs(300);
            Assert.True(field.Value == 72,
                $"LostFocus commit: field={field.Value} text='{textBox.Text}' focused={textBox.IsFocused}");
            Assert.Equal(72, slider.Value);

            // LostFocus caused by collapsing the page: commit survives, and the
            // thumb is correct as soon as the page is shown again.
            textBox.Focus();
            textBox.Text = "33";
            field.Visibility = Visibility.Collapsed;
            PumpMs(300);
            Assert.Equal(33, field.Value);
            field.Visibility = Visibility.Visible;
            PumpMs(300);
            Assert.Equal(33, slider.Value);
            Assert.Equal("33", textBox.Text);

            window.Close();
        });
    }

    // ---- E8.6 fix6: MotionRange / SPI boxes on the shared NumericValueBox ----

    [Fact]
    public void MotionRangeTextBox_ManualEntry_BindingLiveness_NoExtraPackets()
    {
        RunOnSta(registered: false, h =>
        {
            Connect(h);
            var page = new RacingHub.App.Views.MainPage { DataContext = h.Vm };
            var window = new Window { Content = page, Width = 1200, Height = 800 };
            window.Show();
            PumpMs(400);

            var field = FindByName<RacingHub.App.Views.Controls.SliderField>(page, "MainMotionRangeField");
            Assert.NotNull(field);
            var box = FindByName<TextBox>(field!, "ValueTextBox")!;
            var slider = FindByName<Slider>(field!, "ValueSlider")!;
            Assert.NotNull(box);
            Assert.NotNull(slider);
            Assert.Equal("540", box!.Text);
            Assert.Equal(540, slider.Value);

            long[] MotionPackets() => h.Channel.SentWrites
                .Where(w => w.Field == FieldId.MotionRange).Select(w => w.Value).ToArray();

            // Manual Enter commit reaches the device exactly once.
            box.Focus();
            box.Text = "720";
            box.RaiseEvent(new System.Windows.Input.KeyEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice,
                System.Windows.PresentationSource.FromVisual(box), 0, System.Windows.Input.Key.Enter)
            {
                RoutedEvent = UIElement.KeyDownEvent,
                Source = box,
            });
            Assert.Equal(720, h.Vm.Effects.MotionRange);
            PumpUntil(() => MotionPackets().Contains(720), "MotionRange 720 packet");
            PumpMs(1500);
            Assert.Equal("720", box.Text);
            Assert.Single(MotionPackets(), v => v == 720);

            // Binding liveness (audit experiment): programmatic + real slider
            // changes must keep moving the number after the manual commit.
            EditExpectApplied(h, () => h.Vm.Effects.MotionRange = 540, FieldId.MotionRange, 0, 540,
                () => h.Vm.Effects.MotionRange);
            PumpMs(300);
            Assert.Equal("540", box.Text);

            // Genuine slider interaction (not a VM call) updates the field and
            // reaches the device through the same writer path.
            slider.Value = 360;
            PumpUntil(() => MotionPackets().Contains(360), "MotionRange 360 packet");
            PumpMs(1200);
            Assert.Equal(360, h.Vm.Effects.MotionRange);
            Assert.Equal("360", box.Text);

            // Invalid manual entry: silent rollback, no packet, no journal noise.
            int journalBefore = h.Vm.Diagnostics.VisibleEntries.Count;
            long[] beforeInvalid = MotionPackets();
            box.Focus();
            box.Text = "9999";
            box.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent) { Source = box });
            Assert.Equal(360, h.Vm.Effects.MotionRange);
            Assert.Equal("360", box.Text);
            PumpMs(1800); // beyond the edit debounce: nothing may be sent
            Assert.Equal(beforeInvalid, MotionPackets());
            Assert.Equal(journalBefore, h.Vm.Diagnostics.VisibleEntries.Count);

            // No-op commit (focus in/out without typing): no packet either.
            box.Focus();
            PumpMs(200);
            box.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent) { Source = box });
            PumpMs(1800);
            Assert.Equal(beforeInvalid, MotionPackets());
            Assert.Equal("360", box.Text);

            // Visibility loss mid-edit commits exactly like LostFocus.
            box.Focus();
            box.Text = "900";
            page.Visibility = Visibility.Collapsed;
            PumpMs(300);
            Assert.Equal(900, h.Vm.Effects.MotionRange);
            page.Visibility = Visibility.Visible;
            PumpUntil(() => MotionPackets().Contains(900), "MotionRange 900 packet");
            PumpMs(800);
            Assert.Equal("900", box.Text);

            window.Close();
        });
    }

    [Fact]
    public void SpiNumericBoxes_ManualEntry_BindingLiveness_InvalidRollsBackSilently()
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            var page = new RacingHub.App.Views.PeripheryPage { DataContext = h.Vm };
            h.Vm.Periphery.SelectedTab = "spi";
            var window = new Window { Content = page, Width = 1200, Height = 800 };
            window.Show();
            PumpMs(400);

            var delayBox = FindByName<TextBox>(page, "SpiDelayTextBox")!;
            var clkBox = FindByName<TextBox>(page, "SpiClkTextBox")!;
            Assert.NotNull(delayBox);
            Assert.NotNull(clkBox);
            Assert.Equal("10", delayBox!.Text);
            Assert.Equal("2", clkBox!.Text);

            long[] DelayPackets() => h.Channel.SentWrites
                .Where(w => w.Field == FieldId.SpiLatchDelay).Select(w => w.Value).ToArray();

            // Enter commit applies through the VM pipeline to the device.
            delayBox.Focus();
            delayBox.Text = "7"; // inside the approved 1-10 editing range
            delayBox.RaiseEvent(new System.Windows.Input.KeyEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice,
                System.Windows.PresentationSource.FromVisual(delayBox), 0, System.Windows.Input.Key.Enter)
            {
                RoutedEvent = UIElement.KeyDownEvent,
                Source = delayBox,
            });
            Assert.Equal(7, h.Vm.Periphery.SpiLatchDelayInput);
            PumpUntil(() => DelayPackets().Contains(7), "SpiLatchDelay 7 packet");
            PumpMs(1200);
            Assert.Equal("7", delayBox.Text);
            Assert.Single(DelayPackets(), v => v == 7);

            // LostFocus commit on the second box (5 is the PRO-proven clk value);
            // the first box stays live afterwards.
            clkBox.Focus();
            clkBox.Text = "5";
            clkBox.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent) { Source = clkBox });
            Assert.Equal(5, h.Vm.Periphery.SpiClkPulseLengthInput);
            PumpUntil(() => h.Channel.SentWrites.Any(
                w => w.Field == FieldId.SpiClkPulseLength && w.Value == 5), "SpiClkPulseLength 5 packet");
            PumpMs(1000);
            Assert.Equal("5", clkBox.Text);

            h.Vm.Periphery.SpiLatchDelayInput = 10;
            PumpUntil(() => DelayPackets().Contains(10), "SpiLatchDelay 10 packet");
            PumpMs(1000);
            Assert.Equal("10", delayBox.Text);

            // Invalid entry: silent rollback to the confirmed number, no packet.
            int journalBefore = h.Vm.Diagnostics.VisibleEntries.Count;
            long[] beforeInvalid = DelayPackets();
            delayBox.Focus();
            delayBox.Text = "999";
            delayBox.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent) { Source = delayBox });
            Assert.Equal(10, h.Vm.Periphery.SpiLatchDelayInput);
            Assert.Equal("10", delayBox.Text);
            PumpMs(1800);
            Assert.Equal(beforeInvalid, DelayPackets());
            Assert.Equal(journalBefore, h.Vm.Diagnostics.VisibleEntries.Count);

            window.Close();
        });
    }

    private static List<DependencyObject> FindAllOfType(DependencyObject root, Type type)
    {
        var result = new List<DependencyObject>();
        if (root.GetType() == type)
        {
            result.Add(root);
        }

        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            result.AddRange(FindAllOfType(System.Windows.Media.VisualTreeHelper.GetChild(root, i), type));
        }

        return result;
    }

    private static void RaiseEnterKey(UIElement source)
        => source.RaiseEvent(new System.Windows.Input.KeyEventArgs(
            System.Windows.Input.Keyboard.PrimaryDevice,
            System.Windows.PresentationSource.FromVisual(source), 0, System.Windows.Input.Key.Enter)
        {
            RoutedEvent = UIElement.KeyDownEvent,
            Source = source,
        });

    // ---- E8.6 PRO ranges: MotionRange >1080 behavior, editors, SPI bounds ----

    [Fact]
    public void MotionRange_Pro2700_SliderPinsAt1080_NumberShowsActual_NoPassiveWrites()
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;
            Assert.Equal(2700, vm.Effects.MotionRangeMaximum);

            EditExpectApplied(h, () => vm.Effects.MotionRange = 2700,
                FieldId.MotionRange, 0, 2700, () => vm.Effects.MotionRange);

            var page = new RacingHub.App.Views.MainPage { DataContext = vm };
            var window = new Window { Content = page, Width = 1280, Height = 720 };
            window.Show();
            PumpMs(500);

            var field = (RacingHub.App.Views.Controls.SliderField)page.FindName("MainMotionRangeField")!;
            var slider = FindByName<Slider>(field, "ValueSlider")!;
            var box = FindByName<TextBox>(field, "ValueTextBox")!;
            Assert.Equal(2700, field.Value);
            Assert.Equal(1080, slider.Maximum);
            Assert.Equal(1080, slider.Value); // thumb pinned at far right
            Assert.Equal("2700", box.Text);

            // Passive display/sync must not clamp or write: exactly one packet.
            long[] packets = h.Channel.SentWrites.Where(w => w.Field == FieldId.MotionRange).Select(w => w.Value).ToArray();
            PumpMs(1600);
            Assert.Equal(packets,
                h.Channel.SentWrites.Where(w => w.Field == FieldId.MotionRange).Select(w => w.Value).ToArray());
            Assert.Equal(2700, vm.Effects.MotionRange);

            // Manual entry inside the PRO numeric range commits once; slider stays pinned.
            box.Focus();
            box.Text = "1800";
            RaiseEnterKey(box);
            Assert.Equal(1800, vm.Effects.MotionRange);
            PumpUntil(() => h.Channel.SentWrites.Any(w => w.Field == FieldId.MotionRange && w.Value == 1800),
                "MotionRange 1800 packet");
            PumpMs(1200);
            Assert.Equal(1080, slider.Value);
            Assert.Equal("1800", box.Text);

            // Back inside the slider range, thumb and number sync normally.
            EditExpectApplied(h, () => vm.Effects.MotionRange = 540,
                FieldId.MotionRange, 0, 540, () => vm.Effects.MotionRange);
            PumpMs(300);
            Assert.Equal(540, slider.Value);
            Assert.Equal("540", box.Text);

            window.Close();
        });
    }

    [Fact]
    public void MotionRange_LightManualOver1080_RollsBackSilently()
    {
        RunOnSta(registered: false, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;
            Assert.Equal(1080, vm.Effects.MotionRangeMaximum);

            var page = new RacingHub.App.Views.MainPage { DataContext = vm };
            var window = new Window { Content = page, Width = 1280, Height = 720 };
            window.Show();
            PumpMs(500);

            var field = (RacingHub.App.Views.Controls.SliderField)page.FindName("MainMotionRangeField")!;
            var box = FindByName<TextBox>(field, "ValueTextBox")!;
            Assert.Equal(1080, ((RacingHub.App.Views.Controls.NumericValueBox)box).Maximum);

            box.Focus();
            box.Text = "1200";
            RaiseEnterKey(box);
            Assert.Equal(540, vm.Effects.MotionRange);
            Assert.Equal("540", box.Text);
            PumpMs(1600);
            Assert.DoesNotContain(h.Channel.SentWrites, w => w.Field == FieldId.MotionRange && w.Value == 1200);

            window.Close();
        });
    }

    [Fact]
    public void PolePairsAndCpr_EditorsCommitInBothLicenses_OutOfRangeRollsBack()
    {
        foreach (bool registered in new[] { true, false })
        {
            RunOnSta(registered, h =>
            {
                Connect(h);
                MainViewModel vm = h.Vm;
                // PolePairs/CPR are engineering-confirmation fields: grant via
                // the test hook instead of a modal dialog nobody can click.
                vm.ConfirmationDialogOverride = (_, _, _, _) => true;
                Assert.True(vm.Engineering.PolePairsEditable);
                Assert.True(vm.Engineering.EncoderCprEditable);

                var page = new RacingHub.App.Views.EngineeringPage { DataContext = vm };
                var window = new Window { Content = page, Width = 1200, Height = 800 };
                window.Show();
                PumpMs(500);

                var poleBox = FindByName<RacingHub.App.Views.Controls.NumericValueBox>(page, "PolePairsBox")!;
                var cprBox = FindByName<RacingHub.App.Views.Controls.NumericValueBox>(page, "EncoderCprBox")!;
                Assert.NotNull(poleBox);
                Assert.NotNull(cprBox);
                Assert.Equal(1, poleBox!.Minimum);
                Assert.Equal(99, poleBox.Maximum);
                Assert.Equal(1, cprBox!.Minimum);
                Assert.Equal(65535, cprBox.Maximum);

                poleBox.Focus();
                poleBox.Text = "16";
                RaiseEnterKey(poleBox);
                Assert.Equal(16, vm.Engineering.PolePairs);
                PumpUntil(() => h.Channel.SentWrites.Any(w => w.Field == FieldId.PolePairs && w.Value == 16),
                    "PolePairs 16 packet");
                PumpMs(800);

                cprBox.Focus();
                cprBox.Text = "4095";
                RaiseEnterKey(cprBox);
                Assert.Equal(4095, vm.Engineering.EncoderCpr);
                PumpUntil(() => h.Channel.SentWrites.Any(w => w.Field == FieldId.EncoderCPR && w.Value == 4095),
                    "EncoderCPR 4095 packet");
                PumpMs(800);

                // Below minimum: silent rollback to the actual value, no packet.
                poleBox.Focus();
                poleBox.Text = "0";
                RaiseEnterKey(poleBox);
                Assert.Equal(16, vm.Engineering.PolePairs);
                Assert.Equal("16", poleBox.Text);
                PumpMs(1500);
                Assert.DoesNotContain(h.Channel.SentWrites, w => w.Field == FieldId.PolePairs && w.Value == 0);

                window.Close();
            });
        }
    }

    /// <summary>E8.6 PRO ranges: one shared engineering confirmation for
    /// EncoderCPR/PolePairs/BrakingLimit per connection — first change shows
    /// it, grant covers all three, cancel sends nothing and restores the
    /// displayed value, disconnect resets it.</summary>
    [Fact]
    public void EngineeringConfirmation_SharedOncePerConnection_CancelRestores_DisconnectResets()
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;
            var shown = new List<(string Title, string Apply)>();
            bool grantNext = false;
            vm.ConfirmationDialogOverride = (title, _, apply, _) =>
            {
                lock (shown)
                {
                    shown.Add((title, apply));
                }

                return grantNext;
            };

            // Directions edit with NO confirmation dialog at all (owner
            // decision 2026-12-12 supersedes their former D06 dialogs).
            EditExpectApplied(h, () => vm.Engineering.InvertJoystickOn = false,
                FieldId.EncoderDirection, 0, -1, () => vm.Engineering.InvertJoystickOn ? 1 : -1);
            Assert.Empty(shown);

            // Cancel: no packet, displayed value restored, flag stays unset.
            vm.Engineering.PolePairs = 20;
            PumpUntil(() => vm.Diagnostics.VisibleEntries.Any(
                e => e.MessageKey == "Diag_MsgWriteRejected"), "confirmation-denied journal");
            PumpMs(1200);
            Assert.Equal(15, vm.Engineering.PolePairs);
            // Fix2: a cancelled confirmation is not an application error (the
            // earlier applied direction edit keeps the session dirty, shown as
            // the unsaved-changes indication instead of an empty footer).
            Assert.Equal("Unsaved changes", vm.SaveStatusText);
            Assert.DoesNotContain(h.Channel.SentWrites, w => w.Field == FieldId.PolePairs);
            Assert.Single(shown);
            Assert.Equal("Attention! Engineering settings change", shown[0].Title); // E5 title
            Assert.Equal("Continue", shown[0].Apply);

            // Grant on CPR: packet flows; Brake + PolePairs then edit silently.
            grantNext = true;
            EditExpectApplied(h, () => vm.Engineering.EncoderCpr = 4095,
                FieldId.EncoderCPR, 0, 4095, () => vm.Engineering.EncoderCpr ?? 0);
            Assert.Equal(2, shown.Count);
            EditExpectApplied(h, () => vm.Engineering.BrakingLimit = 40,
                FieldId.BrakingLimit, 0, 40, () => vm.Engineering.BrakingLimit);
            EditExpectApplied(h, () => vm.Engineering.PolePairs = 16,
                FieldId.PolePairs, 0, 16, () => vm.Engineering.PolePairs ?? 0);
            Assert.Equal(2, shown.Count); // no repeat dialogs this connection

            // Disconnect resets the confirmation for the next connection.
            h.Session.DisconnectManually();
            PumpUntil(() => !vm.IsDeviceConnected, "manual disconnect");
            PumpMs(400);
            h.Channel.ReconnectAsNewGeneration();
            h.Session.RestartAutoReconnect();
            Assert.True(Task.Run(() => h.Session.Connect()).Result);
            PumpUntil(() => vm.IsDeviceConnected, "reconnect");
            PumpMs(400);

            grantNext = false;
            vm.Engineering.PolePairs = 18;
            PumpUntil(() => vm.Diagnostics.VisibleEntries.Count(e => e.MessageKey == "Diag_MsgWriteRejected") >= 2,
                "second confirmation-denied journal");
            PumpMs(1200);
            Assert.Equal(16, vm.Engineering.PolePairs);
            Assert.Equal(3, shown.Count);
        });
    }

    // ---- E5: shared engineering confirmation for all five fields ----

    private static void SetEngineeringField(MainViewModel vm, FieldId field, long value)
    {
        switch (field)
        {
            case FieldId.BrakingLimit: vm.Engineering.BrakingLimit = value; break;
            case FieldId.PolePairs: vm.Engineering.PolePairs = value; break;
            case FieldId.EncoderCPR: vm.Engineering.EncoderCpr = value; break;
            case FieldId.PGain: vm.Engineering.PGain = value; break;
            case FieldId.IGain: vm.Engineering.IGain = value; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }

    private static double ReadEngineeringField(MainViewModel vm, FieldId field) => field switch
    {
        FieldId.BrakingLimit => vm.Engineering.BrakingLimit,
        FieldId.PolePairs => vm.Engineering.PolePairs ?? 0,
        FieldId.EncoderCPR => vm.Engineering.EncoderCpr ?? 0,
        FieldId.PGain => vm.Engineering.PGain,
        FieldId.IGain => vm.Engineering.IGain,
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    private static void AssertSharedEngineeringDialog(
        MainViewModel vm, List<(string Title, string Message, string Apply, string Cancel)> shown)
    {
        Assert.Single(shown);
        Assert.Equal(vm.Loc["Confirm_EngTitle"], shown[0].Title);
        Assert.Contains(vm.Loc["Confirm_EngMessage"], shown[0].Message);
        Assert.Contains(vm.Loc["Confirm_EngMessage2"], shown[0].Message);
        Assert.Equal(vm.Loc["Common_Continue"], shown[0].Apply);
        Assert.Equal(vm.Loc["Common_Cancel"], shown[0].Cancel);
    }

    /// <summary>E5: each of the five fields as the FIRST change of a connection
    /// shows the one shared dialog exactly once; grant writes exactly one
    /// packet and the value sticks everywhere.</summary>
    [Theory]
    [InlineData(FieldId.BrakingLimit, 30, 40)]
    [InlineData(FieldId.PolePairs, 15, 16)]
    [InlineData(FieldId.EncoderCPR, 4096, 4095)]
    [InlineData(FieldId.PGain, 10, 20)]
    [InlineData(FieldId.IGain, 100, 110)]
    public void EngineeringConfirmation_EachFieldAsFirst_Grant_ShowsSharedDialogOnce(FieldId field, long seed, long target)
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;
            Assert.Equal(seed, (long)ReadEngineeringField(vm, field));
            var shown = new List<(string Title, string Message, string Apply, string Cancel)>();
            vm.ConfirmationDialogOverride = (title, message, apply, cancel) =>
            {
                lock (shown)
                {
                    shown.Add((title, message, apply, cancel));
                }

                return true;
            };

            int before = h.Channel.SentWrites.Count;
            SetEngineeringField(vm, field, target);
            PumpUntil(() => h.Channel.SentWrites.Skip(before).Any(w => w.Field == field && w.Value == target),
                "packet flows after grant");
            PumpMs(1200);

            AssertSharedEngineeringDialog(vm, shown);
            Assert.Equal("Attention! Engineering settings change", shown[0].Title);
            Assert.Contains("unstable motor operation", shown[0].Message);
            Assert.Equal(before + 1, h.Channel.SentWrites.Count); // exactly one packet
            Assert.Equal(target, (long)ReadEngineeringField(vm, field));
            Assert.Equal(target, h.Session.Snapshot!.GetValue(field, 0));
            Assert.Equal(target, h.Channel.Visible[(field, 0)]);
        });
    }

    /// <summary>E5: each field as first with DENY — dialog shown once, zero
    /// packets, value restored, footer not error; retry with grant applies.</summary>
    [Theory]
    [InlineData(FieldId.BrakingLimit, 30, 40)]
    [InlineData(FieldId.PolePairs, 15, 16)]
    [InlineData(FieldId.EncoderCPR, 4096, 4095)]
    [InlineData(FieldId.PGain, 10, 20)]
    [InlineData(FieldId.IGain, 100, 110)]
    public void EngineeringConfirmation_EachFieldAsFirst_DenyRestoresNoPacketThenRetryGrants(FieldId field, long seed, long target)
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;
            var shown = new List<(string Title, string Message, string Apply, string Cancel)>();
            bool grantNext = false;
            vm.ConfirmationDialogOverride = (title, message, apply, cancel) =>
            {
                lock (shown)
                {
                    shown.Add((title, message, apply, cancel));
                }

                return grantNext;
            };

            int before = h.Channel.SentWrites.Count;
            int rejectedBefore = vm.Diagnostics.VisibleEntries.Count(e => e.MessageKey == "Diag_MsgWriteRejected");
            SetEngineeringField(vm, field, target);
            PumpUntil(() => vm.Diagnostics.VisibleEntries.Count(e => e.MessageKey == "Diag_MsgWriteRejected") > rejectedBefore,
                "confirmation-denied journal");
            PumpMs(1200);

            AssertSharedEngineeringDialog(vm, shown);
            Assert.Equal(before, h.Channel.SentWrites.Count); // nothing sent
            Assert.Equal(seed, (long)ReadEngineeringField(vm, field)); // restored
            Assert.Equal(seed, h.Channel.Visible[(field, 0)]);
            Assert.NotEqual("error", vm.SaveStatusKind);

            // Denial does not latch: retrying the same field with grant applies.
            grantNext = true;
            SetEngineeringField(vm, field, target);
            PumpUntil(() => h.Channel.SentWrites.Skip(before).Any(w => w.Field == field && w.Value == target),
                "packet flows on granted retry");
            PumpMs(1200);
            Assert.Equal(2, shown.Count);
            Assert.Equal(before + 1, h.Channel.SentWrites.Count);
            Assert.Equal(target, (long)ReadEngineeringField(vm, field));
        });
    }

    /// <summary>E5: one grant (via PGain) covers the remaining four fields in
    /// the same connection with no further dialogs.</summary>
    [Fact]
    public void EngineeringConfirmation_OneGrantCoversAllFive_SameConnection()
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;
            int dialogs = 0;
            vm.ConfirmationDialogOverride = (_, _, _, _) =>
            {
                Interlocked.Increment(ref dialogs);
                return true;
            };

            EditExpectApplied(h, () => vm.Engineering.PGain = 20, FieldId.PGain, 0, 20, () => vm.Engineering.PGain);
            Assert.Equal(1, dialogs);
            EditExpectApplied(h, () => vm.Engineering.IGain = 110, FieldId.IGain, 0, 110, () => vm.Engineering.IGain);
            EditExpectApplied(h, () => vm.Engineering.BrakingLimit = 40, FieldId.BrakingLimit, 0, 40, () => vm.Engineering.BrakingLimit);
            EditExpectApplied(h, () => vm.Engineering.PolePairs = 16, FieldId.PolePairs, 0, 16, () => vm.Engineering.PolePairs ?? 0);
            EditExpectApplied(h, () => vm.Engineering.EncoderCpr = 4095, FieldId.EncoderCPR, 0, 4095, () => vm.Engineering.EncoderCpr ?? 0);
            Assert.Equal(1, dialogs); // still exactly one for the whole connection
        });
    }

    /// <summary>E5: reconnect resets the shared confirmation — verified for
    /// BOTH manual and device-initiated disconnects, with a different field
    /// (IGain / BrakingLimit) first in the new connection.</summary>
    [Fact]
    public void EngineeringConfirmation_ReconnectResets_ManualAndDeviceDisconnect()
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;
            int dialogs = 0;
            bool grantNext = true;
            vm.ConfirmationDialogOverride = (_, _, _, _) =>
            {
                Interlocked.Increment(ref dialogs);
                return grantNext;
            };

            EditExpectApplied(h, () => vm.Engineering.PGain = 20, FieldId.PGain, 0, 20, () => vm.Engineering.PGain);
            Assert.Equal(1, dialogs);

            // Manual disconnect + reconnect: IGain is first in the new connection.
            h.Session.DisconnectManually();
            PumpUntil(() => !vm.IsDeviceConnected, "manual disconnect");
            PumpMs(400);
            h.Channel.ReconnectAsNewGeneration();
            h.Session.RestartAutoReconnect();
            Assert.True(Task.Run(() => h.Session.Connect()).Result);
            PumpUntil(() => vm.IsDeviceConnected, "reconnect (manual)");
            PumpMs(400);

            grantNext = false;
            int rejectedBefore = vm.Diagnostics.VisibleEntries.Count(e => e.MessageKey == "Diag_MsgWriteRejected");
            int writesBefore = h.Channel.SentWrites.Count;
            vm.Engineering.IGain = 110;
            PumpUntil(() => vm.Diagnostics.VisibleEntries.Count(e => e.MessageKey == "Diag_MsgWriteRejected") > rejectedBefore,
                "deny journal after manual reconnect");
            PumpMs(1200);
            Assert.Equal(2, dialogs); // dialog returned after reconnect
            Assert.Equal(100, vm.Engineering.IGain); // restored
            Assert.Equal(writesBefore, h.Channel.SentWrites.Count);

            grantNext = true;
            EditExpectApplied(h, () => vm.Engineering.IGain = 110, FieldId.IGain, 0, 110, () => vm.Engineering.IGain);
            Assert.Equal(3, dialogs);

            // Device-initiated disconnect + reconnect: BrakingLimit first now.
            h.Channel.RaiseDisconnected();
            PumpUntil(() => !vm.IsDeviceConnected, "device disconnect");
            PumpMs(400);
            h.Channel.ReconnectAsNewGeneration();
            Assert.True(Task.Run(() => h.Session.Connect()).Result);
            PumpUntil(() => vm.IsDeviceConnected, "reconnect (device)");
            PumpMs(400);

            grantNext = false;
            rejectedBefore = vm.Diagnostics.VisibleEntries.Count(e => e.MessageKey == "Diag_MsgWriteRejected");
            writesBefore = h.Channel.SentWrites.Count;
            vm.Engineering.BrakingLimit = 40;
            PumpUntil(() => vm.Diagnostics.VisibleEntries.Count(e => e.MessageKey == "Diag_MsgWriteRejected") > rejectedBefore,
                "deny journal after device reconnect");
            PumpMs(1200);
            Assert.Equal(4, dialogs);
            Assert.Equal(30, vm.Engineering.BrakingLimit);
            Assert.Equal(writesBefore, h.Channel.SentWrites.Count);
        });
    }

    /// <summary>E5: direct Confirm text/latch contract in EN and RU — shared
    /// title/message/buttons, second field latched silently, unknown field
    /// fail-closed without a dialog.</summary>
    [Fact]
    public void EngineeringConfirmation_Text_RuAndEn_DirectConfirmLatches()
    {
        static ConfirmationRequest Req(FieldId field, long from, long to, Guid generation)
            => new(field, 0, from, to, new FirmwareVersion(1, 26, 1, 1), true, generation);

        RunOnSta(registered: true, h =>
        {
            Connect(h);
            Guid generation = h.Session.CurrentGeneration;
            var shown = new List<(string Title, string Message, string Apply, string Cancel)>();
            h.Vm.ConfirmationDialogOverride = (title, message, apply, cancel) =>
            {
                shown.Add((title, message, apply, cancel));
                return true;
            };

            Assert.Equal(ConfirmationDecision.Granted, h.Vm.Confirm(Req(FieldId.PGain, 10, 20, generation)));
            Assert.Single(shown);
            Assert.Equal("Attention! Engineering settings change", shown[0].Title);
            Assert.Equal(
                "Incorrect engineering parameter values may cause unstable motor operation, oscillation, sudden wheel jerks and equipment damage.\n\n" +
                "Continue only if you understand the purpose of the parameters being changed.",
                shown[0].Message);
            Assert.Equal("Continue", shown[0].Apply);
            Assert.Equal("Cancel", shown[0].Cancel);

            // Latched for the connection: another of the five needs no dialog.
            Assert.Equal(ConfirmationDecision.Granted, h.Vm.Confirm(Req(FieldId.IGain, 100, 110, generation)));
            Assert.Single(shown);

            // Unknown/non-set field: fail-closed, no dialog.
            Assert.Equal(ConfirmationDecision.Denied, h.Vm.Confirm(Req(FieldId.StaticDampeningStrength, 2, 3, generation)));
            Assert.Single(shown);
        });

        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            Assert.True(Task.Run(() => session.Connect()).Result);
            var vm = TestVms.Create(new LocalizationService("ru"), "main", _ => { }, _ => { }, session);
            Guid generation = session.CurrentGeneration;
            var shown = new List<(string Title, string Message, string Apply, string Cancel)>();
            vm.ConfirmationDialogOverride = (title, message, apply, cancel) =>
            {
                shown.Add((title, message, apply, cancel));
                return true;
            };

            Assert.Equal(ConfirmationDecision.Granted, vm.Confirm(Req(FieldId.IGain, 100, 110, generation)));
            Assert.Single(shown);
            Assert.Equal("Внимание! Изменение инженерных настроек", shown[0].Title);
            Assert.Equal(
                "Неправильные значения инженерных параметров могут привести к нестабильной работе двигателя, колебаниям, резким рывкам руля и повреждению оборудования.\n\n" +
                "Продолжайте только в том случае, если понимаете назначение изменяемых параметров.",
                shown[0].Message);
            Assert.Equal("Продолжить", shown[0].Apply);
            Assert.Equal("Отмена", shown[0].Cancel);
        });
    }

    [Fact]
    public void DynamicDampening_ProUnlocked_LightLocked()
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            Assert.True(h.Vm.Effects.DynamicDampeningEditable);
            Assert.False(h.Vm.Effects.DynamicDampeningProLocked);
            EditExpectApplied(h, () => h.Vm.Effects.DynamicDampening = 30,
                FieldId.DynamicDampeningStrength, 0, 30, () => h.Vm.Effects.DynamicDampening);
        });

        RunOnSta(registered: false, h =>
        {
            Connect(h);
            Assert.False(h.Vm.Effects.DynamicDampeningEditable);
            Assert.True(h.Vm.Effects.DynamicDampeningProLocked);
        });
    }

    /// <summary>Fix2: cancelling the shared engineering confirmation does not
    /// overwrite an existing footer error (and still sends nothing).</summary>
    [Fact]
    public void EngineeringConfirmation_CancelPreservesExistingError()
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;
            int shown = 0;
            vm.ConfirmationDialogOverride = (_, _, _, _) =>
            {
                Interlocked.Increment(ref shown);
                return false;
            };

            // Below-minimum direct set: denied by Core validation, error shown,
            // and the confirmation hook is never reached.
            vm.Engineering.PolePairs = 0;
            PumpUntil(() => vm.SaveStatusKind == "error", "error status from denied write");
            PumpUntil(() => vm.Diagnostics.VisibleEntries.Any(e => e.MessageKey == "Diag_MsgWriteRejected"),
                "rejected journal entry");
            PumpMs(400);
            Assert.Equal(0, shown);
            Assert.Equal(15, vm.Engineering.PolePairs);

            // Cancelled confirmation must not replace the existing error.
            vm.Engineering.PolePairs = 20;
            PumpUntil(() => vm.Diagnostics.VisibleEntries.Count(e => e.MessageKey == "Diag_MsgWriteRejected") >= 2,
                "second rejected journal entry (confirmation cancel)");
            PumpMs(1200);
            Assert.Equal(1, shown);
            Assert.Equal("error", vm.SaveStatusKind);
            Assert.Equal(15, vm.Engineering.PolePairs);
            Assert.DoesNotContain(h.Channel.SentWrites, w => w.Field == FieldId.PolePairs && w.Value == 20);
        });
    }

    [Fact]
    public void SpiDelayBounds_ApprovedRange_SpeedBufferProEdit()
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;

            // SpeedBufferSize unlocked in PRO by the 2-32 range admission.
            EditExpectApplied(h, () => vm.Engineering.SpeedBufferSize = 32,
                FieldId.SpeedBufferSize, 0, 32, () => vm.Engineering.SpeedBufferSize);

            var page = new RacingHub.App.Views.PeripheryPage { DataContext = vm };
            vm.Periphery.SelectedTab = "spi";
            var window = new Window { Content = page, Width = 1200, Height = 800 };
            window.Show();
            PumpMs(500);

            var delayBox = FindByName<RacingHub.App.Views.Controls.NumericValueBox>(page, "SpiDelayTextBox")!;
            Assert.NotNull(delayBox);
            Assert.Equal(1, delayBox!.Minimum);
            Assert.Equal(10, delayBox.Maximum);

            // 11 is outside the approved 1-10 editing range: silent rollback.
            delayBox.Focus();
            delayBox.Text = "11";
            RaiseEnterKey(delayBox);
            Assert.Equal(10, vm.Periphery.SpiLatchDelayInput);
            Assert.Equal("10", delayBox.Text);
            PumpMs(1500);
            Assert.DoesNotContain(h.Channel.SentWrites,
                w => w.Field == FieldId.SpiLatchDelay && w.Value == 11);

            // Inside the range commits through the VM pipeline.
            delayBox.Focus();
            delayBox.Text = "5";
            RaiseEnterKey(delayBox);
            Assert.Equal(5, vm.Periphery.SpiLatchDelayInput);
            PumpUntil(() => h.Channel.SentWrites.Any(
                w => w.Field == FieldId.SpiLatchDelay && w.Value == 5), "SpiLatchDelay 5 packet");

            window.Close();
        });
    }

    // ---- E8.6 fix6-fix2: deferred warning persistence + expected disconnects ----

    [Fact]
    public void DeferredWarning_PersistsAcrossTabsAndOrdinaryWrites_ClearsOnCancel()
    {
        RunOnSta(registered: false, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;

            vm.Periphery.ResetCenterZ0On = true;
            PumpUntil(() => h.Session.HasPendingDeferred, "Z0 staged");
            PumpMs(600);
            Assert.Equal("Will apply after Save & reboot", vm.SaveStatusText);

            // Tab switches must not lose the warning.
            vm.NavigateCommand.Execute("base-settings");
            vm.SelectBaseTabCommand.Execute("effects");
            PumpMs(300);
            Assert.Equal("Will apply after Save & reboot", vm.SaveStatusText);
            vm.SelectBaseTabCommand.Execute("engineering");
            PumpMs(300);
            Assert.Equal("Will apply after Save & reboot", vm.SaveStatusText);
            vm.NavigateCommand.Execute("main");
            PumpMs(300);
            Assert.Equal("Will apply after Save & reboot", vm.SaveStatusText);

            // A successful ordinary write must not erase it either (fix6-fix2:
            // the edit-timer success path used to clear the footer status).
            EditExpectApplied(h, () => vm.Effects.TotalEffect = 42,
                FieldId.TotalEffectStrength, 0, 42, () => vm.Effects.TotalEffect);
            PumpMs(600);
            Assert.Equal("Will apply after Save & reboot", vm.SaveStatusText);

            // Error transients keep priority over the warning.
            int before = h.Channel.SentWrites.Count;
            vm.Engineering.CalibrationSpeed = 50;
            PumpUntil(() => h.Channel.SentWrites.Skip(before).Any(
                w => w.Field == FieldId.CalibrationSpeed && w.Value == 50), "CalibrationSpeed packet");
            PumpMs(1200);
            Assert.Equal("The controller did not apply the value", vm.SaveStatusText);

            // A later successful ordinary write clears the error and the
            // derived deferred warning returns.
            EditExpectApplied(h, () => vm.Effects.TotalEffect = 43,
                FieldId.TotalEffectStrength, 0, 43, () => vm.Effects.TotalEffect);
            PumpMs(600);
            Assert.Equal("Will apply after Save & reboot", vm.SaveStatusText);

            // Cancelling the last deferred change removes the deferred warning;
            // the still-dirty ordinary edits now show as unsaved changes.
            vm.Periphery.ResetCenterZ0On = false;
            PumpUntil(() => !h.Session.HasPendingDeferred, "Z0 cancel completed");
            PumpMs(800);
            Assert.Equal("Unsaved changes", vm.SaveStatusText);
            Assert.Equal("warn", vm.SaveStatusKind);
            Assert.True(vm.SaveEnabled);
        });
    }

    [Fact]
    public void ExpectedDisconnects_JournalInfoNoCounter_TimeoutCountsWithError()
    {
        RunOnSta(registered: false, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;
            h.Session.ExpectedReturnTimeout = TimeSpan.FromSeconds(5);

            bool HasEntry(string key, DiagLevel? level = null)
                => vm.Diagnostics.VisibleEntries.Any(e => e.MessageKey == key && (level is null || e.Level == level));

            // Reboot (session-level; the VM button path is the same Sent result):
            // expected disconnect journals INFO, counter stays zero, no WARN.
            Assert.Equal(GenericCommandOutcome.Sent, Task.Run(() => h.Session.TryReboot()).Result.Outcome);
            PumpUntil(() => !vm.IsDeviceConnected, "disconnect after reboot");
            PumpMs(800);
            Assert.Equal(0, h.Session.Counters.Disconnects);
            Assert.True(HasEntry("Diag_MsgExpectedDisconnect", DiagLevel.Info),
                $"journal=[{JournalDump(vm)}]");
            Assert.False(HasEntry("Diag_MsgDisconnected"), $"journal=[{JournalDump(vm)}]");

            // Return in time: reconnecting clears the watch (no timeout count).
            h.Channel.ReconnectAsNewGeneration();
            h.Session.RestartAutoReconnect();
            Assert.True(Task.Run(() => h.Session.Connect()).Result);
            PumpUntil(() => vm.IsDeviceConnected, "reconnect after reboot");
            PumpMs(300);
            Thread.Sleep(150);
            h.Session.EvaluateExpectedReconnectDeadline();
            Assert.Equal(0, h.Session.Counters.Disconnects);

            // DFU: expected, never times out (no automatic return expected).
            Assert.Equal(GenericCommandOutcome.Sent, Task.Run(() => h.Session.TrySwitchToDfu()).Result.Outcome);
            PumpUntil(() => !vm.IsDeviceConnected, "disconnect after DFU");
            PumpMs(800);
            Assert.Equal(0, h.Session.Counters.Disconnects);
            Assert.True(HasEntry("Diag_MsgExpectedDisconnect", DiagLevel.Info));
            Thread.Sleep(150);
            h.Session.EvaluateExpectedReconnectDeadline();
            Assert.Equal(0, h.Session.Counters.Disconnects);

            // Reboot with no return within the term: counter + ERROR journal.
            h.Channel.ReconnectAsNewGeneration();
            h.Session.RestartAutoReconnect();
            Assert.True(Task.Run(() => h.Session.Connect()).Result);
            PumpUntil(() => vm.IsDeviceConnected, "reconnect after DFU");
            h.Session.ExpectedReturnTimeout = TimeSpan.FromMilliseconds(120);
            Assert.Equal(GenericCommandOutcome.Sent, Task.Run(() => h.Session.TryReboot()).Result.Outcome);
            PumpUntil(() => !vm.IsDeviceConnected, "disconnect before timeout");
            PumpMs(300);
            Thread.Sleep(200);
            h.Session.EvaluateExpectedReconnectDeadline();
            PumpMs(600);
            Assert.Equal(1, h.Session.Counters.Disconnects);
            Assert.True(HasEntry("Diag_MsgExpectedReconnectTimeout", DiagLevel.Error),
                $"journal=[{JournalDump(vm)}]");
            Assert.Equal("1", vm.Diagnostics.DisconnectsText);
        });
    }

    /// <summary>Fix6-fix3: the VM Reboot button path cannot be driven in the
    /// test host (confirm dialog is modal), so the session-level Sent result
    /// is driven directly — exactly what the button does after confirmation.
    /// Dialog-cancel keeps changes (code returns before any command); the
    /// not-sent session path is covered in Core tests.</summary>
    [Fact]
    public void OrdinaryReboot_ResetsUnsavedAndDeferred_NoSavingStatusAfterReconnect()
    {
        RunOnSta(registered: false, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;

            // Ordinary unsaved edit + staged deferred Z0: warning shown, Save active.
            EditExpectApplied(h, () => vm.Effects.TotalEffect = 42,
                FieldId.TotalEffectStrength, 0, 42, () => vm.Effects.TotalEffect);
            vm.Periphery.ResetCenterZ0On = true;
            PumpUntil(() => h.Session.HasPendingDeferred, "Z0 staged");
            PumpMs(600);
            Assert.Equal("Will apply after Save & reboot", vm.SaveStatusText);
            Assert.True(vm.SaveEnabled);

            long[] totalBefore = h.Channel.SentWrites.Where(w => w.Field == FieldId.TotalEffectStrength).Select(w => w.Value).ToArray();
            long[] z0Before = h.Channel.SentWrites.Where(w => w.Field == FieldId.ResetCenterOnZ0).Select(w => w.Value).ToArray();

            // Owner-confirmed ordinary reboot (session-level Sent result).
            Assert.Equal(GenericCommandOutcome.Sent, Task.Run(() => h.Session.TryReboot()).Result.Outcome);
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after reboot");
            PumpMs(600);
            Assert.NotEqual("Saving…", vm.SaveStatusText);
            Assert.False(h.Session.HasPendingDeferred);

            // Device rebooted without Save: RAM reloads flash; reconnect reads
            // the actual values and restages nothing.
            h.Channel.PowerCycle();
            h.Channel.ReconnectAsNewGeneration();
            h.Session.RestartAutoReconnect();
            Assert.True(Task.Run(() => h.Session.Connect()).Result);
            PumpUntil(() => vm.IsDeviceConnected, "reconnect after reboot");
            PumpMs(1200);

            Assert.Equal(100, vm.Effects.TotalEffect);
            Assert.False(vm.Periphery.ResetCenterZ0On);
            Assert.Equal(string.Empty, vm.SaveStatusText);
            Assert.True(vm.SaveEnabled); // clean but connected+supported: Save always available
            Assert.Equal(totalBefore,
                h.Channel.SentWrites.Where(w => w.Field == FieldId.TotalEffectStrength).Select(w => w.Value).ToArray());
            Assert.Equal(z0Before,
                h.Channel.SentWrites.Where(w => w.Field == FieldId.ResetCenterOnZ0).Select(w => w.Value).ToArray());

            // A second ordinary reboot stays clean (no stuck Saving status).
            Assert.Equal(GenericCommandOutcome.Sent, Task.Run(() => h.Session.TryReboot()).Result.Outcome);
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after second reboot");
            PumpMs(500);
            Assert.NotEqual("Saving…", vm.SaveStatusText);
            h.Channel.ReconnectAsNewGeneration();
            h.Session.RestartAutoReconnect();
            Assert.True(Task.Run(() => h.Session.Connect()).Result);
            PumpUntil(() => vm.IsDeviceConnected, "reconnect after second reboot");
            PumpMs(1000);
            Assert.Equal(string.Empty, vm.SaveStatusText);
            Assert.True(vm.SaveEnabled); // clean but connected+supported: Save always available
            Assert.Equal(100, vm.Effects.TotalEffect);
        });
    }

    /// <summary>Fix6-fix4 race reproduction at VM level: the fake drops the
    /// link synchronously inside the reboot send (reader-thread disconnect
    /// beating post-send handling, as on hardware). The pre-registered
    /// discard intent must still clear deferred state, and reconnect must
    /// not restage it.</summary>
    [Fact]
    public void OrdinaryReboot_DisconnectDuringSend_RaceStillResetsAndShowsActuals()
    {
        RunOnSta(registered: false, h =>
        {
            Connect(h);
            MainViewModel vm = h.Vm;

            EditExpectApplied(h, () => vm.Effects.TotalEffect = 42,
                FieldId.TotalEffectStrength, 0, 42, () => vm.Effects.TotalEffect);
            vm.Periphery.ResetCenterZ0On = true;
            PumpUntil(() => h.Session.HasPendingDeferred, "Z0 staged");
            PumpMs(600);
            Assert.Equal("Will apply after Save & reboot", vm.SaveStatusText);

            h.Channel.DisconnectAfterGenericSend = true;
            Assert.Equal(GenericCommandOutcome.Sent, Task.Run(() => h.Session.TryReboot()).Result.Outcome);
            PumpUntil(() => !vm.IsDeviceConnected, "disconnected after raced reboot");
            PumpMs(800);
            Assert.NotEqual("Saving…", vm.SaveStatusText);
            Assert.Equal(0, h.Session.Counters.Disconnects);
            Assert.False(h.Session.HasPendingDeferred);
            Assert.Contains(vm.Diagnostics.VisibleEntries,
                e => e.MessageKey == "Diag_MsgExpectedDisconnect" && e.Level == DiagLevel.Info);

            long[] z0Before = h.Channel.SentWrites.Where(w => w.Field == FieldId.ResetCenterOnZ0).Select(w => w.Value).ToArray();
            long[] totalBefore = h.Channel.SentWrites.Where(w => w.Field == FieldId.TotalEffectStrength).Select(w => w.Value).ToArray();

            h.Channel.PowerCycle();
            h.Channel.ReconnectAsNewGeneration();
            h.Session.RestartAutoReconnect();
            Assert.True(Task.Run(() => h.Session.Connect()).Result);
            PumpUntil(() => vm.IsDeviceConnected, "reconnect after raced reboot");
            PumpMs(1200);

            Assert.Equal(100, vm.Effects.TotalEffect);
            Assert.False(vm.Periphery.ResetCenterZ0On);
            Assert.Equal(string.Empty, vm.SaveStatusText);
            Assert.True(vm.SaveEnabled); // clean but connected+supported: Save always available
            Assert.Equal(z0Before,
                h.Channel.SentWrites.Where(w => w.Field == FieldId.ResetCenterOnZ0).Select(w => w.Value).ToArray());
            Assert.Equal(totalBefore,
                h.Channel.SentWrites.Where(w => w.Field == FieldId.TotalEffectStrength).Select(w => w.Value).ToArray());
        });
    }
}

/// <summary>
/// One persistent STA thread for all WPF window tests in this assembly:
/// WPF allows a single Application per AppDomain, and a second STA thread
/// cannot create a usable one — so every window test marshals onto this
/// thread's dispatcher instead of spawning its own.
/// </summary>
internal static class StaTestHost
{
    private static readonly System.Collections.Concurrent.BlockingCollection<Action> Queue = new();
    private static readonly Thread StaThread = CreateThread();

    private static Thread CreateThread()
    {
        var thread = new Thread(Loop) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread;
    }

    private static void Loop()
    {
        EnsureApplication();
        foreach (Action job in Queue.GetConsumingEnumerable())
        {
            try { job(); } catch { /* jobs capture their own failures */ }
            finally
            {
                // Release only input tracked as pressed by this test helper and
                // clear WPF capture/focus while the test window may still exist;
                // never emit unconditional global cleanup events.
                try { UiTestSupport.CleanupAfterTest(); } catch { }
                // Never leak test windows when an assertion fails before the
                // test's own Close() (E18.4: observed leftover Settings windows).
                try
                {
                    if (Application.Current is not null)
                    {
                        foreach (Window window in Application.Current.Windows.Cast<Window>().ToArray())
                        {
                            try
                            {
                                window.Topmost = false;
                                window.Close();
                            }
                            catch { }
                        }
                    }
                }
                catch { }
                finally
                {
                    TestVms.CleanupTimersForCurrentThread();
                }
            }
        }
    }

    public static Application EnsureApplication()
    {
        if (Application.Current is not null)
        {
            return Application.Current;
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        _ = System.Reflection.Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "RacingHub.dll"));
        foreach (string path in new[]
        {
            "pack://application:,,,/RacingHub;component/Resources/Colors.xaml",
            "pack://application:,,,/RacingHub;component/Resources/Typography.xaml",
            "pack://application:,,,/RacingHub;component/Resources/Geometry.xaml",
            "pack://application:,,,/RacingHub;component/Resources/Styles/Icons.xaml",
            "pack://application:,,,/RacingHub;component/Resources/Elevation.xaml",
            "pack://application:,,,/RacingHub;component/Resources/Controls.xaml",
        })
        {
            app.Resources.MergedDictionaries.Add(
                new ResourceDictionary { Source = new Uri(path, UriKind.Absolute) });
        }
        return app;
    }

    public static void Run(Action body)
    {
        _ = StaThread;
        UiTestSupport.ClearInputDiagnostics();
        Exception? failure = null;
        using var done = new ManualResetEventSlim();
        Queue.Add(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
            finally { done.Set(); }
        });
        Assert.True(done.Wait(TimeSpan.FromSeconds(120)), "STA test host job timed out");
        if (failure is not null)
        {
            // Propagate the original exception on the xUnit test thread so
            // Assert.Skip is recognized as a dynamic skip (not a failure) and
            // real failures keep their original type/stack.
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
