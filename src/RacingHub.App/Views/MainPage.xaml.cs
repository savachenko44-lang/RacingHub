using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RacingHub.App.ViewModels;
using RacingHub.App.Views.Controls;

namespace RacingHub.App.Views;

/// <summary>
/// Main page (E3): raster wheel, live angle/center, rotation range, quick
/// preset list and the full-width FFB graph. All commands and state live in
/// MainViewModel; the view no longer hosts the torque dialog or syncs a
/// ComboBox selection.
/// </summary>
public partial class MainPage : UserControl
{
    public MainPage()
    {
        InitializeComponent();
    }

    /// <summary>E6 accessibility: keyboard navigation for the virtualized quick
    /// preset ListBox. Arrows/Home/End/Page keys move focus to the matching
    /// realized row button (scrolling it into view first), Enter/Space activates
    /// the selected preset through the existing command, and Tab enters/leaves
    /// the list as a single tab stop.</summary>
    private void QuickPresetList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not ListBox list || DataContext is not MainViewModel vm)
        {
            return;
        }

        if (e.Key is Key.Enter or Key.Space)
        {
            if (CurrentQuickPresetItem(list) is { } item
                && vm.SelectQuickPresetCommand.CanExecute(item))
            {
                vm.SelectQuickPresetCommand.Execute(item);
                e.Handled = true;
            }
            return;
        }

        if (list.Items.Count == 0)
        {
            return;
        }

        int current = CurrentQuickPresetIndex(list);
        int page = Math.Max(1, (int)(list.ActualHeight / 44));
        int next = e.Key switch
        {
            Key.Down => current < 0 ? 0 : Math.Min(list.Items.Count - 1, current + 1),
            Key.Up => current <= 0 ? 0 : current - 1,
            Key.Home => 0,
            Key.End => list.Items.Count - 1,
            Key.PageDown => current < 0 ? Math.Min(list.Items.Count - 1, page - 1) : Math.Min(list.Items.Count - 1, current + page),
            Key.PageUp => current < 0 ? 0 : Math.Max(0, current - page),
            _ => -1,
        };
        if (next < 0)
        {
            return;
        }

        FocusQuickPresetIndex(list, next);
        e.Handled = true;
    }

    private static int CurrentQuickPresetIndex(ListBox list)
    {
        if (Keyboard.FocusedElement is DependencyObject focused)
        {
            for (DependencyObject? node = focused; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is ListBoxItem item)
                {
                    int index = list.ItemContainerGenerator.IndexFromContainer(item);
                    if (index >= 0)
                    {
                        return index;
                    }
                }
            }
        }

        return list.SelectedIndex;
    }

    private static PresetListItemViewModel? CurrentQuickPresetItem(ListBox list)
    {
        int index = CurrentQuickPresetIndex(list);
        if (index >= 0 && index < list.Items.Count && list.Items[index] is PresetListItemViewModel indexed)
        {
            return indexed;
        }

        if (Keyboard.FocusedElement is FrameworkElement { DataContext: PresetListItemViewModel focusedItem })
        {
            return focusedItem;
        }

        return list.SelectedItem as PresetListItemViewModel;
    }

    private void FocusQuickPresetIndex(ListBox list, int index)
    {
        if (list.Items.Count == 0)
        {
            return;
        }

        index = Math.Clamp(index, 0, list.Items.Count - 1);
        list.SelectedIndex = index;
        object item = list.Items[index]!;
        list.ScrollIntoView(item);
        list.UpdateLayout();
        if (TryFocusQuickPresetButton(list, index))
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (list.IsLoaded)
            {
                list.ScrollIntoView(item);
                list.UpdateLayout();
                TryFocusQuickPresetButton(list, index);
            }
        }));
    }

    private static bool TryFocusQuickPresetButton(ListBox list, int index)
    {
        if (list.ItemContainerGenerator.ContainerFromIndex(index) is not DependencyObject container)
        {
            return false;
        }

        NavButton? button = FindDescendant<NavButton>(container);
        return button is not null && button.Focus();
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            T? nested = FindDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
