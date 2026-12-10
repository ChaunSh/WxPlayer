using System.Runtime.InteropServices;

namespace NewPlayer.Services;

/// <summary>
/// Pure Win32 system tray icon (Shell_NotifyIconW) and global hotkeys (RegisterHotKey)
/// without pulling in System.Windows.Forms.
/// </summary>
public sealed class TrayAndHotkeyService : IDisposable
{
    private const uint WM_USER = 0x0400;
    private const uint WM_TRAYICON = WM_USER + 42;
    private const uint WM_HOTKEY = 0x0312;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;

    private const int HK_PLAY_PAUSE = 9001;
    private const int HK_NEXT = 9002;
    private const int HK_PREV = 9003;
    private const int HK_TOGGLE_LYRIC = 9004;
    private const int HK_LOCK_LYRIC = 9005;

    private const uint CMD_SHOW = 1001;
    private const uint CMD_PLAY_PAUSE = 1002;
    private const uint CMD_NEXT = 1003;
    private const uint CMD_TOGGLE_LYRIC = 1004;
    private const uint CMD_LOCK_LYRIC = 1005;
    private const uint CMD_EXIT = 1006;

    private const int GWLP_WNDPROC = -4;

    private nint _hwnd;
    private nint _origWndProc;
    private nint _hIcon;
    private WndProcDelegate? _wndProcDelegate;
    private bool _trayAdded;
    private bool _hotkeysRegistered;

    public event Action? ShowMainWindowRequested;
    public event Action? PlayPauseRequested;
    public event Action? NextTrackRequested;
    public event Action? PrevTrackRequested;
    public event Action? ToggleDesktopLyricRequested;
    public event Action? ToggleLockDesktopLyricRequested;
    public event Action? ExitRequested;

    public Func<bool>? IsDesktopLyricLockedQuery { get; set; }
    public Func<bool>? IsDesktopLyricEnabledQuery { get; set; }

    public void Attach(nint hwnd, string iconPath, bool enableHotkeys)
    {
        _hwnd = hwnd;
        _wndProcDelegate = CustomWndProc;
        var ptr = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate);
        _origWndProc = SetWindowLongPtrW(_hwnd, GWLP_WNDPROC, ptr);

        _hIcon = File.Exists(iconPath)
            ? LoadImageW(0, iconPath, 1 /* IMAGE_ICON */, 32, 32, 0x0010 /* LR_LOADFROMFILE */)
            : LoadIconW(0, 32512);

        AddTrayIcon();
        SetGlobalHotkeysEnabled(enableHotkeys);
    }

    public void SetGlobalHotkeysEnabled(bool enabled)
    {
        if (_hwnd == 0) return;
        if (enabled && !_hotkeysRegistered)
        {
            RegisterHotKey(_hwnd, HK_PLAY_PAUSE, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x50);   // Ctrl+Alt+P
            RegisterHotKey(_hwnd, HK_NEXT, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x27);         // Ctrl+Alt+Right
            RegisterHotKey(_hwnd, HK_PREV, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x25);         // Ctrl+Alt+Left
            RegisterHotKey(_hwnd, HK_TOGGLE_LYRIC, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x44); // Ctrl+Alt+D
            RegisterHotKey(_hwnd, HK_LOCK_LYRIC, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x4C);   // Ctrl+Alt+L
            _hotkeysRegistered = true;
        }
        else if (!enabled && _hotkeysRegistered)
        {
            UnregisterAllHotkeys();
        }
    }

    private void AddTrayIcon()
    {
        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _hIcon,
            szTip = "NewPlayer · 轻量网易云音乐"
        };
        _trayAdded = Shell_NotifyIconW(NIM_ADD, ref nid);
    }

    private void ShowTrayContextMenu()
    {
        nint hMenu = CreatePopupMenu();
        if (hMenu == 0) return;
        try
        {
            bool lyricOn = IsDesktopLyricEnabledQuery?.Invoke() == true;
            bool lyricLocked = IsDesktopLyricLockedQuery?.Invoke() == true;

            AppendMenuW(hMenu, 0, CMD_SHOW, "显示主窗口");
            AppendMenuW(hMenu, 0x0800 /* MF_SEPARATOR */, 0, string.Empty);
            AppendMenuW(hMenu, 0, CMD_PLAY_PAUSE, "播放 / 暂停 (Ctrl+Alt+P)");
            AppendMenuW(hMenu, 0, CMD_NEXT, "下一首 (Ctrl+Alt+→)");
            AppendMenuW(hMenu, 0x0800, 0, string.Empty);
            AppendMenuW(hMenu, 0, CMD_TOGGLE_LYRIC, lyricOn ? "隐藏桌面歌词 (Ctrl+Alt+D)" : "显示桌面歌词 (Ctrl+Alt+D)");
            AppendMenuW(hMenu, 0, CMD_LOCK_LYRIC, lyricLocked ? "解锁桌面歌词 (Ctrl+Alt+L)" : "锁定桌面歌词 (Ctrl+Alt+L)");
            AppendMenuW(hMenu, 0x0800, 0, string.Empty);
            AppendMenuW(hMenu, 0, CMD_EXIT, "退出 NewPlayer");

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            uint cmd = TrackPopupMenu(hMenu, 0x0100 /* TPM_RETURNCMD */ | 0x0002 /* TPM_RIGHTBUTTON */, pt.X, pt.Y, 0, _hwnd, 0);
            switch (cmd)
            {
                case CMD_SHOW: ShowMainWindowRequested?.Invoke(); break;
                case CMD_PLAY_PAUSE: PlayPauseRequested?.Invoke(); break;
                case CMD_NEXT: NextTrackRequested?.Invoke(); break;
                case CMD_TOGGLE_LYRIC: ToggleDesktopLyricRequested?.Invoke(); break;
                case CMD_LOCK_LYRIC: ToggleLockDesktopLyricRequested?.Invoke(); break;
                case CMD_EXIT: ExitRequested?.Invoke(); break;
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private nint CustomWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_TRAYICON)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == WM_LBUTTONDBLCLK)
                ShowMainWindowRequested?.Invoke();
            else if (mouseMsg == WM_RBUTTONUP)
                ShowTrayContextMenu();
            return 0;
        }

        if (msg == WM_HOTKEY)
        {
            switch (wParam.ToInt32())
            {
                case HK_PLAY_PAUSE: PlayPauseRequested?.Invoke(); break;
                case HK_NEXT: NextTrackRequested?.Invoke(); break;
                case HK_PREV: PrevTrackRequested?.Invoke(); break;
                case HK_TOGGLE_LYRIC: ToggleDesktopLyricRequested?.Invoke(); break;
                case HK_LOCK_LYRIC: ToggleLockDesktopLyricRequested?.Invoke(); break;
            }
            return 0;
        }

        return CallWindowProcW(_origWndProc, hwnd, msg, wParam, lParam);
    }

    private void UnregisterAllHotkeys()
    {
        if (!_hotkeysRegistered || _hwnd == 0) return;
        foreach (int id in new[] { HK_PLAY_PAUSE, HK_NEXT, HK_PREV, HK_TOGGLE_LYRIC, HK_LOCK_LYRIC })
            UnregisterHotKey(_hwnd, id);
        _hotkeysRegistered = false;
    }

    public void Dispose()
    {
        UnregisterAllHotkeys();
        if (_trayAdded && _hwnd != 0)
        {
            var nid = new NOTIFYICONDATAW { cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(), hWnd = _hwnd, uID = 1 };
            Shell_NotifyIconW(NIM_DELETE, ref nid);
            _trayAdded = false;
        }
        if (_origWndProc != 0 && _hwnd != 0)
        {
            SetWindowLongPtrW(_hwnd, GWLP_WNDPROC, _origWndProc);
            _origWndProc = 0;
        }
        if (_hIcon != 0)
        {
            DestroyIcon(_hIcon);
            _hIcon = 0;
        }
    }

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadImageW(nint hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint hWnd, int id);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(nint hMenu, uint uFlags, int x, int y, int nReserved, nint hWnd, nint prcRect);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    private static extern nint CallWindowProcW(nint lpPrevWndFunc, nint hWnd, uint msg, nint wParam, nint lParam);
}
