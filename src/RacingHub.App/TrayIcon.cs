using System.ComponentModel;
using System.Drawing;
using RacingHub.App.Localization;
using Forms = System.Windows.Forms;

namespace RacingHub.App;

/// <summary>
/// E15.2 system-tray icon (WinForms NotifyIcon; the application UI stays
/// WPF). A thin wrapper owned by <see cref="App"/>: localized menu texts
/// follow the existing LocalizationService, and the Center item's enabled
/// state is queried through <see cref="CenterEnabledProvider"/> when the
/// menu opens. No polling or timers — the icon is shown/hidden by App when
/// the tray options change.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly LocalizationService _loc;
    private readonly Forms.NotifyIcon _icon = new();
    private readonly Forms.ContextMenuStrip _menu = new();
    private readonly Forms.ToolStripMenuItem _openItem = new();
    private readonly Forms.ToolStripMenuItem _centerItem = new();
    private readonly Forms.ToolStripMenuItem _exitItem = new();
    private readonly Icon? _appIcon;
    private bool _disposed;

    // E18.5: when the tray icon is normally hidden (no tray options enabled)
    // it is shown temporarily just to host the notification, then reverted.
    private bool _temporaryVisible;
    private readonly Forms.Timer _hideTemporaryIconTimer = new() { Interval = 10000 };

    public event Action? OpenRequested;
    public event Action? CenterRequested;
    public event Action? ExitRequested;

    /// <summary>Queried on menu opening for the Center item (existing CanResetCenter + modal guard).</summary>
    public Func<bool>? CenterEnabledProvider { get; set; }

    public TrayIcon(LocalizationService loc, Icon? appIcon)
    {
        _loc = loc;
        _appIcon = appIcon;

        _openItem.Click += (_, _) => OpenRequested?.Invoke();
        _centerItem.Click += (_, _) => CenterRequested?.Invoke();
        _exitItem.Click += (_, _) => ExitRequested?.Invoke();
        _menu.Items.AddRange([_openItem, _centerItem, _exitItem]);
        _menu.Opening += (_, _) => _centerItem.Enabled = CenterEnabledProvider?.Invoke() ?? true;

        _icon.Icon = appIcon;
        _icon.Text = "FFBeast Racing Hub";
        _icon.ContextMenuStrip = _menu;
        _icon.DoubleClick += (_, _) => OpenRequested?.Invoke();
        _icon.BalloonTipClosed += (_, _) => RestoreTemporaryVisibility();
        _icon.BalloonTipClicked += (_, _) => RestoreTemporaryVisibility();
        _hideTemporaryIconTimer.Tick += (_, _) => RestoreTemporaryVisibility();

        _loc.PropertyChanged += OnLocalizationChanged;
        RefreshTexts();
    }

    public bool Visible
    {
        get => _icon.Visible;
        set
        {
            // Explicit visibility management (settings/tray options) takes
            // precedence over the temporary notification visibility.
            _temporaryVisible = false;
            _hideTemporaryIconTimer.Stop();
            _icon.Visible = value;
        }
    }

    /// <summary>E18.5: standard system notification through the existing
    /// NotifyIcon. No WinRT/P/Invoke: ShowBalloonTip follows the Windows
    /// notification settings (including the system notification sound).
    /// Never throws; returns false when the notification could not be shown.</summary>
    public bool ShowNotification(string title, string text)
    {
        if (_disposed)
        {
            return false;
        }

        try
        {
            if (!_icon.Visible)
            {
                _icon.Visible = true;
                _temporaryVisible = true;
            }

            if (_temporaryVisible)
            {
                // D-30: every notification shown on the temporary icon gets a
                // full lifetime; an earlier timer must not hide the icon early.
                _hideTemporaryIconTimer.Stop();
                _hideTemporaryIconTimer.Start();
            }

            _icon.ShowBalloonTip(5000, title, text, Forms.ToolTipIcon.None);
            return true;
        }
        catch
        {
            RestoreTemporaryVisibility();
            return false;
        }
    }

    private void RestoreTemporaryVisibility()
    {
        if (!_temporaryVisible)
        {
            return;
        }

        _temporaryVisible = false;
        _hideTemporaryIconTimer.Stop();
        if (!_disposed)
        {
            _icon.Visible = false;
        }
    }

    /// <summary>Loads the application icon (embedded RacingHub.ico, fallback: associated EXE icon).</summary>
    public static Icon? LoadAppIcon()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/RacingHub.ico", UriKind.Absolute));
            if (streamInfo?.Stream is { } stream)
            {
                using (stream)
                {
                    return new Icon(stream);
                }
            }
        }
        catch
        {
            // Fall through to the associated-icon fallback.
        }

        try
        {
            return Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? string.Empty);
        }
        catch
        {
            return null;
        }
    }

    private void OnLocalizationChanged(object? sender, PropertyChangedEventArgs e) => RefreshTexts();

    private void RefreshTexts()
    {
        _openItem.Text = _loc["Tray_Open"];
        _centerItem.Text = _loc["Tray_Center"];
        _exitItem.Text = _loc["Tray_Exit"];
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _hideTemporaryIconTimer.Stop();
        _hideTemporaryIconTimer.Dispose();
        _loc.PropertyChanged -= OnLocalizationChanged;
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _appIcon?.Dispose();
    }
}
