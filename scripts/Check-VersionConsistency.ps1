#Requires -Version 5.1
<#
.SYNOPSIS
    校验版本号在 desktop-tauri/tauri.conf.json 与 API 项目文件中一致。

.DESCRIPTION
    版本号是发布产物名、自动更新与备份清单共同依赖的事实。它只能人工改，
    但改了 tauri.conf.json 忘记改 API csproj 时，备份包里的 appVersion 会静默停在旧值，
    事后无法判断「这份备份是哪个版本导出的」。

    本脚本只做一件事：读出两处版本号，不一致就非零退出，供 CI 拦截。

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Check-VersionConsistency.ps1
#>
[CmdletBinding()]
param(
    [string]$RepositoryRoot = ''
)

$ErrorActionPreference = 'Stop'

# 在 -File 执行时 param 默认值求值阶段 $PSScriptRoot 仍为空，必须等到脚本体内再算。
if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $scriptPath = $PSCommandPath
    if ([string]::IsNullOrWhiteSpace($scriptPath)) { $scriptPath = $MyInvocation.MyCommand.Path }
    $RepositoryRoot = Split-Path -Parent (Split-Path -Parent $scriptPath)
}

$tauriConfigPath = Join-Path $RepositoryRoot 'desktop-tauri/tauri.conf.json'
$apiProjectPath = Join-Path $RepositoryRoot 'MyFirstMafAgent.Api/MyFirstMafAgent.Api.csproj'

foreach ($path in @($tauriConfigPath, $apiProjectPath)) {
    if (-not (Test-Path -LiteralPath $path)) {
        Write-Error "找不到版本来源文件：$path"
        exit 1
    }
}

# 用正则而不是 ConvertFrom-Json：ps5.1 对 JSON 注释/尾逗号兼容性没保证，
# 而版本字段的位置是固定的。
$tauriText = Get-Content -LiteralPath $tauriConfigPath -Raw -Encoding UTF8
$tauriMatch = [regex]::Match($tauriText, '"version"\s*:\s*"([^"]+)"')
if (-not $tauriMatch.Success) {
    Write-Error "desktop-tauri/tauri.conf.json 里没有 version 字段。"
    exit 1
}
$tauriVersion = $tauriMatch.Groups[1].Value

$projectText = Get-Content -LiteralPath $apiProjectPath -Raw -Encoding UTF8
$projectMatch = [regex]::Match($projectText, '<Version>\s*([^<\s]+)\s*</Version>')
if (-not $projectMatch.Success) {
    Write-Error "MyFirstMafAgent.Api.csproj 里没有 <Version> 元素。"
    exit 1
}
$projectVersion = $projectMatch.Groups[1].Value

if ($tauriVersion -ne $projectVersion) {
    Write-Host "版本号不一致：" -ForegroundColor Red
    Write-Host "  desktop-tauri/tauri.conf.json       = $tauriVersion"
    Write-Host "  MyFirstMafAgent.Api.csproj         = $projectVersion"
    Write-Host "请把两处改成同一个版本后再提交。" -ForegroundColor Yellow
    exit 1
}

Write-Host "Version consistency check passed: $tauriVersion"
exit 0
