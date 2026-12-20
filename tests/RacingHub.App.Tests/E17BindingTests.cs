using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;

namespace RacingHub.App.Tests;

/// <summary>E17.3 pure rules: submenu labels and submenu placement.</summary>
public sealed class E17BindingRulesTests
{
    private static GameEntry Game(string name, string path, Guid? presetId = null)
        => new() { Id = Guid.NewGuid(), Name = name, ExecutablePath = path, PresetId = presetId };

    [Fact]
    public void MenuLabel_UniqueName_ShownAsIs()
    {
        GameEntry game = Game("Assetto Corsa", @"C:\Games\ac\acs.exe");
        Assert.Equal("Assetto Corsa", GameBindingRules.GetMenuLabel(game, [game]));
    }

    [Fact]
    public void MenuLabel_DuplicateNames_AddsParentFolder()
    {
        GameEntry first = Game("Assetto Corsa", @"C:\Games\ac\acs.exe");
        GameEntry second = Game("Assetto Corsa", @"D:\Games\ac2\acs.exe");
        List<GameEntry> all = [first, second];

        Assert.Equal("Assetto Corsa (ac)", GameBindingRules.GetMenuLabel(first, all));
        Assert.Equal("Assetto Corsa (ac2)", GameBindingRules.GetMenuLabel(second, all));
    }

    [Fact]
    public void MenuLabel_DuplicateNamesAndFolders_UsesFullPath()
    {
        GameEntry first = Game("Assetto Corsa", @"C:\Games\ac\acs.exe");
        GameEntry second = Game("Assetto Corsa", @"D:\Games\ac\acs.exe");
        List<GameEntry> all = [first, second];

        string firstLabel = GameBindingRules.GetMenuLabel(first, all);
        string secondLabel = GameBindingRules.GetMenuLabel(second, all);
        Assert.Equal(@"Assetto Corsa (C:\Games\ac\acs.exe)", firstLabel);
        Assert.Equal(@"Assetto Corsa (D:\Games\ac\acs.exe)", secondLabel);
        Assert.NotEqual(firstLabel, secondLabel);
    }

    [Fact]
    public void WithPresetId_ReturnsCopy_PreservesIdentity()
    {
        GameEntry original = Game("AC", @"C:\Games\ac.exe");
        Guid presetId = Guid.NewGuid();
        GameEntry bound = GameBindingRules.WithPresetId(original, presetId);

        Assert.NotSame(original, bound);
        Assert.Equal(original.Id, bound.Id);
        Assert.Equal(original.Name, bound.Name);
        Assert.Equal(original.ExecutablePath, bound.ExecutablePath);
        Assert.Null(original.PresetId);
        Assert.Equal(presetId, bound.PresetId);
    }

    [Fact]
    public void SubmenuPlacement_FlipsLeftNearRightEdge()
    {
        var (placement, offset) = ContextMenuSupport.ComputeSubmenuPlacement(
            new Rect(900, 100, 100, 30),
            new Size(200, 150),
            new Rect(0, 0, 1000, 700));

        Assert.Equal(PlacementMode.Left, placement);
        Assert.Equal(0, offset);
    }

    [Fact]
    public void SubmenuPlacement_ShiftsUpNearBottomEdge()
    {
        var (placement, offset) = ContextMenuSupport.ComputeSubmenuPlacement(
            new Rect(100, 600, 100, 30),
            new Size(200, 150),
            new Rect(0, 0, 1000, 700));

        Assert.Equal(PlacementMode.Right, placement);
        Assert.Equal(-50, offset);
    }

    [Fact]
    public void SubmenuPlacement_PlentyOfRoom_StaysRightAlignedToTop()
    {
        var (placement, offset) = ContextMenuSupport.ComputeSubmenuPlacement(
            new Rect(100, 100, 100, 30),
            new Size(200, 150),
            new Rect(0, 0, 1000, 700));

        Assert.Equal(PlacementMode.Right, placement);
        Assert.Equal(0, offset);
    }
}

/// <summary>E17.3 single binding mechanism in GamesViewModel (no device).</summary>
public sealed class E17GamesBindingViewModelTests
{
    private sealed class Harness
    {
        public LocalizationService Loc { get; private set; } = null!;
        public GamesViewModel Vm { get; private set; } = null!;
        public List<IReadOnlyList<GameEntry>> Saved { get; } = [];
        public bool SaveOk { get; set; } = true;
        public bool ConfirmResult { get; set; } = true;
        public (string Title, string Message, string Confirm, string Cancel, bool Danger)? LastConfirm { get; set; }
        public Dictionary<Guid, string> PresetNames { get; } = [];
        public List<string> JournalKeys { get; } = [];
        public List<(string Key, string Kind)> ExternalErrors { get; } = [];

        public static Harness Create(string language, params GameEntry[] initial)
        {
            var h = new Harness();
            h.Loc = new LocalizationService(language);
            h.Vm = new GamesViewModel(h.Loc, initial, games =>
            {
                h.Saved.Add([.. games]);
                return h.SaveOk;
            })
            {
                ConfirmProvider = (title, message, confirm, cancel, danger) =>
                {
                    h.LastConfirm = (title, message, confirm, cancel, danger);
                    return h.ConfirmResult;
                },
                PresetNameResolver = id => h.PresetNames.TryGetValue(id, out string? name) ? name : null,
                JournalProvider = (key, _) => h.JournalKeys.Add(key),
            };
            h.Vm.RefreshBindingTexts();
            return h;
        }
    }

    private static GameEntry Game(string name, string path, Guid? presetId = null)
        => new() { Id = Guid.NewGuid(), Name = name, ExecutablePath = path, PresetId = presetId };

    [Fact]
    public void Bind_WhenBoundToOther_ReplaceConfirmation_CancelLeavesStateNoSave()
    {
        Guid oldPreset = Guid.NewGuid();
        Guid newPreset = Guid.NewGuid();
        GameEntry game = Game("Assetto Corsa", @"C:\Games\ac.exe", oldPreset);
        Harness h = Harness.Create("en", game);
        h.PresetNames[oldPreset] = "Old Preset";
        h.ConfirmResult = false;

        GameBindingOutcome outcome = h.Vm.BindGameToPreset(h.Vm.Items[0], newPreset, "New Preset");

        Assert.Equal(GameBindingOutcome.Cancelled, outcome);
        Assert.Equal(oldPreset, h.Vm.Items[0].PresetId);
        Assert.Empty(h.Saved);
        Assert.NotNull(h.LastConfirm);
        Assert.Contains("Assetto Corsa", h.LastConfirm!.Value.Message, StringComparison.Ordinal);
        Assert.Contains("Old Preset", h.LastConfirm.Value.Message, StringComparison.Ordinal);
        Assert.Contains("New Preset", h.LastConfirm.Value.Message, StringComparison.Ordinal);
        Assert.Contains("replaced", h.LastConfirm.Value.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Replace", h.LastConfirm.Value.Confirm);
    }

    [Fact]
    public void Bind_WhenSamePreset_IsNoOpWithoutWrite()
    {
        Guid presetId = Guid.NewGuid();
        GameEntry game = Game("AC", @"C:\Games\ac.exe", presetId);
        Harness h = Harness.Create("en", game);

        GameBindingOutcome outcome = h.Vm.BindGameToPreset(h.Vm.Items[0], presetId, "P1");

        Assert.Equal(GameBindingOutcome.Unchanged, outcome);
        Assert.Empty(h.Saved);
        Assert.Empty(h.JournalKeys);
        Assert.False(h.Vm.HasStatus);
    }

    [Fact]
    public void Bind_SaveFailure_KeepsState_ShowsBindingErrorOnGamesPage()
    {
        Guid presetId = Guid.NewGuid();
        GameEntry game = Game("AC", @"C:\Games\ac.exe");
        Harness h = Harness.Create("en", game);
        h.SaveOk = false;

        GameBindingOutcome outcome = h.Vm.BindGameToPreset(h.Vm.Items[0], presetId, "P1");

        Assert.Equal(GameBindingOutcome.Failed, outcome);
        Assert.Null(h.Vm.Items[0].PresetId);
        Assert.Equal("error", h.Vm.StatusKind);
        Assert.Equal("Failed to save bindings.", h.Vm.StatusText);
        Assert.True(h.Vm.HasStatus);
        Assert.Contains("Diag_MsgGameSaveFailed", h.JournalKeys);
        Assert.Single(h.Saved);
    }

    [Fact]
    public void Bind_SaveFailure_ExternalSinkReceivesError_GamesPageKeepsCleanStatus()
    {
        Guid presetId = Guid.NewGuid();
        GameEntry game = Game("AC", @"C:\Games\ac.exe");
        Harness h = Harness.Create("en", game);
        h.SaveOk = false;

        GameBindingOutcome outcome = h.Vm.BindGameToPreset(
            h.Vm.Items[0], presetId, "P1", (key, kind) => h.ExternalErrors.Add((key, kind)));

        Assert.Equal(GameBindingOutcome.Failed, outcome);
        Assert.Null(h.Vm.Items[0].PresetId);
        Assert.False(h.Vm.HasStatus);
        Assert.Equal([("Settings_Games_BindingSaveFailed", "error")], h.ExternalErrors);
    }

    [Fact]
    public void Unbind_NoConfirmation_AndNoOpWhenUnbound()
    {
        Guid presetId = Guid.NewGuid();
        GameEntry bound = Game("AC", @"C:\Games\ac.exe", presetId);
        GameEntry free = Game("LMU", @"C:\Games\lmu.exe");
        Harness h = Harness.Create("en", bound, free);
        h.ConfirmResult = false; // unbind must not ask for confirmation

        GameBindingOutcome noOp = h.Vm.UnbindGame(h.Vm.Items[1]);
        Assert.Equal(GameBindingOutcome.Unchanged, noOp);
        Assert.Empty(h.Saved);

        GameBindingOutcome saved = h.Vm.UnbindGame(h.Vm.Items[0]);
        Assert.Equal(GameBindingOutcome.Saved, saved);
        Assert.Null(h.LastConfirm);
        Assert.Single(h.Saved);
        Assert.Null(h.Vm.Items[0].PresetId);
        Assert.Contains("Diag_MsgGameBindingRemoved", h.JournalKeys);
        Assert.False(h.Vm.HasStatus);
    }

    [Fact]
    public void UnbindAll_RequiresConfirmation_ClearsOnlyThatPreset_OneWrite()
    {
        Guid preset1 = Guid.NewGuid();
        Guid preset2 = Guid.NewGuid();
        GameEntry a = Game("A", @"C:\Games\a.exe", preset1);
        GameEntry b = Game("B", @"C:\Games\b.exe", preset1);
        GameEntry c = Game("C", @"C:\Games\c.exe", preset2);
        Harness h = Harness.Create("en", a, b, c);
        h.ConfirmResult = false;

        GameBindingOutcome cancelled = h.Vm.UnbindAllGamesFromPreset(preset1, "P1");
        Assert.Equal(GameBindingOutcome.Cancelled, cancelled);
        Assert.Empty(h.Saved);
        Assert.Equal(preset1, h.Vm.Items[0].PresetId);
        Assert.Contains("P1", h.LastConfirm!.Value.Message, StringComparison.Ordinal);
        Assert.Contains("A, B", h.LastConfirm.Value.Message, StringComparison.Ordinal);
        Assert.Contains("wheelbase settings will not change", h.LastConfirm.Value.Message, StringComparison.Ordinal);

        h.ConfirmResult = true;
        GameBindingOutcome saved = h.Vm.UnbindAllGamesFromPreset(preset1, "P1");
        Assert.Equal(GameBindingOutcome.Saved, saved);
        Assert.Single(h.Saved);
        Assert.Null(h.Vm.Items[0].PresetId);
        Assert.Null(h.Vm.Items[1].PresetId);
        Assert.Equal(preset2, h.Vm.Items[2].PresetId);
        Assert.Contains("Diag_MsgGameBindingsCleared", h.JournalKeys);
        Assert.False(h.Vm.HasStatus);

        Assert.Equal(GameBindingOutcome.Unchanged, h.Vm.UnbindAllGamesFromPreset(preset1, "P1"));
        Assert.Single(h.Saved);
    }

    [Fact]
    public void UnbindAll_ManyGames_UsesApprovedShortening()
    {
        Guid presetId = Guid.NewGuid();
        GameEntry[] games =
        [
            Game("A", @"C:\Games\a.exe", presetId),
            Game("B", @"C:\Games\b.exe", presetId),
            Game("C", @"C:\Games\c.exe", presetId),
            Game("D", @"C:\Games\d.exe", presetId),
            Game("E", @"C:\Games\e.exe", presetId),
            Game("F", @"C:\Games\f.exe", presetId),
        ];
        var en = Harness.Create("en", games);
        en.ConfirmResult = false;
        en.Vm.UnbindAllGamesFromPreset(presetId, "P1");
        Assert.Contains("A, B, C and 3 more", en.LastConfirm!.Value.Message, StringComparison.Ordinal);

        var ru = Harness.Create("ru", games);
        ru.ConfirmResult = false;
        ru.Vm.UnbindAllGamesFromPreset(presetId, "P1");
        Assert.Contains("A, B, C и ещё 3", ru.LastConfirm!.Value.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InlineEdit_IsPreservedAcrossBindingCommit_AndSaveKeepsBinding()
    {
        GameEntry editing = Game("One", @"C:\Games\one.exe");
        GameEntry other = Game("Two", @"C:\Games\two.exe");
        Harness h = Harness.Create("en", editing, other);
        Guid preset1 = Guid.NewGuid();
        Guid preset2 = Guid.NewGuid();
        h.PresetNames[preset1] = "P1";
        h.PresetNames[preset2] = "P2";

        GameListItemViewModel row = h.Vm.Items.First(i => i.Id == editing.Id);
        h.Vm.BeginEditGameCommand.Execute(row);
        row.EditName = "Typed Name";
        row.EditPath = @"D:\Games\typed.exe";
        Assert.True(row.IsEditing);
        Assert.True(row.CanSaveEdit);

        // Another row's binding rebuilds the list; typed values must survive.
        GameListItemViewModel otherRow = h.Vm.Items.First(i => i.Id == other.Id);
        Assert.Equal(GameBindingOutcome.Saved, h.Vm.BindGameToPreset(otherRow, preset1, "P1"));

        GameListItemViewModel restored = h.Vm.Items.First(i => i.Id == editing.Id);
        Assert.True(restored.IsEditing);
        Assert.Equal("Typed Name", restored.EditName);
        Assert.Equal(@"D:\Games\typed.exe", restored.EditPath);
        Assert.True(restored.CanSaveEdit);

        // Binding the row being edited also keeps its typed values.
        Assert.Equal(GameBindingOutcome.Saved, h.Vm.BindGameToPreset(restored, preset2, "P2"));
        GameListItemViewModel restoredAgain = h.Vm.Items.First(i => i.Id == editing.Id);
        Assert.True(restoredAgain.IsEditing);
        Assert.Equal("Typed Name", restoredAgain.EditName);
        Assert.Equal(@"D:\Games\typed.exe", restoredAgain.EditPath);

        h.Vm.SaveEditGameCommand.Execute(restoredAgain);
        GameListItemViewModel saved = h.Vm.Items.First(i => i.Id == editing.Id);
        Assert.False(saved.IsEditing);
        Assert.Equal("Typed Name", saved.Name);
        Assert.Equal(@"D:\Games\typed.exe", saved.ExecutablePath);
        Assert.Equal(preset2, saved.PresetId);
    }
}

/// <summary>E17.3 preset-card summary text from the shared binding snapshot.</summary>
public sealed class E17PresetsBindingViewModelTests
{
    private static DevicePreset Preset(Guid id, string name, string? newName = null)
        => DevicePreset.Create(id, newName ?? name,
        [
            new(FieldId.MotionRange, 540),
            new(FieldId.TotalEffectStrength, 65),
            new(FieldId.PowerLimit, 50),
        ]);

    [Fact]
    public void CardTexts_ParametersAndBoundGames_AreSeparate_AndShortenAfterTwo()
    {
        var loc = new LocalizationService("en");
        var vm = new PresetsViewModel(loc);
        Guid presetId = Guid.NewGuid();
        vm.ReplacePresets([Preset(presetId, "P1")], presetId);
        Assert.Equal("540° · FFB 65% · PL 50%", vm.Items[0].SummaryText);
        Assert.False(vm.Items[0].HasBoundGames);
        Assert.Equal(string.Empty, vm.Items[0].BoundGamesText);
        Assert.Equal(string.Empty, vm.Items[0].BoundGamesToolTip);

        var gameIds = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        vm.UpdateGameBindings(
        [
            new GameBindingSnapshot(gameIds[0], "ACC", presetId),
            new GameBindingSnapshot(gameIds[1], "LMU", presetId),
        ]);
        Assert.Equal("540° · FFB 65% · PL 50%", vm.Items[0].SummaryText);
        Assert.True(vm.Items[0].HasBoundGames);
        Assert.Equal("ACC, LMU", vm.Items[0].BoundGamesText);
        Assert.Equal("ACC, LMU", vm.Items[0].BoundGamesToolTip);
        Assert.Equal(2, vm.CountBoundGames(presetId));

        vm.UpdateGameBindings(
        [
            new GameBindingSnapshot(gameIds[0], "ACC", presetId),
            new GameBindingSnapshot(gameIds[1], "LMU", presetId),
            new GameBindingSnapshot(gameIds[2], "GT3", presetId),
            new GameBindingSnapshot(gameIds[3], "rFactor 2", presetId),
        ]);
        Assert.Equal("540° · FFB 65% · PL 50%", vm.Items[0].SummaryText);
        Assert.Equal("ACC, LMU +2", vm.Items[0].BoundGamesText);
        Assert.Equal("ACC, LMU, GT3, rFactor 2", vm.Items[0].BoundGamesToolTip);
        Assert.Equal(4, vm.CountBoundGames(presetId));

        vm.UpdateGameBindings([new GameBindingSnapshot(gameIds[0], "ACC", null)]);
        Assert.Equal("540° · FFB 65% · PL 50%", vm.Items[0].SummaryText);
        Assert.False(vm.Items[0].HasBoundGames);
        Assert.Equal(string.Empty, vm.Items[0].BoundGamesText);
        Assert.Equal(string.Empty, vm.Items[0].BoundGamesToolTip);
    }

    [Fact]
    public void CardTexts_SurviveReplacePresetsAndRename()
    {
        var loc = new LocalizationService("ru");
        var vm = new PresetsViewModel(loc);
        Guid presetId = Guid.NewGuid();
        vm.ReplacePresets([Preset(presetId, "P1")], presetId);
        vm.UpdateGameBindings([new GameBindingSnapshot(Guid.NewGuid(), "ACC", presetId)]);

        vm.ReplacePresets([Preset(presetId, "P1")], presetId);
        Assert.Equal("540° · FFB 65% · PL 50%", vm.Items[0].SummaryText);
        Assert.Equal("ACC", vm.Items[0].BoundGamesText);

        vm.UpdateSelectedPreset(Preset(presetId, "P1", "Renamed"));
        Assert.Equal("540° · FFB 65% · PL 50%", vm.Items[0].SummaryText);
        Assert.Equal("ACC", vm.Items[0].BoundGamesText);
        Assert.Equal("Renamed", vm.Items[0].Name);
    }
}

/// <summary>E17.3 STA context-menu / binding integration over fake devices.
/// No physical device is used; zero-write assertions are against FakeHidChannel.</summary>
[Collection("WpfSta")]
public sealed class E17BindingUiTests
{
    private sealed class UiHarness : IDisposable
    {
        public FakeHidChannel? Channel { get; init; }
        public FFBeastSession? Session { get; init; }
        public MainViewModel Vm { get; init; } = null!;
        public PresetStore Store { get; init; } = null!;
        public string Dir { get; init; } = string.Empty;
        public List<IReadOnlyList<GameEntry>> SavedGames { get; } = [];
        public bool SaveOk { get; set; } = true;
        public bool ConfirmResult { get; set; } = true;
        public List<(string Title, string Message)> Confirmations { get; } = [];

        public void Dispose()
        {
            try { Session?.Dispose(); } catch { }
            try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
        }
    }

    private sealed record VmOptions(
        IReadOnlyList<DevicePreset> Presets,
        IReadOnlyList<GameEntry> Games,
        string Language = "en",
        bool Connect = false);

    private static UiHarness CreateVm(VmOptions options)
    {
        string dir = Path.Combine(Path.GetTempPath(), "RacingHubE173-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new PresetStore(Path.Combine(dir, "presets.json"));
        Assert.True(store.TrySaveAll(options.Presets, out string? error), error);

        FakeHidChannel? channel = options.Connect ? new FakeHidChannel(true) : null;
        FFBeastSession? session = channel is null ? null : new FFBeastSession(new FakeHidTransport(channel));
        var loc = new LocalizationService(options.Language);
        var initial = new AppSettings { Language = options.Language, Games = [.. options.Games] };
        UiHarness? harness = null;
        var vm = TestVms.Create(
            loc,
            "presets",
            _ => { },
            _ => { },
            session,
            15.0,
            _ => { },
            presetStore: store,
            initialAppSettings: initial,
            saveGames: games =>
            {
                harness!.SavedGames.Add([.. games]);
                return harness.SaveOk;
            });
        harness = new UiHarness
        {
            Channel = channel,
            Session = session,
            Vm = vm,
            Store = store,
            Dir = dir,
        };
        vm.ConfirmationDialogOverride = (title, message, _, _) =>
        {
            harness.Confirmations.Add((title, message));
            return harness.ConfirmResult;
        };
        // E18.4: binding now goes through the single consent window (binding +
        // optional Power Limit permission); tests keep the confirm/cancel
        // control through ConfirmResult and never open the real dialog.
        vm.ConsentDialogProvider = _ => harness.ConfirmResult
            ? new ConsentDialogResult(Cancelled: false, GrantConsent: false, Error: null)
            : new ConsentDialogResult(Cancelled: true, GrantConsent: false, Error: null);

        if (session is not null)
        {
            Assert.True(Task.Run(() => session.Connect()).Result);
            PumpUntil(() => vm.IsDeviceConnected, "device connected");
            PumpMs(200);
        }

        return harness;
    }

    private static DevicePreset FullPreset(string name, long total = 65, long power = 50)
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.MotionRange, 540),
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

    private static GameEntry Game(string name, string path, Guid? presetId = null)
        => new() { Id = Guid.NewGuid(), Name = name, ExecutablePath = path, PresetId = presetId };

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

    private static void PumpUntil(Func<bool> condition, string what, int timeoutMs = 8000)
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
                frame.Continue = false;
            }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        Assert.True(condition(), $"timed out waiting for: {what}");
    }

    private static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            yield return VisualTreeHelper.GetChild(parent, i);
        }
    }

    private static List<T> FindAll<T>(DependencyObject parent) where T : DependencyObject
    {
        List<T> result = [];
        Collect(parent, result);
        return result;
    }

    private static void Collect<T>(DependencyObject parent, List<T> result) where T : DependencyObject
    {
        if (parent is T match)
        {
            result.Add(match);
        }

        foreach (DependencyObject child in Children(parent))
        {
            Collect(child, result);
        }
    }

    private static FrameworkElement FindGameRowFor(DependencyObject parent, string gameName)
    {
        foreach (FrameworkElement fe in FindAll<FrameworkElement>(parent))
        {
            if (fe.ContextMenu is not null
                && fe.DataContext is GameListItemViewModel item
                && item.Name == gameName)
            {
                return fe;
            }
        }

        throw new InvalidOperationException($"game row not found: {gameName}");
    }

    private static Color? FillColor(DependencyObject element)
    {
        if (element.GetType().GetProperty("Background")?.GetValue(element) is Brush background)
        {
            return background is SolidColorBrush solid ? solid.Color : null;
        }

        if (element.GetType().GetProperty("Fill")?.GetValue(element) is Brush fill)
        {
            return fill is SolidColorBrush solidFill ? solidFill.Color : null;
        }

        return null;
    }

    private static MenuItem ItemByTag(ContextMenu menu, string tag)
        => menu.Items.OfType<MenuItem>().Single(i => (i.Tag as string) == tag);

    [Fact]
    public void GameMenu_BindingReplacement_CancelError_CheckmarksMatchSavedModel()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            GameEntry bound = Game("G1", @"C:\Games\g1.exe", p1.Id);
            GameEntry free = Game("G2", @"C:\Games\g2.exe");
            using UiHarness h = CreateVm(new VmOptions([p1, p2], [bound, free]));
            MainViewModel vm = h.Vm;

            var page = new SettingsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            PumpMs(250);

            FrameworkElement row = FindGameRowFor(page, "G1");
            page.GameRow_ContextMenuOpening(row, null!);
            ContextMenu menu = row.ContextMenu!;
            MenuItem choose = ItemByTag(menu, "choosePreset");
            MenuItem[] presets = choose.Items.OfType<MenuItem>().ToArray();
            Assert.Equal(["P1", "P2"], presets.Select(p => p.Header?.ToString()).ToArray());
            Assert.True(presets[0].IsChecked);
            Assert.False(presets[1].IsChecked);

            // Cancel replacement: model and checkmarks stay unchanged.
            h.ConfirmResult = false;
            presets[1].Command!.Execute(presets[1].CommandParameter);
            Assert.Equal(p1.Id, vm.Games.Items.Single(i => i.Name == "G1").PresetId);
            Assert.Empty(h.SavedGames);
            Assert.False(vm.Games.HasStatus);
            page.GameRow_ContextMenuOpening(row, null!);
            presets = choose.Items.OfType<MenuItem>().ToArray();
            Assert.True(presets[0].IsChecked);
            Assert.False(presets[1].IsChecked);

            // Save failure: error is shown on the Settings page; checks stay as saved.
            h.ConfirmResult = true;
            h.SaveOk = false;
            presets[1].Command!.Execute(presets[1].CommandParameter);
            Assert.Equal(p1.Id, vm.Games.Items.Single(i => i.Name == "G1").PresetId);
            Assert.Equal("error", vm.Games.StatusKind);
            Assert.Equal(vm.Loc["Settings_Games_BindingSaveFailed"], vm.Games.StatusText);
            Assert.True(vm.Games.HasStatus);
            Assert.Equal(string.Empty, vm.Presets.StatusText);
            Assert.Single(h.SavedGames);
            page.GameRow_ContextMenuOpening(row, null!);
            presets = choose.Items.OfType<MenuItem>().ToArray();
            Assert.True(presets[0].IsChecked);
            Assert.False(presets[1].IsChecked);

            // Success saves and updates both pages without a success text.
            h.SaveOk = true;
            presets[1].Command!.Execute(presets[1].CommandParameter);
            GameListItemViewModel gameRow = vm.Games.Items.Single(i => i.Name == "G1");
            Assert.Equal(p2.Id, gameRow.PresetId);
            Assert.Contains("Preset: P2", gameRow.StateText, StringComparison.Ordinal);
            Assert.Contains("G1", vm.Presets.Items.Single(p => p.Id == p2.Id).BoundGamesText, StringComparison.Ordinal);
            Assert.DoesNotContain("G1", vm.Presets.Items.Single(p => p.Id == p1.Id).BoundGamesText, StringComparison.Ordinal);
            Assert.False(vm.Games.HasStatus);
            Assert.Equal(string.Empty, vm.Presets.StatusText);
            PumpMs(150);
            row = FindGameRowFor(page, "G1");
            page.GameRow_ContextMenuOpening(row, null!);
            choose = ItemByTag(row.ContextMenu!, "choosePreset");
            presets = choose.Items.OfType<MenuItem>().ToArray();
            Assert.False(presets[0].IsChecked);
            Assert.True(presets[1].IsChecked);

            window.Close();
        });
    }

    [Fact]
    public void PresetMenu_BindingToggle_CancelError_Success_UnbindAll_ErrorsOnPresetsPage()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            GameEntry g1 = Game("G1", @"C:\Games\g1.exe", p1.Id);
            GameEntry g2 = Game("G2", @"C:\Games\g2.exe");
            using UiHarness h = CreateVm(new VmOptions([p1, p2], [g1, g2]));
            MainViewModel vm = h.Vm;

            var page = new PresetsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            PumpMs(250);
            ListBox list = (ListBox)page.FindName("PresetList")!;
            list.SelectedItem = vm.Presets.Items.Single(p => p.Id == p2.Id);
            page.PresetList_ContextMenuOpening(list, null!);
            ContextMenu menu = list.ContextMenu!;
            MenuItem bind = ItemByTag(menu, "bindToGame");
            MenuItem[] games = bind.Items.OfType<MenuItem>().ToArray();
            Assert.Equal(2, games.Length);
            Assert.False(games[0].IsChecked); // G1 is bound to P1, not P2
            Assert.False(games[1].IsChecked);
            Assert.Equal(Visibility.Collapsed, ItemByTag(menu, "unbindAll").Visibility);

            // Cancelling replacement leaves model and P2's submenu unchecked.
            h.ConfirmResult = false;
            games[0].Command!.Execute(games[0].CommandParameter);
            Assert.Equal(p1.Id, vm.Games.Items.Single(i => i.Name == "G1").PresetId);
            Assert.Empty(h.SavedGames);
            page.PresetList_ContextMenuOpening(list, null!);
            games = bind.Items.OfType<MenuItem>().ToArray();
            Assert.False(games[0].IsChecked);
            Assert.Equal(string.Empty, vm.Presets.StatusText);

            // Save failure: error shown on Presets page, not Settings.
            h.ConfirmResult = true;
            h.SaveOk = false;
            games[0].Command!.Execute(games[0].CommandParameter);
            Assert.Equal(p1.Id, vm.Games.Items.Single(i => i.Name == "G1").PresetId);
            Assert.Equal("error", vm.Presets.StatusKind);
            Assert.Equal(vm.Loc["Settings_Games_BindingSaveFailed"], vm.Presets.StatusText);
            Assert.False(vm.Games.HasStatus);
            page.PresetList_ContextMenuOpening(list, null!);
            games = bind.Items.OfType<MenuItem>().ToArray();
            Assert.False(games[0].IsChecked);

            // Success: P2 now owns G1; error status is cleared; no success text.
            h.SaveOk = true;
            games[0].Command!.Execute(games[0].CommandParameter);
            Assert.Equal(p2.Id, vm.Games.Items.Single(i => i.Name == "G1").PresetId);
            Assert.Equal(string.Empty, vm.Presets.StatusText);
            Assert.False(vm.Games.HasStatus);
            Assert.Contains("G1", vm.Presets.Items.Single(p => p.Id == p2.Id).BoundGamesText, StringComparison.Ordinal);
            Assert.DoesNotContain("G1", vm.Presets.Items.Single(p => p.Id == p1.Id).BoundGamesText, StringComparison.Ordinal);
            page.PresetList_ContextMenuOpening(list, null!);
            games = bind.Items.OfType<MenuItem>().ToArray();
            Assert.True(games[0].IsChecked);
            Assert.False(games[1].IsChecked);
            Assert.Equal(Visibility.Visible, ItemByTag(menu, "unbindAll").Visibility);

            // Unbind all requires confirmation (cancel -> unchanged).
            h.ConfirmResult = false;
            ItemByTag(menu, "unbindAll").Command!.Execute(ItemByTag(menu, "unbindAll").CommandParameter);
            Assert.Equal(p2.Id, vm.Games.Items.Single(i => i.Name == "G1").PresetId);
            int savedBefore = h.SavedGames.Count;
            page.PresetList_ContextMenuOpening(list, null!);
            Assert.Equal(Visibility.Visible, ItemByTag(menu, "unbindAll").Visibility);

            h.ConfirmResult = true;
            ItemByTag(menu, "unbindAll").Command!.Execute(ItemByTag(menu, "unbindAll").CommandParameter);
            Assert.Null(vm.Games.Items.Single(i => i.Name == "G1").PresetId);
            Assert.Equal(savedBefore + 1, h.SavedGames.Count);
            Assert.Equal(string.Empty, vm.Presets.StatusText);
            page.PresetList_ContextMenuOpening(list, null!);
            Assert.Equal(Visibility.Collapsed, ItemByTag(menu, "unbindAll").Visibility);
            window.Close();
        });
    }

    [Fact]
    public void BindingMenus_ShowUniqueLabels_AndSyncBothPages_WithZeroDeviceWrites()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            GameEntry g1 = Game("Same", @"C:\Games\ac\game.exe");
            GameEntry g2 = Game("Same", @"D:\Games\ac2\game.exe");
            using UiHarness h = CreateVm(new VmOptions([p1, p2], [g1, g2], Connect: true));
            MainViewModel vm = h.Vm;
            int writesBefore = h.Channel!.SentWrites.Count;

            var settings = new SettingsPage { DataContext = vm };
            var mainWindow = new Window { Width = 1280, Height = 720, Content = settings };
            mainWindow.Show();
            PumpMs(250);

            FrameworkElement row = FindGameRowFor(settings, "Same"); // first row
            settings.GameRow_ContextMenuOpening(row, null!);
            MenuItem choose = ItemByTag(row.ContextMenu!, "choosePreset");
            MenuItem[] presets = choose.Items.OfType<MenuItem>().ToArray();
            Assert.Equal(["P1", "P2"], presets.Select(p => p.Header?.ToString()).ToArray());
            presets[0].Command!.Execute(presets[0].CommandParameter);

            GameListItemViewModel rowVm = vm.Games.Items.Single(i => i.Id == g1.Id);
            Assert.Equal(p1.Id, rowVm.PresetId);
            Assert.Contains("Preset: P1", rowVm.StateText, StringComparison.Ordinal);
            Assert.Contains("Same", vm.Presets.Items.Single(p => p.Id == p1.Id).BoundGamesText, StringComparison.Ordinal);
            Assert.False(vm.Games.HasStatus);
            Assert.Equal(string.Empty, vm.Presets.StatusText);
            Assert.Equal(writesBefore, h.Channel.SentWrites.Count);

            // Preset card summary is visible on the Presets page as well.
            var presetsPage = new PresetsPage { DataContext = vm };
            var presetsWindow = new Window { Width = 1280, Height = 720, Content = presetsPage };
            presetsWindow.Show();
            PumpMs(250);
            Assert.Contains(FindAll<TextBlock>(presetsPage), t => t.Text == "Same");
            Assert.Contains(FindAll<TextBlock>(presetsPage), t => t.Text.Contains("540°", StringComparison.Ordinal));

            // Preset menu submenu shows disambiguated labels for duplicate names.
            ListBox list = (ListBox)presetsPage.FindName("PresetList")!;
            list.SelectedItem = vm.Presets.Items.Single(p => p.Id == p1.Id);
            presetsPage.PresetList_ContextMenuOpening(list, null!);
            MenuItem bind = ItemByTag(list.ContextMenu!, "bindToGame");
            string[] labels = bind.Items.OfType<MenuItem>().Select(i => i.Header?.ToString() ?? string.Empty).ToArray();
            Assert.Equal(["Same (ac)", "Same (ac2)"], labels);
            Assert.Equal(writesBefore, h.Channel.SentWrites.Count);

            presetsWindow.Close();
            mainWindow.Close();
        });
    }

    [Fact]
    public void PresetMenu_RenameDuplicateDelete_TargetedCard_NoSuccessStatus_AndNoDeviceWrites()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            GameEntry g1 = Game("G1", @"C:\Games\g1.exe", p1.Id);
            using UiHarness h = CreateVm(new VmOptions([p1, p2], [g1], Connect: true));
            MainViewModel vm = h.Vm;
            int writesBefore = h.Channel!.SentWrites.Count;

            var page = new PresetsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            PumpMs(250);
            ListBox list = (ListBox)page.FindName("PresetList")!;
            // Target the second card explicitly through the menu parameter.
            PresetListItemViewModel target = vm.Presets.Items.Single(p => p.Id == p2.Id);
            list.SelectedItem = target;
            page.PresetList_ContextMenuOpening(list, null!);
            ContextMenu menu = list.ContextMenu!;
            Assert.Same(target, ItemByTag(menu, "rename").CommandParameter);
            Assert.Same(target, ItemByTag(menu, "duplicate").CommandParameter);
            Assert.Same(target, ItemByTag(menu, "delete").CommandParameter);

            vm.PresetNameDialogOverride = (_, _, _, _) => "P2 Renamed";
            ItemByTag(menu, "rename").Command!.Execute(ItemByTag(menu, "rename").CommandParameter);
            Assert.Equal("P2 Renamed", vm.Presets.Items.Single(p => p.Id == p2.Id).Name);
            Assert.Equal("P1", vm.Presets.Items.Single(p => p.Id == p1.Id).Name);
            Assert.Equal(string.Empty, vm.Presets.StatusText);
            Assert.Equal(writesBefore, h.Channel.SentWrites.Count);

            // Duplicate does not inherit bindings.
            vm.PresetNameDialogOverride = (_, initial, _, _) => initial;
            list.SelectedItem = vm.Presets.Items.Single(p => p.Id == p1.Id);
            page.PresetList_ContextMenuOpening(list, null!);
            ItemByTag(menu, "duplicate").Command!.Execute(ItemByTag(menu, "duplicate").CommandParameter);
            Assert.Equal(3, vm.Presets.Items.Count);
            PresetListItemViewModel copy = vm.Presets.Items.Single(p => p.Name.Contains("copy", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("540° · FFB 65% · PL 50%", copy.SummaryText);
            Assert.False(copy.HasBoundGames);
            Assert.Equal(string.Empty, copy.BoundGamesText);
            Assert.Equal(string.Empty, vm.Presets.StatusText);
            Assert.Equal(writesBefore, h.Channel.SentWrites.Count);

            // Delete duplicate: confirmation still required, no success text.
            h.ConfirmResult = false;
            list.SelectedItem = copy;
            page.PresetList_ContextMenuOpening(list, null!);
            ItemByTag(menu, "delete").Command!.Execute(ItemByTag(menu, "delete").CommandParameter);
            Assert.Contains(vm.Presets.Items, p => p.Id == copy.Id);
            h.ConfirmResult = true;
            page.PresetList_ContextMenuOpening(list, null!);
            ItemByTag(menu, "delete").Command!.Execute(ItemByTag(menu, "delete").CommandParameter);
            Assert.DoesNotContain(vm.Presets.Items, p => p.Id == copy.Id);
            Assert.Equal(string.Empty, vm.Presets.StatusText);
            Assert.Equal(writesBefore, h.Channel.SentWrites.Count);
            window.Close();
        });
    }

    [Fact]
    public void PresetsPage_RightClickUnselectedCard_SelectsTarget_NoApplyNoWrites()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1", total: 80, power: 60);
            DevicePreset p2 = FullPreset("P2", total: 70, power: 40);
            using UiHarness h = CreateVm(new VmOptions([p1, p2], [Game("G1", @"C:\Games\g1.exe")], Connect: true));
            MainViewModel vm = h.Vm;
            int writesBefore = h.Channel!.SentWrites.Count;
            int confirmationsBefore = h.Confirmations.Count;

            var page = new PresetsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            PumpMs(300);
            ListBox list = (ListBox)page.FindName("PresetList")!;
            PresetListItemViewModel first = vm.Presets.Items.Single(p => p.Id == p1.Id);
            PresetListItemViewModel second = vm.Presets.Items.Single(p => p.Id == p2.Id);
            list.SelectedItem = first;
            window.UpdateLayout();

            var container = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(second);
            Assert.NotNull(container);
            TextBlock? cardText = FindAll<TextBlock>(container).FirstOrDefault();
            Assert.NotNull(cardText);
            Assert.True(PresetsPage.SelectPresetFromSource(list, cardText));
            Assert.Same(second, list.SelectedItem);
            Assert.Equal(writesBefore, h.Channel.SentWrites.Count);
            Assert.Equal(confirmationsBefore, h.Confirmations.Count);

            // Outside any card -> no selection change and context menu suppressed.
            Assert.False(PresetsPage.SelectPresetFromSource(list, null));
            Assert.Same(second, list.SelectedItem);

            // Menu opened after right-click targets the newly selected second card.
            page.PresetList_ContextMenuOpening(list, null!);
            ContextMenu menu = list.ContextMenu!;
            Assert.Same(second, ItemByTag(menu, "rename").CommandParameter);
            Assert.Same(second, ItemByTag(menu, "delete").CommandParameter);
            MenuItem bind = ItemByTag(menu, "bindToGame");
            Assert.Equal(second.Id, ((PresetGameBindingRequest)bind.Items.OfType<MenuItem>().First().CommandParameter!).PresetId);
            Assert.Equal(writesBefore, h.Channel.SentWrites.Count);
            window.Close();
        });
    }

    [Fact]
    public void PresetsPage_ButtonsMovedToMenu_DarkTemplates_LongGameSubmenuScrolls()
    {
        StaTestHost.Run(() =>
        {
            List<DevicePreset> presets = [.. Enumerable.Range(1, 8).Select(i => FullPreset($"Preset {i}"))];
            List<GameEntry> games = [.. Enumerable.Range(1, 8).Select(i =>
                Game($"Game {i}", $@"C:\Games\g{i}\game.exe", i == 1 ? presets[0].Id : null))];
            using UiHarness h = CreateVm(new VmOptions(presets, games));
            MainViewModel vm = h.Vm;

            var presetPage = new PresetsPage { DataContext = vm };
            var presetWindow = new Window { Width = 1280, Height = 720, Content = presetPage };
            presetWindow.Show();
            PumpMs(250);

            string[] moved = [vm.Loc["Page_Presets_Rename"], vm.Loc["Page_Presets_Duplicate"], vm.Loc["Page_Presets_Delete"]];
            List<Button> presetButtons = FindAll<Button>(presetPage);
            foreach (string label in moved)
            {
                Assert.DoesNotContain(presetButtons, b => b.Content?.ToString() == label
                    || AutomationProperties.GetName(b) == label);
            }

            string[] kept = [vm.Loc["Page_Presets_Create"], vm.Loc["Page_Presets_Import"], vm.Loc["Page_Presets_Export"],
                vm.Loc["Page_Presets_Update"], vm.Loc["Page_Presets_Apply"]];
            foreach (string label in kept)
            {
                Assert.Contains(presetButtons, b => b.Content?.ToString() == label
                    || AutomationProperties.GetName(b) == label);
            }

            ListBox list = (ListBox)presetPage.FindName("PresetList")!;
            list.SelectedItem = vm.Presets.Items.Single(p => p.Id == presets[0].Id);
            presetPage.PresetList_ContextMenuOpening(list, null!);
            ContextMenu menu = list.ContextMenu!;
            MenuItem[] topItems = menu.Items.OfType<MenuItem>().ToArray();
            Assert.Equal(
                ["Bind to game", "Unbind all", "Rename", "Duplicate", "Delete"],
                topItems.Select(i => i.Header?.ToString()).ToArray());
            Assert.IsType<Separator>(menu.Items[2]);

            menu.IsOpen = true;
            PumpMs(150);
            Assert.Contains(FindAll<ScrollViewer>(menu), v => v.Name == "Scroll" && v.MaxHeight == 360);
            Assert.Contains(FindAll<Border>(menu), b => b.Name == "Bd");

            MenuItem bind = ItemByTag(menu, "bindToGame");
            Assert.Equal(8, bind.Items.Count);
            Popup popup = (Popup)bind.Template.FindName("PART_Popup", bind);
            Assert.NotNull(popup);
            bind.IsSubmenuOpen = true;
            PumpMs(300);
            Assert.True(popup.IsOpen);
            FrameworkElement submenuRoot = (FrameworkElement)popup.Child;
            Assert.Contains(FindAll<ScrollViewer>(submenuRoot), v => v.Name == "Scroll"
                && v.MaxHeight == 220
                && v.VerticalScrollBarVisibility == ScrollBarVisibility.Auto);
            ScrollViewer submenuScroll = FindAll<ScrollViewer>(submenuRoot).Single(v => v.Name == "Scroll");
            Assert.True(submenuScroll.ScrollableHeight > 0,
                $"long submenu should scroll: extent={submenuScroll.ExtentHeight}, viewport={submenuScroll.ViewportHeight}");

            // Checked menu item shows the checkmark; its template has dark parts.
            MenuItem firstChild = bind.Items.OfType<MenuItem>().First();
            Assert.True(firstChild.IsChecked);
            Assert.Contains(FindAll<Border>(submenuRoot), b => b.Name == "Bd");
            Color[] forbidden = [Color.FromRgb(0xF1, 0xF1, 0xF1), Color.FromRgb(0xE2, 0xE3, 0xE3), Colors.White];
            foreach (DependencyObject element in FindAll<DependencyObject>(menu).Concat(FindAll<DependencyObject>(submenuRoot)))
            {
                Color? fill = FillColor(element);
                if (fill is { } color && forbidden.Contains(color))
                {
                    Assert.Fail($"legacy light menu fill {color} on {element.GetType().Name}");
                }
            }

            bind.IsSubmenuOpen = false;
            menu.IsOpen = false;
            presetWindow.Close();

            // Game row submenu likewise lists all 8 presets in a bounded scroller.
            var settingsPage = new SettingsPage { DataContext = vm };
            var settingsWindow = new Window { Width = 1280, Height = 720, Content = settingsPage };
            settingsWindow.Show();
            PumpMs(250);
            FrameworkElement row = FindGameRowFor(settingsPage, "Game 1");
            settingsPage.GameRow_ContextMenuOpening(row, null!);
            ContextMenu gameMenu = row.ContextMenu!;
            gameMenu.IsOpen = true;
            PumpMs(150);
            MenuItem choose = ItemByTag(gameMenu, "choosePreset");
            Assert.Equal(8, choose.Items.Count);
            Popup choosePopup = (Popup)choose.Template.FindName("PART_Popup", choose);
            Assert.NotNull(choosePopup);
            choose.IsSubmenuOpen = true;
            PumpMs(300);
            FrameworkElement gameSubmenuRoot = (FrameworkElement)choosePopup.Child;
            ScrollViewer gameScroll = FindAll<ScrollViewer>(gameSubmenuRoot).Single(v => v.Name == "Scroll");
            Assert.Equal(220, gameScroll.MaxHeight);
            Assert.Equal(ScrollBarVisibility.Auto, gameScroll.VerticalScrollBarVisibility);
            Assert.True(gameScroll.ScrollableHeight > 0,
                $"long preset submenu should scroll: extent={gameScroll.ExtentHeight}, viewport={gameScroll.ViewportHeight}");
            choose.IsSubmenuOpen = false;
            gameMenu.IsOpen = false;
            settingsWindow.Close();
        });
    }

    private static void RaiseKey(UIElement target, Key key)
    {
        PresentationSource source = PresentationSource.FromVisual(target)
            ?? throw new InvalidOperationException("no presentation source");
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
        {
            RoutedEvent = Keyboard.KeyDownEvent,
        };
        target.RaiseEvent(args);
    }

    [Fact]
    public void PresetMenu_KeyboardRightOpensSubmenu_AndEscapeClosesIt()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            using UiHarness h = CreateVm(new VmOptions([p1, p2], [Game("G1", @"C:\Games\g1.exe")]));
            MainViewModel vm = h.Vm;
            var page = new PresetsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            window.Activate();
            PumpMs(250);
            ListBox list = (ListBox)page.FindName("PresetList")!;
            list.SelectedItem = vm.Presets.Items[0];
            page.PresetList_ContextMenuOpening(list, null!);
            ContextMenu menu = list.ContextMenu!;
            menu.IsOpen = true;
            PumpMs(200);
            MenuItem bind = ItemByTag(menu, "bindToGame");
            bind.Focus();
            PumpMs(100);
            RaiseKey(bind, Key.Right);
            PumpMs(200);
            Assert.True(bind.IsSubmenuOpen, "Right arrow should open the submenu");
            MenuItem child = bind.Items.OfType<MenuItem>().First();
            RaiseKey(child, Key.Escape);
            PumpMs(200);
            Assert.False(bind.IsSubmenuOpen);
            Assert.True(menu.IsOpen);
            RaiseKey(bind, Key.Escape);
            PumpMs(200);
            Assert.False(menu.IsOpen);
            window.Close();
        });
    }

    [Fact]
    public void PresetCard_ThreeLineLayout_AdaptiveHeight_TrimmingAndFullListTooltip()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            string[] gameNames =
            [
                "Assetto Corsa Competizione",
                "Le Mans Ultimate",
                "rFactor 2",
                "iRacing",
            ];
            GameEntry[] games = [.. gameNames.Select((name, i) =>
                Game(name, $@"C:\Games\g{i}\game.exe", p1.Id))];
            using UiHarness h = CreateVm(new VmOptions([p1, p2], games));
            MainViewModel vm = h.Vm;
            vm.WindowWidth = 1280;
            vm.WindowHeight = 720;
            var page = new PresetsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            PumpMs(300);
            window.UpdateLayout();

            ListBox list = (ListBox)page.FindName("PresetList")!;
            PresetListItemViewModel boundItem = vm.Presets.Items.Single(p => p.Id == p1.Id);
            PresetListItemViewModel unboundItem = vm.Presets.Items.Single(p => p.Id == p2.Id);
            var boundContainer = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(boundItem);
            var unboundContainer = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(unboundItem);
            Assert.NotNull(boundContainer);
            Assert.NotNull(unboundContainer);

            Border boundCard = FindAll<Border>(boundContainer).First(b => b.Name == "Card");
            Border unboundCard = FindAll<Border>(unboundContainer).First(b => b.Name == "Card");

            // Cards have no fixed Height (auto height with a minimum).
            Assert.True(double.IsNaN(boundCard.Height));
            Assert.True(double.IsNaN(unboundCard.Height));
            Assert.True(boundCard.ActualHeight > unboundCard.ActualHeight,
                $"bound card should grow: bound={boundCard.ActualHeight}, unbound={unboundCard.ActualHeight}");

            const string summary = "540° · FFB 65% · PL 50%";
            const string shortGames = "Assetto Corsa Competizione, Le Mans Ultimate +2";
            string fullGames = string.Join(", ", gameNames);

            string[] boundVisibleTexts = [.. FindAll<TextBlock>(boundContainer)
                .Where(t => t.IsVisible && t.Text.Length > 0)
                .Select(t => t.Text)];
            Assert.Contains("P1", boundVisibleTexts);
            Assert.Contains(summary, boundVisibleTexts);
            Assert.Contains(shortGames, boundVisibleTexts);

            TextBlock gamesLine = FindAll<TextBlock>(boundContainer).Single(t => t.Text == shortGames);
            Assert.Equal(TextTrimming.CharacterEllipsis, gamesLine.TextTrimming);
            Assert.Equal(fullGames, gamesLine.ToolTip?.ToString());
            Assert.Contains(FindAll<System.Windows.Shapes.Path>(boundContainer),
                p => p.IsVisible && p.Data is not null);

            string[] unboundVisibleTexts = [.. FindAll<TextBlock>(unboundContainer)
                .Where(t => t.IsVisible && t.Text.Length > 0)
                .Select(t => t.Text)];
            Assert.Contains("P2", unboundVisibleTexts);
            Assert.Contains(summary, unboundVisibleTexts);
            Assert.DoesNotContain(unboundVisibleTexts, t => t.Contains("Assetto", StringComparison.Ordinal));
            Assert.DoesNotContain(FindAll<System.Windows.Shapes.Path>(unboundContainer), p => p.IsVisible);

            // The bound-games menu action is unchanged.
            list.SelectedItem = boundItem;
            page.PresetList_ContextMenuOpening(list, null!);
            Assert.Equal("Unbind all", ItemByTag(list.ContextMenu!, "unbindAll").Header?.ToString());
            window.Close();
        });
    }

    [Fact]
    public void PresetRename_RefreshesGamesRows_WithoutLosingInlineEdit()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            GameEntry g1 = Game("G1", @"C:\Games\g1.exe", p1.Id);
            GameEntry g2 = Game("G2", @"C:\Games\g2.exe");
            using UiHarness h = CreateVm(new VmOptions([p1], [g1, g2]));
            MainViewModel vm = h.Vm;
            GameListItemViewModel row2 = vm.Games.Items.Single(i => i.Name == "G2");
            vm.Games.BeginEditGameCommand.Execute(row2);
            row2.EditName = "Typed G2";
            row2.EditPath = @"D:\Games\typed-g2.exe";

            vm.PresetNameDialogOverride = (_, _, _, _) => "P1 Renamed";
            vm.RenamePresetCommand.Execute(vm.Presets.Items.Single(p => p.Id == p1.Id));

            Assert.Equal("P1 Renamed", vm.Presets.Items.Single(p => p.Id == p1.Id).Name);
            GameListItemViewModel restored = vm.Games.Items.Single(i => i.Name == "G2");
            Assert.True(restored.IsEditing);
            Assert.Equal("Typed G2", restored.EditName);
            Assert.Equal(@"D:\Games\typed-g2.exe", restored.EditPath);
            Assert.True(restored.CanSaveEdit);
            Assert.Contains("Preset: P1 Renamed",
                vm.Games.Items.Single(i => i.Name == "G1").StateText, StringComparison.Ordinal);
            Assert.Equal(string.Empty, vm.Presets.StatusText);
        });
    }

    [Fact]
    public void PresetDeleteCascade_UpdatesBothPages_AndZeroDeviceWrites()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            DevicePreset p2 = FullPreset("P2");
            GameEntry g1 = Game("G1", @"C:\Games\g1.exe", p1.Id);
            GameEntry g2 = Game("G2", @"C:\Games\g2.exe", p1.Id);
            GameEntry g3 = Game("G3", @"C:\Games\g3.exe", p2.Id);
            using UiHarness h = CreateVm(new VmOptions([p1, p2], [g1, g2, g3], Connect: true));
            MainViewModel vm = h.Vm;
            int writesBefore = h.Channel!.SentWrites.Count;

            var settingsPage = new SettingsPage { DataContext = vm };
            var settingsWindow = new Window { Width = 1280, Height = 720, Content = settingsPage };
            settingsWindow.Show();
            PumpMs(250);

            var presetsPage = new PresetsPage { DataContext = vm };
            var presetsWindow = new Window { Width = 1280, Height = 720, Content = presetsPage };
            presetsWindow.Show();
            PumpMs(250);

            vm.DeletePresetCommand.Execute(vm.Presets.Items.Single(p => p.Id == p1.Id));
            PumpMs(250);

            Assert.DoesNotContain(vm.Presets.Items, p => p.Id == p1.Id);
            GameListItemViewModel row = vm.Games.Items.Single(i => i.Name == "G1");
            Assert.Null(row.PresetId);
            Assert.Contains("No preset", row.StateText, StringComparison.Ordinal);

            FrameworkElement? rowElement = FindGameRowFor(settingsPage, "G1");
            Assert.NotNull(rowElement);
            Assert.Contains(FindAll<TextBlock>(rowElement!).Select(t => t.Text),
                t => t.Contains("No preset", StringComparison.Ordinal));

            Assert.Single(h.SavedGames);
            IReadOnlyList<GameEntry> saved = h.SavedGames.Single();
            Assert.Null(saved.Single(g => g.Name == "G1").PresetId);
            Assert.Null(saved.Single(g => g.Name == "G2").PresetId);
            Assert.Equal(p2.Id, saved.Single(g => g.Name == "G3").PresetId);
            Assert.Equal(writesBefore, h.Channel!.SentWrites.Count);
            Assert.Equal(string.Empty, vm.Presets.StatusText);
            Assert.Equal(string.Empty, vm.Games.StatusText);

            settingsWindow.Close();
            presetsWindow.Close();
        });
    }

    [Fact]
    public void GameMenu_KeyboardAccess_MenuKeyAndShiftF10_OpenContextMenu()
    {
        StaTestHost.Run(() =>
        {
            using UiHarness h = CreateVm(new VmOptions([FullPreset("P1")], [Game("G1", @"C:\Games\g1.exe")]));
            MainViewModel vm = h.Vm;
            var page = new SettingsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            window.Activate();
            PumpMs(250);

            FrameworkElement rowElement = FindGameRowFor(page, "G1");
            var row = Assert.IsType<Grid>(rowElement);
            Assert.True(row.Focusable);
            Assert.True(KeyboardNavigation.GetIsTabStop(row));
            Assert.True(row.Focus());
            PumpMs(100);
            Assert.True(row.IsKeyboardFocused);
            Assert.False(page.TryOpenGameRowContextMenu(row, Key.F10, ModifierKeys.None));

            RaiseKey(row, Key.Apps);
            PumpMs(200);
            Assert.True(row.ContextMenu!.IsOpen, "Menu key should open the game-row context menu");
            Assert.Equal("P1", ItemByTag(row.ContextMenu, "choosePreset").Items.OfType<MenuItem>().Single().Header?.ToString());
            row.ContextMenu.IsOpen = false;
            PumpMs(100);

            Assert.True(page.TryOpenGameRowContextMenu(row, Key.F10, ModifierKeys.Shift));
            PumpMs(200);
            Assert.True(row.ContextMenu.IsOpen, "Shift+F10 should open the game-row context menu");
            row.ContextMenu.IsOpen = false;
            window.Close();
        });
    }

    [Fact]
    public void GameSelection_MouseRightAndKeyboardFocus_SelectsOneRow_WithAccentFrame_NoWrites()
    {
        StaTestHost.Run(() =>
        {
            DevicePreset p1 = FullPreset("P1");
            GameEntry g1 = Game("G1", @"C:\Games\g1.exe", p1.Id);
            GameEntry g2 = Game("G2", @"C:\Games\g2.exe");
            using UiHarness h = CreateVm(new VmOptions([p1], [g1, g2], Connect: true));
            MainViewModel vm = h.Vm;
            var page = new SettingsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            window.Activate();
            PumpMs(250);

            int writesBefore = h.Channel!.SentWrites.Count;
            var row1 = Assert.IsType<Grid>(FindGameRowFor(page, "G1"));
            var row2 = Assert.IsType<Grid>(FindGameRowFor(page, "G2"));
            GameListItemViewModel item1 = vm.Games.Items.Single(i => i.Name == "G1");
            GameListItemViewModel item2 = vm.Games.Items.Single(i => i.Name == "G2");
            Assert.False(item1.IsSelected);
            Assert.False(item2.IsSelected);

            Border SelectionBorder(Grid row) =>
                FindAll<Border>(row).First(b => b.Name == "RowSelectionBorder");
            StackPanel RowContent(Grid row) =>
                FindAll<StackPanel>(row).First(s => s.Name == "GameRowContent");

            Assert.Equal(new Thickness(10, 4, 10, 4), RowContent(row1).Margin);
            Assert.Equal(new Thickness(10, 4, 10, 4), RowContent(row2).Margin);
            TextBlock text2 = FindAll<TextBlock>(RowContent(row2)).First();
            double textXBefore = text2.TranslatePoint(new Point(0, 0), row2).X;
            double rowHeightBefore = row2.ActualHeight;
            Assert.Equal(Colors.Transparent, ((SolidColorBrush)SelectionBorder(row1).BorderBrush).Color);

            page.GameRow_PreviewMouseLeftButtonDown(
                row2, new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left));
            PumpMs(100);
            Assert.True(item2.IsSelected);
            Assert.False(item1.IsSelected);
            Assert.True(row2.IsKeyboardFocused);
            Assert.Equal(Color.FromRgb(0xA7, 0xF6, 0x17), ((SolidColorBrush)SelectionBorder(row2).BorderBrush).Color);
            Assert.Equal(new Thickness(2), SelectionBorder(row2).BorderThickness);
            Assert.Equal(textXBefore, text2.TranslatePoint(new Point(0, 0), row2).X, precision: 3);
            Assert.Equal(rowHeightBefore, row2.ActualHeight, precision: 3);

            page.GameRow_PreviewMouseRightButtonDown(
                row1, new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right));
            PumpMs(100);
            Assert.True(item1.IsSelected);
            Assert.False(item2.IsSelected);
            Assert.Equal(Color.FromRgb(0xA7, 0xF6, 0x17), ((SolidColorBrush)SelectionBorder(row1).BorderBrush).Color);
            Assert.Equal(Colors.Transparent, ((SolidColorBrush)SelectionBorder(row2).BorderBrush).Color);

            Assert.True(row2.Focus());
            PumpMs(100);
            Assert.True(item2.IsSelected);
            Assert.False(item1.IsSelected);
            Assert.Single(vm.Games.Items, i => i.IsSelected);

            Assert.Empty(h.SavedGames);
            Assert.Empty(h.Confirmations);
            Assert.Equal(writesBefore, h.Channel.SentWrites.Count);
            Assert.Equal(p1.Id, item1.PresetId);
            Assert.Null(item2.PresetId);
            window.Close();
        });
    }

    [Fact]
    public void GameSelection_DeleteSelectedGame_ClearsSelection_DeleteOtherKeepsSelected()
    {
        StaTestHost.Run(() =>
        {
            using UiHarness h = CreateVm(new VmOptions(
                [FullPreset("P1")],
                [Game("G1", @"C:\Games\g1.exe"), Game("G2", @"C:\Games\g2.exe"), Game("G3", @"C:\Games\g3.exe")],
                Connect: true));
            MainViewModel vm = h.Vm;
            var page = new SettingsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            PumpMs(250);
            int writesBefore = h.Channel!.SentWrites.Count;

            GameListItemViewModel g1 = vm.Games.Items.Single(i => i.Name == "G1");
            var row2 = Assert.IsType<Grid>(FindGameRowFor(page, "G2"));
            page.GameRow_PreviewMouseLeftButtonDown(
                row2, new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left));
            PumpMs(100);
            Assert.True(vm.Games.Items.Single(i => i.Name == "G2").IsSelected);

            // Deleting a different game keeps the selected game selected (same Id).
            vm.Games.DeleteGameCommand.Execute(g1);
            PumpMs(100);
            Assert.DoesNotContain(vm.Games.Items, i => i.Id == g1.Id);
            Assert.True(vm.Games.Items.Single(i => i.Name == "G2").IsSelected);
            Assert.Single(vm.Games.Items, i => i.IsSelected);

            // Deleting the selected game clears selection completely.
            vm.Games.DeleteGameCommand.Execute(vm.Games.Items.Single(i => i.Name == "G2"));
            PumpMs(100);
            Assert.DoesNotContain(vm.Games.Items, i => i.Name == "G2");
            Assert.DoesNotContain(vm.Games.Items, i => i.IsSelected);
            Assert.Single(vm.Games.Items);
            Assert.Equal(writesBefore, h.Channel.SentWrites.Count);
            window.Close();
        });
    }
}
