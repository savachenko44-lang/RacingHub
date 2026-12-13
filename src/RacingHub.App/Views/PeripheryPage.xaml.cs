using System.Windows.Controls;

namespace RacingHub.App.Views;

/// <summary>Periphery page with GPIO/SPI/Button Modes/Analog Axes tabs.
/// The SPI numeric boxes are the shared NumericValueBox (fix6).</summary>
public partial class PeripheryPage : UserControl
{
    public PeripheryPage()
    {
        InitializeComponent();
    }
}
