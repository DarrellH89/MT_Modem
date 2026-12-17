using System;
using System.IO;
using System.Threading;

namespace MT_MDM.Transfer
{
    /// <summary>Byte pipe to the remote side, used by the transfer protocols.</summary>
    public interface ITransferChannel
    {
        /// <summary>Next received byte, or -1 after <paramref name="timeoutMs"/>. Throws when cancelled.</summary>
        int ReadByte(int timeoutMs);
        int Available { get; }
        void Write(byte[] data, int offset, int count);
        /// <summary>Discard anything received but not yet read.</summary>
        void Purge();
        CancellationToken Token { get; }
    }

    public interface ITransferProgress
    {
        void FileStarted(string name, long size);
        void BytesDone(long bytes);
        void Status(string text);
        void Error(string text);
        void FileFinished(string name, bool ok);
    }

    public class NullProgress : ITransferProgress
    {
        public void FileStarted(string name, long size) { }
        public void BytesDone(long bytes) { }
        public void Status(string text) { }
        public void Error(string text) { }
        public void FileFinished(string name, bool ok) { }
    }

    public class TransferAbortedException : Exception
    {
        public TransferAbortedException(string message) : base(message) { }
    }

    public enum Protocol { Xmodem, Xmodem1K, Ymodem, Zmodem }

    /// <summary>
    /// Thread-safe receive queue that the serial reader fills while a transfer runs.
    /// </summary>
    public class QueueChannel : ITransferChannel
    {
        private readonly byte[] _buf = new byte[256 * 1024];
        private int _head, _count;
        private readonly object _lock = new object();
        private readonly Action<byte[], int, int> _write;
        private readonly CancellationToken _token;

        public QueueChannel(Action<byte[], int, int> write, CancellationToken token)
        {
            _write = write;
            _token = token;
        }

        public CancellationToken Token => _token;

        public void Enqueue(byte[] data, int count)
        {
            lock (_lock)
            {
                for (int i = 0; i < count; i++)
                {
                    // full: give the reader a moment, then drop (the protocol will recover)
                    if (_count == _buf.Length) Monitor.Wait(_lock, 2000);
                    if (_count == _buf.Length) break;
                    _buf[(_head + _count) % _buf.Length] = data[i];
                    _count++;
                }
                Monitor.PulseAll(_lock);
            }
        }

        public int Available { get { lock (_lock) return _count; } }

        public int ReadByte(int timeoutMs)
        {
            var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            lock (_lock)
            {
                while (_count == 0)
                {
                    _token.ThrowIfCancellationRequested();
                    int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0) return -1;
                    Monitor.Wait(_lock, Math.Min(left, 100));
                }
                byte b = _buf[_head];
                _head = (_head + 1) % _buf.Length;
                if (_count-- == _buf.Length) Monitor.PulseAll(_lock);
                return b;
            }
        }

        public void Write(byte[] data, int offset, int count)
        {
            _token.ThrowIfCancellationRequested();
            _write(data, offset, count);
        }

        public void Purge()
        {
            lock (_lock) { _head = 0; _count = 0; Monitor.PulseAll(_lock); }
        }
    }

    public static class Crc16
    {
        private static readonly ushort[] Table = BuildTable();

        private static ushort[] BuildTable()
        {
            var t = new ushort[256];
            for (int i = 0; i < 256; i++)
            {
                int crc = i << 8;
                for (int j = 0; j < 8; j++)
                    crc = (crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1;
                t[i] = (ushort)crc;
            }
            return t;
        }

        /// <summary>CRC-16/XMODEM (CCITT polynomial, initial value 0).</summary>
        public static ushort Update(ushort crc, byte b) => (ushort)((crc << 8) ^ Table[((crc >> 8) ^ b) & 0xFF]);

        public static ushort Compute(byte[] data, int offset, int count, ushort crc = 0)
        {
            for (int i = 0; i < count; i++) crc = Update(crc, data[offset + i]);
            return crc;
        }
    }

    public static class Crc32
    {
        private static readonly uint[] Table = BuildTable();

        private static uint[] BuildTable()
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int j = 0; j < 8; j++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[i] = c;
            }
            return t;
        }

        /// <summary>Running CRC-32 register (start with 0xFFFFFFFF, complement at the end).</summary>
        public static uint Update(uint crc, byte b) => Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
    }

    public static class TransferFiles
    {
        /// <summary>Safe local file name for a name sent by the remote side.</summary>
        public static string SafeName(string remoteName)
        {
            string name = remoteName.Replace('\\', '/');
            int slash = name.LastIndexOf('/');
            if (slash >= 0) name = name.Substring(slash + 1);
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            name = name.Trim().TrimEnd('.');
            if (name.Length == 0) name = "download.bin";
            return name;
        }

        /// <summary>Path in <paramref name="dir"/>; when not overwriting, adds (1), (2)... to avoid clobbering a file.</summary>
        public static string TargetPath(string dir, string remoteName, bool overwrite)
        {
            string name = SafeName(remoteName);
            string path = Path.Combine(dir, name);
            if (overwrite || !File.Exists(path)) return path;
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            for (int i = 1; ; i++)
            {
                path = Path.Combine(dir, $"{stem}({i}){ext}");
                if (!File.Exists(path)) return path;
            }
        }

        public static long ToUnixTime(DateTime utc) => (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        public static DateTime FromUnixTime(long s) => new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(s);
    }
}
