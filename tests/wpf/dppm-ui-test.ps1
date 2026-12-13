param(
    [string]$Repo = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)),
    [string]$TempRoot = (Join-Path $env:TEMP 'wb-dppm-ui')
)
$ErrorActionPreference = 'Stop'
$run = Join-Path $TempRoot ([guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($run)
$state = Join-Path $run 'state'
$markerPath = Join-Path $run 'marker.json'
$app = Join-Path $Repo 'app\WorkbenchWpf.ps1'
$environment = @{}
foreach ($name in 'PERSONAL_WORKBENCH_STATE_DIR', 'WB_SMOKE', 'WB_WPF_DIAG') {
    $environment[$name] = [Environment]::GetEnvironmentVariable($name)
}
try {
    $env:PERSONAL_WORKBENCH_STATE_DIR = $state
    $env:WB_SMOKE = 'Dppm|||dppm-ui'
    $env:WB_WPF_DIAG = Join-Path $run 'diag.log'
    & powershell.exe -NoProfile -File (Join-Path $PSScriptRoot 'seed.ps1') -StateDir $state | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Seed failed: $LASTEXITCODE" }
    & powershell.exe -NoProfile -STA -File $app -AutoCloseSeconds 1 -MarkerPath $markerPath
    if ($LASTEXITCODE -ne 0) { throw "WPF process failed: $LASTEXITCODE" }
    $marker = [IO.File]::ReadAllText($markerPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    if ($marker.Pages -ne 6 -or $marker.Page -ne 'Dppm' -or $marker.SmokeError -or $marker.ErrorLog) {
        throw "Unexpected WPF marker: $($marker.SmokeError) $($marker.ErrorLog)"
    }
    $checks = @(
        'LazyLoaded', 'SampleMatches', 'SamplingIndependent', 'InvalidClears', 'DraftRetained', 'AddToBatchValidation', 'AddToBatchSnapshots', 'BatchMatches', 'InvalidTableConfidence', 'Virtualized',
        'ConfidencePresets', 'PresetHighlight', 'ZeroDefectPrompt', 'SamplingErrorOnce', 'VerdictPillState', 'DualCardLayout', 'KpiStripAligned',
        'MinimumWindowBatchGridReachable', 'MinimumWindowRowActionsReachable', 'MinimumWindowSummaryReadable',
        'FileStatusRow', 'SummaryStructured', 'RowVerdictBadge', 'RecordCountBadge', 'SelectAllBinding', 'F2EntersEdit', 'F2IgnoresReadOnly',
        'CanceledSavePreserved', 'NewSave', 'BoundSave', 'FailedSavePreserved', 'DiscardCanceled', 'CanceledOpenPreserved', 'BadOpenPreserved',
        'OwnedOpen', 'ExternalOpenUnbound', 'ExternalNotOverwritten', 'ImportSaveAs', 'RemoveCheckedOnly', 'ChooseFilePending', 'DeleteUpdatesSummary', 'WorkbenchStateUntouched'
    )
    $failed = @($checks | Where-Object { -not $marker.DppmTest.$_ })
    if ($failed.Count) {
        foreach ($name in $failed) {
            $detail = $marker.DppmDetail
            if ($detail) { "DETAIL $name : " + ($detail | ConvertTo-Json -Depth 4 -Compress) }
        }
        throw ('Failed DPPM UI checks: ' + ($failed -join ', '))
    }
    "DPPM WPF checks passed: $($checks.Count)"
} finally {
    foreach ($name in $environment.Keys) { [Environment]::SetEnvironmentVariable($name, $environment[$name]) }
    "Evidence: $run"
}
