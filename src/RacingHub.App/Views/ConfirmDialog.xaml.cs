using System.Windows;

namespace RacingHub.App.Views;

/// <summary>Shared dark-styled confirmation dialog (Racing Hub design system,
/// same WindowChrome/panel treatment as TorqueDialog). Returns true only on the
/// explicit confirm button; close/cancel/Esc all mean refusal.</summary>
public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string title, string message, string confirmText, string cancelText, bool showWarningIcon = false, bool danger = false, bool compact = false)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;
        CancelButton.Content = cancelText;
        if (danger)
        {
            ConfirmButton.Background = (System.Windows.Media.Brush?)TryFindResource("DangerBrush") ?? System.Windows.Media.Brushes.Red;
        }
        WarningIcon.Visibility = showWarningIcon ? Visibility.Visible : Visibility.Collapsed;
        if (showWarningIcon)
        {
            // Fix3: the two-paragraph warning text must never clip — the
            // engineering dialog sizes its height to content (min 250 as before).
            SizeToContent = SizeToContent.Height;
            MinHeight = 250;
        }
        if (compact)
        {
            // E9-fix1 minimal D04: height fits the (short) content, no fixed 250.
            SizeToContent = SizeToContent.Height;
            MinHeight = 0;
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
