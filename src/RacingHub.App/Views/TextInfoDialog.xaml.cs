using System.Windows;

namespace RacingHub.App.Views;

/// <summary>Internal offline info window (MIT license / third-party notices), E8.4.</summary>
public partial class TextInfoDialog : Window
{
    public TextInfoDialog(string title, string body, string closeText, bool compact = false)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        BodyText.Text = body;
        CloseButton.Content = closeText;
        if (compact)
        {
            // E10-fix5: short preset messages get a content-sized window
            // instead of the full 680×540 license-viewer size.
            Width = 540;
            SizeToContent = SizeToContent.Height;
            MinHeight = 0;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
