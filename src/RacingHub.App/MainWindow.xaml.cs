using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using RacingHub.App.Settings;

namespace RacingHub.App;

/// <summary>E8.1 shell window: standard system frame, fixed menu, footer save area.</summary>
public partial class MainWindow : Window
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;
    private const double DesignMinClientWidth = 1280;
    private const double DesignMinClientHeight = 720;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;

    public MainWindow()
    {
        InitializeComponent();
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized)
            {
                _stateBeforeMinimize = WindowState;
            }
            else
            {
                CancelWheelCenterCaptureForLifecycle();
            }

            PushWindowState();
        };
        Deactivated += OnWindowDeactivated;
        Loaded += (_, _) =>
        {
            ApplyEffectiveMinimumSize();
            PushWindowSize();
            PushWindowState();
        };
        DpiChanged += (_, _) => ApplyEffectiveMinimumSize();
        // E15.2: Hide() (tray) must feed the same E10 gate as minimizing.
        // E21.3 D-10: deactivation, minimization and hiding cancel an active
        // assignment capture; already assigned global hotkeys keep working.
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                CancelWheelCenterCaptureForLifecycle();
            }

            PushWindowState();
        };
        RootGrid.SizeChanged += (_, _) => PushWindowSize();
        SourceInitialized += (_, _) => ApplyDwmChrome(new WindowInteropHelper(this).Handle);
        ApplyEffectiveMinimumSize();
    }

    // E15.2 D2 fix: last non-minimized state, so minimize-to-tray keeps a
    // maximized window maximized across capture and restore.
    private WindowState _stateBeforeMinimize = WindowState.Normal;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern bool AdjustWindowRectExForDpi(
        ref RECT rect, uint style, bool menu, uint exStyle, uint dpi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>Sets MinWidth/MinHeight to the outer window size that yields the
    /// designed 1280x720 DIP client area with the current native frame/DPI.</summary>
    private void ApplyEffectiveMinimumSize()
    {
        IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
        uint dpi = GetDpiForWindow(hwnd);
        double scale = dpi / 96.0;
        uint style = unchecked((uint)GetWindowLong(hwnd, GWL_STYLE));
        uint exStyle = unchecked((uint)GetWindowLong(hwnd, GWL_EXSTYLE));
        var rect = new RECT
        {
            Left = 0,
            Top = 0,
            Right = (int)Math.Round(DesignMinClientWidth * scale),
            Bottom = (int)Math.Round(DesignMinClientHeight * scale),
        };

        if (AdjustWindowRectExForDpi(ref rect, style, false, exStyle, dpi))
        {
            MinWidth = (rect.Right - rect.Left) / scale;
            MinHeight = (rect.Bottom - rect.Top) / scale;
        }
        else
        {
            MinWidth = DesignMinClientWidth;
            MinHeight = DesignMinClientHeight;
        }

        if (IsLoaded && WindowState == WindowState.Normal)
        {
            if (Width < MinWidth) Width = MinWidth;
            if (Height < MinHeight) Height = MinHeight;
        }
    }

    /// <summary>Applies the Racing Hub dark palette to the standard system
    /// title bar and border through documented DWM attributes (ignored where
    /// the OS does not support a given attribute).</summary>
    private static void ApplyDwmChrome(IntPtr hwnd)
    {
        // High Contrast keeps the system caption/border colours untouched.
        if (SystemParameters.HighContrast)
        {
            return;
        }

        int dark = 1;
        if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int)) != 0)
        {
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref dark, sizeof(int));
        }

        // COLORREF 0x00BBGGRR matching the 0.5.0 dark palette.
        int caption = 0x000C0907; // HeaderBrush #07090C
        int border = 0x00241E1B;  // GridBrush #1B1E24
        int text = 0x00F5F2F0;    // TextBrush #F0F2F5
        DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref text, sizeof(int));
    }

    /// <summary>
    /// First launch (no usable saved placement): normal window centered on the primary
    /// work area with the effective minimum outer size that yields a 1280×720 DIP client.
    /// Otherwise restores saved bounds clamped to the virtual screen (WPF values are DIP,
    /// so per-monitor DPI is handled by the platform) and the saved maximized state.
    /// Minimum client size 1280×720 DIP is enforced via effective MinWidth/MinHeight.
    /// </summary>
    public void ApplyWindowSettings(AppSettings settings)
    {
        if (!AppSettingsStore.IsPlacementUsable(
                settings,
                SystemParameters.VirtualScreenLeft,
                SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth,
                SystemParameters.VirtualScreenHeight))
        {
            var work = SystemParameters.WorkArea;
            var p = AppSettingsStore.ComputeFirstLaunchPlacement(
                work.Left, work.Top, work.Width, work.Height, MinWidth, MinHeight);
            WindowState = WindowState.Normal;
            Left = p.Left;
            Top = p.Top;
            Width = p.Width;
            Height = p.Height;
            return;
        }

        var clamped = AppSettingsStore.ClampPlacement(
            settings.WindowLeft!.Value, settings.WindowTop!.Value,
            settings.WindowWidth!.Value, settings.WindowHeight!.Value,
            SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight,
            MinWidth, MinHeight);
        WindowState = WindowState.Normal;
        Left = clamped.Left;
        Top = clamped.Top;
        Width = clamped.Width;
        Height = clamped.Height;
        if (settings.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    /// <summary>E15.2 D2: restores the pre-minimize state (Normal or
    /// Maximized) instead of always landing in Normal.</summary>
    public void RestoreFromMinimizedState()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = _stateBeforeMinimize;
        }
    }

    public void CaptureWindowSettings(AppSettings settings)
    {
        // E15.2 D2: a minimized-from-maximized window still counts maximized.
        WindowState effectiveState = WindowState == WindowState.Minimized
            ? _stateBeforeMinimize
            : WindowState;
        settings.WindowMaximized = effectiveState == WindowState.Maximized;
        settings.HasWindowPlacement = true;
        if (effectiveState == WindowState.Normal)
        {
            settings.WindowLeft = Left;
            settings.WindowTop = Top;
            settings.WindowWidth = Width;
            settings.WindowHeight = Height;
        }
        else if (RestoreBounds.Width > 0 && RestoreBounds.Height > 0)
        {
            settings.WindowLeft = RestoreBounds.Left;
            settings.WindowTop = RestoreBounds.Top;
            settings.WindowWidth = RestoreBounds.Width;
            settings.WindowHeight = RestoreBounds.Height;
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e) => CancelWheelCenterCaptureForLifecycle();

    internal void CancelWheelCenterCaptureForLifecycle()
    {
        if (DataContext is RacingHub.App.ViewModels.MainViewModel vm)
        {
            vm.Settings.CancelWheelCenterCapture();
        }
    }

    /// <summary>E10 П-3 / E15.2: feeds the minimized-or-hidden state into the view
    /// model so the live telemetry tick skips visual work while the window is
    /// minimized or hidden in the tray; background reception continues.</summary>
    private void PushWindowState()
    {
        if (DataContext is RacingHub.App.ViewModels.MainViewModel vm)
        {
            vm.SetWindowMinimized(WindowState == WindowState.Minimized || !IsVisible);
        }
    }

    /// <summary>Feeds the current window size (DIP) into the adaptive design tokens.</summary>
    private void PushWindowSize()
    {
        if (DataContext is RacingHub.App.ViewModels.MainViewModel vm)
        {
            // Adaptive tokens follow the actual client area, not the outer
            // window dimensions (which include the system frame/title bar).
            vm.WindowWidth = RootGrid.ActualWidth;
            vm.WindowHeight = RootGrid.ActualHeight;
        }
    }
}
