# SessionSync.ps1：扫描已绑定 session 的新增进度并回写待办 ETA（供后台 runspace 调用）。
# 只有匹配到绑定测试、进度可信且能得到完整 ETA 时，才改动待办的截止时间；其余情况一律保留原值并给出原因。
# 本文件不修改任何日志或 JSON，也不负责保存状态（由调用方保存）。

function Get-WbPathKey([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return '' }
    $full = $Path.Trim()
    try { $full = [System.IO.Path]::GetFullPath($full) } catch { }
    return $full.TrimEnd('\', '/').ToLowerInvariant()
}

function Get-WbBindingExternalWaitMinutes($Binding) {
    if ($null -eq $Binding -or $null -eq $Binding['externalWaitSeconds']) { return 0.0 }
    try { return [Math]::Max(0.0, [double]$Binding['externalWaitSeconds'] / 60.0) } catch { return 0.0 }
}

function Test-WbProvisionalBinding($Binding) {
    return [bool]($null -ne $Binding -and [string]$Binding['etaKind'] -eq 'provisional')
}

function Get-WbSyncPlan([string]$Path, [hashtable]$PlanCache) {
    $key = Get-WbPathKey $Path
    if (-not $PlanCache.ContainsKey($key)) { $PlanCache[$key] = New-WbPlan $Path }
    return $PlanCache[$key]
}

function Get-WbSyncSession([string]$Path, [hashtable]$Parsed) {
    $key = Get-WbPathKey $Path
    if (-not $Parsed.ContainsKey($key)) { $Parsed[$key] = Read-WbSession $Path }
    return $Parsed[$key]
}

function Remove-WbSyncTimingText($Timing) {
    foreach ($segment in (@($Timing.Chain) + @($Timing.PreviousSegments))) {
        if ($null -eq $segment -or $null -eq $segment.Session) { continue }
        if (Get-Command New-WbSessionSummary -ErrorAction SilentlyContinue) {
            $segment.Session = New-WbSessionSummary $segment.Session
        }
        else {
            $summary = @{}
            if ($segment.Session -is [System.Collections.IDictionary]) {
                foreach ($name in $segment.Session.Keys) { $summary[$name] = $segment.Session[$name] }
            }
            else {
                foreach ($property in $segment.Session.PSObject.Properties) { $summary[$property.Name] = $property.Value }
            }
            $summary['Text'] = $null
            $segment.Session = $summary
        }
    }
}

function Test-WbContinuationCandidate {
    param($Task, $Session, [datetimeoffset]$Now, [hashtable]$PlanCache = @{}, [hashtable]$Parsed = @{})

    $result = @{ Ok = $false; Reason = ''; Plan = $null; Timing = $null }
    if ($null -eq $Task -or $null -eq $Task['binding'] -or $Task['done']) { $result.Reason = '待办已完成或缺少绑定'; return $result }
    if ($null -eq $Session) { $result.Reason = 'session 无法读取'; return $result }
    $binding = $Task['binding']
    if ([string]::IsNullOrWhiteSpace([string]$Session.Die) -or [string]$binding['die'] -ne [string]$Session.Die) { $result.Reason = 'Die 不一致'; return $result }
    $boundScript = [System.IO.Path]::GetFileName([string]$binding['script'])
    $candidateScript = [System.IO.Path]::GetFileName([string]$Session.Script)
    if ([string]::IsNullOrWhiteSpace($candidateScript) -or $boundScript -ne $candidateScript) { $result.Reason = '测试脚本不一致'; return $result }
    if ($null -eq $Session.FirstEventTime -or $null -eq $Session.LastEventTime) { $result.Reason = 'session 没有有效首末事件时间'; return $result }

    try { $candidatePlanPath = Find-WbSessionPlanPath $Session ([string]$binding['planPath']) '' } catch { $candidatePlanPath = '' }
    if ([string]::IsNullOrWhiteSpace([string]$candidatePlanPath) -or -not [System.IO.File]::Exists([string]$candidatePlanPath)) { $result.Reason = '找不到候选 session 对应的测试 JSON'; return $result }
    try { $candidatePlan = Get-WbSyncPlan ([string]$candidatePlanPath) $PlanCache } catch { $result.Reason = '候选测试 JSON 无法读取'; return $result }
    if ([string]$candidatePlan.Sha256 -ne [string]$binding['planHash']) { $result.Reason = '候选测试 JSON 与原计划不一致'; return $result }
    $result.Plan = $candidatePlan

    try {
        $index = Get-WbSessionRecords $Session $candidatePlan
    }
    catch { $result.Reason = '候选 session 无法建立步骤索引：' + $_.Exception.Message; return $result }
    if ($null -eq $index -or $null -eq $index.Records -or @($index.Records.Keys).Count -eq 0) { $result.Reason = '候选 session 尚未命中任何计划步骤'; return $result }

    $first = [datetime]$Session.FirstEventTime
    $last = [datetime]$Session.LastEventTime
    if ($last -lt $first) { $result.Reason = '候选 session 的首末事件时间无效'; return $result }
    if ([string]::IsNullOrWhiteSpace([string]$binding['lastEventTime'])) { $result.Reason = '原绑定缺少链尾时间'; return $result }
    try { $previousLast = [datetimeoffset]::Parse([string]$binding['lastEventTime'], [System.Globalization.CultureInfo]::InvariantCulture).LocalDateTime } catch { $result.Reason = '原绑定链尾时间无法解析'; return $result }
    if ($first -lt $previousLast) { $result.Reason = '候选 session 早于现有链尾，不能作为续跑段'; return $result }
    if ($last -gt $Now.LocalDateTime.AddMinutes(5)) { $result.Reason = '候选 session 事件时间晚于当前时间'; return $result }

    try {
        $trialSegments = @()
        foreach ($seg in @($binding['segments'])) {
            $segmentSession = Get-WbSyncSession ([string]$seg['sessionPath']) $Parsed
            $segmentPlan = $null
            if ($seg['json']) { $segmentPlan = Get-WbSyncPlan ([string]$seg['json']) $PlanCache }
            $trialSegments += @{ Session = $segmentSession; Relation = [string]$seg['relation']; Plan = $segmentPlan }
        }
        $trialSegments += @{ Session = $Session; Relation = 'Continue'; Plan = $candidatePlan }
        $timing = Get-WbTiming -Plan $candidatePlan -Segments $trialSegments -Now $Now.LocalDateTime -ExternalWaitMinutes (Get-WbBindingExternalWaitMinutes $binding)
        Remove-WbSyncTimingText $timing
    }
    catch { $result.Reason = '候选 session 试算失败：' + $_.Exception.Message; return $result }

    if (@($timing.Stages | Where-Object { $_.Status -eq 'NeedsConfirm' }).Count -gt 0) { $result.Reason = '候选 session 试算后存在待确认阶段'; return $result }
    $baselineUnknown = 0
    if ($null -ne $binding['unknownStages']) { $baselineUnknown = @($binding['unknownStages']).Count }
    if (@($timing.Unknown).Count -gt $baselineUnknown) { $result.Reason = '候选 session 试算后未知阶段增加'; return $result }

    $result.Ok = $true
    $result.Timing = $timing
    return $result
}

function Invoke-WbSyncScan {
    param(
        [string]$Root,
        [string[]]$Roots,
        [Parameter(Mandatory)]$State,
        [Parameter(Mandatory)][datetimeoffset]$Now,
        [Parameter(Mandatory)][hashtable]$Cache
    )
    $res = @{
        Ok = $true; Message = $null; CheckedAt = $Now.ToString('o')
        Scanned = 0; Changed = 0; Updated = @(); Notes = @(); Candidates = @(); Completed = @(); AutoMerged = @()
        UpdatedCache = $Cache
    }
    $scanRoots = @()
    if ($Roots) { $scanRoots = @($Roots) } elseif ($Root) { $scanRoots = @($Root) }
    $scanRoots = @($scanRoots | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } | Select-Object -Unique)
    if ($scanRoots.Count -eq 0) { $res.Ok = $false; $res.Message = '尚未设置统一日志目录'; return $res }
    $res.Roots = $scanRoots

    $activeTasks = @($State['tasks'] | Where-Object { $_['kind'] -eq 'NandEta' -and -not $_['done'] -and -not $_['archived'] })
    $boundPaths = @{}
    $pendingPaths = @{}
    $activeDieScripts = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($task in $activeTasks) {
        $binding = $task['binding']
        if ($null -eq $binding) { continue }
        foreach ($seg in @($binding['segments'])) {
            if ($seg['sessionPath']) { $boundPaths[(Get-WbPathKey ([string]$seg['sessionPath']))] = $true }
        }
        if ($binding['pendingSession']) { $pendingPaths[(Get-WbPathKey ([string]$binding['pendingSession']))] = $true }
        $leaf = [System.IO.Path]::GetFileName([string]$binding['script'])
        [void]$activeDieScripts.Add(([string]$binding['die'] + '|' + $leaf))
    }
    $files = New-Object System.Collections.ArrayList
    $seenPaths = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $allRootsClean = $true
    $accessible = 0
    foreach ($scanRoot in $scanRoots) {
        if (-not [System.IO.Directory]::Exists($scanRoot)) {
            $allRootsClean = $false
            $res.Ok = $false
            $res.Notes += "无法访问日志目录：$scanRoot（已保留上次 ETA）"
            continue
        }
        try {
            # 即使没有活跃待办，也实际打开根目录以保留权限错误提示。
            $probe = [System.IO.Directory]::EnumerateFileSystemEntries($scanRoot).GetEnumerator()
            try { [void]$probe.MoveNext() } finally { if ($probe -is [System.IDisposable]) { $probe.Dispose() } }
            $accessible++
        }
        catch {
            $allRootsClean = $false
            $res.Ok = $false
            $res.Notes += "无法访问日志目录：$scanRoot（已保留上次 ETA）"
            continue
        }
        if ($activeTasks.Count -eq 0) { continue }
        $stack = New-Object 'System.Collections.Generic.Stack[string]'
        $stack.Push($scanRoot)
        while ($stack.Count -gt 0) {
            $dir = $stack.Pop()
            try {
                foreach ($f in [System.IO.Directory]::EnumerateFiles($dir, 'session*.dat', [System.IO.SearchOption]::TopDirectoryOnly)) {
                    if ($seenPaths.Add((Get-WbPathKey $f))) { [void]$files.Add($f) }
                }
            }
            catch { $allRootsClean = $false; $res.Notes += '部分子目录无法访问：' + $_.Exception.Message }
            try {
                foreach ($sub in [System.IO.Directory]::EnumerateDirectories($dir)) {
                    try {
                        if (([System.IO.File]::GetAttributes($sub) -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
                        $stack.Push($sub)
                    }
                    catch { $allRootsClean = $false; $res.Notes += '部分子目录无法访问：' + $_.Exception.Message }
                }
            }
            catch { $allRootsClean = $false; $res.Notes += '部分子目录无法访问：' + $_.Exception.Message }
        }
    }
    if ($accessible -eq 0) {
        $res.Ok = $false
        $res.Message = '所有日志目录均无法访问，已保留上次 ETA'
        return $res
    }
    if (-not $res.Ok -and -not $res.Message) { $res.Message = '部分日志目录无法访问；已扫描可访问目录' }
    if ($activeTasks.Count -eq 0) { return $res }
    $res.Scanned = $files.Count

    $changed = @{}; $parsed = @{}; $planCache = @{}
    # 无关文件的“已跳过”标记带上活跃待办范围：待办集合变化后会重新判断相关性，避免新待办永远错过已缓存的旧日志。
    $scopeSorted = @($activeDieScripts | Sort-Object)
    $skipScope = '#skip#' + ($scopeSorted -join ';')
    foreach ($f in $files) {
        try { $sig = Get-WbFileSignature -Path $f -ProbeOpenHandle } catch { continue }
        $key = Get-WbPathKey $f
        if ($Cache.ContainsKey($key) -and ($Cache[$key] -eq $sig -or $Cache[$key] -eq ($sig + $skipScope))) { continue }
        try {
            if (-not $boundPaths.ContainsKey($key) -and -not $pendingPaths.ContainsKey($key)) {
                $header = Read-WbSessionHeader $f
                $leaf = [System.IO.Path]::GetFileName([string]$header.Script)
                if (-not $activeDieScripts.Contains(([string]$header.Die + '|' + $leaf))) {
                    $Cache[$key] = $sig + $skipScope
                    continue
                }
            }
            $sess = Get-WbSyncSession $f $parsed
        }
        catch { $res.Notes += "无法读取日志：$f"; continue }
        $Cache[$key] = $sig; $changed[$key] = $true; $res.Changed++
    }

    $taskCandidates = @{}
    $taskCandidateKeys = @{}
    $pathTasks = @{}
    $candidateSessions = @{}
    $candidateErrors = @{}

    function Add-WbCandidate([string]$TaskId, [string]$Path, $Session) {
        $key = Get-WbPathKey $Path
        if (-not $taskCandidates.ContainsKey($TaskId)) {
            $taskCandidates[$TaskId] = New-Object System.Collections.ArrayList
            $taskCandidateKeys[$TaskId] = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        }
        if (-not $pathTasks.ContainsKey($key)) { $pathTasks[$key] = New-Object System.Collections.ArrayList }
        if ($taskCandidateKeys[$TaskId].Add($key)) { [void]$taskCandidates[$TaskId].Add($Path) }
        if (-not $pathTasks[$key].Contains($TaskId)) { [void]$pathTasks[$key].Add($TaskId) }
        $candidateSessions[$key] = $Session
    }

    # 新文件按 Die + 脚本名建立候选关系；最终是否并入由严格校验决定。
    foreach ($key in @($parsed.Keys)) {
        if ($boundPaths.ContainsKey($key)) { continue }
        $sess = $parsed[$key]
        if (-not $sess.Script -or -not $sess.Die) { continue }
        $leaf = [System.IO.Path]::GetFileName($sess.Script)
        foreach ($task in $activeTasks) {
            if ($task['kind'] -ne 'NandEta' -or $null -eq $task['binding'] -or $task['done']) { continue }
            if ([string]$task['binding']['die'] -ne [string]$sess.Die) { continue }
            if ([System.IO.Path]::GetFileName([string]$task['binding']['script']) -ne $leaf) { continue }
            Add-WbCandidate ([string]$task['id']) ([string]$sess.Path) $sess
        }
    }
    # 上次未通过的文件即使签名未变化也要重新检查，避免增量缓存让它永远停留在待确认。
    foreach ($task in $activeTasks) {
        if ($task['kind'] -ne 'NandEta' -or $null -eq $task['binding'] -or $task['done']) { continue }
        $pendingPath = [string]$task['binding']['pendingSession']
        if ([string]::IsNullOrWhiteSpace($pendingPath)) { continue }
        $key = Get-WbPathKey $pendingPath
        if ($boundPaths.ContainsKey($key)) { continue }
        try {
            $sess = Get-WbSyncSession $pendingPath $parsed
            Add-WbCandidate ([string]$task['id']) $pendingPath $sess
        }
        catch { $candidateErrors[[string]$task['id']] = '待确认 session 无法读取：' + $_.Exception.Message }
    }

    foreach ($task in $activeTasks) {
        if ($task['kind'] -ne 'NandEta' -or $null -eq $task['binding'] -or $task['done']) { continue }
        try {
        $b = $task['binding']
        $taskId = [string]$task['id']
        $title = [string]$task['title']
        # 临时 ETA 不写截止时间：历史遗留的临时截止时间在同步时清空，等数据补齐后再由 final 分支写入。
        if ((Test-WbProvisionalBinding $b) -and -not [string]::IsNullOrWhiteSpace([string]$task['due'])) {
            $task['due'] = $null; $b['eta'] = $null; $b['provisionalEta'] = $null
            if (@($res.Updated) -notcontains $taskId) { $res.Updated += $taskId }
            $res.Notes += "《$title》：临时 ETA 不写入截止时间，已清空原临时时间"
        }
        $hash = $null
        try { $hash = (Get-WbSyncPlan ([string]$b['planPath']) $planCache).Sha256 } catch { }
        if ($hash -ne $b['planHash']) {
            $res.Notes += "《$title》：测试 JSON 已变更或不可读，待确认，已保留原 ETA"
            $b['pending'] = 'planChanged'
            continue
        }

        $touched = $false; $missing = $false
        foreach ($seg in @($b['segments'])) {
            $key = Get-WbPathKey ([string]$seg['sessionPath'])
            if ($changed.ContainsKey($key)) { $touched = $true }
            if (-not [System.IO.File]::Exists([string]$seg['sessionPath'])) { $missing = $true }
        }
        if ($missing) {
            $res.Notes += "《$title》：绑定的 session 文件不存在，已保留原 ETA"
            $b['pending'] = 'missing'
            continue
        }

        $segments = @($b['segments'])
        if ($b['pendingSession'] -and $boundPaths.ContainsKey((Get-WbPathKey ([string]$b['pendingSession'])))) { $b['pendingSession'] = $null }
        $candidatePaths = @()
        if ($taskCandidates.ContainsKey($taskId)) { $candidatePaths = @($taskCandidates[$taskId]) }
        if ($candidatePaths.Count -gt 1) {
            $b['pending'] = 'needsConfirm'; $b['pendingSession'] = [string]$candidatePaths[0]
            $reason = '发现多个同 Die、同脚本的候选 session，需人工确认'
            $res.Candidates += @{ TaskId = $taskId; Path = [string]$candidatePaths[0]; Die = [string]$b['die']; Reason = $reason }
            $res.Notes += "《$title》：$reason，已保留原 ETA"
            continue
        }
        if ($candidatePaths.Count -eq 1) {
            $candidatePath = [string]$candidatePaths[0]
            $candidateKey = Get-WbPathKey $candidatePath
            if (@($pathTasks[$candidateKey]).Count -ne 1) {
                $reason = '候选 session 同时匹配多个待办，需人工确认'
                $b['pending'] = 'needsConfirm'; $b['pendingSession'] = $candidatePath
                $res.Candidates += @{ TaskId = $taskId; Path = $candidatePath; Die = [string]$b['die']; Reason = $reason }
                $res.Notes += "《$title》：$reason，已保留原 ETA"
                continue
            }
            if ($candidateErrors.ContainsKey($taskId)) {
                $reason = [string]$candidateErrors[$taskId]
                $b['pending'] = 'needsConfirm'; $b['pendingSession'] = $candidatePath
                $res.Candidates += @{ TaskId = $taskId; Path = $candidatePath; Die = [string]$b['die']; Reason = $reason }
                $res.Notes += "《$title》：$reason，已保留原 ETA"
                continue
            }
            $candidate = Test-WbContinuationCandidate -Task $task -Session $candidateSessions[$candidateKey] -Now $Now -PlanCache $planCache -Parsed $parsed
            if (-not $candidate.Ok) {
                $reason = [string]$candidate.Reason
                $b['pending'] = 'needsConfirm'; $b['pendingSession'] = $candidatePath
                $res.Candidates += @{ TaskId = $taskId; Path = $candidatePath; Die = [string]$b['die']; Reason = $reason }
                $res.Notes += "《$title》：候选 session 未通过校验（$reason），已保留原 ETA"
                continue
            }
            $segments += @{ sessionPath = $candidatePath; relation = 'Continue'; json = [string]$candidate.Plan.Path }
            $b['segments'] = $segments
            $b['pendingSession'] = $null
            $boundPaths[$candidateKey] = $true
            $touched = $true
            $res.AutoMerged += @{ TaskId = $taskId; Path = $candidatePath; Die = [string]$b['die'] }
            $res.Notes += "《$title》：已自动并入同 Die、同计划的续跑 session：$candidatePath"
        }
        elseif ($candidateErrors.ContainsKey($taskId)) {
            $reason = [string]$candidateErrors[$taskId]
            $b['pending'] = 'needsConfirm'
            $res.Notes += "《$title》：$reason，已保留原 ETA"
            continue
        }

        if (-not $touched) { continue }

        try {
            $plan = Get-WbSyncPlan ([string]$b['planPath']) $planCache
            $timingSegments = @()
            foreach ($seg in @($segments)) {
                $s = Get-WbSyncSession ([string]$seg['sessionPath']) $parsed
                $segPlan = $null
                if ($seg['json']) { $segPlan = Get-WbSyncPlan ([string]$seg['json']) $planCache }
                $timingSegments += @{ Session = $s; Relation = [string]$seg['relation']; Plan = $segPlan }
            }
            $timing = Get-WbTiming -Plan $plan -Segments $timingSegments -Now $Now.LocalDateTime -ExternalWaitMinutes (Get-WbBindingExternalWaitMinutes $b)
            Remove-WbSyncTimingText $timing
        }
        catch {
            $res.Notes += "《$title》：重新计算失败，已保留原 ETA（$($_.Exception.Message)）"
            continue
        }

        $prevLast = [datetime]::MinValue
        if ($b['lastEventTime']) { $prevLast = [datetime]::Parse([string]$b['lastEventTime'], [System.Globalization.CultureInfo]::InvariantCulture) }
        if ($null -eq $timing.LastEventTime -or $timing.LastEventTime -le $prevLast) {
            $res.Notes += "《$title》：没有新的有效进度，已保留原 ETA"
            continue
        }
        if ($timing.Status -in @('Done', 'LikelyDone')) {
            $res.Completed += @{ TaskId = $taskId; Title = $title; Status = $timing.Status; LastEventTime = $timing.LastEventTime.ToString('o') }
            if ($timing.Status -eq 'LikelyDone') {
                $b['pending'] = 'likelyDone'
                $res.Notes += "《$title》：疑似已完成（全部步骤已执行且循环达标，仅最后一步缺完成标记）"
                continue
            }
        }

        $provisional = [bool]($timing.Status -eq 'Partial' -and $null -ne $timing.ProvisionalEta)
        if (-not $timing.Complete -and -not $provisional) {
            $b['pending'] = 'incomplete'
            $res.Notes += "《$title》：新进度尚不能得到 ETA（未知：$($timing.Unknown -join '、')），已保留原截止时间"
            continue
        }
        if (-not $task['autoSync']) {
            $b['pending'] = $(if ($timing.Complete) { $null } else { 'incomplete' })
            # 之前没有截止时间（临时 ETA）时，数据补齐后必须写入，否则永远不会被计入统计。
            if ($timing.Complete -and [string]::IsNullOrWhiteSpace([string]$task['due'])) {
                $task['due'] = ([datetimeoffset]$timing.Eta).ToString('o')
                $b['eta'] = $task['due']; $b['etaKind'] = 'final'; $b['provisionalEta'] = $null; $b['unknownStages'] = @()
                $task['lastAutoUpdate'] = $Now.ToString('o')
                $b['lastEventTime'] = $timing.LastEventTime.ToString('o')
                $b['knownSeconds'] = [double]$timing.KnownSeconds
                $b['externalWaitSeconds'] = [double]$timing.ExternalWaitSeconds
                if (@($res.Updated) -notcontains $taskId) { $res.Updated += $taskId }
                $res.Notes += "《$title》：数据已补齐，已写入截止时间"
                continue
            }
            $res.Notes += "《$title》：自动同步已停用，保留手工设定的截止时间"
            continue
        }

        if ($timing.Complete) {
            $task['due'] = ([datetimeoffset]$timing.Eta).ToString('o')
            $b['eta'] = $task['due']; $b['etaKind'] = 'final'; $b['provisionalEta'] = $null
            $b['unknownStages'] = @(); $b['pending'] = $null
        }
        elseif (Test-WbProvisionalBinding $b) {
            # 临时 ETA 只记录未知阶段，不写截止时间；等数据补齐后由 final 分支写入。
            $task['due'] = $null
            $b['eta'] = $null; $b['etaKind'] = 'provisional'; $b['provisionalEta'] = $null
            $b['unknownStages'] = @($timing.Unknown); $b['pending'] = 'incomplete'
        }
        else {
            # 已有最终 ETA 时不降级为只包含已知阶段的临时时间。
            $b['pending'] = 'incomplete'
            $res.Notes += "《$title》：新进度仍缺少未知阶段（$($timing.Unknown -join '、')），保留原最终 ETA"
            continue
        }
        $task['lastAutoUpdate'] = $Now.ToString('o')
        $b['lastEventTime'] = $timing.LastEventTime.ToString('o')
        $b['knownSeconds'] = [double]$timing.KnownSeconds
        $b['externalWaitSeconds'] = [double]$timing.ExternalWaitSeconds
        if (@($res.Updated) -notcontains $taskId) { $res.Updated += $taskId }
        }
        finally {
            $timing = $null; $timingSegments = $null; $s = $null; $candidate = $null
        }
    }
    $candidateSessions.Clear()
    $parsed.Clear()
    $sess = $null
    if ($allRootsClean) {
        foreach ($key in @($Cache.Keys)) {
            if (-not $seenPaths.Contains([string]$key)) { $Cache.Remove($key) }
        }
    }
    return $res
}
