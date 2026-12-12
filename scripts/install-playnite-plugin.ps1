param(
    [Parameter(Mandatory)][string]$ExtensionsRoot
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$bin = (Resolve-Path -LiteralPath (Join-Path $root 'bin')).Path
$members = @('extension.yaml', 'VniteGameCache.Playnite.dll')
$manifest = Get-Content -LiteralPath (Join-Path $root 'SHA256SUMS.txt')
foreach ($member in $members) {
    $file = Join-Path $root "playnite/$member"
    $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    if ($manifest -notcontains "$hash  playnite/$member") { throw "Checksum mismatch: $member" }
}
$target = Join-Path (Resolve-Path -LiteralPath $ExtensionsRoot).Path '8e020497-dde3-4603-a05e-fa095fb28274'
if (Test-Path -LiteralPath $target) { throw 'Extension already exists. Back it up before reinstalling.' }
$stage = "$target.$([guid]::NewGuid().ToString('N')).stage"
New-Item -ItemType Directory -Path $stage | Out-Null
foreach ($member in $members) {
    Copy-Item -LiteralPath (Join-Path $root "playnite/$member") -Destination $stage
}
[IO.File]::WriteAllText((Join-Path $stage 'vgc-bin.txt'), $bin)
Move-Item -LiteralPath $stage -Destination $target
Write-Output $target
