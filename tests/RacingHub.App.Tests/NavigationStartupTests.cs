using System.IO;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

/// <summary>
/// NAV-01 (owner decision 2026-12-11): every launch opens Home; the previously
/// saved page is ignored and page changes are not persisted, while window
/// geometry, language and other settings keep their existing persistence.
/// </summary>
public sealed class NavigationStartupTests
{
    [Theory]
    [InlineData("diagnostics")]
    [InlineData("about")]
    [InlineData("effects")]
    [InlineData("main")]
    [InlineData(null)]
    [InlineData("")]
    public void ResolveInitialPage_AlwaysHome(string? saved)
    {
        Assert.Equal("main", StartupNavigation.ResolveInitialPage(saved));
    }

    [Fact]
    public void RelaunchAfterClosingOnAnotherPage_OpensHome_OtherSettingsPreserved()
    {
        string path = Path.Combine(Path.GetTempPath(), "racinghub-nav-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            // Simulate a previous session that ended on Diagnostics with EN and a placed window.
            Assert.True(AppSettingsStore.TrySave(new AppSettings
            {
                SelectedPage = "diagnostics",
                Language = "en",
                WindowLeft = 10,
                WindowTop = 20,
                WindowWidth = 1600,
                WindowHeight = 900,
                WindowMaximized = false,
                HasWindowPlacement = true,
            }, path, out string? saveError, out _), saveError);

            AppSettingsLoadResult loadedResult = AppSettingsStore.LoadWithRecovery(path);
            AppSettings loaded = loadedResult.Settings;

            // NAV-01: saved page ignored at startup...
            Assert.Equal("main", StartupNavigation.ResolveInitialPage(loaded.SelectedPage));
            var vm = TestVms.Create(
                new LocalizationService(loaded.Language),
                StartupNavigation.ResolveInitialPage(loaded.SelectedPage),
                _ => { },
                _ => { },
                session: null,
                motorMaxTorqueNm: loaded.MotorMaxTorqueNm,
                saveMotorTorque: _ => { });
            Assert.Equal("main", vm.SelectedPageKey);

            // ...while all other persisted settings are preserved.
            Assert.Equal("en", loaded.Language);
            Assert.Equal(1600, loaded.WindowWidth);
            Assert.Equal(900, loaded.WindowHeight);
            Assert.True(loaded.HasWindowPlacement);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void PageChange_DoesNotPersistSelectedPage()
    {
        string path = Path.Combine(Path.GetTempPath(), "racinghub-nav2-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var settings = new AppSettings { SelectedPage = "diagnostics", Language = "ru" };
            Assert.True(AppSettingsStore.TrySave(settings, path, out string? saveError, out _), saveError);
            string before = File.ReadAllText(path);

            // The App composition root now passes a no-op save callback for page
            // changes; emulate exactly that wiring and navigate the VM.
            var vm = TestVms.Create(
                new LocalizationService("ru"),
                StartupNavigation.ResolveInitialPage(settings.SelectedPage),
                _ => { },
                _ => { },
                session: null,
                motorMaxTorqueNm: settings.MotorMaxTorqueNm,
                saveMotorTorque: _ => { });
            vm.NavigateCommand.Execute("diagnostics");

            // Nothing was written back: the file still holds the old (ignored) value.
            Assert.Equal(before, File.ReadAllText(path));
            Assert.Equal("main", StartupNavigation.ResolveInitialPage(AppSettingsStore.LoadWithRecovery(path).Settings.SelectedPage));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}
