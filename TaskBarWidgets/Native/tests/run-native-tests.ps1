$ErrorActionPreference = 'Stop'
$nativeRoot = Split-Path -Parent $PSScriptRoot
$output = Join-Path $nativeRoot 'Bin\Tests'
$fixture = Join-Path $PSScriptRoot 'Invoke-NativeFixture.ps1'

& $fixture NativeSettingsValidationTests
& $fixture BatteryReadingsTests -Options /utf-8
& $fixture PeripheralTaskbarTests -Options /MD,/utf-8 -LinkOptions windowsapp.lib
& $fixture MonitorWorkerTests -Mfc -Options /utf-8
& $fixture MonitorReadingsTests
& $fixture NetworkCountersTests -Options /utf-8
& $fixture NativeMediaTests
& $fixture NativeMediaProtocolTests -Options /MD -LinkOptions windowsapp.lib,ole32.lib
& $fixture PluginIniOptionsTests
& $fixture HistoryTrafficFileTests -Mfc -Options ('/I"{0}"' -f (Join-Path $nativeRoot 'include')) -Arguments $output
Write-Host 'Native numeric, color, expiry, media-state and paged and legacy traffic-history regression tests passed.'

& $fixture CompositionResizeTests

$drawCommon = Get-Content -LiteralPath (Join-Path $nativeRoot 'TrafficMonitor\TaskBarDlgDrawCommon.cpp') -Raw
$reinitialize = [regex]::Match($drawCommon, 'CD2D1DeviceContextHelper::Reinitialize\(\)\s*\{(?<body>.*?)\r?\n\}', 'Singleline')
if (-not $reinitialize.Success) { throw 'CD2D1DeviceContextHelper::Reinitialize() was not found.' }
$reinitializeBody = $reinitialize.Groups['body'].Value
$resetIndex = $reinitializeBody.IndexOf('Reset();')
$createIndex = $reinitializeBody.IndexOf('CreateDeviceContext(')
if ($resetIndex -lt 0 -or ($createIndex -ge 0 -and $resetIndex -gt $createIndex)) {
    throw 'Reinitialize() must call Reset() before replacing the D2D1 device context, or a cached old context keeps the swap-chain buffer referenced.'
}
$resize = [regex]::Match($drawCommon, 'CDCompositionHelper::Resize\(const D2D1_SIZE_U size\)(?<body>.*?)\r?\n\}', 'Singleline')
if (-not $resize.Success) { throw 'CDCompositionHelper::Resize() was not found.' }
$resizeBody = $resize.Groups['body'].Value
if ($resizeBody.IndexOf('DXGI_ERROR_INVALID_CALL') -lt 0 -or $resizeBody.IndexOf('m_p_swap_chain1.Reset();') -lt 0) {
    throw 'Resize() must log the failed ResizeBuffers and rebuild the swap chain instead of retrying the same failure every frame.'
}
Write-Host 'Native composition resize detach order and swap-chain rebuild guard passed.'

& $fixture TaskbarRowLayoutTests
$ringOutput = Join-Path $output 'RingSamples'
& $fixture TaskbarRingContractTests -Options /MD,/utf-8 -Sources 'TrafficMonitor\TaskbarRingConfig.cpp','TrafficMonitor\TaskbarRingSignals.cpp' -LinkOptions windowsapp.lib,ole32.lib,advapi32.lib,uuid.lib
& $fixture TaskbarStatusRingTests -Options /MD,/utf-8 -Sources 'TrafficMonitor\TaskbarStatusRing.cpp','TrafficMonitor\TaskbarRingConfig.cpp','TrafficMonitor\TaskbarRingScene.cpp' -LinkOptions windowsapp.lib,ole32.lib,crypt32.lib,windowscodecs.lib,gdiplus.lib -Arguments $ringOutput
Write-Host "Native ring sample images: $ringOutput"
$offscreenOutput = Join-Path $output 'Offscreen'
$painter = 'TrafficMonitor\NativeMediaPainter.cpp'
& $fixture NativeMediaOffscreenTests -Options /MD -Sources $painter -Arguments $offscreenOutput
Write-Host "Native media offscreen images: $offscreenOutput"
$graphics = 'd2d1.lib','dwrite.lib','d3d11.lib','dcomp.lib','dxgi.lib','windowscodecs.lib','ole32.lib','user32.lib'
& $fixture NativeMediaRendererLifecycleTests -Options /MD -Sources 'TrafficMonitor\NativeMediaRenderer.cpp',$painter -LinkOptions $graphics

$reader = 'Ipc\NativePipeReader.cpp'
& $fixture NativePipeTransportTests -Options /MD -Sources $reader
Write-Host 'Native pipe completion, framing, cancellation and reconnect regression tests passed.'
& $fixture NativePipeIntegrationClient -Options /MD -Sources $reader -LinkOptions windowsapp.lib,ole32.lib -BuildOnly
Write-Host 'Native pipe integration client built for the managed cross-language test.'

$mediaHost = Get-Content -LiteralPath (Join-Path $nativeRoot 'TrafficMonitor\NativeMediaHost.cpp') -Raw
if ($mediaHost -match 'PeekNamedPipe|ExecuteScript|NavigateToString|CoreWebView2|chrome\.webview') {
    throw 'Native media host still contains WebView2 or idle pipe polling code.'
}
if ($mediaHost -notmatch 'SECURITY_IDENTIFICATION' -or $mediaHost -notmatch 'NativePipeReader') {
    throw 'Native media pipe must keep current-user pipe security and use the tested reader.'
}
$pipeReader = Get-Content -LiteralPath (Join-Path $nativeRoot 'Ipc\NativePipeReader.cpp') -Raw
if ($pipeReader -notmatch 'WaitForMultipleObjects' -or $pipeReader -notmatch 'CancelIoEx' -or $pipeReader -notmatch 'GetOverlappedResult') {
    throw 'Native pipe reader must keep cancelable event waits and overlapped completion handling.'
}
$taskbar = Get-Content -LiteralPath (Join-Path $nativeRoot 'TrafficMonitor\TaskBarDlg.cpp') -Raw
if ($taskbar -match 'SetTimer\(1243, 33' -or $taskbar -match 'nIDEvent == 1243') {
    throw 'Taskbar still contains the unconditional 33 ms media tick.'
}
