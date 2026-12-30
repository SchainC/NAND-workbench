# 合成日志验证计时规则。仅在临时目录创建测试脚本、日志和缓存。
$ErrorActionPreference = 'Stop'
$app = (Resolve-Path (Join-Path $PSScriptRoot '..\..\app')).Path
foreach ($module in 'TaskStore','NandParser','NandTiming','SessionSync') { . (Join-Path $app "$module.ps1") }
$dir = Join-Path ([IO.Path]::GetTempPath()) ('nand-work-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($dir)
$planPath = Join-Path $dir 'sample.json'
$logPath = Join-Path $dir 'session1.dat'
$now = [datetime]'2026-12-03 10:01:00'
$script:checks = 0
function Assert-Work($condition, $description) {
    if (-not $condition) { throw $description }
    $script:checks++
}
function Write-WorkFile($path,$text) { [IO.File]::WriteAllText($path, $text, [Text.UTF8Encoding]::new($false)) }
function Invoke-WorkTiming($json, $lines, $estimates = @{}) {
    Write-WorkFile $planPath $json
    Write-WorkFile $logPath ("<Script> $planPath`n<Die> 25`n" + ($lines -join "`n") + "`n")
    $plan = New-WbPlan $planPath
    Get-WbTiming -Plan $plan -Segments @(@{Session=(Read-WbSession $logPath); Plan=$plan; Relation='NewSegment'}) -Now $now -Estimates $estimates
}

$blocks = '{"program_01":{"folder":"A","specifiedblock":[0,1,2,3,4,5,6,7,8,9]},"program_02":{"folder":"B","specifiedblock":[11,12,13,14]}}'
$program = @(foreach ($i in 0..9) { "[$($now.AddSeconds(10*$i).ToString('yyyyMMdd-HHmmss'))]program_01 <block>$i" })
$t = Invoke-WorkTiming $blocks $program
Assert-Work ($t.Stages[1].RemainingSeconds -eq 40) '10 组写入每组 10 秒，4 组应为 40 秒'
$t = Invoke-WorkTiming $blocks ($program + '[20261203-100300]program_02 <block>11')
Assert-Work ($t.Stages[1].RemainingSeconds -eq 30) '本阶段仅一个记录时按剩余三组计算'
$t = Invoke-WorkTiming $blocks ($program + '[20261203-100300]program_02 <block>11' + '[20261203-100305]program_02 <block>12')
Assert-Work ($t.Stages[1].RemainingSeconds -eq 10) '本阶段测速优先'

$pages = '{
 "read_01":{"folder":"A","specifiedblock":["0-3","4-7"],"page":["0-2",6],"MP":true},
 "read_02":{"folder":"B","specifiedblock":["8-11","12-15","16-19"],"page":["8-9"],"MP":true},
 "read_03":{"folder":"C","specifiedblock":["0-3","4-7"],"MP":true},
 "read_04":{"folder":"D","specifiedblock":["0-3","4-7"],"page":[],"MP":true},
 "read_05":{"folder":"E","specifiedblock":["0-3","4-7"],"page":[1],"MP":true,"readRR":true},
 "read_06":{"folder":"F","specifiedblock":["0-3","3-7"],"MP":true},
 "read_07":{"folder":"G","specifiedblock":["0-3","0-3"],"MP":true},
 "read_08":{"folder":"H","specifiedblock":["0-3"],"page":["4-1"],"MP":true}
}'
$reads = @('[20261203-100000]read_01 <block>1','[20261203-100001]read_01 <block>2','[20261203-100008]read_01 <block>4')
$t = Invoke-WorkTiming $pages $reads
Assert-Work ($t.Stages[0].Progress -eq 2 -and $t.Stages[0].WorkTotal -eq 8) 'MP 按组去重，页范围包含两端'
Assert-Work ($t.Stages[1].RemainingSeconds -eq 12) '3 组 × 2 页 × 2 秒'
foreach ($i in 2..4) { Assert-Work ($t.Stages[$i].Status -eq 'Unknown') "缺页配置或模式不同不能借用 $i" }
foreach ($i in 5..7) { Assert-Work ($t.Stages[$i].Status -eq 'NeedsConfirm') "重复、交叠、逆序范围需确认 $i" }

$vt = '{
 "vtdistribution_01":{"folder":"VT","bMode":"TLC","specifiedblock":["8-9"],"page":[0,1,2,"6-8"],"steplen":3},
 "vtdistribution_02":{"folder":"VT","bMode":"TLC","specifiedblock":[11],"page":["0-2"],"steplen":3},
 "vtdistribution_03":{"folder":"VT","bMode":"TLC","specifiedblock":[11],"page":["0-2"],"steplen":1},
 "ReadMargin_01":{"folder":"Margin","bMode":"TLC","specifiedblock":[11],"page":["0-2"]}
}'
$events = @('[20261203-100000]vtdistribution_01 <Block>8 <iPageNum>0 <VT>1',
    '[20261203-100001]vtdistribution_01 <Block>8 <iPageNum>0 <VT>1',
    '[20261203-100004]vtdistribution_01 <Block>8 <iPageNum>6 <VT>1')
$t = Invoke-WorkTiming $vt $events
Assert-Work ($t.Stages[0].Progress -eq 2 -and $t.Stages[0].ProgressMax -eq 4 -and $t.Stages[0].RemainingSeconds -eq 8) '按实际 Block 与三页首地址去重'
Assert-Work ($t.Stages[1].RemainingSeconds -eq 4) '下一段 VT 用自己的页组数'
Assert-Work ($t.Stages[2].Status -eq 'Unknown' -and $t.Stages[3].Status -eq 'Unknown') '不同步长及 Margin 不能套用 VT'
$first = Read-WbSession $logPath
$plan = New-WbPlan $planPath
$null = Invoke-WorkTiming $vt @('[20261203-200000]vtdistribution_01 <Block>8 <iPageNum>6','[20261203-200004]vtdistribution_01 <Block>9 <iPageNum>0')
$t = Get-WbTiming $plan @(@{Session=$first;Plan=$plan;Relation='NewSegment'},@{Session=(Read-WbSession $logPath);Plan=$plan;Relation='Continue'}) $now
Assert-Work ($t.Stages[0].Progress -eq 3 -and $t.Stages[0].RemainingSeconds -eq 4) '续跑去重并排除停机时间'
$t = Invoke-WorkTiming $vt ($events + '[20261203-100010]vtdistribution_01 <Block>8 <iPageNum>4')
Assert-Work ($t.Stages[0].Status -eq 'NeedsConfirm') '不能把未选中的页用于测速'

$remap = '{
 "erase_01":{"folder":"A","specifiedblock":["0-1","8-9"],"MP":true},
 "program_02":{"folder":"B","specifiedblock":["0-1","8-9"],"MP":true},
 "vtdistribution_03":{"folder":"VT","specifiedblock":["0-1","8-9"],"bMode":"TLC","page":["0-2"]}
}'
$a = @('[20261203-100000]erase_01 <block>0','[20261203-100001]erase_01 <block>4')
$b = @('[20261203-100010]program_02 <block>0','[20261203-100011]program_02 <block>4')
$t = Invoke-WorkTiming $remap $a
Assert-Work ($t.Stages[0].Status -eq 'NeedsConfirm') '单一阶段的地址不一致不能擅自认定换块'
$t = Invoke-WorkTiming $remap ($a + $b + '[20261203-100013]vtdistribution_03 <block>4 <iPageNum>0' + '[20261203-100015]vtdistribution_03 <block>5 <iPageNum>0')
Assert-Work ($t.Stages[0].Status -eq 'Done' -and $t.Stages[2].RemainingSeconds -eq 4 -and $t.Diagnostics.Count) '同一布局换块后 VT 覆盖映射出的连续物理地址'
$t = Invoke-WorkTiming $remap ($a + $b[0] + '[20261203-100011]program_02 <block>6')
Assert-Work ($t.Stages[0].Status -eq 'NeedsConfirm') '两组地址不一致不能建立映射'

$t = Invoke-WorkTiming '{"pagerd_1":{"folder":"P"}}' @('[20261203-100000]pagerd_1 Progress:0 page:0-0','[20261203-100040]pagerd_1 Progress:40 page:0-0')
Assert-Work ($t.Stages[0].ProgressUnit -eq '%' -and $t.Stages[0].RemainingSeconds -eq 60) '百分比从 0 开始'

$fit = Invoke-WorkTiming '{"pagerd_1":{"folder":"P"}}' @(
    '[20261203-095950]pagerd_1 <status> start',
    '[20261203-100000]pagerd_1 Progress:0 page:0-0',
    '[20261203-100020]pagerd_1 Progress:10 page:0-0',
    '[20261203-100030]pagerd_1 Progress:30 page:0-0'
)
Assert-Work ([math]::Abs($fit.Stages[0].RemainingSeconds - 65) -lt 0.0001 -and $fit.Stages[0].RateSource -like '*3 个进度检查点*') '中间检查点参与拟合，普通启动日志不参与'
$plan = New-WbPlan $planPath
$replay = Get-WbTiming $plan @(@{Session=(Read-WbSession $logPath); Plan=$plan; Relation='NewSegment'}) $now.AddHours(5)
Assert-Work ($replay.Eta -eq $fit.Eta -and $replay.Stages[0].RateSeconds -eq $fit.Stages[0].RateSeconds) '同一份日志在不同时间计算的估时一致'

$pagerd = '{
 "pagerd_01":{"specifiedblock":["0-3","4-7"],"page":[3,6,9],"duplication":1000000,"MP":true},
 "pagerd_02":{"specifiedblock":["8-11","12-15"],"page":[3,6,9],"duplication":1000000,"MP":true},
 "loop_01":{"goto":"pagerd_02","duplication":2},
 "pagerd_03":{"specifiedblock":["8-11","12-15"],"page":[3,6,9],"duplication":500000,"MP":true},
 "pagerd_04":{"specifiedblock":["8-11"],"page":[3,6,9],"duplication":1000000,"MP":true},
 "pagerd_05":{"specifiedblock":["8-11","12-15"],"page":[4,7,10],"duplication":1000000,"MP":true},
 "pagerd_06":{"specifiedblock":["8-11","12-15"],"page":[3,6,9],"duplication":1000000,"MP":true,"SnapRead":true},
 "read_01":{"folder":"RR 读取","specifiedblock":["0-3","4-7"],"readRR":true}
}'
$progress = @(
    '[20261203-100000]pagerd_01 <status> start',
    '[20261203-100005]pagerd_01 Progress:10 page:0-0',
    '[20261203-100105]pagerd_01 Progress:70 page:0-0',
    '[20261203-100115]pagerd_01 Progress:70 page:0-0'
)
$t = Invoke-WorkTiming $pagerd $progress
$s = $t.Stages
Assert-Work ($s[0].RemainingSeconds -eq 30) 'pagerd 仅以首次出现的百分比时间戳测速'
Assert-Work ($s[1].RemainingSeconds -eq 100 -and $s[3].Key -eq 'pagerd_02@2' -and $s[3].RemainingSeconds -eq 100) '按每百分点耗时估算两个匹配的后续轮，换块后组宽不变'
Assert-Work ($s[5].RemainingSeconds -eq 50 -and $s[7].RemainingSeconds -eq 100) '读次数减半或页号不同但页数相同的后继 pagerd 按实测量折算剩余时间'
Assert-Work ($t.Status -eq 'Partial' -and $t.ProvisionalSeconds -eq 380 -and $t.Unknown.Count -eq 3) '仅 Block 组宽、读取配置不同的后续轮以及 RR 保留待估'
$progress += '[20261203-100135]pagerd_01 Progress:100 page:0-0'
$progress += '[20261203-101000]pagerd_02 Progress:25 page:0-0'
$t = Invoke-WorkTiming $pagerd $progress
Assert-Work ($t.Stages[0].Status -eq 'Done' -and $t.Stages[1].RemainingSeconds -eq 75) '下一轮只有一个检查点时，按前轮实测速率估算剩余百分点'
$t = Invoke-WorkTiming $pagerd ($progress + '[20261203-101020]pagerd_02 Progress:35 page:0-0')
Assert-Work ($t.Stages[1].RemainingSeconds -eq 130 -and $t.Stages[3].RemainingSeconds -eq 200) '下一轮有足够检查点后使用自己的速度，并用于同配置后续轮'
$t = Invoke-WorkTiming $pagerd ($progress + '[20261203-101020]pagerd_02 Progress:5 page:0-0' + '[20261203-101030]pagerd_02 Progress:15 page:0-0')
Assert-Work ($t.Stages[1].RemainingSeconds -eq 85) '百分比回退后使用新一轮检查点'

# 已知前一次 pagerd 时间后，不同读次数/页数的后续 pagerd 不再显示「未知」
$ladder = '{"pagerd_101":{"specifiedblock":["0-3"],"page":[3,6],"duplication":100000,"MP":true},"pagerd_102":{"specifiedblock":["0-3"],"page":[3,6],"duplication":300000,"MP":true},"pagerd_103":{"specifiedblock":["0-3"],"page":[1,2,3,4],"duplication":100000,"MP":true}}'
$ladderLog = @(
    '[20261203-100000]pagerd_101 <status> start',
    '[20261203-100010]pagerd_101 Progress:0 page:3',
    '[20261203-100610]pagerd_101 Progress:50 page:3',
    '[20261203-101210]pagerd_101 Progress:100 page:3',
    '[20261203-101300]pagerd_102 <status> start'
)
$tl = Invoke-WorkTiming $ladder $ladderLog
# pagerd_101 0→100% 用 720 秒 -> 7.2 秒/百分点；pagerd_102 读次数 3 倍 -> 整轮 2160 秒；b 已开始但未给进度按 100% 剩余估算；pagerd_103 页数 2 倍 -> 整轮 1440 秒
Assert-Work ($tl.Stages[1].Status -eq 'Estimated' -and [math]::Abs($tl.Stages[1].RemainingSeconds - 2160) -lt 0.01 -and $tl.Stages[2].Status -eq 'Estimated' -and [math]::Abs($tl.Stages[2].RemainingSeconds - 1440) -lt 0.01 -and $tl.Unknown.Count -eq 0 -and $tl.Status -eq 'Estimated') '已知一次 pagerd 后按读次数与页数比例估算后续不同规格 pagerd'

# 已完成 pagerd 只有一个百分比点（无法拟合斜率），用其实测起止总耗时作为后续轮折算依据
$doneOnly = '{"pagerd_201":{"specifiedblock":["0-3"],"page":[3],"duplication":100000},"pagerd_202":{"specifiedblock":["0-3"],"page":[3],"duplication":200000}}'
$doneLog = @(
    '[20261203-100000]pagerd_201 <status> start',
    '[20261203-101000]pagerd_201 Progress:50 page:3',
    '[20261203-102000]pagerd_201 <status> complete',
    '[20261203-102005]pagerd_202 <status> start'
)
$td = Invoke-WorkTiming $doneOnly $doneLog
Assert-Work ($td.Stages[0].Status -eq 'Done' -and $td.Stages[0].MeasuredUnitRate -eq $null -and $td.Stages[1].Status -eq 'Estimated' -and [math]::Abs($td.Stages[1].RemainingSeconds - 2400) -lt 0.01 -and $td.Stages[1].RateSource -match '实测整轮耗时' -and $td.Unknown.Count -eq 0) '前一轮 pagerd 只有总耗时时也能供后续读次数不同的轮次借用'

# 读模式（ON/OFF）、组宽、额外读配置不同仍不跨组借用，且估算速率不接力放大
$iso = '{"pagerd_301":{"folder":"x_RRon","specifiedblock":["0-3"],"page":[3],"duplication":100000},"pagerd_302":{"folder":"x_RRoff","specifiedblock":["0-3"],"page":[3],"duplication":100000},"pagerd_303":{"folder":"g_RRon","specifiedblock":["0-7"],"page":[3],"duplication":100000},"pagerd_304":{"folder":"s_RRon","specifiedblock":["0-3"],"page":[3],"duplication":100000,"SnapRead":true}}'
$ti = Invoke-WorkTiming $iso @('[20261203-100000]pagerd_301 Progress:0','[20261203-100600]pagerd_301 Progress:100','[20261203-100610]pagerd_302 <status> start')
Assert-Work ($ti.Stages[1].Status -eq 'Unknown' -and $ti.Stages[2].Status -eq 'Unknown' -and $ti.Stages[3].Status -eq 'Unknown') 'ON/OFF 模式、组宽或读配置不同的 pagerd 保持待估不混用'

$cycle = '{"program_1":{"folder":"A","specifiedblock":[0],"duplication":2,"page":[1,2],"delay(ms)":1000},"program_2":{"folder":"B","specifiedblock":[3,4],"duplication":3,"page":["0-3"],"delay(ms)":2000}}'
$t = Invoke-WorkTiming $cycle @('[20261203-100000]program_1 <block>0 <cycle>1','[20261203-100005]program_1 <block>0 <cycle>2')
Assert-Work ($t.Stages[1].RemainingSeconds -eq 54) '循环先扣除源等待，再用目标组数、页数、轮次、等待折算'

$read = '{"read_01":{"folder":"A","specifiedblock":[0,1,2]}}'
$t = Invoke-WorkTiming $read @('[20261203-100000]read_01 <block>0') @{read_01=5}
Assert-Work ($t.Stages[0].Status -eq 'UserEstimate' -and $t.Stages[0].RemainingSeconds -eq 300) '进行中检查点不足可手填剩余分钟'
$t = Invoke-WorkTiming $read @('[20261203-100000]read_01 <block>0','[20261203-100100]read_01 <block>1')
$task = New-WbTask -Title '升级前的任务' -Kind 'NandEta' -Due $now.AddHours(1) -AutoSync $true -Binding @{
    die='25';script=$planPath;planPath=$planPath;planHash=$t.Plan.Sha256;pending='likelyDone';etaKind='final'
    lastEventTime=$t.LastEventTime.ToString('o');segments=@(@{sessionPath=$logPath;relation='NewSegment';json=$planPath})
}
$state = New-WbState; $state.tasks = @($task)
Write-WorkFile (Join-Path $dir 'sync-cache.json') '{"version":2,"analyzed":{"old":"sig"}}'
Assert-Work ($null -eq (Load-WbSyncCache -Dir $dir)) '旧算法缓存必须失效'
$scan = Invoke-WbSyncScan -Root $dir -State $state -Now $now -Cache @{}
Assert-Work ($scan.Updated.Count -eq 1 -and -not $task.binding.pending -and ([datetimeoffset]$task.due).LocalDateTime -eq $now.AddMinutes(1)) '升级时相同尾时间重算原任务'
$scan = Invoke-WbSyncScan -Root $dir -State $state -Now $now -Cache @{}
Assert-Work ($scan.Updated.Count -eq 0) '新算法下相同尾时间不重复更新'
"PASS $script:checks NAND workload checks"
