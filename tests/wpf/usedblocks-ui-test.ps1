# usedblocks-ui-test.ps1：在隔离的真实 WPF 窗口进程中验证 Block 清单页面接入、多脚本 Die 编辑、后台解析预览、主题零重建与导出。
param(
    [string]$Repo = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)),
    [string]$TempRoot = (Join-Path $env:TEMP 'wb-usedblocks-ui')
)
$ErrorActionPreference = 'Stop'
$run = Join-Path $TempRoot ([guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($run)
$state = Join-Path $run 'state'
$markerPath = Join-Path $run 'marker.json'
$app = Join-Path $Repo 'app\WorkbenchWpf.ps1'
$environment = @{}
foreach ($name in @('PERSONAL_WORKBENCH_STATE_DIR', 'WB_SMOKE', 'WB_WPF_DIAG', 'WB_DISABLE_IDLE_PRELOAD', 'WB_DISABLE_TRAY')) {
    $environment[$name] = [Environment]::GetEnvironmentVariable($name)
}
try {
    $env:PERSONAL_WORKBENCH_STATE_DIR = $state
    $env:WB_SMOKE = 'UsedBlocks|||usedblocks'
    $env:WB_WPF_DIAG = Join-Path $run 'diag.log'
    $env:WB_DISABLE_IDLE_PRELOAD = '1'
    $env:WB_DISABLE_TRAY = '1'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'seed.ps1') -StateDir $state | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Seed failed: $LASTEXITCODE" }
    & powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File $app -AutoCloseSeconds 1 -MarkerPath $markerPath
    if ($LASTEXITCODE -ne 0) { throw "WPF process failed: $LASTEXITCODE" }
    $marker = [IO.File]::ReadAllText($markerPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    if ($marker.Pages -ne 10 -or $marker.Page -ne 'UsedBlocks' -or $marker.SmokeError -or $marker.ErrorLog) {
        throw "Unexpected WPF marker: $($marker.SmokeError) $($marker.ErrorLog)"
    }
    $required = @(
        'DllLoaded', 'LinksAdjacentSettings', 'NavPlacementOk', 'InitialStateOk', 'DropFilterOk', 'InvalidDropPreservesPlan', 'DataDedupOk', 'CancelExportOk', 'ScriptMultiSelectAndEditorOnAdd',
        'BatchDieWriteOk', 'SingleSelectionSync', 'PerScriptIsolationOk', 'MixedScopeBlankOk', 'SwitchInvalidatesPreview',
        'AsyncAnalyzeCompleted', 'PlanCountsOk', 'KpiAndTabUpdated', 'GridPopulationOk', 'DetailSelectionOk', 'ScanSkipReported', 'JobStatusUpdated',
        'ThemeZeroRebuildOk', 'AsyncExportCompleted', 'ExportedValuesOk', 'InputUntouchedAndAtomicOk', 'ExportedHighlightsAndCursorOk',
        'EditInvalidatesPlan', 'ValidationErrorHandled'
    )
    $failed = @($required | Where-Object { -not [bool]$marker.UsedBlocksTest.$_ })
    if ($failed.Count) {
        throw ('Failed UsedBlock UI checks: ' + ($failed -join ', '))
    }
    "UsedBlock WPF checks passed: $($required.Count)"
} finally {
    foreach ($name in $environment.Keys) { [Environment]::SetEnvironmentVariable($name, $environment[$name]) }
    "Evidence: $run"
}
