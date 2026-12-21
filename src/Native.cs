// Copied from the first version: internet clock, on-screen messages, Windows calls.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
// Internet time, so changing the PC clock gives no extra time. Falls back to the PC clock until the first sync.
class TrustedClock
{
    readonly Stopwatch sw = Stopwatch.StartNew();
    DateTime baseUtc;
    double baseAt, nextTry;
    public bool Synced;

    public DateTime UtcNow { get { return Synced ? baseUtc.AddSeconds(sw.Elapsed.TotalSeconds - baseAt) : DateTime.UtcNow; } }

    public void SyncIfDue()
    {
        if (sw.Elapsed.TotalSeconds < nextTry) return;
        nextTry = sw.Elapsed.TotalSeconds + (Synced ? 1800 : 30);
        foreach (string host in new[] { "time.windows.com", "time.cloudflare.com", "pool.ntp.org" })
            try
            {
                var buf = new byte[48];
                buf[0] = 0x1B;
                using (var u = new UdpClient())
                {
                    u.Client.ReceiveTimeout = 1500;
                    u.Connect(host, 123);
                    u.Send(buf, 48);
                    var ep = new IPEndPoint(IPAddress.Any, 0);
                    buf = u.Receive(ref ep);
                }
                if (buf.Length < 48) continue;
                uint s = (uint)(buf[40] << 24 | buf[41] << 16 | buf[42] << 8 | buf[43]);
                DateTime t = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(s);
                if (t.Year < 2026) continue;
                baseUtc = t; baseAt = sw.Elapsed.TotalSeconds; Synced = true;
                return;
            }
            catch { }
    }
}

static class Notifier
{
    class Banner : Form
    {
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            // topmost, never takes focus, clicks pass through to the game
            get { CreateParams c = base.CreateParams; c.ExStyle |= 0x08000000 | 0x8 | 0x80 | 0x20 | 0x80000; return c; }
        }
    }

    // One banner on every monitor, so it is seen wherever the game is.
    public static void Show(string text)
    {
        var all = new List<Banner>();
        foreach (Screen scr in Screen.AllScreens)
        {
            var f = new Banner();
            f.FormBorderStyle = FormBorderStyle.None;
            f.StartPosition = FormStartPosition.Manual;
            f.AutoScaleMode = AutoScaleMode.None;
            f.BackColor = Color.FromArgb(24, 24, 28);
            f.ShowInTaskbar = false;
            f.Opacity = 0.93;
            var l = new Label();
            l.Text = text; l.ForeColor = Color.White; l.Font = new Font("Segoe UI Semibold", 18);
            l.AutoSize = true; l.MaximumSize = new Size(900, 0); l.Padding = new Padding(28, 18, 28, 18);
            f.Controls.Add(l);
            f.ClientSize = l.PreferredSize;
            f.Location = new Point(scr.Bounds.Left + (scr.Bounds.Width - f.Width) / 2, scr.Bounds.Top + 60);
            all.Add(f);
        }
        var t = new System.Windows.Forms.Timer();
        t.Interval = 8000;
        t.Tick += delegate { Application.Exit(); };
        t.Start();
        var voice = new Thread(delegate()
        {
            try { using (var v = new System.Speech.Synthesis.SpeechSynthesizer()) v.Speak(text); } catch { }
        });
        voice.IsBackground = true;
        voice.Start();
        foreach (Banner f in all) f.Show();
        Application.Run();
    }
}

static class Native
{
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSQueryUserToken(uint session, out IntPtr token);
    [DllImport("userenv.dll", SetLastError = true)] static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
    [DllImport("userenv.dll")] static extern bool DestroyEnvironmentBlock(IntPtr env);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessAsUser(IntPtr token, string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb; public string reserved, desktop, title;
        public int x, y, xs, ys, xc, yc, fill, flags; public short show, cb2;
        public IntPtr r2, hin, hout, herr;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int pid, tid; }

    public static string ImagePath(int pid)
    {
        IntPtr h = OpenProcess(0x1000, false, pid);
        if (h == IntPtr.Zero) return null;
        try { var sb = new StringBuilder(1024); int n = sb.Capacity; return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : null; }
        finally { CloseHandle(h); }
    }

    // Runs the message window as the signed-in person, with their normal rights.
    public static void StartOnScreen(string cmd)
    {
        IntPtr token, env = IntPtr.Zero;
        if (!WTSQueryUserToken(WTSGetActiveConsoleSessionId(), out token)) throw new System.ComponentModel.Win32Exception();
        try
        {
            CreateEnvironmentBlock(out env, token, false);
            var si = new STARTUPINFO(); si.cb = Marshal.SizeOf(si); si.desktop = @"winsta0\default";
            PROCESS_INFORMATION pi;
            if (!CreateProcessAsUser(token, null, new StringBuilder(cmd), IntPtr.Zero, IntPtr.Zero, false, 0x400, env, null, ref si, out pi))
                throw new System.ComponentModel.Win32Exception();
            CloseHandle(pi.hProcess); CloseHandle(pi.hThread);
        }
        finally { if (env != IntPtr.Zero) DestroyEnvironmentBlock(env); CloseHandle(token); }
    }
}
