using System.Security.Cryptography;
using System.Text;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Settings;

/// <summary>Stages of the protected deferred-resume operation (E8.5.3 §6 continuation).</summary>
public enum DeferredResumeStage
{
    NotStarted,
    EntryValidated,
    RestoredAwaitingSave2,
    Save2SentAwaitingBootVerify,
    BootVerifiedAwaitingPowerCycleVerify,
    Completed,
    Stopped,
}

/// <summary>Result of one deferred-resume stage call.</summary>
public sealed record DeferredResumeResult(
    bool Completed,
    string Stage,
    string Detail,
    IReadOnlyList<SettingsWriteResult> WriteResults,
    SaveResult? Save = null,
    DeferredWriteReceipt? WriteReceipt = null,
    DeferredSaveReceipt? SaveReceipt = null,
    DeferredPersistedReceipt? PersistedReceipt = null,
    DeferredResumePlan? Plan = null,
    string? EntryKind = null,
    string ReportText = "",
    bool RetryableUnavailable = false);

/// <summary>Resume plan built solely from a persisted deferred-trial marker.</summary>
public sealed class DeferredResumePlan
{
    internal DeferredResumePlan(
        DeferredTrialMarker marker,
        string restoreApprovalHash,
        string save2ApprovalHash)
    {
        Marker = marker;
        RestoreApprovalHash = restoreApprovalHash;
        Save2ApprovalHash = save2ApprovalHash;
    }

    public DeferredTrialMarker Marker { get; }
    public string WaveId => Marker.WaveId;
    public string PlanHash => Marker.PlanHash;
    public DeferredScenario Scenario => Enum.Parse<DeferredScenario>(Marker.Scenario);
    public FieldId Field => (FieldId)Marker.Field;
    public int Index => Marker.Index;
    /// <summary>Original baseline value (ForceEnabled = 1).</summary>
    public long BaselineValue => Marker.From;
    /// <summary>Applied value persisted by the original trial (ForceEnabled = 0).</summary>
    public long AppliedValue => Marker.To;
    public string RestoreApprovalHash { get; }
    public string Save2ApprovalHash { get; }

    internal SettingsSnapshot ToBaselineSnapshot() => Marker.ToBaselineSnapshot();

    internal SettingsSnapshot SnapshotWith(long value)
        => new()
        {
            SchemaVersion = SettingsSnapshot.CurrentSchemaVersion,
            FirmwareReleaseType = (byte)Marker.ReleaseType,
            FirmwareMajor = (byte)Marker.Major,
            FirmwareMinor = (byte)Marker.Minor,
            FirmwarePatch = (byte)Marker.Patch,
            IsRegistered = Marker.IsRegistered,
            DeviceSerialFingerprint = Marker.DeviceSerialFingerprint,
            DeviceIdFingerprint = Marker.DeviceIdFingerprint,
            Values =
            [
                .. Marker.BaselineValues.Select(v => Field == FieldId.ResetCenterOnZ0
                    ? (v.Field == FieldId.PinMode && v.Index == 8
                        ? new SettingsSnapshotValue(v.Field, v.Index, value == 1 ? 7L : 0L)
                        : new SettingsSnapshotValue(v.Field, v.Index, v.Value))
                    : (v.Field == Field && v.Index == Index
                        ? new SettingsSnapshotValue(v.Field, v.Index, value)
                        : new SettingsSnapshotValue(v.Field, v.Index, v.Value))),
            ],
        };

    /// <summary>Expected persisted value for Save verification; for the write-only
    /// ResetCenterOnZ0 trial the observable proxy is PinMode[8] (1→7, 0→0).</summary>
    internal ExpectedPersistedValue ExpectedFor(long value) => Field == FieldId.ResetCenterOnZ0
        ? new ExpectedPersistedValue(FieldId.PinMode, 8, value == 1 ? 7 : 0)
        : new ExpectedPersistedValue(Field, Index, value);
}

/// <summary>
/// Protected continuation of an interrupted E8.5.3 deferred ForceEnabled trial,
/// driven by the persistent marker and its write-ahead journal. It can only
/// restore the original value through the deferred writer entry point (both
/// read-back classes accepted and receipted), then Save#2 exactly once, with
/// boot and full-power-cycle verifications. Intent records are flushed to the
/// journal BEFORE each packet/Save; an interruption between INTENT and RESULT
/// is an uncertain outcome and is never automatically resent. The marker is
/// removed by the driver only after Completed.
/// </summary>
public sealed class DeferredResumeOperation
{
    private readonly object _sync = new();
    private readonly HashSet<Guid> _seenGenerations = [];
    private readonly FirmwareCompatibility _compatibility;
    private readonly IDeferredTrialJournalStore _journalStore;
    private readonly ISettingsConfirmation? _confirmation;
    private readonly ISettingsOperationJournal? _operationJournal;
    private IFFBeastChannel _channel;
    private readonly DeferredTrialMarker _marker;

    private DeferredResumePlan? _plan;
    private DeferredResumeStage _stage = DeferredResumeStage.NotStarted;
    private string? _entryKind;
    private List<DeferredTrialJournalEntry> _entries = [];
    private string? _restoreClass;
    private Guid? _restoreGeneration;
    private Guid? _save2Generation;
    private bool _save2IntentRecorded;
    private Guid _entryGeneration;
    private DeferredWriteReceipt? _restoreReceipt;
    private DeferredTrialJournalEntry? _restoreJournalEntry;
    private DeferredSaveReceipt? _saveReceipt;

    public DeferredResumeOperation(
        IFFBeastChannel channel,
        FirmwareCompatibility compatibility,
        DeferredTrialMarker marker,
        IDeferredTrialJournalStore journalStore,
        ISettingsConfirmation? confirmation = null,
        ISettingsOperationJournal? operationJournal = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _compatibility = compatibility ?? throw new ArgumentNullException(nameof(compatibility));
        _marker = marker ?? throw new ArgumentNullException(nameof(marker));
        _journalStore = journalStore ?? throw new ArgumentNullException(nameof(journalStore));
        _confirmation = confirmation;
        _operationJournal = operationJournal;
        if (!Enum.TryParse<DeferredScenario>(_marker.Scenario, out DeferredScenario scenario)
            || scenario is not (DeferredScenario.ForceEnabled or DeferredScenario.PinMode or DeferredScenario.PinModeResetCenter or DeferredScenario.ResetCenterOnZ0 or DeferredScenario.CalibrationSpeed))
        {
            throw new ArgumentException(
                "Deferred resume marker scenario is not a supported deferred scenario; refusing.", nameof(marker));
        }

        _plan = new DeferredResumePlan(
            _marker,
            StageHash(_marker.PlanHash, "resume-restore"),
            StageHash(_marker.PlanHash, "resume-save2"));
    }

    public DeferredResumeStage CurrentStage
    {
        get { lock (_sync) return _stage; }
    }

    /// <summary>Validates marker identity, journal integrity and the current full
    /// snapshot, derives the entry state, and records it in the journal.
    /// Sends nothing.</summary>
    public DeferredResumeResult ValidateEntry()
    {
        lock (_sync)
            return ValidateEntryCore();
    }

    private DeferredResumeResult ValidateEntryCore()
    {
        if (_stage == DeferredResumeStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing sent");
        if (_stage != DeferredResumeStage.NotStarted)
            return Refuse("stage", $"entry validation requires NotStarted, current stage is {_stage}");

        try
        {
            _entries = [.. _journalStore.LoadAll()];
        }
        catch (Exception ex)
        {
            return Terminal([], "journal-corrupt", $"trial journal cannot be loaded ({ex.GetType().Name}); refusing without any command", null);
        }

        // Journal integrity (fix1 A1): contiguous sequence, single plan, structured
        // transition/class details bound to the marker, and a strict stage automaton:
        //   ENTRY -> INTENT_RESTORE -> RESULT_RESTORE -> INTENT_SAVE2 -> RESULT_SAVE2|CLASSIFIED -> COMPLETED
        // ENTRY_VALIDATED observation records may recur at resume boundaries
        // (including after an INTENT to record an uncertain classification).
        string expectedIntentRestore =
            $"transition={_plan!.Field}[{_plan.Index}] {_plan.AppliedValue}->{_plan.BaselineValue} via deferred-entry";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int automaton = 0; // 0 start, 1 validated(no intent), 2 restore-intent, 3 restored, 4 save2-intent, 5 saved/classified, 6 completed
        string? journalRestoreClass = null;
        for (int i = 0; i < _entries.Count; i++)
        {
            DeferredTrialJournalEntry e = _entries[i];
            bool basicOk = e.Seq == i + 1
                && string.Equals(e.PlanHash, _marker.PlanHash, StringComparison.OrdinalIgnoreCase)
                && Guid.TryParse(e.Generation, out Guid parsedGeneration) && parsedGeneration != Guid.Empty;
            if (!basicOk)
                return Terminal([], "journal-corrupt", $"trial journal integrity check failed at record {e.Seq}; refusing without any command", null);

            bool transitionOk = e.Kind switch
            {
                "ENTRY_VALIDATED" => automaton is 0 or 1 or 2 or 3 or 4 or 5
                    && e.Detail.StartsWith("entry=", StringComparison.Ordinal)
                    && e.Detail[6..] is "AppliedPreRestore" or "UncertainRestore" or "UncertainSave2Applied"
                        or "UncertainSave2Baseline" or "Save2Sent" or "RestoreAppliedImmediate" or "RestoreDeferred",
                "INTENT_RESTORE" => automaton == 1 && e.Detail == expectedIntentRestore,
                "RESULT_RESTORE" => automaton == 2 && e.Detail is "class=applied" or "class=deferred",
                "INTENT_SAVE2" => automaton == 3 && journalRestoreClass is not null
                    && e.Detail == $"transition={_plan.Field}[{_plan.Index}] ->{_plan.BaselineValue} class={journalRestoreClass}",
                "RESULT_SAVE2" => automaton == 4 && e.Detail == "outcome=SaveSent",
                "RESULT_SAVE2_UNCERTAIN_CLASSIFIED" => automaton == 4
                    && e.Detail == "snapshot=baseline diff=0 after reboot; no new Save sent",
                "COMPLETED" => automaton == 5 && i == _entries.Count - 1
                    && e.Detail == "final snapshot=baseline diff=0 after Save#2 reboot and full power cycle",
                _ => false,
            };
            if (!transitionOk)
                return Terminal([], "journal-corrupt", $"trial journal stage-order/detail check failed at record {e.Seq} ({e.Kind}); refusing without any command", null);

            if (e.Kind == "RESULT_RESTORE")
                journalRestoreClass = e.Detail["class=".Length..];
            automaton = e.Kind switch
            {
                "ENTRY_VALIDATED" => automaton == 0 ? 1 : automaton,
                "INTENT_RESTORE" => 2,
                "RESULT_RESTORE" => 3,
                "INTENT_SAVE2" => 4,
                "RESULT_SAVE2" or "RESULT_SAVE2_UNCERTAIN_CLASSIFIED" => 5,
                "COMPLETED" => 6,
                _ => automaton,
            };
            seen.Add(e.Kind);
        }

        bool hasIntentRestore = seen.Contains("INTENT_RESTORE");
        bool hasResultRestore = seen.Contains("RESULT_RESTORE");
        bool hasIntentSave2 = seen.Contains("INTENT_SAVE2");
        bool hasResultSave2 = seen.Contains("RESULT_SAVE2");
        bool hasClassified = seen.Contains("RESULT_SAVE2_UNCERTAIN_CLASSIFIED");
        if (seen.Contains("COMPLETED"))
            return Terminal([], "already-completed", "trial journal already contains COMPLETED; refusing to resume a completed trial", null);

        if (!ChannelAvailable(out DeferredResumeResult unavailable))
            return unavailable;

        SettingsSnapshot baseline = _plan!.ToBaselineSnapshot();
        if (!TryCapture(out SettingsSnapshot fresh))
            return Refuse("verify-entry", "entry capture failed; state unchanged, reconnect and retry validation explicitly", retryableUnavailable: true);
        if (!SameIdentity(fresh) || fresh.CompatibilityId != baseline.CompatibilityId)
            return Terminal([], "device-binding", "live device identity/compatibility does not match the marker; stopped, nothing sent", null);

        IReadOnlyList<SettingsDiffEntry> diff;
        try
        {
            diff = SettingsDiffer.Diff(baseline, fresh);
        }
        catch (InvalidOperationException)
        {
            return Terminal([], "verify-entry", "entry snapshot compatibility mismatch; stopped, nothing sent", null);
        }

        bool isBaseline = diff.Count == 0;
        bool isApplied = diff.Count == 1 && diff[0].Field == _plan.Field && diff[0].Index == _plan.Index
            && diff[0].TargetValue == _plan.AppliedValue;
        _entryGeneration = _channel.SessionGeneration;
        _seenGenerations.Clear();
        if (Guid.TryParse(_marker.PreviewGeneration, out Guid markerGeneration))
            _seenGenerations.Add(markerGeneration);
        _seenGenerations.Add(_entryGeneration);

        string Describe() => $"entry snapshot diff={diff.Count} field(s), {_plan.Field}[{_plan.Index}] read-back={fresh.GetValue(_plan.Field, _plan.Index)?.ToString() ?? "unknown"}";

        if (hasIntentSave2 && !hasResultSave2 && !hasClassified)
        {
            if (!isBaseline)
            {
                AppendJournal("ENTRY_VALIDATED", "entry=UncertainSave2Applied", _entryGeneration);
                return Terminal([], "uncertain-save2",
                    $"Save#2 intent was recorded but its result is not, and the snapshot is not the baseline ({Describe()}); Save outcome uncertain — stopped, NO resend, separate analysis required", null);
            }

            _entryKind = "UncertainSave2Baseline";
            _stage = DeferredResumeStage.EntryValidated;
            if (!AppendJournal("ENTRY_VALIDATED", "entry=UncertainSave2Baseline", _entryGeneration))
                return Terminal([], "journal", "entry validation journal append failed; stopped, nothing sent", null);
            return Ok([], "entry-validated", $"entry state UncertainSave2Baseline ({Describe()}); only boot/power verification without a new Save is permitted", entryKind: _entryKind, plan: _plan!);
        }

        if (hasIntentRestore && !hasResultRestore)
        {
            AppendJournal("ENTRY_VALIDATED", "entry=UncertainRestore", _entryGeneration);
            return Terminal([], "uncertain-restore",
                $"restore INTENT was recorded but no RESULT ({Describe()}); restore outcome uncertain — stopped, NO resend, separate analysis required", null);
        }

        if (hasResultSave2 || hasClassified)
        {
            if (!isBaseline)
                return Terminal([], "verify-entry", $"journal shows Save#2 completed/classified but snapshot is not baseline ({Describe()}); stopped, nothing sent", null);
            _entryKind = "Save2Sent";
            _save2Generation = JournalGeneration("RESULT_SAVE2") ?? JournalGeneration("RESULT_SAVE2_UNCERTAIN_CLASSIFIED");
            _stage = DeferredResumeStage.Save2SentAwaitingBootVerify;
            if (!AppendJournal("ENTRY_VALIDATED", "entry=Save2Sent", _entryGeneration))
                return Terminal([], "journal", "entry validation journal append failed; stopped, nothing sent", null);
            return Ok([], "entry-validated", $"entry state Save2Sent ({Describe()}); only boot/power verification without a new Save is permitted", entryKind: _entryKind, plan: _plan!);
        }

        if (hasResultRestore)
        {
            DeferredTrialJournalEntry resultEntry = _entries.Last(e => e.Kind == "RESULT_RESTORE");
            _restoreJournalEntry = resultEntry;
            _restoreClass = resultEntry.Detail == "class=applied" ? "applied"
                : resultEntry.Detail == "class=deferred" ? "deferred" : null;
            if (_restoreClass is null || !Guid.TryParse(resultEntry.Generation, out Guid restoreGen))
                return Terminal([], "journal-corrupt", "RESULT_RESTORE record is malformed; refusing without any command", null);
            _restoreGeneration = restoreGen;
            bool snapshotMatches = _restoreClass == "applied" ? isBaseline : isApplied;
            if (!snapshotMatches)
                return Terminal([], "verify-entry", $"snapshot does not match journal RESULT_RESTORE class '{_restoreClass}' ({Describe()}); stopped, nothing sent", null);

            _entryKind = _restoreClass == "applied" ? "RestoreAppliedImmediate" : "RestoreDeferred";
            _stage = DeferredResumeStage.RestoredAwaitingSave2;
            if (!AppendJournal("ENTRY_VALIDATED", $"entry={_entryKind}", _entryGeneration))
                return Terminal([], "journal", "entry validation journal append failed; stopped, nothing sent", null);
            return Ok([], "entry-validated", $"entry state {_entryKind} ({Describe()}); only Save#2 onward is permitted", entryKind: _entryKind, plan: _plan!);
        }

        if (!isApplied)
        {
            return Terminal([], "verify-entry",
                $"entry snapshot is neither the expected applied state nor explained by journal results ({Describe()}); stopped, nothing sent", null);
        }

        _entryKind = "AppliedPreRestore";
        _stage = DeferredResumeStage.EntryValidated;
        if (!AppendJournal("ENTRY_VALIDATED", "entry=AppliedPreRestore", _entryGeneration))
            return Terminal([], "journal", "entry validation journal append failed; stopped, nothing sent", null);
        return Ok([], "entry-validated", $"entry state AppliedPreRestore ({Describe()}); restore is permitted with its separate approval", entryKind: _entryKind, plan: _plan!);
    }

    public DeferredResumeResult RestoreDeferredResume(DeferredResumePlan plan, GroupSaveApproval approval)
    {
        lock (_sync)
            return RestoreDeferredResumeCore(plan, approval);
    }

    private DeferredResumeResult RestoreDeferredResumeCore(DeferredResumePlan plan, GroupSaveApproval approval)
    {
        var results = new List<SettingsWriteResult>();
        if (!BoundPlan(plan, out DeferredResumeResult? refused))
            return refused!;
        if (_stage == DeferredResumeStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing sent");
        if (_stage != DeferredResumeStage.EntryValidated || _entryKind != "AppliedPreRestore")
            return Refuse("stage", $"restore requires validated AppliedPreRestore entry, current stage is {_stage} (entry {_entryKind ?? "none"})");
        if (!Approved(approval, _plan!.RestoreApprovalHash))
            return Refuse("owner-approval", "separate resume-restore approval of the exact stage hash is required; nothing sent");

        // WAL: intent flushed BEFORE the packet.
        if (!AppendJournal("INTENT_RESTORE", $"transition={_plan.Field}[{_plan.Index}] {_plan.AppliedValue}->{_plan.BaselineValue} via deferred-entry", _channel.SessionGeneration))
            return Refuse("journal", "restore INTENT could not be recorded; nothing sent");

        var writer = new SettingsWriter(_channel, _compatibility, BuildTrial(), _confirmation, _operationJournal);
        using IDisposable? lease = writer.TryAcquireExclusiveScope();
        if (lease is null)
            return Refuse("busy", "another modifying operation holds the channel gate; restore refused as Busy (intent recorded, nothing sent)");

        if (!TryCapture(out SettingsSnapshot fresh))
            return Terminal(results, "restore-revalidation", "pre-restore capture failed after INTENT; stopped, no packet sent by this attempt", null);
        if (!SameIdentity(fresh))
            return Terminal(results, "device-binding", "live device identity does not match the marker; stopped, no restore attempted", null);
        SettingsSnapshot expectedApplied = _plan.SnapshotWith(_plan.AppliedValue);
        if (!DiffIsZero(expectedApplied, fresh))
            return Terminal(results, "restore-revalidation", "live state differs from the expected applied state; stopped, no restore attempted", null);

        SettingsWriteResult result = writer.WriteDeferredForCycle(
            fresh, _plan.Field, _plan.Index, _plan.BaselineValue, isRestore: true, expectedDeferredReadback: _plan.AppliedValue);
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
            return Terminal(results, "restore-write", $"restore outcome {result.Outcome}: {result.Detail}; stopped, no Save", null);
        }

        if (!TryCapture(out SettingsSnapshot after) || !DiffIsZero(expectedVisible, after))
            return Terminal(results, "restore-verify", "post-restore snapshot differs from the expected snapshot for its read-back class; stopped, no Save", null);

        _restoreClass = readbackClass;
        _restoreGeneration = _channel.SessionGeneration;
        _restoreReceipt = new DeferredWriteReceipt(
            _plan.PlanHash, "resume-restore", _plan.Scenario, _plan.Field, _plan.Index,
            _plan.AppliedValue, _plan.BaselineValue, readbackClass, result.ReadbackValue ?? _plan.AppliedValue,
            _marker.DeviceSerialFingerprint, _marker.DeviceIdFingerprint, _marker.Tuple, _channel.SessionGeneration);
        if (!AppendJournal("RESULT_RESTORE", $"class={readbackClass}", _channel.SessionGeneration))
            return Terminal(results, "journal-result", "restore verified but RESULT_RESTORE could not be recorded; stopped (future entry will be uncertain), no Save", null);

        _stage = DeferredResumeStage.RestoredAwaitingSave2;
        return Ok(results, "restored-awaiting-save2",
            $"restore sent via deferred entry (read-back class: {readbackClass}), visible snapshot verified and RESULT journaled; awaiting separate Save#2 approval",
            writeReceipt: _restoreReceipt);
    }

    public DeferredResumeResult SendSave2Resume(
        DeferredResumePlan plan, GroupSaveApproval approval, DeferredWriteReceipt? restoreReceipt)
    {
        lock (_sync)
            return SendSave2ResumeCore(plan, approval, restoreReceipt);
    }

    private DeferredResumeResult SendSave2ResumeCore(
        DeferredResumePlan plan, GroupSaveApproval approval, DeferredWriteReceipt? restoreReceipt)
    {
        if (!BoundPlan(plan, out DeferredResumeResult? refused))
            return refused!;
        if (_stage == DeferredResumeStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing sent");
        if (_stage != DeferredResumeStage.RestoredAwaitingSave2)
            return Refuse("stage", $"Save#2 requires RestoredAwaitingSave2, current stage is {_stage}");
        if (!Approved(approval, _plan!.Save2ApprovalHash))
            return Refuse("owner-approval", "separate resume-Save#2 approval of the exact stage hash is required; nothing sent");

        bool fromJournal = _restoreReceipt is null;
        if (!fromJournal)
        {
            if (!RestoreReceiptMatches(restoreReceipt))
                return Refuse("restore-receipt", "no valid resume-restore receipt bound to this plan; Save#2 refused, nothing sent");
            if (_channel.SessionGeneration != _restoreReceipt!.GenerationAtWrite)
                return Terminal([], "session-binding", "connection generation changed since the verified restore; Save#2 refused, stopped, nothing sent", null);
        }
        else if (restoreReceipt is not null)
        {
            return Refuse("restore-receipt", "restore was journaled by a previous session; pass no receipt (journal RESULT_RESTORE is the binding record)");
        }

        if (!_save2IntentRecorded)
        {
            if (!AppendJournal("INTENT_SAVE2", $"transition={_plan.Field}[{_plan.Index}] ->{_plan.BaselineValue} class={_restoreClass}", _channel.SessionGeneration))
                return Refuse("journal", "Save#2 INTENT could not be recorded; nothing sent");
            _save2IntentRecorded = true;
        }

        Guid generationAtSend = _channel.SessionGeneration;
        var saveSession = new SettingsSaveSession(_channel);
        SaveResult save;
        if (_restoreClass == "deferred")
        {
            // Visible state is still the applied value; the persisted intent is
            // the baseline value. Same-session restores bind via the receipt,
            // cross-session journal restores via the RESULT_RESTORE record.
            save = _restoreReceipt is not null
                ? saveSession.SendSaveAfterVerifyDeferred(
                    _plan.ToBaselineSnapshot(),
                    [_plan.ExpectedFor(_plan.AppliedValue)],
                    [_plan.ExpectedFor(_plan.BaselineValue)],
                    _restoreReceipt)
                : saveSession.SendSaveAfterVerifyDeferredJournal(
                    _plan.ToBaselineSnapshot(),
                    [_plan.ExpectedFor(_plan.AppliedValue)],
                    [_plan.ExpectedFor(_plan.BaselineValue)],
                    _restoreJournalEntry!,
                    _plan.PlanHash,
                    _plan.Field, _plan.Index, _plan.BaselineValue, _restoreClass!);
        }
        else
        {
            save = saveSession.SendSaveAfterVerifySet(
                _plan.ToBaselineSnapshot(),
                [_plan.ExpectedFor(_plan.BaselineValue)]);
        }
        if (save.Outcome == SaveOutcome.Busy)
            return Refuse("busy", $"Save#2 rejected as Busy ({save.Detail}); intent recorded, nothing sent", save);
        if (save.Outcome != SaveOutcome.SaveSent)
            return Terminal([], "save2-send", $"Save#2 outcome {save.Outcome}: {save.Detail}; stopped, no retry", save);

        _save2Generation = generationAtSend;
        if (!AppendJournal("RESULT_SAVE2", "outcome=SaveSent", generationAtSend))
            return Terminal([], "journal-result", "Save#2 sent but RESULT_SAVE2 could not be recorded; stopped (future entry will be uncertain-save2), no further sends", save);

        _saveReceipt = new DeferredSaveReceipt(
            _plan.PlanHash, "Save#2", _marker.DeviceSerialFingerprint, _marker.DeviceIdFingerprint, _marker.Tuple, generationAtSend);
        _stage = DeferredResumeStage.Save2SentAwaitingBootVerify;
        return Ok([], "save2-sent-awaiting-boot-verify",
            "Save#2 sent exactly once bound to the restore record; awaiting baseline boot verification, then a separate full power cycle",
            save: save, saveReceipt: _saveReceipt);
    }

    public DeferredResumeResult VerifyBootResume(
        DeferredResumePlan plan, GroupSaveVerificationAttestation attestation, DeferredSaveReceipt? saveReceipt)
    {
        lock (_sync)
            return VerifyBootResumeCore(plan, attestation, saveReceipt);
    }

    private DeferredResumeResult VerifyBootResumeCore(
        DeferredResumePlan plan, GroupSaveVerificationAttestation attestation, DeferredSaveReceipt? saveReceipt)
    {
        if (!BoundPlan(plan, out DeferredResumeResult? refused))
            return refused!;
        if (_stage == DeferredResumeStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing verified");
        bool uncertainPath = _entryKind == "UncertainSave2Baseline";
        DeferredResumeStage required = uncertainPath
            ? DeferredResumeStage.EntryValidated
            : DeferredResumeStage.Save2SentAwaitingBootVerify;
        if (_stage != required)
            return Refuse("stage", $"boot verification requires {required}, current stage is {_stage}");
        if (attestation is null || !attestation.OwnerConfirmed)
            return Refuse("attestation", "owner confirmation of the Save#2-initiated reboot is required");

        Guid previousGeneration;
        if (uncertainPath)
        {
            if (saveReceipt is not null)
                return Refuse("save-receipt", "uncertain-Save2 entry takes no save receipt; classification is by journal INTENT + snapshot");
            previousGeneration = _entryGeneration;
        }
        else
        {
            if (!SaveReceiptMatches(saveReceipt))
                return Refuse("save-receipt", "no valid Save#2 receipt bound to this plan");
            previousGeneration = _saveReceipt?.GenerationAtSend ?? _save2Generation!.Value;
        }

        if (_channel.SessionGeneration == previousGeneration)
            return Terminal([], "generation", "connection generation unchanged since Save#2 entry; reboot not evidenced; stopped", null);
        if (!ChannelAvailable(out DeferredResumeResult unavailable))
            return unavailable;

        SaveResult verified = new SettingsSaveSession(_channel)
            .VerifySavedAfterPowerCycle(_plan!.ToBaselineSnapshot(), [_plan.ExpectedFor(_plan.BaselineValue)]);
        if (verified.Outcome == SaveOutcome.Disconnected)
            return Refuse("verify-unavailable", $"boot verification capture unavailable ({verified.Detail}); state unchanged, reconnect and retry explicitly", verified, retryableUnavailable: true);
        if (verified.Outcome != SaveOutcome.Verified)
            return Terminal([], "verify-boot", $"boot baseline verification outcome {verified.Outcome}: {verified.Detail}; stopped", verified);

        if (uncertainPath)
        {
            if (!AppendJournal("RESULT_SAVE2_UNCERTAIN_CLASSIFIED", "snapshot=baseline diff=0 after reboot; no new Save sent", _channel.SessionGeneration))
                return Terminal([], "journal-result", "uncertain-Save2 classification could not be journaled; stopped", verified);
        }

        var receipt = new DeferredPersistedReceipt(
            _plan.PlanHash, "resume-boot-baseline-verified", _marker.DeviceSerialFingerprint, _marker.DeviceIdFingerprint, _marker.Tuple, _channel.SessionGeneration);
        _bootReceiptForWrite = receipt;
        _stage = DeferredResumeStage.BootVerifiedAwaitingPowerCycleVerify;
        return Ok([], "boot-baseline-verified",
            "baseline (diff=0) verified after the Save#2 reboot on a new generation; NOT complete: separate full power-cycle verification still required",
            save: verified, persistedReceipt: receipt);
    }

    public DeferredResumeResult VerifyPowerResume(
        DeferredResumePlan plan, GroupSaveVerificationAttestation attestation, DeferredPersistedReceipt? bootReceipt)
    {
        lock (_sync)
            return VerifyPowerResumeCore(plan, attestation, bootReceipt);
    }

    private DeferredResumeResult VerifyPowerResumeCore(
        DeferredResumePlan plan, GroupSaveVerificationAttestation attestation, DeferredPersistedReceipt? bootReceipt)
    {
        if (!BoundPlan(plan, out DeferredResumeResult? refused))
            return refused!;
        if (_stage == DeferredResumeStage.Stopped)
            return Refuse("stopped", "operation is stopped; nothing verified");
        if (_stage != DeferredResumeStage.BootVerifiedAwaitingPowerCycleVerify)
            return Refuse("stage", $"power verification requires BootVerifiedAwaitingPowerCycleVerify, current stage is {_stage}");
        if (attestation is null || !attestation.OwnerConfirmed)
            return Refuse("attestation", "separate owner confirmation of the full power-off/on cycle is required; not completed");
        if (!PersistedMatches(bootReceipt, "resume-boot-baseline-verified"))
            return Refuse("persisted-receipt", "no valid resume boot-verification receipt bound to this plan");
        if (_channel.SessionGeneration == _bootReceiptForWrite!.GenerationAtVerify)
            return Terminal([], "generation", "connection generation unchanged since boot verification; separate power cycle not evidenced; stopped, not completed", null);
        if (!ChannelAvailable(out DeferredResumeResult unavailable))
            return unavailable;

        SaveResult verified = new SettingsSaveSession(_channel)
            .VerifySavedAfterPowerCycle(_plan!.ToBaselineSnapshot(), [_plan.ExpectedFor(_plan.BaselineValue)]);
        if (verified.Outcome == SaveOutcome.Disconnected)
            return Refuse("verify-unavailable", $"final verification capture unavailable ({verified.Detail}); state unchanged, reconnect and retry explicitly", verified, retryableUnavailable: true);
        if (verified.Outcome != SaveOutcome.Verified)
            return Terminal([], "verify-power", $"final baseline verification outcome {verified.Outcome}: {verified.Detail}; stopped, not completed", verified);

        if (!AppendJournal("COMPLETED", "final snapshot=baseline diff=0 after Save#2 reboot and full power cycle", _channel.SessionGeneration))
            return Terminal([], "journal-result", "final verification passed but COMPLETED could not be journaled; stopped, marker preserved", verified);

        var receipt = new DeferredPersistedReceipt(
            _plan.PlanHash, "resume-power-baseline-verified", _marker.DeviceSerialFingerprint, _marker.DeviceIdFingerprint, _marker.Tuple, _channel.SessionGeneration);
        _stage = DeferredResumeStage.Completed;
        return Ok([], "completed",
            "baseline verified after Save#2 reboot and after a separate owner-confirmed full power-off/on cycle; deferred resume complete — driver may now remove the marker",
            save: verified, persistedReceipt: receipt);
    }

    public void AttachChannel(IFFBeastChannel channel)
    {
        lock (_sync)
            AttachChannelCore(channel);
    }

    private void AttachChannelCore(IFFBeastChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (_stage is not (DeferredResumeStage.EntryValidated
            or DeferredResumeStage.Save2SentAwaitingBootVerify
            or DeferredResumeStage.BootVerifiedAwaitingPowerCycleVerify))
        {
            throw new InvalidOperationException(
                $"Channel cannot be attached in stage {_stage}; attachment is only for awaiting-verification entry/boot stages.");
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
            throw new ArgumentException("Attached channel generation was already seen by this resume operation; generations must be unique across channel replacements.", nameof(channel));

        _channel = channel;
    }

    private DeferredPersistedReceipt? _bootReceiptForWrite;

    private Guid? JournalGeneration(string kind)
        => _entries.LastOrDefault(e => e.Kind == kind) is { } entry
            && Guid.TryParse(entry.Generation, out Guid generation)
            ? generation
            : null;

    private bool AppendJournal(string kind, string detail, Guid? generation)
    {
        long seq = _entries.Count == 0 ? 1 : _entries[^1].Seq + 1;
        var entry = new DeferredTrialJournalEntry(
            seq, kind, _marker.PlanHash, generation?.ToString(), detail,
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

    private TrialAdmission BuildTrial()
        => new(_plan!.WaveId, _marker.Tuple, _marker.IsRegistered,
        [
            new AuthorizedWriteTransition(_plan.Field, _plan.Index, _plan.AppliedValue, _plan.BaselineValue, true),
            new AuthorizedWriteTransition(_plan.Field, _plan.Index, _plan.BaselineValue, _plan.AppliedValue, false),
        ]);

    private bool BoundPlan(DeferredResumePlan? plan, out DeferredResumeResult? refused)
    {
        if (_plan is null || plan is null || !ReferenceEquals(plan, _plan))
        {
            refused = Refuse("session-binding", "plan was not built by this resume operation from the marker; nothing sent");
            return false;
        }

        refused = null;
        return true;
    }

    private bool ChannelAvailable(out DeferredResumeResult unavailable)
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

    private bool RestoreReceiptMatches(DeferredWriteReceipt? actual)
        => actual is not null && _restoreReceipt is not null
           && actual.PlanHash == _restoreReceipt.PlanHash
           && actual.Label == "resume-restore" && actual.Label == _restoreReceipt.Label
           && actual.Scenario == _restoreReceipt.Scenario
           && actual.Field == _restoreReceipt.Field && actual.Index == _restoreReceipt.Index
           && actual.From == _restoreReceipt.From && actual.To == _restoreReceipt.To
           && actual.ReadbackClass == _restoreReceipt.ReadbackClass
           && actual.ReadbackValue == _restoreReceipt.ReadbackValue
           && actual.DeviceSerialFingerprint == _restoreReceipt.DeviceSerialFingerprint
           && actual.DeviceIdFingerprint == _restoreReceipt.DeviceIdFingerprint
           && actual.Tuple.Equals(_restoreReceipt.Tuple)
           && actual.GenerationAtWrite == _restoreReceipt.GenerationAtWrite;

    private bool SaveReceiptMatches(DeferredSaveReceipt? actual)
    {
        DeferredSaveReceipt? expected = _saveReceipt;
        if (expected is null)
        {
            // Cross-session journal entry: no receipt object exists; binding is
            // the journal RESULT_SAVE2 generation plus snapshot verification.
            return actual is null && _save2Generation.HasValue;
        }

        return actual is not null
            && actual.PlanHash == expected.PlanHash
            && actual.Label == "Save#2" && actual.Label == expected.Label
            && actual.DeviceSerialFingerprint == expected.DeviceSerialFingerprint
            && actual.DeviceIdFingerprint == expected.DeviceIdFingerprint
            && actual.Tuple.Equals(expected.Tuple)
            && actual.GenerationAtSend == expected.GenerationAtSend;
    }

    private bool PersistedMatches(DeferredPersistedReceipt? actual, string kind)
    {
        DeferredPersistedReceipt? expected = _bootReceiptForWrite;
        return actual is not null && expected is not null
            && actual.PlanHash == expected.PlanHash
            && actual.Kind == kind && actual.Kind == expected.Kind
            && actual.DeviceSerialFingerprint == expected.DeviceSerialFingerprint
            && actual.DeviceIdFingerprint == expected.DeviceIdFingerprint
            && actual.Tuple.Equals(expected.Tuple)
            && actual.GenerationAtVerify == expected.GenerationAtVerify;
    }

    private bool SameIdentity(SettingsSnapshot fresh)
        => _marker.DeviceSerialFingerprint is { Length: > 0 }
           && _marker.DeviceIdFingerprint is { Length: > 0 }
           && string.Equals(fresh.DeviceSerialFingerprint, _marker.DeviceSerialFingerprint, StringComparison.Ordinal)
           && string.Equals(fresh.DeviceIdFingerprint, _marker.DeviceIdFingerprint, StringComparison.Ordinal)
           && fresh.Firmware.Equals(_marker.Tuple)
           && fresh.IsRegistered == _marker.IsRegistered;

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

    private DeferredResumeResult Ok(
        IReadOnlyList<SettingsWriteResult> results, string stage, string detail,
        SaveResult? save = null,
        DeferredWriteReceipt? writeReceipt = null,
        DeferredSaveReceipt? saveReceipt = null,
        DeferredPersistedReceipt? persistedReceipt = null,
        string? entryKind = null,
        DeferredResumePlan? plan = null)
        => new(true, stage, detail, results, save, writeReceipt, saveReceipt, persistedReceipt, plan, entryKind,
            BuildReport(stage, completed: true, detail, results, save));

    private DeferredResumeResult Refuse(string stage, string detail, SaveResult? save = null, bool retryableUnavailable = false)
        => new(false, stage, detail, [], save, ReportText: BuildReport(stage, completed: false, detail, [], save),
            RetryableUnavailable: retryableUnavailable);

    private DeferredResumeResult Terminal(
        IReadOnlyList<SettingsWriteResult> results, string stage, string detail, SaveResult? save)
    {
        _stage = DeferredResumeStage.Stopped;
        return new(false, stage, detail, results, save, ReportText: BuildReport(stage, completed: false, detail, results, save)
            + "Operation stopped; no automatic retry, rollback or Save was performed.");
    }

    private string BuildReport(string stage, bool completed, string detail,
        IReadOnlyList<SettingsWriteResult> results, SaveResult? save)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"DeferredResume: {_marker.WaveId}");
        sb.AppendLine($"Firmware tuple: {_marker.Tuple}; License: {(_marker.IsRegistered ? "PRO" : "Light")}");
        sb.AppendLine($"Marker plan hash: {_marker.PlanHash}");
        sb.AppendLine($"Stage: {stage}; Completed: {completed}; Operation stage: {_stage}; Entry: {_entryKind ?? "none"}");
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
