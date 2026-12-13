using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RacingHub.App.Localization;
using RacingHub.App.ViewModels;
using RacingHub.App.Views.Controls;
using RacingPedals.Core;

namespace RacingHub.App.Tests;

[Collection("WpfSta")]
public sealed class PedalBrakeCurveRegressionTests
{
    /// <summary>E10-fix1 #3 regression: with brake mode 2 on the controller, the
    /// editor must paint the Progressive curve (its CurveMode DP and displayed
    /// points), not a linear line the live marker then misses.</summary>
    [Fact]
    public void BrakeMode2_EditorReceivesModeAndProgressivePoints()
    {
        StaTestHost.Run(() =>
        {
            var transport = new FakePedalsTransport();
            var session = new PedalSession(transport, () => null, _ => { });
            var loc = new LocalizationService("ru");
            var vm = new MainViewModel(loc, "main", _ => { }, _ => { }, null, 15.0, _ => { }, pedalsSession: session);
            Assert.True(session.Connect("COM3"));
            var link = transport.LastLink!;
            link.Inject(PedalTestDataUi.FullData(cB: 2, axB: 20000));
            link.Inject("OK");
            Assert.Equal(PedalLinkState.Ready, session.State);
            Assert.Equal(2, vm.Pedals.Brake.CurveMode);
            int[] expected = PedalProtocol.PresetPoints(false, 2)!;
            Assert.True(PedalProtocol.SamePoints(vm.Pedals.Brake.EditorPoints, expected));

            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
            vm.NavigateCommand.Execute("pedals");
            window.Show();
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(600),
            };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
            window.UpdateLayout();

            var editors = new List<PedalCurveEditor>();
            var stack = new Stack<DependencyObject>();
            stack.Push(window);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (node is PedalCurveEditor editor) editors.Add(editor);
                int count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++) stack.Push(VisualTreeHelper.GetChild(node, i));
            }

            var brakeEditor = editors.Single(e => e.Points is not null);
            Assert.Equal(2, brakeEditor.CurveMode);
            var field = typeof(PedalCurveEditor)
                .GetField("_displayPoints", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            int[] display = (int[])field!.GetValue(brakeEditor)!;
            Assert.True(PedalProtocol.SamePoints(display, expected),
                $"display={string.Join(",", display)}");

            // Keep the render artifact for visual inspection.
            var target = new RenderTargetBitmap(1280, 800, 96, 96, PixelFormats.Pbgra32);
            target.Render(window);
            string dir = Path.Combine(Path.GetTempPath(), "RacingHubVerification-E10");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "pedals-brake-mode2.png");
            using (var stream = File.Create(path))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(target));
                encoder.Save(stream);
            }

            window.Close();
            session.Dispose();
        });
    }
}
