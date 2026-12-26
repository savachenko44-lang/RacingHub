using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Views;

/// <summary>
/// E6 Games tab (moved from Settings): user games list with inline EXE icons,
/// in-row preset selector, existing inline edit/context-menu commands and the
/// auto-apply toggle. Binding changes triggered by the selector always go
/// through the existing guarded GamesViewModel commands; programmatic
/// initialization/refresh/cancel-restore never writes or opens a dialog.
/// </summary>
public partial class GamesPage : UserControl
{
    private sealed class PresetSelectionVersion
    {
        public long Value;
    }

    private bool _syncingPresetSelection;
    private bool _presetSelectionInProgress;
    private readonly ConditionalWeakTable<ComboBox, PresetSelectionVersion> _presetSelectionVersions = new();
    private CheckBox? _powerLimitMouseDownCheckBox;

    public GamesPage()
    {
        InitializeComponent();
    }

    /// <summary>E6 game-row context menu contains only edit/delete. Binding,
    /// unbinding and Power Limit permission live exclusively in the row controls.</summary>
    internal void GameRow_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is Grid row
            && row.Tag is GamesViewModel games
            && row.DataContext is GameListItemViewModel item
            && row.ContextMenu is ContextMenu menu)
        {
            foreach (MenuItem menuItem in menu.Items.OfType<MenuItem>())
            {
                switch (menuItem.Tag as string)
                {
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

    /// <summary>E6 in-row preset selector. Only a user change to a different
    /// binding is forwarded to the existing guarded command. Initialization,
    /// list refresh, language switch, same-id selection and cancel restore are
    /// silent no-ops (no write, no Power Limit dialog). Selection handling is
    /// deferred out of the ComboBox input event so the modal consent dialog
    /// and the collection rebuild never run re-entrantly inside SelectionChanged;
    /// restoring a cancelled selection uses SetCurrentValue to preserve the
    /// SelectedItem OneWay binding.</summary>
    internal void PresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox combo)
        {
            return;
        }

        long version = NextPresetSelectionVersion(combo);
        if (_syncingPresetSelection || _presetSelectionInProgress)
        {
            return;
        }

        if (combo.DataContext is not GameListItemViewModel item
            || DataContext is not MainViewModel main
            || combo.SelectedItem is not PresetBindingOption option)
        {
            return;
        }

        if (ReferenceEquals(option, item.SelectedPresetOption))
        {
            return;
        }

        if (option.IsUnknown || option.Id is not { } presetId)
        {
            RestorePresetSelection(combo, item);
            return;
        }

        if (item.PresetId == presetId)
        {
            // Programmatic selection/refresh with the same stored binding.
            RestorePresetSelection(combo, item);
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            CompletePresetSelection(combo, item, option, presetId, version)));
    }

    private long NextPresetSelectionVersion(ComboBox combo)
    {
        PresetSelectionVersion box = _presetSelectionVersions.GetOrCreateValue(combo);
        return ++box.Value;
    }

    private long CurrentPresetSelectionVersion(ComboBox combo)
        => _presetSelectionVersions.TryGetValue(combo, out PresetSelectionVersion? box) ? box.Value : 0;

    private void CompletePresetSelection(
        ComboBox combo,
        GameListItemViewModel item,
        PresetBindingOption option,
        Guid presetId,
        long version)
    {
        if (version != CurrentPresetSelectionVersion(combo)
            || _presetSelectionInProgress
            || !combo.IsLoaded
            || !ReferenceEquals(combo.DataContext, item)
            || !ReferenceEquals(combo.SelectedItem, option)
            || DataContext is not MainViewModel main
            || !main.Games.Items.Contains(item))
        {
            return;
        }

        if (item.PresetId == presetId)
        {
            RestorePresetSelection(combo, item);
            return;
        }

        _presetSelectionInProgress = true;
        _syncingPresetSelection = true;
        try
        {
            var request = new GamePresetBindingRequest(
                item,
                presetId,
                option.Name,
                option.PowerLimit);
            if (main.Games.SelectGamePresetCommand.CanExecute(request))
            {
                main.Games.SelectGamePresetCommand.Execute(request);
            }
        }
        finally
        {
            _syncingPresetSelection = false;
            _presetSelectionInProgress = false;
        }

        // On success the live row was rebuilt (item no longer belongs to the
        // collection). On cancel/save failure restore the factual selection
        // without replacing the OneWay binding.
        if (main.Games.Items.Contains(item) && ReferenceEquals(combo.DataContext, item))
        {
            RestorePresetSelection(combo, item);
        }
    }

    /// <summary>E6 Power Limit HubCheckBox: intercept the click/keyboard toggle
    /// before CheckBox flips its local IsChecked. The command uses the existing
    /// consent dialog/revoke flows; the OneWay binding shows the factual state,
    /// so cancel/error leaves the checkbox unchanged.</summary>
    internal void PowerLimitConsentCheckBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _powerLimitMouseDownCheckBox = sender as CheckBox;
    }

    internal void PowerLimitConsentCheckBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not CheckBox checkBox || DataContext is not MainViewModel main)
        {
            return;
        }

        bool pressedOnThisCheckBox = ReferenceEquals(_powerLimitMouseDownCheckBox, checkBox);
        _powerLimitMouseDownCheckBox = null;
        Point position = e.GetPosition(checkBox);
        bool releasedInside = position.X >= 0 && position.Y >= 0
            && position.X <= checkBox.ActualWidth && position.Y <= checkBox.ActualHeight;
        if (checkBox.IsMouseCaptured)
        {
            checkBox.ReleaseMouseCapture();
        }
        e.Handled = true;
        if (!pressedOnThisCheckBox || !releasedInside)
        {
            return;
        }

        ExecutePowerLimitToggle(checkBox.DataContext as GameListItemViewModel, main);
    }

    internal void PowerLimitConsentCheckBox_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(_powerLimitMouseDownCheckBox, sender))
        {
            _powerLimitMouseDownCheckBox = null;
        }
    }

    internal void PowerLimitConsentCheckBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter)
            || sender is not CheckBox checkBox
            || DataContext is not MainViewModel main)
        {
            return;
        }

        e.Handled = true;
        if (e.IsRepeat)
        {
            return;
        }

        ExecutePowerLimitToggle(checkBox.DataContext as GameListItemViewModel, main);
    }

    private static void ExecutePowerLimitToggle(GameListItemViewModel? item, MainViewModel main)
    {
        if (item is not null && main.Games.TogglePowerLimitConsentCommand.CanExecute(item))
        {
            main.Games.TogglePowerLimitConsentCommand.Execute(item);
        }
    }

    private void RestorePresetSelection(ComboBox combo, GameListItemViewModel item)
    {
        if (!ReferenceEquals(combo.DataContext, item))
        {
            return;
        }

        _syncingPresetSelection = true;
        try
        {
            // SetCurrentValue updates the displayed selection while keeping the
            // SelectedItem OneWay binding alive for later rebuilds/language changes.
            combo.SetCurrentValue(Selector.SelectedItemProperty, item.SelectedPresetOption);
        }
        finally
        {
            _syncingPresetSelection = false;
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
        if (source is null)
        {
            // Synthetic/source-less event: treat as a background row click.
            return false;
        }

        for (DependencyObject? current = source; current is not null; current = current is Visual
                 ? VisualTreeHelper.GetParent(current)
                 : LogicalTreeHelper.GetParent(current))
        {
            if (current is TextBox or ComboBox or ComboBoxItem or ButtonBase or ScrollBar or Thumb)
            {
                return true;
            }

            if (ReferenceEquals(current, row))
            {
                return false;
            }
        }

        // The source belongs to a separate visual tree (e.g. a ComboBox Popup).
        // This is not a click on the row background: never steal focus from it.
        return true;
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

}
