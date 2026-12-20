using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Settings;

/// <summary>
/// Interactive driver for sequential group trials (E8.5.3 remaining groups):
/// live preview or marker-based resume entry, per-field typed approvals for
/// writes/restores, one common Save and Save#2, reconnect+attach after reboots,
/// separate owner-confirmed full power cycles, marker creation before the first
/// mutating command and removal only after Completed. Any failed stage stops
/// the session; verification retries only for temporary unavailability after an
/// owner-confirmed reconnect.
/// </summary>
public sealed class GroupTrialSessionDriver
{
    private const int MaxReconnectVerifyAttempts = 5;

    private readonly FirmwareCompatibility _compatibility;
    private readonly Func<Task<IFFBeastChannel>> _reopenAsync;
    private readonly IGroupSavePrompts _prompts;
    private readonly IGroupTrialMarkerStore _markerStore;
    private readonly Func<string, IDeferredTrialJournalStore> _journalFactory;
    private readonly ISettingsConfirmation? _confirmation;
    private readonly ISettingsOperationJournal? _operationJournal;
    private readonly string? _interprocessLockPath;
    private IFFBeastChannel? _current;
    private long? _motionCandidate;

    public GroupTrialSessionDriver(
        IFFBeastChannel initialChannel,
        FirmwareCompatibility compatibility,
        Func<Task<IFFBeastChannel>> reopenAsync,
        IGroupSavePrompts prompts,
        IGroupTrialMarkerStore markerStore,
        Func<string, IDeferredTrialJournalStore> journalFactory,
        ISettingsConfirmation? confirmation = null,
        ISettingsOperationJournal? operationJournal = null,
        string? interprocessLockPath = null)
    {
        _current = initialChannel ?? throw new ArgumentNullException(nameof(initialChannel));
        _compatibility = compatibility ?? throw new ArgumentNullException(nameof(compatibility));
        _reopenAsync = reopenAsync ?? throw new ArgumentNullException(nameof(reopenAsync));
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
        _markerStore = markerStore ?? throw new ArgumentNullException(nameof(markerStore));
        _journalFactory = journalFactory ?? throw new ArgumentNullException(nameof(journalFactory));
        _confirmation = confirmation;
        _operationJournal = operationJournal;
        _interprocessLockPath = interprocessLockPath;
    }

    /// <summary>Explicit owner-confirmed recovery of an interrupted group trial:
    /// requires confirmed full power-off BEFORE the baseline check, exact
    /// identity and diff=0 against the marker baseline, and separate recovery
    /// confirmation; only then is the marker removed. Journal is preserved.</summary>
    public async Task<int> RunRecoverAsync()
    {
        DeferredTrialInterprocessLock? interlock = null;
        if (_interprocessLockPath is not null
            && !DeferredTrialInterprocessLock.TryAcquire(_interprocessLockPath, out interlock))
        {
            _prompts.Show("Group recovery refused: another deferred/group process holds the interprocess lock; nothing sent.");
            return 1;
        }

        try
        {
            return RunRecoverCore();
        }
        finally
        {
            IFFBeastChannel? current = _current;
            _current = null;
            if (!await DriverChannelRelease.ReleaseAsync(current))
            {
                _prompts.Show(DriverChannelRelease.UnconfirmedMessage);
            }
            interlock?.Dispose();
        }
    }

    private int RunRecoverCore()
    {
        GroupTrialMarker? marker;
        try
        {
            marker = _markerStore.Load();
        }
        catch (Exception ex)
        {
            _prompts.Show($"Group recovery refused: marker cannot be loaded ({ex.GetType().Name}); marker state unchanged.");
            return 1;
        }

        if (marker is null)
        {
            _prompts.Show("Group recovery: no unfinished group trial marker exists; nothing to recover.");
            return 1;
        }

        if (!_prompts.ConfirmFullPowerCycle(
            "group recovery after an interrupted group trial (full power-off required before baseline re-check)"))
        {
            _prompts.Show("Group recovery refused: owner did not confirm the full power-off/on cycle; marker preserved, no baseline check performed.");
            return 1;
        }

        SettingsSnapshot current;
        try
        {
            current = SettingsSnapshot.CaptureFromChannel(_current!);
        }
        catch (Exception ex)
        {
            _prompts.Show($"Group recovery refused: baseline capture failed ({ex.GetType().Name}); marker preserved.");
            return 1;
        }

        SettingsSnapshot baseline = marker.ToBaselineSnapshot();
        bool identityOk = marker.DeviceSerialFingerprint is { Length: > 0 }
            && marker.DeviceIdFingerprint is { Length: > 0 }
            && string.Equals(current.DeviceSerialFingerprint, marker.DeviceSerialFingerprint, StringComparison.Ordinal)
            && string.Equals(current.DeviceIdFingerprint, marker.DeviceIdFingerprint, StringComparison.Ordinal)
            && current.Firmware.Equals(marker.Tuple)
            && current.IsRegistered == marker.IsRegistered;
        int diffCount;
        try
        {
            diffCount = identityOk ? SettingsDiffer.Diff(baseline, current).Count : -1;
        }
        catch (InvalidOperationException)
        {
            diffCount = -1;
        }

        if (!identityOk || diffCount != 0)
        {
            _prompts.Show($"Group recovery refused: current snapshot does not exactly match the marker baseline (identityOk={identityOk}, diff={diffCount}); marker preserved.");
            return 1;
        }

        if (!_prompts.ConfirmRecovery(
            $"Remove the unfinished group trial marker for plan {marker.PlanHash} (group {marker.GroupName}, created {marker.CreatedUtc}) after separate analysis of the interruption?"))
        {
            _prompts.Show("Group recovery not confirmed by owner; marker preserved.");
            return 1;
        }

        bool removed;
        try
        {
            removed = _markerStore.Remove(marker.PlanHash);
        }
        catch (Exception ex)
        {
            _prompts.Show($"Group recovery marker removal failed ({ex.GetType().Name}); marker preserved.");
            return 1;
        }

        if (!removed)
        {
            _prompts.Show("Group recovery marker removal refused; marker preserved.");
            return 1;
        }

        _prompts.Show("Group recovery complete: snapshot equals marker baseline (diff=0) and the unfinished-trial marker was removed by explicit owner confirmation. Journal preserved for diagnostics.");
        return 0;
    }

    /// <summary>Light MotionRange run with an explicit candidate C (540-&gt;C):
    /// ramOnlyProbe=true performs a RAM-only probe (no Save); false uses the
    /// persisted Save/Save#2 flow.</summary>
    public async Task<int> RunMotionAsync(long candidate, bool ramOnlyProbe)
    {
        _motionCandidate = candidate;
        return await RunAsync(ramOnlyProbe ? GroupTrialKind.LightMotionProbe : GroupTrialKind.LightMotion);
    }

    public async Task<int> RunAsync(GroupTrialKind kind)
    {
        DeferredTrialInterprocessLock? interlock = null;
        if (_interprocessLockPath is not null
            && !DeferredTrialInterprocessLock.TryAcquire(_interprocessLockPath, out interlock))
        {
            _prompts.Show("Group trial refused: another deferred/group process holds the interprocess lock; nothing sent.");
            return 1;
        }

        try
        {
            return await RunCoreAsync(kind);
        }
        finally
        {
            IFFBeastChannel? current = _current;
            _current = null;
            if (!await DriverChannelRelease.ReleaseAsync(current))
            {
                _prompts.Show(DriverChannelRelease.UnconfirmedMessage);
            }
            interlock?.Dispose();
        }
    }

    private async Task<int> RunCoreAsync(GroupTrialKind kind)
    {
        GroupTrialMarker? existingMarker;
        try
        {
            existingMarker = _markerStore.Load();
        }
        catch (Exception ex)
        {
            _prompts.Show($"Group trial blocked: marker cannot be loaded ({ex.GetType().Name}); nothing sent.");
            return 1;
        }

        if (existingMarker is not null
            && !string.Equals(existingMarker.GroupName, kind.ToString(), StringComparison.Ordinal))
        {
            _prompts.Show($"Group trial blocked: existing marker is for {existingMarker.GroupName}, not {kind}; nothing sent.");
            return 1;
        }

        if (!_prompts.ConfirmSafetyAttestations())
        {
            _prompts.Show("Safety attestations not confirmed; nothing sent.");
            return 2;
        }

        GroupTrialOperation operation;
        GroupTrialPlan plan;
        bool markerCreated = existingMarker is not null;
        if (existingMarker is not null)
        {
            operation = new GroupTrialOperation(
                _current!, _compatibility, _journalFactory, _confirmation, _operationJournal, resumeMarker: existingMarker);
            GroupTrialResult validation = operation.ValidateEntry();
            ShowResult(operation, validation);
            if (!validation.Completed)
                return 1;
            plan = validation.Plan!;
            _prompts.Show($"Detected entry state: {validation.EntryKind}. Verify it against the journal/snapshot printed above.");
            if (!_prompts.ConfirmResumeEntry(validation.EntryKind ?? "unknown"))
            {
                _prompts.Show("Owner did not confirm the detected entry state; stopping, nothing further sent.");
                return 2;
            }
        }
        else
        {
            operation = new GroupTrialOperation(_current!, _compatibility, _journalFactory, _confirmation, _operationJournal);
            try
            {
                plan = kind is GroupTrialKind.LightMotion or GroupTrialKind.LightMotionProbe
                    ? operation.PreviewMotion(
                        _motionCandidate ?? throw new InvalidOperationException("Motion candidate is required."),
                        kind == GroupTrialKind.LightMotionProbe,
                        GroupTrialOperation.RequiredSafetyAttestationsFor(kind))
                    : operation.Preview(kind, GroupTrialOperation.RequiredSafetyAttestationsFor(kind));
            }
            catch (Exception ex)
            {
                _prompts.Show($"Preview refused ({ex.GetType().Name}: {ex.Message}); nothing sent.");
                return 1;
            }

            PrintPlan(plan);
        }

        while (operation.CurrentStage is GroupTrialStage.Previewed or GroupTrialStage.Writing)
        {
            GroupTrialTransition t = plan.Transitions[operation.NextWriteIndex];
            if (!AskApproval($"write-{t.Field}", plan.FieldWriteHash(t)))
                return 2;
            if (!markerCreated)
            {
                bool created;
                try
                {
                    created = _markerStore.TryCreate(plan.ToMarker());
                }
                catch (Exception ex)
                {
                    _prompts.Show($"Group trial marker creation failed ({ex.GetType().Name}); nothing sent.");
                    return 1;
                }

                if (!created)
                {
                    _prompts.Show("Group trial marker creation refused: a marker already exists; nothing sent.");
                    return 1;
                }

                markerCreated = true;
                _prompts.Show("Group trial marker created (unfinished trial recorded before first mutating command).");
            }

            GroupTrialResult write = operation.WriteNext(plan, new GroupSaveApproval(plan.FieldWriteHash(t), true));
            ShowResult(operation, write);
            if (!write.Completed)
                return 1;
            PrintActualDiff(plan, $"after write {t.Field}[{t.Index}]");
        }

        if (plan.IsRamOnly
            && operation.CurrentStage is GroupTrialStage.WrittenAwaitingSave or GroupTrialStage.Restoring)
        {
            while (operation.CurrentStage is GroupTrialStage.WrittenAwaitingSave or GroupTrialStage.Restoring)
            {
                GroupTrialTransition t = plan.Transitions[plan.Transitions.Count - 1 - operation.NextRestoreIndex];
                if (!AskApproval($"restore-{t.Field}", plan.FieldRestoreHash(t)))
                    return 2;
                GroupTrialResult restore = operation.RestoreNext(plan, new GroupSaveApproval(plan.FieldRestoreHash(t), true));
                ShowResult(operation, restore);
                if (!restore.Completed)
                    return 1;
                PrintActualDiff(plan, $"after RAM restore {t.Field}[{t.Index}]");
            }
        }

        if (plan.IsRamOnly && operation.CurrentStage == GroupTrialStage.RestoredAwaitingSave2)
        {
            if (!AskApproval("ram-complete", plan.RamCompleteHash))
                return 2;
            GroupTrialResult done = operation.CompleteRamOnly(plan, new GroupSaveApproval(plan.RamCompleteHash, true));
            ShowResult(operation, done);
            if (!done.Completed)
                return 1;
        }

        if (!plan.IsRamOnly && operation.CurrentStage == GroupTrialStage.WrittenAwaitingSave)
        {
            if (!AskApproval("Save#1", plan.Save1ApprovalHash))
                return 2;
            GroupTrialResult save = operation.SaveCommon(plan, new GroupSaveApproval(plan.Save1ApprovalHash, true));
            ShowResult(operation, save);
            if (!save.Completed)
                return 1;
        }

        if (operation.CurrentStage == GroupTrialStage.SaveSentAwaitingBootVerify)
        {
            if (!await ReconnectAsync(operation, afterWhat: "Save#1 reboot", fullPowerCycle: false))
                return 1;
            GroupTrialResult boot = await VerifyWithReconnectAsync(operation,
                () => operation.VerifyBoot(plan, new GroupSaveVerificationAttestation(true), BootSaveReceipt(operation)),
                afterWhat: "Save#1 reboot");
            ShowResult(operation, boot);
            if (!boot.Completed)
                return 1;
            PrintActualDiff(plan, "after Save#1 boot verification");
        }

        if (operation.CurrentStage == GroupTrialStage.BootVerifiedAwaitingPowerCycleVerify)
        {
            if (!await ReconnectAsync(operation, afterWhat: "full power-off/on after Save#1 boot verification", fullPowerCycle: true))
                return 2;
            GroupTrialResult power = await VerifyWithReconnectAsync(operation,
                () => operation.VerifyPower(plan, new GroupSaveVerificationAttestation(true), BootPersistedReceipt(operation)),
                afterWhat: "full power cycle");
            ShowResult(operation, power);
            if (!power.Completed)
                return 1;
        }

        while (operation.CurrentStage is GroupTrialStage.PersistedConfirmed or GroupTrialStage.Restoring)
        {
            GroupTrialTransition t = plan.Transitions[plan.Transitions.Count - 1 - operation.NextRestoreIndex];
            if (!AskApproval($"restore-{t.Field}", plan.FieldRestoreHash(t)))
                return 2;
            GroupTrialResult restore = operation.RestoreNext(plan, new GroupSaveApproval(plan.FieldRestoreHash(t), true));
            ShowResult(operation, restore);
            if (!restore.Completed)
                return 1;
            PrintActualDiff(plan, $"after restore {t.Field}[{t.Index}]");
        }

        if (!plan.IsRamOnly && operation.CurrentStage == GroupTrialStage.RestoredAwaitingSave2)
        {
            if (!AskApproval("Save#2", plan.Save2ApprovalHash))
                return 2;
            GroupTrialResult save2 = operation.SendSave2(plan, new GroupSaveApproval(plan.Save2ApprovalHash, true));
            ShowResult(operation, save2);
            if (!save2.Completed)
                return 1;
        }

        if (operation.CurrentStage == GroupTrialStage.Save2SentAwaitingBootVerify)
        {
            if (!await ReconnectAsync(operation, afterWhat: "Save#2 reboot", fullPowerCycle: false))
                return 1;
            GroupTrialResult finalBoot = await VerifyWithReconnectAsync(operation,
                () => operation.VerifyFinalBoot(plan, new GroupSaveVerificationAttestation(true), Save2Receipt(operation)),
                afterWhat: "Save#2 reboot");
            ShowResult(operation, finalBoot);
            if (!finalBoot.Completed)
                return 1;
            PrintActualDiff(plan, "after Save#2 boot verification");
        }

        if (operation.CurrentStage == GroupTrialStage.FinalBootVerifiedAwaitingPowerCycleVerify)
        {
            if (!await ReconnectAsync(operation, afterWhat: "final full power-off/on after Save#2 boot verification", fullPowerCycle: true))
                return 2;
            GroupTrialResult final = await VerifyWithReconnectAsync(operation,
                () => operation.VerifyFinalPower(plan, new GroupSaveVerificationAttestation(true), FinalBootReceipt(operation)),
                afterWhat: "final full power cycle");
            ShowResult(operation, final);
            if (!final.Completed)
                return 1;
        }

        if (operation.CurrentStage != GroupTrialStage.Completed)
        {
            _prompts.Show($"Stopping: operation stage is {operation.CurrentStage}, not Completed.");
            return 1;
        }

        bool removed;
        try
        {
            removed = _markerStore.Remove(plan.ApprovalHash);
        }
        catch (Exception ex)
        {
            _prompts.Show($"Group trial completed at baseline but marker removal failed ({ex.GetType().Name}); marker preserved.");
            return 1;
        }

        if (!removed)
        {
            _prompts.Show("Group trial completed at baseline but marker removal was refused; marker preserved.");
            return 1;
        }

        _prompts.Show("Group trial completed at baseline; marker removed.");
        return 0;
    }

    // Receipts are tracked inside the operation; the driver passes null and the
    // operation validates its own stored receipt/journal state internally.
    private static DeferredSaveReceipt? BootSaveReceipt(GroupTrialOperation op) => op.LastSaveReceipt;
    private static DeferredSaveReceipt? Save2Receipt(GroupTrialOperation op) => op.LastSave2Receipt;
    private static DeferredPersistedReceipt? BootPersistedReceipt(GroupTrialOperation op) => op.LastBootPersistedReceipt;
    private static DeferredPersistedReceipt? FinalBootReceipt(GroupTrialOperation op) => op.LastFinalBootPersistedReceipt;

    private bool AskApproval(string stageLabel, string expectedHash)
    {
        _prompts.Show($"Approval required for stage '{stageLabel}': {expectedHash}");
        string? typed = _prompts.AskStageApproval(stageLabel, expectedHash)?.Trim();
        if (!string.Equals(typed, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            _prompts.Show($"Approval hash mismatch for stage '{stageLabel}'; stopping, nothing further sent.");
            return false;
        }

        return true;
    }

    private async Task<bool> ReconnectAsync(GroupTrialOperation operation, string afterWhat, bool fullPowerCycle)
    {
        bool confirmed = fullPowerCycle
            ? _prompts.ConfirmFullPowerCycle(afterWhat)
            : _prompts.ConfirmReconnected(afterWhat);
        if (!confirmed)
        {
            _prompts.Show($"Owner did not confirm {(fullPowerCycle ? "the full power-off/on cycle" : "the reconnect")} after {afterWhat}; stopping.");
            return false;
        }

        return await ReopenAndAttachAsync(operation);
    }

    private async Task<bool> ReopenAndAttachAsync(GroupTrialOperation operation)
    {
        IFFBeastChannel? previous = _current;
        _current = null;
        if (previous is not null && !await DriverChannelRelease.ReleaseAsync(previous))
        {
            _prompts.Show(DriverChannelRelease.UnconfirmedMessage);
            return false;
        }

        IFFBeastChannel next;
        try
        {
            next = await _reopenAsync();
        }
        catch (Exception ex)
        {
            _prompts.Show($"Reconnect failed ({ex.GetType().Name}); stopping.");
            return false;
        }

        try
        {
            operation.AttachChannel(next);
        }
        catch (Exception ex)
        {
            _prompts.Show($"Attach of the reconnected channel refused ({ex.GetType().Name}: {ex.Message}); stopping.");
            if (!await DriverChannelRelease.ReleaseAsync(next))
            {
                _prompts.Show(DriverChannelRelease.UnconfirmedMessage);
            }
            return false;
        }

        _current = next;
        _prompts.Show($"Reconnected on generation {next.SessionGeneration}; device identity will be re-verified by the next stage.");
        return true;
    }

    private async Task<GroupTrialResult> VerifyWithReconnectAsync(
        GroupTrialOperation operation, Func<GroupTrialResult> verify, string afterWhat)
    {
        GroupTrialResult result = verify();
        for (int attempt = 0; attempt < MaxReconnectVerifyAttempts
            && !result.Completed
            && result.RetryableUnavailable
            && operation.CurrentStage != GroupTrialStage.Stopped; attempt++)
        {
            _prompts.Show($"Verification unavailable ({result.Stage}: {result.Detail}); owner reconnect required before any retry.");
            if (!_prompts.ConfirmReconnected(afterWhat))
                return result;
            if (!await ReopenAndAttachAsync(operation))
                return result;
            result = verify();
        }

        return result;
    }

    private void PrintPlan(GroupTrialPlan plan)
    {
        long? force = plan.BaselineValues.FirstOrDefault(v => v.Field == FieldId.ForceEnabled && v.Index == 0)?.Value;
        _prompts.Show($"Group trial plan {plan.WaveId} kind={plan.Kind} tuple={plan.Tuple} license={(plan.IsRegistered ? "PRO" : "Light")}");
        _prompts.Show($"  device fingerprints serial~{plan.DeviceSerialFingerprint} device~{plan.DeviceIdFingerprint} generation={plan.PreviewGeneration} baseline ForceEnabled={force?.ToString() ?? "unknown"}");
        _prompts.Show($"  safety attestations: [{string.Join(", ", plan.SafetyAttestations)}]");
        _prompts.Show("  sequential transitions (each followed by full 93-value read-back/diff):");
        foreach (GroupTrialTransition t in plan.Transitions)
            _prompts.Show($"    {t.Field}[{t.Index}] {t.From}->{t.To}");
        _prompts.Show($"  plan approvalHash={plan.ApprovalHash}");
        _prompts.Show($"  stage hashes: write-plan={plan.ApprovalHash} Save#1={plan.Save1ApprovalHash} Save#2={plan.Save2ApprovalHash}");
        foreach (GroupTrialTransition t in plan.Transitions)
            _prompts.Show($"    field {t.Field}[{t.Index}]: write={plan.FieldWriteHash(t)} restore={plan.FieldRestoreHash(t)}");
        _prompts.Show("  stage: Previewed");
    }

    private void PrintActualDiff(GroupTrialPlan plan, string label)
    {
        try
        {
            SettingsSnapshot current = SettingsSnapshot.CaptureFromChannel(_current!);
            IReadOnlyList<SettingsDiffEntry> diff = SettingsDiffer.Diff(plan.ToBaselineSnapshot(), current);
            _prompts.Show($"  full diff vs baseline ({label}): {diff.Count} field(s)");
            foreach (SettingsDiffEntry e in diff)
                _prompts.Show($"    {e.Field}[{e.Index}] baseline={e.CurrentValue} current={e.TargetValue}");
        }
        catch (Exception ex)
        {
            _prompts.Show($"  full diff vs baseline ({label}): unavailable ({ex.GetType().Name})");
        }
    }

    private void ShowResult(GroupTrialOperation operation, GroupTrialResult result)
    {
        _prompts.Show(result.ReportText);
        _prompts.Show($"  result stage: {result.Stage}; completed: {result.Completed}; operation stage: {operation.CurrentStage}");
    }
}
