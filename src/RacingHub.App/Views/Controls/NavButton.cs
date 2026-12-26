using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RacingHub.App.Views.Controls;

/// <summary>
/// Sidebar navigation button. Keeps normal Button semantics and adds one
/// visual-only state: <see cref="IsKeyboardFocusVisible"/> is true only while
/// keyboard focus was reached through keyboard input. Mouse selection must not
/// leave a focus outline over the selected pill.
/// </summary>
public sealed class NavButton : Button
{
    public static readonly DependencyProperty IsKeyboardFocusVisibleProperty =
        DependencyProperty.Register(
            nameof(IsKeyboardFocusVisible), typeof(bool), typeof(NavButton),
            new PropertyMetadata(false));

    private static bool _lastInputWasKeyboard;
    private bool _subscribed;

    public NavButton()
    {
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        GotKeyboardFocus += (_, _) => UpdateFocusVisibility();
        LostKeyboardFocus += (_, _) => UpdateFocusVisibility();
    }

    public bool IsKeyboardFocusVisible
    {
        get => (bool)GetValue(IsKeyboardFocusVisibleProperty);
        set => SetValue(IsKeyboardFocusVisibleProperty, value);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed)
        {
            InputManager.Current.PreProcessInput += OnPreProcessInput;
            _subscribed = true;
        }
        UpdateFocusVisibility();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed)
        {
            InputManager.Current.PreProcessInput -= OnPreProcessInput;
            _subscribed = false;
        }
    }

    private void OnPreProcessInput(object sender, PreProcessInputEventArgs e)
    {
        switch (e.StagingItem.Input)
        {
            case KeyEventArgs key
                when key.RoutedEvent == Keyboard.PreviewKeyDownEvent
                     || key.RoutedEvent == Keyboard.KeyDownEvent:
            case TextCompositionEventArgs:
                _lastInputWasKeyboard = true;
                break;
            case MouseEventArgs:
            case StylusEventArgs:
            case TouchEventArgs:
                _lastInputWasKeyboard = false;
                break;
        }

        UpdateFocusVisibility();
    }

    private void UpdateFocusVisibility()
    {
        SetCurrentValue(IsKeyboardFocusVisibleProperty, IsKeyboardFocused && _lastInputWasKeyboard);
    }
}
