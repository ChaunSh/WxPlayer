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
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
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
    private NewPlayer.Models.HotkeySettings _hotkeys = new();

    public event Action? ShowMainWindowRequested;
    public event Action? PlayPauseRequested;
    public event Action? NextTrackRequested;
    public event Action? PrevTrackRequested;
    public event Action? ToggleDesktopLyricRequested;
    public event Action? ToggleLockDesktopLyricRequested;
    public event Action? ExitRequested;

    public Func<bool>? IsDesktopLyricLockedQuery { get; set; }
    public Func<bool>? IsDesktopLyricEnabledQuery { get; set; }

    public void Attach(nint hwnd, string iconPath, bool enableHotkeys, NewPlayer.Models.HotkeySettings? hotkeys = null)
    {
        _hwnd = hwnd;
        _wndProcDelegate = CustomWndProc;
        var ptr = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate);
        _origWndProc = SetWindowLongPtrW(_hwnd, GWLP_WNDPROC, ptr);

        _hIcon = File.Exists(iconPath)
            ? LoadImageW(0, iconPath, 1 /* IMAGE_ICON */, 32, 32, 0x0010 /* LR_LOADFROMFILE */)
            : LoadIconW(0, 32512);

        AddTrayIcon();
        ApplyHotkeys(enableHotkeys, hotkeys);
    }

    public void SetGlobalHotkeysEnabled(bool enabled) => ApplyHotkeys(enabled, _hotkeys);

    public List<string> ApplyHotkeys(bool enabled, NewPlayer.Models.HotkeySettings? hotkeys)
    {
        var failed = new List<string>();
        _hotkeys = hotkeys ?? new NewPlayer.Models.HotkeySettings();
        if (_hwnd == 0) return failed;

        UnregisterAllHotkeys();
        if (!enabled) return failed;

        void TryReg(int id, string? spec, string label)
        {
            if (string.IsNullOrWhiteSpace(spec)) return;
            if (!NewPlayer.Models.HotkeySettings.TryParse(spec, out uint mods, out uint vk)) return;
            if (!RegisterHotKey(_hwnd, id, mods | MOD_NOREPEAT, vk))
                failed.Add($"{label} ({NewPlayer.Models.HotkeySettings.ToDisplayLabel(spec)})");
        }

        TryReg(HK_PLAY_PAUSE, _hotkeys.PlayPause, "播放/暂停");
        TryReg(HK_NEXT, _hotkeys.NextTrack, "下一首");
        TryReg(HK_PREV, _hotkeys.PrevTrack, "上一首");
        TryReg(HK_TOGGLE_LYRIC, _hotkeys.ToggleDesktopLyric, "显示/隐藏桌面歌词");
        TryReg(HK_LOCK_LYRIC, _hotkeys.ToggleLockDesktopLyric, "锁定/解锁桌面歌词");
        _hotkeysRegistered = true;
        return failed;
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
            szTip = "WxPlayer · 轻量网易云音乐"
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

            static string Suffix(string? spec) =>
                string.IsNullOrWhiteSpace(spec) ? string.Empty : $" ({NewPlayer.Models.HotkeySettings.ToDisplayLabel(spec)})";

            AppendMenuW(hMenu, 0, CMD_SHOW, "显示主窗口");
            AppendMenuW(hMenu, 0x0800 /* MF_SEPARATOR */, 0, string.Empty);
            AppendMenuW(hMenu, 0, CMD_PLAY_PAUSE, $"播放 / 暂停{Suffix(_hotkeys.PlayPause)}");
            AppendMenuW(hMenu, 0, CMD_NEXT, $"下一首{Suffix(_hotkeys.NextTrack)}");
            AppendMenuW(hMenu, 0x0800, 0, string.Empty);
            AppendMenuW(hMenu, 0, CMD_TOGGLE_LYRIC, (lyricOn ? "隐藏桌面歌词" : "显示桌面歌词") + Suffix(_hotkeys.ToggleDesktopLyric));
            AppendMenuW(hMenu, 0, CMD_LOCK_LYRIC, (lyricLocked ? "解锁桌面歌词" : "锁定桌面歌词") + Suffix(_hotkeys.ToggleLockDesktopLyric));
            AppendMenuW(hMenu, 0x0800, 0, string.Empty);
            AppendMenuW(hMenu, 0, CMD_EXIT, "退出 WxPlayer");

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
