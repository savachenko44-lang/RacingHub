using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace RacingHub.App.Tests;

internal enum RealMouseButton
{
    Left,
    Right,
}

/// <summary>
/// Platform boundary for real OS input used only by the mandatory real-OS UI
/// tests. Production code never calls this; tests can replace the platform
/// with a deterministic fake to verify the safety rules without sending input.
/// </summary>
internal interface IRealInputPlatform
{
    IntPtr GetForegroundWindow();
    IntPtr WindowFromPoint(int x, int y);
    IntPtr GetAncestor(IntPtr hwnd, uint flags);
    void TryActivateWindow(Window window);
    bool GetCursorPos(out int x, out int y);
    bool SetCursorPos(int x, int y);
    void MouseEvent(uint flags);
    void KeybdEvent(byte virtualKey, bool keyUp);
}

internal sealed class Win32RealInputPlatform : IRealInputPlatform
{
    private const uint GaRoot = 2;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint KeyEventKeyUp = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow", ExactSpelling = true)]
    private static extern IntPtr GetForegroundWindowNative();

    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow", ExactSpelling = true)]
    private static extern bool SetForegroundWindowNative(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "WindowFromPoint", ExactSpelling = true)]
    private static extern IntPtr WindowFromPointNative(POINT point);

    [DllImport("user32.dll", EntryPoint = "GetAncestor", ExactSpelling = true)]
    private static extern IntPtr GetAncestorNative(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetCursorPos", ExactSpelling = true)]
    private static extern bool GetCursorPosNative(out POINT point);

    [DllImport("user32.dll", EntryPoint = "SetCursorPos", ExactSpelling = true)]
    private static extern bool SetCursorPosNative(int x, int y);

    [DllImport("user32.dll", EntryPoint = "mouse_event", ExactSpelling = true)]
    private static extern void MouseEventNative(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);

    [DllImport("user32.dll", EntryPoint = "keybd_event", ExactSpelling = true)]
    private static extern void KeybdEventNative(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);

    public IntPtr GetForegroundWindow() => GetForegroundWindowNative();

    public IntPtr WindowFromPoint(int x, int y)
        => WindowFromPointNative(new POINT { X = x, Y = y });

    public IntPtr GetAncestor(IntPtr hwnd, uint flags) => GetAncestorNative(hwnd, flags);

    public void TryActivateWindow(Window window)
    {
        window.Activate();
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            _ = SetForegroundWindowNative(hwnd);
        }
    }

    public bool GetCursorPos(out int x, out int y)
    {
        if (GetCursorPosNative(out POINT point))
        {
            x = point.X;
            y = point.Y;
            return true;
        }

        x = 0;
        y = 0;
        return false;
    }

    public bool SetCursorPos(int x, int y) => SetCursorPosNative(x, y);

    public void MouseEvent(uint flags) => MouseEventNative(flags, 0, 0, 0, UIntPtr.Zero);

    public void KeybdEvent(byte virtualKey, bool keyUp)
        => KeybdEventNative(virtualKey, 0, keyUp ? KeyEventKeyUp : 0, UIntPtr.Zero);

    internal static uint DownFlag(RealMouseButton button)
        => button == RealMouseButton.Left ? MouseLeftDown : MouseRightDown;

    internal static uint UpFlag(RealMouseButton button)
        => button == RealMouseButton.Left ? MouseLeftUp : MouseRightUp;

    internal static uint LeftDownFlag => MouseLeftDown;

    internal static uint LeftUpFlag => MouseLeftUp;

    internal static uint RightDownFlag => MouseRightDown;

    internal static uint RightUpFlag => MouseRightUp;
}

/// <summary>
/// E9 shared UI-test helpers: bounded state pumping, WPF focus helpers and the
/// single centralized path for real OS input. Real input is allowed only when
/// the target window is foreground and the screen point belongs to the target
/// window (or an explicitly allowed open Popup). Pressed mouse buttons/keys
/// are tracked, released only when this helper pressed them, and never cleaned
/// up with unconditional global input events.
/// </summary>
internal static class UiTestSupport
{
    private const uint GaRoot = 2;
    private static readonly object InputGate = new();
    private static readonly HashSet<RealMouseButton> PressedMouseButtons = [];
    private static readonly HashSet<byte> PressedKeys = [];

    internal static IRealInputPlatform Platform { get; set; } = new Win32RealInputPlatform();

    internal static void ResetPlatformForTests() => Platform = new Win32RealInputPlatform();

    internal static void PumpMs(int ms)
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

    internal static bool PumpUntil(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        if (condition())
        {
            return true;
        }

        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(20),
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
        bool ok = condition();
        if (!ok)
        {
            Assert.Fail($"timed out waiting for: {what}");
        }

        return ok;
    }

    internal static void EnsureWindowActiveForWpf(Window window, int timeoutMs = 4000)
    {
        if (!window.IsVisible)
        {
            window.Show();
        }

        if (!window.IsActive)
        {
            window.Activate();
        }

        Assert.True(PumpUntil(() => window.IsVisible && window.IsActive,
                $"WPF window to become active (active={window.IsActive})",
                timeoutMs),
            $"WPF window did not become active (active={window.IsActive})");
    }

    internal static IntPtr GetWindowHandle(Window window) => new WindowInteropHelper(window).Handle;

    internal static IntPtr GetPopupWindowHandle(Popup? popup)
    {
        if (popup is not { IsOpen: true, Child: Visual child })
        {
            return IntPtr.Zero;
        }

        return PresentationSource.FromVisual(child) is HwndSource source
            ? source.Handle
            : IntPtr.Zero;
    }

    /// <summary>Real input is permitted only on an interactive desktop with a
    /// visible test window that owns the foreground window.</summary>
    internal static void EnsureRealInputForeground(Window window, int timeoutMs = 4000)
    {
        if (!Environment.UserInteractive)
        {
            Assert.Skip("Real-input UI test skipped: non-interactive desktop session.");
        }

        Assert.True(window.IsVisible, "Real-input target window must be visible.");
        IntPtr hwnd = GetWindowHandle(window);
        Assert.NotEqual(IntPtr.Zero, hwnd);

        if (Platform.GetForegroundWindow() == IntPtr.Zero)
        {
            Assert.Skip("Real-input UI test skipped: the desktop has no foreground window (locked or non-interactive session).");
        }

        if (Platform.GetForegroundWindow() != hwnd)
        {
            Platform.TryActivateWindow(window);
        }

        Assert.True(
            PumpUntil(
                () => Platform.GetForegroundWindow() == hwnd,
                $"window hwnd=0x{hwnd.ToInt64():X} to become foreground (foreground=0x{Platform.GetForegroundWindow().ToInt64():X})",
                timeoutMs),
            $"window did not become foreground (window hwnd=0x{hwnd.ToInt64():X}, " +
            $"foreground=0x{Platform.GetForegroundWindow().ToInt64():X})");
    }

    /// <summary>Checks immediately before real input that the target point is
    /// not covered by another window/dialog. The root window under the point
    /// must be the test window itself or its explicitly allowed open Popup.</summary>
    internal static void EnsureClickTarget(Window window, Point screenPoint, Popup? popup = null)
    {
        IntPtr hwnd = GetWindowHandle(window);
        Assert.NotEqual(IntPtr.Zero, hwnd);

        IntPtr foreground = Platform.GetForegroundWindow();
        Assert.True(foreground == hwnd,
            $"Real-input blocked: foreground hwnd=0x{foreground.ToInt64():X} is not target hwnd=0x{hwnd.ToInt64():X}.");

        int x = (int)Math.Round(screenPoint.X);
        int y = (int)Math.Round(screenPoint.Y);
        IntPtr raw = Platform.WindowFromPoint(x, y);
        IntPtr root = raw == IntPtr.Zero ? IntPtr.Zero : Platform.GetAncestor(raw, GaRoot);
        IntPtr popupHwnd = GetPopupWindowHandle(popup);
        bool allowed = root != IntPtr.Zero
            && (root == hwnd || (popupHwnd != IntPtr.Zero && root == popupHwnd));
        Assert.True(allowed,
            $"Real-input blocked: screen point ({x},{y}) belongs to hwnd=0x{root.ToInt64():X} " +
            $"(raw=0x{raw.ToInt64():X}), expected window hwnd=0x{hwnd.ToInt64():X}" +
            (popupHwnd != IntPtr.Zero ? $" or popup hwnd=0x{popupHwnd.ToInt64():X}." : "."));
    }

    internal static void MouseDown(Window window, Point screenPoint, Popup? popup, RealMouseButton button)
    {
        EnsureRealInputForeground(window);
        EnsureClickTarget(window, screenPoint, popup);
        lock (InputGate)
        {
            Assert.False(PressedMouseButtons.Contains(button),
                $"Mouse button {button} is already pressed by the test input helper.");
        }

        Platform.MouseEvent(Win32RealInputPlatform.DownFlag(button));
        lock (InputGate)
        {
            PressedMouseButtons.Add(button);
        }
    }

    internal static void MouseUp(RealMouseButton button)
    {
        bool wasPressed;
        lock (InputGate)
        {
            wasPressed = PressedMouseButtons.Remove(button);
        }

        if (wasPressed)
        {
            Platform.MouseEvent(Win32RealInputPlatform.UpFlag(button));
        }
    }

    internal static void KeyDown(Window window, byte virtualKey)
    {
        EnsureRealInputForeground(window);
        lock (InputGate)
        {
            Assert.False(PressedKeys.Contains(virtualKey),
                $"Virtual key 0x{virtualKey:X2} is already pressed by the test input helper.");
        }

        Platform.KeybdEvent(virtualKey, keyUp: false);
        lock (InputGate)
        {
            PressedKeys.Add(virtualKey);
        }
    }

    internal static void KeyUp(byte virtualKey)
    {
        bool wasPressed;
        lock (InputGate)
        {
            wasPressed = PressedKeys.Remove(virtualKey);
        }

        if (wasPressed)
        {
            Platform.KeybdEvent(virtualKey, keyUp: true);
        }
    }

    internal static void RealLeftClick(
        Window window,
        Point screenPoint,
        int settleBeforeDownMs = 60,
        int holdMs = 40,
        int settleAfterUpMs = 40,
        Popup? popup = null,
        Action? whileHeld = null)
    {
        EnsureRealInputForeground(window);
        bool hasPreviousCursor = Platform.GetCursorPos(out int previousX, out int previousY);
        bool cursorMoved = false;
        try
        {
            int x = (int)Math.Round(screenPoint.X);
            int y = (int)Math.Round(screenPoint.Y);
            Assert.True(Platform.SetCursorPos(x, y), "SetCursorPos failed.");
            cursorMoved = true;
            if (settleBeforeDownMs > 0)
            {
                PumpMs(settleBeforeDownMs);
            }

            MouseDown(window, new Point(x, y), popup, RealMouseButton.Left);
            if (holdMs > 0)
            {
                PumpMs(holdMs);
            }

            whileHeld?.Invoke();

            // Validate before the normal Up as well; finally below still
            // releases a pressed button if this check fails.
            EnsureRealInputForeground(window);
            EnsureClickTarget(window, new Point(x, y), popup);
            MouseUp(RealMouseButton.Left);
            if (settleAfterUpMs > 0)
            {
                PumpMs(settleAfterUpMs);
            }
        }
        finally
        {
            SafeMouseUp(RealMouseButton.Left);
            if (cursorMoved && hasPreviousCursor)
            {
                try { _ = Platform.SetCursorPos(previousX, previousY); } catch { }
            }
        }
    }

    internal static void RealClickWithHold(
        Window window,
        Point screenPoint,
        int holdMs,
        Action? whileHeld = null,
        Popup? popup = null,
        int settleAfterUpMs = 80)
        => RealLeftClick(
            window,
            screenPoint,
            settleBeforeDownMs: 60,
            holdMs: holdMs,
            settleAfterUpMs: settleAfterUpMs,
            popup: popup,
            whileHeld: whileHeld);

    internal static void RealDrag(Window window, Point fromScreen, Point toScreen, Popup? popup = null)
    {
        EnsureRealInputForeground(window);
        bool hasPreviousCursor = Platform.GetCursorPos(out int previousX, out int previousY);
        bool cursorMoved = false;
        try
        {
            int fromX = (int)Math.Round(fromScreen.X);
            int fromY = (int)Math.Round(fromScreen.Y);
            Assert.True(Platform.SetCursorPos(fromX, fromY), "SetCursorPos failed.");
            cursorMoved = true;
            PumpMs(60);
            MouseDown(window, new Point(fromX, fromY), popup, RealMouseButton.Left);
            PumpMs(60);

            int toX = (int)Math.Round(toScreen.X);
            int toY = (int)Math.Round(toScreen.Y);
            Assert.True(Platform.SetCursorPos(toX, toY), "SetCursorPos failed.");
            PumpMs(100);
            EnsureRealInputForeground(window);
            EnsureClickTarget(window, new Point(toX, toY), popup);
            MouseUp(RealMouseButton.Left);
            PumpMs(80);
        }
        finally
        {
            SafeMouseUp(RealMouseButton.Left);
            if (cursorMoved && hasPreviousCursor)
            {
                try { _ = Platform.SetCursorPos(previousX, previousY); } catch { }
            }
        }
    }

    internal static void RealKey(Window window, byte virtualKey, int holdMs = 50, int settleAfterUpMs = 150)
    {
        bool pressedByThisCall = false;
        try
        {
            EnsureRealInputForeground(window);
            KeyDown(window, virtualKey);
            pressedByThisCall = true;
            if (holdMs > 0)
            {
                PumpMs(holdMs);
            }

            // Validate before the normal Up; finally still releases the key.
            EnsureRealInputForeground(window);
        }
        finally
        {
            if (pressedByThisCall)
            {
                SafeKeyUp(virtualKey);
            }
        }

        if (settleAfterUpMs > 0)
        {
            PumpMs(settleAfterUpMs);
        }
    }

    /// <summary>Called by StaTestHost after every WPF job (including failed
    /// tests). Releases only input tracked as pressed by this helper and clears
    /// WPF capture/focus; it never sends unconditional global input events.</summary>
    internal static void CleanupAfterTest()
    {
        ReleaseTrackedInput();
        try { Mouse.Capture(null); } catch { }
        try { Keyboard.ClearFocus(); } catch { }
    }

    internal static bool HasTrackedPressedInput
    {
        get
        {
            lock (InputGate)
            {
                return PressedMouseButtons.Count > 0 || PressedKeys.Count > 0;
            }
        }
    }

    private static void ReleaseTrackedInput()
    {
        RealMouseButton[] buttons;
        byte[] keys;
        lock (InputGate)
        {
            buttons = [.. PressedMouseButtons];
            keys = [.. PressedKeys];
            PressedMouseButtons.Clear();
            PressedKeys.Clear();
        }

        foreach (RealMouseButton button in buttons)
        {
            try { Platform.MouseEvent(Win32RealInputPlatform.UpFlag(button)); } catch { }
        }

        foreach (byte key in keys)
        {
            try { Platform.KeybdEvent(key, keyUp: true); } catch { }
        }
    }

    private static void SafeMouseUp(RealMouseButton button)
    {
        try { MouseUp(button); } catch { }
    }

    private static void SafeKeyUp(byte virtualKey)
    {
        try { KeyUp(virtualKey); } catch { }
    }
}
