using System.ComponentModel;
using System.Globalization;
using System.Windows;
using FFBeast.Core.Session;
using FFBeast.HidSharpTransport;
using RacingHub.App.Input;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingPedals.Core;
using RacingPedals.SerialTransport;

namespace RacingHub.App;

/// <summary>Outcome of one atomic settings write attempt under the settings gate.</summary>
internal readonly record struct SettingsSaveResult(bool Success, string? Error, IReadOnlyList<string> Warnings);

/// <summary>
/// E8.1 composition root: settings -> localization -> view model -> shell window.
/// High Contrast picks the system-color dictionary under the same keys (Q9).
/// </summary>
public partial class App : Application
{
    private FFBeastSession? _session;
    private CancellationTokenSource? _sessionLoopCts;
    private PedalSession? _pedalsSession;
    private CancellationTokenSource? _pedalsLoopCts;
    private SingleInstanceGuard? _singleInstance;

    private AppSettings _settings = new();
    private readonly object _settingsGate = new();
    private bool _settingsWriteBlocked;
    private MainViewModel? _viewModel;
    private bool _closePending;
    private bool _exitRequested;
    private bool _sessionEnding;
    private bool _firstRunPending;
    private TrayIcon? _trayIcon;
    private AutoApplyNotifier? _autoApplyNotifier;
    private RawKeyboardService? _rawKeyboardInput;
    private RawHidService? _rawHidInput;

    // E18.1: game process watcher (filtered polling, gated by the persisted
    // AutoApplyProfiles flag — the toggle itself is activated in E18.2, so
    // the watcher stays idle until then unless the saved setting is true).
    // _watchedGames is an immutable snapshot rebuilt on the UI thread from
    // the games list; the watcher loop only reads it.
    private GameProcessWatcher? _gameWatcher;
    private CancellationTokenSource? _gameWatcherCts;
    private bool _gameWatcherLoopStarted;
    private volatile IReadOnlyList<WatchedGame> _watchedGames = [];

    public LocalizationService Localization { get; private set; } = null!;

    internal enum RecoveryChoice
    {
        Restore,
        Defaults,
        Exit,
    }

    /// <summary>E21.1 D-03: maps the explicit dialog outcome to a recovery
    /// action. Only an explicit button click may restore or install defaults;
    /// dismissing the window (X / Esc / Alt+F4) always exits without touching
    /// any file.</summary>
    internal static RecoveryChoice MapRecoveryDialogOutcome(ConfirmDialogOutcome outcome, bool hasBackup)
        => outcome switch
        {
            ConfirmDialogOutcome.Confirmed => hasBackup ? RecoveryChoice.Restore : RecoveryChoice.Defaults,
            ConfirmDialogOutcome.Cancelled => hasBackup ? RecoveryChoice.Defaults : RecoveryChoice.Exit,
            _ => RecoveryChoice.Exit,
        };

    /// <summary>D-23: startup language before the runtime LocalizationService
    /// exists — valid stored settings/backup keep their language, otherwise the
    /// Windows UI culture decides (RU only for Russian Windows, else EN).</summary>
    internal static string ResolveStartupLanguage(AppSettingsLoadResult load, string? windowsCultureName)
    {
        if (load.Status == AppSettingsLoadStatus.Ok
            || (load.Status == AppSettingsLoadStatus.Corrupt && load.HasValidBackup))
        {
            return LocalizationService.Normalize(load.Settings.Language).Name;
        }

        return LocalizationService.SelectInitialLanguage(windowsCultureName);
    }

    /// <summary>D-22: while the first-run Welcome dialog is open, language
    /// changes stay in memory; CompleteFirstRun persists language and the
    /// completion flag atomically through the existing settings gate.</summary>
    internal static bool ApplyLanguageSetting(
        AppSettings settings,
        string language,
        bool firstRunPending,
        Func<Action<AppSettings>, bool> persist)
    {
        if (firstRunPending)
        {
            settings.Language = language;
            return true;
        }

        return persist(s => s.Language = language);
    }

    /// <summary>D-28: hide the main window from the very first Show only when
    /// StartInTray applies, no Welcome dialog owns the screen, writes are not
    /// blocked and a tray icon actually exists.</summary>
    internal static bool ShouldHideMainWindowOnStartup(
        AppSettingsLoadStatus status,
        bool needsWelcome,
        bool settingsWriteBlocked,
        bool startInTrayOption,
        bool trayIconAvailable)
        => !needsWelcome
            && status is AppSettingsLoadStatus.Ok or AppSettingsLoadStatus.Missing
            && !settingsWriteBlocked
            && ShouldHideForTray(startInTrayOption, trayIconAvailable);

    protected override void OnStartup(StartupEventArgs e)
    {
        // Fix5-fix1: exactly one Racing Hub process per session, across all
        // builds. A second launch activates the existing window and exits
        // before any window/session/HID activity (no concurrent
        // deferred-state access). Order: window/process check first (covers
        // pre-guard builds already running), then the named mutex (covers
        // simultaneous guard-build launches before any window exists).
        if (ExistingInstanceFinder.TryActivateExisting())
        {
            Shutdown();
            return;
        }
        if (!SingleInstanceGuard.TryAcquire(out SingleInstanceGuard? guard))
        {
            SingleInstanceGuard.SignalExisting();
            Shutdown();
            return;
        }
        _singleInstance = guard;

        base.OnStartup(e);

        // Resource dictionaries are always merged here (audit A P1): the
        // normal-startup path needs them for MainWindow just as much as the
        // recovery dialogs below need them.
        var colorsUri = new Uri(
            SystemParameters.HighContrast
                ? "pack://application:,,,/Resources/ColorsHC.xaml"
                : "pack://application:,,,/Resources/Colors.xaml",
            UriKind.Absolute);
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = colorsUri });
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Resources/Typography.xaml", UriKind.Absolute),
        });
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Resources/Geometry.xaml", UriKind.Absolute),
        });
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Resources/Styles/Icons.xaml", UriKind.Absolute),
        });
        var elevationUri = new Uri(
            SystemParameters.HighContrast
                ? "pack://application:,,,/Resources/ElevationHC.xaml"
                : "pack://application:,,,/Resources/Elevation.xaml",
            UriKind.Absolute);
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = elevationUri });
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Resources/Controls.xaml", UriKind.Absolute),
        });

        AppSettingsLoadResult load = AppSettingsStore.LoadWithRecovery();
        string startupLanguage = ResolveStartupLanguage(load, CultureInfo.CurrentUICulture.Name);
        _settings = load.Settings;
        _settingsWriteBlocked = load.Status is AppSettingsLoadStatus.UnsupportedSchema or AppSettingsLoadStatus.ReadError;

        if (load.Status is AppSettingsLoadStatus.Corrupt or AppSettingsLoadStatus.ReadError or AppSettingsLoadStatus.UnsupportedSchema)
        {
            string title = LocalizationService.GetString("Recovery_Title", startupLanguage);
            string ok = LocalizationService.GetString("Recovery_Ok", startupLanguage);
            if (load.Status == AppSettingsLoadStatus.UnsupportedSchema)
            {
                _settings = new AppSettings { Language = startupLanguage };
                _settingsWriteBlocked = true;
                ShowInfoDialog(
                    title,
                    LocalizationService.GetString("Recovery_UnsupportedMessage", startupLanguage),
                    ok);
            }
            else if (load.Status == AppSettingsLoadStatus.ReadError)
            {
                // We could not preserve/read the main file safely; do not install
                // over it. Use defaults (or a valid backup in memory) but block writes.
                _settings = load.HasValidBackup ? load.Settings : new AppSettings { Language = startupLanguage };
                _settingsWriteBlocked = true;
                ShowInfoDialog(
                    title,
                    LocalizationService.GetString("Recovery_ReadErrorMessage", startupLanguage),
                    ok);
            }
            else // Corrupt
            {
                RecoveryChoice choice = ShowSettingsRecoveryDialog(load, startupLanguage);
                if (choice == RecoveryChoice.Exit)
                {
                    Shutdown();
                    return;
                }

                if (choice == RecoveryChoice.Restore && load.BackupPath is not null)
                {
                    if (AppSettingsStore.RestoreBackup(load.BackupPath, AppSettingsStore.DefaultPath, out string? restoreError))
                    {
                        _settings = load.Settings;
                        _settingsWriteBlocked = false;
                        // D1 fix: Restore installs the backup bytes, which may
                        // predate the E15.1 flag — persist the completion
                        // inference immediately so the main file does not lag.
                        _settings.HasCompletedFirstRun = true;
                        if (!TryUpdateSettings(s => s.HasCompletedFirstRun = true))
                        {
                            _settingsWriteBlocked = true;
                            ShowInfoDialog(
                                title,
                                LocalizationService.GetString("Recovery_RestoreSaveFailedMessage", startupLanguage),
                                ok);
                        }
                    }
                    else
                    {
                        _settings = load.Settings;
                        _settingsWriteBlocked = true;
                        string message = string.Format(
                            CultureInfo.InvariantCulture,
                            LocalizationService.GetString("Recovery_RestoreFailedMessage", startupLanguage),
                            restoreError ?? LocalizationService.GetString("Recovery_UnknownError", startupLanguage));
                        ShowInfoDialog(title, message, ok);
                    }
                }
                else
                {
                    // D-23: defaults preserve the resolved startup language
                    // instead of resetting an English profile to Russian.
                    _settings = new AppSettings { Language = startupLanguage };
                    // E15.3: a recovered profile is an existing user — the
                    // welcome must never show for it, including via this file.
                    _settings.HasCompletedFirstRun = true;
                    if (AppSettingsStore.InstallRecoveredSettings(_settings, AppSettingsStore.DefaultPath, out string? installError))
                    {
                        _settingsWriteBlocked = false;
                    }
                    else
                    {
                        _settingsWriteBlocked = true;
                        string message = string.Format(
                            CultureInfo.InvariantCulture,
                            LocalizationService.GetString("Recovery_DefaultsInstallFailedMessage", startupLanguage),
                            installError ?? LocalizationService.GetString("Recovery_UnknownError", startupLanguage));
                        ShowInfoDialog(title, message, ok);
                    }
                }
            }
        }

        if (load.Status == AppSettingsLoadStatus.Missing)
        {
            // E15.3 preselect (owner decision): Russian Windows UI -> RU,
            // everything else -> EN. Read the raw thread culture before
            // LocalizationService applies its own; only the in-memory value
            // is set here, the file is written on first-run completion.
            _settings.Language = startupLanguage;
        }
        else
        {
            // E15.3: any existing profile (update, .bak restore, corrupt
            // recovery) has completed first run by definition. In-memory
            // only here; the next normal save persists the flag.
            _settings.HasCompletedFirstRun = true;
        }

        bool needsWelcome = FirstRunPolicy.NeedsWelcome(load.Status, _settings.HasCompletedFirstRun);
        _firstRunPending = needsWelcome;

        var localization = new LocalizationService(_settings.Language);
        Localization = localization;

        var noAutoConnect = Environment.GetEnvironmentVariable("RACINGHUB_NO_AUTOCONNECT") == "1";
        _session = noAutoConnect ? null : new FFBeastSession(new HidSharpTransport());
        _pedalsSession = noAutoConnect ? null : new PedalSession(
            new SerialPedalsTransport(),
            () => _settings.PedalsLastPortName,
            port => TryUpdateSettings(s => s.PedalsLastPortName = port));

        _viewModel = new MainViewModel(
            localization,
            // NAV-01: always start on Home; the saved page is ignored and page
            // changes are not persisted (window/language settings still are).
            StartupNavigation.ResolveInitialPage(_settings.SelectedPage),
            _ => { },
            language => ApplyLanguageSetting(
                _settings,
                language,
                _firstRunPending,
                mutate => TryUpdateSettings(mutate)),
            _session,
            pedalsSession: _pedalsSession,
            initialAppSettings: _settings,
            saveAppSetting: SaveAppSetting,
            saveWheelCenterAssignments: SaveWheelCenterAssignments,
            saveGames: TrySaveGamesWithConsent);

        // E16.1: expose modal/native dialog state to the shared admission guard.
        _viewModel.HasBlockingDialogProvider = HasModalDialog;

        // E18.5: system notification on successful automatic preset apply —
        // only while the main window is minimized or hidden in the tray.
        _autoApplyNotifier = new AutoApplyNotifier(
            () => MainWindow is not { } mainWindow
                || !mainWindow.IsVisible
                || mainWindow.WindowState == WindowState.Minimized,
            (title, text) =>
            {
                EnsureTrayIcon();
                SyncTrayVisibility(WantsTrayIcon());
                return _trayIcon?.ShowNotification(title, text) ?? false;
            },
            Localization);
        _viewModel.AutoPresetApplied += OnAutoPresetApplied;

        if (load.Warnings.Count > 0)
        {
            foreach (string warning in load.Warnings)
            {
                _viewModel.Diagnostics.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgSettingsWarning", DateTimeOffset.Now, warning);
            }
        }

        if (_settingsWriteBlocked)
        {
            _viewModel.ShowFooterNotification("Footer_SettingsBlocked");
        }

        var window = new MainWindow
        {
            DataContext = _viewModel,
        };
        window.ApplyWindowSettings(_settings);
        window.Closing += OnWindowClosing;
        window.Closed += OnMainWindowClosed;
        window.StateChanged += OnMainWindowStateChanged;

        _viewModel.ActiveOperationChanged += OnActiveOperationChanged;
        _viewModel.Pedals.ActiveOperationChanged += OnActiveOperationChanged;

        MainWindow = window;

        // D-28 / E21.3 D-11: tray icon availability is known before the
        // first Show so StartInTray can avoid a visible flash without timers.
        UpdateTrayIconVisibility();
        bool hideOnStart = ShouldHideMainWindowOnStartup(
            load.Status,
            needsWelcome,
            _settingsWriteBlocked,
            _settings.StartInTray,
            _trayIcon is not null);

        // E15.3: on a clean install the greeting must appear over the main
        // window, centered on it, and the main window stays non-interactive
        // until the dialog closes. The window is shown (disabled) first so
        // CenterOwner can center on it; session loops start only after it.
        if (needsWelcome)
        {
            window.IsEnabled = false;
            window.Show();

            var dialog = new WelcomeDialog
            {
                DataContext = _viewModel,
                Owner = window,
            };
            dialog.ShowDialog();
            CompleteFirstRun(dialog);

            window.IsEnabled = true;
        }
        else if (hideOnStart)
        {
            // D-28: show without activation and hide synchronously before any
            // further initialization, so the start-in-tray launch has no
            // visible window flash and adds no timers/delays.
            window.ShowActivated = false;
            window.Show();
            window.Hide();
        }
        else
        {
            window.Show();
        }

        // E16.3: Raw Input keyboard sink on the existing main-window HWND
        // (no focus capture, no input suppression). Registration follows the
        // assignment/capture state through the settings change subscription.
        _rawKeyboardInput = new RawKeyboardService(
            new System.Windows.Interop.WindowInteropHelper(window).Handle,
            _viewModel.Settings,
            RequestCenterFromKeyboard,
            ReportRawInputRegistrationFailure);
        _rawKeyboardInput.Attach();
        _rawHidInput = new RawHidService(
            new System.Windows.Interop.WindowInteropHelper(window).Handle,
            _viewModel.Settings,
            RequestCenterHoldBegin,
            RequestCenterHoldRelease,
            ReportRawHidRegistrationFailure);
        _rawHidInput.Attach();
        _viewModel.Settings.PropertyChanged += OnSettingsPropertyChanged;

        // E15.2: registry truth follows the persisted setting (also repairs
        // a portable folder moved since last launch). Skipped while writes
        // are blocked — the in-memory defaults must not touch the Run key.
        if (!_settingsWriteBlocked)
        {
            ReconcileAutostart();
        }

        if (_session is not null)
        {
            _sessionLoopCts = new CancellationTokenSource();
            _ = _session.RunReconnectLoopAsync(_sessionLoopCts.Token);
        }

        if (_pedalsSession is not null)
        {
            _pedalsSession.Start();
            _pedalsLoopCts = new CancellationTokenSource();
            _ = _pedalsSession.RunReconnectLoopAsync(_pedalsLoopCts.Token);
        }

        // E18.1/E18.2: create the game process watcher and enable it from
        // the persisted AutoApplyProfiles value (Settings mirror initialized
        // from the loaded settings). Runtime toggles re-sync through
        // SyncGameWatcherEnabled after each successful gate save.
        _gameWatcher = new GameProcessWatcher(
            WindowsProcessPathSource.Snapshot,
            () => _watchedGames);
        _gameWatcher.RunningGamesChanged += OnGameRunningGamesChanged;
        _gameWatcher.LaunchEdgeDetected += OnGameLaunchEdgeDetected;
        _viewModel.Games.EntriesChanged += OnGamesEntriesChangedForWatcher;
        RefreshWatchedGames();
        _gameWatcher.SetEnabled(_viewModel.Settings.AutoApplyProfiles);
        RefreshGameWatcherLoop();

        // E15.2: start-in-tray applies to every launch, but never right
        // after a recovery/unsupported-settings dialog this session (the
        // user must not see the app vanish) and never while writes are blocked.
        // E21.3 D-11: without a created tray icon the main window stays visible.
        if (load.Status is AppSettingsLoadStatus.Ok or AppSettingsLoadStatus.Missing
            && !_settingsWriteBlocked
            && ShouldHideForTray(_settings.StartInTray, _trayIcon is not null))
        {
            HideMainWindow();
        }

        _singleInstance?.Listen(() =>
            Dispatcher.BeginInvoke(new Action(ActivateMainWindow)));
    }

    /// <summary>E15.3 completion, shared by the start button and by
    /// X/Esc dismissal: language + completion flag are persisted through
    /// the single settings gate first. On a write failure the language
    /// stays in memory (the gate's mutate-then-save semantics), the four
    /// options are not activated at all, and the existing E13 footer/journal
    /// notification from the gate applies — startup is never blocked.
    /// On success and only for the start button, the chosen options are
    /// then applied through the existing SettingsViewModel setters
    /// (single gate + autostart/tray side effects, per-flag rollback).
    /// Dismissal always leaves the options off.</summary>
    private void CompleteFirstRun(WelcomeDialog dialog)
    {
        if (_viewModel is null)
        {
            return;
        }

        try
        {
            bool accepted = dialog.DialogResult == true;
            bool saved = TryUpdateSettings(s =>
            {
                s.Language = Localization.LanguageTag;
                s.HasCompletedFirstRun = true;
                if (!accepted)
                {
                    s.StartWithWindows = false;
                    s.StartInTray = false;
                    s.MinimizeToTray = false;
                    s.CloseToTray = false;
                }
            });

            if (!saved || !accepted)
            {
                return;
            }

            _viewModel.Settings.StartWithWindows = dialog.StartWithWindows;
            _viewModel.Settings.StartInTray = dialog.StartInTray;
            _viewModel.Settings.MinimizeToTray = dialog.MinimizeToTray;
            _viewModel.Settings.CloseToTray = dialog.CloseToTray;
        }
        finally
        {
            // D-22: normal persistence applies from this point on even when
            // the first-run save failed (the next normal save retries).
            _firstRunPending = false;
        }
    }

    private RecoveryChoice ShowSettingsRecoveryDialog(AppSettingsLoadResult load, string languageTag)
    {
        bool hasBackup = load.HasValidBackup && load.BackupPath is not null;
        string title = LocalizationService.GetString("Recovery_Title", languageTag);
        string message = LocalizationService.GetString(
            hasBackup ? "Recovery_DamagedWithBackupMessage" : "Recovery_DamagedNoBackupMessage",
            languageTag);
        string confirm = LocalizationService.GetString(
            hasBackup ? "Recovery_Restore" : "Recovery_UseDefaults",
            languageTag);
        string cancel = LocalizationService.GetString(
            hasBackup ? "Recovery_UseDefaults" : "Recovery_Exit",
            languageTag);

        // E21.1 D-03: explicit outcome; X/Esc/Alt+F4 dismiss the dialog and
        // exit without changing the main file, .bak or any other data.
        var dialog = new ConfirmDialog(title, message, confirm, cancel,
            showWarningIcon: true, compact: true, escapeDismisses: true);
        dialog.ShowDialog();
        return MapRecoveryDialogOutcome(dialog.Outcome, hasBackup);
    }

    private void ShowInfoDialog(string title, string message, string okText)
    {
        var dialog = new TextInfoDialog(title, message, okText, compact: true);
        dialog.ShowDialog();
    }

    /// <summary>E15.1: applies one named behavior flag inside the settings gate.
    /// Returns false for an unknown setting name (E18.2 fix: the previous
    /// switch had no default, so an unknown name silently succeeded through
    /// the gate without changing anything). Internal for direct tests.</summary>
    internal static bool ApplyAppSetting(AppSettings settings, string name, bool value)
    {
        switch (name)
        {
            case nameof(AppSettings.StartWithWindows):
                settings.StartWithWindows = value;
                return true;
            case nameof(AppSettings.StartInTray):
                settings.StartInTray = value;
                return true;
            case nameof(AppSettings.MinimizeToTray):
                settings.MinimizeToTray = value;
                return true;
            case nameof(AppSettings.CloseToTray):
                settings.CloseToTray = value;
                return true;
            case nameof(AppSettings.AutoApplyProfiles):
                settings.AutoApplyProfiles = value;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// E15.2: the settings-page write path. The flag is persisted through the
    /// single gate first; only a successful write applies its side effect
    /// (HKCU Run registration for autostart, icon visibility for tray
    /// options). If registration fails, the previous value is persisted back
    /// and the failure is reported through the existing E13 footer/journal
    /// paths, so the UI never shows a false enabled autostart state.
    /// </summary>
    private bool SaveAppSetting(string name, bool value)
    {
        // E18.2 fix: reject unknown setting names up front (probe on a
        // throwaway copy) instead of letting the gate report success for a
        // change that was never applied anywhere.
        if (!ApplyAppSetting(new AppSettings(), name, value))
        {
            return false;
        }

        // B-1 fix: a transient file failure leaves the mutation applied in
        // memory (E13 semantics for other settings). For these bool flags that
        // would let a later whole-object save persist a value whose side
        // effect never ran (and tray decisions read the in-memory copy). Roll
        // the in-memory flag back inside the same settings-gate critical
        // section (no-op when writes were blocked, where nothing mutated).
        if (!TryUpdateSettings(
                s => ApplyAppSetting(s, name, value),
                rollback: s => ApplyAppSetting(s, name, !value)))
        {
            return false;
        }

        if (name == nameof(AppSettings.StartWithWindows))
        {
            bool sideOk;
            string? sideError;
            if (value)
            {
                sideOk = AutostartRegistration.TryRegister(out sideError);
            }
            else
            {
                sideOk = AutostartRegistration.TryUnregister(out sideError);
            }

            if (!sideOk)
            {
                // B-2 fix: if the reverting write also fails, freeze further
                // settings writes for this session so no later whole-object
                // save can legitimize the inconsistent state; startup
                // reconciliation converges it on the next launch.
                if (!TryUpdateSettings(s => ApplyAppSetting(s, name, !value)))
                {
                    lock (_settingsGate)
                    {
                        _settingsWriteBlocked = true;
                    }
                }

                NotifySettingsSaveFailed(sideError ?? "autostart");
                return false;
            }
        }
        else if (name == nameof(AppSettings.StartInTray)
            || name == nameof(AppSettings.MinimizeToTray)
            || name == nameof(AppSettings.CloseToTray))
        {
            UpdateTrayIconVisibility();
        }
        else if (name == nameof(AppSettings.AutoApplyProfiles))
        {
            // E18.2: reached only after the value was persisted through the
            // gate, so the watcher always follows the saved state — a
            // failed save above already returned false with the watcher
            // untouched (and the VM mirror rolled back by SetOption).
            SyncGameWatcherEnabled(value);
        }

        return true;
    }

    /// <summary>
    /// E16.2: persists both wheel-centering assignments atomically through the
    /// single settings gate. The previous in-memory values are captured inside
    /// the gate mutation (so a blocked write mutates nothing) and restored
    /// under the same gate when the write fails, mirroring the bool-flag
    /// rollback in <see cref="SaveAppSetting"/>. Both assignments take runtime
    /// effect through the Raw Input Sync subscription (keyboard E16.3, HID
    /// controller E16.4).
    /// </summary>
    private bool SaveWheelCenterAssignments(string? keyboard, string? deviceId, int? button)
    {
        string? previousKeyboard = null;
        string? previousDeviceId = null;
        int? previousButton = null;

        return TryUpdateSettings(
            s =>
            {
                previousKeyboard = s.WheelCenterKeyboardHotkey;
                previousDeviceId = s.WheelCenterControllerDeviceId;
                previousButton = s.WheelCenterControllerButton;
                s.WheelCenterKeyboardHotkey = keyboard;
                s.WheelCenterControllerDeviceId = deviceId;
                s.WheelCenterControllerButton = button;
            },
            rollback: s =>
            {
                s.WheelCenterKeyboardHotkey = previousKeyboard;
                s.WheelCenterControllerDeviceId = previousDeviceId;
                s.WheelCenterControllerButton = previousButton;
            });
    }

    /// <summary>
    /// E17.2: persists the games list atomically through the single settings
    /// gate. Validation runs before any mutation; the previous in-memory list
    /// is captured inside the gate mutation and restored under the same gate
    /// when the write fails, mirroring <see cref="SaveWheelCenterAssignments"/>.
    /// </summary>
    private bool TrySaveGames(IReadOnlyList<GameEntry> games)
        => TrySaveGamesWithConsent(games);

    /// <summary>E18.4/E21.1: games-list save that drops stale Power Limit
    /// consents of bindings that changed inside the same settings-gate
    /// section; an explicit consent granted for the new binding in this same
    /// operation (consentPresetId == new binding) is preserved. The write and
    /// the invalidation are atomic and roll back together on failure.</summary>
    private bool TrySaveGamesWithConsent(IReadOnlyList<GameEntry> games)
    {
        if (!GameBindingRules.ValidateForSave(games, out _))
        {
            return false;
        }

        bool success = TrySaveGamesWithConsentCore(
            _settings,
            _settingsGate,
            () => _settingsWriteBlocked,
            () => _settingsWriteBlocked = true,
            games,
            TrySaveCurrentSettings,
            out string? error,
            out IReadOnlyList<string> warnings);
        ReportSettingsSaveOutcome(success, error, warnings, notifyOnError: true);
        return success;
    }

    /// <summary>E21.1 D-01: testable production core for the games-list save
    /// (validation + atomic settings-gate mutate/save/rollback with consent
    /// invalidation). Uses only the explicitly passed settings object, gate and
    /// save delegate — no App instance, no DefaultPath, no real profile.</summary>
    internal static bool TrySaveGamesWithConsentCore(
        AppSettings settings,
        object gate,
        Func<bool> isWriteBlocked,
        Action latchWriteBlocked,
        IReadOnlyList<GameEntry> games,
        Func<AppSettings, SettingsSaveResult> trySave,
        out string? error,
        out IReadOnlyList<string> warnings)
    {
        error = null;
        warnings = [];
        if (!GameBindingRules.ValidateForSave(games, out string? validationError))
        {
            error = validationError ?? "invalid";
            return false;
        }

        List<GameEntry>? previousGames = null;
        return TryUpdateSettingsCore(
            settings,
            gate,
            isWriteBlocked,
            latchWriteBlocked,
            s =>
            {
                previousGames = s.Games;
                s.Games = CloneGamesWithConsent(games);
                ApplyConsentInvalidation(s, previousGames);
            },
            trySave,
            rollback: s =>
            {
                s.Games = previousGames!;
            },
            out error,
            out warnings);
    }

    private static List<GameEntry> CloneGamesWithConsent(IReadOnlyList<GameEntry> games)
        => [.. games.Select(g => new GameEntry
        {
            Id = g.Id,
            Name = g.Name,
            ExecutablePath = g.ExecutablePath,
            PresetId = g.PresetId,
            // E18.4: consent travels with the binding; the diff below drops a
            // stale consent when the binding changes but keeps an explicit
            // consent issued for the new binding in this operation.
            PowerLimitConsentPresetId = g.PowerLimitConsentPresetId,
            PowerLimitConsentValue = g.PowerLimitConsentValue,
        })];

    /// <summary>E18.4/E21.1: inside the gate, drops the Power Limit consent of
    /// games whose binding changed, unless the entry already carries a consent
    /// explicitly granted for that new binding (consentPresetId == newId).
    /// The consent lives on the game entry (not a separate store), so the games
    /// write and the consent invalidation are one atomic save; rollback
    /// restores the previous settings list wholesale. Unchanged bindings keep
    /// their consent, including grants/revokes performed before this write.</summary>
    private static void ApplyConsentInvalidation(AppSettings settings, IReadOnlyList<GameEntry> previous)
    {
        for (int i = 0; i < settings.Games.Count; i++)
        {
            GameEntry game = settings.Games[i];
            if (game.PresetId is not { } newId)
            {
                continue;
            }

            GameEntry? old = previous.FirstOrDefault(p => p.Id == game.Id);
            if (old is null || old.PresetId != newId)
            {
                // A binding change invalidates a consent tied to the old
                // binding; an explicit consent for the new binding is valid.
                if (game.PowerLimitConsentPresetId != newId)
                {
                    game.PowerLimitConsentPresetId = null;
                    game.PowerLimitConsentValue = null;
                }
            }
        }
    }

    /// <summary>E16.3/E16.4: keep both Raw Input registrations in step with
    /// their assignments and the capture state (the only moments each sink may
    /// observe its input kind).</summary>
    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.WheelCenterKeyboardHotkey)
            or nameof(SettingsViewModel.WheelCenterCaptureKind))
        {
            _rawKeyboardInput?.Sync();
        }

        if (e.PropertyName is nameof(SettingsViewModel.WheelCenterControllerDeviceId)
            or nameof(SettingsViewModel.WheelCenterControllerButton)
            or nameof(SettingsViewModel.WheelCenterCaptureKind))
        {
            _rawHidInput?.Sync();
        }
    }

    /// <summary>E16.4: a clean assigned-button front enters the existing E16.1
    /// hold path, which itself enforces the 2 s stationary hold and the
    /// single-trigger-per-press rule. Never queued or retried here.</summary>
    private void RequestCenterHoldBegin()
    {
        try
        {
            _viewModel?.BeginCenterHold();
        }
        catch
        {
            // The admitted hold path reports its own failures to the journal.
        }
    }

    /// <summary>E16.4: button release (or device loss / decode failure) ends
    /// the hold through the existing E16.1 state reset.</summary>
    private void RequestCenterHoldRelease()
    {
        try
        {
            _viewModel?.ReleaseCenterHold();
        }
        catch
        {
            // Releasing must never break input handling.
        }
    }

    /// <summary>E16.3: keyboard trigger enters the existing E16.1 admitted
    /// path (which marshals to the UI thread and reports to the journal).
    /// Fire-and-forget with a fault observer; never queued or retried.</summary>
    private void RequestCenterFromKeyboard()
    {
        if (_viewModel is null)
        {
            return;
        }

        Task result = _viewModel.ExecuteAdmittedCenterAsync();
        _ = result.ContinueWith(task =>
        {
            if (!task.IsFaulted)
            {
                return;
            }

            Dispatcher.InvokeAsync(() => _viewModel?.Diagnostics.AddFormattedEntry(
                DiagLevel.Warn, "Diag_MsgCommandFailed", DateTimeOffset.Now,
                "RawInputKeyboard", "admitted center task failed"));
        }, TaskScheduler.Default);
    }

    /// <summary>E16.3: journal-only report of a failed Raw Input registration
    /// (no keystroke details are ever recorded).</summary>
    private void ReportRawInputRegistrationFailure(string detail)
    {
        _viewModel?.Diagnostics.AddFormattedEntry(
            DiagLevel.Warn, "Diag_MsgCommandFailed", DateTimeOffset.Now, "RawInputKeyboard", detail);
    }

    /// <summary>E16.4: journal-only report of a failed Raw Input HID
    /// registration (no button details are ever recorded).</summary>
    private void ReportRawHidRegistrationFailure(string detail)
    {
        _viewModel?.Diagnostics.AddFormattedEntry(
            DiagLevel.Warn, "Diag_MsgCommandFailed", DateTimeOffset.Now, "RawInputHidGamepad", detail);
    }

    private void NotifySettingsSaveFailed(string detail)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_viewModel is null)
            {
                return;
            }

            _viewModel.Diagnostics.AddFormattedEntry(
                DiagLevel.Error, "Diag_MsgSettingsSaveFailed", DateTimeOffset.Now, detail);
            _viewModel.ShowFooterNotification("Footer_SettingsSaveFailed");
        });
    }

    /// <summary>D-31: startup autostart reconciliation failures get an honest,
    /// dedicated footer/journal message. Saved settings are not rewritten
    /// automatically while the registry outcome is uncertain, and no complex
    /// reconciliation is added.</summary>
    private void NotifyAutostartFailure(string detail)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_viewModel is null)
            {
                return;
            }

            _viewModel.Diagnostics.AddFormattedEntry(
                DiagLevel.Error, "Diag_MsgAutostartFailed", DateTimeOffset.Now, detail);
            _viewModel.ShowFooterNotification("Footer_AutostartFailed");
        });
    }

    /// <summary>E15.2 startup reconciliation: the Run value always matches the
    /// persisted setting and the current executable path.</summary>
    private void ReconcileAutostart()
    {
        if (_settings.StartWithWindows)
        {
            if (!AutostartRegistration.TryRegister(out string? error))
            {
                NotifyAutostartFailure(error ?? "autostart");
            }
        }
        else if (!AutostartRegistration.TryUnregister(out string? unregisterError))
        {
            // Remove a stale Run value left by an interrupted toggle; the
            // persisted setting is authoritative. A failure is reported
            // (B-3) instead of silently leaving autostart active.
            NotifyAutostartFailure(unregisterError ?? "autostart");
        }
    }

    /// <summary>
    /// Serializes all settings mutations and writes on the settings gate. The
    /// background COM-port callback therefore cannot interleave a save with a UI
    /// language/torque/close write. Save failures are non-fatal: the old file
    /// stays intact, changes remain in memory, and the next normal save retries.
    /// </summary>
    private bool TryUpdateSettings(
        Action<AppSettings> mutate,
        bool notifyOnError = true,
        Action<AppSettings>? rollback = null)
    {
        bool success = TryUpdateSettingsCore(
            _settings,
            _settingsGate,
            () => _settingsWriteBlocked,
            () => _settingsWriteBlocked = true,
            mutate,
            TrySaveCurrentSettings,
            rollback,
            out string? error,
            out IReadOnlyList<string> warnings);

        ReportSettingsSaveOutcome(success, error, warnings, notifyOnError);
        return success;
    }

    private static SettingsSaveResult TrySaveCurrentSettings(AppSettings settings)
    {
        bool ok = AppSettingsStore.TrySave(settings, out string? saveError, out IReadOnlyList<string> saveWarnings);
        return new SettingsSaveResult(ok, saveError, saveWarnings);
    }

    private void ReportSettingsSaveOutcome(
        bool success,
        string? error,
        IReadOnlyList<string> warnings,
        bool notifyOnError)
    {
        if (!success)
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (_viewModel is null)
                {
                    return;
                }

                _viewModel.Diagnostics.AddFormattedEntry(
                    DiagLevel.Error, "Diag_MsgSettingsSaveFailed", DateTimeOffset.Now, error ?? "unknown");
                if (notifyOnError)
                {
                    _viewModel.ShowFooterNotification("Footer_SettingsSaveFailed");
                }
            });
            return;
        }

        Dispatcher.InvokeAsync(() =>
        {
            if (_viewModel is null)
            {
                return;
            }

            foreach (string warning in warnings)
            {
                _viewModel.Diagnostics.AddFormattedEntry(
                    DiagLevel.Warn, "Diag_MsgSettingsWarning", DateTimeOffset.Now, warning);
            }

            // D-24: every successful save clears only the notification owned
            // by the settings-save failure path (also when warnings were logged).
            _viewModel.ClearFooterNotificationIfKey("Footer_SettingsSaveFailed");
        });
    }

    /// <summary>
    /// Shared atomic settings mutation: mutate + save + rollback-on-failure all
    /// execute under the same settings-gate critical section, so no concurrent
    /// writer can observe or persist a rejected intermediate value. Internal
    /// for deterministic tests with an explicitly passed settings object, gate
    /// and temporary-path save delegate (no App instance, no DefaultPath).
    /// </summary>
    internal static bool TryUpdateSettingsCore(
        AppSettings settings,
        object gate,
        Func<bool> isWriteBlocked,
        Action latchWriteBlocked,
        Action<AppSettings> mutate,
        Func<AppSettings, SettingsSaveResult> trySave,
        Action<AppSettings>? rollback,
        out string? error,
        out IReadOnlyList<string> warnings)
    {
        error = null;
        warnings = [];
        bool success;

        lock (gate)
        {
            bool mutated = false;
            try
            {
                if (isWriteBlocked())
                {
                    error = "write-blocked";
                    success = false;
                }
                else
                {
                    mutated = true;
                    mutate(settings);
                    SettingsSaveResult result = trySave(settings);
                    success = result.Success;
                    error = result.Error;
                    warnings = result.Warnings ?? [];
                    if (!success && error is "main-invalid" or "main-unreadable" or "main-unsupported")
                    {
                        // Latch under the gate so a concurrent callback cannot
                        // enter with a stale unblocked view (audit A P3).
                        latchWriteBlocked();
                    }
                }
            }
            catch (Exception ex)
            {
                success = false;
                error = ex.Message;
                warnings = [];
            }

            if (!success && mutated && rollback is not null)
            {
                try
                {
                    rollback(settings);
                }
                catch (Exception ex)
                {
                    error ??= ex.Message;
                }
            }
        }

        return success;
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_viewModel is null)
        {
            CaptureAndSaveSettings();
            return;
        }

        // E15.2: hiding to the tray is allowed during active operations
        // (operations and connections keep running in the background); the
        // E13 gate below protects only real termination. Modal dialogs and
        // a Windows session ending never hide. E21.3 D-11: without a tray
        // icon the close proceeds normally instead of hiding without exit.
        if (!_sessionEnding && !_exitRequested && !HasModalDialog()
            && ShouldHideForTray(_settings.CloseToTray, _trayIcon is not null))
        {
            e.Cancel = true;
            CaptureAndSaveSettings();
            HideMainWindow();
            return;
        }

        if (!_sessionEnding && (_viewModel.HasActiveOperation || _viewModel.Pedals.HasActiveOperation))
        {
            e.Cancel = true;
            bool trayExitRequested = _exitRequested;
            _closePending = true;
            _exitRequested = false;
            if (trayExitRequested)
            {
                // D-26: a tray Exit rejected because an operation became active
                // must bring the (hidden/minimized) window back so the existing
                // wait notification is actually visible to the user.
                ActivateMainWindow();
            }
            _viewModel.ShowFooterNotification("Footer_WaitOperation");
            return;
        }

        _closePending = false;
        _exitRequested = false;
        _sessionEnding = false;
        CaptureAndSaveSettings();
    }

    private void OnActiveOperationChanged(object? sender, EventArgs e)
    {
        // The event may be raised from a background thread (pedal serial loop),
        // so never touch the window or settings gate from the raised thread.
        Dispatcher.InvokeAsync(() =>
        {
            if (!_closePending || _viewModel is null)
            {
                return;
            }

            if (_viewModel.HasActiveOperation || _viewModel.Pedals.HasActiveOperation)
            {
                return;
            }

            // The close attempt was rejected while an operation was in flight.
            // The operation has finished: restore the normal footer status
            // and keep the app open — no notification, no deferred close.
            _closePending = false;
            _viewModel.ClearFooterNotification();
        });
    }

    private void CaptureAndSaveSettings()
    {
        Window? window = MainWindow;
        if (window is not MainWindow mainWindow)
        {
            return;
        }

        lock (_settingsGate)
        {
            try
            {
                if (_settingsWriteBlocked)
                {
                    return;
                }

                mainWindow.CaptureWindowSettings(_settings);
                if (!AppSettingsStore.TrySave(_settings, out string? error, out _))
                {
                    if (error is "main-invalid" or "main-unreadable" or "main-unsupported")
                    {
                        _settingsWriteBlocked = true;
                    }

                    _viewModel?.Diagnostics.AddFormattedEntry(
                        DiagLevel.Warn, "Diag_MsgSettingsSaveFailed", DateTimeOffset.Now, error ?? "close");
                }
            }
            catch (Exception ex)
            {
                _viewModel?.Diagnostics.AddFormattedEntry(
                    DiagLevel.Error, "Diag_MsgSettingsSaveFailed", DateTimeOffset.Now, ex.Message);
            }
        }
    }

    /// <summary>Raised when a second launch asked this instance to come forward.</summary>
    private void ActivateMainWindow()
    {
        if (MainWindow is not MainWindow window)
        {
            return;
        }
        // E15.2: also restore a window hidden in the tray.
        if (!window.IsVisible)
        {
            window.Show();
        }

        // D2 fix: restore the pre-minimize state (keeps Maximized).
        window.RestoreFromMinimizedState();
        window.Activate();
        window.Focus();
    }

    private void OnMainWindowStateChanged(object? sender, EventArgs e)
    {
        if (_sessionEnding || _exitRequested)
        {
            return;
        }
        if (MainWindow is not { WindowState: WindowState.Minimized } window)
        {
            return;
        }
        if (!ShouldHideForTray(_settings.MinimizeToTray, _trayIcon is not null))
        {
            return;
        }
        if (HasModalDialog())
        {
            window.WindowState = WindowState.Normal;
            return;
        }

        HideMainWindow();
    }

    private void HideMainWindow()
    {
        if (MainWindow is { IsVisible: true } window && !HasModalDialog())
        {
            window.Hide();
        }
    }

    /// <summary>True while any visible window besides the main window is open
    /// (a modal dialog): the main window must not be hidden behind it.</summary>
    private bool HasModalDialog()
    {
        // D3 fix: native Win32 file dialogs are not WPF windows and never
        // appear in Application.Current.Windows; the view model flags them.
        if (_viewModel?.HasNativeFileDialogOpen == true)
        {
            return true;
        }

        Window? main = MainWindow;
        return Application.Current is not null
            && Application.Current.Windows.OfType<Window>().Any(w => w.IsVisible && w != main);
    }

    private void EnsureTrayIcon()
    {
        if (_trayIcon is not null)
        {
            return;
        }

        try
        {
            var tray = new TrayIcon(Localization, TrayIcon.LoadAppIcon());
            tray.OpenRequested += ActivateMainWindow;
            tray.CenterRequested += RequestCenterFromTray;
            tray.ExitRequested += RequestExit;
            tray.CenterEnabledProvider = () =>
                _viewModel is not null && _viewModel.CanResetCenter && !HasModalDialog();
            _trayIcon = tray;
        }
        catch (Exception ex)
        {
            // A tray failure must never break startup or block shutdown;
            // report it through the existing E13 channels and keep the app
            // without an icon (controls rely on the main window).
            ReportTrayFailure(ex);
        }
    }

    private void ReportTrayFailure(Exception ex)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _viewModel?.Diagnostics.AddFormattedEntry(
                DiagLevel.Error, "Diag_MsgSettingsSaveFailed", DateTimeOffset.Now,
                $"tray-icon: {ex.Message}");
        });
    }

    /// <summary>E21.3 D-11: tray-based hiding is allowed only when both the
    /// option is enabled and a tray icon actually exists; otherwise the main
    /// window stays accessible (visible, in the taskbar, or closes normally).</summary>
    internal static bool ShouldHideForTray(bool trayOptionEnabled, bool trayIconAvailable)
        => trayOptionEnabled && trayIconAvailable;

    private bool WantsTrayIcon()
        => _settings.StartInTray || _settings.MinimizeToTray || _settings.CloseToTray;

    /// <summary>E15.2: the tray icon is shown while at least one tray option is on.</summary>
    private void UpdateTrayIconVisibility()
    {
        bool wantTray = WantsTrayIcon();
        if (wantTray)
        {
            EnsureTrayIcon();
        }

        SyncTrayVisibility(wantTray);
    }

    private void SyncTrayVisibility(bool visible)
    {
        // If icon creation failed (ensure logged it), do not pretend the tray is active.
        if (_trayIcon is null)
        {
            return;
        }

        try
        {
            _trayIcon.Visible = visible;
        }
        catch (Exception ex)
        {
            TrayIcon failed = _trayIcon;
            _trayIcon = null;
            try { failed.Dispose(); } catch { }
            ReportTrayFailure(ex);
        }
    }

    /// <summary>Tray "Exit": the E13 gate applies to real termination exactly
    /// as for a window close — during an operation the window comes back
    /// with the existing notification and the app stays open (no deferred
    /// close after the operation finishes).</summary>
    private void RequestExit()
    {
        if (_viewModel is null || MainWindow is null)
        {
            return;
        }

        if (HasModalDialog())
        {
            ActivateMainWindow();
            return;
        }

        if (_viewModel.HasActiveOperation || _viewModel.Pedals.HasActiveOperation)
        {
            ActivateMainWindow();
            _closePending = true;
            _viewModel.ShowFooterNotification("Footer_WaitOperation");
            return;
        }

        _exitRequested = true;
        MainWindow.Close();
    }

    /// <summary>Tray "Center wheel": the existing command only, guarded by
    /// its existing CanResetCenter; unavailable while a modal dialog is open.
    /// No E16 admission logic is added here.</summary>
    private void RequestCenterFromTray()
    {
        if (_viewModel is null)
        {
            return;
        }

        if (HasModalDialog())
        {
            ActivateMainWindow();
            return;
        }

        if (!_viewModel.CanResetCenter)
        {
            return;
        }

        _viewModel.ResetCenterCommand.Execute(null);
    }

    /// <summary>E15.2: Windows shutdown/logoff is never blocked. The tray
    /// hide and the E13 active-operation cancel are bypassed, local
    /// settings are still captured/saved by the closing handler, and no
    /// hardware writes are initiated; sessions are disposed in OnExit.
    /// E21.3 D-12: an automatic calibration CANCEL is suppressed for the
    /// Windows session ending only; the pedal firmware aborts and rolls back
    /// the RAM preview on USB disconnect/heartbeat.</summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _viewModel?.Pedals.SetSessionEnding(true);
        _sessionEnding = true;
        _exitRequested = true;
        try
        {
            MainWindow?.Close();
        }
        catch
        {
            // Best effort: with a modal dialog open the owner Close may be
            // rejected; fall through to the direct capture below.
        }

        // If the close above was rejected (modal dialog), still persist the
        // local settings before shutdown.
        if (MainWindow is { IsVisible: true })
        {
            CaptureAndSaveSettings();
        }

        base.OnSessionEnding(e);

        // E21.1 D-02: with OnExplicitShutdown the real termination triggers
        // are the main-window Closed handler and this explicit call, so a
        // Windows session ending always shuts down (and runs OnExit) exactly
        // as it did under the previous OnLastWindowClose default.
        if (!e.Cancel && !Dispatcher.HasShutdownStarted)
        {
            Shutdown();
        }
        else if (e.Cancel)
        {
            _viewModel?.Pedals.SetSessionEnding(false);
        }
    }

    /// <summary>E21.1 D-02: the application keeps OnExplicitShutdown so a
    /// startup recovery/error dialog shown before the main window exists can
    /// never terminate the app when it closes. Real shutdown still happens
    /// exactly when the main window actually closes (not cancelled by
    /// CloseToTray or the E13 active-operation guard), preserving E15.</summary>
    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        _closePending = false;
        _exitRequested = false;
        _sessionEnding = false;
        if (!Dispatcher.HasShutdownStarted)
        {
            Shutdown();
        }
    }

    /// <summary>E18.1: rebuilds the watcher's immutable games snapshot from
    /// the current list (UI thread: startup and EntriesChanged) and bumps
    /// the watcher configuration epoch so the next tick re-seeds.</summary>
    private void RefreshWatchedGames()
    {
        if (_viewModel is null)
        {
            return;
        }

        _watchedGames =
        [
            .. _viewModel.Games.Items.Select(item =>
                new WatchedGame(item.Id, item.ExecutablePath, item.PresetId is not null, item.PresetId)),
        ];
        _gameWatcher?.NotifyConfigurationChanged();
        RefreshGameWatcherLoop();
    }

    private void OnGamesEntriesChangedForWatcher(object? sender, EventArgs e)
        => RefreshWatchedGames();

    /// <summary>E18.2: aligns the watcher with a successfully persisted
    /// AutoApplyProfiles value. Disabling clears the indicators directly
    /// (the watcher's own empty-set event is stale-guarded on the UI side);
    /// enabling re-seeds on the next tick.</summary>
    private void SyncGameWatcherEnabled(bool enabled)
    {
        _gameWatcher?.SetEnabled(enabled);
        RefreshGameWatcherLoop();
        if (!enabled)
        {
            Dispatcher.InvokeAsync(() => _viewModel?.Games.SetRunningGameIds([]));
        }
    }

    /// <summary>E18.2: starts the 1 s poll loop the first time the watcher
    /// is both enabled and watching at least one game. The loop is never
    /// restarted afterwards: while disabled (or with an empty games list)
    /// PollOnce returns before touching the process source, so rapid
    /// toggles cannot churn cancellations or resurrect stale ticks.</summary>
    private void RefreshGameWatcherLoop()
    {
        if (_gameWatcherLoopStarted || _gameWatcher is null)
        {
            return;
        }

        if (_gameWatcher.Enabled && _watchedGames.Count > 0)
        {
            _gameWatcherLoopStarted = true;
            _gameWatcherCts = new CancellationTokenSource();
            _ = _gameWatcher.RunLoopAsync(_gameWatcherCts.Token);
        }
    }

    /// <summary>E18.1: watcher ticks run on a background loop; the running
    /// indicator state belongs to the UI thread. A result queued before the
    /// watcher was disabled must not repaint indicators afterwards.</summary>
    private void OnGameRunningGamesChanged(IReadOnlyList<Guid> runningIds)
        => Dispatcher.InvokeAsync(() =>
        {
            if (_gameWatcher is { Enabled: true })
            {
                _viewModel?.Games.SetRunningGameIds(runningIds);
            }
        });

    /// <summary>E18.3: a watcher launch edge (background thread) is captured
    /// with the binding snapshot of that moment and marshaled to the UI
    /// thread, where MainViewModel re-validates everything before any
    /// device write. The preset id travels with the edge so a rebind that
    /// lands before dispatch is detected as stale instead of applied.</summary>
    private void OnGameLaunchEdgeDetected(GameLaunchEdge edge)
    {
        _ = Dispatcher.InvokeAsync(async () =>
        {
            if (_viewModel is not null)
            {
                await _viewModel.HandleGameLaunchEdgeAsync(
                    edge.GameId, edge.PresetId, edge.AmbiguousSimultaneous);
            }
        });
    }

    private void OnAutoPresetApplied(AutoPresetAppliedInfo info)
    {
        try
        {
            _autoApplyNotifier?.TryNotify(info);
        }
        catch
        {
            // A notification failure never affects the preset result.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _closePending = false;
        _exitRequested = false;
        _sessionEnding = false;
        if (_viewModel is not null)
        {
            _viewModel.AutoPresetApplied -= OnAutoPresetApplied;
        }

        // E18.1: stop the process watcher first — no poll result may be
        // applied while the rest of the app is being torn down.
        _gameWatcherCts?.Cancel();
        if (_gameWatcher is not null)
        {
            _gameWatcher.RunningGamesChanged -= OnGameRunningGamesChanged;
            _gameWatcher.LaunchEdgeDetected -= OnGameLaunchEdgeDetected;
        }

        _gameWatcher?.Dispose();
        _gameWatcher = null;
        _gameWatcherCts?.Dispose();
        _gameWatcherCts = null;

        if (_viewModel is not null)
        {
            _viewModel.Settings.PropertyChanged -= OnSettingsPropertyChanged;
            _viewModel.Games.EntriesChanged -= OnGamesEntriesChangedForWatcher;
            _viewModel.Dispose();
            _viewModel = null;
        }

        _rawKeyboardInput?.Dispose();
        _rawKeyboardInput = null;
        _rawHidInput?.Dispose();
        _rawHidInput = null;
        _trayIcon?.Dispose();
        _sessionLoopCts?.Cancel();
        _session?.Dispose();
        _sessionLoopCts?.Dispose();
        _pedalsLoopCts?.Cancel();
        _pedalsSession?.Dispose();
        _pedalsLoopCts?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
