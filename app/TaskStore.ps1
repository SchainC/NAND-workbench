# TaskStore.ps1：工作台本地状态（待办、提醒记录、同步设置）的读写与查询。
# 状态目录默认工作项目文件夹下的 data 子目录，可用环境变量 PERSONAL_WORKBENCH_STATE_DIR 覆盖（测试用）。

$script:WbProjectRoot = Split-Path -Parent $PSScriptRoot

# 三态任务状态的合法取值，供归一化与校验复用。
$script:WbTaskStatuses = @('NotStarted', 'InProgress', 'Done')

function Get-WbStateDir {
    if ($env:PERSONAL_WORKBENCH_STATE_DIR) { return $env:PERSONAL_WORKBENCH_STATE_DIR }
    return (Join-Path $script:WbProjectRoot 'data')
}

function New-WbState {
    return @{
        schemaVersion = 1
        settings      = @{
            logRoot = $null; logRoots = @(); planRoot = $null; syncMinutes = 30; lastSessionDir = $null; lastJsonDir = $null
            autoArchiveOnDone = $false
            notifyPopup = $true; notifyFlash = $true; notifyBalloon = $true; closeToTray = $true; confirmClose = $true; notifyMuted = $false
            sessionSources = @(); syncSourceStatus = @{}
        }
        tasks         = @()
        shown         = @{}
        lastSync      = $null
        lastSyncOk    = $null
        lastUpdated   = 0
        syncMessages  = @()
    }
}

function Convert-WbLogRootPath([string]$Value) {
    $value = ([string]$Value).Trim().Trim('"')
    if (-not $value) { return '' }
    try { $value = [System.IO.Path]::GetFullPath($value) } catch { }
    if ($value -match '^[A-Za-z]:\\$') { return $value }
    return $value.TrimEnd('\')
}

function Get-WbLogRoots($State) {
    if ($null -eq $State -or $null -eq $State['settings']) { return ,([string[]]@()) }
    $list = New-Object System.Collections.Generic.List[string]
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $rawRoots = @()
    if ($null -ne $State['settings']['logRoots']) { $rawRoots = @($State['settings']['logRoots']) }
    foreach ($item in $rawRoots) {
        if ($null -eq $item) { continue }
        $value = Convert-WbLogRootPath ([string]$item)
        if (-not $value) { continue }
        if ($seen.Add($value)) { [void]$list.Add($value) }
    }
    if ($list.Count -eq 0 -and $State['settings']['logRoot']) {
        $value = Convert-WbLogRootPath ([string]$State['settings']['logRoot'])
        if ($value -and $seen.Add($value)) { [void]$list.Add($value) }
    }
    return ([string[]]$list.ToArray())
}

function Set-WbLogRoots($State, [string[]]$Roots) {
    $list = New-Object System.Collections.Generic.List[string]
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($item in @($Roots)) {
        if ($null -eq $item) { continue }
        $value = Convert-WbLogRootPath ([string]$item)
        if (-not $value) { continue }
        if ($seen.Add($value)) { [void]$list.Add($value) }
    }
    $normalized = [string[]]$list.ToArray()
    if ($null -eq $State['settings']) { $State['settings'] = @{} }
    $State['settings']['logRoots'] = $normalized
    $State['settings']['logRoot'] = $(if ($normalized.Count -gt 0) { $normalized[0] } else { $null })
    return $normalized
}

function ConvertTo-WbHashtable($Obj) {
    if ($null -eq $Obj) { return $null }
    if ($Obj -is [System.Array]) {
        # 固定长度数组一次分配，替代 $arr += 的 O(n²) 反复拷贝。
        $n = $Obj.Length
        $arr = [object[]]::new($n)
        for ($i = 0; $i -lt $n; $i++) { $arr[$i] = ConvertTo-WbHashtable $Obj[$i] }
        return ,$arr
    }
    if ($Obj -is [pscustomobject]) {
        $h = @{}
        # JSON 的字符串、数字、布尔和 null 原样保留，只有容器需要递归。
        foreach ($p in $Obj.PSObject.Properties) {
            $value = $p.Value
            if ($value -is [array] -or $value -is [pscustomobject]) { $value = ConvertTo-WbHashtable $value }
            $h[$p.Name] = $value
        }
        return $h
    }
    return $Obj
}

function Update-WbStateDefaults($State) {
    if ($null -eq $State -or $State -isnot [hashtable]) { throw '状态文件结构不正确' }
    $fresh = New-WbState
    foreach ($k in @($fresh.Keys)) { if (-not $State.ContainsKey($k)) { $State[$k] = $fresh[$k] } }
    if ($null -eq $State['settings'] -or $State['settings'] -isnot [hashtable]) { $State['settings'] = @{ logRoot = $null; syncMinutes = 30 } }
    foreach ($k in @($fresh['settings'].Keys)) { if (-not $State['settings'].ContainsKey($k)) { $State['settings'][$k] = $fresh['settings'][$k] } }
    $State['settings']['autoArchiveOnDone'] = [bool]$State['settings']['autoArchiveOnDone']
    $State['settings']['confirmClose'] = [bool]$State['settings']['confirmClose']
    if ($State['settings']['sessionSources'] -isnot [System.Array]) { $State['settings']['sessionSources'] = @() }
    [void](Set-WbLogRoots -State $State -Roots @(Get-WbLogRoots $State))
    if ($null -eq $State['settings']['syncSourceStatus'] -or $State['settings']['syncSourceStatus'] -isnot [hashtable]) { $State['settings']['syncSourceStatus'] = @{} }
    $syncMinutes = 30
    try { $syncMinutes = [int]$State['settings']['syncMinutes'] } catch { $syncMinutes = 30 }
    if ($syncMinutes -lt 1) { $syncMinutes = 1 } elseif ($syncMinutes -gt 1440) { $syncMinutes = 1440 }
    $State['settings']['syncMinutes'] = $syncMinutes
    if ($State['tasks'] -isnot [System.Array]) { $State['tasks'] = @() }
    if ($State['syncMessages'] -isnot [System.Array]) { $State['syncMessages'] = @() }
    if ($null -eq $State['shown'] -or $State['shown'] -isnot [hashtable]) { $State['shown'] = @{} }
    foreach ($t in $State['tasks']) {
        if ($t -isnot [hashtable] -or -not $t['id']) { throw '待办记录缺少 id' }
        foreach ($f in 'title', 'kind', 'notes', 'completedAt', 'created', 'lastAutoUpdate', 'autoSync', 'done', 'archived', 'archivedAt', 'binding', 'bake', 'status', 'priority', 'tags') {
            if (-not $t.ContainsKey($f)) { $t[$f] = $null }
        }
        if ($null -eq $t['title']) { $t['title'] = '' }
        if ($null -eq $t['kind']) { $t['kind'] = 'Manual' }
        if ($null -eq $t['notes']) { $t['notes'] = '' }
        if ($null -eq $t['done']) { $t['done'] = $false }
        # 旧版本的已完成事项视为已归档，升级后直接从现在待办中隐藏。
        if ($null -eq $t['archived']) { $t['archived'] = [bool]$t['done'] }
        if ($null -eq $t['autoSync']) { $t['autoSync'] = $false }
        if ($null -eq $t['binding'] -and $t['kind'] -eq 'NandEta') { $t['kind'] = 'Manual' }
        # 三态状态：旧数据没有 status 时按 done 推导，此后以 status 为准同步 done。
        # 兼容只改了 done 而未同步 status 的旧/测试数据：已完成的事项不允许被降级为未完成。
        $status = [string]$t['status']
        if (-not $status -or $status -notin $script:WbTaskStatuses) {
            $status = $(if ([bool]$t['done']) { 'Done' } else { 'NotStarted' })
        } elseif ([bool]$t['done'] -and $status -ne 'Done') {
            $status = 'Done'
        }
        $t['status'] = $status
        $t['done'] = ($status -eq 'Done')
        # 星级：解析为整数并夹取到 0..5，旧数据缺失时视为 0。
        $priority = 0
        try { $priority = [int]$t['priority'] } catch { $priority = 0 }
        if ($priority -lt 0) { $priority = 0 } elseif ($priority -gt 5) { $priority = 5 }
        $t['priority'] = $priority
        # 标签：兼容逗号分隔字符串与数组，统一去重后存为字符串数组。
        $t['tags'] = ConvertTo-WbTagList $t['tags']
    }
    return $State
}

function Load-WbState([string]$Dir) {
    $errors = @()
    $found = $false
    foreach ($cand in @(@{ File = (Join-Path $Dir 'state.json'); Backup = $false }, @{ File = (Join-Path $Dir 'state.backup.json'); Backup = $true })) {
        $p = $cand.File
        try { [void][System.IO.File]::GetAttributes($p); $found = $true }
        catch [System.IO.FileNotFoundException] { continue }
        catch [System.IO.DirectoryNotFoundException] { continue }
        catch { $found = $true; $errors += "$p：$($_.Exception.Message)"; continue }
        try {
            $raw = [System.IO.File]::ReadAllText($p, [System.Text.Encoding]::UTF8)
            if ($raw.Trim() -eq '') { throw '文件为空' }
            $obj = $raw | ConvertFrom-Json
            $state = ConvertTo-WbHashtable $obj
            if ($state -isnot [System.Collections.IDictionary] -or -not $state.Contains('tasks') -or $null -eq $state['tasks'] -or $state['tasks'] -isnot [array]) { throw '状态文件缺少有效的 tasks 数组' }
            $state = Update-WbStateDefaults $state
            return @{ State = $state; Recovered = $cand.Backup; RecoveryRequired = $false; RecoveryNotice = $(if ($cand.Backup) { 'Recovered' } else { '' }); Source = $p; Errors = $errors }
        } catch { $errors += "$p：$($_.Exception.Message)" }
    }
    return @{ State = (New-WbState); Recovered = $false; RecoveryRequired = $found; RecoveryNotice = $(if ($found) { 'RecoveryRequired' } elseif ($errors.Count -gt 0) { 'CorruptNoBackup' } else { '' }); Source = $null; Errors = $errors }
}

function Save-WbState([string]$Dir, $State, [switch]$PreserveBackup, [switch]$RecoveryRequired) {
    if ($RecoveryRequired) { throw '状态文件和备份均无法读取。为保护原始数据，已暂停自动保存；请先备份并手动修复数据文件。' }
    [void][System.IO.Directory]::CreateDirectory($Dir)
    $main = Join-Path $Dir 'state.json'
    $tmp = Join-Path $Dir 'state.json.tmp'
    $bak = Join-Path $Dir 'state.backup.json'
    $json = ConvertTo-Json -InputObject $State -Depth 10
    if ([System.IO.File]::Exists($tmp)) { [System.IO.File]::Delete($tmp) }
    $encoding = New-Object System.Text.UTF8Encoding($false)
    $stream = New-Object System.IO.FileStream($tmp, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
    try {
        $writer = New-Object System.IO.StreamWriter($stream, $encoding)
        try { $writer.Write($json); $writer.Flush(); $stream.Flush($true) } finally { $writer.Dispose() }
    } finally { $stream.Dispose() }

    if ([System.IO.File]::Exists($main)) {
        $backupTarget = $bak
        if ($PreserveBackup) { $backupTarget = Join-Path $Dir ('state.recovery-' + [guid]::NewGuid().ToString('N') + '.json') }
        [System.IO.File]::Replace($tmp, $main, $backupTarget, $true)
    } else {
        [System.IO.File]::Move($tmp, $main)
    }
}

function Get-WbTaskDue($Task) {
    return [System.DateTimeOffset]::Parse([string]$Task['due'], [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind)
}

# 临时 ETA 的待办不写截止时间：due 允许为空，读取前先判断，避免解析空值抛错。
function Test-WbTaskHasDue($Task) {
    if ($null -eq $Task) { return $false }
    return -not [string]::IsNullOrWhiteSpace([string]$Task['due'])
}
function Get-WbTaskDueOrNull($Task) {
    if ($null -eq $Task -or [string]::IsNullOrWhiteSpace([string]$Task['due'])) { return $null }
    $due = [datetimeoffset]::MinValue
    if ([datetimeoffset]::TryParse([string]$Task['due'], [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind, [ref]$due)) { return $due }
    return $null
}

function Test-WbProvisionalTask($Task) {
    if ($null -eq $Task -or $null -eq $Task['binding']) { return $false }
    return [string]$Task['binding']['etaKind'] -eq 'provisional'
}

function Find-WbTask($State, [string]$Id) {
    foreach ($t in @($State['tasks'])) { if ($t['id'] -eq $Id) { return $t } }
    return $null
}

function New-WbTask {
    param(
        [Parameter(Mandatory)][string]$Title,
        $Due = $null,
        [string]$Kind = 'Manual', [string]$Notes = '', $Binding = $null, $Bake = $null,
        [bool]$AutoSync = $false, [datetimeoffset]$Now = [System.DateTimeOffset]::Now,
        [string]$Status = 'NotStarted', [int]$Priority = 0, [string[]]$Tags = @()
    )
    $source = '手动'
    if ($Kind -eq 'NandEta') { $source = 'NAND 计算' }
    if ($Kind -eq 'Bake') { $source = 'Bake 样品' }
    if ($Status -notin $script:WbTaskStatuses) { $Status = 'NotStarted' }
    if ($Priority -lt 0) { $Priority = 0 } elseif ($Priority -gt 5) { $Priority = 5 }
    # due 允许为空：临时 ETA 的待办在数据补齐前不写截止时间。
    $dueText = $null
    if ($null -ne $Due) { $dueText = ([datetimeoffset]$Due).ToString('o') }
    return @{
        id = [guid]::NewGuid().ToString('N'); title = $Title; due = $dueText; kind = $Kind; notes = $Notes
        done = ($Status -eq 'Done'); completedAt = $(if ($Status -eq 'Done') { $Now.ToString('o') } else { $null })
        archived = $false; archivedAt = $null; created = $Now.ToString('o')
        binding = $Binding; bake = $Bake
        autoSync = ($AutoSync -and $null -ne $Binding); lastAutoUpdate = $null; source = $source
        status = $Status; priority = $Priority; tags = (ConvertTo-WbTagList $Tags)
    }
}

function ConvertFrom-WbTagsText([string]$Text) {
    $result = [System.Collections.Generic.List[string]]::new()
    if (-not [string]::IsNullOrEmpty($Text)) {
        $seen = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($part in [System.Text.RegularExpressions.Regex]::Split($Text, '[,，;；\s]+')) {
            $tag = $part.Trim()
            if ($tag.Length -eq 0) { continue }
            if ($seen.Add($tag)) { [void]$result.Add($tag) }
        }
    }
    return ,([string[]]$result.ToArray())
}

function ConvertTo-WbTagList($Value) {
    if ($null -eq $Value) { return ,([string[]]@()) }
    if ($Value -is [string]) { return ConvertFrom-WbTagsText $Value }
    if ($Value -is [System.Collections.IEnumerable]) {
        $list = [System.Collections.Generic.List[string]]::new()
        $seen = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($item in $Value) {
            if ($null -eq $item) { continue }
            # 数组元素本身也走一遍文本拆分，兼容 @('甲，乙') 这类单元素写法。
            foreach ($tag in (ConvertFrom-WbTagsText ([string]$item))) {
                if (-not $tag) { continue }
                if ($seen.Add($tag)) { [void]$list.Add($tag) }
            }
        }
        return ,([string[]]$list.ToArray())
    }
    $single = ([string]$Value).Trim()
    if ($single.Length -eq 0) { return ,([string[]]@()) }
    return ,([string[]]@($single))
}

function Set-WbTaskStatus($Task, [string]$Status, [datetimeoffset]$Now = [datetimeoffset]::Now) {
    if ($null -eq $Task) { return }
    if ($Status -notin $script:WbTaskStatuses) { throw ('无效的任务状态：' + $Status) }
    $Task['status'] = $Status
    $Task['done'] = ($Status -eq 'Done')
    $Task['completedAt'] = $(if ($Status -eq 'Done') { $Now.ToString('o') } else { $null })
}

function Get-WbTaskStatusLabel([string]$Status) {
    switch ($Status) {
        'NotStarted' { return '未开始' }
        'InProgress' { return '进行中' }
        'Done' { return '已完成' }
        default { return '未开始' }
    }
}

function Format-WbStars([int]$Priority) {
    $p = $Priority
    if ($p -lt 0) { $p = 0 } elseif ($p -gt 5) { $p = 5 }
    if ($p -eq 0) { return '—' }
    return ('★' * $p) + ('☆' * (5 - $p))
}

function Get-WbAllTags($State, [bool]$IncludeArchived = $false) {
    $set = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    if ($null -ne $State) {
        foreach ($t in @($State['tasks'])) {
            if ($null -eq $t) { continue }
            if (-not $IncludeArchived -and $t['archived']) { continue }
            foreach ($tag in (ConvertTo-WbTagList $t['tags'])) {
                if ($tag) { [void]$set.Add([string]$tag) }
            }
        }
    }
    $list = [System.Collections.Generic.List[string]]::new()
    foreach ($tag in $set) { [void]$list.Add($tag) }
    $sorted = @($list | Sort-Object)
    return ,([string[]]$sorted)
}

# 先把每条任务的 due 解析一次放进包装对象，排序阶段不再重复解析 ISO 时间。
function Sort-WbTasks($Tasks, [string]$SortMode = 'DueAsc') {
    if ($null -eq $Tasks) { return ,([object[]]@()) }
    $items = @($Tasks)
    $count = $items.Count
    $result = [object[]]::new($count)
    if ($count -eq 0) { return ,$result }
    $wrapped = [object[]]::new($count)
    for ($i = 0; $i -lt $count; $i++) {
        $t = $items[$i]
        $due = [System.DateTimeOffset]::MaxValue
        try { $due = Get-WbTaskDue $t } catch { }
        $priority = 0
        try { $priority = [int]$t['priority'] } catch { $priority = 0 }
        if ($priority -lt 0) { $priority = 0 } elseif ($priority -gt 5) { $priority = 5 }
        $wrapped[$i] = [pscustomobject]@{ Task = $t; Due = $due; Priority = $priority; Status = [string]$t['status'] }
    }
    switch ($SortMode) {
        'PriorityDesc' {
            $ordered = @($wrapped | Sort-Object @{ Expression = 'Priority'; Descending = $true }, @{ Expression = 'Due' })
        }
        'PriorityAsc' {
            $ordered = @($wrapped | Sort-Object @{ Expression = { if ($_.Priority -le 0) { 99 } else { $_.Priority } } }, @{ Expression = 'Due' })
        }
        'StatusOrder' {
            $ordered = @($wrapped | Sort-Object @{ Expression = { switch ($_.Status) { 'InProgress' { 0 } 'Done' { 2 } default { 1 } } } }, @{ Expression = 'Priority'; Descending = $true }, @{ Expression = 'Due' })
        }
        default {
            $ordered = @($wrapped | Sort-Object @{ Expression = 'Due' }, @{ Expression = 'Priority'; Descending = $true })
        }
    }
    for ($i = 0; $i -lt $ordered.Count; $i++) { $result[$i] = $ordered[$i].Task }
    return ,$result
}

function Get-WbBindingKey([string]$Die, [string]$PlanHash, [string]$FirstSessionPath) {
    return "$Die|$PlanHash|$FirstSessionPath"
}

function Get-WbWeekRange([datetimeoffset]$Now) {
    $d = $Now.LocalDateTime.Date
    $d = $d.AddDays(-(([int]$Now.DayOfWeek + 6) % 7))
    $start = [datetimeoffset]$d
    return @{ Start = $start; End = $start.AddDays(7) }
}

function Get-WbQuickDue([string]$Preset, [datetime]$Day) {
    $date = $Day.Date
    switch ($Preset) {
        'Tomorrow' { $date = $date.AddDays(1) }
        'Week' { $date = $date.AddDays(6 - (([int]$date.DayOfWeek + 6) % 7)) }
    }
    return $date.AddHours(18)
}

function Get-WbBucket($Task, [datetimeoffset]$Now, $Due = $null) {
    if ($Task['done']) { return 'Done' }
    # 临时 ETA 与没有截止时间的待办都不参与今日/本周/逾期分桶。
    if ((Test-WbProvisionalTask $Task) -or -not (Test-WbTaskHasDue $Task)) { return 'Provisional' }
    if ($null -eq $Due) { $Due = Get-WbTaskDue $Task }
    if ($due -le $Now) { return 'Overdue' }
    if ($due.LocalDateTime.Date -eq $Now.LocalDateTime.Date) { return 'Today' }
    $w = Get-WbWeekRange $Now
    if ($due -lt $w.End) { return 'Week' }
    return 'Later'
}

# 输入元素为 @{ Due = <已解析的 DateTimeOffset> 或 $null; Task = <任务> }，按 Due 升序返回任务数组，
# 避免排序时对同一条任务再次解析 ISO 时间；没有截止时间的排在最后。
function Sort-WbTaskItemsByDue($Items) {
    $ordered = @($Items | Sort-Object { $(if ($null -eq $_.Due) { [System.DateTimeOffset]::MaxValue } else { $_.Due }) })
    $result = [object[]]::new($ordered.Count)
    for ($i = 0; $i -lt $ordered.Count; $i++) { $result[$i] = $ordered[$i].Task }
    return $result
}

function Get-WbTaskViews($State, [datetimeoffset]$Now, [switch]$OverviewOnly) {
    $w = Get-WbWeekRange $Now
    $todayDate = $Now.LocalDateTime.Date
    $today = [Collections.Generic.List[object]]::new()
    $week = [Collections.Generic.List[object]]::new()
    $overdue = [Collections.Generic.List[object]]::new()
    $all = [Collections.Generic.List[object]]::new()
    $active = [Collections.Generic.List[object]]::new()
    $countToday = 0
    foreach ($t in @($State['tasks'])) {
        if ($t['done'] -or $t['archived']) { continue }
        # 每个任务只解析一次 due，分桶与排序都复用它；没有截止时间时保持 $null。
        $due = Get-WbTaskDueOrNull $t
        [void]$all.Add($t)
        $item = @{ Due = $due; Task = $t }
        [void]$active.Add($item)
        # 临时 ETA 与没有截止时间的待办不参与今日/本周/逾期统计。
        if ((Test-WbProvisionalTask $t) -or $null -eq $due) { continue }
        if ($due -le $Now) {
            [void]$overdue.Add($item)
            if ($due -ge $w.Start) { [void]$week.Add($item) }
        } elseif ($due.LocalDateTime.Date -eq $todayDate) {
            [void]$today.Add($item); [void]$week.Add($item); $countToday++
        } elseif ($due -lt $w.End) {
            [void]$week.Add($item)
        }
    }
    # 总览只用计数与活动列表，保持同截止时间任务的原有排序输入。
    $counts = @{ Today = $countToday; Week = $week.Count; Overdue = $overdue.Count }
    if ($OverviewOnly) { return @{ Active = @(Sort-WbTaskItemsByDue $active); Counts = $counts } }
    return @{
        Today   = @(Sort-WbTaskItemsByDue $today)
        Week    = @(Sort-WbTaskItemsByDue $week)
        Overdue = @(Sort-WbTaskItemsByDue $overdue)
        All     = @($all.ToArray())
        Active  = @(Sort-WbTaskItemsByDue $active)
        Counts  = $counts
    }
}

function Get-WbDueReminders($State, [datetimeoffset]$Now) {
    $due = @()
    foreach ($t in @($State['tasks'])) {
        if ($t['done']) { continue }
        if (Test-WbProvisionalTask $t) { continue }
        if (-not (Test-WbTaskHasDue $t)) { continue }
        if ((Get-WbTaskDue $t) -gt $Now) { continue }
        $key = [string]$t['id'] + '|' + [string]$t['due']
        if (-not $State['shown'].ContainsKey($key)) { $due += $t }
    }
    return @($due | Sort-Object { Get-WbTaskDue $_ })
}

function Prune-WbShown($State, [datetimeoffset]$Now, $Tasks = $null) {
    if (-not $State.ContainsKey('shown') -or -not $State['shown'] -or $State['shown'].Count -eq 0) { return }
    if ($null -eq $Tasks) { $Tasks = $State['tasks'] }
    $tasksById = @{}
    foreach ($task in @($Tasks)) {
        if ($null -ne $task) { $tasksById[[string]$task.id] = $task }
    }
    foreach ($key in @($State['shown'].Keys)) {
        $idx = $key.LastIndexOf('|')
        $taskId = if ($idx -ge 0) { $key.Substring(0, $idx) } else { '' }
        if (-not $tasksById.ContainsKey($taskId)) {
            $State['shown'].Remove($key)
            continue
        }
        $task = $tasksById[$taskId]
        if ([bool]$task.archived) {
            $recorded = [datetimeoffset]::MinValue
            if (-not [datetimeoffset]::TryParse([string]$State['shown'][$key], [ref]$recorded) -or ($Now - $recorded).TotalDays -gt 90) {
                $State['shown'].Remove($key)
            }
        }
    }
}

function Register-WbShown($State, $Tasks, [datetimeoffset]$Now) {
    foreach ($t in @($Tasks)) { $State['shown'][[string]$t['id'] + '|' + [string]$t['due']] = $Now.ToString('o') }
    Prune-WbShown $State $Now
}

# 仅由确认删除路径传入已永久删除的任务 ID。已完成/归档或改过 due 的现存任务
# 仍可能恢复旧时间，同一个提醒键应继续去重；不按时间、状态或当前 due 批量清理。
function Remove-WbShownForDeletedTasks($State, [string[]]$DeletedIds) {
    if (-not $DeletedIds -or $null -eq $State['shown']) { return }
    $deleted = @{}
    foreach ($id in $DeletedIds) { if ($id) { $deleted[$id] = $true } }
    foreach ($task in @($State['tasks'])) { if ($task.id) { [void]$deleted.Remove([string]$task.id) } }
    foreach ($key in @($State['shown'].Keys)) {
        $text = [string]$key; $boundary = $text.IndexOf('|')
        if ($boundary -gt 0 -and $deleted.ContainsKey($text.Substring(0, $boundary))) { [void]$State['shown'].Remove($key) }
    }
}

# 生成用于增量比对的文件签名（长度|UTC 写入 ticks）。
# 开启 ProbeOpenHandle 时会以只读共享打开句柄并读取末尾字节，避免写入方未关句柄时 NTFS 目录元数据滞后导致误判未变化。
function Get-WbFileSignature {
    param(
        [Parameter(Mandatory)][string]$Path,
        [switch]$ProbeOpenHandle
    )
    if ($ProbeOpenHandle) {
        $share = [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete
        $fs = $null
        try {
            $fs = [System.IO.FileStream]::new($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, $share)
            $len = $fs.Length
            if ($len -gt 0) {
                [void]$fs.Seek(($len - 1), [System.IO.SeekOrigin]::Begin)
                [void]$fs.ReadByte()
            }
            $fs.Dispose(); $fs = $null
            $writeTicks = [System.IO.File]::GetLastWriteTimeUtc($Path).Ticks
            return ([string]$len + '|' + [string]$writeTicks)
        } catch [System.IO.IOException] {
            # 若目标被写入方独占锁定则回退目录元数据，交由后续读取/复制步骤统一报错。
        } finally {
            if ($null -ne $fs) { $fs.Dispose() }
        }
    }
    $fi = [System.IO.FileInfo]::new($Path)
    return ([string]$fi.Length + '|' + [string]$fi.LastWriteTimeUtc.Ticks)
}
