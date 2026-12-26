using System.Reflection;
using System.Runtime.InteropServices;

namespace RacingHub.App.Tests;

/// <summary>
/// Verification of the real Win32 platform declarations used by real-OS tests.
/// These tests check exports and read-only state calls only; they never send
/// mouse/keyboard input and never move the cursor or change foreground.
/// </summary>
[Collection("WpfSta")]
public sealed class Win32PlatformTests
{
    private static readonly string[] ExpectedExports =
    [
        "GetForegroundWindow",
        "SetForegroundWindow",
        "WindowFromPoint",
        "GetAncestor",
        "GetCursorPos",
        "SetCursorPos",
        "mouse_event",
        "keybd_event",
    ];

    [Fact]
    public void Win32Platform_AllDllImportsHaveCorrectEntryPointsAndExistInUser32()
    {
        DllImportAttribute[] imports = typeof(Win32RealInputPlatform)
            .GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Select(method => method.GetCustomAttribute<DllImportAttribute>())
            .Where(attribute => attribute is not null)
            .Select(attribute => attribute!)
            .ToArray();

        Assert.Equal(ExpectedExports.Length, imports.Length);
        Assert.All(imports, import =>
        {
            Assert.Equal("user32.dll", import.Value, ignoreCase: true);
            Assert.False(string.IsNullOrWhiteSpace(import.EntryPoint), "DllImport must declare EntryPoint");
        });
        Assert.Equal(
            ExpectedExports.OrderBy(name => name, StringComparer.Ordinal),
            imports.Select(import => import.EntryPoint).OrderBy(name => name, StringComparer.Ordinal));

        IntPtr module = NativeLibrary.Load("user32.dll");
        try
        {
            foreach (string export in ExpectedExports)
            {
                Assert.True(
                    NativeLibrary.TryGetExport(module, export, out IntPtr address),
                    $"user32.dll does not export '{export}'.");
                Assert.NotEqual(IntPtr.Zero, address);
            }
        }
        finally
        {
            NativeLibrary.Free(module);
        }
    }

    [Fact]
    public void Win32Platform_ReadOnlyStateCalls_WorkWithoutSendingInput()
    {
        var platform = new Win32RealInputPlatform();

        // Read-only calls only: no SetForegroundWindow, SetCursorPos,
        // mouse_event, keybd_event or activation.
        _ = platform.GetForegroundWindow();
        if (Environment.UserInteractive)
        {
            Assert.True(platform.GetCursorPos(out int x, out int y), "GetCursorPos failed");
            IntPtr hwnd = platform.WindowFromPoint(x, y);
            Assert.NotEqual(IntPtr.Zero, hwnd);
            IntPtr root = platform.GetAncestor(hwnd, 2);
            Assert.NotEqual(IntPtr.Zero, root);
        }
    }
}
