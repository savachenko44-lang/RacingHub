using System.Windows;
using System.Windows.Input;

namespace RacingHub.App.Views;

/// <summary>E21.1 D-03: explicit dialog result so callers can tell an explicit
/// button choice from closing the window (X / Alt+F4 / Esc when configured).
/// Dismissed is the initial state and the state after a window close without
/// choosing a button.</summary>
public enum ConfirmDialogOutcome
{
    Dismissed,
    Confirmed,
    Cancelled,
}

/// <summary>Shared dark-styled confirmation dialog (Racing Hub design system,
/// common WindowChrome/panel dialog treatment). Returns true only on the
/// explicit confirm button; close/cancel/Esc mean refusal. E21.1: <see cref="Outcome"/>
/// distinguishes explicit button clicks from dismissing the dialog.</summary>
public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string title, string message, string confirmText, string cancelText, bool showWarningIcon = false, bool danger = false, bool compact = false, bool cancelIsDefault = false, bool escapeDismisses = false)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;
        CancelButton.Content = cancelText;
        // E2 follow-up: opt-in safe default — Enter activates Cancel, not
        // Confirm (Esc/close already cancel via IsCancel/CaptionButton).
        if (cancelIsDefault)
        {
            CancelButton.IsDefault = true;
        }
        // E21.1 D-03: recovery dialogs have two explicit choices and Esc must
        // dismiss without choosing either (exit without touching any file).
        if (escapeDismisses)
        {
            CancelButton.IsCancel = false;
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    CloseWithDismissed();
                }
            };
        }
        if (danger)
        {
            var dangerBackground = (System.Windows.Media.Brush?)TryFindResource("DangerSurfaceBrush") ?? System.Windows.Media.Brushes.Red;
            ConfirmButton.Background = dangerBackground;
            ConfirmButton.BorderBrush = dangerBackground;
            ConfirmButton.Foreground = (System.Windows.Media.Brush?)TryFindResource("OnDangerBrush") ?? System.Windows.Media.Brushes.White;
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

    /// <summary>Explicit user choice; Dismissed when closed without choosing
    /// a button (X caption close, Alt+F4, or Esc when escapeDismisses).</summary>
    public ConfirmDialogOutcome Outcome { get; private set; } = ConfirmDialogOutcome.Dismissed;

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        Outcome = ConfirmDialogOutcome.Confirmed;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Outcome = ConfirmDialogOutcome.Cancelled;
        DialogResult = false;
    }

    private void CaptionClose_Click(object sender, RoutedEventArgs e) => CloseWithDismissed();

    private void CloseWithDismissed()
    {
        Outcome = ConfirmDialogOutcome.Dismissed;
        if (IsVisible)
        {
            Close();
        }
    }
}
