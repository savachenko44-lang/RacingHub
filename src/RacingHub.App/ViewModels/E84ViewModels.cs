using System.Collections.ObjectModel;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using RacingHub.App.Localization;

namespace RacingHub.App.ViewModels;

public enum DiagLevel
{
    Info,
    Warn,
    Error,
}

public sealed partial class DiagEntryViewModel(string timeText, DiagLevel level, string messageKey) : ObservableObject
{
    public string TimeText { get; } = timeText;
    public DiagLevel Level { get; } = level;
    public string MessageKey { get; } = messageKey;

    [ObservableProperty]
    private string _message = string.Empty;

    /// <summary>Format arguments for templated messages (fix2: retained so a
    /// language switch re-formats instead of degrading to the raw template).</summary>
    public object[]? FormatArgs { get; init; }

    public string LevelText => Level switch
    {
        DiagLevel.Warn => "WARN",
        DiagLevel.Error => "ERROR",
        _ => "INFO",
    };
}

/// <summary>
/// Bounded diagnostic journal (E8.4): at most 1000 entries with oldest-first rotation.
/// Pure in-memory/local state; nothing is sent anywhere automatically.
/// </summary>
public sealed class DiagnosticJournal
{
    public const int MaxEntries = 1000;

    private readonly object _sync = new();
    private readonly List<DiagEntryViewModel> _entries = [];

    // Snapshot under lock: callers may read the journal while UI-thread adds
    // are queued/executed; enumeration never observes a half-mutated list.
    public IReadOnlyList<DiagEntryViewModel> Entries
    {
        get
        {
            lock (_sync)
            {
                return _entries.ToArray();
            }
        }
    }

    /// <summary>Newest journal entry without copying the whole journal (D22-11).</summary>
    public DiagEntryViewModel? LastEntry
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count == 0 ? null : _entries[^1];
            }
        }
    }

    /// <summary>Appends one entry; returns the oldest rotated-out entry when the
    /// 1000-entry cap is exceeded (D22-11 incremental visible-list update).</summary>
    public DiagEntryViewModel? Add(DiagEntryViewModel entry)
    {
        lock (_sync)
        {
            _entries.Add(entry);
            if (_entries.Count > MaxEntries)
            {
                DiagEntryViewModel removed = _entries[0];
                _entries.RemoveAt(0);
                return removed;
            }

            return null;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
        }
    }
}

public enum UpdateCheckOutcome
{
    NotConfigured,
    UpToDate,
    UpdateAvailable,
    Failed,
}

/// <summary>Outcome payload of one update check (E12.2): version/url are set only for <see cref="UpdateCheckOutcome.UpdateAvailable"/>.</summary>
public sealed record UpdateCheckResult(UpdateCheckOutcome Outcome, string? LatestVersion = null, string? ReleaseUrl = null);

/// <summary>
/// E12.2: non-blocking check of the latest stable GitHub Release
/// (<see cref="RepositoryInfo.LatestReleaseApiUrl"/>; GitHub's /latest endpoint
/// excludes prereleases and drafts). Never downloads or installs anything and
/// never throws — offline, HTTP errors, malformed payloads and timeouts all
/// end as <see cref="UpdateCheckOutcome.Failed"/> so the application stays
/// fully usable without network. A repository without any release (the
/// pre-publication state) likewise ends as Failed, never as a fabricated
/// "up to date".
/// </summary>
public static class UpdateCheckService
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);

    private static readonly HttpClient SharedClient = CreateClient(null);

    /// <summary>Test seam: when set, HTTP goes through this handler (fake GitHub API in tests).</summary>
    internal static HttpMessageHandler? HandlerOverride;

    /// <summary>Latest failure swallowed by <see cref="CheckAsync"/> (diagnostics/tests only;
    /// the UI never shows it). Null after any non-failure outcome.</summary>
    internal static Exception? LastFailure { get; private set; }

    /// <summary>E12.4: per-request diagnostic detail for the journal — HTTP status
    /// code, exception (type/message) or "invalid response". Reset at the start
    /// of every check so a reason never leaks from a previous request.</summary>
    internal static int? LastHttpStatusCode { get; private set; }

    /// <summary>E12.4: human-readable per-request failure reason (see LastHttpStatusCode).</summary>
    internal static string? LastErrorDetail { get; private set; }

    /// <summary>
    /// Visual-acceptance fake (owner decision Q5): when the build carries the
    /// <c>FakeUpdateVersion</c> assembly metadata (set only for the separate
    /// test build via -p:FakeUpdateVersion=…), the check reports that version
    /// as available without any network. Normal/public builds have no such
    /// metadata and always use the real endpoint.
    /// </summary>
    private static readonly string? FakeUpdateVersion = ResolveFakeUpdateVersion();

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        // E12.4: per-request diagnostics — clear any previous reason first so
        // the journal never shows a stale cause. Outcomes/URLs/timeouts unchanged.
        LastHttpStatusCode = null;
        LastErrorDetail = null;

        if (FakeUpdateVersion is { Length: > 0 } fake)
        {
            return new UpdateCheckResult(
                UpdateCheckOutcome.UpdateAvailable,
                fake,
                $"{RepositoryInfo.ReleasesUrl}/tag/v{fake}");
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CheckTimeout);
            HttpMessageHandler? handlerSnapshot = HandlerOverride;
            using var client = handlerSnapshot is null ? null : CreateClient(handlerSnapshot);
            HttpResponseMessage response = await (client ?? SharedClient)
                .GetAsync(RepositoryInfo.LatestReleaseApiUrl, timeout.Token)
                .ConfigureAwait(false);
            using (response)
            {
                LastHttpStatusCode = (int)response.StatusCode;
                if (!response.IsSuccessStatusCode)
                {
                    // E12.4: record the status code for the journal (logic unchanged).
                    LastErrorDetail = $"HTTP {(int)response.StatusCode}";
                    return new UpdateCheckResult(UpdateCheckOutcome.Failed);
                }

                string body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(body);
                string? tag = doc.RootElement.TryGetProperty("tag_name", out JsonElement tagEl) && tagEl.ValueKind == JsonValueKind.String
                    ? tagEl.GetString()
                    : null;
                string? url = doc.RootElement.TryGetProperty("html_url", out JsonElement urlEl) && urlEl.ValueKind == JsonValueKind.String
                    ? urlEl.GetString()
                    : null;
                string? latest = NormalizeTag(tag);
                if (latest is null || string.IsNullOrWhiteSpace(url))
                {
                    // E12.4: HTTP 200 but malformed payload — journal reason.
                    LastErrorDetail = "invalid response";
                    return new UpdateCheckResult(UpdateCheckOutcome.Failed);
                }

                LastFailure = null;
                LastErrorDetail = null;
                return CompareVersions(latest, AppVersion.Version) > 0
                    ? new UpdateCheckResult(UpdateCheckOutcome.UpdateAvailable, latest, url)
                    : new UpdateCheckResult(UpdateCheckOutcome.UpToDate);
            }
        }
        catch (Exception ex)
        {
            // Network safety net (E12.2): update-check problems are reported
            // as a neutral failure, never thrown into the UI/startup path.
            LastFailure = ex;
            // E12.4: HTTP 200 with an unparseable body is "invalid response";
            // other failures carry the exception type/message (network/timeout).
            LastErrorDetail = LastHttpStatusCode == 200 && ex is JsonException
                ? "invalid response"
                : $"{ex.GetType().Name}: {ex.Message}";
            return new UpdateCheckResult(UpdateCheckOutcome.Failed);
        }
    }

    private static HttpClient CreateClient(HttpMessageHandler? handler)
    {
        var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = CheckTimeout;
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RacingHub", AppVersion.Version));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static string? ResolveFakeUpdateVersion()
        => typeof(UpdateCheckService).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "FakeUpdateVersion")?.Value;

    private static string? NormalizeTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return null;
        }

        string trimmed = tag.Trim();
        return trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? trimmed[1..] : trimmed;
    }

    /// <summary>SemVer comparison: positive when <paramref name="left"/> is newer. Throws <see cref="FormatException"/> on malformed input.</summary>
    internal static int CompareVersions(string left, string right)
    {
        (long[] leftCore, string[]? leftPre) = SplitSemVer(left);
        (long[] rightCore, string[]? rightPre) = SplitSemVer(right);

        int coreLen = Math.Max(leftCore.Length, rightCore.Length);
        for (int i = 0; i < coreLen; i++)
        {
            long l = i < leftCore.Length ? leftCore[i] : 0;
            long r = i < rightCore.Length ? rightCore[i] : 0;
            if (l != r)
            {
                return l.CompareTo(r);
            }
        }

        // A release outranks any prerelease of the same core version.
        if (leftPre is null && rightPre is null)
        {
            return 0;
        }

        if (leftPre is null)
        {
            return 1;
        }

        if (rightPre is null)
        {
            return -1;
        }

        int preLen = Math.Max(leftPre.Length, rightPre.Length);
        for (int i = 0; i < preLen; i++)
        {
            if (i >= leftPre.Length)
            {
                return -1;
            }

            if (i >= rightPre.Length)
            {
                return 1;
            }

            string l = leftPre[i];
            string r = rightPre[i];
            bool lNum = long.TryParse(l, out long ln);
            bool rNum = long.TryParse(r, out long rn);
            int cmp = (lNum, rNum) switch
            {
                (true, true) => ln.CompareTo(rn),
                (true, false) => -1, // numeric identifiers rank below alphanumeric ones
                (false, true) => 1,
                _ => string.CompareOrdinal(l, r),
            };
            if (cmp != 0)
            {
                return cmp;
            }
        }

        return 0;
    }

    private static (long[] Core, string[]? Prerelease) SplitSemVer(string version)
    {
        string corePart = version;
        string? prePart = null;
        int plus = corePart.IndexOf('+');
        if (plus >= 0)
        {
            corePart = corePart[..plus]; // build metadata does not affect precedence
        }

        int dash = corePart.IndexOf('-');
        if (dash >= 0)
        {
            prePart = corePart[(dash + 1)..];
            corePart = corePart[..dash];
        }

        if (corePart.Length == 0)
        {
            throw new FormatException($"Malformed version '{version}'.");
        }

        string[] pieces = corePart.Split('.');
        var core = new long[pieces.Length];
        for (int i = 0; i < pieces.Length; i++)
        {
            if (!long.TryParse(pieces[i], out long n) || n < 0 || pieces[i].Any(c => !char.IsDigit(c)))
            {
                throw new FormatException($"Malformed version '{version}'.");
            }

            core[i] = n;
        }

        string[]? prerelease = prePart is null ? null : prePart.Split('.');
        if (prerelease is not null && prerelease.Any(string.IsNullOrEmpty))
        {
            throw new FormatException($"Malformed version '{version}'.");
        }

        return (core, prerelease);
    }
}

public partial class AboutViewModel(LocalizationService loc, Action<DiagLevel, string, object[]?>? journal = null) : ObservableObject
{
    private readonly Action<DiagLevel, string, object[]?>? _journal = journal;

    private UpdateCheckOutcome? _lastOutcome;

    /// <summary>E12.2: raised when a check finds a newer stable release (drives the
    /// menu notification block in MainViewModel, latched for the whole session).</summary>
    public event Action? UpdateAvailableChanged;

    /// <summary>Latest stable version without the "v" prefix, when known.</summary>
    public string? LatestVersion { get; private set; }

    /// <summary>Browser URL of the latest release page, when known.</summary>
    public string? ReleaseUrl { get; private set; }

    [ObservableProperty]
    private string _updateStatusText = string.Empty;

    /// <summary>True while the status renders in neutral secondary color: checking,
    /// source not configured, or a failed check (E12.2-fix1: lime is reserved for
    /// "up to date" and "update available").</summary>
    [ObservableProperty]
    private bool _isUpdateStatusNeutral = true;

    /// <summary>E12.2-fix1: the "update available" status is a link (underline +
    /// hand cursor in About); every other status renders as plain text.</summary>
    public bool IsUpdateStatusLink => _lastOutcome == UpdateCheckOutcome.UpdateAvailable && !string.IsNullOrEmpty(LatestVersion);

    public string VersionText => AppVersion.DisplayText;

    public bool IsCheckingUpdates { get; private set; }

    [RelayCommand]
    public async Task CheckUpdatesAsync()
    {
        if (IsCheckingUpdates)
        {
            return;
        }

        IsCheckingUpdates = true;
        _lastOutcome = null;
        IsUpdateStatusNeutral = true;
        UpdateStatusText = loc["About_UpdateChecking"];
        try
        {
            UpdateCheckResult result = await UpdateCheckService.CheckAsync();
            _lastOutcome = result.Outcome;
            IsUpdateStatusNeutral = result.Outcome is UpdateCheckOutcome.NotConfigured or UpdateCheckOutcome.Failed;
            UpdateStatusText = StatusTextFor(result.Outcome);
            if (result.Outcome == UpdateCheckOutcome.UpdateAvailable && !string.IsNullOrEmpty(result.LatestVersion))
            {
                LatestVersion = result.LatestVersion;
                ReleaseUrl = result.ReleaseUrl;
                UpdateAvailableChanged?.Invoke();
            }

            OnPropertyChanged(nameof(IsUpdateStatusLink));

            // E12.4: one journal entry per completed request (automatic or
            // manual) with the per-request detail; statics were reset at the
            // start of CheckAsync so no previous cause can leak in.
            _journal?.Invoke(
                result.Outcome == UpdateCheckOutcome.Failed ? DiagLevel.Warn : DiagLevel.Info,
                result.Outcome switch
                {
                    UpdateCheckOutcome.UpToDate => "Diag_MsgUpdateCheckUpToDate",
                    UpdateCheckOutcome.UpdateAvailable => "Diag_MsgUpdateCheckAvailable",
                    UpdateCheckOutcome.Failed => "Diag_MsgUpdateCheckFailed",
                    _ => "Diag_MsgUpdateCheckNotConfigured",
                },
                result.Outcome switch
                {
                    UpdateCheckOutcome.UpToDate => new object[] { AppVersion.Version },
                    UpdateCheckOutcome.UpdateAvailable => new object[] { result.LatestVersion ?? string.Empty },
                    UpdateCheckOutcome.Failed => new object[] { UpdateCheckService.LastErrorDetail ?? "unknown" },
                    _ => Array.Empty<object>(),
                });
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    private string StatusTextFor(UpdateCheckOutcome outcome) => outcome switch
    {
        UpdateCheckOutcome.UpToDate => loc["About_UpdateUpToDate"],
        UpdateCheckOutcome.UpdateAvailable => loc["About_UpdateAvailable"],
        UpdateCheckOutcome.Failed => loc["About_UpdateFailed"],
        UpdateCheckOutcome.NotConfigured => loc["About_UpdateNotConfigured"],
        _ => loc["About_UpdateNotConfigured"],
    };

    /// <summary>Re-localizes the current update status after a RU/EN switch, without a restart.</summary>
    public void RefreshTexts()
    {
        if (IsCheckingUpdates)
        {
            IsUpdateStatusNeutral = true;
            UpdateStatusText = loc["About_UpdateChecking"];
        }
        else if (_lastOutcome is { } outcome)
        {
            IsUpdateStatusNeutral = outcome is UpdateCheckOutcome.NotConfigured or UpdateCheckOutcome.Failed;
            UpdateStatusText = StatusTextFor(outcome);
        }
    }
}

public partial class DiagnosticsViewModel(LocalizationService loc) : ObservableObject
{
    private readonly DiagnosticJournal _journal = new();
    private SettingsSnapshot? _snapshot;
    private long _lastParseErrors;

    public ObservableCollection<DiagEntryViewModel> VisibleEntries { get; } = [];

    [ObservableProperty]
    private string _selectedFilter = "all";

    [ObservableProperty]
    private string _deviceNameText = "—";

    [ObservableProperty]
    private string _licenseText = "—";

    [ObservableProperty]
    private string _firmwareText = "—";

    // E12.3 (D6/R3): no compatibility-by-version status. Diagnostics shows the
    // factual firmware version only; no warning or restriction is derived
    // from the version number.

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private string _telemetryRateText = "—";

    [ObservableProperty]
    private string _packetsReceivedText = "0";

    [ObservableProperty]
    private string _readErrorsText = "0";

    [ObservableProperty]
    private string _disconnectsText = "0";

    public string ConnectionText => IsConnected ? loc["Page_Diag_Connected"] : loc["Page_Diag_Disconnected"];

    /// <summary>E12.4 (D8): "ok" renders green (AccentBrush), "neutral" renders
    /// the neutral gray (SecondaryTextBrush) via StatusBrushConverter.</summary>
    public string ConnectionKind => IsConnected ? "ok" : "neutral";

    partial void OnIsConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(ConnectionText));
        OnPropertyChanged(nameof(ConnectionKind));
    }

    public void ApplySnapshot(SettingsSnapshot? snapshot)
    {
        _snapshot = snapshot;
        if (snapshot is null)
        {
            DeviceNameText = "—";
            LicenseText = "—";
            FirmwareText = "—";
            return;
        }

        DeviceNameText = "FFBeast Wheel";
        LicenseText = snapshot.IsRegistered ? loc["Footer_LicensePro"] : loc["Footer_LicenseLight"];
        FirmwareText = snapshot.Firmware.ReleaseType == 1
            ? $"RC.{snapshot.Firmware.Major}.{snapshot.Firmware.Minor}.{snapshot.Firmware.Patch}"
            : snapshot.Firmware.ToString();
        // E12.3 (R3): factual firmware text only — no confirmed/not-confirmed
        // status is derived from the firmware version.
    }

    public void RefreshCounters(SessionCounters? counters, double telemetryRateHz)
    {
        PacketsReceivedText = (counters?.PacketsReceived ?? 0).ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
        ReadErrorsText = (counters?.TelemetryParseErrors ?? 0).ToString();
        DisconnectsText = (counters?.Disconnects ?? 0).ToString();
        TelemetryRateText = telemetryRateHz > 0 ? $"{telemetryRateHz:0} {loc["Page_Diag_Hz"]}" : "—";

        long parseErrors = counters?.TelemetryParseErrors ?? 0;
        if (parseErrors > _lastParseErrors)
        {
            AddEntry(DiagLevel.Warn, "Diag_MsgParseErrors", DateTime.Now);
        }

        _lastParseErrors = parseErrors;
    }

    public void AddEntry(DiagLevel level, string messageKey, DateTimeOffset now)
    {
        var entry = new DiagEntryViewModel(
            now.ToString("HH:mm:ss"), level, messageKey) { Message = loc[messageKey] };
        AddEntryDeduped(entry);
    }

    /// <summary>Journal entry with formatted safe tokens (field/outcome names only,
    /// never payloads or identifiers) — used for write/save command outcomes.</summary>
    private static string FormatMessage(string template, object[]? args)
        => args is { Length: > 0 }
            ? string.Format(System.Globalization.CultureInfo.InvariantCulture, template, args)
            : template;

    public void AddFormattedEntry(DiagLevel level, string messageKey, DateTimeOffset now, params object[] args)
    {
        string message = FormatMessage(loc[messageKey], args);
        var entry = new DiagEntryViewModel(
            now.ToString("HH:mm:ss"), level, messageKey)
        {
            Message = message,
            FormatArgs = args.Length == 0 ? null : (object[])args.Clone(),
        };
        AddEntryDeduped(entry);
    }

    /// <summary>E12.4: appends without collapsing consecutive identical entries —
    /// used for per-request diagnostics (update checks, pedal errors) so every
    /// request is represented even when its text repeats.</summary>
    public void AddEntryDirect(DiagLevel level, string messageKey, DateTimeOffset now, params object[] args)
    {
        string message = FormatMessage(loc[messageKey], args);
        var entry = new DiagEntryViewModel(
            now.ToString("HH:mm:ss"), level, messageKey)
        {
            Message = message,
            FormatArgs = args.Length == 0 ? null : (object[])args.Clone(),
        };
        RunOnUi(() => AddEntryIncremental(entry));
    }

    /// <summary>Consecutive identical entries (binding re-triggers) are collapsed;
    /// history is otherwise preserved verbatim, including in the full report.</summary>
    private void AddEntryDeduped(DiagEntryViewModel entry) => RunOnUi(() =>
    {
        DiagEntryViewModel? last = _journal.LastEntry;
        if (last is not null && last.Level == entry.Level && last.Message == entry.Message)
        {
            return;
        }
        AddEntryIncremental(entry);
    });

    /// <summary>E22.2 D22-11: append to the bounded journal and update the
    /// newest-first visible list incrementally instead of Clear + re-add of up
    /// to 1000 rows. Filtering, order and the journal cap stay identical.</summary>
    private void AddEntryIncremental(DiagEntryViewModel entry)
    {
        bool showNew = MatchesFilter(entry);
        DiagEntryViewModel? removed = _journal.Add(entry);
        if (removed is not null && MatchesFilter(removed)
            && VisibleEntries.Count > 0
            && ReferenceEquals(VisibleEntries[VisibleEntries.Count - 1], removed))
        {
            VisibleEntries.RemoveAt(VisibleEntries.Count - 1);
        }

        if (showNew)
        {
            VisibleEntries.Insert(0, entry);
        }
    }

    private bool MatchesFilter(DiagEntryViewModel e) => SelectedFilter switch
    {
        "info" => e.Level == DiagLevel.Info,
        "warn" => e.Level == DiagLevel.Warn,
        "error" => e.Level == DiagLevel.Error,
        _ => true,
    };

    public void ClearJournal() => RunOnUi(() =>
    {
        _journal.Clear();
        RefreshVisible();
    });

    [RelayCommand]
    private void SelectFilter(string? filter)
    {
        if (!string.IsNullOrEmpty(filter))
        {
            SelectedFilter = filter;
        }
    }

    [RelayCommand]
    private void ClearJournalCmd() => ClearJournal();

    [RelayCommand]
    private void CopyReport()
    {
        try
        {
            Clipboard.SetText(BuildFullReport());
        }
        catch (Exception)
        {
            // Clipboard unavailable (e.g. headless test host): copying is best-effort UI only.
        }
    }

    /// <summary>Full diagnostic report text for clipboard — always the complete journal, any filter.</summary>
    public string BuildFullReport()
    {
        var lines = new List<string>
        {
            $"{loc["Page_Diag_DeviceInfo"]}: {DeviceNameText}",
            $"{loc["Page_Diag_License"]}: {LicenseText}",
            $"{loc["Page_Diag_Firmware"]}: {FirmwareText}",
            "USB VID / PID: 045B / 59D7",
            $"{loc["Page_Diag_Packets"]}: {PacketsReceivedText}",
            $"{loc["Page_Diag_ReadErrors"]}: {ReadErrorsText}",
            $"{loc["Page_Diag_Disconnects"]}: {DisconnectsText}",
            string.Empty,
            loc["Page_Diag_Journal"],
        };
        foreach (DiagEntryViewModel e in _journal.Entries)
        {
            lines.Add($"{e.TimeText} {e.LevelText} {e.Message}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Visible journal, newest first (E8.4-fix1); the full report/export stays chronological.</summary>
    private void RefreshVisible()
    {
        VisibleEntries.Clear();
        foreach (DiagEntryViewModel e in _journal.Entries.Reverse())
        {
            if (MatchesFilter(e))
            {
                VisibleEntries.Add(e);
            }
        }
    }

    partial void OnSelectedFilterChanged(string value) => RunOnUi(RefreshVisible);

    public void RefreshTexts() => RunOnUi(() =>
    {
        foreach (DiagEntryViewModel e in _journal.Entries)
        {
            // Fix2: re-format with the retained arguments — assigning the raw
            // localized template here turned formatted entries into "{0}: …".
            e.Message = FormatMessage(loc[e.MessageKey], e.FormatArgs);
        }

        totalApplySnapshotTexts();
        RefreshVisible();
        OnPropertyChanged(nameof(ConnectionText));
    });

    /// <summary>E21.2: all journal/VisibleEntries mutations run on the WPF UI
    /// dispatcher (synchronously when already there or when no Application is
    /// present). Background callers are queued via BeginInvoke; a dispatcher
    /// that is shutting down simply drops the late update.</summary>
    private static void RunOnUi(Action action)
    {
        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        try
        {
            dispatcher.BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // The dispatcher started shutting down between the check and
            // BeginInvoke; never throw during application close.
        }
    }

    private void totalApplySnapshotTexts()
    {
        if (_snapshot is not null)
        {
            ApplySnapshot(_snapshot);
        }
    }
}
