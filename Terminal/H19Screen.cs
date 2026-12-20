using System;
using System.Collections.Generic;
using System.Text;

namespace MT_MDM.Terminal
{
    [Flags]
    public enum CellAttr : byte
    {
        None = 0,
        Reverse = 1,
        Graphics = 2,
    }

    /// <summary>One character cell: the byte the host sent plus its attributes.</summary>
    public struct Cell
    {
        public byte Ch;
        public CellAttr Attr;

        public Cell(byte ch, CellAttr attr) { Ch = ch; Attr = attr; }

        public static readonly Cell Blank = new Cell(0x20, CellAttr.None);
    }

    /// <summary>
    /// Heathkit H19 terminal emulation core (no UI). 80x24 screen plus the 25th (status) line,
    /// Heath-mode escape sequences, a working subset of the H19 ANSI mode, and a scrollback history.
    /// Feed received bytes to <see cref="Process(byte)"/>; replies to the host come out of <see cref="Reply"/>.
    /// </summary>
    public class H19Screen
    {
        public const int Cols = 80;
        public const int Rows = 24;            // main screen rows
        public const int StatusRow = 24;       // index of the 25th line

        private readonly Cell[][] _lines = new Cell[Rows + 1][];
        private readonly ScrollbackBuffer _history;

        // Cursor
        public int CursorRow { get; private set; }
        public int CursorCol { get; private set; }
        private bool _atEnd;                   // a character was written in column 80
        private int _savedRow, _savedCol;

        // Modes
        public bool ReverseVideo { get; private set; }
        public bool GraphicsMode { get; private set; }
        public bool InsertMode { get; private set; }
        public bool WrapAtEnd { get; set; }
        public bool Line25Enabled { get; private set; }
        public bool BlockCursor { get; private set; }
        public bool CursorOff { get; private set; }
        public bool KeypadShifted { get; private set; }
        public bool AltKeypad { get; private set; }
        public bool AutoLfOnCr { get; set; }
        public bool AutoCrOnLf { get; set; }
        public bool KeyboardDisabled { get; private set; }
        public bool HoldScreen { get; private set; }
        public bool AnsiMode { get; private set; }
        public bool KeyClickOff { get; private set; }

        /// <summary>Copy the visible screen into scrollback when it is erased with ESC E.</summary>
        public bool PushClearedScreenToHistory { get; set; } = true;

        /// <summary>Power-up defaults for options the host can change (restored by ESC z).</summary>
        public bool DefaultWrap { get; set; }
        public bool DefaultAutoLf { get; set; }
        public bool DefaultAutoCr { get; set; }

        /// <summary>Incremented on every visible change; the view repaints when it moves.</summary>
        public int Version { get; private set; }

        /// <summary>Bytes the terminal sends back to the host (ESC Z, ESC n, transmit page...).</summary>
        public event Action<byte[]> Reply;
        public event Action Bell;

        // Escape parser
        private enum PState { Normal, Esc, EscY1, EscY2, SetMode, ResetMode, BaudRate, Csi }
        private PState _state = PState.Normal;
        private int _pendingRow;
        private readonly StringBuilder _csi = new StringBuilder();

        public H19Screen(int historyLines = 10000)
        {
            _history = new ScrollbackBuffer(historyLines);
            for (int i = 0; i <= Rows; i++) _lines[i] = NewLine();
            Reset();
        }

        public ScrollbackBuffer History => _history;

        public Cell[] GetLine(int row) => _lines[row];

        private static Cell[] NewLine()
        {
            var l = new Cell[Cols];
            for (int i = 0; i < Cols; i++) l[i] = Cell.Blank;
            return l;
        }

        private void Changed() { unchecked { Version++; } }

        /// <summary>ESC z: power-up state. The screen is cleared but scrollback is kept.</summary>
        public void Reset()
        {
            for (int i = 0; i <= Rows; i++) ClearLine(_lines[i], 0, Cols);
            CursorRow = CursorCol = 0;
            _savedRow = _savedCol = 0;
            _atEnd = false;
            ReverseVideo = GraphicsMode = InsertMode = false;
            WrapAtEnd = DefaultWrap;
            AutoLfOnCr = DefaultAutoLf;
            AutoCrOnLf = DefaultAutoCr;
            Line25Enabled = false;
            BlockCursor = false;
            CursorOff = false;
            KeypadShifted = AltKeypad = false;
            KeyboardDisabled = HoldScreen = AnsiMode = KeyClickOff = false;
            _state = PState.Normal;
            Changed();
        }

        public void Process(byte[] data, int offset, int count)
        {
            for (int i = 0; i < count; i++) Process(data[offset + i]);
        }

        public void Process(byte b)
        {
            b &= 0x7F;      // the H19 uses 7-bit characters

            // CAN / SUB abort any sequence in progress
            if (_state != PState.Normal && (b == 0x18 || b == 0x1A))
            {
                _state = PState.Normal;
                return;
            }

            switch (_state)
            {
                case PState.Normal: Normal(b); break;
                case PState.Esc: _state = PState.Normal; if (AnsiMode) AnsiEscape(b); else HeathEscape(b); break;
                case PState.EscY1: _pendingRow = b - 0x20; _state = PState.EscY2; break;
                case PState.EscY2: _state = PState.Normal; DirectCursor(_pendingRow, b - 0x20); break;
                case PState.SetMode: _state = PState.Normal; SetMode(b, true); break;
                case PState.ResetMode: _state = PState.Normal; SetMode(b, false); break;
                case PState.BaudRate: _state = PState.Normal; break;        // ESC r Bn: ignored
                case PState.Csi: CsiByte(b); break;
            }
        }

        private void Normal(byte b)
        {
            switch (b)
            {
                case 0x00: return;                                  // NUL
                case 0x07: Bell?.Invoke(); return;                  // BEL
                case 0x08: CursorLeft(); return;                    // BS
                case 0x09: Tab(); return;                           // HT
                case 0x0A:                                          // LF
                    LineFeed();
                    if (AutoCrOnLf) CarriageReturn();
                    return;
                case 0x0D:                                          // CR
                    CarriageReturn();
                    if (AutoLfOnCr) LineFeed();
                    return;
                case 0x1B: _state = PState.Esc; return;             // ESC
                case 0x7F: return;                                  // DEL: not displayed
            }
            if (b < 0x20) return;                                   // other controls ignored
            PutChar(b);
        }

        // ---------------------------------------------------------------- characters

        private void PutChar(byte b)
        {
            if (_atEnd)
            {
                if (!WrapAtEnd || CursorRow == StatusRow) return;   // discard at end of line
                CursorCol = 0;
                _atEnd = false;
                LineFeed();
            }

            var attr = CellAttr.None;
            if (ReverseVideo) attr |= CellAttr.Reverse;
            if (GraphicsMode && b >= 0x5E && b <= 0x7E) attr |= CellAttr.Graphics;

            var line = _lines[CursorRow];
            if (InsertMode)
            {
                Array.Copy(line, CursorCol, line, CursorCol + 1, Cols - CursorCol - 1);
            }
            line[CursorCol] = new Cell(b, attr);

            if (CursorCol < Cols - 1) CursorCol++;
            else _atEnd = true;
            Changed();
        }

        // ---------------------------------------------------------------- cursor motion

        private void CarriageReturn() { CursorCol = 0; _atEnd = false; Changed(); }

        private void LineFeed()
        {
            _atEnd = false;
            if (CursorRow == StatusRow) { Changed(); return; }      // no scrolling on the 25th line
            if (CursorRow < Rows - 1) CursorRow++;
            else ScrollUp();
            Changed();
        }

        private void ReverseIndex()
        {
            _atEnd = false;
            if (CursorRow == StatusRow) return;
            if (CursorRow > 0) CursorRow--;
            else
            {
                // scroll down: insert a blank line at the top
                var bottom = _lines[Rows - 1];
                Array.Copy(_lines, 0, _lines, 1, Rows - 1);
                ClearLine(bottom, 0, Cols);
                _lines[0] = bottom;
            }
            Changed();
        }

        private void ScrollUp()
        {
            _history.Add(_lines[0]);
            var top = _lines[0];
            Array.Copy(_lines, 1, _lines, 0, Rows - 1);
            ClearLine(top, 0, Cols);
            _lines[Rows - 1] = top;
            Changed();
        }

        private void CursorLeft()
        {
            _atEnd = false;
            if (CursorCol > 0) CursorCol--;
            Changed();
        }

        private void CursorRight()
        {
            if (CursorCol < Cols - 1) CursorCol++;
            Changed();
        }

        private void CursorUp()
        {
            _atEnd = false;
            if (CursorRow > 0 && CursorRow != StatusRow) CursorRow--;
            Changed();
        }

        private void CursorDown()
        {
            _atEnd = false;
            if (CursorRow < Rows - 1) CursorRow++;
            Changed();
        }

        private void Tab()
        {
            // Stops are fixed at columns 9, 17 ... 73. From column 73 to 79 TAB moves one column;
            // at column 80 it does not move.
            if (_atEnd) return;
            if (CursorCol < 72) CursorCol = (CursorCol / 8 + 1) * 8;
            else if (CursorCol < Cols - 1) CursorCol++;
            Changed();
        }

        private void DirectCursor(int row, int col)
        {
            _atEnd = false;
            if (row >= 0 && row < Rows) CursorRow = row;
            else if (row == StatusRow && Line25Enabled) CursorRow = StatusRow;
            // an invalid row leaves the cursor on its current row (H19 behaviour)
            if (col >= 0) CursorCol = Math.Min(col, Cols - 1);
            Changed();
        }

        private void Home()
        {
            _atEnd = false;
            CursorRow = 0;
            CursorCol = 0;
            Changed();
        }

        // ---------------------------------------------------------------- erasing / editing

        private static void ClearLine(Cell[] line, int from, int to)
        {
            for (int i = Math.Max(0, from); i < Math.Min(Cols, to); i++) line[i] = Cell.Blank;
        }

        private static bool IsBlank(Cell[] line)
        {
            for (int i = 0; i < Cols; i++)
                if (line[i].Ch != 0x20 || line[i].Attr != CellAttr.None) return false;
            return true;
        }

        private void ClearScreen()
        {
            if (CursorRow == StatusRow)
            {
                ClearLine(_lines[StatusRow], 0, Cols);
                CursorCol = 0;
                _atEnd = false;
                Changed();
                return;
            }

            if (PushClearedScreenToHistory)
            {
                int last = Rows - 1;
                while (last >= 0 && IsBlank(_lines[last])) last--;
                for (int i = 0; i <= last; i++) _history.Add(_lines[i]);
            }
            for (int i = 0; i < Rows; i++) ClearLine(_lines[i], 0, Cols);
            Home();
        }

        private void EraseToEndOfPage()
        {
            ClearLine(_lines[CursorRow], CursorCol, Cols);
            if (CursorRow != StatusRow)
                for (int i = CursorRow + 1; i < Rows; i++) ClearLine(_lines[i], 0, Cols);
            Changed();
        }

        private void EraseBeginningOfDisplay()
        {
            ClearLine(_lines[CursorRow], 0, CursorCol + 1);
            if (CursorRow != StatusRow)
                for (int i = 0; i < CursorRow; i++) ClearLine(_lines[i], 0, Cols);
            Changed();
        }

        private void InsertLine()
        {
            _atEnd = false;
            if (CursorRow == StatusRow) { ClearLine(_lines[StatusRow], 0, Cols); CursorCol = 0; Changed(); return; }
            var bottom = _lines[Rows - 1];
            Array.Copy(_lines, CursorRow, _lines, CursorRow + 1, Rows - 1 - CursorRow);
            ClearLine(bottom, 0, Cols);
            _lines[CursorRow] = bottom;
            CursorCol = 0;
            Changed();
        }

        private void DeleteLine()
        {
            _atEnd = false;
            if (CursorRow == StatusRow) { ClearLine(_lines[StatusRow], 0, Cols); CursorCol = 0; Changed(); return; }
            var removed = _lines[CursorRow];
            Array.Copy(_lines, CursorRow + 1, _lines, CursorRow, Rows - 1 - CursorRow);
            ClearLine(removed, 0, Cols);
            _lines[Rows - 1] = removed;
            CursorCol = 0;
            Changed();
        }

        private void DeleteChar()
        {
            var line = _lines[CursorRow];
            Array.Copy(line, CursorCol + 1, line, CursorCol, Cols - CursorCol - 1);
            line[Cols - 1] = Cell.Blank;
            Changed();
        }

        private void InsertChars(int n)
        {
            var line = _lines[CursorRow];
            n = Math.Min(n, Cols - CursorCol);
            Array.Copy(line, CursorCol, line, CursorCol + n, Cols - CursorCol - n);
            ClearLine(line, CursorCol, CursorCol + n);
            Changed();
        }

        // ---------------------------------------------------------------- Heath mode escapes

        private void HeathEscape(byte b)
        {
            switch ((char)b)
            {
                // cursor functions
                case 'H': Home(); break;
                case 'C': CursorRight(); break;
                case 'D': CursorLeft(); break;
                case 'B': CursorDown(); break;
                case 'A': CursorUp(); break;
                case 'I': ReverseIndex(); break;
                case 'n': SendReply(new byte[] { 0x1B, (byte)'Y', (byte)(CursorRow + 0x20), (byte)(CursorCol + 0x20) }); break;
                case 'j': _savedRow = CursorRow; _savedCol = CursorCol; break;
                case 'k': CursorRow = _savedRow; CursorCol = _savedCol; _atEnd = false; Changed(); break;
                case 'Y': _state = PState.EscY1; break;

                // erasing and editing
                case 'E': ClearScreen(); break;
                case 'b': EraseBeginningOfDisplay(); break;
                case 'J': EraseToEndOfPage(); break;
                case 'l': ClearLine(_lines[CursorRow], 0, Cols); Changed(); break;
                case 'o': ClearLine(_lines[CursorRow], 0, CursorCol + 1); Changed(); break;
                case 'K': ClearLine(_lines[CursorRow], CursorCol, Cols); Changed(); break;
                case 'L': InsertLine(); break;
                case 'M': DeleteLine(); break;
                case 'N': DeleteChar(); break;
                case '@': InsertMode = true; break;
                case 'O': InsertMode = false; break;

                // configuration
                case 'z': Reset(); break;
                case 'r': _state = PState.BaudRate; break;
                case 'x': _state = PState.SetMode; break;
                case 'y': _state = PState.ResetMode; break;
                case '<': AnsiMode = true; break;

                // operating modes
                case '[': HoldScreen = true; break;
                case '\\': HoldScreen = false; break;
                case 'p': ReverseVideo = true; break;
                case 'q': ReverseVideo = false; break;
                case 'F': GraphicsMode = true; break;
                case 'G': GraphicsMode = false; break;
                case 't': KeypadShifted = true; break;
                case 'u': KeypadShifted = false; break;
                case '=': AltKeypad = true; break;
                case '>': AltKeypad = false; break;
                case '}': KeyboardDisabled = true; break;
                case '{': KeyboardDisabled = false; break;
                case 'v': WrapAtEnd = true; break;
                case 'w': WrapAtEnd = false; break;

                // reports
                case 'Z': SendReply(new byte[] { 0x1B, (byte)'/', (byte)'K' }); break;
                case ']': TransmitLines(StatusRow, StatusRow); break;
                case '#': TransmitLines(0, Rows - 1); break;
            }
            Changed();
        }

        private void SetMode(byte b, bool on)
        {
            switch ((char)b)
            {
                case '1':
                    Line25Enabled = on;
                    if (!on)
                    {
                        ClearLine(_lines[StatusRow], 0, Cols);
                        if (CursorRow == StatusRow) { CursorRow = Rows - 1; _atEnd = false; }
                    }
                    break;
                case '2': KeyClickOff = on; break;
                case '3': HoldScreen = on; break;
                case '4': BlockCursor = on; break;
                case '5': CursorOff = on; break;
                case '6': KeypadShifted = on; break;
                case '7': AltKeypad = on; break;
                case '8': AutoLfOnCr = on; break;
                case '9': AutoCrOnLf = on; break;
            }
            Changed();
        }

        /// <summary>
        /// Transmit Page / Transmit 25th Line: the characters as shown, with the escape sequences that
        /// enter and exit reverse video and graphics mode wherever those change, then one CR and the bell.
        /// If the 25th line is requested but not enabled, only the CR is sent.
        /// </summary>
        private void TransmitLines(int first, int last)
        {
            var sb = new List<byte>();
            if (first != StatusRow || Line25Enabled)
            {
                bool rev = false, gfx = false;
                for (int r = first; r <= last; r++)
                    foreach (var c in _lines[r])
                    {
                        bool cRev = (c.Attr & CellAttr.Reverse) != 0, cGfx = (c.Attr & CellAttr.Graphics) != 0;
                        if (cRev != rev) { AddModeEscape(sb, cRev ? "p" : "q", cRev ? "[7m" : "[m"); rev = cRev; }
                        if (cGfx != gfx) { AddModeEscape(sb, cGfx ? "F" : "G", cGfx ? "[10m" : "[11m"); gfx = cGfx; }
                        sb.Add(c.Ch);
                    }
                if (rev) AddModeEscape(sb, "q", "[m");
                if (gfx) AddModeEscape(sb, "G", "[11m");
            }
            sb.Add(0x0D);
            SendReply(sb.ToArray());
            Bell?.Invoke();
        }

        private void AddModeEscape(List<byte> sb, string heath, string ansi)
        {
            sb.Add(0x1B);
            sb.AddRange(Encoding.ASCII.GetBytes(AnsiMode ? ansi : heath));
        }

        private void SendReply(byte[] data) => Reply?.Invoke(data);

        // ---------------------------------------------------------------- ANSI mode (subset)

        private void AnsiEscape(byte b)
        {
            switch ((char)b)
            {
                case '[': _csi.Clear(); _state = PState.Csi; break;
                case 'M': ReverseIndex(); break;
                case 'D': LineFeed(); break;
                case 'E': CarriageReturn(); LineFeed(); break;
                case '7': _savedRow = CursorRow; _savedCol = CursorCol; break;
                case '8': CursorRow = _savedRow; CursorCol = _savedCol; _atEnd = false; Changed(); break;
                case '=': AltKeypad = true; break;
                case '>': AltKeypad = false; break;
                case 'c': Reset(); break;
                case 'Z': SendReply(Encoding.ASCII.GetBytes("\u001b[?1;0c")); break;
            }
        }

        private void CsiByte(byte b)
        {
            if (b >= 0x40 && b <= 0x7E)
            {
                _state = PState.Normal;
                ExecuteCsi((char)b, _csi.ToString());
                return;
            }
            if (_csi.Length < 32) _csi.Append((char)b);
            else _state = PState.Normal;
        }

        private static int[] ParseParams(string s, out bool priv)
        {
            priv = s.StartsWith("?") || s.StartsWith(">");
            if (priv) s = s.Substring(1);
            if (s.Length == 0) return new int[0];
            var parts = s.Split(';');
            var r = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++) int.TryParse(parts[i], out r[i]);
            return r;
        }

        private static int P(int[] p, int i, int def) => (i < p.Length && p[i] != 0) ? p[i] : def;

        private void ExecuteCsi(char final, string paramText)
        {
            var p = ParseParams(paramText, out bool priv);
            int n = P(p, 0, 1);
            switch (final)
            {
                case 'A': for (int i = 0; i < n; i++) CursorUp(); break;
                case 'B': for (int i = 0; i < n; i++) CursorDown(); break;
                case 'C': for (int i = 0; i < n; i++) CursorRight(); break;
                case 'D': for (int i = 0; i < n; i++) CursorLeft(); break;
                case 'H':
                case 'f': DirectCursor(P(p, 0, 1) - 1, P(p, 1, 1) - 1); break;
                case 'J':
                    switch (p.Length > 0 ? p[0] : 0)
                    {
                        case 0: EraseToEndOfPage(); break;
                        case 1: EraseBeginningOfDisplay(); break;
                        case 2: ClearScreen(); break;        // clears and homes the cursor, like ESC E
                    }
                    break;
                case 'K':
                    switch (p.Length > 0 ? p[0] : 0)
                    {
                        case 0: ClearLine(_lines[CursorRow], CursorCol, Cols); break;
                        case 1: ClearLine(_lines[CursorRow], 0, CursorCol + 1); break;
                        case 2: ClearLine(_lines[CursorRow], 0, Cols); break;
                    }
                    Changed();
                    break;
                case 'L': for (int i = 0; i < n; i++) InsertLine(); break;
                case 'M': for (int i = 0; i < n; i++) DeleteLine(); break;
                case 'P': for (int i = 0; i < n; i++) DeleteChar(); break;
                case '@': InsertChars(n); break;
                case 'm':
                    if (p.Length == 0) { ReverseVideo = false; break; }
                    foreach (var v in p)
                    {
                        if (v == 0) { ReverseVideo = false; GraphicsMode = false; }
                        else if (v == 7) ReverseVideo = true;
                        else if (v == 10) GraphicsMode = true;
                        else if (v == 11) GraphicsMode = false;
                    }
                    break;
                case 'h':
                case 'l':
                    {
                        bool on = final == 'h';
                        char prefix = paramText.Length > 0 ? paramText[0] : ' ';
                        foreach (var v in p)
                        {
                            if (prefix == '>')
                            {
                                // ESC [ > Ps h / l: the H19 set/reset modes 1-9 (same as ESC x / ESC y)
                                if (v >= 1 && v <= 9) SetMode((byte)('0' + v), on);
                            }
                            else if (prefix == '?')
                            {
                                // The manual gives ESC [ ? 2 h (p.77) and ESC [ ? 2 l (p.83): accept both
                                if (v == 2) AnsiMode = false;
                                else if (v == 7) WrapAtEnd = on;
                            }
                            else
                            {
                                if (v == 2) KeyboardDisabled = on;             // KAM
                                else if (v == 4) InsertMode = on;              // IRM
                                else if (v == 20) AutoLfOnCr = on;             // LNM
                            }
                        }
                    }
                    break;
                case 'q': if (!priv) TransmitLines(StatusRow, StatusRow); break;   // PX25
                case 'p': if (!priv) TransmitLines(0, Rows - 1); break;            // PXMT
                case 'n':
                    if (n == 6) SendReply(Encoding.ASCII.GetBytes($"\u001b[{CursorRow + 1};{CursorCol + 1}R"));
                    break;
                case 's': _savedRow = CursorRow; _savedCol = CursorCol; break;
                case 'u': CursorRow = _savedRow; CursorCol = _savedCol; _atEnd = false; break;
                case 'z': Reset(); break;
            }
            Changed();
        }

        // ---------------------------------------------------------------- text export

        /// <summary>Unicode stand-ins for the H19 graphics characters, used when copying text.</summary>
        private static readonly string GraphicsText =
            //^    _    `    a    b    c    d    e    f    g    h    i    j    k    l    m    n    o
            "●◥│─┼┐┘└┌±→▒÷↓▗▖▘▝" +
            //p    q    r    s    t    u    v    w    x    y    z    {    |    }    ~
            "▀▐◤┬┤┴├╳╱╲▔▁▏▕¶";

        public static char CellToChar(Cell c)
        {
            if ((c.Attr & CellAttr.Graphics) != 0 && c.Ch >= 0x5E && c.Ch <= 0x7E)
                return GraphicsText[c.Ch - 0x5E];
            return c.Ch >= 0x20 && c.Ch < 0x7F ? (char)c.Ch : ' ';
        }

        public static string LineToString(Cell[] line, int from = 0, int to = Cols)
        {
            var sb = new StringBuilder(Cols);
            for (int i = Math.Max(0, from); i < Math.Min(to, line.Length); i++) sb.Append(CellToChar(line[i]));
            return sb.ToString().TrimEnd(' ');
        }

        /// <summary>Total lines that can be viewed: scrollback history plus the 24 screen rows.</summary>
        public int TotalLines => _history.Count + Rows;

        /// <summary>Line by index into history+screen (0 = oldest history line).</summary>
        public Cell[] GetCombinedLine(int index)
        {
            if (index < _history.Count) return _history[index];
            return _lines[index - _history.Count];
        }

        /// <summary>
        /// The last <paramref name="count"/> lines shown on the terminal (scrollback followed by the
        /// screen down to the last non-blank row), as text with CRLF line ends.
        /// </summary>
        public string GetLastLinesText(int count)
        {
            int lastScreen = Rows - 1;
            while (lastScreen >= 0 && IsBlank(_lines[lastScreen])) lastScreen--;
            int total = _history.Count + lastScreen + 1;
            int start = Math.Max(0, total - count);
            var sb = new StringBuilder();
            for (int i = start; i < total; i++)
            {
                sb.Append(LineToString(GetCombinedLine(i)));
                sb.Append("\r\n");
            }
            return sb.ToString();
        }

        public void ClearHistory()
        {
            _history.Clear();
            Changed();
        }
    }

    /// <summary>Fixed-capacity ring of scrolled-off lines.</summary>
    public class ScrollbackBuffer
    {
        private Cell[][] _ring;
        private int _start, _count;

        /// <summary>Number of lines ever discarded off the top (lets callers keep stable line numbers).</summary>
        public long Dropped { get; private set; }

        public ScrollbackBuffer(int capacity) { _ring = new Cell[Math.Max(1, capacity)][]; }

        public int Capacity => _ring.Length;
        public int Count => _count;

        public Cell[] this[int i] => _ring[(_start + i) % _ring.Length];

        public void Add(Cell[] line)
        {
            var copy = (Cell[])line.Clone();
            if (_count < _ring.Length)
            {
                _ring[(_start + _count) % _ring.Length] = copy;
                _count++;
            }
            else
            {
                _ring[_start] = copy;
                _start = (_start + 1) % _ring.Length;
                Dropped++;
            }
        }

        public void Clear()
        {
            Dropped += _count;
            _ring = new Cell[_ring.Length][];
            _start = _count = 0;
        }

        public void Resize(int capacity)
        {
            var lines = new List<Cell[]>();
            for (int i = 0; i < _count; i++) lines.Add(this[i]);
            _ring = new Cell[Math.Max(1, capacity)][];
            _start = _count = 0;
            int skip = Math.Max(0, lines.Count - _ring.Length);
            Dropped += skip;
            for (int i = skip; i < lines.Count; i++) { _ring[_count++] = lines[i]; }
        }
    }
}
