using System.Windows;

namespace RacingHub.App.Views;

/// <summary>
/// E12.1 voluntary-support window: free/open-source wording, a single
/// Monobank button (jar link in the system browser) and thanks. No network
/// requests are made by the window itself; a failed browser launch shows an
/// inline hint instead of an error dialog.
/// </summary>
public partial class SupportDialog : Window
{
    public const string MonobankUrl = "https://send.monobank.ua/jar/6XMtasksAb";

    public SupportDialog(string title, string body, string thanksText, string openFailedText, string closeText)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        BodyText.Text = body;
        ThanksText.Text = thanksText;
        OpenFailedText.Text = openFailedText;
        CloseButton.Content = closeText;
    }

    private void Monobank_Click(object sender, RoutedEventArgs e)
    {
        OpenFailedText.Visibility = BrowserLauncher.TryOpen(MonobankUrl)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
