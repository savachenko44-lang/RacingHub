using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;
using RacingPedals.Core;
using RacingHub.App.Center;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.Views.Controls;

namespace RacingHub.App.ViewModels;

public partial class NavItemViewModel(string key, string titleKey, LocalizationService loc) : ObservableObject
{
    public string Key { get; } = key;
    public string TitleKey { get; } = titleKey;

    public string Title => loc[TitleKey];

    internal void RefreshTitle() => OnPropertyChanged(nameof(Title));

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>Adaptive availability (E8.3 periphery): disabled nav items stay visible.</summary>
    [ObservableProperty]
    private bool _isEnabled = true;

    /// <summary>Q15 visibility: the pedals item exists from E10 but stays hidden
    /// until compatible pedals are first discovered in this session.</summary>
    [ObservableProperty]
    private bool _isVisible = true;
}

public partial class MainViewModel : ObservableObject, ISettingsConfirmation, IDisposable
{
    private bool _disposed;
    private static readonly TimeSpan GraphWindow = TimeSpan.FromSeconds(20);

    private readonly Action<string> _saveSelectedPage;
    private readonly Action<string> _saveLanguage;
    private readonly FFBeastSession? _session;
    private readonly PedalSession? _pedalsSession;
    private readonly PresetStore _presetStore;
    private readonly IGameIconProvider _gameIcons;
    // E13 close guard: operation flags report their edges from the setter so
    // the completion notification does not depend on an incidental refresh
    // happening while the flag is set (audit B P1-1). Reporting is deduped by
    // the edge detector in ReportActiveOperationChanged.
    private bool _presetOperationInProgressBacking;

    private bool _presetOperationInProgress
    {
        get => _presetOperationInProgressBacking;
        set { if (_presetOperationInProgressBacking != value) { _presetOperationInProgressBacking = value; OnOperationStateChanged(); } }
    }

    // E8: whole backup-restore operation guard (also locks editors/commands).
    private bool _backupOperationInProgressBacking;
    private bool _backupOperationInProgress
    {
        get => _backupOperationInProgressBacking;
        set { if (_backupOperationInProgressBacking != value) { _backupOperationInProgressBacking = value; OnOperationStateChanged(); } }
    }
    private readonly Func<bool>? _confirmDfu;
    private bool _dfuInProgressBacking;

    private bool _dfuInProgress
    {
        get => _dfuInProgressBacking;
        set { if (_dfuInProgressBacking != value) { _dfuInProgressBacking = value; OnOperationStateChanged(); } }
    }
    // E10 П-2: samples not yet handed to the graph (drained as small chunks on the
    // timer tick instead of copying the whole 20 s history every tick) and the last
    // 5 s of timestamps for the O(1) telemetry-rate counter. Both pruned under the
    // same lock on enqueue, so they stay bounded while the page is hidden. (The
    // former second full-history queue was removed in review follow-up: pending
    // plus _newestSampleTimestamp/_hasTelemetry carry all needed state.)
    private readonly Queue<FfbSample> _graphPending = [];
    private readonly Queue<DateTimeOffset> _recentFeed = [];
    private DateTimeOffset _newestSampleTimestamp = DateTimeOffset.MinValue;
    private readonly object _samplesLock = new();
    // E0-fix1: dispatcher captured at construction (the production UI thread
    // or the STA test thread). Snapshot publication is serialized onto it;
    // a background caller never mutates UI-bound collections inline.
    private readonly Dispatcher? _uiDispatcher;
    // E0-fix2: serializes snapshot publication bodies (also for hosts whose
    // VM has no captured dispatcher) and carries the monotonic publication
    // sequence that rejects stale queued publications.
    private readonly object _snapshotPublicationGate = new();
    private long _snapshotPublicationSequence;
    private long _publishedSnapshotSequence;
    private DispatcherTimer? _liveTimer;
    private DispatcherTimer? _editTimer;
    private DispatcherTimer? _savedClearTimer;

    // E6: UI mirror of the process write lockout (UI-thread only). Set on
    // first observation after a latched write error; cleared only after the
    // session verifies a reconnect (old channel released, same device).
    private bool _writeLockoutLatched;
    private bool _lockoutTerminal;
    private bool _lockoutCycleStarted;
    private bool _lockoutBeginCompleted;
    private bool _deferredInProgressBacking;

    private bool _deferredInProgress
    {
        get => _deferredInProgressBacking;
        set { if (_deferredInProgressBacking != value) { _deferredInProgressBacking = value; OnOperationStateChanged(); } }
    }
    private bool _lockoutClearStarted;
    private Guid _lockoutCycleGeneration;
    private DispatcherTimer? _lockoutClearTimer;
    private string _lockoutClearText = "";
    private readonly Dictionary<(FieldId Field, int Index), long> _pendingEdits = [];

    // Fix5 settings layers: the Desired layer shown by every editor is the
    // confirmed snapshot overridden by _inFlightEdits, then _pendingEdits,
    // with session deferred staging underneath both (see
    // BuildDesiredSnapshot). Baseline stays session.BaselineSnapshot.
    private readonly Dictionary<(FieldId Field, int Index), long> _inFlightEdits = [];
    private bool _applyingSnapshot;
    private bool _editInProgressBacking;

    private bool _editInProgress
    {
        get => _editInProgressBacking;
        set { if (_editInProgressBacking != value) { _editInProgressBacking = value; OnOperationStateChanged(); } }
    }

    private bool _saveInProgressBacking;

    private bool _saveInProgress
    {
        get => _saveInProgressBacking;
        set { if (_saveInProgressBacking != value) { _saveInProgressBacking = value; OnOperationStateChanged(); } }
    }

    // RC-E: post-Save verification binding (RC-D/RC-E). Captured at Save start:
    // the parameters changed in this connection (immediate diff + deferred
    // desired + attempts; a clean Save captures the full baseline set), the
    // device fingerprints, the compatibility id and the connection generation
    // the Save was prepared under. "Saved" is shown only when the expected
    // post-Save reboot disconnect was consumed and a NEW generation snapshot
    // matches all of them — never unconditionally, and never penalizing
    // unrelated parameters the firmware may have applied.
    private sealed class PendingSaveVerification
    {
        public required Dictionary<(FieldId Field, int Index), long?> Expected { get; init; }
        public required string? SerialFingerprint { get; init; }
        public required string? DeviceFingerprint { get; init; }
        public required string CompatibilityId { get; init; }
        public required Guid Generation { get; init; }
        public bool ExpectedDisconnectSeen { get; set; }
    }

    private PendingSaveVerification? _pendingSaveVerificationBacking;

    private PendingSaveVerification? _pendingSaveVerification
    {
        get => _pendingSaveVerificationBacking;
        set { if (!ReferenceEquals(_pendingSaveVerificationBacking, value)) { _pendingSaveVerificationBacking = value; OnOperationStateChanged(); } }
    }

    // E1: disconnect/timeout events can be consumed by the session while
    // TrySavePending is still in flight — before the pending verification is
    // assigned and after the VM flag was already journaled away. These
    // UI-thread latches remember them across that window; cleared at the
    // start of every Save and when consumed at the assignment point.
    private bool _saveInFlightDisconnectSeen;
    private bool _saveInFlightTimedOut;

    // Fix6-fix2: kind of the expected (command-bound) disconnect whose
    // StateChanged transition has not been journaled yet; UI-thread only.
    private ExpectedRestartKind? _expectedDisconnectKind;

    // PRO ranges: one shared engineering confirmation (BrakingLimit / PolePairs /
    // EncoderCPR / PGain / IGain) per connection generation; reset on
    // disconnect/reconnect and validated against request.Generation (D-09).
    private readonly object _engineeringConfirmationGate = new();
    private Guid _engineeringConfirmedGeneration;

    // E21.2-B D-18: generation observed by the UI and the generation the
    // queued immediate edits belong to (stale edits must never be flushed into
    // a new connection before the UI processes the coalesced state events).
    private Guid _observedGeneration;
    private Guid _editQueueGeneration;

    /// <summary>Test hook (internal): replaces the modal confirmation dialog.
    /// Args: title, message, applyText, cancelText. Production code never sets it.</summary>
    internal Func<string, string, string, string, bool>? ConfirmationDialogOverride { get; set; }

    /// <summary>Test hook (internal): replaces the Braking PWM entry warning.
    /// Returns true only to proceed with staging Braking PWM. Production never sets it.</summary>
    internal Func<bool>? BrakingPwmWarningOverride { get; set; }

    /// <summary>Test hook (internal): replaces the preset Power Limit choice
    /// dialog (E4). Args: current PowerLimit (%), preset PowerLimit (%).
    /// Production never sets it; asked on every application whose PowerLimit
    /// differs — deliberately never latched per session.</summary>
    internal Func<long, long, Views.PresetPowerLimitChoice>? PresetPowerLimitDialogOverride { get; set; }
    private bool _centerInProgressBacking;

    private bool _centerInProgress
    {
        get => _centerInProgressBacking;
        set { if (_centerInProgressBacking != value) { _centerInProgressBacking = value; OnOperationStateChanged(); } }
    }

    private bool _rebootInProgressBacking;

    private bool _rebootInProgress
    {
        get => _rebootInProgressBacking;
        set { if (_rebootInProgressBacking != value) { _rebootInProgressBacking = value; OnOperationStateChanged(); } }
    }
    private short _lastPositionRaw;
    private bool _hasTelemetry;
    private bool _wasConnected;

    private const long CenterTelemetryFreshnessMs = 250;
    private const long CenterTelemetryMaxGapMs = 250;
    private const long CenterStationarityMs = 500;
    private const short CenterMaxPositionDelta = 1;
    private const long CenterHoldDurationMs = 2000;
    private const int CenterHoldPollMs = 50;

    private readonly CenterTelemetryState _centerState = new(TimeSpan.FromMilliseconds(CenterTelemetryMaxGapMs), CenterMaxPositionDelta);
    private bool _centerHoldActive;
    private bool _centerHoldCancelled;
    private bool _centerHoldTriggered;
    private long _centerHoldStartMs;
    private DispatcherTimer? _centerHoldTimer;
    private readonly object _centerHoldGate = new();
    private long _centerHoldEpoch;
    private bool _centerHoldExpiryInFlight;
    private Guid _centerHoldGeneration;

    /// <summary>Test hook: monotonic millisecond clock. Production uses TickCount64.</summary>
    internal Func<long>? CenterClockProvider { get; set; }

    private long CenterNow => CenterClockProvider?.Invoke() ?? Environment.TickCount64;

    internal bool IsCenterHoldActive => _centerHoldActive;
    internal bool IsCenterHoldTriggered => _centerHoldTriggered;
    internal bool IsCenterHoldCancelled => _centerHoldCancelled;
    internal bool IsCenterInProgress => _centerInProgress;
    internal bool IsCenterHoldTimerEnabled => _centerHoldTimer?.IsEnabled == true;

    /// <summary>Test-only hook, awaited on the background thread immediately before
    /// the pre-send re-check. Production leaves it null; it lets deterministic
    /// regression tests change the connection/telemetry inside the admission→send
    /// window (A1). Never set by production code.</summary>
    internal Func<Task>? CenterBeforeSendTestHook { get; set; }

    /// <summary>Set by the shell to expose modal/native dialog state to the shared
    /// admission guard. Null means no dialog is known to the VM.</summary>
    public Func<bool>? HasBlockingDialogProvider { get; set; }

    public MainViewModel(
        LocalizationService localization,
        string selectedPageKey,
        Action<string> saveSelectedPage,
        Action<string> saveLanguage)
        : this(localization, selectedPageKey, saveSelectedPage, saveLanguage, session: null)
    {
    }

    public MainViewModel(
        LocalizationService localization,
        string selectedPageKey,
        Action<string> saveSelectedPage,
        Action<string> saveLanguage,
        FFBeastSession? session,
        Func<bool>? confirmDfu = null,
        PresetStore? presetStore = null,
        PedalSession? pedalsSession = null,
        AppSettings? initialAppSettings = null,
        Func<string, bool, bool>? saveAppSetting = null,
        Func<string?, string?, int?, bool>? saveWheelCenterAssignments = null,
        Func<IReadOnlyList<GameEntry>, bool>? saveGames = null,
        string? brakePresetPath = null,
        string? gasPresetPath = null,
        IGameIconProvider? gameIconProvider = null)
    {
        // E0-fix1: capture only a dispatcher this thread actually owns. A VM
        // constructed off the UI thread (e.g. a unit-test worker) must not
        // capture the application dispatcher: that dispatcher may not be
        // pumping for this host, and marshaling there would lose the update.
        if (Application.Current?.Dispatcher is { } appDispatcher && appDispatcher.CheckAccess())
        {
            _uiDispatcher = appDispatcher;
        }
        else if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            _uiDispatcher = Dispatcher.CurrentDispatcher;
        }

        Loc = localization;
        Effects = new EffectsViewModel();
        Engineering = new EngineeringViewModel();
        Periphery = new PeripheryViewModel();
        Backup = new BackupViewModel(localization);
        Diagnostics = new DiagnosticsViewModel(localization);
        // E12.4 (D4/journal): shared journal sink for pedal errors and update checks.
        Action<DiagLevel, string, object[]?> diagJournal = (level, key, args) =>
            Diagnostics.AddEntryDirect(level, key, DateTimeOffset.Now, args ?? Array.Empty<object>());
        About = new AboutViewModel(localization, diagJournal);
        About.UpdateAvailableChanged += OnAboutUpdateAvailable;
        Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgAppStarted", DateTimeOffset.Now);
        _presetStore = presetStore ?? new PresetStore();
        Presets = new PresetsViewModel(localization)
        {
            PreflightProvider = preset => _session?.EvaluatePreset(preset),
        };
        PresetStore.LoadResult loadedPresets = _presetStore.Load();
        Presets.ReplacePresets(loadedPresets.Presets, selectId: null);
        Presets.StoreLoadFailed = loadedPresets.Failed;
        if (loadedPresets.Failed)
        {
            Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgPresetStoreLoadFailed", DateTimeOffset.Now);
        }
        Presets.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(PresetsViewModel.SelectedItem) or nameof(PresetsViewModel.CurrentPreflight))
            {
                NotifyPresetCommands();
            }
        };
        _ = About.CheckUpdatesAsync();
        _saveSelectedPage = saveSelectedPage;
        _saveLanguage = saveLanguage;
        _session = session;
        _confirmDfu = confirmDfu;
        _pedalsSession = pedalsSession;
        Pedals = new PedalsViewModel(localization, pedalsSession, brakePresetPath, gasPresetPath) { Journal = diagJournal };
        Settings = new SettingsViewModel(initialAppSettings, saveAppSetting, saveWheelCenterAssignments);
        Games = new GamesViewModel(localization, initialAppSettings?.Games ?? [], saveGames)
        {
            PresetNameResolver = id => Presets.Items.FirstOrDefault(i => i.Id == id)?.Name,
            PresetInfoProvider = id => Presets.Items.FirstOrDefault(i => i.Id == id) is { } p
                ? (p.Name, p.Preset.GetValue(FieldId.PowerLimit))
                : null,
            EditDialogProvider = ShowGameEditDialog,
            PickExeFileProvider = PickGameExeFile,
            ConfirmProvider = (title, message, confirmText, cancelText, danger) =>
                ShowConfirmDialog(title, message, confirmText, cancelText,
                    showWarningIcon: false, danger: danger, compact: true),
            JournalProvider = (key, args) => Diagnostics.AddFormattedEntry(
                DiagLevel.Info, key, DateTimeOffset.Now, args ?? Array.Empty<object>()),
            ConsentDialogProvider = ShowConsentDialog,
        };
        // E21.2-B v3 D-05: safety guards keep the full conflict predicate plus
        // E6 lockout; the visual availability of game commands uses only the
        // durable UI lock.
        Games.IsHostOperationBusy = () => HasConflictingOperation || _writeLockoutLatched;
        Games.IsVisualOperationBlocked = () => IsEditorLocked;
        Games.HostBusyNotifier = ShowConflictWaitNotification;
        Games.ValidConsentProvider = HasValidPowerLimitConsentForGame;
        _gameIcons = gameIconProvider ?? new GameIconService(RunOnUiThread);
        Games.IconProvider = _gameIcons;
        Presets.PresetsChanged += (_, _) => Games.RefreshPresetOptions(Presets.Items);
        Games.RefreshPresetOptions(Presets.Items);
        Games.RefreshBindingTexts();
        Games.RefreshFilePresence();
        // E17.3: both pages read the same saved games model; any committed
        // games-list change (including bindings) refreshes preset card summaries.
        Games.EntriesChanged += (_, _) => SyncPresetGameBindings();
        SyncPresetGameBindings();
        if (pedalsSession is not null)
        {
            pedalsSession.StateChanged += OnPedalsSessionStateChanged;
            // Q15: page/indicator appear after the first compatible snapshot,
            // not merely after opening a port.
            pedalsSession.SnapshotChanged += (_, snap) =>
            {
                // E10 П-4 (UI level): once the pedals page latch is set, later
                // STREAM snapshots no longer queue a no-op ShowPedalsPage dispatch.
                if (snap?.CompatibleReceived == true && !IsPedalsEverVisible) RunOnUiThread(ShowPedalsPage);
            };
        }

        Pages =
        [
            new NavItemViewModel("main", "Nav_Main", localization),
            new NavItemViewModel("base-settings", "Nav_BaseSettings", localization),
            new NavItemViewModel("periphery", "Nav_Periphery", localization),
            new NavItemViewModel("profiles", "Nav_Profiles", localization),
            // E10/Q15: pedals item hidden until first discovery this session.
            new NavItemViewModel("pedals", "Nav_Pedals", localization) { IsVisible = false },
            new NavItemViewModel("diagnostics", "Nav_Diagnostics", localization),
            new NavItemViewModel("settings", "Nav_Settings", localization),
            new NavItemViewModel("about", "Nav_About", localization),
        ];

        Pages.First(p => p.Key == "pedals").PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NavItemViewModel.IsVisible))
            {
                OnPropertyChanged(nameof(MainPages));
            }
        };

        localization.PropertyChanged += (_, _) =>
        {
            foreach (NavItemViewModel page in Pages)
            {
                page.RefreshTitle();
            }

            OnPropertyChanged(nameof(SelectedPageTitle));
            OnPropertyChanged(nameof(DeviceStatusText));
            OnPropertyChanged(nameof(FooterStatusText));
            OnPropertyChanged(nameof(SaveButtonText));
            OnPropertyChanged(nameof(AvailableUpdateText));
            RefreshValueTexts();
            Diagnostics.RefreshTexts();
            About.RefreshTexts();
            Presets.RefreshTexts();
            Backup.RefreshTexts();
            UpdateBackupState();
            Games.RefreshPresetOptions(Presets.Items);
        };

        SelectPage(NormalizePageKey(selectedPageKey), persist: false);

        if (_session is not null)
        {
            _session.StateChanged += OnSessionStateChanged;
            _session.TelemetryReceivedWithGeneration += OnSessionTelemetryPacket;
            _session.ExpectedDisconnect += OnExpectedDisconnect;
            _session.ExpectedReconnectTimeout += OnExpectedReconnectTimeout;
            if (Application.Current is not null)
            {
                _liveTimer = new DispatcherTimer(DispatcherPriority.Render)
                {
                    Interval = TimeSpan.FromMilliseconds(33),
                };
                _liveTimer.Tick += (_, _) => RefreshLiveValues();
                _liveTimer.Start();
            }

            RefreshSessionState();
        }

        // E8.6 edit pipeline: coalesce slider edits, then write through the
        // protected session path off the UI thread (see OnEditTimerTick).
        Effects.PropertyChanged += OnEditorPropertyChanged;
        Engineering.PropertyChanged += OnEditorPropertyChanged;
        Periphery.PropertyChanged += OnEditorPropertyChanged;
        Periphery.RowEditRequested += OnPeripheryRowEdit;
        if (Application.Current is not null)
        {
            _editTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(700),
            };
            _editTimer.Tick += OnEditTimerTick;
        }
        UpdateBackupState();
    }

    public LocalizationService Loc { get; }

    public EffectsViewModel Effects { get; }
    public EngineeringViewModel Engineering { get; }
    public PeripheryViewModel Periphery { get; }
    // ---- E12.2 update notification (menu block above Diagnostics) ----

    [ObservableProperty]
    private string? _availableUpdateVersion;

    /// <summary>Release page URL from the last check that found a newer version.</summary>
    public string? AvailableReleaseUrl { get; private set; }

    public bool HasUpdateAvailable => !string.IsNullOrEmpty(AvailableUpdateVersion);

    public string AvailableUpdateText => HasUpdateAvailable
        ? string.Format(System.Globalization.CultureInfo.InvariantCulture, Loc["Menu_UpdateAvailable"], "v" + AvailableUpdateVersion)
        : string.Empty;

    private void OnAboutUpdateAvailable()
    {
        // Latched for the whole session (E12.2): closing the details dialog or
        // a later neutral check never dismisses the menu notification.
        AvailableUpdateVersion = About.LatestVersion;
        AvailableReleaseUrl = About.ReleaseUrl;
        OnPropertyChanged(nameof(HasUpdateAvailable));
        OnPropertyChanged(nameof(AvailableUpdateText));
    }

    [RelayCommand]
    private void ShowUpdateDialog()
    {
        // E12.2-fix1: also serves the clickable About status (has current check
        // state), not only the latched menu notification.
        if (!HasUpdateAvailable && !About.IsUpdateStatusLink)
        {
            return;
        }

        string latest = HasUpdateAvailable ? AvailableUpdateVersion! : About.LatestVersion!;
        string releaseUrl = (HasUpdateAvailable ? AvailableReleaseUrl : About.ReleaseUrl) ?? RepositoryInfo.ReleasesUrl;

        var dialog = new Views.UpdateDialog(
            Loc["Update_DialogTitle"],
            string.Format(System.Globalization.CultureInfo.InvariantCulture, Loc["Update_CurrentVersion"], AppVersion.DisplayText),
            string.Format(System.Globalization.CultureInfo.InvariantCulture, Loc["Update_LatestVersion"], "v" + latest),
            Loc["Update_OpenRelease"],
            Loc["Update_OpenFailed"],
            Loc["Common_Close"],
            releaseUrl);
        // Owner only while the main window is actually visible: assigning a
        // closed window throws (shared STA test host keeps a closed MainWindow
        // from an earlier test; in production this is the live main window).
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
        {
            dialog.Owner = owner;
        }

        dialog.ShowDialog();
    }

    public DiagnosticsViewModel Diagnostics { get; }
    public AboutViewModel About { get; }

    public PresetsViewModel Presets { get; }

    /// <summary>E8 Backup &amp; Restore tab state (pure VM/planning only).</summary>
    public BackupViewModel Backup { get; }

    /// <summary>E17.2 user games list state (management dialog + Settings block).</summary>
    public GamesViewModel Games { get; }

    /// <summary>Racing Pedals module (E10), independent of the FFBeast session.</summary>
    public PedalsViewModel Pedals { get; }

    /// <summary>E15.1 settings page state (persisted behavior flags; language stays in Loc).</summary>
    public SettingsViewModel Settings { get; }

    /// <summary>Q15: pedals page/indicator become visible after first discovery.</summary>
    [ObservableProperty] private bool _isPedalsEverVisible;

    /// <summary>Header pedals indicator lit while the pedals link is up.</summary>
    [ObservableProperty] private bool _isPedalsLinkConnected;

    /// <summary>Quick-selector display state (E9 stage 3): the currently matching
    /// preset, or the neutral custom item. Programmatic updates are guarded so the
    /// combo's SelectionChanged only reacts to genuine user choices.</summary>
    [ObservableProperty] private PresetListItemViewModel? _quickSelectedPreset;

    [ObservableProperty] private bool _quickPresetEnabled;

    /// <summary>Monotonic revision of the quick-selector factual display, bumped on
    /// forced <see cref="RefreshQuickPresetState"/> pushes (E9-fix2). Kept for the
    /// VM contract and existing regression tests; the E3 list has no selection
    /// state and does not need imperative control syncing.</summary>
    [ObservableProperty] private int _quickDisplayRevision;

    private bool _quickSelectionGuard;

    public ObservableCollection<NavItemViewModel> Pages { get; }

    private static readonly string[] MainPageKeys = ["main", "base-settings", "periphery", "profiles", "pedals"];

    public IReadOnlyList<NavItemViewModel> MainPages =>
        Pages.Where(p => MainPageKeys.Contains(p.Key) && p.IsVisible).ToList();

    // E2: bottom group order is Diagnostics, Settings, About. The update
    // notification renders above this whole group in MainWindow (E12.2).
    public IReadOnlyList<NavItemViewModel> BottomPages =>
        Pages.Where(p => p.Key is "diagnostics" or "settings" or "about").ToList();

    /// <summary>E2: active tab of the merged Base Settings page. Session-local only.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEffectsTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsEngineeringTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsBackupTabSelected))]
    private string _baseSettingsTab = "effects";

    public bool IsEffectsTabSelected => BaseSettingsTab == "effects";
    public bool IsEngineeringTabSelected => BaseSettingsTab == "engineering";
    public bool IsBackupTabSelected => BaseSettingsTab == "backup";

    [RelayCommand]
    private void SelectBaseTab(string? tab)
    {
        if (tab is "effects" or "engineering" or "backup")
        {
            BaseSettingsTab = tab;
        }
    }

    /// <summary>E6: active tab of the merged Profiles page. Session-local only.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPresetsTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsGamesTabSelected))]
    private string _profilesTab = "presets";

    public bool IsPresetsTabSelected => ProfilesTab == "presets";
    public bool IsGamesTabSelected => ProfilesTab == "games";

    [RelayCommand]
    private void SelectProfilesTab(string? tab)
    {
        if (tab is not ("presets" or "games"))
        {
            return;
        }

        ProfilesTab = tab;
        if (tab == "games" && SelectedPageKey == "profiles")
        {
            Games.RefreshFilePresence();
        }
    }

    /// <summary>E6: explicit link from Main opens Profiles → Presets; direct
    /// sidebar navigation keeps the session-local last tab.</summary>
    [RelayCommand]
    private void OpenProfilesTab(string? tab)
    {
        if (tab is not ("presets" or "games"))
        {
            return;
        }

        ProfilesTab = tab;
        SelectPage("profiles", persist: true);
        if (tab == "games")
        {
            Games.RefreshFilePresence();
        }
    }

    private void OnPedalsSessionStateChanged(object? sender, EventArgs e)
    {
        RunOnUiThread(() =>
        {
            IsPedalsLinkConnected = _pedalsSession?.IsConnected == true;
        });
    }

    private void ShowPedalsPage()
    {
        if (IsPedalsEverVisible) return;
        IsPedalsEverVisible = true;
        Pages.First(p => p.Key == "pedals").IsVisible = true;
    }

    [ObservableProperty]
    private string _selectedPageKey = "main";

    public NavItemViewModel SelectedPage =>
        Pages.First(p => p.Key == SelectedPageKey);

    // E10-fix2 owner decision: pedals page title is "Racing Pedals" in both languages.
    public string SelectedPageTitle => SelectedPageKey == "pedals" ? "Racing Pedals" : Loc[SelectedPage.TitleKey];
    public string SaveButtonText => Loc["Footer_SaveButton"];

    public bool IsRussian => Loc.IsRussian;
    public bool IsEnglish => Loc.IsEnglish;

    /// <summary>E15.2 D3: true while a native Win32 file dialog is open
    /// (not a WPF window — invisible to Application.Current.Windows).</summary>
    public bool HasNativeFileDialogOpen { get; internal set; }

    // ---- Connection / snapshot (E8.2, read-only) ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FooterStatusText))]
    private bool _isDeviceConnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceStatusText))]
    [NotifyPropertyChangedFor(nameof(FooterStatusText))]
    private string _deviceLicenseText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceStatusText))]
    [NotifyPropertyChangedFor(nameof(FooterStatusText))]
    private string _deviceFirmwareText = string.Empty;

    public string DeviceStatusText =>
        IsDeviceConnected
            ? $"FFBeast {DeviceLicenseText} | Firmware {DeviceFirmwareText} | {AppVersion.DisplayText}"
            : Loc["Footer_DeviceDisconnected"];

    // Save & Reboot availability (Setup parity, owner decision 2026-12-12):
    // enabled whenever a supported controller is connected with settings read
    // and no conflicting operation runs — regardless of this session's changes
    // (see RefreshSaveState). Session-change tracking is retained separately
    // for save-result verification and the ordinary-Reboot warning.
    [ObservableProperty]
    private bool _saveEnabled;

    [ObservableProperty]
    private string _saveStatusText = string.Empty;

    /// <summary>Footer status color kind: "error" (red) / "ok" (accent) / "neutral" (secondary).</summary>
    [ObservableProperty]
    private string _saveStatusKind = "neutral";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FooterStatusText))]
    private string _notificationText = string.Empty;

    private string? _footerNotificationKey;

    /// <summary>Non-blocking footer notification (save failures, close wait). Takes precedence over device status.</summary>
    public string FooterStatusText => string.IsNullOrEmpty(NotificationText)
        ? DeviceStatusText
        : NotificationText;

    public void ShowFooterNotification(string key, params object[] args)
    {
        _footerNotificationKey = key;
        NotificationText = args.Length == 0
            ? Loc[key]
            : string.Format(CultureInfo.InvariantCulture, Loc[key], args);
    }

    public void ClearFooterNotification()
    {
        _footerNotificationKey = null;
        NotificationText = string.Empty;
    }

    /// <summary>D-24: clears only the notification owned by <paramref name="key"/>;
    /// a successful background save must not erase an unrelated footer message.</summary>
    public void ClearFooterNotificationIfKey(string key)
    {
        if (_footerNotificationKey == key)
        {
            ClearFooterNotification();
        }
    }

    private void SetSaveStatus(string text, string kind)
    {
        // E6: while the write lockout mirror is active, generic error footers
        // must not hide the lockout reason (operation handlers set their
        // generic failure text after the snapshot refresh that observed it).
        if (_writeLockoutLatched && kind == "error" && text.Length > 0
            && text != Loc["Footer_WriteLockout"] && text != Loc["Footer_WriteLockoutLocked"])
        {
            text = _lockoutTerminal ? Loc["Footer_WriteLockoutLocked"] : Loc["Footer_WriteLockout"];
        }

        SaveStatusText = text;
        SaveStatusKind = kind;
    }

    // ---- Adaptive design tokens (E8.2-fix2, approved 1920x1032 / 1280x720 mocks) ----
    // Interpolated smoothly between the two approved control sizes; no Viewbox scaling.

    [ObservableProperty]
    private double _windowWidth = 1920;

    [ObservableProperty]
    private double _windowHeight = 1032;

    // E12.2: factors are quantized so token notifications fire only at step
    // boundaries during a resize drag (no timers/throttling); endpoints 0/1 exact.
    // E22.2 D22-01: global quantum 1/32 (was 1/64) halves the number of
    // synchronous token bursts / secondary layout passes during a drag; pedal
    // tokens keep their own 1/16 quantum below.
    private const int FactorQuantizationSteps = 32;

    // E12.2-fix1: pedal tokens on the 'Pedals' page quantize to their own,
    // coarser step (1/16) so a width drag raises far fewer pedal-token
    // notifications (and pedal-page layout passes) than the global 1/32.
    // Only the five pedal tokens use it; all other tokens, pages, graphs,
    // telemetry and the protocol keep the global 1/32 quantum unchanged.
    private const int PedalFactorQuantizationSteps = 16;

    private static double QuantizeFactor(double t, int steps) =>
        Math.Round(t * steps, MidpointRounding.AwayFromZero) / steps;

    private double WidthFactor => QuantizeFactor(Math.Clamp((WindowWidth - 1280) / 640.0, 0, 1), FactorQuantizationSteps);
    private double HeightFactor => QuantizeFactor(Math.Clamp((WindowHeight - 720) / 312.0, 0, 1), FactorQuantizationSteps);

    /// <summary>Width factor for pedal tokens only: coarser 1/16 quantum so
    /// pedal font/size tokens change roughly 2x less often on a width drag.</summary>
    private double PedalWidthFactor => QuantizeFactor(Math.Clamp((WindowWidth - 1280) / 640.0, 0, 1), PedalFactorQuantizationSteps);

    /// <summary>Height factor for pedal tokens only: coarser 1/16 quantum.</summary>
    private double PedalHeightFactor => QuantizeFactor(Math.Clamp((WindowHeight - 720) / 312.0, 0, 1), PedalFactorQuantizationSteps);

    private static double Lerp(double compact, double full, double t) => compact + (full - compact) * t;

    public double MenuWidth => Lerp(240, 260, WidthFactor);
    public double MenuFontSize => Lerp(16, 18, WidthFactor);
    public double FooterFontSize => Lerp(13, 16, WidthFactor);
    public double PageTitleFontSize => Lerp(26, 32, WidthFactor);
    public double BlockFontSize => Lerp(18, 24, WidthFactor);
    public double ValueFontSize => Lerp(20, 26, WidthFactor);
    public double AngleFontSize => Lerp(32, 44, WidthFactor);
    public double ValueBoxHeight => Lerp(38, 48, WidthFactor);
    public double ValueBoxWidth => Lerp(110, 140, WidthFactor);
    public double SliderTrackHeight => Lerp(8, 10, WidthFactor);
    public double SliderThumbSize => Lerp(18, 22, WidthFactor);
    public double WheelDiameter => Lerp(260, 354, WidthFactor);
    public double GraphPanelHeight => Lerp(138, 216, HeightFactor);
    public double GraphLabelFontSize => Lerp(12, 15, HeightFactor);
    public double GraphTitleFontSize => Lerp(16, 20, WidthFactor);
    public double PresetFontSize => Lerp(16, 20, WidthFactor);
    public double QuickPresetSecondaryFontSize => Lerp(12, 15, WidthFactor);
    public double CenterButtonWidth => Lerp(140, 200, WidthFactor);
    public double CenterButtonHeight => Lerp(30, 48, WidthFactor);
    public Thickness ContentPadding => new(Lerp(20, 28, WidthFactor));

    // ---- E8.3 tokens (approved Effects/Engineering/Periphery mocks; Main page tokens above unchanged) ----

    public double E83ValueBoxWidth => Lerp(80, 100, WidthFactor);
    /// <summary>E4: measured RU/EN longest-label column for the Effects grid.</summary>
    public double EffectsLabelColumnWidth => Lerp(220, 276, WidthFactor);
    /// <summary>E4: measured RU/EN longest-label column for the Engineering grid.</summary>
    public double EngineeringLabelColumnWidth => Lerp(164, 200, WidthFactor);
    public double EngineeringServiceButtonWidth => Lerp(240, 310, WidthFactor);
    public Thickness EngineeringPanelPadding => new(Lerp(14, 32, WidthFactor), Lerp(8, 20, WidthFactor), Lerp(14, 32, WidthFactor), Lerp(8, 20, WidthFactor));
    public Thickness EngineeringRowBottomMargin => new(0, 0, 0, Lerp(6, 12, WidthFactor));
    public Thickness EngineeringPanelStackTopMargin => new(0, Lerp(8, 14, WidthFactor), 0, 0);
    public Thickness EngineeringNoteTopMargin => new(0, Lerp(2, 4, WidthFactor), 0, 0);
    /// <summary>E4: gap between the two inner Effects columns; includes the page gap,
    /// both card borders and the card's horizontal padding on both sides so top and
    /// bottom slider tracks match exactly.</summary>
    public double EffectsColumnGap => Lerp(44.5, 84.5, WidthFactor);
    public double DropdownWidth => Lerp(215, 300, WidthFactor);
    public double ButtonsDropdownWidth => Lerp(110, 170, WidthFactor);
    public double DropdownFontSize => Lerp(16, 18, WidthFactor);
    public double ToggleTrackWidth => Lerp(56, 64, WidthFactor);
    public double ToggleTrackHeight => Lerp(28, 32, WidthFactor);
    public double ToggleThumbSize => Lerp(20, 24, WidthFactor);
    public double ToggleTextSize => Lerp(18, 20, WidthFactor);
    public double PanelGapWidth => Lerp(14, 18, WidthFactor);
    public double TabsHeight => Lerp(44, 48, WidthFactor);

    public Thickness PanelPaddingFull => new(Lerp(14, 32, WidthFactor), Lerp(19, 39, WidthFactor), Lerp(14, 32, WidthFactor), Lerp(32, 40, WidthFactor));
    public Thickness FirstFieldTopMargin => new(0, Lerp(14, 25, WidthFactor), 0, 0);
    public Thickness SliderRowBottomMargin => new(0, 0, 0, Lerp(12, 25, WidthFactor));
    public Thickness ToggleTopMargin => new(0, Lerp(20, 33, WidthFactor), 0, 0);
    public Thickness ControlRowBottomMargin => new(0, 0, 0, Lerp(16, 24, WidthFactor));
    public Thickness SpiRowBottomMargin => new(0, 0, 0, Lerp(30, 40, WidthFactor));
    public Thickness ButtonsRowBottomMargin => new(0, 0, 0, Lerp(8, 24, WidthFactor));
    public Thickness AxesRowBottomMargin => new(0, 0, 0, Lerp(-6, 25, WidthFactor));
    public Thickness AxesFirstTopMargin => new(0, Lerp(8, 25, WidthFactor), 0, 0);
    public Thickness PanelStackTopMargin => new(0, Lerp(14, 18, WidthFactor), 0, 0);
    public Thickness SpiFirstRowMargin => new(0, Lerp(14, 25, WidthFactor), 0, Lerp(30, 40, WidthFactor));

    // ---- E8.4 tokens (Diagnostics/About mocks) ----

    public double LogAreaHeight => Lerp(120, 168, WidthFactor);

    // ---- E9 preset page tokens (mock 08 layout, adaptive sizes) ----

    public double PresetCardHeight => Lerp(56, 72, WidthFactor);
    public double PresetCardTitleFontSize => Lerp(15, 19, WidthFactor);
    public double PresetRowHeight => Lerp(21, 34, HeightFactor);

    /// <summary>Presets panel padding: same horizontal scale as other pages, tighter
    /// vertical padding in the compact size (owner cosmetic decision).</summary>
    public Thickness PresetPanelPadding => new(Lerp(14, 32, WidthFactor), Lerp(6, 39, WidthFactor), Lerp(14, 32, WidthFactor), Lerp(6, 39, WidthFactor));

    // ---- E10 pedals tokens (mock 11 at 1280x720, extrapolated by the same adaptive system) ----

    public double PedalsAxisFontSize => Lerp(26, 34, PedalWidthFactor);
    public double PedalsTileHeight => Lerp(54, 66, PedalWidthFactor);
    public double PedalsGraphMinHeight => Lerp(120, 170, PedalHeightFactor);
    public double PedalsSavePresetWidth => Lerp(114, 124, PedalWidthFactor);
    public double PedalsResetCurveWidth => Lerp(148, 176, PedalWidthFactor);
    public double PresetValueColumnWidth => Lerp(110, 140, WidthFactor);
    public double PresetButtonHeight => Lerp(28, 34, WidthFactor);
    public double GamePresetSelectorWidth => Lerp(330, 420, WidthFactor);
    public double GameIconSize => Lerp(36, 40, WidthFactor);
    public double AboutLogoDiameter => Lerp(76, 104, WidthFactor);
    public double AboutButtonWidth => Lerp(190, 220, WidthFactor);
    public Thickness DiagRowBottomMargin => new(0, 0, 0, Lerp(9, 19, WidthFactor));
    public Thickness ServiceButtonTopMargin => new(0, Lerp(12, 16, WidthFactor), 0, 0);

    /// <summary>Wheel panel padding: (left/right, top/bottom) from the approved mocks.</summary>
    public Thickness WheelPanelPadding
    {
        get
        {
            double x = Lerp(20, 28, WidthFactor);
            double y = Lerp(10, 24, WidthFactor);
            return new Thickness(x, y, x, y);
        }
    }

    partial void OnWindowWidthChanged(double value) => RaiseTokenNotifications();
    partial void OnWindowHeightChanged(double value) => RaiseTokenNotifications();

    // E10 П-6: every token below is a pure Lerp of WidthFactor and/or HeightFactor,
    // so a token's value can only change when its factor changed. Notifications are
    // raised only for the factor group that actually changed (no throttling/debounce):
    // a width-only resize no longer re-evaluates height tokens and vice versa, and
    // resizes past the clamp points (factors 0/1) raise nothing at all.
    private static readonly string[] WidthTokenNames =
    [
        nameof(MenuWidth), nameof(MenuFontSize), nameof(FooterFontSize), nameof(PageTitleFontSize),
        nameof(BlockFontSize), nameof(ValueFontSize), nameof(AngleFontSize), nameof(ValueBoxHeight),
        nameof(ValueBoxWidth), nameof(SliderTrackHeight), nameof(SliderThumbSize), nameof(WheelDiameter),
        nameof(GraphTitleFontSize), nameof(PresetFontSize), nameof(QuickPresetSecondaryFontSize),
        nameof(CenterButtonWidth), nameof(CenterButtonHeight), nameof(ContentPadding), nameof(WheelPanelPadding),
        nameof(E83ValueBoxWidth), nameof(EffectsLabelColumnWidth), nameof(EngineeringLabelColumnWidth),
        nameof(EngineeringServiceButtonWidth), nameof(EngineeringPanelPadding), nameof(EngineeringRowBottomMargin),
        nameof(EngineeringPanelStackTopMargin), nameof(EngineeringNoteTopMargin), nameof(EffectsColumnGap),
        nameof(DropdownWidth), nameof(ButtonsDropdownWidth), nameof(DropdownFontSize),
        nameof(ToggleTrackWidth), nameof(ToggleTrackHeight), nameof(ToggleThumbSize), nameof(ToggleTextSize),
        nameof(PanelGapWidth), nameof(TabsHeight), nameof(PanelPaddingFull), nameof(FirstFieldTopMargin),
        nameof(SliderRowBottomMargin), nameof(ToggleTopMargin), nameof(ControlRowBottomMargin), nameof(SpiRowBottomMargin),
        nameof(ButtonsRowBottomMargin), nameof(AxesRowBottomMargin), nameof(PanelStackTopMargin), nameof(SpiFirstRowMargin), nameof(AxesFirstTopMargin),
        nameof(LogAreaHeight), nameof(AboutLogoDiameter), nameof(AboutButtonWidth), nameof(DiagRowBottomMargin), nameof(ServiceButtonTopMargin),
        nameof(PresetCardHeight), nameof(PresetCardTitleFontSize), nameof(PresetValueColumnWidth), nameof(PresetButtonHeight), nameof(PresetPanelPadding),
        nameof(GamePresetSelectorWidth), nameof(GameIconSize),
    ];

    /// <summary>Pedal tokens only (E12.2-fix1): raised on the pedal-factor
    /// step boundaries (1/16), not on every global width-factor change.</summary>
    private static readonly string[] PedalWidthTokenNames =
    [
        nameof(PedalsAxisFontSize), nameof(PedalsTileHeight),
        nameof(PedalsSavePresetWidth), nameof(PedalsResetCurveWidth),
    ];

    private static readonly string[] HeightTokenNames =
    [
        nameof(GraphPanelHeight), nameof(GraphLabelFontSize),
        nameof(PresetRowHeight),
    ];

    /// <summary>Pedal tokens only (E12.2-fix1): raised on the pedal-factor
    /// step boundaries (1/16), not on every global height-factor change.</summary>
    private static readonly string[] PedalHeightTokenNames =
    [
        nameof(PedalsGraphMinHeight),
    ];

    // Initialised to the constructor defaults (WindowWidth 1920 / WindowHeight 1032,
    // both factors 1): bindings read the initial token values on hookup, so the first
    // resize only needs to notify groups that actually move away from those values.
    // Pedal factors are tracked separately: pedal tokens notify only when the
    // coarser pedal quantum changes (E12.2-fix1).
    private double _lastNotifiedWidthFactor = 1.0;
    private double _lastNotifiedHeightFactor = 1.0;
    private double _lastNotifiedPedalWidthFactor = 1.0;
    private double _lastNotifiedPedalHeightFactor = 1.0;

    private void RaiseTokenNotifications()
    {
        double wf = WidthFactor;
        double hf = HeightFactor;
        double pwf = PedalWidthFactor;
        double phf = PedalHeightFactor;

        bool wChanged = wf != _lastNotifiedWidthFactor;
        bool hChanged = hf != _lastNotifiedHeightFactor;
        bool pwChanged = pwf != _lastNotifiedPedalWidthFactor;
        bool phChanged = phf != _lastNotifiedPedalHeightFactor;

        if (!wChanged && !hChanged && !pwChanged && !phChanged)
        {
            return;
        }

        if (wChanged)
        {
            foreach (string name in WidthTokenNames)
            {
                OnPropertyChanged(name);
            }
        }

        if (hChanged)
        {
            foreach (string name in HeightTokenNames)
            {
                OnPropertyChanged(name);
            }
        }

        if (pwChanged)
        {
            foreach (string name in PedalWidthTokenNames)
            {
                OnPropertyChanged(name);
            }
        }

        if (phChanged)
        {
            foreach (string name in PedalHeightTokenNames)
            {
                OnPropertyChanged(name);
            }
        }

        _lastNotifiedWidthFactor = wf;
        _lastNotifiedHeightFactor = hf;
        _lastNotifiedPedalWidthFactor = pwf;
        _lastNotifiedPedalHeightFactor = phf;
    }

    [ObservableProperty]
    private double? _motionRangeValue;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WheelMotionRange))]
    private double _totalEffectValue;

    [ObservableProperty]
    private bool _hasTotalEffectValue;

    [ObservableProperty]
    private double _powerLimitValue;

    [ObservableProperty]
    private bool _hasPowerLimitValue;

    public double? WheelMotionRange => MotionRangeValue;

    [ObservableProperty]
    private string _motionValueText = "—";

    [ObservableProperty]
    private string _totalValueText = "—";

    [ObservableProperty]
    private string _powerValueText = "—";

    [ObservableProperty]
    private string _angleText = "—";

    [ObservableProperty]
    private double _liveAngleDegrees;

    [ObservableProperty]
    private IReadOnlyList<FfbSample>? _graphSamples;

    partial void OnSelectedPageKeyChanged(string value)
    {
        // E2: keep direct assignments safe too (commands already normalize
        // before assigning): unknown/legacy keys and undiscovered pedals fall
        // back to Home without touching the profile.
        string normalized = NormalizePageKey(value);
        if (normalized == "pedals" && !IsPedalsEverVisible)
        {
            normalized = "main";
        }

        if (!Pages.Any(p => p.Key == normalized))
        {
            normalized = "main";
        }

        if (!string.Equals(normalized, value, StringComparison.Ordinal))
        {
            SelectedPageKey = normalized;
            return;
        }

        // E16.2: an unfinished wheel-center assignment is cancelled when the
        // Settings page is left; previously assigned values stay unchanged.
        if (value != "settings" && Settings is { } settingsViewModel)
        {
            settingsViewModel.CancelWheelCenterCapture();
        }

        // E6: re-check game EXE presence when the Games tab becomes visible;
        // the single games UI now lives only in Profiles.
        if (value == "profiles" && ProfilesTab == "games")
        {
            Games.RefreshFilePresence();
        }

        foreach (NavItemViewModel page in Pages)
        {
            page.IsSelected = page.Key == value;
        }

        OnPropertyChanged(nameof(SelectedPage));
        OnPropertyChanged(nameof(SelectedPageTitle));
    }

    partial void OnIsDeviceConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(DeviceStatusText));
        if (!value)
        {
            ClearDeviceUiOnDisconnect();
        }
    }

    private void ClearDeviceUiOnDisconnect()
    {
        // E0-fix2: clearing mutates UI-bound collections; serialize on the UI
        // thread (or under the publication gate when no dispatcher captured).
        if (TryMarshalToUi(ClearDeviceUiOnDisconnect))
        {
            return;
        }

        Monitor.Enter(_snapshotPublicationGate);
        try
        {

        // E21.2-B D-18: also runs on a coalesced Connected→new-generation
        // transition while the session is already Connected again; suppress
        // editor change handlers so clearing old values never queues writes
        // for the new connection.
        bool previousApplying = _applyingSnapshot;
        _applyingSnapshot = true;
        try
        {
            MotionRangeValue = null;
            HasTotalEffectValue = false;
            HasPowerLimitValue = false;
            Effects.Apply(null);
            Engineering.Apply(null);
            Periphery.Apply(null);
            Diagnostics.ApplySnapshot(null);
            NavItemViewModel periphery = Pages.First(p => p.Key == "periphery");
            periphery.IsEnabled = PeripheryAvailability.IsAvailable(null);
            DeviceLicenseText = string.Empty;
            DeviceFirmwareText = string.Empty;
            AngleText = "—";
            LiveAngleDegrees = 0;
            RefreshValueTexts();
        }
        finally
        {
            _applyingSnapshot = previousApplying;
        }
        }
        finally
        {
            Monitor.Exit(_snapshotPublicationGate);
        }
    }

    [RelayCommand]
    private void Navigate(string key) => SelectPage(key, persist: true);

    /// <summary>DFU switch visual availability: durable UI lock only; short
    /// operations conflict-check in the entry guard without toggling IsEnabled.</summary>
    public bool CanSwitchToDfu => !IsEditorLocked
        && _session?.State == SessionConnectionState.Connected;

    /// <summary>Protected DFU switch (0x03): explicit owner confirmation first,
    /// then wait for any in-flight field write, then exactly one send through the
    /// session's protected writer path on a background thread. No firmware flashing
    /// is performed.</summary>
    [RelayCommand(CanExecute = nameof(CanSwitchToDfu), AllowConcurrentExecutions = true)]
    private async Task SwitchToDfuAsync()
    {
        if (_session is null || _session.State != SessionConnectionState.Connected
            || _writeLockoutLatched)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        // RC-D: bind the confirmation to the connection generation it was shown
        // for; a swap/reconnect during the dialog refuses the send.
        Guid generation = _session.CurrentGeneration;
        if (generation == Guid.Empty)
        {
            return;
        }
        bool confirmed = _confirmDfu?.Invoke() ?? ConfirmDfuWithDialog();
        if (!confirmed)
        {
            return;
        }

        // Recheck after the modal confirmation: another operation, generation
        // change, disconnect or lockout during the dialog blocks the send.
        if (_session is null || _session.State != SessionConnectionState.Connected
            || _session.CurrentGeneration != generation || HasConflictingOperation || _writeLockoutLatched)
        {
            Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgDfuFailed", DateTimeOffset.Now);
            return;
        }

        _dfuInProgress = true;
        try
        {
            if (!await WaitForInFlightEditAsync(generation, timeoutJournalLabel: null)
                || !IsSameConnectedGeneration(generation)
                || _writeLockoutLatched
                || HasOtherConflictingOperation(ignoreDfu: true))
            {
                Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgDfuFailed", DateTimeOffset.Now);
                return;
            }
            var result = await Task.Run(() => _session.TrySwitchToDfu(generation));
            // A successful DFU send intentionally disconnects the session (so
            // CurrentGeneration becomes empty); outcome Sent is still a sent
            // command, never a failed one.
            Diagnostics.AddEntry(
                result.Outcome == GenericCommandOutcome.Sent ? DiagLevel.Info : DiagLevel.Warn,
                result.Outcome == GenericCommandOutcome.Sent ? "Diag_MsgDfuSent" : "Diag_MsgDfuFailed",
                DateTimeOffset.Now);
        }
        finally
        {
            _dfuInProgress = false;
            RefreshSaveState();
        }
    }

    private bool ConfirmDfuWithDialog()
    {
        var dialog = new Views.ConfirmDialog(
            Loc["Dialog_Dfu_Title"],
            Loc["Page_Eng_DfuConfirmMessage"],
            Loc["Dialog_Dfu_Confirm"],
            Loc["Common_Cancel"]);
        if (Application.Current?.MainWindow is not null)
        {
            dialog.Owner = Application.Current.MainWindow;
        }

        return dialog.ShowDialog() == true;
    }

    // ---- E8.6 user writes (immediate fields + Light CalSpeed attempt) ----

    private void OnEditorPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_applyingSnapshot || IsEditorLocked || _session is null || _session.State != SessionConnectionState.Connected || e.PropertyName is null)
        {
            return;
        }

        // Deferred toggles (ForceEnabled / ResetCenterOnZ0) route through the
        // protected deferred path, never the immediate writer.
        if (sender is EngineeringViewModel && e.PropertyName == nameof(EngineeringViewModel.EnableForcesOn))
        {
            _ = RunDeferredToggleAsync(DeferredScenario.ForceEnabled, desiredOn: Engineering.EnableForcesOn);
            return;
        }
        if (sender is PeripheryViewModel && e.PropertyName == nameof(PeripheryViewModel.ResetCenterZ0On))
        {
            _ = RunDeferredToggleAsync(DeferredScenario.ResetCenterOnZ0, desiredOn: Periphery.ResetCenterZ0On);
            return;
        }

        // Immediate toggles ride the same debounced immediate pipeline.
        (FieldId ToggleField, long ToggleValue)? toggleEdit = (sender, e.PropertyName) switch
        {
            (EffectsViewModel, nameof(EffectsViewModel.InvertConstantOn)) => (FieldId.DirectXConstantDirection, Effects.InvertConstantOn ? 1L : -1L),
            (EngineeringViewModel, nameof(EngineeringViewModel.InvertJoystickOn)) => (FieldId.EncoderDirection, Engineering.InvertJoystickOn ? 1L : -1L),
            (EngineeringViewModel, nameof(EngineeringViewModel.InvertForceOn)) => (FieldId.ForceDirection, Engineering.InvertForceOn ? 1L : -1L),
            (EngineeringViewModel, nameof(EngineeringViewModel.DebugForcesOn)) => (FieldId.DebugTorque, Engineering.DebugForcesOn ? 1L : 0L),
            _ => null,
        };
        if (toggleEdit is { } te)
        {
            QueueImmediateEdit(te.ToggleField, 0, te.ToggleValue);
            return;
        }

        // Analog axes (per-axis indexed fields) and SPI editors ride the same pipeline.
        if (sender is AxisViewModel axis)
        {
            (FieldId? Field, long Value)? axisEdit = e.PropertyName switch
            {
                nameof(AxisViewModel.LowerDeadZone) => (FieldId.AdcMinDeadZone, (long)Math.Round(axis.LowerDeadZone)),
                nameof(AxisViewModel.UpperDeadZone) => (FieldId.AdcMaxDeadZone, (long)Math.Round(axis.UpperDeadZone)),
                nameof(AxisViewModel.Smoothing) => (FieldId.AdcSmoothing, (long)Math.Round(axis.Smoothing)),
                nameof(AxisViewModel.ButtonLow) => (FieldId.AdcToButtonLow, (long)Math.Round(axis.ButtonLow)),
                nameof(AxisViewModel.ButtonHigh) => (FieldId.AdcToButtonHigh, (long)Math.Round(axis.ButtonHigh)),
                nameof(AxisViewModel.InvertOn) => ((FieldId?)FieldId.AdcInvert, axis.InvertOn ? 1L : 0L),
                _ => null,
            };
            if (axisEdit is { } ae)
            {
                QueueImmediateEdit(ae.Field!.Value, axis.Index, ae.Value);
            }
            return;
        }
        if (sender is PeripheryViewModel)
        {
            (FieldId? Field, long Value)? spiEdit = e.PropertyName switch
            {
                nameof(PeripheryViewModel.ExtensionModeIndex) => ((FieldId?)FieldId.ExtensionMode, Periphery.ExtensionModeValueAt(Periphery.ExtensionModeIndex)),
                nameof(PeripheryViewModel.SpiModeIndex) => ((FieldId?)FieldId.SpiMode, Periphery.SpiModeValueAt(Periphery.SpiModeIndex)),
                nameof(PeripheryViewModel.SpiLatchModeIndex) => ((FieldId?)FieldId.SpiLatchMode, Periphery.SpiLatchModeValueAt(Periphery.SpiLatchModeIndex)),
                nameof(PeripheryViewModel.SpiLatchDelayInput) => SpiInputEdit(Periphery.SpiLatchDelayInput, FieldId.SpiLatchDelay),
                nameof(PeripheryViewModel.SpiClkPulseLengthInput) => SpiInputEdit(Periphery.SpiClkPulseLengthInput, FieldId.SpiClkPulseLength),
                _ => null,
            };
            if (spiEdit is { } se)
            {
                QueueImmediateEdit(se.Field!.Value, 0, se.Value);
            }
            return;
        }

        FieldId? field = (sender, e.PropertyName) switch
        {
            (EffectsViewModel, nameof(EffectsViewModel.MotionRange)) => FieldId.MotionRange,
            (EffectsViewModel, nameof(EffectsViewModel.TotalEffect)) => FieldId.TotalEffectStrength,
            (EffectsViewModel, nameof(EffectsViewModel.IntegratedSpring)) => FieldId.IntegratedSpringStrength,
            (EffectsViewModel, nameof(EffectsViewModel.StaticDampening)) => FieldId.StaticDampeningStrength,
            (EffectsViewModel, nameof(EffectsViewModel.DynamicDampening)) => FieldId.DynamicDampeningStrength,
            (EffectsViewModel, nameof(EffectsViewModel.SoftStopRange)) => FieldId.SoftStopRange,
            (EffectsViewModel, nameof(EffectsViewModel.SoftStopStrength)) => FieldId.SoftStopStrength,
            (EffectsViewModel, nameof(EffectsViewModel.SoftStopDampening)) => FieldId.SoftStopDampeningStrength,
            (EffectsViewModel, nameof(EffectsViewModel.DxSpring)) => FieldId.DirectXSpringStrength,
            (EffectsViewModel, nameof(EffectsViewModel.DxConstant)) => FieldId.DirectXConstantStrength,
            (EffectsViewModel, nameof(EffectsViewModel.DxPeriodic)) => FieldId.DirectXPeriodicStrength,
            (EngineeringViewModel, nameof(EngineeringViewModel.PowerLimit)) => FieldId.PowerLimit,
            (EngineeringViewModel, nameof(EngineeringViewModel.BrakingLimit)) => FieldId.BrakingLimit,
            (EngineeringViewModel, nameof(EngineeringViewModel.PGain)) => FieldId.PGain,
            (EngineeringViewModel, nameof(EngineeringViewModel.IGain)) => FieldId.IGain,
            (EngineeringViewModel, nameof(EngineeringViewModel.PositionSmoothing)) => FieldId.PositionSmoothing,
            (EngineeringViewModel, nameof(EngineeringViewModel.CalibrationMagnitude)) => FieldId.CalibrationMagnitude,
            (EngineeringViewModel, nameof(EngineeringViewModel.CalibrationSpeed)) => FieldId.CalibrationSpeed,
            (EngineeringViewModel, nameof(EngineeringViewModel.SpeedBufferSize)) => FieldId.SpeedBufferSize,
            (EngineeringViewModel, nameof(EngineeringViewModel.PolePairs)) => FieldId.PolePairs,
            (EngineeringViewModel, nameof(EngineeringViewModel.EncoderCpr)) => FieldId.EncoderCPR,
            _ => null,
        };
        if (field is not FieldId f)
        {
            return;
        }

        double value = sender switch
        {
            EffectsViewModel ev => f switch
            {
                FieldId.MotionRange => ev.MotionRange,
                FieldId.TotalEffectStrength => ev.TotalEffect,
                FieldId.IntegratedSpringStrength => ev.IntegratedSpring,
                FieldId.StaticDampeningStrength => ev.StaticDampening,
                FieldId.DynamicDampeningStrength => ev.DynamicDampening,
                FieldId.SoftStopRange => ev.SoftStopRange,
                FieldId.SoftStopStrength => ev.SoftStopStrength,
                FieldId.SoftStopDampeningStrength => ev.SoftStopDampening,
                FieldId.DirectXSpringStrength => ev.DxSpring,
                FieldId.DirectXConstantStrength => ev.DxConstant,
                _ => ev.DxPeriodic,
            },
            EngineeringViewModel gv => f switch
            {
                FieldId.PowerLimit => gv.PowerLimit,
                FieldId.BrakingLimit => gv.BrakingLimit,
                FieldId.PGain => gv.PGain,
                FieldId.IGain => gv.IGain,
                FieldId.PositionSmoothing => gv.PositionSmoothing,
                FieldId.CalibrationMagnitude => gv.CalibrationMagnitude,
                FieldId.SpeedBufferSize => gv.SpeedBufferSize,
                FieldId.PolePairs => gv.PolePairs ?? 0,
                FieldId.EncoderCPR => gv.EncoderCpr ?? 0,
                _ => gv.CalibrationSpeed,
            },
            _ => 0,
        };
        if (sender is EffectsViewModel)
        {
            Effects.RefreshTexts();
        }
        else if (sender is EngineeringViewModel)
        {
            Engineering.RefreshTexts();
        }
        QueueImmediateEdit(f, 0, (long)Math.Round(value));
    }

    // E9 U6: single journal-level mapping for write rejections. Only the
    // level is shared; which outcomes are journaled (and footer treatment)
    // stays per-caller exactly as before.
    private static DiagLevel WriteRejectionLevel(SettingsWriteOutcome outcome)
        => outcome is SettingsWriteOutcome.Denied
            or SettingsWriteOutcome.StaleSnapshot
            or SettingsWriteOutcome.ConfirmationDenied
            or SettingsWriteOutcome.Busy
            or SettingsWriteOutcome.IncompatibleSnapshot
            ? DiagLevel.Warn
            : DiagLevel.Error;

    private async void OnEditTimerTick(object? sender, EventArgs e)
    {
        _editTimer?.Stop();
        if (_session is null || _editInProgress || _pendingEdits.Count == 0)
        {
            return;
        }
        if (IsEditPipelineBlocked)
        {
            // E21.2-B v3 D-05: pause coalesced edits while any active operation
            // (including short hardware operations) is in flight; the operation
            // edge resumes the timer and the last value is preserved.
            return;
        }
        if (_session.State != SessionConnectionState.Connected)
        {
            ClearPendingEdits();
            RefreshSaveState();
            return;
        }

        // RC-D/D-18: the whole batch is bound to the generation at tick start;
        // stale queued edits from another generation are dropped, never sent.
        Guid generation = _session.CurrentGeneration;
        if (generation == Guid.Empty || _editQueueGeneration != generation)
        {
            ClearPendingEdits();
            RefreshSaveState();
            return;
        }

        var pending = new Dictionary<(FieldId Field, int Index), long>(_pendingEdits);
        _pendingEdits.Clear();
        _editQueueGeneration = Guid.Empty;
        _inFlightEdits.Clear();
        foreach (var kv in pending)
        {
            _inFlightEdits[kv.Key] = kv.Value;
        }
        _editInProgress = true;
        bool notApplied = false;
        bool failed = false;
        bool confirmationDenied = false;
        bool anyApplied = false;
        try
        {
            foreach (((FieldId field, int index), long target) in pending)
            {
                // E6: a latched lockout refuses every further field pre-send;
                // stop the batch instead of journaling one refusal per field.
                if (ProcessWriteLockout.IsLatched)
                {
                    failed = true;
                    break;
                }
                if (_session.CurrentGeneration != generation)
                {
                    failed = true;
                    break;
                }

                SettingsWriteResult result = await Task.Run(() => _session.TryWriteField(field, index, target, this, generation));
                if (result.Outcome == SettingsWriteOutcome.DeviceChanged)
                {
                    failed = true;
                    Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgWriteRejected", DateTimeOffset.Now,
                        result.Field.ToString(), result.ExpectedBefore?.ToString() ?? "—", result.TargetValue?.ToString() ?? "—",
                        $"{result.Outcome}: {result.Detail}");
                    break;
                }
                if (result.Outcome == SettingsWriteOutcome.NotAppliedByController)
                {
                    notApplied = true;
                    Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgWriteNotApplied", DateTimeOffset.Now,
                        result.Field.ToString(), result.ExpectedBefore?.ToString() ?? "—", result.TargetValue?.ToString() ?? "—");
                }
                else if (result.Outcome == SettingsWriteOutcome.AppliedVerified)
                {
                    anyApplied = true;
                    Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgWriteApplied", DateTimeOffset.Now,
                        result.Field.ToString(), result.ExpectedBefore?.ToString() ?? "—", result.TargetValue?.ToString() ?? "—");
                }
                else
                {
                    // Fix2: a cancelled confirmation is not an application
                    // error — journal stays WARN, footer status untouched.
                    if (result.Outcome == SettingsWriteOutcome.ConfirmationDenied)
                    {
                        confirmationDenied = true;
                    }
                    else
                    {
                        failed = true;
                    }

                    DiagLevel level = WriteRejectionLevel(result.Outcome);
                    Diagnostics.AddFormattedEntry(level, "Diag_MsgWriteRejected", DateTimeOffset.Now,
                        result.Field.ToString(), result.ExpectedBefore?.ToString() ?? "—", result.TargetValue?.ToString() ?? "—",
                        $"{result.Outcome}: {result.Detail}");
                }
            }
        }
        finally
        {
            _editInProgress = false;
            // In-flight targets are done: the ShowSnapshot below falls back to
            // the confirmed snapshot for failed fields (visible restore) unless
            // a newer pending edit for the same field arrived during the flight.
            _inFlightEdits.Clear();
        }

        // Re-apply actual device values (reverts rejected/not-applied edits visibly).
        ShowSnapshot(_session.Snapshot);
        if (_session.State != SessionConnectionState.Connected || _session.CurrentGeneration != generation)
        {
            // The connection/generation changed while the batch was in flight:
            // never present the stale batch result as a Save failure on the new UI.
            RefreshSaveState();
            return;
        }
        if (failed)
        {
            SetSaveStatus(Loc["Footer_SaveFailed"], "error");
        }
        else if (notApplied)
        {
            SetSaveStatus(Loc["Footer_CalSpeedNotApplied"], "error");
        }
        else if (anyApplied)
        {
            // A successful change clears any stale footer error (fix4 lifecycle);
            // RefreshSaveState re-derives the deferred warning if still staged.
            SetSaveStatus(string.Empty, "neutral");
            RefreshSaveState();
        }
        else if (confirmationDenied)
        {
            // Owner-cancelled confirmation: keep whatever status was there
            // (existing error/deferred/saved derivations stay intact).
            RefreshSaveState();
        }
        if (!_writeLockoutLatched && !IsEditPipelineBlocked && _pendingEdits.Count > 0
            && _editQueueGeneration == _session.CurrentGeneration)
        {
            _editTimer?.Start();
        }
    }

    /// <summary>SPI numeric inputs arrive as validated numbers from the shared
    /// NumericValueBox (range gate + silent rollback live there); a null input
    /// (no device value) queues nothing.</summary>
    private (FieldId? Field, long Value)? SpiInputEdit(double? input, FieldId field)
        => input is { } v ? ((FieldId?)field, (long)Math.Round(v)) : null;

    private void QueueImmediateEdit(FieldId field, int index, long value)
    {
        // E6/E21.2-B: never queue a packet for the recovery window or while a
        // conflicting hardware/preset operation holds the editors.
        if (_writeLockoutLatched || IsEditorLocked)
        {
            return;
        }

        Guid currentGeneration = _session?.CurrentGeneration ?? Guid.Empty;
        if (_pendingEdits.Count > 0 && _editQueueGeneration != currentGeneration)
        {
            // Stale edits from a previous connection must never be sent into
            // the new generation (D-18).
            ClearPendingEdits();
        }
        if (_pendingEdits.Count == 0)
        {
            _editQueueGeneration = currentGeneration;
        }

        // Cross-page mirrors: main-page sliders/texts follow edits made anywhere.
        switch (field)
        {
            case FieldId.TotalEffectStrength:
                TotalEffectValue = value;
                break;
            case FieldId.PowerLimit:
                PowerLimitValue = value;
                break;
            case FieldId.MotionRange:
                MotionRangeValue = value;
                break;
        }
        RefreshValueTexts();

        // Returning a field to its device value cancels the queued edit instead
        // of sending a redundant packet (also absorbs binding re-triggers).
        if (_session?.Snapshot?.GetValue(field, index) is long deviceValue && deviceValue == value)
        {
            _pendingEdits.Remove((field, index));
            if (_pendingEdits.Count == 0)
            {
                _editQueueGeneration = Guid.Empty;
            }
            ObserveWriteLockout();
            RefreshFooterStatus();
            return;
        }
        _pendingEdits[(field, index)] = value;
        _editTimer?.Stop();
        _editTimer?.Start();
        ObserveWriteLockout();
        RefreshFooterStatus();
    }

    private void ClearPendingEdits()
    {
        _pendingEdits.Clear();
        _inFlightEdits.Clear();
        _editQueueGeneration = Guid.Empty;
        _editTimer?.Stop();
    }

    private void OnPeripheryRowEdit(FieldId field, int index, long value)
    {
        if (_applyingSnapshot || IsEditorLocked || _session is null || _session.State != SessionConnectionState.Connected)
        {
            return;
        }
        if (field == FieldId.PinMode)
        {
            if (HasNonEditActiveOperation || _session.CurrentGeneration == Guid.Empty)
            {
                if (HasNonEditActiveOperation)
                {
                    if (!IsEditorLocked)
                    {
                        ShowConflictWaitNotification();
                    }
                }
                ShowSnapshot(_session.Snapshot);
                return;
            }
            Guid generation = _session.CurrentGeneration;
            // E2 follow-up (owner decision): every transition INTO Braking PWM
            // on Pin 8 shows its own modal warning — never latched per session
            // like the engineering confirmation. Already-installed 8 (actual
            // value) reading/reselection does not warn. Cancel keeps the
            // previous mode and sends nothing; confirm uses the standard
            // deferred path below. Direct mode-to-mode switching at Pin 8
            // stays allowed (any allowed from-value), consistent with the
            // general PinMode admission policy — the warning is presentation
            // protection, not a Core gate change.
            if (index == 7 && value == 8
                && _session.Snapshot?.GetValue(FieldId.PinMode, 7) is { } actualMode && actualMode != 8)
            {
                if (!ShowBrakingPwmWarning())
                {
                    ShowSnapshot(_session.Snapshot); // restore previous mode display; nothing staged/sent
                    return;
                }
                // Recheck after the modal warning (D-18/D-05): disconnect,
                // reconnect, lockout or another operation during the dialog
                // must neither apply the old confirmation to a new generation
                // nor stage while the editors are locked.
                if (!IsSameConnectedGeneration(generation) || IsEditorLocked || HasNonEditActiveOperation)
                {
                    if (!IsEditorLocked && HasNonEditActiveOperation)
                    {
                        ShowConflictWaitNotification();
                    }
                    ShowSnapshot(_session?.Snapshot);
                    return;
                }
            }

            _ = RunDeferredPinModeAsync(index, value, generation);
        }
        else
        {
            QueueImmediateEdit(field, index, value);
        }
    }

    private async Task RunDeferredPinModeAsync(int index, long value, Guid generation)
    {
        if (_session is null)
        {
            return;
        }
        if (IsEditorLocked || !IsSameConnectedGeneration(generation))
        {
            ShowSnapshot(_session.Snapshot);
            return;
        }
        if (HasNonEditActiveOperation)
        {
            ShowConflictWaitNotification();
            ShowSnapshot(_session.Snapshot);
            return;
        }
        long? fromBefore = _session.Snapshot?.GetValue(FieldId.PinMode, index);
        _deferredInProgress = true;
        FFBeast.Core.Session.FFBeastSession.DeferredUiResult result;
        try
        {
            result = await Task.Run(() => _session.TryBeginDeferredPinMode(index, value, generation));
        }
        finally
        {
            // E9 D2: guaranteed reset even if staging faults.
            _deferredInProgress = false;
        }

        if (IsResultFromReplacedGeneration(generation))
        {
            ShowSnapshot(_session?.Snapshot);
            RefreshSaveState();
            return;
        }
        ShowDeferredResult(result, $"PinMode[{index}]", fromBefore?.ToString() ?? "—", value.ToString());
    }

    /// <summary>Deferred toggle routing (fix4): every toggle stages the desired
    /// value through the session's multi-target deferred state — including
    /// toggling back before Save (cancel) and toggling after a committed Save
    /// (fresh opposite-direction staging). Other editors stay available and
    /// ride the same combined Save.</summary>
    private async Task RunDeferredToggleAsync(DeferredScenario scenario, bool desiredOn)
    {
        if (_session is null)
        {
            return;
        }
        if (IsEditorLocked
            || _session.State != SessionConnectionState.Connected
            || _session.CurrentGeneration == Guid.Empty)
        {
            ShowSnapshot(_session.Snapshot);
            return;
        }
        if (HasNonEditActiveOperation)
        {
            ShowConflictWaitNotification();
            ShowSnapshot(_session.Snapshot);
            return;
        }
        Guid generation = _session.CurrentGeneration;
        long fromBefore = scenario == DeferredScenario.ForceEnabled
            ? _session.Snapshot?.GetValue(FieldId.ForceEnabled) ?? 1
            : (_session.Snapshot?.GetValue(FieldId.PinMode, 8) == 7 ? 1L : 0L);
        long toValue = desiredOn ? 1 : 0;
        _deferredInProgress = true;
        FFBeast.Core.Session.FFBeastSession.DeferredUiResult result;
        try
        {
            result = await Task.Run(() => _session.TryBeginDeferred(scenario, toValue, generation));
        }
        finally
        {
            // E9 D2: guaranteed reset even if staging faults.
            _deferredInProgress = false;
        }

        if (IsResultFromReplacedGeneration(generation))
        {
            ShowSnapshot(_session?.Snapshot);
            RefreshSaveState();
            return;
        }
        ShowDeferredResult(result, scenario.ToString(), fromBefore.ToString(), toValue.ToString());
    }

    // E9 U8: shared deferred-result presentation for the PinMode and toggle
    // runners. A cancel back to the actual value is journaled as cancelled
    // (never as pending) and the footer reflects whatever deferred intent
    // actually remains; a noop (already at the requested value, nothing
    // staged) writes no pending journal entry for either runner;
    // RefreshSaveState re-derives the footer for neutral/warn kinds
    // (error/ok transients intentionally persist, per footer priority).
    // Per-runner differences stay at the call sites: the journal label and
    // the from/to text derivation.
    private void ShowDeferredResult(
        FFBeast.Core.Session.FFBeastSession.DeferredUiResult result, string label, string fromText, string toText)
    {
        ShowSnapshot(_session?.Snapshot);
        if (result.Ok && result.Stage == "deferred-cancelled")
        {
            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgDeferredCancelled", DateTimeOffset.Now, label, fromText, toText);
            SetSaveStatus(
                _session is not null && _session.HasPendingDeferred ? Loc["Footer_DeferredPending"] : string.Empty,
                "neutral");
        }
        else if (result.Ok && result.Stage == "noop")
        {
            // Nothing staged and nothing pending to announce.
        }
        else if (result.Ok)
        {
            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgDeferredPending", DateTimeOffset.Now, label, fromText, toText);
            SetSaveStatus(Loc["Footer_DeferredPending"], "neutral");
        }
        else
        {
            DiagLevel level = result.Stage is "write" or "marker" or "disconnected" or "failed" ? DiagLevel.Error : DiagLevel.Warn;
            Diagnostics.AddFormattedEntry(level, "Diag_MsgWriteRejected", DateTimeOffset.Now, label, fromText, toText, $"{result.Stage}: {result.Detail}");
            SetSaveStatus(Loc["Footer_SaveFailed"], "error");
        }
        RefreshSaveState();
    }

    /// <summary>E21.2-B v3 D-05 visual lock: only durable/unavailable states
    /// (Save + post-Save verification, E6 write lockout; disconnect is
    /// represented by the null snapshot/editors Apply). Short operations (edit
    /// write, deferred staging, Center, Reboot, DFU) and preset application
    /// (capture/flush/dialogs/TryApplyPreset) never toggle visual IsEnabled;
    /// their conflicts are enforced by the safety guards.</summary>
    private bool IsEditorLocked =>
        _saveInProgress || _pendingSaveVerification is not null || _writeLockoutLatched
        || _backupOperationInProgress;

    /// <summary>E21.2-B v3 D-05 safety predicate: all conflicting operations,
    /// including short ones. Deliberately excludes `_editInProgress` (exact v2
    /// semantics: coalesced field edits are flushed/waited via
    /// WaitForInFlightEditAsync and do not conflict with durable operations).</summary>
    private bool HasConflictingOperation =>
        _saveInProgress || _pendingSaveVerification is not null || _presetOperationInProgress
        || _backupOperationInProgress
        || _deferredInProgress || _centerInProgress || _rebootInProgress || _dfuInProgress;

    /// <summary>E21.2-B fix: conflict check excluding the caller's own operation
    /// flag, so a command that has already claimed its slot does not self-block
    /// on the post-wait recheck. All other conflicting operations still count.</summary>
    private bool HasOtherConflictingOperation(
        bool ignoreCenter = false, bool ignoreReboot = false, bool ignoreDfu = false) =>
        _saveInProgress || _pendingSaveVerification is not null || _presetOperationInProgress
        || _backupOperationInProgress
        || _deferredInProgress
        || (_centerInProgress && !ignoreCenter)
        || (_rebootInProgress && !ignoreReboot)
        || (_dfuInProgress && !ignoreDfu);

    /// <summary>Any active operation including an in-flight edit batch; used for
    /// commands that must not run while a field write is in progress.</summary>
    private bool HasNonEditActiveOperation => _editInProgress || HasConflictingOperation;

    /// <summary>Internal coalesced-edit pipeline gate: pause the timer while any
    /// active operation (including short hardware operations) is in flight.</summary>
    private bool IsEditPipelineBlocked => _editInProgress || IsEditorLocked || HasConflictingOperation;

    /// <summary>True only when the session is connected to the exact captured
    /// generation (admission/recheck for a still-executable operation).</summary>
    private bool IsSameConnectedGeneration(Guid generation)
        => _session is not null
            && _session.State == SessionConnectionState.Connected
            && generation != Guid.Empty
            && _session.CurrentGeneration == generation;

    /// <summary>True when an operation bound to <paramref name="generation"/>
    /// completed after the session already moved to a different non-empty
    /// generation (coalesced reconnect); stale UI status must not be published
    /// over the new connection. A plain disconnect (empty generation) keeps the
    /// existing honest partial/failure reporting.</summary>
    private bool IsResultFromReplacedGeneration(Guid generation)
        => _session is not null
            && _session.CurrentGeneration != Guid.Empty
            && _session.CurrentGeneration != generation;

    private bool _lastVisualEditorLocked;

    private void ApplyEditorLock()
    {
        bool locked = IsEditorLocked;
        _lastVisualEditorLocked = locked;
        bool previousApplying = _applyingSnapshot;
        _applyingSnapshot = true;
        try
        {
            Effects.SetEditorsLocked(locked);
            Engineering.SetEditorsLocked(locked);
            Periphery.SetEditorsLocked(locked);
        }
        finally
        {
            _applyingSnapshot = previousApplying;
        }
    }

    /// <summary>Entry guard for commands that are visually available during a
    /// short operation but still must not run concurrently with it. Returns
    /// true and shows the existing localized wait notification (never silent)
    /// when a conflict exists and the durable visual lock is not already
    /// presenting the unavailability.</summary>
    private string? _conflictWaitNotificationText;

    private void ShowConflictWaitNotification()
    {
        ShowFooterNotification("Footer_WaitOperation");
        _conflictWaitNotificationText = NotificationText;
    }

    private bool RejectConflictingOperation()
    {
        if (!HasConflictingOperation && !_writeLockoutLatched)
        {
            return false;
        }
        if (!IsEditorLocked)
        {
            ShowConflictWaitNotification();
        }
        return true;
    }

    /// <summary>
    /// E6 (UI thread only): mirrors a latched process write lockout — drops
    /// queued edits, locks editors, shows the lockout footer and journal-entry
    /// once — then starts the single reconnect cycle through the session's
    /// existing auto-reconnect mechanism. Deferred while a Save verification
    /// or another operation is still in flight (re-observed on the next
    /// refresh). The failed command is never repeated by anything here.
    /// </summary>
    private void ObserveWriteLockout()
    {
        if (_session is null || !ProcessWriteLockout.IsLatched)
        {
            return;
        }

        if (!_writeLockoutLatched)
        {
            _writeLockoutLatched = true;
            _lockoutTerminal = false;
            _lockoutCycleStarted = false;
            _lockoutBeginCompleted = false;
            _lockoutClearStarted = false;
            ClearPendingEdits();
            Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgWriteLockout",
                DateTimeOffset.Now, ProcessWriteLockout.Reason?.ToString() ?? "Unknown");
            ApplyEditorLock();
            NotifyManualCommands();
            RefreshCommandAvailability();
            Games.NotifyHostOperationStateChanged();
        }

        SetSaveStatus(
            _lockoutTerminal ? Loc["Footer_WriteLockoutLocked"] : Loc["Footer_WriteLockout"],
            "error");

        if (_pendingSaveVerification is not null || _saveInProgress || _editInProgress
            || _presetOperationInProgress || _backupOperationInProgress || _centerInProgress || _rebootInProgress || _dfuInProgress
            || _deferredInProgress)
        {
            return;
        }

        if (!_lockoutCycleStarted)
        {
            _lockoutCycleStarted = true;
            _lockoutCycleGeneration = _session.CurrentGeneration;
            FFBeastSession session = _session;
            _ = Task.Run(() =>
            {
                session.BeginLockoutReconnect();
                // E6/M1: the clear may only run once Begin actually executed,
                // never on a reconnect snapshot applied ahead of it.
                RunOnUiThread(() =>
                {
                    _lockoutBeginCompleted = true;
                    TryKickLockoutClear();
                });
            });
        }
    }

    /// <summary>
    /// E6 (UI thread): after a reconnect snapshot was applied, kicks the
    /// one-time verified clear when the generation differs from the cycle
    /// start. Retryable session tokens (device flapped again mid-check) do
    /// not consume the attempt; terminal tokens keep the lock until restart.
    /// </summary>
    private void TryKickLockoutClear()
    {
        if (_session is null || !_writeLockoutLatched || !_lockoutCycleStarted || !_lockoutBeginCompleted || _lockoutClearStarted)
        {
            return;
        }

        if (_pendingSaveVerification is not null || _saveInProgress)
        {
            return;
        }

        if (_session.State != SessionConnectionState.Connected || _session.Snapshot is null)
        {
            return;
        }

        Guid generation = _session.CurrentGeneration;
        if (generation == Guid.Empty || generation == _lockoutCycleGeneration)
        {
            return;
        }

        _lockoutClearStarted = true;
        _ = Task.Run(() =>
        {
            bool ok = _session.TryClearLockoutAfterReconnect(out string token);
            RunOnUiThread(() =>
            {
                if (ok)
                {
                    _writeLockoutLatched = false;
                    _lockoutTerminal = false;
                    _lockoutCycleStarted = false;
                    _lockoutBeginCompleted = false;
                    _lockoutClearStarted = false;
                    Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgRecoverySucceeded", DateTimeOffset.Now);
                    ShowSnapshot(_session.Snapshot);
                    NotifyManualCommands();
                    Games.NotifyHostOperationStateChanged();
                    if (_session.State == SessionConnectionState.Connected)
                    {
                        string text = Loc["Footer_WriteLockoutRecovered"];
                        SetSaveStatus(text, "error");
                        ScheduleLockoutRecoveredClear(text);
                    }
                    else
                    {
                        // Device dropped again after the clear: no recovered
                        // claim while disconnected; normal status derivation.
                        SetSaveStatus(string.Empty, "neutral");
                        RefreshSaveState();
                    }
                }
                else
                {
                    bool retryable = token is "NotConnected" or "GenerationChanged";
                    _lockoutTerminal = !retryable;
                    if (retryable)
                    {
                        _lockoutClearStarted = false;
                    }

                    Diagnostics.AddFormattedEntry(
                        retryable ? DiagLevel.Warn : DiagLevel.Error,
                        "Diag_MsgRecoveryFailed", DateTimeOffset.Now, token);
                    SetSaveStatus(
                        retryable ? Loc["Footer_WriteLockout"] : Loc["Footer_WriteLockoutLocked"],
                        "error");
                    ApplyEditorLock();
                    RefreshSaveState();

                    // E6/M2: a retryable token (device flapped mid-check)
                    // re-kicks immediately when still connected; otherwise
                    // the next reconnect rising edge kicks it.
                    if (retryable)
                    {
                        TryKickLockoutClear();
                    }
                }
            });
        });
    }

    /// <summary>E6: temporary recovered-status footer clears after ~5s, but
    /// only if it is still the current status (never overwrites newer ones).</summary>
    private void ScheduleLockoutRecoveredClear(string text)
    {
        _savedClearTimer?.Stop();
        _lockoutClearText = text;
        _lockoutClearTimer ??= CreateLockoutClearTimer();
        _lockoutClearTimer.Stop();
        _lockoutClearTimer.Start();
    }

    private DispatcherTimer CreateLockoutClearTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (SaveStatusKind == "error" && SaveStatusText == _lockoutClearText)
            {
                SetSaveStatus(string.Empty, "neutral");
                RefreshSaveState();
            }
        };
        return timer;
    }

    private void ClearEngineeringConfirmation()
    {
        lock (_engineeringConfirmationGate)
        {
            _engineeringConfirmedGeneration = Guid.Empty;
        }
    }

    private bool IsEngineeringConfirmedFor(Guid generation)
    {
        lock (_engineeringConfirmationGate)
        {
            return generation != Guid.Empty && _engineeringConfirmedGeneration == generation;
        }
    }

    /// <summary>Confirmations on the UI thread; cancellation returns the
    /// previous value via the writer (nothing is sent). BrakingLimit,
    /// PolePairs, EncoderCPR, PGain and IGain share one warning per
    /// connection generation (E5/D-09): after the first grant all five edit
    /// freely until disconnect; the grant is bound to message.Generation and
    /// re-validated after the modal dialog (a reconnect during the dialog can
    /// never leak consent into the new connection). Any other field reaching
    /// this hook fails closed without a dialog (the writer only calls Confirm
    /// for SettingsConfirmationFields, so this is defense in depth). Enter
    /// defaults to Cancel, like the Braking PWM warning.</summary>
    public ConfirmationDecision Confirm(ConfirmationRequest request)
    {
        // E9 U1: single source of truth for the consent field set (Core).
        if (!SettingsConfirmationFields.Requires(request.Field))
        {
            return ConfirmationDecision.Denied;
        }

        if (request.Generation == Guid.Empty || _session is null
            || _session.State != SessionConnectionState.Connected
            || _session.CurrentGeneration != request.Generation)
        {
            return ConfirmationDecision.Denied;
        }

        if (IsEngineeringConfirmedFor(request.Generation))
        {
            return ConfirmationDecision.Granted;
        }

        bool granted = ShowConfirmDialog(
            Loc["Confirm_EngTitle"],
            Loc["Confirm_EngMessage"] + "\n\n" + Loc["Confirm_EngMessage2"],
            Loc["Common_Continue"], Loc["Common_Cancel"], showWarningIcon: true, cancelIsDefault: true);
        if (!granted)
        {
            return ConfirmationDecision.Denied;
        }

        // Re-validate after the modal dialog: reconnect/device change during
        // the dialog must not latch consent or grant the old request.
        if (request.Generation == Guid.Empty || _session is null
            || _session.State != SessionConnectionState.Connected
            || _session.CurrentGeneration != request.Generation)
        {
            return ConfirmationDecision.Denied;
        }

        lock (_engineeringConfirmationGate)
        {
            if (_session is null || _session.State != SessionConnectionState.Connected
                || _session.CurrentGeneration != request.Generation)
            {
                return ConfirmationDecision.Denied;
            }
            _engineeringConfirmedGeneration = request.Generation;
        }
        return ConfirmationDecision.Granted;
    }

    /// <summary>E2 follow-up: the Braking PWM entry warning (owner-approved
    /// text/UX: Cancel is the default button, Esc/close = cancel). Shown on
    /// every transition into mode 8 at Pin 8 — deliberately not latched.</summary>
    private bool ShowBrakingPwmWarning()
    {
        if (BrakingPwmWarningOverride is { } warningOverride)
        {
            return warningOverride();
        }

        bool granted = false;
        var app = Application.Current;
        if (app is not null)
        {
            app.Dispatcher.Invoke(() =>
            {
                var dialog = new Views.ConfirmDialog(
                    Loc["BrakingPwmWarningTitle"], Loc["BrakingPwmWarningMessage"],
                    Loc["Common_Continue"], Loc["Common_Cancel"],
                    showWarningIcon: true, danger: false, compact: false, cancelIsDefault: true);
                if (app.MainWindow is not null)
                {
                    dialog.Owner = app.MainWindow;
                }

                granted = dialog.ShowDialog() == true;
            });
        }

        return granted;
    }

    /// <summary>E4: the Power Limit choice for one preset application. The
    /// user confirms the preset's final value (include) or keeps the current
    /// device value (exclude) — never the transition magnitude. Esc/close
    /// cancels the whole application. Asked on every application whose
    /// PowerLimit differs; never latched for the session.</summary>
    private Views.PresetPowerLimitChoice ShowPresetPowerLimitDialog(long currentPowerLimit, long presetPowerLimit)
    {
        if (PresetPowerLimitDialogOverride is { } dialogOverride)
        {
            return dialogOverride(currentPowerLimit, presetPowerLimit);
        }

        Views.PresetPowerLimitChoice choice = Views.PresetPowerLimitChoice.Cancel;
        var app = Application.Current;
        if (app is not null)
        {
            app.Dispatcher.Invoke(() =>
            {
                string message = string.Format(CultureInfo.InvariantCulture, Loc["Dialog_PresetPowerLimit_Question"])
                    + "\n" + string.Format(CultureInfo.InvariantCulture, Loc["Dialog_PresetPowerLimit_Current"], currentPowerLimit)
                    + "\n" + string.Format(CultureInfo.InvariantCulture, Loc["Dialog_PresetPowerLimit_Preset"], presetPowerLimit);
                var dialog = new Views.PowerLimitChoiceDialog(
                    Loc["Dialog_PresetPowerLimit_Title"], message,
                    Loc["Dialog_PresetPowerLimit_KeepCurrent"],
                    Loc["Dialog_PresetPowerLimit_Change"]);
                if (app.MainWindow is not null)
                {
                    dialog.Owner = app.MainWindow;
                }

                choice = dialog.ShowDialog() == true ? dialog.Choice : Views.PresetPowerLimitChoice.Cancel;
            });
        }

        return choice;
    }

    /// <summary>E4: obtains the Power Limit decision for one Write decision.
    /// Returns false when the user cancelled (Esc/close) — the whole preset
    /// application must stop without any write. "Keep current" is journaled
    /// as information, never as an error, and excludes PowerLimit from the
    /// application by construction in Core.</summary>
    private bool ResolvePowerLimitDecision(PresetFieldDecision decision, out bool includePowerLimit)
    {
        includePowerLimit = true;
        Views.PresetPowerLimitChoice choice = ShowPresetPowerLimitDialog(
            decision.CurrentValue!.Value, decision.EffectiveTarget!.Value);
        if (choice == Views.PresetPowerLimitChoice.Cancel)
        {
            return false;
        }

        if (choice == Views.PresetPowerLimitChoice.KeepCurrent)
        {
            includePowerLimit = false;
            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetPowerLimitKept",
                DateTimeOffset.Now, decision.CurrentValue.Value);
        }

        return true;
    }

    private bool ShowConfirmDialog(string title, string message, string applyText, string cancelText, bool showWarningIcon = false, bool danger = false, bool compact = false, bool cancelIsDefault = false)
    {
        if (ConfirmationDialogOverride is { } dialogOverride)
        {
            return dialogOverride(title, message, applyText, cancelText);
        }

        bool granted = false;
        var app = Application.Current;
        if (app is not null)
        {
            app.Dispatcher.Invoke(() =>
            {
                var dialog = new Views.ConfirmDialog(title, message, applyText, cancelText, showWarningIcon, danger, compact, cancelIsDefault);
                if (app.MainWindow is not null)
                {
                    dialog.Owner = app.MainWindow;
                }
                granted = dialog.ShowDialog() == true;
            });
        }
        return granted;
    }

    public bool CanSavePending => !_saveInProgress && SaveEnabled;

    [RelayCommand(CanExecute = nameof(CanSavePending))]
    private async Task SavePendingAsync()
    {
        if (_session is null || _saveInProgress)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }
        Guid capturedGeneration = _session.CurrentGeneration;
        bool connectedAtStart = _session.State == SessionConnectionState.Connected
            && capturedGeneration != Guid.Empty;

        _saveInProgress = true;
        _saveInFlightDisconnectSeen = false;
        _saveInFlightTimedOut = false;
        SavePendingCommand.NotifyCanExecuteChanged();
        SetSaveStatus(Loc["Footer_Saving"], "neutral");

        try
        {
            // RC-E: queued (not yet debounced) edits are flushed to the device
            // BEFORE the Save, so the save reboot/disconnect can never silently
            // drop them. The flush is bound to the generation captured before
            // setting the operation flag; a failed flush or a generation change
            // aborts the Save visibly instead of sending a partial/stale Save.
            if (connectedAtStart && !await FlushPendingEditsAsync(capturedGeneration))
            {
                bool replaced = IsResultFromReplacedGeneration(capturedGeneration);
                _saveInProgress = false;
                if (!replaced)
                {
                    SetSaveStatus(Loc["Footer_SaveFailed"], "error");
                }
                SavePendingCommand.NotifyCanExecuteChanged();
                RefreshSaveState();
                return;
            }
            if (connectedAtStart && !IsSameConnectedGeneration(capturedGeneration))
            {
                _saveInProgress = false;
                SavePendingCommand.NotifyCanExecuteChanged();
                RefreshSaveState();
                return;
            }

            Guid generation = capturedGeneration;
            PendingSaveVerification? verification = CaptureSaveVerification(generation);
            if (verification is null)
            {
                // E1: without a captured expected set a confirmation could never
                // resolve — fail closed before anything is sent (same terminal
                // shape as the flush-failure abort above).
                bool replaced = IsResultFromReplacedGeneration(capturedGeneration);
                _saveInProgress = false;
                if (!replaced)
                {
                    SetSaveStatus(Loc["Footer_SaveFailed"], "error");
                }
                Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgSaveFailed", DateTimeOffset.Now, "Unconfirmed", "no snapshot for save verification");
                SavePendingCommand.NotifyCanExecuteChanged();
                RefreshSaveState();
                return;
            }

            SaveResult result = await Task.Run(() => _session.TrySavePending(generation));
            if (result.Outcome == SaveOutcome.SaveSent)
            {
                // The reboot disconnect (or the return timeout) can beat this
                // assignment: both are consumed during the send, before the
                // pending verification exists. The in-flight latches remember
                // them; a timeout that already fired terminates the operation
                // right here instead of resurrecting a watch-less pending.
                if (_saveInFlightTimedOut)
                {
                    bool replaced = IsResultFromReplacedGeneration(generation);
                    _saveInFlightTimedOut = false;
                    _saveInFlightDisconnectSeen = false;
                    _saveInProgress = false;
                    if (!replaced)
                    {
                        SetSaveStatus(Loc["Footer_SaveFailed"], "error");
                    }
                    SavePendingCommand.NotifyCanExecuteChanged();
                    RefreshSaveState();
                }
                else
                {
                    verification.ExpectedDisconnectSeen = _saveInFlightDisconnectSeen
                        || _expectedDisconnectKind == ExpectedRestartKind.Save;
                    _saveInFlightDisconnectSeen = false;
                    _pendingSaveVerification = verification;
                    Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgSaveSent", DateTimeOffset.Now);
                    // E21.2-B D-18: the reconnect snapshot may already have been
                    // applied while TrySavePending was in flight; resolve the
                    // pending verification against the current generation now
                    // instead of leaving "Saving..." stuck until another snapshot.
                    if (_session.CurrentGeneration != generation
                        && TryResolvePendingSaveVerification(_session.Snapshot))
                    {
                        RefreshSaveState();
                    }
                }
            }
            else
            {
                bool replaced = IsResultFromReplacedGeneration(generation);
                _pendingSaveVerification = null;
                _saveInFlightDisconnectSeen = false;
                _saveInFlightTimedOut = false;
                _saveInProgress = false;
                if (!replaced)
                {
                    SetSaveStatus(Loc["Footer_SaveFailed"], "error");
                }
                DiagLevel saveLevel = result.Outcome is SaveOutcome.Denied or SaveOutcome.Busy ? DiagLevel.Warn : DiagLevel.Error;
                Diagnostics.AddFormattedEntry(saveLevel, "Diag_MsgSaveFailed", DateTimeOffset.Now, result.Outcome.ToString(), result.Detail);
                SavePendingCommand.NotifyCanExecuteChanged();
                RefreshSaveState();
            }
        }
        catch (Exception ex)
        {
            // D-05: any unexpected exception during flush/send must never leave
            // _saveInProgress latched forever and block all editors/commands.
            bool replaced = IsResultFromReplacedGeneration(capturedGeneration);
            _pendingSaveVerification = null;
            _saveInFlightDisconnectSeen = false;
            _saveInFlightTimedOut = false;
            _saveInProgress = false;
            if (!replaced)
            {
                SetSaveStatus(Loc["Footer_SaveFailed"], "error");
            }
            Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgSaveFailed", DateTimeOffset.Now, "Unconfirmed", ex.GetType().Name);
            SavePendingCommand.NotifyCanExecuteChanged();
            RefreshSaveState();
        }
    }

    /// <summary>Expected persisted set for post-Save verification, scoped to the
    /// parameters the user changed in THIS connection: baseline→snapshot diff
    /// (immediate edits), deferred desired values, and attempt fields (device
    /// value at save time). Changes to any other parameter after the reboot —
    /// e.g. the firmware applying a deferred value staged by an earlier
    /// session — are NOT save failures; the UI simply shows the actuals.</summary>
    private PendingSaveVerification? CaptureSaveVerification(Guid generation)
    {
        SettingsSnapshot? snap = _session?.Snapshot;
        SettingsSnapshot? baseline = _session?.BaselineSnapshot;
        if (snap is null || baseline is null || _session is null
            || generation == Guid.Empty
            || _session.State != SessionConnectionState.Connected
            || _session.CurrentGeneration != generation)
        {
            return null;
        }

        var expected = new Dictionary<(FieldId, int), long?>();
        foreach (SettingsDiffEntry entry in SettingsDiffer.Diff(baseline, snap))
        {
            expected[(entry.Field, entry.Index)] = entry.TargetValue;
        }
        foreach (var kv in _session.GetDeferredDesiredValues())
        {
            expected[kv.Key] = kv.Value;
        }
        foreach (var kv in _session.GetPendingAttemptValues())
        {
            expected[kv.Key] = snap.GetValue(kv.Key.Field, kv.Key.Index);
        }

        // E1: a clean Save (no session changes) must not confirm vacuously —
        // mirror the Core send-side expected set (full baseline, non-null
        // values) so a foreign post-reboot change still fails confirmation.
        if (expected.Count == 0)
        {
            foreach (SettingsSnapshotValue value in baseline.Values)
            {
                if (value.Value is { } actual)
                {
                    expected[(value.Field, value.Index)] = actual;
                }
            }
        }

        return new PendingSaveVerification
        {
            Expected = expected,
            SerialFingerprint = snap.DeviceSerialFingerprint,
            DeviceFingerprint = snap.DeviceIdFingerprint,
            CompatibilityId = snap.CompatibilityId,
            Generation = generation,
        };
    }

    private static readonly TimeSpan DefaultEditFlushWaitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Test-only override for the internal bounded flush wait.
    /// Production leaves it null (5 s). Never a user setting.</summary>
    internal TimeSpan? EditFlushWaitTimeoutOverride { get; set; }

    /// <summary>E21.2-B fix: bounded wait for an already in-flight field write
    /// batch, bound to the generation captured at operation start. Shared by
    /// Save/Apply flushing and the manual Center/Reboot/DFU commands; does NOT
    /// start or flush queued debounce edits. Returns false on timeout, disconnect
    /// or generation change (never sends anything).</summary>
    private async Task<bool> WaitForInFlightEditAsync(Guid expectedGeneration, string? timeoutJournalLabel)
    {
        if (_session is null)
        {
            return false;
        }

        TimeSpan waitTimeout = EditFlushWaitTimeoutOverride ?? DefaultEditFlushWaitTimeout;
        long deadline = Environment.TickCount64 + (long)waitTimeout.TotalMilliseconds;
        while (_editInProgress)
        {
            if (!IsSameConnectedGeneration(expectedGeneration))
            {
                ClearPendingEdits();
                return false;
            }
            if (Environment.TickCount64 >= deadline)
            {
                if (timeoutJournalLabel is not null)
                {
                    Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgWriteRejected", DateTimeOffset.Now,
                        timeoutJournalLabel, "—", "—", "in-flight edit wait timeout");
                }
                return false;
            }
            await Task.Delay(25).ConfigureAwait(true);
        }
        if (!IsSameConnectedGeneration(expectedGeneration))
        {
            ClearPendingEdits();
            return false;
        }
        return true;
    }

    /// <summary>Drains queued immediate edits to the device (same protected path as
    /// the debounced tick), bound to the generation captured at operation start.
    /// Returns false when any write was rejected, the in-flight batch did not
    /// finish within the bounded wait, or the connection changed mid-flush;
    /// callers must then not Save/Apply on a different generation. Edits queued
    /// during the flush are drained in a following pass.</summary>
    private async Task<bool> FlushPendingEditsAsync(Guid expectedGeneration)
    {
        if (_session is null)
        {
            return false;
        }
        if (!await WaitForInFlightEditAsync(expectedGeneration, "Flush"))
        {
            return false;
        }

        bool allOk = true;
        while (_pendingEdits.Count > 0)
        {
            _editTimer?.Stop();
            Guid generation = expectedGeneration;
            if (!IsSameConnectedGeneration(generation) || _editQueueGeneration != generation)
            {
                ClearPendingEdits();
                allOk = false;
                break;
            }
            _editInProgress = true;
            var pending = new Dictionary<(FieldId Field, int Index), long>(_pendingEdits);
            _pendingEdits.Clear();
            _editQueueGeneration = Guid.Empty;
            _inFlightEdits.Clear();
            foreach (var kv in pending)
            {
                _inFlightEdits[kv.Key] = kv.Value;
            }

            try
            {
                foreach (((FieldId field, int index), long target) in pending)
                {
                    // E6: stop flushing further fields once latched.
                    if (ProcessWriteLockout.IsLatched || _session.CurrentGeneration != generation)
                    {
                        allOk = false;
                        break;
                    }

                    SettingsWriteResult result;
                    try
                    {
                        result = await Task.Run(() => _session.TryWriteField(field, index, target, this, generation));
                    }
                    catch (Exception ex)
                    {
                        allOk = false;
                        Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgWriteRejected", DateTimeOffset.Now,
                            field.ToString(), "—", target.ToString(CultureInfo.InvariantCulture), $"{ex.GetType().Name}: {ex.Message}");
                        break;
                    }
                    if (result.Outcome is SettingsWriteOutcome.AppliedVerified or SettingsWriteOutcome.NotAppliedByController)
                    {
                        continue;
                    }

                    allOk = false;
                    DiagLevel level = WriteRejectionLevel(result.Outcome);
                    Diagnostics.AddFormattedEntry(level, "Diag_MsgWriteRejected", DateTimeOffset.Now,
                        result.Field.ToString(), result.ExpectedBefore?.ToString() ?? "—", result.TargetValue?.ToString() ?? "—",
                        $"{result.Outcome}: {result.Detail}");
                    if (result.Outcome == SettingsWriteOutcome.DeviceChanged)
                    {
                        break;
                    }
                }
            }
            finally
            {
                _editInProgress = false;
                _inFlightEdits.Clear();
            }

            ShowSnapshot(_session.Snapshot);
            if (!allOk || _session.State != SessionConnectionState.Connected
                || _session.CurrentGeneration != generation)
            {
                allOk = false;
                break;
            }
        }

        // E6: a lockout latched during/after the flush forbids any follow-up
        // local or hardware operation (Save/Apply/Create/Update abort).
        if (ProcessWriteLockout.IsLatched || _writeLockoutLatched)
        {
            return false;
        }
        return allOk;
    }

    // ---- E9 presets (stage 2: library operations + capture; apply is stage 3) ----

    /// <summary>Test hook (internal): replaces the preset name dialog.
    /// Args: title, initial name, hint, validator. Production code never sets it.</summary>
    internal Func<string, string, string, Func<string, bool>?, string?>? PresetNameDialogOverride { get; set; }

    /// <summary>Test hooks (internal): replace the import/export file pickers.</summary>
    internal Func<string?>? ImportFileDialogOverride { get; set; }
    internal Func<string, string?>? ExportFileDialogOverride { get; set; }

    /// <summary>E8 test hooks (internal): backup file pickers, capture clock and
    /// a deterministic seam immediately before final read-back verification.</summary>
    internal Func<string?>? BackupOpenFileDialogOverride { get; set; }
    internal Func<string, string?>? BackupSaveFileDialogOverride { get; set; }
    internal Func<DateTimeOffset>? BackupClockOverride { get; set; }
    internal Action? BackupBeforeFinalVerifyHook { get; set; }

    private void NotifyPresetCommands()
    {
        CreatePresetCommand.NotifyCanExecuteChanged();
        UpdatePresetCommand.NotifyCanExecuteChanged();
        RenamePresetCommand.NotifyCanExecuteChanged();
        DuplicatePresetCommand.NotifyCanExecuteChanged();
        DeletePresetCommand.NotifyCanExecuteChanged();
        ImportPresetCommand.NotifyCanExecuteChanged();
        ExportPresetCommand.NotifyCanExecuteChanged();
        ApplyPresetCommand.NotifyCanExecuteChanged();
        TogglePresetGameCommand.NotifyCanExecuteChanged();
        UnbindAllPresetGamesCommand.NotifyCanExecuteChanged();
    }

    private bool PresetCaptureAvailable()
        => !IsEditorLocked && !Presets.StoreLoadFailed
            && _session is not null && _session.State == SessionConnectionState.Connected
            && _session.Snapshot is not null;

    private bool PresetLocalOperationAvailable()
        => !IsEditorLocked && !Presets.StoreLoadFailed && Presets.HasSelection;

    public bool CanCreatePreset => PresetCaptureAvailable();

    public bool CanUpdatePreset => PresetCaptureAvailable() && Presets.HasSelection;

    public bool CanRenamePreset => PresetLocalOperationAvailable();

    public bool CanDuplicatePreset => PresetLocalOperationAvailable();

    public bool CanDeletePreset => PresetLocalOperationAvailable();

    public bool CanImportPreset => !IsEditorLocked && !Presets.StoreLoadFailed;

    public bool CanExportPreset => PresetLocalOperationAvailable();

    private List<DevicePreset> CurrentPresets() => [.. Presets.Items.Select(i => i.Preset)];

    private bool TryPersistPresets(IReadOnlyList<DevicePreset> presets, Guid? selectId)
    {
        // E21.2-C (D-08): editing a preset's Power Limit first persists the
        // revocation of every consent of games bound to that preset; a failed
        // games write aborts the preset save. A later preset-store failure
        // keeps the revoked consents (fail-closed, no compensating restore,
        // no automatic retry) and reports the partial result.
        if (!InvalidateConsentsForPresetPowerLimit(presets, out bool consentsRevoked))
        {
            Presets.SetStatus("Page_Presets_Error_ConsentsSaveFailed", "error");
            Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgPresetConsentsSaveFailed", DateTimeOffset.Now);
            return false;
        }

        if (!_presetStore.TrySaveAll(presets, out string? error))
        {
            if (error == "conflict")
            {
                // External change: reload from disk, discard the pending save,
                // notify, and do not auto-retry or merge.
                PresetStore.LoadResult reloaded = _presetStore.Load();
                Presets.ReplacePresets(reloaded.Presets, selectId: null);
                Games.RefreshBindingTexts();
                Presets.StoreLoadFailed = reloaded.Failed;
                RefreshQuickPresetState();
                ShowFooterNotification("Footer_PresetConflictReloaded");
                Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgPresetExternalChangeReloaded", DateTimeOffset.Now, error ?? "conflict");
                ReportConsentsRevokedPartial(consentsRevoked);
                return false;
            }

            if (error == "load-failed")
            {
                Presets.StoreLoadFailed = true;
                ShowFooterNotification("Page_Presets_StoreLoadFailed");
                Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgPresetSaveFailed", DateTimeOffset.Now, "external-load-failed");
                ReportConsentsRevokedPartial(consentsRevoked);
                return false;
            }

            Presets.SetStatus("Page_Presets_Error_SaveFailed", "error");
            Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgPresetSaveFailed", DateTimeOffset.Now);
            ReportConsentsRevokedPartial(consentsRevoked);
            return false;
        }

        Presets.ReplacePresets(presets, selectId);
        RefreshQuickPresetState();
        Games.RefreshBindingTexts();
        return true;
    }

    private void ReportConsentsRevokedPartial(bool consentsRevoked)
    {
        if (!consentsRevoked)
        {
            return;
        }

        Presets.SetStatus("Page_Presets_Partial_ConsentsRevoked", "error");
        Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgPresetSavePartialConsentsRevoked", DateTimeOffset.Now);
    }

    /// <summary>E18.4: true only when a stored consent exists for this exact
    /// game/preset pair AND the preset's current Power Limit equals the
    /// consented value. A revoked, stale, rebound or tampered consent fails
    /// closed (Power Limit excluded).</summary>
    private bool HasValidPowerLimitConsent(Guid? gameId, DevicePreset preset)
    {
        if (gameId is not { } id || preset.GetValue(FieldId.PowerLimit) is not { } powerLimit)
        {
            return false;
        }

        GameListItemViewModel? game = Games.Items.FirstOrDefault(i => i.Id == id);
        return game?.Entry.PowerLimitConsentPresetId == preset.Id
            && game.Entry.PowerLimitConsentValue == powerLimit;
    }

    // Internal for deterministic E18.4 tests (no App instance, no real
    // settings file; the games list is the in-memory one from the harness).
    private bool HasValidPowerLimitConsentForGame(GameListItemViewModel game)
        => game.PresetId is { } presetId
            && Presets.Items.FirstOrDefault(p => p.Id == presetId) is { } preset
            && HasValidPowerLimitConsent(game.Id, preset.Preset);

    internal bool HasValidPowerLimitConsentForTest(Guid gameId, DevicePreset preset)
        => HasValidPowerLimitConsent(gameId, preset);

    internal bool InvalidateConsentsForPresetPowerLimit(IReadOnlyList<DevicePreset> newPresets)
        => InvalidateConsentsForPresetPowerLimit(newPresets, out _);

    /// <summary>E18.4/E21.2-C: before saving an edited preset list, drops the
    /// stored Power Limit consents of every game bound to presets whose Power
    /// Limit value changed (regardless of the previously stored consent value).
    /// Works on detached copies and applies them to live rows only after a
    /// successful games write; a failed/throwing write aborts the preset save
    /// (fail-closed). Renames and other-parameter edits leave consents intact.</summary>
    internal bool InvalidateConsentsForPresetPowerLimit(IReadOnlyList<DevicePreset> newPresets, out bool consentsRevoked)
    {
        consentsRevoked = false;
        List<DevicePreset> oldPresets = CurrentPresets();
        List<GameEntry> games = Games.CloneEntries();
        bool changed = false;

        for (int i = 0; i < newPresets.Count; i++)
        {
            DevicePreset updated = newPresets[i];
            DevicePreset? old = oldPresets.FirstOrDefault(p => p.Id == updated.Id);
            if (old is null || old.GetValue(FieldId.PowerLimit) == updated.GetValue(FieldId.PowerLimit))
            {
                continue;
            }

            foreach (GameEntry game in games.Where(g => g.PresetId == updated.Id))
            {
                if (game.PowerLimitConsentPresetId is not null || game.PowerLimitConsentValue is not null)
                {
                    game.PowerLimitConsentPresetId = null;
                    game.PowerLimitConsentValue = null;
                    changed = true;
                }
            }
        }

        if (!changed)
        {
            return true;
        }

        // Persist the consent invalidation first; a failed write must not
        // leave a consent that pairs with the new preset value on disk.
        try
        {
            if (!Games.SaveGamesSafely(games))
            {
                return false;
            }
        }
        catch (Exception)
        {
            return false;
        }

        consentsRevoked = true;
        return true;
    }

    /// <summary>E18.4: consent dialog provider — single seam on the games VM
    /// (tests replace it); production opens the dark window. Forwarded here
    /// so both binding entry points and tests use the same provider.</summary>
    internal Func<PresetPowerLimitConsentRequest, ConsentDialogResult?>? ConsentDialogProvider
    {
        get => Games.ConsentDialogProvider;
        set => Games.ConsentDialogProvider = value;
    }

    /// <summary>E18.4: opens the compact dark consent window. The window
    /// never persists anything: the result is applied by GamesViewModel
    /// through the settings gate, so binding and consent are one atomic
    /// write and a failed save rolls both back.</summary>
    internal ConsentDialogResult? ShowConsentDialog(PresetPowerLimitConsentRequest request)
    {
        string windowTitle = request.ManageExisting
            ? Loc["Consent_Dialog_Title_Manage"]
            : Loc["Consent_Dialog_Title"];
        string applyText = request.ManageExisting ? Loc["Consent_Save"] : Loc["Consent_Apply"];
        string gameLine = string.Format(CultureInfo.InvariantCulture, Loc["Consent_GameLabel"], request.Game.Name);
        string presetLine = request.Rebinding && request.OldPresetName is { } oldName
            ? string.Format(CultureInfo.InvariantCulture, Loc["Consent_PresetReplacedLabel"], oldName, request.PresetName)
            : string.Format(CultureInfo.InvariantCulture, Loc["Consent_PresetLabel"], request.PresetName);

        var dialog = new Views.PresetPowerLimitConsentDialog(
            windowTitle,
            gameLine,
            presetLine,
            request.PowerLimit,
            Loc["Consent_CheckboxText"],
            Loc["Consent_HintText"],
            Loc["Common_Cancel"],
            applyText,
            request.InitialConsentChecked,
            allowConsent: request.PowerLimit is not null);
        if (Application.Current?.MainWindow is { IsLoaded: true } owner)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        dialog.ShowDialog();
        return dialog.Consented is { } consented
            ? new ConsentDialogResult(Cancelled: false, GrantConsent: consented, Error: null)
            : new ConsentDialogResult(Cancelled: true, GrantConsent: false, Error: null);
    }

    private string? ShowPresetNameDialog(string title, string initial, string hint, Func<string, bool>? validator, string confirmText)
    {
        if (PresetNameDialogOverride is { } nameOverride)
        {
            return nameOverride(title, initial, hint, validator);
        }

        var dialog = new Views.TextInputDialog(
            title,
            Loc["Dialog_Preset_NameLabel"],
            initial,
            confirmText,
            Loc["Common_Cancel"],
            hint,
            Loc["Dialog_Preset_NameInvalid"],
            validator);
        if (Application.Current?.MainWindow is not null)
        {
            dialog.Owner = Application.Current.MainWindow;
        }

        return dialog.ShowDialog() == true ? dialog.EnteredName : null;
    }

    private string UniquePresetName(string baseName)
    {
        if (!Presets.NameExists(baseName))
        {
            return baseName;
        }

        for (int suffix = 2; suffix < 1000; suffix++)
        {
            string tag = $" ({suffix.ToString(CultureInfo.InvariantCulture)})";
            string trimmedBase = baseName.Length + tag.Length > 80
                ? baseName[..(80 - tag.Length)].TrimEnd()
                : baseName;
            string candidate = trimmedBase + tag;
            if (!Presets.NameExists(candidate))
            {
                return candidate;
            }
        }

        return baseName[..Math.Min(baseName.Length, 80)];
    }

    private void SetCaptureFailedStatus(FieldId? problemField)
    {
        if (problemField is { } field)
        {
            string label = Presets.Rows.First(r => r.Field == field).LabelText;
            Presets.SetStatus("Page_Presets_CaptureFailedField", "error", label);
            Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgPresetCaptureFailed", DateTimeOffset.Now, label);
        }
        else
        {
            Presets.SetStatus("Page_Presets_CaptureFailed", "error");
            Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgPresetCaptureFailedGeneric", DateTimeOffset.Now);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCreatePreset), AllowConcurrentExecutions = true)]
    private async Task CreatePresetAsync()
    {
        if (_session is null || _session.State != SessionConnectionState.Connected)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }
        Guid generation = _session.CurrentGeneration;
        if (generation == Guid.Empty)
        {
            return;
        }

        string? name = ShowPresetNameDialog(
            Loc["Dialog_PresetCreate_Title"], string.Empty, Loc["Dialog_PresetCreate_Hint"],
            candidate => !Presets.NameExists(candidate), Loc["Dialog_PresetCreate_Confirm"]);
        if (name is null)
        {
            return;
        }
        if (_session is null || _session.State != SessionConnectionState.Connected
            || _session.CurrentGeneration != generation
            || _session.Snapshot is null)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        _presetOperationInProgress = true;
        NotifyPresetCommands();
        try
        {
            if (!await FlushPendingEditsAsync(generation))
            {
                if (IsSameConnectedGeneration(generation))
                {
                    Presets.SetStatus("Page_Presets_Error_FlushFailed", "error");
                }
                return;
            }
            if (!IsSameConnectedGeneration(generation) || _writeLockoutLatched)
            {
                return;
            }

            if (!_session.TryCapturePreset(name, Guid.NewGuid(), out DevicePreset? captured, out FieldId? problem))
            {
                SetCaptureFailedStatus(problem);
                return;
            }

            List<DevicePreset> presets = CurrentPresets();
            presets.Add(captured!);
            if (TryPersistPresets(presets, captured!.Id))
            {
                Presets.SetStatus("Diag_MsgPresetCreated", "ok", name);
                Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetCreated", DateTimeOffset.Now, name);
            }
        }
        finally
        {
            _presetOperationInProgress = false;
            NotifyPresetCommands();
            // E9-fix3: TryPersistPresets refreshed the quick selector while the
            // operation flag was still set (disabled); recompute availability now
            // that the operation is over, or the combo stays disabled until the
            // next snapshot refresh (e.g. a manual device edit).
            RefreshQuickPresetState();
        }
    }

    [RelayCommand(CanExecute = nameof(CanUpdatePreset), AllowConcurrentExecutions = true)]
    private async Task UpdatePresetAsync()
    {
        DevicePreset? selected = Presets.SelectedItem?.Preset;
        if (_session is null || _session.State != SessionConnectionState.Connected
            || selected is null)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }
        Guid generation = _session.CurrentGeneration;
        if (generation == Guid.Empty)
        {
            return;
        }

        bool confirmed = ShowConfirmDialog(
            Loc["Dialog_PresetUpdate_Title"],
            string.Format(CultureInfo.InvariantCulture, Loc["Dialog_PresetUpdate_Message"], selected.Name),
            Loc["Dialog_PresetUpdate_Confirm"],
            Loc["Common_Cancel"]);
        if (!confirmed)
        {
            return;
        }
        if (_session is null || _session.State != SessionConnectionState.Connected
            || _session.CurrentGeneration != generation
            || _session.Snapshot is null)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        _presetOperationInProgress = true;
        NotifyPresetCommands();
        try
        {
            if (!await FlushPendingEditsAsync(generation))
            {
                if (IsSameConnectedGeneration(generation))
                {
                    Presets.SetStatus("Page_Presets_Error_FlushFailed", "error");
                }
                return;
            }
            if (!IsSameConnectedGeneration(generation) || _writeLockoutLatched)
            {
                return;
            }

            // Failed capture leaves the existing preset untouched (no persist call).
            if (!_session.TryCapturePreset(selected.Name, selected.Id, out DevicePreset? captured, out FieldId? problem))
            {
                SetCaptureFailedStatus(problem);
                return;
            }

            DevicePreset merged = selected.MergedWith(captured!);
            List<DevicePreset> presets = CurrentPresets();
            int index = presets.FindIndex(p => p.Id == selected.Id);
            presets[index] = merged;
            if (TryPersistPresets(presets, merged.Id))
            {
                Presets.SetStatus("Diag_MsgPresetUpdated", "ok", selected.Name);
                Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetUpdated", DateTimeOffset.Now, selected.Name);
            }
        }
        finally
        {
            _presetOperationInProgress = false;
            NotifyPresetCommands();
            RefreshQuickPresetState(); // see CreatePresetAsync (E9-fix3)
        }
    }

    private PresetListItemViewModel? ResolvePresetTarget(PresetListItemViewModel? target)
        => target is null
            ? Presets.SelectedItem
            : Presets.Items.FirstOrDefault(i => i.Id == target.Id);

    [RelayCommand(CanExecute = nameof(CanRenamePreset))]
    private void RenamePreset(PresetListItemViewModel? target = null)
    {
        PresetListItemViewModel? selectedItem = ResolvePresetTarget(target);
        DevicePreset? selected = selectedItem?.Preset;
        if (selected is null)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        string? name = ShowPresetNameDialog(
            Loc["Dialog_PresetRename_Title"], selected.Name, string.Empty,
            candidate => !Presets.NameExists(candidate, selected.Id), Loc["Dialog_PresetRename_Confirm"]);
        if (name is null || string.Equals(name, selected.Name, StringComparison.Ordinal))
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        DevicePreset renamed = selected.WithName(name);
        // E18.4: a rename does not change the preset identity or its Power
        // Limit value, so any consent stays valid — invalidation is not
        // triggered (only the PL value or the binding change clears it).
        List<DevicePreset> presets = CurrentPresets();
        presets[presets.FindIndex(p => p.Id == selected.Id)] = renamed;
        if (TryPersistPresets(presets, renamed.Id))
        {
            // E17.3: result is visible in the card list — no success text;
            // errors/warnings and the diagnostic journal stay intact.
            Presets.ClearStatus();
            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetRenamed", DateTimeOffset.Now, selected.Name, name);
        }
    }

    [RelayCommand(CanExecute = nameof(CanDuplicatePreset))]
    private void DuplicatePreset(PresetListItemViewModel? target = null)
    {
        PresetListItemViewModel? selectedItem = ResolvePresetTarget(target);
        DevicePreset? selected = selectedItem?.Preset;
        if (selected is null)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        string suggested = UniquePresetName($"{selected.Name} ({Loc["Page_Presets_CopySuffix"]})");
        string? name = ShowPresetNameDialog(
            Loc["Dialog_PresetDuplicate_Title"], suggested, string.Empty,
            candidate => !Presets.NameExists(candidate), Loc["Dialog_PresetDuplicate_Confirm"]);
        if (name is null)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        var copy = DevicePreset.Create(Guid.NewGuid(), name, selected.Values);
        List<DevicePreset> presets = CurrentPresets();
        presets.Add(copy);
        if (TryPersistPresets(presets, copy.Id))
        {
            Presets.ClearStatus();
            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetDuplicated", DateTimeOffset.Now, name);
        }
    }

    [RelayCommand(CanExecute = nameof(CanDeletePreset))]
    private void DeletePreset(PresetListItemViewModel? target = null)
    {
        PresetListItemViewModel? selectedItem = ResolvePresetTarget(target);
        DevicePreset? selected = selectedItem?.Preset;
        if (selected is null)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        List<GameListItemViewModel> boundGames = Games.Items
            .Where(g => g.PresetId == selected.Id)
            .ToList();

        string message = boundGames.Count > 0
            ? string.Format(
                CultureInfo.InvariantCulture,
                Loc["Dialog_PresetDeleteBound_Message"],
                selected.Name,
                Games.FormatGameNames([.. boundGames.Select(g => g.Name)]))
            : string.Format(
                CultureInfo.InvariantCulture,
                Loc["Dialog_PresetDelete_Message"],
                selected.Name);

        bool confirmed = ShowConfirmDialog(
            Loc["Dialog_PresetDelete_Title"],
            message,
            Loc["Dialog_PresetDelete_Confirm"],
            Loc["Common_Cancel"],
            showWarningIcon: false,
            danger: true);
        if (!confirmed)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        int index = Presets.Items.IndexOf(selectedItem!);
        List<DevicePreset> presets = CurrentPresets();
        presets.RemoveAll(p => p.Id == selected.Id);
        Guid? selectId = index < presets.Count
            ? presets[index].Id
            : index > 0 ? presets[index - 1].Id : null;
        if (TryPersistPresets(presets, selectId))
        {
            Presets.ClearStatus();
            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetDeleted", DateTimeOffset.Now, selected.Name);

            // E17.4: the preset is already gone from presets.json. Clear its
            // bindings in one settings write; on any non-saved outcome (failure
            // or a host-conflict guard) keep the previous in-memory/file
            // bindings and report the partial result in the journal only (no
            // status/dialog/banner, no retry/restore/cleanup).
            GameBindingClearOutcome clearOutcome = Games.ClearBindingsForPreset(selected.Id); // E18.4: preset already deleted; consents were dropped above
            if (boundGames.Count > 0 && clearOutcome != GameBindingClearOutcome.Saved)
            {
                Diagnostics.AddFormattedEntry(
                    DiagLevel.Warn,
                    "Diag_MsgPresetDeletePartial",
                    DateTimeOffset.Now,
                    selected.Name);
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanImportPreset))]
    private void ImportPreset()
    {
        if (RejectConflictingOperation())
        {
            return;
        }

        string? path = ImportFileDialogOverride?.Invoke() ?? PickPresetImportFile();
        if (path is null)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        if (!_presetStore.TryReadPresetFile(path, out DevicePreset? imported, out string? errorToken))
        {
            string key = errorToken switch
            {
                "too-large" => "Page_Presets_Error_FileTooLarge",
                "io" => "Page_Presets_Error_FileIo",
                _ => "Page_Presets_Error_FileInvalid",
            };
            Presets.SetStatus(key, "error");
            Diagnostics.AddEntry(
                DiagLevel.Warn,
                errorToken == "too-large" ? "Diag_MsgPresetImportTooLarge" : "Diag_MsgPresetImportFailed",
                DateTimeOffset.Now);
            return;
        }

        string finalName = imported!.Name;
        if (Presets.NameExists(finalName))
        {
            string? chosen = ShowPresetNameDialog(
                Loc["Dialog_PresetImport_Title"], UniquePresetName(finalName), Loc["Dialog_PresetImport_Hint"],
                candidate => !Presets.NameExists(candidate), Loc["Dialog_PresetImport_Confirm"]);
            if (chosen is null)
            {
                Presets.SetStatus("Page_Presets_ImportCancelled", "neutral");
                return;
            }
            if (RejectConflictingOperation())
            {
                return;
            }

            finalName = chosen;
        }

        if (RejectConflictingOperation())
        {
            return;
        }
        var toAdd = DevicePreset.Create(Guid.NewGuid(), finalName, imported.Values);
        List<DevicePreset> presets = CurrentPresets();
        presets.Add(toAdd);
        if (TryPersistPresets(presets, toAdd.Id))
        {
            Presets.SetStatus("Diag_MsgPresetImported", "ok", finalName);
            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetImported", DateTimeOffset.Now, finalName);
        }
    }

    [RelayCommand(CanExecute = nameof(CanExportPreset))]
    private void ExportPreset()
    {
        DevicePreset? selected = Presets.SelectedItem?.Preset;
        if (selected is null)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        string suggested = PresetStore.SuggestExportFileName(selected.Name);
        string? path = ExportFileDialogOverride?.Invoke(suggested) ?? PickPresetExportFile(suggested);
        if (path is null)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        if (!_presetStore.TryWritePresetFile(path, selected, out _))
        {
            Presets.SetStatus("Page_Presets_Error_ExportFailed", "error");
            Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgPresetExportFailed", DateTimeOffset.Now);
            return;
        }

        Presets.SetStatus("Diag_MsgPresetExported", "ok", selected.Name);
        Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetExported", DateTimeOffset.Now, selected.Name);
    }

    // ---- E17.2 games management (bindings UI follows in E17.3) ----

    /// <summary>Test hooks (internal): replace the game add dialog and the EXE picker.</summary>
    internal Func<GameEditRequest, GameEditResult?>? GameEditDialogOverride { get; set; }
    internal Func<string?>? GameExeFileDialogOverride { get; set; }

    private GameEditResult? ShowGameEditDialog(GameEditRequest request)
    {
        if (GameEditDialogOverride is { } dialogOverride)
        {
            return dialogOverride(request);
        }

        var dialog = new Views.GameEditDialog(
            request.Title,
            Loc["Dialog_Game_NameLabel"],
            request.InitialName,
            Loc["Dialog_Game_PathLabel"],
            request.InitialExecutablePath,
            Loc["Dialog_Game_Confirm"],
            Loc["Common_Cancel"],
            Loc["Dialog_Game_Browse"],
            Loc["Dialog_Game_NameInvalid"],
            Loc["Dialog_Game_PathInvalid"],
            Loc["Dialog_Game_PathDuplicate"],
            request.NameValidator,
            request.PathValidator,
            PickGameExeFile);
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
        {
            dialog.Owner = owner;
        }

        return dialog.ShowDialog() == true
            ? new GameEditResult(dialog.EnteredName, dialog.EnteredPath)
            : null;
    }

    private string? PickGameExeFile()
    {
        if (GameExeFileDialogOverride is { } pickerOverride)
        {
            return pickerOverride();
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc["Dialog_Game_Browse"],
            Filter = Loc["Dialog_Game_FileFilter"],
        };
        HasNativeFileDialogOpen = true;
        try
        {
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }
        finally
        {
            HasNativeFileDialogOpen = false;
        }
    }

    // ---- E17.3 bidirectional preset/game bindings ----

    private void SyncPresetGameBindings()
        => Presets.UpdateGameBindings(
            [.. Games.Items.Select(g => new GameBindingSnapshot(g.Id, g.Name, g.PresetId))]);

    public bool CanManagePresetGameBindings => !IsEditorLocked;

    private bool CanTogglePresetGame(PresetGameBindingRequest? request)
        => request is not null && CanManagePresetGameBindings;

    private bool CanUnbindAllPresetGames(PresetListItemViewModel? presetItem)
        => presetItem is not null && CanManagePresetGameBindings;

    /// <summary>Preset-card menu: toggling a game in the "Bind to game" submenu.
    /// Checked -> unbound; unchecked -> bound to this preset (replacing another
    /// binding requires confirmation). Errors are shown on the Presets page.</summary>
    [RelayCommand(CanExecute = nameof(CanTogglePresetGame))]
    private void TogglePresetGame(PresetGameBindingRequest? request)
    {
        if (request is null)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        GameListItemViewModel? game = Games.Items.FirstOrDefault(i => i.Id == request.GameId);
        PresetListItemViewModel? preset = Presets.Items.FirstOrDefault(i => i.Id == request.PresetId);
        if (game is null || preset is null)
        {
            return;
        }

        long? powerLimit = request.PowerLimit;

        GameBindingOutcome outcome = game.PresetId == preset.Id
            ? Games.UnbindGame(game, (key, kind) => Presets.SetBindingError(key, kind))
            : Games.BindGameToPresetWithConsent(
                game,
                preset.Id,
                preset.Name,
                powerLimit,
                allowConsent: ConsentDialogProvider is not null,
                (key, kind) => Presets.SetBindingError(key, kind));
        if (outcome == GameBindingOutcome.Saved)
        {
            Presets.ClearBindingError();
        }
    }

    /// <summary>Preset-card menu: removes all bindings of one preset after
    /// confirmation; errors are shown on the Presets page.</summary>
    [RelayCommand(CanExecute = nameof(CanUnbindAllPresetGames))]
    private void UnbindAllPresetGames(PresetListItemViewModel? presetItem)
    {
        if (presetItem is null)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        PresetListItemViewModel? preset = Presets.Items.FirstOrDefault(i => i.Id == presetItem.Id);
        if (preset is null)
        {
            return;
        }

        GameBindingOutcome outcome = Games.UnbindAllGamesFromPreset(
            preset.Id, preset.Name, (key, kind) => Presets.SetBindingError(key, kind));
        if (outcome == GameBindingOutcome.Saved)
        {
            Presets.ClearBindingError();
        }
    }

    private string? PickPresetImportFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc["Page_Presets_Import"],
            Filter = Loc["Dialog_Preset_FileFilter"],
        };
        HasNativeFileDialogOpen = true;
        try
        {
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }
        finally
        {
            HasNativeFileDialogOpen = false;
        }
    }

    private string? PickPresetExportFile(string suggestedName)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc["Page_Presets_Export"],
            Filter = Loc["Dialog_Preset_FileFilter"],
            FileName = suggestedName,
            OverwritePrompt = true,
        };
        HasNativeFileDialogOpen = true;
        try
        {
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }
        finally
        {
            HasNativeFileDialogOpen = false;
        }
    }

    // ---- E8 backup & restore ----

    private sealed class BackupGrantConfirmation(Guid generation) : ISettingsConfirmation
    {
        public ConfirmationDecision Confirm(ConfirmationRequest request)
            => request.Generation == generation && generation != Guid.Empty
                ? ConfirmationDecision.Granted
                : ConfirmationDecision.Denied;
    }

    private void UpdateBackupState()
    {
        SettingsSnapshot? snapshot = _session is not null && _session.State == SessionConnectionState.Connected
            ? _session.Snapshot
            : null;
        bool connected = snapshot is not null;
        bool canOperate = connected && !_writeLockoutLatched
            && !_saveInProgress && _pendingSaveVerification is null
            && !_presetOperationInProgress && !_deferredInProgress && !_centerInProgress
            && !_rebootInProgress && !_dfuInProgress && !_editInProgress;
        bool busy = _backupOperationInProgress || _editInProgress;
        string model = snapshot is null ? "" : snapshot.IsRegistered ? DeviceBackup.ModelPro : DeviceBackup.ModelLight;
        Backup.UpdateState(connected, canOperate, busy, model, DeviceFirmwareText);
        if (snapshot is not null && Backup.SelectedBackup is { } selectedBackup)
        {
            Backup.UpdatePlan(BackupViewModel.BuildPlan(snapshot, selectedBackup));
        }
    }

    private static bool IsBackupPeripheryDependencyMet(SettingsSnapshot snapshot, FieldId field, int index)
    {
        if (field == FieldId.ButtonMode)
        {
            return index < 8
                ? PeripheryAvailability.HasGenericButton(snapshot)
                : snapshot.GetValue(FieldId.ExtensionMode, 0) == 1;
        }

        if (field is FieldId.AdcMinDeadZone or FieldId.AdcMaxDeadZone or FieldId.AdcToButtonLow
            or FieldId.AdcToButtonHigh or FieldId.AdcSmoothing or FieldId.AdcInvert)
        {
            return PeripheryAvailability.HasAnalogAxis(snapshot);
        }

        return true;
    }

    [RelayCommand]
    private void CreateBackup()
    {
        if (_session is null || _session.State != SessionConnectionState.Connected || _session.Snapshot is null)
        {
            return;
        }
        if (RejectConflictingOperation() || _backupOperationInProgress || _editInProgress
            || ProcessWriteLockout.IsLatched || _writeLockoutLatched)
        {
            return;
        }

        string suggested = $"FFBeast-backup-{DateTime.Now:yyyy-MM-dd-HHmmss}.json";
        string? path = BackupSaveFileDialogOverride?.Invoke(suggested) ?? PickBackupSaveFile(suggested);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }
        if (RejectConflictingOperation() || _backupOperationInProgress || _editInProgress
            || ProcessWriteLockout.IsLatched || _writeLockoutLatched
            || _session is null || _session.State != SessionConnectionState.Connected || _session.Snapshot is not { } snapshot)
        {
            return;
        }

        DeviceBackup backup = DeviceBackup.Capture(snapshot, BackupClockOverride?.Invoke());
        if (!backup.TrySaveAtomic(path, out _))
        {
            Backup.ShowCreateError();
            Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgBackupCreateFailed", DateTimeOffset.Now);
            return;
        }

        Backup.ShowCreateSuccess();
        Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgBackupCreated", DateTimeOffset.Now);
    }

    [RelayCommand]
    private void PickBackupFile()
    {
        if (_session is null || _session.State != SessionConnectionState.Connected || _session.Snapshot is null)
        {
            return;
        }
        if (RejectConflictingOperation() || _backupOperationInProgress || _editInProgress
            || ProcessWriteLockout.IsLatched || _writeLockoutLatched)
        {
            return;
        }

        string? path = BackupOpenFileDialogOverride?.Invoke() ?? PickBackupOpenFile();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }
        if (RejectConflictingOperation() || _backupOperationInProgress || _editInProgress
            || ProcessWriteLockout.IsLatched || _writeLockoutLatched
            || _session is null || _session.State != SessionConnectionState.Connected || _session.Snapshot is not { } snapshot)
        {
            return;
        }

        if (!DeviceBackup.TryLoad(path, out DeviceBackup? backup, out string? error) || backup is null)
        {
            Backup.ClearSelectedFile();
            Backup.ShowFilePickError(error ?? "invalid");
            Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgBackupLoadFailed", DateTimeOffset.Now);
            return;
        }

        BackupRestorePlan plan = BackupViewModel.BuildPlan(snapshot, backup);
        Backup.SetSelectedFile(path, backup, plan);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RestoreBackupAsync()
    {
        if (_session is null || _session.State != SessionConnectionState.Connected || _session.Snapshot is null
            || Backup.SelectedBackup is not { } backup || Backup.SelectedFilePath is not { } path)
        {
            return;
        }
        if (RejectConflictingOperation() || _backupOperationInProgress)
        {
            return;
        }
        FFBeastSession session = _session;
        Guid generation = session.CurrentGeneration;
        if (generation == Guid.Empty)
        {
            return;
        }

        _backupOperationInProgress = true;
        try
        {
            if (!await WaitForInFlightEditAsync(generation, null) || !IsSameConnectedGeneration(generation))
            {
                Backup.ShowRestoreMessage("Page_Backup_Error_StateChanged", "error");
                return;
            }
            ClearPendingEdits();
            if (_session is null || !IsSameConnectedGeneration(generation)
                || _writeLockoutLatched || ProcessWriteLockout.IsLatched)
            {
                Backup.ShowRestoreMessage("Page_Backup_Error_StateChanged", "error");
                return;
            }
            if (session.HasPendingDeferred)
            {
                Backup.ShowRestoreMessage("Page_Backup_Error_PendingDeferred", "error");
                return;
            }
            if (session.Snapshot is not { } currentSnapshot)
            {
                Backup.ShowRestoreMessage("Page_Backup_Error_StateChanged", "error");
                return;
            }

            BackupRestorePlan plan = BackupViewModel.BuildPlan(currentSnapshot, backup);
            Backup.SetSelectedFile(path, backup, plan);
            string confirmMessage = BuildBackupRestoreConfirmMessage(path, backup, plan, currentSnapshot.Firmware.ToString());
            bool confirmed = ShowConfirmDialog(
                Loc["Dialog_BackupRestore_Title"], confirmMessage,
                Loc["Dialog_BackupRestore_Confirm"], Loc["Common_Cancel"],
                compact: true, cancelIsDefault: true);
            if (!confirmed)
            {
                Backup.ShowRestoreCancelled();
                return;
            }
            if (_session is null || !IsSameConnectedGeneration(generation)
                || _writeLockoutLatched || ProcessWriteLockout.IsLatched || session.HasPendingDeferred)
            {
                Backup.ShowRestoreMessage("Page_Backup_Error_StateChanged", "error");
                return;
            }

            Backup.ShowRestoreProgress();
            var issues = new List<BackupRestoreIssue>();
            foreach (BackupRestoreItem unavailable in plan.UnavailableItems)
            {
                issues.Add(new BackupRestoreIssue(unavailable.Field, unavailable.Index, unavailable.ReasonKey));
            }

            var confirmation = new BackupGrantConfirmation(generation);
            List<BackupRestoreItem> writes = [.. plan.Writes];
            var appliedItems = new List<BackupRestoreItem>();
            int appliedCount = 0;
            bool stopped = false;
            int loopIndex = 0;
            try
            {
                for (int i = 0; i < writes.Count; i++)
                {
                    loopIndex = i;
                    BackupRestoreItem item = writes[i];
                    if (!IsSameConnectedGeneration(generation) || _writeLockoutLatched || ProcessWriteLockout.IsLatched)
                    {
                        issues.Add(new BackupRestoreIssue(item.Field, item.Index, "Backup_Reason_Stopped"));
                        AddStoppedBackupIssues(issues, writes, i + 1);
                        stopped = true;
                        break;
                    }

                    if (item.Kind is BackupRestoreKind.WriteImmediate or BackupRestoreKind.WriteAttempt)
                    {
                        SettingsSnapshot? confirmedNow = _session is not null && IsSameConnectedGeneration(generation)
                            ? _session.Snapshot
                            : null;
                        if (confirmedNow is null)
                        {
                            issues.Add(new BackupRestoreIssue(item.Field, item.Index, "Backup_Reason_Stopped"));
                            AddStoppedBackupIssues(issues, writes, i + 1);
                            stopped = true;
                            break;
                        }
                        if (!IsBackupPeripheryDependencyMet(confirmedNow, item.Field, item.Index))
                        {
                            issues.Add(new BackupRestoreIssue(item.Field, item.Index, "Backup_Reason_PeripheryUnavailable"));
                            continue;
                        }

                        SettingsWriteResult result = await Task.Run(() =>
                            session.TryWriteField(item.Field, item.Index, item.TargetValue, confirmation, generation));
                        if (result.Outcome == SettingsWriteOutcome.AppliedVerified)
                        {
                            appliedCount++;
                            appliedItems.Add(item);
                            continue;
                        }
                        if (result.Outcome == SettingsWriteOutcome.NotAppliedByController)
                        {
                            issues.Add(new BackupRestoreIssue(item.Field, item.Index, "Backup_Reason_NotApplied"));
                            continue;
                        }
                        if (result.Outcome == SettingsWriteOutcome.Denied)
                        {
                            issues.Add(new BackupRestoreIssue(item.Field, item.Index, "Backup_Reason_Denied"));
                            continue;
                        }

                        issues.Add(new BackupRestoreIssue(item.Field, item.Index, BackupOutcomeReasonKey(result.Outcome)));
                        AddStoppedBackupIssues(issues, writes, i + 1);
                        stopped = true;
                        break;
                    }

                    if (item.Kind is BackupRestoreKind.DeferredForceEnabled
                        or BackupRestoreKind.DeferredPinMode
                        or BackupRestoreKind.DeferredResetCenterOnZ0)
                    {
                        FFBeast.Core.Session.FFBeastSession.DeferredUiResult deferred;
                        if (item.Kind == BackupRestoreKind.DeferredPinMode)
                        {
                            deferred = await Task.Run(() => session.TryBeginDeferredPinMode(item.Index, item.TargetValue, generation));
                        }
                        else
                        {
                            DeferredScenario scenario = item.Kind == BackupRestoreKind.DeferredForceEnabled
                                ? DeferredScenario.ForceEnabled
                                : DeferredScenario.ResetCenterOnZ0;
                            long desired = item.Kind == BackupRestoreKind.DeferredResetCenterOnZ0
                                ? (item.TargetValue == 7 ? 1L : 0L)
                                : item.TargetValue;
                            deferred = await Task.Run(() => session.TryBeginDeferred(scenario, desired, generation));
                        }

                        if (deferred.Ok)
                        {
                            issues.Add(new BackupRestoreIssue(item.Field, item.Index, "Backup_Reason_Deferred"));
                            continue;
                        }

                        if (deferred.Stage is "disconnected" or "generation" or "busy" or "write")
                        {
                            issues.Add(new BackupRestoreIssue(item.Field, item.Index, deferred.Stage switch
                            {
                                "disconnected" => "Backup_Reason_Disconnected",
                                "generation" => "Backup_Reason_DeviceChanged",
                                "busy" => "Backup_Reason_Busy",
                                _ => "Backup_Reason_Failed",
                            }));
                            AddStoppedBackupIssues(issues, writes, i + 1);
                            stopped = true;
                            break;
                        }

                        issues.Add(new BackupRestoreIssue(item.Field, item.Index, deferred.Stage switch
                        {
                            "value" => "Backup_Reason_InvalidValue",
                            "license" or "applied" => "Backup_Reason_PinModeUnavailable",
                            _ => "Backup_Reason_Unavailable",
                        }));
                        continue;
                    }
                }
            }
            catch (Exception ex)
            {
                Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgBackupRestoreFailed", DateTimeOffset.Now, ex.GetType().Name);
                if (writes.Count > 0)
                {
                    int at = Math.Min(loopIndex, writes.Count - 1);
                    issues.Add(new BackupRestoreIssue(writes[at].Field, writes[at].Index, "Backup_Reason_Failed"));
                    AddStoppedBackupIssues(issues, writes, at + 1);
                }
                stopped = true;
            }

            BackupBeforeFinalVerifyHook?.Invoke();
            if (IsResultFromReplacedGeneration(generation))
            {
                Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgBackupRestorePartial", DateTimeOffset.Now, 0, plan.TotalCount);
                Backup.ShowRestoreMessage("Page_Backup_Error_StateChanged", "error");
                return;
            }

            int verifiedNoChange = 0;
            SettingsSnapshot? finalSnapshot = _session is not null && IsSameConnectedGeneration(generation)
                ? _session.Snapshot
                : null;
            if (finalSnapshot is not null)
            {
                foreach (BackupRestoreItem item in appliedItems)
                {
                    if (finalSnapshot.GetValue(item.Field, item.Index) != item.TargetValue)
                    {
                        appliedCount--;
                        issues.Add(new BackupRestoreIssue(item.Field, item.Index, "Backup_Reason_ReadbackMismatch"));
                    }
                }
                foreach (BackupRestoreItem item in plan.Items.Where(i => i.Kind == BackupRestoreKind.NoChange))
                {
                    if (finalSnapshot.GetValue(item.Field, item.Index) != item.TargetValue)
                    {
                        issues.Add(new BackupRestoreIssue(item.Field, item.Index, "Backup_Reason_ReadbackMismatch"));
                    }
                    else
                    {
                        verifiedNoChange++;
                    }
                }
            }
            else
            {
                foreach (BackupRestoreItem item in appliedItems)
                {
                    issues.Add(new BackupRestoreIssue(item.Field, item.Index, "Backup_Reason_Disconnected"));
                }
                appliedCount = 0;
                foreach (BackupRestoreItem item in plan.Items.Where(i => i.Kind == BackupRestoreKind.NoChange))
                {
                    issues.Add(new BackupRestoreIssue(item.Field, item.Index, "Backup_Reason_Disconnected"));
                }
                verifiedNoChange = 0;
            }

            int confirmedCount = verifiedNoChange + appliedCount;
            bool fullSuccess = !stopped && issues.Count == 0 && confirmedCount == plan.TotalCount;
            Backup.ShowRestoreResult(fullSuccess, confirmedCount, plan.TotalCount, issues);
            Diagnostics.AddFormattedEntry(
                fullSuccess ? DiagLevel.Info : DiagLevel.Warn,
                fullSuccess ? "Diag_MsgBackupRestored" : "Diag_MsgBackupRestorePartial",
                DateTimeOffset.Now, confirmedCount, plan.TotalCount);
        }
        catch (Exception ex)
        {
            Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgBackupRestoreFailed", DateTimeOffset.Now, ex.GetType().Name);
            Backup.ShowRestoreMessage("Page_Backup_Error_Failed", "error");
        }
        finally
        {
            _backupOperationInProgress = false;
            ShowSnapshot(_session?.Snapshot);
            RefreshSaveState();
            UpdateBackupState();
        }
    }

    private static void AddStoppedBackupIssues(
        List<BackupRestoreIssue> issues, IReadOnlyList<BackupRestoreItem> writes, int startIndex)
    {
        for (int i = startIndex; i < writes.Count; i++)
        {
            issues.Add(new BackupRestoreIssue(writes[i].Field, writes[i].Index, "Backup_Reason_Stopped"));
        }
    }

    private static string BackupOutcomeReasonKey(SettingsWriteOutcome outcome) => outcome switch
    {
        SettingsWriteOutcome.Disconnected => "Backup_Reason_Disconnected",
        SettingsWriteOutcome.DeviceChanged => "Backup_Reason_DeviceChanged",
        SettingsWriteOutcome.LockedOut => "Backup_Reason_LockedOut",
        SettingsWriteOutcome.Busy => "Backup_Reason_Busy",
        SettingsWriteOutcome.StaleSnapshot => "Backup_Reason_StaleSnapshot",
        SettingsWriteOutcome.IncompatibleSnapshot => "Backup_Reason_Incompatible",
        SettingsWriteOutcome.ConfirmationDenied => "Backup_Reason_ConfirmationInvalidated",
        SettingsWriteOutcome.ReadbackMismatch => "Backup_Reason_ReadbackMismatch",
        SettingsWriteOutcome.OtherFieldsChanged or SettingsWriteOutcome.TrialTerminated
            or SettingsWriteOutcome.IoFailed => "Backup_Reason_Failed",
        _ => "Backup_Reason_Failed",
    };

    private string BuildBackupRestoreConfirmMessage(
        string path, DeviceBackup backup, BackupRestorePlan plan, string targetFirmware)
    {
        var lines = new List<string>
        {
            string.Format(CultureInfo.InvariantCulture, Loc["Dialog_BackupRestore_Message"], Path.GetFileName(path)),
            string.Format(CultureInfo.InvariantCulture, Loc["Dialog_BackupRestore_Meta"],
                backup.CreatedAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                backup.DeviceModel, BackupViewModel.FormatFirmwareDisplay(backup.FirmwareVersion)),
            string.Format(CultureInfo.InvariantCulture, Loc["Dialog_BackupRestore_Summary"],
                plan.WriteCount, plan.NoChangeCount, plan.UnavailableCount),
            Loc["Dialog_BackupRestore_Includes"],
        };
        if (plan.PowerLimitWrite is { } powerLimit)
        {
            lines.Add(string.Format(CultureInfo.InvariantCulture, Loc["Dialog_BackupRestore_PowerLimit"],
                powerLimit.CurrentValue ?? 0, powerLimit.TargetValue));
        }
        if (plan.HasBrakingPwmTransition)
        {
            lines.Add(Loc["Dialog_BackupRestore_BrakingPwm"]);
        }
        if (!string.Equals(backup.FirmwareVersion, targetFirmware, StringComparison.Ordinal))
        {
            lines.Add(Loc["Dialog_BackupRestore_FirmwareDiff"]);
        }
        return string.Join("\n", lines);
    }

    private string? PickBackupOpenFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc["Page_Backup_PickFile"],
            Filter = Loc["Dialog_Backup_FileFilter"],
        };
        HasNativeFileDialogOpen = true;
        try
        {
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }
        finally
        {
            HasNativeFileDialogOpen = false;
        }
    }

    private string? PickBackupSaveFile(string suggestedName)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc["Page_Backup_CreateTitle"],
            Filter = Loc["Dialog_Backup_FileFilter"],
            FileName = suggestedName,
            OverwritePrompt = true,
        };
        HasNativeFileDialogOpen = true;
        try
        {
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }
        finally
        {
            HasNativeFileDialogOpen = false;
        }
    }

    // ---- E9 preset application + quick select (stage 3) ----

    public bool CanApplyPreset
        => !IsEditorLocked && !Presets.StoreLoadFailed && Presets.HasSelection
            && _session is not null && _session.State == SessionConnectionState.Connected
            && _session.Snapshot is not null
            && Presets.CurrentPreflight is { CanApply: true } preflight
            && preflight.WriteOperations.Count > 0;

    [RelayCommand(CanExecute = nameof(CanApplyPreset), AllowConcurrentExecutions = true)]
    private Task ApplyPresetAsync()
    {
        DevicePreset? preset = Presets.SelectedItem?.Preset;
        return preset is null ? Task.CompletedTask : ApplyPresetFlowAsync(preset);
    }

    partial void OnQuickPresetEnabledChanged(bool value)
    {
        if (SelectQuickPresetCommand is { } command)
        {
            RunOnUiThread(command.NotifyCanExecuteChanged);
        }
    }

    private bool CanSelectQuickPreset() => QuickPresetEnabled;

    /// <summary>Main-page quick preset row command (E3). It only forwards a
    /// genuine user selection to the existing apply flow; enabled state follows
    /// the same QuickPresetEnabled flag as the former ComboBox.</summary>
    [RelayCommand(CanExecute = nameof(CanSelectQuickPreset))]
    private void SelectQuickPreset(PresetListItemViewModel? item)
    {
        if (!QuickPresetEnabled || item is null)
        {
            return;
        }

        HandleQuickPresetSelection(item);
    }

    /// <summary>User picked a preset in the Main-page quick selector. Choosing
    /// alone never writes — the shared apply flow (flush → preflight → D04 →
    /// session) decides, and a cancel/block restores the computed current display
    /// via <see cref="RefreshQuickPresetState"/>.</summary>
    public void HandleQuickPresetSelection(PresetListItemViewModel item)
    {
        if (_quickSelectionGuard || item.IsSentinel || item.Id == Guid.Empty)
        {
            return;
        }
        if (HasConflictingOperation)
        {
            if (!IsEditorLocked)
            {
                ShowConflictWaitNotification();
            }
            RefreshQuickPresetState();
            return;
        }

        if (QuickSelectedPreset is not null && item.Id == QuickSelectedPreset.Id)
        {
            return; // already the matching preset
        }

        _ = ApplyPresetFlowAsync(item.Preset);
    }

    /// <summary>E18.3: automatic application entry for one watcher launch
    /// edge, marshaled to the UI thread by the owner (App). Re-validates
    /// every skip condition against current state before touching the
    /// device — a skip is final for the episode (no queue, delay, retry or
    /// rollback, and no deferred flush of pending user edits). Power Limit
    /// is always excluded here (consent lands in E18.4); outcomes are
    /// journaled through the same keys the manual flow uses. Runs entirely
    /// on the UI thread; the shared flow claims the operation before its
    /// first await, so manual competition cannot interleave.</summary>
    /// <summary>E21.1 D-04: fail-closed auto-apply block checks. Native file
    /// dialogs are flagged directly; the host-provided dialog provider is
    /// mandatory (a missing or throwing provider counts as blocked). Also
    /// returns true when the session has staged deferred changes pending Save.
    /// Manual preset application is not affected.</summary>
    private bool HasAutoApplyBlock(out string reasonKey)
    {
        if (IsAutoApplyBlockedByDialog())
        {
            reasonKey = "Diag_MsgAutoApplySkippedDialog";
            return true;
        }

        if (Games.HasActiveInlineEdit)
        {
            reasonKey = "Diag_MsgAutoApplySkippedGameEditing";
            return true;
        }

        if (_session?.HasPendingDeferred == true)
        {
            reasonKey = "Diag_MsgAutoApplySkippedDeferred";
            return true;
        }

        reasonKey = string.Empty;
        return false;
    }

    private bool IsAutoApplyBlockedByDialog()
    {
        if (HasNativeFileDialogOpen)
        {
            return true;
        }

        if (HasBlockingDialogProvider is not { } provider)
        {
            return true; // fail-closed: host did not expose the dialog check
        }

        try
        {
            return provider();
        }
        catch
        {
            return true; // fail-closed: a broken dialog check never allows writes
        }
    }

    internal async Task HandleGameLaunchEdgeAsync(Guid gameId, Guid? presetIdAtEdge, bool ambiguous)
    {
        GameListItemViewModel? game = Games.Items.FirstOrDefault(i => i.Id == gameId);
        string gameName = game?.Name ?? gameId.ToString();
        try
        {
            if (!Settings.AutoApplyProfiles)
            {
                JournalAutoApplySkip("Diag_MsgAutoApplySkippedDisabled", gameName);
                return;
            }

            if (ambiguous)
            {
                JournalAutoApplySkip("Diag_MsgAutoApplySkippedAmbiguous", gameName);
                return;
            }

            if (game is null || game.PresetId != presetIdAtEdge || presetIdAtEdge is null)
            {
                // Removed game, or the binding changed since the edge was
                // captured: never apply a stale preset.
                JournalAutoApplySkip("Diag_MsgAutoApplySkippedStaleBinding", gameName);
                return;
            }

            if (!game.IsRunning)
            {
                JournalAutoApplySkip("Diag_MsgAutoApplySkippedGameEnded", gameName);
                return;
            }

            // E18.5 (owner clarification): any other running registered game
            // blocks auto-apply regardless of whether that game has a preset
            // binding — never switch/create a preset while another game runs.
            if (Games.Items.Any(i => i.Id != gameId && i.IsRunning))
            {
                JournalAutoApplySkip("Diag_MsgAutoApplySkippedAnotherRunning", gameName);
                return;
            }

            if (Presets.StoreLoadFailed)
            {
                JournalAutoApplySkip("Diag_MsgAutoApplySkippedStoreLoadFailed", gameName);
                return;
            }

            DevicePreset? preset = Presets.Items.FirstOrDefault(i => i.Id == presetIdAtEdge.Value)?.Preset;
            if (preset is null)
            {
                JournalAutoApplySkip("Diag_MsgAutoApplySkippedPresetMissing", gameName);
                return;
            }

            // Lockout before the connection check: a terminal write failure
            // also drops the connection, and the lockout is the accurate
            // (and persistent) reason for this episode's skip.
            if (_writeLockoutLatched)
            {
                JournalAutoApplySkip("Diag_MsgAutoApplySkippedLockout", gameName);
                return;
            }

            if (_session is null || _session.State != SessionConnectionState.Connected || _session.Snapshot is null)
            {
                JournalAutoApplySkip("Diag_MsgAutoApplySkippedDisconnected", gameName);
                return;
            }

            if (HasActiveOperation)
            {
                JournalAutoApplySkip("Diag_MsgAutoApplySkippedBusy", gameName);
                return;
            }

            if (_pendingEdits.Count > 0 || _inFlightEdits.Count > 0)
            {
                JournalAutoApplySkip("Diag_MsgAutoApplySkippedPendingEdits", gameName);
                return;
            }

            // E21.1 D-04 (E19 audit): never auto-apply while a modal/native
            // dialog is open (fail-closed if the host check is unavailable) or
            // while deferred edits are still staged/pending Save.
            if (HasAutoApplyBlock(out string blockReason))
            {
                JournalAutoApplySkip(blockReason, gameName);
                return;
            }

            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgAutoApplyStarted", DateTimeOffset.Now, gameName);
            await ApplyPresetFlowAsync(preset, automatic: true, gameIdForConsent: game.Id);
        }
        catch (Exception ex)
        {
            // The manual flow intentionally has no catch around its write
            // (Core maps failures to outcomes); the unattended auto path
            // must never fault silently into a fire-and-forget task.
            Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgAutoApplyFailed", DateTimeOffset.Now, ex.Message);
        }
    }

    private void JournalAutoApplySkip(string key, string gameName)
        => Diagnostics.AddFormattedEntry(DiagLevel.Warn, key, DateTimeOffset.Now, gameName);

    /// <summary>E18.5: raised once after a fully successful automatic preset
    /// application that verified at least one changed parameter. Window/tray
    /// state and the actual notification are handled by App. A subscriber
    /// failure never affects the already-finished hardware result.</summary>
    internal event Action<AutoPresetAppliedInfo>? AutoPresetApplied;

    private void RaiseAutoPresetApplied(AutoPresetAppliedInfo info)
    {
        try
        {
            AutoPresetApplied?.Invoke(info);
        }
        catch (Exception ex)
        {
            Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgAutoApplyNotificationFailed", DateTimeOffset.Now, ex.Message);
        }
    }

    /// <summary>Recomputes quick-selector availability and its displayed item from the
    /// confirmed snapshot (first matching preset in library order, else neutral).
    /// The E3 list is a regular ItemsControl with no own selection state; the
    /// factual item is still pushed on forced refreshes for the VM contract and
    /// existing regression tests (QuickDisplayRevision).</summary>
    private void RefreshQuickPresetState(bool forcePush = true)
    {
        bool connected = _session is not null
            && _session.State == SessionConnectionState.Connected
            && _session.Snapshot is not null;
        bool enabled = connected && !IsEditorLocked
            && !Presets.StoreLoadFailed && Presets.Items.Count > 0;
        if (QuickPresetEnabled != enabled)
        {
            QuickPresetEnabled = enabled;
        }

        PresetListItemViewModel target = connected
            ? Presets.FindCurrentMatch() ?? Presets.CustomItem
            : Presets.CustomItem;
        bool targetChanged = !ReferenceEquals(QuickSelectedPreset, target);
        if (forcePush || targetChanged)
        {
            _quickSelectionGuard = true;
            try
            {
                if (targetChanged)
                {
                    QuickSelectedPreset = target;
                }

                if (forcePush)
                {
                    if (!targetChanged)
                    {
                        QuickSelectedPreset = target;
                    }
                    // E9-fix2: push even when the reference is unchanged so the
                    // control reverts from a cancelled candidate selection.
                    OnPropertyChanged(nameof(QuickSelectedPreset));
                    QuickDisplayRevision++;
                }
            }
            finally
            {
                _quickSelectionGuard = false;
            }
        }

        // Preset-operation finally blocks clear their flag and refresh here
        // without going through RefreshSaveState; report the edge so a close
        // rejected during the operation is acknowledged when it ends.
        ReportActiveOperationChanged();
    }

    // E9 U7: blocked-preflight reporting shared by the initial evaluation
    // and the post-confirmation re-check; Power Limit handling untouched.
    private void ReportPreflightBlocked(PresetPreflightResult preflight)
    {
        string blockedLabels = string.Join(", ", preflight.Fields
            .Where(f => f.Kind == PresetFieldKind.Blocked)
            .Select(f => Presets.Rows.First(r => r.Field == f.Field).LabelText));
        Presets.SetStatus("Page_Presets_Blocked", "error", blockedLabels);
        Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgPresetPreflightDenied", DateTimeOffset.Now, blockedLabels);
    }

    /// <summary>Shared preset application flow for the presets page and the Main-page
    /// quick selector: flush queued edits → preflight → D04 confirmation →
    /// session group write → per-field journal + honest partial reporting →
    /// re-apply the actual device snapshot everywhere. No Save is sent.
    /// E18.3 auto mode (<paramref name="automatic"/>): no flush (the entry
    /// precheck rejects pending edits instead), no D04, no Power Limit
    /// dialog — Power Limit is always excluded until consent lands in E18.4.
    /// Admission, generation re-validation, the channel gate and the writer
    /// protections are unchanged.</summary>
    private async Task ApplyPresetFlowAsync(
        DevicePreset preset,
        bool automatic = false,
        Guid? gameIdForConsent = null)
    {
        if (_session is null)
        {
            return;
        }
        if (HasConflictingOperation)
        {
            if (!automatic && !IsEditorLocked)
            {
                ShowConflictWaitNotification();
            }
            return;
        }

        // E6: no dialog or write attempt while the lockout mirror is active.
        if (_writeLockoutLatched)
        {
            SetSaveStatus(Loc["Footer_WriteLockout"], "error");
            return;
        }

        // E21.1 D-04: defense in depth for every automatic entry point — a
        // blocked auto-apply never writes, flushes, queues or retries.
        if (automatic && HasAutoApplyBlock(out string autoBlockReason))
        {
            Diagnostics.AddFormattedEntry(DiagLevel.Warn, autoBlockReason, DateTimeOffset.Now, preset.Name);
            return;
        }

        if (_session.State != SessionConnectionState.Connected)
        {
            return;
        }
        Guid generation = _session.CurrentGeneration;
        if (generation == Guid.Empty)
        {
            return;
        }

        // E9 D1: claim the operation before the flush await (CreatePreset
        // precedent), so a second apply/quick-select during the flush window
        // is rejected by the entry guard instead of starting a concurrent
        // flow. No NotifyPresetCommands here: command buttons re-evaluate on
        // the next refresh/notifications as before, and the entry guards
        // reject re-entry regardless. Reset in the outer finally below.
        _presetOperationInProgress = true;
        try
        {
            if (!automatic && !await FlushPendingEditsAsync(generation))
            {
                if (IsSameConnectedGeneration(generation))
                {
                    Presets.SetStatus("Page_Presets_Error_FlushFailed", "error");
                    Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgPresetFlushFailed", DateTimeOffset.Now);
                }
                return;
            }
            if (!IsSameConnectedGeneration(generation) || _writeLockoutLatched)
            {
                return;
            }

            PresetPreflightResult? preflight = _session.EvaluatePreset(preset);
            if (preflight is null)
            {
                return; // disconnected between flush and evaluation
            }

            if (!preflight.CanApply)
            {
                ReportPreflightBlocked(preflight);
                return;
            }

            if (preflight.WriteOperations.Count == 0)
            {
                Presets.SetStatus("Page_Presets_AlreadyMatches", "ok");
                Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgPresetAlreadyMatches", DateTimeOffset.Now);
                return;
            }

            // E9-fix1 minimal D04 (owner-approved): name only; clamp/skip lines are
            // appended below only when those conditions actually occur.
            // E18.3: automatic application never shows a dialog over the game.
            if (!automatic)
            {
                string message = string.Format(CultureInfo.InvariantCulture, Loc["Dialog_PresetApply_Message"], preset.Name);
                if (preflight.MotionRangeClamped)
                {
                    long effectiveMotion = preflight.Fields.Single(f => f.Field == FieldId.MotionRange).EffectiveTarget!.Value;
                    message += "\n" + string.Format(CultureInfo.InvariantCulture, Loc["Dialog_PresetApply_MotionClamped"], effectiveMotion);
                }
                if (preflight.SkippedCount > 0)
                {
                    string skippedLabels = string.Join(", ", preflight.Fields
                        .Where(f => f.Kind == PresetFieldKind.SkipUnavailable)
                        .Select(f => Presets.Rows.First(r => r.Field == f.Field).LabelText));
                    message += "\n" + string.Format(CultureInfo.InvariantCulture, Loc["Dialog_PresetApply_Skipped"], skippedLabels);
                }

                bool confirmed = ShowConfirmDialog(
                    Loc["Dialog_PresetApply_Title"], message,
                    Loc["Dialog_PresetApply_Confirm"], Loc["Common_Cancel"],
                    compact: true);
                if (!confirmed)
                {
                    return;
                }
            }

            // E4: a differing Power Limit gets its own decision after the
            // general D04 consent and before any write — asked on every
            // application, never latched for the session. Esc/close here
            // cancels the whole application without a single packet.
            // E18.4: automatic mode includes Power Limit only when a valid
            // consent exists for this exact game/preset/value right now;
            // otherwise it is excluded (and no dialog is shown). Manual mode
            // keeps its interactive decision.
            bool includePowerLimit;
            bool powerLimitDecided;
            if (automatic)
            {
                includePowerLimit = HasValidPowerLimitConsent(gameIdForConsent, preset);
                powerLimitDecided = true;
            }
            else
            {
                includePowerLimit = true;
                powerLimitDecided = false;
            }

            PresetFieldDecision powerLimitDecision = preflight.Fields.Single(f => f.Field == FieldId.PowerLimit);
            if (!automatic && powerLimitDecision.Kind == PresetFieldKind.Write)
            {
                if (!ResolvePowerLimitDecision(powerLimitDecision, out includePowerLimit))
                {
                    return;
                }

                powerLimitDecided = true;
            }

            // E4 re-validation: the connection/snapshot may have moved while
            // the dialogs were open. A PowerLimit that only became a write in
            // the meantime (NoChange at the first evaluation) must never be
            // written without its own decision; a changed connection stops
            // here (Core generation binding remains the backstop).
            if (!IsSameConnectedGeneration(generation) || _writeLockoutLatched)
            {
                return;
            }

            PresetPreflightResult? recheck = _session.EvaluatePreset(preset);
            if (recheck is null)
            {
                return;
            }

            preflight = recheck;
            if (!preflight.CanApply)
            {
                ReportPreflightBlocked(preflight);
                return;
            }

            if (automatic)
            {
                // E18.4: re-check consent validity right before the send (a
                // revoked/stale consent must never write Power Limit). This
                // can only keep the earlier decision or tighten it to false.
                includePowerLimit = includePowerLimit
                    && HasValidPowerLimitConsent(gameIdForConsent, preset);
                powerLimitDecided = true;
            }
            else if (!powerLimitDecided)
            {
                PresetFieldDecision recheckPowerLimit = preflight.Fields.Single(f => f.Field == FieldId.PowerLimit);
                if (recheckPowerLimit.Kind == PresetFieldKind.Write)
                {
                    if (!ResolvePowerLimitDecision(recheckPowerLimit, out includePowerLimit))
                    {
                        return;
                    }

                    powerLimitDecided = true;
                }
            }

            // The second (PowerLimit) dialog may also have moved the session:
            // never send the group write to a new connection/generation.
            if (!IsSameConnectedGeneration(generation) || _writeLockoutLatched)
            {
                return;
            }

            // Expected license skips / angle clamp: informational journal only.
            foreach (PresetFieldDecision decision in preflight.Fields.Where(f => f.Kind == PresetFieldKind.SkipUnavailable))
            {
                string label = Presets.Rows.First(r => r.Field == decision.Field).LabelText;
                Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetFieldSkipped", DateTimeOffset.Now,
                    label, decision.EffectiveTarget?.ToString() ?? "—");
            }
            if (preflight.MotionRangeClamped)
            {
                PresetFieldDecision motion = preflight.Fields.Single(f => f.Field == FieldId.MotionRange);
                Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetMotionClamped", DateTimeOffset.Now,
                    motion.StoredTarget?.ToString() ?? "—", motion.EffectiveTarget?.ToString() ?? "—");
            }

            // E18.5: whether Power Limit was excluded from THIS automatic
            // application (no valid consent) — drives the notification line.
            bool autoPowerLimitExcluded = automatic && !includePowerLimit;

            NotifyPresetCommands();
            RefreshSaveState();
            try
            {
                PresetApplyResult result = await Task.Run(() => _session.TryApplyPreset(preset, generation, includePowerLimit));
                if (IsResultFromReplacedGeneration(generation))
                {
                    // Generation changed while the group write was in flight:
                    // never publish the old operation's status/footer over the
                    // new connection (the finally below re-applies the new snapshot).
                    return;
                }

                foreach (SettingsWriteResult write in result.Results)
                {
                    if (write.Outcome == SettingsWriteOutcome.AppliedVerified)
                    {
                        Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgWriteApplied", DateTimeOffset.Now,
                            write.Field.ToString(), write.ExpectedBefore?.ToString() ?? "—", write.TargetValue?.ToString() ?? "—");
                    }
                    else if (write.Outcome == SettingsWriteOutcome.NotAppliedByController)
                    {
                        Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgWriteNotApplied", DateTimeOffset.Now,
                            write.Field.ToString(), write.ExpectedBefore?.ToString() ?? "—", write.TargetValue?.ToString() ?? "—");
                    }
                    else
                    {
                        DiagLevel level = WriteRejectionLevel(write.Outcome);
                        Diagnostics.AddFormattedEntry(level, "Diag_MsgWriteRejected", DateTimeOffset.Now,
                            write.Field.ToString(), write.ExpectedBefore?.ToString() ?? "—", write.TargetValue?.ToString() ?? "—",
                            $"{write.Outcome}: {write.Detail}");
                    }
                }

                // E4: the execution preflight is the truth for the exclusion
                // and for the partial denominator (the pre-dialog evaluation
                // may legitimately differ after re-validation).
                bool powerLimitExcluded = result.Preflight?.Fields.Any(f =>
                    f.Field == FieldId.PowerLimit && f.Kind == PresetFieldKind.ExcludedByUser) == true;

                switch (result.Outcome)
                {
                    case PresetApplyOutcome.Applied:
                        if (powerLimitExcluded)
                        {
                            // Honest completion: everything applied except the
                            // consciously kept Power Limit (not an error; the
                            // preset therefore does not count as active).
                            Presets.SetStatus("Diag_MsgPresetAppliedWithoutPowerLimit", "ok", preset.Name);
                            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetAppliedWithoutPowerLimit", DateTimeOffset.Now, preset.Name);
                        }
                        else
                        {
                            Presets.SetStatus("Diag_MsgPresetApplied", "ok", preset.Name);
                            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetApplied", DateTimeOffset.Now, preset.Name);
                        }

                        SetSaveStatus(string.Empty, "neutral");
                        // E18.5: notify only for a fully successful automatic
                        // application with at least one verified changed parameter.
                        if (automatic
                            && gameIdForConsent is { } notifiedGameId
                            && result.Results.Any(r => r.Outcome == SettingsWriteOutcome.AppliedVerified))
                        {
                            string notifiedGameName = Games.Items.FirstOrDefault(i => i.Id == notifiedGameId)?.Name
                                ?? notifiedGameId.ToString();
                            RaiseAutoPresetApplied(new AutoPresetAppliedInfo(
                                notifiedGameName, preset.Name, autoPowerLimitExcluded));
                        }

                        break;
                    case PresetApplyOutcome.NoChanges:
                        if (powerLimitExcluded)
                        {
                            // Only PowerLimit differed and the user kept it:
                            // nothing was written and that is not a failure.
                            Presets.SetStatus("Page_Presets_PowerLimitKeptOnly", "ok");
                            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetPowerLimitKeptOnly", DateTimeOffset.Now, preset.Name);
                        }
                        else
                        {
                            Presets.SetStatus("Page_Presets_AlreadyMatches", "ok");
                            Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgPresetAlreadyMatches", DateTimeOffset.Now);
                        }

                        break;
                    case PresetApplyOutcome.PartiallyApplied:
                    {
                        int applied = result.Results.Count(r => r.Outcome == SettingsWriteOutcome.AppliedVerified);
                        int total = result.Preflight?.WriteOperations.Count ?? preflight.WriteOperations.Count;
                        Presets.SetStatus("Page_Presets_ApplyPartial", "error", applied, total);
                        Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgPresetPartial", DateTimeOffset.Now, preset.Name, applied, total);
                        // Application error, not a save error: no flash Save was sent.
                        SetSaveStatus(Loc["Footer_PresetApplyFailed"], "error");
                        break;
                    }
                    default:
                        Presets.SetStatus("Page_Presets_ApplyFailed", "error");
                        Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgPresetApplyFailed", DateTimeOffset.Now,
                            preset.Name, result.Outcome.ToString());
                        SetSaveStatus(Loc["Footer_PresetApplyFailed"], "error");
                        break;
                }
            }
            finally
            {
                _presetOperationInProgress = false;
                NotifyPresetCommands();
                ShowSnapshot(_session.Snapshot);
            }
        }
        finally
        {
            _presetOperationInProgress = false;
            RefreshQuickPresetState();
            NotifyPresetCommands();
        }
    }

    public bool CanResetCenter => !IsEditorLocked
        && _session?.State == SessionConnectionState.Connected;

    /// <summary>Existing button/tray path: keeps the pre-E16.1 behavior (no
    /// telemetry/stationarity/controller-hold admission); conflicting hardware/
    /// preset operations block it (E21.2-B D-05), while an in-flight field write
    /// is awaited in the existing slot before the send.</summary>
    [RelayCommand(CanExecute = nameof(CanResetCenter), AllowConcurrentExecutions = true)]
    private async Task ResetCenterAsync()
    {
        if (_session is null || _writeLockoutLatched
            || _session.State != SessionConnectionState.Connected)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }

        Guid generation = _session.CurrentGeneration;
        // Legacy button/tray: no new admission/telemetry re-check (owner decision),
        // but still cancel an active controller hold before this actual send (A3).
        GenericCommandResult result = await SendCenterWithSlotAsync(
            generation, ownHoldEpoch: null, revalidateTelemetry: false, waitForInFlightEdit: true);
        if (IsResultFromReplacedGeneration(generation))
        {
            // The click must not be silently ignored: journal the refused send,
            // but never paint a stale error footer over the new generation.
            DiagLevel replacedLevel = result.Outcome is GenericCommandOutcome.Busy or GenericCommandOutcome.Denied
                ? DiagLevel.Warn
                : DiagLevel.Error;
            Diagnostics.AddFormattedEntry(replacedLevel, "Diag_MsgCommandFailed", DateTimeOffset.Now,
                "ResetCenter", $"{result.Outcome}: {result.Detail}");
            return;
        }
        if (result.Outcome == GenericCommandOutcome.Sent)
        {
            // Journal only (owner decision): a successful centering must not
            // leave a message in the footer status area. Errors still show.
            Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgCenterSent", DateTimeOffset.Now);
        }
        else
        {
            DiagLevel level = result.Outcome is GenericCommandOutcome.Busy or GenericCommandOutcome.Denied ? DiagLevel.Warn : DiagLevel.Error;
            Diagnostics.AddFormattedEntry(level, "Diag_MsgCommandFailed", DateTimeOffset.Now, "ResetCenter", $"{result.Outcome}: {result.Detail}");
            if (!_writeLockoutLatched)
            {
                SetSaveStatus(Loc["Footer_SaveFailed"], "error");
            }
        }
    }

    /// <summary>E16.1-fix2: common admitted-send path for keyboard/controller.
    /// Captures one generation at admission, re-checks telemetry freshness,
    /// stationarity and generation ownership close to the physical send, and
    /// never substitutes a freshly read generation. Marshals to the UI thread;
    /// the background re-check touches no WPF. No queue/retry.</summary>
    public Task<GenericCommandResult> ExecuteAdmittedCenterAsync()
    {
        if (Application.Current?.Dispatcher is null && !IsOnUiThread)
        {
            // No UI dispatcher available: fail closed instead of touching WPF
            // from a background thread.
            return Task.FromResult(new GenericCommandResult(GenericCommandOutcome.Denied, 0x04, "UI dispatcher unavailable"));
        }

        return RunOnUiAsync(ExecuteAdmittedCenterCoreAsync);
    }

    private async Task<GenericCommandResult> ExecuteAdmittedCenterCoreAsync()
    {
        try
        {
            if (!TryAdmitCenter(out string? reason, out Guid generation))
            {
                LogAdmissionFailure(reason);
                return new GenericCommandResult(GenericCommandOutcome.Denied, 0x04, reason ?? "admission refused");
            }

            GenericCommandResult result = await SendCenterWithSlotAsync(generation, ownHoldEpoch: null, revalidateTelemetry: true);
            LogCenterResult(result);
            return result;
        }
        catch (Exception ex)
        {
            Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgCommandFailed", DateTimeOffset.Now, "ResetCenter", $"admitted center failed: {ex.Message}");
            return new GenericCommandResult(GenericCommandOutcome.IoFailed, 0x04, ex.Message);
        }
    }

    /// <summary>Hold-scoped variant used by the controller hold expiry. It never
    /// cancels the hold it is sending for and aborts if the hold was reset/replaced.</summary>
    private async Task<GenericCommandResult> ExecuteAdmittedCenterForHoldAsync(long holdEpoch)
    {
        try
        {
            if (!IsCurrentHold(holdEpoch) || !IsHoldGenerationCurrent())
            {
                return new GenericCommandResult(GenericCommandOutcome.Denied, 0x04, "hold no longer active");
            }

            if (!TryAdmitCenter(out string? reason, out Guid generation))
            {
                LogAdmissionFailure(reason);
                return new GenericCommandResult(GenericCommandOutcome.Denied, 0x04, reason ?? "admission refused");
            }

            GenericCommandResult result = await SendCenterWithSlotAsync(generation, ownHoldEpoch: holdEpoch, revalidateTelemetry: true);
            LogCenterResult(result);
            return result;
        }
        catch (Exception ex)
        {
            Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgCommandFailed", DateTimeOffset.Now, "ResetCenter", $"hold center failed: {ex.Message}");
            return new GenericCommandResult(GenericCommandOutcome.IoFailed, 0x04, ex.Message);
        }
    }

    private void LogAdmissionFailure(string? reason)
    {
        Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgCommandFailed", DateTimeOffset.Now, "ResetCenter", $"admission: {reason}");
    }

    private void LogCenterResult(GenericCommandResult result)
    {
        if (result.Outcome == GenericCommandOutcome.Sent)
        {
            Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgCenterSent", DateTimeOffset.Now);
        }
        else
        {
            DiagLevel level = result.Outcome is GenericCommandOutcome.Busy or GenericCommandOutcome.Denied ? DiagLevel.Warn : DiagLevel.Error;
            Diagnostics.AddFormattedEntry(level, "Diag_MsgCommandFailed", DateTimeOffset.Now, "ResetCenter", $"{result.Outcome}: {result.Detail}");
        }
    }

    private bool TryAdmitCenter(out string? reason, out Guid generation)
    {
        generation = Guid.Empty;
        if (_session is null || _session.State != SessionConnectionState.Connected)
        {
            reason = "NotConnected";
            return false;
        }
        if (_centerInProgress)
        {
            reason = "Busy";
            return false;
        }
        if (_writeLockoutLatched)
        {
            reason = "LockedOut";
            return false;
        }
        if (HasActiveOperation)
        {
            reason = "OperationInProgress";
            return false;
        }
        if (HasBlockingDialogProvider?.Invoke() == true)
        {
            reason = "ModalDialog";
            return false;
        }

        // One generation for both admission and send: capture it once and use
        // this same value in the pre-send re-check and in TryResetCenter.
        // Never re-read _session.CurrentGeneration after a successful admission.
        generation = _session.CurrentGeneration;
        long now = CenterNow;
        if (!_centerState.TryEvaluate(
                generation,
                now,
                TimeSpan.FromMilliseconds(CenterTelemetryFreshnessMs),
                TimeSpan.FromMilliseconds(CenterStationarityMs),
                out CenterTelemetryFailure failure))
        {
            reason = failure.ToString();
            generation = Guid.Empty;
            return false;
        }

        reason = null;
        return true;
    }

    /// <summary>Thread-safe pre-send re-check using the captured generation:
    /// telemetry ownership (state generation == admitted generation), freshness
    /// and stationarity, as close as possible to the physical send. Runs off the
    /// UI thread and touches no WPF. Full check→send atomicity is not claimed;
    /// the session separately revalidates the channel generation under its lock.</summary>
    private bool TryRevalidateCenterForSend(Guid generation, out string? reason)
    {
        if (_centerState.Generation != generation)
        {
            reason = "GenerationChanged";
            return false;
        }

        if (!_centerState.TryEvaluate(
                generation,
                CenterNow,
                TimeSpan.FromMilliseconds(CenterTelemetryFreshnessMs),
                TimeSpan.FromMilliseconds(CenterStationarityMs),
                out CenterTelemetryFailure failure))
        {
            reason = failure.ToString();
            return false;
        }

        reason = null;
        return true;
    }

    private async Task<GenericCommandResult> SendCenterWithSlotAsync(
        Guid generation, long? ownHoldEpoch, bool revalidateTelemetry, bool waitForInFlightEdit = false)
    {
        if (_session is null)
        {
            return new GenericCommandResult(GenericCommandOutcome.Denied, 0x04, "not connected");
        }
        if (_centerInProgress)
        {
            return new GenericCommandResult(GenericCommandOutcome.Busy, 0x04, "center already in progress");
        }

        if (ownHoldEpoch is long holdEpoch)
        {
            // Controller-hold send: never cancel a newer/replaced hold, and
            // never send with a generation captured before the hold began.
            if (!IsCurrentHold(holdEpoch) || !IsHoldGenerationCurrent())
            {
                return new GenericCommandResult(GenericCommandOutcome.Denied, 0x04, "hold no longer active");
            }
        }
        else
        {
            // External source (legacy button/tray or keyboard): cancel the active
            // controller hold before the actual send. The button/tray itself is
            // not blocked by the hold (CanResetCenter does not consider it).
            CancelCenterHoldForExternalSend();
        }

        FFBeastSession session = _session;
        _centerInProgress = true;
        try
        {
            if (waitForInFlightEdit
                && (!await WaitForInFlightEditAsync(generation, timeoutJournalLabel: null)
                    || !IsSameConnectedGeneration(generation)
                    || _writeLockoutLatched
                    || HasOtherConflictingOperation(ignoreCenter: true)))
            {
                return new GenericCommandResult(GenericCommandOutcome.Denied, 0x04,
                    "in-flight edit wait/connection check failed before Reset Center");
            }

            return await Task.Run(async () =>
            {
                // Background thread: no WPF/UI access. Re-check telemetry
                // ownership/freshness/stationarity for the captured generation
                // and (for hold sends) the hold epoch as close as possible to
                // the physical send. The final check→send window is not closed
                // here; the session revalidates the channel generation under its
                // own lock, and full atomicity is not claimed.
                if (ownHoldEpoch is long holdEpoch && (!IsCurrentHold(holdEpoch) || !IsHoldGenerationCurrent()))
                {
                    return new GenericCommandResult(GenericCommandOutcome.Denied, 0x04, "hold no longer active");
                }

                if (CenterBeforeSendTestHook is { } hook)
                {
                    try
                    {
                        await hook();
                    }
                    catch
                    {
                        return new GenericCommandResult(GenericCommandOutcome.Denied, 0x04, "pre-send hook failed");
                    }
                }

                if (revalidateTelemetry && !TryRevalidateCenterForSend(generation, out string? reason))
                {
                    return new GenericCommandResult(GenericCommandOutcome.Denied, 0x04, $"send re-check: {reason}");
                }

                if (ownHoldEpoch is long heldEpoch && (!IsCurrentHold(heldEpoch) || !IsHoldGenerationCurrent()))
                {
                    return new GenericCommandResult(GenericCommandOutcome.Denied, 0x04, "hold no longer active");
                }

                return session.TryResetCenter(generation);
            });
        }
        finally
        {
            _centerInProgress = false;
            RefreshSaveState();
        }
    }

    /// <summary>Controller button hold: input state only, never _centerInProgress.
    /// The 2 s hold is monitored with the O(1) state; any significant change,
    /// telemetry gap, generation change or disconnect cancels until release.
    /// Completion is bound to a hold epoch, so an old expiry cannot change a
    /// new/released hold state. The slot is acquired only at the 2 s send.</summary>
    public void BeginCenterHold()
    {
        if (Application.Current?.Dispatcher is null && !IsOnUiThread)
        {
            return; // fail closed: no UI dispatcher, never create a timer off-thread
        }
        if (!IsOnUiThread)
        {
            RunOnUi(() => BeginCenterHoldCore());
            return;
        }
        BeginCenterHoldCore();
    }

    public void ReleaseCenterHold()
    {
        if (Application.Current?.Dispatcher is null && !IsOnUiThread)
        {
            return;
        }
        if (!IsOnUiThread)
        {
            RunOnUi(() => ResetCenterHoldState());
            return;
        }
        ResetCenterHoldState();
    }

    private void BeginCenterHoldCore()
    {
        lock (_centerHoldGate)
        {
            if (_centerHoldActive || _centerHoldTriggered)
            {
                return;
            }

            _centerHoldEpoch++;
            _centerHoldActive = true;
            _centerHoldCancelled = false;
            _centerHoldTriggered = false;
            _centerHoldStartMs = CenterNow;
            _centerHoldExpiryInFlight = false;
            _centerHoldGeneration = _session?.CurrentGeneration ?? Guid.Empty;
        }

        _centerHoldTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(CenterHoldPollMs),
        };
        _centerHoldTimer.Tick -= OnCenterHoldTick;
        _centerHoldTimer.Tick += OnCenterHoldTick;
        _centerHoldTimer.Start();
    }

    private void ResetCenterHoldState()
    {
        lock (_centerHoldGate)
        {
            _centerHoldTimer?.Stop();
            _centerHoldEpoch++; // invalidate any in-flight expiry/completion
            _centerHoldActive = false;
            _centerHoldCancelled = false;
            _centerHoldTriggered = false;
            _centerHoldStartMs = 0;
            _centerHoldExpiryInFlight = false;
            _centerHoldGeneration = Guid.Empty;
        }
    }

    private void OnCenterHoldTick(object? sender, EventArgs e)
    {
        long epoch;
        lock (_centerHoldGate)
        {
            if (!_centerHoldActive)
            {
                return;
            }

            epoch = _centerHoldEpoch;
            if (CenterNow - _centerHoldStartMs < CenterHoldDurationMs)
            {
                if (IsCenterHoldInvalidCore(out string? reason))
                {
                    // Keep the hold active/cancelled until release: no auto-retry
                    // while the button is still held.
                    _centerHoldTimer?.Stop();
                    _centerHoldCancelled = true;
                    Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgCommandFailed", DateTimeOffset.Now, "ResetCenter", $"hold cancelled: {reason}");
                }
                return;
            }

            _centerHoldTimer?.Stop();
            if (_centerHoldExpiryInFlight)
            {
                return;
            }
            _centerHoldExpiryInFlight = true;
        }

        _ = ExpireCenterHoldAsync(epoch);
    }

    private bool IsCenterHoldInvalidCore(out string? reason)
    {
        if (_session is null || _session.State != SessionConnectionState.Connected)
        {
            reason = "NotConnected";
            return true;
        }
        if (_centerHoldGeneration == Guid.Empty || _centerHoldGeneration != _session.CurrentGeneration)
        {
            reason = "GenerationChanged";
            return true;
        }
        if (!_centerState.HasTelemetry)
        {
            reason = "NoTelemetry";
            return true;
        }
        if (_centerState.Generation != _session.CurrentGeneration)
        {
            reason = "GenerationChanged";
            return true;
        }

        long now = CenterNow;
        if (now - _centerState.LastTelemetryMs > CenterTelemetryFreshnessMs)
        {
            reason = "StaleTelemetry";
            return true;
        }
        if (_centerState.LastSignificantChangeMs > _centerHoldStartMs)
        {
            reason = "StationarityNotReached";
            return true;
        }

        reason = null;
        return false;
    }

    private bool IsCurrentHold(long epoch)
    {
        lock (_centerHoldGate)
        {
            return _centerHoldActive && _centerHoldEpoch == epoch;
        }
    }

    /// <summary>E16.5: the hold was begun under a specific connection generation;
    /// a reconnect/new generation invalidates it even if a reset/tick is late.</summary>
    private bool IsHoldGenerationCurrent() =>
        _session is not null
        && _centerHoldGeneration != Guid.Empty
        && _centerHoldGeneration == _session.CurrentGeneration;

    private void CancelCenterHoldForExternalSend()
    {
        lock (_centerHoldGate)
        {
            if (!_centerHoldActive)
            {
                return;
            }

            _centerHoldTimer?.Stop();
            _centerHoldEpoch++; // invalidate any in-flight expiry/completion
            _centerHoldActive = false;
            _centerHoldCancelled = true;
            _centerHoldTriggered = false;
            _centerHoldStartMs = 0;
            _centerHoldExpiryInFlight = false;
            _centerHoldGeneration = Guid.Empty;
        }

        Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgCommandFailed", DateTimeOffset.Now, "ResetCenter", "controller hold cancelled by external center send");
    }

    private async Task ExpireCenterHoldAsync(long epoch)
    {
        GenericCommandResult result;
        try
        {
            result = await ExecuteAdmittedCenterForHoldAsync(epoch);
        }
        catch (Exception ex)
        {
            result = new GenericCommandResult(GenericCommandOutcome.IoFailed, 0x04, ex.Message);
            Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgCommandFailed", DateTimeOffset.Now, "ResetCenter", $"hold send failed: {ex.Message}");
        }

        bool current;
        lock (_centerHoldGate)
        {
            current = epoch == _centerHoldEpoch && _centerHoldActive;
            if (current)
            {
                _centerHoldExpiryInFlight = false;
                _centerHoldTimer?.Stop();
                if (result.Outcome == GenericCommandOutcome.Sent)
                {
                    _centerHoldTriggered = true;
                }
                else
                {
                    _centerHoldCancelled = true;
                }
            }
            // If the epoch/active changed (release/re-press/external send),
            // do not touch the new/old hold state at all.
        }
    }

    public bool CanRebootDevice => !IsEditorLocked
        && _session?.State == SessionConnectionState.Connected;

    /// <summary>Reboot (0x01, no Save): owner confirmation first (with an unsaved-changes
    /// warning when dirty), then wait for any in-flight field write, then exactly
    /// one protected generic command.</summary>
    [RelayCommand(CanExecute = nameof(CanRebootDevice), AllowConcurrentExecutions = true)]
    private async Task RebootDeviceAsync()
    {
        if (_session is null || _session.State != SessionConnectionState.Connected
            || _writeLockoutLatched)
        {
            return;
        }
        if (RejectConflictingOperation())
        {
            return;
        }
        string message = HasSessionChanges() ? Loc["Dialog_RebootUnsavedMessage"] : Loc["Dialog_RebootMessage"];
        Guid generation = _session.CurrentGeneration;
        if (generation == Guid.Empty)
        {
            return;
        }
        bool confirmed;
        if (ConfirmationDialogOverride is { } confirmOverride)
        {
            confirmed = confirmOverride(Loc["Footer_Reboot"], message, Loc["Common_Apply"], Loc["Common_Cancel"]);
        }
        else
        {
            var dialog = new Views.ConfirmDialog(Loc["Footer_Reboot"], message, Loc["Common_Apply"], Loc["Common_Cancel"]);
            if (Application.Current?.MainWindow is not null)
            {
                dialog.Owner = Application.Current.MainWindow;
            }
            confirmed = dialog.ShowDialog() == true;
        }
        if (!confirmed)
        {
            return;
        }
        if (_session is null || _session.State != SessionConnectionState.Connected
            || _session.CurrentGeneration != generation || HasConflictingOperation || _writeLockoutLatched)
        {
            Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgCommandFailed", DateTimeOffset.Now,
                "Reboot", "connection/state changed before confirmation recheck");
            return;
        }

        _rebootInProgress = true;
        try
        {
            if (!await WaitForInFlightEditAsync(generation, timeoutJournalLabel: null)
                || !IsSameConnectedGeneration(generation)
                || _writeLockoutLatched
                || HasOtherConflictingOperation(ignoreReboot: true))
            {
                Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgCommandFailed", DateTimeOffset.Now,
                    "Reboot", "in-flight edit wait/connection check failed");
                SetSaveStatus(Loc["Footer_SaveFailed"], "error");
                return;
            }
            GenericCommandResult result = await Task.Run(() => _session.TryReboot(generation));
            if (IsResultFromReplacedGeneration(generation))
            {
                Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgCommandFailed", DateTimeOffset.Now,
                    "Reboot", $"{result.Outcome}: {result.Detail}");
                return;
            }
            if (result.Outcome == GenericCommandOutcome.Sent)
            {
                // Fix6-fix3: ordinary Reboot is not a Save — it must neither
                // initiate nor display saving state. The session has already
                // discarded unsaved (incl. deferred) state for this reboot;
                // RefreshSaveState derives the now-empty footer status.
                Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgRebootSent", DateTimeOffset.Now);
                RefreshSaveState();
            }
            else
            {
                DiagLevel level = result.Outcome is GenericCommandOutcome.Busy or GenericCommandOutcome.Denied ? DiagLevel.Warn : DiagLevel.Error;
                Diagnostics.AddFormattedEntry(level, "Diag_MsgCommandFailed", DateTimeOffset.Now, "Reboot", $"{result.Outcome}: {result.Detail}");
                SetSaveStatus(Loc["Footer_SaveFailed"], "error");
            }
        }
        finally
        {
            _rebootInProgress = false;
            RefreshSaveState();
        }
    }

    /// <summary>Changes made in THIS connection only (baseline diff + attempts +
    /// staged deferred + queued/in-flight edits). Retained for the ordinary
    /// Reboot unsaved-changes warning; it no longer gates Save availability.</summary>
    private bool HasSessionChanges()
    {
        if (_session is null || _session.State != SessionConnectionState.Connected
            || _session.Snapshot is null || _session.BaselineSnapshot is null)
        {
            return false;
        }
        return SettingsDiffer.Diff(_session.BaselineSnapshot, _session.Snapshot).Count > 0
            || _session.HasPendingAttempts
            || _session.HasPendingDeferred
            || _pendingEdits.Count > 0
            || _inFlightEdits.Count > 0;
    }

    /// <summary>True while a hardware operation or preset-library write is actively in
    /// flight. A pending post-Save verification blocks even across the expected
    /// reboot disconnect (it resolves on reconnect or a terminal outcome);
    /// transient hardware flags require a live connection. Unsaved session
    /// changes and write lockout alone do not block close.</summary>
    public bool HasActiveOperation =>
        _presetOperationInProgress || _backupOperationInProgress ||
        _pendingSaveVerification is not null ||
        (_session?.State == SessionConnectionState.Connected &&
         (_saveInProgress || _editInProgress || _centerInProgress || _rebootInProgress ||
          _dfuInProgress || _deferredInProgress));

    public event EventHandler? ActiveOperationChanged;

    private bool _lastHasActiveOperation;

    private void ReportActiveOperationChanged()
    {
        bool active = HasActiveOperation;
        if (active == _lastHasActiveOperation)
        {
            return;
        }

        _lastHasActiveOperation = active;
        ActiveOperationChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>E21.2-B v3 D-05: central reaction to operation-flag edges.
    /// Visual editor/command availability is refreshed only when the durable
    /// visual lock changes; short-operation edges only report active state for
    /// the close guard and resume the coalesced edit pipeline.</summary>
    private void OnOperationStateChanged()
    {
        ReportActiveOperationChanged();
        if (IsEditorLocked != _lastVisualEditorLocked)
        {
            ApplyEditorLock();
            RefreshCommandAvailability();
            NotifyManualCommands();
            Games.NotifyHostOperationStateChanged();
        }
        if (_conflictWaitNotificationText is { } waitText && !HasConflictingOperation)
        {
            _conflictWaitNotificationText = null;
            if (NotificationText == waitText)
            {
                ClearFooterNotification();
            }
        }
        if (_writeLockoutLatched || ProcessWriteLockout.IsLatched)
        {
            // E6: re-observes a lockout deferred while an operation was still
            // in flight (starts the single reconnect cycle once idle).
            ObserveWriteLockout();
        }
        UpdateBackupState();
        ResumePendingEditsIfIdle();
    }

    private void ResumePendingEditsIfIdle()
    {
        if (IsEditPipelineBlocked || _editInProgress || _pendingEdits.Count == 0 || _session is null
            || _session.State != SessionConnectionState.Connected)
        {
            return;
        }
        Guid generation = _session.CurrentGeneration;
        if (generation == Guid.Empty || _editQueueGeneration != generation)
        {
            return;
        }
        if (_editTimer is { IsEnabled: false })
        {
            _editTimer.Start();
        }
    }

    private void NotifyManualCommands()
    {
        SwitchToDfuCommand.NotifyCanExecuteChanged();
        ResetCenterCommand.NotifyCanExecuteChanged();
        RebootDeviceCommand.NotifyCanExecuteChanged();
    }

    private void RefreshCommandAvailability()
    {
        // E21.2-B v3.1 D-05: visual availability follows only the durable UI lock
        // (Save/pending verification, E6 lockout; disconnect is checked by each
        // command's connected/snapshot conditions). Short hardware operations and
        // preset application keep buttons/editors visually stable; their
        // conflicts are enforced by HasConflictingOperation guards.
        bool available = _session is not null
            && _session.State == SessionConnectionState.Connected
            && _session.Snapshot is not null
            && _session.BaselineSnapshot is not null
            && !IsEditorLocked;
        SaveEnabled = available;
        SavePendingCommand.NotifyCanExecuteChanged();
        NotifyPresetCommands();
        UpdateBackupState();
        RefreshQuickPresetState(forcePush: false);
    }

    private void RefreshSaveState()
    {
        // E6: single observation choke point for a latched write lockout
        // (called at every operation completion / snapshot refresh).
        ObserveWriteLockout();
        RefreshCommandAvailability();
        RefreshFooterStatus();
    }

    /// <summary>Footer status derivation (priority: error transient &gt; deferred
    /// staging &gt; unsaved session changes): derived from live session state on
    /// every refresh, so it survives page switches and clears exactly when the
    /// underlying condition ends (saved, cancelled, rebooted or disconnected).
    /// "warn" is a derived kind like "neutral"; "error" and "ok" (Saved)
    /// transients are never overwritten here. E22.2 D22-10: queued edits use this
    /// lightweight path instead of full command/quick-preset refresh churn.</summary>
    private void RefreshFooterStatus()
    {
        if (!_saveInProgress && SaveStatusKind is "neutral" or "warn" && _session is not null)
        {
            if (_session.HasPendingDeferred)
            {
                SetSaveStatus(Loc["Footer_DeferredPending"], "neutral");
            }
            else if (_pendingEdits.Count > 0 || _inFlightEdits.Count > 0 || HasSessionChanges())
            {
                SetSaveStatus(Loc["Footer_UnsavedChanges"], "warn");
            }
            else if (SaveStatusText == Loc["Footer_DeferredPending"]
                || SaveStatusText == Loc["Footer_UnsavedChanges"])
            {
                SetSaveStatus(string.Empty, "neutral");
            }
        }

        ReportActiveOperationChanged();
    }

    [RelayCommand]
    private void SetLanguage(string tag)
    {
        Loc.SetLanguage(tag);
        OnPropertyChanged(nameof(IsRussian));
        OnPropertyChanged(nameof(IsEnglish));
        _saveLanguage(Loc.LanguageTag);
    }

    private static string NormalizePageKey(string? key) => key switch
    {
        "main" => "main",
        "base-settings" => "base-settings",
        "periphery" => "periphery",
        "profiles" => "profiles",
        "pedals" => "pedals",
        "diagnostics" => "diagnostics",
        "settings" => "settings",
        "about" => "about",
        // Legacy keys effects/engineering/presets and anything unknown safely
        // degrade to Home without touching the user profile.
        _ => "main",
    };

    private void SelectPage(string key, bool persist)
    {
        key = NormalizePageKey(key);
        // Q15: the pedals page cannot be selected while it has never been discovered.
        if (key == "pedals" && !IsPedalsEverVisible) key = "main";
        if (!Pages.Any(p => p.Key == key)) key = "main";
        SelectedPageKey = key;
        foreach (NavItemViewModel page in Pages)
        {
            page.IsSelected = page.Key == key;
        }

        OnPropertyChanged(nameof(SelectedPage));
        OnPropertyChanged(nameof(SelectedPageTitle));
        if (persist)
        {
            _saveSelectedPage(key);
        }
    }

    // ---- Session wiring ----

    private void OnSessionStateChanged(object? sender, EventArgs e) =>
        RunOnUiThread(RefreshSessionState);

    // Fix6-fix2: the session raises this (bound to an actually-sent Save/
    // Reboot/DFU command) before the Disconnected state change, so the flag
    // is queued ahead of RefreshSessionState on the UI dispatcher.
    private void OnExpectedDisconnect(object? sender, ExpectedDisconnectEventArgs e)
        => RunOnUiThread(() =>
        {
            _expectedDisconnectKind = e.Kind;
            // E1: the consumed post-Save reboot disconnect is part of the
            // "Saved" proof chain; remember it on the pending verification
            // (the flag itself is journaled/consumed by RefreshSessionState).
            if (e.Kind == ExpectedRestartKind.Save)
            {
                _saveInFlightDisconnectSeen = true;
                if (_pendingSaveVerification is { } pending)
                {
                    pending.ExpectedDisconnectSeen = true;
                }
            }
        });

    private void OnExpectedReconnectTimeout(object? sender, ExpectedDisconnectEventArgs e)
        => RunOnUiThread(() =>
        {
            _expectedDisconnectKind = null;
            // E1: a Save whose expected reboot/return never completed ends
            // terminally here — no pending confirmation survives a timeout,
            // so a late reconnect can never show "Saved" retroactively and
            // the UI never stays in "Saving..." forever. No retry is sent.
            if (e.Kind == ExpectedRestartKind.Save)
            {
                if (_pendingSaveVerification is not null)
                {
                    _pendingSaveVerification = null;
                    _saveInProgress = false;
                    SetSaveStatus(Loc["Footer_SaveFailed"], "error");
                    SavePendingCommand.NotifyCanExecuteChanged();
                    RefreshSaveState();
                }
                else if (_saveInProgress)
                {
                    // Send still in flight (deadline armed at registration
                    // includes the send itself): the assignment point in
                    // SavePendingAsync terminates the operation from here.
                    _saveInFlightTimedOut = true;
                }
            }

            Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgExpectedReconnectTimeout", DateTimeOffset.Now, e.Kind.ToString());
            Diagnostics.RefreshCounters(_session?.Counters, 0);
        });

    private void OnSessionTelemetryPacket(object? sender, TelemetryPacket packet) =>
        ApplyTelemetry(packet.State, DateTimeOffset.UtcNow, packet.Generation);

    private void RefreshSessionState()
    {
        // E0-fix2: session-state handling drives ShowSnapshot/disconnect
        // clearing below; keep the whole transition on the UI thread (or
        // serialized under the publication gate when none was captured).
        if (TryMarshalToUi(RefreshSessionState))
        {
            return;
        }

        Monitor.Enter(_snapshotPublicationGate);
        try
        {

        if (_session is null)
        {
            return;
        }

        bool connected = _session.State == SessionConnectionState.Connected;
        Guid generation = connected ? _session.CurrentGeneration : Guid.Empty;
        bool generationChanged = connected && _wasConnected && generation != _observedGeneration;
        bool disconnectTransition = _wasConnected && (!connected || generationChanged);
        bool connectTransition = connected && (!_wasConnected || generationChanged);

        if (!connected || generationChanged)
        {
            // A disconnected/new-generation link must not leave old position
            // samples able to prove stationarity; the next connection starts
            // fresh on first telemetry.
            _centerState.Reset();
            ResetCenterHoldState();
            ClearEngineeringConfirmation();
        }

        // E6: observe before the F2 stale-error clear below so a lockout
        // error is never erased by a reconnect.
        ObserveWriteLockout();

        var now = DateTimeOffset.Now;
        if (disconnectTransition)
        {
            // E21.2-B D-18: coalesced Disconnected→Connected callbacks see
            // only the final Connected state, so the disconnect side is
            // processed explicitly from the observed generation transition.
            ClearPendingEdits();
            ClearEngineeringConfirmation();

            // E1: a disconnect that is not the expected post-Save reboot
            // (manual or unexpected, without a consumed Save disconnect)
            // cancels the pending confirmation — a later snapshot must not
            // resolve it into a retroactive "Saved".
            if (_expectedDisconnectKind != ExpectedRestartKind.Save
                && _pendingSaveVerification is { } pendingSave
                && !pendingSave.ExpectedDisconnectSeen)
            {
                _pendingSaveVerification = null;
                _saveInProgress = false;
                // The operation ended without confirmation; do not leave the
                // "Saving..." text hanging over the disconnected/reconnected UI.
                SetSaveStatus(string.Empty, "neutral");
                SavePendingCommand.NotifyCanExecuteChanged();
            }

            if (_expectedDisconnectKind is { } kind)
            {
                _expectedDisconnectKind = null;
                Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgExpectedDisconnect", now, kind.ToString());
            }
            else
            {
                Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgDisconnected", now);
            }

            if (connected)
            {
                // Coalesced generation change: IsDeviceConnected stays true,
                // so clear the old connection's visible surfaces explicitly
                // before the new snapshot is applied below.
                ClearDeviceUiOnDisconnect();
            }
        }

        if (connectTransition)
        {
            _expectedDisconnectKind = null;
            ClearEngineeringConfirmation();
            // E3/F2: a stale error footer from a previous connection must not
            // hang over the new session's actual values. Only the footer is
            // cleared — the journal keeps the error history. An unfinished
            // Save verification (in progress, incl. the expected-reboot
            // return) keeps its status untouched.
            if (SaveStatusKind == "error" && _pendingSaveVerification is null && !_saveInProgress
                && !_writeLockoutLatched)
            {
                SetSaveStatus(string.Empty, "neutral");
            }
            Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgDeviceDetected", now);
            Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgUsbConnected", now);
            Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgSettingsRead", now);
            Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgTelemetryStarted", now);
        }

        _wasConnected = connected;
        _observedGeneration = connected ? generation : Guid.Empty;
        IsDeviceConnected = connected;
        Diagnostics.IsConnected = connected;
        NotifyManualCommands();
        // Always re-apply: on disconnect this clears page values to dashes,
        // cancels queued edits and disables all editors (E8.6 disconnected state).
        ShowSnapshot(_session.Snapshot);

        // E6: the reconnect snapshot is applied (Save verification resolved
        // inside ShowSnapshot); now the one-time verified clear may run.
        TryKickLockoutClear();
        }
        finally
        {
            Monitor.Exit(_snapshotPublicationGate);
        }
    }

    /// <summary>Fix5: the Desired layer shown by all editors = Confirmed overridden
    /// by (in increasing precedence) staged deferred intent, the in-flight write
    /// batch, and queued pending edits. The confirmed snapshot object itself is
    /// never mutated (a clone carries the overrides), so device truth stays
    /// available unchanged for dirty/diff/Save verification.</summary>
    private SettingsSnapshot BuildDesiredSnapshot(SettingsSnapshot confirmed)
    {
        var overrides = new Dictionary<(FieldId Field, int Index), long>();
        if (_session is not null)
        {
            foreach (var kv in _session.GetDeferredDesiredValues())
            {
                overrides[kv.Key] = kv.Value;
            }
        }
        foreach (var kv in _inFlightEdits)
        {
            overrides[kv.Key] = kv.Value;
        }
        foreach (var kv in _pendingEdits)
        {
            overrides[kv.Key] = kv.Value;
        }
        if (overrides.Count == 0)
        {
            return confirmed;
        }
        return new SettingsSnapshot
        {
            SchemaVersion = confirmed.SchemaVersion,
            FirmwareReleaseType = confirmed.FirmwareReleaseType,
            FirmwareMajor = confirmed.FirmwareMajor,
            FirmwareMinor = confirmed.FirmwareMinor,
            FirmwarePatch = confirmed.FirmwarePatch,
            IsRegistered = confirmed.IsRegistered,
            DeviceSerialFingerprint = confirmed.DeviceSerialFingerprint,
            DeviceIdFingerprint = confirmed.DeviceIdFingerprint,
            RawDiagnostics = new Dictionary<string, string>(confirmed.RawDiagnostics, StringComparer.Ordinal),
            Values = confirmed.Values
                .Select(v => overrides.TryGetValue((v.Field, v.Index), out long ov)
                    ? new SettingsSnapshotValue(v.Field, v.Index, ov)
                    : v)
                .ToList(),
        };
    }

    /// <summary>Applies a captured snapshot to the read-only Main page values.</summary>
    public void ShowSnapshot(SettingsSnapshot? snapshot)
    {
        // E0-fix2: every publication gets a monotonic ticket. A caller that
        // does not own the UI dispatcher marshals (never mutates UI-bound
        // collections inline); the ticket makes a queued stale publication
        // lose against any newer publication that already ran.
        long ticket = Interlocked.Increment(ref _snapshotPublicationSequence);
        if (TryMarshalToUi(() => ShowSnapshot(snapshot, ticket)))
        {
            return;
        }

        ShowSnapshot(snapshot, ticket);
    }

    private void ShowSnapshot(SettingsSnapshot? snapshot, long ticket)
    {
        Monitor.Enter(_snapshotPublicationGate);
        try
        {
            if (ticket < Volatile.Read(ref _publishedSnapshotSequence))
            {
                return;
            }

            Volatile.Write(ref _publishedSnapshotSequence, ticket);

        _applyingSnapshot = true;
        try
        {
            Diagnostics.ApplySnapshot(snapshot);
            if (snapshot is null)
            {
                // Disconnect: cancel queued (not yet sent) immediate edits so stale
                // values can never be transmitted after a later reconnect. The
                // session drops its deferred staging on disconnect; a pending
                // post-Save verification survives only the expected Save reboot
                // disconnect (cancelled in RefreshSessionState for any other).
                ClearPendingEdits();
                MotionRangeValue = null;
                HasTotalEffectValue = false;
                HasPowerLimitValue = false;
                Effects.Apply(null);
                Engineering.Apply(null);
                Periphery.Apply(null);
                Presets.ApplySnapshot(null);
                RefreshValueTexts();
                _applyingSnapshot = false;
                RefreshSaveState();
                return;
            }

            // Editors and main-page mirrors show the Desired layer; the confirmed
            // snapshot above remains the untouched device truth (Diagnostics/dirty).
            SettingsSnapshot desired = BuildDesiredSnapshot(snapshot);
            Effects.Apply(desired);
            Engineering.Apply(desired);
            Periphery.Apply(desired, snapshot);
            Presets.ApplySnapshot(snapshot); // compare column = confirmed device truth, never Desired
            Pages.First(p => p.Key == "periphery").IsEnabled = PeripheryAvailability.IsAvailable(snapshot);

            MotionRangeValue = desired.GetValue(FieldId.MotionRange) is { } mr ? mr : null;
            if (desired.GetValue(FieldId.TotalEffectStrength) is { } total)
            {
                TotalEffectValue = total;
                HasTotalEffectValue = true;
            }

            if (desired.GetValue(FieldId.PowerLimit) is { } pl)
            {
                PowerLimitValue = pl;
                HasPowerLimitValue = true;
            }

            DeviceLicenseText = snapshot.IsRegistered ? Loc["Footer_LicensePro"] : Loc["Footer_LicenseLight"];
            DeviceFirmwareText = snapshot.Firmware.ReleaseType == 1
                ? $"RC.{snapshot.Firmware.Major}.{snapshot.Firmware.Minor}.{snapshot.Firmware.Patch}"
                : snapshot.Firmware.ToString();
            OnPropertyChanged(nameof(DeviceStatusText));
            RefreshValueTexts();
            RefreshLiveValues();
            _applyingSnapshot = false;
        }
        finally
        {
            // E9 U10: guaranteed reset even if applying a layer faults. The
            // explicit resets above preserve the original ordering (before
            // RefreshSaveState and before the Save verification below).
            _applyingSnapshot = false;
        }
        TryResolvePendingSaveVerification(snapshot);
        ApplyEditorLock();
        RefreshSaveState();
        }
        finally
        {
            Monitor.Exit(_snapshotPublicationGate);
        }
    }

    // RC-E/E1: "Saved" is earned, never assumed. Only a snapshot from a NEW
    // connection generation after the consumed expected post-Save reboot
    // disconnect can resolve the pending verification, and only when the
    // device identity, the compatibility id AND every expected persisted value
    // match the actual device values. Same-generation snapshots leave the
    // verification pending; a mismatch is a visible save failure.
    private bool TryResolvePendingSaveVerification(SettingsSnapshot? snapshot)
    {
        if (_pendingSaveVerification is not { } pending || _session is null || snapshot is null
            || _session.CurrentGeneration == pending.Generation)
        {
            return false;
        }

        _pendingSaveVerification = null;
        _saveInProgress = false;
        bool fingerprintsOk = pending.SerialFingerprint is { Length: > 0 }
            && string.Equals(pending.SerialFingerprint, snapshot.DeviceSerialFingerprint, StringComparison.Ordinal)
            && string.Equals(pending.DeviceFingerprint, snapshot.DeviceIdFingerprint, StringComparison.Ordinal);
        bool compatibilityOk = string.Equals(pending.CompatibilityId, snapshot.CompatibilityId, StringComparison.Ordinal);
        bool valuesOk = pending.ExpectedDisconnectSeen
            && fingerprintsOk
            && compatibilityOk
            && pending.Expected.All(kv => snapshot.GetValue(kv.Key.Field, kv.Key.Index) == kv.Value);
        if (valuesOk)
        {
            SetSaveStatus(Loc["Footer_Saved"], "ok");
            _savedClearTimer ??= CreateSavedClearTimer();
            _savedClearTimer.Stop();
            _savedClearTimer.Start();
        }
        else
        {
            SetSaveStatus(Loc["Footer_SaveFailed"], "error");
            string detail = !pending.ExpectedDisconnectSeen
                ? "no expected reboot disconnect before reconnect"
                : !fingerprintsOk
                    ? "device identity mismatch after reconnect"
                    : !compatibilityOk
                        ? "compatibility mismatch after reconnect"
                        : "saved values mismatch after reconnect";
            Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgSaveFailed", DateTimeOffset.Now,
                "Unconfirmed", detail);
        }
        return true;
    }

    private DispatcherTimer CreateSavedClearTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(3),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_saveInProgress)
            {
                SetSaveStatus(string.Empty, "neutral");
                RefreshSaveState();
            }
        };
        return timer;
    }

    /// <summary>Records one telemetry sample together with the generation of the
    /// channel that produced it (called from the session reader thread). The
    /// generation is authoritative for the sample: it must not be replaced by
    /// the current generation later (e.g. after a reconnect).</summary>
    public void ApplyTelemetry(DeviceState state, DateTimeOffset timestamp, Guid generation)
    {
        lock (_samplesLock)
        {
            _lastPositionRaw = state.PositionRaw;
            _hasTelemetry = true;
            _centerState.Update(state.PositionRaw, generation, CenterNow);
            var sample = new FfbSample(timestamp, TelemetryMath.TorquePercent(state.TorqueRaw));
            _graphPending.Enqueue(sample);
            _recentFeed.Enqueue(timestamp);
            // Last-enqueued wins (pre-E10 semantics via _samples.Last()): a future
            // timestamp or a backward clock step must not anchor pruning at max-ever
            // and starve later normal samples (re-audit A).
            _newestSampleTimestamp = timestamp;

            while (_graphPending.Count > 0 && timestamp - _graphPending.Peek().Timestamp > GraphWindow)
            {
                _graphPending.Dequeue();
            }

            while (_recentFeed.Count > 0 && timestamp - _recentFeed.Peek() > TimeSpan.FromSeconds(5))
            {
                _recentFeed.Dequeue();
            }
        }
    }

    private bool _isWindowMinimized;

    /// <summary>E10 П-3: true while the main window is minimized (pushed by MainWindow).</summary>
    public void SetWindowMinimized(bool minimized) => _isWindowMinimized = minimized;

    /// <summary>Refreshes live angle/graph from buffered telemetry (UI timer tick, ~30 FPS).
    /// E10 П-3: telemetry keeps being received and the 20 s history keeps being pruned,
    /// but the visual work (snapshot copy, graph/angle sets, counter formatting) runs
    /// only for the visible surface: Main page full, Diagnostics counters only. When the
    /// window is minimized or another page is shown (including the merged Base Settings
    /// tabs) the tick is a prune-only no-op, and the first tick after returning publishes
    /// the then-current buffered state.</summary>
    public void RefreshLiveValues()
    {
        bool mainVisible = !_isWindowMinimized && SelectedPageKey == "main";
        bool diagVisible = !_isWindowMinimized && SelectedPageKey == "diagnostics";

        FfbSample[]? chunk = null;
        double rateHz = 0;
        bool hasSamples;
        short positionRaw = 0;
        lock (_samplesLock)
        {
            hasSamples = _hasTelemetry;
            if (hasSamples)
            {
                positionRaw = _lastPositionRaw;
                DateTimeOffset newest = _newestSampleTimestamp;
                while (_graphPending.Count > 0 && newest - _graphPending.Peek().Timestamp > GraphWindow)
                {
                    _graphPending.Dequeue();
                }

                while (_recentFeed.Count > 0 && newest - _recentFeed.Peek() > TimeSpan.FromSeconds(5))
                {
                    _recentFeed.Dequeue();
                }

                if (mainVisible || diagVisible)
                {
                    rateHz = _recentFeed.Count / 5.0;
                }

                if (hasSamples && mainVisible && _graphPending.Count > 0)
                {
                    // E10 П-2: hand the graph only the samples received since the
                    // previous tick (graph appends them to its own 20 s history)
                    // instead of copying the whole window every tick.
                    chunk = [.. _graphPending];
                    _graphPending.Clear();
                }
            }
        }

        if (!hasSamples)
        {
            if (mainVisible)
            {
                GraphSamples = null;
                AngleText = "—";
                LiveAngleDegrees = 0;
            }

            if (mainVisible || diagVisible)
            {
                Diagnostics.RefreshCounters(_session?.Counters, 0);
            }

            return;
        }

        if (!mainVisible && !diagVisible)
        {
            return;
        }

        Diagnostics.RefreshCounters(_session?.Counters, rateHz);
        if (!mainVisible)
        {
            return;
        }

        if (chunk is { Length: > 0 })
        {
            GraphSamples = chunk;
        }

        double? angle = hasSamples
            ? TelemetryMath.AngleDegrees(positionRaw, MotionRangeValue is { } mr ? (long)mr : null)
            : null;
        if (angle is { } a)
        {
            LiveAngleDegrees = a;
            AngleText = $"{TelemetryMath.RoundWholeDegrees(a)}°";
        }
        else
        {
            LiveAngleDegrees = 0;
            AngleText = "—";
        }
    }

    private void RefreshValueTexts()
    {
        MotionValueText = MotionRangeValue is { } mr ? $"{(long)mr}°" : "—";
        TotalValueText = HasTotalEffectValue ? $"{(long)TotalEffectValue}%" : "—";
        PowerValueText = HasPowerLimitValue ? $"{(long)PowerLimitValue}%" : "—";
        OnPropertyChanged(nameof(WheelMotionRange));
    }

    // E0-fix1: the one dispatcher all UI-bound publication is serialized on,
    // captured at construction from a thread that owns it. No fallback to an
    // arbitrary Application dispatcher: a VM constructed off the UI thread
    // (unit-test workers) has no pumping dispatcher to marshal to and keeps
    // synchronous semantics instead of losing updates into a foreign queue.
    private Dispatcher? ResolveUiDispatcher()
    {
        if (_uiDispatcher is not null)
        {
            return _uiDispatcher;
        }

        // Unit-test hosts may not create an Application; the STA test
        // dispatcher is the UI dispatcher there. A thread-pool thread is
        // MTA and must never be treated as UI.
        return Thread.CurrentThread.GetApartmentState() == ApartmentState.STA
            ? Dispatcher.CurrentDispatcher
            : null;
    }

    /// <summary>E0-fix2: queues <paramref name="action"/> when the caller is
    /// not on the resolved UI dispatcher — any caller thread (thread pool,
    /// dedicated thread, or another STA thread), not only pool threads.
    /// Returns false only when the caller should execute inline: already on
    /// that dispatcher, or no dispatcher was captured in this host at all
    /// (the VM then has no UI thread to serialize with; publication bodies
    /// are additionally serialized under the publication gate).</summary>
    private bool TryMarshalToUi(Action action)
    {
        Dispatcher? dispatcher = ResolveUiDispatcher();
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            return false;
        }

        if (dispatcher.HasShutdownStarted)
        {
            ReportUiMarshalFailure(null);
            return true;
        }

        try
        {
            dispatcher.BeginInvoke(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    ReportUiMarshalFailure(ex);
                }
            });
        }
        catch (InvalidOperationException ex)
        {
            ReportUiMarshalFailure(ex);
        }

        return true;
    }

    /// <summary>E0-fix2: a deferred UI operation that failed (or was dropped
    /// because the dispatcher is shutting down) is always journaled; the
    /// exception is not propagated into the dispatcher loop and never
    /// silently swallowed.</summary>
    private void ReportUiMarshalFailure(Exception? ex)
    {
        try
        {
            if (ex is null)
            {
                Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgUiDispatcherShutdown", DateTimeOffset.Now);
            }
            else
            {
                Diagnostics.AddFormattedEntry(
                    DiagLevel.Error, "Diag_MsgUiPublicationFailed", DateTimeOffset.Now, ex.GetType().Name, ex.Message);
            }
        }
        catch
        {
            // Diagnostics itself must never fault the publication path.
        }
    }

    private void RunOnUiThread(Action action)
    {
        if (!TryMarshalToUi(action))
        {
            action();
        }
    }

    private bool IsOnUiThread => ResolveUiDispatcher() is { } dispatcher && dispatcher.CheckAccess();

    private void RunOnUi(Action action)
    {
        if (!TryMarshalToUi(action))
        {
            action();
        }
    }

    private Task<T> RunOnUiAsync<T>(Func<Task<T>> work)
    {
        Dispatcher? dispatcher = ResolveUiDispatcher();
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            return work();
        }

        if (dispatcher.HasShutdownStarted)
        {
            ReportUiMarshalFailure(null);
            return Task.FromException<T>(new InvalidOperationException("UI dispatcher is shutting down."));
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.InvokeAsync(async () =>
        {
            try
            {
                tcs.SetResult(await work().ConfigureAwait(true));
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    /// <summary>E22.2 D22-18: test-host teardown only — stops dispatcher timers
    /// (and the presets local status timer) so prior test VMs do not keep
    /// ticking in the shared STA test host. Production teardown (D-27) is
    /// unchanged and this method is never called by the application.</summary>
    internal void StopTimersForTests()
    {
        _liveTimer?.Stop();
        _editTimer?.Stop();
        _centerHoldTimer?.Stop();
        _savedClearTimer?.Stop();
        _lockoutClearTimer?.Stop();
        Presets.Dispose();
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try { Presets.Dispose(); } catch { }
        try { _gameIcons.Dispose(); } catch { }
        GC.SuppressFinalize(this);
    }
}
