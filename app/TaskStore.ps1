# TaskStore.ps1：工作台本地状态（待办、提醒记录、同步设置）的读写与查询。
# 状态目录默认工作项目文件夹下的 data 子目录，可用环境变量 PERSONAL_WORKBENCH_STATE_DIR 覆盖（测试用）。

$script:WbProjectRoot = Split-Path -Parent $PSScriptRoot

function Get-WbStateDir {
    if ($env:PERSONAL_WORKBENCH_STATE_DIR) { return $env:PERSONAL_WORKBENCH_STATE_DIR }
    return (Join-Path $script:WbProjectRoot 'data')
}

function New-WbState {
    return @{
        schemaVersion = 1
        settings      = @{ logRoot = $null; planRoot = $null; syncMinutes = 30; lastSessionDir = $null; lastJsonDir = $null }
        tasks         = @()
        shown         = @{}
        lastSync      = $null
        lastSyncOk    = $null
        lastUpdated   = 0
        syncMessages  = @()
    }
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
        foreach ($p in $Obj.PSObject.Properties) { $h[$p.Name] = ConvertTo-WbHashtable $p.Value }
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
    if ($State['tasks'] -isnot [System.Array]) { $State['tasks'] = @() }
    if ($State['syncMessages'] -isnot [System.Array]) { $State['syncMessages'] = @() }
    if ($null -eq $State['shown'] -or $State['shown'] -isnot [hashtable]) { $State['shown'] = @{} }
    foreach ($t in $State['tasks']) {
        if ($t -isnot [hashtable] -or -not $t['id'] -or -not $t['due']) { throw '待办记录缺少 id 或 due' }
        foreach ($f in 'title', 'kind', 'notes', 'completedAt', 'created', 'lastAutoUpdate', 'autoSync', 'done', 'archived', 'archivedAt', 'binding', 'bake') {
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
    }
    return $State
}

function Load-WbState([string]$Dir) {
    $errors = @()
    foreach ($cand in @(@{ File = (Join-Path $Dir 'state.json'); Backup = $false }, @{ File = (Join-Path $Dir 'state.backup.json'); Backup = $true })) {
        $p = $cand.File
        if (-not [System.IO.File]::Exists($p)) { continue }
        try {
            $raw = [System.IO.File]::ReadAllText($p, [System.Text.Encoding]::UTF8)
            if ($raw.Trim() -eq '') { throw '文件为空' }
            $obj = $raw | ConvertFrom-Json
            $state = Update-WbStateDefaults (ConvertTo-WbHashtable $obj)
            return @{ State = $state; Recovered = $cand.Backup; Source = $p; Errors = $errors }
        } catch { $errors += "$p：$($_.Exception.Message)" }
    }
    return @{ State = (New-WbState); Recovered = $false; Source = $null; Errors = $errors }
}

function Save-WbState([string]$Dir, $State) {
    [void][System.IO.Directory]::CreateDirectory($Dir)
    $main = Join-Path $Dir 'state.json'
    $tmp = Join-Path $Dir 'state.json.tmp'
    $bak = Join-Path $Dir 'state.backup.json'
    $json = ConvertTo-Json -InputObject $State -Depth 10
    [System.IO.File]::WriteAllText($tmp, $json, (New-Object System.Text.UTF8Encoding($false)))
    if ([System.IO.File]::Exists($main)) {
        try { [System.IO.File]::Replace($tmp, $main, $bak, $true) }
        catch {
            Copy-Item -LiteralPath $main -Destination $bak -Force
            [System.IO.File]::Delete($main)
        }
    }
    if ([System.IO.File]::Exists($tmp)) { [System.IO.File]::Move($tmp, $main) }
}

function Get-WbTaskDue($Task) {
    return [System.DateTimeOffset]::Parse([string]$Task['due'], [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind)
}

function Find-WbTask($State, [string]$Id) {
    foreach ($t in @($State['tasks'])) { if ($t['id'] -eq $Id) { return $t } }
    return $null
}

function New-WbTask {
    param(
        [Parameter(Mandatory)][string]$Title,
        [Parameter(Mandatory)][datetimeoffset]$Due,
        [string]$Kind = 'Manual', [string]$Notes = '', $Binding = $null, $Bake = $null,
        [bool]$AutoSync = $false, [datetimeoffset]$Now = [System.DateTimeOffset]::Now
    )
    $source = '手动'
    if ($Kind -eq 'NandEta') { $source = 'NAND 计算' }
    if ($Kind -eq 'Bake') { $source = 'Bake 样品' }
    return @{
        id = [guid]::NewGuid().ToString('N'); title = $Title; due = $Due.ToString('o'); kind = $Kind; notes = $Notes
        done = $false; completedAt = $null; archived = $false; archivedAt = $null; created = $Now.ToString('o')
        binding = $Binding; bake = $Bake
        autoSync = ($AutoSync -and $null -ne $Binding); lastAutoUpdate = $null; source = $source
    }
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

function Get-WbBucket($Task, [datetimeoffset]$Now) {
    if ($Task['done']) { return 'Done' }
    $due = Get-WbTaskDue $Task
    if ($due -le $Now) { return 'Overdue' }
    if ($due.LocalDateTime.Date -eq $Now.LocalDateTime.Date) { return 'Today' }
    $w = Get-WbWeekRange $Now
    if ($due -lt $w.End) { return 'Week' }
    return 'Later'
}

# 输入元素为 @{ Due = <已解析的 DateTimeOffset>; Task = <任务> }，按 Due 升序返回任务数组，
# 避免排序时对同一条任务再次解析 ISO 时间。
function Sort-WbTaskItemsByDue($Items) {
    $ordered = @($Items | Sort-Object { $_.Due })
    $result = [object[]]::new($ordered.Count)
    for ($i = 0; $i -lt $ordered.Count; $i++) { $result[$i] = $ordered[$i].Task }
    return $result
}

function Get-WbTaskViews($State, [datetimeoffset]$Now) {
    $w = Get-WbWeekRange $Now
    $todayDate = $Now.LocalDateTime.Date
    $today = New-Object System.Collections.Generic.List[object]
    $week = New-Object System.Collections.Generic.List[object]
    $overdue = New-Object System.Collections.Generic.List[object]
    $all = New-Object System.Collections.Generic.List[object]
    $active = New-Object System.Collections.Generic.List[object]
    $countToday = 0
    foreach ($t in @($State['tasks'])) {
        if ($t['done'] -or $t['archived']) { continue }
        # 每个任务只解析一次 due，分桶与排序都复用它。
        $due = Get-WbTaskDue $t
        [void]$all.Add($t)
        $item = @{ Due = $due; Task = $t }
        [void]$active.Add($item)
        if ($due -le $Now) {
            [void]$overdue.Add($item)
            if ($due -ge $w.Start) { [void]$week.Add($item) }
        } elseif ($due.LocalDateTime.Date -eq $todayDate) {
            [void]$today.Add($item); [void]$week.Add($item); $countToday++
        } elseif ($due -lt $w.End) {
            [void]$week.Add($item)
        }
    }
    return @{
        Today   = @(Sort-WbTaskItemsByDue $today)
        Week    = @(Sort-WbTaskItemsByDue $week)
        Overdue = @(Sort-WbTaskItemsByDue $overdue)
        All     = @($all.ToArray())
        Active  = @(Sort-WbTaskItemsByDue $active)
        Counts  = @{ Today = $countToday; Week = $week.Count; Overdue = $overdue.Count }
    }
}

function Get-WbDueReminders($State, [datetimeoffset]$Now) {
    $due = @()
    foreach ($t in @($State['tasks'])) {
        if ($t['done']) { continue }
        if ((Get-WbTaskDue $t) -gt $Now) { continue }
        $key = [string]$t['id'] + '|' + [string]$t['due']
        if (-not $State['shown'].ContainsKey($key)) { $due += $t }
    }
    return @($due | Sort-Object { Get-WbTaskDue $_ })
}

function Register-WbShown($State, $Tasks, [datetimeoffset]$Now) {
    foreach ($t in @($Tasks)) { $State['shown'][[string]$t['id'] + '|' + [string]$t['due']] = $Now.ToString('o') }
}
