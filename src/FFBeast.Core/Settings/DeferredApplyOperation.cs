using System.Security.Cryptography;
using System.Text;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Settings;

/// <summary>Deferred-application scenarios of E8.5.3 §6.</summary>
public enum DeferredScenario
{
    ForceEnabled,
    PinMode,
    /// <summary>PinMode[2] Disabled -> Reset center button (7) -> Disabled (E8.5.3 PinMode T2).</summary>
    PinModeResetCenter,
    /// <summary>Light L-D: write-only ResetCenterOnZ0 (41) alias trial; observable
    /// proxy in snapshots is PinMode[8] (0 -> 7 after Save/boot -> 0). Trial-only;
    /// production DenyAlways for field 41 is unchanged.</summary>
    ResetCenterOnZ0,
    /// <summary>Light CalibrationSpeed deferred probe: 100->50 write was not applied
    /// immediately in Light (M1 stop); test whether Save+reboot applies it.</summary>
    CalibrationSpeed,
    /// <summary>E2 bench scenario (PIN8 hardware check executed 2026-12-14):
    /// exact PinMode[7] Disabled(0) -> Braking PWM(8) transition and restore,
    /// PRO (1,26,1,1) only — preview refuses Light/other tuples. The product
    /// session gate admits value 8 only at idx 7 (same per-input policy).</summary>
    PinModeBrakingPwm,
}

/// <summary>Stages of the protected deferred-application operation. The
/// <c>NotApplied</c> branch is a defined concluded outcome (verified at baseline
/// after a full power cycle), not a failure; <see cref="Stopped"/> is terminal.</summary>
public enum DeferredApplyStage
{
    NotPreviewed,
    Previewed,
    DeferredWrittenAwaitingSave,
    /// <summary>PinMode only: the initial write applied immediately (proven
    /// Immediate semantics for this transition), awaiting Save#1.</summary>
    ImmediateWrittenAwaitingSave,
    SaveSentAwaitingBootVerify,
    BootAppliedAwaitingPowerCycleVerify,
    BootNotAppliedAwaitingPowerCycleVerify,
    AppliedConfirmed,
    NotAppliedConfirmed,
    RestoredAwaitingSave2,
    Save2SentAwaitingBootVerify,
    FinalBootVerifiedAwaitingPowerCycleVerify,
    Completed,
    Stopped,
}

/// <summary>Receipt of one deferred write inside the protected operation.
/// Created only by the operation after a classified send; cannot be forged by callers.
/// The Save stages bind to this actual receipt, not merely to an expected snapshot.</summary>
public sealed class DeferredWriteReceipt
{
    internal DeferredWriteReceipt(
        string planHash, string label, DeferredScenario scenario, FieldId field, int index,
        long from, long to, string readbackClass, long readbackValue,
        string? serial, string? device, FirmwareVersion tuple, Guid generationAtWrite)
    {
        PlanHash = planHash;
        Label = label;
        Scenario = scenario;
        Field = field;
        Index = index;
        From = from;
        To = to;
        ReadbackClass = readbackClass;
        ReadbackValue = readbackValue;
        DeviceSerialFingerprint = serial;
        DeviceIdFingerprint = device;
        Tuple = tuple;
        GenerationAtWrite = generationAtWrite;
    }

    public string PlanHash { get; }
    /// <summary>"apply" or "restore".</summary>
    public string Label { get; }
    public DeferredScenario Scenario { get; }
    public FieldId Field { get; }
    public int Index { get; }
    public long From { get; }
    public long To { get; }
    /// <summary>"deferred" (read-back = from) or "applied" (read-back = to).</summary>
    public string ReadbackClass { get; }
    public long ReadbackValue { get; }
    public string? DeviceSerialFingerprint { get; }
    public string? DeviceIdFingerprint { get; }
    public FirmwareVersion Tuple { get; }
    public Guid GenerationAtWrite { get; }
}

/// <summary>Receipt of one physically sent deferred Save (Save#1 or Save#2).</summary>
public sealed class DeferredSaveReceipt
{
    internal DeferredSaveReceipt(string planHash, string label, string? serial, string? device, FirmwareVersion tuple, Guid generationAtSend)
    {
        PlanHash = planHash;
        Label = label;
        DeviceSerialFingerprint = serial;
        DeviceIdFingerprint = device;
        Tuple = tuple;
        GenerationAtSend = generationAtSend;
    }

    public string PlanHash { get; }
    public string Label { get; }
    public string? DeviceSerialFingerprint { get; }
    public string? DeviceIdFingerprint { get; }
    public FirmwareVersion Tuple { get; }
    public Guid GenerationAtSend { get; }
}

/// <summary>Receipt of a persisted-state verification on a later connection generation.</summary>
public sealed class DeferredPersistedReceipt
{
    internal DeferredPersistedReceipt(string planHash, string kind, string? serial, string? device, FirmwareVersion tuple, Guid generationAtVerify)
    {
        PlanHash = planHash;
        Kind = kind;
        DeviceSerialFingerprint = serial;
        DeviceIdFingerprint = device;
        Tuple = tuple;
        GenerationAtVerify = generationAtVerify;
    }

    public string PlanHash { get; }
    public string Kind { get; }
    public string? DeviceSerialFingerprint { get; }
    public string? DeviceIdFingerprint { get; }
    public FirmwareVersion Tuple { get; }
    public Guid GenerationAtVerify { get; }
}

/// <summary>Result of one deferred-application stage call. Entry refusal (missing
/// approval/binding) leaves the stage unchanged; deviations are terminal.</summary>
public sealed record DeferredApplyResult(
    bool Completed,
    string Stage,
    string Detail,
    IReadOnlyList<SettingsWriteResult> WriteResults,
    SaveResult? Save = null,
    DeferredWriteReceipt? WriteReceipt = null,
    DeferredSaveReceipt? SaveReceipt = null,
    DeferredPersistedReceipt? PersistedReceipt = null,
    string ReportText = "",
    /// <summary>Fix1 F6: true only for temporary device unavailability during a
    /// read-only verification (driver may re-prompt reconnect); value/identity
    /// mismatches and all mutating-stage failures are never retryable.</summary>
    bool RetryableUnavailable = false);

/// <summary>Immutable deferred-application plan for one exact transition, bound to
/// the preview channel generation and masked device identity.</summary>
public sealed class DeferredApplyPlan
{
    internal DeferredApplyPlan(
        DeferredScenario scenario, string waveId, FieldId field, int index, long from, long to,
        FirmwareVersion tuple, bool isRegistered, string? serial, string? device,
        Guid previewGeneration, IReadOnlyList<string> safetyAttestations,
        IReadOnlyList<SettingsSnapshotValue> baselineValues,
        string approvalHash, string save1ApprovalHash, string restoreApprovalHash, string save2ApprovalHash)
    {
        Scenario = scenario;
        WaveId = waveId;
        Field = field;
        Index = index;
        From = from;
        To = to;
        Tuple = tuple;
        IsRegistered = isRegistered;
        DeviceSerialFingerprint = serial;
        DeviceIdFingerprint = device;
        PreviewGeneration = previewGeneration;
        SafetyAttestations = safetyAttestations;
        BaselineValues = baselineValues;
        ApprovalHash = approvalHash;
        Save1ApprovalHash = save1ApprovalHash;
        RestoreApprovalHash = restoreApprovalHash;
        Save2ApprovalHash = save2ApprovalHash;
    }

    public DeferredScenario Scenario { get; }
    public string WaveId { get; }
    public FieldId Field { get; }
    public int Index { get; }
    public long From { get; }
    public long To { get; }
    public FirmwareVersion Tuple { get; }
    public bool IsRegistered { get; }
    public string? DeviceSerialFingerprint { get; }
    public string? DeviceIdFingerprint { get; }
    public Guid PreviewGeneration { get; }
    public IReadOnlyList<string> SafetyAttestations { get; }
    public IReadOnlyList<SettingsSnapshotValue> BaselineValues { get; }
    public string ApprovalHash { get; }
    public string Save1ApprovalHash { get; }
    public string RestoreApprovalHash { get; }
    public string Save2ApprovalHash { get; }

    internal SettingsSnapshot ToBaselineSnapshot() => BuildSnapshot(BaselineValues);

    internal SettingsSnapshot SnapshotWith(long value) => BuildSnapshot(
        BaselineValues.Select(v => Field == FieldId.ResetCenterOnZ0
            ? (v.Field == FieldId.PinMode && v.Index == 8
                ? new SettingsSnapshotValue(v.Field, v.Index, value == 1 ? 7L : 0L)
                : new SettingsSnapshotValue(v.Field, v.Index, v.Value))
            : (v.Field == Field && v.Index == Index
                ? new SettingsSnapshotValue(v.Field, v.Index, value)
                : new SettingsSnapshotValue(v.Field, v.Index, v.Value))).ToList());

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
}

/// <summary>
/// Protected E8.5.3 §6 deferred-application operation (ForceEnabled / PinMode[2]),
/// plus the E2 bench-only PIN8 Braking PWM exact transition (PinMode[7] 0&lt;-&gt;8).
/// Built on the existing generalized writer (deferred entry point only), the
/// generalized Save session (visible/intent form) and the shared channel gate;
/// no direct HID send path. DeferredNotApplied is possible only here, only for
/// the exact agreed transitions, and only with an actual write receipt binding
/// the following Save. Ordinary writer/SaveSession behavior is unchanged.
/// </summary>
public sealed class DeferredApplyOperation
{
    private readonly object _sync = new();
    private readonly HashSet<Guid> _seenGenerations = [];
    private readonly FirmwareCompatibility _compatibility;
    private readonly ISettingsConfirmation? _confirmation;
    private readonly ISettingsOperationJournal? _journal;
    private IFFBeastChannel _channel;

    private DeferredApplyPlan? _plan;
    private DeferredApplyStage _stage = DeferredApplyStage.NotPreviewed;
    private DeferredWriteReceipt? _applyReceipt;
    private DeferredSaveReceipt? _save1Receipt;
    private DeferredPersistedReceipt? _bootReceipt;
    private DeferredPersistedReceipt? _powerCycleReceipt;
    private DeferredWriteReceipt? _restoreReceipt;
    private DeferredSaveReceipt? _save2Receipt;
    private DeferredPersistedReceipt? _finalBootReceipt;

    public DeferredApplyOperation(
        IFFBeastChannel channel,
        FirmwareCompatibility compatibility,
        ISettingsConfirmation? confirmation = null,
        ISettingsOperationJournal? journal = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _compatibility = compatibility ?? throw new ArgumentNullException(nameof(compatibility));
        _confirmation = confirmation;
        _journal = journal;
    }

    public DeferredApplyStage CurrentStage
    {
        get { lock (_sync) return _stage; }
    }

    /// <summary>Required safety attestations for a scenario (checked at the write stage).</summary>
    public static IReadOnlyList<string> RequiredSafetyAttestationsFor(DeferredScenario scenario)
        => scenario switch
        {
            DeferredScenario.ForceEnabled =>
                ["wheel-stationary", "hands-off", "no-hand-force-check", "forceenabled-readback-not-proof-acknowledged"],
            DeferredScenario.PinMode =>
                ["wheel-stationary", "hands-off", "pin3-physically-free"],
            DeferredScenario.PinModeResetCenter =>
                ["wheel-stationary", "hands-off", "pin3-physically-free", "reset-center-floating-pin-risk-acknowledged"],
            DeferredScenario.ResetCenterOnZ0 =>
                ["wheel-stationary", "hands-off", "reset-center-on-z0-alias-risk-acknowledged"],
            DeferredScenario.CalibrationSpeed =>
                ["wheel-stationary", "hands-off", "no-calibration-launch"],
            DeferredScenario.PinModeBrakingPwm =>
                ["wheel-stationary", "hands-off", "pin8-no-external-load", "braking-pwm-effect-acknowledged"],
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown deferred scenario."),
        };

    private static (string WaveId, FieldId Field, int Index, long From, long To) SpecFor(DeferredScenario scenario)
        => scenario switch
        {
            DeferredScenario.ForceEnabled => ("E8.5.3-FORCE", FieldId.ForceEnabled, 0, 1, 0),
            DeferredScenario.PinMode => ("E8.5.3-PINMODE", FieldId.PinMode, 2, 0, 1),
            DeferredScenario.PinModeResetCenter => ("E8.5.3-PINMODE-RC", FieldId.PinMode, 2, 0, 7),
            DeferredScenario.ResetCenterOnZ0 => ("E8.5.3-LIGHT-Z0", FieldId.ResetCenterOnZ0, 0, 0, 1),
            DeferredScenario.CalibrationSpeed => ("E8.5.3-LIGHT-CALSPEED", FieldId.CalibrationSpeed, 0, 100, 50),
            DeferredScenario.PinModeBrakingPwm => ("PIN8-BRAKING-PWM", FieldId.PinMode, 7, 0, 8),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown deferred scenario."),
        };

    public DeferredApplyPlan Preview(DeferredScenario scenario, IEnumerable<string>? safetyAttestations = null)
    {
        lock (_sync)
            return PreviewCore(scenario, safetyAttestations);
    }

    private DeferredApplyPlan PreviewCore(DeferredScenario scenario, IEnumerable<string>? safetyAttestations)
    {
        if (_stage is not (DeferredApplyStage.NotPreviewed or DeferredApplyStage.Previewed or DeferredApplyStage.Completed))
        {
            throw new InvalidOperationException(
                $"Preview refused: operation is in stage {_stage}; resetting an unfinished or stopped operation is forbidden.");
        }

        (string waveId, FieldId field, int index, long from, long to) = SpecFor(scenario);
        Guid generation = _channel.SessionGeneration;
        SettingsSnapshot baseline = SettingsSnapshot.CaptureFromChannel(_channel);
        if (_channel.SessionGeneration != generation)
            throw new InvalidOperationException("Connection generation changed during preview capture; preview refused.");
        if (string.IsNullOrEmpty(baseline.DeviceSerialFingerprint)
            || string.IsNullOrEmpty(baseline.DeviceIdFingerprint))
        {
            throw new InvalidOperationException("Preview refused: device fingerprints are missing; identity binding requires both non-empty fingerprints.");
        }

        long? focus = baseline.GetValue(field, index);
        if (scenario == DeferredScenario.ResetCenterOnZ0)
        {
            // Field 41 is write-only/absent in snapshots; its baseline state is the
            // PinMode[8] proxy, which must be Disabled (0) for the apply direction.
            if (baseline.GetValue(FieldId.PinMode, 8) != 0)
                throw new InvalidOperationException(
                    "Preview refused: PinMode[8] (ResetCenterOnZ0 proxy) is not 0; scenario requires the Disabled baseline.");
            if (baseline.GetValue(FieldId.ForceEnabled, 0) != 1)
                throw new InvalidOperationException("Preview refused: ForceEnabled is not 1; Light Z0 trial requires the restored baseline.");
        }
        else if (focus is null || focus.Value != from)
        {
            throw new InvalidOperationException(
                $"Preview refused: {field}[{index}] is {focus?.ToString() ?? "unknown"}, scenario requires baseline {from}; no preview created.");
        }

        if (scenario == DeferredScenario.PinModeBrakingPwm)
        {
            // E2 bench preparation: the exact Braking PWM transition is only
            // ever proven for the (1,26,1,1) PRO tuple. Refuse Light and any
            // other tuple at preview — the bench path must never become a
            // tuple/license bypass (trialMatches would otherwise skip Evaluate).
            if (!baseline.IsRegistered || baseline.Firmware != new FirmwareVersion(1, 26, 1, 1))
            {
                throw new InvalidOperationException(
                    "Preview refused: PinModeBrakingPwm requires the (1,26,1,1) PRO tuple; Light/other tuples are not proven for this transition.");
            }
        }

        if (scenario is DeferredScenario.PinMode or DeferredScenario.PinModeResetCenter)
        {
            foreach (int i in Enumerable.Range(0, 10))
            {
                if (baseline.GetValue(FieldId.PinMode, i) != 0)
                    throw new InvalidOperationException($"Preview refused: PinMode[{i}] is not 0; scenario requires the all-zero baseline.");
            }

            if (baseline.GetValue(FieldId.ExtensionMode, 0) != 0)
                throw new InvalidOperationException("Preview refused: ExtensionMode is not 0; PinMode scenario requires it Disabled.");
        }

        _seenGenerations.Clear();
        _seenGenerations.Add(generation);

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
            values, [new WavePlannedTransition(field, index, from, to)], [], [], []);

        _plan = new DeferredApplyPlan(
            scenario, waveId, field, index, from, to,
            baseline.Firmware, baseline.IsRegistered,
            baseline.DeviceSerialFingerprint, baseline.DeviceIdFingerprint,
            generation, attestations, values, approvalHash,
            StageHash(approvalHash, "save1"), StageHash(approvalHash, "restore"), StageHash(approvalHash, "save2"));
        _applyReceipt = null;
        _save1Receipt = null;
        _bootReceipt = null;
        _powerCycleReceipt = null;
        _restoreReceipt = null;
        _save2Receipt = null;
        _finalBootReceipt = null;
        _stage = DeferredApplyStage.Previewed;
        return _plan;
    }

    public void AttachChannel(IFFBeastChannel channel)
    {
        lock (_sync)
            AttachChannelCore(channel);
    }

    private void AttachChannelCore(IFFBeastChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (_stage is not (DeferredApplyStage.SaveSentAwaitingBootVerify
            or DeferredApplyStage.BootAppliedAwaitingPowerCycleVerify
            or DeferredApplyStage.BootNotAppliedAwaitingPowerCycleVerify
            or DeferredApplyStage.AppliedConfirmed
            or DeferredApplyStage.Save2SentAwaitingBootVerify
            or DeferredApplyStage.FinalBootVerifiedAwaitingPowerCycleVerify))
        {
            throw new InvalidOperationException(
                $"Channel cannot be attached in stage {_stage}; attachment is only for awaiting-verification stages.");
        }

        HidDeviceCandidate candidate = channel.Candidate;
        bool strictCandidate = StrictVendorCandidate.Is(candidate);
        if (!strictCandidate)
            throw new ArgumentException("Attached channel is not a strict FFBeast vendor candidate (VID/PID/usage/caps); refused.", nameof(channel));

        if (!_seenGenerations.Add(channel.SessionGeneration))
            throw new ArgumentException("Attached channel generation was already seen by this operation; generations must be unique across channel replacements.", nameof(channel));

        _channel = channel;
    }

    public DeferredApplyResult WriteDeferred(DeferredApplyPlan plan, GroupSaveApproval approval)
    {
        lock (_sync)
            return WriteDeferredCore(plan, approval);
    }

    private DeferredApplyResult WriteDeferredCore(DeferredApplyPlan plan, GroupSaveApproval approval)
    {
        var results = new List<SettingsWriteResult>();
        if (!BoundPlan(plan, out DeferredApplyResult? refused))
            return refused!;
        if (_stage == DeferredApplyStage.Stopped)
            return Refuse("stopped", "operation is stopped after a deviation; new preview from this instance is forbidden, nothing sent");
        if (_stage != DeferredApplyStage.Previewed)
            return Refuse("stage", $"deferred write requires Previewed, current stage is {_stage}");
        if (!Approved(approval, _plan!.ApprovalHash))
            return Refuse("owner-approval", "explicit owner approval of this exact plan hash is required; nothing sent");
        string[] missing = [.. RequiredSafetyAttestationsFor(_plan.Scenario)
            .Where(c => !_plan.SafetyAttestations.Contains(c, StringComparer.Ordinal))];
        if (missing.Length > 0)
            return Refuse("safety-attestation", $"missing required safety attestations: {string.Join(", ", missing)}; nothing sent");
        if (_channel.SessionGeneration != _plan.PreviewGeneration)
            return Refuse("session-binding", "channel generation differs from the preview generation; new preview required, nothing sent");

        var writer = new SettingsWriter(_channel, _compatibility, BuildTrial(_plan), _confirmation, _journal);
        using IDisposable? lease = writer.TryAcquireExclusiveScope();
        if (lease is null)
            return Refuse("busy", "another modifying operation holds the channel gate; deferred write refused as Busy");

        SettingsSnapshot baseline = _plan.ToBaselineSnapshot();
        if (!TryCapture(out SettingsSnapshot fresh))
            return Terminal(results, "preview-revalidation", "baseline revalidation capture failed; stopped, nothing sent", null);
        if (!SameIdentity(_plan, fresh))
            return Terminal(results, "device-binding", "live device fingerprints do not match the preview device; stopped, nothing sent", null);
        if (!DiffIsZero(baseline, fresh) || _channel.SessionGeneration != _plan.PreviewGeneration)
            return Terminal(results, "preview-revalidation", "live state or generation differs from the approved preview; stopped, nothing sent", null);

        SettingsWriteResult result = writer.WriteDeferredForCycle(
            fresh, _plan.Field, _plan.Index, _plan.To, isRestore: false, expectedDeferredReadback: _plan.From);
        results.Add(result);

        if (result.Outcome == SettingsWriteOutcome.DeferredNotApplied)
        {
            if (!TryCapture(out SettingsSnapshot after) || !DiffIsZero(baseline, after))
                return Terminal(results, "verify-deferred", "post-deferred-write visible snapshot differs from baseline; stopped, no Save", null);

            _applyReceipt = new DeferredWriteReceipt(
                _plan.ApprovalHash, "apply", _plan.Scenario, _plan.Field, _plan.Index, _plan.From, _plan.To,
                "deferred", _plan.From, _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _plan.PreviewGeneration);
            _stage = DeferredApplyStage.DeferredWrittenAwaitingSave;
            return Ok(results, "deferred-written-awaiting-save",
                "deferred packet sent and read-back equals from by design (DeferredNotApplied); visible snapshot unchanged; awaiting separate Save#1 approval bound to this receipt",
                writeReceipt: _applyReceipt);
        }

        if (result.Outcome == SettingsWriteOutcome.AppliedVerified)
        {
            if (_plan.Scenario == DeferredScenario.ForceEnabled)
            {
                return Terminal(results, "unexpected-apply",
                    "ForceEnabled write applied immediately (read-back equals target); unexpected semantics for this scenario; stopped, no Save attempted", null);
            }

            // PinMode scenarios (approved plan): immediate application is a defined
            // branch. The full snapshot must show exactly the target field changed.
            SettingsSnapshot expectedImmediate = _plan.SnapshotWith(_plan.To);
            if (!TryCapture(out SettingsSnapshot afterImmediate) || !DiffIsZero(expectedImmediate, afterImmediate))
                return Terminal(results, "verify-immediate", "post-immediate-write snapshot differs from baseline+target; stopped, no Save", null);

            _applyReceipt = new DeferredWriteReceipt(
                _plan.ApprovalHash, "apply", _plan.Scenario, _plan.Field, _plan.Index, _plan.From, _plan.To,
                "applied", _plan.To, _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _plan.PreviewGeneration);
            _stage = DeferredApplyStage.ImmediateWrittenAwaitingSave;
            return Ok(results, "immediate-written-awaiting-save",
                "PinMode write applied immediately (AppliedVerified read-back equals target, full snapshot = baseline+target); awaiting separate Save#1 approval bound to this receipt",
                writeReceipt: _applyReceipt);
        }

        return Terminal(results, "write-deferred", $"deferred write outcome {result.Outcome}: {result.Detail}; stopped, no Save", null);
    }

    public DeferredApplyResult SendSave1(DeferredApplyPlan plan, GroupSaveApproval approval, DeferredWriteReceipt? writeReceipt)
    {
        lock (_sync)
            return SendSave1Core(plan, approval, writeReceipt);
    }

    private DeferredApplyResult SendSave1Core(DeferredApplyPlan plan, GroupSaveApproval approval, DeferredWriteReceipt? writeReceipt)
    {
        if (!BoundPlan(plan, out DeferredApplyResult? refused))
            return refused!;
        if (_stage == DeferredApplyStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing sent");
        bool immediate = _stage == DeferredApplyStage.ImmediateWrittenAwaitingSave;
        if (!immediate && _stage != DeferredApplyStage.DeferredWrittenAwaitingSave)
            return Refuse("stage", $"Save#1 requires DeferredWrittenAwaitingSave or ImmediateWrittenAwaitingSave, current stage is {_stage}");
        if (!Approved(approval, _plan!.Save1ApprovalHash))
            return Refuse("owner-approval", "separate Save#1 approval of the exact stage hash is required; nothing sent");
        if (!WriteReceiptMatches(writeReceipt, _applyReceipt, "apply", immediate ? "applied" : "deferred"))
            return Refuse("write-receipt", "no valid write receipt bound to this plan; Save#1 refused, nothing sent");
        if (_channel.SessionGeneration != _applyReceipt!.GenerationAtWrite)
            return Terminal([], "session-binding", "connection generation changed since the deferred write; Save#1 refused, stopped, nothing sent", null);

        Guid generationAtSend = _channel.SessionGeneration;
        SaveResult save = immediate
            ? new SettingsSaveSession(_channel).SendSaveAfterVerifySet(
                _plan.ToBaselineSnapshot(), [Expected(_plan.To)])
            : new SettingsSaveSession(_channel).SendSaveAfterVerifyDeferred(
                _plan.ToBaselineSnapshot(),
                visibleExpected: [],
                persistedIntent: [Expected(_plan.To)],
                receipt: _applyReceipt);
        if (save.Outcome == SaveOutcome.Busy)
            return Refuse("busy", $"Save#1 rejected as Busy ({save.Detail}); nothing sent", save);
        if (save.Outcome != SaveOutcome.SaveSent)
            return Terminal([], "save1-send", $"Save#1 outcome {save.Outcome}: {save.Detail}; stopped, no retry", save);

        _save1Receipt = new DeferredSaveReceipt(
            _plan.ApprovalHash, "Save#1", _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, generationAtSend);
        _stage = DeferredApplyStage.SaveSentAwaitingBootVerify;
        return Ok([], "save1-sent-awaiting-boot-verify",
            "Save#1 sent exactly once bound to the deferred-write receipt; awaiting boot verification on a new connection generation",
            save: save, saveReceipt: _save1Receipt);
    }

    public DeferredApplyResult VerifyAfterSaveBoot(
        DeferredApplyPlan plan, GroupSaveVerificationAttestation attestation, DeferredSaveReceipt? saveReceipt)
    {
        lock (_sync)
            return VerifyAfterSaveBootCore(plan, attestation, saveReceipt);
    }

    private DeferredApplyResult VerifyAfterSaveBootCore(
        DeferredApplyPlan plan, GroupSaveVerificationAttestation attestation, DeferredSaveReceipt? saveReceipt)
    {
        if (!BoundPlan(plan, out DeferredApplyResult? refused))
            return refused!;
        if (_stage == DeferredApplyStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing verified");
        if (_stage != DeferredApplyStage.SaveSentAwaitingBootVerify)
            return Refuse("stage", $"boot verification requires SaveSentAwaitingBootVerify, current stage is {_stage}");
        if (attestation is null || !attestation.OwnerConfirmed)
            return Refuse("attestation", "owner confirmation of the Save-initiated reboot is required");
        if (!SaveReceiptMatches(saveReceipt, _save1Receipt, "Save#1"))
            return Refuse("save-receipt", "no valid Save#1 receipt bound to this plan");
        if (_channel.SessionGeneration == _save1Receipt!.GenerationAtSend)
            return Terminal([], "generation", "connection generation unchanged since Save#1; reboot not evidenced; stopped", null);

        return ClassifyBootCore(
            appliedKind: "after-save-boot-applied",
            notAppliedKind: "after-save-boot-not-applied",
            appliedStage: DeferredApplyStage.BootAppliedAwaitingPowerCycleVerify,
            notAppliedStage: DeferredApplyStage.BootNotAppliedAwaitingPowerCycleVerify);
    }

    public DeferredApplyResult VerifyAfterPowerCycle(
        DeferredApplyPlan plan, GroupSaveVerificationAttestation attestation, DeferredPersistedReceipt? bootReceipt)
    {
        lock (_sync)
            return VerifyAfterPowerCycleCore(plan, attestation, bootReceipt);
    }

    private DeferredApplyResult VerifyAfterPowerCycleCore(
        DeferredApplyPlan plan, GroupSaveVerificationAttestation attestation, DeferredPersistedReceipt? bootReceipt)
    {
        if (!BoundPlan(plan, out DeferredApplyResult? refused))
            return refused!;
        if (_stage == DeferredApplyStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing verified");
        bool appliedBranch = _stage == DeferredApplyStage.BootAppliedAwaitingPowerCycleVerify;
        bool notAppliedBranch = _stage == DeferredApplyStage.BootNotAppliedAwaitingPowerCycleVerify;
        if (!appliedBranch && !notAppliedBranch)
            return Refuse("stage", $"power-cycle verification requires a boot-verified stage, current stage is {_stage}");
        if (attestation is null || !attestation.OwnerConfirmed)
            return Refuse("attestation", "owner confirmation that the full power-off/on cycle actually happened is required");
        string expectedBootKind = appliedBranch ? "after-save-boot-applied" : "after-save-boot-not-applied";
        if (!PersistedMatches(bootReceipt, _bootReceipt, expectedBootKind))
            return Refuse("persisted-receipt", "no valid boot-verification receipt for this branch bound to this plan");
        if (_channel.SessionGeneration == _bootReceipt!.GenerationAtVerify)
            return Terminal([], "generation", "connection generation unchanged since boot verification; separate power cycle not evidenced; stopped", null);

        long expectedValue = appliedBranch ? _plan!.To : _plan!.From;
        if (!ChannelAvailable(out DeferredApplyResult unavailable))
            return unavailable;

        SaveResult verified = new SettingsSaveSession(_channel)
            .VerifySavedAfterPowerCycle(_plan.ToBaselineSnapshot(), [Expected(expectedValue)]);
        if (verified.Outcome == SaveOutcome.Disconnected)
            return Refuse("verify-unavailable", $"power-cycle verification capture unavailable ({verified.Detail}); state unchanged, reconnect and retry verification explicitly", verified, retryableUnavailable: true);
        if (verified.Outcome != SaveOutcome.Verified)
        {
            return Terminal([], "verify-power-cycle",
                $"power-cycle verification outcome {verified.Outcome}: {verified.Detail}; stopped, no restore, no Save", verified);
        }

        var receipt = new DeferredPersistedReceipt(
            _plan.ApprovalHash,
            appliedBranch ? "after-power-cycle-applied" : "after-power-cycle-not-applied",
            _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _channel.SessionGeneration);
        _powerCycleReceipt = receipt;
        if (appliedBranch)
        {
            _stage = DeferredApplyStage.AppliedConfirmed;
            return Ok([], "applied-confirmed",
                "deferred value confirmed applied and persisted after Save reboot and full power cycle; restore now permitted with its separate approval",
                save: verified, persistedReceipt: receipt);
        }

        _stage = DeferredApplyStage.NotAppliedConfirmed;
        return Ok([], "not-applied-confirmed",
            "deferred value confirmed NOT applied after Save reboot and full power cycle against the full 93-value baseline; scenario concluded without restore or Save#2",
            save: verified, persistedReceipt: receipt);
    }

    public DeferredApplyResult RestoreDeferred(
        DeferredApplyPlan plan, GroupSaveApproval approval, DeferredPersistedReceipt? persistedReceipt)
    {
        lock (_sync)
            return RestoreDeferredCore(plan, approval, persistedReceipt);
    }

    private DeferredApplyResult RestoreDeferredCore(
        DeferredApplyPlan plan, GroupSaveApproval approval, DeferredPersistedReceipt? persistedReceipt)
    {
        var results = new List<SettingsWriteResult>();
        if (!BoundPlan(plan, out DeferredApplyResult? refused))
            return refused!;
        if (_stage == DeferredApplyStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing sent");
        if (_stage != DeferredApplyStage.AppliedConfirmed)
            return Refuse("stage", $"restore requires AppliedConfirmed, current stage is {_stage}");
        if (!Approved(approval, _plan!.RestoreApprovalHash))
            return Refuse("owner-approval", "separate restore approval of the exact stage hash is required; nothing sent");
        if (!PersistedMatches(persistedReceipt, _powerCycleReceipt, "after-power-cycle-applied"))
            return Refuse("persisted-receipt", "no valid after-power-cycle-applied receipt bound to this plan; restore refused, nothing sent");

        var writer = new SettingsWriter(_channel, _compatibility, BuildTrial(_plan), _confirmation, _journal);
        using IDisposable? lease = writer.TryAcquireExclusiveScope();
        if (lease is null)
            return Refuse("busy", "another modifying operation holds the channel gate; restore refused as Busy");

        if (!TryCapture(out SettingsSnapshot fresh))
            return Terminal(results, "restore-revalidation", "pre-restore capture failed; stopped, no restore attempted", null);
        if (!SameIdentity(_plan, fresh))
            return Terminal(results, "device-binding", "live device fingerprints do not match the preview device; stopped, no restore attempted", null);
        SettingsSnapshot expectedApplied = _plan.SnapshotWith(_plan.To);
        if (!DiffIsZero(expectedApplied, fresh))
            return Terminal(results, "restore-revalidation", "live state differs from the confirmed persisted applied value; stopped, no restore attempted, no Save", null);

        SettingsWriteResult result = writer.WriteDeferredForCycle(
            fresh, _plan.Field, _plan.Index, _plan.From, isRestore: true, expectedDeferredReadback: _plan.To);
        results.Add(result);

        string readbackClass;
        SettingsSnapshot expectedVisible;
        if (result.Outcome == SettingsWriteOutcome.DeferredNotApplied)
        {
            readbackClass = "deferred";
            expectedVisible = expectedApplied;
        }
        else if (result.Outcome == SettingsWriteOutcome.AppliedVerified)
        {
            readbackClass = "applied";
            expectedVisible = _plan.ToBaselineSnapshot();
        }
        else
        {
            return Terminal(results, "restore-write", $"restore deferred write outcome {result.Outcome}: {result.Detail}; stopped, no Save", null);
        }

        if (!TryCapture(out SettingsSnapshot after) || !DiffIsZero(expectedVisible, after))
            return Terminal(results, "restore-verify", "post-restore visible snapshot differs from the expected snapshot for its read-back class; stopped, no Save", null);

        _restoreReceipt = new DeferredWriteReceipt(
            _plan.ApprovalHash, "restore", _plan.Scenario, _plan.Field, _plan.Index, _plan.To, _plan.From,
            readbackClass, result.ReadbackValue ?? _plan.To,
            _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _channel.SessionGeneration);
        _stage = DeferredApplyStage.RestoredAwaitingSave2;
        return Ok(results, "restored-awaiting-save2",
            $"baseline value restore sent (read-back class: {readbackClass}) and visible snapshot verified; awaiting separate Save#2 approval bound to this receipt",
            writeReceipt: _restoreReceipt);
    }

    public DeferredApplyResult SendSave2(
        DeferredApplyPlan plan, GroupSaveApproval approval, DeferredWriteReceipt? restoreReceipt)
    {
        lock (_sync)
            return SendSave2Core(plan, approval, restoreReceipt);
    }

    private DeferredApplyResult SendSave2Core(
        DeferredApplyPlan plan, GroupSaveApproval approval, DeferredWriteReceipt? restoreReceipt)
    {
        if (!BoundPlan(plan, out DeferredApplyResult? refused))
            return refused!;
        if (_stage == DeferredApplyStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing sent");
        if (_stage != DeferredApplyStage.RestoredAwaitingSave2)
            return Refuse("stage", $"Save#2 requires RestoredAwaitingSave2, current stage is {_stage}");
        if (!Approved(approval, _plan!.Save2ApprovalHash))
            return Refuse("owner-approval", "separate Save#2 approval of the exact stage hash is required; nothing sent");
        if (!WriteReceiptMatches(restoreReceipt, _restoreReceipt, "restore", null))
            return Refuse("restore-receipt", "no valid restore-write receipt bound to this plan; Save#2 refused, nothing sent");
        if (_channel.SessionGeneration != _restoreReceipt!.GenerationAtWrite)
            return Terminal([], "session-binding", "connection generation changed since the verified restore; Save#2 refused, stopped, nothing sent", null);

        IReadOnlyList<ExpectedPersistedValue> visible = _restoreReceipt.ReadbackClass == "deferred"
            ? [Expected(_plan.To)]
            : [];
        Guid generationAtSend = _channel.SessionGeneration;
        SaveResult save = new SettingsSaveSession(_channel).SendSaveAfterVerifyDeferred(
            _plan.ToBaselineSnapshot(), visible, [Expected(_plan.From)], receipt: _restoreReceipt);
        if (save.Outcome == SaveOutcome.Busy)
            return Refuse("busy", $"Save#2 rejected as Busy ({save.Detail}); nothing sent", save);
        if (save.Outcome != SaveOutcome.SaveSent)
            return Terminal([], "save2-send", $"Save#2 outcome {save.Outcome}: {save.Detail}; stopped, no retry", save);

        _save2Receipt = new DeferredSaveReceipt(
            _plan.ApprovalHash, "Save#2", _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, generationAtSend);
        _stage = DeferredApplyStage.Save2SentAwaitingBootVerify;
        return Ok([], "save2-sent-awaiting-boot-verify",
            "Save#2 sent exactly once bound to the restore receipt; awaiting baseline boot verification, then a separate full power cycle",
            save: save, saveReceipt: _save2Receipt);
    }

    public DeferredApplyResult VerifyFinalAfterSave2Boot(
        DeferredApplyPlan plan, GroupSaveVerificationAttestation attestation, DeferredSaveReceipt? saveReceipt)
    {
        lock (_sync)
            return VerifyFinalAfterSave2BootCore(plan, attestation, saveReceipt);
    }

    private DeferredApplyResult VerifyFinalAfterSave2BootCore(
        DeferredApplyPlan plan, GroupSaveVerificationAttestation attestation, DeferredSaveReceipt? saveReceipt)
    {
        if (!BoundPlan(plan, out DeferredApplyResult? refused))
            return refused!;
        if (_stage == DeferredApplyStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing verified");
        if (_stage != DeferredApplyStage.Save2SentAwaitingBootVerify)
            return Refuse("stage", $"final boot verification requires Save2SentAwaitingBootVerify, current stage is {_stage}");
        if (attestation is null || !attestation.OwnerConfirmed)
            return Refuse("attestation", "owner confirmation of the Save#2-initiated reboot is required");
        if (!SaveReceiptMatches(saveReceipt, _save2Receipt, "Save#2"))
            return Refuse("save-receipt", "no valid Save#2 receipt bound to this plan");
        if (_channel.SessionGeneration == _save2Receipt!.GenerationAtSend)
            return Terminal([], "generation", "connection generation unchanged since Save#2; reboot not evidenced; stopped", null);

        return VerifyBaselineCore(
            kind: "after-save2-boot-baseline",
            successStage: DeferredApplyStage.FinalBootVerifiedAwaitingPowerCycleVerify,
            successDetail: "baseline verified after the Save#2 reboot; NOT complete: a separate full power-off/on cycle and its own verification are still required",
            stageToken: "final-boot-verify");
    }

    public DeferredApplyResult VerifyFinalAfterPowerCycle(
        DeferredApplyPlan plan, GroupSaveVerificationAttestation attestation, DeferredPersistedReceipt? bootReceipt)
    {
        lock (_sync)
            return VerifyFinalAfterPowerCycleCore(plan, attestation, bootReceipt);
    }

    private DeferredApplyResult VerifyFinalAfterPowerCycleCore(
        DeferredApplyPlan plan, GroupSaveVerificationAttestation attestation, DeferredPersistedReceipt? bootReceipt)
    {
        if (!BoundPlan(plan, out DeferredApplyResult? refused))
            return refused!;
        if (_stage == DeferredApplyStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing verified");
        if (_stage != DeferredApplyStage.FinalBootVerifiedAwaitingPowerCycleVerify)
            return Refuse("stage", $"final power-cycle verification requires FinalBootVerifiedAwaitingPowerCycleVerify, current stage is {_stage}");
        if (attestation is null || !attestation.OwnerConfirmed)
            return Refuse("attestation", "separate owner confirmation of the full power-off/on cycle after Save#2 is required; not completed");
        if (!PersistedMatches(bootReceipt, _finalBootReceipt, "after-save2-boot-baseline"))
            return Refuse("persisted-receipt", "no valid after-save2-boot-baseline receipt bound to this plan");
        if (_channel.SessionGeneration == _finalBootReceipt!.GenerationAtVerify)
            return Terminal([], "generation", "connection generation unchanged since final boot verification; separate power cycle not evidenced; stopped, not completed", null);

        return VerifyBaselineCore(
            kind: "after-save2-power-cycle-baseline",
            successStage: DeferredApplyStage.Completed,
            successDetail: "baseline verified after Save#2 reboot and after a separate owner-confirmed full power-off/on cycle; deferred scenario complete at baseline",
            stageToken: "verify-final");
    }

    private DeferredApplyResult ClassifyBootCore(
        string appliedKind, string notAppliedKind, DeferredApplyStage appliedStage, DeferredApplyStage notAppliedStage)
    {
        if (!ChannelAvailable(out DeferredApplyResult unavailable))
            return unavailable;

        // Fix1 F4: classification uses ONE full snapshot taken under the channel
        // gate lease, so Applied/NotApplied can never be decided from two
        // different captures.
        using IDisposable? lease = ChannelOperationGate.For(_channel).TryAcquireLease();
        if (lease is null)
            return Refuse("busy", "another operation holds the channel gate; boot verification refused as Busy, state unchanged");

        SettingsSnapshot baseline = _plan!.ToBaselineSnapshot();
        if (!TryCapture(out SettingsSnapshot fresh))
            return Refuse("verify-boot", "boot verification capture failed; state unchanged, reconnect and retry verification explicitly", retryableUnavailable: true);
        if (!SameIdentity(_plan, fresh) || fresh.CompatibilityId != baseline.CompatibilityId)
            return Terminal([], "device-binding", "live device identity/compatibility does not match the preview device at boot verification; stopped", null);

        IReadOnlyList<SettingsDiffEntry> diff;
        try
        {
            diff = SettingsDiffer.Diff(baseline, fresh);
        }
        catch (InvalidOperationException)
        {
            return Terminal([], "verify-boot", "boot snapshot compatibility mismatch during classification; stopped, no restore, no Save", null);
        }

        long? focus = fresh.GetValue(_plan.Field, _plan.Index);
        // Light L-D: field 41 is absent from snapshots; applied state is exactly
        // the PinMode[8]=7 proxy diff, not-applied is the empty diff.
        bool applied = _plan.Field == FieldId.ResetCenterOnZ0
            ? diff.Count == 1 && diff[0].Field == FieldId.PinMode && diff[0].Index == 8 && diff[0].TargetValue == 7
            : focus == _plan.To && diff.Count == 1
                && diff[0].Field == _plan.Field && diff[0].Index == _plan.Index && diff[0].TargetValue == _plan.To;
        if (applied)
        {
            var receipt = new DeferredPersistedReceipt(
                _plan.ApprovalHash, appliedKind, _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _channel.SessionGeneration);
            _bootReceipt = receipt;
            _stage = appliedStage;
            return Ok([], "boot-applied",
                "deferred value verified applied after the Save reboot (single gated snapshot: identity and full expected diff); awaiting full power-cycle verification",
                persistedReceipt: receipt);
        }

        if ((_plan.Field == FieldId.ResetCenterOnZ0 ? diff.Count == 0 : focus == _plan.From) && diff.Count == 0)
        {
            var receipt = new DeferredPersistedReceipt(
                _plan.ApprovalHash, notAppliedKind, _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _channel.SessionGeneration);
            _bootReceipt = receipt;
            _stage = notAppliedStage;
            return Ok([], "boot-not-applied",
                "deferred value verified NOT applied after the Save reboot against the full 93-value baseline (single gated snapshot); awaiting full power-cycle confirmation of the not-applied outcome",
                persistedReceipt: receipt);
        }

        return Terminal([], "verify-boot",
            $"boot snapshot is neither the applied nor the baseline state (focus read-back {focus?.ToString() ?? "unknown"}, diff {diff.Count} field(s)); stopped, no restore, no Save", null);
    }

    private DeferredApplyResult VerifyBaselineCore(
        string kind, DeferredApplyStage successStage, string successDetail, string stageToken)
    {
        if (!ChannelAvailable(out DeferredApplyResult unavailable))
            return unavailable;

        SaveResult verified = new SettingsSaveSession(_channel)
            .VerifySavedAfterPowerCycle(_plan!.ToBaselineSnapshot(), [Expected(_plan.From)]);
        if (verified.Outcome == SaveOutcome.Disconnected)
            return Refuse("verify-unavailable", $"baseline verification capture unavailable ({verified.Detail}); state unchanged, reconnect and retry verification explicitly", verified, retryableUnavailable: true);
        if (verified.Outcome != SaveOutcome.Verified)
        {
            return Terminal([], stageToken,
                $"baseline verification ({kind}) outcome {verified.Outcome}: {verified.Detail}; stopped", verified);
        }

        var receipt = new DeferredPersistedReceipt(
            _plan.ApprovalHash, kind, _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _channel.SessionGeneration);
        if (successStage == DeferredApplyStage.FinalBootVerifiedAwaitingPowerCycleVerify)
            _finalBootReceipt = receipt;
        _stage = successStage;
        return Ok([], kind, successDetail, save: verified, persistedReceipt: receipt);
    }

    private bool BoundPlan(DeferredApplyPlan? plan, out DeferredApplyResult? refused)
    {
        if (_plan is null || plan is null || !ReferenceEquals(plan, _plan))
        {
            refused = Refuse("session-binding", "plan was not previewed in this live operation session; new preview required, nothing sent");
            return false;
        }

        refused = null;
        return true;
    }

    private bool ChannelAvailable(out DeferredApplyResult unavailable)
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

    private bool WriteReceiptMatches(DeferredWriteReceipt? actual, DeferredWriteReceipt? expected, string label, string? readbackClass)
        => actual is not null && expected is not null
           && actual.PlanHash == expected.PlanHash
           && actual.Label == label && actual.Label == expected.Label
           && actual.Scenario == expected.Scenario
           && actual.Field == expected.Field && actual.Index == expected.Index
           && actual.From == expected.From && actual.To == expected.To
           && (readbackClass is null || actual.ReadbackClass == readbackClass)
           && actual.ReadbackClass == expected.ReadbackClass
           && actual.ReadbackValue == expected.ReadbackValue
           && actual.DeviceSerialFingerprint == expected.DeviceSerialFingerprint
           && actual.DeviceIdFingerprint == expected.DeviceIdFingerprint
           && actual.Tuple.Equals(expected.Tuple)
           && actual.GenerationAtWrite == expected.GenerationAtWrite;

    private static bool SaveReceiptMatches(DeferredSaveReceipt? actual, DeferredSaveReceipt? expected, string label)
        => actual is not null && expected is not null
           && actual.PlanHash == expected.PlanHash
           && actual.Label == label && actual.Label == expected.Label
           && actual.DeviceSerialFingerprint == expected.DeviceSerialFingerprint
           && actual.DeviceIdFingerprint == expected.DeviceIdFingerprint
           && actual.Tuple.Equals(expected.Tuple)
           && actual.GenerationAtSend == expected.GenerationAtSend;

    private static bool PersistedMatches(DeferredPersistedReceipt? actual, DeferredPersistedReceipt? expected, string kind)
        => actual is not null && expected is not null
           && actual.PlanHash == expected.PlanHash
           && actual.Kind == kind && actual.Kind == expected.Kind
           && actual.DeviceSerialFingerprint == expected.DeviceSerialFingerprint
           && actual.DeviceIdFingerprint == expected.DeviceIdFingerprint
           && actual.Tuple.Equals(expected.Tuple)
           && actual.GenerationAtVerify == expected.GenerationAtVerify;

    private static bool SameIdentity(DeferredApplyPlan plan, SettingsSnapshot fresh)
        => plan.DeviceSerialFingerprint is { Length: > 0 }
           && plan.DeviceIdFingerprint is { Length: > 0 }
           && string.Equals(fresh.DeviceSerialFingerprint, plan.DeviceSerialFingerprint, StringComparison.Ordinal)
           && string.Equals(fresh.DeviceIdFingerprint, plan.DeviceIdFingerprint, StringComparison.Ordinal)
           && fresh.Firmware.Equals(plan.Tuple)
           && fresh.IsRegistered == plan.IsRegistered;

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

    private ExpectedPersistedValue Expected(long value) => _plan!.Field == FieldId.ResetCenterOnZ0
        ? new ExpectedPersistedValue(FieldId.PinMode, 8, value == 1 ? 7 : 0)
        : new ExpectedPersistedValue(_plan.Field, _plan.Index, value);

    private static TrialAdmission BuildTrial(DeferredApplyPlan plan)
    {
        return new TrialAdmission(plan.WaveId, plan.Tuple, plan.IsRegistered,
        [
            new AuthorizedWriteTransition(plan.Field, plan.Index, plan.From, plan.To, false),
            new AuthorizedWriteTransition(plan.Field, plan.Index, plan.To, plan.From, true),
        ]);
    }

    private DeferredApplyResult Ok(
        IReadOnlyList<SettingsWriteResult> results, string stage, string detail,
        SaveResult? save = null,
        DeferredWriteReceipt? writeReceipt = null,
        DeferredSaveReceipt? saveReceipt = null,
        DeferredPersistedReceipt? persistedReceipt = null)
        => new(true, stage, detail, results, save, writeReceipt, saveReceipt, persistedReceipt,
            BuildReport(stage, completed: true, detail, results, save));

    private DeferredApplyResult Refuse(string stage, string detail, SaveResult? save = null, bool retryableUnavailable = false)
        => new(false, stage, detail, [], save, ReportText: BuildReport(stage, completed: false, detail, [], save), RetryableUnavailable: retryableUnavailable);

    private DeferredApplyResult Terminal(
        IReadOnlyList<SettingsWriteResult> results, string stage, string detail, SaveResult? save)
    {
        _stage = DeferredApplyStage.Stopped;
        return new(false, stage, detail, results, save, ReportText: BuildReport(stage, completed: false, detail, results, save)
            + "Operation stopped; no automatic retry, rollback or Save was performed.");
    }

    private string BuildReport(string stage, bool completed, string detail,
        IReadOnlyList<SettingsWriteResult> results, SaveResult? save)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"DeferredApply: {_plan?.WaveId ?? "(no plan)"}");
        if (_plan is not null)
        {
            sb.AppendLine($"Firmware tuple: {_plan.Tuple}; License: {(_plan.IsRegistered ? "PRO" : "Light")}");
            sb.AppendLine($"Approval hash: {_plan.ApprovalHash}");
        }

        sb.AppendLine($"Stage: {stage}; Completed: {completed}; Operation stage: {_stage}");
        sb.AppendLine($"Detail: {detail}");
        foreach (SettingsWriteResult r in results)
            sb.AppendLine($"  write {r.Field}[{r.Index}] {r.ExpectedBefore}->{r.TargetValue}: {r.Outcome} (readback {r.ReadbackValue})");
        if (save is not null)
            sb.AppendLine($"  save outcome: {save.Outcome} ({save.Detail})");
        return sb.ToString();
    }

    private static string StageHash(string planHash, string stage)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(planHash + "|" + stage))).ToLowerInvariant();
}
