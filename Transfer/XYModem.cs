using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MT_MDM.Transfer
{
    /// <summary>
    /// XMODEM (checksum / CRC), XMODEM-1K and YMODEM batch, sender and receiver.
    /// </summary>
    public class XYModem
    {
        private const byte SOH = 0x01, STX = 0x02, EOT = 0x04, ACK = 0x06, NAK = 0x15, CAN = 0x18, SUB = 0x1A;
        private const byte C = (byte)'C';

        private readonly ITransferChannel _ch;
        private readonly ITransferProgress _p;

        public int MaxErrors { get; set; } = 10;
        /// <summary>Seconds to wait for the receiver to start, or for the sender's first block.</summary>
        public int StartTimeout { get; set; } = 60;
        public bool Overwrite { get; set; }
        /// <summary>XMODEM receive: drop trailing ^Z (CP/M end-of-file padding) from the last block.</summary>
        public bool StripSub { get; set; }

        public XYModem(ITransferChannel channel, ITransferProgress progress)
        {
            _ch = channel;
            _p = progress ?? new NullProgress();
        }

        public static readonly byte[] CancelSequence = { CAN, CAN, CAN, CAN, CAN, CAN, CAN, CAN, 8, 8, 8, 8, 8, 8, 8, 8 };

        private void Write(params byte[] b) => _ch.Write(b, 0, b.Length);

        // ================================================================== sending

        public void SendXmodem(string path, bool use1K)
        {
            _p.Status("Waiting for receiver...");
            bool crc = WaitForStart(out _);
            var info = new FileInfo(path);
            _p.FileStarted(info.Name, info.Length);
            SendFileData(path, crc, use1K && crc, padTo: true);
            _p.FileFinished(info.Name, true);
        }

        public void SendYmodem(IList<string> paths)
        {
            foreach (var path in paths)
            {
                var info = new FileInfo(path);
                _p.Status("Waiting for receiver...");
                WaitForStart(out _);
                _p.FileStarted(info.Name, info.Length);

                // block 0: name NUL "length mtime mode" NUL
                var header = new List<byte>(Encoding.ASCII.GetBytes(info.Name));
                header.Add(0);
                long mtime = TransferFiles.ToUnixTime(info.LastWriteTimeUtc);
                header.AddRange(Encoding.ASCII.GetBytes($"{info.Length} {Convert.ToString(mtime, 8)} 100644"));
                header.Add(0);
                int size = header.Count <= 128 ? 128 : 1024;
                var block = new byte[size];
                header.CopyTo(0, block, 0, Math.Min(header.Count, size));
                SendBlock(0, block, 0, size, size, crc: true, pad: 0);

                // receiver sends 'C' again to start the data
                WaitForStart(out _);
                SendFileData(path, true, true, padTo: true);
                _p.FileFinished(info.Name, true);
            }

            // end of batch: empty block 0
            _p.Status("Ending batch...");
            WaitForStart(out _);
            SendBlock(0, new byte[128], 0, 128, 128, crc: true, pad: 0);
            _p.Status("Done.");
        }

        /// <summary>Wait for 'C' (CRC) or NAK (checksum). Returns true for CRC.</summary>
        private bool WaitForStart(out bool gotG)
        {
            gotG = false;
            var end = DateTime.UtcNow.AddSeconds(StartTimeout);
            int cans = 0;
            while (DateTime.UtcNow < end)
            {
                int b = _ch.ReadByte(1000);
                if (b < 0) continue;
                if (b == C) return true;
                if (b == NAK) return false;
                if (b == CAN) { if (++cans >= 2) throw new TransferAbortedException("Cancelled by receiver."); }
                else cans = 0;
            }
            throw new TransferAbortedException("Receiver did not start.");
        }

        private void SendFileData(string path, bool crc, bool use1K, bool padTo)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                long length = fs.Length, sent = 0;
                int blockNum = 1;
                var buf = new byte[1024];
                while (sent < length)
                {
                    long remaining = length - sent;
                    int size = use1K && remaining > 896 ? 1024 : 128;
                    fs.Position = sent;
                    int n = fs.Read(buf, 0, (int)Math.Min(size, remaining));
                    SendBlock((byte)blockNum, buf, 0, n, size, crc, SUB);
                    sent += n;
                    blockNum++;
                    _p.BytesDone(sent);
                }
            }
            SendEot();
        }

        private void SendBlock(byte num, byte[] data, int offset, int count, int size, bool crc, byte pad)
        {
            var pkt = new byte[3 + size + (crc ? 2 : 1)];
            pkt[0] = size == 1024 ? STX : SOH;
            pkt[1] = num;
            pkt[2] = (byte)(255 - num);
            Array.Copy(data, offset, pkt, 3, count);
            for (int i = count; i < size; i++) pkt[3 + i] = pad;
            if (crc)
            {
                ushort c = Crc16.Compute(pkt, 3, size);
                pkt[3 + size] = (byte)(c >> 8);
                pkt[4 + size] = (byte)c;
            }
            else
            {
                byte sum = 0;
                for (int i = 0; i < size; i++) sum += pkt[3 + i];
                pkt[3 + size] = sum;
            }

            int errors = 0;
            while (true)
            {
                _ch.Purge();                    // drop stale replies so they cannot ACK this block
                _ch.Write(pkt, 0, pkt.Length);
                int r = WaitReply(10000, cIsNak: num <= 1);
                if (r == ACK) return;
                if (r == CAN) throw new TransferAbortedException("Cancelled by receiver.");
                // NAK or timeout: resend
                if (++errors >= MaxErrors) throw new TransferAbortedException($"Too many errors on block {num}.");
                _p.Error(r < 0 ? $"Timeout on block {num}, resending" : $"Block {num} rejected, resending");
            }
        }

        /// <summary>Waits for ACK, NAK, 'C' or CAN CAN. Returns -1 on timeout.</summary>
        private int WaitReply(int timeoutMs, bool cIsNak)
        {
            var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < end)
            {
                int b = _ch.ReadByte(Math.Max(1, (int)(end - DateTime.UtcNow).TotalMilliseconds));
                if (b < 0) return -1;
                if (b == ACK || b == NAK) return b;
                if (b == C && cIsNak) return NAK;      // receiver is still asking to start
                if (b == CAN)
                {
                    int b2 = _ch.ReadByte(1000);
                    if (b2 == CAN) return CAN;
                }
            }
            return -1;
        }

        private void SendEot()
        {
            for (int i = 0; i < MaxErrors; i++)
            {
                _ch.Purge();
                Write(EOT);
                int r = WaitReply(5000, cIsNak: false);
                if (r == ACK) return;
                if (r == CAN) throw new TransferAbortedException("Cancelled by receiver.");
            }
            throw new TransferAbortedException("No acknowledgement for end of file.");
        }

        // ================================================================== receiving

        private enum Pkt { Ok, Eot, Cancel, Timeout, Bad }

        /// <summary>Receive one file with XMODEM (tries CRC first, then checksum).</summary>
        public string ReceiveXmodem(string path)
        {
            _p.FileStarted(Path.GetFileName(path), -1);
            _inTransfer = false;
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                byte[] pending = null;          // last block held back so trailing ^Z can be stripped
                int pendingLen = 0;
                long total = 0;

                bool crc = true;
                int expected = 1, errors = 0;
                bool started = false;
                byte startChar = C;
                var startEnd = DateTime.UtcNow.AddSeconds(StartTimeout);
                int startTries = 0;

                while (true)
                {
                    if (!started)
                    {
                        if (DateTime.UtcNow > startEnd) throw new TransferAbortedException("Sender did not start.");
                        if (++startTries > 3 && startChar == C) { startChar = NAK; crc = false; }
                        _p.Status(crc ? "Waiting for sender (CRC)..." : "Waiting for sender (checksum)...");
                        Write(startChar);
                    }

                    var r = ReadPacket(started ? 10000 : 3000, crc, out byte num, out byte[] data);
                    switch (r)
                    {
                        case Pkt.Cancel:
                            throw new TransferAbortedException("Cancelled by sender.");
                        case Pkt.Timeout:
                            if (!started) continue;
                            if (++errors >= MaxErrors) Abort("Too many timeouts.");
                            _p.Error("Timeout, sending NAK");
                            Write(NAK);
                            continue;
                        case Pkt.Bad:
                            if (++errors >= MaxErrors) Abort("Too many errors.");
                            _p.Error($"Bad block (expected {expected}), sending NAK");
                            Purge();
                            Write(NAK);
                            continue;
                        case Pkt.Eot:
                            if (!started) continue;
                            if (pending != null)
                            {
                                int len = pendingLen;
                                if (StripSub) while (len > 0 && pending[len - 1] == SUB) len--;
                                fs.Write(pending, 0, len);
                            }
                            Write(ACK);
                            _p.FileFinished(Path.GetFileName(path), true);
                            return path;
                    }

                    started = true;
                    _inTransfer = true;
                    if (num == (byte)expected)
                    {
                        if (pending != null) fs.Write(pending, 0, pendingLen);
                        pending = data;
                        pendingLen = data.Length;
                        total += data.Length;
                        expected++;
                        errors = 0;
                        _p.BytesDone(total);
                        Write(ACK);
                    }
                    else if (num == (byte)(expected - 1))
                    {
                        Write(ACK);       // duplicate of the last block
                    }
                    else Abort($"Block sequence error (got {num}, expected {(byte)expected}).");
                }
            }
        }

        /// <summary>Receive a YMODEM batch into <paramref name="dir"/>. Returns the files written.</summary>
        public List<string> ReceiveYmodem(string dir)
        {
            var files = new List<string>();
            while (true)
            {
                // ---- block 0
                _p.Status("Waiting for file name...");
                _inTransfer = false;
                byte[] hdr = null;
                int errors = 0;
                var startEnd = DateTime.UtcNow.AddSeconds(files.Count == 0 ? StartTimeout : 30);
                while (hdr == null)
                {
                    if (DateTime.UtcNow > startEnd) throw new TransferAbortedException("Sender did not start.");
                    Write(C);
                    var r = ReadPacket(3000, true, out byte num, out byte[] data);
                    if (r == Pkt.Cancel) throw new TransferAbortedException("Cancelled by sender.");
                    if (r == Pkt.Eot) { Write(ACK); continue; }          // late EOT from previous file
                    if (r == Pkt.Bad) { Purge(); if (++errors >= MaxErrors) Abort("Too many errors."); continue; }
                    if (r == Pkt.Ok && num != 0) { Write(ACK); continue; }      // late repeat of the last data block
                    if (r == Pkt.Ok && num == 0) hdr = data;
                }

                int z = Array.IndexOf(hdr, (byte)0);
                string name = Encoding.ASCII.GetString(hdr, 0, z < 0 ? 0 : z);
                if (name.Length == 0)
                {
                    Write(ACK);       // end of batch
                    _p.Status("Done.");
                    return files;
                }

                long length = -1;
                DateTime? mtime = null;
                int infoEnd = Array.IndexOf(hdr, (byte)0, z + 1);
                var info = Encoding.ASCII.GetString(hdr, z + 1, (infoEnd < 0 ? hdr.Length : infoEnd) - z - 1).Trim();
                var parts = info.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0 && long.TryParse(parts[0], out long l)) length = l;
                if (parts.Length > 1)
                {
                    try { long t = Convert.ToInt64(parts[1], 8); if (t > 0) mtime = TransferFiles.FromUnixTime(t); } catch { }
                }

                string path = TransferFiles.TargetPath(dir, name, Overwrite);
                Write(ACK);
                _p.FileStarted(Path.GetFileName(path), length);

                // ---- data
                bool ok = ReceiveData(path, length, crc: true, sendStart: true);
                if (ok)
                {
                    if (mtime.HasValue) try { File.SetLastWriteTimeUtc(path, mtime.Value); } catch { }
                    files.Add(path);
                }
                _p.FileFinished(Path.GetFileName(path), ok);
            }
        }

        private bool ReceiveData(string path, long length, bool crc, bool sendStart)
        {
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                long total = 0;
                int expected = 1, errors = 0;
                bool started = false;
                var startEnd = DateTime.UtcNow.AddSeconds(30);
                bool eotSeen = false;

                while (true)
                {
                    if (!started && sendStart && !eotSeen)
                    {
                        if (DateTime.UtcNow > startEnd) throw new TransferAbortedException("Sender did not start data.");
                        Write(C);
                    }
                    var r = ReadPacket(started ? 10000 : 3000, crc, out byte num, out byte[] data);
                    switch (r)
                    {
                        case Pkt.Cancel: throw new TransferAbortedException("Cancelled by sender.");
                        case Pkt.Timeout:
                            if (eotSeen) { Write(ACK); return true; }
                            if (!started) continue;
                            if (++errors >= MaxErrors) Abort("Too many timeouts.");
                            _p.Error("Timeout, sending NAK");
                            Write(NAK);
                            continue;
                        case Pkt.Bad:
                            if (++errors >= MaxErrors) Abort("Too many errors.");
                            _p.Error($"Bad block (expected {expected}), sending NAK");
                            Purge();
                            Write(NAK);
                            continue;
                        case Pkt.Eot:
                            // YMODEM: NAK the first EOT, ACK the second
                            if (!eotSeen) { eotSeen = true; Write(NAK); continue; }
                            Write(ACK);
                            if (length >= 0 && fs.Length > length) fs.SetLength(length);
                            return true;
                    }

                    if (!started && num == 0) { Write(ACK); continue; }      // repeated block 0
                    started = true;
                    _inTransfer = true;
                    eotSeen = false;
                    if (num == (byte)expected)
                    {
                        int n = data.Length;
                        if (length >= 0 && total + n > length) n = (int)Math.Max(0, length - total);
                        fs.Write(data, 0, n);
                        total += n;
                        expected++;
                        errors = 0;
                        _p.BytesDone(total);
                        Write(ACK);
                    }
                    else if (num == (byte)(expected - 1)) Write(ACK);
                    else Abort($"Block sequence error (got {num}, expected {(byte)expected}).");
                }
            }
        }

        private bool _inTransfer;

        private Pkt ReadPacket(int timeoutMs, bool crc, out byte num, out byte[] data)
        {
            num = 0;
            data = null;
            int h;
            var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (true)
            {
                int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                if (left <= 0) return Pkt.Timeout;
                h = _ch.ReadByte(left);
                if (h < 0) return Pkt.Timeout;
                if (h == SOH || h == STX) break;
                if (h == EOT)
                {
                    // a real EOT is followed by silence while the sender waits for our reply
                    if (_ch.ReadByte(200) < 0) return Pkt.Eot;
                    return Pkt.Bad;
                }
                if (h == CAN)
                {
                    if (_ch.ReadByte(1000) == CAN) return Pkt.Cancel;
                    return Pkt.Bad;
                }
                // Before the transfer starts, ignore stray characters (echoes, prompts).
                // Once it is running, anything else means a damaged block: purge and NAK.
                if (_inTransfer) return Pkt.Bad;
            }

            int size = h == STX ? 1024 : 128;
            int n1 = _ch.ReadByte(1000), n2 = _ch.ReadByte(1000);
            if (n1 < 0 || n2 < 0) return Pkt.Bad;
            data = new byte[size];
            for (int i = 0; i < size; i++)
            {
                int b = _ch.ReadByte(1000);
                if (b < 0) return Pkt.Bad;
                data[i] = (byte)b;
            }
            if (crc)
            {
                int c1 = _ch.ReadByte(1000), c2 = _ch.ReadByte(1000);
                if (c1 < 0 || c2 < 0) return Pkt.Bad;
                if (Crc16.Compute(data, 0, size) != (ushort)((c1 << 8) | c2)) return Pkt.Bad;
            }
            else
            {
                int c1 = _ch.ReadByte(1000);
                if (c1 < 0) return Pkt.Bad;
                byte sum = 0;
                foreach (var b in data) sum += b;
                if (sum != c1) return Pkt.Bad;
            }
            if ((n1 ^ n2) != 0xFF) return Pkt.Bad;
            num = (byte)n1;
            return Pkt.Ok;
        }

        /// <summary>Wait for the line to go quiet, then drop what was received.</summary>
        private void Purge()
        {
            while (_ch.ReadByte(500) >= 0) { }
            _ch.Purge();
        }

        private void Abort(string why)
        {
            _ch.Write(CancelSequence, 0, CancelSequence.Length);
            throw new TransferAbortedException(why);
        }
    }
}
