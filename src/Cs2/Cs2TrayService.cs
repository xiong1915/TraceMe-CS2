using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TraceMe.Cs2;

/// <summary>
/// 纯 Win32 原生系统托盘与可选开机自启（无需引入 WinForms）。
/// 托盘菜单支持：打开 CS2 实时监测 / 立即标记卡顿 / 打开数据目录 / 退出 TraceMe。
/// </summary>
public sealed class Cs2TrayService : IDisposable
{
    public const string AutoStartRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string AutoStartValueName = "TraceMe";

    const int WM_USER = 0x0400;
    const int WM_TRAY = WM_USER + 20;
    const int WM_COMMAND = 0x0111;
    const int WM_DESTROY = 0x0002;
    const int WM_RBUTTONUP = 0x0205;
    const int WM_LBUTTONDBLCLK = 0x0203;
    const uint NIM_ADD = 0, NIM_DELETE = 2, NIM_MODIFY = 1;
    const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10;
    const uint MF_STRING = 0x0000, MF_SEPARATOR = 0x0800;
    const uint TPM_RIGHTBUTTON = 0x0002;

    const int CMD_OPEN = 1001;
    const int CMD_MARK = 1002;
    const int CMD_DATA = 1003;
    const int CMD_EXIT = 1004;

    readonly string _url;
    readonly Action _onMark;
    readonly Action _onExit;
    readonly Func<string> _getDataDir;
    Thread? _thread;
    IntPtr _hwnd;
    bool _iconAdded;
    WndProc? _wndProcKeepAlive;
    volatile bool _disposed;

    delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSW
    {
        public uint style;
        public WndProc lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int x; public int y; }
    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X; public int Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassW(ref WNDCLASSW wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowExW(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern int GetMessageW(out MSG msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern IntPtr LoadIconW(IntPtr hInst, IntPtr name);
    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenuW(IntPtr hMenu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] static extern bool TrackPopupMenu(IntPtr hMenu, uint flags, int x, int y, int res, IntPtr hWnd, IntPtr rect);
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr hMenu);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIconW(uint msg, ref NOTIFYICONDATAW data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string? mod);

    public Cs2TrayService(string url, Action onMark, Action onExit, Func<string> getDataDir)
    {
        _url = url;
        _onMark = onMark;
        _onExit = onExit;
        _getDataDir = getDataDir;
    }

    public void Start()
    {
        if (!OperatingSystem.IsWindows() || _thread != null) return;
        _thread = new Thread(RunLoop) { IsBackground = true, Name = "cs2-tray" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public void ShowBalloon(string title, string text)
    {
        if (!OperatingSystem.IsWindows() || !_iconAdded || _hwnd == IntPtr.Zero) return;
        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_INFO,
            szInfoTitle = title.Length > 60 ? title[..60] : title,
            szInfo = text.Length > 250 ? text[..250] : text,
            dwInfoFlags = 1 // NIIF_INFO
        };
        try { Shell_NotifyIconW(NIM_MODIFY, ref nid); } catch { }
    }

    void RunLoop()
    {
        try
        {
            var inst = GetModuleHandleW(null);
            _wndProcKeepAlive = WindowProc;
            var cls = "TraceMeTray_" + Guid.NewGuid().ToString("n")[..8];
            var wc = new WNDCLASSW { lpfnWndProc = _wndProcKeepAlive, hInstance = inst, lpszClassName = cls };
            RegisterClassW(ref wc);
            _hwnd = CreateWindowExW(0, cls, "TraceMe Tray", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) return;

            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = WM_TRAY,
                hIcon = LoadIconW(IntPtr.Zero, (IntPtr)32512), // IDI_APPLICATION
                szTip = "TraceMe CS2 网络监测"
            };
            _iconAdded = Shell_NotifyIconW(NIM_ADD, ref nid);

            while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }

            if (_iconAdded) Shell_NotifyIconW(NIM_DELETE, ref nid);
        }
        catch { }
    }

    IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_TRAY)
        {
            int evt = lParam.ToInt32();
            if (evt == WM_LBUTTONDBLCLK) OpenUi();
            else if (evt == WM_RBUTTONUP) ShowContextMenu(hWnd);
            return IntPtr.Zero;
        }
        if (msg == WM_COMMAND)
        {
            switch (wParam.ToInt32() & 0xFFFF)
            {
                case CMD_OPEN: OpenUi(); break;
                case CMD_MARK: _onMark(); break;
                case CMD_DATA:
                    try { Process.Start(new ProcessStartInfo("explorer.exe", _getDataDir()) { UseShellExecute = true }); } catch { }
                    break;
                case CMD_EXIT: _onExit(); break;
            }
            return IntPtr.Zero;
        }
        if (msg == WM_DESTROY) { PostQuitMessage(0); return IntPtr.Zero; }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    void ShowContextMenu(IntPtr hWnd)
    {
        var menu = CreatePopupMenu();
        AppendMenuW(menu, MF_STRING, CMD_OPEN, "打开 CS2 实时监测");
        AppendMenuW(menu, MF_STRING, CMD_MARK, "立即标记卡顿 (F8)");
        AppendMenuW(menu, MF_STRING, CMD_DATA, "打开数据目录");
        AppendMenuW(menu, MF_SEPARATOR, 0, null);
        AppendMenuW(menu, MF_STRING, CMD_EXIT, "退出 TraceMe");
        GetCursorPos(out var pt);
        SetForegroundWindow(hWnd);
        TrackPopupMenu(menu, TPM_RIGHTBUTTON, pt.X, pt.Y, 0, hWnd, IntPtr.Zero);
        DestroyMenu(menu);
    }

    void OpenUi()
    {
        try { Process.Start(new ProcessStartInfo(_url.TrimEnd('/') + "/#/cs2") { UseShellExecute = true }); } catch { }
    }

    public static bool IsAutoStartEnabled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRegKey, false);
            return key?.GetValue(AutoStartValueName) is string v && !string.IsNullOrWhiteSpace(v);
        }
        catch { return false; }
    }

    public static (bool ok, string? error) SetAutoStart(bool enable)
    {
        if (!OperatingSystem.IsWindows()) return (false, "仅支持 Windows 系统");
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRegKey, true) ?? Registry.CurrentUser.CreateSubKey(AutoStartRegKey);
            if (enable)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe)) return (false, "无法获取当前可执行文件路径");
                key.SetValue(AutoStartValueName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(AutoStartValueName, false);
            }
            return (true, null);
        }
        catch (Exception e)
        {
            return (false, e.Message);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hwnd != IntPtr.Zero)
        {
            try { PostMessageW(_hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero); DestroyWindow(_hwnd); } catch { }
        }
    }
}
