using System.IO;
using Microsoft.Win32;

namespace RacingHub.App.Settings;

/// <summary>
/// E15.2 Windows autostart via the per-user HKCU Run key: no administrator
/// rights, no service and no task scheduler. The value is rewritten with
/// the current executable path on every registration, so moving the
/// portable folder self-heals at the next enable/startup reconciliation.
/// </summary>
internal static class AutostartRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    internal const string ValueName = "RacingHub";

    internal static string BuildRunValue(string exePath) => $"\"{exePath}\"";

    public static bool TryRegister(out string? error) => TryRegister(Environment.ProcessPath, out error);

    internal static bool TryRegister(string? exePath, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            error = "autostart-path-empty";
            return false;
        }

        // B-4 fix: launched via a dotnet host (dotnet RacingHub.dll) the
        // process path is dotnet.exe — registering it would hijack the real
        // Run value. Only the published RacingHub.exe apphost is valid.
        if (!string.Equals(Path.GetFileName(exePath), "RacingHub.exe", StringComparison.OrdinalIgnoreCase))
        {
            error = "autostart-path-invalid";
            return false;
        }

        try
        {
            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (key is null)
            {
                error = "autostart-key-unavailable";
                return false;
            }

            key.SetValue(ValueName, BuildRunValue(exePath), RegistryValueKind.String);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool TryUnregister(out string? error)
    {
        error = null;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
