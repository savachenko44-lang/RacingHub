using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace RacingHub.App;

/// <summary>
/// Production process-path source for <see cref="GameProcessWatcher"/>
/// (E18.1): enumerates processes by candidate file name (cheap prefilter),
/// then resolves the full image path only for name matches via
/// <c>QueryFullProcessImageName</c> with <c>PROCESS_QUERY_LIMITED_INFORMATION</c>
/// — sufficient from the non-elevated (asInvoker) app, unlike MainModule
/// which needs VM_READ and fails on elevated/other-bitness processes.
/// No fallback to name-only matching: an unresolvable process is skipped
/// (fail-closed). Returns one entry per resolved process instance.
/// </summary>
internal static class WindowsProcessPathSource
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    public static IReadOnlyList<string> Snapshot(IReadOnlyCollection<string> candidateNames)
    {
        var paths = new List<string>();
        foreach (string name in candidateNames)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(name);
            }
            catch (Exception)
            {
                continue;
            }

            foreach (Process process in processes)
            {
                try
                {
                    if (TryGetFullImagePath(process.Id, out string? path) && path is not null)
                    {
                        paths.Add(path);
                    }
                }
                catch (Exception)
                {
                    // Process exited (or became inaccessible) between
                    // enumeration and resolution: skip this candidate.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        return paths;
    }

    private static bool TryGetFullImagePath(int pid, out string? path)
    {
        path = null;
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var buffer = new StringBuilder(1024);
            uint size = (uint)buffer.Capacity;
            if (QueryFullProcessImageName(handle, 0, buffer, ref size))
            {
                path = buffer.ToString();
                return path.Length > 0;
            }

            // Pathological long paths: retry once with a larger buffer.
            if (Marshal.GetLastWin32Error() == 122 /* ERROR_INSUFFICIENT_BUFFER */)
            {
                buffer = new StringBuilder(4096);
                size = (uint)buffer.Capacity;
                if (QueryFullProcessImageName(handle, 0, buffer, ref size))
                {
                    path = buffer.ToString();
                    return path.Length > 0;
                }
            }

            return false;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(
        IntPtr handle, uint flags, StringBuilder exeName, ref uint exeNameLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
