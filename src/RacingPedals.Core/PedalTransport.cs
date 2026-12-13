namespace RacingPedals.Core;

/// <summary>
/// One opened CDC link to the pedals controller (serial transport seam).
/// Implementations deliver complete text lines (without terminators) via
/// <see cref="LineReceived"/> from a reader thread and raise <see cref="Closed"/>
/// exactly once when the reader ends (device loss, dispose or read failure).
/// </summary>
public interface IPedalLink : IDisposable
{
    string PortName { get; }

    bool IsOpen { get; }

    event EventHandler<string>? LineReceived;

    event EventHandler? Closed;

    /// <summary>Writes one command line. Returns false when the link is broken;
    /// the session treats that like the original send failure path.</summary>
    bool WriteLine(string line);
}

/// <summary>Port enumeration/discovery + link factory. The WMI candidate
/// filter (VID_1EAF/PID_5710/MI_01) lives in the serial transport, mirroring
/// the original `FindPedalPorts`.</summary>
public interface IPedalsTransport
{
    /// <summary>All COM port names (for the settings dialog list).</summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>Ports whose PnP identity matches the pedals controller CDC
    /// interface. May be empty when discovery is unavailable (original
    /// behaviour: WMI failure yields no candidates).</summary>
    IReadOnlyList<string> FindCandidatePorts();

    /// <summary>Opens a link (115200, DTR/RTS on in the serial adapter).
    /// Throws on unavailable/busy ports like SerialPort.Open did.</summary>
    IPedalLink Open(string portName);
}

/// <summary>Result of a read-only handshake probe of a candidate port.
/// Mirrors the original ProbeResult classification.</summary>
public enum PedalProbeResult
{
    Ok,
    Busy,
    Incompatible,
    NoResponse,
    FormatError,
}
