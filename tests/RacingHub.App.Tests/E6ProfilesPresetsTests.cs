using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;
using Path = System.IO.Path;

namespace RacingHub.App.Tests;

/// <summary>E6 Presets tab: local search with real WPF ListBox TwoWay binding,
/// active vs selected styling, 13-field comparison, no counters/ellipsis,
/// long names and the 256-preset virtualization measurement.</summary>
[Collection("WpfSta")]
public sealed class E6ProfilesPresetsTests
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

    private static DevicePreset Preset(string name, long total = 65, long power = 40, long motion = 540)
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.MotionRange, motion),
            new(FieldId.TotalEffectStrength, total),
            new(FieldId.IntegratedSpringStrength, 0),
            new(FieldId.StaticDampeningStrength, 2),
            new(FieldId.DynamicDampeningStrength, 12),
            new(FieldId.SoftStopRange, 10),
            new(FieldId.SoftStopStrength, 100),
            new(FieldId.SoftStopDampeningStrength, 0),
            new(FieldId.DirectXSpringStrength, 0),
            new(FieldId.DirectXConstantStrength, 100),
            new(FieldId.DirectXPeriodicStrength, 30),
            new(FieldId.DirectXConstantDirection, -1),
            new(FieldId.PowerLimit, power),
        ]);

    private static (MainViewModel Vm, FFBeastSession Session, FakeHidChannel Channel) CreateConnectedVm(
        IReadOnlyList<DevicePreset> presets,
        Guid? selectId = null,
        IReadOnlyList<GameEntry>? games = null)
    {
        var channel = new FakeHidChannel(registered: true);
        var session = new FFBeastSession(new FakeHidTransport(channel));
        Assert.True(session.Connect());
        var loc = new LocalizationService("en");
        var initial = new AppSettings { Language = "en", Games = games is null ? [] : [.. games] };
        MainViewModel vm = TestVms.Create(
            loc, "main", _ => { }, _ => { }, session,
            initialAppSettings: initial);
        long total = session.Snapshot!.GetValue(FieldId.TotalEffectStrength, 0) ?? 100;
        var active = DevicePreset.Create(
            Guid.NewGuid(),
            "Matching Base",
            [new PresetFieldValue(FieldId.TotalEffectStrength, total)]);
        var all = new List<DevicePreset> { active };
        all.AddRange(presets);
        vm.Presets.ReplacePresets(all, selectId ?? presets.FirstOrDefault()?.Id);
        vm.ShowSnapshot(session.Snapshot);
        return (vm, session, channel);
    }

    [Fact]
    public void PresetsSearch_RealListBoxTwoWay_DoesNotClearSelectionOrApply_AndClearsBackToFullList()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset alpha = Preset("Alpha GT3", total: 65, power: 40);
            DevicePreset beta = Preset("Beta Rally", total: 55, power: 45);
            var (vm, session, channel) = CreateConnectedVm([alpha, beta], alpha.Id);
            using (session)
            {
                var window = new Window
                {
                    Width = 1280,
                    Height = 720,
                    Content = new ProfilesPage { DataContext = vm },
                };
                try
                {
                    window.Show();
                    PumpMs(300);
                    int writesBefore = channel.SentWrites.Count;
                    ListBox list = Descendants<ListBox>(window).Single(l => l.Name == "PresetList");
                    PresetListItemViewModel matching = vm.Presets.Items.Single(i => i.Name == "Matching Base");
                    PresetListItemViewModel alphaItem = vm.Presets.Items.Single(i => i.Id == alpha.Id);
                    PresetListItemViewModel betaItem = vm.Presets.Items.Single(i => i.Id == beta.Id);

                    Assert.True(matching.IsActive);
                    Assert.False(alphaItem.IsActive);
                    Assert.Same(alphaItem, vm.Presets.SelectedItem);
                    Assert.Same(alphaItem, list.SelectedItem);
                    Assert.Equal(3, list.Items.Count);

                    // Filtering hides the selected card; the TwoWay ListBox binding
                    // must not push null into Presets.SelectedItem.
                    vm.Presets.SearchText = "beta";
                    PumpMs(150);
                    Assert.Single(vm.Presets.FilteredItems);
                    Assert.Same(betaItem, vm.Presets.FilteredItems[0]);
                    Assert.Single(list.Items.Cast<object>());
                    Assert.Same(alphaItem, vm.Presets.SelectedItem);
                    Assert.Equal(alpha.Name, vm.Presets.SelectedNameText);
                    Assert.True(matching.IsActive);
                    Assert.False(alphaItem.IsActive);
                    Assert.Empty(channel.SentWrites);

                    // Clearing the filter restores the full list with the same selection/active.
                    vm.Presets.SearchText = string.Empty;
                    PumpMs(150);
                    Assert.Equal(3, list.Items.Count);
                    Assert.Same(alphaItem, vm.Presets.SelectedItem);
                    Assert.Same(alphaItem, list.SelectedItem);
                    Assert.True(matching.IsActive);

                    // A real ListBox selection changes only the comparison target.
                    list.SelectedItem = betaItem;
                    PumpMs(150);
                    Assert.Same(betaItem, vm.Presets.SelectedItem);
                    Assert.Equal(beta.Name, vm.Presets.SelectedNameText);
                    Assert.True(matching.IsActive);
                    Assert.Equal(writesBefore, channel.SentWrites.Count);
                }
                finally
                {
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public void PresetsList_ActiveAndSelectedStylesDiffer_NoCountersOrEllipsis_All13RowsPresent()
    {
        StaTestHost.Run(() =>
        {
            string longName = "Endurance Prototype Championship Setup With A Long Preset Name 2026";
            DevicePreset alpha = Preset(longName, total: 65, power: 40);
            DevicePreset beta = Preset("Beta Rally", total: 55, power: 45);
            var (vm, session, _) = CreateConnectedVm([alpha, beta], alpha.Id);
            using (session)
            {
                var window = new Window
                {
                    Width = 1280,
                    Height = 720,
                    Content = new ProfilesPage { DataContext = vm },
                };
                try
                {
                    window.Show();
                    PumpMs(300);
                    ListBox list = Descendants<ListBox>(window).Single(l => l.Name == "PresetList");
                    PresetListItemViewModel active = vm.Presets.Items.Single(i => i.IsActive);
                    PresetListItemViewModel selected = vm.Presets.Items.Single(i => i.Id == alpha.Id);
                    list.ScrollIntoView(selected);
                    PumpMs(100);
                    list.UpdateLayout();

                    var activeContainer = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(active);
                    var selectedContainer = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(selected);
                    Assert.NotNull(activeContainer);
                    Assert.NotNull(selectedContainer);
                    activeContainer.ApplyTemplate();
                    selectedContainer.ApplyTemplate();

                    Border Chrome(ListBoxItem item) =>
                        Descendants<Border>(item).Single(b => b.Name == "Chrome");

                    Color activeColor = ((SolidColorBrush)Application.Current!.FindResource("ActiveSurfaceBrush")).Color;
                    Color selectedColor = ((SolidColorBrush)Application.Current!.FindResource("SurfaceRaisedBrush")).Color;
                    Assert.Equal(activeColor, ((SolidColorBrush)Chrome(activeContainer).Background).Color);
                    Assert.Equal(selectedColor, ((SolidColorBrush)Chrome(selectedContainer).Background).Color);
                    Assert.NotEqual(
                        ((SolidColorBrush)Chrome(activeContainer).Background).Color,
                        ((SolidColorBrush)Chrome(selectedContainer).Background).Color);

                    System.Windows.Shapes.Path Check(ListBoxItem item) =>
                        Descendants<System.Windows.Shapes.Path>(item)
                            .Single(p => ReferenceEquals(p.Data, Application.Current.FindResource("CheckGeometry")));
                    Assert.Equal(Visibility.Visible, Check(activeContainer).Visibility);
                    Assert.Equal(24, Check(activeContainer).Width, 1);
                    Assert.Equal(24, Check(activeContainer).Height, 1);
                    Assert.Equal(Visibility.Collapsed, Check(selectedContainer).Visibility);

                    Assert.Equal(13, vm.Presets.Rows.Count);
                    Assert.DoesNotContain(Descendants<TextBlock>(window).Where(t => t.IsVisible),
                        t => t.Text.Contains("Differing parameters", StringComparison.OrdinalIgnoreCase)
                             || t.Text.Contains("Число различий", StringComparison.OrdinalIgnoreCase));
                    Assert.DoesNotContain(Descendants<Button>(window),
                        b => Equals(b.Content, "…") || Equals(b.Content, "⋯"));

                    Assert.NotNull(Descendants<TextBox>(window).SingleOrDefault(t => t.Name == "PresetSearchBox"));
                    Assert.Contains(Descendants<Button>(window), b =>
                        AutomationProperties.GetName(b) == vm.Loc["Page_Presets_Import"]);
                    Assert.Contains(Descendants<Button>(window), b =>
                        AutomationProperties.GetName(b) == vm.Loc["Page_Presets_Export"]);

                    string[] menuTags = list.ContextMenu!.Items.OfType<MenuItem>()
                        .Select(i => i.Tag as string ?? string.Empty).ToArray();
                    Assert.Equal(["rename", "duplicate", "delete"], menuTags);

                    TextBlock nameBlock = Descendants<TextBlock>(selectedContainer)
                        .Single(t => t.Text == longName);
                    Assert.Equal(TextTrimming.CharacterEllipsis, nameBlock.TextTrimming);
                    Assert.Equal(longName, nameBlock.ToolTip);
                }
                finally
                {
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public void PresetsEmptyAndNoResultsStates_AreVisible_AndSearchRestoresList()
    {
        StaTestHost.Run(() =>
        {
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { });
            var window = new Window
            {
                Width = 1280,
                Height = 720,
                Content = new ProfilesPage { DataContext = vm },
            };
            try
            {
                window.Show();
                PumpMs(250);
                TextBlock searchPlaceholder = Descendants<TextBlock>(window)
                    .Single(t => t.Text == vm.Loc["Page_Presets_SearchPlaceholder"]);
                Assert.Equal(Visibility.Visible, searchPlaceholder.Visibility);
                TextBlock empty = Descendants<TextBlock>(window)
                    .Single(t => t.Text == vm.Loc["Page_Presets_Empty"]);
                Assert.Equal(Visibility.Visible, empty.Visibility);
                TextBlock noResults = Descendants<TextBlock>(window)
                    .Single(t => t.Text == vm.Loc["Page_Presets_NoSearchResults"]);
                Assert.Equal(Visibility.Collapsed, noResults.Visibility);

                vm.Presets.ReplacePresets(
                [
                    Preset("Alpha Long Name For Search"),
                    Preset("Beta"),
                ], null);
                PumpMs(150);
                Assert.Equal(Visibility.Collapsed, empty.Visibility);

                vm.Presets.SearchText = "zzz-no-match";
                PumpMs(150);
                Assert.Equal(Visibility.Collapsed, searchPlaceholder.Visibility);
                Assert.Equal(Visibility.Visible, noResults.Visibility);
                Assert.Empty(vm.Presets.FilteredItems);

                vm.Presets.SearchText = "alpha";
                PumpMs(150);
                Assert.Equal(Visibility.Collapsed, searchPlaceholder.Visibility);
                Assert.Equal(Visibility.Collapsed, noResults.Visibility);
                Assert.Single(vm.Presets.FilteredItems);
                Assert.Equal("Alpha Long Name For Search", vm.Presets.FilteredItems[0].Name);

                vm.Presets.SearchText = string.Empty;
                PumpMs(150);
                Assert.Equal(Visibility.Visible, searchPlaceholder.Visibility);
                Assert.Equal(2, vm.Presets.FilteredItems.Count);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MainQuickCards_UpdateAfterProfilesChanges_AndDisabledRowsStayVisible()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = Preset("P1", total: 65, power: 40);
            DevicePreset p2 = Preset("P2", total: 55, power: 45);
            var game = new GameEntry { Id = Guid.NewGuid(), Name = "G1", ExecutablePath = @"C:\Games\missing-g1.exe" };
            var (vm, session, _) = CreateConnectedVm([p1, p2], p1.Id, [game]);
            using (session)
            {
                var window = new Window
                {
                    Width = 1280,
                    Height = 720,
                    Content = new MainPage { DataContext = vm },
                };
                try
                {
                    window.Show();
                    PumpMs(300);
                    PresetListItemViewModel RowItem(Guid id) => vm.Presets.Items.Single(i => i.Id == id);
                    NavButton RowButton(Guid id) => Descendants<NavButton>(window)
                        .Single(b => ReferenceEquals(b.CommandParameter, RowItem(id)));

                    Assert.Equal(3, Descendants<NavButton>(window).Count());
                    NavButton p1Row = RowButton(p1.Id);
                    var rowGrid = Descendants<Grid>(p1Row)
                        .First(g => g.ColumnDefinitions.Count == 2);
                    Assert.Equal(34, rowGrid.ColumnDefinitions[1].Width.Value, 1);
                    Assert.DoesNotContain(Descendants<System.Windows.Shapes.Path>(p1Row).Where(p => p.IsVisible),
                        p => ReferenceEquals(p.Data, Application.Current!.FindResource("CheckGeometry")));

                    // Active matching row: white check 24 DIP, right-aligned inside the reserved gutter,
                    // secondary text switches to white with 0.85 opacity.
                    PresetListItemViewModel active = vm.Presets.Items.Single(i => i.IsActive);
                    NavButton activeRow = Descendants<NavButton>(window)
                        .Single(b => ReferenceEquals(b.CommandParameter, active));
                    System.Windows.Shapes.Path activeCheck = Descendants<System.Windows.Shapes.Path>(activeRow)
                        .Single(p => ReferenceEquals(p.Data, Application.Current!.FindResource("CheckGeometry")));
                    Assert.Equal(Visibility.Visible, activeCheck.Visibility);
                    Assert.Equal(24, activeCheck.Width, 1);
                    Rect activeRowBounds = activeRow.TransformToAncestor(window)
                        .TransformBounds(new Rect(0, 0, activeRow.ActualWidth, activeRow.ActualHeight));
                    Rect checkBounds = activeCheck.TransformToAncestor(window)
                        .TransformBounds(new Rect(0, 0, activeCheck.ActualWidth, activeCheck.ActualHeight));
                    Assert.InRange(activeRowBounds.Right - checkBounds.Right, 0, 18);
                    TextBlock activeSecondary = Descendants<TextBlock>(activeRow)
                        .First(t => t.Text == active.SummaryText);
                    var secondaryStyle = Assert.IsType<Style>(activeSecondary.Style);
                    Assert.NotNull(secondaryStyle);
                    // Resolve the active visual text via its effective foreground/opacity after the
                    // DataTrigger has been applied (secondary text style has opacity .85 on active).
                    Assert.Equal(0.85, activeSecondary.Opacity, 2);

                    // Rename from Profiles refreshes the Main card text/name.
                    vm.PresetNameDialogOverride = (_, _, _, _) => "P1 Renamed";
                    vm.RenamePresetCommand.Execute(RowItem(p1.Id));
                    PumpMs(200);
                    Assert.Equal(p1.Id, vm.Presets.Items.Single(p => p.Id == p1.Id).Id);
                    Assert.Equal("P1 Renamed", RowItem(p1.Id).Name);
                    Assert.Contains(Descendants<TextBlock>(window), t => t.Text == "P1 Renamed");

                    // Binding a game from Games refreshes the bound-games line on the Main card.
                    vm.ConsentDialogProvider = _ =>
                        new ConsentDialogResult(Cancelled: false, GrantConsent: true, Error: null);
                    GameListItemViewModel gameRow = vm.Games.Items.Single(i => i.Id == game.Id);
                    vm.Games.SelectGamePresetCommand.Execute(
                        new GamePresetBindingRequest(gameRow, p1.Id, "P1 Renamed", 40));
                    PumpMs(200);
                    Assert.Equal(p1.Id, vm.Games.Items.Single(i => i.Id == game.Id).PresetId);
                    Assert.Contains("G1", RowItem(p1.Id).BoundGamesText);
                    NavButton renamedRow = RowButton(p1.Id);
                    Assert.Contains(Descendants<TextBlock>(renamedRow), t => t.IsVisible && t.Text == "G1");

                    // Deleting from Profiles removes the Main card and changes the active match.
                    vm.ConfirmationDialogOverride = (_, _, _, _) => true;
                    vm.Presets.SelectedItem = RowItem(p1.Id);
                    vm.DeletePresetCommand.Execute(RowItem(p1.Id));
                    PumpMs(250);
                    Assert.DoesNotContain(vm.Presets.Items, i => i.Id == p1.Id);
                    Assert.DoesNotContain(Descendants<NavButton>(window),
                        b => b.CommandParameter is PresetListItemViewModel item && item.Id == p1.Id);
                    Assert.Equal(vm.Presets.Items.Count, Descendants<NavButton>(window).Count());
                }
                finally
                {
                    window.Close();
                }
            }

            // Disconnected/unavailable quick rows stay visible with text but disabled.
            var offlineVm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { });
            offlineVm.Presets.ReplacePresets([Preset("Offline A"), Preset("Offline B")], null);
            var offlineWindow = new Window
            {
                Width = 1280,
                Height = 720,
                Content = new MainPage { DataContext = offlineVm },
            };
            try
            {
                offlineWindow.Show();
                PumpMs(250);
                NavButton[] rows = Descendants<NavButton>(offlineWindow).ToArray();
                Assert.Equal(2, rows.Length);
                Assert.False(offlineVm.QuickPresetEnabled);
                Assert.All(rows, row =>
                {
                    Assert.False(row.IsEnabled);
                    Assert.Contains(Descendants<TextBlock>(row), t => t.IsVisible && t.Text.Length > 0);
                });
                Assert.False(offlineVm.SelectQuickPresetCommand.CanExecute(offlineVm.Presets.Items[0]));
            }
            finally
            {
                offlineWindow.Close();
            }
        });
    }

    [Fact]
    public void PresetsSearch_Cyrillic_CaseInsensitive_FiltersAndClearsWithoutChangingSelection()
    {
        DevicePreset nurburg = Preset("Нюрбургринг 24 часа — выносливость");
        DevicePreset rally = Preset("Ралли — гравийная настройка");
        var vm = TestVms.Create(new LocalizationService("ru"), "profiles", _ => { }, _ => { });
        vm.Presets.ReplacePresets([nurburg, rally], nurburg.Id);

        vm.Presets.SearchText = "нюрбург";
        Assert.Single(vm.Presets.FilteredItems);
        Assert.Equal(nurburg.Id, vm.Presets.FilteredItems[0].Id);
        Assert.Equal(nurburg.Id, vm.Presets.SelectedItem?.Id);

        vm.Presets.SearchText = "РАЛЛИ";
        Assert.Single(vm.Presets.FilteredItems);
        Assert.Equal(rally.Id, vm.Presets.FilteredItems[0].Id);
        Assert.Equal(nurburg.Id, vm.Presets.SelectedItem?.Id);

        vm.Presets.SearchText = "нет-совпадений";
        Assert.Empty(vm.Presets.FilteredItems);
        Assert.Equal(nurburg.Id, vm.Presets.SelectedItem?.Id);

        vm.Presets.SearchText = string.Empty;
        Assert.Equal(2, vm.Presets.FilteredItems.Count);
    }

    [Fact]
    public void ProfilesTab_PersistsWithinSession_AndResetsToPresetsOnNewVm()
    {
        var vm = TestVms.Create(new LocalizationService("en"), "profiles", _ => { }, _ => { });
        Assert.Equal("presets", vm.ProfilesTab);

        vm.SelectProfilesTabCommand.Execute("games");
        Assert.Equal("games", vm.ProfilesTab);
        vm.NavigateCommand.Execute("main");
        vm.NavigateCommand.Execute("profiles");
        Assert.Equal("profiles", vm.SelectedPageKey);
        Assert.Equal("games", vm.ProfilesTab);

        var fresh = TestVms.Create(new LocalizationService("en"), "profiles", _ => { }, _ => { });
        Assert.Equal("presets", fresh.ProfilesTab);
    }

    [Fact]
    public void Presets256_VirtualizationAndMainMeasurement_RecordedForE6Report()
    {
        StaTestHost.Run(() =>
        {
            var vm = TestVms.Create(new LocalizationService("en"), "main", _ => { }, _ => { });
            DevicePreset[] presets = Enumerable.Range(0, 256)
                .Select(i => Preset($"Preset {i:000} — endurance setup with a reasonably long name"))
                .ToArray();
            vm.Presets.ReplacePresets(presets, null);

            var profilesWindow = new Window
            {
                Width = 1280,
                Height = 720,
                Content = new ProfilesPage { DataContext = vm },
            };
            long profilesMs;
            int profilesRealized;
            try
            {
                var sw = Stopwatch.StartNew();
                profilesWindow.Show();
                profilesWindow.UpdateLayout();
                PumpMs(150);
                profilesWindow.UpdateLayout();
                sw.Stop();
                profilesMs = sw.ElapsedMilliseconds;
                ListBox list = Descendants<ListBox>(profilesWindow).Single(l => l.Name == "PresetList");
                profilesRealized = Descendants<ListBoxItem>(list).Count();
                Assert.Equal(256, list.Items.Count);
                Assert.True(profilesRealized < 100,
                    $"presets list should be virtualized; realized={profilesRealized}");
                Assert.Equal(256, vm.Presets.Items.Count);
            }
            finally
            {
                profilesWindow.Close();
            }

            var mainWindow = new Window
            {
                Width = 1280,
                Height = 720,
                Content = new MainPage { DataContext = vm },
            };
            long mainMs;
            int mainRealized;
            try
            {
                vm.WindowWidth = 1280;
                vm.WindowHeight = 720;
                var sw = Stopwatch.StartNew();
                mainWindow.Show();
                mainWindow.UpdateLayout();
                PumpMs(150);
                mainWindow.UpdateLayout();
                sw.Stop();
                mainMs = sw.ElapsedMilliseconds;
                MainPage mainPage = Descendants<MainPage>(mainWindow).Single();
                var quickItems = (ItemsControl)mainPage.FindName("QuickPresetItems")!;
                mainRealized = Descendants<NavButton>(quickItems).Count();
                Assert.Equal(256, vm.Presets.Items.Count);
                Assert.True(mainRealized < 100,
                    $"main quick list should be virtualized; realized={mainRealized}");
            }
            finally
            {
                mainWindow.Close();
            }

            string dir = TestIsolation.CreateTempDirectory("RacingHubVerification-E6-perf");
            File.WriteAllLines(Path.Combine(dir, "perf-256.txt"),
            [
                $"presets_tab_profiles_ms={profilesMs}",
                $"presets_tab_realized_containers={profilesRealized}",
                $"main_quick_list_ms={mainMs}",
                $"main_quick_list_realized_rows={mainRealized}",
            ]);
        });
    }
}
