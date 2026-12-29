# task-model-test.ps1：TaskStore 数据层（状态/星级/标签/排序）独立单元测试。
# 用法：powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\wpf\task-model-test.ps1
param([string]$Repo = '')

$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }
. (Join-Path $Repo 'app\TaskStore.ps1')

$script:Pass = 0
$script:Fail = 0
$script:Failures = New-Object System.Collections.Generic.List[string]

function Assert-True($Cond, [string]$Name) {
    if ($Cond) { $script:Pass++ }
    else { $script:Fail++; $script:Failures.Add("$Name：期望为真") }
}

function Assert-Eq($Expected, $Actual, [string]$Name) {
    if ("$Expected" -ceq "$Actual") { $script:Pass++ }
    else { $script:Fail++; $script:Failures.Add("$Name：期望 [$Expected] 实际 [$Actual]") }
}

function Assert-Seq($Expected, $Actual, [string]$Name) {
    $e = (@($Expected) -join '|')
    $a = (@($Actual) -join '|')
    if ($e -ceq $a) { $script:Pass++ }
    else { $script:Fail++; $script:Failures.Add("$Name：期望 [$e] 实际 [$a]") }
}

$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ('wb-task-model-' + [guid]::NewGuid().ToString('N'))
[void][System.IO.Directory]::CreateDirectory($tmp)

try {
    $nested = ConvertTo-WbHashtable ('{"one":[{"s":"中文","b":false,"n":0,"nil":null}],"empty":[],"matrix":[[1,2],[3]]}' | ConvertFrom-Json)
    Assert-True ($nested.one -is [array] -and $nested.one.Count -eq 1 -and $nested.one[0] -is [hashtable] -and $nested.one[0].s -ceq '中文') '单元素对象数组保留类型及中文'
    Assert-True ($nested.one[0].b -is [bool] -and !$nested.one[0].b -and $nested.one[0].n -eq 0 -and $nested.one[0].ContainsKey('nil') -and $null -eq $nested.one[0].nil) '保留标量与空值'
    Assert-True ($nested.empty -is [array] -and $nested.empty.Count -eq 0 -and $nested.matrix[1] -is [array] -and $nested.matrix[1][0] -eq 3) '空数组和嵌套数组不展开'
    Assert-True ($null -eq (Get-WbTaskDueOrNull @{due='invalid'})) '无效时间返回空值'
    # ---------- 1. 旧数据（schema 1，无 status/priority/tags）迁移 ----------
    $legacy = @{
        schemaVersion = 1
        settings      = @{ logRoot = $null; planRoot = $null; syncMinutes = 30; lastSessionDir = $null; lastJsonDir = $null }
        tasks         = @(
            @{ id = 'done1'; due = '2025-01-01T00:00:00.0000000+00:00'; title = 'legacy done'; kind = 'Manual'; notes = ''; done = $true; completedAt = '2024-12-31T00:00:00.0000000+00:00'; archived = $true; archivedAt = '2025-01-01T00:00:00.0000000+00:00'; autoSync = $false; binding = $null; bake = $null; created = '2024-12-30T00:00:00.0000000+00:00'; lastAutoUpdate = $null },
            @{ id = 'todo1'; due = '2025-01-02T00:00:00.0000000+00:00'; title = 'legacy todo'; kind = 'Manual'; notes = ''; done = $false; completedAt = $null; archived = $false; archivedAt = $null; autoSync = $false; binding = $null; bake = $null; created = '2024-12-30T00:00:00.0000000+00:00'; lastAutoUpdate = $null },
            @{ id = 'stale1'; due = '2025-01-03T00:00:00.0000000+00:00'; title = 'done 与 status 不一致'; kind = 'Manual'; notes = ''; done = $true; completedAt = '2025-01-02T00:00:00.0000000+00:00'; archived = $false; archivedAt = $null; autoSync = $false; binding = $null; bake = $null; created = '2024-12-30T00:00:00.0000000+00:00'; lastAutoUpdate = $null; status = 'NotStarted'; priority = 0; tags = @() },
            @{ id = 'revive1'; due = '2025-01-04T00:00:00.0000000+00:00'; title = 'status Done 未同步 done'; kind = 'Manual'; notes = ''; done = $false; completedAt = $null; archived = $false; archivedAt = $null; autoSync = $false; binding = $null; bake = $null; created = '2024-12-30T00:00:00.0000000+00:00'; lastAutoUpdate = $null; status = 'Done'; priority = 0; tags = @() }
        )
        shown         = @{}
        lastSync      = $null
        lastSyncOk    = $null
        lastUpdated   = 0
        syncMessages  = @()
    }
    $legacyDir = Join-Path $tmp 'legacy'
    [void][System.IO.Directory]::CreateDirectory($legacyDir)
    [System.IO.File]::WriteAllText((Join-Path $legacyDir 'state.json'), (ConvertTo-Json -InputObject $legacy -Depth 10), (New-Object System.Text.UTF8Encoding($false)))
    $loaded = Load-WbState $legacyDir
    $st = $loaded.State
    Assert-Eq 1 $st['schemaVersion'] '迁移后 schemaVersion 保持 1'
    Assert-True ($st['settings'].ContainsKey('autoArchiveOnDone') -and -not [bool]$st['settings']['autoArchiveOnDone']) '旧数据 settings.autoArchiveOnDone 默认为 false'
    $td = Find-WbTask $st 'done1'
    $tt = Find-WbTask $st 'todo1'
    Assert-Eq 'Done' $td['status'] '旧数据 done=true 推导为 Done'
    Assert-True ($td['done']) 'done=true 保持为真'
    Assert-Eq 0 $td['priority'] '旧数据 priority 缺省为 0'
    Assert-Eq 0 (@($td['tags']).Count) '旧数据 tags 缺省为空数组'
    Assert-True ($td['tags'] -is [string[]]) '旧数据 tags 归一化为 string[]'
    Assert-Eq 'NotStarted' $tt['status'] '旧数据 done=false 推导为 NotStarted'
    Assert-True (-not $tt['done']) 'done=false 保持为假'
    Assert-Eq 0 $tt['priority'] '旧数据第二条 priority 缺省为 0'
    Assert-Eq 0 (@($tt['tags']).Count) '旧数据第二条 tags 缺省为空数组'

    # 只有 done 被改动、status 未同步的旧/测试数据：以已完成为准，不回退成未完成。
    $stale = Find-WbTask $st 'stale1'
    Assert-Eq 'Done' $stale['status'] 'done=true 且 status=NotStarted 时状态收敛为 Done'
    Assert-True ($stale['done']) '冲突数据保持 done=true'
    # status 明确为 Done 但 done 未同步：以 status 为准。
    $revive = Find-WbTask $st 'revive1'
    Assert-Eq 'Done' $revive['status'] 'status=Done 保持不变'
    Assert-True ($revive['done']) 'status=Done 时 done 同步为 true'

    # 迁移幂等：再次归一化结果稳定。
    $before = $td['status']
    [void](Update-WbStateDefaults $st)
    Assert-Eq $before $td['status'] '重复归一化 status 稳定'

    # ---------- 2. New-WbTask 新参数 ----------
    $now = [datetimeoffset]::Parse('2026-03-04T05:06:07+00:00')
    $t = New-WbTask -Title 'T' -Due $now.AddDays(1) -Status 'InProgress' -Priority 3 -Tags @('工作', '工作', '重要;紧急', '  ') -Now $now
    Assert-Eq 'InProgress' $t['status'] 'New-WbTask 自定义 status'
    Assert-Eq 3 $t['priority'] 'New-WbTask 自定义 priority'
    Assert-Seq @('工作', '重要', '紧急') $t['tags'] 'New-WbTask 标签去重与分隔符拆分'
    Assert-True (-not $t['done']) 'InProgress 时 done 为假'
    Assert-True ($null -eq $t['completedAt']) 'InProgress 时 completedAt 为空'

    $doneTask = New-WbTask -Title 'D' -Due $now -Status 'Done' -Now $now
    Assert-Eq 'Done' $doneTask['status'] 'New-WbTask Done 状态'
    Assert-True ($doneTask['done']) 'Done 时 done 为真'
    Assert-Eq $now.ToString('o') $doneTask['completedAt'] 'Done 时 completedAt 使用 Now'

    $clampLow = New-WbTask -Title 'L' -Due $now -Priority -7 -Now $now
    Assert-Eq 0 $clampLow['priority'] 'priority 下界夹取为 0'
    $clampHigh = New-WbTask -Title 'H' -Due $now -Priority 9 -Now $now
    Assert-Eq 5 $clampHigh['priority'] 'priority 上界夹取为 5'

    $badStatus = New-WbTask -Title 'B' -Due $now -Status 'Bogus' -Now $now
    Assert-Eq 'NotStarted' $badStatus['status'] '非法 status 回退为 NotStarted'

    $defaults = New-WbTask -Title 'DEF' -Due $now -Now $now
    Assert-Eq 'NotStarted' $defaults['status'] '默认 status 为 NotStarted'
    Assert-Eq 0 $defaults['priority'] '默认 priority 为 0'
    Assert-Seq @() $defaults['tags'] '默认 tags 为空'

    $commaStr = New-WbTask -Title 'C' -Due $now -Tags '甲，乙; 丙 丁' -Now $now
    Assert-Seq @('甲', '乙', '丙', '丁') $commaStr['tags'] '逗号字符串标签拆分'

    # ---------- 3. Set-WbTaskStatus 三态流转 ----------
    $task = New-WbTask -Title 'S' -Due $now -Now $now
    $clock = [datetimeoffset]::Parse('2030-01-01T00:00:00+00:00')
    Assert-True ($null -eq $task['completedAt']) '新任务 completedAt 为空'

    Set-WbTaskStatus $task 'InProgress' $clock
    Assert-Eq 'InProgress' $task['status'] '流转到 InProgress'
    Assert-True (-not $task['done']) 'InProgress 同步 done=false'
    Assert-True ($null -eq $task['completedAt']) 'InProgress 清空 completedAt'

    Set-WbTaskStatus $task 'Done' $clock
    Assert-Eq 'Done' $task['status'] '流转到 Done'
    Assert-True ($task['done']) 'Done 同步 done=true'
    Assert-Eq $clock.ToString('o') $task['completedAt'] 'Done 写入 completedAt'

    Set-WbTaskStatus $task 'NotStarted' $clock
    Assert-Eq 'NotStarted' $task['status'] '回退到 NotStarted'
    Assert-True (-not $task['done']) 'NotStarted 同步 done=false'
    Assert-True ($null -eq $task['completedAt']) 'NotStarted 清空 completedAt'

    $threw = $false
    try { Set-WbTaskStatus $task 'Bad' $clock } catch { $threw = $true; Assert-True ($_.Exception.Message -like '*无效的任务状态*') '非法状态抛出中文错误' }
    Assert-True $threw '非法状态抛异常'

    $nullTask = $null
    Set-WbTaskStatus $nullTask 'Done' $clock
    Assert-True ($null -eq $nullTask) '空任务安全返回'

    # 标签函数直接返回数组（空数组不被压平）。
    $emptyTags = ConvertFrom-WbTagsText ''
    Assert-True ($emptyTags -is [string[]]) '空文本返回 string[]'
    Assert-Eq 0 $emptyTags.Count '空文本标签数为 0'
    $multi = ConvertFrom-WbTagsText 'a, b，c；d  e,,a'
    Assert-Seq @('a', 'b', 'c', 'd', 'e') $multi '文本标签拆分与去重'
    $oneTag = ConvertFrom-WbTagsText 'solo'
    Assert-True ($oneTag -is [string[]]) '单标签返回 string[]'
    Assert-Eq 1 $oneTag.Count '单标签数量为 1'

    # ---------- 4. Format-WbStars ----------
    Assert-Eq '—' (Format-WbStars 0) '0 星显示破折号'
    Assert-Eq '★☆☆☆☆' (Format-WbStars 1) '1 星'
    Assert-Eq '★★☆☆☆' (Format-WbStars 2) '2 星'
    Assert-Eq '★★★☆☆' (Format-WbStars 3) '3 星'
    Assert-Eq '★★★★☆' (Format-WbStars 4) '4 星'
    Assert-Eq '★★★★★' (Format-WbStars 5) '5 星'
    Assert-Eq '—' (Format-WbStars -2) '负数夹取为 0'
    Assert-Eq '★★★★★' (Format-WbStars 8) '超界夹取为 5'

    # ---------- 5. Sort-WbTasks ----------
    $base = [datetimeoffset]::Parse('2026-06-01T00:00:00+00:00')
    $a = New-WbTask -Title 'A' -Due $base.AddHours(3) -Priority 1 -Status 'NotStarted' -Now $base
    $b = New-WbTask -Title 'B' -Due $base.AddHours(1) -Priority 5 -Status 'InProgress' -Now $base
    $c = New-WbTask -Title 'C' -Due $base.AddHours(2) -Priority 5 -Status 'Done' -Now $base
    $d = New-WbTask -Title 'D' -Due $base.AddHours(0) -Priority 0 -Status 'NotStarted' -Now $base
    $e = New-WbTask -Title 'E' -Due $base.AddHours(1) -Priority 3 -Status 'InProgress' -Now $base
    $set = @($a, $b, $c, $d, $e)

    $dueAsc = Sort-WbTasks $set 'DueAsc'
    Assert-Seq @('D', 'B', 'E', 'C', 'A') ($dueAsc | ForEach-Object { $_.title }) 'DueAsc 到期升序+星级降序打破并列'
    $dueDefault = Sort-WbTasks $set
    Assert-Seq @('D', 'B', 'E', 'C', 'A') ($dueDefault | ForEach-Object { $_.title }) '默认排序等同 DueAsc'

    $priDesc = Sort-WbTasks $set 'PriorityDesc'
    Assert-Seq @('B', 'C', 'E', 'A', 'D') ($priDesc | ForEach-Object { $_.title }) 'PriorityDesc 星级降序+到期升序'

    $priAsc = Sort-WbTasks $set 'PriorityAsc'
    Assert-Seq @('A', 'E', 'B', 'C', 'D') ($priAsc | ForEach-Object { $_.title }) 'PriorityAsc 1..5 升序、未评级最后'

    $statusOrder = Sort-WbTasks $set 'StatusOrder'
    Assert-Seq @('B', 'E', 'A', 'D', 'C') ($statusOrder | ForEach-Object { $_.title }) 'StatusOrder 进行中->未开始->已完成'

    $emptySort = Sort-WbTasks @() 'DueAsc'
    Assert-True ($emptySort -is [object[]]) '空排序返回 object[]'
    Assert-Eq 0 $emptySort.Count '空排序数量为 0'
    $nullSort = Sort-WbTasks $null 'DueAsc'
    Assert-Eq 0 $nullSort.Count '空引用排序数量为 0'
    $singleSort = Sort-WbTasks @($a) 'DueAsc'
    Assert-Eq 1 $singleSort.Count '单项排序数量为 1'
    Assert-Eq 'A' $singleSort[0]['title'] '单项排序内容正确'

    # ---------- 6. Get-WbAllTags ----------
    $stTags = New-WbState
    $stTags['tasks'] = @(
        (New-WbTask -Title 'x' -Due $base -Tags @('Alpha', 'beta') -Now $base),
        (New-WbTask -Title 'y' -Due $base -Tags @('alpha', 'Gamma') -Now $base)
    )
    $activeTags = Get-WbAllTags $stTags $false
    Assert-Eq 3 $activeTags.Count '活跃标签去重后数量为 3'
    Assert-True ($activeTags -ccontains 'Alpha') '保留首次出现的大小写 Alpha'
    Assert-True (-not ($activeTags -ccontains 'alpha')) '大小写不敏感去重'
    $stTags['tasks'][1]['archived'] = $true
    $activeTags2 = Get-WbAllTags $stTags $false
    Assert-Eq 2 $activeTags2.Count '归档任务标签被排除'
    $allTags = Get-WbAllTags $stTags $true
    Assert-Eq 3 $allTags.Count 'IncludeArchived 包含归档标签'

    # ---------- 7. Save-WbState / Load-WbState JSON 往返 ----------
    $rtDir = Join-Path $tmp 'roundtrip'
    $rt = New-WbState
    $rt['tasks'] = @(
        (New-WbTask -Title 'zero' -Due $base -Tags @() -Priority 0 -Status 'NotStarted' -Now $base),
        (New-WbTask -Title 'one' -Due $base -Tags @('solo') -Priority 5 -Status 'Done' -Now $base),
        (New-WbTask -Title 'two' -Due $base -Tags @('a', 'b') -Priority 2 -Status 'InProgress' -Now $base)
    )
    $id0 = $rt['tasks'][0]['id']; $id1 = $rt['tasks'][1]['id']; $id2 = $rt['tasks'][2]['id']
    Save-WbState $rtDir $rt
    $rawJson = [System.IO.File]::ReadAllText((Join-Path $rtDir 'state.json'), [System.Text.Encoding]::UTF8)
    Assert-True ($rawJson -match '"tags":\s*\[\s*\]') '零标签序列化为空数组'
    Assert-True ($rawJson -match '"solo"') '单标签出现在 JSON 中'
    Assert-True (-not ($rawJson -match '"tags":\s*"solo"')) '单标签未被压平为标量字符串'

    $back = (Load-WbState $rtDir).State
    $b0 = Find-WbTask $back $id0
    $b1 = Find-WbTask $back $id1
    $b2 = Find-WbTask $back $id2
    Assert-Eq 0 (@($b0['tags']).Count) '往返后零标签仍为空数组'
    Assert-Eq 0 $b0['priority'] '往返后 priority 保真(0)'
    Assert-Eq 'NotStarted' $b0['status'] '往返后 status 保真(NotStarted)'
    Assert-True (-not $b0['done']) '往返后 done 保真(false)'

    Assert-Eq 1 (@($b1['tags']).Count) '往返后单标签数量为 1（未塌缩）'
    Assert-True ($b1['tags'] -is [string[]]) '往返后单标签仍为 string[]'
    Assert-Eq 'solo' $b1['tags'][0] '往返后单标签值正确'
    Assert-Eq 5 $b1['priority'] '往返后 priority 保真(5)'
    Assert-Eq 'Done' $b1['status'] '往返后 status 保真(Done)'
    Assert-True ($b1['done']) '往返后 done 保真(true)'

    Assert-Seq @('a', 'b') $b2['tags'] '往返后双标签保真'
    Assert-Eq 2 $b2['priority'] '往返后 priority 保真(2)'
    Assert-Eq 'InProgress' $b2['status'] '往返后 status 保真(InProgress)'
    Assert-True (-not $b2['done']) '往返后 InProgress done=false'

    # ---------- 8. due 允许为空（临时 ETA 不写截止时间） ----------
    $noDue = New-WbTask -Title '无截止时间' -Kind 'NandEta' -Binding @{ etaKind = 'provisional' } -Now $base
    Assert-True ($null -eq $noDue['due']) '不传 Due 时 due 为空'
    Assert-True (-not (Test-WbTaskHasDue $noDue)) 'Test-WbTaskHasDue 对空 due 返回 false'
    Assert-True ($null -eq (Get-WbTaskDueOrNull $noDue)) 'Get-WbTaskDueOrNull 对空 due 返回 null'

    $noDueDir = Join-Path $tmp 'nodue'
    $noDueState = New-WbState
    $noDueState['tasks'] = @($noDue, (New-WbTask -Title '有截止时间' -Due $base -Now $base))
    Save-WbState $noDueDir $noDueState
    $noDueBack = (Load-WbState $noDueDir).State
    $noDueTask = Find-WbTask $noDueBack $noDue['id']
    Assert-True ($null -ne $noDueTask -and $null -eq $noDueTask['due']) '空 due 的任务可正常加载且保持为空'

    $nowForNoDue = [datetimeoffset]::Parse($base.ToString('o'))
    Assert-Eq 'Provisional' (Get-WbBucket $noDueTask $nowForNoDue) '空 due 归入 Provisional 分桶'
    $noDueViews = Get-WbTaskViews $noDueBack $nowForNoDue
    $overviewViews = Get-WbTaskViews $noDueBack $nowForNoDue -OverviewOnly
    Assert-Seq $noDueViews.Active.id $overviewViews.Active.id '总览精简查询与完整查询活动项顺序一致'
    foreach ($key in 'Today','Week','Overdue') { Assert-Eq $noDueViews.Counts[$key] $overviewViews.Counts[$key] "总览统计一致 $key" }
    Assert-Eq 2 (@($noDueViews['Active']).Count) '空 due 任务仍保留在活动待办中'
    Assert-True (@($noDueViews['Overdue'] | ForEach-Object { $_['id'] }) -notcontains $noDue['id']) '空 due 任务不出现在逾期列表'
    Assert-True (@($noDueViews['Today'] | ForEach-Object { $_['id'] }) -notcontains $noDue['id']) '空 due 任务不出现在今日列表'
    Assert-True ($noDueViews['Active'][-1]['id'] -eq $noDue['id']) '空 due 任务排序在最后'
    Assert-True (@(Get-WbDueReminders $noDueBack $nowForNoDue.AddDays(30) | ForEach-Object { $_['id'] }) -notcontains $noDue['id']) '空 due 任务不触发到期提醒'

    # ---------- 9. 原子替换与损坏状态保护 ----------
    $atomicDir = Join-Path $tmp 'atomic'
    $atomicState = New-WbState
    $atomicState['tasks'] = @((New-WbTask -Title '旧状态' -Now $base))
    Save-WbState $atomicDir $atomicState
    $mainPath = Join-Path $atomicDir 'state.json'
    $mainBefore = [System.IO.File]::ReadAllText($mainPath, [System.Text.Encoding]::UTF8)
    $atomicState['tasks'] += (New-WbTask -Title '新状态' -Now $base)
    $locked = New-Object System.IO.FileStream($mainPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::None)
    $replaceFailed = $false
    try { Save-WbState $atomicDir $atomicState } catch { $replaceFailed = $true } finally { $locked.Dispose() }
    Assert-True $replaceFailed '目标文件被占用时保存明确失败'
    Assert-Eq $mainBefore ([System.IO.File]::ReadAllText($mainPath, [System.Text.Encoding]::UTF8)) '替换失败保留原主文件'
    Save-WbState $atomicDir $atomicState
    Assert-True ([System.IO.File]::Exists((Join-Path $atomicDir 'state.backup.json'))) '成功替换时生成上一份主文件备份'
    $atomicReload = Load-WbState $atomicDir
    Assert-Eq 2 (@($atomicReload.State['tasks']).Count) '替换后新状态可重新加载'

    $recoveryDir = Join-Path $tmp 'recovery'
    [void][System.IO.Directory]::CreateDirectory($recoveryDir)
    $goodJson = [System.IO.File]::ReadAllText((Join-Path $atomicDir 'state.backup.json'), [System.Text.Encoding]::UTF8)
    [System.IO.File]::WriteAllText((Join-Path $recoveryDir 'state.json'), '{broken', (New-Object System.Text.UTF8Encoding($false)))
    [System.IO.File]::WriteAllText((Join-Path $recoveryDir 'state.backup.json'), $goodJson, (New-Object System.Text.UTF8Encoding($false)))
    $recovered = Load-WbState $recoveryDir
    Assert-True ($recovered.Recovered -and -not $recovered.RecoveryRequired -and $recovered.RecoveryNotice -eq 'Recovered') '主文件损坏时从有效备份恢复'
    $recovered.State['tasks'] += (New-WbTask -Title '恢复后修改' -Now $base)
    Save-WbState -Dir $recoveryDir -State $recovered.State -PreserveBackup:$recovered.Recovered
    Assert-Eq $goodJson ([System.IO.File]::ReadAllText((Join-Path $recoveryDir 'state.backup.json'), [System.Text.Encoding]::UTF8)) '首次保存恢复数据时保留原有效备份'
    Assert-Eq 1 @(Get-ChildItem -LiteralPath $recoveryDir -Filter 'state.recovery-*.json').Count '损坏主文件保留供追溯'
    $recoveryReload = Load-WbState $recoveryDir
    Assert-Eq 2 (@($recoveryReload.State['tasks']).Count) '恢复后的新主文件可重新加载'

    foreach ($badState in @('{}', '{"tasks":null}')) {
        $shapeDir = Join-Path $tmp ('shape-' + [guid]::NewGuid().ToString('N'))
        [void][System.IO.Directory]::CreateDirectory($shapeDir)
        [System.IO.File]::WriteAllText((Join-Path $shapeDir 'state.json'), $badState, (New-Object System.Text.UTF8Encoding($false)))
        [System.IO.File]::WriteAllText((Join-Path $shapeDir 'state.backup.json'), $goodJson, (New-Object System.Text.UTF8Encoding($false)))
        $shapeLoad = Load-WbState $shapeDir
        Assert-True ($shapeLoad.Recovered -and @($shapeLoad.State['tasks']).Count -eq 1) "无效主状态 $badState 必须回退到有效备份"
        Save-WbState -Dir $shapeDir -State $shapeLoad.State -PreserveBackup:$shapeLoad.Recovered
        $shapeLoad.State['tasks'] += (New-WbTask -Title '再次保存' -Now $base)
        Save-WbState -Dir $shapeDir -State $shapeLoad.State
        $shapeReload = Load-WbState $shapeDir
        $shapeBackup = [System.IO.File]::ReadAllText((Join-Path $shapeDir 'state.backup.json'), [System.Text.Encoding]::UTF8) | ConvertFrom-Json
        Assert-True (@($shapeReload.State['tasks']).Count -eq 2 -and @($shapeBackup.tasks).Count -eq 1) "无效主状态 $badState 连续保存后仍保留备份数据"
    }

    $blockedDir = Join-Path $tmp 'blocked'
    [void][System.IO.Directory]::CreateDirectory($blockedDir)
    $badMain = Join-Path $blockedDir 'state.json'; $badBackup = Join-Path $blockedDir 'state.backup.json'
    [System.IO.File]::WriteAllText($badMain, '{main-broken', (New-Object System.Text.UTF8Encoding($false)))
    [System.IO.File]::WriteAllText($badBackup, '{backup-broken', (New-Object System.Text.UTF8Encoding($false)))
    $mainHash = (Get-FileHash -LiteralPath $badMain -Algorithm SHA256).Hash
    $backupHash = (Get-FileHash -LiteralPath $badBackup -Algorithm SHA256).Hash
    $blocked = Load-WbState $blockedDir
    $blockedSave = $false
    try { Save-WbState -Dir $blockedDir -State $blocked.State -RecoveryRequired:$blocked.RecoveryRequired } catch { $blockedSave = $true }
    Assert-True ($blocked.RecoveryRequired -and $blockedSave) '主文件和备份均损坏时暂停自动保存'
    Assert-Eq $mainHash (Get-FileHash -LiteralPath $badMain -Algorithm SHA256).Hash '恢复保护保留损坏主文件原字节'
    Assert-Eq $backupHash (Get-FileHash -LiteralPath $badBackup -Algorithm SHA256).Hash '恢复保护保留损坏备份原字节'
}
finally {
    if ([System.IO.Directory]::Exists($tmp)) { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Output ("PASS={0} FAILED={1}" -f $script:Pass, $script:Fail)
if ($script:Fail -gt 0) { $script:Failures | ForEach-Object { Write-Output ("  - " + $_) } }
Write-Output ("FAILED={0}" -f $script:Fail)
if ($script:Fail -gt 0) { exit 1 } else { exit 0 }
