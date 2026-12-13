using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FFBeast.Core.Diagnostics;
using FFBeast.Core.Transport;
using HidSharp;

namespace FFBeast.Probe.Minimal;

/// <summary>
/// E5.1 minimal host: real HidSharp adapters + console rendering. Core logic lives in
/// <see cref="MinimalProbeCore"/> (testable via IMinimalEnvironment seam).
/// Read-only: one 0x25 GetFeature, no writes, no reader, no watcher, no retry.
/// </summary>
internal static class Program
{
    private const int ExitSuccess = MinimalProbeCore.ExitSuccess;
    private const int ExitUsage = 64;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 1 && args[0] is "--help" or "-h" or "/?")
        {
            PrintUsage();
            return ExitSuccess;
        }

        if (!MinimalCommandLine.TryParse(args, out var options, out var error))
        {
            Console.Error.WriteLine(error);
            PrintUsage();
            return ExitUsage;
        }

        var log = new ProbeDiagnosticLog();
        var swAll = Stopwatch.StartNew();

        Console.WriteLine("FFBeast Minimal Probe (E5.1) - read-only 0x25 diagnostic. No writes.");
        Console.WriteLine($"Bounds: enumerate={options.EnumerateTimeout.TotalSeconds:0.###}s open={options.OpenTimeout.TotalSeconds:0.###}s feature={options.FeatureTimeout.TotalSeconds:0.###}s close={options.CloseTimeout.TotalSeconds:0.###}s");

        MinimalProbeResult result;
        try
        {
            result = await MinimalProbeCore.RunOnceAsync(options, new RealMinimalEnvironment(), log).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Minimal probe aborted: {ex.GetType().Name}");
            FlushDiag(log, options.DiagnosticLogPath);
            return MinimalProbeCore.ExitFailure;
        }
        result = result with { Elapsed = swAll.Elapsed, Diagnostic = log.Snapshot() };

        PrintResult(result);
        FlushDiag(log, options.DiagnosticLogPath);

        if (result.ExitCode != ExitSuccess)
        {
            Console.Error.WriteLine("STOP: do not retry or reopen automatically. If release is not confirmed, further hardware runs are forbidden until a separate decision.");
        }
        return result.ExitCode;
    }

    private static void FlushDiag(ProbeDiagnosticLog log, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            File.WriteAllText(path, log.ToJsonLines(), new UTF8Encoding(false));
            Console.WriteLine($"Diagnostic log: {path}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Diagnostic log write failed: {ex.GetType().Name}");
        }
    }

    private static void PrintResult(MinimalProbeResult r)
    {
        Console.WriteLine();
        Console.WriteLine($"Outcome: {r.Outcome}");
        Console.WriteLine($"Message: {r.Message}");
        Console.WriteLine($"ReleaseConfirmed: {r.ReleaseConfirmed}");
        Console.WriteLine($"PhysicalOpCompleted: {r.PhysicalOpCompleted}");
        if (r.FirmwareVersion is not null) Console.WriteLine($"FirmwareVersion: {r.FirmwareVersion}");
        if (r.IsRegistered.HasValue) Console.WriteLine($"IsRegistered: {r.IsRegistered.Value}");
        if (r.DeviceFingerprint is not null) Console.WriteLine($"Device: path~{r.DeviceFingerprint}");
        if (!string.IsNullOrWhiteSpace(r.ReleaseNote)) Console.WriteLine($"ReleaseNote: {r.ReleaseNote}");
        if (r.BufferAllocatedLength.HasValue)
            Console.WriteLine($"BufferAllocatedLength: {r.BufferAllocatedLength.Value} (allocated; transferred length unavailable via void HidSharp GetFeature; lengthCheckAvailable={r.LengthCheckAvailable})");
        Console.WriteLine($"ElapsedMs: {r.Elapsed.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture)}");
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage: FFBeast.Probe.Minimal [--enumerate-timeout-seconds N] [--open-timeout-seconds N] [--feature-timeout-seconds N] [--close-timeout-seconds N] [--diag-log PATH]");
        Console.WriteLine("Read-only: opens vendor interface, reads one 0x25 feature report, closes. No writes, no retry.");
        Console.WriteLine("Length honesty: HidSharp GetFeature is void; transferred length is unavailable. Only allocated length, caps, Report ID and decode are checked.");
    }

    private sealed class RealMinimalEnvironment : IMinimalEnvironment
    {
        public Task<IReadOnlyList<IMinimalCandidate>> EnumerateAsync()
            => Task.Run<IReadOnlyList<IMinimalCandidate>>(() => EnumerateStrict());

        private static List<IMinimalCandidate> EnumerateStrict()
        {
            return DeviceList.Local.GetHidDevices()
                .Where(d => d.VendorID == HidTransportConstants.VendorId && d.ProductID == HidTransportConstants.ProductId)
                .Select(d => (IMinimalCandidate)new RealCandidate(d))
                .Where(c => c.IsStrict)
                .ToList();
        }
    }

    private sealed class HidStreamAdapter(HidStream stream) : IMinimalStream
    {
        public void GetFeature(Span<byte> buffer)
        {
            byte[] copy = buffer.ToArray();
            stream.GetFeature(copy);
            copy.AsSpan().CopyTo(buffer);
        }

        public void Dispose() => stream.Dispose();
    }

    private sealed class RealCandidate : IMinimalCandidate
    {
        private readonly HidDevice _device;

        public RealCandidate(HidDevice device)
        {
            _device = device;
            VendorId = device.VendorID;
            ProductId = device.ProductID;
            DevicePath = device.DevicePath ?? string.Empty;
            Fingerprint = FingerprintPath(DevicePath);
            MaxInput = SafeLength(() => device.GetMaxInputReportLength());
            MaxOutput = SafeLength(() => device.GetMaxOutputReportLength());
            MaxFeature = SafeLength(() => device.GetMaxFeatureReportLength());
            try
            {
                var rd = device.GetReportDescriptor();
                var usages = rd?.DeviceItems?.SelectMany(i => i.Usages.GetAllValues()).Select(u => (int)u).Distinct().ToList() ?? new List<int>();
                UsagePage = usages.Count > 0 ? (usages[0] >> 16) & 0xFFFF : 0;
                Usage = usages.Count > 0 ? usages[0] & 0xFFFF : 0;
            }
            catch
            {
                UsagePage = 0;
                Usage = 0;
            }
            IsStrict = VendorId == HidTransportConstants.VendorId
                && ProductId == HidTransportConstants.ProductId
                && UsagePage == HidTransportConstants.VendorUsagePage
                && Usage == HidTransportConstants.VendorUsage
                && MaxInput == HidTransportConstants.ApiBufferLength
                && MaxOutput == HidTransportConstants.ApiBufferLength
                && MaxFeature == HidTransportConstants.ApiBufferLength;
        }

        public int VendorId { get; }
        public int ProductId { get; }
        public string DevicePath { get; }
        public string Fingerprint { get; }
        public int MaxInput { get; }
        public int MaxOutput { get; }
        public int MaxFeature { get; }
        public int UsagePage { get; }
        public int Usage { get; }
        public bool IsStrict { get; }

        private static int SafeLength(Func<int> f)
        {
            try { return f(); } catch { return -1; }
        }

        private static string FingerprintPath(string path)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(path ?? string.Empty));
            return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
        }

        public Task<IMinimalStream> OpenAsync()
            => Task.Run<IMinimalStream>(() => new HidStreamAdapter(_device.Open()));
    }
}
