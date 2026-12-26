using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace RacingHub.App.Views.Controls;

/// <summary>
/// Unified numeric editor (E8.6 fix6): the bound value is the <see cref="Value"/>
/// dependency property, while <see cref="TextBox.Text"/> is owned by this control.
/// Commits write the parsed number into <see cref="Value"/> (never into a bound
/// TextBox.Text, which would freeze the display) and rollbacks re-render from
/// <see cref="Value"/>. While a manual edit is unfinished, external Value changes
/// update the property but do not overwrite the text being typed.
/// Focus selection uses handledEventsToo handlers: TextBoxBase marks the mouse
/// events of a focusing click Handled, so plain MouseUp handlers never see them.
/// </summary>
public class NumericValueBox : TextBox
{
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(double?), typeof(NumericValueBox),
            new PropertyMetadata(null, OnValueChanged));

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NumericValueBox box)
        {
            box.OnExternalValueChanged(e.NewValue as double?);
        }
    }

    public static readonly DependencyProperty MinimumProperty =
        DependencyProperty.Register(nameof(Minimum), typeof(double), typeof(NumericValueBox),
            new PropertyMetadata(0.0));

    public static readonly DependencyProperty MaximumProperty =
        DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(NumericValueBox),
            new PropertyMetadata(100.0));

    /// <summary>Decimal entry (Torque dialog): '.'/',' separators, culture-formatted
    /// display. Page editors keep the default integer mode.</summary>
    public static readonly DependencyProperty AllowDecimalProperty =
        DependencyProperty.Register(nameof(AllowDecimal), typeof(bool), typeof(NumericValueBox),
            new PropertyMetadata(false));

    /// <summary>False: Enter/LostFocus never commit (host dialog reads Text on
    /// Apply, Enter falls through to the dialog's default button).</summary>
    public static readonly DependencyProperty AutoCommitProperty =
        DependencyProperty.Register(nameof(AutoCommit), typeof(bool), typeof(NumericValueBox),
            new PropertyMetadata(true));

    private bool _editing;
    private bool _userModified;
    private bool _rendering;
    private bool _committing;
    private bool _selectAllOnMouseUp;
    private readonly MouseButtonEventHandler _windowMouseDownHandler;
    private Window? _hostWindow;
    private Rectangle? _selectionHighlight;
    private bool _selectionForeground;

    public NumericValueBox()
    {
        Focusable = true;
        IsTabStop = true;
        _windowMouseDownHandler = OnWindowPreviewMouseDown;
        // Real mouse input: TextBoxBase handles MouseDown/MouseUp and marks them
        // Handled before instance handlers run, so observe them handledToo.
        AddHandler(PreviewMouseDownEvent, new MouseButtonEventHandler(OnPreviewMouseDown), handledEventsToo: true);
        AddHandler(PreviewMouseUpEvent, new MouseButtonEventHandler(OnPreviewMouseUp), handledEventsToo: true);
        AddHandler(MouseUpEvent, new MouseButtonEventHandler(OnPreviewMouseUp), handledEventsToo: true);
        GotFocus += OnGotFocus;
        LostFocus += OnLostFocus;
        PreviewTextInput += OnPreviewTextInput;
        DataObject.AddPastingHandler(this, OnPasting);
        KeyDown += OnKeyDown;
        TextChanged += OnTextChanged;
        SelectionChanged += (_, _) => UpdateSelectionHighlight();
        LayoutUpdated += (_, _) => UpdateSelectionHighlight();
        SizeChanged += (_, _) => UpdateSelectionHighlight();
        IsVisibleChanged += OnIsVisibleChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null)
        {
            _hostWindow.RemoveHandler(UIElement.PreviewMouseDownEvent, _windowMouseDownHandler);
            _hostWindow.AddHandler(UIElement.PreviewMouseDownEvent, _windowMouseDownHandler, handledEventsToo: true);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _hostWindow?.RemoveHandler(UIElement.PreviewMouseDownEvent, _windowMouseDownHandler);
        _hostWindow = null;
        _selectionHighlight = null;
    }

    /// <summary>Fix6-fix1 / E3-fix2: a click on free page/card surface never
    /// moves keyboard focus away from a TextBox, so observe the window's
    /// tunneling PreviewMouseDown. ANY left click outside this box commits the
    /// pending edit and ends the session; this includes card/grid/ScrollViewer
    /// areas (even when the click target is a focusable container) and
    /// interactive controls. For interactive controls the subsequent natural
    /// LostFocus commit is a no-op because the pending edit was already
    /// committed here, so a value is never written twice.</summary>
    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || (!_editing && !_userModified))
        {
            return;
        }
        if (IsInsideThisBox(e.OriginalSource as DependencyObject))
        {
            return;
        }

        Commit(fromEnter: false);
        if (IsFocused)
        {
            Keyboard.ClearFocus();
        }
        _editing = false;
    }

    private bool IsInsideThisBox(DependencyObject? source)
    {
        for (DependencyObject? p = source; p is not null; p = VisualTreeHelper.GetParent(p))
        {
            if (ReferenceEquals(p, this))
            {
                return true;
            }
        }
        return false;
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _selectionHighlight = GetTemplateChild("SelectionHighlight") as Rectangle;
        UpdateSelectionHighlight();
    }

    /// <summary>Fix6-fix1: the native selection highlight is drawn over the
    /// glyphs, so at full opacity it would bury the digits in the highlight
    /// colour. The style therefore makes the native SelectionBrush transparent
    /// and this accent rectangle (behind the text) paints the selection
    /// background, while ApplySelectionForeground puts pure dark glyphs on
    /// top — pure accent background with pure dark digits, verified by pixels.</summary>
    /// <summary>Fix6-fix1: TextEditor paints selected glyphs with Foreground
    /// (SelectionTextBrush is not honoured by the renderer), so while the whole
    /// number is selected Foreground swaps to the on-accent brush (pure dark
    /// digits on the accent rectangle) and ClearValue restores the style
    /// foreground afterwards. Partial selections keep the normal foreground.</summary>
    private void ApplySelectionForeground(bool dark)
    {
        if (dark && !_selectionForeground)
        {
            if (TryFindResource("OnAccentBrush") is System.Windows.Media.Brush brush)
            {
                Foreground = brush;
                _selectionForeground = true;
            }
        }
        else if (!dark && _selectionForeground)
        {
            ClearValue(ForegroundProperty);
            _selectionForeground = false;
        }
    }

    private void UpdateSelectionHighlight()
    {
        // E22.2 D22-13: LayoutUpdated fires for every layout pass on all ~40
        // instances; when there is nothing selected and no highlight to clear,
        // avoid per-pass property/template work.
        if (!IsSelectionActive && !_selectionForeground
            && (_selectionHighlight is null || _selectionHighlight.Visibility == Visibility.Collapsed))
        {
            return;
        }

        bool fullSelection = IsSelectionActive && Text.Length > 0
            && SelectionStart == 0 && SelectionLength == Text.Length;
        ApplySelectionForeground(fullSelection);
        if (_selectionHighlight is null)
        {
            return;
        }
        try
        {
            if (!IsSelectionActive || SelectionLength == 0 || Text.Length == 0)
            {
                _selectionHighlight.Visibility = Visibility.Collapsed;
                return;
            }
            int end = Math.Min(Text.Length - 1, SelectionStart + SelectionLength - 1);
            if (end < SelectionStart)
            {
                _selectionHighlight.Visibility = Visibility.Collapsed;
                return;
            }
            Rect first = GetRectFromCharacterIndex(SelectionStart, trailingEdge: false);
            // Right edge via the caret position after the last selected char:
            // the rect of the last char itself can end inside its glyph run.
            Rect afterLast = GetRectFromCharacterIndex(end + 1, trailingEdge: true);
            double left = first.Left - BorderThickness.Left;
            double top = first.Top - BorderThickness.Top;
            double width = afterLast.Left - first.Left;
            if (width <= 0)
            {
                Rect last = GetRectFromCharacterIndex(end, trailingEdge: false);
                width = last.Right - first.Left;
            }
            double height = Math.Max(first.Height, afterLast.Height);
            if (width <= 0 || height <= 0)
            {
                _selectionHighlight.Visibility = Visibility.Collapsed;
                return;
            }
            _selectionHighlight.Width = width;
            _selectionHighlight.Height = height;
            Canvas.SetLeft(_selectionHighlight, left);
            Canvas.SetTop(_selectionHighlight, top);
            _selectionHighlight.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
        {
            _selectionHighlight.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>True between focus gain and the matching commit (Enter, focus loss or outside click).</summary>
    public bool IsEditing => _editing;

    public double? Value
    {
        get => (double?)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public bool AllowDecimal
    {
        get => (bool)GetValue(AllowDecimalProperty);
        set => SetValue(AllowDecimalProperty, value);
    }

    public bool AutoCommit
    {
        get => (bool)GetValue(AutoCommitProperty);
        set => SetValue(AutoCommitProperty, value);
    }

    /// <summary>Full committed-value validation (Enter/LostFocus/visibility loss).</summary>
    public static bool TryParseInRange(string? text, double minimum, double maximum, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)
            || !long.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long parsed))
        {
            return false;
        }
        value = parsed;
        return parsed >= minimum && parsed <= maximum;
    }

    /// <summary>Typing/paste gate: empty and lone-sign intermediates are allowed
    /// while editing; candidates above Maximum are rejected up front and, on a
    /// final commit, candidates below Minimum are rejected too.</summary>
    public static bool IsAcceptableCandidate(string candidate, double minimum, double maximum, bool finalCommit)
    {
        if (candidate.Length == 0 || candidate == "-")
        {
            return !finalCommit;
        }
        if (!long.TryParse(candidate, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long parsed))
        {
            return false;
        }
        if (parsed > maximum)
        {
            return false;
        }
        return finalCommit ? parsed >= minimum : parsed >= 0 || minimum < 0;
    }

    private void OnExternalValueChanged(double? newValue)
    {
        if (_committing)
        {
            return; // Commit renders explicitly after setting Value.
        }
        if (_userModified)
        {
            return; // Shield unfinished manual input; the DP already holds the new value.
        }
        bool wasAllSelected = Text.Length > 0 && SelectionStart == 0 && SelectionLength == Text.Length;
        Render(newValue);
        if (_editing && IsFocused && wasAllSelected && Text.Length > 0)
        {
            SelectAll();
        }
    }

    private void Render(double? value)
    {
        _rendering = true;
        try
        {
            // Text is owned by this control (Value is the bound DP), so writing
            // it can never mask or freeze an external binding.
            Text = value is { } v ? FormatValue(v) : "—";
        }
        finally
        {
            _rendering = false;
        }
    }

    private string FormatValue(double value)
        => AllowDecimal
            ? value.ToString("0.################", CultureInfo.CurrentUICulture)
            : Math.Round(value).ToString("0", CultureInfo.InvariantCulture);

    private bool TryParseDecimalInRange(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)
            || !double.TryParse(text.Trim().Replace(',', '.'),
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out value))
        {
            return false;
        }
        return value >= Minimum && value <= Maximum;
    }

    private bool IsAcceptableDecimalCandidate(string candidate, bool finalCommit)
    {
        if (candidate.Length == 0 || candidate is "-" or "," or "." or "-," or "-.")
        {
            return !finalCommit;
        }
        if (candidate.Count(c => c is '.' or ',') > 1
            || !double.TryParse(candidate.Replace(',', '.'),
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out double parsed))
        {
            return false;
        }
        if (parsed > Maximum)
        {
            return false;
        }
        return finalCommit ? parsed >= Minimum : parsed >= 0 || Minimum < 0;
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_rendering && (_editing || IsFocused))
        {
            _userModified = true;
        }
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            // Keyboard focus, not logical focus: after a free-space click
            // (ClearFocus) the next click is a fresh first click and selects.
            _selectAllOnMouseUp = !IsKeyboardFocused;
            if (IsEnabled && !IsKeyboardFocused)
            {
                // E3 fix: an editable numeric box must take keyboard focus on
                // the first left click even when the click lands on template
                // chrome (border/host) rather than directly on text glyphs.
                Focus();
            }
        }
    }

    private void OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_selectAllOnMouseUp || e.ChangedButton != MouseButton.Left)
        {
            return;
        }
        _selectAllOnMouseUp = false;
        if (IsFocused)
        {
            SelectAll();
            ScheduleDeferredSelectAll();
        }
    }

    private void OnGotFocus(object sender, RoutedEventArgs e)
    {
        _editing = true;
        _userModified = false;
        if (!_selectAllOnMouseUp && IsFocused)
        {
            SelectAll();
        }
        ScheduleDeferredSelectAll();
    }

    private void ScheduleDeferredSelectAll()
    {
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (IsFocused && _editing && !_userModified && Text.Length > 0)
                {
                    SelectAll();
                }
            });
        }
        catch (InvalidOperationException)
        {
            // No dispatcher (design-time/host teardown): immediate selection above stands.
        }
    }

    private void OnLostFocus(object sender, RoutedEventArgs e)
    {
        _selectAllOnMouseUp = false;
        Commit(fromEnter: false);
        _editing = false;
        ApplySelectionForeground(false);
        UpdateSelectionHighlight();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // Collapsing a focused page/box raises no LostFocus; commit the same way.
        if (e.NewValue is false && (_editing || _userModified))
        {
            Commit(fromEnter: false);
            _editing = false;
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && AutoCommit)
        {
            e.Handled = true;
            Commit(fromEnter: true);
        }
    }

    private void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        string candidate = CandidateText(this, e.Text);
        e.Handled = AllowDecimal
            ? !IsAcceptableDecimalCandidate(candidate, finalCommit: false)
            : !IsAcceptableCandidate(candidate, Minimum, Maximum, finalCommit: false);
    }

    private void OnPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (!e.DataObject.GetDataPresent(DataFormats.Text)
            || e.SourceDataObject?.GetData(DataFormats.Text) is not string pasted)
        {
            e.CancelCommand();
            return;
        }
        string candidate = CandidateText(this, pasted);
        bool acceptable = AllowDecimal
            ? IsAcceptableDecimalCandidate(candidate, finalCommit: true)
            : IsAcceptableCandidate(candidate, Minimum, Maximum, finalCommit: true);
        if (!acceptable && candidate is not ("" or "-" or "," or "." or "-," or "-."))
        {
            e.CancelCommand();
        }
    }

    private static string CandidateText(TextBox textBox, string insert)
    {
        int start = Math.Min(textBox.SelectionStart, textBox.Text.Length);
        int length = Math.Min(textBox.SelectionLength, textBox.Text.Length - start);
        return textBox.Text.Remove(start, length).Insert(start, insert);
    }

    /// <summary>Single commit path for Enter, LostFocus and visibility loss.
    /// Unmodified sessions are a no-op re-render of the latest external value
    /// (Tabbing through never re-applies a stale number); modified text is
    /// parsed — valid values go to <see cref="Value"/>, invalid text rolls
    /// back to it silently (no view-model change, hence no HID write).</summary>
    private bool TryParseCommitted(out double value)
        => AllowDecimal
            ? TryParseDecimalInRange(Text, out value)
            : TryParseInRange(Text, Minimum, Maximum, out value);

    private void Commit(bool fromEnter)
    {
        if (!AutoCommit || _committing)
        {
            return;
        }
        _committing = true;
        try
        {
            bool wasModified = _userModified;
            _userModified = false;
            if (!wasModified || !IsEnabled)
            {
                Render(Value);
            }
            else if (TryParseCommitted(out double committedValue))
            {
                double committed = AllowDecimal ? committedValue : Math.Round(committedValue);
                if (Value != committed)
                {
                    Value = committed;
                }
                Render(committed);
            }
            else
            {
                Render(Value);
            }
        }
        finally
        {
            _committing = false;
        }
        if (fromEnter)
        {
            // E3-fix4: Enter confirmation behaves like a click outside the
            // field: drop the text selection and release keyboard focus. The
            // natural LostFocus commit below is a no-op because _userModified
            // was already cleared by this commit (no duplicate write).
            Select(0, 0);
            if (IsFocused)
            {
                Keyboard.ClearFocus();
            }
            _editing = false;
        }
    }
}
