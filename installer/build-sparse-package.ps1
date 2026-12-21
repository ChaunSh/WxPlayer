param(
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$OutputDir
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$manifestSrc = Join-Path $PSScriptRoot "SparsePackage\AppxManifest.xml"
$repoAssetsDir = Join-Path $repoRoot "NewPlayer\Assets"
$outAssetsDir = Join-Path $OutputDir "Assets"
$certDir = Join-Path $PSScriptRoot "SparsePackage\cert"
$pfxPath = Join-Path $certDir "WxPlayer.Sparse.pfx"
$cerCachePath = Join-Path $certDir "WxPlayer.Sparse.cer"
$pfxPassword = "WxPlayerSparseCert2026"
$stageDir = Join-Path $env:TEMP ("WxPlayer-Sparse-" + [Guid]::NewGuid().ToString("N"))
$stageAssetsDir = Join-Path $stageDir "Assets"
New-Item -ItemType Directory -Path $stageAssetsDir -Force | Out-Null

try {
    # 1. Match the standalone Version attribute only, preserving MinVersion and the XML declaration.
    $manifestXml = Get-Content -LiteralPath $manifestSrc -Raw -Encoding UTF8
    $manifestXml = $manifestXml -creplace '\bVersion="[^"]+"', "Version=`"$Version.0`""
    [System.IO.File]::WriteAllText((Join-Path $stageDir "AppxManifest.xml"), $manifestXml, (New-Object System.Text.UTF8Encoding($false)))

    # 2. Copy all multi-DPI & unplated MSIX visual assets + compiled resources.pri so both
    #    InstalledLocation and ExternalLocation resolve crisp full-color icons (never gray).
    $logoSourceDir = if (Test-Path -LiteralPath (Join-Path $outAssetsDir "Square44x44Logo.png")) { $outAssetsDir } else { $repoAssetsDir }
    $logoFiles = Get-ChildItem -LiteralPath $logoSourceDir -Filter "*Logo*.png" -File
    if ($logoFiles.Count -lt 3) {
        throw "Expected MSIX *Logo*.png visual assets in $logoSourceDir"
    }
    New-Item -ItemType Directory -Path $outAssetsDir -Force | Out-Null
    foreach ($lf in $logoFiles) {
        Copy-Item -LiteralPath $lf.FullName -Destination (Join-Path $stageAssetsDir $lf.Name) -Force
        $destOut = Join-Path $outAssetsDir $lf.Name
        if ($lf.FullName -ne $destOut) {
            Copy-Item -LiteralPath $lf.FullName -Destination $destOut -Force
        }
    }

    $priPath = Join-Path $OutputDir "resources.pri"
    if (Test-Path -LiteralPath $priPath) {
        Copy-Item -LiteralPath $priPath -Destination (Join-Path $stageDir "resources.pri") -Force
    }

    # 3. Pack WxPlayer.Sparse.msix via Windows SDK makeappx.exe
    $makeappx = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin" -Recurse -Filter "makeappx.exe" -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -like "*\x64\*" } |
        Sort-Object FullName |
        Select-Object -Last 1 -ExpandProperty FullName
    if (-not $makeappx) { throw "makeappx.exe not found in Windows Kits" }

    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
    $msixPath = Join-Path $OutputDir "WxPlayer.Sparse.msix"
    & $makeappx pack /d $stageDir /p $msixPath /nv /o
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $msixPath)) {
        throw "makeappx pack failed (exit $LASTEXITCODE)"
    }

    # 4. Reuse CN=WxPlayer code-signing cert (generating once if absent) and sign the MSIX
    New-Item -ItemType Directory -Path $certDir -Force | Out-Null
    if (!(Test-Path -LiteralPath $pfxPath) -or !(Test-Path -LiteralPath $cerCachePath)) {
        $genCode = @'
using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

public static class SparseCertGen
{
    public static void Create(string pfxPath, string cerPath, string password)
    {
        using (var rsa = RSA.Create(2048))
        {
            var req = new CertificateRequest("CN=WxPlayer", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            var eku = new OidCollection();
            eku.Add(new Oid("1.3.6.1.5.5.7.3.3"));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, true));
            var now = DateTimeOffset.UtcNow;
            using (var cert = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10)))
            {
                File.WriteAllBytes(pfxPath, cert.Export(X509ContentType.Pfx, password));
                File.WriteAllBytes(cerPath, cert.Export(X509ContentType.Cert));
            }
        }
    }
}
'@
        Add-Type -TypeDefinition $genCode -ErrorAction Stop
        [SparseCertGen]::Create($pfxPath, $cerCachePath, $pfxPassword)
    }

    $cerOutPath = Join-Path $OutputDir "WxPlayer.Sparse.cer"
    Copy-Item -LiteralPath $cerCachePath -Destination $cerOutPath -Force

    $signtool = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin" -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -like "*\x64\*" } |
        Sort-Object FullName |
        Select-Object -Last 1 -ExpandProperty FullName
    if (-not $signtool) { throw "signtool.exe not found in Windows Kits" }

    & $signtool sign /fd SHA256 /f $pfxPath /p $pfxPassword $msixPath
    if ($LASTEXITCODE -ne 0) { throw "signtool sign failed (exit $LASTEXITCODE)" }

    # 5. Ship registration & shortcut AUMID unification script invoked silently by Inno Setup (and deferred upgrade)
    $regScript = @'
param([string]$AppDir)
if ([string]::IsNullOrWhiteSpace($AppDir)) { $AppDir = $PSScriptRoot }
$AppDir = $AppDir.TrimEnd('\', '/')
$msix = Join-Path $AppDir "WxPlayer.Sparse.msix"
$cer = Join-Path $AppDir "WxPlayer.Sparse.cer"
$exe = Join-Path $AppDir "WxPlayer.exe"
$aumid = "WxPlayer.App_pc1qcvc6zpb2w!App"

try {
    $lnkSyncCode = @"
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

public static class ShortcutAumidSync
{
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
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
        void Resolve(IntPtr hwnd, uint fFlags);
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
    private struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT { public ushort vt; public ushort r1, r2, r3; public IntPtr p; public int p2; }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    public static void StampIfTargetMatches(string lnkPath, string exePath, string aumid)
    {
        if (!File.Exists(lnkPath)) return;
        var link = new ShellLink();
        var pf = (IPersistFile)link;
        pf.Load(lnkPath, 2 /* STGM_READWRITE */);
        var sl = (IShellLinkW)link;
        var sb = new StringBuilder(1024);
        sl.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
        var target = sb.ToString();
        if (!string.Equals(Path.GetFileName(target), "WxPlayer.exe", StringComparison.OrdinalIgnoreCase))
            return;

        if (File.Exists(exePath))
            sl.SetIconLocation(exePath, 0);

        var ps = (IPropertyStore)link;
        var key = new PROPERTYKEY { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };
        var pv = new PROPVARIANT { vt = 31 /* VT_LPWSTR */, p = Marshal.StringToCoTaskMemUni(aumid) };
        try
        {
            ps.SetValue(ref key, ref pv);
            ps.Commit();
        }
        finally
        {
            PropVariantClear(ref pv);
        }
        pf.Save(lnkPath, true);
        SHChangeNotify(0x00002000 /* SHCNE_UPDATEITEM */, 0x0005 /* SHCNF_PATHW */, lnkPath, IntPtr.Zero);
    }

    public static void RefreshShellIcons()
    {
        SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0x0000 /* SHCNF_IDLIST */, IntPtr.Zero, IntPtr.Zero);
    }
}
"@
    Add-Type -TypeDefinition $lnkSyncCode -ErrorAction SilentlyContinue
} catch {}

if (Test-Path -LiteralPath $msix) {
    try {
        $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        if ($isAdmin -and (Test-Path -LiteralPath $cer)) {
            certutil -addstore TrustedPeople $cer | Out-Null
        }
        # Remove older or mismatched-cert WxPlayer.App registrations before registering the new sparse MSIX
        $existing = Get-AppxPackage -Name "WxPlayer.App" -ErrorAction SilentlyContinue
        foreach ($pkg in $existing) {
            try { Remove-AppxPackage -Package $pkg.PackageFullName -ErrorAction Stop } catch {}
        }
        Add-AppxPackage -Path $msix -ExternalLocation ($AppDir + "\") -ForceApplicationShutdown -ErrorAction Stop
    } catch {}
}

try {
    $dirs = @(
        "$env:APPDATA\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar",
        "$env:APPDATA\Microsoft\Windows\Start Menu\Programs",
        "$env:ProgramData\Microsoft\Windows\Start Menu\Programs",
        [Environment]::GetFolderPath("Desktop"),
        [Environment]::GetFolderPath("CommonDesktopDirectory")
    )
    foreach ($d in $dirs) {
        if ([string]::IsNullOrWhiteSpace($d) -or !(Test-Path -LiteralPath $d)) { continue }
        foreach ($lnk in (Get-ChildItem -LiteralPath $d -Filter "*.lnk" -File -ErrorAction SilentlyContinue)) {
            try { [ShortcutAumidSync]::StampIfTargetMatches($lnk.FullName, $exe, $aumid) } catch {}
        }
    }
    [ShortcutAumidSync]::RefreshShellIcons()
} catch {}
exit 0
'@
    Set-Content -LiteralPath (Join-Path $OutputDir "register-sparse.ps1") -Value $regScript -Encoding UTF8
    Write-Host "Built & signed sparse package: $msixPath ($($logoFiles.Count) logo assets)"
}
finally {
    if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue }
}
