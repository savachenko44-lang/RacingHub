using System.Windows;
using System.Windows.Input;
using FFBeast.Core.Settings;

namespace RacingHub.App.Views;

/// <summary>Shared single-line name dialog (D02 create / D12 rename / D13 duplicate /
/// import name-collision resolution): dark WindowChrome shell in the common style.
/// The confirm button is enabled only for a valid name (core name rules plus the
/// optional caller validator — e.g. uniqueness); the entered name is exposed
/// trimmed via <see cref="EnteredName"/> after an explicit confirm.</summary>
public partial class TextInputDialog : Window
{
    private readonly Func<string, bool>? _validator;

    public TextInputDialog(
        string title,
        string label,
        string initialValue,
        string confirmText,
        string cancelText,
        string? hintText = null,
        string? errorText = null,
        Func<string, bool>? validator = null)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        LabelText.Text = label;
        HintText.Text = hintText ?? string.Empty;
        HintText.Visibility = string.IsNullOrEmpty(hintText) ? Visibility.Collapsed : Visibility.Visible;
        ErrorText.Text = errorText ?? string.Empty;
        CancelButton.Content = cancelText;
        ApplyButton.Content = confirmText;
        _validator = validator;
        NameBox.Text = initialValue;
        RefreshValidation(showError: false);
        NameBox.SelectAll();
        NameBox.Focus();
    }

    /// <summary>Trimmed entered name; meaningful only after DialogResult == true.</summary>
    public string EnteredName { get; private set; } = string.Empty;

    private bool IsCurrentlyValid(string candidate)
        => DevicePreset.IsValidName(candidate, out _) && (_validator?.Invoke(candidate.Trim()) ?? true);

    private void RefreshValidation(bool showError)
    {
        bool valid = IsCurrentlyValid(NameBox.Text);
        ApplyButton.IsEnabled = valid;
        ErrorText.Visibility = showError && !valid && ErrorText.Text.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void NameBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        => RefreshValidation(showError: true);

    private void NameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ApplyButton.IsEnabled)
        {
            Accept();
        }
    }

    private void Accept()
    {
        EnteredName = NameBox.Text.Trim();
        DialogResult = true;
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => Accept();

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
