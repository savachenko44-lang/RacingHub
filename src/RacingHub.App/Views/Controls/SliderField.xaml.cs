using System.Windows;
using System.Windows.Controls;

namespace RacingHub.App.Views.Controls;

/// <summary>Label + slider + numeric value box row (E8.6). The number editor is
/// the shared <see cref="NumericValueBox"/> (fix6): this control only keeps the
/// slider/DP surface and immediate thumb sync.</summary>
public partial class SliderField : UserControl
{
    public static readonly DependencyProperty LabelTextProperty =
        DependencyProperty.Register(nameof(LabelText), typeof(string), typeof(SliderField), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(double), typeof(SliderField),
            new PropertyMetadata(0.0, OnValueChanged));

    // PRO ranges: the slider is synced OneWay from this DP (guarded
    // code sync back), so a value above the slider range (MotionRange PRO
    // >1080) pins the thumb at the far right without the slider's coerced
    // value ever writing back, clamping or queueing a write.
    private bool _syncingSlider;

    // False until the template/binding has settled: the slider's transient
    // initial value (0) must never write back into the DP before the first
    // DP->slider sync (a preset Value would otherwise be reset to 0).
    private bool _sliderSyncedOnce;

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // Immediate thumb sync: programmatic/text commits move the slider now,
        // not only after the page is recreated. SetCurrentValue (fix5) pushes
        // the value without creating a local value; the guard stops the
        // slider's own coerced ValueChanged from writing back into the DP.
        if (d is SliderField field && field.ValueSlider is not null)
        {
            double value = (double)e.NewValue;
            if (field.ValueSlider.Value != value)
            {
                field._syncingSlider = true;
                try
                {
                    field.ValueSlider.SetCurrentValue(Slider.ValueProperty, value);
                }
                finally
                {
                    field._syncingSlider = false;
                }
            }
        }
    }

    private void OnSliderValueChanged(object sender, System.Windows.RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingSlider)
        {
            return;
        }

        if (!_sliderSyncedOnce)
        {
            if (e.NewValue == Value)
            {
                _sliderSyncedOnce = true;
            }

            return;
        }

        if (Value != e.NewValue)
        {
            Value = e.NewValue;
        }
    }

    private static void OnRangeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => (d as SliderField)?.SyncNumericMaximum();

    private static void OnInlineLayoutChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => (d as SliderField)?.UpdateLabelColumnWidth();

    private void UpdateLabelColumnWidth()
    {
        if (LabelColumn is null)
        {
            return;
        }

        LabelColumn.Width = InlineLabel
            ? new GridLength(Math.Max(0, LabelColumnWidth))
            : GridLength.Auto;
    }

    private void SyncNumericMaximum()
    {
        if (ValueTextBox is not null)
        {
            ValueTextBox.Maximum = InputMaximum > 0 ? InputMaximum : Maximum;
        }
    }

    public static readonly DependencyProperty MinimumProperty =
        DependencyProperty.Register(nameof(Minimum), typeof(double), typeof(SliderField), new PropertyMetadata(0.0));

    /// <summary>Slider range maximum (thumb travel). For MotionRange this stays
    /// 1080 on both licenses while InputMaximum carries the license bound.</summary>
    public static readonly DependencyProperty MaximumProperty =
        DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(SliderField),
            new PropertyMetadata(100.0, OnRangeChanged));

    /// <summary>Numeric-input maximum; 0 means "use Maximum". Lets MotionRange
    /// PRO accept 2700 by typing while its slider still spans 180-1080.</summary>
    public static readonly DependencyProperty InputMaximumProperty =
        DependencyProperty.Register(nameof(InputMaximum), typeof(double), typeof(SliderField),
            new PropertyMetadata(0.0, OnRangeChanged));

    public static readonly DependencyProperty ValueTextProperty =
        DependencyProperty.Register(nameof(ValueText), typeof(string), typeof(SliderField), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ShowLabelProperty =
        DependencyProperty.Register(nameof(ShowLabel), typeof(bool), typeof(SliderField), new PropertyMetadata(true));

    public static readonly DependencyProperty TrackHeightProperty =
        DependencyProperty.Register(nameof(TrackHeight), typeof(double), typeof(SliderField), new PropertyMetadata(10.0));

    public static readonly DependencyProperty ThumbSizeProperty =
        DependencyProperty.Register(nameof(ThumbSize), typeof(double), typeof(SliderField), new PropertyMetadata(22.0));

    public static readonly DependencyProperty ValueFontSizeProperty =
        DependencyProperty.Register(nameof(ValueFontSize), typeof(double), typeof(SliderField), new PropertyMetadata(26.0));

    public static readonly DependencyProperty ValueBoxHeightProperty =
        DependencyProperty.Register(nameof(ValueBoxHeight), typeof(double), typeof(SliderField), new PropertyMetadata(48.0));

    public static readonly DependencyProperty ValueBoxWidthProperty =
        DependencyProperty.Register(nameof(ValueBoxWidth), typeof(double), typeof(SliderField), new PropertyMetadata(140.0));

    public static readonly DependencyProperty LabelFontSizeProperty =
        DependencyProperty.Register(nameof(LabelFontSize), typeof(double), typeof(SliderField), new PropertyMetadata(24.0));

    /// <summary>E8.6: show the PRO lock adornment instead of the numeric value (Light only).</summary>
    public static readonly DependencyProperty IsProLockedProperty =
        DependencyProperty.Register(nameof(IsProLocked), typeof(bool), typeof(SliderField), new PropertyMetadata(false));

    /// <summary>Device disconnected: value box shows a dash instead of a stale number.</summary>
    public static readonly DependencyProperty IsDisconnectedProperty =
        DependencyProperty.Register(nameof(IsDisconnected), typeof(bool), typeof(SliderField), new PropertyMetadata(false));

    /// <summary>E3: place label, slider and value box in one horizontal row
    /// (label uses the muted secondary label style; slider fills the middle).
    /// The fixed label column keeps slider/value columns aligned across rows in
    /// a parameter group (reusable E4 variant).</summary>
    public static readonly DependencyProperty InlineLabelProperty =
        DependencyProperty.Register(nameof(InlineLabel), typeof(bool), typeof(SliderField),
            new PropertyMetadata(false, OnInlineLayoutChanged));

    /// <summary>Width of the label column when <see cref="InlineLabel"/> is on.
    /// All fields in a group should share this value for column alignment.</summary>
    public static readonly DependencyProperty LabelColumnWidthProperty =
        DependencyProperty.Register(nameof(LabelColumnWidth), typeof(double), typeof(SliderField),
            new PropertyMetadata(170.0, OnInlineLayoutChanged));

    public SliderField()
    {
        InitializeComponent();
        ValueSlider.ValueChanged += OnSliderValueChanged;
        Loaded += (_, _) => _sliderSyncedOnce = true;
        SyncNumericMaximum();
        UpdateLabelColumnWidth();
    }

    /// <summary>Full committed-value validation (delegates to the shared numeric editor).</summary>
    public static bool TryParseInRange(string? text, double minimum, double maximum, out double value)
        => NumericValueBox.TryParseInRange(text, minimum, maximum, out value);

    /// <summary>Typing/paste gate (delegates to the shared numeric editor).</summary>
    public static bool IsAcceptableCandidate(string candidate, double minimum, double maximum, bool finalCommit)
        => NumericValueBox.IsAcceptableCandidate(candidate, minimum, maximum, finalCommit);

    public string LabelText
    {
        get => (string)GetValue(LabelTextProperty);
        set => SetValue(LabelTextProperty, value);
    }

    public double Value
    {
        get => (double)GetValue(ValueProperty);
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

    public double InputMaximum
    {
        get => (double)GetValue(InputMaximumProperty);
        set => SetValue(InputMaximumProperty, value);
    }

    public string ValueText
    {
        get => (string)GetValue(ValueTextProperty);
        set => SetValue(ValueTextProperty, value);
    }

    public bool ShowLabel
    {
        get => (bool)GetValue(ShowLabelProperty);
        set => SetValue(ShowLabelProperty, value);
    }

    public double TrackHeight
    {
        get => (double)GetValue(TrackHeightProperty);
        set => SetValue(TrackHeightProperty, value);
    }

    public double ThumbSize
    {
        get => (double)GetValue(ThumbSizeProperty);
        set => SetValue(ThumbSizeProperty, value);
    }

    public double ValueFontSize
    {
        get => (double)GetValue(ValueFontSizeProperty);
        set => SetValue(ValueFontSizeProperty, value);
    }

    public double ValueBoxHeight
    {
        get => (double)GetValue(ValueBoxHeightProperty);
        set => SetValue(ValueBoxHeightProperty, value);
    }

    public double ValueBoxWidth
    {
        get => (double)GetValue(ValueBoxWidthProperty);
        set => SetValue(ValueBoxWidthProperty, value);
    }

    public double LabelFontSize
    {
        get => (double)GetValue(LabelFontSizeProperty);
        set => SetValue(LabelFontSizeProperty, value);
    }

    public bool IsProLocked
    {
        get => (bool)GetValue(IsProLockedProperty);
        set => SetValue(IsProLockedProperty, value);
    }

    public bool IsDisconnected
    {
        get => (bool)GetValue(IsDisconnectedProperty);
        set => SetValue(IsDisconnectedProperty, value);
    }

    public bool InlineLabel
    {
        get => (bool)GetValue(InlineLabelProperty);
        set => SetValue(InlineLabelProperty, value);
    }

    public double LabelColumnWidth
    {
        get => (double)GetValue(LabelColumnWidthProperty);
        set => SetValue(LabelColumnWidthProperty, value);
    }
}
