using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace MT_MDM.Terminal
{
    /// <summary>
    /// Renders the Heathkit19 TrueType font into a set of per-cell coverage masks (0-255) at a given
    /// cell size, indexed like the H19 ROM (0x00-0x1F graphics, 0x20-0x7E text, 0x7F graphics).
    ///
    /// The font is drawn on the H19 dot grid: one dot is 1/9 em (2048/9 units) square, the
    /// line is 13 dots (1.444 em), and the 8 x 10 character cell sits on dot rows 3-12.
    /// The font's glyphs have had their left margins trimmed (each starts at the same left
    /// bearing), so each glyph is moved across to start in the same dot column as its ROM
    /// glyph. That puts the vertical strokes of the graphics characters in the middle of the
    /// cell where they join the corners and tees.
    /// The ROM glyph 0x7F (graphics '^') is not in the font, so it is scaled up from the ROM.
    /// </summary>
    public sealed class TtfGlyphs
    {
        private const float Dot = 1f / 9f;                 // em
        private const float CellTop = 3 * Dot;            // em below the top of the line
        private const float CellW = 8 * Dot, CellH = 10 * Dot;
        private const float FontLsb = 200f / 2048f;       // left bearing of the glyphs, used without the ROM

        // Characters whose Heathkit19.ttf outline differs from the H19 ROM; these are drawn from the ROM dots.
        private const string RomOnly = "BCGJMa8";

        private static FontFamily _family;
        private static bool _loadTried;
        private static IntPtr _fontMem;                    // must stay allocated while the font is used
        private static readonly PrivateFontCollection _pfc = new PrivateFontCollection();

        public int Width { get; }
        public int Height { get; }
        private readonly byte[][] _masks = new byte[128][];

        public static bool Available => LoadFamily() != null;

        private static FontFamily LoadFamily()
        {
            if (_loadTried) return _family;
            _loadTried = true;
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using (var s = asm.GetManifestResourceStream("MT_MDM.Heathkit19.ttf"))
                {
                    if (s != null)
                    {
                        var ms = new MemoryStream();
                        s.CopyTo(ms);
                        var data = ms.ToArray();
                        _fontMem = Marshal.AllocCoTaskMem(data.Length);
                        Marshal.Copy(data, 0, _fontMem, data.Length);
                        _pfc.AddMemoryFont(_fontMem, data.Length);
                        if (_pfc.Families.Length > 0) return _family = _pfc.Families[0];
                    }
                }
            }
            catch { }
            try
            {
                // an installed copy
                var f = new FontFamily("Heathkit19");
                if (f.Name == "Heathkit19") return _family = f;
            }
            catch { }
            return null;
        }

        /// <summary>Returns null when the font can't be loaded.</summary>
        public static TtfGlyphs Build(int cellW, int cellH, H19Font rom)
        {
            var family = LoadFamily();
            if (family == null || cellW < 2 || cellH < 2) return null;
            return new TtfGlyphs(family, cellW, cellH, rom);
        }

        private TtfGlyphs(FontFamily family, int w, int h, H19Font rom)
        {
            Width = w;
            Height = h;
            const float em = 200f;   // draw size in pixels before the transform
            using (var font = new Font(family, em, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var bmp = new Bitmap(w * 2, h, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var sf = (StringFormat)StringFormat.GenericTypographic.Clone())
            {
                sf.FormatFlags |= StringFormatFlags.NoClip | StringFormatFlags.NoWrap;
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int bw = w * 2;
                var px = new int[bw * h];
                var cov = new byte[bw * h];
                for (int i = 0; i < 128; i++)
                {
                    var mask = new byte[w * h];
                    _masks[i] = mask;
                    if (i == 0x20) continue;
                    if (i == 0x7F || (rom != null && RomOnly.IndexOf((char)i) >= 0))
                    {
                        if (rom != null) FromRom(rom, i, mask);
                        continue;
                    }
                    char ch = i < 0x20 ? (char)(0x100 + i) : (char)i;

                    // where the glyph's ink should start, in pixels
                    int romCol = rom != null ? RomLeftColumn(rom, i) : -1;
                    float target = romCol >= 0 ? romCol * (float)w / H19Font.GlyphWidth : (i < 0x20 ? 0f : -1f);

                    float shift = 0f;   // pixels
                    if (target >= 0f)
                    {
                        Render(g, bmp, font, ch, 0f, w, h, em, sf, px, cov);
                        int left = LeftInk(cov, bw, h);
                        if (left < 0) continue;
                        shift = target - left;
                    }
                    else if (i < 0x20) shift = -FontLsb * em * w / (CellW * em);
                    Render(g, bmp, font, ch, shift, w, h, em, sf, px, cov);
                    for (int y = 0; y < h; y++) Buffer.BlockCopy(cov, y * bw, mask, y * w, w);
                }
            }
        }

        private static void Render(Graphics g, Bitmap bmp, Font font, char ch, float shiftPx, int w, int h, float em,
                                   StringFormat sf, int[] px, byte[] cov)
        {
            g.ResetTransform();
            g.Clear(Color.Black);
            g.TranslateTransform(shiftPx, 0);
            g.ScaleTransform(w / (CellW * em), h / (CellH * em));
            g.DrawString(ch.ToString(), font, Brushes.White, 0f, -CellTop * em, sf);
            g.Flush();
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            Marshal.Copy(data.Scan0, px, 0, px.Length);
            bmp.UnlockBits(data);
            for (int p = 0; p < px.Length; p++) cov[p] = (byte)((px[p] >> 8) & 0xFF);  // green channel
        }

        /// <summary>First pixel column at least half covered, or -1 for a blank glyph.</summary>
        private static int LeftInk(byte[] cov, int bw, int h)
        {
            for (int x = 0; x < bw; x++)
                for (int y = 0; y < h; y++)
                    if (cov[y * bw + x] >= 128) return x;
            return -1;
        }

        /// <summary>Leftmost lit dot column of a ROM glyph, or -1 if it is blank.</summary>
        private static int RomLeftColumn(H19Font rom, int index)
        {
            int all = 0;
            for (int y = 0; y < H19Font.GlyphHeight; y++) all |= rom.Row(index, y);
            for (int x = 0; x < H19Font.GlyphWidth; x++)
                if ((all & (0x80 >> x)) != 0) return x;
            return -1;
        }

        /// <summary>
        /// Scales a ROM glyph to the cell, each dot a solid square, with partly covered pixels shaded
        /// by how much of them is covered so every dot comes out the same size, like the font's glyphs.
        /// </summary>
        private void FromRom(H19Font rom, int index, byte[] mask)
        {
            float dx = (float)H19Font.GlyphWidth / Width, dy = (float)H19Font.GlyphHeight / Height;
            for (int y = 0; y < Height; y++)
            {
                float y0 = y * dy, y1 = y0 + dy;
                for (int x = 0; x < Width; x++)
                {
                    float x0 = x * dx, x1 = x0 + dx, area = 0f;
                    for (int r = (int)y0; r < H19Font.GlyphHeight && r < y1; r++)
                    {
                        float hy = Math.Min(y1, r + 1) - Math.Max(y0, r);
                        if (hy <= 0) continue;
                        int bits = rom.Row(index, r);
                        for (int c = (int)x0; c < H19Font.GlyphWidth && c < x1; c++)
                        {
                            if ((bits & (0x80 >> c)) == 0) continue;
                            float wx = Math.Min(x1, c + 1) - Math.Max(x0, c);
                            if (wx > 0) area += wx * hy;
                        }
                    }
                    mask[y * Width + x] = (byte)Math.Min(255, (int)Math.Round(area / (dx * dy) * 255));
                }
            }
        }

        /// <summary>Coverage mask (Width x Height, row major) for a ROM glyph index.</summary>
        public byte[] Mask(int index) => _masks[index & 0x7F];
    }
}
