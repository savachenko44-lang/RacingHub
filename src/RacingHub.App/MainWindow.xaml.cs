using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using RacingHub.App.Settings;

namespace RacingHub.App;

/// <summary>E8.1 shell window: WindowChrome header, fixed menu, footer save area.</summary>
public partial class MainWindow : Window
{
    private const int WM_GETMINMAXINFO = 0x0024;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    public MainWindow()
    {
        InitializeComponent();
        StateChanged += (_, _) =>
        {
            UpdateMaximizeGlyph();
            UpdateMaximizedInset();
        };
        Loaded += (_, _) =>
        {
            UpdateMaximizeGlyph();
            UpdateMaximizedInset();
            PushWindowSize();
        };
        SizeChanged += (_, _) => PushWindowSize();
        // Install a window-procedure subclass before first placement. It runs ahead
        // of WPF's HwndSource/WindowChrome handlers, which otherwise rewrite the
        // maximized rect to extend past the work area (hiding the footer's padding
        // under the taskbar). Returning our MINMAXINFO without calling the next
        // procedure makes DWM place the maximized window exactly on the work area.
        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            _subclassProc = SubclassWndProc;
            _prevProc = SetWindowLongPtr(hwnd, GWLP_WNDPROC, _subclassProc);
        };
    }

    /// <summary>
    /// A maximized WindowChrome window (GlassFrameThickness=0, so client == window)
    /// is extended by DWM past the maximized rect on every side by the sizing frame
    /// (measured: 8 px), hiding the footer's bottom padding under the taskbar.
    /// WM_GETMINMAXINFO therefore pins the maximized rect to the monitor work area
    /// exactly; the subclass below runs ahead of WindowChrome's own handler, whose
    /// extension past the work area would otherwise hide the footer's bottom
    /// padding under the taskbar.
    /// </summary>
    private const int GWLP_WNDPROC = -4;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    private WndProcDelegate? _subclassProc;
    private IntPtr _prevProc;

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int index, WndProcDelegate newProc);

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int index, WndProcDelegate newProc) =>
        SetWindowLongPtr64(hWnd, index, newProc);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(IntPtr prevProc, IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    private IntPtr SubclassWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg != WM_GETMINMAXINFO)
        {
            return CallWindowProc(_prevProc, hwnd, msg, wParam, lParam);
        }

        var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref monitorInfo))
        {
            int workWidth = monitorInfo.Work.Right - monitorInfo.Work.Left;
            int workHeight = monitorInfo.Work.Bottom - monitorInfo.Work.Top;
            info.MaxSize = new PointInt(workWidth, workHeight);
            info.MaxTrackSize = new PointInt(workWidth, workHeight);
            // Swallowing GETMINMAXINFO also replaces the default min-track handling:
            // pin it to MinWidth/MinHeight converted from DIP to physical pixels.
            double dpiScale = GetDpiForWindow(hwnd) / 96.0;
            info.MinTrackSize = new PointInt(
                (int)Math.Ceiling(MinWidth * dpiScale),
                (int)Math.Ceiling(MinHeight * dpiScale));
            info.MaxPosition = new PointInt(
                monitorInfo.Work.Left - monitorInfo.Monitor.Left,
                monitorInfo.Work.Top - monitorInfo.Monitor.Top);
            Marshal.StructureToPtr(info, lParam, false);
        }

        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct PointInt
    {
        public int X;
        public int Y;

        public PointInt(int x, int y)
        {
            X = x;
            Y = y;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectInt
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public PointInt Reserved;
        public PointInt MaxSize;
        public PointInt MaxPosition;
        public PointInt MinTrackSize;
        public PointInt MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public RectInt Monitor;
        public RectInt Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo info);

    /// <summary>
    /// First launch (no usable saved placement): 1280×720 DIP normal window centered in the
    /// primary work area. Otherwise restores saved bounds clamped to the virtual screen
    /// (WPF values are DIP, so per-monitor DPI is handled by the platform) and the
    /// saved maximized state. Minimum size 1280×720 is enforced by MinWidth/MinHeight.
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
            var p = AppSettingsStore.ComputeFirstLaunchPlacement(work.Left, work.Top, work.Width, work.Height);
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

    public void CaptureWindowSettings(AppSettings settings)
    {
        settings.WindowMaximized = WindowState == WindowState.Maximized;
        settings.HasWindowPlacement = true;
        if (WindowState == WindowState.Normal)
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

    /// <summary>
    /// DWM extends a maximized WindowChrome window past the work area on every side
    /// by the sizing frame extension (measured: ResizeBorderThickness + 2 DIP = 8 DIP;
    /// verified with GetWindowRect / DWM extended frame bounds / client rect, all
    /// reporting an 8 DIP overflow past the work area). With GlassFrameThickness=0 the
    /// client area extends with the window, hiding the footer's bottom 8 DIP under
    /// the taskbar. Insetting the root layout by exactly that measured extension only
    /// while maximized makes the visible client area coincide with the work area;
    /// footer (48 DIP), button (32 DIP) and their layout pads (8 DIP) are unchanged,
    /// and restored windows have no inset.
    /// </summary>
    private void UpdateMaximizedInset()
    {
        double ext = (WindowChrome.GetWindowChrome(this)?.ResizeBorderThickness.Left ?? 6) + 2;
        RootGrid.Margin = WindowState == WindowState.Maximized
            ? new Thickness(ext)
            : new Thickness(0);
    }

    /// <summary>Feeds the current window size (DIP) into the adaptive design tokens.</summary>
    private void PushWindowSize()
    {
        if (DataContext is RacingHub.App.ViewModels.MainViewModel vm)
        {
            vm.WindowWidth = ActualWidth;
            vm.WindowHeight = ActualHeight;
        }
    }

    private void UpdateMaximizeGlyph()
    {
        string key = WindowState == WindowState.Maximized
            ? "CaptionRestoreGeometry"
            : "CaptionMaximizeGeometry";
        if (TryFindResource(key) is StreamGeometry geometry)
        {
            MaximizeGlyph.Data = geometry;
        }

        if (DataContext is RacingHub.App.ViewModels.MainViewModel vm)
        {
            System.Windows.Automation.AutomationProperties.SetName(
                MaximizeRestoreButton,
                WindowState == WindowState.Maximized ? vm.CaptionRestoreText : vm.CaptionMaximizeText);
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeRestore_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
