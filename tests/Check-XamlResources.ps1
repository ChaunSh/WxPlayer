# Run after restoring NewPlayer. XAML compilation can succeed with an unknown
# resource key and then fail at InitializeComponent when the page is opened.
#Requires -Version 7
$ErrorActionPreference = 'Stop'
$app = Join-Path $PSScriptRoot '../NewPlayer'
$assets = Get-Content -LiteralPath (Join-Path $app 'obj/project.assets.json') -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
$sdkKey = $assets.libraries.Keys | Where-Object { $_ -like 'Microsoft.WindowsAppSDK/*' } | Select-Object -First 1
$sdk = $assets.libraries[$sdkKey]
$generic = $sdk.files | Where-Object { $_ -like 'lib/*/Microsoft.WinUI/Themes/generic.xaml' } | Sort-Object -Descending | Select-Object -First 1
$theme = $assets.packageFolders.Keys | ForEach-Object { Join-Path $_ $sdk.path $generic } |
    Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (!$theme) { throw 'WinUI generic.xaml missing. Restore the application project first.' }

function Read-XamlKeys([string]$source) {
    foreach ($match in [regex]::Matches($source, 'x:Key="([^"]+)"')) {
        $match.Groups[1].Value
    }
}

$shared = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($path in @($theme, (Join-Path $app 'App.xaml'), (Join-Path $app 'Resources/FontIcons.xaml'))) {
    foreach ($key in Read-XamlKeys (Get-Content -LiteralPath $path -Raw -Encoding utf8)) {
        [void]$shared.Add($key)
    }
}

$files = @(Get-Item -LiteralPath (Join-Path $app 'App.xaml')) +
    @(Get-ChildItem -LiteralPath (Join-Path $app 'Views'), (Join-Path $app 'Controls') -Filter '*.xaml' -File)
$missing = foreach ($file in $files) {
    $source = (Get-Content -LiteralPath $file.FullName -Raw -Encoding utf8) -replace '(?s)<!--.*?-->', ''
    $localKeys = @(Read-XamlKeys $source)
    foreach ($match in [regex]::Matches($source, '\{(?:Static|Theme)Resource\s+([^}]+)\}')) {
        $key = $match.Groups[1].Value.Trim()
        if (!$shared.Contains($key) -and $key -cnotin $localKeys) {
            "$($file.Name) references unknown resource '$key'"
        }
    }
}
if ($missing) { throw ($missing -join [Environment]::NewLine) }
Write-Output "PASS  Resource keys in $($files.Count) XAML files checked against $sdkKey"
