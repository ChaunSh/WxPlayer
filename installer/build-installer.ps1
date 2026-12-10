param(
    [string]$Version = "1.0.0",
    [string]$NugetSource = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repoRoot "NewPlayer\NewPlayer.csproj"
$pubDir = Join-Path $repoRoot "publish\win-x64"
$issPath = Join-Path $PSScriptRoot "NewPlayer.iss"

Write-Host "[1/2] Publishing self-contained Release x64..."
if (Test-Path $pubDir) { Remove-Item $pubDir -Recurse -Force }
$pubArgs = @(
    "publish", $csproj,
    "-c", "Release",
    "-p:Platform=x64",
    "-p:SelfContained=true",
    "-p:UseRidGraph=true",
    "-p:PublishTrimmed=false",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "-o", $pubDir,
    "-v:minimal"
)
if (-not [string]::IsNullOrWhiteSpace($NugetSource)) {
    $pubArgs += @("--source", $NugetSource)
}
& dotnet @pubArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Write-Host "[2/2] Compiling Inno Setup installer..."
$isccCandidates = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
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

$outExe = Join-Path $PSScriptRoot "Output\NewPlayer-Setup-$Version-x64.exe"
if (Test-Path $outExe) {
    $fi = Get-Item $outExe
    $hash = (Get-FileHash $outExe -Algorithm SHA256).Hash
    Write-Host "Built installer: $($fi.FullName)"
    Write-Host ("Size: {0:N2} MB" -f ($fi.Length / 1MB))
    Write-Host "SHA256: $hash"
}
