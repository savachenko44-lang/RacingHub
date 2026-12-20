using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FFBeast.Core.Settings;

namespace RacingHub.App.Settings;

/// <summary>
/// Startup navigation policy (owner decision 2026-12-11, NAV-01): every launch
/// opens the Home page; the previously saved selected page is ignored and page
/// changes are not persisted. Window placement, language and other settings are
/// still saved/restored as before.
/// </summary>
public static class StartupNavigation
{
    public const string HomePageKey = "main";

    /// <summary>Always returns Home, regardless of any previously saved page value.</summary>
    public static string ResolveInitialPage(string? savedPage) => HomePageKey;
}

/// <summary>
/// E15.3 first-run policy: the compact welcome window is shown only for a
/// clean install — the settings file is missing and the completion flag was
/// never persisted. Every existing profile (update from 0.3.0/E13, .bak
/// restore, corrupt-file recovery, unsupported schema) loads with a
/// non-Missing status, so it never re-shows the welcome. Pure function of
/// the load result, unit-testable without launching the app.
/// </summary>
public static class FirstRunPolicy
{
    public static bool NeedsWelcome(AppSettingsLoadStatus status, bool hasCompletedFirstRun) =>
        status == AppSettingsLoadStatus.Missing && !hasCompletedFirstRun;
}

/// <summary>Persisted shell settings: language, selected page (legacy, ignored at startup since NAV-01), window placement (E8.1).</summary>
public sealed class AppSettings
{
    /// <summary>Schema version. Missing in 0.3.0 files is treated as 1.</summary>
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    public string Language { get; set; } = "ru";
    public string SelectedPage { get; set; } = "main";
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool WindowMaximized { get; set; } = true;
    public bool HasWindowPlacement { get; set; }

    /// <summary>Local-only motor torque estimate input for the Main page (D01); never sent to the device.</summary>
    public double MotorMaxTorqueNm { get; set; } = 15.0;

    /// <summary>Last successfully connected pedals COM port (E10 OQ-3); null on first run.</summary>
    public string? PedalsLastPortName { get; set; }

    // E15.1: behavior options stay in schema 1. Missing in 0.3.0/E13 files
    // means false; the application of these options lands in E15.2/E15.3.
    public bool HasCompletedFirstRun { get; set; }
    public bool StartWithWindows { get; set; }
    public bool StartInTray { get; set; }
    public bool MinimizeToTray { get; set; }
    public bool CloseToTray { get; set; }

    // E16: wheel-centering assignments. Null = unassigned. Omitted while null so
    // existing settings files stay byte-compatible; invalid values are cleared on load/save.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WheelCenterKeyboardHotkey { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WheelCenterControllerDeviceId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WheelCenterControllerButton { get; set; }

    // E17: automatic-profiles master switch (persisted only in E17; behavior
    // lands in E18) and the user games list with optional preset bindings.
    // Missing in older (0.3.0/E13–E16) files means false / empty.
    public bool AutoApplyProfiles { get; set; }

    public List<GameEntry> Games { get; set; } = [];

    /// <summary>Unknown settings properties are preserved and written back unchanged.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public enum AppSettingsLoadStatus
{
    Ok,
    Missing,
    Corrupt,
    UnsupportedSchema,
    ReadError,
}

/// <summary>Result of loading settings, including recovery/quarantine information.</summary>
public sealed record AppSettingsLoadResult(
    AppSettings Settings,
    AppSettingsLoadStatus Status,
    string? CorruptPath,
    string? BackupPath,
    bool HasValidBackup,
    bool BlocksWrites,
    IReadOnlyList<string> Warnings)
{
    public bool NeedsRecovery => Status == AppSettingsLoadStatus.Corrupt && CorruptPath is not null;
}

public static class AppSettingsStore
{
    private const int MaxFileBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DefaultPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RacingHub", "settings.json");

    /// <summary>
    /// Loads settings without ever silently replacing a corrupt/unsupported file.
    /// Missing is a normal first run. Corrupt files are copied to a quarantine
    /// path; a valid .bak is reported for explicit recovery. No file is rewritten.
    /// </summary>
    public static AppSettingsLoadResult LoadWithRecovery(string? path = null)
    {
        string fullPath = Path.GetFullPath(path ?? DefaultPath);
        string backupPath = fullPath + ".bak";

        if (!File.Exists(fullPath))
        {
            return new(new AppSettings(), AppSettingsLoadStatus.Missing, null, null, false, false,
                new List<string>());
        }

        if (!TryReadText(fullPath, out string json, out string? readError))
        {
            string? quarantineCopy = TryQuarantineCopy(fullPath);
            if (quarantineCopy is null)
            {
                return new(new AppSettings(), AppSettingsLoadStatus.ReadError, null,
                    File.Exists(backupPath) ? backupPath : null, false, true,
                    new[] { "Не удалось прочитать settings.json; перезапись отключена." });
            }

            if (TryParseFile(backupPath, out AppSettings backup, out List<string>? backupWarnings, out bool backupUnsupported, out _)
                && !backupUnsupported)
            {
                return new(backup, AppSettingsLoadStatus.Corrupt, quarantineCopy, backupPath, true, false,
                    Combine(readError ?? "Файл настроек повреждён.", backupWarnings ?? []));
            }

            return new(new AppSettings(), AppSettingsLoadStatus.Corrupt, quarantineCopy, null, false, false,
                new[] { readError ?? "Файл настроек повреждён." });
        }

        if (TryParseText(json, out AppSettings settings, out List<string>? warnings, out bool unsupported, out string? parseError))
        {
            if (unsupported)
            {
                return new(new AppSettings(), AppSettingsLoadStatus.UnsupportedSchema, null,
                    File.Exists(backupPath) ? backupPath : null, false, true,
                    new[] { "Файл настроек имеет неподдерживаемую версию схемы; перезапись заблокирована." });
            }

            return new(settings, AppSettingsLoadStatus.Ok, null, null, false, false, warnings ?? []);
        }

        string? quarantine = TryQuarantineCopy(fullPath);
        if (quarantine is null)
        {
            return new(new AppSettings(), AppSettingsLoadStatus.ReadError, null,
                File.Exists(backupPath) ? backupPath : null, false, true,
                new[] { parseError ?? "Файл настроек повреждён." });
        }

        if (TryParseFile(backupPath, out AppSettings backupRestored, out List<string>? backupWarningsRestored, out bool backupUnsupportedRestored, out _)
            && !backupUnsupportedRestored)
        {
            return new(backupRestored, AppSettingsLoadStatus.Corrupt, quarantine, backupPath, true, false,
                Combine(parseError ?? "Файл настроек повреждён.", backupWarningsRestored ?? []));
        }

        return new(new AppSettings(), AppSettingsLoadStatus.Corrupt, quarantine, null, false, false,
            new[] { parseError ?? "Файл настроек повреждён." });
    }

    /// <summary>
    /// Atomically saves settings with one previous correct version in settings.json.bak.
    /// Refuses to write when the current main file is unreadable/invalid/unsupported
    /// (caller should use explicit recovery installation instead). On any failure the
    /// previous main and backup remain intact and changes stay in memory.
    /// </summary>
    public static bool TrySave(
        AppSettings settings,
        string? path,
        out string? error,
        out IReadOnlyList<string> warnings)
    {
        List<string> warningsList = [];
        bool success = TrySaveCore(settings, path, out error, out warningsList);
        warnings = warningsList;
        return success;
    }

    public static bool TrySave(
        AppSettings settings,
        out string? error,
        out IReadOnlyList<string> warnings)
    {
        List<string> warningsList = [];
        bool success = TrySaveCore(settings, null, out error, out warningsList);
        warnings = warningsList;
        return success;
    }

    private static bool TrySaveCore(
        AppSettings settings,
        string? path,
        out string? error,
        out List<string> warnings)
    {
        error = null;
        warnings = [];
        try
        {
            if (settings.SchemaVersion > 1)
            {
                error = "unsupported-schema";
                return false;
            }

            NormalizeSettings(settings, warnings);
            if (settings.SchemaVersion > 1)
            {
                error = "unsupported-schema";
                return false;
            }

            string fullPath = Path.GetFullPath(path ?? DefaultPath);
            string directory = Path.GetDirectoryName(fullPath) ?? ".";
            Directory.CreateDirectory(directory);
            string backupPath = fullPath + ".bak";

            if (File.Exists(fullPath))
            {
                if (!TryReadText(fullPath, out string existing, out _))
                {
                    error = "main-unreadable";
                    return false;
                }

                if (!TryParseText(existing, out _, out _, out bool existingUnsupported, out _))
                {
                    error = "main-invalid";
                    return false;
                }

                if (existingUnsupported)
                {
                    error = "main-unsupported";
                    return false;
                }

            }

            string json = JsonSerializer.Serialize(settings, JsonOptions);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            bool mainExisted = File.Exists(fullPath);
            string tempPath = Path.Combine(directory, "." + Path.GetFileName(fullPath) + ".tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }

                // Only after the new content is safely on disk: replace the
                // backup with the (validated above) current main. A failure
                // while writing the temp therefore leaves main and .bak intact.
                if (mainExisted && !TryCopyFile(fullPath, backupPath))
                {
                    error = "backup-failed";
                    return false;
                }

                File.Move(tempPath, fullPath, overwrite: true);
            }
            finally
            {
                TryDelete(tempPath);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Explicitly installs recovered settings after the user chose restore/defaults.
    /// Unlike TrySave it does not back up the corrupt main (the corrupt copy is
    /// preserved separately by LoadWithRecovery) and does not allow a newer schema.
    /// </summary>
    public static bool InstallRecoveredSettings(
        AppSettings settings,
        string? path,
        out string? error)
        => InstallRecovered(settings, path, out error);

    public static bool InstallRecoveredSettings(
        AppSettings settings,
        out string? error)
        => InstallRecovered(settings, null, out error);

    private static bool InstallRecovered(
        AppSettings settings,
        string? path,
        out string? error)
    {
        error = null;
        try
        {
            if (settings.SchemaVersion > 1)
            {
                error = "unsupported-schema";
                return false;
            }

            var warnings = new List<string>();
            NormalizeSettings(settings, warnings);
            if (settings.SchemaVersion > 1)
            {
                error = "unsupported-schema";
                return false;
            }

            string fullPath = Path.GetFullPath(path ?? DefaultPath);
            string directory = Path.GetDirectoryName(fullPath) ?? ".";
            Directory.CreateDirectory(directory);
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            string tempPath = Path.Combine(directory, "." + Path.GetFileName(fullPath) + ".tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, fullPath, overwrite: true);
            }
            finally
            {
                TryDelete(tempPath);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Restores a valid backup explicitly and installs it as the main file.</summary>
    public static bool RestoreBackup(
        string backupPath,
        string mainPath,
        out string? error)
    {
        error = null;
        try
        {
            if (!TryReadText(backupPath, out string json, out _))
            {
                error = "backup-unreadable";
                return false;
            }

            if (!TryParseText(json, out AppSettings? settings, out _, out bool unsupported, out _))
            {
                error = "backup-invalid";
                return false;
            }

            if (unsupported)
            {
                error = "backup-unsupported";
                return false;
            }

            return InstallRecoveredSettings(settings, mainPath, out error);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Applies per-field defaults/clamps. Returns warnings for logged deviations.</summary>
    public static void NormalizeSettings(AppSettings settings, List<string> warnings)
    {
        if (settings.SchemaVersion < 1)
        {
            settings.SchemaVersion = 1;
            warnings.Add("schemaVersion: reset to 1");
        }

        if (settings.SchemaVersion > 1)
        {
            return;
        }

        if (!IsRuOrEn(settings.Language))
        {
            warnings.Add($"Language: '{settings.Language}' is not RU/EN; using ru");
            settings.Language = "ru";
        }

        if (string.IsNullOrWhiteSpace(settings.SelectedPage))
        {
            warnings.Add("SelectedPage: empty; using main");
            settings.SelectedPage = "main";
        }

        if (settings.HasWindowPlacement)
        {
            bool valid = settings.WindowLeft is { } left && double.IsFinite(left)
                && settings.WindowTop is { } top && double.IsFinite(top)
                && settings.WindowWidth is { } width && double.IsFinite(width) && width >= 320
                && settings.WindowHeight is { } height && double.IsFinite(height) && height >= 200;

            if (!valid)
            {
                warnings.Add("Window placement is invalid; using first-launch placement");
                settings.HasWindowPlacement = false;
                settings.WindowLeft = null;
                settings.WindowTop = null;
                settings.WindowWidth = null;
                settings.WindowHeight = null;
                settings.WindowMaximized = false;
            }
        }
        else
        {
            settings.WindowLeft = null;
            settings.WindowTop = null;
            settings.WindowWidth = null;
            settings.WindowHeight = null;
            settings.WindowMaximized = false;
        }

        if (!double.IsFinite(settings.MotorMaxTorqueNm) || settings.MotorMaxTorqueNm <= 0 || settings.MotorMaxTorqueNm > 100)
        {
            warnings.Add($"MotorMaxTorqueNm: {settings.MotorMaxTorqueNm} is outside (0,100]; using 15");
            settings.MotorMaxTorqueNm = 15.0;
        }

        if (settings.PedalsLastPortName is { Length: > 0 } port && string.IsNullOrWhiteSpace(port))
        {
            settings.PedalsLastPortName = null;
            warnings.Add("PedalsLastPortName: blank; cleared");
        }

        string? keyboard = WheelCenterAssignments.NormalizeKeyboard(settings.WheelCenterKeyboardHotkey);
        if (keyboard is null && !string.IsNullOrWhiteSpace(settings.WheelCenterKeyboardHotkey))
        {
            warnings.Add("WheelCenterKeyboardHotkey: invalid; unassigned");
        }

        settings.WheelCenterKeyboardHotkey = keyboard;

        if (WheelCenterAssignments.TryNormalizeController(
                settings.WheelCenterControllerDeviceId,
                settings.WheelCenterControllerButton,
                out string? controllerDeviceId,
                out int? controllerButton))
        {
            settings.WheelCenterControllerDeviceId = controllerDeviceId;
            settings.WheelCenterControllerButton = controllerButton;
        }
        else if (settings.WheelCenterControllerDeviceId is not null || settings.WheelCenterControllerButton is not null)
        {
            warnings.Add("WheelCenterController: invalid; unassigned");
            settings.WheelCenterControllerDeviceId = null;
            settings.WheelCenterControllerButton = null;
        }

        // E17: games are sanitized at parse time (see TryReadGames). Normalization
        // stays idempotent and never drops entries, so an unrelated save cannot
        // lose games or bindings; invalid in-memory lists are rejected by the
        // games mutation gate via GameBindingRules.ValidateForSave.
        settings.Games ??= [];
    }

    private static bool IsRuOrEn(string? value) =>
        value is not null &&
        (value.Equals("ru", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("en", StringComparison.OrdinalIgnoreCase));

    private static bool TryParseFile(
        string path,
        out AppSettings settings,
        out List<string>? warnings,
        out bool unsupported,
        out string? error)
    {
        settings = new AppSettings();
        warnings = null;
        unsupported = false;
        error = null;
        if (!TryReadText(path, out string json, out string? readError))
        {
            error = readError;
            return false;
        }

        return TryParseText(json, out settings, out warnings, out unsupported, out error);
    }

    private static bool TryParseText(
        string json,
        out AppSettings settings,
        out List<string>? warnings,
        out bool unsupported,
        out string? error)
    {
        settings = new AppSettings();
        warnings = new List<string>();
        unsupported = false;
        error = null;

        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "root is not an object";
                return false;
            }

            JsonElement root = doc.RootElement;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                {
                    error = $"duplicate property '{property.Name}'";
                    return false;
                }
            }

            bool hasLowerVersion = root.TryGetProperty("schemaVersion", out JsonElement lowerVersion);
            bool hasUpperVersion = root.TryGetProperty("SchemaVersion", out JsonElement upperVersion);
            if (hasLowerVersion && hasUpperVersion)
            {
                error = "duplicate schemaVersion";
                return false;
            }

            JsonElement schemaVersionElement = hasLowerVersion ? lowerVersion : upperVersion;
            bool hasSchemaVersion = hasLowerVersion || hasUpperVersion;

            int schemaVersion = 1;
            if (hasSchemaVersion)
            {
                // Int64 first: a future schema beyond Int32 range is still
                // "unsupported", not corrupt (it must not be offered overwrite).
                if (schemaVersionElement.ValueKind != JsonValueKind.Number ||
                    !schemaVersionElement.TryGetInt64(out long versionValue) || versionValue < 1)
                {
                    error = "invalid schemaVersion";
                    return false;
                }

                if (versionValue > 1)
                {
                    // Report the schema as parsed-but-unsupported so callers can
                    // distinguish "do not touch this file" from "invalid JSON".
                    unsupported = true;
                    return true;
                }

                schemaVersion = (int)versionValue;
            }

            settings.SchemaVersion = schemaVersion;
            var extension = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

            bool hasLanguage = root.TryGetProperty("Language", out JsonElement languageElement);
            if (!hasLanguage)
            {
                warnings.Add("Language: missing; using ru");
            }
            else if (languageElement.ValueKind != JsonValueKind.String ||
                     !IsRuOrEn(languageElement.GetString()))
            {
                warnings.Add("Language: missing/invalid; using ru");
                settings.Language = "ru";
            }
            else
            {
                settings.Language = languageElement.GetString()!.ToLowerInvariant();
            }

            if (root.TryGetProperty("SelectedPage", out JsonElement pageElement))
            {
                if (pageElement.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(pageElement.GetString()))
                {
                    settings.SelectedPage = pageElement.GetString()!.Trim();
                }
                else
                {
                    warnings.Add("SelectedPage: invalid; using main");
                }
            }
            else
            {
                warnings.Add("SelectedPage: missing; using main");
            }

            bool hasPlacement = root.TryGetProperty("HasWindowPlacement", out JsonElement placementElement) &&
                                placementElement.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("HasWindowPlacement", out JsonElement placementValue) &&
                placementValue.ValueKind != JsonValueKind.True && placementValue.ValueKind != JsonValueKind.False)
            {
                warnings.Add("HasWindowPlacement: invalid; using first-launch placement");
                hasPlacement = false;
            }

            bool leftOk = TryReadNullableDouble(root, "WindowLeft", out double? left, warnings, "WindowLeft");
            bool topOk = TryReadNullableDouble(root, "WindowTop", out double? top, warnings, "WindowTop");
            bool widthOk = TryReadNullableDouble(root, "WindowWidth", out double? width, warnings, "WindowWidth");
            bool heightOk = TryReadNullableDouble(root, "WindowHeight", out double? height, warnings, "WindowHeight");

            bool geometryValid = hasPlacement && leftOk && topOk && widthOk && heightOk &&
                left is { } l && double.IsFinite(l) &&
                top is { } t && double.IsFinite(t) &&
                width is { } w && double.IsFinite(w) && w >= 320 &&
                height is { } h && double.IsFinite(h) && h >= 200;

            if (geometryValid)
            {
                settings.HasWindowPlacement = true;
                settings.WindowLeft = left;
                settings.WindowTop = top;
                settings.WindowWidth = width;
                settings.WindowHeight = height;
                if (root.TryGetProperty("WindowMaximized", out JsonElement maximizedElement) &&
                    maximizedElement.ValueKind == JsonValueKind.True)
                {
                    settings.WindowMaximized = true;
                }
                else if (root.TryGetProperty("WindowMaximized", out JsonElement maximizedValue) &&
                         maximizedValue.ValueKind == JsonValueKind.False)
                {
                    settings.WindowMaximized = false;
                }
                else
                {
                    warnings.Add("WindowMaximized: missing/invalid; using false");
                    settings.WindowMaximized = false;
                }
            }
            else
            {
                if (hasPlacement)
                {
                    warnings.Add("Window placement is invalid; using first-launch placement");
                }

                settings.HasWindowPlacement = false;
                settings.WindowLeft = null;
                settings.WindowTop = null;
                settings.WindowWidth = null;
                settings.WindowHeight = null;
                settings.WindowMaximized = false;
            }

            if (root.TryGetProperty("MotorMaxTorqueNm", out JsonElement torqueElement))
            {
                if (torqueElement.ValueKind == JsonValueKind.Number &&
                    torqueElement.TryGetDouble(out double torque) && double.IsFinite(torque) &&
                    torque > 0 && torque <= 100)
                {
                    settings.MotorMaxTorqueNm = torque;
                }
                else
                {
                    warnings.Add($"MotorMaxTorqueNm: invalid ({torqueElement}); using 15");
                    settings.MotorMaxTorqueNm = 15.0;
                }
            }
            else
            {
                warnings.Add("MotorMaxTorqueNm: missing; using 15");
            }

            if (root.TryGetProperty("PedalsLastPortName", out JsonElement portElement))
            {
                if (portElement.ValueKind == JsonValueKind.Null)
                {
                    settings.PedalsLastPortName = null;
                }
                else if (portElement.ValueKind == JsonValueKind.String)
                {
                    string? port = portElement.GetString();
                    settings.PedalsLastPortName = string.IsNullOrWhiteSpace(port) ? null : port;
                    if (string.IsNullOrWhiteSpace(port))
                    {
                        warnings.Add("PedalsLastPortName: blank; cleared");
                    }
                }
                else
                {
                    warnings.Add("PedalsLastPortName: invalid; cleared");
                    settings.PedalsLastPortName = null;
                }
            }

            // E15.1 bool options: missing (0.3.0/E13 files) silently means false.
            settings.HasCompletedFirstRun = TryReadBool(root, "HasCompletedFirstRun", warnings);
            settings.StartWithWindows = TryReadBool(root, "StartWithWindows", warnings);
            settings.StartInTray = TryReadBool(root, "StartInTray", warnings);
            settings.MinimizeToTray = TryReadBool(root, "MinimizeToTray", warnings);
            settings.CloseToTray = TryReadBool(root, "CloseToTray", warnings);
            settings.WheelCenterKeyboardHotkey = TryReadNullableString(root, "WheelCenterKeyboardHotkey", warnings);
            settings.WheelCenterControllerDeviceId = TryReadNullableString(root, "WheelCenterControllerDeviceId", warnings);
            settings.WheelCenterControllerButton = TryReadNullableInt(root, "WheelCenterControllerButton", warnings);
            settings.AutoApplyProfiles = TryReadBool(root, "AutoApplyProfiles", warnings);
            settings.Games = TryReadGames(root, warnings);

            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (property.Name is "Language" or "SelectedPage" or "HasWindowPlacement" or
                    "WindowLeft" or "WindowTop" or "WindowWidth" or "WindowHeight" or
                    "WindowMaximized" or "MotorMaxTorqueNm" or "PedalsLastPortName" or
                    "HasCompletedFirstRun" or "StartWithWindows" or "StartInTray" or
                    "MinimizeToTray" or "CloseToTray" or
                    "WheelCenterKeyboardHotkey" or "WheelCenterControllerDeviceId" or "WheelCenterControllerButton" or
                    "AutoApplyProfiles" or "Games" or
                    "schemaVersion" or "SchemaVersion")
                {
                    continue;
                }

                extension[property.Name] = property.Value.Clone();
            }

            settings.ExtensionData = extension.Count > 0 ? extension : null;
            NormalizeSettings(settings, warnings);
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryReadBool(JsonElement root, string name, List<string> warnings)
    {
        if (!root.TryGetProperty(name, out JsonElement element))
        {
            return false; // missing is silent: legacy profiles migrate to false
        }

        if (element.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        warnings.Add($"{name}: invalid; using false");
        return false;
    }

    private static string? TryReadNullableString(JsonElement root, string name, List<string> warnings)
    {
        if (!root.TryGetProperty(name, out JsonElement element))
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString();
        }

        warnings.Add($"{name}: invalid type; cleared");
        return null;
    }

    private static int? TryReadNullableInt(JsonElement root, string name, List<string> warnings)
    {
        if (!root.TryGetProperty(name, out JsonElement element))
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int value))
        {
            return value;
        }

        warnings.Add($"{name}: invalid type; cleared");
        return null;
    }

    // E17: tolerant games-section parsing. A structurally invalid section or
    // entry is dropped with a warning; other settings and valid games stay
    // intact, and no BlocksWrites latch is raised for this section.
    private static List<GameEntry> TryReadGames(JsonElement root, List<string> warnings)
    {
        var games = new List<GameEntry>();
        if (!root.TryGetProperty("Games", out JsonElement element)
            || element.ValueKind == JsonValueKind.Null)
        {
            return games;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            warnings.Add("Games: invalid; cleared");
            return games;
        }

        var ids = new HashSet<Guid>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        foreach (JsonElement item in element.EnumerateArray())
        {
            index++;
            if (games.Count >= GameBindingRules.MaxGames)
            {
                warnings.Add("Games: too many entries; extra entries dropped");
                break;
            }

            if (TryParseGameEntry(item, index, ids, paths, warnings, out GameEntry? game))
            {
                games.Add(game!);
            }
        }

        return games;
    }

    private static bool TryParseGameEntry(
        JsonElement item,
        int index,
        HashSet<Guid> ids,
        HashSet<string> paths,
        List<string> warnings,
        out GameEntry? game)
    {
        game = null;
        if (item.ValueKind != JsonValueKind.Object)
        {
            warnings.Add($"Games[{index}]: not an object; entry dropped");
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in item.EnumerateObject())
        {
            if (!seen.Add(property.Name))
            {
                warnings.Add($"Games[{index}]: duplicate property; entry dropped");
                return false;
            }
        }

        if (!item.TryGetProperty("Id", out JsonElement idElement)
            || idElement.ValueKind != JsonValueKind.String
            || !Guid.TryParse(idElement.GetString(), out Guid id)
            || id == Guid.Empty
            || ids.Contains(id))
        {
            warnings.Add($"Games[{index}]: invalid or duplicate Id; entry dropped");
            return false;
        }

        if (!item.TryGetProperty("Name", out JsonElement nameElement)
            || nameElement.ValueKind != JsonValueKind.String
            || !DevicePreset.IsValidName(nameElement.GetString(), out string name))
        {
            warnings.Add($"Games[{index}]: invalid Name; entry dropped");
            return false;
        }

        if (!item.TryGetProperty("ExecutablePath", out JsonElement pathElement)
            || pathElement.ValueKind != JsonValueKind.String
            || !GameBindingRules.TryNormalizeExePath(pathElement.GetString(), out string path)
            || paths.Contains(path))
        {
            warnings.Add($"Games[{index}]: invalid or duplicate ExecutablePath; entry dropped");
            return false;
        }

        // A preset id that does not (yet) exist is preserved as-is: the preset
        // library may simply have failed to load, and dangling bindings must
        // survive (they resolve fail-closed). Only a malformed id is cleared.
        Guid? presetId = null;
        if (item.TryGetProperty("PresetId", out JsonElement presetElement)
            && presetElement.ValueKind != JsonValueKind.Null)
        {
            if (presetElement.ValueKind == JsonValueKind.String
                && Guid.TryParse(presetElement.GetString(), out Guid parsedPresetId)
                && parsedPresetId != Guid.Empty)
            {
                presetId = parsedPresetId;
            }
            else
            {
                warnings.Add($"Games[{index}]: invalid PresetId cleared");
            }
        }

        // E18.4: Power Limit consent is optional and fail-closed: any
        // malformed, partial or mismatching pair is dropped (with a
        // warning) so invalid data can never grant permission.
        Guid? consentPresetId = null;
        long? consentValue = null;
        bool hasConsentPreset = item.TryGetProperty("PowerLimitConsentPresetId", out JsonElement consentPresetElement)
            && consentPresetElement.ValueKind != JsonValueKind.Null;
        bool hasConsentValue = item.TryGetProperty("PowerLimitConsentValue", out JsonElement consentValueElement)
            && consentValueElement.ValueKind != JsonValueKind.Null;
        if (hasConsentPreset || hasConsentValue)
        {
            if (hasConsentPreset
                && consentPresetElement.ValueKind == JsonValueKind.String
                && Guid.TryParse(consentPresetElement.GetString(), out Guid parsedConsentPreset)
                && parsedConsentPreset != Guid.Empty
                && hasConsentValue
                && consentValueElement.ValueKind == JsonValueKind.Number
                && consentValueElement.TryGetInt64(out long parsedConsentValue)
                && parsedConsentValue is >= 0 and <= 100
                && presetId is { } boundPreset
                && parsedConsentPreset == boundPreset)
            {
                consentPresetId = parsedConsentPreset;
                consentValue = parsedConsentValue;
            }
            else
            {
                warnings.Add($"Games[{index}]: invalid PowerLimit consent cleared");
            }
        }

        ids.Add(id);
        paths.Add(path);
        game = new GameEntry
        {
            Id = id,
            Name = name,
            ExecutablePath = path,
            PresetId = presetId,
            PowerLimitConsentPresetId = consentPresetId,
            PowerLimitConsentValue = consentValue,
        };
        return true;
    }

    private static bool TryReadNullableDouble(
        JsonElement root,
        string name,
        out double? value,
        List<string> warnings,
        string field)
    {
        value = null;
        if (!root.TryGetProperty(name, out JsonElement element))
        {
            return true; // missing is handled by the placement validity check
        }

        if (element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out double parsed) && double.IsFinite(parsed))
        {
            value = parsed;
            return true;
        }

        warnings.Add($"{field}: invalid type");
        return false;
    }

    private static bool TryReadText(string path, out string text, out string? error)
    {
        text = string.Empty;
        error = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = "missing";
                return false;
            }

            if (info.Length > MaxFileBytes)
            {
                error = "too-large";
                return false;
            }

            byte[] bytes = File.ReadAllBytes(path);
            text = new UTF8Encoding(false, true).GetString(bytes);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryCopyFile(string source, string destination)
    {
        string temp = destination + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            if (new FileInfo(source).Length > 4L * 1024 * 1024)
            {
                return false;
            }

            byte[] bytes = File.ReadAllBytes(source);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, destination, overwrite: true);
            return true;
        }
        catch
        {
            TryDelete(temp);
            return false;
        }
    }

    private static string? TryQuarantineCopy(string path)
    {
        try
        {
            if (new FileInfo(path).Length > 16L * 1024 * 1024)
            {
                return null;
            }

            byte[] bytes = File.ReadAllBytes(path);
            string directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
            string fileName = Path.GetFileName(path);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            for (int i = 0; i < 100; i++)
            {
                string candidate = Path.Combine(directory, i == 0
                    ? $"{fileName}.corrupt-{stamp}"
                    : $"{fileName}.corrupt-{stamp}-{i}");
                if (File.Exists(candidate))
                {
                    continue;
                }

                string temp = candidate + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(bytes);
                        stream.Flush(flushToDisk: true);
                    }

                    File.Move(temp, candidate, overwrite: false);
                    return candidate;
                }
                finally
                {
                    TryDelete(temp);
                }
            }
        }
        catch
        {
            // Best-effort preservation only; the caller reports ReadError if it fails.
        }

        return null;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static List<string> Combine(string primary, IEnumerable<string>? secondary)
    {
        var result = new List<string> { primary };
        if (secondary is not null)
        {
            result.AddRange(secondary);
        }

        return result;
    }

    /// <summary>First-launch placement (owner decision for E8.3-fix3): default minimum
    /// 1280×720 DIP (callers pass the effective outer minimum including the system frame),
    /// normal state, centered in the given work area (DIP units, DPI-normalized by WPF).</summary>
    public static (double Left, double Top, double Width, double Height) ComputeFirstLaunchPlacement(
        double workLeft, double workTop, double workWidth, double workHeight,
        double minWidth = 1280, double minHeight = 720)
    {
        double width = Math.Min(minWidth, workWidth);
        double height = Math.Min(minHeight, workHeight);
        return (workLeft + (workWidth - width) / 2, workTop + (workHeight - height) / 2, width, height);
    }

    /// <summary>Clamps saved bounds inside the given area (DIP), respecting the supplied
    /// minimum outer bounds (the caller passes the effective outer minimum for a 1280×720
    /// design client area with the current system frame).</summary>
    public static (double Left, double Top, double Width, double Height) ClampPlacement(
        double left, double top, double width, double height,
        double areaLeft, double areaTop, double areaWidth, double areaHeight, double minWidth, double minHeight)
    {
        width = areaWidth >= minWidth ? Math.Min(Math.Max(width, minWidth), areaWidth) : width;
        height = areaHeight >= minHeight ? Math.Min(Math.Max(height, minHeight), areaHeight) : height;
        left = width <= areaWidth ? Math.Clamp(left, areaLeft, areaLeft + areaWidth - width) : areaLeft;
        top = height <= areaHeight ? Math.Clamp(top, areaTop, areaTop + areaHeight - height) : areaTop;
        return (left, top, width, height);
    }

    /// <summary>
    /// True when saved normal bounds intersect the current virtual screen enough to restore safely.
    /// </summary>
    public static bool IsPlacementUsable(AppSettings settings, double vsLeft, double vsTop, double vsWidth, double vsHeight)
    {
        if (!settings.HasWindowPlacement ||
            settings.WindowLeft is null || settings.WindowTop is null ||
            settings.WindowWidth is null || settings.WindowHeight is null ||
            settings.WindowWidth < 320 || settings.WindowHeight < 200)
        {
            return false;
        }

        double right = settings.WindowLeft.Value + settings.WindowWidth.Value;
        double bottom = settings.WindowTop.Value + settings.WindowHeight.Value;
        double overlapX = Math.Min(right, vsLeft + vsWidth) - Math.Max(settings.WindowLeft.Value, vsLeft);
        double overlapY = Math.Min(bottom, vsTop + vsHeight) - Math.Max(settings.WindowTop.Value, vsTop);
        return overlapX >= 120 && overlapY >= 80;
    }
}
