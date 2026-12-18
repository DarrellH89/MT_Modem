using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MT_MDM.Transfer
{
    /// <summary>
    /// ZMODEM sender and receiver (CRC-16 and CRC-32, streaming with ZCRCG subpackets,
    /// crash-safe restart via ZRPOS).
    /// </summary>
    public class ZModem
    {
        // framing
        private const byte ZPAD = (byte)'*', ZDLE = 0x18, ZBIN = (byte)'A', ZHEX = (byte)'B', ZBIN32 = (byte)'C';
        private const byte XON = 0x11, XOFF = 0x13, CAN = 0x18;

        // frame types
        public const int ZRQINIT = 0, ZRINIT = 1, ZSINIT = 2, ZACK = 3, ZFILE = 4, ZSKIP = 5, ZNAK = 6, ZABORT = 7,
                         ZFIN = 8, ZRPOS = 9, ZDATA = 10, ZEOF = 11, ZFERR = 12, ZCRC = 13, ZCHALLENGE = 14,
                         ZCOMPL = 15, ZCAN = 16, ZFREECNT = 17, ZCOMMAND = 18, ZSTDERR = 19;

        // data subpacket ends
        private const byte ZCRCE = (byte)'h', ZCRCG = (byte)'i', ZCRCQ = (byte)'j', ZCRCW = (byte)'k';
        private const byte ZRUB0 = (byte)'l', ZRUB1 = (byte)'m';

        // ZRINIT capability flags (ZF0)
        private const byte CANFDX = 0x01, CANOVIO = 0x02, CANFC32 = 0x20, ESCCTL = 0x40;
        private const byte ZCBIN = 1;

        // ReadZdle results
        private const int GOTOR = 0x100, TIMEOUT = -1, BADESC = -2, GOTCAN = -3;
        private const int GOTCRCE = GOTOR | ZCRCE, GOTCRCG = GOTOR | ZCRCG, GOTCRCQ = GOTOR | ZCRCQ, GOTCRCW = GOTOR | ZCRCW;

        private const int MaxSubpacket = 8192;

        private readonly ITransferChannel _ch;
        private readonly ITransferProgress _p;
        private bool _txCrc32;          // use 32-bit CRC frames when sending
        private bool _escCtl;           // escape all control characters
        private byte _lastSent;

        public int MaxErrors { get; set; } = 10;
        public bool Overwrite { get; set; }
        /// <summary>Data subpacket size used when sending.</summary>
        public int BlockSize { get; set; } = 1024;
        /// <summary>Send "rz\r" before ZRQINIT so a Unix host starts its receiver.</summary>
        public bool SendRzCommand { get; set; } = true;

        public static readonly byte[] CancelSequence =
            { CAN, CAN, CAN, CAN, CAN, CAN, CAN, CAN, 8, 8, 8, 8, 8, 8, 8, 8, 8, 8 };

        public ZModem(ITransferChannel channel, ITransferProgress progress)
        {
            _ch = channel;
            _p = progress ?? new NullProgress();
        }

        // ================================================================== headers

        private struct Header
        {
            public int Type;            // frame type, or TIMEOUT / BADESC (bad CRC) / GOTCAN
            public byte P0, P1, P2, P3;
            public bool Crc32;
            public long Pos => (long)(P0 | (P1 << 8) | (P2 << 16)) | ((long)P3 << 24);
            public byte ZF0 => P3;
        }

        private static byte[] PosBytes(long pos) =>
            new[] { (byte)pos, (byte)(pos >> 8), (byte)(pos >> 16), (byte)(pos >> 24) };

        private void Send(List<byte> buf)
        {
            var a = buf.ToArray();
            _ch.Write(a, 0, a.Length);
        }

        private static readonly byte[] HexDigits = Encoding.ASCII.GetBytes("0123456789abcdef");

        private static void PutHex(List<byte> buf, byte b)
        {
            buf.Add(HexDigits[b >> 4]);
            buf.Add(HexDigits[b & 15]);
        }

        private void SendHexHeader(int type, byte[] p)
        {
            var buf = new List<byte> { ZPAD, ZPAD, ZDLE, ZHEX };
            ushort crc = Crc16.Update(0, (byte)type);
            PutHex(buf, (byte)type);
            for (int i = 0; i < 4; i++) { PutHex(buf, p[i]); crc = Crc16.Update(crc, p[i]); }
            PutHex(buf, (byte)(crc >> 8));
            PutHex(buf, (byte)crc);
            buf.Add(0x0D);
            buf.Add(0x8A);
            if (type != ZFIN && type != ZACK) buf.Add(XON);
            Send(buf);
        }

        private void SendHexHeader(int type, long pos) => SendHexHeader(type, PosBytes(pos));

        private void PutEsc(List<byte> buf, byte b)
        {
            bool esc;
            switch (b)
            {
                case ZDLE:
                case 0x10: case 0x90:
                case XON: case 0x91:
                case XOFF: case 0x93:
                    esc = true; break;
                case 0x0D: case 0x8D:
                    esc = _escCtl || (_lastSent & 0x7F) == '@'; break;
                default:
                    esc = _escCtl && (b & 0x60) == 0; break;
            }
            if (esc)
            {
                buf.Add(ZDLE);
                b ^= 0x40;
            }
            buf.Add(b);
            _lastSent = b;
        }

        private void SendBinHeader(int type, byte[] p)
        {
            var buf = new List<byte> { ZPAD, ZDLE, _txCrc32 ? ZBIN32 : ZBIN };
            if (_txCrc32)
            {
                uint crc = 0xFFFFFFFF;
                PutEsc(buf, (byte)type); crc = Crc32.Update(crc, (byte)type);
                for (int i = 0; i < 4; i++) { PutEsc(buf, p[i]); crc = Crc32.Update(crc, p[i]); }
                crc = ~crc;
                for (int i = 0; i < 4; i++) { PutEsc(buf, (byte)crc); crc >>= 8; }
            }
            else
            {
                ushort crc = Crc16.Update(0, (byte)type);
                PutEsc(buf, (byte)type);
                for (int i = 0; i < 4; i++) { PutEsc(buf, p[i]); crc = Crc16.Update(crc, p[i]); }
                PutEsc(buf, (byte)(crc >> 8));
                PutEsc(buf, (byte)crc);
            }
            Send(buf);
        }

        private void SendBinHeader(int type, long pos) => SendBinHeader(type, PosBytes(pos));

        private void SendData(byte[] data, int count, byte frameEnd)
        {
            var buf = new List<byte>(count + count / 8 + 16);
            if (_txCrc32)
            {
                uint crc = 0xFFFFFFFF;
                for (int i = 0; i < count; i++) { PutEsc(buf, data[i]); crc = Crc32.Update(crc, data[i]); }
                buf.Add(ZDLE); buf.Add(frameEnd);
                crc = Crc32.Update(crc, frameEnd);
                crc = ~crc;
                for (int i = 0; i < 4; i++) { PutEsc(buf, (byte)crc); crc >>= 8; }
            }
            else
            {
                ushort crc = 0;
                for (int i = 0; i < count; i++) { PutEsc(buf, data[i]); crc = Crc16.Update(crc, data[i]); }
                buf.Add(ZDLE); buf.Add(frameEnd);
                crc = Crc16.Update(crc, frameEnd);
                PutEsc(buf, (byte)(crc >> 8));
                PutEsc(buf, (byte)crc);
            }
            if (frameEnd == ZCRCW) buf.Add(XON);
            Send(buf);
        }

        // ------------------------------------------------------------------ receiving bytes

        /// <summary>Next byte, ignoring flow-control characters (they are always escaped in ZMODEM data).</summary>
        private int ReadRaw(int timeoutMs)
        {
            while (true)
            {
                int c = _ch.ReadByte(timeoutMs);
                if (c < 0) return TIMEOUT;
                if (c == XON || c == XOFF || c == 0x91 || c == 0x93) continue;
                return c;
            }
        }

        private int ReadZdle(int timeoutMs)
        {
            int c = ReadRaw(timeoutMs);
            if (c != ZDLE) return c;

            int cans = 1;
            while (true)
            {
                c = ReadRaw(timeoutMs);
                if (c < 0) return TIMEOUT;
                if (c == CAN)
                {
                    if (++cans >= 5) return GOTCAN;
                    continue;
                }
                switch (c)
                {
                    case ZCRCE: case ZCRCG: case ZCRCQ: case ZCRCW: return GOTOR | c;
                    case ZRUB0: return 0x7F;
                    case ZRUB1: return 0xFF;
                }
                if ((c & 0x60) == 0x40) return c ^ 0x40;
                return BADESC;
            }
        }

        private static int HexVal(int c)
        {
            c &= 0x7F;
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        /// <summary>
        /// Scan for and read the next header. Type is TIMEOUT if none arrived, BADESC if it was damaged.
        /// Throws when the other side cancels.
        /// </summary>
        private Header ReadHeader(int timeoutMs, bool pollOnly = false)
        {
            var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            int cans = 0;

            while (true)
            {
                // pollOnly: return at once when nothing is waiting (used while streaming data)
                if (pollOnly && _ch.Available == 0) return new Header { Type = TIMEOUT };
                int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                if (left <= 0) return new Header { Type = TIMEOUT };
                int c = ReadRaw(left);
                if (c < 0) return new Header { Type = TIMEOUT };

                if (c == CAN)
                {
                    if (++cans >= 5) throw new TransferAbortedException("Cancelled by the other side.");
                    continue;
                }
                cans = 0;
                if ((c & 0x7F) != ZPAD) continue;

                // one or more ZPADs, then ZDLE
                do { c = ReadRaw(1000); } while ((c & 0x7F) == ZPAD && c >= 0);
                if (c != ZDLE) continue;

                int fmt = ReadRaw(1000);
                if (fmt == ZHEX) return ReadHexHeader();
                if (fmt == ZBIN || fmt == ZBIN32) return ReadBinHeader(fmt == ZBIN32);
                if (fmt == CAN) cans = 2;
            }
        }

        private Header ReadHexHeader()
        {
            var b = new byte[7];
            for (int i = 0; i < 7; i++)
            {
                int hi = HexVal(ReadRaw(1000)), lo = HexVal(ReadRaw(1000));
                if (hi < 0 || lo < 0) return new Header { Type = BADESC };
                b[i] = (byte)((hi << 4) | lo);
            }
            ushort crc = Crc16.Compute(b, 0, 5);
            if (crc != (ushort)((b[5] << 8) | b[6])) return new Header { Type = BADESC };
            return new Header { Type = b[0], P0 = b[1], P1 = b[2], P2 = b[3], P3 = b[4], Crc32 = false };
        }

        private Header ReadBinHeader(bool crc32)
        {
            int n = crc32 ? 9 : 7;
            var b = new byte[n];
            for (int i = 0; i < n; i++)
            {
                int c = ReadZdle(1000);
                if (c == GOTCAN) throw new TransferAbortedException("Cancelled by the other side.");
                if (c < 0 || c > 0xFF) return new Header { Type = BADESC };
                b[i] = (byte)c;
            }
            if (crc32)
            {
                uint crc = 0xFFFFFFFF;
                for (int i = 0; i < 5; i++) crc = Crc32.Update(crc, b[i]);
                crc = ~crc;
                uint got = (uint)(b[5] | (b[6] << 8) | (b[7] << 16) | (b[8] << 24));
                if (crc != got) return new Header { Type = BADESC };
            }
            else
            {
                ushort crc = Crc16.Compute(b, 0, 5);
                if (crc != (ushort)((b[5] << 8) | b[6])) return new Header { Type = BADESC };
            }
            return new Header { Type = b[0], P0 = b[1], P1 = b[2], P2 = b[3], P3 = b[4], Crc32 = crc32 };
        }

        /// <summary>Read one data subpacket. Returns GOTCRCx on success, else TIMEOUT / BADESC (bad data or CRC) / GOTCAN.</summary>
        private int ReadData(byte[] buf, bool crc32, out int len)
        {
            len = 0;
            uint crc32v = 0xFFFFFFFF;
            ushort crc16 = 0;
            while (true)
            {
                int c = ReadZdle(10000);
                if (c == GOTCAN) return GOTCAN;
                if (c < 0) return c;
                if ((c & GOTOR) != 0)
                {
                    byte end = (byte)c;
                    if (crc32)
                    {
                        crc32v = ~Crc32.Update(crc32v, end);
                        uint got = 0;
                        for (int i = 0; i < 4; i++)
                        {
                            int x = ReadZdle(2000);
                            if (x == GOTCAN) return GOTCAN;
                            if (x < 0 || x > 0xFF) return BADESC;
                            got |= (uint)x << (8 * i);
                        }
                        if (got != crc32v) return BADESC;
                    }
                    else
                    {
                        crc16 = Crc16.Update(crc16, end);
                        int h = ReadZdle(2000), l = ReadZdle(2000);
                        if (h == GOTCAN || l == GOTCAN) return GOTCAN;
                        if (h < 0 || l < 0 || h > 0xFF || l > 0xFF) return BADESC;
                        if (crc16 != (ushort)((h << 8) | l)) return BADESC;
                    }
                    return c;
                }
                if (len >= buf.Length) return BADESC;
                buf[len++] = (byte)c;
                if (crc32) crc32v = Crc32.Update(crc32v, (byte)c);
                else crc16 = Crc16.Update(crc16, (byte)c);
            }
        }

        private void Abort(string why)
        {
            _ch.Write(CancelSequence, 0, CancelSequence.Length);
            throw new TransferAbortedException(why);
        }

        // ================================================================== receiver

        /// <summary>Receive a batch of files into <paramref name="dir"/>. Returns the files written.</summary>
        public List<string> Receive(string dir)
        {
            var files = new List<string>();
            var buf = new byte[MaxSubpacket + 16];
            byte[] rinit = { 0, 0, 0, CANFDX | CANOVIO | CANFC32 };
            int errors = 0;

            _p.Status("Waiting for sender...");
            SendHexHeader(ZRINIT, rinit);

            while (true)
            {
                var h = ReadHeader(10000);
                switch (h.Type)
                {
                    case TIMEOUT:
                        if (++errors > MaxErrors) Abort("Sender is not responding.");
                        SendHexHeader(ZRINIT, rinit);
                        break;

                    case BADESC:
                        if (++errors > MaxErrors) Abort("Too many errors.");
                        SendHexHeader(ZNAK, 0);
                        break;

                    case ZRQINIT:
                        SendHexHeader(ZRINIT, rinit);
                        break;

                    case ZSINIT:
                        {
                            int r = ReadData(buf, h.Crc32, out _);
                            if (r == GOTCAN) throw new TransferAbortedException("Cancelled by sender.");
                            SendHexHeader(r > 0 ? ZACK : ZNAK, 0);
                        }
                        break;

                    case ZFILE:
                        {
                            int r = ReadData(buf, h.Crc32, out int len);
                            if (r == GOTCAN) throw new TransferAbortedException("Cancelled by sender.");
                            if (r < 0) { SendHexHeader(ZNAK, 0); break; }
                            errors = 0;
                            var path = ReceiveFile(buf, len, dir, rinit);
                            if (path != null) files.Add(path);
                        }
                        break;

                    case ZFIN:
                        SendHexHeader(ZFIN, 0);
                        // "OO" (over and out); not required
                        _ch.ReadByte(1000);
                        _ch.ReadByte(200);
                        _p.Status("Done.");
                        return files;

                    case ZCOMMAND:
                        ReadData(buf, h.Crc32, out _);
                        SendHexHeader(ZCOMPL, 0);        // commands are never executed
                        break;

                    case ZFREECNT:
                        SendHexHeader(ZACK, 0xFFFFFFFFL);
                        break;

                    case ZCAN:
                    case ZABORT:
                        throw new TransferAbortedException("Cancelled by sender.");

                    default:
                        SendHexHeader(ZRINIT, rinit);
                        break;
                }
            }
        }

        /// <summary>Receives the file described by a ZFILE subpacket. Returns the path, or null if skipped.</summary>
        private string ReceiveFile(byte[] info, int infoLen, string dir, byte[] rinit)
        {
            int z = Array.IndexOf(info, (byte)0, 0, infoLen);
            string name = Encoding.ASCII.GetString(info, 0, z < 0 ? infoLen : z);
            long length = -1;
            DateTime? mtime = null;
            if (z >= 0 && z + 1 < infoLen)
            {
                int end = Array.IndexOf(info, (byte)0, z + 1, infoLen - z - 1);
                var meta = Encoding.ASCII.GetString(info, z + 1, (end < 0 ? infoLen : end) - z - 1);
                var parts = meta.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0 && long.TryParse(parts[0], out long l)) length = l;
                if (parts.Length > 1)
                {
                    try { long t = Convert.ToInt64(parts[1], 8); if (t > 0) mtime = TransferFiles.FromUnixTime(t); } catch { }
                }
            }

            string path = TransferFiles.TargetPath(dir, name, Overwrite);
            _p.FileStarted(Path.GetFileName(path), length);

            var buf = new byte[MaxSubpacket + 16];
            long pos = 0;
            int errors = 0;
            bool ok = false;

            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                SendHexHeader(ZRPOS, pos);
                while (!ok)
                {
                    var h = ReadHeader(10000);
                    switch (h.Type)
                    {
                        case ZDATA:
                            if (h.Pos != pos)
                            {
                                if (++errors > MaxErrors) Abort("Too many errors.");
                                SendHexHeader(ZRPOS, pos);
                                break;
                            }
                            // read subpackets until a frame end that needs a new header
                            bool more = true;
                            while (more)
                            {
                                int r = ReadData(buf, h.Crc32, out int len);
                                if (r == GOTCAN) throw new TransferAbortedException("Cancelled by sender.");
                                if (r < 0)
                                {
                                    if (++errors > MaxErrors) Abort("Too many errors.");
                                    _p.Error(r == TIMEOUT ? $"Timeout at {pos}, asking for resend" : $"Bad data at {pos}, asking for resend");
                                    // ask for a resend; the rest of the stream is skipped while looking for the next header
                                    SendHexHeader(ZRPOS, pos);
                                    break;
                                }
                                fs.Write(buf, 0, len);
                                pos += len;
                                errors = 0;
                                _p.BytesDone(pos);
                                switch (r)
                                {
                                    case GOTCRCW: SendHexHeader(ZACK, pos); more = false; break;
                                    case GOTCRCQ: SendHexHeader(ZACK, pos); break;
                                    case GOTCRCG: break;
                                    case GOTCRCE: more = false; break;
                                }
                            }
                            break;

                        case ZEOF:
                            if (h.Pos != pos) break;           // stale ZEOF: wait for the resent data
                            ok = true;
                            break;

                        case ZFILE:
                            // sender did not see our ZRPOS
                            ReadData(buf, h.Crc32, out _);
                            SendHexHeader(ZRPOS, pos);
                            break;

                        case ZSKIP:
                            fs.Close();
                            try { File.Delete(path); } catch { }
                            _p.FileFinished(Path.GetFileName(path), false);
                            return null;

                        case ZCAN:
                        case ZABORT:
                            throw new TransferAbortedException("Cancelled by sender.");

                        case ZFIN:
                            Abort("Sender ended the session in the middle of a file.");
                            break;

                        case TIMEOUT:
                        case BADESC:
                        default:
                            if (++errors > MaxErrors) Abort("Too many errors.");
                            SendHexHeader(ZRPOS, pos);
                            break;
                    }
                }
                if (length >= 0 && fs.Length > length) fs.SetLength(length);
            }

            if (mtime.HasValue) try { File.SetLastWriteTimeUtc(path, mtime.Value); } catch { }
            _p.FileFinished(Path.GetFileName(path), true);
            SendHexHeader(ZRINIT, rinit);
            return path;
        }

        // ================================================================== sender

        public void Send(IList<string> paths)
        {
            if (SendRzCommand) _ch.Write(Encoding.ASCII.GetBytes("rz\r"), 0, 3);
            SendHexHeader(ZRQINIT, 0);
            _p.Status("Waiting for receiver...");

            Header rinit = default(Header);
            int errors = 0;
            while (true)
            {
                var h = ReadHeader(10000);
                if (h.Type == ZRINIT) { rinit = h; break; }
                if (h.Type == ZCHALLENGE) { SendHexHeader(ZACK, h.Pos); continue; }
                if (h.Type == ZCAN || h.Type == ZABORT) throw new TransferAbortedException("Cancelled by receiver.");
                if (h.Type == TIMEOUT || h.Type == BADESC || h.Type == ZNAK)
                {
                    if (++errors > MaxErrors) Abort("Receiver is not responding.");
                    SendHexHeader(ZRQINIT, 0);
                }
            }

            byte caps = rinit.ZF0;
            _txCrc32 = (caps & CANFC32) != 0;
            _escCtl = (caps & ESCCTL) != 0;
            int rxBuf = rinit.P0 | (rinit.P1 << 8);
            bool canOverlap = (caps & CANOVIO) != 0 && (caps & CANFDX) != 0;

            long totalLeft = 0;
            foreach (var f in paths) totalLeft += new FileInfo(f).Length;

            for (int i = 0; i < paths.Count; i++)
            {
                var info = new FileInfo(paths[i]);
                SendFile(info, paths.Count - i, totalLeft, rxBuf, canOverlap);
                totalLeft -= info.Length;
            }

            // ZFIN handshake
            _p.Status("Ending session...");
            for (int i = 0; i < MaxErrors; i++)
            {
                SendHexHeader(ZFIN, 0);
                var h = ReadHeader(5000);
                if (h.Type == ZFIN)
                {
                    _ch.Write(new[] { (byte)'O', (byte)'O' }, 0, 2);
                    break;
                }
                if (h.Type == ZCAN || h.Type == ZABORT) break;
            }
            _p.Status("Done.");
        }

        private void SendFile(FileInfo info, int filesLeft, long bytesLeft, int rxBuf, bool canOverlap)
        {
            _p.FileStarted(info.Name, info.Length);

            var meta = new List<byte>(Encoding.ASCII.GetBytes(info.Name)) { 0 };
            long mtime = TransferFiles.ToUnixTime(info.LastWriteTimeUtc);
            meta.AddRange(Encoding.ASCII.GetBytes(
                $"{info.Length} {Convert.ToString(mtime, 8)} 100644 0 {filesLeft} {bytesLeft}"));
            meta.Add(0);
            var metaBytes = meta.ToArray();

            using (var fs = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                // ---- offer the file
                long pos = -1;
                int errors = 0;
                bool resend = true;
                while (pos < 0)
                {
                    if (resend)
                    {
                        SendBinHeader(ZFILE, new byte[] { 0, 0, 0, ZCBIN });
                        SendData(metaBytes, metaBytes.Length, ZCRCW);
                    }
                    resend = true;
                    var h = ReadHeader(10000);
                    switch (h.Type)
                    {
                        case ZRPOS: pos = h.Pos; break;
                        case ZSKIP:
                            _p.Status($"{info.Name} skipped by receiver.");
                            _p.FileFinished(info.Name, false);
                            return;
                        case ZCRC:
                            SendHexHeader(ZCRC, FileCrc(fs));
                            resend = false;
                            break;
                        case ZCAN:
                        case ZABORT:
                        case ZFERR:
                            throw new TransferAbortedException("Cancelled by receiver.");
                        case ZRINIT:
                        case ZNAK:
                        case TIMEOUT:
                        case BADESC:
                        default:
                            if (++errors > MaxErrors) Abort("Receiver is not responding.");
                            break;
                    }
                }

                // ---- data
                var buf = new byte[Math.Min(BlockSize, MaxSubpacket)];
                long length = fs.Length;
                errors = 0;

                while (true)
                {
                    pos = Math.Min(pos, length);
                    fs.Position = pos;
                    SendBinHeader(ZDATA, pos);
                    long sinceAck = 0;
                    bool restart = false;

                    while (!restart)
                    {
                        int n = fs.Read(buf, 0, buf.Length);
                        bool last = pos + n >= length;
                        byte end;
                        if (last) end = ZCRCE;
                        else if (!canOverlap || (rxBuf > 0 && sinceAck + n >= rxBuf)) end = ZCRCW;
                        else end = ZCRCG;

                        SendData(buf, n, end);
                        pos += n;
                        sinceAck += n;
                        _p.BytesDone(pos);

                        if (end == ZCRCW)
                        {
                            // wait for the receiver to catch up
                            var h = WaitAck(pos, out long newPos);
                            if (h == ZRPOS) { pos = newPos; restart = true; Note(pos); break; }
                            if (h == ZSKIP) { _p.FileFinished(info.Name, false); return; }
                            sinceAck = 0;
                        }
                        else if (_ch.Available > 0)
                        {
                            // something came back while streaming: usually ZRPOS after an error
                            var h = ReadHeader(2000, pollOnly: true);
                            if (h.Type == ZRPOS) { pos = h.Pos; restart = true; Note(pos); break; }
                            if (h.Type == ZSKIP) { _p.FileFinished(info.Name, false); return; }
                            if (h.Type == ZCAN || h.Type == ZABORT) throw new TransferAbortedException("Cancelled by receiver.");
                        }

                        if (last) break;
                    }
                    if (restart) continue;

                    // ---- end of file
                    bool done = false;
                    int eofTries = 0;
                    while (!done && !restart)
                    {
                        SendBinHeader(ZEOF, pos);
                        var h = ReadHeader(10000);
                        switch (h.Type)
                        {
                            case ZRINIT: done = true; break;
                            case ZRPOS: pos = h.Pos; restart = true; Note(pos); break;
                            case ZSKIP: done = true; break;
                            case ZACK: break;
                            case ZCAN:
                            case ZABORT:
                            case ZFERR: throw new TransferAbortedException("Cancelled by receiver.");
                            default:
                                if (++eofTries > MaxErrors) Abort("No reply to end of file.");
                                break;
                        }
                    }
                    if (done) break;
                }
            }
            _p.FileFinished(info.Name, true);
        }

        private long _lastErrPos = -1;
        private int _errCount;

        /// <summary>Count resend requests; the count restarts whenever the transfer gets further than last time.</summary>
        private void Note(long pos)
        {
            if (pos > _lastErrPos) _errCount = 0;
            _lastErrPos = pos;
            if (++_errCount > MaxErrors) Abort("Too many errors at the same place.");
            _p.Error($"Receiver asked for a resend from {pos}");
        }

        private int WaitAck(long pos, out long newPos)
        {
            newPos = pos;
            for (int i = 0; i < MaxErrors; i++)
            {
                var h = ReadHeader(10000);
                switch (h.Type)
                {
                    case ZACK: return ZACK;
                    case ZRPOS: newPos = h.Pos; return ZRPOS;
                    case ZSKIP: return ZSKIP;
                    case ZCAN:
                    case ZABORT: throw new TransferAbortedException("Cancelled by receiver.");
                    case TIMEOUT:
                        // our ZCRCW may have been lost: the receiver will time out and send ZRPOS
                        break;
                }
            }
            Abort("Receiver stopped acknowledging.");
            return -1;
        }

        private static long FileCrc(FileStream fs)
        {
            long save = fs.Position;
            fs.Position = 0;
            uint crc = 0xFFFFFFFF;
            var b = new byte[8192];
            int n;
            while ((n = fs.Read(b, 0, b.Length)) > 0)
                for (int i = 0; i < n; i++) crc = Crc32.Update(crc, b[i]);
            fs.Position = save;
            return ~crc;
        }
    }
}
