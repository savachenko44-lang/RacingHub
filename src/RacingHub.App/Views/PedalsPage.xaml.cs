using System.Windows;
using System.Windows.Controls;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Views;

public partial class PedalsPage : UserControl
{
    public PedalsPage()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => WireEditors();
        WireEditors();
    }

    private PedalsViewModel? Vm => (DataContext as MainViewModel)?.Pedals;

    private void WireEditors()
    {
        BrakeEditor.PointCommitRequested = (index, value) => Vm?.TryCommitCurvePoint(false, index, value) ?? false;
        GasEditor.PointCommitRequested = (index, value) => Vm?.TryCommitCurvePoint(true, index, value) ?? false;
    }
}
