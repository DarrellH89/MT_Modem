using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace MT_MDM.Terminal
{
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
    }
}
