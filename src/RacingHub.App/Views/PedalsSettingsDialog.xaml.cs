using System.Windows;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Views;

public partial class PedalsSettingsDialog : Window
{
    public PedalsSettingsDialog(PedalsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
