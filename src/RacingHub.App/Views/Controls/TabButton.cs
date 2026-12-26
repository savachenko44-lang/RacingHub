using System.Windows;
using System.Windows.Controls;

namespace RacingHub.App.Views.Controls;

/// <summary>
/// Visual-only tab button used by the 0.5.0 design system. It adds a single
/// selected-state dependency property on top of Button so tab strips share one
/// template without duplicating local DataTrigger styles. Commands and page
/// navigation stay exactly where they are (E1 adds no behaviour).
/// </summary>
public sealed class TabButton : Button
{
    public static readonly DependencyProperty IsSelectedProperty =
        DependencyProperty.Register(
            nameof(IsSelected), typeof(bool), typeof(TabButton),
            new PropertyMetadata(false));

    public bool IsSelected
    {
        get => (bool)GetValue(IsSelectedProperty);
        set => SetValue(IsSelectedProperty, value);
    }
}
