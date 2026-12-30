using System.Diagnostics;
using System.Text.Json;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;
using TraceMe.Services;

namespace TraceMe.Desktop;

/// <summary>
/// 原生 Windows 桌面软件外壳（WinForms + WebView2）：
/// - 独立窗口、任务栏图标、无控制台黑框、Windows 11 深色标题栏自适应
/// - WebView2 缓存固定存放于 D 盘 data\webview2，不污染 C 盘
/// - 统一系统托盘图标；点 X 最小化到托盘继续后台监测 CS2
/// </summary>
public sealed class DesktopMainForm : Form
{
    readonly string _baseUrl;
    readonly Action _onMark;
    readonly Action _onQuit;
    readonly Func<string> _getDataDir;
    readonly NotifyIcon _tray;
    readonly ContextMenuStrip _trayMenu;
    readonly WebView2 _web;
    readonly Label _fallbackLabel;
    readonly Icon _appIcon;

    const int MarkKey = 0x541;
    bool _registered, _suspending;
    [DllImport("user32.dll")]
    static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr window, int id);

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 && m.WParam == MarkKey && _registered)
        {
            _onMark();
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (_registered) UnregisterHotKey(Handle, MarkKey);
        _registered = false;
        base.OnHandleDestroyed(e);
    }

    bool _allowClose;
    bool _shownHideTip;

    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public DesktopMainForm(string baseUrl, Action onMark, Action onQuit, Func<string> getDataDir)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _onMark = onMark;
        _onQuit = onQuit;
        _getDataDir = getDataDir;

        _appIcon = CreateAppIcon();

        Text = "TraceMe — CS2 完美平台网络监测";
        Icon = _appIcon;
        RestoreWindow();
        BackColor = IsDarkMode() ? Color.FromArgb(17, 17, 19) : Color.FromArgb(245, 245, 247);

        _web = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = BackColor
        };
        _fallbackLabel = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            Visible = false,
            ForeColor = IsDarkMode() ? Color.FromArgb(245, 245, 247) : Color.FromArgb(29, 29, 31),
            Font = new Font("Microsoft YaHei UI", 11f),
            Text = "正在初始化桌面界面…"
        };
        Controls.Add(_web);
        Controls.Add(_fallbackLabel);

        // 统一系统托盘菜单
        _trayMenu = new ContextMenuStrip();
        _trayMenu.Items.Add("显示主窗口", null, (_, _) => ShowAndActivate());
        _trayMenu.Items.Add("CS2 实时监测", null, (_, _) => { ShowAndActivate(); NavigateTo("/#/cs2"); });
        _trayMenu.Items.Add("立即标记卡顿 (F8)", null, (_, _) => _onMark());
        _trayMenu.Items.Add("在浏览器中打开", null, (_, _) => OpenInBrowser(_baseUrl + "/#/cs2"));
        _trayMenu.Items.Add("打开数据目录", null, (_, _) => OpenDataDir());
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add("完全退出 TraceMe", null, (_, _) => QuitFromTray());

        _tray = new NotifyIcon
        {
            Icon = _appIcon,
            Text = "TraceMe CS2 网络监测",
            ContextMenuStrip = _trayMenu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => ShowAndActivate();
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowAndActivate(); };

        var hotkey = new ToolStripMenuItem("本次运行启用全局 F8");
        hotkey.Click += (_, _) =>
        {
            if (_registered) _registered = !UnregisterHotKey(Handle, MarkKey);
            else if (!(_registered = RegisterHotKey(Handle, MarkKey, 0x4000, (uint)Keys.F8)))
                ShowBalloon("无法启用全局 F8", "快捷键可能已被占用，仍可使用托盘打点。");
            hotkey.Checked = _registered;
        };
        _trayMenu.Items.Insert(3, hotkey);

        VisibleChanged += (_, _) => UpdateWebActivity();
        Resize += (_, _) =>
        {
            if (WindowState != FormWindowState.Minimized)
                _maximized = WindowState == FormWindowState.Maximized;
            UpdateWebActivity();
        };
        ResizeEnd += (_, _) => SaveWindow();
        Load += async (_, _) =>
        {
            ApplyDarkTitleBar();
            await InitializeWebViewAsync();
        };
    }

    sealed record WindowLayout(string ScreenName, int X, int Y, int Width, int Height,
        int Dpi, bool Maximized, double Zoom);

    string LayoutPath => Path.Combine(_getDataDir(), "desktop-window.json");
    bool _maximized, _quitting;
    double _zoom = 1;

    void RestoreWindow()
    {
        WindowLayout? saved = null;
        try
        {
            if (File.Exists(LayoutPath))
                saved = JsonSerializer.Deserialize<WindowLayout>(File.ReadAllText(LayoutPath));
        }
        catch (Exception ex) { Debug.WriteLine(ex); }

        if (saved is not { Width: > 0, Height: > 0, Dpi: >= 48 and <= 960 }) saved = null;
        var screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == saved?.ScreenName);
        var work = (screen ?? Screen.PrimaryScreen ?? Screen.FromPoint(Point.Empty)).WorkingArea;
        StartPosition = FormStartPosition.Manual;
        Location = work.Location;
        // Create the handle on the chosen display before reading its per-monitor DPI.
        _ = Handle;
        double scale = (double)DeviceDpi / (saved?.Dpi ?? 96);
        int Pixels(int value) => (int)Math.Round(value * scale);
        MinimumSize = new Size(Math.Min(960, work.Width), Math.Min(640, work.Height));
        int w = Math.Clamp(Pixels(saved?.Width ?? 1280), MinimumSize.Width, work.Width);
        int h = Math.Clamp(Pixels(saved?.Height ?? 820), MinimumSize.Height, work.Height);
        int x = screen == null ? (work.Width - w) / 2 : Pixels(saved!.X);
        int y = screen == null ? (work.Height - h) / 2 : Pixels(saved!.Y);
        Bounds = new Rectangle(work.X + Math.Clamp(x, 0, work.Width - w),
            work.Y + Math.Clamp(y, 0, work.Height - h), w, h);
        if (saved is { Zoom: >= 0.25 and <= 5 }) _zoom = saved.Zoom;
        _maximized = saved?.Maximized == true;
        if (_maximized) WindowState = FormWindowState.Maximized;
    }

    void SaveWindow()
    {
        try
        {
            var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            var screen = Screen.FromRectangle(bounds);
            var work = screen.WorkingArea;
            var layout = new WindowLayout(screen.DeviceName, bounds.X - work.X, bounds.Y - work.Y,
                bounds.Width, bounds.Height, DeviceDpi, _maximized, _zoom);
            var path = LayoutPath;
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(layout));
            File.Move(path + ".tmp", path, true);
        }
        catch (Exception ex) { Debug.WriteLine(ex); }
    }

    void QuitFromTray()
    {
        if (_quitting) return;
        _quitting = true;
        _tray.Visible = false;
        Hide();
        // Host shutdown invokes synchronous cancellation callbacks, including probe cleanup.
        _ = Task.Run(_onQuit);
    }

    // Only suspend the embedded page. ETW, GSI and storage run in the host.
    async void UpdateWebActivity()
    {
        if (_quitting || Disposing || IsDisposed || _web.IsDisposed) return;
        try
        {
            if (_web.CoreWebView2 is not { } core) return;
            bool active = Visible && WindowState != FormWindowState.Minimized;
            _web.Visible = active;
            if (active)
            {
                core.Resume();
                return;
            }
            if (_suspending || core.IsSuspended) return;
            _suspending = true;
            try
            {
                await core.TrySuspendAsync();
                if (!IsDisposed && Visible && WindowState != FormWindowState.Minimized) core.Resume();
            }
            finally { _suspending = false; }
        }
        catch (Exception e) { Debug.WriteLine(e.Message); }
    }

    void ApplyDarkTitleBar()
    {
        try
        {
            if (Environment.OSVersion.Version.Major >= 10)
            {
                int useDark = IsDarkMode() ? 1 : 0;
                DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));
            }
        }
        catch { }
    }

    static bool IsDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int v) return v == 0;
        }
        catch { }
        return false;
    }

    async Task InitializeWebViewAsync()
    {
        try
        {
            var userDataDir = Path.Combine(_getDataDir(), "webview2");
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataDir);
            await _web.EnsureCoreWebView2Async(env);

            var core = _web.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.IsZoomControlEnabled = true;
            _web.ZoomFactor = _zoom;
            _web.ZoomFactorChanged += (_, _) => _zoom = _web.ZoomFactor;
            core.Settings.AreDevToolsEnabled = false;

            // 外链与 _blank 报告页面交由系统默认浏览器打开，避免丢失主窗口
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (!string.IsNullOrWhiteSpace(e.Uri))
                    OpenInBrowser(e.Uri);
            };

            core.DocumentTitleChanged += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(core.DocumentTitle))
                    Text = core.DocumentTitle.Contains("TraceMe") ? core.DocumentTitle : $"{core.DocumentTitle} — TraceMe";
            };

            core.NavigationCompleted += (_, _) => UpdateWebActivity();
            core.Navigate(_baseUrl + "/#/cs2");
        }
        catch (Exception ex)
        {
            _web.Visible = false;
            _fallbackLabel.Visible = true;
            _fallbackLabel.Text =
                "未能启动内置桌面渲染组件（WebView2），已自动在系统浏览器中打开界面。\r\n" +
                $"原因：{ex.Message}\r\n\r\n" +
                $"本地地址：{_baseUrl}/#/cs2";
            OpenInBrowser(_baseUrl + "/#/cs2");
        }
    }

    void NavigateTo(string path)
    {
        try
        {
            if (_web.CoreWebView2 != null)
                _web.CoreWebView2.Navigate(_baseUrl + path);
            else
                OpenInBrowser(_baseUrl + path);
        }
        catch { }
    }

    void OpenDataDir()
    {
        try
        {
            var dir = _getDataDir();
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch { }
    }

    static void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    public void ShowAndActivate()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(ShowAndActivate); } catch { } return; }
        if (_quitting) return;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = _maximized ? FormWindowState.Maximized : FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    public void ShowBalloon(string title, string text)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(() => ShowBalloon(title, text)); } catch { } return; }
        try
        {
            _tray.ShowBalloonTip(4000,
                string.IsNullOrWhiteSpace(title) ? "TraceMe" : title,
                string.IsNullOrWhiteSpace(text) ? "" : text,
                ToolTipIcon.Info);
        }
        catch { }
    }

    public void ForceExit()
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(ForceExit); } catch { } return; }
        _allowClose = true;
        _tray.Visible = false;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        SaveWindow();
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!_shownHideTip)
            {
                _shownHideTip = true;
                ShowBalloon("TraceMe 正在后台监测", "已最小化到右下角系统托盘继续记录网络数据，右键托盘可完全退出。");
            }
            return;
        }
        _tray.Visible = false;
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Dispose();
            _trayMenu.Dispose();
            _web.Dispose();
            _appIcon.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool DestroyIcon(IntPtr hIcon);

    static Icon CreateAppIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted != null) return extracted;
            }
        }
        catch { }

        // 回退绘制：与 Assets\app.ico 视觉保持一致（深空蓝玻璃圆角 + 脉冲 + 翠绿在线点）
        using var bmp = new Bitmap(64, 64);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgPath = RoundedRect(new Rectangle(3, 3, 58, 58), 14);
        using var bgBrush = new LinearGradientBrush(
            new Point(0, 3), new Point(0, 61),
            Color.FromArgb(32, 62, 104), Color.FromArgb(8, 17, 32));
        g.FillPath(bgBrush, bgPath);

        var pts = new[]
        {
            new PointF(11, 36),
            new PointF(20, 36),
            new PointF(25, 29),
            new PointF(31, 44),
            new PointF(39, 22),
            new PointF(45, 36),
            new PointF(53, 36)
        };
        using var glowPen = new Pen(Color.FromArgb(95, 10, 132, 255), 5.5f)
        { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var mainPen = new Pen(Color.White, 2.8f)
        { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(glowPen, pts);
        g.DrawLines(mainPen, pts);

        using var dotHalo = new SolidBrush(Color.FromArgb(95, 48, 209, 88));
        using var dotBrush = new SolidBrush(Color.FromArgb(48, 209, 88));
        g.FillEllipse(dotHalo, 33.5f, 16.5f, 11f, 11f);
        g.FillEllipse(dotBrush, 36f, 19f, 6f, 6f);

        using var borderPen = new Pen(Color.FromArgb(62, 255, 255, 255), 1f);
        g.DrawPath(borderPen, bgPath);

        var hIcon = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(hIcon).Clone(); }
        finally { DestroyIcon(hIcon); }
    }

    static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>单实例检测与唤醒已有桌面窗口。</summary>
public static class DesktopRunner
{
    public static Mutex? TryAcquireSingleInstance(int port)
    {
        bool created;
        var mutex = new Mutex(true, @"Local\TraceMe_CS2_Desktop_SingleInstance", out created);
        if (created) return mutex;

        mutex.Dispose();
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/api/desktop/show");
            req.Headers.Add("X-TraceMe", "1");
            http.Send(req);
        }
        catch { }
        return null;
    }

    public static (DesktopMainForm form, Thread thread) StartShell(
        string baseUrl,
        Action onMark,
        Action onQuit,
        Func<string> getDataDir)
    {
        DesktopMainForm? created = null;
        var ready = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            created = new DesktopMainForm(baseUrl, onMark, onQuit, getDataDir);
            ready.Set();
            Application.Run(created);
        })
        {
            IsBackground = false,
            Name = "traceme-desktop-ui"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return (created!, thread);
    }
}
