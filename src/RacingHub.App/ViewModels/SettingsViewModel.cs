using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RacingHub.App.Settings;

namespace RacingHub.App.ViewModels;

/// <summary>E16.2: which wheel-centering assignment, if any, is being captured.</summary>
public enum WheelCenterCaptureKind
{
    None,
    Keyboard,
    Controller,
}

/// <summary>
/// E16.2: classification of a fed controller capture event. Only physical
/// HID gamepad/joystick buttons may be assigned to the controller row;
/// keyboard, mouse and axis events are rejected (the real HID feed that
/// produces <see cref="HidGamepadButton"/> arrives in E16.4).
/// </summary>
public enum WheelCenterInputKind
{
    HidGamepadButton,
    Keyboard,
    Mouse,
    Axis,
}

/// <summary>
/// E15.1 settings page state. The four behavior flags are mirrors of the
/// persisted <see cref="AppSettings"/> values: every change goes through the
/// single settings gate in App (the delegate returns its success), and a
/// failed/blocked write rolls the mirror back so the UI never shows a value
/// that is not in the file. Language is deliberately not stored here — its
/// single runtime source is <see cref="MainViewModel.Loc"/> and the page
/// binds the existing SetLanguageCommand. Tray/autostart effects are
/// applied by App only after the delegate reports a successful write.
/// E16.2 adds the wheel-centering assignment mirrors and capture state on
/// the same save/rollback pattern. Physical events arrive through the
/// TryFeed* methods: the keyboard feed is driven by the Raw Input keyboard
/// service (E16.3) and the controller feed by the Raw Input HID service
/// (E16.4).
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    private readonly Func<string, bool, bool>? _saveSetting;
    private readonly Func<string?, string?, int?, bool>? _saveWheelCenterAssignments;

    private bool _startWithWindows;
    private bool _startInTray;
    private bool _minimizeToTray;
    private bool _closeToTray;
    private bool _autoApplyProfiles;

    private string? _wheelCenterKeyboardHotkey;
    private string? _wheelCenterControllerDeviceId;
    private int? _wheelCenterControllerButton;
    private string? _wheelCenterControllerDeviceName;
    private WheelCenterCaptureKind _wheelCenterCaptureKind;

    public SettingsViewModel(
        AppSettings? initial,
        Func<string, bool, bool>? saveSetting,
        Func<string?, string?, int?, bool>? saveWheelCenterAssignments = null)
    {
        _saveSetting = saveSetting;
        _saveWheelCenterAssignments = saveWheelCenterAssignments;
        _startWithWindows = initial?.StartWithWindows ?? false;
        _startInTray = initial?.StartInTray ?? false;
        _minimizeToTray = initial?.MinimizeToTray ?? false;
        _closeToTray = initial?.CloseToTray ?? false;
        _autoApplyProfiles = initial?.AutoApplyProfiles ?? false;

        // E16.1 storage already normalizes on load/save; normalize again so a
        // directly constructed view model never shows an unusable assignment.
        _wheelCenterKeyboardHotkey = WheelCenterAssignments.NormalizeKeyboard(initial?.WheelCenterKeyboardHotkey);
        if (WheelCenterAssignments.TryNormalizeController(
                initial?.WheelCenterControllerDeviceId,
                initial?.WheelCenterControllerButton,
                out string? deviceId,
                out int? button))
        {
            _wheelCenterControllerDeviceId = deviceId;
            _wheelCenterControllerButton = button;
        }
    }

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set => SetOption(ref _startWithWindows, value, nameof(AppSettings.StartWithWindows), nameof(StartWithWindows));
    }

    public bool StartInTray
    {
        get => _startInTray;
        set => SetOption(ref _startInTray, value, nameof(AppSettings.StartInTray), nameof(StartInTray));
    }

    public bool MinimizeToTray
    {
        get => _minimizeToTray;
        set => SetOption(ref _minimizeToTray, value, nameof(AppSettings.MinimizeToTray), nameof(MinimizeToTray));
    }

    public bool CloseToTray
    {
        get => _closeToTray;
        set => SetOption(ref _closeToTray, value, nameof(AppSettings.CloseToTray), nameof(CloseToTray));
    }

    /// <summary>E18.2: automatic-profiles master switch mirror, persisted
    /// through the settings gate like the other behavior flags (rollback on
    /// save failure via <see cref="SetOption"/>).</summary>
    public bool AutoApplyProfiles
    {
        get => _autoApplyProfiles;
        set => SetOption(ref _autoApplyProfiles, value, nameof(AppSettings.AutoApplyProfiles), nameof(AutoApplyProfiles));
    }

    private void SetOption(ref bool field, bool value, string settingName, string propertyName)
    {
        if (field == value)
        {
            return;
        }

        bool previous = field;
        field = value;
        OnPropertyChanged(propertyName);

        if (_saveSetting is not null && !_saveSetting(settingName, value))
        {
            field = previous;
            OnPropertyChanged(propertyName);
        }
    }

    // ---- E16.2 wheel-centering assignments ----

    /// <summary>Canonical keyboard combination (e.g. "Ctrl+Alt+K"), or null when unassigned.</summary>
    public string? WheelCenterKeyboardHotkey => _wheelCenterKeyboardHotkey;

    /// <summary>Stable controller identifier captured in E16.4; retained, never displayed as text.</summary>
    public string? WheelCenterControllerDeviceId => _wheelCenterControllerDeviceId;

    /// <summary>Assigned controller button number (stored 0-based canonical
    /// DataIndex), or null when unassigned.</summary>
    public int? WheelCenterControllerButton => _wheelCenterControllerButton;

    /// <summary>Assigned controller button number for display (1-based), or
    /// null when unassigned.</summary>
    public int? WheelCenterControllerButtonDisplay =>
        _wheelCenterControllerButton is { } button ? button + 1 : null;

    /// <summary>Runtime friendly name of the currently connected assigned
    /// device (never persisted; null while it is not connected/identified).</summary>
    public string? WheelCenterControllerDeviceName => _wheelCenterControllerDeviceName;

    /// <summary>Display suffix " — Name" appended after the button number in
    /// the settings row; null when no runtime name is known.</summary>
    public string? WheelCenterControllerNameSuffix =>
        string.IsNullOrWhiteSpace(_wheelCenterControllerDeviceName)
            ? null
            : $" — {_wheelCenterControllerDeviceName}";

    /// <summary>E16.4: updates the runtime (non-persisted) friendly name shown
    /// next to the assigned controller button. Ignored unless the id matches
    /// the current assignment.</summary>
    public void SetWheelCenterControllerDeviceName(string? deviceId, string? friendlyName)
    {
        if (deviceId is null
            || !string.Equals(deviceId, _wheelCenterControllerDeviceId, StringComparison.Ordinal))
        {
            return;
        }

        string? value = string.IsNullOrWhiteSpace(friendlyName) ? null : friendlyName.Trim();
        if (string.Equals(_wheelCenterControllerDeviceName, value, StringComparison.Ordinal))
        {
            return;
        }

        _wheelCenterControllerDeviceName = value;
        OnPropertyChanged(nameof(WheelCenterControllerDeviceName));
        OnPropertyChanged(nameof(WheelCenterControllerNameSuffix));
    }

    public bool HasKeyboardAssignment => _wheelCenterKeyboardHotkey is not null;

    public bool HasControllerAssignment => _wheelCenterControllerDeviceId is not null && _wheelCenterControllerButton is not null;

    public WheelCenterCaptureKind WheelCenterCaptureKind => _wheelCenterCaptureKind;

    public bool IsCapturingKeyboard => _wheelCenterCaptureKind == WheelCenterCaptureKind.Keyboard;

    public bool IsCapturingController => _wheelCenterCaptureKind == WheelCenterCaptureKind.Controller;

    public bool ShowKeyboardPrompt => IsCapturingKeyboard;

    public bool ShowKeyboardValue => !IsCapturingKeyboard && HasKeyboardAssignment;

    public bool ShowKeyboardNotAssigned => !IsCapturingKeyboard && !HasKeyboardAssignment;

    public bool ShowControllerPrompt => IsCapturingController;

    public bool ShowControllerValue => !IsCapturingController && HasControllerAssignment;

    public bool ShowControllerNotAssigned => !IsCapturingController && !HasControllerAssignment;

    public bool CanClearKeyboardAssignment => HasKeyboardAssignment && !IsCapturingKeyboard;

    public bool CanClearControllerAssignment => HasControllerAssignment && !IsCapturingController;

    [RelayCommand]
    private void BeginAssignKeyboard() => SetWheelCenterCaptureKind(WheelCenterCaptureKind.Keyboard);

    [RelayCommand]
    private void BeginAssignController() => SetWheelCenterCaptureKind(WheelCenterCaptureKind.Controller);

    [RelayCommand(CanExecute = nameof(CanClearKeyboardAssignment))]
    private void ClearKeyboardAssignment()
    {
        if (!CanClearKeyboardAssignment)
        {
            return;
        }

        ApplyWheelCenterAssignments(null, _wheelCenterControllerDeviceId, _wheelCenterControllerButton);
    }

    [RelayCommand(CanExecute = nameof(CanClearControllerAssignment))]
    private void ClearControllerAssignment()
    {
        if (!CanClearControllerAssignment)
        {
            return;
        }

        ApplyWheelCenterAssignments(_wheelCenterKeyboardHotkey, null, null);
    }

    /// <summary>Cancels an unfinished assignment (Esc, or leaving the Settings page),
    /// preserving the previously assigned values.</summary>
    public void CancelWheelCenterCapture() => SetWheelCenterCaptureKind(WheelCenterCaptureKind.None);

    /// <summary>
    /// Feeds one keyboard capture event (modifier tokens plus the pressed key).
    /// Returns true when a valid combination was captured and persisted (or was
    /// already assigned). Invalid input returns false, keeps the previous
    /// assignment and stays in capture; a valid combination whose save fails
    /// ends the capture with the previous assignment restored.
    /// </summary>
    public bool TryFeedKeyboardCapture(IEnumerable<string>? modifiers, string? key)
    {
        if (!IsCapturingKeyboard || string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var parts = new List<string>();
        if (modifiers is not null)
        {
            parts.AddRange(modifiers);
        }

        parts.Add(key);
        if (!WheelCenterAssignments.TryParseKeyboard(string.Join("+", parts), out WheelCenterKeyboardCombo combo))
        {
            return false;
        }

        SetWheelCenterCaptureKind(WheelCenterCaptureKind.None);
        if (string.Equals(combo.Canonical, _wheelCenterKeyboardHotkey, StringComparison.Ordinal))
        {
            return true;
        }

        return ApplyWheelCenterAssignments(combo.Canonical, _wheelCenterControllerDeviceId, _wheelCenterControllerButton);
    }

    /// <summary>
    /// Feeds one controller capture event. Only
    /// <see cref="WheelCenterInputKind.HidGamepadButton"/> events are accepted;
    /// keyboard, mouse and axis events return false and keep the previous
    /// assignment. A valid event whose save fails ends the capture with the
    /// previous assignment restored.
    /// </summary>
    public bool TryFeedControllerCapture(WheelCenterInputKind kind, string? deviceId, int? button)
    {
        if (!IsCapturingController || kind != WheelCenterInputKind.HidGamepadButton)
        {
            return false;
        }

        if (!WheelCenterAssignments.TryNormalizeController(deviceId, button, out string? canonicalDeviceId, out int? canonicalButton))
        {
            return false;
        }

        SetWheelCenterCaptureKind(WheelCenterCaptureKind.None);
        if (string.Equals(canonicalDeviceId, _wheelCenterControllerDeviceId, StringComparison.Ordinal)
            && canonicalButton == _wheelCenterControllerButton)
        {
            return true;
        }

        return ApplyWheelCenterAssignments(_wheelCenterKeyboardHotkey, canonicalDeviceId, canonicalButton);
    }

    private void SetWheelCenterCaptureKind(WheelCenterCaptureKind kind)
    {
        if (_wheelCenterCaptureKind == kind)
        {
            return;
        }

        _wheelCenterCaptureKind = kind;
        OnPropertyChanged(nameof(WheelCenterCaptureKind));
        OnPropertyChanged(nameof(IsCapturingKeyboard));
        OnPropertyChanged(nameof(IsCapturingController));
        OnPropertyChanged(nameof(ShowKeyboardPrompt));
        OnPropertyChanged(nameof(ShowKeyboardValue));
        OnPropertyChanged(nameof(ShowKeyboardNotAssigned));
        OnPropertyChanged(nameof(ShowControllerPrompt));
        OnPropertyChanged(nameof(ShowControllerValue));
        OnPropertyChanged(nameof(ShowControllerNotAssigned));
        ClearKeyboardAssignmentCommand.NotifyCanExecuteChanged();
        ClearControllerAssignmentCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Applies the full assignment state through the settings gate
    /// delegate; rolls the mirrors back when the write fails or is blocked.</summary>
    private bool ApplyWheelCenterAssignments(string? keyboard, string? deviceId, int? button)
    {
        if (string.Equals(keyboard, _wheelCenterKeyboardHotkey, StringComparison.Ordinal)
            && string.Equals(deviceId, _wheelCenterControllerDeviceId, StringComparison.Ordinal)
            && button == _wheelCenterControllerButton)
        {
            return true;
        }

        string? previousKeyboard = _wheelCenterKeyboardHotkey;
        string? previousDeviceId = _wheelCenterControllerDeviceId;
        int? previousButton = _wheelCenterControllerButton;
        string? previousDeviceName = _wheelCenterControllerDeviceName;

        _wheelCenterKeyboardHotkey = keyboard;
        _wheelCenterControllerDeviceId = deviceId;
        _wheelCenterControllerButton = button;
        if (!string.Equals(previousDeviceId, deviceId, StringComparison.Ordinal))
        {
            _wheelCenterControllerDeviceName = null;
        }

        RaiseWheelCenterAssignmentsChanged();

        if (_saveWheelCenterAssignments is not null && !_saveWheelCenterAssignments(keyboard, deviceId, button))
        {
            _wheelCenterKeyboardHotkey = previousKeyboard;
            _wheelCenterControllerDeviceId = previousDeviceId;
            _wheelCenterControllerButton = previousButton;
            _wheelCenterControllerDeviceName = previousDeviceName;
            RaiseWheelCenterAssignmentsChanged();
            return false;
        }

        return true;
    }

    private void RaiseWheelCenterAssignmentsChanged()
    {
        OnPropertyChanged(nameof(WheelCenterKeyboardHotkey));
        OnPropertyChanged(nameof(WheelCenterControllerDeviceId));
        OnPropertyChanged(nameof(WheelCenterControllerButton));
        OnPropertyChanged(nameof(WheelCenterControllerButtonDisplay));
        OnPropertyChanged(nameof(WheelCenterControllerDeviceName));
        OnPropertyChanged(nameof(WheelCenterControllerNameSuffix));
        OnPropertyChanged(nameof(HasKeyboardAssignment));
        OnPropertyChanged(nameof(HasControllerAssignment));
        OnPropertyChanged(nameof(ShowKeyboardValue));
        OnPropertyChanged(nameof(ShowKeyboardNotAssigned));
        OnPropertyChanged(nameof(ShowControllerValue));
        OnPropertyChanged(nameof(ShowControllerNotAssigned));
        ClearKeyboardAssignmentCommand.NotifyCanExecuteChanged();
        ClearControllerAssignmentCommand.NotifyCanExecuteChanged();
    }
}
