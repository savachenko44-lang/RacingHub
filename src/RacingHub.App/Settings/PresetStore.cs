using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;

namespace RacingHub.App.Settings;

/// <summary>
/// Local preset library persistence (E9 stage 2): one atomic JSON file
/// (%LOCALAPPDATA%\RacingHub\presets.json) plus single-preset export/import
/// files. Strict validation (size limit, schema version, unknown/duplicate
/// properties, exact catalog values) — an invalid file is rejected whole;
/// a corrupt library file is never overwritten and blocks mutations until the
/// load succeeds again in a new store instance. No device/license dependence:
/// import/export work offline.
/// </summary>
public sealed class PresetStore
{
    public const int SchemaVersion = 1;
    public const int MaxFileBytes = 1024 * 1024;
    public const int MaxPresets = 256;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
    };

    private readonly string _path;
    private bool _loadFailed;

    public PresetStore(string? path = null)
    {
        _path = Path.GetFullPath(path ?? DefaultPath);
    }

    public static string DefaultPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RacingHub", "presets.json");

    public string FilePath => _path;

    public bool LoadFailed => _loadFailed;

    public sealed record LoadResult(IReadOnlyList<DevicePreset> Presets, bool Failed);

    /// <summary>Loads the library. A missing file is a normal empty library; any
    /// malformed/oversized/invalid content sets the load-failed state.</summary>
    public LoadResult Load()
    {
        if (!File.Exists(_path))
        {
            _loadFailed = false;
            return new LoadResult([], false);
        }

        string? error = TryReadJson(_path, out string json);
        if (error is not null || !TryParseLibrary(json, out IReadOnlyList<DevicePreset> presets))
        {
            _loadFailed = true;
            return new LoadResult([], true);
        }

        _loadFailed = false;
        return new LoadResult(presets, false);
    }

    /// <summary>Atomically replaces the whole library (temp file in the same
    /// directory, flush, move-overwrite — the AppSettingsStore pattern).
    /// Refused while the load failed, so a corrupt file is never clobbered.</summary>
    public bool TrySaveAll(IReadOnlyList<DevicePreset> presets, out string? errorToken)
    {
        errorToken = null;
        if (_loadFailed)
        {
            errorToken = "load-failed";
            return false;
        }
        if (presets.Count > MaxPresets)
        {
            errorToken = "too-many";
            return false;
        }
        if (presets.Select(p => p.Id).Distinct().Count() != presets.Count
            || presets.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != presets.Count)
        {
            errorToken = "invalid";
            return false;
        }

        var root = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["presets"] = new JsonArray([.. presets.Select(SerializeLibraryPreset)]),
        };
        return TryWriteAtomic(_path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), out errorToken);
    }

    /// <summary>Reads one exported preset file with full strict validation.
    /// On success <paramref name="preset"/> carries a fresh Id (the export file
    /// intentionally contains none).</summary>
    public bool TryReadPresetFile(string path, out DevicePreset? preset, out string? errorToken)
    {
        preset = null;
        string? error = TryReadJson(path, out string json);
        if (error is not null)
        {
            errorToken = error;
            return false;
        }

        if (!TryParsePresetObject(json, out string name, out List<PresetFieldValue> values))
        {
            errorToken = "invalid";
            return false;
        }

        try
        {
            preset = DevicePreset.Create(Guid.NewGuid(), name, values);
        }
        catch (ArgumentException)
        {
            errorToken = "invalid";
            return false;
        }

        errorToken = null;
        return true;
    }

    /// <summary>Writes one preset as a standalone export file (no Id, no device
    /// identifiers — only schemaVersion/name/values).</summary>
    public bool TryWritePresetFile(string path, DevicePreset preset, out string? errorToken)
    {
        var root = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["name"] = preset.Name,
            ["values"] = SerializeValues(preset),
        };
        return TryWriteAtomic(
            Path.GetFullPath(path),
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            out errorToken);
    }

    /// <summary>Sanitizes a preset name into a safe suggested export file name.</summary>
    public static string SuggestExportFileName(string presetName)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string cleaned = new string(presetName.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        if (cleaned.Length == 0)
        {
            cleaned = "preset";
        }

        if (cleaned.Length > 80)
        {
            cleaned = cleaned[..80].TrimEnd(' ', '.');
        }

        return cleaned + ".json";
    }

    // ---------- serialization ----------

    private static JsonObject SerializeValues(DevicePreset preset)
    {
        var values = new JsonObject();
        foreach (PresetFieldValue value in preset.Values)
        {
            values[value.Field.ToString()] = value.Value;
        }

        return values;
    }

    private static JsonObject SerializeLibraryPreset(DevicePreset preset) => new()
    {
        ["id"] = preset.Id.ToString("D"),
        ["name"] = preset.Name,
        ["values"] = SerializeValues(preset),
    };

    private static bool TryWriteAtomic(string fullPath, string json, out string? errorToken)
    {
        errorToken = null;
        string directory = Path.GetDirectoryName(fullPath) ?? ".";
        string tempPath = Path.Combine(directory, "." + Path.GetFileName(fullPath) + ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            errorToken = "io";
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (IOException)
            {
                // best-effort temp cleanup
            }
        }
    }

    // ---------- strict parsing ----------

    private static string? TryReadJson(string path, out string json)
    {
        json = string.Empty;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return "io";
            }
            if (info.Length > MaxFileBytes)
            {
                return "too-large";
            }

            json = File.ReadAllText(path, Encoding.UTF8);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return "io";
        }
    }

    private static bool TryParseLibrary(string json, out IReadOnlyList<DevicePreset> presets)
    {
        presets = [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json, DocumentOptions);
            JsonElement root = doc.RootElement;
            if (!TryExactProperties(root, out Dictionary<string, JsonElement> props, "schemaVersion", "presets")
                || !IsSchemaVersion(props["schemaVersion"])
                || props["presets"].ValueKind != JsonValueKind.Array
                || props["presets"].GetArrayLength() > MaxPresets)
            {
                return false;
            }

            var list = new List<DevicePreset>();
            var ids = new HashSet<Guid>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement item in props["presets"].EnumerateArray())
            {
                if (!TryExactProperties(item, out Dictionary<string, JsonElement> entry, "id", "name", "values")
                    || entry["id"].ValueKind != JsonValueKind.String
                    || !Guid.TryParse(entry["id"].GetString(), out Guid id)
                    || !ids.Add(id)
                    || entry["name"].ValueKind != JsonValueKind.String
                    || !TryParseName(entry["name"].GetString(), out string name)
                    || !names.Add(name)
                    || !TryParseValues(entry["values"], out List<PresetFieldValue> values))
                {
                    return false;
                }

                list.Add(DevicePreset.Create(id, name, values));
            }

            presets = list;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    private static bool TryParsePresetObject(string json, out string name, out List<PresetFieldValue> values)
    {
        name = string.Empty;
        values = [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json, DocumentOptions);
            JsonElement root = doc.RootElement;
            return TryExactProperties(root, out Dictionary<string, JsonElement> props, "schemaVersion", "name", "values")
                && IsSchemaVersion(props["schemaVersion"])
                && props["name"].ValueKind == JsonValueKind.String
                && TryParseName(props["name"].GetString(), out name)
                && TryParseValues(props["values"], out values);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsSchemaVersion(JsonElement element)
        => element.ValueKind == JsonValueKind.Number
            && element.TryGetInt64(out long version)
            && version == SchemaVersion;

    private static bool TryParseName(string? raw, out string name)
    {
        name = raw?.Trim() ?? string.Empty;
        return DevicePreset.IsValidName(raw, out name);
    }

    /// <summary>Exactly the given properties: no missing, no unknown, no duplicates.</summary>
    private static bool TryExactProperties(JsonElement element, out Dictionary<string, JsonElement> props, params string[] expected)
    {
        props = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!expected.Contains(property.Name, StringComparer.Ordinal) || !props.TryAdd(property.Name, property.Value))
            {
                return false;
            }
        }

        return props.Count == expected.Length;
    }

    private static bool TryParseValues(JsonElement element, out List<PresetFieldValue> values)
    {
        values = [];
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name)
                || !Enum.TryParse<FieldId>(property.Name, ignoreCase: false, out FieldId field)
                || !Enum.IsDefined(field)
                || property.Name != field.ToString()
                || !PresetFieldSet.IsPresetField(field)
                || property.Value.ValueKind != JsonValueKind.Number
                || !property.Value.TryGetInt64(out long value))
            {
                return false;
            }

            try
            {
                FieldCatalog.Get(field).ValidateSemanticValue(0, value);
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
            {
                return false;
            }

            values.Add(new PresetFieldValue(field, value));
        }

        return values.Count > 0;
    }
}
