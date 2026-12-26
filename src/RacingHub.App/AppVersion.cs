using System.Reflection;

namespace RacingHub.App;

/// <summary>
/// Single source of the application version (SemVer, owner decision
/// 2026-12-12: E8.6 = 0.1.0-alpha, E9 = 0.2.0-alpha, E10 = 0.3.0-alpha,
/// E11 = 0.3.0-beta.1, E12 = 0.3.0 first public release.
/// E12.5 = 0.4.0; 0.5.0 = FFBeast Racing Hub release (E1-E10).
/// 1.0.0 as a later milestone after community operation — community testing
/// follows the 0.3.0 publication and is not a precondition for it,
/// owner decision 2026-12-13.
/// The MSBuild <c>Version</c> property in RacingHub.App.csproj is the only
/// place the version is written; everything else reads it back from assembly
/// metadata: footer status, About page and the future update check (E12)
/// all consume <see cref="Version"/>/<see cref="DisplayText"/> from here.
/// Internal stage/fix numbers in test-build folder names stay separate.
/// </summary>
public static class AppVersion
{
    /// <summary>Semantic version without the "v" prefix (update checks compare this).</summary>
    public static string Version { get; } = Resolve();

    /// <summary>Display form used in the footer and About page ("v0.1.0-alpha").</summary>
    public static string DisplayText => "v" + Version;

    private static string Resolve()
    {
        string? informational = typeof(AppVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            return informational.Split('+')[0];
        }

        Version? assemblyVersion = typeof(AppVersion).Assembly.GetName().Version;
        return assemblyVersion is null
            ? "0.0.0"
            : $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{Math.Max(assemblyVersion.Build, 0)}";
    }
}
