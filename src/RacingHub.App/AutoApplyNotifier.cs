using System.Globalization;
using System.Text;
using RacingHub.App.Localization;

namespace RacingHub.App;

/// <summary>E18.5: data of a completed automatic preset application that is
/// eligible for a system notification (fully successful, at least one
/// parameter changed). PowerLimitUnchanged = Power Limit was excluded from
/// this automatic application.</summary>
internal sealed record AutoPresetAppliedInfo(
    string GameName,
    string PresetName,
    bool PowerLimitUnchanged);

/// <summary>
/// E18.5 notification policy: shows the system notification only while the
/// Racing Hub window is minimized to the taskbar or hidden in the tray; a
/// visible/restored window never shows it. Uses the existing tray NotifyIcon
/// through the injected presenter; any presenter failure is swallowed
/// (the preset result and journal are already final). No queue, no retries,
/// no settings.
/// </summary>
internal sealed class AutoApplyNotifier
{
    private readonly Func<bool> _isWindowBackgrounded;
    private readonly Func<string, string, bool> _showNotification;
    private readonly LocalizationService _loc;

    public AutoApplyNotifier(
        Func<bool> isWindowBackgrounded,
        Func<string, string, bool> showNotification,
        LocalizationService loc)
    {
        _isWindowBackgrounded = isWindowBackgrounded;
        _showNotification = showNotification;
        _loc = loc;
    }

    public const string ApplicationName = "FFBeast Racing Hub";

    /// <summary>Returns true only when the notification was actually handed
    /// to the tray presenter. Never throws.</summary>
    public bool TryNotify(AutoPresetAppliedInfo info)
    {
        try
        {
            if (!_isWindowBackgrounded())
            {
                return false;
            }

            return _showNotification(ApplicationName, FormatBody(_loc, info));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Localized notification body (title is always "FFBeast Racing Hub").</summary>
    public static string FormatBody(LocalizationService loc, AutoPresetAppliedInfo info)
    {
        var builder = new StringBuilder();
        builder.Append(loc["Notification_AutoApply_Applied"]);
        builder.Append('\n');
        builder.Append(string.Format(CultureInfo.InvariantCulture, loc["Notification_AutoApply_Game"], info.GameName));
        builder.Append('\n');
        builder.Append(string.Format(CultureInfo.InvariantCulture, loc["Notification_AutoApply_Preset"], info.PresetName));
        if (info.PowerLimitUnchanged)
        {
            builder.Append('\n');
            builder.Append(loc["Notification_AutoApply_PowerLimitUnchanged"]);
        }

        return builder.ToString();
    }
}
