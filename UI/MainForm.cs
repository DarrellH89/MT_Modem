using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Media;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MT_MDM.Comm;
using MT_MDM.Terminal;
using MT_MDM.Transfer;

namespace MT_MDM.UI
{
    public class MainForm : Form
    {
        private AppSettings _settings = AppSettings.Load();
        private readonly H19Screen _screen;
        private readonly TerminalView _view = new TerminalView { Dock = DockStyle.Fill };
        private readonly SerialConnection _serial = new SerialConnection();

        private readonly MenuStrip _menu = new MenuStrip();
        private readonly StatusStrip _statusBar = new StatusStrip();
        private readonly ToolStripStatusLabel _stConn = new ToolStripStatusLabel { AutoSize = false, Width = 110, TextAlign = ContentAlignment.MiddleLeft };
        private readonly ToolStripStatusLabel _stPort = new ToolStripStatusLabel { AutoSize = false, Width = 150, TextAlign = ContentAlignment.MiddleLeft };
        private readonly ToolStripStatusLabel _stMode = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly ToolStripStatusLabel _stCursor = new ToolStripStatusLabel { AutoSize = false, Width = 90 };
        private ToolStripMenuItem _miConnect, _miDisconnect;

        // received data waiting for the UI thread
        private readonly ConcurrentQueue<byte[]> _rx = new ConcurrentQueue<byte[]>();
        private int _drainPending;
        private volatile QueueChannel _transferChannel;
        private bool _transferActive;
        private readonly ZmodemDetector _zdetect = new ZmodemDetector();
        private DateTime _lastBell;
        private CancellationTokenSource _pasteCts;

        public MainForm()
        {
            Text = "MT Modem - H19 Terminal";
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Segoe UI", 9f);
            KeyPreview = false;

            _screen = new H19Screen(_settings.ScrollbackLines);
            _screen.Reply += data => SendToHost(data, echo: false);
            _screen.Bell += OnBell;

            BuildMenu();
            _statusBar.Items.AddRange(new ToolStripItem[] { _stConn, _stPort, _stMode, _stCursor });

            Controls.Add(_view);
            Controls.Add(_statusBar);
            Controls.Add(_menu);
            MainMenuStrip = _menu;

            _view.Screen = _screen;
            _view.SendBytes += data => SendToHost(data, echo: true);
            _view.SendBreak += () => { if (_serial.IsOpen) Task.Run(() => _serial.SendBreak()); };
            _view.PasteRequested += Paste;
            _view.KeyMap = LoadKeyMap(false);

            _serial.DataReceived += OnSerialData;
            _serial.Error += msg => BeginInvoke(new Action(() =>
            {
                Disconnect();
                MessageBox.Show(this, "The serial port stopped working:\n" + msg, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }));

            var statusTimer = new System.Windows.Forms.Timer { Interval = 200 };
            statusTimer.Tick += (s, e) => UpdateStatus();
            statusTimer.Start();

            ApplySettings();
            RestoreWindow();
            UpdateConnectionUi();

            if (!_view.FontLoaded)
                MessageBox.Show("The H19 font ROM could not be loaded; the screen will be blank.", Text);
        }

        // ================================================================== menu

        private ToolStripMenuItem Item(string text, Action onClick, Keys keys = Keys.None, string keyText = null)
        {
            var mi = new ToolStripMenuItem(text, null, (s, e) => onClick());
            if (keys != Keys.None) mi.ShortcutKeys = keys;
            if (keyText != null) mi.ShortcutKeyDisplayString = keyText;
            return mi;
        }

        private void BuildMenu()
        {
            var file = new ToolStripMenuItem("&File");
            _miConnect = Item("&Connect", Connect, Keys.Alt | Keys.C);
            _miDisconnect = Item("&Disconnect", Disconnect, Keys.Alt | Keys.D);
            file.DropDownItems.AddRange(new ToolStripItem[]
            {
                _miConnect, _miDisconnect,
                new ToolStripSeparator(),
                Item("Save scrollback to &file...", SaveScrollback),
                new ToolStripSeparator(),
                Item("E&xit", Close, Keys.Alt | Keys.X),
            });

            // A top-level item with no drop-down: clicking it (or Alt+S) opens the dialog.
            var settings = new ToolStripMenuItem("&Settings", null, (s, e) => ShowSettings()) { ToolTipText = "Settings (Alt+S)" };

            var edit = new ToolStripMenuItem("&Edit");
            edit.DropDownItems.AddRange(new ToolStripItem[]
            {
                Item("&Copy selection", () => _view.CopySelection(), Keys.None, "Ctrl+Shift+C"),
                Item("&Paste", Paste, Keys.None, "Ctrl+Shift+V"),
                Item("Copy &last lines", CopyLastLines, Keys.Alt | Keys.L),
                Item("Select &all", () => _view.SelectAll(), Keys.Alt | Keys.A),
                new ToolStripSeparator(),
                Item("Scroll to &top of scrollback", () => _view.SetScrollBack(int.MaxValue), Keys.None, "Ctrl+Home"),
                Item("Scroll to &bottom", () => _view.ScrollToBottom(), Keys.None, "Ctrl+End"),
                Item("Clear scroll&back", () => { _screen.ClearHistory(); _view.ScrollToBottom(); }),
                Item("&Reset terminal", () => { _screen.Reset(); ApplySettings(); }),
            });
            edit.DropDownOpening += (s, e) => edit.DropDownItems[2].Text = $"Copy &last {_settings.CopyLastLines} lines";

            var xfer = new ToolStripMenuItem("&Transfer");
            xfer.DropDownItems.AddRange(new ToolStripItem[]
            {
                Item("Send &ZMODEM...", () => SendFiles(Protocol.Zmodem), Keys.Alt | Keys.Z),
                Item("Send &YMODEM...", () => SendFiles(Protocol.Ymodem), Keys.Alt | Keys.Y),
                Item("Send XMODEM-&1K...", () => SendFiles(Protocol.Xmodem1K)),
                Item("Send &XMODEM...", () => SendFiles(Protocol.Xmodem)),
                new ToolStripSeparator(),
                Item("Receive Z&MODEM", () => Receive(Protocol.Zmodem), Keys.Alt | Keys.R),
                Item("Receive Y&MODEM", () => Receive(Protocol.Ymodem)),
                Item("Receive XM&ODEM...", () => Receive(Protocol.Xmodem)),
                new ToolStripSeparator(),
                Item("Open &download folder", OpenDownloads),
            });

            var help = new ToolStripMenuItem("&Help");
            help.DropDownItems.AddRange(new ToolStripItem[]
            {
                Item("&Keyboard...", ShowKeyHelp),
                Item("&Edit key map...", EditKeyMap),
                Item("&Reload key map", () => _view.KeyMap = LoadKeyMap(true)),
                new ToolStripSeparator(),
                Item("&About MT Modem", () => MessageBox.Show(this,
                    "MT Modem - Heathkit H19 terminal emulator\nVersion " + Application.ProductVersion +
                    "\n\nMicronics Technology\n\n" +
                    "XMODEM, XMODEM-1K, YMODEM and ZMODEM file transfers.", "About", MessageBoxButtons.OK, MessageBoxIcon.Information)),
            });

            _menu.Items.AddRange(new ToolStripItem[] { file, settings, edit, xfer, help });
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Alt | Keys.S)) { ShowSettings(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // ================================================================== settings

        private void ApplySettings()
        {
            var s = _settings;
            _screen.DefaultWrap = s.WrapAtEnd;
            _screen.DefaultAutoLf = s.AutoLfOnCr;
            _screen.DefaultAutoCr = s.AutoCrOnLf;
            _screen.WrapAtEnd = s.WrapAtEnd;
            _screen.AutoLfOnCr = s.AutoLfOnCr;
            _screen.AutoCrOnLf = s.AutoCrOnLf;
            _screen.PushClearedScreenToHistory = s.PushClearedScreen;
            if (_screen.History.Capacity != s.ScrollbackLines) _screen.History.Resize(s.ScrollbackLines);

            switch (s.Phosphor)
            {
                case "White": _view.ForeColorTerm = Color.FromArgb(0xE8, 0xE8, 0xE8); break;
                case "Amber": _view.ForeColorTerm = Color.FromArgb(0xFF, 0xB0, 0x00); break;
                default: _view.ForeColorTerm = Color.FromArgb(0x33, 0xFF, 0x66); break;
            }
            _view.UseTrueType = s.TerminalFont != "ROM";
            _view.KeepAspect = s.KeepAspect;
            _view.Scanlines = s.Scanlines;
            _view.BlinkCursor = s.BlinkCursor;
            _view.CopyOnSelect = s.CopyOnSelect;
            _view.BackspaceSendsDel = s.BackspaceSendsDel;
            _view.Refresh2();
        }

        private void ShowSettings()
        {
            var copy = _settings.Clone();
            using (var d = new SettingsDialog(copy))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
            }
            bool portChanged = copy.PortName != _settings.PortName || copy.BaudRate != _settings.BaudRate ||
                               copy.DataBits != _settings.DataBits || copy.Parity != _settings.Parity ||
                               copy.StopBits != _settings.StopBits || copy.Flow != _settings.Flow || copy.Dtr != _settings.Dtr;
            _settings = copy;
            _settings.Save();
            ApplySettings();
            if (portChanged && _serial.IsOpen)
            {
                Disconnect();
                Connect();
            }
            UpdateConnectionUi();
        }

        private void RestoreWindow()
        {
            var s = _settings;
            if (s.WindowW >= 400 && s.WindowH >= 300)
            {
                var r = new Rectangle(s.WindowX, s.WindowY, s.WindowW, s.WindowH);
                if (Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(r)))
                {
                    StartPosition = FormStartPosition.Manual;
                    Bounds = r;
                }
                else Size = new Size(s.WindowW, s.WindowH);
            }
            else ClientSize = new Size(980, 790);
            if (s.Maximized) WindowState = FormWindowState.Maximized;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_transferActive) { e.Cancel = true; return; }
            var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            _settings.WindowX = b.X; _settings.WindowY = b.Y; _settings.WindowW = b.Width; _settings.WindowH = b.Height;
            _settings.Maximized = WindowState == FormWindowState.Maximized;
            _settings.Save();
            _pasteCts?.Cancel();
            _serial.Close();
            base.OnFormClosing(e);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _view.Focus();
        }

        // ================================================================== connection

        private PortSettings PortSettings()
        {
            var s = _settings;
            Enum.TryParse(s.Parity, out Parity parity);
            if (!Enum.TryParse(s.StopBits, out StopBits stop) || stop == System.IO.Ports.StopBits.None) stop = System.IO.Ports.StopBits.One;
            Enum.TryParse(s.Flow, out FlowControl flow);
            return new PortSettings
            {
                PortName = s.PortName, BaudRate = s.BaudRate, DataBits = s.DataBits,
                Parity = parity, StopBits = stop, Flow = flow, Dtr = s.Dtr,
            };
        }

        private void Connect()
        {
            if (_serial.IsOpen) return;
            if (string.IsNullOrWhiteSpace(_settings.PortName) || !SerialConnection.PortNames().Contains(_settings.PortName, StringComparer.OrdinalIgnoreCase))
            {
                var ports = SerialConnection.PortNames();
                if (ports.Length == 0)
                {
                    MessageBox.Show(this, "No COM ports were found on this PC.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                MessageBox.Show(this, $"{_settings.PortName} was not found. Choose a port in Settings.\n\nPorts on this PC: {string.Join(", ", ports)}",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                ShowSettings();
                if (_serial.IsOpen) return;
            }
            try
            {
                _serial.Open(PortSettings());
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not open {_settings.PortName}:\n{ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            UpdateConnectionUi();
            _view.Focus();
        }

        private void Disconnect()
        {
            _pasteCts?.Cancel();
            _serial.Close();
            UpdateConnectionUi();
        }

        private void UpdateConnectionUi()
        {
            bool open = _serial.IsOpen;
            _miConnect.Enabled = !open;
            _miDisconnect.Enabled = open;
            _stConn.Text = open ? "● Online" : "○ Offline";
            _stConn.ForeColor = open ? Color.DarkGreen : Color.DimGray;
            _stPort.Text = PortSettings().ToString();
        }

        private void UpdateStatus()
        {
            var parts = new List<string> { _screen.AnsiMode ? "ANSI mode" : "Heath mode" };
            if (_screen.Line25Enabled) parts.Add("25th line");
            if (_screen.GraphicsMode) parts.Add("graphics");
            if (_screen.InsertMode) parts.Add("insert");
            if (_screen.AltKeypad) parts.Add("alt keypad");
            if (_screen.KeypadShifted) parts.Add("keypad shifted");
            if (_screen.KeyboardDisabled) parts.Add("KEYBOARD LOCKED");
            if (_screen.WrapAtEnd) parts.Add("wrap");
            if (_settings.LocalEcho) parts.Add("echo");
            if (_view.ScrollBack > 0) parts.Add($"scrollback -{_view.ScrollBack}");
            _stMode.Text = string.Join("  |  ", parts);
            _stCursor.Text = $"Row {_screen.CursorRow + 1} Col {_screen.CursorCol + 1}";
        }

        // ================================================================== data flow

        private void OnSerialData(byte[] buf, int count)
        {
            var ch = _transferChannel;
            if (ch != null) { ch.Enqueue(buf, count); return; }

            var copy = new byte[count];
            Buffer.BlockCopy(buf, 0, copy, 0, count);
            _rx.Enqueue(copy);
            if (Interlocked.Exchange(ref _drainPending, 1) == 0)
            {
                try { BeginInvoke(new Action(DrainReceived)); } catch (InvalidOperationException) { }
            }
        }

        private void DrainReceived()
        {
            Interlocked.Exchange(ref _drainPending, 0);
            while (_rx.TryDequeue(out var data))
            {
                for (int i = 0; i < data.Length; i++)
                {
                    _screen.Process(data[i]);
                    int z = _zdetect.Feed(data[i]);
                    if (z != 0 && _settings.ZmodemAutoStart && !_transferActive)
                    {
                        // the remaining bytes belong to the ZMODEM session; hand them to it
                        var rest = new List<byte>();
                        for (int j = i + 1; j < data.Length; j++) rest.Add(data[j]);
                        while (_rx.TryDequeue(out var more)) rest.AddRange(more);
                        if (z == 1) BeginInvoke(new Action(() => Receive(Protocol.Zmodem, rest.ToArray())));
                        else BeginInvoke(new Action(() => SendFiles(Protocol.Zmodem, rest.ToArray())));
                        return;
                    }
                }
            }
        }

        private void SendToHost(byte[] data, bool echo)
        {
            if (_transferActive) return;
            if (_serial.IsOpen)
            {
                try { _serial.Write(data); }
                catch (Exception ex) { Disconnect(); MessageBox.Show(this, "Write failed: " + ex.Message, Text); return; }
                if (echo && _settings.LocalEcho) _screen.Process(data, 0, data.Length);
            }
            else if (echo)
            {
                // off line: like the H19's OFF LINE key, typing goes straight to the screen
                _screen.Process(data, 0, data.Length);
            }
        }

        private void OnBell()
        {
            if (!_settings.Bell || (DateTime.UtcNow - _lastBell).TotalMilliseconds < 200) return;
            _lastBell = DateTime.UtcNow;
            SystemSounds.Beep.Play();
        }

        // ================================================================== clipboard

        private void CopyLastLines()
        {
            var text = _screen.GetLastLinesText(_settings.CopyLastLines);
            if (text.Length == 0) return;
            try { Clipboard.SetText(text); } catch { }
        }

        private void Paste()
        {
            string text;
            try { text = Clipboard.GetText(); } catch { return; }
            if (string.IsNullOrEmpty(text)) return;
            text = text.Replace("\r\n", "\r").Replace('\n', '\r');
            var bytes = Encoding.ASCII.GetBytes(text);   // non-ASCII becomes '?'

            if (!_serial.IsOpen || (_settings.PasteCharDelayMs == 0 && _settings.PasteLineDelayMs == 0))
            {
                SendToHost(bytes, echo: true);
                return;
            }

            _pasteCts?.Cancel();
            var cts = _pasteCts = new CancellationTokenSource();
            int charDelay = _settings.PasteCharDelayMs, lineDelay = _settings.PasteLineDelayMs;
            Task.Run(() =>
            {
                foreach (var b in bytes)
                {
                    if (cts.IsCancellationRequested || _transferActive) return;
                    var one = new[] { b };
                    try { BeginInvoke(new Action(() => SendToHost(one, echo: true))); } catch { return; }
                    Thread.Sleep(b == 0x0D ? Math.Max(lineDelay, charDelay) : charDelay);
                }
            });
        }

        private void SaveScrollback()
        {
            using (var d = new SaveFileDialog { Filter = "Text files|*.txt|All files|*.*", FileName = "h19-session.txt" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                File.WriteAllText(d.FileName, _screen.GetLastLinesText(int.MaxValue), Encoding.UTF8);
            }
        }

        // ================================================================== transfers

        private bool CheckOnline()
        {
            if (_serial.IsOpen) return true;
            MessageBox.Show(this, "Connect to a COM port first (File > Connect).", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }

        private void SendFiles(Protocol protocol) => SendFiles(protocol, null);

        private void SendFiles(Protocol protocol, byte[] alreadyReceived)
        {
            if (_transferActive || !CheckOnline()) return;
            bool multi = protocol == Protocol.Ymodem || protocol == Protocol.Zmodem;
            string[] files;
            using (var d = new OpenFileDialog { Multiselect = multi, Title = $"Send with {ProtocolName(protocol)}" })
            {
                if (Directory.Exists(_settings.UploadDir)) d.InitialDirectory = _settings.UploadDir;
                if (d.ShowDialog(this) != DialogResult.OK)
                {
                    if (alreadyReceived != null) _serial.Write(ZModem.CancelSequence);   // the host's rz is waiting
                    return;
                }
                files = d.FileNames;
                _settings.UploadDir = Path.GetDirectoryName(files[0]);
            }

            RunTransfer($"Send {ProtocolName(protocol)}", alreadyReceived, (ch, p) =>
            {
                switch (protocol)
                {
                    case Protocol.Zmodem:
                        // when the host's rz started us, it is already running: don't type "rz"
                        new ZModem(ch, p) { SendRzCommand = alreadyReceived == null }.Send(files);
                        break;
                    case Protocol.Ymodem: new XYModem(ch, p).SendYmodem(files); break;
                    case Protocol.Xmodem1K: new XYModem(ch, p).SendXmodem(files[0], true); break;
                    default: new XYModem(ch, p).SendXmodem(files[0], false); break;
                }
            }, protocol == Protocol.Zmodem ? ZModem.CancelSequence : XYModem.CancelSequence);
        }

        private void Receive(Protocol protocol) => Receive(protocol, null);

        private void Receive(Protocol protocol, byte[] alreadyReceived)
        {
            if (_transferActive || !CheckOnline()) return;
            try { Directory.CreateDirectory(_settings.DownloadDir); }
            catch (Exception ex) { MessageBox.Show(this, "Download folder: " + ex.Message, Text); return; }

            string xmodemPath = null;
            if (protocol == Protocol.Xmodem || protocol == Protocol.Xmodem1K)
            {
                using (var d = new SaveFileDialog { Title = "Receive XMODEM file as", InitialDirectory = _settings.DownloadDir })
                {
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                    xmodemPath = d.FileName;
                }
            }

            var dir = _settings.DownloadDir;
            bool overwrite = _settings.OverwriteFiles, strip = _settings.StripCpmEof;
            RunTransfer($"Receive {ProtocolName(protocol)} into {dir}", alreadyReceived, (ch, p) =>
            {
                switch (protocol)
                {
                    case Protocol.Zmodem: new ZModem(ch, p) { Overwrite = overwrite }.Receive(dir); break;
                    case Protocol.Ymodem: new XYModem(ch, p) { Overwrite = overwrite }.ReceiveYmodem(dir); break;
                    default: new XYModem(ch, p) { StripSub = strip }.ReceiveXmodem(xmodemPath); break;
                }
            }, protocol == Protocol.Zmodem ? ZModem.CancelSequence : XYModem.CancelSequence);
        }

        private static string ProtocolName(Protocol p)
        {
            switch (p)
            {
                case Protocol.Xmodem1K: return "XMODEM-1K";
                case Protocol.Ymodem: return "YMODEM";
                case Protocol.Zmodem: return "ZMODEM";
                default: return "XMODEM";
            }
        }

        private void RunTransfer(string title, byte[] alreadyReceived, Action<ITransferChannel, ITransferProgress> work, byte[] cancelSeq)
        {
            _transferActive = true;
            _pasteCts?.Cancel();
            _serial.SetBinaryMode(true);
            try
            {
                using (var dlg = new TransferDialog(title,
                           (token, progress) =>
                           {
                               // runs on the dialog's worker thread; the channel uses the dialog's cancel token
                               var channel = new QueueChannel((d, o, c) => _serial.Write(d, o, c), token);
                               if (alreadyReceived != null && alreadyReceived.Length > 0)
                                   channel.Enqueue(alreadyReceived, alreadyReceived.Length);
                               _transferChannel = channel;
                               work(channel, progress);
                           },
                           () => _serial.Write(cancelSeq)))
                {
                    dlg.ShowDialog(this);
                }
            }
            finally
            {
                _transferChannel = null;
                _serial.SetBinaryMode(false);
                _transferActive = false;
                _zdetect.Reset();
                _view.Focus();
            }
        }

        private void OpenDownloads()
        {
            try
            {
                Directory.CreateDirectory(_settings.DownloadDir);
                Process.Start("explorer.exe", "\"" + _settings.DownloadDir + "\"");
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text); }
        }

        // ================================================================== key map

        private KeyMap LoadKeyMap(bool report)
        {
            var map = KeyMap.Load(AppSettings.KeyMapPath);
            if (report)
            {
                if (map.Errors.Count > 0)
                    MessageBox.Show(this, "Key map problems:\n\n" + string.Join("\n", map.Errors), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                else
                    MessageBox.Show(this, "Key map reloaded.", Text);
            }
            return map;
        }

        private void EditKeyMap()
        {
            if (!File.Exists(AppSettings.KeyMapPath)) KeyMap.Load(AppSettings.KeyMapPath);
            try
            {
                using (var p = Process.Start("notepad.exe", "\"" + AppSettings.KeyMapPath + "\""))
                {
                    // reload when Notepad closes
                    Task.Run(() =>
                    {
                        p?.WaitForExit();
                        BeginInvoke(new Action(() => _view.KeyMap = LoadKeyMap(true)));
                    });
                }
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text); }
        }

        private void ShowKeyHelp()
        {
            MessageBox.Show(this,
                "H19 keys (change them with Help > Edit key map):\n\n" +
                "Arrow keys\tcursor up / down / left / right\n" +
                "Home\t\tHOME\n" +
                "Insert / Delete\tIC (insert char) / DC (delete char)\n" +
                "PgUp / PgDn\tIL (insert line) / DL (delete line)\n" +
                "End\t\tERASE\n" +
                "F1 - F5\t\tf1 - f5\n" +
                "F6\t\tERASE   (Shift+F6: shifted ERASE)\n" +
                "F7 / F8 / F9\tBLUE / RED / GRAY\n" +
                "F12 or Pause\tBREAK\n" +
                "Numeric keypad\tH19 keypad (alternate and shifted keypad modes)\n" +
                "Ctrl+Backspace\tDEL (7F)\n\n" +
                "Scrollback:\n" +
                "Mouse wheel, scroll bar, Shift+PgUp / Shift+PgDn, Shift+Up / Shift+Down,\n" +
                "Ctrl+Home (top), Ctrl+End (back to live screen). Typing returns to the live screen.\n\n" +
                "Clipboard:\n" +
                "Drag to select (copied automatically), double-click selects a word,\n" +
                "Ctrl+Shift+C copy, Ctrl+Shift+V or Shift+Insert paste,\n" +
                "Alt+L copies the last " + _settings.CopyLastLines + " lines.\n\n" +
                "Transfers: Alt+Z send ZMODEM, Alt+Y send YMODEM, Alt+R receive ZMODEM.",
                "Keyboard", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    /// <summary>Spots the start of a ZMODEM session in the terminal stream ("**", ZDLE, "B0").</summary>
    public class ZmodemDetector
    {
        private static readonly byte[] Prefix = { (byte)'*', (byte)'*', 0x18, (byte)'B', (byte)'0' };
        private int _matched;

        /// <summary>Returns 1 when the host starts sending (ZRQINIT), 2 when the host's rz is waiting (ZRINIT), else 0.</summary>
        public int Feed(byte b)
        {
            if (_matched == Prefix.Length)
            {
                _matched = 0;
                if (b == '0') return 1;
                if (b == '1') return 2;
                return 0;
            }
            if (b == Prefix[_matched]) _matched++;
            else if (b == '*') _matched = _matched == 2 ? 2 : 1;      // "***" still counts
            else _matched = 0;
            return 0;
        }

        public void Reset() => _matched = 0;
    }
}
