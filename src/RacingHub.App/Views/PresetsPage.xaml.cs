using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using FFBeast.Core.Protocol;

namespace RacingHub.App.Views;

/// <summary>E9 presets page (mock 08): library on the left, Base/Preset comparison
/// on the right. All logic lives in MainViewModel/PresetsViewModel.
/// E17.3 adds the preset-card context menu (binding to games, rename,
/// duplicate, delete) and right-click selection of an unselected card.</summary>
public partial class PresetsPage : UserControl
{
    public PresetsPage() => InitializeComponent();

    /// <summary>Selects the card under the pointer on right-click before the
    /// context menu opens; right-clicking empty list space suppresses the menu
    /// instead of acting on a stale selection. Selection never applies a preset.</summary>
    internal void PresetList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox listBox)
        {
            if (!SelectPresetFromSource(listBox, e.OriginalSource as DependencyObject))
            {
                e.Handled = true;
            }
        }
    }

    /// <summary>Selects the preset card that contains <paramref name="source"/>.
    /// Returns false when the source is outside any card (menu should not open).</summary>
    internal static bool SelectPresetFromSource(ListBox listBox, DependencyObject? source)
    {
        ListBoxItem? container = FindAncestor<ListBoxItem>(source);
        if (container?.DataContext is PresetListItemViewModel item)
        {
            listBox.SelectedItem = item;
            container.Focus();
            return true;
        }

        return false;
    }

    /// <summary>Populates the preset-card context menu on every opening from
    /// the current saved model and localization. Items are wired in code because
    /// WPF Popup bindings do not reliably resolve through PlacementTarget (same
    /// pattern as the E17.2 game-row menu).</summary>
    internal void PresetList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not ListBox { ContextMenu: { } menu } listBox
            || DataContext is not MainViewModel vm
            || listBox.SelectedItem is not PresetListItemViewModel target)
        {
            if (e is not null)
            {
                e.Handled = true;
            }

            return;
        }

        var loc = vm.Loc;
        var games = vm.Games.Items;
        IReadOnlyList<GameEntry> entries = [.. games.Select(g => g.Entry)];
        int boundCount = vm.Presets.CountBoundGames(target.Id);

        foreach (MenuItem item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Tag as string)
            {
                case "bindToGame":
                    item.Header = loc["Page_Presets_BindToGame"];
                    item.Items.Clear();
                    foreach (GameListItemViewModel game in games)
                    {
                        var child = new MenuItem
                        {
                            Header = GameBindingRules.GetMenuLabel(game.Entry, entries),
                            IsCheckable = true,
                            IsChecked = game.PresetId == target.Id,
                            Command = vm.TogglePresetGameCommand,
                            CommandParameter = new PresetGameBindingRequest(
                                        target.Id,
                                        target.Name,
                                        game.Id,
                                        target.Preset.GetValue(FieldId.PowerLimit) ?? 0),
                            IsEnabled = vm.CanManagePresetGameBindings,
                        };
                        item.Items.Add(child);
                    }

                    item.IsEnabled = games.Count > 0 && vm.CanManagePresetGameBindings;
                    break;

                case "unbindAll":
                    item.Header = loc["Page_Presets_UnbindAll"];
                    item.Command = vm.UnbindAllPresetGamesCommand;
                    item.CommandParameter = target;
                    item.Visibility = boundCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                    item.IsEnabled = boundCount > 0 && vm.CanManagePresetGameBindings;
                    break;

                case "rename":
                    item.Header = loc["Page_Presets_Rename"];
                    item.Command = vm.RenamePresetCommand;
                    item.CommandParameter = target;
                    item.IsEnabled = vm.CanRenamePreset;
                    break;

                case "duplicate":
                    item.Header = loc["Page_Presets_Duplicate"];
                    item.Command = vm.DuplicatePresetCommand;
                    item.CommandParameter = target;
                    item.IsEnabled = vm.CanDuplicatePreset;
                    break;

                case "delete":
                    item.Header = loc["Page_Presets_Delete"];
                    item.Command = vm.DeletePresetCommand;
                    item.CommandParameter = target;
                    item.IsEnabled = vm.CanDeletePreset;
                    break;
            }
        }
    }

    private void MenuHeader_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item)
        {
            ContextMenuSupport.ScheduleSubmenuPlacement(item);
        }
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match)
            {
                return match;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return null;
    }
}
