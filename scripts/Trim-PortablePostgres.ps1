#Requires -Version 5.1
<#
.SYNOPSIS
    Trim the bundled PostgreSQL tree to the files this product actually uses.

.DESCRIPTION
    PostgreSQL has no per-feature switch for views / stored procedures / jobs, so
    the only honest slimming is dropping files from the shipped distribution:

      * documentation, headers and pgxs build files
      * extension control/SQL files we never CREATE EXTENSION
      * command-line tools the API never spawns

    Kept on purpose:
      * bin: initdb, pg_ctl, postgres (lifecycle), pg_dump + pg_restore (backup),
             pg_isready + psql (diagnostics, a few hundred KB)
      * lib: vector.dll (pgvector) and the ICU/client DLLs
      * share: extension/{vector,plpgsql,pg_trgm}, tsearch_data, timezone data

    Run this against a publish output, never against the repository source tree.

.PARAMETER PublishRoot
    Publish folder that contains ExternalTools\pgSQL\<rid>.

.PARAMETER DryRun
    Print what would be removed without deleting anything.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Trim-PortablePostgres.ps1 -PublishRoot publish\desktop
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PublishRoot,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $PublishRoot)) {
    throw "Publish root not found: $PublishRoot"
}

$pgRoot = Join-Path $PublishRoot 'ExternalTools\pgSQL'
if (-not (Test-Path -LiteralPath $pgRoot)) {
    Write-Host "No bundled PostgreSQL at $pgRoot (external database deployment)."
    exit 0
}

$trees = @(Get-ChildItem -LiteralPath $pgRoot -Directory -ErrorAction SilentlyContinue)
if (Test-Path -LiteralPath (Join-Path $pgRoot 'bin')) {
    $trees += Get-Item -LiteralPath $pgRoot
}

$removedFiles = 0
$removedBytes = 0L

function Remove-Tree([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return }
    $items = @(Get-ChildItem -LiteralPath $path -Recurse -File -ErrorAction SilentlyContinue)
    foreach ($item in $items) {
        $script:removedFiles++
        $script:removedBytes += $item.Length
        if (-not $DryRun) { Remove-Item -LiteralPath $item.FullName -Force }
    }
    if (-not $DryRun) { Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction SilentlyContinue }
}

function Remove-Tool([string]$bin, [string]$name) {
    foreach ($suffix in @('.exe', '')) {
        $path = Join-Path $bin ($name + $suffix)
        if (-not (Test-Path -LiteralPath $path)) { continue }
        $item = Get-Item -LiteralPath $path
        $script:removedFiles++
        $script:removedBytes += $item.Length
        if (-not $DryRun) { Remove-Item -LiteralPath $path -Force }
    }
}

foreach ($tree in ($trees | Select-Object -Unique)) {
    $bin = Join-Path $tree.FullName 'bin'
    if (-not (Test-Path -LiteralPath $bin)) { continue }

    Write-Host "==> Trimming $($tree.FullName)"

    Remove-Tree (Join-Path $tree.FullName 'share\doc')
    Remove-Tree (Join-Path $tree.FullName 'share\man')
    Remove-Tree (Join-Path $tree.FullName 'include')
    Remove-Tree (Join-Path $tree.FullName 'lib\pgxs')

    foreach ($pattern in @('*.lib', '*.a', '*.exp')) {
        Get-ChildItem -LiteralPath (Join-Path $tree.FullName 'lib') -Filter $pattern -File -ErrorAction SilentlyContinue |
            ForEach-Object {
                $script:removedFiles++
                $script:removedBytes += $_.Length
                if (-not $DryRun) { Remove-Item -LiteralPath $_.FullName -Force }
            }
    }

    $extensionRoot = Join-Path $tree.FullName 'share\extension'
    if (Test-Path -LiteralPath $extensionRoot) {
        Get-ChildItem -LiteralPath $extensionRoot -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -notmatch '^(vector|plpgsql|pg_trgm)' } |
            ForEach-Object {
                $script:removedFiles++
                $script:removedBytes += $_.Length
                if (-not $DryRun) { Remove-Item -LiteralPath $_.FullName -Force }
            }
    }

    foreach ($tool in @(
        'createdb', 'createuser', 'dropdb', 'dropuser', 'pg_config',
        'pg_controldata', 'pg_dumpall', 'pg_resetwal', 'vacuumdb'
    )) {
        Remove-Tool $bin $tool
    }
}

$megabytes = [math]::Round($removedBytes / 1MB, 1)
$verb = if ($DryRun) { 'would remove' } else { 'removed' }
Write-Host ("Trimmed {0} file(s), {1} MB {2}." -f $removedFiles, $megabytes, $verb)
exit 0
