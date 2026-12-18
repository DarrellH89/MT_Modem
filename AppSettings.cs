using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace MT_MDM
{
    /// <summary>
    /// User settings, stored as name=value lines in %APPDATA%\MT_MDM\settings.ini.
    /// Every public field is saved and loaded automatically.
    /// </summary>
    public class AppSettings
    {
        // connection
        public string PortName = "COM1";
        public int BaudRate = 9600;
        public int DataBits = 8;
        public string Parity = "None";          // None, Odd, Even, Mark, Space
        public string StopBits = "One";         // One, OnePointFive, Two
        public string Flow = "None";            // None, RtsCts, XonXoff
        public bool Dtr = true;

        // terminal
        public bool LocalEcho = false;
        public bool WrapAtEnd = false;          // H19 power-up default is discard at end of line
        public bool AutoLfOnCr = false;
        public bool AutoCrOnLf = false;
        public bool BackspaceSendsDel = false;
        public string Phosphor = "Green";       // Green, White, Amber
        public string TerminalFont = "TrueType"; // TrueType (Heathkit19.ttf) or ROM (444-29 bitmap)
        public bool KeepAspect = true;
        public bool Scanlines = false;
        public bool BlinkCursor = true;
        public bool Bell = true;

        // scrollback and clipboard
        public int ScrollbackLines = 10000;
        public bool PushClearedScreen = true;
        public bool CopyOnSelect = true;
        public int CopyLastLines = 200;
        public int PasteCharDelayMs = 2;
        public int PasteLineDelayMs = 50;

        // transfers
        public string DownloadDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MT Modem Downloads");
        public string UploadDir = "";
        public bool OverwriteFiles = false;
        public bool ZmodemAutoStart = true;
        public bool StripCpmEof = false;

        // window
        public int WindowX = -1, WindowY = -1, WindowW = 0, WindowH = 0;
        public bool Maximized = false;

        public static string Folder
        {
            get
            {
                var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MT_MDM");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        public static string FilePath => Path.Combine(Folder, "settings.ini");
        public static string KeyMapPath => Path.Combine(Folder, "keymap.txt");

        public static AppSettings Load()
        {
            var s = new AppSettings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0 || line.StartsWith("#")) continue;
                    var f = typeof(AppSettings).GetField(line.Substring(0, eq).Trim(), BindingFlags.Public | BindingFlags.Instance);
                    if (f == null) continue;
                    var v = line.Substring(eq + 1).Trim();
                    try
                    {
                        if (f.FieldType == typeof(string)) f.SetValue(s, v);
                        else if (f.FieldType == typeof(int)) f.SetValue(s, int.Parse(v, CultureInfo.InvariantCulture));
                        else if (f.FieldType == typeof(bool)) f.SetValue(s, bool.Parse(v));
                    }
                    catch { }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                var sb = new StringBuilder("# MT Modem settings\r\n");
                foreach (var f in typeof(AppSettings).GetFields(BindingFlags.Public | BindingFlags.Instance))
                    sb.Append(f.Name).Append('=').Append(Convert.ToString(f.GetValue(this), CultureInfo.InvariantCulture)).Append("\r\n");
                File.WriteAllText(FilePath, sb.ToString());
            }
            catch { }
        }

        public AppSettings Clone() => (AppSettings)MemberwiseClone();
    }
}
