using FFBeast.Core.Protocol;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Settings;

/// <summary>
/// Owner-interaction surface of the interactive E8.5.3 group-Save session driver.
/// Implementations (console in the trial tool, scripted prompts in tests) never
/// decide safety themselves: the driver still requires exact typed stage hashes
/// and treats every failed stage result as a hard stop.
/// </summary>
public interface IGroupSavePrompts
{
    /// <summary>Displays one output line (plan, hashes, diff, stage, reports).</summary>
    void Show(string line);

    /// <summary>Owner confirms wheel-stationary / hands-off / power-reduction order before preview.</summary>
    bool ConfirmSafetyAttestations();

    /// <summary>Owner types the exact stage approval hash. The driver compares it verbatim.</summary>
    string? AskStageApproval(string stageLabel, string expectedHash);

    /// <summary>Owner confirms the device reconnected after a reboot (hands off the wheel).</summary>
    bool ConfirmReconnected(string afterWhat);

    /// <summary>Owner confirms a full physical power-off/on cycle actually happened.
    /// A USB reconnect alone must never be answered as true here.</summary>
    bool ConfirmFullPowerCycle(string afterWhat);

    /// <summary>Owner explicitly confirms marker recovery after an interrupted
    /// deferred trial (separate procedure; never automatic).</summary>
    bool ConfirmRecovery(string message);

    /// <summary>Owner confirms the detected resume entry state before any
    /// continuation stage is executed.</summary>
    bool ConfirmResumeEntry(string detectedEntry);
}

/// <summary>
/// Interactive session driver connecting <see cref="GroupSaveOperation"/> to a
/// host tool (FFBeast.WaveTrial --e853). It drives exactly the agreed sequence:
/// live preview, separate typed approvals for write / Save#1 / restore / Save#2,
/// reconnect+attach after the Save reboot and after each owner-confirmed full
/// power cycle, full-diff and stage display after every stage. Any failed stage
/// result stops the session immediately (exit 1) with no automatic retry,
/// rollback, re-preview or Save; the only repeated attempts are verification
/// re-prompts after an explicit owner-confirmed reconnect while the operation
/// itself reports its stage unchanged (channel unavailable, nothing verified).
/// </summary>
public sealed class GroupSaveSessionDriver
{
    private const int MaxReconnectVerifyAttempts = 5;

    private readonly FirmwareCompatibility _compatibility;
    private readonly Func<Task<IFFBeastChannel>> _reopenAsync;
    private readonly IGroupSavePrompts _prompts;
    private readonly ISettingsConfirmation? _confirmation;
    private readonly ISettingsOperationJournal? _journal;
    private IFFBeastChannel? _current;

    public GroupSaveSessionDriver(
        IFFBeastChannel initialChannel,
        FirmwareCompatibility compatibility,
        Func<Task<IFFBeastChannel>> reopenAsync,
        IGroupSavePrompts prompts,
        ISettingsConfirmation? confirmation = null,
        ISettingsOperationJournal? journal = null)
    {
        _current = initialChannel ?? throw new ArgumentNullException(nameof(initialChannel));
        _compatibility = compatibility ?? throw new ArgumentNullException(nameof(compatibility));
        _reopenAsync = reopenAsync ?? throw new ArgumentNullException(nameof(reopenAsync));
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
        _confirmation = confirmation;
        _journal = journal;
    }

    /// <summary>Runs one full interactive session. Returns 0 only on Completed,
    /// 2 when the owner withheld a required confirmation/approval, 1 on any
    /// failed stage or reconnect. Never continues automatically after an error.</summary>
    public async Task<int> RunAsync()
    {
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
        }
    }

    private async Task<int> RunCoreAsync()
    {
        if (!_prompts.ConfirmSafetyAttestations())
        {
            _prompts.Show("Safety attestations not confirmed; nothing sent.");
            return 2;
        }

        var operation = new GroupSaveOperation(_current!, _compatibility, _confirmation, _journal);
        GroupSavePlan plan;
        try
        {
            plan = operation.Preview(GroupSavePlan.RequiredSafetyAttestations);
        }
        catch (Exception ex)
        {
            _prompts.Show($"Preview refused ({ex.GetType().Name}: {ex.Message}); nothing sent.");
            return 1;
        }

        PrintPlan(plan);

        if (!AskApproval("write", plan.ApprovalHash))
            return 2;
        GroupSaveResult write = operation.WriteGroup(plan, new GroupSaveApproval(plan.ApprovalHash, true));
        ShowResult(operation, write);
        if (!write.Completed)
            return 1;
        PrintActualDiff(plan, "after write");

        if (!AskApproval("Save#1", plan.Save1ApprovalHash))
            return 2;
        GroupSaveResult save1 = operation.SendSave1(plan, new GroupSaveApproval(plan.Save1ApprovalHash, true), write.WriteReceipt);
        ShowResult(operation, save1);
        if (!save1.Completed)
            return 1;

        if (!await ReconnectAsync(operation, afterWhat: "Save#1 reboot", fullPowerCycle: false))
            return 1;
        GroupSaveResult reboot = await VerifyWithReconnectAsync(operation,
            () => operation.VerifyPersistedAfterSaveReboot(plan, new GroupSaveVerificationAttestation(true), save1.SaveReceipt),
            afterWhat: "Save#1 reboot");
        ShowResult(operation, reboot);
        if (!reboot.Completed)
            return 1;
        PrintActualDiff(plan, "after Save#1 reboot verification");

        if (!await ReconnectAsync(operation, afterWhat: "full power-off/on after Save#1 reboot verification", fullPowerCycle: true))
            return 2;
        GroupSaveResult power = await VerifyWithReconnectAsync(operation,
            () => operation.VerifyPersistedAfterPowerCycle(plan, new GroupSaveVerificationAttestation(true), reboot.PersistedReceipt),
            afterWhat: "full power cycle");
        ShowResult(operation, power);
        if (!power.Completed)
            return 1;

        if (!AskApproval("restore", plan.RestoreApprovalHash))
            return 2;
        GroupSaveResult restore = operation.RestoreGroup(plan, new GroupSaveApproval(plan.RestoreApprovalHash, true), power.PersistedReceipt);
        ShowResult(operation, restore);
        if (!restore.Completed)
            return 1;
        PrintActualDiff(plan, "after restore");

        if (!AskApproval("Save#2", plan.Save2ApprovalHash))
            return 2;
        GroupSaveResult save2 = operation.SendSave2(plan, new GroupSaveApproval(plan.Save2ApprovalHash, true), restore.RestoreReceipt);
        ShowResult(operation, save2);
        if (!save2.Completed)
            return 1;

        if (!await ReconnectAsync(operation, afterWhat: "Save#2 reboot", fullPowerCycle: false))
            return 1;
        GroupSaveResult finalReboot = await VerifyWithReconnectAsync(operation,
            () => operation.VerifyFinalAfterSaveReboot(plan, new GroupSaveVerificationAttestation(true), save2.SaveReceipt),
            afterWhat: "Save#2 reboot");
        ShowResult(operation, finalReboot);
        if (!finalReboot.Completed)
            return 1;

        if (!await ReconnectAsync(operation, afterWhat: "full power-off/on after Save#2 reboot verification", fullPowerCycle: true))
            return 2;
        GroupSaveResult final = await VerifyWithReconnectAsync(operation,
            () => operation.VerifyFinalAfterPowerCycle(plan, new GroupSaveVerificationAttestation(true), finalReboot.PersistedReceipt),
            afterWhat: "final full power cycle");
        ShowResult(operation, final);
        if (!final.Completed)
            return 1;

        _prompts.Show("E8.5.3 group Save cycle completed; final snapshot equals baseline.");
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

    /// <summary>Owner-confirmed reconnect: dispose the old channel first (releasing
    /// the device claim), reopen through the factory, attach the new instance.
    /// Returns false on refusal/failure; the caller stops the session.</summary>
    private async Task<bool> ReconnectAsync(GroupSaveOperation operation, string afterWhat, bool fullPowerCycle)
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

    private async Task<bool> ReopenAndAttachAsync(GroupSaveOperation operation)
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

    /// <summary>Verification with owner-driven reconnect retries only while the
    /// operation reports its stage unchanged (channel unavailable). A terminal
    /// stop or any completed=false deviation ends the session via the caller.</summary>
    private async Task<GroupSaveResult> VerifyWithReconnectAsync(
        GroupSaveOperation operation, Func<GroupSaveResult> verify, string afterWhat)
    {
        GroupSaveResult result = verify();
        for (int attempt = 0; attempt < MaxReconnectVerifyAttempts
            && !result.Completed
            && operation.CurrentStage != GroupSaveStage.Stopped; attempt++)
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

    private void PrintPlan(GroupSavePlan plan)
    {
        _prompts.Show($"E8.5.3 group Save plan {GroupSavePlan.PlanWaveId} tuple={plan.Tuple} license={(plan.IsRegistered ? "PRO" : "Light")}");
        _prompts.Show($"  device fingerprints serial~{plan.DeviceSerialFingerprint} device~{plan.DeviceIdFingerprint} generation={plan.PreviewGeneration}");
        _prompts.Show($"  safety attestations: [{string.Join(", ", plan.SafetyAttestations)}]");
        _prompts.Show("  expected diff (baseline -> test), write order (PowerLimit first, restored last):");
        foreach (WavePlannedTransition t in plan.Transitions)
            _prompts.Show($"    {t.Field}[{t.Index}] {t.From}->{t.To}");
        _prompts.Show($"  plan approvalHash={plan.ApprovalHash}");
        _prompts.Show($"  stage hashes: write={plan.ApprovalHash} Save#1={plan.Save1ApprovalHash} restore={plan.RestoreApprovalHash} Save#2={plan.Save2ApprovalHash}");
        _prompts.Show("  stage: Previewed");
    }

    private void PrintActualDiff(GroupSavePlan plan, string label)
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

    private void ShowResult(GroupSaveOperation operation, GroupSaveResult result)
    {
        _prompts.Show(result.ReportText);
        _prompts.Show($"  result stage: {result.Stage}; completed: {result.Completed}; operation stage: {operation.CurrentStage}");
    }
}
