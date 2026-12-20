using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;

namespace RacingHub.App.Tests;

/// <summary>
/// E16.2: wheel-centering assignment UI state on the Settings page —
/// capture begin/cancel, test event feeding, validation, save/rollback
/// through the delegate, and the two independent rows. No physical capture
/// source is connected in E16.2 (keyboard E16.3, controller E16.4), so the
/// TryFeed* methods are the event seam under test.
/// </summary>
[Collection("WpfSta")]
public sealed class WheelCenterAssignmentUiTests
{
    private sealed class FakePersisted
    {
        public string? Keyboard;
        public string? DeviceId;
        public int? Button;
        public bool SaveOk = true;
        public int SaveCalls;
        public (string? Keyboard, string? DeviceId, int? Button) LastSaved;

        public bool Save(string? keyboard, string? deviceId, int? button)
        {
            SaveCalls++;
            LastSaved = (keyboard, deviceId, button);
            if (!SaveOk)
            {
                return false;
            }

            Keyboard = keyboard;
            DeviceId = deviceId;
            Button = button;
            return true;
        }

        public SettingsViewModel CreateVm()
        {
            var initial = new AppSettings
            {
                Language = "en",
                WheelCenterKeyboardHotkey = Keyboard,
                WheelCenterControllerDeviceId = DeviceId,
                WheelCenterControllerButton = Button,
            };
            return new SettingsViewModel(initial, null, Save);
        }
    }

    private static FakePersisted AssignedFake() => new()
    {
        Keyboard = "Ctrl+K",
        DeviceId = "device-1",
        Button = 5,
    };

    [Fact]
    public void Initial_ValidAssignments_MirroredWithoutSave()
    {
        var fake = AssignedFake();
        SettingsViewModel vm = fake.CreateVm();

        Assert.Equal("Ctrl+K", vm.WheelCenterKeyboardHotkey);
        Assert.Equal("device-1", vm.WheelCenterControllerDeviceId);
        Assert.Equal(5, vm.WheelCenterControllerButton);
        Assert.True(vm.HasKeyboardAssignment);
        Assert.True(vm.HasControllerAssignment);
        Assert.True(vm.ShowKeyboardValue);
        Assert.True(vm.ShowControllerValue);
        Assert.False(vm.ShowKeyboardNotAssigned);
        Assert.False(vm.ShowControllerNotAssigned);
        Assert.Equal(WheelCenterCaptureKind.None, vm.WheelCenterCaptureKind);
        Assert.Equal(0, fake.SaveCalls);
    }

    [Fact]
    public void Initial_InvalidAssignments_ShowUnassigned()
    {
        var fake = new FakePersisted
        {
            Keyboard = "K",
            DeviceId = "device-1",
            Button = 9999,
        };

        SettingsViewModel vm = fake.CreateVm();

        Assert.Null(vm.WheelCenterKeyboardHotkey);
        Assert.Null(vm.WheelCenterControllerDeviceId);
        Assert.Null(vm.WheelCenterControllerButton);
        Assert.False(vm.HasKeyboardAssignment);
        Assert.False(vm.HasControllerAssignment);
        Assert.True(vm.ShowKeyboardNotAssigned);
        Assert.True(vm.ShowControllerNotAssigned);
    }

    [Fact]
    public void Begin_ReplaceAndCancel_PreservePreviousValues()
    {
        var fake = AssignedFake();
        SettingsViewModel vm = fake.CreateVm();

        vm.BeginAssignKeyboardCommand.Execute(null);
        Assert.Equal(WheelCenterCaptureKind.Keyboard, vm.WheelCenterCaptureKind);
        Assert.True(vm.ShowKeyboardPrompt);
        Assert.False(vm.ShowKeyboardValue);

        // Starting the other capture replaces it without touching values.
        vm.BeginAssignControllerCommand.Execute(null);
        Assert.Equal(WheelCenterCaptureKind.Controller, vm.WheelCenterCaptureKind);
        Assert.True(vm.ShowControllerPrompt);

        vm.CancelWheelCenterCapture();
        Assert.Equal(WheelCenterCaptureKind.None, vm.WheelCenterCaptureKind);
        Assert.Equal("Ctrl+K", vm.WheelCenterKeyboardHotkey);
        Assert.Equal(5, vm.WheelCenterControllerButton);
        Assert.Equal(0, fake.SaveCalls);

        // Cancel with no active capture is a no-op.
        vm.CancelWheelCenterCapture();
        Assert.Equal(WheelCenterCaptureKind.None, vm.WheelCenterCaptureKind);
    }

    [Fact]
    public void KeyboardFeed_Valid_CanonicalizesAndPersistsFullState()
    {
        var fake = AssignedFake();
        SettingsViewModel vm = fake.CreateVm();

        vm.BeginAssignKeyboardCommand.Execute(null);
        Assert.True(vm.TryFeedKeyboardCapture(new[] { "Shift", "Ctrl", "Alt" }, "F5"));

        Assert.Equal("Ctrl+Alt+Shift+F5", vm.WheelCenterKeyboardHotkey);
        Assert.Equal("Ctrl+Alt+Shift+F5", fake.Keyboard);
        Assert.Equal(("Ctrl+Alt+Shift+F5", "device-1", 5), fake.LastSaved);
        Assert.Equal(WheelCenterCaptureKind.None, vm.WheelCenterCaptureKind);
        Assert.Equal(1, fake.SaveCalls);
    }

    [Fact]
    public void KeyboardFeed_SingleLetterLowercase_NormalizesUppercase()
    {
        var fake = new FakePersisted();
        SettingsViewModel vm = fake.CreateVm();

        vm.BeginAssignKeyboardCommand.Execute(null);
        Assert.True(vm.TryFeedKeyboardCapture(new[] { "ctrl" }, "k"));

        Assert.Equal("Ctrl+K", vm.WheelCenterKeyboardHotkey);
        Assert.Equal("Ctrl+K", fake.Keyboard);
    }

    [Fact]
    public void KeyboardFeed_Invalid_KeepsCaptureAndPreviousAssignment()
    {
        var fake = AssignedFake();
        SettingsViewModel vm = fake.CreateVm();
        vm.BeginAssignKeyboardCommand.Execute(null);

        (string[] Modifiers, string? Key)[] invalid =
        [
            ([], "K"),                       // lone key
            (["Ctrl"], null),                // lone modifier press, no key yet
            ([], "Ctrl"),                    // lone modifier as the key
            (["Ctrl", "Ctrl"], "K"),         // duplicate modifier
            (["Ctrl"], "K+L"),               // two keys
            (["Ctrl"], " "),                 // blank key
            ([], ""),                        // empty
        ];

        foreach ((string[] modifiers, string? key) in invalid)
        {
            Assert.False(vm.TryFeedKeyboardCapture(modifiers, key));
            Assert.Equal(WheelCenterCaptureKind.Keyboard, vm.WheelCenterCaptureKind);
            Assert.Equal("Ctrl+K", vm.WheelCenterKeyboardHotkey);
            Assert.Equal("Ctrl+K", fake.Keyboard);
        }

        Assert.Equal(0, fake.SaveCalls);
    }

    [Fact]
    public void KeyboardFeed_WithoutCapture_IsIgnored()
    {
        var fake = AssignedFake();
        SettingsViewModel vm = fake.CreateVm();

        Assert.False(vm.TryFeedKeyboardCapture(new[] { "Ctrl" }, "K"));
        Assert.Equal(0, fake.SaveCalls);
    }

    [Fact]
    public void KeyboardFeed_SaveFails_RollsBackAndEndsCapture()
    {
        var fake = AssignedFake();
        SettingsViewModel vm = fake.CreateVm();
        fake.SaveOk = false;

        vm.BeginAssignKeyboardCommand.Execute(null);
        Assert.False(vm.TryFeedKeyboardCapture(new[] { "Alt" }, "F5"));

        Assert.Equal("Ctrl+K", vm.WheelCenterKeyboardHotkey);
        Assert.Equal("Ctrl+K", fake.Keyboard);
        Assert.Equal(WheelCenterCaptureKind.None, vm.WheelCenterCaptureKind);
        Assert.Equal(1, fake.SaveCalls);
    }

    [Fact]
    public void KeyboardFeed_SameValue_EndsCaptureWithoutSave()
    {
        var fake = AssignedFake();
        SettingsViewModel vm = fake.CreateVm();

        vm.BeginAssignKeyboardCommand.Execute(null);
        Assert.True(vm.TryFeedKeyboardCapture(new[] { "Control" }, "k"));

        Assert.Equal("Ctrl+K", vm.WheelCenterKeyboardHotkey);
        Assert.Equal(WheelCenterCaptureKind.None, vm.WheelCenterCaptureKind);
        Assert.Equal(0, fake.SaveCalls);
    }

    [Fact]
    public void ControllerFeed_ValidHidButton_TrimsAndPersistsPairAtomically()
    {
        var fake = AssignedFake();
        SettingsViewModel vm = fake.CreateVm();

        vm.BeginAssignControllerCommand.Execute(null);
        Assert.True(vm.TryFeedControllerCapture(WheelCenterInputKind.HidGamepadButton, "  dev-2  ", 0));

        Assert.Equal("dev-2", vm.WheelCenterControllerDeviceId);
        Assert.Equal(0, vm.WheelCenterControllerButton);
        Assert.Equal(("Ctrl+K", "dev-2", 0), fake.LastSaved);
        Assert.Equal(WheelCenterCaptureKind.None, vm.WheelCenterCaptureKind);
    }

    [Theory]
    [InlineData(WheelCenterInputKind.Keyboard)]
    [InlineData(WheelCenterInputKind.Mouse)]
    [InlineData(WheelCenterInputKind.Axis)]
    public void ControllerFeed_NonHidButtonKinds_Rejected(WheelCenterInputKind kind)
    {
        var fake = AssignedFake();
        SettingsViewModel vm = fake.CreateVm();
        vm.BeginAssignControllerCommand.Execute(null);

        Assert.False(vm.TryFeedControllerCapture(kind, "device-9", 3));
        Assert.Equal(WheelCenterCaptureKind.Controller, vm.WheelCenterCaptureKind);
        Assert.Equal("device-1", fake.DeviceId);
        Assert.Equal(5, fake.Button);
        Assert.Equal(0, fake.SaveCalls);
    }

    [Fact]
    public void ControllerFeed_InvalidData_KeepsCaptureAndPreviousPair()
    {
        var fake = AssignedFake();
        SettingsViewModel vm = fake.CreateVm();
        vm.BeginAssignControllerCommand.Execute(null);

        (string? DeviceId, int? Button)[] invalid =
        [
            (null, 1),
            (" ", 1),
            ("device-1", null),
            ("device-1", -1),
            ("device-1", 4096),
            (new string('d', 129), 1),
        ];

        foreach ((string? deviceId, int? button) in invalid)
        {
            Assert.False(vm.TryFeedControllerCapture(WheelCenterInputKind.HidGamepadButton, deviceId, button));
            Assert.Equal(WheelCenterCaptureKind.Controller, vm.WheelCenterCaptureKind);
            Assert.Equal("device-1", vm.WheelCenterControllerDeviceId);
            Assert.Equal(5, vm.WheelCenterControllerButton);
        }

        Assert.Equal(0, fake.SaveCalls);

        // Boundary value 4095 is valid and ends the capture.
        Assert.True(vm.TryFeedControllerCapture(WheelCenterInputKind.HidGamepadButton, "device-1", 4095));
        Assert.Equal(4095, vm.WheelCenterControllerButton);
    }

    [Fact]
    public void ControllerFeed_SaveFails_RollsBackPreviousPair()
    {
        var fake = AssignedFake();
        SettingsViewModel vm = fake.CreateVm();
        fake.SaveOk = false;

        vm.BeginAssignControllerCommand.Execute(null);
        Assert.False(vm.TryFeedControllerCapture(WheelCenterInputKind.HidGamepadButton, "device-9", 3));

        Assert.Equal("device-1", vm.WheelCenterControllerDeviceId);
        Assert.Equal(5, vm.WheelCenterControllerButton);
        Assert.Equal("device-1", fake.DeviceId);
        Assert.Equal(WheelCenterCaptureKind.None, vm.WheelCenterCaptureKind);
    }

    [Fact]
    public void Rows_AreIndependent_WhenAssigningAndClearing()
    {
        var fake = new FakePersisted();
        SettingsViewModel vm = fake.CreateVm();

        vm.BeginAssignKeyboardCommand.Execute(null);
        Assert.True(vm.TryFeedKeyboardCapture(new[] { "Ctrl" }, "K"));
        vm.BeginAssignControllerCommand.Execute(null);
        Assert.True(vm.TryFeedControllerCapture(WheelCenterInputKind.HidGamepadButton, "device-1", 7));
        Assert.Equal(("Ctrl+K", "device-1", 7), fake.LastSaved);

        vm.ClearKeyboardAssignmentCommand.Execute(null);
        Assert.Equal((null, "device-1", 7), fake.LastSaved);
        Assert.False(vm.HasKeyboardAssignment);
        Assert.True(vm.HasControllerAssignment);
        Assert.False(vm.ClearKeyboardAssignmentCommand.CanExecute(null));
        Assert.True(vm.ClearControllerAssignmentCommand.CanExecute(null));

        vm.ClearControllerAssignmentCommand.Execute(null);
        Assert.Equal((null, null, null), fake.LastSaved);
        Assert.False(vm.HasControllerAssignment);
        Assert.False(vm.ClearControllerAssignmentCommand.CanExecute(null));
    }

    [Fact]
    public void Clear_IsDisabledDuringOwnCapture_EnabledForOtherRow()
    {
        var fake = AssignedFake();
        SettingsViewModel vm = fake.CreateVm();

        vm.BeginAssignKeyboardCommand.Execute(null);

        Assert.False(vm.ClearKeyboardAssignmentCommand.CanExecute(null));
        Assert.True(vm.ClearControllerAssignmentCommand.CanExecute(null));
    }

    [Fact]
    public void LeavingSettingsPage_CancelsUnfinishedAssignment()
    {
        var loc = new LocalizationService("ru");
        var vm = TestVms.Create(
            loc,
            "main",
            _ => { },
            _ => { },
            null,
            15.0,
            null,
            initialAppSettings: new AppSettings
            {
                Language = "ru",
                WheelCenterKeyboardHotkey = "Ctrl+K",
            });

        vm.NavigateCommand.Execute("settings");
        vm.Settings.BeginAssignKeyboardCommand.Execute(null);
        Assert.Equal(WheelCenterCaptureKind.Keyboard, vm.Settings.WheelCenterCaptureKind);

        vm.NavigateCommand.Execute("diagnostics");

        Assert.Equal(WheelCenterCaptureKind.None, vm.Settings.WheelCenterCaptureKind);
        Assert.Equal("Ctrl+K", vm.Settings.WheelCenterKeyboardHotkey);
    }

    /// <summary>E16.2/E16.4: the page handles only Esc (cancel); ordinary keys are
    /// not fed into capture, and the controller row shows the 1-based button
    /// number (plus the runtime device name when known), never the stored
    /// device id.</summary>
    [Fact]
    public void SettingsPage_EscCancels_OtherKeysDoNotFeed_ControllerShowsButtonNumberOnly()
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService("ru");
            var initial = new AppSettings
            {
                Language = "ru",
                WheelCenterKeyboardHotkey = "Ctrl+K",
                WheelCenterControllerDeviceId = "device-1",
                WheelCenterControllerButton = 5,
            };
            var vm = TestVms.Create(
                loc,
                "settings",
                _ => { },
                _ => { },
                null,
                15.0,
                null,
                initialAppSettings: initial);
            var page = new SettingsPage { DataContext = vm };
            var window = new Window { Content = page };
            window.Show();
            Pump(200);

            Assert.Equal("Ctrl+K", ((TextBlock)page.FindName("KeyboardValueText")!).Text);
            Assert.Equal("6", ((TextBlock)page.FindName("ControllerButtonValueText")!).Text);
            Assert.True(string.IsNullOrEmpty(((TextBlock)page.FindName("ControllerDeviceNameText")!).Text));

            vm.Settings.SetWheelCenterControllerDeviceName("device-1", "Fanatec Wheel");
            Pump(50);
            // E17.2-fix: device name is shown on its own second line (plain name, no dash).
            Assert.Equal("Fanatec Wheel", ((TextBlock)page.FindName("ControllerDeviceNameText")!).Text);

            vm.Settings.BeginAssignKeyboardCommand.Execute(null);

            KeyEventArgs other = RaisePreviewKeyDown(page, Key.K);
            Assert.False(other.Handled);
            Assert.Equal(WheelCenterCaptureKind.Keyboard, vm.Settings.WheelCenterCaptureKind);
            Assert.Equal("Ctrl+K", vm.Settings.WheelCenterKeyboardHotkey);

            KeyEventArgs escape = RaisePreviewKeyDown(page, Key.Escape);
            Assert.True(escape.Handled);
            Assert.Equal(WheelCenterCaptureKind.None, vm.Settings.WheelCenterCaptureKind);
            Assert.Equal("Ctrl+K", vm.Settings.WheelCenterKeyboardHotkey);

            // Esc outside capture stays unhandled.
            KeyEventArgs escapeIdle = RaisePreviewKeyDown(page, Key.Escape);
            Assert.False(escapeIdle.Handled);

            window.Close();
        });
    }

    private static KeyEventArgs RaisePreviewKeyDown(SettingsPage page, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(page), 0, key)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent,
        };
        page.RaiseEvent(args);
        return args;
    }

    private static void Pump(int ms)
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
}
