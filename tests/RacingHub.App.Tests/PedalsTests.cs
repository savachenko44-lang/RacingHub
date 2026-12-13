using System.Collections.Concurrent;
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
        int cs = 1, int maxknown = 3, int cB = 4, int validB = 1, int axB = 0,
        string customB = "0,8192,16384,24576,32768,40960,49152,57344,65535")
        => $"DATA ver=2.0.0 proto=2.0.0 zB=0 sB=1500000 dB=2 cB={cB} rawB=0 axB={axB} rejB=0 " +
           $"zT=0 sT=450000 dT=0 cT=0 rawT=0 axT=0 rejT=0 validB={validB} validT=1 " +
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
        var vm = new MainViewModel(loc, "main", _ => { }, _ => { }, null, 15.0, _ => { }, pedalsSession: session);
        return (vm, session, transport);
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
    /// template (with hover overlay) instead of the default Aero template.</summary>
    [Fact]
    public void ImplicitButtonStyle_HasHoverOverlayTemplate()
    {
        StaTestHost.Run(() =>
        {
            var button = new System.Windows.Controls.Button { Content = "X" };
            button.ApplyTemplate();
            Assert.NotNull(button.Template);
            var overlay = button.Template.FindName("HoverOverlay", button) as System.Windows.Shapes.Rectangle;
            Assert.NotNull(overlay);
            Assert.Equal(0.0, overlay.Opacity);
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
                Assert.True(pedals.Brake.CanDeletePreset);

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
}
