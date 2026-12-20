using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RacingPedals.Core;
using RacingHub.App.Localization;
using RacingHub.App.Views;

namespace RacingHub.App.ViewModels;

/// <summary>One pedal channel (brake/gas) display state. User edits raise
/// <see cref="UserEditRequested"/>; the owner decides whether they are real
/// user edits or snapshot applications.</summary>
public partial class PedalChannelViewModel(bool isGas) : ObservableObject
{
    public bool IsGas { get; } = isGas;

    public event EventHandler? UserEditRequested;

    [ObservableProperty] private int _axisPercentValue;
    [ObservableProperty] private string _axisPercentText = "0%";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeadzoneText))]
    private int _deadzone;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUserCurve))]
    [NotifyPropertyChangedFor(nameof(EditorPoints))]
    [NotifyPropertyChangedFor(nameof(CurveModeDisplay))]
    private int _curveMode;
    [ObservableProperty] private int _span;
    [ObservableProperty] private int _raw;
    [ObservableProperty] private int _zero;
    [ObservableProperty] private int _axis;
    [ObservableProperty] private bool _valid;
    // E12.4 (D7): display-only data flag. False after disconnect (or before the
    // first snapshot): percentages/Deadzone render as dashes, the curve type
    // highlight is dropped and the curve editor hides the curve. Stored
    // settings (CurveMode/CustomPoints/Deadzone) are never cleared or sent.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeadzoneText))]
    [NotifyPropertyChangedFor(nameof(CurveModeDisplay))]
    private bool _hasData;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditorPoints))]
    private int[] _customPoints = PedalProtocol.LinearPoints();
    [ObservableProperty] private string _sensorStatusText = string.Empty;
    [ObservableProperty] private string _sensorStatusKind = "none";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDeletePreset))]
    private int _selectedPresetIndex;
    [ObservableProperty] private bool _controlsEnabled;
    /// <summary>E12.4 (D4-1): Ready-only command gating (presets/reset/editor);
    /// false during Changing/Refreshing while slider edits stay queued.</summary>
    [ObservableProperty] private bool _commandsEnabled;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDeletePreset))]
    private bool _presetsEnabled;
    [ObservableProperty] private bool _calibrationEnabled;

    public ObservableCollection<string> PresetItems { get; } = [];

    internal int PreviousPresetIndex;

    internal int? InvalidSinceTick;

    public bool IsUserCurve => CurveMode == PedalProtocol.UserCurve;

    /// <summary>E10-fix5: delete is only offered for an existing selected preset
    /// (not for the "New preset" sentinel) and only while preset controls run.</summary>
    public bool CanDeletePreset => PresetsEnabled && SelectedPresetIndex > 0;

    /// <summary>Points the curve editor should paint (null = Linear formula path).</summary>
    public int[]? EditorPoints => CurveMode == PedalProtocol.UserCurve
        ? CustomPoints
        : PedalProtocol.PresetPoints(IsGas, CurveMode);

    /// <summary>E12.4 (D7): "—" without device data; percent otherwise.</summary>
    public string DeadzoneText => HasData ? Deadzone + "%" : "—";

    /// <summary>E12.4 (D7): curve mode for the tile highlight; -1 (no tile
    /// highlighted) while disconnected. The real CurveMode is untouched.</summary>
    public int CurveModeDisplay => HasData ? CurveMode : -1;

    /// <summary>Built-in points per tile (independent of the selected mode).</summary>
    public int[] Mode1Points { get; } = PedalProtocol.PresetPoints(isGas, 1)!;

    public int[] Mode2Points { get; } = PedalProtocol.PresetPoints(isGas, 2)!;

    public int[] Mode3Points { get; } = PedalProtocol.PresetPoints(isGas, 3)!;

    partial void OnDeadzoneChanged(int value) => UserEditRequested?.Invoke(this, EventArgs.Empty);

    partial void OnCurveModeChanged(int value) => UserEditRequested?.Invoke(this, EventArgs.Empty);

    partial void OnSelectedPresetIndexChanged(int value) => PresetSelectionRequested?.Invoke(this, EventArgs.Empty);

    public event EventHandler? PresetSelectionRequested;
}

/// <summary>
/// Racing Pedals page/dialogs view model (E10). Owns only pedals state:
/// session snapshot application, deadzone/curve edits (400 ms debounced SET
/// inside the session), curve presets, RESET/FORMAT, D08 connection and
/// calibration entry points. Command/preset/calibration errors are journaled
/// through the optional shared <see cref="Journal"/> sink (wired by
/// MainViewModel); user-facing text stays localized and free of absolute paths.
/// </summary>
public partial class PedalsViewModel : ObservableObject
{
    private readonly LocalizationService _loc;
    private readonly PedalSession? _session;
    private bool _applyingSnapshot;
    private bool _presetsLoading;
    // E10-fix4 #3: once synced from the store, the combo selection is the
    // user's edit/save target and must not be driven by point equality.
    private bool _brakePresetSynced;
    private bool _gasPresetSynced;
    private string _lastSettingsConnectionText = string.Empty;
    private PedalCommandResult? _lastResult;

    public PedalsViewModel(LocalizationService loc, PedalSession? session, string? brakePresetPath = null, string? gasPresetPath = null)
    {
        _loc = loc;
        _session = session;
        BrakeStore = new PedalPresetStore(brakePresetPath ?? DefaultPresetPath("curves-brake.txt"));
        GasStore = new PedalPresetStore(gasPresetPath ?? DefaultPresetPath("curves-throttle.txt"));
        BrakeStore.Load();
        GasStore.Load();

        Brake = new PedalChannelViewModel(isGas: false);
        Gas = new PedalChannelViewModel(isGas: true);
        Brake.UserEditRequested += OnChannelUserEdit;
        Gas.UserEditRequested += OnChannelUserEdit;
        Brake.PresetSelectionRequested += (_, _) => OnPresetSelectionChanged(Brake);
        Gas.PresetSelectionRequested += (_, _) => OnPresetSelectionChanged(Gas);

        RefreshPresetItems(Brake);
        RefreshPresetItems(Gas);

        if (_session is not null)
        {
            _session.SnapshotChanged += (_, snap) => Ui(() => ApplySnapshot(snap));
            _session.StateChanged += (_, _) => Ui(RefreshSessionState);
            _session.CommandResult += (_, r) => Ui(() => OnCommandResult(r));
            _session.PresetSelectionConfirmed += (_, e) => Ui(() => OnPresetSelectionConfirmed(e.IsGas, e.Name));
            // E12.4 (D4-2): journal calibration errors and unsuccessful save
            // outcomes through the shared journal; protocol/logic unchanged.
            _session.CalibrationErrorLine += (_, line) => Ui(() =>
                Journal?.Invoke(DiagLevel.Error, "Diag_MsgPedalCalibration", new object[] { SafeDetail(line) }));
            _session.CalibrationSaveCompleted += (_, e) => Ui(() =>
            {
                if (e.Outcome == PedalSaveOutcome.Saved) return;
                Journal?.Invoke(DiagLevel.Warn, "Diag_MsgPedalCalibration",
                    new object[] { "save: " + e.Outcome });
            });
        }

        _loc.PropertyChanged += (_, _) => RefreshTexts();
        StatusText = _loc["Pedals_Status_Waiting"];
        RefreshSessionState();
    }

    private static string DefaultPresetPath(string file)
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RacingHub", "pedals", file);

    public LocalizationService Loc => _loc;

    public PedalSession? Session => _session;

    /// <summary>E21.3 D-12: Windows session ending closes the owner window and
    /// the calibration dialog without an automatic CAL CANCEL; the firmware
    /// aborts the active transaction by USB disconnect/heartbeat and rolls
    /// back its RAM preview without a flash write.</summary>
    internal bool SuppressCalibrationCancelForSessionEnding { get; private set; }

    internal void SetSessionEnding(bool ending) => SuppressCalibrationCancelForSessionEnding = ending;

    public PedalChannelViewModel Brake { get; }

    public PedalChannelViewModel Gas { get; }

    public PedalPresetStore BrakeStore { get; }

    public PedalPresetStore GasStore { get; }

    private PedalPresetStore StoreFor(bool isGas) => isGas ? GasStore : BrakeStore;

    private PedalChannelViewModel ChannelFor(bool isGas) => isGas ? Gas : Brake;

    // Test hooks (internal): replace dialogs headlessly, like MainViewModel.
    internal Func<string, string, string, string, bool>? ConfirmationOverride { get; set; }
    internal Func<string, string?>? PromptNameOverride { get; set; }
    internal Action<string, string>? InfoOverride { get; set; }
    internal Action? SettingsDialogOverride { get; set; }
    internal Func<bool, bool, bool>? CalibrationDialogOverride { get; set; }
    // E12.4 (D4): optional sink to the shared DiagnosticJournal (wired by
    // MainViewModel). Pedal command/preset errors are logged there with
    // technical details; user-facing text stays localized and free of paths.
    internal Action<DiagLevel, string, object[]?>? Journal { get; set; }

    /// <summary>E12.4 (D4-5): matches absolute paths (drive/UNC/`\?\`) so journal
    /// diagnostics never disclose filesystem paths, even when embedded in
    /// protocol/store text.</summary>
    private static readonly Regex AbsolutePathPattern = new(
        @"(?:[A-Za-z]:\\[^\s]*)|\\[^\s]*",
        RegexOptions.Compiled);

    private static string RedactAbsolutePaths(string input)
        => AbsolutePathPattern.Replace(input, "<path>");

    private static string SafeDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return "—";
        }

        string sanitized = RedactAbsolutePaths(detail);
        return sanitized.Length > 400 ? sanitized[..400] + "…" : sanitized;
    }

    private string PresetDetail(PedalPresetStore store, string? detail)
    {
        string? raw = detail ?? (store.LoadFailed ? store.LoadError : null);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "unknown";
        }

        // Never disclose absolute file paths in the journal: replace the known
        // store path and any other absolute path embedded in the detail.
        string sanitized = RedactAbsolutePaths(raw.Replace(store.FilePath, "<preset file>"));
        return sanitized.Length > 400 ? sanitized[..400] + "…" : sanitized;
    }

    private void JournalPreset(PedalPresetStore store, string? detail, bool isError)
        => Journal?.Invoke(isError ? DiagLevel.Error : DiagLevel.Warn, "Diag_MsgPedalPresetError",
            new object[] { PresetDetail(store, detail) });

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectButtonText))]
    private bool _isSessionConnected;

    [ObservableProperty] private bool _controlsAvailable;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditCommands))]
    private bool _canEdit;

    /// <summary>E12.4 (D4-1): Ready-only gating for reset/full-reset controls.</summary>
    public bool CanEditCommands => CanEdit;
    [ObservableProperty] private bool _applyPending;
    [ObservableProperty] private bool _connectToggleEnabled = true;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _statusIsError;
    [ObservableProperty] private string _settingsResultText = string.Empty;
    [ObservableProperty] private string _firmwareStripText = string.Empty;
    [ObservableProperty] private bool _calibrationDialogOpen;

    public string ConnectButtonText => IsSessionConnected ? _loc["Dialog_Pedals_Disconnect"] : _loc["Dialog_Pedals_Connect"];

    public string SettingsConnectionText =>
        IsSessionConnected && _session?.PortName is { } port
            ? string.Format(CultureInfo.InvariantCulture, _loc["Dialog_Pedals_ConnectedFmt"], port)
            : _loc["Dialog_Pedals_Disconnected"];

    // ---- D08 ports ----

    public ObservableCollection<string> Ports { get; } = [];

    [ObservableProperty] private string? _selectedPort;

    public void RefreshPorts()
    {
        if (_session is null)
        {
            Ports.Clear();
            return;
        }

        string? selected = SelectedPort;
        var names = _session.GetPortNames();
        Ports.Clear();
        foreach (string n in names) Ports.Add(n);
        // E10-fix1 (#4): while connected the combo must show the actual port
        // (original auto-connect set SelectedItem=chosen); reopening D08 used
        // to fall back to the first port (e.g. COM1) while connected to COM3.
        string? sessionPort = _session.IsConnected ? _session.PortName : null;
        SelectedPort = sessionPort is not null && Ports.Contains(sessionPort) ? sessionPort
            : selected is not null && Ports.Contains(selected) ? selected
            : Ports.FirstOrDefault();
    }

    [RelayCommand]
    private void ToggleConnect()
    {
        if (_session is null) return;
        if (_session.IsConnected)
        {
            _session.DisconnectManually();
        }
        else if (!string.IsNullOrEmpty(SelectedPort))
        {
            _ = _session.Connect(SelectedPort);
        }
        else
        {
            SetStatus(_loc["Pedals_SelectPort"], isError: false);
        }

        RefreshSessionState();
    }

    [RelayCommand]
    private void RefreshPortsCmd()
    {
        RefreshPorts();
        if (_session is not null && !_session.AutoConnectSuppressed)
            _ = Task.Run(() => _session.TryAutoConnectOnce());
    }

    [RelayCommand]
    private void Format()
    {
        if (_session is null || !CanEdit) return;
        if (Confirm(_loc["Dialog_Pedals_FormatTitle"], _loc["Dialog_Pedals_FormatMessage"],
                _loc["Dialog_Pedals_ResetAction"], _loc["Common_Cancel"]))
            _session.SendFormat();
    }

    // ---- snapshot / session state ----

    private void ApplySnapshot(PedalSnapshot? snapshot)
    {
        _applyingSnapshot = true;
        try
        {
            ApplyChannel(Brake, snapshot);
            ApplyChannel(Gas, snapshot);
        }
        finally
        {
            _applyingSnapshot = false;
        }

        if (snapshot is null)
        {
            _brakePresetSynced = false;
            _gasPresetSynced = false;
        }
        else if (snapshot.IsFullData)
        {
            if (!_brakePresetSynced)
            {
                SyncPresetSelection(Brake);
                _brakePresetSynced = true;
            }

            if (!_gasPresetSynced)
            {
                SyncPresetSelection(Gas);
                _gasPresetSynced = true;
            }
        }

        // E10 П-4: STREAM snapshots (~10 Hz) update only the live axis readings
        // (ApplyChannel above); the session-state reconciliation (statuses,
        // availability, firmware strip, connection text) runs only for full DATA
        // snapshots or when the session/snapshot signature actually changed.
        // State transitions additionally arrive via StateChanged/OnCommandResult,
        // which call RefreshSessionState directly, and RefreshTexts (language
        // switch) refreshes unconditionally — so no transition is skipped.
        bool signatureChanged = snapshot is not null && SessionStateChanged(snapshot);
        if (snapshot is null || snapshot.IsFullData || signatureChanged)
        {
            RefreshSessionState();
        }
    }

    private (bool, bool, int, bool, bool, bool, string?, string?, bool, PedalLinkState, PedalResultKind?, int, int, bool, bool, string?, int, bool, bool, bool, bool, string?, bool) _lastSessionSignature;
    private bool _hasSessionSignature;

    private bool SessionStateChanged(PedalSnapshot snapshot)
    {
        var sig = ComputeSessionSignature(snapshot);
        if (_hasSessionSignature && sig.Equals(_lastSessionSignature))
        {
            return false;
        }

        _lastSessionSignature = sig;
        _hasSessionSignature = true;
        return true;
    }

    private (bool, bool, int, bool, bool, bool, string?, string?, bool, PedalLinkState, PedalResultKind?, int, int, bool, bool, string?, int, bool, bool, bool, bool, string?, bool) ComputeSessionSignature(PedalSnapshot snapshot) =>
        (
            _session?.IsConnected == true,
            _session?.CanEditDevice ?? false,
            _session?.CalibrationCs ?? 2,
            _session?.ApplyPending ?? false,
            _session?.IsBusyClosing ?? false,
            _session?.DeviceControlsAvailable ?? false,
            _session?.PortName,
            _session?.FirmwareVersion,
            _session?.AutoConnectSuppressed ?? false,
            _session?.State ?? default,
            _lastResult?.Kind,
            snapshot.Cs,
            snapshot.Flash,
            snapshot.CalApiSupported,
            snapshot.CompatibleReceived,
            snapshot.FirmwareVersion,
            snapshot.Gen,
            snapshot.Brake.Valid,
            snapshot.Throttle.Valid,
            CalibrationDialogOpen,
            // Review B: live CalibrationApiSupported flag and the ports-combo
            // reconciliation inputs (RefreshSessionState re-selects the session
            // port and re-adds it to Ports when connected).
            _session?.CalibrationApiSupported ?? false,
            SelectedPort,
            _session?.PortName is { } port && Ports.Contains(port));

    private void ApplyChannel(PedalChannelViewModel channel, PedalSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            // E12.4 (D7): clear stale readings for display only. Deadzone,
            // CurveMode and CustomPoints are NOT cleared (stored settings;
            // restored from the next full DATA after reconnect). No writes,
            // no QueueApply.
            channel.HasData = false;
            channel.Axis = 0;
            channel.AxisPercentValue = 0;
            channel.AxisPercentText = "—";
            channel.Raw = 0;
            channel.Span = 0;
            channel.Zero = 0;
            channel.Valid = false;
            channel.SensorStatusText = string.Empty;
            channel.SensorStatusKind = "none";
            channel.InvalidSinceTick = null;
            return;
        }

        channel.HasData = true;
        var data = snapshot.For(channel.IsGas);
        channel.Raw = data.Raw;
        channel.Axis = data.Axis;
        channel.Zero = data.Zero;
        channel.Span = data.Span;
        channel.Valid = data.Valid;
        // E10-fix1 (#3/#6/#7): configuration fields (dead zone, curve mode,
        // custom points) are authoritative only from full DATA, exactly like
        // the original (STREAM never touches them). Applying them from every
        // STREAM snapshot reverted local slider/tile edits at 10 Hz.
        // E10 acceptance fix (A2): while a newer user edit is armed in the session
        // (ApplyPending), a DATA read-back of the previous write must not roll the
        // editor values back to the older device values. After a failed write the
        // session drops the armed edit (ApplyPending=false), so controller truth
        // from the recovery DATA applies normally again.
        if (snapshot.IsFullData && !(_session?.ApplyPending ?? false))
        {
            channel.Deadzone = data.Deadzone;
            channel.CurveMode = data.Curve;
            if (!PedalProtocol.SamePoints(channel.CustomPoints, data.Points))
                channel.CustomPoints = data.Points;
        }

        channel.AxisPercentValue = PedalProtocol.AxisPercentValue(data.Axis);
        channel.AxisPercentText = channel.AxisPercentValue.ToString(CultureInfo.InvariantCulture) + "%";
        UpdateSensorStatus(channel, snapshot);
    }

    private void UpdateSensorStatus(PedalChannelViewModel channel, PedalSnapshot snapshot)
    {
        if (!snapshot.CompatibleReceived)
        {
            channel.SensorStatusText = string.Empty;
            channel.SensorStatusKind = "none";
            channel.InvalidSinceTick = null;
            return;
        }

        var data = snapshot.For(channel.IsGas);
        if (!data.Valid)
        {
            channel.InvalidSinceTick ??= Environment.TickCount;
            bool show = unchecked(Environment.TickCount - channel.InvalidSinceTick.Value) >= 1000;
            channel.SensorStatusText = show ? _loc["Page_Pedals_NoSignal"] : string.Empty;
            channel.SensorStatusKind = show ? "nonsignal" : "none";
            return;
        }

        channel.InvalidSinceTick = null;
        int bit = channel.IsGas ? 2 : 1;
        if ((snapshot.MaxKnownMask & bit) == 0)
        {
            channel.SensorStatusText = _loc["Page_Pedals_SetMax"];
            channel.SensorStatusKind = "setmax";
        }
        else
        {
            channel.SensorStatusText = string.Empty;
            channel.SensorStatusKind = "none";
        }
    }

    internal int SessionStateRefreshCountForTests { get; private set; }

    /// <summary>True while a pedal hardware operation/calibration is actively in flight.</summary>
    public bool HasActiveOperation => CalibrationDialogOpen || (_session?.HasActiveOperation ?? false);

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

    private void RefreshSessionState()
    {
        SessionStateRefreshCountForTests++;
        ReportActiveOperationChanged();
        // Keep the П-4 signature baseline in sync with every refresh cause
        // (StateChanged / command result / language), not only snapshot-driven ones.
        if (_session?.Snapshot is { } currentSnapshot)
        {
            _lastSessionSignature = ComputeSessionSignature(currentSnapshot);
            _hasSessionSignature = true;
        }
        bool connected = _session?.IsConnected == true;
        IsSessionConnected = connected;
        CanEdit = _session?.CanEditDevice ?? false;
        // E10 acceptance fix (A): VISUAL availability is decoupled from the write
        // flight. ControlsAvailable now follows DeviceControlsAvailable
        // (Ready||Changing||Refreshing, calibration not busy, flash known), so the
        // page and editor markers no longer grey out for the duration of every
        // settings write (the E8 I-9 flicker). CanEdit (Ready-only) remains the
        // COMMAND guard for immediate commands (curve-point commit, preset save);
        // debounced slider/tile edits made during flight are coalesced by the
        // session QueueApply and sent after Ready — never silently dropped.
        ControlsAvailable = (_session?.DeviceControlsAvailable ?? false) &&
            (_session?.CalibrationCs ?? 2) != 2 &&
            (_session?.Snapshot?.Flash ?? 1) != 1;
        ApplyPending = _session?.ApplyPending ?? false;
        ConnectToggleEnabled = _session is null || _session.IsConnected || !_session.IsBusyClosing;
        RefreshChannelAvailability(Brake);
        RefreshChannelAvailability(Gas);
        RefreshFirmwareStrip();
        string connText = SettingsConnectionText;
        if (connText != _lastSettingsConnectionText)
        {
            _lastSettingsConnectionText = connText;
            OnPropertyChanged(nameof(SettingsConnectionText));
        }
        // Keep the D08 combo on the actually used port after (re)connects.
        if (connected && _session?.PortName is { } port)
        {
            if (!Ports.Contains(port)) Ports.Add(port);
            SelectedPort = port;
        }

        if (_session is null) return;
        if (!connected)
        {
            if (_lastResult?.Kind == PedalResultKind.LinkClosed)
                SetStatus(_session.AutoConnectSuppressed ? _loc["Pedals_Status_Lost"] : _loc["Pedals_Status_LostAuto"], isError: true);
            else if (_session.AutoConnectSuppressed)
                SetStatus(_loc["Dialog_Pedals_Disconnected"], isError: false);
            else if (_lastResult?.Kind is null or PedalResultKind.None)
                SetStatus(_loc["Pedals_Status_Waiting"], isError: false);
            return;
        }

        if (_session.State == PedalLinkState.Version)
        {
            SetStatus(string.Format(CultureInfo.InvariantCulture, _loc["Pedals_Status_CheckingFmt"], _session.PortName), isError: false);
        }
        else if (_lastResult?.Kind is null or PedalResultKind.None)
        {
            SetStatus(string.Format(CultureInfo.InvariantCulture, _loc["Dialog_Pedals_ConnectedFmt"], _session.PortName), isError: false);
        }
    }

    private void RefreshChannelAvailability(PedalChannelViewModel channel)
    {
        // E12.4 (D7): editing is locked without device data (disconnected).
        bool available = ControlsAvailable && channel.HasData;
        channel.ControlsEnabled = available;
        // E12.4 (D4-1 residual): the preset LIST (combo + delete) is Ready-only.
        // Verified: selecting a preset during Changing/Refreshing silently
        // reverted (OnPresetSelectionChanged -> RevertPresetSelection), so using
        // the list would silently ignore the command. In Ready it is available
        // per the selected preset (delete requires index > 0). CommandsEnabled
        // gates direct commands (save/reset/editor/reset-all/full-reset).
        // Slider edits stay queued via ControlsEnabled; QueueApply untouched.
        channel.PresetsEnabled = CanEdit && channel.HasData && channel.IsUserCurve;
        channel.CommandsEnabled = CanEdit && channel.HasData;
        var snap = _session?.Snapshot;
        // Calibration START follows the Core calibration gate (Ready plus
        // Changing/Refreshing), additionally blocked while cs==2 or flash=1.
        channel.CalibrationEnabled = (_session?.DeviceControlsAvailable ?? false) &&
            (_session?.CalibrationApiSupported ?? false) &&
            (_session?.CalibrationCs ?? 2) != 2 &&
            (snap?.Flash ?? 1) != 1 &&
            !CalibrationDialogOpen &&
            (snap?.For(channel.IsGas).Valid ?? false);
    }

    partial void OnCalibrationDialogOpenChanged(bool value)
    {
        RefreshChannelAvailability(Brake);
        RefreshChannelAvailability(Gas);
        ReportActiveOperationChanged();
    }

    private void RefreshFirmwareStrip()
    {
        string? version = _session?.FirmwareVersion;
        string firmware = version is not null
            ? string.Format(CultureInfo.InvariantCulture, _loc["Page_Pedals_FirmwareFmt"], version)
            : _loc["Page_Pedals_FirmwareUnknown"];
        FirmwareStripText = "STM32F103   |   " + firmware;
    }

    private void OnCommandResult(PedalCommandResult result)
    {
        _lastResult = result;
        if (result.Kind == PedalResultKind.None)
        {
            StatusText = string.Empty;
            StatusIsError = false;
            SettingsResultText = string.Empty;
        }
        else
        {
            // E12.4 (D4): every non-None command result is a user-facing error
            // AND is journaled with its technical detail (no file paths occur
            // here; the text is localized).
            Journal?.Invoke(DiagLevel.Error, "Diag_MsgPedalCommandFailed",
                new object[] { result.Kind.ToString(), SafeDetail(result.Detail) });
            string text = TextFor(result);
            SetStatus(text, isError: true);
            SettingsResultText = text;
        }

        RefreshSessionState();
    }

    private string TextFor(PedalCommandResult result) => result.Kind switch
    {
        // E12.4 (D4): firmware errors show a localized message to the user;
        // the raw device line stays only in the journal (logged in
        // OnCommandResult).
        PedalResultKind.FirmwareError => _loc["Pedals_FirmwareError"],
        PedalResultKind.FlashUnknownBlocked => _loc["Pedals_FlashUnknown"],
        PedalResultKind.CalibrationBusyBlocked => _loc["Pedals_CalBusyBlocked"],
        PedalResultKind.WaitApplyPending => _loc["Pedals_WaitApply"],
        PedalResultKind.QueryExhausted => _loc["Pedals_QExhausted"],
        PedalResultKind.GetBudgetExhausted => _loc["Pedals_GetBudget"],
        PedalResultKind.NoResponse => _loc["Pedals_NoResponse"],
        PedalResultKind.NoTelemetry => _loc["Pedals_NoTelemetry"],
        PedalResultKind.PortUnavailable => string.Format(CultureInfo.InvariantCulture, _loc["Pedals_PortUnavailableFmt"], result.Detail),
        PedalResultKind.LinkClosed => _session?.AutoConnectSuppressed == true ? _loc["Pedals_Status_Lost"] : _loc["Pedals_Status_LostAuto"],
        PedalResultKind.IncompatibleProtocol => _loc["Pedals_IncompatibleProto"],
        PedalResultKind.IncompatibleAxisRange => _loc["Pedals_IncompatibleAxmax"],
        PedalResultKind.IncompatibleCalApi => _loc["Pedals_IncompatibleCalapi"],
        PedalResultKind.CalibrationApiMissing => _loc["Pedals_CalApiMissing"],
        PedalResultKind.CalibrationAlreadyActive => _loc["Pedals_CalAlready"],
        _ => string.Empty,
    };

    private void SetStatus(string text, bool isError)
    {
        StatusText = text;
        StatusIsError = isError;
    }

    // ---- edits ----

    private void OnChannelUserEdit(object? sender, EventArgs e)
    {
        if (_applyingSnapshot || _session is null) return;
        if (sender is PedalChannelViewModel channel) RefreshChannelAvailability(channel);
        _session.QueueApply(Brake.Deadzone, Gas.Deadzone, Brake.CurveMode, Gas.CurveMode);
        ReportActiveOperationChanged();
    }

    [RelayCommand]
    private void SelectCurve(string? key)
    {
        if (_session is null || !ControlsAvailable || string.IsNullOrEmpty(key) || key.Length != 2) return;
        var channel = ChannelFor(key[0] == 'T');
        int mode = key[1] - '0';
        if (mode is < 0 or > PedalProtocol.UserCurve) return;
        channel.CurveMode = mode;
    }

    /// <summary>Curve-editor commit point (page wires its editor here).</summary>
    public bool TryCommitCurvePoint(bool isGas, int index, int value)
    {
        var channel = ChannelFor(isGas);
        if (_session is null || !CanEdit || _session.ApplyPending || !channel.IsUserCurve) return false;
        if (index < 0 || index >= PedalProtocol.PointCount) return false;
        int old = channel.CustomPoints[index];
        if (old == value) return true;
        channel.CustomPoints[index] = value;
        if (!_session.SendSetCurve(isGas, channel.CustomPoints, PedalProtocol.UserCurve))
        {
            channel.CustomPoints[index] = old;
            return false;
        }

        return true;
    }

    [RelayCommand]
    private void ResetCurve(string? key)
    {
        if (_session is null || string.IsNullOrEmpty(key)) return;
        var channel = ChannelFor(key[0] == 'T');
        if (!channel.IsUserCurve) return;
        if (!CanEdit)
        {
            if (_session.IsConnected)
                SetStatus(_loc["Pedals_WaitApply"], isError: true);
            return;
        }
        _session.ResetCustomCurve(channel.IsGas);
    }

    [RelayCommand]
    private void ResetAll()
    {
        if (_session is null) return;
        if (!CanEdit)
        {
            if (_session.IsConnected)
                SetStatus(_loc["Pedals_WaitApply"], isError: true);
            return;
        }
        if (Confirm(_loc["Dialog_Pedals_ResetAllTitle"], _loc["Dialog_Pedals_ResetAllMessage"],
                _loc["Dialog_Pedals_ResetAction"], _loc["Common_Cancel"]))
            _session.SendResetAll();
    }

    // ---- curve presets ----

    private void RefreshPresetItems(PedalChannelViewModel channel)
    {
        var store = StoreFor(channel.IsGas);
        _presetsLoading = true;
        try
        {
            channel.PresetItems.Clear();
            channel.PresetItems.Add(_loc["Page_Pedals_NewPreset"]);
            foreach (var item in store.Items) channel.PresetItems.Add(item.Name);
        }
        finally
        {
            _presetsLoading = false;
        }
    }

    private void SyncPresetSelection(PedalChannelViewModel channel)
    {
        var store = StoreFor(channel.IsGas);
        // E10-fix4 #3 (owner decision): the selected preset is the editing/
        // saving target, not an equality indicator. Sync by name only (in
        // UserCurve); point edits never move the selection to "New preset".
        int index = channel.CurveMode == PedalProtocol.UserCurve
            ? store.Items.FindIndex(p => string.Equals(p.Name, store.Selected, StringComparison.OrdinalIgnoreCase))
            : -1;
        _presetsLoading = true;
        try
        {
            channel.SelectedPresetIndex = index + 1;
            channel.PreviousPresetIndex = index + 1;
        }
        finally
        {
            _presetsLoading = false;
        }

        if (channel.IsGas) _gasPresetSynced = true;
        else _brakePresetSynced = true;
    }

    private void OnPresetSelectionChanged(PedalChannelViewModel channel)
    {
        if (_presetsLoading || _applyingSnapshot)
        {
            channel.PreviousPresetIndex = channel.SelectedPresetIndex;
            return;
        }

        if (_session is null || !CanEdit || !channel.IsUserCurve)
        {
            RevertPresetSelection(channel);
            return;
        }

        channel.PreviousPresetIndex = channel.SelectedPresetIndex;
        if (channel.SelectedPresetIndex <= 0) return;
        var store = StoreFor(channel.IsGas);
        int pi = channel.SelectedPresetIndex - 1;
        if (pi < 0 || pi >= store.Items.Count) return;
        var preset = store.Items[pi];
        if (!_session.TryApplyPresetCurve(channel.IsGas, preset.Name, preset.Points))
            SyncPresetSelection(channel);
    }

    private void RevertPresetSelection(PedalChannelViewModel channel)
    {
        _presetsLoading = true;
        try { channel.SelectedPresetIndex = channel.PreviousPresetIndex; }
        finally { _presetsLoading = false; }
    }

    private void OnPresetSelectionConfirmed(bool isGas, string name)
    {
        var channel = ChannelFor(isGas);
        var store = StoreFor(isGas);
        var outcome = store.TrySave(store.Items, name, out string? detail);
        if (outcome == PedalPresetSaveOutcome.Saved)
        {
            SyncPresetSelection(channel);
        }
        else if (outcome == PedalPresetSaveOutcome.SnapshotConflict)
        {
            RefreshPresetItems(channel);
            SyncPresetSelection(channel);
            SetStatus(_loc["Pedals_PresetConflict"], isError: true);
            JournalPreset(store, detail, isError: false);
        }
        else if (outcome == PedalPresetSaveOutcome.Busy)
        {
            // E12.4 (D4-3): uniform with SavePreset/DeletePreset — localized
            // busy text and Warn journal level.
            SetStatus(_loc["Pedals_PresetBusy"], isError: true);
            JournalPreset(store, detail, isError: false);
        }
        else
        {
            SetStatus(StoreFailureText(store, detail), isError: true);
            JournalPreset(store, detail, isError: true);
        }
    }

    /// <summary>E12.4 (D4): user-facing store failure is localized and contains
    /// no absolute paths; the sanitized detail goes to the journal instead.</summary>
    private string StoreFailureText(PedalPresetStore store, string? detail) => _loc["Pedals_PresetStoreFailed"];

    [RelayCommand]
    private void SavePreset(string? key)
    {
        if (_session is null || string.IsNullOrEmpty(key)) return;
        if (!CanEdit)
        {
            if (_session.IsConnected)
                SetStatus(_loc["Pedals_WaitApply"], isError: true);
            return;
        }
        var channel = ChannelFor(key[0] == 'T');
        if (!channel.IsUserCurve) return;
        var store = StoreFor(channel.IsGas);
        int[] points = (int[])channel.CustomPoints.Clone();
        var items = new List<PedalCurvePreset>(store.Items);
        int selected = channel.SelectedPresetIndex - 1;
        int target = selected >= 0 && selected < items.Count ? selected : -1;
        string name;
        if (target >= 0)
        {
            name = items[target].Name;
        }
        else
        {
            string suggested = (channel.IsGas ? _loc["Page_Pedals_Gas"] : _loc["Page_Pedals_Brake"]) + " " +
                               DateTime.Now.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);
            string? entered = PromptName(suggested);
            if (entered is null) return;
            if (!PedalPresetStore.IsValidPresetName(entered, out string trimmed))
            {
                ShowInfo(_loc["Dialog_Pedals_Title"], _loc["Dialog_PedalPreset_NameInvalid"]);
                Journal?.Invoke(DiagLevel.Warn, "Diag_MsgPedalPresetError", new object[] { "invalid preset name" });
                return;
            }

            name = trimmed;
            target = items.FindIndex(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (target >= 0) name = items[target].Name;
        }

        if (target >= 0 && !Confirm(_loc["Dialog_PedalPreset_OverwriteTitle"],
                string.Format(CultureInfo.InvariantCulture, _loc["Dialog_PedalPreset_OverwriteFmt"], name),
                _loc["Dialog_PedalPreset_OverwriteAction"], _loc["Common_Cancel"], compact: true))
            return;

        var preset = new PedalCurvePreset(name, points);
        if (target >= 0) items[target] = preset;
        else items.Add(preset);

        var outcome = store.TrySave(items, name, out string? detail);
        if (outcome == PedalPresetSaveOutcome.Saved)
        {
            RefreshPresetItems(channel);
            // E9 U11: TrySave set store.Selected = name and Items = items, so
            // SyncPresetSelection reproduces the former manual block (its
            // UserCurve check holds here via the SavePreset entry guard).
            SyncPresetSelection(channel);
        }
        else if (outcome == PedalPresetSaveOutcome.SnapshotConflict)
        {
            RefreshPresetItems(channel);
            SyncPresetSelection(channel);
            SetStatus(_loc["Pedals_PresetConflict"], isError: true);
            JournalPreset(store, detail, isError: false);
        }
        else if (outcome == PedalPresetSaveOutcome.Busy)
        {
            SetStatus(_loc["Pedals_PresetBusy"], isError: true);
            JournalPreset(store, detail, isError: false);
        }
        else
        {
            ShowInfo(_loc["Dialog_Pedals_Title"], StoreFailureText(store, detail));
            JournalPreset(store, detail, isError: true);
        }
    }

    [RelayCommand]
    private void DeletePreset(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        var channel = ChannelFor(key[0] == 'T');
        if (!channel.IsUserCurve) return;
        var store = StoreFor(channel.IsGas);
        int pi = channel.SelectedPresetIndex - 1;
        if (pi < 0 || pi >= store.Items.Count)
        {
            ShowInfo(_loc["Dialog_Pedals_Title"], _loc["Pedals_PresetSelectFirst"]);
            return;
        }

        string deleted = store.Items[pi].Name;
        if (!Confirm(_loc["Dialog_PedalPreset_DeleteTitle"],
                string.Format(CultureInfo.InvariantCulture, _loc["Dialog_PedalPreset_DeleteFmt"], deleted),
                _loc["Dialog_PedalPreset_DeleteAction"], _loc["Common_Cancel"], compact: true))
            return;

        var items = new List<PedalCurvePreset>(store.Items);
        items.RemoveAt(pi);
        string selected = string.Equals(store.Selected, deleted, StringComparison.OrdinalIgnoreCase) ? "" : store.Selected;
        var outcome = store.TrySave(items, selected, out string? detail);
        if (outcome == PedalPresetSaveOutcome.Saved)
        {
            RefreshPresetItems(channel);
            SyncPresetSelection(channel);
        }
        else if (outcome == PedalPresetSaveOutcome.SnapshotConflict)
        {
            RefreshPresetItems(channel);
            SyncPresetSelection(channel);
            SetStatus(_loc["Pedals_PresetConflict"], isError: true);
            JournalPreset(store, detail, isError: false);
        }
        else if (outcome == PedalPresetSaveOutcome.Busy)
        {
            SetStatus(_loc["Pedals_PresetBusy"], isError: true);
            JournalPreset(store, detail, isError: false);
        }
        else
        {
            ShowInfo(_loc["Dialog_Pedals_Title"], StoreFailureText(store, detail));
            JournalPreset(store, detail, isError: true);
        }
    }

    // ---- dialogs ----

    [RelayCommand]
    private void OpenSettings()
    {
        if (SettingsDialogOverride is not null)
        {
            SettingsDialogOverride();
            return;
        }

        RefreshPorts();
        var dialog = new PedalsSettingsDialog(this);
        if (Application.Current?.MainWindow is not null) dialog.Owner = Application.Current.MainWindow;
        dialog.ShowDialog();
    }

    [RelayCommand]
    private void OpenCalibration(string? key)
    {
        if (_session is null || string.IsNullOrEmpty(key) || key.Length != 2) return;
        bool isGas = key[0] == 'T';
        bool zeroKind = key[1] == '0';
        var channel = ChannelFor(isGas);
        if (!channel.CalibrationEnabled) return;

        if (CalibrationDialogOverride is not null)
        {
            CalibrationDialogOverride(isGas, zeroKind);
            return;
        }

        var dialog = new CalibrationDialog(this, isGas, zeroKind);
        if (Application.Current?.MainWindow is not null) dialog.Owner = Application.Current.MainWindow;
        CalibrationDialogOpen = true;
        try
        {
            dialog.ShowDialog();
        }
        finally
        {
            CalibrationDialogOpen = false;
            RefreshSessionState();
        }
    }

    internal bool Confirm(string title, string message, string confirmText, string cancelText, bool compact = false)
    {
        if (ConfirmationOverride is not null) return ConfirmationOverride(title, message, confirmText, cancelText);
        bool granted = false;
        var app = Application.Current;
        if (app is not null)
        {
            app.Dispatcher.Invoke(() =>
            {
                var dialog = new ConfirmDialog(title, message, confirmText, cancelText, compact: compact);
                if (app.MainWindow is not null) dialog.Owner = app.MainWindow;
                granted = dialog.ShowDialog() == true;
            });
        }

        return granted;
    }

    internal string? PromptName(string suggested)
    {
        if (PromptNameOverride is not null) return PromptNameOverride(suggested);
        string? result = null;
        var app = Application.Current;
        if (app is not null)
        {
            app.Dispatcher.Invoke(() =>
            {
                var dialog = new TextInputDialog(
                    _loc["Dialog_PedalPreset_NameTitle"],
                    _loc["Dialog_PedalPreset_NameLabel"],
                    suggested,
                    _loc["Dialog_PedalPreset_SaveAction"],
                    _loc["Common_Cancel"],
                    hintText: null,
                    errorText: _loc["Dialog_PedalPreset_NameInvalid"],
                    validator: candidate => PedalPresetStore.IsValidPresetName(candidate, out _))
                {
                    Owner = app.MainWindow,
                };
                if (dialog.ShowDialog() == true) result = dialog.EnteredName;
            });
        }

        return result;
    }

    internal void ShowInfo(string title, string message)
    {
        if (InfoOverride is not null)
        {
            InfoOverride(title, message);
            return;
        }

        var app = Application.Current;
        if (app is not null)
        {
            app.Dispatcher.Invoke(() =>
            {
                var dialog = new TextInfoDialog(title, message, _loc["Common_Close"], compact: true)
                {
                    Owner = app.MainWindow,
                };
                dialog.ShowDialog();
            });
        }
    }

    // Calibration entry points used by CalibrationDialog.
    public bool StartCalibration(bool zeroKind, bool isGas) => _session?.TryStartCalibration(zeroKind, isGas) ?? false;

    public bool SendCalibrationAttempt(bool zeroKind, bool isGas, string suffix)
        => _session?.TrySendCalibrationAttempt((zeroKind ? "CAL0_" : "CALMAX_") + suffix, isGas) ?? false;

    public bool SaveCalibration(bool zeroKind, bool isGas, int candidateZero, int candidateSpan)
        => _session?.TrySaveCalibration(zeroKind, isGas, candidateZero, candidateSpan) ?? false;

    public void StartCalibrationHeartbeat() => _session?.StartHeartbeat();

    public void StopCalibrationHeartbeat() => _session?.StopHeartbeat();

    public void RefreshTexts()
    {
        RefreshPresetItems(Brake);
        RefreshPresetItems(Gas);
        var snap = _session?.Snapshot;
        if (snap is not null)
        {
            // Recompute sensor texts in the new language without applying a whole snapshot.
            UpdateSensorStatusTextOnly(Brake, snap);
            UpdateSensorStatusTextOnly(Gas, snap);
        }

        if (_lastResult is { Kind: not PedalResultKind.None } lr)
        {
            string text = TextFor(lr);
            SetStatus(text, isError: true);
            SettingsResultText = text;
        }
        OnPropertyChanged(nameof(ConnectButtonText));
        RefreshSessionState();
    }

    private void UpdateSensorStatusTextOnly(PedalChannelViewModel channel, PedalSnapshot snapshot)
    {
        if (channel.SensorStatusKind == "nonsignal")
            channel.SensorStatusText = _loc["Page_Pedals_NoSignal"];
        else if (channel.SensorStatusKind == "setmax")
            channel.SensorStatusText = _loc["Page_Pedals_SetMax"];
    }

    private static void Ui(Action action)
    {
        var app = Application.Current;
        if (app is null || app.Dispatcher.CheckAccess())
        {
            action();
            return;
        }

        app.Dispatcher.BeginInvoke(action);
    }
}
