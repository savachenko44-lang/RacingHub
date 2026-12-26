using System.Windows;
using System.Windows.Threading;

namespace RacingHub.App.Tests;

/// <summary>E7 audit: shared bounded-timeout guard for tests that call
/// Window.ShowDialog. Runs the action once the dialog is loaded, closes the
/// dialog when the deadline expires or the action fails, and always closes it
/// in finally so a broken modal can never hang the test run.</summary>
internal static class ModalTestGuard
{
    internal sealed record Result(bool? DialogResult, bool TimedOut, Exception? Failure);

    internal static Result ShowModal<T>(T dialog, Action<T> actionOnLoaded, int timeoutMs = 5000)
        where T : Window
    {
        bool handled = false;
        bool timedOut = false;
        Exception? failure = null;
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
                    actionOnLoaded(dialog);
                }

                if (!timedOut && DateTime.UtcNow > deadline)
                {
                    timedOut = true;
                    timer.Stop();
                    try
                    {
                        dialog.Close();
                    }
                    catch
                    {
                        // The caller still observes TimedOut and fails the test.
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                timer.Stop();
                try
                {
                    if (dialog.IsLoaded)
                    {
                        dialog.Close();
                    }
                }
                catch
                {
                    // best effort
                }
            }
        };

        bool? dialogResult = null;
        timer.Start();
        try
        {
            dialogResult = dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }
        finally
        {
            timer.Stop();
            try
            {
                if (dialog.IsLoaded)
                {
                    dialog.Close();
                }
            }
            catch
            {
                // best effort
            }
        }

        return new Result(dialogResult, timedOut, failure);
    }
}
