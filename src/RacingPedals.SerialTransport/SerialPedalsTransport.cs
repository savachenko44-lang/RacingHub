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
        port.Open();
        try { port.DiscardInBuffer(); } catch { }
        return new SerialPedalLink(port);
    }
}

internal sealed class SerialPedalLink : IPedalLink
{
    private readonly SerialPort _port;
    private readonly Thread _reader;
    private volatile bool _closing;
    private int _closedRaised;

    public SerialPedalLink(SerialPort port)
    {
        _port = port;
        _reader = new Thread(ReaderLoop) { IsBackground = true, Name = "RacingPedals-SerialReader" };
        _reader.Start();
    }

    public string PortName => _port.PortName;

    public bool IsOpen => !_closing && _port.IsOpen;

    public event EventHandler<string>? LineReceived;

    public event EventHandler? Closed;

    public bool WriteLine(string line)
    {
        if (_closing) return false;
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
        try
        {
            while (!_closing)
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
                        if (!overflow && sb.Length > 0)
                        {
                            string line = sb.ToString().Trim();
                            if (line.Length > 0) LineReceived?.Invoke(this, line);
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
        Closed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_closing) return;
        _closing = true;
        try { _port.Dispose(); } catch { }
        // Bounded join: the reader may be blocked acquiring session state;
        // never wait unbounded (pattern from HidSharpChannel physical close).
        try { _reader.Join(TimeSpan.FromMilliseconds(250)); } catch { }
    }
}
