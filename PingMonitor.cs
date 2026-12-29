// Ping Monitor - pings a list of devices, graphs the replies and counts the drops.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PingMonitor
{
    struct Sample
    {
        public DateTime Time;
        public int Ms;          // -1 = dropped
        public string Reason;   // why it was dropped
    }

    class Stats
    {
        public long Sent, Dropped;
        public int Last = -1, Min = -1, Max = -1, DropsInARow;
        public double Total;
        public string Reason = "";
        public long Received { get { return Sent - Dropped; } }
        public double LossPercent { get { return Sent == 0 ? 0 : 100.0 * Dropped / Sent; } }
        public Stats Copy() { return (Stats)MemberwiseClone(); }
    }

    // One device = one background thread sending one ping at a time.
    class Device
    {
        const int MaxSamples = 200000;   // about 2 days at one ping a second

        public static volatile int IntervalMs = 1000;
        public static volatile int TimeoutMs = 2000;

        public readonly string Host, Name;
        readonly object gate = new object();
        readonly List<Sample> samples = new List<Sample>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        Stats stats = new Stats();
        int generation;
        string address = "";
        volatile bool running, closed;
        volatile int version;

        public Device(string host, string name)
        {
            Host = host;
            Name = name;
            Thread t = new Thread(Loop);
            t.IsBackground = true;
            t.Start();
        }

        public bool Running { get { return running; } }
        public int Version { get { return version; } }
        public string Address { get { lock (gate) return address; } }
        public Stats GetStats() { lock (gate) return stats.Copy(); }

        public void Start() { running = true; version++; wake.Set(); }
        public void Stop() { running = false; version++; wake.Set(); }
        public void Close() { closed = true; running = false; wake.Set(); }
        public void IntervalChanged() { wake.Set(); }

        public void Reset()
        {
            lock (gate) { samples.Clear(); stats = new Stats(); generation++; }
            version++;
        }

        public Sample[] GetSamples(int count)
        {
            lock (gate)
            {
                int n = Math.Min(count, samples.Count);
                return samples.GetRange(samples.Count - n, n).ToArray();
            }
        }

        void Loop()
        {
            Stopwatch sw = new Stopwatch();
            IPAddress ip = null;
            using (Ping ping = new Ping())
            {
                while (!closed)
                {
                    if (!running) { wake.WaitOne(); continue; }
                    sw.Restart();
                    PingOnce(ping, ref ip);
                    while (running && !closed)
                    {
                        long left = IntervalMs - sw.ElapsedMilliseconds;
                        if (left <= 0) break;
                        wake.WaitOne((int)left);
                    }
                }
            }
        }

        void PingOnce(Ping ping, ref IPAddress ip)
        {
            Sample s = new Sample();
            s.Time = DateTime.Now;
            s.Ms = -1;
            int gen;
            lock (gate) gen = generation;
            try
            {
                if (ip == null) ip = Resolve(Host);
                PingReply r = ping.Send(ip, TimeoutMs);
                if (r.Status == IPStatus.Success) s.Ms = (int)r.RoundtripTime;
                else s.Reason = Describe(r.Status);
            }
            catch (SocketException) { s.Reason = "Name not found"; }
            catch (Exception) { s.Reason = "Could not send"; }

            lock (gate)
            {
                if (gen != generation || closed) return;   // reset while this ping was in flight
                address = ip == null ? "" : ip.ToString();
                if (samples.Count >= MaxSamples) samples.RemoveRange(0, MaxSamples / 10);
                samples.Add(s);
                stats.Sent++;
                stats.Last = s.Ms;
                if (s.Ms < 0)
                {
                    stats.Dropped++;
                    stats.DropsInARow++;
                    stats.Reason = s.Reason;
                }
                else
                {
                    stats.DropsInARow = 0;
                    stats.Total += s.Ms;
                    if (stats.Min < 0 || s.Ms < stats.Min) stats.Min = s.Ms;
                    if (s.Ms > stats.Max) stats.Max = s.Ms;
                }
            }
            if (s.Ms < 0) ip = null;    // look the name up again in case its address changed
            version++;
        }

        static IPAddress Resolve(string host)
        {
            IPAddress a;
            if (IPAddress.TryParse(host, out a)) return a;
            IPAddress[] all = Dns.GetHostAddresses(host);
            foreach (IPAddress x in all)
                if (x.AddressFamily == AddressFamily.InterNetwork) return x;
            if (all.Length == 0) throw new SocketException();
            return all[0];
        }

        static string Describe(IPStatus s)
        {
            switch (s)
            {
                case IPStatus.TimedOut: return "Timed out";
                case IPStatus.DestinationHostUnreachable: return "Host unreachable";
                case IPStatus.DestinationNetworkUnreachable: return "Network unreachable";
                case IPStatus.TtlExpired: return "TTL expired";
                default: return s.ToString();
            }
        }
    }

    static class Theme
    {
        public static readonly Color Page = Color.FromArgb(240, 239, 236);
        public static readonly Color Surface = Color.FromArgb(252, 252, 251);
        public static readonly Color Ink = Color.FromArgb(11, 11, 11);
        public static readonly Color Ink2 = Color.FromArgb(82, 81, 78);
        public static readonly Color Grid = Color.FromArgb(225, 224, 217);
        public static readonly Color Line = Color.FromArgb(42, 120, 214);
        public static readonly Color Good = Color.FromArgb(0, 131, 0);
        public static readonly Color Bad = Color.FromArgb(208, 59, 59);
        public static float Scale = 1f;
        public static int S(float v) { return (int)Math.Round(v * Scale); }
        public static string Ms(int ms) { return ms < 0 ? "-" : ms == 0 ? "<1 ms" : ms + " ms"; }
    }

    // One device's panel: name, status, tally and graph.
    class Card : Control
    {
        public readonly Device Device;
        public int ShowLast = 120;
        public event EventHandler RemoveClicked;

        readonly Button pause, reset, remove;
        readonly Font bold = new Font("Segoe UI", 11f, FontStyle.Bold);
        readonly Font big = new Font("Segoe UI", 20f, FontStyle.Bold);
        readonly Font small = new Font("Segoe UI", 8.25f);
        int seen = -1;
        int hoverX = -1, hoverY;

        public Card(Device d)
        {
            Device = d;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            BackColor = Theme.Surface;
            Font = new Font("Segoe UI", 9f);
            pause = Make("Stop", 62);
            reset = Make("Reset", 62);
            remove = Make("Remove", 72);
            pause.Click += delegate { if (Device.Running) Device.Stop(); else Device.Start(); Tick(); };
            reset.Click += delegate { Device.Reset(); Tick(); };
            remove.Click += delegate { if (RemoveClicked != null) RemoveClicked(this, EventArgs.Empty); };
        }

        Button Make(string text, int w)
        {
            Button b = new Button();
            b.Text = text;
            b.Size = new Size(Theme.S(w), Theme.S(26));
            b.FlatStyle = FlatStyle.System;
            Controls.Add(b);
            return b;
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (remove == null) return;
            int y = Theme.S(8), gap = Theme.S(6);
            remove.Location = new Point(Width - Theme.S(12) - remove.Width, y);
            reset.Location = new Point(remove.Left - gap - reset.Width, y);
            pause.Location = new Point(reset.Left - gap - pause.Width, y);
        }

        public void Tick()
        {
            int v = Device.Version;
            if (v == seen) return;
            seen = v;
            string t = Device.Running ? "Stop" : "Start";
            if (pause.Text != t) pause.Text = t;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            hoverX = e.X; hoverY = e.Y;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverX = -1;
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { bold.Dispose(); big.Dispose(); small.Dispose(); }
            base.Dispose(disposing);
        }

        static void Txt(Graphics g, string s, Font f, Color c, Rectangle r, TextFormatFlags flags)
        {
            TextRenderer.DrawText(g, s, f, r, c, flags | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Theme.Surface);
            using (Pen p = new Pen(Theme.Grid)) g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);

            Stats st = Device.GetStats();
            const TextFormatFlags Left = TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
            int x = Theme.S(14), w = Theme.S(186);

            // Left column: who, status, dropped tally
            string title = Device.Name.Length > 0 ? Device.Name : Device.Host;
            string addr = Device.Address;
            string sub = Device.Name.Length > 0 ? Device.Host : "";
            if (addr.Length > 0 && addr != Device.Host) sub = sub.Length > 0 ? sub + "  (" + addr + ")" : addr;
            Txt(g, title, bold, Theme.Ink, new Rectangle(x, Theme.S(10), w, Theme.S(24)), Left);
            Txt(g, sub, small, Theme.Ink2, new Rectangle(x, Theme.S(34), w, Theme.S(18)), Left);

            string status; Color col; bool bad = false;
            if (!Device.Running) { status = "Stopped"; col = Theme.Ink2; }
            else if (st.Sent == 0) { status = "Waiting for first reply"; col = Theme.Ink2; }
            else if (st.DropsInARow > 0)
            {
                status = st.Reason + (st.DropsInARow > 1 ? ", " + st.DropsInARow.ToString("N0") + " in a row" : "");
                col = Theme.Bad; bad = true;
            }
            else { status = "Replying"; col = Theme.Good; }
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int dot = Theme.S(10), dy = Theme.S(60);
            using (SolidBrush b = new SolidBrush(col))
            {
                if (bad) g.FillRectangle(b, x, dy, dot, dot); else g.FillEllipse(b, x, dy, dot, dot);
            }
            Txt(g, status, Font, Theme.Ink, new Rectangle(x + dot + Theme.S(6), Theme.S(55), w - dot - Theme.S(6), Theme.S(20)), Left | TextFormatFlags.VerticalCenter);

            Txt(g, "Dropped pings", small, Theme.Ink2, new Rectangle(x, Theme.S(86), w, Theme.S(18)), Left);
            Txt(g, st.Dropped.ToString("N0"), big, st.Dropped > 0 ? Theme.Bad : Theme.Ink, new Rectangle(x, Theme.S(101), w, Theme.S(40)), Left);
            Txt(g, st.LossPercent.ToString("0.##") + "% of " + st.Sent.ToString("N0") + " sent", Font, Theme.Ink2,
                new Rectangle(x, Theme.S(142), w, Theme.S(20)), Left);

            // Reply times, above the graph
            int gx = x + w + Theme.S(12);
            string avg = st.Received == 0 ? "-" : st.Total == 0 ? "<1 ms" : (st.Total / st.Received).ToString("0.0") + " ms";
            string line = "Last " + (st.Sent > 0 && st.Last < 0 ? "dropped" : Theme.Ms(st.Last)) + "     Average " + avg +
                          "     Min " + Theme.Ms(st.Min) + "     Max " + Theme.Ms(st.Max) +
                          "     Received " + st.Received.ToString("N0");
            Txt(g, line, Font, Theme.Ink, new Rectangle(gx, Theme.S(8), pause.Left - gx - Theme.S(8), Theme.S(26)), Left | TextFormatFlags.VerticalCenter);

            int axis = Theme.S(54);
            Rectangle plot = new Rectangle(gx + axis, Theme.S(46), Width - gx - axis - Theme.S(16), Height - Theme.S(46) - Theme.S(28));
            if (plot.Width > 40 && plot.Height > 20) DrawGraph(g, plot, gx);
        }

        static int NiceMax(int v)
        {
            int[] steps = { 4, 10, 20, 40, 60, 100, 200, 400, 600, 1000, 2000, 4000, 6000, 10000, 20000, 60000 };
            foreach (int s in steps) if (v <= s) return s;
            return v;
        }

        void DrawGraph(Graphics g, Rectangle p, int labelX)
        {
            Sample[] s = Device.GetSamples(ShowLast);
            int n = s.Length, max = 0;
            foreach (Sample q in s) if (q.Ms > max) max = q.Ms;
            max = NiceMax(max);

            g.SmoothingMode = SmoothingMode.None;
            const TextFormatFlags F = TextFormatFlags.NoPadding;
            using (Pen grid = new Pen(Theme.Grid))
                for (int i = 0; i <= 2; i++)
                {
                    int y = p.Bottom - p.Height * i / 2;
                    g.DrawLine(grid, p.Left, y, p.Right, y);
                    Txt(g, (max * i / 2) + " ms", small, Theme.Ink2, new Rectangle(labelX, y - Theme.S(9), Theme.S(46), Theme.S(18)),
                        F | TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                }
            if (n == 0)
            {
                Txt(g, "No pings yet", Font, Theme.Ink2, p, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }

            // Fill from the left until the chosen window is full, then scroll.
            int slots = ShowLast == int.MaxValue ? n : Math.Max(ShowLast, 2);
            float step = (float)p.Width / slots;

            // Drops: full height red bars
            using (SolidBrush red = new SolidBrush(Theme.Bad))
            {
                float bw = Math.Max(Theme.S(2), Math.Min(step - 1, Theme.S(10)));
                float lastX = -10;
                for (int i = 0; i < n; i++)
                    if (s[i].Ms < 0)
                    {
                        float bx = p.Left + step * (i + 0.5f) - bw / 2;
                        if (bx - lastX < 0.9f) continue;
                        lastX = bx;
                        g.FillRectangle(red, bx, p.Top, bw, p.Height);
                    }
            }

            // Replies: a line that breaks wherever a ping was dropped
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen pen = new Pen(Theme.Line, 2f * Theme.Scale))
            using (SolidBrush blue = new SolidBrush(Theme.Line))
            {
                pen.LineJoin = LineJoin.Round;
                List<PointF> run = new List<PointF>();
                float r = 2.5f * Theme.Scale;
                int col = -1; float lo = 0, hi = 0;       // when dense: one min/max stroke per pixel column
                bool dense = step < 1f;
                for (int i = 0; i <= n; i++)
                {
                    bool gap = i == n || s[i].Ms < 0;
                    if (!gap)
                    {
                        float px = p.Left + step * (i + 0.5f), py = p.Bottom - (float)p.Height * s[i].Ms / max;
                        if (!dense) run.Add(new PointF(px, py));
                        else if ((int)px != col)
                        {
                            if (col >= 0) AddColumn(run, col, lo, hi);
                            col = (int)px; lo = hi = py;
                        }
                        else { lo = Math.Min(lo, py); hi = Math.Max(hi, py); }
                        continue;
                    }
                    if (dense && col >= 0) AddColumn(run, col, lo, hi);
                    col = -1;
                    if (run.Count > 1) g.DrawLines(pen, run.ToArray());
                    else if (run.Count == 1) g.FillEllipse(blue, run[0].X - r, run[0].Y - r, 2 * r, 2 * r);
                    run.Clear();
                }
            }

            // Time labels
            Rectangle foot = new Rectangle(p.Left, p.Bottom + Theme.S(5), p.Width, Theme.S(18));
            string fmt = s[0].Time.Date == s[n - 1].Time.Date ? "HH:mm:ss" : "dd MMM HH:mm";
            Txt(g, s[0].Time.ToString(fmt), small, Theme.Ink2, foot, F | TextFormatFlags.Left);
            float end = p.Left + step * n;
            if (end - p.Left > Theme.S(170))
                Txt(g, s[n - 1].Time.ToString(fmt), small, Theme.Ink2, new Rectangle(p.Left, foot.Y, (int)(end - p.Left), foot.Height), F | TextFormatFlags.Right);

            // Hover read-out
            if (hoverX >= p.Left && hoverX < p.Right && hoverY >= p.Top - 4 && hoverY <= p.Bottom + 4)
            {
                int i = (int)((hoverX - p.Left) / step);
                if (i < 0 || i >= n) return;
                float cx = p.Left + step * (i + 0.5f);
                using (Pen c = new Pen(Theme.Ink2)) g.DrawLine(c, cx, p.Top, cx, p.Bottom);
                string tip = s[i].Time.ToString("dd MMM HH:mm:ss") + "   " + (s[i].Ms < 0 ? "Dropped: " + s[i].Reason : Theme.Ms(s[i].Ms));
                Size sz = TextRenderer.MeasureText(tip, Font);
                int bw2 = sz.Width + Theme.S(12), bx2 = (int)cx + Theme.S(8);
                if (bx2 + bw2 > p.Right) bx2 = (int)cx - Theme.S(8) - bw2;
                Rectangle box = new Rectangle(Math.Max(p.Left, bx2), p.Top + Theme.S(4), bw2, sz.Height + Theme.S(8));
                g.SmoothingMode = SmoothingMode.None;
                using (SolidBrush b = new SolidBrush(Theme.Ink)) g.FillRectangle(b, box);
                Txt(g, tip, Font, Color.White, box, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

        static void AddColumn(List<PointF> run, int x, float lo, float hi)
        {
            run.Add(new PointF(x, hi));
            if (hi - lo > 0.5f) run.Add(new PointF(x, lo));
        }
    }

    class MainForm : Form
    {
        readonly TextBox host = new TextBox(), name = new TextBox();
        readonly RadioButton constant = new RadioButton(), every = new RadioButton();
        readonly NumericUpDown amount = new NumericUpDown(), timeout = new NumericUpDown();
        readonly ComboBox unit = new ComboBox(), show = new ComboBox();
        readonly Panel list = new Panel();
        readonly Label empty = new Label(), summary = new Label();
        readonly List<Card> cards = new List<Card>();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        static readonly int[] ShowCounts = { 60, 120, 300, 1000, 3600, int.MaxValue };
        bool loading = true;

        static string SettingsFile
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                    Path.Combine("PingMonitor", "settings.txt"));
            }
        }

        public MainForm()
        {
            Text = "Ping Monitor";
            Font = new Font("Segoe UI", 9f);
            BackColor = Theme.Page;
            StartPosition = FormStartPosition.CenterScreen;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Size = new Size(Math.Min(Theme.S(1120), wa.Width), Math.Min(Theme.S(760), wa.Height));
            MinimumSize = new Size(Math.Min(Theme.S(760), wa.Width), Theme.S(420));

            FlowLayoutPanel row1 = Row(), row2 = Row();
            row1.Padding = new Padding(Theme.S(10), Theme.S(8), 0, 0);
            row2.Padding = new Padding(Theme.S(10), 0, 0, Theme.S(8));

            host.Width = Theme.S(270);
            name.Width = Theme.S(170);
            KeyEventHandler enter = delegate(object o, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; AddFromBoxes(); }
            };
            host.KeyDown += enter;
            name.KeyDown += enter;
            Put(row1, Lbl("IP address or host name")); Put(row1, host);
            Put(row1, Lbl("Label (optional)")); Put(row1, name);
            Put(row1, Btn("Add", 70, delegate { AddFromBoxes(); }));
            Put(row1, Btn("Start all", 80, delegate { foreach (Card c in cards) c.Device.Start(); }));
            Put(row1, Btn("Stop all", 80, delegate { foreach (Card c in cards) c.Device.Stop(); }));
            Put(row1, Btn("Reset all", 80, delegate { foreach (Card c in cards) c.Device.Reset(); }));

            constant.Text = "Constant (every second)"; constant.AutoSize = true; constant.Checked = true;
            every.Text = "Every"; every.AutoSize = true;
            amount.DecimalPlaces = 1; amount.Minimum = 0.2m; amount.Maximum = 999; amount.Value = 10; amount.Width = Theme.S(62);
            unit.DropDownStyle = ComboBoxStyle.DropDownList; unit.Width = Theme.S(84);
            unit.Items.AddRange(new object[] { "seconds", "minutes", "hours" }); unit.SelectedIndex = 0;
            timeout.Minimum = 100; timeout.Maximum = 30000; timeout.Increment = 100; timeout.Value = 2000; timeout.Width = Theme.S(70);
            show.DropDownStyle = ComboBoxStyle.DropDownList; show.Width = Theme.S(120);
            show.Items.AddRange(new object[] { "last 60 pings", "last 120 pings", "last 300 pings", "last 1,000 pings", "last 3,600 pings", "all pings" });
            show.SelectedIndex = 1;
            Put(row2, Lbl("Ping")); Put(row2, constant); Put(row2, every); Put(row2, amount); Put(row2, unit);
            Put(row2, Lbl("   Timeout (ms)")); Put(row2, timeout);
            Put(row2, Lbl("   Graph shows")); Put(row2, show);
            Put(row2, Btn("Export CSV", 95, delegate { Export(); }));

            EventHandler changed = delegate { Apply(); };
            constant.CheckedChanged += changed; amount.ValueChanged += changed; unit.SelectedIndexChanged += changed;
            timeout.ValueChanged += changed; show.SelectedIndexChanged += changed;

            list.Dock = DockStyle.Fill;
            list.AutoScroll = true;
            list.Resize += delegate { Arrange(); };
            empty.Text = "Enter an IP address or host name above and press Add.\nTo add several at once, separate them with commas.";
            empty.ForeColor = Theme.Ink2;
            empty.TextAlign = ContentAlignment.MiddleCenter;
            empty.Dock = DockStyle.Fill;
            list.Controls.Add(empty);

            summary.Dock = DockStyle.Bottom;
            summary.Height = Theme.S(28);
            summary.BackColor = Theme.Surface;
            summary.TextAlign = ContentAlignment.MiddleLeft;
            summary.Padding = new Padding(Theme.S(10), 0, 0, 0);

            Controls.Add(list);
            Controls.Add(summary);
            Controls.Add(row2);
            Controls.Add(row1);

            LoadSettings();
            loading = false;
            Apply();
            timer.Interval = 200;
            timer.Tick += delegate { RefreshAll(); };
            timer.Start();
            RefreshAll();
            ActiveControl = host;
        }

        FlowLayoutPanel Row()
        {
            FlowLayoutPanel f = new FlowLayoutPanel();
            f.Dock = DockStyle.Top;
            f.AutoSize = true;
            f.BackColor = Theme.Surface;
            return f;
        }

        void Put(FlowLayoutPanel f, Control c)
        {
            c.Anchor = AnchorStyles.Left;    // centres each control vertically on its row
            c.Margin = new Padding(Theme.S(3), Theme.S(4), Theme.S(5), Theme.S(4));
            f.Controls.Add(c);
        }

        Label Lbl(string t) { Label l = new Label(); l.Text = t; l.AutoSize = true; return l; }

        Button Btn(string t, int w, EventHandler click)
        {
            Button b = new Button();
            b.Text = t; b.Size = new Size(Theme.S(w), Theme.S(27)); b.FlatStyle = FlatStyle.System;
            b.Click += click;
            return b;
        }

        // Accepts "10.0.0.1", "cam01.site.local", "https://nvr/login" and lists of them.
        static string Clean(string s)
        {
            s = s.Trim();
            int i = s.IndexOf("://", StringComparison.Ordinal);
            if (i >= 0) s = s.Substring(i + 3);
            i = s.IndexOf('/');
            if (i >= 0) s = s.Substring(0, i);
            return s.Trim('[', ']');
        }

        void AddFromBoxes()
        {
            string[] parts = host.Text.Split(new char[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            List<string> invalid = new List<string>();
            foreach (string part in parts)
            {
                string h = Clean(part);
                if (Uri.CheckHostName(h) == UriHostNameType.Unknown || IsBadIp(h)) { invalid.Add(part); continue; }
                Card c = AddDevice(h, parts.Length == 1 ? name.Text.Trim() : "");
                if (c != null) c.Device.Start();
            }
            Save();
            host.Text = string.Join(", ", invalid.ToArray());
            if (invalid.Count == 0) name.Text = "";
            host.Focus();
            if (invalid.Count > 0)
                MessageBox.Show(this, "Not a valid IP address or host name:\n\n" + string.Join("\n", invalid.ToArray()), Text,
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // Catches typos such as 192.168.1.300 or 192.168.1, which would otherwise be treated as names.
        static bool IsBadIp(string h)
        {
            foreach (char c in h) if (!char.IsDigit(c) && c != '.') return false;
            IPAddress a;
            return h.Split(new char[] { '.' }).Length != 4 || !IPAddress.TryParse(h, out a);
        }

        Card AddDevice(string h, string label)
        {
            foreach (Card x in cards)
                if (string.Equals(x.Device.Host, h, StringComparison.OrdinalIgnoreCase)) return null;
            Card c = new Card(new Device(h, label));
            c.RemoveClicked += delegate
            {
                c.Device.Close();
                cards.Remove(c);
                list.Controls.Remove(c);
                // Disposed after the button's own click handler has finished.
                BeginInvoke(new MethodInvoker(delegate { c.Dispose(); }));
                Arrange(); Save(); RefreshAll();
            };
            c.ShowLast = ShowCounts[show.SelectedIndex];
            cards.Add(c);
            list.Controls.Add(c);
            Arrange();
            return c;
        }

        void Arrange()
        {
            empty.Visible = cards.Count == 0;
            if (cards.Count == 0) return;
            int m = Theme.S(10), h = Theme.S(174);
            int cols = list.Width > Theme.S(1500) ? 2 : 1;
            int rows = (cards.Count + cols - 1) / cols;
            bool bar = rows * (h + m) + m > list.Height;
            int w = (list.Width - (bar ? SystemInformation.VerticalScrollBarWidth : 0) - m * (cols + 1)) / cols;
            Point o = list.AutoScrollPosition;
            list.SuspendLayout();
            for (int i = 0; i < cards.Count; i++)
                cards[i].SetBounds(o.X + m + (i % cols) * (w + m), o.Y + m + (i / cols) * (h + m), w, h);
            list.AutoScrollMinSize = new Size(0, rows * (h + m) + m);
            list.ResumeLayout();
        }

        void Apply()
        {
            if (loading) return;
            amount.Enabled = unit.Enabled = every.Checked;
            decimal mult = unit.SelectedIndex == 0 ? 1000m : unit.SelectedIndex == 1 ? 60000m : 3600000m;
            Device.IntervalMs = constant.Checked ? 1000 : (int)Math.Min(amount.Value * mult, 2000000000m);
            Device.TimeoutMs = (int)timeout.Value;
            foreach (Card c in cards)
            {
                c.Device.IntervalChanged();
                c.ShowLast = ShowCounts[show.SelectedIndex];
                c.Invalidate();
            }
            Save();
        }

        void RefreshAll()
        {
            int up = 0, down = 0; long dropped = 0;
            foreach (Card c in cards)
            {
                c.Tick();
                Stats s = c.Device.GetStats();
                dropped += s.Dropped;
                if (!c.Device.Running || s.Sent == 0) continue;
                if (s.DropsInARow > 0) down++; else up++;
            }
            string t = cards.Count + (cards.Count == 1 ? " device" : " devices") + "     " + up + " replying     " + down +
                       " not replying     " + dropped.ToString("N0") + " dropped in total";
            if (summary.Text != t) summary.Text = t;
        }

        static string Csv(string s) { return "\"" + (s ?? "").Replace("\"", "\"\"") + "\""; }

        void Export()
        {
            if (cards.Count == 0) return;
            using (SaveFileDialog d = new SaveFileDialog())
            {
                d.Filter = "CSV file (*.csv)|*.csv";
                d.FileName = "Ping log " + DateTime.Now.ToString("yyyy-MM-dd HHmm") + ".csv";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    using (StreamWriter w = new StreamWriter(d.FileName, false, new UTF8Encoding(true)))
                    {
                        w.WriteLine("Label,Host,Time,Result,Reply ms,Reason");
                        foreach (Card c in cards)
                            foreach (Sample s in c.Device.GetSamples(int.MaxValue))
                                w.WriteLine(Csv(c.Device.Name) + "," + Csv(c.Device.Host) + "," +
                                    s.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "," +
                                    (s.Ms < 0 ? "Dropped,," + Csv(s.Reason) : "Reply," + s.Ms + ","));
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Could not save the file.\n\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        void Save()
        {
            if (loading) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile));
                List<string> lines = new List<string>();
                lines.Add(string.Join("\t", new string[] { "settings", every.Checked ? "1" : "0",
                    amount.Value.ToString(CultureInfo.InvariantCulture), unit.SelectedIndex.ToString(),
                    ((int)timeout.Value).ToString(), show.SelectedIndex.ToString() }));
                foreach (Card c in cards) lines.Add("device\t" + c.Device.Host + "\t" + c.Device.Name.Replace('\t', ' '));
                File.WriteAllLines(SettingsFile, lines.ToArray());
            }
            catch (Exception) { }   // the list just won't be remembered
        }

        void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsFile)) return;
                foreach (string line in File.ReadAllLines(SettingsFile))
                {
                    string[] p = line.Split(new char[] { '\t' });
                    if (p[0] == "device" && p.Length >= 3) AddDevice(p[1], p[2]);
                    else if (p[0] == "settings" && p.Length >= 6)
                    {
                        every.Checked = p[1] == "1";
                        constant.Checked = !every.Checked;
                        amount.Value = decimal.Parse(p[2], CultureInfo.InvariantCulture);
                        unit.SelectedIndex = int.Parse(p[3]);
                        timeout.Value = int.Parse(p[4]);
                        show.SelectedIndex = int.Parse(p[5]);
                    }
                }
                foreach (Card c in cards) c.ShowLast = ShowCounts[show.SelectedIndex];
            }
            catch (Exception) { }   // damaged settings: carry on with what loaded
        }

        [STAThread]
        static void Main()
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object o, ThreadExceptionEventArgs e) { ShowError(e.Exception); };
            try { Launch(); }
            catch (Exception ex) { ShowError(ex); }
        }

        static void Launch()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) Theme.Scale = g.DpiX / 96f;
            Application.Run(new MainForm());
        }

        static void ShowError(Exception ex)
        {
            MessageBox.Show("Ping Monitor hit a problem:\n\n" + ex, "Ping Monitor", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
