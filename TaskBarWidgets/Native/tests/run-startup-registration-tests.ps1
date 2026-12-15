$ErrorActionPreference = 'Stop'
$nativeRoot = Split-Path -Parent $PSScriptRoot
$output = Join-Path $nativeRoot 'Bin\Tests\Startup'
& "$PSScriptRoot/Invoke-NativeFixture.ps1" StartupRegistrationTests -Mfc -OutputDirectory $output
