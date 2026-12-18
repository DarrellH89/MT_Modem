using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MT_MDM.Transfer;

namespace MT_MDM.UI
{
    /// <summary>Progress window for a file transfer. Runs the transfer on a worker thread.</summary>
    public class TransferDialog : Form, ITransferProgress
    {
        private readonly Label _file = new Label();
        private readonly Label _bytes = new Label();
        private readonly Label _status = new Label();
        private readonly ProgressBar _bar = new ProgressBar();
        private readonly ListBox _log = new ListBox();
        private readonly Button _cancel = new Button();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Action<CancellationToken, ITransferProgress> _work;
        private readonly Action _sendCancel;

        private long _size = -1, _done;
        private int _errors, _filesOk;
        private readonly Stopwatch _clock = new Stopwatch();
        private bool _finished;

        public bool Succeeded { get; private set; }
        public CancellationToken Token => _cts.Token;

        public TransferDialog(string title, Action<CancellationToken, ITransferProgress> work, Action sendCancel)
        {
            _work = work;
            _sendCancel = sendCancel;

            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(480, 300);
            Font = new Font("Segoe UI", 9f);

            _file.SetBounds(12, 12, 456, 20);
            _file.Font = new Font(Font, FontStyle.Bold);
            _file.Text = "Starting...";
            _bar.SetBounds(12, 38, 456, 22);
            _bytes.SetBounds(12, 66, 456, 20);
            _status.SetBounds(12, 88, 456, 20);
            _log.SetBounds(12, 112, 456, 140);
            _log.IntegralHeight = false;
            _cancel.SetBounds(368, 262, 100, 28);
            _cancel.Text = "Cancel";
            _cancel.Click += (s, e) => { if (_finished) Close(); else CancelTransfer(); };
            Controls.AddRange(new Control[] { _file, _bar, _bytes, _status, _log, _cancel });
            CancelButton = _cancel;

            var timer = new System.Windows.Forms.Timer { Interval = 250 };
            timer.Tick += (s, e) => UpdateBytes();
            timer.Start();
            FormClosed += (s, e) => timer.Dispose();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _clock.Start();
            Task.Run(() =>
            {
                string result;
                bool ok = false;
                try
                {
                    _work(_cts.Token, this);
                    ok = true;
                    result = "Transfer complete.";
                }
                catch (OperationCanceledException)
                {
                    try { _sendCancel(); } catch { }
                    result = "Cancelled.";
                }
                catch (TransferAbortedException ex) { result = "Transfer failed: " + ex.Message; }
                catch (Exception ex)
                {
                    try { _sendCancel(); } catch { }
                    result = "Transfer failed: " + ex.Message;
                }
                BeginInvoke(new Action(() => Finish(ok, result)));
            });
        }

        private void CancelTransfer()
        {
            _cancel.Enabled = false;
            Log("Cancelling...");
            _cts.Cancel();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_finished)
            {
                e.Cancel = true;
                CancelTransfer();
                return;
            }
            base.OnFormClosing(e);
        }

        private void Finish(bool ok, string result)
        {
            _finished = true;
            Succeeded = ok;
            _clock.Stop();
            UpdateBytes();
            _status.Text = result;
            Log(result);
            _cancel.Text = "Close";
            _cancel.Enabled = true;
            if (ok)
            {
                // close by itself shortly after a clean transfer
                var t = new System.Windows.Forms.Timer { Interval = 1500 };
                t.Tick += (s, e) => { t.Dispose(); if (!IsDisposed) Close(); };
                t.Start();
            }
        }

        private void Ui(Action a)
        {
            if (IsDisposed) return;
            try { BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        private void Log(string s)
        {
            _log.Items.Add(DateTime.Now.ToString("HH:mm:ss  ") + s);
            _log.TopIndex = Math.Max(0, _log.Items.Count - 1);
        }

        private void UpdateBytes()
        {
            long done = Interlocked.Read(ref _done);
            double secs = Math.Max(0.001, _clock.Elapsed.TotalSeconds);
            string rate = done > 0 ? $"{done / secs:N0} bytes/s" : "";
            string size = _size >= 0 ? $" of {_size:N0}" : "";
            _bytes.Text = $"{done:N0}{size} bytes   {rate}   errors: {_errors}   time: {_clock.Elapsed:mm\\:ss}";
            if (_size > 0)
            {
                _bar.Style = ProgressBarStyle.Continuous;
                _bar.Maximum = 1000;
                _bar.Value = (int)Math.Min(1000, done * 1000 / _size);
            }
            else if (_size == 0) _bar.Value = 0;
        }

        // ---- ITransferProgress (called on the worker thread)

        public void FileStarted(string name, long size)
        {
            Interlocked.Exchange(ref _done, 0);
            Ui(() =>
            {
                _size = size;
                _file.Text = name;
                _bar.Maximum = 1000;
                _bar.Value = 0;
                _bar.Style = size > 0 ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
                _clock.Restart();
                Log($"{name}" + (size >= 0 ? $" ({size:N0} bytes)" : ""));
            });
        }

        public void BytesDone(long bytes) => Interlocked.Exchange(ref _done, bytes);

        public void Status(string text) => Ui(() => _status.Text = text);

        public void Error(string text)
        {
            Interlocked.Increment(ref _errors);
            Ui(() => Log(text));
        }

        public void FileFinished(string name, bool ok)
        {
            if (ok) Interlocked.Increment(ref _filesOk);
            Ui(() => Log(ok ? $"{name}: done" : $"{name}: skipped"));
        }
    }
}
