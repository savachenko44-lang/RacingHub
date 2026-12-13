using System.IO;
using System.Text;
using System.Text.Json;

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

/// <summary>Persisted shell settings: language, selected page (legacy, ignored at startup since NAV-01), window placement (E8.1).</summary>
public sealed class AppSettings
{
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
}

public static class AppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DefaultPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RacingHub", "settings.json");

    public static AppSettings Load(string? path = null)
    {
        string fullPath = path ?? DefaultPath;
        try
        {
            if (!File.Exists(fullPath))
            {
                return new AppSettings();
            }

            AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(fullPath), JsonOptions);
            return loaded ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings, string? path = null)
    {
        string fullPath = Path.GetFullPath(path ?? DefaultPath);
        string directory = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(directory);
        string tempPath = Path.Combine(directory, "." + Path.GetFileName(fullPath) + ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(settings, JsonOptions));
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    /// <summary>First-launch placement (owner decision for E8.3-fix3): 1280×720 DIP,
    /// normal state, centered in the given work area (DIP units, DPI-normalized by WPF).</summary>
    public static (double Left, double Top, double Width, double Height) ComputeFirstLaunchPlacement(
        double workLeft, double workTop, double workWidth, double workHeight)
    {
        double width = Math.Min(1280, workWidth);
        double height = Math.Min(720, workHeight);
        return (workLeft + (workWidth - width) / 2, workTop + (workHeight - height) / 2, width, height);
    }

    /// <summary>Clamps saved bounds inside the given area (DIP), respecting the 1280×720 minimum.</summary>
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
