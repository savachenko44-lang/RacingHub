using System.Windows;
using FFBeast.Core.Session;
using FFBeast.HidSharpTransport;
using RacingHub.App.Localization;
using RacingPedals.Core;
using RacingPedals.SerialTransport;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;

namespace RacingHub.App;

/// <summary>
/// E8.1 composition root: settings -> localization -> view model -> shell window.
/// High Contrast picks the system-color dictionary under the same keys (Q9).
/// </summary>
public partial class App : Application
{
    private FFBeastSession? _session;
    private CancellationTokenSource? _sessionLoopCts;
    private PedalSession? _pedalsSession;
    private CancellationTokenSource? _pedalsLoopCts;
    private SingleInstanceGuard? _singleInstance;

    public LocalizationService Localization { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Fix5-fix1: exactly one Racing Hub process per session, across all
        // builds. A second launch activates the existing window and exits
        // before any window/session/HID activity (no concurrent
        // deferred-state access). Order: window/process check first (covers
        // pre-guard builds already running), then the named mutex (covers
        // simultaneous guard-build launches before any window exists).
        if (ExistingInstanceFinder.TryActivateExisting())
        {
            Shutdown();
            return;
        }
        if (!SingleInstanceGuard.TryAcquire(out SingleInstanceGuard? guard))
        {
            SingleInstanceGuard.SignalExisting();
            Shutdown();
            return;
        }
        _singleInstance = guard;

        base.OnStartup(e);

        AppSettings settings = AppSettingsStore.Load();
        var localization = new LocalizationService(settings.Language);
        Localization = localization;

        var colorsUri = new Uri(
            SystemParameters.HighContrast
                ? "pack://application:,,,/Resources/ColorsHC.xaml"
                : "pack://application:,,,/Resources/Colors.xaml",
            UriKind.Absolute);
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = colorsUri });
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Resources/Typography.xaml", UriKind.Absolute),
        });
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Resources/Geometry.xaml", UriKind.Absolute),
        });
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Resources/Controls.xaml", UriKind.Absolute),
        });

        // RACINGHUB_NO_AUTOCONNECT=1: start with no HID session at all (strict
        // smoke without a physical base; never touches the device).
        // Unset in normal use.
        bool noAutoConnect = Environment.GetEnvironmentVariable("RACINGHUB_NO_AUTOCONNECT") == "1";
        _session = noAutoConnect ? null : new FFBeastSession(new HidSharpTransport());
        // E10: pedals are an independent module with its own session/loop;
        // the no-autoconnect smoke switch disables both branches.
        _pedalsSession = noAutoConnect ? null : new PedalSession(
            new SerialPedalsTransport(),
            () => settings.PedalsLastPortName,
            port =>
            {
                settings.PedalsLastPortName = port;
                AppSettingsStore.Save(settings);
            });
        var viewModel = new MainViewModel(
            localization,
            // NAV-01: always start on Home; the saved page is ignored and page
            // changes are not persisted (window/language settings still are).
            StartupNavigation.ResolveInitialPage(settings.SelectedPage),
            _ => { },
            language =>
            {
                settings.Language = language;
                AppSettingsStore.Save(settings);
            },
            _session,
            settings.MotorMaxTorqueNm,
            motorTorque =>
            {
                settings.MotorMaxTorqueNm = motorTorque;
                AppSettingsStore.Save(settings);
            },
            pedalsSession: _pedalsSession);

        if (_session is not null)
        {
            _sessionLoopCts = new CancellationTokenSource();
            _ = _session.RunReconnectLoopAsync(_sessionLoopCts.Token);
        }

        if (_pedalsSession is not null)
        {
            _pedalsSession.Start();
            _pedalsLoopCts = new CancellationTokenSource();
            _ = _pedalsSession.RunReconnectLoopAsync(_pedalsLoopCts.Token);
        }

        var window = new MainWindow
        {
            DataContext = viewModel,
        };
        window.ApplyWindowSettings(settings);
        window.Closing += (_, _) =>
        {
            window.CaptureWindowSettings(settings);
            AppSettingsStore.Save(settings);
        };

        MainWindow = window;
        window.Show();

        _singleInstance?.Listen(() =>
            Dispatcher.BeginInvoke(new Action(ActivateMainWindow)));
    }

    /// <summary>Raised when a second launch asked this instance to come forward.</summary>
    private void ActivateMainWindow()
    {
        if (MainWindow is not { } window)
        {
            return;
        }
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }
        window.Activate();
        window.Focus();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _sessionLoopCts?.Cancel();
        _session?.Dispose();
        _sessionLoopCts?.Dispose();
        _pedalsLoopCts?.Cancel();
        _pedalsSession?.Dispose();
        _pedalsLoopCts?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
