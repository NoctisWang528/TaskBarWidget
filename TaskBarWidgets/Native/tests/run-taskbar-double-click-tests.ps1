$ErrorActionPreference = 'Stop'
& "$PSScriptRoot/Invoke-NativeFixture.ps1" TaskbarDoubleClickTests -LinkOptions user32.lib
Write-Host 'Taskbar double-click compatibility, timing, coordinates and application path checks passed.'
