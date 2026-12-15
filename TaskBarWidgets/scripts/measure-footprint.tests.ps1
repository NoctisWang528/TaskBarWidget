$ErrorActionPreference = 'Stop'
$measure = Join-Path $PSScriptRoot 'measure-footprint.ps1'
$root = Join-Path (Split-Path -Parent $PSScriptRoot) ('artifacts\footprint-test-' + [Guid]::NewGuid().ToString('N'))
$build = Join-Path $root 'build'
New-Item -ItemType Directory -Path $build -Force | Out-Null
$info = Join-Path $build 'build-info.json'
Set-Content -LiteralPath $info -Value '{"version":"fixture-current"}' -Encoding UTF8

# Only resolve the test runner itself. No application, log or other installation is opened.
$fixturePath = Join-Path $build 'Media\fixture.exe'
function Get-FootprintFixtureProcess {
    param([string]$Name, [int]$Id)
    if ($Name -eq 'fixture') { return [pscustomobject]@{ Id = $PID; Path = $fixturePath } }
    if ($Id -eq $PID) { return [Diagnostics.Process]::GetCurrentProcess() }
    throw 'Unexpected sampling target'
}
Set-Alias -Scope Local -Name Get-Process -Value Get-FootprintFixtureProcess
$sample = @{
    ProcessNames = @('fixture')
    CountdownSeconds = 0
    BuildDirectory = $build
    OutputDirectory = $root
    SkipInternalMetrics = $true
}

& $measure @sample -Label timed -IntervalSeconds 2 -DurationSeconds 3
$report = Get-Content -LiteralPath (Get-ChildItem -LiteralPath $root -Filter '*-timed.json').FullName -Raw | ConvertFrom-Json
$rows = @(Import-Csv -LiteralPath $report.CsvPath)
if ($report.PlannedSamples -ne 2 -or $report.ElapsedSeconds -lt 3 -or $report.Processes.Count -ne 1 -or
    $report.Processes[0].Samples -ne $rows.Count -or $rows.Count -notin 1,2 -or
    $rows[-1].Tick -ne ($rows.Count - 1) -or $rows[-1].Id -ne $PID) {
    throw 'A three-second window with two-second intervals must schedule 0 and 2.'
}
# A stalled counters provider may use the full window on a busy CI machine.
if ($rows.Count -lt 2 -and -not ($report.Warnings -like '*planned samples*')) {
    throw 'Skipped samples must be reported.'
}
$missing = @($rows | Where-Object { [long]$_.PrivateWorkingSet -lt 0 }).Count
$pws = $report.Processes[0].Metrics.PrivateWorkingSet
if ($missing) {
    if ($pws -or -not ($report.Warnings -like '*private working set unavailable*')) { throw 'Unavailable PWS was treated as zero.' }
} elseif (-not $pws -or $pws.First -ne [long]$rows[0].PrivateWorkingSet) {
    throw 'PWS summary disagrees with the sampled process.'
}
if ($report.BuildVersion -ne 'fixture-current') { throw 'Current build version was lost.' }
Set-Content -LiteralPath $info -Value '{"ProductVersion":"fixture-legacy"}' -Encoding UTF8
& $measure @sample -Label legacy -IntervalSeconds 2 -DurationSeconds 1
$legacy = Get-Content -LiteralPath (Get-ChildItem -LiteralPath $root -Filter '*-legacy.json').FullName -Raw | ConvertFrom-Json
if ($legacy.PlannedSamples -ne 1 -or $legacy.ElapsedSeconds -lt 1 -or $legacy.BuildVersion -ne 'fixture-legacy' -or $legacy.Processes[0].Samples -ne 1) {
    throw 'The former build version field and shorter-than-interval windows must remain readable.'
}
$fixturePath = Join-Path $root 'build-other\fixture.exe'
try {
    & $measure @sample -Label sibling -DurationSeconds 1
    throw 'A sibling directory sharing the build name was accepted.'
} catch {
    if ($_.Exception.Message -notlike '*outside*') { throw }
}
$fixturePath = $null
try {
    & $measure @sample -Label unknown -DurationSeconds 1
    throw 'An unidentified process was attributed to a build.'
} catch {
    if ($_.Exception.Message -notlike '*Cannot verify the installation path*') { throw }
}
Write-Host 'Footprint timing, current and legacy versions, self-only sampling and path boundary passed.'
