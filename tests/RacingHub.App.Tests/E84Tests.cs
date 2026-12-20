using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Windows.Threading;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
using RacingHub.App;
using RacingHub.App.Localization;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Tests;

// E12.2: shares the process-wide UpdateCheckService.HandlerOverride seam with
// E12UpdateTests — must serialize with the other WpfSta collection tests.
[Collection("WpfSta")]
public sealed class E84Tests
{
    private static DiagnosticsViewModel CreateDiag()
    {
        var loc = new LocalizationService("en");
        return new DiagnosticsViewModel(loc);
    }

    private static SettingsSnapshot Snapshot(bool registered = true, FirmwareVersion? tuple = null)
    {
        var hardware = new HardwareSettings
        {
            EncoderCPR = 4096, IntegralGain = 100, ProportionalGain = 10, ForceEnabled = 1,
            DebugTorque = 0, AmplifierGain = 1, CalibrationMagnitude = 5, CalibrationSpeed = 100,
            PowerLimit = 50, BrakingLimit = 30, PositionSmoothing = 0, SpeedBufferSize = 2,
            EncoderDirection = 1, ForceDirection = 1, PolePairs = 15,
            Raw = new RawPayload64(new byte[64]),
        };
        var effect = new EffectSettings
        {
            MotionRange = 540, StaticDampeningStrength = 2, SoftStopDampeningStrength = 0,
            TotalEffectStrength = 100, IntegratedSpringStrength = 0, SoftStopRange = 10,
            SoftStopStrength = 100, DirectXConstantDirection = -1, DirectXSpringStrength = 0,
            DirectXConstantStrength = 100, DirectXPeriodicStrength = 30, DynamicDampeningStrength = 12,
            Raw = new RawPayload64(new byte[64]),
        };
        var gpio = new GpioSettings(0, new byte[10], new byte[32], 0, 0, 10, 2, new RawPayload64(new byte[64]));
        var adc = new AdcSettings(new ushort[3], new ushort[] { 32767, 32767, 32767 },
            new byte[3], new byte[3], new byte[] { 100, 100, 100 }, new byte[3], new RawPayload64(new byte[64]));
        return SettingsSnapshot.Capture(hardware, effect, gpio, adc, tuple ?? new FirmwareVersion(1, 26, 1, 1), registered);
    }

    [Fact]
    public void Journal_RotatesAt1000Entries()
    {
        var journal = new DiagnosticJournal();
        for (int i = 0; i < 1005; i++)
        {
            journal.Add(new DiagEntryViewModel("00:00:00", DiagLevel.Info, "Diag_MsgAppStarted"));
        }

        Assert.Equal(1000, journal.Entries.Count);
    }

    /// <summary>Fix2 regression: formatted entries must keep their arguments
    /// across a language switch (RefreshTexts used to reassign the raw
    /// template, turning "{0}: запрошено {2}…" into the visible journal text).</summary>
    [Fact]
    public void Journal_FormattedEntry_SurvivesLanguageSwitchAndCopy()
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService("en");
            var vm = new DiagnosticsViewModel(loc);
            var t = DateTimeOffset.Now;
            vm.AddFormattedEntry(DiagLevel.Info, "Diag_MsgWriteApplied", t, "TotalEffectStrength", "100", "42");
            vm.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgWriteRejected", t, "PolePairs", "15", "16", "ConfirmationDenied: test");

            var applied = vm.VisibleEntries.First(e => e.MessageKey == "Diag_MsgWriteApplied");
            var rejected = vm.VisibleEntries.First(e => e.MessageKey == "Diag_MsgWriteRejected");
            Assert.Contains("42", applied.Message);
            Assert.DoesNotContain("{0}", applied.Message);
            Assert.Contains("16", rejected.Message);
            Assert.DoesNotContain("{0}", rejected.Message);

            loc.SetLanguage("ru");
            vm.RefreshTexts();
            Assert.Contains("42", applied.Message);
            Assert.DoesNotContain("{0}", applied.Message);
            Assert.Contains("TotalEffectStrength", applied.Message);
            Assert.Contains("16", rejected.Message);
            Assert.DoesNotContain("{0}", rejected.Message);
            Assert.Contains("42", vm.BuildFullReport());
            Assert.DoesNotContain("{0}", vm.BuildFullReport());

            loc.SetLanguage("en");
            vm.RefreshTexts();
            Assert.Contains("42", applied.Message);
            Assert.DoesNotContain("{0}", applied.Message);
        });
    }

    [Fact]
    public void Diagnostics_FiltersAndClearKeepsCounters()
    {
        StaTestHost.Run(() =>
        {
            DiagnosticsViewModel vm = CreateDiag();
            var t = DateTimeOffset.Now;
            vm.AddEntry(DiagLevel.Info, "Diag_MsgAppStarted", t);
            vm.AddEntry(DiagLevel.Warn, "Diag_MsgDisconnected", t);
            vm.AddEntry(DiagLevel.Error, "Diag_MsgParseErrors", t);
            vm.RefreshCounters(null, 0);
            vm.PacketsReceivedText = "123";

            vm.SelectedFilter = "warn";
            Assert.Single(vm.VisibleEntries);
            Assert.Equal(DiagLevel.Warn, vm.VisibleEntries[0].Level);

            vm.SelectedFilter = "all";
            Assert.Equal(3, vm.VisibleEntries.Count);

            vm.ClearJournal();
            Assert.Empty(vm.VisibleEntries);
            Assert.Equal("123", vm.PacketsReceivedText); // counters are not reset by clearing the journal
        });
    }

    [Fact]
    public void Diagnostics_FullReportIgnoresFilter()
    {
        StaTestHost.Run(() =>
        {
            DiagnosticsViewModel vm = CreateDiag();
            var t = DateTimeOffset.Now;
            vm.AddEntry(DiagLevel.Info, "Diag_MsgAppStarted", t);
            vm.AddEntry(DiagLevel.Warn, "Diag_MsgDisconnected", t);
            vm.SelectedFilter = "info";
            Assert.Single(vm.VisibleEntries);

            string report = vm.BuildFullReport();

            Assert.Contains("Racing Hub started", report);
            Assert.Contains("Device disconnected", report);
        });
    }

    [Fact]
    public void Diagnostics_SnapshotTexts_FactualFirmwareOnly()
    {
        StaTestHost.Run(() =>
        {
            DiagnosticsViewModel vm = CreateDiag();
            vm.ApplySnapshot(Snapshot(registered: true));

            Assert.Equal("FFBeast Wheel", vm.DeviceNameText);
            Assert.Contains("PRO", vm.LicenseText);
            Assert.Equal("RC.26.1.1", vm.FirmwareText);
            // E12.3 (R3): no confirmed/not-confirmed compatibility status anywhere.
            string report = vm.BuildFullReport();
            Assert.Contains("RC.26.1.1", report);
            Assert.DoesNotContain("Confirmed", report);
            Assert.DoesNotContain("Not confirmed", report);
        });
    }

    [Fact]
    public void Diagnostics_ArbitraryTuple_ShowsFactualVersion_NoVersionWarning()
    {
        StaTestHost.Run(() =>
        {
            DiagnosticsViewModel vm = CreateDiag();
            vm.ApplySnapshot(Snapshot(registered: false, tuple: new FirmwareVersion(2, 30, 0, 0)));

            Assert.Contains("Light", vm.LicenseText);
            Assert.Equal("2/30.0.0", vm.FirmwareText);
            string report = vm.BuildFullReport();
            Assert.DoesNotContain("Confirmed", report);
            Assert.DoesNotContain("Not confirmed", report);

            vm.ApplySnapshot(null);
            Assert.Equal("—", vm.FirmwareText);
        });
    }

    [Fact]
    public void Diagnostics_Light2611_AndJournalFormattedEntry()
    {
        StaTestHost.Run(() =>
        {
            DiagnosticsViewModel vm = CreateDiag();
            vm.ApplySnapshot(Snapshot(registered: false));

            Assert.Contains("Light", vm.LicenseText);
            Assert.Equal("RC.26.1.1", vm.FirmwareText);

            vm.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgWriteNotApplied", DateTimeOffset.UnixEpoch, "CalibrationSpeed", 100, 50);
            Assert.Contains(vm.VisibleEntries, e => e.Message == "CalibrationSpeed: requested 50, controller did not apply the value (actual 100)");
        });
    }

    [Fact]
    public async Task UpdateCheck_Failure_NeverClaimsUpToDate()
    {
        // E12.2: the source is configured now; a failed check (here: HTTP 404
        // from the fake handler, i.e. no published release yet) must stay a
        // neutral failure and never fabricate an up-to-date status. No real
        // network is touched (handler seam).
        try
        {
            var handler = new FakeHttpHandler(System.Net.HttpStatusCode.NotFound, "{}");
            UpdateCheckService.HandlerOverride = handler;
            UpdateCheckResult result = await UpdateCheckService.CheckAsync(TestContext.Current.CancellationToken);
            Assert.Equal(UpdateCheckOutcome.Failed, result.Outcome);
            Assert.Null(result.LatestVersion);
            Assert.Equal(RepositoryInfo.LatestReleaseApiUrl, handler.LastRequestUri?.ToString());

            var loc = new LocalizationService("en");
            var about = new AboutViewModel(loc);
            await about.CheckUpdatesAsync();
            Assert.Equal("Update check failed", about.UpdateStatusText);
            Assert.False(about.IsCheckingUpdates);
        }
        finally
        {
            UpdateCheckService.HandlerOverride = null;
        }
        Assert.StartsWith("v", RacingHub.App.AppVersion.DisplayText);
        // SemVer single source (fix6-fix3): E12.5 in development = 0.4.0.
        Assert.Equal("0.4.0", RacingHub.App.AppVersion.Version);
        Assert.Equal("v0.4.0", RacingHub.App.AppVersion.DisplayText);

        // E8.6 PRO ranges/units: units live in the existing parameter labels
        // (no new elements next to editors); no duplication where labels or
        // values already carry them (SPI µs, axis (%) labels, samples/pairs words).
        var en = new LocalizationService("en");
        Assert.Contains("°", en["Page_Effects_MotionRange"]);
        Assert.Contains("°", en["Page_Effects_SoftStopRange"]);
        Assert.Contains("(%)", en["Page_Main_TotalFfb"]);
        Assert.Contains("(%)", en["Page_Eng_PositionSmoothing"]);
        Assert.Contains("(imp/rev)", en["Page_Eng_EncoderCpr"]);
        Assert.Contains("(counts)", en["Page_Periph_LowerDeadZone"]);
        Assert.Contains("(µs)", en["Page_Periph_SpiLatchDelay"]);
        Assert.Contains("(%)", en["Page_Periph_SmoothingPct"]); // pre-existing, not duplicated
        var ru = new LocalizationService("ru");
        Assert.Contains("°", ru["Page_Effects_MotionRange"]);
        Assert.Contains("(%)", ru["Page_Main_TotalFfb"]);
        Assert.Contains("(имп/об)", ru["Page_Eng_EncoderCpr"]);
        Assert.Contains("(отсч.)", ru["Page_Periph_LowerDeadZone"]);
        Assert.Contains("(мкс)", ru["Page_Periph_SpiLatchDelay"]);
    }

    [Fact]
    public void MainVm_DiagnosticsLogsAppStartAndSnapshot()
    {
        StaTestHost.Run(() =>
        {
            var loc = new LocalizationService("en");
            var vm = TestVms.Create(
                loc, "main", _ => { }, _ => { },
                session: null, motorMaxTorqueNm: 15.0, saveMotorTorque: _ => { });

            Assert.Contains(vm.Diagnostics.VisibleEntries, e => e.Message == "Racing Hub started");
            vm.ShowSnapshot(Snapshot());
            Assert.Equal("RC.26.1.1", vm.Diagnostics.FirmwareText);
        });
    }

    [Fact]
    public void Journal_NewestFirst_AndFilterKeepsOrder()
    {
        StaTestHost.Run(() =>
        {
            DiagnosticsViewModel vm = CreateDiag();
            var t = DateTimeOffset.Now;
            vm.AddEntry(DiagLevel.Info, "Diag_MsgAppStarted", t);
            vm.AddEntry(DiagLevel.Warn, "Diag_MsgDisconnected", t.AddSeconds(1));
            vm.AddEntry(DiagLevel.Info, "Diag_MsgUsbConnected", t.AddSeconds(2));
            vm.AddEntry(DiagLevel.Error, "Diag_MsgParseErrors", t.AddSeconds(3));

            // E8.4-fix1: newest events on top, older below.
            Assert.Equal(
                ["Diag_MsgParseErrors", "Diag_MsgUsbConnected", "Diag_MsgDisconnected", "Diag_MsgAppStarted"],
                vm.VisibleEntries.Select(e => e.MessageKey).ToArray());

            vm.SelectedFilter = "info";
            Assert.Equal(
                ["Diag_MsgUsbConnected", "Diag_MsgAppStarted"],
                vm.VisibleEntries.Select(e => e.MessageKey).ToArray());
        });
    }

    [Fact]
    public void Diagnostics_IncrementalUpdates_KeepOrderFilterAndCapWithoutReset()
    {
        StaTestHost.Run(() =>
        {
            DiagnosticsViewModel vm = CreateDiag();
            int resets = 0;
            vm.VisibleEntries.CollectionChanged += (_, e) =>
            {
                if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                {
                    resets++;
                }
            };

            for (int i = 0; i < 1000; i++)
            {
                vm.AddEntryDirect(DiagLevel.Info, "Diag_MsgWriteApplied", DateTimeOffset.Now,
                    "TotalEffectStrength", "100", i.ToString(CultureInfo.InvariantCulture));
            }

            Assert.Equal(1000, vm.VisibleEntries.Count);
            Assert.Equal(0, resets);
            DiagEntryViewModel oldest = vm.VisibleEntries[999];
            Assert.Contains("999", vm.VisibleEntries[0].Message);

            vm.AddEntryDirect(DiagLevel.Info, "Diag_MsgWriteApplied", DateTimeOffset.Now,
                "TotalEffectStrength", "100", "1000");
            Assert.Equal(1000, vm.VisibleEntries.Count);
            Assert.Equal(0, resets);
            Assert.Contains("1000", vm.VisibleEntries[0].Message);
            Assert.DoesNotContain(oldest, vm.VisibleEntries);

            vm.SelectedFilter = "warn";
            Assert.Empty(vm.VisibleEntries);
            vm.AddEntryDirect(DiagLevel.Info, "Diag_MsgWriteApplied", DateTimeOffset.Now,
                "TotalEffectStrength", "100", "ignored");
            Assert.Empty(vm.VisibleEntries);
            vm.AddEntryDirect(DiagLevel.Warn, "Diag_MsgDisconnected", DateTimeOffset.Now);
            vm.AddEntryDirect(DiagLevel.Warn, "Diag_MsgDisconnected", DateTimeOffset.Now);
            Assert.Equal(2, vm.VisibleEntries.Count);
            Assert.All(vm.VisibleEntries, e => Assert.Equal(DiagLevel.Warn, e.Level));
        });
    }

    [Fact]
    public void Diagnostics_PacketsCounterKeptInFullReport()
    {
        StaTestHost.Run(() =>
        {
            DiagnosticsViewModel vm = CreateDiag();
            vm.PacketsReceivedText = "777";

            string report = vm.BuildFullReport();

            // The counter row is gone from the UI (E8.4-fix1) but stays in the full report.
            Assert.Contains("Packets received: 777", report);
        });
    }

    [Fact]
    public async Task About_UpdateStatus_LocalizesWithoutRestart_AfterFailure()
    {
        // E12.2: source is configured; a failed check (fake 404 = no published
        // release yet) re-localizes on language switch without a restart.
        var loc = new LocalizationService("en");
        var about = new AboutViewModel(loc);
        try
        {
            UpdateCheckService.HandlerOverride = new FakeHttpHandler(System.Net.HttpStatusCode.NotFound, "{}");
            await about.CheckUpdatesAsync();
        }
        finally
        {
            UpdateCheckService.HandlerOverride = null;
        }

        Assert.Equal("Update check failed", about.UpdateStatusText);
        // E12.2-fix1: a failed check is neutral (grey dot + text), lime is
        // reserved for up-to-date / update-available.
        Assert.True(about.IsUpdateStatusNeutral);

        try
        {
            loc.SetLanguage("ru");
            about.RefreshTexts();
            Assert.Equal("Не удалось проверить обновления", about.UpdateStatusText);
            Assert.True(about.IsUpdateStatusNeutral);

            loc.SetLanguage("en");
            about.RefreshTexts();
            Assert.Equal("Update check failed", about.UpdateStatusText);
            Assert.True(about.IsUpdateStatusNeutral);
        }
        finally
        {
            loc.SetLanguage("en");
        }
    }

    [Fact]
    public void Diagnostics_ConnectionKind_ConnectedGreen_DisconnectedNeutral()
    {
        StaTestHost.Run(() =>
        {
            var vm = CreateDiag();
            Assert.Equal("neutral", vm.ConnectionKind);
            vm.IsConnected = true;
            Assert.Equal("ok", vm.ConnectionKind);
            Assert.False(string.IsNullOrEmpty(vm.ConnectionText));
            vm.IsConnected = false;
            Assert.Equal("neutral", vm.ConnectionKind);
        });
    }

    [Fact]
    public async Task UpdateCheck_JournalsPerRequest_WithReason_AndNoStaleCause()
    {
        var loc = new LocalizationService("en");
        var entries = new List<(DiagLevel Level, string Message)>();
        var about = new AboutViewModel(loc, (level, key, args) =>
            entries.Add((level, string.Format(CultureInfo.InvariantCulture, loc[key], args ?? Array.Empty<object>()))));
        try
        {
            // HTTP 404 → WARN with status code.
            UpdateCheckService.HandlerOverride = new FakeHttpHandler(System.Net.HttpStatusCode.NotFound, "{}");
            await about.CheckUpdatesAsync();
            Assert.Contains(entries, e => e.Level == DiagLevel.Warn && e.Message.Contains("404"));

            // HTTP 200 with malformed payload → WARN "invalid response".
            entries.Clear();
            UpdateCheckService.HandlerOverride = new FakeHttpHandler(System.Net.HttpStatusCode.OK, "{ not json");
            await about.CheckUpdatesAsync();
            Assert.Contains(entries, e => e.Level == DiagLevel.Warn && e.Message.Contains("invalid response"));

            // New version available → INFO with the version number.
            entries.Clear();
            UpdateCheckService.HandlerOverride = new FakeHttpHandler(System.Net.HttpStatusCode.OK,
                "{\"tag_name\":\"v9.9.9\",\"html_url\":\"https://example.test/release\"}");
            await about.CheckUpdatesAsync();
            Assert.Contains(entries, e => e.Level == DiagLevel.Info && e.Message.Contains("9.9.9"));
            Assert.DoesNotContain(entries, e => e.Level == DiagLevel.Warn);

            // Network exception → WARN with the reason (no stale 404).
            entries.Clear();
            UpdateCheckService.HandlerOverride = new FakeHttpHandler(System.Net.HttpStatusCode.OK, "{}")
            {
                Failure = new HttpRequestException("boom"),
            };
            await about.CheckUpdatesAsync();
            Assert.Contains(entries, e => e.Level == DiagLevel.Warn && e.Message.Contains("HttpRequestException"));

            // Per-request: two identical failures produce two entries (no dedupe),
            // and a successful check does not log the previous failure reason.
            entries.Clear();
            UpdateCheckService.HandlerOverride = new FakeHttpHandler(System.Net.HttpStatusCode.NotFound, "{}");
            await about.CheckUpdatesAsync();
            await about.CheckUpdatesAsync();
            Assert.Equal(2, entries.Count(e => e.Level == DiagLevel.Warn && e.Message.Contains("404")));

            entries.Clear();
            UpdateCheckService.HandlerOverride = new FakeHttpHandler(System.Net.HttpStatusCode.OK,
                "{\"tag_name\":\"v9.9.9\",\"html_url\":\"https://example.test/release\"}");
            await about.CheckUpdatesAsync();
            Assert.Single(entries);
            Assert.Equal(DiagLevel.Info, entries[0].Level);
        }
        finally
        {
            UpdateCheckService.HandlerOverride = null;
        }
    }

    [Fact]
    public async Task UpdateCheck_Command_JournalsManualCheck()
    {
        // R-H1: the bound manual command must exist and journal the check.
        var loc = new LocalizationService("en");
        var entries = new List<(DiagLevel Level, string Message)>();
        var about = new AboutViewModel(loc, (level, key, args) =>
            entries.Add((level, string.Format(CultureInfo.InvariantCulture, loc[key], args ?? Array.Empty<object>()))));
        try
        {
            UpdateCheckService.HandlerOverride = new FakeHttpHandler(System.Net.HttpStatusCode.NotFound, "{}");
            await about.CheckUpdatesCommand.ExecuteAsync(null);
            Assert.Single(entries);
            Assert.Equal(DiagLevel.Warn, entries[0].Level);
            Assert.Contains("404", entries[0].Message);
        }
        finally
        {
            UpdateCheckService.HandlerOverride = null;
        }
    }

    [Fact]
    public async Task UpdateCheck_ConcurrentCall_IsSerialized_AndNotJournaled()
    {
        // R-M2: the caller-side single-flight guard must prevent a second
        // request/log while one is in flight; the early return is not a check.
        var loc = new LocalizationService("en");
        var entries = new List<(DiagLevel Level, string Message)>();
        var about = new AboutViewModel(loc, (level, key, args) =>
            entries.Add((level, string.Format(CultureInfo.InvariantCulture, loc[key], args ?? Array.Empty<object>()))));
        var gate = new GatedUpdateHandler();
        try
        {
            UpdateCheckService.HandlerOverride = gate;
            Task first = about.CheckUpdatesAsync();
            await WaitUntilAsync(() => gate.Requests == 1);

            Task second = about.CheckUpdatesAsync();
            await second;
            Assert.Equal(1, gate.Requests);
            Assert.Empty(entries); // duplicate invocation ignored, not journaled

            gate.Release(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { Content = new StringContent("{}") });
            await first;
            Assert.Single(entries);
            Assert.Contains("404", entries[0].Message);
        }
        finally
        {
            UpdateCheckService.HandlerOverride = null;
        }
    }

    [Fact]
    public void Diagnostics_BackgroundMutations_MarshalToUiDispatcher_UiStaysSynchronous()
    {
        StaTestHost.Run(() =>
        {
            var vm = new DiagnosticsViewModel(new LocalizationService("en"));
            int uiThreadId = Environment.CurrentManagedThreadId;
            var changeThreads = new List<int>();
            vm.VisibleEntries.CollectionChanged += (_, _) => changeThreads.Add(Environment.CurrentManagedThreadId);

            // UI-thread path stays synchronous and filtered refresh stays intact.
            vm.AddEntry(DiagLevel.Info, "Diag_MsgAppStarted", DateTimeOffset.Now);
            vm.AddEntry(DiagLevel.Warn, "Diag_MsgDisconnected", DateTimeOffset.Now);
            vm.AddFormattedEntry(DiagLevel.Info, "Diag_MsgWriteApplied", DateTimeOffset.Now,
                "TotalEffectStrength", "100", "42");
            Assert.Equal(3, vm.VisibleEntries.Count);
            vm.SelectedFilter = "warn";
            Assert.Single(vm.VisibleEntries);
            Assert.Equal(DiagLevel.Warn, vm.VisibleEntries[0].Level);
            Assert.Equal("Diag_MsgDisconnected", vm.VisibleEntries[0].MessageKey);

            // Background mutations (including dedup/filter refresh/clear) are queued
            // to the UI dispatcher and never touch _journal/VisibleEntries off-thread.
            Task background = Task.Run(() =>
            {
                vm.AddEntryDirect(DiagLevel.Info, "Diag_MsgUsbConnected", DateTimeOffset.Now);
                vm.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgWriteRejected", DateTimeOffset.Now,
                    "PolePairs", "15", "16", "denied");
                // Consecutive identical background entry must dedup on the UI thread.
                vm.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgWriteRejected", DateTimeOffset.Now,
                    "PolePairs", "15", "16", "denied");
            });
            PumpDiagnosticsUntil(() => background.IsCompleted && vm.VisibleEntries.Count == 2,
                "background warn entries applied on UI");
            Assert.True(background.Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(2, vm.VisibleEntries.Count);
            Assert.All(vm.VisibleEntries, e => Assert.Equal(DiagLevel.Warn, e.Level));
            Assert.Contains(vm.VisibleEntries, e => e.MessageKey == "Diag_MsgDisconnected");
            Assert.Single(vm.VisibleEntries, e => e.MessageKey == "Diag_MsgWriteRejected");
            Assert.All(changeThreads, id => Assert.Equal(uiThreadId, id));

            Task clear = Task.Run(vm.ClearJournal);
            PumpDiagnosticsUntil(() => clear.IsCompleted && vm.VisibleEntries.Count == 0,
                "background clear applied on UI");
            Assert.Empty(vm.VisibleEntries);
            Assert.All(changeThreads, id => Assert.Equal(uiThreadId, id));
        });
    }

    [Fact]
    public void Diagnostics_ConcurrentUiAndBackgroundWrites_AndBackgroundReportRead_AreSafe()
    {
        StaTestHost.Run(() =>
        {
            var vm = new DiagnosticsViewModel(new LocalizationService("en"));
            int uiThreadId = Environment.CurrentManagedThreadId;
            int offUiEvents = 0;
            vm.VisibleEntries.CollectionChanged += (_, _) =>
            {
                if (Environment.CurrentManagedThreadId != uiThreadId)
                {
                    Interlocked.Increment(ref offUiEvents);
                }
            };

            var failures = new ConcurrentQueue<Exception>();
            var reports = new ConcurrentQueue<string>();
            Task producer = Task.Run(() =>
            {
                try
                {
                    for (int i = 0; i < 300; i++)
                    {
                        vm.AddEntryDirect(DiagLevel.Info, "Diag_MsgWriteApplied", DateTimeOffset.Now,
                            "TotalEffectStrength", "100", i.ToString(CultureInfo.InvariantCulture));
                        if (i % 20 == 0)
                        {
                            reports.Enqueue(vm.BuildFullReport());
                        }
                    }
                }
                catch (Exception ex)
                {
                    failures.Enqueue(ex);
                }
            });

            // UI thread keeps mutating while pumping queued background writes and reads.
            for (int i = 0; i < 50; i++)
            {
                vm.AddEntryDirect(DiagLevel.Info, "Diag_MsgWriteApplied", DateTimeOffset.Now,
                    "TotalEffectStrength", "100", $"ui-{i}");
                DrainDiagnosticsDispatcher();
            }

            PumpDiagnosticsUntil(() => producer.IsCompleted && vm.VisibleEntries.Count == 350,
                "all concurrent entries applied");
            DrainDiagnosticsDispatcher();

            Assert.Empty(failures);
            Assert.Equal(0, offUiEvents);
            Assert.Equal(350, vm.VisibleEntries.Count);
            Assert.True(reports.Count > 0);
            Assert.All(reports, r => Assert.Contains("USB VID / PID", r));
            Assert.Contains("ui-49", vm.BuildFullReport());
        });
    }

    private static void DrainDiagnosticsDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ContextIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void PumpDiagnosticsUntil(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(20),
        };
        timer.Tick += (_, _) =>
        {
            if (condition() || DateTime.UtcNow > deadline)
            {
                frame.Continue = false;
            }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        Assert.True(condition(), $"timed out waiting for: {what}");
    }

    private sealed class GatedUpdateHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource<HttpResponseMessage> _gate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Requests;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return await _gate.Task;
        }

        public void Release(HttpResponseMessage response) => _gate.TrySetResult(response);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException("condition not met");
            }

            await Task.Delay(10);
        }
    }
}
