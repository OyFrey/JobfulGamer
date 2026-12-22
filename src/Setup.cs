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
#if TESTCOPY
    public const string Name = "JobfulGamerTest";   // build.cmd test: a second copy that shares nothing with the real one
#else
    public const string Name = "JobfulGamer";
#endif
    public const string GuardTask = Name + "Guard";
    public const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + Name;
    public const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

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

    public static bool ServiceExists(string name)
    {
        foreach (ServiceController s in ServiceController.GetServices())
            using (s) if (string.Equals(s.ServiceName, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static bool ServiceRunning()
    {
        try { using (var sc = new ServiceController(Name)) return sc.Status == ServiceControllerStatus.Running; }
        catch (InvalidOperationException) { return false; }
    }

    public static string InstalledVersion
    {
        get
        {
            try { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(UninstallKey)) return k == null ? null : k.GetValue("DisplayVersion") as string; }
            catch { return null; }
        }
    }

    // ---- what Windows has to know about. Setup writes these, and the self-repair writes them again if they disappear.
    public static void RegisterService()
    {
        if (!ServiceExists(Name))
            Run("sc.exe", "create " + Name + " binPath= \"\\\"" + Exe + "\\\"\" start= auto DisplayName= " + Name);
        Run("sc.exe", "description " + Name + " \"Keeps the games you chose to their daily time limit.\"");
        Run("sc.exe", "config " + Name + " start= auto");
        // if it is killed, Windows starts it again after one second, every time
        Run("sc.exe", "failure " + Name + " reset= 0 actions= restart/1000/restart/1000/restart/1000");
        Run("sc.exe", "failureflag " + Name + " 1");
    }

    // second layer: every minute, bring the service back if it was stopped, disabled or deleted
    public static void RegisterGuard()
    {
        Run("schtasks.exe", "/create /f /tn " + GuardTask + " /sc minute /mo 1 /ru SYSTEM /rl HIGHEST /tr \"\\\"" + Exe + "\\\" --guard\"");
        Run("schtasks.exe", "/change /tn " + GuardTask + " /enable");
    }

    public static void RegisterTray()
    {
        using (RegistryKey k = Registry.LocalMachine.CreateSubKey(RunKey)) k.SetValue(Name, "\"" + Exe + "\" --tray");
    }

    public static void RegisterApp()
    {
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
    }

    // ---- the elevated part
    public static int Install(string resultFile, string parentPid)
    {
        var log = new System.Text.StringBuilder();
        Mutex only = null;
        try
        {
            only = Repair.Lock(60000);
            if (only == null) throw new InvalidOperationException("JobfulGamer is busy repairing or removing itself. Try again in a minute.");
            int parent = 0;
            int.TryParse(parentPid, out parent);
            Directory.CreateDirectory(Dir);

            // stop the running copy so its file can be replaced; disabled first so Windows doesn't restart it
            if (ServiceExists(Name))
            {
                Run("schtasks.exe", "/change /tn " + GuardTask + " /disable");
                Run("sc.exe", "config " + Name + " start= disabled");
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
            if (!File.Exists(config))
            {
                string copy = null;   // after a forced removal, the copy in the registry still has the apps and limits
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\" + Name)) if (k != null) copy = k.GetValue("Config") as string;
                File.WriteAllText(config, string.IsNullOrEmpty(copy) ? new Settings().ToText() : copy);
            }

            RegisterTray();
            RegisterApp();
            for (int i = 0; !Repair.RestoreService(); i++)
            {
                if (i == 20) throw new InvalidOperationException("Windows hasn't finished removing the old copy. Restart the PC and run this again.");
                Thread.Sleep(1000);
            }
            RegisterGuard();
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
        finally { if (only != null) Repair.Unlock(only); }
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

    // only the wall itself (and any other helper); the tray and window belong to the person's own session
    public static void KillService()
    {
        int me = Process.GetCurrentProcess().Id;
        foreach (Process p in Process.GetProcessesByName(Name))
            using (p)
                if (p.Id != me && p.SessionId == 0)
                    try { p.Kill(); p.WaitForExit(5000); } catch { }
    }

    public static void Run(string exe, string args)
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
