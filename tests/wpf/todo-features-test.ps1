# todo-features-test.ps1：待办新功能端到端验证（多选批量、三态状态、星级/标签、筛选与排序）。
# 在隔离的临时状态目录里启动 WorkbenchWpf.ps1，用 WB_TODO_TEST 在应用进程内驱动已接线的事件处理器。
param(
    [string]$Repo = '',
    [string]$TempRoot = (Join-Path $env:TEMP 'wb-wpf-todo'),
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
$todoOut = Join-Path $state 'todo-features.json'
$diag = Join-Path $run 'diag.log'
$log = Join-Path $run 'stdout.log'

# ---------- 1. 合成确定性状态 ----------
$now = [datetimeoffset]::Now
$stateObj = New-WbState
$stateObj.settings.logRoot = $null
$binding = @{
    die = '85'; script = ''; planPath = ''; planHash = 'x'; segments = @()
    eta = $now.AddMinutes(30).ToString('o'); lastEventTime = $now.AddMinutes(-5).ToString('o')
    pending = $null; pendingSession = $null
}
$bake = @{ sample = 'FT 样品'; tempC = 125; condition = '40°C，1 年'; minutes = 193; putIn = $now.AddHours(-1).ToString('o'); label = 'FT' }
$stateObj.tasks = @(
    (New-WbTask -Title 'FT 未开始 三星' -Due $now.AddHours(1) -Status 'NotStarted' -Priority 3 -Tags @('机台', '重要') -Now $now),
    (New-WbTask -Title 'FT 进行中 五星' -Due $now.AddHours(2) -Status 'InProgress' -Priority 5 -Tags @('客户') -Now $now),
    (New-WbTask -Title 'FT 已完成 一星' -Due $now.AddHours(-1) -Status 'Done' -Priority 1 -Tags @('实验') -Now $now),
    (New-WbTask -Title 'FT 已完成 五星' -Due $now.AddHours(3) -Status 'Done' -Priority 5 -Tags @('机台') -Now $now),
    (New-WbTask -Title 'FT NAND 测试' -Due $now.AddMinutes(30) -Kind 'NandEta' -Status 'NotStarted' -Priority 4 -Tags @('机台', '客户') -Binding $binding -Now $now),
    (New-WbTask -Title 'FT Bake 取样' -Due $now.AddHours(2) -Kind 'Bake' -Status 'NotStarted' -Priority 2 -Tags @('实验') -Bake $bake -Now $now)
)
[void][IO.Directory]::CreateDirectory($state)
[IO.File]::WriteAllText((Join-Path $state 'state.json'), (ConvertTo-Json -InputObject $stateObj -Depth 12), (New-Object Text.UTF8Encoding($false)))

# ---------- 2. 启动应用并运行应用内验证 ----------
$env:PERSONAL_WORKBENCH_STATE_DIR = $state
$env:WB_WPF_DIAG = $diag
$env:WB_TODO_TEST = '1'
Remove-Item Env:WB_SMOKE -ErrorAction SilentlyContinue
& powershell.exe -NoProfile -STA -File $app -AutoCloseSeconds $AutoCloseSeconds -MarkerPath $marker *> $log # encoding-lint: allow (evidence log, never parsed)
$exit = $LASTEXITCODE

# ---------- 3. 汇总断言 ----------
$fail = New-Object System.Collections.Generic.List[string]
if ($exit -ne 0) { $fail.Add("应用退出码 $exit") }

$markerObj = $null
if (-not [IO.File]::Exists($marker)) { $fail.Add('缺少 marker.json') }
else { try { $markerObj = [IO.File]::ReadAllText($marker, [Text.Encoding]::UTF8) | ConvertFrom-Json } catch { $fail.Add('marker JSON 无法解析') } }
if ($markerObj) {
    if ([string]$markerObj.SmokeError -cne '') { $fail.Add('SmokeError 非空：' + $markerObj.SmokeError) }
    if ([string]$markerObj.ErrorLog -cne '') { $fail.Add('marker ErrorLog 非空') }
    if ([string]$markerObj.Page -ne 'Todo') { $fail.Add("末页 $($markerObj.Page) != Todo") }
}

$result = $null
if (-not [IO.File]::Exists($todoOut)) { $fail.Add('缺少应用内验证结果 todo-features.json') }
else {
    try { $result = [IO.File]::ReadAllText($todoOut, [Text.Encoding]::UTF8) | ConvertFrom-Json } catch { $fail.Add('应用内验证结果无法解析') }
}
if ($result) {
    $checks = @($result.Checks)
    if ($checks.Count -eq 0) { $fail.Add('应用内没有产生任何断言') }
    foreach ($c in $checks) { if (-not $c.Pass) { $fail.Add('应用内断言失败：' + $c.Name + '（' + $c.Detail + '）') } }
}

# 状态文件持久化断言
$persisted = [IO.File]::ReadAllText((Join-Path $state 'state.json'), [Text.Encoding]::UTF8) | ConvertFrom-Json
function Get-Persist([string]$Title) { return @($persisted.tasks | Where-Object { $_.title -eq $Title })[0] }
$fp1 = Get-Persist 'FT 未开始 三星'
$fp2 = Get-Persist 'FT 进行中 五星'
$fp3 = Get-Persist 'FT 已完成 一星'
$fp4 = Get-Persist 'FT 已完成 五星'
$fnew = Get-Persist 'FT 新建 五星 标签'
if (-not $fp1 -or $fp1.status -ne 'Done') { $fail.Add('持久化：FT 未开始 三星 最终状态不是 Done') }
if (-not $fp2 -or $fp2.status -ne 'InProgress') { $fail.Add('持久化：FT 进行中 五星 状态不是 InProgress') }
if (-not $fp3 -or $fp3.archived -ne $false -or -not $fp3.done) { $fail.Add('持久化：FT 已完成 一星 归档状态不正确') }
if (-not $fp4 -or $fp4.archived -ne $false -or -not $fp4.done) { $fail.Add('持久化：FT 已完成 五星 归档状态不正确') }
if (-not $fnew -or [int]$fnew.priority -ne 2 -or $fnew.status -ne 'NotStarted') { $fail.Add('持久化：编辑后任务星级/状态不正确') }
elseif (((ConvertTo-WbTagList $fnew.tags) -join '|') -ne '客户') { $fail.Add('持久化：编辑后任务标签不正确：' + ((ConvertTo-WbTagList $fnew.tags) -join '|')) }
if ($null -ne (Get-Persist 'FT 右键删除待办')) { $fail.Add('持久化：FT 右键删除待办 应已从状态文件移除') }
if ($null -ne (Get-Persist 'FT 右键删除总览')) { $fail.Add('持久化：FT 右键删除总览 应已从状态文件移除') }

# error.log 必须为空
$errPath = Join-Path $state 'error.log'
if ([IO.File]::Exists($errPath) -and ([IO.File]::ReadAllText($errPath, [Text.Encoding]::UTF8)).Trim() -ne '') {
    $fail.Add('error.log 非空：' + [IO.File]::ReadAllText($errPath, [Text.Encoding]::UTF8))
}

# ---------- 4. 输出 ----------
[IO.File]::WriteAllText((Join-Path $run 'summary.json'), (ConvertTo-Json -InputObject @{ Run = $run; Failed = $fail.Count; Failures = @($fail.ToArray()) } -Depth 5), (New-Object Text.UTF8Encoding($false)))
"Todo features evidence: $run"
if ($result) { @($result.Checks) | ForEach-Object { [pscustomobject]@{ Check = $_.Name; Pass = $_.Pass; Detail = $_.Detail } } | Format-Table -AutoSize }
$failed = $fail.Count
if ($failed -gt 0) { $fail | ForEach-Object { " - $_" } }
"FAILED=$failed"
if ($failed -gt 0) { exit 1 } else { exit 0 }
