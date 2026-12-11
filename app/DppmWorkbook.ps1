# 批次记录的 OOXML 读写。不依赖 Excel；只打开所需 ZIP 条目。
Add-Type -AssemblyName System.IO.Compression -ErrorAction Stop

$script:DppmBookInvariant = [System.Globalization.CultureInfo]::InvariantCulture
$script:DppmBookSpreadsheetNs = 'http://schemas.openxmlformats.org/spreadsheetml/2006/main'
$script:DppmBookStrictSpreadsheetNs = 'http://purl.oclc.org/ooxml/spreadsheetml/main'
$script:DppmBookPackageRelsNs = 'http://schemas.openxmlformats.org/package/2006/relationships'
$script:DppmBookOfficeRelsNs = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'
$script:DppmBookStrictOfficeRelsNs = 'http://purl.oclc.org/ooxml/officeDocument/relationships'
$script:DppmBookSheetName = '批次记录'
$script:DppmBookMarker = 'PersonalWorkbench:DppmBatchWorkbook:1'
$script:DppmBookHeaders = @('日期', '批次号', '产品 / 料号', '检验总数', '不良数', '不良率', 'DPPM 点估计', 'DPPM 上限', '目标DPPM', '判定')
$script:DppmBookFields = @{ D = '检验总数'; E = '不良数'; I = '目标 DPPM'; H = '置信水平' }
$script:DppmBookColumns = 'ABCDEFGHIJ'
$script:DppmBookInputColumns = 'ABCDEI'

function New-DppmWorkbookXmlReader($Archive, [string]$Part) {
    $entry = $Archive.GetEntry($Part)
    if ($null -eq $entry) { throw "工作簿缺少部件：$Part。" }
    $settings = [System.Xml.XmlReaderSettings]::new()
    $settings.CloseInput = $true
    $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $stream = $entry.Open()
    try { return [System.Xml.XmlReader]::Create($stream, $settings) }
    catch { $stream.Dispose(); throw }
}

function Get-DppmWorkbookRelationships($Archive, [string]$Part) {
    $reader = New-DppmWorkbookXmlReader $Archive $Part
    try {
        [void]$reader.MoveToContent()
        if (-not $reader.IsStartElement('Relationships', $script:DppmBookPackageRelsNs)) { throw "无效的工作簿关系：$Part。" }
        while ($reader.Read()) {
            if ($reader.Depth -ne 1 -or -not $reader.IsStartElement('Relationship', $script:DppmBookPackageRelsNs)) { continue }
            $type = $reader.GetAttribute('Type')
            if (-not $type) { continue }
            $separator = $type.LastIndexOf('/')
            if ($separator -lt 0) { continue }
            $ns = $type.Substring(0, $separator)
            if ($ns -cne $script:DppmBookOfficeRelsNs -and $ns -cne $script:DppmBookStrictOfficeRelsNs) { continue }
            [pscustomobject]@{
                Id = $reader.GetAttribute('Id')
                Kind = $type.Substring($separator + 1)
                Target = $reader.GetAttribute('Target')
                External = $reader.GetAttribute('TargetMode') -ceq 'External'
            }
        }
    } finally { $reader.Dispose() }
}

function Resolve-DppmWorkbookPart([string]$FromPart, $Relationship) {
    $target = $Relationship.Target
    if ($Relationship.External -or -not $target -or $target -match '[\\:#?]' -or $target.StartsWith('//')) {
        throw '工作簿关系必须指向文件内部的部件。'
    }
    $base = [uri]::new('https://xlsx.invalid/' + $FromPart)
    return [uri]::new($base, $target).GetComponents([System.UriComponents]::Path, [System.UriFormat]::UriEscaped)
}

function Get-DppmWorkbookLayout($Archive) {
    $office = Get-DppmWorkbookRelationships $Archive '_rels/.rels' | Where-Object Kind -CEQ 'officeDocument' | Select-Object -First 1
    if ($null -eq $office) { throw '未找到 Excel 工作簿部件。' }
    $workbookPart = Resolve-DppmWorkbookPart '' $office
    $reader = New-DppmWorkbookXmlReader $Archive $workbookPart
    $sheetCount = 0
    $sheetId = $null
    $date1904 = $false
    try {
        [void]$reader.MoveToContent()
        $ns = $reader.NamespaceURI
        if ($reader.LocalName -cne 'workbook' -or ($ns -cne $script:DppmBookSpreadsheetNs -and $ns -cne $script:DppmBookStrictSpreadsheetNs)) { throw '无法识别 Excel 工作簿。' }
        while ($reader.Read()) {
            if ($reader.Depth -eq 1 -and $reader.IsStartElement('workbookPr', $ns)) {
                $date1904 = $reader.GetAttribute('date1904') -cin @('1', 'true')
            } elseif ($reader.Depth -eq 2 -and $reader.IsStartElement('sheet', $ns)) {
                $sheetCount++
                if ($reader.GetAttribute('name') -ceq $script:DppmBookSheetName) {
                    if ($null -ne $sheetId) { throw '工作簿包含重复的「批次记录」工作表。' }
                    $sheetId = $reader.GetAttribute('id', $script:DppmBookOfficeRelsNs)
                    if (-not $sheetId) { $sheetId = $reader.GetAttribute('id', $script:DppmBookStrictOfficeRelsNs) }
                    if (-not $sheetId) { throw '「批次记录」缺少工作表关系。' }
                }
            }
        }
    } finally { $reader.Dispose() }
    if (-not $sheetId) { throw '未找到名为「批次记录」的工作表。' }
    $slash = $workbookPart.LastIndexOf('/') + 1
    $relsPart = $workbookPart.Substring(0, $slash) + '_rels/' + $workbookPart.Substring($slash) + '.rels'
    $sheet = $null
    $sharedStrings = $null
    foreach ($relationship in (Get-DppmWorkbookRelationships $Archive $relsPart)) {
        if ($relationship.Kind -ceq 'worksheet' -and $relationship.Id -ceq $sheetId) {
            $sheet = Resolve-DppmWorkbookPart $workbookPart $relationship
        } elseif ($relationship.Kind -ceq 'sharedStrings') {
            $sharedStrings = Resolve-DppmWorkbookPart $workbookPart $relationship
        }
    }
    if (-not $sheet) { throw '无法定位「批次记录」的工作表部件。' }
    return [pscustomobject]@{ Sheet = $sheet; SharedStrings = $sharedStrings; SingleSheet = ($sheetCount -eq 1); Date1904 = $date1904; Namespace = $ns }
}

function Read-DppmWorkbookRichText($Reader, [string]$Namespace) {
    # 读取 <is> 或 <si> 中的正文和富文本片段，忽略 <rPh>（注音）。
    if ($Reader.IsEmptyElement) { return '' }
    $depth = $Reader.Depth
    $text = ''
    $richRun = $false
    while ($Reader.Read() -and $Reader.Depth -gt $depth) {
        if ($Reader.NodeType -ne [System.Xml.XmlNodeType]::Element -or $Reader.NamespaceURI -cne $Namespace) { continue }
        if ($Reader.Depth -eq ($depth + 1)) { $richRun = $Reader.LocalName -ceq 'r' }
        if ($Reader.LocalName -ceq 't' -and ($Reader.Depth -eq ($depth + 1) -or ($richRun -and $Reader.Depth -eq ($depth + 2)))) {
            $text += $Reader.ReadString()
        }
    }
    if ($text.Contains('_x')) {
        $text = [regex]::Replace($text, '_x([0-9a-fA-F]{4})_', { param($m) [string][char][Convert]::ToInt32($m.Groups[1].Value, 16) })
    }
    return $text
}

function Read-DppmWorkbookStrings($Archive, $Layout, $Indexes) {
    $strings = [System.Collections.Generic.Dictionary[int,string]]::new()
    if ($Indexes.Count -eq 0) { return ,$strings }
    $reader = New-DppmWorkbookXmlReader $Archive $Layout.SharedStrings
    try {
        [void]$reader.MoveToContent()
        if (-not $reader.IsStartElement('sst', $Layout.Namespace)) { throw '无法识别工作簿的共享字符串。' }
        $index = 0
        while ($reader.Read()) {
            if ($reader.Depth -ne 1 -or -not $reader.IsStartElement('si', $Layout.Namespace)) { continue }
            if ($Indexes.Contains($index)) {
                $strings.Add($index, (Read-DppmWorkbookRichText $reader $Layout.Namespace))
                if ($strings.Count -eq $Indexes.Count) { break }
            }
            $index++
        }
        if ($strings.Count -ne $Indexes.Count) { throw '「批次记录」引用了不存在的共享字符串。' }
    } finally { $reader.Dispose() }
    return ,$strings
}

function ConvertTo-DppmWorkbookInvariantText($Value) {
    if ($null -eq $Value) { return '' }
    if ($Value -is [double] -or $Value -is [single]) { return $Value.ToString('R', $script:DppmBookInvariant) }
    if ($Value -is [System.IFormattable]) { return $Value.ToString($null, $script:DppmBookInvariant) }
    return [string]$Value
}

function ConvertTo-DppmWorkbookInput($Value, [string]$Column, [int]$RowNumber) {
    $text = ConvertTo-DppmWorkbookInvariantText $Value
    if ([string]::IsNullOrWhiteSpace($text) -and $Column -cne 'H') { return $null }
    $number = [decimal]0
    if (-not [decimal]::TryParse($text, [System.Globalization.NumberStyles]::Float, $script:DppmBookInvariant, [ref]$number)) {
        throw "第 $RowNumber 行的$($script:DppmBookFields[$Column])须为数字。"
    }
    if (($text.Length -gt 28 -or $text.IndexOf('e', [System.StringComparison]::OrdinalIgnoreCase) -ge 0) -and
        $text.Trim() -cmatch '^[+-]?([0-9]*)(?:\.([0-9]*))?(?:[eE]([+-]?[0-9]+))?$') {
        # Decimal.TryParse 会舍入超出有效位的数字，不能让它改变计数或判定门槛。
        $label = $script:DppmBookFields[$Column]
        $fraction = [string]$Matches[2]
        $digits = ($Matches[1] + $fraction).TrimStart('0')
        if ($digits) {
            $significand = $digits.TrimEnd('0')
            $exponent = 0
            if ($Matches[3] -and -not [int]::TryParse($Matches[3], [ref]$exponent)) { throw "第 $RowNumber 行的${label}超出数值精度。" }
            $power = [long]$exponent - $fraction.Length + $digits.Length - $significand.Length
            if ($power -lt -28 -or [math]::Max(0L, $power) + $significand.Length -gt 29 -or
                ($significand.Length -eq 29 -and [string]::CompareOrdinal($significand, '79228162514264337593543950335') -gt 0)) {
                throw "第 $RowNumber 行的${label}超出数值精度。"
            }
        }
    }
    switch -CaseSensitive ($Column) {
        D {
            if ($number -lt 1 -or $number -gt 1000000000000 -or $number -ne [decimal]::Truncate($number)) {
                throw "第 $RowNumber 行的检验总数须为 1 至 10¹² 的整数。"
            }
        }
        E {
            if ($number -lt 0 -or $number -gt 1000000000000 -or $number -ne [decimal]::Truncate($number)) {
                throw "第 $RowNumber 行的不良数须为 0 至 10¹² 的整数。"
            }
        }
        I {
            if ($number -lt 0 -or $number -gt 1000000) { throw "第 $RowNumber 行的目标 DPPM 须在 0 至 1,000,000 之间。" }
        }
        H {
            if ($number -lt 0.000001d -or $number -gt 0.999999d) { throw 'H2 的置信水平须在 0.0001% 至 99.9999% 之间。' }
        }
    }
    return $number
}

function ConvertTo-DppmWorkbookDate([string]$Value, [string]$CellType, [bool]$Date1904, [int]$RowNumber) {
    if ([string]::IsNullOrWhiteSpace($Value)) { return $null }
    $date = [datetime]::MinValue
    if ($CellType -ceq 'n') {
        $serial = 0.0
        if ([double]::TryParse($Value, [System.Globalization.NumberStyles]::Float, $script:DppmBookInvariant, [ref]$serial) -and $serial -ge 0 -and $serial -lt 2958466) {
            $days = [math]::Floor($serial)
            if ($Date1904 -and $days -le 2957003) { return ([datetime]::new(1904, 1, 1)).AddDays($days) }
            if (-not $Date1904 -and $days -gt 0 -and $days -ne 60) {
                # Excel 1900 日期系统误计了不存在的 1900-02-29（序列 60）。
                if ($days -gt 60) { $days-- }
                return ([datetime]::new(1899, 12, 31)).AddDays($days)
            }
        }
    } elseif ([datetime]::TryParseExact($Value.Trim(), 'yyyy-MM-dd', $script:DppmBookInvariant, [System.Globalization.DateTimeStyles]::None, [ref]$date)) {
        return $date
    } elseif ($CellType -ceq 'd') {
        try { return [System.Xml.XmlConvert]::ToDateTimeOffset($Value).Date } catch { }
    }
    throw "第 $RowNumber 行的日期无效，请使用 Excel 日期或 yyyy-MM-dd。"
}

function Read-DppmWorkbookTable($Archive, $Layout, $Indexes, $Strings, $Result) {
    $reader = New-DppmWorkbookXmlReader $Archive $Layout.Sheet
    $ns = $Layout.Namespace
    $scanIndexes = $null -ne $Indexes
    try {
        [void]$reader.MoveToContent()
        if (-not $reader.IsStartElement('worksheet', $ns)) { throw '无法识别「批次记录」工作表。' }
        if (-not $reader.ReadToDescendant('sheetData', $ns)) { throw '「批次记录」缺少单元格数据。' }
        $rowNumber = 0
        $haveHeaders = $false
        $haveConfidence = $false
        $cells = @{}
        while ($reader.Read() -and $reader.Depth -gt 1) {
            if ($reader.Depth -ne 2 -or -not $reader.IsStartElement('row', $ns)) { continue }
            $rowNumber++
            $reference = $reader.GetAttribute('r')
            if ($reference) { $rowNumber = [int]$reference }
            if ($reader.IsEmptyElement -or ($rowNumber -gt 2 -and $rowNumber -lt 6)) { continue }
            $cells.Clear()
            $dateType = ''
            $nextColumn = 0
            while ($reader.Read() -and $reader.Depth -gt 2) {
                if ($reader.Depth -ne 3 -or -not $reader.IsStartElement('c', $ns)) { continue }
                $reference = $reader.GetAttribute('r')
                if ($reference) {
                    if ($reference.Length -ge 2 -and $reference[1] -ge [char]'0' -and $reference[1] -le [char]'9') {
                        $nextColumn = $script:DppmBookColumns.IndexOf($reference[0])
                    } else { $nextColumn = -1 }
                }
                $columnIndex = $nextColumn
                if ($nextColumn -ge 0) { $nextColumn++ }
                if ($reader.IsEmptyElement -or $columnIndex -lt 0 -or $columnIndex -ge 10) { continue }
                $column = [string]$script:DppmBookColumns[$columnIndex]
                if (($rowNumber -eq 1 -and ($column -cne 'A' -or -not $Layout.SingleSheet)) -or
                    ($rowNumber -eq 2 -and $column -cne 'H') -or ($rowNumber -ge 7 -and -not $script:DppmBookInputColumns.Contains($column))) { continue }
                $type = $reader.GetAttribute('t')
                if (-not $type) { $type = 'n' }
                if ($scanIndexes -and $type -cne 's') { continue }
                $value = $null
                while ($reader.Read() -and $reader.Depth -gt 3) {
                    if ($reader.Depth -ne 4) { continue }
                    if ($type -ceq 'inlineStr' -and $reader.IsStartElement('is', $ns)) {
                        $value = Read-DppmWorkbookRichText $reader $ns
                    } elseif ($reader.IsStartElement('v', $ns)) {
                        $value = $reader.ReadString()
                    }
                }
                if ($type -ceq 's' -and $null -ne $value) {
                    $index = 0
                    if (-not [int]::TryParse($value, [ref]$index) -or $index -lt 0) { throw "单元格 $column$rowNumber 的共享字符串索引无效。" }
                    if ($scanIndexes) { [void]$Indexes.Add($index); continue }
                    if ($null -eq $Strings -or -not $Strings.TryGetValue($index, [ref]$value)) { throw "单元格 $column$rowNumber 引用了不存在的共享字符串。" }
                }
                if ($null -ne $value) {
                    $cells[$column] = $value
                    if ($column -ceq 'A') { $dateType = $type }
                }
            }
            if ($scanIndexes) { continue }
            if ($rowNumber -eq 1) { $Result.IsOwned = $Layout.SingleSheet -and $cells.A -ceq $script:DppmBookMarker; continue }
            if ($rowNumber -eq 2) {
                $Result.Confidence = ConvertTo-DppmWorkbookInput $cells.H 'H' $rowNumber
                $haveConfidence = $true
                continue
            }
            if ($rowNumber -eq 6) {
                for ($i = 0; $i -lt $script:DppmBookHeaders.Count; $i++) {
                    $column = [string][char](65 + $i)
                    if ($cells[$column] -cne $script:DppmBookHeaders[$i]) { throw "「批次记录」的 $($column)6 表头应为「$($script:DppmBookHeaders[$i])」。" }
                }
                $haveHeaders = $true
                continue
            }
            if (-not $haveHeaders) { throw '「批次记录」缺少第 6 行的表头。' }
            # 不把旧公式、格式、汇总或空白行当成批次。
            if ($cells.A -cmatch '^\s*(?:合计(?:\s*[/／]\s*整体)?|整体)\s*$') { continue }
            $hasInput = $false
            foreach ($value in $cells.Values) {
                if (-not [string]::IsNullOrWhiteSpace($value)) { $hasInput = $true; break }
            }
            if (-not $hasInput) { continue }
            $date = ConvertTo-DppmWorkbookDate $cells.A $dateType $Layout.Date1904 $rowNumber
            $total = ConvertTo-DppmWorkbookInput $cells.D 'D' $rowNumber
            $defective = ConvertTo-DppmWorkbookInput $cells.E 'E' $rowNumber
            $target = ConvertTo-DppmWorkbookInput $cells.I 'I' $rowNumber
            if ($null -ne $total -and $null -ne $defective -and $defective -gt $total) { throw "第 $rowNumber 行的不良数不能大于检验总数。" }
            $Result.Rows.Add([pscustomobject]@{
                Date = if ($null -ne $date) { $date.ToString('yyyy-MM-dd', $script:DppmBookInvariant) } else { '' }
                Lot = [string]$cells.B
                Product = [string]$cells.C
                Total = if ($null -ne $total) { $total.ToString('0', $script:DppmBookInvariant) } else { '' }
                Defective = if ($null -ne $defective) { $defective.ToString('0', $script:DppmBookInvariant) } else { '' }
                Target = if ($null -ne $target) { $target.ToString('0.############################', $script:DppmBookInvariant) } else { '' }
                Rate = $null; Dppm = $null; UpperOne = $null; PointVerdict = $null
            })
        }
        if (-not $scanIndexes) {
            if (-not $haveHeaders) { throw '「批次记录」缺少第 6 行的表头。' }
            if (-not $haveConfidence) { throw '「批次记录」缺少 H2 的置信水平。' }
        }
    } finally { $reader.Dispose() }
}

function Read-DppmWorkbook {
    param([Parameter(Mandatory)][string]$Path)

    $fullPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    # 允许读取已在 Excel 打开且允许共享读的文件，不影响原子替换的占用检查。
    $stream = [System.IO.FileStream]::new($fullPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
    try {
        $archive = [System.IO.Compression.ZipArchive]::new($stream, [System.IO.Compression.ZipArchiveMode]::Read, $true)
        try {
            $layout = Get-DppmWorkbookLayout $archive
            $strings = $null
            if ($layout.SharedStrings) {
                # 只收集这张表实际需要的索引；不保存临时行集合或整个共享字符串表。
                $indexes = [System.Collections.Generic.HashSet[int]]::new()
                Read-DppmWorkbookTable $archive $layout $indexes $null $null
                $strings = Read-DppmWorkbookStrings $archive $layout $indexes
            }
            $result = [pscustomobject]@{
                Confidence = 0d
                Rows = [System.Collections.ObjectModel.ObservableCollection[object]]::new()
                IsOwned = $false
            }
            Read-DppmWorkbookTable $archive $layout $null $strings $result
            return $result
        } finally { $archive.Dispose() }
    } finally { $stream.Dispose() }
}

function New-DppmWorkbookXmlWriter($Archive, [string]$Part) {
    $entry = $Archive.CreateEntry($Part, [System.IO.Compression.CompressionLevel]::Optimal)
    $settings = [System.Xml.XmlWriterSettings]::new()
    $settings.CloseOutput = $true
    $settings.Encoding = [System.Text.UTF8Encoding]::new($false)
    $settings.NewLineHandling = [System.Xml.NewLineHandling]::Entitize
    $stream = $entry.Open()
    try { return [System.Xml.XmlWriter]::Create($stream, $settings) }
    catch { $stream.Dispose(); throw }
}

function Write-DppmWorkbookPart($Archive, [string]$Part, [string]$Markup) {
    $writer = New-DppmWorkbookXmlWriter $Archive $Part
    try { $writer.WriteStartDocument(); $writer.WriteRaw($Markup) }
    finally { $writer.Dispose() }
}

function Write-DppmWorkbookCell($Writer, [string]$Reference, $Value, [switch]$Text, [string]$Style) {
    if ($null -eq $Value -or ($Value -is [string] -and $Value.Length -eq 0)) { return }
    $Writer.WriteStartElement('c')
    $Writer.WriteAttributeString('r', $Reference)
    if ($Style) { $Writer.WriteAttributeString('s', $Style) }
    if ($Text) {
        $textValue = [string]$Value
        if ($textValue.Contains('_x')) { $textValue = [regex]::Replace($textValue, '_(?=x[0-9a-fA-F]{4}_)', '_x005F_') }
        $Writer.WriteAttributeString('t', 'inlineStr')
        $Writer.WriteStartElement('is')
        $Writer.WriteStartElement('t')
        $Writer.WriteAttributeString('xml', 'space', 'http://www.w3.org/XML/1998/namespace', 'preserve')
        $Writer.WriteString($textValue)
        $Writer.WriteEndElement()
        $Writer.WriteEndElement()
    } else {
        $number = ConvertTo-DppmWorkbookInvariantText $Value
        $parsed = 0.0
        if (-not [double]::TryParse($number, [System.Globalization.NumberStyles]::Float, $script:DppmBookInvariant, [ref]$parsed) -or
            [double]::IsNaN($parsed) -or [double]::IsInfinity($parsed)) { throw "单元格 $Reference 的数值无效。" }
        $Writer.WriteElementString('v', $number.Trim())
    }
    $Writer.WriteEndElement()
}

function Start-DppmWorkbookRow($Writer, [int]$Number) {
    $Writer.WriteStartElement('row')
    $Writer.WriteAttributeString('r', $Number.ToString($script:DppmBookInvariant))
}

function Write-DppmWorkbookSheet($Archive, [decimal]$Confidence, [System.Collections.IEnumerable]$Rows, $Summary) {
    $writer = New-DppmWorkbookXmlWriter $Archive 'xl/worksheets/sheet1.xml'
    try {
        $writer.WriteStartDocument()
        $writer.WriteStartElement('worksheet', $script:DppmBookSpreadsheetNs)
        $writer.WriteRaw('<cols><col min="1" max="3" width="19" customWidth="1"/><col min="4" max="9" width="17" customWidth="1"/><col min="10" max="10" width="25" customWidth="1"/></cols>')
        $writer.WriteStartElement('sheetData')
        Start-DppmWorkbookRow $writer 1
        $writer.WriteAttributeString('hidden', '1')
        Write-DppmWorkbookCell $writer 'A1' $script:DppmBookMarker -Text
        $writer.WriteEndElement()
        Start-DppmWorkbookRow $writer 2
        Write-DppmWorkbookCell $writer 'G2' '置信水平' -Text
        Write-DppmWorkbookCell $writer 'H2' $Confidence -Style '2'
        $writer.WriteEndElement()
        Start-DppmWorkbookRow $writer 6
        for ($i = 0; $i -lt $script:DppmBookHeaders.Count; $i++) {
            Write-DppmWorkbookCell $writer (([string][char](65 + $i)) + '6') $script:DppmBookHeaders[$i] -Text
        }
        $writer.WriteEndElement()
        $rowNumber = 7
        foreach ($row in $Rows) {
            if ($rowNumber -gt 1048576) { throw '批次记录超过 Excel 的最大行数。' }
            $date = ConvertTo-DppmWorkbookDate $row.Date '' $false $rowNumber
            $total = ConvertTo-DppmWorkbookInput $row.Total 'D' $rowNumber
            $defective = ConvertTo-DppmWorkbookInput $row.Defective 'E' $rowNumber
            $target = ConvertTo-DppmWorkbookInput $row.Target 'I' $rowNumber
            if ($null -ne $total -and $null -ne $defective -and $defective -gt $total) { throw "第 $rowNumber 行的不良数不能大于检验总数。" }
            Start-DppmWorkbookRow $writer $rowNumber
            if ($null -ne $date) {
                if ($date.Year -lt 1900) { throw "第 $rowNumber 行的 Excel 日期不能早于 1900-01-01。" }
                $serial = ($date - [datetime]::new(1899, 12, 31)).Days
                if ($serial -ge 60) { $serial++ }
                Write-DppmWorkbookCell $writer "A$rowNumber" $serial -Style '1'
            }
            Write-DppmWorkbookCell $writer "B$rowNumber" $row.Lot -Text
            Write-DppmWorkbookCell $writer "C$rowNumber" $row.Product -Text
            Write-DppmWorkbookCell $writer "D$rowNumber" $total
            Write-DppmWorkbookCell $writer "E$rowNumber" $defective
            Write-DppmWorkbookCell $writer "F$rowNumber" $row.Rate -Style '2'
            Write-DppmWorkbookCell $writer "G$rowNumber" $row.Dppm
            Write-DppmWorkbookCell $writer "H$rowNumber" $row.UpperOne
            Write-DppmWorkbookCell $writer "I$rowNumber" $target
            Write-DppmWorkbookCell $writer "J$rowNumber" $row.PointVerdict -Text
            $writer.WriteEndElement()
            $rowNumber++
        }
        if ($null -ne $Summary) {
            if ($rowNumber -gt 1048576) { throw '没有可用于累计汇总的 Excel 工作表行。' }
            Start-DppmWorkbookRow $writer $rowNumber
            Write-DppmWorkbookCell $writer "A$rowNumber" '合计 / 整体' -Text
            Write-DppmWorkbookCell $writer "D$rowNumber" $Summary.Total
            Write-DppmWorkbookCell $writer "E$rowNumber" $Summary.Defective
            Write-DppmWorkbookCell $writer "G$rowNumber" $Summary.Dppm
            Write-DppmWorkbookCell $writer "H$rowNumber" $Summary.UpperOne
            Write-DppmWorkbookCell $writer "I$rowNumber" '批次达标率' -Text
            Write-DppmWorkbookCell $writer "J$rowNumber" $Summary.PassRate -Style '2'
            $writer.WriteEndElement()
        }
        $writer.WriteEndElement()
        $writer.WriteEndElement()
        $writer.WriteEndDocument()
    } finally { $writer.Dispose() }
}

function Write-DppmWorkbook {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)]$Confidence,
        [Parameter(Mandatory)][AllowEmptyCollection()][System.Collections.IEnumerable]$Rows,
        $Summary,
        [switch]$Replace
    )

    $confidenceValue = ConvertTo-DppmWorkbookInput $Confidence 'H' 2
    $fullPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    $temp = [System.IO.Path]::Combine([System.IO.Path]::GetDirectoryName($fullPath), '.dppm-' + [guid]::NewGuid().ToString('N') + '.tmp')
    if (-not $Replace -and [System.IO.File]::Exists($fullPath)) { throw '该文件已存在，请选择新的保存文件名。' }
    try {
        $stream = [System.IO.FileStream]::new($temp, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        try {
            $archive = [System.IO.Compression.ZipArchive]::new($stream, [System.IO.Compression.ZipArchiveMode]::Create, $true)
            try {
                Write-DppmWorkbookPart $archive '[Content_Types].xml' '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>'
                Write-DppmWorkbookPart $archive '_rels/.rels' ('<Relationships xmlns="{0}"><Relationship Id="rId1" Type="{1}/officeDocument" Target="xl/workbook.xml"/></Relationships>' -f $script:DppmBookPackageRelsNs, $script:DppmBookOfficeRelsNs)
                Write-DppmWorkbookPart $archive 'xl/workbook.xml' ('<workbook xmlns="{0}" xmlns:r="{1}"><sheets><sheet name="{2}" sheetId="1" r:id="rId1"/></sheets></workbook>' -f $script:DppmBookSpreadsheetNs, $script:DppmBookOfficeRelsNs, $script:DppmBookSheetName)
                Write-DppmWorkbookPart $archive 'xl/_rels/workbook.xml.rels' ('<Relationships xmlns="{0}"><Relationship Id="rId1" Type="{1}/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="{1}/styles" Target="styles.xml"/></Relationships>' -f $script:DppmBookPackageRelsNs, $script:DppmBookOfficeRelsNs)
                Write-DppmWorkbookPart $archive 'xl/styles.xml' ('<styleSheet xmlns="{0}"><numFmts count="1"><numFmt numFmtId="164" formatCode="yyyy-mm-dd"/></numFmts><fonts count="1"><font><sz val="11"/><name val="Calibri"/></font></fonts><fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills><borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="3"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/><xf numFmtId="10" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>' -f $script:DppmBookSpreadsheetNs)
                Write-DppmWorkbookSheet $archive $confidenceValue $Rows $Summary
            } finally { $archive.Dispose() }
            $stream.Flush($true)
        } finally { $stream.Dispose() }
        if ($Replace) { [System.IO.File]::Replace($temp, $fullPath, [NullString]::Value) }
        else { [System.IO.File]::Move($temp, $fullPath) }
    } finally {
        if ([System.IO.File]::Exists($temp)) { [System.IO.File]::Delete($temp) }
    }
}
