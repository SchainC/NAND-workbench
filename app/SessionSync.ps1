# SessionSync.ps1：扫描已绑定 session 的新增进度并回写待办 ETA（供后台 runspace 调用）。
# 只有匹配到绑定测试、进度可信且能得到完整 ETA 时，才改动待办的截止时间；其余情况一律保留原值并给出原因。
# 本文件不修改任何日志或 JSON，也不负责保存状态（由调用方保存）。

function Get-WbPathKey([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return '' }
    $full = $Path.Trim()
    try { $full = [System.IO.Path]::GetFullPath($full) } catch { }
    return $full.TrimEnd('\', '/').ToLowerInvariant()
}

function Get-WbScriptLeaf([string]$Path) {
    try { return [System.IO.Path]::GetFileName($Path) } catch { return '' }
}

function Get-WbSyncInputFingerprint($State, [string[]]$Roots, [string]$StateDir) {
    # 格式显式固定，避免 hashtable 枚举顺序或与本轮无关的 UI 字段扰动门槛。
    $sources = @(foreach ($source in @($State.settings.sessionSources)) {
        if ($null -eq $source) { continue }
        [ordered]@{ id = [string]$source.id; name = [string]$source.name; uncRoot = [string]$source.uncRoot; enabled = [bool]$source.enabled; sameDirJson = [bool]$source.sameDirJson; user = [string]$source.user }
    })
    $tasks = @(foreach ($task in @($State.tasks)) {
        if ($task.kind -ne 'NandEta' -or $null -eq $task.binding) { continue }
        $b = $task.binding
        $segments = @(foreach ($seg in @($b.segments)) {
            if ($null -eq $seg) { [ordered]@{ invalid = $true }; continue }
            [ordered]@{ sessionPath = [string]$seg.sessionPath; relation = [string]$seg.relation; json = [string]$seg.json }
        })
        [ordered]@{
            id = [string]$task.id; title = [string]$task.title; due = [string]$task.due; done = [bool]$task.done; archived = [bool]$task.archived; autoSync = [bool]$task.autoSync
            die = [string]$b.die; script = [string]$b.script; planPath = [string]$b.planPath; planHash = [string]$b.planHash; segments = $segments
            lastEventTime = [string]$b.lastEventTime; pending = [string]$b.pending; pendingSession = [string]$b.pendingSession; pendingConflict = [bool]$b.pendingConflict
            etaKind = [string]$b.etaKind; unknownStages = @($b.unknownStages); externalWaitSeconds = $b.externalWaitSeconds
        }
    })
    $json = ConvertTo-Json -InputObject ([ordered]@{ timingVersion = 3; stateDir = (Get-WbPathKey $StateDir); roots = @($Roots); sources = $sources; tasks = $tasks }) -Depth 8 -Compress
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return [System.BitConverter]::ToString($sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($json))) }
    finally { $sha.Dispose() }
}

function Get-WbBindingExternalWaitMinutes($Binding) {
    if ($null -eq $Binding -or $null -eq $Binding['externalWaitSeconds']) { return 0.0 }
    try { return [Math]::Max(0.0, [double]$Binding['externalWaitSeconds'] / 60.0) } catch { return 0.0 }
}

function Test-WbProvisionalBinding($Binding) {
    return [bool]($null -ne $Binding -and [string]$Binding['etaKind'] -eq 'provisional')
}

# 只在本轮共用，按长度/UTC mtime 检查失效。哈希及计划使用同一份字节，
# 读取失败不当作成功命中；下次调用/扫描可以在文件恢复后重试。
function Get-WbSyncPlanEntry([string]$Path, [hashtable]$PlanCache, [switch]$Parse) {
    $key = Get-WbPathKey $Path
    if (-not $key) { throw '没有测试 JSON 路径' }
    $sig = Get-WbFileSignature -Path $Path
    $entry = $PlanCache[$key]
    if ($null -eq $entry -or $entry.Signature -ne $sig) {
        $bytes = [System.IO.File]::ReadAllBytes($Path)
        if ($sig -ne (Get-WbFileSignature -Path $Path)) { throw "读取期间测试 JSON 已变化：$Path" }
        $entry = @{ Signature = $sig; Sha256 = Get-WbBytesSha $bytes; Bytes = $bytes; Plan = $null }
        $PlanCache[$key] = $entry
    }
    if ($Parse -and $null -eq $entry.Plan) {
        try { $entry.Plan = New-WbPlan -Path $Path -Bytes $entry.Bytes -Sha256 $entry.Sha256 }
        catch { [void]$PlanCache.Remove($key); throw }
        $entry.Bytes = $null
    }
    return $entry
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
    $boundScript = Get-WbScriptLeaf ([string]$binding['script'])
    $candidateScript = Get-WbScriptLeaf ([string]$Session.Script)
    if ([string]::IsNullOrWhiteSpace($candidateScript) -or $boundScript -ne $candidateScript) { $result.Reason = '测试脚本不一致'; return $result }
    if ($null -eq $Session.FirstEventTime -or $null -eq $Session.LastEventTime) { $result.Reason = 'session 没有有效首末事件时间'; return $result }

    try { $candidatePlanPath = Find-WbSessionPlanPath $Session ([string]$binding['planPath']) '' } catch { $candidatePlanPath = '' }
    if ([string]::IsNullOrWhiteSpace([string]$candidatePlanPath) -or -not [System.IO.File]::Exists([string]$candidatePlanPath)) { $result.Reason = '找不到候选 session 对应的测试 JSON'; return $result }
    try { $candidatePlan = (Get-WbSyncPlanEntry ([string]$candidatePlanPath) $PlanCache -Parse).Plan } catch { $result.Reason = '候选测试 JSON 无法读取'; return $result }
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
            $previousSession = Get-WbSyncSession ([string]$seg['sessionPath']) $Parsed
            $segmentPlan = $null
            if ($seg['json']) { $segmentPlan = (Get-WbSyncPlanEntry ([string]$seg['json']) $PlanCache -Parse).Plan }
            $trialSegments += @{ Session = $previousSession; Relation = [string]$seg['relation']; Plan = $segmentPlan }
        }
        $trialSegments += @{ Session = $Session; Relation = 'Continue'; Plan = $candidatePlan }
        $timing = Get-WbTiming -Plan $candidatePlan -Segments $trialSegments -Now $Now.LocalDateTime -ExternalWaitMinutes (Get-WbBindingExternalWaitMinutes $binding)
        Remove-WbSyncTimingText $timing
        if ($timing.ParseTrusted -eq $false) { $result.Reason = '候选 session 含无效日志字段'; return $result }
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

    $boundPaths = @{}; $activePaths = @{}; $chainTails = @{}
    $activeTasks = New-Object 'System.Collections.Generic.List[object]'
    $bindingsByDie = @{}
    foreach ($task in @($State['tasks'])) {
        if ($task['kind'] -ne 'NandEta' -or $null -eq $task['binding']) { continue }
        $b = $task['binding']
        $invalidSegment = $false
        foreach ($seg in @($b['segments'])) {
            if ($null -eq $seg -or [string]::IsNullOrWhiteSpace([string]$seg['sessionPath'])) { $invalidSegment = $true; continue }
            $key = Get-WbPathKey ([string]$seg['sessionPath'])
            if (-not $key) { continue }
            $boundPaths[$key] = $true
            if (-not $task['done']) { $activePaths[$key] = $true }
        }
        if ($task['done']) { continue }
        if ($invalidSegment) {
            $b['pending'] = 'needsConfirm'
            $res.Notes += "《$([string]$task['title'])》：绑定 session 记录无效，已保留原 ETA并待确认"
            continue
        }
        $activeTasks.Add($task)
        if ($b.lastEventTime) {
            try { $chainTails[[string]$task.id] = [datetimeoffset]::Parse([string]$b.lastEventTime, [System.Globalization.CultureInfo]::InvariantCulture).LocalDateTime } catch { }
        }
        $die = [string]$b['die']; $leaf = Get-WbScriptLeaf ([string]$b['script'])
        if (-not $die -or -not $leaf) { continue }
        if (-not $bindingsByDie.ContainsKey($die)) { $bindingsByDie[$die] = @{} }
        if (-not $bindingsByDie[$die].ContainsKey($leaf)) { $bindingsByDie[$die][$leaf] = New-Object 'System.Collections.Generic.List[string]' }
        $bindingsByDie[$die][$leaf].Add([string]$task['id'])
    }
    $rootsDomain = ConvertTo-Json -InputObject @($scanRoots) -Compress
    $bindingDomain = Get-WbSyncInputFingerprint -State $State -Roots $scanRoots
    $headers = @{}; $analyzed = @{}
    if ($Cache['rootsDomain'] -ceq $rootsDomain) {
        if ($Cache['headers'] -is [hashtable]) { $headers = $Cache['headers'].Clone() }
        if ($Cache['bindingDomain'] -ceq $bindingDomain -and $Cache['analyzed'] -is [hashtable]) { $analyzed = $Cache['analyzed'].Clone() }
    }
    $files = New-Object 'System.Collections.Generic.List[string]'
    $fileKeys = @{}
    $accessible = 0; $enumerationComplete = $true
    foreach ($scanRoot in $scanRoots) {
        if (-not [System.IO.Directory]::Exists($scanRoot)) {
            $res.Ok = $false; $enumerationComplete = $false
            $res.Notes += "无法访问日志目录：$scanRoot（已保留上次 ETA）"
            continue
        }
        try {
            $probe = [System.IO.Directory]::EnumerateFileSystemEntries($scanRoot).GetEnumerator()
            try { [void]$probe.MoveNext() } finally { if ($probe -is [System.IDisposable]) { $probe.Dispose() } }
            $accessible++
        } catch {
            $enumerationComplete = $false; $res.Ok = $false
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
                    $key = Get-WbPathKey $f
                    if (-not $fileKeys.ContainsKey($key)) { $fileKeys[$key] = $true; $files.Add($f) }
                }
            } catch {
                $enumerationComplete = $false; $res.Notes += '部分子目录无法访问：' + $_.Exception.Message
            }
            try {
                foreach ($sub in [System.IO.Directory]::EnumerateDirectories($dir)) {
                    try {
                        if (([System.IO.File]::GetAttributes($sub) -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
                        $stack.Push($sub)
                    } catch {
                        $enumerationComplete = $false; $res.Notes += '部分子目录无法访问：' + $_.Exception.Message
                    }
                }
            } catch {
                $enumerationComplete = $false; $res.Notes += '部分子目录无法访问：' + $_.Exception.Message
            }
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

    $taskCandidates = @{}; $pathTasks = @{}
    function Add-WbCandidate([string]$TaskId, [string]$Path, [string]$Key) {
        if (-not $taskCandidates.ContainsKey($TaskId)) { $taskCandidates[$TaskId] = [ordered]@{} }
        if (-not $pathTasks.ContainsKey($Key)) { $pathTasks[$Key] = @{} }
        $taskCandidates[$TaskId][$Key] = $Path
        $pathTasks[$Key][$TaskId] = $true
    }
    foreach ($task in $activeTasks) {
        $pendingPath = [string]$task['binding']['pendingSession']
        $key = Get-WbPathKey $pendingPath
        if (-not $key -or $boundPaths.ContainsKey($key)) { continue }
        Add-WbCandidate ([string]$task['id']) $pendingPath $key
    }

    $changed = @{}; $retry = @{}; $planCache = @{}; $candidateCoverageComplete = $enumerationComplete
    foreach ($f in $files) {
        $key = Get-WbPathKey $f
        if ($boundPaths.ContainsKey($key)) {
            if (-not $activePaths.ContainsKey($key)) { continue }
            try { $sig = Get-WbFileSignature -Path $f -ProbeOpenHandle }
            catch { [void]$analyzed.Remove($key); continue }
            if ($analyzed[$key] -ne $sig) { $changed[$key] = $sig; $res.Changed++ }
            continue
        }
        # 已待确认的路径不依赖头筛；头元数据仅用于判断是否还匹配别的绑定。
        # 普通历史文件只读头，且签名不额外探查尾部；真正验证候选时始终重读全文。
        if ($bindingsByDie.Count -eq 0) { continue }
        try {
            $sig = Get-WbFileSignature -Path $f
            $entry = $headers[$key]
            if ($null -eq $entry -or $entry.Signature -ne $sig) {
                $head = Read-WbSessionHeader $f
                $entry = @{ Signature = $sig; Die = [string]$head.Die; Leaf = (Get-WbScriptLeaf ([string]$head.Script)); FirstEventTime = $head.FirstEventTime }
                $headers[$key] = $entry; $res.Changed++
            }
        } catch {
            [void]$headers.Remove($key)
            $candidateCoverageComplete = $false
            $res.Notes += "无法读取日志头：$f"
            continue
        }
        # 每轮按当前绑定重建关系，不能把歧义中的第二条路径或新绑定的历史候选消耗掉。
        $byScript = $bindingsByDie[$entry.Die]
        if ($null -ne $byScript -and $byScript.ContainsKey($entry.Leaf)) {
            foreach ($taskId in $byScript[$entry.Leaf]) {
                # 确知首条记录早于链尾的历史文件不能妨碍正常续跑；未知时间仍走严格校验。
                if ($null -ne $entry.FirstEventTime -and $null -ne $chainTails[$taskId] -and $entry.FirstEventTime -lt $chainTails[$taskId]) { continue }
                Add-WbCandidate $taskId $f $key
            }
        }
    }
    if ($enumerationComplete) {
        foreach ($key in @($headers.Keys)) { if (-not $fileKeys.ContainsKey($key) -or $boundPaths.ContainsKey($key)) { [void]$headers.Remove($key) } }
        foreach ($key in @($analyzed.Keys)) { if (-not $fileKeys.ContainsKey($key) -or -not $activePaths.ContainsKey($key)) { [void]$analyzed.Remove($key) } }
    }

    foreach ($task in $activeTasks) {
        # session 全文只在本待办内复用：每项待办开始时换一张新表，上一项的正文即可回收，
        # 避免整轮扫描期间所有绑定 session 的正文同时驻留内存（代价是跨待办共享的同一路径会重读一次）。
        $parsed = @{}
        # 跳过本待办的重算时，不确认其绑定文件的新签名（同一路径可能被多项待办共享）。
        $taskChanged = @()
        foreach ($seg in @($task['binding']['segments'])) {
            $key = Get-WbPathKey ([string]$seg['sessionPath'])
            if ($changed.ContainsKey($key)) { $taskChanged += $key; $retry[$key] = 1 + [int]$retry[$key] }
        }
        $b = $task['binding']
        $taskId = [string]$task['id']
        $title = [string]$task['title']
        $prevLast = [datetime]::MinValue
        $lastEventText = [string]$b['lastEventTime']
        if (-not [string]::IsNullOrWhiteSpace($lastEventText)) {
            $prevLastOffset = [datetimeoffset]::MinValue
            if (-not [datetimeoffset]::TryParse($lastEventText, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::None, [ref]$prevLastOffset)) {
                $b['pending'] = 'needsConfirm'
                $res.Notes += "《$title》：原绑定的最后记录时间无效，已保留原任务并待确认"
                continue
            }
            $prevLast = $prevLastOffset.LocalDateTime
        }
        $candidatePaths = @()
        if ($taskCandidates.ContainsKey($taskId)) { $candidatePaths = @($taskCandidates[$taskId].Values) }
        $hasConflict = ($candidatePaths.Count -gt 1)
        if ($candidatePaths.Count -eq 1) { $hasConflict = ($pathTasks[(Get-WbPathKey ([string]$candidatePaths[0]))].Count -gt 1) }
        if ($hasConflict) { $b['pendingConflict'] = $true }
        $hash = $null
        try { $hash = (Get-WbSyncPlanEntry ([string]$b['planPath']) $planCache).Sha256 } catch { }
        if ($hash -ne $b['planHash']) {
            $res.Notes += "《$title》：测试 JSON 已变更或不可读，待确认，已保留原 ETA"
            $b['pending'] = 'planChanged'
            continue
        }

        $touched = ($taskChanged.Count -gt 0 -or $b['pending'] -in @('planChanged', 'missing')); $missing = $false
        foreach ($seg in @($b['segments'])) {
            if (-not [System.IO.File]::Exists([string]$seg['sessionPath'])) { $missing = $true }
        }
        if ($missing) {
            $res.Notes += "《$title》：绑定的 session 文件不存在，已保留原 ETA"
            $b['pending'] = 'missing'
            continue
        }

        $segments = @($b['segments'])
        $originalSegments = @($segments)
        if ($b['pendingSession'] -and $boundPaths.ContainsKey((Get-WbPathKey ([string]$b['pendingSession'])))) { $b['pendingSession'] = $null }
        if (-not $candidateCoverageComplete -and ($b['pendingConflict'] -or $b['pending'] -eq 'needsConfirm')) {
            # 目录或日志头暂不可读，不能据此把已知歧义降成唯一候选；重启后也依赖持久标记。
            if (-not $hasConflict) {
                $res.Notes += "《$title》：候选目录或日志暂不完整，保留上次待确认状态"
                continue
            }
        } elseif (-not $hasConflict -and $b['pendingConflict']) { $b['pendingConflict'] = $false }
        if (-not $candidateCoverageComplete -and $candidatePaths.Count -gt 0 -and -not $hasConflict) {
            # 第一次看到的唯一候选也不能自动并链：缺根/读头失败意味着可能还有竞争者。
            # 留待下一轮完整覆盖后重算；已绑定段的进度计算仍可继续。
            $res.Notes += "《$title》：候选覆盖不完整，暂不自动并入新 session；目录恢复后将重试"
            $candidatePaths = @()
        }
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
            if ($pathTasks[$candidateKey].Count -ne 1) {
                $reason = '候选 session 同时匹配多个待办，需人工确认'
                $b['pending'] = 'needsConfirm'; $b['pendingSession'] = $candidatePath
                $res.Candidates += @{ TaskId = $taskId; Path = $candidatePath; Die = [string]$b['die']; Reason = $reason }
                $res.Notes += "《$title》：$reason，已保留原 ETA"
                continue
            }
            try {
                $session = Get-WbSyncSession $candidatePath $parsed
                $candidate = Test-WbContinuationCandidate -Task $task -Session $session -Now $Now -PlanCache $planCache -Parsed $parsed
            } catch { $candidate = @{ Ok = $false; Reason = '待确认 session 无法读取：' + $_.Exception.Message } }
            finally { $session = $null }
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

        if (-not $touched) { continue }

        $timing = $null
        if ($candidatePaths.Count -eq 1) { $timing = $candidate.Timing }
        else {
            try {
                $plan = (Get-WbSyncPlanEntry ([string]$b['planPath']) $planCache -Parse).Plan
                if ($plan.Sha256 -ne $b['planHash']) { throw '测试 JSON 在扫描期间已变化' }
                $timingSegments = @()
                foreach ($seg in @($segments)) {
                    $s = Get-WbSyncSession ([string]$seg['sessionPath']) $parsed
                    $segPlan = $null
                    if ($seg['json']) { $segPlan = (Get-WbSyncPlanEntry ([string]$seg['json']) $PlanCache -Parse).Plan }
                    $timingSegments += @{ Session = $s; Relation = [string]$seg['relation']; Plan = $segPlan }
                }
                $timing = Get-WbTiming -Plan $plan -Segments $timingSegments -Now $Now.LocalDateTime -ExternalWaitMinutes (Get-WbBindingExternalWaitMinutes $b)
                Remove-WbSyncTimingText $timing
            }
            catch {
                $res.Notes += "《$title》：重新计算失败，已保留原 ETA（$($_.Exception.Message)）"
                continue
            }
            finally { $s = $null; $timingSegments = $null }
        }
        if ($timing.ParseTrusted -eq $false) {
            $b['segments'] = $originalSegments
            $b['pending'] = 'needsConfirm'
            if ($candidatePaths.Count -eq 1) { $b['pendingSession'] = [string]$candidatePaths[0] }
            $res.AutoMerged = @($res.AutoMerged | Where-Object { [string]$_.TaskId -ne $taskId })
            foreach ($d in @($timing.ParseDiagnostics)) { $res.Notes += "《$title》：日志字段无效，已保留原 ETA（$d）" }
            if (@($timing.ParseDiagnostics).Count -eq 0) { $res.Notes += "《$title》：日志字段无效，已保留原 ETA并待确认" }
            continue
        }
        foreach ($key in $taskChanged) { $retry[$key]-- }
        if ($b['pending'] -in @('planChanged', 'missing')) { $b['pending'] = $null }
        if ($b['pending'] -eq 'needsConfirm' -and -not $b['pendingSession'] -and -not $b['pendingConflict']) { $b['pending'] = $null }

        # 临时 ETA 不写截止时间：仅在这轮日志解析可信后清理历史遗留值。
        if ((Test-WbProvisionalBinding $b) -and -not [string]::IsNullOrWhiteSpace([string]$task['due'])) {
            $task['due'] = $null; $b['eta'] = $null; $b['provisionalEta'] = $null
            if (@($res.Updated) -notcontains $taskId) { $res.Updated += $taskId }
            $res.Notes += "《$title》：临时 ETA 不写入截止时间，已清空原临时时间"
        }
        # 算法升级后允许已绑定的自动任务用同一条日志重新计算一次，仍拒绝时间倒退。
        $previousVersion = 0
        [void][int]::TryParse([string]$b['timingVersion'], [ref]$previousVersion)
        $upgrade = $task['autoSync'] -and $previousVersion -lt $timing.TimingVersion
        if ($null -eq $timing.LastEventTime -or $timing.LastEventTime -lt $prevLast -or ($timing.LastEventTime -eq $prevLast -and -not $upgrade)) {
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
                $b['timingVersion'] = $timing.TimingVersion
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
        $b['timingVersion'] = $timing.TimingVersion
        $b['lastEventTime'] = $timing.LastEventTime.ToString('o')
        $b['knownSeconds'] = [double]$timing.KnownSeconds
        $b['externalWaitSeconds'] = [double]$timing.ExternalWaitSeconds
        if (@($res.Updated) -notcontains $taskId) { $res.Updated += $taskId }
    }
    $parsed = $null
    foreach ($key in $changed.Keys) {
        if ($retry[$key] -eq 0) { $analyzed[$key] = $changed[$key] }
        else { [void]$analyzed.Remove($key) }
    }
    $Cache['rootsDomain'] = $rootsDomain
    $Cache['bindingDomain'] = $bindingDomain
    $Cache['analyzed'] = $analyzed
    $Cache['headers'] = $headers
    return $res
}

# 签名缓存落盘：只保存可按文件签名失效的轻量元数据（已分析签名、session 头信息），绝不写入 session 正文。
# 恢复后是否命中仍由 Invoke-WbSyncScan 的 rootsDomain / bindingDomain 与逐文件签名比对决定，
# 因此磁盘上的旧缓存不会让扫描跳过任何应当重算的 session。
function Save-WbSyncCache {
    param(
        [Parameter(Mandatory)][string]$Dir,
        $Cache,
        [string]$Scope = ''
    )
    if ([string]::IsNullOrWhiteSpace($Dir) -or $Cache -isnot [System.Collections.IDictionary]) { return $false }
    $analyzed = $Cache['analyzed']; $headers = $Cache['headers']
    $hasAnalyzed = ($analyzed -is [System.Collections.IDictionary])
    $hasHeaders = ($headers -is [System.Collections.IDictionary])
    if (-not $hasAnalyzed -and -not $hasHeaders) { return $false }
    $data = [ordered]@{
        version       = 3
        scope         = [string]$Scope
        rootsDomain   = [string]$Cache['rootsDomain']
        bindingDomain = [string]$Cache['bindingDomain']
        analyzed      = [ordered]@{}
        headers       = [ordered]@{}
    }
    if ($hasAnalyzed) {
        foreach ($key in @($analyzed.Keys)) { $data['analyzed'][[string]$key] = [string]$analyzed[$key] }
    }
    if ($hasHeaders) {
        foreach ($key in @($headers.Keys)) {
            $entry = $headers[$key]
            if ($null -eq $entry) { continue }
            $isDict = ($entry -is [System.Collections.IDictionary])
            $first = $(if ($isDict) { $entry['FirstEventTime'] } else { $entry.FirstEventTime })
            $firstText = ''
            if ($first -is [datetime]) { $firstText = ([datetime]$first).ToString('o', [System.Globalization.CultureInfo]::InvariantCulture) }
            elseif ($null -ne $first) { $firstText = [string]$first }
            $item = [ordered]@{
                Signature      = [string]$(if ($isDict) { $entry['Signature'] } else { $entry.Signature })
                Die            = [string]$(if ($isDict) { $entry['Die'] } else { $entry.Die })
                Leaf           = [string]$(if ($isDict) { $entry['Leaf'] } else { $entry.Leaf })
                FirstEventTime = $firstText
            }
            $data['headers'][[string]$key] = $item
        }
    }
    $json = ConvertTo-Json -InputObject $data -Depth 6 -Compress
    [void][System.IO.Directory]::CreateDirectory($Dir)
    $target = Join-Path $Dir 'sync-cache.json'
    $tmp = $target + '.tmp'
    [System.IO.File]::WriteAllText($tmp, $json, (New-Object System.Text.UTF8Encoding($false)))
    Move-Item -LiteralPath $tmp -Destination $target -Force
    return $true
}

function Load-WbSyncCache {
    param([Parameter(Mandatory)][string]$Dir)
    if ([string]::IsNullOrWhiteSpace($Dir)) { return $null }
    $target = Join-Path $Dir 'sync-cache.json'
    if (-not [System.IO.File]::Exists($target)) { return $null }
    $raw = [System.IO.File]::ReadAllText($target, [System.Text.Encoding]::UTF8)
    if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
    $data = $raw | ConvertFrom-Json
    if ($null -eq $data) { return $null }
    $version = 0
    try { $version = [int]$data.version } catch { $version = 0 }
    if ($version -ne 3) { return $null }
    $analyzed = @{}
    if ($null -ne $data.analyzed) {
        foreach ($p in $data.analyzed.PSObject.Properties) { $analyzed[[string]$p.Name] = [string]$p.Value }
    }
    $headers = @{}
    if ($null -ne $data.headers) {
        foreach ($p in $data.headers.PSObject.Properties) {
            $item = $p.Value
            if ($null -eq $item) { continue }
            # ConvertFrom-Json 可能已把 ISO 时间串转成 [datetime]，两种形态都要还原成 [datetime]。
            $first = $null
            $value = $item.FirstEventTime
            if ($value -is [datetime]) { $first = [datetime]$value }
            elseif (-not [string]::IsNullOrWhiteSpace([string]$value)) {
                try { $first = [datetime]::Parse([string]$value, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind) } catch { $first = $null }
            }
            $headers[[string]$p.Name] = @{ Signature = [string]$item.Signature; Die = [string]$item.Die; Leaf = [string]$item.Leaf; FirstEventTime = $first }
        }
    }
    return @{
        Scope = [string]$data.scope
        Cache = @{ rootsDomain = [string]$data.rootsDomain; bindingDomain = [string]$data.bindingDomain; analyzed = $analyzed; headers = $headers }
    }
}
