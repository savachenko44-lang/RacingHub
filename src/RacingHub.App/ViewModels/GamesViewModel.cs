using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RacingHub.App.Localization;
using RacingHub.App.Settings;

namespace RacingHub.App.ViewModels;

/// <summary>Input for the game add/edit dialog (E17.2). Validators receive the
/// raw name and the normalized executable path respectively.</summary>
public sealed record GameEditRequest(
    string Title,
    string InitialName,
    string InitialExecutablePath,
    Func<string, bool> NameValidator,
    Func<string, bool> PathValidator);

/// <summary>Confirmed dialog result: trimmed name and normalized EXE path.</summary>
public sealed record GameEditResult(string Name, string ExecutablePath);

/// <summary>E17.3 game-row context menu request: bind/select a preset for a game.</summary>
public sealed record GamePresetBindingRequest(
    GameListItemViewModel Game,
    Guid PresetId,
    string PresetName,
    long? PowerLimit);

/// <summary>E17.3 preset-row context menu request: toggle a game in a preset submenu.</summary>
public sealed record PresetGameBindingRequest(
    Guid PresetId,
    string PresetName,
    Guid GameId,
    long PowerLimit);

/// <summary>E18.4: input for the Power Limit consent dialog shown while
/// binding/rebinding a game to a preset (both games-page and preset-page
/// entry points share it). Carries the preset's exact target Power Limit
/// value (the consent is keyed to it), no device/UI types.</summary>
public sealed record PresetPowerLimitConsentRequest(
    GameEntry Game,
    string PresetName,
    long? PowerLimit,
    bool Rebinding,
    string? OldPresetName = null,
    bool InitialConsentChecked = false,
    bool ManageExisting = false);

/// <summary>E18.4: consent dialog outcome: the games-list binding plus the
/// consent decision (grant keeps/installs a consent, revoke drops it).
/// Cancelled leaves both untouched.</summary>
public sealed record PresetPowerLimitConsentOutcome(
    GameBindingOutcome Binding,
    bool GrantConsent);

/// <summary>E18.4: consent dialog provider (production: the dark binding/
/// permission window; tests replace it). Returns null to cancel.</summary>
public sealed record ConsentDialogResult(bool Cancelled, bool GrantConsent, string? Error);

/// <summary>Outcome of a binding operation (all persist through the settings gate).</summary>
public enum GameBindingOutcome
{
    Unchanged,
    Cancelled,
    Saved,
    Failed,
}

/// <summary>Outcome of clearing all bindings to a preset after the preset itself
/// has already been deleted. Failed leaves the in-memory entries untouched so
/// the caller can report the partial result without clearing the bindings.</summary>
public enum GameBindingClearOutcome
{
    Unchanged,
    Saved,
    Failed,
}

/// <summary>E6: one entry of the inline game-row preset selector. Id == null
/// is the explicit "no preset" option; IsUnknown carries a dangling stored
/// preset id without rebinding it.</summary>
public sealed class PresetBindingOption
{
    public PresetBindingOption(Guid? id, string name, long? powerLimit = null, bool isUnknown = false)
    {
        Id = id;
        Name = name;
        PowerLimit = powerLimit;
        IsUnknown = isUnknown;
    }

    public Guid? Id { get; }

    public string Name { get; }

    public long? PowerLimit { get; }

    public bool IsUnknown { get; }

    public override string ToString() => Name;
}

/// <summary>One games-list row: entry data plus runtime-only display state
/// (file presence, bound-preset text, icon and inline edit state are never persisted).</summary>
public partial class GameListItemViewModel : ObservableObject
{
    private readonly LocalizationService _loc;
    private bool _isMissing;

    public GameListItemViewModel(GameEntry entry, LocalizationService loc)
    {
        Entry = entry;
        _loc = loc;
        _isMissing = !File.Exists(entry.ExecutablePath);
    }

    public GameEntry Entry { get; }

    /// <summary>Preset display-name resolver (forwarded from the owner VM).</summary>
    internal Func<Guid, string?>? PresetNameResolver { get; set; }

    /// <summary>Path-availability probe forwarded from the owner VM
    /// (normalized path, except game id).</summary>
    internal Func<string, Guid?, bool>? PathAvailabilityProvider { get; set; }

    public Guid Id => Entry.Id;

    /// <summary>E17.5r2: runtime-only visual selection (never persisted).
    /// Managed by <see cref="GamesViewModel.SelectGame"/> so at most one row
    /// is selected at a time.</summary>
    [ObservableProperty] private bool _isSelected;

    /// <summary>E18.1: runtime-only "game process is running" flag (never
    /// persisted), driven by <see cref="GamesViewModel.SetRunningGameIds"/>
    /// from the process watcher; independent of selection and of any preset
    /// application result.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RunningToolTip))]
    private bool _isRunning;

    /// <summary>Tooltip for the running indicator dot; null while the game
    /// is not running (the dot is collapsed then anyway).</summary>
    public string? RunningToolTip => IsRunning ? _loc["Settings_Games_Running"] : null;

    public string Name => Entry.Name;

    public string ExecutablePath => Entry.ExecutablePath;

    public Guid? PresetId => Entry.PresetId;

    /// <summary>E6: current inline selector option (never persisted). Null
    /// means unbound or a stored preset that is not in the library; the UI
    /// then shows a non-editable placeholder instead of a selectable "No preset".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectablePreset), nameof(PresetPlaceholderText))]
    private PresetBindingOption? _selectedPresetOption;

    public bool HasPresetBinding => Entry.PresetId is not null;

    public bool HasSelectablePreset => SelectedPresetOption is not null;

    public string PresetPlaceholderText => Entry.PresetId is null
        ? _loc["Settings_Games_Unbound"]
        : _loc["Settings_Games_PresetNotFound"];

    /// <summary>E6: factual Power Limit permission state (existing consent
    /// mechanism, never a separate permission model).</summary>
    [ObservableProperty] private bool _isPowerLimitAllowed;

    /// <summary>E6: toggle availability (bound to an existing preset and the
    /// durable UI lock is not active).</summary>
    [ObservableProperty] private bool _canEditPowerLimitConsent;

    /// <summary>E6: runtime-only extracted EXE icon; null means the neutral
    /// controller placeholder is shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIcon))]
    private ImageSource? _icon;

    public bool HasIcon => Icon is not null;

    internal long IconRequestGeneration { get; set; }

    internal Func<Guid, (string Name, long? PowerLimit)?>? PresetInfoProvider { get; set; }

    internal Func<GameListItemViewModel, bool>? ValidConsentProvider { get; set; }

    internal bool VisualBlocked { get; set; }

    internal void SetIcon(ImageSource? icon) => Icon = icon;

    internal void SetSelectedPresetOption(PresetBindingOption? option) => SelectedPresetOption = option;

    internal void RefreshPowerLimitConsentState(bool visualBlocked)
    {
        VisualBlocked = visualBlocked;
        bool presetAvailable = Entry.PresetId is { } id
            && PresetInfoProvider?.Invoke(id) is { PowerLimit: not null };
        IsPowerLimitAllowed = Entry.PresetId is not null
            && ValidConsentProvider?.Invoke(this) == true;
        CanEditPowerLimitConsent = !visualBlocked && presetAvailable;
    }

    /// <summary>True while the EXE file is not present on disk (runtime only;
    /// the entry and its binding are preserved).</summary>
    public bool IsMissing
    {
        get => _isMissing;
        private set
        {
            if (SetProperty(ref _isMissing, value))
            {
                OnPropertyChanged(nameof(StateText));
            }
        }
    }

    /// <summary>Binding state line: missing-file marker (when applicable) plus
    /// bound preset name, "no preset", or "preset not found" for a dangling id.</summary>
    public string StateText
    {
        get
        {
            string bound = PresetId is null
                ? _loc["Settings_Games_Unbound"]
                : PresetNameResolver?.Invoke(PresetId.Value) is { } presetName
                    ? string.Format(CultureInfo.InvariantCulture, _loc["Settings_Games_BoundPreset"], presetName)
                    : _loc["Settings_Games_PresetNotFound"];
            return IsMissing
                ? string.Format(CultureInfo.InvariantCulture, "{0} · {1}", _loc["Settings_Games_MissingExe"], bound)
                : bound;
        }
    }

    public string EditAutomationName
        => string.Format(CultureInfo.InvariantCulture, _loc["Settings_Games_EditAutomation"], Name);

    public string DeleteAutomationName
        => string.Format(CultureInfo.InvariantCulture, _loc["Settings_Games_DeleteAutomation"], Name);

    internal void RefreshFilePresence() => IsMissing = !File.Exists(ExecutablePath);

    internal void RefreshTexts()
    {
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(PresetPlaceholderText));
        OnPropertyChanged(nameof(RunningToolTip));
        OnPropertyChanged(nameof(EditAutomationName));
        OnPropertyChanged(nameof(DeleteAutomationName));
        if (IsEditing)
        {
            RefreshEditValidation(showError: EditErrorText.Length > 0);
        }
    }

    // ---- inline editing (E17.2 rework: edit in the expanded row) ----

    [ObservableProperty] private bool _isEditing;

    [ObservableProperty] private string _editName = string.Empty;

    [ObservableProperty] private string _editPath = string.Empty;

    [ObservableProperty] private bool _canSaveEdit;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEditError))]
    private string _editErrorText = string.Empty;

    public bool HasEditError => EditErrorText.Length > 0;

    internal void BeginEdit()
    {
        EditName = Name;
        EditPath = ExecutablePath;
        IsEditing = true;
        RefreshEditValidation(showError: false);
    }

    internal void CancelEdit() => IsEditing = false;

    /// <summary>Restores an in-progress inline edit after the list was rebuilt
    /// by an unrelated operation, without losing the typed values.</summary>
    internal void RestoreEdit(string editName, string editPath, bool showError)
    {
        EditName = editName;
        EditPath = editPath;
        IsEditing = true;
        RefreshEditValidation(showError);
    }

    partial void OnEditNameChanged(string value) => RefreshEditValidation(showError: true);

    partial void OnEditPathChanged(string value) => RefreshEditValidation(showError: true);

    internal Action? CanSaveEditChanged { get; set; }

    partial void OnCanSaveEditChanged(bool value) => CanSaveEditChanged?.Invoke();

    internal void RefreshEditValidation(bool showError)
    {
        bool nameOk = GameBindingRules.IsValidGameName(EditName, out _);
        bool pathOk = GameBindingRules.TryNormalizeExePath(EditPath, out string normalized);
        bool duplicate = pathOk
            && PathAvailabilityProvider is not null
            && !PathAvailabilityProvider(normalized, Id);
        CanSaveEdit = nameOk && pathOk && !duplicate;
        EditErrorText = !showError
            ? string.Empty
            : !nameOk ? _loc["Dialog_Game_NameInvalid"]
            : !pathOk ? _loc["Dialog_Game_PathInvalid"]
            : duplicate ? _loc["Dialog_Game_PathDuplicate"]
            : string.Empty;
    }
}

/// <summary>
/// E17.2 games page/dialog state: the user games list with add/edit/delete.
/// Pure local state — persistence goes through the single settings gate
/// delegate (<c>saveGames</c>, supplied by App); dialogs and the file picker
/// are seams wired by <see cref="MainViewModel"/> (tests replace them).
/// A failed save leaves both the delegate's stored list and these items
/// unchanged (rollback). No device access of any kind happens here.
/// </summary>
public partial class GamesViewModel : ObservableObject
{
    private readonly LocalizationService _loc;
    private readonly Func<IReadOnlyList<GameEntry>, bool>? _saveGames;
    private readonly Dictionary<Guid, PresetBindingOption> _presetOptionsById = [];

    public GamesViewModel(
        LocalizationService loc,
        IReadOnlyList<GameEntry> initial,
        Func<IReadOnlyList<GameEntry>, bool>? saveGames)
    {
        _loc = loc;
        _saveGames = saveGames;
        // E17.2 fix: row texts are computed from the localization service, so a
        // runtime language switch must refresh them (otherwise bound-preset
        // texts stay in the previous language, e.g. "No preset" under RU UI).
        _loc.PropertyChanged += (_, _) => RefreshBindingTexts();
        ReplaceEntries(initial);
    }

    public LocalizationService Loc => _loc;

    public ObservableCollection<GameListItemViewModel> Items { get; } = [];

    /// <summary>E6: shared real-preset choices for every inline game-row
    /// selector. Unbound/dangling states are placeholders, not selectable items.</summary>
    public ObservableCollection<PresetBindingOption> PresetOptions { get; } = [];

    /// <summary>E6: existing consent validity check from MainViewModel
    /// (HasValidPowerLimitConsent); no separate permission model.</summary>
    internal Func<GameListItemViewModel, bool>? ValidConsentProvider { get; set; }

    /// <summary>E6: background icon provider wired by MainViewModel; null in
    /// isolated tests means the fallback controller icon is shown.</summary>
    internal IGameIconProvider? IconProvider { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private bool _hasGames;

    public bool IsEmpty => !HasGames;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    private string _statusText = string.Empty;

    /// <summary>"ok" (accent) / "error" (red) / "neutral" — same kinds as other pages.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    private string _statusKind = "neutral";

    /// <summary>True while a non-empty status message should be shown.</summary>
    public bool HasStatus => StatusText.Length > 0;

    /// <summary>E21.1-fix: true while any game row is in inline edit mode,
    /// including a draft whose save failed. Navigation and list rebuilds keep
    /// the edit state; auto-apply is skipped for the whole edit session.</summary>
    public bool HasActiveInlineEdit => Items.Any(i => i.IsEditing);

    /// <summary>Wired by MainViewModel to the add dialog; tests replace it.</summary>
    internal Func<GameEditRequest, GameEditResult?>? EditDialogProvider { get; set; }

    /// <summary>Wired by MainViewModel to the EXE file picker (inline editor browse).</summary>
    internal Func<string?>? PickExeFileProvider { get; set; }

    /// <summary>Wired by MainViewModel to the shared confirmation dialog
    /// (title, message, confirm, cancel, danger); tests replace it.</summary>
    internal Func<string, string, string, string, bool, bool>? ConfirmProvider { get; set; }

    /// <summary>Resolves a preset id to its display name (null when unknown).</summary>
    internal Func<Guid, string?>? PresetNameResolver { get; set; }

    /// <summary>E18.4: resolves a preset id to (name, PowerLimit) for the
    /// permission dialog of an existing binding (null when unknown).</summary>
    internal Func<Guid, (string Name, long? PowerLimit)?>? PresetInfoProvider { get; set; }

    /// <summary>Optional diagnostics journal sink (info key + format args).</summary>
    internal Action<string, object[]?>? JournalProvider { get; set; }

    /// <summary>E21.2-B v3 D-05: safety host-conflict probe (Save/preset/center/
    /// reboot/DFU/active deferred). Null in isolated tests means no conflict.
    /// Used unchanged as entry guard and recheck after every dialog.</summary>
    internal Func<bool>? IsHostOperationBusy { get; set; }

    /// <summary>E21.2-B v3 D-05: visual availability probe (durable UI lock
    /// only). Null falls back to the safety probe for isolated tests.</summary>
    internal Func<bool>? IsVisualOperationBlocked { get; set; }

    /// <summary>Shows the existing localized wait notification when a click
    /// is rejected by the safety guard while the UI is visually available.</summary>
    internal Action? HostBusyNotifier { get; set; }

    private bool IsHostBusy => IsHostOperationBusy?.Invoke() == true;

    private bool IsVisualBlocked => IsVisualOperationBlocked is { } probe ? probe() : IsHostBusy;

    private bool RejectHostBusy()
    {
        if (!IsHostBusy)
        {
            return false;
        }
        if (!IsVisualBlocked)
        {
            HostBusyNotifier?.Invoke();
        }
        return true;
    }

    /// <summary>Refreshes the game/consent command availability when the
    /// host's visual operation state changes (called from MainViewModel).</summary>
    internal void NotifyHostOperationStateChanged()
    {
        OnPropertyChanged(nameof(CanMutateGames));
        AddGameCommand.NotifyCanExecuteChanged();
        SaveEditGameCommand.NotifyCanExecuteChanged();
        DeleteGameCommand.NotifyCanExecuteChanged();
        SelectGamePresetCommand.NotifyCanExecuteChanged();
        ManagePowerLimitConsentCommand.NotifyCanExecuteChanged();
        UnbindGamePresetCommand.NotifyCanExecuteChanged();
        TogglePowerLimitConsentCommand.NotifyCanExecuteChanged();
        foreach (GameListItemViewModel item in Items)
        {
            item.RefreshPowerLimitConsentState(IsVisualBlocked);
        }
    }

    public bool CanMutateGames => !IsVisualBlocked;


        /// <summary>E18.4: consent dialog provider wired by MainViewModel; tests
    /// replace it. Returns null for cancel.</summary>
    internal Func<PresetPowerLimitConsentRequest, ConsentDialogResult?>? ConsentDialogProvider { get; set; }

    /// <summary>E18.4: context-menu request to revoke the stored consent of a
    /// bound game (carries the row directly).</summary>

    /// <summary>E18.4: opens the consent dialog for a binding operation and,
    /// when the user grants consent, persists the binding together with the
    /// (gameId, presetId, exact PL) consent in one atomic games write.
    /// Revoking clears the stored consent; cancelling leaves the previous
    /// binding and consent untouched. Bindings without consent are still
    /// saved (Power Limit stays excluded from auto-apply).</summary>
    public GameBindingOutcome BindGameToPresetWithConsent(
        GameListItemViewModel? game,
        Guid presetId,
        string presetName,
        long? powerLimit,
        bool allowConsent,
        Action<string, string>? externalErrorSink = null)
    {
        if (game is null || presetId == Guid.Empty || RejectHostBusy())
        {
            return GameBindingOutcome.Unchanged;
        }

        List<GameEntry> candidate = CurrentEntries();
        int index = candidate.FindIndex(g => g.Id == game.Id);
        if (index < 0)
        {
            return GameBindingOutcome.Unchanged;
        }

        GameEntry current = candidate[index];
        bool rebinding = current.PresetId is not { } oldPresetId || !oldPresetId.Equals(presetId);

        if (!allowConsent)
        {
            // No permission step: plain binding (or replace) as before.
            if (rebinding)
            {
                string oldPresetName = current.PresetId is { } oldId
                    ? PresetNameFor(oldId)
                    : _loc["Settings_Games_Unbound"];
                string message = string.Format(
                    CultureInfo.InvariantCulture,
                    _loc["Dialog_GameBindingReplace_Message"],
                    current.Name,
                    oldPresetName,
                    presetName);
                bool confirmed = ConfirmProvider?.Invoke(
                    _loc["Dialog_GameBindingReplace_Title"],
                    message,
                    _loc["Dialog_GameBindingReplace_Confirm"],
                    _loc["Common_Cancel"],
                    false) ?? false;
                if (!confirmed)
                {
                    return GameBindingOutcome.Cancelled;
                }
                if (RejectHostBusy())
                {
                    return GameBindingOutcome.Unchanged;
                }
            }

            candidate[index] = GameBindingRules.WithPresetId(current, presetId);
            if (!TryCommit(
                    candidate,
                    "Settings_Games_BindingSaveFailed",
                    externalErrorSink,
                    endEditingId: null))
            {
                return GameBindingOutcome.Failed;
            }

            if (externalErrorSink is null)
            {
                ClearStatus();
            }

            Journal("Diag_MsgGameBindingChanged", current.Name, presetName);
            return GameBindingOutcome.Saved;
        }

        // The dialog covers replace-confirmation + permission in one window
        // (owner rule: no two successive dialogs). Cancel means "leave the
        // previous binding and consent untouched".
        string? replacedPresetName = current.PresetId is { } boundOldId && !boundOldId.Equals(presetId)
            ? PresetNameFor(boundOldId)
            : null;
        ConsentDialogResult? result = ConsentDialogProvider?.Invoke(
            new PresetPowerLimitConsentRequest(
                current, presetName, powerLimit, rebinding, OldPresetName: replacedPresetName));
        if (result is null || result.Cancelled)
        {
            return GameBindingOutcome.Cancelled;
        }

        if (RejectHostBusy())
        {
            return GameBindingOutcome.Unchanged;
        }

        if (result.Error is not null)
        {
            if (externalErrorSink is not null)
            {
                externalErrorSink("Settings_Games_BindingSaveFailed", "error");
            }
            else
            {
                SetStatus("Settings_Games_BindingSaveFailed", "error");
            }
            return GameBindingOutcome.Failed;
        }

        GameEntry updated = GameBindingRules.WithPresetId(current, presetId);
        if (result.GrantConsent && powerLimit is { } grantedPowerLimit)
        {
            updated.PowerLimitConsentPresetId = presetId;
            updated.PowerLimitConsentValue = grantedPowerLimit;
        }
        else
        {
            updated.PowerLimitConsentPresetId = null;
            updated.PowerLimitConsentValue = null;
        }

        candidate[index] = updated;
        if (!TryCommit(
                candidate,
                "Settings_Games_BindingSaveFailed",
                externalErrorSink,
                endEditingId: null))
        {
            return GameBindingOutcome.Failed;
        }

        if (externalErrorSink is null)
        {
            ClearStatus();
        }

        Journal("Diag_MsgGameBindingChanged", current.Name, presetName);
        return GameBindingOutcome.Saved;
    }

    /// <summary>E21.2-C (D-08): persists a games list through the same
    /// validation/commit path as every other games edit. Live rows are replaced
    /// only after a successful write; a failed write leaves them unchanged.
    /// Fail-closed when no save delegate is wired. Returns false on a failed
    /// write (caller aborts the preset save; caller also handles exceptions).</summary>
    public bool SaveGamesSafely(IReadOnlyList<GameEntry> games)
    {
        if (_saveGames is null)
        {
            return false;
        }

        return TryCommitCore(
            [.. games],
            "Settings_Games_SaveFailed",
            externalErrorSink: null,
            endEditingId: null,
            reportToUi: false,
            journalKey: null);
    }

    /// <summary>E21.2-C (D-08): detached copies of the current games list for
    /// callers that must prepare a change without mutating live entries.</summary>
    internal List<GameEntry> CloneEntries() => CurrentEntries();

    /// <summary>E18.4: context-menu "Power Limit permission" for an existing
    /// binding — opens the same window showing the current valid state,
    /// lets the user grant or revoke, and persists only on Save. Cancel
    /// leaves the consent untouched. No device access.</summary>
    public GameBindingOutcome ManageGamePowerLimitConsent(
        GameListItemViewModel? game,
        Action<string, string>? externalErrorSink = null)
    {
        if (game is null || game.PresetId is not { } presetId || RejectHostBusy())
        {
            return GameBindingOutcome.Unchanged;
        }

        if (PresetInfoProvider?.Invoke(presetId) is not { } info
            || info.PowerLimit is not { } powerLimit)
        {
            return GameBindingOutcome.Unchanged;
        }

        List<GameEntry> candidate = CurrentEntries();
        int index = candidate.FindIndex(g => g.Id == game.Id);
        if (index < 0)
        {
            return GameBindingOutcome.Unchanged;
        }

        GameEntry current = candidate[index];
        bool valid = current.PresetId == presetId
            && current.PowerLimitConsentPresetId == presetId
            && current.PowerLimitConsentValue == powerLimit;

        ConsentDialogResult? result = ConsentDialogProvider?.Invoke(
            new PresetPowerLimitConsentRequest(
                current,
                info.Name,
                powerLimit,
                Rebinding: false,
                OldPresetName: null,
                InitialConsentChecked: valid,
                ManageExisting: true));
        if (result is null || result.Cancelled)
        {
            return GameBindingOutcome.Cancelled;
        }

        if (RejectHostBusy())
        {
            return GameBindingOutcome.Unchanged;
        }

        if (result.Error is not null)
        {
            if (externalErrorSink is not null)
            {
                externalErrorSink("Settings_Games_BindingSaveFailed", "error");
            }
            else
            {
                SetStatus("Settings_Games_BindingSaveFailed", "error");
            }
            return GameBindingOutcome.Failed;
        }

        GameEntry updated = new()
        {
            Id = current.Id,
            Name = current.Name,
            ExecutablePath = current.ExecutablePath,
            PresetId = presetId,
            PowerLimitConsentPresetId = result.GrantConsent ? presetId : null,
            PowerLimitConsentValue = result.GrantConsent ? powerLimit : null,
        };
        candidate[index] = updated;
        if (!TryCommit(
                candidate,
                "Settings_Games_BindingSaveFailed",
                externalErrorSink,
                endEditingId: null))
        {
            return GameBindingOutcome.Failed;
        }

        if (externalErrorSink is null)
        {
            ClearStatus();
        }

        if (!result.GrantConsent)
        {
            Journal("Diag_MsgPowerLimitConsentRevoked", current.Name);
        }

        return GameBindingOutcome.Saved;
    }

    /// <summary>E18.4: removes the stored Power Limit consent of a bound game
    /// (revoke) in the same atomic games write; no other entry changes.</summary>
    public GameBindingOutcome RevokeGamePowerLimitConsent(
        GameListItemViewModel? game,
        Action<string, string>? externalErrorSink = null)
    {
        if (game is null || RejectHostBusy())
        {
            return GameBindingOutcome.Unchanged;
        }

        List<GameEntry> candidate = CurrentEntries();
        int index = candidate.FindIndex(g => g.Id == game.Id);
        if (index < 0)
        {
            return GameBindingOutcome.Unchanged;
        }

        GameEntry current = candidate[index];
        if (current.PowerLimitConsentPresetId is null && current.PowerLimitConsentValue is null)
        {
            return GameBindingOutcome.Unchanged;
        }

        current = GameBindingRules.WithPresetId(current, current.PresetId);
        candidate[index] = current;
        if (!TryCommit(
                candidate,
                "Settings_Games_BindingSaveFailed",
                externalErrorSink,
                endEditingId: null))
        {
            return GameBindingOutcome.Failed;
        }

        Journal("Diag_MsgPowerLimitConsentRevoked", current.Name);
        return GameBindingOutcome.Saved;
    }

    /// <summary>Raised after a successful committed change of the games list
    /// (add/edit/delete/binding) so other pages refresh their binding display.</summary>
    public event EventHandler? EntriesChanged;

    private sealed record EditingState(Guid GameId, string EditName, string EditPath, bool ShowError);

    private Guid? _selectedGameId;

    /// <summary>E18.1: ids of games whose process the watcher currently sees
    /// running. Held here (not on rows) so the state survives list rebuilds,
    /// mirroring <see cref="_selectedGameId"/>; runtime only, never persisted.</summary>
    private HashSet<Guid> _runningGameIds = [];

    private static GameEntry Clone(GameEntry entry) => new()
    {
        Id = entry.Id,
        Name = entry.Name,
        ExecutablePath = entry.ExecutablePath,
        PresetId = entry.PresetId,
        // E18.4: consent rides on the game entry and must survive every
        // games-list clone/rebuild (invalidation happens only explicitly
        // on binding/preset changes).
        PowerLimitConsentPresetId = entry.PowerLimitConsentPresetId,
        PowerLimitConsentValue = entry.PowerLimitConsentValue,
    };

    private List<GameEntry> CurrentEntries() => [.. Items.Select(i => Clone(i.Entry))];

    /// <summary>Rebuilds the rows from a validated list (clones; file presence
    /// and binding texts refresh immediately). In-progress inline edits of
    /// rows unaffected by the operation are preserved (E17.3), except the row
    /// explicitly finished by SaveEdit (<paramref name="endEditingId"/>).</summary>
    private void ReplaceEntries(IReadOnlyList<GameEntry> entries, Guid? endEditingId = null)
    {
        EditingState[] editing = [.. Items
            .Where(i => i.IsEditing && i.Id != endEditingId)
            .Select(i => new EditingState(i.Id, i.EditName, i.EditPath, i.HasEditError))];

        Dictionary<Guid, (string Path, ImageSource? Icon)> existingIcons = Items.ToDictionary(
            i => i.Id,
            i => (i.ExecutablePath, i.Icon));

        Items.Clear();
        foreach (GameEntry entry in entries)
        {
            var item = new GameListItemViewModel(Clone(entry), _loc)
            {
                PresetNameResolver = id => PresetNameResolver?.Invoke(id),
                PresetInfoProvider = PresetInfoProvider,
                ValidConsentProvider = ValidConsentProvider,
                PathAvailabilityProvider = (normalized, exceptId) => IsPathAvailable(normalized, exceptId),
                CanSaveEditChanged = () => SaveEditGameCommand.NotifyCanExecuteChanged(),
            };
            if (item.Icon is null
                && existingIcons.TryGetValue(entry.Id, out var previous)
                && previous.Icon is not null
                && string.Equals(previous.Path, item.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            {
                item.SetIcon(previous.Icon);
            }
            Items.Add(item);
        }

        foreach (GameListItemViewModel item in Items)
        {
            item.SetSelectedPresetOption(ResolveBindingOption(item.PresetId));
            item.RefreshPowerLimitConsentState(IsVisualBlocked);
            RequestIcon(item);
        }

        foreach (EditingState state in editing)
        {
            GameListItemViewModel? restored = Items.FirstOrDefault(i => i.Id == state.GameId);
            restored?.RestoreEdit(state.EditName, state.EditPath, state.ShowError);
        }

        // E17.5r2: keep the selected row across list rebuilds by Id; a
        // deleted selected game naturally loses its id and clears selection.
        _selectedGameId = _selectedGameId is { } selectedId
            && Items.Any(i => i.Id == selectedId)
                ? selectedId
                : null;
        foreach (GameListItemViewModel item in Items)
        {
            item.IsSelected = item.Id == _selectedGameId;
        }

        // E18.1: same by-Id carry-over for the running indicator; ids of
        // games removed from the list are pruned.
        _runningGameIds.IntersectWith(Items.Select(i => i.Id));
        foreach (GameListItemViewModel item in Items)
        {
            item.IsRunning = _runningGameIds.Contains(item.Id);
        }

        HasGames = Items.Count > 0;
    }

    /// <summary>E17.5r2: selects one game row (null clears selection).
    /// Runtime-only UI state: no settings write, no binding/device operation.</summary>
    internal void SelectGame(GameListItemViewModel? item)
    {
        if (item is not null && !Items.Contains(item))
        {
            return;
        }

        _selectedGameId = item?.Id;
        foreach (GameListItemViewModel row in Items)
        {
            row.IsSelected = ReferenceEquals(row, item);
        }
    }

    /// <summary>E18.1: replaces the running-games set reported by the
    /// process watcher (UI thread only). Unknown ids are ignored; the set
    /// is re-applied to rows after every list rebuild. Runtime only: no
    /// settings write, no device operation.</summary>
    internal void SetRunningGameIds(IReadOnlyCollection<Guid> runningIds)
    {
        _runningGameIds = runningIds is HashSet<Guid> set ? set : [.. runningIds];
        foreach (GameListItemViewModel item in Items)
        {
            item.IsRunning = _runningGameIds.Contains(item.Id);
        }
    }

    /// <summary>Re-checks EXE file presence for every row (runtime only) and
    /// refreshes the bounded icon cache request for the current file identity.</summary>
    public void RefreshFilePresence()
    {
        foreach (GameListItemViewModel item in Items)
        {
            item.RefreshFilePresence();
            RequestIcon(item);
        }
    }

    /// <summary>Recomputes binding display texts and factual Power Limit
    /// permission states (call after preset/consent/language changes).</summary>
    public void RefreshBindingTexts()
    {
        foreach (GameListItemViewModel item in Items)
        {
            item.PresetInfoProvider = PresetInfoProvider;
            item.ValidConsentProvider = ValidConsentProvider;
            item.RefreshTexts();
            item.RefreshPowerLimitConsentState(IsVisualBlocked);
        }

        TogglePowerLimitConsentCommand.NotifyCanExecuteChanged();
        UnbindGamePresetCommand.NotifyCanExecuteChanged();
    }

    /// <summary>E6: refreshes the shared inline selector options from the
    /// current preset library and updates every row's selection without
    /// invoking binding commands or persisting anything.</summary>
    public void RefreshPresetOptions(IReadOnlyList<PresetListItemViewModel> presets)
    {
        _presetOptionsById.Clear();
        PresetOptions.Clear();
        foreach (PresetListItemViewModel preset in presets)
        {
            var option = new PresetBindingOption(
                preset.Id,
                preset.Name,
                preset.Preset.GetValue(FFBeast.Core.Protocol.FieldId.PowerLimit));
            _presetOptionsById[preset.Id] = option;
            PresetOptions.Add(option);
        }

        foreach (GameListItemViewModel item in Items)
        {
            item.SetSelectedPresetOption(ResolveBindingOption(item.PresetId));
        }

        RefreshBindingTexts();
    }

    /// <summary>Returns the matching real library option, or null for an
    /// unbound game / dangling preset id (the UI shows a non-selectable
    /// placeholder "No preset" / "Preset not found" in both cases).</summary>
    private PresetBindingOption? ResolveBindingOption(Guid? presetId)
    {
        if (presetId is not { } id)
        {
            return null;
        }

        return _presetOptionsById.TryGetValue(id, out PresetBindingOption? option)
            ? option
            : null;
    }

    private void RequestIcon(GameListItemViewModel item)
    {
        long generation = ++item.IconRequestGeneration;
        if (IconProvider is null)
        {
            return;
        }

        string path = item.ExecutablePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            item.SetIcon(null);
            return;
        }

        // Row rebuilds/navigation get the known icon synchronously without a
        // placeholder flicker or an extra background request.
        if (IconProvider.TryGetCachedIcon(path, out ImageSource? cached))
        {
            item.SetIcon(cached);
            return;
        }

        IconProvider.RequestIcon(path, icon =>
        {
            if (Items.Contains(item)
                && item.IconRequestGeneration == generation
                && string.Equals(item.ExecutablePath, path, StringComparison.Ordinal))
            {
                item.SetIcon(icon);
            }
        });
    }

    public void SetStatus(string locKey, string kind, params object[] args)
    {
        string template = _loc[locKey];
        StatusText = args.Length > 0
            ? string.Format(CultureInfo.InvariantCulture, template, args)
            : template;
        StatusKind = kind;
    }

    /// <summary>E17.2r5: success operations leave no text notification — the list
    /// itself shows the result (row added/edited/removed). Errors still set the
    /// status; clearing also drops a previous error so it cannot go stale.</summary>
    private void ClearStatus()
    {
        StatusText = string.Empty;
        StatusKind = "neutral";
    }

    private void Journal(string key, params object[] args)
        => JournalProvider?.Invoke(key, args);

    /// <summary>Validates and persists a candidate list through the gate
    /// delegate; on any failure the items stay unchanged.</summary>
    private bool TryCommit(
        List<GameEntry> candidate,
        string errorLocKey = "Settings_Games_SaveFailed",
        Action<string, string>? externalErrorSink = null,
        Guid? endEditingId = null)
        => TryCommitCore(
            candidate,
            errorLocKey,
            externalErrorSink,
            endEditingId,
            reportToUi: true,
            journalKey: "Diag_MsgGameSaveFailed");

    /// <summary>Shared commit path. When <paramref name="reportToUi"/> is false the
    /// caller owns failure presentation (E17.4 partial result: journal only, no
    /// page status/dialog). On any failure the items stay unchanged.</summary>
    private bool TryCommitCore(
        List<GameEntry> candidate,
        string errorLocKey,
        Action<string, string>? externalErrorSink,
        Guid? endEditingId,
        bool reportToUi,
        string? journalKey)
    {
        if (!GameBindingRules.ValidateForSave(candidate, out string? validateError))
        {
            if (reportToUi)
            {
                if (externalErrorSink is not null)
                {
                    externalErrorSink(errorLocKey, "error");
                }
                else
                {
                    SetStatus(errorLocKey, "error");
                }
            }

            if (journalKey is not null)
            {
                Journal(journalKey);
            }

            return false;
        }

        if (_saveGames is not null && !_saveGames(candidate))
        {
            if (reportToUi)
            {
                if (externalErrorSink is not null)
                {
                    externalErrorSink(errorLocKey, "error");
                }
                else
                {
                    SetStatus(errorLocKey, "error");
                }
            }

            if (journalKey is not null)
            {
                Journal(journalKey);
            }

            return false;
        }

        ReplaceEntries(candidate, endEditingId);
        EntriesChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private bool IsPathAvailable(string candidate, Guid? exceptId)
        => GameBindingRules.TryNormalizeExePath(candidate, out string normalized)
            && Items.All(i => i.Id == exceptId
                || !string.Equals(i.ExecutablePath, normalized, StringComparison.OrdinalIgnoreCase));

    private GameEditResult? ShowEditDialog(string title, string name, string path, Guid? exceptId)
    {
        var request = new GameEditRequest(
            title,
            name,
            path,
            candidate => GameBindingRules.IsValidGameName(candidate, out _),
            candidate => IsPathAvailable(candidate, exceptId));
        return EditDialogProvider?.Invoke(request);
    }

    private bool TryPrepareResult(GameEditResult result, out string name, out string path)
    {
        name = result.Name.Trim();
        path = string.Empty;
        return GameBindingRules.IsValidGameName(name, out name)
            && GameBindingRules.TryNormalizeExePath(result.ExecutablePath, out path);
    }

    [RelayCommand(CanExecute = nameof(CanMutateGames))]
    private void AddGame()
    {
        if (RejectHostBusy())
        {
            return;
        }

        GameEditResult? result = ShowEditDialog(
            _loc["Dialog_GameAdd_Title"], string.Empty, string.Empty, exceptId: null);
        if (result is null || RejectHostBusy() || !TryPrepareResult(result, out string name, out string path))
        {
            return;
        }

        var entry = new GameEntry { Id = Guid.NewGuid(), Name = name, ExecutablePath = path };
        List<GameEntry> candidate = CurrentEntries();
        candidate.Add(entry);
        if (TryCommit(candidate))
        {
            ClearStatus();
            Journal("Diag_MsgGameAdded", name);
        }
    }

    [RelayCommand]
    private void BeginEditGame(GameListItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        foreach (GameListItemViewModel other in Items)
        {
            if (!ReferenceEquals(other, item) && other.IsEditing)
            {
                other.CancelEdit();
            }
        }

        item.BeginEdit();
    }

    [RelayCommand]
    private void CancelEditGame(GameListItemViewModel? item) => item?.CancelEdit();

    [RelayCommand]
    private void BrowseEditGame(GameListItemViewModel? item)
    {
        if (item is not null && PickExeFileProvider?.Invoke() is { } picked)
        {
            item.EditPath = picked;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSaveEditGame))]
    private void SaveEditGame(GameListItemViewModel? item)
    {
        if (item is null || RejectHostBusy() || !item.CanSaveEdit)
        {
            return;
        }

        if (!GameBindingRules.IsValidGameName(item.EditName, out string name)
            || !GameBindingRules.TryNormalizeExePath(item.EditPath, out string path))
        {
            item.RefreshEditValidation(showError: true);
            return;
        }

        List<GameEntry> candidate = CurrentEntries();
        int index = candidate.FindIndex(g => g.Id == item.Id);
        if (index < 0)
        {
            return;
        }

        candidate[index] = new GameEntry
        {
            Id = item.Id,
            Name = name,
            ExecutablePath = path,
            PresetId = item.PresetId,
            // E18.4: renaming/editing the game path keeps the binding, so a
            // valid Power Limit consent stays valid too.
            PowerLimitConsentPresetId = item.Entry.PowerLimitConsentPresetId,
            PowerLimitConsentValue = item.Entry.PowerLimitConsentValue,
        };
        if (TryCommit(candidate, endEditingId: item.Id))
        {
            ClearStatus();
            Journal("Diag_MsgGameEdited", name);
        }
        else
        {
            // Save failed: the row stays in edit mode with its typed values.
            item.RefreshEditValidation(showError: true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanDeleteGame))]
    private void DeleteGame(GameListItemViewModel? item)
    {
        if (item is null || RejectHostBusy())
        {
            return;
        }

        string message;
        if (item.PresetId is { } presetId)
        {
            string presetName = PresetNameResolver?.Invoke(presetId)
                ?? _loc["Settings_Games_PresetNotFound"];
            message = string.Format(
                CultureInfo.InvariantCulture, _loc["Dialog_GameDeleteBound_Message"], item.Name, presetName);
        }
        else
        {
            message = string.Format(
                CultureInfo.InvariantCulture, _loc["Dialog_GameDelete_Message"], item.Name);
        }

        bool confirmed = ConfirmProvider?.Invoke(
            _loc["Dialog_GameDelete_Title"],
            message,
            _loc["Dialog_GameDelete_Confirm"],
            _loc["Common_Cancel"],
            true) ?? false;
        if (!confirmed || RejectHostBusy())
        {
            return;
        }

        List<GameEntry> candidate = CurrentEntries()
            .Where(g => g.Id != item.Id)
            .ToList();
        if (TryCommit(candidate))
        {
            ClearStatus();
            Journal("Diag_MsgGameRemoved", item.Name);
        }
    }

    // ---- E17.3 single binding mechanism (no device access, settings gate only) ----

    private string PresetNameFor(Guid presetId)
        => PresetNameResolver?.Invoke(presetId) ?? _loc["Settings_Games_PresetNotFound"];

    internal string FormatGameNames(IReadOnlyList<string> names)
    {
        if (names.Count <= 4)
        {
            return string.Join(", ", names);
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            _loc["Dialog_GameList_More"],
            string.Join(", ", names.Take(3)),
            names.Count - 3);
    }

    /// <summary>Binds a game to a preset through the single settings gate.
    /// Replacing a different binding requires confirmation; rebinding the same
    /// preset is a no-op without a write. <paramref name="externalErrorSink"/>
    /// routes save errors to the initiating page (Presets); null means the
    /// Settings games status receives the error.</summary>
    public GameBindingOutcome BindGameToPreset(
        GameListItemViewModel? game,
        Guid presetId,
        string presetName,
        Action<string, string>? externalErrorSink = null)
    {
        if (game is null || presetId == Guid.Empty || RejectHostBusy())
        {
            return GameBindingOutcome.Unchanged;
        }

        List<GameEntry> candidate = CurrentEntries();
        int index = candidate.FindIndex(g => g.Id == game.Id);
        if (index < 0)
        {
            return GameBindingOutcome.Unchanged;
        }

        GameEntry current = candidate[index];
        if (current.PresetId == presetId)
        {
            return GameBindingOutcome.Unchanged;
        }

        if (current.PresetId is { } oldPresetId)
        {
            string message = string.Format(
                CultureInfo.InvariantCulture,
                _loc["Dialog_GameBindingReplace_Message"],
                current.Name,
                PresetNameFor(oldPresetId),
                presetName);
            bool confirmed = ConfirmProvider?.Invoke(
                _loc["Dialog_GameBindingReplace_Title"],
                message,
                _loc["Dialog_GameBindingReplace_Confirm"],
                _loc["Common_Cancel"],
                false) ?? false;
            if (!confirmed)
            {
                return GameBindingOutcome.Cancelled;
            }
            if (RejectHostBusy())
            {
                return GameBindingOutcome.Unchanged;
            }
        }

        candidate[index] = GameBindingRules.WithPresetId(current, presetId);
        if (!TryCommit(
                candidate,
                "Settings_Games_BindingSaveFailed",
                externalErrorSink,
                endEditingId: null))
        {
            return GameBindingOutcome.Failed;
        }

        if (externalErrorSink is null)
        {
            ClearStatus();
        }

        Journal("Diag_MsgGameBindingChanged", current.Name, presetName);
        return GameBindingOutcome.Saved;
    }

    /// <summary>Removes a game's binding (no confirmation).</summary>
    public GameBindingOutcome UnbindGame(
        GameListItemViewModel? game,
        Action<string, string>? externalErrorSink = null)
    {
        if (game is null || RejectHostBusy())
        {
            return GameBindingOutcome.Unchanged;
        }

        List<GameEntry> candidate = CurrentEntries();
        int index = candidate.FindIndex(g => g.Id == game.Id);
        if (index < 0 || candidate[index].PresetId is null)
        {
            return GameBindingOutcome.Unchanged;
        }

        string gameName = candidate[index].Name;
        candidate[index] = GameBindingRules.WithPresetId(candidate[index], null);
        if (!TryCommit(
                candidate,
                "Settings_Games_BindingSaveFailed",
                externalErrorSink,
                endEditingId: null))
        {
            return GameBindingOutcome.Failed;
        }

        if (externalErrorSink is null)
        {
            ClearStatus();
        }

        Journal("Diag_MsgGameBindingRemoved", gameName);
        return GameBindingOutcome.Saved;
    }

    /// <summary>Removes every binding to one preset in a single atomic settings
    /// write after explicit confirmation. Bindings to other presets are kept.</summary>
    public GameBindingOutcome UnbindAllGamesFromPreset(
        Guid presetId,
        string presetName,
        Action<string, string>? externalErrorSink = null)
    {
        if (RejectHostBusy())
        {
            return GameBindingOutcome.Unchanged;
        }

        List<GameEntry> candidate = CurrentEntries();
        List<GameEntry> bound = [.. candidate.Where(g => g.PresetId == presetId)];
        if (bound.Count == 0)
        {
            return GameBindingOutcome.Unchanged;
        }

        string message = string.Format(
            CultureInfo.InvariantCulture,
            _loc["Page_Presets_UnbindAll_Message"],
            presetName,
            FormatGameNames([.. bound.Select(g => g.Name)]));
        bool confirmed = ConfirmProvider?.Invoke(
            _loc["Page_Presets_UnbindAll_Title"],
            message,
            _loc["Page_Presets_UnbindAll_Confirm"],
            _loc["Common_Cancel"],
            false) ?? false;
        if (!confirmed)
        {
            return GameBindingOutcome.Cancelled;
        }
        if (RejectHostBusy())
        {
            return GameBindingOutcome.Unchanged;
        }

        for (int i = 0; i < candidate.Count; i++)
        {
            if (candidate[i].PresetId == presetId)
            {
                candidate[i] = GameBindingRules.WithPresetId(candidate[i], null);
            }
        }

        if (!TryCommit(
                candidate,
                "Settings_Games_BindingSaveFailed",
                externalErrorSink,
                endEditingId: null))
        {
            return GameBindingOutcome.Failed;
        }

        if (externalErrorSink is null)
        {
            ClearStatus();
        }

        Journal("Diag_MsgGameBindingsCleared", presetName);
        return GameBindingOutcome.Saved;
    }

    /// <summary>
    /// E17.4: clears every binding to one preset in a single settings write.
    /// The preset itself must already be deleted by the caller. On failure the
    /// in-memory entries are left untouched and no UI status/journal is written
    /// here; the caller reports the explicit partial result. On success the list
    /// is replaced and other bindings are preserved.
    /// </summary>
    public GameBindingClearOutcome ClearBindingsForPreset(Guid presetId)
    {
        if (RejectHostBusy())
        {
            return GameBindingClearOutcome.Unchanged;
        }

        List<GameEntry> candidate = CurrentEntries();
        bool changed = false;
        for (int i = 0; i < candidate.Count; i++)
        {
            if (candidate[i].PresetId == presetId)
            {
                candidate[i] = GameBindingRules.WithPresetId(candidate[i], null);
                changed = true;
            }
        }

        if (!changed)
        {
            return GameBindingClearOutcome.Unchanged;
        }

        if (!TryCommitCore(
                candidate,
                "Settings_Games_BindingSaveFailed",
                externalErrorSink: null,
                endEditingId: null,
                reportToUi: false,
                journalKey: null))
        {
            return GameBindingClearOutcome.Failed;
        }

        ClearStatus();
        return GameBindingClearOutcome.Saved;
    }

    [RelayCommand(CanExecute = nameof(CanSelectGamePreset))]
    private void SelectGamePreset(GamePresetBindingRequest? request)
    {
        if (request is null)
        {
            return;
        }
        if (RejectHostBusy())
        {
            return;
        }

        // E18.4: with the consent dialog wired, every binding goes through
        // it (binding + optional permission in one window); otherwise the
        // classic replace-confirmed binding path applies.
        if (ConsentDialogProvider is not null)
        {
            BindGameToPresetWithConsent(
                request.Game,
                request.PresetId,
                request.PresetName,
                request.PowerLimit,
                allowConsent: true);
            return;
        }

        BindGameToPreset(request.Game, request.PresetId, request.PresetName);
    }

    /// <summary>E18.4: revokes the stored Power Limit consent from the
    /// context menu.</summary>
    [RelayCommand(CanExecute = nameof(CanManagePowerLimitConsent))]
    public void ManagePowerLimitConsent(GameListItemViewModel? game)
    {
        if (game is null || RejectHostBusy())
        {
            return;
        }
        ManageGamePowerLimitConsent(game);
    }

    [RelayCommand(CanExecute = nameof(CanUnbindGamePreset))]
    private void UnbindGamePreset(GameListItemViewModel? game)
    {
        if (game is not null && !RejectHostBusy())
        {
            UnbindGame(game);
        }
    }

    /// <summary>E6 in-row Power Limit toggle: grants through the existing
    /// Manage consent dialog or revokes through the existing revoke path.
    /// Never applies a preset and never writes wheelbase parameters.</summary>
    [RelayCommand(CanExecute = nameof(CanTogglePowerLimitConsent))]
    private void TogglePowerLimitConsent(GameListItemViewModel? game)
    {
        if (game is null || RejectHostBusy() || !CanMutateGames
            || game.PresetId is not { } presetId
            || PresetInfoProvider?.Invoke(presetId) is not { PowerLimit: not null })
        {
            return;
        }

        if (game.IsPowerLimitAllowed)
        {
            RevokeGamePowerLimitConsent(game);
        }
        else
        {
            ManageGamePowerLimitConsent(game);
        }
    }

    private bool CanTogglePowerLimitConsent(GameListItemViewModel? game)
        => !IsVisualBlocked
           && game?.PresetId is { } presetId
           && PresetInfoProvider?.Invoke(presetId) is { PowerLimit: not null };

    private bool CanSaveEditGame(GameListItemViewModel? item)
        => item is not null && !IsVisualBlocked && item.CanSaveEdit;
    private bool CanDeleteGame(GameListItemViewModel? item) => !IsVisualBlocked;
    private bool CanSelectGamePreset(GamePresetBindingRequest? request) => !IsVisualBlocked;
    private bool CanManagePowerLimitConsent(GameListItemViewModel? game)
        => !IsVisualBlocked
           && game?.PresetId is { } presetId
           && PresetInfoProvider?.Invoke(presetId) is { PowerLimit: not null };
    private bool CanUnbindGamePreset(GameListItemViewModel? game)
        => !IsVisualBlocked && game?.PresetId is not null;
}
