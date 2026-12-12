param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install MSVC x64 Build Tools with the Windows SDK.' }
$work = Join-Path $PSScriptRoot '..\artifacts\native-x64'
New-Item -ItemType Directory -Path $work -Force | Out-Null
Push-Location $work
try {
    & (Join-Path $PSScriptRoot '..\src\VGC.Launcher.Native\build.cmd') $vs
    if ($LASTEXITCODE) { throw 'Native launcher build failed' }
} finally { Pop-Location }
$image = Get-Item -LiteralPath (Join-Path $work 'VGC.Launcher.exe')
if ($image.Length -gt 150KB) { throw 'Native launcher exceeds size budget' }
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
Copy-Item -LiteralPath $image.FullName -Destination $OutputDirectory -Force
