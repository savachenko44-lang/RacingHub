using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using RacingHub.App.Input;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

/// <summary>
/// E16.5 priority integration tests: keyboard/HID cooperation against the
/// shared admission/hold path, repeated base reconnects while a controller
/// button is held, HID decode-error recovery, and repeated Raw Input service
/// registration/teardown cycles. Fake transport/VM only; no hardware.
/// </summary>
[Collection("WpfSta")]
public sealed class WheelCenterIntegrationTests
{
    private sealed class FakeClock
    {
        public long NowMs { get; set; }
        public long Read() => NowMs;
    }

    private sealed class Harness(FakeHidChannel channel, FFBeastSession session, MainViewModel vm, FakeClock clock)
    {
        public FakeHidChannel Channel { get; } = channel;
        public FFBeastSession Session { get; } = session;
        public MainViewModel Vm { get; } = vm;
        public FakeClock Clock { get; } = clock;
    }

    private static void Run(Action<Harness> body) => StaTestHost.Run(() =>
    {
        var channel = new FakeHidChannel(false);
        var session = new FFBeastSession(new FakeHidTransport(channel));
        var clock = new FakeClock();
        try
        {
            var vm = TestVms.Create(
                new LocalizationService("en"),
                "main",
                _ => { },
                _ => { },
                session,
                15.0,
                _ => { });
            vm.CenterClockProvider = clock.Read;
            vm.HasBlockingDialogProvider = () => false;
            body(new Harness(channel, session, vm, clock));
        }
        finally
        {
            try { session.Dispose(); } catch { }
        }
    });

    private static void Connect(Harness h)
    {
        Assert.True(Task.Run(() => h.Session.Connect()).Result);
        PumpUntil(() => h.Vm.IsDeviceConnected, "device connected + snapshot applied");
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
                timer.Stop();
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

    private static DeviceState State(short positionRaw, short torqueRaw = 0) => new()
    {
        FirmwareVersion = new FirmwareVersion(1, 26, 1, 1),
        IsRegistered = true,
        PositionRaw = positionRaw,
        TorqueRaw = torqueRaw,
    };

    private static void Sample(Harness h, short position, long atMs)
    {
        h.Clock.NowMs = atMs;
        h.Vm.ApplyTelemetry(State(position), DateTimeOffset.UtcNow, h.Session.CurrentGeneration);
    }

    private static void FeedRange(Harness h, long fromMs, long toMs, short position = 0)
    {
        for (long ms = fromMs; ms <= toMs; ms += 100)
        {
            Sample(h, position, ms);
        }
    }

    private static int CountCenter(Harness h) => h.Channel.GenericCommands.Count(command => command == 0x04);

    private static readonly IntPtr Dev1 = new(0x10062);
    private const string WheelId = "hid:0483:5757:0001:0004:0A1B2C";

    private static HashSet<int> Down(params int[] buttons) => new(buttons);

    private static WheelHidButtonMatcher ControllerMatcher() => new()
    {
        CaptureKind = WheelCenterCaptureKind.None,
        AssignmentDeviceId = WheelId,
        AssignmentButton = 0,
    };

    private static WheelKeyMatcher KeyboardMatcher() => new()
    {
        CaptureKind = WheelCenterCaptureKind.None,
        Assignment = new WheelCenterKeyboardCombo(new[] { "Ctrl" }, "K"),
    };

    private static RawKeyEvent DownKey(ushort vk, IntPtr device) => new(vk, 0, 0, device, true);
    private static RawKeyEvent UpKey(ushort vk, IntPtr device) => new(vk, 0, 0, device, false);

    // ---- Keyboard + HID cooperation ------------------------------------------------

    [Fact]
    public void KeyboardAndController_HoldActive_KeyboardTrigger_CancelsHold_SendsOnce_ThenRepressWorks()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);

            var hid = ControllerMatcher();
            hid.ProcessSnapshot(Dev1, WheelId, true, Down());
            Assert.Equal(RawHidActionKind.BeginHold, hid.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);
            h.Vm.BeginCenterHold();
            Assert.True(h.Vm.IsCenterHoldActive);
            Assert.Equal(0, CountCenter(h));

            var keys = KeyboardMatcher();
            keys.Process(DownKey(0xA2, Dev1)); // LCtrl
            var trigger = keys.Process(DownKey(0x4B, Dev1)); // K
            Assert.Equal(RawKeyActionKind.TriggerCenter, trigger.Kind);

            Task<GenericCommandResult> send = h.Vm.ExecuteAdmittedCenterAsync();
            PumpUntil(() => send.IsCompleted, "admitted keyboard send");
            Assert.Equal(GenericCommandOutcome.Sent, send.Result.Outcome);
            Assert.Equal(1, CountCenter(h));
            Assert.False(h.Vm.IsCenterHoldActive, "external keyboard send must cancel the controller hold");

            // No late second send from the old hold after the 2 s window.
            h.Clock.NowMs += 2500;
            FeedRange(h, h.Clock.NowMs - 2500, h.Clock.NowMs);
            PumpMs(200);
            Assert.Equal(1, CountCenter(h));

            // Confirmed controller release, then a new clean press/hold works.
            Assert.Equal(RawHidActionKind.ReleaseHold, hid.ProcessSnapshot(Dev1, WheelId, true, Down()).Kind);
            h.Vm.ReleaseCenterHold();
            Assert.Equal(RawHidActionKind.BeginHold, hid.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);
            h.Vm.BeginCenterHold();
            Assert.True(h.Vm.IsCenterHoldActive);
            FeedRange(h, h.Clock.NowMs + 100, h.Clock.NowMs + 2100);
            PumpUntil(() => CountCenter(h) == 2 && h.Vm.IsCenterHoldTriggered, "new controller hold sends after release/repress");
            Assert.Equal(2, CountCenter(h));
            h.Vm.ReleaseCenterHold();
        });
    }

    // ---- Repeated base reconnects while held ----------------------------------------

    [Fact]
    public void RepeatedBaseReconnects_WhileHeld_NewGenerations_NoCenter_ThenRepressSends()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);

            var hid = ControllerMatcher();
            hid.ProcessSnapshot(Dev1, WheelId, true, Down());
            hid.ProcessSnapshot(Dev1, WheelId, true, Down(0));
            h.Vm.BeginCenterHold();
            Assert.True(h.Vm.IsCenterHoldActive);

            long clock = 600;
            int expected = 0;
            for (int cycle = 0; cycle < 3; cycle++)
            {
                // Base disconnect/reconnect while the controller button is still
                // held (no release, no re-begin): no late or deferred command.
                h.Channel.RaiseDisconnected();
                PumpUntil(() => !h.Vm.IsDeviceConnected, $"cycle {cycle} disconnect");
                h.Channel.ReconnectAsNewGeneration();
                Assert.True(Task.Run(() => h.Session.Connect()).Result, $"cycle {cycle} reconnect");
                PumpUntil(() => h.Vm.IsDeviceConnected, $"cycle {cycle} connected");

                clock += 2400;
                h.Clock.NowMs = clock;
                FeedRange(h, clock - 2400, clock); // fresh stationary telemetry, button still held
                PumpMs(200);

                Assert.False(h.Vm.IsCenterHoldActive, $"cycle {cycle}: hold must be invalidated across the new generation");
                Assert.True(CountCenter(h) == expected, $"cycle {cycle}: no center command after reconnect while held");

                // Release + new full press/hold: allowed when all conditions hold.
                h.Vm.ReleaseCenterHold();
                hid.ProcessSnapshot(Dev1, WheelId, true, Down());
                Assert.Equal(RawHidActionKind.BeginHold, hid.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);
                h.Vm.BeginCenterHold();

                clock += 2100;
                h.Clock.NowMs = clock;
                FeedRange(h, clock - 2100, clock);
                PumpUntil(() => CountCenter(h) == expected + 1 && h.Vm.IsCenterHoldTriggered, $"cycle {cycle} repress sends");
                expected++;
                h.Vm.ReleaseCenterHold();
            }

            Assert.Equal(3, CountCenter(h));
        });
    }

    // ---- HID decode/parse error recovery ---------------------------------------------

    [Fact]
    public void HidDecodeError_WhileHoldActive_ReleasesHold_AndRequiresConfirmedAllUp()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);

            var hid = ControllerMatcher();
            hid.ProcessSnapshot(Dev1, WheelId, true, Down());
            Assert.Equal(RawHidActionKind.BeginHold, hid.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);
            h.Vm.BeginCenterHold();
            Assert.True(h.Vm.IsCenterHoldActive);

            // Simulated HID parse/decode failure for the assigned device.
            Assert.Equal(RawHidActionKind.ReleaseHold, hid.ProcessError(Dev1).Kind);
            h.Vm.ReleaseCenterHold();
            Assert.False(h.Vm.IsCenterHoldActive);

            // A still-down report after the error must not re-begin a hold.
            Assert.Equal(RawHidActionKind.None, hid.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);
            h.Clock.NowMs += 2500;
            FeedRange(h, h.Clock.NowMs - 2500, h.Clock.NowMs);
            PumpMs(200);
            Assert.Equal(0, CountCenter(h));

            // Confirmed all-up, then a clean front: a new hold may start.
            Assert.Equal(RawHidActionKind.None, hid.ProcessSnapshot(Dev1, WheelId, true, Down()).Kind);
            Assert.Equal(RawHidActionKind.BeginHold, hid.ProcessSnapshot(Dev1, WheelId, true, Down(0)).Kind);
            h.Vm.BeginCenterHold();
            Assert.True(h.Vm.IsCenterHoldActive);

            h.Clock.NowMs += 2100;
            FeedRange(h, h.Clock.NowMs - 2100, h.Clock.NowMs);
            PumpUntil(() => CountCenter(h) == 1 && h.Vm.IsCenterHoldTriggered, "hold sends after decode-error recovery");
            Assert.Equal(1, CountCenter(h));
            h.Vm.ReleaseCenterHold();
        });
    }

    // ---- Repeated Raw Input service registration/teardown ------------------------------

    [Fact]
    public void HidService_RepeatedAssignmentCycles_RegisterUnregisterBalance_AndDispose()
    {
        var vm = new SettingsViewModel(new AppSettings
        {
            Language = "en",
            WheelCenterControllerDeviceId = "hid:1",
            WheelCenterControllerButton = 2,
        }, null, (_, _, _) => true);

        var calls = new List<bool>();
        var service = new RawHidService(
            IntPtr.Zero,
            vm,
            () => { },
            () => { },
            null,
            unregister =>
            {
                calls.Add(unregister);
                return true;
            });

        try
        {
            service.Sync();
            Assert.True(service.IsRegistered);

            for (int cycle = 0; cycle < 5; cycle++)
            {
                vm.ClearControllerAssignmentCommand.Execute(null);
                service.Sync();
                Assert.False(service.IsRegistered);

                vm.BeginAssignControllerCommand.Execute(null);
                Assert.True(vm.TryFeedControllerCapture(WheelCenterInputKind.HidGamepadButton, "hid:2", 3));
                service.Sync();
                Assert.True(service.IsRegistered);
            }

            // Alternating register/unregister, no duplicate registration without unregister.
            Assert.Equal(11, calls.Count); // initial + 5x(clear,reassign) + final dispose unregister
            Assert.True(
                calls.SequenceEqual(Enumerable.Range(0, calls.Count).Select(i => i % 2 == 1)),
                $"unexpected registration sequence: {string.Join(",", calls.Select(c => c ? "U" : "R"))}");

            service.Dispose();
            Assert.False(service.IsRegistered);
        }
        finally
        {
            service.Dispose();
        }
    }

    [Fact]
    public void KeyboardService_RepeatedCaptureCycles_RegisterUnregisterBalance_AndDispose()
    {
        var vm = new SettingsViewModel(new AppSettings
        {
            Language = "en",
            WheelCenterKeyboardHotkey = "Ctrl+K",
        }, null, (_, _, _) => true);

        var calls = new List<bool>();
        using var service = new RawKeyboardService(
            IntPtr.Zero,
            vm,
            () => { },
            static _ => { },
            unregister =>
            {
                calls.Add(unregister);
                return true;
            },
            static () => Array.Empty<ushort>());

        service.Sync();
        Assert.True(service.IsRegistered);

        for (int cycle = 0; cycle < 5; cycle++)
        {
            vm.CancelWheelCenterCapture();
            vm.ClearKeyboardAssignmentCommand.Execute(null);
            service.Sync();
            Assert.False(service.IsRegistered);

            vm.BeginAssignKeyboardCommand.Execute(null);
            Assert.True(vm.TryFeedKeyboardCapture(new[] { "Ctrl" }, "K"));
            service.Sync();
            Assert.True(service.IsRegistered);
        }

        Assert.Equal(11, calls.Count);
        Assert.True(
            calls.SequenceEqual(Enumerable.Range(0, calls.Count).Select(i => i % 2 == 1)),
            $"unexpected registration sequence: {string.Join(",", calls.Select(c => c ? "U" : "R"))}");

        service.Dispose();
        Assert.False(service.IsRegistered);
    }
}