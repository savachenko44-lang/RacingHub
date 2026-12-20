using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Threading;

namespace RacingHub.App.Localization;

/// <summary>
/// Runtime RU/EN localization (Q10): switching language without restart.
/// Indexer bindings ({Binding Loc[Key]}) refresh when <see cref="SetLanguage"/> raises PropertyChanged.
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    private static readonly ResourceManager Resources =
        new("RacingHub.App.Localization.Strings", typeof(LocalizationService).Assembly);

    private CultureInfo _culture;

    public LocalizationService(string languageTag)
    {
        _culture = Normalize(languageTag);
        ApplyThreadCulture();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string LanguageTag => _culture.Name;
    public bool IsRussian => _culture.TwoLetterISOLanguageName == "ru";
    public bool IsEnglish => _culture.TwoLetterISOLanguageName == "en";

    public string this[string key] =>
        Resources.GetString(key, _culture) ?? key;

    /// <summary>D-23: read a localized string before the runtime
    /// LocalizationService exists (startup recovery/error dialogs).</summary>
    public static string GetString(string key, string languageTag) =>
        Resources.GetString(key, Normalize(languageTag)) ?? key;

    public void SetLanguage(string languageTag)
    {
        CultureInfo next = Normalize(languageTag);
        if (next.Equals(_culture))
        {
            return;
        }

        _culture = next;
        ApplyThreadCulture();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRussian)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnglish)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LanguageTag)));
    }

    /// <summary>E15.3 first-run preselect (owner decision): a Russian
    /// Windows UI culture maps to RU, every other culture maps to EN.
    /// Pure function of the culture name so it stays unit-testable.</summary>
    public static string SelectInitialLanguage(string? windowsCultureName) =>
        windowsCultureName?.StartsWith("ru", StringComparison.OrdinalIgnoreCase) == true
            ? "ru"
            : "en";

    public static CultureInfo Normalize(string? languageTag) =>
        languageTag?.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true
            ? CultureInfo.GetCultureInfo("en")
            : CultureInfo.GetCultureInfo("ru");

    private void ApplyThreadCulture()
    {
        Thread.CurrentThread.CurrentCulture = _culture;
        Thread.CurrentThread.CurrentUICulture = _culture;
        CultureInfo.DefaultThreadCurrentCulture = _culture;
        CultureInfo.DefaultThreadCurrentUICulture = _culture;
    }

    internal static Assembly ManagedAssembly => typeof(LocalizationService).Assembly;
}
