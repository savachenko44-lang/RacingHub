using System.Windows;

namespace RacingHub.App.Views;

/// <summary>
/// E18.4: compact dark modal for Power Limit consent — used for both the
/// initial/replacement binding (binding + permission in one window, no two
/// successive dialogs) and managing an existing permission. The checkbox
/// defaults to OFF; cancelling leaves the previous binding and consent
/// untouched. Returns the grant decision to the caller, which persists it
/// atomically with the games-list write.
/// </summary>
public partial class PresetPowerLimitConsentDialog : Window
{
    public PresetPowerLimitConsentDialog(
        string title,
        string gameLine,
        string presetLine,
        long? powerLimit,
        string checkboxText,
        string hintText,
        string cancelText,
        string applyText,
        bool initialChecked,
        bool allowConsent = true)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        GameText.Text = gameLine;
        PresetText.Text = presetLine;
        ValueText.Text = powerLimit is { } limit
            ? string.Format(System.Globalization.CultureInfo.InvariantCulture, Loc_PlValueFormat, limit)
            : "Power Limit: —";
        ConsentText.Text = checkboxText;
        AllowConsent.IsEnabled = allowConsent;
        AllowConsent.IsChecked = allowConsent && initialChecked;
        HintText.Text = hintText;
        CancelButton.Content = cancelText;
        ApplyButton.Content = applyText;
        ErrorText.Visibility = Visibility.Collapsed;
        Closing += OnWindowClosing;
        // Explicit Esc handling guarantees cancel even when no control has
        // keyboard focus (the IsCancel button path depends on focus/access keys).
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            e.Handled = true;
            Consented = null;
            DialogResult = false;
        }
    }

    private const string Loc_PlValueFormat = "Power Limit: {0}%";

    /// <summary>The checkbox state when the window was closed with Apply
    /// (true/false); null when cancelled, closed via X/Esc/Alt+F4 or aborted.
    /// The window MUST set DialogResult on every button to end the modal
    /// ShowDialog loop — setting Consented alone left the dialog open (r2 fix).</summary>
    public bool? Consented { get; private set; }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        Consented = AllowConsent.IsEnabled && AllowConsent.IsChecked == true;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Consented = null;
        DialogResult = false;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Consented = null;
        DialogResult = false;
    }

    /// <summary>Safety net for window-manager closes (Alt+F4, API Close):
    /// only a confirmed Apply keeps its result; every other close is treated
    /// as cancel. Successful Apply keeps Consented true/false.</summary>
    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (DialogResult != true)
        {
            Consented = null;
        }
    }
}
