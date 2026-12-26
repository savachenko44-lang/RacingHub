using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Views;

/// <summary>E6 presets tab: library/search on the left, Base/Preset comparison
/// on the right. All logic lives in MainViewModel/PresetsViewModel. The preset
/// context menu contains only rename/duplicate/delete; game bindings live
/// exclusively in the in-row controls on the Games tab.</summary>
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

        foreach (MenuItem item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Tag as string)
            {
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
