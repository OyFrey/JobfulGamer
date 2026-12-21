// Installing and updating. The one exe is also its own installer: double-click it, press Install.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.ServiceProcess;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Setup
{
    public const string Name = "JobfulGamer";
    public const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\JobfulGamer";
    const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    public static string Version
    {
        get { Version v = Assembly.GetExecutingAssembly().GetName().Version; return v.Major + "." + v.Minor + "." + v.Build; }
    }

    static string ProgramFiles { get { return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles); } }
    public static string Dir { get { return Path.Combine(ProgramFiles, Name); } }
    public static string Exe { get { return Path.Combine(Dir, Name + ".exe"); } }

    public static bool RunningInstalled
    {
        get { return string.Equals(Path.GetFullPath(Application.ExecutablePath), Exe, StringComparison.OrdinalIgnoreCase); }
    }

    static bool ServiceExists(string name)
    {
        foreach (ServiceController s in ServiceController.GetServices())
            using (s) if (string.Equals(s.ServiceName, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static string InstalledVersion
    {
        get
        {
            try { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(UninstallKey)) return k == null ? null : k.GetValue("DisplayVersion") as string; }
            catch { return null; }
        }
    }

    // ---- the elevated part
    public static int Install(string resultFile, string parentPid)
    {
        var log = new System.Text.StringBuilder();
        try
        {
            int parent = 0;
            int.TryParse(parentPid, out parent);
            Directory.CreateDirectory(Dir);

            // stop the running copy so its file can be replaced; disabled first so Windows doesn't restart it
            if (ServiceExists(Name))
            {
                Run("schtasks.exe", "/change /tn JobfulGamerGuard /disable");
                Run("sc.exe", "config JobfulGamer start= disabled");
            }
            KillAll(Name, parent);

            MigrateGameWall(log);

            if (!RunningInstalled)
            {
                for (int i = 0; ; i++)
                    try { File.Copy(Application.ExecutablePath, Exe, true); break; }
                    catch (IOException) { if (i == 10) throw; Thread.Sleep(500); }   // the old copy may still be closing
            }
            string config = Path.Combine(Dir, "config.txt");
            if (!File.Exists(config)) File.WriteAllText(config, new Settings().ToText());

            if (!ServiceExists(Name))
                Run("sc.exe", "create JobfulGamer binPath= \"\\\"" + Exe + "\\\"\" start= auto DisplayName= JobfulGamer");
            Run("sc.exe", "description JobfulGamer \"Keeps the games you chose to their daily time limit.\"");
            Run("sc.exe", "config JobfulGamer start= auto");
            // if it is killed, Windows starts it again after one second, every time
            Run("sc.exe", "failure JobfulGamer reset= 0 actions= restart/1000/restart/1000/restart/1000");
            Run("sc.exe", "failureflag JobfulGamer 1");
            // second layer: every minute, switch the service back on if it was disabled
            Run("schtasks.exe", "/create /f /tn JobfulGamerGuard /sc minute /mo 1 /ru SYSTEM /rl HIGHEST /tr \"cmd.exe /c sc config JobfulGamer start= auto & sc start JobfulGamer\"");
            Run("schtasks.exe", "/change /tn JobfulGamerGuard /enable");

            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(RunKey)) k.SetValue(Name, "\"" + Exe + "\" --tray");
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", Name);
                k.SetValue("DisplayVersion", Version);
                k.SetValue("Publisher", Name);
                k.SetValue("DisplayIcon", Exe);
                k.SetValue("InstallLocation", Dir);
                k.SetValue("UninstallString", "\"" + Exe + "\" --uninstall");
                k.SetValue("URLInfoAbout", "https://github.com/OyFrey/JobfulGamer");
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                k.SetValue("EstimatedSize", (int)(new FileInfo(Exe).Length / 1024) + 1, RegistryValueKind.DWord);
            }

            using (var sc = new ServiceController(Name))
            {
                if (sc.Status != ServiceControllerStatus.Running) sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
            }
            log.Append("OK ").Append(Version);
            Write(resultFile, log.ToString());
            return 0;
        }
        catch (Exception e)
        {
            log.Append("FAILED: ").Append(e.Message);
            Write(resultFile, log.ToString());
            return 1;
        }
    }

    // GameWall was this app's working name. Keep its apps, time and tokens, then remove it.
    static void MigrateGameWall(System.Text.StringBuilder log)
    {
        string old = Path.Combine(ProgramFiles, "GameWall");
        bool svc = ServiceExists("GameWall");
        if (!svc && !Directory.Exists(old)) return;
        if (svc)
        {
            Run("schtasks.exe", "/change /tn GameWallGuard /disable");
            Run("sc.exe", "config GameWall start= disabled");
        }
        KillAll("GameWall", 0);
        Thread.Sleep(1000);

        foreach (string f in new[] { "config.txt", "played.txt", "played.bak", "state.txt", "state.bak" })
        {
            string from = Path.Combine(old, f), to = Path.Combine(Dir, f);
            if (File.Exists(from) && !File.Exists(to)) File.Copy(from, to);
        }
        try
        {
            using (RegistryKey from = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\GameWall"))
            using (RegistryKey to = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\JobfulGamer"))
                if (from != null)
                    foreach (string v in new[] { "Played", "State" })
                        if (from.GetValue(v) != null && to.GetValue(v) == null) to.SetValue(v, from.GetValue(v));
        }
        catch { }
        try
        {
            Settings s = Settings.Load(Path.Combine(old, "config.txt"));
            foreach (AppRule a in s.Apps) Run("netsh.exe", "advfirewall firewall delete rule name=GameWall-" + a.Id);
        }
        catch { }
        // the new service clears GameWall's launch blocks when it starts, and puts back the ones still needed
        Run("schtasks.exe", "/delete /tn GameWallGuard /f");
        Run("sc.exe", "delete GameWall");
        try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\GameWall", false); } catch { }
        try { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(RunKey, true)) if (k != null) k.DeleteValue("GameWall", false); } catch { }
        try { Directory.Delete(old, true); } catch { }
        log.Append("moved over from GameWall; ");
    }

    static void KillAll(string name, int alsoSpare)
    {
        int me = Process.GetCurrentProcess().Id;
        foreach (Process p in Process.GetProcessesByName(name))
            using (p)
                if (p.Id != me && p.Id != alsoSpare)
                    try { p.Kill(); p.WaitForExit(5000); } catch { }
    }

    static void Run(string exe, string args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe), args);
        psi.UseShellExecute = false; psi.CreateNoWindow = true;
        using (Process p = Process.Start(psi)) p.WaitForExit(30000);
    }

    static void Write(string file, string text)
    {
        if (file == "") return;
        try { File.WriteAllText(file, text); } catch { }
    }

    // ---- the setup window (not elevated; it asks Windows for permission only for the install itself)
    public static void ShowWindow()
    {
        Application.EnableVisualStyles();
        Application.Run(BuildWindow());
    }

    public static Form BuildWindow()
    {
        string have = InstalledVersion;
        bool update = have != null || ServiceExists(Name) || ServiceExists("GameWall");

        var f = new Form
        {
            Text = Name + " setup", BackColor = Theme.Back, ForeColor = Theme.Text, FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, StartPosition = FormStartPosition.CenterScreen, ClientSize = new Size(480, 270),
            AutoScaleMode = AutoScaleMode.Dpi, Icon = Theme.WallIcon(32)
        };
        var title = Theme.Lbl(Name, 22, true, Theme.Text); title.Location = new Point(24, 20);
        var tag = Theme.Lbl("GG. Back to work.", 11, false, Theme.Warn); tag.Location = new Point(28, 64);
        var body = Theme.Lbl(update
            ? "Update to version " + Version + (have != null ? " (you have " + have + ")" : "") + ".\nYour games, limits, play time and tokens are kept."
            : "Put a daily limit on the games you can't stop playing.\nInstalls for everyone on this PC. Windows will ask for permission.", 10, false, Theme.Muted);
        body.Location = new Point(26, 102); body.MaximumSize = new Size(430, 0);
        var status = Theme.Lbl("", 9.5f, false, Theme.Muted); status.Location = new Point(26, 176); status.MaximumSize = new Size(430, 0);
        var go = Theme.Btn(update ? "Update" : "Install", 140); go.Location = new Point(212, 220); go.Height = 34; go.Font = Theme.F(10.5f, true);
        go.BackColor = Color.FromArgb(60, 44, 40); go.FlatAppearance.BorderColor = Color.FromArgb(214, 92, 64);
        var cancel = Theme.Btn("Cancel", 100); cancel.Location = new Point(360, 220); cancel.Height = 34;
        cancel.Click += delegate { f.Close(); };
        f.Controls.AddRange(new Control[] { title, tag, body, status, go, cancel });
        f.AcceptButton = go;

        go.Click += delegate
        {
            go.Enabled = cancel.Enabled = false;
            status.ForeColor = Theme.Muted;
            status.Text = update ? "Updating…" : "Installing…";
            string result = Path.Combine(Path.GetTempPath(), "JobfulGamer-setup-" + Guid.NewGuid().ToString("N") + ".txt");
            var t = new Thread(delegate()
            {
                string outcome;
                try
                {
                    var psi = new ProcessStartInfo(Application.ExecutablePath, "--install \"" + result + "\" " + Process.GetCurrentProcess().Id);
                    psi.UseShellExecute = true; psi.Verb = "runas";
                    using (Process p = Process.Start(psi)) p.WaitForExit();
                    outcome = File.Exists(result) ? File.ReadAllText(result) : "FAILED: no answer from the installer";
                    try { File.Delete(result); } catch { }
                }
                catch (Win32Exception e) { outcome = e.NativeErrorCode == 1223 ? "CANCELLED" : "FAILED: " + e.Message; }
                catch (Exception e) { outcome = "FAILED: " + e.Message; }
                f.BeginInvoke((MethodInvoker)delegate
                {
                    if (outcome.Contains("OK "))
                    {
                        // the tray and window run as the person, not as administrator
                        try { Process.Start(new ProcessStartInfo(Exe, "--tray") { UseShellExecute = false }); } catch { }
                        try { Process.Start(new ProcessStartInfo(Exe, "--window") { UseShellExecute = false }); } catch { }
                        f.Close();
                        return;
                    }
                    status.ForeColor = Theme.Bad;
                    status.Text = outcome == "CANCELLED" ? "Windows didn't get permission, so nothing was installed." : outcome.Replace("FAILED: ", "It didn't work: ");
                    go.Enabled = cancel.Enabled = true;
                });
            });
            t.IsBackground = true;
            t.Start();
        };
        return f;
    }
}
