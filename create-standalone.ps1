# Creates an autonomous Lumio folder in Downloads (Windows), independent of this development folder.
# Usage: powershell -ExecutionPolicy Bypass -File .\create-standalone.ps1
param(
    [string]$TargetDir = (Join-Path $env:USERPROFILE "Downloads\Lumio"),
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$arch = if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq [System.Runtime.InteropServices.Architecture]::Arm64) { "win-arm64" } else { "win-x64" }
$exe = Join-Path $TargetDir "Lumio.exe"

if (-not $SkipBuild -or -not (Test-Path $exe)) {
    $dotnet = "dotnet"
    if (Test-Path (Join-Path $root ".dotnet\dotnet.exe")) { $dotnet = Join-Path $root ".dotnet\dotnet.exe" }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $dotnet = $cmd.Source }

    Write-Host "Publishing Lumio ($arch) to $TargetDir ..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null
    & $dotnet publish (Join-Path $root "src\Lumio.App\Lumio.App.csproj") `
        -c Release -r $arch --self-contained true `
        -p:EnableWindowsTargeting=true `
        -o $TargetDir -nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }
}

# Portable data: settings, templates and quota live next to the software, not in the dev folder.
$dataDir = Join-Path $TargetDir "data"
$templateDir = Join-Path $dataDir "Templates"
$assetDir = Join-Path $templateDir "Assets"
New-Item -ItemType Directory -Path $assetDir -Force | Out-Null

$seedDir = Join-Path $root "seed"
if (-not (Test-Path (Join-Path $dataDir "settings.json"))) {
    if (Test-Path (Join-Path $seedDir "settings.json")) {
        Copy-Item (Join-Path $seedDir "settings.json") (Join-Path $dataDir "settings.json")
    } else {
        '{"EventName":"Lumio","AdminPin":"1234","EnableSinglePhoto":true,"EnableDoubleStrip":true,"EnableQuad":false,"EnableGif":false,"EnableBoomerang":false,"EnableVideoMessages":false,"EnableGallery":false,"MaxPrintCopiesPerSession":2,"PrintQuotaEnabled":false,"PrintQuotaLimit":100}' |
            Set-Content -Path (Join-Path $dataDir "settings.json") -Encoding UTF8
    }
}
if (Test-Path (Join-Path $seedDir "Templates")) {
    Copy-Item (Join-Path $seedDir "Templates\*.json") $templateDir -Force
}
$resDir = Join-Path $TargetDir "resources"
New-Item -ItemType Directory -Path $resDir -Force | Out-Null
foreach ($res in @("assets\logo.png", "assets\app.ico")) {
    $src = Join-Path $root $res
    if (Test-Path $src) { Copy-Item $src $resDir -Force }
}

# Launcher sets the portable data folder for the app and starts it.
$launcher = Join-Path $TargetDir "Lumio.cmd"
@'
@echo off
set "LUMIO_DATA_DIR=%~dp0data"
start "" "%~dp0Lumio.exe"
'@ | Set-Content -Path $launcher -Encoding ASCII

# Shortcut in the standalone folder (and optionally on the Desktop).
$shortcutScript = @'
param([string]$Folder, [string]$LauncherPath)
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut((Join-Path $Folder "Lumio.lnk"))
$shortcut.TargetPath = $LauncherPath
$shortcut.WorkingDirectory = $Folder
$shortcut.IconLocation = (Join-Path $Folder "Lumio.exe") + ",0"
$shortcut.Description = "Lumio Photobooth"
$shortcut.Save()
'@
$shortcutPs = Join-Path $TargetDir "create-shortcut.ps1"
Set-Content -Path $shortcutPs -Value $shortcutScript -Encoding UTF8
& powershell -ExecutionPolicy Bypass -File $shortcutPs -Folder $TargetDir -LauncherPath $launcher

Write-Host "Lumio standalone ready: $TargetDir" -ForegroundColor Green
Write-Host "Start it with Lumio.lnk or Lumio.cmd"
