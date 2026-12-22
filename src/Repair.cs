// Self-repair: if something other than the normal 72-hour removal takes JobfulGamer apart, it puts itself back.
// Forced uninstallers delete the service, the program file, the data and the entry in Windows' app list.
// The normal removal (Limiter.Uninstall) holds the same lock and removes the guard task first, so this never works against it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using System.Threading;
using Microsoft.Win32;

static class Repair
{
    const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\" + Setup.Name;
    const string SessionKey = @"SYSTEM\CurrentControlSet\Control\Session Manager";
    const string PendingValue = "PendingFileRenameOperations";

    // ---- one at a time: installing, removing and repairing never overlap
    public static Mutex Lock(int waitMs)
    {
        var m = new Mutex(false, @"Global\" + Setup.Name + "Setup");
        try { if (m.WaitOne(waitMs)) return m; }
        catch (AbandonedMutexException) { return m; }   // the one before us ended without letting go; it's ours now
        m.Dispose();
        return null;
    }

    public static void Unlock(Mutex m) { m.ReleaseMutex(); m.Dispose(); }

    // null when the service is fine; otherwise what is wrong. Only recreating the service fixes these.
    public static string ServiceDamage()
    {
        using (RegistryKey k = Registry.LocalMachine.OpenSubKey(ServiceKey))
        {
            if (k == null) return "its Windows service was deleted";
            if (Convert.ToInt32(k.GetValue("DeleteFlag", 0)) != 0) return "its Windows service was marked for deletion";
            return null;
        }
    }

    // ---- what the running wall can fix by itself. Returns what it fixed.
    public static List<string> FixAround(byte[] exe)
    {
        var done = new List<string>();
        Try(done, "program file", delegate
        {
            if (exe == null || File.Exists(Setup.Exe)) return false;
            Directory.CreateDirectory(Setup.Dir);
            File.WriteAllBytes(Setup.Exe, exe);
            return true;
        });
        Try(done, "deletion at the next restart", KeepFilesAtRestart);
        Try(done, "entry in Windows' app list", delegate
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Setup.UninstallKey))
                if (k != null && k.GetValue("UninstallString") != null) return false;
            Setup.RegisterApp();
            return true;
        });
        Try(done, "tray icon at sign-in", delegate
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Setup.RunKey))
                if (k != null && k.GetValue(Setup.Name) != null) return false;
            Setup.RegisterTray();
            return true;
        });
        Try(done, "guard task", delegate
        {
            string file = Path.Combine(Environment.SystemDirectory, @"Tasks\" + Setup.GuardTask);
            if (File.Exists(file) && File.ReadAllText(file).IndexOf("<Enabled>false</Enabled>", StringComparison.OrdinalIgnoreCase) < 0) return false;
            Setup.RegisterGuard();
            return true;
        });
        Try(done, "service start setting", delegate
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(ServiceKey))
                if (k == null || Convert.ToInt32(k.GetValue("DeleteFlag", 0)) != 0 || Convert.ToInt32(k.GetValue("Start", 2)) == 2) return false;
            Setup.Run("sc.exe", "config " + Setup.Name + " start= auto");
            return true;
        });
        return done;
    }

    static void Try(List<string> done, string what, Func<bool> fix)
    {
        try { if (fix()) done.Add(what); }
        catch (Exception e) { done.Add(what + " (failed: " + e.Message + ")"); }
    }

    // ---- files that are in use get queued by uninstallers, and Windows deletes them at the next restart
    static bool KeepFilesAtRestart()
    {
        using (RegistryKey k = Registry.LocalMachine.OpenSubKey(SessionKey, true))
        {
            if (k == null || Array.IndexOf(k.GetValueNames(), PendingValue) < 0 || k.GetValueKind(PendingValue) != RegistryValueKind.MultiString) return false;
            string[] left = WithoutOurs((string[])k.GetValue(PendingValue), Setup.Dir);
            if (left == null) return false;
            if (left.Length == 0) k.DeleteValue(PendingValue, false);
            else k.SetValue(PendingValue, left, RegistryValueKind.MultiString);
            return true;
        }
    }

    // The queue is pairs: a file, then its new name, or "" to delete it. Other programs' pairs stay exactly as they are.
    // Returns null when there is nothing to take out.
    public static string[] WithoutOurs(string[] queue, string dir)
    {
        if (queue.Length % 2 != 0) return null;   // not the shape we know, so hands off
        var keep = new List<string>();
        foreach (string f in new[] { "", @"\" + Setup.Name + ".exe", @"\config.txt", @"\played.txt", @"\played.bak", @"\state.txt", @"\state.bak" })
            keep.Add(dir.TrimEnd('\\') + f);
        var left = new List<string>();
        for (int i = 0; i < queue.Length; i += 2)
        {
            int at = queue[i].IndexOf(@"\??\", StringComparison.Ordinal);
            string file = at < 0 ? queue[i] : queue[i].Substring(at + 4);
            if (keep.Exists(delegate(string f) { return string.Equals(f, file, StringComparison.OrdinalIgnoreCase); })) continue;
            left.Add(queue[i]); left.Add(queue[i + 1]);
        }
        return left.Count == queue.Length ? null : left.ToArray();
    }

    // ---- --guard: every minute from the guard task, or right away from a wall whose service has to be recreated (waitFor = its process)
    public static int Guard(int waitFor)
    {
        if (!Setup.RunningInstalled) return 1;
        if (waitFor == 0 && Setup.ServiceRunning()) return 0;   // a running wall looks after itself
        if (waitFor != 0)
            try { using (Process p = Process.GetProcessById(waitFor)) p.WaitForExit(30000); } catch (ArgumentException) { }

        Mutex m = Lock(waitFor == 0 ? 0 : 60000);
        if (m == null) return 0;   // being installed, removed or repaired right now
        try
        {
            // Windows finishes deleting the old service only when every program has let go of it
            for (int i = 0; ; i++)
            {
                if (RestoreService()) return 0;
                if (i == (waitFor == 0 ? 5 : 40)) return 1;   // the guard task tries again in a minute
                Thread.Sleep(1000);
            }
        }
        finally { Unlock(m); }
    }

    // Gets the service registered and started, whatever state it was left in. False: not possible yet.
    public static bool RestoreService()
    {
        try
        {
            if (Setup.ServiceExists(Setup.Name) && ServiceDamage() != null)
            {
                Setup.Run("sc.exe", "delete " + Setup.Name);   // finish the half-done deletion, then start clean
                Setup.KillService();
                Thread.Sleep(300);
                if (Setup.ServiceExists(Setup.Name)) return false;
            }
            Setup.RegisterService();
            using (var sc = new ServiceController(Setup.Name))
            {
                if (sc.Status == ServiceControllerStatus.Stopped) sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
            }
            return ServiceDamage() == null;
        }
        catch (InvalidOperationException) { return false; }
        catch (System.ServiceProcess.TimeoutException) { return false; }
    }
}
