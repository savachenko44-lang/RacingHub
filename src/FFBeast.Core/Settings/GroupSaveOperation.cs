using System.Security.Cryptography;
using System.Text;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Settings;

/// <summary>Stages of the protected E8.5.3 group-Save operation. Mutating stages never
/// advance on a failed verification: unexpected deviations land in <see cref="Stopped"/>.</summary>
public enum GroupSaveStage
{
    NotPreviewed,
    Previewed,
    WrittenAwaitingSave1,
    Save1SentAwaitingRebootVerify,
    RebootVerifiedAwaitingPowerCycleVerify,
    PersistedConfirmed,
    RestoredAwaitingSave2,
    Save2SentAwaitingRebootVerify,
    RebootVerifiedAwaitingFinalPowerCycleVerify,
    Completed,
    Stopped,
}

/// <summary>Explicit owner approval of one exact stage hash of a group-Save plan.</summary>
public sealed record GroupSaveApproval(string ApprovedHash, bool OwnerConfirmed);

/// <summary>Operator attestation that the physical event a verification relies on
/// (controller reboot after Save, or a full owner power-off/on cycle) happened.</summary>
public sealed record GroupSaveVerificationAttestation(bool OwnerConfirmed);

/// <summary>Immutable E8.5.3 group-Save plan: exact 11 transitions (PowerLimit first,
/// restored last) derived from one preview baseline, bound to the preview channel
/// generation and masked device fingerprints. The approval hash covers all contents;
/// each mutating stage has its own derived approval hash so no stage permission can
/// be reused for another stage.</summary>
public sealed class GroupSavePlan
{
    public const string PlanWaveId = "E8.5.3-GROUP-SAVE-11";

    /// <summary>Operator attestations required before the write stage.</summary>
    public static IReadOnlyList<string> RequiredSafetyAttestations { get; } =
        ["wheel-stationary", "hands-off", "power-reduction-order-acknowledged"];

    internal GroupSavePlan(
        FirmwareVersion tuple,
        bool isRegistered,
        string? deviceSerialFingerprint,
        string? deviceIdFingerprint,
        Guid previewGeneration,
        IReadOnlyList<string> safetyAttestations,
        IReadOnlyList<SettingsSnapshotValue> baselineValues,
        IReadOnlyList<WavePlannedTransition> transitions,
        string approvalHash,
        string save1ApprovalHash,
        string restoreApprovalHash,
        string save2ApprovalHash)
    {
        Tuple = tuple;
        IsRegistered = isRegistered;
        DeviceSerialFingerprint = deviceSerialFingerprint;
        DeviceIdFingerprint = deviceIdFingerprint;
        PreviewGeneration = previewGeneration;
        SafetyAttestations = safetyAttestations;
        BaselineValues = baselineValues;
        Transitions = transitions;
        ApprovalHash = approvalHash;
        Save1ApprovalHash = save1ApprovalHash;
        RestoreApprovalHash = restoreApprovalHash;
        Save2ApprovalHash = save2ApprovalHash;
    }

    public FirmwareVersion Tuple { get; }
    public bool IsRegistered { get; }
    public string? DeviceSerialFingerprint { get; }
    public string? DeviceIdFingerprint { get; }
    /// <summary>Connection generation of the channel this plan was previewed on.</summary>
    public Guid PreviewGeneration { get; }
    public IReadOnlyList<string> SafetyAttestations { get; }
    public IReadOnlyList<SettingsSnapshotValue> BaselineValues { get; }
    /// <summary>Exact transitions in write order (PowerLimit first; restore is the reverse, PowerLimit last).</summary>
    public IReadOnlyList<WavePlannedTransition> Transitions { get; }
    public string ApprovalHash { get; }
    public string Save1ApprovalHash { get; }
    public string RestoreApprovalHash { get; }
    public string Save2ApprovalHash { get; }

    internal SettingsSnapshot ToBaselineSnapshot() => BuildSnapshot(BaselineValues);

    internal SettingsSnapshot ExpectedAfterGroupSnapshot()
    {
        var values = BaselineValues.Select(v => new SettingsSnapshotValue(v.Field, v.Index, v.Value)).ToList();
        foreach (WavePlannedTransition t in Transitions)
        {
            int i = values.FindIndex(v => v.Field == t.Field && v.Index == t.Index);
            if (i < 0)
                throw new InvalidOperationException($"Baseline has no entry for {t.Field}[{t.Index}].");
            values[i] = new SettingsSnapshotValue(t.Field, t.Index, t.To);
        }

        return BuildSnapshot(values);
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
}

/// <summary>Receipt of the verified group write (all 11 values, full-snapshot diff).
/// Created only by the operation after a successful write+verify; cannot be forged by callers.</summary>
public sealed class GroupSaveWriteReceipt
{
    internal GroupSaveWriteReceipt(string planHash, string? serial, string? device, FirmwareVersion tuple, Guid generationAtWrite)
    {
        PlanHash = planHash;
        DeviceSerialFingerprint = serial;
        DeviceIdFingerprint = device;
        Tuple = tuple;
        GenerationAtWrite = generationAtWrite;
    }

    public string PlanHash { get; }
    public string? DeviceSerialFingerprint { get; }
    public string? DeviceIdFingerprint { get; }
    public FirmwareVersion Tuple { get; }
    public Guid GenerationAtWrite { get; }
}

/// <summary>Receipt of one physically sent group Save (Save#1 or Save#2).</summary>
public sealed class GroupSaveSaveReceipt
{
    internal GroupSaveSaveReceipt(string planHash, string label, string? serial, string? device, FirmwareVersion tuple, Guid generationAtSend)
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
public sealed class GroupSavePersistedReceipt
{
    internal GroupSavePersistedReceipt(string planHash, string kind, string? serial, string? device, FirmwareVersion tuple, Guid generationAtVerify)
    {
        PlanHash = planHash;
        Kind = kind;
        DeviceSerialFingerprint = serial;
        DeviceIdFingerprint = device;
        Tuple = tuple;
        GenerationAtVerify = generationAtVerify;
    }

    public string PlanHash { get; }
    /// <summary>"after-save-reboot" or "after-power-cycle".</summary>
    public string Kind { get; }
    public string? DeviceSerialFingerprint { get; }
    public string? DeviceIdFingerprint { get; }
    public FirmwareVersion Tuple { get; }
    public Guid GenerationAtVerify { get; }
}

/// <summary>Receipt of the verified restore to baseline (reverse order, PowerLimit last).</summary>
public sealed class GroupSaveRestoreReceipt
{
    internal GroupSaveRestoreReceipt(string planHash, string? serial, string? device, FirmwareVersion tuple, Guid generationAtRestore)
    {
        PlanHash = planHash;
        DeviceSerialFingerprint = serial;
        DeviceIdFingerprint = device;
        Tuple = tuple;
        GenerationAtRestore = generationAtRestore;
    }

    public string PlanHash { get; }
    public string? DeviceSerialFingerprint { get; }
    public string? DeviceIdFingerprint { get; }
    public FirmwareVersion Tuple { get; }
    public Guid GenerationAtRestore { get; }
}

/// <summary>Result of one group-Save stage call. Entry refusal (missing approval/binding)
/// leaves the stage unchanged; a deviation during a mutating or verification stage is
/// terminal (<see cref="GroupSaveStage.Stopped"/>) with no automatic retry, rollback or Save.</summary>
public sealed record GroupSaveResult(
    bool Completed,
    string Stage,
    string Detail,
    IReadOnlyList<SettingsWriteResult> WriteResults,
    SaveResult? Save = null,
    GroupSaveWriteReceipt? WriteReceipt = null,
    GroupSaveSaveReceipt? SaveReceipt = null,
    GroupSavePersistedReceipt? PersistedReceipt = null,
    GroupSaveRestoreReceipt? RestoreReceipt = null,
    string ReportText = "");

/// <summary>
/// Protected E8.5.3 group-Save operation, built only on the existing generalized
/// writer (<see cref="SettingsWriter"/>), the generalized Save session
/// (<see cref="SettingsSaveSession"/>) and the shared per-channel operation gate.
/// There is no direct HID send path here. Sequence: preview/fresh capture, group
/// write with NO immediate restore, stop awaiting separate Save#1 approval, one
/// Save, persisted verification on a later connection generation after the
/// Save-initiated reboot and again after an owner full power cycle, restore
/// (reverse order) only after persisted confirmation, separate Save#2 approval,
/// then final baseline verification in two distinct steps: after the
/// Save-initiated reboot and, on yet another new generation, after a separate
/// owner-confirmed full power-off/on cycle. A generation change alone (e.g. a
/// USB reconnect) never proves a power-off; that remains the owner's explicit
/// attestation. Existing wave
/// behavior (W1–W7) is untouched; ForceEnabled/PinMode deferred-application
/// scenarios are deliberately not part of this operation.
/// </summary>
public sealed class GroupSaveOperation
{
    // Agreed group (E8_5_3_PLAN §4): write order, PowerLimit first / restored last.
    private static readonly (FieldId Field, long ExpectedFrom, long To)[] Spec =
    [
        (FieldId.PowerLimit, 50, 30),
        (FieldId.StaticDampeningStrength, 2, 3),
        (FieldId.DirectXSpringStrength, 0, 50),
        (FieldId.DirectXConstantStrength, 100, 50),
        (FieldId.DirectXPeriodicStrength, 30, 60),
        (FieldId.TotalEffectStrength, 100, 50),
        (FieldId.SoftStopStrength, 100, 50),
        (FieldId.SoftStopDampeningStrength, 0, 5),
        (FieldId.DynamicDampeningStrength, 12, 50),
        (FieldId.PositionSmoothing, 0, 10),
        (FieldId.SpeedBufferSize, 2, 4),
    ];

    /// <summary>Serializes stage execution of this instance (fix1): stages of one
    /// operation instance never run concurrently; the underlying channel gate
    /// still serializes against other operations/writers.</summary>
    private readonly object _sync = new();
    /// <summary>Every connection generation this instance has ever bound to (preview
    /// plus every attached channel); a generation may never be reused within one
    /// operation, even after moving on to a later channel.</summary>
    private readonly HashSet<Guid> _seenGenerations = [];
    private readonly FirmwareCompatibility _compatibility;
    private readonly ISettingsConfirmation? _confirmation;
    private readonly ISettingsOperationJournal? _journal;
    private IFFBeastChannel _channel;

    private GroupSavePlan? _plan;
    private GroupSaveStage _stage = GroupSaveStage.NotPreviewed;
    private GroupSaveWriteReceipt? _writeReceipt;
    private GroupSaveSaveReceipt? _save1Receipt;
    private GroupSavePersistedReceipt? _rebootReceipt;
    private GroupSavePersistedReceipt? _powerCycleReceipt;
    private GroupSaveRestoreReceipt? _restoreReceipt;
    private GroupSaveSaveReceipt? _save2Receipt;
    private GroupSavePersistedReceipt? _finalRebootReceipt;

    public GroupSaveOperation(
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

    /// <summary>Current stage of this operation instance.</summary>
    public GroupSaveStage CurrentStage
    {
        get { lock (_sync) return _stage; }
    }

    /// <summary>Read-only preview on this operation's live connection: captures the
    /// 93-value baseline, binds the plan to this channel generation and the masked
    /// device identity, and derives the per-stage approval hashes. Sends nothing.
    /// Refused when any group field is not at its agreed baseline value.</summary>
    public GroupSavePlan Preview(IEnumerable<string>? safetyAttestations = null)
    {
        lock (_sync)
            return PreviewCore(safetyAttestations);
    }

    private GroupSavePlan PreviewCore(IEnumerable<string>? safetyAttestations = null)
    {
        // Fix1: an unfinished operation can never be silently reset by a new
        // preview (that would abandon e.g. a not-yet-Saved#2 restore while flash
        // still holds the test values). Fix2: a terminally stopped operation can
        // never be relaunched from this instance either — flash state after a
        // stop is unconfirmed, and a fresh start requires a fresh instance whose
        // preview capture must first prove the agreed baseline. Re-preview is
        // only for a fresh, already previewed (nothing sent) or completed cycle.
        if (_stage is not (GroupSaveStage.NotPreviewed or GroupSaveStage.Previewed
            or GroupSaveStage.Completed))
        {
            throw new InvalidOperationException(
                $"Preview refused: operation is in stage {_stage}; resetting an unfinished operation is forbidden.");
        }

        Guid generation = _channel.SessionGeneration;
        SettingsSnapshot baseline = SettingsSnapshot.CaptureFromChannel(_channel);
        if (_channel.SessionGeneration != generation)
            throw new InvalidOperationException("Connection generation changed during preview capture; preview refused.");
        _seenGenerations.Clear();
        _seenGenerations.Add(generation);
        if (string.IsNullOrEmpty(baseline.DeviceSerialFingerprint)
            || string.IsNullOrEmpty(baseline.DeviceIdFingerprint))
        {
            throw new InvalidOperationException(
                "Preview refused: device fingerprints are missing; identity binding requires both non-empty fingerprints.");
        }

        var transitions = new List<WavePlannedTransition>();
        foreach ((FieldId field, long expectedFrom, long to) in Spec)
        {
            long? from = baseline.GetValue(field, 0);
            if (from is null || from.Value != expectedFrom)
            {
                throw new InvalidOperationException(
                    $"Group baseline refused: {field}[0] is {from?.ToString() ?? "unknown"}, agreed group expects {expectedFrom}; no preview created.");
            }

            transitions.Add(new WavePlannedTransition(field, 0, expectedFrom, to));
        }

        var attestations = (safetyAttestations ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(a => a, StringComparer.Ordinal)
            .ToList();
        var values = baseline.Values
            .OrderBy(v => (byte)v.Field).ThenBy(v => v.Index).ToList();

        string approvalHash = WaveManifest.ComputeHash(
            GroupSavePlan.PlanWaveId, false, baseline.Firmware, baseline.IsRegistered,
            baseline.DeviceSerialFingerprint, baseline.DeviceIdFingerprint, generation,
            safePowerStageAttested: false, brakingJustification: null, attestations,
            values, transitions, [], [], []);

        _plan = new GroupSavePlan(
            baseline.Firmware, baseline.IsRegistered,
            baseline.DeviceSerialFingerprint, baseline.DeviceIdFingerprint,
            generation, attestations, values, transitions, approvalHash,
            StageHash(approvalHash, "save1"), StageHash(approvalHash, "restore"), StageHash(approvalHash, "save2"));
        _writeReceipt = null;
        _save1Receipt = null;
        _rebootReceipt = null;
        _powerCycleReceipt = null;
        _restoreReceipt = null;
        _save2Receipt = null;
        _finalRebootReceipt = null;
        _stage = GroupSaveStage.Previewed;
        return _plan;
    }

    /// <summary>Adopts a replacement channel (new connection generation) after a Save
    /// reboot or owner power cycle. Allowed only in awaiting-verification stages;
    /// identity and expected snapshot are re-verified by the verify stages.</summary>
    public void AttachChannel(IFFBeastChannel channel)
    {
        lock (_sync)
            AttachChannelCore(channel);
    }

    private void AttachChannelCore(IFFBeastChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (_stage is not (GroupSaveStage.Save1SentAwaitingRebootVerify
            or GroupSaveStage.RebootVerifiedAwaitingPowerCycleVerify
            or GroupSaveStage.Save2SentAwaitingRebootVerify
            or GroupSaveStage.RebootVerifiedAwaitingFinalPowerCycleVerify
            or GroupSaveStage.PersistedConfirmed))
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
        {
            throw new ArgumentException(
                "Attached channel is not a strict FFBeast vendor candidate (VID/PID/usage/caps); refused.",
                nameof(channel));
        }

        if (!_seenGenerations.Add(channel.SessionGeneration))
        {
            throw new ArgumentException(
                "Attached channel generation was already seen by this operation; generations must be unique across channel replacements.",
                nameof(channel));
        }

        _channel = channel;
    }

    /// <summary>Stage 1: writes the 11 test values (PowerLimit first) under the channel
    /// gate with per-field read-back, then verifies the full 93-value snapshot.
    /// No restore is performed. Stops in WrittenAwaitingSave1 on success.</summary>
    public GroupSaveResult WriteGroup(GroupSavePlan plan, GroupSaveApproval approval)
    {
        lock (_sync)
            return WriteGroupCore(plan, approval);
    }

    private GroupSaveResult WriteGroupCore(GroupSavePlan plan, GroupSaveApproval approval)
    {
        var results = new List<SettingsWriteResult>();
        if (!BoundPlan(plan, out GroupSaveResult? refused))
            return refused!;
        if (_stage == GroupSaveStage.Stopped)
            return Refuse("stopped", "operation is stopped after a deviation; new preview required, nothing sent");
        if (_stage != GroupSaveStage.Previewed)
            return Refuse("stage", $"write stage requires Previewed, current stage is {_stage}");
        if (!Approved(approval, _plan!.ApprovalHash))
            return Refuse("owner-approval", "explicit owner approval of this exact plan hash is required; nothing sent");
        string[] missing = [.. GroupSavePlan.RequiredSafetyAttestations
            .Where(c => !_plan.SafetyAttestations.Contains(c, StringComparer.Ordinal))];
        if (missing.Length > 0)
            return Refuse("safety-attestation", $"missing required safety attestations: {string.Join(", ", missing)}; nothing sent");
        if (_channel.SessionGeneration != _plan.PreviewGeneration)
            return Refuse("session-binding", "channel generation differs from the preview generation; new preview required, nothing sent");

        var writer = new SettingsWriter(_channel, _compatibility, BuildTrial(_plan), _confirmation, _journal);
        using IDisposable? lease = writer.TryAcquireExclusiveScope();
        if (lease is null)
            return Refuse("busy", "another modifying operation holds the channel gate; write refused as Busy");

        SettingsSnapshot baseline = _plan.ToBaselineSnapshot();
        if (!TryCapture(out SettingsSnapshot fresh))
            return Terminal(results, "preview-revalidation", "baseline revalidation capture failed; stopped, nothing sent", null);
        if (!SameIdentity(_plan, fresh))
            return Terminal(results, "device-binding", "live device fingerprints do not match the preview device; stopped, nothing sent", null);
        if (!BaselineMatches(baseline, fresh) || _channel.SessionGeneration != _plan.PreviewGeneration)
            return Terminal(results, "preview-revalidation", "live state or generation differs from the approved preview; stopped, nothing sent", null);

        GroupWriteResult group = writer.ExecuteGroupForCycle(fresh,
            [.. _plan.Transitions.Select(t => new GroupWriteOperation(t.Field, t.Index, t.From, t.To))]);
        results.AddRange(group.Results);
        if (!group.Completed)
            return Terminal(results, "write-group", $"group stopped at operation {group.FailedIndex}; no restore attempted, no Save", null);

        SettingsSnapshot expected = _plan.ExpectedAfterGroupSnapshot();
        if (!TryCapture(out SettingsSnapshot after) || !DiffIsZero(expected, after))
            return Terminal(results, "verify-group", "post-group snapshot does not equal baseline + expected group changes; stopped, no restore attempted, no Save", null);

        _writeReceipt = new GroupSaveWriteReceipt(
            _plan.ApprovalHash, _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _plan.PreviewGeneration);
        _stage = GroupSaveStage.WrittenAwaitingSave1;
        return Ok(results, "written-awaiting-save1",
            "11 test values written and full snapshot verified; no restore performed; awaiting separate Save#1 approval",
            writeReceipt: _writeReceipt);
    }

    /// <summary>Stage 2: sends exactly one Save (#1) through the generalized Save
    /// session after it re-verifies live == baseline + 11 test values. Requires the
    /// write receipt and the separate Save#1 stage approval.</summary>
    public GroupSaveResult SendSave1(GroupSavePlan plan, GroupSaveApproval approval, GroupSaveWriteReceipt? writeReceipt)
    {
        lock (_sync)
            return SendSave1Core(plan, approval, writeReceipt);
    }

    private GroupSaveResult SendSave1Core(GroupSavePlan plan, GroupSaveApproval approval, GroupSaveWriteReceipt? writeReceipt)
    {
        if (!BoundPlan(plan, out GroupSaveResult? refused))
            return refused!;
        if (_stage == GroupSaveStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing sent");
        if (_stage != GroupSaveStage.WrittenAwaitingSave1)
            return Refuse("stage", $"Save#1 requires WrittenAwaitingSave1, current stage is {_stage}");
        if (!Approved(approval, _plan!.Save1ApprovalHash))
            return Refuse("owner-approval", "separate Save#1 approval of the exact stage hash is required; nothing sent");
        if (!ReceiptMatches(writeReceipt, _writeReceipt))
            return Refuse("write-receipt", "no valid write receipt bound to this plan; Save#1 refused, nothing sent");
        if (_channel.SessionGeneration != _writeReceipt!.GenerationAtWrite)
            return Terminal([], "session-binding", "connection generation changed since the verified write; Save#1 refused without a fresh full-snapshot revalidation on the write generation, stopped, nothing sent", null);

        Guid generationAtSend = _channel.SessionGeneration;
        SaveResult save = new SettingsSaveSession(_channel)
            .SendSaveAfterVerifySet(_plan.ToBaselineSnapshot(), ExpectedTestSet());
        if (save.Outcome == SaveOutcome.Busy)
            return Refuse("busy", $"Save#1 rejected as Busy ({save.Detail}); nothing sent", save);
        if (save.Outcome != SaveOutcome.SaveSent)
            return Terminal([], "save1-send", $"Save#1 outcome {save.Outcome}: {save.Detail}; stopped, no retry", save);

        _save1Receipt = new GroupSaveSaveReceipt(
            _plan.ApprovalHash, "Save#1", _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, generationAtSend);
        _stage = GroupSaveStage.Save1SentAwaitingRebootVerify;
        return Ok([], "save1-sent-awaiting-reboot-verify",
            "Save#1 sent exactly once; awaiting verification after the Save-initiated reboot on a new connection generation",
            save: save, saveReceipt: _save1Receipt);
    }

    /// <summary>Stage 3a: verifies the persisted test values after the Save-initiated
    /// reboot. Requires a changed connection generation, owner reboot attestation,
    /// matching device identity, and baseline+11 as the exact full diff.</summary>
    public GroupSaveResult VerifyPersistedAfterSaveReboot(
        GroupSavePlan plan, GroupSaveVerificationAttestation attestation, GroupSaveSaveReceipt? saveReceipt)
    {
        lock (_sync)
            return VerifyPersistedAfterSaveRebootCore(plan, attestation, saveReceipt);
    }

    private GroupSaveResult VerifyPersistedAfterSaveRebootCore(
        GroupSavePlan plan, GroupSaveVerificationAttestation attestation, GroupSaveSaveReceipt? saveReceipt)
    {
        if (!BoundPlan(plan, out GroupSaveResult? refused))
            return refused!;
        if (_stage == GroupSaveStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing verified");
        if (_stage != GroupSaveStage.Save1SentAwaitingRebootVerify)
            return Refuse("stage", $"reboot verification requires Save1SentAwaitingRebootVerify, current stage is {_stage}");
        if (attestation is null || !attestation.OwnerConfirmed)
            return Refuse("attestation", "owner attestation of the Save-initiated reboot is required");
        if (!SaveReceiptMatches(saveReceipt, _save1Receipt, "Save#1"))
            return Refuse("save-receipt", "no valid Save#1 receipt bound to this plan");
        if (_channel.SessionGeneration == _save1Receipt!.GenerationAtSend)
            return Terminal([], "generation", "connection generation unchanged since Save#1; reboot not evidenced; stopped, no restore", null);

        return VerifyPersistedCore("after-save-reboot", ExpectedTestSet(), isFinalPowerCycle: false);
    }

    /// <summary>Stage 3b: verifies the test values again after a full owner
    /// power-off/on cycle (another generation change). Only after this
    /// confirmation may restore proceed.</summary>
    public GroupSaveResult VerifyPersistedAfterPowerCycle(
        GroupSavePlan plan, GroupSaveVerificationAttestation attestation, GroupSavePersistedReceipt? rebootReceipt)
    {
        lock (_sync)
            return VerifyPersistedAfterPowerCycleCore(plan, attestation, rebootReceipt);
    }

    private GroupSaveResult VerifyPersistedAfterPowerCycleCore(
        GroupSavePlan plan, GroupSaveVerificationAttestation attestation, GroupSavePersistedReceipt? rebootReceipt)
    {
        if (!BoundPlan(plan, out GroupSaveResult? refused))
            return refused!;
        if (_stage == GroupSaveStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing verified");
        if (_stage != GroupSaveStage.RebootVerifiedAwaitingPowerCycleVerify)
            return Refuse("stage", $"power-cycle verification requires RebootVerifiedAwaitingPowerCycleVerify, current stage is {_stage}");
        if (attestation is null || !attestation.OwnerConfirmed)
            return Refuse("attestation", "owner attestation of the full power-off/on cycle is required");
        if (!PersistedMatches(rebootReceipt, _rebootReceipt, "after-save-reboot"))
            return Refuse("persisted-receipt", "no valid after-save-reboot receipt bound to this plan");
        if (_channel.SessionGeneration == _rebootReceipt!.GenerationAtVerify)
            return Terminal([], "generation", "connection generation unchanged since reboot verification; power cycle not evidenced; stopped, no restore", null);

        return VerifyPersistedCore("after-power-cycle", ExpectedTestSet(), isFinalPowerCycle: true);
    }

    /// <summary>Stage 4: restores the 11 baseline values in exact reverse order
    /// (PowerLimit last), only after persisted confirmation and with the separate
    /// restore approval. Verifies the full snapshot equals baseline.</summary>
    public GroupSaveResult RestoreGroup(
        GroupSavePlan plan, GroupSaveApproval approval, GroupSavePersistedReceipt? persistedReceipt)
    {
        lock (_sync)
            return RestoreGroupCore(plan, approval, persistedReceipt);
    }

    private GroupSaveResult RestoreGroupCore(
        GroupSavePlan plan, GroupSaveApproval approval, GroupSavePersistedReceipt? persistedReceipt)
    {
        var results = new List<SettingsWriteResult>();
        if (!BoundPlan(plan, out GroupSaveResult? refused))
            return refused!;
        if (_stage == GroupSaveStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing sent");
        if (_stage != GroupSaveStage.PersistedConfirmed)
            return Refuse("stage", $"restore requires PersistedConfirmed, current stage is {_stage}");
        if (!Approved(approval, _plan!.RestoreApprovalHash))
            return Refuse("owner-approval", "separate restore approval of the exact stage hash is required; nothing sent");
        if (!PersistedMatches(persistedReceipt, _powerCycleReceipt, "after-power-cycle"))
            return Refuse("persisted-receipt", "no valid after-power-cycle receipt bound to this plan; restore refused, nothing sent");

        var writer = new SettingsWriter(_channel, _compatibility, BuildTrial(_plan), _confirmation, _journal);
        using IDisposable? lease = writer.TryAcquireExclusiveScope();
        if (lease is null)
            return Refuse("busy", "another modifying operation holds the channel gate; restore refused as Busy");

        if (!TryCapture(out SettingsSnapshot fresh))
            return Terminal(results, "restore-revalidation", "pre-restore capture failed; stopped, no restore attempted", null);
        if (!SameIdentity(_plan, fresh))
            return Terminal(results, "device-binding", "live device fingerprints do not match the preview device; stopped, no restore attempted", null);
        SettingsSnapshot expectedPersisted = _plan.ExpectedAfterGroupSnapshot();
        if (!DiffIsZero(expectedPersisted, fresh))
            return Terminal(results, "restore-revalidation", "live state differs from the confirmed persisted test values; stopped, no restore attempted, no Save", null);

        GroupWriteResult restore = writer.ExecuteGroupForCycle(fresh,
            [.. _plan.Transitions.Reverse().Select(t => new GroupWriteOperation(t.Field, t.Index, t.To, t.From))],
            isRestore: true);
        results.AddRange(restore.Results);
        if (!restore.Completed)
            return Terminal(results, "restore-group", $"restore stopped at operation {restore.FailedIndex}; no Save, manual recovery decision required", null);

        SettingsSnapshot baseline = _plan.ToBaselineSnapshot();
        if (!TryCapture(out SettingsSnapshot after) || !DiffIsZero(baseline, after))
            return Terminal(results, "restore-verify", "post-restore snapshot differs from baseline; stopped, no Save", null);

        _restoreReceipt = new GroupSaveRestoreReceipt(
            _plan.ApprovalHash, _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _channel.SessionGeneration);
        _stage = GroupSaveStage.RestoredAwaitingSave2;
        return Ok(results, "restored-awaiting-save2",
            "baseline values restored (PowerLimit last) and full snapshot verified; awaiting separate Save#2 approval",
            restoreReceipt: _restoreReceipt);
    }

    /// <summary>Stage 5a: sends exactly one Save (#2) persisting the restored
    /// baseline values, through the generalized Save session. Requires the restore
    /// receipt and the separate Save#2 stage approval.</summary>
    public GroupSaveResult SendSave2(GroupSavePlan plan, GroupSaveApproval approval, GroupSaveRestoreReceipt? restoreReceipt)
    {
        lock (_sync)
            return SendSave2Core(plan, approval, restoreReceipt);
    }

    private GroupSaveResult SendSave2Core(GroupSavePlan plan, GroupSaveApproval approval, GroupSaveRestoreReceipt? restoreReceipt)
    {
        if (!BoundPlan(plan, out GroupSaveResult? refused))
            return refused!;
        if (_stage == GroupSaveStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing sent");
        if (_stage != GroupSaveStage.RestoredAwaitingSave2)
            return Refuse("stage", $"Save#2 requires RestoredAwaitingSave2, current stage is {_stage}");
        if (!Approved(approval, _plan!.Save2ApprovalHash))
            return Refuse("owner-approval", "separate Save#2 approval of the exact stage hash is required; nothing sent");
        if (!RestoreReceiptMatches(restoreReceipt))
            return Refuse("restore-receipt", "no valid restore receipt bound to this plan; Save#2 refused, nothing sent");
        if (_channel.SessionGeneration != _restoreReceipt!.GenerationAtRestore)
            return Terminal([], "session-binding", "connection generation changed since the verified restore; Save#2 refused without a fresh full-snapshot revalidation on the restore generation, stopped, nothing sent", null);

        Guid generationAtSend = _channel.SessionGeneration;
        SaveResult save = new SettingsSaveSession(_channel)
            .SendSaveAfterVerifySet(_plan.ToBaselineSnapshot(), ExpectedBaselineSet());
        if (save.Outcome == SaveOutcome.Busy)
            return Refuse("busy", $"Save#2 rejected as Busy ({save.Detail}); nothing sent", save);
        if (save.Outcome != SaveOutcome.SaveSent)
            return Terminal([], "save2-send", $"Save#2 outcome {save.Outcome}: {save.Detail}; stopped, no retry", save);

        _save2Receipt = new GroupSaveSaveReceipt(
            _plan.ApprovalHash, "Save#2", _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, generationAtSend);
        _stage = GroupSaveStage.Save2SentAwaitingRebootVerify;
        return Ok([], "save2-sent-awaiting-reboot-verify",
            "Save#2 sent exactly once; awaiting baseline verification after the Save-initiated reboot, then a separate verification after a full power-off/on cycle",
            save: save, saveReceipt: _save2Receipt);
    }

    /// <summary>Stage 5b: baseline verification after the Save#2-initiated reboot.
    /// Requires a new connection generation, owner confirmation of that reboot,
    /// matching identity and baseline as the exact full snapshot. This step alone
    /// does NOT complete the operation: a separate full power-off/on cycle and
    /// its own verification must follow (a USB reconnect by itself proves no
    /// power-off).</summary>
    public GroupSaveResult VerifyFinalAfterSaveReboot(
        GroupSavePlan plan, GroupSaveVerificationAttestation attestation, GroupSaveSaveReceipt? saveReceipt)
    {
        lock (_sync)
            return VerifyFinalAfterSaveRebootCore(plan, attestation, saveReceipt);
    }

    private GroupSaveResult VerifyFinalAfterSaveRebootCore(
        GroupSavePlan plan, GroupSaveVerificationAttestation attestation, GroupSaveSaveReceipt? saveReceipt)
    {
        if (!BoundPlan(plan, out GroupSaveResult? refused))
            return refused!;
        if (_stage == GroupSaveStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing verified");
        if (_stage != GroupSaveStage.Save2SentAwaitingRebootVerify)
            return Refuse("stage", $"final reboot verification requires Save2SentAwaitingRebootVerify, current stage is {_stage}");
        if (attestation is null || !attestation.OwnerConfirmed)
            return Refuse("attestation", "owner confirmation of the Save#2-initiated reboot is required");
        if (!SaveReceiptMatches(saveReceipt, _save2Receipt, "Save#2"))
            return Refuse("save-receipt", "no valid Save#2 receipt bound to this plan");
        if (_channel.SessionGeneration == _save2Receipt!.GenerationAtSend)
            return Terminal([], "generation", "connection generation unchanged since Save#2; reboot not evidenced; stopped", null);

        return VerifyFinalCore("after-save2-reboot", isPowerCycle: false);
    }

    /// <summary>Stage 5c: final baseline verification after a separate full owner
    /// power-off/on cycle following Save#2. Requires yet another new connection
    /// generation (different from the reboot-verification generation) and a
    /// separate owner confirmation that the full power-off actually happened.
    /// A generation change alone (e.g. USB reconnect while powered) is not
    /// claimed to prove a power-off; without the owner's confirmation this
    /// stage refuses and the operation cannot complete.</summary>
    public GroupSaveResult VerifyFinalAfterPowerCycle(
        GroupSavePlan plan, GroupSaveVerificationAttestation attestation, GroupSavePersistedReceipt? rebootReceipt)
    {
        lock (_sync)
            return VerifyFinalAfterPowerCycleCore(plan, attestation, rebootReceipt);
    }

    private GroupSaveResult VerifyFinalAfterPowerCycleCore(
        GroupSavePlan plan, GroupSaveVerificationAttestation attestation, GroupSavePersistedReceipt? rebootReceipt)
    {
        if (!BoundPlan(plan, out GroupSaveResult? refused))
            return refused!;
        if (_stage == GroupSaveStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing verified");
        if (_stage != GroupSaveStage.RebootVerifiedAwaitingFinalPowerCycleVerify)
            return Refuse("stage", $"final power-cycle verification requires RebootVerifiedAwaitingFinalPowerCycleVerify, current stage is {_stage}");
        if (attestation is null || !attestation.OwnerConfirmed)
            return Refuse("attestation", "separate owner confirmation of the full power-off/on cycle after Save#2 is required; not completed");
        if (!PersistedMatches(rebootReceipt, _finalRebootReceipt, "after-save2-reboot"))
            return Refuse("persisted-receipt", "no valid after-save2-reboot receipt bound to this plan");
        if (_channel.SessionGeneration == _finalRebootReceipt!.GenerationAtVerify)
            return Terminal([], "generation", "connection generation unchanged since the after-save2-reboot verification; separate power cycle not evidenced; stopped, not completed", null);

        return VerifyFinalCore("after-save2-power-cycle", isPowerCycle: true);
    }

    private GroupSaveResult VerifyFinalCore(string kind, bool isPowerCycle)
    {
        if (!_channel.IsConnected || _channel.HasTerminalDisconnect)
            return Refuse("verify-final", "channel unavailable for final verification; state unchanged, reconnect and retry verification explicitly");

        var verifySession = new SettingsSaveSession(_channel);
        SaveResult result;
        try
        {
            result = verifySession.VerifySavedAfterPowerCycle(_plan!.ToBaselineSnapshot(), ExpectedBaselineSet());
        }
        catch (Exception ex)
        {
            return Refuse("verify-final", $"final verification capture failed ({ex.GetType().Name}); state unchanged, reconnect and retry verification explicitly");
        }

        if (result.Outcome != SaveOutcome.Verified)
            return Terminal([], "verify-final", $"final baseline verification ({kind}) outcome {result.Outcome}: {result.Detail}; stopped, not completed", result);

        var receipt = new GroupSavePersistedReceipt(
            _plan.ApprovalHash, kind, _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _channel.SessionGeneration);
        if (!isPowerCycle)
        {
            _finalRebootReceipt = receipt;
            _stage = GroupSaveStage.RebootVerifiedAwaitingFinalPowerCycleVerify;
            return Ok([], "final-reboot-verified-awaiting-power-cycle",
                "baseline verified after the Save#2 reboot; NOT complete: a separate full power-off/on cycle and its own verification are still required",
                save: result, persistedReceipt: receipt);
        }

        _stage = GroupSaveStage.Completed;
        return Ok([], "completed",
            "baseline verified after the Save#2 reboot and after a separate owner-confirmed full power-off/on cycle; group Save cycle complete",
            save: result, persistedReceipt: receipt);
    }

    private GroupSaveResult VerifyPersistedCore(
        string kind, IReadOnlyList<ExpectedPersistedValue> expectedSet, bool isFinalPowerCycle)
    {
        if (!_channel.IsConnected || _channel.HasTerminalDisconnect)
            return Refuse("verify-persisted", "channel unavailable for persisted verification; state unchanged, reconnect and retry verification explicitly");

        var verifySession = new SettingsSaveSession(_channel);
        SaveResult result;
        try
        {
            result = verifySession.VerifySavedAfterPowerCycle(_plan!.ToBaselineSnapshot(), expectedSet);
        }
        catch (Exception ex)
        {
            // Expected around Save/reboot/power-cycle: the channel may still be
            // reconnecting. No automatic retry; the caller re-invokes explicitly.
            return Refuse("verify-persisted", $"persisted verification capture failed ({ex.GetType().Name}); state unchanged, reconnect and retry verification explicitly");
        }

        if (result.Outcome != SaveOutcome.Verified)
        {
            return Terminal([], "verify-persisted",
                $"persisted verification ({kind}) outcome {result.Outcome}: {result.Detail}; stopped, no restore, no Save",
                result);
        }

        var receipt = new GroupSavePersistedReceipt(
            _plan.ApprovalHash, kind, _plan.DeviceSerialFingerprint, _plan.DeviceIdFingerprint, _plan.Tuple, _channel.SessionGeneration);
        if (isFinalPowerCycle)
        {
            _powerCycleReceipt = receipt;
            _stage = GroupSaveStage.PersistedConfirmed;
            return Ok([], "persisted-confirmed",
                "test values confirmed persisted after Save reboot and full power cycle; restore now permitted with its separate approval",
                persistedReceipt: receipt);
        }

        _rebootReceipt = receipt;
        _stage = GroupSaveStage.RebootVerifiedAwaitingPowerCycleVerify;
        return Ok([], "reboot-verified-awaiting-power-cycle",
            "test values verified after the Save-initiated reboot; awaiting owner full power-cycle verification",
            persistedReceipt: receipt);
    }

    private bool BoundPlan(GroupSavePlan? plan, out GroupSaveResult? refused)
    {
        if (_plan is null || plan is null || !ReferenceEquals(plan, _plan))
        {
            refused = Refuse("session-binding", "plan was not previewed in this live operation session; new preview required, nothing sent");
            return false;
        }

        refused = null;
        return true;
    }

    private static bool Approved(GroupSaveApproval? approval, string expectedHash)
        => approval is not null && approval.OwnerConfirmed
           && string.Equals(approval.ApprovedHash?.Trim(), expectedHash, StringComparison.OrdinalIgnoreCase);

    private static bool ReceiptMatches(GroupSaveWriteReceipt? actual, GroupSaveWriteReceipt? expected)
        => actual is not null && expected is not null
           && actual.PlanHash == expected.PlanHash
           && actual.DeviceSerialFingerprint == expected.DeviceSerialFingerprint
           && actual.DeviceIdFingerprint == expected.DeviceIdFingerprint
           && actual.Tuple.Equals(expected.Tuple)
           && actual.GenerationAtWrite == expected.GenerationAtWrite;

    private static bool SaveReceiptMatches(GroupSaveSaveReceipt? actual, GroupSaveSaveReceipt? expected, string label)
        => actual is not null && expected is not null
           && actual.PlanHash == expected.PlanHash
           && actual.Label == label && actual.Label == expected.Label
           && actual.DeviceSerialFingerprint == expected.DeviceSerialFingerprint
           && actual.DeviceIdFingerprint == expected.DeviceIdFingerprint
           && actual.Tuple.Equals(expected.Tuple)
           && actual.GenerationAtSend == expected.GenerationAtSend;

    private static bool PersistedMatches(GroupSavePersistedReceipt? actual, GroupSavePersistedReceipt? expected, string kind)
        => actual is not null && expected is not null
           && actual.PlanHash == expected.PlanHash
           && actual.Kind == kind && actual.Kind == expected.Kind
           && actual.DeviceSerialFingerprint == expected.DeviceSerialFingerprint
           && actual.DeviceIdFingerprint == expected.DeviceIdFingerprint
           && actual.Tuple.Equals(expected.Tuple)
           && actual.GenerationAtVerify == expected.GenerationAtVerify;

    private bool RestoreReceiptMatches(GroupSaveRestoreReceipt? actual)
        => actual is not null && _restoreReceipt is not null
           && actual.PlanHash == _restoreReceipt.PlanHash
           && actual.DeviceSerialFingerprint == _restoreReceipt.DeviceSerialFingerprint
           && actual.DeviceIdFingerprint == _restoreReceipt.DeviceIdFingerprint
           && actual.Tuple.Equals(_restoreReceipt.Tuple)
           && actual.GenerationAtRestore == _restoreReceipt.GenerationAtRestore;

    private static bool SameIdentity(GroupSavePlan plan, SettingsSnapshot fresh)
        => plan.DeviceSerialFingerprint is { Length: > 0 }
           && plan.DeviceIdFingerprint is { Length: > 0 }
           && string.Equals(fresh.DeviceSerialFingerprint, plan.DeviceSerialFingerprint, StringComparison.Ordinal)
           && string.Equals(fresh.DeviceIdFingerprint, plan.DeviceIdFingerprint, StringComparison.Ordinal)
           && fresh.Firmware.Equals(plan.Tuple)
           && fresh.IsRegistered == plan.IsRegistered;

    private static bool BaselineMatches(SettingsSnapshot baseline, SettingsSnapshot fresh)
    {
        try
        {
            return fresh.CompatibilityId == baseline.CompatibilityId
                && SettingsDiffer.Diff(baseline, fresh).Count == 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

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

    private IReadOnlyList<ExpectedPersistedValue> ExpectedTestSet()
        => [.. _plan!.Transitions.Select(t => new ExpectedPersistedValue(t.Field, t.Index, t.To))];

    private IReadOnlyList<ExpectedPersistedValue> ExpectedBaselineSet()
        => [.. _plan!.Transitions.Select(t => new ExpectedPersistedValue(t.Field, t.Index, t.From))];

    private static TrialAdmission BuildTrial(GroupSavePlan plan)
    {
        var transitions = new List<AuthorizedWriteTransition>();
        foreach (WavePlannedTransition t in plan.Transitions)
        {
            transitions.Add(new AuthorizedWriteTransition(t.Field, t.Index, t.From, t.To, false));
            transitions.Add(new AuthorizedWriteTransition(t.Field, t.Index, t.To, t.From, true));
        }

        return new TrialAdmission(GroupSavePlan.PlanWaveId, plan.Tuple, plan.IsRegistered, transitions);
    }

    private GroupSaveResult Ok(
        IReadOnlyList<SettingsWriteResult> results, string stage, string detail,
        SaveResult? save = null,
        GroupSaveWriteReceipt? writeReceipt = null,
        GroupSaveSaveReceipt? saveReceipt = null,
        GroupSavePersistedReceipt? persistedReceipt = null,
        GroupSaveRestoreReceipt? restoreReceipt = null)
        => new(true, stage, detail, results, save, writeReceipt, saveReceipt, persistedReceipt, restoreReceipt,
            BuildReport(stage, completed: true, detail, results, save));

    private GroupSaveResult Refuse(string stage, string detail, SaveResult? save = null)
        => new(false, stage, detail, [], save, ReportText: BuildReport(stage, completed: false, detail, [], save));

    private GroupSaveResult Terminal(
        IReadOnlyList<SettingsWriteResult> results, string stage, string detail, SaveResult? save)
    {
        _stage = GroupSaveStage.Stopped;
        return new(false, stage, detail, results, save, ReportText: BuildReport(stage, completed: false, detail, results, save)
            + "Operation stopped; no automatic retry, rollback or Save was performed.");
    }

    private string BuildReport(string stage, bool completed, string detail,
        IReadOnlyList<SettingsWriteResult> results, SaveResult? save)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"GroupSave: {GroupSavePlan.PlanWaveId}");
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
        sb.AppendLine("Evidence split:");
        sb.AppendLine("  RAM write/read-back: see per-write outcomes above.");
        sb.AppendLine("  Flash persistence: established only by the reboot and power-cycle verifications of this operation.");
        return sb.ToString();
    }

    private static string StageHash(string planHash, string stage)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(planHash + "|" + stage))).ToLowerInvariant();
}
