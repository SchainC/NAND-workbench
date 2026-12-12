# prop1-ux-test.ps1：Proposal 1 (Option A) 总览/待办完成与归档交互端到端验证。
# 用法：powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\wpf\prop1-ux-test.ps1
param(
    [string]$Repo = '',
    [string]$TempRoot = (Join-Path $env:TEMP 'wb-wpf-prop1'),
    [int]$AutoCloseSeconds = 5
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }
. (Join-Path $Repo 'app\TaskStore.ps1')

$app = Join-Path $Repo 'app\WorkbenchWpf.ps1'
$run = Join-Path $TempRoot ('run-' + [datetime]::Now.ToString('yyyyMMdd-HHmmss'))
[void][IO.Directory]::CreateDirectory($run)
$state = Join-Path $run 'state'
$marker = Join-Path $run 'marker.json'
$propOut = Join-Path $state 'prop1-ux.json'
$diag = Join-Path $run 'diag.log'
$log = Join-Path $run 'stdout.log'

# ---------- 1. 合成确定性状态 ----------
$now = [datetimeoffset]::Now
$w = Get-WbWeekRange $now
$todayLater = $(if ($now.LocalDateTime.Hour -lt 23 -or $now.LocalDateTime.Minute -lt 50) { [datetimeoffset]$now.LocalDateTime.Date.AddHours(23).AddMinutes(55) } else { $now.AddMinutes(5) })
$weekDue = $(if ($now.AddDays(1) -lt $w.End) { $now.AddDays(1) } else { $todayLater.AddMinutes(-10) })

$stateObj = New-WbState
$stateObj.settings.logRoot = $null
$yestTask = New-WbTask -Title 'P1 昨日已完成' -Due $now.AddDays(-1) -Status 'Done' -Priority 2 -Now $now.AddDays(-1)
$bake = @{ sample = 'P1 样品'; tempC = 125; condition = '40°C，1 年'; minutes = 193; putIn = $now.AddHours(-1).ToString('o'); label = 'P1' }

$stateObj.tasks = @(
    (New-WbTask -Title 'P1 逾期任务' -Due $now.AddHours(-2) -Status 'NotStarted' -Priority 3 -Now $now),
    (New-WbTask -Title 'P1 今日待办' -Due $todayLater -Status 'NotStarted' -Priority 4 -Now $now),
    (New-WbTask -Title 'P1 今日保留完成' -Due $todayLater.AddMinutes(-2) -Status 'NotStarted' -Priority 2 -Now $now),
    (New-WbTask -Title 'P1 本周待办' -Due $weekDue -Status 'NotStarted' -Priority 2 -Now $now),
    (New-WbTask -Title 'P1 自动归档项' -Due $todayLater.AddMinutes(-4) -Status 'NotStarted' -Priority 5 -Now $now),
    (New-WbTask -Title 'P1 测试 Bake' -Due $todayLater.AddMinutes(-6) -Kind 'Bake' -Status 'NotStarted' -Priority 1 -Bake $bake -Now $now),
    $yestTask
)
[void][IO.Directory]::CreateDirectory($state)
[IO.File]::WriteAllText((Join-Path $state 'state.json'), (ConvertTo-Json -InputObject $stateObj -Depth 12), (New-Object Text.UTF8Encoding($false)))

# ---------- 2. 启动应用并运行 Proposal 1 UX 验证 ----------
$env:PERSONAL_WORKBENCH_STATE_DIR = $state
$env:WB_WPF_DIAG = $diag
$env:WB_PROP1_TEST = '1'
Remove-Item Env:WB_SMOKE -ErrorAction SilentlyContinue
Remove-Item Env:WB_TODO_TEST -ErrorAction SilentlyContinue
& powershell.exe -NoProfile -STA -File $app -AutoCloseSeconds $AutoCloseSeconds -MarkerPath $marker *> $log # encoding-lint: allow (evidence log, never parsed)
$exit = $LASTEXITCODE
Remove-Item Env:WB_PROP1_TEST -ErrorAction SilentlyContinue

# ---------- 3. 汇总断言 ----------
$fail = New-Object System.Collections.Generic.List[string]
if ($exit -ne 0) { $fail.Add("应用退出码 $exit") }

$markerObj = $null
if (-not [IO.File]::Exists($marker)) { $fail.Add('缺少 marker.json') }
else { try { $markerObj = [IO.File]::ReadAllText($marker, [Text.Encoding]::UTF8) | ConvertFrom-Json } catch { $fail.Add('marker JSON 无法解析') } }
if ($markerObj) {
    if ([string]$markerObj.SmokeError -cne '') { $fail.Add('SmokeError 非空：' + $markerObj.SmokeError) }
    if ([string]$markerObj.ErrorLog -cne '') { $fail.Add('marker ErrorLog 非空') }
}

$result = $null
if (-not [IO.File]::Exists($propOut)) { $fail.Add('缺少应用内验证结果 prop1-ux.json') }
else { try { $result = [IO.File]::ReadAllText($propOut, [Text.Encoding]::UTF8) | ConvertFrom-Json } catch { $fail.Add('应用内验证结果无法解析') } }
if ($result) {
    $checks = @($result.Checks)
    if ($checks.Count -eq 0) { $fail.Add('应用内没有产生任何断言') }
    foreach ($c in $checks) { if (-not $c.Pass) { $fail.Add('应用内断言失败：' + $c.Name + '（' + $c.Detail + '）') } }
}

# 状态文件持久化断言
$persisted = [IO.File]::ReadAllText((Join-Path $state 'state.json'), [Text.Encoding]::UTF8) | ConvertFrom-Json
function Get-Persist([string]$Title) { return @($persisted.tasks | Where-Object { $_.title -eq $Title })[0] }
$pToday = Get-Persist 'P1 今日待办'
$pAuto = Get-Persist 'P1 自动归档项'
if (-not $pToday -or -not $pToday.done -or -not $pToday.archived) { $fail.Add('持久化：P1 今日待办 应为已完成且已归档') }
if (-not $pAuto -or $pAuto.done -or $pAuto.archived -or $pAuto.status -ne 'NotStarted') { $fail.Add('持久化：P1 自动归档项 撤销后应为未开始且未归档') }
if (-not [bool]$persisted.settings.autoArchiveOnDone) { $fail.Add('持久化：settings.autoArchiveOnDone 应已保存为 true') }

# error.log 必须为空
$errPath = Join-Path $state 'error.log'
if ([IO.File]::Exists($errPath) -and ([IO.File]::ReadAllText($errPath, [Text.Encoding]::UTF8)).Trim() -ne '') {
    $fail.Add('error.log 非空：' + [IO.File]::ReadAllText($errPath, [Text.Encoding]::UTF8))
}

# ---------- 4. 输出 ----------
[IO.File]::WriteAllText((Join-Path $run 'summary.json'), (ConvertTo-Json -InputObject @{ Run = $run; Failed = $fail.Count; Failures = @($fail.ToArray()) } -Depth 5), (New-Object Text.UTF8Encoding($false)))
"Prop1 UX evidence: $run"
if ($result) { @($result.Checks) | ForEach-Object { [pscustomobject]@{ Check = $_.Name; Pass = $_.Pass; Detail = $_.Detail } } | Format-Table -AutoSize }
$failed = $fail.Count
if ($failed -gt 0) { $fail | ForEach-Object { " - $_" } }
"FAILED=$failed"
if ($failed -gt 0) { exit 1 } else { exit 0 }
