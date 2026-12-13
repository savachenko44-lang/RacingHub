using System.Windows;
using System.Windows.Controls;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Views;

/// <summary>Main page: wheel, FFB/Power/Motion panels, graph (E8.6 editable).
/// The MotionRange number box is the shared NumericValueBox (fix6); this
/// code-behind only hosts the torque settings dialog and forwards quick-preset
/// selection to the view model (choosing alone never writes — see E9 flow).</summary>
public partial class MainPage : UserControl
{
    private MainViewModel? _viewModel;

    public MainPage()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = DataContext as MainViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            SyncQuickComboToDisplay();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => SyncQuickComboToDisplay();

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.QuickSelectedPreset) or nameof(MainViewModel.QuickDisplayRevision))
        {
            SyncQuickComboToDisplay();
        }
    }

    /// <summary>E9-fix2: the factual preset display is synced imperatively, not only
    /// via binding — after a cancelled candidate selection the VM value is usually
    /// unchanged (neutral), so no binding push happens and the ComboBox would keep
    /// displaying the cancelled candidate (and could never re-select it). Setting
    /// SelectedItem here always reverts the control to the factual item; the
    /// resulting SelectionChanged is harmless (sentinel, or the already-displayed
    /// factual preset, both exit the VM handler immediately).</summary>
    private void SyncQuickComboToDisplay()
    {
        if (_viewModel?.QuickSelectedPreset is not { } display)
        {
            return;
        }

        // RefreshQuickPresetState can run on a session/background thread
        // (E9-fix2 diagnosis): WPF controls are thread-affine, so marshal the
        // selection assignment to the combo's dispatcher instead of touching
        // SelectedItem cross-thread.
        if (!QuickPresetCombo.Dispatcher.CheckAccess())
        {
            QuickPresetCombo.Dispatcher.BeginInvoke(new Action(SyncQuickComboToDisplay));
            return;
        }

        QuickPresetCombo.SelectedItem = display;
    }

    private void TorqueSettings_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var dialog = new TorqueDialog(vm.MotorMaxTorqueNm)
        {
            Owner = Window.GetWindow(this),
        };
        if (dialog.ShowDialog() == true)
        {
            vm.MotorMaxTorqueNm = dialog.Value;
        }
    }

    private void PresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is MainViewModel vm
            && sender is ComboBox combo
            && combo.SelectedItem is PresetListItemViewModel item)
        {
            vm.HandleQuickPresetSelection(item);
        }
    }
}
