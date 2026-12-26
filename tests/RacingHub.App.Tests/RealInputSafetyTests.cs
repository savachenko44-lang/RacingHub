using System.Windows;

namespace RacingHub.App.Tests;

/// <summary>
/// Regression tests for the test-only real-input infrastructure. They replace
/// the OS platform with a deterministic fake, so they never send global input
/// and verify safety rules: foreground loss, foreign window at the click point,
/// exceptions between Down/Up, and cleanup after a failed test.
/// </summary>
[Collection("WpfSta")]
public sealed class RealInputSafetyTests
{
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;

    private sealed class FakePlatform : IRealInputPlatform
    {
        public IntPtr Foreground { get; set; }
        public IntPtr HitWindow { get; set; }
        public bool ActivationChangesForeground { get; set; } = true;
        public int CursorX { get; set; } = 123;
        public int CursorY { get; set; } = 456;
        public int CursorLimitX { get; set; } = int.MaxValue;
        public int CursorLimitY { get; set; } = int.MaxValue;
        public List<uint> MouseEvents { get; } = [];
        public List<(byte Key, bool Up)> KeyEvents { get; } = [];

        public IntPtr GetForegroundWindow() => Foreground;

        public IntPtr WindowFromPoint(int x, int y) => HitWindow;

        public IntPtr GetAncestor(IntPtr hwnd, uint flags) => hwnd;

        public void TryActivateWindow(Window window)
        {
            if (ActivationChangesForeground)
            {
                Foreground = UiTestSupport.GetWindowHandle(window);
            }
        }

        public bool GetCursorPos(out int x, out int y)
        {
            x = CursorX;
            y = CursorY;
            return true;
        }

        public bool SetCursorPos(int x, int y)
        {
            CursorX = Math.Min(x, CursorLimitX);
            CursorY = Math.Min(y, CursorLimitY);
            return true;
        }

        public void MouseEvent(uint flags) => MouseEvents.Add(flags);

        public void KeybdEvent(byte virtualKey, bool keyUp) => KeyEvents.Add((virtualKey, keyUp));
    }

    private static Window CreateTestWindow()
    {
        var window = new Window
        {
            Width = 200,
            Height = 120,
            Left = -2000,
            Top = -2000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStyle = WindowStyle.ToolWindow,
        };
        window.Show();
        UiTestSupport.PumpMs(20);
        return window;
    }

    private static void RunWithFake(Action<FakePlatform, Window> body)
    {
        UiTestSupport.CleanupAfterTest();
        var fake = new FakePlatform();
        UiTestSupport.Platform = fake;
        Window? window = null;
        try
        {
            window = CreateTestWindow();
            IntPtr hwnd = UiTestSupport.GetWindowHandle(window);
            fake.Foreground = hwnd;
            fake.HitWindow = hwnd;
            body(fake, window);
        }
        finally
        {
            UiTestSupport.CleanupAfterTest();
            UiTestSupport.ResetPlatformForTests();
            if (window is not null)
            {
                try { window.Close(); } catch { }
            }
        }
    }

    [Fact]
    public void StaTestHost_PropagatesOriginalFailureExceptionType()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            StaTestHost.Run(() => throw new InvalidOperationException("original failure")));
        Assert.Contains("original failure", ex.Message);
    }

    [Fact]
    public void InteractiveWindowGeometry_WindowOutsideVirtualScreen_ReportsBlockingReason()
    {
        StaTestHost.Run(() => RunWithFake((_, window) =>
        {
            string? reason = UiTestSupport.GetWindowBoundsFitFailure(window);
            Assert.NotNull(reason);
            Assert.Contains("bounds=(-2000.0,-2000.0", reason);
        }));
    }

    [Fact]
    public void RealInput_CursorDidNotReachTarget_FailsBeforeAnyInput()
    {
        StaTestHost.Run(() => RunWithFake((fake, window) =>
        {
            fake.CursorX = 11;
            fake.CursorY = 22;
            fake.CursorLimitX = 55;
            fake.CursorLimitY = 66;

            var ex = Assert.Throws<Xunit.Sdk.FailException>(() =>
                UiTestSupport.RealLeftClick(
                    window,
                    new Point(100, 80),
                    settleBeforeDownMs: 0,
                    holdMs: 0,
                    settleAfterUpMs: 0));

            Assert.Contains("cursor did not reach target", ex.Message);
            Assert.Empty(fake.MouseEvents);
            Assert.Empty(fake.KeyEvents);
            Assert.False(UiTestSupport.HasTrackedPressedInput);
            Assert.Equal(11, fake.CursorX);
            Assert.Equal(22, fake.CursorY);
        }));
    }

    [Fact]
    public void RealInput_ForegroundLost_FailsBeforeAnyInput()
    {
        StaTestHost.Run(() => RunWithFake((fake, window) =>
        {
            IntPtr foreign = new(0xDEAD);
            fake.Foreground = foreign;
            fake.ActivationChangesForeground = false;

            Assert.Throws<Xunit.Sdk.FailException>(() =>
                UiTestSupport.EnsureRealInputForeground(window, timeoutMs: 50));

            Assert.Empty(fake.MouseEvents);
            Assert.Empty(fake.KeyEvents);
            Assert.False(UiTestSupport.HasTrackedPressedInput);
        }));
    }

    [Fact]
    public void RealInput_ForeignWindowAtClickPoint_FailsWithoutSendingInput()
    {
        StaTestHost.Run(() => RunWithFake((fake, window) =>
        {
            IntPtr foreign = new(0xBEEF);
            fake.HitWindow = foreign;
            fake.CursorX = 10;
            fake.CursorY = 20;

            Assert.Throws<Xunit.Sdk.FailException>(() =>
                UiTestSupport.RealLeftClick(
                    window,
                    new Point(50, 60),
                    settleBeforeDownMs: 0,
                    holdMs: 0,
                    settleAfterUpMs: 0));

            Assert.Empty(fake.MouseEvents);
            Assert.False(UiTestSupport.HasTrackedPressedInput);
            Assert.Equal(10, fake.CursorX);
            Assert.Equal(20, fake.CursorY);
        }));
    }

    [Fact]
    public void RealInput_ExceptionBetweenDownAndUp_ReleasesOnlyPressedButtonAndRestoresCursor()
    {
        StaTestHost.Run(() => RunWithFake((fake, window) =>
        {
            fake.CursorX = 11;
            fake.CursorY = 22;

            Assert.Throws<InvalidOperationException>(() =>
                UiTestSupport.RealLeftClick(
                    window,
                    new Point(70, 80),
                    settleBeforeDownMs: 0,
                    holdMs: 0,
                    settleAfterUpMs: 0,
                    whileHeld: () => throw new InvalidOperationException("boom")));

            Assert.Equal([MouseLeftDown, MouseLeftUp], fake.MouseEvents);
            Assert.Empty(fake.KeyEvents);
            Assert.False(UiTestSupport.HasTrackedPressedInput);
            Assert.Equal(11, fake.CursorX);
            Assert.Equal(22, fake.CursorY);

            // Cleanup after the failed test must not emit any unconditional input.
            UiTestSupport.CleanupAfterTest();
            UiTestSupport.CleanupAfterTest();
            Assert.Equal([MouseLeftDown, MouseLeftUp], fake.MouseEvents);
            Assert.Empty(fake.KeyEvents);
        }));
    }

    [Fact]
    public void CleanupAfterTest_ReleasesOnlyTrackedPressedInput_AndIsIdempotentWhenEmpty()
    {
        StaTestHost.Run(() => RunWithFake((fake, window) =>
        {
            UiTestSupport.CleanupAfterTest();
            Assert.Empty(fake.MouseEvents);
            Assert.Empty(fake.KeyEvents);

            UiTestSupport.MouseDown(window, new Point(30, 40), popup: null, RealMouseButton.Left);
            UiTestSupport.KeyDown(window, 0x20);
            Assert.True(UiTestSupport.HasTrackedPressedInput);
            Assert.Equal([MouseLeftDown], fake.MouseEvents);
            Assert.Equal([(0x20, false)], fake.KeyEvents);

            UiTestSupport.CleanupAfterTest();
            Assert.Equal([MouseLeftDown, MouseLeftUp], fake.MouseEvents);
            Assert.Equal([(0x20, false), (0x20, true)], fake.KeyEvents);
            Assert.False(UiTestSupport.HasTrackedPressedInput);

            UiTestSupport.CleanupAfterTest();
            Assert.Equal(2, fake.MouseEvents.Count);
            Assert.Equal(2, fake.KeyEvents.Count);

            // Correct Win32 flags for the right button (regression for the old
            // 0x0008-as-RIGHTUP mistake: 0x0008 is RIGHTDOWN, 0x0010 is RIGHTUP).
            UiTestSupport.MouseDown(window, new Point(30, 40), popup: null, RealMouseButton.Right);
            UiTestSupport.CleanupAfterTest();
            Assert.Equal([0x0008u, 0x0010u], fake.MouseEvents.Skip(2).ToArray());
            Assert.False(UiTestSupport.HasTrackedPressedInput);
        }));
    }
}
