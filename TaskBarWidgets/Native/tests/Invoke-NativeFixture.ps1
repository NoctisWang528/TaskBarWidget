# Build a console regression or a synthetic pipe peer. The primary source and
# executable share the fixture name. Extra inputs are relative to Native/.
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position=0)][string]$Name,
    [string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'Bin\Tests'),
    [string[]]$Sources = @(),
    [string[]]$Options = @(),
    [string[]]$LinkOptions = @(),
    [string[]]$Arguments = @(),
    [switch]$Mfc,
    [switch]$BuildOnly
)
$ErrorActionPreference = 'Stop'
$nativeRoot = Split-Path -Parent $PSScriptRoot
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$component = if ($Mfc) { 'Microsoft.VisualStudio.Component.VC.ATLMFC' } else { 'Microsoft.VisualStudio.Component.VC.Tools.x86.x64' }
$installation = & $vswhere -latest -products '*' -version '[17.0,18.0)' -requires $component -property installationPath
if (-not $installation) { throw "Visual Studio 2022 with $component is required." }
$vcvars = Join-Path $installation 'VC\Auxiliary\Build\vcvars64.bat'

# The same source may be compiled with different flags by two fixtures.
$objects = Join-Path $OutputDirectory "obj\$Name"
New-Item -ItemType Directory -Path $objects -Force | Out-Null
$executable = Join-Path $OutputDirectory "$Name.exe"
$response = Join-Path $objects 'build.rsp'
$flags = @('/nologo', '/EHsc', '/std:c++20', '/W4', ('/Fe:"{0}"' -f $executable),
    ('/Fo:"{0}\\"' -f $objects), ('/Fd:"{0}\compiler.pdb"' -f $objects))
if ($Mfc) { $flags += @('/MD', '/D_AFXDLL', '/DUNICODE', '/D_UNICODE') }
$flags += $Options
$flags += '"{0}"' -f (Join-Path $PSScriptRoot "$Name.cpp")
foreach ($unit in $Sources) {
    $path = if ([IO.Path]::IsPathRooted($unit)) { $unit } else { Join-Path $nativeRoot $unit }
    $flags += '"{0}"' -f $path
}
if ($LinkOptions) { $flags += '/link'; $flags += $LinkOptions }
[IO.File]::WriteAllText($response, ($flags -join ' '), [Text.Encoding]::UTF8)
$command = 'call "{0}" >nul && cl @"{1}"' -f $vcvars, $response
& $env:ComSpec /d /s /c $command
if ($LASTEXITCODE -ne 0) { throw "$Name failed to build ($LASTEXITCODE)." }
if ($BuildOnly) { return }
& $executable @Arguments
if ($LASTEXITCODE -ne 0) { throw "$Name failed ($LASTEXITCODE)." }
