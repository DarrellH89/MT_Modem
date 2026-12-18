using System.IO;
using System.Reflection;

namespace MT_MDM.Terminal
{
    /// <summary>
    /// The H19 character generator ROM (444-29, 2716): 128 glyphs of 16 bytes, 10 scan lines used,
    /// 8 pixels wide, MSB on the left. ROM 0x00-0x1F and 0x7F hold the graphics characters.
    /// </summary>
    public class H19Font
    {
        public const int GlyphWidth = 8;
        public const int GlyphHeight = 10;

        private readonly byte[] _rom;

        private H19Font(byte[] rom) { _rom = rom; }

        public static H19Font Load()
        {
            // Embedded copy first, then a ROMs folder next to the program.
            var asm = Assembly.GetExecutingAssembly();
            using (var s = asm.GetManifestResourceStream("MT_MDM.H19FONT.BIN"))
            {
                if (s != null)
                {
                    var buf = new byte[2048];
                    int n = 0, r;
                    while (n < buf.Length && (r = s.Read(buf, n, buf.Length - n)) > 0) n += r;
                    if (n == 2048) return new H19Font(buf);
                }
            }
            var path = Path.Combine(Path.GetDirectoryName(asm.Location) ?? ".", "ROMs", "2716_444-29_H19FONT.BIN");
            if (File.Exists(path)) return new H19Font(File.ReadAllBytes(path));
            return null;
        }

        /// <summary>ROM glyph index for a screen cell.</summary>
        public static int GlyphIndex(Cell c)
        {
            if ((c.Attr & CellAttr.Graphics) != 0)
            {
                if (c.Ch == 0x5E) return 0x7F;
                if (c.Ch == 0x5F) return 0x1F;
                if (c.Ch >= 0x60 && c.Ch <= 0x7E) return c.Ch - 0x60;
            }
            if (c.Ch < 0x20 || c.Ch > 0x7E) return 0x20;
            return c.Ch;
        }

        /// <summary>Bit pattern of scan line <paramref name="row"/> (0-9) of glyph <paramref name="index"/>.</summary>
        public byte Row(int index, int row) => _rom[(index & 0x7F) * 16 + row];
    }
}
