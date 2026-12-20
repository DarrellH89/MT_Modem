using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace MT_MDM.Terminal
{
    /// <summary>
    /// Draws an <see cref="H19Screen"/> with the original H19 font ROM, handles the keyboard,
    /// the scrollback view (scroll bar, mouse wheel, Shift+PgUp/PgDn) and mouse selection.
    /// </summary>
    public class TerminalView : Control
    {
        private const int SrcW = H19Screen.Cols * H19Font.GlyphWidth;               // 640
        private const int TextRows = H19Screen.Rows + 1;                            // 25
        private const int SrcH = TextRows * H19Font.GlyphHeight * 2;               // 500: each scan line doubled

        private H19Screen _screen;
        private readonly H19Font _font;
        private readonly VScrollBar _scrollBar = new VScrollBar();
        private readonly Timer _timer = new Timer();
        private readonly Bitmap _frame = new Bitmap(SrcW, SrcH, PixelFormat.Format32bppRgb);
        private readonly int[] _pixels = new int[SrcW * SrcH];

        private int _lastVersion = -1;
        private bool _blinkOn = true;
        private int _blinkTicks;
        private int _scrollBack;                 // lines scrolled back from the live screen
        private int _lastHistoryCount;
        private bool _dirty = true;
        private bool _updatingScrollBar;

        // selection, in absolute line numbers (history.Dropped + combined index)
        private bool _selecting, _hasSelection;
        private long _selStartLine, _selEndLine;
        private int _selStartCol, _selEndCol;

        public KeyMap KeyMap { get; set; } = new KeyMap();
        public Color ForeColorTerm { get; set; } = Color.FromArgb(0x33, 0xFF, 0x66);
        public Color BackColorTerm { get; set; } = Color.Black;
        public bool KeepAspect { get; set; } = true;
        public bool Scanlines { get; set; }
        public bool BlinkCursor { get; set; } = true;
        public bool CopyOnSelect { get; set; } = true;
        public bool BackspaceSendsDel { get; set; }

        /// <summary>Draw with the Heathkit19 TrueType font at the window's resolution instead of the ROM bitmap.</summary>
        public bool UseTrueType
        {
            get => _useTrueType;
            set { if (_useTrueType != value) { _useTrueType = value; _dirty = true; Invalidate(); } }
        }

        private bool _useTrueType;
        private TtfGlyphs _ttf;
        private Bitmap _ttfFrame;
        private int[] _ttfPixels;
        private bool TrueTypeActive => _useTrueType && TtfGlyphs.Available;

        /// <summary>Bytes typed by the user, ready to send to the host.</summary>
        public event Action<byte[]> SendBytes;
        public event Action SendBreak;
        public event Action PasteRequested;
        /// <summary>Raised when the scrollback position changes (0 = live).</summary>
        public event Action<int> ScrollBackChanged;

        public TerminalView()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer
                     | ControlStyles.Selectable | ControlStyles.ResizeRedraw, true);
            TabStop = true;
            BackColor = Color.Black;
            Cursor = Cursors.IBeam;
            _font = H19Font.Load();

            _scrollBar.Dock = DockStyle.Right;
            _scrollBar.Cursor = Cursors.Default;
            _scrollBar.TabStop = false;
            _scrollBar.Scroll += (s, e) => { if (!_updatingScrollBar) SetScrollBackFromBar(); };
            _scrollBar.ValueChanged += (s, e) => { if (!_updatingScrollBar) SetScrollBackFromBar(); };
            Controls.Add(_scrollBar);

            var menu = new ContextMenuStrip();
            menu.Items.Add("Copy", null, (s, e) => CopySelection());
            menu.Items.Add("Paste", null, (s, e) => PasteRequested?.Invoke());
            menu.Items.Add("Select All", null, (s, e) => SelectAll());
            ContextMenuStrip = menu;

            _timer.Interval = 30;
            _timer.Tick += Timer_Tick;
            _timer.Start();
        }

        public bool FontLoaded => _font != null;

        public H19Screen Screen
        {
            get => _screen;
            set { _screen = value; _scrollBack = 0; _dirty = true; UpdateScrollBar(); Invalidate(); }
        }

        public int ScrollBack => _scrollBack;

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _timer.Dispose(); _frame.Dispose(); _ttfFrame?.Dispose(); }
            base.Dispose(disposing);
        }

        // ------------------------------------------------------------------ refresh

        private void Timer_Tick(object sender, EventArgs e)
        {
            if (_screen == null) return;

            if (BlinkCursor && ++_blinkTicks >= 16)
            {
                _blinkTicks = 0;
                _blinkOn = !_blinkOn;
                _dirty = true;
            }
            else if (!BlinkCursor && !_blinkOn) { _blinkOn = true; _dirty = true; }

            if (_screen.Version != _lastVersion)
            {
                _lastVersion = _screen.Version;
                // keep the view still while the user is looking back in the history
                int added = _screen.History.Count - _lastHistoryCount;
                if (_scrollBack > 0 && added > 0) _scrollBack = Math.Min(_scrollBack + added, _screen.History.Count);
                _lastHistoryCount = _screen.History.Count;
                if (_scrollBack > _screen.History.Count) _scrollBack = _screen.History.Count;
                UpdateScrollBar();
                _dirty = true;
            }
            if (_dirty) Invalidate();
        }

        /// <summary>Force a redraw (after colours or options change).</summary>
        public void Refresh2() { _dirty = true; Invalidate(); }

        private void UpdateScrollBar()
        {
            if (_screen == null) return;
            _updatingScrollBar = true;
            int hist = _screen.History.Count;
            _scrollBar.Minimum = 0;
            _scrollBar.LargeChange = H19Screen.Rows;
            _scrollBar.SmallChange = 1;
            _scrollBar.Maximum = hist + H19Screen.Rows - 1;
            _scrollBar.Value = Math.Max(0, Math.Min(hist - _scrollBack, hist));
            _updatingScrollBar = false;
        }

        private void SetScrollBackFromBar()
        {
            SetScrollBack(_screen.History.Count - _scrollBar.Value);
        }

        public void SetScrollBack(int lines)
        {
            if (_screen == null) return;
            lines = Math.Max(0, Math.Min(lines, _screen.History.Count));
            if (lines == _scrollBack) return;
            _scrollBack = lines;
            UpdateScrollBar();
            _dirty = true;
            Invalidate();
            ScrollBackChanged?.Invoke(_scrollBack);
        }

        public void ScrollToBottom() => SetScrollBack(0);

        // ------------------------------------------------------------------ painting

        private Rectangle ScreenRect()
        {
            var area = new Rectangle(0, 0, Math.Max(1, ClientSize.Width - _scrollBar.Width), Math.Max(1, ClientSize.Height));
            if (!KeepAspect) return area;
            // H19 CRT: 4:3
            int w = area.Width, h = w * 3 / 4;
            if (h > area.Height) { h = area.Height; w = h * 4 / 3; }
            return new Rectangle(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h);
        }

        /// <summary>Where the 80 x 25 character cells are drawn.</summary>
        private Rectangle ContentRect()
        {
            var r = ScreenRect();
            if (!TrueTypeActive) return r;
            int cw = Math.Max(2, r.Width / H19Screen.Cols), ch = Math.Max(2, r.Height / TextRows);
            int w = cw * H19Screen.Cols, h = ch * TextRows;
            return new Rectangle(r.X + (r.Width - w) / 2, r.Y + (r.Height - h) / 2, w, h);
        }

        private int TopIndex => _screen.History.Count - _scrollBack;

        /// <summary>Calls <paramref name="draw"/>(row, col, glyph, inverse, cursor) for every cell on view.</summary>
        private void ForEachCell(Action<int, int, int, bool, bool> draw)
        {
            var hist = _screen.History;
            long dropped = hist.Dropped;
            int top = TopIndex;

            for (int row = 0; row < TextRows; row++)
            {
                Cell[] line;
                long absLine = -1;
                if (row < H19Screen.Rows)
                {
                    int idx = top + row;
                    line = _screen.GetCombinedLine(idx);
                    absLine = dropped + idx;
                }
                else line = _screen.GetLine(H19Screen.StatusRow);

                bool cursorRow = !_screen.CursorOff && _blinkOn && row == _screen.CursorRow &&
                                 (_scrollBack == 0 || row == H19Screen.StatusRow);

                for (int col = 0; col < H19Screen.Cols; col++)
                {
                    var cell = line[col];
                    bool inverse = (cell.Attr & CellAttr.Reverse) != 0;
                    if (absLine >= 0 && IsSelected(absLine, col)) inverse = !inverse;
                    draw(row, col, H19Font.GlyphIndex(cell), inverse, cursorRow && col == _screen.CursorCol);
                }
            }
        }

        private bool IsSelected(long absLine, int col)
        {
            if (!_hasSelection && !_selecting) return false;
            long sl = _selStartLine, el = _selEndLine;
            int sc = _selStartCol, ec = _selEndCol;
            if (sl > el || (sl == el && sc > ec)) { (sl, el) = (el, sl); (sc, ec) = (ec, sc); }
            if (absLine < sl || absLine > el) return false;
            if (absLine == sl && col < sc) return false;
            if (absLine == el && col > ec) return false;
            return true;
        }

        private void RenderFrame()
        {
            int fg = ForeColorTerm.ToArgb();
            int bg = BackColorTerm.ToArgb();
            int dimFg = Blend(ForeColorTerm, BackColorTerm, Scanlines ? 0.45 : 1.0);
            int dimBg = Blend(BackColorTerm, BackColorTerm, 1.0);

            ForEachCell((row, col, glyph, inverse, isCursor) =>
            {
                for (int y = 0; y < H19Font.GlyphHeight; y++)
                {
                    int bits = _font != null ? _font.Row(glyph, y) : 0;
                    if (inverse) bits ^= 0xFF;
                    if (isCursor && (_screen.BlockCursor || y == H19Font.GlyphHeight - 1)) bits ^= 0xFF;

                    int py = (row * H19Font.GlyphHeight + y) * 2;
                    int o1 = py * SrcW + col * 8;
                    int o2 = o1 + SrcW;
                    for (int x = 0; x < 8; x++)
                    {
                        bool on = (bits & (0x80 >> x)) != 0;
                        _pixels[o1 + x] = on ? fg : bg;
                        _pixels[o2 + x] = on ? dimFg : dimBg;
                    }
                }
            });

            var data = _frame.LockBits(new Rectangle(0, 0, SrcW, SrcH), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            Marshal.Copy(_pixels, 0, data.Scan0, _pixels.Length);
            _frame.UnlockBits(data);
        }

        /// <summary>Draws the cells with the TrueType glyph masks at native resolution.</summary>
        private void RenderTrueType(Rectangle content)
        {
            int cw = content.Width / H19Screen.Cols, ch = content.Height / TextRows;
            if (_ttf == null || _ttf.Width != cw || _ttf.Height != ch) _ttf = TtfGlyphs.Build(cw, ch, _font);
            if (_ttf == null) return;
            int fw = content.Width, fh = content.Height;
            if (_ttfFrame == null || _ttfFrame.Width != fw || _ttfFrame.Height != fh)
            {
                _ttfFrame?.Dispose();
                _ttfFrame = new Bitmap(fw, fh, PixelFormat.Format32bppRgb);
                _ttfPixels = new int[fw * fh];
            }

            // colour for each coverage level, and a dimmer set for the scan line effect
            var ramp = new int[256];
            var dimRamp = new int[256];
            for (int a = 0; a < 256; a++)
            {
                ramp[a] = Blend(ForeColorTerm, BackColorTerm, a / 255.0);
                dimRamp[a] = Blend(ForeColorTerm, BackColorTerm, a / 255.0 * 0.45);
            }
            // which pixel rows of a cell fall on the odd CRT scan lines (20 per cell)
            var dimRow = new bool[ch];
            for (int y = 0; y < ch; y++) dimRow[y] = Scanlines && ((y * H19Font.GlyphHeight * 2 / ch) & 1) != 0;
            int cursorTop = _screen.BlockCursor ? 0 : ch - Math.Max(2, ch / H19Font.GlyphHeight);

            var pixels = _ttfPixels;
            ForEachCell((row, col, glyph, inverse, isCursor) =>
            {
                var mask = _ttf.Mask(glyph);
                for (int y = 0; y < ch; y++)
                {
                    bool flip = inverse ^ (isCursor && y >= cursorTop);
                    var r = dimRow[y] ? dimRamp : ramp;
                    int src = y * cw;
                    int dst = (row * ch + y) * fw + col * cw;
                    for (int x = 0; x < cw; x++)
                    {
                        int a = mask[src + x];
                        pixels[dst + x] = r[flip ? 255 - a : a];
                    }
                }
            });

            var data = _ttfFrame.LockBits(new Rectangle(0, 0, fw, fh), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
            _ttfFrame.UnlockBits(data);
        }

        private static int Blend(Color a, Color b, double t)
        {
            int r = (int)(a.R * t + b.R * (1 - t));
            int g = (int)(a.G * t + b.G * (1 - t));
            int bl = (int)(a.B * t + b.B * (1 - t));
            return Color.FromArgb(r, g, bl).ToArgb();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColorTerm);
            if (_screen == null) return;

            if (_font == null && !TrueTypeActive)
            {
                g.DrawString("H19 font ROM not found (ROMs\\2716_444-29_H19FONT.BIN).", Font, Brushes.Red, 10, 10);
            }

            var dest = ContentRect();
            if (TrueTypeActive)
            {
                // redraw whenever the window size changed too (the masks are per cell size)
                if (_dirty || _ttfFrame == null || _ttfFrame.Size != dest.Size) { RenderTrueType(dest); _dirty = false; }
                if (_ttfFrame != null) g.DrawImageUnscaled(_ttfFrame, dest.Location);
            }
            else
            {
                if (_dirty) { RenderFrame(); _dirty = false; }
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(_frame, dest, 0, 0, SrcW, SrcH, GraphicsUnit.Pixel);
            }

            if (_scrollBack > 0)
            {
                string s = $" Scrollback: {_scrollBack} line{(_scrollBack == 1 ? "" : "s")} up ";
                using (var f = new Font(FontFamily.GenericSansSerif, 9f))
                {
                    var size = g.MeasureString(s, f);
                    var r = new RectangleF(dest.Right - size.Width - 6, dest.Top + 4, size.Width, size.Height);
                    using (var b = new SolidBrush(Color.FromArgb(200, 255, 200, 0))) g.FillRectangle(b, r);
                    g.DrawString(s, f, Brushes.Black, r.Location);
                }
            }
        }

        // ------------------------------------------------------------------ mouse

        private bool HitTest(Point p, out long absLine, out int col)
        {
            var r = ContentRect();
            int row = (int)((long)(p.Y - r.Y) * TextRows / r.Height);
            col = (int)((long)(p.X - r.X) * H19Screen.Cols / r.Width);
            col = Math.Max(0, Math.Min(H19Screen.Cols - 1, col));
            row = Math.Max(0, Math.Min(H19Screen.Rows - 1, row));
            absLine = _screen.History.Dropped + TopIndex + row;
            return true;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (_screen == null || e.Button != MouseButtons.Left) return;
            HitTest(e.Location, out _selStartLine, out _selStartCol);
            _selEndLine = _selStartLine;
            _selEndCol = _selStartCol;
            _selecting = true;
            _hasSelection = false;
            Capture = true;
            _dirty = true;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_selecting) return;
            var r = ContentRect();
            if (e.Y < r.Top) SetScrollBack(_scrollBack + 1);
            else if (e.Y > r.Top + r.Height * H19Screen.Rows / TextRows) SetScrollBack(_scrollBack - 1);
            HitTest(e.Location, out _selEndLine, out _selEndCol);
            _dirty = true;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!_selecting) return;
            _selecting = false;
            Capture = false;
            _hasSelection = !(_selStartLine == _selEndLine && _selStartCol == _selEndCol);
            if (_hasSelection && CopyOnSelect) CopySelection();
            _dirty = true;
            Invalidate();
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (_screen == null || e.Button != MouseButtons.Left) return;
            // select the word under the mouse
            HitTest(e.Location, out long line, out int col);
            var cells = LineByAbs(line);
            if (cells == null) return;
            int s = col, en = col;
            while (s > 0 && cells[s - 1].Ch > 0x20) s--;
            while (en < H19Screen.Cols - 1 && cells[en + 1].Ch > 0x20) en++;
            _selStartLine = _selEndLine = line;
            _selStartCol = s;
            _selEndCol = en;
            _hasSelection = true;
            if (CopyOnSelect) CopySelection();
            _dirty = true;
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            int lines = e.Delta / 120 * 3;
            if (lines == 0) lines = Math.Sign(e.Delta);
            SetScrollBack(_scrollBack + lines);
        }

        private Cell[] LineByAbs(long absLine)
        {
            long idx = absLine - _screen.History.Dropped;
            if (idx < 0 || idx >= _screen.TotalLines) return null;
            return _screen.GetCombinedLine((int)idx);
        }

        public void ClearSelection() { _hasSelection = false; _selecting = false; _dirty = true; Invalidate(); }

        public void SelectAll()
        {
            if (_screen == null) return;
            _selStartLine = _screen.History.Dropped;
            _selStartCol = 0;
            _selEndLine = _screen.History.Dropped + _screen.TotalLines - 1;
            _selEndCol = H19Screen.Cols - 1;
            _hasSelection = true;
            _dirty = true;
            Invalidate();
            if (CopyOnSelect) CopySelection();
        }

        public string GetSelectedText()
        {
            if (!_hasSelection || _screen == null) return "";
            long sl = _selStartLine, el = _selEndLine;
            int sc = _selStartCol, ec = _selEndCol;
            if (sl > el || (sl == el && sc > ec)) { (sl, el) = (el, sl); (sc, ec) = (ec, sc); }
            var sb = new StringBuilder();
            for (long l = sl; l <= el; l++)
            {
                var cells = LineByAbs(l);
                if (cells == null) continue;
                int from = l == sl ? sc : 0;
                int to = l == el ? ec + 1 : H19Screen.Cols;
                sb.Append(H19Screen.LineToString(cells, from, to));
                if (l != el) sb.Append("\r\n");
            }
            return sb.ToString();
        }

        public void CopySelection()
        {
            var text = GetSelectedText();
            if (text.Length > 0)
            {
                try { Clipboard.SetText(text); } catch { }
            }
        }

        // ------------------------------------------------------------------ keyboard

        protected override bool IsInputKey(Keys keyData)
        {
            if ((keyData & Keys.Alt) != 0) return false;     // leave Alt for the menus
            return true;
        }

        // The keypad ENTER key arrives as Keys.Return like the main one; Windows marks it as an
        // extended key (bit 24 of lParam), which is the only way to tell them apart.
        private bool _numpadEnter;

        protected override void WndProc(ref Message m)
        {
            const int WM_KEYDOWN = 0x0100, VK_RETURN = 0x0D;
            if (m.Msg == WM_KEYDOWN)
                _numpadEnter = (long)m.WParam == VK_RETURN && (((long)m.LParam >> 24) & 1) != 0;
            base.WndProc(ref m);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (_screen == null) return;
            var k = e.KeyData;

            bool handled = true;
            switch (k)
            {
                // scrollback
                case Keys.Shift | Keys.PageUp: SetScrollBack(_scrollBack + H19Screen.Rows - 1); break;
                case Keys.Shift | Keys.PageDown: SetScrollBack(_scrollBack - (H19Screen.Rows - 1)); break;
                case Keys.Shift | Keys.Up: SetScrollBack(_scrollBack + 1); break;
                case Keys.Shift | Keys.Down: SetScrollBack(_scrollBack - 1); break;
                case Keys.Control | Keys.Home: SetScrollBack(_screen.History.Count); break;
                case Keys.Control | Keys.End: SetScrollBack(0); break;
                // clipboard
                case Keys.Control | Keys.Shift | Keys.C: CopySelection(); break;
                case Keys.Control | Keys.Shift | Keys.V:
                case Keys.Shift | Keys.Insert: PasteRequested?.Invoke(); break;
                default: handled = false; break;
            }
            if (handled) { e.Handled = e.SuppressKeyPress = true; return; }

            if (KeyMap.TryGet(k, out var h19, out var literal))
            {
                e.Handled = e.SuppressKeyPress = true;
                if (h19 == H19Key.Break) { SendBreak?.Invoke(); return; }
                if (_screen.KeyboardDisabled) return;
                // cursor and edit keys are keypad keys on the H19, so they follow the keypad mode:
                // unshifted Left sends "4", shifted (or after ESC t) it sends ESC D
                char padKey = literal == null ? H19Keys.KeypadKeyFor(h19) : '\0';
                if (padKey != '\0') Typed(H19Keys.Keypad(padKey, (k & Keys.Shift) != 0, _screen));
                else Typed(literal ?? H19Keys.Sequence(h19, _screen));
                return;
            }

            if (_screen.KeyboardDisabled)
            {
                if ((k & Keys.Alt) == 0) e.SuppressKeyPress = true;
                return;
            }

            // H19 keypad: digits, '.', and ENTER follow the keypad modes (ESC t, ESC =)
            if ((k & (Keys.Control | Keys.Alt)) == 0)
            {
                Keys code = k & Keys.KeyCode;
                char pad = '\0';
                if (code >= Keys.NumPad0 && code <= Keys.NumPad9) pad = (char)('0' + (code - Keys.NumPad0));
                else if (code == Keys.Decimal) pad = '.';
                else if (code == Keys.Return && _numpadEnter) pad = '\r';
                if (pad != '\0')
                {
                    e.Handled = e.SuppressKeyPress = true;
                    Typed(H19Keys.Keypad(pad, (k & Keys.Shift) != 0, _screen));
                    return;
                }
            }

            if (k == Keys.Back && BackspaceSendsDel) { e.Handled = e.SuppressKeyPress = true; Typed(new byte[] { 0x7F }); return; }
            if (k == (Keys.Control | Keys.Space) || k == (Keys.Control | Keys.Shift | Keys.D2))
            {
                e.Handled = e.SuppressKeyPress = true; Typed(new byte[] { 0x00 }); return;
            }
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            e.Handled = true;
            if (_screen == null || _screen.KeyboardDisabled) return;
            char c = e.KeyChar;
            if (c < 0x80) Typed(new[] { (byte)c });
        }

        private void Typed(byte[] data)
        {
            if (data == null || data.Length == 0) return;
            if (_hasSelection) ClearSelection();
            ScrollToBottom();
            SendBytes?.Invoke(data);
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); _dirty = true; Invalidate(); }
    }
}
