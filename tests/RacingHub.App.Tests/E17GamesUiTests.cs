using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FFBeast.Core.Session;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingHub.App.Views.Controls;

namespace RacingHub.App.Tests;

/// <summary>E17.2 games management state: add/edit/delete through the save
/// delegate, duplicate-path rejection, rollback on save failure, missing-EXE
/// flagging. Dialogs are faked through the provider seams; no device involved.</summary>
public sealed class E17GamesViewModelTests
{
    private sealed class Harness
    {
        public GamesViewModel Vm { get; private set; } = null!;
        public List<IReadOnlyList<GameEntry>> Saved { get; } = [];
        public bool SaveOk { get; set; } = true;
        public GameEditResult? EditResult { get; set; }
        public GameEditRequest? LastRequest { get; set; }
        public bool ConfirmResult { get; set; } = true;
        public string? PickResult { get; set; }
        public (string Title, string Message, string Confirm, string Cancel, bool Danger)? LastConfirm { get; set; }
        public Dictionary<Guid, string> PresetNames { get; } = [];
        public List<string> JournalKeys { get; } = [];

        public static Harness Create(params GameEntry[] initial)
        {
            var harness = new Harness();
            var loc = new LocalizationService("en");
            harness.Vm = new GamesViewModel(loc, initial, games =>
            {
                harness.Saved.Add([.. games]);
                return harness.SaveOk;
            })
            {
                EditDialogProvider = request =>
                {
                    harness.LastRequest = request;
                    return harness.EditResult;
                },
                ConfirmProvider = (title, message, confirm, cancel, danger) =>
                {
                    harness.LastConfirm = (title, message, confirm, cancel, danger);
                    return harness.ConfirmResult;
                },
                PresetNameResolver = id =>
                    harness.PresetNames.TryGetValue(id, out string? name) ? name : null,
                PickExeFileProvider = () => harness.PickResult,
                JournalProvider = (key, _) => harness.JournalKeys.Add(key),
            };
            harness.Vm.RefreshBindingTexts();
            return harness;
        }
    }

    private static GameEntry Game(string name, string path, Guid? presetId = null)
        => new() { Id = Guid.NewGuid(), Name = name, ExecutablePath = path, PresetId = presetId };

    [Fact]
    public void AddGame_Valid_SavesAndAppears_SameNamesAllowed()
    {
        Harness h = Harness.Create();
        h.EditResult = new GameEditResult("Assetto Corsa", @"C:\Games\ac\acs.exe");
        h.Vm.AddGameCommand.Execute(null);

        Assert.Single(h.Vm.Items);
        Assert.Equal("Assetto Corsa", h.Vm.Items[0].Name);
        Assert.Equal(@"C:\Games\ac\acs.exe", h.Vm.Items[0].ExecutablePath);
        Assert.Single(h.Saved);
        Assert.Contains("Diag_MsgGameAdded", h.JournalKeys);

        // Same display name with a different EXE is allowed.
        h.EditResult = new GameEditResult("Assetto Corsa", @"D:\Games\ac2\acs.exe");
        h.Vm.AddGameCommand.Execute(null);

        Assert.Equal(2, h.Vm.Items.Count);
        Assert.All(h.Vm.Items, item => Assert.Equal("Assetto Corsa", item.Name));
    }

    [Fact]
    public void GameOperations_SuccessClearsStatus_KeepsJournalAndErrors()
    {
        Harness h = Harness.Create(Game("One", @"C:\Games\one.exe"));
        h.EditResult = new GameEditResult("Two", @"C:\Games\two.exe");

        h.Vm.AddGameCommand.Execute(null);
        Assert.Equal(2, h.Vm.Items.Count);
        Assert.False(h.Vm.HasStatus);
        Assert.Equal(string.Empty, h.Vm.StatusText);
        Assert.Contains("Diag_MsgGameAdded", h.JournalKeys);

        // A failed save keeps the error and the row stays in edit mode...
        h.SaveOk = false;
        h.Vm.BeginEditGameCommand.Execute(h.Vm.Items[0]);
        h.Vm.Items[0].EditName = "Renamed";
        h.Vm.Items[0].EditPath = @"D:\Games\renamed.exe";
        h.Vm.SaveEditGameCommand.Execute(h.Vm.Items[0]);
        Assert.Equal("error", h.Vm.StatusKind);
        Assert.True(h.Vm.HasStatus);
        Assert.Equal("Failed to save the games list.", h.Vm.StatusText);
        Assert.True(h.Vm.Items[0].IsEditing);

        // ...a successful edit clears the notification (the list shows the new
        // name directly) and keeps the diagnostic journal.
        h.SaveOk = true;
        h.Vm.SaveEditGameCommand.Execute(h.Vm.Items[0]);
        Assert.False(h.Vm.Items[0].IsEditing);
        Assert.False(h.Vm.HasStatus);
        Assert.Equal(string.Empty, h.Vm.StatusText);
        Assert.Contains("Diag_MsgGameEdited", h.JournalKeys);

        // Deleting also leaves no text notification; the confirmation dialog
        // provider is still used.
        Guid removedId = h.Vm.Items[0].Id;
        h.Vm.DeleteGameCommand.Execute(h.Vm.Items[0]);
        Assert.DoesNotContain(h.Vm.Items, item => item.Id == removedId);
        Assert.False(h.Vm.HasStatus);
        Assert.Contains("Diag_MsgGameRemoved", h.JournalKeys);
    }

    [Fact]
    public void AddGame_DuplicatePath_ValidatorRejectsAndBypassRejected()
    {
        Harness h = Harness.Create(Game("One", @"C:\Games\ac.exe"));

        h.EditResult = new GameEditResult("Two", @"c:\GAMES\AC.EXE");
        h.Vm.AddGameCommand.Execute(null);

        // The dialog validator rejects the duplicate (case-insensitive normalized path).
        Assert.NotNull(h.LastRequest);
        Assert.False(h.LastRequest!.PathValidator(@"C:\Games\ac.exe"));
        Assert.False(h.LastRequest.PathValidator(@"c:\games\AC.EXE"));
        Assert.True(h.LastRequest.PathValidator(@"C:\Games\other.exe"));

        // Even if a dialog bypassed validation, the commit is rejected pre-save.
        Assert.Single(h.Vm.Items);
        Assert.Empty(h.Saved);
        Assert.Equal("error", h.Vm.StatusKind);
    }

    [Fact]
    public void AddGame_SaveFails_RollsBackItemsAndShowsError()
    {
        Harness h = Harness.Create();
        h.SaveOk = false;
        h.EditResult = new GameEditResult("AC", @"C:\Games\ac.exe");

        h.Vm.AddGameCommand.Execute(null);

        Assert.Empty(h.Vm.Items);
        Assert.Equal("error", h.Vm.StatusKind);
        Assert.Equal("Failed to save the games list.", h.Vm.StatusText);
        Assert.Contains("Diag_MsgGameSaveFailed", h.JournalKeys);
    }

    [Fact]
    public void EditGame_InlineSave_ChangesNameAndPath_PreservesBinding()
    {
        Guid presetId = Guid.NewGuid();
        Harness h = Harness.Create(Game("Old", @"C:\Games\old.exe", presetId));
        h.PresetNames[presetId] = "My Preset";
        h.Vm.RefreshBindingTexts();

        GameListItemViewModel item = h.Vm.Items[0];
        h.Vm.BeginEditGameCommand.Execute(item);
        Assert.True(item.IsEditing);
        Assert.Equal("Old", item.EditName);
        Assert.Equal(@"C:\Games\old.exe", item.EditPath);

        item.EditName = "New";
        item.EditPath = @"D:\Games\new.exe";
        Assert.True(item.CanSaveEdit);
        h.Vm.SaveEditGameCommand.Execute(item);

        GameListItemViewModel saved = h.Vm.Items[0];
        Assert.False(saved.IsEditing);
        Assert.Equal("New", saved.Name);
        Assert.Equal(@"D:\Games\new.exe", saved.ExecutablePath);
        Assert.Equal(presetId, saved.PresetId);
        Assert.Contains("My Preset", saved.StateText, StringComparison.Ordinal);
        Assert.Single(h.Saved);
    }

    [Fact]
    public void EditGame_Cancel_RestoresWithoutSave()
    {
        Harness h = Harness.Create(Game("One", @"C:\Games\a.exe"));
        GameListItemViewModel item = h.Vm.Items[0];

        h.Vm.BeginEditGameCommand.Execute(item);
        item.EditName = "Changed";
        item.EditPath = @"D:\Games\changed.exe";
        h.Vm.CancelEditGameCommand.Execute(item);

        Assert.False(item.IsEditing);
        Assert.Equal("One", item.Name);
        Assert.Equal(@"C:\Games\a.exe", item.ExecutablePath);
        Assert.Empty(h.Saved);
    }

    [Fact]
    public void EditGame_DuplicatePath_CannotSave()
    {
        Harness h = Harness.Create(
            Game("One", @"C:\Games\a.exe"),
            Game("Two", @"C:\Games\b.exe"));
        GameListItemViewModel item = h.Vm.Items[1];

        h.Vm.BeginEditGameCommand.Execute(item);
        item.EditPath = @"c:\GAMES\A.EXE";

        Assert.False(item.CanSaveEdit);
        Assert.Equal("This file is already added.", item.EditErrorText);
        h.Vm.SaveEditGameCommand.Execute(item);
        Assert.Equal(2, h.Vm.Items.Count);
        Assert.Empty(h.Saved);
    }

    [Fact]
    public void EditGame_SaveFails_StaysInEditModeWithTypedValues()
    {
        Harness h = Harness.Create(Game("One", @"C:\Games\a.exe"));
        h.SaveOk = false;
        GameListItemViewModel item = h.Vm.Items[0];

        h.Vm.BeginEditGameCommand.Execute(item);
        item.EditName = "Edited";
        h.Vm.SaveEditGameCommand.Execute(item);

        Assert.True(item.IsEditing);
        Assert.Equal("Edited", item.EditName);
        Assert.Equal("One", item.Name);
        Assert.Equal("error", h.Vm.StatusKind);
        Assert.Single(h.Saved);
    }

    [Fact]
    public void EditGame_Browse_PickerSetsPath()
    {
        Harness h = Harness.Create(Game("One", @"C:\Games\a.exe"));
        h.PickResult = @"D:\Games\picked.exe";
        GameListItemViewModel item = h.Vm.Items[0];

        h.Vm.BeginEditGameCommand.Execute(item);
        h.Vm.BrowseEditGameCommand.Execute(item);

        Assert.Equal(@"D:\Games\picked.exe", item.EditPath);
        Assert.True(item.CanSaveEdit);
    }

    [Fact]
    public void LanguageSwitch_RefreshesItemTexts_NoPresetBugRegression()
    {
        var loc = new LocalizationService("en");
        var vm = new GamesViewModel(loc, [Game("AC", @"C:\Games\ac.exe")], _ => true);
        Assert.Contains("No preset", vm.Items[0].StateText, StringComparison.Ordinal);

        loc.SetLanguage("ru");

        Assert.Contains("Без пресета", vm.Items[0].StateText, StringComparison.Ordinal);
        loc.SetLanguage("en");
    }

    [Fact]
    public void DeleteGame_Confirmed_RemovesAndSaves()
    {
        Harness h = Harness.Create(Game("One", @"C:\Games\a.exe"), Game("Two", @"C:\Games\b.exe"));

        h.Vm.DeleteGameCommand.Execute(h.Vm.Items[0]);

        Assert.Single(h.Vm.Items);
        Assert.Equal("Two", h.Vm.Items[0].Name);
        Assert.Single(h.Saved);
        Assert.True(h.LastConfirm!.Value.Danger);
    }

    [Fact]
    public void DeleteGame_Cancelled_KeepsEntry()
    {
        Harness h = Harness.Create(Game("One", @"C:\Games\a.exe"));
        h.ConfirmResult = false;

        h.Vm.DeleteGameCommand.Execute(h.Vm.Items[0]);

        Assert.Single(h.Vm.Items);
        Assert.Empty(h.Saved);
    }

    [Fact]
    public void DeleteGame_Bound_ConfirmationNamesThePreset()
    {
        Guid presetId = Guid.NewGuid();
        Harness h = Harness.Create(Game("AC", @"C:\Games\ac.exe", presetId));
        h.PresetNames[presetId] = "GT3 Setup";

        h.Vm.DeleteGameCommand.Execute(h.Vm.Items[0]);

        Assert.NotNull(h.LastConfirm);
        Assert.Contains("GT3 Setup", h.LastConfirm!.Value.Message, StringComparison.Ordinal);
        Assert.Contains("AC", h.LastConfirm.Value.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingExe_FlaggedAtRuntime_EntryPreserved()
    {
        string dir = Path.Combine(Path.GetTempPath(), "racinghub-e17-missing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string exePath = Path.Combine(dir, "game.exe");
        try
        {
            File.WriteAllText(exePath, string.Empty);
            Harness h = Harness.Create(Game("Temp", exePath));
            Assert.False(h.Vm.Items[0].IsMissing);

            File.Delete(exePath);
            h.Vm.RefreshFilePresence();

            Assert.True(h.Vm.Items[0].IsMissing);
            Assert.Single(h.Vm.Items);
            Assert.Contains("File not found", h.Vm.Items[0].StateText, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void StateText_DanglingPreset_ShowsNotFound()
    {
        Harness h = Harness.Create(Game("AC", @"C:\Games\ac.exe", Guid.NewGuid()));

        Assert.Contains("Preset not found", h.Vm.Items[0].StateText, StringComparison.Ordinal);
    }

    [Fact]
    public void StateText_Unbound_ShowsNoPreset()
    {
        Harness h = Harness.Create(Game("AC", @"C:\Games\ac.exe"));

        // The path does not exist on this machine, so the missing marker may
        // prefix the binding state; the unbound part is what matters here.
        Assert.Contains("No preset", h.Vm.Items[0].StateText, StringComparison.Ordinal);
    }
}

/// <summary>E17.2 STA rendering: Settings page games block and dialogs at
/// 1280x720 / 1920x1080 (screenshots to %TEMP%), dialog validation, and
/// games operations through MainViewModel with zero device writes.</summary>
[Collection("WpfSta")]
public sealed class E17GamesUiTests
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

    private static T? Find<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match)
        {
            return match;
        }

        foreach (DependencyObject child in Children(parent))
        {
            if (Find<T>(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static ToggleField? FindToggle(DependencyObject parent, string label)
    {
        if (parent is ToggleField toggle && toggle.LabelText == label)
        {
            return toggle;
        }

        foreach (DependencyObject child in Children(parent))
        {
            if (FindToggle(child, label) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static string Render(Window window, string tag)
    {
        window.Measure(new Size(window.Width, window.Height));
        window.Arrange(new Rect(0, 0, window.Width, window.Height));
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap(
            (int)window.Width, (int)window.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        string path = Path.Combine(Path.GetTempPath(), $"racinghub-e17-{tag}.png");
        using var stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
        return path;
    }

    private static MainViewModel CreateVm(
        IReadOnlyList<GameEntry> games,
        Func<IReadOnlyList<GameEntry>, bool>? saveGames = null,
        FFBeastSession? session = null)
    {
        var loc = new LocalizationService("en");
        var initial = new AppSettings { Language = "en", Games = [.. games] };
        return TestVms.Create(
            loc, "settings", _ => { }, _ => { },
            session, 15.0, _ => { },
            initialAppSettings: initial,
            saveGames: saveGames);
    }

    [Fact]
    public void SettingsPage_ThreeColumns_LanguageComboAndToggle_RendersSizes()
    {
        StaTestHost.Run(() =>
        {
            var vm = CreateVm(
            [
                new GameEntry { Id = Guid.NewGuid(), Name = "Assetto Corsa", ExecutablePath = @"C:\Games\ac\acs.exe" },
                new GameEntry { Id = Guid.NewGuid(), Name = "Le Mans Ultimate", ExecutablePath = @"C:\Games\lmu\LeMansUltimate.exe" },
            ]);

            foreach ((double w, double h, string tag) in new[] { (1280d, 720d, "settings-1280x720"), (1500d, 850d, "settings-1500x850"), (1920d, 1080d, "settings-1920x1080") })
            {
                vm.WindowWidth = w;
                vm.WindowHeight = h;
                var page = new SettingsPage { DataContext = vm };
                var window = new Window
                {
                    Width = w,
                    Height = h,
                    Content = page,
                    Background = System.Windows.Media.Brushes.Black,
                };
                window.Show();
                PumpMs(300);

                var combo = (ComboBox)page.FindName("LanguageCombo");
                Assert.NotNull(combo);
                Assert.Equal(1, combo.SelectedIndex); // en VM
                ToggleField toggle = FindToggle(page, "Auto-apply presets")
                    ?? throw new InvalidOperationException("auto-apply presets toggle not found");
                Assert.True(toggle.IsEnabled); // E18.2: toggle activated
                Assert.Equal("Auto-apply presets", toggle.LabelText);

                string png = Render(window, tag);
                Assert.True(File.Exists(png), png);
                window.Close();
            }

            vm.Games.Items.Clear();
        });
    }

    [Fact]
    public void SettingsPage_AutoApplyPresets_RenamedWithPersistentHint_PinnedBottom_RuEn()
    {
        StaTestHost.Run(() =>
        {
            List<GameEntry> games = [.. Enumerable.Range(0, 8).Select(i => new GameEntry
            {
                Id = Guid.NewGuid(),
                Name = $"Game {i + 1}",
                ExecutablePath = $@"C:\Games\g{i + 1}\game.exe",
            })];

            foreach (string language in new[] { "ru", "en" })
            {
                foreach ((double w, double h, string tag) in new[] { (1280d, 720d, "1280x720"), (1920d, 1080d, "1920x1080") })
                {
                    var loc = new LocalizationService(language);
                    var initial = new AppSettings { Language = language, Games = [.. games] };
                    var vm = TestVms.Create(
                        loc, "settings", _ => { }, _ => { },
                        null, 15.0, _ => { },
                        initialAppSettings: initial);
                    vm.WindowWidth = w;
                    vm.WindowHeight = h;

                    var page = new SettingsPage { DataContext = vm };
                    var window = new Window { Width = w, Height = h, Content = page };
                    window.Show();
                    PumpMs(300);

                    ToggleField toggle = (ToggleField)page.FindName("AutoProfilesToggle")!;
                    var hint = (TextBlock)page.FindName("AutoProfilesHintText")!;
                    Assert.NotNull(toggle);
                    Assert.NotNull(hint);
                    Assert.Equal(
                        language == "ru" ? "Автоприменение пресетов" : "Auto-apply presets",
                        toggle.LabelText);
                    Assert.Equal(
                        language == "ru"
                            ? "Применять привязанный пресет при запуске игры."
                            : "Apply the linked preset when a game starts.",
                        hint.Text);
                    Assert.True(toggle.IsEnabled); // E18.2: toggle activated
                    Assert.False(vm.Settings.AutoApplyProfiles);
                    Assert.Equal(Visibility.Visible, hint.Visibility);
                    Assert.True(hint.IsVisible);
                    Assert.Equal(TextWrapping.Wrap, hint.TextWrapping);
                    Assert.Equal(
                        Color.FromRgb(0xAA, 0xB9, 0xC0),
                        ((SolidColorBrush)hint.Foreground).Color);

                    Rect toggleRect = Bounds(toggle, page);
                    Rect hintRect = Bounds(hint, page);
                    Assert.True(hintRect.Top >= toggleRect.Bottom - 1,
                        $"hint overlaps toggle at {w}x{h} ({language})");
                    Assert.True(hintRect.Left >= 0 && hintRect.Right <= w - 1,
                        $"hint overflows horizontally at {w}x{h} ({language})");
                    Assert.True(hintRect.Bottom <= h - 1,
                        $"hint overflows bottom at {w}x{h} ({language})");

                    // Only the games list scrolls; toggle + hint are pinned below it.
                    FrameworkElement row = FindAll<FrameworkElement>(page).First(fe =>
                        fe.ContextMenu is not null && fe.DataContext is GameListItemViewModel);
                    ScrollViewer listScroll = FindAncestor<ScrollViewer>(row)
                        ?? throw new InvalidOperationException("games list ScrollViewer not found");
                    Assert.Equal(ScrollBarVisibility.Auto, listScroll.VerticalScrollBarVisibility);
                    Rect scrollRect = Bounds(listScroll, page);
                    Assert.True(scrollRect.Bottom <= toggleRect.Top + 1,
                        $"games list overlaps fixed bottom block at {w}x{h} ({language})");
                    Assert.Null(FindAncestor<ScrollViewer>(toggle));
                    Assert.Null(FindAncestor<ScrollViewer>(hint));

                    string png = Render(window, $"settings-auto-{language}-{tag}");
                    Assert.True(File.Exists(png), png);
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public void SettingsPage_LanguageCombo_SwitchesLanguage()
    {
        StaTestHost.Run(() =>
        {
            var vm = CreateVm(
            [
                new GameEntry { Id = Guid.NewGuid(), Name = "Assetto Corsa", ExecutablePath = @"C:\Games\ac\acs.exe" },
            ]);
            var page = new SettingsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            PumpMs(300);

            var combo = (ComboBox)page.FindName("LanguageCombo");
            Assert.Equal(1, combo.SelectedIndex); // English (en VM)
            Assert.Contains("No preset", vm.Games.Items[0].StateText, StringComparison.Ordinal);

            combo.SelectedIndex = 0; // Русский
            PumpMs(300);

            Assert.True(vm.IsRussian);
            Assert.Contains("Без пресета", vm.Games.Items[0].StateText, StringComparison.Ordinal);
            window.Close();
        });
    }

    [Fact]
    public void SettingsPage_GameRowContextMenu_EditAndDeleteWired()
    {
        StaTestHost.Run(() =>
        {
            var vm = CreateVm(
            [
                new GameEntry { Id = Guid.NewGuid(), Name = "Assetto Corsa", ExecutablePath = @"C:\Games\ac\acs.exe" },
            ]);
            vm.ConfirmationDialogOverride = (_, _, _, _) => true;

            var page = new SettingsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            PumpMs(300);

            FrameworkElement row = FindGameRow(page);
            Assert.NotNull(row.ContextMenu);
            Assert.True(row.Tag is GamesViewModel, $"row Tag unexpected: {row.Tag}");

            // WPF raises ContextMenuOpening before showing the menu; programmatic
            // IsOpen alone does not raise it, so invoke the handler as WPF would.
            page.GameRow_ContextMenuOpening(row, null!);
            row.ContextMenu!.IsOpen = true;
            PumpMs(200);

            MenuItem[] items = row.ContextMenu.Items.OfType<MenuItem>().ToArray();
            Assert.Equal(5, items.Length);
            Assert.IsType<Separator>(row.ContextMenu.Items[3]);
            Assert.Equal("Choose preset", items[0].Header?.ToString());
            Assert.Equal("Unbind", items[1].Header?.ToString());
            Assert.Equal("Power Limit permission", items[2].Header?.ToString());
            Assert.False(items[2].IsEnabled); // no bound preset yet
            Assert.Equal("Edit", items[3].Header?.ToString());
            Assert.Equal("Delete", items[4].Header?.ToString());

            // «Изменить» opens the inline editor for the row.
            items[3].Command?.Execute(items[3].CommandParameter);
            Assert.True(vm.Games.Items[0].IsEditing);
            vm.Games.CancelEditGameCommand.Execute(vm.Games.Items[0]);
            Assert.False(vm.Games.Items[0].IsEditing);

            // RU: headers follow the interface language on opening.
            row.ContextMenu.IsOpen = false;
            vm.SetLanguageCommand.Execute("ru");
            PumpMs(200);
            page.GameRow_ContextMenuOpening(row, null!);
            PumpMs(100);
            Assert.Equal("Выбрать пресет", items[0].Header?.ToString());
            Assert.Equal("Снять привязку", items[1].Header?.ToString());
            Assert.Equal("Разрешение Power Limit", items[2].Header?.ToString());
            Assert.Equal("Изменить", items[3].Header?.ToString());
            Assert.Equal("Удалить", items[4].Header?.ToString());

            // «Удалить» goes through the shared confirmation and removes the game.
            items[4].Command?.Execute(items[4].CommandParameter);
            PumpMs(100);
            row.ContextMenu.IsOpen = false;
            Assert.Empty(vm.Games.Items);
            window.Close();
        });
    }

    [Fact]
    public void SettingsPage_GamesStatusText_CollapsesWithoutSuccess_AndShowsErrors()
    {
        StaTestHost.Run(() =>
        {
            bool saveOk = false;
            var vm = CreateVm(
            [
                new GameEntry { Id = Guid.NewGuid(), Name = "Assetto Corsa", ExecutablePath = @"C:\Games\ac\acs.exe" },
            ],
            saveGames: _ => saveOk);
            vm.GameEditDialogOverride = _ => new GameEditResult("New Game", @"C:\Games\new\new.exe");

            var page = new SettingsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            PumpMs(300);

            var status = (TextBlock)page.FindName("GamesStatusText")!;
            Assert.False(vm.Games.HasStatus);
            Assert.Equal(Visibility.Collapsed, status.Visibility);

            // Failed save: error stays visible.
            vm.Games.AddGameCommand.Execute(null);
            PumpMs(100);
            Assert.Equal("error", vm.Games.StatusKind);
            Assert.True(vm.Games.HasStatus);
            Assert.Equal(Visibility.Visible, status.Visibility);
            Assert.Contains("Failed to save", status.Text, StringComparison.OrdinalIgnoreCase);

            // Successful add: no text notification, the list shows the new row.
            saveOk = true;
            vm.Games.AddGameCommand.Execute(null);
            PumpMs(100);
            Assert.Equal(2, vm.Games.Items.Count);
            Assert.False(vm.Games.HasStatus);
            Assert.Equal(string.Empty, vm.Games.StatusText);
            Assert.Equal(Visibility.Collapsed, status.Visibility);
            window.Close();
        });
    }

    [Fact]
    public void SettingsPage_GameRowContextMenu_UsesCustomDarkTemplate_NoWhiteStripe()
    {
        StaTestHost.Run(() =>
        {
            var vm = CreateVm(
            [
                new GameEntry { Id = Guid.NewGuid(), Name = "Assetto Corsa", ExecutablePath = @"C:\Games\ac\acs.exe" },
            ]);

            var page = new SettingsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            PumpMs(300);

            FrameworkElement row = FindGameRow(page);
            page.GameRow_ContextMenuOpening(row, null!);
            ContextMenu menu = row.ContextMenu!;
            menu.IsOpen = true;
            PumpMs(200);

            // Custom ContextMenu template (named Scroll/Bd), not the default theme
            // template whose Aero decoration produced the light vertical stripe.
            Assert.Contains(FindAll<ScrollViewer>(menu), viewer => viewer.Name == "Scroll");
            Assert.Contains(FindAll<Border>(menu), border => border.Name == "Bd");

            // Custom MenuItem template (Border "Bd" + arrow Path) and no legacy
            // light-grey/white decor fills anywhere in the menu.
            Assert.Contains(FindAll<MenuItem>(menu), item =>
                FindAll<Border>(item).Any(border => border.Name == "Bd")
                && FindAll<System.Windows.Shapes.Path>(item).Any(path => path.Name == "Arrow"));

            Color[] forbidden = [Color.FromRgb(0xF1, 0xF1, 0xF1), Color.FromRgb(0xE2, 0xE3, 0xE3), Colors.White];
            foreach (DependencyObject element in FindAll<DependencyObject>(menu))
            {
                Color? fill = FillColor(element);
                if (fill is { } color && forbidden.Contains(color))
                {
                    Assert.Fail($"legacy menu stripe fill {color} on {element.GetType().Name}");
                }
            }

            window.Close();
        });
    }

    [Fact]
    public void SettingsPage_ControllerNameTwoLines_LongNameTooltips()
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService("en");
            var initial = new AppSettings
            {
                Language = "en",
                WheelCenterControllerDeviceId = "device-1",
                WheelCenterControllerButton = 16,
            };
            var vm = TestVms.Create(
                loc, "settings", _ => { }, _ => { },
                null, 15.0, _ => { },
                initialAppSettings: initial);
            vm.Settings.SetWheelCenterControllerDeviceName("device-1", "Fanatec ClubSport Racing Wheel V2 Pro");

            var page = new SettingsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            PumpMs(300);

            Assert.Equal("17", ((TextBlock)page.FindName("ControllerButtonValueText")!).Text);
            var nameBlock = (TextBlock)page.FindName("ControllerDeviceNameText")!;
            Assert.Equal("Fanatec ClubSport Racing Wheel V2 Pro", nameBlock.Text);
            Assert.Equal("Fanatec ClubSport Racing Wheel V2 Pro", nameBlock.ToolTip?.ToString());

            string png = Render(window, "settings-controller-two-lines");
            Assert.True(File.Exists(png), png);
            window.Close();
        });
    }

    private static FrameworkElement FindGameRow(DependencyObject parent)
    {
        if (parent is FrameworkElement { ContextMenu: not null } fe)
        {
            return fe;
        }

        foreach (DependencyObject child in Children(parent))
        {
            try
            {
                return FindGameRow(child);
            }
            catch (InvalidOperationException)
            {
                // keep searching sibling subtrees
            }
        }

        throw new InvalidOperationException("game row with context menu not found");
    }

    [Fact]
    public void SettingsPage_LongControllerAndGameNames_RendersSizesAndLanguages()
    {
        StaTestHost.Run(() =>
        {
            var games = new List<GameEntry>
            {
                new() { Id = Guid.NewGuid(), Name = "Assetto Corsa Competizione", ExecutablePath = @"C:\Games\acc\acc.exe" },
                new() { Id = Guid.NewGuid(), Name = "A very long racing game title that must ellipsize in the narrow column", ExecutablePath = @"C:\Program Files\Long Name\Some Game\game.exe" },
                new() { Id = Guid.NewGuid(), Name = "Missing Exe Game", ExecutablePath = @"C:\Games\nope\missing.exe" },
            };
            const string controllerName = "Fanatec ClubSport Racing Wheel V2 Pro";

            foreach (string language in new[] { "ru", "en" })
            {
                foreach ((double w, double h, string tag) in new[] { (1280d, 720d, "1280x720"), (1500d, 850d, "1500x850"), (1920d, 1080d, "1920x1080") })
                {
                    var loc = new LocalizationService(language);
                    var initial = new AppSettings
                    {
                        Language = language,
                        Games = [.. games],
                        WheelCenterControllerDeviceId = "device-1",
                        WheelCenterControllerButton = 16,
                    };
                    var vm = TestVms.Create(
                        loc, "settings", _ => { }, _ => { },
                        null, 15.0, _ => { },
                        initialAppSettings: initial);
                    vm.Settings.SetWheelCenterControllerDeviceName("device-1", controllerName);
                    vm.WindowWidth = w;
                    vm.WindowHeight = h;

                    var page = new SettingsPage { DataContext = vm };
                    var window = new Window { Width = w, Height = h, Content = page };
                    window.Show();
                    PumpMs(300);

                    Assert.Equal(controllerName, ((TextBlock)page.FindName("ControllerDeviceNameText")!).Text);
                    Assert.Equal("17", ((TextBlock)page.FindName("ControllerButtonValueText")!).Text);

                    string png = Render(window, $"settings-long-{language}-{tag}");
                    Assert.True(File.Exists(png), png);
                    window.Close();
                }
            }
        });
    }

    [Fact]
    public void SettingsPage_LongNames_ControllerTextAndAddButton_DoNotOverlap_AtTargetSizes()
    {
        StaTestHost.Run(() =>
        {
            var games = new List<GameEntry>
            {
                new() { Id = Guid.NewGuid(), Name = "A very long racing game title that must ellipsize in the narrow column", ExecutablePath = @"C:\Program Files\Long Name\Some Game\game.exe" },
            };
            const string controllerName = "Fanatec ClubSport Racing Wheel V2 Pro";

            foreach (string language in new[] { "ru", "en" })
            {
                foreach ((double w, double h, string tag) in new[] { (1280d, 720d, "1280x720"), (1500d, 850d, "1500x850"), (1920d, 1080d, "1920x1080") })
                {
                    var loc = new LocalizationService(language);
                    var initial = new AppSettings
                    {
                        Language = language,
                        Games = [.. games],
                        WheelCenterControllerDeviceId = "device-1",
                        WheelCenterControllerButton = 16,
                    };
                    var vm = TestVms.Create(
                        loc, "settings", _ => { }, _ => { },
                        null, 15.0, _ => { },
                        initialAppSettings: initial);
                    vm.Settings.SetWheelCenterControllerDeviceName("device-1", controllerName);
                    vm.WindowWidth = w;
                    vm.WindowHeight = h;

                    var page = new SettingsPage { DataContext = vm };
                    var window = new Window { Width = w, Height = h, Content = page };
                    window.Show();
                    PumpMs(300);

                    var nameText = (TextBlock)page.FindName("ControllerDeviceNameText")!;
                    var textPanel = (StackPanel)nameText.Parent!;
                    var controllerGrid = (Grid)((Grid)textPanel.Parent!).Parent!;
                    Button assign = controllerGrid.Children.OfType<Button>().First(b => Grid.GetColumn(b) == 1);

                    Rect textRect = Bounds(textPanel, page);
                    Rect buttonRect = Bounds(assign, page);
                    Assert.True(textRect.Right <= buttonRect.Left + 0.5,
                        $"controller text overlaps «Назначить» at {w}x{h} ({language}): text right={textRect.Right}, button left={buttonRect.Left}");
                    Assert.True(buttonRect.Right <= w - 1,
                        $"«Назначить» overflows the window at {w}x{h} ({language})");

                    string addName = language == "ru" ? "+ Добавить игру" : "+ Add game";
                    FrameworkElement addElement = FindByAutomationName(page, addName)
                        ?? throw new InvalidOperationException($"add-game button not found ({addName})");
                    Button add = (Button)addElement;
                    Rect addRect = Bounds(add, page);
                    Assert.True(addRect.Right <= w - 1,
                        $"+ Добавить игру overflows the window at {w}x{h} ({language})");

                    // Text must be inset inside the button (Padding is bound in the
                    // template; previously it was ignored and text touched the edges).
                    string assignName = language == "ru" ? "Назначить" : "Assign";
                    foreach (Button namedAssign in FindAll<Button>(page).Where(button => AutomationProperties.GetName(button) == assignName))
                    {
                        TextBlock text = Find<TextBlock>(namedAssign)!;
                        Rect buttonBounds = Bounds(namedAssign, page);
                        Rect textBounds = Bounds(text, page);
                        Assert.True(textBounds.Left - buttonBounds.Left >= 12,
                            $"«Назначить» text touches the left edge at {w}x{h} ({language}): gap={textBounds.Left - buttonBounds.Left:0}");
                        Assert.True(buttonBounds.Right - textBounds.Right >= 12,
                            $"«Назначить» text touches the right edge at {w}x{h} ({language}): gap={buttonBounds.Right - textBounds.Right:0}");
                    }

                    TextBlock addText = Find<TextBlock>(add)!;
                    Rect addTextRect = Bounds(addText, page);
                    Assert.True(addTextRect.Left - addRect.Left >= 16,
                        $"+ Добавить игру text touches the left edge at {w}x{h} ({language}): gap={addTextRect.Left - addRect.Left:0}");
                    Assert.True(addRect.Right - addTextRect.Right >= 16,
                        $"+ Добавить игру text touches the right edge at {w}x{h} ({language}): gap={addRect.Right - addTextRect.Right:0}");

                    // Resize and re-check: no overlap, no overflow.
                    vm.WindowWidth = w + 240;
                    vm.WindowHeight = h + 120;
                    window.Width = w + 240;
                    window.Height = h + 120;
                    PumpMs(250);

                    textRect = Bounds(textPanel, page);
                    buttonRect = Bounds(assign, page);
                    Assert.True(textRect.Right <= buttonRect.Left + 0.5,
                        $"controller text overlaps «Назначить» after resize ({language})");
                    Assert.True(buttonRect.Right <= window.Width - 1,
                        $"«Назначить» overflows the window after resize ({language})");

                    window.Close();
                }
            }
        });
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match)
            {
                return match;
            }

            source = VisualTreeHelper.GetParent(source);
        }

        return null;
    }

    private static Rect Bounds(FrameworkElement element, FrameworkElement reference)
    {
        GeneralTransform transform = element.TransformToAncestor(reference);
        return transform.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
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

    private static Color? FillColor(DependencyObject element)
    {
        if (element.GetType().GetProperty("Background")?.GetValue(element) is Brush background)
        {
            return background is SolidColorBrush solid ? solid.Color : null;
        }

        return element.GetType().GetProperty("Fill")?.GetValue(element) is SolidColorBrush fill ? fill.Color : null;
    }

    private static FrameworkElement? FindByAutomationName(DependencyObject parent, string name)
    {
        if (parent is FrameworkElement element && AutomationProperties.GetName(element) == name)
        {
            return element;
        }

        foreach (DependencyObject child in Children(parent))
        {
            if (FindByAutomationName(child, name) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    [Fact]
    public void SettingsPage_InlineEdit_Renders()
    {
        StaTestHost.Run(() =>
        {
            var vm = CreateVm(
            [
                new GameEntry { Id = Guid.NewGuid(), Name = "Assetto Corsa", ExecutablePath = @"C:\Games\ac\acs.exe" },
                new GameEntry { Id = Guid.NewGuid(), Name = "Le Mans Ultimate", ExecutablePath = @"C:\Games\lmu\LeMansUltimate.exe" },
            ]);
            vm.Games.BeginEditGameCommand.Execute(vm.Games.Items[1]);

            vm.WindowWidth = 1280;
            vm.WindowHeight = 720;
            var page = new SettingsPage { DataContext = vm };
            var window = new Window { Width = 1280, Height = 720, Content = page };
            window.Show();
            PumpMs(300);

            Assert.True(vm.Games.Items[1].IsEditing);
            string png = Render(window, "settings-inline-edit");
            Assert.True(File.Exists(png), png);
            window.Close();
        });
    }

    [Fact]
    public void GameEditDialog_ValidationAndBrowse()
    {
        StaTestHost.Run(() =>
        {
            string picked = @"C:\Games\ac\acs.exe";
            var dialog = new GameEditDialog(
                "Add game", "Game name", string.Empty,
                "EXE file path", string.Empty,
                "Save", "Cancel", "Browse…",
                "bad name", "bad path", "duplicate path",
                _ => true,
                normalized => !normalized.Equals(@"C:\Games\taken.exe", StringComparison.OrdinalIgnoreCase),
                () => picked);
            // Shown modally (as in production): interactions run from a posted
            // callback while ShowDialog pumps; all validation is synchronous.
            // Callback failures are captured and rethrown so they cannot hang.
            Exception? callbackError = null;
            Dispatcher.CurrentDispatcher.BeginInvoke(() =>
            {
                try
                {
                    var nameBox = (TextBox)dialog.FindName("NameBox");
                    var pathBox = (TextBox)dialog.FindName("PathBox");
                    var apply = (Button)dialog.FindName("ApplyButton");
                    var browse = (Button)dialog.FindName("BrowseButton");
                    var error = (TextBlock)dialog.FindName("ErrorText");

                    Assert.False(apply.IsEnabled);

                    nameBox.Text = "Assetto Corsa";
                    pathBox.Text = @"C:\Games\taken.exe";
                    Assert.False(apply.IsEnabled);
                    Assert.Equal("duplicate path", error.Text);

                    browse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(picked, pathBox.Text);
                    Assert.True(apply.IsEnabled);

                    nameBox.Text = "  ";
                    Assert.False(apply.IsEnabled);
                    Assert.Equal("bad name", error.Text);

                    nameBox.Text = "Assetto Corsa";
                    Assert.True(apply.IsEnabled);
                    apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch (Exception ex)
                {
                    callbackError = ex;
                }
                finally
                {
                    if (!dialog.DialogResult.HasValue)
                    {
                        dialog.Close();
                    }
                }
            });
            bool? dialogResult = dialog.ShowDialog();
            if (callbackError is not null)
            {
                throw callbackError;
            }

            Assert.True(dialogResult);
            Assert.Equal("Assetto Corsa", dialog.EnteredName);
            Assert.Equal(picked, dialog.EnteredPath);
        });
    }

    [Fact]
    public void MainViewModel_AddGameOffline_NoDeviceWrites()
    {
        StaTestHost.Run(() =>
        {
            var channel = new FakeHidChannel(registered: true);
            using var session = new FFBeastSession(new FakeHidTransport(channel));
            var saved = new List<IReadOnlyList<GameEntry>>();
            var vm = CreateVm([], games => { saved.Add([.. games]); return true; }, session);
            vm.GameEditDialogOverride = _ => new GameEditResult("Offline Game", @"C:\Games\offline.exe");

            vm.Games.AddGameCommand.Execute(null);

            Assert.Single(vm.Games.Items);
            Assert.Single(saved);
            Assert.Empty(channel.SentWrites);
            Assert.Empty(channel.GenericCommands);
            Assert.Equal(0, channel.SaveCount);
        });
    }
}
