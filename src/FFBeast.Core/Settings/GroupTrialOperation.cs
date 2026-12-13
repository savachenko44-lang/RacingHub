using System.Security.Cryptography;
using System.Text;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Settings;

/// <summary>Remaining-group trial kinds (E8.5.3 §10).</summary>
public enum GroupTrialKind
{
    Group1,
    Group2,
    /// <summary>Shortened Group2 without ExtensionMode (separate later trial).</summary>
    Group2Short,
    /// <summary>Separate ExtensionMode-only trial: 0->1->0 (Custom) with DFU recovery readiness.</summary>
    GroupExt,
    /// <summary>Light persisted group L-A (E8.5.3 Light trials): PowerLimit first, restore last.</summary>
    LightA,
    /// <summary>Light RAM-only group L-B: writes/restores without Save (no persistence claim).</summary>
    LightB,
    /// <summary>Light persisted engineering group L-C (isolation attestation required).</summary>
    LightC,
    /// <summary>Light MotionRange persisted scenario with an explicit candidate C (540-&gt;C).</summary>
    LightMotion,
    /// <summary>Light MotionRange RAM-only probe: single write 540-&gt;C then RAM restore, no Save.</summary>
    LightMotionProbe,
    /// <summary>Optimized Light M1: L-A + L-B merged into one persisted group
    /// (9 fields after CalibrationSpeed exclusion, PowerLimit first / DebugTorque last, restore reversed).</summary>
    LightM1,
}

/// <summary>Stages of a sequential group trial with common Save/Save#2.</summary>
public enum GroupTrialStage
{
    NotStarted,
    Previewed,
    Writing,
    WrittenAwaitingSave,
    SaveSentAwaitingBootVerify,
    BootVerifiedAwaitingPowerCycleVerify,
    PersistedConfirmed,
    Restoring,
    RestoredAwaitingSave2,
    Save2SentAwaitingBootVerify,
    FinalBootVerifiedAwaitingPowerCycleVerify,
    Completed,
    Stopped,
}

/// <summary>Receipt of one verified sequential group write/restore.</summary>
public sealed class GroupTrialWriteReceipt
{
    internal GroupTrialWriteReceipt(
        string planHash, string label, FieldId field, int index, long from, long to,
        string? serial, string? device, FirmwareVersion tuple, Guid generationAtWrite)
    {
        PlanHash = planHash;
        Label = label;
        Field = field;
        Index = index;
        From = from;
        To = to;
        DeviceSerialFingerprint = serial;
        DeviceIdFingerprint = device;
        Tuple = tuple;
        GenerationAtWrite = generationAtWrite;
    }

    public string PlanHash { get; }
    public string Label { get; }
    public FieldId Field { get; }
    public int Index { get; }
    public long From { get; }
    public long To { get; }
    public string? DeviceSerialFingerprint { get; }
    public string? DeviceIdFingerprint { get; }
    public FirmwareVersion Tuple { get; }
    public Guid GenerationAtWrite { get; }
}

/// <summary>Result of one group-trial stage call.</summary>
public sealed record GroupTrialResult(
    bool Completed,
    string Stage,
    string Detail,
    IReadOnlyList<SettingsWriteResult> WriteResults,
    SaveResult? Save = null,
    GroupTrialWriteReceipt? WriteReceipt = null,
    DeferredSaveReceipt? SaveReceipt = null,
    DeferredPersistedReceipt? PersistedReceipt = null,
    GroupTrialPlan? Plan = null,
    string? EntryKind = null,
    string ReportText = "",
    bool RetryableUnavailable = false);

/// <summary>Immutable sequential group-trial plan derived from one preview
/// baseline (or rebuilt from its persistent marker on resume).</summary>
public sealed class GroupTrialPlan
{
    internal GroupTrialPlan(
        GroupTrialKind kind, string waveId, IReadOnlyList<GroupTrialTransition> transitions,
        FirmwareVersion tuple, bool isRegistered, string? serial, string? device,
        Guid previewGeneration, IReadOnlyList<string> safetyAttestations,
        IReadOnlyList<SettingsSnapshotValue> baselineValues,
        string approvalHash, string save1ApprovalHash, string save2ApprovalHash,
        bool isRamOnly = false)
    {
        Kind = kind;
        IsRamOnly = isRamOnly;
        WaveId = waveId;
        Transitions = transitions;
        Tuple = tuple;
        IsRegistered = isRegistered;
        DeviceSerialFingerprint = serial;
        DeviceIdFingerprint = device;
        PreviewGeneration = previewGeneration;
        SafetyAttestations = safetyAttestations;
        BaselineValues = baselineValues;
        ApprovalHash = approvalHash;
        Save1ApprovalHash = save1ApprovalHash;
        Save2ApprovalHash = save2ApprovalHash;
    }

    public GroupTrialKind Kind { get; }
    public string WaveId { get; }
    public IReadOnlyList<GroupTrialTransition> Transitions { get; }
    public FirmwareVersion Tuple { get; }
    public bool IsRegistered { get; }
    public string? DeviceSerialFingerprint { get; }
    public string? DeviceIdFingerprint { get; }
    public Guid PreviewGeneration { get; }
    public IReadOnlyList<string> SafetyAttestations { get; }
    public IReadOnlyList<SettingsSnapshotValue> BaselineValues { get; }
    public string ApprovalHash { get; }
    public string PlanHash => ApprovalHash;
    public string Save1ApprovalHash { get; }
    public string Save2ApprovalHash { get; }

    /// <summary>True for RAM-only trials (LightB / MotionRange probe): no Save stages, no persistence claim.</summary>
    public bool IsRamOnly { get; }

    public string FieldWriteHash(GroupTrialTransition t) => StageHash(ApprovalHash, $"write-{t.Field}-{t.Index}");
    public string FieldRestoreHash(GroupTrialTransition t) => StageHash(ApprovalHash, $"restore-{t.Field}-{t.Index}");
    public string RamCompleteHash => StageHash(ApprovalHash, "ram-complete");

    internal SettingsSnapshot ToBaselineSnapshot() => BuildSnapshot(BaselineValues);

    internal SettingsSnapshot ProgressiveSnapshot(int writesApplied)
    {
        var values = BaselineValues.Select(v => new SettingsSnapshotValue(v.Field, v.Index, v.Value)).ToList();
        for (int i = 0; i < writesApplied; i++)
            Apply(values, Transitions[i], Transitions[i].To);
        return BuildSnapshot(values);
    }

    internal SettingsSnapshot RestoreProgressiveSnapshot(int restoredCount)
    {
        var values = BaselineValues.Select(v => new SettingsSnapshotValue(v.Field, v.Index, v.Value)).ToList();
        for (int i = 0; i < Transitions.Count - restoredCount; i++)
            Apply(values, Transitions[i], Transitions[i].To);
        return BuildSnapshot(values);
    }

    private static void Apply(List<SettingsSnapshotValue> values, GroupTrialTransition t, long value)
    {
        int i = values.FindIndex(v => v.Field == t.Field && v.Index == t.Index);
        if (i < 0)
            throw new InvalidOperationException($"Baseline has no entry for {t.Field}[{t.Index}].");
        values[i] = new SettingsSnapshotValue(t.Field, t.Index, value);
    }

    private SettingsSnapshot BuildSnapshot(IReadOnlyList<SettingsSnapshotValue> values)
        => new()
        {
            FirmwareReleaseType = Tuple.ReleaseType,
            FirmwareMajor = Tuple.Major,
            FirmwareMinor = Tuple.Minor,
            FirmwarePatch = Tuple.Patch,
            IsRegistered = IsRegistered,
            DeviceSerialFingerprint = DeviceSerialFingerprint,
            DeviceIdFingerprint = DeviceIdFingerprint,
            Values = [.. values],
        };

    internal GroupTrialMarker ToMarker()
        => new(
            ApprovalHash, Kind.ToString(), WaveId,
            [.. Transitions.Select(t => new GroupTrialTransition(t.Field, t.Index, t.From, t.To))],
            Tuple.ReleaseType, Tuple.Major, Tuple.Minor, Tuple.Patch, IsRegistered,
            DeviceSerialFingerprint, DeviceIdFingerprint, PreviewGeneration.ToString(),
            BaselineValues, DateTime.UtcNow.ToString("O"));

    internal static string StageHash(string planHash, string stage)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(planHash + "|" + stage))).ToLowerInvariant();
}

/// <summary>
/// Sequential group-trial operation for the remaining E8.5.3 groups. Fields are
/// written one by one through the standard protected writer, each followed by a
/// full 93-value snapshot check; one common Save persists the whole group; after
/// reboot + full-power persistence verification the fields are restored in exact
/// reverse order and persisted by a second common Save. A persistent marker and
/// a write-ahead journal (intent flushed before every packet/Save) make any
/// interruption fail closed without resends. Existing GroupSave/deferred
/// operations are untouched.
/// </summary>
public sealed class GroupTrialOperation
{
    private readonly object _sync = new();
    private readonly HashSet<Guid> _seenGenerations = [];
    private readonly FirmwareCompatibility _compatibility;
    private readonly Func<string, IDeferredTrialJournalStore> _journalFactory;
    private IDeferredTrialJournalStore? _journalStore;
    private readonly ISettingsConfirmation? _confirmation;
    private readonly ISettingsOperationJournal? _operationJournal;
    private readonly GroupTrialMarker? _resumeMarker;
    private IFFBeastChannel _channel;

    private GroupTrialPlan? _plan;
    private GroupTrialStage _stage = GroupTrialStage.NotStarted;
    private List<DeferredTrialJournalEntry> _entries = [];
    private int _writeCount;
    private int _restoreCount;
    private string? _entryKind;
    private Guid _sessionGeneration;
    private Guid? _saveGeneration;
    private Guid? _save2Generation;
    private Guid? _lastRestoreGeneration;
    private bool _saveIntentRecorded;
    private bool _save2IntentRecorded;
    private GroupTrialWriteReceipt? _lastRestoreReceipt;
    private DeferredSaveReceipt? _saveReceipt;
    private DeferredSaveReceipt? _save2Receipt;
    private DeferredPersistedReceipt? _bootReceipt;
    private DeferredPersistedReceipt? _powerReceipt;
    private DeferredPersistedReceipt? _finalBootReceipt;

    private static readonly FirmwareVersion LightBenchTuple = new(1, 26, 1, 1);

    private static readonly IReadOnlyDictionary<GroupTrialKind, (string WaveId, (FieldId Field, int Index, long ExpectedFrom, long To)[] Spec, bool RamOnly)> Specs =
        new Dictionary<GroupTrialKind, (string, (FieldId, int, long, long)[], bool)>
        {
            [GroupTrialKind.Group1] = ("E8.5.3-GROUP1",
            [
                (FieldId.PolePairs, 0, 15, 16),
                (FieldId.EncoderCPR, 0, 4096, 4095),
            ], false),
            [GroupTrialKind.Group2] = ("E8.5.3-GROUP2",
            [
                (FieldId.BrakingLimit, 0, 30, 20),
                (FieldId.IntegratedSpringStrength, 0, 0, 5),
                (FieldId.EncoderDirection, 0, 1, -1),
                (FieldId.ForceDirection, 0, 1, -1),
                (FieldId.ExtensionMode, 0, 0, 1),
            ], false),
            [GroupTrialKind.Group2Short] = ("E8.5.3-GROUP2S",
            [
                (FieldId.BrakingLimit, 0, 30, 20),
                (FieldId.IntegratedSpringStrength, 0, 0, 5),
                (FieldId.EncoderDirection, 0, 1, -1),
                (FieldId.ForceDirection, 0, 1, -1),
            ], false),
            [GroupTrialKind.GroupExt] = ("E8.5.3-GROUP-EXT",
            [
                (FieldId.ExtensionMode, 0, 0, 1),
            ], false),
            // Light L-A: PowerLimit first on write, last on restore (reverse order is
            // intrinsic to RestoreNext). Light-scoped evidence only; PRO proofs do not apply.
            [GroupTrialKind.LightA] = ("E8.5.3-LIGHT-A",
            [
                (FieldId.PowerLimit, 0, 50, 30),
                (FieldId.TotalEffectStrength, 0, 100, 50),
                (FieldId.StaticDampeningStrength, 0, 2, 3),
                (FieldId.PGain, 0, 10, 11),
                (FieldId.IGain, 0, 100, 110),
            ], false),
            [GroupTrialKind.LightB] = ("E8.5.3-LIGHT-B",
            [
                (FieldId.DebugTorque, 0, 0, 1),
                (FieldId.DirectXConstantDirection, 0, -1, 1),
                (FieldId.BrakingLimit, 0, 30, 20),
                (FieldId.CalibrationMagnitude, 0, 5, 10),
                (FieldId.CalibrationSpeed, 0, 100, 50),
            ], true),
            [GroupTrialKind.LightC] = ("E8.5.3-LIGHT-C",
            [
                (FieldId.PolePairs, 0, 15, 16),
                (FieldId.EncoderCPR, 0, 4096, 4095),
                (FieldId.EncoderDirection, 0, 1, -1),
                (FieldId.ForceDirection, 0, 1, -1),
            ], false),
            [GroupTrialKind.LightM1] = ("E8.5.3-LIGHT-M1",
            [
                (FieldId.PowerLimit, 0, 50, 30),
                (FieldId.TotalEffectStrength, 0, 100, 50),
                (FieldId.BrakingLimit, 0, 30, 20),
                (FieldId.StaticDampeningStrength, 0, 2, 3),
                (FieldId.PGain, 0, 10, 11),
                (FieldId.IGain, 0, 100, 110),
                (FieldId.DirectXConstantDirection, 0, -1, 1),
                (FieldId.CalibrationMagnitude, 0, 5, 10),
                // CalibrationSpeed excluded by owner decision 2026-12-11 after the
                // Light hardware stop: write 100->50 was not applied (read-back 100).
                (FieldId.DebugTorque, 0, 0, 1),
            ], false),
        };

    public GroupTrialOperation(
        IFFBeastChannel channel,
        FirmwareCompatibility compatibility,
        Func<string, IDeferredTrialJournalStore> journalFactory,
        ISettingsConfirmation? confirmation = null,
        ISettingsOperationJournal? operationJournal = null,
        GroupTrialMarker? resumeMarker = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _compatibility = compatibility ?? throw new ArgumentNullException(nameof(compatibility));
        _journalFactory = journalFactory ?? throw new ArgumentNullException(nameof(journalFactory));
        _confirmation = confirmation;
        _operationJournal = operationJournal;
        _resumeMarker = resumeMarker;
        if (resumeMarker is not null)
        {
            _plan = PlanFromMarker(resumeMarker);
            _journalStore = _journalFactory(resumeMarker.PlanHash);
        }
    }

    public GroupTrialStage CurrentStage
    {
        get { lock (_sync) return _stage; }
    }

    public int NextWriteIndex
    {
        get { lock (_sync) return _writeCount; }
    }

    /// <summary>Last Save#1 receipt issued by this instance (null on cross-session journal entries).</summary>
    public DeferredSaveReceipt? LastSaveReceipt
    {
        get { lock (_sync) return _saveReceipt; }
    }

    public DeferredSaveReceipt? LastSave2Receipt
    {
        get { lock (_sync) return _save2Receipt; }
    }

    public DeferredPersistedReceipt? LastBootPersistedReceipt
    {
        get { lock (_sync) return _bootReceipt; }
    }

    public DeferredPersistedReceipt? LastFinalBootPersistedReceipt
    {
        get { lock (_sync) return _finalBootReceipt; }
    }

    public int NextRestoreIndex
    {
        get { lock (_sync) return _restoreCount; }
    }

    public static IReadOnlyList<string> RequiredSafetyAttestationsFor(GroupTrialKind kind)
        => kind switch
        {
            GroupTrialKind.Group1 or GroupTrialKind.Group2 or GroupTrialKind.Group2Short =>
                ["wheel-stationary", "hands-off", "power-stage-isolation-confirmed"],
            GroupTrialKind.GroupExt =>
                ["wheel-stationary", "hands-off", "power-stage-isolation-confirmed", "extensionmode-dfu-recovery-confirmed"],
            GroupTrialKind.LightA or GroupTrialKind.LightB or GroupTrialKind.LightM1
                or GroupTrialKind.LightMotion or GroupTrialKind.LightMotionProbe =>
                ["wheel-stationary", "hands-off"],
            GroupTrialKind.LightC =>
                // Owner accepted the procedural risk 2026-12-11: persisted Force=0 is
                // explicitly NOT physical power-stage isolation.
                ["wheel-stationary", "hands-off", "forcezero-is-not-physical-isolation-acknowledged"],
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown group trial kind."),
        };

    public GroupTrialPlan Preview(GroupTrialKind kind, IEnumerable<string>? safetyAttestations = null)
    {
        lock (_sync)
        {
            if (!Specs.TryGetValue(kind, out var spec))
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown group trial kind.");
            return PreviewCore(kind, spec.WaveId, spec.Spec, spec.RamOnly, safetyAttestations);
        }
    }

    /// <summary>Light MotionRange preview with an explicit candidate C (540-&gt;C).
    /// RAM-only probe (ramOnly=true) never saves; persisted variant uses the common
    /// Save/Save#2 flow. Candidate must exceed the 540 baseline and fit the UInt16 wire.</summary>
    public GroupTrialPlan PreviewMotion(long candidate, bool ramOnlyProbe, IEnumerable<string>? safetyAttestations = null)
    {
        if (candidate <= 540 || candidate > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(candidate), candidate, "MotionRange candidate must be >540 and fit UInt16.");
        lock (_sync)
        {
            GroupTrialKind kind = ramOnlyProbe ? GroupTrialKind.LightMotionProbe : GroupTrialKind.LightMotion;
            string waveId = ramOnlyProbe ? "E8.5.3-LIGHT-MOTION-PROBE" : "E8.5.3-LIGHT-MOTION";
            (FieldId, int, long, long)[] spec = [(FieldId.MotionRange, 0, 540, candidate)];
            return PreviewCore(kind, waveId, spec, ramOnlyProbe, safetyAttestations);
        }
    }

    private GroupTrialPlan PreviewCore(
        GroupTrialKind kind, string waveId,
        (FieldId Field, int Index, long ExpectedFrom, long To)[] spec, bool ramOnly,
        IEnumerable<string>? safetyAttestations)
    {
        if (_resumeMarker is not null)
            throw new InvalidOperationException("Preview is not available on a resume operation; use ValidateEntry.");
        if (_stage is not (GroupTrialStage.NotStarted or GroupTrialStage.Previewed or GroupTrialStage.Completed))
            throw new InvalidOperationException($"Preview refused: operation is in stage {_stage}; resetting an unfinished operation is forbidden.");

        Guid generation = _channel.SessionGeneration;
        SettingsSnapshot baseline = SettingsSnapshot.CaptureFromChannel(_channel);
        if (_channel.SessionGeneration != generation)
            throw new InvalidOperationException("Connection generation changed during preview capture; preview refused.");
        if (string.IsNullOrEmpty(baseline.DeviceSerialFingerprint) || string.IsNullOrEmpty(baseline.DeviceIdFingerprint))
            throw new InvalidOperationException("Preview refused: device fingerprints are missing; identity binding requires both non-empty fingerprints.");
        if (kind is GroupTrialKind.LightA or GroupTrialKind.LightB or GroupTrialKind.LightC or GroupTrialKind.LightM1
                or GroupTrialKind.LightMotion or GroupTrialKind.LightMotionProbe)
        {
            if (baseline.IsRegistered || !baseline.Firmware.Equals(LightBenchTuple))
                throw new InvalidOperationException(
                    $"Light group preview refused: device is tuple={baseline.Firmware} registered={baseline.IsRegistered}; required exact (1,26,1,1)+Light.");
        }

        var transitions = new List<GroupTrialTransition>();
        foreach ((FieldId field, int index, long expectedFrom, long to) in spec)
        {
            long? from = baseline.GetValue(field, index);
            if (from is null || from.Value != expectedFrom)
            {
                throw new InvalidOperationException(
                    $"Group preview refused: {field}[{index}] is {from?.ToString() ?? "unknown"}, agreed group expects baseline {expectedFrom}; no preview created.");
            }

            transitions.Add(new GroupTrialTransition(field, index, expectedFrom, to));
        }

        var attestations = (safetyAttestations ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(a => a, StringComparer.Ordinal)
            .ToList();
        var values = baseline.Values.OrderBy(v => (byte)v.Field).ThenBy(v => v.Index).ToList();
        string approvalHash = WaveManifest.ComputeHash(
            waveId, false, baseline.Firmware, baseline.IsRegistered,
            baseline.DeviceSerialFingerprint, baseline.DeviceIdFingerprint, generation,
            safePowerStageAttested: false, brakingJustification: null, attestations,
            values,
            [.. transitions.Select(t => new WavePlannedTransition(t.Field, t.Index, t.From, t.To))],
            [], [], []);

        _journalStore = _journalFactory(approvalHash);
        List<DeferredTrialJournalEntry> existing;
        try
        {
            existing = [.. _journalStore.LoadAll()];
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Preview refused: group journal cannot be loaded ({ex.GetType().Name}).", ex);
        }

        if (existing.Count > 0)
            throw new InvalidOperationException("Preview refused: a journal already exists for this plan hash; refusing a fresh trial over it.");

        _plan = new GroupTrialPlan(
            kind, waveId, transitions, baseline.Firmware, baseline.IsRegistered,
            baseline.DeviceSerialFingerprint, baseline.DeviceIdFingerprint, generation,
            attestations, values, approvalHash,
            GroupTrialPlan.StageHash(approvalHash, "save"), GroupTrialPlan.StageHash(approvalHash, "save2"),
            ramOnly);
        _seenGenerations.Clear();
        _seenGenerations.Add(generation);
        _sessionGeneration = generation;
        _entries = [];
        _writeCount = 0;
        _restoreCount = 0;
        _entryKind = null;
        _stage = GroupTrialStage.Previewed;
        return _plan;
    }

    public GroupTrialResult ValidateEntry()
    {
        lock (_sync)
            return ValidateEntryCore();
    }

    private GroupTrialResult ValidateEntryCore()
    {
        if (_resumeMarker is null)
            return Refuse("stage", "ValidateEntry requires a resume marker; use Preview for a fresh trial");
        if (_stage == GroupTrialStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing sent");
        if (_stage != GroupTrialStage.NotStarted)
            return Refuse("stage", $"entry validation requires NotStarted, current stage is {_stage}");

        try
        {
            _entries = [.. _journalStore!.LoadAll()];
        }
        catch (Exception ex)
        {
            return Terminal([], "journal-corrupt", $"trial journal cannot be loaded ({ex.GetType().Name}); refusing without any command", null);
        }

        // Strict WAL automaton over the marker's transition sequence (A1 fix1 style).
        int writeIdx = 0;
        int? pendingWrite = null;
        bool intentSave = false, resultSave = false, resultBoot = false, resultPower = false;
        int restoreIdx = 0;
        int? pendingRestore = null;
        bool intentSave2 = false, resultSave2 = false, resultBoot2 = false, resultPower2 = false, completed = false;
        IReadOnlyList<GroupTrialTransition> transitions = _plan!.Transitions;
        for (int i = 0; i < _entries.Count; i++)
        {
            DeferredTrialJournalEntry e = _entries[i];
            bool basicOk = e.Seq == i + 1
                && string.Equals(e.PlanHash, _resumeMarker!.PlanHash, StringComparison.OrdinalIgnoreCase)
                && Guid.TryParse(e.Generation, out Guid parsedGen) && parsedGen != Guid.Empty;
            if (!basicOk)
                return Terminal([], "journal-corrupt", $"trial journal integrity check failed at record {e.Seq}; refusing without any command", null);
            if (i == 0 && e.Kind != "ENTRY_VALIDATED")
                return Terminal([], "journal-corrupt", "trial journal does not start with ENTRY_VALIDATED; refusing without any command", null);

            bool ok;
            switch (e.Kind)
            {
                case "ENTRY_VALIDATED":
                    ok = !completed && e.Detail.StartsWith("entry=", StringComparison.Ordinal);
                    break;
                case "INTENT_WRITE":
                    ok = pendingWrite is null && writeIdx < transitions.Count && !intentSave
                        && e.Detail == IntentWriteDetail(transitions[writeIdx]);
                    if (ok) pendingWrite = writeIdx;
                    break;
                case "RESULT_WRITE":
                    ok = pendingWrite is not null && writeIdx < transitions.Count
                        && e.Detail == ResultWriteDetail(transitions[writeIdx]);
                    if (ok) { pendingWrite = null; writeIdx++; }
                    break;
                case "INTENT_SAVE":
                    ok = writeIdx == transitions.Count && pendingWrite is null && !intentSave
                        && e.Detail == IntentSaveDetail(transitions.Count);
                    if (ok) intentSave = true;
                    break;
                case "RESULT_SAVE":
                    ok = intentSave && !resultSave && e.Detail == "outcome=SaveSent";
                    if (ok) resultSave = true;
                    break;
                case "RESULT_BOOT":
                    ok = resultSave && !resultBoot && e.Detail == "snapshot=testset";
                    if (ok) resultBoot = true;
                    break;
                case "RESULT_POWER":
                    ok = resultBoot && !resultPower && e.Detail == "snapshot=testset";
                    if (ok) resultPower = true;
                    break;
                case "INTENT_RESTORE":
                    int expectedRestore = transitions.Count - 1 - restoreIdx;
                    ok = (resultPower
                            || (_plan.IsRamOnly && writeIdx == transitions.Count && !intentSave && !intentSave2))
                        && pendingRestore is null && restoreIdx < transitions.Count
                        && e.Detail == IntentRestoreDetail(transitions[expectedRestore]);
                    if (ok) pendingRestore = expectedRestore;
                    break;
                case "RESULT_RESTORE":
                    int expectedRestore2 = transitions.Count - 1 - restoreIdx;
                    ok = pendingRestore == expectedRestore2
                        && e.Detail == ResultRestoreDetail(transitions[expectedRestore2]);
                    if (ok) { pendingRestore = null; restoreIdx++; }
                    break;
                case "INTENT_SAVE2":
                    ok = restoreIdx == transitions.Count && pendingRestore is null && !intentSave2
                        && e.Detail == IntentSave2Detail(transitions.Count);
                    if (ok) intentSave2 = true;
                    break;
                case "RESULT_SAVE2":
                    ok = intentSave2 && !resultSave2 && e.Detail == "outcome=SaveSent";
                    if (ok) resultSave2 = true;
                    break;
                case "RESULT_BOOT2":
                    ok = resultSave2 && !resultBoot2 && e.Detail == "snapshot=baseline";
                    if (ok) resultBoot2 = true;
                    break;
                case "RESULT_POWER2":
                    ok = resultBoot2 && !resultPower2 && e.Detail == "snapshot=baseline";
                    if (ok) resultPower2 = true;
                    break;
                case "COMPLETED":
                    ok = i == _entries.Count - 1
                        && (_plan.IsRamOnly
                            ? restoreIdx == transitions.Count && e.Detail == "ram-only baseline diff=0"
                            : resultPower2 && e.Detail == "final snapshot=baseline diff=0");
                    if (ok) completed = true;
                    break;
                default:
                    ok = false;
                    break;
            }

            if (!ok)
                return Terminal([], "journal-corrupt", $"trial journal stage-order/detail check failed at record {e.Seq} ({e.Kind}); refusing without any command", null);
        }

        if (completed)
            return Terminal([], "already-completed", "trial journal already contains COMPLETED; refusing to resume a completed trial", null);

        if (!ChannelAvailable(out GroupTrialResult unavailable))
            return unavailable;

        SettingsSnapshot baseline = _plan.ToBaselineSnapshot();
        if (!TryCapture(out SettingsSnapshot fresh))
            return Refuse("verify-entry", "entry capture failed; state unchanged, reconnect and retry validation explicitly", retryableUnavailable: true);
        if (!SameIdentity(fresh) || fresh.CompatibilityId != baseline.CompatibilityId)
            return Terminal([], "device-binding", "live device identity/compatibility does not match the marker; stopped, nothing sent", null);

        _sessionGeneration = _channel.SessionGeneration;
        _seenGenerations.Clear();
        if (Guid.TryParse(_resumeMarker!.PreviewGeneration, out Guid markerGen))
            _seenGenerations.Add(markerGen);
        _seenGenerations.Add(_sessionGeneration);
        _writeCount = writeIdx;
        _restoreCount = restoreIdx;
        _saveIntentRecorded = intentSave;
        _save2IntentRecorded = intentSave2;
        _saveGeneration = JournalGeneration("RESULT_SAVE");
        _save2Generation = JournalGeneration("RESULT_SAVE2");

        bool SnapshotIs(SettingsSnapshot expected) => DiffIsZero(expected, fresh);

        if (pendingWrite is not null)
        {
            AppendJournal("ENTRY_VALIDATED", "entry=UncertainWrite", _sessionGeneration);
            return Terminal([], "uncertain-write", "a write INTENT has no RESULT in the journal; outcome uncertain — stopped, NO resend, separate analysis required", null);
        }

        if (intentSave && !resultSave)
        {
            AppendJournal("ENTRY_VALIDATED", "entry=UncertainSave", _sessionGeneration);
            return Terminal([], "uncertain-save", "a Save INTENT has no RESULT in the journal; outcome uncertain — stopped, NO resend, separate analysis required", null);
        }

        if (pendingRestore is not null)
        {
            AppendJournal("ENTRY_VALIDATED", "entry=UncertainRestore", _sessionGeneration);
            return Terminal([], "uncertain-restore", "a restore INTENT has no RESULT in the journal; outcome uncertain — stopped, NO resend, separate analysis required", null);
        }

        if (intentSave2 && !resultSave2)
        {
            AppendJournal("ENTRY_VALIDATED", "entry=UncertainSave2", _sessionGeneration);
            return Terminal([], "uncertain-save2", "a Save#2 INTENT has no RESULT in the journal; outcome uncertain — stopped, NO resend, separate analysis required", null);
        }

        (GroupTrialStage Stage, string Entry) classification;
        if (resultSave2 && !resultBoot2)
        {
            if (!SnapshotIs(baseline))
                return Terminal([], "verify-entry", "journal shows Save#2 sent but snapshot is not baseline; stopped, nothing sent", null);
            classification = (GroupTrialStage.Save2SentAwaitingBootVerify, "Save2Sent");
        }
        else if (resultBoot2 && !resultPower2)
        {
            if (!SnapshotIs(baseline))
                return Terminal([], "verify-entry", "journal shows final boot verified but snapshot is not baseline; stopped, nothing sent", null);
            classification = (GroupTrialStage.FinalBootVerifiedAwaitingPowerCycleVerify, "FinalBootVerified");
        }
        else if (_plan.IsRamOnly && writeIdx == transitions.Count && restoreIdx < transitions.Count && !intentSave)
        {
            if (!SnapshotIs(_plan.RestoreProgressiveSnapshot(restoreIdx)))
                return Terminal([], "verify-entry", "snapshot does not match the RAM-only restore progress; stopped, nothing sent", null);
            classification = (restoreIdx == 0 ? GroupTrialStage.WrittenAwaitingSave : GroupTrialStage.Restoring, "RamRestoreProgress");
        }
        else if (writeIdx == transitions.Count && !intentSave)
        {
            if (!SnapshotIs(_plan.ProgressiveSnapshot(writeIdx)))
                return Terminal([], "verify-entry", "snapshot does not match the fully written group state; stopped, nothing sent", null);
            classification = (GroupTrialStage.WrittenAwaitingSave, "WrittenAwaitingSave");
        }
        else if (resultSave && !resultBoot)
        {
            if (!SnapshotIs(_plan.ProgressiveSnapshot(transitions.Count)))
                return Terminal([], "verify-entry", "journal shows Save sent but snapshot is not the test state; stopped, nothing sent", null);
            classification = (GroupTrialStage.SaveSentAwaitingBootVerify, "SaveSent");
        }
        else if (resultBoot && !resultPower)
        {
            if (!SnapshotIs(_plan.ProgressiveSnapshot(transitions.Count)))
                return Terminal([], "verify-entry", "journal shows boot verified but snapshot is not the test state; stopped, nothing sent", null);
            classification = (GroupTrialStage.BootVerifiedAwaitingPowerCycleVerify, "BootVerified");
        }
        else if (resultPower && restoreIdx < transitions.Count)
        {
            if (!SnapshotIs(_plan.RestoreProgressiveSnapshot(restoreIdx)))
                return Terminal([], "verify-entry", "snapshot does not match the journal restore progress; stopped, nothing sent", null);
            classification = (restoreIdx == 0 ? GroupTrialStage.PersistedConfirmed : GroupTrialStage.Restoring, "PersistedConfirmed");
        }
        else if (restoreIdx == transitions.Count && !intentSave2)
        {
            if (!SnapshotIs(baseline))
                return Terminal([], "verify-entry", "journal shows restore complete but snapshot is not baseline; stopped, nothing sent", null);
            classification = (GroupTrialStage.RestoredAwaitingSave2, "RestoredAwaitingSave2");
        }
        else if (writeIdx < transitions.Count)
        {
            if (!SnapshotIs(_plan.ProgressiveSnapshot(writeIdx)))
                return Terminal([], "verify-entry", "snapshot does not match journal write progress; stopped, nothing sent", null);
            classification = (writeIdx == 0 ? GroupTrialStage.Previewed : GroupTrialStage.Writing, writeIdx == 0 ? "FreshBaseline" : $"Writing{writeIdx}");
        }
        else
        {
            return Terminal([], "verify-entry", "journal/snapshot combination is not a resumable entry state; stopped, nothing sent", null);
        }

        _entryKind = classification.Entry;
        _stage = classification.Stage;
        if (!AppendJournal("ENTRY_VALIDATED", $"entry={classification.Entry}", _sessionGeneration))
            return Terminal([], "journal", "entry validation journal append failed; stopped, nothing sent", null);
        return Ok([], "entry-validated",
            $"entry state {classification.Entry} (journal writes={writeIdx}, restores={restoreIdx}) validated against marker identity and snapshot; continuation permitted only from this state",
            entryKind: classification.Entry, plan: _plan);
    }

    public GroupTrialResult WriteNext(GroupTrialPlan plan, GroupSaveApproval approval)
    {
        lock (_sync)
            return WriteNextCore(plan, approval);
    }

    private GroupTrialResult WriteNextCore(GroupTrialPlan plan, GroupSaveApproval approval)
    {
        var results = new List<SettingsWriteResult>();
        if (!BoundPlan(plan, out GroupTrialResult? refused))
            return refused!;
        if (_stage == GroupTrialStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing sent");
        if (_stage is not (GroupTrialStage.Previewed or GroupTrialStage.Writing))
            return Refuse("stage", $"write requires Previewed/Writing, current stage is {_stage}");
        if (_writeCount >= _plan!.Transitions.Count)
            return Refuse("stage", "all group writes already done");
        GroupTrialTransition t = _plan.Transitions[_writeCount];
        if (!Approved(approval, _plan.FieldWriteHash(t)))
            return Refuse("owner-approval", $"separate approval for write of {t.Field}[{t.Index}] is required; nothing sent");
        string[] missing = [.. RequiredSafetyAttestationsFor(_plan.Kind)
            .Where(c => !_plan.SafetyAttestations.Contains(c, StringComparer.Ordinal))];
        if (missing.Length > 0)
            return Refuse("safety-attestation", $"missing required safety attestations: {string.Join(", ", missing)}; nothing sent");
        if (_channel.SessionGeneration != _sessionGeneration)
            return Refuse("session-binding", "channel generation changed since preview/entry; stopped without sending", terminal: true);

        if (!AppendJournal("INTENT_WRITE", IntentWriteDetail(t), _channel.SessionGeneration))
            return Refuse("journal", "write INTENT could not be recorded; nothing sent");

        var writer = NewWriter(t.Field, t.Index, t.From, t.To);
        using IDisposable? lease = writer.TryAcquireExclusiveScope();
        if (lease is null)
            return Refuse("busy", "another modifying operation holds the channel gate; write refused as Busy (intent recorded, no packet sent by this attempt)");

        SettingsSnapshot baseline = _plan.ToBaselineSnapshot();
        if (!TryCapture(out SettingsSnapshot fresh))
            return Terminal(results, "write-revalidation", "pre-write capture failed after INTENT; stopped, outcome uncertain", null);
        if (!SameIdentity(fresh))
            return Terminal(results, "device-binding", "live device identity does not match the plan; stopped, no write attempted", null);
        if (!DiffIsZero(_plan.ProgressiveSnapshot(_writeCount), fresh))
            return Terminal(results, "write-revalidation", "live snapshot differs from the expected progressive state; stopped, no write attempted", null);

        SettingsWriteResult result = writer.WriteForCycle(fresh, t.Field, t.Index, t.To, isRestore: false);
        results.Add(result);
        if (result.Outcome != SettingsWriteOutcome.AppliedVerified)
            return Terminal(results, "write-field", $"write {t.Field}[{t.Index}] outcome {result.Outcome}: {result.Detail}; stopped, no Save", null);

        if (!TryCapture(out SettingsSnapshot after) || !DiffIsZero(_plan.ProgressiveSnapshot(_writeCount + 1), after))
            return Terminal(results, "verify-write", $"post-write full snapshot differs from expected progressive state after {t.Field}[{t.Index}]; stopped, no Save", null);

        if (!AppendJournal("RESULT_WRITE", ResultWriteDetail(t), _channel.SessionGeneration))
            return Terminal(results, "journal-result", "write verified but RESULT_WRITE could not be recorded; stopped (future entry will be uncertain), no Save", null);

        var receipt = new GroupTrialWriteReceipt(
            _plan.ApprovalHash, "write", t.Field, t.Index, t.From, t.To,
            _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _channel.SessionGeneration);
        _writeCount++;
        _stage = _writeCount == _plan.Transitions.Count ? GroupTrialStage.WrittenAwaitingSave : GroupTrialStage.Writing;
        return Ok(results, "written-field",
            $"{t.Field}[{t.Index}] {t.From}->{t.To} AppliedVerified, full snapshot = progressive state {_writeCount}/{_plan.Transitions.Count} (all 93 checked)",
            writeReceipt: receipt);
    }

    public GroupTrialResult SaveCommon(GroupTrialPlan plan, GroupSaveApproval approval)
    {
        lock (_sync)
            return SaveCommonCore(plan, approval);
    }

    private GroupTrialResult SaveCommonCore(GroupTrialPlan plan, GroupSaveApproval approval)
    {
        if (!BoundPlan(plan, out GroupTrialResult? refused))
            return refused!;
        if (_stage == GroupTrialStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing sent");
        if (_plan!.IsRamOnly)
            return Refuse("stage", "Save is forbidden for RAM-only plans");
        if (_stage != GroupTrialStage.WrittenAwaitingSave)
            return Refuse("stage", $"Save requires WrittenAwaitingSave, current stage is {_stage}");
        if (!Approved(approval, _plan!.Save1ApprovalHash))
            return Refuse("owner-approval", "separate Save approval of the exact stage hash is required; nothing sent");
        if (_channel.SessionGeneration != _sessionGeneration)
            return Terminal([], "session-binding", "connection generation changed since preview/entry; Save refused, stopped, nothing sent", null);

        if (!_saveIntentRecorded)
        {
            if (!AppendJournal("INTENT_SAVE", IntentSaveDetail(_plan.Transitions.Count), _channel.SessionGeneration))
                return Refuse("journal", "Save INTENT could not be recorded; nothing sent");
            _saveIntentRecorded = true;
        }

        Guid generationAtSend = _channel.SessionGeneration;
        SaveResult save = new SettingsSaveSession(_channel).SendSaveAfterVerifySet(
            _plan.ToBaselineSnapshot(), [.. _plan.Transitions.Select(t => new ExpectedPersistedValue(t.Field, t.Index, t.To))]);
        if (save.Outcome == SaveOutcome.Busy)
            return Refuse("busy", $"Save rejected as Busy ({save.Detail}); intent recorded, nothing sent", save);
        if (save.Outcome != SaveOutcome.SaveSent)
            return Terminal([], "save-send", $"Save outcome {save.Outcome}: {save.Detail}; stopped, no retry", save);

        if (!AppendJournal("RESULT_SAVE", "outcome=SaveSent", generationAtSend))
            return Terminal([], "journal-result", "Save sent but RESULT_SAVE could not be recorded; stopped (future entry will be uncertain-save)", save);

        _saveGeneration = generationAtSend;
        _saveReceipt = new DeferredSaveReceipt(
            _plan.ApprovalHash, "Save#1", _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, generationAtSend);
        _stage = GroupTrialStage.SaveSentAwaitingBootVerify;
        return Ok([], "save-sent-awaiting-boot-verify",
            "common Save sent exactly once; awaiting boot verification on a new generation",
            save: save, saveReceipt: _saveReceipt);
    }

    public GroupTrialResult VerifyBoot(
        GroupTrialPlan plan, GroupSaveVerificationAttestation attestation, DeferredSaveReceipt? saveReceipt)
    {
        lock (_sync)
            return VerifyBootCore(plan, attestation, saveReceipt);
    }

    private GroupTrialResult VerifyBootCore(
        GroupTrialPlan plan, GroupSaveVerificationAttestation attestation, DeferredSaveReceipt? saveReceipt)
    {
        if (!BoundPlan(plan, out GroupTrialResult? refused))
            return refused!;
        if (_stage == GroupTrialStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing verified");
        if (_stage != GroupTrialStage.SaveSentAwaitingBootVerify)
            return Refuse("stage", $"boot verification requires SaveSentAwaitingBootVerify, current stage is {_stage}");
        if (attestation is null || !attestation.OwnerConfirmed)
            return Refuse("attestation", "owner confirmation of the Save-initiated reboot is required");
        if (!SaveReceiptMatches(saveReceipt, _saveReceipt))
            return Refuse("save-receipt", "no valid Save receipt bound to this plan");
        Guid previous = _saveReceipt?.GenerationAtSend ?? _saveGeneration!.Value;
        if (_channel.SessionGeneration == previous)
            return Terminal([], "generation", "connection generation unchanged since Save; reboot not evidenced; stopped", null);
        if (!ChannelAvailable(out GroupTrialResult unavailable))
            return unavailable;

        if (!TryCapture(out SettingsSnapshot fresh))
            return Refuse("verify-boot", "boot capture failed; state unchanged, reconnect and retry explicitly", retryableUnavailable: true);
        if (!SameIdentity(fresh) || !DiffIsZero(_plan!.ProgressiveSnapshot(_plan.Transitions.Count), fresh))
            return Terminal([], "verify-boot", "boot snapshot is not the full test state or identity mismatches; stopped", null);

        if (!AppendJournal("RESULT_BOOT", "snapshot=testset diff=group", _channel.SessionGeneration))
            return Terminal([], "journal-result", "boot verification passed but RESULT_BOOT could not be recorded; stopped", null);

        var receipt = new DeferredPersistedReceipt(
            _plan.PlanHash, "group-boot-test-verified", _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _channel.SessionGeneration);
        _bootReceipt = receipt;
        _stage = GroupTrialStage.BootVerifiedAwaitingPowerCycleVerify;
        return Ok([], "boot-verified", "test group verified after Save reboot (identity + full snapshot)", persistedReceipt: receipt);
    }

    public GroupTrialResult VerifyPower(
        GroupTrialPlan plan, GroupSaveVerificationAttestation attestation, DeferredPersistedReceipt? bootReceipt)
    {
        lock (_sync)
            return VerifyPowerCore(plan, attestation, bootReceipt);
    }

    private GroupTrialResult VerifyPowerCore(
        GroupTrialPlan plan, GroupSaveVerificationAttestation attestation, DeferredPersistedReceipt? bootReceipt)
    {
        if (!BoundPlan(plan, out GroupTrialResult? refused))
            return refused!;
        if (_stage == GroupTrialStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing verified");
        if (_stage != GroupTrialStage.BootVerifiedAwaitingPowerCycleVerify)
            return Refuse("stage", $"power verification requires BootVerifiedAwaitingPowerCycleVerify, current stage is {_stage}");
        if (attestation is null || !attestation.OwnerConfirmed)
            return Refuse("attestation", "separate owner confirmation of the full power-off/on cycle is required");
        if (!PersistedMatches(bootReceipt, _bootReceipt, "group-boot-test-verified"))
            return Refuse("persisted-receipt", "no valid boot-verification receipt bound to this plan");
        if (_channel.SessionGeneration == _bootReceipt!.GenerationAtVerify)
            return Terminal([], "generation", "connection generation unchanged since boot verification; power cycle not evidenced; stopped", null);
        if (!ChannelAvailable(out GroupTrialResult unavailable))
            return unavailable;

        if (!TryCapture(out SettingsSnapshot fresh))
            return Refuse("verify-power", "power verification capture failed; state unchanged, reconnect and retry explicitly", retryableUnavailable: true);
        if (!SameIdentity(fresh) || !DiffIsZero(_plan!.ProgressiveSnapshot(_plan.Transitions.Count), fresh))
            return Terminal([], "verify-power", "power-cycle snapshot is not the test state or identity mismatches; stopped, no restore", null);

        if (!AppendJournal("RESULT_POWER", "snapshot=testset diff=group", _channel.SessionGeneration))
            return Terminal([], "journal-result", "power verification passed but RESULT_POWER could not be recorded; stopped", null);

        var receipt = new DeferredPersistedReceipt(
            _plan.PlanHash, "group-power-test-verified", _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _channel.SessionGeneration);
        _powerReceipt = receipt;
        _stage = GroupTrialStage.PersistedConfirmed;
        return Ok([], "persisted-confirmed", "test group confirmed persisted after reboot and full power cycle; restore now permitted field by field", persistedReceipt: receipt);
    }

    public GroupTrialResult RestoreNext(GroupTrialPlan plan, GroupSaveApproval approval)
    {
        lock (_sync)
            return RestoreNextCore(plan, approval);
    }

    private GroupTrialResult RestoreNextCore(GroupTrialPlan plan, GroupSaveApproval approval)
    {
        var results = new List<SettingsWriteResult>();
        if (!BoundPlan(plan, out GroupTrialResult? refused))
            return refused!;
        if (_stage == GroupTrialStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing sent");
        if (_plan!.IsRamOnly)
        {
            if (_stage is not (GroupTrialStage.WrittenAwaitingSave or GroupTrialStage.Restoring))
                return Refuse("stage", $"RAM-only restore requires WrittenAwaitingSave/Restoring, current stage is {_stage}");
        }
        else if (_stage is not (GroupTrialStage.PersistedConfirmed or GroupTrialStage.Restoring))
            return Refuse("stage", $"restore requires PersistedConfirmed/Restoring, current stage is {_stage}");
        if (_restoreCount >= _plan!.Transitions.Count)
            return Refuse("stage", "all restores already done");
        GroupTrialTransition t = _plan.Transitions[_plan.Transitions.Count - 1 - _restoreCount];
        if (!Approved(approval, _plan.FieldRestoreHash(t)))
            return Refuse("owner-approval", $"separate approval for restore of {t.Field}[{t.Index}] is required; nothing sent");

        if (!AppendJournal("INTENT_RESTORE", IntentRestoreDetail(t), _channel.SessionGeneration))
            return Refuse("journal", "restore INTENT could not be recorded; nothing sent");

        var writer = NewWriter(t.Field, t.Index, t.To, t.From);
        using IDisposable? lease = writer.TryAcquireExclusiveScope();
        if (lease is null)
            return Refuse("busy", "another modifying operation holds the channel gate; restore refused as Busy (intent recorded, no packet sent by this attempt)");

        if (!TryCapture(out SettingsSnapshot fresh))
            return Terminal(results, "restore-revalidation", "pre-restore capture failed after INTENT; stopped, outcome uncertain", null);
        if (!SameIdentity(fresh))
            return Terminal(results, "device-binding", "live device identity does not match the plan; stopped, no restore attempted", null);
        if (!DiffIsZero(_plan.RestoreProgressiveSnapshot(_restoreCount), fresh))
            return Terminal(results, "restore-revalidation", "live snapshot differs from expected restore progress; stopped, no restore attempted", null);

        SettingsWriteResult result = writer.RestoreForCycle(fresh, t.Field, t.Index, t.From);
        results.Add(result);
        if (result.Outcome != SettingsWriteOutcome.AppliedVerified)
            return Terminal(results, "restore-field", $"restore {t.Field}[{t.Index}] outcome {result.Outcome}: {result.Detail}; stopped, no Save", null);

        if (!TryCapture(out SettingsSnapshot after) || !DiffIsZero(_plan.RestoreProgressiveSnapshot(_restoreCount + 1), after))
            return Terminal(results, "verify-restore", "post-restore snapshot differs from expected progressive state; stopped, no Save", null);

        if (!AppendJournal("RESULT_RESTORE", ResultRestoreDetail(t), _channel.SessionGeneration))
            return Terminal(results, "journal-result", "restore verified but RESULT_RESTORE could not be recorded; stopped (future entry will be uncertain), no Save", null);

        var receipt = new GroupTrialWriteReceipt(
            _plan.ApprovalHash, "restore", t.Field, t.Index, t.To, t.From,
            _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _channel.SessionGeneration);
        _lastRestoreReceipt = receipt;
        _lastRestoreGeneration = _channel.SessionGeneration;
        _restoreCount++;
        _stage = _restoreCount == _plan.Transitions.Count ? GroupTrialStage.RestoredAwaitingSave2 : GroupTrialStage.Restoring;
        return Ok(results, "restored-field", $"{t.Field}[{t.Index}] {t.To}->{t.From} AppliedVerified, full snapshot = restore progress {_restoreCount}/{_plan.Transitions.Count}", writeReceipt: receipt);
    }

    /// <summary>RAM-only completion: after the last verified restore (stage
    /// RestoredAwaitingSave2 reused as "restores done"), re-verify baseline diff=0
    /// and journal COMPLETED. No Save is ever sent for RAM-only plans.</summary>
    public GroupTrialResult CompleteRamOnly(GroupTrialPlan plan, GroupSaveApproval approval)
    {
        lock (_sync)
        {
            if (!BoundPlan(plan, out GroupTrialResult? refused))
                return refused!;
            if (!_plan!.IsRamOnly)
                return Refuse("stage", "CompleteRamOnly requires a RAM-only plan");
            if (_stage == GroupTrialStage.Stopped)
                return Refuse("stopped", "operation is stopped; nothing sent");
            if (_stage != GroupTrialStage.RestoredAwaitingSave2)
                return Refuse("stage", $"RAM-only completion requires all restores done, current stage is {_stage}");
            if (_restoreCount != _plan.Transitions.Count)
                return Refuse("stage", "RAM-only completion requires every restore verified");
            if (!Approved(approval, _plan.RamCompleteHash))
                return Refuse("owner-approval", "separate approval of the RAM-complete stage hash is required; nothing sent");
            if (_channel.SessionGeneration != _sessionGeneration)
                return Terminal([], "session-binding", "channel generation changed since preview/entry; stopped without sending", null);
            if (!TryCapture(out SettingsSnapshot fresh))
                return Refuse("verify-ram-complete", "final RAM-only capture failed; state unchanged, reconnect and retry explicitly", retryableUnavailable: true);
            if (!SameIdentity(fresh) || !DiffIsZero(_plan.ToBaselineSnapshot(), fresh))
                return Terminal([], "verify-ram-complete", "final snapshot is not baseline or identity mismatches; stopped", null);
            if (!AppendJournal("COMPLETED", "ram-only baseline diff=0", _channel.SessionGeneration))
                return Terminal([], "journal-result", "RAM-only completion passed but COMPLETED could not be journaled; stopped, marker preserved", null);
            _stage = GroupTrialStage.Completed;
            return Ok([], "ram-completed",
                "RAM-only trial completed at baseline (diff=0); no Save was sent and no persistence is claimed");
        }
    }

    public GroupTrialResult SendSave2(GroupTrialPlan plan, GroupSaveApproval approval)
    {
        lock (_sync)
            return SendSave2Core(plan, approval);
    }

    private GroupTrialResult SendSave2Core(GroupTrialPlan plan, GroupSaveApproval approval)
    {
        if (!BoundPlan(plan, out GroupTrialResult? refused))
            return refused!;
        if (_stage == GroupTrialStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing sent");
        if (_plan!.IsRamOnly)
            return Refuse("stage", "Save#2 is forbidden for RAM-only plans; use CompleteRamOnly");
        if (_stage != GroupTrialStage.RestoredAwaitingSave2)
            return Refuse("stage", $"Save#2 requires RestoredAwaitingSave2, current stage is {_stage}");
        if (!Approved(approval, _plan!.Save2ApprovalHash))
            return Refuse("owner-approval", "separate Save#2 approval of the exact stage hash is required; nothing sent");
        if (_lastRestoreGeneration.HasValue && _channel.SessionGeneration != _lastRestoreGeneration.Value)
            return Terminal([], "session-binding", "connection generation changed since the verified restore; Save#2 refused, stopped, nothing sent", null);

        if (!_save2IntentRecorded)
        {
            if (!AppendJournal("INTENT_SAVE2", IntentSave2Detail(_plan.Transitions.Count), _channel.SessionGeneration))
                return Refuse("journal", "Save#2 INTENT could not be recorded; nothing sent");
            _save2IntentRecorded = true;
        }

        Guid generationAtSend = _channel.SessionGeneration;
        SaveResult save = new SettingsSaveSession(_channel).SendSaveAfterVerifySet(
            _plan.ToBaselineSnapshot(),
            [.. _plan.Transitions.Select(t => new ExpectedPersistedValue(t.Field, t.Index, t.From))]);
        if (save.Outcome == SaveOutcome.Busy)
            return Refuse("busy", $"Save#2 rejected as Busy ({save.Detail}); intent recorded, nothing sent", save);
        if (save.Outcome != SaveOutcome.SaveSent)
            return Terminal([], "save2-send", $"Save#2 outcome {save.Outcome}: {save.Detail}; stopped, no retry", save);

        if (!AppendJournal("RESULT_SAVE2", "outcome=SaveSent", generationAtSend))
            return Terminal([], "journal-result", "Save#2 sent but RESULT_SAVE2 could not be recorded; stopped (future entry will be uncertain-save2)", save);

        _save2Generation = generationAtSend;
        _save2Receipt = new DeferredSaveReceipt(
            _plan.ApprovalHash, "Save#2", _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, generationAtSend);
        _stage = GroupTrialStage.Save2SentAwaitingBootVerify;
        return Ok([], "save2-sent-awaiting-boot-verify",
            "common Save#2 sent exactly once; awaiting baseline boot verification, then a separate full power cycle",
            save: save, saveReceipt: _save2Receipt);
    }

    public GroupTrialResult VerifyFinalBoot(
        GroupTrialPlan plan, GroupSaveVerificationAttestation attestation, DeferredSaveReceipt? saveReceipt)
    {
        lock (_sync)
            return VerifyFinalBootCore(plan, attestation, saveReceipt);
    }

    private GroupTrialResult VerifyFinalBootCore(
        GroupTrialPlan plan, GroupSaveVerificationAttestation attestation, DeferredSaveReceipt? saveReceipt)
    {
        if (!BoundPlan(plan, out GroupTrialResult? refused))
            return refused!;
        if (_stage == GroupTrialStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing verified");
        if (_stage != GroupTrialStage.Save2SentAwaitingBootVerify)
            return Refuse("stage", $"final boot verification requires Save2SentAwaitingBootVerify, current stage is {_stage}");
        if (attestation is null || !attestation.OwnerConfirmed)
            return Refuse("attestation", "owner confirmation of the Save#2-initiated reboot is required");
        if (!SaveReceiptMatches(saveReceipt, _save2Receipt))
            return Refuse("save-receipt", "no valid Save#2 receipt bound to this plan");
        Guid previous = _save2Receipt?.GenerationAtSend ?? _save2Generation!.Value;
        if (_channel.SessionGeneration == previous)
            return Terminal([], "generation", "connection generation unchanged since Save#2; reboot not evidenced; stopped", null);
        if (!ChannelAvailable(out GroupTrialResult unavailable))
            return unavailable;

        if (!TryCapture(out SettingsSnapshot fresh))
            return Refuse("verify-final-boot", "final boot capture failed; state unchanged, reconnect and retry explicitly", retryableUnavailable: true);
        if (!SameIdentity(fresh) || !DiffIsZero(_plan!.ToBaselineSnapshot(), fresh))
            return Terminal([], "verify-final-boot", "final boot snapshot is not baseline or identity mismatches; stopped", null);

        if (!AppendJournal("RESULT_BOOT2", "snapshot=baseline", _channel.SessionGeneration))
            return Terminal([], "journal-result", "final boot verification passed but RESULT_BOOT2 could not be recorded; stopped", null);

        var receipt = new DeferredPersistedReceipt(
            _plan.PlanHash, "group-final-boot-baseline-verified", _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _channel.SessionGeneration);
        _finalBootReceipt = receipt;
        _stage = GroupTrialStage.FinalBootVerifiedAwaitingPowerCycleVerify;
        return Ok([], "final-boot-verified",
            "baseline (diff=0) verified after Save#2 reboot on a new generation; NOT complete: separate full power-cycle verification still required",
            persistedReceipt: receipt);
    }

    public GroupTrialResult VerifyFinalPower(
        GroupTrialPlan plan, GroupSaveVerificationAttestation attestation, DeferredPersistedReceipt? bootReceipt)
    {
        lock (_sync)
            return VerifyFinalPowerCore(plan, attestation, bootReceipt);
    }

    private GroupTrialResult VerifyFinalPowerCore(
        GroupTrialPlan plan, GroupSaveVerificationAttestation attestation, DeferredPersistedReceipt? bootReceipt)
    {
        if (!BoundPlan(plan, out GroupTrialResult? refused))
            return refused!;
        if (_stage == GroupTrialStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing verified");
        if (_stage != GroupTrialStage.FinalBootVerifiedAwaitingPowerCycleVerify)
            return Refuse("stage", $"final power verification requires FinalBootVerifiedAwaitingPowerCycleVerify, current stage is {_stage}");
        if (attestation is null || !attestation.OwnerConfirmed)
            return Refuse("attestation", "separate owner confirmation of the full power-off/on cycle is required; not completed");
        if (!PersistedMatches(bootReceipt, _finalBootReceipt, "group-final-boot-baseline-verified"))
            return Refuse("persisted-receipt", "no valid final-boot receipt bound to this plan");
        if (_channel.SessionGeneration == _finalBootReceipt!.GenerationAtVerify)
            return Terminal([], "generation", "connection generation unchanged since final boot verification; separate power cycle not evidenced; stopped, not completed", null);
        if (!ChannelAvailable(out GroupTrialResult unavailable))
            return unavailable;

        if (!TryCapture(out SettingsSnapshot fresh))
            return Refuse("verify-final", "final capture failed; state unchanged, reconnect and retry explicitly", retryableUnavailable: true);
        if (!SameIdentity(fresh) || !DiffIsZero(_plan!.ToBaselineSnapshot(), fresh))
            return Terminal([], "verify-final", "final snapshot is not baseline or identity mismatches; stopped, not completed", null);

        if (!AppendJournal("COMPLETED", "final snapshot=baseline diff=0 after Save#2 reboot and full power cycle", _channel.SessionGeneration))
            return Terminal([], "journal-result", "final verification passed but COMPLETED could not be journaled; stopped, marker preserved", null);

        var receipt = new DeferredPersistedReceipt(
            _plan.PlanHash, "group-final-power-baseline-verified", _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _channel.SessionGeneration);
        _stage = GroupTrialStage.Completed;
        return Ok([], "completed",
            "baseline verified after Save#2 reboot and after a separate owner-confirmed full power-off/on cycle; group trial complete — driver may now remove the marker",
            persistedReceipt: receipt);
    }

    public void AttachChannel(IFFBeastChannel channel)
    {
        lock (_sync)
            AttachChannelCore(channel);
    }

    private void AttachChannelCore(IFFBeastChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (_stage is not (GroupTrialStage.SaveSentAwaitingBootVerify
            or GroupTrialStage.BootVerifiedAwaitingPowerCycleVerify
            or GroupTrialStage.Save2SentAwaitingBootVerify
            or GroupTrialStage.FinalBootVerifiedAwaitingPowerCycleVerify))
        {
            throw new InvalidOperationException(
                $"Channel cannot be attached in stage {_stage}; attachment is only for awaiting-verification stages.");
        }

        HidDeviceCandidate candidate = channel.Candidate;
        bool strictCandidate = candidate.VendorId == HidTransportConstants.VendorId
            && candidate.ProductId == HidTransportConstants.ProductId
            && candidate.UsagePage == HidTransportConstants.VendorUsagePage
            && candidate.Usage == HidTransportConstants.VendorUsage
            && candidate.MaxInputReportLength == HidTransportConstants.ApiBufferLength
            && candidate.MaxOutputReportLength == HidTransportConstants.ApiBufferLength
            && candidate.MaxFeatureReportLength == HidTransportConstants.ApiBufferLength;
        if (!strictCandidate)
            throw new ArgumentException("Attached channel is not a strict FFBeast vendor candidate (VID/PID/usage/caps); refused.", nameof(channel));

        if (!_seenGenerations.Add(channel.SessionGeneration))
            throw new ArgumentException("Attached channel generation was already seen by this group operation; generations must be unique across channel replacements.", nameof(channel));

        _channel = channel;
    }

    private static GroupTrialPlan PlanFromMarker(GroupTrialMarker marker)
    {
        if (!Enum.TryParse<GroupTrialKind>(marker.GroupName, out GroupTrialKind kind))
            throw new ArgumentException($"Marker group name '{marker.GroupName}' is not a known group trial kind.", nameof(marker));
        bool ramOnly = kind is GroupTrialKind.LightB or GroupTrialKind.LightMotionProbe;
        return new GroupTrialPlan(
            kind, marker.WaveId,
            [.. marker.Transitions.Select(t => new GroupTrialTransition(t.Field, t.Index, t.From, t.To))],
            marker.Tuple, marker.IsRegistered, marker.DeviceSerialFingerprint, marker.DeviceIdFingerprint,
            Guid.TryParse(marker.PreviewGeneration, out Guid gen) ? gen : Guid.Empty,
            [], marker.BaselineValues, marker.PlanHash,
            GroupTrialPlan.StageHash(marker.PlanHash, "save"), GroupTrialPlan.StageHash(marker.PlanHash, "save2"),
            ramOnly);
    }

    private bool AppendJournal(string kind, string detail, Guid? generation)
    {
        if (_journalStore is null)
            return false;
        long seq = _entries.Count == 0 ? 1 : _entries[^1].Seq + 1;
        var entry = new DeferredTrialJournalEntry(
            seq, kind, _plan?.ApprovalHash ?? _resumeMarker?.PlanHash ?? "", generation?.ToString(), detail,
            DateTime.UtcNow.ToString("O"));
        try
        {
            _journalStore.Append(entry);
        }
        catch (Exception)
        {
            return false;
        }

        _entries.Add(entry);
        return true;
    }

    private Guid? JournalGeneration(string kind)
        => _entries.LastOrDefault(e => e.Kind == kind) is { } entry
            && Guid.TryParse(entry.Generation, out Guid generation)
            ? generation
            : null;

    private static string IntentWriteDetail(GroupTrialTransition t) => $"transition={t.Field}[{t.Index}] {t.From}->{t.To}";
    private static string ResultWriteDetail(GroupTrialTransition t) => $"field={t.Field}:{t.Index} outcome=AppliedVerified";
    private static string IntentRestoreDetail(GroupTrialTransition t) => $"transition={t.Field}[{t.Index}] {t.To}->{t.From} restore";
    private static string ResultRestoreDetail(GroupTrialTransition t) => $"field={t.Field}:{t.Index} outcome=AppliedVerified";
    private static string IntentSaveDetail(int count) => $"fields={count} intent=testset";
    private static string IntentSave2Detail(int count) => $"fields={count} intent=baseline";

    private SettingsWriter NewWriter(FieldId field, int index, long from, long to)
        => new(_channel, _compatibility, BuildTrial(),
            new ExactTransitionConfirmation(field, index, from, to, _channel, _confirmation), _operationJournal);

    /// <summary>D06 confirmation bound to one exact transition and the current
    /// channel generation; the per-field typed stage approval in the driver is
    /// the owner decision, this callback re-checks it against the writer request.
    /// An externally supplied confirmation (future UI) is consulted in addition.</summary>
    private sealed class ExactTransitionConfirmation(
        FieldId field, int index, long from, long to, IFFBeastChannel channel,
        ISettingsConfirmation? inner) : ISettingsConfirmation
    {
        public ConfirmationDecision Confirm(ConfirmationRequest request)
        {
            bool exact = request.Field == field && request.Index == index
                && request.From == from && request.To == to
                && request.Generation == channel.SessionGeneration;
            if (!exact)
                return ConfirmationDecision.Denied;
            return inner is null ? ConfirmationDecision.Granted : inner.Confirm(request);
        }
    }

    private TrialAdmission BuildTrial()
    {
        var transitions = new List<AuthorizedWriteTransition>();
        foreach (GroupTrialTransition t in _plan!.Transitions)
        {
            transitions.Add(new AuthorizedWriteTransition(t.Field, t.Index, t.From, t.To, false));
            transitions.Add(new AuthorizedWriteTransition(t.Field, t.Index, t.To, t.From, true));
        }

        return new TrialAdmission(_plan.WaveId, _plan.Tuple, _plan.IsRegistered, transitions);
    }

    private bool BoundPlan(GroupTrialPlan? plan, out GroupTrialResult? refused)
    {
        if (_plan is null || plan is null || !ReferenceEquals(plan, _plan))
        {
            refused = Refuse("session-binding", "plan was not previewed/validated in this live operation session; nothing sent");
            return false;
        }

        refused = null;
        return true;
    }

    private bool ChannelAvailable(out GroupTrialResult unavailable)
    {
        if (!_channel.IsConnected || _channel.HasTerminalDisconnect)
        {
            unavailable = Refuse("verify-unavailable", "channel unavailable for verification; state unchanged, reconnect and retry verification explicitly", retryableUnavailable: true);
            return false;
        }

        unavailable = null!;
        return true;
    }

    private static bool Approved(GroupSaveApproval? approval, string expectedHash)
        => approval is not null && approval.OwnerConfirmed
           && string.Equals(approval.ApprovedHash?.Trim(), expectedHash, StringComparison.OrdinalIgnoreCase);

    private bool SaveReceiptMatches(DeferredSaveReceipt? actual, DeferredSaveReceipt? expected)
    {
        if (expected is null)
            return actual is null && (_saveGeneration.HasValue || _save2Generation.HasValue);
        return actual is not null
            && actual.PlanHash == expected.PlanHash
            && actual.Label == expected.Label
            && actual.DeviceSerialFingerprint == expected.DeviceSerialFingerprint
            && actual.DeviceIdFingerprint == expected.DeviceIdFingerprint
            && actual.Tuple.Equals(expected.Tuple)
            && actual.GenerationAtSend == expected.GenerationAtSend;
    }

    private bool RestoreReceiptMatches(GroupTrialWriteReceipt? actual)
        => actual is not null && _lastRestoreReceipt is not null
           && actual.PlanHash == _lastRestoreReceipt.PlanHash
           && actual.Label == "restore" && actual.Label == _lastRestoreReceipt.Label
           && actual.Field == _lastRestoreReceipt.Field && actual.Index == _lastRestoreReceipt.Index
           && actual.From == _lastRestoreReceipt.From && actual.To == _lastRestoreReceipt.To
           && actual.DeviceSerialFingerprint == _lastRestoreReceipt.DeviceSerialFingerprint
           && actual.DeviceIdFingerprint == _lastRestoreReceipt.DeviceIdFingerprint
           && actual.Tuple.Equals(_lastRestoreReceipt.Tuple)
           && actual.GenerationAtWrite == _lastRestoreReceipt.GenerationAtWrite;

    private bool PersistedMatches(DeferredPersistedReceipt? actual, DeferredPersistedReceipt? expected, string kind)
        => actual is not null && expected is not null
           && actual.PlanHash == expected.PlanHash
           && actual.Kind == kind && actual.Kind == expected.Kind
           && actual.DeviceSerialFingerprint == expected.DeviceSerialFingerprint
           && actual.DeviceIdFingerprint == expected.DeviceIdFingerprint
           && actual.Tuple.Equals(expected.Tuple)
           && actual.GenerationAtVerify == expected.GenerationAtVerify;

    private bool SameIdentity(SettingsSnapshot fresh)
        => _plan!.DeviceSerialFingerprint is { Length: > 0 }
           && _plan.DeviceIdFingerprint is { Length: > 0 }
           && string.Equals(fresh.DeviceSerialFingerprint, _plan.DeviceSerialFingerprint, StringComparison.Ordinal)
           && string.Equals(fresh.DeviceIdFingerprint, _plan.DeviceIdFingerprint, StringComparison.Ordinal)
           && fresh.Firmware.Equals(_plan.Tuple)
           && fresh.IsRegistered == _plan.IsRegistered;

    private static bool DiffIsZero(SettingsSnapshot expected, SettingsSnapshot actual)
    {
        try
        {
            return SettingsDiffer.Diff(expected, actual).Count == 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private bool TryCapture(out SettingsSnapshot snapshot)
    {
        try
        {
            snapshot = SettingsSnapshot.CaptureFromChannel(_channel);
            return true;
        }
        catch (Exception)
        {
            snapshot = _plan!.ToBaselineSnapshot();
            return false;
        }
    }

    private GroupTrialResult Ok(
        IReadOnlyList<SettingsWriteResult> results, string stage, string detail,
        SaveResult? save = null,
        GroupTrialWriteReceipt? writeReceipt = null,
        DeferredSaveReceipt? saveReceipt = null,
        DeferredPersistedReceipt? persistedReceipt = null,
        string? entryKind = null,
        GroupTrialPlan? plan = null)
        => new(true, stage, detail, results, save, writeReceipt, saveReceipt, persistedReceipt, plan, entryKind,
            BuildReport(stage, completed: true, detail, results, save));

    private GroupTrialResult Refuse(string stage, string detail, SaveResult? save = null, bool retryableUnavailable = false, bool terminal = false)
    {
        if (terminal)
            _stage = GroupTrialStage.Stopped;
        return new(false, stage, detail, [], save,
            ReportText: BuildReport(stage, completed: false, detail, [], save),
            RetryableUnavailable: retryableUnavailable);
    }

    private GroupTrialResult Terminal(
        IReadOnlyList<SettingsWriteResult> results, string stage, string detail, SaveResult? save)
    {
        _stage = GroupTrialStage.Stopped;
        return new(false, stage, detail, results, save, ReportText: BuildReport(stage, completed: false, detail, results, save)
            + "Operation stopped; no automatic retry, rollback or Save was performed.");
    }

    private string BuildReport(string stage, bool completed, string detail,
        IReadOnlyList<SettingsWriteResult> results, SaveResult? save)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"GroupTrial: {_plan?.WaveId ?? _resumeMarker?.WaveId ?? "(no plan)"}");
        if (_plan is not null)
        {
            sb.AppendLine($"Firmware tuple: {_plan.Tuple}; License: {(_plan.IsRegistered ? "PRO" : "Light")}");
            sb.AppendLine($"Approval hash: {_plan.ApprovalHash}");
        }

        sb.AppendLine($"Stage: {stage}; Completed: {completed}; Operation stage: {_stage}; Entry: {_entryKind ?? "none"}");
        sb.AppendLine($"Detail: {detail}");
        foreach (SettingsWriteResult r in results)
            sb.AppendLine($"  write {r.Field}[{r.Index}] {r.ExpectedBefore}->{r.TargetValue}: {r.Outcome} (readback {r.ReadbackValue})");
        if (save is not null)
            sb.AppendLine($"  save outcome: {save.Outcome} ({save.Detail})");
        return sb.ToString();
    }
}
