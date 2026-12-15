param([Parameter(Mandatory = $true)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$productRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$directory = & (Join-Path $productRoot 'scripts/resolve-app-directory.ps1') -Directory $OutputDirectory
$include = Join-Path $productRoot '.packages/microsoft.windowsappsdk.runtime/2.5.1/include'
$compatibility = Join-Path $productRoot 'Native/TrafficMonitor/SharedRuntime.compat.manifest'
$link = 'windowsapp.lib','/MANIFEST:EMBED',('/MANIFESTINPUT:"{0}"' -f $compatibility)
& "$PSScriptRoot/Invoke-NativeFixture.ps1" ManagedRuntimeLaunchTests -Options ('/I"{0}"' -f $include) -LinkOptions $link -Arguments $directory
$result = Get-Content -LiteralPath (Join-Path $directory 'native-runtime-check.json') -Raw | ConvertFrom-Json
. (Join-Path $productRoot 'scripts/shared-runtime-process.ps1')
$prefix = (Get-SystemDotnetRoot).TrimEnd('\') + '\'
if (-not $result.success -or -not $result.runtimeDirectory.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Native launch did not select the system shared runtime.' }
