using System.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace GITLIBSetup
{
    static class Program
    {
        public static bool Silent, Update, Uninstall;

        [STAThread]
        static void Main(string[] args)
        {
            foreach (var a in args)
            {
                var x = a.ToLowerInvariant();
                if (x == "/s" || x == "/silent" || x == "-s") Silent = true;
                else if (x == "/update") Update = true;
                else if (x == "/uninstall") Uninstall = true;
            }
#if UNINSTALLER
            Uninstall = true;   // Uninstall.exe only removes the app
#elif UPDATER
            Update = true;      // GITLIB-Updater.exe only updates the app
#endif
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)12288; }
            catch { try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { } }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (Uninstall && Path.GetFileName(Application.ExecutablePath).ToLowerInvariant() == "uninstall.exe")
            {
                // Run a temporary copy so the installed folder can be deleted.
                string tmp = Path.Combine(Path.GetTempPath(), "GITLIB-Uninstall-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".exe");
                try
                {
                    File.Copy(Application.ExecutablePath, tmp, true);
                    Process.Start(new ProcessStartInfo(tmp, "/uninstall /dir \"" + Path.GetDirectoryName(Application.ExecutablePath) + "\"") { UseShellExecute = false });
                    return;
                }
                catch { }
            }
            Application.Run(new SetupForm(args));
        }
    }

    static class Core
    {
        public const string AppName = "GITLIB";
        public const string Exe = "GITLIB.exe";
        public const string UninstKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\GITLIB";

        public static string Version()
        {
            try
            {
                string v = FileVersionInfo.GetVersionInfo(Application.ExecutablePath).ProductVersion ?? "0";
                int i = v.IndexOf('+'); if (i > 0) v = v.Substring(0, i);
                return v;
            }
            catch { return "0"; }
        }

        public static string DefaultDir()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppName);
        }

        public static string ExistingDir()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(UninstKey))
                {
                    var v = k == null ? null : k.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrEmpty(v)) return v;
                }
            }
            catch { }
            return null;
        }

        public static void KillApp()
        {
            int me = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcessesByName("GITLIB").Concat(Process.GetProcessesByName("GitHubLib")).ToArray())
            {
                try
                {
                    if (p.Id == me) continue;
                    try { p.CloseMainWindow(); } catch { }
                    if (!p.WaitForExit(4000)) { p.Kill(); p.WaitForExit(4000); }
                }
                catch { }
            }
        }

        public static bool HasWebView2()
        {
            string g = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
            string[] paths = {
                @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\" + g,
                @"SOFTWARE\Microsoft\EdgeUpdate\Clients\" + g };
            foreach (var p in paths)
            {
                foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
                {
                    try
                    {
                        using (var k = root.OpenSubKey(p))
                        {
                            var v = k == null ? null : k.GetValue("pv") as string;
                            if (!string.IsNullOrEmpty(v) && v != "0.0.0.0") return true;
                        }
                    }
                    catch { }
                }
            }
            return false;
        }

        public static void MakeShortcut(string lnk, string target, string workDir)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            object sh = Activator.CreateInstance(t);
            object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
            Type st = sc.GetType();
            st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
            st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workDir });
            st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { target + ",0" });
            st.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { AppName });
            st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
        }

        [DllImport("shell32.dll")] static extern void SHChangeNotify(int evt, uint flags, IntPtr a, IntPtr b);
        /// <summary>Makes Explorer reload icons so the new app icon shows on shortcuts, taskbar and Start right after an update.</summary>
        public static void RefreshIcons()
        {
            try { SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); } catch { }
            try { Process.Start(new ProcessStartInfo("ie4uinit.exe", "-show") { UseShellExecute = false, CreateNoWindow = true }); } catch { }
        }

        /// <summary>Adds "Push with GITLIB" to the Explorer right-click menu (current user). The app also keeps it up to date by itself.</summary>
        public static void RegisterShell(string exe)
        {
            try
            {
                if (File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GITLIB", "noshell"))) return;
                foreach (var root in new[] { "*", "Directory", @"Directory\Background", "Drive" })
                {
                    string b = @"Software\Classes\" + root + @"\shell\GITLIB.Push";
                    using (var k = Registry.CurrentUser.CreateSubKey(b))
                    {
                        k.SetValue("", "Push with GITLIB");
                        k.SetValue("Icon", "\"" + exe + "\",0");
                        k.SetValue("MultiSelectModel", "Player");
                    }
                    using (var c = Registry.CurrentUser.CreateSubKey(b + @"\command")) c.SetValue("", "\"" + exe + "\" --push \"" + (root.EndsWith("Background") ? "%V" : "%1") + "\"");
                }
            }
            catch { }
        }
        public static void UnregisterShell()
        {
            foreach (var root in new[] { "*", "Directory", @"Directory\Background", "Drive" })
                try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\" + root + @"\shell\GITLIB.Push", false); } catch { }
        }

        public static string StartMenuLnk()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk");
        }
        public static string DesktopLnk()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk");
        }
    }

    public class SetupForm : Form
    {
        // ----- palette (same as the app) -----
        static readonly Color BG = Color.FromArgb(1, 4, 9), PANEL = Color.FromArgb(22, 27, 34), BORDER = Color.FromArgb(48, 54, 61);
        static readonly Color TXT = Color.FromArgb(230, 237, 243), MUTED = Color.FromArgb(139, 148, 158);
        static readonly Color ACC = Color.FromArgb(56, 139, 253), GREEN = Color.FromArgb(46, 160, 67), RED = Color.FromArgb(248, 81, 73);

        enum Page { Welcome, Installing, Done, Error, UnWelcome, UnWorking, UnDone }
        Page page = Page.Welcome;

        class Btn { public Rectangle R; public string Text; public bool Primary, Danger, Ok; public Action Click; public float Hov; public bool Over; }
        class Chk { public Rectangle R; public string Text; public bool On; }
        readonly List<Btn> btns = new List<Btn>();
        readonly List<Chk> chks = new List<Chk>();
        Btn chgBtn;

        readonly Image logoFull, logoMask;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 15 };
        readonly Stopwatch clock = Stopwatch.StartNew();
        double pageT0; // time the current page started
        string installDir, errorText = "", status = "";
        volatile int progTarget; float progShown;
        volatile bool workDone, workFailed;
        bool desktopIcon = true, launchAfter = true, eraseData;
        string uninstDirArg;
        Point dragFrom; bool dragging;
        Rectangle closeR = new Rectangle(0, 0, 0, 0); bool closeOver;

        const int W = 780, H = 500;
        const int RADIUS = 8;
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
        [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
        [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int corner = 3; bool nat = DwmSetWindowAttribute(Handle, 33, ref corner, 4) == 0;
                if (nat) { int col = 0x00090401; DwmSetWindowAttribute(Handle, 34, ref col, 4); }
                else SetWindowRgn(Handle, CreateRoundRectRgn(0, 0, W + 1, H + 1, RADIUS * 2, RADIUS * 2), true);
            }
            catch { }
        }

        public SetupForm(string[] args)
        {
            for (int i = 0; i < args.Length - 1; i++) if (args[i].ToLowerInvariant() == "/dir") uninstDirArg = args[i + 1];
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(W, H);
            BackColor = BG;
            Text = Program.Uninstall ? "GITLIB Uninstall" : Program.Update ? "GITLIB Updater" : "GITLIB Setup";
            ShowInTaskbar = true;
            try { using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico")) Icon = new Icon(s); } catch { }
            logoFull = LoadImg("logo_full.png"); logoMask = LoadImg("logo_mask.png");
            closeR = new Rectangle(W - 46, 0, 46, 36);

            installDir = Core.ExistingDir() ?? Core.DefaultDir();
            if (Program.Uninstall) { if (uninstDirArg != null) installDir = uninstDirArg; page = Page.UnWelcome; }
            timer.Tick += delegate { Tick(); };
            timer.Start();
            Shown += delegate { BuildPage(); if ((Program.Silent || Program.Update) && !Program.Uninstall) { StartInstall(); } };
            MouseMove += OnMove; MouseDown += OnDown; MouseUp += OnUp; MouseLeave += delegate { foreach (var b in btns) b.Over = false; };
            Paint += OnPaintAll;
        }

        static Image LoadImg(string n)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(n)) return new Bitmap(s);
        }

        double Now { get { return clock.Elapsed.TotalMilliseconds; } }
        double PT { get { return Now - pageT0; } }
        static float Cl(double x) { return (float)Math.Max(0, Math.Min(1, x)); }
        static float EO(float t) { return 1 - (float)Math.Pow(1 - t, 3); }
        static float EIO(float t) { return t < .5f ? 4 * t * t * t : 1 - (float)Math.Pow(-2 * t + 2, 3) / 2; }

        void SetPage(Page p) { page = p; pageT0 = Now; BuildPage(); }

        // ----------------------------------------------------------------- layout
        void BuildPage()
        {
            btns.Clear(); chks.Clear(); chgBtn = null;
            int cx = W / 2;
            switch (page)
            {
                case Page.Welcome:
                    chgBtn = new Btn { R = new Rectangle(W - 150, 352, 90, 34), Text = "Change", Click = ChooseDir };
                    btns.Add(chgBtn);
                    chks.Add(new Chk { R = new Rectangle(90, 398, 300, 24), Text = "Create a desktop shortcut", On = desktopIcon });
                    btns.Add(new Btn { R = new Rectangle(cx - 130, 438, 260, 46), Text = Core.ExistingDir() != null ? "Update" : "Install", Primary = true, Ok = Core.ExistingDir() != null, Click = StartInstall });
                    break;
                case Page.Done:
                    chks.Add(new Chk { R = new Rectangle(cx - 100, 372, 220, 24), Text = "Launch GITLIB", On = launchAfter });
                    btns.Add(new Btn { R = new Rectangle(cx - 130, 438, 260, 46), Text = "Finish", Primary = true, Ok = true, Click = Finish });
                    break;
                case Page.Error:
                    btns.Add(new Btn { R = new Rectangle(cx - 130, 438, 260, 46), Text = "Close", Click = delegate { Close(); } });
                    break;
                case Page.UnWelcome:
                    chks.Add(new Chk { R = new Rectangle(cx - 190, 372, 400, 24), Text = "Also erase saved accounts and settings", On = eraseData });
                    btns.Add(new Btn { R = new Rectangle(cx - 130, 438, 126, 46), Text = "Cancel", Click = delegate { Close(); } });
                    btns.Add(new Btn { R = new Rectangle(cx + 4, 438, 126, 46), Text = "Uninstall", Danger = true, Click = StartUninstall });
                    break;
                case Page.UnDone:
                    btns.Add(new Btn { R = new Rectangle(cx - 130, 438, 260, 46), Text = "Close", Primary = true, Ok = true, Click = delegate { Close(); } });
                    break;
            }
            Invalidate();
        }

        void ChooseDir()
        {
            using (var d = new FolderBrowserDialog())
            {
                d.Description = "Choose where to install GITLIB";
                d.SelectedPath = installDir;
                if (d.ShowDialog(this) == DialogResult.OK)
                {
                    string p = d.SelectedPath;
                    if (!Path.GetFileName(p.TrimEnd('\\')).Equals(Core.AppName, StringComparison.OrdinalIgnoreCase)) p = Path.Combine(p, Core.AppName);
                    installDir = p; Invalidate();
                }
            }
        }

        // ----------------------------------------------------------------- input
        void OnMove(object s, MouseEventArgs e)
        {
            if (dragging) { Location = new Point(Location.X + e.X - dragFrom.X, Location.Y + e.Y - dragFrom.Y); return; }
            bool hand = false;
            foreach (var b in btns) { b.Over = b.R.Contains(e.Location); hand |= b.Over; }
            foreach (var c in chks) hand |= c.R.Contains(e.Location);
            bool co = closeR.Contains(e.Location); if (co != closeOver) closeOver = co; hand |= co;
            Cursor = hand ? Cursors.Hand : Cursors.Default;
        }
        void OnDown(object s, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (closeR.Contains(e.Location)) { if (page != Page.Installing && page != Page.UnWorking) Close(); return; }
            if (UiAlpha() < .6f) return;
            foreach (var b in btns) if (b.R.Contains(e.Location) && b.Click != null) { b.Click(); return; }
            foreach (var c in chks) if (c.R.Contains(e.Location))
                {
                    c.On = !c.On;
                    if (page == Page.Welcome) desktopIcon = c.On; else if (page == Page.Done) launchAfter = c.On; else if (page == Page.UnWelcome) eraseData = c.On;
                    return;
                }
            if (e.Y < 200) { dragging = true; dragFrom = e.Location; Capture = true; }
        }
        void OnUp(object s, MouseEventArgs e) { dragging = false; Capture = false; }

        // ----------------------------------------------------------------- animation clock
        void Tick()
        {
            foreach (var b in btns) { float t = b.Over ? 1 : 0; b.Hov += (t - b.Hov) * .22f; }
            if (page == Page.Installing || page == Page.UnWorking)
            {
                progShown += (progTarget - progShown) * .10f;
                if (workDone && progShown > 99.0f)
                {
                    progShown = 100;
                    workDone = false;
                    if (page == Page.Installing) { if (Program.Update) {
#if UPDATER
                        Close();
#else
                        FinishNow();
#endif
                    } else if (Program.Silent) Close(); else SetPage(Page.Done); }
                    else SetPage(Page.UnDone);
                }
                if (workFailed) { workFailed = false; SetPage(Page.Error); }
            }
            Invalidate();
        }

        // 0..1 how visible the UI below the logo is (intro on first page, quick fade on later pages)
        float UiAlpha()
        {
            if (page == Page.Welcome || page == Page.UnWelcome) return EO(Cl((Now - 1500) / 400.0));
            return EO(Cl(PT / 350.0));
        }

        // ----------------------------------------------------------------- painting
        static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath(); float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90); p.CloseFigure();
            return p;
        }
        static Color A(Color c, float a) { return Color.FromArgb((int)(255 * Cl(a)), c.R, c.G, c.B); }

        void OnPaintAll(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias; g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(BG);

            double t = Now; // intro timeline is in ms since start (shared with the app's 2s splash)
            DrawBackdrop(g, t);

            // logo block
            
            bool introDone = (page != Page.Welcome && page != Page.UnWelcome) || t > 1750;
            float logoSize = 185; float lx = W / 2f, ly = 128; // fixed centre: the same spot where the app icon sits
            float lift = 0; // logo stays put, UI fades in beneath
            DrawLogo(g, lx, ly + lift, logoSize, introDone ? 5000 : t);

            // title
            float tt = introDone ? 1 : EO(Cl((t - 760) / 420.0));
            float pulse = 0;
            using (var f = new Font("Segoe UI", 34f, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                string title = Program.Uninstall ? "Uninstall" : "GITLIB";
                var sz = g.MeasureString(title, f);
                float tx = W / 2f - sz.Width / 2, ty = 232 + (1 - tt) * 14;
                if (pulse > 0.01f) using (var gb = new SolidBrush(Color.FromArgb((int)(70 * pulse), 130, 185, 255)))
                    { for (int i = 1; i <= 3; i++) g.DrawString(title, f, gb, tx - i * 1.5f, ty); for (int i = 1; i <= 3; i++) g.DrawString(title, f, gb, tx + i * 1.5f, ty); }
                using (var br = new SolidBrush(A(Color.FromArgb(234, 242, 255), tt))) g.DrawString(title, f, br, tx, ty);
            }

            float ui = UiAlpha();
            DrawPage(g, ui);

            // close button + border
            using (var gp = Round(new RectangleF(0, 0, W - 1, H - 1), RADIUS)) using (var p = new Pen(BORDER)) g.DrawPath(p, gp);
            if (closeOver) using (var br = new SolidBrush(Color.FromArgb(200, 229, 72, 77))) g.FillRectangle(br, closeR.X, 1, closeR.Width - 1, closeR.Height);
            using (var p = new Pen(closeOver ? Color.White : MUTED, 1.3f))
            {
                float cx2 = closeR.X + closeR.Width / 2f, cy = closeR.Y + closeR.Height / 2f;
                g.DrawLine(p, cx2 - 5, cy - 5, cx2 + 5, cy + 5); g.DrawLine(p, cx2 + 5, cy - 5, cx2 - 5, cy + 5);
            }
        }

        void DrawBackdrop(Graphics g, double t)
        {
            float a = EO(Cl(t / 900.0));
            float br = 0.85f + 0.15f * (float)Math.Sin(t / 1400.0);
            var r = new RectangleF(W * 0.5f - 420, 20 - 120, 840, 520);
            using (var gp = new GraphicsPath())
            {
                gp.AddEllipse(r);
                using (var pg = new PathGradientBrush(gp))
                {
                    pg.CenterColor = Color.FromArgb((int)(34 * a * br), 88, 166, 255);
                    pg.SurroundColors = new[] { Color.FromArgb(0, 88, 166, 255) };
                    pg.CenterPoint = new PointF(W / 2f, 130);
                    g.FillPath(pg, gp);
                }
            }
            var r2 = new RectangleF(W * 0.62f - 300, 230 - 160, 600, 360);
            using (var gp = new GraphicsPath())
            {
                gp.AddEllipse(r2);
                using (var pg = new PathGradientBrush(gp))
                {
                    pg.CenterColor = Color.FromArgb((int)(16 * a), 225, 238, 255);
                    pg.SurroundColors = new[] { Color.FromArgb(0, 225, 238, 255) };
                    g.FillPath(pg, gp);
                }
            }
        }

        // Four coloured blocks fly in from the corners (fading out of a blur), lock into the GitHub shape, then pulse blue -> white.
        void DrawLogo(Graphics g, float cx, float cy, float size, double t)
        {
            // Loading look = the app's loader: the cat itself pulses (scale .84 -> 1.08, opacity .6 -> 1, blue glow), 1.3s loop
            bool loading = page == Page.Installing || page == Page.UnWorking;
            float cA = 1f, cF = 0f;
            if (loading)
            {
                cF = (float)(0.5 - 0.5 * Math.Cos(((Now % 1300.0) / 1300.0) * 2 * Math.PI));
                size *= 0.97f + 0.06f * cF; cA = 0.75f + 0.25f * cF;
            }
            float unit = size / 36f; // the logo spans ~36 units
            var st = g.Save();
            g.TranslateTransform(cx, cy);
            g.ScaleTransform(unit, unit);
            g.TranslateTransform(-12, -12);
            g.RotateTransform(-14, MatrixOrder.Prepend); // rotation about (12,12) because of the translate above

            float[][] from = { new float[] { -5, -5 }, new float[] { 5, -5 }, new float[] { -5, 5 }, new float[] { 5, 5 } };
            // same four round pieces as the app loader: quarter discs, centre of each piece at the middle, 2.3 unit gap
            float[][] ctr = { new float[] { 11.35f, 11.35f }, new float[] { 12.65f, 11.35f }, new float[] { 11.35f, 12.65f }, new float[] { 12.65f, 12.65f } };
            float[] start = { 180, 270, 90, 0 };
            Color[] cols = { Color.FromArgb(0xF2, 0x50, 0x22), Color.FromArgb(0x7F, 0xBA, 0x00), Color.FromArgb(0x00, 0xA4, 0xEF), Color.FromArgb(0xFF, 0xB9, 0x00) };
            float q = EIO(Cl((t - 760) / 300.0));
            for (int i = 0; i < 4; i++)
            {
                float p = EO(Cl((t - i * 60) / 640.0));
                float al = Cl(p * 2) * (1 - q);
                if (al <= 0.003f) continue;
                float ox = from[i][0] * (1 - p), oy = from[i][1] * (1 - p);
                float blur = (1 - p) * 4.4f; // soft halo emulates the blur-in
                const float R = 11.35f;
                if (blur > 0.2f)
                {
                    for (int k = 3; k >= 1; k--)
                    {
                        float ex = blur * k / 3f;
                        using (var b = new SolidBrush(A(cols[i], al * 0.18f)))
                            g.FillPie(b, ctr[i][0] + ox - R - ex, ctr[i][1] + oy - R - ex, 2 * (R + ex), 2 * (R + ex), start[i], 90);
                    }
                }
                using (var b = new SolidBrush(A(cols[i], al)))
                    g.FillPie(b, ctr[i][0] + ox - R, ctr[i][1] + oy - R, 2 * R, 2 * R, start[i], 90);
            }
            g.Restore(st);

            float u = size / 520f * 52f * 10f / 10f; // image is 520px for 52 units
            var dest = new RectangleF(cx - 26 * unit + 0, cy - 26 * unit + 0, 52 * unit, 52 * unit);
            // full image is centred on (12,12) unit == viewBox -14..38 -> centre (12,12)
            dest = new RectangleF(cx - 26 * unit, cy - 26 * unit, 52 * unit, 52 * unit);
            if (loading && cF > 0.01f)
            {
                var gr0 = new RectangleF(cx - size * 0.75f, cy - size * 0.75f, size * 1.5f, size * 1.5f);
                using (var gp = new GraphicsPath())
                {
                    gp.AddEllipse(gr0);
                    using (var pg = new PathGradientBrush(gp))
                    {
                        pg.CenterColor = Color.FromArgb((int)(120 * cF), 56, 139, 253);
                        pg.SurroundColors = new[] { Color.FromArgb(0, 56, 139, 253) };
                        g.FillPath(pg, gp);
                    }
                }
            }
            if (q > 0.003f) DrawAlpha(g, logoFull, dest, q * cA);

            float pw = (float)Math.Sin(Cl((t - 1060) / 620.0) * Math.PI);
            if (pw > 0.003f)
            {
                // blue -> white glow behind and an overlay on the shape
                var gr = new RectangleF(cx - 120, cy - 120, 240, 240);
                using (var gp = new GraphicsPath())
                {
                    gp.AddEllipse(gr);
                    using (var pg = new PathGradientBrush(gp))
                    {
                        pg.CenterColor = Color.FromArgb((int)(150 * pw), 170, 210, 255);
                        pg.SurroundColors = new[] { Color.FromArgb(0, 80, 150, 255) };
                        g.FillPath(pg, gp);
                    }
                }
                int rr2 = (int)(61 + (255 - 61) * pw), gg = (int)(139 + (255 - 139) * pw), bb = (int)(253 + (255 - 253) * pw);
                DrawTint(g, logoMask, dest, Color.FromArgb(rr2, gg, bb), .88f * pw);
            }
            // soft idle breathing once the intro is done
            if (t >= 1750 && (page == Page.Welcome || page == Page.UnWelcome))
            {
                float br = (float)(0.5 + 0.5 * Math.Sin(Now / 900.0));
                DrawTint(g, logoMask, dest, Color.FromArgb(150, 200, 255), .10f * br);
            }
        }

        static void DrawAlpha(Graphics g, Image img, RectangleF dest, float a)
        {
            var cm = new ColorMatrix { Matrix33 = Cl(a) };
            using (var ia = new ImageAttributes())
            {
                ia.SetColorMatrix(cm);
                g.DrawImage(img, Rectangle.Round(dest), 0, 0, img.Width, img.Height, GraphicsUnit.Pixel, ia);
            }
        }
        static void DrawTint(Graphics g, Image mask, RectangleF dest, Color c, float a)
        {
            var cm = new ColorMatrix(new float[][] {
                new float[] {0,0,0,0,0}, new float[] {0,0,0,0,0}, new float[] {0,0,0,0,0},
                new float[] {0,0,0,Cl(a),0}, new float[] {c.R/255f, c.G/255f, c.B/255f, 0, 1} });
            using (var ia = new ImageAttributes())
            {
                ia.SetColorMatrix(cm);
                g.DrawImage(mask, Rectangle.Round(dest), 0, 0, mask.Width, mask.Height, GraphicsUnit.Pixel, ia);
            }
        }

        void Txt(Graphics g, string s, float size, Color c, float cx, float y, FontStyle st = FontStyle.Regular, float maxW = 600)
        {
            using (var f = new Font("Segoe UI", size, st, GraphicsUnit.Pixel))
            using (var br = new SolidBrush(c))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
                g.DrawString(s, f, br, new RectangleF(cx - maxW / 2, y, maxW, size * 3.2f), sf);
        }

        void DrawPage(Graphics g, float ui)
        {
            int cx = W / 2;
            float sh = (1 - ui) * 10;
            switch (page)
            {
                case Page.Welcome:
                    {
                        string a1 = Program.Update ? "Updater" : "Setup", a2 = "   ·   Version " + Core.Version();
                        using (var f = new Font("Segoe UI", 14f, FontStyle.Bold, GraphicsUnit.Pixel))
                        using (var f2 = new Font("Segoe UI", 14f, GraphicsUnit.Pixel))
                        {
                            float w1 = g.MeasureString(a1, f, 400, StringFormat.GenericTypographic).Width, w2 = g.MeasureString(a2, f2, 400, StringFormat.GenericTypographic).Width;
                            float x0 = cx - (w1 + w2) / 2;
                            using (var b1 = new SolidBrush(A(ACC, ui))) g.DrawString(a1, f, b1, x0, 272 + sh, StringFormat.GenericTypographic);
                            using (var b2 = new SolidBrush(A(MUTED, ui))) g.DrawString(a2, f2, b2, x0 + w1, 272 + sh, StringFormat.GenericTypographic);
                        }
                    }
                    Txt(g, "Push ZIPs and folders to GitHub, browse every Release and Artifact,\nand manage your repositories. Fast, on your desktop.", 15, A(TXT, ui * .9f), cx, 296 + sh, FontStyle.Regular, 640);
                    DrawPathRow(g, ui);
                    break;
                case Page.Installing:
                    Txt(g, Program.Update ? "Updating GITLIB" : "Installing GITLIB", 18, A(TXT, ui), cx, 286, FontStyle.Bold);
                    Txt(g, status, 13.5f, A(MUTED, ui), cx, 316);
                    DrawBar(g, ui, ACC);
                    break;
                case Page.Done:
                    DrawCheck(g, cx, 318, GREEN, EO(Cl(PT / 600.0)));
                    Txt(g, Program.Update ? "GITLIB is up to date" : "GITLIB is ready", 18, A(TXT, ui), cx, 336, FontStyle.Bold);
                    break;
                case Page.Error:
                    Txt(g, "Something went wrong", 18, A(RED, ui), cx, 290, FontStyle.Bold);
                    Txt(g, errorText, 13, A(MUTED, ui), cx, 324, FontStyle.Regular, 660);
                    break;
                case Page.UnWelcome:
                    Txt(g, "Remove GITLIB from this computer?", 17, A(TXT, ui), cx, 290 + sh, FontStyle.Bold);
                    Txt(g, installDir, 12.5f, A(MUTED, ui), cx, 322 + sh, FontStyle.Regular, 680);
                    break;
                case Page.UnWorking:
                    Txt(g, "Uninstalling", 18, A(TXT, ui), cx, 286, FontStyle.Bold);
                    Txt(g, status, 13.5f, A(MUTED, ui), cx, 316);
                    DrawBar(g, ui, RED);
                    break;
                case Page.UnDone:
                    DrawCheck(g, cx, 318, GREEN, EO(Cl(PT / 600.0)));
                    Txt(g, "GITLIB was removed", 18, A(TXT, ui), cx, 336, FontStyle.Bold);
                    break;
            }
            foreach (var c in chks) DrawChk(g, c, ui);
            foreach (var b in btns) DrawBtn(g, b, ui);
        }

        void DrawPathRow(Graphics g, float ui)
        {
            var r = new RectangleF(70, 352, W - 140 - 100, 34);
            using (var gp = Round(r, 8)) { using (var b = new SolidBrush(A(PANEL, ui))) g.FillPath(b, gp); using (var p = new Pen(A(BORDER, ui))) g.DrawPath(p, gp); }
            using (var f = new Font("Consolas", 13f, GraphicsUnit.Pixel)) using (var br = new SolidBrush(A(TXT, ui)))
            using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisPath, FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center })
                g.DrawString(installDir, f, br, new RectangleF(r.X + 12, r.Y, r.Width - 24, r.Height), sf);
            if (chgBtn != null) chgBtn.R = new Rectangle((int)r.Right + 10, 352, 90, 34);
        }

        void DrawBar(Graphics g, float ui, Color c)
        {
            var r = new RectangleF(110, 352, W - 220, 10);
            using (var gp = Round(r, 5)) { using (var b = new SolidBrush(A(PANEL, ui))) g.FillPath(b, gp); using (var p = new Pen(A(BORDER, ui))) g.DrawPath(p, gp); }
            float w = Math.Max(10, r.Width * progShown / 100f);
            var fr = new RectangleF(r.X, r.Y, w, r.Height);
            using (var gp = Round(fr, 5))
            {
                using (var b = new LinearGradientBrush(fr, A(c, ui), A(Color.FromArgb(120, 180, 255), ui), 0f)) g.FillPath(b, gp);
                // moving shine
                float sx = r.X + (float)((Now / 900.0) % 1.0) * (w + 60) - 60;
                var old = g.Clip; g.SetClip(gp, CombineMode.Intersect);
                using (var b = new LinearGradientBrush(new RectangleF(sx, r.Y, 60, r.Height), Color.FromArgb(0, 255, 255, 255), Color.FromArgb((int)(90 * ui), 255, 255, 255), 0f))
                { var cb = new ColorBlend(3); cb.Colors = new[] { Color.FromArgb(0, 255, 255, 255), Color.FromArgb((int)(90 * ui), 255, 255, 255), Color.FromArgb(0, 255, 255, 255) }; cb.Positions = new[] { 0f, .5f, 1f }; b.InterpolationColors = cb; g.FillRectangle(b, sx, r.Y, 60, r.Height); }
                g.Clip = old;
            }
            Txt(g, ((int)progShown) + "%", 12.5f, A(MUTED, ui), W / 2, 372);
        }

        void DrawCheck(Graphics g, int cx, int cy, Color c, float p)
        {
            using (var pen = new Pen(A(c, p), 3f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                g.DrawEllipse(pen, cx - 18, cy - 18, 36, 36);
                float a = Cl(p * 2), b = Cl(p * 2 - 1);
                var p1 = new PointF(cx - 8, cy); var p2 = new PointF(cx - 2, cy + 7); var p3 = new PointF(cx + 9, cy - 6);
                if (a > 0) g.DrawLine(pen, p1, new PointF(p1.X + (p2.X - p1.X) * a, p1.Y + (p2.Y - p1.Y) * a));
                if (b > 0) g.DrawLine(pen, p2, new PointF(p2.X + (p3.X - p2.X) * b, p2.Y + (p3.Y - p2.Y) * b));
            }
        }

        void DrawChk(Graphics g, Chk c, float ui)
        {
            var box = new RectangleF(c.R.X, c.R.Y + 2, 20, 20);
            using (var gp = Round(box, 5))
            {
                using (var b = new SolidBrush(c.On ? A(ACC, ui) : A(PANEL, ui))) g.FillPath(b, gp);
                using (var p = new Pen(c.On ? A(ACC, ui) : A(BORDER, ui))) g.DrawPath(p, gp);
            }
            if (c.On) using (var p = new Pen(A(Color.White, ui), 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    g.DrawLines(p, new[] { new PointF(box.X + 5, box.Y + 10.5f), new PointF(box.X + 8.8f, box.Y + 14), new PointF(box.X + 15, box.Y + 6.5f) });
            using (var f = new Font("Segoe UI", 14f, GraphicsUnit.Pixel)) using (var br = new SolidBrush(A(TXT, ui))) g.DrawString(c.Text, f, br, c.R.X + 30, c.R.Y + 3);
        }

        void DrawBtn(Graphics g, Btn b, float ui)
        {
            var r = new RectangleF(b.R.X, b.R.Y - b.Hov * 1.5f, b.R.Width, b.R.Height);
            using (var gp = Round(r, 9))
            {
                Color c1, c2;
                if (b.Ok) { c1 = Color.FromArgb(46, 160, 67); c2 = Color.FromArgb(35, 134, 54); }
                else if (b.Primary) { c1 = Color.FromArgb(232, 62, 58); c2 = Color.FromArgb(190, 38, 38); }
                else if (b.Danger) { c1 = Color.FromArgb(218, 54, 51); c2 = Color.FromArgb(178, 40, 40); }
                else { c1 = Color.FromArgb(33, 40, 51); c2 = Color.FromArgb(28, 35, 48); }
                int lift = (int)(b.Hov * 18);
                c1 = Color.FromArgb(Math.Min(255, c1.R + lift), Math.Min(255, c1.G + lift), Math.Min(255, c1.B + lift));
                using (var br = new LinearGradientBrush(r, A(c1, ui), A(c2, ui), 90f)) g.FillPath(br, gp);
                using (var p = new Pen(A(b.Primary || b.Danger ? Color.FromArgb(60, 255, 255, 255) : BORDER, ui))) g.DrawPath(p, gp);
                if (b.Primary && ui > .9f)
                {
                    var old = g.Clip; g.SetClip(gp, CombineMode.Intersect);
                    float sx = r.X + (float)((Now / 2600.0) % 1.0) * (r.Width + 120) - 80;
                    using (var br = new LinearGradientBrush(new RectangleF(sx, r.Y, 80, r.Height), Color.Transparent, Color.White, 0f))
                    { var cb = new ColorBlend(3); cb.Colors = new[] { Color.FromArgb(0, 255, 255, 255), Color.FromArgb(55, 255, 255, 255), Color.FromArgb(0, 255, 255, 255) }; cb.Positions = new[] { 0f, .5f, 1f }; br.InterpolationColors = cb; g.FillRectangle(br, sx, r.Y, 80, r.Height); }
                    g.Clip = old;
                }
            }
            using (var f = new Font("Segoe UI", b.R.Height > 40 ? 16f : 14f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var br = new SolidBrush(A(Color.White, ui)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(b.Text, f, br, r, sf);
        }

        // ----------------------------------------------------------------- install
        void StartInstall()
        {
            progShown = 0; progTarget = 0; status = "Preparing…"; workDone = false; workFailed = false;
            string dir = installDir; bool desk = Program.Update ? File.Exists(Core.DesktopLnk()) : desktopIcon;
            SetPage(Page.Installing);
            new Thread(delegate () { RunInstall(dir, desk); }) { IsBackground = true }.Start();
        }

        void Prog(int p, string s) { progTarget = p; if (s != null) status = s; }

        void RunInstall(string dir, bool desk)
        {
#if UPDATER
            RunUpdaterDownload();
            return;
#endif
            try
            {
                Prog(3, "Closing GITLIB…");
                Core.KillApp();
                Thread.Sleep(250);

                Prog(8, "Copying files…");
                Directory.CreateDirectory(dir);
                // remove old app files but keep nothing else of ours
                try
                {
                    foreach (var f in Directory.GetFiles(dir)) { try { File.Delete(f); } catch { } }
                    foreach (var d in Directory.GetDirectories(dir)) { try { Directory.Delete(d, true); } catch { } }
                }
                catch { }

                var asm = Assembly.GetExecutingAssembly();
                using (var s = asm.GetManifestResourceStream("payload.zip"))
                {
                    if (s == null) throw new Exception("This installer has no files inside it. Download it again.");
                    using (var za = new ZipArchive(s, ZipArchiveMode.Read))
                    {
                        int n = za.Entries.Count, i = 0;
                        string root = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
                        foreach (var en in za.Entries)
                        {
                            i++;
                            string name = en.FullName.Replace('\\', '/');
                            string dest = Path.GetFullPath(Path.Combine(dir, name.Replace('/', Path.DirectorySeparatorChar)));
                            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // never write outside the folder
                            if (name.EndsWith("/")) { Directory.CreateDirectory(dest); continue; }
                            Directory.CreateDirectory(Path.GetDirectoryName(dest));
                            en.ExtractToFile(dest, true);
                            Prog(8 + (int)(70.0 * i / n), "Copying " + Path.GetFileName(dest));
                        }
                    }
                }

                Prog(80, "Checking Microsoft WebView2…");
                if (!Core.HasWebView2()) InstallWebView2();

                Prog(90, "Creating shortcuts…");
                string exe = Path.Combine(dir, Core.Exe);
                if (!File.Exists(exe)) throw new Exception(Core.Exe + " is missing from the package.");
                string un = Path.Combine(dir, "Uninstall.exe");
                try
                {
                    // Uninstall.exe is its own small program, separate from the installer and the updater
                    using (var us = asm.GetManifestResourceStream("uninstall.exe"))
                    {
                        if (us != null) using (var uo = new FileStream(un, FileMode.Create, FileAccess.Write)) us.CopyTo(uo);
                        else File.Copy(Application.ExecutablePath, un, true);
                    }
                }
                catch { }
                try
                {
                    using (var us2 = asm.GetManifestResourceStream("updater.exe"))
                        if (us2 != null) using (var uo2 = new FileStream(Path.Combine(dir, "Updater.exe"), FileMode.Create, FileAccess.Write)) us2.CopyTo(uo2);
                }
                catch { }
                try { Core.MakeShortcut(Core.StartMenuLnk(), exe, dir); } catch { }
                try { if (desk) Core.MakeShortcut(Core.DesktopLnk(), exe, dir); else if (File.Exists(Core.DesktopLnk())) File.Delete(Core.DesktopLnk()); } catch { }
                Core.RefreshIcons();
                Core.RegisterShell(exe);

                Prog(96, "Registering the app…");
                using (var k = Registry.CurrentUser.CreateSubKey(Core.UninstKey))
                {
                    k.SetValue("DisplayName", Core.AppName);
                    k.SetValue("DisplayVersion", Core.Version());
                    k.SetValue("Publisher", "VisualC5x");
                    k.SetValue("InstallLocation", dir);
                    k.SetValue("DisplayIcon", exe + ",0");
                    k.SetValue("UninstallString", "\"" + un + "\" /uninstall");
                    k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    long size = 0; try { foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) size += new FileInfo(f).Length; } catch { }
                    k.SetValue("EstimatedSize", (int)(size / 1024), RegistryValueKind.DWord);
                }
                installedExe = exe;
                Prog(100, "Done");
                workDone = true;
            }
            catch (Exception ex) { errorText = ex.Message; workFailed = true; }
        }
        string installedExe;

#if UPDATER
        // Installed next to the app by Setup. Downloads the newest GITLIB-Setup.exe from GitHub Releases,
        // CHECKS it (SHA-256 from the release + Authenticode signature pinned to this Updater's own signer), and only then runs it.
        static string Get(string url)
        {
            var rq = (HttpWebRequest)WebRequest.Create(url);
            rq.UserAgent = "GITLIB-Updater"; rq.Accept = "application/vnd.github+json"; rq.Timeout = 20000;
            using (var rs = rq.GetResponse()) using (var sr = new StreamReader(rs.GetResponseStream())) return sr.ReadToEnd();
        }
        static string Ps(string script)
        {
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + script.Replace("\"", "\\\"") + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using (var p = Process.Start(psi)) { string o = p.StandardOutput.ReadToEnd(); p.WaitForExit(30000); return o.Trim(); }
        }
        void RunUpdaterDownload()
        {
            string setup = null;
            try
            {
                Prog(5, "Looking for the newest version…");
                string json = Get("https://api.github.com/repos/VisualC5x/GITLIB/releases/latest");
                const string pre = "https://github\\.com/VisualC5x/GITLIB/releases/download/[^\"/]+/";
                var m = System.Text.RegularExpressions.Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"(" + pre + "GITLIB-Setup\\.exe)\"");
                var h = System.Text.RegularExpressions.Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"(" + pre + "GITLIB-Setup\\.exe\\.sha256)\"");
                if (!m.Success) throw new Exception("No Setup file was found in the latest release.");
                if (!h.Success) throw new Exception("The release has no SHA-256 file, so the update was refused.");

                string expected;
                { var rq = (HttpWebRequest)WebRequest.Create(h.Groups[1].Value); rq.UserAgent = "GITLIB-Updater"; rq.Timeout = 20000;
                  using (var rs = rq.GetResponse()) using (var sr = new StreamReader(rs.GetResponseStream())) expected = sr.ReadToEnd().Trim().Split(' ', '\t', '\r', '\n')[0].ToLowerInvariant(); }
                if (expected.Length != 64) throw new Exception("The SHA-256 file is not valid.");

                setup = Path.Combine(Path.GetTempPath(), "GITLIB-Setup-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".exe");
                Prog(10, "Downloading the update…");
                var dl = (HttpWebRequest)WebRequest.Create(m.Groups[1].Value);
                dl.UserAgent = "GITLIB-Updater"; dl.Timeout = 30000;
                using (var rs = dl.GetResponse())
                {
                    long total = rs.ContentLength, done = 0; var buf = new byte[65536]; int n;
                    using (var ins = rs.GetResponseStream()) using (var o = new FileStream(setup, FileMode.CreateNew))
                        while ((n = ins.Read(buf, 0, buf.Length)) > 0) { o.Write(buf, 0, n); done += n; if (total > 0) Prog(10 + (int)(70.0 * done / total), null); }
                }

                Prog(85, "Checking the file…");
                string actual;
                using (var sha = System.Security.Cryptography.SHA256.Create()) using (var fs = File.OpenRead(setup))
                    actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                if (actual != expected) throw new Exception("The downloaded file does not match its SHA-256. Update refused.");

                // If this Updater is signed, the new Setup must be signed by the SAME certificate.
                string mine = Ps("$s=Get-AuthenticodeSignature -LiteralPath '" + Application.ExecutablePath.Replace("'", "''") + "'; if($s.Status -eq 'Valid'){$s.SignerCertificate.Thumbprint}");
                if (mine.Length == 40)
                {
                    string theirs = Ps("$s=Get-AuthenticodeSignature -LiteralPath '" + setup.Replace("'", "''") + "'; if($s.Status -eq 'Valid'){$s.SignerCertificate.Thumbprint}");
                    if (!string.Equals(mine, theirs, StringComparison.OrdinalIgnoreCase)) throw new Exception("The new Setup is not signed by the same publisher. Update refused.");
                }

                Prog(95, "Starting the update…");
                Core.KillApp();
                Process.Start(new ProcessStartInfo(setup, "/update") { UseShellExecute = true });
                Prog(100, "Done");
                updaterLaunched = true; workDone = true;
            }
            catch (Exception ex)
            {
                try { if (setup != null && File.Exists(setup)) File.Delete(setup); } catch { }
                errorText = ex.Message; workFailed = true;
            }
        }
        volatile bool updaterLaunched;
#endif

        static void InstallWebView2()
        {
            try
            {
                string tmp = Path.Combine(Path.GetTempPath(), "MicrosoftEdgeWebview2Setup.exe");
                using (var wc = new WebClient()) wc.DownloadFile("https://go.microsoft.com/fwlink/p/?LinkId=2124703", tmp);
                var p = Process.Start(new ProcessStartInfo(tmp, "/silent /install") { UseShellExecute = false, CreateNoWindow = true });
                if (p != null) p.WaitForExit(120000);
            }
            catch { }
        }

        void LaunchApp()
        {
            try { if (installedExe != null && File.Exists(installedExe)) Process.Start(new ProcessStartInfo(installedExe) { WorkingDirectory = Path.GetDirectoryName(installedExe), UseShellExecute = true }); }
            catch { }
        }

        void FinishNow() { LaunchApp(); Close(); }
        void Finish() { if (launchAfter) LaunchApp(); Close(); }

        // ----------------------------------------------------------------- uninstall
        void StartUninstall()
        {
            progShown = 0; progTarget = 0; status = "Preparing…"; workDone = false; workFailed = false;
            string dir = installDir; bool erase = eraseData;
            SetPage(Page.UnWorking);
            new Thread(delegate () { RunUninstall(dir, erase); }) { IsBackground = true }.Start();
        }

        void RunUninstall(string dir, bool erase)
        {
            try
            {
                Prog(10, "Closing GITLIB…"); Core.KillApp(); Thread.Sleep(300);
                Prog(35, "Removing shortcuts…");
                try { File.Delete(Core.StartMenuLnk()); } catch { }
                try { File.Delete(Core.DesktopLnk()); } catch { }
                Core.UnregisterShell();
                Prog(55, "Removing files…");
                string self = Application.ExecutablePath;
                if (Directory.Exists(dir))
                {
                    foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        if (string.Equals(f, self, StringComparison.OrdinalIgnoreCase)) continue;
                        try { File.Delete(f); } catch { }
                    }
                    try { foreach (var d in Directory.GetDirectories(dir)) Directory.Delete(d, true); } catch { }
                    try { Directory.Delete(dir, false); } catch { }
                }
                Prog(80, "Cleaning up…");
                try { Registry.CurrentUser.DeleteSubKeyTree(Core.UninstKey, false); } catch { } try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\GitHubLib", false); } catch { }
                if (erase)
                {
                    try { Directory.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GITLIB"), true); } catch { }
                }
                Prog(100, "Done");
                workDone = true;
            }
            catch (Exception ex) { errorText = ex.Message; workFailed = true; }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            if (Program.Uninstall)
            {
                // delete this temporary copy after we exit
                try
                {
                    Process.Start(new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 3 >nul & del /f /q \"" + Application.ExecutablePath + "\"") { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
                }
                catch { }
            }
        }
    }
}
