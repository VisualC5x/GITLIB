using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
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
        static void Main()
        {
            bool created;
            using (var mtx = new Mutex(true, "GITLIB.SingleInstance", out created))
            {
                if (!created)
                {
                    // Already running: bring the existing window to the front.
                    IntPtr h = FindWindow(null, "GITLIB");
                    if (h != IntPtr.Zero) { ShowWindow(h, 9); SetForegroundWindow(h); }
                    return;
                }
                try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)12288; }
                catch { try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { } }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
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

        public MainForm()
        {
            Text = "GITLIB";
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

        public void SetTitle(string t) { Do(delegate { Text = t; }); }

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
            core.Navigate("https://" + HOST + "/index.html");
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
                    if (src != null && File.Exists(src))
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
                    e.Response = env.CreateWebResourceResponse(ms, 200, "OK", "Content-Type: " + Mime(full) + "\nCache-Control: no-store");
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

        static string Q(string s)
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
                        f.Js("window.onPicked&&window.onPicked({\"kind\":\"zip\",\"uri\":" + Q(d.FileName) + ",\"name\":" + Q(Path.GetFileName(d.FileName)) + "})");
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
                        f.Js("window.onPicked&&window.onPicked({\"kind\":\"folder\",\"uri\":" + Q(d.SelectedPath) + ",\"name\":" + Q(Path.GetFileName(d.SelectedPath.TrimEnd('\\'))) + "})");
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
        public void startKeepAlive(string title, string text) { f.SetTitle("GITLIB · " + title); }
        public void progress(string title, string text, object pct)
        {
            int p = -1; try { p = Convert.ToInt32(pct); } catch { }
            f.SetTitle(p >= 0 ? "GITLIB · " + p + "%" : "GITLIB · " + title);
        }
        public void stopKeepAlive() { f.SetTitle("GITLIB"); }
        public void notifyDone(string title, string text) { f.Balloon(title, text); }

        // ---------- network ----------
        static HttpWebResponse OpenFollow(string url, string token, string accept)
        {
            string u = url, tok = token, acc = accept;
            for (int i = 0; i < 6; i++)
            {
                var rq = (HttpWebRequest)WebRequest.Create(u);
                rq.AllowAutoRedirect = false;
                rq.Timeout = 30000; rq.ReadWriteTimeout = 60000;
                rq.UserAgent = "GITLIB";
                if (!string.IsNullOrEmpty(tok)) rq.Headers["Authorization"] = "Bearer " + tok;
                rq.Accept = string.IsNullOrEmpty(acc) ? "application/vnd.github+json" : acc;
                HttpWebResponse rs;
                try { rs = (HttpWebResponse)rq.GetResponse(); }
                catch (WebException ex) { if (ex.Response == null) throw; rs = (HttpWebResponse)ex.Response; }
                int code = (int)rs.StatusCode;
                if (code >= 301 && code <= 308)
                {
                    string l = rs.Headers["Location"]; rs.Close();
                    if (string.IsNullOrEmpty(l)) throw new IOException("Bad redirect");
                    u = new Uri(new Uri(u), l).ToString(); tok = null; acc = "*/*"; continue;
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
        public void runInstaller(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                Process.Start(new ProcessStartInfo(path, "/update") { UseShellExecute = true });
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
