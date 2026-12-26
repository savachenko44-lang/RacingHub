using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RacingHub.App.Views.Controls;

/// <summary>Label + approved toggle-switch row (E8.3 read-only display; standard for all pages).</summary>
public partial class ToggleField : UserControl
{
    public static readonly DependencyProperty LabelTextProperty =
        DependencyProperty.Register(nameof(LabelText), typeof(string), typeof(ToggleField), new PropertyMetadata(string.Empty));
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(bool), typeof(ToggleField), new PropertyMetadata(false, OnValueChanged));

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ToggleField t)
        {
            t.ApplyState();
        }
    }
    public static readonly DependencyProperty OnTextProperty =
        DependencyProperty.Register(nameof(OnText), typeof(string), typeof(ToggleField), new PropertyMetadata("On"));
    public static readonly DependencyProperty OffTextProperty =
        DependencyProperty.Register(nameof(OffText), typeof(string), typeof(ToggleField), new PropertyMetadata("Off"));
    public static readonly DependencyProperty LabelFontSizeProperty =
        DependencyProperty.Register(nameof(LabelFontSize), typeof(double), typeof(ToggleField), new PropertyMetadata(24.0));
    public static readonly DependencyProperty TextSizeProperty =
        DependencyProperty.Register(nameof(TextSize), typeof(double), typeof(ToggleField), new PropertyMetadata(20.0));
    public static readonly DependencyProperty TrackWidthProperty =
        DependencyProperty.Register(nameof(TrackWidth), typeof(double), typeof(ToggleField), new PropertyMetadata(64.0));
    public static readonly DependencyProperty TrackHeightProperty =
        DependencyProperty.Register(nameof(TrackHeight), typeof(double), typeof(ToggleField),
            new PropertyMetadata(32.0, (d, _) => (d as ToggleField)?.UpdateCornerRadius()));
    public static readonly DependencyProperty ThumbSizeProperty =
        DependencyProperty.Register(nameof(ThumbSize), typeof(double), typeof(ToggleField), new PropertyMetadata(24.0));

    /// <summary>Device disconnected: unknown state — dash instead of On/Off, thumb centered grey.</summary>
    public static readonly DependencyProperty IsDisconnectedProperty =
        DependencyProperty.Register(nameof(IsDisconnected), typeof(bool), typeof(ToggleField),
            new PropertyMetadata(false, (d, _) => (d as ToggleField)?.ApplyState()));

    /// <summary>E2: the actual device value is outside the legitimate set for
    /// this toggle (neutral unknown) — same dash rendering as disconnected.
    /// Clicking sets Value=true; for immediate toggles that is a repair to On,
    /// while deferred toggles (ForceEnabled) still go through their exact-pair
    /// eligibility and may honestly refuse with the usual error display.</summary>
    public static readonly DependencyProperty IsUnknownProperty =
        DependencyProperty.Register(nameof(IsUnknown), typeof(bool), typeof(ToggleField),
            new PropertyMetadata(false, (d, _) => (d as ToggleField)?.ApplyState()));

    public ToggleField()
    {
        InitializeComponent();
        Focusable = true;
        IsTabStop = true;
        UpdateCornerRadius();
        ApplyState();
        // E8.6: the switch is interactive — clicking the pill toggles Value
        // (TwoWay bindings then carry the change to the view model).
        PillGrid.MouseLeftButtonUp += (_, _) =>
        {
            if (IsEnabled)
            {
                Value = !Value;
            }
        };
        // Keyboard accessibility: the switch is reachable by Tab and toggled
        // with Space/Enter without changing the approved visual appearance.
        PreviewKeyDown += (_, e) =>
        {
            if (!IsEnabled || e.Key is not (Key.Space or Key.Enter) || Keyboard.Modifiers != ModifierKeys.None)
            {
                return;
            }

            Value = !Value;
            e.Handled = true;
        };
    }

    private void UpdateCornerRadius()
    {
        // Pill radius must be exactly half the track height; a larger fixed radius
        // (16 on a 28 DIP track) clips the bottom border segment (E8.3-fix3).
        // MinHeight makes the measured slot equal the arranged pill slot
        // (track + 1 DIP inset top/bottom); without it the slot was measured
        // 2 DIP short and the panel Border clipped the pill bottom (fix3).
        // E22.2 D22-13: TrackHeight is token-bound and changes on every width
        // step; skip redundant DP writes that would invalidate measure.
        if (TrackRect is not null)
        {
            double radius = TrackHeight / 2;
            if (TrackRect.RadiusX != radius)
            {
                TrackRect.RadiusX = radius;
            }

            if (TrackRect.RadiusY != radius)
            {
                TrackRect.RadiusY = radius;
            }
        }

        if (PillGrid is not null)
        {
            if (PillGrid.Height != TrackHeight)
            {
                PillGrid.Height = TrackHeight;
            }

            double minHeight = TrackHeight + 2;
            if (MinHeight != minHeight)
            {
                MinHeight = minHeight;
            }
        }
    }

    private void ApplyState()
    {
        if (IsDisconnected || IsUnknown)
        {
            if (Application.Current?.Resources["InputBrush"] is System.Windows.Media.Brush inputBrush
                && Application.Current.Resources["InputBorderBrush"] is System.Windows.Media.Brush borderBrush
                && Application.Current.Resources["SecondaryTextBrush"] is System.Windows.Media.Brush secondaryBrush)
            {
                TrackRect.Fill = inputBrush;
                TrackRect.Stroke = borderBrush;
                ThumbEllipse.Fill = secondaryBrush;
            }
            ThumbEllipse.HorizontalAlignment = HorizontalAlignment.Center;
            OnTextBlock.Visibility = Visibility.Collapsed;
            OffTextBlock.Visibility = Visibility.Collapsed;
            DashTextBlock.Visibility = Visibility.Visible;
            return;
        }

        DashTextBlock.Visibility = Visibility.Collapsed;
        bool on = Value;
        if (Application.Current?.Resources["ActiveSurfaceBrush"] is System.Windows.Media.Brush active
            && Application.Current.Resources["AccentBrush"] is System.Windows.Media.Brush accent
            && Application.Current.Resources["InputBrush"] is System.Windows.Media.Brush input
            && Application.Current.Resources["OnAccentBrush"] is System.Windows.Media.Brush onAccent
            && Application.Current.Resources["SecondaryTextBrush"] is System.Windows.Media.Brush secondary
            && Application.Current.Resources["InputBorderBrush"] is System.Windows.Media.Brush border)
        {
            TrackRect.Fill = on ? active : input;
            TrackRect.Stroke = on ? accent : border;
            ThumbEllipse.Fill = on ? onAccent : secondary;
        }

        ThumbEllipse.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        OnTextBlock.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        OffTextBlock.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
    }

    public string LabelText { get => (string)GetValue(LabelTextProperty); set => SetValue(LabelTextProperty, value); }
    public bool Value { get => (bool)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public string OnText { get => (string)GetValue(OnTextProperty); set => SetValue(OnTextProperty, value); }
    public string OffText { get => (string)GetValue(OffTextProperty); set => SetValue(OffTextProperty, value); }
    public double LabelFontSize { get => (double)GetValue(LabelFontSizeProperty); set => SetValue(LabelFontSizeProperty, value); }
    public double TextSize { get => (double)GetValue(TextSizeProperty); set => SetValue(TextSizeProperty, value); }
    public double TrackWidth { get => (double)GetValue(TrackWidthProperty); set => SetValue(TrackWidthProperty, value); }
    public double TrackHeight { get => (double)GetValue(TrackHeightProperty); set => SetValue(TrackHeightProperty, value); }
    public double ThumbSize { get => (double)GetValue(ThumbSizeProperty); set => SetValue(ThumbSizeProperty, value); }
    public bool IsDisconnected { get => (bool)GetValue(IsDisconnectedProperty); set => SetValue(IsDisconnectedProperty, value); }
    public bool IsUnknown { get => (bool)GetValue(IsUnknownProperty); set => SetValue(IsUnknownProperty, value); }
}
