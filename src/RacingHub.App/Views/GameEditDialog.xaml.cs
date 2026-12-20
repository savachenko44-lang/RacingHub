using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using RacingHub.App.Settings;

namespace RacingHub.App.Views;

/// <summary>Game add/edit dialog (E17.2, D15): name + EXE path with file browse,
/// inline validation. The confirm button is enabled only for a valid name
/// (game name rules) and a normalizable, available path; the entered values
/// are exposed normalized via <see cref="EnteredName"/>/<see cref="EnteredPath"/>.</summary>
public partial class GameEditDialog : Window
{
    private readonly string _nameErrorText;
    private readonly string _pathErrorText;
    private readonly string _pathDuplicateText;
    private readonly Func<string, bool> _nameValidator;
    private readonly Func<string, bool> _pathValidator;
    private readonly Func<string?> _pickExeFile;

    public GameEditDialog(
        string title,
        string nameLabel,
        string initialName,
        string pathLabel,
        string initialPath,
        string confirmText,
        string cancelText,
        string browseText,
        string nameErrorText,
        string pathErrorText,
        string pathDuplicateText,
        Func<string, bool> nameValidator,
        Func<string, bool> pathValidator,
        Func<string?> pickExeFile)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        NameLabelText.Text = nameLabel;
        PathLabelText.Text = pathLabel;
        BrowseButton.Content = browseText;
        AutomationProperties.SetName(BrowseButton, browseText);
        CancelButton.Content = cancelText;
        ApplyButton.Content = confirmText;
        _nameErrorText = nameErrorText;
        _pathErrorText = pathErrorText;
        _pathDuplicateText = pathDuplicateText;
        _nameValidator = nameValidator;
        _pathValidator = pathValidator;
        _pickExeFile = pickExeFile;
        NameBox.Text = initialName;
        PathBox.Text = initialPath;
        RefreshValidation(showError: false);
        NameBox.SelectAll();
        NameBox.Focus();
    }

    /// <summary>Trimmed entered name; meaningful only after DialogResult == true.</summary>
    public string EnteredName { get; private set; } = string.Empty;

    /// <summary>Normalized entered EXE path; meaningful only after DialogResult == true.</summary>
    public string EnteredPath { get; private set; } = string.Empty;

    private bool IsNameValid()
        => GameBindingRules.IsValidGameName(NameBox.Text, out _)
            && _nameValidator(NameBox.Text);

    private bool IsPathState(out string errorText)
    {
        if (!GameBindingRules.TryNormalizeExePath(PathBox.Text, out string normalized))
        {
            errorText = _pathErrorText;
            return false;
        }

        if (!_pathValidator(normalized))
        {
            errorText = _pathDuplicateText;
            return false;
        }

        errorText = string.Empty;
        return true;
    }

    private void RefreshValidation(bool showError)
    {
        bool nameValid = IsNameValid();
        bool pathValid = IsPathState(out string pathError);
        ApplyButton.IsEnabled = nameValid && pathValid;
        string errorText = !nameValid ? _nameErrorText : pathError;
        ErrorText.Text = errorText;
        ErrorText.Visibility = showError && errorText.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void Input_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        => RefreshValidation(showError: true);

    private void Input_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ApplyButton.IsEnabled)
        {
            Accept();
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (_pickExeFile() is { } picked)
        {
            PathBox.Text = picked;
        }
    }

    private void Accept()
    {
        GameBindingRules.IsValidGameName(NameBox.Text, out string name);
        GameBindingRules.TryNormalizeExePath(PathBox.Text, out string path);
        EnteredName = name;
        EnteredPath = path;
        DialogResult = true;
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => Accept();

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
