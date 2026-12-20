using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

[Collection("WpfSta")]
public sealed class E213LifecycleTests
{
    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(ms),
        };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    [Fact]
    public void MainWindow_DeactivationMinimizeHide_CancelCapture_KeepAssignments()
    {
        StaTestHost.Run(() =>
        {
            var settings = new AppSettings
            {
                Language = "en",
                SelectedPage = "settings",
                WheelCenterKeyboardHotkey = "Ctrl+K",
                WheelCenterControllerDeviceId = "hid:test",
                WheelCenterControllerButton = 3,
            };
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(
                loc,
                "settings",
                _ => { },
                _ => { },
                initialAppSettings: settings,
                saveWheelCenterAssignments: (_, _, _) => true);
            var window = new MainWindow { DataContext = vm };
            MethodInfo? deactivated = typeof(MainWindow).GetMethod(
                "OnWindowDeactivated", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(deactivated);

            vm.Settings.BeginAssignKeyboardCommand.Execute(null);
            Assert.Equal(WheelCenterCaptureKind.Keyboard, vm.Settings.WheelCenterCaptureKind);
            deactivated!.Invoke(window, [null, EventArgs.Empty]);
            Assert.Equal(WheelCenterCaptureKind.None, vm.Settings.WheelCenterCaptureKind);
            Assert.Equal("Ctrl+K", vm.Settings.WheelCenterKeyboardHotkey);
            Assert.Equal("hid:test", vm.Settings.WheelCenterControllerDeviceId);
            Assert.Equal(3, vm.Settings.WheelCenterControllerButton);

            window.Show();
            Pump(100);
            vm.Settings.BeginAssignControllerCommand.Execute(null);
            Assert.Equal(WheelCenterCaptureKind.Controller, vm.Settings.WheelCenterCaptureKind);
            window.Hide();
            Pump(100);
            Assert.Equal(WheelCenterCaptureKind.None, vm.Settings.WheelCenterCaptureKind);
            Assert.Equal("Ctrl+K", vm.Settings.WheelCenterKeyboardHotkey);
            Assert.Equal("hid:test", vm.Settings.WheelCenterControllerDeviceId);
            Assert.Equal(3, vm.Settings.WheelCenterControllerButton);

            window.Show();
            Pump(100);
            vm.Settings.BeginAssignKeyboardCommand.Execute(null);
            Assert.Equal(WheelCenterCaptureKind.Keyboard, vm.Settings.WheelCenterCaptureKind);
            window.WindowState = WindowState.Minimized;
            Pump(100);
            Assert.Equal(WheelCenterCaptureKind.None, vm.Settings.WheelCenterCaptureKind);
            Assert.Equal("Ctrl+K", vm.Settings.WheelCenterKeyboardHotkey);

            window.Close();
        });
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void TrayHiding_RequiresEnabledOptionAndAvailableIcon(
        bool optionEnabled, bool iconAvailable, bool expected)
    {
        Assert.Equal(expected, App.ShouldHideForTray(optionEnabled, iconAvailable));
    }
}
