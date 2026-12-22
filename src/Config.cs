// Settings file (config.txt). The service owns it; the window changes it through the service.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

class AppRule
{
    public string Id = "", Name = "", Folder = "", RemoveAt = "";
    public List<string> Exes = new List<string>();
    public string NameRxText = "", PathRxText = "";   // advanced: regex rules, for games whose files change names
    public Regex NameRx, PathRx;
    public double LimitMinutes = 60;
}

class Settings
{
    public int ResetHour = 6;
    public string ZoneId = "";
    public List<double> Warnings = new List<double> { 30, 10, 5, 1 };
    public double RemoveAfterHours = 72;
    public string StartDay = "";
    public string UninstallAt = "";
    public List<AppRule> Apps = new List<AppRule>();

    public TimeZoneInfo Zone
    {
        get { return ZoneId == "" ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(ZoneId); }
    }

    public AppRule Find(string id)
    {
        foreach (AppRule a in Apps) if (a.Id == id) return a;
        return null;
    }

    public static Settings Load(string file) { return Parse(File.ReadAllLines(file)); }

    public static Settings Parse(string[] lines)
    {
        var s = new Settings();
        AppRule cur = null;
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line == "" || line.StartsWith("#")) continue;
            if (line.StartsWith("[app ") && line.EndsWith("]"))
            {
                cur = new AppRule { Id = line.Substring(5, line.Length - 6).Trim() };
                s.Apps.Add(cur);
                continue;
            }
            int i = line.IndexOf('=');
            if (i < 0) continue;
            string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1).Trim();
            if (cur == null)
            {
                if (k == "reset_hour") s.ResetHour = (int)Num(v);
                else if (k == "time_zone") s.ZoneId = v;
                else if (k == "remove_after_hours") s.RemoveAfterHours = Num(v);
                else if (k == "start_day") s.StartDay = v;
                else if (k == "uninstall_at") s.UninstallAt = v;
                else if (k == "warn_minutes")
                {
                    s.Warnings = new List<double>();
                    foreach (string w in v.Split(',')) if (w.Trim() != "") s.Warnings.Add(Num(w));
                    s.Warnings.Sort();
                }
            }
            else
            {
                if (k == "name") cur.Name = v;
                else if (k == "exe") { foreach (string e in v.Split(';')) if (e.Trim() != "") cur.Exes.Add(e.Trim()); }
                else if (k == "folder") cur.Folder = v;
                else if (k == "match_name") cur.NameRxText = v;
                else if (k == "match_path") cur.PathRxText = v;
                else if (k == "limit_minutes") cur.LimitMinutes = Num(v);
                else if (k == "remove_at") cur.RemoveAt = v;
            }
        }
        foreach (AppRule a in s.Apps)
        {
            if (a.Name == "") a.Name = a.Id;
            if (a.NameRxText != "") a.NameRx = new Regex(a.NameRxText, RegexOptions.IgnoreCase);
            if (a.PathRxText != "") a.PathRx = new Regex(a.PathRxText, RegexOptions.IgnoreCase);
        }
        if (s.ZoneId != "") TimeZoneInfo.FindSystemTimeZoneById(s.ZoneId);   // fail now, not later
        return s;
    }

    public string ToText()
    {
        var b = new StringBuilder();
        b.Append("# JobfulGamer settings. Change them from the JobfulGamer window.\r\n");
        b.Append("# Hand edits are read at the daily reset. A higher limit only counts from the next day.\r\n");
        b.Append("reset_hour=").Append(ResetHour).Append("\r\n");
        if (ZoneId != "") b.Append("time_zone=").Append(ZoneId).Append("\r\n");
        var w = new List<string>();
        foreach (double d in Warnings) w.Add(d.ToString(CultureInfo.InvariantCulture));
        w.Reverse();
        b.Append("warn_minutes=").Append(string.Join(",", w.ToArray())).Append("\r\n");
        b.Append("remove_after_hours=").Append(RemoveAfterHours.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        if (StartDay != "") b.Append("start_day=").Append(StartDay).Append("\r\n");
        if (UninstallAt != "") b.Append("uninstall_at=").Append(UninstallAt).Append("\r\n");
        foreach (AppRule a in Apps)
        {
            b.Append("\r\n[app ").Append(a.Id).Append("]\r\n");
            b.Append("name=").Append(a.Name).Append("\r\n");
            if (a.Exes.Count > 0) b.Append("exe=").Append(string.Join(";", a.Exes.ToArray())).Append("\r\n");
            if (a.Folder != "") b.Append("folder=").Append(a.Folder).Append("\r\n");
            if (a.NameRxText != "") b.Append("match_name=").Append(a.NameRxText).Append("\r\n");
            if (a.PathRxText != "") b.Append("match_path=").Append(a.PathRxText).Append("\r\n");
            b.Append("limit_minutes=").Append(a.LimitMinutes.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            if (a.RemoveAt != "") b.Append("remove_at=").Append(a.RemoveAt).Append("\r\n");
        }
        return b.ToString();
    }

    public static double Num(string s) { return double.Parse(s.Trim(), CultureInfo.InvariantCulture); }

    // ---- what may be put behind the wall

    static readonly HashSet<string> Protected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "jobfulgamer.exe", "gamewall.exe", "explorer.exe", "svchost.exe", "csrss.exe", "winlogon.exe", "lsass.exe", "services.exe",
        "smss.exe", "wininit.exe", "dwm.exe", "conhost.exe", "runtimebroker.exe", "sihost.exe", "ctfmon.exe",
        "fontdrvhost.exe", "spoolsv.exe", "msmpeng.exe", "taskmgr.exe", "logonui.exe", "userinit.exe",
        "searchhost.exe", "startmenuexperiencehost.exe", "shellexperiencehost.exe", "applicationframehost.exe",
        "textinputhost.exe", "systemsettings.exe", "securityhealthsystray.exe", "cmd.exe", "powershell.exe",
    };

    // null when fine, otherwise the reason
    public static string ExeProblem(string exe)
    {
        if (!Regex.IsMatch(exe, @"^[^\\/:*?""<>|;]+\.exe$", RegexOptions.IgnoreCase)) return "\"" + exe + "\" is not a program file name.";
        if (Protected.Contains(exe)) return exe + " is part of Windows or JobfulGamer and can't be walled.";
        return null;
    }

    // Catching renamed copies by folder is only safe in a folder that belongs to the game alone.
    public static bool FolderAllowed(string dir)
    {
        if (string.IsNullOrEmpty(dir)) return false;
        dir = dir.TrimEnd('\\');
        if (dir.Length <= 3) return false;
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        if (dir.StartsWith(win, StringComparison.OrdinalIgnoreCase)) return false;
        foreach (string pf in new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
                                      Environment.GetEnvironmentVariable("ProgramW6432"), Environment.GetEnvironmentVariable("ProgramData") })
            if (pf != null && string.Equals(dir, pf.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return false;
        if (Regex.IsMatch(dir, @"^[A-Z]:\\Users(\\[^\\]+(\\(Desktop|Downloads|Documents|AppData(\\(Local|Roaming|LocalLow)(\\Programs|\\Temp)?)?))?)?$", RegexOptions.IgnoreCase)) return false;
        if (Regex.IsMatch(dir, @"\\(steamapps\\common|Epic Games|Riot Games)$", RegexOptions.IgnoreCase)) return false;   // a whole library, not one game
        return true;
    }

    public string NewId(string name)
    {
        string id = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]", "");
        if (id == "") id = "app";
        if (id.Length > 24) id = id.Substring(0, 24);
        string tryId = id;
        for (int n = 2; Find(tryId) != null; n++) tryId = id + n;
        return tryId;
    }
}
