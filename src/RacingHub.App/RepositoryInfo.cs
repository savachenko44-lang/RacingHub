namespace RacingHub.App;

/// <summary>
/// Public GitHub repository coordinates (owner decision 2026-12-13, E12):
/// the single source for the About GitHub button and the update check.
/// The repository itself is created immediately before the 0.3.0 publication
/// (E12.5); until then the latest-release API legitimately reports no
/// release and the check ends as a neutral failure.
/// </summary>
public static class RepositoryInfo
{
    public const string Owner = "savachenko44-lang";
    public const string Name = "RacingHub";

    public const string Url = "https://github.com/savachenko44-lang/RacingHub";

    /// <summary>GitHub REST endpoint of the latest stable (non-prerelease) release.</summary>
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/savachenko44-lang/RacingHub/releases/latest";

    public const string ReleasesUrl = Url + "/releases";

    /// <summary>Public new-issue form (Diagnostics "Report a problem", E12.2/E12.3).</summary>
    public const string NewIssueUrl = Url + "/issues/new";
}
