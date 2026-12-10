param(
    [switch]$SelfContainedAppSdk
)

$ErrorActionPreference = "Stop"
$Root = $PSScriptRoot
$extra = @()
if ($SelfContainedAppSdk) {
    $extra += "-p:WindowsAppSDKSelfContained=true"
}

Write-Host "Building NewPlayer (WinUI 3 + .NET 10, x64 Release)..." -ForegroundColor Cyan
& dotnet build (Join-Path $Root "NewPlayer\NewPlayer.csproj") -c Release -p:Platform=x64 @extra
if ($LASTEXITCODE -ne 0) { throw "Build failed with code $LASTEXITCODE" }

$exe = Join-Path $Root "NewPlayer\bin\x64\Release\net10.0-windows10.0.22621.0\win10-x64\NewPlayer.exe"
Write-Host ""
Write-Host "Build succeeded!" -ForegroundColor Green
Write-Host "  Executable: $exe"
