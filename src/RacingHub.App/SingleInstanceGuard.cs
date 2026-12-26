using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RacingHub.App;

/// <summary>
/// Fix5-fix1: detects an already-running Racing Hub window (any build,
/// including pre-guard fix4/fix5 binaries that do not take the mutex),
/// activates it and reports "existing instance found" so this process can
/// exit before creating any window or HID session.
/// </summary>
public static class ExistingInstanceFinder
{
    private const int SwShow = 5;
    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public static bool TryActivateExisting()
    {
        try
        {
            int self = Environment.ProcessId;
            foreach (Process process in Process.GetProcessesByName("RacingHub"))
            {
                using (process)
                {
                    if (process.Id == self)
                    {
                        continue;
                    }
                    IntPtr handle;
                    string? title;
                    try
                    {
                        handle = process.MainWindowHandle;
                        title = process.MainWindowTitle;
                    }
                    catch (InvalidOperationException)
                    {
                        continue; // exited between enumeration and query
                    }
                    if (handle == IntPtr.Zero
                        || !IsRacingHubWindowTitle(title))
                    {
                        continue;
                    }
                    // E15.2: a window hidden in the tray needs SW_SHOW;
                    // SW_RESTORE alone does not make a hidden window visible.
                    // D1 fix: hidden+minimized (minimize-to-tray) additionally
                    // needs SW_RESTORE, otherwise it reappears minimized.
                    ShowWindow(handle, IsWindowVisible(handle) ? SwRestore : SwShow);
                    if (IsIconic(handle))
                    {
                        ShowWindow(handle, SwRestore);
                    }
                    SetForegroundWindow(handle);
                    return true;
                }
            }
        }
        catch (Exception)
        {
            // Best-effort guard only; the named mutex below is the primary lock.
        }
        return false;
    }

    /// <summary>
    /// E10: the displayed product name is FFBeast Racing Hub; accept the legacy
    /// Racing Hub title as well so older running builds can still be activated.
    /// </summary>
    internal static bool IsRacingHubWindowTitle(string? title) =>
        string.Equals(title, "FFBeast Racing Hub", StringComparison.Ordinal)
        || string.Equals(title, "Racing Hub", StringComparison.Ordinal);
}

/// <summary>
/// Fix5-fix1: process-wide single instance for Racing Hub, shared by every
/// guard build (fix5-fix1 and later, published test folders included) through
/// fixed named-object names in the current session. The first instance owns a
/// named mutex; a later launch signals the activation event and exits without
/// creating a window or a HID session, so two guard instances can never drive
/// one base concurrently. (A pre-guard binary
/// launched second cannot be stopped by anything — it has no guard code;
/// <see cref="ExistingInstanceFinder"/> covers the reverse order.)
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string MutexName = "Local\\RacingHub-SingleInstance";
    public const string ActivateEventName = "Local\\RacingHub-SingleInstance-Activate";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activateEvent;
    private readonly ManualResetEventSlim _disposed = new(false);
    private bool _isDisposed;

    private SingleInstanceGuard(Mutex mutex, EventWaitHandle activateEvent)
    {
        _mutex = mutex;
        _activateEvent = activateEvent;
    }

    /// <summary>True when this process became the single instance.</summary>
    public static bool TryAcquire(out SingleInstanceGuard? guard) =>
        TryAcquire(MutexName, ActivateEventName, out guard);

    public static bool TryAcquire(string mutexName, string eventName, out SingleInstanceGuard? guard)
    {
        guard = null;
        var mutex = new Mutex(false, mutexName, out _);
        bool acquired;
        try
        {
            acquired = mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            // Previous owner died without releasing: the mutex is ours now.
            acquired = true;
        }
        if (!acquired)
        {
            mutex.Dispose();
            return false;
        }
        var activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName, out _);
        guard = new SingleInstanceGuard(mutex, activateEvent);
        return true;
    }

    /// <summary>Asks the running instance (if any) to activate its window.</summary>
    public static void SignalExisting() => SignalExisting(ActivateEventName);

    public static void SignalExisting(string eventName)
    {
        try
        {
            using var existing = EventWaitHandle.OpenExisting(eventName);
            existing.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // No listener instance; nothing to activate.
        }
    }

    /// <summary>Raises <paramref name="onSignal"/> on a background thread per activation.</summary>
    public void Listen(Action onSignal)
    {
        var thread = new Thread(() =>
        {
            while (!_disposed.IsSet)
            {
                bool signaled;
                try
                {
                    signaled = _activateEvent.WaitOne(250);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                if (signaled && !_disposed.IsSet)
                {
                    try { onSignal(); } catch { /* activation is best-effort */ }
                }
            }
        })
        {
            IsBackground = true,
            Name = "SingleInstanceListener",
        };
        thread.Start();
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }
        _isDisposed = true;
        _disposed.Set();
        // ReleaseMutex must run on the owning thread (the app's UI thread in
        // production); from any other thread it refuses — the OS releases the
        // mutex on process exit regardless.
        try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
        _mutex.Dispose();
        _activateEvent.Dispose();
        _disposed.Dispose();
    }
}
