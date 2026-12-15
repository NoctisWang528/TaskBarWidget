param([switch]$LiveNanjing)
$ErrorActionPreference = 'Stop'
$nativeRoot = Split-Path -Parent $PSScriptRoot
$productRoot = Split-Path -Parent $nativeRoot
$output = Join-Path $productRoot 'artifacts/tests/weather-native'
$objectsDirectory = Join-Path $nativeRoot 'TrafficMonitor/x64/Release'
$resource = Join-Path $objectsDirectory 'TrafficMonitor.res'
$json = Join-Path $objectsDirectory 'Builtins-yyjson.obj'
if (!(Test-Path -LiteralPath $resource) -or !(Test-Path -LiteralPath $json)) { throw 'Run a full native Release build first for the embedded resources and yyjson object.' }
$flags = '/DTBW_WEATHER_TESTS','/utf-8',('/I"{0}"' -f (Join-Path $nativeRoot 'Builtins')),('/I"{0}"' -f (Join-Path $nativeRoot 'include'))
$sources = @('Common.cpp','DataManager.cpp','DataApiHefengWeather.cpp','DataApiWeatherComCnSpider.cpp','WeatherService.cpp') |
    ForEach-Object { "Builtins/Weather/$_" }
$link = '/LTCG','/SUBSYSTEM:CONSOLE','Shlwapi.lib','Comctl32.lib','windowsapp.lib'
$arguments = @(Join-Path $output ("fixture-" + [Guid]::NewGuid().ToString('N')))
if ($LiveNanjing) { $arguments += '--live-nanjing' }
& "$PSScriptRoot/Invoke-NativeFixture.ps1" WeatherServiceTests -OutputDirectory $output -Mfc `
    -Options $flags -Sources ($sources + $json + $resource) -LinkOptions $link -Arguments $arguments
