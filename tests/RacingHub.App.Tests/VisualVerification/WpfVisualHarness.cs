using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FFBeast.Core.Models;
using FFBeast.Core.Protocol;
using FFBeast.Core.Session;
using RacingHub.App.Localization;
using RacingHub.App.ViewModels;
using RacingHub.App.Views;
using RacingPedals.Core;

namespace RacingHub.App.Tests.VisualVerification;

internal enum VisualLicense
{
    Light,
    Pro,
}

internal sealed record VisualScenario(
    VisualLicense License,
    string Language,
    string PageKey,
    string? BaseTab,
    int WidthDip = 1280,
    int HeightDip = 720,
    double OutputScale = 1.0,
    string Stage = "E4",
    string? FileName = null,
    Action<MainViewModel>? Configure = null,
    string? PeripheryTab = null,
    bool Disconnected = false,
    bool WithPedals = false,
    int? PedalBrakePercent = null,
    int? PedalGasPercent = null,
    Action<FakeHidChannel>? ConfigureChannel = null,
    string? ProfilesTab = null,
    RacingHub.App.Settings.AppSettings? InitialSettings = null);

internal sealed class VisualRenderContext : IDisposable
{
    internal VisualRenderContext(
        VisualScenario scenario,
        MainWindow window,
        MainViewModel vm,
        FFBeastSession session,
        FakeHidChannel channel,
        string outputDirectory)
    {
        Scenario = scenario;
        Window = window;
        Vm = vm;
        Session = session;
        Channel = channel;
        OutputDirectory = outputDirectory;
    }

    public VisualScenario Scenario { get; }
    public MainWindow Window { get; }
    public MainViewModel Vm { get; }
    public FFBeastSession Session { get; }
    public FakeHidChannel Channel { get; }
    public string OutputDirectory { get; }

    public void Dispose() => Session.Dispose();
}

internal sealed record VisualRenderResult(
    string FilePath,
    int PixelWidth,
    int PixelHeight,
    int FileSizeBytes);

/// <summary>
/// E4+ reusable WPF visual-verification harness. Rendering runs exclusively
/// against the test-only fake HID channel (both Light and PRO are simulated
/// by <see cref="FakeHidChannel"/>); no real device, firmware or license is
/// touched and no license switch is added to the product UI. The VM is
/// created through <see cref="TestVms"/> with explicit temporary paths.
/// </summary>
internal static class WpfVisualHarness
{
    public static VisualRenderResult Render(
        VisualScenario scenario,
        Action<VisualRenderContext>? inspect = null)
    {
        _ = StaTestHost.EnsureApplication();
        string outputDirectory = TestIsolation.CreateTempDirectory(
            "RacingHubVerification-" + scenario.Stage);
        Directory.CreateDirectory(outputDirectory);

        FFBeastSession? session = null;
        PedalSession? pedalsSession = null;
        MainViewModel? vm = null;
        MainWindow? window = null;
        VisualRenderContext? context = null;
        try
        {
            var channel = new FakeHidChannel(registered: scenario.License == VisualLicense.Pro);
            scenario.ConfigureChannel?.Invoke(channel);
            session = new FFBeastSession(new FakeHidTransport(channel));
            if (!scenario.Disconnected && !session.Connect())
            {
                throw new InvalidOperationException(
                    $"Fake {scenario.License} session failed to connect: {session.LastConnectError}");
            }

            FakePedalsTransport? pedalsTransport = null;
            FakePedalLink? pedalLink = null;
            if (scenario.WithPedals)
            {
                pedalsTransport = new FakePedalsTransport();
                pedalsSession = new PedalSession(pedalsTransport, () => null, _ => { });
            }

            vm = TestVms.Create(
                new LocalizationService(scenario.Language),
                "main",
                _ => { },
                _ => { },
                session,
                pedalsSession: pedalsSession,
                initialAppSettings: scenario.InitialSettings);
            scenario.Configure?.Invoke(vm);
            if (scenario.WithPedals)
            {
                if (!pedalsSession!.Connect("COM3"))
                {
                    throw new InvalidOperationException("Fake pedal session failed to connect");
                }

                pedalLink = pedalsTransport!.LastLink!;
                pedalLink.Inject(PedalTestDataUi.FullData());
                pedalLink.Inject("OK");
                if (pedalsSession.State != RacingPedals.Core.PedalLinkState.Ready)
                {
                    throw new InvalidOperationException(
                        $"Fake pedal session not Ready: {pedalsSession.State}");
                }
            }

            if (!scenario.Disconnected)
            {
                vm.ShowSnapshot(session.Snapshot);
            }

            if (string.Equals(scenario.PageKey, "main", StringComparison.Ordinal))
            {
                FeedDeterministicTelemetry(vm, session, scenario.License);
            }

            window = new MainWindow
            {
                DataContext = vm,
                Width = scenario.WidthDip,
                Height = scenario.HeightDip,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 40,
                Top = 40,
                ShowInTaskbar = false,
            };

            context = new VisualRenderContext(scenario, window, vm, session, channel, outputDirectory);
            window.Show();
            vm.NavigateCommand.Execute(scenario.PageKey);
            if (string.Equals(scenario.PageKey, "base-settings", StringComparison.Ordinal)
                && !string.IsNullOrEmpty(scenario.BaseTab))
            {
                vm.SelectBaseTabCommand.Execute(scenario.BaseTab);
            }

            if (string.Equals(scenario.PageKey, "periphery", StringComparison.Ordinal)
                && !string.IsNullOrEmpty(scenario.PeripheryTab))
            {
                vm.Periphery.SelectedTab = scenario.PeripheryTab;
            }

            if (string.Equals(scenario.PageKey, "profiles", StringComparison.Ordinal)
                && !string.IsNullOrEmpty(scenario.ProfilesTab))
            {
                vm.SelectProfilesTabCommand.Execute(scenario.ProfilesTab);
            }

            PumpMs(200);
            if (scenario.WithPedals && (scenario.PedalBrakePercent is not null || scenario.PedalGasPercent is not null))
            {
                int brakeAxis = PercentToAxis(scenario.PedalBrakePercent ?? 0);
                int gasAxis = PercentToAxis(scenario.PedalGasPercent ?? 0);
                pedalLink!.Inject(
                    $"STREAM rawB=0 axB={brakeAxis} rawT=0 axT={gasAxis} validB=1 validT=1 zB=0 zT=0");
            }

            PumpMs(450);
            window.UpdateLayout();
            inspect?.Invoke(context);

            double scale = scenario.OutputScale;
            int pixelWidth = (int)Math.Round(scenario.WidthDip * scale);
            int pixelHeight = (int)Math.Round(scenario.HeightDip * scale);
            var target = new RenderTargetBitmap(
                pixelWidth,
                pixelHeight,
                96.0 * scale,
                96.0 * scale,
                PixelFormats.Pbgra32);
            target.Render(window);

            string fileName = scenario.FileName ?? DefaultFileName(scenario);
            string path = Path.Combine(outputDirectory, fileName);
            using (var stream = File.Create(path))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(target));
                encoder.Save(stream);
            }

            long length = new FileInfo(path).Length;
            if (length <= 5000)
            {
                throw new InvalidOperationException($"Render too small ({length} bytes): {path}");
            }

            return new VisualRenderResult(path, pixelWidth, pixelHeight, (int)length);
        }
        finally
        {
            try { window?.Close(); } catch { }
            try { vm?.Dispose(); } catch { }
            try { pedalsSession?.Dispose(); } catch { }
            try
            {
                if (context is not null)
                {
                    context.Dispose();
                }
                else
                {
                    session?.Dispose();
                }
            }
            catch
            {
                // best effort
            }
        }
    }

    public static string DefaultFileName(VisualScenario scenario)
    {
        string license = scenario.License == VisualLicense.Pro ? "pro" : "light";
        string page = scenario.PageKey == "base-settings" && scenario.BaseTab is not null
            ? scenario.BaseTab
            : scenario.PageKey;
        string tab = page == "periphery" && scenario.PeripheryTab is not null
            ? "-" + scenario.PeripheryTab + (scenario.Disconnected ? "-disconnected" : string.Empty)
            : page == "profiles" && scenario.ProfilesTab is not null
                ? "-" + scenario.ProfilesTab + (scenario.Disconnected ? "-disconnected" : string.Empty)
                : page == "pedals" && scenario.WithPedals
                    ? $"-b{scenario.PedalBrakePercent ?? 0}-g{scenario.PedalGasPercent ?? 0}"
                    : scenario.Disconnected ? "-disconnected" : string.Empty;
        string stage = scenario.Stage.ToLowerInvariant();
        return $"{stage}-{license}-{scenario.Language}-{page}{tab}-{scenario.WidthDip}x{scenario.HeightDip}.png";
    }

    private static int PercentToAxis(int percent)
        => (int)Math.Round(Math.Clamp(percent, 0, 100) / 100.0 * 65535.0);

    private static void FeedDeterministicTelemetry(
        MainViewModel vm,
        FFBeastSession session,
        VisualLicense license)
    {
        var state = new DeviceState
        {
            FirmwareVersion = new FirmwareVersion(1, 26, 1, 1),
            IsRegistered = license == VisualLicense.Pro,
            PositionRaw = 2500,
            TorqueRaw = 3200,
        };
        Guid generation = session.CurrentGeneration;
        DateTimeOffset origin = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < 120; i++)
        {
            short torque = (short)(2200 + Math.Sin(i / 9.0) * 1400);
            vm.ApplyTelemetry(
                new DeviceState
                {
                    FirmwareVersion = state.FirmwareVersion,
                    IsRegistered = state.IsRegistered,
                    PositionRaw = (short)(1600 + Math.Sin(i / 13.0) * 900),
                    TorqueRaw = torque,
                },
                origin.AddMilliseconds(20 * i),
                generation);
        }

        vm.ApplyTelemetry(state, origin.AddMilliseconds(20 * 121), generation);
        vm.RefreshLiveValues();
    }

    private static void PumpMs(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(ms),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
