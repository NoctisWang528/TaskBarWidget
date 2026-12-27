[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$SourceOnly
)
$ErrorActionPreference = 'Stop'
$productRoot = Split-Path -Parent $PSScriptRoot
$logDirectory = Join-Path $productRoot 'artifacts\logs'
New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null

function Invoke-Regression([string]$Name, [scriptblock]$Run) {
    $log = Join-Path $logDirectory "$Name.log"
    try {
        & $Run *> $log
        if ($LASTEXITCODE -ne 0) { throw "Exit code $LASTEXITCODE" }
    }
    catch {
        Get-Content -LiteralPath $log -Tail 35 -ErrorAction SilentlyContinue | Write-Host
        throw "Failed $Name. See $log. $_"
    }
    Get-Content -LiteralPath $log -Tail 3 | Write-Host
    Write-Host "Passed $Name"
}

Push-Location $productRoot
try {
    & "$PSScriptRoot/check-boundaries.ps1"
    & "$PSScriptRoot/check-licenses.ps1"
    Invoke-Regression 'public-document-links' { python -B scripts/check-doc-links.py }
    Invoke-Regression 'peripheral-inventory' { python -B scripts/generate-peripheral-compatibility.py --check }
    Invoke-Regression 'peripheral-inventory-tests' { python -B scripts/peripheral_compatibility.tests.py }
    Invoke-Regression 'peripheral-glyphs' { python -B scripts/generate-peripheral-glyphs.py --check }
    Invoke-Regression 'architecture-tests' { python -B scripts/check_architecture.tests.py }
    & "$PSScriptRoot/check-factory-defaults.ps1"
    Invoke-Regression 'history-import-tests' { & "$PSScriptRoot/import-traffic-history.tests.ps1" }
    Invoke-Regression 'footprint-tests' { & "$PSScriptRoot/measure-footprint.tests.ps1" }
    Invoke-Regression 'peripheral-sync-tests' { python -B tests/PeripheralHost.Tests/test_sync.py }

    & "$PSScriptRoot/sync-vigil-watt.ps1" -Check
    if ($SourceOnly) {
        Write-Host 'Source checks passed. Compilation, runtime tests and desktop acceptance were not run.'
        return
    }

    # This builds NativePipeIntegrationClient before the managed cross-language tests.
    Invoke-Regression 'native-state-tests' { & ./Native/tests/run-native-tests.ps1 }
    Invoke-Regression 'taskbar-double-click-tests' { & ./Native/tests/run-taskbar-double-click-tests.ps1 }
    Invoke-Regression 'startup-definition-tests' { & ./Native/tests/run-startup-registration-tests.ps1 }

    # Keep VSTest and its managed host on the same installed dotnet runtime.
    # A generated testhost.exe may not have permission to monitor the SDK process.
    $dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
    # dotnet test silently succeeds after just restoring an executable project.
    # Run each executable's real scenario, rejecting unknown test runners.
    $projects = Get-ChildItem -LiteralPath 'tests', 'UI.Tests' -Recurse -Filter '*.csproj' |
        Where-Object { $_.FullName.Substring($productRoot.Length) -notmatch '[\\/](bin|obj)[\\/]' } |
        Sort-Object FullName
    if (-not $projects) { throw 'No managed regression projects were found.' }
    foreach ($project in $projects) {
        $name = $project.BaseName
        $xml = [xml](Get-Content -LiteralPath $project.FullName -Raw)
        if ($xml.Project.PropertyGroup.IsTestProject -contains 'true') {
            Invoke-Regression "$name-tests" {
                & $dotnet test $project.FullName -c $Configuration -p:BuildInParallel=false --verbosity minimal -- "RunConfiguration.DotNetHostPath=$dotnet" "RunConfiguration.TreatNoTestsAsError=true"
            }
        }
        elseif ($name -eq 'TaskBarWidgets.UI.Tests') {
            Invoke-Regression "$name-tests" {
                dotnet run --project $project.FullName -c $Configuration -p:BuildInParallel=false
            }
        }
        elseif ($name -eq 'Peripheral.Provider.Tests') {
            Invoke-Regression "$name-tests" { & ./Native/tests/run-peripheral-provider-tests.ps1 -Configuration $Configuration }
        }
        else { throw "No regression runner configured for $($project.FullName)" }
    }

    $hostOutput = Join-Path $productRoot "artifacts/tests/PeripheralHost/$Configuration"
    $hostExe = Join-Path $hostOutput 'TaskBarWidgets.PeripheralHost.exe'
    Invoke-Regression 'peripheral-host-build' {
        dotnet build PeripheralHost -c $Configuration -p:BuildInParallel=false -o $hostOutput --verbosity minimal
    }
    Invoke-Regression 'peripheral-host-replay' { & $hostExe --self-test }
    Invoke-Regression 'peripheral-host-lifecycle' { python -B tests/PeripheralHost.Tests/lifecycle_test.py --host $hostExe }
    Write-Host 'Automated verification passed. Real desktop behavior still requires separate acceptance.'
}
finally { Pop-Location }
