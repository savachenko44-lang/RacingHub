using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingPedals.Core;

namespace RacingHub.App.Tests;

public sealed class FakePedalLink(string portName) : IPedalLink
{
    private readonly ConcurrentQueue<string> _written = new();
    private int _closedRaised;

    public string PortName { get; } = portName;

    public bool IsOpen { get; private set; } = true;

    public event EventHandler<string>? LineReceived;

    public event EventHandler? Closed;

    public string[] Written => _written.ToArray();

    public bool WriteLine(string line)
    {
        if (!IsOpen) return false;
        _written.Enqueue(line);
        return true;
    }

    public void Inject(string line) => LineReceived?.Invoke(this, line);

    public void Dispose()
    {
        IsOpen = false;
        if (Interlocked.Exchange(ref _closedRaised, 1) == 0)
            ThreadPool.QueueUserWorkItem(_ => Closed?.Invoke(this, EventArgs.Empty));
    }
}

public sealed class FakePedalsTransport : IPedalsTransport
{
    public FakePedalLink? LastLink { get; private set; }

    public List<string> AllPorts { get; } = ["COM3"];

    public IReadOnlyList<string> GetPortNames() => AllPorts;

    public IReadOnlyList<string> FindCandidatePorts() => ["COM3"];

    public IPedalLink Open(string portName)
    {
        LastLink = new FakePedalLink(portName);
        return LastLink;
    }
}

public static class PedalTestDataUi
{
    public static string FullData(
        int cs = 1, int maxknown = 3, int cB = 4, int validB = 1, int axB = 0, int dB = 2, int dT = 0,
        string customB = "0,8192,16384,24576,32768,40960,49152,57344,65535")
        => $"DATA ver=2.0.0 proto=2.0.0 zB=0 sB=1500000 dB={dB} cB={cB} rawB=0 axB={axB} rejB=0 " +
           $"zT=0 sT=450000 dT={dT} cT=0 rawT=0 axT=0 rejT=0 validB={validB} validT=1 " +
           $"customB={customB} customT={customB} cs={cs} calapi=1 saved=1 known=3 maxknown={maxknown} " +
           $"gen=7 flash=0 rev=1 szB=0 ssB=1500000 szT=0 ssT=450000 axmax=65535";

    public static string Stream(int validB = 1, int axB = 0)
        => $"STREAM rawB=0 axB={axB} rawT=0 axT=0 validB={validB} validT=1 zB=0 zT=0";
}

[Collection("WpfSta")]
public sealed class PedalsTests
{
    private static (MainViewModel Vm, PedalSession Session, FakePedalsTransport Transport) MakeReadyVm(string lang = "ru")
    {
        var transport = new FakePedalsTransport();
        var session = new PedalSession(transport, () => null, _ => { });
        var loc = new LocalizationService(lang);
        var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, null, pedalsSession: session);
        return (vm, session, transport);
    }

    private static void PumpDispatcher(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new System.Threading.Timer(_ => frame.Continue = false, null, ms, Timeout.Infinite);
        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            timer.Dispose();
        }
    }

    private static void PumpUntilLocal(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException(what);
            }

            Thread.Sleep(10);
        }
    }

    [Fact]
    public void CurveModeChange_NotifiesCurveModeDisplay()
    {
        // R-H2: the tile-highlight binding must update when CurveMode changes
        // while data is present (previously no notification).
        var channel = new PedalChannelViewModel(isGas: false);
        channel.HasData = true;
        channel.CurveMode = 4;
        Assert.Equal(4, channel.CurveModeDisplay);

        int raised = 0;
        channel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PedalChannelViewModel.CurveModeDisplay))
            {
                raised++;
            }
        };

        channel.CurveMode = 2;
        Assert.Equal(2, channel.CurveModeDisplay);
        Assert.True(raised > 0, "CurveMode change must raise CurveModeDisplay");
    }

    [Fact]
    public void Pedals_ChangingRefreshing_BlocksReadyCommands_KeepsSliderInteractive()
    {
        // D4-1: preset/reset/editor commands require Ready; during
        // Changing/Refreshing they are disabled while slider edits still queue.
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm("en");
            var link = ConnectReady(session, transport, PedalTestDataUi.FullData());
            Assert.True(vm.Pedals.Brake.CommandsEnabled);
            Assert.True(vm.Pedals.Brake.PresetsEnabled);
            Assert.True(vm.Pedals.Brake.ControlsEnabled);

            // Enter the write flight with a direct Ready command (reset curve),
            // which deterministically puts the session into Changing.
            vm.Pedals.ResetCurveCommand.Execute("B");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (session.State != PedalLinkState.Changing && sw.ElapsedMilliseconds < 5000)
            {
                PumpDispatcher(20);
                Thread.Sleep(10);
            }
            Assert.Equal(PedalLinkState.Changing, session.State);

            // Ready-only direct commands and the preset LIST (combo/delete)
            // blocked during the flight; slider interactivity remains.
            Assert.False(vm.Pedals.Brake.CommandsEnabled);
            Assert.False(vm.Pedals.Brake.PresetsEnabled);
            Assert.True(vm.Pedals.Brake.ControlsEnabled);

            link.Inject("OK");
            link.Inject(PedalTestDataUi.FullData());
            sw = System.Diagnostics.Stopwatch.StartNew();
            while (session.State != PedalLinkState.Ready && sw.ElapsedMilliseconds < 5000)
            {
                PumpDispatcher(20);
                Thread.Sleep(10);
            }
            Assert.Equal(PedalLinkState.Ready, session.State);
            Assert.True(vm.Pedals.Brake.CommandsEnabled);
            Assert.True(vm.Pedals.Brake.PresetsEnabled);
            session.Dispose();
        });
    }

    [Fact]
    public void CalibrationError_JournalsThroughSharedJournal()
    {
        // D4-2: calibration device errors reach the shared journal.
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm("en");
            var entries = new List<(DiagLevel Level, string Message)>();
            vm.Pedals.Journal = (level, key, args) => entries.Add((level,
                string.Format(CultureInfo.InvariantCulture, vm.Pedals.Loc[key], args ?? Array.Empty<object>())));
            try
            {
                Assert.True(session.Connect("COM3"));
                var link = transport.LastLink!;
                link.Inject(PedalTestDataUi.FullData());
                link.Inject("OK");
                PumpUntilLocal(() => vm.Pedals.IsSessionConnected && vm.Pedals.CanEdit, "ready");

                // Drive the session's calibration error line (the same event the
                // calibration flow raises); it must be journaled via the shared sink.
                link.Inject("ERR cal boom ch=B");
                var deadline = System.Diagnostics.Stopwatch.StartNew();
                while (!entries.Any(e => e.Message.Contains("ERR cal boom")) && deadline.ElapsedMilliseconds < 3000)
                {
                    PumpDispatcher(20);
                    Thread.Sleep(10);
                }

                Assert.Contains(entries, e => e.Level == DiagLevel.Error && e.Message.Contains("ERR cal boom"));
            }
            finally
            {
                session.Dispose();
            }
        });
    }

    [Fact]
    public void PedalPresetError_Journal_RedactsAbsolutePaths()
    {
        // D4-5: absolute paths embedded in store/protocol text must not leak
        // into the journal (the old exact-FilePath replacement was insufficient).
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "rh-e124-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string brakePath = Path.Combine(dir, "curves-brake.txt");
            File.WriteAllText(brakePath, "# axmax=65535\nC:\\Secret\\evil.txt\n");
            string gasPath = Path.Combine(dir, "curves-throttle.txt");

            var transport = new FakePedalsTransport();
            var session = new PedalSession(transport, () => null, _ => { });
            var loc = new LocalizationService("en");
            var vm = new PedalsViewModel(loc, session, brakePath, gasPath);
            vm.InfoOverride = (_, _) => { };
            vm.PromptNameOverride = _ => "MyPreset";
            var entries = new List<(DiagLevel Level, string Message)>();
            vm.Journal = (level, key, args) => entries.Add((level,
                string.Format(CultureInfo.InvariantCulture, loc[key], args ?? Array.Empty<object>())));
            try
            {
                Assert.True(session.Connect("COM3"));
                var link = transport.LastLink!;
                link.Inject(PedalTestDataUi.FullData());
                link.Inject("OK");
                PumpUntilLocal(() => vm.IsSessionConnected && vm.CanEdit, "ready");

                vm.Brake.SelectedPresetIndex = 0;
                vm.SavePresetCommand.Execute("B4");

                Assert.Contains(entries, e => e.Level == DiagLevel.Error);
                Assert.Contains(entries, e => e.Message.Contains("<path>"));
                Assert.DoesNotContain(entries, e => e.Message.Contains("C:\\Secret"));
                Assert.DoesNotContain(entries, e => e.Message.Contains(dir));
            }
            finally
            {
                session.Dispose();
                try { Directory.Delete(dir, true); } catch { /* best effort */ }
            }
        });
    }

    private static FakePedalLink ConnectReady(PedalSession session, FakePedalsTransport transport, string data)
    {
        Assert.True(session.Connect("COM3"));
        var link = transport.LastLink!;
        link.Inject(data);
        link.Inject("OK");
        Assert.Equal(PedalLinkState.Ready, session.State);
        return link;
    }

    [Fact]
    public void PedalsVisibility_TitleAndMenuPerFix2Decision()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm("ru");
            Assert.False(vm.IsPedalsEverVisible);
            Assert.DoesNotContain(vm.MainPages, p => p.Key == "pedals");

            ConnectReady(session, transport, PedalTestDataUi.FullData());
            Assert.True(vm.IsPedalsEverVisible);
            Assert.Contains(vm.MainPages, p => p.Key == "pedals");
            Assert.True(vm.IsPedalsLinkConnected);

            vm.NavigateCommand.Execute("pedals");
            Assert.Equal("pedals", vm.SelectedPageKey);
            // E10-fix2 #1: page title is "Racing Pedals" in both languages; menu stays localized.
            Assert.Equal("Racing Pedals", vm.SelectedPageTitle);
            Assert.Equal("Педали", vm.Pages.Single(p => p.Key == "pedals").Title);

            vm.SetLanguageCommand.Execute("en");
            Assert.Equal("Racing Pedals", vm.SelectedPageTitle);
            Assert.Equal("Pedals", vm.Pages.Single(p => p.Key == "pedals").Title);
            session.Dispose();
        });
    }

    [Fact]
    public void SensorStatus_SetMaxThenNoSignal()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm();
            var link = ConnectReady(session, transport, PedalTestDataUi.FullData(maxknown: 0));
            Assert.Equal("setmax", vm.Pedals.Brake.SensorStatusKind);
            Assert.Equal("Настройте MAX", vm.Pedals.Brake.SensorStatusText);
            Assert.Equal("setmax", vm.Pedals.Gas.SensorStatusKind);

            link.Inject(PedalTestDataUi.Stream(validB: 0));
            Assert.Equal("none", vm.Pedals.Brake.SensorStatusKind);
            Thread.Sleep(1100);
            link.Inject(PedalTestDataUi.Stream(validB: 0));
            Assert.Equal("nonsignal", vm.Pedals.Brake.SensorStatusKind);
            Assert.Equal("Нет сигнала", vm.Pedals.Brake.SensorStatusText);
            session.Dispose();
        });
    }

    [Fact]
    public void PedalsDisconnect_ClearsReadingsCurveAndLocksEditing_ReconnectRestores()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm("en");
            var link = ConnectReady(session, transport, PedalTestDataUi.FullData());
            Assert.True(vm.Pedals.Brake.HasData);
            Assert.NotEqual(-1, vm.Pedals.Brake.CurveModeDisplay);
            Assert.NotEqual("—", vm.Pedals.Brake.AxisPercentText);

            int setWritesBefore = link.Written.Count(l => l.StartsWith("SET", StringComparison.Ordinal));
            int dzBefore = vm.Pedals.Brake.Deadzone;
            int cmBefore = vm.Pedals.Brake.CurveMode;

            session.DisconnectManually();
            PumpUntilLocal(() => !vm.Pedals.IsSessionConnected && !vm.Pedals.Brake.HasData, "disconnected");

            // E12.4 (D7): display-only reset — dashes, no curve highlight, editing
            // locked. Stored settings are not cleared or sent.
            Assert.False(vm.Pedals.Brake.HasData);
            Assert.False(vm.Pedals.Gas.HasData);
            Assert.Equal("—", vm.Pedals.Brake.AxisPercentText);
            Assert.Equal("—", vm.Pedals.Gas.AxisPercentText);
            Assert.Equal("—", vm.Pedals.Brake.DeadzoneText);
            Assert.Equal("—", vm.Pedals.Gas.DeadzoneText);
            Assert.Equal(-1, vm.Pedals.Brake.CurveModeDisplay);
            Assert.Equal(-1, vm.Pedals.Gas.CurveModeDisplay);
            Assert.False(vm.Pedals.Brake.ControlsEnabled);
            Assert.False(vm.Pedals.Brake.Valid);

            Assert.Equal(setWritesBefore, link.Written.Count(l => l.StartsWith("SET", StringComparison.Ordinal)));

            // Reconnect: actual controller data restored.
            Assert.True(session.Connect("COM3"));
            var link2 = transport.LastLink!;
            link2.Inject(PedalTestDataUi.FullData(dB: 7, cB: 2));
            link2.Inject("OK");
            PumpUntilLocal(() => vm.Pedals.IsSessionConnected && vm.Pedals.Brake.HasData, "reconnected");

            Assert.True(vm.Pedals.Brake.HasData);
            Assert.NotEqual("—", vm.Pedals.Brake.AxisPercentText);
            Assert.Equal(vm.Pedals.Brake.CurveMode, vm.Pedals.Brake.CurveModeDisplay);
            Assert.True(vm.Pedals.Brake.Valid);

            // Restore reflects the controller data (different from the pre-disconnect values).
            Assert.NotEqual(dzBefore, vm.Pedals.Brake.Deadzone);
            Assert.NotEqual(cmBefore, vm.Pedals.Brake.CurveMode);
            Assert.Equal(7, vm.Pedals.Brake.Deadzone);
            Assert.Equal("7%", vm.Pedals.Brake.DeadzoneText);
            Assert.Equal(2, vm.Pedals.Brake.CurveMode);
            Assert.Equal(2, vm.Pedals.Brake.CurveModeDisplay);
            session.Dispose();
        });
    }

    [Fact]
    public void PedalPresetSaveFailure_Localized_JournaledWithoutAbsolutePath()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "rh-e124-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string brakePath = Path.Combine(dir, "curves-brake.txt");
            File.WriteAllText(brakePath, "garbage"); // damaged preset file → LoadFailed
            string gasPath = Path.Combine(dir, "curves-throttle.txt");

            var transport = new FakePedalsTransport();
            var session = new PedalSession(transport, () => null, _ => { });
            var loc = new LocalizationService("en");
            var vm = new PedalsViewModel(loc, session, brakePath, gasPath);
            string? infoMessage = null;
            vm.InfoOverride = (_, message) => infoMessage = message;
            var entries = new List<(DiagLevel Level, string Message)>();
            vm.Journal = (level, key, args) =>
                entries.Add((level, string.Format(CultureInfo.InvariantCulture, loc[key], args ?? Array.Empty<object>())));
            vm.PromptNameOverride = _ => "MyPreset";

            try
            {
                Assert.True(session.Connect("COM3"));
                var link = transport.LastLink!;
                link.Inject(PedalTestDataUi.FullData()); // UserCurve (cB=4) + custom points
                link.Inject("OK");
                PumpUntilLocal(() => vm.IsSessionConnected && vm.CanEdit, "ready");
                Assert.Equal(4, vm.Brake.CurveMode);

                vm.Brake.SelectedPresetIndex = 0; // "New preset" → prompts for a name
                vm.SavePresetCommand.Execute("B4");

                // User-facing: localized, no absolute path; journal: technical
                // detail without the file path.
                Assert.False(string.IsNullOrEmpty(infoMessage));
                Assert.DoesNotContain(dir, infoMessage!);
                Assert.Contains(entries, e => e.Level == DiagLevel.Error && e.Message.StartsWith("Pedal presets:"));
                Assert.DoesNotContain(entries, e => e.Message.Contains(dir));
            }
            finally
            {
                session.Dispose();
                try { Directory.Delete(dir, true); } catch { /* best effort */ }
            }
        });
    }

    [Fact]
    public void CalibrationOpen_InvokedOnlyWhenChannelValid()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm();
            var calls = new List<(bool, bool)>();
            vm.Pedals.CalibrationDialogOverride = (gas, zero) => { calls.Add((gas, zero)); return true; };
            var link = ConnectReady(session, transport, PedalTestDataUi.FullData());

            vm.Pedals.OpenCalibrationCommand.Execute("BM");
            Assert.Single(calls);
            Assert.Equal((false, false), calls[0]);

            link.Inject(PedalTestDataUi.Stream(validB: 0));
            Assert.False(vm.Pedals.Brake.CalibrationEnabled);
            vm.Pedals.OpenCalibrationCommand.Execute("BM");
            Assert.Single(calls);
            session.Dispose();
        });
    }

    [Fact]
    public void CurvePreset_SaveValidationDelete()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "pedals-ui-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var transport = new FakePedalsTransport();
                var session = new PedalSession(transport, () => null, _ => { });
                var loc = new LocalizationService("ru");
                var pedals = new PedalsViewModel(loc, session,
                    Path.Combine(dir, "curves-brake.txt"), Path.Combine(dir, "curves-throttle.txt"));
                Assert.True(session.Connect("COM3"));
                var link = transport.LastLink!;
                link.Inject(PedalTestDataUi.FullData());
                link.Inject("OK");
                Assert.Equal(4, pedals.Brake.CurveMode);
                Assert.True(pedals.CanEdit);

                string? info = null;
                pedals.InfoOverride = (_, message) => info = message;
                pedals.PromptNameOverride = _ => "Mine";
                pedals.SavePresetCommand.Execute("B");
                Assert.Single(pedals.BrakeStore.Items);
                Assert.Equal("Mine", pedals.BrakeStore.Items[0].Name);
                Assert.True(File.Exists(Path.Combine(dir, "curves-brake.txt")));

                pedals.PromptNameOverride = _ => "# axmax=bad";
                // Save via the "new preset" path: clear selection first.
                pedals.Brake.SelectedPresetIndex = 0;
                pedals.SavePresetCommand.Execute("B");
                Assert.NotNull(info);
                Assert.Contains("Недопустимое имя", info);
                Assert.Single(pedals.BrakeStore.Items);

                pedals.ConfirmationOverride = (_, _, _, _) => true;
                pedals.Brake.SelectedPresetIndex = 1;
                pedals.DeletePresetCommand.Execute("B");
                Assert.Empty(pedals.BrakeStore.Items);
                session.Dispose();
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        });
    }

    private static void RenderControl(System.Windows.UIElement control, string fileName)
    {
        string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E10");
        Directory.CreateDirectory(dir);
        var target = new RenderTargetBitmap(540, 290, 96, 96, PixelFormats.Pbgra32);
        target.Render(control);
        string path = Path.Combine(dir, fileName);
        using var stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        encoder.Save(stream);
    }

    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(ms),
        };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    [Fact]
    public void CalibrationDialog_ZeroFlow_SavedState()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm();
            var link = ConnectReady(session, transport, PedalTestDataUi.FullData());
            var dialog = new CalibrationDialog(vm.Pedals, isGas: false, zeroKind: true);
            dialog.Show();
            Pump(250);

            var start = (System.Windows.Controls.Button)dialog.FindName("StartButton")!;
            start.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Contains(link.Written, w => w.StartsWith("CAL0_START B q=", StringComparison.Ordinal));

            link.Inject("OK op=CAL0_START ch=B a=1 q=1");
            Pump(100);
            var measurePanel = (FrameworkElement)dialog.FindName("MeasurePanel")!;
            Assert.Equal(Visibility.Visible, measurePanel.Visibility);

            string fullExtra(string extra, int cs = 2, int gen = 7, int zB = 0, int sB = 1500000, int szB = 0, int ssB = 1500000)
                => $"DATA ver=2.0.0 proto=2.0.0 zB={zB} sB={sB} dB=2 cB=4 rawB=0 axB=0 rejB=0 " +
                   $"zT=0 sT=450000 dT=0 cT=0 rawT=0 axT=0 rejT=0 validB=1 validT=1 " +
                   $"customB=0,8192,16384,24576,32768,40960,49152,57344,65535 customT=0,8192,16384,24576,32768,40960,49152,57344,65535 " +
                   $"cs={cs} calapi=1 saved=1 known=3 maxknown=3 gen={gen} flash=0 rev=1{extra} szB={szB} ssB={ssB} szT=0 ssT=450000 axmax=65535";

            link.Inject(fullExtra(" q=2 a=1"));
            link.Inject("CAL0_CANDIDATE B z=100 s=1499900 a=1");
            Pump(100);
            Assert.Contains(link.Written, w => w.StartsWith("CAL0_COMMIT B a=1 q=", StringComparison.Ordinal));
            RenderControl(dialog, "pedals-cal-committing-ru.png");

            link.Inject("OK op=CAL0_COMMIT ch=B a=1 q=3 z=100 s=1499900 sz=100 ss=1499900");
            link.Inject(fullExtra(" q=4 a=1", zB: 100, sB: 1499900));
            Pump(100);

            var previewPanel = (FrameworkElement)dialog.FindName("PreviewPanel")!;
            Assert.Equal(Visibility.Visible, previewPanel.Visibility);
            var previewTitle = (System.Windows.Controls.TextBlock)dialog.FindName("PreviewTitle")!;
            Assert.Equal("Ноль измерен", previewTitle.Text);
            RenderControl(dialog, "pedals-cal-preview-ru.png");

            var save = (System.Windows.Controls.Button)dialog.FindName("SaveButton")!;
            save.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Contains(link.Written, w => w.StartsWith("CAL_SAVE B 100 1499900 a=1 q=", StringComparison.Ordinal));

            link.Inject("OK op=CAL_SAVE ch=B a=1 q=5");
            link.Inject(fullExtra(" q=6 a=0", cs: 1, gen: 8, zB: 100, sB: 1499900, szB: 100, ssB: 1499900));
            Pump(200);
            Assert.Equal("Сохранено", previewTitle.Text);

            dialog.Close();
            session.Dispose();
        });
    }

    private static CalibrationDialog OpenCollectingZeroDialog(
        MainViewModel vm, PedalSession session, FakePedalsTransport transport, out FakePedalLink link)
    {
        link = ConnectReady(session, transport, PedalTestDataUi.FullData());
        var dialog = new CalibrationDialog(vm.Pedals, isGas: false, zeroKind: true);
        dialog.Show();
        Pump(150);

        ((System.Windows.Controls.Button)dialog.FindName("StartButton")!)
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        link.Inject("OK op=CAL0_START ch=B a=1 q=1");
        Pump(50);
        link.Inject(PedalTestDataUi.FullData(cs: 2).Replace("rev=1 ", "rev=1 q=2 a=1 "));
        Pump(50);
        return dialog;
    }

    [Fact]
    public void CalibrationDialog_NormalClose_DuringCalibration_SendsCancel()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm();
            var dialog = OpenCollectingZeroDialog(vm, session, transport, out FakePedalLink link);

            dialog.Close();
            Pump(50);
            Assert.Contains(link.Written, w => w.StartsWith("CAL0_CANCEL B", StringComparison.Ordinal));
            session.Dispose();
        });
    }

    [Fact]
    public void CalibrationDialog_SessionEndingClose_DoesNotSendCancel()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm();
            var dialog = OpenCollectingZeroDialog(vm, session, transport, out FakePedalLink link);
            vm.Pedals.SetSessionEnding(true);

            dialog.Close();
            Pump(50);
            Assert.DoesNotContain(link.Written, w => w.Contains("_CANCEL", StringComparison.Ordinal));
            session.Dispose();
        });
    }

    /// <summary>E10-fix1 #6/#7 regression: STREAM snapshots (10 Hz) must not
    /// overwrite local dead-zone/curve edits; only full DATA applies config.</summary>
    [Fact]
    public void StreamSnapshots_DoNotOverwriteLocalDeadzoneOrCurve()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm();
            var link = ConnectReady(session, transport, PedalTestDataUi.FullData());
            Assert.Equal(2, vm.Pedals.Brake.Deadzone);
            Assert.Equal(4, vm.Pedals.Brake.CurveMode);

            vm.Pedals.Brake.Deadzone = 10;
            vm.Pedals.SelectCurveCommand.Execute("B2");
            Assert.Equal(2, vm.Pedals.Brake.CurveMode);

            for (int i = 0; i < 5; i++)
                link.Inject(PedalTestDataUi.Stream(axB: 1000 + i));
            Assert.Equal(10, vm.Pedals.Brake.Deadzone);
            Assert.Equal(2, vm.Pedals.Brake.CurveMode);

            // Debounced SET (400 ms) goes out with the local values.
            Thread.Sleep(450);
            session.ProcessTimersForTest();
            Assert.Contains(link.Written, w => w.Contains("dzB=10") && w.Contains("curveB=2"));
            session.Dispose();
        });
    }

    /// <summary>E10-fix1 #4 regression: D08 combo shows the actually used port.</summary>
    [Fact]
    public void SettingsPorts_SelectsSessionPortWhenConnected()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm();
            transport.AllPorts.Clear();
            transport.AllPorts.AddRange(["COM1", "COM3"]);
            ConnectReady(session, transport, PedalTestDataUi.FullData());

            vm.Pedals.RefreshPorts();
            Assert.Equal("COM3", vm.Pedals.SelectedPort);

            vm.Pedals.ToggleConnectCommand.Execute(null);
            Assert.False(session.IsConnected);
            vm.Pedals.RefreshPorts();
            Assert.Equal("COM3", vm.Pedals.SelectedPort);

            // Fake link raises Closed asynchronously; wait for the closing
            // connection to finish before reconnecting (reader-thread timing).
            for (int i = 0; i < 200 && session.IsBusyClosing; i++)
                Thread.Sleep(10);
            Assert.False(session.IsBusyClosing);
            Assert.True(session.Connect("COM3"));
            var link2 = transport.LastLink!;
            link2.Inject(PedalTestDataUi.FullData());
            link2.Inject("OK");
            vm.Pedals.RefreshPorts();
            Assert.Equal("COM3", vm.Pedals.SelectedPort);
            session.Dispose();
        });
    }

    /// <summary>E10-fix1 #8 regression guard: plain buttons get the Hub implicit
    /// template (neutral chrome with hover state) instead of the default Aero template.</summary>
    [Fact]
    public void ImplicitButtonStyle_UsesHubTemplateWithHoverState()
    {
        StaTestHost.Run(() =>
        {
            var button = new System.Windows.Controls.Button { Content = "X" };
            button.ApplyTemplate();
            Assert.NotNull(button.Template);
            var chrome = button.Template.FindName("Chrome", button) as System.Windows.Controls.Border;
            Assert.NotNull(chrome);
            Assert.NotNull(button.Template.FindName("FocusRing", button));
            Assert.Contains(button.Template.Triggers.OfType<System.Windows.Trigger>(),
                t => t.Property == System.Windows.UIElement.IsMouseOverProperty);
        });
    }

    /// <summary>E10-fix4 #3: selected preset stays selected while editing (it is
    /// the save target, not an equality flag); overwrite/cancel/new flows.</summary>
    [Fact]
    public void PresetSelection_RetainedDuringEditing_OverwriteCancelAndNew()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "pedals-fix4-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string brakePath = Path.Combine(dir, "curves-brake.txt");
                int[] p1 = [0, 8192, 16384, 24576, 32768, 40960, 49152, 57344, 65535];
                var seed = new RacingPedals.Core.PedalPresetStore(brakePath);
                seed.Load();
                Assert.Equal(RacingPedals.Core.PedalPresetSaveOutcome.Saved,
                    seed.TrySave([new RacingPedals.Core.PedalCurvePreset("Mine", p1)], "Mine", out _));

                var transport = new FakePedalsTransport();
                var session = new RacingPedals.Core.PedalSession(transport, () => null, _ => { });
                var loc = new LocalizationService("ru");
                var pedals = new PedalsViewModel(loc, session, brakePath, Path.Combine(dir, "curves-throttle.txt"));
                Assert.True(session.Connect("COM3"));
                var link = transport.LastLink!;
                string p1Text = string.Join(",", p1);
                link.Inject(PedalTestDataUi.FullData(cB: 4, customB: p1Text));
                link.Inject("OK");
                Assert.Equal(1, pedals.Brake.SelectedPresetIndex);

                // Edit a point: selection must stay on "Mine", file untouched.
                Assert.True(pedals.TryCommitCurvePoint(false, 1, 12345));
                link.Inject("OK");
                int[] edited = (int[])p1.Clone();
                edited[1] = 12345;
                link.Inject(PedalTestDataUi.FullData(cB: 4, customB: string.Join(",", edited)));
                Assert.Equal(1, pedals.Brake.SelectedPresetIndex);
                Assert.Equal(8192, pedals.BrakeStore.Items[0].Points[1]);

                // Cancelled overwrite: nothing changes.
                pedals.ConfirmationOverride = (_, _, _, _) => false;
                pedals.SavePresetCommand.Execute("B");
                Assert.Equal(8192, pedals.BrakeStore.Items[0].Points[1]);
                Assert.Equal(1, pedals.Brake.SelectedPresetIndex);

                // Confirmed overwrite: current curve saved under the same name.
                pedals.ConfirmationOverride = (_, _, _, _) => true;
                pedals.SavePresetCommand.Execute("B");
                Assert.Equal(12345, pedals.BrakeStore.Items[0].Points[1]);
                Assert.Equal(1, pedals.Brake.SelectedPresetIndex);

                // New preset from "New preset" selection.
                pedals.Brake.SelectedPresetIndex = 0;
                pedals.PromptNameOverride = _ => "Fresh";
                pedals.SavePresetCommand.Execute("B");
                Assert.Equal(2, pedals.BrakeStore.Items.Count);
                Assert.Equal(2, pedals.Brake.SelectedPresetIndex);
                Assert.Equal("Fresh", pedals.BrakeStore.Items[1].Name);

                // Name collision on the new-preset path asks for overwrite and lands on it.
                pedals.Brake.SelectedPresetIndex = 0;
                pedals.PromptNameOverride = _ => "Mine";
                pedals.SavePresetCommand.Execute("B");
                Assert.Equal(1, pedals.Brake.SelectedPresetIndex);

                session.Dispose();
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        });
    }

    /// <summary>E10-fix5: delete (×) is enabled only for an existing selected
    /// preset while preset controls run; "New preset" disables it.</summary>
    [Fact]
    public void PresetDeleteButtonState_FollowsSelection()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "pedals-fix5-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string brakePath = Path.Combine(dir, "curves-brake.txt");
                var seed = new RacingPedals.Core.PedalPresetStore(brakePath);
                seed.Load();
                Assert.Equal(RacingPedals.Core.PedalPresetSaveOutcome.Saved,
                    seed.TrySave([new RacingPedals.Core.PedalCurvePreset("Mine", PedalProtocol.LinearPoints())], "Mine", out _));

                var transport = new FakePedalsTransport();
                var session = new RacingPedals.Core.PedalSession(transport, () => null, _ => { });
                var loc = new LocalizationService("ru");
                var pedals = new PedalsViewModel(loc, session, brakePath, Path.Combine(dir, "curves-throttle.txt"));
                Assert.True(session.Connect("COM3"));
                var link = transport.LastLink!;
                link.Inject(PedalTestDataUi.FullData());
                link.Inject("OK");

                // Existing preset synced and selected -> delete available.
                Assert.Equal(1, pedals.Brake.SelectedPresetIndex);
                Assert.True(pedals.Brake.CanDeletePreset);

                // "New preset" sentinel -> delete unavailable.
                pedals.Brake.SelectedPresetIndex = 0;
                Assert.False(pedals.Brake.CanDeletePreset);

                pedals.Brake.SelectedPresetIndex = 1;
                // E12.4 (D4-1 residual): while the preset apply is in flight
                // (Changing/Refreshing) the preset LIST and delete are blocked
                // (selection would silently revert); restore in Ready per the
                // selected preset.
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (pedals.Session?.State != PedalLinkState.Changing &&
                       sw.ElapsedMilliseconds < 2000)
                {
                    PumpDispatcher(20);
                    Thread.Sleep(10);
                }
                Assert.Equal(PedalLinkState.Changing, pedals.Session?.State);
                Assert.False(pedals.Brake.PresetsEnabled);
                Assert.False(pedals.Brake.CanDeletePreset);

                link.Inject("OK");
                link.Inject(PedalTestDataUi.FullData());
                sw = System.Diagnostics.Stopwatch.StartNew();
                while (pedals.Session?.State != PedalLinkState.Ready &&
                       sw.ElapsedMilliseconds < 3000)
                {
                    PumpDispatcher(20);
                    Thread.Sleep(10);
                }
                Assert.Equal(PedalLinkState.Ready, pedals.Session?.State);
                Assert.True(pedals.Brake.PresetsEnabled);
                Assert.True(pedals.Brake.CanDeletePreset); // restored per selection

                // Leaving UserCurve disables preset controls (and delete) too.
                pedals.SelectCurveCommand.Execute("B0");
                Assert.False(pedals.Brake.PresetsEnabled);
                Assert.False(pedals.Brake.CanDeletePreset);

                session.Dispose();
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        });
    }

    /// <summary>E10-fix5: preset confirmations render compact (content height),
    /// not the fixed 250 DIP dialog height.</summary>
    [Fact]
    public void CompactConfirmDialog_ShrinksToContent()
    {
        StaTestHost.Run(() =>
        {
            var dialog = new ConfirmDialog("Удаление пресета", "Удалить пресет «Mine»?", "Удалить", "Отмена", compact: true);
            dialog.Show();
            Pump(250);
            Assert.True(dialog.ActualHeight < 250 && dialog.ActualHeight > 100,
                $"compact height={dialog.ActualHeight}");
            dialog.Close();
        });
    }

    [Fact]
    public void RenderPedalsPage_AndDialogs_SavePngs()
    {
        StaTestHost.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E10");
            Directory.CreateDirectory(dir);

            void Render(Window window, int w, int h, string file)
            {
                window.Show();
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(500),
                };
                timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                timer.Start();
                Dispatcher.PushFrame(frame);
                window.UpdateLayout();
                var target = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                target.Render(window);
                string path = Path.Combine(dir, file);
                using (var stream = File.Create(path))
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(target));
                    encoder.Save(stream);
                }

                Assert.True(new FileInfo(path).Length > 5000, $"render too small: {file}");
                window.Close();
            }

            foreach ((string lang, int w, int h) in new[] { ("ru", 1280, 720), ("en", 1920, 1032), ("ru", 1600, 900) })
            {
                var (vm, session, transport) = MakeReadyVm(lang);
                ConnectReady(session, transport, PedalTestDataUi.FullData());
                var window = new MainWindow { DataContext = vm, Width = w, Height = h };
                vm.NavigateCommand.Execute("pedals");
                Render(window, w, h, $"pedals-{lang}-{w}x{h}.png");

                var settings = new PedalsSettingsDialog(vm.Pedals);
                Render(settings, 580, 250, $"pedals-settings-{lang}.png");

                var cal = new CalibrationDialog(vm.Pedals, isGas: true, zeroKind: false);
                Render(cal, 540, 290, $"pedals-cal-gasmax-{lang}.png");
                session.Dispose();
            }
        });
    }

    /// <summary>E1 visual-regression guard: both pedal curve editors keep their
    /// spacing above the bottom action row at the minimum 1280x720 DIP client
    /// size; no button overlaps the graph or leaves the page bounds.</summary>
    [Fact]
    public void PedalsPage_MinWindow_BothEditorsAndBottomRows_DoNotOverlapOrClip()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm("ru");
            ConnectReady(session, transport, PedalTestDataUi.FullData());
            vm.NavigateCommand.Execute("pedals");
            var window = new MainWindow
            {
                DataContext = vm,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = 100,
                ShowInTaskbar = false,
            };
            window.Show();
            Pump(200);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            Pump(350);
            window.UpdateLayout();

            static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
            {
                int count = VisualTreeHelper.GetChildrenCount(root);
                for (int i = 0; i < count; i++)
                {
                    DependencyObject child = VisualTreeHelper.GetChild(root, i);
                    if (child is T match) yield return match;
                    foreach (T nested in Descendants<T>(child)) yield return nested;
                }
            }

            var page = Descendants<PedalsPage>(window).Single();
            Rect Bounds(FrameworkElement element)
            {
                Point origin = element.TransformToAncestor(page).Transform(new Point(0, 0));
                return new Rect(origin, new Size(element.ActualWidth, element.ActualHeight));
            }

            foreach ((string name, string channel) in new[] { ("BrakeEditor", "B"), ("GasEditor", "T") })
            {
                var editor = Descendants<FrameworkElement>(page).Single(e => e.Name == name);
                Rect editorRect = Bounds(editor);
                var rowButtons = Descendants<System.Windows.Controls.Button>(page)
                    .Where(b => string.Equals(b.CommandParameter as string, channel, StringComparison.Ordinal))
                    .ToList();
                Assert.True(rowButtons.Count >= 3, $"{name}: bottom-row buttons {rowButtons.Count}");
                foreach (var button in rowButtons)
                {
                    Rect buttonRect = Bounds(button);
                    Assert.False(editorRect.IntersectsWith(buttonRect),
                        $"{name}: button {button.Content} overlaps editor ({editorRect} vs {buttonRect})");
                    Assert.True(buttonRect.Top >= editorRect.Bottom + 6,
                        $"{name}: spacing {buttonRect.Top - editorRect.Bottom:F1} too small");
                    Assert.True(buttonRect.Left >= -0.5 && buttonRect.Right <= page.ActualWidth + 0.5
                        && buttonRect.Bottom <= page.ActualHeight + 0.5,
                        $"{name}: button outside page ({buttonRect}, page {page.ActualWidth}x{page.ActualHeight})");
                }
            }

            window.Close();
            session.Dispose();
        });
    }

    /// <summary>E8 I-2 regression: Retry from Preview must not surface the
    /// stale-preview error, and the new attempt's candidate must be accepted
    /// (auto-COMMIT). Before the fix the session-global preview flag stayed
    /// set, the baseline DATA after RETRY was reported as "ERR cal stale",
    /// the dialog entered Error and ignored the genuine candidate.</summary>
    [Fact]
    public void CalibrationDialog_RetryFromPreview_NoStaleError()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm();
            var link = ConnectReady(session, transport, PedalTestDataUi.FullData());
            var dialog = new CalibrationDialog(vm.Pedals, isGas: false, zeroKind: true);
            dialog.Show();
            Pump(250);

            string fullExtra(string extra, int cs = 2, int gen = 7, int zB = 0, int sB = 1500000)
                => $"DATA ver=2.0.0 proto=2.0.0 zB={zB} sB={sB} dB=2 cB=4 rawB=0 axB=0 rejB=0 " +
                   $"zT=0 sT=450000 dT=0 cT=0 rawT=0 axT=0 rejT=0 validB=1 validT=1 " +
                   $"customB=0,8192,16384,24576,32768,40960,49152,57344,65535 customT=0,8192,16384,24576,32768,40960,49152,57344,65535 " +
                   $"cs={cs} calapi=1 saved=1 known=3 maxknown=3 gen={gen} flash=0 rev=1{extra} szB=0 ssB=1500000 szT=0 ssT=450000 axmax=65535";

            uint LastQ(string prefix)
            {
                for (int i = link.Written.Length - 1; i >= 0; i--)
                {
                    if (link.Written[i].StartsWith(prefix, StringComparison.Ordinal) &&
                        uint.TryParse(link.Written[i].Split("q=")[^1], out uint q))
                        return q;
                }

                throw new InvalidOperationException($"no written line with prefix {prefix}");
            }

            void Click(string name)
                => ((System.Windows.Controls.Button)dialog.FindName(name)!)
                    .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

            Click("StartButton");
            link.Inject("OK op=CAL0_START ch=B a=1 q=1");
            Pump(100);
            link.Inject(fullExtra(" q=2 a=1"));
            link.Inject("CAL0_CANDIDATE B z=100 s=1499900 a=1");
            Pump(100);
            link.Inject("OK op=CAL0_COMMIT ch=B a=1 q=3 z=100 s=1499900 sz=100 ss=1499900");
            link.Inject(fullExtra(" q=4 a=1", zB: 100, sB: 1499900));
            Pump(100);
            var previewPanel = (FrameworkElement)dialog.FindName("PreviewPanel")!;
            Assert.Equal(Visibility.Visible, previewPanel.Visibility);

            Click("RetryButton");
            uint retryQ = LastQ("CAL0_RETRY B a=1 q=");
            link.Inject($"OK op=CAL0_RETRY ch=B a={retryQ} q={retryQ}");
            Pump(100);
            uint getQ = LastQ("GET q=");
            // Firmware restores the baseline effective config after RETRY.
            link.Inject(fullExtra($" q={getQ} a={retryQ}", zB: 0, sB: 1500000));
            Pump(150);

            var measureMark = (FrameworkElement)dialog.FindName("MeasureMark")!;
            Assert.Equal(Visibility.Collapsed, measureMark.Visibility);

            link.Inject($"CAL0_CANDIDATE B z=120 s=1499880 a={retryQ}");
            Pump(150);
            Assert.Contains(link.Written,
                w => w.StartsWith($"CAL0_COMMIT B a={retryQ} q=", StringComparison.Ordinal));

            dialog.Close();
            session.Dispose();
        });
    }

    [Fact]
    public void SavePreset_AtReadyWithoutPriorEdit_DoesNotToggleAvailabilityOrTouchDevice()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm("en");
            var link = ConnectReady(session, transport, PedalTestDataUi.FullData(cB: 4));
            Pump(100);
            var pedals = vm.Pedals;
            bool prompted = false;
            pedals.PromptNameOverride = _ => { prompted = true; return "ReadySaved"; };
            pedals.Brake.SelectedPresetIndex = 0;
            int commandFlagChanges = 0;
            int controlFlagChanges = 0;
            pedals.Brake.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PedalChannelViewModel.CommandsEnabled)) commandFlagChanges++;
                if (e.PropertyName == nameof(PedalChannelViewModel.ControlsEnabled)) controlFlagChanges++;
            };
            int written = link.Written.Length;

            pedals.SavePresetCommand.Execute("B");

            Assert.True(prompted);
            Assert.Contains(pedals.BrakeStore.Items, p => p.Name == "ReadySaved");
            Assert.Equal(1, pedals.Brake.SelectedPresetIndex);
            Assert.Equal(PedalLinkState.Ready, session.State);
            Assert.True(pedals.CanEdit);
            Assert.True(pedals.Brake.CommandsEnabled);
            Assert.True(pedals.Brake.ControlsEnabled);
            Assert.Equal(0, commandFlagChanges);
            Assert.Equal(0, controlFlagChanges);
            Assert.Equal(written, link.Written.Length);
            Assert.False(pedals.StatusIsError);
            Assert.NotEqual(pedals.Loc["Pedals_WaitApply"], pedals.StatusText);
            session.Dispose();
        });
    }

    /// <summary>E21.5r3 (v3.2 pattern): RESET visual availability follows
    /// ControlsAvailable through Ready -> Changing -> Refreshing -> Ready (no
    /// flicker), while the Ready-only CanEdit guard rejects RESET outside Ready
    /// with Pedals_WaitApply and no device command. FORMAT keeps CanEditCommands.</summary>
    [Fact]
    public void ResetAllButton_KeepsVisualAvailabilityDuringWriteFlight_FormatStaysReadyOnly()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm("en");
            var page = new PedalsPage { DataContext = vm };
            var pageHost = new Window { Content = page, Width = 1280, Height = 720 };
            var settings = new PedalsSettingsDialog(vm.Pedals);
            try
            {
                pageHost.Show();
                settings.Show();
                Pump(200);

                System.Windows.Controls.Button? FindButton(
                    DependencyObject root, System.Windows.Input.ICommand command)
                {
                    if (root is System.Windows.Controls.Button b && b.Command == command)
                        return b;
                    int count = VisualTreeHelper.GetChildrenCount(root);
                    for (int i = 0; i < count; i++)
                    {
                        if (FindButton(VisualTreeHelper.GetChild(root, i), command) is { } found)
                            return found;
                    }
                    return null;
                }

                var resetAll = FindButton(page, vm.Pedals.ResetAllCommand);
                var format = FindButton(settings, vm.Pedals.FormatCommand);
                Assert.NotNull(resetAll);
                Assert.NotNull(format);
                Assert.False(vm.Pedals.ControlsAvailable);
                Assert.False(vm.Pedals.CanEditCommands);
                Assert.False(resetAll!.IsEnabled);
                Assert.False(format!.IsEnabled);

                var link = ConnectReady(session, transport, PedalTestDataUi.FullData());
                Pump(150);
                Assert.True(vm.Pedals.CanEdit);
                Assert.True(vm.Pedals.CanEditCommands);
                Assert.True(vm.Pedals.ControlsAvailable);
                Assert.True(resetAll.IsEnabled);
                Assert.True(format.IsEnabled);

                void WaitForState(PedalLinkState expected)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (session.State != expected && sw.ElapsedMilliseconds < 5000)
                    {
                        PumpDispatcher(20);
                        Thread.Sleep(10);
                    }
                    Assert.Equal(expected, session.State);
                    Pump(100);
                }

                void AssertResetBlockedWithoutWrite()
                {
                    int written = link.Written.Length;
                    vm.Pedals.ResetAllCommand.Execute(null);
                    Assert.Equal(written, link.Written.Length);
                    Assert.DoesNotContain(link.Written, w => w == "RESET");
                    Assert.Equal(vm.Pedals.Loc["Pedals_WaitApply"], vm.Pedals.StatusText);
                    Assert.True(vm.Pedals.StatusIsError);
                }

                vm.Pedals.ResetCurveCommand.Execute("B");
                WaitForState(PedalLinkState.Changing);
                Assert.False(vm.Pedals.CanEdit);
                Assert.False(vm.Pedals.CanEditCommands);
                Assert.True(vm.Pedals.ControlsAvailable);
                Assert.True(resetAll.IsEnabled);
                Assert.False(format.IsEnabled);
                AssertResetBlockedWithoutWrite();

                link.Inject("OK");
                WaitForState(PedalLinkState.Refreshing);
                Assert.False(vm.Pedals.CanEdit);
                Assert.False(vm.Pedals.CanEditCommands);
                Assert.True(vm.Pedals.ControlsAvailable);
                Assert.True(resetAll.IsEnabled);
                Assert.False(format.IsEnabled);
                AssertResetBlockedWithoutWrite();

                link.Inject(PedalTestDataUi.FullData());
                WaitForState(PedalLinkState.Ready);
                Assert.True(vm.Pedals.CanEdit);
                Assert.True(vm.Pedals.CanEditCommands);
                Assert.True(vm.Pedals.ControlsAvailable);
                Assert.True(resetAll.IsEnabled);
                Assert.True(format.IsEnabled);
                Assert.DoesNotContain(link.Written, w => w == "RESET" || w == "FORMAT");
            }
            finally
            {
                settings.Close();
                pageHost.Close();
                session.Dispose();
            }
        });
    }

    /// <summary>v3.2: Save/Reset curve buttons visually follow ControlsEnabled
    /// (stable through the short Changing/Refreshing write flight) while the
    /// Ready-only CommandsEnabled/CanEdit guard still rejects conflicts with the
    /// existing Pedals_WaitApply status and sends no device command.</summary>
    [Fact]
    public void CurveEditAndReset_KeepSaveResetButtonsVisuallyEnabled_ConflictShowsWaitApply()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm("en");
            var link = ConnectReady(session, transport, PedalTestDataUi.FullData(cB: 4));
            Pump(100);
            vm.NavigateCommand.Execute("pedals");
            var window = new MainWindow { DataContext = vm, Width = 1600, Height = 900 };
            void WaitFor(Func<bool> condition, string what)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (!condition())
                {
                    if (sw.ElapsedMilliseconds > 5000) throw new TimeoutException(what);
                    PumpDispatcher(20);
                    Thread.Sleep(10);
                }
            }
            try
            {
                window.Show();
                Pump(300);
                window.UpdateLayout();

                PedalsPage? page = null;
                var stack = new Stack<DependencyObject>();
                stack.Push(window);
                while (stack.Count > 0)
                {
                    var node = stack.Pop();
                    if (node is PedalsPage p)
                    {
                        page = p;
                        break;
                    }
                    int count = VisualTreeHelper.GetChildrenCount(node);
                    for (int i = 0; i < count; i++) stack.Push(VisualTreeHelper.GetChild(node, i));
                }
                Assert.NotNull(page);

                string saveLabel = vm.Pedals.Loc["Page_Pedals_SavePreset"];
                string resetLabel = vm.Pedals.Loc["Page_Pedals_ResetCurve"];
                var buttons = new List<System.Windows.Controls.Button>();
                void Walk(DependencyObject d)
                {
                    if (d is System.Windows.Controls.Button b && b.Content is string s
                        && (s == saveLabel || s == resetLabel))
                    {
                        buttons.Add(b);
                    }
                    int count = VisualTreeHelper.GetChildrenCount(d);
                    for (int i = 0; i < count; i++) Walk(VisualTreeHelper.GetChild(d, i));
                }
                Walk(page!);
                Assert.Equal(4, buttons.Count);
                Assert.All(buttons, b => Assert.True(b.IsEnabled));

                // Curve point edit -> Changing/Refreshing write flight: Ready-only
                // CommandsEnabled drops, but the visual buttons stay enabled.
                Assert.True(vm.Pedals.TryCommitCurvePoint(false, 0, 1000));
                WaitFor(() => session.State == PedalLinkState.Changing, "curve write entered Changing");
                PumpDispatcher(60);
                Assert.False(vm.Pedals.Brake.CommandsEnabled);
                Assert.True(vm.Pedals.Brake.ControlsEnabled);
                Assert.All(buttons, b => Assert.True(b.IsEnabled));

                // Real conflict during the flight: existing status, no new write,
                // no preset prompt.
                int written = link.Written.Length;
                bool prompted = false;
                vm.Pedals.PromptNameOverride = _ => { prompted = true; return null; };
                vm.Pedals.ResetCurveCommand.Execute("B");
                Assert.Equal(vm.Pedals.Loc["Pedals_WaitApply"], vm.Pedals.StatusText);
                Assert.True(vm.Pedals.StatusIsError);
                Assert.Equal(written, link.Written.Length);
                vm.Pedals.SavePresetCommand.Execute("B");
                Assert.Equal(vm.Pedals.Loc["Pedals_WaitApply"], vm.Pedals.StatusText);
                Assert.False(prompted);
                Assert.Equal(written, link.Written.Length);

                link.Inject("OK");
                link.Inject(PedalTestDataUi.FullData(cB: 4));
                WaitFor(() => session.State == PedalLinkState.Ready, "ready after curve write");
                PumpDispatcher(80);
                Assert.True(vm.Pedals.Brake.CommandsEnabled);
                Assert.All(buttons, b => Assert.True(b.IsEnabled));

                // Reset curve from Ready: its own SET flight keeps buttons
                // visually stable (the reported flicker).
                vm.Pedals.ResetCurveCommand.Execute("B");
                WaitFor(() => session.State == PedalLinkState.Changing, "reset write entered Changing");
                PumpDispatcher(60);
                Assert.False(vm.Pedals.Brake.CommandsEnabled);
                Assert.True(vm.Pedals.Brake.ControlsEnabled);
                Assert.All(buttons, b => Assert.True(b.IsEnabled));

                link.Inject("OK");
                link.Inject(PedalTestDataUi.FullData());
                WaitFor(() => session.State == PedalLinkState.Ready, "ready after reset");
                PumpDispatcher(80);
                Assert.True(vm.Pedals.Brake.CommandsEnabled);
                Assert.All(buttons, b => Assert.True(b.IsEnabled));
            }
            finally
            {
                window.Close();
                session.Dispose();
            }
        });
    }

    /// <summary>E10 acceptance fix (replaces E8 I-9 expectation): while a write
    /// is in flight (Changing) the page stays VISUALLY enabled (no flicker);
    /// the Ready-only CanEdit command guard is unchanged. After the confirming
    /// DATA the value is applied and telemetry keeps flowing.</summary>
    [Fact]
    public void ControlsAvailability_VisibleDuringWriteFlight()
    {
        StaTestHost.Run(() =>
        {
            var (vm, session, transport) = MakeReadyVm();
            var link = ConnectReady(session, transport, PedalTestDataUi.FullData());
            Pump(100);
            Assert.True(vm.Pedals.Brake.ControlsEnabled);
            Assert.True(vm.Pedals.ControlsAvailable);
            Assert.True(vm.Pedals.CanEdit);

            vm.Pedals.Brake.Deadzone = 9;
            Thread.Sleep(500);
            session.ProcessTimersForTest();
            Assert.Equal(PedalLinkState.Changing, session.State);
            Pump(150);
            Assert.True(vm.Pedals.Brake.ControlsEnabled);
            Assert.True(vm.Pedals.Gas.ControlsEnabled);
            Assert.True(vm.Pedals.ControlsAvailable);
            Assert.False(vm.Pedals.CanEdit);

            link.Inject("OK");
            link.Inject(PedalTestDataUi.FullData(dB: 9));
            Pump(150);
            Assert.Equal(PedalLinkState.Ready, session.State);
            Assert.True(vm.Pedals.Brake.ControlsEnabled);
            Assert.Equal(9, vm.Pedals.Brake.Deadzone);

            link.Inject(PedalTestDataUi.Stream(axB: 5000));
            Pump(100);
            Assert.Equal(5000, vm.Pedals.Brake.Axis);

            session.Dispose();
        });
    }
}
