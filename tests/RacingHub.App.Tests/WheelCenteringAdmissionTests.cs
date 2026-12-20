using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows.Threading;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using RacingHub.App.Center;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

[Collection("WpfSta")]
public sealed class WheelCenteringAdmissionTests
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

    /// <summary>Moves the monotonic test clock and feeds one telemetry sample.
    /// The graph uses DateTimeOffset; the center state uses the fake clock.</summary>
    private static void Sample(Harness h, short position, long atMs, short torque = 0, Guid? generation = null)
    {
        h.Clock.NowMs = atMs;
        h.Vm.ApplyTelemetry(State(position, torque), DateTimeOffset.UtcNow, generation ?? h.Session.CurrentGeneration);
    }

    /// <summary>Feeds a stationary sample every 100 ms across [fromMs, toMs].</summary>
    private static void FeedRange(Harness h, long fromMs, long toMs, short position = 0)
    {
        for (long ms = fromMs; ms <= toMs; ms += 100)
        {
            Sample(h, position, ms);
        }
    }

    private static GenericCommandResult ExecuteAdmittedAndWait(Harness h)
    {
        Task<GenericCommandResult> task = h.Vm.ExecuteAdmittedCenterAsync();
        PumpUntil(() => task.IsCompleted, "admitted center send");
        return task.Result;
    }

    private static int CountCenter(Harness h) => h.Channel.GenericCommands.Count(command => command == 0x04);

    private static void SetSaveInProgress(MainViewModel vm, bool value)
    {
        FieldInfo? field = typeof(MainViewModel).GetField(
            "_saveInProgressBacking",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        field!.SetValue(vm, value);
    }

    private static void SetCenterInProgress(MainViewModel vm, bool value)
    {
        FieldInfo? field = typeof(MainViewModel).GetField(
            "_centerInProgressBacking",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        field!.SetValue(vm, value);
    }

    // ---- O(1) state: no history, cumulative 1-unit drift, resets ----

    private static CenterTelemetryState NewState() => new(TimeSpan.FromMilliseconds(250), 1);

    [Fact]
    public void State_SequentialOneUnitMoves_ResetOnCumulativeDeviation()
    {
        Guid gen = Guid.NewGuid();
        var state = NewState();

        Assert.Equal(CenterTelemetryUpdateKind.First, state.Update(0, gen, 0));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(1, gen, 100));
        Assert.Equal(CenterTelemetryUpdateKind.SignificantChange, state.Update(2, gen, 200));

        // Continuous refreshes at the same position: no new significant change,
        // but 400 ms since the last +1 -> not stationary yet.
        state.Update(2, gen, 300);
        state.Update(2, gen, 400);
        state.Update(2, gen, 500);
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(2, gen, 600));
        Assert.False(state.TryEvaluate(gen, 600, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), out CenterTelemetryFailure failure));
        Assert.Equal(CenterTelemetryFailure.StationarityNotReached, failure);

        // 500 ms after the last significant change, still within tolerance.
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(2, gen, 700));
        Assert.True(state.TryEvaluate(gen, 700, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), out _));
    }

    [Fact]
    public void State_Gap_ResetsBaselineAndRequiresQuietPeriod()
    {
        Guid gen = Guid.NewGuid();
        var state = NewState();

        Assert.Equal(CenterTelemetryUpdateKind.First, state.Update(0, gen, 0));
        Assert.Equal(CenterTelemetryUpdateKind.GapReset, state.Update(100, gen, 1000));

        Assert.False(state.TryEvaluate(gen, 1200, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), out CenterTelemetryFailure failure));
        Assert.Equal(CenterTelemetryFailure.StationarityNotReached, failure);

        // Continuous refreshes after the reset establish a new quiet period.
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(100, gen, 1100));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(100, gen, 1200));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(100, gen, 1300));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(100, gen, 1400));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(100, gen, 1500));
        Assert.True(state.TryEvaluate(gen, 1500, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), out _));
    }

    [Fact]
    public void State_GenerationChange_ResetsBaseline()
    {
        Guid gen1 = Guid.NewGuid();
        Guid gen2 = Guid.NewGuid();
        var state = NewState();

        Assert.Equal(CenterTelemetryUpdateKind.First, state.Update(0, gen1, 0));
        Assert.Equal(CenterTelemetryUpdateKind.GenerationReset, state.Update(0, gen2, 100));

        Assert.False(state.TryEvaluate(gen2, 600, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), out CenterTelemetryFailure failure));
        Assert.Equal(CenterTelemetryFailure.StaleTelemetry, failure);

        // A fresh sample continues the new baseline; 500 ms later it is quiet.
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(0, gen2, 150));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(0, gen2, 200));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(0, gen2, 250));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(0, gen2, 300));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(0, gen2, 350));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(0, gen2, 400));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(0, gen2, 450));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(0, gen2, 500));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(0, gen2, 550));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(0, gen2, 600));
        Assert.True(state.TryEvaluate(gen2, 600, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), out _));
    }

    [Fact]
    public void State_SingleUnitTolerance_IsAllowed()
    {
        Guid gen = Guid.NewGuid();
        var state = NewState();

        Assert.Equal(CenterTelemetryUpdateKind.First, state.Update(0, gen, 0));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(1, gen, 100));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(1, gen, 200));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(1, gen, 300));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(1, gen, 400));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(1, gen, 500));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(1, gen, 600));
        Assert.Equal(CenterTelemetryUpdateKind.WithinTolerance, state.Update(1, gen, 700));

        Assert.True(state.TryEvaluate(gen, 700, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), out _));
    }

    // ---- Legacy button/tray path: old behavior restored ----

    [Fact]
    public void LegacyButton_SendsWithoutTelemetry_RestoresOldBehavior()
    {
        Run(h =>
        {
            Connect(h);
            Assert.Equal(0, CountCenter(h));

            h.Vm.ResetCenterCommand.Execute(null);
            PumpUntil(() => CountCenter(h) == 1, "legacy center sent without telemetry");

            Assert.Equal(1, CountCenter(h));
        });
    }

    [Fact]
    public void LegacyButton_NoTelemetryStationarityOrHold_ButBlockedByConflictingOperation()
    {
        Run(h =>
        {
            Connect(h);

            // E21.2-B D-05: the legacy button/tray center keeps its pre-E16.1
            // admission (no telemetry/stationarity/hold requirements), while
            // conflicting active hardware/preset operations now block it.
            SetSaveInProgress(h.Vm, true);
            try
            {
                h.Vm.ResetCenterCommand.Execute(null);
                PumpMs(300);
                Assert.Equal(0, CountCenter(h));
                Assert.False(h.Vm.CanResetCenter);
            }
            finally
            {
                SetSaveInProgress(h.Vm, false);
            }

            h.Vm.ResetCenterCommand.Execute(null);
            PumpUntil(() => CountCenter(h) == 1, "legacy center sent without telemetry after operation");
            Assert.Equal(1, CountCenter(h));
        });
    }

    // ---- Common admitted path for keyboard/controller ----

    [Fact]
    public void AdmittedCenter_SendsWhenStationaryAndFresh()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);

            GenericCommandResult result = ExecuteAdmittedAndWait(h);

            Assert.Equal(GenericCommandOutcome.Sent, result.Outcome);
            Assert.Equal(1, CountCenter(h));
            Assert.False(h.Vm.IsCenterInProgress);
        });
    }

    [Fact]
    public void AdmittedCenter_RefusesStale_AndGapResetRequiresNewQuietPeriod()
    {
        Run(h =>
        {
            Connect(h);
            Sample(h, 0, 0);
            Sample(h, 0, 100);
            Sample(h, 0, 200);

            h.Clock.NowMs = 600; // no sample: last telemetry 400 ms old
            GenericCommandResult stale = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Denied, stale.Outcome);
            Assert.Equal(0, CountCenter(h));

            // The next sample after the gap resets the baseline/last-change time.
            FeedRange(h, 600, 1100);

            GenericCommandResult sent = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Sent, sent.Outcome);
            Assert.Equal(1, CountCenter(h));
        });
    }

    [Fact]
    public void AdmittedCenter_NoCumulativeDrift_SequentialOneUnitMoves()
    {
        Run(h =>
        {
            Connect(h);
            Sample(h, 0, 0);
            Sample(h, 1, 100);
            Sample(h, 2, 200);
            // Keep refreshing at the new position: the gap must not reset the
            // baseline, but the wheel is still only 400 ms quiet at 600 ms.
            for (long ms = 300; ms <= 600; ms += 100)
            {
                Sample(h, 2, ms);
            }

            // 400 ms after the second +1: not stationary yet.
            GenericCommandResult denied = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Denied, denied.Outcome);
            Assert.Equal(0, CountCenter(h));

            // 500 ms after the second +1: stationary within tolerance.
            Sample(h, 2, 700);
            GenericCommandResult sent = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Sent, sent.Outcome);
            Assert.Equal(1, CountCenter(h));
        });
    }

    [Fact]
    public void AdmittedCenter_AllowsSingleUnitTolerance()
    {
        Run(h =>
        {
            Connect(h);
            Sample(h, 0, 0);
            Sample(h, 1, 100);
            FeedRange(h, 200, 700, 1);

            GenericCommandResult result = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Sent, result.Outcome);
            Assert.Equal(1, CountCenter(h));
        });
    }

    [Fact]
    public void AdmittedCenter_GenerationChange_RefusesThenResets()
    {
        Run(h =>
        {
            Connect(h);
            Sample(h, 0, 0);
            Sample(h, 0, 100);
            Sample(h, 0, 200);

            h.Clock.NowMs = 600;
            h.Channel.ReconnectAsNewGeneration();

            GenericCommandResult denied = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Denied, denied.Outcome);
            Assert.Equal(0, CountCenter(h));

            // First sample with the new generation resets the baseline/last change.
            Sample(h, 0, 700);
            Sample(h, 0, 800);
            Sample(h, 0, 900);
            Sample(h, 0, 1000);
            Sample(h, 0, 1100);
            Sample(h, 0, 1200);

            GenericCommandResult sent = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Sent, sent.Outcome);
            Assert.Equal(1, CountCenter(h));
        });
    }

    [Fact]
    public void AdmittedCenter_Disconnect_Resets()
    {
        Run(h =>
        {
            Connect(h);
            Sample(h, 0, 0);
            Sample(h, 0, 100);
            Sample(h, 0, 200);
            Sample(h, 0, 600);

            h.Channel.RaiseDisconnected();
            PumpUntil(() => !h.Vm.IsDeviceConnected, "disconnect applied");
            GenericCommandResult denied = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Denied, denied.Outcome);
            Assert.Equal(0, CountCenter(h));

            h.Channel.ReconnectAsNewGeneration();
            Assert.True(Task.Run(() => h.Session.Connect()).Result);
            PumpUntil(() => h.Vm.IsDeviceConnected, "reconnected");

            // First sample after reconnect starts a new baseline/quiet period.
            Sample(h, 0, 1000);
            Sample(h, 0, 1100);
            Sample(h, 0, 1200);
            Sample(h, 0, 1300);
            Sample(h, 0, 1400);
            Sample(h, 0, 1500);

            GenericCommandResult sent = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Sent, sent.Outcome);
            Assert.Equal(1, CountCenter(h));
        });
    }

    [Fact]
    public void AdmittedCenter_ActiveOperation_Refuses()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);

            SetSaveInProgress(h.Vm, true);
            try
            {
                GenericCommandResult denied = ExecuteAdmittedAndWait(h);
                Assert.Equal(GenericCommandOutcome.Denied, denied.Outcome);
                Assert.Equal(0, CountCenter(h));
            }
            finally
            {
                SetSaveInProgress(h.Vm, false);
            }

            GenericCommandResult sent = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Sent, sent.Outcome);
            Assert.Equal(1, CountCenter(h));
        });
    }

    [Fact]
    public void AdmittedCenter_ModalDialog_Refuses()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);

            h.Vm.HasBlockingDialogProvider = () => true;
            try
            {
                GenericCommandResult denied = ExecuteAdmittedAndWait(h);
                Assert.Equal(GenericCommandOutcome.Denied, denied.Outcome);
                Assert.Equal(0, CountCenter(h));
            }
            finally
            {
                h.Vm.HasBlockingDialogProvider = () => false;
            }

            GenericCommandResult sent = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Sent, sent.Outcome);
            Assert.Equal(1, CountCenter(h));
        });
    }

    [Fact]
    public void AdmittedCenter_Busy_DoesNotQueue()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);

            SetCenterInProgress(h.Vm, true);
            try
            {
                GenericCommandResult denied = ExecuteAdmittedAndWait(h);
                Assert.Equal(GenericCommandOutcome.Denied, denied.Outcome);
                Assert.Equal(0, CountCenter(h));
            }
            finally
            {
                SetCenterInProgress(h.Vm, false);
            }

            GenericCommandResult sent = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Sent, sent.Outcome);
            Assert.Equal(1, CountCenter(h));
        });
    }

    // ---- Controller hold: input state, no slot reservation ----

    [Fact]
    public void ControllerHold_SendsAt2sWithoutReservingSlot()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);

            h.Vm.BeginCenterHold();
            Assert.True(h.Vm.IsCenterHoldActive);
            Assert.False(h.Vm.IsCenterInProgress);
            Assert.Equal(0, CountCenter(h));

            FeedRange(h, 600, 2000);
            PumpMs(200);

            Assert.False(h.Vm.IsCenterInProgress);
            Assert.Equal(0, CountCenter(h));

            FeedRange(h, 2000, 2600);
            PumpUntil(() => CountCenter(h) == 1 && h.Vm.IsCenterHoldTriggered, "controller hold send at 2s");

            Assert.Equal(1, CountCenter(h));
            Assert.True(h.Vm.IsCenterHoldTriggered);
            Assert.False(h.Vm.IsCenterInProgress);
            h.Vm.ReleaseCenterHold();
        });
    }

    [Fact]
    public void ControllerHold_CancelsOnMovementDuringHold()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);
            h.Vm.BeginCenterHold();

            Sample(h, 100, 1000); // significant change during hold
            PumpMs(300);

            Assert.True(h.Vm.IsCenterHoldCancelled);
            Assert.False(h.Vm.IsCenterInProgress);
            Assert.False(h.Vm.IsCenterHoldTimerEnabled);

            FeedRange(h, 3000, 3100, 100);
            PumpMs(300);

            Assert.Equal(0, CountCenter(h));
            h.Vm.ReleaseCenterHold();
        });
    }

    [Fact]
    public void ControllerHold_CancelsOnTelemetryGap()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);
            h.Vm.BeginCenterHold();

            Sample(h, 0, 1000);
            h.Clock.NowMs = 1400; // no sample for 400 ms
            PumpMs(300);

            Assert.True(h.Vm.IsCenterHoldCancelled);
            Assert.False(h.Vm.IsCenterHoldTimerEnabled);

            FeedRange(h, 3000, 3100);
            PumpMs(300);

            Assert.Equal(0, CountCenter(h));
            h.Vm.ReleaseCenterHold();
        });
    }

    [Fact]
    public void ControllerHold_CancelsOnGenerationChange()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);
            h.Vm.BeginCenterHold();

            Sample(h, 0, 1000);
            h.Channel.ReconnectAsNewGeneration();
            PumpMs(300);

            Assert.True(h.Vm.IsCenterHoldCancelled);
            Assert.False(h.Vm.IsCenterHoldTimerEnabled);

            FeedRange(h, 3000, 3100);
            PumpMs(300);

            Assert.Equal(0, CountCenter(h));
            h.Vm.ReleaseCenterHold();
        });
    }

    [Fact]
    public void ControllerHold_NoSendIfReleasedBefore2s()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);
            h.Vm.BeginCenterHold();

            Sample(h, 0, 1500);
            h.Vm.ReleaseCenterHold();

            FeedRange(h, 3000, 3100);
            PumpMs(300);

            Assert.Equal(0, CountCenter(h));
        });
    }

    [Fact]
    public void ControllerHold_OneTriggerPerFullRelease()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);
            h.Vm.BeginCenterHold();

            FeedRange(h, 600, 2600);
            // E22.2 D22-15: the trigger flag is published on the UI continuation
            // after the worker send; wait for both facts instead of racing.
            PumpUntil(() => CountCenter(h) == 1 && h.Vm.IsCenterHoldTriggered, "first hold send");
            Assert.True(h.Vm.IsCenterHoldTriggered);

            // Still held: a new Begin/tick must not repeat.
            h.Vm.BeginCenterHold();
            Sample(h, 0, 4000);
            PumpMs(300);
            Assert.Equal(1, CountCenter(h));

            h.Vm.ReleaseCenterHold();

            // New full press/hold: one more trigger.
            h.Vm.BeginCenterHold();
            FeedRange(h, 5000, 7000);
            PumpUntil(() => CountCenter(h) == 2, "second hold send");
            Assert.Equal(2, CountCenter(h));
            h.Vm.ReleaseCenterHold();
        });
    }

    // ---- E16.1-fix2 regression tests: A1 generation handover/TOCTOU, A2 hold
    // completion binding/exceptions, A3 source interaction/hold cancellation,
    // A5 minimize, A8 timer-stop checks. ----

    [Fact]
    public void AdmittedCenter_RejectsWhenSendPrecheckGenerationDiffers()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);

            h.Vm.CenterBeforeSendTestHook = async () =>
            {
                // Simulate a reconnect plus new-generation telemetry between the
                // admission and the physical send. The admission captured the old
                // generation; the pre-send re-check must see the new telemetry
                // generation and refuse instead of re-reading/sending with it.
                h.Channel.ReconnectAsNewGeneration();
                await Task.Run(() => h.Session.Connect());
                Sample(h, 0, 700);
            };
            try
            {
                GenericCommandResult result = ExecuteAdmittedAndWait(h);

                Assert.Equal(GenericCommandOutcome.Denied, result.Outcome);
                Assert.Equal(0, CountCenter(h));
            }
            finally
            {
                h.Vm.CenterBeforeSendTestHook = null;
            }
        });
    }

    [Fact]
    public void AdmittedCenter_RefusesWhenLatestTelemetryGenerationDiffers_ThenRecovers()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);

            Guid otherGeneration = Guid.NewGuid();
            // The sample carries its own generation; it must not be retagged to
            // the session/current generation.
            Sample(h, 0, 700, generation: otherGeneration);

            GenericCommandResult denied = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Denied, denied.Outcome);
            Assert.Equal(0, CountCenter(h));

            // Fresh telemetry with the session generation restores a new quiet
            // period and the send succeeds.
            FeedRange(h, 800, 1300);
            GenericCommandResult sent = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Sent, sent.Outcome);
            Assert.Equal(1, CountCenter(h));
        });
    }

    [Fact]
    public void ControllerHold_OldExpiry_DoesNotAffectReleaseAndRepress()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);

            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            h.Vm.CenterBeforeSendTestHook = async () =>
            {
                reached.TrySetResult();
                await release.Task;
            };

            try
            {
                h.Clock.NowMs = 600;
                h.Vm.BeginCenterHold();
                Assert.True(h.Vm.IsCenterHoldActive);

                // Continuous telemetry up to the 2 s mark: a gap here would reset
                // the baseline and cancel the hold instead of expiring it.
                FeedRange(h, 600, 2600);
                PumpUntil(() => reached.Task.IsCompleted, "old expiry send in flight");

                // Release and re-press while the old send is in flight.
                h.Vm.ReleaseCenterHold();
                Assert.False(h.Vm.IsCenterHoldActive);
                h.Clock.NowMs = 2700;
                h.Vm.BeginCenterHold();
                Assert.True(h.Vm.IsCenterHoldActive);
                Assert.True(h.Vm.IsCenterHoldTimerEnabled);

                // Let the old send finish. Its post-hook epoch check must deny
                // it, and its completion must not change the new hold.
                release.TrySetResult();
                PumpMs(400);
                Assert.Equal(0, CountCenter(h));
                Assert.True(h.Vm.IsCenterHoldActive, "new hold must remain active");
                Assert.False(h.Vm.IsCenterHoldTriggered, "old completion must not trigger new hold");
                Assert.False(h.Vm.IsCenterHoldCancelled, "old completion must not cancel new hold");
                Assert.True(h.Vm.IsCenterHoldTimerEnabled, "old completion must not stop new hold timer");

                // Fresh telemetry for the new hold, then exactly one send.
                FeedRange(h, 2800, 4800);
                h.Clock.NowMs = 4800;
                PumpUntil(() => CountCenter(h) == 1 && h.Vm.IsCenterHoldTriggered, "new hold single send");
                Assert.True(h.Vm.IsCenterHoldTriggered);
                Assert.False(h.Vm.IsCenterHoldTimerEnabled);
                Assert.Equal(1, CountCenter(h));
            }
            finally
            {
                h.Vm.CenterBeforeSendTestHook = null;
                h.Vm.ReleaseCenterHold();
            }
        });
    }

    [Fact]
    public void ControllerHold_ExpiryException_CancelsStopsTimerAndAllowsNewHold()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);

            h.Vm.HasBlockingDialogProvider = () => throw new InvalidOperationException("boom");
            h.Clock.NowMs = 600;
            h.Vm.BeginCenterHold();

            h.Clock.NowMs = 2600;
            Sample(h, 0, 2600);
            PumpMs(400);

            Assert.True(h.Vm.IsCenterHoldCancelled);
            Assert.True(h.Vm.IsCenterHoldActive, "cancelled hold requires release before re-press");
            Assert.False(h.Vm.IsCenterHoldTimerEnabled);
            Assert.Equal(0, CountCenter(h));

            // No automatic retry: Begin while the old hold is active/cancelled
            // must not start a second hold or send.
            h.Vm.BeginCenterHold();
            Assert.True(h.Vm.IsCenterHoldActive);
            Assert.Equal(0, CountCenter(h));

            h.Vm.HasBlockingDialogProvider = () => false;
            h.Vm.ReleaseCenterHold();
            h.Clock.NowMs = 3000;
            h.Vm.BeginCenterHold();
            FeedRange(h, 3100, 5100);
            h.Clock.NowMs = 5100;
            PumpUntil(() => CountCenter(h) == 1 && h.Vm.IsCenterHoldTriggered, "new hold sends after recovery");
            Assert.True(h.Vm.IsCenterHoldTriggered);
            Assert.False(h.Vm.IsCenterHoldTimerEnabled);
        });
    }

    [Fact]
    public void LegacyCenter_WhileHoldActive_CancelsHold_AndButtonIsNotBlocked()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);
            h.Clock.NowMs = 600;
            h.Vm.BeginCenterHold();
            Assert.True(h.Vm.IsCenterHoldActive);
            Assert.True(h.Vm.CanResetCenter, "button/tray must not be blocked by the hold");
            Assert.Equal(0, CountCenter(h));

            h.Vm.ResetCenterCommand.Execute(null);
            PumpUntil(() => CountCenter(h) == 1, "legacy send while hold active");

            Assert.Equal(1, CountCenter(h));
            Assert.False(h.Vm.IsCenterHoldActive);
            Assert.False(h.Vm.IsCenterHoldTimerEnabled);
            Assert.True(h.Vm.IsCenterHoldCancelled);

            // The cancelled hold must not send later.
            h.Clock.NowMs = 5000;
            FeedRange(h, 3000, 5000);
            PumpMs(300);
            Assert.Equal(1, CountCenter(h));
        });
    }

    [Fact]
    public void AdmittedCenter_WhileHoldActive_CancelsHold_AndSendsOnce()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);
            h.Clock.NowMs = 600;
            h.Vm.BeginCenterHold();
            Assert.True(h.Vm.IsCenterHoldActive);
            Assert.True(h.Vm.CanResetCenter);

            GenericCommandResult result = ExecuteAdmittedAndWait(h);
            Assert.Equal(GenericCommandOutcome.Sent, result.Outcome);
            Assert.Equal(1, CountCenter(h));
            Assert.False(h.Vm.IsCenterHoldActive);
            Assert.False(h.Vm.IsCenterHoldTimerEnabled);
            Assert.True(h.Vm.IsCenterHoldCancelled);

            h.Clock.NowMs = 5000;
            FeedRange(h, 3000, 5000);
            PumpMs(300);
            Assert.Equal(1, CountCenter(h));
        });
    }

    [Fact]
    public void ControllerHold_Minimize_DoesNotCancel_ContinuesToSend()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);
            h.Clock.NowMs = 600;
            h.Vm.BeginCenterHold();

            // Focus loss / tray hide have no VM cancellation path; minimize must
            // not cancel either. The dispatcher timer keeps running while the
            // app is alive (background operation is required).
            h.Vm.SetWindowMinimized(true);
            Assert.True(h.Vm.IsCenterHoldActive);

            // Continuous telemetry (no gap) so the hold stays valid while minimized.
            FeedRange(h, 600, 2000);
            PumpMs(200);
            Assert.True(h.Vm.IsCenterHoldActive, "minimize must not cancel the hold");
            Assert.False(h.Vm.IsCenterHoldTriggered);
            Assert.Equal(0, CountCenter(h));

            FeedRange(h, 2000, 2600);
            h.Clock.NowMs = 2600;
            PumpUntil(() => CountCenter(h) == 1 && h.Vm.IsCenterHoldTriggered, "hold sends while minimized");
            Assert.True(h.Vm.IsCenterHoldTriggered);
            Assert.False(h.Vm.IsCenterHoldTimerEnabled);

            h.Vm.SetWindowMinimized(false);
            Assert.Equal(1, CountCenter(h));
        });
    }

    [Fact]
    public void HoldTimer_StopsOnDisconnect()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);
            h.Clock.NowMs = 600;
            h.Vm.BeginCenterHold();
            Assert.True(h.Vm.IsCenterHoldTimerEnabled);

            h.Channel.RaiseDisconnected();
            PumpUntil(() => !h.Vm.IsDeviceConnected, "disconnect applied");
            PumpMs(200);

            Assert.False(h.Vm.IsCenterHoldActive);
            Assert.False(h.Vm.IsCenterHoldTimerEnabled);
            Assert.Equal(0, CountCenter(h));
        });
    }

    [Fact]
    public void ControllerHold_DisconnectReconnectWhileHeld_NewGeneration_FreshTelemetry_NoCenter_ThenRepressSends()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);
            h.Vm.BeginCenterHold();
            Assert.True(h.Vm.IsCenterHoldActive);
            Assert.Equal(0, CountCenter(h));

            // Base drops while the controller button is still physically held
            // (no ReleaseCenterHold). The hold must be reset on disconnect.
            h.Channel.RaiseDisconnected();
            PumpUntil(() => !h.Vm.IsDeviceConnected, "base disconnect applied");
            PumpMs(100);
            Assert.False(h.Vm.IsCenterHoldActive, "hold must be reset on disconnect");
            Assert.Equal(0, CountCenter(h));

            // Reconnect with a new generation; the button is still held.
            h.Channel.ReconnectAsNewGeneration();
            Assert.True(Task.Run(() => h.Session.Connect()).Result, "reconnect");
            PumpUntil(() => h.Vm.IsDeviceConnected, "reconnected + snapshot applied");

            // Fresh telemetry on the new generation while the button is still
            // held: no deferred/center command may appear, even after the
            // original 2 s hold window would have elapsed.
            FeedRange(h, 3000, 5200);
            PumpMs(300);

            Assert.False(h.Vm.IsCenterHoldActive, "hold must remain invalidated across the generation change");
            Assert.Equal(0, CountCenter(h));

            // Release and a new full press/hold: centering is allowed when all
            // conditions (new generation, fresh/stationary telemetry) hold.
            h.Vm.ReleaseCenterHold();
            h.Vm.BeginCenterHold();
            Assert.True(h.Vm.IsCenterHoldActive);
            FeedRange(h, 5300, 7400);
            PumpUntil(() => CountCenter(h) == 1 && h.Vm.IsCenterHoldTriggered, "new hold sends after release/repress");
            Assert.Equal(1, CountCenter(h));
            h.Vm.ReleaseCenterHold();
        });
    }

    [Fact]
    public void ControllerHold_SessionDisposeWhileActive_ResetsHold_AndDoesNotSend()
    {
        Run(h =>
        {
            Connect(h);
            FeedRange(h, 0, 600);
            h.Vm.BeginCenterHold();
            Assert.True(h.Vm.IsCenterHoldActive);
            Assert.Equal(0, CountCenter(h));

            // Application exit path disposes the session while the hold is active.
            h.Session.Dispose();
            PumpUntil(() => !h.Vm.IsDeviceConnected, "session disposed/disconnected");
            PumpMs(300);

            Assert.False(h.Vm.IsCenterHoldActive, "hold must be reset when the session is disposed");
            Assert.Equal(0, CountCenter(h));

            // No late send after the original 2 s window would have elapsed.
            h.Clock.NowMs += 3000;
            PumpMs(300);
            Assert.Equal(0, CountCenter(h));
        });
    }

    // ---- Storage/assignment validation (kept from E16.1) ----

    [Theory]
    [InlineData("Ctrl+K", true)]
    [InlineData("Ctrl+Alt+Shift+K", true)]
    [InlineData("ctrl+alt+k", true)]
    [InlineData("K", false)]
    [InlineData("1", false)]
    [InlineData("Space", false)]
    [InlineData("Ctrl", false)]
    [InlineData("Ctrl+Alt", false)]
    [InlineData("Ctrl+Ctrl+K", false)]
    [InlineData("Ctrl++K", false)]
    [InlineData("Ctrl+K+L", false)]
    public void KeyboardCombo_Policy(string value, bool expected)
        => Assert.Equal(expected, WheelCenterAssignments.TryParseKeyboard(value, out _));

    [Fact]
    public void ControllerAssignment_Normalizes_Trims_And_RejectsInvalid()
    {
        Assert.True(WheelCenterAssignments.TryNormalizeController("  dev-1  ", 0, out string? id, out int? button));
        Assert.Equal("dev-1", id);
        Assert.Equal(0, button);

        Assert.False(WheelCenterAssignments.TryNormalizeController("dev-1", 9999, out _, out _));
        Assert.False(WheelCenterAssignments.TryNormalizeController(" ", 1, out _, out _));
        Assert.False(WheelCenterAssignments.TryNormalizeController("dev-1", null, out _, out _));
    }

    [Fact]
    public void Settings_RoundTrip_ValidAssignments()
    {
        WithSettings(path =>
        {
            var settings = new AppSettings
            {
                Language = "en",
                WheelCenterKeyboardHotkey = "ctrl+alt+k",
                WheelCenterControllerDeviceId = "device-1",
                WheelCenterControllerButton = 5,
            };

            Assert.True(AppSettingsStore.TrySave(settings, path, out string? saveError, out _), saveError);
            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.Equal("Ctrl+Alt+K", loaded.Settings.WheelCenterKeyboardHotkey);
            Assert.Equal("device-1", loaded.Settings.WheelCenterControllerDeviceId);
            Assert.Equal(5, loaded.Settings.WheelCenterControllerButton);
        });
    }

    [Fact]
    public void Settings_Load_InvalidKeyboard_ClearsToUnassigned()
    {
        WithSettings(path =>
        {
            var settings = new AppSettings
            {
                Language = "en",
                WheelCenterKeyboardHotkey = "K",
                WheelCenterControllerDeviceId = "device-1",
                WheelCenterControllerButton = 5,
            };
            File.WriteAllText(path, JsonSerializer.Serialize(settings));

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.Null(loaded.Settings.WheelCenterKeyboardHotkey);
            Assert.Equal("device-1", loaded.Settings.WheelCenterControllerDeviceId);
            Assert.Equal(5, loaded.Settings.WheelCenterControllerButton);
            Assert.Contains(loaded.Warnings, w => w.Contains("WheelCenterKeyboardHotkey", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void Settings_Load_InvalidController_ClearsToUnassigned()
    {
        WithSettings(path =>
        {
            var settings = new AppSettings
            {
                Language = "en",
                WheelCenterKeyboardHotkey = "Ctrl+K",
                WheelCenterControllerDeviceId = "device-1",
                WheelCenterControllerButton = 9999,
            };
            File.WriteAllText(path, JsonSerializer.Serialize(settings));

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.Equal("Ctrl+K", loaded.Settings.WheelCenterKeyboardHotkey);
            Assert.Null(loaded.Settings.WheelCenterControllerDeviceId);
            Assert.Null(loaded.Settings.WheelCenterControllerButton);
            Assert.Contains(loaded.Warnings, w => w.Contains("WheelCenterController", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void Settings_LegacyFile_DefaultsUnassigned()
    {
        WithSettings(path =>
        {
            File.WriteAllText(path, "{\"schemaVersion\":1,\"Language\":\"en\"}");

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.Null(loaded.Settings.WheelCenterKeyboardHotkey);
            Assert.Null(loaded.Settings.WheelCenterControllerDeviceId);
            Assert.Null(loaded.Settings.WheelCenterControllerButton);
        });
    }

    [Fact]
    public void Settings_Save_InvalidKeyboard_ClearsBeforeWrite()
    {
        WithSettings(path =>
        {
            var settings = new AppSettings
            {
                Language = "en",
                WheelCenterKeyboardHotkey = "Ctrl",
                WheelCenterControllerDeviceId = "device-1",
                WheelCenterControllerButton = 5,
            };

            Assert.True(AppSettingsStore.TrySave(settings, path, out _, out _));
            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

            Assert.Null(loaded.Settings.WheelCenterKeyboardHotkey);
            Assert.Equal("device-1", loaded.Settings.WheelCenterControllerDeviceId);
            Assert.Equal(5, loaded.Settings.WheelCenterControllerButton);
        });
    }

    [Fact]
    public void Settings_ControllerButtonZero_IsValid()
    {
        WithSettings(path =>
        {
            var settings = new AppSettings
            {
                Language = "en",
                WheelCenterControllerDeviceId = "device-0",
                WheelCenterControllerButton = 0,
            };

            Assert.True(AppSettingsStore.TrySave(settings, path, out string? saveError, out _), saveError);
            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.Equal("device-0", loaded.Settings.WheelCenterControllerDeviceId);
            Assert.Equal(0, loaded.Settings.WheelCenterControllerButton);
        });
    }

    private static void WithSettings(Action<string> body)
    {
        string directory = Path.Combine(Path.GetTempPath(), "RacingHub-E16", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "settings.json");
        try
        {
            body(path);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }
}