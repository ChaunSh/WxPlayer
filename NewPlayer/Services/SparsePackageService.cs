using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace NewPlayer.Services;

public enum SparseRegistrationState
{
    Pending,
    Active,
    RegisteredNeedsRestart,
    Failed
}

/// <summary>
/// Manages Windows 10/11 Sparse MSIX (Package with External Location) identity detection,
/// seamless version upgrades, and taskbar AppUserModelID / shortcut unification so pinned
/// Win32 shortcuts and packaged windows always share one crisp taskbar icon.
/// </summary>
public static class SparsePackageService
{
    public const string PackageFamilyName = "WxPlayer.App_pc1qcvc6zpb2w";
    public const string PackagedAppUserModelId = "WxPlayer.App_pc1qcvc6zpb2w!App";

    private const int ERROR_SUCCESS = 0;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;
    private const int WM_SETICON = 0x0080;
    private const int ICON_SMALL = 0;
    private const int ICON_BIG = 1;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const uint LR_DEFAULTSIZE = 0x0040;

    private static bool _needsDeferredUpgradeOnExit;
    private static nint _smallIcon;
    private static nint _bigIcon;

    public static SparseRegistrationState State { get; private set; } =
        HasPackageIdentity ? SparseRegistrationState.Active : SparseRegistrationState.Pending;

    public static string? LastError { get; private set; }
    public static bool NeedsCertTrust { get; private set; }

    public static event Action? StateChanged;

    public static bool HasPackageIdentity
    {
        get
        {
            uint length = 0;
            int rc = GetCurrentPackageFullName(ref length, 0);
            return rc == ERROR_INSUFFICIENT_BUFFER || rc == ERROR_SUCCESS;
        }
    }

    /// <summary>
    /// Must be called at the very start of Program.Main before creating any window so unpackaged
    /// launches and packaged launches always share the exact same taskbar AppUserModelID.
    /// </summary>
    public static void InitializeProcessIdentity()
    {
        if (!HasPackageIdentity)
        {
            try { _ = SetCurrentProcessExplicitAppUserModelID(PackagedAppUserModelId); }
            catch { }
        }
    }

    /// <summary>
    /// Stamps explicit taskbar relaunch properties and Win32 HICONs onto the main window so pinning
    /// or grouping on Windows 10/11 Taskbar never splits into a second button or shows a blank icon.
    /// </summary>
    public static void ApplyWindowShellProperties(nint hwnd, string? icoPath)
    {
        if (hwnd == 0) return;

        string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "WxPlayer.exe");
        try
        {
            Guid iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) == 0 && store is not null)
            {
                SetStringProperty(store, new PROPERTYKEY(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5), PackagedAppUserModelId); // PKEY_AppUserModel_ID
                if (File.Exists(exePath))
                {
                    SetStringProperty(store, new PROPERTYKEY(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 2), $"\"{exePath}\""); // PKEY_AppUserModel_RelaunchCommand
                    SetStringProperty(store, new PROPERTYKEY(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 3), $"{exePath},0");   // PKEY_AppUserModel_RelaunchIconResource
                    SetStringProperty(store, new PROPERTYKEY(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 4), "WxPlayer");       // PKEY_AppUserModel_RelaunchDisplayNameResource
                }
                store.Commit();
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(icoPath) && File.Exists(icoPath))
        {
            try
            {
                if (_smallIcon == 0)
                    _smallIcon = LoadImageW(0, icoPath, IMAGE_ICON, 32, 32, LR_LOADFROMFILE);
                if (_bigIcon == 0)
                    _bigIcon = LoadImageW(0, icoPath, IMAGE_ICON, 256, 256, LR_LOADFROMFILE | LR_DEFAULTSIZE);
                if (_smallIcon != 0) SendMessageW(hwnd, WM_SETICON, ICON_SMALL, _smallIcon);
                if (_bigIcon != 0) SendMessageW(hwnd, WM_SETICON, ICON_BIG, _bigIcon);
            }
            catch { }
        }
    }

    public static string GetStatusDescription()
    {
        if (HasPackageIdentity)
            return "稀疏包身份已生效，任务栏可显示原生播放状态徽章（播放 / 暂停 / 缓冲中）。";
        return State switch
        {
            SparseRegistrationState.RegisteredNeedsRestart =>
                "稀疏包已注册成功，重启 WxPlayer 后即可显示原生任务栏徽章。",
            SparseRegistrationState.Failed when NeedsCertTrust =>
                "稀疏包证书尚未被本机信任，任务栏徽章未启用（点击右侧“信任证书并注册”授权一次即可生效）。",
            SparseRegistrationState.Failed =>
                string.IsNullOrWhiteSpace(LastError)
                    ? "稀疏包注册失败，任务栏徽章未启用。"
                    : $"稀疏包注册失败，任务栏徽章未启用（{LastError}）。",
            _ => "正在检测稀疏包身份状态…"
        };
    }

    public static async Task<bool> EnsureRegisteredAsync()
    {
        _ = Task.Run(SyncUserShortcutsAumid);

        if (HasPackageIdentity)
        {
            CheckIfActivePackageNeedsUpgrade();
            SetState(SparseRegistrationState.Active, null, false);
            return true;
        }

        string baseDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        string msixPath = Path.Combine(baseDir, "WxPlayer.Sparse.msix");
        if (!File.Exists(msixPath))
        {
            SetState(SparseRegistrationState.Failed, "缺少 WxPlayer.Sparse.msix 清单包", false);
            return false;
        }

        try
        {
            var pm = new PackageManager();
            // Remove any stale/mismatched WxPlayer.App registration so certificate or version changes never block
            try
            {
                foreach (var oldPkg in pm.FindPackagesForUser(string.Empty, PackageFamilyName))
                    await pm.RemovePackageAsync(oldPkg.Id.FullName);
            }
            catch { }

            var msixUri = new Uri(msixPath);
            var extUri = new Uri(baseDir + Path.DirectorySeparatorChar);
            var opts = new AddPackageOptions
            {
                ExternalLocationUri = extUri,
                AllowUnsigned = false
            };
            var res = await pm.AddPackageByUriAsync(msixUri, opts);
            if (res.ExtendedErrorCode is null)
            {
                _ = Task.Run(() =>
                {
                    SyncUserShortcutsAumid();
                    SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, 0, 0);
                });
                SetState(HasPackageIdentity ? SparseRegistrationState.Active : SparseRegistrationState.RegisteredNeedsRestart, null, false);
                return true;
            }
            int hr = res.ExtendedErrorCode.HResult;
            bool certUntrusted = hr is unchecked((int)0x800B0109) or unchecked((int)0x800B010A) or unchecked((int)0x80073CF0);
            SetState(SparseRegistrationState.Failed, $"0x{hr:X8}", certUntrusted);
            return false;
        }
        catch (Exception ex)
        {
            int hr = ex.HResult;
            bool certUntrusted = hr is unchecked((int)0x800B0109) or unchecked((int)0x800B010A) or unchecked((int)0x80073CF0);
            SetState(SparseRegistrationState.Failed, $"0x{hr:X8}", certUntrusted);
            return false;
        }
    }

    public static async Task<bool> InstallCertAndRegisterAsync()
    {
        string baseDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        string cerPath = Path.Combine(baseDir, "WxPlayer.Sparse.cer");
        if (File.Exists(cerPath))
        {
            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "certutil.exe",
                    Arguments = $"-addstore TrustedPeople \"{cerPath}\"",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                if (proc is not null)
                    await proc.WaitForExitAsync();
            }
            catch (Exception ex)
            {
                SetState(SparseRegistrationState.Failed, $"证书安装取消或失败（0x{ex.HResult:X8}）", true);
                return false;
            }
        }
        return await EnsureRegisteredAsync();
    }

    public static void RunDeferredUpgradeOnExit()
    {
        if (!_needsDeferredUpgradeOnExit) return;
        _needsDeferredUpgradeOnExit = false;
        try
        {
            string baseDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            string scriptPath = Path.Combine(baseDir, "register-sparse.ps1");
            if (!File.Exists(scriptPath)) return;
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"Start-Sleep -Milliseconds 800; & '{scriptPath.Replace("'", "''")}' -AppDir '{baseDir.Replace("'", "''")}'\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch { }
    }

    private static void CheckIfActivePackageNeedsUpgrade()
    {
        try
        {
            string baseDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            if (!File.Exists(Path.Combine(baseDir, "WxPlayer.Sparse.msix"))) return;

            var pkg = Package.Current;
            var pv = pkg.Id.Version;
            var av = typeof(SparsePackageService).Assembly.GetName().Version;
            bool versionMismatch = av is not null && (pv.Major != av.Major || pv.Minor != av.Minor || pv.Build != av.Build);
            bool missingPri = false;
            try
            {
                string installedDir = pkg.InstalledLocation.Path;
                missingPri = !File.Exists(Path.Combine(installedDir, "resources.pri"));
            }
            catch { }

            if (versionMismatch || missingPri)
                _needsDeferredUpgradeOnExit = true;
        }
        catch { }
    }

    private static void SyncUserShortcutsAumid()
    {
        try
        {
            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "WxPlayer.exe");
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string[] dirs =
            [
                Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar"),
                Path.Combine(appData, "Microsoft", "Windows", "Start Menu", "Programs"),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            ];

            bool updatedAny = false;
            foreach (var dir in dirs)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                foreach (var lnkPath in Directory.EnumerateFiles(dir, "*.lnk"))
                {
                    try
                    {
                        if (StampShortcutIfMatches(lnkPath, exePath))
                            updatedAny = true;
                    }
                    catch { }
                }
            }

            if (updatedAny)
                SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, 0, 0);
        }
        catch { }
    }

    private static bool StampShortcutIfMatches(string lnkPath, string exePath)
    {
        var link = new ShellLink();
        var pf = (IPersistFile)link;
        pf.Load(lnkPath, 2 /* STGM_READWRITE */);
        var sl = (IShellLinkW)link;
        var sb = new StringBuilder(1024);
        sl.GetPath(sb, sb.Capacity, 0, 0);
        var target = sb.ToString();
        if (!string.Equals(Path.GetFileName(target), "WxPlayer.exe", StringComparison.OrdinalIgnoreCase))
            return false;

        var ps = (IPropertyStore)link;
        var aumidKey = new PROPERTYKEY(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);
        ps.GetValue(ref aumidKey, out var existing);
        string? curAumid = existing.vt == 31 && existing.p != 0 ? Marshal.PtrToStringUni(existing.p) : null;
        PropVariantClear(ref existing);

        var iconSb = new StringBuilder(1024);
        sl.GetIconLocation(iconSb, iconSb.Capacity, out _);
        bool iconMissing = string.IsNullOrWhiteSpace(iconSb.ToString());

        if (string.Equals(curAumid, PackagedAppUserModelId, StringComparison.Ordinal) && !iconMissing)
            return false;

        if (File.Exists(exePath))
            sl.SetIconLocation(exePath, 0);

        SetStringProperty(ps, aumidKey, PackagedAppUserModelId);
        ps.Commit();
        pf.Save(lnkPath, true);
        SHChangeNotifyPath(0x00002000 /* SHCNE_UPDATEITEM */, 0x0005 /* SHCNF_PATHW */, lnkPath, 0);
        return true;
    }

    private static void SetStringProperty(IPropertyStore store, PROPERTYKEY key, string value)
    {
        var pv = new PROPVARIANT
        {
            vt = 31 /* VT_LPWSTR */,
            p = Marshal.StringToCoTaskMemUni(value)
        };
        try
        {
            store.SetValue(ref key, ref pv);
        }
        finally
        {
            PropVariantClear(ref pv);
        }
    }

    private static void SetState(SparseRegistrationState state, string? error, bool needsCert)
    {
        State = state;
        LastError = error;
        NeedsCertTrust = needsCert;
        StateChanged?.Invoke();
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, nint pfd, uint fFlags);
        void GetIDList(out nint ppidl);
        void SetIDList(nint pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(nint hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        void GetCount(out uint cProps);
        void GetAt(uint iProp, out PROPERTYKEY pkey);
        void GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        void SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PROPERTYKEY(Guid fmtid, uint pid)
    {
        public Guid fmtid = fmtid;
        public uint pid = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort r1, r2, r3;
        public nint p;
        public int p2;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, nint packageFullName);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string AppID);

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(nint hwnd, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? ppv);

    [DllImport("shell32.dll", EntryPoint = "SHChangeNotify")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, nint dwItem1, nint dwItem2);

    [DllImport("shell32.dll", EntryPoint = "SHChangeNotify", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotifyPath(int wEventId, uint uFlags, string dwItem1, nint dwItem2);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hWnd, int Msg, nint wParam, nint lParam);
}
