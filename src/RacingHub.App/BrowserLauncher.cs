using System.Diagnostics;

namespace RacingHub.App;

/// <summary>
/// Opens an external URL in the user's system browser (E12). The single
/// place that shells out to the browser; failures are reported to the caller
/// as <see langword="false"/> instead of throwing, so a broken shell
/// association can never crash the application.
/// </summary>
public static class BrowserLauncher
{
    /// <summary>Test seam: when set, replaces the real shell open (tests only).</summary>
    internal static Func<string, bool>? OpenOverride;

    public static bool TryOpen(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (OpenOverride is { } overrideOpen)
        {
            return overrideOpen(url);
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
