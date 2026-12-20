using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using FFBeast.Core.Session;
using RacingHub.App.Localization;
using RacingHub.App.Settings;
using RacingHub.App.ViewModels;
using RacingPedals.Core;

namespace RacingHub.App.Tests;

/// <summary>
/// E17.5 test isolation: every MainViewModel/PedalsViewModel created through
/// <see cref="TestVms"/> receives explicit temporary paths for all file
/// stores (presets, pedal curves) and never resolves the real user profile
/// (%LOCALAPPDATA%\RacingHub). Update checks use the existing
/// UpdateCheckService.HandlerOverride test seam so no test touches the network.
/// </summary>
internal static class TestIsolation
{
    private sealed class IsolatingUpdateHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{}"),
            });
    }

    private static readonly object TempGate = new();
    private static readonly List<string> TempDirectories = [];
    private static readonly HttpMessageHandler DefaultUpdateHandler = new IsolatingUpdateHandler();

    [ModuleInitializer]
    internal static void Initialize()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupTempDirectories();
        UpdateCheckService.HandlerOverride ??= DefaultUpdateHandler;
    }

    internal static void EnsureUpdateCheckIsolated()
    {
        // Keep a handler installed by the test itself (E12/E84 fake GitHub API);
        // otherwise install the shared offline 404 handler.
        UpdateCheckService.HandlerOverride ??= DefaultUpdateHandler;
    }

    internal static string CreateTempDirectory(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        lock (TempGate)
        {
            TempDirectories.Add(dir);
        }

        return dir;
    }

    internal static void CleanupTempDirectories()
    {
        string[] dirs;
        lock (TempGate)
        {
            dirs = [.. TempDirectories];
            TempDirectories.Clear();
        }

        foreach (string dir in dirs)
        {
            DeleteDirectory(dir);
        }
    }

    internal static void DeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup only.
        }
    }
}

internal static class TestVms
{
    [ThreadStatic]
    private static List<MainViewModel>? _createdOnThread;

    internal static void CleanupTimersForCurrentThread()
    {
        List<MainViewModel>? vms = _createdOnThread;
        if (vms is null)
        {
            return;
        }

        _createdOnThread = null;
        foreach (MainViewModel vm in vms)
        {
            try { vm.StopTimersForTests(); } catch { }
        }
    }

    internal static MainViewModel Create(
        LocalizationService localization,
        string selectedPageKey,
        Action<string> saveSelectedPage,
        Action<string> saveLanguage,
        FFBeastSession? session = null,
        double motorMaxTorqueNm = 15.0,
        Action<double>? saveMotorTorque = null,
        Func<bool>? confirmDfu = null,
        PresetStore? presetStore = null,
        PedalSession? pedalsSession = null,
        AppSettings? initialAppSettings = null,
        Func<string, bool, bool>? saveAppSetting = null,
        Func<string?, string?, int?, bool>? saveWheelCenterAssignments = null,
        Func<IReadOnlyList<GameEntry>, bool>? saveGames = null)
    {
        TestIsolation.EnsureUpdateCheckIsolated();
        string dir = TestIsolation.CreateTempDirectory("RacingHubTestVm");
        string pedalDir = Path.Combine(dir, "pedals");
        Directory.CreateDirectory(pedalDir);
        string presetsPath = Path.Combine(dir, "presets.json");
        string brakePath = Path.Combine(pedalDir, "curves-brake.txt");
        string gasPath = Path.Combine(pedalDir, "curves-throttle.txt");
        PresetStore store = presetStore ?? new PresetStore(presetsPath);
        var vm = new MainViewModel(
            localization,
            selectedPageKey,
            saveSelectedPage,
            saveLanguage,
            session,
            motorMaxTorqueNm,
            saveMotorTorque,
            confirmDfu,
            store,
            pedalsSession,
            initialAppSettings,
            saveAppSetting,
            saveWheelCenterAssignments,
            saveGames,
            brakePresetPath: brakePath,
            gasPresetPath: gasPath);
        // E18.4: never let a VM test open the real modal consent window; tests
        // that exercise binding/Power Limit consent override this fake.
        vm.ConsentDialogProvider = _ => new ConsentDialogResult(
            Cancelled: true, GrantConsent: false, Error: null);
        // E21.1 D-04: auto-apply fails closed when the host did not expose the
        // blocking-dialog check; tests default to "no dialog open".
        vm.HasBlockingDialogProvider = () => false;
        (_createdOnThread ??= []).Add(vm);
        return vm;
    }

    internal static PedalsViewModel CreatePedals(LocalizationService localization, PedalSession? session)
    {
        TestIsolation.EnsureUpdateCheckIsolated();
        string dir = TestIsolation.CreateTempDirectory("RacingHubTestPedals");
        string pedalDir = Path.Combine(dir, "pedals");
        Directory.CreateDirectory(pedalDir);
        return new PedalsViewModel(
            localization,
            session,
            Path.Combine(pedalDir, "curves-brake.txt"),
            Path.Combine(pedalDir, "curves-throttle.txt"));
    }
}
