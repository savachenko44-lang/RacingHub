using System.IO;
using System.Text.Json.Serialization;
using FFBeast.Core.Settings;

namespace RacingHub.App.Settings;

/// <summary>
/// One user game (E17): display name, executable path and an optional preset
/// binding. The binding lives on the game entry, so a game has at most one
/// preset by construction; one preset may be bound to many games.
/// </summary>
public sealed class GameEntry
{
    /// <summary>Stable game identifier; survives rename and path edits.</summary>
    public Guid Id { get; set; }

    /// <summary>Display name (1–80 chars, no control characters; duplicates allowed).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Normalized full EXE path (see <see cref="GameBindingRules.TryNormalizeExePath"/>).</summary>
    public string ExecutablePath { get; set; } = string.Empty;

    /// <summary>Bound preset id, or null. May dangle if the preset was removed
    /// externally; dangling ids are preserved and resolve fail-closed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PresetId { get; set; }

    // E18.4: explicit Power Limit permission for this binding. Present only
    // when the user granted automatic PL changes; the value is the preset's
    // Power Limit at consent time and invalidates on any change (binding,
    // value). Omitted while null.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PowerLimitConsentPresetId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? PowerLimitConsentValue { get; set; }
}

/// <summary>
/// Pure E17 games/bindings rules: no file IO, no device access. Path
/// normalization is lexical only (no filesystem probing, no 8.3 expansion,
/// no junction/symlink resolution) so equal inputs always compare equal.
/// </summary>
public static class GameBindingRules
{
    public const int MaxGames = 128;
    public const int MaxExecutablePathLength = 1024;

    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    /// <summary>Game name rule shared with presets (trimmed, 1–80, no control characters).</summary>
    public static bool IsValidGameName(string? name, out string trimmed)
        => DevicePreset.IsValidName(name, out trimmed);

    /// <summary>
    /// Normalizes a full EXE path deterministically: trims whitespace and one
    /// pair of surrounding quotes, converts '/' to '\', strips the "\\?\"
    /// long-path prefix, requires a rooted drive or UNC path, collapses
    /// duplicate separators and "." / ".." segments lexically, and requires
    /// a trailing ".exe" file segment. The original letter case is preserved;
    /// comparison is OrdinalIgnoreCase at call sites.
    /// </summary>
    public static bool TryNormalizeExePath(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string path = raw.Trim();
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"')
        {
            path = path[1..^1].Trim();
        }

        if (path.Length == 0 || path.Length > MaxExecutablePathLength || path.Contains('\0'))
        {
            return false;
        }

        path = path.Replace('/', '\\');

        // Strip the long-path prefix for a deterministic stored form.
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            string rest = path[4..];
            path = rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)
                ? @"\\" + rest[4..]
                : rest;
        }

        string root;
        string remainder;
        if (path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && path[2] == '\\')
        {
            root = path[..3];
            remainder = path[3..];
        }
        else if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            string afterSlashes = path[2..];
            int serverEnd = afterSlashes.IndexOf('\\');
            if (serverEnd <= 0)
            {
                return false;
            }

            string server = afterSlashes[..serverEnd];
            string afterServer = afterSlashes[(serverEnd + 1)..];
            int shareEnd = afterServer.IndexOf('\\');
            string share = shareEnd < 0 ? afterServer : afterServer[..shareEnd];
            if (share.Length == 0
                || HasInvalidFileNameChars(server)
                || HasInvalidFileNameChars(share))
            {
                return false;
            }

            root = @"\\" + server + "\\" + share;
            remainder = shareEnd < 0 ? string.Empty : afterServer[(shareEnd + 1)..];
        }
        else
        {
            return false;
        }

        var segments = new List<string>();
        foreach (string segment in remainder.Split('\\'))
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count > 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }

                continue;
            }

            if (HasInvalidFileNameChars(segment))
            {
                return false;
            }

            segments.Add(segment);
        }

        if (segments.Count == 0)
        {
            return false;
        }

        string fileName = segments[^1];
        if (fileName.Length <= 4
            || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string joined = string.Join("\\", segments);
        normalized = root.EndsWith('\\') ? root + joined : root + "\\" + joined;
        return normalized.Length <= MaxExecutablePathLength;
    }

    /// <summary>Validates a games list for saving. Dangling preset ids are
    /// allowed (they resolve fail-closed); stored paths must already be normalized.</summary>
    public static bool ValidateForSave(IReadOnlyList<GameEntry> games, out string? errorToken)
    {
        ArgumentNullException.ThrowIfNull(games);
        errorToken = null;
        if (games.Count > MaxGames)
        {
            errorToken = "too-many";
            return false;
        }

        var ids = new HashSet<Guid>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GameEntry game in games)
        {
            if (game is null
                || game.Id == Guid.Empty
                || !ids.Add(game.Id)
                || !IsValidGameName(game.Name, out _)
                || !TryNormalizeExePath(game.ExecutablePath, out string normalized)
                || !string.Equals(normalized, game.ExecutablePath, StringComparison.Ordinal)
                || !paths.Add(normalized)
                || game.PresetId == Guid.Empty)
            {
                errorToken = "invalid";
                return false;
            }

            // E18.4: a stored consent must be complete and consistent with
            // the binding (preset id + exact 0..100 value); anything else is
            // invalid input, never silently persisted.
            bool hasConsentPreset = game.PowerLimitConsentPresetId is not null;
            bool hasConsentValue = game.PowerLimitConsentValue is not null;
            if (hasConsentPreset != hasConsentValue
                || (game.PowerLimitConsentValue is { } consentValue && consentValue is < 0 or > 100)
                || (game.PowerLimitConsentPresetId is { } consentPreset && consentPreset != game.PresetId))
            {
                errorToken = "invalid";
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// E17.3: unambiguous game label for context submenus. Unique names are
    /// shown as-is; duplicate names (case-insensitive) get the parent EXE
    /// folder in parentheses; if that still collides, the full normalized
    /// path is appended instead (stored paths are unique case-insensitively).
    /// </summary>
    public static string GetMenuLabel(GameEntry game, IReadOnlyList<GameEntry> allGames)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(allGames);

        bool duplicateName = allGames.Any(other => other is not null
            && other.Id != game.Id
            && string.Equals(other.Name, game.Name, StringComparison.OrdinalIgnoreCase));
        if (!duplicateName)
        {
            return game.Name;
        }

        string folder = ParentFolderDisplay(game.ExecutablePath);
        bool duplicateFolder = allGames.Any(other => other is not null
            && other.Id != game.Id
            && string.Equals(other.Name, game.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ParentFolderDisplay(other.ExecutablePath), folder, StringComparison.OrdinalIgnoreCase));
        return duplicateFolder
            ? $"{game.Name} ({game.ExecutablePath})"
            : $"{game.Name} ({folder})";
    }

    private static string ParentFolderDisplay(string path)
    {
        string directory = Path.GetDirectoryName(path) ?? string.Empty;
        string folder = Path.GetFileName(directory);
        return folder.Length > 0 ? folder : directory;
    }

    /// <summary>Returns a copy of the entry with the given preset binding.</summary>
    public static GameEntry WithPresetId(GameEntry entry, Guid? presetId)
    {
        ArgumentNullException.ThrowIfNull(entry);
        // Rebinding (even to the same preset) invalidates any stored consent
        // unless the caller explicitly carries the new one — see
        // MainViewModel.BindGameToPresetWithConsent.
        return new GameEntry
        {
            Id = entry.Id,
            Name = entry.Name,
            ExecutablePath = entry.ExecutablePath,
            PresetId = presetId,
            PowerLimitConsentPresetId = null,
            PowerLimitConsentValue = null,
        };
    }

    /// <summary>Resolves the preset bound to an executable path, fail-closed:
    /// unknown path, unbound game, invalid input or a preset id that is not in
    /// <paramref name="existingPresetIds"/> all yield null.</summary>
    public static Guid? ResolvePresetForExe(
        IReadOnlyList<GameEntry> games,
        IReadOnlySet<Guid> existingPresetIds,
        string? exePath)
    {
        ArgumentNullException.ThrowIfNull(games);
        ArgumentNullException.ThrowIfNull(existingPresetIds);
        if (!TryNormalizeExePath(exePath, out string key))
        {
            return null;
        }

        foreach (GameEntry game in games)
        {
            if (game is null
                || !TryNormalizeExePath(game.ExecutablePath, out string stored)
                || !string.Equals(stored, key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return game.PresetId is { } presetId && existingPresetIds.Contains(presetId)
                ? presetId
                : null;
        }

        return null;
    }

    private static bool HasInvalidFileNameChars(string segment)
        => segment.IndexOfAny(InvalidFileNameChars) >= 0;
}
