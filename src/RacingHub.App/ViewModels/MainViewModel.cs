using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using FFBeast.Core.Settings;
using RacingPedals.Core;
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

public partial class MainViewModel : ObservableObject, ISettingsConfirmation
{
    private static readonly TimeSpan GraphWindow = TimeSpan.FromSeconds(20);

    private readonly Action<string> _saveSelectedPage;
    private readonly Action<string> _saveLanguage;
    private readonly Action<double>? _saveMotorTorque;
    private readonly FFBeastSession? _session;
    private readonly PedalSession? _pedalsSession;
    private readonly PresetStore _presetStore;
    private bool _presetOperationInProgress;
    private readonly Func<bool>? _confirmDfu;
    private bool _dfuInProgress;
    private readonly Queue<FfbSample> _samples = [];
    private readonly object _samplesLock = new();
    private DispatcherTimer? _liveTimer;
    private DispatcherTimer? _editTimer;
    private DispatcherTimer? _savedClearTimer;
    private readonly Dictionary<(FieldId Field, int Index), long> _pendingEdits = [];

    // Fix5 settings layers: _confirmedSnapshot is the last device-confirmed
    // session snapshot (never modified by desired values); the Desired layer
    // shown by every editor is Confirmed overridden by _inFlightEdits, then
    // _pendingEdits, with session deferred staging underneath both (see
    // BuildDesiredSnapshot). Baseline stays session.BaselineSnapshot.
    private SettingsSnapshot? _confirmedSnapshot;
    private readonly Dictionary<(FieldId Field, int Index), long> _inFlightEdits = [];
    private bool _applyingSnapshot;
    private bool _editInProgress;
    private bool _saveInProgress;

    // RC-E: post-Save verification binding (RC-D/RC-E). Captured at Save start:
    // the parameters changed in this connection (immediate diff + deferred
    // desired + attempts), the device fingerprints and the connection
    // generation the Save was prepared under. "Saved" is shown only when a NEW
    // generation snapshot matches all of them — never unconditionally, and
    // never penalizing unrelated parameters the firmware may have applied.
    private sealed class PendingSaveVerification
    {
        public required Dictionary<(FieldId Field, int Index), long?> Expected { get; init; }
        public required string? SerialFingerprint { get; init; }
        public required string? DeviceFingerprint { get; init; }
        public required Guid Generation { get; init; }
    }

    private PendingSaveVerification? _pendingSaveVerification;

    // Fix6-fix2: kind of the expected (command-bound) disconnect whose
    // StateChanged transition has not been journaled yet; UI-thread only.
    private ExpectedRestartKind? _expectedDisconnectKind;

    // PRO ranges: one shared engineering confirmation (EncoderCPR / PolePairs /
    // BrakingLimit) per connection; reset on disconnect (see RefreshSessionState).
    private volatile bool _engineeringConfirmed;

    /// <summary>Test hook (internal): replaces the modal confirmation dialog.
    /// Args: title, message, applyText, cancelText. Production code never sets it.</summary>
    internal Func<string, string, string, string, bool>? ConfirmationDialogOverride { get; set; }
    private bool _centerInProgress;
    private bool _rebootInProgress;
    private short _lastPositionRaw;
    private bool _hasTelemetry;
    private bool _wasConnected;

    public MainViewModel(
        LocalizationService localization,
        string selectedPageKey,
        Action<string> saveSelectedPage,
        Action<string> saveLanguage)
        : this(localization, selectedPageKey, saveSelectedPage, saveLanguage, session: null, motorMaxTorqueNm: 15.0, saveMotorTorque: null)
    {
    }

    public MainViewModel(
        LocalizationService localization,
        string selectedPageKey,
        Action<string> saveSelectedPage,
        Action<string> saveLanguage,
        FFBeastSession? session,
        double motorMaxTorqueNm,
        Action<double>? saveMotorTorque,
        Func<bool>? confirmDfu = null,
        PresetStore? presetStore = null,
        PedalSession? pedalsSession = null)
    {
        Loc = localization;
        Effects = new EffectsViewModel();
        Engineering = new EngineeringViewModel();
        Periphery = new PeripheryViewModel();
        Diagnostics = new DiagnosticsViewModel(localization);
        About = new AboutViewModel(localization);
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
        _saveMotorTorque = saveMotorTorque;
        _session = session;
        _confirmDfu = confirmDfu;
        _motorMaxTorqueNm = motorMaxTorqueNm;
        _pedalsSession = pedalsSession;
        Pedals = new PedalsViewModel(localization, pedalsSession);
        if (pedalsSession is not null)
        {
            pedalsSession.StateChanged += OnPedalsSessionStateChanged;
            // Q15: page/indicator appear after the first compatible snapshot,
            // not merely after opening a port.
            pedalsSession.SnapshotChanged += (_, snap) =>
            {
                if (snap?.CompatibleReceived == true) RunOnUiThread(ShowPedalsPage);
            };
        }

        Pages =
        [
            new NavItemViewModel("main", "Nav_Main", localization),
            new NavItemViewModel("effects", "Nav_Effects", localization),
            new NavItemViewModel("engineering", "Nav_Engineering", localization),
            new NavItemViewModel("periphery", "Nav_Periphery", localization),
            new NavItemViewModel("presets", "Nav_Presets", localization),
            // E10/Q15: pedals item hidden until first discovery this session.
            new NavItemViewModel("pedals", "Nav_Pedals", localization) { IsVisible = false },
            new NavItemViewModel("diagnostics", "Nav_Diagnostics", localization),
            new NavItemViewModel("about", "Nav_About", localization),
        ];

        Pages.First(p => p.Key == "pedals").PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NavItemViewModel.IsVisible))
            {
                OnPropertyChanged(nameof(MainPages));
                OnPropertyChanged(nameof(BottomPages));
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
            OnPropertyChanged(nameof(SaveButtonText));
            OnPropertyChanged(nameof(PlaceholderText));
            OnPropertyChanged(nameof(CaptionMinimizeText));
            OnPropertyChanged(nameof(CaptionMaximizeText));
            OnPropertyChanged(nameof(CaptionRestoreText));
            OnPropertyChanged(nameof(CaptionCloseText));
            OnPropertyChanged(nameof(AvailableUpdateText));
            RefreshValueTexts();
            Diagnostics.RefreshTexts();
            About.RefreshTexts();
            Presets.RefreshTexts();
        };

        string initial = Pages.Any(p => p.Key == selectedPageKey) ? selectedPageKey : "main";
        SelectPage(initial, persist: false);

        if (_session is not null)
        {
            _session.StateChanged += OnSessionStateChanged;
            _session.TelemetryReceived += OnSessionTelemetry;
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

    /// <summary>Racing Pedals module (E10), independent of the FFBeast session.</summary>
    public PedalsViewModel Pedals { get; }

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
    /// every <see cref="RefreshQuickPresetState"/> call. The view syncs the ComboBox
    /// selection to <see cref="QuickSelectedPreset"/> on each bump — a binding push
    /// alone does not revert the control after a cancelled candidate selection
    /// (E9-fix2), because the VM value is then unchanged.</summary>
    [ObservableProperty] private int _quickDisplayRevision;

    private bool _quickSelectionGuard;

    public ObservableCollection<NavItemViewModel> Pages { get; }

    private static readonly string[] MainPageKeys = ["main", "effects", "engineering", "periphery", "presets", "pedals"];

    public IReadOnlyList<NavItemViewModel> MainPages =>
        Pages.Where(p => MainPageKeys.Contains(p.Key) && p.IsVisible).ToList();

    public IReadOnlyList<NavItemViewModel> BottomPages =>
        Pages.Where(p => p.Key is "diagnostics" or "about").ToList();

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

    public string CaptionMinimizeText => Loc["Caption_Minimize"];
    public string CaptionMaximizeText => Loc["Caption_Maximize"];
    public string CaptionRestoreText => Loc["Caption_Restore"];
    public string CaptionCloseText => Loc["Caption_Close"];

    [ObservableProperty]
    private string _selectedPageKey = "main";

    public NavItemViewModel SelectedPage =>
        Pages.First(p => p.Key == SelectedPageKey);

    // E10-fix2 owner decision: pedals page title is "Racing Pedals" in both languages.
    public string SelectedPageTitle => SelectedPageKey == "pedals" ? "Racing Pedals" : Loc[SelectedPage.TitleKey];
    public string PlaceholderText => Loc["Shell_Placeholder"];
    public string SaveButtonText => Loc["Footer_SaveButton"];

    public bool IsRussian => Loc.IsRussian;
    public bool IsEnglish => Loc.IsEnglish;

    // ---- Connection / snapshot (E8.2, read-only) ----

    [ObservableProperty]
    private bool _isDeviceConnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceStatusText))]
    private string _deviceLicenseText = string.Empty;

    [ObservableProperty]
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

    private void SetSaveStatus(string text, string kind)
    {
        SaveStatusText = text;
        SaveStatusKind = kind;
    }

    // ---- Adaptive design tokens (E8.2-fix2, approved 1920x1032 / 1280x720 mocks) ----
    // Interpolated smoothly between the two approved control sizes; no Viewbox scaling.

    [ObservableProperty]
    private double _windowWidth = 1920;

    [ObservableProperty]
    private double _windowHeight = 1032;

    private double WidthFactor => Math.Clamp((WindowWidth - 1280) / 640.0, 0, 1);
    private double HeightFactor => Math.Clamp((WindowHeight - 720) / 312.0, 0, 1);

    private static double Lerp(double compact, double full, double t) => compact + (full - compact) * t;

    public double MenuWidth => Lerp(240, 260, WidthFactor);
    public double MenuFontSize => Lerp(16, 18, WidthFactor);
    public double FooterFontSize => Lerp(13, 16, WidthFactor);
    public double PageTitleFontSize => Lerp(26, 32, WidthFactor);
    public double BlockFontSize => Lerp(18, 24, WidthFactor);
    public double ValueFontSize => Lerp(20, 26, WidthFactor);
    public double AngleFontSize => Lerp(32, 44, WidthFactor);
    public double SegmentButtonHeight => Lerp(44, 58, WidthFactor);
    public double SegmentFontSize => Lerp(18, 24, WidthFactor);
    public double ValueBoxHeight => Lerp(38, 48, WidthFactor);
    public double ValueBoxWidth => Lerp(110, 140, WidthFactor);
    public double SliderTrackHeight => Lerp(8, 10, WidthFactor);
    public double SliderThumbSize => Lerp(18, 22, WidthFactor);
    public double WheelDiameter => Lerp(260, 354, WidthFactor);
    public double GraphPanelHeight => Lerp(138, 216, HeightFactor);
    public double GraphLabelFontSize => Lerp(12, 15, HeightFactor);
    public double GraphTitleFontSize => Lerp(16, 20, WidthFactor);
    public double PresetComboWidth => Lerp(242, 352, WidthFactor);
    public double PresetComboHeight => Lerp(34, 42, WidthFactor);
    public double PresetFontSize => Lerp(16, 20, WidthFactor);
    public double CenterButtonWidth => Lerp(140, 200, WidthFactor);
    public double CenterButtonHeight => Lerp(30, 48, WidthFactor);
    public Thickness ContentPadding => new(Lerp(20, 28, WidthFactor));

    // ---- E8.3 tokens (approved Effects/Engineering/Periphery mocks; Main page tokens above unchanged) ----

    public double E83ValueBoxWidth => Lerp(80, 100, WidthFactor);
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
    public double PresetRowHeight => Lerp(20, 34, HeightFactor);

    /// <summary>Presets panel padding: same horizontal scale as other pages, tighter
    /// vertical padding in the compact size (owner cosmetic decision).</summary>
    public Thickness PresetPanelPadding => new(Lerp(14, 32, WidthFactor), Lerp(12, 39, WidthFactor), Lerp(14, 32, WidthFactor), Lerp(12, 39, WidthFactor));

    // ---- E10 pedals tokens (mock 11 at 1280x720, extrapolated by the same adaptive system) ----

    public double PedalsAxisFontSize => Lerp(26, 34, WidthFactor);
    public double PedalsTileHeight => Lerp(54, 66, WidthFactor);
    public double PedalsGraphMinHeight => Lerp(120, 170, HeightFactor);
    public double PedalsSavePresetWidth => Lerp(104, 124, WidthFactor);
    public double PedalsResetCurveWidth => Lerp(148, 176, WidthFactor);
    public double PresetValueColumnWidth => Lerp(110, 140, WidthFactor);
    public double PresetButtonHeight => Lerp(28, 34, WidthFactor);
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

    private void RaiseTokenNotifications()
    {
        foreach (string name in new[]
        {
            nameof(MenuWidth), nameof(MenuFontSize), nameof(FooterFontSize), nameof(PageTitleFontSize),
            nameof(BlockFontSize), nameof(ValueFontSize), nameof(AngleFontSize), nameof(SegmentButtonHeight),
            nameof(SegmentFontSize), nameof(ValueBoxHeight), nameof(ValueBoxWidth), nameof(SliderTrackHeight),
            nameof(SliderThumbSize), nameof(WheelDiameter), nameof(GraphPanelHeight), nameof(GraphLabelFontSize),
            nameof(GraphTitleFontSize), nameof(PresetComboWidth), nameof(PresetComboHeight), nameof(PresetFontSize),
            nameof(CenterButtonWidth), nameof(CenterButtonHeight), nameof(ContentPadding), nameof(WheelPanelPadding),
            nameof(E83ValueBoxWidth), nameof(DropdownWidth), nameof(ButtonsDropdownWidth), nameof(DropdownFontSize),
            nameof(ToggleTrackWidth), nameof(ToggleTrackHeight), nameof(ToggleThumbSize), nameof(ToggleTextSize),
            nameof(PanelGapWidth), nameof(TabsHeight), nameof(PanelPaddingFull), nameof(FirstFieldTopMargin),
            nameof(SliderRowBottomMargin), nameof(ToggleTopMargin), nameof(ControlRowBottomMargin), nameof(SpiRowBottomMargin),
            nameof(ButtonsRowBottomMargin), nameof(AxesRowBottomMargin), nameof(PanelStackTopMargin), nameof(SpiFirstRowMargin), nameof(AxesFirstTopMargin),
            nameof(LogAreaHeight), nameof(AboutLogoDiameter), nameof(AboutButtonWidth), nameof(DiagRowBottomMargin), nameof(ServiceButtonTopMargin),
            nameof(PresetCardHeight), nameof(PresetCardTitleFontSize), nameof(PresetRowHeight), nameof(PresetValueColumnWidth), nameof(PresetButtonHeight), nameof(PresetPanelPadding),
            nameof(PedalsAxisFontSize), nameof(PedalsTileHeight), nameof(PedalsGraphMinHeight),
            nameof(PedalsSavePresetWidth), nameof(PedalsResetCurveWidth),
        })
        {
            OnPropertyChanged(name);
        }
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
    private string _estimateText = "—";

    [ObservableProperty]
    private string _angleText = "—";

    [ObservableProperty]
    private double _liveAngleDegrees;

    [ObservableProperty]
    private IReadOnlyList<FfbSample>? _graphSamples;

    private double _motorMaxTorqueNm = 15.0;

    /// <summary>Local estimate input (D01); persisted locally, never sent to the device.</summary>
    public double MotorMaxTorqueNm
    {
        get => _motorMaxTorqueNm;
        set
        {
            if (SetProperty(ref _motorMaxTorqueNm, value))
            {
                _saveMotorTorque?.Invoke(value);
                RefreshValueTexts();
            }
        }
    }

    partial void OnSelectedPageKeyChanged(string value)
    {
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
    }

    [RelayCommand]
    private void Navigate(string key) => SelectPage(key, persist: true);

    /// <summary>DFU switch is available only while connected and not already in progress.</summary>
    public bool CanSwitchToDfu => !_dfuInProgress && _session?.State == SessionConnectionState.Connected;

    /// <summary>Protected DFU switch (0x03): explicit owner confirmation first,
    /// then exactly one send through the session's protected writer path on a
    /// background thread. No firmware flashing is performed.</summary>
    [RelayCommand(CanExecute = nameof(CanSwitchToDfu))]
    private async Task SwitchToDfuAsync()
    {
        if (_session is null)
        {
            return;
        }

        // RC-D: bind the confirmation to the connection generation it was shown
        // for; a swap/reconnect during the dialog refuses the send.
        Guid generation = _session.CurrentGeneration;
        bool confirmed = _confirmDfu?.Invoke() ?? ConfirmDfuWithDialog();
        if (!confirmed)
        {
            return;
        }

        _dfuInProgress = true;
        SwitchToDfuCommand.NotifyCanExecuteChanged();
        try
        {
            var result = await Task.Run(() => _session.TrySwitchToDfu(generation));
            Diagnostics.AddEntry(
                result.Outcome == GenericCommandOutcome.Sent ? DiagLevel.Info : DiagLevel.Warn,
                result.Outcome == GenericCommandOutcome.Sent ? "Diag_MsgDfuSent" : "Diag_MsgDfuFailed",
                DateTimeOffset.Now);
        }
        finally
        {
            _dfuInProgress = false;
            SwitchToDfuCommand.NotifyCanExecuteChanged();
            RefreshSaveState();
        }
    }

    private bool ConfirmDfuWithDialog()
    {
        var dialog = new Views.ConfirmDialog(
            Loc["Page_Eng_DfuButton"],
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
        if (_applyingSnapshot || _session is null || _session.State != SessionConnectionState.Connected || e.PropertyName is null)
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
                nameof(PeripheryViewModel.ExtensionModeIndex) => ((FieldId?)FieldId.ExtensionMode, Periphery.ExtensionModeIndex),
                nameof(PeripheryViewModel.SpiModeIndex) => ((FieldId?)FieldId.SpiMode, Periphery.SpiModeIndex),
                nameof(PeripheryViewModel.SpiLatchModeIndex) => ((FieldId?)FieldId.SpiLatchMode, Periphery.SpiLatchModeIndex),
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
        Effects.RefreshTexts();
        Engineering.RefreshTexts();
        QueueImmediateEdit(f, 0, (long)Math.Round(value));
        _editTimer?.Stop();
        _editTimer?.Start();
    }

    private async void OnEditTimerTick(object? sender, EventArgs e)
    {
        _editTimer?.Stop();
        if (_session is null || _editInProgress || _pendingEdits.Count == 0)
        {
            return;
        }

        var pending = new Dictionary<(FieldId Field, int Index), long>(_pendingEdits);
        _pendingEdits.Clear();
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
        // RC-D: the whole batch is bound to the generation at tick start; a
        // disconnect/reconnect mid-batch stops remaining fields instead of
        // writing them to whatever device happens to be connected.
        Guid generation = _session.CurrentGeneration;
        try
        {
            foreach (((FieldId field, int index), long target) in pending)
            {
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

                    DiagLevel level = result.Outcome is SettingsWriteOutcome.Denied
                        or SettingsWriteOutcome.StaleSnapshot
                        or SettingsWriteOutcome.ConfirmationDenied
                        or SettingsWriteOutcome.Busy
                        or SettingsWriteOutcome.IncompatibleSnapshot
                        ? DiagLevel.Warn
                        : DiagLevel.Error;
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
        if (_pendingEdits.Count > 0)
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
            RefreshSaveState();
            return;
        }
        _pendingEdits[(field, index)] = value;
        _editTimer?.Stop();
        _editTimer?.Start();
        RefreshSaveState();
    }

    private void OnPeripheryRowEdit(FieldId field, int index, long value)
    {
        if (_applyingSnapshot || _session is null || _session.State != SessionConnectionState.Connected)
        {
            return;
        }
        if (field == FieldId.PinMode)
        {
            _ = RunDeferredPinModeAsync(index, value);
        }
        else
        {
            QueueImmediateEdit(field, index, value);
        }
    }

    private async Task RunDeferredPinModeAsync(int index, long value)
    {
        if (_session is null)
        {
            return;
        }
        Guid generation = _session.CurrentGeneration;
        long? fromBefore = _session.Snapshot?.GetValue(FieldId.PinMode, index);
        FFBeast.Core.Session.FFBeastSession.DeferredUiResult result =
            await Task.Run(() => _session.TryBeginDeferredPinMode(index, value, generation));
        ShowSnapshot(_session.Snapshot);
        if (result.Ok)
        {
            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgDeferredPending", DateTimeOffset.Now, $"PinMode[{index}]", fromBefore?.ToString() ?? "—", value.ToString());
        }
        else
        {
            DiagLevel level = result.Stage is "write" or "marker" or "disconnected" or "failed" ? DiagLevel.Error : DiagLevel.Warn;
            Diagnostics.AddFormattedEntry(level, "Diag_MsgWriteRejected", DateTimeOffset.Now, $"PinMode[{index}]", fromBefore?.ToString() ?? "—", value.ToString(), result.Stage);
        }
        SetSaveStatus(result.Ok ? Loc["Footer_DeferredPending"] : Loc["Footer_SaveFailed"], result.Ok ? "neutral" : "error");
        RefreshSaveState();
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
        Guid generation = _session.CurrentGeneration;
        long fromBefore = scenario == DeferredScenario.ForceEnabled
            ? _session.Snapshot?.GetValue(FieldId.ForceEnabled) ?? 1
            : (_session.Snapshot?.GetValue(FieldId.PinMode, 8) == 7 ? 1L : 0L);
        long toValue = desiredOn ? 1 : 0;
        FFBeast.Core.Session.FFBeastSession.DeferredUiResult result =
            await Task.Run(() => _session.TryBeginDeferred(scenario, toValue, generation));

        ShowSnapshot(_session.Snapshot);
        if (result.Ok && result.Stage == "deferred-cancelled")
        {
            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgDeferredCancelled", DateTimeOffset.Now, scenario.ToString(), fromBefore.ToString(), toValue.ToString());
            SetSaveStatus(
                _session.HasPendingDeferred ? Loc["Footer_DeferredPending"] : string.Empty,
                "neutral");
        }
        else if (result.Ok)
        {
            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgDeferredPending", DateTimeOffset.Now, scenario.ToString(), fromBefore.ToString(), toValue.ToString());
            SetSaveStatus(Loc["Footer_DeferredPending"], "neutral");
        }
        else
        {
            DiagLevel level = result.Stage is "write" or "marker" or "disconnected" ? DiagLevel.Error : DiagLevel.Warn;
            Diagnostics.AddFormattedEntry(level, "Diag_MsgWriteRejected", DateTimeOffset.Now, scenario.ToString(), fromBefore.ToString(), toValue.ToString(), result.Stage);
            SetSaveStatus(Loc["Footer_SaveFailed"], "error");
        }
        RefreshSaveState();
    }

    private void ApplyEditorLock()
    {
        // Fix4: a staged deferred intent no longer locks ordinary editors — they
        // ride the same combined Save. Editors lock only while a Save or a preset
        // library/apply operation is in flight (device rebooting / batch writes).
        bool locked = _saveInProgress || _presetOperationInProgress;
        _applyingSnapshot = true;
        try
        {
            Effects.SetEditorsLocked(locked);
            Engineering.SetEditorsLocked(locked);
            Periphery.SetEditorsLocked(locked);
        }
        finally
        {
            _applyingSnapshot = false;
        }
    }

    /// <summary>Confirmations on the UI thread; cancellation returns the
    /// previous value via the writer (nothing is sent). EncoderCPR, PolePairs
    /// and BrakingLimit share one warning per connection (owner decision,
    /// E8.6 PRO ranges): after the first grant all three edit freely until
    /// disconnect. Direction fields no longer reach this hook at all
    /// (SettingsConfirmationFields, owner decision 2026-12-12).</summary>
    public ConfirmationDecision Confirm(ConfirmationRequest request)
    {
        if (request.Field is FieldId.EncoderCPR or FieldId.PolePairs or FieldId.BrakingLimit)
        {
            if (_engineeringConfirmed)
            {
                return ConfirmationDecision.Granted;
            }

            bool granted = ShowConfirmDialog(
                Loc["Confirm_EngTitle"],
                Loc["Confirm_EngMessage"] + "\n\n" + Loc["Confirm_EngMessage2"],
                Loc["Common_Continue"], Loc["Common_Cancel"], showWarningIcon: true);
            if (granted)
            {
                _engineeringConfirmed = true;
            }

            return granted ? ConfirmationDecision.Granted : ConfirmationDecision.Denied;
        }

        bool d06Granted = ShowConfirmDialog(
            Loc["Confirm_D06Title"],
            string.Format(CultureInfo.InvariantCulture, Loc["Confirm_D06Message"], request.Field, request.From, request.To),
            Loc["Common_Apply"],
            Loc["Common_Cancel"]);
        return d06Granted ? ConfirmationDecision.Granted : ConfirmationDecision.Denied;
    }

    private bool ShowConfirmDialog(string title, string message, string applyText, string cancelText, bool showWarningIcon = false, bool danger = false, bool compact = false)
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
                var dialog = new Views.ConfirmDialog(title, message, applyText, cancelText, showWarningIcon, danger, compact);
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

        _saveInProgress = true;
        SavePendingCommand.NotifyCanExecuteChanged();
        SetSaveStatus(Loc["Footer_Saving"], "neutral");

        // RC-E: queued (not yet debounced) edits are flushed to the device BEFORE
        // the Save, so the save reboot/disconnect can never silently drop them.
        // A failed flush aborts the Save visibly instead of saving a partial set.
        if (!await FlushPendingEditsAsync())
        {
            _saveInProgress = false;
            SetSaveStatus(Loc["Footer_SaveFailed"], "error");
            SavePendingCommand.NotifyCanExecuteChanged();
            RefreshSaveState();
            return;
        }

        Guid generation = _session.CurrentGeneration;
        PendingSaveVerification? verification = CaptureSaveVerification(generation);
        SaveResult result = await Task.Run(() => _session.TrySavePending(generation));
        if (result.Outcome == SaveOutcome.SaveSent)
        {
            _pendingSaveVerification = verification;
            Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgSaveSent", DateTimeOffset.Now);
        }
        else
        {
            _pendingSaveVerification = null;
            _saveInProgress = false;
            SetSaveStatus(Loc["Footer_SaveFailed"], "error");
            DiagLevel saveLevel = result.Outcome is SaveOutcome.Denied or SaveOutcome.Busy ? DiagLevel.Warn : DiagLevel.Error;
            Diagnostics.AddFormattedEntry(saveLevel, "Diag_MsgSaveFailed", DateTimeOffset.Now, result.Outcome.ToString(), result.Detail);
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
        if (snap is null || baseline is null || _session is null)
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

        return new PendingSaveVerification
        {
            Expected = expected,
            SerialFingerprint = snap.DeviceSerialFingerprint,
            DeviceFingerprint = snap.DeviceIdFingerprint,
            Generation = generation,
        };
    }

    /// <summary>Drains queued immediate edits to the device (same protected path as
    /// the debounced tick, generation-bound). Returns false when any write was
    /// rejected or the connection changed mid-flush; callers must then not Save.
    /// Edits queued during the flush are drained in a following pass.</summary>
    private async Task<bool> FlushPendingEditsAsync()
    {
        if (_session is null)
        {
            return true;
        }

        while (_editInProgress)
        {
            await Task.Delay(25).ConfigureAwait(true);
        }

        bool allOk = true;
        while (_pendingEdits.Count > 0)
        {
            _editTimer?.Stop();
            _editInProgress = true;
            Guid generation = _session.CurrentGeneration;
            var pending = new Dictionary<(FieldId Field, int Index), long>(_pendingEdits);
            _pendingEdits.Clear();
            _inFlightEdits.Clear();
            foreach (var kv in pending)
            {
                _inFlightEdits[kv.Key] = kv.Value;
            }

            try
            {
                foreach (((FieldId field, int index), long target) in pending)
                {
                    SettingsWriteResult result = await Task.Run(() => _session.TryWriteField(field, index, target, this, generation));
                    if (result.Outcome is SettingsWriteOutcome.AppliedVerified or SettingsWriteOutcome.NotAppliedByController)
                    {
                        continue;
                    }

                    allOk = false;
                    DiagLevel level = result.Outcome is SettingsWriteOutcome.Denied
                        or SettingsWriteOutcome.StaleSnapshot
                        or SettingsWriteOutcome.ConfirmationDenied
                        or SettingsWriteOutcome.Busy
                        or SettingsWriteOutcome.IncompatibleSnapshot
                        ? DiagLevel.Warn
                        : DiagLevel.Error;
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
            if (!allOk)
            {
                break;
            }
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
    }

    private bool PresetCaptureAvailable()
        => !_presetOperationInProgress && !Presets.StoreLoadFailed
            && _session is not null && _session.State == SessionConnectionState.Connected
            && _session.Snapshot is not null;

    private bool PresetLocalOperationAvailable()
        => !_presetOperationInProgress && !Presets.StoreLoadFailed && Presets.HasSelection;

    public bool CanCreatePreset => PresetCaptureAvailable();

    public bool CanUpdatePreset => PresetCaptureAvailable() && Presets.HasSelection;

    public bool CanRenamePreset => PresetLocalOperationAvailable();

    public bool CanDuplicatePreset => PresetLocalOperationAvailable();

    public bool CanDeletePreset => PresetLocalOperationAvailable();

    public bool CanImportPreset => !_presetOperationInProgress && !Presets.StoreLoadFailed;

    public bool CanExportPreset => PresetLocalOperationAvailable();

    private List<DevicePreset> CurrentPresets() => [.. Presets.Items.Select(i => i.Preset)];

    private bool TryPersistPresets(IReadOnlyList<DevicePreset> presets, Guid? selectId)
    {
        if (!_presetStore.TrySaveAll(presets, out _))
        {
            Presets.SetStatus("Page_Presets_Error_SaveFailed", "error");
            Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgPresetSaveFailed", DateTimeOffset.Now);
            return false;
        }

        Presets.ReplacePresets(presets, selectId);
        RefreshQuickPresetState();
        return true;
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

    [RelayCommand(CanExecute = nameof(CanCreatePreset))]
    private async Task CreatePresetAsync()
    {
        if (_session is null || _presetOperationInProgress)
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

        _presetOperationInProgress = true;
        NotifyPresetCommands();
        try
        {
            if (!await FlushPendingEditsAsync())
            {
                Presets.SetStatus("Page_Presets_Error_FlushFailed", "error");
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

    [RelayCommand(CanExecute = nameof(CanUpdatePreset))]
    private async Task UpdatePresetAsync()
    {
        DevicePreset? selected = Presets.SelectedItem?.Preset;
        if (_session is null || selected is null || _presetOperationInProgress)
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

        _presetOperationInProgress = true;
        NotifyPresetCommands();
        try
        {
            if (!await FlushPendingEditsAsync())
            {
                Presets.SetStatus("Page_Presets_Error_FlushFailed", "error");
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

    [RelayCommand(CanExecute = nameof(CanRenamePreset))]
    private void RenamePreset()
    {
        DevicePreset? selected = Presets.SelectedItem?.Preset;
        if (selected is null || _presetOperationInProgress)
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

        DevicePreset renamed = selected.WithName(name);
        List<DevicePreset> presets = CurrentPresets();
        presets[presets.FindIndex(p => p.Id == selected.Id)] = renamed;
        if (TryPersistPresets(presets, renamed.Id))
        {
            Presets.SetStatus("Diag_MsgPresetRenamed", "ok", selected.Name, name);
            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetRenamed", DateTimeOffset.Now, selected.Name, name);
        }
    }

    [RelayCommand(CanExecute = nameof(CanDuplicatePreset))]
    private void DuplicatePreset()
    {
        DevicePreset? selected = Presets.SelectedItem?.Preset;
        if (selected is null || _presetOperationInProgress)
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

        var copy = DevicePreset.Create(Guid.NewGuid(), name, selected.Values);
        List<DevicePreset> presets = CurrentPresets();
        presets.Add(copy);
        if (TryPersistPresets(presets, copy.Id))
        {
            Presets.SetStatus("Diag_MsgPresetDuplicated", "ok", name);
            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetDuplicated", DateTimeOffset.Now, name);
        }
    }

    [RelayCommand(CanExecute = nameof(CanDeletePreset))]
    private void DeletePreset()
    {
        PresetListItemViewModel? selectedItem = Presets.SelectedItem;
        DevicePreset? selected = selectedItem?.Preset;
        if (selected is null || _presetOperationInProgress)
        {
            return;
        }

        bool confirmed = ShowConfirmDialog(
            Loc["Dialog_PresetDelete_Title"],
            string.Format(CultureInfo.InvariantCulture, Loc["Dialog_PresetDelete_Message"], selected.Name),
            Loc["Dialog_PresetDelete_Confirm"],
            Loc["Common_Cancel"],
            showWarningIcon: false,
            danger: true);
        if (!confirmed)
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
            Presets.SetStatus("Diag_MsgPresetDeleted", "ok", selected.Name);
            Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetDeleted", DateTimeOffset.Now, selected.Name);
        }
    }

    [RelayCommand(CanExecute = nameof(CanImportPreset))]
    private void ImportPreset()
    {
        if (_presetOperationInProgress)
        {
            return;
        }

        string? path = ImportFileDialogOverride?.Invoke() ?? PickPresetImportFile();
        if (path is null)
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

            finalName = chosen;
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
        if (selected is null || _presetOperationInProgress)
        {
            return;
        }

        string suggested = PresetStore.SuggestExportFileName(selected.Name);
        string? path = ExportFileDialogOverride?.Invoke(suggested) ?? PickPresetExportFile(suggested);
        if (path is null)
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

    private string? PickPresetImportFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc["Page_Presets_Import"],
            Filter = Loc["Dialog_Preset_FileFilter"],
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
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
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    // ---- E9 preset application + quick select (stage 3) ----

    public bool CanApplyPreset
        => !_presetOperationInProgress && !Presets.StoreLoadFailed && Presets.HasSelection
            && _session is not null && _session.State == SessionConnectionState.Connected
            && _session.Snapshot is not null
            && Presets.CurrentPreflight is { CanApply: true } preflight
            && preflight.WriteOperations.Count > 0;

    [RelayCommand(CanExecute = nameof(CanApplyPreset))]
    private Task ApplyPresetAsync()
    {
        DevicePreset? preset = Presets.SelectedItem?.Preset;
        return preset is null ? Task.CompletedTask : ApplyPresetFlowAsync(preset);
    }

    /// <summary>User picked a preset in the Main-page quick selector (code-behind
    /// SelectionChanged). Choosing alone never writes — the shared apply
    /// flow (flush → preflight → D04 → session) decides, and a cancel/block
    /// restores the computed current display via <see cref="RefreshQuickPresetState"/>.</summary>
    public void HandleQuickPresetSelection(PresetListItemViewModel item)
    {
        if (_quickSelectionGuard || _presetOperationInProgress || item.IsSentinel || item.Id == Guid.Empty)
        {
            return;
        }

        if (QuickSelectedPreset is not null && item.Id == QuickSelectedPreset.Id)
        {
            return; // already the matching preset
        }

        _ = ApplyPresetFlowAsync(item.Preset);
    }

    /// <summary>Recomputes quick-selector availability and its displayed item from the
    /// confirmed snapshot (first matching preset in library order, else neutral).
    /// The display value is pushed unconditionally (E9-fix2): the user's candidate
    /// selection lives only in the ComboBox's own SelectedItem (OneWay binding), so
    /// after a cancelled application the VM value often already equals the factual
    /// target while the control still shows the cancelled candidate — only a fresh
    /// binding push reverts the control. Without the push the same preset could
    /// never be selected again (no SelectionChanged for an unchanged selection).
    /// Programmatic pushes are guard-suppressed in the selection handler.</summary>
    private void RefreshQuickPresetState()
    {
        bool connected = _session is not null
            && _session.State == SessionConnectionState.Connected
            && _session.Snapshot is not null;
        QuickPresetEnabled = connected && !_presetOperationInProgress
            && !Presets.StoreLoadFailed && Presets.Items.Count > 0;

        PresetListItemViewModel target = connected
            ? Presets.FindCurrentMatch() ?? Presets.CustomItem
            : Presets.CustomItem;
        _quickSelectionGuard = true;
        try
        {
            QuickSelectedPreset = target;
            OnPropertyChanged(nameof(QuickSelectedPreset));
            QuickDisplayRevision++;
        }
        finally
        {
            _quickSelectionGuard = false;
        }
    }

    /// <summary>Shared preset application flow for the presets page and the Main-page
    /// quick selector: flush queued edits → preflight → D04 confirmation →
    /// session group write → per-field journal + honest partial reporting →
    /// re-apply the actual device snapshot everywhere. No Save is sent.</summary>
    private async Task ApplyPresetFlowAsync(DevicePreset preset)
    {
        if (_session is null || _presetOperationInProgress)
        {
            return;
        }

        try
        {
            if (!await FlushPendingEditsAsync())
            {
                Presets.SetStatus("Page_Presets_Error_FlushFailed", "error");
                Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgPresetFlushFailed", DateTimeOffset.Now);
                return;
            }

            Guid generation = _session.CurrentGeneration;
            PresetPreflightResult? preflight = _session.EvaluatePreset(preset);
            if (preflight is null)
            {
                return; // disconnected between flush and evaluation
            }

            if (!preflight.CanApply)
            {
                string blockedLabels = string.Join(", ", preflight.Fields
                    .Where(f => f.Kind == PresetFieldKind.Blocked)
                    .Select(f => Presets.Rows.First(r => r.Field == f.Field).LabelText));
                Presets.SetStatus("Page_Presets_Blocked", "error", blockedLabels);
                Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgPresetPreflightDenied", DateTimeOffset.Now, blockedLabels);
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

            _presetOperationInProgress = true;
            NotifyPresetCommands();
            ApplyEditorLock();
            RefreshSaveState();
            try
            {
                PresetApplyResult result = await Task.Run(() => _session.TryApplyPreset(preset, generation));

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
                        DiagLevel level = write.Outcome is SettingsWriteOutcome.Denied
                            or SettingsWriteOutcome.StaleSnapshot
                            or SettingsWriteOutcome.ConfirmationDenied
                            or SettingsWriteOutcome.Busy
                            or SettingsWriteOutcome.IncompatibleSnapshot
                            ? DiagLevel.Warn
                            : DiagLevel.Error;
                        Diagnostics.AddFormattedEntry(level, "Diag_MsgWriteRejected", DateTimeOffset.Now,
                            write.Field.ToString(), write.ExpectedBefore?.ToString() ?? "—", write.TargetValue?.ToString() ?? "—",
                            $"{write.Outcome}: {write.Detail}");
                    }
                }

                switch (result.Outcome)
                {
                    case PresetApplyOutcome.Applied:
                        Presets.SetStatus("Diag_MsgPresetApplied", "ok", preset.Name);
                        Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgPresetApplied", DateTimeOffset.Now, preset.Name);
                        SetSaveStatus(string.Empty, "neutral");
                        break;
                    case PresetApplyOutcome.NoChanges:
                        Presets.SetStatus("Page_Presets_AlreadyMatches", "ok");
                        Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgPresetAlreadyMatches", DateTimeOffset.Now);
                        break;
                    case PresetApplyOutcome.PartiallyApplied:
                    {
                        int applied = result.Results.Count(r => r.Outcome == SettingsWriteOutcome.AppliedVerified);
                        int total = preflight.WriteOperations.Count;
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
            RefreshQuickPresetState();
        }
    }

    public bool CanResetCenter => !_centerInProgress && _session?.State == SessionConnectionState.Connected;

    /// <summary>Reset Center (0x04, RAM-only): one protected generic command, no Save.</summary>
    [RelayCommand(CanExecute = nameof(CanResetCenter))]
    private async Task ResetCenterAsync()
    {
        if (_session is null || _centerInProgress)
        {
            return;
        }
        Guid generation = _session.CurrentGeneration;
        _centerInProgress = true;
        ResetCenterCommand.NotifyCanExecuteChanged();
        try
        {
            GenericCommandResult result = await Task.Run(() => _session.TryResetCenter(generation));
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
                SetSaveStatus(Loc["Footer_SaveFailed"], "error");
            }
        }
        finally
        {
            _centerInProgress = false;
            ResetCenterCommand.NotifyCanExecuteChanged();
            RefreshSaveState();
        }
    }

    public bool CanRebootDevice => !_rebootInProgress && _session?.State == SessionConnectionState.Connected;

    /// <summary>Reboot (0x01, no Save): owner confirmation first (with an unsaved-changes
    /// warning when dirty), then exactly one protected generic command.</summary>
    [RelayCommand(CanExecute = nameof(CanRebootDevice))]
    private async Task RebootDeviceAsync()
    {
        if (_session is null || _rebootInProgress)
        {
            return;
        }
        string message = HasSessionChanges() ? Loc["Dialog_RebootUnsavedMessage"] : Loc["Dialog_RebootMessage"];
        Guid generation = _session.CurrentGeneration;
        var dialog = new Views.ConfirmDialog(Loc["Footer_Reboot"], message, Loc["Common_Apply"], Loc["Common_Cancel"]);
        if (Application.Current?.MainWindow is not null)
        {
            dialog.Owner = Application.Current.MainWindow;
        }
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        _rebootInProgress = true;
        RebootDeviceCommand.NotifyCanExecuteChanged();
        try
        {
            GenericCommandResult result = await Task.Run(() => _session.TryReboot(generation));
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
            RebootDeviceCommand.NotifyCanExecuteChanged();
            RefreshSaveState();
        }
    }

    /// <summary>Main-page MotionRange segment (360/540/720/900): sets the single
    /// Effects.MotionRange source so both pages stay in sync through the writer.</summary>
    [RelayCommand]
    private void SetMotionRangeSegment(string? parameter)
    {
        if (double.TryParse(parameter, System.Globalization.NumberStyles.Integer, CultureInfo.InvariantCulture, out double value))
        {
            Effects.MotionRange = value;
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

    private void RefreshSaveState()
    {
        // Save & Reboot availability (original-Setup parity, owner decision
        // 2026-12-12): active whenever a supported controller is connected with
        // settings successfully read and no conflicting operation is running —
        // regardless of whether this session changed anything (device RAM may
        // hold changes from previous sessions). Session-change tracking above
        // remains for save-result verification and the Reboot warning.
        bool available = _session is not null
            && _session.State == SessionConnectionState.Connected
            && _session.Snapshot is not null
            && _session.BaselineSnapshot is not null
            && FirmwareCompatibility.IsHardwareProvenTuple(_session.Snapshot.Firmware)
            && !_saveInProgress && !_editInProgress && !_presetOperationInProgress
            && !_centerInProgress && !_rebootInProgress && !_dfuInProgress;
        SaveEnabled = available;
        SavePendingCommand.NotifyCanExecuteChanged();
        NotifyPresetCommands();
        RefreshQuickPresetState();

        // Footer status derivation (priority: error transient > deferred
        // staging > unsaved session changes): derived from live session state
        // on every refresh, so it survives page switches and clears exactly
        // when the underlying condition ends (saved, cancelled, rebooted or
        // disconnected). "warn" is a derived kind like "neutral"; "error" and
        // "ok" (Saved) transients are never overwritten here. A failed Save
        // keeps the session-change flag (nothing is cleared on failure), so
        // the unsaved indication returns as soon as the error transient ends.
        if (!_saveInProgress && SaveStatusKind is "neutral" or "warn" && _session is not null)
        {
            if (_session.HasPendingDeferred)
            {
                SetSaveStatus(Loc["Footer_DeferredPending"], "neutral");
            }
            else if (HasSessionChanges())
            {
                SetSaveStatus(Loc["Footer_UnsavedChanges"], "warn");
            }
            else if (SaveStatusText == Loc["Footer_DeferredPending"]
                || SaveStatusText == Loc["Footer_UnsavedChanges"])
            {
                SetSaveStatus(string.Empty, "neutral");
            }
        }
    }

    [RelayCommand]
    private void SetLanguage(string tag)
    {
        Loc.SetLanguage(tag);
        OnPropertyChanged(nameof(IsRussian));
        OnPropertyChanged(nameof(IsEnglish));
        _saveLanguage(Loc.LanguageTag);
    }

    private void SelectPage(string key, bool persist)
    {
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
        => RunOnUiThread(() => _expectedDisconnectKind = e.Kind);

    private void OnExpectedReconnectTimeout(object? sender, ExpectedDisconnectEventArgs e)
        => RunOnUiThread(() =>
        {
            _expectedDisconnectKind = null;
            Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgExpectedReconnectTimeout", DateTimeOffset.Now, e.Kind.ToString());
            Diagnostics.RefreshCounters(_session?.Counters, 0);
        });

    private void OnSessionTelemetry(object? sender, DeviceState state) =>
        ApplyTelemetry(state, DateTimeOffset.UtcNow);

    private void RefreshSessionState()
    {
        if (_session is null)
        {
            return;
        }

        bool connected = _session.State == SessionConnectionState.Connected;
        var now = DateTimeOffset.Now;
        if (!connected)
        {
            _engineeringConfirmed = false; // shared engineering confirmation is per-connection
        }

        if (connected && !_wasConnected)
        {
            _expectedDisconnectKind = null;
            _engineeringConfirmed = false;
            Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgDeviceDetected", now);
            Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgUsbConnected", now);
            Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgSettingsRead", now);
            Diagnostics.AddEntry(DiagLevel.Info, "Diag_MsgTelemetryStarted", now);
        }
        else if (!connected && _wasConnected)
        {
            if (_expectedDisconnectKind is { } kind)
            {
                _expectedDisconnectKind = null;
                Diagnostics.AddFormattedEntry(DiagLevel.Info, "Diag_MsgExpectedDisconnect", now, kind.ToString());
            }
            else
            {
                Diagnostics.AddEntry(DiagLevel.Warn, "Diag_MsgDisconnected", now);
            }
        }

        _wasConnected = connected;
        IsDeviceConnected = connected;
        Diagnostics.IsConnected = connected;
        SwitchToDfuCommand.NotifyCanExecuteChanged();
        ResetCenterCommand.NotifyCanExecuteChanged();
        RebootDeviceCommand.NotifyCanExecuteChanged();
        // Always re-apply: on disconnect this clears page values to dashes,
        // cancels queued edits and disables all editors (E8.6 disconnected state).
        ShowSnapshot(_session.Snapshot);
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
        _applyingSnapshot = true;
        _confirmedSnapshot = snapshot;
        Diagnostics.ApplySnapshot(snapshot);
        if (snapshot is null)
        {
            // Disconnect: cancel queued (not yet sent) immediate edits so stale
            // values can never be transmitted after a later reconnect. Deferred
            // operation state intentionally survives (boot-verify on reconnect).
            _pendingEdits.Clear();
            _inFlightEdits.Clear();
            _editTimer?.Stop();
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
        // RC-E: "Saved" is earned, never assumed. Only a snapshot from a NEW
        // connection generation (the post-Save reboot) can resolve the pending
        // verification, and only when fingerprints AND every expected persisted
        // value match the actual device values. Same-generation snapshots leave
        // the verification pending; a mismatch is a visible save failure.
        if (_pendingSaveVerification is { } pending
            && _session is not null
            && _session.CurrentGeneration != pending.Generation)
        {
            _pendingSaveVerification = null;
            _saveInProgress = false;
            bool fingerprintsOk = pending.SerialFingerprint is { Length: > 0 }
                && string.Equals(pending.SerialFingerprint, snapshot.DeviceSerialFingerprint, StringComparison.Ordinal)
                && string.Equals(pending.DeviceFingerprint, snapshot.DeviceIdFingerprint, StringComparison.Ordinal);
            bool valuesOk = fingerprintsOk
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
                Diagnostics.AddFormattedEntry(DiagLevel.Error, "Diag_MsgSaveFailed", DateTimeOffset.Now,
                    "Unconfirmed", "saved values mismatch after reconnect");
            }
        }
        ApplyEditorLock();
        RefreshSaveState();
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

    /// <summary>Records one telemetry sample (called from the session reader thread).</summary>
    public void ApplyTelemetry(DeviceState state) => ApplyTelemetry(state, DateTimeOffset.UtcNow);

    /// <summary>Records one telemetry sample with an explicit timestamp (tests).</summary>
    public void ApplyTelemetry(DeviceState state, DateTimeOffset timestamp)
    {
        lock (_samplesLock)
        {
            _lastPositionRaw = state.PositionRaw;
            _hasTelemetry = true;
            _samples.Enqueue(new FfbSample(timestamp, TelemetryMath.TorquePercent(state.TorqueRaw)));
            PruneSamplesLocked(timestamp);
        }
    }

    /// <summary>Refreshes live angle/graph from buffered telemetry (UI timer tick, ~30 FPS).</summary>
    public void RefreshLiveValues()
    {
        FfbSample[] snapshot;
        double rateHz = 0;
        lock (_samplesLock)
        {
            if (_samples.Count == 0)
            {
                GraphSamples = [];
                AngleText = "—";
                LiveAngleDegrees = 0;
                Diagnostics.RefreshCounters(_session?.Counters, 0);
                return;
            }

            DateTimeOffset newest = _samples.Last().Timestamp;
            PruneSamplesLocked(newest);
            snapshot = [.. _samples];
            rateHz = snapshot.Count(s => newest - s.Timestamp <= TimeSpan.FromSeconds(5)) / 5.0;
        }

        Diagnostics.RefreshCounters(_session?.Counters, rateHz);

        GraphSamples = snapshot;

        double? angle = _hasTelemetry
            ? TelemetryMath.AngleDegrees(_lastPositionRaw, MotionRangeValue is { } mr ? (long)mr : null)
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

    private void PruneSamplesLocked(DateTimeOffset newest)
    {
        while (_samples.Count > 0 && newest - _samples.Peek().Timestamp > GraphWindow)
        {
            _samples.Dequeue();
        }
    }

    private void RefreshValueTexts()
    {
        MotionValueText = MotionRangeValue is { } mr ? $"{(long)mr}°" : "—";
        TotalValueText = HasTotalEffectValue ? $"{(long)TotalEffectValue}%" : "—";
        PowerValueText = HasPowerLimitValue ? $"{(long)PowerLimitValue}%" : "—";
        EstimateText = HasPowerLimitValue
            ? $"≈{TelemetryMath.EstimateTorqueNm(MotorMaxTorqueNm, (long)PowerLimitValue).ToString("0.#", CultureInfo.CurrentUICulture)} {Loc["Unit_Nm"]}"
            : "—";
        OnPropertyChanged(nameof(WheelMotionRange));
    }

    private void RunOnUiThread(Action action)
    {
        if (Application.Current is null || Application.Current.Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            Application.Current.Dispatcher.BeginInvoke(action);
        }
    }
}
