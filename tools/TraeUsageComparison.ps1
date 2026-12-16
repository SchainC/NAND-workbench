# 离线比较 TRAE 官方明细接口 items 与 Excel 导出的 rows（纯函数，不读写文件、网络、环境或 data）。
#
# Compare-WbTraeUsage -Items <object[]> -Rows <object[]>
#   -Items : import_trae_official.py fetch_detail 返回的原始 items（snake_case 字段）。
#   -Rows  : app/UsageTraeStore.ps1 Read-WbTraeWorkbook 返回的 rows。
# 两边的输入已由调用方按相同范围筛好。先按 API 的 scene 分类：
#   - scene=chat 或缺失 scene：问答明细，按 session_id 对 Excel 的 Id 比较；
#   - scene=cue：对应 Excel 中 Source 为 'CUE 补全' 的行，单独比较条数和 Token 总量；
#   - 其他未知 scene：计入 ApiUnknownSceneItems，不混入问答或补全，并使 Consistent 为 $false。
# 比较规则：
#   - 问答同一会话多行/多项按会话聚合（任一子项缺值则聚合值未知），绝不覆盖，也不把缺值当成 0。
#   - 重复、缺失 ID、未匹配、条数、Token、调用次数、时间和模型差异都会反映在结果和 QaConsistent 中；
#     API scene=cue 的 model_call_count 不进入问答调用次数。
#   - Excel 中 Source 为 'CUE 补全' 的行不参与问答匹配；明细按 Source 保留在 Cue.Excel.BySource，
#     缺失值只计数不计 0。
#   - 返回单个可序列化的 PSCustomObject 汇总对象（Schema=wb-trae-usage-comparison/2），不包含 ID、成员信息或原始记录。
#   - Consistent 仅在问答与补全都结构对齐且所有比较字段都已知且相等时为 $true。
function Get-TraeCmpField {
    param($Object, [string]$Name)
    if ($null -eq $Object) { return $null }
    if ($Object -is [System.Collections.IDictionary]) {
        if ($Object.Contains($Name)) { return $Object[$Name] }
        return $null
    }
    $prop = $Object.PSObject.Properties[$Name]
    if ($null -ne $prop) { return $prop.Value }
    return $null
}

function ConvertTo-TraeCmpId($Value) {
    if ($null -eq $Value) { return '' }
    return ([string]$Value).Trim()
}

function ConvertTo-TraeCmpNumber($Value) {
    if ($null -eq $Value) { return @{ State = 'Missing'; Value = $null } }
    if ($Value -is [string]) {
        $text = $Value.Trim()
        if ($text -eq '' -or $text -eq '-') { return @{ State = 'Missing'; Value = $null } }
        $parsed = [decimal]0
        if ([decimal]::TryParse($text, [Globalization.NumberStyles]::Number, [Globalization.CultureInfo]::InvariantCulture, [ref]$parsed)) {
            return @{ State = 'Known'; Value = $parsed }
        }
        return @{ State = 'Invalid'; Value = $null }
    }
    if ($Value -is [bool]) { return @{ State = 'Invalid'; Value = $null } }
    if ($Value -is [double] -and ([double]::IsNaN($Value) -or [double]::IsInfinity($Value))) {
        return @{ State = 'Invalid'; Value = $null }
    }
    if ($Value -is [single] -and ([single]::IsNaN($Value) -or [single]::IsInfinity($Value))) {
        return @{ State = 'Invalid'; Value = $null }
    }
    if ($Value -is [ValueType]) {
        try { return @{ State = 'Known'; Value = [decimal]$Value } }
        catch { return @{ State = 'Invalid'; Value = $null } }
    }
    return @{ State = 'Invalid'; Value = $null }
}

function Get-TraeCmpAggregate {
    param($Records, [string]$Field)
    if ($null -eq $Records -or $Records.Count -eq 0) { return @{ State = 'Missing'; Value = $null } }
    $sum = [decimal]0
    $missing = $false
    foreach ($record in $Records) {
        $info = ConvertTo-TraeCmpNumber (Get-TraeCmpField $record $Field)
        if ($info.State -eq 'Invalid') { return @{ State = 'Invalid'; Value = $null } }
        if ($info.State -eq 'Missing') { $missing = $true; continue }
        $sum += $info.Value
    }
    if ($missing) { return @{ State = 'Missing'; Value = $null } }
    return @{ State = 'Known'; Value = $sum }
}

function Get-TraeCmpColumnSummary {
    param($Records, [string]$Field)
    $known = 0
    $missing = 0
    $invalid = 0
    $sum = [decimal]0
    if ($null -ne $Records) {
        foreach ($record in $Records) {
            $info = ConvertTo-TraeCmpNumber (Get-TraeCmpField $record $Field)
            if ($info.State -eq 'Known') {
                $known++
                $sum += $info.Value
            } elseif ($info.State -eq 'Missing') {
                $missing++
            } else {
                $invalid++
            }
        }
    }
    return [pscustomobject][ordered]@{
        KnownRows = $known
        MissingRows = $missing
        InvalidRows = $invalid
        Sum = $sum
    }
}

function Compare-TraeCmpField {
    param(
        [System.Collections.Generic.List[string]]$MatchedIds,
        $ApiById,
        $ExcelById,
        [string]$ApiField,
        [string]$ExcelField
    )
    $compared = 0
    $equal = 0
    $mismatch = 0
    $bothMissing = 0
    $apiMissingOnly = 0
    $excelMissingOnly = 0
    $apiInvalid = 0
    $excelInvalid = 0
    $apiSum = [decimal]0
    $excelSum = [decimal]0
    $maxAbs = $null
    foreach ($id in $MatchedIds) {
        $api = Get-TraeCmpAggregate $ApiById[$id] $ApiField
        $excel = Get-TraeCmpAggregate $ExcelById[$id] $ExcelField
        $apiBad = $api.State -eq 'Invalid'
        $excelBad = $excel.State -eq 'Invalid'
        if ($apiBad -or $excelBad) {
            if ($apiBad) { $apiInvalid++ }
            if ($excelBad) { $excelInvalid++ }
            continue
        }
        if ($api.State -eq 'Missing' -and $excel.State -eq 'Missing') { $bothMissing++; continue }
        if ($api.State -eq 'Missing') { $apiMissingOnly++; continue }
        if ($excel.State -eq 'Missing') { $excelMissingOnly++; continue }
        $compared++
        $apiSum += $api.Value
        $excelSum += $excel.Value
        $diff = $excel.Value - $api.Value
        if ($diff -eq 0) {
            $equal++
        } else {
            $mismatch++
            $abs = [math]::Abs($diff)
            if ($null -eq $maxAbs -or $abs -gt $maxAbs) { $maxAbs = $abs }
        }
    }
    return [pscustomobject][ordered]@{
        MatchedSessions = $MatchedIds.Count
        Compared = $compared
        Equal = $equal
        Mismatch = $mismatch
        BothMissing = $bothMissing
        ApiMissingOnly = $apiMissingOnly
        ExcelMissingOnly = $excelMissingOnly
        ApiInvalid = $apiInvalid
        ExcelInvalid = $excelInvalid
        ApiSum = $apiSum
        ExcelSum = $excelSum
        Difference = ($excelSum - $apiSum)
        MaxAbsDifference = $maxAbs
    }
}

function ConvertTo-TraeCmpApiSeconds($Value) {
    if ($null -eq $Value) { return @{ State = 'Missing'; Value = $null } }
    $info = ConvertTo-TraeCmpNumber $Value
    if ($info.State -ne 'Known') { return @{ State = $info.State; Value = $null } }
    if ($info.Value -le 0) { return @{ State = 'Missing'; Value = $null } }
    try { $seconds = [long][decimal]::Truncate($info.Value) }
    catch { return @{ State = 'Invalid'; Value = $null } }
    return @{ State = 'Known'; Value = $seconds }
}

function ConvertTo-TraeCmpExcelSeconds($Value) {
    if ($null -eq $Value) { return @{ State = 'Missing'; Value = $null } }
    if ($Value -is [DateTimeOffset]) {
        $dto = $Value
    } elseif ($Value -is [DateTime]) {
        $dto = [DateTimeOffset]$Value
    } elseif ($Value -is [string]) {
        $text = $Value.Trim()
        if ($text -eq '' -or $text -eq '-') { return @{ State = 'Missing'; Value = $null } }
        try {
            $dto = [DateTimeOffset]::Parse($text, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal)
        } catch {
            return @{ State = 'Invalid'; Value = $null }
        }
    } else {
        return @{ State = 'Invalid'; Value = $null }
    }
    $epoch = [DateTimeOffset]::new(1970, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
    $seconds = [long][math]::Floor(($dto.ToUniversalTime() - $epoch).TotalSeconds)
    return @{ State = 'Known'; Value = $seconds }
}

function Get-TraeCmpTimeSet {
    param($Records, [string]$Field, [bool]$IsApi)
    if ($null -eq $Records -or $Records.Count -eq 0) { return @{ State = 'Missing'; Values = @() } }
    $values = New-Object 'System.Collections.Generic.List[long]'
    $missing = $false
    foreach ($record in $Records) {
        $raw = Get-TraeCmpField $record $Field
        $info = if ($IsApi) { ConvertTo-TraeCmpApiSeconds $raw } else { ConvertTo-TraeCmpExcelSeconds $raw }
        if ($info.State -eq 'Invalid') { return @{ State = 'Invalid'; Values = @() } }
        if ($info.State -eq 'Missing') { $missing = $true; continue }
        if (-not $values.Contains([long]$info.Value)) { $values.Add([long]$info.Value) }
    }
    if ($missing -or $values.Count -eq 0) { return @{ State = 'Missing'; Values = @() } }
    return @{ State = 'Known'; Values = @($values.ToArray() | Sort-Object) }
}

function Compare-TraeCmpTime {
    param(
        [System.Collections.Generic.List[string]]$MatchedIds,
        $ApiById,
        $ExcelById
    )
    $compared = 0
    $equal = 0
    $mismatch = 0
    $bothMissing = 0
    $apiMissingOnly = 0
    $excelMissingOnly = 0
    $apiInvalid = 0
    $excelInvalid = 0
    $multiTimestamp = 0
    $maxAbs = $null
    foreach ($id in $MatchedIds) {
        $api = Get-TraeCmpTimeSet $ApiById[$id] 'request_time' $true
        $excel = Get-TraeCmpTimeSet $ExcelById[$id] 'TimestampUtc' $false
        $apiBad = $api.State -eq 'Invalid'
        $excelBad = $excel.State -eq 'Invalid'
        if ($apiBad -or $excelBad) {
            if ($apiBad) { $apiInvalid++ }
            if ($excelBad) { $excelInvalid++ }
            continue
        }
        if ($api.State -eq 'Missing' -and $excel.State -eq 'Missing') { $bothMissing++; continue }
        if ($api.State -eq 'Missing') { $apiMissingOnly++; continue }
        if ($excel.State -eq 'Missing') { $excelMissingOnly++; continue }
        $compared++
        if ($api.Values.Count -gt 1 -or $excel.Values.Count -gt 1) { $multiTimestamp++ }
        $same = $api.Values.Count -eq $excel.Values.Count
        if ($same) {
            for ($i = 0; $i -lt $api.Values.Count; $i++) {
                if ([long]$api.Values[$i] -ne [long]$excel.Values[$i]) { $same = $false; break }
            }
        }
        if ($same) {
            $equal++
        } else {
            $mismatch++
            $minDiff = $null
            foreach ($apiSeconds in $api.Values) {
                foreach ($excelSeconds in $excel.Values) {
                    $diff = [decimal]$apiSeconds - [decimal]$excelSeconds
                    if ($diff -lt 0) { $diff = -$diff }
                    if ($null -eq $minDiff -or $diff -lt $minDiff) { $minDiff = $diff }
                }
            }
            if ($null -ne $minDiff -and ($null -eq $maxAbs -or $minDiff -gt $maxAbs)) { $maxAbs = $minDiff }
        }
    }
    $maxOut = if ($null -eq $maxAbs) { $null } else { [long]$maxAbs }
    return [pscustomobject][ordered]@{
        MatchedSessions = $MatchedIds.Count
        Compared = $compared
        Equal = $equal
        Mismatch = $mismatch
        BothMissing = $bothMissing
        ApiMissingOnly = $apiMissingOnly
        ExcelMissingOnly = $excelMissingOnly
        ApiInvalid = $apiInvalid
        ExcelInvalid = $excelInvalid
        MultiTimestampSessions = $multiTimestamp
        MaxAbsDifferenceSeconds = $maxOut
    }
}

function Get-TraeCmpModelSet {
    param($Records, [bool]$IsApi)
    if ($null -eq $Records -or $Records.Count -eq 0) { return @{ State = 'Missing'; Names = @() } }
    $names = @{}
    foreach ($record in $Records) {
        if ($IsApi) {
            $raw = Get-TraeCmpField $record 'display_name'
            $text = if ($null -eq $raw) { '' } else { ([string]$raw).Trim() }
            if ($text -eq '' -or $text -eq '-') {
                $raw = Get-TraeCmpField $record 'model_name'
                $text = if ($null -eq $raw) { '' } else { ([string]$raw).Trim() }
            }
        } else {
            $raw = Get-TraeCmpField $record 'Model'
            $text = if ($null -eq $raw) { '' } else { ([string]$raw).Trim() }
        }
        if ($text -eq '' -or $text -eq '-') { return @{ State = 'Missing'; Names = @() } }
        if (-not $names.ContainsKey($text)) { $names[$text] = $text }
    }
    if ($names.Count -eq 0) { return @{ State = 'Missing'; Names = @() } }
    return @{ State = 'Known'; Names = @($names.Values | Sort-Object) }
}

function Compare-TraeCmpModel {
    param(
        [System.Collections.Generic.List[string]]$MatchedIds,
        $ApiById,
        $ExcelById
    )
    $compared = 0
    $equal = 0
    $mismatch = 0
    $bothMissing = 0
    $apiMissingOnly = 0
    $excelMissingOnly = 0
    $multiModel = 0
    $pairs = @{}
    foreach ($id in $MatchedIds) {
        $api = Get-TraeCmpModelSet $ApiById[$id] $true
        $excel = Get-TraeCmpModelSet $ExcelById[$id] $false
        if ($api.State -eq 'Missing' -and $excel.State -eq 'Missing') { $bothMissing++; continue }
        if ($api.State -eq 'Missing') { $apiMissingOnly++; continue }
        if ($excel.State -eq 'Missing') { $excelMissingOnly++; continue }
        $compared++
        if ($api.Names.Count -gt 1 -or $excel.Names.Count -gt 1) { $multiModel++ }
        $apiKeys = @($api.Names | ForEach-Object { ([string]$_).ToLowerInvariant() } | Sort-Object)
        $excelKeys = @($excel.Names | ForEach-Object { ([string]$_).ToLowerInvariant() } | Sort-Object)
        $same = $apiKeys.Count -eq $excelKeys.Count
        if ($same) {
            for ($i = 0; $i -lt $apiKeys.Count; $i++) {
                if ([string]$apiKeys[$i] -ne [string]$excelKeys[$i]) { $same = $false; break }
            }
        }
        if ($same) {
            $equal++
        } else {
            $mismatch++
            $apiText = @($api.Names) -join ' + '
            $excelText = @($excel.Names) -join ' + '
            $key = $apiText + [char]31 + $excelText
            if (-not $pairs.ContainsKey($key)) {
                $pairs[$key] = @{ ApiModel = $apiText; ExcelModel = $excelText; Sessions = 0 }
            }
            $pairs[$key].Sessions = $pairs[$key].Sessions + 1
        }
    }
    $mismatchList = New-Object 'System.Collections.Generic.List[object]'
    foreach ($key in @($pairs.Keys | Sort-Object)) {
        $entry = $pairs[$key]
        $mismatchList.Add([pscustomobject][ordered]@{
            ApiModel = $entry.ApiModel
            ExcelModel = $entry.ExcelModel
            Sessions = $entry.Sessions
        })
    }
    return [pscustomobject][ordered]@{
        MatchedSessions = $MatchedIds.Count
        Compared = $compared
        Equal = $equal
        Mismatch = $mismatch
        BothMissing = $bothMissing
        ApiMissingOnly = $apiMissingOnly
        ExcelMissingOnly = $excelMissingOnly
        MultiModelSessions = $multiModel
        Mismatches = @($mismatchList.ToArray())
    }
}

function Get-TraeCmpCue {
    param($ApiCueItems, $CueRows)
    $apiCount = 0
    if ($null -ne $ApiCueItems) { $apiCount = $ApiCueItems.Count }
    $excelCount = 0
    if ($null -ne $CueRows) { $excelCount = $CueRows.Count }
    $apiTokens = Get-TraeCmpColumnSummary $ApiCueItems 'tokens_usage'
    $excelTokens = Get-TraeCmpColumnSummary $CueRows 'TotalTokens'
    $groups = @{}
    if ($null -ne $CueRows) {
        foreach ($row in $CueRows) {
            $sourceRaw = Get-TraeCmpField $row 'Source'
            $source = if ($null -eq $sourceRaw) { '' } else { ([string]$sourceRaw).Trim() }
            if ($source -eq '') { $source = '(missing)' }
            if (-not $groups.ContainsKey($source)) { $groups[$source] = New-Object 'System.Collections.Generic.List[object]' }
            $groups[$source].Add($row)
        }
    }
    $bySource = New-Object 'System.Collections.Generic.List[object]'
    foreach ($source in @($groups.Keys | Sort-Object)) {
        $rows = $groups[$source]
        $withId = 0
        $models = @{}
        foreach ($row in $rows) {
            if ((ConvertTo-TraeCmpId (Get-TraeCmpField $row 'Id')) -ne '') { $withId++ }
            $modelRaw = Get-TraeCmpField $row 'Model'
            $model = if ($null -eq $modelRaw) { '' } else { ([string]$modelRaw).Trim() }
            if ($model -eq '' -or $model -eq '-') { $model = '(missing)' }
            if (-not $models.ContainsKey($model)) { $models[$model] = 0 }
            $models[$model] = $models[$model] + 1
        }
        $modelList = New-Object 'System.Collections.Generic.List[object]'
        foreach ($model in @($models.Keys | Sort-Object)) {
            $modelList.Add([pscustomobject][ordered]@{
                Model = $model
                Rows = $models[$model]
            })
        }
        $bySource.Add([pscustomobject][ordered]@{
            Source = $source
            Rows = $rows.Count
            RowsWithId = $withId
            Models = @($modelList.ToArray())
            TotalTokens = (Get-TraeCmpColumnSummary $rows 'TotalTokens')
            InputTokens = (Get-TraeCmpColumnSummary $rows 'InputTokens')
            OutputTokens = (Get-TraeCmpColumnSummary $rows 'OutputTokens')
            CacheReadTokens = (Get-TraeCmpColumnSummary $rows 'CacheReadTokens')
            CacheWriteTokens = (Get-TraeCmpColumnSummary $rows 'CacheWriteTokens')
            RequestCount = (Get-TraeCmpColumnSummary $rows 'RequestCount')
        })
    }
    # CUE can have no session ID and multiple rows at the exact same second.
    # Keep multiplicities when comparing timestamp and token pairs.
    $pairs = @{}
    $missingId = 0
    foreach ($item in $ApiCueItems) {
        if (-not (ConvertTo-TraeCmpId $item.session_id)) { $missingId++ }
        $stamp = ConvertTo-TraeCmpApiSeconds $item.request_time
        $value = ConvertTo-TraeCmpNumber $item.tokens_usage
        if ($stamp.State -ne 'Known' -or $value.State -ne 'Known') { continue }
        $key = '{0}/{1:G29}' -f $stamp.Value, $value.Value
        $pairs[$key]++
    }
    $matched = 0
    foreach ($row in $CueRows) {
        $stamp = ConvertTo-TraeCmpExcelSeconds $row.TimestampUtc
        $value = ConvertTo-TraeCmpNumber $row.TotalTokens
        if ($stamp.State -ne 'Known' -or $value.State -ne 'Known') { continue }
        $key = '{0}/{1:G29}' -f $stamp.Value, $value.Value
        if ($pairs[$key] -gt 0) { $pairs[$key]--; $matched++ }
    }
    $countsMatch = $apiCount -eq $excelCount
    $tokensMatch = ($apiTokens.MissingRows -eq 0 -and $apiTokens.InvalidRows -eq 0 -and
        $excelTokens.MissingRows -eq 0 -and $excelTokens.InvalidRows -eq 0 -and
        $apiTokens.Sum -eq $excelTokens.Sum)
    return [pscustomobject][ordered]@{
        Consistent = ($countsMatch -and $tokensMatch -and $matched -eq $apiCount)
        MatchedTimeAndTokens = $matched
        ApiMissingIdItems = $missingId
        CountsMatch = $countsMatch
        CountDifference = ($excelCount - $apiCount)
        TokensMatch = $tokensMatch
        TokenDifference = ($excelTokens.Sum - $apiTokens.Sum)
        Api = [pscustomobject][ordered]@{
            Items = $apiCount
            KnownTokenItems = $apiTokens.KnownRows
            MissingTokenItems = $apiTokens.MissingRows
            InvalidTokenItems = $apiTokens.InvalidRows
            TotalTokens = $apiTokens.Sum
        }
        Excel = [pscustomobject][ordered]@{
            Rows = $excelCount
            KnownTokenRows = $excelTokens.KnownRows
            MissingTokenRows = $excelTokens.MissingRows
            InvalidTokenRows = $excelTokens.InvalidRows
            TotalTokens = $excelTokens.Sum
            BySource = @($bySource.ToArray())
        }
    }
}

function Compare-WbTraeUsage {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [AllowNull()]
        [AllowEmptyCollection()]
        [object[]]$Items,
        [Parameter(Mandatory = $true)]
        [AllowNull()]
        [AllowEmptyCollection()]
        [object[]]$Rows
    )
    $inputItems = @()
    if ($null -ne $Items) { $inputItems = @($Items) }
    $allRows = @()
    if ($null -ne $Rows) { $allRows = @($Rows) }

    $apiItems = New-Object 'System.Collections.Generic.List[object]'
    $apiCueItems = New-Object 'System.Collections.Generic.List[object]'
    $apiUnknownSceneItems = 0
    foreach ($item in $inputItems) {
        $sceneRaw = Get-TraeCmpField $item 'scene'
        $scene = if ($null -eq $sceneRaw) { '' } else { ([string]$sceneRaw).Trim().ToLowerInvariant() }
        if ($scene -eq 'cue') { $apiCueItems.Add($item) }
        elseif ($scene -eq 'chat' -or $scene -eq '') { $apiItems.Add($item) }
        else { $apiUnknownSceneItems++ }
    }

    $apiById = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    $apiMissingIdItems = 0
    foreach ($item in $apiItems) {
        $id = ConvertTo-TraeCmpId (Get-TraeCmpField $item 'session_id')
        if ($id -eq '') { $apiMissingIdItems++; continue }
        if (-not $apiById.ContainsKey($id)) {
            $apiById[$id] = New-Object 'System.Collections.Generic.List[object]'
        }
        $apiById[$id].Add($item)
    }

    $excelById = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    $excelQaRows = 0
    $excelQaMissingIdRows = 0
    $excelQaList = New-Object 'System.Collections.Generic.List[object]'
    $cueRows = New-Object 'System.Collections.Generic.List[object]'
    foreach ($row in $allRows) {
        $sourceRaw = Get-TraeCmpField $row 'Source'
        $source = if ($null -eq $sourceRaw) { '' } else { ([string]$sourceRaw).Trim() }
        if ($source -eq 'CUE 补全') {
            $cueRows.Add($row)
            continue
        }
        $excelQaRows++
        $excelQaList.Add($row)
        $id = ConvertTo-TraeCmpId (Get-TraeCmpField $row 'Id')
        if ($id -eq '') { $excelQaMissingIdRows++; continue }
        if (-not $excelById.ContainsKey($id)) {
            $excelById[$id] = New-Object 'System.Collections.Generic.List[object]'
        }
        $excelById[$id].Add($row)
    }

    $matchedIds = New-Object 'System.Collections.Generic.List[string]'
    $matchedApiItems = 0
    $matchedExcelQaRows = 0
    $apiOnlyIds = 0
    $apiOnlyItems = 0
    foreach ($id in @($apiById.Keys)) {
        $apiCount = $apiById[$id].Count
        if ($excelById.ContainsKey($id)) {
            $matchedIds.Add($id)
            $matchedApiItems += $apiCount
            $matchedExcelQaRows += $excelById[$id].Count
        } else {
            $apiOnlyIds++
            $apiOnlyItems += $apiCount
        }
    }
    $excelOnlyIds = 0
    $excelOnlyQaRows = 0
    foreach ($id in @($excelById.Keys)) {
        if (-not $apiById.ContainsKey($id)) {
            $excelOnlyIds++
            $excelOnlyQaRows += $excelById[$id].Count
        }
    }

    $apiDuplicateIds = 0
    $apiDuplicateExtraItems = 0
    foreach ($id in @($apiById.Keys)) {
        $n = $apiById[$id].Count
        if ($n -gt 1) {
            $apiDuplicateIds++
            $apiDuplicateExtraItems += ($n - 1)
        }
    }
    $excelQaDuplicateIds = 0
    $excelQaDuplicateExtraRows = 0
    foreach ($id in @($excelById.Keys)) {
        $n = $excelById[$id].Count
        if ($n -gt 1) {
            $excelQaDuplicateIds++
            $excelQaDuplicateExtraRows += ($n - 1)
        }
    }

    $totalTokens = Compare-TraeCmpField $matchedIds $apiById $excelById 'tokens_usage' 'TotalTokens'
    $inputTokens = Compare-TraeCmpField $matchedIds $apiById $excelById 'input_tokens' 'InputTokens'
    $outputTokens = Compare-TraeCmpField $matchedIds $apiById $excelById 'output_tokens' 'OutputTokens'
    $cacheReadTokens = Compare-TraeCmpField $matchedIds $apiById $excelById 'cache_input_tokens' 'CacheReadTokens'
    $requests = Compare-TraeCmpField $matchedIds $apiById $excelById 'model_call_count' 'RequestCount'
    $excelOnlyCacheWrite = Get-TraeCmpColumnSummary $excelQaList 'CacheWriteTokens'
    $time = Compare-TraeCmpTime $matchedIds $apiById $excelById
    $models = Compare-TraeCmpModel $matchedIds $apiById $excelById
    $cue = Get-TraeCmpCue $apiCueItems $cueRows

    # Preserve direct comparison to the Python script and separately test
    # the possible quota/face-value mapping. Never estimate missing fields.
    $mapping = [ordered]@{
        DiscountedVsTotal = Compare-TraeCmpField $matchedIds $apiById $excelById 'discounted_tokens_usage' 'TotalTokens'
        RawVsOriginal = Compare-TraeCmpField $matchedIds $apiById $excelById 'tokens_usage' 'OriginalTokens'
        InputVsOriginal = Compare-TraeCmpField $matchedIds $apiById $excelById 'input_tokens' 'OriginalInput'
        OutputVsOriginal = Compare-TraeCmpField $matchedIds $apiById $excelById 'output_tokens' 'OriginalOutput'
        CacheReadVsOriginal = Compare-TraeCmpField $matchedIds $apiById $excelById 'cache_input_tokens' 'OriginalRead'
        CacheStorageVsOriginal = Compare-TraeCmpField $matchedIds $apiById $excelById 'cache_storage_tokens' 'OriginalWrite'
        CacheStorageVsWrite = Compare-TraeCmpField $matchedIds $apiById $excelById 'cache_storage_tokens' 'CacheWriteTokens'
    }
    $qaConsistent = $true
    if ($apiMissingIdItems -gt 0 -or $excelQaMissingIdRows -gt 0 -or
        $apiDuplicateIds -gt 0 -or $excelQaDuplicateIds -gt 0 -or
        $apiOnlyIds -gt 0 -or $apiOnlyItems -gt 0 -or
        $excelOnlyIds -gt 0 -or $excelOnlyQaRows -gt 0 -or
        $apiItems.Count -ne $excelQaRows -or
        $matchedIds.Count -ne $apiItems.Count -or
        $matchedApiItems -ne $apiItems.Count -or
        $matchedExcelQaRows -ne $excelQaRows) {
        $qaConsistent = $false
    }
    foreach ($field in @($totalTokens, $inputTokens, $outputTokens, $cacheReadTokens, $requests)) {
        if ($field.Compared -ne $matchedIds.Count -or $field.Mismatch -gt 0 -or
            $field.BothMissing -gt 0 -or $field.ApiMissingOnly -gt 0 -or
            $field.ExcelMissingOnly -gt 0 -or $field.ApiInvalid -gt 0 -or
            $field.ExcelInvalid -gt 0) {
            $qaConsistent = $false
        }
    }
    if ($time.Compared -ne $matchedIds.Count -or $time.Mismatch -gt 0 -or
        $time.BothMissing -gt 0 -or $time.ApiMissingOnly -gt 0 -or
        $time.ExcelMissingOnly -gt 0 -or $time.ApiInvalid -gt 0 -or
        $time.ExcelInvalid -gt 0) {
        $qaConsistent = $false
    }
    if ($models.Compared -ne $matchedIds.Count -or $models.Mismatch -gt 0 -or
        $models.BothMissing -gt 0 -or $models.ApiMissingOnly -gt 0 -or
        $models.ExcelMissingOnly -gt 0) {
        $qaConsistent = $false
    }
    $consistent = $qaConsistent -and $cue.Consistent -and ($apiUnknownSceneItems -eq 0)

    return [pscustomobject][ordered]@{
        Schema = 'wb-trae-usage-comparison/2'
        Consistent = $consistent
        QaConsistent = $qaConsistent
        FieldMapping = $mapping
        Counts = [pscustomobject][ordered]@{
            ApiItems = $apiItems.Count
            ApiCueItems = $apiCueItems.Count
            ApiUnknownSceneItems = $apiUnknownSceneItems
            ApiMissingIdItems = $apiMissingIdItems
            ApiDuplicateIds = $apiDuplicateIds
            ApiDuplicateExtraItems = $apiDuplicateExtraItems
            ExcelRows = $allRows.Count
            ExcelQaRows = $excelQaRows
            ExcelQaMissingIdRows = $excelQaMissingIdRows
            ExcelQaDuplicateIds = $excelQaDuplicateIds
            ExcelQaDuplicateExtraRows = $excelQaDuplicateExtraRows
            ExcelCueRows = $cueRows.Count
            MatchedIds = $matchedIds.Count
            MatchedApiItems = $matchedApiItems
            MatchedExcelQaRows = $matchedExcelQaRows
            ApiOnlyIds = $apiOnlyIds
            ApiOnlyItems = $apiOnlyItems
            ExcelOnlyIds = $excelOnlyIds
            ExcelOnlyQaRows = $excelOnlyQaRows
        }
        Tokens = [pscustomobject][ordered]@{
            TotalTokens = $totalTokens
            InputTokens = $inputTokens
            OutputTokens = $outputTokens
            CacheReadTokens = $cacheReadTokens
            ExcelOnlyCacheWriteTokens = $excelOnlyCacheWrite
        }
        Requests = $requests
        Time = $time
        Models = $models
        Cue = $cue
    }
}
