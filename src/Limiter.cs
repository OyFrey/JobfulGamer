// The wall itself: counts play time per app, closes apps at their limit, keeps tokens, answers the window.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

class WallService : ServiceBase
{
    public WallService()
    {
        ServiceName = Setup.Name;
        CanStop = false;              // no Stop button in Windows
        CanPauseAndContinue = false;
    }
    protected override void OnStart(string[] args)
    {
        var t = new Thread(delegate()
        {
            try { new Limiter(AppDomain.CurrentDomain.BaseDirectory, true, Program.ServicePipe).Run(); }
            finally { Environment.Exit(1); }   // Windows restarts the service
        });
        t.IsBackground = true;
        t.Start();
    }
}

class DayRecord { public double Seconds, LimitMinutes, BonusMinutes; }

class AppRun
{
    public bool WasRunning;
    public double LastRemain = double.MaxValue, LastBlockMsg = -999;
    public bool NetBlocked = true;     // an old rule may exist, so it is cleared once
    public string NetPath;
}

class Limiter
{
    const string RegPath = @"SOFTWARE\" + Setup.Name;
    const string IfeoPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
    public const int BonusCost = 5, BonusMinutes = 15, RemoveCost = 50, RemoveFastHours = 24, StreakEvery = 7, StreakBonus = 5;

#if TESTCOPY
    const int SelfCheckEvery = 5;    // seconds
#else
    const int SelfCheckEvery = 30;
#endif

    readonly string dir, pipeName;
    readonly bool service;
    readonly object gate = new object();
    readonly Dictionary<string, DayRecord> days = new Dictionary<string, DayRecord>();   // "day|appId"
    readonly Dictionary<string, AppRun> runs = new Dictionary<string, AppRun>();
    readonly Dictionary<int, string> pidPath = new Dictionary<int, string>();
    readonly Dictionary<string, bool> launchBlocked = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
    readonly TrustedClock clock = new TrustedClock();
    Settings cfg = new Settings();
    int tokens, streak;
    string awardedDay = "", lastKey;
    double now;
    byte[] exeCopy;        // this program, kept in memory so a deleted file can be put back
    double lastRepairMsg = -9999;
    Mutex removing;        // kept here so the lock lasts until the process ends

    public Limiter(string dir, bool service, string pipeName) { this.dir = dir; this.service = service; this.pipeName = pipeName; }

    string PathOf(string f) { return Path.Combine(dir, f); }

    void Log(string s)
    {
        try { File.AppendAllText(PathOf("log.txt"), clock.UtcNow.ToString("u") + "  " + s + "\r\n"); } catch { }
    }

    public void Run()
    {
        LoadConfig();
        LoadDays();
        LoadState();
        if (service) { try { Process.EnterDebugMode(); } catch { } ClearStaleLaunchBlocks(); }
        if (service)
        {
            try { exeCopy = File.ReadAllBytes(Application.ExecutablePath); } catch (Exception e) { Log("no spare copy of the program: " + e.Message); }
            SaveMissingData();
        }
        Log("started, " + cfg.Apps.Count + " app(s) on the wall");
        var server = new Thread(ServePipe);
        server.IsBackground = true;
        server.Start();

        var sw = Stopwatch.StartNew();
        double last = 0, lastSave = 0, lastRemovalCheck = -999, lastSelfCheck = 0;
        while (true)
        {
            bool any;
            lock (gate) any = AnyRunning();
            Thread.Sleep(any ? 1000 : 2000);
            double n = sw.Elapsed.TotalSeconds;
            double gap = Math.Min(n - last, 30);   // a sleeping PC does not burn play time
            last = n;
            try { clock.SyncIfDue(); } catch { }
            lock (gate)
            {
                try
                {
                    now = n;
                    if (n - lastRemovalCheck > 30) { lastRemovalCheck = n; CheckRemovals(); }
                    Tick(gap);
                    if (service && n - lastSelfCheck > SelfCheckEvery) { lastSelfCheck = n; SelfCheck(); }
                    if (AnyRunning() && n - lastSave > 10) { lastSave = n; SaveDays(); }
                }
                catch (Exception e) { Log("error: " + e.Message); }
            }
        }
    }

    bool AnyRunning()
    {
        foreach (AppRun r in runs.Values) if (r.WasRunning) return true;
        return false;
    }

    AppRun RunOf(string id)
    {
        AppRun r;
        if (!runs.TryGetValue(id, out r)) runs[id] = r = new AppRun();
        return r;
    }

    string DayKey()
    {
        DateTime local = TimeZoneInfo.ConvertTimeFromUtc(clock.UtcNow, cfg.Zone);
        return local.AddHours(-cfg.ResetHour).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    bool NoLimitYet(string key) { return cfg.StartDay != "" && string.CompareOrdinal(key, cfg.StartDay) < 0; }

    DayRecord DayOf(string key, AppRule app)
    {
        DayRecord d;
        if (!days.TryGetValue(key + "|" + app.Id, out d))
        {
            days[key + "|" + app.Id] = d = new DayRecord { LimitMinutes = app.LimitMinutes };
            SaveDays();
        }
        return d;
    }

    static double LimitSec(DayRecord d) { return (d.LimitMinutes + d.BonusMinutes) * 60; }

    void Tick(double gap)
    {
        string key = DayKey();
        if (key != lastKey)
        {
            if (lastKey != null) { LoadConfig(); foreach (AppRun r in runs.Values) r.LastRemain = double.MaxValue; }
            lastKey = key;
            Award(key);
        }
        bool free = NoLimitYet(key);

        Process[] procs = Process.GetProcesses();
        var alive = new HashSet<int>();
        try
        {
            foreach (Process p in procs) alive.Add(p.Id);
            foreach (AppRule app in new List<AppRule>(cfg.Apps))
            {
                AppRun run = RunOf(app.Id);
                var game = new List<Process>();
                foreach (Process p in procs)
                    try { if (Matches(app, p)) game.Add(p); } catch { }
                bool running = game.Count > 0;

                if (free)
                {
                    SetLaunchBlock(app, false);
                    ClearNetBlock(app, run);
                    if (running && !run.WasRunning)
                        Notify(app.Name + " found. No limit today. Your daily limit starts after the " + ResetText() + " reset.");
                    run.WasRunning = running;
                    continue;
                }

                DayRecord day = DayOf(key, app);
                if (running && run.WasRunning) day.Seconds += gap;
                double remain = LimitSec(day) - day.Seconds;

                SetLaunchBlock(app, remain <= 0);
                if (remain > 0) ClearNetBlock(app, run);

                if (running && remain <= 0)
                {
                    SaveDays();
                    foreach (Process p in game)
                    {
                        bool closed = false;
                        try { p.Kill(); closed = p.WaitForExit(3000); }
                        catch (Exception e) { Log("close problem: " + e.Message); }
                        if (closed) Log("closed " + app.Name + ", pid " + p.Id);
                        else { Log("COULD NOT CLOSE " + app.Name + " pid " + p.Id + ", cutting its internet"); BlockNet(app, run, p.Id); }
                    }
                    if (now - run.LastBlockMsg > 10)
                    {
                        run.LastBlockMsg = now;
                        Notify("You're done with " + app.Name + " for today. It opens again after " + ResetText() + ".");
                    }
                }
                else if (running)
                {
                    if (!run.WasRunning)
                    {
                        Log(app.Name + " opened, " + Nice(remain) + " left");
                        Notify(app.Name + ": " + Nice(remain) + " left today.");
                        run.LastRemain = remain;
                    }
                    foreach (double w in cfg.Warnings)
                        if (run.LastRemain > w * 60 && remain <= w * 60)
                        {
                            Notify(Nice(w * 60) + " left in " + app.Name + "." + (w <= 10 ? " Don't start another match." : ""));
                            break;
                        }
                    run.LastRemain = remain;
                }
                else if (run.WasRunning) { SaveDays(); Log(app.Name + " closed, used " + Nice(day.Seconds) + " today"); }
                run.WasRunning = running;
            }
        }
        finally { foreach (Process p in procs) p.Dispose(); }
        foreach (int id in new List<int>(pidPath.Keys)) if (!alive.Contains(id)) pidPath.Remove(id);
    }

    static readonly Regex Helper = new Regex("crash|report|unins|setup", RegexOptions.IgnoreCase);

    bool Matches(AppRule app, Process p)
    {
        string name = p.ProcessName;
        foreach (string exe in app.Exes)
            if (string.Equals(Path.GetFileNameWithoutExtension(exe), name, StringComparison.OrdinalIgnoreCase)) return true;
        if (app.NameRx != null && app.NameRx.IsMatch(name)) return true;
        if (app.Folder == "" && app.PathRx == null) return false;
        // the program file was renamed but still sits in the game's folder
        string path;
        if (!pidPath.TryGetValue(p.Id, out path)) pidPath[p.Id] = path = Native.ImagePath(p.Id) ?? "";
        if (path == "" || Helper.IsMatch(Path.GetFileName(path))) return false;
        if (app.Folder != "" && path.StartsWith(app.Folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        return app.PathRx != null && app.PathRx.IsMatch(path);
    }

    string ResetText() { return new DateTime(2000, 1, 1, cfg.ResetHour, 0, 0).ToString("h tt", CultureInfo.InvariantCulture); }

    public static string Nice(double sec)
    {
        int m = (int)Math.Round(sec / 60);
        if (m < 1) return "less than a minute";
        string h = m / 60 == 0 ? "" : (m / 60) + (m / 60 == 1 ? " hour" : " hours");
        string r = m % 60 == 0 ? "" : (m % 60) + (m % 60 == 1 ? " minute" : " minutes");
        return (h + " " + r).Trim();
    }

    // ---- tokens: one for each day the wall didn't have to stop you
    void Award(string today)
    {
        var past = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string k in days.Keys)
        {
            string d = k.Substring(0, k.IndexOf('|'));
            if (string.CompareOrdinal(d, today) < 0 && string.CompareOrdinal(d, awardedDay) > 0) past.Add(d);
        }
        if (past.Count == 0) return;
        foreach (string d in past)
        {
            bool hit = false;
            foreach (KeyValuePair<string, DayRecord> kv in days)
                if (kv.Key.StartsWith(d + "|") && kv.Value.Seconds >= LimitSec(kv.Value) - 5) hit = true;
            if (hit) { streak = 0; Log(d + ": the wall had to stop you, streak reset"); }
            else
            {
                tokens++; streak++;
                if (streak % StreakEvery == 0) tokens += StreakBonus;
                Log(d + ": stayed under the limit, " + tokens + " tokens, " + streak + "-day streak");
            }
            awardedDay = d;
        }
        SaveState();
    }

    // ---- requests from the window, one line each, fields split by |
    string Handle(string req)
    {
        if (req == null) return "error\nempty request";
        string[] f = req.Split('|');
        try
        {
            switch (f[0])
            {
                case "status": return Status();
                case "add": return Add(f[1], f[2], f[3], Settings.Num(f[4]));
                case "limit": return SetLimit(f[1], Settings.Num(f[2]));
                case "bonus": return Bonus(f[1]);
                case "remove": return AskRemove(f[1]);
                case "cancel": return CancelRemove(f[1]);
                case "uninstall": return AskUninstall();
                case "cancel_uninstall": cfg.UninstallAt = ""; SaveConfig(); return "ok\nUninstall cancelled.";
            }
        }
        catch (IndexOutOfRangeException) { return "error\nmissing fields"; }
        catch (FormatException) { return "error\nbad number"; }
        return "error\nunknown request";
    }

    static string Clean(string s) { return s.Replace("|", "/").Replace("\r", " ").Replace("\n", " ").Replace("\"", "'").Trim(); }

    double HoursLeft(string iso)
    {
        DateTime t;
        if (iso == "" || !DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t)) return -1;
        return Math.Max(0, (t - clock.UtcNow).TotalHours);
    }

    string Status()
    {
        string key = lastKey ?? DayKey();
        var b = new StringBuilder("ok\n");
        b.Append("tokens=").Append(tokens).Append('\n');
        b.Append("streak=").Append(streak).Append('\n');
        b.Append("reset=").Append(ResetText()).Append('\n');
        b.Append("bonus_cost=").Append(BonusCost).Append('\n');
        b.Append("bonus_minutes=").Append(BonusMinutes).Append('\n');
        b.Append("remove_cost=").Append(RemoveCost).Append('\n');
        b.Append("remove_fast_hours=").Append(RemoveFastHours).Append('\n');
        b.Append("remove_hours=").Append(cfg.RemoveAfterHours.ToString(CultureInfo.InvariantCulture)).Append('\n');
        b.Append("uninstall_in=").Append(HoursLeft(cfg.UninstallAt).ToString("0.##", CultureInfo.InvariantCulture)).Append('\n');
        b.Append("free_until=").Append(NoLimitYet(key) ? cfg.StartDay : "").Append('\n');
        foreach (AppRule a in cfg.Apps)
        {
            DayRecord d;
            if (!days.TryGetValue(key + "|" + a.Id, out d)) d = new DayRecord { LimitMinutes = a.LimitMinutes };
            b.Append("app|").Append(a.Id).Append('|').Append(Clean(a.Name))
             .Append('|').Append(d.Seconds.ToString("0", CultureInfo.InvariantCulture))
             .Append('|').Append(d.LimitMinutes.ToString(CultureInfo.InvariantCulture))
             .Append('|').Append(d.BonusMinutes.ToString(CultureInfo.InvariantCulture))
             .Append('|').Append(a.LimitMinutes.ToString(CultureInfo.InvariantCulture))
             .Append('|').Append(HoursLeft(a.RemoveAt).ToString("0.##", CultureInfo.InvariantCulture))
             .Append('|').Append(RunOf(a.Id).WasRunning ? 1 : 0)
             .Append('|').Append(string.Join(";", a.Exes.ToArray()))
             .Append('|').Append(a.Folder).Append('\n');
        }
        return b.ToString();
    }

    string Add(string name, string exes, string folder, double minutes)
    {
        name = Clean(name);
        if (name == "") return "error\nGive the app a name.";
        if (minutes < 0 || minutes > 1440) return "error\nThe limit must be between 0 and 1440 minutes.";
        var list = new List<string>();
        foreach (string e in exes.Split(';'))
        {
            string x = e.Trim();
            if (x == "") continue;
            string problem = Settings.ExeProblem(x);
            if (problem != null) return "error\n" + problem;
            foreach (AppRule a in cfg.Apps)
                foreach (string y in a.Exes)
                    if (string.Equals(x, y, StringComparison.OrdinalIgnoreCase)) return "error\n" + x + " is already on the wall as " + a.Name + ".";
            list.Add(x);
        }
        if (list.Count == 0) return "error\nPick the app's program file.";
        folder = folder.Trim();
        if (folder != "" && !Settings.FolderAllowed(folder)) return "error\nThat folder holds more than one game's files, so it can't be used.";
        var app = new AppRule { Id = cfg.NewId(name), Name = name, Exes = list, Folder = folder, LimitMinutes = minutes };
        cfg.Apps.Add(app);
        SaveConfig();
        Log("added " + name + " (" + string.Join(";", list.ToArray()) + "), " + minutes + " min a day");
        return "ok\n" + name + " is on the wall: " + Nice(minutes * 60) + " a day, starting now.";
    }

    string SetLimit(string id, double minutes)
    {
        AppRule a = cfg.Find(id);
        if (a == null) return "error\nNo such app.";
        if (minutes < 0 || minutes > 1440) return "error\nThe limit must be between 0 and 1440 minutes.";
        string key = lastKey ?? DayKey();
        DayRecord d = DayOf(key, a);   // today's limit is fixed before the setting changes, so a raise can't count today
        a.LimitMinutes = minutes;
        SaveConfig();
        if (minutes < d.LimitMinutes)
        {
            d.LimitMinutes = minutes;
            SaveDays();
            Log(a.Name + " limit lowered to " + minutes + " min, from now");
            return "ok\nDone. " + a.Name + " is limited to " + Nice(minutes * 60) + " starting now.";
        }
        Log(a.Name + " limit set to " + minutes + " min, from the next reset");
        return "ok\nSaved. A higher limit starts after the " + ResetText() + " reset, not today.";
    }

    string Bonus(string id)
    {
        AppRule a = cfg.Find(id);
        if (a == null) return "error\nNo such app.";
        if (NoLimitYet(lastKey ?? DayKey())) return "error\nThere's no limit today, so there's nothing to extend.";
        DayRecord d = DayOf(lastKey ?? DayKey(), a);
        if (d.BonusMinutes > 0) return "error\nYou already used the bonus for " + a.Name + " today.";
        if (tokens < BonusCost) return "error\nYou need " + BonusCost + " tokens and have " + tokens + ".";
        tokens -= BonusCost;
        d.BonusMinutes = BonusMinutes;
        SaveState(); SaveDays();
        Log("bonus " + BonusMinutes + " min for " + a.Name + ", " + tokens + " tokens left");
        return "ok\n+" + BonusMinutes + " minutes of " + a.Name + " today. " + tokens + " tokens left.";
    }

    string AskRemove(string id)
    {
        AppRule a = cfg.Find(id);
        if (a == null) return "error\nNo such app.";
        if (a.RemoveAt != "") return "error\n" + a.Name + " is already leaving the wall.";
        double hours = cfg.RemoveAfterHours;
        string how = "";
        if (tokens >= RemoveCost) { tokens -= RemoveCost; hours = RemoveFastHours; SaveState(); how = " You spent " + RemoveCost + " tokens."; }
        a.RemoveAt = clock.UtcNow.AddHours(hours).ToString("s", CultureInfo.InvariantCulture) + "Z";
        SaveConfig();
        Log("removal of " + a.Name + " asked for, in " + hours + " h");
        return "ok\n" + a.Name + " leaves the wall in " + hours + " hours." + how + " Until then the limit still counts.";
    }

    string CancelRemove(string id)
    {
        AppRule a = cfg.Find(id);
        if (a == null) return "error\nNo such app.";
        a.RemoveAt = "";
        SaveConfig();
        Log("removal of " + a.Name + " cancelled");
        return "ok\n" + a.Name + " stays on the wall.";
    }

    string AskUninstall()
    {
        if (cfg.UninstallAt != "") return "error\nJobfulGamer is already set to remove itself.";
        cfg.UninstallAt = clock.UtcNow.AddHours(cfg.RemoveAfterHours).ToString("s", CultureInfo.InvariantCulture) + "Z";
        SaveConfig();
        Log("uninstall asked for");
        return "ok\nJobfulGamer removes itself from this PC in " + cfg.RemoveAfterHours + " hours. Until then every limit still counts.";
    }

    void CheckRemovals()
    {
        if (!clock.Synced) return;   // only trust internet time for this
        foreach (AppRule a in new List<AppRule>(cfg.Apps))
            if (a.RemoveAt != "" && HoursLeft(a.RemoveAt) == 0)
            {
                SetLaunchBlock(a, false);
                ClearNetBlock(a, RunOf(a.Id));
                foreach (string exe in a.Exes) launchBlocked.Remove(exe);
                cfg.Apps.Remove(a);
                runs.Remove(a.Id);
                SaveConfig();
                Log("removed " + a.Name + " from the wall");
                Notify(a.Name + " is off the wall, as you asked.");
            }
        if (cfg.UninstallAt != "" && HoursLeft(cfg.UninstallAt) == 0) Uninstall();
    }

    void Uninstall()
    {
        Log("removing JobfulGamer");
        if (!service) Environment.Exit(0);
        // held until this process ends, and the guard task goes first, so the self-repair can't undo the removal
        removing = Repair.Lock(0);
        if (removing == null) { Log("setup or a repair is running, removing in a moment"); return; }
        RunHidden("schtasks.exe", "/delete /tn " + Setup.GuardTask + " /f");
        foreach (AppRule a in cfg.Apps)
        {
            try { foreach (string exe in a.Exes) launchBlocked.Remove(exe); SetLaunchBlock(a, false); } catch { }
            RunHidden("netsh.exe", "advfirewall firewall delete rule name=" + Setup.Name + "-" + a.Id);
        }
        foreach (Process p in Process.GetProcessesByName(Setup.Name))
            using (p) if (p.Id != Process.GetCurrentProcess().Id) try { p.Kill(); } catch { }
        Notify("JobfulGamer has been removed from this PC, as you asked.");   // after the loop above, which would close it
        RunHidden("sc.exe", "delete " + Setup.Name);
        try { Registry.LocalMachine.DeleteSubKeyTree(RegPath, false); } catch { }
        try { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true)) if (k != null) k.DeleteValue(Setup.Name, false); } catch { }
        try { Registry.LocalMachine.DeleteSubKeyTree(Setup.UninstallKey, false); } catch { }
        var psi = new ProcessStartInfo("cmd.exe", "/c ping -n 20 127.0.0.1 >nul & rmdir /s /q \"" + dir.TrimEnd('\\') + "\"");
        psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.WorkingDirectory = Environment.SystemDirectory;
        Process.Start(psi);
        Environment.Exit(0);
    }

    // ---- self-repair: only the 72-hour removal takes JobfulGamer off the PC (see Repair.cs)
    void SelfCheck()
    {
        Mutex m = Repair.Lock(0);
        if (m == null) return;   // setup is running
        try
        {
            List<string> done = Repair.FixAround(exeCopy);
            if (SaveMissingData()) done.Add("saved data");
            string damage = Repair.ServiceDamage();
            if (done.Count > 0) Log("self-repair: put back " + string.Join(", ", done.ToArray()));
            if (damage != null) Log("self-repair: " + damage + ", creating it again");
            if (done.Count == 0 && damage == null) return;
            if (now - lastRepairMsg > 600)
            {
                lastRepairMsg = now;
                Notify("Something tried to remove JobfulGamer, so it repaired itself. To really remove it, use Installed apps in Windows Settings.");
            }
            if (damage == null) return;
            // Windows can't undo a deletion while the service runs, so a helper recreates it as soon as this process ends
            SaveDays(); SaveState();
            Process.Start(new ProcessStartInfo(Setup.Exe, "--guard " + Process.GetCurrentProcess().Id) { UseShellExecute = false, CreateNoWindow = true }).Dispose();
        }
        finally { Repair.Unlock(m); }
        Environment.Exit(1);
    }

    bool SaveMissingData()
    {
        bool missing = false;
        if (!File.Exists(PathOf("config.txt")) || RegGet("Config") == "") { missing = true; SaveConfig(); }
        if (!File.Exists(PathOf("played.txt"))) { missing = true; SaveDays(); }
        if (!File.Exists(PathOf("state.txt")) || RegGet("State") == "") { missing = true; SaveState(); }
        return missing;
    }

    // ---- the pipe the window talks through
    void ServePipe()
    {
        while (true)
        {
            try
            {
                NamedPipeServerStream s;
                if (service)
                {
                    var sec = new PipeSecurity();
                    sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
                    sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
                    s = new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.None, 4096, 4096, sec);
                }
                else s = new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances);
                s.WaitForConnection();
                ThreadPool.QueueUserWorkItem(delegate { Answer(s); });
            }
            catch (Exception e) { Log("pipe problem: " + e.Message); Thread.Sleep(1000); }
        }
    }

    void Answer(NamedPipeServerStream s)
    {
        using (s)
            try
            {
                var r = new StreamReader(s, new UTF8Encoding(false));
                string req = r.ReadLine();
                string resp;
                lock (gate) resp = Handle(req);
                byte[] bytes = new UTF8Encoding(false).GetBytes(resp.TrimEnd('\n') + "\n.\n");
                s.Write(bytes, 0, bytes.Length);
                s.Flush();
                s.WaitForPipeDrain();
            }
            catch (Exception e) { Log("pipe answer problem: " + e.Message); }
    }

    // ---- backups: Windows refuses to start the app, or its internet is cut if it will not close
    void SetLaunchBlock(AppRule app, bool on)
    {
        if (!service) return;
        foreach (string exe in app.Exes)
        {
            bool cur;
            if (launchBlocked.TryGetValue(exe, out cur) && cur == on)
            {
                if (!on) continue;
                // put the block back if something removed it
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(IfeoPath + "\\" + exe))
                    if (k != null && IsOurs(k.GetValue("Debugger") as string)) continue;
                Log("the block on " + exe + " was removed, putting it back");
            }
            if (on)
                using (RegistryKey k = Registry.LocalMachine.CreateSubKey(IfeoPath + "\\" + exe))
                    k.SetValue("Debugger", "\"" + Application.ExecutablePath + "\" --blocked");
            else
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(IfeoPath + "\\" + exe, true))
                    if (k != null && IsOurs(k.GetValue("Debugger") as string)) k.DeleteValue("Debugger", false);
            launchBlocked[exe] = on;
            Log(on ? "opening " + exe + " is blocked" : "opening " + exe + " is allowed");
        }
    }

    // GameWall.exe was the name before JobfulGamer; its leftovers count as ours
    static bool IsOurs(string debugger)
    {
        return debugger != null && debugger.Contains("--blocked")
            && (debugger.IndexOf("\\" + Setup.Name + ".exe", StringComparison.OrdinalIgnoreCase) >= 0 || debugger.IndexOf("GameWall.exe", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    // After a crash or a removed app, a block may be left behind; clear every one of ours once at start.
    void ClearStaleLaunchBlocks()
    {
        try
        {
            using (RegistryKey root = Registry.LocalMachine.OpenSubKey(IfeoPath, true))
                foreach (string name in root.GetSubKeyNames())
                    using (RegistryKey k = root.OpenSubKey(name, true))
                        if (k != null && IsOurs(k.GetValue("Debugger") as string)) k.DeleteValue("Debugger", false);
        }
        catch (Exception e) { Log("could not clear old blocks: " + e.Message); }
    }

    void BlockNet(AppRule app, AppRun run, int pid)
    {
        if (!service) return;
        string path = Native.ImagePath(pid);
        if (path == null) { Log("could not find the file of " + app.Name); return; }
        if (run.NetBlocked && run.NetPath == path) return;
        foreach (string way in new[] { "out", "in" })
            RunHidden("netsh.exe", "advfirewall firewall add rule name=" + Setup.Name + "-" + app.Id + " dir=" + way + " action=block enable=yes program=\"" + path + "\"");
        run.NetBlocked = true; run.NetPath = path;
        Log("internet cut for " + path);
    }

    void ClearNetBlock(AppRule app, AppRun run)
    {
        if (!service || !run.NetBlocked) return;
        RunHidden("netsh.exe", "advfirewall firewall delete rule name=" + Setup.Name + "-" + app.Id);
        run.NetBlocked = false; run.NetPath = null;
    }

    // ---- saving. Several copies are kept; the strictest one counts.
    void LoadConfig()
    {
        try
        {
            string text;
            try { text = File.ReadAllText(PathOf("config.txt")); }
            catch (FileNotFoundException)
            {
                // deleted while the wall runs: what is in memory counts. Deleted before it started: the copy in the registry does.
                text = lastKey == null ? RegGet("Config") : "";
                if (text == "") return;
            }
            cfg = Settings.Parse(text.Split('\n'));
            RegSet("Config", text);
        }
        catch (Exception e) { Log("config problem, keeping previous settings: " + e.Message); }
    }

    void SaveConfig()
    {
        string text = cfg.ToText();
        try { File.WriteAllText(PathOf("config.txt"), text); }
        catch (Exception e) { Log("config save problem: " + e.Message); }
        RegSet("Config", text);
    }

    string RegGet(string name)
    {
        if (!service) return "";
        try { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(RegPath)) return k == null ? "" : (string)k.GetValue(name, ""); }
        catch { return ""; }
    }

    void RegSet(string name, string value)
    {
        if (!service) return;
        try { using (RegistryKey k = Registry.LocalMachine.CreateSubKey(RegPath)) k.SetValue(name, value); } catch { }
    }

    void SaveCopies(string file, string reg, string text)
    {
        try { File.WriteAllText(PathOf(file + ".txt"), text); File.Copy(PathOf(file + ".txt"), PathOf(file + ".bak"), true); }
        catch (Exception e) { Log("save problem: " + e.Message); }
        RegSet(reg, text);
    }

    IEnumerable<string> Copies(string file, string reg)
    {
        foreach (string f in new[] { file + ".txt", file + ".bak" })
        {
            string t = null;
            try { t = File.ReadAllText(PathOf(f)); } catch { }
            if (t != null) yield return t;
        }
        string r = RegGet(reg);
        if (r != "") yield return r;
    }

    // line: day appId seconds limitMinutes bonusMinutes
    void LoadDays()
    {
        foreach (string text in Copies("played", "Played"))
            foreach (string line in text.Split('\n'))
            {
                string[] p = line.Trim().Split(' ');
                if (p.Length < 3) continue;
                string app = p.Length == 3 ? "bloodstrike" : p[1];   // the first version only had Blood Strike
                int at = p.Length == 3 ? 1 : 2;
                double s, l, bonus = 0;
                if (!double.TryParse(p[at], NumberStyles.Float, CultureInfo.InvariantCulture, out s)
                    || !double.TryParse(p[at + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out l)) continue;
                if (p.Length >= 5) double.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out bonus);
                DayRecord d;
                string key = p[0] + "|" + app;
                if (!days.TryGetValue(key, out d)) days[key] = new DayRecord { Seconds = s, LimitMinutes = l, BonusMinutes = bonus };
                else { d.Seconds = Math.Max(d.Seconds, s); d.LimitMinutes = Math.Min(d.LimitMinutes, l); d.BonusMinutes = Math.Min(d.BonusMinutes, bonus); }
            }
    }

    void SaveDays()
    {
        var keys = new List<string>(days.Keys);
        keys.Sort(StringComparer.Ordinal);
        var sb = new StringBuilder();
        foreach (string k in keys)
        {
            DayRecord d = days[k];
            sb.Append(k.Replace('|', ' ')).Append(' ').Append(d.Seconds.ToString("0", CultureInfo.InvariantCulture))
              .Append(' ').Append(d.LimitMinutes.ToString(CultureInfo.InvariantCulture))
              .Append(' ').Append(d.BonusMinutes.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }
        SaveCopies("played", "Played", sb.ToString());
    }

    void LoadState()
    {
        bool first = true;
        foreach (string text in Copies("state", "State"))
        {
            int t = 0, s = 0; string a = "";
            foreach (string line in text.Split('\n'))
            {
                string[] kv = line.Trim().Split('=');
                if (kv.Length != 2) continue;
                if (kv[0] == "tokens") int.TryParse(kv[1], out t);
                else if (kv[0] == "streak") int.TryParse(kv[1], out s);
                else if (kv[0] == "awarded") a = kv[1];
            }
            if (first) { tokens = t; streak = s; awardedDay = a; first = false; }
            else { tokens = Math.Min(tokens, t); streak = Math.Min(streak, s); if (string.CompareOrdinal(a, awardedDay) > 0) awardedDay = a; }
        }
    }

    void SaveState()
    {
        SaveCopies("state", "State", "tokens=" + tokens + "\r\nstreak=" + streak + "\r\nawarded=" + awardedDay + "\r\n");
    }

    static void RunHidden(string exe, string a)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe), a);
        psi.UseShellExecute = false; psi.CreateNoWindow = true;
        using (Process p = Process.Start(psi)) p.WaitForExit(15000);
    }

    void Notify(string text)
    {
        Log("message: " + text);
        if (!service && Environment.GetEnvironmentVariable("JOBFULGAMER_QUIET") == "1") return;   // tests
#if TESTCOPY
        if (service) return;
#endif
        text = text.Replace("\"", "'");
        try
        {
            string exe = Application.ExecutablePath;
            if (service) Native.StartOnScreen("\"" + exe + "\" --notify \"" + text + "\"");
            else Process.Start(new ProcessStartInfo(exe, "--notify \"" + text + "\"") { UseShellExecute = false });
        }
        catch (Exception e) { Log("message problem: " + e.Message); }
    }
}
