using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using FFBeast.Core.Protocol;

namespace RacingHub.App.Views;

/// <summary>
/// Settings page: language choice (moved from the header, same command and
/// styles) plus the four E15 behavior flags, applied in App after each
/// successful settings write (tray visibility, Windows autostart).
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

    /// <summary>E17.2-fix/E17.3: game row context menu (preset binding, unbind,
    /// edit, delete). Popup bindings do not reliably resolve through
    /// PlacementTarget, so headers, submenu items and commands are wired on
    /// opening from the row's Tag (games VM) and DataContext (item).</summary>
    internal void GameRow_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is Grid row
            && row.Tag is GamesViewModel games
            && row.DataContext is GameListItemViewModel item
            && row.ContextMenu is ContextMenu menu)
        {
            MainViewModel? main = DataContext as MainViewModel;
            IReadOnlyList<GameEntry> entries = [.. games.Items.Select(g => g.Entry)];
            foreach (MenuItem menuItem in menu.Items.OfType<MenuItem>())
            {
                switch (menuItem.Tag as string)
                {
                    case "choosePreset":
                        menuItem.Header = games.Loc["Page_Presets_ChoosePreset"];
                        menuItem.Items.Clear();
                        if (main is not null)
                        {
                            foreach (PresetListItemViewModel preset in main.Presets.Items)
                            {
                                var child = new MenuItem
                                {
                                    Header = preset.Name,
                                    IsCheckable = true,
                                    IsChecked = item.PresetId == preset.Id,
                                    Command = games.SelectGamePresetCommand,
                                    CommandParameter = new GamePresetBindingRequest(
                                        item,
                                        preset.Id,
                                        preset.Name,
                                        preset.Preset.GetValue(FieldId.PowerLimit) ?? 0),
                                    IsEnabled = games.CanMutateGames,
                                };
                                menuItem.Items.Add(child);
                            }
                        }

                        menuItem.IsEnabled = main is not null && main.Presets.Items.Count > 0
                            && games.CanMutateGames;
                        break;

                    case "unbind":
                        menuItem.Header = games.Loc["Page_Presets_Unbind"];
                        menuItem.Command = games.UnbindGamePresetCommand;
                        menuItem.CommandParameter = item;
                        menuItem.IsEnabled = item.PresetId is not null && games.CanMutateGames;
                        break;

                    case "permission":
                        menuItem.Header = games.Loc["Consent_Menu_Title"];
                        menuItem.Command = games.ManagePowerLimitConsentCommand;
                        menuItem.CommandParameter = item;
                        menuItem.IsEnabled = item.PresetId is not null && main is not null
                            && main.Presets.Items.Any(p => p.Id == item.PresetId)
                            && games.CanMutateGames;
                        break;

                    case "edit":
                        menuItem.Header = games.Loc["Settings_Games_Edit"];
                        menuItem.Command = games.BeginEditGameCommand;
                        menuItem.CommandParameter = item;
                        break;

                    case "delete":
                        menuItem.Header = games.Loc["Settings_Games_Delete"];
                        menuItem.Command = games.DeleteGameCommand;
                        menuItem.CommandParameter = item;
                        break;
                }
            }
        }
    }

    private void GameRow_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is Grid row
            && row.Tag is GamesViewModel games
            && row.DataContext is GameListItemViewModel item)
        {
            games.SelectGame(item);
        }
    }

    internal void GameRow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        => SelectGameRowFromPointer(sender, e);

    internal void GameRow_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        => SelectGameRowFromPointer(sender, e);

    private static void SelectGameRowFromPointer(object sender, MouseButtonEventArgs e)
    {
        if (sender is Grid row
            && row.Tag is GamesViewModel games
            && row.DataContext is GameListItemViewModel item)
        {
            games.SelectGame(item);
            if (!IsInsideInteractiveChild(e.OriginalSource as DependencyObject, row))
            {
                row.Focus();
            }
        }
    }

    private static bool IsInsideInteractiveChild(DependencyObject? source, Grid row)
    {
        for (DependencyObject? current = source; current is not null; current = current is Visual
                 ? VisualTreeHelper.GetParent(current)
                 : LogicalTreeHelper.GetParent(current))
        {
            if (current is TextBox or Button)
            {
                return true;
            }

            if (ReferenceEquals(current, row))
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>E17.5: keyboard access to the game-row context menu
    /// (Shift+F10 or the Menu/Apps key on a focused row).</summary>
    private void GameRow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is Grid row
            && TryOpenGameRowContextMenu(row, e.Key, Keyboard.Modifiers))
        {
            e.Handled = true;
        }
    }

    internal bool TryOpenGameRowContextMenu(Grid row, Key key, ModifierKeys modifiers)
    {
        bool isMenuKey = key == Key.Apps
            || (key == Key.F10 && (modifiers & ModifierKeys.Shift) == ModifierKeys.Shift);
        if (!isMenuKey
            || row.ContextMenu is not ContextMenu menu
            || row.DataContext is not GameListItemViewModel)
        {
            return false;
        }

        GameRow_ContextMenuOpening(row, null!);
        menu.PlacementTarget = row;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
        menu.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!menu.IsOpen)
            {
                return;
            }

            MenuItem? first = menu.Items.OfType<MenuItem>()
                .FirstOrDefault(m => m.IsEnabled && m.Visibility == Visibility.Visible);
            first?.Focus();
        });
        return true;
    }

    private void MenuHeader_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item)
        {
            ContextMenuSupport.ScheduleSubmenuPlacement(item);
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
