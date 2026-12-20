using System.Text;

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
    /// The codes the H19 keyboard sends (Heath and ANSI mode), per the Z19 Operating Manual,
    /// pages 20-22 and 66-68. No UI dependencies, so the test project can use it.
    /// </summary>
    public static class H19Keys
    {
        /// <summary>The bytes an H19 key sends in the terminal's current mode.</summary>
        public static byte[] Sequence(H19Key key, H19Screen screen)
        {
            bool ansi = screen.AnsiMode;
            string s;
            if (key == H19Key.IC)
            {
                // IC toggles: it sends "enter insert mode" or "exit insert mode" depending on the current mode
                if (ansi) s = screen.InsertMode ? "\u001b[4l" : "\u001b[4h";
                else s = screen.InsertMode ? "\u001bO" : "\u001b@";
                return Encoding.ASCII.GetBytes(s);
            }
            if (!ansi)
            {
                switch (key)
                {
                    case H19Key.Up: s = "\u001bA"; break;
                    case H19Key.Down: s = "\u001b" + "B"; break;
                    case H19Key.Right: s = "\u001b" + "C"; break;
                    case H19Key.Left: s = "\u001b" + "D"; break;
                    case H19Key.Home: s = "\u001bH"; break;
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

        // Shifted functions of keypad keys 0-9 (0 has none)
        private static readonly H19Key[] KeypadFunctions =
        {
            H19Key.None, H19Key.IL, H19Key.Down, H19Key.DL, H19Key.Left, H19Key.Home,
            H19Key.Right, H19Key.IC, H19Key.Up, H19Key.DC,
        };

        /// <summary>
        /// The keypad key whose shifted function is <paramref name="key"/> ('4' for Left, '7' for IC ...),
        /// or '\0' if it is not a keypad function. The H19 has no separate cursor or edit keys, so the
        /// PC keys mapped to these functions behave as the keypad key and follow the keypad mode.
        /// </summary>
        public static char KeypadKeyFor(H19Key key)
        {
            if (key == H19Key.None) return '\0';
            int i = System.Array.IndexOf(KeypadFunctions, key);
            return i > 0 ? (char)('0' + i) : '\0';
        }

        /// <summary>
        /// A keypad key: '0'-'9', '.' or '\r' (ENTER), with or without SHIFT.
        /// The four keypad modes (manual page 22): ESC t inverts SHIFT; ESC = makes the unshifted keys
        /// send ESC ? x (Heath) or ESC O x (ANSI). The shifted keys send the cursor and edit functions.
        /// </summary>
        public static byte[] Keypad(char key, bool shift, H19Screen screen)
        {
            int digit = key >= '0' && key <= '9' ? key - '0' : -1;
            if (digit < 0 && key != '.' && key != '\r') return null;

            bool shifted = shift ^ screen.KeypadShifted;
            if (shifted)
            {
                if (digit >= 0 && KeypadFunctions[digit] != H19Key.None)
                    return Sequence(KeypadFunctions[digit], screen);
            }
            else if (screen.AltKeypad)
            {
                char c = digit >= 0 ? (char)('p' + digit) : key == '.' ? 'n' : 'M';
                return Encoding.ASCII.GetBytes((screen.AnsiMode ? "\u001bO" : "\u001b?") + c);
            }
            // keys with no function of their own here send their character (ENTER sends RETURN)
            return new[] { (byte)key };
        }
    }
}
