using System.Collections;
using System.Globalization;
using System.IO;
using System.Resources;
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
        return new MainViewModel(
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

    [Fact]
    public void Language_SwitchWithoutRestart_UpdatesStringsAndFlags()
    {
        MainViewModel vm = CreateVm("ru");
        Assert.True(vm.IsRussian);
        Assert.Equal("Основные настройки", vm.SelectedPageTitle);

        vm.SetLanguageCommand.Execute("en");

        Assert.True(vm.IsEnglish);
        Assert.False(vm.IsRussian);
        Assert.Equal("Main Settings", vm.SelectedPageTitle);
        Assert.Equal("Save & Reboot", vm.SaveButtonText);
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
        Assert.All(ruValues.Keys, key =>
        {
            Assert.False(string.IsNullOrWhiteSpace(ruValues[key]), $"ru:{key}");
            Assert.False(string.IsNullOrWhiteSpace(enValues[key]), $"en:{key}");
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
            AppSettingsStore.Save(settings, path);

            AppSettings loaded = AppSettingsStore.Load(path);

            Assert.Equal("en", loaded.Language);
            Assert.Equal("about", loaded.SelectedPage);
            Assert.True(AppSettingsStore.IsPlacementUsable(loaded, 0, 0, 1920, 1080));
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

        var clamped = AppSettingsStore.ClampPlacement(
            left: 5000, top: -100, width: 800, height: 600,
            areaLeft: 0, areaTop: 0, areaWidth: 1920, areaHeight: 1080, minWidth: 1280, minHeight: 720);
        Assert.Equal(1920.0 - 1280.0, clamped.Left);
        Assert.Equal(0.0, clamped.Top);
        Assert.Equal(1280.0, clamped.Width);
        Assert.Equal(720.0, clamped.Height);
    }

    [Fact]
    public void Menu_BottomGroup_IsDiagnosticsAndAboutOnly()
    {
        MainViewModel vm = CreateVm();

        Assert.Equal(
            ["main", "effects", "engineering", "periphery", "presets"],
            vm.MainPages.Select(p => p.Key).ToArray());
        Assert.Equal(
            ["diagnostics", "about"],
            vm.BottomPages.Select(p => p.Key).ToArray());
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
