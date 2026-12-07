# SessionSync.ps1：在统一日志目录中发现新增或续写的 session，并为已绑定的待办重新计算 ETA。
# 只有匹配到绑定测试、进度可信且能得到完整 ETA 时，才改动待办的截止时间；其余情况一律保留原值并给出原因。
# 本文件不修改任何日志或 JSON，也不负责保存状态（由调用方保存）。

function Get-WbPathKey([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return '' }
    $full = $Path.Trim()
    try { $full = [System.IO.Path]::GetFullPath($full) } catch { }
    return $full.TrimEnd('\', '/').ToLowerInvariant()
}

function Invoke-WbSyncScan {
    param(
        [string]$Root,
        [Parameter(Mandatory)]$State,
        [Parameter(Mandatory)][datetimeoffset]$Now,
        [Parameter(Mandatory)][hashtable]$Cache
    )
    $res = @{
        Ok = $true; Message = $null; CheckedAt = $Now.ToString('o')
        Scanned = 0; Changed = 0; Updated = @(); Notes = @(); Candidates = @(); Completed = @()
    }
    if (-not $Root) { $res.Ok = $false; $res.Message = '尚未设置统一日志目录'; return $res }
    if (-not [System.IO.Directory]::Exists($Root)) { $res.Ok = $false; $res.Message = "无法访问统一日志目录：$Root，已保留上次 ETA"; return $res }

    $files = New-Object System.Collections.ArrayList
    try {
        foreach ($f in [System.IO.Directory]::EnumerateFiles($Root, 'session*.dat', [System.IO.SearchOption]::AllDirectories)) { [void]$files.Add($f) }
    } catch { $res.Notes += '部分子目录无法访问：' + $_.Exception.Message }
    $res.Scanned = $files.Count

    $changed = @{}; $parsed = @{}
    foreach ($f in $files) {
        try {
            $fi = [System.IO.FileInfo]::new($f)
            $sig = [string]$fi.Length + '|' + [string]$fi.LastWriteTimeUtc.Ticks
        } catch { continue }
        $k = Get-WbPathKey $f
        if ($Cache.ContainsKey($k) -and $Cache[$k] -eq $sig) { continue }
        try { $sess = Read-WbSession $f } catch { $res.Notes += "无法读取日志：$f"; continue }
        $Cache[$k] = $sig; $parsed[$k] = $sess; $changed[$k] = $true; $res.Changed++
    }

    $boundPaths = @{}
    foreach ($task in @($State['tasks'])) {
        if ($task['kind'] -ne 'NandEta' -or $null -eq $task['binding']) { continue }
        foreach ($seg in @($task['binding']['segments'])) { if ($seg['sessionPath']) { $boundPaths[(Get-WbPathKey ([string]$seg['sessionPath']))] = $true } }
    }
    # 续跑候选：脚本同名且 Die 相同的新文件，需要用户确认后才纳入
    foreach ($k in @($parsed.Keys)) {
        if ($boundPaths.ContainsKey($k)) { continue }
        $sess = $parsed[$k]
        if (-not $sess.Script -or -not $sess.Die) { continue }
        $leaf = [System.IO.Path]::GetFileName($sess.Script)
        foreach ($task in @($State['tasks'])) {
            if ($task['kind'] -ne 'NandEta' -or $null -eq $task['binding'] -or $task['done']) { continue }
            if ($task['binding']['die'] -ne $sess.Die) { continue }
            if ([System.IO.Path]::GetFileName([string]$task['binding']['script']) -ne $leaf) { continue }
            $res.Candidates += @{ TaskId = $task['id']; Path = $sess.Path; Die = $sess.Die }
            $task['binding']['pendingSession'] = $sess.Path
        }
    }

    foreach ($task in @($State['tasks'])) {
        if ($task['kind'] -ne 'NandEta' -or $null -eq $task['binding'] -or $task['done']) { continue }
        $b = $task['binding']
        $title = [string]$task['title']
        $hash = $null
        try { $hash = (Get-FileHash -LiteralPath ([string]$b['planPath']) -Algorithm SHA256).Hash } catch { }
        if ($hash -ne $b['planHash']) {
            $res.Notes += "《$title》：测试 JSON 已变更或不可读，待确认，已保留原 ETA"; $b['pending'] = 'planChanged'; continue
        }
        $touched = $false; $missing = $false
        foreach ($seg in @($b['segments'])) {
            $k = Get-WbPathKey ([string]$seg['sessionPath'])
            if ($changed.ContainsKey($k)) { $touched = $true }
            if (-not [System.IO.File]::Exists([string]$seg['sessionPath'])) { $missing = $true }
        }
        if ($missing) { $res.Notes += "《$title》：绑定的 session 文件不存在，已保留原 ETA"; $b['pending'] = 'missing'; continue }
        if (-not $touched) { continue }

        try {
            $plan = New-WbPlan ([string]$b['planPath'])
            $segs = @()
            foreach ($seg in @($b['segments'])) {
                $k = Get-WbPathKey ([string]$seg['sessionPath'])
                if ($parsed.ContainsKey($k)) { $s = $parsed[$k] } else { $s = Read-WbSession ([string]$seg['sessionPath']) }
                $segPlan = $null
                if ($seg['json']) { $segPlan = New-WbPlan ([string]$seg['json']) }
                $segs += @{ Session = $s; Relation = [string]$seg['relation']; Plan = $segPlan }
            }
            $timing = Get-WbTiming -Plan $plan -Segments $segs -Now $Now.LocalDateTime
        } catch {
            $res.Notes += "《$title》：重新计算失败，已保留原 ETA（$($_.Exception.Message)）"; continue
        }
        $prevLast = [datetime]::MinValue
        if ($b['lastEventTime']) { $prevLast = [datetime]::Parse([string]$b['lastEventTime'], [System.Globalization.CultureInfo]::InvariantCulture) }
        if ($null -eq $timing.LastEventTime -or $timing.LastEventTime -le $prevLast) {
            $res.Notes += "《$title》：没有新的有效进度，已保留原 ETA"; continue
        }
        if ($timing.Status -in @('Done', 'LikelyDone')) {
            $res.Completed += @{ TaskId = $task['id']; Title = $title; Status = $timing.Status; LastEventTime = $timing.LastEventTime.ToString('o') }
            if ($timing.Status -eq 'LikelyDone') {
                $b['pending'] = 'likelyDone'
                $res.Notes += "《$title》：疑似已完成（全部步骤已执行且循环达标，仅最后一步缺完成标记）"
                continue
            }
        }
        if (-not $timing.Complete) {
            $b['pending'] = 'incomplete'
            $res.Notes += "《$title》：新进度尚不能得到完整 ETA（未知：$($timing.Unknown -join '、')），已保留原 ETA"; continue
        }
        if (-not $task['autoSync']) { $res.Notes += "《$title》：自动同步已停用，保留手工设定的截止时间"; continue }
        $task['due'] = ([datetimeoffset]$timing.Eta).ToString('o')
        $task['lastAutoUpdate'] = $Now.ToString('o')
        $b['lastEventTime'] = $timing.LastEventTime.ToString('o')
        $b['eta'] = $task['due']; $b['pending'] = $null
        $res.Updated += $task['id']
    }
    return $res
}
