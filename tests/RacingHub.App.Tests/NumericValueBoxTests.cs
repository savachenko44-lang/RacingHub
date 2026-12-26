using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RacingHub.App.Views.Controls;

namespace RacingHub.App.Tests;

/// <summary>
/// E8.6 fix6 gate tests: the audit experiments that proved numeric-editor
/// binding poisoning (SetValue over a OneWay Text binding froze the number
/// after the first manual commit) and focusing-click selection loss must
/// never regress. Real OS mouse/keyboard proof is done on the isolated bench;
/// these tests pin binding liveness after every commit kind, background-update
/// shielding, and the focused/selection visuals.
/// </summary>
[Collection("WpfSta")]
public sealed class NumericValueBoxTests
{
    private static void PumpMs(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(ms),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static T? FindByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is FrameworkElement fe && fe.FindName(name) is T byName)
        {
            return byName;
        }
        if (root is T candidate && candidate.Name == name)
        {
            return candidate;
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = FindByName<T>(VisualTreeHelper.GetChild(root, i), name);
            if (found is not null)
            {
                return found;
            }
        }
        return null;
    }

    private static void RaiseEnter(UIElement source)
        => source.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(source), 0, Key.Enter)
        {
            RoutedEvent = UIElement.KeyDownEvent,
            Source = source,
        });

    private static void RaiseLostFocus(UIElement source)
        => source.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent) { Source = source });

    private static SliderField ShowField(Window window, double minimum, double maximum, double value)
    {
        var field = new SliderField { Minimum = minimum, Maximum = maximum, Value = value };
        window.Content = field;
        window.Width = 440;
        window.Height = 140;
        window.Show();
        PumpMs(300);
        return field;
    }

    [Fact]
    public void SliderField_BindingLiveness_AfterEnterCommit_FollowsProgrammaticAndSlider()
    {
        StaTestHost.Run(() =>
        {
            var window = new Window();
            SliderField field = ShowField(window, 0, 100, 50);
            var textBox = FindByName<TextBox>(field, "ValueTextBox")!;
            var slider = FindByName<Slider>(field, "ValueSlider")!;

            // Audit experiment 1: after one manual Enter commit the number must
            // keep following every other source (it used to freeze at "72").
            textBox.Focus();
            textBox.Text = "72";
            RaiseEnter(textBox);
            Assert.Equal(72, field.Value);
            Assert.Equal(72, slider.Value);
            Assert.Equal("72", textBox.Text);

            field.Value = 33;
            PumpMs(200);
            Assert.Equal("33", textBox.Text);
            Assert.Equal(33, slider.Value);

            slider.Value = 44;
            PumpMs(200);
            Assert.Equal(44, field.Value);
            Assert.Equal("44", textBox.Text);

            field.Value = 55;
            PumpMs(200);
            Assert.Equal("55", textBox.Text);
            Assert.Equal(55, slider.Value);

            window.Close();
        });
    }

    [Fact]
    public void Enter_CommitAndInvalidRollback_ClearSelectionAndFocus_NoSecondWriteOnLostFocus()
    {
        StaTestHost.Run(() =>
        {
            var window = new Window();
            SliderField field = ShowField(window, 0, 100, 50);
            var textBox = FindByName<TextBox>(field, "ValueTextBox")!;
            var valueChanges = new List<double>();
            DependencyPropertyDescriptor dpd = DependencyPropertyDescriptor.FromProperty(
                SliderField.ValueProperty, typeof(SliderField));
            dpd.AddValueChanged(field, (_, _) => valueChanges.Add(field.Value));

            textBox.Focus();
            PumpMs(100);
            textBox.Text = "72";
            RaiseEnter(textBox);
            Assert.Equal(72, field.Value);
            Assert.Equal("72", textBox.Text);
            Assert.False(textBox.IsKeyboardFocused, "Enter must clear keyboard focus");
            Assert.Equal(0, textBox.SelectionLength);
            Assert.Equal(1, valueChanges.Count(v => v == 72));

            // Natural LostFocus after Enter must not write the value again.
            RaiseLostFocus(textBox);
            Assert.Equal(1, valueChanges.Count(v => v == 72));

            // Invalid Enter rolls back, clears selection/focus and writes nothing.
            int changesBeforeInvalid = valueChanges.Count;
            textBox.Focus();
            PumpMs(100);
            textBox.Text = "9999";
            RaiseEnter(textBox);
            Assert.Equal(72, field.Value);
            Assert.Equal("72", textBox.Text);
            Assert.False(textBox.IsKeyboardFocused, "invalid Enter must also clear keyboard focus");
            Assert.Equal(0, textBox.SelectionLength);
            RaiseLostFocus(textBox);
            Assert.Equal(changesBeforeInvalid, valueChanges.Count);

            window.Close();
        });
    }

    [Fact]
    public void SliderField_BindingLiveness_AfterLostFocusInvalidAndNoopCommits()
    {
        StaTestHost.Run(() =>
        {
            var window = new Window();
            SliderField field = ShowField(window, 0, 100, 50);
            var textBox = FindByName<TextBox>(field, "ValueTextBox")!;
            var slider = FindByName<Slider>(field, "ValueSlider")!;

            // No-op commit (Tab through without typing) must not poison the box:
            // audit showed a following track click (77.4) left the number at "50".
            textBox.Focus();
            PumpMs(150);
            RaiseLostFocus(textBox);
            Assert.Equal(50, field.Value);
            field.Value = 33;
            PumpMs(200);
            Assert.Equal("33", textBox.Text);

            // Invalid commit rolls back and the binding stays alive afterwards.
            textBox.Focus();
            textBox.Text = "9999";
            RaiseLostFocus(textBox);
            Assert.Equal(33, field.Value);
            Assert.Equal("33", textBox.Text);
            slider.Value = 77.4;
            PumpMs(200);
            Assert.Equal("77", textBox.Text);

            // A following valid manual commit still works (and stays live).
            textBox.Focus();
            textBox.Text = "66";
            RaiseLostFocus(textBox);
            Assert.Equal(66, field.Value);
            Assert.Equal(66, slider.Value);
            field.Value = 21;
            PumpMs(200);
            Assert.Equal("21", textBox.Text);

            window.Close();
        });
    }

    [Fact]
    public void SliderField_AlternatingManualAndSlider_RoundsStaySynced()
    {
        StaTestHost.Run(() =>
        {
            var window = new Window();
            SliderField field = ShowField(window, 0, 100, 10);
            var textBox = FindByName<TextBox>(field, "ValueTextBox")!;
            var slider = FindByName<Slider>(field, "ValueSlider")!;

            foreach ((string typed, double sliderTo, bool commitWithEnter) in new[]
                     {
                         ("20", 30.0, true),
                         ("40", 55.0, false),
                         ("60", 90.0, true),
                     })
            {
                textBox.Focus();
                textBox.Text = typed;
                if (commitWithEnter)
                {
                    RaiseEnter(textBox);
                }
                else
                {
                    RaiseLostFocus(textBox);
                }
                PumpMs(150);
                Assert.Equal(double.Parse(typed), field.Value);
                Assert.Equal(typed, textBox.Text);

                slider.Value = sliderTo;
                PumpMs(150);
                Assert.Equal(sliderTo, field.Value);
                Assert.Equal(sliderTo.ToString("0"), textBox.Text);
                Assert.Equal(sliderTo, slider.Value);
            }

            window.Close();
        });
    }

    [Fact]
    public void TwoSliderFields_SequentialManualEdits_DoNotFreezeEachOther()
    {
        StaTestHost.Run(() =>
        {
            var window = new Window { Width = 440, Height = 260 };
            var stack = new StackPanel();
            var first = new SliderField { Minimum = 0, Maximum = 100, Value = 10 };
            var second = new SliderField { Minimum = 0, Maximum = 100, Value = 20 };
            stack.Children.Add(first);
            stack.Children.Add(second);
            window.Content = stack;
            window.Show();
            PumpMs(300);

            var firstBox = FindByName<TextBox>(first, "ValueTextBox")!;
            var secondBox = FindByName<TextBox>(second, "ValueTextBox")!;

            firstBox.Focus();
            firstBox.Text = "41";
            RaiseEnter(firstBox);
            Assert.Equal(41, first.Value);

            secondBox.Focus();
            secondBox.Text = "42";
            RaiseEnter(secondBox);
            Assert.Equal(42, second.Value);

            // Both numbers must still follow their sources after both commits.
            first.Value = 11;
            second.Value = 22;
            PumpMs(200);
            Assert.Equal("11", firstBox.Text);
            Assert.Equal("22", secondBox.Text);

            window.Close();
        });
    }

    [Fact]
    public void BackgroundUpdates_DoNotOverwriteUnfinishedInput_AndNoopCommitKeepsLatest()
    {
        StaTestHost.Run(() =>
        {
            var window = new Window();
            SliderField field = ShowField(window, 0, 100, 50);
            var textBox = FindByName<TextBox>(field, "ValueTextBox")!;

            // Unfinished manual input wins over a background update.
            textBox.Focus();
            PumpMs(150);
            textBox.Text = "7";
            field.Value = 33;
            PumpMs(200);
            Assert.Equal("7", textBox.Text);
            RaiseLostFocus(textBox);
            Assert.Equal(7, field.Value);
            Assert.Equal("7", textBox.Text);

            // Focused but unmodified: background value shows, Tab must not
            // re-apply the stale pre-update number.
            textBox.Focus();
            PumpMs(150);
            field.Value = 44;
            PumpMs(200);
            Assert.Equal("44", textBox.Text);
            RaiseLostFocus(textBox);
            Assert.Equal(44, field.Value);

            // Cleared (invalid) intermediate input rolls back to the *latest*
            // background value, not the value at focus time.
            textBox.Focus();
            textBox.Text = "";
            field.Value = 55;
            PumpMs(200);
            Assert.Equal("", textBox.Text);
            RaiseLostFocus(textBox);
            Assert.Equal(55, field.Value);
            Assert.Equal("55", textBox.Text);

            window.Close();
        });
    }

    private sealed class NullableSource : INotifyPropertyChanged
    {
        private double? _value;

        public NullableSource(double? value) => _value = value;

        public event PropertyChangedEventHandler? PropertyChanged;

        public double? Value
        {
            get => _value;
            set
            {
                if (_value != value)
                {
                    _value = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
                }
            }
        }
    }

    [Fact]
    public void NumericValueBox_NullableBinding_RendersDashShieldsAndCommits()
    {
        StaTestHost.Run(() =>
        {
            var source = new NullableSource(10);
            var box = new NumericValueBox
            {
                Minimum = 0,
                Maximum = 255,
                Width = 180,
                Height = 40,
            };
            box.SetBinding(NumericValueBox.ValueProperty,
                new System.Windows.Data.Binding(nameof(NullableSource.Value))
                {
                    Source = source,
                    Mode = System.Windows.Data.BindingMode.TwoWay,
                });

            var window = new Window { Content = box, Width = 300, Height = 120 };
            window.Show();
            PumpMs(300);
            Assert.Equal("10", box.Text);

            source.Value = 20;
            PumpMs(200);
            Assert.Equal("20", box.Text);

            box.Focus();
            PumpMs(150);
            box.Text = "99";
            source.Value = 30;
            PumpMs(200);
            Assert.Equal("99", box.Text); // shielded while editing
            RaiseLostFocus(box);
            Assert.Equal(99, source.Value);
            Assert.Equal("99", box.Text);

            source.Value = null;
            PumpMs(200);
            Assert.Equal("—", box.Text);

            source.Value = 40;
            PumpMs(200);
            Assert.Equal("40", box.Text);
            box.Focus();
            box.Text = "999";
            RaiseLostFocus(box);
            Assert.Equal(40, source.Value);
            Assert.Equal("40", box.Text);

            window.Close();
        });
    }

    [Fact]
    public void Focus_FirstClickSelectsAll_SecondClickKeepsCaret_KeyboardFocusSelectsAll()
    {
        StaTestHost.Run(() =>
        {
            var window = new Window();
            SliderField field = ShowField(window, 0, 100, 50);
            var textBox = FindByName<TextBox>(field, "ValueTextBox")!;
            var slider = FindByName<Slider>(field, "ValueSlider")!;

            // Focusing mouse click (synthetic order of the implementation;
            // bubbling MouseUp is Handled at real input — the handledToo
            // handler must still select). Real-mouse proof: isolated bench.
            slider.Focus();
            PumpMs(150);
            Assert.False(textBox.IsFocused);
            textBox.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseDownEvent,
                Source = textBox,
            });
            textBox.Focus();
            textBox.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseUpEvent,
                Source = textBox,
            });
            PumpMs(200);
            Assert.True(textBox.IsFocused);
            Assert.Equal(textBox.Text.Length, textBox.SelectionLength);

            // Second click on the already-focused box: caret placement (here
            // simulated at position 1) must survive — no re-select-all.
            textBox.SelectionStart = 1;
            textBox.SelectionLength = 0;
            textBox.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseDownEvent,
                Source = textBox,
            });
            textBox.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseUpEvent,
                Source = textBox,
            });
            PumpMs(200);
            Assert.Equal(0, textBox.SelectionLength);
            Assert.Equal(1, textBox.SelectionStart);

            // Keyboard focus selects all.
            slider.Focus();
            PumpMs(150);
            textBox.Focus();
            PumpMs(200);
            Assert.Equal(textBox.Text.Length, textBox.SelectionLength);

            window.Close();
        });
    }

    [Fact]
    public void Visuals_FocusedBorderAccentSelectionAccent_NoGeometryChange()
    {
        StaTestHost.Run(() =>
        {
            var box = new NumericValueBox
            {
                Minimum = 0,
                Maximum = 100,
                Width = 180,
                Height = 42,
                FontSize = 32,
            };
            box.Value = 50;
            var window = new Window { Content = box, Width = 320, Height = 140 };
            window.Show();
            PumpMs(300);

            Assert.Equal(new Thickness(1), box.BorderThickness);
            Assert.Equal(Cursors.IBeam, box.Cursor);
            Assert.Equal(1.0, box.SelectionOpacity);
            // Fix6-fix1: native highlight transparent (it is drawn over glyphs);
            // the accent background is painted by the template rectangle and
            // verified by pixels below, glyphs keep the dark selection brush.
            _ = StaTestHost.EnsureApplication();
            Color TokenColor(string key) => ((SolidColorBrush)Application.Current!.FindResource(key)).Color;
            Assert.Equal(Brushes.Transparent, box.SelectionBrush);
            Assert.Equal(TokenColor("OnAccentBrush"),
                ((SolidColorBrush)box.SelectionTextBrush!).Color);

            static Color TopMiddlePixel(Window win, NumericValueBox b)
            {
                win.UpdateLayout();
                Point topMiddle = b.TranslatePoint(new Point(b.ActualWidth / 2, 0), win);
                int w = Math.Max(1, (int)Math.Ceiling(win.ActualWidth));
                int h = Math.Max(1, (int)Math.Ceiling(win.ActualHeight));
                var target = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                target.Render(win);
                var pixels = new byte[w * h * 4];
                target.CopyPixels(pixels, w * 4, 0);
                int x = Math.Clamp((int)Math.Round(topMiddle.X), 0, w - 1);
                int y = Math.Clamp((int)Math.Round(topMiddle.Y), 0, h - 1);
                int i = (y * w + x) * 4;
                return Color.FromArgb(pixels[i + 3], pixels[i + 2], pixels[i + 1], pixels[i]);
            }

            Color unfocused = TopMiddlePixel(window, box);
            Assert.Equal(TokenColor("InputBorderBrush"), unfocused);

            box.Focus();
            PumpMs(300);
            Assert.True(box.IsFocused || box.IsKeyboardFocused);
            Assert.Equal(new Thickness(1), box.BorderThickness);
            Color focused = TopMiddlePixel(window, box);
            Assert.Equal(TokenColor("AccentBrush"), focused);

            // Actual pixels (fix6-fix1 acceptance): the selected number must
            // render as dark glyphs on a pure accent background — property
            // values alone hid the old overdraw defect.
            Assert.True(box.SelectionLength > 0, "focused box must have the number selected");
            int CountExact(Color wanted)
            {
                window.UpdateLayout();
                int w = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
                int h = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
                var target = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                target.Render(window);
                var pixels = new byte[w * h * 4];
                target.CopyPixels(pixels, w * 4, 0);
                int count = 0;
                for (int i = 0; i + 3 < pixels.Length; i += 4)
                {
                    if (pixels[i + 3] == 255 && pixels[i + 2] == wanted.R
                        && pixels[i + 1] == wanted.G && pixels[i] == wanted.B)
                    {
                        count++;
                    }
                }
                return count;
            }

            int accentPixels = CountExact(TokenColor("ActiveSurfaceBrush"));
            int selectedGlyphPixels = CountExact(TokenColor("OnAccentBrush"));
            Assert.True(accentPixels >= 400,
                $"selection background pixels too few: {accentPixels}");
            Assert.True(selectedGlyphPixels >= 20,
                $"selected glyphs must render in OnAccentBrush, found {selectedGlyphPixels} such pixels");

            window.Close();
        });
    }

    private static MouseButtonEventArgs PreviewDown(UIElement source)
        => new(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = UIElement.PreviewMouseDownEvent,
            Source = source,
        };

    [Fact]
    public void FreeSpaceClick_CommitsPendingEdit_InsideClickDoesNot()
    {
        StaTestHost.Run(() =>
        {
            var field = new SliderField { Minimum = 0, Maximum = 100, Value = 50 };
            var freeSpace = new Border { Height = 120, Background = Brushes.Transparent };
            var stack = new StackPanel();
            stack.Children.Add(field);
            stack.Children.Add(freeSpace);
            var window = new Window { Content = stack, Width = 440, Height = 320 };
            window.Show();
            PumpMs(300);

            var textBox = FindByName<TextBox>(field, "ValueTextBox")!;

            // Click inside the box itself: native caret territory, no commit.
            textBox.Focus();
            PumpMs(200);
            textBox.Text = "7";
            textBox.RaiseEvent(PreviewDown(textBox));
            Assert.Equal(50, field.Value);
            Assert.True(textBox.IsKeyboardFocused);

            // Click on free page surface: commit like Enter and end editing
            // (keyboard focus leaves the box; the number stays applied).
            freeSpace.RaiseEvent(PreviewDown(freeSpace));
            PumpMs(200);
            Assert.Equal(7, field.Value);
            Assert.Equal("7", textBox.Text);
            Assert.False(textBox.IsKeyboardFocused, "free-space click must end the edit session");

            window.Close();
        });
    }

    [Fact]
    public void DecimalNoAutoCommit_GateAndEnterPassThrough()
    {
        StaTestHost.Run(() =>
        {
            var box = new NumericValueBox
            {
                Minimum = 0,
                Maximum = 100,
                AllowDecimal = true,
                AutoCommit = false,
                Width = 180,
                Height = 40,
            };
            box.Value = 15.5;
            var window = new Window { Content = box, Width = 320, Height = 140 };
            window.Show();
            PumpMs(300);
            Assert.Equal(
                15.5.ToString("0.################", System.Globalization.CultureInfo.CurrentUICulture),
                box.Text);

            box.Focus();
            PumpMs(200);
            box.Text = "20,5";
            RaiseLostFocus(box);
            Assert.Equal(15.5, box.Value); // dialog reads Text itself on Apply
            RaiseEnter(box);
            Assert.Equal(15.5, box.Value);

            window.Close();
        });
    }
}
