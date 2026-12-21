// The JobfulGamer window and tray icon. They only ask the wall; the wall decides.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;

class AppInfo
{
    public string Id, Name, Exes, Folder;
    public double Used, TodayLimit, Bonus, SetLimit, RemoveIn;
    public bool Running;
    public double TodaySec { get { return (TodayLimit + Bonus) * 60; } }
    public double Left { get { return Math.Max(0, TodaySec - Used); } }
}

class Status
{
    public bool Ok;
    public string Error = "", Reset = "6 AM", FreeUntil = "";
    public int Tokens, Streak, BonusCost = 5, BonusMinutes = 15, RemoveCost = 50;
    public double RemoveFastHours = 24, RemoveHours = 72, UninstallIn = -1;
    public List<AppInfo> Apps = new List<AppInfo>();

    static double D(string s) { return double.Parse(s, CultureInfo.InvariantCulture); }

    public static Status Fetch(string pipe)
    {
        var s = new Status();
        string text;
        try { text = PipeClient.Ask(pipe, "status"); }
        catch { s.Error = "The wall isn't running. Install JobfulGamer, or restart your PC."; return s; }
        string[] lines = text.Split('\n');
        if (lines[0] != "ok") { s.Error = lines.Length > 1 ? lines[1] : "The wall gave no answer."; return s; }
        foreach (string line in lines)
        {
            if (line.StartsWith("app|"))
            {
                string[] f = line.Split('|');
                s.Apps.Add(new AppInfo
                {
                    Id = f[1], Name = f[2], Used = D(f[3]), TodayLimit = D(f[4]), Bonus = D(f[5]), SetLimit = D(f[6]),
                    RemoveIn = D(f[7]), Running = f[8] == "1", Exes = f[9], Folder = f[10]
                });
                continue;
            }
            int i = line.IndexOf('=');
            if (i < 0) continue;
            string k = line.Substring(0, i), v = line.Substring(i + 1);
            if (k == "tokens") s.Tokens = int.Parse(v);
            else if (k == "streak") s.Streak = int.Parse(v);
            else if (k == "reset") s.Reset = v;
            else if (k == "bonus_cost") s.BonusCost = int.Parse(v);
            else if (k == "bonus_minutes") s.BonusMinutes = int.Parse(v);
            else if (k == "remove_cost") s.RemoveCost = int.Parse(v);
            else if (k == "remove_fast_hours") s.RemoveFastHours = D(v);
            else if (k == "remove_hours") s.RemoveHours = D(v);
            else if (k == "uninstall_in") s.UninstallIn = D(v);
            else if (k == "free_until") s.FreeUntil = v;
        }
        s.Ok = true;
        return s;
    }
}

static class Theme
{
    public static readonly Color Back = Color.FromArgb(22, 22, 26), Card = Color.FromArgb(34, 34, 40), Line = Color.FromArgb(62, 62, 72),
        Text = Color.FromArgb(238, 238, 242), Muted = Color.FromArgb(150, 150, 162), Good = Color.FromArgb(86, 196, 120),
        Warn = Color.FromArgb(236, 176, 64), Bad = Color.FromArgb(228, 84, 84), Button = Color.FromArgb(46, 46, 54);

    public static Font F(float size, bool bold) { return new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular); }

    public static Button Btn(string text, int w)
    {
        var b = new Button { Text = text, Width = w, Height = 28, FlatStyle = FlatStyle.Flat, BackColor = Button, ForeColor = Text, Font = F(9, false), Cursor = Cursors.Hand };
        b.FlatAppearance.BorderColor = Line;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(58, 58, 68);
        return b;
    }

    public static Label Lbl(string text, float size, bool bold, Color c)
    {
        return new Label { Text = text, AutoSize = true, Font = F(size, bold), ForeColor = c, BackColor = Color.Transparent };
    }

    // a small brick wall, drawn instead of shipping an icon file
    public static Icon WallIcon(int size)
    {
        using (var bmp = new Bitmap(size, size))
        {
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                float row = size / 4f, brick = size / 2f;
                using (var fill = new SolidBrush(Color.FromArgb(214, 92, 64)))
                using (var mortar = new Pen(Color.FromArgb(40, 20, 16), Math.Max(1, size / 16f)))
                    for (int r = 0; r < 4; r++)
                        for (float x = (r % 2 == 0 ? 0 : -brick / 2); x < size; x += brick)
                        {
                            var rect = new RectangleF(x, r * row, brick, row);
                            g.FillRectangle(fill, rect);
                            g.DrawRectangle(mortar, rect.X, rect.Y, rect.Width, rect.Height);
                        }
            }
            return Icon.FromHandle(bmp.GetHicon());
        }
    }
}

class Bar : Control
{
    public double Value;    // 0..1
    public Color Fill = Theme.Good;
    public Bar() { DoubleBuffered = true; SetStyle(ControlStyles.SupportsTransparentBackColor, true); BackColor = Theme.Card; }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var track = new SolidBrush(Color.FromArgb(52, 52, 60))) e.Graphics.FillRectangle(track, 0, 0, Width, Height);
        int w = (int)(Width * Math.Max(0, Math.Min(1, Value)));
        if (w > 0) using (var f = new SolidBrush(Fill)) e.Graphics.FillRectangle(f, 0, 0, w, Height);
    }
}

class AppCard : Panel
{
    readonly Label name, state, detail;
    readonly Bar bar;
    public readonly Button BonusBtn, LimitBtn, RemoveBtn;
    public AppInfo Info;

    public AppCard(int width)
    {
        Width = width; Height = 118; BackColor = Theme.Card; Margin = new Padding(0, 0, 0, 10);
        name = Theme.Lbl("", 12.5f, true, Theme.Text); name.Location = new Point(14, 10);
        state = new Label { AutoSize = false, Width = 260, Height = 22, Location = new Point(width - 274, 14), TextAlign = ContentAlignment.MiddleRight, Font = Theme.F(9.5f, true), BackColor = Color.Transparent };
        bar = new Bar { Location = new Point(14, 44), Width = width - 28, Height = 8 };
        detail = Theme.Lbl("", 9, false, Theme.Muted); detail.Location = new Point(12, 58);
        BonusBtn = Theme.Btn("", 170); BonusBtn.Location = new Point(14, 80);
        LimitBtn = Theme.Btn("Change limit", 110); LimitBtn.Location = new Point(192, 80);
        RemoveBtn = Theme.Btn("", 130); RemoveBtn.Location = new Point(310, 80);
        Controls.AddRange(new Control[] { name, state, bar, detail, BonusBtn, LimitBtn, RemoveBtn });
    }

    public void Show(AppInfo a, Status s)
    {
        Info = a;
        name.Text = a.Name;
        bool free = s.FreeUntil != "";
        bool locked = !free && a.Used >= a.TodaySec - 1;
        if (a.RemoveIn >= 0) { state.Text = "Leaves the wall in " + Hours(a.RemoveIn); state.ForeColor = Theme.Warn; }
        else if (free) { state.Text = "No limit until " + s.FreeUntil; state.ForeColor = Theme.Muted; }
        else if (locked) { state.Text = "Locked until " + s.Reset; state.ForeColor = Theme.Bad; }
        else if (a.Running) { state.Text = "Playing now, " + Short(a.Left) + " left"; state.ForeColor = Theme.Good; }
        else { state.Text = Short(a.Left) + " left today"; state.ForeColor = Theme.Text; }

        double frac = a.TodaySec <= 0 ? 1 : a.Used / a.TodaySec;
        bar.Value = frac;
        bar.Fill = locked || frac >= 0.9 ? Theme.Bad : frac >= 0.66 ? Theme.Warn : Theme.Good;
        bar.Invalidate();

        string d = "Used " + Short(a.Used) + " of " + Short(a.TodaySec) + " today";
        if (a.Bonus > 0) d += " (with +" + a.Bonus + " min bonus)";
        if (a.SetLimit > a.TodayLimit) d += "  ·  " + Short(a.SetLimit * 60) + " a day from tomorrow";
        else if (a.SetLimit < a.TodayLimit) d += "  ·  " + Short(a.SetLimit * 60) + " a day";
        d += "  ·  " + a.Exes;
        detail.Text = d;

        BonusBtn.Text = a.Bonus > 0 ? "Bonus used today" : "+" + s.BonusMinutes + " min  (" + s.BonusCost + " tokens)";
        BonusBtn.Enabled = !free && a.Bonus <= 0 && s.Tokens >= s.BonusCost && a.RemoveIn < 0;
        RemoveBtn.Text = a.RemoveIn >= 0 ? "Keep it walled" : "Take off the wall";
    }

    public static string Short(double sec)
    {
        int m = (int)Math.Round(sec / 60);
        if (m < 60) return m + " min";
        return (m / 60) + " h" + (m % 60 == 0 ? "" : " " + (m % 60) + " min");
    }

    public static string Hours(double h)
    {
        if (h < 1) return Math.Max(1, (int)Math.Round(h * 60)) + " min";
        return (int)Math.Ceiling(h) + " h";
    }
}

class MainForm : Form
{
    readonly string pipe;
    readonly Label tokens, info, problem;
    readonly FlowLayoutPanel list;
    readonly Button addBtn;
    readonly LinkLabel uninstall;
    readonly Dictionary<string, AppCard> cards = new Dictionary<string, AppCard>();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 3000 };
    public Status Last = new Status();
    int fetching;
    const int CardW = 556;

    public MainForm(string pipe) : this(pipe, false) { }

    public MainForm(string pipe, bool askUninstall)
    {
        this.pipe = pipe;
        Text = "JobfulGamer";
        Icon = Theme.WallIcon(32);
        BackColor = Theme.Back; ForeColor = Theme.Text;
        FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(600, 560);
        StartPosition = FormStartPosition.CenterScreen;

        var title = Theme.Lbl("JobfulGamer", 20, true, Theme.Text); title.Location = new Point(20, 14);
        var tag = Theme.Lbl("GG. Back to work.", 9.5f, false, Theme.Muted); tag.Location = new Point(24 + title.PreferredWidth, 30);
        tokens = new Label { AutoSize = false, Width = 236, Height = 30, Location = new Point(344, 22), BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleRight, Font = Theme.F(12, true), ForeColor = Theme.Warn };
        info = Theme.Lbl("", 9, false, Theme.Muted); info.Location = new Point(22, 58); info.MaximumSize = new Size(560, 0);
        problem = Theme.Lbl("", 11, true, Theme.Bad); problem.Location = new Point(22, 110); problem.MaximumSize = new Size(560, 0); problem.Visible = false;

        list = new FlowLayoutPanel { Location = new Point(22, 104), Size = new Size(CardW + 20, 390), AutoScroll = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Theme.Back };

        addBtn = Theme.Btn("+  Add an app to the wall", 220); addBtn.Location = new Point(22, 510); addBtn.Height = 32;
        addBtn.BackColor = Color.FromArgb(60, 44, 40); addBtn.FlatAppearance.BorderColor = Color.FromArgb(214, 92, 64); addBtn.Font = Theme.F(10, true);
        addBtn.Click += delegate { AddApp(); };
        uninstall = new LinkLabel { Text = "Remove JobfulGamer from this PC", AutoSize = true, Location = new Point(392, 518), LinkColor = Theme.Muted, ActiveLinkColor = Theme.Text, Font = Theme.F(9, false) };
        uninstall.LinkClicked += delegate { Uninstall(); };

        Controls.AddRange(new Control[] { title, tag, tokens, info, problem, list, addBtn, uninstall });
        timer.Tick += delegate { RefreshAsync(); };
        Load += delegate { Apply(Status.Fetch(pipe)); timer.Start(); };
        // opened from Windows' Installed apps: removal goes through the wait
        if (askUninstall) Shown += delegate { if (Last.Ok && Last.UninstallIn < 0) Uninstall(); };
    }

    public void LoadNow() { Apply(Status.Fetch(pipe)); }

    void RefreshAsync()
    {
        if (Interlocked.Exchange(ref fetching, 1) == 1) return;
        ThreadPool.QueueUserWorkItem(delegate
        {
            Status s = Status.Fetch(pipe);
            try { BeginInvoke((MethodInvoker)delegate { Apply(s); fetching = 0; }); } catch { fetching = 0; }
        });
    }

    void Apply(Status s)
    {
        Last = s;
        problem.Visible = !s.Ok;
        problem.Text = s.Error;
        list.Visible = addBtn.Enabled = s.Ok;
        if (!s.Ok) { tokens.Text = ""; info.Text = ""; return; }

        tokens.Text = s.Tokens + (s.Tokens == 1 ? " token" : " tokens") + "   ·   " + s.Streak + "-day streak";
        string i = "Earn 1 token for every day the wall doesn't have to stop you, and " + 5 + " more for every 7-day streak. The day resets at " + s.Reset + ".";
        if (s.UninstallIn >= 0) i += "\nJobfulGamer removes itself from this PC in " + AppCard.Hours(s.UninstallIn) + ".";
        info.Text = i;
        uninstall.Text = s.UninstallIn >= 0 ? "Keep JobfulGamer on this PC" : "Remove JobfulGamer from this PC";

        var seen = new HashSet<string>();
        foreach (AppInfo a in s.Apps)
        {
            seen.Add(a.Id);
            AppCard c;
            if (!cards.TryGetValue(a.Id, out c))
            {
                c = new AppCard(CardW);
                AppCard me = c;
                c.BonusBtn.Click += delegate { Bonus(me.Info); };
                c.LimitBtn.Click += delegate { ChangeLimit(me.Info); };
                c.RemoveBtn.Click += delegate { Remove(me.Info); };
                cards[a.Id] = c;
                list.Controls.Add(c);
            }
            c.Show(a, s);
        }
        foreach (string id in new List<string>(cards.Keys))
            if (!seen.Contains(id)) { list.Controls.Remove(cards[id]); cards[id].Dispose(); cards.Remove(id); }

        if (s.Apps.Count == 0 && list.Controls.Count == 0)
        {
            var empty = Theme.Lbl("Nothing is on the wall yet.\nAdd the game you want to keep in check.", 11, false, Theme.Muted);
            empty.Tag = "empty";
            empty.Margin = new Padding(0, 30, 0, 0);
            list.Controls.Add(empty);
        }
        else if (s.Apps.Count > 0)
            foreach (Control ctl in new List<Control>(list.Controls.Cast()))
                if ((ctl.Tag as string) == "empty") { list.Controls.Remove(ctl); ctl.Dispose(); }
    }

    // sends a request, shows the answer, refreshes
    void Send(string request)
    {
        string resp;
        try { resp = PipeClient.Ask(pipe, request); }
        catch (Exception e) { MessageBox.Show(this, "Couldn't reach the wall: " + e.Message, "JobfulGamer", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        string[] lines = resp.Split('\n');
        string msg = lines.Length > 1 ? lines[1] : resp;
        MessageBox.Show(this, msg, "JobfulGamer", MessageBoxButtons.OK, lines[0] == "ok" ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        Apply(Status.Fetch(pipe));
    }

    void AddApp()
    {
        using (var f = new AddForm())
            if (f.ShowDialog(this) == DialogResult.OK) Send(f.Request);
    }

    void Bonus(AppInfo a)
    {
        if (Ask("Spend " + Last.BonusCost + " of your " + Last.Tokens + " tokens for " + Last.BonusMinutes + " more minutes of " + a.Name + " today?\n\nYou can do this once a day per app."))
            Send("bonus|" + a.Id);
    }

    void ChangeLimit(AppInfo a)
    {
        using (var f = new LimitForm(a, Last.Reset))
            if (f.ShowDialog(this) == DialogResult.OK) Send("limit|" + a.Id + "|" + f.Minutes.ToString(CultureInfo.InvariantCulture));
    }

    void Remove(AppInfo a)
    {
        if (a.RemoveIn >= 0) { Send("cancel|" + a.Id); return; }
        string q = Last.Tokens >= Last.RemoveCost
            ? "Spend " + Last.RemoveCost + " tokens to take " + a.Name + " off the wall?\n\nIt leaves the wall in " + Last.RemoveFastHours + " hours. Until then its limit still counts. If you change your mind, the tokens are not given back."
            : "You have " + Last.Tokens + " of the " + Last.RemoveCost + " tokens needed for the fast way.\n\nWithout them, " + a.Name + " leaves the wall in " + Last.RemoveHours + " hours. Until then its limit still counts. Start the wait?";
        if (Ask(q)) Send("remove|" + a.Id);
    }

    void Uninstall()
    {
        if (Last.UninstallIn >= 0) { Send("cancel_uninstall"); return; }
        if (Ask("Remove JobfulGamer from this PC?\n\nIt removes itself in " + Last.RemoveHours + " hours. Until then every limit still counts, and you can cancel."))
            Send("uninstall");
    }

    bool Ask(string q) { return MessageBox.Show(this, q, "JobfulGamer", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes; }
}

static class ControlListExt
{
    public static IEnumerable<Control> Cast(this Control.ControlCollection c) { foreach (Control x in c) yield return x; }
}

class LimitForm : Form
{
    readonly NumericUpDown hours, mins;
    public double Minutes { get { return (double)(hours.Value * 60 + mins.Value); } }

    public LimitForm(AppInfo a, string reset)
    {
        Text = "Daily limit for " + a.Name;
        BackColor = Theme.Back; ForeColor = Theme.Text; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent; ClientSize = new Size(420, 190); AutoScaleMode = AutoScaleMode.Dpi;
        var l = Theme.Lbl("How long a day can you play " + a.Name + "?", 10, true, Theme.Text); l.Location = new Point(18, 16);
        hours = new NumericUpDown { Minimum = 0, Maximum = 24, Value = (int)(a.SetLimit / 60), Location = new Point(20, 50), Width = 60, Font = Theme.F(11, false) };
        var hl = Theme.Lbl("hours", 10, false, Theme.Muted); hl.Location = new Point(84, 53);
        mins = new NumericUpDown { Minimum = 0, Maximum = 59, Increment = 5, Value = (int)(a.SetLimit % 60), Location = new Point(140, 50), Width = 60, Font = Theme.F(11, false) };
        var ml = Theme.Lbl("minutes", 10, false, Theme.Muted); ml.Location = new Point(204, 53);
        var note = Theme.Lbl("A lower limit starts right away. A higher one starts after the " + reset + " reset, so it can't be raised in the moment.", 9, false, Theme.Muted);
        note.MaximumSize = new Size(380, 0); note.Location = new Point(18, 92);
        var ok = Theme.Btn("Save", 90); ok.Location = new Point(222, 146); ok.DialogResult = DialogResult.OK;
        var cancel = Theme.Btn("Cancel", 90); cancel.Location = new Point(318, 146); cancel.DialogResult = DialogResult.Cancel;
        Controls.AddRange(new Control[] { l, hours, hl, mins, ml, note, ok, cancel });
        AcceptButton = ok; CancelButton = cancel;
    }
}

class AddForm : Form
{
    class Choice
    {
        public string Name, Path;
        public override string ToString() { return Name + "   —   " + System.IO.Path.GetFileName(Path); }
    }

    readonly ListBox list;
    readonly TextBox name;
    readonly Label file;
    readonly NumericUpDown hours, mins;
    readonly CheckBox folderBox;
    readonly Button ok;
    string path;
    public string Request;

    public AddForm()
    {
        Text = "Add an app to the wall";
        BackColor = Theme.Back; ForeColor = Theme.Text; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent; ClientSize = new Size(520, 500); AutoScaleMode = AutoScaleMode.Dpi;

        var l1 = Theme.Lbl("1.  Pick the app. Open the game first and it shows up here.", 10, true, Theme.Text); l1.Location = new Point(18, 14);
        list = new ListBox { Location = new Point(20, 42), Size = new Size(480, 170), BackColor = Theme.Card, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Font = Theme.F(10, false), IntegralHeight = false };
        var refresh = Theme.Btn("Refresh list", 110); refresh.Location = new Point(20, 220);
        var browse = Theme.Btn("Find the .exe file…", 150); browse.Location = new Point(138, 220);
        file = Theme.Lbl("No app picked yet.", 9, false, Theme.Muted); file.Location = new Point(18, 256); file.MaximumSize = new Size(480, 0);

        var l2 = Theme.Lbl("2.  Its name", 10, true, Theme.Text); l2.Location = new Point(18, 292);
        name = new TextBox { Location = new Point(20, 318), Width = 300, BackColor = Theme.Card, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Font = Theme.F(10, false) };

        var l3 = Theme.Lbl("3.  How long a day", 10, true, Theme.Text); l3.Location = new Point(18, 356);
        hours = new NumericUpDown { Minimum = 0, Maximum = 24, Value = 1, Location = new Point(20, 382), Width = 56, Font = Theme.F(10, false) };
        var hl = Theme.Lbl("hours", 10, false, Theme.Muted); hl.Location = new Point(80, 385);
        mins = new NumericUpDown { Minimum = 0, Maximum = 59, Increment = 5, Value = 0, Location = new Point(136, 382), Width = 56, Font = Theme.F(10, false) };
        var ml = Theme.Lbl("minutes", 10, false, Theme.Muted); ml.Location = new Point(196, 385);

        folderBox = new CheckBox { Text = "Also catch renamed copies in the game's folder", AutoSize = true, Location = new Point(20, 420), ForeColor = Theme.Text, Font = Theme.F(9, false), Enabled = false };

        ok = Theme.Btn("Put it behind the wall", 180); ok.Location = new Point(224, 456); ok.Enabled = false;
        var cancel = Theme.Btn("Cancel", 90); cancel.Location = new Point(410, 456); cancel.DialogResult = DialogResult.Cancel;

        list.SelectedIndexChanged += delegate { var c = list.SelectedItem as Choice; if (c != null) Pick(c.Path, c.Name); };
        refresh.Click += delegate { Fill(); };
        browse.Click += delegate
        {
            using (var d = new OpenFileDialog { Filter = "Programs (*.exe)|*.exe", Title = "Find the game's .exe file" })
                if (d.ShowDialog(this) == DialogResult.OK) Pick(d.FileName, NiceName(d.FileName));
        };
        name.TextChanged += delegate { ok.Enabled = path != null && name.Text.Trim() != ""; };
        ok.Click += delegate
        {
            string folder = folderBox.Enabled && folderBox.Checked ? System.IO.Path.GetDirectoryName(path) : "";
            Request = "add|" + name.Text.Trim().Replace("|", "/") + "|" + System.IO.Path.GetFileName(path) + "|" + folder + "|" + (hours.Value * 60 + mins.Value).ToString(CultureInfo.InvariantCulture);
            DialogResult = DialogResult.OK;
        };
        Controls.AddRange(new Control[] { l1, list, refresh, browse, file, l2, name, l3, hours, hl, mins, ml, folderBox, ok, cancel });
        CancelButton = cancel;
        Fill();
    }

    void Pick(string p, string n)
    {
        path = p;
        file.Text = p;
        name.Text = n;
        string dir = System.IO.Path.GetDirectoryName(p);
        folderBox.Enabled = Settings.FolderAllowed(dir);
        folderBox.Checked = folderBox.Enabled;
        string problem = Settings.ExeProblem(System.IO.Path.GetFileName(p));
        if (problem != null) { file.Text = problem; path = null; }
        ok.Enabled = path != null && name.Text.Trim() != "";
    }

    static string NiceName(string p)
    {
        try
        {
            string d = FileVersionInfo.GetVersionInfo(p).FileDescription;
            if (!string.IsNullOrEmpty(d) && d.Trim().Length > 1) return d.Trim();
        }
        catch { }
        return System.IO.Path.GetFileNameWithoutExtension(p);
    }

    // programs with a window open right now
    void Fill()
    {
        list.Items.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<Choice>();
        int me = Process.GetCurrentProcess().Id;
        foreach (Process p in Process.GetProcesses())
            using (p)
                try
                {
                    if (p.Id == me || p.MainWindowHandle == IntPtr.Zero || p.MainWindowTitle == "") continue;
                    string path = Native.ImagePath(p.Id);
                    if (path == null || !seen.Add(path)) continue;
                    if (Settings.ExeProblem(System.IO.Path.GetFileName(path)) != null) continue;
                    items.Add(new Choice { Name = NiceName(path), Path = path });
                }
                catch { }
        items.Sort(delegate(Choice a, Choice b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
        foreach (Choice c in items) list.Items.Add(c);
    }
}

static class Ui
{
    public static void RunWindow(string pipe, bool askUninstall)
    {
        Application.EnableVisualStyles();
        Application.Run(new MainForm(pipe, askUninstall));
    }

    public static void RunTray(string pipe)
    {
        bool first;
        using (new Mutex(true, "JobfulGamerTray-" + pipe, out first))
        {
            if (!first) return;
            Application.EnableVisualStyles();
            MainForm form = null;
            Status last = new Status();
            var icon = new NotifyIcon { Icon = Theme.WallIcon(16), Text = "JobfulGamer", Visible = true };
            var menu = new ContextMenuStrip();
            Action open = delegate
            {
                if (form == null || form.IsDisposed) { form = new MainForm(pipe); form.Show(); }
                else { if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal; form.Activate(); }
            };
            menu.Opening += delegate
            {
                menu.Items.Clear();
                var o = new ToolStripMenuItem("Open JobfulGamer");
                o.Font = new Font(o.Font, FontStyle.Bold);
                o.Click += delegate { open(); };
                menu.Items.Add(o);
                menu.Items.Add(new ToolStripSeparator());
                if (!last.Ok) menu.Items.Add(new ToolStripMenuItem("The wall isn't running") { Enabled = false });
                foreach (AppInfo a in last.Apps)
                    menu.Items.Add(new ToolStripMenuItem(a.Name + ":  " + (a.Used >= a.TodaySec - 1 ? "locked until " + last.Reset : AppCard.Short(a.Left) + " left")) { Enabled = false });
                if (last.Ok) menu.Items.Add(new ToolStripMenuItem(last.Tokens + " tokens  ·  " + last.Streak + "-day streak") { Enabled = false });
                menu.Items.Add(new ToolStripSeparator());
                var close = new ToolStripMenuItem("Hide this icon (the wall keeps running)");
                close.Click += delegate { icon.Visible = false; Application.Exit(); };
                menu.Items.Add(close);
            };
            icon.ContextMenuStrip = menu;
            icon.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) open(); };

            var timer = new System.Windows.Forms.Timer { Interval = 5000 };
            int busy = 0;
            var ui = new Control(); ui.CreateControl();
            Action poll = delegate
            {
                if (Interlocked.Exchange(ref busy, 1) == 1) return;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    Status s = Status.Fetch(pipe);
                    try
                    {
                        ui.BeginInvoke((MethodInvoker)delegate
                        {
                            last = s; busy = 0;
                            string tip = "JobfulGamer";
                            foreach (AppInfo a in s.Apps) if (a.Running) tip = a.Name + ": " + AppCard.Short(a.Left) + " left";
                            icon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
                        });
                    }
                    catch { busy = 0; }
                });
            };
            timer.Tick += delegate { poll(); };
            timer.Start();
            poll();
            Application.Run();
            icon.Visible = false;
        }
    }

    // a picture of the window, to check how it looks without opening it on screen
    public static void Shot(string pipe, string file, string which)
    {
        Application.EnableVisualStyles();
        Form f = which == "setup" ? Setup.BuildWindow() : which == "add" ? (Form)new AddForm() : new MainForm(pipe);
        f.StartPosition = FormStartPosition.Manual; f.Location = new Point(-4000, -4000); f.ShowInTaskbar = false;
        f.Show();
        Application.DoEvents();
        if (f is MainForm) ((MainForm)f).LoadNow();
        Application.DoEvents();
        using (var bmp = new Bitmap(f.Width, f.Height))
        {
            f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
            bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
        }
        f.Close();
    }
}
