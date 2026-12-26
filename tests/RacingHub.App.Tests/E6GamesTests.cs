using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;

namespace RacingHub.App.Tests;

/// <summary>E6 Games tab: single UI location, in-row preset selector, separate
/// unlink button, factual Power Limit toggle through existing consent flows,
/// no programmatic writes/dialogs, dangling preset and missing-EXE fallback.</summary>
[Collection("WpfSta")]
public sealed class E6GamesTests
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

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (T nested in Descendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    private static DevicePreset Preset(string name, long power = 50)
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.MotionRange, 540),
            new(FieldId.TotalEffectStrength, 100),
            new(FieldId.PowerLimit, power),
        ]);

    private static DevicePreset PresetWithoutPowerLimit(string name)
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.MotionRange, 540),
            new(FieldId.TotalEffectStrength, 100),
        ]);

    private static MainViewModel CreateVm(
        IReadOnlyList<DevicePreset> presets,
        IReadOnlyList<GameEntry> games,
        Func<IReadOnlyList<GameEntry>, bool> saveGames,
        FFBeastSession? session = null)
    {
        var loc = new LocalizationService("en");
        var initial = new AppSettings { Language = "en", Games = [.. games] };
        MainViewModel vm = TestVms.Create(
            loc,
            "profiles",
            _ => { },
            _ => { },
            session,
            initialAppSettings: initial,
            saveGames: saveGames);
        vm.Presets.ReplacePresets(presets, null);
        if (session is not null)
        {
            vm.ShowSnapshot(session.Snapshot);
        }
        return vm;
    }

    private static Grid FindGameRow(DependencyObject root, string gameName)
        => Descendants<Grid>(root).First(g =>
            g.ContextMenu is not null
            && g.DataContext is GameListItemViewModel item
            && item.Name == gameName);

    private static ComboBox FindCombo(Grid row)
        => Descendants<ComboBox>(row).Single(c => c.Name == "GamePresetCombo");

    private static PresetBindingOption Option(ComboBox combo, Guid presetId)
        => combo.Items.OfType<PresetBindingOption>().Single(o => o.Id == presetId);

    private static Button FindUnlink(Grid row)
        => Descendants<Button>(row).Single(b => b.Name == "UnlinkPresetButton");

    private static CheckBox FindPowerLimitCheckBox(Grid row)
        => Descendants<CheckBox>(row).Single(c => c.Name == "PowerLimitConsentCheckBox");

    private static TextBlock FindPlaceholder(Grid row)
        => Descendants<TextBlock>(row).Single(t => t.Name == "PresetPlaceholderText");

    private static void TogglePowerLimit(GamesPage page, CheckBox checkBox)
    {
        _ = page;
        Window window = Assert.IsAssignableFrom<Window>(Window.GetWindow(checkBox));
        UiTestSupport.EnsureInteractiveWindowGeometry(window, "E6 Power Limit toggle");
        UiTestSupport.RealLeftClick(
            window,
            checkBox.PointToScreen(new Point(checkBox.ActualWidth / 2, checkBox.ActualHeight / 2)),
            settleAfterUpMs: 80);
        PumpMs(150);
    }

    private static void RealClick(FrameworkElement element)
    {
        Window window = Assert.IsAssignableFrom<Window>(Window.GetWindow(element));
        UiTestSupport.EnsureInteractiveWindowGeometry(window, "E6 real click");
        UiTestSupport.RealLeftClick(
            window,
            element.PointToScreen(new Point(element.ActualWidth / 2, element.ActualHeight / 2)),
            settleAfterUpMs: 80);
    }

    private static void SelectComboItemByUser(ComboBox combo, Guid presetId)
    {
        Window window = Assert.IsAssignableFrom<Window>(Window.GetWindow(combo));
        UiTestSupport.EnsureInteractiveWindowGeometry(window, "E6 combo selection");
        UiTestSupport.EnsureRealInputForeground(window);
        combo.Focus();
        UiTestSupport.PumpUntil(() => combo.IsKeyboardFocused, "preset combo keyboard focus", 2000);
        Point arrow = combo.PointToScreen(new Point(combo.ActualWidth - 14, combo.ActualHeight / 2));
        UiTestSupport.RealLeftClick(window, arrow, settleAfterUpMs: 80);
        combo.UpdateLayout();
        var popup = combo.Template.FindName("PART_Popup", combo) as Popup;
        Assert.NotNull(popup);
        UiTestSupport.PumpUntil(() => popup!.IsOpen, "preset dropdown opens after real click", 2500);
        Assert.True(popup!.IsOpen, "preset dropdown did not open");
        FrameworkElement popupRoot = Assert.IsAssignableFrom<FrameworkElement>(popup.Child);
        ComboBoxItem[] items = Descendants<ComboBoxItem>(popupRoot).ToArray();
        ComboBoxItem target = items.Single(i =>
            i.DataContext is PresetBindingOption option && option.Id == presetId);
        Point targetCenter = target.PointToScreen(new Point(target.ActualWidth / 2, target.ActualHeight / 2));
        UiTestSupport.RealClickWithHold(window, targetCenter, 150, popup: popup);
        UiTestSupport.PumpUntil(() => !popup.IsOpen, "preset dropdown closes after selection", 2500);
    }
    private static void RaiseKey(UIElement target, Key key)
    {
        var args = new KeyEventArgs(
            Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(target),
            0,
            key)
        {
            RoutedEvent = Keyboard.KeyDownEvent,
        };
        target.RaiseEvent(args);
        PumpMs(80);
    }

    [Fact]
    public void KeyboardComboBox_SelectsAndAssignsPreset_WithNoMouse()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = Preset("P1", power: 50);
            DevicePreset p2 = Preset("P2", power: 80);
            var game = new GameEntry { Id = Guid.NewGuid(), Name = "G1", ExecutablePath = @"C:\Games\missing-g1.exe", PresetId = p1.Id };
            var saved = new List<IReadOnlyList<GameEntry>>();
            MainViewModel vm = CreateVm([p1, p2], [game], games =>
            {
                saved.Add(games);
                return true;
            });
            vm.ConsentDialogProvider = _ =>
                new ConsentDialogResult(Cancelled: false, GrantConsent: false, Error: null);

            var page = new GamesPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            try
            {
                window.Show();
                UiTestSupport.EnsureWindowActiveForWpf(window);
                PumpMs(300);
                Grid row = FindGameRow(window, "G1");
                ComboBox combo = FindCombo(row);
                Assert.True(combo.Focus());
                PumpMs(100);
                Assert.True(combo.IsKeyboardFocused);

                // Keyboard-only path: open drop-down, highlight the next preset, commit.
                RaiseKey(combo, Key.F4);
                Assert.True(combo.IsDropDownOpen);
                RaiseKey(combo, Key.Down);
                RaiseKey(combo, Key.Enter);
                PumpMs(250);

                Assert.Single(saved);
                Assert.Equal(p2.Id, vm.Games.Items.Single().PresetId);
                row = FindGameRow(window, "G1");
                combo = FindCombo(row);
                Assert.Equal(p2.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    [Trait("Category", "RealInput")]
    public void RealComboBox_MouseDownHold_SelectionCommitsToBinding()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = Preset("P1", power: 50);
            DevicePreset p2 = Preset("P2", power: 80);
            var game = new GameEntry { Id = Guid.NewGuid(), Name = "G1", ExecutablePath = @"C:\Games\missing-g1.exe", PresetId = p1.Id };
            var saved = new List<IReadOnlyList<GameEntry>>();
            MainViewModel vm = CreateVm([p1, p2], [game], games =>
            {
                saved.Add(games);
                return true;
            });
            vm.ConsentDialogProvider = _ =>
                new ConsentDialogResult(Cancelled: false, GrantConsent: false, Error: null);

            var page = new GamesPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            try
            {
                window.Show();
                PumpMs(300);
                UiTestSupport.EnsureInteractiveWindowGeometry(window, "E6 RealComboBox_MouseDownHold");
                Grid row = FindGameRow(window, "G1");
                ComboBox combo = FindCombo(row);
                UiTestSupport.RealClickWithHold(
                    window,
                    combo.PointToScreen(new Point(combo.ActualWidth - 14, combo.ActualHeight / 2)),
                    100);
                PumpMs(150);
                combo.UpdateLayout();
                Popup? popup = combo.Template.FindName("PART_Popup", combo) as Popup;
                Assert.NotNull(popup);
                Assert.True(popup!.IsOpen, "preset dropdown did not open");
                var popupRoot = Assert.IsAssignableFrom<FrameworkElement>(popup.Child);
                ComboBoxItem target = Descendants<ComboBoxItem>(popupRoot)
                    .Single(i => i.DataContext is PresetBindingOption o && o.Id == p2.Id);
                // Human-like press -> Dispatcher pumping -> release. While the
                // button is held, the Popup must stay open and the ComboBox must
                // keep its old selection (row pointer handling must not steal focus).
                UiTestSupport.RealClickWithHold(
                    window,
                    target.PointToScreen(new Point(target.ActualWidth / 2, target.ActualHeight / 2)),
                    150,
                    () =>
                    {
                        Assert.True(popup.IsOpen, "preset popup closed before mouse-up");
                        Assert.True(combo.IsKeyboardFocusWithin, "ComboBox lost keyboard focus on mouse-down");
                        Assert.Equal(p1.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
                    },
                    popup: popup);
                UiTestSupport.PumpUntil(() => saved.Count == 1, "popup selection commits binding");

                Assert.Single(saved);
                Assert.Equal(p2.Id, vm.Games.Items.Single().PresetId);
                row = FindGameRow(window, "G1");
                combo = FindCombo(row);
                Assert.Equal(p2.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    [Trait("Category", "RealInput")]
    public void UnboundGame_ComboPlaceholder_HidesDuringDialog_AndRestoresOnCancel_ReassignReplaceUnlink()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = Preset("P1", power: 50);
            DevicePreset p2 = Preset("P2", power: 80);
            var game = new GameEntry { Id = Guid.NewGuid(), Name = "G1", ExecutablePath = @"C:\Games\missing-g1.exe" };
            var saved = new List<IReadOnlyList<GameEntry>>();
            MainViewModel vm = CreateVm([p1, p2], [game], games =>
            {
                saved.Add(games);
                return true;
            });

            var page = new GamesPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            bool cancelNext = false;
            int dialogCalls = 0;
            vm.ConsentDialogProvider = _ =>
            {
                dialogCalls++;
                window.UpdateLayout();
                Grid rowNow = FindGameRow(window, "G1");
                ComboBox comboNow = FindCombo(rowNow);
                TextBlock placeholderNow = FindPlaceholder(rowNow);
                PresetBindingOption picked = Assert.IsType<PresetBindingOption>(comboNow.SelectedItem);
                Assert.NotNull(picked.Id);
                Assert.NotEqual(Visibility.Visible, placeholderNow.Visibility);
                Assert.False(placeholderNow.IsVisible, "placeholder text must not overlap the chosen preset in the dialog");
                // Stored binding is still the previous one until confirmation.
                Assert.NotEqual(picked.Id, vm.Games.Items.Single().PresetId);
                return cancelNext
                    ? new ConsentDialogResult(Cancelled: true, GrantConsent: false, Error: null)
                    : new ConsentDialogResult(Cancelled: false, GrantConsent: false, Error: null);
            };

            try
            {
                window.Show();
                PumpMs(300);
                UiTestSupport.EnsureInteractiveWindowGeometry(window, "E6 UnboundGame");
                Grid row = FindGameRow(window, "G1");
                ComboBox combo = FindCombo(row);
                TextBlock placeholder = FindPlaceholder(row);
                Assert.Null(combo.SelectedItem);
                Assert.Equal(Visibility.Visible, placeholder.Visibility);
                Assert.Equal(vm.Loc["Settings_Games_Unbound"], placeholder.Text);

                // Assign -> cancel: placeholder hides while dialog is pending and returns on restore.
                cancelNext = true;
                SelectComboItemByUser(combo, p2.Id);
                UiTestSupport.PumpUntil(() => dialogCalls == 1, "first combo selection reaches consent dialog");
                Assert.Equal(1, dialogCalls);
                Assert.Empty(saved);
                Assert.Null(vm.Games.Items.Single().PresetId);
                row = FindGameRow(window, "G1");
                combo = FindCombo(row);
                placeholder = FindPlaceholder(row);
                Assert.Null(combo.SelectedItem);
                Assert.Equal(Visibility.Visible, placeholder.Visibility);
                Assert.Equal(vm.Loc["Settings_Games_Unbound"], placeholder.Text);

                // Assign -> confirm: placeholder remains hidden, binding and UI update.
                cancelNext = false;
                SelectComboItemByUser(combo, p2.Id);
                UiTestSupport.PumpUntil(() => dialogCalls == 2 && saved.Count == 1,
                    "second combo selection confirms binding");
                Assert.Equal(2, dialogCalls);
                Assert.Single(saved);
                Assert.Equal(p2.Id, vm.Games.Items.Single().PresetId);
                row = FindGameRow(window, "G1");
                combo = FindCombo(row);
                Assert.Equal(p2.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
                Assert.Equal(Visibility.Collapsed, FindPlaceholder(row).Visibility);

                // Replace -> confirm: placeholder stays hidden throughout.
                SelectComboItemByUser(combo, p1.Id);
                UiTestSupport.PumpUntil(() => dialogCalls == 3 && saved.Count == 2,
                    "third combo selection replaces binding");
                Assert.Equal(3, dialogCalls);
                Assert.Equal(2, saved.Count);
                Assert.Equal(p1.Id, vm.Games.Items.Single().PresetId);
                row = FindGameRow(window, "G1");
                combo = FindCombo(row);
                Assert.Equal(p1.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
                Assert.Equal(Visibility.Collapsed, FindPlaceholder(row).Visibility);

                // Unlink: selection clears and placeholder returns (no overlap).
                RealClick(FindUnlink(row));
                UiTestSupport.PumpUntil(() => saved.Count == 3 && vm.Games.Items.Single().PresetId is null,
                    "unlink saves cleared binding");
                Assert.Equal(3, saved.Count);
                Assert.Null(vm.Games.Items.Single().PresetId);
                row = FindGameRow(window, "G1");
                combo = FindCombo(row);
                placeholder = FindPlaceholder(row);
                Assert.Null(combo.SelectedItem);
                Assert.Equal(Visibility.Visible, placeholder.Visibility);
                Assert.Equal(vm.Loc["Settings_Games_Unbound"], placeholder.Text);

                // Assign again after unlink.
                SelectComboItemByUser(combo, p2.Id);
                UiTestSupport.PumpUntil(() => dialogCalls == 4 && saved.Count == 4,
                    "fourth combo selection reassigns binding");
                Assert.Equal(4, dialogCalls);
                Assert.Equal(4, saved.Count);
                Assert.Equal(p2.Id, vm.Games.Items.Single().PresetId);
                row = FindGameRow(window, "G1");
                Assert.Equal(p2.Id, ((PresetBindingOption)FindCombo(row).SelectedItem!).Id);
                Assert.Equal(Visibility.Collapsed, FindPlaceholder(row).Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    [Trait("Category", "RealInput")]
    public void RealComboBoxUserSelection_AssignsReplacesAndReassignsAfterUnlink()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = Preset("P1", power: 50);
            DevicePreset p2 = Preset("P2", power: 80);
            var game = new GameEntry { Id = Guid.NewGuid(), Name = "G1", ExecutablePath = @"C:\Games\missing-g1.exe", PresetId = p1.Id };
            var otherGame = new GameEntry
            {
                Id = Guid.NewGuid(),
                Name = "G2",
                ExecutablePath = @"C:\Games\missing-g2.exe",
                PresetId = p1.Id,
                PowerLimitConsentPresetId = p1.Id,
                PowerLimitConsentValue = 50,
            };
            var saved = new List<IReadOnlyList<GameEntry>>();
            var channel = new FakeHidChannel(registered: true);
            var session = new FFBeastSession(new FakeHidTransport(channel));
            Assert.True(session.Connect());
            MainViewModel vm = CreateVm([p1, p2], [game, otherGame], games =>
            {
                saved.Add(games);
                return true;
            }, session);
            PresetPowerLimitConsentRequest? lastRequest = null;
            vm.ConsentDialogProvider = request =>
            {
                lastRequest = request;
                return vm.ShowConsentDialog(request);
            };
            bool cancelNextDialog = false;
            bool grantConsentNextDialog = false;
            var autoClick = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(80),
            };
            autoClick.Tick += (_, _) =>
            {
                var dialog = Application.Current?.Windows.OfType<PresetPowerLimitConsentDialog>().FirstOrDefault();
                if (dialog is null)
                {
                    return;
                }

                autoClick.Stop();
                bool grant = grantConsentNextDialog;
                string buttonName = cancelNextDialog ? "CancelButton" : "ApplyButton";
                cancelNextDialog = false;
                grantConsentNextDialog = false;
                if (grant && buttonName == "ApplyButton")
                {
                    var allow = Assert.IsType<CheckBox>(dialog.FindName("AllowConsent"));
                    allow.IsChecked = true;
                }

                var button = Assert.IsType<Button>(dialog.FindName(buttonName));
                RealClick(button);
            };

            var mainWindow = new MainWindow { Width = 1280, Height = 720, DataContext = vm };
            var previousMainWindow = Application.Current?.MainWindow;
            try
            {
                if (Application.Current is not null)
                {
                    Application.Current.MainWindow = mainWindow;
                }

                mainWindow.Show();
                vm.NavigateCommand.Execute("profiles");
                vm.SelectProfilesTabCommand.Execute("games");
                PumpMs(350);
                UiTestSupport.EnsureInteractiveWindowGeometry(mainWindow, "E6 RealComboBoxUserSelection");
                Grid row = FindGameRow(mainWindow, "G1");
                ComboBox combo = FindCombo(row);

                // Cancel replacement first, then replace successfully through the real dialog.
                cancelNextDialog = true;
                autoClick.Start();
                SelectComboItemByUser(combo, p2.Id);
                PumpMs(200);
                Assert.Empty(saved);
                Assert.Equal(p1.Id, vm.Games.Items.Single(i => i.Name == "G1").PresetId);
                Assert.NotNull(lastRequest);
                Assert.Equal(game.Id, lastRequest!.Game.Id);
                Assert.Equal("G1", lastRequest.Game.Name);
                Assert.Equal("P2", lastRequest.PresetName);
                Assert.Equal(80, lastRequest.PowerLimit);
                Assert.True(lastRequest.Rebinding);
                row = FindGameRow(mainWindow, "G1");
                combo = FindCombo(row);
                Assert.Equal(p1.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
                Assert.NotNull(System.Windows.Data.BindingOperations.GetBindingExpression(
                    combo, ComboBox.SelectedItemProperty));

                // Language switch must not write or lose the preserved selection/binding.
                vm.SetLanguageCommand.Execute("ru");
                PumpMs(150);
                Assert.Empty(saved);
                row = FindGameRow(mainWindow, "G1");
                combo = FindCombo(row);
                Assert.Equal(p1.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
                Assert.NotNull(System.Windows.Data.BindingOperations.GetBindingExpression(
                    combo, ComboBox.SelectedItemProperty));
                vm.SetLanguageCommand.Execute("en");
                PumpMs(150);
                row = FindGameRow(mainWindow, "G1");
                combo = FindCombo(row);
                Assert.Equal(p1.Id, ((PresetBindingOption)combo.SelectedItem!).Id);

                // Replace with Power Limit consent granted: binding, consent and UI reflect it.
                grantConsentNextDialog = true;
                autoClick.Start();
                SelectComboItemByUser(combo, p2.Id);
                PumpMs(200);
                Assert.Single(saved);
                Assert.Equal(p2.Id, vm.Games.Items.Single(i => i.Name == "G1").PresetId);
                Assert.Equal(p2.Id, saved[0].Single(i => i.Name == "G1").PresetId);
                Assert.Equal(p2.Id, saved[0].Single(i => i.Name == "G1").PowerLimitConsentPresetId);
                Assert.Equal(80, saved[0].Single(i => i.Name == "G1").PowerLimitConsentValue);
                Assert.Equal(p1.Id, saved[0].Single(i => i.Name == "G2").PresetId);
                Assert.Equal(p1.Id, saved[0].Single(i => i.Name == "G2").PowerLimitConsentPresetId);
                row = FindGameRow(mainWindow, "G1");
                combo = FindCombo(row);
                Assert.Equal(p2.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
                Assert.Contains("P2", vm.Games.Items.Single(i => i.Name == "G1").StateText, StringComparison.Ordinal);
                Assert.Contains("G1", vm.Presets.Items.Single(p => p.Id == p2.Id).BoundGamesText, StringComparison.Ordinal);
                Assert.DoesNotContain("G1", vm.Presets.Items.Single(p => p.Id == p1.Id).BoundGamesText, StringComparison.Ordinal);
                Assert.True(FindPowerLimitCheckBox(row).IsChecked == true);

                // Replace with Power Limit consent denied: old consent is invalidated.
                grantConsentNextDialog = false;
                autoClick.Start();
                SelectComboItemByUser(combo, p1.Id);
                PumpMs(200);
                Assert.Equal(2, saved.Count);
                Assert.Equal(p1.Id, saved[1].Single(i => i.Name == "G1").PresetId);
                Assert.Null(saved[1].Single(i => i.Name == "G1").PowerLimitConsentPresetId);
                row = FindGameRow(mainWindow, "G1");
                combo = FindCombo(row);
                Assert.Equal(p1.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
                Assert.False(FindPowerLimitCheckBox(row).IsChecked == true);

                // Unlink with a real button click, then assign again through the real dropdown.
                row = FindGameRow(mainWindow, "G1");
                Button unlink = FindUnlink(row);
                RealClick(unlink);
                PumpMs(150);
                if (saved.Count != 3)
                {
                    string diagnostics = UiTestSupport.RecentInputDiagnostics();
                    Assert.Fail(
                        $"unlink must save cleared binding: saved.Count={saved.Count}, expected=3" +
                        (diagnostics.Length == 0 ? string.Empty
                            : Environment.NewLine + "Real-input diagnostics:" + Environment.NewLine + diagnostics));
                }
                Assert.Null(vm.Games.Items.Single(i => i.Name == "G1").PresetId);
                Assert.Equal(p1.Id, vm.Games.Items.Single(i => i.Name == "G2").PresetId);
                Assert.DoesNotContain("G1", vm.Presets.Items.Single(p => p.Id == p1.Id).BoundGamesText, StringComparison.Ordinal);
                row = FindGameRow(mainWindow, "G1");
                combo = FindCombo(row);
                Assert.Null(combo.SelectedItem);
                Assert.Equal(Visibility.Visible, FindPlaceholder(row).Visibility);
                Assert.NotNull(System.Windows.Data.BindingOperations.GetBindingExpression(
                    combo, ComboBox.SelectedItemProperty));

                // Reassign after unlink and verify preset cards on both Profiles and Main.
                autoClick.Start();
                SelectComboItemByUser(combo, p1.Id);
                PumpMs(200);
                Assert.Equal(4, saved.Count);
                Assert.Equal(p1.Id, vm.Games.Items.Single(i => i.Name == "G1").PresetId);
                Assert.Equal(p1.Id, saved[3].Single(i => i.Name == "G1").PresetId);
                Assert.Equal(p1.Id, saved[3].Single(i => i.Name == "G2").PresetId);
                row = FindGameRow(mainWindow, "G1");
                combo = FindCombo(row);
                Assert.Equal(p1.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
                Assert.Equal(Visibility.Collapsed, FindPlaceholder(row).Visibility);
                Assert.Contains("G1", vm.Presets.Items.Single(p => p.Id == p1.Id).BoundGamesText, StringComparison.Ordinal);

                vm.NavigateCommand.Execute("main");
                PumpMs(250);
                MainPage mainPage = Descendants<MainPage>(mainWindow).Single();
                NavButton p1Card = Descendants<NavButton>(mainPage)
                    .Single(b => b.CommandParameter is PresetListItemViewModel p && p.Id == p1.Id);
                Assert.Contains(Descendants<TextBlock>(p1Card),
                    t => t.IsVisible && t.Text.Contains("G1", StringComparison.Ordinal));
            }
            finally
            {
                autoClick.Stop();
                mainWindow.Close();
                session.Dispose();
                if (Application.Current is not null)
                {
                    Application.Current.MainWindow = previousMainWindow;
                }
            }
        });
    }

    [Fact]
    [Trait("Category", "RealInput")]
    public void RealComboBox_Assignment_PersistsToAppSettingsStore_AndRestoresAfterRestart()
    {
        StaTestHost.Run(() =>
        {
            string dir = TestIsolation.CreateTempDirectory("RacingHub-E6-restart");
            try
            {
                string settingsPath = Path.Combine(dir, "settings.json");
                string presetsPath = Path.Combine(dir, "presets.json");
                DevicePreset p1 = Preset("P1", power: 50);
                DevicePreset p2 = Preset("P2", power: 80);
                Assert.True(new PresetStore(presetsPath).TrySaveAll([p1, p2], out _));
                var game = new GameEntry { Id = Guid.NewGuid(), Name = "G1", ExecutablePath = @"C:\Games\missing-g1.exe" };
                var settings = new AppSettings { Language = "en", Games = [game] };
                Assert.True(AppSettingsStore.TrySave(settings, settingsPath, out _, out _));

                bool SaveGames(IReadOnlyList<GameEntry> games)
                {
                    settings.Games = [.. games];
                    return AppSettingsStore.TrySave(settings, settingsPath, out _, out _);
                }

                var vm1 = TestVms.Create(
                    new LocalizationService("en"),
                    "profiles",
                    _ => { },
                    _ => { },
                    presetStore: new PresetStore(presetsPath),
                    initialAppSettings: settings,
                    saveGames: SaveGames);
                vm1.ConsentDialogProvider = _ =>
                    new ConsentDialogResult(Cancelled: false, GrantConsent: true, Error: null);

                var window1 = new Window
                {
                    Width = 1280,
                    Height = 720,
                    Content = new GamesPage { DataContext = vm1 },
                };
                try
                {
                    window1.Show();
                    PumpMs(300);
                    UiTestSupport.EnsureInteractiveWindowGeometry(window1, "E6 RealComboBox_Assignment");
                    Grid row = FindGameRow(window1, "G1");
                    ComboBox combo = FindCombo(row);
                    Assert.Null(combo.SelectedItem);
                    SelectComboItemByUser(combo, p2.Id);
                    PumpMs(150);
                    row = FindGameRow(window1, "G1");
                    Assert.Equal(p2.Id, ((PresetBindingOption)FindCombo(row).SelectedItem!).Id);
                    Assert.True(FindPowerLimitCheckBox(row).IsChecked == true);
                }
                finally
                {
                    window1.Close();
                    vm1.Dispose();
                }

                // Actual on-disk settings round-trip (isolated temp path only).
                AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(settingsPath);
                GameEntry stored = Assert.Single(loaded.Settings.Games);
                Assert.Equal(game.Id, stored.Id);
                Assert.Equal(p2.Id, stored.PresetId);
                Assert.Equal(p2.Id, stored.PowerLimitConsentPresetId);
                Assert.Equal(80, stored.PowerLimitConsentValue);

                // Restart: a fresh VM built from the saved settings shows the same binding/UI.
                var vm2 = TestVms.Create(
                    new LocalizationService("en"),
                    "profiles",
                    _ => { },
                    _ => { },
                    presetStore: new PresetStore(presetsPath),
                    initialAppSettings: loaded.Settings,
                    saveGames: _ => true);
                var window2 = new Window
                {
                    Width = 1280,
                    Height = 720,
                    Content = new GamesPage { DataContext = vm2 },
                };
                try
                {
                    window2.Show();
                    PumpMs(300);
                    Grid row = FindGameRow(window2, "G1");
                    ComboBox combo = FindCombo(row);
                    Assert.Equal(p2.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
                    Assert.Equal(Visibility.Collapsed, FindPlaceholder(row).Visibility);
                    Assert.True(FindPowerLimitCheckBox(row).IsChecked == true);
                    Assert.Contains("P2", vm2.Games.Items.Single().StateText, StringComparison.Ordinal);
                    Assert.Contains("G1", vm2.Presets.Items.Single(p => p.Id == p2.Id).BoundGamesText, StringComparison.Ordinal);
                }
                finally
                {
                    window2.Close();
                    vm2.Dispose();
                }
            }
            finally
            {
                TestIsolation.DeleteDirectory(dir);
            }
        });
    }

    [Fact]
    public void InlineControls_InitRefreshLanguageAndCancel_DoNotWriteOrOpenPowerLimitDialog()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = Preset("P1");
            DevicePreset p2 = Preset("P2");
            var boundGame = new GameEntry { Id = Guid.NewGuid(), Name = "G1", ExecutablePath = @"C:\Games\missing-g1.exe", PresetId = p1.Id };
            var freeGame = new GameEntry { Id = Guid.NewGuid(), Name = "G2", ExecutablePath = @"C:\Games\missing-g2.exe" };
            var saved = new List<IReadOnlyList<GameEntry>>();
            MainViewModel vm = CreateVm([p1, p2], [boundGame, freeGame], games =>
            {
                saved.Add(games);
                return true;
            });
            int consentCalls = 0;
            vm.ConsentDialogProvider = _ =>
            {
                consentCalls++;
                return new ConsentDialogResult(Cancelled: true, GrantConsent: false, Error: null);
            };

            var page = new GamesPage { DataContext = vm };
            var window = new Window
            {
                Width = 1280,
                Height = 720,
                Content = page,
            };
            try
            {
                window.Show();
                PumpMs(300);
                Grid row = FindGameRow(window, "G1");
                ComboBox combo = FindCombo(row);
                Assert.Equal(p1.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
                Assert.Equal(["P1", "P2"], combo.Items.OfType<PresetBindingOption>().Select(o => o.Name).ToArray());
                Assert.Equal(Visibility.Collapsed, FindPlaceholder(row).Visibility);
                Assert.True(FindUnlink(row).IsEnabled);
                CheckBox toggle = FindPowerLimitCheckBox(row);
                Assert.True(toggle.IsEnabled);
                Assert.False(toggle.IsChecked == true);
                Assert.Equal(vm.Loc["Page_Games_AllowPowerLimit"], toggle.Content?.ToString());

                // Unbound row: placeholder (not a selectable "No preset" option),
                // disabled unlink and disabled Power Limit toggle.
                Grid freeRow = FindGameRow(window, "G2");
                ComboBox freeCombo = FindCombo(freeRow);
                Assert.Null(freeCombo.SelectedItem);
                Assert.Equal(["P1", "P2"], freeCombo.Items.OfType<PresetBindingOption>().Select(o => o.Name).ToArray());
                TextBlock freePlaceholder = FindPlaceholder(freeRow);
                Assert.Equal(Visibility.Visible, freePlaceholder.Visibility);
                Assert.Equal(vm.Loc["Settings_Games_Unbound"], freePlaceholder.Text);
                Assert.False(FindUnlink(freeRow).IsEnabled);
                Assert.False(FindPowerLimitCheckBox(freeRow).IsEnabled);
                Assert.Empty(saved);
                Assert.Equal(0, consentCalls);

                // Language switch refreshes texts/placeholders without a binding write or dialog.
                vm.SetLanguageCommand.Execute("ru");
                PumpMs(300);
                row = FindGameRow(window, "G1");
                combo = FindCombo(row);
                Assert.Equal(p1.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
                Assert.Equal(vm.Loc["Page_Games_AllowPowerLimit"], FindPowerLimitCheckBox(row).Content?.ToString());
                freeRow = FindGameRow(window, "G2");
                Assert.Equal(vm.Loc["Settings_Games_Unbound"], FindPlaceholder(freeRow).Text);
                Assert.Empty(saved);
                Assert.Equal(0, consentCalls);

                // Preset library refresh (rename/add) updates options and keeps selection.
                DevicePreset renamed = DevicePreset.Create(p1.Id, "P1 Renamed",
                [
                    new(FieldId.MotionRange, 540),
                    new(FieldId.TotalEffectStrength, 100),
                    new(FieldId.PowerLimit, 50),
                ]);
                vm.Presets.ReplacePresets([renamed, p2, Preset("P3")], null);
                PumpMs(200);
                row = FindGameRow(window, "G1");
                combo = FindCombo(row);
                Assert.Equal(p1.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
                Assert.Contains("P1 Renamed", combo.Items.OfType<PresetBindingOption>().Select(o => o.Name));
                Assert.Empty(saved);
                Assert.Equal(0, consentCalls);

                // User replacement via selector goes through the guarded command;
                // cancel leaves the stored binding and restores the displayed selection.
                combo.SelectedItem = Option(combo, p2.Id);
                PumpMs(100);
                Assert.Equal(1, consentCalls);
                Assert.Empty(saved);
                Assert.Equal(p1.Id, vm.Games.Items.Single(i => i.Name == "G1").PresetId);
                Assert.Equal(p1.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    [Trait("Category", "RealInput")]
    public void PowerLimitCheckBox_RealMouseAndKeyboard_GrantRevoke_NoStuckCaptureOrPressedState()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset preset = Preset("P1", power: 50);
            var game = new GameEntry
            {
                Id = Guid.NewGuid(),
                Name = "G1",
                ExecutablePath = @"C:\Games\missing-g1.exe",
                PresetId = preset.Id,
            };
            var saved = new List<IReadOnlyList<GameEntry>>();
            MainViewModel vm = CreateVm([preset], [game], games =>
            {
                saved.Add(games);
                return true;
            });
            int dialogCalls = 0;
            vm.ConsentDialogProvider = _ =>
            {
                dialogCalls++;
                return new ConsentDialogResult(Cancelled: false, GrantConsent: true, Error: null);
            };

            var page = new GamesPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            try
            {
                window.Show();
                PumpMs(300);
                UiTestSupport.EnsureInteractiveWindowGeometry(window, "E6 PowerLimitCheckBox");
                Grid row = FindGameRow(window, "G1");
                CheckBox checkBox = FindPowerLimitCheckBox(row);
                Assert.True(checkBox.IsEnabled);
                Assert.False(checkBox.IsChecked == true);
                Point checkBoxCenter = checkBox.PointToScreen(
                    new Point(checkBox.ActualWidth / 2, checkBox.ActualHeight / 2));
                Point rowOutside = row.PointToScreen(new Point(60, row.ActualHeight / 2));

                // Press outside then release over the checkbox, or press on the
                // checkbox then drag outside and release: neither is a click.
                UiTestSupport.RealDrag(window, rowOutside, checkBoxCenter);
                Assert.Equal(0, dialogCalls);
                Assert.Empty(saved);
                Assert.False(vm.Games.Items.Single().IsPowerLimitAllowed);
                UiTestSupport.RealDrag(window, checkBoxCenter, rowOutside);
                Assert.Equal(0, dialogCalls);
                Assert.Empty(saved);
                Assert.False(vm.Games.Items.Single().IsPowerLimitAllowed);
                Assert.Null(Mouse.Captured);
                Assert.False(checkBox.IsPressed);

                // Real mouse click grants (opens consent dialog via provider).
                RealClick(checkBox);
                UiTestSupport.PumpUntil(() => dialogCalls == 1 && saved.Count == 1, "real click grants Power Limit", 3000);
                Assert.Equal(1, dialogCalls);
                Assert.Single(saved);
                Assert.True(vm.Games.Items.Single().IsPowerLimitAllowed);
                row = FindGameRow(window, "G1");
                checkBox = FindPowerLimitCheckBox(row);
                Assert.True(checkBox.IsChecked == true);
                Assert.Null(Mouse.Captured);
                Assert.False(checkBox.IsPressed);

                // Real mouse click revokes without dialog.
                RealClick(checkBox);
                UiTestSupport.PumpUntil(() => saved.Count == 2 && !vm.Games.Items.Single().IsPowerLimitAllowed,
                    "real click revokes Power Limit", 3000);
                Assert.Equal(1, dialogCalls);
                Assert.Equal(2, saved.Count);
                Assert.False(vm.Games.Items.Single().IsPowerLimitAllowed);
                row = FindGameRow(window, "G1");
                checkBox = FindPowerLimitCheckBox(row);
                Assert.False(checkBox.IsChecked == true);
                Assert.Null(Mouse.Captured);
                Assert.False(checkBox.IsPressed);

                // Real keyboard Space grants.
                UiTestSupport.EnsureRealInputForeground(window);
                Assert.True(checkBox.Focus());
                UiTestSupport.PumpUntil(() => checkBox.IsKeyboardFocused, "Power Limit checkbox keyboard focus");
                UiTestSupport.RealKey(window, 0x20); // VK_SPACE
                UiTestSupport.PumpUntil(() => dialogCalls == 2 && saved.Count == 3, "Space grants Power Limit", 3000);
                Assert.Equal(2, dialogCalls);
                Assert.Equal(3, saved.Count);
                Assert.True(vm.Games.Items.Single().IsPowerLimitAllowed);
                row = FindGameRow(window, "G1");
                checkBox = FindPowerLimitCheckBox(row);
                Assert.True(checkBox.IsChecked == true);
                Assert.Null(Mouse.Captured);
                Assert.False(checkBox.IsPressed);

                // Real keyboard Enter revokes without dialog.
                UiTestSupport.EnsureRealInputForeground(window);
                Assert.True(checkBox.Focus());
                UiTestSupport.PumpUntil(() => checkBox.IsKeyboardFocused, "Power Limit checkbox keyboard focus");
                UiTestSupport.RealKey(window, 0x0D); // VK_RETURN
                UiTestSupport.PumpUntil(() => saved.Count == 4 && !vm.Games.Items.Single().IsPowerLimitAllowed,
                    "Enter revokes Power Limit", 3000);
                Assert.Equal(2, dialogCalls);
                Assert.Equal(4, saved.Count);
                Assert.False(vm.Games.Items.Single().IsPowerLimitAllowed);
                row = FindGameRow(window, "G1");
                checkBox = FindPowerLimitCheckBox(row);
                Assert.False(checkBox.IsChecked == true);
                Assert.Null(Mouse.Captured);
                Assert.False(checkBox.IsPressed);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void DeferredPresetSelection_IsInvalidated_WhenSelectionRevertsContextChangesOrComboUnloads()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = Preset("P1", power: 50);
            DevicePreset p2 = Preset("P2", power: 80);
            var game = new GameEntry { Id = Guid.NewGuid(), Name = "G1", ExecutablePath = @"C:\Games\missing-g1.exe", PresetId = p1.Id };
            var saved = new List<IReadOnlyList<GameEntry>>();
            MainViewModel vm = CreateVm([p1, p2], [game], games =>
            {
                saved.Add(games);
                return true;
            });
            int dialogCalls = 0;
            vm.ConsentDialogProvider = _ =>
            {
                dialogCalls++;
                return new ConsentDialogResult(Cancelled: true, GrantConsent: false, Error: null);
            };

            var page = new GamesPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            bool closed = false;
            try
            {
                window.Show();
                PumpMs(300);
                Grid row = FindGameRow(window, "G1");
                ComboBox combo = FindCombo(row);

                // Rapid revert before the deferred Input callback runs.
                combo.SelectedItem = Option(combo, p2.Id);
                combo.SelectedItem = Option(combo, p1.Id);
                PumpMs(150);
                Assert.Equal(0, dialogCalls);
                Assert.Empty(saved);
                Assert.Equal(p1.Id, vm.Games.Items.Single().PresetId);
                Assert.Equal(p1.Id, ((PresetBindingOption)combo.SelectedItem!).Id);

                // Context changes before the deferred callback runs.
                combo.SelectedItem = Option(combo, p2.Id);
                page.DataContext = null;
                PumpMs(150);
                Assert.Equal(0, dialogCalls);
                Assert.Empty(saved);
                Assert.Equal(p1.Id, vm.Games.Items.Single().PresetId);
                page.DataContext = vm;
                PumpMs(150);

                // The ComboBox is unloaded before the deferred callback runs.
                row = FindGameRow(window, "G1");
                combo = FindCombo(row);
                combo.SelectedItem = Option(combo, p2.Id);
                window.Close();
                closed = true;
                PumpMs(150);
                Assert.Equal(0, dialogCalls);
                Assert.Empty(saved);
                Assert.Equal(p1.Id, vm.Games.Items.Single().PresetId);
            }
            finally
            {
                if (!closed)
                {
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public void ComboBox_IsEnabled_FollowsCanMutateGamesNotification()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset preset = Preset("P1", power: 50);
            var game = new GameEntry { Id = Guid.NewGuid(), Name = "G1", ExecutablePath = @"C:\Games\missing-g1.exe", PresetId = preset.Id };
            MainViewModel vm = CreateVm([preset], [game], _ => true);
            bool blocked = false;
            vm.Games.IsVisualOperationBlocked = () => blocked;
            var page = new GamesPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            try
            {
                window.Show();
                PumpMs(300);
                Grid row = FindGameRow(window, "G1");
                ComboBox combo = FindCombo(row);
                Assert.True(combo.IsEnabled);

                var changed = new List<string?>();
                vm.Games.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
                blocked = true;
                vm.Games.NotifyHostOperationStateChanged();
                PumpMs(80);
                Assert.False(combo.IsEnabled);
                Assert.Contains(nameof(GamesViewModel.CanMutateGames), changed);

                blocked = false;
                vm.Games.NotifyHostOperationStateChanged();
                PumpMs(80);
                Assert.True(combo.IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void PresetWithoutPowerLimit_ConsentUnavailable_AndGrantNeverPersistsZeroConsent()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset noPl = PresetWithoutPowerLimit("NoPL");
            var bound = new GameEntry { Id = Guid.NewGuid(), Name = "G1", ExecutablePath = @"C:\Games\missing-g1.exe", PresetId = noPl.Id };
            var stale = new GameEntry
            {
                Id = Guid.NewGuid(),
                Name = "G2",
                ExecutablePath = @"C:\Games\missing-g2.exe",
                PresetId = noPl.Id,
                PowerLimitConsentPresetId = noPl.Id,
                PowerLimitConsentValue = 0,
            };
            var free = new GameEntry { Id = Guid.NewGuid(), Name = "G3", ExecutablePath = @"C:\Games\missing-g3.exe" };
            var saved = new List<IReadOnlyList<GameEntry>>();
            MainViewModel vm = CreateVm([noPl], [bound, stale, free], games =>
            {
                saved.Add(games);
                return true;
            });
            int dialogCalls = 0;
            PresetPowerLimitConsentRequest? request = null;
            vm.ConsentDialogProvider = r =>
            {
                dialogCalls++;
                request = r;
                return new ConsentDialogResult(Cancelled: false, GrantConsent: true, Error: null);
            };

            var page = new GamesPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            try
            {
                window.Show();
                PumpMs(300);
                GameListItemViewModel boundItem = vm.Games.Items.Single(i => i.Name == "G1");
                GameListItemViewModel staleItem = vm.Games.Items.Single(i => i.Name == "G2");
                Grid row = FindGameRow(window, "G1");
                Assert.False(boundItem.CanEditPowerLimitConsent);
                Assert.False(staleItem.CanEditPowerLimitConsent);
                Assert.False(staleItem.IsPowerLimitAllowed);
                Assert.False(FindPowerLimitCheckBox(row).IsEnabled);
                Assert.False(vm.Games.TogglePowerLimitConsentCommand.CanExecute(boundItem));
                Assert.False(vm.Games.ManagePowerLimitConsentCommand.CanExecute(boundItem));
                Assert.Equal(GameBindingOutcome.Unchanged, vm.Games.ManageGamePowerLimitConsent(boundItem));
                vm.Games.TogglePowerLimitConsentCommand.Execute(boundItem);
                PumpMs(100);
                Assert.Equal(0, dialogCalls);
                Assert.Empty(saved);

                // Binding an unbound game to a preset without PowerLimit still
                // confirms/binds, but the dialog cannot grant consent and a fake
                // grant is ignored (no zero-value consent persisted).
                row = FindGameRow(window, "G3");
                ComboBox combo = FindCombo(row);
                combo.SelectedItem = Option(combo, noPl.Id);
                PumpMs(200);
                Assert.Equal(1, dialogCalls);
                Assert.NotNull(request);
                Assert.Null(request!.PowerLimit);
                Assert.Single(saved);
                GameEntry stored = saved[0].Single(g => g.Name == "G3");
                Assert.Equal(noPl.Id, stored.PresetId);
                Assert.Null(stored.PowerLimitConsentPresetId);
                Assert.Null(stored.PowerLimitConsentValue);
                row = FindGameRow(window, "G3");
                Assert.False(FindPowerLimitCheckBox(row).IsEnabled);
                Assert.False(vm.Games.Items.Single(i => i.Name == "G3").IsPowerLimitAllowed);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void DeferredPresetSelection_TwoRows_UseIndependentVersionsAndRestoreBoth()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = Preset("P1", power: 50);
            DevicePreset p2 = Preset("P2", power: 80);
            var game1 = new GameEntry { Id = Guid.NewGuid(), Name = "G1", ExecutablePath = @"C:\Games\missing-g1.exe", PresetId = p1.Id };
            var game2 = new GameEntry { Id = Guid.NewGuid(), Name = "G2", ExecutablePath = @"C:\Games\missing-g2.exe", PresetId = p1.Id };
            var saved = new List<IReadOnlyList<GameEntry>>();
            MainViewModel vm = CreateVm([p1, p2], [game1, game2], games =>
            {
                saved.Add(games);
                return true;
            });
            int dialogCalls = 0;
            vm.ConsentDialogProvider = _ =>
            {
                dialogCalls++;
                return new ConsentDialogResult(Cancelled: true, GrantConsent: false, Error: null);
            };

            var page = new GamesPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            try
            {
                window.Show();
                PumpMs(300);
                ComboBox combo1 = FindCombo(FindGameRow(window, "G1"));
                ComboBox combo2 = FindCombo(FindGameRow(window, "G2"));
                combo1.SelectedItem = Option(combo1, p2.Id);
                combo2.SelectedItem = Option(combo2, p2.Id);
                PumpMs(250);
                Assert.Equal(2, dialogCalls);
                Assert.Empty(saved);
                Assert.Equal(p1.Id, ((PresetBindingOption)combo1.SelectedItem!).Id);
                Assert.Equal(p1.Id, ((PresetBindingOption)combo2.SelectedItem!).Id);
                Assert.All(vm.Games.Items, i => Assert.Equal(p1.Id, i.PresetId));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    [Trait("Category", "RealInput")]
    public void InlineControls_BindToggleRevokeReplaceAndUnlink_UseExistingGuardedFlows()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = Preset("P1", power: 50);
            DevicePreset p2 = Preset("P2", power: 80);
            var game = new GameEntry { Id = Guid.NewGuid(), Name = "G1", ExecutablePath = @"C:\Games\missing-g1.exe" };
            var saved = new List<IReadOnlyList<GameEntry>>();
            MainViewModel vm = CreateVm([p1, p2], [game], games =>
            {
                saved.Add(games);
                return true;
            });
            int consentCalls = 0;
            bool grantConsent = true;
            bool cancelConsent = false;
            vm.ConsentDialogProvider = _ =>
            {
                consentCalls++;
                return cancelConsent
                    ? new ConsentDialogResult(Cancelled: true, GrantConsent: false, Error: null)
                    : new ConsentDialogResult(Cancelled: false, GrantConsent: grantConsent, Error: null);
            };

            var page = new GamesPage { DataContext = vm };
            var window = new Window
            {
                Width = 1280,
                Height = 720,
                Content = page,
            };
            try
            {
                window.Show();
                PumpMs(300);
                UiTestSupport.EnsureInteractiveWindowGeometry(window, "E6 InlineControls");
                Grid row = FindGameRow(window, "G1");
                ComboBox combo = FindCombo(row);
                Assert.Null(combo.SelectedItem);
                Assert.False(FindUnlink(row).IsEnabled);
                Assert.False(FindPowerLimitCheckBox(row).IsEnabled);

                // Assign preset with Power Limit consent through the existing dialog flow.
                grantConsent = true;
                combo.SelectedItem = Option(combo, p2.Id);
                PumpMs(150);
                Assert.Equal(1, consentCalls);
                Assert.Single(saved);
                GameEntry savedGame = saved[0].Single();
                Assert.Equal(p2.Id, savedGame.PresetId);
                Assert.Equal(p2.Id, savedGame.PowerLimitConsentPresetId);
                Assert.Equal(80, savedGame.PowerLimitConsentValue);
                Assert.Equal(p2.Id, vm.Games.Items.Single().PresetId);
                Assert.Contains("G1", vm.Presets.Items.Single(p => p.Id == p2.Id).BoundGamesText);

                row = FindGameRow(window, "G1");
                combo = FindCombo(row);
                Assert.Equal(p2.Id, ((PresetBindingOption)combo.SelectedItem!).Id);
                Assert.Equal(Visibility.Collapsed, FindPlaceholder(row).Visibility);
                CheckBox toggle = FindPowerLimitCheckBox(row);
                Assert.True(toggle.IsEnabled);
                Assert.True(toggle.IsChecked == true);
                Button unlink = FindUnlink(row);
                Assert.True(unlink.IsEnabled);
                Assert.Equal(vm.Loc["Page_Games_UnlinkPreset"], AutomationProperties.GetName(unlink));
                Assert.Equal(vm.Loc["Page_Games_UnlinkPreset"], unlink.ToolTip?.ToString());

                // Turning the switch off revokes through the existing revoke flow,
                // without opening the consent dialog or writing wheelbase parameters.
                TogglePowerLimit(page, toggle);
                PumpMs(150);
                Assert.Equal(2, saved.Count);
                Assert.Equal(p2.Id, saved[1].Single().PresetId);
                Assert.Null(saved[1].Single().PowerLimitConsentPresetId);
                Assert.Null(saved[1].Single().PowerLimitConsentValue);
                Assert.Equal(1, consentCalls);
                row = FindGameRow(window, "G1");
                toggle = FindPowerLimitCheckBox(row);
                Assert.False(toggle.IsChecked == true);
                Assert.True(toggle.IsEnabled);

                // Turning it on opens the existing dialog; cancel leaves it factually off and writes nothing.
                cancelConsent = true;
                TogglePowerLimit(page, toggle);
                PumpMs(150);
                Assert.Equal(2, consentCalls);
                Assert.Equal(2, saved.Count);
                Assert.False(vm.Games.Items.Single().IsPowerLimitAllowed);
                row = FindGameRow(window, "G1");
                Assert.False(FindPowerLimitCheckBox(row).IsChecked == true);

                // Confirm grant in the dialog: factual state becomes on and consent persists.
                cancelConsent = false;
                grantConsent = true;
                toggle = FindPowerLimitCheckBox(row);
                TogglePowerLimit(page, toggle);
                PumpMs(150);
                Assert.Equal(3, consentCalls);
                Assert.Equal(3, saved.Count);
                Assert.Equal(p2.Id, saved[2].Single().PowerLimitConsentPresetId);
                Assert.Equal(80, saved[2].Single().PowerLimitConsentValue);
                row = FindGameRow(window, "G1");
                Assert.True(FindPowerLimitCheckBox(row).IsChecked == true);

                // Replacing the preset invalidates the previous consent: the switch
                // automatically reflects the new factual state (off when not granted).
                grantConsent = false;
                combo = FindCombo(row);
                combo.SelectedItem = Option(combo, p1.Id);
                PumpMs(150);
                Assert.Equal(4, consentCalls);
                Assert.Equal(4, saved.Count);
                Assert.Equal(p1.Id, saved[3].Single().PresetId);
                Assert.Null(saved[3].Single().PowerLimitConsentPresetId);
                row = FindGameRow(window, "G1");
                Assert.False(FindPowerLimitCheckBox(row).IsChecked == true);
                Assert.True(FindPowerLimitCheckBox(row).IsEnabled);

                // Separate unlink button uses the existing unbind flow: removes only
                // the binding/consent, leaves the game/preset library untouched.
                unlink = FindUnlink(row);
                Assert.True(unlink.IsEnabled);
                unlink.Command!.Execute(unlink.CommandParameter);
                PumpMs(150);
                Assert.Equal(5, saved.Count);
                GameEntry unbound = saved[4].Single();
                Assert.Null(unbound.PresetId);
                Assert.Null(unbound.PowerLimitConsentPresetId);
                Assert.Null(unbound.PowerLimitConsentValue);
                Assert.Equal(4, consentCalls); // unlink must not open the Power Limit dialog
                Assert.Null(vm.Games.Items.Single().PresetId);
                Assert.Single(vm.Games.Items);
                Assert.Equal(2, vm.Presets.Items.Count);

                row = FindGameRow(window, "G1");
                combo = FindCombo(row);
                Assert.Null(combo.SelectedItem);
                Assert.Equal(Visibility.Visible, FindPlaceholder(row).Visibility);
                Assert.False(FindUnlink(row).IsEnabled);
                Assert.False(FindPowerLimitCheckBox(row).IsEnabled);
                Assert.False(FindPowerLimitCheckBox(row).IsChecked == true);

                // Game context menu now contains only Edit/Delete (no duplicate binding commands).
                page.GameRow_ContextMenuOpening(row, null!);
                string[] tags = row.ContextMenu!.Items.OfType<MenuItem>()
                    .Select(i => i.Tag as string ?? string.Empty).ToArray();
                Assert.Equal(["edit", "delete"], tags);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void PowerLimitToggle_UpdatesWhenPresetPowerLimitChanges_WithoutWritingGames()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset preset = Preset("P1", power: 60);
            var game = new GameEntry
            {
                Id = Guid.NewGuid(),
                Name = "G1",
                ExecutablePath = @"C:\Games\missing-g1.exe",
                PresetId = preset.Id,
                PowerLimitConsentPresetId = preset.Id,
                PowerLimitConsentValue = 60,
            };
            var saved = new List<IReadOnlyList<GameEntry>>();
            MainViewModel vm = CreateVm([preset], [game], games =>
            {
                saved.Add(games);
                return true;
            });

            var window = new Window
            {
                Width = 1280,
                Height = 720,
                Content = new GamesPage { DataContext = vm },
            };
            try
            {
                window.Show();
                PumpMs(300);
                Grid row = FindGameRow(window, "G1");
                CheckBox toggle = FindPowerLimitCheckBox(row);
                Assert.True(toggle.IsChecked == true);
                Assert.True(toggle.IsEnabled);

                // Existing invalidations rules: changed preset Power Limit makes the
                // old consent invalid; the switch updates factually without a games write.
                DevicePreset updated = DevicePreset.Create(preset.Id, preset.Name,
                [
                    new(FieldId.MotionRange, 540),
                    new(FieldId.TotalEffectStrength, 100),
                    new(FieldId.PowerLimit, 90),
                ]);
                vm.Presets.ReplacePresets([updated], null);
                PumpMs(200);
                Assert.Empty(saved);
                Assert.False(vm.Games.Items.Single().IsPowerLimitAllowed);
                row = FindGameRow(window, "G1");
                Assert.False(FindPowerLimitCheckBox(row).IsChecked == true);
                Assert.True(FindPowerLimitCheckBox(row).IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void DanglingPresetAndMissingExe_ShowPlaceholderStatusesFallbackIcon_AndUnlinkStaysAvailable()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = Preset("P1");
            Guid danglingId = Guid.NewGuid();
            var game = new GameEntry
            {
                Id = Guid.NewGuid(),
                Name = "Missing Exe Game",
                ExecutablePath = @"C:\Games\does-not-exist\missing.exe",
                PresetId = danglingId,
            };
            var saved = new List<IReadOnlyList<GameEntry>>();
            MainViewModel vm = CreateVm([p1], [game], games =>
            {
                saved.Add(games);
                return true;
            });
            int consentCalls = 0;
            vm.ConsentDialogProvider = _ =>
            {
                consentCalls++;
                return new ConsentDialogResult(Cancelled: true, GrantConsent: false, Error: null);
            };

            var window = new Window
            {
                Width = 1280,
                Height = 720,
                Content = new GamesPage { DataContext = vm },
            };
            try
            {
                window.Show();
                PumpMs(350);
                Grid row = FindGameRow(window, "Missing Exe Game");
                ComboBox combo = FindCombo(row);
                Assert.Null(combo.SelectedItem);
                TextBlock placeholder = FindPlaceholder(row);
                Assert.Equal(Visibility.Visible, placeholder.Visibility);
                Assert.Equal(vm.Loc["Settings_Games_PresetNotFound"], placeholder.Text);
                Assert.Contains(vm.Loc["Settings_Games_MissingExe"], vm.Games.Items.Single().StateText);
                Assert.Contains(vm.Loc["Settings_Games_PresetNotFound"], vm.Games.Items.Single().StateText);
                Assert.Empty(saved);
                Assert.Equal(0, consentCalls);

                // Stored dangling id is preserved; unlink stays available; Power Limit
                // toggle is disabled because the bound preset is not available.
                Assert.Equal(danglingId, vm.Games.Items.Single().PresetId);
                Button unlink = FindUnlink(row);
                Assert.True(unlink.IsEnabled);
                Assert.False(FindPowerLimitCheckBox(row).IsEnabled);
                Assert.False(FindPowerLimitCheckBox(row).IsChecked == true);
                Image image = Descendants<Image>(row).Single();
                System.Windows.Shapes.Path gamepad = Descendants<System.Windows.Shapes.Path>(row)
                    .Single(p => ReferenceEquals(p.Data, Application.Current!.FindResource("GamepadGeometry")));
                Assert.Equal(Visibility.Collapsed, image.Visibility);
                Assert.Equal(Visibility.Visible, gamepad.Visibility);

                // Unlinking a dangling binding is allowed through the existing flow.
                unlink.Command!.Execute(unlink.CommandParameter);
                PumpMs(150);
                Assert.Single(saved);
                Assert.Null(saved[0].Single().PresetId);
                Assert.Null(vm.Games.Items.Single().PresetId);
                Assert.Equal(0, consentCalls);
                row = FindGameRow(window, "Missing Exe Game");
                Assert.Equal(vm.Loc["Settings_Games_Unbound"], FindPlaceholder(row).Text);
                Assert.False(FindUnlink(row).IsEnabled);
                Assert.False(FindPowerLimitCheckBox(row).IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void EmptyGamesPage_ShowsEmptyState_AndSettingsHasNoGamesUi()
    {
        StaTestHost.Run(() =>
        {
            MainViewModel vm = CreateVm([Preset("P1")], [], _ => true);

            var gamesWindow = new Window
            {
                Width = 1280,
                Height = 720,
                Content = new GamesPage { DataContext = vm },
            };
            var settingsWindow = new Window
            {
                Width = 1280,
                Height = 720,
                Content = new SettingsPage { DataContext = vm },
            };
            try
            {
                gamesWindow.Show();
                settingsWindow.Show();
                PumpMs(300);
                TextBlock empty = Descendants<TextBlock>(gamesWindow)
                    .Single(t => t.Text == vm.Loc["Settings_Games_Empty"]);
                Assert.Equal(Visibility.Visible, empty.Visibility);

                Assert.Null(settingsWindow.FindName("AutoProfilesToggle"));
                Assert.Null(settingsWindow.FindName("GamesStatusText"));
                Assert.Null(settingsWindow.FindName("AutoProfilesHintText"));
                Assert.DoesNotContain(Descendants<FrameworkElement>(settingsWindow),
                    fe => fe.ContextMenu is not null && fe.DataContext is GameListItemViewModel);
                Assert.DoesNotContain(Descendants<ComboBox>(settingsWindow),
                    c => c.Name == "GamePresetCombo");
            }
            finally
            {
                gamesWindow.Close();
                settingsWindow.Close();
            }
        });
    }
}
