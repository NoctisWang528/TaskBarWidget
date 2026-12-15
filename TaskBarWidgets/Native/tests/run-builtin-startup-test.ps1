# Reuses real Release provider objects and resources; no product/UI launch.
$ErrorActionPreference = 'Stop'
$nativeRoot = Split-Path -Parent $PSScriptRoot
$objectsDirectory = Join-Path $nativeRoot 'TrafficMonitor/x64/Release'
$objects = @(Get-ChildItem -LiteralPath $objectsDirectory -Filter 'Builtins-*.obj')
$resource = Join-Path $objectsDirectory 'TrafficMonitor.res'
if ($objects.Count -lt 10 -or -not (Test-Path -LiteralPath $resource)) { throw 'Run a full Release build first.' }
$inputs = @($objects.FullName) + $resource
$link = '/LTCG','/SUBSYSTEM:CONSOLE','Shlwapi.lib','Comctl32.lib','windowsapp.lib'
& "$PSScriptRoot/Invoke-NativeFixture.ps1" BuiltinStartupTests -Mfc -Options /utf-8 -Sources $inputs -LinkOptions $link
