using System.IO;
using System.Windows;
using System.Windows.Controls;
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

    private static void RunOnSta(bool registered, IReadOnlyList<DevicePreset> seedPresets, Action<Harness> body)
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
                var loc = new LocalizationService("en");
                var vm = new MainViewModel(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { }, presetStore: store);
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
            Assert.Equal("Differing parameters: 0", h.Vm.Presets.DifferingText);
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

                h.Vm.ApplyPresetCommand.Execute(null);
                PumpUntil(() => h.Channel.SentWrites.Count == 2, "partial writes sent");
                PumpMs(1200);

                Assert.Contains("Partially applied: 1 of 3", h.Vm.Presets.StatusText);
                Assert.Equal(60, h.Channel.Visible[(FieldId.TotalEffectStrength, 0)]);
                Assert.Equal(2, h.Channel.Visible[(FieldId.StaticDampeningStrength, 0)]);
                Assert.Equal(50, h.Channel.Visible[(FieldId.PowerLimit, 0)]);
                Assert.Equal("error", h.Vm.SaveStatusKind);
                // Application failure must not read as a flash-save failure.
                Assert.Equal(h.Vm.Loc["Footer_PresetApplyFailed"], h.Vm.SaveStatusText);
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

    /// <summary>E9-fix1 regression: selecting a preset through the REAL Main-page
    /// ComboBox (binding + SelectionChanged, as a user does) must open D04 and
    /// apply — not exit through the "already current" guard in the VM handler.
    /// The direct HandleQuickPresetSelection calls in other tests bypass the
    /// binding, which is exactly how the defect shipped.</summary>
    [Fact]
    public void QuickSelect_RealComboBoxSelection_OpensDialogAndApplies()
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

            var window = new MainWindow { DataContext = h.Vm, Width = 1280, Height = 720 };
            window.Show();
            h.Vm.NavigateCommand.Execute("main");
            PumpMs(600);
            MainPage page = FindDescendant<MainPage>(window) ?? throw new InvalidOperationException("MainPage not found");
            var combo = (ComboBox)page.FindName("QuickPresetCombo") ?? throw new InvalidOperationException("QuickPresetCombo not found");
            Assert.True(combo.IsEnabled);

            combo.SelectedItem = h.Vm.Presets.Items[0]; // genuine user-path WPF selection

            PumpUntil(() => dialogShown, "D04 opened from real combo selection");
            PumpUntil(() => h.Channel.SentWrites.Count == 2, "quick apply writes from combo selection");
            PumpMs(800);
            Assert.Equal(preset.Id, h.Vm.QuickSelectedPreset?.Id);
            window.Close();
        });
    }

    [Fact]
    public void QuickSelect_RealComboBoxCancel_NoWritesAndDisplayReverts()
    {
        RunOnSta(registered: true, [FullPreset("QuickRealCancel")], h =>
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
            var combo = (ComboBox)page.FindName("QuickPresetCombo") ?? throw new InvalidOperationException("QuickPresetCombo not found");

            combo.SelectedItem = h.Vm.Presets.Items[0];
            PumpUntil(() => dialogShown, "D04 opened from real combo selection");
            PumpMs(1200);

            Assert.Empty(h.Channel.SentWrites);
            Assert.True(h.Vm.QuickSelectedPreset?.IsSentinel);
            // E9-fix2: the VM property alone is not the display — the ComboBox's own
            // SelectedItem must actually revert to the neutral item after cancel.
            // (Pre-fix the VM stayed sentinel while the control kept showing the
            // cancelled candidate forever.)
            Assert.Same(h.Vm.Presets.CustomItem, combo.SelectedItem);
            window.Close();
        });
    }

    /// <summary>E9-fix2 full lifecycle through the real ComboBox: select → D04 →
    /// cancel (display must revert on the control itself, dialog must not reopen
    /// from the programmatic revert) → select the SAME preset again (must open
    /// D04 again) → confirm (applies, display shows the factual preset).</summary>
    [Fact]
    public void QuickSelect_RealComboBox_CancelThenReselectSame_AppliesOnSecondDialog()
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

            var window = new MainWindow { DataContext = h.Vm, Width = 1280, Height = 720 };
            try
            {
                window.Show();
                h.Vm.NavigateCommand.Execute("main");
                PumpMs(600);
                MainPage page = FindDescendant<MainPage>(window) ?? throw new InvalidOperationException("MainPage not found");
                var combo = (ComboBox)page.FindName("QuickPresetCombo") ?? throw new InvalidOperationException("QuickPresetCombo not found");
                PresetListItemViewModel item = h.Vm.Presets.Items[0];

                // First selection: D04 opens, user cancels.
                combo.SelectedItem = item;
                PumpUntil(() => dialogs == 1, "first D04 opened");
                PumpMs(1000);
                Assert.Equal(1, dialogs); // programmatic revert must not reopen D04
                Assert.Same(h.Vm.Presets.CustomItem, combo.SelectedItem); // control actually reverted
                Assert.Empty(h.Channel.SentWrites);

                // Re-select the SAME preset: selection changes again -> D04 again.
                confirm = true;
                combo.SelectedItem = item;
                PumpUntil(() => dialogs == 2, "second D04 opened after re-selecting same preset");
                PumpUntil(() => h.Channel.SentWrites.Count == 2, "apply writes on second selection");
                PumpMs(800);
                Assert.Equal(preset.Id, h.Vm.QuickSelectedPreset?.Id);
                Assert.Same(item, combo.SelectedItem);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>E9-fix3 regression: create a second preset on the Presets page,
    /// return to Main — the quick selector must offer a working selection
    /// immediately (no manual device edit needed to "unstick" it). Drives the
    /// real window/navigation/combo; asserts the control's own state stepwise.</summary>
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
            h.Vm.PresetNameDialogOverride = (_, initial, _, _) => initial.Length > 0 ? initial : "SecondPreset";

            var window = new MainWindow { DataContext = h.Vm, Width = 1280, Height = 720 };
            try
            {
                window.Show();
                h.Vm.NavigateCommand.Execute("presets");
                PumpMs(500);

                h.Vm.CreatePresetCommand.Execute(null);
                PumpUntil(() => h.Vm.Presets.Items.Count == 2, "second preset created");

                h.Vm.NavigateCommand.Execute("main");
                PumpMs(800);

                MainPage page = FindDescendant<MainPage>(window) ?? throw new InvalidOperationException("MainPage not found");
                var combo = (ComboBox)page.FindName("QuickPresetCombo") ?? throw new InvalidOperationException("QuickPresetCombo not found");
                string State() => $"items={combo.Items.Count} selected={(combo.SelectedItem?.ToString() ?? "null")} enabled={combo.IsEnabled} vm={(h.Vm.QuickSelectedPreset?.Name ?? "null")}";

                Assert.True(combo.IsEnabled, $"quick combo disabled after returning to main: {State()}");
                Assert.Equal(3, combo.Items.Count); // custom + two presets
                PresetListItemViewModel firstItem = h.Vm.Presets.Items.First(i => i.Name == "FirstPreset");
                Assert.NotSame(firstItem, combo.SelectedItem); // matched display is the just-created preset

                combo.SelectedItem = firstItem;
                PumpUntil(() => dialogs == 1, $"D04 opened for other preset after create+return: {State()}");
                PumpUntil(() => h.Channel.SentWrites.Count == 2, "apply writes for first preset");
                PumpMs(800);
                Assert.Equal(first.Id, h.Vm.QuickSelectedPreset?.Id);
                Assert.Same(firstItem, combo.SelectedItem);

                // Library mutations on the Presets page must be reflected in the
                // real combo immediately on return (no manual edit needed).
                string[] ComboNames() => combo.Items.Cast<PresetListItemViewModel>().Select(i => i.Name).ToArray();
                void BackToMain(string what)
                {
                    h.Vm.NavigateCommand.Execute("main");
                    PumpMs(400);
                    Assert.True(combo.IsEnabled, $"combo disabled after {what}: items={combo.Items.Count}");
                }

                h.Vm.NavigateCommand.Execute("presets");
                PumpMs(300);
                h.Vm.Presets.SelectedItem = h.Vm.Presets.Items.First(i => i.Name == "FirstPreset");
                h.Vm.PresetNameDialogOverride = (_, _, _, _) => "FirstRenamed";
                h.Vm.RenamePresetCommand.Execute(null);
                BackToMain("rename");
                Assert.Contains("FirstRenamed", ComboNames());

                h.Vm.NavigateCommand.Execute("presets");
                PumpMs(300);
                h.Vm.PresetNameDialogOverride = (_, initial, _, _) => initial;
                h.Vm.DuplicatePresetCommand.Execute(null);
                BackToMain("duplicate");
                Assert.Equal(4, combo.Items.Count); // custom + three presets

                h.Vm.NavigateCommand.Execute("presets");
                PumpMs(300);
                h.Vm.Presets.SelectedItem = h.Vm.Presets.Items.First(i => i.Name == "FirstRenamed");
                h.Vm.DeletePresetCommand.Execute(null); // confirmation override returns true
                BackToMain("delete");
                Assert.Equal(3, combo.Items.Count);
                Assert.DoesNotContain("FirstRenamed", ComboNames());

                string importPath = Path.Combine(h.Dir, "import-fix3.json");
                var importStore = new PresetStore(importPath);
                DevicePreset imported = DevicePreset.Create(Guid.NewGuid(), "ImportedOne",
                    [new PresetFieldValue(FieldId.TotalEffectStrength, 61)]);
                Assert.True(importStore.TryWritePresetFile(importPath, imported, out _));
                h.Vm.ImportFileDialogOverride = () => importPath;
                h.Vm.ImportPresetCommand.Execute(null);
                BackToMain("import");
                Assert.Contains("ImportedOne", ComboNames());

                int writesBefore = h.Channel.SentWrites.Count;
                combo.SelectedItem = h.Vm.Presets.Items.First(i => i.Name == "ImportedOne");
                PumpUntil(() => h.Channel.SentWrites.Count == writesBefore + 1, "apply imported preset via combo after import");
            }
            finally
            {
                window.Close();
            }
        });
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
                        var vm = new MainViewModel(loc, "main", _ => { }, _ => { }, session, 15.0, _ => { }, presetStore: store);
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
            Render(true, differing, "ru", 1280, 720, "presets", "presets-1280x720-ru.png");
            Render(true, differing, "ru", 1920, 1032, "presets", "presets-1920x1032-ru.png");
            Render(true, differing, "en", 1280, 720, "presets", "presets-1280x720-en.png");
            Render(true, differing, "en", 1920, 1032, "presets", "presets-1920x1032-en.png");
            Render(true, matching, "ru", 1280, 720, "main", "main-quickpreset-1280x720-ru.png");
            Render(true, matching, "en", 1920, 1032, "main", "main-quickpreset-1920x1032-en.png");
        });
    }
}
