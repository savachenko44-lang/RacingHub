using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using RacingHub.App.Localization;
using RacingHub.App.ViewModels;
using RacingHub.App.Views.Controls;
using RacingPedals.Core;

namespace RacingHub.App.Tests;

/// <summary>E10-fix2 #3 regression: after a curve-mode switch settles, repeated
/// STREAM frames with unchanged values must not re-render the curve editor
/// (marker-pixel-aware invalidation), and the mode must never revert.</summary>
[Collection("WpfSta")]
public sealed class PedalSwitchFlickerRegressionTests
{
    private sealed class AutoLink(string port) : IPedalLink
    {
        private readonly ConcurrentQueue<string> _written = new();
        private int _closedRaised;

        public string PortName { get; } = port;
        public bool IsOpen { get; private set; } = true;
        public event EventHandler<string>? LineReceived;
        public event EventHandler? Closed;
        public string[] Written => _written.ToArray();
        public Func<string, string?>? Responder { get; set; }

        public bool WriteLine(string line)
        {
            if (!IsOpen) return false;
            _written.Enqueue(line);
            string? reply = Responder?.Invoke(line);
            if (reply is not null)
                ThreadPool.QueueUserWorkItem(_ => LineReceived?.Invoke(this, reply));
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

    private sealed class AutoTransport : IPedalsTransport
    {
        public AutoLink? LastLink { get; private set; }
        public IReadOnlyList<string> GetPortNames() => ["COM3"];
        public IReadOnlyList<string> FindCandidatePorts() => ["COM3"];

        public IPedalLink Open(string portName)
        {
            LastLink = new AutoLink(portName);
            return LastLink;
        }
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
    public void CurveSwitch_Settled_NoExtraRendersOnConstantStream()
    {
        StaTestHost.Run(() =>
        {
            var transport = new AutoTransport();
            var session = new PedalSession(transport, () => null, _ => { });
            var loc = new LocalizationService("ru");
            var vm = TestVms.Create(loc, "main", _ => { }, _ => { }, null, 15.0, _ => { }, pedalsSession: session);
            session.Start();

            Assert.True(session.Connect("COM3"));
            var link = transport.LastLink!;
            link.Inject(PedalTestDataUi.FullData(cB: 4, axB: 1000));
            link.Inject("OK");
            Assert.Equal(PedalLinkState.Ready, session.State);
            // Arm the SET/GET auto-responder only after the manual handshake.
            link.Responder = line => line.StartsWith("SET ", StringComparison.Ordinal) ? "OK"
                : line == "GET" ? PedalTestDataUi.FullData(cB: 2, axB: 2000)
                : null;

            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
            window.Show();
            for (int i = 0; i < 4; i++)
            {
                link.Inject(PedalTestDataUi.Stream(axB: 1000));
                Pump(100);
            }
            vm.NavigateCommand.Execute("pedals");
            for (int i = 0; i < 3; i++)
            {
                link.Inject(PedalTestDataUi.Stream(axB: 1000));
                Pump(100);
            }
            window.UpdateLayout();

            var editors = new List<PedalCurveEditor>();
            var stack = new Stack<DependencyObject>();
            stack.Push(window);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (node is PedalCurveEditor ed) editors.Add(ed);
                int count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++) stack.Push(VisualTreeHelper.GetChild(node, i));
            }

            var editor = editors.FirstOrDefault(e => e.Points is not null);
            Assert.True(editor is not null,
                $"editors={editors.Count} " + string.Join(";", editors.Select(e => $"mode={e.CurveMode} pts={(e.Points is null ? "null" : e.Points.Length)} vis={e.Visibility} actual={e.ActualWidth}x{e.ActualHeight}")) +
                $" pageVis={vm.SelectedPageKey} ever={vm.IsPedalsEverVisible} snapCompat={session.Snapshot?.CompatibleReceived} state={session.State}");
            Assert.True(vm.Pedals.Brake.CurveMode == 4,
                $"mode={vm.Pedals.Brake.CurveMode} snapCurve={session.Snapshot?.Brake.Curve} state={session.State} written=[{string.Join(";", link.Written)}]");

            vm.Pedals.SelectCurveCommand.Execute("B2");
            Assert.Equal(2, vm.Pedals.Brake.CurveMode);

            // E10-fix3 #2: the live marker must never disappear during the
            // whole settings-change cycle (debounce/ApplyPending, SET flight,
            // ACK/DATA confirmation), not only after settling.
            var markerMethod = typeof(PedalCurveEditor).GetMethod(
                "MarkerPixelKey", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.NotNull(markerMethod);
            var missingAt = new List<string>();
            bool sawPending = false;
            void Sample(string phase)
            {
                if (session.ApplyPending) sawPending = true;
                if (markerMethod!.Invoke(editor, null) is null)
                    missingAt.Add($"{phase} (pending={session.ApplyPending}, state={session.State})");
            }

            Sample("after-click");

            // Debounce (400 ms) + SET/OK/GET/DATA confirmation cycle, with
            // constant STREAM traffic keeping the session telemetry fresh.
            for (int i = 0; i < 9; i++)
            {
                link.Inject(PedalTestDataUi.Stream(axB: 2000));
                Pump(100);
                Sample($"t+{(i + 1) * 100}ms");
            }

            Assert.True(sawPending, "test never sampled the ApplyPending window");
            Assert.True(missingAt.Count == 0, "live marker disappeared at: " + string.Join(", ", missingAt));
            Assert.Equal(PedalLinkState.Ready, session.State);
            Assert.Equal(2, vm.Pedals.Brake.CurveMode);

            // Constant STREAM values: marker does not move, editor must not redraw.
            link.Inject(PedalTestDataUi.Stream(axB: 2000));
            Pump(150);
            int renders = editor!.RenderCountForTest;
            for (int i = 0; i < 5; i++)
            {
                link.Inject(PedalTestDataUi.Stream(axB: 2000));
                Pump(120);
            }

            Assert.Equal(2, vm.Pedals.Brake.CurveMode);
            Assert.True(editor.RenderCountForTest == renders,
                $"editor re-rendered {editor.RenderCountForTest - renders} times on constant STREAM frames");

            window.Close();
            session.Dispose();
        });
    }
}
