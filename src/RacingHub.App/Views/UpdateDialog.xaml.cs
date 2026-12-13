using System.Windows;

namespace RacingHub.App.Views;

/// <summary>
/// E12.2 update details window: current vs. latest version and a single
/// browser jump to the GitHub release page. Nothing is downloaded or
/// installed by the application; a failed browser launch shows an inline
/// hint instead of an error dialog.
/// </summary>
public partial class UpdateDialog : Window
{
    private readonly string _releaseUrl;

    public UpdateDialog(
        string title,
        string currentVersionText,
        string latestVersionText,
        string openReleaseText,
        string openFailedText,
        string closeText,
        string releaseUrl)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        CurrentVersionText.Text = currentVersionText;
        LatestVersionText.Text = latestVersionText;
        OpenReleaseButton.Content = openReleaseText;
        OpenFailedText.Text = openFailedText;
        CloseButton.Content = closeText;
        _releaseUrl = releaseUrl;
    }

    private void OpenRelease_Click(object sender, RoutedEventArgs e)
    {
        OpenFailedText.Visibility = BrowserLauncher.TryOpen(_releaseUrl)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
