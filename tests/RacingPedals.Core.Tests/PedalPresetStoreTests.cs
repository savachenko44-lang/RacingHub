using RacingPedals.Core;

namespace RacingPedals.Core.Tests;

public sealed class PedalPresetStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pedals-store-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public PedalPresetStoreTests()
    {
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "curves-brake.txt");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static PedalCurvePreset Preset(string name) => new(name, [0, 8192, 16384, 24576, 32768, 40960, 49152, 57344, 65535]);

    [Fact]
    public void Roundtrip_SaveLoad()
    {
        var store = new PedalPresetStore(_path);
        store.Load();
        Assert.Empty(store.Items);
        Assert.False(store.LoadFailed);

        Assert.Equal(PedalPresetSaveOutcome.Saved,
            store.TrySave([Preset("A"), Preset("B")], "B", out _));

        var loaded = new PedalPresetStore(_path);
        loaded.Load();
        Assert.False(loaded.LoadFailed);
        Assert.Equal(2, loaded.Items.Count);
        Assert.Equal("B", loaded.Selected);
        Assert.Equal("A", loaded.Items[0].Name);
    }

    [Fact]
    public void StrictLoad_MissingAxmax_FailsAndBlocksSave()
    {
        File.WriteAllText(_path, "A|0,1,2,3,4,5,6,7,8\n");
        var store = new PedalPresetStore(_path);
        store.Load();
        Assert.True(store.LoadFailed);
        Assert.Equal(PedalPresetSaveOutcome.LoadFailed,
            store.TrySave([Preset("X")], "X", out _));
        // File left untouched.
        Assert.Contains("A|", File.ReadAllText(_path));
    }

    [Fact]
    public void ExternalChange_ConflictReloads()
    {
        var store = new PedalPresetStore(_path);
        store.Load();
        Assert.Equal(PedalPresetSaveOutcome.Saved, store.TrySave([Preset("A")], "A", out _));

        File.AppendAllText(_path, "# external\n");
        Assert.Equal(PedalPresetSaveOutcome.SnapshotConflict,
            store.TrySave([Preset("B")], "B", out _));
        Assert.Single(store.Items);
        Assert.Equal("A", store.Items[0].Name);
    }

    [Fact]
    public void EmptyFile_FailsAndBlocksSave_FileUnchanged()
    {
        // A zero-byte curves file is truncation/corruption, not an empty library.
        File.WriteAllText(_path, string.Empty);
        byte[] before = File.ReadAllBytes(_path);

        var store = new PedalPresetStore(_path);
        store.Load();
        Assert.True(store.LoadFailed);
        Assert.Empty(store.Items);
        Assert.Equal(string.Empty, store.Selected);
        Assert.Equal(PedalPresetSaveOutcome.LoadFailed,
            store.TrySave([Preset("X")], "X", out _));
        Assert.Equal(before, File.ReadAllBytes(_path));
    }

    [Fact]
    public void D33_TrySave_InvalidInput_RejectedWithoutWrite()
    {
        var store = new PedalPresetStore(_path);
        store.Load();
        Assert.Equal(PedalPresetSaveOutcome.Saved, store.TrySave([Preset("A")], "A", out _));
        byte[] before = File.ReadAllBytes(_path);

        Assert.Equal(PedalPresetSaveOutcome.InvalidInput,
            store.TrySave([Preset("Bad|Name")], "A", out _));
        Assert.Equal(PedalPresetSaveOutcome.InvalidInput,
            store.TrySave([Preset(" Bad")], "A", out _));
        Assert.Equal(PedalPresetSaveOutcome.InvalidInput,
            store.TrySave([Preset("A"), Preset("a")], "A", out _));
        Assert.Equal(PedalPresetSaveOutcome.InvalidInput,
            store.TrySave([new PedalCurvePreset("A", [0, 1, 2])], "A", out _));
        Assert.Equal(PedalPresetSaveOutcome.InvalidInput,
            store.TrySave([new PedalCurvePreset("A", [0, 1, 2, 3, 4, 5, 6, 7, 70000])], "A", out _));
        Assert.Equal(PedalPresetSaveOutcome.InvalidInput,
            store.TrySave([Preset("A")], "A|B", out _));
        Assert.Equal(PedalPresetSaveOutcome.InvalidInput,
            store.TrySave([Preset("A")], "A\nB", out _));
        Assert.Equal(PedalPresetSaveOutcome.InvalidInput,
            store.TrySave([Preset("A")], " A ", out _));

        Assert.Equal(before, File.ReadAllBytes(_path));
        Assert.Single(store.Items);
        Assert.Equal("A", store.Selected);
    }

    [Fact]
    public void D33_TrySave_UnknownLegacySelected_StillAccepted()
    {
        var store = new PedalPresetStore(_path);
        store.Load();
        Assert.Equal(PedalPresetSaveOutcome.Saved,
            store.TrySave([Preset("A")], "LegacySelection", out _));

        var loaded = new PedalPresetStore(_path);
        loaded.Load();
        Assert.False(loaded.LoadFailed);
        Assert.Equal("LegacySelection", loaded.Selected);
    }

    [Fact]
    public void D33_TrySave_LongLegacyName_StillAccepted()
    {
        string longName = new('L', 90);
        var store = new PedalPresetStore(_path);
        store.Load();
        Assert.Equal(PedalPresetSaveOutcome.Saved,
            store.TrySave([Preset(longName)], longName, out _));

        var loaded = new PedalPresetStore(_path);
        loaded.Load();
        Assert.False(loaded.LoadFailed);
        Assert.Equal(longName, Assert.Single(loaded.Items).Name);
    }

    [Theory]
    [InlineData("plain", true)]
    [InlineData("with|pipe", false)]
    [InlineData("# axmax=wet", false)]
    [InlineData("# selected=A", false)]
    [InlineData("", false)]
    [InlineData("  trimmed  ", true)]
    public void NameValidation_Rules(string name, bool expected)
    {
        Assert.Equal(expected, PedalPresetStore.IsValidPresetName(name, out string trimmed));
        if (expected && name.Trim().Length > 0) Assert.Equal(name.Trim(), trimmed);
    }
}
