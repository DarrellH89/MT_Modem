using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using MT_MDM.Comm;

namespace MT_MDM.UI
{
    /// <summary>Connection, terminal and transfer settings.</summary>
    public class SettingsDialog : Form
    {
        private readonly AppSettings _s;

        private readonly ComboBox _port = Combo(true), _baud = Combo(false), _data = Combo(false), _parity = Combo(false),
                                  _stop = Combo(false), _flow = Combo(false), _phosphor = Combo(false),
                                  _termFont = Combo(false);
        private readonly CheckBox _dtr = Check("Raise DTR when connected");
        private readonly CheckBox _echo = Check("Local echo");
        private readonly CheckBox _wrap = Check("Wrap at end of line (H19 default: off)");
        private readonly CheckBox _lfOnCr = Check("Auto line feed on CR");
        private readonly CheckBox _crOnLf = Check("Auto CR on line feed");
        private readonly CheckBox _bsDel = Check("Backspace key sends DEL (7F)");
        private readonly CheckBox _aspect = Check("Keep 4:3 screen shape");
        private readonly CheckBox _scan = Check("Scan line effect");
        private readonly CheckBox _blink = Check("Blinking cursor");
        private readonly CheckBox _bell = Check("Sound the bell");
        private readonly CheckBox _pushClear = Check("Keep erased screens (ESC E) in scrollback");
        private readonly CheckBox _copySel = Check("Copy to clipboard when text is selected");
        private readonly NumericUpDown _scrollback = Num(100, 100000), _copyLines = Num(1, 100000),
                                       _pasteChar = Num(0, 1000), _pasteLine = Num(0, 5000);
        private readonly TextBox _dlDir = new TextBox { Width = 260 };
        private readonly CheckBox _overwrite = Check("Overwrite existing files (otherwise add (1), (2)...)");
        private readonly CheckBox _zAuto = Check("Start ZMODEM automatically when the host sends");
        private readonly CheckBox _stripEof = Check("XMODEM: strip CP/M ^Z padding from received files");

        public SettingsDialog(AppSettings settings)
        {
            _s = settings;
            Text = "Settings";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(470, 460);

            var tabs = new TabControl { Dock = DockStyle.Top, Height = 410 };
            tabs.TabPages.Add(Page("Connection", ConnectionPage()));
            tabs.TabPages.Add(Page("Terminal", TerminalPage()));
            tabs.TabPages.Add(Page("Scrollback && Clipboard", ScrollPage()));
            tabs.TabPages.Add(Page("Transfers", TransferPage()));

            var ok = new Button { Text = "OK", DialogResult = DialogResult.OK };
            ok.SetBounds(278, 422, 85, 28);
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
            cancel.SetBounds(373, 422, 85, 28);
            ok.Click += (s, e) => Store();
            AcceptButton = ok;
            CancelButton = cancel;
            Controls.AddRange(new Control[] { tabs, ok, cancel });
            Load_();
        }

        private static ComboBox Combo(bool editable) => new ComboBox
        { DropDownStyle = editable ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList, Width = 160 };
        private static CheckBox Check(string text) => new CheckBox { Text = text, AutoSize = true, Margin = new Padding(3, 4, 3, 2) };
        private static NumericUpDown Num(int min, int max) => new NumericUpDown { Minimum = min, Maximum = max, Width = 90 };

        private static TabPage Page(string title, Control content)
        {
            var p = new TabPage(title) { Padding = new Padding(10) };
            content.Dock = DockStyle.Fill;
            p.Controls.Add(content);
            return p;
        }

        private static TableLayoutPanel Table()
        {
            var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            return t;
        }

        private static void Row(TableLayoutPanel t, string label, Control c)
        {
            if (label == null) { t.Controls.Add(c); t.SetColumnSpan(c, 2); return; }
            t.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(3, 7, 3, 3) });
            t.Controls.Add(c);
        }

        private Control ConnectionPage()
        {
            var t = Table();
            var refresh = new Button { Text = "Refresh", Width = 70 };
            refresh.Click += (s, e) => FillPorts();
            var portRow = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty };
            portRow.Controls.Add(_port);
            portRow.Controls.Add(refresh);
            Row(t, "COM port", portRow);
            _baud.Items.AddRange(new object[] { "110", "300", "600", "1200", "2400", "4800", "9600", "19200", "38400", "57600", "115200" });
            Row(t, "Baud rate", _baud);
            _data.Items.AddRange(new object[] { "7", "8" });
            Row(t, "Data bits", _data);
            _parity.Items.AddRange(new object[] { "None", "Odd", "Even", "Mark", "Space" });
            Row(t, "Parity", _parity);
            _stop.Items.AddRange(new object[] { "One", "OnePointFive", "Two" });
            Row(t, "Stop bits", _stop);
            _flow.Items.AddRange(new object[] { "None", "RtsCts", "XonXoff" });
            Row(t, "Flow control", _flow);
            Row(t, null, _dtr);
            return t;
        }

        private Control TerminalPage()
        {
            var t = Table();
            _phosphor.Items.AddRange(new object[] { "Green", "White", "Amber" });
            Row(t, "Phosphor colour", _phosphor);
            _termFont.Items.AddRange(new object[] { "TrueType", "ROM" });
            Row(t, "Font (TrueType = Heathkit19)", _termFont);
            foreach (var c in new Control[] { _wrap, _lfOnCr, _crOnLf, _echo, _bsDel, _aspect, _scan, _blink, _bell }) Row(t, null, c);
            return t;
        }

        private Control ScrollPage()
        {
            var t = Table();
            Row(t, "Scrollback lines", _scrollback);
            Row(t, "\"Copy last lines\" count", _copyLines);
            Row(t, null, _pushClear);
            Row(t, null, _copySel);
            Row(t, "Paste delay per char (ms)", _pasteChar);
            Row(t, "Paste delay per line (ms)", _pasteLine);
            return t;
        }

        private Control TransferPage()
        {
            var t = Table();
            var browse = new Button { Text = "...", Width = 30 };
            browse.Click += (s, e) =>
            {
                using (var d = new FolderBrowserDialog { SelectedPath = _dlDir.Text })
                    if (d.ShowDialog(this) == DialogResult.OK) _dlDir.Text = d.SelectedPath;
            };
            var dl = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty };
            dl.Controls.Add(_dlDir);
            dl.Controls.Add(browse);
            Row(t, "Download folder", dl);
            Row(t, null, _overwrite);
            Row(t, null, _zAuto);
            Row(t, null, _stripEof);
            return t;
        }

        private void FillPorts()
        {
            var cur = _port.Text;
            _port.Items.Clear();
            _port.Items.AddRange(SerialConnection.PortNames().Cast<object>().ToArray());
            _port.Text = cur;
        }

        private static void Select(ComboBox c, string v)
        {
            int i = c.FindStringExact(v);
            c.SelectedIndex = i >= 0 ? i : (c.Items.Count > 0 ? 0 : -1);
        }

        private void Load_()
        {
            FillPorts();
            _port.Text = _s.PortName;
            Select(_baud, _s.BaudRate.ToString());
            Select(_data, _s.DataBits.ToString());
            Select(_parity, _s.Parity);
            Select(_stop, _s.StopBits);
            Select(_flow, _s.Flow);
            Select(_phosphor, _s.Phosphor);
            Select(_termFont, _s.TerminalFont);
            _dtr.Checked = _s.Dtr;
            _echo.Checked = _s.LocalEcho;
            _wrap.Checked = _s.WrapAtEnd;
            _lfOnCr.Checked = _s.AutoLfOnCr;
            _crOnLf.Checked = _s.AutoCrOnLf;
            _bsDel.Checked = _s.BackspaceSendsDel;
            _aspect.Checked = _s.KeepAspect;
            _scan.Checked = _s.Scanlines;
            _blink.Checked = _s.BlinkCursor;
            _bell.Checked = _s.Bell;
            _pushClear.Checked = _s.PushClearedScreen;
            _copySel.Checked = _s.CopyOnSelect;
            _scrollback.Value = Math.Max(_scrollback.Minimum, Math.Min(_scrollback.Maximum, _s.ScrollbackLines));
            _copyLines.Value = Math.Max(_copyLines.Minimum, Math.Min(_copyLines.Maximum, _s.CopyLastLines));
            _pasteChar.Value = Math.Max(0, Math.Min(1000, _s.PasteCharDelayMs));
            _pasteLine.Value = Math.Max(0, Math.Min(5000, _s.PasteLineDelayMs));
            _dlDir.Text = _s.DownloadDir;
            _overwrite.Checked = _s.OverwriteFiles;
            _zAuto.Checked = _s.ZmodemAutoStart;
            _stripEof.Checked = _s.StripCpmEof;
        }

        private void Store()
        {
            _s.PortName = _port.Text.Trim();
            _s.BaudRate = int.Parse(_baud.Text);
            _s.DataBits = int.Parse(_data.Text);
            _s.Parity = _parity.Text;
            _s.StopBits = _stop.Text;
            _s.Flow = _flow.Text;
            _s.Phosphor = _phosphor.Text;
            _s.TerminalFont = _termFont.Text;
            _s.Dtr = _dtr.Checked;
            _s.LocalEcho = _echo.Checked;
            _s.WrapAtEnd = _wrap.Checked;
            _s.AutoLfOnCr = _lfOnCr.Checked;
            _s.AutoCrOnLf = _crOnLf.Checked;
            _s.BackspaceSendsDel = _bsDel.Checked;
            _s.KeepAspect = _aspect.Checked;
            _s.Scanlines = _scan.Checked;
            _s.BlinkCursor = _blink.Checked;
            _s.Bell = _bell.Checked;
            _s.PushClearedScreen = _pushClear.Checked;
            _s.CopyOnSelect = _copySel.Checked;
            _s.ScrollbackLines = (int)_scrollback.Value;
            _s.CopyLastLines = (int)_copyLines.Value;
            _s.PasteCharDelayMs = (int)_pasteChar.Value;
            _s.PasteLineDelayMs = (int)_pasteLine.Value;
            _s.DownloadDir = _dlDir.Text.Trim();
            _s.OverwriteFiles = _overwrite.Checked;
            _s.ZmodemAutoStart = _zAuto.Checked;
            _s.StripCpmEof = _stripEof.Checked;
        }
    }
}
