using System.Collections.Concurrent;
using RacingPedals.Core;

namespace RacingPedals.Core.Tests;

/// <summary>In-memory link: captures written lines, injects device lines.
/// Mimics the original test simulator (WriteLine capture + line injection).
/// Dispose raises Closed asynchronously like a reader thread ending.</summary>
public sealed class FakePedalLink(string portName) : IPedalLink
{
    private readonly ConcurrentQueue<string> _written = new();
    private int _closedRaised;

    public string PortName { get; } = portName;

    public bool IsOpen { get; private set; } = true;

    public event EventHandler<string>? LineReceived;

    public event EventHandler? Closed;

    public string[] Written => _written.ToArray();

    /// <summary>When set, a written "GET" auto-replies with this DATA line (probe tests).</summary>
    public string? AutoDataReply { get; set; }

    public bool WriteLine(string line)
    {
        if (!IsOpen) return false;
        _written.Enqueue(line);
        if (AutoDataReply is not null && line.StartsWith("GET", StringComparison.Ordinal))
            Inject(AutoDataReply);
        return true;
    }

    public void Inject(string line) => LineReceived?.Invoke(this, line);

    /// <summary>Simulates physical unplug: reader ends, Closed fires (async).</summary>
    public void SimulateClose()
    {
        IsOpen = false;
        RaiseClosedAsync();
    }

    private void RaiseClosedAsync()
    {
        if (Interlocked.Exchange(ref _closedRaised, 1) != 0) return;
        ThreadPool.QueueUserWorkItem(_ => Closed?.Invoke(this, EventArgs.Empty));
    }

    public void Dispose()
    {
        IsOpen = false;
        RaiseClosedAsync();
    }
}

public sealed class FakePedalsTransport : IPedalsTransport
{
    public List<string> AllPorts { get; } = ["COM3"];

    public List<string> Candidates { get; } = ["COM3"];

    public Dictionary<string, string?> OpenFailures { get; } = new();

    public FakePedalLink? LastLink { get; private set; }

    public string? AutoDataReply { get; set; }

    /// <summary>Invoked with the 1-based open index before a link is returned
    /// (landing-race tests, E8 I-5).</summary>
    public Action<int>? OpenInterceptor { get; set; }

    private int _openCount;

    public IReadOnlyList<string> GetPortNames() => AllPorts;

    public IReadOnlyList<string> FindCandidatePorts() => Candidates;

    public IPedalLink Open(string portName)
    {
        if (OpenFailures.TryGetValue(portName, out string? kind) && kind is not null)
        {
            throw kind switch
            {
                "busy" => new UnauthorizedAccessException("busy"),
                "io" => new IOException("io"),
                _ => new InvalidOperationException(kind),
            };
        }

        OpenInterceptor?.Invoke(++_openCount);
        LastLink = new FakePedalLink(portName) { AutoDataReply = AutoDataReply };
        return LastLink;
    }
}

/// <summary>Deterministic DATA builder for session tests.</summary>
public static class PedalTestData
{
    public static string FullData(
        string extra = "",
        int cs = 1, int saved = 1, int known = 3, int maxknown = 3, int gen = 7, int flash = 0,
        int zB = 0, int sB = 1500000, int zT = 0, int sT = 450000,
        int szB = 0, int ssB = 1500000, int szT = 0, int ssT = 450000,
        int dB = 2, int dT = 0, int cB = 4, int cT = 0,
        int rawB = 0, int axB = 0, int rawT = 0, int axT = 0, int validB = 1, int validT = 1,
        string customB = "0,8192,16384,24576,32768,40960,49152,57344,65535",
        string customT = "0,8192,16384,24576,32768,40960,49152,57344,65535")
        => $"DATA ver=2.0.0 proto=2.0.0 zB={zB} sB={sB} dB={dB} cB={cB} rawB={rawB} axB={axB} rejB=0 " +
           $"zT={zT} sT={sT} dT={dT} cT={cT} rawT={rawT} axT={axT} rejT=0 validB={validB} validT={validT} " +
           $"customB={customB} customT={customT} cs={cs} calapi=1 saved={saved} known={known} maxknown={maxknown} " +
           $"gen={gen} flash={flash} rev=1{extra} szB={szB} ssB={ssB} szT={szT} ssT={ssT} axmax=65535";

    public static string Stream(int rawB = 0, int axB = 0, int rawT = 0, int axT = 0, int validB = 1, int validT = 1)
        => $"STREAM rawB={rawB} axB={axB} rawT={rawT} axT={axT} validB={validB} validT={validT} zB=0 zT=0";
}
