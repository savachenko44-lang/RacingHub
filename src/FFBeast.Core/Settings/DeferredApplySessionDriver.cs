using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Settings;

/// <summary>
/// Interactive session driver for the E8.5.3 §6 deferred-application operation,
/// mirroring the proven group-Save driver: live preview, separate typed approvals
/// for write / Save#1 / restore / Save#2, reconnect+attach after reboots, a
/// separate owner-confirmed full power cycle for each persistence proof, full
/// diff and stage display. Any failed stage stops the session immediately with
/// no automatic retry, rollback, re-preview or Save. The not-applied branch
/// concludes only after the full-baseline power-cycle verification inside the
/// operation; the driver never continues it into restore.
/// </summary>
public sealed class DeferredApplySessionDriver
{
    private const int MaxReconnectVerifyAttempts = 5;

    private readonly FirmwareCompatibility _compatibility;
    private readonly Func<Task<IFFBeastChannel>> _reopenAsync;
    private readonly IGroupSavePrompts _prompts;
    private readonly ISettingsConfirmation? _confirmation;
    private readonly ISettingsOperationJournal? _journal;
    private readonly IDeferredTrialMarkerStore? _markerStore;
    private readonly string? _interprocessLockPath;
    private IFFBeastChannel? _current;

    public DeferredApplySessionDriver(
        IFFBeastChannel initialChannel,
        FirmwareCompatibility compatibility,
        Func<Task<IFFBeastChannel>> reopenAsync,
        IGroupSavePrompts prompts,
        ISettingsConfirmation? confirmation = null,
        ISettingsOperationJournal? journal = null,
        IDeferredTrialMarkerStore? markerStore = null,
        string? interprocessLockPath = null)
    {
        _current = initialChannel ?? throw new ArgumentNullException(nameof(initialChannel));
        _compatibility = compatibility ?? throw new ArgumentNullException(nameof(compatibility));
        _reopenAsync = reopenAsync ?? throw new ArgumentNullException(nameof(reopenAsync));
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
        _confirmation = confirmation;
        _journal = journal;
        _markerStore = markerStore;
        _interprocessLockPath = interprocessLockPath;
    }

    private bool TryAcquireInterprocessLock(out DeferredTrialInterprocessLock? acquired)
    {
        acquired = null;
        if (_interprocessLockPath is null)
            return true;
        if (DeferredTrialInterprocessLock.TryAcquire(_interprocessLockPath, out acquired))
            return true;
        _prompts.Show("Refused: another deferred process holds the interprocess lock; nothing sent.");
        return false;
    }

    /// <summary>Explicit owner-confirmed recovery after an interrupted trial:
    /// captures the current full snapshot, requires exact identity and diff=0
    /// against the marker baseline, and only then (with separate owner
    /// confirmation) removes the marker. Any mismatch leaves the marker in
    /// place and blocks further trials. Never invoked automatically.</summary>
    public async Task<int> RunRecoverAsync()
    {
        if (!TryAcquireInterprocessLock(out DeferredTrialInterprocessLock? interlock))
            return 1;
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
        if (_markerStore is null)
        {
            _prompts.Show("Recovery refused: no deferred trial marker store is configured.");
            return 1;
        }

        DeferredTrialMarker? marker;
        try
        {
            marker = _markerStore.Load();
        }
        catch (Exception ex)
        {
            _prompts.Show($"Recovery refused: marker cannot be loaded ({ex.GetType().Name}); marker state unchanged.");
            return 1;
        }

        if (marker is null)
        {
            _prompts.Show("Recovery: no unfinished deferred trial marker exists; nothing to recover.");
            return 1;
        }

        // Fix1 (owner decision): recovery requires explicit confirmation that a
        // FULL power-off actually happened BEFORE any new baseline check. A
        // matching 93-value snapshot alone is never sufficient evidence.
        if (!_prompts.ConfirmFullPowerCycle(
            "recovery after an interrupted deferred trial (full power-off required before baseline re-check)"))
        {
            _prompts.Show("Recovery refused: owner did not confirm the full power-off/on cycle; marker preserved, no baseline check performed.");
            return 1;
        }

        SettingsSnapshot current;
        try
        {
            current = SettingsSnapshot.CaptureFromChannel(_current!);
        }
        catch (Exception ex)
        {
            _prompts.Show($"Recovery refused: baseline capture failed ({ex.GetType().Name}); marker preserved.");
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
            _prompts.Show($"Recovery refused: current snapshot does not exactly match the marker baseline (identityOk={identityOk}, diff={diffCount}); marker preserved, trials remain blocked.");
            return 1;
        }

        if (!_prompts.ConfirmRecovery(
            $"Remove the unfinished deferred trial marker for plan {marker.PlanHash} (scenario {marker.Scenario}, created {marker.CreatedUtc}) after separate analysis of the interruption?"))
        {
            _prompts.Show("Recovery not confirmed by owner; marker preserved, trials remain blocked.");
            return 1;
        }

        if (!_markerStore.Remove(marker.PlanHash))
        {
            _prompts.Show("Recovery refused: marker removal failed; marker preserved.");
            return 1;
        }

        _prompts.Show("Recovery complete: snapshot equals marker baseline (diff=0) and the unfinished-trial marker was removed by explicit owner confirmation.");
        return 0;
    }

    /// <summary>Runs one interactive deferred session for one scenario.
    /// Returns 0 on Completed (applied branch) or on the verified not-applied
    /// conclusion, 2 when the owner withheld a confirmation/approval, 1 on any
    /// failed stage or reconnect.</summary>
    public async Task<int> RunAsync(DeferredScenario scenario)
    {
        if (!TryAcquireInterprocessLock(out DeferredTrialInterprocessLock? interlock))
            return 1;
        try
        {
            return await RunCoreAsync(scenario);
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

    private async Task<int> RunCoreAsync(DeferredScenario scenario)
    {
        // Fix1 F2: an unfinished-trial marker blocks any new hardware trial.
        // It is never removed automatically (not by reconnect or a matching
        // visible baseline); see RunRecoverAsync for the separate procedure.
        if (_markerStore is not null)
        {
            DeferredTrialMarker? existing;
            try
            {
                existing = _markerStore.Load();
            }
            catch (Exception ex)
            {
                _prompts.Show($"Deferred trial blocked: marker cannot be loaded ({ex.GetType().Name}); nothing sent.");
                return 1;
            }

            if (existing is not null)
            {
                _prompts.Show($"Deferred trial blocked: unfinished trial marker present (plan {existing.PlanHash}, scenario {existing.Scenario}, created {existing.CreatedUtc}). Recovery requires the separate owner-confirmed procedure; nothing sent.");
                return 1;
            }
        }

        if (scenario == DeferredScenario.PinModeBrakingPwm)
        {
            // E2 bench preparation: scenario-specific attestation context the
            // generic prompt does not carry (the plan hash still binds the
            // formal attestation codes checked by the operation).
            _prompts.Show("Pin8 Braking PWM trial: Pin 8 must have NO external load connected "
                + "(motor/encoder only on this bench) — confirm no MOSFET/external circuit is wired to Pin 8 "
                + "and that you acknowledge the external-MOSFET PWM effect if the pin were wired.");
        }

        if (!_prompts.ConfirmSafetyAttestations())
        {
            _prompts.Show("Safety attestations not confirmed; nothing sent.");
            return 2;
        }

        var operation = new DeferredApplyOperation(_current!, _compatibility, _confirmation, _journal);
        DeferredApplyPlan plan;
        try
        {
            plan = operation.Preview(scenario, DeferredApplyOperation.RequiredSafetyAttestationsFor(scenario));
        }
        catch (Exception ex)
        {
            _prompts.Show($"Preview refused ({ex.GetType().Name}: {ex.Message}); nothing sent.");
            return 1;
        }

        PrintPlan(plan);

        if (!AskApproval("write", plan.ApprovalHash))
            return 2;

        // Fix1 F2: persist the unfinished-trial marker atomically BEFORE the
        // first mutating command. Failure to create it aborts with nothing sent.
        if (_markerStore is not null)
        {
            bool created;
            try
            {
                created = _markerStore.TryCreate(DeferredTrialMarker.FromPlan(plan));
            }
            catch (Exception ex)
            {
                _prompts.Show($"Deferred trial marker creation failed ({ex.GetType().Name}); nothing sent.");
                return 1;
            }

            if (!created)
            {
                _prompts.Show("Deferred trial marker creation refused: a marker already exists; nothing sent.");
                return 1;
            }

            _prompts.Show("Deferred trial marker created (unfinished trial recorded before first mutating command).");
        }

        DeferredApplyResult write = operation.WriteDeferred(plan, new GroupSaveApproval(plan.ApprovalHash, true));
        ShowResult(operation, write);
        if (!write.Completed)
            return 1;
        PrintActualDiff(plan, "after deferred write (expected: visible baseline)");

        if (!AskApproval("Save#1", plan.Save1ApprovalHash))
            return 2;
        DeferredApplyResult save1 = operation.SendSave1(plan, new GroupSaveApproval(plan.Save1ApprovalHash, true), write.WriteReceipt);
        ShowResult(operation, save1);
        if (!save1.Completed)
            return 1;

        if (!await ReconnectAsync(operation, afterWhat: "Save#1 reboot", fullPowerCycle: false))
            return 1;
        DeferredApplyResult boot = await VerifyWithReconnectAsync(operation,
            () => operation.VerifyAfterSaveBoot(plan, new GroupSaveVerificationAttestation(true), save1.SaveReceipt),
            afterWhat: "Save#1 reboot");
        ShowResult(operation, boot);
        if (!boot.Completed)
            return 1;
        PrintActualDiff(plan, "after Save#1 boot verification");

        if (!await ReconnectAsync(operation, afterWhat: "full power-off/on after Save#1 boot verification", fullPowerCycle: true))
            return 2;
        DeferredApplyResult power = await VerifyWithReconnectAsync(operation,
            () => operation.VerifyAfterPowerCycle(plan, new GroupSaveVerificationAttestation(true), boot.PersistedReceipt),
            afterWhat: "full power cycle");
        ShowResult(operation, power);
        if (!power.Completed)
            return 1;

        if (operation.CurrentStage == DeferredApplyStage.NotAppliedConfirmed)
        {
            _prompts.Show("Deferred scenario concluded: value verified NOT applied against the full baseline after Save reboot and full power cycle; no restore or Save#2 performed.");
            PrintActualDiff(plan, "not-applied conclusion");
            return ClearMarker(plan) ? 0 : 1;
        }

        if (!AskApproval("restore", plan.RestoreApprovalHash))
            return 2;
        DeferredApplyResult restore = operation.RestoreDeferred(plan, new GroupSaveApproval(plan.RestoreApprovalHash, true), power.PersistedReceipt);
        ShowResult(operation, restore);
        if (!restore.Completed)
            return 1;
        PrintActualDiff(plan, "after restore write");

        if (!AskApproval("Save#2", plan.Save2ApprovalHash))
            return 2;
        DeferredApplyResult save2 = operation.SendSave2(plan, new GroupSaveApproval(plan.Save2ApprovalHash, true), restore.WriteReceipt);
        ShowResult(operation, save2);
        if (!save2.Completed)
            return 1;

        if (!await ReconnectAsync(operation, afterWhat: "Save#2 reboot", fullPowerCycle: false))
            return 1;
        DeferredApplyResult finalBoot = await VerifyWithReconnectAsync(operation,
            () => operation.VerifyFinalAfterSave2Boot(plan, new GroupSaveVerificationAttestation(true), save2.SaveReceipt),
            afterWhat: "Save#2 reboot");
        ShowResult(operation, finalBoot);
        if (!finalBoot.Completed)
            return 1;

        if (!await ReconnectAsync(operation, afterWhat: "full power-off/on after Save#2 reboot verification", fullPowerCycle: true))
            return 2;
        DeferredApplyResult final = await VerifyWithReconnectAsync(operation,
            () => operation.VerifyFinalAfterPowerCycle(plan, new GroupSaveVerificationAttestation(true), finalBoot.PersistedReceipt),
            afterWhat: "final full power cycle");
        ShowResult(operation, final);
        if (!final.Completed)
            return 1;

        _prompts.Show("Deferred scenario completed at baseline; final snapshot equals baseline.");
        return ClearMarker(plan) ? 0 : 1;
    }

    private bool ClearMarker(DeferredApplyPlan plan)
    {
        if (_markerStore is null)
            return true;
        try
        {
            if (_markerStore.Remove(plan.ApprovalHash))
            {
                _prompts.Show("Deferred trial marker removed (trial concluded).");
                return true;
            }
        }
        catch (Exception ex)
        {
            _prompts.Show($"Deferred trial marker removal failed ({ex.GetType().Name}); marker preserved and trials remain blocked.");
            return false;
        }

        _prompts.Show("Deferred trial marker removal refused (plan hash mismatch); marker preserved and trials remain blocked.");
        return false;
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

    private async Task<bool> ReconnectAsync(DeferredApplyOperation operation, string afterWhat, bool fullPowerCycle)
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

    private async Task<bool> ReopenAndAttachAsync(DeferredApplyOperation operation)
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

    private async Task<DeferredApplyResult> VerifyWithReconnectAsync(
        DeferredApplyOperation operation, Func<DeferredApplyResult> verify, string afterWhat)
    {
        DeferredApplyResult result = verify();
        // Fix1 F6: only temporary device unavailability may be retried, and only
        // after an explicit owner-confirmed reconnect. Value/identity mismatches
        // and every other outcome stop the session via the caller.
        for (int attempt = 0; attempt < MaxReconnectVerifyAttempts
            && !result.Completed
            && result.RetryableUnavailable
            && operation.CurrentStage != DeferredApplyStage.Stopped; attempt++)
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

    private void PrintPlan(DeferredApplyPlan plan)
    {
        _prompts.Show($"Deferred plan {plan.WaveId} scenario={plan.Scenario} tuple={plan.Tuple} license={(plan.IsRegistered ? "PRO" : "Light")}");
        _prompts.Show($"  device fingerprints serial~{plan.DeviceSerialFingerprint} device~{plan.DeviceIdFingerprint} generation={plan.PreviewGeneration}");
        _prompts.Show($"  safety attestations: [{string.Join(", ", plan.SafetyAttestations)}]");
        _prompts.Show($"  exact transition: {plan.Field}[{plan.Index}] {plan.From}->{plan.To} (restore {plan.To}->{plan.From})");
        _prompts.Show("  expected visible snapshots: after deferred write = baseline; after Save#1 boot/power = applied value or baseline (not-applied branch); after restore+Save#2+power = baseline");
        _prompts.Show($"  plan approvalHash={plan.ApprovalHash}");
        _prompts.Show($"  stage hashes: write={plan.ApprovalHash} Save#1={plan.Save1ApprovalHash} restore={plan.RestoreApprovalHash} Save#2={plan.Save2ApprovalHash}");
        _prompts.Show("  stage: Previewed");
    }

    private void PrintActualDiff(DeferredApplyPlan plan, string label)
    {
        try
        {
            SettingsSnapshot baseline = new()
            {
                FirmwareReleaseType = plan.Tuple.ReleaseType,
                FirmwareMajor = plan.Tuple.Major,
                FirmwareMinor = plan.Tuple.Minor,
                FirmwarePatch = plan.Tuple.Patch,
                IsRegistered = plan.IsRegistered,
                DeviceSerialFingerprint = plan.DeviceSerialFingerprint,
                DeviceIdFingerprint = plan.DeviceIdFingerprint,
                Values = [.. plan.BaselineValues],
            };
            SettingsSnapshot current = SettingsSnapshot.CaptureFromChannel(_current!);
            IReadOnlyList<SettingsDiffEntry> diff = SettingsDiffer.Diff(baseline, current);
            _prompts.Show($"  full diff vs baseline ({label}): {diff.Count} field(s)");
            foreach (SettingsDiffEntry e in diff)
                _prompts.Show($"    {e.Field}[{e.Index}] baseline={e.CurrentValue} current={e.TargetValue}");
        }
        catch (Exception ex)
        {
            _prompts.Show($"  full diff vs baseline ({label}): unavailable ({ex.GetType().Name})");
        }
    }

    private void ShowResult(DeferredApplyOperation operation, DeferredApplyResult result)
    {
        _prompts.Show(result.ReportText);
        _prompts.Show($"  result stage: {result.Stage}; completed: {result.Completed}; operation stage: {operation.CurrentStage}");
    }
}
