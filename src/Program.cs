// JobfulGamer: puts chosen apps behind a daily time limit.
//   (no args, as a service)  the wall: counts time and closes apps at their limit
//   (no args, double-clicked) the setup window, or the JobfulGamer window once installed
//   --tray [pipe]             tray icon that opens the window (starts at sign-in)
//   --window [pipe]           just the window
//   --console DIR [pipe]      the wall as a normal program, data in DIR (for testing)
//   --ask PIPE "request"      sends one request to the wall and prints the answer
//   --shot PIPE file.png      saves a picture of the window (for testing)
//   --notify "text"           shows and speaks a message on every screen
//   --blocked GAME.exe        Windows runs this instead of a walled app once its time is used up
//   --install RESULT PARENT   installs or updates (run elevated by the setup window)
//   --guard [PID]             brings a stopped or deleted service back (run by the guard task and by the wall)
//   --uninstall               opens the window and asks to remove JobfulGamer (the 72-hour wait)
using System;
using System.IO;
using System.IO.Pipes;
using System.ServiceProcess;
using System.Text;
using System.Threading;

static class Program
{
    public const string ServicePipe = Setup.Name;
    public const string TestPipe = "JobfulGamer-test";

    [STAThread]
    static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0] : "";
        string arg1 = args.Length > 1 ? args[1] : null;
        if (mode == "--notify" && arg1 != null) { Notifier.Show(arg1); return 0; }
        if (mode == "--blocked") { Blocked(arg1 ?? ""); return 0; }
        if (mode == "--console" && arg1 != null) { new Limiter(arg1, false, args.Length > 2 ? args[2] : TestPipe).Run(); return 0; }
        if (mode == "--tray") { Ui.RunTray(arg1 ?? ServicePipe); return 0; }
        if (mode == "--window") { Ui.RunWindow(arg1 ?? ServicePipe, false); return 0; }
        if (mode == "--uninstall") { Ui.RunWindow(ServicePipe, true); return 0; }       // from Windows' Installed apps
        if (mode == "--install") return Setup.Install(arg1 ?? "", args.Length > 2 ? args[2] : "");   // elevated, from the setup window
        if (mode == "--guard")
        {
            int pid = 0;
            int.TryParse(arg1, out pid);
            return Repair.Guard(pid);
        }
        if (mode == "--shot" && args.Length > 2) { Ui.Shot(arg1, args[2], args.Length > 3 ? args[3] : "main"); return 0; }
        if (mode == "--ask" && args.Length > 2)
        {
            try { Console.Write(PipeClient.Ask(arg1, args[2])); return 0; }
            catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
        }
        if (Environment.UserInteractive)   // double-clicked
        {
            if (Setup.RunningInstalled) Ui.RunWindow(ServicePipe, false);
            else Setup.ShowWindow();
            return 0;
        }
        ServiceBase.Run(new WallService());
        return 0;
    }

    static void Blocked(string gamePath)
    {
        string name = "This app";
        try
        {
            Settings s = Settings.Load(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.txt"));
            string file = Path.GetFileName(gamePath.Trim('"'));
            foreach (AppRule a in s.Apps)
                foreach (string exe in a.Exes)
                    if (string.Equals(exe, file, StringComparison.OrdinalIgnoreCase)) name = a.Name;
        }
        catch { }
        bool first;
        using (new Mutex(true, Setup.Name + "Blocked", out first))
            if (first) Notifier.Show("You're done with " + name + " for today. It opens again after the morning reset.");
    }
}

static class PipeClient
{
    public static string Ask(string pipe, string request)
    {
        using (var c = new NamedPipeClientStream(".", pipe, PipeDirection.InOut))
        {
            c.Connect(1500);
            byte[] bytes = new UTF8Encoding(false).GetBytes(request.Replace("\n", " ") + "\n");
            c.Write(bytes, 0, bytes.Length);
            c.Flush();
            var r = new StreamReader(c, new UTF8Encoding(false));
            var sb = new StringBuilder();
            string line;
            while ((line = r.ReadLine()) != null && line != ".") sb.Append(line).Append('\n');
            return sb.ToString();
        }
    }
}
