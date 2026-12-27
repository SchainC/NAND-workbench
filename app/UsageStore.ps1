$script:WbUsageSchemaVersion = 1
function Assert-WbUsageNativeType([string]$SourceDesc) {
    $t = 'WbUsageSqlite' -as [type]
    if ($null -eq $t) {
        throw "托管 SQLite 程序集缺少导出类型 WbUsageSqlite（$SourceDesc），AI 用量存储未启用。"
    }
    foreach ($methodName in @('Query', 'Batch', 'QueryBatch')) {
        $m = $t.GetMethod($methodName, [Reflection.BindingFlags]'Public,Static')
        if ($null -eq $m) {
            throw "托管 SQLite 类型 WbUsageSqlite 缺少静态方法 $methodName（$SourceDesc），AI 用量存储未启用。"
        }
    }
}
function Initialize-WbUsageNative {
    if ('WbUsageSqlite' -as [type]) {
        Assert-WbUsageNativeType '已加载类型'
        return
    }
    $sqliteDll = Join-Path $PSScriptRoot 'lib\Workbench.UsageSqlite.dll'
    $dllExists = $false
    try {
        $null = [IO.File]::GetAttributes($sqliteDll)
        $dllExists = $true
    } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
        $dllExists = $false
    } catch {
        throw "无法访问预编译托管 DLL（$sqliteDll）：$($_.Exception.Message)"
    }
    if ($dllExists) {
        try {
            Add-Type -Path $sqliteDll -ErrorAction Stop
        } catch {
            throw "加载预编译托管 DLL 失败（$sqliteDll）：$($_.Exception.Message)"
        }
        Assert-WbUsageNativeType $sqliteDll
        return
    }
    $sqliteSource = Join-Path $PSScriptRoot 'UsageSqlite.cs'
    if (-not [IO.File]::Exists($sqliteSource)) {
        throw "找不到预编译托管 DLL（$sqliteDll），且回退源码缺失（$sqliteSource），AI 用量存储未启用。"
    }
    try {
        Add-Type -Path $sqliteSource -ErrorAction Stop
    } catch {
        throw "编译托管 SQLite 回退源码失败（$sqliteSource）：$($_.Exception.Message)"
    }
    Assert-WbUsageNativeType $sqliteSource
}
function Invoke-WbUsageQuery([string]$DbPath,[string]$Sql,[object[]]$Parameters = @()) { Initialize-WbUsageNative; try { [WbUsageSqlite]::Query($DbPath,$Sql,$Parameters) } catch [DllNotFoundException] { throw 'Windows inbox SQLite library winsqlite3.dll is unavailable; usage storage is disabled.' } catch [EntryPointNotFoundException] { throw 'Windows inbox SQLite library winsqlite3.dll is incompatible; usage storage is disabled.' } }
function Invoke-WbUsageBatch([string]$DbPath,[string[]]$Sql,[object[][]]$Parameters) { Initialize-WbUsageNative; try { [WbUsageSqlite]::Batch($DbPath,$Sql,$Parameters) } catch [DllNotFoundException] { throw 'Windows inbox SQLite library winsqlite3.dll is unavailable; usage storage is disabled.' } catch [EntryPointNotFoundException] { throw 'Windows inbox SQLite library winsqlite3.dll is incompatible; usage storage is disabled.' } }
function Invoke-WbUsageQueryBatch([string]$DbPath,[string[]]$Sql,[object[][]]$Parameters) { Initialize-WbUsageNative; try { [WbUsageSqlite]::QueryBatch($DbPath,$Sql,$Parameters) } catch [DllNotFoundException] { throw 'Windows inbox SQLite library winsqlite3.dll is unavailable; usage storage is disabled.' } catch [EntryPointNotFoundException] { throw 'Windows inbox SQLite library winsqlite3.dll is incompatible; usage storage is disabled.' } }
if (-not (Get-Command ConvertTo-WbUsageTokenCount -ErrorAction SilentlyContinue)) {
    function ConvertTo-WbUsageTokenCount {
        param([object]$Value, [switch]$AllowNull)
        if ($null -eq $Value) { if ($AllowNull) { return $null }; throw 'Token count is missing.' }
        if ($Value -is [bool] -or $Value -isnot [ValueType] -or $Value -isnot [byte] -and $Value -isnot [int16] -and $Value -isnot [int32] -and $Value -isnot [int64] -and $Value -isnot [single] -and $Value -isnot [double] -and $Value -isnot [decimal]) { throw 'Token count must be a number.' }
        if (($Value -is [double] -and ([double]::IsNaN([double]$Value) -or [double]::IsInfinity([double]$Value))) -or ($Value -is [single] -and ([single]::IsNaN([single]$Value) -or [single]::IsInfinity([single]$Value)))) { throw 'Token count must be finite.' }
        try { $number = [decimal]$Value } catch { throw 'Token count is outside the supported range.' }
        if ($number -lt 0 -or [decimal]::Truncate($number) -ne $number -or $number -gt [decimal][long]::MaxValue) { throw 'Token count must be a non-negative integer.' }
        return [long]$number
    }
}

function Initialize-WbUsageDb([string]$DbPath) {
    Initialize-WbUsageNative
    if ([string]::IsNullOrWhiteSpace($DbPath)) { throw 'DbPath is required.' }
    $full = [IO.Path]::GetFullPath($DbPath)
    $dir = [IO.Path]::GetDirectoryName($full)
    if (-not [IO.Directory]::Exists($dir)) { [IO.Directory]::CreateDirectory($dir) | Out-Null }
    $schemaRow = Invoke-WbUsageQuery $full "SELECT name FROM sqlite_master WHERE type='table' AND name='usage_schema_v1'" @()
    if ($schemaRow.Count -gt 0) { $version = 1 }
    else { $version = 0 }
    if ($version -eq 0) {
        $existing = Invoke-WbUsageQuery $full "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'" @()
        if ($existing.Count -gt 0) { throw ("Usage database has unknown schema version $version; refusing to overwrite existing data. Found: " + (($existing | ForEach-Object { $_.name }) -join ', ')) }
        $sql = @(
            'CREATE TABLE usage_events (id TEXT PRIMARY KEY, session_id TEXT NOT NULL, timestamp_utc TEXT NOT NULL, model TEXT NOT NULL, input_tokens INTEGER NOT NULL, output_tokens INTEGER NOT NULL, cache_write_tokens INTEGER NOT NULL, cache_read_tokens INTEGER NOT NULL, cache_write_1h_tokens INTEGER, stop_reason TEXT, cache_breakdown_known INTEGER NOT NULL, is_final INTEGER NOT NULL)',
            'CREATE INDEX usage_events_time_model ON usage_events(timestamp_utc, model)',
            'CREATE TABLE usage_cursors (path TEXT PRIMARY KEY, cursor_json TEXT NOT NULL)',
            'CREATE TABLE trae_snapshots (id INTEGER PRIMARY KEY, captured_utc TEXT NOT NULL, unit TEXT, total TEXT, used TEXT, period_start TEXT, period_end TEXT, reset_text TEXT, source TEXT)',
            'CREATE TABLE usage_schema_v1 (version INTEGER NOT NULL)'
        )
        $schemaParameters = @(); foreach ($unused in $sql) { $schemaParameters += ,@() }
        Invoke-WbUsageBatch $full $sql $schemaParameters
    } elseif ($version -ne $script:WbUsageSchemaVersion) { throw "Unsupported usage database schema version: $version" }
    $null = Invoke-WbUsageQuery $full 'SELECT id FROM usage_events LIMIT 0' @()
}

function Get-WbUsageValue($Row,[string]$Name,$Default = $null) {
    if ($null -eq $Row) { return $Default }
    if ($Row -is [System.Collections.IDictionary]) { if ($Row.Contains($Name)) { return $Row[$Name] }; return $Default }
    $p = $Row.PSObject.Properties[$Name]; if ($null -ne $p) { return $p.Value }; return $Default
}
function ConvertTo-WbUsageUtc([object]$Value) {
    if ($Value -is [DateTimeOffset]) { $dto = $Value }
    elseif ($Value -is [DateTime]) { $dto = [DateTimeOffset]$Value }
    else { $dto = [DateTimeOffset]::Parse([string]$Value,[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::AssumeUniversal) }
    return $dto.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",[Globalization.CultureInfo]::InvariantCulture)
}
function Get-WbUsageProp([string]$DbPath,[string]$Name,[string]$Sql) { (Invoke-WbUsageQuery $DbPath $Sql @())[0][$Name] }

function Save-WbUsageClaudeScan {
    param([Parameter(Mandatory=$true)][string]$DbPath,[Parameter(Mandatory=$true)][AllowEmptyCollection()][object[]]$Rows,[Parameter(Mandatory=$true)][hashtable]$Cursors)
    Initialize-WbUsageDb $DbPath
    $full = [IO.Path]::GetFullPath($DbPath); $sqlList = New-Object 'System.Collections.Generic.List[string]'; $argList = New-Object 'System.Collections.Generic.List[object[]]'
    $update = 'UPDATE usage_events SET session_id=?,timestamp_utc=?,model=?,input_tokens=?,output_tokens=?,cache_write_tokens=?,cache_read_tokens=?,cache_write_1h_tokens=?,stop_reason=COALESCE(?,stop_reason),cache_breakdown_known=?,is_final=? WHERE id=? AND (? > is_final OR (? = is_final AND ? > output_tokens))'
    $insert = 'INSERT OR IGNORE INTO usage_events(id,session_id,timestamp_utc,model,input_tokens,output_tokens,cache_write_tokens,cache_read_tokens,cache_write_1h_tokens,stop_reason,cache_breakdown_known,is_final) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)'
    $enrich = 'UPDATE usage_events SET cache_breakdown_known=1,cache_write_1h_tokens=COALESCE(cache_write_1h_tokens,?) WHERE id=? AND is_final=? AND output_tokens=? AND cache_breakdown_known=0 AND ?=1 AND cache_write_tokens=? AND cache_read_tokens=? AND (? IS NULL OR cache_write_1h_tokens IS NULL OR cache_write_1h_tokens=?)'
    foreach ($row in $Rows) {
        $id = [string](Get-WbUsageValue $row 'Id'); if ([string]::IsNullOrWhiteSpace($id)) { throw 'Each usage row requires Id.' }
        $ts = ConvertTo-WbUsageUtc (Get-WbUsageValue $row 'TimestampUtc')
        $inputTokens=ConvertTo-WbUsageTokenCount (Get-WbUsageValue $row 'InputTokens'); $outputTokens=ConvertTo-WbUsageTokenCount (Get-WbUsageValue $row 'OutputTokens')
        $cacheWriteRaw=Get-WbUsageValue $row 'CacheWriteTokens'; $cacheReadRaw=Get-WbUsageValue $row 'CacheReadTokens'; $cacheWrite=ConvertTo-WbUsageTokenCount $cacheWriteRaw -AllowNull; $cacheRead=ConvertTo-WbUsageTokenCount $cacheReadRaw -AllowNull
        $nums=@($inputTokens,$outputTokens,$(if($null -eq $cacheWrite){0}else{$cacheWrite}),$(if($null -eq $cacheRead){0}else{$cacheRead}))
        $cache1 = ConvertTo-WbUsageTokenCount (Get-WbUsageValue $row 'CacheWrite1hTokens') -AllowNull
        $reason = Get-WbUsageValue $row 'StopReason'; if ([string]::IsNullOrWhiteSpace([string]$reason)) { $reason = $null }
        $session=[string](Get-WbUsageValue $row 'SessionId' ''); $model=[string](Get-WbUsageValue $row 'Model' 'unknown'); $known=[bool](Get-WbUsageValue $row 'CacheBreakdownKnown' $false) -and ($null -ne $cacheWriteRaw) -and ($null -ne $cacheReadRaw); $final=[bool](Get-WbUsageValue $row 'IsFinal' $false)
        $sqlList.Add($update); [object[]]$updateArgs = @($session,$ts,$model,$nums[0],$nums[1],$nums[2],$nums[3],$cache1,$reason,[int]$known,[int]$final,$id,[int]$final,[int]$final,$outputTokens); [void]$argList.Add($updateArgs)
        $sqlList.Add($insert); [object[]]$insertArgs = @($id,$session,$ts,$model,$nums[0],$nums[1],$nums[2],$nums[3],$cache1,$reason,[int]$known,[int]$final); [void]$argList.Add($insertArgs)
        $sqlList.Add($enrich); [object[]]$enrichArgs = @($cache1,$id,[int]$final,$outputTokens,[int]$known,$nums[2],$nums[3],$cache1,$cache1); [void]$argList.Add($enrichArgs)
    }
    foreach ($key in $Cursors.Keys) { $json = ConvertTo-Json -InputObject $Cursors[$key] -Depth 50 -Compress; $sqlList.Add('INSERT OR REPLACE INTO usage_cursors(path,cursor_json) VALUES(?,?)'); [object[]]$cursorArgs = @([IO.Path]::GetFullPath([string]$key),$json); [void]$argList.Add($cursorArgs) }
    if ($sqlList.Count -eq 0) { return }
    Invoke-WbUsageBatch $full $sqlList.ToArray() $argList.ToArray()
}

function Get-WbUsageCursors {
    param([Parameter(Mandatory=$true)][string]$DbPath)
    Initialize-WbUsageDb $DbPath; $result = @{}
    foreach ($r in (Invoke-WbUsageQuery ([IO.Path]::GetFullPath($DbPath)) 'SELECT path,cursor_json FROM usage_cursors' @())) { $result[$r['path']] = ConvertFrom-Json -InputObject $r['cursor_json'] }
    return $result
}

function Get-WbUsagePricing([string]$PricingPath) {
    $p = if ([string]::IsNullOrWhiteSpace($PricingPath)) { Join-Path $PSScriptRoot 'UsagePricing.json' } else { $PricingPath }; if (-not (Test-Path -LiteralPath $p)) { return @{} }
    $raw = [IO.File]::ReadAllText($p,[Text.Encoding]::UTF8); if ([string]::IsNullOrWhiteSpace($raw)) { return @{} }
    $parsed = ConvertFrom-Json -InputObject $raw; if ($null -eq $parsed.models) { return @{} }; return $parsed.models
}
function Get-WbUsageProperty($Object,[string]$Name) {
    if ($null -eq $Object) { return $null }
    if ($Object -is [System.Collections.IDictionary]) { if ($Object.Contains($Name)) { return $Object[$Name] }; return $null }
    $property=$Object.PSObject.Properties[$Name]; if($null -ne $property){return $property.Value}; return $null
}
function Get-WbUsageCost($Row,$Pricing) {
    if ($Row.cache_breakdown_known -eq 0) { return $null }
    $p = Get-WbUsageProperty $Pricing ([string]$Row.model); if ($null -eq $p) { return $null }
    $inputPrice=Get-WbUsageProperty $p 'input'; $outputPrice=Get-WbUsageProperty $p 'output'; $writePrice=Get-WbUsageProperty $p 'cacheWrite'; $readPrice=Get-WbUsageProperty $p 'cacheRead'; $write1hPrice=Get-WbUsageProperty $p 'cacheWrite1h'
    if ($null -eq $inputPrice -or $null -eq $outputPrice -or $null -eq $writePrice -or $null -eq $readPrice) { return $null }
    if ($null -eq $Row.cache_write_1h_tokens -and [long]$Row.cache_write_tokens -gt 0 -and $null -ne $write1hPrice -and [decimal]$write1hPrice -ne [decimal]$writePrice) { return $null }
    $m = [decimal]1000000; $cost = ([decimal]$Row.input_tokens*[decimal]$inputPrice + [decimal]$Row.output_tokens*[decimal]$outputPrice + [decimal]$Row.cache_write_tokens*[decimal]$writePrice + [decimal]$Row.cache_read_tokens*[decimal]$readPrice)/$m
    if ([long]$Row.cache_write_1h_tokens -gt 0) { if ($null -eq $write1hPrice) { return $null }; $cost += ([decimal]$Row.cache_write_1h_tokens*([decimal]$write1hPrice-[decimal]$writePrice))/$m }
    return $cost
}
function Get-WbUsageRate($InputTokens,$WriteTokens,$ReadTokens,$Known) {
    if (-not $Known) { return $null }; $denom = [decimal]$InputTokens+[decimal]$WriteTokens+[decimal]$ReadTokens; if ($denom -eq 0) { return $null }; return ([decimal]$ReadTokens*100)/$denom
}

function ConvertTo-WbUsageLocalBoundary([datetime]$LocalTime) {
    $offset = [TimeZoneInfo]::Local.GetUtcOffset($LocalTime)
    ConvertTo-WbUsageUtc ([DateTimeOffset]::new($LocalTime, $offset))
}

function Get-WbUsageView {
    param([Parameter(Mandatory=$true)][string]$DbPath,[ValidateSet('today','7d','30d','heatmap')][string]$Range='7d',[string]$Model,[string]$Search,[int]$Page=1,[int]$PageSize=50,[DateTimeOffset]$Now=([DateTimeOffset]::Now),[string]$PricingPath,
        [Nullable[datetime]]$SelectionStart, [Nullable[datetime]]$SelectionEnd)
    Initialize-WbUsageDb $DbPath
    if ($Page -lt 1) { $Page=1 }; if ($PageSize -lt 1) { $PageSize=50 }; if ($PageSize -gt 500) { $PageSize=500 }
    $today = $Now.ToLocalTime().Date
    $days = switch ($Range) {
        'today' { 1 }
        '7d' { 7 }
        '30d' { 30 }
        'heatmap' { 365 + (([int]$today.DayOfWeek + 6) % 7) }
    }
    $startLocal = $today.AddDays(1 - $days)
    $startUtc = ConvertTo-WbUsageLocalBoundary $startLocal
    $endUtc = ConvertTo-WbUsageUtc $Now
    $hasSelection = $Range -eq 'heatmap' -and $null -ne $SelectionStart -and $null -ne $SelectionEnd
    if ($hasSelection) {
        $SelectionStart = $SelectionStart.Date
        $SelectionEnd = $SelectionEnd.Date
    }
    $db=[IO.Path]::GetFullPath($DbPath); $baseWhere='timestamp_utc>=? AND timestamp_utc<=?'; $baseArgs=New-Object 'System.Collections.Generic.List[object]'; $baseArgs.Add($startUtc); $baseArgs.Add($endUtc)
    if (-not [string]::IsNullOrWhiteSpace($Model)) { $baseWhere+=' AND model=?'; $baseArgs.Add($Model) }
    $detailWhere=$baseWhere; $detailArgs=New-Object 'System.Collections.Generic.List[object]'; foreach($arg in $baseArgs){$detailArgs.Add($arg)}
    if ($hasSelection) {
        $detailWhere += ' AND timestamp_utc>=? AND timestamp_utc<?'
        $detailArgs.Add((ConvertTo-WbUsageLocalBoundary $SelectionStart))
        $detailArgs.Add((ConvertTo-WbUsageLocalBoundary $SelectionEnd.AddDays(1)))
    }
    if(-not [string]::IsNullOrWhiteSpace($Search)){ $detailWhere+=" AND (instr(lower(id),lower(?))>0 OR instr(lower(session_id),lower(?))>0 OR instr(lower(model),lower(?))>0 OR instr(lower(COALESCE(stop_reason,'')),lower(?))>0)"; for($i=0;$i -lt 4;$i++){$detailArgs.Add($Search)} }
    $countArgs=$detailArgs.ToArray(); $pageArgs=New-Object 'System.Collections.Generic.List[object]'; foreach($arg in $countArgs){$pageArgs.Add($arg)}; $pageArgs.Add($PageSize); $pageArgs.Add(($Page-1)*$PageSize)
    $querySql=@(
        "SELECT id,session_id,timestamp_utc,model,input_tokens,output_tokens,cache_write_tokens,cache_read_tokens,cache_write_1h_tokens,stop_reason,cache_breakdown_known FROM usage_events WHERE $baseWhere",
        "SELECT DISTINCT model FROM usage_events WHERE timestamp_utc>=? AND timestamp_utc<=? ORDER BY model",
        "SELECT COUNT(*) AS total_count FROM usage_events WHERE $detailWhere",
        "SELECT id,timestamp_utc,model,input_tokens,output_tokens,cache_write_tokens,cache_read_tokens,cache_write_1h_tokens,stop_reason,cache_breakdown_known FROM usage_events WHERE $detailWhere ORDER BY timestamp_utc DESC,id LIMIT ? OFFSET ?"
    )
    [object[][]]$queryArgs=@($baseArgs.ToArray(),[object[]]@($startUtc,$endUtc),$countArgs,$pageArgs.ToArray())
    $readSnapshot=Invoke-WbUsageQueryBatch $db $querySql $queryArgs
    $aggregateRows=$readSnapshot[0]; $optionRows=$readSnapshot[1]; $countRows=$readSnapshot[2]; $pageRaw=$readSnapshot[3]
    $pricing=Get-WbUsagePricing $PricingPath
    $summary=@{RequestCount=0;TotalTokens=[long]0;InputTokens=[long]0;OutputTokens=[long]0;CacheWriteTokens=[long]0;CacheReadTokens=[long]0;CacheKnown=$true;CostUsd=[decimal]0;UnpricedCount=0}
    $modelStats=@{}; $bucketCount=if($Range -eq 'today'){24}else{$days}; $buckets=New-Object 'System.Collections.Generic.List[object]'
    $invariant = [Globalization.CultureInfo]::InvariantCulture
    for($i=0;$i -lt $bucketCount;$i++){ $label=if($Range -eq 'today'){$startLocal.AddHours($i).ToString('HH:00', $invariant)}else{$startLocal.AddDays($i).ToString('yyyy-MM-dd', $invariant)}; [void]$buckets.Add(@{Label=$label;RequestCount=0;TotalTokens=[long]0;InputTokens=[long]0;OutputTokens=[long]0;CacheWriteTokens=[long]0;CacheReadTokens=[long]0;CacheKnown=$true;CostUsd=[decimal]0;UnpricedCount=0}) }
    foreach ($r in $aggregateRows) {
        $cost=Get-WbUsageCost -Row $r -Pricing $pricing; $tokens=[long]$r.input_tokens+[long]$r.output_tokens+[long]$r.cache_write_tokens+[long]$r.cache_read_tokens; $isKnown=([long]$r.cache_breakdown_known -ne 0)
        $localTs = ([DateTimeOffset]::Parse([string]$r.timestamp_utc, [Globalization.CultureInfo]::InvariantCulture)).ToLocalTime()
        $localDate = $localTs.Date
        $bucketIndex = if ($Range -eq 'today') { $localTs.Hour } else { [int]($localDate - $startLocal).TotalDays }
        if ($bucketIndex -ge 0 -and $bucketIndex -lt $buckets.Count) {
            $bucket = $buckets[$bucketIndex]
            $bucket.RequestCount++
            $bucket.TotalTokens += $tokens
            $bucket.InputTokens += [long]$r.input_tokens
            $bucket.CacheWriteTokens += [long]$r.cache_write_tokens
            $bucket.CacheReadTokens += [long]$r.cache_read_tokens
            if (-not $isKnown) { $bucket.CacheKnown = $false }
            if ($null -eq $cost) { $bucket.UnpricedCount++ } else { $bucket.CostUsd += [decimal]$cost }
        }
        if ($hasSelection -and ($localDate -lt $SelectionStart -or $localDate -gt $SelectionEnd)) { continue }
        $summary.RequestCount++; $summary.TotalTokens+=$tokens; $summary.InputTokens+=[long]$r.input_tokens; $summary.OutputTokens+=[long]$r.output_tokens; $summary.CacheWriteTokens+=[long]$r.cache_write_tokens; $summary.CacheReadTokens+=[long]$r.cache_read_tokens; if(-not $isKnown){$summary.CacheKnown=$false}; if($null -eq $cost){$summary.UnpricedCount++}else{$summary.CostUsd += [decimal]$cost}
        $modelKey=[string]$r.model; if(-not $modelStats.ContainsKey($modelKey)){$modelStats[$modelKey]=@{Model=$modelKey;RequestCount=0;TotalTokens=[long]0;InputTokens=[long]0;OutputTokens=[long]0;CacheWriteTokens=[long]0;CacheReadTokens=[long]0;CacheKnown=$true;CostUsd=[decimal]0;UnpricedCount=0}}
        $ms=$modelStats[$modelKey]; $ms.RequestCount++; $ms.TotalTokens+=$tokens; $ms.InputTokens+=[long]$r.input_tokens; $ms.OutputTokens+=[long]$r.output_tokens; $ms.CacheWriteTokens+=[long]$r.cache_write_tokens; $ms.CacheReadTokens+=[long]$r.cache_read_tokens; if(-not $isKnown){$ms.CacheKnown=$false}; if($null -eq $cost){$ms.UnpricedCount++}else{$ms.CostUsd += [decimal]$cost}
    }
    $series=New-Object 'System.Collections.Generic.List[object]'; foreach($b in $buckets){$dayCost=if($b.UnpricedCount){$null}else{$b.CostUsd}; [void]$series.Add(@{Label=$b.Label;CostUsd=$dayCost;RequestCount=$b.RequestCount;TotalTokens=$b.TotalTokens;CacheHitRate=(Get-WbUsageRate $b.InputTokens $b.CacheWriteTokens $b.CacheReadTokens $b.CacheKnown)})}
    $models=New-Object 'System.Collections.Generic.List[object]'; foreach($name in @($modelStats.Keys|Sort-Object)){ $m=$modelStats[$name]; $mCost=if($m.UnpricedCount){$null}else{$m.CostUsd}; [void]$models.Add(@{Model=$m.Model;CostUsd=$mCost;RequestCount=$m.RequestCount;TotalTokens=$m.TotalTokens;CacheHitRate=(Get-WbUsageRate $m.InputTokens $m.CacheWriteTokens $m.CacheReadTokens $m.CacheKnown);InputTokens=$m.InputTokens;OutputTokens=$m.OutputTokens;CacheWriteTokens=$m.CacheWriteTokens;CacheReadTokens=$m.CacheReadTokens}) }
    $summaryCost=if($summary.UnpricedCount){$null}else{$summary.CostUsd}; $summaryRate=Get-WbUsageRate $summary.InputTokens $summary.CacheWriteTokens $summary.CacheReadTokens $summary.CacheKnown
    $options=New-Object 'System.Collections.Generic.List[string]'; foreach($o in $optionRows){[void]$options.Add([string]$o['model'])}
    $total=0; if($countRows.Count -gt 0){$total=[int]$countRows[0]['total_count']}
    $pageRows=New-Object 'System.Collections.Generic.List[object]'; foreach($r in $pageRaw){[void]$pageRows.Add(@{Id=$r.id;TimestampUtc=$r.timestamp_utc;Model=$r.model;CostUsd=(Get-WbUsageCost $r $pricing);InputTokens=$r.input_tokens;OutputTokens=$r.output_tokens;CacheWriteTokens=$r.cache_write_tokens;CacheReadTokens=$r.cache_read_tokens;CacheHitRate=(Get-WbUsageRate $r.input_tokens $r.cache_write_tokens $r.cache_read_tokens ([long]$r.cache_breakdown_known -ne 0));StopReason=$r.stop_reason})}
    return @{Range=$Range;Summary=@{CostUsd=$summaryCost;RequestCount=$summary.RequestCount;TotalTokens=$summary.TotalTokens;CacheHitRate=$summaryRate;UnpricedCount=$summary.UnpricedCount};Series=$series.ToArray();Models=$models.ToArray();Rows=$pageRows.ToArray();ModelOptions=$options.ToArray();TotalRows=$total;Page=$Page;PageSize=$PageSize}
}

function Save-WbUsageTraeSnapshot {
    param([Parameter(Mandatory=$true)][string]$DbPath,[Parameter(Mandatory=$true)]$Snapshot)
    Initialize-WbUsageDb $DbPath; $captured=Get-WbUsageValue $Snapshot 'CapturedUtc'; if($null -eq $captured){$captured=[DateTimeOffset]::UtcNow}; $ts=ConvertTo-WbUsageUtc $captured
    $fields=@('Unit','Total','Used','PeriodStart','PeriodEnd','ResetText','Source'); $values=@(); foreach($f in $fields){$values+=,(Get-WbUsageValue $Snapshot $f)}; if($null -eq $values[6]){$values[6]='manual'}; if($values[6] -notin @('manual','official_import')){throw 'Source must be manual or official_import.'}
    $sql='INSERT INTO trae_snapshots(captured_utc,unit,total,used,period_start,period_end,reset_text,source) VALUES(?,?,?,?,?,?,?,?)'; [object[]]$snapshotArgs = @($ts) + $values; $batchArgs=New-Object 'System.Collections.Generic.List[object[]]'; [void]$batchArgs.Add($snapshotArgs); Invoke-WbUsageBatch ([IO.Path]::GetFullPath($DbPath)) @($sql) $batchArgs.ToArray()
}
function Get-WbUsageTraeSnapshot {
    param([Parameter(Mandatory=$true)][string]$DbPath)
    Initialize-WbUsageDb $DbPath; $r=@(Invoke-WbUsageQuery ([IO.Path]::GetFullPath($DbPath)) 'SELECT captured_utc,unit,total,used,period_start,period_end,reset_text,source FROM trae_snapshots ORDER BY captured_utc DESC,id DESC LIMIT 1' @()); if($r.Count -eq 0){return $null}; return @{CapturedUtc=$r[0]['captured_utc'];Unit=$r[0]['unit'];Total=$r[0]['total'];Used=$r[0]['used'];PeriodStart=$r[0]['period_start'];PeriodEnd=$r[0]['period_end'];ResetText=$r[0]['reset_text'];Source=$r[0]['source']}
}
