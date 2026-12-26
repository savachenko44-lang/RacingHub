using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FFBeast.Core.Session;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;

namespace RacingHub.App.Tests;

/// <summary>
/// E2 navigation: approved menu groups, merged Base Settings tabs, safe route
/// fallback, session-local tab retention, settings capture/EXE-refresh hooks,
/// and lazy tab visuals so an inactive tab receives no UI updates.
/// </summary>
[Collection("WpfSta")]
public sealed class E2NavigationTests
{
    private sealed class NoOpGameIconProvider : IGameIconProvider
    {
        public void RequestIcon(string executablePath, Action<ImageSource?> completed) => completed(null);

        public void Dispose() { }
    }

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

    [Fact]
    public void BaseSettings_Tabs_Default_Select_IgnoreUnknown_AndKeepPage()
    {
        var vm = TestVms.Create(new LocalizationService("ru"), "main", _ => { }, _ => { });

        Assert.Equal("effects", vm.BaseSettingsTab);
        Assert.True(vm.IsEffectsTabSelected);
        Assert.False(vm.IsEngineeringTabSelected);

        vm.SelectBaseTabCommand.Execute("engineering");
        Assert.Equal("engineering", vm.BaseSettingsTab);
        Assert.False(vm.IsEffectsTabSelected);
        Assert.True(vm.IsEngineeringTabSelected);
        Assert.Equal("main", vm.SelectedPageKey);

        vm.SelectBaseTabCommand.Execute("backup");
        Assert.Equal("backup", vm.BaseSettingsTab);
        Assert.True(vm.IsBackupTabSelected);
        Assert.False(vm.IsEffectsTabSelected);
        Assert.False(vm.IsEngineeringTabSelected);

        vm.SelectBaseTabCommand.Execute("bogus");
        Assert.Equal("backup", vm.BaseSettingsTab);
    }

    [Fact]
    public void BaseSettings_Tab_IsSessionLocal_PersistsAcrossNavigationAndLanguage()
    {
        var vm = TestVms.Create(new LocalizationService("ru"), "main", _ => { }, _ => { });

        vm.NavigateCommand.Execute("base-settings");
        vm.SelectBaseTabCommand.Execute("engineering");
        vm.NavigateCommand.Execute("diagnostics");
        vm.SetLanguageCommand.Execute("en");
        vm.NavigateCommand.Execute("base-settings");

        Assert.Equal("base-settings", vm.SelectedPageKey);
        Assert.Equal("base-settings", vm.SelectedPage.Key);
        Assert.Equal("Base settings", vm.SelectedPageTitle);
        Assert.Equal("engineering", vm.BaseSettingsTab);
    }

    [Fact]
    public void LeavingSettings_CancelsCapture_OnNewMergedRoutes()
    {
        foreach (string destination in new[] { "base-settings", "profiles", "periphery", "diagnostics" })
        {
            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(
                loc,
                "settings",
                _ => { },
                _ => { },
                initialAppSettings: new AppSettings
                {
                    Language = "ru",
                    WheelCenterKeyboardHotkey = "Ctrl+K",
                });
            vm.Settings.BeginAssignKeyboardCommand.Execute(null);
            Assert.Equal(WheelCenterCaptureKind.Keyboard, vm.Settings.WheelCenterCaptureKind);

            vm.NavigateCommand.Execute(destination);

            Assert.Equal(WheelCenterCaptureKind.None, vm.Settings.WheelCenterCaptureKind);
            Assert.Equal("Ctrl+K", vm.Settings.WheelCenterKeyboardHotkey);
        }
    }

    [Fact]
    public void GameExeRefresh_FollowsGamesTab_NotSettings()
    {
        string dir = Path.Combine(Path.GetTempPath(), "racinghub-e2-exe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string exePath = Path.Combine(dir, "game.exe");
        try
        {
            File.WriteAllText(exePath, string.Empty);
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(
                loc,
                "main",
                _ => { },
                _ => { },
                initialAppSettings: new AppSettings
                {
                    Language = "en",
                    Games =
                    [
                        new GameEntry { Id = Guid.NewGuid(), Name = "Temp", ExecutablePath = exePath },
                    ],
                },
                gameIconProvider: new NoOpGameIconProvider());

            Assert.False(vm.Games.Items[0].IsMissing);
            File.Delete(exePath);

            vm.NavigateCommand.Execute("profiles");
            Assert.False(vm.Games.Items[0].IsMissing); // default tab is Presets; Games not visible
            vm.SelectProfilesTabCommand.Execute("games");
            Assert.True(vm.Games.Items[0].IsMissing);

            vm.Games.RefreshFilePresence();
            Assert.True(vm.Games.Items[0].IsMissing);
            vm.NavigateCommand.Execute("settings");
            Assert.Single(vm.Games.Items);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void E2_Shell_Order_BaseTabs_LazyViews_AndSingleHosts_RuEn()
    {
        StaTestHost.Run(() =>
        {
            foreach (string language in new[] { "ru", "en" })
            {
                var loc = new LocalizationService(language);
                var vm = TestVms.Create(loc, "main", _ => { }, _ => { });
                var window = new MainWindow { DataContext = vm, Width = 1280, Height = 720 };
                window.Show();
                try
                {
                    PumpMs(250);

                    string[] expectedOrder = language == "ru"
                        ? ["Главная", "Настройки базы", "Периферия", "Профили", "Диагностика", "Настройки", "О программе"]
                        : ["Home", "Base settings", "Periphery", "Profiles", "Diagnostics", "Settings", "About"];
                    string[] navOrder = Descendants<NavButton>(window)
                        .Select(b => b.CommandParameter as string)
                        .Where(k => k is not null)
                        .Cast<string>()
                        .ToArray();
                    Assert.Equal(["main", "base-settings", "periphery", "profiles", "diagnostics", "settings", "about"], navOrder);
                    Assert.Equal(expectedOrder, vm.MainPages.Concat(vm.BottomPages).Select(p => p.Title).ToArray());

                    vm.NavigateCommand.Execute("base-settings");
                    PumpMs(250);

                    BaseSettingsPage basePage = Assert.Single(Descendants<BaseSettingsPage>(window));
                    Assert.Equal(Visibility.Visible, basePage.Visibility);
                    EffectsPage hostedEffects = Assert.Single(Descendants<EffectsPage>(window));
                    Assert.True(IsDescendantOf(hostedEffects, basePage));
                    TabButton[] tabs = Descendants<TabButton>(basePage).ToArray();
                    Assert.Equal(3, tabs.Length);
                    Assert.Equal(loc["Nav_Effects"], tabs[0].Content);
                    Assert.Equal(loc["Nav_Engineering"], tabs[1].Content);
                    Assert.Equal(loc["Nav_Backup"], tabs[2].Content);
                    Assert.True(tabs[0].IsSelected);
                    Assert.False(tabs[1].IsSelected);
                    Assert.False(tabs[2].IsSelected);

                    // Only the active tab is instantiated; the hidden tab has no visual tree.
                    EffectsPage firstEffects = hostedEffects;
                    Assert.Empty(Descendants<EngineeringPage>(basePage));
                    Assert.Empty(Descendants<BackupPage>(basePage));
                    Assert.True(firstEffects.IsLoaded);

                    // Data changed while Effects is active is present in that view.
                    vm.Effects.TotalEffect = 42;
                    PumpMs(120);
                    Assert.Contains(Descendants<SliderField>(firstEffects), f => Math.Abs(f.Value - 42) < 0.001);

                    // Switch to Engineering: Effects view is unloaded/removed;
                    // Engineering is created from current VM state.
                    vm.Engineering.PGain = 17;
                    tabs[1].Command!.Execute(tabs[1].CommandParameter);
                    PumpMs(250);

                    Assert.False(firstEffects.IsLoaded);
                    Assert.Empty(Descendants<EffectsPage>(basePage));
                    Assert.Empty(Descendants<BackupPage>(basePage));
                    EngineeringPage engineering = Assert.Single(Descendants<EngineeringPage>(basePage));
                    Assert.True(engineering.IsLoaded);
                    Assert.Contains(Descendants<SliderField>(engineering), f => Math.Abs(f.Value - 17) < 0.001);
                    TabButton[] refreshedTabs = Descendants<TabButton>(basePage).ToArray();
                    Assert.False(refreshedTabs[0].IsSelected);
                    Assert.True(refreshedTabs[1].IsSelected);
                    Assert.False(refreshedTabs[2].IsSelected);

                    // While Engineering is active, Effects' VM changes do not
                    // require or create a hidden view; switching back loads current data.
                    vm.Effects.TotalEffect = 55;
                    PumpMs(120);
                    Assert.Empty(Descendants<EffectsPage>(basePage));
                    refreshedTabs[0].Command!.Execute(refreshedTabs[0].CommandParameter);
                    PumpMs(250);
                    EffectsPage reopened = Assert.Single(Descendants<EffectsPage>(basePage));
                    Assert.NotSame(firstEffects, reopened);
                    Assert.Contains(Descendants<SliderField>(reopened), f => Math.Abs(f.Value - 55) < 0.001);

                    // One content host per page: Effects/Engineering only under BaseSettingsPage,
                    // and Profiles hosts both Presets/Games tabs lazily (E6).
                    Assert.Single(Descendants<EffectsPage>(window));
                    Assert.Empty(Descendants<EngineeringPage>(window));
                    Assert.Empty(Descendants<BackupPage>(window));

                    vm.NavigateCommand.Execute("profiles");
                    PumpMs(180);
                    // Hidden page content is unloaded as well: no UI updates while
                    // Base Settings is not the selected top-level page.
                    Assert.Empty(Descendants<EffectsPage>(window));
                    Assert.Empty(Descendants<EngineeringPage>(window));
                    Assert.Empty(Descendants<BackupPage>(window));
                    ProfilesPage profiles = Assert.Single(Descendants<ProfilesPage>(window));
                    Assert.Equal(Visibility.Visible, profiles.Visibility);
                    TabButton[] profileTabs = Descendants<TabButton>(profiles).ToArray();
                    Assert.Equal(2, profileTabs.Length);
                    Assert.True(profileTabs[0].IsSelected);
                    Assert.False(profileTabs[1].IsSelected);
                    PresetsPage presets = Assert.Single(Descendants<PresetsPage>(window));
                    Assert.Equal(Visibility.Visible, presets.Visibility);
                    Assert.Empty(Descendants<GamesPage>(window)); // lazy: hidden tab not instantiated

                    profileTabs[1].Command!.Execute(profileTabs[1].CommandParameter);
                    PumpMs(180);
                    Assert.Empty(Descendants<PresetsPage>(window));
                    GamesPage gamesPage = Assert.Single(Descendants<GamesPage>(window));
                    Assert.True(gamesPage.IsLoaded);
                    Assert.NotNull(gamesPage.FindName("AutoProfilesToggle"));
                    Assert.DoesNotContain(Descendants<SettingsPage>(window), p => p.Visibility == Visibility.Visible);

                    vm.NavigateCommand.Execute("settings");
                    PumpMs(180);
                    SettingsPage settings = Assert.Single(Descendants<SettingsPage>(window));
                    Assert.Equal(Visibility.Visible, settings.Visibility);
                    Assert.Null(settings.FindName("AutoProfilesToggle"));
                    Assert.Null(settings.FindName("GamesStatusText"));
                    Assert.DoesNotContain(Descendants<ProfilesPage>(window), p => p.Visibility == Visibility.Visible);

                    // Reopening Base Settings loads the current tab and current data.
                    vm.NavigateCommand.Execute("base-settings");
                    PumpMs(180);
                    EffectsPage reopenedAfterPageSwitch = Assert.Single(Descendants<EffectsPage>(window));
                    Assert.Contains(Descendants<SliderField>(reopenedAfterPageSwitch),
                        f => Math.Abs(f.Value - 55) < 0.001);

                    // Long labels stay inside the sidebar at the minimum outer size.
                    var sidebar = (FrameworkElement)window.FindName("RootGrid");
                    Assert.True(sidebar.IsLoaded);
                    foreach (NavButton nav in Descendants<NavButton>(window))
                    {
                        Point right = nav.TranslatePoint(new Point(nav.ActualWidth, 0), window);
                        Assert.True(right.X <= vm.MenuWidth + 1,
                            $"{language} nav {nav.CommandParameter} exceeds sidebar: {right.X}");
                    }
                }
                finally
                {
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public void EngineeringTab_AllControlsFitWithoutScrolling_AtMinimumSize()
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { });
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 720 };
            window.Show();
            try
            {
                vm.NavigateCommand.Execute("base-settings");
                vm.SelectBaseTabCommand.Execute("engineering");
                PumpMs(250);
                window.UpdateLayout();

                BaseSettingsPage basePage = Assert.Single(Descendants<BaseSettingsPage>(window));
                ScrollViewer scroll = (ScrollViewer)basePage.FindName("TabScroll")!;
                EngineeringPage engineering = Assert.Single(Descendants<EngineeringPage>(basePage));
                Button dfuButton = Assert.Single(Descendants<Button>(engineering),
                    b => Equals(b.Command, vm.SwitchToDfuCommand));

                Assert.True(scroll.ScrollableHeight <= 1.0,
                    $"engineering must fit without scrolling at 1280x720; scrollable={scroll.ScrollableHeight}");
                Point bottom = dfuButton.TranslatePoint(new Point(0, dfuButton.ActualHeight), scroll);
                Assert.True(bottom.Y <= scroll.ActualHeight + 1,
                    $"DFU button bottom {bottom.Y} exceeds viewport {scroll.ActualHeight}");
                Assert.True(dfuButton.IsVisible);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void PendingEditorInput_IsCommitted_WhenSwitchingBaseTabs()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            Assert.True(session.Connect());
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session);
            vm.ShowSnapshot(session.Snapshot);
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 720 };
            window.Show();
            try
            {
                vm.NavigateCommand.Execute("base-settings");
                vm.SelectBaseTabCommand.Execute("effects");
                PumpMs(250);
                BaseSettingsPage basePage = Assert.Single(Descendants<BaseSettingsPage>(window));
                EffectsPage page = Assert.Single(Descendants<EffectsPage>(window));
                SliderField field = Assert.Single(Descendants<SliderField>(page),
                    f => f.LabelText == loc["Page_Main_TotalFfb"]);
                var box = (NumericValueBox)field.FindName("ValueTextBox")!;
                box.Focus();
                PumpMs(80);
                box.Text = "42";
                Assert.True(box.IsEditing);

                // Real tab activation (mouse or keyboard) moves focus to the tab
                // button first; LostFocus commits the pending numeric edit.
                TabButton engineeringTab = Assert.Single(Descendants<TabButton>(basePage),
                    t => Equals(t.CommandParameter, "engineering"));
                Assert.True(engineeringTab.Focus());
                PumpMs(80);
                Assert.Equal(42, vm.Effects.TotalEffect);
                engineeringTab.Command!.Execute(engineeringTab.CommandParameter);
                PumpMs(250);

                Assert.Equal(42, vm.Effects.TotalEffect);
                Assert.Empty(Descendants<EffectsPage>(window));
                vm.SelectBaseTabCommand.Execute("effects");
                PumpMs(250);
                SliderField reopened = Assert.Single(
                    Descendants<SliderField>(Assert.Single(Descendants<EffectsPage>(window))),
                    f => f.LabelText == loc["Page_Main_TotalFfb"]);
                Assert.Equal(42, ((NumericValueBox)reopened.FindName("ValueTextBox")!).Value);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static bool IsDescendantOf(DependencyObject child, DependencyObject ancestor)
    {
        for (DependencyObject? current = child; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }
}
