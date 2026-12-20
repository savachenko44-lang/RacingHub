using System.IO.Ports;
using System.Management;
using RacingPedals.Core;

namespace RacingPedals.SerialTransport;

/// <summary>
/// Serial-port production adapter for the pedals CDC link, mirroring the
/// original connection mechanics: 115200 baud, DTR/RTS asserted, 100 ms
/// timeouts, discard input before the handshake GET, reader thread with the
/// original 512-char line assembly (overflow discards until '\n', empty
/// lines ignored). WMI candidate discovery matches the original
/// VID_1EAF/PID_5710/MI_01 filter.
/// </summary>
public sealed class SerialPedalsTransport : IPedalsTransport
{
    public IReadOnlyList<string> GetPortNames() => SerialPort.GetPortNames();

    public IReadOnlyList<string> FindCandidatePorts()
    {
        var result = new List<string>();
        try
        {
            var ports = new HashSet<string>(SerialPort.GetPortNames(), StringComparer.OrdinalIgnoreCase);
            if (ports.Count == 0) return result;
            using var searcher = new ManagementObjectSearcher("SELECT Name, PNPDeviceID FROM Win32_PnPEntity");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    string pnp = (obj["PNPDeviceID"] ?? "").ToString()!.ToUpperInvariant();
                    if (!pnp.Contains("VID_1EAF") || !pnp.Contains("PID_5710") || !pnp.Contains("MI_01")) continue;
                    string name = (obj["Name"] ?? "").ToString()!;
                    int open = name.LastIndexOf('(');
                    int close = name.LastIndexOf(')');
                    if (open < 0 || close <= open) continue;
                    string token = name[(open + 1)..close].ToUpperInvariant();
                    if (ports.Contains(token) && !result.Contains(token)) result.Add(token);
                }
            }
        }
        catch
        {
            // Original behaviour: WMI failure yields whatever was found (often empty).
        }

        return result;
    }

    public IPedalLink Open(string portName)
    {
        var port = new SerialPort(portName, 115200)
        {
            ReadTimeout = 100,
            WriteTimeout = 100,
            DtrEnable = true,
            RtsEnable = true,
        };
        try { port.Open(); }
        catch
        {
            // E8 I-8: never leak the half-opened port object.
            try { port.Dispose(); } catch { }
            throw;
        }

        try { port.DiscardInBuffer(); } catch { }
        return new SerialPedalLink(port);
    }
}

internal sealed class SerialPedalLink : IPedalLink
{
    private readonly SerialPort _port;
    private readonly Thread _reader;
    private int _closing;
    private int _closedRaised;

    public SerialPedalLink(SerialPort port)
    {
        _port = port;
        _reader = new Thread(ReaderLoop) { IsBackground = true, Name = "RacingPedals-SerialReader" };
        _reader.Start();
    }

    public string PortName => _port.PortName;

    public bool IsOpen => _closing == 0 && _port.IsOpen;

    public event EventHandler<string>? LineReceived;

    public event EventHandler? Closed;

    public bool WriteLine(string line)
    {
        if (_closing != 0) return false;
        try
        {
            _port.WriteLine(line);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ReaderLoop()
    {
        var sb = new System.Text.StringBuilder();
        var chunk = new char[256];
        bool overflow = false;
        bool handlerFault = false;
        try
        {
            while (_closing == 0)
            {
                int count;
                try { count = _port.Read(chunk, 0, chunk.Length); }
                catch (TimeoutException) { continue; }
                if (count == 0) break;
                for (int i = 0; i < count; i++)
                {
                    char c = chunk[i];
                    if (c == '\n')
                    {
                        if (handlerFault) break;
                        if (!overflow && sb.Length > 0)
                        {
                            string line = sb.ToString().Trim();
                            if (line.Length > 0)
                            {
                                // E8 I-3: a handler fault must not masquerade as a
                                // transport read failure. Stop the loop explicitly;
                                // the session's own guard reports the fault detail.
                                try { LineReceived?.Invoke(this, line); }
                                catch { handlerFault = true; }
                            }
                        }

                        overflow = false;
                        sb.Length = 0;
                    }
                    else if (c != '\r' && !overflow)
                    {
                        if (sb.Length < 512) sb.Append(c);
                        else overflow = true;
                    }
                }

                if (handlerFault) break;
            }
        }
        catch
        {
            // Any read failure ends the link (original reader finally-dispose).
        }
        finally
        {
            try { _port.Dispose(); } catch { }
            RaiseClosed();
        }
    }

    private void RaiseClosed()
    {
        if (Interlocked.Exchange(ref _closedRaised, 1) != 0) return;
        // E8 I-3: last-resort guard — a Closed subscriber fault on this reader
        // thread must not escape as an unhandled process exception.
        try { Closed?.Invoke(this, EventArgs.Empty); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        try { _port.Dispose(); } catch { }
        // E8 I-4: never join ourselves; disconnect can be initiated from this
        // very reader thread via the session's Closed handling. The bounded
        // join from other threads stays (pattern from HidSharpChannel).
        if (Thread.CurrentThread != _reader)
        {
            try { _reader.Join(TimeSpan.FromMilliseconds(250)); } catch { }
        }
    }
}
