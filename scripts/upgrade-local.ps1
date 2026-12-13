[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param(
    [Parameter(Mandatory = $true)]
    [string]$DeployRoot,

    [string]$PackageRoot = '',

    [string]$DataRoot = '',

    [string]$VnitePluginRoot = "$env:APPDATA\vnite\app\plugins\vnite-game-cache",

    [switch]$SkipVnitePlugin,

    [switch]$SkipRunningCheck,

    [string]$BackupTag = ''
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($PackageRoot)) {
    $PackageRoot = Split-Path -Parent $PSScriptRoot
}
$PackageRoot = [System.IO.Path]::GetFullPath($PackageRoot)
$DeployRoot = [System.IO.Path]::GetFullPath($DeployRoot)

if ([string]::IsNullOrWhiteSpace($DataRoot)) {
    $DataRoot = if (-not [string]::IsNullOrWhiteSpace($env:VGC_DATA_ROOT)) {
        [System.IO.Path]::GetFullPath($env:VGC_DATA_ROOT.Trim())
    } else {
        Join-Path $env:LOCALAPPDATA 'VniteGameCache'
    }
} else {
    $DataRoot = [System.IO.Path]::GetFullPath($DataRoot)
}

if ([string]::IsNullOrWhiteSpace($BackupTag)) {
    $BackupTag = 'upgrade-' + (Get-Date -Format 'yyyyMMdd-HHmmss')
}

function Assert-SafeNonRoot {
    param([string]$PathValue, [string]$Label)
    $full = [System.IO.Path]::GetFullPath($PathValue).TrimEnd('\')
    $root = [System.IO.Path]::GetPathRoot($full).TrimEnd('\')
    if ([string]::IsNullOrWhiteSpace($full) -or $full -eq $root) {
        throw "$Label 不能是磁盘根目录：$PathValue"
    }
    return $full
}

function Verify-PackageManifest {
    param([string]$Root)
    $manifestPath = Join-Path $Root 'SHA256SUMS.txt'
    if (-not (Test-Path -LiteralPath $manifestPath)) {
        throw "发布包缺少校验清单：$manifestPath"
    }
    $lines = Get-Content -LiteralPath $manifestPath -Encoding UTF8 | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    if ($lines.Count -eq 0) {
        throw "发布包校验清单为空：$manifestPath"
    }
    foreach ($line in $lines) {
        if ($line -notmatch '^([A-Fa-f0-9]{64})  (.+)$') {
            throw "校验清单格式非法：$line"
        }
        $expected = $Matches[1].ToUpperInvariant()
        $rel = $Matches[2]
        $full = Join-Path $Root $rel
        if (-not (Test-Path -LiteralPath $full)) {
            throw "发布包缺少文件：$rel"
        }
        $actual = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToUpperInvariant()
        if ($actual -ne $expected) {
            throw "发布包校验失败：$rel（预期 $expected，实际 $actual）"
        }
    }
    return $lines.Count
}

function Assert-DotNet10Runtime {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($null -eq $dotnet) {
        throw '未找到 dotnet 命令，无法确认 .NET 10 Desktop Runtime。'
    }
    $runtimes = & $dotnet.Source --list-runtimes 2>$null
    $hasCore = $runtimes -match '^Microsoft\.NETCore\.App 10\.'
    $hasDesktop = $runtimes -match '^Microsoft\.WindowsDesktop\.App 10\.'
    if (-not ($hasCore -and $hasDesktop)) {
        throw '未检测到完整的 .NET 10 Core / WindowsDesktop Runtime x64，请先安装后再升级。'
    }
}

function Assert-NoRunningVgcProcesses {
    $names = @('Vnite', 'VniteGameCache.ControlPanel', 'VniteGameCache.Wrapper', 'VniteGameCache.Agent', 'VGC.Launcher')
    $running = Get-Process -Name $names -ErrorAction SilentlyContinue
    if ($running) {
        $summary = ($running | ForEach-Object { "$($_.ProcessName)(PID=$($_.Id))" }) -join ', '
        throw "检测到正在运行的相关进程，请先完全退出后再升级：$summary"
    }
}

function Test-ShouldIncludeRuntimeFile {
    param([string]$RelPosix)
    $lower = $RelPosix.ToLowerInvariant()
    $base = [System.IO.Path]::GetFileName($lower)
    if ($base.Contains('.bak-') -or $base.EndsWith('.bak') -or $base.EndsWith('.pdb')) { return $false }
    if ($base -eq 'vgc.launcher.exe') { return $false }
    if ($base.StartsWith('vnitegamecache.controlpanel')) { return $false }
    if ($base.StartsWith('vnitegamecache.testgame')) { return $false }
    if ($lower.StartsWith('integrations/')) { return $false }
    if ($lower.StartsWith('runtimes/') -and -not $lower.StartsWith('runtimes/win-x64/')) { return $false }
    return $true
}

function Get-SameBuildRuntimeEntries {
    param([string]$SourceBinDir)
    $allFiles = Get-ChildItem -LiteralPath $SourceBinDir -Recurse -File | Sort-Object FullName
    $entries = [System.Collections.Generic.List[object]]::new()
    foreach ($file in $allFiles) {
        $rel = $file.FullName.Substring($SourceBinDir.Length + 1).Replace('\', '/')
        if (-not (Test-ShouldIncludeRuntimeFile -RelPosix $rel)) { continue }
        $sha = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $entries.Add([pscustomobject]@{
            Rel    = $rel
            Source = $file.FullName
            Sha    = $sha
        })
    }
    $sorted = $entries | Sort-Object Rel
    $fingerprint = ($sorted | ForEach-Object { "$($_.Rel):$($_.Sha)" }) -join "`n"
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($fingerprint)
    $buildHash = [System.BitConverter]::ToString([System.Security.Cryptography.SHA256]::HashData($bytes)).Replace('-', '').ToLowerInvariant()
    return [pscustomobject]@{
        BuildHash = $buildHash
        Entries   = $sorted
    }
}

function Swap-DirectoryAtomic {
    param([string]$SourceDir, [string]$TargetDir)
    $parent = Split-Path -Parent $TargetDir
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    $token = [guid]::NewGuid().ToString('N')
    $stage = Join-Path $parent (".vgc-upgrade-stage-$token")
    $previous = Join-Path $parent (".vgc-upgrade-prev-$token")
    $existed = Test-Path -LiteralPath $TargetDir
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    try {
        Copy-Item -Path (Join-Path $SourceDir '*') -Destination $stage -Recurse -Force
        if ($existed) {
            [System.IO.Directory]::Move($TargetDir, $previous)
        }
        try {
            [System.IO.Directory]::Move($stage, $TargetDir)
        } catch {
            if ($existed -and -not (Test-Path -LiteralPath $TargetDir) -and (Test-Path -LiteralPath $previous)) {
                [System.IO.Directory]::Move($previous, $TargetDir)
            }
            throw
        }
        if ($existed -and (Test-Path -LiteralPath $previous)) {
            Remove-Item -LiteralPath $previous -Recurse -Force
        }
    } finally {
        if (Test-Path -LiteralPath $stage) {
            Remove-Item -LiteralPath $stage -Recurse -Force
        }
    }
}

$DeployRoot = Assert-SafeNonRoot -PathValue $DeployRoot -Label 'DeployRoot'
$DataRoot = Assert-SafeNonRoot -PathValue $DataRoot -Label 'DataRoot'

$packageBin = Join-Path $PackageRoot 'bin'
$packagePlugin = Join-Path $PackageRoot 'plugin'
if (-not (Test-Path -LiteralPath $packageBin) -or -not (Test-Path -LiteralPath $packagePlugin)) {
    throw "发布包目录结构不完整：$PackageRoot"
}

$manifestCount = Verify-PackageManifest -Root $PackageRoot
Assert-DotNet10Runtime
if (-not $SkipRunningCheck) {
    Assert-NoRunningVgcProcesses
}

$runtimeSpec = Get-SameBuildRuntimeEntries -SourceBinDir $packageBin
$currentRoot = Join-Path $DeployRoot 'dist\current'
$targetBin = Join-Path $currentRoot 'bin'
$targetPlugin = Join-Path $currentRoot 'plugin'
$backupRoot = Join-Path $DeployRoot "update-backups\$BackupTag"
$runtimeRoot = Join-Path $DataRoot 'runtime'
$runtimeReleaseDir = Join-Path $runtimeRoot "releases\$($runtimeSpec.BuildHash)"
$pointerPath = Join-Path $runtimeRoot 'current.json'
$dbPath = Join-Path $DataRoot 'data\vnite-game-cache.db'

Write-Host "发布包校验通过：$manifestCount 项（$PackageRoot）"
Write-Host "目标部署根：$DeployRoot"
Write-Host "目标数据根：$DataRoot"
Write-Host "共享运行时版本：$($runtimeSpec.BuildHash)（$($runtimeSpec.Entries.Count) 个文件）"
Write-Host "备份目录：$backupRoot"

if ($PSCmdlet.ShouldProcess($backupRoot, '备份现有数据库、bin、plugin 与 runtime/current.json')) {
    New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
    if (Test-Path -LiteralPath $dbPath) {
        $dbBackupDir = Join-Path $backupRoot 'data'
        New-Item -ItemType Directory -Path $dbBackupDir -Force | Out-Null
        Copy-Item -LiteralPath $dbPath -Destination (Join-Path $dbBackupDir 'vnite-game-cache.db') -Force
        foreach ($sidecar in @('-wal', '-shm')) {
            if (Test-Path -LiteralPath ($dbPath + $sidecar)) {
                Copy-Item -LiteralPath ($dbPath + $sidecar) -Destination (Join-Path $dbBackupDir ("vnite-game-cache.db$sidecar")) -Force
            }
        }
    }
    if (Test-Path -LiteralPath $targetBin) {
        Copy-Item -LiteralPath $targetBin -Destination (Join-Path $backupRoot 'bin') -Recurse -Force
    }
    if (Test-Path -LiteralPath $targetPlugin) {
        Copy-Item -LiteralPath $targetPlugin -Destination (Join-Path $backupRoot 'plugin') -Recurse -Force
    }
    if (Test-Path -LiteralPath $pointerPath) {
        Copy-Item -LiteralPath $pointerPath -Destination (Join-Path $backupRoot 'current.json') -Force
    }
    if (-not $SkipVnitePlugin -and (Test-Path -LiteralPath $VnitePluginRoot)) {
        Copy-Item -LiteralPath $VnitePluginRoot -Destination (Join-Path $backupRoot 'vnite-plugin') -Recurse -Force
    }
}

if ($PSCmdlet.ShouldProcess($runtimeReleaseDir, '发布内容寻址共享运行时并原子切换 runtime/current.json')) {
    $releasesRoot = Join-Path $runtimeRoot 'releases'
    New-Item -ItemType Directory -Path $releasesRoot -Force | Out-Null
    if (-not (Test-Path -LiteralPath $runtimeReleaseDir)) {
        $stageRuntime = Join-Path $releasesRoot ('.stage-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $stageRuntime -Force | Out-Null
        try {
            foreach ($entry in $runtimeSpec.Entries) {
                $destFile = Join-Path $stageRuntime ($entry.Rel.Replace('/', '\'))
                New-Item -ItemType Directory -Path (Split-Path -Parent $destFile) -Force | Out-Null
                Copy-Item -LiteralPath $entry.Source -Destination $destFile -Force
                $actual = (Get-FileHash -LiteralPath $destFile -Algorithm SHA256).Hash.ToLowerInvariant()
                if ($actual -ne $entry.Sha) {
                    throw "共享运行时文件校验失败：$($entry.Rel)"
                }
            }
            [System.IO.Directory]::Move($stageRuntime, $runtimeReleaseDir)
        } finally {
            if (Test-Path -LiteralPath $stageRuntime) {
                Remove-Item -LiteralPath $stageRuntime -Recurse -Force
            }
        }
    }

    $pointerJson = "{`"build`":`"$($runtimeSpec.BuildHash)`"}"
    $pointerBytes = [System.Text.Encoding]::ASCII.GetBytes($pointerJson)
    if ($pointerBytes.Length -ne 76) {
        throw "runtime/current.json 长度异常：$($pointerBytes.Length) 字节（要求精确 76 字节 ASCII）"
    }
    $tempPointer = "$pointerPath.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        [System.IO.File]::WriteAllBytes($tempPointer, $pointerBytes)
        [System.IO.File]::Move($tempPointer, $pointerPath, $true)
    } finally {
        if (Test-Path -LiteralPath $tempPointer) {
            Remove-Item -LiteralPath $tempPointer -Force
        }
    }

    $readBack = [System.IO.File]::ReadAllBytes($pointerPath)
    if ($readBack.Length -ne 76 -or [System.Text.Encoding]::ASCII.GetString($readBack) -ne $pointerJson) {
        throw 'runtime/current.json 回读校验失败。'
    }
}

if ($PSCmdlet.ShouldProcess($currentRoot, '原子切换 dist/current/bin 与 dist/current/plugin')) {
    Swap-DirectoryAtomic -SourceDir $packageBin -TargetDir $targetBin
    Swap-DirectoryAtomic -SourceDir $packagePlugin -TargetDir $targetPlugin
}

if (-not $SkipVnitePlugin) {
    if ($PSCmdlet.ShouldProcess($VnitePluginRoot, '安装并校验 Vnite 插件')) {
        $installScript = Join-Path $PackageRoot 'scripts\install-vnite-plugin.ps1'
        & $installScript -VnitePluginRoot $VnitePluginRoot
    }
}

$deployManifest = Join-Path $currentRoot "SHA256SUMS.local-$BackupTag.txt"
if ($PSCmdlet.ShouldProcess($deployManifest, '生成并回读复验独立部署校验清单')) {
    $lines = [System.Collections.Generic.List[string]]::new()
    foreach ($sub in @('bin', 'plugin')) {
        $subRoot = Join-Path $currentRoot $sub
        foreach ($file in (Get-ChildItem -LiteralPath $subRoot -Recurse -File | Sort-Object FullName)) {
            $rel = $file.FullName.Substring($currentRoot.Length + 1).Replace('\', '/')
            $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
            $lines.Add("$hash  $rel")
        }
    }
    [System.IO.File]::WriteAllLines($deployManifest, $lines, [System.Text.UTF8Encoding]::new($false))

    # Re-read and verify every entry in the local deployment manifest.
    foreach ($line in Get-Content -LiteralPath $deployManifest -Encoding UTF8) {
        if ($line -notmatch '^([A-Fa-f0-9]{64})  (.+)$') { throw "部署清单格式异常：$line" }
        $actual = (Get-FileHash -LiteralPath (Join-Path $currentRoot $Matches[2]) -Algorithm SHA256).Hash
        if ($actual -ne $Matches[1]) { throw "部署清单回读失配：$($Matches[2])" }
    }
    Write-Host "本机原子升级完成：部署清单 $($lines.Count) 项全部复验通过（$deployManifest）。" -ForegroundColor Green
}
