using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using RacingHub.App.Localization;
using RacingHub.App.Views;

namespace RacingHub.App.Tests;

/// <summary>E18.4r2: regression tests for the REAL modal consent dialog
/// (no fake provider): ShowDialog must return for Apply (checked/unchecked),
/// Cancel, header X, Esc and Alt+F4/Close. Every case has a bounded timeout
/// and guaranteed Close in finally so a broken dialog can never hang the
/// test run.</summary>
[Collection("WpfSta")]
public sealed class E184RealDialogTests
{
    private static PresetPowerLimitConsentDialog CreateDialog(bool manageMode, bool initialChecked)
    {
        var loc = new LocalizationService("ru");
        string title = manageMode ? loc["Consent_Dialog_Title_Manage"] : loc["Consent_Dialog_Title"];
        string presetLine = manageMode
            ? string.Format(loc["Consent_PresetLabel"], "P_A")
            : string.Format(loc["Consent_PresetReplacedLabel"], "P_A", "P_B");
        return new PresetPowerLimitConsentDialog(
            title,
            string.Format(loc["Consent_GameLabel"], "Assetto"),
            presetLine,
            40,
            loc["Consent_CheckboxText"],
            loc["Consent_HintText"],
            loc["Common_Cancel"],
            manageMode ? loc["Consent_Save"] : loc["Consent_Apply"],
            initialChecked);
    }

    private sealed record ModalOutcome(bool? Consented, bool? DialogResult, bool TimedOut);

    /// <summary>Shows the dialog modally and runs <paramref name="action"/> on
    /// the UI thread once the dialog is loaded. A watchdog closes the window
    /// and fails after <paramref name="timeoutMs"/>; finally always closes.</summary>
    private static ModalOutcome RunModal(
        PresetPowerLimitConsentDialog dialog,
        Action<PresetPowerLimitConsentDialog> action,
        int timeoutMs = 5000)
    {
        bool handled = false;
        bool timedOut = false;
        Exception? actionFailure = null;
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);

        var timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(25),
        };
        timer.Tick += (_, _) =>
        {
            try
            {
                if (!handled && dialog.IsLoaded)
                {
                    handled = true;
                    action(dialog);
                }

                if (DateTime.UtcNow > deadline && dialog.IsLoaded)
                {
                    timedOut = true;
                    timer.Stop();
                    dialog.Close();
                }
            }
            catch (Exception ex)
            {
                actionFailure = ex;
                timer.Stop();
                try { if (dialog.IsLoaded) dialog.Close(); } catch { }
            }
        };

        timer.Start();
        try
        {
            dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            actionFailure ??= ex;
        }
        finally
        {
            timer.Stop();
            try { if (dialog.IsLoaded) dialog.Close(); } catch { }
        }

        Assert.Null(actionFailure);
        Assert.False(timedOut, "modal consent dialog did not close within timeout (buttons/shortcuts broken)");
        return new ModalOutcome(dialog.Consented, dialog.DialogResult, timedOut);
    }

    private static void Click(PresetPowerLimitConsentDialog dialog, string buttonName)
    {
        var button = (Button)dialog.FindName(buttonName)!;
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    [Theory]
    [InlineData(false, "Привязка пресета", "Пресет: P_A → P_B", "Привязать")]
    [InlineData(true, "Разрешение Power Limit", "Пресет: P_A", "Сохранить")]
    public void Dialog_BothModes_ShowExpectedLabels(bool manageMode, string title, string presetLine, string applyText)
    {
        StaTestHost.Run(() =>
        {
            var dialog = CreateDialog(manageMode, initialChecked: manageMode);
            ModalOutcome outcome = RunModal(dialog, d =>
            {
                Assert.Equal(title, d.TitleText.Text);
                Assert.Equal("Игра: Assetto", d.GameText.Text);
                Assert.Equal(presetLine, d.PresetText.Text);
                Assert.Equal("Power Limit: 40%", d.ValueText.Text);
                Assert.Equal(applyText, d.ApplyButton.Content);
                Assert.Equal("Отмена", d.CancelButton.Content);
                Assert.Equal(manageMode, d.AllowConsent.IsChecked == true); // default/saved state
                Click(d, "CancelButton");
            });
            Assert.Null(outcome.Consented);
        });
    }

    [Fact]
    public void Apply_Checked_ReturnsTrue()
    {
        StaTestHost.Run(() =>
        {
            var dialog = CreateDialog(manageMode: false, initialChecked: false);
            ModalOutcome outcome = RunModal(dialog, d =>
            {
                var checkBox = (CheckBox)d.FindName("AllowConsent")!;
                checkBox.IsChecked = true;
                Click(d, "ApplyButton");
            });
            Assert.True(outcome.Consented);
            Assert.True(outcome.DialogResult);
        });
    }

    [Fact]
    public void Apply_Unchecked_ReturnsFalse()
    {
        StaTestHost.Run(() =>
        {
            var dialog = CreateDialog(manageMode: false, initialChecked: false);
            ModalOutcome outcome = RunModal(dialog, d => Click(d, "ApplyButton"));
            Assert.False(outcome.Consented);
            Assert.True(outcome.DialogResult);
        });
    }

    [Fact]
    public void CancelButton_ReturnsNull()
    {
        StaTestHost.Run(() =>
        {
            var dialog = CreateDialog(manageMode: true, initialChecked: true);
            ModalOutcome outcome = RunModal(dialog, d => Click(d, "CancelButton"));
            Assert.Null(outcome.Consented);
            Assert.False(outcome.DialogResult);
        });
    }

    [Fact]
    public void HeaderCloseX_ReturnsNull()
    {
        StaTestHost.Run(() =>
        {
            var dialog = CreateDialog(manageMode: true, initialChecked: true);
            ModalOutcome outcome = RunModal(dialog, d => Click(d, "HeaderCloseButton"));
            Assert.Null(outcome.Consented);
        });
    }

    [Fact]
    public void AltF4StyleClose_ReturnsNull_ClosingGuardKeepsApplyResult()
    {
        StaTestHost.Run(() =>
        {
            // Window-manager close (Alt+F4) path: Closing handler resets to null.
            var dialog = CreateDialog(manageMode: false, initialChecked: true);
            ModalOutcome outcome = RunModal(dialog, d => d.Close());
            Assert.Null(outcome.Consented);

            // The same guard must NOT erase a successful Apply result.
            var applied = CreateDialog(manageMode: false, initialChecked: true);
            ModalOutcome appliedOutcome = RunModal(applied, d =>
            {
                ((CheckBox)d.FindName("AllowConsent")!).IsChecked = true;
                Click(d, "ApplyButton");
            });
            Assert.True(appliedOutcome.Consented);
        });
    }

    [Fact]
    public void Escape_ReturnsNull()
    {
        StaTestHost.Run(() =>
        {
            var dialog = CreateDialog(manageMode: true, initialChecked: true);
            ModalOutcome outcome = RunModal(dialog, d =>
            {
                // Esc is handled by the IsCancel button via AccessKeyManager:
                // invoke the same input path a focused window receives.
                var source = PresentationSource.FromVisual(d)
                    ?? throw new InvalidOperationException("dialog has no presentation source");
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
                {
                    RoutedEvent = Keyboard.PreviewKeyDownEvent,
                };
                d.RaiseEvent(args);
                if (d.IsLoaded)
                {
                    var down = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
                    {
                        RoutedEvent = Keyboard.KeyDownEvent,
                    };
                    d.RaiseEvent(down);
                }
            });
            Assert.Null(outcome.Consented);
        });
    }
}
