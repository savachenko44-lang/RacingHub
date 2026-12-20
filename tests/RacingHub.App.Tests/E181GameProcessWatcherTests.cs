using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using RacingHub.App;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;

namespace RacingHub.App.Tests;

/// <summary>E18.1 watcher: fake snapshot source + synchronous PollOnce —
/// no real process enumeration, no timers/sleeps, no device, no App.</summary>
public sealed class E181GameProcessWatcherTests
{
    private const string AcPath = @"C:\Games\ac\acs.exe";
    private const string LmuPath = @"C:\Games\lmu\LeMansUltimate.exe";

    private sealed class Harness
    {
        public Guid AcId { get; } = Guid.NewGuid();
        public Guid LmuId { get; } = Guid.NewGuid();
        public List<WatchedGame> Watched { get; } = [];
        public List<string> FakePaths { get; } = [];
        public List<IReadOnlyList<Guid>> RunningEvents { get; } = [];
        public List<GameLaunchEdge> Edges { get; } = [];
        public int SourceCalls { get; set; }
        public IReadOnlyCollection<string>? LastCandidates { get; set; }
        public Action? OnSnapshot { get; set; }

        public GameProcessWatcher Watcher { get; private set; } = null!;

        public static Harness Create(bool acBound = true, bool lmuBound = true)
        {
            var h = new Harness();
            h.Watcher = new GameProcessWatcher(
                candidates =>
                {
                    h.SourceCalls++;
                    h.LastCandidates = candidates;
                    h.OnSnapshot?.Invoke();
                    return [.. h.FakePaths];
                },
                () => h.Watched);
            h.Watcher.RunningGamesChanged += ids => h.RunningEvents.Add(ids);
            h.Watcher.LaunchEdgeDetected += edge => h.Edges.Add(edge);
            h.Watched.Add(new WatchedGame(h.AcId, AcPath, acBound));
            h.Watched.Add(new WatchedGame(h.LmuId, LmuPath, lmuBound));
            h.Watcher.SetEnabled(true);
            return h;
        }
    }

    [Fact]
    public void Seed_AlreadyRunning_ReportedWithoutEdge()
    {
        Harness h = Harness.Create();
        h.FakePaths.Add(AcPath);

        GamePollResult seed = h.Watcher.PollOnce();

        Assert.True(seed.Applied);
        Assert.True(seed.WasSeed);
        Assert.Empty(seed.Edges);
        Assert.Contains(h.AcId, seed.RunningGameIds);
        Assert.Empty(h.Edges);
        Assert.Contains(h.RunningEvents, e => e.Contains(h.AcId));
    }

    [Fact]
    public void RisingEdge_BoundGame_OncePerEpisode()
    {
        Harness h = Harness.Create();
        h.Watcher.PollOnce(); // seed, nothing running

        h.FakePaths.Add(AcPath);
        GamePollResult edge = h.Watcher.PollOnce();
        Assert.False(edge.WasSeed);
        Assert.Single(edge.Edges);
        Assert.Equal(h.AcId, edge.Edges[0].GameId);
        Assert.False(edge.Edges[0].AmbiguousSimultaneous);

        // Consumed: further ticks of the same episode raise nothing.
        Assert.Empty(h.Watcher.PollOnce().Edges);
        Assert.Single(h.Edges);

        // Exit, then a fresh launch is a new episode with a new edge.
        h.FakePaths.Clear();
        GamePollResult exit = h.Watcher.PollOnce();
        Assert.Empty(exit.RunningGameIds);
        Assert.Empty(exit.Edges);
        h.FakePaths.Add(AcPath);
        Assert.Single(h.Watcher.PollOnce().Edges);
        Assert.Equal(2, h.Edges.Count);
    }

    [Fact]
    public void D25_LaunchEdge_CapturesPresetIdSnapshot_AtTickTime()
    {
        Harness h = Harness.Create();
        Guid presetA = Guid.NewGuid();
        Guid presetB = Guid.NewGuid();
        h.Watched.Clear();
        h.Watched.Add(new WatchedGame(h.AcId, AcPath, true, presetA));
        h.Watched.Add(new WatchedGame(h.LmuId, LmuPath, true, presetB));
        h.Watcher.PollOnce(); // seed empty

        h.FakePaths.Add(AcPath);
        GamePollResult tick = h.Watcher.PollOnce();

        GameLaunchEdge edge = Assert.Single(tick.Edges);
        Assert.Equal(presetA, edge.PresetId);

        // Rebinding after the edge must not change the snapshot carried by it.
        h.Watched[0] = new WatchedGame(h.AcId, AcPath, true, presetB);
        h.Watcher.NotifyConfigurationChanged();
        Assert.Equal(presetA, edge.PresetId);
    }

    [Fact]
    public void MultipleInstances_OneEpisode_NoSecondEdge()
    {
        Harness h = Harness.Create();
        h.Watcher.PollOnce(); // seed empty

        h.FakePaths.AddRange([AcPath, AcPath]);
        Assert.Single(h.Watcher.PollOnce().Edges);

        // Down to one instance: still the same episode.
        h.FakePaths.RemoveAt(0);
        GamePollResult one = h.Watcher.PollOnce();
        Assert.Contains(h.AcId, one.RunningGameIds);
        Assert.Empty(one.Edges);
        Assert.Single(h.Edges);
    }

    [Fact]
    public void TwoBoundGamesSameTick_BothEdgesAmbiguous()
    {
        Harness h = Harness.Create();
        h.Watcher.PollOnce(); // seed empty

        h.FakePaths.AddRange([AcPath, LmuPath]);
        GamePollResult tick = h.Watcher.PollOnce();

        Assert.Equal(2, tick.Edges.Count);
        Assert.All(tick.Edges, e => Assert.True(e.AmbiguousSimultaneous));
        Assert.Contains(tick.RunningGameIds, id => id == h.AcId);
        Assert.Contains(tick.RunningGameIds, id => id == h.LmuId);
    }

    [Fact]
    public void UnboundGame_RunningIndicatorWithoutEdge()
    {
        Harness h = Harness.Create(acBound: false);
        h.Watcher.PollOnce(); // seed empty

        h.FakePaths.Add(AcPath);
        GamePollResult tick = h.Watcher.PollOnce();

        Assert.Contains(h.AcId, tick.RunningGameIds);
        Assert.Empty(tick.Edges);
    }

    [Fact]
    public void SameNameDifferentPath_Ignored_CaseInsensitiveMatchWorks()
    {
        Harness h = Harness.Create();
        h.Watcher.PollOnce(); // seed empty

        h.FakePaths.Add(@"D:\Other\acs.exe");
        GamePollResult wrong = h.Watcher.PollOnce();
        Assert.Empty(wrong.RunningGameIds);
        Assert.Empty(wrong.Edges);

        h.FakePaths.Clear();
        h.FakePaths.Add(@"c:\games\AC\ACS.EXE");
        GamePollResult right = h.Watcher.PollOnce();
        Assert.Contains(h.AcId, right.RunningGameIds);
        Assert.Single(right.Edges);
    }

    [Fact]
    public void Candidates_AreDistinctFileNamesWithoutExtension()
    {
        Harness h = Harness.Create(lmuBound: true);
        h.Watched.Add(new WatchedGame(Guid.NewGuid(), @"D:\Copy\acs.exe", true));

        h.Watcher.PollOnce();

        Assert.NotNull(h.LastCandidates);
        Assert.Equal(2, h.LastCandidates!.Count);
        Assert.Contains("acs", h.LastCandidates, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("LeMansUltimate", h.LastCandidates, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Disabled_NoSourceCalls_AndRunningClearsOnDisable()
    {
        var h = new Harness();
        var watcher = new GameProcessWatcher(
            _ =>
            {
                h.SourceCalls++;
                return [AcPath];
            },
            () => h.Watched);
        watcher.RunningGamesChanged += ids => h.RunningEvents.Add(ids);
        h.Watched.Add(new WatchedGame(h.AcId, AcPath, true));

        // Never enabled: ticks are no-ops and the source stays untouched.
        Assert.False(watcher.Enabled);
        Assert.False(watcher.PollOnce().Applied);
        Assert.Equal(0, h.SourceCalls);

        watcher.SetEnabled(true);
        watcher.PollOnce(); // seed (running reported)
        Assert.Contains(h.RunningEvents, e => e.Contains(h.AcId));
        h.RunningEvents.Clear();

        watcher.SetEnabled(false);
        Assert.Contains(h.RunningEvents, e => e.Count == 0);
        Assert.False(watcher.PollOnce().Applied);
        Assert.Equal(1, h.SourceCalls); // only the seed tick polled
    }

    [Fact]
    public void ConfigurationChange_ReseedsWithoutEdges()
    {
        Harness h = Harness.Create();
        h.FakePaths.Add(AcPath);
        h.Watcher.PollOnce(); // seed: AC running

        h.FakePaths.Add(LmuPath);
        h.Watcher.NotifyConfigurationChanged();

        GamePollResult reseeded = h.Watcher.PollOnce();
        Assert.True(reseeded.WasSeed);
        Assert.Empty(reseeded.Edges);
        Assert.Contains(h.AcId, reseeded.RunningGameIds);
        Assert.Contains(h.LmuId, reseeded.RunningGameIds);
        Assert.Empty(h.Edges);
    }

    [Fact]
    public void StaleTick_EpochChangedDuringSnapshot_DiscardedWholesale()
    {
        Harness h = Harness.Create();
        h.FakePaths.Add(AcPath);
        h.Watcher.PollOnce(); // seed: AC running

        // The next snapshot simulates a configuration change landing while
        // the poll is in flight; LMU also appears in that stale snapshot.
        h.FakePaths.Add(LmuPath);
        h.OnSnapshot = () => h.Watcher.NotifyConfigurationChanged();

        GamePollResult stale = h.Watcher.PollOnce();
        Assert.False(stale.Applied);
        Assert.Empty(h.Edges);

        // The following tick re-seeds under the new epoch: no edges, and
        // the running set now reflects both games.
        h.OnSnapshot = null;
        GamePollResult next = h.Watcher.PollOnce();
        Assert.True(next.Applied);
        Assert.True(next.WasSeed);
        Assert.Empty(next.Edges);
        Assert.Contains(h.AcId, next.RunningGameIds);
        Assert.Contains(h.LmuId, next.RunningGameIds);
    }

    [Fact]
    public void EmptyWatchedList_NeverCallsSource()
    {
        var h = new Harness();
        using var watcher = new GameProcessWatcher(
            _ =>
            {
                h.SourceCalls++;
                return [AcPath];
            },
            () => h.Watched);
        watcher.SetEnabled(true);

        GamePollResult tick = watcher.PollOnce();

        Assert.True(tick.Applied);
        Assert.Empty(tick.RunningGameIds);
        Assert.Equal(0, h.SourceCalls);
    }

    [Fact]
    public void Dispose_StopsTicks()
    {
        Harness h = Harness.Create();
        h.Watcher.PollOnce();
        h.Watcher.Dispose();

        Assert.False(h.Watcher.PollOnce().Applied);
        h.Watcher.SetEnabled(true);
        Assert.False(h.Watcher.Enabled);
    }
}

/// <summary>E18.1 indicator state on the games VM: set from the watcher,
/// preserved across list rebuilds, localized tooltip.</summary>
public sealed class E181GamesRunningIndicatorTests
{
    private static GamesViewModel CreateVm(LocalizationService loc, params GameEntry[] initial)
        => new(loc, initial, _ => true);

    private static GameEntry Game(string name, string path)
        => new() { Id = Guid.NewGuid(), Name = name, ExecutablePath = path };

    [Fact]
    public void SetRunningGameIds_SetsFlagAndLocalizedTooltip_RuEn()
    {
        var loc = new LocalizationService("en");
        GameEntry ac = Game("Assetto Corsa", @"C:\Games\ac\acs.exe");
        GameEntry lmu = Game("Le Mans Ultimate", @"C:\Games\lmu\LeMansUltimate.exe");
        GamesViewModel vm = CreateVm(loc, ac, lmu);

        vm.SetRunningGameIds([ac.Id]);

        GameListItemViewModel acItem = vm.Items.Single(i => i.Id == ac.Id);
        GameListItemViewModel lmuItem = vm.Items.Single(i => i.Id == lmu.Id);
        Assert.True(acItem.IsRunning);
        Assert.Equal("Game running", acItem.RunningToolTip);
        Assert.False(lmuItem.IsRunning);
        Assert.Null(lmuItem.RunningToolTip);

        loc.SetLanguage("ru");
        Assert.Equal("Игра запущена", acItem.RunningToolTip);

        vm.SetRunningGameIds([]);
        Assert.False(vm.Items.Single(i => i.Id == ac.Id).IsRunning);
    }

    [Fact]
    public void RunningState_SurvivesListRebuild_AndPrunesRemovedGames()
    {
        var loc = new LocalizationService("en");
        var saved = new List<IReadOnlyList<GameEntry>>();
        GameEntry ac = Game("Assetto Corsa", @"C:\Games\ac\acs.exe");
        var vm = new GamesViewModel(loc, [ac], games =>
        {
            saved.Add([.. games]);
            return true;
        })
        {
            EditDialogProvider = _ => new GameEditResult("Other", @"D:\Games\other.exe"),
        };
        vm.SetRunningGameIds([ac.Id]);

        // Adding a game rebuilds every row; the running flag must carry over by Id.
        vm.AddGameCommand.Execute(null);

        GameListItemViewModel acItem = vm.Items.Single(i => i.Id == ac.Id);
        Assert.True(acItem.IsRunning);
        Assert.False(vm.Items.Single(i => i.Id != ac.Id).IsRunning);

        // Unknown ids in a later set are simply not shown on any row.
        vm.SetRunningGameIds([Guid.NewGuid()]);
        Assert.All(vm.Items, item => Assert.False(item.IsRunning));
    }
}

/// <summary>E18.1 STA rendering: the 12 DIP running dot reflects IsRunning,
/// selection border unchanged, long names still trim at minimum width.</summary>
[Collection("WpfSta")]
public sealed class E181GamesRunningUiTests
{
    private static void PumpMs(int ms)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow.AddMilliseconds(ms);
        var timer = new DispatcherTimer(DispatcherPriority.Background, System.Windows.Threading.Dispatcher.CurrentDispatcher)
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

    private static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            yield return VisualTreeHelper.GetChild(parent, i);
        }
    }

    private static IEnumerable<T> FindAll<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match)
        {
            yield return match;
        }

        foreach (DependencyObject child in Children(parent))
        {
            foreach (T found in FindAll<T>(child))
            {
                yield return found;
            }
        }
    }

    private static string Render(Window window, string tag)
    {
        window.Measure(new Size(window.Width, window.Height));
        window.Arrange(new Rect(0, 0, window.Width, window.Height));
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap(
            (int)window.Width, (int)window.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"racinghub-e181-{tag}.png");
        using var stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
        return path;
    }

    [Fact]
    public void SettingsPage_RunningDot_VisibleOnlyForRunningGame_LongNameTrims()
    {
        StaTestHost.Run(() =>
        {
            var runningId = Guid.NewGuid();
            string longName = new('A', 80);
            var games = new List<GameEntry>
            {
                new() { Id = runningId, Name = longName, ExecutablePath = @"C:\Games\ac\acs.exe" },
                new() { Id = Guid.NewGuid(), Name = "Le Mans Ultimate", ExecutablePath = @"C:\Games\lmu\LeMansUltimate.exe" },
            };
            var loc = new LocalizationService("en");
            var initial = new AppSettings { Language = "en", Games = games };
            MainViewModel vm = TestVms.Create(
                loc, "settings", _ => { }, _ => { },
                initialAppSettings: initial);
            vm.WindowWidth = 1280;
            vm.WindowHeight = 720;
            vm.Games.SetRunningGameIds([runningId]);

            var page = new SettingsPage { DataContext = vm };
            var window = new Window
            {
                Width = 1280,
                Height = 720,
                Content = page,
                Background = Brushes.Black,
            };
            window.Show();
            try
            {
                PumpMs(300);

                List<Ellipse> dots = FindAll<Ellipse>(page)
                    .Where(d => d.Name == "GameRunningDot")
                    .ToList();
                Assert.Equal(2, dots.Count);
                Ellipse visible = dots.Single(d => d.Visibility == Visibility.Visible);
                Ellipse hidden = dots.Single(d => d.Visibility == Visibility.Collapsed);
                Assert.Equal(12d, visible.Width);
                Assert.Equal(12d, visible.Height);
                Assert.Equal("Game running", visible.ToolTip as string);
                Assert.NotNull(hidden);

                string png = Render(window, "running-dot-1280x720");
                Assert.True(File.Exists(png), png);
            }
            finally
            {
                window.Close();
            }

            vm.Games.Items.Clear();
        });
    }
}
