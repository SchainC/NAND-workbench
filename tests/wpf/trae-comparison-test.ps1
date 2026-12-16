$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $repo 'tools\TraeUsageComparison.ps1')

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Assert-Equal($Actual, $Expected, [string]$Message) {
    if ($Actual -ne $Expected) { throw ("{0}: expected [{1}] actual [{2}]" -f $Message, $Expected, $Actual) }
}

function Assert-Null($Actual, [string]$Message) {
    if ($null -ne $Actual) { throw ("{0}: expected null actual [{1}]" -f $Message, $Actual) }
}

$script:UtcBase = [DateTimeOffset]::new(2026, 12, 15, 2, 0, 0, [TimeSpan]::Zero)
$script:Epoch = [DateTimeOffset]::new(1970, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
$script:BaseEpoch = [long](($script:UtcBase - $script:Epoch).TotalSeconds)

function Format-TestTime([long]$OffsetSeconds, [int]$OffsetHours = 0) {
    $dto = $script:UtcBase.AddSeconds($OffsetSeconds)
    if ($OffsetHours -ne 0) {
        $dto = $dto.ToOffset([TimeSpan]::FromHours($OffsetHours))
        return $dto.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffffzzz", [Globalization.CultureInfo]::InvariantCulture)
    }
    return $dto.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", [Globalization.CultureInfo]::InvariantCulture)
}

function New-TestApiItem {
    param(
        $Id = 'secret-sid-default',
        $Time = $null,
        $Total = 100,
        $InputTokens = 90,
        $OutputTokens = 10,
        $CacheTokens = 80,
        $Calls = 3,
        $DisplayName = 'Model-A',
        $ModelName = 'secret-raw-model-a',
        $Scene = 'chat'
    )
    if (-not $PSBoundParameters.ContainsKey('Time')) { $Time = $script:BaseEpoch }
    return [pscustomobject][ordered]@{
        session_id = $Id
        request_time = $Time
        tokens_usage = $Total
        input_tokens = $InputTokens
        output_tokens = $OutputTokens
        cache_input_tokens = $CacheTokens
        model_call_count = $Calls
        display_name = $DisplayName
        model_name = $ModelName
        app = 'secret-client-app'
        scene = $Scene
        total_cost_currency = 'secret-cost'
        usage_raw = @{ note = 'secret-raw-payload' }
    }
}

function New-TestExcelRow {
    param(
        $Id = 'secret-sid-default',
        $Time = $null,
        $Source = '基础用量',
        $Model = 'Model-A',
        $Total = '100',
        $InputTokens = '90',
        $OutputTokens = '10',
        $CacheRead = '80',
        $CacheWrite = $null,
        $Calls = '3'
    )
    if (-not $PSBoundParameters.ContainsKey('Time')) { $Time = Format-TestTime 0 }
    return [ordered]@{
        TimestampUtc = $Time
        Id = $Id
        Model = $Model
        Client = 'secret-client-ide'
        Source = $Source
        TotalTokens = $Total
        RequestCount = $Calls
        InputTokens = $InputTokens
        OutputTokens = $OutputTokens
        CacheReadTokens = $CacheRead
        CacheWriteTokens = $CacheWrite
        OriginalTokens = $null
        OriginalInput = $null
        OriginalOutput = $null
        OriginalRead = $null
        OriginalWrite = $null
    }
}

function Assert-SingleSerializable($Result, [string]$Label) {
    $json = ConvertTo-Json -InputObject $Result -Depth 12 -Compress
    Assert-True ($json -match '^\s*\{') ($Label + ': 结果应为单个可序列化对象')
    $round = $json | ConvertFrom-Json
    Assert-True ($null -ne $round.Schema) ($Label + ': JSON 往返后缺少 Schema')
    Assert-True ($null -ne $round.Consistent) ($Label + ': JSON 往返后缺少 Consistent')
    $lower = $json.ToLowerInvariant()
    Assert-True ($lower.IndexOf('secret-') -lt 0) ($Label + ': 汇总泄露了会话 ID、成员信息、原始数据或原始字段')
    Assert-True ($lower.IndexOf('usage_raw') -lt 0) ($Label + ': 汇总包含原始字段 usage_raw')
}

# 1. 问答与 CUE 完全一致：时区、模型回退、CUE 按 Source 单列且不参与问答匹配。
$items = @(
    (New-TestApiItem -Id 'secret-sid-001' -Time $script:BaseEpoch -Total 100 -InputTokens 90 -OutputTokens 10 -CacheTokens 80 -Calls 3 -DisplayName 'Model-A'),
    (New-TestApiItem -Id 'secret-sid-002' -Time ($script:BaseEpoch + 60) -Total 50 -InputTokens 40 -OutputTokens 10 -CacheTokens 0 -Calls 1 -DisplayName $null -ModelName 'Model-B'),
    (New-TestApiItem -Id 'secret-sid-cue-000' -Time $script:BaseEpoch -Scene 'cue' -Total 30 -InputTokens $null -OutputTokens $null -CacheTokens $null -Calls 7 -DisplayName 'cue-model' -ModelName 'secret-raw-cue-model')
)
$rows = @(
    (New-TestExcelRow -Id 'secret-sid-001' -Time (Format-TestTime 0) -Total '100' -InputTokens '90' -OutputTokens '10' -CacheRead '80' -CacheWrite '12' -Calls '3' -Model 'Model-A' -Source '基础用量'),
    (New-TestExcelRow -Id 'secret-sid-002' -Time (Format-TestTime 60 8) -Total ([long]50) -InputTokens '40' -OutputTokens '10' -CacheRead '0' -CacheWrite '0' -Calls '1' -Model 'Model-B' -Source '基础用量'),
    (New-TestExcelRow -Id $null -Time (Format-TestTime 0) -Total '30' -InputTokens $null -OutputTokens $null -CacheRead $null -CacheWrite $null -Calls $null -Model 'cue-model' -Source 'CUE 补全')
)
$r = Compare-WbTraeUsage -Items $items -Rows $rows
Assert-Equal $r.Schema 'wb-trae-usage-comparison/2' 'schema'
Assert-True $r.QaConsistent '问答一致'
Assert-True $r.Cue.Consistent '补全一致'
Assert-True $r.Consistent '完全一致的问答与 CUE 行应判为一致'
Assert-Equal $r.Counts.ApiItems 2 'api qa items'
Assert-Equal $r.Counts.ApiCueItems 1 'api cue items'
Assert-Equal $r.Counts.ApiUnknownSceneItems 0 'api unknown scene items'
Assert-Equal $r.Counts.ExcelRows 3 'excel rows'
Assert-Equal $r.Counts.ExcelQaRows 2 'qa rows'
Assert-Equal $r.Counts.ExcelCueRows 1 'cue rows'
Assert-Equal $r.Counts.ExcelQaMissingIdRows 0 'cue 行不应算作缺失 Id'
Assert-Equal $r.Counts.MatchedIds 2 'matched ids'
Assert-Equal $r.Counts.MatchedApiItems 2 'matched api items'
Assert-Equal $r.Counts.MatchedExcelQaRows 2 'matched excel rows'
Assert-Equal $r.Counts.ApiOnlyIds 0 'api only ids'
Assert-Equal $r.Counts.ExcelOnlyIds 0 'excel only ids'
Assert-Equal $r.Tokens.TotalTokens.Compared 2 'total compared'
Assert-Equal $r.Tokens.TotalTokens.Equal 2 'total equal'
Assert-Equal $r.Tokens.TotalTokens.Mismatch 0 'total mismatch'
Assert-Equal $r.Tokens.TotalTokens.ApiSum 150 'total api sum'
Assert-Equal $r.Tokens.TotalTokens.ExcelSum 150 'total excel sum'
Assert-Equal $r.Tokens.TotalTokens.Difference 0 'total difference'
Assert-Null $r.Tokens.TotalTokens.MaxAbsDifference 'total max diff'
Assert-Equal $r.Tokens.InputTokens.Equal 2 'input equal'
Assert-Equal $r.Tokens.InputTokens.ApiSum 130 'input api sum'
Assert-Equal $r.Tokens.OutputTokens.Equal 2 'output equal'
Assert-Equal $r.Tokens.OutputTokens.ApiSum 20 'output api sum'
Assert-Equal $r.Tokens.CacheReadTokens.Equal 2 'cache read equal'
Assert-Equal $r.Tokens.CacheReadTokens.ApiSum 80 'cache read api sum'
Assert-Equal $r.Tokens.ExcelOnlyCacheWriteTokens.KnownRows 2 'excel-only cache write known'
Assert-Equal $r.Tokens.ExcelOnlyCacheWriteTokens.MissingRows 0 'excel-only cache write missing'
Assert-Equal $r.Tokens.ExcelOnlyCacheWriteTokens.Sum 12 'excel-only cache write sum'
Assert-Equal $r.Requests.Compared 2 'requests compared'
Assert-Equal $r.Requests.Equal 2 'requests equal'
Assert-Equal $r.Requests.ApiSum 4 'requests api sum'
Assert-Equal $r.Requests.ExcelSum 4 'requests excel sum'
Assert-Equal $r.Time.Compared 2 'time compared'
Assert-Equal $r.Time.Equal 2 'time equal'
Assert-Equal $r.Time.Mismatch 0 'time mismatch'
Assert-Null $r.Time.MaxAbsDifferenceSeconds 'time max diff'
Assert-Equal $r.Models.Compared 2 'models compared'
Assert-Equal $r.Models.Equal 2 'models equal'
Assert-Equal $r.Models.Mismatch 0 'models mismatch'
Assert-Equal $r.Cue.CountsMatch $true 'cue counts match'
Assert-Equal $r.Cue.CountDifference 0 'cue count difference'
Assert-True $r.Cue.TokensMatch 'cue tokens match'
Assert-Equal $r.Cue.TokenDifference 0 'cue token difference'
Assert-Equal $r.Cue.Api.Items 1 'cue api items'
Assert-Equal $r.Cue.Api.KnownTokenItems 1 'cue api known token items'
Assert-Equal $r.Cue.Api.MissingTokenItems 0 'cue api missing token items'
Assert-Equal $r.Cue.Api.InvalidTokenItems 0 'cue api invalid token items'
Assert-Equal $r.Cue.Api.TotalTokens 30 'cue api total tokens'
Assert-Equal $r.Cue.Excel.Rows 1 'cue excel rows'
Assert-Equal $r.Cue.Excel.KnownTokenRows 1 'cue excel known token rows'
Assert-Equal $r.Cue.Excel.MissingTokenRows 0 'cue excel missing token rows'
Assert-Equal $r.Cue.Excel.InvalidTokenRows 0 'cue excel invalid token rows'
Assert-Equal $r.Cue.Excel.TotalTokens 30 'cue excel total tokens'
Assert-Equal $r.Cue.Excel.BySource.Count 1 'cue by source count'
$cueGroup = $r.Cue.Excel.BySource[0]
Assert-Equal $cueGroup.Source 'CUE 补全' 'cue source'
Assert-Equal $cueGroup.Rows 1 'cue group rows'
Assert-Equal $cueGroup.RowsWithId 0 'cue rows with id'
Assert-Equal $cueGroup.Models.Count 1 'cue models count'
Assert-Equal $cueGroup.Models[0].Model 'cue-model' 'cue model'
Assert-Equal $cueGroup.TotalTokens.KnownRows 1 'cue total known rows'
Assert-Equal $cueGroup.TotalTokens.MissingRows 0 'cue total missing rows'
Assert-Equal $cueGroup.TotalTokens.Sum 30 'cue total sum'
Assert-Equal $cueGroup.InputTokens.KnownRows 0 'cue input known rows'
Assert-Equal $cueGroup.InputTokens.MissingRows 1 'cue input missing rows'
Assert-Equal $cueGroup.CacheWriteTokens.MissingRows 1 'cue cache write missing rows'
Assert-Equal $cueGroup.RequestCount.KnownRows 0 'cue requests known rows'
Assert-Equal $cueGroup.RequestCount.MissingRows 1 'cue requests missing rows'
Assert-Equal $cueGroup.RequestCount.Sum 0 'cue requests sum'
Assert-SingleSerializable $r 'test1'

# 2. Token、调用次数、时间、模型差异和缺值：缺值不能当成 0 或相等。
$items = @(
    (New-TestApiItem -Id 'secret-sid-101' -Time $script:BaseEpoch -Total 200 -InputTokens 150 -OutputTokens 50 -CacheTokens 0 -Calls 2 -DisplayName 'Model-A'),
    (New-TestApiItem -Id 'secret-sid-102' -Time ($script:BaseEpoch + 30) -Total $null -InputTokens 10 -OutputTokens 0 -CacheTokens $null -Calls $null -DisplayName 'Model-A')
)
$rows = @(
    (New-TestExcelRow -Id 'secret-sid-101' -Time (Format-TestTime 60) -Total '201' -InputTokens '150' -OutputTokens '50' -CacheRead $null -CacheWrite '7' -Calls '3' -Model 'Model-B' -Source '基础用量'),
    (New-TestExcelRow -Id 'secret-sid-102' -Time (Format-TestTime 30) -Total '0' -InputTokens $null -OutputTokens '0' -CacheRead $null -CacheWrite $null -Calls '1' -Model 'Model-A' -Source '基础用量')
)
$r = Compare-WbTraeUsage -Items $items -Rows $rows
Assert-True (-not $r.Consistent) '存在字段差异时不能判为一致'
Assert-Equal $r.Tokens.TotalTokens.Compared 1 'total compared'
Assert-Equal $r.Tokens.TotalTokens.Equal 0 'total equal'
Assert-Equal $r.Tokens.TotalTokens.Mismatch 1 'total mismatch'
Assert-Equal $r.Tokens.TotalTokens.ApiMissingOnly 1 'total api missing only'
Assert-Equal $r.Tokens.TotalTokens.ApiSum 200 'total api sum'
Assert-Equal $r.Tokens.TotalTokens.ExcelSum 201 'total excel sum'
Assert-Equal $r.Tokens.TotalTokens.Difference 1 'total difference'
Assert-Equal $r.Tokens.TotalTokens.MaxAbsDifference 1 'total max abs diff'
Assert-Equal $r.Tokens.InputTokens.Compared 1 'input compared'
Assert-Equal $r.Tokens.InputTokens.Equal 1 'input equal'
Assert-Equal $r.Tokens.InputTokens.ExcelMissingOnly 1 'input excel missing only'
Assert-Equal $r.Tokens.OutputTokens.Compared 2 'output compared'
Assert-Equal $r.Tokens.OutputTokens.Equal 2 'output equal'
Assert-Equal $r.Tokens.CacheReadTokens.Compared 0 'cache compared'
Assert-Equal $r.Tokens.CacheReadTokens.Mismatch 0 'cache mismatch'
Assert-Equal $r.Tokens.CacheReadTokens.ExcelMissingOnly 1 'cache excel missing only'
Assert-Equal $r.Tokens.CacheReadTokens.BothMissing 1 'cache both missing'
Assert-Null $r.Tokens.CacheReadTokens.MaxAbsDifference 'cache max diff'
Assert-Equal $r.Tokens.ExcelOnlyCacheWriteTokens.KnownRows 1 'excel-only cache write known'
Assert-Equal $r.Tokens.ExcelOnlyCacheWriteTokens.MissingRows 1 'excel-only cache write missing'
Assert-Equal $r.Tokens.ExcelOnlyCacheWriteTokens.Sum 7 'excel-only cache write sum'
Assert-Equal $r.Requests.Compared 1 'requests compared'
Assert-Equal $r.Requests.Mismatch 1 'requests mismatch'
Assert-Equal $r.Requests.ApiMissingOnly 1 'requests api missing only'
Assert-Equal $r.Requests.ApiSum 2 'requests api sum'
Assert-Equal $r.Requests.ExcelSum 3 'requests excel sum'
Assert-Equal $r.Requests.Difference 1 'requests difference'
Assert-Equal $r.Requests.MaxAbsDifference 1 'requests max abs diff'
Assert-Equal $r.Time.Compared 2 'time compared'
Assert-Equal $r.Time.Equal 1 'time equal'
Assert-Equal $r.Time.Mismatch 1 'time mismatch'
Assert-Equal $r.Time.MaxAbsDifferenceSeconds 60 'time max abs seconds'
Assert-Equal $r.Models.Compared 2 'models compared'
Assert-Equal $r.Models.Equal 1 'models equal'
Assert-Equal $r.Models.Mismatch 1 'models mismatch'
Assert-Equal $r.Models.Mismatches.Count 1 'model mismatch pairs'
Assert-Equal $r.Models.Mismatches[0].ApiModel 'Model-A' 'model mismatch api'
Assert-Equal $r.Models.Mismatches[0].ExcelModel 'Model-B' 'model mismatch excel'
Assert-Equal $r.Models.Mismatches[0].Sessions 1 'model mismatch sessions'
Assert-Equal $r.Cue.Api.Items 0 'no cue api items'
Assert-Equal $r.Cue.Excel.Rows 0 'no cue rows'
Assert-Equal $r.Cue.Excel.BySource.Count 0 'no cue sources'
Assert-True $r.Cue.Consistent '两侧都无 CUE 时应一致'
Assert-SingleSerializable $r 'test2'

# 3a. 同一会话多行：覆盖写到库里的匹配行也不能掩盖另一行差异。
$items = @(
    (New-TestApiItem -Id 'secret-sid-201' -Time $script:BaseEpoch -Total 100 -InputTokens 90 -OutputTokens 10 -CacheTokens 0 -Calls 1 -DisplayName 'Model-A')
)
$rows = @(
    (New-TestExcelRow -Id 'secret-sid-201' -Time (Format-TestTime 0) -Total '200' -InputTokens '190' -OutputTokens '10' -CacheRead '0' -Calls '2' -Model 'Model-A' -Source '基础用量'),
    (New-TestExcelRow -Id 'secret-sid-201' -Time (Format-TestTime 0) -Total '100' -InputTokens '90' -OutputTokens '10' -CacheRead '0' -Calls '1' -Model 'Model-A' -Source '基础用量')
)
$r = Compare-WbTraeUsage -Items $items -Rows $rows
Assert-True (-not $r.Consistent) '重复会话行聚合后不等，不能判为一致'
Assert-Equal $r.Counts.ApiItems 1 'api items'
Assert-Equal $r.Counts.ExcelQaRows 2 'excel qa rows'
Assert-Equal $r.Counts.MatchedIds 1 'matched ids'
Assert-Equal $r.Counts.MatchedApiItems 1 'matched api items'
Assert-Equal $r.Counts.MatchedExcelQaRows 2 'matched excel rows'
Assert-Equal $r.Counts.ExcelQaDuplicateIds 1 'excel duplicate ids'
Assert-Equal $r.Counts.ExcelQaDuplicateExtraRows 1 'excel duplicate extra rows'
Assert-Equal $r.Tokens.TotalTokens.Compared 1 'total compared'
Assert-Equal $r.Tokens.TotalTokens.Mismatch 1 'total mismatch'
Assert-Equal $r.Tokens.TotalTokens.ApiSum 100 'total api sum'
Assert-Equal $r.Tokens.TotalTokens.ExcelSum 300 'total excel sum'
Assert-Equal $r.Tokens.TotalTokens.Difference 200 'total difference'
Assert-Equal $r.Tokens.TotalTokens.MaxAbsDifference 200 'total max abs diff'
Assert-Equal $r.Tokens.CacheReadTokens.Equal 1 'cache read aggregate equal'
Assert-Equal $r.Requests.Mismatch 1 'requests mismatch'
Assert-Equal $r.Requests.MaxAbsDifference 2 'requests max abs diff'
Assert-SingleSerializable $r 'test3a'

# 3b. 同一会话多行求和后恰好等于接口：仍因重复与条数不同不能判为一致。
$items = @(
    (New-TestApiItem -Id 'secret-sid-202' -Time $script:BaseEpoch -Total 100 -InputTokens 90 -OutputTokens 10 -CacheTokens 0 -Calls 3 -DisplayName 'Model-A')
)
$rows = @(
    (New-TestExcelRow -Id 'secret-sid-202' -Time (Format-TestTime 0) -Total '40' -InputTokens '40' -OutputTokens '0' -CacheRead '0' -Calls '1' -Model 'Model-A' -Source '基础用量'),
    (New-TestExcelRow -Id 'secret-sid-202' -Time (Format-TestTime 0) -Total '60' -InputTokens '50' -OutputTokens '10' -CacheRead '0' -Calls '2' -Model 'Model-A' -Source '基础用量')
)
$r = Compare-WbTraeUsage -Items $items -Rows $rows
Assert-True (-not $r.Consistent) '同一会话多行即使聚合相等也不能判为一致'
Assert-Equal $r.Counts.ExcelQaDuplicateIds 1 'excel duplicate ids'
Assert-Equal $r.Counts.ExcelQaDuplicateExtraRows 1 'excel duplicate extra rows'
Assert-Equal $r.Counts.MatchedExcelQaRows 2 'matched excel rows'
Assert-Equal $r.Tokens.TotalTokens.Compared 1 'total compared'
Assert-Equal $r.Tokens.TotalTokens.Equal 1 'total aggregate equal'
Assert-Equal $r.Tokens.TotalTokens.Mismatch 0 'total aggregate mismatch'
Assert-Equal $r.Tokens.TotalTokens.ApiSum 100 'total api sum'
Assert-Equal $r.Tokens.TotalTokens.ExcelSum 100 'total excel sum'
Assert-Equal $r.Tokens.InputTokens.Equal 1 'input aggregate equal'
Assert-Equal $r.Tokens.OutputTokens.Equal 1 'output aggregate equal'
Assert-Equal $r.Tokens.CacheReadTokens.Equal 1 'cache aggregate equal'
Assert-Equal $r.Requests.Equal 1 'requests aggregate equal'
Assert-Equal $r.Requests.ApiSum 3 'requests api sum'
Assert-Equal $r.Requests.ExcelSum 3 'requests excel sum'
Assert-Equal $r.Time.Equal 1 'time equal'
Assert-Equal $r.Models.Equal 1 'models equal'
Assert-SingleSerializable $r 'test3b'

# 3c. 接口侧同一会话多项同样聚合，且重复项仍然使结果不一致。
$items = @(
    (New-TestApiItem -Id 'secret-sid-203' -Time $script:BaseEpoch -Total 40 -InputTokens 40 -OutputTokens 0 -CacheTokens 0 -Calls 1 -DisplayName 'Model-A'),
    (New-TestApiItem -Id 'secret-sid-203' -Time $script:BaseEpoch -Total 60 -InputTokens 50 -OutputTokens 10 -CacheTokens 0 -Calls 2 -DisplayName 'Model-A')
)
$rows = @(
    (New-TestExcelRow -Id 'secret-sid-203' -Time (Format-TestTime 0) -Total '100' -InputTokens '90' -OutputTokens '10' -CacheRead '0' -Calls '3' -Model 'Model-A' -Source '基础用量')
)
$r = Compare-WbTraeUsage -Items $items -Rows $rows
Assert-True (-not $r.Consistent) '接口侧重复会话即使聚合相等也不能判为一致'
Assert-Equal $r.Counts.ApiItems 2 'api items'
Assert-Equal $r.Counts.MatchedApiItems 2 'matched api items'
Assert-Equal $r.Counts.ExcelQaRows 1 'excel qa rows'
Assert-Equal $r.Counts.ApiDuplicateIds 1 'api duplicate ids'
Assert-Equal $r.Counts.ApiDuplicateExtraItems 1 'api duplicate extra items'
Assert-Equal $r.Tokens.TotalTokens.Equal 1 'total aggregate equal'
Assert-Equal $r.Requests.Equal 1 'requests aggregate equal'
Assert-SingleSerializable $r 'test3c'

# 4. 缺失 ID、单边未匹配；CUE 空 Id 不算缺失，也不参与问答计数。
$items = @(
    (New-TestApiItem -Id 'secret-sid-301' -Time $script:BaseEpoch -Total 100 -InputTokens 90 -OutputTokens 10 -CacheTokens 80 -Calls 3 -DisplayName 'Model-A'),
    (New-TestApiItem -Id 'secret-sid-302' -Time $script:BaseEpoch -Total 20 -InputTokens 20 -OutputTokens 0 -CacheTokens 0 -Calls 1 -DisplayName 'Model-A'),
    (New-TestApiItem -Id '' -Time $script:BaseEpoch -Total 7 -InputTokens 7 -OutputTokens 0 -CacheTokens 0 -Calls 1 -DisplayName 'Model-A')
)
$rows = @(
    (New-TestExcelRow -Id 'secret-sid-301' -Time (Format-TestTime 0) -Total '100' -InputTokens '90' -OutputTokens '10' -CacheRead '80' -Calls '3' -Model 'Model-A' -Source '基础用量'),
    (New-TestExcelRow -Id 'secret-sid-303' -Time (Format-TestTime 0) -Total '9' -InputTokens '9' -OutputTokens '0' -CacheRead '0' -Calls '1' -Model 'Model-A' -Source '基础用量'),
    (New-TestExcelRow -Id $null -Time (Format-TestTime 0) -Total '8' -InputTokens '8' -OutputTokens '0' -CacheRead '0' -Calls '1' -Model 'Model-A' -Source '基础用量'),
    (New-TestExcelRow -Id $null -Time (Format-TestTime 0) -Total '30' -InputTokens $null -OutputTokens $null -CacheRead $null -Calls $null -Model 'cue-model' -Source 'CUE 补全')
)
$r = Compare-WbTraeUsage -Items $items -Rows $rows
Assert-True (-not $r.Consistent) '存在缺失 ID 和未匹配会话时不能判为一致'
Assert-Equal $r.Counts.ApiItems 3 'api items'
Assert-Equal $r.Counts.ApiMissingIdItems 1 'api missing id items'
Assert-Equal $r.Counts.ApiDuplicateIds 0 'api duplicate ids'
Assert-Equal $r.Counts.ExcelRows 4 'excel rows'
Assert-Equal $r.Counts.ExcelQaRows 3 'excel qa rows'
Assert-Equal $r.Counts.ExcelQaMissingIdRows 1 'excel qa missing id rows'
Assert-Equal $r.Counts.ExcelCueRows 1 'excel cue rows'
Assert-Equal $r.Counts.MatchedIds 1 'matched ids'
Assert-Equal $r.Counts.MatchedApiItems 1 'matched api items'
Assert-Equal $r.Counts.MatchedExcelQaRows 1 'matched excel rows'
Assert-Equal $r.Counts.ApiOnlyIds 1 'api only ids'
Assert-Equal $r.Counts.ApiOnlyItems 1 'api only items'
Assert-Equal $r.Counts.ExcelOnlyIds 1 'excel only ids'
Assert-Equal $r.Counts.ExcelOnlyQaRows 1 'excel only qa rows'
Assert-Equal $r.Tokens.TotalTokens.Compared 1 'matched only compared'
Assert-Equal $r.Tokens.TotalTokens.ApiSum 100 'matched only api sum'
Assert-Equal $r.Tokens.TotalTokens.ExcelSum 100 'matched only excel sum'
Assert-Equal $r.Cue.Api.Items 0 'cue api items'
Assert-Equal $r.Cue.Api.TotalTokens 0 'cue api tokens'
Assert-Equal $r.Cue.Excel.Rows 1 'cue rows'
Assert-Equal $r.Cue.Excel.BySource.Count 1 'cue source count'
Assert-Equal $r.Cue.Excel.BySource[0].Source 'CUE 补全' 'cue source'
Assert-True (-not $r.Cue.Consistent) '只有 Excel CUE 行时补全不一致'
Assert-Equal $r.Cue.CountsMatch $false 'cue counts mismatch'
Assert-Equal $r.Cue.CountDifference 1 'cue count difference'
Assert-True (-not $r.Cue.TokensMatch) 'cue tokens mismatch'
Assert-Equal $r.Cue.TokenDifference 30 'cue token difference'
Assert-SingleSerializable $r 'test4'

# 5. 空输入与只有 CUE 行：问答侧为空时结构一致，CUE 单独可见。
$r = Compare-WbTraeUsage -Items @() -Rows @()
Assert-True $r.Consistent '两边为空应判为一致'
Assert-True $r.QaConsistent '两边为空时问答应一致'
Assert-True $r.Cue.Consistent '两边为空时补全应一致'
Assert-Equal $r.Counts.ApiItems 0 'empty api items'
Assert-Equal $r.Counts.ApiCueItems 0 'empty api cue items'
Assert-Equal $r.Counts.ApiUnknownSceneItems 0 'empty api unknown scenes'
Assert-Equal $r.Counts.ExcelRows 0 'empty excel rows'
Assert-Equal $r.Counts.MatchedIds 0 'empty matched ids'
Assert-Equal $r.Tokens.TotalTokens.Compared 0 'empty total compared'
Assert-Equal $r.Time.Compared 0 'empty time compared'
Assert-Equal $r.Models.Compared 0 'empty models compared'
Assert-Equal $r.Cue.Api.Items 0 'empty cue api items'
Assert-Equal $r.Cue.Excel.Rows 0 'empty cue rows'
Assert-Equal $r.Cue.Excel.BySource.Count 0 'empty cue sources'
Assert-True $r.Cue.CountsMatch 'empty cue counts match'
Assert-True $r.Cue.TokensMatch 'empty cue tokens match'
Assert-Equal $r.Models.Mismatches.Count 0 'empty model mismatches'
Assert-SingleSerializable $r 'test5-empty'

$cueOnly = @(
    (New-TestExcelRow -Id $null -Time (Format-TestTime 0) -Total '30' -InputTokens $null -OutputTokens $null -CacheRead $null -Calls $null -Model 'cue-model' -Source 'CUE 补全')
)
$r = Compare-WbTraeUsage -Items @() -Rows $cueOnly
Assert-True $r.QaConsistent '只有 CUE 行时问答侧仍一致'
Assert-True (-not $r.Consistent) '只有 Excel CUE 行而缺少 API scene=cue 时整体不一致'
Assert-True (-not $r.Cue.Consistent) '补全条数与 Token 不一致'
Assert-Equal $r.Cue.CountsMatch $false 'cue only counts mismatch'
Assert-Equal $r.Cue.CountDifference 1 'cue only count difference'
Assert-True (-not $r.Cue.TokensMatch) 'cue only tokens mismatch'
Assert-Equal $r.Cue.TokenDifference 30 'cue only token difference'
Assert-Equal $r.Counts.ExcelRows 1 'cue only excel rows'
Assert-Equal $r.Counts.ExcelQaRows 0 'cue only qa rows'
Assert-Equal $r.Counts.ExcelCueRows 1 'cue only cue rows'
Assert-Equal $r.Counts.ApiCueItems 0 'cue only api cue items'
Assert-Equal $r.Cue.Api.Items 0 'cue only cue api items'
Assert-Equal $r.Cue.Excel.Rows 1 'cue only cue summary'
Assert-Equal $r.Cue.Excel.BySource[0].TotalTokens.Sum 30 'cue only total sum'
Assert-SingleSerializable $r 'test5-cue'

# 6. CUE 补全对接 scene=cue：多行按 Source 汇总，缺值只计数不计 0；CUE 行带 Id 也不泄露且不影响问答。
$items = @(
    (New-TestApiItem -Id 'secret-sid-401' -Time $script:BaseEpoch -Total 100 -InputTokens 90 -OutputTokens 10 -CacheTokens 80 -Calls 3 -DisplayName 'Model-A'),
    (New-TestApiItem -Id 'secret-sid-cue-402' -Time $script:BaseEpoch -Scene 'cue' -Total 30 -InputTokens $null -OutputTokens $null -CacheTokens $null -Calls 9 -DisplayName 'cue-model' -ModelName 'secret-raw-cue-402'),
    (New-TestApiItem -Id 'secret-sid-cue-403' -Time $script:BaseEpoch -Scene 'cue' -Total $null -InputTokens $null -OutputTokens $null -CacheTokens $null -Calls 4 -DisplayName 'cue-model' -ModelName 'secret-raw-cue-403')
)
$rows = @(
    (New-TestExcelRow -Id 'secret-sid-401' -Time (Format-TestTime 0) -Total '100' -InputTokens '90' -OutputTokens '10' -CacheRead '80' -CacheWrite '4' -Calls '3' -Model 'Model-A' -Source '基础用量'),
    (New-TestExcelRow -Id 'secret-sid-cue-402' -Time (Format-TestTime 0) -Total '30' -InputTokens $null -OutputTokens $null -CacheRead $null -CacheWrite '5' -Calls $null -Model 'cue-model' -Source 'CUE 补全'),
    (New-TestExcelRow -Id $null -Time (Format-TestTime 0) -Total $null -InputTokens $null -OutputTokens $null -CacheRead $null -CacheWrite $null -Calls $null -Model 'cue-model' -Source 'CUE 补全')
)
$r = Compare-WbTraeUsage -Items $items -Rows $rows
Assert-True $r.QaConsistent 'CUE 行不参与问答比较，问答应一致'
Assert-True (-not $r.Consistent) 'CUE 两侧都有缺 Token 时整体不能判为一致'
Assert-True (-not $r.Cue.Consistent) 'CUE 缺 Token 时补全不能判为一致'
Assert-Equal $r.Counts.ApiItems 1 'api qa items'
Assert-Equal $r.Counts.ApiCueItems 2 'api cue items'
Assert-Equal $r.Counts.ExcelRows 3 'excel rows'
Assert-Equal $r.Counts.ExcelQaRows 1 'excel qa rows'
Assert-Equal $r.Counts.ExcelQaMissingIdRows 0 'excel qa missing id rows'
Assert-Equal $r.Counts.ExcelCueRows 2 'excel cue rows'
Assert-Equal $r.Counts.MatchedIds 1 'matched ids'
Assert-Equal $r.Requests.Compared 1 'requests compared'
Assert-Equal $r.Requests.ApiSum 3 'cue 调用次数不计入问答合计'
Assert-Equal $r.Cue.CountsMatch $true 'cue counts match'
Assert-Equal $r.Cue.CountDifference 0 'cue count difference'
Assert-True (-not $r.Cue.TokensMatch) '缺 Token 时即使已知合计相等也不能判为一致'
Assert-Equal $r.Cue.TokenDifference 0 'cue token difference'
Assert-Equal $r.Cue.Api.Items 2 'cue api items'
Assert-Equal $r.Cue.Api.KnownTokenItems 1 'cue api known token items'
Assert-Equal $r.Cue.Api.MissingTokenItems 1 'cue api missing token items'
Assert-Equal $r.Cue.Api.InvalidTokenItems 0 'cue api invalid token items'
Assert-Equal $r.Cue.Api.TotalTokens 30 'cue api total tokens'
Assert-Equal $r.Cue.Excel.Rows 2 'cue rows'
Assert-Equal $r.Cue.Excel.KnownTokenRows 1 'cue excel known token rows'
Assert-Equal $r.Cue.Excel.MissingTokenRows 1 'cue excel missing token rows'
Assert-Equal $r.Cue.Excel.InvalidTokenRows 0 'cue excel invalid token rows'
Assert-Equal $r.Cue.Excel.TotalTokens 30 'cue excel total tokens'
Assert-Equal $r.Cue.Excel.BySource.Count 1 'cue sources'
$cueGroup = $r.Cue.Excel.BySource[0]
Assert-Equal $cueGroup.Source 'CUE 补全' 'cue source'
Assert-Equal $cueGroup.Rows 2 'cue group rows'
Assert-Equal $cueGroup.RowsWithId 1 'cue rows with id'
Assert-Equal $cueGroup.Models.Count 1 'cue model count'
Assert-Equal $cueGroup.Models[0].Model 'cue-model' 'cue model'
Assert-Equal $cueGroup.Models[0].Rows 2 'cue model rows'
Assert-Equal $cueGroup.TotalTokens.KnownRows 1 'cue total known'
Assert-Equal $cueGroup.TotalTokens.MissingRows 1 'cue total missing'
Assert-Equal $cueGroup.TotalTokens.Sum 30 'cue total sum'
Assert-Equal $cueGroup.InputTokens.KnownRows 0 'cue input known'
Assert-Equal $cueGroup.InputTokens.MissingRows 2 'cue input missing'
Assert-Equal $cueGroup.OutputTokens.MissingRows 2 'cue output missing'
Assert-Equal $cueGroup.CacheReadTokens.MissingRows 2 'cue cache read missing'
Assert-Equal $cueGroup.CacheWriteTokens.KnownRows 1 'cue cache write known'
Assert-Equal $cueGroup.CacheWriteTokens.MissingRows 1 'cue cache write missing'
Assert-Equal $cueGroup.CacheWriteTokens.Sum 5 'cue cache write sum'
Assert-Equal $cueGroup.RequestCount.KnownRows 0 'cue request known'
Assert-Equal $cueGroup.RequestCount.MissingRows 2 'cue request missing'
Assert-SingleSerializable $r 'test6'

# 7. 时间和模型两边都缺失：不能等同于相等，也不能当成零或默认值。
$items = @(
    (New-TestApiItem -Id 'secret-sid-501' -Time $null -Total 100 -InputTokens 90 -OutputTokens 10 -CacheTokens 80 -Calls 3 -DisplayName $null -ModelName $null)
)
$rows = @(
    (New-TestExcelRow -Id 'secret-sid-501' -Time $null -Total '100' -InputTokens '90' -OutputTokens '10' -CacheRead '80' -Calls '3' -Model $null -Source '基础用量')
)
$r = Compare-WbTraeUsage -Items $items -Rows $rows
Assert-True (-not $r.Consistent) '时间和模型都缺失时不能判为一致'
Assert-Equal $r.Tokens.TotalTokens.Equal 1 'tokens still equal'
Assert-Equal $r.Time.Compared 0 'time compared'
Assert-Equal $r.Time.BothMissing 1 'time both missing'
Assert-Equal $r.Time.Equal 0 'time not equal'
Assert-Equal $r.Models.Compared 0 'models compared'
Assert-Equal $r.Models.BothMissing 1 'models both missing'
Assert-Equal $r.Models.Equal 0 'models not equal'
Assert-SingleSerializable $r 'test7'

# 8. API 有 scene=cue 但 Excel 无 CUE 行：补全条数与 Token 单独不一致，且 cue 调用次数不进入问答。
$items = @(
    (New-TestApiItem -Id 'secret-sid-601' -Time $script:BaseEpoch -Total 100 -InputTokens 90 -OutputTokens 10 -CacheTokens 80 -Calls 3 -DisplayName 'Model-A'),
    (New-TestApiItem -Id 'secret-sid-cue-602' -Time $script:BaseEpoch -Scene 'cue' -Total 55 -InputTokens $null -OutputTokens $null -CacheTokens $null -Calls 11 -DisplayName 'cue-model' -ModelName 'secret-raw-cue-602')
)
$rows = @(
    (New-TestExcelRow -Id 'secret-sid-601' -Time (Format-TestTime 0) -Total '100' -InputTokens '90' -OutputTokens '10' -CacheRead '80' -Calls '3' -Model 'Model-A' -Source '基础用量')
)
$r = Compare-WbTraeUsage -Items $items -Rows $rows
Assert-True $r.QaConsistent '问答侧应一致'
Assert-True (-not $r.Consistent) '缺少 Excel CUE 行时整体不能判为一致'
Assert-Equal $r.Requests.Compared 1 'cue 调用不计入问答比较'
Assert-Equal $r.Requests.ApiSum 3 'cue 调用次数不进入问答合计'
Assert-Equal $r.Tokens.TotalTokens.ApiSum 100 'cue Token 不进入问答合计'
Assert-Equal $r.Counts.ApiItems 1 'api qa items'
Assert-Equal $r.Counts.ApiCueItems 1 'api cue items'
Assert-Equal $r.Counts.ExcelCueRows 0 'excel cue rows'
Assert-True (-not $r.Cue.Consistent) '补全缺失应不一致'
Assert-Equal $r.Cue.CountsMatch $false 'cue counts mismatch'
Assert-Equal $r.Cue.CountDifference -1 'cue count difference'
Assert-True (-not $r.Cue.TokensMatch) 'cue tokens mismatch'
Assert-Equal $r.Cue.TokenDifference -55 'cue token difference'
Assert-Equal $r.Cue.Api.Items 1 'cue api items'
Assert-Equal $r.Cue.Api.KnownTokenItems 1 'cue api known token items'
Assert-Equal $r.Cue.Api.MissingTokenItems 0 'cue api missing token items'
Assert-Equal $r.Cue.Api.TotalTokens 55 'cue api total tokens'
Assert-Equal $r.Cue.Excel.Rows 0 'cue excel rows'
Assert-Equal $r.Cue.Excel.TotalTokens 0 'cue excel total tokens'
Assert-Equal $r.Cue.Excel.BySource.Count 0 'cue excel sources'
Assert-SingleSerializable $r 'test8'

# 9. 未知 scene 不混入问答或补全，但计数并阻止整体判为一致；缺失 scene 兼容按问答处理。
$items = @(
    (New-TestApiItem -Id 'secret-sid-701' -Time $script:BaseEpoch -Total 100 -InputTokens 90 -OutputTokens 10 -CacheTokens 80 -Calls 3 -DisplayName 'Model-A'),
    (New-TestApiItem -Id 'secret-sid-702' -Time $script:BaseEpoch -Scene 'other' -Total 10 -InputTokens 10 -OutputTokens 0 -CacheTokens 0 -Calls 1 -DisplayName 'Model-A'),
    (New-TestApiItem -Id 'secret-sid-703' -Time $script:BaseEpoch -Scene $null -Total 20 -InputTokens 20 -OutputTokens 0 -CacheTokens 0 -Calls 1 -DisplayName 'Model-A')
)
$rows = @(
    (New-TestExcelRow -Id 'secret-sid-701' -Time (Format-TestTime 0) -Total '100' -InputTokens '90' -OutputTokens '10' -CacheRead '80' -Calls '3' -Model 'Model-A' -Source '基础用量')
)
$r = Compare-WbTraeUsage -Items $items -Rows $rows
Assert-True (-not $r.QaConsistent) '缺失 scene 兼容为问答，未匹配时问答不一致'
Assert-True $r.Cue.Consistent '未知场景不混入补全'
Assert-True (-not $r.Consistent) '存在未知场景时整体不能判为一致'
Assert-Equal $r.Counts.ApiItems 2 'chat and missing-scene items treat as qa'
Assert-Equal $r.Counts.ApiCueItems 0 'no cue items'
Assert-Equal $r.Counts.ApiUnknownSceneItems 1 'unknown scene items'
Assert-Equal $r.Counts.MatchedIds 1 'matched ids'
Assert-SingleSerializable $r 'test9'

$item = New-TestApiItem
$item | Add-Member NoteProperty discounted_tokens_usage 50
$row = New-TestExcelRow -Total '50'
$row.OriginalTokens = 100
$r = Compare-WbTraeUsage -Items @($item) -Rows @($row)
Assert-True (-not $r.Consistent) '折前值不可直接替代耗用值'
Assert-Equal $r.FieldMapping.DiscountedVsTotal.Equal 1 'discounted mapping'
Assert-Equal $r.FieldMapping.RawVsOriginal.Equal 1 'original mapping'

$items = @((New-TestApiItem -Scene 'cue' -Id '' -Total 20), (New-TestApiItem -Scene 'cue' -Id '' -Total 30))
$rows = @((New-TestExcelRow -Source 'CUE 补全' -Total 30), (New-TestExcelRow -Source 'CUE 补全' -Total 20))
$r = Compare-WbTraeUsage -Items $items -Rows $rows
Assert-Equal $r.Cue.MatchedTimeAndTokens 2 'same-second CUE entries must not overwrite one another'
Assert-Equal $r.Cue.ApiMissingIdItems 2 'no CUE IDs'
$rows[0].TotalTokens = $rows[1].TotalTokens = 25
$r = Compare-WbTraeUsage -Items $items -Rows $rows
Assert-True ($r.Cue.TokensMatch -and -not $r.Cue.Consistent) '补全合计相同但逐条不同'
Write-Host 'TRAE usage comparison tests passed.'
