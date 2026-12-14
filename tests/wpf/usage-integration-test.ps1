param([string]$Repo = (Join-Path $PSScriptRoot '..\..'))

$ErrorActionPreference = 'Stop'
$repoPath = [IO.Path]::GetFullPath($Repo)
$run = Join-Path ([IO.Path]::GetTempPath()) ('wb-usage-integration-' + [guid]::NewGuid().ToString('N'))
$state = Join-Path $run 'state'
$shots = Join-Path $run 'screenshots'
$marker = Join-Path $run 'marker.json'
$diag = Join-Path $run 'diag.log'
$claudeConfig = Join-Path $run 'claude-config'
$projectRoot = Join-Path $claudeConfig 'projects\fixture-project'
[void][IO.Directory]::CreateDirectory($projectRoot)
$fixturePath = Join-Path $projectRoot 'usage-fixture.jsonl'
$fixture = [ordered]@{
    type = 'assistant'; sessionId = 'integration-session'; timestamp = [datetimeoffset]::Now.ToString('o')
    message = [ordered]@{ id = 'integration-first-visit'; model = 'fixture-claude-model'; stop_reason = 'end_turn'; usage = [ordered]@{ input_tokens = 17; output_tokens = 9; cache_creation_input_tokens = 2; cache_read_input_tokens = 3 } }
}
[IO.File]::WriteAllText($fixturePath, (ConvertTo-Json -InputObject $fixture -Compress -Depth 8) + "`n", (New-Object Text.UTF8Encoding($false)))
[void][IO.Directory]::CreateDirectory($state)
$names = @('PERSONAL_WORKBENCH_STATE_DIR','CLAUDE_CONFIG_DIR','WB_DISABLE_TRAY','WB_SMOKE','WB_WPF_DIAG','WB_TODO_TEST','WB_PROP1_TEST','WB_NAND_MULTI_TEST','WB_USAGE_TEST_RESYNC','WB_USAGE_TEST_CALIBRATION','WB_USAGE_TEST_MODAL_THEME','WB_USAGE_TEST_HEATMAP')
$prior = @{}
foreach ($name in $names) { $prior[$name] = [Environment]::GetEnvironmentVariable($name) }
try {
    $env:PERSONAL_WORKBENCH_STATE_DIR = $state
    $env:CLAUDE_CONFIG_DIR = $claudeConfig
    $env:WB_DISABLE_TRAY = '1'
    $env:WB_SMOKE = $null
    $env:WB_WPF_DIAG = $diag
    $env:WB_TODO_TEST = $null
    $env:WB_PROP1_TEST = $null
    $env:WB_NAND_MULTI_TEST = $null
    $env:WB_USAGE_TEST_RESYNC = '1'
    $env:WB_USAGE_TEST_CALIBRATION = '1'
    $env:WB_USAGE_TEST_MODAL_THEME = '1'
    $env:WB_USAGE_TEST_HEATMAP = '1'

    # Seed the same database as the app, without connecting to a real browser.
    & {
        . (Join-Path $repoPath 'app/UsageStore.ps1')
        . (Join-Path $repoPath 'app/UsageTraeStore.ps1')
        $now = [datetimeoffset]::UtcNow.ToOffset([timespan]::FromHours(8))
        $rows = @(foreach ($daysAgo in 1,8) {
            @{ TimestampUtc=$now.AddDays(-$daysAgo).UtcDateTime.ToString('o'); Model='fixture-trae'; Source='基础用量'
               TotalTokens=120; InputTokens=100; OutputTokens=20; CacheReadTokens=70; RequestCount=3 }
        })
        $report = @{date=$now.ToString('yyyy-MM-dd'); exportedUtc=$now.UtcDateTime.ToString('o'); rows=$rows}
        Save-WbTraeReport (Join-Path $state 'usage/usage.db') $report @{Used=1.25;Total=50;ResetDate='fixture'}
    }
    $app = Join-Path $repoPath 'app\WorkbenchWpf.ps1'
    $output = & powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File $app `
        -ScreenshotDir $shots -ScreenshotSize '1020x740,1320x860' `
        -ScreenshotThemes 'Light,Dark' -ScreenshotPages 'Overview,Bake,Usage,Settings,Dppm' -MarkerPath $marker 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Integrated WPF process failed with exit code $LASTEXITCODE. $($output -join ' ')" }
    if (-not [IO.File]::Exists($marker)) { throw 'Integrated WPF process did not write its close marker.' }
    $markerData = [IO.File]::ReadAllText($marker,[Text.Encoding]::UTF8) | ConvertFrom-Json
    if ($markerData.SmokeError) { throw "Integrated WPF marker reported an error: $($markerData.SmokeError)" }
    $usageTestPath = Join-Path $shots 'usage-test-result.json'
    if (-not [IO.File]::Exists($usageTestPath)) { throw 'Usage test result was not written by isolated TestSupport.' }
    $usageTest = [IO.File]::ReadAllText($usageTestPath,[Text.Encoding]::UTF8) | ConvertFrom-Json
    if ($usageTest.LastRowsImported -ne 0 -or $usageTest.LastScanStatus -notmatch '扫描完成.*新增/更新 0 条' -or -not $usageTest.LastScanSuccessUtc) {
        throw "Simulated no-delta refresh did not complete successfully: $($usageTest.LastScanStatus)"
    }
    if ($usageTest.TimerEnabled -or $usageTest.ActiveJob -or $usageTest.QueuedJobs -ne 0) {
        throw "Usage dispatcher was not idle after work completed: timer=$($usageTest.TimerEnabled), active=$($usageTest.ActiveJob), queued=$($usageTest.QueuedJobs)."
    }
    if (-not $usageTest.HeatmapTest) { throw 'Heatmap database and day-selection fixture did not run.' }
    if (-not $usageTest.DialogThemeTest) { throw 'Dark settings/calibration modal contrast fixture did not run.' }
    if (-not $usageTest.ManualDecimalValidation -or @($usageTest.DialogContrastRatios).Count -lt 9 -or @($usageTest.DialogContrastRatios | Where-Object { $_.Ratio -lt 4.5 }).Count -gt 0) {
        throw 'Dark modal contrast or invariant decimal validation did not meet its assertions.'
    }
    $manifestPath = Join-Path $shots 'capture-manifest.json'
    $manifest = [IO.File]::ReadAllText($manifestPath,[Text.Encoding]::UTF8) | ConvertFrom-Json
    $usageItems = @($manifest.Items | Where-Object { $_.Page -eq 'Usage' })
    if ($usageItems.Count -ne 4) { throw "Expected four usage page captures (two themes × two sizes); found $($usageItems.Count)." }
    foreach ($item in $usageItems) {
        $file = Join-Path $shots ([string]$item.File)
        if (-not [IO.File]::Exists($file) -or (Get-Item -LiteralPath $file).Length -lt 5000) { throw "Missing or empty usage screenshot: $file" }
    }
    $usageDb = Join-Path $state 'usage\usage.db'
    if (-not [IO.File]::Exists($usageDb)) { throw 'Usage page did not initialize its isolated local cache.' }
    . (Join-Path $repoPath 'app\UsageStore.ps1')
    $usageView = Get-WbUsageView -DbPath $usageDb -Range today -Search 'integration-first-visit'
    if ($usageView.Summary.RequestCount -ne 1 -or $usageView.Rows.Count -ne 1 -or $usageView.Rows[0].Id -ne 'integration-first-visit') {
        throw 'First usage page visit did not import the synthetic Claude request into the isolated DB.'
    }
    $snapshot = Get-WbUsageTraeSnapshot -DbPath $usageDb
    if ($snapshot.Source -ne 'manual' -or $snapshot.Unit -ne 'fixture units' -or [double]$snapshot.Total -ne 25 -or [double]$snapshot.Used -ne 7) {
        throw 'Calibration dialog did not write the expected manual quota snapshot to the isolated DB.'
    }
    Write-Output 'Integrated WPF usage checks passed: first-visit import, no-delta refresh, heatmap and date filtering, calibration persistence/validation, dark modal contrast, isolated DB, both themes, two widths, overview/settings/DPPM routing.'
    Write-Output "Evidence: $run"
} finally {
    foreach ($name in $prior.Keys) { [Environment]::SetEnvironmentVariable($name,$prior[$name]) }
}
