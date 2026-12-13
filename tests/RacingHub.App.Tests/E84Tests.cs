using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Settings;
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

    private static SettingsSnapshot Snapshot(bool registered = true)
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
        return SettingsSnapshot.Capture(hardware, effect, gpio, adc, new FirmwareVersion(1, 26, 1, 1), registered);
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
    }

    [Fact]
    public void Diagnostics_FiltersAndClearKeepsCounters()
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
    }

    [Fact]
    public void Diagnostics_FullReportIgnoresFilter()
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
    }

    [Fact]
    public void Diagnostics_SnapshotTextsAndCompatibility()
    {
        DiagnosticsViewModel vm = CreateDiag();
        vm.ApplySnapshot(Snapshot(registered: true));

        Assert.Equal("FFBeast Wheel", vm.DeviceNameText);
        Assert.Contains("PRO", vm.LicenseText);
        Assert.Equal("RC.26.1.1", vm.FirmwareText);
        Assert.Equal("Confirmed", vm.CompatibilityText);
        Assert.True(vm.CompatibilityIsConfirmed);
    }

    [Fact]
    public void Diagnostics_Light2611_CompatibilityConfirmed_AndJournalFormattedEntry()
    {
        DiagnosticsViewModel vm = CreateDiag();
        vm.ApplySnapshot(Snapshot(registered: false));

        Assert.Contains("Light", vm.LicenseText);
        Assert.Equal("RC.26.1.1", vm.FirmwareText);
        Assert.Equal("Confirmed", vm.CompatibilityText);
        Assert.True(vm.CompatibilityIsConfirmed);
        Assert.Equal("ok", vm.CompatibilityState);

        vm.ApplySnapshot(null);
        Assert.Equal("neutral", vm.CompatibilityState);
        Assert.False(vm.CompatibilityIsConfirmed);

        vm.AddFormattedEntry(DiagLevel.Warn, "Diag_MsgWriteNotApplied", DateTimeOffset.UnixEpoch, "CalibrationSpeed", 100, 50);
        Assert.Contains(vm.VisibleEntries, e => e.Message == "CalibrationSpeed: requested 50, controller did not apply the value (actual 100)");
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
        // SemVer single source (fix6-fix3): E12 final = 0.3.0 everywhere.
        Assert.Equal("0.3.0", RacingHub.App.AppVersion.Version);
        Assert.Equal("v0.3.0", RacingHub.App.AppVersion.DisplayText);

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
        var loc = new LocalizationService("en");
        var vm = new MainViewModel(
            loc, "main", _ => { }, _ => { },
            session: null, motorMaxTorqueNm: 15.0, saveMotorTorque: _ => { });

        Assert.Contains(vm.Diagnostics.VisibleEntries, e => e.Message == "Racing Hub started");
        vm.ShowSnapshot(Snapshot());
        Assert.Equal("RC.26.1.1", vm.Diagnostics.FirmwareText);
    }

    [Fact]
    public void Journal_NewestFirst_AndFilterKeepsOrder()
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
    }

    [Fact]
    public void Diagnostics_PacketsCounterKeptInFullReport()
    {
        DiagnosticsViewModel vm = CreateDiag();
        vm.PacketsReceivedText = "777";

        string report = vm.BuildFullReport();

        // The counter row is gone from the UI (E8.4-fix1) but stays in the full report.
        Assert.Contains("Packets received: 777", report);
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
}
