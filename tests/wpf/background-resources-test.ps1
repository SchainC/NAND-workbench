# 不加载 WPF 窗口；仅在独立临时目录运行真实 worker，并为 UI 边界使用桩。
$ErrorActionPreference = 'Stop'
$app = (Resolve-Path (Join-Path $PSScriptRoot '..\..\app')).ProviderPath
foreach ($name in 'TaskStore', 'NandParser', 'NandTiming', 'SessionSync') { . (Join-Path $app ($name + '.ps1')) }
$run = Join-Path ([IO.Path]::GetTempPath()) ('wb-background-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($run)
$script:checks = 0
function Assert-True($Condition, [string]$Message) { if (-not $Condition) { throw $Message }; $script:checks++ }
function Write-Fixture([string]$Path, [string]$Text) { [IO.File]::WriteAllText($Path, $Text, [Text.UTF8Encoding]::new($true)) }
$root = Join-Path $run 'logs'; [void][IO.Directory]::CreateDirectory($root)
$planPath = Join-Path $root 'example.json'
$base = Join-Path $root 'session001.dat'; $history = Join-Path $root 'session002.dat'; $next = Join-Path $root 'session003.dat'; $second = Join-Path $root 'session004.dat'; $unrelated = Join-Path $root 'session999.dat'
$now = [datetimeoffset]([datetime]'2026-12-03 11:00:00')
$planText = '{"root":{"program_01":{"folder":"program","specifiedblock":["100"],"duplication":100},"delay_01":{"folder":"delay","interval(s)":60}}}'
Write-Fixture $planPath $planText
Write-Fixture $base "<Script> $planPath`n<Die> 85`n[20261203-100000]program_01 <block> 100 <cycle> 0`n[20261203-100100]program_01 <block> 100 <cycle> 50`n"
Write-Fixture $history "<Script> $planPath`n<Die> 85`n[20261203-090000]program_01 <block> 100 <cycle> 0`n"
Write-Fixture $next "<Script> $planPath`n<Die> 85`n[20261203-100200]program_01 <block> 100 <cycle> 100`n"
Write-Fixture $second "<Script> $planPath`n<Die> 85`n[20261203-100300]delay_01 <state> running`n"
Write-Fixture $unrelated ("<Script> unrelated.json`n<Die> 72`n" + ('x' * 280000))
$plan = New-WbPlan $planPath
$session = Read-WbSession $base
$bomHeader = Read-WbSessionHeader $base
Assert-True ($bomHeader.Script -eq $planPath -and $bomHeader.Die -eq '85' -and $bomHeader.FirstEventTime -eq $session.FirstEventTime) 'UTF-8 BOM header screening must agree with full parsing'
$ansiPath = Join-Path $root 'session-ansi.dat'
$ansiText = "<Script> $planPath`r`n<Die> 85`r`n[20261203-100000]program_01 <block> 100 <cycle> 0`r`n"
[IO.File]::WriteAllBytes($ansiPath, [Text.Encoding]::Default.GetBytes($ansiText)) # encoding-lint: allow (ANSI fixture mirrors the parser's ANSI fallback)
$ansiHeader = Read-WbSessionHeader $ansiPath; $ansiFull = Read-WbSession $ansiPath
Assert-True ($ansiHeader.Script -eq $ansiFull.Script -and $ansiHeader.Die -eq $ansiFull.Die -and $ansiHeader.FirstEventTime -eq $ansiFull.FirstEventTime) 'ANSI header screening must agree with full parsing'
$longHeadPath = Join-Path $root 'session-long-head.dat'
$longHeadText = "<Script> $planPath`r`n<Die> 85`r`n" + ('x' * 66000) + "`r`n[20261203-100000]program_01 <block> 100 <cycle> 0`r`n"
[IO.File]::WriteAllText($longHeadPath, $longHeadText, [Text.Encoding]::ASCII)
$longHead = Read-WbSessionHeader $longHeadPath; $longFull = Read-WbSession $longHeadPath
Assert-True ($longHead.Script -eq $longFull.Script -and $longHead.Die -eq $longFull.Die -and $null -eq $longHead.FirstEventTime -and $null -ne $longFull.FirstEventTime) 'events beyond the 64 KiB screening window must remain unknown to the header filter and available to full validation'
$inputSegment = @{ Session = $session; Relation = 'NewSegment'; Plan = $plan; BasePlan = $plan; Anything = $session }
$plan.Extra = $session
$t = Get-WbTiming -Plan $plan -Segments @($inputSegment, $inputSegment) -Now $now.LocalDateTime
Assert-True ($session.Text -and $plan.Extra -and -not $t.Chain[0].Session.ContainsKey('Text') -and -not $t.Plan.ContainsKey('Extra') -and -not $t.Chain[0].ContainsKey('Anything')) 'timing must snapshot, not mutate or retain the input'
Assert-True ($t.PreviousSegments[0].Session.Path -eq $base -and $t.Chain[0].Session.Script -eq $planPath -and $t.Chain[0].Plan.Path -eq $planPath -and $t.Chain[0].BasePlan.Path -eq $planPath -and $t.Chain[0].Relation -eq 'NewSegment') 'timing snapshot lost binding metadata'
$malformedPath = Join-Path $root 'session-malformed.dat'
Write-Fixture $malformedPath ("<Script> $planPath`n<Die> 85`n" +
    "[20261203-100000]program_01 <block> 100 <cycle> 0`n" +
    "[20260230-100100]program_01 <block> 100 <cycle> 20`n" +
    "[20261203-100200]program_01 <block> 100 <cycle> 9223372036854775808`n" +
    "[20261203-100300]program_01 <block> 100 <cycle> 1 Progress:999`n" +
    "[20261203-100400]program_01 <block> 100 <cycle> 100oops`n" +
    "[20261203-100500]program_01 <block> 100 <cycle> 2 Progress:-10`n" +
    "[20261203-100600]program_01 <block> 100 <cycle> 3 Progress:NaN`n")
$malformedSession = Read-WbSession $malformedPath
$malformedSegment = @{ Session = $malformedSession; Relation = 'NewSegment'; Plan = $plan; BasePlan = $plan }
$malformedIndex = Get-WbSessionRecords $malformedSession $plan
Assert-True (-not $malformedIndex.Trusted -and $malformedIndex.Records['program_01'].Count -eq 1 -and $malformedIndex.Diagnostics.Count -eq 6) 'partial cycle and invalid Progress tokens must be rejected before changing record totals'
$malformedTiming = Get-WbTiming -Plan $plan -Segments @($malformedSegment) -Now $now.LocalDateTime
Assert-True (-not $malformedTiming.ParseTrusted -and $null -eq $malformedTiming.Eta -and $malformedTiming.Status -eq 'Unknown' -and @($malformedTiming.Stages | Where-Object { $_.Status -ne 'NeedsConfirm' }).Count -eq 0) 'untrusted log evidence must not produce a final ETA'
$validTiming = Get-WbTiming -Plan $plan -Segments @(@{ Session = $session; Relation = 'NewSegment'; Plan = $plan }) -Now $now.LocalDateTime
Assert-True ($validTiming.ParseTrusted -and @($validTiming.ParseDiagnostics).Count -eq 0) 'valid independent session remains trusted'
$rawPlanPath = Join-Path $root 'raw-plan.json'; $rawSessionPath = Join-Path $root 'session-raw.dat'
Write-Fixture $rawPlanPath '{"root":{"readrawdata_01":{"folder":"readrawdata","specifiedblock":["100"],"duplication":1}}}'
$rawPlan = New-WbPlan $rawPlanPath
Write-Fixture $rawSessionPath "<Script> $rawPlanPath`n<Die> 85`n[20261203-100000]readrawdata_01 <block> 100`n[20261203-100100]readrawdata_01 <block> 999oops`n"
$rawSession = Read-WbSession $rawSessionPath
$rawIndex = Get-WbSessionRecords $rawSession $rawPlan
$rawTiming = Get-WbTiming -Plan $rawPlan -Segments @(@{ Session = $rawSession; Relation = 'NewSegment'; Plan = $rawPlan }) -Now $now.LocalDateTime
Assert-True (-not $rawIndex.Trusted -and $rawIndex.Records['readrawdata_01'].Count -eq 1 -and $rawIndex.Diagnostics.Count -eq 1 -and -not $rawTiming.ParseTrusted -and $rawTiming.Stages[0].Status -eq 'NeedsConfirm') 'malformed explicit block in readrawdata must not mark the planned block complete'
$rawDonePath = Join-Path $root 'session-raw-done.dat'
Write-Fixture $rawDonePath "<Script> $rawPlanPath`n<Die> 85`n[20261203-100000]readrawdata_01 <block> 100`n"
$rawDoneSession = Read-WbSession $rawDonePath
$rawDoneTiming = Get-WbTiming -Plan $rawPlan -Segments @(@{ Session = $rawDoneSession; Relation = 'NewSegment'; Plan = $rawPlan }) -Now $now.LocalDateTime
Assert-True ($rawDoneTiming.Status -eq 'Done' -and $rawDoneTiming.Stages[0].Status -eq 'Done' -and $rawDoneTiming.Stages[0].Progress -eq 1 -and $rawDoneTiming.Stages[0].ProgressMax -eq 1) 'readrawdata step becomes Done once every planned group is covered'
# 单次 read 步骤：一条 <block> 记录代表一个计划组（如 0-3），按覆盖组数判断进行中/完成，不能当成最后一步缺标记。
$readPlanPath = Join-Path $root 'read-plan.json'; $readOnePath = Join-Path $root 'session-read-one.dat'
$readTwoPath = Join-Path $root 'session-read-two.dat'; $readThreePath = Join-Path $root 'session-read-three.dat'
Write-Fixture $readPlanPath '{"root":{"read_0001":{"folder":"Cycle_end FBC RRon","specifiedblock":["0-3","100-103","200-203"],"duplication":"1"}}}'
$readPlan = New-WbPlan $readPlanPath
Write-Fixture $readOnePath "<Script> $readPlanPath`n<Die> 85`n[20261203-100000]read_0001 <block>0000 <cycle>00000000`n"
Write-Fixture $readTwoPath "<Script> $readPlanPath`n<Die> 85`n[20261203-100000]read_0001 <block>0000 <cycle>00000000`n[20261203-100100]read_0001 <block>0100 <cycle>00000000`n"
Write-Fixture $readThreePath "<Script> $readPlanPath`n<Die> 85`n[20261203-100000]read_0001 <block>0000 <cycle>00000000`n[20261203-100100]read_0001 <block>0100 <cycle>00000000`n[20261203-100200]read_0001 <block>0200 <cycle>00000000`n"
$readOneTiming = Get-WbTiming -Plan $readPlan -Segments @(@{ Session = (Read-WbSession $readOnePath); Relation = 'NewSegment'; Plan = $readPlan }) -Now ([datetime]'2026-12-03 10:01:10')
Assert-True ($readOneTiming.Status -ne 'LikelyDone' -and -not $readOneTiming.Complete -and $readOneTiming.Stages[0].Status -eq 'Unknown' -and $readOneTiming.Stages[0].Progress -eq 1 -and $readOneTiming.Stages[0].ProgressMax -eq 3) 'a started single read step must report group progress instead of LikelyDone'
$readTwoTiming = Get-WbTiming -Plan $readPlan -Segments @(@{ Session = (Read-WbSession $readTwoPath); Relation = 'NewSegment'; Plan = $readPlan }) -Now ([datetime]'2026-12-03 10:01:10')
Assert-True ($readTwoTiming.Status -eq 'Estimated' -and $readTwoTiming.Complete -and $readTwoTiming.Eta -eq ([datetime]'2026-12-03 10:02:00') -and $readTwoTiming.Stages[0].Progress -eq 2 -and [math]::Abs([double]$readTwoTiming.Stages[0].RemainingSeconds - 60) -lt 0.001) 'partial single read estimates remaining time from observed Block reads'
$readThreeTiming = Get-WbTiming -Plan $readPlan -Segments @(@{ Session = (Read-WbSession $readThreePath); Relation = 'NewSegment'; Plan = $readPlan }) -Now ([datetime]'2026-12-03 10:01:10')
Assert-True ($readThreeTiming.Status -eq 'Done' -and $readThreeTiming.Complete -and $readThreeTiming.Stages[0].Status -eq 'Done' -and $readThreeTiming.Stages[0].Progress -eq 3 -and $readThreeTiming.Stages[0].ProgressMax -eq 3 -and $readThreeTiming.Stages[0].Note -like '*全部 3 个计划组*') 'single read step becomes Done after all planned groups appear in Block reads'
$isolationRoot = Join-Path $run 'sync-isolation'; [void][IO.Directory]::CreateDirectory($isolationRoot)
$badPlanPath = Join-Path $isolationRoot 'bad-plan.json'; $goodPlanPath = Join-Path $isolationRoot 'good-plan.json'
Write-Fixture $badPlanPath $planText; Write-Fixture $goodPlanPath $planText
$badBasePath = Join-Path $isolationRoot 'session-bad001.dat'; $goodBasePath = Join-Path $isolationRoot 'session-good001.dat'; $goodNextPath = Join-Path $isolationRoot 'session-good002.dat'
Write-Fixture $badBasePath "<Script> $badPlanPath`n<Die> 85`n[20261203-100000]program_01 <block> 100 <cycle> 0`n[20261203-100100]program_01 <block> 100 <cycle> 50`n"
Write-Fixture $goodBasePath "<Script> $goodPlanPath`n<Die> 85`n[20261203-100000]program_01 <block> 100 <cycle> 0`n[20261203-100100]program_01 <block> 100 <cycle> 50`n"
Write-Fixture $goodNextPath "<Script> $goodPlanPath`n<Die> 85`n[20261203-100200]program_01 <block> 100 <cycle> 100`n"
$badPlan = New-WbPlan $badPlanPath; $goodPlan = New-WbPlan $goodPlanPath
$badBaseSession = Read-WbSession $badBasePath; $goodBaseSession = Read-WbSession $goodBasePath
$badDue = $now.AddHours(1).ToString('o')
$badBindingTask = New-WbTask -Title 'bad binding' -Kind 'NandEta' -Due $now.AddHours(1) -AutoSync $true -Binding @{
    die='85'; script=$badPlanPath; planPath=$badPlanPath; planHash=$badPlan.Sha256; eta=$badDue; etaKind='final'
    lastEventTime='not-a-time'; segments=@(@{sessionPath=$badBasePath;relation='NewSegment';json=$badPlanPath})
}
$goodBindingTask = New-WbTask -Title 'good binding' -Kind 'NandEta' -Due $now.AddHours(1) -AutoSync $true -Binding @{
    die='85'; script=$goodPlanPath; planPath=$goodPlanPath; planHash=$goodPlan.Sha256; eta=$now.AddHours(1).ToString('o'); etaKind='final'
    lastEventTime=$goodBaseSession.LastEventTime.ToString('o'); segments=@(@{sessionPath=$goodBasePath;relation='NewSegment';json=$goodPlanPath})
}
$nullSegmentDue = $now.AddHours(2).ToString('o')
$nullSegmentTask = New-WbTask -Title 'null segment binding' -Kind 'NandEta' -Due $nullSegmentDue -AutoSync $true -Binding @{
    die='85'; script=$goodPlanPath; planPath=$goodPlanPath; planHash=$goodPlan.Sha256; eta=$nullSegmentDue; etaKind='final'; segments=@($null)
}
$isolatedState = New-WbState; $isolatedState.tasks = @($badBindingTask, $nullSegmentTask, $goodBindingTask); [void](Set-WbLogRoots $isolatedState @($isolationRoot))
$isolationCache = @{}
$isolatedScan = Invoke-WbSyncScan -Roots @($isolationRoot) -State $isolatedState -Now $now -Cache $isolationCache
Assert-True ($badBindingTask.binding.lastEventTime -eq 'not-a-time' -and $badBindingTask.due -eq $badDue -and $badBindingTask.binding.segments.Count -eq 1 -and $badBindingTask.binding.pending -eq 'needsConfirm') 'invalid chain time must preserve its binding and ETA and mark only that task for confirmation'
Assert-True (@($isolatedScan.Notes | Where-Object { $_ -like '*原绑定的最后记录时间无效*' }).Count -eq 1 -and $goodBindingTask.binding.segments.Count -eq 2) ('bad binding must not stop an independent valid binding from auto-merging: ' + (ConvertTo-Json -InputObject @{ Notes=$isolatedScan.Notes; Segments=@($goodBindingTask.binding.segments).Count; Candidates=$isolatedScan.Candidates; AutoMerged=$isolatedScan.AutoMerged } -Depth 5 -Compress))
Assert-True ($nullSegmentTask.binding.pending -eq 'needsConfirm' -and $nullSegmentTask.due -eq $nullSegmentDue -and $isolatedScan.Updated -notcontains $nullSegmentTask.id -and @($isolatedScan.Notes | Where-Object { $_ -like '*绑定 session 记录无效*' }).Count -eq 1) 'a null persisted segment must only mark its task and leave other ETA updates running'
$repairRoot = Join-Path $run 'sync-parse-repair'; [void][IO.Directory]::CreateDirectory($repairRoot)
$repairPlanPath = Join-Path $repairRoot 'repair-plan.json'; $repairSessionPath = Join-Path $repairRoot 'session-repair001.dat'
Write-Fixture $repairPlanPath $planText
Write-Fixture $repairSessionPath "<Script> $repairPlanPath`n<Die> 85`n[20261203-100000]program_01 <block> 100 <cycle> 0`n[20261203-100100]program_01 <block> 100 <cycle> 50`n"
$repairPlan = New-WbPlan $repairPlanPath; $repairSession = Read-WbSession $repairSessionPath
$repairDue = $now.AddHours(1).ToString('o')
$repairTask = New-WbTask -Title 'parse repair' -Kind 'NandEta' -Due $repairDue -AutoSync $true -Binding @{
    die='85'; script=$repairPlanPath; planPath=$repairPlanPath; planHash=$repairPlan.Sha256; eta=$repairDue; etaKind='final'
    lastEventTime=$repairSession.LastEventTime.ToString('o'); segments=@(@{sessionPath=$repairSessionPath;relation='NewSegment';json=$repairPlanPath})
}
$repairState = New-WbState; $repairState.tasks = @($repairTask); [void](Set-WbLogRoots $repairState @($repairRoot)); $repairCache = @{}
[void](Invoke-WbSyncScan -Roots @($repairRoot) -State $repairState -Now $now -Cache $repairCache)
$corruptText = [IO.File]::ReadAllText($repairSessionPath, [Text.Encoding]::UTF8).Replace('[20261203-100100]', "[20261203-100030]program_01 <block> 100 <cycle> 25 Progress:NaN`n[20261203-100100]")
[IO.File]::WriteAllText($repairSessionPath, $corruptText, [Text.UTF8Encoding]::new($true))
$corruptScan = Invoke-WbSyncScan -Roots @($repairRoot) -State $repairState -Now $now -Cache $repairCache
[IO.File]::WriteAllText($repairSessionPath, $corruptText.Replace('Progress:NaN', 'Progress:25'), [Text.UTF8Encoding]::new($true))
$repairedScan = Invoke-WbSyncScan -Roots @($repairRoot) -State $repairState -Now $now -Cache $repairCache
Assert-True ($repairTask.binding.pending -eq $null -and $repairTask.binding.lastEventTime -eq $repairSession.LastEventTime.ToString('o') -and $repairedScan.Updated -notcontains $repairTask.id -and @($corruptScan.Notes | Where-Object { $_ -like '*日志字段无效*' }).Count -gt 0) 'a trusted reparse clears only a resolved parse warning even when the final timestamp is unchanged'
$badBaseWriter = [IO.File]::AppendText($badBasePath); $badBaseWriter.WriteLine('[20261203-100130]program_01 <block> 100 <cycle> 75'); $badBaseWriter.Dispose()
$badBindingTask.binding.lastEventTime = $badBaseSession.LastEventTime.ToString('o')
$fixedScan = Invoke-WbSyncScan -Roots @($isolationRoot) -State $isolatedState -Now $now -Cache $isolationCache
Assert-True ($badBindingTask.binding.lastEventTime -ne 'not-a-time' -and $badBindingTask.binding.lastEventTime -match '10:01:30' -and $fixedScan.Updated -contains $badBindingTask.id) 'corrected chain time and changed session must be reanalyzed on the next scan'
$state = New-WbState
[void](Set-WbLogRoots $state @($root))
$script:headReads = @{}; $script:fullReads = @{}
$readHead = ${function:Read-WbSessionHeader}; $readFull = ${function:Read-WbSession}
function Read-WbSessionHeader($Path) {
    $script:headReads[$Path] = 1 + [int]$script:headReads[$Path]
    if ($script:failHeaderPath -eq $Path) { throw 'synthetic transient header read failure' }
    & $readHead $Path
}
function Read-WbSession($Path) { $script:fullReads[$Path] = 1 + [int]$script:fullReads[$Path]; & $readFull $Path }
$idle = Invoke-WbSyncScan -Roots @($root, (Join-Path $run 'missing-root')) -State $state -Now $now -Cache @{}
Assert-True ($idle.Scanned -eq 0 -and -not $idle.Ok -and $headReads.Count -eq 0 -and $fullReads.Count -eq 0) 'idle local scan enumerated data or hid root failure'
$task = New-WbTask -Title 'fixture' -Kind 'NandEta' -AutoSync $true -Binding @{
    die='85'; script=$planPath; planPath=$planPath; planHash=$plan.Sha256; etaKind='provisional'; unknownStages=@()
    segments=@(@{sessionPath=$base;relation='NewSegment';json=$planPath}); lastEventTime=$session.LastEventTime.ToString('o')
}
$state.tasks = @($task)
$cache = @{}
$a = Invoke-WbSyncScan -Root $root -State $state -Now $now -Cache $cache
$b = Invoke-WbSyncScan -Root $root -State $state -Now $now -Cache $cache
Assert-True ($a.Candidates.Count -eq 1 -and $b.Candidates.Count -eq 1 -and $a.AutoMerged.Count -eq 0 -and $b.AutoMerged.Count -eq 0 -and $fullReads.Count -eq 0) 'ambiguous continuations changed with identical signatures or read full logs'
Assert-True ($headReads[$unrelated] -eq 1 -and -not $headReads.ContainsKey($base)) 'unrelated cached header or bound path handling is incorrect'
$task.binding.pendingSession = $null
# 已完成任务的历史路径也仍占用，不能分配给另一项正在进行的任务。
$done = New-WbTask -Title 'done' -Kind 'NandEta' -Binding @{ segments = @(@{sessionPath=$second;relation='NewSegment';json=$planPath}) }
Set-WbTaskStatus $done 'Done'; $state.tasks = @($task,$done)
$guard = [IO.File]::Open($planPath, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
try {
    $c = Invoke-WbSyncScan -Root $root -State $state -Now $now -Cache $cache
    Assert-True ($task.binding.pending -eq 'planChanged' -and $c.AutoMerged.Count -eq 0) 'locked plan was not reported'
} finally { $guard.Dispose() }
# No prior ambiguity: a partial scan can still accept a validated candidate from its accessible root.
$partialRoot = Join-Path $run 'partial-logs'; [void][IO.Directory]::CreateDirectory($partialRoot)
$partialPlan = Join-Path $partialRoot 'example.json'; $partialBase = Join-Path $partialRoot 'session001.dat'
Write-Fixture $partialPlan $planText
Write-Fixture $partialBase "<Script> $partialPlan`n<Die> 85`n[20261203-100000]program_01 <block> 100 <cycle> 0`n[20261203-100100]program_01 <block> 100 <cycle> 50`n"
Write-Fixture (Join-Path $partialRoot 'session002.dat') "<Script> $partialPlan`n<Die> 85`n[20261203-090000]program_01 <block> 100 <cycle> 0`n"
Write-Fixture (Join-Path $partialRoot 'session003.dat') "<Script> $partialPlan`n<Die> 85`n[20261203-100200]program_01 <block> 100 <cycle> 100`n"
$partialSession = Read-WbSession $partialBase; $partialPlanDoc = New-WbPlan $partialPlan
$partialTask = New-WbTask -Title 'partial' -Kind 'NandEta' -AutoSync $true -Binding @{
    die='85'; script=$partialPlan; planPath=$partialPlan; planHash=$partialPlanDoc.Sha256; etaKind='provisional'; unknownStages=@()
    segments=@(@{sessionPath=$partialBase;relation='NewSegment';json=$partialPlan}); lastEventTime=$partialSession.LastEventTime.ToString('o')
}
$partialState = New-WbState; $partialState.tasks = @($partialTask); [void](Set-WbLogRoots $partialState @($partialRoot, (Join-Path $run 'missing-root')))
$partialWriter = [IO.File]::AppendText($partialBase); $partialWriter.WriteLine('[20261203-100130]program_01 <block> 100 <cycle> 75'); $partialWriter.Dispose()
$partialCache = @{}
$d = Invoke-WbSyncScan -Roots @(Get-WbLogRoots $partialState) -State $partialState -Now $now -Cache $partialCache
Assert-True (-not $d.Ok -and $d.AutoMerged.Count -eq 0 -and $partialTask.binding.segments.Count -eq 1 -and @($d.Notes | Where-Object { $_ -like '*候选覆盖不完整*' }).Count -eq 1 -and $d.Updated -contains $partialTask.id) ('partial binding update failed: ' + (ConvertTo-Json $d -Depth 5 -Compress))
$fullRetry = Invoke-WbSyncScan -Root $partialRoot -State $partialState -Now $now -Cache $partialCache
Assert-True ($fullRetry.Ok -and $fullRetry.AutoMerged.Count -eq 1 -and $partialTask.binding.segments.Count -eq 2) 'a complete retry must auto-merge the unique valid candidate'

# Two real candidates establish durable ambiguity; a missing root, a transient head read failure,
# and an empty cache after restart must not reduce it to a single candidate.
$collision = Join-Path $root 'session005.dat'
Write-Fixture $collision "<Script> $planPath`n<Die> 85`n[20261203-100400]program_01 <block> 100 <cycle> 100`n"
$ambiguous = New-WbTask -Title 'ambiguous' -Kind 'NandEta' -AutoSync $true -Binding @{
    die='85'; script=$planPath; planPath=$planPath; planHash=$plan.Sha256; etaKind='provisional'; unknownStages=@()
    segments=@(@{sessionPath=$base;relation='NewSegment';json=$planPath}); lastEventTime=$session.LastEventTime.ToString('o')
}
$ambiguousState = New-WbState; $ambiguousState.tasks = @($ambiguous); [void](Set-WbLogRoots $ambiguousState @($root))
$ambiguousCache = @{}
$firstAmbiguous = Invoke-WbSyncScan -Root $root -State $ambiguousState -Now $now -Cache $ambiguousCache
Assert-True ($firstAmbiguous.Candidates.Count -eq 1 -and $ambiguous.binding.pendingConflict) 'two matching continuations must establish a pending conflict'
$partialAmbiguous = Invoke-WbSyncScan -Roots @($root, (Join-Path $run 'missing-root')) -State $ambiguousState -Now $now -Cache $ambiguousCache
Assert-True (-not $partialAmbiguous.Ok -and $partialAmbiguous.AutoMerged.Count -eq 0 -and $ambiguous.binding.pendingConflict) 'a missing root must preserve known ambiguity'
$script:failHeaderPath = $collision
$headerFailure = Invoke-WbSyncScan -Root $root -State $ambiguousState -Now $now -Cache @{}
Assert-True ($headerFailure.AutoMerged.Count -eq 0 -and $ambiguous.binding.pendingConflict) 'a transient header read failure must preserve known ambiguity'
$script:failHeaderPath = $null
$coldRestart = Invoke-WbSyncScan -Root $root -State $ambiguousState -Now $now -Cache @{}
Assert-True ($coldRestart.AutoMerged.Count -eq 0 -and $ambiguous.binding.pendingConflict -and $ambiguous.binding.pending -eq 'needsConfirm') 'a cold cache must not auto-merge a previously ambiguous continuation'

# 仅提取定义；用真实运行空间 + 伪状态写入/计时器检查 WPF 事务，不启动图形窗口。
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $app 'WorkbenchWpf.ps1'), [ref]$tokens, [ref]$errors)
if ($errors) { throw $errors[0] }
$functions = @('Get-WbSyncFingerprint','Reset-SyncCache','Remove-SyncResources','Stop-SyncScan','Clear-SyncJob','Start-SyncScan','Get-WbSourceStatusSignature','Set-NandCompletionSeen','Publish-NandCompletionNotification','Send-NandResultNotifications','Complete-SyncScan','Test-WbUiVisible','Request-WbUiRefresh','Request-TaskUiRefresh','Invoke-WbFlushUiDirty','Update-VisibleUiTimer','Test-WbTimeBoundaryCrossed','Test-WbLocalDateRollover','Update-WbPageTimeBounds','Get-WbNandOverdueIdSignature','Update-SettingsSyncStatus','Get-DueSortKey','Get-WbTaskUiSignature','Request-ReminderSchedule','Set-ReminderTimerInterval','Update-Reminders','Start-WbStaggeredStartupTasks','Stop-WbStaggeredStartupTasks')
foreach ($node in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in $functions }, $false)) { . ([scriptblock]::Create($node.Extent.Text)) }
$syncAssignment = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq '$script:SyncCode' }, $false)
. ([scriptblock]::Create($syncAssignment.Extent.Text))
$script:AppDir = $app; $script:StateDir = Join-Path $run 'state'; $script:State = $state
$script:Sync = @{ Cache = @{}; Generation = 0 }
$script:Ui = @{ SettingsLast = @{Text=''}; SettingsSourceHint = @{Text=''}; SettingsMessages = @{Text=''} }
$script:PagesLoaded = @{Todo=$true; Settings=$true}
$script:UiDirty = @{ Overview=$false; Todo=$false; Settings=$false; NavBadge=$false; Status=$false }; $script:CurrentPage = 'Overview'
$script:PageTimeBounds = @{ Overview=$null; Todo=$null }
$script:LastLocalDate = [datetime]::Today
$script:Window = @{ IsVisible=$false; WindowState='Minimized' }; $script:ContentRendered = $true
$script:redraws = 0; $script:failSave = $true; $script:saves = 0; $script:notifications = @()
function Ensure-ModuleLoaded($Names) { }
function Update-StatusBar { $script:UiDirty.Status=$false }
function Update-NavBadge { $script:UiDirty.NavBadge=$false }
function Update-Overview { $script:redraws++; $script:UiDirty.NavBadge=$false; $script:UiDirty.Status=$false }
function Update-Todo { $script:redraws++; $script:UiDirty.NavBadge=$false; $script:UiDirty.Status=$false }
function Update-Settings { $script:redraws++ }
function Write-AppLog($Text) { }
function Save-CurrentState {
    $script:saves++
    if($script:failSave){ throw 'synthetic save fault' }
    [void][IO.Directory]::CreateDirectory($script:StateDir)
    [IO.File]::WriteAllText((Join-Path $script:StateDir 'state.json'), (ConvertTo-Json $script:State -Depth 10 -Compress), [Text.UTF8Encoding]::new($false))
    $script:StateNeedsSave = $false
    Request-ReminderSchedule
}
function Save-State { Save-CurrentState }
function Send-WbNotification { param($Title,$TaskTitle,$Detail,$TaskId,$Status) $script:notifications += @{TaskId=$TaskId;Status=$Status} }
function New-TestTimer {
    $timer = [pscustomobject]@{ Enabled=$false; Interval=[TimeSpan]::Zero }
    $timer | Add-Member ScriptMethod Start { $this.Enabled = $true }
    $timer | Add-Member ScriptMethod Stop { $this.Enabled = $false }
    return $timer
}
$script:SyncCompletionTimer = New-TestTimer; $script:UiTimer = New-TestTimer
$script:StateNeedsSave = $true
function Finish-TestScan {
    Assert-True ($script:Sync.Busy -and $script:SyncCompletionTimer.Enabled) 'active job did not enable its timer'
    if (-not $script:Sync.Async.AsyncWaitHandle.WaitOne(15000)) { Stop-SyncScan; throw 'worker timed out' }
    Complete-SyncScan
    Assert-True (-not $script:Sync.Busy -and -not $script:SyncCompletionTimer.Enabled -and -not $script:Sync.Ps -and -not $script:Sync.Rs -and -not $script:Sync.Async) 'finished worker leaked resources or polling'
}
Start-SyncScan $false; Finish-TestScan
Assert-True ($script:saves -eq 1 -and $script:Sync.Cache.Count -eq 0 -and $script:Sync.SaveFailed) 'failed save published a worker signature'
$script:failSave = $false
$task = Find-WbTask $state $task.id
Start-SyncScan $false
$before = $script:saves
Set-WbTaskStatus $task 'Done'; Finish-TestScan
Assert-True ($script:saves -eq $before -and $script:Sync.Cache.Count -eq 0) 'task completion did not discard in-flight result'
Set-WbTaskStatus $task 'InProgress'
Start-SyncScan $false; Finish-TestScan
Assert-True ($script:Sync.Cache.Count -gt 0 -and -not $script:Sync.SaveFailed) 'accepted replay did not publish signatures'
$afterFirstAcceptedSave = $script:saves
$script:UiDirty = @{ Overview=$false; Todo=$false; Settings=$false; NavBadge=$false; Status=$false }
Start-SyncScan $false; Finish-TestScan
Assert-True ($script:saves -eq $afterFirstAcceptedSave) 'an unchanged scan rewrote state.json'
Assert-True (-not $script:UiDirty.Overview -and -not $script:UiDirty.Todo -and -not $script:UiDirty.Settings -and $script:UiDirty.Status -and -not $script:UiDirty.NavBadge -and $script:redraws -eq 0 -and $script:Ui.SettingsLast.Text -like '上次检查：*') 'zero-change scan updates sync status text without dirtying Overview/Todo/Settings/NavBadge'
Request-TaskUiRefresh -IncludeSettings -Status
Assert-True ($script:redraws -eq 0 -and $script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:UiDirty.Settings) 'hidden/minimized sync redrew pages instead of queuing refresh'
$script:Window.IsVisible=$true; $script:Window.WindowState='Normal'; Update-VisibleUiTimer
Assert-True ($script:redraws -eq 1 -and -not $script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:UiDirty.Settings -and -not $script:UiDirty.NavBadge -and -not $script:UiDirty.Status -and $script:UiTimer.Enabled) 'window restore did not flush the active page and shared controls'
$script:CurrentPage='Todo'; Invoke-WbFlushUiDirty
Assert-True ($script:redraws -eq 2 -and -not $script:UiDirty.Todo -and $script:UiDirty.Settings) 'page activation did not flush queued todo refresh'
$script:UiDirty = @{ Overview=$false; Todo=$false; Settings=$false; NavBadge=$false; Status=$false }; $script:CurrentPage='Overview'
$script:LastLocalDate = [datetime]::Today
$script:PageTimeBounds = @{ Overview=$null; Todo=$null }
$redrawsBeforeCleanMin = $script:redraws
$script:Window.IsVisible=$true; $script:Window.WindowState='Minimized'; Update-VisibleUiTimer
Assert-True (-not $script:UiTimer.Enabled -and -not $script:UiDirty.Overview -and -not $script:UiDirty.Todo -and -not $script:UiDirty.Settings -and -not $script:UiDirty.NavBadge -and -not $script:UiDirty.Status) 'clean minimize stops timer without dirtying pages'
$script:Window.WindowState='Normal'; Update-VisibleUiTimer
Assert-True ($script:redraws -eq $redrawsBeforeCleanMin -and $script:UiTimer.Enabled -and -not $script:UiDirty.Overview -and -not $script:UiDirty.Todo -and -not $script:UiDirty.Settings -and -not $script:UiDirty.NavBadge -and -not $script:UiDirty.Status) 'clean minimize restore redraws 0 times'
$script:CurrentPage='Todo'
$redrawsBeforeCleanHide = $script:redraws
$script:Window.IsVisible=$false; $script:Window.WindowState='Normal'; Update-VisibleUiTimer
Assert-True (-not $script:UiTimer.Enabled -and -not $script:UiDirty.Overview -and -not $script:UiDirty.Todo -and -not $script:UiDirty.Settings -and -not $script:UiDirty.NavBadge -and -not $script:UiDirty.Status) 'clean tray hide stops timer without dirtying pages'
$script:Window.IsVisible=$true; Update-VisibleUiTimer
Assert-True ($script:redraws -eq $redrawsBeforeCleanHide -and $script:UiTimer.Enabled -and -not $script:UiDirty.Todo -and -not $script:UiDirty.Overview -and -not $script:UiDirty.Settings -and -not $script:UiDirty.NavBadge -and -not $script:UiDirty.Status) 'clean tray restore redraws 0 times'

# 隐藏期间有真正后台数据变化：延迟到恢复可见时只刷活动页一次。
$script:UiDirty = @{ Overview=$false; Todo=$false; Settings=$false; NavBadge=$false; Status=$false }; $script:CurrentPage='Overview'
$script:Window.IsVisible=$false; Update-VisibleUiTimer
Request-TaskUiRefresh -Status
$redrawsBeforeBgRestore = $script:redraws
$script:Window.IsVisible=$true; Update-VisibleUiTimer
Assert-True ($script:redraws -eq ($redrawsBeforeBgRestore + 1) -and -not $script:UiDirty.Overview -and $script:UiDirty.Todo -and -not $script:UiDirty.NavBadge -and -not $script:UiDirty.Status) 'background data change during hide is flushed once on restore'

# 最小化期间跨过到期边界：标脏但不可见不重画，恢复可见时刷新活动页一次。
$script:UiDirty = @{ Overview=$false; Todo=$false; Settings=$false; NavBadge=$false; Status=$false }; $script:CurrentPage='Overview'
$baseTime = [datetimeoffset]::Now
$script:LastLocalDate = $baseTime.LocalDateTime.Date
$script:State.tasks = @(@{ id='min-due'; kind='Manual'; done=$false; archived=$false; due=$baseTime.AddMinutes(5).ToString('o'); binding=@{} })
Update-WbPageTimeBounds -Page 'Overview' -Now $baseTime
Update-WbPageTimeBounds -Page 'Todo' -Now $baseTime
$script:Window.WindowState='Minimized'; Update-VisibleUiTimer
$minCrossHit = Test-WbTimeBoundaryCrossed 'Overview' $baseTime.AddMinutes(6)
Assert-True ($minCrossHit -and $script:UiDirty.Overview -and -not $script:UiTimer.Enabled -and $null -ne $script:PageTimeBounds.Overview) 'due boundary crossing while minimized marks dirty without redrawing'
$redrawsBeforeMinCrossRestore = $script:redraws
$script:Window.WindowState='Normal'; Update-VisibleUiTimer
Assert-True ($script:redraws -eq ($redrawsBeforeMinCrossRestore + 1) -and -not $script:UiDirty.Overview -and -not $script:UiDirty.NavBadge -and -not $script:UiDirty.Status -and $script:UiTimer.Enabled -and $script:State.tasks.Count -eq 1 -and [string]$script:State.tasks[0].id -eq 'min-due' -and $null -ne $script:PageTimeBounds.Overview) 'boundary-crossed minimize restore flushes active page once without resetting tasks or snapshots'
$uiTimerBinding = @($ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.InvokeMemberExpressionAst] -and $n.Expression.Extent.Text -eq '$script:UiTimer' -and $n.Member.Value -eq 'Add_Tick' }, $true))
if ($uiTimerBinding.Count -ne 1) { throw 'expected exactly one dispatcher UI timer tick binding' }
$uiTickArg = $uiTimerBinding[0].Arguments[0]
if ($uiTickArg -isnot [System.Management.Automation.Language.ScriptBlockExpressionAst]) { throw 'dispatcher UI timer tick callback not found' }
$uiTickText = $uiTickArg.Extent.Text
$uiTimerTickCallback = [scriptblock]::Create($uiTickText.Substring(1, $uiTickText.Length - 2))
$redrawsAfterMinCrossRestore = $script:redraws
& $uiTimerTickCallback
Assert-True ($script:redraws -eq $redrawsAfterMinCrossRestore -and -not $script:UiDirty.Overview -and -not $script:UiDirty.NavBadge -and -not $script:UiDirty.Status -and [string]$script:State.tasks[0].id -eq 'min-due') 'next UI timer tick after boundary-crossed restore causes 0 additional redraws'
$script:UiDirty = @{ Overview=$false; Todo=$false; Settings=$false; NavBadge=$false; Status=$false }

# Completion dispatch is transactional: failed saves do not notify or retain the dedupe key;
# a successful retry writes it before dispatch, and restoring that file suppresses duplicates.
$notifyTask = New-WbTask -Title 'notify' -Kind 'NandEta' -Binding @{ completionDetectedAt=$null }
$state.tasks = @($notifyTask); $state.shown = @{}
$script:StateNeedsSave = $false; $script:failSave = $true
$key = Set-NandCompletionSeen $notifyTask.id 'Done' '2026-12-03T10:10:00+08:00'
Assert-True ($key -and $notifyTask.binding.completionDetectedAt -and $state.shown.ContainsKey($key)) 'completion marker was not staged'
try { Save-CurrentState } catch { [void]$state.shown.Remove($key); $notifyTask.binding.completionDetectedAt = $null }
Assert-True ($script:notifications.Count -eq 0 -and -not $state.shown.ContainsKey($key)) 'failed completion save must not publish or keep its dedupe key'
$script:failSave = $false
$key = Set-NandCompletionSeen $notifyTask.id 'LikelyDone' '2026-12-03T10:10:00+08:00'
Save-CurrentState
Publish-NandCompletionNotification $notifyTask.id $notifyTask.title 'LikelyDone' '2026-12-03T10:10:00+08:00'
$savedState = [System.IO.File]::ReadAllText((Join-Path $script:StateDir 'state.json'), [System.Text.Encoding]::UTF8) | ConvertFrom-Json
Assert-True ($script:notifications.Count -eq 1 -and $savedState.shown.PSObject.Properties.Name -contains $key) 'completion notification was not persisted before publish'
$state.shown[$key] = $savedState.shown.$key
$duplicate = Set-NandCompletionSeen $notifyTask.id 'LikelyDone' '2026-12-03T10:10:00+08:00'
Assert-True (-not $duplicate -and $script:notifications.Count -eq 1) 'restored completion state did not suppress a duplicate notification'

$dueTask = New-WbTask -Title 'due' -Due ([datetimeoffset]::Now.AddMinutes(-1)) -Kind 'Personal'
$state.tasks = @($dueTask); $state.shown = @{}
$script:Ui.StripText = @{Text=''}; $script:Ui.StripPanel = @{Visibility='Collapsed'}
$script:ReminderTimer = New-TestTimer; $script:ReminderRetryAt = $null; $script:failSave = $true; $notificationCount = $script:notifications.Count
$originalGetWbLogRoots = ${function:Get-WbLogRoots}
function Initialize-Notifications { $script:NotifyInitialized = $true }
function Get-WbLogRoots($State) { @() }
$startupReminder = @($ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.ScriptBlockExpressionAst] -and $n.Extent.Text -match 'Update-Reminders; Request-ReminderSchedule' }, $true) | Sort-Object { $_.Extent.Text.Length } | Select-Object -First 1)
if (-not $startupReminder) { throw 'startup reminder callback not found' }
$startupText = $startupReminder.Extent.Text
& ([scriptblock]::Create($startupText.Substring(1, $startupText.Length - 2)))
Set-Item Function:\Get-WbLogRoots $originalGetWbLogRoots
$reminderKey = [string]$dueTask.id + '|' + [string]$dueTask.due
Assert-True (-not $state.shown.ContainsKey($reminderKey) -and $script:notifications.Count -eq $notificationCount -and $script:ReminderTimer.Enabled -and $script:ReminderTimer.Interval.TotalSeconds -ge 1.8 -and $script:ReminderRetryAt -gt [datetimeoffset]::Now) 'startup reminder save failure must roll back, suppress dispatch, and retain its two-second retry'
$reminderTickBindings = @($ast.FindAll({
    param($n)
    $n -is [System.Management.Automation.Language.InvokeMemberExpressionAst] -and
    $n.Expression.Extent.Text -eq '$script:ReminderTimer' -and $n.Member.Value -eq 'Add_Tick'
}, $true))
if ($reminderTickBindings.Count -ne 1) { throw 'expected exactly one dispatcher reminder tick binding' }
$reminderTick = $reminderTickBindings[0].Arguments[0]
if ($reminderTick -isnot [System.Management.Automation.Language.ScriptBlockExpressionAst]) { throw 'dispatcher reminder tick callback not found' }
$tickText = $reminderTick.Extent.Text
$tickCallback = [scriptblock]::Create($tickText.Substring(1, $tickText.Length - 2))
$script:ReminderRetryAt = [datetimeoffset]::Now.AddMilliseconds(-1)
& $tickCallback
Assert-True ($script:saves -ge 2 -and -not $state.shown.ContainsKey($reminderKey) -and $script:ReminderTimer.Enabled -and $script:ReminderTimer.Interval.TotalSeconds -ge 1.8 -and $script:ReminderRetryAt -gt [datetimeoffset]::Now -and $script:NextReminderDue -le [datetimeoffset]::Now) 'a failed actual dispatcher tick must arm another retry and keep its due work eligible'
$script:failSave = $false
Save-CurrentState
Assert-True ($script:ReminderTimer.Enabled -and $script:ReminderTimer.Interval.TotalSeconds -ge 1.9) 'an unrelated save must not cancel the reminder retry backoff'
$script:ReminderRetryAt = [datetimeoffset]::Now.AddMilliseconds(-1)
& $tickCallback
Assert-True ($state.shown.ContainsKey($reminderKey) -and $script:notifications.Count -eq ($notificationCount + 1) -and $null -eq $script:ReminderRetryAt) 'dispatcher retry must persist the due key before dispatching once'

$manualA = New-WbTask -Title 'manual A' -Kind 'NandEta' -Binding @{ completionDetectedAt=$null }
$manualB = New-WbTask -Title 'manual B' -Kind 'NandEta' -Binding @{ completionDetectedAt=$null }
$state.tasks = @($manualA,$manualB); $state.shown = @{}
function Get-NandKey($Timing) { return [string]$Timing.TaskId }
function Find-BoundTask([string]$Key) { return @($script:State.tasks | Where-Object { $_.id -eq $Key })[0] }
$manualResults = @(
    @{ Timing=@{ TaskId=$manualA.id; Status='Done'; LastEventTime=[datetimeoffset]::Now } },
    @{ Timing=@{ TaskId=$manualB.id; Status='LikelyDone'; LastEventTime=[datetimeoffset]::Now.AddSeconds(-1) } }
)
$state.shown = @{ 'existing-key' = 'existing-value' }
$manualA.binding.completionDetectedAt = 'prior-a'
$saveBeforeBatch = $script:saves; $notifyBeforeBatch = $script:notifications.Count
$script:failSave = $true
Send-NandResultNotifications $manualResults
Assert-True ($script:saves -eq ($saveBeforeBatch + 1) -and $script:notifications.Count -eq $notifyBeforeBatch -and $state.shown.Count -eq 1 -and $state.shown['existing-key'] -eq 'existing-value' -and $manualA.binding.completionDetectedAt -eq 'prior-a' -and $null -eq $manualB.binding.completionDetectedAt) 'failed batch save must atomically restore new keys and completion timestamps while preserving prior state'
$script:failSave = $false
$saveBeforeReplay = $script:saves
Send-NandResultNotifications $manualResults
Assert-True ($script:saves -eq ($saveBeforeReplay + 1) -and $script:notifications.Count -eq ($notifyBeforeBatch + 2) -and $state.shown.Count -eq 3 -and $state.shown['existing-key'] -eq 'existing-value') 'manual completion replay must persist once and publish each notification once'

# NAND 同步保存失败回滚：原对象原位恢复字段，表格行 Task 与 State.tasks 引用 100% 一致，且触发任务页刷新标脏。
$rbWriter = [IO.File]::AppendText($base); $rbWriter.WriteLine('[20261203-100250]program_01 <block> 100 <cycle> 88'); $rbWriter.Dispose()
$rbTask = New-WbTask -Title 'rollback-ref' -Kind 'NandEta' -Due $now.AddHours(3) -AutoSync $true -Binding @{
    die='85'; script=$planPath; planPath=$planPath; planHash=$plan.Sha256; eta=$now.AddHours(3).ToString('o'); etaKind='final'
    lastEventTime=$session.LastEventTime.ToString('o'); pending=$null; pendingSession=$null
    segments=@(@{sessionPath=$base;relation='NewSegment';json=$planPath})
}
$state.tasks = @($rbTask); $state.shown = @{}
$script:StateNeedsSave = $false; $script:LastSyncSaveUtc = [datetimeoffset]::UtcNow
$script:Window.IsVisible=$false; $script:Window.WindowState='Normal'; $script:CurrentPage='Overview'
$script:UiDirty = @{ Overview=$false; Todo=$false; Settings=$false; NavBadge=$false; Status=$false }
$origTaskRef = $state.tasks[0]
$origBindingRef = $rbTask.binding
$origDue = $rbTask.due
$origLastEvent = $rbTask.binding.lastEventTime
$rowObj = [pscustomobject]@{ Task = $state.tasks[0] }
$script:failSave = $true
$savesBeforeRb = $script:saves
$redrawsBeforeRb = $script:redraws
Start-SyncScan $false
Finish-TestScan
$script:failSave = $false
Assert-True ($script:Sync.SaveFailed -and $script:saves -eq ($savesBeforeRb + 1)) 'injected rollback save actually failed during sync commit'
Assert-True ([object]::ReferenceEquals($state.tasks[0], $origTaskRef) -and [object]::ReferenceEquals($rowObj.Task, $state.tasks[0])) 'rollback keeps State.tasks reference identical to rendered row Task'
Assert-True ([object]::ReferenceEquals($origTaskRef.binding, $origBindingRef) -and $origTaskRef.due -eq $origDue -and $origTaskRef.binding.lastEventTime -eq $origLastEvent -and $null -eq $origTaskRef.binding.pending) 'rollback restores due/binding/pending fields in place on original task'
Assert-True ($script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:redraws -eq $redrawsBeforeRb) 'rollback queues Overview/Todo task refresh when hidden without redrawing'
$script:Window.IsVisible=$true; Invoke-WbFlushUiDirty
Assert-True (-not $script:UiDirty.Overview -and [object]::ReferenceEquals($rowObj.Task, $state.tasks[0])) 'visible flush refreshes active page and row.Task still aliases State.tasks after rollback'

# 将主窗口的实际 Closing / Closed 处理程序接到不可见的 WPF 测试窗。
Add-Type -AssemblyName PresentationFramework
Add-Type -Path (Join-Path $app 'lib\Workbench.Runtime.dll')
Add-Type -Path (Join-Path $app 'lib\Workbench.Links.dll')
. (Join-Path $app 'wpf\LinksSupport.ps1')
$stopNode = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Stop-WbLaunchAndProbeServices' }, $false)
. ([scriptblock]::Create($stopNode.Extent.Text))
function Show-CloseConfirmDialog { return @{ Choice='Cancel' } }
function Write-Diag($Text) {}
function Write-Marker {}
function Stop-NandFolderScan {}
function Stop-NandJobs {}
$script:Window = [Windows.Window]::new()
$script:Window.ShowActivated = $false
$script:Window.ShowInTaskbar = $false
$script:Window.Opacity = 0
$script:Window.Width = $script:Window.Height = 1
$script:ForceExit = $script:IsAutomatedRun = $script:Closed = $false
$script:PathProbeService = [Workbench.Runtime.PathProbeService]::new()
$script:PathProbeTimer = [Windows.Threading.DispatcherTimer]::new()
$script:Links = @{ Launcher=[Workbench.Links.LinkLauncher]::new(); LaunchTimer=[Windows.Threading.DispatcherTimer]::new() }
$oldNotify = $global:WbNotify
try {
    foreach ($method in 'Add_Closing','Add_Closed') {
        $handler = $ast.Find({ param($n) $n -is [Management.Automation.Language.InvokeMemberExpressionAst] -and $n.Expression.Extent.Text -eq '$script:Window' -and $n.Member.Value -eq $method }, $true)
        . ([scriptblock]::Create($handler.Extent.Text))
    }
    $script:State.settings.confirmClose = $true
    $script:Window.Show()
    $script:Window.Close()
    $script:Window.Dispatcher.Invoke([Action]{},[Windows.Threading.DispatcherPriority]::ApplicationIdle)
    Assert-True ($script:Window.IsVisible -and !$script:ClosePromptActive -and !$script:PathProbeService.IsDisposed -and $script:Links.Launcher.IsWorkerAlive) 'Cancel keeps probe and STA launcher alive'
    $script:State.settings.confirmClose = $false
    $script:State.settings.closeToTray = $true
    $global:WbNotify = @{ TrayIcon=$true }
    $script:Window.Close()
    Assert-True (!$script:Window.IsVisible -and !$script:Closed) 'Close to tray hides without Closed'
    $script:Window.Show()
    $svc = $script:PathProbeService
    [void]$svc.Submit($run,$svc.NextGeneration(),$true,'LogRoot')
    $deadline = [datetime]::UtcNow.AddSeconds(3)
    do { $completed = $svc.DrainResults(); Start-Sleep -Milliseconds 10 } until ($completed.Count -or [datetime]::UtcNow -gt $deadline)
    Assert-True ($completed[0].State -eq 'Accessible' -and $script:Links.Launcher.IsWorkerAlive) 'Probe succeeds after tray restore'
    $script:ForceExit = $true
    $script:PathProbeTimer.Start()
    $script:Links.LaunchTimer.Start()
    Start-WbStaggeredStartupTasks
    Assert-True ($script:StartupTaskTimer.IsEnabled -and $script:StartupTaskQueue.Count) 'startup queue still pending before closing'
    $script:Window.Close()
    Assert-True (!$script:StartupTaskTimer.IsEnabled -and !$script:StartupTaskQueue.Count -and !$script:StartupTaskSw.IsRunning) 'Closed cancels pending startup tasks'
    $deadline = [datetime]::UtcNow.AddSeconds(2)
    while ($script:Links.Launcher.IsWorkerAlive -and [datetime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 5 }
    Assert-True ($script:Closed -and $svc.IsDisposed -and !$script:PathProbeTimer.IsEnabled -and !$script:Links.LaunchTimer.IsEnabled -and !$script:Links.Launcher.IsWorkerAlive) 'Closed stops both timers and disposes both services'
} finally {
    $global:WbNotify = $oldNotify
    Stop-WbLaunchAndProbeServices
}
Write-Output "PASS: $script:checks isolated checks ($run)"
