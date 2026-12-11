# dppm-workbook-test.ps1：使用合成工作簿验证批次记录，不启动 Excel。
# 可加 -MeasureRows 10000，在独立进程分别记录保存和加载的内存峰值。
param(
    [string]$Repo = '',
    [ValidateRange(0, 1048570)][int]$MeasureRows = 0,
    [ValidateSet('', 'Save', 'Load')][string]$Probe = '',
    [string]$ProbePath = ''
)

$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot) }
. (Join-Path $Repo 'app\DppmWorkbook.ps1')

if ($Probe) {
    $probeRows = $null
    if ($Probe -eq 'Save') {
        $probeRows = [System.Collections.ObjectModel.ObservableCollection[object]]::new()
        for ($i = 0; $i -lt $MeasureRows; $i++) {
            $probeRows.Add([pscustomobject]@{
                Date = '2025-07-06'; Lot = $i.ToString('D6'); Product = '合成料号'
                Total = '1200'; Defective = '2'; Target = '1500'; Rate = 0.00166666666666667
                Dppm = 1666.66666666667; UpperOne = 5246.49; PointVerdict = '未达标'
            })
        }
    }
    $managedBefore = [GC]::GetTotalMemory($true)
    $proc = [System.Diagnostics.Process]::GetCurrentProcess()
    $workingBefore = $proc.WorkingSet64
    $peakBefore = $proc.PeakWorkingSet64
    $elapsed = [System.Diagnostics.Stopwatch]::StartNew()
    if ($Probe -eq 'Save') { Write-DppmWorkbook $ProbePath 0.95 $probeRows }
    else {
        $loaded = Read-DppmWorkbook $ProbePath
        if ($loaded.Rows.Count -ne $MeasureRows) { throw "峰值测试加载了 $($loaded.Rows.Count) 行，应为 $MeasureRows 行。" }
    }
    $elapsed.Stop()
    $proc.Refresh()
    $peakAfter = $proc.PeakWorkingSet64
    $managedAfter = [GC]::GetTotalMemory($true)
    $proc.Refresh()
    '{0} rows={1} workingBeforeMiB={2:F1} peakBeforeMiB={3:F1} peakAfterMiB={4:F1} postGcWorkingMiB={5:F1} managedBeforeMiB={6:F1} postGcManagedMiB={7:F1} elapsedMs={8}' -f `
        $Probe, $MeasureRows, ($workingBefore / 1MB), ($peakBefore / 1MB), ($peakAfter / 1MB), ($proc.WorkingSet64 / 1MB), `
        ($managedBefore / 1MB), ($managedAfter / 1MB), $elapsed.ElapsedMilliseconds
    exit 0
}

$script:Pass = 0
$script:Failures = [System.Collections.Generic.List[string]]::new()

function Assert-True($Actual, [string]$Name) {
    if ($Actual) { $script:Pass++ } else { $script:Failures.Add("${Name}：期望为真") }
}
function Assert-Eq($Expected, $Actual, [string]$Name) {
    if ("$Expected" -ceq "$Actual") { $script:Pass++ }
    else { $script:Failures.Add("${Name}：期望 [$Expected]，实际 [$Actual]") }
}
function Assert-Throws([scriptblock]$Action, [string]$Message, [string]$Name) {
    try { & $Action; $script:Failures.Add("${Name}：应抛出错误") }
    catch {
        if (-not $Message -or $_.Exception.Message -like $Message) { $script:Pass++ }
        else { $script:Failures.Add("${Name}：错误消息不符 [$($_.Exception.Message)]") }
    }
}

function New-SyntheticWorkbook([string]$Path, [switch]$SingleSheet, [switch]$BadHeader, [switch]$BadInput, [switch]$MissingConfidence) {
    $ns = 'http://schemas.openxmlformats.org/spreadsheetml/2006/main'
    $relsNs = 'http://schemas.openxmlformats.org/package/2006/relationships'
    $officeNs = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'
    $headers = @('日期', '批次号', '产品 / 料号', '检验总数', '不良数', '不良率', 'DPPM 点估计', 'DPPM 上限', '目标DPPM', '判定')
    if ($BadHeader) { $headers[3] = '检验数量' }
    $headerCells = for ($i = 0; $i -lt $headers.Count; $i++) { '<c r="{0}6" t="s"><v>{1}</v></c>' -f [char](65 + $i), $i }
    $shared = ($headers | ForEach-Object { '<si><t>{0}</t></si>' -f $_ }) -join ''
    $shared += '<si><t>PersonalWorkbench:DppmBatchWorkbook:1</t></si><si><t>0007</t></si><si><t>其他页未使用</t></si><si><r><t>料</t></r><r><t>号&lt;&amp;</t></r><rPh sb="0" eb="1"><t>注音</t></rPh></si><si><t>合计 / 整体</t></si><si><t>2025-07-06</t></si>'
    $otherSheet = if (-not $SingleSheet) { '<sheet name="DPPM计算器" sheetId="1" r:id="unused"/>' } else { '' }
    $serial = if ($SingleSheet) { 1 } else { 61 }
    $base1904 = if ($SingleSheet) { '<workbookPr date1904="1"/>' } else { '' }
    $badTotal = if ($BadInput) { '10.5' } else { '1.2E3' }
    $confidence = if (-not $MissingConfidence) { '<row r="2"><c r="H2"><v>0.95</v></c></row>' } else { '' }
    $parts = @{
        '[Content_Types].xml' = '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/custom/book/main.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/custom/tables/batches.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/custom/unused/other.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/custom/shared text.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml"/></Types>'
        '_rels/.rels' = "<Relationships xmlns=`"$relsNs`"><Relationship Id=`"book`" Type=`"$officeNs/officeDocument`" Target=`"/custom/book/main.xml`"/></Relationships>"
        'custom/book/main.xml' = "<workbook xmlns=`"$ns`" xmlns:r=`"$officeNs`">$base1904<sheets>$otherSheet<sheet name=`"批次记录`" sheetId=`"2`" r:id=`"wanted`"/></sheets></workbook>"
        'custom/book/_rels/main.xml.rels' = "<Relationships xmlns=`"$relsNs`"><Relationship Id=`"unused`" Type=`"$officeNs/worksheet`" Target=`"/custom/unused/other.xml`"/><Relationship Id=`"wanted`" Type=`"$officeNs/worksheet`" Target=`"../tables/batches.xml`"/><Relationship Id=`"text`" Type=`"$officeNs/sharedStrings`" Target=`"../shared%20text.xml`"/></Relationships>"
        'custom/shared%20text.xml' = "<sst xmlns=`"$ns`">$shared</sst>"
        'custom/unused/other.xml' = "<worksheet xmlns=`"$ns`"><sheetData><row r=`"1`"><c r=`"A1`" t=`"s`"><v>12</v></c></row></sheetData></worksheet>"
        'custom/tables/batches.xml' = @"
<worksheet xmlns="$ns"><sheetData>
<row r="1" hidden="1"><c r="A1" t="s"><v>10</v></c></row>
$confidence
<row r="6">$headerCells</row>
<row r="7"><c r="A7"><v>$serial</v></c><c r="B7" t="s"><v>11</v></c><c r="C7" t="s"><v>13</v></c><c r="D7"><v>$badTotal</v></c><c r="E7"><v>0</v></c><c r="F7" t="e"><f>E7/D7</f><v>#REF!</v></c><c r="I7"><v>1.25E+2</v></c></row>
<row r="8"/>
<row r="9"><c r="B9" t="inlineStr"><is><t xml:space="preserve"> </t></is></c><c r="G9"><f>1+2</f><v>3</v></c></row>
<row r="10"><c r="A10" t="s"><v>14</v></c><c r="D10"><v>1000</v></c><c r="I10" t="inlineStr"><is><t>批次达标率</t></is></c></row>
<row r="11"><c r="A11" t="s"><v>15</v></c><c r="B11" t="inlineStr"><is><r><t>00</t></r><r><t>08</t></r></is></c><c r="D11"><v>123</v></c><c r="E11"><v>1</v></c></row>
<row r="12"><c r="A12" t="d"><v>2025-07-02T22:30:00Z</v></c><c r="B12" t="inlineStr"><is><t>ISO</t></is></c></row>
<row r="13"><c r="E13"><v>0</v></c></row>
</sheetData></worksheet>
"@
    }
    $stream = [System.IO.FileStream]::new($Path, [System.IO.FileMode]::CreateNew)
    try {
        $zip = [System.IO.Compression.ZipArchive]::new($stream, [System.IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($name in $parts.Keys) {
                $entry = $zip.CreateEntry($name)
                $writer = [System.IO.StreamWriter]::new($entry.Open(), [System.Text.UTF8Encoding]::new($false))
                try { $writer.Write($parts[$name]) } finally { $writer.Dispose() }
            }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
}

function Get-SyntheticPart([string]$Path, [string]$Part) {
    # 仅检查测试中的小文件；不用于读取实际批次记录。
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        $zip = [System.IO.Compression.ZipArchive]::new($stream, [System.IO.Compression.ZipArchiveMode]::Read, $true)
        try {
            $reader = [System.IO.StreamReader]::new($zip.GetEntry($Part).Open())
            try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
}

$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ('wb-dppm-' + [guid]::NewGuid().ToString('N'))
[void][System.IO.Directory]::CreateDirectory($tmp)
try {
    $original = Join-Path $tmp '批次 原模板.xlsx'
    New-SyntheticWorkbook $original
    $originalHash = (Get-FileHash -LiteralPath $original).Hash
    # 模拟 Excel 已按读写模式打开，但仍允许其他程序读取。
    $openForEditing = [System.IO.File]::Open($original, 'Open', 'ReadWrite', 'Read')
    try { $imported = @(Read-DppmWorkbook $original) }
    finally { $openForEditing.Dispose() }
    Assert-Eq 1 $imported.Count '打开允许共享读的文件，API 只返回一个对象'
    $batch = $imported[0]
    Assert-True (-not $batch.IsOwned) '即使有自有标记，多表仍仅导入'
    Assert-True ($batch.Rows -is [System.Collections.ObjectModel.ObservableCollection[object]]) '返回可直接绑定的行集合'
    Assert-Eq 0.95 $batch.Confidence '按 H2 读取置信水平比例'
    Assert-Eq 4 $batch.Rows.Count '跳过空行、旧公式和汇总；仅含 0 的行仍保留'
    Assert-Eq '1900-03-01' $batch.Rows[0].Date '1900 日期系统跳过虚构的闰日'
    Assert-Eq '0007' $batch.Rows[0].Lot '共享字符串保留前导零'
    Assert-Eq '料号<&' $batch.Rows[0].Product '拼接富文本、解码 XML，且不包含注音'
    Assert-Eq '1200' $batch.Rows[0].Total '读取 Excel 指数数值'
    Assert-Eq '0' $batch.Rows[0].Defective '保留 0 不良'
    Assert-Eq '125' $batch.Rows[0].Target '目标按不变区域格式导入'
    Assert-True ($null -eq $batch.Rows[0].Rate -and $null -eq $batch.Rows[0].Dppm -and $null -eq $batch.Rows[0].UpperOne -and $null -eq $batch.Rows[0].PointVerdict) '不读取旧计算值或错误'
    Assert-Eq '2025-07-06' $batch.Rows[1].Date '日期共享字符串'
    Assert-Eq '0008' $batch.Rows[1].Lot '内联富文本保留前导零'
    Assert-Eq '' $batch.Rows[1].Target '空目标不变为 0'
    Assert-Eq '2025-07-02' $batch.Rows[2].Date 'OOXML ISO 日期'
    Assert-Eq '' $batch.Rows[3].Date '未录日期保持空白'
    Assert-Eq '0' $batch.Rows[3].Defective '仅含 0 的行不判为空'

    $resaved = Join-Path $tmp 'Excel 另存.xlsx'
    New-SyntheticWorkbook $resaved -SingleSheet
    $external = Read-DppmWorkbook $resaved
    Assert-True $external.IsOwned 'Excel 改存为共享字符串后，自有标记仍有效'
    Assert-Eq '1904-01-02' $external.Rows[0].Date '1904 日期系统'

    $path = Join-Path $tmp '自定义 批次记录.xlsx'
    $rows = [System.Collections.ObjectModel.ObservableCollection[object]]::new()
    $counts = @(2, 2, 2, 2, 2, 2, 2, 2, 3, 10, 10, 11)
    for ($i = 0; $i -lt $counts.Count; $i++) {
        $total = if ($i -eq 11) { 8000 } else { 10000 }
        $rows.Add([pscustomobject]@{
            Date = '2025-07-06'; Lot = ($i + 7).ToString('D4'); Product = '  料号 <&> _x0041_  '
            Total = $total; Defective = $counts[$i]; Target = '500.25'; Rate = $counts[$i] / $total
            Dppm = 1000000 * $counts[$i] / $total; UpperOne = $null; PointVerdict = if ($i -lt 9) { '达标' } else { '未达标' }
        })
    }
    $summary = @{ Total = 118000; Defective = 50; Dppm = 423.728814; UpperOne = 536.331136; PassRate = 0.75 }
    $thread = [System.Threading.Thread]::CurrentThread
    $culture = $thread.CurrentCulture
    try {
        $thread.CurrentCulture = [System.Globalization.CultureInfo]::GetCultureInfo('de-DE')
        $writeOutput = @(Write-DppmWorkbook -Path $path -Confidence 0.95 -Rows $rows -Summary $summary)
        $roundtrip = Read-DppmWorkbook $path
    } finally { $thread.CurrentCulture = $culture }
    Assert-Eq 0 $writeOutput.Count '写入不输出中间对象'
    Assert-True $roundtrip.IsOwned '新文件是单表专用工作簿'
    Assert-Eq 12 $roundtrip.Rows.Count '重读器跳过导出汇总'
    Assert-Eq 118000 (($roundtrip.Rows | Measure-Object -Property Total -Sum).Sum) '合成 12 批累计件数'
    Assert-Eq 50 (($roundtrip.Rows | Measure-Object -Property Defective -Sum).Sum) '合成 12 批累计不良数'
    Assert-Eq '0007' $roundtrip.Rows[0].Lot '写出的前导零可往返'
    Assert-Eq $rows[0].Product $roundtrip.Rows[0].Product '文本保留 XML 特殊字符、OOXML 转义序列和空格'
    Assert-Eq '500.25' $roundtrip.Rows[0].Target '写入不受小数使用逗号的区域设置影响'
    $sheet = Get-SyntheticPart $path 'xl/worksheets/sheet1.xml'
    Assert-True ($sheet -match '<c r="A7" s="1"><v>\d+</v></c>') '日期写为带日期样式的数字'
    Assert-True ($sheet -match '<c r="B7" t="inlineStr">') '批次号写为文本'
    Assert-True ($sheet -match '<c r="F7" s="2"><v>0.0002</v></c>') '不良率写为百分比样式的比例'
    Assert-True ($sheet -match '<c r="J7" t="inlineStr"><is><t xml:space="preserve">达标</t>') '判定写为文本'
    Assert-True ($sheet -notmatch '<f[\s>]') '输出不含 Excel 公式'
    Assert-True ($sheet -match '<c r="D19"><v>118000</v></c><c r="E19"><v>50</v></c>') '汇总写出累计件数和不良数'
    Assert-True ($sheet -match '<c r="G19"><v>423\.728814</v></c><c r="H19"><v>536\.331136</v></c>') '汇总写出整体 DPPM 和单侧上限'
    Assert-True ($sheet -match '<c r="J19" s="2"><v>0\.75</v></c>') '汇总写出百分比样式的批次达标率'

    Assert-Throws { Write-DppmWorkbook $original .95 $rows } '*已存在*' '不覆盖原模板'
    Assert-Eq $originalHash (Get-FileHash -LiteralPath $original).Hash '读取及另存后模板字节未变'
    $prior = (Get-FileHash -LiteralPath $path).Hash
    $rows[0].Defective = '0'
    $rows[0].Rate = 0
    $rows[0].Dppm = 0
    $lock = [System.IO.File]::Open($path, 'Open', 'Read', 'None')
    try { Assert-Throws { Write-DppmWorkbook $path .9 $rows -Replace } '' '文件被占用时拒绝替换' }
    finally { $lock.Dispose() }
    Assert-Eq $prior (Get-FileHash -LiteralPath $path).Hash '占用导致写失败后旧文件不变'
    $rows[-1].Date = '2025-02-29'
    Assert-Throws { Write-DppmWorkbook $path .9 $rows -Replace } '*日期无效*' '写到最后一行才失败时也不替换'
    Assert-Eq $prior (Get-FileHash -LiteralPath $path).Hash '中途写失败后旧文件不变'
    $rows[-1].Date = '2025-07-06'
    $rows[-1].Target = '1E-29'
    Assert-Throws { Write-DppmWorkbook $path .9 $rows -Replace } '*目标 DPPM超出数值精度*' '拒绝无声舍入判定门槛'
    $rows[-1].Target = '500.25'
    Write-DppmWorkbook $path .90 $rows -Replace
    $updated = Read-DppmWorkbook $path
    Assert-True $updated.IsOwned '更新后仍是专用文件'
    Assert-Eq 0.9 $updated.Confidence '替换后置信水平更新'
    Assert-Eq '0' $updated.Rows[0].Defective '替换后不良数可更新成 0'
    $sheet = Get-SyntheticPart $path 'xl/worksheets/sheet1.xml'
    Assert-True ($sheet -match '<c r="E7"><v>0</v></c>') '0 不良写为数字而非空白'

    $empty = Join-Path $tmp '空批次.xlsx'
    Assert-Throws { Write-DppmWorkbook $empty .95 @() -Replace } '' '替换不隐式新建'
    Assert-True (-not [System.IO.File]::Exists($empty)) '失败的替换未创建目标'
    Write-DppmWorkbook $empty .95 @()
    Assert-Eq 0 (Read-DppmWorkbook $empty).Rows.Count '往返空集合'
    Assert-Eq 0 ([System.IO.Directory]::GetFiles($tmp, '.dppm-*.tmp').Length) '成功和失败均清理临时文件'

    $invalid = Join-Path $tmp '错误表头.xlsx'
    New-SyntheticWorkbook $invalid -BadHeader
    Assert-Throws { Read-DppmWorkbook $invalid } '*D6 表头*' '校验精确的模板表头'
    $invalid = Join-Path $tmp '错误数字.xlsx'
    New-SyntheticWorkbook $invalid -BadInput
    Assert-Throws { Read-DppmWorkbook $invalid } '*第 7 行的检验总数*' '拒绝非法的已填写数值'
    $invalid = Join-Path $tmp '没有置信水平.xlsx'
    New-SyntheticWorkbook $invalid -MissingConfidence
    Assert-Throws { Read-DppmWorkbook $invalid } '*缺少 H2*' '不悄悄接受未填写的置信水平'

    if ($MeasureRows -gt 0) {
        $probePath = Join-Path $tmp '峰值测试.xlsx'
        $exe = Join-Path $PSHOME 'powershell.exe'
        foreach ($operation in @('Save', 'Load')) {
            & $exe -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -Repo $Repo -MeasureRows $MeasureRows -Probe $operation -ProbePath $probePath
            if ($LASTEXITCODE -ne 0) { throw "${operation}峰值测试失败。" }
        }
    }
} finally { [System.IO.Directory]::Delete($tmp, $true) }

'PASS={0} FAILED={1}' -f $script:Pass, $script:Failures.Count
foreach ($failure in $script:Failures) { "  - $failure" }
if ($script:Failures.Count -gt 0) { exit 1 }
exit 0
