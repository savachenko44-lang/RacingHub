using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace RacingHub.App.Views.Controls;

/// <summary>
/// Paints the selection background behind the text and switches the text
/// foreground to the on-accent token while a selection is active.
///
/// WPF's TextEditor draws its native selection highlight over the glyphs and
/// ignores SelectionTextBrush, so an opaque SelectionBrush (SelectionOpacity=1)
/// hides the selected text completely. HubTextBox therefore keeps the native
/// SelectionBrush transparent, and this behavior drives the template's
/// SelectionHighlight rectangle plus the Foreground token (both resolve to
/// system Highlight/HighlightText in High Contrast).
/// </summary>
public static class TextBoxSelectionBehavior
{
    private sealed class State
    {
        private readonly TextBox _target;
        private Rectangle? _highlight;
        private bool _foregroundSwapped;
        private bool _inUpdate;

        public State(TextBox target) => _target = target;

        public void Attach()
        {
            _target.SelectionChanged += OnSelectionChanged;
            _target.LayoutUpdated += OnLayoutUpdated;
            _target.SizeChanged += OnSizeChanged;
            _target.GotKeyboardFocus += OnFocusChanged;
            _target.LostKeyboardFocus += OnFocusChanged;
            _target.IsVisibleChanged += OnIsVisibleChanged;
            _target.IsEnabledChanged += OnIsEnabledChanged;
            _target.Loaded += OnLoaded;
            _target.Unloaded += OnUnloaded;
        }

        public void Detach()
        {
            _target.SelectionChanged -= OnSelectionChanged;
            _target.LayoutUpdated -= OnLayoutUpdated;
            _target.SizeChanged -= OnSizeChanged;
            _target.GotKeyboardFocus -= OnFocusChanged;
            _target.LostKeyboardFocus -= OnFocusChanged;
            _target.IsVisibleChanged -= OnIsVisibleChanged;
            _target.IsEnabledChanged -= OnIsEnabledChanged;
            _target.Loaded -= OnLoaded;
            _target.Unloaded -= OnUnloaded;
            ResetVisual();
        }

        private void OnSelectionChanged(object sender, RoutedEventArgs e) => Update();
        private void OnLayoutUpdated(object? sender, EventArgs e) => Update();
        private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Update();
        private void OnFocusChanged(object sender, KeyboardFocusChangedEventArgs e) => Update();
        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => Update();
        private void OnIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e) => Update();

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _ = _target.ApplyTemplate();
            ResolveHighlight();
            Update();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _highlight = null;
            ResetVisual();
        }

        private void ResetVisual()
        {
            if (_highlight is not null)
            {
                _highlight.Visibility = Visibility.Collapsed;
            }

            if (_foregroundSwapped)
            {
                _target.ClearValue(Control.ForegroundProperty);
                _foregroundSwapped = false;
            }
        }

        private void ResolveHighlight()
        {
            _highlight ??= _target.Template?.FindName("SelectionHighlight", _target) as Rectangle;
        }

        private void Update()
        {
            if (_inUpdate)
            {
                return;
            }

            bool active = _target.IsEnabled && _target.IsSelectionActive
                && _target.SelectionLength > 0 && _target.Text.Length > 0;
            if (!active && !_foregroundSwapped
                && (_highlight is null || _highlight.Visibility == Visibility.Collapsed))
            {
                return;
            }

            _inUpdate = true;
            try
            {
                UpdateForeground(active);
                if (active)
                {
                    ResolveHighlight();
                }

                Rectangle? highlight = _highlight;
                if (highlight is null)
                {
                    return;
                }

                if (!active)
                {
                    highlight.Visibility = Visibility.Collapsed;
                    return;
                }

                int start = _target.SelectionStart;
                int end = Math.Min(_target.Text.Length - 1, start + _target.SelectionLength - 1);
                if (end < start)
                {
                    highlight.Visibility = Visibility.Collapsed;
                    return;
                }

                try
                {
                    Rect first = _target.GetRectFromCharacterIndex(start, trailingEdge: false);
                    Rect afterLast = _target.GetRectFromCharacterIndex(end + 1, trailingEdge: true);
                    double left = first.Left - _target.BorderThickness.Left;
                    double top = first.Top - _target.BorderThickness.Top;
                    double width = afterLast.Left - first.Left;
                    if (width <= 0)
                    {
                        Rect last = _target.GetRectFromCharacterIndex(end, trailingEdge: false);
                        width = last.Right - first.Left;
                    }

                    double height = Math.Max(first.Height, afterLast.Height);
                    if (width <= 0 || height <= 0)
                    {
                        highlight.Visibility = Visibility.Collapsed;
                        return;
                    }

                    if (_target.TryFindResource("ActiveSurfaceBrush") is Brush selectionBrush)
                    {
                        highlight.Fill = selectionBrush;
                    }

                    highlight.Width = width;
                    highlight.Height = height;
                    Canvas.SetLeft(highlight, left);
                    Canvas.SetTop(highlight, top);
                    highlight.Visibility = Visibility.Visible;
                }
                catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
                {
                    highlight.Visibility = Visibility.Collapsed;
                }
            }
            finally
            {
                _inUpdate = false;
            }
        }

        private void UpdateForeground(bool active)
        {
            if (active)
            {
                if (!_foregroundSwapped
                    && _target.TryFindResource("OnAccentBrush") is Brush brush)
                {
                    _target.Foreground = brush;
                    _foregroundSwapped = true;
                }
            }
            else if (_foregroundSwapped)
            {
                _target.ClearValue(Control.ForegroundProperty);
                _foregroundSwapped = false;
            }
        }
    }

    private static readonly ConditionalWeakTable<TextBox, State> States = new();

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(TextBoxSelectionBehavior),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element)
        => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value)
        => element.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox textBox)
        {
            return;
        }

        if (e.NewValue is true)
        {
            if (States.TryGetValue(textBox, out _))
            {
                return;
            }

            var state = new State(textBox);
            States.Add(textBox, state);
            state.Attach();
        }
        else if (States.TryGetValue(textBox, out State? state))
        {
            state.Detach();
            States.Remove(textBox);
        }
    }
}
