using System.IO;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using RacingHub.App.Settings;

namespace RacingHub.App.Tests;

/// <summary>E9 stage 2 store tests: atomic library persistence + strict
/// import/export validation. Temp directories only.</summary>
public sealed class PresetStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RacingHubPresetStoreTests-" + Guid.NewGuid().ToString("N"));
    private readonly string _libraryPath;

    public PresetStoreTests()
    {
        Directory.CreateDirectory(_dir);
        _libraryPath = Path.Combine(_dir, "presets.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static DevicePreset FullPreset(string name = "Full")
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.MotionRange, 540), new(FieldId.TotalEffectStrength, 65),
            new(FieldId.IntegratedSpringStrength, 0), new(FieldId.StaticDampeningStrength, 2),
            new(FieldId.DynamicDampeningStrength, 12), new(FieldId.SoftStopRange, 10),
            new(FieldId.SoftStopStrength, 100), new(FieldId.SoftStopDampeningStrength, 0),
            new(FieldId.DirectXSpringStrength, 0), new(FieldId.DirectXConstantStrength, 100),
            new(FieldId.DirectXPeriodicStrength, 30), new(FieldId.DirectXConstantDirection, -1),
            new(FieldId.PowerLimit, 50),
        ]);

    private static DevicePreset SubsetPreset(string name = "Subset")
        => DevicePreset.Create(Guid.NewGuid(), name,
        [
            new(FieldId.MotionRange, 720), new(FieldId.StaticDampeningStrength, 5),
        ]);

    [Fact]
    public void Load_MissingFile_EmptyNotFailed()
    {
        var store = new PresetStore(_libraryPath);
        PresetStore.LoadResult result = store.Load();
        Assert.False(result.Failed);
        Assert.Empty(result.Presets);
    }

    [Fact]
    public void SaveAll_ThenLoad_RoundTripsSubsetsAndIds()
    {
        var store = new PresetStore(_libraryPath);
        DevicePreset full = FullPreset();
        DevicePreset subset = SubsetPreset();
        Assert.True(store.TrySaveAll([full, subset], out string? error), error);

        PresetStore.LoadResult loaded = new PresetStore(_libraryPath).Load();
        Assert.False(loaded.Failed);
        Assert.Equal(2, loaded.Presets.Count);
        Assert.Equal(full.Id, loaded.Presets[0].Id);
        Assert.Equal(13, loaded.Presets[0].Values.Length);
        Assert.Equal(65, loaded.Presets[0].GetValue(FieldId.TotalEffectStrength));
        Assert.Equal(subset.Id, loaded.Presets[1].Id);
        Assert.Equal(2, loaded.Presets[1].Values.Length);
        Assert.Equal(720, loaded.Presets[1].GetValue(FieldId.MotionRange));
    }

    [Fact]
    public void SaveAll_LeavesNoTempFiles()
    {
        var store = new PresetStore(_libraryPath);
        Assert.True(store.TrySaveAll([FullPreset()], out _));
        Assert.DoesNotContain(Directory.GetFiles(_dir), f => Path.GetFileName(f).Contains(".tmp-"));
    }

    [Fact]
    public void Load_CorruptFile_FailsAndSaveRefused_FileUnchanged()
    {
        File.WriteAllText(_libraryPath, "{not json");
        byte[] before = File.ReadAllBytes(_libraryPath);

        var store = new PresetStore(_libraryPath);
        PresetStore.LoadResult result = store.Load();
        Assert.True(result.Failed);
        Assert.Empty(result.Presets);
        Assert.False(store.TrySaveAll([SubsetPreset()], out _));
        Assert.Equal(before, File.ReadAllBytes(_libraryPath));
    }

    [Fact]
    public void ExternalChange_ValidFile_ConflictRefusesSave_AndReloadsDiskState()
    {
        DevicePreset matching = FullPreset("External");
        DevicePreset added = FullPreset("External Added");

        var store = new PresetStore(_libraryPath);
        Assert.True(store.TrySaveAll([matching], out string? firstError), firstError);

        // Another writer (external tool/import) replaced the library with a
        // valid but different version; the in-memory snapshot is stale.
        var external = new PresetStore(_libraryPath);
        Assert.True(external.TrySaveAll([matching, added], out string? externalError), externalError);
        byte[] before = File.ReadAllBytes(_libraryPath);

        Assert.False(store.TrySaveAll([matching, added], out string? error));
        Assert.Equal("conflict", error);
        // The save was not applied and the file was not rewritten.
        Assert.Equal(before, File.ReadAllBytes(_libraryPath));

        // The store reloaded the on-disk version and now offers it again.
        PresetStore.LoadResult reloaded = store.Load();
        Assert.False(reloaded.Failed);
        Assert.Equal(2, reloaded.Presets.Count);
        Assert.Equal(added.Id, reloaded.Presets[1].Id);
    }

    [Fact]
    public void LoadedMissing_ExternallyCreatedFile_ConflictRefusesSave()
    {
        // Baseline was "missing" at load; a library created externally afterwards
        // must be treated as a conflict, not silently overwritten (audit A P2).
        var store = new PresetStore(_libraryPath);
        Assert.False(store.Load().Failed);

        DevicePreset external = FullPreset("External");
        var externalStore = new PresetStore(_libraryPath);
        Assert.True(externalStore.TrySaveAll([external], out string? externalError), externalError);
        byte[] before = File.ReadAllBytes(_libraryPath);

        Assert.False(store.TrySaveAll([FullPreset("Mine")], out string? error));
        Assert.Equal("conflict", error);
        Assert.Equal(before, File.ReadAllBytes(_libraryPath));

        PresetStore.LoadResult reloaded = store.Load();
        Assert.False(reloaded.Failed);
        Assert.Single(reloaded.Presets);
        Assert.Equal("External", reloaded.Presets[0].Name);
    }

    [Fact]
    public void Load_DuplicateNamesInFile_Fails()
    {
        string id1 = Guid.NewGuid().ToString("D");
        string id2 = Guid.NewGuid().ToString("D");
        File.WriteAllText(_libraryPath,
            "{\"schemaVersion\":1,\"presets\":[" +
            "{\"id\":\"" + id1 + "\",\"name\":\"Same\",\"values\":{\"TotalEffectStrength\":10}}," +
            "{\"id\":\"" + id2 + "\",\"name\":\"same\",\"values\":{\"PowerLimit\":20}}]}");
        Assert.True(new PresetStore(_libraryPath).Load().Failed);
    }

    [Fact]
    public void D21_Load_InvalidUtf8_FailsAndSaveRefused_FileUnchanged()
    {
        string id = Guid.NewGuid().ToString("D");
        string prefix = "{\"schemaVersion\":1,\"presets\":[{\"id\":\"" + id +
                        "\",\"name\":\"Bad";
        string suffix = "\",\"values\":{\"TotalEffectStrength\":10}}]}";
        byte[] bytes = [.. System.Text.Encoding.UTF8.GetBytes(prefix), 0xFF, .. System.Text.Encoding.UTF8.GetBytes(suffix)];
        File.WriteAllBytes(_libraryPath, bytes);

        var store = new PresetStore(_libraryPath);
        PresetStore.LoadResult result = store.Load();

        Assert.True(result.Failed);
        Assert.Empty(result.Presets);
        Assert.False(store.TrySaveAll([SubsetPreset()], out string? error));
        Assert.Equal("load-failed", error);
        Assert.Equal(bytes, File.ReadAllBytes(_libraryPath));
    }

    [Fact]
    public void D21_Import_InvalidUtf8_Rejected()
    {
        string path = Path.Combine(_dir, "bad-utf8.json");
        string prefix = "{\"schemaVersion\":1,\"name\":\"Bad";
        string suffix = "\",\"values\":{\"TotalEffectStrength\":10}}";
        File.WriteAllBytes(path, [.. System.Text.Encoding.UTF8.GetBytes(prefix), 0xC3, .. System.Text.Encoding.UTF8.GetBytes(suffix)]);

        var store = new PresetStore(_libraryPath);
        Assert.False(store.TryReadPresetFile(path, out DevicePreset? preset, out string? token));
        Assert.Null(preset);
        Assert.Equal("invalid-utf8", token);
    }

    [Fact]
    public void D21_Utf8Bom_StillAcceptedForLibraryAndImport()
    {
        string id = Guid.NewGuid().ToString("D");
        string libraryJson = "{\"schemaVersion\":1,\"presets\":[{\"id\":\"" + id +
                             "\",\"name\":\"BomPreset\",\"values\":{\"TotalEffectStrength\":10}}]}";
        byte[] bom = System.Text.Encoding.UTF8.GetPreamble();
        File.WriteAllBytes(_libraryPath, [.. bom, .. System.Text.Encoding.UTF8.GetBytes(libraryJson)]);

        var store = new PresetStore(_libraryPath);
        PresetStore.LoadResult loaded = store.Load();
        Assert.False(loaded.Failed);
        Assert.Equal("BomPreset", Assert.Single(loaded.Presets).Name);

        string importPath = Path.Combine(_dir, "bom-import.json");
        string importJson = "{\"schemaVersion\":1,\"name\":\"BomImport\",\"values\":{\"PowerLimit\":33}}";
        File.WriteAllBytes(importPath, [.. bom, .. System.Text.Encoding.UTF8.GetBytes(importJson)]);
        Assert.True(store.TryReadPresetFile(importPath, out DevicePreset? preset, out string? error), error);
        Assert.Equal("BomImport", preset!.Name);
    }

    [Fact]
    public void Export_ThenImport_RoundTripsValuesWithFreshId()
    {
        var store = new PresetStore(_libraryPath);
        DevicePreset preset = SubsetPreset("RoundTrip");
        string path = Path.Combine(_dir, "export.json");
        Assert.True(store.TryWritePresetFile(path, preset, out string? werr), werr);

        string text = File.ReadAllText(path);
        Assert.DoesNotContain("\"id\"", text);
        Assert.True(store.TryReadPresetFile(path, out DevicePreset? imported, out string? rerr), rerr);
        Assert.Equal("RoundTrip", imported!.Name);
        Assert.NotEqual(preset.Id, imported.Id);
        Assert.Equal(720, imported.GetValue(FieldId.MotionRange));
        Assert.Equal(5, imported.GetValue(FieldId.StaticDampeningStrength));
    }

    [Theory]
    [InlineData("{\"schemaVersion\":1,\"schemaVersion\":1,\"name\":\"X\",\"values\":{\"TotalEffectStrength\":10}}", "duplicate top-level key")]
    [InlineData("{\"schemaVersion\":2,\"name\":\"X\",\"values\":{\"TotalEffectStrength\":10}}", "unsupported schema")]
    [InlineData("{\"schemaVersion\":1,\"name\":\"X\",\"values\":{\"TotalEffectStrength\":10},\"extra\":true}", "unknown property")]
    [InlineData("{\"schemaVersion\":1,\"name\":\"X\",\"values\":{\"PGain\":10}}", "field outside preset universe")]
    [InlineData("{\"schemaVersion\":1,\"name\":\"X\",\"values\":{\"TotalEffectStrength\":101}}", "out of catalog range")]
    [InlineData("{\"schemaVersion\":1,\"name\":\"X\",\"values\":{\"TotalEffectStrength\":60.5}}", "non-integer value")]
    [InlineData("{\"schemaVersion\":1,\"name\":\"X\",\"values\":{}}", "empty values")]
    [InlineData("{\"schemaVersion\":1,\"name\":\"X\",\"values\":{\"TotalEffectStrength\":\"60\"}}", "string value")]
    [InlineData("{\"schemaVersion\":1,\"name\":\"\",\"values\":{\"TotalEffectStrength\":10}}", "empty name")]
    [InlineData("{\"schemaVersion\":1,\"name\":\"X\",\"values\":{\"MotionRange\":90}}", "below catalog minimum")]
    [InlineData("not json at all", "not json")]
    public void Import_InvalidFiles_RejectedWholly(string json, string _case)
    {
        string path = Path.Combine(_dir, "bad.json");
        File.WriteAllText(path, json);
        var store = new PresetStore(_libraryPath);
        Assert.False(store.TryReadPresetFile(path, out DevicePreset? preset, out string? token));
        Assert.Null(preset);
        Assert.Equal("invalid", token);
        Assert.False(string.IsNullOrEmpty(_case));
    }

    [Fact]
    public void Import_OversizedFile_RejectedTooLarge()
    {
        string path = Path.Combine(_dir, "big.json");
        File.WriteAllBytes(path, new byte[PresetStore.MaxFileBytes + 1]);
        var store = new PresetStore(_libraryPath);
        Assert.False(store.TryReadPresetFile(path, out _, out string? token));
        Assert.Equal("too-large", token);
    }

    [Fact]
    public void Import_SingleFieldSubset_IsAccepted()
    {
        string path = Path.Combine(_dir, "one.json");
        File.WriteAllText(path, "{\"schemaVersion\":1,\"name\":\"One\",\"values\":{\"PowerLimit\":33}}");
        var store = new PresetStore(_libraryPath);
        Assert.True(store.TryReadPresetFile(path, out DevicePreset? preset, out _));
        Assert.Single(preset!.Values);
        Assert.Equal(33, preset.GetValue(FieldId.PowerLimit));
    }

    [Fact]
    public void SuggestExportFileName_SanitizesInvalidChars()
    {
        Assert.Equal("a_b_c_.json", PresetStore.SuggestExportFileName("a/b:c*"));
        Assert.Equal("preset.json", PresetStore.SuggestExportFileName("..."));
        Assert.EndsWith(".json", PresetStore.SuggestExportFileName("My Preset"));
    }
}
