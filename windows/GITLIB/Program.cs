using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace GITLIB
{
    static class Program
    {
        [DllImport("user32.dll")] static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);

        [STAThread]
        static void Main(string[] args)
        {
            var paths = new List<string>();
            foreach (var a in args)
            {
                if (a.StartsWith("--")) continue;
                try { if (File.Exists(a) || Directory.Exists(a)) paths.Add(Path.GetFullPath(a)); } catch { }
            }
            bool created;
            using (var mtx = new Mutex(true, "GITLIB.SingleInstance", out created))
            {
                if (!created) { Ipc.Send(paths); return; }   // already running: hand the files over and leave
                Ipc.StartServer();
                try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)12288; }
                catch { try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { } }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new AppCtx(paths));
            }
        }
    }

    /// <summary>Talks between GITLIB processes: Explorer starts one process per selected file, they all pass their path to the running app.</summary>
    static class Ipc
    {
        static readonly object L = new object();
        static readonly List<KeyValuePair<string, List<string>>> early = new List<KeyValuePair<string, List<string>>>();
        static string Name { get { return "GITLIB.ipc." + Process.GetCurrentProcess().SessionId + "." + Environment.UserName; } }

        public static void Send(List<string> paths)
        {
            string msg = paths.Count > 0 ? "PUSH\n" + string.Join("\n", paths) : "SHOW";
            var end = Environment.TickCount + 10000;
            while (Environment.TickCount < end)
            {
                try
                {
                    using (var c = new System.IO.Pipes.NamedPipeClientStream(".", Name, System.IO.Pipes.PipeDirection.Out))
                    {
                        c.Connect(1500);
                        var b = new UTF8Encoding(false).GetBytes(msg);
                        c.Write(b, 0, b.Length); c.Flush();
                        return;
                    }
                }
                catch { Thread.Sleep(150); }
            }
        }

        public static void StartServer()
        {
            new Thread(delegate ()
            {
                while (true)
                {
                    try
                    {
                        var ps = new System.IO.Pipes.PipeSecurity();
                        ps.AddAccessRule(new System.IO.Pipes.PipeAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User, System.IO.Pipes.PipeAccessRights.ReadWrite, System.Security.AccessControl.AccessControlType.Allow));
                        using (var s = new System.IO.Pipes.NamedPipeServerStream(Name, System.IO.Pipes.PipeDirection.In, 4, System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.None, 0, 0, ps))
                        {
                            s.WaitForConnection();
                            string txt;
                            using (var r = new StreamReader(s, Encoding.UTF8)) txt = r.ReadToEnd();
                            var lines = new List<string>(txt.Split('\n'));
                            string cmd = lines.Count > 0 ? lines[0].Trim() : "";
                            if (lines.Count > 0) lines.RemoveAt(0);
                            var paths = new List<string>();
                            foreach (var l in lines) { var x = l.Trim('\r'); if (x.Length > 0 && (File.Exists(x) || Directory.Exists(x))) paths.Add(x); }
                            Dispatch(cmd, paths);
                        }
                    }
                    catch { Thread.Sleep(200); }
                }
            }) { IsBackground = true }.Start();
        }

        static void Dispatch(string cmd, List<string> paths)
        {
            lock (L)
            {
                if (AppCtx.I == null) { early.Add(new KeyValuePair<string, List<string>>(cmd, paths)); return; }
            }
            AppCtx.I.Post(cmd, paths);
        }

        public static void Drain(AppCtx c)
        {
            lock (L) { foreach (var e in early) c.Post(e.Key, e.Value); early.Clear(); }
        }
    }

    /// <summary>Owns every window. The app ends when the last window closes, and right-click pushes go to the main window.</summary>
    class AppCtx : ApplicationContext
    {
        public static AppCtx I;
        readonly List<MainForm> forms = new List<MainForm>();
        readonly Control sync;
        readonly List<string> pend = new List<string>();
        readonly System.Windows.Forms.Timer debounce;
        public MainForm Primary;

        public AppCtx(List<string> initial)
        {
            sync = new Control(); var h = sync.Handle;
            debounce = new System.Windows.Forms.Timer { Interval = 1000 };
            debounce.Tick += delegate { debounce.Stop(); Flush(); };
            Primary = Open(null, null);
            lock (typeof(AppCtx)) { I = this; }
            if (initial.Count > 0) Add(initial);
            Ipc.Drain(this);
            ThreadPool.QueueUserWorkItem(delegate { ShellMenu.Ensure(); });
        }

        public MainForm Open(string acct, string label)
        {
            var f = new MainForm(acct, label);
            forms.Add(f);
            f.FormClosed += delegate { forms.Remove(f); if (forms.Count == 0) ExitThread(); };
            if (acct != null && Primary != null && !Primary.IsDisposed)
            {
                f.StartPosition = FormStartPosition.Manual;
                var l = Primary.Location; int k = forms.Count - 1;
                f.Location = new Point(Math.Max(0, l.X + 34 * k), Math.Max(0, l.Y + 34 * k));
            }
            f.Show();
            return f;
        }

        public void OpenAccount(string acct, string label)
        {
            foreach (var f in forms) if (!f.IsDisposed && f.AcctId == acct) { f.Front(); return; }
            Open(acct, label).Front();
        }

        MainForm Target()
        {
            if (Primary != null && !Primary.IsDisposed) return Primary;
            foreach (var f in forms) if (!f.IsDisposed) { Primary = f; return f; }
            Primary = Open(null, null); return Primary;
        }

        public void Post(string cmd, List<string> paths)
        {
            try { sync.BeginInvoke((Action)delegate { Handle(cmd, paths); }); } catch { }
        }

        void Handle(string cmd, List<string> paths)
        {
            if (cmd == "PUSH" && paths.Count > 0) Add(paths);
            else Target().Front();
        }

        // Explorer sends one process per selected item: collect them until things go quiet, then open ONE dialog
        void Add(List<string> p) { pend.AddRange(p); debounce.Stop(); debounce.Start(); }
        void Flush()
        {
            var list = new List<string>(pend); pend.Clear();
            if (list.Count > 0) Target().ShellPush(list);
        }
    }

    /// <summary>The "Push with GITLIB" entry of the Explorer right-click menu (current user only, no admin needed).</summary>
    public static class ShellMenu
    {
        const string Key = "GITLIB.Push";
        static string Flag() { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GITLIB", "noshell"); }
        public static bool Enabled() { return !File.Exists(Flag()); }
        public static void SetEnabled(bool on)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Flag()));
                if (on) { if (File.Exists(Flag())) File.Delete(Flag()); Ensure(); } else { File.WriteAllText(Flag(), "1"); Remove(); }
            }
            catch { }
        }
        static void Put(Microsoft.Win32.RegistryKey k, string name, string val)
        {
            if (!string.Equals(k.GetValue(name) as string, val, StringComparison.Ordinal)) k.SetValue(name, val);
        }
        public static void Ensure()
        {
            try
            {
                if (!Enabled()) return;
                string exe = Application.ExecutablePath;
                foreach (var root in new[] { "*", "Directory", @"Directory\Background", "Drive" })
                {
                    string b = @"Software\Classes\" + root + @"\shell\" + Key;
                    using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(b))
                    {
                        Put(k, null, "Push with GITLIB");
                        Put(k, "Icon", "\"" + exe + "\",0");
                        Put(k, "MultiSelectModel", "Player");
                    }
                    using (var c = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(b + @"\command"))
                        Put(c, null, "\"" + exe + "\" --push \"" + (root.EndsWith("Background") ? "%V" : "%1") + "\"");
                }
            }
            catch { }
        }
        public static void Remove()
        {
            foreach (var root in new[] { "*", "Directory", @"Directory\Background", "Drive" })
                try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\" + root + @"\shell\" + Key, false); } catch { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)]
    struct MINMAXINFO { public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize; }
    [StructLayout(LayoutKind.Sequential)]
    struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    public class MainForm : Form
    {
        /// <summary>Files and folders the person picked with the system dialogs. /__file refuses everything else (and always the token vault).</summary>
        public static readonly System.Collections.Generic.List<string> Allowed = new System.Collections.Generic.List<string>();
        public static string AllowThen(string p) { Allow(p); return ""; }
        public static void Allow(string p) { if (!string.IsNullOrEmpty(p)) lock (Allowed) Allowed.Add(Path.GetFullPath(p)); }
        public static bool IsAllowed(string p)
        {
            try
            {
                string full = Path.GetFullPath(p);
                string lad = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (full.StartsWith(Path.Combine(lad, "GITLIB") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && full.IndexOf("vault", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                lock (Allowed)
                    foreach (var a in Allowed)
                        if (string.Equals(full, a, StringComparison.OrdinalIgnoreCase) || full.StartsWith(a.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
            return false;
        }

        const int WM_GETMINMAXINFO = 0x0024, WM_NCCALCSIZE = 0x0083, WM_NCHITTEST = 0x0084, WM_NCLBUTTONDOWN = 0x00A1;
        const int WS_THICKFRAME = 0x00040000, WS_MINIMIZEBOX = 0x00020000, WS_MAXIMIZEBOX = 0x00010000, WS_SYSMENU = 0x00080000;
        const int HTCAPTION = 2, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
        const int EDGE = 5; // thin strip around the web view that handles resizing

        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
        [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
        [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);
        bool nativeRound; // Windows 11 rounds the corners itself
        const int RADIUS = 8; // small radius: rounded, but still close to sharp

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int corner = 3; // DWMWCP_ROUNDSMALL
                nativeRound = DwmSetWindowAttribute(Handle, 33, ref corner, 4) == 0;
                if (nativeRound)
                {
                    int col = 0x00090401; // COLORREF (BGR) of the app background 1,4,9: the frame border becomes black instead of the white accent
                    DwmSetWindowAttribute(Handle, 34, ref col, 4);
                }
                else
                {
                    int off = 2; // DWMNCRP_DISABLED: Windows 10 and older stop drawing their white frame line
                    DwmSetWindowAttribute(Handle, 2, ref off, 4);
                }
            }
            catch { }
            ApplyRegion();
        }

        void ApplyRegion()
        {
            try
            {
                if (nativeRound || !IsHandleCreated) return;
                if (WindowState == FormWindowState.Maximized) { SetWindowRgn(Handle, IntPtr.Zero, true); return; }
                SetWindowRgn(Handle, CreateRoundRectRgn(0, 0, Width + 1, Height + 1, RADIUS * 2, RADIUS * 2), true);
            }
            catch { }
        }

        protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); ApplyRegion(); }

        WebView2 wv;
        NotifyIcon tray;
        System.Windows.Forms.Timer trayHide;
        const string HOST = "appassets.androidplatform.net";
        public readonly string AssetsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets");

        public readonly string AcctId;
        readonly string baseTitle;
        bool pageReady;
        readonly List<string> pendingJs = new List<string>();
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);

        public MainForm(string acct, string label)
        {
            AcctId = acct;
            baseTitle = string.IsNullOrEmpty(label) ? "GITLIB" : "GITLIB · " + label;
            Text = baseTitle;
            BackColor = Color.FromArgb(1, 4, 9);
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            var wa0 = Screen.PrimaryScreen.WorkingArea;
            MinimumSize = new Size(Math.Min(940, wa0.Width), Math.Min(620, wa0.Height));
            ClientSize = new Size(Math.Min(1220, wa0.Width - 40), Math.Min(790, wa0.Height - 40));
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            wv = new WebView2();
            wv.DefaultBackgroundColor = Color.FromArgb(1, 4, 9);
            wv.Bounds = Deflated();
            Controls.Add(wv);
            Resize += delegate { wv.Bounds = Deflated(); };

            tray = new NotifyIcon();
            try
            {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("tray.ico")) tray.Icon = new Icon(s);
            }
            catch { tray.Icon = Icon; }
            tray.Text = "GITLIB";
            tray.BalloonTipClicked += delegate { Restore(); };
            tray.Click += delegate { Restore(); };
            trayHide = new System.Windows.Forms.Timer { Interval = 9000 };
            trayHide.Tick += delegate { trayHide.Stop(); tray.Visible = false; };

            Load += async delegate { await InitWeb(); };
            FormClosed += delegate { tray.Visible = false; tray.Dispose(); };
        }

        Rectangle Deflated()
        {
            var r = ClientRectangle;
            if (WindowState == FormWindowState.Maximized) return r;
            r.Inflate(-EDGE, -EDGE);
            return r;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style |= WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_GETMINMAXINFO)
            {
                // Maximize = exactly the monitor's work area (everything except the Windows taskbar), never fullscreen, never cut off
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                IntPtr mon = MonitorFromWindow(Handle, 2);
                if (mon != IntPtr.Zero && GetMonitorInfo(mon, ref mi))
                {
                    var mm = (MINMAXINFO)Marshal.PtrToStructure(m.LParam, typeof(MINMAXINFO));
                    mm.ptMaxPosition.x = mi.rcWork.left - mi.rcMonitor.left;
                    mm.ptMaxPosition.y = mi.rcWork.top - mi.rcMonitor.top;
                    mm.ptMaxSize.x = mi.rcWork.right - mi.rcWork.left;
                    mm.ptMaxSize.y = mi.rcWork.bottom - mi.rcWork.top;
                    mm.ptMaxTrackSize = mm.ptMaxSize;
                    mm.ptMinTrackSize.x = Math.Min(MinimumSize.Width, mm.ptMaxSize.x);
                    mm.ptMinTrackSize.y = Math.Min(MinimumSize.Height, mm.ptMaxSize.y);
                    Marshal.StructureToPtr(mm, m.LParam, false);
                    m.Result = IntPtr.Zero;
                    return;
                }
            }
            if (m.Msg == 0x0086) // WM_NCACTIVATE: stop Windows repainting a white frame when the window loses/gets focus
            {
                m.Result = (IntPtr)1;
                return;
            }
            if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
            {
                m.Result = IntPtr.Zero; // no frame: the client area is the whole window
                return;
            }
            if (m.Msg == WM_NCHITTEST && WindowState != FormWindowState.Maximized)
            {
                long lp = m.LParam.ToInt64();
                var p = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                int g = 12; // corner size
                bool l = p.X < EDGE, r2 = p.X >= ClientSize.Width - EDGE, t = p.Y < EDGE, b = p.Y >= ClientSize.Height - EDGE;
                bool lc = p.X < g, rc = p.X >= ClientSize.Width - g, tc = p.Y < g, bc = p.Y >= ClientSize.Height - g;
                int res = 0;
                if ((l && tc) || (t && lc)) res = HTTOPLEFT;
                else if ((r2 && tc) || (t && rc)) res = HTTOPRIGHT;
                else if ((l && bc) || (b && lc)) res = HTBOTTOMLEFT;
                else if ((r2 && bc) || (b && rc)) res = HTBOTTOMRIGHT;
                else if (l) res = HTLEFT;
                else if (r2) res = HTRIGHT;
                else if (t) res = HTTOP;
                else if (b) res = HTBOTTOM;
                if (res != 0) { m.Result = (IntPtr)res; return; }
            }
            base.WndProc(ref m);
        }

        public void Restore()
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        public void Js(string js)
        {
            try
            {
                if (IsDisposed) return;
                BeginInvoke((Action)delegate
                {
                    try { if (wv != null && wv.CoreWebView2 != null) wv.CoreWebView2.ExecuteScriptAsync(js); } catch { }
                });
            }
            catch { }
        }

        public void Do(Action a) { try { if (!IsDisposed) BeginInvoke(a); } catch { } }

        public void Balloon(string title, string text)
        {
            Do(delegate
            {
                tray.Visible = true;
                tray.BalloonTipTitle = title;
                tray.BalloonTipText = text;
                tray.ShowBalloonTip(6000);
                trayHide.Stop(); trayHide.Start();
            });
        }

        public void DragWindow()
        {
            Do(delegate
            {
                if (WindowState == FormWindowState.Maximized) return;
                ReleaseCapture();
                SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
            });
        }

        public void SetTitle(string t) { Do(delegate { Text = string.IsNullOrEmpty(t) ? baseTitle : baseTitle + " · " + t; }); }

        public void Front()
        {
            Do(delegate
            {
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Show(); Activate(); BringToFront();
                try { SetForegroundWindow(Handle); } catch { }
            });
        }

        /// <summary>Files and folders chosen in Explorer: allow reading them, then ask the page to open its push dialog.</summary>
        public void ShellPush(List<string> paths)
        {
            var sb = new StringBuilder("{\"items\":["); bool first = true;
            foreach (var p in paths)
            {
                bool dir = Directory.Exists(p);
                if (!dir && !File.Exists(p)) continue;
                Allow(p);
                string n = Path.GetFileName(p.TrimEnd('\\')); if (n.Length == 0) n = p;
                if (!first) sb.Append(','); first = false;
                sb.Append("{\"path\":" + Bridge.Q(p) + ",\"name\":" + Bridge.Q(n) + ",\"dir\":" + (dir ? "true" : "false") + "}");
            }
            if (first) return;
            string js = "(window.__shellQ=window.__shellQ||[]).push(" + sb + "]});window.onShellPush&&window.onShellPush()";
            Do(delegate
            {
                if (pageReady && wv != null && wv.CoreWebView2 != null) wv.CoreWebView2.ExecuteScriptAsync(js);
                else pendingJs.Add(js);
            });
            Front();
        }

        async System.Threading.Tasks.Task InitWeb()
        {
            try
            {
                string lad = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string data = Path.Combine(lad, "GITLIB", "WebView2");
                string legacy = Path.Combine(lad, "GitHubLib", "WebView2");
                try { if (!Directory.Exists(data) && Directory.Exists(legacy)) { Directory.CreateDirectory(Path.Combine(lad, "GITLIB")); Directory.Move(legacy, data); } } catch { }
                Directory.CreateDirectory(data);
                var env = await CoreWebView2Environment.CreateAsync(null, data, null);
                await wv.EnsureCoreWebView2Async(env);
            }
            catch (Exception ex)
            {
                var r = MessageBox.Show(
                    "GITLIB needs the Microsoft WebView2 Runtime.\n\n" + ex.Message + "\n\nOpen the download page now?",
                    "GITLIB", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (r == DialogResult.Yes) Process.Start(new ProcessStartInfo("https://go.microsoft.com/fwlink/p/?LinkId=2124703") { UseShellExecute = true });
                Close();
                return;
            }

            var core = wv.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;

            core.AddHostObjectToScript("bridge", new Bridge(this));
            await core.AddScriptToExecuteOnDocumentCreatedAsync(
                "window.Android=new Proxy({},{get:function(t,k){return function(){var b=chrome.webview.hostObjects.sync.bridge;return b[k].apply(b,arguments)}}});");

            core.AddWebResourceRequestedFilter("https://" + HOST + "/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnRes;
            core.NavigationStarting += delegate (object s, CoreWebView2NavigationStartingEventArgs e)
            {
                Uri u; if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out u)) return;
                if (u.Host != HOST) { e.Cancel = true; Bridge.OpenUrl(e.Uri); }
            };
            core.NewWindowRequested += delegate (object s, CoreWebView2NewWindowRequestedEventArgs e)
            {
                e.Handled = true; Bridge.OpenUrl(e.Uri);
            };
            core.NavigationCompleted += delegate
            {
                pageReady = true;
                foreach (var j in pendingJs) { try { core.ExecuteScriptAsync(j); } catch { } }
                pendingJs.Clear();
            };
            core.Navigate("https://" + HOST + "/index.html" + (AcctId != null ? "?acct=" + Uri.EscapeDataString(AcctId) : ""));
        }

        static string Mime(string p)
        {
            switch (Path.GetExtension(p).ToLowerInvariant())
            {
                case ".html": return "text/html; charset=utf-8";
                case ".js": return "text/javascript; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".json": return "application/json; charset=utf-8";
                case ".svg": return "image/svg+xml";
                case ".png": return "image/png";
                default: return "application/octet-stream";
            }
        }

        void OnRes(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            try
            {
                Uri u = new Uri(e.Request.Uri);
                if (u.Host != HOST) return;
                var env = wv.CoreWebView2.Environment;
                string path = Uri.UnescapeDataString(u.AbsolutePath);

                if (path == "/__file")
                {
                    string src = null;
                    foreach (var kv in u.Query.TrimStart('?').Split('&'))
                    {
                        int i = kv.IndexOf('=');
                        if (i > 0 && kv.Substring(0, i) == "u") src = Uri.UnescapeDataString(kv.Substring(i + 1).Replace('+', ' '));
                    }
                    if (src != null && IsAllowed(src) && File.Exists(src))
                    {
                        var fs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        e.Response = env.CreateWebResourceResponse(fs, 200, "OK", "Content-Type: application/octet-stream\nAccess-Control-Allow-Origin: *");
                    }
                    else e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", "Content-Type: text/plain");
                    return;
                }

                string rel = path.TrimStart('/');
                if (rel == "") rel = "index.html";
                if (rel.StartsWith("assets/")) rel = rel.Substring(7);
                string full = Path.GetFullPath(Path.Combine(AssetsDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (full.StartsWith(Path.GetFullPath(AssetsDir), StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                {
                    var ms = new MemoryStream(File.ReadAllBytes(full));
                    e.Response = env.CreateWebResourceResponse(ms, 200, "OK", "Content-Type: " + Mime(full) + "\nCache-Control: no-store\nX-Content-Type-Options: nosniff");
                }
                else e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", "Content-Type: text/plain");
            }
            catch { }
        }
    }

    /// <summary>Everything the web UI asks the "Android" object to do, on Windows.</summary>
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDual)]
    public class Bridge
    {
        readonly MainForm f;
        public Bridge(MainForm form) { f = form; }

        [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);
        /// <summary>Blocks screenshots, screen recording and remote screen sharing of this window (WDA_EXCLUDEFROMCAPTURE).</summary>
        public void secure(bool on) { f.Do(delegate { try { SetWindowDisplayAffinity(f.Handle, on ? 0x11u : 0u); } catch { } }); }

        internal static string Q(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in s ?? "")
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\u2028': sb.Append("\\u2028"); break;
                    case '\u2029': sb.Append("\\u2029"); break;
                    default:
                        if (c < 32) sb.Append("\\u" + ((int)c).ToString("x4")); else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        public static void OpenUrl(string u)
        {
            try
            {
                if (u != null && (u.StartsWith("http://") || u.StartsWith("https://")))
                    Process.Start(new ProcessStartInfo(u) { UseShellExecute = true });
            }
            catch { }
        }
        public void openUrl(string u) { OpenUrl(u); }

        public string platform() { return "windows"; }

        public string version()
        {
            try
            {
                string v = FileVersionInfo.GetVersionInfo(Application.ExecutablePath).ProductVersion ?? "0";
                int i = v.IndexOf('+'); if (i > 0) v = v.Substring(0, i);
                var p = v.Split('.');
                return p.Length > 3 ? string.Join(".", p, 0, 3) : v;
            }
            catch { return "0"; }
        }

        public string perms() { return "{\"notif\":true,\"install\":true}"; }
        public void askNotif() { }
        public void askInstall() { }

        public void win(string a)
        {
            if (a == "drag") { f.DragWindow(); return; }
            f.Do(delegate
            {
                if (a == "min") f.WindowState = FormWindowState.Minimized;
                else if (a == "max") f.WindowState = f.WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
                else if (a == "close") f.Close();
            });
        }

        // ---------- file pickers ----------
        public void pickZip()
        {
            f.Do(delegate
            {
                using (var d = new OpenFileDialog())
                {
                    d.Title = "Choose a ZIP file";
                    d.Filter = "ZIP / GITLIB backup (*.zip;*.gitlib)|*.zip;*.gitlib|All files (*.*)|*.*";
                    if (d.ShowDialog(f) == DialogResult.OK)
                        f.Js(MainForm.AllowThen(d.FileName) + "window.onPicked&&window.onPicked({\"kind\":\"zip\",\"uri\":" + Q(d.FileName) + ",\"name\":" + Q(Path.GetFileName(d.FileName)) + "})");
                    else f.Js("window.onPicked&&window.onPicked(null)");
                }
            });
        }

        public void pickFolder()
        {
            f.Do(delegate
            {
                using (var d = new FolderBrowserDialog())
                {
                    d.Description = "Choose the folder to push";
                    if (d.ShowDialog(f) == DialogResult.OK)
                        f.Js(MainForm.AllowThen(d.SelectedPath) + "window.onPicked&&window.onPicked({\"kind\":\"folder\",\"uri\":" + Q(d.SelectedPath) + ",\"name\":" + Q(Path.GetFileName(d.SelectedPath.TrimEnd('\\'))) + "})");
                    else f.Js("window.onPicked&&window.onPicked(null)");
                }
            });
        }

        public string saveText(string name, string text)
        {
            try
            {
                string safe = name ?? "GITLIB-backup.gitlib";
                foreach (char c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '_');
                string path = Path.Combine(DownloadDir(), safe);
                File.WriteAllText(path, text ?? "", new UTF8Encoding(false));
                return path;
            }
            catch { return ""; }
        }

        public string listTree(string uri, string ignore)
        {
            var ig = new HashSet<string>(StringComparer.Ordinal);
            foreach (var x in (ignore ?? "").Split(',')) { var t = x.Trim(); if (t.Length > 0) ig.Add(t); }
            var sb = new StringBuilder("[");
            bool first = true;
            Walk(uri, "", ig, sb, ref first);
            return sb.Append("]").ToString();
        }

        void Walk(string dir, string prefix, HashSet<string> ig, StringBuilder sb, ref bool first)
        {
            string[] dirs, files;
            try { dirs = Directory.GetDirectories(dir); files = Directory.GetFiles(dir); } catch { return; }
            foreach (var fl in files)
            {
                string n = Path.GetFileName(fl);
                if (ig.Contains(n)) continue;
                long size = 0; try { size = new FileInfo(fl).Length; } catch { }
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"path\":" + Q(prefix + n) + ",\"uri\":" + Q(fl) + ",\"size\":" + size + "}");
            }
            foreach (var d in dirs)
            {
                string n = Path.GetFileName(d);
                if (ig.Contains(n)) continue;
                Walk(d, prefix + n + "/", ig, sb, ref first);
            }
        }

        // ---------- keep-alive / notifications ----------
        // ---------- extra windows and the Explorer menu ----------
        public void openWindow(string id, string label)
        {
            f.Do(delegate { if (AppCtx.I != null && !string.IsNullOrEmpty(id)) AppCtx.I.OpenAccount(id, label); });
        }
        public string shellMenuGet() { return ShellMenu.Enabled() ? "1" : "0"; }
        public void shellMenuSet(bool on) { ShellMenu.SetEnabled(on); }

        /// <summary>Files and folders picked together: one flat list. Only paths the person picked are read.</summary>
        public string listItems(string paths, string ignore, bool keepRoot)
        {
            var ig = new HashSet<string>(StringComparer.Ordinal);
            foreach (var x in (ignore ?? "").Split(',')) { var t = x.Trim(); if (t.Length > 0) ig.Add(t); }
            var sb = new StringBuilder("["); bool first = true;
            foreach (var raw in (paths ?? "").Split('\n'))
            {
                string p = raw.Trim('\r');
                if (p.Length == 0 || !MainForm.IsAllowed(p)) continue;
                if (File.Exists(p))
                {
                    long size = 0; try { size = new FileInfo(p).Length; } catch { }
                    if (!first) sb.Append(','); first = false;
                    sb.Append("{\"path\":" + Q(Path.GetFileName(p)) + ",\"uri\":" + Q(p) + ",\"size\":" + size + "}");
                }
                else if (Directory.Exists(p))
                {
                    string nm = Path.GetFileName(p.TrimEnd('\\'));
                    Walk(p, keepRoot && nm.Length > 0 ? nm + "/" : "", ig, sb, ref first);
                }
            }
            return sb.Append("]").ToString();
        }

        public void startKeepAlive(string title, string text) { f.SetTitle(title); }
        public void progress(string title, string text, object pct)
        {
            int p = -1; try { p = Convert.ToInt32(pct); } catch { }
            f.SetTitle(p >= 0 ? p + "%" : title);
        }
        public void stopKeepAlive() { f.SetTitle(null); }
        public void notifyDone(string title, string text) { f.Balloon(title, text); }

        // ---------- network ----------
        static bool GitHubHost(string u)
        {
            Uri x; if (!Uri.TryCreate(u, UriKind.Absolute, out x) || x.Scheme != Uri.UriSchemeHttps) return false;
            string h = x.Host.ToLowerInvariant();
            return h == "api.github.com" || h == "github.com" || h.EndsWith(".githubusercontent.com") || h == "objects.githubusercontent.com";
        }

        static HttpWebResponse OpenFollow(string url, string token, string accept)
        {
            if (!GitHubHost(url)) throw new IOException("Blocked: only GitHub addresses are allowed.");
            string u = url, tok = token, acc = accept;
            for (int i = 0; i < 6; i++)
            {
                var rq = (HttpWebRequest)WebRequest.Create(u);
                rq.AllowAutoRedirect = false;
                rq.Timeout = 30000; rq.ReadWriteTimeout = 60000;
                rq.UserAgent = "GITLIB";
                if (!string.IsNullOrEmpty(tok) && new Uri(u).Host.ToLowerInvariant() == "api.github.com") rq.Headers["Authorization"] = "Bearer " + tok;
                rq.Accept = string.IsNullOrEmpty(acc) ? "application/vnd.github+json" : acc;
                HttpWebResponse rs;
                try { rs = (HttpWebResponse)rq.GetResponse(); }
                catch (WebException ex) { if (ex.Response == null) throw; rs = (HttpWebResponse)ex.Response; }
                int code = (int)rs.StatusCode;
                if (code >= 301 && code <= 308)
                {
                    string l = rs.Headers["Location"]; rs.Close();
                    if (string.IsNullOrEmpty(l)) throw new IOException("Bad redirect");
                    u = new Uri(new Uri(u), l).ToString(); tok = null; acc = "*/*"; if (!GitHubHost(u) && !u.Contains(".blob.core.windows.net")) throw new IOException("Blocked redirect"); continue;
                }
                return rs;
            }
            throw new IOException("Too many redirects");
        }

        public void httpText(object id, string url, string token, string accept)
        {
            int rid = Convert.ToInt32(id);
            new Thread(delegate ()
            {
                int code = 0; string text = "error";
                try
                {
                    using (var rs = OpenFollow(url, token, accept))
                    {
                        code = (int)rs.StatusCode;
                        using (var ms = new MemoryStream())
                        {
                            rs.GetResponseStream().CopyTo(ms);
                            var b = ms.ToArray();
                            int n = b.Length > 600000 ? 600000 : b.Length;
                            text = Encoding.UTF8.GetString(b, b.Length - n, n);
                        }
                    }
                }
                catch (Exception ex) { code = 0; text = ex.Message; }
                f.Js("window.onHttp&&window.onHttp({\"id\":" + rid + ",\"code\":" + code + ",\"text\":" + Q(text) + "})");
            }) { IsBackground = true }.Start();
        }

        static string CfgFile()
        {
            string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GITLIB");
            Directory.CreateDirectory(d);
            return Path.Combine(d, "dldir.txt");
        }
        static string DefaultDir() { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "GITLIB"); }
        static string DownloadDir()
        {
            string d = null;
            try { string c = CfgFile(); if (File.Exists(c)) d = File.ReadAllText(c).Trim(); } catch { }
            if (string.IsNullOrEmpty(d)) d = DefaultDir();
            try { Directory.CreateDirectory(d); } catch { d = DefaultDir(); Directory.CreateDirectory(d); }
            return d;
        }
        public string getDlDir() { return DownloadDir(); }
        public void setDlDir(string p)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(p) || string.Equals(p.TrimEnd('\\'), DefaultDir(), StringComparison.OrdinalIgnoreCase)) { if (File.Exists(CfgFile())) File.Delete(CfgFile()); }
                else
                {
                    Directory.CreateDirectory(p);
                    string probe = Path.Combine(p, ".gitlib_write_test");
                    File.WriteAllText(probe, "x"); File.Delete(probe);
                    File.WriteAllText(CfgFile(), p);
                }
            }
            catch (Exception ex) { f.Js("window.onDlErr&&window.onDlErr(" + Q("Cannot use that folder: " + ex.Message) + ")"); }
            f.Js("window.onDlDir&&window.onDlDir(" + Q(DownloadDir()) + ")");
        }
        public void pickDlDir()
        {
            f.Do(delegate
            {
                using (var d = new FolderBrowserDialog())
                {
                    d.Description = "Choose the download folder";
                    try { d.SelectedPath = DownloadDir(); } catch { }
                    if (d.ShowDialog(f) == DialogResult.OK) setDlDir(d.SelectedPath);
                }
            });
        }
        public void openDlDir() { try { Process.Start("explorer.exe", "\"" + DownloadDir() + "\""); } catch { } }

        public void download(string key, string url, string token, string name, string accept)
        {
            new Thread(delegate ()
            {
                try
                {
                    string safe = name ?? "download";
                    foreach (char c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '_');
                    using (var rs = OpenFollow(url, token, accept))
                    {
                        if ((int)rs.StatusCode >= 400) { Fail(key, "HTTP " + (int)rs.StatusCode); return; }
                        long total = rs.ContentLength;
                        string path = Path.Combine(DownloadDir(), safe);
                        string tmp = path + ".part";
                        long done = 0, last = 0;
                        using (var ins = rs.GetResponseStream())
                        using (var o = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                        {
                            var buf = new byte[65536]; int n;
                            while ((n = ins.Read(buf, 0, buf.Length)) > 0)
                            {
                                o.Write(buf, 0, n); done += n;
                                long now = Environment.TickCount;
                                if (now - last > 300)
                                {
                                    last = now;
                                    int p = total > 0 ? (int)(done * 100 / total) : -1;
                                    f.Js("window.onDl&&window.onDl(" + Q(key) + "," + p + ",'run')");
                                }
                            }
                        }
                        try { if (File.Exists(path)) File.Delete(path); }
                        catch { path = Path.Combine(DownloadDir(), Path.GetFileNameWithoutExtension(safe) + "-" + DateTime.Now.ToString("HHmmss") + Path.GetExtension(safe)); }
                        File.Move(tmp, path);
                        f.Js("window.onDl&&window.onDl(" + Q(key) + ",100,'done'," + Q(path) + "," + Q(safe) + ")");
                    }
                }
                catch (Exception ex) { Fail(key, ex.Message); }
            }) { IsBackground = true }.Start();
        }

        void Fail(string key, string msg)
        {
            f.Js("window.onDl&&window.onDl(" + Q(key) + ",0,'fail',null," + Q(msg) + ")");
        }

        // ---------- install / open ----------

        // ---------- secure token vault (Windows DPAPI, this Windows user only) ----------
        static byte[] _ent;
        static byte[] Entropy
        {
            get
            {
                if (_ent != null) return _ent;
                string kf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GITLIB", "vault.key");
                byte[] k = null;
                try { if (File.Exists(kf)) k = ProtectedData.Unprotect(File.ReadAllBytes(kf), null, DataProtectionScope.CurrentUser); } catch { }
                if (k == null || k.Length != 32)
                {
                    k = new byte[32];
                    using (var r = new RNGCryptoServiceProvider()) r.GetBytes(k);
                    Directory.CreateDirectory(Path.GetDirectoryName(kf));
                    File.WriteAllBytes(kf, ProtectedData.Protect(k, null, DataProtectionScope.CurrentUser));
                }
                var salt = Encoding.UTF8.GetBytes("GITLIB.vault.v2|VisualC5x");
                _ent = new byte[k.Length + salt.Length]; Buffer.BlockCopy(k, 0, _ent, 0, k.Length); Buffer.BlockCopy(salt, 0, _ent, k.Length, salt.Length);
                return _ent;
            }
        }
        static string VaultDir()
        {
            string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GITLIB", "vault");
            Directory.CreateDirectory(d);
            return d;
        }
        static string VaultFile(string id)
        {
            var sb = new StringBuilder();
            foreach (char c in id ?? "") sb.Append(char.IsLetterOrDigit(c) ? c : '_');
            return Path.Combine(VaultDir(), sb.ToString() + ".bin");
        }
        public bool vaultSet(string id, string token)
        {
            try
            {
                if (string.IsNullOrEmpty(id)) return false;
                if (string.IsNullOrEmpty(token)) { vaultDel(id); return true; }
                File.WriteAllBytes(VaultFile(id), ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser));
                return true;
            }
            catch { return false; }
        }
        public string vaultGet(string id)
        {
            try
            {
                string f = VaultFile(id);
                if (!File.Exists(f)) return "";
                byte[] raw = File.ReadAllBytes(f);
                try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(raw, Entropy, DataProtectionScope.CurrentUser)); }
                catch
                {
                    // vault entry from 2.6.0 (old entropy): read it once and re-encrypt with the stronger key
                    string t = Encoding.UTF8.GetString(ProtectedData.Unprotect(raw, Encoding.UTF8.GetBytes("GITLIB.vault.v1|VisualC5x"), DataProtectionScope.CurrentUser));
                    vaultSet(id, t); return t;
                }
            }
            catch { return ""; }
        }
        public void vaultDel(string id) { try { string f = VaultFile(id); if (File.Exists(f)) File.Delete(f); } catch { } }
        public void vaultClear() { try { foreach (var x in Directory.GetFiles(VaultDir())) { try { File.Delete(x); } catch { } } } catch { } }

        // ---------- GitHub OAuth (Device Flow, no client secret inside the app) ----------
        public void oauthPost(object id, string path, string form)
        {
            int rid = Convert.ToInt32(id);
            new Thread(delegate ()
            {
                int code = 0; string text = "error";
                try
                {
                    if (path != "/login/device/code" && path != "/login/oauth/access_token") throw new Exception("blocked");
                    var rq = (HttpWebRequest)WebRequest.Create("https://github.com" + path);
                    rq.Method = "POST"; rq.UserAgent = "GITLIB"; rq.Accept = "application/json";
                    rq.ContentType = "application/x-www-form-urlencoded"; rq.Timeout = 20000;
                    var body = Encoding.UTF8.GetBytes(form ?? "");
                    using (var o = rq.GetRequestStream()) o.Write(body, 0, body.Length);
                    HttpWebResponse rs;
                    try { rs = (HttpWebResponse)rq.GetResponse(); }
                    catch (WebException ex) { if (ex.Response == null) throw; rs = (HttpWebResponse)ex.Response; }
                    using (rs) { code = (int)rs.StatusCode; using (var sr = new StreamReader(rs.GetResponseStream(), Encoding.UTF8)) text = sr.ReadToEnd(); }
                }
                catch (Exception ex) { code = 0; text = ex.Message; }
                f.Js("window.onOAuth&&window.onOAuth({\"id\":" + rid + ",\"code\":" + code + ",\"text\":" + Q(text) + "})");
            }) { IsBackground = true }.Start();
        }


        // ---------- GitHub OAuth in the browser (authorization code + PKCE, loopback redirect http://localhost:PORT/callback) ----------
        static string B64Url(byte[] b) { return Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }

        public void oauthBrowser(object id, string clientId, string scope, string secretId, string port)
        {
            int rid = Convert.ToInt32(id);
            new Thread(delegate ()
            {
                int code = 0; string text = "error";
                HttpListener hl = null;
                try
                {
                    if (string.IsNullOrEmpty(clientId) || !System.Text.RegularExpressions.Regex.IsMatch(clientId, "^[A-Za-z0-9._-]{8,64}$")) throw new Exception("The Client ID is not valid.");
                    int pt; if (!int.TryParse(port, out pt) || pt < 1024 || pt > 65535) pt = 8910;
                    string secret = vaultGet(secretId);
                    if (string.IsNullOrEmpty(secret)) throw new Exception("No client secret saved.");

                    byte[] r1 = new byte[32], r2 = new byte[16];
                    using (var rng = new RNGCryptoServiceProvider()) { rng.GetBytes(r1); rng.GetBytes(r2); }
                    string verifier = B64Url(r1), state = B64Url(r2), challenge;
                    using (var sha = SHA256.Create()) challenge = B64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
                    string redirect = "http://localhost:" + pt + "/callback";

                    hl = new HttpListener();
                    hl.Prefixes.Add("http://localhost:" + pt + "/");
                    hl.Start();

                    string url = "https://github.com/login/oauth/authorize?client_id=" + Uri.EscapeDataString(clientId)
                        + "&redirect_uri=" + Uri.EscapeDataString(redirect)
                        + "&scope=" + Uri.EscapeDataString(scope ?? "repo")
                        + "&state=" + state + "&code_challenge=" + challenge + "&code_challenge_method=S256";
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

                    var ar = hl.BeginGetContext(null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(180000)) throw new Exception("Timed out waiting for GitHub (3 minutes).");
                    var ctx = hl.EndGetContext(ar);
                    var q = ctx.Request.QueryString;
                    bool good = ctx.Request.Url.AbsolutePath == "/callback" && q["state"] == state && !string.IsNullOrEmpty(q["code"]);
                    string page = "<html><head><meta charset=utf-8><title>GITLIB</title></head><body style=\"background:#010409;color:#e6edf3;font-family:Segoe UI,sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;margin:0\"><div style=\"text-align:center\"><h2>" + (good ? "GITLIB is connected" : "Sign-in failed") + "</h2><p>You can close this tab and go back to GITLIB.</p></div></body></html>";
                    var pb = Encoding.UTF8.GetBytes(page);
                    ctx.Response.ContentType = "text/html; charset=utf-8"; ctx.Response.ContentLength64 = pb.Length;
                    ctx.Response.Headers["Cache-Control"] = "no-store";
                    ctx.Response.OutputStream.Write(pb, 0, pb.Length); ctx.Response.Close();
                    if (q["error"] != null) throw new Exception(q["error_description"] ?? q["error"]);
                    if (!good) throw new Exception("GitHub answered with a wrong state. Sign-in was cancelled for safety.");

                    var rq = (HttpWebRequest)WebRequest.Create("https://github.com/login/oauth/access_token");
                    rq.Method = "POST"; rq.UserAgent = "GITLIB"; rq.Accept = "application/json";
                    rq.ContentType = "application/x-www-form-urlencoded"; rq.Timeout = 20000;
                    var body = Encoding.UTF8.GetBytes("client_id=" + Uri.EscapeDataString(clientId) + "&client_secret=" + Uri.EscapeDataString(secret)
                        + "&code=" + Uri.EscapeDataString(q["code"]) + "&redirect_uri=" + Uri.EscapeDataString(redirect) + "&code_verifier=" + Uri.EscapeDataString(verifier));
                    using (var o = rq.GetRequestStream()) o.Write(body, 0, body.Length);
                    HttpWebResponse rs;
                    try { rs = (HttpWebResponse)rq.GetResponse(); }
                    catch (WebException ex) { if (ex.Response == null) throw; rs = (HttpWebResponse)ex.Response; }
                    using (rs) { code = (int)rs.StatusCode; using (var sr = new StreamReader(rs.GetResponseStream(), Encoding.UTF8)) text = sr.ReadToEnd(); }
                }
                catch (Exception ex) { code = 0; text = "{\"error\":\"failed\",\"error_description\":" + Q(ex.Message) + "}"; }
                finally { try { if (hl != null) hl.Close(); } catch { } }
                f.Js("window.onOAuth&&window.onOAuth({\"id\":" + rid + ",\"code\":" + code + ",\"text\":" + Q(text) + "})");
            }) { IsBackground = true }.Start();
        }

        // ---------- install location ----------
        public void openInstallDir()
        {
            try { Process.Start("explorer.exe", "\"" + AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\') + "\""); } catch { }
        }
        public string installDir() { return AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'); }

        public void runInstaller(string path)
        {
            try
            {
                // Prefer the Updater that Setup installed next to the app; it downloads and runs the new Setup itself.
                string upd = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Updater.exe");
                string target = File.Exists(upd) ? upd : path;
                string args = File.Exists(upd) ? "" : "/update"; // the Updater downloads and verifies the Setup itself
                if (!File.Exists(target)) return;
                Process.Start(new ProcessStartInfo(target, args) { UseShellExecute = true });
                f.Do(delegate { Application.Exit(); });
            }
            catch { }
        }

        public void installApk(string uri) { }

        public void showFile(string path)
        {
            try { Process.Start("explorer.exe", "/select,\"" + path + "\""); } catch { }
        }

        public void openFile(string path)
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
        }
    }
}
