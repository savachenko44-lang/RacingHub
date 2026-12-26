using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using FFBeast.Core.Protocol;

namespace RacingHub.App.Views;

/// <summary>
/// Settings page: language choice (moved from the header, same command and
/// styles) plus the four E15 behavior flags, applied in App after each
/// successful settings write (tray visibility, Windows autostart). Games
/// management moved to Profiles → Games in E6 and is intentionally absent here.
/// E16.2 adds the wheel-centering assignment rows; the only local key
/// handling here is Esc cancelling an unfinished assignment. Physical
/// capture is not implemented on this page: keyboard events come from the
/// Raw Input service (E16.3), controller events arrive with E16.4. The
/// Esc handling here and in the Raw Input service is idempotent.
/// E16.3-fix: controller-only capture without a keyboard assignment is
/// cancelled only here (local, while the page is focused) and by leaving
/// the page — global Raw Input Esc for that state is not required. An Esc
/// already held when capture begins must not autorepeat-cancel it (the
/// Raw Input matcher seeds the same state; this handler mirrors it).
/// </summary>
public partial class SettingsPage : UserControl
{
    private bool _escapeHeldAtCaptureStart;
    private bool _syncingLanguageCombo;

    public SettingsPage()
    {
        InitializeComponent();
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MainViewModel oldViewModel)
        {
            oldViewModel.Settings.PropertyChanged -= OnSettingsPropertyChanged;
            oldViewModel.Loc.PropertyChanged -= OnLocalizationChanged;
        }

        if (e.NewValue is MainViewModel newViewModel)
        {
            newViewModel.Settings.PropertyChanged += OnSettingsPropertyChanged;
            newViewModel.Loc.PropertyChanged += OnLocalizationChanged;
            SyncLanguageCombo(newViewModel);
        }
    }

    private void OnLocalizationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            SyncLanguageCombo(viewModel);
        }
    }

    private void SyncLanguageCombo(MainViewModel viewModel)
    {
        if (LanguageCombo is null)
        {
            return;
        }

        _syncingLanguageCombo = true;
        try
        {
            LanguageCombo.SelectedIndex = viewModel.IsRussian ? 0 : 1;
        }
        finally
        {
            _syncingLanguageCombo = false;
        }
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingLanguageCombo || DataContext is not MainViewModel viewModel)
        {
            return;
        }

        if (LanguageCombo.SelectedItem is ComboBoxItem { Tag: string tag }
            && tag != (viewModel.IsRussian ? "ru" : "en"))
        {
            viewModel.SetLanguageCommand.Execute(tag);
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SettingsViewModel.WheelCenterCaptureKind)
            || DataContext is not MainViewModel viewModel)
        {
            return;
        }

        _escapeHeldAtCaptureStart = viewModel.Settings.WheelCenterCaptureKind != WheelCenterCaptureKind.None
            && Keyboard.IsKeyDown(Key.Escape);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape
            && DataContext is MainViewModel viewModel
            && viewModel.Settings.WheelCenterCaptureKind != WheelCenterCaptureKind.None)
        {
            if (_escapeHeldAtCaptureStart)
            {
                // Autorepeat of an Esc held since before capture began.
                e.Handled = true;
                return;
            }

            viewModel.Settings.CancelWheelCenterCapture();
            e.Handled = true;
        }
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _escapeHeldAtCaptureStart = false;
        }
    }
}
