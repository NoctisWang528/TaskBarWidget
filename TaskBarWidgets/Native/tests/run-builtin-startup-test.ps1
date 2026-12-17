# Reuses real Release provider objects and resources; no product/UI launch.
$ErrorActionPreference = 'Stop'
$nativeRoot = Split-Path -Parent $PSScriptRoot
$objectsDirectory = Join-Path $nativeRoot 'TrafficMonitor/x64/Release'
# Evaluate the production list. Never pick up retired or unrelated objects
# left by an incremental build. The host bridge uses the test's stub instead.
$props = Join-Path $nativeRoot 'Builtins/Builtins.props'
$metadata = & dotnet msbuild $props -nologo -getItem:ClCompile -p:IntDir=obj/
if ($LASTEXITCODE) { throw 'Failed to evaluate the built-in source list.' }
$items = ($metadata -join "`n" | ConvertFrom-Json).Items.ClCompile
$inputs = @()
foreach ($item in $items) {
    if ($item.Identity -eq 'BuiltinHardwarePower.cpp') { continue }
    $object = [IO.Path]::GetFileName($item.ObjectFileName)
    if ($object -notlike 'Builtins-*.obj' -or $item.PrecompiledHeader -ne 'NotUsing' -or
        ($item.Extension -eq '.cpp' -and (!$item.BuiltinModule -or $item.AdditionalOptions -notmatch '/utf-8'))) {
        throw "Missing provider build metadata for $($item.Identity)"
    }
    $path = Join-Path $objectsDirectory $object
    if ($inputs -contains $path) { throw "Duplicate built-in object $object" }
    $inputs += $path
}
$inputs += Join-Path $objectsDirectory 'TrafficMonitor.res'
foreach ($path in $inputs) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Run a full Release build first. Missing $path" }
}
$link = '/LTCG','/SUBSYSTEM:CONSOLE','Shlwapi.lib','Comctl32.lib','windowsapp.lib'
$inputs += Join-Path $PSScriptRoot 'BuiltinBatteryFormatting.cpp'
$options = @('/utf-8', ('/I"{0}"' -f (Join-Path $nativeRoot 'include')))
$fixtureRoot = Join-Path $nativeRoot ("../artifacts/builtin-tests/" + [guid]::NewGuid().ToString('N'))
& "$PSScriptRoot/Invoke-NativeFixture.ps1" BuiltinStartupTests -Mfc -Options $options -Sources $inputs -LinkOptions $link -Arguments $fixtureRoot
