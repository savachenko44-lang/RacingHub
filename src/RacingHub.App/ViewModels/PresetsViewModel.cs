using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using RacingHub.App.Localization;

namespace RacingHub.App.ViewModels;

/// <summary>E17.3 read-only snapshot of a game binding used for preset-card text.</summary>
public sealed record GameBindingSnapshot(Guid GameId, string Name, Guid? PresetId);

/// <summary>One preset library item: name + one-line summary from its values.
/// The sentinel instance (<see cref="IsSentinel"/>) represents the neutral
/// "Custom settings" state of the quick selector; it never carries a real preset.</summary>
public partial class PresetListItemViewModel : ObservableObject
{
    private readonly LocalizationService? _loc;
    private IReadOnlyList<string> _boundGameNames = [];

    public PresetListItemViewModel(DevicePreset preset, LocalizationService? loc = null, bool isSentinel = false)
    {
        Preset = preset;
        _loc = loc;
        IsSentinel = isSentinel;
    }

    public DevicePreset Preset { get; private set; }

    public bool IsSentinel { get; }

    public string Name => IsSentinel && _loc is not null ? _loc["Page_Presets_Custom"] : Preset.Name;

    internal void RefreshName() => OnPropertyChanged(nameof(Name));

    /// <summary>The custom WheelComboBox template renders the selection via
    /// ToString() (SelectionBoxItemTemplate is read-only in markup).</summary>
    public override string ToString() => Name;

    public Guid Id => Preset.Id;

    /// <summary>E17.3: second card line — preset parameters only.</summary>
    public string SummaryText
    {
        get
        {
            string motion = Preset.GetValue(FieldId.MotionRange) is { } m ? $"{m}°" : "—";
            string total = Preset.GetValue(FieldId.TotalEffectStrength) is { } t ? $"{t}%" : "—";
            string power = Preset.GetValue(FieldId.PowerLimit) is { } p ? $"{p}%" : "—";
            return $"{motion} · FFB {total} · PL {power}";
        }
    }

    /// <summary>E17.3r2: third card line is shown only when the preset has bindings.</summary>
    public bool HasBoundGames => _boundGameNames.Count > 0;

    /// <summary>E17.3r2: compact third card line, keeping the approved >2 shortening.</summary>
    public string BoundGamesText
    {
        get
        {
            if (_boundGameNames.Count == 0)
            {
                return string.Empty;
            }

            return _boundGameNames.Count <= 2
                ? string.Join(", ", _boundGameNames)
                : $"{string.Join(", ", _boundGameNames.Take(2))} +{_boundGameNames.Count - 2}";
        }
    }

    /// <summary>E17.3r2: full (unshortened) list of bound games for the card tooltip.</summary>
    public string BoundGamesToolTip
        => _boundGameNames.Count == 0 ? string.Empty : string.Join(", ", _boundGameNames);

    internal void SetBoundGameNames(IReadOnlyList<string> names)
    {
        _boundGameNames = [.. names];
        OnPropertyChanged(nameof(HasBoundGames));
        OnPropertyChanged(nameof(BoundGamesText));
        OnPropertyChanged(nameof(BoundGamesToolTip));
    }

    internal void UpdatePreset(DevicePreset preset)
    {
        Preset = preset;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(SummaryText));
    }

    /// <summary>E9-fix4: this preset's effective values match the confirmed device
    /// snapshot (the same deterministic first-match rule as the quick selector).
    /// Independent of <see cref="PresetListItemViewModel"/> selection for viewing.</summary>
    [ObservableProperty] private bool _isActive;
}

/// <summary>One row of the Base/Preset comparison (all 13 fields always shown;
/// absent values render as a dash).</summary>
public partial class PresetCompareRowViewModel(FieldId field, string labelKey) : ObservableObject
{
    public FieldId Field { get; } = field;

    public string LabelKey { get; } = labelKey;

    [ObservableProperty] private string _labelText = string.Empty;

    [ObservableProperty] private string _baseText = "—";

    [ObservableProperty] private string _presetText = "—";

    /// <summary>True when the field is present in the preset, applicable on the
    /// current license and its effective target differs from the device value
    /// (Write — or Blocked with a known current value).</summary>
    [ObservableProperty] private bool _isDiffering;
}

/// <summary>
/// E9 presets page state (stage 2): library list, selection, Base/Preset comparison
/// over the confirmed snapshot, applicable-differing count and page status.
/// Pure local state — no file IO and no HID here; persistence/dialogs/apply flow
/// are orchestrated by <see cref="MainViewModel"/> (stage-3 apply reuses
/// <see cref="PreflightProvider"/>-fed comparison).
/// </summary>
public partial class PresetsViewModel : ObservableObject, IDisposable
{
    private readonly LocalizationService _loc;
    private SettingsSnapshot? _snapshot;
    private IReadOnlyList<GameBindingSnapshot> _gameBindings = [];
    private bool _bindingErrorShown;

    // E21.1-fix (final): ALL local page notifications (success, errors,
    // warnings, neutral) hide after 5 seconds; each new message gets a full
    // interval. A generation token guarantees a stale timer can never clear a
    // newer message; selection/page changes do not touch this state or timer.
    private const int StatusAutoHideSeconds = 5;
    private DispatcherTimer? _statusClearTimer;
    private long _statusGeneration;
    private long _statusTimerGeneration;
    private bool _disposed;

    private static readonly DevicePreset SentinelPreset = DevicePreset.Create(
        Guid.Empty, "Custom", [new PresetFieldValue(FieldId.TotalEffectStrength, 0)]);

    public PresetsViewModel(LocalizationService loc)
    {
        _loc = loc;
        CustomItem = new PresetListItemViewModel(SentinelPreset, loc, isSentinel: true);
        foreach (FieldId field in PresetFieldSet.All)
        {
            Rows.Add(new PresetCompareRowViewModel(field, LabelKeyFor(field)));
        }
        RefreshLabels();
    }

    /// <summary>Neutral quick-selector item ("Custom settings"); Id is empty.</summary>
    public PresetListItemViewModel CustomItem { get; }

    /// <summary>Wired by MainViewModel to the session preflight (Core rules,
    /// no tuple duplication in the App layer).</summary>
    internal Func<DevicePreset, PresetPreflightResult?>? PreflightProvider { get; set; }

    public ObservableCollection<PresetListItemViewModel> Items { get; } = [];

    /// <summary>E6: search-filtered view of <see cref="Items"/>. The full
    /// library, quick selector and active-match rule always use Items.</summary>
    public ObservableCollection<PresetListItemViewModel> FilteredItems { get; } = [];

    /// <summary>Quick-selector items: the neutral custom item followed by the library.</summary>
    public ObservableCollection<PresetListItemViewModel> QuickItems { get; } = [];

    public ObservableCollection<PresetCompareRowViewModel> Rows { get; } = [];

    /// <summary>Raised after a committed library replacement/update so the
    /// Games page can refresh its inline preset selector without a write.</summary>
    public event EventHandler? PresetsChanged;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectedNameText))]
    private PresetListItemViewModel? _selectedItem;

    /// <summary>E6: ListBox-facing selection. Programmatic filtering may push
    /// null through the TwoWay binding when the selected item is hidden; the
    /// setter ignores null so <see cref="SelectedItem"/> (the comparison target)
    /// is never cleared by a filter change.</summary>
    public PresetListItemViewModel? FilteredSelectedItem
    {
        get => SelectedItem is not null && FilteredItems.Contains(SelectedItem) ? SelectedItem : null;
        set
        {
            if (value is not null)
            {
                SelectedItem = value;
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchText))]
    private string _searchText = string.Empty;

    public bool HasSearchText => !string.IsNullOrWhiteSpace(SearchText);

    public bool IsLibraryEmpty => Items.Count == 0;

    public bool HasNoSearchResults => Items.Count > 0 && FilteredItems.Count == 0;

    [ObservableProperty] private bool _storeLoadFailed;

    [ObservableProperty] private string _statusText = string.Empty;

    /// <summary>"ok" (accent) / "error" (red) / "neutral" — same kinds as the footer.</summary>
    [ObservableProperty] private string _statusKind = "neutral";

    [ObservableProperty] private string _clampNoteText = string.Empty;

    [ObservableProperty] private string _blockedNoteText = string.Empty;

    /// <summary>Preflight of the selected preset against the last applied snapshot
    /// (null while disconnected or nothing selected); drives Apply availability.</summary>
    [ObservableProperty] private PresetPreflightResult? _currentPreflight;

    public bool HasSelection => SelectedItem is not null;

    public bool HasClampNote => ClampNoteText.Length > 0;

    public bool HasBlockedNote => BlockedNoteText.Length > 0;

    public string SelectedNameText => SelectedItem?.Name ?? _loc["Page_Presets_None"];

    internal static string LabelKeyFor(FieldId field) => field switch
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
        _ => "Page_Presets_Parameter",
    };

    public void RefreshTexts()
    {
        if (_disposed)
        {
            return;
        }

        // Language switch: clear any current local message so it is not left
        // in the previous language (final E21.1-fix decision: all types).
        if (StatusText.Length > 0)
        {
            ClearStatus();
        }

        RefreshLabels();
        CustomItem.RefreshName();
        RefreshComparison();
        OnPropertyChanged(nameof(SelectedNameText));
    }

    private void RefreshLabels()
    {
        foreach (PresetCompareRowViewModel row in Rows)
        {
            // Units live in the values column only (owner cosmetic decision);
            // the shared page labels carry "(%)"/"(°)" suffixes for the sliders.
            row.LabelText = StripUnitSuffix(_loc[row.LabelKey]);
        }
    }

    private static string StripUnitSuffix(string label)
    {
        string trimmed = label.TrimEnd();
        return trimmed.EndsWith(" (%)", StringComparison.Ordinal) || trimmed.EndsWith(" (°)", StringComparison.Ordinal)
            ? trimmed[..^4].TrimEnd()
            : trimmed;
    }

    /// <summary>Replaces the whole library list, restoring selection by Id when
    /// <paramref name="selectId"/> is given (or the previous selection survives).</summary>
    public void ReplacePresets(IReadOnlyList<DevicePreset> presets, Guid? selectId)
    {
        Guid? previousId = selectId ?? SelectedItem?.Id;
        Items.Clear();
        QuickItems.Clear();
        QuickItems.Add(CustomItem);
        foreach (DevicePreset preset in presets)
        {
            var item = new PresetListItemViewModel(preset, _loc);
            Items.Add(item);
            QuickItems.Add(item);
        }

        SelectedItem = previousId is { } id
            ? Items.FirstOrDefault(i => i.Id == id)
            : null;
        RefreshFilter();
        ApplyGameBindings();
        RefreshComparison();
        PresetsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>E17.3: updates the binding snapshot from the saved games model
    /// and refreshes every preset card's summary immediately.</summary>
    public void UpdateGameBindings(IReadOnlyList<GameBindingSnapshot> games)
    {
        _gameBindings = [.. games];
        ApplyGameBindings();
    }

    private void ApplyGameBindings()
    {
        foreach (PresetListItemViewModel item in Items)
        {
            item.SetBoundGameNames(
                [.. _gameBindings
                    .Where(g => g.PresetId == item.Id)
                    .Select(g => g.Name)]);
        }
    }

    public int CountBoundGames(Guid presetId)
        => _gameBindings.Count(g => g.PresetId == presetId);

    public void UpdateSelectedPreset(DevicePreset preset)
    {
        if (SelectedItem is not null && SelectedItem.Id == preset.Id)
        {
            SelectedItem.UpdatePreset(preset);
        }
        else
        {
            ReplacePresets([.. Items.Select(i => i.Id == preset.Id ? preset : i.Preset)], preset.Id);
            return;
        }

        RefreshComparison();
        PresetsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshFilter()
    {
        string query = SearchText.Trim();
        FilteredItems.Clear();
        foreach (PresetListItemViewModel item in Items)
        {
            if (query.Length == 0
                || item.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredItems.Add(item);
            }
        }

        OnPropertyChanged(nameof(FilteredSelectedItem));
        OnPropertyChanged(nameof(IsLibraryEmpty));
        OnPropertyChanged(nameof(HasNoSearchResults));
    }

    partial void OnSearchTextChanged(string value)
    {
        RefreshFilter();
        OnPropertyChanged(nameof(HasSearchText));
    }

    partial void OnStoreLoadFailedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsLibraryEmpty));
        OnPropertyChanged(nameof(HasNoSearchResults));
        OnPropertyChanged(nameof(FilteredSelectedItem));
    }

    public bool NameExists(string candidate, Guid? exceptId = null)
        => Items.Any(i => i.Id != exceptId
            && string.Equals(i.Name, candidate.Trim(), StringComparison.OrdinalIgnoreCase));

    public void SetStatus(string locKey, string kind, params object[] args)
    {
        string template = _loc[locKey];
        StatusText = args.Length > 0
            ? string.Format(CultureInfo.InvariantCulture, template, args)
            : template;
        StatusKind = kind;
        _bindingErrorShown = false;

        _statusGeneration++;
        StopStatusTimer();
        if (!_disposed)
        {
            _statusTimerGeneration = _statusGeneration;
            _statusClearTimer ??= CreateStatusClearTimer();
            _statusClearTimer.Stop();
            _statusClearTimer.Start();
        }
    }

    private DispatcherTimer CreateStatusClearTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(StatusAutoHideSeconds),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_disposed || _statusTimerGeneration != _statusGeneration)
            {
                return;
            }

            ClearStatus();
        };
        return timer;
    }

    private void StopStatusTimer() => _statusClearTimer?.Stop();

    /// <summary>E21.1-fix: releases the local status timer (wired from teardown
    /// in D-27). Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _statusGeneration++;
        StopStatusTimer();
        _statusClearTimer = null;
    }

    /// <summary>E17.3: binding save errors are shown on the page that started
    /// the operation (the Presets page for preset-card menu actions).</summary>
    public void SetBindingError(string locKey, string kind = "error")
    {
        SetStatus(locKey, kind);
        _bindingErrorShown = true;
    }

    public void ClearBindingError()
    {
        if (_bindingErrorShown)
        {
            ClearStatus();
        }
    }

    public void ClearStatus()
    {
        _statusGeneration++;
        StopStatusTimer();
        StatusText = string.Empty;
        StatusKind = "neutral";
        _bindingErrorShown = false;
    }

    /// <summary>Applies the confirmed device snapshot (null while disconnected):
    /// the Base column always shows device truth, never Desired-layer values.</summary>
    public void ApplySnapshot(SettingsSnapshot? snapshot)
    {
        _snapshot = snapshot;
        RefreshComparison();
    }

    partial void OnSelectedItemChanged(PresetListItemViewModel? value)
    {
        OnPropertyChanged(nameof(FilteredSelectedItem));
        RefreshComparison();
    }

    partial void OnClampNoteTextChanged(string value) => OnPropertyChanged(nameof(HasClampNote));

    partial void OnBlockedNoteTextChanged(string value) => OnPropertyChanged(nameof(HasBlockedNote));

    private string FormatValue(FieldId field, long? value)
    {
        if (value is null)
        {
            return "—";
        }

        return field switch
        {
            FieldId.DirectXConstantDirection => value.Value == 1 ? _loc["Common_On"] : _loc["Common_Off"],
            FieldId.MotionRange or FieldId.SoftStopRange => $"{value.Value}°",
            _ => $"{value.Value}%",
        };
    }

    /// <summary>First library preset (library order — deterministic) whose applicable
    /// values already match the confirmed snapshot, or null. Used for the quick
    /// selector's current-preset display; evaluated per snapshot change only.</summary>
    public PresetListItemViewModel? FindCurrentMatch()
    {
        if (_snapshot is null || PreflightProvider is null)
        {
            return null;
        }

        foreach (PresetListItemViewModel item in Items)
        {
            if (PreflightProvider(item.Preset)?.IsMatch == true)
            {
                return item;
            }
        }

        return null;
    }

    private void RefreshComparison()
    {
        DevicePreset? preset = SelectedItem?.Preset;
        PresetPreflightResult? preflight = preset is not null && _snapshot is not null
            ? PreflightProvider?.Invoke(preset)
            : null;
        CurrentPreflight = preflight;

        var blockedLabels = new List<string>();
        foreach (PresetCompareRowViewModel row in Rows)
        {
            long? baseValue = _snapshot?.GetValue(row.Field, 0);
            long? presetValue = preset?.GetValue(row.Field);
            row.BaseText = FormatValue(row.Field, baseValue);
            row.PresetText = FormatValue(row.Field, presetValue);

            PresetFieldDecision? decision = preflight?.Fields.FirstOrDefault(d => d.Field == row.Field);
            bool differing = decision?.Kind == PresetFieldKind.Write
                || decision?.Kind == PresetFieldKind.Blocked && decision.CurrentValue is not null;
            row.IsDiffering = differing;

            if (decision?.Kind == PresetFieldKind.Blocked)
            {
                blockedLabels.Add(row.LabelText);
            }
        }

        // E9-fix4 active badge: first matching preset in library order (the same
        // deterministic rule as the quick selector on Main), independent of which
        // card is selected for viewing; cleared whenever nothing matches
        // (including while disconnected, when _snapshot is null).
        PresetListItemViewModel? activeMatch = FindCurrentMatch();
        foreach (PresetListItemViewModel item in Items)
        {
            item.IsActive = ReferenceEquals(item, activeMatch);
        }

        ClampNoteText = preflight?.MotionRangeClamped == true
            ? _loc["Page_Presets_MotionClamped"]
            : string.Empty;
        BlockedNoteText = blockedLabels.Count > 0
            ? string.Format(CultureInfo.InvariantCulture, _loc["Page_Presets_Blocked"], string.Join(", ", blockedLabels))
            : string.Empty;
    }
}
