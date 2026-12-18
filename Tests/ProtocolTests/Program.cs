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
        }
    }
}
