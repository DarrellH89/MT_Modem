using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace MT_MDM.Terminal
{
    /// <summary>Keys on the H19 keyboard that send escape sequences.</summary>
    public enum H19Key
    {
        None,
        Up, Down, Left, Right, Home,
        IC, DC, IL, DL,
        F1, F2, F3, F4, F5,
        Erase, ShiftErase, Blue, Red, Gray,
        Break,
    }

    /// <summary>
    /// Maps PC keys to H19 keys (or literal strings). Loaded from keymap.txt in the settings folder;
    /// a default file is written the first time.
    /// </summary>
    public class KeyMap
    {
        private readonly Dictionary<Keys, H19Key> _keys = new Dictionary<Keys, H19Key>();
        private readonly Dictionary<Keys, byte[]> _strings = new Dictionary<Keys, byte[]>();

        public const string DefaultText =
@"# MT Modem key map: PC key = H19 key
#
# PC key names use the .NET Keys names, with Shift+, Ctrl+ or Alt+ in front
# (for example  End,  Shift+F6,  Ctrl+F1).
# H19 keys: UP DOWN LEFT RIGHT HOME IC DC IL DL F1 F2 F3 F4 F5
#           ERASE SHIFTERASE BLUE RED GRAY BREAK
# Or send a literal string in quotes: \e = ESC, \r = CR, \n = LF, \xHH = any byte.
#   Example:  Ctrl+F12 = ""\eE""
#
# Reserved for the program: Shift+PgUp/PgDn, Shift+Up/Down, Ctrl+Home/End (scrollback),
# Ctrl+Shift+C (copy), Ctrl+Shift+V and Shift+Insert (paste).

# Cursor keys
Up       = UP
Down     = DOWN
Left     = LEFT
Right    = RIGHT
Home     = HOME

# Editing keys (the H19 keypad's shifted functions)
Insert   = IC
Delete   = DC
PageUp   = IL
PageDown = DL
End      = ERASE

# The H19 top row: f1-f5, ERASE, BLUE, RED, GRAY
F1       = F1
F2       = F2
F3       = F3
F4       = F4
F5       = F5
F6       = ERASE
Shift+F6 = SHIFTERASE
F7       = BLUE
F8       = RED
F9       = GRAY

# BREAK key
F12      = BREAK
Pause    = BREAK
";

        public static KeyMap Load(string path)
        {
            if (!File.Exists(path))
            {
                try { File.WriteAllText(path, DefaultText); } catch { }
            }
            var map = new KeyMap();
            string text;
            try { text = File.ReadAllText(path); } catch { text = DefaultText; }
            map.Parse(text);
            return map;
        }

        public List<string> Errors { get; } = new List<string>();

        public void Parse(string text)
        {
            _keys.Clear();
            _strings.Clear();
            var conv = new KeysConverter();
            int lineNo = 0;
            foreach (var raw in text.Split('\n'))
            {
                lineNo++;
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) { Errors.Add($"Line {lineNo}: missing '='"); continue; }
                string keyName = line.Substring(0, eq).Trim();
                string value = line.Substring(eq + 1).Trim();

                Keys key;
                try { key = (Keys)conv.ConvertFromInvariantString(keyName); }
                catch { Errors.Add($"Line {lineNo}: unknown PC key '{keyName}'"); continue; }

                if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
                {
                    _strings[key] = Unescape(value.Substring(1, value.Length - 2));
                }
                else if (Enum.TryParse(value, true, out H19Key h) && h != H19Key.None)
                {
                    _keys[key] = h;
                }
                else Errors.Add($"Line {lineNo}: unknown H19 key '{value}'");
            }
        }

        private static byte[] Unescape(string s)
        {
            var bytes = new List<byte>();
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < s.Length)
                {
                    char n = s[++i];
                    switch (n)
                    {
                        case 'e': bytes.Add(0x1B); break;
                        case 'r': bytes.Add(0x0D); break;
                        case 'n': bytes.Add(0x0A); break;
                        case 't': bytes.Add(0x09); break;
                        case '\\': bytes.Add((byte)'\\'); break;
                        case 'x':
                            if (i + 2 < s.Length && byte.TryParse(s.Substring(i + 1, 2), NumberStyles.HexNumber, null, out byte hb))
                            { bytes.Add(hb); i += 2; }
                            break;
                        default: bytes.Add((byte)n); break;
                    }
                }
                else bytes.Add((byte)c);
            }
            return bytes.ToArray();
        }

        /// <summary>Look up a PC key (with modifiers). Returns true if it is mapped.</summary>
        public bool TryGet(Keys keyData, out H19Key h19, out byte[] literal)
        {
            literal = null;
            h19 = H19Key.None;
            if (_strings.TryGetValue(keyData, out literal)) return true;
            return _keys.TryGetValue(keyData, out h19);
        }

        /// <summary>The bytes an H19 key sends, in Heath or ANSI mode.</summary>
        public static byte[] Sequence(H19Key key, bool ansi)
        {
            string s;
            if (!ansi)
            {
                switch (key)
                {
                    case H19Key.Up: s = "\u001bA"; break;
                    case H19Key.Down: s = "\u001b" + "B"; break;
                    case H19Key.Right: s = "\u001b" + "C"; break;
                    case H19Key.Left: s = "\u001b" + "D"; break;
                    case H19Key.Home: s = "\u001bH"; break;
                    case H19Key.IC: s = "\u001b@"; break;
                    case H19Key.DC: s = "\u001bN"; break;
                    case H19Key.IL: s = "\u001bL"; break;
                    case H19Key.DL: s = "\u001bM"; break;
                    case H19Key.F1: s = "\u001bS"; break;
                    case H19Key.F2: s = "\u001bT"; break;
                    case H19Key.F3: s = "\u001bU"; break;
                    case H19Key.F4: s = "\u001bV"; break;
                    case H19Key.F5: s = "\u001bW"; break;
                    case H19Key.Erase: s = "\u001bJ"; break;
                    case H19Key.ShiftErase: s = "\u001b" + "E"; break;
                    case H19Key.Blue: s = "\u001bP"; break;
                    case H19Key.Red: s = "\u001bQ"; break;
                    case H19Key.Gray: s = "\u001bR"; break;
                    default: return new byte[0];
                }
            }
            else
            {
                switch (key)
                {
                    case H19Key.Up: s = "\u001b[A"; break;
                    case H19Key.Down: s = "\u001b[B"; break;
                    case H19Key.Right: s = "\u001b[C"; break;
                    case H19Key.Left: s = "\u001b[D"; break;
                    case H19Key.Home: s = "\u001b[H"; break;
                    case H19Key.IC: s = "\u001b[@"; break;
                    case H19Key.DC: s = "\u001b[P"; break;
                    case H19Key.IL: s = "\u001b[L"; break;
                    case H19Key.DL: s = "\u001b[M"; break;
                    case H19Key.F1: s = "\u001bOS"; break;
                    case H19Key.F2: s = "\u001bOT"; break;
                    case H19Key.F3: s = "\u001bOU"; break;
                    case H19Key.F4: s = "\u001bOV"; break;
                    case H19Key.F5: s = "\u001bOW"; break;
                    case H19Key.Erase: s = "\u001b[J"; break;
                    case H19Key.ShiftErase: s = "\u001b[2J"; break;
                    case H19Key.Blue: s = "\u001bOP"; break;
                    case H19Key.Red: s = "\u001bOQ"; break;
                    case H19Key.Gray: s = "\u001bOR"; break;
                    default: return new byte[0];
                }
            }
            return Encoding.ASCII.GetBytes(s);
        }

        /// <summary>
        /// Numeric keypad: in alternate keypad mode the H19 keypad sends ESC ? x (Heath) or ESC O x (ANSI);
        /// with keypad-shifted mode the unshifted keys send the cursor/edit functions.
        /// Returns null when the key should just type its digit.
        /// </summary>
        public static byte[] Keypad(Keys key, H19Screen screen)
        {
            int digit = -1;
            if (key >= Keys.NumPad0 && key <= Keys.NumPad9) digit = key - Keys.NumPad0;
            else if (key != Keys.Decimal) return null;

            if (screen.AltKeypad)
            {
                char c = digit >= 0 ? (char)('p' + digit) : 'n';
                return Encoding.ASCII.GetBytes(screen.AnsiMode ? "\u001bO" + c : "\u001b?" + c);
            }
            if (screen.KeypadShifted && digit >= 0)
            {
                H19Key[] fn = { H19Key.None, H19Key.IL, H19Key.Down, H19Key.DL, H19Key.Left, H19Key.Home,
                                H19Key.Right, H19Key.IC, H19Key.Up, H19Key.DC };
                if (fn[digit] != H19Key.None) return Sequence(fn[digit], screen.AnsiMode);
            }
            return null;
        }
    }
}
