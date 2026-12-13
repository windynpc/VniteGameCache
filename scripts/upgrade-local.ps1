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
    $script:expected = @{}
    foreach ($line in $lines) {
        if ($line -notmatch '^([A-Fa-f0-9]{64})  (.+)$') {
            throw "校验清单格式非法：$line"
        }
        $digest = $Matches[1].ToUpperInvariant()
        $rel = $Matches[2]
        $rel = $rel.Replace('\','/')
        if ($rel -match '(^/|:|(^|/)\.\.(/|$))' -or $script:expected.ContainsKey($rel)) { throw 'Invalid manifest path' }
        $script:expected[$rel] = $digest
        $full = Join-Path $Root $rel
        if (-not (Test-Path -LiteralPath $full)) {
            throw "发布包缺少文件：$rel"
        }
        $actual = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToUpperInvariant()
        if ($actual -ne $digest) {
            throw "发布包校验失败：$rel（预期 $digest，实际 $actual）"
        }
    }
    foreach ($file in Get-ChildItem -LiteralPath $Root -File -Recurse -Force) {
        $relative = [IO.Path]::GetRelativePath($Root,$file.FullName).Replace('\','/')
        if ($relative -ne 'SHA256SUMS.txt' -and !$script:expected.ContainsKey($relative)) { throw "Unlisted $relative" }
    }
    # build-release embeds the exact required inventory, including optional integration assets.
    $inventory = '__VGC_PACKAGE_INVENTORY__'
    if (!$inventory.StartsWith('__')) {
        foreach ($required in $inventory.Split('|')) {
            if (!$script:expected.ContainsKey($required)) { throw "Missing package asset $required" }
        }
        if ($inventory.Split('|').Count -ne $script:expected.Count) { throw 'Unexpected package assets' }
    }
    foreach ($required in 'bin/VGC.Launcher.exe','bin/VniteGameCache.Launching.dll','bin/VniteGameCache.Agent.exe','bin/VniteGameCache.Wrapper.exe','bin/VniteGameCache.ControlPanel.exe','plugin/index.js','plugin/manifest.json','plugin/lib/commands.js') {
        if (!$script:expected.ContainsKey($required)) { throw "Missing $required" }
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

if ($BackupTag -notmatch '^[a-zA-Z0-9_-]+$' -or (Test-Path -LiteralPath $backupRoot)) { throw 'Invalid or reused backup tag' }
if (!$SkipVnitePlugin) { $VnitePluginRoot = Assert-SafeNonRoot $VnitePluginRoot 'plugin' }
if (!$PSCmdlet.ShouldProcess($DeployRoot,'Backup, stage, verify and activate VGC')) { return }
New-Item -ItemType Directory -Path $backupRoot | Out-Null
$lease = [IO.File]::Open((Join-Path $DeployRoot '.upgrade.lock'),'OpenOrCreate','ReadWrite','None')
$changes = [Collections.Generic.List[object]]::new()
$manifest = [Collections.Generic.List[string]]::new()
$oldRoot = $env:VGC_DATA_ROOT
function Check-Tree($path) {
    foreach ($file in (Get-ChildItem -LiteralPath $path -Force -Recurse)) {
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unsafe link $file" }
    }
}
function Stage-Tree($name,$target,$entries,$immutable) {
    # Nest transient copies so host plugin discovery cannot load a second manifest.
    $work = "$target.vgc-transaction-$BackupTag"
    if (Test-Path -LiteralPath $work) { throw "Existing transaction: $work" }
    $stage = Join-Path $work 'stage'
    $old = Join-Path $work 'previous'
    $backup = Join-Path $backupRoot $name
    $exists = Test-Path -LiteralPath $target
    if ((Test-Path -LiteralPath $stage) -or (Test-Path -LiteralPath $old)) { throw 'Stale upgrade staging' }
    if ($exists) {
        if ((Get-Item -LiteralPath $target).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unsafe target' }
        Check-Tree $target
        Copy-Item -LiteralPath $target -Destination $backup -Recurse -Force
    }
    if ($immutable -and $exists) {
        if (@(Get-ChildItem -LiteralPath $target -File -Force -Recurse).Count -ne $entries.Count) { throw 'Invalid runtime set' }
        $stage = $target
    } else {
        New-Item -ItemType Directory -Path $work -Force | Out-Null
        $changes.Add([pscustomobject]@{Target=$target;Stage=$stage;Old=$old;Installed=$false;Moved=$false;Entries=$entries})
        if ($exists) { Copy-Item -LiteralPath $backup -Destination $stage -Recurse -Force }
        else { New-Item -ItemType Directory -Path $stage -Force | Out-Null }
    }
    foreach ($entry in $entries) {
        $dest = Join-Path $stage $entry.Rel
        if ($stage -ne $target) {
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest)) | Out-Null
            Copy-Item -LiteralPath $entry.Source -Destination $dest -Force
        }
        if ((Get-FileHash -LiteralPath $dest).Hash -ne $entry.Sha) { throw "Stage mismatch $dest" }
        $manifest.Add("$($entry.Sha)  $name/$($entry.Rel)")
    }
}
function Package-Entries($prefix) {
    foreach ($rel in $expected.Keys) {
        if ($rel.StartsWith("$prefix/")) {
            [pscustomobject]@{Rel=$rel.Substring($prefix.Length+1);Source=(Join-Path $PackageRoot $rel);Sha=$expected[$rel]}
        }
    }
}
$local = Join-Path $currentRoot "SHA256SUMS.local-$BackupTag.txt"
$manifestCreated = $false
$tmp = "$pointerPath.$([guid]::NewGuid().ToString('N')).tmp"
try {
    $env:VGC_DATA_ROOT = $DataRoot
    & (Join-Path $packageBin 'VniteGameCache.Agent.exe') upgrade-backup (Join-Path $backupRoot 'database.db')
    if ($LASTEXITCODE) { throw 'Online backup failed' }
    if (Test-Path -LiteralPath $pointerPath) { Copy-Item -LiteralPath $pointerPath -Destination $backupRoot }
    Stage-Tree runtime $runtimeReleaseDir $runtimeSpec.Entries $true
    Stage-Tree bin $targetBin @(Package-Entries bin) $false
    Stage-Tree plugin $targetPlugin @(Package-Entries plugin) $false
    if (!$SkipVnitePlugin) { Stage-Tree host $VnitePluginRoot @(Package-Entries plugin) $false }
    $bytes = [Text.Encoding]::ASCII.GetBytes(('{"build":"' + $runtimeSpec.BuildHash + '"}'))
    if ($bytes.Length -ne 76) { throw 'Invalid pointer' }
    [IO.File]::WriteAllBytes($tmp,$bytes)
    $manifest.Add("$((Get-FileHash -LiteralPath $tmp).Hash)  current.json")
    foreach ($change in $changes) {
        if (Test-Path -LiteralPath $change.Target) {
            [IO.Directory]::Move($change.Target,$change.Old)
            $change.Moved = $true
        }
        [IO.Directory]::Move($change.Stage,$change.Target)
        $change.Installed = $true
        foreach ($entry in $change.Entries) {
            if ((Get-FileHash -LiteralPath (Join-Path $change.Target $entry.Rel)).Hash -ne $entry.Sha) { throw 'Installation mismatch' }
        }
    }
    if (Test-Path -LiteralPath $local) { throw 'Duplicate local manifest' }
    [IO.File]::WriteAllLines($local,$manifest)
    $manifestCreated = $true
    if (Compare-Object $manifest ([IO.File]::ReadAllLines($local))) { throw 'Deployment manifest readback mismatch' }
    [IO.File]::Move($tmp,$pointerPath,$true)
} catch {
    if ($manifestCreated) { Remove-Item -LiteralPath $local -ErrorAction SilentlyContinue }
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -ErrorAction SilentlyContinue }
    for ($i=$changes.Count-1; $i -ge 0; $i--) {
        $change=$changes[$i]
        try {
            if ($change.Installed) { [IO.Directory]::Move($change.Target,$change.Stage) }
            if ($change.Moved) { [IO.Directory]::Move($change.Old,$change.Target) }
        } catch { Write-Warning "Rollback requires review: $($change.Target) $_" }
    }
    throw
} finally {
    $env:VGC_DATA_ROOT=$oldRoot
    $lease.Dispose()
}
Write-Host "Verified $manifestCount package files and $($manifest.Count) deployment entries"
