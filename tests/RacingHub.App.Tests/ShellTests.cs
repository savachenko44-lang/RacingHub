using System.Collections;
using System.Globalization;
using System.IO;
using System.Resources;
using System.Text.RegularExpressions;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

public sealed class ShellTests
{
    private static MainViewModel CreateVm(string language = "ru", string page = "main")
    {
        var settings = new AppSettings { Language = language, SelectedPage = page };
        var loc = new LocalizationService(language);
        return TestVms.Create(
            loc,
            page,
            selected => settings.SelectedPage = selected,
            lang => settings.Language = lang);
    }

    [Fact]
    public void Navigation_HasEightPages_AndPedalsHiddenUntilDiscovered()
    {
        MainViewModel vm = CreateVm();

        Assert.Equal(8, vm.Pages.Count);
        Assert.DoesNotContain(vm.Pages, p => p.Key is "effects" or "engineering" or "presets");
        Assert.Contains(vm.Pages, p => p.Key == "base-settings" && p.IsVisible);
        Assert.Contains(vm.Pages, p => p.Key == "profiles" && p.IsVisible);
        Assert.Contains(vm.Pages, p => p.Key == "settings" && p.IsVisible);
        Assert.False(vm.Settings.StartWithWindows);
        Assert.False(vm.Settings.StartInTray);
        Assert.False(vm.Settings.MinimizeToTray);
        Assert.False(vm.Settings.CloseToTray);
        var pedals = vm.Pages.Single(p => p.Key == "pedals");
        Assert.False(pedals.IsVisible);
        Assert.False(vm.IsPedalsEverVisible);
        Assert.DoesNotContain(vm.MainPages, p => p.Key == "pedals");
        Assert.Equal("main", vm.SelectedPageKey);
        Assert.True(vm.Pages[0].IsSelected);

        // Selecting the hidden pedals page falls back to main (Q15).
        vm.NavigateCommand.Execute("pedals");
        Assert.Equal("main", vm.SelectedPageKey);
    }

    [Fact]
    public void Navigation_SelectPage_UpdatesSelectionAndTitle()
    {
        MainViewModel vm = CreateVm();

        vm.NavigateCommand.Execute("diagnostics");

        Assert.Equal("diagnostics", vm.SelectedPageKey);
        Assert.Equal("Диагностика", vm.SelectedPageTitle);
        Assert.Contains(vm.Pages, p => p.Key == "diagnostics" && p.IsSelected);
        Assert.DoesNotContain(vm.Pages, p => p.Key == "main" && p.IsSelected);
    }

    [Fact]
    public void Navigation_UnknownSavedPage_FallsBackToMain()
    {
        MainViewModel vm = CreateVm(page: "pedals");

        Assert.Equal("main", vm.SelectedPageKey);
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("")]
    [InlineData("placeholder")]
    [InlineData("effects")]
    [InlineData("engineering")]
    [InlineData("presets")]
    public void Navigation_UnknownOrLegacyKeyViaCommand_FallsBackToMain(string key)
    {
        MainViewModel vm = CreateVm();

        vm.NavigateCommand.Execute(key);

        Assert.Equal("main", vm.SelectedPageKey);
    }

    [Fact]
    public void Navigation_LegacyOrUnknownSavedKey_FallsBackToMain()
    {
        foreach (string key in new[] { "effects", "engineering", "presets", "bogus", "" })
        {
            MainViewModel vm = CreateVm(page: key);
            Assert.Equal("main", vm.SelectedPageKey);
        }
    }

    [Fact]
    public void Navigation_DirectInvalidAssignment_FallsBackToMain()
    {
        MainViewModel vm = CreateVm();
        vm.SelectedPageKey = "regression-gap";
        Assert.Equal("main", vm.SelectedPageKey);
    }

    [Fact]
    public void Language_SwitchWithoutRestart_UpdatesStringsAndFlags()
    {
        MainViewModel vm = CreateVm("ru");
        Assert.True(vm.IsRussian);
        Assert.Equal("Главная", vm.SelectedPageTitle);

        vm.SetLanguageCommand.Execute("en");

        Assert.True(vm.IsEnglish);
        Assert.False(vm.IsRussian);
        Assert.Equal("Home", vm.SelectedPageTitle);
        Assert.Equal("Save & Reboot", vm.SaveButtonText);
        Assert.Equal("Settings", vm.Pages.Single(p => p.Key == "settings").Title);
        Assert.Equal("Base settings", vm.Pages.Single(p => p.Key == "base-settings").Title);
        Assert.Equal("Profiles", vm.Pages.Single(p => p.Key == "profiles").Title);
        Assert.All(vm.Pages, p => Assert.False(string.IsNullOrWhiteSpace(p.Title)));
    }

    [Fact]
    public void Localization_RuEnKeyParity()
    {
        var rm = new ResourceManager(
            "RacingHub.App.Localization.Strings",
            typeof(MainViewModel).Assembly);
        ResourceSet ru = rm.GetResourceSet(CultureInfo.GetCultureInfo("ru"), true, true)!;
        ResourceSet en = rm.GetResourceSet(CultureInfo.GetCultureInfo("en"), true, true)!;

        Dictionary<string, string?> ReadAll(ResourceSet set)
        {
            var result = new Dictionary<string, string?>();
            foreach (DictionaryEntry entry in set)
            {
                result[entry.Key.ToString()!] = entry.Value?.ToString();
            }

            return result;
        }

        Dictionary<string, string?> ruValues = ReadAll(ru);
        Dictionary<string, string?> enValues = ReadAll(en);

        Assert.Equal(ruValues.Keys.Order().ToArray(), enValues.Keys.Order().ToArray());
        static string[] Placeholders(string? text)
            => Regex.Matches(text ?? string.Empty, @"\{\d+\}")
                .Select(match => match.Value)
                .Order()
                .ToArray();

        Assert.All(ruValues.Keys, key =>
        {
            Assert.False(string.IsNullOrWhiteSpace(ruValues[key]), $"ru:{key}");
            Assert.False(string.IsNullOrWhiteSpace(enValues[key]), $"en:{key}");
            Assert.Equal(Placeholders(ruValues[key]), Placeholders(enValues[key]));
        });
    }

    [Fact]
    public void Settings_Roundtrip_AndPlacementUsability()
    {
        string path = Path.Combine(Path.GetTempPath(), "racinghub-e81-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var settings = new AppSettings
            {
                Language = "en",
                SelectedPage = "about",
                HasWindowPlacement = true,
                WindowLeft = 100,
                WindowTop = 100,
                WindowWidth = 1280,
                WindowHeight = 720,
                WindowMaximized = false,
            };
            Assert.True(AppSettingsStore.TrySave(settings, path, out string? saveError, out _), saveError);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.False(loaded.BlocksWrites);
            AppSettings loadedSettings = loaded.Settings;

            Assert.Equal("en", loaded.Settings.Language);
            Assert.Equal("about", loaded.Settings.SelectedPage);
            Assert.True(AppSettingsStore.IsPlacementUsable(loaded.Settings, 0, 0, 1920, 1080));
            Assert.False(AppSettingsStore.IsPlacementUsable(
                new AppSettings { HasWindowPlacement = true, WindowLeft = 5000, WindowTop = 5000, WindowWidth = 1280, WindowHeight = 720 },
                0, 0, 1920, 1080));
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
    public void WindowPlacement_FirstLaunch1600x900CenteredAndClamp()
    {
        var centered = AppSettingsStore.ComputeFirstLaunchPlacement(0, 0, 1920, 1040);
        Assert.Equal((320.0, 160.0, 1280.0, 720.0), centered);

        var smallWork = AppSettingsStore.ComputeFirstLaunchPlacement(100, 50, 1400, 800);
        Assert.Equal((160.0, 90.0, 1280.0, 720.0), smallWork);

        var framed = AppSettingsStore.ComputeFirstLaunchPlacement(0, 0, 1920, 1040, 1296, 759);
        Assert.Equal((312.0, 140.5, 1296.0, 759.0), framed);

        var clamped = AppSettingsStore.ClampPlacement(
            left: 5000, top: -100, width: 800, height: 600,
            areaLeft: 0, areaTop: 0, areaWidth: 1920, areaHeight: 1080, minWidth: 1280, minHeight: 720);
        Assert.Equal(1920.0 - 1280.0, clamped.Left);
        Assert.Equal(0.0, clamped.Top);
        Assert.Equal(1280.0, clamped.Width);
        Assert.Equal(720.0, clamped.Height);
    }

    [Fact]
    public void Menu_GroupsFollowApprovedE2Order()
    {
        MainViewModel vm = CreateVm();

        Assert.Equal(
            ["main", "base-settings", "periphery", "profiles"],
            vm.MainPages.Select(p => p.Key).ToArray());
        Assert.Equal(
            ["diagnostics", "settings", "about"],
            vm.BottomPages.Select(p => p.Key).ToArray());

        vm.Pages.Single(p => p.Key == "pedals").IsVisible = true;
        Assert.Equal(
            ["main", "base-settings", "periphery", "profiles", "pedals"],
            vm.MainPages.Select(p => p.Key).ToArray());
        Assert.Equal(
            ["diagnostics", "settings", "about"],
            vm.BottomPages.Select(p => p.Key).ToArray());
    }

    [Fact]
    public void SettingsOptions_SaveThroughDelegate_AndRollbackOnFailure()
    {
        var persisted = new AppSettings();
        bool saveOk = true;
        var vm = new SettingsViewModel(persisted, (name, value) =>
        {
            if (!saveOk)
            {
                return false;
            }

            switch (name)
            {
                case nameof(AppSettings.StartWithWindows):
                    persisted.StartWithWindows = value;
                    break;
                case nameof(AppSettings.StartInTray):
                    persisted.StartInTray = value;
                    break;
                case nameof(AppSettings.MinimizeToTray):
                    persisted.MinimizeToTray = value;
                    break;
                case nameof(AppSettings.CloseToTray):
                    persisted.CloseToTray = value;
                    break;
            }

            return true;
        });

        Assert.False(vm.StartWithWindows);
        Assert.False(vm.StartInTray);
        Assert.False(vm.MinimizeToTray);
        Assert.False(vm.CloseToTray);

        vm.StartWithWindows = true;
        Assert.True(vm.StartWithWindows);
        Assert.True(persisted.StartWithWindows);

        // Blocked/failed write: the mirror rolls back, nothing is persisted.
        saveOk = false;
        vm.StartInTray = true;
        Assert.False(vm.StartInTray);
        Assert.False(persisted.StartInTray);
    }

    [Fact]
    public void Shell_InitialState_NoDeviceNoSave_AndNoDemoValues()
    {
        MainViewModel vm = CreateVm();

        Assert.False(vm.IsDeviceConnected);
        Assert.False(vm.SaveEnabled);
        Assert.Equal(string.Empty, vm.SaveStatusText);
        Assert.Equal("Устройство не подключено", vm.DeviceStatusText);
    }
}
