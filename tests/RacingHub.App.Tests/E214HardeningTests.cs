using System.Text.RegularExpressions;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

/// <summary>E21.4 hardening regression tests: pure startup/settings helpers,
/// footer notification ownership, and localized startup/autostart messages.
/// No App instance, real profile, registry, network or equipment is used.</summary>
public sealed class E214HardeningTests
{
    private static AppSettingsLoadResult LoadResult(
        AppSettingsLoadStatus status,
        string language,
        bool hasValidBackup = false,
        string? backupPath = null)
        => new(
            new AppSettings { Language = language },
            status,
            CorruptPath: status == AppSettingsLoadStatus.Corrupt ? @"C:\Temp\settings.json" : null,
            BackupPath: backupPath,
            HasValidBackup: hasValidBackup,
            BlocksWrites: status is AppSettingsLoadStatus.UnsupportedSchema or AppSettingsLoadStatus.ReadError,
            Warnings: []);

    [Fact]
    public void D22_WelcomeLanguageChange_StaysInMemoryUntilFirstRunCompletes()
    {
        var settings = new AppSettings { Language = "ru", HasCompletedFirstRun = false };
        int persistCalls = 0;

        bool inMemory = App.ApplyLanguageSetting(
            settings, "en", firstRunPending: true,
            mutate => { persistCalls++; mutate(settings); return true; });

        Assert.True(inMemory);
        Assert.Equal(0, persistCalls);
        Assert.Equal("en", settings.Language);

        bool persisted = App.ApplyLanguageSetting(
            settings, "ru", firstRunPending: false,
            mutate => { persistCalls++; mutate(settings); return true; });

        Assert.True(persisted);
        Assert.Equal(1, persistCalls);
        Assert.Equal("ru", settings.Language);
    }

    [Theory]
    [InlineData(AppSettingsLoadStatus.Ok, "en", false, "ru-RU", "en")]
    [InlineData(AppSettingsLoadStatus.Ok, "ru", false, "en-US", "ru")]
    [InlineData(AppSettingsLoadStatus.Corrupt, "en", true, "ru-RU", "en")]
    [InlineData(AppSettingsLoadStatus.Corrupt, "ru", false, "en-US", "en")]
    [InlineData(AppSettingsLoadStatus.ReadError, "en", false, "ru-RU", "ru")]
    [InlineData(AppSettingsLoadStatus.UnsupportedSchema, "ru", false, "en-GB", "en")]
    [InlineData(AppSettingsLoadStatus.Missing, "ru", false, "ru-RU", "ru")]
    [InlineData(AppSettingsLoadStatus.Missing, "ru", false, "en-US", "en")]
    public void D23_ResolveStartupLanguage_UsesBackupOrOs(
        AppSettingsLoadStatus status,
        string storedLanguage,
        bool hasValidBackup,
        string windowsCulture,
        string expected)
    {
        AppSettingsLoadResult load = LoadResult(
            status,
            storedLanguage,
            hasValidBackup,
            hasValidBackup ? @"C:\Temp\settings.json.bak" : null);

        Assert.Equal(expected, App.ResolveStartupLanguage(load, windowsCulture));
    }

    [Theory]
    [InlineData("ru", true)]
    [InlineData("en", false)]
    public void D23_D31_StartupAndAutostartMessages_AreLocalized(string language, bool expectCyrillic)
    {
        string[] keys =
        [
            "Recovery_Title",
            "Recovery_DamagedWithBackupMessage",
            "Recovery_DamagedNoBackupMessage",
            "Recovery_Restore",
            "Recovery_UseDefaults",
            "Recovery_Exit",
            "Recovery_Ok",
            "Recovery_UnknownError",
            "Recovery_UnsupportedMessage",
            "Recovery_ReadErrorMessage",
            "Recovery_RestoreSaveFailedMessage",
            "Recovery_RestoreFailedMessage",
            "Recovery_DefaultsInstallFailedMessage",
            "Footer_AutostartFailed",
            "Diag_MsgAutostartFailed",
        ];

        foreach (string key in keys)
        {
            string text = LocalizationService.GetString(key, language);
            Assert.False(string.IsNullOrWhiteSpace(text), key);
            Assert.NotEqual(key, text);
            Assert.Equal(expectCyrillic, Regex.IsMatch(text, "[А-Яа-яЁё]"));
        }
    }

    [Fact]
    public void D24_SettingsSaveSuccess_ClearsOnlyItsOwnFooterNotification()
    {
        var loc = new LocalizationService("ru");
        var vm = TestVms.Create(loc, "main", _ => { }, _ => { });

        vm.ShowFooterNotification("Footer_WaitOperation");
        vm.ClearFooterNotificationIfKey("Footer_SettingsSaveFailed");
        Assert.Equal(loc["Footer_WaitOperation"], vm.NotificationText);

        vm.ShowFooterNotification("Footer_SettingsSaveFailed");
        vm.ClearFooterNotificationIfKey("Footer_SettingsSaveFailed");
        Assert.Equal(string.Empty, vm.NotificationText);
        Assert.Equal(vm.DeviceStatusText, vm.FooterStatusText);
    }

    [Theory]
    [InlineData(AppSettingsLoadStatus.Ok, false, false, true, true, true)]
    [InlineData(AppSettingsLoadStatus.Ok, true, false, true, true, false)]
    [InlineData(AppSettingsLoadStatus.Missing, false, false, true, true, true)]
    [InlineData(AppSettingsLoadStatus.Missing, true, false, true, true, false)]
    [InlineData(AppSettingsLoadStatus.Corrupt, false, false, true, true, false)]
    [InlineData(AppSettingsLoadStatus.Ok, false, true, true, true, false)]
    [InlineData(AppSettingsLoadStatus.Ok, false, false, true, false, false)]
    [InlineData(AppSettingsLoadStatus.Ok, false, false, false, true, false)]
    public void D28_StartInTray_HidesFromFirstShowOnlyWhenApplicable(
        AppSettingsLoadStatus status,
        bool needsWelcome,
        bool settingsWriteBlocked,
        bool startInTray,
        bool trayIconAvailable,
        bool expected)
    {
        Assert.Equal(expected, App.ShouldHideMainWindowOnStartup(
            status, needsWelcome, settingsWriteBlocked, startInTray, trayIconAvailable));
    }
}
