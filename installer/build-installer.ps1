param(
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version = "1.2.24",
    [string]$NugetSource = "",
    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repoRoot "NewPlayer\NewPlayer.csproj"
$pubDir = Join-Path $repoRoot "publish\WxPlayer-$Version-x64"
$issPath = Join-Path $PSScriptRoot "WxPlayer.iss"

Write-Host "[1/2] Publishing self-contained Release x64..."
if (Test-Path -LiteralPath $pubDir) {
    $previous = Get-Item -LiteralPath $pubDir
    if ($previous.LinkType -or $previous.FullName -ne $pubDir) { throw "Unexpected publish path" }
    Rename-Item -LiteralPath $pubDir -NewName "$($previous.Name)-$(Get-Date -Format yyyyMMdd-HHmmss)"
}
$pubArgs = @(
    "publish", $csproj,
    "-c", "Release",
    "-p:Platform=x64",
    "-p:Version=$Version",
    "-p:UseSharedCompilation=false",
    "-p:SelfContained=true",
    "-p:WindowsAppSDKSelfContained=true",
    "-p:UseRidGraph=true",
    "-p:PublishTrimmed=false",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "-o", $pubDir,
    "-v:minimal"
)
if ($NoRestore) {
    $pubArgs += "--no-restore"
}
elseif (-not [string]::IsNullOrWhiteSpace($NugetSource)) {
    $pubArgs += @("--source", $NugetSource)
}
& dotnet @pubArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Write-Host "[2/3] Building Sparse MSIX package..."
$sparseScript = Join-Path $PSScriptRoot "build-sparse-package.ps1"
& $sparseScript -Version $Version -OutputDir $pubDir
if ($LASTEXITCODE -ne 0) { throw "Sparse package build failed with exit code $LASTEXITCODE" }

Write-Host "[3/3] Compiling Inno Setup installer..."
foreach ($required in 'WxPlayer.exe','WxPlayer.dll','resources.pri','Assets\app.ico','Assets\app.png','coreclr.dll','Microsoft.ui.xaml.dll','Microsoft.Graphics.Canvas.dll') {
    if (!(Test-Path -LiteralPath (Join-Path $pubDir $required) -PathType Leaf)) { throw "Missing release file $required" }
}
$isccCandidates = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "$env:USERPROFILE\AppData\Local\Programs\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}
if (-not $iscc) { throw "Inno Setup 6 (ISCC.exe) not found. Install via: winget install JRSoftware.InnoSetup" }

& $iscc "/DMyAppVersion=$Version" "/DPublishDir=$pubDir" $issPath
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }

$outExe = Join-Path $PSScriptRoot "Output\WxPlayer-Setup-$Version-x64.exe"
if (Test-Path $outExe) {
    $fi = Get-Item $outExe
    $hash = (Get-FileHash $outExe -Algorithm SHA256).Hash
    Write-Host "Built installer: $($fi.FullName)"
    Write-Host ("Size: {0:N2} MB" -f ($fi.Length / 1MB))
    Write-Host "SHA256: $hash"
}
