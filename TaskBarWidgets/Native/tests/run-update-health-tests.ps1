[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$productRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$testOutput = Join-Path $productRoot 'Native\Bin\Tests'
# The asInvoker handshake fixture adds a 64-character installation key and a
# 32-character job ID. Leave room for Win32 process launch in linked checkouts.
$evidence = Join-Path $productRoot ('artifacts\health-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
New-Item -ItemType Directory -Path $evidence | Out-Null
$exe = Join-Path $testOutput 'UpdateHealthTests.exe'
$flags = '/MT','/utf-8','/DUNICODE','/D_UNICODE'
$link = 'windowsapp.lib','shell32.lib','user32.lib','ole32.lib','bcrypt.lib','/MANIFEST:EMBED',
    '/MANIFESTUAC:"level=''asInvoker'' uiAccess=''false''"'
# Inspect the embedded execution level before launching the synthetic peer.
& "$PSScriptRoot/Invoke-NativeFixture.ps1" UpdateHealthTests -Options $flags -LinkOptions $link -BuildOnly
$sdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
$manifestTool = Get-ChildItem -LiteralPath $sdkBin -Directory | Where-Object Name -Match '^\d+\.\d+\.\d+\.\d+$' | Sort-Object Name -Descending | ForEach-Object { Join-Path $_.FullName 'x64\mt.exe' } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $manifestTool) { throw 'Windows SDK manifest inspection tool is required.' }
$manifestPath = Join-Path $evidence 'fixture.manifest'
& $manifestTool -nologo "-inputresource:$exe;#1" "-out:$manifestPath"
if ($LASTEXITCODE -ne 0) { throw 'Native handshake fixture manifest missing.' }
$manifestXml = [xml](Get-Content -LiteralPath $manifestPath -Raw)
if ($manifestXml.SelectSingleNode("//*[local-name()='requestedExecutionLevel']").level -ne 'asInvoker') { throw 'Native handshake fixture must never request elevation.' }
$install = [IO.Path]::GetFullPath((Join-Path $evidence 'install-é-ı')).TrimEnd('\')
$key = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($install.ToUpperInvariant()))).ToLowerInvariant()
& $exe $evidence $key
if ($LASTEXITCODE -ne 0) { throw "Update health tests failed. Evidence: $evidence" }
Write-Host "Native update health checks passed. Evidence: $evidence"
