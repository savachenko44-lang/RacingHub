using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using FFBeast.Core.Transport;

namespace FFBeast.Core.Tests;

/// <summary>
/// E8.5.3 deferred-resume tests (fix1): WAL journal intent-before-send,
/// uncertain-outcome entries without resends, both restore read-back classes,
/// cross-session journal entries, corrupt-journal refusal, marker lifecycle
/// through the driver. Isolated temp files only; no hardware.
/// </summary>
[Collection("ProcessWideState")]
public sealed class DeferredResumeOperationTests
{
    public DeferredResumeOperationTests() => ProcessWriteLockout.ResetForTests();

    private static readonly FirmwareVersion V2611 = new(1, 26, 1, 1);

    private static GroupSaveApproval Approve(string hash) => new(hash, true);

    private static GroupSaveVerificationAttestation Attest() => new(true);

    private sealed class MemoryJournalStore : IDeferredTrialJournalStore
    {
        public List<DeferredTrialJournalEntry> Entries { get; } = [];
        public Action<DeferredTrialJournalEntry>? OnAppend { get; set; }

        public IReadOnlyList<DeferredTrialJournalEntry> LoadAll() => [.. Entries];

        public void Append(DeferredTrialJournalEntry entry)
        {
            Entries.Add(entry);
            OnAppend?.Invoke(entry);
        }
    }

    private static DeferredTrialMarker MakeMarker(DeferredApplyOperationTests.DeferredFakeChannel origin)
    {
        var originOp = new DeferredApplyOperation(origin, new FirmwareCompatibility());
        DeferredApplyPlan plan = originOp.Preview(
            DeferredScenario.ForceEnabled,
            DeferredApplyOperation.RequiredSafetyAttestationsFor(DeferredScenario.ForceEnabled));
        return DeferredTrialMarker.FromPlan(plan);
    }

    private static DeferredApplyOperationTests.DeferredFakeChannel AppliedChannel()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel
        {
            ForceVisible = 0,
            ForceFlash = 0,
        };
        return channel;
    }

    private static DeferredResumeOperation ResumeOp(
        DeferredApplyOperationTests.DeferredFakeChannel channel, DeferredTrialMarker marker, MemoryJournalStore journal)
        => new(channel, new FirmwareCompatibility(), marker, journal);

    private static DeferredTrialJournalEntry Entry(long seq, string kind, string planHash, string? generation = null, string detail = "")
        => new(seq, kind, planHash, generation ?? Guid.NewGuid().ToString(), detail, DateTime.UtcNow.ToString("O"));

    [Fact]
    public void ResumeFromAppliedPreRestore_DeferredRestore_Save2FinalBaseline()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel();
        DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
        var journal = new MemoryJournalStore();
        int sentAtIntentRestore = -1;
        journal.OnAppend = e =>
        {
            if (e.Kind == "INTENT_RESTORE")
                sentAtIntentRestore = channel.SentReports.Count;
        };
        DeferredResumeOperation op = ResumeOp(channel, marker, journal);

        DeferredResumeResult validation = op.ValidateEntry();
        Assert.True(validation.Completed, validation.Detail);
        Assert.Equal("AppliedPreRestore", validation.EntryKind);
        DeferredResumePlan plan = validation.Plan!;

        DeferredResumeResult wrong = op.RestoreDeferredResume(plan, Approve("00"));
        Assert.False(wrong.Completed);
        Assert.Empty(channel.SentReports);

        DeferredResumeResult restore = op.RestoreDeferredResume(plan, Approve(plan.RestoreApprovalHash));
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal(SettingsWriteOutcome.DeferredNotApplied, Assert.Single(restore.WriteResults).Outcome);
        Assert.Equal("deferred", restore.WriteReceipt!.ReadbackClass);
        Assert.Equal(0, sentAtIntentRestore); // INTENT flushed before the packet
        Assert.Single(channel.SentReports);
        Assert.Equal(0, channel.ForceVisible); // deferred: still applied value visible

        DeferredResumeResult save2Wrong = op.SendSave2Resume(plan, Approve(plan.RestoreApprovalHash), restore.WriteReceipt);
        Assert.False(save2Wrong.Completed);
        Assert.Equal("owner-approval", save2Wrong.Stage);
        Assert.Equal(0, channel.SaveSendCount);

        DeferredResumeResult save2 = op.SendSave2Resume(plan, Approve(plan.Save2ApprovalHash), restore.WriteReceipt);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Equal(1, channel.SaveSendCount);
        Assert.Equal(1, channel.ForceVisible);

        channel.ReconnectAsNewGeneration();
        DeferredResumeResult boot = op.VerifyBootResume(plan, Attest(), save2.SaveReceipt);
        Assert.True(boot.Completed, boot.Detail);

        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredResumeResult final = op.VerifyPowerResume(plan, Attest(), boot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.Equal(DeferredResumeStage.Completed, op.CurrentStage);

        string[] kinds = [.. journal.Entries.Select(e => e.Kind)];
        Assert.True(Array.IndexOf(kinds, "INTENT_RESTORE") < Array.IndexOf(kinds, "RESULT_RESTORE"));
        Assert.True(Array.IndexOf(kinds, "INTENT_SAVE2") < Array.IndexOf(kinds, "RESULT_SAVE2"));
        Assert.Equal("COMPLETED", kinds[^1]);
        Assert.All(journal.Entries, e => Assert.Equal(marker.PlanHash, e.PlanHash));
    }

    [Fact]
    public void ResumeFromRestoreDeferredJournalEntry_SkipsRestoreSave2Completes()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel();
        channel.SeedStaged(FieldId.ForceEnabled, 0, 1); // restore packet staged by the crashed session
        DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
        var journal = new MemoryJournalStore();
        string restoreGen = Guid.NewGuid().ToString();
        journal.Append(Entry(1, "ENTRY_VALIDATED", marker.PlanHash, detail: "entry=AppliedPreRestore"));
        journal.Append(Entry(2, "INTENT_RESTORE", marker.PlanHash, restoreGen, "transition=ForceEnabled[0] 0->1 via deferred-entry"));
        journal.Append(Entry(3, "RESULT_RESTORE", marker.PlanHash, restoreGen, "class=deferred"));

        DeferredResumeOperation op = ResumeOp(channel, marker, journal);
        DeferredResumeResult validation = op.ValidateEntry();
        Assert.True(validation.Completed, validation.Detail);
        Assert.Equal("RestoreDeferred", validation.EntryKind);
        Assert.Equal(DeferredResumeStage.RestoredAwaitingSave2, op.CurrentStage);

        DeferredResumeResult save2 = op.SendSave2Resume(validation.Plan!, Approve(validation.Plan!.Save2ApprovalHash), null);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Empty(channel.SentReports); // restore NOT resent
        Assert.Equal(1, channel.SaveSendCount);
        Assert.Equal(1, channel.ForceVisible);
    }

    [Fact]
    public void ResumeFromRestoreAppliedJournalEntry_BaselineSave2Completes()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel(); // visible baseline Force=1, flash=1
        DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
        var journal = new MemoryJournalStore();
        string restoreGen = Guid.NewGuid().ToString();
        journal.Append(Entry(1, "ENTRY_VALIDATED", marker.PlanHash, detail: "entry=AppliedPreRestore"));
        journal.Append(Entry(2, "INTENT_RESTORE", marker.PlanHash, restoreGen, "transition=ForceEnabled[0] 0->1 via deferred-entry"));
        journal.Append(Entry(3, "RESULT_RESTORE", marker.PlanHash, restoreGen, "class=applied"));

        DeferredResumeOperation op = ResumeOp(channel, marker, journal);
        DeferredResumeResult validation = op.ValidateEntry();
        Assert.True(validation.Completed, validation.Detail);
        Assert.Equal("RestoreAppliedImmediate", validation.EntryKind);

        DeferredResumeResult save2 = op.SendSave2Resume(validation.Plan!, Approve(validation.Plan!.Save2ApprovalHash), null);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Empty(channel.SentReports);
        Assert.Equal(1, channel.SaveSendCount);

        channel.ReconnectAsNewGeneration();
        DeferredResumeResult boot = op.VerifyBootResume(validation.Plan!, Attest(), save2.SaveReceipt);
        Assert.True(boot.Completed, boot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredResumeResult final = op.VerifyPowerResume(validation.Plan!, Attest(), boot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
    }

    [Fact]
    public void UncertainRestoreIntent_NoResendTerminal()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel();
        DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
        var journal = new MemoryJournalStore();
        journal.Append(Entry(1, "ENTRY_VALIDATED", marker.PlanHash, detail: "entry=AppliedPreRestore"));
        journal.Append(Entry(2, "INTENT_RESTORE", marker.PlanHash, Guid.NewGuid().ToString(), "transition=ForceEnabled[0] 0->1 via deferred-entry"));

        DeferredResumeOperation op = ResumeOp(channel, marker, journal);
        DeferredResumeResult validation = op.ValidateEntry();

        Assert.False(validation.Completed);
        Assert.Equal("uncertain-restore", validation.Stage);
        Assert.Equal(DeferredResumeStage.Stopped, op.CurrentStage);
        Assert.Empty(channel.SentReports);
        Assert.Equal(0, channel.SaveSendCount);
    }

    [Fact]
    public void UncertainSave2Baseline_CompletesWithoutNewSave()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel(); // baseline Force=1 visible+flash
        DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
        var journal = new MemoryJournalStore();
        string restoreGen = Guid.NewGuid().ToString();
        journal.Append(Entry(1, "ENTRY_VALIDATED", marker.PlanHash, detail: "entry=AppliedPreRestore"));
        journal.Append(Entry(2, "INTENT_RESTORE", marker.PlanHash, restoreGen, "transition=ForceEnabled[0] 0->1 via deferred-entry"));
        journal.Append(Entry(3, "RESULT_RESTORE", marker.PlanHash, restoreGen, "class=applied"));
        journal.Append(Entry(4, "INTENT_SAVE2", marker.PlanHash, restoreGen, "transition=ForceEnabled[0] ->1 class=applied"));

        DeferredResumeOperation op = ResumeOp(channel, marker, journal);
        DeferredResumeResult validation = op.ValidateEntry();
        Assert.True(validation.Completed, validation.Detail);
        Assert.Equal("UncertainSave2Baseline", validation.EntryKind);

        channel.ReconnectAsNewGeneration();
        DeferredResumeResult boot = op.VerifyBootResume(validation.Plan!, Attest(), null);
        Assert.True(boot.Completed, boot.Detail);
        Assert.Contains(journal.Entries, e => e.Kind == "RESULT_SAVE2_UNCERTAIN_CLASSIFIED");

        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredResumeResult final = op.VerifyPowerResume(validation.Plan!, Attest(), boot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.Equal(DeferredResumeStage.Completed, op.CurrentStage);
        Assert.Equal(0, channel.SaveSendCount); // no new Save sent in this session
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void UncertainSave2AppliedSnapshot_RefusedNoSave()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel(); // Force=0 applied snapshot
        DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
        var journal = new MemoryJournalStore();
        string restoreGen = Guid.NewGuid().ToString();
        journal.Append(Entry(1, "ENTRY_VALIDATED", marker.PlanHash, detail: "entry=AppliedPreRestore"));
        journal.Append(Entry(2, "INTENT_RESTORE", marker.PlanHash, restoreGen, "class=deferred placeholder"));
        journal.Entries.RemoveAt(1);
        journal.Append(Entry(2, "INTENT_RESTORE", marker.PlanHash, restoreGen, "transition=ForceEnabled[0] 0->1 via deferred-entry"));
        journal.Append(Entry(3, "RESULT_RESTORE", marker.PlanHash, restoreGen, "class=deferred"));
        journal.Append(Entry(4, "INTENT_SAVE2", marker.PlanHash, restoreGen, "transition=ForceEnabled[0] ->1 class=deferred"));

        DeferredResumeOperation op = ResumeOp(channel, marker, journal);
        DeferredResumeResult validation = op.ValidateEntry();

        Assert.False(validation.Completed);
        Assert.Equal("uncertain-save2", validation.Stage);
        Assert.Equal(DeferredResumeStage.Stopped, op.CurrentStage);
        Assert.Equal(0, channel.SaveSendCount);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void BaselineSnapshotWithoutJournal_Refused()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel(); // Force=1 baseline, journal empty
        DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
        DeferredResumeOperation op = ResumeOp(channel, marker, new MemoryJournalStore());

        DeferredResumeResult validation = op.ValidateEntry();

        Assert.False(validation.Completed);
        Assert.Equal(DeferredResumeStage.Stopped, op.CurrentStage);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void CorruptJournalFile_RefusedWithoutCommands()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-journal-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            string journalPath = Path.Combine(dir, "journal.jsonl");
            File.WriteAllText(journalPath, "not-json{{{\n");
            DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel();
            DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
            var op = new DeferredResumeOperation(
                channel, new FirmwareCompatibility(), marker, new FileDeferredTrialJournalStore(journalPath));

            DeferredResumeResult validation = op.ValidateEntry();

            Assert.False(validation.Completed);
            Assert.Equal("journal-corrupt", validation.Stage);
            Assert.Empty(channel.SentReports);
            Assert.Equal(0, channel.SaveSendCount);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task DriverResume_FullFake_RemovesMarkerOnlyOnCompleted()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-resume-" + Guid.NewGuid().ToString("N"));
        try
        {
            string markerPath = Path.Combine(dir, "marker.json");
            var markerStore = new FileDeferredTrialMarkerStore(markerPath);
            DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
            Assert.True(markerStore.TryCreate(marker));

            DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel();
            var prompts = new DeferredApplyOperationTests.FakeDeferredPrompts(channel);
            var journal = new MemoryJournalStore();
            var driver = new DeferredResumeSessionDriver(
                channel, new FirmwareCompatibility(),
                () =>
                {
                    channel.ReconnectAsNewGeneration();
                    return Task.FromResult<IFFBeastChannel>(channel);
                },
                prompts, markerStore, journal);

            int exit = await driver.RunAsync();

            Assert.Equal(0, exit);
            Assert.Null(markerStore.Load());
            Assert.Equal(1, channel.SaveSendCount);
            Assert.Equal(1, channel.ForceVisible);
            string[] kinds = [.. journal.Entries.Select(e => e.Kind)];
            Assert.True(Array.IndexOf(kinds, "INTENT_RESTORE") < Array.IndexOf(kinds, "RESULT_RESTORE"));
            Assert.True(Array.IndexOf(kinds, "INTENT_SAVE2") < Array.IndexOf(kinds, "RESULT_SAVE2"));
            Assert.Equal("COMPLETED", kinds[^1]);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Journal_Save2IntentWithoutRestoreResult_CorruptRefusedNoCommands()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel();
        DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
        var journal = new MemoryJournalStore();
        journal.Append(Entry(1, "ENTRY_VALIDATED", marker.PlanHash, detail: "entry=Save2Sent"));
        journal.Append(Entry(2, "INTENT_SAVE2", marker.PlanHash, Guid.NewGuid().ToString(), "transition=ForceEnabled[0] ->1 class=applied"));

        DeferredResumeResult validation = ResumeOp(channel, marker, journal).ValidateEntry();

        Assert.False(validation.Completed);
        Assert.Equal("journal-corrupt", validation.Stage);
        Assert.Empty(channel.SentReports);
        Assert.Equal(0, channel.SaveSendCount);
    }

    [Fact]
    public void Journal_IntentRestoreDetailMismatch_CorruptRefused()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel();
        DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
        var journal = new MemoryJournalStore();
        journal.Append(Entry(1, "ENTRY_VALIDATED", marker.PlanHash, detail: "entry=AppliedPreRestore"));
        journal.Append(Entry(2, "INTENT_RESTORE", marker.PlanHash, Guid.NewGuid().ToString(), "transition=ForceEnabled[0] 9->9 via deferred-entry"));

        DeferredResumeResult validation = ResumeOp(channel, marker, journal).ValidateEntry();

        Assert.False(validation.Completed);
        Assert.Equal("journal-corrupt", validation.Stage);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void Journal_WrongPlanHash_CorruptRefused()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel();
        DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
        var journal = new MemoryJournalStore();
        journal.Append(Entry(1, "ENTRY_VALIDATED", "other-plan-hash", detail: "entry=AppliedPreRestore"));

        DeferredResumeResult validation = ResumeOp(channel, marker, journal).ValidateEntry();

        Assert.False(validation.Completed);
        Assert.Equal("journal-corrupt", validation.Stage);
        Assert.Empty(channel.SentReports);
    }

    [Fact]
    public void JournalBoundSave_MismatchedIntentAndClassShapeDenied()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel();
        DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
        var originOp = new DeferredApplyOperation(channel, new FirmwareCompatibility());
        // origin channel is in applied state; build baseline snapshot from marker instead.
        SettingsSnapshot baseline = marker.ToBaselineSnapshot();
        var journalEntry = new DeferredTrialJournalEntry(
            3, "RESULT_RESTORE", marker.PlanHash, Guid.NewGuid().ToString(), "class=deferred", DateTime.UtcNow.ToString("O"));
        var session = new SettingsSaveSession(channel);
        _ = originOp;

        SaveResult wrongIntent = session.SendSaveAfterVerifyDeferredJournal(
            baseline,
            [new ExpectedPersistedValue(FieldId.ForceEnabled, 0, 0)],
            [new ExpectedPersistedValue(FieldId.PinMode, 2, 1)],
            journalEntry, marker.PlanHash, FieldId.ForceEnabled, 0, 1, "deferred");
        Assert.Equal(SaveOutcome.Denied, wrongIntent.Outcome);

        SaveResult wrongShape = session.SendSaveAfterVerifyDeferredJournal(
            baseline,
            [],
            [new ExpectedPersistedValue(FieldId.ForceEnabled, 0, 1)],
            journalEntry, marker.PlanHash, FieldId.ForceEnabled, 0, 1, "deferred");
        Assert.Equal(SaveOutcome.Denied, wrongShape.Outcome);
        Assert.Equal(0, channel.SaveSendCount);

        SaveResult bound = session.SendSaveAfterVerifyDeferredJournal(
            baseline,
            [new ExpectedPersistedValue(FieldId.ForceEnabled, 0, 0)],
            [new ExpectedPersistedValue(FieldId.ForceEnabled, 0, 1)],
            journalEntry, marker.PlanHash, FieldId.ForceEnabled, 0, 1, "deferred");
        Assert.Equal(SaveOutcome.SaveSent, bound.Outcome);
        Assert.Equal(1, channel.SaveSendCount);
    }

    [Fact]
    public void ResumeSameSession_ImmediateRestoreClass_Save2Completes()
    {
        DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel();
        DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
        var journal = new MemoryJournalStore();
        DeferredResumeOperation op = ResumeOp(channel, marker, journal);
        DeferredResumeResult validation = op.ValidateEntry();
        Assert.True(validation.Completed, validation.Detail);

        channel.Behavior = DeferredApplyOperationTests.DeferredFakeChannel.WriteBehavior.Immediate;
        DeferredResumeResult restore = op.RestoreDeferredResume(validation.Plan!, Approve(validation.Plan!.RestoreApprovalHash));
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal("applied", restore.WriteReceipt!.ReadbackClass);

        DeferredResumeResult save2 = op.SendSave2Resume(validation.Plan!, Approve(validation.Plan!.Save2ApprovalHash), restore.WriteReceipt);
        Assert.True(save2.Completed, save2.Detail);
        channel.ReconnectAsNewGeneration();
        DeferredResumeResult boot = op.VerifyBootResume(validation.Plan!, Attest(), save2.SaveReceipt);
        Assert.True(boot.Completed, boot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredResumeResult final = op.VerifyPowerResume(validation.Plan!, Attest(), boot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.Equal(DeferredResumeStage.Completed, op.CurrentStage);
    }

    // E2 review M2: an interrupted PIN8 bench trial must be resumable — the
    // resume whitelist accepts the PinModeBrakingPwm marker scenario.
    [Fact]
    public void ResumeWhitelist_AcceptsPinModeBrakingPwmMarker()
    {
        var origin = new DeferredApplyOperationTests.DeferredFakeChannel();
        var originOp = new DeferredApplyOperation(origin, new FirmwareCompatibility());
        DeferredApplyPlan plan = originOp.Preview(
            DeferredScenario.PinModeBrakingPwm,
            DeferredApplyOperation.RequiredSafetyAttestationsFor(DeferredScenario.PinModeBrakingPwm));
        DeferredTrialMarker marker = DeferredTrialMarker.FromPlan(plan);
        Assert.Equal(nameof(DeferredScenario.PinModeBrakingPwm), marker.Scenario);

        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        var op = new DeferredResumeOperation(channel, new FirmwareCompatibility(), marker, new MemoryJournalStore());
        Assert.NotNull(op);
    }

    [Fact]
    public void TornJournalTail_RefusedAndFileUnchanged()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-journal-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            string journalPath = Path.Combine(dir, "journal.jsonl");
            DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel();
            DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
            var store = new FileDeferredTrialJournalStore(journalPath);
            store.Append(Entry(1, "ENTRY_VALIDATED", marker.PlanHash, detail: "entry=AppliedPreRestore"));
            File.AppendAllText(journalPath, "{\"Seq\":2,\"Kind\":\"INTENT_RESTORE\",\"PlanHash\":\"3768"); // torn tail
            string before = File.ReadAllText(journalPath);

            var op = new DeferredResumeOperation(channel, new FirmwareCompatibility(), marker, store);
            DeferredResumeResult validation = op.ValidateEntry();

            Assert.False(validation.Completed);
            Assert.Equal("journal-corrupt", validation.Stage);
            Assert.Equal(before, File.ReadAllText(journalPath)); // not auto-repaired
            Assert.Empty(channel.SentReports);
            Assert.Equal(0, channel.SaveSendCount);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task DriverResume_InterprocessLockHeld_RefusedBeforeCommands()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-lock-" + Guid.NewGuid().ToString("N"));
        try
        {
            string lockPath = Path.Combine(dir, "resume.lock");
            DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
            DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel();
            Assert.True(DeferredTrialInterprocessLock.TryAcquire(lockPath, out DeferredTrialInterprocessLock? held));
            using (held)
            {
                var driver = new DeferredResumeSessionDriver(
                    channel, new FirmwareCompatibility(),
                    () => Task.FromResult<IFFBeastChannel>(channel),
                    new DeferredApplyOperationTests.FakeDeferredPrompts(channel),
                    new MemoryMarkerStore(marker), new MemoryJournalStore(),
                    interprocessLockPath: lockPath);
                int exit = await driver.RunAsync();
                Assert.Equal(1, exit);
            }

            Assert.Empty(channel.SentReports);
            Assert.Equal(0, channel.SaveSendCount);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PerPlanJournalPath_DistinctByPlanHash()
    {
        string a = FileDeferredTrialJournalStore.PathForPlan("C:\\marker\\e853-deferred-marker.json", "aaa111");
        string b = FileDeferredTrialJournalStore.PathForPlan("C:\\marker\\e853-deferred-marker.json", "bbb222");
        Assert.NotEqual(a, b);
        Assert.EndsWith("aaa111.jsonl", a);
        Assert.EndsWith("bbb222.jsonl", b);
    }

    private sealed class MemoryMarkerStore(DeferredTrialMarker marker) : IDeferredTrialMarkerStore
    {
        public DeferredTrialMarker? Load() => marker;

        public bool TryCreate(DeferredTrialMarker candidate) => false;

        public bool Remove(string planHash) => false;
    }

    [Fact]
    public void ResumePinReset_FromAppliedPreRestore_DeferredRestoreCompletes()
    {
        var origin = new DeferredApplyOperationTests.DeferredFakeChannel();
        var originOp = new DeferredApplyOperation(origin, new FirmwareCompatibility());
        DeferredApplyPlan pinPlan = originOp.Preview(
            DeferredScenario.PinModeResetCenter,
            DeferredApplyOperation.RequiredSafetyAttestationsFor(DeferredScenario.PinModeResetCenter));
        DeferredTrialMarker marker = DeferredTrialMarker.FromPlan(pinPlan);

        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        channel.PinFlash[2] = 7;
        channel.PinVisible[2] = 7;
        var journal = new MemoryJournalStore();
        DeferredResumeOperation op = ResumeOp(channel, marker, journal);

        DeferredResumeResult validation = op.ValidateEntry();
        Assert.True(validation.Completed, validation.Detail);
        Assert.Equal("AppliedPreRestore", validation.EntryKind);

        DeferredResumeResult restore = op.RestoreDeferredResume(validation.Plan!, Approve(validation.Plan!.RestoreApprovalHash));
        Assert.True(restore.Completed, restore.Detail);
        Assert.Equal("deferred", restore.WriteReceipt!.ReadbackClass);
        Assert.Equal(7, channel.PinVisible[2]);

        DeferredResumeResult save2 = op.SendSave2Resume(validation.Plan!, Approve(validation.Plan!.Save2ApprovalHash), restore.WriteReceipt);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Equal(0, channel.PinVisible[2]);

        channel.ReconnectAsNewGeneration();
        DeferredResumeResult boot = op.VerifyBootResume(validation.Plan!, Attest(), save2.SaveReceipt);
        Assert.True(boot.Completed, boot.Detail);
        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredResumeResult final = op.VerifyPowerResume(validation.Plan!, Attest(), boot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.All(channel.PinVisible, v => Assert.Equal(0, v));
    }

    [Fact]
    public void ResumePinGeneric_FromRestoreDeferredJournalEntry_SkipsRestore()
    {
        var origin = new DeferredApplyOperationTests.DeferredFakeChannel();
        var originOp = new DeferredApplyOperation(origin, new FirmwareCompatibility());
        DeferredApplyPlan pinPlan = originOp.Preview(
            DeferredScenario.PinMode,
            DeferredApplyOperation.RequiredSafetyAttestationsFor(DeferredScenario.PinMode));
        DeferredTrialMarker marker = DeferredTrialMarker.FromPlan(pinPlan);

        var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
        channel.PinVisible[2] = 1;
        channel.PinFlash[2] = 1;
        channel.SeedStaged(FieldId.PinMode, 2, 0);
        var journal = new MemoryJournalStore();
        string restoreGen = Guid.NewGuid().ToString();
        journal.Append(Entry(1, "ENTRY_VALIDATED", marker.PlanHash, detail: "entry=AppliedPreRestore"));
        journal.Append(Entry(2, "INTENT_RESTORE", marker.PlanHash, restoreGen, "transition=PinMode[2] 1->0 via deferred-entry"));
        journal.Append(Entry(3, "RESULT_RESTORE", marker.PlanHash, restoreGen, "class=deferred"));

        DeferredResumeOperation op = ResumeOp(channel, marker, journal);
        DeferredResumeResult validation = op.ValidateEntry();
        Assert.True(validation.Completed, validation.Detail);
        Assert.Equal("RestoreDeferred", validation.EntryKind);

        DeferredResumeResult save2 = op.SendSave2Resume(validation.Plan!, Approve(validation.Plan!.Save2ApprovalHash), null);
        Assert.True(save2.Completed, save2.Detail);
        Assert.Empty(channel.SentReports);
        Assert.Equal(0, channel.PinVisible[2]);
    }

    [Fact]
    public void ResumeFromSave2SentJournalEntry_BootAndPowerVerifyComplete()
    {
        var channel = new DeferredApplyOperationTests.DeferredFakeChannel(); // baseline Force=1 visible+flash
        DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
        var journal = new MemoryJournalStore();
        string restoreGen = Guid.NewGuid().ToString();
        journal.Append(Entry(1, "ENTRY_VALIDATED", marker.PlanHash, detail: "entry=AppliedPreRestore"));
        journal.Append(Entry(2, "INTENT_RESTORE", marker.PlanHash, restoreGen, "transition=ForceEnabled[0] 0->1 via deferred-entry"));
        journal.Append(Entry(3, "RESULT_RESTORE", marker.PlanHash, restoreGen, "class=applied"));
        journal.Append(Entry(4, "INTENT_SAVE2", marker.PlanHash, restoreGen, "transition=ForceEnabled[0] ->1 class=applied"));
        journal.Append(Entry(5, "RESULT_SAVE2", marker.PlanHash, restoreGen, "outcome=SaveSent"));

        DeferredResumeOperation op = ResumeOp(channel, marker, journal);
        DeferredResumeResult validation = op.ValidateEntry();
        Assert.True(validation.Completed, validation.Detail);
        Assert.Equal("Save2Sent", validation.EntryKind);
        Assert.Equal(DeferredResumeStage.Save2SentAwaitingBootVerify, op.CurrentStage);

        channel.ReconnectAsNewGeneration();
        DeferredResumeResult boot = op.VerifyBootResume(validation.Plan!, Attest(), null);
        Assert.True(boot.Completed, boot.Detail);

        channel.PowerCycle();
        channel.ReconnectAsNewGeneration();
        DeferredResumeResult final = op.VerifyPowerResume(validation.Plan!, Attest(), boot.PersistedReceipt);
        Assert.True(final.Completed, final.Detail);
        Assert.Equal(DeferredResumeStage.Completed, op.CurrentStage);
        Assert.Empty(channel.SentReports);
        Assert.Equal(0, channel.SaveSendCount);
    }

    [Fact]
    public async Task DriverResume_ReopenWaitsForPhysicalCloseBeforeFactory()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-resume-" + Guid.NewGuid().ToString("N"));
        try
        {
            string markerPath = Path.Combine(dir, "marker.json");
            var markerStore = new FileDeferredTrialMarkerStore(markerPath);
            DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
            Assert.True(markerStore.TryCreate(marker));

            DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel();
            Task closeDelay = Task.Delay(600, TestContext.Current.CancellationToken);
            channel.PhysicalCloseCompletionOverride = closeDelay;
            bool factorySawCloseCompleted = false;
            var prompts = new DeferredApplyOperationTests.FakeDeferredPrompts(channel);
            var driver = new DeferredResumeSessionDriver(
                channel, new FirmwareCompatibility(),
                () =>
                {
                    factorySawCloseCompleted = closeDelay.IsCompleted;
                    channel.ReconnectAsNewGeneration();
                    return Task.FromResult<IFFBeastChannel>(channel);
                },
                prompts, markerStore, new MemoryJournalStore());

            int exit = await driver.RunAsync();

            Assert.Equal(0, exit);
            Assert.True(factorySawCloseCompleted);
            Assert.Null(markerStore.Load());
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task DriverResume_ReopenUnconfirmedRelease_StopsAndLatchesLockout()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-resume-" + Guid.NewGuid().ToString("N"));
        try
        {
            string markerPath = Path.Combine(dir, "marker.json");
            var markerStore = new FileDeferredTrialMarkerStore(markerPath);
            DeferredTrialMarker marker = MakeMarker(new DeferredApplyOperationTests.DeferredFakeChannel());
            Assert.True(markerStore.TryCreate(marker));

            DeferredApplyOperationTests.DeferredFakeChannel channel = AppliedChannel();
            channel.PhysicalCloseCompletionOverride = Task.FromException(new IOException("simulated unconfirmed release"));
            bool factoryCalled = false;
            var prompts = new DeferredApplyOperationTests.FakeDeferredPrompts(channel);
            var driver = new DeferredResumeSessionDriver(
                channel, new FirmwareCompatibility(),
                () =>
                {
                    factoryCalled = true;
                    channel.ReconnectAsNewGeneration();
                    return Task.FromResult<IFFBeastChannel>(channel);
                },
                prompts, markerStore, new MemoryJournalStore());

            int exit = await driver.RunAsync();

            Assert.NotEqual(0, exit);
            Assert.False(factoryCalled);
            Assert.True(ProcessWriteLockout.IsLatched);
            Assert.Equal(WriteLockoutReason.PhysicalReleaseUnconfirmed, ProcessWriteLockout.Reason);
            Assert.Contains(prompts.Lines, line => line.Contains("Physical release", StringComparison.Ordinal));
            Assert.NotNull(markerStore.Load());
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task DriverResume_NonForceMarkerRefusedNothingSent()
    {
        string dir = Path.Combine(Path.GetTempPath(), "e853-resume-" + Guid.NewGuid().ToString("N"));
        try
        {
            string markerPath = Path.Combine(dir, "marker.json");
            var markerStore = new FileDeferredTrialMarkerStore(markerPath);
            var origin = new DeferredApplyOperationTests.DeferredFakeChannel();
            var originOp = new DeferredApplyOperation(origin, new FirmwareCompatibility());
            DeferredApplyPlan pinPlan = originOp.Preview(
                DeferredScenario.PinMode,
                DeferredApplyOperation.RequiredSafetyAttestationsFor(DeferredScenario.PinMode));
            Assert.True(markerStore.TryCreate(DeferredTrialMarker.FromPlan(pinPlan)));

            var channel = new DeferredApplyOperationTests.DeferredFakeChannel();
            var driver = new DeferredResumeSessionDriver(
                channel, new FirmwareCompatibility(),
                () => Task.FromResult<IFFBeastChannel>(channel),
                new DeferredApplyOperationTests.FakeDeferredPrompts(channel),
                markerStore, new MemoryJournalStore());

            int exit = await driver.RunAsync();

            Assert.Equal(1, exit);
            Assert.Empty(channel.SentReports);
            Assert.Equal(0, channel.SaveSendCount);
            Assert.NotNull(markerStore.Load());
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
