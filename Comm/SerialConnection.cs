using System;
using System.IO.Ports;
using System.Threading;

namespace MT_MDM.Comm
{
    public enum FlowControl { None, RtsCts, XonXoff }

    public class PortSettings
    {
        public string PortName = "COM1";
        public int BaudRate = 9600;
        public int DataBits = 8;
        public Parity Parity = Parity.None;
        public StopBits StopBits = StopBits.One;
        public FlowControl Flow = FlowControl.None;
        public bool Dtr = true;

        public override string ToString()
        {
            char p = Parity.ToString()[0];
            string s = StopBits == StopBits.One ? "1" : StopBits == StopBits.Two ? "2" : "1.5";
            return $"{PortName} {BaudRate} {DataBits}{p}{s}";
        }
    }

    /// <summary>
    /// Serial port with a dedicated reader thread. Received bytes go to <see cref="DataReceived"/>
    /// (raised on the reader thread).
    /// </summary>
    public class SerialConnection : IDisposable
    {
        private SerialPort _port;
        private Thread _reader;
        private volatile bool _running;
        private readonly object _writeLock = new object();

        public event Action<byte[], int> DataReceived;
        /// <summary>Raised (on the reader thread) when the port fails, e.g. a USB adapter is unplugged.</summary>
        public event Action<string> Error;

        public bool IsOpen => _port != null && _port.IsOpen;
        public PortSettings Settings { get; private set; }

        public static string[] PortNames()
        {
            var names = SerialPort.GetPortNames();
            Array.Sort(names, (a, b) =>
            {
                int na = 0, nb = 0;
                int.TryParse(a.Replace("COM", ""), out na);
                int.TryParse(b.Replace("COM", ""), out nb);
                return na != nb ? na.CompareTo(nb) : string.CompareOrdinal(a, b);
            });
            return names;
        }

        public void Open(PortSettings s)
        {
            Close();
            var p = new SerialPort(s.PortName, s.BaudRate, s.Parity, s.DataBits, s.StopBits)
            {
                ReadTimeout = 100,
                WriteTimeout = 5000,
                ReadBufferSize = 64 * 1024,
                WriteBufferSize = 16 * 1024,
                Encoding = System.Text.Encoding.GetEncoding(28591),
            };
            ApplyFlow(p, s.Flow);
            p.Open();
            p.DtrEnable = s.Dtr;
            if (s.Flow != FlowControl.RtsCts) p.RtsEnable = true;
            _port = p;
            Settings = s;
            _running = true;
            _reader = new Thread(ReadLoop) { IsBackground = true, Name = "Serial reader" };
            _reader.Start();
        }

        private static void ApplyFlow(SerialPort p, FlowControl f)
        {
            switch (f)
            {
                case FlowControl.RtsCts: p.Handshake = Handshake.RequestToSend; break;
                case FlowControl.XonXoff: p.Handshake = Handshake.XOnXOff; break;
                default: p.Handshake = Handshake.None; break;
            }
        }

        /// <summary>
        /// Binary file transfers cannot use XON/XOFF, so it is switched off for the length of a transfer.
        /// </summary>
        public void SetBinaryMode(bool binary)
        {
            var p = _port;
            if (p == null || !p.IsOpen || Settings == null) return;
            try
            {
                if (Settings.Flow == FlowControl.XonXoff)
                    p.Handshake = binary ? Handshake.None : Handshake.XOnXOff;
            }
            catch { }
        }

        private void ReadLoop()
        {
            var buf = new byte[4096];
            while (_running)
            {
                int n;
                try
                {
                    n = _port.Read(buf, 0, buf.Length);
                }
                catch (TimeoutException) { continue; }
                catch (Exception ex)
                {
                    if (_running)
                    {
                        _running = false;
                        Error?.Invoke(ex.Message);
                    }
                    return;
                }
                if (n > 0) DataReceived?.Invoke(buf, n);
            }
        }

        public void Write(byte[] data) => Write(data, 0, data.Length);

        public void Write(byte[] data, int offset, int count)
        {
            var p = _port;
            if (p == null || !p.IsOpen) return;
            lock (_writeLock) p.Write(data, offset, count);
        }

        /// <summary>Bytes still waiting to go out of the PC.</summary>
        public int BytesToWrite { get { try { return _port?.BytesToWrite ?? 0; } catch { return 0; } } }

        public void SendBreak(int ms = 250)
        {
            var p = _port;
            if (p == null || !p.IsOpen) return;
            lock (_writeLock)
            {
                p.BreakState = true;
                Thread.Sleep(ms);
                p.BreakState = false;
            }
        }

        public void DiscardOutput()
        {
            try { _port?.DiscardOutBuffer(); } catch { }
        }

        public void Close()
        {
            _running = false;
            var p = _port;
            _port = null;
            if (p != null)
            {
                try { p.DtrEnable = false; } catch { }
                try { p.Close(); } catch { }
                p.Dispose();
            }
            if (_reader != null && _reader != Thread.CurrentThread) _reader.Join(500);
            _reader = null;
        }

        public void Dispose() => Close();
    }
}
