using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Views;

/// <summary>E8.4 About page; MIT/third-party links open internal offline windows.
/// E12.1: the Support button opens the voluntary-support window (Monobank).</summary>
public partial class AboutPage : UserControl
{
    public AboutPage() => InitializeComponent();

    // E12.3: public repository page in the system browser (single URL source).
    private void GitHub_Click(object sender, RoutedEventArgs e) => BrowserLauncher.TryOpen(RepositoryInfo.Url);

    // E12.2-fix1: the lime "update available" status opens the same details
    // window as the menu notification (shared ShowUpdateDialog logic).
    private void UpdateStatus_Click(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.About.IsUpdateStatusLink)
        {
            vm.ShowUpdateDialogCommand.Execute(null);
        }
    }

    private void Support_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var dialog = new SupportDialog(
            vm.Loc["About_Support"],
            vm.Loc["About_SupportText"],
            vm.Loc["About_SupportThanks"],
            vm.Loc["About_SupportOpenFailed"],
            vm.Loc["Common_Close"])
        {
            Owner = Window.GetWindow(this),
        };
        dialog.ShowDialog();
    }

    private void MitLink_Click(object sender, MouseButtonEventArgs e) =>
        OpenInfo("About_MitTitle", "About_MitText");

    private void ThirdPartyLink_Click(object sender, MouseButtonEventArgs e) =>
        OpenInfo("About_ThirdPartyTitle", "About_ThirdPartyText");

    private void OpenInfo(string titleKey, string bodyKey)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var dialog = new TextInfoDialog(vm.Loc[titleKey], vm.Loc[bodyKey], vm.Loc["Common_Close"])
        {
            Owner = Window.GetWindow(this),
        };
        dialog.ShowDialog();
    }
}
