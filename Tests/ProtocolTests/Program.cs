using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MT_MDM.Terminal;
using MT_MDM.Transfer;

namespace ProtocolTests
{
    /// <summary>Connects two QueueChannels back to back, optionally corrupting bytes on the way.</summary>
    class Line
    {
        public QueueChannel A, B;
        private readonly Random _rnd = new Random(1234);
        private readonly double _noise;
        public int Corrupted;

        public Line(double noise, CancellationToken token)
        {
            _noise = noise;
            A = new QueueChannel((d, o, c) => Deliver(B, d, o, c), token);
            B = new QueueChannel((d, o, c) => Deliver(A, d, o, c), token);
        }

        private void Deliver(QueueChannel to, byte[] d, int o, int c)
        {
            var copy = new byte[c];
            Array.Copy(d, o, copy, 0, c);
            if (_noise > 0)
                lock (_rnd)
                    for (int i = 0; i < c; i++)
                        if (_rnd.NextDouble() < _noise) { copy[i] ^= (byte)(1 << _rnd.Next(8)); Corrupted++; }
            to.Enqueue(copy, c);
        }
    }

    class ConsoleProgress : ITransferProgress
    {
        private readonly string _who;
        public int Errors;
        public ConsoleProgress(string who) { _who = who; }
        public void FileStarted(string name, long size) { }
        public void BytesDone(long bytes) { }
        public void Status(string text) { }
        public void Error(string text) { Errors++; }
        public void FileFinished(string name, bool ok) { }
    }

    static class Program
    {
        static int _fail;
        static string _root;

        static void Check(bool ok, string what)
        {
            Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + what);
            if (!ok) _fail++;
        }

        static int Main()
        {
            _root = Path.Combine(Path.GetTempPath(), "mtmdm-tests-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_root);
            var src = Path.Combine(_root, "src");
            Directory.CreateDirectory(src);

            var rnd = new Random(42);
            var files = new List<string>();
            foreach (var (name, size) in new[] { ("empty.dat", 0), ("one.bin", 1), ("small.txt", 1000), ("exact.bin", 1024),
                                                 ("big.bin", 150_000), ("escapes.bin", 4096) })
            {
                var data = new byte[size];
                if (name == "escapes.bin")
                    for (int i = 0; i < size; i++) data[i] = new byte[] { 0x18, 0x10, 0x11, 0x13, 0x90, 0x91, 0x93, 0x0D, 0x40, 0x8D, 0x7F, 0xFF, 0x2A }[i % 13];
                else if (name == "small.txt") data = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("Hello, H89!\r\n", 77))).Take(size).ToArray();
                else rnd.NextBytes(data);
                var p = Path.Combine(src, name);
                File.WriteAllBytes(p, data);
                files.Add(p);
            }
            var nonEmpty = files.Where(f => new FileInfo(f).Length > 0).ToList();

            ScreenTests();

            foreach (var noise in new[] { 0.0, 0.0002 })
            {
                string tag = noise == 0 ? "clean line" : "noisy line";
                Console.WriteLine($"\n== Transfers, {tag}");

                foreach (var f in nonEmpty.Where(f => new FileInfo(f).Length < 20000))
                {
                    RunXmodem(f, false, noise);
                    RunXmodem(f, true, noise);
                }
                RunYmodem(files, noise);
                RunZmodem(files, noise, 1024);
            }
            RunZmodem(files, 0, 8192);

            Console.WriteLine(_fail == 0 ? "\nALL TESTS PASSED" : $"\n{_fail} TEST(S) FAILED");
            try { Directory.Delete(_root, true); } catch { }
            return _fail == 0 ? 0 : 1;
        }

        static string NewDir(string name)
        {
            var d = Path.Combine(_root, name + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(d);
            return d;
        }

        static (bool, string) Run(Action sender, Action receiver, CancellationTokenSource cts, int seconds = 120)
        {
            var ts = Task.Run(sender);
            var tr = Task.Run(receiver);
            bool done = Task.WaitAll(new[] { ts, tr }, TimeSpan.FromSeconds(seconds));
            if (!done) { cts.Cancel(); return (false, "timed out"); }
            return (true, "");
        }

        static void RunXmodem(string file, bool oneK, double noise)
        {
            var cts = new CancellationTokenSource();
            var line = new Line(noise, cts.Token);
            var dest = Path.Combine(NewDir("x"), "out.bin");
            Exception se = null, re = null;
            var x1 = new XYModem(line.A, new ConsoleProgress("S")) { StartTimeout = 10 };
            var x2 = new XYModem(line.B, new ConsoleProgress("R")) { StartTimeout = 10 };
            var (ok, why) = Run(() => { try { x1.SendXmodem(file, oneK); } catch (Exception e) { se = e; } },
                                () => { try { x2.ReceiveXmodem(dest); } catch (Exception e) { re = e; } }, cts);
            var a = File.ReadAllBytes(file);
            var b = File.Exists(dest) ? File.ReadAllBytes(dest) : new byte[0];
            bool same = ok && se == null && re == null && b.Length >= a.Length && b.Length - a.Length < 1024
                        && a.SequenceEqual(b.Take(a.Length)) && b.Skip(a.Length).All(x => x == 0x1A);
            Check(same, $"XMODEM{(oneK ? "-1K" : "")} {Path.GetFileName(file)} ({a.Length} bytes){Detail(why, se, re, line)}");
        }

        static void RunYmodem(List<string> files, double noise)
        {
            var cts = new CancellationTokenSource();
            var line = new Line(noise, cts.Token);
            var dir = NewDir("y");
            Exception se = null, re = null;
            List<string> got = null;
            var y1 = new XYModem(line.A, new ConsoleProgress("S")) { StartTimeout = 10 };
            var y2 = new XYModem(line.B, new ConsoleProgress("R")) { StartTimeout = 10 };
            var (ok, why) = Run(() => { try { y1.SendYmodem(files); } catch (Exception e) { se = e; } },
                                () => { try { got = y2.ReceiveYmodem(dir); } catch (Exception e) { re = e; } }, cts);
            Check(ok && se == null && re == null && SameFiles(files, dir),
                  $"YMODEM batch of {files.Count} files{Detail(why, se, re, line)}");
        }

        static void RunZmodem(List<string> files, double noise, int block)
        {
            var cts = new CancellationTokenSource();
            var line = new Line(noise, cts.Token);
            var dir = NewDir("z");
            Exception se = null, re = null;
            var sp = new ConsoleProgress("S");
            var z1 = new ZModem(line.A, sp) { BlockSize = block };
            var z2 = new ZModem(line.B, new ConsoleProgress("R"));
            var (ok, why) = Run(() => { try { z1.Send(files); } catch (Exception e) { se = e; } },
                                () => { try { z2.Receive(dir); } catch (Exception e) { re = e; } }, cts, 180);
            Check(ok && se == null && re == null && SameFiles(files, dir),
                  $"ZMODEM batch of {files.Count} files, {block}-byte subpackets{Detail(why, se, re, line)}" +
                  (noise > 0 ? $" [{sp.Errors} resends]" : ""));
        }

        static string Detail(string why, Exception se, Exception re, Line line)
        {
            var s = "";
            if (line.Corrupted > 0) s += $" [{line.Corrupted} bytes corrupted]";
            if (why != "") s += " -- " + why;
            if (se != null) s += " -- sender: " + se.Message;
            if (re != null) s += " -- receiver: " + re.Message;
            return s;
        }

        static bool SameFiles(List<string> files, string dir)
        {
            foreach (var f in files)
            {
                var g = Path.Combine(dir, Path.GetFileName(f));
                if (!File.Exists(g)) { Console.WriteLine("    missing " + g); return false; }
                if (!File.ReadAllBytes(f).SequenceEqual(File.ReadAllBytes(g))) { Console.WriteLine("    differs " + g); return false; }
                if (Math.Abs((File.GetLastWriteTimeUtc(f) - File.GetLastWriteTimeUtc(g)).TotalSeconds) > 2)
                { Console.WriteLine("    mtime differs " + g); return false; }
            }
            return true;
        }

        // ------------------------------------------------------------------ H19 screen

        static void Feed(H19Screen s, string text) { foreach (char c in text) s.Process((byte)c); }
        static string Row(H19Screen s, int r) => H19Screen.LineToString(s.GetLine(r));

        static void ScreenTests()
        {
            Console.WriteLine("== H19 emulator");
            var s = new H19Screen(500);
            var replies = new List<byte>();
            s.Reply += d => replies.AddRange(d);

            Feed(s, "Hello\r\nWorld");
            Check(Row(s, 0) == "Hello" && Row(s, 1) == "World" && s.CursorRow == 1 && s.CursorCol == 5, "text, CR LF");

            Feed(s, "\u001bY" + (char)(32 + 5) + (char)(32 + 10) + "X");
            Check(s.GetLine(5)[10].Ch == 'X' && s.CursorRow == 5 && s.CursorCol == 11, "ESC Y direct cursor addressing");

            Feed(s, "\u001bE");
            Check(Row(s, 0) == "" && s.CursorRow == 0 && s.CursorCol == 0, "ESC E clears and homes");
            Check(s.History.Count == 6 && H19Screen.LineToString(s.History[0]) == "Hello", "ESC E pushes the screen into scrollback");

            Feed(s, "\u001bx1\u001bY" + (char)(32 + 24) + (char)32 + "STATUS LINE\u001bk");
            Check(Row(s, 24) == "STATUS LINE", "25th line written after ESC x 1");
            Feed(s, "\u001bj\u001bY" + (char)(32 + 24) + (char)32 + "\u001bE\u001bk");
            Check(Row(s, 24) == "", "ESC E on the 25th line erases only that line");
            Feed(s, "\u001bY" + (char)(32 + 24) + (char)32 + "AGAIN\r\n\n\nX");
            Check(Row(s, 24) == "XGAIN" && Row(s, 23) == "", "line feed on the 25th line does not scroll");
            Feed(s, "\u001by1");
            Check(Row(s, 24) == "" && s.CursorRow < 24, "ESC y 1 disables and clears the 25th line");
            Feed(s, "\u001bY" + (char)(32 + 24) + (char)(32 + 3));
            Check(s.CursorRow != 24 && s.CursorCol == 3, "row 25 not addressable when disabled");

            Feed(s, "\u001bE");
            int before = s.History.Count;
            for (int i = 0; i < 30; i++) Feed(s, $"line {i}\r\n");
            Check(Row(s, 0) == "line 7" && Row(s, 22) == "line 29" && s.History.Count == before + 7, "scrolling feeds scrollback");
            var last = s.GetLastLinesText(200).Split(new[] { "\r\n" }, StringSplitOptions.None);
            Check(last.Length - 1 <= 200 && last[last.Length - 2] == "line 29", "copy last 200 lines ends with the last line shown");
            for (int i = 0; i < 400; i++) Feed(s, $"more {i}\r\n");
            last = s.GetLastLinesText(200).Split(new[] { "\r\n" }, StringSplitOptions.None);
            Check(last.Length - 1 == 200 && last[0] == "more 200" && last[199] == "more 399", "copy last 200 lines returns exactly 200");

            Feed(s, "\u001bE" + "ABCDEF\u001bY" + (char)32 + (char)(32 + 2) + "\u001bN");
            Check(Row(s, 0) == "ABDEF", "ESC N delete character");
            Feed(s, "\u001b@XY\u001bO");
            Check(Row(s, 0) == "ABXYDEF", "ESC @ insert mode");
            Feed(s, "\u001bK");
            Check(Row(s, 0) == "ABXY", "ESC K erase to end of line");
            Feed(s, "\r\nsecond\u001bH\u001bL");
            Check(Row(s, 0) == "" && Row(s, 1) == "ABXY" && Row(s, 2) == "second", "ESC L insert line");
            Feed(s, "\u001bM");
            Check(Row(s, 0) == "ABXY" && Row(s, 1) == "second", "ESC M delete line");
            Feed(s, "\u001bpR\u001bqN\u001bFa\u001bGa");
            var l0 = s.GetLine(0);
            Check((l0[0].Attr & CellAttr.Reverse) != 0 && (l0[1].Attr & CellAttr.Reverse) == 0
                  && (l0[2].Attr & CellAttr.Graphics) != 0 && (l0[3].Attr & CellAttr.Graphics) == 0, "reverse video and graphics mode");

            replies.Clear();
            Feed(s, "\u001bZ");
            Check(Encoding.ASCII.GetString(replies.ToArray()) == "\u001b/K", "ESC Z identifies as H19 (ESC / K)");
            replies.Clear();
            Feed(s, "\u001bY" + (char)(32 + 3) + (char)(32 + 7) + "\u001bn");
            Check(Encoding.ASCII.GetString(replies.ToArray()) == "\u001bY" + (char)35 + (char)39, "ESC n cursor position report");

            Feed(s, "\u001bE\u001bw" + new string('x', 85));
            Check(Row(s, 0).Length == 80 && Row(s, 1) == "", "discard at end of line (ESC w)");
            Feed(s, "\u001bE\u001bv" + new string('y', 85));
            Check(Row(s, 0).Length == 80 && Row(s, 1) == "yyyyy", "wrap at end of line (ESC v)");

            Feed(s, "\u001b<\u001b[2J\u001b[5;10HZ\u001b[?2h");
            Check(s.GetLine(4)[9].Ch == 'Z' && !s.AnsiMode, "ANSI mode cursor position and return to Heath mode");

            ManualConformanceTests();
        }

        static string Esc(string t) => t.Replace("~", "\u001b");
        static string Str(byte[] b) => b == null ? "(null)" : Encoding.ASCII.GetString(b);

        /// <summary>Behaviour checked against the Heath Z19 Terminal Operating Manual (page numbers noted).</summary>
        static void ManualConformanceTests()
        {
            Console.WriteLine("== H19 manual conformance");
            H19Screen s;

            // 1. ESC [ > 2 h only turns off key click (p.77)
            s = new H19Screen(10); Feed(s, Esc("~<~[>2h"));
            Check(s.AnsiMode && s.KeyClickOff, "ESC [ > 2 h sets no-key-click and stays in ANSI mode");
            s = new H19Screen(10); Feed(s, Esc("~<~[>2;4h"));
            Check(s.AnsiMode && s.KeyClickOff && s.BlockCursor, "ESC [ > 2;4 h sets both modes (p.76 example)");

            // 2. ESC [ > 7 h only sets the alternate keypad (p.78)
            s = new H19Screen(10); Feed(s, Esc("~<~[>7h"));
            Check(s.AltKeypad && !s.WrapAtEnd, "ESC [ > 7 h sets alternate keypad, not wrap-around");
            Feed(s, Esc("~[>7l"));
            Check(!s.AltKeypad, "ESC [ > 7 l exits alternate keypad");
            s = new H19Screen(10); Feed(s, Esc("~<~[?7h"));
            Check(s.WrapAtEnd, "ESC [ ? 7 h still sets wrap-around");

            // 3. ESC [ 2 J clears and homes (p.81)
            s = new H19Screen(10); Feed(s, Esc("~<X~[10;10H~[2J"));
            Check(s.CursorRow == 0 && s.CursorCol == 0 && Row(s, 0) == "", "ESC [ 2 J clears the screen and homes the cursor");

            // 4. ESC [ 2 h / l lock and unlock the keyboard (p.84)
            s = new H19Screen(10); Feed(s, Esc("~<~[2h"));
            Check(s.KeyboardDisabled && s.AnsiMode, "ESC [ 2 h disables the keyboard");
            Feed(s, Esc("~[2l"));
            Check(!s.KeyboardDisabled, "ESC [ 2 l enables the keyboard");

            // 5. Both forms of Enter ZDS Mode (p.77 and p.83)
            s = new H19Screen(10); Feed(s, Esc("~<~[?2l"));
            Check(!s.AnsiMode, "ESC [ ? 2 l returns to Heath mode");
            s = new H19Screen(10); Feed(s, Esc("~<~[?2h"));
            Check(!s.AnsiMode, "ESC [ ? 2 h returns to Heath mode");

            // 6. TAB stops at 9, 17 ... 73, then one column at a time, none past 80 (p.12-13)
            s = new H19Screen(10); Feed(s, "\t");
            Check(s.CursorCol == 8, "TAB from column 1 goes to column 9");
            Feed(s, Esc("~Y" + (char)32 + (char)(32 + 64) + "\t"));
            Check(s.CursorCol == 72, "TAB from column 65 goes to column 73");
            Feed(s, "\t");
            Check(s.CursorCol == 73, "TAB from column 73 moves one column");
            Feed(s, Esc("~Y" + (char)32 + (char)(32 + 79) + "\t"));
            Check(s.CursorCol == 79, "TAB at column 80 does not move");

            // 7. Transmit Page: text with mode escapes, one CR at the end, then the bell (p.21)
            var replies = new List<byte>();
            int bells = 0;
            s = new H19Screen(10);
            s.Reply += d => replies.AddRange(d);
            s.Bell += () => bells++;
            Feed(s, Esc("A~pB~q~FaC~G~#"));
            string page = Encoding.ASCII.GetString(replies.ToArray());
            Check(page.StartsWith(Esc("A~pB~q~Fa~GC")),
                  "ESC # sends reverse and graphics escapes around those characters");
            int textChars = page.Length - Esc("~p~q~F~G").Length - 1;
            Check(textChars == 1920 && page.EndsWith("\r") && page.Count(c => c == '\r') == 1 && bells == 1,
                  "ESC # sends 1920 characters, one CR and rings the bell");
            replies.Clear();
            Feed(s, Esc("~<~[7mX~[m~[p"));
            Check(Encoding.ASCII.GetString(replies.ToArray()).StartsWith(Esc("A~[7mB~[m~[10ma~[11mC")),
                  "ESC [ p transmits the page using ANSI escapes");

            // 8. Transmit 25th Line sends only CR when the line is off (p.21)
            replies.Clear();
            s = new H19Screen(10); s.Reply += d => replies.AddRange(d);
            Feed(s, Esc("~]"));
            Check(Encoding.ASCII.GetString(replies.ToArray()) == "\r", "ESC ] with the 25th line off sends only CR");
            replies.Clear();
            Feed(s, Esc("~x1~Y" + (char)(32 + 24) + (char)32 + "STAT~]"));
            string l25 = Encoding.ASCII.GetString(replies.ToArray());
            Check(l25.Length == 81 && l25.StartsWith("STAT") && l25.EndsWith("\r"), "ESC ] sends the 80 characters of the 25th line and CR");

            // 9. IC toggles insert mode (p.16)
            s = new H19Screen(10);
            Check(Str(H19Keys.Sequence(H19Key.IC, s)) == Esc("~@"), "IC sends ESC @ when insert mode is off");
            Feed(s, Esc("~@"));
            Check(Str(H19Keys.Sequence(H19Key.IC, s)) == Esc("~O"), "IC sends ESC O when insert mode is on");
            Feed(s, Esc("~O~<"));
            Check(Str(H19Keys.Sequence(H19Key.IC, s)) == Esc("~[4h"), "IC in ANSI mode sends ESC [ 4 h");
            Feed(s, Esc("~[4h"));
            Check(Str(H19Keys.Sequence(H19Key.IC, s)) == Esc("~[4l"), "IC in ANSI mode sends ESC [ 4 l to exit");

            // 10. Keypad ENTER in alternate keypad mode (p.20, p.84)
            s = new H19Screen(10);
            Check(Str(H19Keys.Keypad('\r', false, s)) == "\r", "keypad ENTER sends RETURN normally");
            Feed(s, Esc("~="));
            Check(Str(H19Keys.Keypad('\r', false, s)) == Esc("~?M") && Str(H19Keys.Keypad('.', false, s)) == Esc("~?n")
                  && Str(H19Keys.Keypad('0', false, s)) == Esc("~?p"), "alternate keypad: ENTER, '.', 0 send ESC ? M / n / p");
            Feed(s, Esc("~<"));
            Check(Str(H19Keys.Keypad('\r', false, s)) == Esc("~OM"), "ANSI alternate keypad: ENTER sends ESC O M");

            // 11. The four keypad modes (p.22)
            s = new H19Screen(10);
            Check(Str(H19Keys.Keypad('3', false, s)) == "3" && Str(H19Keys.Keypad('3', true, s)) == Esc("~M"),
                  "normal unshifted: 3 = '3', SHIFT 3 = DL");
            Feed(s, Esc("~t"));
            Check(Str(H19Keys.Keypad('3', false, s)) == Esc("~M") && Str(H19Keys.Keypad('3', true, s)) == "3",
                  "normal shifted: 3 = DL, SHIFT 3 = '3'");
            Feed(s, Esc("~u~="));
            Check(Str(H19Keys.Keypad('3', false, s)) == Esc("~?s") && Str(H19Keys.Keypad('3', true, s)) == Esc("~M"),
                  "alternate unshifted: 3 = ESC ? s, SHIFT 3 = DL");
            Feed(s, Esc("~t"));
            Check(Str(H19Keys.Keypad('3', false, s)) == Esc("~M") && Str(H19Keys.Keypad('3', true, s)) == Esc("~?s"),
                  "alternate shifted: 3 = DL, SHIFT 3 = ESC ? s");

            // PC cursor/edit keys act as the keypad keys and follow the keypad mode
            Check(H19Keys.KeypadKeyFor(H19Key.Left) == '4' && H19Keys.KeypadKeyFor(H19Key.Up) == '8'
                  && H19Keys.KeypadKeyFor(H19Key.Down) == '2' && H19Keys.KeypadKeyFor(H19Key.Right) == '6'
                  && H19Keys.KeypadKeyFor(H19Key.Home) == '5' && H19Keys.KeypadKeyFor(H19Key.IC) == '7'
                  && H19Keys.KeypadKeyFor(H19Key.DC) == '9' && H19Keys.KeypadKeyFor(H19Key.IL) == '1'
                  && H19Keys.KeypadKeyFor(H19Key.DL) == '3' && H19Keys.KeypadKeyFor(H19Key.F1) == '\0'
                  && H19Keys.KeypadKeyFor(H19Key.None) == '\0', "cursor/edit keys map to keypad keys");
            s = new H19Screen(10);
            char left = H19Keys.KeypadKeyFor(H19Key.Left);
            Check(Str(H19Keys.Keypad(left, false, s)) == "4", "PC Left, keypad unshifted (ESC u): sends 4");
            Feed(s, Esc("~t"));
            Check(Str(H19Keys.Keypad(left, false, s)) == Esc("~D"), "PC Left, keypad shifted (ESC t): sends ESC D");
            Feed(s, Esc("~u~="));
            Check(Str(H19Keys.Keypad(left, false, s)) == Esc("~?t"), "PC Left, alternate keypad: sends ESC ? t");
        }
    }
}
