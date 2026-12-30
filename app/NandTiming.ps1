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
    $m = [regex]::Match([string]$Folder, '(?i)(?:^|[_ -])(?:rr)?(on|off)$')
    if ($m.Success) { return $m.Groups[1].Value.ToUpperInvariant() }
    return ''
}
# 段内只看首次出现的检查点。续跑合并已覆盖的工作量，停机间隔不参加测速。
function Set-WbWorkProgress($Stage, $Infos) {
    $seen = [Collections.Generic.HashSet[long]]::new()
    foreach ($inf in $Infos) {
        $seen.UnionWith($inf.Points)
        if ($inf.Points.Count -lt 2) { continue }
        $span = ((ConvertTo-WbLogTime $inf.LastPoint) - (ConvertTo-WbLogTime $inf.FirstPoint)).TotalSeconds
        if ($span -le 0) { continue }
        # 首末两个时间戳之间只有 N-1 个间隔。MP 模式下每个间隔覆盖一组的全部指定页。
        $Stage.SampleUnits = ($inf.Points.Count - 1) * $Stage.Factor
        $Stage.UnitRate = $span / $Stage.SampleUnits
        $Stage.RateSource = "本阶段实测（$($inf.Segment.Session.Name)）"
    }
    $Stage.Progress = $seen.Count
    $Stage.ProgressMax = [long]($Stage.WorkTotal / $Stage.Factor)
    $Stage.WorkDone = $seen.Count * $Stage.Factor
}

# VT / Margin 的短阶段常因日志只精确到秒而波动。按可比页检查点数加权，避免短片段支配预测。
function Add-WbMeasuredRate($Rates, $Source) {
    if (-not $Source.WorkKey -or $Source.UnitRate -le 0 -or $Source.Status -notin @('Done','Estimated')) { return }
    $key = $Source.WorkKey
    $prior = $Rates[$key]
    if ($Source.TrackPages -and $prior) {
        $n = $prior.SampleUnits + $Source.SampleUnits
        $Rates[$key] = @{
            UnitRate = ($prior.UnitRate * $prior.SampleUnits + $Source.UnitRate * $Source.SampleUnits) / $n
            SampleUnits = $n; Key = "$($Source.Key) 等可比阶段"
        }
    } else { $Rates[$key] = $Source }
}

# pagerd 折算的工作量单位：读次数 × 选页数（未指定选页数时只按读次数）。PagerdKey 已约束两侧选页有无一致。
function Get-WbPagerdWorkAmount($Stage) {
    $dup = [double]$Stage.Duplication
    if ($dup -le 0) { $dup = 1.0 }
    $pagesFactor = 1.0
    if ($Stage.PageCount -and [double]$Stage.PageCount -gt 0) { $pagesFactor = [double]$Stage.PageCount }
    return ($dup * $pagesFactor)
}

# 仅把实测得到（非借用、非手填）的 pagerd 速率写入折算表，禁止估算值继续接力放大误差。
function Add-WbPagerdRate($Table, $Stage) {
    if ($Stage.Prefix -ne 'pagerd' -or -not $Stage.PagerdKey -or $Stage.Status -notin @('Done', 'Estimated')) { return }
    $rate = $Stage.MeasuredUnitRate
    $fromDuration = $false
    if ((-not $rate -or $rate -le 0) -and $Stage.Status -eq 'Done' -and $Stage.ObservedSeconds -gt 0) {
        # 百分比检查点不足（例如只打了一个进度点）但整轮已结束时，用实测耗时推算平均每分钟/百分点耗时。
        $rate = [double]$Stage.ObservedSeconds / 100.0
        $fromDuration = $true
    }
    if ($rate -gt 0) {
        $Table[$Stage.PagerdKey] = @{
            UnitRate = [double]$rate; WorkAmount = (Get-WbPagerdWorkAmount $Stage)
            Key = [string]$Stage.Key; FromDuration = $fromDuration
            Dup = [long][math]::Round([double]$Stage.Duplication); Pages = [long]($(if ($Stage.PageCount) { $Stage.PageCount } else { 0 }))
        }
    }
}

function Set-WbOnceEstimate($Stage, $Rates, $Estimates, $PagerdRates = $null) {
    $left = $Stage.WorkTotal - $Stage.WorkDone
    $rate = $Stage.UnitRate
    if (-not $rate -and [double]$Estimates[$Stage.Key] -gt 0) {
        $Stage.RemainingSeconds = [double]$Estimates[$Stage.Key] * 60
        $Stage.Status = 'UserEstimate'; $Stage.RateSource = '用户填写的剩余分钟数'
        return
    }
    if (-not $rate -and $Stage.WorkKey -and $Rates.ContainsKey($Stage.WorkKey)) {
        $source = $Rates[$Stage.WorkKey]
        $rate = $source.UnitRate
        if ($Stage.Prefix -eq 'pagerd') {
            $Stage.RateSource = "粗估，使用同 Die 同配置 $($source.Key) 的百分点耗时"
        } else {
            $Stage.RateSource = "同 Die $($source.Key) 实测，按本阶段工作量折算"
        }
    }
    if (-not $rate -and $Stage.Prefix -eq 'pagerd' -and $Stage.PagerdKey -and $PagerdRates -and $PagerdRates.ContainsKey($Stage.PagerdKey)) {
        $source = $PagerdRates[$Stage.PagerdKey]
        $srcWork = [double]$source.WorkAmount
        $tgtWork = Get-WbPagerdWorkAmount $Stage
        if ($srcWork -gt 0 -and $tgtWork -gt 0) {
            $scale = $tgtWork / $srcWork
            $rate = [double]$source.UnitRate * $scale
            $basis = $(if ($source.FromDuration) { "同 Die pagerd $($source.Key) 实测整轮耗时" } else { "同 Die pagerd $($source.Key) 实测百分比速率" })
            if ([math]::Abs($scale - 1.0) -gt 0.0000001) {
                $ratioText = $(if ($source.Pages -gt 0 -and $Stage.PageCount -gt 0 -and $source.Pages -ne $Stage.PageCount) { "读次数 $([int64]$source.Duplication) → $([int64]$Stage.Duplication)、选页 $($source.Pages) → $($Stage.PageCount) 页" } else { "读次数 $([int64]$source.Duplication) → $([int64]$Stage.Duplication)" })
                $Stage.RateSource = "$basis 按总读取量折算（$ratioText）"
            } else {
                $Stage.RateSource = "$basis（同分组同页数配置）"
            }
        }
    }
    if ($rate -gt 0 -and $left -gt 0) {
        $Stage.RateSeconds = $rate
        $Stage.RemainingSeconds = $left * $rate
        $Stage.Status = 'Estimated'
        if ($Stage.Prefix -eq 'pagerd') {
            $Stage.Note = "剩余 $left 个百分点 × $([math]::Round($rate, 4)) 秒/百分点，本轮整轮估时 $(Format-WbDuration (100 * $rate))"
        } else {
            $Stage.Note = "剩余 $left $($Stage.WorkUnit) × $([math]::Round($rate, 6)) 秒/$($Stage.WorkUnit)"
        }
    } else {
        $Stage.Status = 'Unknown'
        $Stage.Note = '检查点不足或没有配置可比的实测速率，可填写剩余分钟数'
    }
}

# 循环速率的单位是每组每轮。显式选页时先换算为每页，再乘目标阶段自己的页数。
function Set-WbCycleFallback($Stage, $Rates) {
    if (-not $Stage.WorkKey -or -not $Rates.ContainsKey($Stage.WorkKey)) { return }
    $source = $Rates[$Stage.WorkKey]
    $Stage.RateSeconds = $source.UnitRate * $Stage.Factor
    $Stage.RateSource = "沿用同 Die 阶段 $($source.Key) 的实测速率，按目标工作量折算"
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
    $blockMaps = @{}
    foreach ($seg in $chain) {
        $index = Get-WbSessionRecords $seg.Session $activePlan $blockMaps
        if ($index.Remapped) { [void]$diag.Add("$($seg.Session.Name) 使用了不同的 Block 地址，已按多个 MP 步骤一致的实际地址和计划组宽核对") }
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
            $info.LastProgress = $record.LastProgress
            $info.ProgressCheckpoints = $record.ProgressCheckpoints
            $info.ProgressRate = $record.ProgressRate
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
            $info.Points = $record.Points; $info.FirstPoint = $record.FirstPoint; $info.LastPoint = $record.LastPoint
            $info.Issue = $record.Issue
            [void]$infos.Add($info)
        }
        [void]$allInfos.Add($infos)
        $plannedN = $step.GroupCount
        if ($step.Physical -and $step.BlockCount -gt 0) { $plannedN = $step.BlockCount }
        $workKey = ''
        if ($step.WorkKey) { $workKey = $step.WorkKey + '|' + (Get-WbStepMode $step.Folder) }
        $pagerdKey = ''
        if ($step.PagerdKey) { $pagerdKey = $step.PagerdKey + '|' + (Get-WbStepMode $step.Folder) }
        [void]$stageList.Add(@{
                WorkKey = $workKey; PagerdKey = $pagerdKey; MeasuredUnitRate = $null
                WorkTotal = $step.WorkTotal; WorkDone = 0L; WorkUnit = $step.WorkUnit
                TrackPages = $step.TrackPages; SampleUnits = 0L
                UnitRate = $null; Factor = $step.Factor; PageCount = $step.PageCount; BlockCount = $step.BlockCount
                ProgressUnit = $(if ($step.WorkUnit -eq '页（按组）') { '组' } elseif ($step.WorkUnit -eq '页' -and -not $step.TrackPages) { '块' } else { $step.WorkUnit })
                Index = $step.Index; Key = $step.Key; Folder = $step.Folder; Kind = $step.Kind; Prefix = $step.Prefix
                FixedSeconds = $step.FixedSeconds; DoneOnRecord = $step.DoneOnRecord
                Duplication = $step.Duplication; GroupCount = $step.GroupCount; DelayMs = $step.DelayMs; N = $plannedN
                ObservedFirst = $null; ObservedLast = $null; ObservedSeconds = 0.0; Progress = $null; ProgressMax = $null
                RateSeconds = $null; RateSource = $null; Checkpoints = @(); RemainingSeconds = $null; Evidence = $null
                Status = 'NotStarted'; Note = $null; Matched = $null; Segments = 0
            })
    }

    # 第二遍：判定状态与剩余
    $lastChainSeg = $chain[$chain.Count - 1]
    # 仅索引实测速率，禁止用预测值或人工填写值继续推算下一步。
    $rates = @{}
    $pagerdRates = @{}
    foreach ($source in $history) {
        if ($source.Status -eq 'Done') { Add-WbMeasuredRate $rates $source; Add-WbPagerdRate $pagerdRates $source }
    }
    for ($i = 0; $i -lt $stageList.Count; $i++) {
        if ($i -gt 0) { Add-WbMeasuredRate $rates $stageList[$i - 1]; Add-WbPagerdRate $pagerdRates $stageList[$i - 1] }
        $st = $stageList[$i]
        $infos = $allInfos[$i]
        $stepCycleAllowed = Test-WbCycleStepAllowed $st
        $issue = $activePlan.Steps[$i].WorkIssue
        foreach ($inf in $infos) { if (-not $issue -and $inf.Issue) { $issue = $inf.Issue } }
        if ($issue) {
            $st.Status = 'NeedsConfirm'; $st.Note = $issue
            if ($diag.Count -lt 20) { [void]$diag.Add("阶段 $($st.Key) 需核对：$issue") }
            if ($infos.Count -eq 0) { continue }
        }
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
                Set-WbOnceEstimate $st $rates $Estimates $pagerdRates
            }
            else {
                if ($stepCycleAllowed) {
                    Set-WbCycleFallback $st $rates
                    if ($st.RateSeconds -gt 0) {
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
        if ($issue) { continue }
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
                $st.RateSeconds = $latest.Rate
                $st.RateSource = "本阶段实测（$($latest.Segment.Session.Name)）"
                $st.Checkpoints = @(@{ Cycle = $latest.Evidence.FromCycle; Time = $latest.Evidence.FromTime }, @{ Cycle = $latest.Evidence.ToCycle; Time = $latest.Evidence.ToTime })
                $st.Evidence = $latest.Evidence
                if ($latest.N -eq $st.N) { $st.UnitRate = $st.RateSeconds / $st.Factor }
            }
            $remaining = [double]$st.Duplication
            if ($null -ne $doneMin) { $remaining = [double]$st.Duplication - $doneMin }
            # 已进入后续阶段，且当前段所有计划组都覆盖了 0 到目标减 1：这是零起始的完整循环。
            if ($laterStarted -and $remaining -eq 1 -and $infos.Count -eq 1 -and $null -ne $st.GroupCount -and $startB.Count -eq $st.N) {
                $zeroBased = $true
                foreach ($b in $infos[0].Order) {
                    $bl = $infos[0].Blocks[$b]
                    if ($bl.MinC -ne 0 -or $bl.MaxC -ne ($st.Duplication - 1) -or $bl.Count -ne $st.Duplication) { $zeroBased = $false; break }
                }
                if ($zeroBased) { $remaining = 0; $st.Progress = $st.Duplication; $st.ProgressMax = $st.Duplication }
            }
            if ($st.GroupCount -and $startB.Count -lt $st.N -and $remaining -le 0) {
                $st.Status = 'NeedsConfirm'; $st.Note = '日志没有覆盖全部计划 Block，无法确认循环完成'
            }
            elseif ($reset) {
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
                    Set-WbCycleFallback $st $rates
                }
                if ($null -ne $st.RateSeconds) {
                    $st.RemainingSeconds = $remaining * ($st.N * $st.RateSeconds + $st.DelayMs / 1000.0); $st.Status = 'Estimated'
                    if ($null -eq $latest) { $st.Note = '本段检查点不足，未单独测速' }
                }
                else { $st.Status = 'Unknown'; $st.Note = '暂无可用于测速的检查点' }
            }
        }
        else {
            if ($st.Prefix -eq 'pagerd') {
                $inf = $infos[-1]
                if ($inf.ProgressCheckpoints -gt 0) {
                    $st.Progress = [double]$inf.LastProgress
                    $st.ProgressMax = 100
                    $st.WorkDone = $st.Progress
                    if ($inf.ProgressRate -gt 0) {
                        $st.UnitRate = $inf.ProgressRate
                        $st.MeasuredUnitRate = [double]$inf.ProgressRate
                        $st.RateSource = "根据本轮 pagerd 的 $($inf.ProgressCheckpoints) 个进度检查点拟合"
                    }
                }
                if ($laterStarted -or $st.Progress -eq 100) {
                    $st.Status = 'Done'; $st.RemainingSeconds = 0.0
                } else {
                    Set-WbOnceEstimate $st $rates $Estimates $pagerdRates
                }
            }
            elseif ($st.WorkTotal -gt 0) {
                Set-WbWorkProgress $st $infos
                if ($st.WorkDone -eq $st.WorkTotal) {
                    $st.Status = 'Done'; $st.RemainingSeconds = 0.0
                    $st.Note = $(if ($st.ProgressUnit -eq '组') { "已覆盖 JSON 全部 $($st.ProgressMax) 个计划组" } else { "已覆盖 JSON 全部 $($st.WorkTotal) $($st.WorkUnit)" })
                }
                elseif ($laterStarted) {
                    $st.Status = 'Done'; $st.RemainingSeconds = 0.0
                    $st.UnitRate = $null
                    $st.Note = '已进入后续步骤，本阶段记录不全，不作为测速依据'
                }
                else { Set-WbOnceEstimate $st $rates $Estimates $pagerdRates }
            }
            elseif ($st.DoneOnRecord -or $laterStarted) { $st.Status = 'Done'; $st.RemainingSeconds = 0.0 }
            elseif ($null -ne $st.FixedSeconds) {
                $st.RemainingSeconds = [math]::Max(0, [double]$st.FixedSeconds - $st.ObservedSeconds)
                $st.Status = 'Estimated'; $st.RateSource = 'JSON 等待时长'
            }
            elseif ($st.Prefix -in @('vtdistribution','vt','readmargin','program','read')) {
                Set-WbOnceEstimate $st $rates $Estimates $pagerdRates
            }
            else { $st.Status = 'ObservedOnly'; $st.Note = '末尾单次阶段没有完成标记，剩余时间未知' }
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
        TimingVersion = 3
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
