param(
    [string]$Repo = '',
    [string]$TempRoot = (Join-Path $env:TEMP 'wb-wpf-smoke'),
    [int]$AutoCloseSeconds = 2
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }
$app = Join-Path $Repo 'app\WorkbenchWpf.ps1'
$seed = Join-Path $Repo 'tests\wpf\seed.ps1'
$fixtures = Join-Path $Repo 'tests\wpf\fixtures'
$run = Join-Path $TempRoot ('run-' + [datetime]::Now.ToString('yyyyMMdd-HHmmss'))
[void][IO.Directory]::CreateDirectory($run)
$cases = @('Overview', 'Nand', 'Bake', 'Todo', 'Dppm', 'Usage', 'Links', 'UsedBlocks', 'Schedule', 'Settings', 'remote-source', 'archive', 'click', 'nand-single', 'nand-multi', 'estimate', 'recovery')
$rows = @()

function Get-SmokeSpec([string]$Case) {
    switch ($Case) {
        'archive' { return @{ Smoke = 'Todo|||archive'; Page = 'Todo' } }
        'click' { return @{ Smoke = 'Overview|||click'; Page = 'Overview' } }
        'nand-single' { return @{ Smoke = 'Nand|' + (Join-Path $fixtures 'session100000.dat') + '|' + (Join-Path $fixtures 'QA PE Single.json'); Page = 'Nand' } }
        'nand-multi' { return @{ Smoke = 'Nand|' + (Join-Path $fixtures 'multi-session100000.dat') + ';' + (Join-Path $fixtures 'multi-session120000.dat') + '|' + (Join-Path $fixtures 'QA PE Multi.json'); Page = 'Nand' } }
        'estimate' { return @{ Smoke = 'Nand|' + (Join-Path $fixtures 'estimate-session.dat') + '|' + (Join-Path $fixtures 'QA PE Estimate.json') + '|estimate'; Page = 'Nand' } }
        'recovery' { return @{ Smoke = 'Settings'; Page = 'Settings' } }
        'remote-source' { return @{ Smoke = 'Settings|||remote'; Page = 'Settings' } }
        'Dppm' { return @{ Smoke = 'Dppm|||dppm'; Page = 'Dppm' } }
        'Links' { return @{ Smoke = 'Links|||links'; Page = 'Links' } }
        'UsedBlocks' { return @{ Smoke = 'UsedBlocks|||usedblocks'; Page = 'UsedBlocks' } }
        default { return @{ Smoke = $Case; Page = $Case } }
    }
}

foreach ($case in $cases) {
    $dir = Join-Path $run $case
    [void][IO.Directory]::CreateDirectory($dir)
    $state = Join-Path $dir 'state'
    $marker = Join-Path $dir 'marker.json'
    $diag = Join-Path $dir 'diag.log'
    & powershell.exe -NoProfile -File $seed -StateDir $state | Out-Null
    if ($case -eq 'recovery') {
        Copy-Item -LiteralPath (Join-Path $state 'state.json') -Destination (Join-Path $state 'state.backup.json') -Force
        [IO.File]::WriteAllText((Join-Path $state 'state.json'), '{broken', (New-Object Text.UTF8Encoding($false)))
    }
    $spec = Get-SmokeSpec $case
    $env:PERSONAL_WORKBENCH_STATE_DIR = $state
    $env:WB_WPF_DIAG = $diag
    $env:WB_SMOKE = $spec.Smoke
    $log = Join-Path $dir 'stdout.log'
    & powershell.exe -NoProfile -STA -File $app -AutoCloseSeconds $AutoCloseSeconds -MarkerPath $marker *> $log # encoding-lint: allow (evidence log, never parsed)
    $exit = $LASTEXITCODE
    $fail = New-Object System.Collections.Generic.List[string]
    if ($exit -ne 0) { $fail.Add("退出码 $exit") }
    $m = $null
    if (-not [IO.File]::Exists($marker)) { $fail.Add('缺少 marker.json') }
    else {
        try { $m = [IO.File]::ReadAllText($marker, [Text.Encoding]::UTF8) | ConvertFrom-Json } catch { $fail.Add('marker JSON 无法解析') }
    }
    if ($m) {
        if ([string]$m.SmokeError -cne '') { $fail.Add('SmokeError 非空：' + $m.SmokeError) }
        if ([string]$m.ErrorLog -cne '') { $fail.Add('ErrorLog 非空') }
        if ([string]$m.Page -ne $spec.Page) { $fail.Add("目标页 $($m.Page) != $($spec.Page)") }
        if ($m.Pages -ne 10) { $fail.Add("Pages=$($m.Pages)") }
        if ($case -eq 'UsedBlocks') {
            $ub = $m.UsedBlocksTest
            $required = @('DllLoaded', 'LinksAdjacentSettings', 'NavPlacementOk', 'InitialStateOk', 'DataDedupOk', 'ScriptMultiSelectAndEditorOnAdd',
                'BatchDieWriteOk', 'SingleSelectionSync', 'PerScriptIsolationOk', 'MixedScopeBlankOk', 'SwitchInvalidatesPreview',
                'AsyncAnalyzeCompleted', 'PlanCountsOk', 'KpiAndTabUpdated', 'GridPopulationOk', 'ScanSkipReported', 'JobStatusUpdated',
                'ThemeZeroRebuildOk', 'AsyncExportCompleted', 'ExportedValuesOk', 'InputUntouchedAndAtomicOk', 'ExportedHighlightsAndCursorOk',
                'EditInvalidatesPlan', 'ValidationErrorHandled')
            if (-not $ub) { $fail.Add('缺少 UsedBlocksTest 结果') }
            else { foreach ($k in $required) { if (-not [bool]$ub.$k) { $fail.Add("UsedBlock 验证未通过：$k") } } }
        }
        if ($case -eq 'Links') {
            $l = $m.LinksTest
            if (-not $l -or -not $l.DllLoaded -or -not $l.NavAboveSettings -or -not $l.InitialEmpty -or -not $l.CrudAndFilterPassed -or -not $l.ThemeRefreshed) {
                $fail.Add('常用网址页面验证未通过：' + ($l | ConvertTo-Json -Compress))
            }
        }
        if ($case -eq 'Dppm') {
            foreach ($check in @('LazyLoaded', 'SampleMatches', 'SamplingIndependent', 'InvalidClears', 'DraftRetained', 'BatchMatches', 'InvalidTableConfidence', 'Virtualized')) {
                if (-not $m.DppmTest.$check) { $fail.Add("DPPM 验证未通过：$check") }
            }
        }
        if ($case -eq 'archive') {
            $a = $m.ArchiveTest
            if ($a.InitialRows -ne 2 -or $a.AfterDoneRows -ne 2 -or $a.ArchivedAfterDone -ne 0 -or $a.AfterArchiveRows -ne 0 -or $a.ArchiveRows -ne 2 -or $a.AfterRestoreRows -ne 1 -or $a.FinalNormalRows -ne 1 -or $a.ArchivedCount -ne 1) { $fail.Add('归档计数与预期不符：' + ($a | ConvertTo-Json -Compress)) }
        }
        if ($case -eq 'click') {
            if (-not $m.ClickDone) { $fail.Add('ClickDone 不是 true') }
            if ($m.OvActiveRows -ge 10) { $fail.Add("点击完成后活跃行 OvActiveRows=$($m.OvActiveRows) 未减少") }
            if ($m.OvRows -lt 10 -or -not $m.OvClickedRowRetained) { $fail.Add("点击完成后已完成行未灰显沉底保留：OvRows=$($m.OvRows) Retained=$($m.OvClickedRowRetained)") }
            if (-not $m.OvUndoVisible) { $fail.Add('点击完成后 OvUndoBar 未显示') }
        }
        if ($case -eq 'nand-single') {
            if ($m.NandResultCount -ne 1 -or (@($m.NandResultDies) -join ',') -ne '85') { $fail.Add('单日志结果不符') }
            if ((@($m.NandItems) -join ' ') -notmatch '12-03 10:15:30') { $fail.Add('单日志 ETA 不符') }
        }
        if ($case -eq 'nand-multi') {
            if ($m.NandResultCount -ne 2 -or (@($m.NandResultDies) -join ',') -ne '85,12') { $fail.Add('多日志结果不符') }
            if ($m.NandRows -ne 8) { $fail.Add("多日志阶段行 $($m.NandRows) != 8") }
            if ((@($m.NandItems) -join ' ') -notmatch '12-03 10:22:44' -or (@($m.NandItems) -join ' ') -notmatch '12-03 12:44:44') { $fail.Add('多日志 ETA 不符') }
        }
        if ($case -eq 'estimate') {
            if (-not $m.EstimateTest -or $m.EstimateTest.Status -ne 'UserEstimate' -or $m.EstimateTest.Remaining -ne 420) { $fail.Add('手填预计时长未生效：' + ($m.EstimateTest | ConvertTo-Json -Compress)) }
        }
        if ($case -eq 'remote-source') {
            $r = $m.RemoteSourceTest
            if (-not $r -or $r.SourceCount -ne 1 -or $r.SourceName -ne '隔离测试机' -or $r.SourceUnc -ne '\\test-host\NandLogs' -or $r.SyncMinutes -ne 5 -or $r.GridRows -ne 1) { $fail.Add('远程来源设置页回归失败：' + ($r | ConvertTo-Json -Compress)) }
            if ($r.RootCount -ne 2 -or $r.RootGridRows -ne 2 -or -not $r.RootAddVisible) { $fail.Add('多日志目录添加回归失败：' + ($r | ConvertTo-Json -Compress)) }
            if ((@($r.TestComputerColumnCounts) -join ',') -ne '1' -or (@($r.TestComputers) -join ',') -ne 'test-host,10.0.0.20,本机') { $fail.Add('测试电脑列回归失败：' + ($r | ConvertTo-Json -Compress)) }
            if (-not $r.MissingDriveSettingsOk -or (@($r.MissingDriveTestComputers) -join ',') -ne 'test-host,10.0.0.20,本机') { $fail.Add('不存在盘符日志目录容错回归失败：' + ($r | ConvertTo-Json -Compress)) }
            if (-not $r.CredButtonVisible -or -not $r.UserPersisted -or -not $r.PasswordCleared -or $r.PasswordLeaked -or
                -not $r.CredentialPasswordCaptured -or -not $r.PasswordClearedAfterSuccessfulWrite -or -not $r.WriteThenShareFailureDistinct -or -not $r.EmptyPasswordReusesSaved -or
                -not $r.ExplicitEmptyPasswordWrites -or -not $r.EmptyUserUsesCurrentIdentity -or
                -not $r.WriteFailureStopsAndKeepsInput -or -not $r.SaveFailureStopsAndKeepsInput) {
                $fail.Add('凭据操作顺序、失败语义或字段持久化回归失败：' + ($r | ConvertTo-Json -Compress))
            }
        }
        if ($case -eq 'recovery') {
            if ($m.RecoveryNotice -ne 'Recovered' -or [string]$m.Strip -notmatch '备份') { $fail.Add('顶部或持久恢复状态未提示备份恢复：' + $m.Strip) }
            if ([string]$m.SettingsRecovery -notmatch '已从备份恢复' -or [string]$m.SettingsRecovery -match '新建空状态') { $fail.Add('设置页恢复状态错误：' + $m.SettingsRecovery) }
        }
    }
    $rows += [pscustomobject]@{ Case = $case; ExitCode = $exit; Passed = ($fail.Count -eq 0); Failures = @($fail.ToArray()); Marker = $m; Directory = $dir }
}
$resultsPath = Join-Path $run 'results.json'
[IO.File]::WriteAllText($resultsPath, (ConvertTo-Json -InputObject $rows -Depth 8), (New-Object Text.UTF8Encoding($false)))
"WPF smoke evidence: $run"
$rows | ForEach-Object { [pscustomobject]@{ Case = $_.Case; Exit = $_.ExitCode; Passed = $_.Passed; Failures = ($_.Failures -join '；'); Page = $_.Marker.Page; Form = $_.Marker.Form; Theme = $_.Marker.Theme } } | Format-Table -AutoSize
$failed = @($rows | Where-Object { -not $_.Passed }).Count
"FAILED=$failed"
if ($failed -gt 0) { exit 1 }
