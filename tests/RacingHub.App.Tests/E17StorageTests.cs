using System.IO;
using RacingHub.App.Settings;

namespace RacingHub.App.Tests;

/// <summary>E17.1 pure path rules: lexical normalization, validation, fail-closed resolution.</summary>
public sealed class E17ExePathNormalizationTests
{
    [Theory]
    [InlineData(@"C:\Games\AC\acs.exe", @"C:\Games\AC\acs.exe")]
    [InlineData("  C:\\Games\\AC\\acs.exe  ", @"C:\Games\AC\acs.exe")]
    [InlineData("\"C:\\Games\\AC\\acs.exe\"", @"C:\Games\AC\acs.exe")]
    [InlineData(@"C:/Games/AC/acs.exe", @"C:\Games\AC\acs.exe")]
    [InlineData(@"C:\Games\AC\acs.exe\", @"C:\Games\AC\acs.exe")]
    [InlineData(@"C:\\Games\\.\\AC\\..\\acs.exe", @"C:\Games\acs.exe")]
    [InlineData(@"C:\..\acs.exe", @"C:\acs.exe")]
    [InlineData(@"\\srv\share\Games\ac.exe", @"\\srv\share\Games\ac.exe")]
    [InlineData(@"\\srv/share//Games\ac.exe", @"\\srv\share\Games\ac.exe")]
    [InlineData(@"\\?\C:\Games\ac.exe", @"C:\Games\ac.exe")]
    [InlineData(@"c:\games\ac.EXE", @"c:\games\ac.EXE")]
    [InlineData(@"C:\PROGRA~1\X\a.exe", @"C:\PROGRA~1\X\a.exe")]
    public void Normalize_ValidFullExePaths(string raw, string expected)
    {
        Assert.True(GameBindingRules.TryNormalizeExePath(raw, out string normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ac.exe")]
    [InlineData(@".\ac.exe")]
    [InlineData(@"Games\ac.exe")]
    [InlineData("C:ac.exe")]
    [InlineData(@"\ac.exe")]
    [InlineData(@"C:\")]
    [InlineData(@"\\srv\share")]
    [InlineData(@"\\srv\share\")]
    [InlineData(@"\\srv")]
    [InlineData(@"C:\Games\ac.txt")]
    [InlineData(@"C:\Games\.exe")]
    [InlineData(@"C:\Games\ac.exe\extra")]
    [InlineData(@"C:\Games\bad<name.exe")]
    public void Normalize_InvalidPathsRejected(string? raw)
    {
        Assert.False(GameBindingRules.TryNormalizeExePath(raw, out _));
    }

    [Fact]
    public void Normalize_TooLongPathRejected()
    {
        string path = @"C:\Games\" + new string('a', 1100) + ".exe";
        Assert.False(GameBindingRules.TryNormalizeExePath(path, out _));
    }

    [Fact]
    public void Normalize_IsIdempotent()
    {
        Assert.True(GameBindingRules.TryNormalizeExePath(@"C:/Games//AC/./acs.exe", out string once));
        Assert.True(GameBindingRules.TryNormalizeExePath(once, out string twice));
        Assert.Equal(once, twice);
    }
}

/// <summary>E17.1 games list invariants and fail-closed preset resolution.</summary>
public sealed class E17GameBindingRulesTests
{
    private static GameEntry Game(Guid id, string name, string path, Guid? presetId = null)
        => new() { Id = id, Name = name, ExecutablePath = path, PresetId = presetId };

    [Fact]
    public void Validate_ValidListWithDanglingBinding_Passes()
    {
        var presetId = Guid.NewGuid();
        var games = new List<GameEntry>
        {
            Game(Guid.NewGuid(), "Assetto Corsa", @"C:\Games\ac\acs.exe", presetId),
            Game(Guid.NewGuid(), "Assetto Corsa", @"D:\Games\ac2\acs.exe"),
        };

        Assert.True(GameBindingRules.ValidateForSave(games, out string? error));
        Assert.Null(error);
    }

    [Fact]
    public void Validate_DuplicatePathCaseInsensitive_Rejected()
    {
        var games = new List<GameEntry>
        {
            Game(Guid.NewGuid(), "One", @"C:\Games\ac.exe"),
            Game(Guid.NewGuid(), "Two", @"c:\games\AC.EXE"),
        };

        Assert.False(GameBindingRules.ValidateForSave(games, out string? error));
        Assert.Equal("invalid", error);
    }

    [Fact]
    public void Validate_DuplicateId_Rejected()
    {
        Guid id = Guid.NewGuid();
        var games = new List<GameEntry>
        {
            Game(id, "One", @"C:\Games\a.exe"),
            Game(id, "Two", @"C:\Games\b.exe"),
        };

        Assert.False(GameBindingRules.ValidateForSave(games, out _));
    }

    [Fact]
    public void Validate_EmptyGameId_Rejected()
    {
        var games = new List<GameEntry> { Game(Guid.Empty, "One", @"C:\Games\a.exe") };

        Assert.False(GameBindingRules.ValidateForSave(games, out _));
    }

    [Fact]
    public void Validate_EmptyPresetId_Rejected()
    {
        var games = new List<GameEntry> { Game(Guid.NewGuid(), "One", @"C:\Games\a.exe", Guid.Empty) };

        Assert.False(GameBindingRules.ValidateForSave(games, out _));
    }

    [Fact]
    public void Validate_NonNormalizedStoredPath_Rejected()
    {
        var games = new List<GameEntry> { Game(Guid.NewGuid(), "One", "C:/Games/a.exe") };

        Assert.False(GameBindingRules.ValidateForSave(games, out _));
    }

    [Fact]
    public void Validate_InvalidNames_Rejected()
    {
        string longName = new('a', 81);
        Assert.False(GameBindingRules.ValidateForSave(
            [Game(Guid.NewGuid(), longName, @"C:\Games\a.exe")], out _));
        Assert.False(GameBindingRules.ValidateForSave(
            [Game(Guid.NewGuid(), "bad\tname", @"C:\Games\a.exe")], out _));
        Assert.False(GameBindingRules.ValidateForSave(
            [Game(Guid.NewGuid(), "  ", @"C:\Games\a.exe")], out _));
    }

    [Fact]
    public void Validate_TooManyGames_Rejected()
    {
        var games = new List<GameEntry>();
        for (int i = 0; i <= GameBindingRules.MaxGames; i++)
        {
            games.Add(Game(Guid.NewGuid(), $"Game {i}", $@"C:\Games\g{i}.exe"));
        }

        Assert.False(GameBindingRules.ValidateForSave(games, out string? error));
        Assert.Equal("too-many", error);
    }

    [Fact]
    public void Resolve_MatchesCaseInsensitivelyAndNormalizesInput()
    {
        Guid presetId = Guid.NewGuid();
        var games = new List<GameEntry> { Game(Guid.NewGuid(), "AC", @"C:\Games\ac.exe", presetId) };
        var existing = new HashSet<Guid> { presetId };

        Assert.Equal(presetId, GameBindingRules.ResolvePresetForExe(games, existing, "c:/games/AC.EXE/"));
    }

    [Fact]
    public void Resolve_UnboundUnknownAndInvalid_YieldNull()
    {
        var games = new List<GameEntry> { Game(Guid.NewGuid(), "AC", @"C:\Games\ac.exe") };
        var existing = new HashSet<Guid>();

        Assert.Null(GameBindingRules.ResolvePresetForExe(games, existing, @"C:\Games\ac.exe"));
        Assert.Null(GameBindingRules.ResolvePresetForExe(games, existing, @"C:\Games\other.exe"));
        Assert.Null(GameBindingRules.ResolvePresetForExe(games, existing, "ac.exe"));
        Assert.Null(GameBindingRules.ResolvePresetForExe(games, existing, null));
    }

    [Fact]
    public void Resolve_DanglingPresetId_FailsClosed()
    {
        Guid dangling = Guid.NewGuid();
        var games = new List<GameEntry> { Game(Guid.NewGuid(), "AC", @"C:\Games\ac.exe", dangling) };

        Assert.Null(GameBindingRules.ResolvePresetForExe(
            games, new HashSet<Guid>(), @"C:\Games\ac.exe"));
    }

    [Fact]
    public void Resolve_OnePresetForManyGames()
    {
        Guid presetId = Guid.NewGuid();
        var games = new List<GameEntry>
        {
            Game(Guid.NewGuid(), "One", @"C:\Games\a.exe", presetId),
            Game(Guid.NewGuid(), "Two", @"C:\Games\b.exe", presetId),
        };
        var existing = new HashSet<Guid> { presetId };

        Assert.Equal(presetId, GameBindingRules.ResolvePresetForExe(games, existing, @"C:\Games\a.exe"));
        Assert.Equal(presetId, GameBindingRules.ResolvePresetForExe(games, existing, @"C:\Games\b.exe"));
    }
}

/// <summary>E17.1 settings storage: migration, round-trip, ExtensionData safety,
/// tolerant section parsing, binding preservation.</summary>
public sealed class E17SettingsGamesStorageTests
{
    private static string TempPath()
        => Path.Combine(Path.GetTempPath(), "racinghub-e17-" + Guid.NewGuid().ToString("N") + ".json");

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            if (File.Exists(path + ".bak"))
            {
                File.Delete(path + ".bak");
            }
        }
        catch (IOException)
        {
            // best-effort temp cleanup
        }
    }

    private static string GameJson(Guid id, string name, string path, Guid? presetId)
        => "{\"Id\":\"" + id + "\",\"Name\":\"" + name + "\",\"ExecutablePath\":\""
            + path.Replace("\\", "\\\\") + "\""
            + (presetId is { } p ? ",\"PresetId\":\"" + p + "\"" : string.Empty) + "}";

    [Fact]
    public void Migration_LegacyFileWithoutGames_LoadsOkWithDefaults()
    {
        string path = TempPath();
        try
        {
            File.WriteAllText(path, "{\"schemaVersion\":1,\"Language\":\"en\",\"SelectedPage\":\"main\"}");

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.Equal("en", loaded.Settings.Language);
            Assert.False(loaded.Settings.AutoApplyProfiles);
            Assert.Empty(loaded.Settings.Games);
            Assert.DoesNotContain(loaded.Warnings, w => w.Contains("Games", StringComparison.Ordinal));

            // The legacy file gains the new fields only on a real save, still schema 1.
            Assert.True(AppSettingsStore.TrySave(loaded.Settings, path, out string? error, out _), error);
            AppSettingsLoadResult reloaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, reloaded.Status);
            Assert.Empty(reloaded.Settings.Games);
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    [Fact]
    public void RoundTrip_GamesAndAutoApplyProfiles_PreservedOnceInFile()
    {
        string path = TempPath();
        try
        {
            Guid presetId = Guid.NewGuid();
            var settings = new AppSettings
            {
                Language = "en",
                AutoApplyProfiles = true,
                Games =
                [
                    new GameEntry
                    {
                        Id = Guid.NewGuid(), Name = "Assetto Corsa",
                        ExecutablePath = @"C:\Games\ac\acs.exe", PresetId = presetId,
                    },
                    new GameEntry
                    {
                        Id = Guid.NewGuid(), Name = "Assetto Corsa",
                        ExecutablePath = @"D:\Games\ac2\acs.exe",
                    },
                ],
            };

            Assert.True(AppSettingsStore.TrySave(settings, path, out string? error, out _), error);

            string raw = File.ReadAllText(path);
            Assert.Equal(1, CountOccurrences(raw, "\"Games\":"));
            Assert.Equal(1, CountOccurrences(raw, "\"AutoApplyProfiles\":"));

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.True(loaded.Settings.AutoApplyProfiles);
            Assert.Equal(2, loaded.Settings.Games.Count);
            Assert.Equal(settings.Games[0].Id, loaded.Settings.Games[0].Id);
            Assert.Equal(presetId, loaded.Settings.Games[0].PresetId);
            Assert.Equal(@"C:\Games\ac\acs.exe", loaded.Settings.Games[0].ExecutablePath);
            Assert.Equal(settings.Games[1].Id, loaded.Settings.Games[1].Id);
            Assert.Null(loaded.Settings.Games[1].PresetId);

            // No duplication through ExtensionData (load -> save -> load stays clean).
            Assert.True(loaded.Settings.ExtensionData is null
                || (!loaded.Settings.ExtensionData.ContainsKey("Games")
                    && !loaded.Settings.ExtensionData.ContainsKey("AutoApplyProfiles")));
            Assert.True(AppSettingsStore.TrySave(loaded.Settings, path, out error, out _), error);
            AppSettingsLoadResult reloaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, reloaded.Status);
            Assert.Equal(2, reloaded.Settings.Games.Count);
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    [Fact]
    public void UnknownRootProperty_StillPreservedAlongsideGames()
    {
        string path = TempPath();
        try
        {
            Guid gameId = Guid.NewGuid();
            string json = "{\"schemaVersion\":1,\"Language\":\"ru\",\"FutureThing\":123,\"Games\":["
                + GameJson(gameId, "AC", @"C:\Games\ac.exe", null) + "]}";
            File.WriteAllText(path, json);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.Single(loaded.Settings.Games);
            Assert.NotNull(loaded.Settings.ExtensionData);
            Assert.True(loaded.Settings.ExtensionData!.ContainsKey("FutureThing"));
            Assert.False(loaded.Settings.ExtensionData.ContainsKey("Games"));

            Assert.True(AppSettingsStore.TrySave(loaded.Settings, path, out string? error, out _), error);
            AppSettingsLoadResult reloaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, reloaded.Status);
            Assert.Single(reloaded.Settings.Games);
            Assert.True(reloaded.Settings.ExtensionData!.ContainsKey("FutureThing"));
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    [Fact]
    public void GamesWrongType_SectionClearedOtherSettingsIntact()
    {
        string path = TempPath();
        try
        {
            File.WriteAllText(path, "{\"schemaVersion\":1,\"Language\":\"en\",\"Games\":5}");

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.Equal("en", loaded.Settings.Language);
            Assert.Empty(loaded.Settings.Games);
            Assert.Contains(loaded.Warnings, w => w.Contains("Games", StringComparison.Ordinal));
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    [Fact]
    public void InvalidEntriesDropped_ValidEntriesKept()
    {
        string path = TempPath();
        try
        {
            Guid good1 = Guid.NewGuid(), good2 = Guid.NewGuid();
            string json = "{\"schemaVersion\":1,\"Language\":\"ru\",\"Games\":["
                + GameJson(good1, "One", @"C:\Games\a.exe", null) + ","
                + GameJson(Guid.NewGuid(), "BadPath", "relative.exe", null) + ","
                + GameJson(good2, "Two", @"C:\Games\b.exe", null) + "]}";
            File.WriteAllText(path, json);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.Equal(2, loaded.Settings.Games.Count);
            Assert.Equal(good1, loaded.Settings.Games[0].Id);
            Assert.Equal(good2, loaded.Settings.Games[1].Id);
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    [Fact]
    public void DuplicatePathInFile_SecondEntryDropped()
    {
        string path = TempPath();
        try
        {
            Guid first = Guid.NewGuid();
            string json = "{\"schemaVersion\":1,\"Language\":\"ru\",\"Games\":["
                + GameJson(first, "One", @"C:\Games\ac.exe", null) + ","
                + GameJson(Guid.NewGuid(), "Two", @"c:\GAMES\AC.EXE", null) + "]}";
            File.WriteAllText(path, json);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

            Assert.Single(loaded.Settings.Games);
            Assert.Equal(first, loaded.Settings.Games[0].Id);
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    [Fact]
    public void DanglingBinding_PreservedOnLoad()
    {
        string path = TempPath();
        try
        {
            Guid presetId = Guid.NewGuid();
            string json = "{\"schemaVersion\":1,\"Language\":\"ru\",\"Games\":["
                + GameJson(Guid.NewGuid(), "AC", @"C:\Games\ac.exe", presetId) + "]}";
            File.WriteAllText(path, json);

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.Single(loaded.Settings.Games);
            Assert.Equal(presetId, loaded.Settings.Games[0].PresetId);
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    [Fact]
    public void GamesNullAndInvalidPresetId_LoadTolerantly()
    {
        string path = TempPath();
        try
        {
            File.WriteAllText(path, "{\"schemaVersion\":1,\"Language\":\"ru\",\"Games\":null}");
            AppSettingsLoadResult nullLoaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Equal(AppSettingsLoadStatus.Ok, nullLoaded.Status);
            Assert.Empty(nullLoaded.Settings.Games);

            string json = "{\"schemaVersion\":1,\"Language\":\"ru\",\"Games\":[{\"Id\":\""
                + Guid.NewGuid() + "\",\"Name\":\"AC\",\"ExecutablePath\":\"C:\\\\Games\\\\ac.exe\","
                + "\"PresetId\":\"not-a-guid\"}]}";
            File.WriteAllText(path, json);
            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);
            Assert.Single(loaded.Settings.Games);
            Assert.Null(loaded.Settings.Games[0].PresetId);
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    [Fact]
    public void AutoApplyProfilesInvalidType_DefaultsFalseWithWarning()
    {
        string path = TempPath();
        try
        {
            File.WriteAllText(path, "{\"schemaVersion\":1,\"Language\":\"ru\",\"AutoApplyProfiles\":\"yes\"}");

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

            Assert.Equal(AppSettingsLoadStatus.Ok, loaded.Status);
            Assert.False(loaded.Settings.AutoApplyProfiles);
            Assert.Contains(loaded.Warnings, w => w.Contains("AutoApplyProfiles", StringComparison.Ordinal));
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    [Fact]
    public void TooManyGamesInFile_CappedAtMaxWithWarning()
    {
        string path = TempPath();
        try
        {
            var entries = new List<string>();
            for (int i = 0; i < GameBindingRules.MaxGames + 5; i++)
            {
                entries.Add(GameJson(Guid.NewGuid(), $"G{i}", $@"C:\Games\g{i}.exe", null));
            }

            File.WriteAllText(path, "{\"schemaVersion\":1,\"Language\":\"ru\",\"Games\":["
                + string.Join(",", entries) + "]}");

            AppSettingsLoadResult loaded = AppSettingsStore.LoadWithRecovery(path);

            Assert.Equal(GameBindingRules.MaxGames, loaded.Settings.Games.Count);
            Assert.Contains(loaded.Warnings, w => w.Contains("Games", StringComparison.Ordinal));
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    private static int CountOccurrences(string text, string needle)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }
}
