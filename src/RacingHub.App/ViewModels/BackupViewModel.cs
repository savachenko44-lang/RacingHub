using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using RacingHub.App.Localization;

namespace RacingHub.App.ViewModels;

public enum BackupRestoreKind
{
    NoChange,
    WriteImmediate,
    WriteAttempt,
    DeferredForceEnabled,
    DeferredPinMode,
    DeferredResetCenterOnZ0,
    Unavailable,
}

public sealed record BackupRestoreItem(
    FieldId Field,
    int Index,
    long TargetValue,
    long? CurrentValue,
    BackupRestoreKind Kind,
    string ReasonKey);

public sealed record BackupRestoreIssue(FieldId Field, int Index, string ReasonKey);

public sealed record BackupResultLine(string Text);

public sealed class BackupRestorePlan
{
    public required IReadOnlyList<BackupRestoreItem> Items { get; init; }

    public int TotalCount => Items.Count;
    public int NoChangeCount => Items.Count(i => i.Kind == BackupRestoreKind.NoChange);
    public int WriteCount => Items.Count(i => i.Kind is not BackupRestoreKind.NoChange and not BackupRestoreKind.Unavailable);
    public int UnavailableCount => Items.Count(i => i.Kind == BackupRestoreKind.Unavailable);
    public IEnumerable<BackupRestoreItem> Writes => Items.Where(i => i.Kind is not BackupRestoreKind.NoChange and not BackupRestoreKind.Unavailable);
    public IEnumerable<BackupRestoreItem> UnavailableItems => Items.Where(i => i.Kind == BackupRestoreKind.Unavailable);
    public BackupRestoreItem? PowerLimitWrite => Items.FirstOrDefault(i =>
        i.Field == FieldId.PowerLimit && i.Kind is BackupRestoreKind.WriteImmediate or BackupRestoreKind.WriteAttempt);
    public bool HasBrakingPwmTransition => Items.Any(i =>
        i.Field == FieldId.PinMode && i.Index == 7 && i.TargetValue == 8
        && i.Kind == BackupRestoreKind.DeferredPinMode);
}

/// <summary>
/// E8 Backup &amp; Restore tab state plus the pure restore-plan builder. No HID,
/// file persistence or write execution happens here: MainViewModel orchestrates
/// existing dialogs/session methods; the writer remains the single protective
/// core pipeline.
/// </summary>
public partial class BackupViewModel : ObservableObject
{
    private readonly LocalizationService _loc;

    public BackupViewModel(LocalizationService loc) => _loc = loc;

    public ObservableCollection<BackupResultLine> RestoreIssues { get; } = [];

    [ObservableProperty] private bool _canCreate;
    [ObservableProperty] private bool _canPickFile;
    [ObservableProperty] private bool _canRestore;
    [ObservableProperty] private bool _isBusy;
    private bool _hasSelectedFile;
    private bool _hasFileInfo;
    private bool _hasRestoreResult;

    [ObservableProperty] private string _currentDeviceText = "";
    [ObservableProperty] private string _selectedFileNameText = "";
    [ObservableProperty] private string _fileDateText = "";
    [ObservableProperty] private string _fileModelText = "";
    [ObservableProperty] private string _fileFirmwareText = "";
    [ObservableProperty] private string _fileSummaryText = "";
    [ObservableProperty] private string _createStatusText = "";
    private string _createStatusKind = "neutral";
    private string _restoreStatusText = "";
    private string _restoreStatusKind = "neutral";
    [ObservableProperty] private string _restoreSummaryText = "";

    public bool HasSelectedFile { get => _hasSelectedFile; private set => SetProperty(ref _hasSelectedFile, value); }
    public bool HasFileInfo { get => _hasFileInfo; private set => SetProperty(ref _hasFileInfo, value); }
    public bool HasRestoreResult { get => _hasRestoreResult; private set => SetProperty(ref _hasRestoreResult, value); }
    public string CreateStatusKind { get => _createStatusKind; private set => SetProperty(ref _createStatusKind, value); }
    public string RestoreStatusText { get => _restoreStatusText; private set => SetProperty(ref _restoreStatusText, value); }
    public string RestoreStatusKind { get => _restoreStatusKind; private set => SetProperty(ref _restoreStatusKind, value); }

    private bool _deviceConnected;
    private bool _sessionReady;
    private bool _busy;
    private string _deviceModel = "";
    private string _deviceFirmware = "";
    private string? _selectedFilePath;
    private DeviceBackup? _selectedBackup;
    private BackupRestorePlan? _plan;
    private string? _createStatusKey;
    private string? _restoreStatusKey;
    private bool _restoreFullSuccess;
    private int _lastRestoredCount;
    private int _lastTotalCount;
    private List<BackupRestoreIssue> _lastIssues = [];

    public DeviceBackup? SelectedBackup => _selectedBackup;
    public BackupRestorePlan? CurrentPlan => _plan;
    public string? SelectedFilePath => _selectedFilePath;

    public void UpdateState(bool deviceConnected, bool canOperate, bool busy, string deviceModel, string deviceFirmware)
    {
        _deviceConnected = deviceConnected;
        _sessionReady = canOperate;
        _busy = busy;
        _deviceModel = deviceModel;
        _deviceFirmware = deviceFirmware;
        IsBusy = busy;
        RefreshTexts();
        UpdateAvailability();
    }

    public void UpdateAvailability()
    {
        bool ready = _sessionReady && !_busy;
        CanCreate = ready;
        CanPickFile = ready;
        CanRestore = ready && _hasSelectedFile && _selectedBackup is not null && _plan is not null;
    }

    public void UpdatePlan(BackupRestorePlan plan)
    {
        _plan = plan;
        RefreshTexts();
        UpdateAvailability();
    }

    public void SetSelectedFile(string path, DeviceBackup backup, BackupRestorePlan plan)
    {
        _selectedFilePath = path;
        _selectedBackup = backup;
        _plan = plan;
        HasSelectedFile = true;
        HasFileInfo = true;
        _restoreStatusKey = null;
        RestoreStatusKind = "neutral";
        RestoreStatusText = "";
        HasRestoreResult = false;
        _lastIssues = [];
        RestoreIssues.Clear();
        RefreshTexts();
        UpdateAvailability();
    }

    public void ClearSelectedFile()
    {
        _selectedFilePath = null;
        _selectedBackup = null;
        _plan = null;
        HasSelectedFile = false;
        HasFileInfo = false;
        HasRestoreResult = false;
        _lastIssues = [];
        RestoreIssues.Clear();
        RefreshTexts();
        UpdateAvailability();
    }

    public void ShowCreateSuccess()
    {
        _createStatusKey = "Page_Backup_CreateSuccess";
        CreateStatusKind = "ok";
        RefreshTexts();
    }

    public void ShowCreateError()
    {
        _createStatusKey = "Page_Backup_CreateError";
        CreateStatusKind = "error";
        RefreshTexts();
    }

    public void ShowFilePickError(string errorToken)
    {
        _restoreStatusKey = errorToken switch
        {
            "unsupported-version" => "Page_Backup_Error_Unsupported",
            "too-large" => "Page_Backup_Error_TooLarge",
            "io" => "Page_Backup_Error_Io",
            _ => "Page_Backup_Error_Invalid",
        };
        RestoreStatusKind = "error";
        HasRestoreResult = false;
        _lastIssues = [];
        RestoreIssues.Clear();
        RefreshTexts();
    }

    public void ShowRestoreProgress()
    {
        _restoreStatusKey = "Page_Backup_Restoring";
        RestoreStatusKind = "neutral";
        HasRestoreResult = false;
        _lastIssues = [];
        RestoreIssues.Clear();
        RefreshTexts();
    }

    public void ShowRestoreMessage(string statusKey, string kind)
    {
        _restoreStatusKey = statusKey;
        RestoreStatusKind = kind;
        HasRestoreResult = false;
        _lastIssues = [];
        RestoreIssues.Clear();
        RefreshTexts();
    }

    public void ShowRestoreCancelled()
    {
        _restoreStatusKey = "Page_Backup_RestoreCancelled";
        RestoreStatusKind = "neutral";
        HasRestoreResult = false;
        _lastIssues = [];
        RestoreIssues.Clear();
        RefreshTexts();
    }

    public void ShowRestoreResult(bool fullSuccess, int restoredCount, int totalCount, IReadOnlyList<BackupRestoreIssue> issues)
    {
        _restoreFullSuccess = fullSuccess;
        _lastRestoredCount = restoredCount;
        _lastTotalCount = totalCount;
        _lastIssues = [.. issues];
        _restoreStatusKey = fullSuccess ? "Page_Backup_RestoreSuccess" : "Page_Backup_RestorePartial";
        RestoreStatusKind = fullSuccess ? "ok" : "warn";
        HasRestoreResult = true;
        RefreshTexts();
    }

    public void RefreshTexts()
    {
        CurrentDeviceText = _deviceConnected
            ? string.Format(CultureInfo.InvariantCulture, _loc["Page_Backup_CurrentDeviceFormat"], _deviceModel, _deviceFirmware)
            : _loc["Page_Backup_DeviceDisconnected"];

        SelectedFileNameText = _hasSelectedFile && _selectedFilePath is not null
            ? Path.GetFileName(_selectedFilePath)
            : _loc["Page_Backup_NoFile"];

        if (_selectedBackup is { } backup)
        {
            FileDateText = string.Format(CultureInfo.InvariantCulture, _loc["Page_Backup_FileDate"],
                backup.CreatedAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
            FileModelText = string.Format(CultureInfo.InvariantCulture, _loc["Page_Backup_FileModel"], backup.DeviceModel);
            FileFirmwareText = string.Format(CultureInfo.InvariantCulture, _loc["Page_Backup_FileFirmware"],
                FormatFirmwareDisplay(backup.FirmwareVersion));
        }
        else
        {
            FileDateText = FileModelText = FileFirmwareText = "";
        }

        FileSummaryText = _plan is { } plan
            ? string.Format(CultureInfo.InvariantCulture, _loc["Page_Backup_SummaryFormat"],
                plan.WriteCount, plan.NoChangeCount, plan.UnavailableCount)
            : "";

        CreateStatusText = _createStatusKey is null ? "" : _loc[_createStatusKey];
        if (_createStatusKey is null)
        {
            CreateStatusKind = "neutral";
        }

        RestoreStatusText = _restoreStatusKey is null ? "" : _loc[_restoreStatusKey];
        if (_restoreStatusKey is null)
        {
            RestoreStatusKind = "neutral";
        }

        RestoreSummaryText = _hasRestoreResult
            ? _restoreFullSuccess
                ? string.Format(CultureInfo.InvariantCulture, _loc["Page_Backup_RestoreSuccessFormat"], _lastRestoredCount, _lastTotalCount)
                : string.Format(CultureInfo.InvariantCulture, _loc["Page_Backup_RestorePartialFormat"], _lastRestoredCount, _lastTotalCount)
            : "";

        RestoreIssues.Clear();
        foreach (BackupRestoreIssue issue in _lastIssues)
        {
            RestoreIssues.Add(new BackupResultLine(FormatIssue(issue)));
        }
    }

    public string FormatIssue(BackupRestoreIssue issue)
        => string.Format(CultureInfo.InvariantCulture, _loc["Page_Backup_IssueFormat"],
            FieldLabel(issue.Field, issue.Index), _loc[issue.ReasonKey]);

    /// <summary>Existing app firmware display format: RC.x.y.z for release type 1,
    /// otherwise the raw tuple string. Applied equally to the current base and
    /// the selected backup file.</summary>
    internal static string FormatFirmwareDisplay(string firmwareVersion)
        => firmwareVersion.StartsWith("1/", StringComparison.Ordinal)
            ? "RC." + firmwareVersion[2..]
            : firmwareVersion;

    internal static BackupRestorePlan BuildPlan(SettingsSnapshot current, DeviceBackup file)
    {
        var compatibility = new FirmwareCompatibility();
        var overrides = new Dictionary<(FieldId Field, int Index), long>();
        var items = new List<BackupRestoreItem>();
        var catalogOrder = new Dictionary<FieldId, int>();
        for (int i = 0; i < FieldCatalog.All.Length; i++)
        {
            catalogOrder[FieldCatalog.All[i].Id] = i;
        }

        foreach (DeviceBackupValue value in file.Values
                     .OrderBy(v => catalogOrder.GetValueOrDefault(v.Field, int.MaxValue))
                     .ThenBy(v => v.Index))
        {
            FieldId field = value.Field;
            int index = value.Index;
            long target = value.Value;
            long? currentValue = current.GetValue(field, index);
            if (currentValue is null)
            {
                items.Add(Unavailable(field, index, target, null, "Backup_Reason_CurrentUnavailable"));
                continue;
            }

            if (currentValue.Value == target)
            {
                items.Add(new BackupRestoreItem(field, index, target, currentValue, BackupRestoreKind.NoChange, ""));
                continue;
            }

            if (field == FieldId.PinMode)
            {
                if (!current.IsRegistered)
                {
                    if (index == 8 && target is 0 or 7 && currentValue.Value is 0 or 7)
                    {
                        items.Add(new BackupRestoreItem(field, index, target, currentValue,
                            BackupRestoreKind.DeferredResetCenterOnZ0, "Backup_Reason_Deferred"));
                    }
                    else
                    {
                        items.Add(Unavailable(field, index, target, currentValue, "Backup_Reason_PinModeUnavailable"));
                    }
                }
                else
                {
                    WriteDecision pinDecision = compatibility.Evaluate(field, current.Firmware, current.IsRegistered, index, target);
                    if (pinDecision.Kind == WriteDecisionKind.Denied
                        || !FirmwareCompatibility.IsPinModeAllowed(index, target))
                    {
                        items.Add(Unavailable(field, index, target, currentValue,
                            pinDecision.Reason == WriteDenyReason.InvalidProposedValue
                                || !FirmwareCompatibility.IsPinModeAllowed(index, target)
                                ? "Backup_Reason_InvalidValue"
                                : "Backup_Reason_Unavailable"));
                    }
                    else
                    {
                        items.Add(new BackupRestoreItem(field, index, target, currentValue,
                            BackupRestoreKind.DeferredPinMode, "Backup_Reason_Deferred"));
                    }
                }
                continue;
            }

            if (field == FieldId.ResetCenterOnZ0)
            {
                items.Add(Unavailable(field, index, target, currentValue, "Backup_Reason_DenyAlways"));
                continue;
            }

            WriteDecision decision = compatibility.Evaluate(field, current.Firmware, current.IsRegistered, index, target);
            if (decision.Kind == WriteDecisionKind.Denied)
            {
                string reason = decision.Reason switch
                {
                    WriteDenyReason.DenyAlwaysField => "Backup_Reason_DenyAlways",
                    WriteDenyReason.InvalidProposedValue => "Backup_Reason_InvalidValue",
                    _ => "Backup_Reason_Unavailable",
                };
                items.Add(Unavailable(field, index, target, currentValue, reason));
                continue;
            }

            if (field == FieldId.ForceEnabled)
            {
                if (target is 0 or 1)
                {
                    items.Add(new BackupRestoreItem(field, index, target, currentValue,
                        BackupRestoreKind.DeferredForceEnabled, "Backup_Reason_Deferred"));
                }
                else
                {
                    items.Add(Unavailable(field, index, target, currentValue, "Backup_Reason_InvalidValue"));
                }
                continue;
            }

            if (!IsPeripheryDependencyMet(current, overrides, field, index))
            {
                items.Add(Unavailable(field, index, target, currentValue, "Backup_Reason_PeripheryUnavailable"));
                continue;
            }

            FieldApplyMode mode = compatibility.GetApplyMode(field, current.Firmware, current.IsRegistered);
            if (mode == FieldApplyMode.Immediate)
            {
                items.Add(new BackupRestoreItem(field, index, target, currentValue, BackupRestoreKind.WriteImmediate, ""));
                overrides[(field, index)] = target;
            }
            else if (mode == FieldApplyMode.UnprovenAttempt)
            {
                items.Add(new BackupRestoreItem(field, index, target, currentValue, BackupRestoreKind.WriteAttempt, ""));
                overrides[(field, index)] = target;
            }
            else
            {
                items.Add(Unavailable(field, index, target, currentValue, "Backup_Reason_Unavailable"));
            }
        }

        IReadOnlyList<BackupRestoreItem> ordered = items
            .OrderBy(i => OrderRank(i))
            .ThenBy(i => (int)i.Field)
            .ThenBy(i => i.Index)
            .ToList();
        return new BackupRestorePlan { Items = ordered };
    }

    private static BackupRestoreItem Unavailable(FieldId field, int index, long target, long? current, string reasonKey)
        => new(field, index, target, current, BackupRestoreKind.Unavailable, reasonKey);

    private static bool IsPeripheryDependencyMet(
        SettingsSnapshot current,
        IReadOnlyDictionary<(FieldId Field, int Index), long> overrides,
        FieldId field,
        int index)
    {
        if (field == FieldId.ButtonMode)
        {
            if (index < 8)
            {
                return PeripheryAvailability.HasGenericButton(current);
            }

            long? extensionMode = overrides.TryGetValue((FieldId.ExtensionMode, 0), out long overridden)
                ? overridden
                : current.GetValue(FieldId.ExtensionMode, 0);
            return extensionMode == 1;
        }

        if (field is FieldId.AdcMinDeadZone or FieldId.AdcMaxDeadZone or FieldId.AdcToButtonLow
            or FieldId.AdcToButtonHigh or FieldId.AdcSmoothing or FieldId.AdcInvert)
        {
            return PeripheryAvailability.HasAnalogAxis(current);
        }

        return true;
    }

    private static int OrderRank(BackupRestoreItem item)
    {
        FieldId field = item.Field;
        if (item.Kind is BackupRestoreKind.DeferredPinMode or BackupRestoreKind.DeferredResetCenterOnZ0
            or BackupRestoreKind.DeferredForceEnabled)
        {
            return field switch
            {
                FieldId.PinMode => 1000,
                FieldId.ForceEnabled => 1020,
                _ => 1010,
            };
        }

        if (field == FieldId.PowerLimit)
        {
            return 950;
        }

        if (field == FieldId.MotionRange)
        {
            return 0;
        }

        int effectOrder = EffectOrder(field);
        if (effectOrder >= 0)
        {
            return 10 + effectOrder;
        }

        int hardwareOrder = HardwareOrder(field);
        if (hardwareOrder >= 0)
        {
            return 30 + hardwareOrder;
        }

        if (field == FieldId.ExtensionMode)
        {
            return 60;
        }

        int spiOrder = SpiOrder(field);
        if (spiOrder >= 0)
        {
            return 61 + spiOrder;
        }

        if (field == FieldId.ButtonMode)
        {
            return 70;
        }

        if (field is FieldId.AdcMinDeadZone or FieldId.AdcMaxDeadZone or FieldId.AdcToButtonLow
            or FieldId.AdcToButtonHigh or FieldId.AdcSmoothing or FieldId.AdcInvert)
        {
            return 80;
        }

        return 500;
    }

    private static int EffectOrder(FieldId field) => field switch
    {
        FieldId.TotalEffectStrength => 1,
        FieldId.IntegratedSpringStrength => 2,
        FieldId.StaticDampeningStrength => 3,
        FieldId.DynamicDampeningStrength => 4,
        FieldId.SoftStopRange => 5,
        FieldId.SoftStopStrength => 6,
        FieldId.SoftStopDampeningStrength => 7,
        FieldId.DirectXSpringStrength => 8,
        FieldId.DirectXConstantStrength => 9,
        FieldId.DirectXPeriodicStrength => 10,
        FieldId.DirectXConstantDirection => 11,
        _ => -1,
    };

    private static int HardwareOrder(FieldId field) => field switch
    {
        FieldId.EncoderCPR => 0,
        FieldId.PGain => 1,
        FieldId.IGain => 2,
        FieldId.EncoderDirection => 3,
        FieldId.ForceDirection => 4,
        FieldId.PolePairs => 5,
        FieldId.CalibrationMagnitude => 6,
        FieldId.CalibrationSpeed => 7,
        FieldId.BrakingLimit => 8,
        FieldId.PositionSmoothing => 9,
        FieldId.SpeedBufferSize => 10,
        FieldId.DebugTorque => 11,
        _ => -1,
    };

    private static int SpiOrder(FieldId field) => field switch
    {
        FieldId.SpiMode => 0,
        FieldId.SpiLatchMode => 1,
        FieldId.SpiLatchDelay => 2,
        FieldId.SpiClkPulseLength => 3,
        _ => -1,
    };

    public string FieldLabel(FieldId field, int index)
    {
        string label = _loc[FieldLabelKey(field)];
        return field switch
        {
            FieldId.PinMode => $"{label}: " + (index switch
            {
                8 => "Z0",
                9 => "Z1",
                _ => $"{_loc["Backup_Field_Pin"]} {index + 1}",
            }),
            FieldId.ButtonMode => $"{label}: {_loc["Backup_Field_Button"]} {index + 1}",
            FieldId.AdcMinDeadZone or FieldId.AdcMaxDeadZone or FieldId.AdcToButtonLow
                or FieldId.AdcToButtonHigh or FieldId.AdcSmoothing or FieldId.AdcInvert => $"{label}: "
                + (index switch { 0 => "Rx", 1 => "Ry", _ => "Rz" }),
            _ => label,
        };
    }

    private static string FieldLabelKey(FieldId field) => field switch
    {
        FieldId.MotionRange => "Page_Main_MotionRange",
        FieldId.TotalEffectStrength => "Page_Main_TotalFfb",
        FieldId.IntegratedSpringStrength => "Page_Effects_IntegratedSpring",
        FieldId.StaticDampeningStrength => "Page_Effects_StaticDampening",
        FieldId.DynamicDampeningStrength => "Page_Effects_DynamicDampening",
        FieldId.SoftStopRange => "Page_Effects_SoftStopRange",
        FieldId.SoftStopStrength => "Page_Effects_SoftStopStrength",
        FieldId.SoftStopDampeningStrength => "Page_Effects_SoftStopDampening",
        FieldId.DirectXSpringStrength => "Page_Effects_DxSpring",
        FieldId.DirectXConstantStrength => "Page_Effects_DxConstant",
        FieldId.DirectXPeriodicStrength => "Page_Effects_DxPeriodic",
        FieldId.DirectXConstantDirection => "Page_Effects_InvertConstant",
        FieldId.PowerLimit => "Page_Main_PowerLimit",
        FieldId.BrakingLimit => "Page_Eng_BrakingLimit",
        FieldId.PolePairs => "Page_Eng_PolePairs",
        FieldId.ForceEnabled => "Page_Eng_EnableForces",
        FieldId.EncoderCPR => "Page_Eng_EncoderCpr",
        FieldId.EncoderDirection => "Page_Eng_InvertJoystick",
        FieldId.ForceDirection => "Page_Eng_InvertForce",
        FieldId.PGain => "Page_Eng_PGain",
        FieldId.IGain => "Page_Eng_IGain",
        FieldId.PositionSmoothing => "Page_Eng_PositionSmoothing",
        FieldId.SpeedBufferSize => "Page_Eng_SpeedBuffer",
        FieldId.DebugTorque => "Page_Eng_DebugForces",
        FieldId.CalibrationMagnitude => "Page_Eng_CalibrationMagnitude",
        FieldId.CalibrationSpeed => "Page_Eng_CalibrationSpeed",
        FieldId.AmplifierGain => "Backup_Field_AmplifierGain",
        FieldId.ExtensionMode => "Page_Periph_ExtensionMode",
        FieldId.PinMode => "Backup_Field_PinMode",
        FieldId.ButtonMode => "Backup_Field_ButtonMode",
        FieldId.SpiMode => "Page_Periph_SpiMode",
        FieldId.SpiLatchMode => "Page_Periph_SpiLatchMode",
        FieldId.SpiLatchDelay => "Page_Periph_SpiLatchDelay",
        FieldId.SpiClkPulseLength => "Page_Periph_SpiClkLength",
        FieldId.AdcMinDeadZone => "Page_Periph_LowerDeadZone",
        FieldId.AdcMaxDeadZone => "Page_Periph_UpperDeadZone",
        FieldId.AdcToButtonLow => "Page_Periph_ButtonLowPct",
        FieldId.AdcToButtonHigh => "Page_Periph_ButtonHighPct",
        FieldId.AdcSmoothing => "Page_Periph_SmoothingPct",
        FieldId.AdcInvert => "Page_Periph_Invert",
        FieldId.ResetCenterOnZ0 => "Page_Periph_Z0Reset",
        _ => "Page_Presets_Parameter",
    };
}
