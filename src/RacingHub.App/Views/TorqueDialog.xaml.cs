using System.Globalization;
using System.Windows;
using RacingHub.App.Localization;

namespace RacingHub.App.Views;

/// <summary>D01: local motor-torque estimate setting. Never touches the device.</summary>
public partial class TorqueDialog : Window
{
    public TorqueDialog(double initialValue)
    {
        InitializeComponent();
        Value = initialValue;

        LocalizationService loc = ((App)Application.Current).Localization;
        Title = loc["Dialog_Torque_Title"];
        TitleText.Text = loc["Dialog_Torque_Title"];
        LabelText.Text = loc["Dialog_Torque_Label"];
        UnitText.Text = loc["Unit_Nm"];
        HintText.Text = loc["Dialog_Torque_Hint"];
        ErrorText.Text = loc["Dialog_Torque_Invalid"];
        CancelButton.Content = loc["Common_Cancel"];
        ApplyButton.Content = loc["Common_Apply"];
        ValueBox.Value = initialValue;
        ValueBox.SelectAll();
        ValueBox.Focus();
    }

    public double Value { get; private set; }

    private void Close_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseValue(ValueBox.Text, out double value) || value <= 0 || value > 100)
        {
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        Value = value;
        DialogResult = true;
    }

    internal static bool TryParseValue(string text, out double value)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value))
        {
            return true;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
