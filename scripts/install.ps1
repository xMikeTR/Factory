# Installs `factory` and `factory-s2` (the same command) on Windows: factory-s2.cmd runs this clone from source, so `git pull` updates it.
# Usage: powershell -ExecutionPolicy Bypass -File scripts\install.ps1 [-BinDir <dir>]
param([string]$BinDir)
$ErrorActionPreference = 'Stop'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Error "'dotnet' is not on your PATH. Install the .NET 9 SDK (https://dot.net), open a new terminal, and run this again."
    exit 1
}

if (-not $BinDir) { $BinDir = Join-Path $env:LOCALAPPDATA 'Programs\factory-s2' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'src\Factory.S2'
if (-not (Test-Path $project)) { Write-Error "$project not found; run this from a factory-s2 clone."; exit 1 }

New-Item -ItemType Directory -Force -Path $BinDir | Out-Null
$BinDir = (Resolve-Path $BinDir).Path
$target = Join-Path $BinDir 'factory-s2.cmd'
if (Test-Path $target) { Write-Host "replacing existing $target" }

Set-Content -Path $target -Encoding ASCII -Value "@dotnet run --project `"$project`" -- %*"
Write-Host "installed $target -> $project"
# the short name: `factory` does the same as `factory-s2`
$short = Join-Path $BinDir 'factory.cmd'
Set-Content -Path $short -Encoding ASCII -Value "@dotnet run --project `"$project`" -- %*"
Write-Host "installed $short (same command, shorter name)"

$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
$entries = @($userPath -split ';' | Where-Object { $_ })
if ($entries -notcontains $BinDir) {
    $newPath = (@($entries) + $BinDir) -join ';'
    [Environment]::SetEnvironmentVariable('Path', $newPath, 'User')
    Write-Host ""
    Write-Host "$BinDir was not on your user PATH; added it. Open a new terminal for it to take effect."
}

Write-Host ""
Write-Host "If PowerShell refused to run this script, use: powershell -ExecutionPolicy Bypass -File scripts\install.ps1"
Write-Host "Next: factory setup"
