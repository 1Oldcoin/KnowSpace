#Requires -Version 5.1
<#
.SYNOPSIS
    Build the Tauri desktop installer (Rust shell + .NET sidecar + NSIS).

.DESCRIPTION
    1. (optional) publish the .NET sidecar with scripts\Publish-Portable.ps1 -Target desktop
    2. strip runtime data (pgdata / uploads / OAuth keys) from the sidecar
    3. run `tauri build` (bundler = NSIS, per-user, no elevation)
    4. copy the installer into publish\releases under an ASCII name
    5. write latest.json for the built-in updater

    Keep this file ASCII-only: Windows PowerShell 5.1 misparses UTF-8 without a BOM.

.PARAMETER SkipPublish
    Reuse the existing publish\desktop instead of re-running dotnet publish.

.PARAMETER SkipFrontend
    Reuse FrontEnd\myfist-agent\dist instead of rebuilding it.

.PARAMETER ToolsMirror
    Optional GitHub mirror prefix used by the Tauri bundler to fetch NSIS plugins,
    e.g. https://gh-proxy.com. Only needed when github.com is unreachable.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Build-TauriInstaller.ps1
#>
param(
    [switch]$SkipPublish,
    [switch]$SkipFrontend,
    [string]$ToolsMirror = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$tauriDir = Join-Path $root 'desktop-tauri'
$releases = Join-Path $root 'publish\releases'
$sidecar = Join-Path $root 'publish\desktop'
$frontend = Join-Path $root 'FrontEnd\myfist-agent'

function Write-Step([string]$message) {
    Write-Host ''
    Write-Host "==> $message" -ForegroundColor Cyan
}

if (-not $SkipFrontend) {
    Write-Step 'Build frontend (Vue 3 + Vite)'
    Push-Location $frontend
    try {
        if (-not (Test-Path 'node_modules')) { npm ci; if ($LASTEXITCODE -ne 0) { throw 'npm ci failed.' } }
        npm run build
        if ($LASTEXITCODE -ne 0) { throw 'Frontend build failed.' }
    }
    finally { Pop-Location }
}

if (-not $SkipPublish) {
    Write-Step 'Publish .NET sidecar (publish\desktop)'
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Publish-Portable.ps1') -Target desktop -SkipFrontend
    if ($LASTEXITCODE -ne 0) { throw "Publish-Portable.ps1 failed (exit code $LASTEXITCODE)." }
}

if (-not (Test-Path (Join-Path $sidecar 'Zhijian.Api.exe'))) {
    throw "Missing $sidecar\Zhijian.Api.exe. Run without -SkipPublish."
}

Write-Step 'Strip runtime data from the sidecar'
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Clear-BundledRuntimeData.ps1') -PublishRoot $sidecar
if ($LASTEXITCODE -ne 0) { throw 'Clear-BundledRuntimeData.ps1 failed, refusing to package a dirty sidecar.' }

if (-not (Test-Path (Join-Path $tauriDir 'node_modules\.bin\tauri.cmd'))) {
    Write-Step 'Install Tauri CLI (dev dependency only)'
    Push-Location $tauriDir
    try { npm install --no-audit --no-fund; if ($LASTEXITCODE -ne 0) { throw 'npm install failed.' } }
    finally { Pop-Location }
}

# Cargo/NSIS need a writable temp folder. The repository itself may be a protected
# location on some machines, so point TEMP at a folder next to the project.
$buildTemp = Join-Path $root '.build-temp'
New-Item -ItemType Directory -Force $buildTemp | Out-Null
$previousTemp = $env:TEMP
$previousTmp = $env:TMP
$env:TEMP = $buildTemp
$env:TMP = $buildTemp
$env:CARGO_TERM_COLOR = 'never'

# Reuse the user's Tauri tool cache when github.com is slow/blocked. The bundler
# still downloads the NSIS helper plugin on first use; -ToolsMirror covers that.
if (-not $env:NSIS_PATH) {
    $nsisCache = Join-Path $env:LOCALAPPDATA 'tauri\NSIS'
    if (Test-Path (Join-Path $nsisCache 'Bin\makensis.exe')) { $env:NSIS_PATH = $nsisCache }
}
if ($ToolsMirror) { $env:TAURI_BUNDLER_TOOLS_GITHUB_MIRROR = $ToolsMirror }

try {
    Write-Step 'Run tauri build (NSIS bundle)'
    Push-Location $tauriDir
    try {
        npx tauri build
        if ($LASTEXITCODE -ne 0) {
            throw "tauri build failed (exit code $LASTEXITCODE). If it timed out downloading NSIS tools, retry with -ToolsMirror https://gh-proxy.com or set NSIS_PATH to an existing NSIS install."
        }
    }
    finally { Pop-Location }
}
finally {
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
}

$bundleDir = Join-Path $tauriDir 'target\release\bundle\nsis'
$installer = Get-ChildItem -Path $bundleDir -Filter '*-setup.exe' -File -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1
if (-not $installer) {
    throw "tauri build reported success but no *-setup.exe was produced in $bundleDir."
}

$config = Get-Content (Join-Path $tauriDir 'tauri.conf.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$version = $config.version
$target = Join-Path $releases "Zhijian-$version-setup.exe"

Write-Step 'Copy installer into publish\releases'
New-Item -ItemType Directory -Force $releases | Out-Null
Get-ChildItem -Path $releases -File |
    Where-Object { $_.Extension -in '.exe', '.json', '.yml', '.blockmap' } |
    Remove-Item -Force -ErrorAction SilentlyContinue
Copy-Item $installer.FullName $target -Force

$hash = [System.Security.Cryptography.SHA512]::Create()
try {
    $sha512 = [Convert]::ToBase64String($hash.ComputeHash([System.IO.File]::ReadAllBytes($target)))
}
finally { $hash.Dispose() }

$feed = [ordered]@{
    version  = $version
    notes    = "Zhijian $version"
    pub_date = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    sha512   = $sha512
    platforms = @{
        'windows-x86_64' = @{
            url       = (Split-Path $target -Leaf)
            signature = ''
        }
    }
}
$latestJson = Join-Path $releases 'latest.json'
[System.IO.File]::WriteAllText($latestJson, ($feed | ConvertTo-Json -Depth 6), (New-Object System.Text.UTF8Encoding($false)))

Write-Step 'Done'
Write-Host ("  {0} ({1:N1} MB)" -f (Split-Path $target -Leaf), ((Get-Item $target).Length / 1MB))
Write-Host ("  latest.json -> {0}" -f $latestJson)
