using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace KeeprawMail.Services;

/// <summary>
/// 原生 Win32 系统托盘图标。没用任何第三方控件：隐藏消息窗口收托盘回调，GDI 直接画出未读数图标。
/// 只在 Windows 主程序中使用，业务逻辑仍在 Core。
/// </summary>
public sealed unsafe class TrayIconService : IDisposable
{
    private const uint WM_USER = 0x0400;
    private const uint WM_TRAYICON = WM_USER + 0x44;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_NULL = 0x0000;
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const int HWND_MESSAGE = -3;
    private const uint MF_STRING = 0x00000000;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const int DT_CENTER = 0x1;
    private const int DT_VCENTER = 0x4;
    private const int DT_SINGLELINE = 0x20;
    private const int TRANSPARENT = 1;
    private const int FW_BOLD = 700;
    private const uint FF_SWISS = 0x20;
    private const uint VARIABLE_PITCH = 0x2;
    private const uint DEFAULT_CHARSET = 1;

    private static readonly ConcurrentDictionary<IntPtr, TrayIconService> Instances = new();
    private static readonly object ClassGate = new();
    private static bool _classRegistered;
    private static readonly string ClassName = "KeeprawMailTrayMessageWindow";

    private readonly string _toolTipBase;
    private IntPtr _window;
    private IntPtr _icon;
    private int _unreadCount = -1;
    private bool _added;
    private bool _disposed;

    public event EventHandler? RestoreRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService(string toolTipBase = "KeeprawMail") => _toolTipBase = toolTipBase;

    public void Initialize()
    {
        if (_window != IntPtr.Zero) return;
        RegisterWindowClassOnce();
        _window = CreateWindowExW(0, ClassName, "", 0, 0, 0, 0, 0, new IntPtr(HWND_MESSAGE), IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        if (_window == IntPtr.Zero) throw new InvalidOperationException("创建托盘消息窗口失败，Win32 错误 " + Marshal.GetLastWin32Error());
        Instances[_window] = this;
        UpdateUnreadCount(0);
    }

    public void UpdateUnreadCount(int count)
    {
        count = Math.Max(0, count);
        if (count == _unreadCount && _added) return;
        _unreadCount = count;
        var newIcon = CreateUnreadIcon(count);
        var data = NotifyData(newIcon);
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        data.szTip = count == 0 ? _toolTipBase : $"{_toolTipBase} — {CountText(count)} 封未读";
        var command = _added ? NIM_MODIFY : NIM_ADD;
        if (!Shell_NotifyIconW(command, ref data))
        {
            DestroyIcon(newIcon);
            throw new InvalidOperationException("更新系统托盘图标失败，Win32 错误 " + Marshal.GetLastWin32Error());
        }
        _added = true;
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
        _icon = newIcon;
    }

    private NOTIFYICONDATAW NotifyData(IntPtr icon) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _window,
        uID = 1,
        uCallbackMessage = WM_TRAYICON,
        hIcon = icon,
        szTip = _toolTipBase,
    };

    private IntPtr HandleMessage(IntPtr hwnd, uint msg, UIntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_TRAYICON)
        {
            var mouse = (uint)(lParam.ToInt64() & 0xffffffff);
            if (mouse == WM_LBUTTONUP || mouse == WM_LBUTTONDBLCLK)
            {
                RestoreRequested?.Invoke(this, EventArgs.Empty);
                return IntPtr.Zero;
            }
            if (mouse == WM_RBUTTONUP)
            {
                ShowContextMenu(hwnd);
                return IntPtr.Zero;
            }
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void ShowContextMenu(IntPtr hwnd)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenuW(menu, MF_STRING, 1, "打开 KeeprawMail");
            AppendMenuW(menu, MF_STRING, 2, "退出");
            GetCursorPos(out var point);
            SetForegroundWindow(hwnd);
            var command = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, point.X, point.Y, 0, hwnd, IntPtr.Zero);
            PostMessageW(hwnd, WM_NULL, UIntPtr.Zero, IntPtr.Zero);
            if (command == 1) RestoreRequested?.Invoke(this, EventArgs.Empty);
            else if (command == 2) ExitRequested?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static void RegisterWindowClassOnce()
    {
        lock (ClassGate)
        {
            if (_classRegistered) return;
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, UIntPtr, IntPtr, IntPtr>)&TrayWndProc,
                hInstance = GetModuleHandleW(null),
                lpszClassName = ClassName,
            };
            if (RegisterClassExW(ref wc) == 0)
                throw new InvalidOperationException("注册托盘窗口类失败，Win32 错误 " + Marshal.GetLastWin32Error());
            _classRegistered = true;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static IntPtr TrayWndProc(IntPtr hwnd, uint msg, UIntPtr wParam, IntPtr lParam)
    {
        if (Instances.TryGetValue(hwnd, out var service)) return service.HandleMessage(hwnd, msg, wParam, lParam);
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static string CountText(int count) => count > 99 ? "99+" : count.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static IntPtr CreateUnreadIcon(int count)
    {
        const int size = 32;
        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) throw new InvalidOperationException("获取屏幕 DC 失败。");
        IntPtr memory = IntPtr.Zero, bitmap = IntPtr.Zero, mask = IntPtr.Zero, brush = IntPtr.Zero, font = IntPtr.Zero, oldBitmap = IntPtr.Zero, oldFont = IntPtr.Zero;
        try
        {
            memory = CreateCompatibleDC(screen);
            bitmap = CreateCompatibleBitmap(screen, size, size);
            oldBitmap = SelectObject(memory, bitmap);
            var rect = new RECT { Left = 0, Top = 0, Right = size, Bottom = size };
            brush = CreateSolidBrush(0x00D77800); // RGB(0,120,215)
            FillRect(memory, ref rect, brush);

            if (count > 0)
            {
                var text = CountText(count);
                var fontSize = text.Length == 1 ? -19 : text.Length == 2 ? -15 : -11;
                font = CreateFontW(fontSize, 0, 0, 0, FW_BOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, 0, VARIABLE_PITCH | FF_SWISS, "Segoe UI");
                oldFont = SelectObject(memory, font);
                SetBkMode(memory, TRANSPARENT);
                SetTextColor(memory, 0x00FFFFFF);
                DrawTextW(memory, text, text.Length, ref rect, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
                if (oldFont != IntPtr.Zero) SelectObject(memory, oldFont);
            }

            var zeroMask = new byte[size * 4];
            mask = CreateBitmap(size, size, 1, 1, zeroMask);
            var info = new ICONINFO { fIcon = true, hbmMask = mask, hbmColor = bitmap };
            var icon = CreateIconIndirect(ref info);
            if (icon == IntPtr.Zero) throw new InvalidOperationException("创建托盘未读数图标失败，Win32 错误 " + Marshal.GetLastWin32Error());
            return icon;
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero && memory != IntPtr.Zero) SelectObject(memory, oldBitmap);
            if (font != IntPtr.Zero) DeleteObject(font);
            if (brush != IntPtr.Zero) DeleteObject(brush);
            if (mask != IntPtr.Zero) DeleteObject(mask);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memory != IntPtr.Zero) DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_added)
        {
            var data = NotifyData(IntPtr.Zero);
            data.uFlags = 0;
            Shell_NotifyIconW(NIM_DELETE, ref data);
        }
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
        if (_window != IntPtr.Zero)
        {
            Instances.TryRemove(_window, out _);
            DestroyWindow(_window);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, nuint uIDNewItem, string lpNewItem);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr hMenu);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")] private static extern IntPtr CreateIconIndirect(ref ICONINFO iconInfo);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DrawTextW(IntPtr hdc, string lpchText, int cchText, ref RECT lprc, uint format);
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? lpModuleName);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, byte[] lpBits);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr ho);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr hdc, uint color);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateFontW(int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight, uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet, uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily, string pszFaceName);
}
