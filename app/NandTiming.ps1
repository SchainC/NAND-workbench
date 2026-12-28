# NandTiming.ps1：根据测试计划和 session 日志计算阶段耗时、剩余时间与 ETA。
# 原则：循环速率只取自同一 Die 的实测检查点；没有证据的阶段明确标为未知。

# 流程名称仅用于展示；是否估算由 JSON 步骤前缀和 duplication 决定。
$script:WbFlowNames = @{ PE = 'PE Cycle'; WBRD = 'WBRD'; SPRD = 'SPRD'; HTDR = 'HTDR / RTDR'; CrossTemp = 'Cross Temp'; Generic = '通用脚本' }

function Get-WbFlowCode([string]$Text) {
    if ($Text -match '(?i)WBRD') { return 'WBRD' }
    if ($Text -match '(?i)SPRD') { return 'SPRD' }
    if ($Text -match '(?i)cross[\s_-]*temp|\d+C?W\s*-?\d+C?R') { return 'CrossTemp' }
    if ($Text -match '(?i)\bPE\b|PECycle') { return 'PE' }
    if ($Text -match '(?i)HTDR|RTDR|Bake') { return 'HTDR' }
    return 'Generic'
}

function Test-WbCycleStepAllowed($Step) {
    # program / erase / read 的循环各自按同 Die、同前缀测速和借用，不跨操作类型。
    return ($Step.Kind -eq 'Cycle' -and [string]$Step.Prefix -in @('program', 'erase', 'read'))
}

# 按 Block 整理循环记录。cycle 计数按 Block 累计、各阶段的 duplication 是每组在本阶段的增量，
# 因此进度与测速都按 Block 分别计算，不要求不同 Block 的 cycle 号彼此对齐。
function Get-WbCycleProgress($CycleEvents) {
    if ($null -eq $CycleEvents) { return @{ Order = @(); Blocks = @{}; SegMin = $null; SegMax = $null; OutOfOrder = $false } }
    $firstEvent = @($CycleEvents)[0]
    $isMatch = ($firstEvent -is [System.Text.RegularExpressions.Match])
    $byBlock = @{}; $order = New-Object System.Collections.ArrayList
    $segMin = $null; $segMax = $null; $ooo = $false
    foreach ($e in $CycleEvents) {
        if ($isMatch) { $ts = $e.Groups[1].Value + '-' + $e.Groups[2].Value; $b = [string][long]$e.Groups[3].Value; $c = [string][long]$e.Groups[4].Value }
        else { $ts = $e.TimeText; $b = [string][long]$e.Block; $c = [string][long]$e.Cycle }
        $cl = [long]$c
        $bl = $byBlock[$b]
        if ($null -eq $bl) {
            $bl = @{ List = (New-Object System.Collections.ArrayList); Times = @{}; MinC = $cl; MaxC = $cl; LastC = $cl }
            $byBlock[$b] = $bl
            [void]$order.Add($b)
        }
        if (-not $bl.Times.ContainsKey($c)) {
            [void]$bl.List.Add($c)
            $bl.Times[$c] = $ts
            if ($cl -lt $bl.LastC) { $ooo = $true }
            $bl.LastC = $cl
        }
        elseif ([string]::CompareOrdinal($ts, $bl.Times[$c]) -gt 0) { $bl.Times[$c] = $ts }
        if ($cl -lt $bl.MinC) { $bl.MinC = $cl }
        if ($cl -gt $bl.MaxC) { $bl.MaxC = $cl }
        if ($null -eq $segMin -or $cl -lt $segMin) { $segMin = $cl }
        if ($null -eq $segMax -or $cl -gt $segMax) { $segMax = $cl }
    }
    return @{ Order = @($order); Blocks = $byBlock; SegMin = $segMin; SegMax = $segMax; OutOfOrder = $ooo }
}

function Get-WbStepRecord($Session, $Step, $Plan) {
    $g = Find-WbStepEvents $Session $Step.Key
    $how = 'key'; $name = $Step.Key
    if ($null -eq $g) {
        $same = @($Plan.Steps | Where-Object { $_.Folder -eq $Step.Folder })
        if ($same.Count -eq 1) {
            $g2 = Find-WbStepEvents $Session $Step.Folder
            if ($null -ne $g2) { $g = $g2; $how = 'folder'; $name = $Step.Folder }
        }
    }
    return @{ Record = $g; How = $how; Name = $name }
}

function Get-WbStepMode([string]$Folder) {
    # 单次读的 ON/OFF 直接影响耗时，取 folder 末尾的 _ON / _OFF 作为模式
    $m = [regex]::Match([string]$Folder, '(?i)(?:^|[_ -])(on|off)$')
    if ($m.Success) { return $m.Groups[1].Value.ToUpperInvariant() }
    return ''
}
function Find-WbFallbackStage($Stages, [int]$Index, $Step, [string]$Kind, [string]$Use) {
    # Use = 'Rate'：借用循环速率；Use = 'Observed'：借用单次阶段的观测时长
    if ($Use -eq 'Rate') {
        for ($k = $Index - 1; $k -ge 0; $k--) {
            $s = $Stages[$k]
            if ($s.Kind -ne $Kind -or $s.Prefix -ne $Step.Prefix) { continue }
            if ($null -ne $s.RateSeconds -and $null -ne $s.Evidence) { return $s }
        }
        return $null
    }
    # 单次阶段：优先同 folder，其次同 ON/OFF 模式，最后回退到最近一个可比阶段
    $targetMode = Get-WbStepMode $Step.Folder
    $firstDone = $null; $sameMode = $null
    for ($k = $Index - 1; $k -ge 0; $k--) {
        $s = $Stages[$k]
        if ($s.Kind -ne $Kind -or $s.Prefix -ne $Step.Prefix) { continue }
        if ($null -ne $s.GroupCount -and $null -ne $Step.GroupCount -and $s.GroupCount -ne $Step.GroupCount) { continue }
        if ($s.Status -ne 'Done' -or -not ($s.ObservedSeconds -gt 0)) { continue }
        if ([string]$s.Folder -eq [string]$Step.Folder) { return $s }
        if ($targetMode -and -not $sameMode -and (Get-WbStepMode $s.Folder) -eq $targetMode) { $sameMode = $s }
        if (-not $firstDone) { $firstDone = $s }
    }
    if ($sameMode) { return $sameMode }
    return $firstDone
}

# 结果会跨运行空间并随页面驻留；不能把输入 segment、plan 或正则匹配对象放进结果。
function ConvertTo-WbTimingPlanSnapshot($Plan) {
    if ($null -eq $Plan) { return $null }
    return @{ Path = [string]$Plan.Path; Name = [string]$Plan.Name; Title = [string]$Plan.Title; Sha256 = [string]$Plan.Sha256; StepCount = [int]$Plan.StepCount }
}

function ConvertTo-WbTimingSegmentSnapshot($Segment) {
    $session = $Segment.Session
    return @{
        Session = @{
            Path = [string]$session.Path; Script = [string]$session.Script; Name = [string]$session.Name; Die = [string]$session.Die
            FirstEventTime = $session.FirstEventTime; LastEventTime = $session.LastEventTime; PartialLines = [int]$session.PartialLines
        }
        Relation = [string]$Segment.Relation
        Plan = ConvertTo-WbTimingPlanSnapshot $Segment.Plan
        BasePlan = ConvertTo-WbTimingPlanSnapshot $Segment.BasePlan
    }
}

function Get-WbTiming {
    param(
        [Parameter(Mandatory)]$Plan,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Segments,
        [Parameter(Mandatory)][datetime]$Now,
        [hashtable]$Estimates = @{},
        [string]$FlowCode,
        [double]$ExternalWaitMinutes = 0,
        [string]$ExternalWaitLabel = '计划等待'
    )
    $diag = New-Object System.Collections.ArrayList
    if ($Segments.Count -eq 0) { throw '没有 session' }
    foreach ($seg in $Segments) { if ($seg.PlanError) { throw $seg.PlanError } }

    # 续跑链：最后一个“新脚本段”之后的 session 共用同一份计划；之前的归为前段，不扣减本段目标
    $boundary = 0
    for ($i = 0; $i -lt $Segments.Count; $i++) { if ($Segments[$i].Relation -eq 'NewSegment') { $boundary = $i } }
    $chain = @($Segments[$boundary..($Segments.Count - 1)])
    $previous = @()
    if ($boundary -gt 0) { $previous = @($Segments[0..($boundary - 1)]); [void]$diag.Add("前段 $($previous.Count) 个 session 属于旧脚本，不扣减本段目标") }
    $activePlan = $Plan
    if ($chain[0].Plan) { $activePlan = $chain[0].Plan }
    foreach ($seg in $chain) {
        if ($seg.Plan -and $seg.Plan.Sha256 -ne $activePlan.Sha256) {
            [void]$diag.Add("续跑段 $($seg.Session.Name) 使用的 JSON 与前段不同，请确认是否应为「新脚本段」")
        }
    }
    $dies = @($Segments | ForEach-Object { $_.Session.Die } | Where-Object { $_ } | Select-Object -Unique)
    if ($dies.Count -gt 1) { throw "不同 Die（$($dies -join '、')）的 Block/cycle 不能合并，请按 Die 分别计算" }
    $die = $(if ($dies.Count -gt 0) { $dies[0] } else { '—' })

    # 新脚本段独立计算进度；旧段只为缺少观测的同类单次步骤提供耗时参考。
    $history = @()
    $parseDiagnostics = New-Object System.Collections.Generic.List[string]
    $parseTrusted = $true
    if ($previous.Count -gt 0 -and $dies.Count -eq 1 -and @($Segments | Where-Object { -not $_.Session.Die }).Count -eq 0) {
        $oldPlan = $previous[0].Plan
        if (-not $oldPlan) { $oldPlan = $previous[0].BasePlan }
        if ($oldPlan) {
            $oldTiming = Get-WbTiming -Plan $oldPlan -Segments $previous -Now $Now
            $history = @($oldTiming.Stages)
            if (-not $oldTiming.ParseTrusted) {
                $parseTrusted = $false
                foreach ($d in @($oldTiming.ParseDiagnostics)) { if ($parseDiagnostics.Count -lt 20) { [void]$parseDiagnostics.Add([string]$d) } }
            }
        }
    }

    $flow = $FlowCode
    if (-not $flow) { $flow = Get-WbFlowCode ((Split-Path $activePlan.Path -Leaf) + ' ' + $activePlan.Title + ' ' + (($activePlan.Steps | ForEach-Object { $_.Folder }) -join ' ')) }

    # 第一遍：收集每个阶段的记录与各段内的实测速率
    $allInfos = New-Object System.Collections.ArrayList
    $stageList = New-Object System.Collections.ArrayList
    $delayS = 0.0
    $indexes = New-Object System.Collections.ArrayList
    foreach ($seg in $chain) {
        $index = Get-WbSessionRecords $seg.Session $activePlan
        [void]$indexes.Add($index)
        if (-not $index.Trusted) {
            $parseTrusted = $false
            foreach ($d in @($index.Diagnostics)) { if ($parseDiagnostics.Count -lt 20) { [void]$parseDiagnostics.Add("$($seg.Session.Name)：$d") } }
        }
    }
    foreach ($step in @($activePlan.Steps)) {
        $delayS = [double]$step.DelayMs / 1000.0
        $infos = New-Object System.Collections.ArrayList
        for ($segIndex = 0; $segIndex -lt $chain.Count; $segIndex++) {
            $seg = $chain[$segIndex]; $index = $indexes[$segIndex]
            if (-not $index.Records.ContainsKey($step.Key)) { continue }
            $record = $index.Records[$step.Key]
            $info = @{ Segment = $seg; First = $record.First; Last = $record.Last; Count = $record.Count; How = $record.How; Rate = $null; Evidence = $null; N = $step.GroupCount; Full = @(); MaxSeen = $null; PartialCycles = 0; Cycles = 0 }
            $info.FirstProgress = $record.FirstProgress; $info.LastProgress = $record.LastProgress
            if ($step.Kind -eq 'Cycle') {
                $cp = $index.Cycles[$step.Key]
                if ($null -eq $cp) { $cp = Get-WbCycleProgress $null }
                $info.N = $cp.Order.Count
                $info.Blocks = $cp.Blocks; $info.Order = $cp.Order; $info.SegMin = $cp.SegMin; $info.SegMax = $cp.SegMax; $info.OutOfOrder = $cp.OutOfOrder
                if ($cp.Order.Count -ge 1) {
                    # 取所有 Block 都到达的最后共同轮次。正常顺序日志直接使用首/末/倒数第二点。
                    $m = $null
                    foreach ($b in $cp.Order) { $cnt = $cp.Blocks[$b].Count; if ($null -eq $m -or $cnt -lt $m) { $m = $cnt } }
                    $k = $m - 1
                    if ($k -ge 1) {
                        $checkpoints = @{}; $needDeepScan = $false
                        foreach ($b in $cp.Order) {
                            $bl = $cp.Blocks[$b]
                            if ($bl.Count -eq $m) { $checkpoints[$b] = @{ Cycle = $bl.LastC; TimeText = $bl.LastTime } }
                            elseif ($bl.Count -eq ($m + 1)) { $checkpoints[$b] = @{ Cycle = $bl.PrevC; TimeText = $bl.PrevTime } }
                            else { $needDeepScan = $true; break }
                        }
                        if ($needDeepScan) { $checkpoints = Get-WbCycleCheckpoint $seg.Session $record.Name $cp $k }
                        if ($null -ne $checkpoints) {
                            $t0 = $null; $tk = $null; $dc = $null; $c0 = $null; $ck = $null
                            foreach ($b in $cp.Order) {
                                $bl = $cp.Blocks[$b]; $point = $checkpoints[$b]
                                $x = $bl.FirstTime; if ($null -eq $t0 -or [string]::CompareOrdinal($x, $t0) -gt 0) { $t0 = $x }
                                $x = $point.TimeText; if ($null -eq $tk -or [string]::CompareOrdinal($x, $tk) -gt 0) { $tk = $x }
                                $d = [long]$point.Cycle - [long]$bl.FirstC; if ($null -eq $dc -or $d -lt $dc) { $dc = $d; $c0 = $bl.FirstC; $ck = $point.Cycle }
                            }
                            if ($dc -gt 0) {
                                $time0 = ConvertTo-WbLogTime $t0; $timeK = ConvertTo-WbLogTime $tk
                                $dt = ($timeK - $time0).TotalSeconds
                                $rate = ($dt - $dc * $delayS) / ($dc * $cp.Order.Count)
                                if ($rate -gt 0) {
                                    $info.Rate = $rate
                                    $info.Evidence = @{ FromCycle = [long]$c0; FromTime = $time0; ToCycle = [long]$ck; ToTime = $timeK; DeltaSeconds = $dt; DeltaCycles = [long]$dc }
                                }
                            }
                        }
                    }
                }
            }
            # 核对日志中的 Block 是否属于 JSON 的块列表：完全不相交说明很可能选错了版本的 JSON
            $obs = @{}
            foreach ($b in @($record.Blocks)) { $obs[$b] = $true }
            $info['BlockMismatch'] = $false
            # 单次读取步骤按 Block 读记录覆盖的 JSON 计划组统计进度：一条 <block> 记录可能代表整组
            # （如 240-243），要按计划组范围归并，不能把记录条数直接当成 Block 数。
            $info['ReadTotal'] = $null; $info['ReadGroups'] = @(); $info['ReadRateSeconds'] = $null
            if ($step.Kind -eq 'Once' -and $step.Prefix -like 'read*' -and $step.Groups.Count -gt 0) {
                $info['ReadTotal'] = $step.Groups.Count
                $groupTimes = @{}
                $firstTimes = $record['BlockFirstTimes']
                foreach ($b in @($obs.Keys)) {
                    $bn = 0L
                    if (-not [long]::TryParse([string]$b, [System.Globalization.NumberStyles]::None, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$bn)) { continue }
                    for ($gi = 0; $gi -lt $step.Groups.Count; $gi++) {
                        $g = $step.Groups[$gi]
                        if ($bn -lt $g.First -or $bn -gt $g.Last) { continue }
                        $t = $null
                        if ($null -ne $firstTimes -and $firstTimes.ContainsKey([string]$b)) { $t = [string]$firstTimes[[string]$b] }
                        if (-not $groupTimes.ContainsKey($gi)) { $groupTimes[$gi] = $t }
                        elseif ($t -and ($null -eq $groupTimes[$gi] -or [string]::CompareOrdinal($t, $groupTimes[$gi]) -lt 0)) { $groupTimes[$gi] = $t }
                        break
                    }
                }
                $info['ReadGroups'] = @($groupTimes.Keys)
                $times = @($groupTimes.Values | Where-Object { $_ } | Sort-Object)
                if ($times.Count -ge 2) {
                    $t0 = ConvertTo-WbLogTime $times[0]; $t1 = ConvertTo-WbLogTime $times[$times.Count - 1]
                    $span = ($t1 - $t0).TotalSeconds
                    if ($span -gt 0) { $info['ReadRateSeconds'] = $span / ($times.Count - 1) }
                }
            }
            if ($obs.Count -gt 0 -and $step.Groups.Count -gt 0) {
                $planBlocks = @{}
                foreach ($g in $step.Groups) { for ($b = $g.First; $b -le $g.Last; $b++) { $planBlocks[[string]$b] = $true } }
                $overlap = 0; foreach ($b in @($obs.Keys)) { if ($planBlocks.ContainsKey($b)) { $overlap++ } }
                if ($overlap -eq 0) { $info['BlockMismatch'] = $true }
            }
            [void]$infos.Add($info)
        }
        [void]$allInfos.Add($infos)
        [void]$stageList.Add(@{
                Index = $step.Index; Key = $step.Key; Folder = $step.Folder; Kind = $step.Kind; Prefix = $step.Prefix
                FixedSeconds = $step.FixedSeconds; DoneOnRecord = $step.DoneOnRecord
                Duplication = $step.Duplication; GroupCount = $step.GroupCount; DelayMs = $step.DelayMs; N = $step.GroupCount
                ObservedFirst = $null; ObservedLast = $null; ObservedSeconds = 0.0; Progress = $null; ProgressMax = $null
                RateSeconds = $null; RateSource = $null; Checkpoints = @(); RemainingSeconds = $null; Evidence = $null
                Status = 'NotStarted'; Note = $null; Matched = $null; Segments = 0
            })
    }

    # 第二遍：判定状态与剩余
    $lastChainSeg = $chain[$chain.Count - 1]
    for ($i = 0; $i -lt $stageList.Count; $i++) {
        $st = $stageList[$i]
        $infos = $allInfos[$i]
        $stepCycleAllowed = Test-WbCycleStepAllowed $st
        if ($infos.Count -eq 0) {
            if ($null -ne $st.FixedSeconds) {
                $st.RemainingSeconds = [double]$st.FixedSeconds; $st.Status = 'Estimated'; $st.RateSource = 'JSON 等待时长'
                continue
            }
            if ($st.DoneOnRecord) {
                $st.RemainingSeconds = 0.0; $st.Status = 'Estimated'; $st.RateSource = 'loop 控制步骤'
                continue
            }
            if ($st.Kind -eq 'Once') {
                $fb = Find-WbFallbackStage $stageList $i $st 'Once' 'Observed'
                if ($fb) {
                    $st.RemainingSeconds = [double]$fb.ObservedSeconds; $st.Status = 'Estimated'; $st.RateSource = "沿用本脚本 $($fb.Key) 的观测时长"
                }
                elseif ($Estimates.ContainsKey($st.Key) -and [double]$Estimates[$st.Key] -gt 0) {
                    $st.RemainingSeconds = [double]$Estimates[$st.Key] * 60.0; $st.Status = 'UserEstimate'; $st.RateSource = '用户填写的预计时长'
                }
                else {
                    $fb = Find-WbFallbackStage $history $history.Count $st 'Once' 'Observed'
                    if ($fb) {
                        $st.RemainingSeconds = [double]$fb.ObservedSeconds; $st.Status = 'Estimated'; $st.RateSource = "沿用同 Die 旧脚本段 $($fb.Key) 的观测时长"
                    }
                    else { $st.Status = 'Unknown'; $st.Note = '尚未开始，无可比的历史耗时' }
                }
            }
            else {
                if ($stepCycleAllowed) {
                    $fb = Find-WbFallbackStage $stageList $i $st 'Cycle' 'Rate'
                    if ($fb) {
                        $st.RateSeconds = $fb.RateSeconds; $st.RateSource = "沿用同 Die 阶段 $($fb.Key) 的实测速率"
                        if ($null -eq $st.N -or $st.N -le 0) { $st.N = $fb.N }
                        $st.RemainingSeconds = $st.Duplication * ($st.N * $st.RateSeconds + $st.DelayMs / 1000.0); $st.Status = 'Estimated'
                    }
                    else { $st.Status = 'Unknown'; $st.Note = '尚未开始，暂无可借用的实测速率' }
                }
                else { $st.Status = 'Unknown'; $st.Note = "尚未开始；步骤前缀 $($st.Prefix) 不属于 program/erase/read，不做循环估算" }
            }
            continue
        }
        $st.Segments = $infos.Count
        $st.ObservedFirst = $infos[0].First
        $st.ObservedLast = $infos[$infos.Count - 1].Last
        foreach ($inf in $infos) { $st.ObservedSeconds += ($inf.Last - $inf.First).TotalSeconds }
        $st.Matched = $infos[0].How
        $mismatch = $false
        foreach ($inf in $infos) { if ($inf.BlockMismatch) { $mismatch = $true } }
        if ($mismatch) {
            $st.Status = 'NeedsConfirm'; $st.Note = '日志中的 Block 与 JSON 块列表完全不相交，可能选错了版本的 JSON'
            [void]$diag.Add("阶段 $($st.Key)：日志 Block 与 JSON 不一致，该阶段不参与 ETA")
            continue
        }
        $laterStarted = $false
        for ($j = $i + 1; $j -lt $stageList.Count; $j++) { if ($allInfos[$j].Count -gt 0) { $laterStarted = $true; break } }

        if ($st.Kind -eq 'Cycle') {
            # 每组的起点 = 该组在本阶段首次出现时的 cycle 减 1（计入阶段内已完成的轮数）；进度取最慢的组
            $startB = @{}; $maxB = @{}; $reset = $false; $latest = $null; $prevMax = $null
            foreach ($inf in $infos) {
                if ($null -ne $prevMax -and $null -ne $inf.SegMax -and $inf.SegMax -lt $prevMax) { $reset = $true }
                if ($null -ne $inf.SegMax) { $prevMax = $inf.SegMax }
                if ($null -ne $inf.Rate) { $latest = $inf }
                if ($null -eq $st.N -or $st.N -le 0) { $st.N = $inf.N }
                foreach ($b in $inf.Order) {
                    $bl = $inf.Blocks[$b]
                    if (-not $startB.ContainsKey($b)) { $s0 = $bl.MinC - 1; if ($s0 -lt 0) { $s0 = 0 }; $startB[$b] = [long]$s0 }
                    if (-not $maxB.ContainsKey($b) -or $bl.MaxC -gt $maxB[$b]) { $maxB[$b] = [long]$bl.MaxC }
                }
                if ($inf.OutOfOrder) { [void]$diag.Add("阶段 $($st.Key) 在 $($inf.Segment.Session.Name) 中出现回退的 cycle 号，请核对日志") }
            }
            $doneMin = $null; $doneMax = $null
            foreach ($b in @($startB.Keys)) {
                $d = $maxB[$b] - $startB[$b]
                if ($null -eq $doneMin -or $d -lt $doneMin) { $doneMin = $d }
                if ($null -eq $doneMax -or $d -gt $doneMax) { $doneMax = $d }
            }
            $st.Progress = $doneMin; $st.ProgressMax = $doneMax
            if ($latest) {
                $st.RateSeconds = $latest.Rate; $st.N = $latest.N
                $st.RateSource = "本阶段实测（$($latest.Segment.Session.Name)）"
                $st.Checkpoints = @(@{ Cycle = $latest.Evidence.FromCycle; Time = $latest.Evidence.FromTime }, @{ Cycle = $latest.Evidence.ToCycle; Time = $latest.Evidence.ToTime })
                $st.Evidence = $latest.Evidence
            }
            $remaining = [double]$st.Duplication
            if ($null -ne $doneMin) { $remaining = [double]$st.Duplication - $doneMin }
            # 已进入后续阶段，且当前段所有计划组都覆盖了 0 到目标减 1：这是零起始的完整循环。
            if ($laterStarted -and $remaining -eq 1 -and $infos.Count -eq 1 -and $null -ne $st.GroupCount -and $startB.Count -eq $st.GroupCount) {
                $zeroBased = $true
                foreach ($b in $infos[0].Order) {
                    $bl = $infos[0].Blocks[$b]
                    if ($bl.MinC -ne 0 -or $bl.MaxC -ne ($st.Duplication - 1) -or $bl.Count -ne $st.Duplication) { $zeroBased = $false; break }
                }
                if ($zeroBased) { $remaining = 0; $st.Progress = $st.Duplication; $st.ProgressMax = $st.Duplication }
            }
            if ($reset) {
                $st.Status = 'NeedsConfirm'; $st.Note = "续跑段中的 cycle 低于前段进度（当前 $($prevMax)），可能是重跑或计数归零，未合并"
            }
            elseif ($remaining -le 0) {
                $st.Status = 'Done'; $st.RemainingSeconds = 0.0; $st.Note = "每个 Block 均已完成本阶段 $([int]$st.Duplication) 次循环"
            }
            elseif (-not $stepCycleAllowed) {
                $st.Status = 'ObservedOnly'; $st.Note = "步骤前缀 $($st.Prefix) 不属于 program/erase/read，仅显示日志观测"
            }
            else {
                if ($null -eq $st.RateSeconds) {
                    $fb = Find-WbFallbackStage $stageList $i $st 'Cycle' 'Rate'
                    if ($fb) {
                        $st.RateSeconds = $fb.RateSeconds; $st.RateSource = "沿用同 Die 阶段 $($fb.Key) 的实测速率"
                        if ($null -eq $st.N -or $st.N -le 0) { $st.N = $fb.N }
                    }
                }
                if ($null -ne $st.RateSeconds) {
                    $st.RemainingSeconds = $remaining * ($st.N * $st.RateSeconds + $st.DelayMs / 1000.0); $st.Status = 'Estimated'
                    if ($null -eq $latest) { $st.Note = '本段检查点不足，未单独测速' }
                }
                else { $st.Status = 'Unknown'; $st.Note = '暂无可用于测速的检查点' }
            }
        }
        else {
            if ($st.Prefix -eq 'pagerd' -and -not $laterStarted -and $infos[-1].LastProgress -gt $infos[-1].FirstProgress) {
                $percent = [double]$infos[-1].LastProgress
                $st.Progress = $percent; $st.ProgressMax = 100
                $st.RemainingSeconds = [math]::Max(0, (100 - $percent) * ($infos[-1].Last - $infos[-1].First).TotalSeconds / ($percent - $infos[-1].FirstProgress))
                $st.Status = 'Estimated'; $st.RateSource = '本轮 pagerd Progress 百分比的实测推进速度'
            }
            elseif ($st.DoneOnRecord -or $laterStarted) { $st.Status = 'Done'; $st.RemainingSeconds = 0.0 }
            elseif ($null -ne $st.FixedSeconds) {
                $st.RemainingSeconds = [math]::Max(0, [double]$st.FixedSeconds - $st.ObservedSeconds)
                $st.Status = 'Estimated'; $st.RateSource = 'JSON 等待时长'
            }
            elseif (@($infos | Where-Object { $null -ne $_['ReadTotal'] }).Count -gt 0) {
                $readTotal = 0; $readGroups = @{}; $readRate = $null; $readRateSeg = $null
                foreach ($inf in $infos) {
                    if ($null -eq $inf['ReadTotal']) { continue }
                    $readTotal = [int]$inf['ReadTotal']
                    foreach ($gi in @($inf['ReadGroups'])) { $readGroups[[string]$gi] = $true }
                    if ($null -ne $inf['ReadRateSeconds'] -and $inf['ReadRateSeconds'] -gt 0) { $readRate = [double]$inf['ReadRateSeconds']; $readRateSeg = $inf.Segment }
                }
                $covered = $readGroups.Count
                $st.Progress = $covered; $st.ProgressMax = $readTotal
                if ($readTotal -gt 0 -and $covered -ge $readTotal) {
                    $st.Status = 'Done'; $st.RemainingSeconds = 0.0
                    $st.Note = "单次读：本段日志已覆盖 JSON 中全部 $readTotal 个计划组（按 Block 读记录去重核对）"
                }
                elseif ($null -ne $readRate) {
                    $st.RateSeconds = $readRate; $st.RateSource = "本阶段 Block 读进度实测（$($readRateSeg.Session.Name)）"
                    $st.RemainingSeconds = ($readTotal - $covered) * $readRate
                    $st.Status = 'Estimated'
                    $st.Note = "读步骤进行中：已观测 $covered/$readTotal 个计划组，按 Block 读平均每组 $([math]::Round($readRate, 1)) 秒推算剩余"
                }
                else {
                    $st.Status = 'Unknown'
                    $st.Note = "读步骤进行中：已观测 $covered/$readTotal 个计划组，暂无可用于测速的检查点"
                }
            }
            else {
                $fb = Find-WbFallbackStage $stageList $i $st 'Once' 'Observed'
                $source = '本脚本'
                if (-not $fb) { $fb = Find-WbFallbackStage $history $history.Count $st 'Once' 'Observed'; $source = '同 Die 旧脚本段' }
                if ($fb -and $fb.ObservedSeconds -gt $st.ObservedSeconds) {
                    $st.RemainingSeconds = [double]$fb.ObservedSeconds - $st.ObservedSeconds; $st.Status = 'Estimated'
                    $st.RateSource = "按$source $($fb.Key) 的观测时长推算"
                    $st.Note = '末尾单次阶段没有完成标记，按同类阶段时长推算剩余'
                }
                else { $st.Status = 'ObservedOnly'; $st.Note = '末尾单次阶段没有完成标记，剩余时间未知' }
            }
        }
    }

    if (-not $parseTrusted) {
        foreach ($d in $parseDiagnostics) { [void]$diag.Add($d) }
        foreach ($st in $stageList) {
            $st.Status = 'NeedsConfirm'
            $st.RemainingSeconds = $null
            $st.Note = '日志关键字段无效；修复日志后重新计算'
        }
    }

    # 汇总
    $known = 0.0; $unknown = New-Object System.Collections.ArrayList; $allDone = $true
    foreach ($st in $stageList) {
        if ($st.Status -eq 'Done') { continue }
        $allDone = $false
        if ($null -ne $st.RemainingSeconds -and $st.Status -in @('Estimated', 'UserEstimate')) { $known += $st.RemainingSeconds }
        else { [void]$unknown.Add($st) }
    }
    # 机台有效观测 = 各阶段观测区间之和；阶段之间的空档（如换温、外部 Bake）不计入
    $observed = 0.0; $gaps = New-Object System.Collections.ArrayList; $prevStarted = $null
    foreach ($st in $stageList) {
        if ($st.Segments -le 0) { continue }
        $observed += $st.ObservedSeconds
        if ($null -ne $prevStarted) {
            $gap = ($st.ObservedFirst - $prevStarted.ObservedLast).TotalSeconds
            if ($gap -gt 60) { [void]$gaps.Add(@{ From = $prevStarted.Key; To = $st.Key; Seconds = $gap }) }
        }
        $prevStarted = $st
    }
    $external = 0.0
    if ($ExternalWaitMinutes -gt 0 -and -not $allDone) {
        $external = $ExternalWaitMinutes * 60.0
        [void]$diag.Add("已计入用户填写的「$ExternalWaitLabel」$ExternalWaitMinutes 分钟，不计入机台观测")
    }
    $lastEvent = $lastChainSeg.Session.LastEventTime
    $wall = 0.0
    if ($null -ne $chain[0].Session.FirstEventTime -and $null -ne $lastEvent) { $wall = ($lastEvent - $chain[0].Session.FirstEventTime).TotalSeconds }
    # 总时长起点：包括前段在内的最早一条有效日志，用于“首条记录 → 预计结束”
    $firstEvent = $null
    foreach ($seg in $Segments) { if ($null -ne $seg.Session.FirstEventTime) { $firstEvent = $seg.Session.FirstEventTime; break } }

    foreach ($seg in $chain) {
        if ($seg.Session.PartialLines -gt 0) { [void]$diag.Add("$($seg.Session.Name)：末尾有 1 条记录不完整，已忽略") }
    }
    foreach ($d in @($activePlan.Diagnostics)) { [void]$diag.Add([string]$d) }

    $status = 'Unknown'; $eta = $null; $complete = $false; $evidence = $null
    # 疑似完成：全部步骤均已执行、循环阶段均达标，只差最后一步的完成标记
    $likelyDone = $false
    if (-not $allDone -and $stageList.Count -gt 0) {
        $lastSt = $stageList[$stageList.Count - 1]
        $others = @($stageList | Where-Object { $_ -ne $lastSt -and $_.Status -ne 'Done' })
        if ($lastSt.Status -eq 'ObservedOnly' -and $others.Count -eq 0) { $likelyDone = $true }
    }
    if ($allDone) {
        $status = 'Done'; $eta = $lastEvent; $complete = $true
        $evidence = "全部 $($stageList.Count) 个步骤均有记录，循环阶段的进度均达到 duplication"
    }
    elseif ($likelyDone) {
        $status = 'LikelyDone'; $eta = $lastEvent
        $evidence = '全部步骤均已执行、循环阶段均达标，仅最后一步没有完成标记'
    }
    elseif ($unknown.Count -eq 0 -and $null -ne $lastEvent) {
        $status = 'Estimated'; $eta = $lastEvent.AddSeconds($known + $external); $complete = $true
    }
    elseif ($known -gt 0) { $status = 'Partial' }

    $unknownKeys = @($unknown | ForEach-Object { $_.Key })
    $provisionalEta = $null; $provisionalSeconds = $null
    if ($status -eq 'Partial' -and $known -gt 0 -and $null -ne $lastEvent) {
        $provisionalSeconds = $known + $external
        $provisionalEta = $lastEvent.AddSeconds($provisionalSeconds)
        [void]$diag.Add("临时时间仅包含已知阶段，未包含未知阶段：$($unknownKeys -join '、')")
        if ($provisionalEta -lt $Now) {
            [void]$diag.Add('最早可能结束时间已过，但仍有未知阶段；请等待后续日志或确认测试是否仍在运行')
        }
    }

    if ($null -ne $eta -and $eta -lt $Now -and $status -eq 'Estimated') {
        [void]$diag.Add('预计结束时间已过，但日志没有完成证据；请确认测试是否仍在运行或日志是否延迟写入')
    }
    $hours = $null
    if ($null -ne $lastEvent) { $hours = [math]::Round(($Now - $lastEvent).TotalHours, 2) }

    return @{
        Flow = $flow; FlowName = $script:WbFlowNames[$flow]
        CycleEstimateAllowed = [bool](@($activePlan.Steps | Where-Object { Test-WbCycleStepAllowed $_ }).Count -gt 0)
        Die = [string]$die; Plan = ConvertTo-WbTimingPlanSnapshot $activePlan
        Chain = @(foreach ($seg in $chain) { ConvertTo-WbTimingSegmentSnapshot $seg })
        PreviousSegments = @(foreach ($seg in $previous) { ConvertTo-WbTimingSegmentSnapshot $seg })
        Stages = @($stageList); Status = $status; Complete = $complete; Eta = $eta; Evidence = $evidence
        ProvisionalEta = $provisionalEta; ProvisionalSeconds = $provisionalSeconds; ProvisionalUnknown = $unknownKeys
        KnownSeconds = $known; RemainingSeconds = $(if ($complete -or $known -gt 0) { $known } else { $null })
        ObservedSeconds = $observed; WallSeconds = $wall; Gaps = @($gaps)
        ExternalWaitSeconds = $external; ExternalWaitLabel = $ExternalWaitLabel
        FirstEventTime = $firstEvent; LastEventTime = $lastEvent; LatestSessionName = $lastChainSeg.Session.Name; HoursSinceLastEvent = $hours
        Unknown = $unknownKeys; Diagnostics = @($diag); ParseTrusted = $parseTrusted; ParseDiagnostics = @($parseDiagnostics)
    }
}

function Format-WbDuration($Seconds) {
    if ($null -eq $Seconds) { return '—' }
    $s = [long][math]::Round([double]$Seconds)
    if ($s -lt 60) { return "$s 秒" }
    $m = [math]::Floor($s / 60); $sec = $s % 60
    if ($m -lt 60) { if ($sec -gt 0) { return "$m 分钟 $sec 秒" } else { return "$m 分钟" } }
    $h = [math]::Floor($m / 60); $mm = $m % 60
    if ($h -ge 24) { $d = [math]::Floor($h / 24); $hh = $h % 24; if ($hh -gt 0) { return "$d 天 $hh 小时" } else { return "$d 天" } }
    if ($mm -gt 0) { return "$h 小时 $mm 分钟" } else { return "$h 小时" }
}

function Format-WbTime([datetime]$T, [switch]$Seconds) {
    if ($null -eq $T) { return '—' }
    if ($Seconds) { return $T.ToString('MM-dd HH:mm:ss') }
    return $T.ToString('MM-dd HH:mm')
}
