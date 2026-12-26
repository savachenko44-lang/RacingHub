using System.IO;
using System.Windows;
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

namespace RacingHub.App.Tests;

/// <summary>E9 stage 2: presets page state/compare logic, library operations
/// through MainViewModel dialogs hooks over the fake HID chain, and rendering
/// verification at 1280x720 / 1920x1032 (screenshots to %TEMP%). Docs: E9_PLAN §5.</summary>
[Collection("WpfSta")]
public sealed class PresetsPageTests
{
    private sealed class Harness(FakeHidChannel channel, FFBeastSession session, MainViewModel vm, PresetStore store, string dir)
    {
        public FakeHidChannel Channel { get; } = channel;
        public FFBeastSession Session { get; } = session;
        public MainViewModel Vm { get; } = vm;
        public PresetStore Store { get; } = store;
        public string Dir { get; } = dir;
    }

    private static void RunOnSta(bool registered, Action<Harness> body)
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubPresetUiTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var channel = new FakeHidChannel(registered);
            var session = new FFBeastSession(new FakeHidTransport(channel));
            var store = new PresetStore(Path.Combine(dir, "presets.json"));
            try
            {
                var loc = new LocalizationService("en");
                var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, presetStore: store);
                body(new Harness(channel, session, vm, store, dir));
            }
            finally
            {
                try { session.Dispose(); } catch { }
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        });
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

    // ---------- Compare logic (no session needed) ----------

    private static SettingsSnapshot ManualSnapshot(bool registered, Dictionary<FieldId, long?> values)
        => new()
        {
            FirmwareReleaseType = 1, FirmwareMajor = 26, FirmwareMinor = 1, FirmwarePatch = 1,
            IsRegistered = registered,
            Values = [.. values.Select(kv => new SettingsSnapshotValue(kv.Key, 0, kv.Value))],
        };

    private static Dictionary<FieldId, long?> SeedValues() => new()
    {
        [FieldId.MotionRange] = 540, [FieldId.TotalEffectStrength] = 100,
        [FieldId.IntegratedSpringStrength] = 0, [FieldId.StaticDampeningStrength] = 2,
        [FieldId.DynamicDampeningStrength] = 12, [FieldId.SoftStopRange] = 10,
        [FieldId.SoftStopStrength] = 100, [FieldId.SoftStopDampeningStrength] = 0,
        [FieldId.DirectXSpringStrength] = 0, [FieldId.DirectXConstantStrength] = 100,
        [FieldId.DirectXPeriodicStrength] = 30, [FieldId.DirectXConstantDirection] = -1,
        [FieldId.PowerLimit] = 50,
    };

    [Fact]
    public void Compare_LightSnapshot_UnavailableNotCounted_ClampShown()
    {
        var loc = new LocalizationService("en");
        var vm = new PresetsViewModel(loc);
        SettingsSnapshot snapshot = ManualSnapshot(registered: false, SeedValues());
        var compat = new FirmwareCompatibility();
        vm.PreflightProvider = preset => PresetPreflight.Evaluate(snapshot, preset, compat);

        DevicePreset preset = DevicePreset.Create(Guid.NewGuid(), "P",
        [
            new(FieldId.MotionRange, 1440), new(FieldId.TotalEffectStrength, 60),
            new(FieldId.DynamicDampeningStrength, 80), new(FieldId.DirectXSpringStrength, 10),
            new(FieldId.PowerLimit, 40),
        ]);
        vm.ReplacePresets([preset], preset.Id);
        vm.ApplySnapshot(snapshot);

        PresetCompareRowViewModel motion = vm.Rows.Single(r => r.Field == FieldId.MotionRange);
        Assert.Equal("540°", motion.BaseText);
        Assert.Equal("1440°", motion.PresetText);
        Assert.True(motion.IsDiffering); // effective 1080 != 540
        Assert.True(vm.HasClampNote);
        // Applicable differing: Motion, Total, Power = 3. Dynamic unavailable (null
        // semantically) and DxSpring PRO-only on Light must not be counted.
        Assert.True(vm.Rows.Single(r => r.Field == FieldId.TotalEffectStrength).IsDiffering);
        Assert.True(vm.Rows.Single(r => r.Field == FieldId.PowerLimit).IsDiffering);
        PresetCompareRowViewModel dynamic = vm.Rows.Single(r => r.Field == FieldId.DynamicDampeningStrength);
        Assert.False(dynamic.IsDiffering);
        PresetCompareRowViewModel absent = vm.Rows.Single(r => r.Field == FieldId.SoftStopRange);
        Assert.Equal("—", absent.PresetText);
        Assert.Equal("10°", absent.BaseText);
        // Stage-3 cosmetic decision: units only in values, never duplicated in labels.
        Assert.All(vm.Rows, r => Assert.False(r.LabelText.Contains("(%)") || r.LabelText.Contains("(°)")));
    }

    /// <summary>E9-fix4: the Active badge follows the confirmed-snapshot match
    /// (same first-match rule as the quick selector), independently of which card
    /// is selected for viewing; a manual device change or disconnect clears it.</summary>
    [Fact]
    public void ActiveBadge_FollowsSnapshotMatch_IndependentOfViewingSelection()
    {
        var loc = new LocalizationService("en");
        var vm = new PresetsViewModel(loc);
        var compat = new FirmwareCompatibility();
        SettingsSnapshot? current = ManualSnapshot(registered: true, SeedValues());
        vm.PreflightProvider = preset => current is null ? null : PresetPreflight.Evaluate(current, preset, compat);

        DevicePreset matching = DevicePreset.Create(Guid.NewGuid(), "Matching",
            [new PresetFieldValue(FieldId.TotalEffectStrength, 100)]);
        DevicePreset differing = DevicePreset.Create(Guid.NewGuid(), "Differing",
            [new PresetFieldValue(FieldId.TotalEffectStrength, 65)]);
        vm.ReplacePresets([matching, differing], selectId: null);
        vm.ApplySnapshot(current);

        Assert.True(vm.Items[0].IsActive);
        Assert.False(vm.Items[1].IsActive);

        vm.SelectedItem = vm.Items[1]; // view the other card: badge must not move
        Assert.False(vm.Items[1].IsActive);
        Assert.True(vm.Items[0].IsActive);

        Dictionary<FieldId, long?> changed = SeedValues();
        changed[FieldId.TotalEffectStrength] = 71; // manual device change breaks the match
        current = ManualSnapshot(registered: true, changed);
        vm.ApplySnapshot(current);
        Assert.All(vm.Items, i => Assert.False(i.IsActive));

        vm.ApplySnapshot(null); // disconnected: no badge
        Assert.All(vm.Items, i => Assert.False(i.IsActive));
    }

    [Fact]
    public void Compare_Disconnected_AllBaseDashes()
    {
        var loc = new LocalizationService("en");
        var vm = new PresetsViewModel(loc);
        vm.ReplacePresets([FullPreset("A")], null);
        vm.SelectedItem = vm.Items[0];
        vm.ApplySnapshot(null);
        Assert.All(vm.Rows, r => Assert.Equal("—", r.BaseText));
        Assert.All(vm.Rows, r => Assert.False(r.IsDiffering));
    }

    [Fact]
    public void Compare_DisconnectedShowsDash_RecomputesOnConnect()
    {
        var loc = new LocalizationService("en");
        var vm = new PresetsViewModel(loc);
        SettingsSnapshot snapshot = ManualSnapshot(registered: true, SeedValues());
        vm.PreflightProvider = preset => preset is null
            ? null
            : PresetPreflight.Evaluate(snapshot, preset, new FirmwareCompatibility());
        vm.ReplacePresets([FullPreset("A")], null);
        vm.SelectedItem = vm.Items[0];

        vm.ApplySnapshot(null);
        Assert.All(vm.Rows, r => Assert.False(r.IsDiffering));

        // Recomputed automatically on (re)connect; comparison logic untouched.
        vm.ApplySnapshot(snapshot);
        Assert.True(vm.Rows.Single(r => r.Field == FieldId.TotalEffectStrength).IsDiffering);
        Assert.True(vm.Rows.Single(r => r.Field == FieldId.PowerLimit).IsDiffering);
    }

    // ---------- Library operations through MainViewModel ----------

    [Fact]
    public void Operations_CreateRenameDuplicateImportCollisionDelete()
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            h.Vm.PresetNameDialogOverride = (_, initial, _, _) => initial.Length > 0 ? initial : "CreatedOne";

            h.Vm.CreatePresetCommand.Execute(null);
            PumpUntil(() => h.Vm.Presets.Items.Count == 1, "preset created");
            DevicePreset created = h.Vm.Presets.Items[0].Preset;
            Assert.Equal(13, created.Values.Length);
            Assert.Equal(540, created.GetValue(FieldId.MotionRange));
            Assert.Equal(100, created.GetValue(FieldId.TotalEffectStrength)); // fake seed
            // E9-fix4: the just-created card is selected for viewing and, captured
            // from the current device state, carries the active badge.
            Assert.Same(h.Vm.Presets.Items[0], h.Vm.Presets.SelectedItem);
            Assert.True(h.Vm.Presets.Items[0].IsActive);

            h.Vm.PresetNameDialogOverride = (_, _, _, _) => "RenamedOne";
            h.Vm.RenamePresetCommand.Execute(null);
            Assert.Equal("RenamedOne", h.Vm.Presets.Items[0].Name);

            h.Vm.PresetNameDialogOverride = (_, initial, _, _) => initial; // accept suggested copy name
            h.Vm.DuplicatePresetCommand.Execute(null);
            Assert.Equal(2, h.Vm.Presets.Items.Count);
            Assert.Equal("RenamedOne (copy)", h.Vm.Presets.Items[1].Name);

            // Import with colliding name -> dialog offers "(2)" suggestion, accepted here.
            string importPath = Path.Combine(h.Dir, "import.json");
            Assert.True(h.Store.TryWritePresetFile(importPath, FullPreset("RenamedOne"), out _));
            h.Vm.ImportFileDialogOverride = () => importPath;
            h.Vm.PresetNameDialogOverride = (_, initial, _, _) => initial;
            h.Vm.ImportPresetCommand.Execute(null);
            Assert.Equal(3, h.Vm.Presets.Items.Count);
            Assert.Contains(h.Vm.Presets.Items, i => i.Name == "RenamedOne (2)");

            // Import cancel at the collision dialog leaves the library unchanged.
            h.Vm.PresetNameDialogOverride = (_, _, _, _) => null;
            h.Vm.ImportPresetCommand.Execute(null);
            Assert.Equal(3, h.Vm.Presets.Items.Count);

            // Delete with confirmation denied keeps; granted removes.
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => false;
            h.Vm.Presets.SelectedItem = h.Vm.Presets.Items[0];
            h.Vm.DeletePresetCommand.Execute(null);
            Assert.Equal(3, h.Vm.Presets.Items.Count);
            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.DeletePresetCommand.Execute(null);
            Assert.Equal(2, h.Vm.Presets.Items.Count);

            // Persisted file matches the in-memory library.
            PresetStore.LoadResult loaded = new PresetStore(h.Store.FilePath).Load();
            Assert.False(loaded.Failed);
            Assert.Equal(2, loaded.Presets.Count);
        });
    }

    [Fact]
    public void Update_WithInvalidAvailableDeviceValue_LeavesPresetUnchanged()
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            h.Vm.PresetNameDialogOverride = (_, initial, _, _) => initial.Length > 0 ? initial : "KeepMe";
            h.Vm.CreatePresetCommand.Execute(null);
            PumpUntil(() => h.Vm.Presets.Items.Count == 1, "preset created");
            DevicePreset before = h.Vm.Presets.Items[0].Preset;

            // Device now reports a catalog-invalid direction value (0): capture
            // of an available field must fail with that field, preset untouched.
            h.Channel.Visible[(FieldId.DirectXConstantDirection, 0)] = 0;
            h.Session.DisconnectManually();
            h.Channel.ReconnectAsNewGeneration();
            Assert.True(Task.Run(() => h.Session.Connect()).Result);
            PumpUntil(() => h.Vm.IsDeviceConnected, "reconnected with invalid direction");
            Assert.Equal(0, h.Session.Snapshot!.GetValue(FieldId.DirectXConstantDirection));

            h.Vm.ConfirmationDialogOverride = (_, _, _, _) => true;
            h.Vm.UpdatePresetCommand.Execute(null);
            PumpUntil(() => h.Vm.Presets.StatusText.Contains("Invert Constant Force"), "capture failure status");

            DevicePreset after = h.Vm.Presets.Items[0].Preset;
            Assert.Equal(before.Values, after.Values);
            Assert.Equal(-1, after.GetValue(FieldId.DirectXConstantDirection));
            Assert.Equal(before.Id, after.Id);
        });
    }

    [Fact]
    public void Export_WritesImportableFile()
    {
        RunOnSta(registered: true, h =>
        {
            Connect(h);
            h.Vm.PresetNameDialogOverride = (_, initial, _, _) => initial.Length > 0 ? initial : "ExportMe";
            h.Vm.CreatePresetCommand.Execute(null);
            PumpUntil(() => h.Vm.Presets.Items.Count == 1, "preset created");

            string exportPath = Path.Combine(h.Dir, "out.json");
            h.Vm.ExportFileDialogOverride = _ => exportPath;
            h.Vm.ExportPresetCommand.Execute(null);
            Assert.True(File.Exists(exportPath));
            Assert.True(h.Store.TryReadPresetFile(exportPath, out DevicePreset? imported, out _));
            Assert.Equal("ExportMe", imported!.Name);
            Assert.Equal(100, imported.GetValue(FieldId.TotalEffectStrength));
        });
    }

    [Fact]
    public void LightCapture_FromFakeSession_CapturesFive()
    {
        RunOnSta(registered: false, h =>
        {
            Connect(h);
            h.Vm.PresetNameDialogOverride = (_, initial, _, _) => initial.Length > 0 ? initial : "LightOne";
            h.Vm.CreatePresetCommand.Execute(null);
            PumpUntil(() => h.Vm.Presets.Items.Count == 1, "light preset created");
            DevicePreset created = h.Vm.Presets.Items[0].Preset;
            Assert.Equal(5, created.Values.Length);
            Assert.Equal(540, created.GetValue(FieldId.MotionRange));
            Assert.Null(created.GetValue(FieldId.DynamicDampeningStrength));
        });
    }

    // ---------- Rendering / geometry ----------

    [Fact]
    public void RenderPresetsPage_BothSizes_SavePngs()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E9-stage2");
            Directory.CreateDirectory(dir);

            string storeDir = Path.Combine(Path.GetTempPath(), "RacingHubPresetRender-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(storeDir);
            var store = new PresetStore(Path.Combine(storeDir, "presets.json"));
            Assert.True(store.TrySaveAll(
            [
                FullPreset("LMU — LMGT3"),
                DevicePreset.Create(Guid.NewGuid(), "iRacing — MX-5",
                [
                    new(FieldId.MotionRange, 900), new(FieldId.TotalEffectStrength, 70), new(FieldId.PowerLimit, 40),
                ]),
                FullPreset("Le Mans — Hypercar", total: 60, power: 45),
            ], out _));

            var channel = new FakeHidChannel(registered: true);
            var session = new FFBeastSession(new FakeHidTransport(channel));
            using (session)
            {
                Assert.True(session.Connect());

                void Render(string language, double width, double height, string fileName)
                {
                    var loc = new LocalizationService(language);
                    var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, presetStore: store);
                    vm.ShowSnapshot(session.Snapshot);
                    vm.Presets.SelectedItem = vm.Presets.Items[0];
                    var window = new MainWindow { DataContext = vm, Width = width, Height = height };
                    window.Show();
                    vm.NavigateCommand.Execute("profiles");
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

                Render("ru", 1280, 720, "presets-1280x720-ru.png");
                Render("ru", 1920, 1032, "presets-1920x1032-ru.png");
                Render("en", 1280, 720, "presets-1280x720-en.png");
            }

            try { Directory.Delete(storeDir, recursive: true); } catch (IOException) { }
        });
    }

    /// <summary>E9-fix4 visual check: badge on the matching (non-selected) card and
    /// green selection border on the viewed card; RU + EN at 1280x720.</summary>
    [Fact]
    public void RenderPresetsActiveBadge_SavePngs()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E9-fix4");
            Directory.CreateDirectory(dir);

            string storeDir = Path.Combine(Path.GetTempPath(), "RacingHubPresetRenderFix4-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(storeDir);
            try
            {
                DevicePreset matching = FullPreset("AC — GT4", total: 100, power: 50); // equals fake seed
                DevicePreset differing = FullPreset("LMU — LMGT3"); // total 65 / power 40
                var store = new PresetStore(Path.Combine(storeDir, "presets.json"));
                Assert.True(store.TrySaveAll([matching, differing], out _));

                var channel = new FakeHidChannel(registered: true);
                var session = new FFBeastSession(new FakeHidTransport(channel));
                using (session)
                {
                    Assert.True(session.Connect());

                    void Render(string language, string fileName)
                    {
                        var loc = new LocalizationService(language);
                        var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, session, presetStore: store);
                        vm.ShowSnapshot(session.Snapshot);
                        // View the differing card; the badge must stay on the matching one.
                        vm.Presets.SelectedItem = vm.Presets.Items[1];
                        Assert.True(vm.Presets.Items[0].IsActive);
                        Assert.False(vm.Presets.Items[1].IsActive);
                        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 720 };
                        window.Show();
                        vm.NavigateCommand.Execute("profiles");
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

                        var target = new RenderTargetBitmap(1280, 720, 96, 96, PixelFormats.Pbgra32);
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

                    Render("ru", "presets-active-1280x720-ru.png");
                    Render("en", "presets-active-1280x720-en.png");
                }
            }
            finally
            {
                try { Directory.Delete(storeDir, recursive: true); } catch (IOException) { }
            }
        });
    }
}
