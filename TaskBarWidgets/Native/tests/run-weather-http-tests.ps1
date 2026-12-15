param()
$ErrorActionPreference = 'Stop'
$nativeRoot = Split-Path -Parent $PSScriptRoot
$productRoot = Split-Path -Parent $nativeRoot
$output = Join-Path $productRoot 'artifacts/tests/weather-http'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$flags = '/DTBW_WEATHER_TESTS','/utf-8',('/I"{0}"' -f (Join-Path $nativeRoot 'Builtins'))
$link = '/SUBSYSTEM:CONSOLE','winhttp.lib','ws2_32.lib'
Push-Location $output
try {
    & "$PSScriptRoot/Invoke-NativeFixture.ps1" WeatherHttpTransportTests -OutputDirectory $output -Mfc `
        -Sources 'Builtins/Weather/Common.cpp' -Options $flags -LinkOptions $link
}
finally { Pop-Location }
