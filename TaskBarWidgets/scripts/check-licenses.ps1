[CmdletBinding()]
param([string]$Directory)
$ErrorActionPreference = 'Stop'
$product = Split-Path -Parent $PSScriptRoot
$repo = Split-Path -Parent $product
# LICENSE is the frozen MITNC-1.0 text with the project copyright line.
# Normalize checkout line endings only for the upstream text comparisons.
$grant = [IO.File]::ReadAllText((Join-Path $repo 'LICENSE')).Replace("`r`n", "`n")
$hash = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($grant)))
if ($hash -ne 'c6adc886e9ff14acf809b4dfc29b3b1199b2e6c93d635b8c2969a853e55806ef') {
    throw 'The project license does not match the reviewed MITNC-1.0 grant. See THIRD-PARTY-NOTICES.md.'
}
$upstream = [IO.File]::ReadAllText((Join-Path $product 'licenses/Anti-996.txt')).Replace("`r`n", "`n")
foreach ($file in 'Native/LICENSE', 'Native/LICENSE_CN') {
    $original = [IO.File]::ReadAllText((Join-Path $product $file)).Trim().Replace("`r`n", "`n")
    if (!$original -or !$upstream.Contains($original)) { throw "Incomplete TrafficMonitor text for $file" }
}
foreach ($file in 'LICENSE', 'NOTICE') {
    $source = (Get-FileHash -LiteralPath (Join-Path $repo $file)).Hash
    if ((Get-FileHash -LiteralPath (Join-Path $product $file)).Hash -ne $source) {
        throw "$file in the product tree must match the repository copy."
    }
}
$art = [IO.File]::ReadAllText((Join-Path $product 'licenses/Brand-Artwork.txt'))
if (!$art.Contains('Solar Bold by 480 Design') -or !$art.Contains('https://creativecommons.org/licenses/by/4.0/')) {
    throw 'Missing Solar attribution or license link for peripheral artwork.'
}
if ($Directory) {
    foreach ($file in 'LICENSE', 'NOTICE', 'THIRD-PARTY-NOTICES.md', 'licenses/Anti-996.txt', 'licenses/MIT.txt', 'licenses/Other.txt',
            'licenses/Brand-Artwork.txt', 'licenses/QWeather-CC-BY-4.0.txt') {
        $expected = (Get-FileHash -LiteralPath (Join-Path $product $file)).Hash
        if ((Get-FileHash -LiteralPath (Join-Path $Directory $file)).Hash -ne $expected) {
            throw "Stale or missing attribution in package: $file"
        }
    }
}
Write-Host 'Verified MITNC-1.0 grant, scope and original TrafficMonitor license texts.'
