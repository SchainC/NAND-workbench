# Read the official 30-day workbook by sheet and header names. Do not import member identity fields.
function Read-WbTraeWorkbook([string]$Path) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    . (Join-Path $PSScriptRoot 'DppmWorkbook.ps1')
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    function Read-TraeXmlPart([string]$part) {
        $reader = New-DppmWorkbookXmlReader $archive $part
        try {
            $doc = New-Object Xml.XmlDocument
            $doc.XmlResolver = $null
            $doc.Load($reader)
            return $doc
        } finally { $reader.Dispose() }
    }
    try {
        $book = Read-TraeXmlPart 'xl/workbook.xml'
        $relations = Get-DppmWorkbookRelationships $archive 'xl/_rels/workbook.xml.rels'
        $strings = @()
        if ($archive.GetEntry('xl/sharedStrings.xml')) {
            $strings = @((Read-TraeXmlPart 'xl/sharedStrings.xml').sst.si | ForEach-Object { $_.InnerText })
        }
        $rows = New-Object 'System.Collections.Generic.List[object]'
        $summary = @{}
        $loaded = @()
        foreach ($sheet in $book.workbook.sheets.sheet) {
            $name = [string]$sheet.name
            if ($name -notin @('问答用量明细','补全用量明细','成员用量配额','成员用量明细')) { continue }
            $rel = $relations | Where-Object { $_.Id -eq $sheet.GetAttribute('r:id') }
            $part = Resolve-DppmWorkbookPart 'xl/workbook.xml' $rel
            $table = Read-TraeXmlPart $part
            $headers = @{}
            $records = New-Object 'System.Collections.Generic.List[object]'
            foreach ($row in $table.worksheet.sheetData.row) {
                $record = @{}
                foreach ($cell in $row.c) {
                    $col = $cell.r -replace '\d+$',''
                    $value = [string]$cell.v
                    if ($cell.t -eq 's') { $value = $strings[[int]$value] }
                    if ($cell.t -eq 'inlineStr') { $value = $cell.is.InnerText }
                    if ($row.r -eq '1') { $headers[$col] = $value.Trim(); continue }
                    $key = $headers[$col]
                    if (-not $key -or ($name -eq '成员用量配额' -and $key -notlike '*限额')) { continue }
                    if ($name -eq '成员用量明细' -and $key -ne '周期' -and $key -notmatch '(Token|金额)消耗(总量)?$') { continue }
                    if ($value -eq '-' -or $value -eq '') { $value = $null }
                    $record[$key] = $value
                }
                if ($row.r -eq '1') {
                    if ($name -in @('问答用量明细','补全用量明细')) {
                        $expected = @('时间','客户端','模型','Token消耗')
                        if ($name -eq '问答用量明细') {
                            $expected += @('调用模型次数','输入Token','输出Token','读取 Cache Token','缓存写入/命中Token','消耗来源')
                        }
                        foreach ($required in $expected) {
                            if ($headers.Values -notcontains $required) { throw "$name 缺少 $required 列。" }
                        }
                    }
                    continue
                }
                if ($name -like '成员*') { $records.Add($record); continue }
                $time = [datetime]::ParseExact($record['时间'],'yyyy-MM-dd HH:mm:ss',[Globalization.CultureInfo]::InvariantCulture)
                $dto = [datetimeoffset]::new($time,[timespan]::FromHours(8))
                $cue = $name -eq '补全用量明细'
                if (-not $record['模型'] -or $record['Token消耗'] -notmatch '^\d+$') { throw 'TRAE 导出明细缺少模型或 Token 总量。' }
                if (-not $cue -and $record['调用模型次数'] -notmatch '^\d+$') { throw 'TRAE 导出明细缺少调用次数。' }
                foreach ($key in $record.Keys) {
                    if ($key -match 'Token' -and $null -ne $record[$key] -and $record[$key] -notmatch '^\d+$') {
                        throw "TRAE 导出字段 $key 不是有效的 Token 数。"
                    }
                }
                $rows.Add([ordered]@{
                    TimestampUtc = ConvertTo-WbUsageUtc $dto
                    Id = $record['Session ID']; Model = $record['模型']; Client = $record['客户端']
                    Source = $(if ($cue) { 'CUE 补全' } else { $record['消耗来源'] })
                    TotalTokens = [long]$record['Token消耗']; RequestCount = $record['调用模型次数']
                    InputTokens = $record['输入Token']; OutputTokens = $record['输出Token']
                    CacheReadTokens = $record['读取 Cache Token']; CacheWriteTokens = $record['缓存写入/命中Token']
                    OriginalTokens = $record['Token消耗（折前）']; OriginalInput = $record['输入Token（折前）']
                    OriginalOutput = $record['输出Token（折前）']; OriginalRead = $record['读取 Cache Token（折前）']
                    OriginalWrite = $record['缓存写入/命中Token（折前）']
                })
            }
            $loaded += $name
            if ($name -like '成员*') { $summary[$name] = $records.ToArray() }
        }
        if ($loaded -notcontains '问答用量明细' -or $loaded -notcontains '补全用量明细') { throw 'TRAE 导出文件缺少明细表。' }
        return @{ rows=$rows.ToArray(); periods=$summary['成员用量明细']; limits=$summary['成员用量配额']; exportedUtc=[datetimeoffset]::UtcNow.ToString('o') }
    } finally { $archive.Dispose() }
}

function Get-WbTraeReport([string]$DbPath) {
    Initialize-WbUsageDb $DbPath
    $exists = @(Invoke-WbUsageQuery $DbPath "SELECT name FROM sqlite_master WHERE name='trae_report'" @())
    if (-not $exists.Count) { return $null }
    $saved = @(Invoke-WbUsageQuery $DbPath 'SELECT payload FROM trae_report WHERE id=1' @())
    if ($saved.Count) { return ($saved[0]['payload'] | ConvertFrom-Json) }
}

function Save-WbTraeReport($DbPath, $Report, $Quota) {
    Initialize-WbUsageDb $DbPath
    $time = ConvertTo-WbUsageUtc ([datetimeoffset]::UtcNow)
    $details = [ordered]@{
        capturedUtc=$time; unit='元'; used=$Quota.Used; total=$Quota.Total
        periodStart=$Quota.PeriodStart; periodEnd=$Quota.PeriodEnd; resetDate=$Quota.ResetDate
        cueTokens=$Quota.CueTokens; models=$Quota.Models; overage=$Quota.Overage
        overagePanel=$Quota.OveragePanel; enterprisePanel=$Quota.EnterprisePanel
        exportedUtc=$Report.exportedUtc; date=$Report.date; signature=$Report.signature
        periods=$Report.periods; limits=$Report.limits; rows=$Report.rows
    }
    $json = ConvertTo-Json -InputObject $details -Depth 7 -Compress
    $path = Join-Path (Split-Path -Parent $DbPath) 'trae-usage-latest.json'
    $tmp = $path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    $writeSnapshot = (-not $Quota.SkipSnapshot) -and ($null -ne $Quota.Total) -and ($null -ne $Quota.Used)
    try {
        [IO.File]::WriteAllText($tmp,$json,(New-Object Text.UTF8Encoding($false)))
        $sql = New-Object 'System.Collections.Generic.List[string]'
        $sql.Add('CREATE TABLE IF NOT EXISTS trae_report (id INTEGER PRIMARY KEY, payload TEXT NOT NULL)')
        $sql.Add('INSERT OR REPLACE INTO trae_report(id,payload) VALUES(1,?)')
        $parameters = New-Object 'System.Collections.Generic.List[object[]]'
        $parameters.Add(@())
        $parameters.Add(@($json))
        if ($writeSnapshot) {
            $sql.Add('INSERT INTO trae_snapshots(captured_utc,unit,total,used,period_start,period_end,reset_text,source) VALUES(?,?,?,?,?,?,?,?)')
            $parameters.Add(@($time,'元',$Quota.Total,$Quota.Used,$Quota.PeriodStart,$Quota.PeriodEnd,($Quota.ResetDate + ' 重置'),'official_import'))
        }
        Invoke-WbUsageBatch $DbPath $sql.ToArray() $parameters.ToArray()
        if ([IO.File]::Exists($path)) { [IO.File]::Replace($tmp,$path,[NullString]::Value) }
        else { [IO.File]::Move($tmp,$path) }
    } finally { if ([IO.File]::Exists($tmp)) { [IO.File]::Delete($tmp) } }
}

# Keep the workbook and snapshots untouched. Use pre-discount counts throughout
# the view. CUE and older exports may have only a single set of token columns.
function Get-WbTraeActualTokens($Record) {
    if ($null -ne $Record.OriginalTokens -and [string]$Record.OriginalTokens -ne '') { return [long]$Record.OriginalTokens }
    if ($null -ne $Record.TotalTokens) { return [long]$Record.TotalTokens }
}

function Get-WbTraeBillableTokens($ActualTokens) {
    if ($null -ne $ActualTokens) { return [decimal]$ActualTokens / 2 }
}

function ConvertTo-WbTraeUsageRow($Record) {
    $actual = Get-WbTraeActualTokens $Record
    $original = $null -ne $Record.OriginalTokens -and [string]$Record.OriginalTokens -ne ''
    return @{
        TimestampUtc=$Record.TimestampUtc; Id=$Record.Id; Model=$Record.Model; Client=$Record.Client
        Source=$Record.Source; RequestCount=$Record.RequestCount; Records=1
        TotalTokens=$actual; BillableTokens=(Get-WbTraeBillableTokens $actual); OfficialTokens=$Record.TotalTokens
        InputTokens=if ($original) { $Record.OriginalInput } else { $Record.InputTokens }
        OutputTokens=if ($original) { $Record.OriginalOutput } else { $Record.OutputTokens }
        CacheReadTokens=if ($original) { $Record.OriginalRead } else { $Record.CacheReadTokens }
        CacheWriteTokens=if ($original) { $Record.OriginalWrite } else { $Record.CacheWriteTokens }
    }
}

function Get-WbTraeView($DbPath, $Query, [datetimeoffset]$Now = [datetimeoffset]::Now) {
    $report = Get-WbTraeReport $DbPath
    $zone = [timespan]::FromHours(8)
    $today = $Now.ToOffset($zone).Date
    $lastDay = if ($report.date) { [datetime]::ParseExact($report.date,'yyyy-MM-dd',[Globalization.CultureInfo]::InvariantCulture) }
    $days = switch ($Query.Range) {
        'today' { 1 }
        '7d' { 7 }
        '30d' { 30 }
        'heatmap' { 365 + (([int]$today.DayOfWeek + 6) % 7) }
    }
    $start = $today.AddDays(1 - $days)
    $hourly = $Query.Range -eq 'today'
    $count = if ($hourly) { 24 } else { $days }
    $series = for ($i = 0; $i -lt $count; $i++) {
        $label = if ($hourly) { $start.AddHours($i).ToString('HH:mm') } else { $start.AddDays($i).ToString('yyyy-MM-dd') }
        $day = if ($hourly) { $today } else { $start.AddDays($i) }
        $known = $lastDay -and $day -ge $lastDay.AddDays(-29) -and $day -le $lastDay
        $zero = if ($known) { 0L }
        @{Label=$label; TotalTokens=$zero; RequestCount=$zero; Records=$zero; CostUsd=$null; CacheHitRate=$null; OutsideRange=(-not $known)}
    }
    $fields = 'TotalTokens','InputTokens','OutputTokens','CacheReadTokens','CacheWriteTokens','RequestCount','OfficialTokens'
    $summary = @{Records=0; CostUsd=$null; CacheHitRate=$null}
    $models = @{}
    $options = @{}
    $filtered = New-Object 'System.Collections.Generic.List[object]'
    $selection = $Query.Range -eq 'heatmap' -and $Query.SelectionStart -and $Query.SelectionEnd
    foreach ($record in $report.rows) {
        $ts = ([datetimeoffset]::Parse($record.TimestampUtc)).ToOffset($zone)
        if ($ts.Date -lt $start -or $ts -gt $Now) { continue }
        $options[$record.Model] = $true
        if ($Query.Model -and $record.Model -ne $Query.Model) { continue }
        $row = ConvertTo-WbTraeUsageRow $record
        $idx = if ($hourly) { $ts.Hour } else { [int]($ts.Date - $start).TotalDays }
        $bucket = $series[$idx]
        $bucket.TotalTokens += [long]$row.TotalTokens
        if ($null -ne $row.RequestCount) { $bucket.RequestCount = [long]$bucket.RequestCount + [long]$row.RequestCount }
        elseif (-not $bucket.Records) { $bucket.RequestCount = $null }
        if ($null -ne $row.CacheReadTokens) { $bucket.CacheReadTokens = [long]$bucket.CacheReadTokens + [long]$row.CacheReadTokens }
        $bucket.Records++
        if ($selection -and ($ts.Date -lt $Query.SelectionStart -or $ts.Date -gt $Query.SelectionEnd)) { continue }
        if (-not $models.ContainsKey($row.Model)) { $models[$row.Model] = @{Model=$row.Model; Records=0} }
        foreach ($target in @($summary,$models[$row.Model])) {
            $target.Records++
            foreach ($field in $fields) {
                if ($null -ne $row.$field) { $target[$field] = [long]$target[$field] + [long]$row.$field }
            }
        }
        $searchText = "$($row.Model) $($row.Id) $($row.Client) $($row.Source)"
        if ($Query.Search -and $searchText.IndexOf($Query.Search, [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }
        $filtered.Add($row)
    }
    if ($report -and -not $summary.Records -and $lastDay -eq $today -and (-not $selection -or $Query.SelectionStart -ge $lastDay.AddDays(-29))) {
        $summary.TotalTokens = 0L
        $summary.RequestCount = 0L
    }
    # Divide only after aggregation, retaining odd totals exactly (e.g. 101 -> 50.5).
    foreach ($target in @($summary) + @($models.Values) + @($series)) {
        $target.BillableTokens = Get-WbTraeBillableTokens $target.TotalTokens
    }
    $size = [math]::Max(1,[int]$Query.PageSize)
    $page = [math]::Max(1,[math]::Min([int]$Query.Page,[int][math]::Ceiling($filtered.Count/$size)))
    $rows = @($filtered | Sort-Object TimestampUtc -Descending | Select-Object -Skip (($page-1)*$size) -First $size)
    return @{
        IsTrae=$true; Range=$Query.Range; Summary=$summary; Models=@($models.Values | Sort-Object { $_.TotalTokens } -Descending)
        Rows=$rows; Series=$(if ($report) { $series }); ModelOptions=@($options.Keys | Sort-Object)
        TotalRows=$filtered.Count; Page=$page; PageSize=$size; ExportedUtc=$report.exportedUtc
        BillingModels=$report.models; Overage=$report.overage; CueTokens=$report.cueTokens; Periods=$report.periods; Limits=$report.limits
        OveragePanel=$report.overagePanel; EnterprisePanel=$report.enterprisePanel
    }
}
