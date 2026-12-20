using System.IO;
using System.Threading;
using RacingHub.App;
using RacingHub.App.Settings;

namespace RacingHub.App.Tests;

/// <summary>
/// E17.5 regression tests for the shared atomic settings mutation: mutation,
/// save and rollback-on-failure run under one critical section, so a
/// concurrent background settings writer (PedalSession port save) can never
/// persist a rejected intermediate value. Uses only an in-memory settings
/// object, an explicit lock object and unique temporary settings files — no
/// App instance, no DefaultPath, no real profile or devices.
/// </summary>
public sealed class E175SettingsGateTests
{
    private static SettingsSaveResult SaveTo(string path, AppSettings settings)
    {
        bool ok = AppSettingsStore.TrySave(settings, path, out string? error, out IReadOnlyList<string> warnings);
        return new SettingsSaveResult(ok, error, warnings);
    }

    private static string NewTempDir()
        => Path.Combine(Path.GetTempPath(), "racinghub-e175-gate-" + Guid.NewGuid().ToString("N"));

    private static void DeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup only.
        }
    }

    private static List<GameEntry> Games(params string[] names)
        => [.. names.Select(n => new GameEntry
        {
            Id = Guid.NewGuid(),
            Name = n,
            ExecutablePath = $@"C:\Games\{n}\{n}.exe",
        })];

    private static void AssertBackgroundBlockedDuringRollback(
        bool firstSuccess,
        string? firstError,
        string expectedError,
        Task background,
        ManualResetEventSlim backgroundMutated)
    {
        Assert.False(firstSuccess);
        Assert.Equal(expectedError, firstError);
        Assert.True(background.Wait(TimeSpan.FromSeconds(5)), "background settings write did not finish");
        Assert.True(backgroundMutated.IsSet, "background write should have run after the gate was released");
    }

    [Fact]
    public void FailedGamesSave_RollsBackInsideGate_BackgroundSavePersistsOnlyRevertedState()
    {
        string dir = NewTempDir();
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            List<GameEntry> oldGames = Games("Old");
            List<GameEntry> rejected = [.. oldGames, .. Games("Rejected")];
            var settings = new AppSettings
            {
                Language = "ru",
                Games = [.. oldGames],
                PedalsLastPortName = null,
                StartWithWindows = true,
            };
            var gate = new object();
            bool blocked = false;
            var backgroundStarting = new ManualResetEventSlim();
            var backgroundMutated = new ManualResetEventSlim();
            bool backgroundSuccess = false;
            string? backgroundError = null;

            Task background = Task.Factory.StartNew(() =>
            {
                backgroundStarting.Wait();
                backgroundSuccess = App.TryUpdateSettingsCore(
                    settings,
                    gate,
                    () => blocked,
                    () => blocked = true,
                    s =>
                    {
                        s.PedalsLastPortName = "COM7";
                        backgroundMutated.Set();
                    },
                    s => SaveTo(path, s),
                    rollback: null,
                    out backgroundError,
                    out _);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            bool backgroundEnteredDuringRollback = false;
            bool firstSuccess = App.TryUpdateSettingsCore(
                settings,
                gate,
                () => blocked,
                () => blocked = true,
                s => s.Games = [.. rejected.Select(g => new GameEntry
                {
                    Id = g.Id,
                    Name = g.Name,
                    ExecutablePath = g.ExecutablePath,
                    PresetId = g.PresetId,
                })],
                _ => new SettingsSaveResult(false, "backup-failed", []),
                rollback: s =>
                {
                    s.Games = [.. oldGames];
                    backgroundStarting.Set();
                    backgroundEnteredDuringRollback = backgroundMutated.Wait(200);
                },
                out string? firstError,
                out _);

            Assert.False(backgroundEnteredDuringRollback,
                "background writer entered the gate while rollback was still pending");
            AssertBackgroundBlockedDuringRollback(firstSuccess, firstError, "backup-failed", background, backgroundMutated);
            Assert.True(backgroundSuccess, backgroundError);
            Assert.Equal(["Old"], settings.Games.Select(g => g.Name));
            Assert.Equal("COM7", settings.PedalsLastPortName);
            Assert.True(settings.StartWithWindows);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.Equal(["Old"], loaded.Settings.Games.Select(g => g.Name));
            Assert.Equal("COM7", loaded.Settings.PedalsLastPortName);
            Assert.True(loaded.Settings.StartWithWindows);
            Assert.DoesNotContain("Rejected", File.ReadAllText(path));
        }
        finally
        {
            DeleteDir(dir);
        }
    }

    [Fact]
    public void FailedWheelCenterSave_RollsBackInsideGate_BackgroundSavePersistsOnlyRevertedState()
    {
        string dir = NewTempDir();
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            var settings = new AppSettings
            {
                Language = "ru",
                WheelCenterKeyboardHotkey = "Ctrl+Alt+K",
                WheelCenterControllerDeviceId = "dev-old",
                WheelCenterControllerButton = 7,
                PedalsLastPortName = null,
                CloseToTray = true,
            };
            var gate = new object();
            bool blocked = false;
            var backgroundStarting = new ManualResetEventSlim();
            var backgroundMutated = new ManualResetEventSlim();
            bool backgroundSuccess = false;
            string? backgroundError = null;

            Task background = Task.Factory.StartNew(() =>
            {
                backgroundStarting.Wait();
                backgroundSuccess = App.TryUpdateSettingsCore(
                    settings,
                    gate,
                    () => blocked,
                    () => blocked = true,
                    s =>
                    {
                        s.PedalsLastPortName = "COM8";
                        backgroundMutated.Set();
                    },
                    s => SaveTo(path, s),
                    rollback: null,
                    out backgroundError,
                    out _);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            string? previousKeyboard = null;
            string? previousDeviceId = null;
            int? previousButton = null;
            bool backgroundEnteredDuringRollback = false;
            bool firstSuccess = App.TryUpdateSettingsCore(
                settings,
                gate,
                () => blocked,
                () => blocked = true,
                s =>
                {
                    previousKeyboard = s.WheelCenterKeyboardHotkey;
                    previousDeviceId = s.WheelCenterControllerDeviceId;
                    previousButton = s.WheelCenterControllerButton;
                    s.WheelCenterKeyboardHotkey = "Ctrl+Alt+F8";
                    s.WheelCenterControllerDeviceId = "dev-new";
                    s.WheelCenterControllerButton = 17;
                },
                _ => new SettingsSaveResult(false, "backup-failed", []),
                rollback: s =>
                {
                    s.WheelCenterKeyboardHotkey = previousKeyboard;
                    s.WheelCenterControllerDeviceId = previousDeviceId;
                    s.WheelCenterControllerButton = previousButton;
                    backgroundStarting.Set();
                    backgroundEnteredDuringRollback = backgroundMutated.Wait(200);
                },
                out string? firstError,
                out _);

            Assert.False(backgroundEnteredDuringRollback,
                "background writer entered the gate while rollback was still pending");
            AssertBackgroundBlockedDuringRollback(firstSuccess, firstError, "backup-failed", background, backgroundMutated);
            Assert.True(backgroundSuccess, backgroundError);
            Assert.Equal("Ctrl+Alt+K", settings.WheelCenterKeyboardHotkey);
            Assert.Equal("dev-old", settings.WheelCenterControllerDeviceId);
            Assert.Equal(7, settings.WheelCenterControllerButton);
            Assert.Equal("COM8", settings.PedalsLastPortName);
            Assert.True(settings.CloseToTray);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.Equal("Ctrl+Alt+K", loaded.Settings.WheelCenterKeyboardHotkey);
            Assert.Equal("dev-old", loaded.Settings.WheelCenterControllerDeviceId);
            Assert.Equal(7, loaded.Settings.WheelCenterControllerButton);
            Assert.Equal("COM8", loaded.Settings.PedalsLastPortName);
            Assert.True(loaded.Settings.CloseToTray);
            string raw = File.ReadAllText(path);
            Assert.DoesNotContain("Ctrl+Alt+F8", raw);
            Assert.DoesNotContain("dev-new", raw);
        }
        finally
        {
            DeleteDir(dir);
        }
    }

    [Fact]
    public void FailedAppSettingSave_RollsBackInsideGate_BackgroundSavePersistsOnlyRevertedState()
    {
        string dir = NewTempDir();
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            var settings = new AppSettings
            {
                Language = "ru",
                StartWithWindows = true,
                CloseToTray = false,
                PedalsLastPortName = null,
            };
            var gate = new object();
            bool blocked = false;
            var backgroundStarting = new ManualResetEventSlim();
            var backgroundMutated = new ManualResetEventSlim();
            bool backgroundSuccess = false;
            string? backgroundError = null;

            Task background = Task.Factory.StartNew(() =>
            {
                backgroundStarting.Wait();
                backgroundSuccess = App.TryUpdateSettingsCore(
                    settings,
                    gate,
                    () => blocked,
                    () => blocked = true,
                    s =>
                    {
                        s.PedalsLastPortName = "COM9";
                        backgroundMutated.Set();
                    },
                    s => SaveTo(path, s),
                    rollback: null,
                    out backgroundError,
                    out _);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            bool backgroundEnteredDuringRollback = false;
            bool firstSuccess = App.TryUpdateSettingsCore(
                settings,
                gate,
                () => blocked,
                () => blocked = true,
                s => s.StartWithWindows = false,
                _ => new SettingsSaveResult(false, "backup-failed", []),
                rollback: s =>
                {
                    s.StartWithWindows = true;
                    backgroundStarting.Set();
                    backgroundEnteredDuringRollback = backgroundMutated.Wait(200);
                },
                out string? firstError,
                out _);

            Assert.False(backgroundEnteredDuringRollback,
                "background writer entered the gate while rollback was still pending");
            AssertBackgroundBlockedDuringRollback(firstSuccess, firstError, "backup-failed", background, backgroundMutated);
            Assert.True(backgroundSuccess, backgroundError);
            Assert.True(settings.StartWithWindows);
            Assert.False(settings.CloseToTray);
            Assert.Equal("COM9", settings.PedalsLastPortName);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.True(loaded.Settings.StartWithWindows);
            Assert.False(loaded.Settings.CloseToTray);
            Assert.Equal("COM9", loaded.Settings.PedalsLastPortName);
        }
        finally
        {
            DeleteDir(dir);
        }
    }

    [Fact]
    public void WriteBlocked_DoesNotMutateOrRollBack()
    {
        string dir = NewTempDir();
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            var settings = new AppSettings { Language = "ru", StartWithWindows = true };
            var gate = new object();
            bool blocked = true;
            bool mutated = false;
            bool rolledBack = false;
            bool result = App.TryUpdateSettingsCore(
                settings,
                gate,
                () => blocked,
                () => blocked = true,
                _ => mutated = true,
                s => SaveTo(path, s),
                rollback: _ => rolledBack = true,
                out string? error,
                out _);

            Assert.False(result);
            Assert.Equal("write-blocked", error);
            Assert.False(mutated);
            Assert.False(rolledBack);
            Assert.True(settings.StartWithWindows);
            Assert.False(File.Exists(path));
        }
        finally
        {
            DeleteDir(dir);
        }
    }
}
