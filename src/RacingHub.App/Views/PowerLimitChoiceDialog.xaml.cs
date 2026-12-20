using System.Windows;
using System.Windows.Input;

namespace RacingHub.App.Views;

/// <summary>E4: the user's decision on the preset's PowerLimit before any
/// preset write starts. <see cref="Cancel"/> is the default for every
/// non-button dismissal (Esc, caption close) and aborts the whole preset
/// application — it is never treated as permission to change the limit.</summary>
public enum PresetPowerLimitChoice
{
    Cancel,
    KeepCurrent,
    Change,
}

/// <summary>E4: dark-styled Power Limit choice dialog (same WindowChrome and
/// panel treatment as <see cref="ConfirmDialog"/>). Three outcomes via
/// <see cref="Choice"/>; Enter activates the safe "keep current" default
/// (Braking-PWM safe-default precedent), Esc/close always cancel. Neither
/// button is the cancel button, so Esc can never be misread as "keep".</summary>
public partial class PowerLimitChoiceDialog : Window
{
    public PowerLimitChoiceDialog(string title, string message, string keepCurrentText, string changeText)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        KeepCurrentButton.Content = keepCurrentText;
        ChangeButton.Content = changeText;
        SizeToContent = SizeToContent.Height;
        MinHeight = 0;
        PreviewKeyDown += OnPreviewKeyDown;
        // E4 review Major-1: Enter must deterministically mean the safe
        // "keep current" choice — IsDefault alone is not enough when the
        // caption close button is first in tab order, so focus KeepCurrent
        // explicitly on load (TorqueDialog/TextInputDialog precedent).
        Loaded += (_, _) => KeepCurrentButton.Focus();
    }

    public PresetPowerLimitChoice Choice { get; private set; } = PresetPowerLimitChoice.Cancel;

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Choice = PresetPowerLimitChoice.Cancel;
            e.Handled = true;
            DialogResult = false;
        }
    }

    private void KeepCurrent_Click(object sender, RoutedEventArgs e)
    {
        Choice = PresetPowerLimitChoice.KeepCurrent;
        DialogResult = true;
    }

    private void Change_Click(object sender, RoutedEventArgs e)
    {
        Choice = PresetPowerLimitChoice.Change;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Choice = PresetPowerLimitChoice.Cancel;
        DialogResult = false;
    }
}
