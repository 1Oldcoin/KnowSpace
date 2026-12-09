<#
.SYNOPSIS
    清理发布目录里的运行时数据，保证安装包与发布包不含开发机数据库和用户文件。

.DESCRIPTION
    Publish-Portable.ps1 默认保留输出目录里的 App_Data，是为了控制台／服务器重新发布时
    不丢 uploads、已安装插件与媒体文件。但 Electron 安装包是另一回事：

      · 桌面端运行时由 main.js 传 --desktop-data-root，数据落在
        %LOCALAPPDATA%\MyFirstMafAgentData，发布目录里的 App_Data 根本不会被读取；
      · electron-builder 的 extraResources 把 publish\desktop 原样拷进
        <安装目录>\resources\api，里面的 pgdata 会一起进安装包。

    实测（2026-11-29）：安装包内的 resources\api\App_Data\pgdata 有 52 MB、
    1610 个文件，来源是开发机构建的 publish\desktop 数据库。内容虽为空库，
    但仍属不该分发的东西，且打包体积白白多出 50 MB。

    本脚本删掉这些运行时目录，并在删除后重新检查，确认没有残留。

.PARAMETER PublishRoot
    要清理的发布目录，默认为 <仓库根>\publish\desktop。

.PARAMETER Quiet
    只输出摘要行，避免在批量构建时刷屏。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\Clear-BundledRuntimeData.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\Clear-BundledRuntimeData.ps1 -PublishRoot .\publish\desktop -Quiet
#>
param(
    [string]$PublishRoot = '',
    [switch]$Quiet
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($PublishRoot)) {
    $repoRoot = Split-Path -Parent $PSScriptRoot
    $PublishRoot = Join-Path $repoRoot 'publish\desktop'
}

$PublishRoot = (Resolve-Path -LiteralPath $PublishRoot -ErrorAction Stop).Path
$dataPath = Join-Path $PublishRoot 'App_Data'

function Write-Line([string]$message) {
    if (-not $Quiet) { Write-Host $message -ForegroundColor DarkGray }
}

if (-not (Test-Path -LiteralPath $dataPath)) {
    Write-Line "  no App_Data in $PublishRoot (nothing to strip)"
    exit 0
}

# 只有运行期才会出现的目录。发布产物本身不需要它们：
# 数据库、日志、上传件、导出、OAuth 私钥、已安装插件、临时运行状态。
$runtimeDirectories = @(
    'pgdata',
    'pglogs',
    'pgsockets',
    'uploads',
    'exports',
    'agent-workspace',
    'oauth',
    'plugins',
    'runtime',
    'data',
    'logs',
    'models',
    'tools',
    '.backup'
)

$removedNames = New-Object System.Collections.Generic.List[string]
$removedBytes = [long]0
$failedNames = New-Object System.Collections.Generic.List[string]

foreach ($name in $runtimeDirectories) {
    $path = Join-Path $dataPath $name
    if (-not (Test-Path -LiteralPath $path)) { continue }

    $bytes = (Get-ChildItem -LiteralPath $path -Recurse -File -Force -ErrorAction SilentlyContinue |
              Measure-Object -Property Length -Sum).Sum
    if ($null -eq $bytes) { $bytes = 0 }

    try {
        Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction Stop
        $removedNames.Add($name)
        $removedBytes += [long]$bytes
    }
    catch {
        $failedNames.Add($name)
    }
}

if ($failedNames.Count -gt 0) {
    Write-Host ''
    Write-Host "无法删除：$($failedNames -join ', ')" -ForegroundColor Red
    Write-Host '这通常说明有进程正在使用该目录（例如从发布目录直接跑过的 postgres.exe / Zhijian.Api.exe）。' -ForegroundColor Yellow
    Write-Host '先停止该实例再重试：' -ForegroundColor Yellow
    Write-Host "  $PublishRoot\Zhijian.Api.exe --stop-portable-postgres" -ForegroundColor Yellow
    exit 1
}

# 删除后复查：不能只看 Remove-Item 没报错，安装包里出现 pgdata 就是构建产物被污染。
$leftover = @()
foreach ($name in $runtimeDirectories) {
    if (Test-Path -LiteralPath (Join-Path $dataPath $name)) { $leftover += $name }
}

if ($leftover.Count -gt 0) {
    Write-Host "运行时目录仍存在：$($leftover -join ', ')" -ForegroundColor Red
    exit 1
}

if ($removedNames.Count -eq 0) {
    Write-Line "  publish output already clean: $PublishRoot"
}
else {
    $megabytes = [math]::Round($removedBytes / 1MB, 1)
    Write-Line ("  stripped {0} runtime folder(s) from publish output ({1} MB): {2}" -f $removedNames.Count, $megabytes, ($removedNames -join ', '))
}

exit 0
