# fast-check (Windows twin of scripts/fast-check.sh): builds and tests the WORKING TREE, no container, no model call.
# Usage: powershell -ExecutionPolicy Bypass -File scripts\fast-check.ps1 [path ...]
# No path: files changed vs origin/main (committed, staged, unstaged, untracked). Mapping and slow tests: see fast-check.sh.
# Exit: 0 pass, 1 a build or test failed, 2 could not run. Not a selfcheck pass.
param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Paths)
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { [Console]::Error.WriteLine("fast-check: dotnet is not on PATH"); exit 2 }
Set-Location (Join-Path $PSScriptRoot '..')
$coreTests = 'tests/Factory.Core.Tests/Factory.Core.Tests.fsproj'
$intTests = 'tests/Factory.Integration.Tests/Factory.Integration.Tests.csproj'
$bflags = @('-p:FactoryAnalyzers=false', '-v:q', '-nologo', '-clp:NoSummary')

if ($Paths -and $Paths.Count -gt 0) { $files = $Paths }
else {
    $base = (git rev-parse --verify --quiet origin/main); if (-not $base) { $base = (git rev-parse --verify --quiet main) }
    if (-not $base) { [Console]::Error.WriteLine("fast-check: no origin/main to diff against; pass paths"); exit 2 }
    $files = @(git diff --name-only "$base...HEAD"; git diff --name-only HEAD; git ls-files --others --exclude-standard) | Sort-Object -Unique
}
$root = (Get-Location).Path
$files = $files | ForEach-Object { ($_ -replace '\\', '/') -replace ('^' + [regex]::Escape(($root -replace '\\', '/')) + '/'), '' -replace '^\./', '' } | Where-Object { $_ }
if (-not $files) { Write-Host "fast-check: nothing changed vs origin/main; nothing to check"; exit 0 }

$doCore = $false; $doInt = $false; $intAll = $false; $tokens = @()
foreach ($f in $files) {
    if ($f -match '^(src/Factory\.Core|tests/Factory\.Core\.Tests)(/|$)') { $doCore = $true }
    elseif ($f -match '^src/Factory\.(Harness|S2|Quality\.FSharp)/') {
        $doInt = $true
        if ($f -match '\.(csproj|fsproj|props)$|packages\.lock\.json$' -or -not (Test-Path $f)) { $intAll = $true }
        else { $tokens += ([IO.Path]::GetFileName($f) -split '\.')[0] }
    }
    elseif ($f -eq 'tests/Factory.Integration.Tests' -or $f -like 'tests/Factory.Integration.Tests/Fixtures/*' -or $f -like 'tests/fixtures/*' -or $f -match '^tests/Factory\.Integration\.Tests/(.*\.csproj|packages\.lock\.json)$') { $doInt = $true; $intAll = $true }
    elseif ($f -like 'tests/Factory.Integration.Tests/*.cs') { $doInt = $true; $tokens += (([IO.Path]::GetFileName($f) -split '\.')[0] -replace 'Tests$', '') }
    elseif ($f -in 'Directory.Build.props', 'Directory.Packages.props') { $doCore = $true; $doInt = $true; $intAll = $true }
}
if (-not $doCore -and -not $doInt) { Write-Host "fast-check: no build or test project is affected"; exit 0 }

$all = [Diagnostics.Stopwatch]::StartNew()
function Step($label, [scriptblock]$cmd) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    Write-Host "fast-check: >>> $label"
    & $cmd; $rc = $LASTEXITCODE
    Write-Host ("fast-check: <<< {0}: {1} ({2} s)" -f $label, $(if ($rc -eq 0) { 'pass' } else { 'FAIL' }), [int]$sw.Elapsed.TotalSeconds)
    if ($rc -ne 0) { Write-Host "fast-check: FAILED at: $label (stopped)"; exit 1 }
}
if ($doCore) {
    Step 'build Core tests' { dotnet build $coreTests @bflags }
    Step 'build Factory.S2 (every dependent of Core)' { dotnet build src/Factory.S2/Factory.S2.csproj @bflags }
    Step 'run Core tests (whole runner, no filter)' { dotnet run --no-build --project $coreTests | Where-Object { $_ -notmatch '^  pass  ' } }
}
if ($doInt) {
    $filter = 'FullyQualifiedName!~Docker'
    if (-not $intAll -and $tokens.Count -gt 0) {
        $sel = @(); $ok = $true
        foreach ($t in ($tokens | Sort-Object -Unique)) {
            if (Get-ChildItem tests/Factory.Integration.Tests -Recurse -Filter "*$t*.cs" | Where-Object { $_.FullName -notmatch '[\\/]Fixtures[\\/]' }) { $sel += "FullyQualifiedName~$t" }
            else { Write-Host "fast-check: no test file matches '$t'; running all non-Docker Integration tests"; $ok = $false; break }
        }
        if ($ok -and $sel.Count -gt 0) { $filter = '(' + ($sel -join '|') + ')&FullyQualifiedName!~Docker' }
    }
    Step "test Integration ($filter)" { dotnet test $intTests @bflags --filter $filter }
}
Write-Host ("fast-check: PASS in {0} s (working tree; not a selfcheck pass)" -f [int]$all.Elapsed.TotalSeconds)
