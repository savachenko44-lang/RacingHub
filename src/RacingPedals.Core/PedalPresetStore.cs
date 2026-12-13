using System.Globalization;
using System.Text;

namespace RacingPedals.Core;

public sealed record PedalCurvePreset(string Name, int[] Points);

public enum PedalPresetSaveOutcome
{
    Saved,
    LoadFailed,
    Busy,
    SnapshotConflict,
    MutexFailed,
    IoFailed,
}

/// <summary>
/// Curve-preset file store per pedal, ported from the original PresetStore
/// logic unchanged: strict whole-file load (`# axmax=65535` required,
/// duplicates rejected), FNV-1a snapshot hash, per-path mutex, temp file +
/// recheck + atomic replace, a failed load blocks every save. The file path
/// is injected (Racing Hub stores under %LOCALAPPDATA%\RacingHub\pedals).
/// </summary>
public sealed class PedalPresetStore(string path)
{
    public string FilePath { get; } = Path.GetFullPath(path);

    public List<PedalCurvePreset> Items { get; private set; } = [];

    public string Selected { get; private set; } = "";

    public string? Hash { get; private set; }

    public bool LoadFailed { get; private set; }

    public string? LoadError { get; private set; }

    private void FailLoad(string? hash, string error)
    {
        Items = [];
        Selected = "";
        Hash = hash;
        LoadFailed = true;
        LoadError = error;
    }

    private static bool TryReadBytes(string path, out byte[]? bytes)
    {
        try { bytes = File.ReadAllBytes(path); return true; }
        catch (FileNotFoundException) { bytes = null; return false; }
        catch (DirectoryNotFoundException) { bytes = null; return false; }
    }

    private static string HashBytes(byte[] data)
    {
        unchecked
        {
            ulong h = 1469598103934665603UL;
            foreach (byte b in data) { h ^= b; h *= 1099511628211UL; }
            return h.ToString("x16", CultureInfo.InvariantCulture);
        }
    }

    private static bool SnapshotMatches(string? expectedHash, bool exists, byte[]? bytes)
    {
        if (expectedHash is null) return !exists;
        return exists && bytes is not null && HashBytes(bytes) == expectedHash;
    }

    public void Load()
    {
        try
        {
            if (!TryReadBytes(FilePath, out byte[]? bytes))
            {
                Items = []; Selected = ""; Hash = null; LoadFailed = false; LoadError = null;
                return;
            }

            string hash = HashBytes(bytes!);
            if (bytes!.Length == 0)
            {
                Items = []; Selected = ""; Hash = hash; LoadFailed = false; LoadError = null;
                return;
            }

            string text;
            try { text = new UTF8Encoding(false, true).GetString(bytes); }
            catch (Exception ex)
            {
                FailLoad(hash, "UTF-8: " + ex.Message);
                return;
            }

            if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
            var items = new List<PedalCurvePreset>();
            string selected = "";
            string? error = null;
            bool sawAxmax = false, sawSelected = false;
            using (var reader = new StringReader(text))
            {
                string? raw;
                while (error is null && (raw = reader.ReadLine()) is not null)
                {
                    string line = raw.Trim();
                    if (line.Length == 0) continue;
                    const string selection = "# selected=";
                    if (line.StartsWith(selection, StringComparison.Ordinal))
                    {
                        if (sawSelected) { error = "duplicate # selected="; break; }
                        sawSelected = true;
                        selected = line[selection.Length..].Trim();
                        if (selected.Contains('|')) error = "invalid # selected=";
                        continue;
                    }

                    if (line.StartsWith("# axmax=", StringComparison.Ordinal))
                    {
                        if (sawAxmax) { error = "duplicate # axmax="; break; }
                        sawAxmax = true;
                        string v = line[8..].Trim();
                        if (!int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ax) ||
                            ax != PedalProtocol.AxisMax)
                            error = "incompatible axmax";
                        continue;
                    }

                    int bar = line.IndexOf('|');
                    if (bar < 0 && line.StartsWith('#')) continue;
                    if (bar <= 0) { error = "damaged line: " + line; break; }
                    string name = line[..bar].Trim();
                    if (name.Length == 0 || !PedalProtocol.TryPoints(line[(bar + 1)..], out int[] pts))
                    {
                        error = "damaged line: " + line;
                        break;
                    }

                    if (items.Exists(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        error = "duplicate name: " + name;
                        break;
                    }

                    items.Add(new PedalCurvePreset(name, pts));
                }
            }

            if (error is null && !sawAxmax) error = "missing # axmax=";
            if (error is not null)
            {
                FailLoad(hash, error);
                return;
            }

            Items = items;
            Selected = selected;
            Hash = hash;
            LoadFailed = false;
            LoadError = null;
        }
        catch (Exception ex)
        {
            FailLoad(null, FilePath + ": " + ex.Message);
        }
    }

    private static string MutexName(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); } catch { full = path; }
        full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        return "RacingPedals.Presets." + HashBytes(new UTF8Encoding(false).GetBytes(full));
    }

    /// <summary>Atomically saves the whole list. On SnapshotConflict the store
    /// has already reloaded from disk (original behaviour); the caller should
    /// refresh its list. The in-memory model changes only on success.</summary>
    public PedalPresetSaveOutcome TrySave(IReadOnlyList<PedalCurvePreset> items, string selected, out string? detail)
    {
        detail = null;
        Mutex? mutex = null;
        bool acquired = false;
        string? temporary = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            try { mutex = new Mutex(false, MutexName(FilePath)); }
            catch (Exception ex)
            {
                detail = ex.Message;
                return PedalPresetSaveOutcome.MutexFailed;
            }

            try { acquired = mutex.WaitOne(2000); }
            catch (AbandonedMutexException) { acquired = true; }
            catch (Exception ex)
            {
                detail = ex.Message;
                return PedalPresetSaveOutcome.MutexFailed;
            }

            if (!acquired) return PedalPresetSaveOutcome.Busy;
            try
            {
                if (LoadFailed)
                {
                    detail = LoadError;
                    return PedalPresetSaveOutcome.LoadFailed;
                }

                bool exists = TryReadBytes(FilePath, out byte[]? current);
                if (!SnapshotMatches(Hash, exists, current))
                {
                    Load();
                    return PedalPresetSaveOutcome.SnapshotConflict;
                }

                temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                var lines = new List<string>
                {
                    "# Racing Pedals — пресеты кастомных кривых (9 точек, 0..65535)",
                    "# axmax=65535",
                    "# selected=" + selected,
                };
                foreach (var p in items)
                    lines.Add(p.Name + "|" + string.Join(",", Array.ConvertAll(p.Points, x => x.ToString(CultureInfo.InvariantCulture))));
                File.WriteAllLines(temporary, lines, new UTF8Encoding(false));
                byte[] written = File.ReadAllBytes(temporary);

                bool beforeExists = TryReadBytes(FilePath, out byte[]? before);
                if (!SnapshotMatches(Hash, beforeExists, before))
                {
                    Load();
                    return PedalPresetSaveOutcome.SnapshotConflict;
                }

                if (beforeExists) File.Replace(temporary, FilePath, null);
                else File.Move(temporary, FilePath);
                temporary = null;
                Items = [.. items];
                Selected = selected;
                Hash = HashBytes(written);
                LoadFailed = false;
                LoadError = null;
                return PedalPresetSaveOutcome.Saved;
            }
            finally
            {
                if (temporary is not null)
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
                }

                try { mutex.ReleaseMutex(); } catch { }
                acquired = false;
            }
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return PedalPresetSaveOutcome.IoFailed;
        }
        finally
        {
            if (temporary is not null)
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            }

            if (acquired)
            {
                try { mutex?.ReleaseMutex(); } catch { }
            }

            mutex?.Dispose();
        }
    }

    /// <summary>Preset-name rules for the Hub dialog (OQ-2): the original
    /// length/control rules plus rejection of '|' and the '# axmax=' prefix
    /// (a name the original file parser would misread).</summary>
    public static bool IsValidPresetName(string? name, out string trimmed)
    {
        trimmed = name?.Trim() ?? string.Empty;
        return trimmed.Length is >= 1 and <= 80 &&
            !trimmed.Any(char.IsControl) &&
            !trimmed.Contains('|') &&
            !trimmed.StartsWith("# axmax=", StringComparison.Ordinal);
    }
}
