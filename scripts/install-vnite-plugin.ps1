param(
    [string]$VnitePluginRoot = "$env:APPDATA\vnite\app\plugins\vnite-game-cache"
)

$ErrorActionPreference = 'Stop'

$packageRoot = Split-Path -Parent $PSScriptRoot
$pluginSource = Join-Path $packageRoot 'plugin'
$binRoot = Join-Path $packageRoot 'bin'

$requiredFiles = @(
    (Join-Path $pluginSource 'index.js'),
    (Join-Path $pluginSource 'per-game-wrapper-migration.js'),
    (Join-Path $pluginSource 'package.json'),
    (Join-Path $pluginSource 'manifest.json'),
    (Join-Path $binRoot 'VniteGameCache.Wrapper.exe'),
    (Join-Path $binRoot 'VniteGameCache.Agent.exe'),
    (Join-Path $binRoot 'VniteGameCache.ControlPanel.exe')
)

$missingFiles = $requiredFiles | Where-Object { -not (Test-Path -LiteralPath $_) }
if ($missingFiles.Count -gt 0) {
    throw "发布包不完整，缺少文件：`n$($missingFiles -join "`n")"
}

$dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
if ($null -eq $dotnetCommand) {
    Write-Warning '.NET 10 Desktop Runtime 未在 PATH 中找到。若程序无法启动，请安装 .NET 10 Desktop Runtime x64。'
} else {
    $runtimes = & $dotnetCommand.Source --list-runtimes 2>$null
    $hasNetCore = $runtimes -match '^Microsoft\.NETCore\.App 10\.'
    $hasDesktop = $runtimes -match '^Microsoft\.WindowsDesktop\.App 10\.'
    if (-not ($hasNetCore -and $hasDesktop)) {
        Write-Warning '.NET 10 Desktop Runtime x64 不完整，ControlPanel 或 Wrapper 可能无法启动。'
    }
}

# Only replace plugin-owned files. Keep host data and unrelated files in place.
$root = [IO.Path]::GetFullPath($VnitePluginRoot).TrimEnd('\')
if (!$root -or $root -eq [IO.Path]::GetPathRoot($root).TrimEnd('\') -or $root -eq $pluginSource) {
    throw 'Invalid plugin installation directory'
}
$expected = @{}
foreach ($line in Get-Content -LiteralPath (Join-Path $packageRoot 'SHA256SUMS.txt') -Encoding UTF8) {
    if ($line -notmatch '^([a-f0-9]{64})  plugin/(.+)$') { continue }
    $hash = $Matches[1]
    $name = $Matches[2]
    if ($name -notmatch '^(index\.js|per-game-wrapper-migration\.js|package\.json|manifest\.json|lib/([a-z0-9_-]+/)*[a-z0-9_.-]+\.js)$' -or $expected.ContainsKey($name)) {
        throw "Unexpected plugin entry: $name"
    }
    $expected[$name] = $hash
}
foreach ($name in @('index.js','per-game-wrapper-migration.js','package.json','manifest.json')) {
    if (!$expected.ContainsKey($name)) { throw "Missing plugin checksum: $name" }
}
function Assert-PluginFiles([string]$Directory) {
    foreach ($name in $expected.Keys) {
        if ((Get-FileHash -LiteralPath (Join-Path $Directory $name) -Algorithm SHA256).Hash -ne $expected[$name]) {
            throw "Plugin checksum mismatch: $name"
        }
    }
}
Assert-PluginFiles $pluginSource
$parent = Split-Path -Parent $root
$stage = Join-Path $parent ('.vgc-stage-' + [guid]::NewGuid().ToString('N'))
$backup = "$stage.previous"
$existing = Test-Path -LiteralPath $root
if ($existing) {
    $item = Get-Item -LiteralPath $root -Force
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unsafe plugin installation directory'
    }
    if (@(Get-ChildItem -LiteralPath $root -Recurse -Force -Attributes ReparsePoint).Count) {
        throw 'Plugin directory contains links'
    }
}
New-Item -ItemType Directory -Path $stage -Force | Out-Null
try {
    if ($existing) {
        foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -File -Force) {
            $name = $file.FullName.Substring($root.Length + 1).Replace('\','/')
            if ($expected.ContainsKey($name) -or $name -match '^lib/.+\.js$') { continue }
            $target = Join-Path $stage $name
            New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $target
        }
    }
    foreach ($name in $expected.Keys) {
        $target = Join-Path $stage $name
        New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $pluginSource $name) -Destination $target
    }
    Assert-PluginFiles $stage
    if ($existing) { [IO.Directory]::Move($root, $backup) }
    try {
        [IO.Directory]::Move($stage, $root)
    } catch {
        if ($existing) { [IO.Directory]::Move($backup, $root) }
        throw
    }
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
if ($existing) { Remove-Item -LiteralPath $backup -Recurse -Force }

Write-Host ''
Write-Host 'Vnite 游戏缓存插件已安装或更新。' -ForegroundColor Green
Write-Host "插件目录: $VnitePluginRoot"
Write-Host "Wrapper:  $(Join-Path $binRoot 'VniteGameCache.Wrapper.exe')"
Write-Host "Agent:    $(Join-Path $binRoot 'VniteGameCache.Agent.exe')"
Write-Host "控制台:   $(Join-Path $binRoot 'VniteGameCache.ControlPanel.exe')"
Write-Host ''
Write-Host '请完全退出并重新启动 Vnite，然后填写以上三个路径。'
