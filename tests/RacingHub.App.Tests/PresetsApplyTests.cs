using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;

namespace RacingHub.App.Tests;

/// <summary>E9 stage 3: preset application flow (D04, flush, journal, partial
/// reporting) and Main-page quick select over the fake HID production chain.</summary>
[Collection("WpfSta")]
public sealed class PresetsApplyTests
{
    public PresetsApplyTests() => ProcessWriteLockout.ResetForTests();

    private sealed class Harness(FakeHidChannel channel, FFBeastSession session, MainViewModel vm, string dir)
    {
        public FakeHidChannel Channel { get; } = channel;
        public FFBeastSession Session { get; } = session;
        public MainViewModel Vm { get; } = vm;
        public string Dir { get; } = dir;
    }

    private static void RunOnSta(bool registered, IReadOnlyList<DevicePreset> seedPresets, Action<Harness> body, string locTag = "en")
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubPresetApplyTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var channel = new FakeHidChannel(registered);
            var session = new FFBeastSession(new FakeHidTransport(channel));
            var store = new PresetStore(Path.Combine(dir, "presets.json"));
            Assert.True(store.TrySaveAll(seedPresets, out string? error), error);
            try
            {
                var loc = new LocalizationService(locTag);
                var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, presetStore: store);
                body(new Harness(channel, session, vm, dir));
            }
            finally
            {
                try { session.Dispose(); } catch { }
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        });
    }

    private static void PumpUntil(Func<bool> condition, string what, int timeoutMs = 10000)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        timer.Tick += (_, _) =>
        {
            if (condition() || DateTime.UtcNow > deadline)
            {
                timer.Stop();
                frame.Continue = false;
            }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        Assert.True(condition(), $"timed out waiting for: {what}");
    }

    private static void PumpMs(int ms)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow.AddMilliseconds(ms);
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        timer.Tick += (_, _) =>
        {
            if (DateTime.UtcNow > deadline)
            {
                frame.Continue = false;
            }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Connect(Harness h)
    {
        Assert.True(Task.Run(() => h.Session.Connect()).Result);
        PumpUntil(() => h.Vm.IsDeviceConnected, "device connected + snapshot applied");
        PumpMs(300);
    }

    private static DevicePreset FullPreset(string name, long total = 65, long power = 40)
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.MotionRange, 540), new(FieldId.TotalEffectStrength, total),
            new(FieldId.IntegratedSpringStrength, 0), new(FieldId.StaticDampeningStrength, 2),
            new(FieldId.DynamicDampeningStrength, 12), new(FieldId.SoftStopRange, 10),
            new(FieldId.SoftStopStrength, 100), new(FieldId.SoftStopDampeningStrength, 0),
            new(FieldId.DirectXSpringStrength, 0), new(FieldId.DirectXConstantStrength, 100),
            new(FieldId.DirectXPeriodicStrength, 30), new(FieldId.DirectXConstantDirection, -1),
            new(FieldId.PowerLimit, power),
        ]);

    [Fact]
    public void ApplyPage_FullSuccess_WritesDifferingOnly_AndFooterShowsUnsaved()
    {
        DevicePreset preset = FullPreset("ApplyMe");
        string? dialogMessage = null;
        RunOnSta(registered: true, [preset], h =>
        {
            Connect(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ConfirmationDialogOverride = (_, message, _, _) =>
            {
                dialogMessage = message;
                return true;
            };
            h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Change; // E4

            h.Vm.ApplyPresetCommand.Execute(null);
            PumpUntil(() => h.Channel.SentWrites.Count == 2, "two preset writes sent");
            PumpMs(1000);

            Assert.Equal(
                [(FieldId.TotalEffectStrength, 65), (FieldId.PowerLimit, 40)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
            Assert.Equal(65, h.Channel.Visible[(FieldId.TotalEffectStrength, 0)]);
            Assert.Equal(40, h.Channel.Visible[(FieldId.PowerLimit, 0)]);
            Assert.Contains("ApplyMe", dialogMessage);
            Assert.Equal("ok", h.Vm.Presets.StatusKind);
            Assert.DoesNotContain(h.Vm.Presets.Rows, r => r.IsDiffering);
            Assert.Equal(h.Vm.Loc["Footer_UnsavedChanges"], h.Vm.SaveStatusText);
            Assert.Equal("warn", h.Vm.SaveStatusKind);
        });
    }

    [Fact]
    public void Apply_D04Cancel_SendsNothing()
    {
        RunOnSta(registered: true, [FullPreset("CancelMe")], h =>
        {
            Connect(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => false;

            h.Vm.ApplyPresetCommand.Execute(null);
            PumpMs(1500);
            Assert.Empty(h.Channel.SentWrites);
        });
    }

    [Fact]
    public void Apply_Light_SkipsUnavailable_ClampsMotion_JournalsInfo()
    {
        DevicePreset preset = DevicePreset.Create(Guid.NewGuid(), "LightApply",
        [
            new(FieldId.MotionRange, 1440),
            new(FieldId.TotalEffectStrength, 100), // equal to fake seed
            new(FieldId.DynamicDampeningStrength, 80),
            new(FieldId.DirectXSpringStrength, 10),
            new(FieldId.PowerLimit, 40),
        ]);
        string? dialogMessage = null;
        RunOnSta(registered: false, [preset], h =>
        {
            Connect(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ConfirmationDialogOverride = (_, message, _, _) =>
            {
                dialogMessage = message;
                return true;
            };
            h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Change; // E4

            h.Vm.ApplyPresetCommand.Execute(null);
            PumpUntil(() => h.Channel.SentWrites.Count == 2, "light preset writes sent");
            PumpMs(800);

            Assert.Equal(
                [(FieldId.MotionRange, 1080), (FieldId.PowerLimit, 40)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
            Assert.Contains("1080", dialogMessage);
            Assert.Contains("Spring Force Strength", dialogMessage); // skipped listed in D04
            Assert.Contains(h.Vm.Diagnostics.VisibleEntries,
                e => e.Level == DiagLevel.Info && e.Message.Contains("Spring Force Strength"));
            Assert.Contains(h.Vm.Diagnostics.VisibleEntries,
                e => e.Level == DiagLevel.Info && e.Message.Contains("1440") && e.Message.Contains("1080"));
        });
    }

    [Fact]
    public void Apply_PartialStop_StatusShowsPartialAndSnapshotIsActual()
    {
        DevicePreset preset = DevicePreset.Create(Guid.NewGuid(), "PartialMe",
        [
            new(FieldId.TotalEffectStrength, 60),
            new(FieldId.StaticDampeningStrength, 5),
            new(FieldId.PowerLimit, 40),
        ]);
        RunOnSta(registered: true, [preset], h =>
        {
            try
            {
                Connect(h);
                h.Channel.IgnoreWritesForField = FieldId.StaticDampeningStrength;
                h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
                h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
                h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Change; // E4

                h.Vm.ApplyPresetCommand.Execute(null);
                PumpUntil(() => h.Channel.SentWrites.Count == 2, "partial writes sent");
                PumpMs(1200);

                Assert.Contains("Partially applied: 1 of 3", h.Vm.Presets.StatusText);
                Assert.Equal(60, h.Channel.Visible[(FieldId.TotalEffectStrength, 0)]);
                Assert.Equal(2, h.Channel.Visible[(FieldId.StaticDampeningStrength, 0)]);
                Assert.Equal(50, h.Channel.Visible[(FieldId.PowerLimit, 0)]);
                Assert.Equal("error", h.Vm.SaveStatusKind);
                // E6: the terminal preset failure latches the write lockout, so
                // the footer shows the lockout until reconnect+verify (the
                // partial-application detail stays on the Presets page status).
                Assert.Equal(h.Vm.Loc["Footer_WriteLockout"], h.Vm.SaveStatusText);
                Assert.NotEqual(h.Vm.Loc["Footer_SaveFailed"], h.Vm.SaveStatusText);
            }
            finally
            {
                ProcessWriteLockout.ResetForTests();
            }
        });
    }

    [Fact]
    public void QuickSelect_ApplyThenManualEditReturnsToCustom()
    {
        DevicePreset preset = FullPreset("QuickOne");
        RunOnSta(registered: true, [preset], h =>
        {
            Connect(h);
            PumpUntil(() => h.Vm.QuickSelectedPreset?.IsSentinel == true, "neutral custom state initially");

            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Change; // E4
            h.Vm.HandleQuickPresetSelection(h.Vm.Presets.Items[0]);
            PumpUntil(() => h.Channel.SentWrites.Count == 2, "quick apply writes");
            PumpMs(1000);
            Assert.Equal(preset.Id, h.Vm.QuickSelectedPreset?.Id);

            // Manual slider edit breaks the match -> neutral state again.
            h.Vm.Effects.TotalEffect = 33;
            PumpUntil(() => h.Channel.Visible[(FieldId.TotalEffectStrength, 0)] == 33, "manual edit applied");
            PumpUntil(() => h.Vm.QuickSelectedPreset?.IsSentinel == true, "back to custom after manual edit");
        });
    }

    [Fact]
    public void QuickSelect_Cancel_SendsNothingAndRevertsDisplay()
    {
        RunOnSta(registered: true, [FullPreset("QuickCancel")], h =>
        {
            Connect(h);
            PumpUntil(() => h.Vm.QuickSelectedPreset?.IsSentinel == true, "neutral custom state");
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => false;

            h.Vm.HandleQuickPresetSelection(h.Vm.Presets.Items[0]);
            PumpMs(1500);

            Assert.Empty(h.Channel.SentWrites);
            Assert.True(h.Vm.QuickSelectedPreset?.IsSentinel);
        });
    }

    // E9 D1 regression: while the first apply flow is still in its pre-flag
    // flush window (queued edit write in flight), a second quick selection
    // must not start a concurrent apply flow (no second consent dialog, no
    // second preset write).
    [Fact]
    public void QuickSelect_SecondSelectionDuringFirstFlush_DoesNotStartSecondApply()
    {
        DevicePreset presetA = FullPreset("FirstApply", total: 65, power: 50);
        DevicePreset presetB = FullPreset("SecondApply", total: 70, power: 50);
        RunOnSta(registered: true, [presetA, presetB], h =>
        {
            Connect(h);
            PumpUntil(() => h.Vm.QuickSelectedPreset?.IsSentinel == true, "neutral custom state initially");
            h.Channel.SendDelay = TimeSpan.FromMilliseconds(2000);

            int dialogCount = 0;
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => { dialogCount++; return true; };
            h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Change; // E4 (unused: equal PL)
            var itemA = h.Vm.Presets.Items.First(i => i.Preset.Id == presetA.Id);
            var itemB = h.Vm.Presets.Items.First(i => i.Preset.Id == presetB.Id);

            h.Vm.Effects.TotalEffect = 33; // queued edit: flow flush write blocks 2s
            h.Vm.HandleQuickPresetSelection(itemA);
            PumpMs(600); // first flow is inside the flush write now
            h.Vm.HandleQuickPresetSelection(itemB); // must be rejected while flow 1 is in flight

            PumpUntil(() => h.Channel.Visible[(FieldId.TotalEffectStrength, 0)] == 65, "first preset applied", timeoutMs: 20000);
            PumpMs(5000); // settle window for any rogue second flow to complete

            Assert.Equal(1, dialogCount);
            Assert.Equal(65, h.Channel.Visible[(FieldId.TotalEffectStrength, 0)]);
            Assert.DoesNotContain(h.Channel.SentWrites, w => w.Field == FieldId.TotalEffectStrength && w.Value == 70);
        });
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
            {
                return typed;
            }

            T? nested = FindDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private static Button FindQuickPresetButton(MainPage page, PresetListItemViewModel item)
    {
        var items = (ItemsControl?)page.FindName("QuickPresetItems")
            ?? throw new InvalidOperationException("QuickPresetItems not found");
        items.UpdateLayout();
        Button? button = FindButtonByParameter(items, item);
        return button ?? throw new InvalidOperationException($"Quick preset button not found: {item.Name}");
    }

    private static Button? FindButtonByParameter(DependencyObject root, PresetListItemViewModel item)
    {
        if (root is Button b && ReferenceEquals(b.CommandParameter, item))
        {
            return b;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            Button? found = FindButtonByParameter(VisualTreeHelper.GetChild(root, i), item);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>Invokes the real WPF button (OnClick → Command) via its UI
    /// Automation peer, matching keyboard/mouse activation rather than calling
    /// the VM command directly.</summary>
    private static void ClickQuickPresetButton(MainPage page, PresetListItemViewModel item)
    {
        Button button = FindQuickPresetButton(page, item);
        Assert.True(button.IsEnabled, $"quick preset button disabled: {item.Name}");
        var peer = new ButtonAutomationPeer(button);
        var invoke = (IInvokeProvider)peer.GetPattern(PatternInterface.Invoke);
        Assert.NotNull(invoke);
        invoke!.Invoke();
    }

    /// <summary>E9-fix1/E3 regression: activating a preset row through the REAL
    /// Main-page quick list (real WPF Button → Command) must open D04 and apply —
    /// not exit through the "already current" guard in the VM handler.</summary>
    [Fact]
    public void QuickSelect_RealListSelection_OpensDialogAndApplies()
    {
        DevicePreset preset = FullPreset("QuickReal");
        bool dialogShown = false;
        RunOnSta(registered: true, [preset], h =>
        {
            Connect(h);
            PumpUntil(() => h.Vm.QuickSelectedPreset?.IsSentinel == true, "neutral custom state initially");
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) =>
            {
                dialogShown = true;
                return true;
            };
            h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Change; // E4

            var window = new MainWindow { DataContext = h.Vm, Width = 1280, Height = 720 };
            window.Show();
            h.Vm.NavigateCommand.Execute("main");
            PumpMs(600);
            MainPage page = FindDescendant<MainPage>(window) ?? throw new InvalidOperationException("MainPage not found");
            PresetListItemViewModel item = h.Vm.Presets.Items[0];
            Button row = FindQuickPresetButton(page, item);
            Assert.True(row.IsEnabled);
            var customState = (Border?)page.FindName("QuickCustomState");
            Assert.NotNull(customState);
            Assert.Equal(Visibility.Visible, customState!.Visibility);

            ClickQuickPresetButton(page, item);

            PumpUntil(() => dialogShown, "D04 opened from real quick-list row");
            PumpUntil(() => h.Channel.SentWrites.Count == 2, "quick apply writes from quick-list row");
            PumpMs(800);
            Assert.Equal(preset.Id, h.Vm.QuickSelectedPreset?.Id);
            Assert.True(item.IsActive);
            Assert.Equal(Visibility.Collapsed, customState.Visibility);
            window.Close();
        });
    }

    [Fact]
    public void QuickSelect_RealListCancel_NoWritesAndNeutralStateStays()
    {
        DevicePreset preset = FullPreset("QuickRealCancel");
        RunOnSta(registered: true, [preset], h =>
        {
            Connect(h);
            PumpUntil(() => h.Vm.QuickSelectedPreset?.IsSentinel == true, "neutral custom state initially");
            bool dialogShown = false;
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) =>
            {
                dialogShown = true;
                return false;
            };

            var window = new MainWindow { DataContext = h.Vm, Width = 1280, Height = 720 };
            window.Show();
            h.Vm.NavigateCommand.Execute("main");
            PumpMs(600);
            MainPage page = FindDescendant<MainPage>(window) ?? throw new InvalidOperationException("MainPage not found");
            PresetListItemViewModel item = h.Vm.Presets.Items[0];

            ClickQuickPresetButton(page, item);
            PumpUntil(() => dialogShown, "D04 opened from real quick-list row");
            PumpMs(1200);

            Assert.Empty(h.Channel.SentWrites);
            Assert.True(h.Vm.QuickSelectedPreset?.IsSentinel);
            Assert.False(item.IsActive);
            var customState = (Border?)page.FindName("QuickCustomState");
            Assert.NotNull(customState);
            Assert.Equal(Visibility.Visible, customState!.Visibility);
            window.Close();
        });
    }

    /// <summary>E6 accessibility: keyboard navigation of the virtualized quick
    /// preset list (End/Home/PageDown/PageUp/Up/Down/Enter) keeps virtualization
    /// and applies the focused preset.</summary>
    [Fact]
    public void QuickSelect_Keyboard_VirtualizedList_ReachesAndAppliesLastPreset()
    {
        DevicePreset[] presets = Enumerable.Range(0, 30)
            .Select(i => FullPreset($"Quick {i:00}", power: 30 + i))
            .ToArray();
        RunOnSta(registered: true, presets, h =>
        {
            Connect(h);
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Change;

            var window = new MainWindow { DataContext = h.Vm, Width = 1280, Height = 720 };
            try
            {
                window.Show();
                h.Vm.NavigateCommand.Execute("main");
                PumpMs(600);
                MainPage page = FindDescendant<MainPage>(window)
                    ?? throw new InvalidOperationException("MainPage not found");
                var list = Assert.IsType<ListBox>(page.FindName("QuickPresetItems"));
                Assert.True(list.Focusable);
                Assert.True(list.IsTabStop);
                Assert.True(list.Focus());
                PumpMs(100);

                static void RaisePreview(UIElement target, Key key)
                {
                    var args = new KeyEventArgs(
                        Keyboard.PrimaryDevice,
                        PresentationSource.FromVisual(target),
                        0,
                        key)
                    {
                        RoutedEvent = Keyboard.PreviewKeyDownEvent,
                    };
                    target.RaiseEvent(args);
                }

                static Button WaitFocusedRow(ListBox list, int expectedIndex, int timeoutMs = 3000)
                {
                    PumpUntil(
                        () => list.SelectedIndex == expectedIndex && Keyboard.FocusedElement is Button,
                        $"virtualized list index {expectedIndex} with focused row button",
                        timeoutMs);
                    return Assert.IsAssignableFrom<Button>(Keyboard.FocusedElement);
                }

                static int CountDescendants<T>(DependencyObject root) where T : DependencyObject
                {
                    int count = VisualTreeHelper.GetChildrenCount(root);
                    int total = 0;
                    for (int i = 0; i < count; i++)
                    {
                        DependencyObject child = VisualTreeHelper.GetChild(root, i);
                        if (child is T)
                        {
                            total++;
                        }
                        total += CountDescendants<T>(child);
                    }
                    return total;
                }

                // End moves keyboard focus to the last virtualized preset.
                RaisePreview(list, Key.End);
                Button focused = WaitFocusedRow(list, list.Items.Count - 1);
                Assert.Equal(list.Items.Count - 1, list.SelectedIndex);
                Assert.Same(h.Vm.Presets.Items[^1], focused.CommandParameter);
                Assert.True(CountDescendants<NavButton>(list) < 20,
                    "keyboard navigation must keep the list virtualized");

                // Home and paging stay inside the list and keep focus on the
                // virtualized selected row.
                RaisePreview(focused, Key.Home);
                focused = WaitFocusedRow(list, 0);
                Assert.Equal(0, list.SelectedIndex);
                Assert.Same(h.Vm.Presets.Items[0], focused.CommandParameter);
                RaisePreview(focused, Key.PageDown);
                PumpUntil(() => list.SelectedIndex > 0 && Keyboard.FocusedElement is Button,
                    "PageDown selects a row and focuses its button");
                int pageDownIndex = list.SelectedIndex;
                Assert.InRange(pageDownIndex, 1, list.Items.Count - 2);
                focused = WaitFocusedRow(list, pageDownIndex);
                Assert.Same(h.Vm.Presets.Items[pageDownIndex], focused.CommandParameter);
                RaisePreview(focused, Key.PageUp);
                PumpUntil(() => list.SelectedIndex < pageDownIndex && Keyboard.FocusedElement is Button,
                    "PageUp selects a previous row and focuses its button");
                focused = WaitFocusedRow(list, list.SelectedIndex);
                Assert.True(list.SelectedIndex < pageDownIndex);
                Assert.Same(h.Vm.Presets.Items[list.SelectedIndex], focused.CommandParameter);

                RaisePreview(focused, Key.End);
                focused = WaitFocusedRow(list, list.Items.Count - 1);
                Assert.Equal(list.Items.Count - 1, list.SelectedIndex);

                // Up/Down move between rows without leaving the list.
                RaisePreview(focused, Key.Up);
                focused = WaitFocusedRow(list, list.Items.Count - 2);
                Assert.Equal(list.Items.Count - 2, list.SelectedIndex);
                Assert.Same(h.Vm.Presets.Items[^2], focused.CommandParameter);
                RaisePreview(focused, Key.Down);
                focused = WaitFocusedRow(list, list.Items.Count - 1);
                Assert.Equal(list.Items.Count - 1, list.SelectedIndex);
                Assert.Same(h.Vm.Presets.Items[^1], focused.CommandParameter);

                // Enter activates the focused preset through the existing command.
                RaisePreview(focused, Key.Enter);
                PumpUntil(() => h.Channel.SentWrites.Count == 2, "quick apply writes from keyboard");
                PumpMs(800);
                Assert.Equal(h.Vm.Presets.Items[^1].Id, h.Vm.QuickSelectedPreset?.Id);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void QuickSelect_MixedKeyboardThenFocusedRow_SpaceAppliesFocusedRowNotStaleSelection()
    {
        DevicePreset[] presets = Enumerable.Range(0, 30)
            .Select(i => FullPreset($"Quick {i:00}", power: 30 + i))
            .ToArray();
        RunOnSta(registered: true, presets, h =>
        {
            Connect(h);
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Change;
            var window = new MainWindow { DataContext = h.Vm, Width = 1280, Height = 720 };
            try
            {
                window.Show();
                h.Vm.NavigateCommand.Execute("main");
                PumpMs(600);
                MainPage page = FindDescendant<MainPage>(window)
                    ?? throw new InvalidOperationException("MainPage not found");
                var list = Assert.IsType<ListBox>(page.FindName("QuickPresetItems"));
                Assert.True(list.Focus());
                PumpMs(100);
                var end = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(list), 0, Key.End)
                {
                    RoutedEvent = Keyboard.PreviewKeyDownEvent,
                };
                list.RaiseEvent(end);
                PumpMs(150);
                Assert.Equal(list.Items.Count - 1, list.SelectedIndex);

                // Focus another row (as a mouse click does) while list.SelectedItem
                // still points to the row reached by keyboard navigation.
                PresetListItemViewModel target = h.Vm.Presets.Items[^2];
                Button targetButton = FindQuickPresetButton(page, target);
                Assert.True(targetButton.Focus());
                PumpMs(100);
                Assert.Equal(list.Items.Count - 1, list.SelectedIndex);
                Assert.Same(target, Assert.IsAssignableFrom<Button>(Keyboard.FocusedElement).CommandParameter);

                var space = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(targetButton), 0, Key.Space)
                {
                    RoutedEvent = Keyboard.PreviewKeyDownEvent,
                };
                targetButton.RaiseEvent(space);
                PumpUntil(() => h.Channel.SentWrites.Count == 2, "quick apply writes from mixed input");
                PumpMs(800);
                Assert.Equal(target.Id, h.Vm.QuickSelectedPreset?.Id);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>E9-fix2/E3 full lifecycle through the real quick list: activate
    /// -> D04 -> cancel (factual neutral state stays, dialog must not reopen)
    /// -> activate the SAME preset again (must open D04 again) -> confirm (applies,
    /// row becomes the blue active state).</summary>
    [Fact]
    public void QuickSelect_RealList_CancelThenReselectSame_AppliesOnSecondDialog()
    {
        DevicePreset preset = FullPreset("QuickLifecycle");
        RunOnSta(registered: true, [preset], h =>
        {
            Connect(h);
            PumpUntil(() => h.Vm.QuickSelectedPreset?.IsSentinel == true, "neutral custom state initially");
            int dialogs = 0;
            bool confirm = false;
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) =>
            {
                dialogs++;
                return confirm;
            };
            h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Change; // E4

            var window = new MainWindow { DataContext = h.Vm, Width = 1280, Height = 720 };
            try
            {
                window.Show();
                h.Vm.NavigateCommand.Execute("main");
                PumpMs(600);
                MainPage page = FindDescendant<MainPage>(window) ?? throw new InvalidOperationException("MainPage not found");
                PresetListItemViewModel item = h.Vm.Presets.Items[0];
                var customState = (Border?)page.FindName("QuickCustomState");
                Assert.NotNull(customState);

                // First activation: D04 opens, user cancels.
                ClickQuickPresetButton(page, item);
                PumpUntil(() => dialogs == 1, "first D04 opened");
                PumpMs(1000);
                Assert.Equal(1, dialogs); // factual state update must not reopen D04
                Assert.False(item.IsActive);
                Assert.True(h.Vm.QuickSelectedPreset?.IsSentinel);
                Assert.Equal(Visibility.Visible, customState!.Visibility);
                Assert.Empty(h.Channel.SentWrites);

                // Activate the SAME preset again: D04 must open again.
                confirm = true;
                ClickQuickPresetButton(page, item);
                PumpUntil(() => dialogs == 2, "second D04 opened after re-activating same preset");
                PumpUntil(() => h.Channel.SentWrites.Count == 2, "apply writes on second activation");
                PumpMs(800);
                Assert.Equal(preset.Id, h.Vm.QuickSelectedPreset?.Id);
                Assert.True(item.IsActive);
                Assert.Equal(Visibility.Collapsed, customState.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>E9-fix3/E3 regression: create a second preset on the Presets page,
    /// return to Main — the quick list must offer working rows and factual active
    /// state immediately (no manual device edit needed to "unstick" it). Drives
    /// the real window/navigation/list buttons; asserts the control state stepwise.</summary>
    [Fact]
    public void QuickSelect_AfterCreatingSecondPreset_WorksAfterReturningToMain()
    {
        DevicePreset first = FullPreset("FirstPreset");
        RunOnSta(registered: true, [first], h =>
        {
            Connect(h);
            int dialogs = 0;
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) =>
            {
                dialogs++;
                return true;
            };
            h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Change; // E4
            h.Vm.PresetNameDialogOverride = (_, initial, _, _) => initial.Length > 0 ? initial : "SecondPreset";

            var window = new MainWindow { DataContext = h.Vm, Width = 1280, Height = 720 };
            try
            {
                window.Show();
                h.Vm.NavigateCommand.Execute("profiles");
                PumpMs(500);

                h.Vm.CreatePresetCommand.Execute(null);
                PumpUntil(() => h.Vm.Presets.Items.Count == 2, "second preset created");

                h.Vm.NavigateCommand.Execute("main");
                PumpMs(800);

                MainPage page = FindDescendant<MainPage>(window) ?? throw new InvalidOperationException("MainPage not found");
                var list = (ItemsControl?)page.FindName("QuickPresetItems") ?? throw new InvalidOperationException("QuickPresetItems not found");
                PresetListItemViewModel firstItem = h.Vm.Presets.Items.First(i => i.Name == "FirstPreset");
                PresetListItemViewModel secondItem = h.Vm.Presets.Items.First(i => i.Name == "SecondPreset");
                string State() => $"items={list.Items.Count} vm={(h.Vm.QuickSelectedPreset?.Name ?? "null")}";

                Assert.True(FindQuickPresetButton(page, firstItem).IsEnabled, $"quick list disabled after returning to main: {State()}");
                Assert.Equal(2, list.Items.Count); // real presets only; neutral state is separate
                Assert.True(secondItem.IsActive); // newly captured preset matches the base
                Assert.False(firstItem.IsActive);

                ClickQuickPresetButton(page, firstItem);
                PumpUntil(() => dialogs == 1, $"D04 opened for other preset after create+return: {State()}");
                PumpUntil(() => h.Channel.SentWrites.Count == 2, "apply writes for first preset");
                PumpMs(800);
                Assert.Equal(first.Id, h.Vm.QuickSelectedPreset?.Id);
                Assert.True(firstItem.IsActive);
                Assert.False(secondItem.IsActive);

                // Library mutations on the Presets page must be reflected in the
                // real quick list immediately on return (no manual edit needed).
                string[] ListNames() => list.Items.Cast<PresetListItemViewModel>().Select(i => i.Name).ToArray();
                void BackToMain(string what)
                {
                    h.Vm.NavigateCommand.Execute("main");
                    PumpMs(400);
                    Assert.Equal(h.Vm.Presets.Items.Count, list.Items.Count);
                    Assert.True(list.Items.Count > 0 && FindQuickPresetButton(page, h.Vm.Presets.Items[0]).IsEnabled,
                        $"quick list disabled after {what}: items={list.Items.Count}");
                }

                h.Vm.NavigateCommand.Execute("profiles");
                PumpMs(300);
                h.Vm.Presets.SelectedItem = h.Vm.Presets.Items.First(i => i.Name == "FirstPreset");
                h.Vm.PresetNameDialogOverride = (_, _, _, _) => "FirstRenamed";
                h.Vm.RenamePresetCommand.Execute(null);
                BackToMain("rename");
                Assert.Contains("FirstRenamed", ListNames());

                h.Vm.NavigateCommand.Execute("profiles");
                PumpMs(300);
                h.Vm.PresetNameDialogOverride = (_, initial, _, _) => initial;
                h.Vm.DuplicatePresetCommand.Execute(null);
                BackToMain("duplicate");
                Assert.Equal(3, list.Items.Count); // three real presets

                h.Vm.NavigateCommand.Execute("profiles");
                PumpMs(300);
                h.Vm.Presets.SelectedItem = h.Vm.Presets.Items.First(i => i.Name == "FirstRenamed");
                h.Vm.DeletePresetCommand.Execute(null); // confirmation override returns true
                BackToMain("delete");
                Assert.Equal(2, list.Items.Count);
                Assert.DoesNotContain("FirstRenamed", ListNames());

                string importPath = Path.Combine(h.Dir, "import-fix3.json");
                var importStore = new PresetStore(importPath);
                DevicePreset imported = DevicePreset.Create(Guid.NewGuid(), "ImportedOne",
                    [new PresetFieldValue(FieldId.TotalEffectStrength, 61)]);
                Assert.True(importStore.TryWritePresetFile(importPath, imported, out _));
                h.Vm.ImportFileDialogOverride = () => importPath;
                h.Vm.ImportPresetCommand.Execute(null);
                BackToMain("import");
                Assert.Contains("ImportedOne", ListNames());

                int writesBefore = h.Channel.SentWrites.Count;
                PresetListItemViewModel importedItem = list.Items.Cast<PresetListItemViewModel>().First(i => i.Name == "ImportedOne");
                ClickQuickPresetButton(page, importedItem);
                PumpUntil(() => h.Channel.SentWrites.Count == writesBefore + 1, "apply imported preset via quick list after import");
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ---- E4: PowerLimit decision (RH-11) ----

    private static DevicePreset TotalAndPower(string name, long power)
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.TotalEffectStrength, 65),
            new(FieldId.PowerLimit, power),
        ]);

    private static byte[] PresetFileBytes(Harness h)
        => File.ReadAllBytes(Path.Combine(h.Dir, "presets.json"));

    /// <summary>E4: raising the limit (50→80) with "Change" writes the whole
    /// preset with PowerLimit strictly last; the preset becomes active.</summary>
    [Fact]
    public void Apply_PowerLimitRaised_Change_PacketLast_AndPresetActive()
    {
        DevicePreset preset = TotalAndPower("RaiseMe", power: 80);
        long[]? asked = null;
        int asks = 0;
        RunOnSta(registered: true, [preset], h =>
        {
            Connect(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.PresetPowerLimitDialogOverride = (current, target) =>
            {
                asks++;
                asked = [current, target];
                return PresetPowerLimitChoice.Change;
            };

            h.Vm.ApplyPresetCommand.Execute(null);
            PumpUntil(() => h.Channel.SentWrites.Count == 2, "raise writes sent");
            PumpMs(1000);

            Assert.Equal(1, asks); // exactly one PowerLimit decision per application
            Assert.Equal([50L, 80L], asked!);
            Assert.Equal(
                [(FieldId.TotalEffectStrength, 65), (FieldId.PowerLimit, 80)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
            Assert.Equal(80, h.Channel.Visible[(FieldId.PowerLimit, 0)]);
            Assert.Equal("ok", h.Vm.Presets.StatusKind);
            Assert.Contains(h.Vm.Diagnostics.VisibleEntries,
                e => e.MessageKey == "Diag_MsgPresetApplied" && e.Level == DiagLevel.Info);
            Assert.True(h.Vm.Presets.Items[0].IsActive);
            Assert.Equal(preset.Id, h.Vm.QuickSelectedPreset?.Id);
        });
    }

    /// <summary>E4: lowering with "Keep current" applies everything else,
    /// sends no PowerLimit packet, is not an error, leaves the saved preset
    /// file byte-identical, and does NOT mark the preset active (its stored
    /// PowerLimit still differs from the device).</summary>
    [Fact]
    public void Apply_PowerLimitLowered_KeepCurrent_NoPacket_FileUnchanged_NotActive()
    {
        DevicePreset preset = TotalAndPower("KeepMe", power: 40);
        long[]? asked = null;
        int asks = 0;
        RunOnSta(registered: true, [preset], h =>
        {
            Connect(h);
            byte[] before = PresetFileBytes(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.PresetPowerLimitDialogOverride = (current, target) =>
            {
                asks++;
                asked = [current, target];
                return PresetPowerLimitChoice.KeepCurrent;
            };

            h.Vm.ApplyPresetCommand.Execute(null);
            PumpUntil(() => h.Channel.SentWrites.Count == 1, "rest applied");
            PumpMs(1000);

            Assert.Equal(1, asks);
            Assert.Equal([50L, 40L], asked!);
            Assert.Equal([(FieldId.TotalEffectStrength, 65)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
            Assert.DoesNotContain(h.Channel.SentWrites, w => w.Field == FieldId.PowerLimit);
            Assert.Equal(50, h.Channel.Visible[(FieldId.PowerLimit, 0)]);
            Assert.Equal("ok", h.Vm.Presets.StatusKind); // conscious skip is not an error
            Assert.Contains("without changing the Power Limit", h.Vm.Presets.StatusText);
            Assert.Contains(h.Vm.Diagnostics.VisibleEntries,
                e => e.MessageKey == "Diag_MsgPresetPowerLimitKept" && e.Level == DiagLevel.Info);
            Assert.Contains(h.Vm.Diagnostics.VisibleEntries,
                e => e.MessageKey == "Diag_MsgPresetAppliedWithoutPowerLimit");
            Assert.Equal(before, PresetFileBytes(h)); // saved preset untouched
            Assert.False(h.Vm.Presets.Items[0].IsActive); // stored PL still differs
            Assert.True(h.Vm.QuickSelectedPreset?.IsSentinel);
            Assert.Equal(FieldId.PowerLimit, Assert.Single(h.Vm.Presets.Rows, r => r.IsDiffering).Field);
        });
    }

    /// <summary>E4: PowerLimit already equal to the preset — no PowerLimit
    /// dialog at all, and no PowerLimit packet.</summary>
    [Fact]
    public void Apply_PowerLimitEqual_NoDialogNoPacket()
    {
        DevicePreset preset = TotalAndPower("EqualMe", power: 50); // seed PL is 50
        int asks = 0;
        RunOnSta(registered: true, [preset], h =>
        {
            Connect(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.PresetPowerLimitDialogOverride = (_, _) =>
            {
                asks++;
                return PresetPowerLimitChoice.Change;
            };

            h.Vm.ApplyPresetCommand.Execute(null);
            PumpUntil(() => h.Channel.SentWrites.Count == 1, "total applied");
            PumpMs(800);

            Assert.Equal(0, asks);
            Assert.Equal([(FieldId.TotalEffectStrength, 65)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
            Assert.Equal("ok", h.Vm.Presets.StatusKind);
        });
    }

    /// <summary>E4: the Cancel outcome (Esc/close on the real dialog) aborts
    /// the whole application — zero packets, preset file unchanged, no
    /// error status.</summary>
    [Fact]
    public void Apply_PowerLimitCancelChoice_CancelsEverything()
    {
        RunOnSta(registered: true, [TotalAndPower("CancelPl", power: 40)], h =>
        {
            Connect(h);
            byte[] before = PresetFileBytes(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Cancel;

            h.Vm.ApplyPresetCommand.Execute(null);
            PumpMs(1500);

            Assert.Empty(h.Channel.SentWrites);
            Assert.Equal(before, PresetFileBytes(h));
            Assert.Equal(string.Empty, h.Vm.Presets.StatusText); // silent cancel, like D04 cancel
            Assert.Equal("neutral", h.Vm.Presets.StatusKind);
        });
    }

    /// <summary>E4 critical guard: PowerLimit equal at the first evaluation
    /// (no dialog), but the session snapshot moves while D04 is open (an
    /// immediate PowerLimit edit completes and recaptures it: 50→60). The
    /// re-validation must surface the PowerLimit dialog before any preset
    /// write — the limit must never be written unconfirmed. Choosing
    /// "Keep" here means the only PowerLimit packet ever sent is the user's
    /// own drift edit itself.</summary>
    [Fact]
    public void Apply_PowerLimitEqualThenSnapshotDrift_DialogAtRecheck_KeepSendsNoPresetLimit()
    {
        DevicePreset preset = TotalAndPower("DriftMe", power: 50); // equal to seed
        long[]? asked = null;
        RunOnSta(registered: true, [preset], h =>
        {
            Connect(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) =>
            {
                // Snapshot drift while the general dialog is open.
                SettingsWriteResult drift = h.Session.TryWriteField(FieldId.PowerLimit, 0, 60);
                Assert.Equal(SettingsWriteOutcome.AppliedVerified, drift.Outcome);
                return true;
            };
            h.Vm.PresetPowerLimitDialogOverride = (current, target) =>
            {
                asked = [current, target];
                return PresetPowerLimitChoice.KeepCurrent;
            };

            h.Vm.ApplyPresetCommand.Execute(null);
            PumpUntil(() => h.Channel.SentWrites.Count == 2, "drift write + total applied");
            PumpMs(1000);

            Assert.Equal([60L, 50L], asked!); // dialog shown at recheck with the NEW current
            Assert.Equal(
                [(FieldId.PowerLimit, 60), (FieldId.TotalEffectStrength, 65)],
                h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray()); // no preset PowerLimit packet
            Assert.Equal(60, h.Channel.Visible[(FieldId.PowerLimit, 0)]);
            Assert.Equal("ok", h.Vm.Presets.StatusKind);
            Assert.Contains(h.Vm.Diagnostics.VisibleEntries,
                e => e.MessageKey == "Diag_MsgPresetAppliedWithoutPowerLimit");
        });
    }

    /// <summary>E4: the device PowerLimit diverged externally between the
    /// dialog and the write. Even with "Change", the writer stale guard
    /// refuses before send — zero packets, honest failure, no wrong limit.</summary>
    [Fact]
    public void Apply_PowerLimitExternalStale_ChangeRefusedHonestly()
    {
        RunOnSta(registered: true, [TotalAndPower("StaleMe", power: 40)], h =>
        {
            Connect(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.PresetPowerLimitDialogOverride = (_, _) =>
            {
                h.Channel.Visible[(FieldId.PowerLimit, 0)] = 60; // external change after the dialog
                return PresetPowerLimitChoice.Change;
            };

            h.Vm.ApplyPresetCommand.Execute(null);
            PumpUntil(() => h.Vm.Presets.StatusKind == "error" && h.Vm.Presets.StatusText.Contains("Could not apply"),
                "honest failure status");
            PumpMs(500);

            Assert.Empty(h.Channel.SentWrites); // stale guard stopped op #1 before send
            Assert.Equal(100, h.Channel.Visible[(FieldId.TotalEffectStrength, 0)]); // untouched
            Assert.Equal(60, h.Channel.Visible[(FieldId.PowerLimit, 0)]); // external value untouched
            Assert.Equal(h.Vm.Loc["Footer_PresetApplyFailed"], h.Vm.SaveStatusText);
            Assert.False(h.Vm.Presets.Items[0].IsActive);
        });
    }

    /// <summary>E4: disconnect in the middle of the group (after the second
    /// sent packet, before its read-back — so only the first write verifies)
    /// stops honestly — PowerLimit is never sent.</summary>
    [Fact]
    public void Apply_DisconnectMidGroup_PartialHonest_PowerLimitNotSent()
    {
        DevicePreset preset = DevicePreset.Create(Guid.NewGuid(), "DropMe",
        [
            new(FieldId.TotalEffectStrength, 65),
            new(FieldId.StaticDampeningStrength, 5),
            new(FieldId.PowerLimit, 40),
        ]);
        RunOnSta(registered: true, [preset], h =>
        {
            try
            {
                Connect(h);
                h.Channel.DisconnectAfterSentWrites = 2;
                h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
                h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
                h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Change;

                h.Vm.ApplyPresetCommand.Execute(null);
                PumpUntil(() => h.Channel.SentWrites.Count == 2, "two writes sent before drop");
                PumpUntil(() => h.Vm.Presets.StatusText.Contains("Partially applied: 1 of 3"), "partial status");
                PumpMs(500);

                Assert.Equal(
                    [(FieldId.TotalEffectStrength, 65), (FieldId.StaticDampeningStrength, 5)],
                    h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
                Assert.DoesNotContain(h.Channel.SentWrites, w => w.Field == FieldId.PowerLimit);
                Assert.Equal(50, h.Channel.Visible[(FieldId.PowerLimit, 0)]);
                // E6: latched terminal failure shows the lockout footer.
                Assert.Equal(h.Vm.Loc["Footer_WriteLockout"], h.Vm.SaveStatusText);
                Assert.False(h.Vm.Presets.Items[0].IsActive);
            }
            finally
            {
                ProcessWriteLockout.ResetForTests();
            }
        });
    }

    /// <summary>E0-fix1 regression: snapshot publication mutates UI-bound
    /// collections (Periphery rows) and must be serialized on the UI thread.
    /// A background-thread ShowSnapshot must not mutate them inline; the work
    /// is marshaled and applied only when the UI dispatcher pumps. On the
    /// pre-fix code the background call mutated the collections immediately
    /// (and could race a concurrent disconnect refresh into an
    /// IndexOutOfRangeException inside PeripheryViewModel.Fill).</summary>
    [Fact]
    public void ShowSnapshot_FromBackgroundThread_IsMarshaledToUiThread()
    {
        RunOnSta(registered: true, [], h =>
        {
            Connect(h);
            string before = h.Vm.Periphery.PinsLeft[0].ValueText;
            Assert.NotEqual("—", before);

            // Task.Run mirrors the production failure path: a thread-pool
            // continuation publishing a snapshot after disconnect.
            Task task = Task.Run(() => h.Vm.ShowSnapshot(null));
            Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "background ShowSnapshot did not return");
            Assert.True(task.Exception is null, task.Exception?.ToString());

            // The STA dispatcher has not pumped since the background call
            // returned, so the marshaled publication must not be visible yet.
            Assert.Equal(before, h.Vm.Periphery.PinsLeft[0].ValueText);

            PumpUntil(() => h.Vm.Periphery.PinsLeft[0].ValueText == "—",
                "null snapshot applied on the UI thread");
        });
    }

    private static SettingsSnapshot PublicationSnapshot()
    {
        var hardware = new HardwareSettings
        {
            EncoderCPR = 4096, IntegralGain = 100, ProportionalGain = 10, ForceEnabled = 1,
            DebugTorque = 0, AmplifierGain = 1, CalibrationMagnitude = 5, CalibrationSpeed = 100,
            PowerLimit = 50, BrakingLimit = 30, PositionSmoothing = 0, SpeedBufferSize = 2,
            EncoderDirection = 1, ForceDirection = 1, PolePairs = 15, Raw = new RawPayload64(new byte[64]),
        };
        var effect = new EffectSettings
        {
            MotionRange = 540, StaticDampeningStrength = 2, SoftStopDampeningStrength = 0,
            TotalEffectStrength = 100, IntegratedSpringStrength = 0, SoftStopRange = 10,
            SoftStopStrength = 100, DirectXConstantDirection = -1, DirectXSpringStrength = 0,
            DirectXConstantStrength = 100, DirectXPeriodicStrength = 30, DynamicDampeningStrength = 12,
            Raw = new RawPayload64(new byte[64]),
        };
        var gpio = new GpioSettings(0, [0, 0, 0, 0, 0, 0, 0, 0, 2, 2], Enumerable.Repeat((byte)1, 32).ToArray(), 0, 0, 10, 2, new RawPayload64(new byte[64]));
        var adc = new AdcSettings(
            new ushort[3], new ushort[] { 32767, 32767, 32767 },
            new byte[] { 50, 50, 50 }, new byte[3], new byte[] { 100, 100, 100 }, new byte[3],
            new RawPayload64(new byte[64]));
        return SettingsSnapshot.Capture(hardware, effect, gpio, adc, new FirmwareVersion(1, 26, 1, 1), true);
    }

    /// <summary>E0-fix2: marshaling is not limited to thread-pool callers — a
    /// dedicated (non-pool) thread must also marshal instead of mutating
    /// UI-bound collections inline.</summary>
    [Fact]
    public void ShowSnapshot_FromDedicatedThread_IsMarshaledToUiThread()
    {
        RunOnSta(registered: true, [], h =>
        {
            Connect(h);
            string before = h.Vm.Periphery.PinsLeft[0].ValueText;
            Assert.NotEqual("—", before);

            Exception? bgError = null;
            using var done = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                try { h.Vm.ShowSnapshot(null); }
                catch (Exception ex) { bgError = ex; }
                finally { done.Set(); }
            });
            thread.Start();
            Assert.True(done.Wait(TimeSpan.FromSeconds(10)), "dedicated-thread ShowSnapshot did not return");
            thread.Join();
            Assert.True(bgError is null, bgError?.ToString());
            Assert.Equal(before, h.Vm.Periphery.PinsLeft[0].ValueText);

            PumpUntil(() => h.Vm.Periphery.PinsLeft[0].ValueText == "—",
                "null snapshot applied on the UI thread");
        });
    }

    /// <summary>E0-fix2: a caller on another STA thread (not the captured UI
    /// dispatcher thread) must also marshal.</summary>
    [Fact]
    public void ShowSnapshot_FromOtherStaThread_IsMarshaledToUiThread()
    {
        RunOnSta(registered: true, [], h =>
        {
            Connect(h);
            string before = h.Vm.Periphery.PinsLeft[0].ValueText;
            Assert.NotEqual("—", before);

            Exception? bgError = null;
            ApartmentState callerState = ApartmentState.Unknown;
            using var done = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                try
                {
                    callerState = Thread.CurrentThread.GetApartmentState();
                    h.Vm.ShowSnapshot(null);
                }
                catch (Exception ex) { bgError = ex; }
                finally { done.Set(); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(done.Wait(TimeSpan.FromSeconds(10)), "other-STA ShowSnapshot did not return");
            thread.Join();
            Assert.Equal(ApartmentState.STA, callerState);
            Assert.True(bgError is null, bgError?.ToString());
            Assert.Equal(before, h.Vm.Periphery.PinsLeft[0].ValueText);

            PumpUntil(() => h.Vm.Periphery.PinsLeft[0].ValueText == "—",
                "null snapshot applied on the UI thread");
        });
    }

    /// <summary>E0-fix2: a queued stale publication must not overwrite a newer
    /// synchronous publication (monotonic ticket), even though FIFO dispatcher
    /// order would run the stale entry first.</summary>
    [Fact]
    public void ShowSnapshot_StaleQueuedPublication_DoesNotOverwriteNewerClear()
    {
        RunOnSta(registered: true, [], h =>
        {
            Connect(h);
            SettingsSnapshot? connected = h.Session.Snapshot;
            Assert.NotNull(connected);
            Assert.NotEqual("—", h.Vm.Periphery.PinsLeft[0].ValueText);

            // Queue a publication of the connected snapshot in the background;
            // it cannot run until this STA thread pumps.
            Task queued = Task.Run(() => h.Vm.ShowSnapshot(connected));
            Assert.True(queued.Wait(TimeSpan.FromSeconds(10)), "background ShowSnapshot did not return");
            Assert.True(queued.Exception is null, queued.Exception?.ToString());

            // Newer synchronous clear on the UI thread jumps the queue.
            h.Vm.ShowSnapshot(null);
            Assert.Equal("—", h.Vm.Periphery.PinsLeft[0].ValueText);

            // Pumping now runs the stale entry: it must be skipped by ticket.
            PumpMs(600);
            Assert.Equal("—", h.Vm.Periphery.PinsLeft[0].ValueText);
        });
    }

    /// <summary>E0-fix2: a snapshot queued before a disconnect/reconnect cycle
    /// must not publish over the new generation's state.</summary>
    [Fact]
    public void ShowSnapshot_QueuedBeforeReconnect_DoesNotPublishAfterGenerationChange()
    {
        RunOnSta(registered: true, [], h =>
        {
            Connect(h);
            SettingsSnapshot? oldSnapshot = h.Session.Snapshot;
            Assert.NotNull(oldSnapshot);

            Task queued = Task.Run(() => h.Vm.ShowSnapshot(oldSnapshot));
            Assert.True(queued.Wait(TimeSpan.FromSeconds(10)), "background ShowSnapshot did not return");

            h.Vm.ShowSnapshot(null); // newer synchronous clear (higher ticket)

            Assert.Equal(GenericCommandOutcome.Sent, Task.Run(() => h.Session.TryReboot()).Result.Outcome);
            PumpUntil(() => !h.Vm.IsDeviceConnected, "disconnected after reboot");
            h.Channel.PowerCycle();
            h.Channel.ReconnectAsNewGeneration();
            h.Session.RestartAutoReconnect();
            Assert.True(Task.Run(() => h.Session.Connect()).Result);
            PumpUntil(() => h.Vm.IsDeviceConnected, "reconnected in a new generation");
            PumpMs(800);

            Assert.True(h.Vm.IsDeviceConnected);
            Assert.NotEqual("—", h.Vm.Periphery.PinsLeft[0].ValueText);
            Assert.Equal(100, h.Vm.Effects.TotalEffect);
        });
    }

    /// <summary>E0-fix2: concurrent background publications racing a disconnect
    /// must not throw or corrupt collections; the final synchronous state wins.</summary>
    [Fact]
    public void ShowSnapshot_ConcurrentPublicationAndDisconnect_NoCrash()
    {
        RunOnSta(registered: true, [], h =>
        {
            Connect(h);
            SettingsSnapshot? connected = h.Session.Snapshot;
            Assert.NotNull(connected);
            using var gate = new ManualResetEventSlim(false);
            Task[] workers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                gate.Wait(TimeSpan.FromSeconds(10));
                for (int i = 0; i < 25; i++)
                {
                    h.Vm.ShowSnapshot(connected);
                }
            })).ToArray();

            gate.Set();
            Assert.Equal(GenericCommandOutcome.Sent, Task.Run(() => h.Session.TryReboot()).Result.Outcome);
            PumpUntil(() => !h.Vm.IsDeviceConnected, "disconnected during concurrent publication");
            Assert.True(Task.WaitAll(workers, TimeSpan.FromSeconds(15)), "publication workers did not finish");
            Assert.All(workers, t => Assert.True(t.Exception is null, t.Exception?.ToString()));

            h.Vm.ShowSnapshot(null);
            PumpMs(600);
            Assert.Equal("—", h.Vm.Periphery.PinsLeft[0].ValueText);
            Assert.Equal(4, h.Vm.Periphery.PinsLeft.Count);
            Assert.Equal(4, h.Vm.Periphery.PinsRight.Count);
        });
    }

    /// <summary>E0-fix2: a VM created without a captured UI dispatcher (off
    /// UI/STA thread) serializes concurrent publications under the gate
    /// instead of racing collection mutation.</summary>
    [Fact]
    public void ShowSnapshot_WithoutCapturedDispatcher_ConcurrentCallsAreSerialized()
    {
        RunOnSta(registered: true, [], h =>
        {
            SettingsSnapshot snapshot = PublicationSnapshot();
            MainViewModel vm = Task.Run(() => TestVms.Create(
                new LocalizationService("en"), "main", _ => { }, _ => { },
                session: null)).Result;
            try
            {
                using var gate = new ManualResetEventSlim(false);
                Task[] workers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
                {
                    gate.Wait(TimeSpan.FromSeconds(10));
                    for (int i = 0; i < 25; i++)
                    {
                        vm.ShowSnapshot(i % 2 == 0 ? snapshot : null);
                    }
                })).ToArray();
                gate.Set();
                Assert.True(Task.WaitAll(workers, TimeSpan.FromSeconds(15)), "workers did not finish");
                Assert.All(workers, t => Assert.True(t.Exception is null, t.Exception?.ToString()));

                vm.ShowSnapshot(null);
                Assert.Equal("—", vm.Periphery.PinsLeft[0].ValueText);
                Assert.Equal(4, vm.Periphery.PinsLeft.Count);
                Assert.Equal(4, vm.Periphery.PinsRight.Count);
                Assert.Equal(2, vm.Periphery.Encoders.Count);
            }
            finally
            {
                try { vm.StopTimersForTests(); } catch { }
            }
        });
    }

    /// <summary>E0-fix2: publication queued to a dispatcher that has shut down
    /// is dropped with a journal entry instead of throwing on the caller.</summary>
    [Fact]
    public void ShowSnapshot_AfterDispatcherShutdown_DroppedWithJournalEntry()
    {
        StaTestHost.Run(() =>
        {
            MainViewModel? vm = null;
            Exception? threadError = null;
            using var created = new ManualResetEventSlim(false);
            var thread = new Thread(() =>
            {
                try
                {
                    vm = TestVms.Create(
                        new LocalizationService("en"), "main", _ => { }, _ => { },
                        session: null);
                    created.Set();

                    Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                    var frame = new DispatcherFrame();
                    var timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
                    {
                        Interval = TimeSpan.FromMilliseconds(20),
                    };
                    timer.Tick += (_, _) =>
                    {
                        if (dispatcher.HasShutdownFinished)
                        {
                            timer.Stop();
                            frame.Continue = false;
                        }
                    };
                    timer.Start();
                    Dispatcher.PushFrame(frame);
                }
                catch (Exception ex)
                {
                    threadError = ex;
                    created.Set();
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(created.Wait(10000, TestContext.Current.CancellationToken), "VM was not created on the dedicated STA thread");
            Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "dedicated STA thread did not finish");
            Assert.True(threadError is null, threadError?.ToString());
            Assert.NotNull(vm);

            using var published = new ManualResetEventSlim(false);
            Exception? publishError = null;
            Task task = Task.Run(() =>
            {
                try { vm!.ShowSnapshot(null); }
                catch (Exception ex) { publishError = ex; }
                finally { published.Set(); }
            }, TestContext.Current.CancellationToken);
            Assert.True(published.Wait(10000, TestContext.Current.CancellationToken), "post-shutdown ShowSnapshot did not return");
            Assert.True(task.Exception is null, task.Exception?.ToString());
            Assert.True(publishError is null, publishError?.ToString());

            // The journal entry itself is marshaled to this STA dispatcher;
            // pump until it becomes visible.
            PumpUntil(() => vm!.Diagnostics.VisibleEntries.Any(
                e => e.Message.Contains("shutting down", StringComparison.OrdinalIgnoreCase)),
                "dispatcher-shutdown journal entry");
            try { vm.StopTimersForTests(); } catch { }
        });
    }

    /// <summary>E4: the PowerLimit packet itself is not applied (read-back
    /// mismatch on the last write) — honest partial, limit unchanged.</summary>
    [Fact]
    public void Apply_PowerLimitPacketIgnored_PartialHonest()
    {
        RunOnSta(registered: true, [TotalAndPower("PlFail", power: 40)], h =>
        {
            try
            {
                Connect(h);
                h.Channel.IgnoreWritesForField = FieldId.PowerLimit;
                h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
                h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
                h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.Change;

                h.Vm.ApplyPresetCommand.Execute(null);
                PumpUntil(() => h.Channel.SentWrites.Count == 2, "both packets sent");
                PumpUntil(() => h.Vm.Presets.StatusText.Contains("Partially applied: 1 of 2"), "partial status");
                PumpMs(500);

                Assert.Equal(65, h.Channel.Visible[(FieldId.TotalEffectStrength, 0)]);
                Assert.Equal(50, h.Channel.Visible[(FieldId.PowerLimit, 0)]);
                Assert.Contains(h.Vm.Diagnostics.VisibleEntries, e => e.MessageKey == "Diag_MsgPresetPartial");
                // E6: latched terminal failure shows the lockout footer.
                Assert.Equal(h.Vm.Loc["Footer_WriteLockout"], h.Vm.SaveStatusText);
                Assert.False(h.Vm.Presets.Items[0].IsActive);
            }
            finally
            {
                ProcessWriteLockout.ResetForTests();
            }
        });
    }

    /// <summary>E4 review Minor-1: a partial failure under "keep current"
    /// reports the denominator of the EXECUTED writes (PowerLimit excluded),
    /// not of the pre-dialog evaluation.</summary>
    [Fact]
    public void Apply_PowerLimitKeep_Partial_DenominatorExcludesPowerLimit()
    {
        DevicePreset preset = DevicePreset.Create(Guid.NewGuid(), "KeepPartial",
        [
            new(FieldId.TotalEffectStrength, 65),
            new(FieldId.StaticDampeningStrength, 5),
            new(FieldId.PowerLimit, 40),
        ]);
        RunOnSta(registered: true, [preset], h =>
        {
            try
            {
                Connect(h);
                h.Channel.IgnoreWritesForField = FieldId.StaticDampeningStrength;
                h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
                h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
                h.Vm.PresetPowerLimitDialogOverride = (_, _) => PresetPowerLimitChoice.KeepCurrent;

                h.Vm.ApplyPresetCommand.Execute(null);
                PumpUntil(() => h.Channel.SentWrites.Count == 2, "total+static sent");
                PumpUntil(() => h.Vm.Presets.StatusText.Contains("Partially applied: 1 of 2"), "partial status excludes PL");
                PumpMs(500);

                Assert.Equal(
                    [(FieldId.TotalEffectStrength, 65), (FieldId.StaticDampeningStrength, 5)],
                    h.Channel.SentWrites.Select(w => (w.Field, w.Value)).ToArray());
                Assert.Equal(50, h.Channel.Visible[(FieldId.PowerLimit, 0)]);
                Assert.False(h.Vm.Presets.Items[0].IsActive);
            }
            finally
            {
                ProcessWriteLockout.ResetForTests();
            }
        });
    }

    /// <summary>E4 edge: only PowerLimit differs and the user keeps it —
    /// nothing is written, the kept-only status shows (ok, not an error),
    /// and the saved preset file is unchanged.</summary>
    [Fact]
    public void Apply_OnlyPowerLimitDiffers_KeepCurrent_KeptOnlyStatus()
    {
        DevicePreset preset = DevicePreset.Create(Guid.NewGuid(), "OnlyPl",
        [
            new(FieldId.PowerLimit, 40),
        ]);
        long[]? asked = null;
        int asks = 0;
        RunOnSta(registered: true, [preset], h =>
        {
            Connect(h);
            byte[] before = PresetFileBytes(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.PresetPowerLimitDialogOverride = (current, target) =>
            {
                asks++;
                asked = [current, target];
                return PresetPowerLimitChoice.KeepCurrent;
            };

            h.Vm.ApplyPresetCommand.Execute(null);
            PumpUntil(() => h.Vm.Presets.StatusText == h.Vm.Loc["Page_Presets_PowerLimitKeptOnly"], "kept-only status");
            PumpMs(500);

            Assert.Equal(1, asks);
            Assert.Equal([50L, 40L], asked!);
            Assert.Empty(h.Channel.SentWrites);
            Assert.Equal(before, PresetFileBytes(h));
            Assert.Equal("ok", h.Vm.Presets.StatusKind);
            Assert.NotEqual(h.Vm.Loc["Footer_PresetApplyFailed"], h.Vm.SaveStatusText);
            Assert.Contains(h.Vm.Diagnostics.VisibleEntries,
                e => e.MessageKey == "Diag_MsgPresetPowerLimitKeptOnly");
            Assert.False(h.Vm.Presets.Items[0].IsActive);
        });
    }

    /// <summary>E4: RU localization of the decision — the dialog seam receives
    /// the same values and the RU strings are the production ones.</summary>
    [Fact]
    public void Apply_PowerLimitDecision_RuStrings()
    {
        long[]? asked = null;
        RunOnSta(registered: true, [TotalAndPower("RuMe", power: 40)], h =>
        {
            Connect(h);
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.PresetPowerLimitDialogOverride = (current, target) =>
            {
                asked = [current, target];
                return PresetPowerLimitChoice.Change;
            };

            Assert.Equal("Ограничение мощности", h.Vm.Loc["Dialog_PresetPowerLimit_Title"]);
            Assert.Contains("Изменить ограничение мощности", h.Vm.Loc["Dialog_PresetPowerLimit_Question"]);
            Assert.Equal("Оставить текущий", h.Vm.Loc["Dialog_PresetPowerLimit_KeepCurrent"]);
            Assert.Equal("Изменить", h.Vm.Loc["Dialog_PresetPowerLimit_Change"]);
            Assert.Equal("Текущее значение: {0}%", h.Vm.Loc["Dialog_PresetPowerLimit_Current"]);

            h.Vm.ApplyPresetCommand.Execute(null);
            PumpUntil(() => h.Channel.SentWrites.Count == 2, "ru apply writes");
            PumpMs(800);

            Assert.Equal([50L, 40L], asked!);
            Assert.Contains("применён", h.Vm.Presets.StatusText);
        }, locTag: "ru");
    }

    [Fact]
    public void RenderPresetApplyDialog_Compact_SavePngs()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E9-fix1");
            Directory.CreateDirectory(dir);

            void Render(string title, string message, string applyText, string cancelText, string fileName)
            {
                var dialog = new RacingHub.App.Views.ConfirmDialog(title, message, applyText, cancelText, compact: true);
                dialog.Show();
                PumpMs(500);
                dialog.UpdateLayout();
                Assert.True(dialog.ActualHeight < 250, $"compact dialog must be shorter than the plain 250: actual {dialog.ActualHeight}");
                var target = new RenderTargetBitmap((int)dialog.ActualWidth, (int)dialog.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                target.Render(dialog);
                string path = Path.Combine(dir, fileName);
                using (var stream = File.Create(path))
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(target));
                    encoder.Save(stream);
                }

                dialog.Close();
                Assert.True(new FileInfo(path).Length > 3000, $"render too small: {fileName}");
            }

            Render("Применение пресета", "Применить настройки пресета «LMU — LMGT3»?", "Применить", "Отмена", "preset-apply-dialog-ru.png");
            Render("Применение пресета",
                "Применить настройки пресета «LMU — LMGT3»?\nУгол поворота будет ограничен максимумом текущей лицензии: 1080°.\nНедоступные на текущей лицензии параметры будут пропущены: Dynamic dampening.",
                "Применить", "Отмена", "preset-apply-dialog-ru-clamp.png");
            Render("Apply preset", "Apply settings of preset \"LMU — LMGT3\"?", "Apply", "Cancel", "preset-apply-dialog-en.png");
        });
    }

    [Fact]
    public void RenderStage3_BothSizesAndLanguages_SavePngs()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E9-stage3");
            Directory.CreateDirectory(dir);

            void Render(bool registered, DevicePreset seed, string language, double width, double height, string pageKey, string fileName)
            {
                string storeDir = Path.Combine(Path.GetTempPath(), "RacingHubPresetRender3-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(storeDir);
                try
                {
                    var store = new PresetStore(Path.Combine(storeDir, "presets.json"));
                    Assert.True(store.TrySaveAll([seed], out _));
                    var channel = new FakeHidChannel(registered);
                    var session = new FFBeastSession(new FakeHidTransport(channel));
                    using (session)
                    {
                        Assert.True(session.Connect());
                        var loc = new LocalizationService(language);
                        var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, presetStore: store);
                        vm.ShowSnapshot(session.Snapshot);
                        vm.Presets.SelectedItem = vm.Presets.Items[0];
                        var window = new MainWindow { DataContext = vm, Width = width, Height = height };
                        window.Show();
                        vm.NavigateCommand.Execute(pageKey);
                        var frame = new DispatcherFrame();
                        var deadline = DateTime.UtcNow.AddMilliseconds(900);
                        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
                        {
                            Interval = TimeSpan.FromMilliseconds(40),
                        };
                        timer.Tick += (_, _) =>
                        {
                            if (DateTime.UtcNow > deadline)
                            {
                                frame.Continue = false;
                            }
                        };
                        timer.Start();
                        Dispatcher.PushFrame(frame);
                        window.UpdateLayout();

                        var target = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
                        target.Render(window);
                        string path = Path.Combine(dir, fileName);
                        using (var stream = File.Create(path))
                        {
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(target));
                            encoder.Save(stream);
                        }

                        window.Close();
                        Assert.True(new FileInfo(path).Length > 5000, $"render too small: {fileName}");
                    }
                }
                finally
                {
                    try { Directory.Delete(storeDir, recursive: true); } catch (IOException) { }
                }
            }

            DevicePreset differing = FullPreset("LMU — LMGT3");
            DevicePreset matching = FullPreset("LMU — LMGT3", total: 100, power: 50); // equals fake seed
            Render(true, differing, "ru", 1280, 720, "profiles", "presets-1280x720-ru.png");
            Render(true, differing, "ru", 1920, 1032, "profiles", "presets-1920x1032-ru.png");
            Render(true, differing, "en", 1280, 720, "profiles", "presets-1280x720-en.png");
            Render(true, differing, "en", 1920, 1032, "profiles", "presets-1920x1032-en.png");
            Render(true, matching, "ru", 1280, 720, "main", "main-quickpreset-1280x720-ru.png");
            Render(true, matching, "en", 1920, 1032, "main", "main-quickpreset-1920x1032-en.png");
        });
    }
}
