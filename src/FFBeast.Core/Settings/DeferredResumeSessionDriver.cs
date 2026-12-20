using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Settings;

/// <summary>
/// Interactive driver for the protected continuation of an interrupted deferred
/// ForceEnabled trial (E8_5_3_DEFERRED_RESUME_PLAN). Reuses the proven prompt
/// surface and reconnect discipline: marker/journal-authoritative entry state
/// explicitly confirmed by the owner, separate typed approvals for restore and
/// Save#2, reconnect+attach after reboots, separate full-power confirmations,
/// and marker removal only after Completed. Any failed stage stops the session;
/// verification retries happen only for temporary unavailability after an
/// owner-confirmed reconnect.
/// </summary>
public sealed class DeferredResumeSessionDriver
{
    private const int MaxReconnectVerifyAttempts = 5;

    private readonly FirmwareCompatibility _compatibility;
    private readonly Func<Task<IFFBeastChannel>> _reopenAsync;
    private readonly IGroupSavePrompts _prompts;
    private readonly IDeferredTrialMarkerStore _markerStore;
    private readonly IDeferredTrialJournalStore _journalStore;
    private readonly ISettingsConfirmation? _confirmation;
    private readonly ISettingsOperationJournal? _operationJournal;
    private readonly string? _interprocessLockPath;
    private IFFBeastChannel? _current;

    public DeferredResumeSessionDriver(
        IFFBeastChannel initialChannel,
        FirmwareCompatibility compatibility,
        Func<Task<IFFBeastChannel>> reopenAsync,
        IGroupSavePrompts prompts,
        IDeferredTrialMarkerStore markerStore,
        IDeferredTrialJournalStore journalStore,
        ISettingsConfirmation? confirmation = null,
        ISettingsOperationJournal? journal = null,
        string? interprocessLockPath = null)
    {
        _current = initialChannel ?? throw new ArgumentNullException(nameof(initialChannel));
        _compatibility = compatibility ?? throw new ArgumentNullException(nameof(compatibility));
        _reopenAsync = reopenAsync ?? throw new ArgumentNullException(nameof(reopenAsync));
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
        _markerStore = markerStore ?? throw new ArgumentNullException(nameof(markerStore));
        _journalStore = journalStore ?? throw new ArgumentNullException(nameof(journalStore));
        _confirmation = confirmation;
        _operationJournal = journal;
        _interprocessLockPath = interprocessLockPath;
    }

    public async Task<int> RunAsync()
    {
        // Fix1 A4: exclusive interprocess lock for the whole resume lifecycle.
        // A second resume process is refused here, before any device command.
        DeferredTrialInterprocessLock? interlock = null;
        if (_interprocessLockPath is not null
            && !DeferredTrialInterprocessLock.TryAcquire(_interprocessLockPath, out interlock))
        {
            _prompts.Show("Resume refused: another deferred resume process holds the interprocess lock; nothing sent.");
            return 1;
        }

        try
        {
            return await RunCoreAsync();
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

    private async Task<int> RunCoreAsync()
    {
        DeferredTrialMarker? marker;
        try
        {
            marker = _markerStore.Load();
        }
        catch (Exception ex)
        {
            _prompts.Show($"Resume refused: marker cannot be loaded ({ex.GetType().Name}); nothing sent.");
            return 1;
        }

        if (marker is null)
        {
            _prompts.Show("Resume refused: no unfinished deferred trial marker exists; nothing sent.");
            return 1;
        }

        if (!_prompts.ConfirmSafetyAttestations())
        {
            _prompts.Show("Safety attestations not confirmed; nothing sent.");
            return 2;
        }

        DeferredResumeOperation operation;
        try
        {
            operation = new DeferredResumeOperation(_current!, _compatibility, marker, _journalStore, _confirmation, _operationJournal);
        }
        catch (Exception ex)
        {
            _prompts.Show($"Resume refused ({ex.GetType().Name}: {ex.Message}); nothing sent.");
            return 1;
        }
        DeferredResumeResult validation = operation.ValidateEntry();
        ShowResult(operation, validation);
        if (!validation.Completed)
            return 1;

        DeferredResumePlan plan = validation.Plan!;
        _prompts.Show($"Detected entry state: {validation.EntryKind} (see validation detail above).");
        if (!_prompts.ConfirmResumeEntry(validation.EntryKind ?? "unknown"))
        {
            _prompts.Show("Owner did not confirm the detected entry state; stopping, nothing further sent.");
            return 2;
        }

        DeferredSaveReceipt? saveReceipt = null;
        DeferredWriteReceipt? restoreReceipt = null;

        if (operation.CurrentStage == DeferredResumeStage.EntryValidated
            && validation.EntryKind == "AppliedPreRestore")
        {
            if (!AskApproval("restore", plan.RestoreApprovalHash))
                return 2;
            DeferredResumeResult restore = operation.RestoreDeferredResume(plan, new GroupSaveApproval(plan.RestoreApprovalHash, true));
            ShowResult(operation, restore);
            if (!restore.Completed)
                return 1;
            restoreReceipt = restore.WriteReceipt;
            PrintActualDiff(plan, "after resume restore");
        }

        if (operation.CurrentStage == DeferredResumeStage.RestoredAwaitingSave2)
        {
            if (!AskApproval("Save#2", plan.Save2ApprovalHash))
                return 2;
            DeferredResumeResult save2 = operation.SendSave2Resume(
                plan, new GroupSaveApproval(plan.Save2ApprovalHash, true), restoreReceipt);
            ShowResult(operation, save2);
            if (!save2.Completed)
                return 1;
            saveReceipt = save2.SaveReceipt;
        }

        if (!await ReconnectAsync(operation, afterWhat: "Save#2 reboot", fullPowerCycle: false))
            return 1;
        DeferredResumeResult boot = await VerifyWithReconnectAsync(operation,
            () => operation.VerifyBootResume(plan, new GroupSaveVerificationAttestation(true), saveReceipt),
            afterWhat: "Save#2 reboot");
        ShowResult(operation, boot);
        if (!boot.Completed)
            return 1;
        PrintActualDiff(plan, "after Save#2 boot verification");

        if (!await ReconnectAsync(operation, afterWhat: "final full power-off/on after Save#2 boot verification", fullPowerCycle: true))
            return 2;
        DeferredResumeResult final = await VerifyWithReconnectAsync(operation,
            () => operation.VerifyPowerResume(plan, new GroupSaveVerificationAttestation(true), boot.PersistedReceipt),
            afterWhat: "final full power cycle");
        ShowResult(operation, final);
        if (!final.Completed)
            return 1;

        bool removed;
        try
        {
            removed = _markerStore.Remove(marker.PlanHash);
        }
        catch (Exception ex)
        {
            _prompts.Show($"Trial completed at baseline but marker removal failed ({ex.GetType().Name}); marker preserved.");
            return 1;
        }

        if (!removed)
        {
            _prompts.Show("Trial completed at baseline but marker removal was refused; marker preserved.");
            return 1;
        }

        _prompts.Show("Deferred resume completed at baseline; marker removed.");
        return 0;
    }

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

    private async Task<bool> ReconnectAsync(DeferredResumeOperation operation, string afterWhat, bool fullPowerCycle)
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

    private async Task<bool> ReopenAndAttachAsync(DeferredResumeOperation operation)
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

    private async Task<DeferredResumeResult> VerifyWithReconnectAsync(
        DeferredResumeOperation operation, Func<DeferredResumeResult> verify, string afterWhat)
    {
        DeferredResumeResult result = verify();
        for (int attempt = 0; attempt < MaxReconnectVerifyAttempts
            && !result.Completed
            && result.RetryableUnavailable
            && operation.CurrentStage != DeferredResumeStage.Stopped; attempt++)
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

    private void PrintActualDiff(DeferredResumePlan plan, string label)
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

    private void ShowResult(DeferredResumeOperation operation, DeferredResumeResult result)
    {
        _prompts.Show(result.ReportText);
        _prompts.Show($"  result stage: {result.Stage}; completed: {result.Completed}; operation stage: {operation.CurrentStage}");
    }
}
