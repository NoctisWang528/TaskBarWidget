[CmdletBinding()]
param([string]$OutputDirectory, [switch]$SkipPointer)
$ErrorActionPreference = 'Stop'
$productRoot = Split-Path -Parent $PSScriptRoot
$directory = & (Join-Path $PSScriptRoot 'resolve-app-directory.ps1') -Directory $OutputDirectory
$uiDirectory = Join-Path $directory 'UI'
foreach ($name in @('TaskBarWidgets.UI.exe','TaskBarWidgets.UI.pri','App.xbf','TaskBarWidgets.RingPreview.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $uiDirectory $name) -PathType Leaf)) { throw "Missing UI publish file: $name" }
}
$report = Join-Path $directory 'ui-template-check.json'
$errorLog = Join-Path $uiDirectory 'ui-error.log'
$previousErrorBytes = if (Test-Path -LiteralPath $errorLog) { (Get-Item -LiteralPath $errorLog).Length } else { 0 }
if (Test-Path -LiteralPath $report) { Remove-Item -LiteralPath $report }
# Test mode never starts native/media hosts. Show(false) realizes templates strictly
# offscreen, with no switcher entries, Window.Activate calls, or foreground request.
$fixture = Join-Path $productRoot 'UI.Validation\settings-fixture.json'
. (Join-Path $PSScriptRoot 'shared-runtime-process.ps1')
$arguments = @('--validate-templates','--result',$report,'--fixture',$fixture)
if ($SkipPointer) { $arguments += '--skip-pointer' }
$start = New-SharedRuntimeProcess $directory 'UI/TaskBarWidgets.UI.exe' $arguments
$probe = [Diagnostics.Process]::Start($start)
# Multiple real XAML windows, four viewport passes and debounce round trips
# can take over a minute on a busy desktop. The process still has a hard cap.
if (-not $probe.WaitForExit(120000)) { Stop-Process -Id $probe.Id; throw 'UI template probe timed out; only its process was stopped.' }
# A late event from a closed window can terminate the dispatcher before it writes
# the report. Do not let a zero exit code or a subsequent COM error hide the cause.
if ((Test-Path -LiteralPath $errorLog) -and (Get-Item -LiteralPath $errorLog).Length -gt $previousErrorBytes) {
    throw "Unhandled exception in published UI probe. Inspect the new entries in $errorLog"
}
if (-not (Test-Path -LiteralPath $report)) { throw "UI template probe produced no report (exit $($probe.ExitCode))." }
$result = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
if (-not $result.success) { throw $result.error }
if ($probe.ExitCode -ne 0) { throw "UI template probe failed (exit $($probe.ExitCode))." }
$runtimePrefix = (Get-SystemDotnetRoot).TrimEnd('\') + '\'
if (-not $result.runtimeDirectory.StartsWith($runtimePrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'UI did not use the installed shared .NET runtime.' }
if ($result.winUiModule -notmatch '\\WindowsApps\\Microsoft.WindowsAppRuntime\.2_[^\\]+_x64__8wekyb3d8bbwe\\') { throw 'UI did not load WinUI from the installed x64 Windows App Runtime package.' }
if ($result.checks.Count -ne 1 -or @($result.checks | Where-Object { -not $_.loaded -or $_.width -le 0 }).Count) { throw 'The settings surface did not realize its templates.' }
if (-not $result.weatherControls.typedCitySearch -or -not $result.weatherControls.explicitSelectionAndSave -or
    -not $result.weatherControls.staleProviderResultsDiscarded -or -not $result.weatherControls.writeOnlyPassword -or
    -not $result.weatherControls.blankKeyPreserved -or -not $result.weatherControls.explicitClear -or
    -not $result.weatherControls.refreshErrorAndRecovery -or -not $result.weatherControls.initialUpdatingStatusPolled -or
    -not $result.weatherControls.globalSaveMutualExclusion -or -not $result.weatherControls.pageCancellation -or
    $result.weatherControls.realWeatherOrCredentialsTouched) { throw 'Weather settings component checks did not complete.' }
if (-not $result.offsetSettings.bothPayloadsVisible -or
    $result.offsetSettings.initialActivations -ne 1 -or $result.offsetSettings.initialBatches -ne 1 -or
    $result.offsetSettings.initialPageRenders -ne 1 -or $result.offsetSettings.initialFinalRenders -ne 0 -or
    -not $result.offsetSettings.pageControlsRetained -or -not $result.offsetSettings.pendingInputRetained -or
    $result.offsetSettings.redrawQueries -ne 0 -or
    $result.offsetSettings.samePageReopenActivations -ne 1 -or $result.offsetSettings.stormActivations -ne 1 -or
    -not $result.offsetSettings.staleEntryIgnored -or -not $result.offsetSettings.searchWithoutActivation -or
    -not $result.offsetSettings.pagingWithoutActivation -or -not $result.offsetSettings.staleRequestIgnored -or
    -not $result.offsetSettings.requestIdsMonotonic -or $result.offsetSettings.validBatchFinalRenders -ne 0) {
    throw 'Track-offset page lifecycle, request ordering or single-render checks did not complete.'
}
if (-not $result.reorderControls.sameColumn -or -not $result.reorderControls.crossColumn -or
    -not $result.reorderControls.emptyColumn -or -not $result.reorderControls.pointerGapPresentation -or
    -not $result.reorderControls.reducedMotionFallback -or -not $result.reorderControls.cancelRestoresRows -or
    -not $result.reorderControls.moduleMotion -or -not $result.reorderControls.landingCleanup -or -not $result.reorderControls.inPlaceReorder -or -not $result.reorderControls.overlayCoordinates -or
    -not $result.reorderControls.stableAnimatedTargets -or
    -not $result.reorderControls.horizontalScroll -or -not $result.reorderControls.keyboardInterrupt -or
    -not $result.reorderControls.adaptiveColumns -or -not $result.reorderControls.sourceCommit -or -not $result.reorderControls.sourceRollback -or -not $result.reorderControls.outsideReleaseCanceled -or
    -not $result.reorderControls.animationSettingsDraft -or -not $result.reorderControls.dropCommitsOnce) {
    throw 'Reorder interaction checks did not complete.'
}
if (@($result.themeControls.checks).Count -ne 4 -or
    $result.themeControls.systemThemeModified -ne $false -or
    $result.themeControls.previewUserColorsUntouched -ne $true) {
    throw 'Theme control propagation and isolation checks did not complete.'
}
foreach ($check in @('materialSpecificControls','glassAdjustmentPreview','independentGlassAdjustments',
    'glassPercentReadback','sharedGlassPercentAcrossThemes','highContrastDraftPreview',
    'highContrastMicaDisabled','reconnectRestoresDraftAndTheme','leaveResetsPreview',
    'reconnectOutsidePageDoesNotActivate','draftPreserved')) {
    if ($result.materialControls.$check -ne $true) { throw "Material settings check failed: $check" }
}
if ($result.materialControls.systemHighContrastModified -ne $false) {
    throw 'Material settings probe did not confirm system high-contrast isolation.'
}
$glass = @($result.layoutChecks | Where-Object kind -eq 'settingsGlassControls')
foreach ($width in 720,1440,1920,2560) {
    $layout = @($glass | Where-Object requestedPhysicalWidth -eq $width)
    if ($layout.Count -ne 1 -or ($layout[0].sliders -join ',') -ne 'cardGlassBlur,cardGlassStrength,cardGlassOpacity' -or
        -not (Test-Path -LiteralPath $layout[0].png -PathType Leaf)) {
        throw "Missing glass sliders or preview at $width."
    }
}
$peripheral = $result.peripheralSettings
foreach ($check in @('taskbarDemandScoped','sharedPageDemand','snapshotPolling','schemaChangesOnly','modes',
    'perDeviceVisibility','reorder','draftPreservation','globalApply','newerEditPreserved','noPollingRebuild',
    'historyCollapsed','historyActions','staleChargingHidden','multiMerge','forgetReadback','managementFailureRecovered',
    'invalidManagementReplyRecovered','preMergePollIgnored','lateManagementIgnored',
    'unknownBatteryPreserved','offlineLookupAvailable','iconPreferenceRoundTrip','disconnectCallbacksIgnored','leaveCallbacksIgnored','unsubscribedOnLeave')) {
    if ($peripheral.$check -ne $true) { throw "Peripheral settings check failed: $check" }
}
if ($peripheral.browserLaunched -ne $false -or $peripheral.realHardwareOrSettingsTouched -ne $false -or $peripheral.probeActivated -ne $false -or
    @($peripheral.layouts).Count -ne 4) { throw 'Peripheral settings isolation or theme/width coverage failed.' }
if (-not (Test-Path -LiteralPath $peripheral.historyPng -PathType Leaf)) { throw 'Missing peripheral history preview.' }
if (@($peripheral.iconPickerImages).Count -ne 2) { throw 'Missing icon picker theme coverage.' }
foreach ($image in $peripheral.iconPickerImages) {
    if (-not (Test-Path -LiteralPath $image -PathType Leaf)) { throw 'Missing device icon picker preview.' }
}
foreach ($layout in $peripheral.layouts) {
    if ($layout.rowCount -ne 3 -or $layout.rowWidth -le 0 -or $layout.modeWidth -le 0 -or
        -not (Test-Path -LiteralPath $layout.png) -or -not (Test-Path -LiteralPath $layout.devicesPng)) {
        throw 'Peripheral settings rows, mode control or screenshots were not realized.'
    }
}
foreach ($layout in @($result.layoutChecks | Where-Object { $_.kind -eq 'settingsTaskbarLayout' })) {
    if ($layout.advancedFields -lt 1 -or -not $layout.viewport.scrollbarAtRight -or
        -not $layout.titleBar.custom -or $layout.titleBar.height -lt 44 -or -not $layout.titleBar.icon -or -not $layout.titleBar.title) {
        throw 'Settings title bar, viewport or directly expanded advanced fields were not verified at every width.'
    }
}
$ringChecks = @($result.layoutChecks | Where-Object kind -eq 'statusRingDesigner')
if ($ringChecks.Count -ne 2 -or ($ringChecks | Where-Object { $_.instances -ne 2 -or $_.presets -lt 10 -or -not (Test-Path -LiteralPath $_.png) })) {
    throw 'Status ring settings, native preview or draft round trip failed.'
}
foreach ($spectrum in @($result.layoutChecks | Where-Object { $_.kind -eq 'settingsSpectrumPresets' })) {
    if ($spectrum.presetCount -ne 3) { throw 'Spectrum preset selector was not realized.' }
}
if (-not $result.weatherControls.airQualityWarning -or -not $result.weatherControls.connectionDraftPreserved) {
    throw 'Weather settings did not verify partial air-quality errors and connection draft preservation.'
}
foreach ($pointer in @($result.layoutChecks | Where-Object kind -eq 'modulePointerMessages')) {
    if (-not $pointer.available) { Write-Host "Actual pointer verification unavailable: $($pointer.reason). Desktop acceptance remains pending." }
}
$ai = $result.aiUsageSettings
foreach ($check in @('passed','unknownDistinctFromZero','errorVisible','pollingReleased','cardAvailable','squareCells','unchangedCellsPreserved',
    'servicesDefaultOff','exactServiceNames','independentServiceVisibility','allDisabledNoPolling','reenabledRecordsRetained',
    'apiDefaultOff','apiToggleFallback','balanceUnitPreserved','credentialsWriteOnly','credentialFileBounded','blankCredentialRetained','explicitCredentialClear','credentialFailureRetained','draftsSurvivePolling','draftsSurviveGlobalApply','liveInputsRetained','activeWriteNavigationGuard','activeWriteCloseGuard','activeWriteUpdateGate','writeGuardsReleased','geminiProjectFlow','utcDateAnchor','initialLoadPreservesDraft','manualRequestUnits','manualHistoryLoaded','manualPercentRoundTrip','staleResponseRejected')) {
    if ($ai.$check -ne $true) { throw "AI usage settings check failed: $check" }
}
if ($ai.providerCount -ne 4 -or $ai.apiProviderCount -ne 8 -or $ai.cells -ne 84 -or @($ai.screenshots).Count -ne 4) {
    throw 'AI usage settings provider, heatmap, or theme/width coverage failed.'
}
foreach ($layout in $ai.screenshots) {
    if ($layout.heatmapWidth -le 0 -or -not $layout.heatmapVisible -or
        -not (Test-Path -LiteralPath $layout.png) -or -not (Test-Path -LiteralPath $layout.heatmapPng)) {
        throw 'AI usage settings heatmap or screenshot was not realized.'
    }
}
if (@($ai.providerScreenshots).Count -ne 4) { throw 'AI provider screenshot coverage was incomplete.' }
foreach ($surface in $ai.providerScreenshots) {
    if (-not (Test-Path -LiteralPath $surface.png)) { throw 'AI provider screenshot was not captured.' }
}
$sync = $result.settingsAutoSync
foreach ($check in @('storageReadIsolation','cardModeRoundTrip','coalescedEdits','newerEditsPreserved','inPlaceReadback','failureRetainsDraft','closeFlushesChanges')) {
    if ($sync.$check -ne $true) { throw "Settings autosync check failed: $check" }
}
if ($sync.realSettingsTouched -ne $false) { throw 'Settings autosync probe touched real settings.' }
Write-Host "Published settings templates loaded successfully without activation. Report: $report"
