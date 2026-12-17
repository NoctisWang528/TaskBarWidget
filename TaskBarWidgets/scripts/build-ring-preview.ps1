[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$productRoot = Split-Path -Parent $PSScriptRoot
$output = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $output -Force | Out-Null
# Per-output object directory keeps .obj/.lib/.exp and logs out of the package.
$objectDirectory = Join-Path $output '.ring-preview-obj'
New-Item -ItemType Directory -Path $objectDirectory -Force | Out-Null
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$installation = & $vswhere -latest -products '*' -version '[17.0,18.0)' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $installation) { throw 'VS 2022 C++ x64 tools are required.' }
$source = Join-Path $productRoot 'Native\TrafficMonitor'
$dll = Join-Path $output 'TaskBarWidgets.RingPreview.dll'
$batch = Join-Path $objectDirectory 'build.cmd'
$commands = @(
    '@echo off',
    ('cd /d "' + $objectDirectory + '"'),
    ('call "' + (Join-Path $installation 'VC\Auxiliary\Build\vcvars64.bat') + '" >nul'),
    'if errorlevel 1 exit /b %errorlevel%'
)
foreach ($unit in @('TaskbarStatusRing.cpp', 'TaskbarRingScene.cpp', 'TaskbarRingConfig.cpp', 'TaskbarRingPreview.cpp')) {
    $object = Join-Path $objectDirectory ([IO.Path]::GetFileNameWithoutExtension($unit) + '.obj')
    $commands += ('cl /nologo /c /O2 /Gy /MT /std:c++20 /EHsc /W4 /utf-8 /DUNICODE /D_UNICODE /I"' + $source + '" "' + (Join-Path $source $unit) + '" /Fo"' + $object + '"')
    $commands += 'if errorlevel 1 exit /b %errorlevel%'
}
$objects = @('TaskbarStatusRing', 'TaskbarRingScene', 'TaskbarRingConfig', 'TaskbarRingPreview') | ForEach-Object { '"' + (Join-Path $objectDirectory ($_ + '.obj')) + '"' }
$commands += ('cl /nologo /LD /MT /std:c++20 /utf-8 /EHsc /O2 ' + ($objects -join ' ') + ' /link /OUT:"' + $dll + '" /IMPLIB:"' + (Join-Path $objectDirectory 'TaskBarWidgets.RingPreview.lib') + '" /MACHINE:X64 /DYNAMICBASE /NXCOMPAT /OPT:REF /OPT:ICF /INCREMENTAL:NO windowsapp.lib ole32.lib gdiplus.lib crypt32.lib')
$commands += 'exit /b %errorlevel%'
[IO.File]::WriteAllLines($batch, $commands, [Text.Encoding]::Default)
$log = Join-Path $objectDirectory 'build.log'
& $env:ComSpec /d /c $batch *> $log
if ($LASTEXITCODE -ne 0) { Get-Content -LiteralPath $log -Tail 80 | Write-Host; throw "Ring preview build failed. See $log" }
Write-Output $dll
