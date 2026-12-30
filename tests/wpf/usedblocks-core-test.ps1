# usedblocks-core-test.ps1：验证 C# Workbench.UsedBlocks.dll 的规则解析、OOXML 读写保留、来源标色、数据扫描与导出防护。
# 离线运行，无需 Python / Excel；仅使用系统临时目录，不触碰真实工作台数据。
param(
    [string]$Repo = '',
    [switch]$Rebuild,
    [switch]$Stress
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }
$Repo = [IO.Path]::GetFullPath($Repo)
$dllPath = Join-Path $Repo 'app\lib\Workbench.UsedBlocks.dll'
$buildScript = Join-Path $Repo 'tools\build-usedblocks-dll.ps1'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

if ($Rebuild -or -not [IO.File]::Exists($dllPath)) {
    & $buildScript -Repo $Repo | Out-Host
}

Add-Type -AssemblyName System.Numerics
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -Path $dllPath

$engine = [Workbench.UsedBlocks.UsedBlockEngine]
$script:NsMain = 'http://schemas.openxmlformats.org/spreadsheetml/2006/main'
$script:NsRel = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'
$script:NsPkgRel = 'http://schemas.openxmlformats.org/package/2006/relationships'

$run = Join-Path $env:TEMP ('wb-usedblocks-core-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($run)
$script:Pass = 0
$script:Fail = 0
$script:Failures = New-Object System.Collections.Generic.List[string]

function Assert-True([bool]$Condition, [string]$Name, [string]$Detail = '') {
    if ($Condition) { $script:Pass++ }
    else {
        $script:Fail++
        $msg = $Name + $(if ($Detail) { " :: $Detail" } else { '' })
        $script:Failures.Add($msg)
        Write-Host ("FAIL " + $msg)
    }
}

function Write-Utf8NoBom([string]$Path, [string]$Content) {
    $parent = Split-Path -Parent $Path
    if (-not [IO.Directory]::Exists($parent)) { [void][IO.Directory]::CreateDirectory($parent) }
    [IO.File]::WriteAllText($Path, $Content, (New-Object Text.UTF8Encoding($false)))
}

function Write-Bytes([string]$Path, [byte[]]$Bytes) {
    $parent = Split-Path -Parent $Path
    if (-not [IO.Directory]::Exists($parent)) { [void][IO.Directory]::CreateDirectory($parent) }
    [IO.File]::WriteAllBytes($Path, $Bytes)
}

function Get-InnerException($ErrorRecord) {
    $ex = $(if ($ErrorRecord -is [System.Management.Automation.ErrorRecord]) { $ErrorRecord.Exception } else { $ErrorRecord })
    $cur = $ex
    while ($cur) { if ($cur -is [Workbench.UsedBlocks.UsedBlockValidationException]) { return $cur }; $cur = $cur.InnerException }
    while ($ex -and $ex.InnerException -and ($ex -is [System.Reflection.TargetInvocationException] -or $ex -is [System.Management.Automation.MethodInvocationException] -or $ex -is [System.AggregateException])) { $ex = $ex.InnerException }
    return $ex
}

function Assert-ValidationError([scriptblock]$Action, [string]$Name, [string]$ExpectedPattern = '') {
    $threw = $false
    $msg = ''
    try { & $Action | Out-Null } catch {
        $ex = Get-InnerException $_
        $msg = $(if ($ex) { $ex.Message } else { $_.Exception.Message })
        $threw = ($ex -is [Workbench.UsedBlocks.UsedBlockValidationException])
    }
    $matchOk = $(if (-not $ExpectedPattern) { $true } elseif ($msg) { $msg -match $ExpectedPattern } else { $false })
    Assert-True ($threw -and $matchOk) $Name $(if (-not $threw) { "未抛 ValidationException；消息：$msg" } else { "消息=$msg" })
}

function New-UblFixtureParts {
    $p = [ordered]@{}
    $p['[Content_Types].xml'] = '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/xml"/><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/worksheets/sheet2.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/></Types>'
    $p['_rels/.rels'] = "<Relationships xmlns=`"$script:NsPkgRel`"><Relationship Id=`"rId1`" Type=`"$script:NsRel/officeDocument`" Target=`"xl/workbook.xml`"/></Relationships>"
    $p['xl/workbook.xml'] = "<workbook xmlns=`"$script:NsMain`" xmlns:r=`"$script:NsRel`"><sheets><sheet name=`"CE0`" sheetId=`"1`" r:id=`"rId1`"/><sheet name=`"CE1`" sheetId=`"2`" r:id=`"rId2`"/></sheets></workbook>"
    $p['xl/_rels/workbook.xml.rels'] = "<Relationships xmlns=`"$script:NsPkgRel`"><Relationship Id=`"rId1`" Type=`"$script:NsRel/worksheet`" Target=`"worksheets/sheet1.xml`"/><Relationship Id=`"rId2`" Type=`"$script:NsRel/worksheet`" Target=`"/xl/worksheets/sheet2.xml`"/></Relationships>"
    $p['xl/styles.xml'] = "<styleSheet xmlns=`"$script:NsMain`"><fonts count=`"1`"><font><sz val=`"11`"/><name val=`"Calibri`"/></font></fonts><fills count=`"2`"><fill><patternFill patternType=`"none`"/></fill><fill><patternFill patternType=`"gray125`"/></fill></fills><borders count=`"1`"><border/></borders><cellStyleXfs count=`"1`"><xf numFmtId=`"0`" fontId=`"0`" fillId=`"0`" borderId=`"0`"/></cellStyleXfs><cellXfs count=`"1`"><xf numFmtId=`"0`" fontId=`"0`" fillId=`"0`" borderId=`"0`" xfId=`"0`"/></cellXfs></styleSheet>"
    $p['xl/worksheets/sheet1.xml'] = "<worksheet xmlns=`"$script:NsMain`"><dimension ref=`"A1:B5`"/><sheetData><row r=`"1`"><c r=`"A1`" t=`"n`"><v>1</v></c><c r=`"B1`" t=`"inlineStr`"><is><t>2</t></is></c></row><row r=`"2`"><c r=`"A2`" t=`"n`"><v>62</v></c><c r=`"B2`" t=`"n`"><v>99</v></c></row><row r=`"3`"><c r=`"A3`" t=`"inlineStr`"><is><t>60</t></is></c></row><row r=`"4`"><c r=`"A4`" t=`"n`"><v>60</v></c></row><row r=`"5`"><c r=`"A5`" s=`"0`"/></row></sheetData></worksheet>"
    $p['xl/worksheets/sheet2.xml'] = "<worksheet xmlns=`"$script:NsMain`"><dimension ref=`"A1:B2`"/><sheetData><row r=`"1`"><c r=`"A1`" t=`"n`"><v>1</v></c><c r=`"B1`" t=`"n`"><v>2</v></c></row><row r=`"2`"><c r=`"A2`" t=`"n`"><v>80</v></c><c r=`"B2`" t=`"n`"><v>81</v></c></row></sheetData></worksheet>"
    return $p
}

function Pack-UblParts($Parts) {
    $ms = New-Object System.IO.MemoryStream
    $zip = [System.IO.Compression.ZipArchive]::new($ms, [System.IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        foreach ($k in @($Parts.Keys)) {
            $e = $zip.CreateEntry([string]$k, [System.IO.Compression.CompressionLevel]::Optimal)
            $st = $e.Open()
            try {
                $bytes = $Parts[$k]
                if ($bytes -is [string]) { $bytes = [Text.Encoding]::UTF8.GetBytes([string]$bytes) }
                $st.Write([byte[]]$bytes, 0, $bytes.Length)
            } finally { $st.Dispose() }
        }
    } finally { $zip.Dispose() }
    $out = $ms.ToArray()
    $ms.Dispose()
    return ,$out
}

function Expand-UblParts([byte[]]$Raw) {
    $map = [ordered]@{}
    $ms = New-Object System.IO.MemoryStream(,$Raw)
    $zip = [System.IO.Compression.ZipArchive]::new($ms, [System.IO.Compression.ZipArchiveMode]::Read)
    try {
        foreach ($e in $zip.Entries) {
            $st = $e.Open()
            try { $m = New-Object System.IO.MemoryStream; $st.CopyTo($m); $map[$e.FullName] = $m.ToArray(); $m.Dispose() } finally { $st.Dispose() }
        }
    } finally { $zip.Dispose(); $ms.Dispose() }
    return $map
}

function New-UblRawBook {
    return ,(Pack-UblParts (New-UblFixtureParts))
}

function Edit-UblXmlPart([byte[]]$Raw, [string]$Part, [string]$Old, [string]$New) {
    $parts = Expand-UblParts $Raw
    $text = [Text.Encoding]::UTF8.GetString($parts[$Part])
    if (-not $text.Contains($Old)) { throw "夹具片段不存在：$Old" }
    $parts[$Part] = $text.Replace($Old, $New)
    return ,(Pack-UblParts $parts)
}

function Add-UblFormattedStyles([byte[]]$Raw, $Formats, $Assignments, [string]$IndexedRgb = '', [string]$ThemeRgb = '') {
    $parts = Expand-UblParts $Raw
    [xml]$styles = [Text.Encoding]::UTF8.GetString($parts['xl/styles.xml'])
    $nsm = New-Object System.Xml.XmlNamespaceManager($styles.NameTable)
    $nsm.AddNamespace('m', $script:NsMain)
    $fills = $styles.SelectSingleNode('/m:styleSheet/m:fills', $nsm)
    $xfs = $styles.SelectSingleNode('/m:styleSheet/m:cellXfs', $nsm)
    $indices = New-Object System.Collections.Generic.List[string]
    $fIndex = [int]$fills.SelectNodes('m:fill', $nsm).Count
    $xIndex = [int]$xfs.SelectNodes('m:xf', $nsm).Count
    foreach ($fmt in $Formats) {
        $xf = $xfs.SelectNodes('m:xf', $nsm)[0].CloneNode($true)
        $xf.SetAttribute('fillId', [string]$fIndex)
        $xf.SetAttribute('applyFill', '1')
        $xf.SetAttribute('numFmtId', [string]$fmt.NumFmt)
        $xfs.AppendChild($xf) | Out-Null
        $fill = $styles.CreateElement('fill', $script:NsMain)
        $pattern = $styles.CreateElement('patternFill', $script:NsMain)
        $pattern.SetAttribute('patternType', 'solid')
        $fg = $styles.CreateElement('fgColor', $script:NsMain)
        if ($fmt.AttrName -eq 'theme') { $fg.SetAttribute('theme', [string]$fmt.AttrValue) } else { $fg.SetAttribute('rgb', [string]$fmt.AttrValue) }
        $pattern.AppendChild($fg) | Out-Null
        $fill.AppendChild($pattern) | Out-Null
        $fills.AppendChild($fill) | Out-Null
        $indices.Add([string]$xIndex)
        $fIndex++; $xIndex++
    }
    $fills.SetAttribute('count', [string]$fills.SelectNodes('m:fill', $nsm).Count)
    $xfs.SetAttribute('count', [string]$xfs.SelectNodes('m:xf', $nsm).Count)
    if ($IndexedRgb) {
        $colors = $styles.CreateElement('colors', $script:NsMain)
        $ic = $styles.CreateElement('indexedColors', $script:NsMain)
        $rc = $styles.CreateElement('rgbColor', $script:NsMain)
        $rc.SetAttribute('rgb', $IndexedRgb)
        $ic.AppendChild($rc) | Out-Null; $colors.AppendChild($ic) | Out-Null; $styles.DocumentElement.AppendChild($colors) | Out-Null
    }
    $settings = New-Object System.Xml.XmlWriterSettings
    $settings.Encoding = New-Object System.Text.UTF8Encoding($false)
    $settings.OmitXmlDeclaration = $false
    $mem = New-Object System.IO.MemoryStream
    $writer = [System.Xml.XmlWriter]::Create($mem, $settings)
    $styles.Save($writer); $writer.Flush(); $writer.Dispose()
    $parts['xl/styles.xml'] = $mem.ToArray(); $mem.Dispose()

    if ($ThemeRgb) {
        $entries = New-Object System.Collections.Generic.List[object]
        foreach ($specT in @('dk1:000000', 'lt1:FFFFFF', 'dk2:222222', 'lt2:EEEEEE', ("accent1:" + $ThemeRgb), 'hlink:0000FF', 'folHlink:AA00FF')) {
            $spT = $specT -split ':'
            $entries.Add([pscustomobject]@{ N = $spT[0]; C = $spT[1] })
        }
        for ($i = 2; $i -le 6; $i++) { $entries.Add([pscustomobject]@{ N = "accent$i"; C = '778899' }) }
        $entries = @($entries | Sort-Object { $_.N -eq 'hlink' })
        # Order must match THEME_SLOTS: lt1, dk1, lt2, dk2, accent1..6, hlink, folHlink
        $ordered = @('lt1', 'dk1', 'lt2', 'dk2', 'accent1', 'accent2', 'accent3', 'accent4', 'accent5', 'accent6', 'hlink', 'folHlink')
        $colorsXml = ($ordered | ForEach-Object { $nm = $_; $eObj = $entries | Where-Object { $_.N -eq $nm } | Select-Object -First 1; "<a:$nm><a:srgbClr val=`"$($eObj.C)`"/></a:$nm>" }) -join ''
        $themeXml = "<a:theme xmlns:a=`"http://schemas.openxmlformats.org/drawingml/2006/main`"><a:themeElements><a:clrScheme name=`"Fixture`">$colorsXml</a:clrScheme></a:themeElements></a:theme>"
        $parts['xl/theme/custom-theme.xml'] = [Text.Encoding]::UTF8.GetBytes($themeXml)
        $parts['xl/_rels/workbook.xml.rels'] = [Text.Encoding]::UTF8.GetBytes(([Text.Encoding]::UTF8.GetString($parts['xl/_rels/workbook.xml.rels'])).Replace('</Relationships>', "<Relationship xmlns=`"$script:NsPkgRel`" Id=`"rIdTheme`" Type=`"$script:NsRel/theme`" Target=`"theme/custom-theme.xml`"/></Relationships>"))
    }

    foreach ($ceKey in @($Assignments.Keys)) {
        $sheetIdx = [int]$ceKey + 1
        $path = "xl/worksheets/sheet$sheetIdx.xml"
        [xml]$sheetDoc = [Text.Encoding]::UTF8.GetString($parts[$path])
        $nsm2 = New-Object System.Xml.XmlNamespaceManager($sheetDoc.NameTable)
        $nsm2.AddNamespace('m', $script:NsMain)
        foreach ($addr in $Assignments[$ceKey].Keys) {
            $node = $sheetDoc.SelectSingleNode("//m:c[@r='$addr']", $nsm2)
            $node.SetAttribute('s', [string]$indices[[int]$Assignments[$ceKey][$addr]])
        }
        $mem2 = New-Object System.IO.MemoryStream
        $w2 = [System.Xml.XmlWriter]::Create($mem2, $settings)
        $sheetDoc.Save($w2); $w2.Flush(); $w2.Dispose()
        $parts[$path] = $mem2.ToArray(); $mem2.Dispose()
    }
    return ,(Pack-UblParts $parts)
}

function Read-UblWb([byte[]]$Bytes) { return $engine::ReadWorkbook($Bytes) }

function Get-UblJob([string]$Json, [long[]]$Dies, [string]$Path = '') {
    $script = $engine::ReadScript([Text.Encoding]::UTF8.GetBytes($Json))
    return [Workbench.UsedBlocks.UsedBlockScriptJob]::new($script, [long[]]$Dies, $Path, '')
}

function New-UblEntryList([string[]]$Flat) {
    $list = New-Object 'System.Collections.Generic.List[Workbench.UsedBlocks.UsedBlockScriptEntry]'
    for ($j = 0; $j + 1 -lt $Flat.Count; $j += 2) { $list.Add([Workbench.UsedBlocks.UsedBlockScriptEntry]::new($Flat[$j], $Flat[$j + 1])) }
    return ,$list
}

function New-UblStrList([string[]]$Items) {
    $list = New-Object 'System.Collections.Generic.List[string]'
    foreach ($i in $Items) { $list.Add([string]$i) }
    return ,$list
}

function Invoke-UblExportPlan($Plan, [string]$Dest) {
    $engine::ExportPlan($Plan, $Dest)
}

function Test-UblFill([object]$Wb, [long]$Ce, [long]$Die, [long]$Block, [string]$Hex6) {
    $col = $Wb.Sheets[$Ce].ColumnsByDie[$Die]
    $st = $col.Styles[$Block]
    return $Wb.ColorsByStyle[$st].Contains($Hex6)
}

$script:Raw = New-UblRawBook
$script:Wb = Read-UblWb $script:Raw

# ---------------- 1. 范围与紧凑显示 ----------------
Assert-True (([string]::Join(',', $engine::ParseDies('1-4，8；12-16,4')) -eq '1,2,3,4,8,12,13,14,15,16')) 'parse_dies 中英文逗号分号与区间混合'
Assert-True (([string]::Join(',', $engine::ParseDies('0  2 - 3')) -eq '0,2,3')) 'parse_dies 0 与空格区间'
foreach ($bad in @('', '3-1', '-1', '2.5', 'A', '1,,2', ',1', '1,', '1-999999999')) {
    Assert-ValidationError { $engine::ParseDies($bad) } "非法 Die 范围拒绝：$bad"
}
Assert-True ($engine::Compact([long[]]@(63, 60, 62, 61, 616, 618, 617, 619)) -eq '60-63, 616-619') 'Compact 区间压缩与排序'

# ---------------- 2. JSON 脚本解析 ----------------
$s1 = $engine::ReadScript([Text.Encoding]::UTF8.GetBytes('{"read":{"CE":[0,1],"specifiedblock":["616-619","60-63",62]},"erase_2":{"CE":[1],"specifiedblock":["70"]}}'))
$by1 = $s1.ByCe()
Assert-True ($by1[0].Count -eq 8 -and $by1[0].Contains(616) -and $by1[1].Count -eq 9 -and $by1[1].Contains(70)) '多 CE case 与范围解析'
$s2 = $engine::ReadScript([Text.Encoding]::UTF8.GetBytes('{"good":{"CE":[0],"specifiedblock":["1"]},"no_ce":{"specifiedblock":null},"no_block":{"CE":"all"},"background_PECycle":{"previous_PE":{"CE":[9],"specifiedblock":[900]}}}'))
Assert-True ($s2.Cases.Count -eq 1 -and $s2.Ignored.Count -eq 3 -and $s2.Ignored[0].Reason -eq '缺少 CE') '缺少必填字段的项忽略且不校验另一字段'
$s3 = $engine::ReadScript([byte[]](0xEF, 0xBB, 0xBF) + [Text.Encoding]::UTF8.GetBytes('{"read":{"CE":[0],"specifiedblock":["0"]}}'))
Assert-True ($s3.Cases.Count -eq 1 -and $s3.Cases[0].Blocks.Contains(0)) 'UTF-8 BOM 与顶层无 root 对象兼容'

$invalidScripts = @(
    '{"read":{"CE":[],"specifiedblock":[1]}}',
    '{"read":{"CE":[0],"specifiedblock":[]}}',
    '{"read":{"CE":null,"specifiedblock":[1]}}',
    '{"read":{"CE":[true],"specifiedblock":[1]}}',
    '{"read":{"CE":[0],"specifiedblock":[false]}}',
    '{"read":{"CE":[0],"specifiedblock":["5-2"]}}',
    '{"read":{"CE":[0],"specifiedblock":["all"]}}',
    '{"read":{"CE":[0],"specifiedblock":[1.5]}}',
    '{"read":{"CE":[0],"specifiedblock":[1.0]}}',
    '{"read":{"CE":[0],"specifiedblock":[1e2]}}',
    '{"root":null}',
    '{"root":[]}',
    '[]',
    '{"root":{}}',
    '{"read":{"CE":[0],"specifiedblock":[NaN]}}',
    '{"read":{"CE":[0],"specifiedblock":[Infinity]}}'
)
for ($i = 0; $i -lt $invalidScripts.Count; $i++) {
    $txt = $invalidScripts[$i]
    Assert-ValidationError { $engine::ReadScript([Text.Encoding]::UTF8.GetBytes($txt)) } "非法脚本 #$i 拒绝"
}
Assert-ValidationError { $engine::ReadScript([Text.Encoding]::UTF8.GetBytes('{"root":{"read":{"CE":[0],"CE":[1],"specifiedblock":[1]}}}')) } 'JSON 重复键拒绝' '重复'
Assert-ValidationError { $engine::ReadScript([Text.Encoding]::UTF8.GetBytes('{"root":{"cfg":{"a":1,"a":2},"read":{"CE":[0],"specifiedblock":[1]}}}')) } '忽略项内部重复 JSON 键也拒绝' '重复'
Assert-ValidationError { $engine::ReadScript([Text.Encoding]::UTF8.GetBytes('{"root":{"config":{"specifiedblock":[1]}}}')) } '无有效候选 case 报错'

# ---------------- 3. 工作簿解析与基础导出 ----------------
$wb = $script:Wb
Assert-True ($wb.Sheets[0].ColumnsByDie[1].Blocks.Count -eq 2 -and $wb.Sheets[0].ColumnsByDie[1].Blocks.Contains(60) -and $wb.Sheets[0].ColumnsByDie[1].RawCount -eq 3) '文本数字、稀疏单元格与原列重复计数'

function New-UblJobList([object[]]$Jobs) {
    $list = New-Object 'System.Collections.Generic.List[Workbench.UsedBlocks.UsedBlockScriptJob]'
    foreach ($j in $Jobs) { $list.Add($j) }
    return ,$list
}

function Invoke-UblPlan([object]$Wb, [object[]]$Jobs, [bool]$Cs = $false, [bool]$Cp = $false, $Scan = $null) {
    return $engine::MakeMultiPlan($Wb, (New-UblJobList $Jobs), $Scan, $Cs, $Cp)
}

# 总量预算覆盖多个有效 Die，单列未超 Excel 上限。
$largeJob = Get-UblJob '{"read":{"CE":[0],"specifiedblock":["1-524288"]}}' @(1,2)
Assert-ValidationError { Invoke-UblPlan $wb @($largeJob) } '两个 Die 展开超整批预算应提前拒绝' '分批处理'
$largeJob = $null

function Get-UblXfCount([byte[]]$Raw, [string]$NodeName) {
    [xml]$doc = [Text.Encoding]::UTF8.GetString((Expand-UblParts $Raw)['xl/styles.xml'])
    $nsm = New-Object System.Xml.XmlNamespaceManager($doc.NameTable)
    $nsm.AddNamespace('m', $script:NsMain)
    $parent = $(if ($NodeName -eq 'fills') { 'fills' } else { 'cellXfs' })
    return $doc.SelectNodes("/m:styleSheet/m:$parent/m:*", $nsm).Count
}

function Read-UblColumnOrderedNumbers([byte[]]$Raw, [long]$Ce, [long]$Die) {
    $wb = Read-UblWb $Raw
    $sheet = $wb.Sheets[$Ce]
    $col = $sheet.ColumnsByDie[$Die]
    $nsm = New-Object System.Xml.XmlNamespaceManager($sheet.Tree.NameTable)
    $nsm.AddNamespace('m', $script:NsMain)
    $out = New-Object System.Collections.Generic.List[string]
    foreach ($node in $sheet.Tree.SelectNodes('/m:worksheet/m:sheetData/m:row/m:c', $nsm)) {
        $addr = $node.GetAttribute('r')
        if ($addr -match '^[A-Z]+([0-9]+)$' -and [int]$Matches[1] -gt 1) {
            $letters = ($addr -replace '[0-9]', '')
            $cnum = 0
            foreach ($ch in $letters.ToCharArray()) { $cnum = $cnum * 26 + ([int]$ch - 64) }
            if ($cnum -eq $col.Col) {
                $v = $node.SelectSingleNode('m:v', $nsm)
                if ($v) { [void]$out.Add($v.InnerText) }
            }
        }
    }
    return ,$out.ToArray()
}

$sMissingCe = $engine::ReadScript([Text.Encoding]::UTF8.GetBytes('{"read":{"CE":[2],"specifiedblock":[1]}}'))
$jMissingCe = [Workbench.UsedBlocks.UsedBlockScriptJob]::new($sMissingCe, [long[]]@(1), 'M.json', '')
Assert-ValidationError { Invoke-UblPlan $script:Wb @($jMissingCe) } '缺少 CE sheet 报错' '缺少 CE2'
$jMissingDie = Get-UblJob '{"read":{"CE":[0],"specifiedblock":[1]}}' ([long[]]@(1, 3))
Assert-ValidationError { Invoke-UblPlan $script:Wb @($jMissingDie) } '缺少 Die 表头报错' '缺少 Die：3'

$dupHeader = Edit-UblXmlPart $script:Raw 'xl/worksheets/sheet1.xml' '<t>2</t>' '<t>1</t>'
Assert-ValidationError { Read-UblWb $dupHeader } '重复 Die 表头拒绝' '表头重复'
$fml = Edit-UblXmlPart $script:Raw 'xl/worksheets/sheet1.xml' '<v>62</v>' '<f>60+2</f><v>62</v>'
Assert-ValidationError { Read-UblWb $fml } 'CE 列公式拒绝' '公式'
$noHead = Edit-UblXmlPart $script:Raw 'xl/worksheets/sheet1.xml' '<c r="A1" t="n"><v>1</v></c>' '<c r="A1"/>'
Assert-ValidationError { Read-UblWb $noHead } '有 block 无 Die 表头拒绝' '缺少 Die'
foreach ($badNum in @('1.2', '-1', 'NaN')) {
    $bn = Edit-UblXmlPart $script:Raw 'xl/worksheets/sheet1.xml' '<v>62</v>' ("<v>$badNum</v>")
    Assert-ValidationError { Read-UblWb $bn } "非整数 block 拒绝：$badNum"
}
$sci = Edit-UblXmlPart $script:Raw 'xl/worksheets/sheet1.xml' '<v>62</v>' '<v>6.2e1</v>'
Assert-True ((Read-UblWb $sci).Sheets[0].ColumnsByDie[1].Blocks.Contains(62)) 'Excel 科学计数法整数单元格支持'
$decInt = Edit-UblXmlPart $script:Raw 'xl/worksheets/sheet1.xml' '<v>62</v>' '<v>62.000</v>'
Assert-True ((Read-UblWb $decInt).Sheets[0].ColumnsByDie[1].Blocks.Contains(62)) 'Excel 小数点零尾数整数支持'

$scriptMain = $engine::ReadScript([Text.Encoding]::UTF8.GetBytes('{"read":{"CE":[0],"specifiedblock":["60-63","616-619"]}}'))
$jMain = [Workbench.UsedBlocks.UsedBlockScriptJob]::new($scriptMain, [long[]]@(1), 'S.json', '')
$pMain = Invoke-UblPlan $wb @($jMain)
Assert-True ($pMain.Changes[0].Added.Count -eq 6 -and $pMain.Changes[0].Duplicates -eq 1) '计划新增集合与重复条目计数'
$outMain = $engine::ExportBytes($pMain)
$wbOutMain = Read-UblWb $outMain
$valsMain = Read-UblColumnOrderedNumbers $outMain 0 1
Assert-True (($valsMain -join ',') -eq '60,61,62,63,616,617,618,619') '导出列去重并按数值升序'
Assert-True (([Convert]::ToBase64String((Expand-UblParts $outMain)['xl/worksheets/sheet2.xml']) -eq [Convert]::ToBase64String($wb.Parts['xl/worksheets/sheet2.xml']))) '未参与更新 CE1 工作表字节完全保留'
Assert-True (([Convert]::ToBase64String((Expand-UblParts $outMain)['xl/workbook.xml']) -eq [Convert]::ToBase64String($wb.Parts['xl/workbook.xml']))) '无新增 sheet 时 workbook.xml 字节完全保留'

$sTwoCe = $engine::ReadScript([Text.Encoding]::UTF8.GetBytes('{"r1":{"CE":[0,1],"specifiedblock":[1]},"r2":{"CE":[1],"specifiedblock":[2]}}'))
$jTwoCe = [Workbench.UsedBlocks.UsedBlockScriptJob]::new($sTwoCe, [long[]]@(1, 2), 'T.json', '')
$wbTwoCe = Read-UblWb ($engine::ExportBytes((Invoke-UblPlan $wb @($jTwoCe))))
Assert-True ($wbTwoCe.Sheets[0].ColumnsByDie[1].Blocks.SetEquals([long[]]@(1, 60, 62)) -and $wbTwoCe.Sheets[0].ColumnsByDie[2].Blocks.SetEquals([long[]]@(1, 99)) -and $wbTwoCe.Sheets[1].ColumnsByDie[1].Blocks.SetEquals([long[]]@(1, 2, 80)) -and $wbTwoCe.Sheets[1].ColumnsByDie[2].Blocks.SetEquals([long[]]@(1, 2, 81))) '多 CE 多 Die 各自独立合并'

$pHi = Invoke-UblPlan $wb @($jMain)
$outHi = $engine::ExportBytes($pHi)
$wbHi = Read-UblWb $outHi
$hiSix = $pHi.HighlightColor.Substring(2)
Assert-True ($pHi.HighlightColor -eq 'FFDDF4E7' -and (Test-UblFill $wbHi 0 1 61 $hiSix) -and -not (Test-UblFill $wbHi 0 1 60 $hiSix)) '仅新增 Block 标色且默认色正确'
$pSecond = Invoke-UblPlan $wbHi @($jMain)
$outSecond = $engine::ExportBytes($pSecond)
$wbSecond = Read-UblWb $outSecond
Assert-True ($pSecond.Changes[0].Added.Count -eq 0 -and $null -eq $pSecond.HighlightColor -and
    (Get-UblXfCount $outHi 'fills') -eq (Get-UblXfCount $outSecond 'fills') -and
    (Get-UblXfCount $outHi 'xfs') -eq (Get-UblXfCount $outSecond 'xfs')) '零新增幂等且不膨胀样式表'

$wbBatch = $wb
$colorMap = @{}
$batchOk = $true
$history = New-Object System.Collections.Generic.List[string]
foreach ($specStr in @('0,1,61', '1,2,3', '0,1,2')) {
    $spec = $specStr -split ','
    $ceB = [long]$spec[0]; $dieB = [long]$spec[1]; $blkB = [long]$spec[2]
    $sj = $engine::ReadScript([Text.Encoding]::UTF8.GetBytes('{"read":{"CE":[' + $ceB + '],"specifiedblock":[' + $blkB + ']}}'))
    $jj = [Workbench.UsedBlocks.UsedBlockScriptJob]::new($sj, [long[]]@($dieB), 'B.json', '')
    $pb = Invoke-UblPlan $wbBatch @($jj)
    $wbBatch = Read-UblWb ($engine::ExportBytes($pb))
    $hex = $pb.HighlightColor.Substring(2)
    if (-not (Test-UblFill $wbBatch $ceB $dieB $blkB $hex)) { $batchOk = $false }
    if ($colorMap.ContainsValue($hex)) { $batchOk = $false }
    $colorMap[$specStr] = $hex
    [void]$history.Add("$ceB|$dieB|$blkB|$hex")
}
foreach ($h in $history) {
    $hp = $h -split '\|'
    if (-not (Test-UblFill $wbBatch ([long]$hp[0]) ([long]$hp[1]) ([long]$hp[2]) $hp[3])) { $batchOk = $false }
}
Assert-True $batchOk '跨批次不同 sheet 颜色各自保留且不重复'

# 外部手工填充 + 不同基础格式
$fmtA = @(@{ AttrName = 'rgb'; AttrValue = '00' + 'DDF4E7'; NumFmt = 1 }, @{ AttrName = 'rgb'; AttrValue = 'FFFF0000'; NumFmt = 3 })
$fmtRaw = Add-UblFormattedStyles (New-UblRawBook) $fmtA @{ 0 = @{ A2 = 0; B2 = 1 } }
$jTwo = Get-UblJob '{"read":{"CE":[0],"specifiedblock":["60-63"]}}' ([long[]]@(1, 2))
$pFmt = Invoke-UblPlan (Read-UblWb $fmtRaw) @($jTwo)
$outFmt = Read-UblWb ($engine::ExportBytes($pFmt))
$pSix = $pFmt.HighlightColor.Substring(2)
Assert-True ($pSix -ne 'DDF4E7' -and $pSix -ne 'FF0000' -and (Test-UblFill $outFmt 0 1 62 'DDF4E7') -and (Test-UblFill $outFmt 0 2 99 'FF0000')) '外部相近色避让与历史原色保留'
[xml]$fmtStyles = [Text.Encoding]::UTF8.GetString((Expand-UblParts ($engine::ExportBytes($pFmt)))['xl/styles.xml'])
$nsFmt = New-Object System.Xml.XmlNamespaceManager($fmtStyles.NameTable); $nsFmt.AddNamespace('m', $script:NsMain)
$xfNodes = $fmtStyles.SelectNodes('/m:styleSheet/m:cellXfs/m:xf', $nsFmt)
$fmtOk = $true
foreach ($d in @(1, 2)) {
    $stIdx = $outFmt.Sheets[0].ColumnsByDie[$d].Styles[61]
    $expectedFmt = $(if ($d -eq 1) { '1' } else { '3' })
    if ($xfNodes[$stIdx].GetAttribute('numFmtId') -ne $expectedFmt) { $fmtOk = $false }
}
Assert-True $fmtOk '新增标色沿用不同列的数字格式 numFmtId'

# 重复 block 保留首个有填充的样式
$rawDup = Edit-UblXmlPart (New-UblRawBook) 'xl/worksheets/sheet1.xml' '<c r="A5" s="0"/>' '<c r="A5" t="n"><v>60</v></c>'
$dupFmt = Add-UblFormattedStyles $rawDup @(@{ AttrName = 'rgb'; AttrValue = 'FFDDF4E7'; NumFmt = 0 }, @{ AttrName = 'rgb'; AttrValue = 'FFFF0000'; NumFmt = 0 }) @{ 0 = @{ A4 = 0; A5 = 1 } }
$jDup = Get-UblJob '{"read":{"CE":[0],"specifiedblock":[61]}}' ([long[]]@(1))
$wbDup = Read-UblWb ($engine::ExportBytes((Invoke-UblPlan (Read-UblWb $dupFmt) @($jDup))))
$valsDup = @(Read-UblColumnOrderedNumbers $dupFmt 0 1)
$outDupBytes = $engine::ExportBytes((Invoke-UblPlan (Read-UblWb $dupFmt) @($jDup)))
$valsDupOut = @(Read-UblColumnOrderedNumbers $outDupBytes 0 1)
$cnt60 = @($valsDupOut | Where-Object { $_ -eq '60' }).Count
Assert-True ($cnt60 -eq 1 -and (Test-UblFill (Read-UblWb $outDupBytes) 0 1 60 'DDF4E7')) '重复 block 去重时保留首个有色样式'

# 主题色与自定义索引色不占用新批颜色且未触碰列字节不变
$thRaw = Add-UblFormattedStyles (New-UblRawBook) @(@{ AttrName = 'theme'; AttrValue = '4'; NumFmt = 0 }) @{ 1 = @{ B2 = 0 } } '' 'DDF4E7'
$wbTh = Read-UblWb $thRaw
$pTh = Invoke-UblPlan $wbTh @($jMain)
$outThBytes = $engine::ExportBytes($pTh)
Assert-True ($wbTh.UsedFillColors.Contains('DDF4E7') -and $pTh.HighlightColor -ne 'FFDDF4E7' -and ([Convert]::ToBase64String((Expand-UblParts $outThBytes)['xl/worksheets/sheet2.xml']) -eq [Convert]::ToBase64String($wbTh.Parts['xl/worksheets/sheet2.xml']))) '主题填充确实识别为绿色、避让占用且未触碰 sheet 字节不变'
# 自定义索引色填充识别
$ixBase = Add-UblFormattedStyles (New-UblRawBook) @(@{ AttrName = 'rgb'; AttrValue = 'TEMPIDX'; NumFmt = 0 }) @{ 1 = @{ B2 = 0 } } 'FFDDF4E7'
$ixBp = Expand-UblParts $ixBase
$ixBp['xl/styles.xml'] = [Text.Encoding]::UTF8.GetBytes(([Text.Encoding]::UTF8.GetString($ixBp['xl/styles.xml'])).Replace('rgb="TEMPIDX"', 'indexed="0"'))
$ixBook2 = Pack-UblParts $ixBp
$wbIx = Read-UblWb $ixBook2
$pIx = Invoke-UblPlan $wbIx @($jMain)
Assert-True ($wbIx.UsedFillColors.Contains('DDF4E7') -and $pIx.HighlightColor -ne 'FFDDF4E7') '自定义索引色填充确实识别为绿色并避让占用'

# 表头/空单元格颜色不占位
$decRaw = Add-UblFormattedStyles (New-UblRawBook) @(@{ AttrName = 'rgb'; AttrValue = 'FFDDF4E7'; NumFmt = 0 }) @{ 0 = @{ B1 = 0; A5 = 0 } }
$pDec = Invoke-UblPlan (Read-UblWb $decRaw) @($jMain)
Assert-True ($pDec.HighlightColor -eq 'FFDDF4E7') '装饰性表头与空白格不占用颜色配额'

# 行/列继承样式跟随 block 排序保留
$inheritedBase = Add-UblFormattedStyles (New-UblRawBook) @(@{ AttrName = 'rgb'; AttrValue = 'FFDDF4E7'; NumFmt = 0 }) @{}
foreach ($pairStr in @('<row r="2">||<row r="2" s="1" customFormat="1">', '<sheetData>||<cols><col min="1" max="1" style="1"/></cols><sheetData>')) {
    $pair = $pairStr -split '\|\|'
    $inhRaw = Edit-UblXmlPart $inheritedBase 'xl/worksheets/sheet1.xml' $pair[0] $pair[1]
    $inhWb = Read-UblWb $inhRaw
    $pInh = Invoke-UblPlan $inhWb @((Get-UblJob '{"read":{"CE":[0],"specifiedblock":[61]}}' ([long[]]@(1))))
    $outInh = Read-UblWb ($engine::ExportBytes($pInh))
    Assert-True ((Test-UblFill $outInh 0 1 62 'DDF4E7') -and (Test-UblFill $outInh 0 1 61 $pInh.HighlightColor.Substring(2)) -and $pInh.HighlightColor -ne 'FFDDF4E7') '继承行/列样式的 block 排序后颜色跟随'
}

# 连续 20 批颜色各不相同
$wb20 = Read-UblWb (New-UblRawBook)
$seen20 = @{}
$ok20 = $true
for ($b = 0; $b -lt 20; $b++) {
    $p20 = Invoke-UblPlan $wb20 @((Get-UblJob ('{"read":{"CE":[0],"specifiedblock":[' + $b + ']}}') ([long[]]@(1))))
    $wb20 = Read-UblWb ($engine::ExportBytes($p20))
    $c20 = $p20.HighlightColor
    if ($seen20.ContainsKey($c20)) { $ok20 = $false }
    $seen20[$c20] = $true
}
Assert-True ($ok20 -and $seen20.Count -eq 20) '连续 20 批次标色互不重复'

# ExportBytes 不修改原 plan，可重复调用
$planImm = Invoke-UblPlan $wb @($jMain)
$beforeXml = $planImm.Workbook.Sheets[0].Tree.OuterXml
$exp1 = $engine::ExportBytes($planImm)
$exp2 = $engine::ExportBytes($planImm)
Assert-True ($beforeXml -eq $planImm.Workbook.Sheets[0].Tree.OuterXml -and [Convert]::ToBase64String($exp1) -eq [Convert]::ToBase64String($exp2)) 'ExportBytes 无副作用且输出确定'

$nsRaw = Edit-UblXmlPart $script:Raw 'xl/worksheets/sheet1.xml' "<worksheet xmlns=`"$script:NsMain`">" "<worksheet xmlns=`"$script:NsMain`" xmlns:mc=`"http://schemas.openxmlformats.org/markup-compatibility/2006`" xmlns:x14ac=`"http://schemas.microsoft.com/office/spreadsheetml/2009/9/ac`" mc:Ignorable=`"x14ac`">"
$outNs = (Expand-UblParts ($engine::ExportBytes((Invoke-UblPlan (Read-UblWb $nsRaw) @($jMain)))))['xl/worksheets/sheet1.xml']
Assert-True ([Text.Encoding]::UTF8.GetString($outNs).Contains('xmlns:x14ac=')) 'mc:Ignorable 引用的 x14ac 命名空间前缀保留'

# 原子导出、不能覆盖原输入、源文件过期检测
$ioDir = Join-Path $run 'io_guard'
[void][IO.Directory]::CreateDirectory($ioDir)
$ioExcel = Join-Path $ioDir 'input.xlsx'
$ioScript = Join-Path $ioDir 's.json'
$ioOut = Join-Path $ioDir 'output.xlsx'
Write-Bytes $ioExcel (New-UblRawBook)
$ioInputOrigBytes = [IO.File]::ReadAllBytes($ioExcel)
Write-Utf8NoBom $ioScript '{"root":{"read":{"CE":[0],"specifiedblock":["60-63"]}}}'
$pIo = $engine::AnalyzeMany($ioExcel, (New-UblEntryList ([string[]]@($ioScript, '1'))), (New-UblStrList @()))
Assert-True ($pIo.Changes[0].OverlapText -eq '60, 62' -and $pIo.Changes[0].OverlapCount -eq 2) '已有记录明细与数量一致'
Assert-ValidationError { Invoke-UblExportPlan $pIo $ioExcel } '禁止覆盖原始 Excel 输入' '不能覆盖'
Invoke-UblExportPlan $pIo $ioOut
Assert-True ((Read-UblWb ([IO.File]::ReadAllBytes($ioOut))).Sheets[0].ColumnsByDie[1].Blocks.SetEquals([long[]]@(60, 61, 62, 63))) '导出落盘数据正确'
Assert-True ([Convert]::ToBase64String([IO.File]::ReadAllBytes($ioExcel)) -eq [Convert]::ToBase64String($ioInputOrigBytes)) '原始 Excel 字节未被改动'
# 允许普通复制写入、禁止删除和替换，专门覆盖旧版 File.Copy 降级路径。
$lockedPath = Join-Path $ioDir 'locked.xlsx'
Write-Bytes $lockedPath $ioInputOrigBytes
$held = [IO.File]::Open($lockedPath, 'Open', 'Read', 'ReadWrite')
try {
    $blocked = $false
    try { Invoke-UblExportPlan $pIo $lockedPath } catch { $blocked = ($_.Exception.GetBaseException() -is [IO.IOException]) }
    Assert-True ($blocked -and [Convert]::ToBase64String([IO.File]::ReadAllBytes($lockedPath)) -ceq [Convert]::ToBase64String($ioInputOrigBytes)) '替换失败保留旧文件，禁止覆盖式降级'
} finally { $held.Dispose() }
Assert-True (@(Get-ChildItem -LiteralPath $ioDir -Filter '.used_blocks_*.tmp').Count -eq 0) '替换失败清理临时文件'
Invoke-UblExportPlan $pIo $lockedPath
Assert-True ((Read-UblWb ([IO.File]::ReadAllBytes($lockedPath))).Sheets[0].ColumnsByDie[1].Blocks.Count -eq 4) '解锁后可以原子替换已有文件'
$firstOutHash = [Convert]::ToBase64String([IO.File]::ReadAllBytes($ioOut))
Write-Utf8NoBom $ioScript '{"root":{}}'
Assert-ValidationError { Invoke-UblExportPlan $pIo $ioOut } '预览后脚本修改拒绝导出' '预览后已修改'
Assert-True ([Convert]::ToBase64String([IO.File]::ReadAllBytes($ioOut)) -eq $firstOutHash -and @(Get-ChildItem -LiteralPath $ioDir -Filter '*.tmp').Count -eq 0) '校验失败保留旧导出且不留临时文件'

# ---------------- 4. 数据目录扫描 ----------------
$scanDir = Join-Path $run 'scan_case'
$dataRoot = Join-Path $scanDir 'Data'
$relFiles = @(
    'Die_40 Port_1 20260325-133232/group/nested/2 CE_0 B_48 PE_1002.csv',
    'Die_40 Port_1 20260325-133232/group/nested/ce_0 b_048 repeat.CSV',
    'Die_41 Port_2/B_12 CE_1.csv'
)
foreach ($relFile in $relFiles) { $fp = Join-Path $dataRoot $relFile; [void][IO.Directory]::CreateDirectory((Split-Path -Parent $fp)); [IO.File]::WriteAllBytes($fp, [byte[]]@()) }
$anotherRun = Join-Path $scanDir 'another run'
$af = Join-Path $anotherRun 'Die_40 Port_2/CE_1 B_0.csv'; [void][IO.Directory]::CreateDirectory((Split-Path -Parent $af)); [IO.File]::WriteAllBytes($af, [byte[]]@())
$innerDir = Join-Path $dataRoot 'Die_40 Port_1 20260325-133232/group/nested'
$scanExact = $engine::ScanDataSources((New-UblStrList @((Join-Path $dataRoot 'Die_40 Port_1 20260325-133232/group/nested'), $anotherRun, $dataRoot, $dataRoot)))
Assert-True ($scanExact.CsvCount -eq 4 -and $scanExact.MatchedCount -eq 4 -and $scanExact.SkippedCount -eq 0 -and $scanExact.Targets.Count -eq 3 -and $scanExact.Paths.Count -eq 2) '多来源、嵌套选择与重复目录去重计数'
$scanSingle = $engine::ScanDataSources((New-UblStrList @((Join-Path $dataRoot 'Die_40 Port_1 20260325-133232/group/nested'))))
Assert-True ($scanSingle.Targets.Count -eq 1 -and $scanSingle.Targets[(New-Object Workbench.UsedBlocks.CeDieKey(0, 40))].Contains(48)) '选中 Die 内部子目录可向上识别 Die 编号'

$skipData = Join-Path $scanDir 'skip_data'
[void][IO.Directory]::CreateDirectory((Join-Path $skipData 'Die_0'))
[IO.File]::WriteAllBytes((Join-Path $skipData 'Die_0\CE_0 B_0.csv'), [byte[]]@())
foreach ($nm in @('missing.csv', 'ACE_0 B_99.csv', 'CE_1 B_-2.csv', 'CE_0 CE_1 B_4.csv', 'CE_1 B_4 B_5.csv', 'CE_x B_9.csv')) {
    [IO.File]::WriteAllBytes((Join-Path $skipData "Die_0\$nm"), [byte[]]@())
}
foreach ($relFile in @('outside\CE_1 B_9.csv', 'Die_2x\CE_1 B_8.csv')) {
    $p = Join-Path $skipData $relFile; [void][IO.Directory]::CreateDirectory((Split-Path -Parent $p)); [IO.File]::WriteAllBytes($p, [byte[]]@())
}
[IO.File]::WriteAllBytes((Join-Path $skipData 'Die_0\CE_1 B_5.dat'), [byte[]]@())
$skipScan = $engine::ScanDataSources((New-UblStrList @($skipData)))
$exFound = $false
foreach ($ex in $skipScan.SkippedExamples) { if ($ex -match 'CE_1 B_-2\.csv') { $exFound = $true } }
Assert-True ($skipScan.CsvCount -eq 9 -and $skipScan.MatchedCount -eq 1 -and $skipScan.SkippedCount -eq 8 -and $skipScan.SkippedExamples.Count -eq 8 -and $exFound) '歧义/非空白分隔字段/缺 Die 目录跳过统计与示例'

$emptyDir = Join-Path $scanDir 'empty'; [void][IO.Directory]::CreateDirectory($emptyDir)
$validSub = Join-Path $dataRoot 'Die_40 Port_1 20260325-133232/group/nested'
Assert-ValidationError { $engine::ScanDataSources((New-UblStrList @($validSub, $emptyDir))) } '空数据目录明确报错' '未找到可提取'
Assert-ValidationError { $engine::ScanDataSources((New-UblStrList @($validSub, (Join-Path $scanDir 'absent')))) } '不存在目录明确报错'
Assert-ValidationError { $engine::ScanDataSources((New-UblStrList @($validSub, $ioExcel))) } '文件路径冒充数据目录报错'
Assert-ValidationError { $engine::ScanDataSources((New-UblStrList @())) } '空目录列表报错'

# 仅数据创建新列/新工作表并往返幂等
$onlyDir = Join-Path $scanDir 'only'
foreach ($relFile in @('Die_1\CE_0 B_60.csv', 'Die_3\CE_0 B_16.csv', 'Die_3\CE_0 B_2.csv', 'Die_4\CE_3 B_9.csv')) {
    $p = Join-Path $onlyDir $relFile; [void][IO.Directory]::CreateDirectory((Split-Path -Parent $p)); [IO.File]::WriteAllBytes($p, [byte[]]@())
}
$exBaseOnly = Join-Path $onlyDir 'original.xlsx'; Write-Bytes $exBaseOnly (New-UblRawBook)
$pOnly = $engine::AnalyzeMany($exBaseOnly, (New-UblEntryList ([string[]]@())), (New-UblStrList @($onlyDir)))
$outOnly = Join-Path $onlyDir 'first.xlsx'
Invoke-UblExportPlan $pOnly $outOnly
$wbOnly = Read-UblWb ([IO.File]::ReadAllBytes($outOnly))
Assert-True ($pOnly.TotalAdded -eq 3 -and ($wbOnly.SheetOrder -join ',') -eq '0,1,3' -and (@($wbOnly.Sheets[0].Columns | ForEach-Object { $_.Die }) -join ',') -eq '1,2,3' -and (@($wbOnly.Sheets[3].Columns | ForEach-Object { $_.Die }) -join ',') -eq '4') '仅数据自动补建 CE 工作表与 Die 列顺序'
$pOnlyAgain = $engine::AnalyzeMany($outOnly, (New-UblEntryList ([string[]]@())), (New-UblStrList @($onlyDir)))
Assert-True ($pOnlyAgain.TotalAdded -eq 0 -and $null -eq $pOnlyAgain.HighlightColor) '数据导出后再次导入零新增且保色'

# 内容改变但文件名不变 -> 导出允许；文件名改变 -> 拒绝并保留旧输出
$changeDir = Join-Path $scanDir 'rescan'
$csvTarget = Join-Path $changeDir 'Die_1\CE_0 B_8.csv'
[void][IO.Directory]::CreateDirectory((Split-Path -Parent $csvTarget))
[IO.File]::WriteAllBytes($csvTarget, [byte[]]@())
$exChange = Join-Path $changeDir 'in.xlsx'; Write-Bytes $exChange (New-UblRawBook)
$pChange = $engine::AnalyzeMany($exChange, (New-UblEntryList ([string[]]@())), (New-UblStrList @($changeDir)))
[IO.File]::WriteAllBytes($csvTarget, [Text.Encoding]::UTF8.GetBytes('content changed only'))
$outChange = Join-Path $changeDir 'result.xlsx'
Invoke-UblExportPlan $pChange $outChange
Assert-True ([IO.File]::Exists($outChange)) 'CSV 内容变化但文件名不变时导出通过（只扫文件名）'
$firstChangeBytes = [Convert]::ToBase64String([IO.File]::ReadAllBytes($outChange))
Move-Item -LiteralPath $csvTarget -Destination (Join-Path (Split-Path -Parent $csvTarget) 'CE_0 B_9.csv') -Force
Assert-ValidationError { Invoke-UblExportPlan $pChange $outChange } 'CSV 文件名变化拒绝导出' '预览后已变化'
Assert-True ([Convert]::ToBase64String([IO.File]::ReadAllBytes($outChange)) -eq $firstChangeBytes) '重扫失败不破坏上次导出文件'

# ---------------- 5. 多脚本与 JSON/数据作用域 ----------------
$wbm = Read-UblWb (New-UblRawBook)
$ja = Get-UblJob '{"read":{"CE":[0],"specifiedblock":["1-3"]}}' ([long[]]@(1)) 'A.json'
$jb = Get-UblJob '{"read":{"CE":[0],"specifiedblock":["3-5"]}}' ([long[]]@(2)) 'B.json'
$outA = Read-UblWb ($engine::ExportBytes((Invoke-UblPlan $wbm @($ja, $jb))))
Assert-True ($outA.Sheets[0].ColumnsByDie[1].Blocks.SetEquals([long[]]@(1, 2, 3, 60, 62)) -and $outA.Sheets[0].ColumnsByDie[2].Blocks.SetEquals([long[]]@(3, 4, 5, 99))) '不同脚本 Die 互不串写'
$pSame = Invoke-UblPlan $wbm @((Get-UblJob '{"read":{"CE":[0],"specifiedblock":["1-3"]}}' ([long[]]@(1, 2)) 'A'), (Get-UblJob '{"read":{"CE":[0],"specifiedblock":["3-5"]}}' ([long[]]@(1, 2)) 'B'))
Assert-True ($pSame.TotalAdded -eq 10 -and $pSame.Script.Cases.Count -eq 2) '相同 Die 范围跨脚本并集'
$pPart = Invoke-UblPlan $wbm @((Get-UblJob '{"read":{"CE":[0],"specifiedblock":["1-3"]}}' ([long[]]@(1, 2)) 'A'), (Get-UblJob '{"read":{"CE":[0],"specifiedblock":["3-5"]}}' ([long[]]@(2)) 'B'))
Assert-True ($pPart.Changes.Count -eq 2 -and ($pPart.Changes[0].Requested -join ',') -match '1,2,3') '部分重叠 Die 范围合并'
Assert-True (($pPart.GetSourceJobs(0,1) -join ',') -eq '0' -and ($pPart.GetSourceJobs(0,2) -join ',') -eq '0,1' -and @($pPart.GetSourceJobs(1,1)).Count -eq 0) '来源索引保持脚本顺序并过滤 CE 和 Die'
Assert-True ($engine::Compact([long[]]@(3,1,2,1,3,5)) -eq '1-3, 5') '压缩范围支持无序重复输入'
$jDupScript = Get-UblJob '{"read":{"CE":[0],"specifiedblock":["1-3"]}}' ([long[]]@(1)) 'A'
$pDupScript = Invoke-UblPlan $wbm @($jDupScript, $jDupScript, $jDupScript)
Assert-True ($pDupScript.Changes.Count -eq 1 -and $pDupScript.Changes[0].Added.Count -eq 3) '重复添加同一脚本按组合去重'
$jOk1 = Get-UblJob '{"read":{"CE":[0],"specifiedblock":["1-3"]}}' ([long[]]@(1)) 'A.json'
$jBad2 = Get-UblJob '{"read":{"CE":[0],"specifiedblock":["3-5"]}}' ([long[]]@(3)) 'B.json'
Assert-ValidationError { Invoke-UblPlan $wbm @($jOk1, $jBad2) } '缺失 Die 指明脚本序号与文件名' '脚本 2（B\.json）.*缺少 Die：3'
Assert-ValidationError { Invoke-UblPlan $wbm @() } '空批次拒绝'
Assert-ValidationError { Invoke-UblPlan $wbm @((Get-UblJob '{"read":{"CE":[0],"specifiedblock":[1]}}' ([long[]]@()) 'E.json')) } '脚本 Die 为空拒绝'

# 仅 JSON 不能新增未观测 CE/Die，但可落在数据已观测的 CE/Die 上
$jsonOnlyNew = Join-Path $scanDir 'json_scope'
[void][IO.Directory]::CreateDirectory((Join-Path $jsonOnlyNew 'Die_3'))
[IO.File]::WriteAllBytes((Join-Path $jsonOnlyNew 'Die_3\CE_0 B_11.csv'), [byte[]]@())
$exJs = Join-Path $jsonOnlyNew 'in.xlsx'; Write-Bytes $exJs (New-UblRawBook)
$jsForNew = Join-Path $jsonOnlyNew 'j.json'; Write-Utf8NoBom $jsForNew '{"read":{"CE":[1],"specifiedblock":[11]}}'
Assert-ValidationError { $engine::AnalyzeMany($exJs, (New-UblEntryList ([string[]]@($jsForNew, '3'))), (New-UblStrList @($jsonOnlyNew))) } '数据观测了 Die 但无对应 CE 表头时 JSON 不可凭空补 CE' '脚本 1'
Write-Utf8NoBom $jsForNew '{"read":{"CE":[0],"specifiedblock":[10,11]}}'
$pMixScope = $engine::AnalyzeMany($exJs, (New-UblEntryList ([string[]]@($jsForNew, '2-3'))), (New-UblStrList @($jsonOnlyNew)))
Assert-True ($pMixScope.Changes.Count -eq 2 -and $pMixScope.TotalAdded -eq 4) 'JSON 可写入数据中已观测的 Die 组合'

# 混合多文件来源同名不同目录 & 第二来源过期/删除识别
$multiDir = Join-Path $run 'multi_files'
[void][IO.Directory]::CreateDirectory((Join-Path $multiDir '1'))
[void][IO.Directory]::CreateDirectory((Join-Path $multiDir '2'))
$inMulti = Join-Path $multiDir 'input.xlsx'; Write-Bytes $inMulti (New-UblRawBook)
$j1p = Join-Path $multiDir '1\test.json'; $j2p = Join-Path $multiDir '2\test.json'
Write-Utf8NoBom $j1p '{"read":{"CE":[0],"specifiedblock":[1]}}'
Write-Utf8NoBom $j2p '{"read":{"CE":[0],"specifiedblock":[2]}}'
$pSameName = $engine::AnalyzeMany($inMulti, (New-UblEntryList ([string[]]@($j1p, '1', $j2p, '2'))), (New-UblStrList @()))
Assert-True ($pSameName.Changes.Count -eq 2 -and $pSameName.Jobs[0].Path -ne $pSameName.Jobs[1].Path) '不同目录同名脚本按完整路径区分'
Assert-ValidationError { $engine::AnalyzeMany($inMulti, (New-UblEntryList ([string[]]@($j1p, '1', $j2p, ''))), (New-UblStrList @())) } '批量脚本错误整体拦截并指明第 2 个脚本' '脚本 2（test\.json）'
$pTwo = $engine::AnalyzeMany($inMulti, (New-UblEntryList ([string[]]@($j1p, '1', $j2p, '2'))), (New-UblStrList @()))
$outTwo = Join-Path $multiDir 'result.xlsx'
Invoke-UblExportPlan $pTwo $outTwo
$twoBytes = [Convert]::ToBase64String([IO.File]::ReadAllBytes($outTwo))
Write-Utf8NoBom $j2p '{}'
Assert-ValidationError { Invoke-UblExportPlan $pTwo $outTwo } '第二个脚本修改后导出拒绝' 'test\.json.*预览后已修改'
Assert-True ([Convert]::ToBase64String([IO.File]::ReadAllBytes($outTwo)) -eq $twoBytes) '第二来源过期失败保留旧结果'
Remove-Item -LiteralPath $j2p -Force
Assert-ValidationError { Invoke-UblExportPlan $pTwo $outTwo } '第二个脚本删除后导出拒绝' 'test\.json.*无法读取'

# ---------------- 6. 分色开关、20 色循环与来源优先级 ----------------
$csDir = Join-Path $run 'color_switch'
$aJ = Join-Path $csDir 'A.json'; $bJ = Join-Path $csDir 'B.json'
Write-Utf8NoBom $aJ '{"read":{"CE":[0],"specifiedblock":[1,2,60]}}'
Write-Utf8NoBom $bJ '{"read":{"CE":[0],"specifiedblock":[2,3]}}'
foreach ($pairStr in @('run1:2,4,5', 'run2:5,6')) {
    $pp = $pairStr -split ':'
    foreach ($blk in ($pp[1] -split ',')) {
        $p = Join-Path $csDir ($pp[0] + "\Die_1\CE_0 B_$blk.csv")
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $p)); [IO.File]::WriteAllBytes($p, [byte[]]@())
    }
}
$palette = $engine::Palette
for ($swIdx = 0; $swIdx -lt 4; $swIdx++) {
    $csFlag = ($swIdx -eq 1 -or $swIdx -eq 3)
    $cpFlag = ($swIdx -ge 2)
    [string[]]$expGroups = @()
    switch ($swIdx) {
        0 { $expGroups = [string[]]@('1,2,3,4,5,6') }
        1 { $expGroups = [string[]]@('1,2', '3', '4,5,6') }
        2 { $expGroups = [string[]]@('2,4,5', '6', '1,3') }
        3 { $expGroups = [string[]]@('1,2', '3', '4,5', '6') }
    }
    $pSw = $engine::AnalyzeMany((Join-Path $ioDir 'input.xlsx'), (New-UblEntryList ([string[]]@($aJ, '1', $bJ, '1'))), (New-UblStrList @((Join-Path $csDir 'run1'), (Join-Path $csDir 'run2'))), $csFlag, $cpFlag)
    $setsOk = ($pSw.ColorGroups.Count -eq $expGroups.Count)
    if ($setsOk) {
        for ($i = 0; $i -lt $expGroups.Count; $i++) {
            $set = $pSw.ColorGroups[$i].Blocks[(New-Object Workbench.UsedBlocks.CeDieKey(0, 1))]
            $expectedLongs = [long[]]@($expGroups[$i] -split ',' | ForEach-Object { [long]$_ })
            if (-not $set.SetEquals($expectedLongs) -or $pSw.ColorGroups[$i].Color -ne ('FF' + $palette[$i])) { $setsOk = $false }
        }
    }
    Assert-True $setsOk "分色开关组合 #$swIdx 来源归属与颜色顺序"
}

# 20 色用满后循环，保存游标与空批次不推进
$wbCy = Read-UblWb (New-UblRawBook)
$jobs21 = New-Object 'System.Collections.Generic.List[Workbench.UsedBlocks.UsedBlockScriptJob]'
for ($i = 0; $i -lt 21; $i++) {
    $bNum = $(if ($i -eq 20) { 21 } else { $i }) # block 0..20 plus extra 21; note 20 distinct keys first 20 then 21st group from new block
    if ($i -eq 0) { $bNum = 1000 } # ensure all added distinct from original 60,62,99,80,81
    $jobs21.Add((Get-UblJob ('{"read":{"CE":[0],"specifiedblock":[' + (1000 + $i) + ']}}') ([long[]]@(1))))
}
$pCy = Invoke-UblPlan $wbCy ($jobs21.ToArray()) $true $false
$cyColorsOk = ($pCy.ColorGroups.Count -eq 21)
for ($i = 0; $i -lt 21; $i++) { if ($pCy.ColorGroups[$i].Color -ne ('FF' + $palette[$i % 20])) { $cyColorsOk = $false } }
$wbCyOut = Read-UblWb ($engine::ExportBytes($pCy))
Assert-True ($cyColorsOk -and $wbCyOut.LastColor -eq $palette[0]) '单批 21 组标色第 21 组循环回首色且游标落盘'
$pNoopCy = Invoke-UblPlan $wbCyOut ($jobs21.ToArray()) $true $false
$wbAfterNoop = Read-UblWb ($engine::ExportBytes($pNoopCy))
Assert-True ($pNoopCy.ColorGroups.Count -eq 0 -and $wbAfterNoop.LastColor -eq $palette[0]) '零新增批次不改变颜色游标'
$pNext1 = Invoke-UblPlan $wbAfterNoop @((Get-UblJob '{"read":{"CE":[0],"specifiedblock":[2001]}}' ([long[]]@(1)))) $false $false
Assert-True ($pNext1.HighlightColor -eq ('FF' + $palette[1])) '下次单来源批次从游标后一位继续分配'

# 来源目录归属变化校验与嵌套优先级
$mvDirA = Join-Path $csDir 'mvA\Die_1'; $mvDirB = Join-Path $csDir 'mvB\Die_1'
[void][IO.Directory]::CreateDirectory($mvDirA); [void][IO.Directory]::CreateDirectory($mvDirB)
[IO.File]::WriteAllBytes((Join-Path $mvDirA 'CE_0 B_10.csv'), [byte[]]@())
[IO.File]::WriteAllBytes((Join-Path $mvDirA 'CE_0 B_11.csv'), [byte[]]@())
[IO.File]::WriteAllBytes((Join-Path $mvDirB 'CE_0 B_12.csv'), [byte[]]@())
$exMv = Join-Path $csDir 'mv.xlsx'; Write-Bytes $exMv (New-UblRawBook)
$pMvSplit = $engine::AnalyzeMany($exMv, (New-UblEntryList ([string[]]@())), (New-UblStrList @((Join-Path $csDir 'mvA'), (Join-Path $csDir 'mvB'))), $false, $true)
$pMvShared = $engine::AnalyzeMany($exMv, (New-UblEntryList ([string[]]@())), (New-UblStrList @((Join-Path $csDir 'mvA'), (Join-Path $csDir 'mvB'))), $false, $false)
Move-Item -LiteralPath (Join-Path $mvDirA 'CE_0 B_10.csv') -Destination (Join-Path $mvDirB 'CE_0 B_10.csv') -Force
$outMv = Join-Path $csDir 'mv_out.xlsx'
Assert-ValidationError { Invoke-UblExportPlan $pMvSplit $outMv } '开启目录分色后块归属变化拒绝导出' '来源目录'
Invoke-UblExportPlan $pMvShared $outMv
Assert-True ([IO.File]::Exists($outMv)) '未开启目录分色时并集不变则允许导出'

$spRoot = Join-Path $run 'sp_paths\Data'
$innerSp = Join-Path $spRoot 'Die_40\run\stage'
$runSp = Join-Path $spRoot 'Die_40\run'
[void][IO.Directory]::CreateDirectory($innerSp)
[IO.File]::WriteAllBytes((Join-Path $runSp '..\CE_0 B_8.csv'), [byte[]]@())
# Write exact paths without .. for canonical full path consistency
[IO.File]::WriteAllBytes((Join-Path (Join-Path $spRoot 'Die_40') 'CE_0 B_8.csv'), [byte[]]@())
[IO.File]::WriteAllBytes((Join-Path $runSp 'CE_1 B_9.csv'), [byte[]]@())
[IO.File]::WriteAllBytes((Join-Path $innerSp 'CE_0 B_7.csv'), [byte[]]@())
$innerResolved = [IO.Path]::GetFullPath($innerSp)
$spResolved = [IO.Path]::GetFullPath($spRoot)
$runResolved = [IO.Path]::GetFullPath($runSp)
$scanChildFirst = $engine::ScanDataSources((New-UblStrList @($innerResolved, $spResolved, $runResolved, $innerResolved)))
Assert-True ($scanChildFirst.CsvCount -eq 3 -and $scanChildFirst.MatchedCount -eq 3 -and $scanChildFirst.Paths.Count -eq 1 -and $scanChildFirst.Paths[0] -eq $spResolved -and
    $scanChildFirst.SourcePaths.Count -eq 3 -and $scanChildFirst.SourceTargets[$innerResolved].Count -eq 1 -and $scanChildFirst.SourceTargets[$runResolved].Count -eq 0) '嵌套选择首个优先来源归属与 paths 根去重'
$scanParentFirst = $engine::ScanDataSources((New-UblStrList @($spResolved, $innerResolved)))
$parentTargets = $scanParentFirst.SourceTargets[$spResolved]
Assert-True ($parentTargets.Count -eq 2 -and $parentTargets[(New-Object Workbench.UsedBlocks.CeDieKey(0, 40))].SetEquals([long[]]@(7, 8)) -and $parentTargets[(New-Object Workbench.UsedBlocks.CeDieKey(1, 40))].SetEquals([long[]]@(9)) -and $scanParentFirst.SourceTargets[$innerResolved].Count -eq 0 -and $scanParentFirst.CsvCount -eq 3) '父目录先选时归属父来源'

# ---------------- 7. 文件/OOXML 限制与结构错误 ----------------
$xlsPath = Join-Path $run 'legacy.xls'; Write-Bytes $xlsPath (New-UblRawBook)
Assert-ValidationError { $engine::AnalyzeMany($xlsPath, (New-UblEntryList ([string[]]@())), (New-UblStrList @($validSub))) } '.xls 扩展名拒绝'
$bigFile = Join-Path $run 'big.xlsx'
$fsBig = [IO.File]::Open($bigFile, [IO.FileMode]::Create); $fsBig.SetLength(65MB); $fsBig.Close()
$jDummy = New-UblEntryList ([string[]]@($ioScript, '1'))
# Rewrite a valid script for extension check later; big file checked before scripts so any entries list works
Assert-ValidationError { $engine::AnalyzeMany($bigFile, $jDummy, (New-UblStrList @())) } '超过 64 MiB 的 Excel 拒绝'
$partsDtd = Expand-UblParts $script:Raw
$partsDtd['xl/styles.xml'] = [Text.Encoding]::UTF8.GetBytes("<!DOCTYPE foo><styleSheet xmlns=`"$script:NsMain`"/>")
$dtdBook = Pack-UblParts $partsDtd
Assert-ValidationError { Read-UblWb $dtdBook } 'XML DOCTYPE/实体定义拒绝' '实体定义'

# 重复 zip 部件
$dupMs = New-Object System.IO.MemoryStream
$dupZip = [System.IO.Compression.ZipArchive]::new($dupMs, [System.IO.Compression.ZipArchiveMode]::Create, $true)
[void]$dupZip.CreateEntry('a.xml'); [void]$dupZip.CreateEntry('a.xml')
$dupZip.Dispose(); $dupBytes = $dupMs.ToArray(); $dupMs.Dispose()
# Pad with required entries so duplicate check runs first
$dupParts = Expand-UblParts (New-UblRawBook)
$dupMs2 = New-Object System.IO.MemoryStream
$zip2 = [System.IO.Compression.ZipArchive]::new($dupMs2, [System.IO.Compression.ZipArchiveMode]::Create, $true)
foreach ($k in $dupParts.Keys) {
    $e = $zip2.CreateEntry($k); $st = $e.Open(); $b = [byte[]]$dupParts[$k]; $st.Write($b, 0, $b.Length); $st.Dispose()
}
$edup = $zip2.CreateEntry('[Content_Types].xml'); $sDup = $edup.Open(); $bDup = [byte[]]$dupParts['[Content_Types].xml']; $sDup.Write($bDup, 0, $bDup.Length); $sDup.Dispose()
$zip2.Dispose(); $dupZipBytes = $dupMs2.ToArray(); $dupMs2.Dispose()
Assert-ValidationError { Read-UblWb $dupZipBytes } 'ZIP 内重复部件名拒绝' '重复部件'

# 仅小写 ce0 sheet 不匹配（大小写敏感）
$partsLower = Expand-UblParts (New-UblRawBook)
$partsLower['xl/workbook.xml'] = [Text.Encoding]::UTF8.GetBytes(([Text.Encoding]::UTF8.GetString($partsLower['xl/workbook.xml'])).Replace('name="CE0"', 'name="ce0"').Replace('name="CE1"', 'name="ce1"'))
Assert-ValidationError { Read-UblWb (Pack-UblParts $partsLower) } 'sheet 名大小写敏感仅识别 CE 大写前缀' '形如 CE0'

# ---------------- 8. 异步 API、取消与 COM 多选目录对话框自检 ----------------
$asyncScript = Join-Path $run 'async_s.json'; Write-Utf8NoBom $asyncScript '{"read":{"CE":[0],"specifiedblock":[1]}}'
$asyncExcel = Join-Path $run 'async_in.xlsx'; Write-Bytes $asyncExcel (New-UblRawBook)
$ctsAsync = New-Object System.Threading.CancellationTokenSource
$taskA = $engine::AnalyzeManyAsync($asyncExcel, (New-UblEntryList ([string[]]@($asyncScript, '1'))), (New-UblStrList @()), $false, $false, $ctsAsync.Token)
[void]$taskA.Wait(20000)
Assert-True ($taskA.Status -eq [System.Threading.Tasks.TaskStatus]::RanToCompletion -and $taskA.Result.Changes.Count -eq 1) 'AnalyzeManyAsync 后台 Task 返回 Plan 对象引用'
$asyncOut = Join-Path $run 'async_out.xlsx'
$taskE = $engine::ExportPlanAsync($taskA.Result, $asyncOut, $ctsAsync.Token)
[void]$taskE.Wait(20000)
Assert-True ($taskE.Status -eq [System.Threading.Tasks.TaskStatus]::RanToCompletion -and [IO.File]::Exists($asyncOut) -and $taskE.Result -eq [IO.Path]::GetFullPath($asyncOut)) 'ExportPlanAsync 后台导出成功'
Assert-True ($taskA.Result.CaseRows.Count -eq 1 -and $taskA.Result.CaseRows[0].Blocks -eq '1') '后台任务已生成预览 case 行'
$ctsAsync.Dispose()

$ctsCancel = New-Object System.Threading.CancellationTokenSource
$ctsCancel.Cancel()
$cancelThrew = $false
try { $engine::ScanDataSources((New-UblStrList @($validSub)), $ctsCancel.Token) | Out-Null } catch {
    $ex = Get-InnerException $_
    if ($ex -is [System.OperationCanceledException]) { $cancelThrew = $true }
}
Assert-True $cancelThrew '预取消 CancellationToken 立即中止目录扫描'
$cancelledAnalyze = $engine::AnalyzeManyAsync($asyncExcel, (New-UblEntryList ([string[]]@($asyncScript, '1'))), (New-UblStrList @()), $false, $false, $ctsCancel.Token)
$cancelledDrop = $engine::FilterDropAsync([string[]]@($asyncExcel), 'dropExcel', $ctsCancel.Token)
Assert-True ($cancelledAnalyze.IsCanceled -and $cancelledDrop.IsCanceled) '预取消阻止分析与拖入检查'
$ctsCancel.Dispose()

# COM 多选目录对话框配置（flags + SetTitle + SetFolder）在 STA 与非 STA 均不崩溃且选项包含多选文件夹标志
$dlgFlagsDefault = [Workbench.UsedBlocks.UsedBlockFolderPicker]::VerifyDialogConfiguration($validSub)
Assert-True (($dlgFlagsDefault -band 0x268) -eq 0x268) 'FolderDialog 在当前进程 COM 槽位与标志配置自检'
$dlgFlagsSta = [Workbench.UsedBlocks.UsedBlockFolderPicker]::VerifyDialogConfigurationSta($validSub)
Assert-True (($dlgFlagsSta -band 0x268) -eq 0x268) 'FolderDialog 在专用 STA 线程套间 COM 配置自检'

if ($Stress) {
    # 大批量只测计划和正在生成工作表时的取消，另用较小批次完整写入并回读。
    $budgetJson = Join-Path $run 'budget.json'
    Write-Utf8NoBom $budgetJson '{"read":{"CE":[0],"specifiedblock":["1-524288"]}}'
    $duplicateEntries = New-UblEntryList ([string[]]@($budgetJson, '1', $budgetJson, '1'))
    Assert-ValidationError { $engine::AnalyzeMany($asyncExcel, $duplicateEntries, (New-UblStrList @())) } '跨脚本展开总量受限，即使请求重复' '分批处理'
    $mergedLimit = Get-UblJob '{"read":{"CE":[0],"specifiedblock":["101-524387"]}}' @(1,2)
    Assert-ValidationError { Invoke-UblPlan $wbm @($mergedLimit) } '请求未超量但合入已有 Block 后超过预算' '分批处理'
    $mergedLimit = $null
    $stressDir = Join-Path $run 'stress'
    foreach ($die in 1..32) { Write-Bytes (Join-Path $stressDir "Die_$die\CE_0 B_1.csv") ([byte[]]@()) }
    $stressJson = Join-Path $stressDir 'input.json'
    Write-Utf8NoBom $stressJson '{"read":{"CE":[0],"specifiedblock":["1-20000"]}}'
    $entries = New-UblEntryList ([string[]]@($stressJson, '1-32'))
    $paths = New-UblStrList @($stressDir)
    $heap = [GC]::GetTotalMemory($true)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $large = $engine::AnalyzeMany($asyncExcel, $entries, $paths)
    $timer.Stop()
    $delta = [Math]::Round(([GC]::GetTotalMemory($true) - $heap) / 1MB, 2)
    Write-Output "Stress plan: 32 x 20000, elapsedMs=$($timer.ElapsedMilliseconds) retainedMiB=$delta"
    Assert-True ($large.Changes.Count -eq 32 -and $large.TotalAdded -eq 639997 -and $large.TotalOverlap -eq 3 -and $large.ColorGroups[0].Count -eq 639997) '64 万条合并与去重标色一致'
    $stressOut = Join-Path $stressDir 'out.xlsx'
    Write-Bytes $stressOut $ioInputOrigBytes
    $cancel = [Threading.CancellationTokenSource]::new()
    $progress = [Workbench.UsedBlocks.UsedBlockProgress]::new()
    try {
        $writing = $engine::ExportPlanAsync($large, $stressOut, $cancel.Token, $progress)
        $deadline = [datetime]::UtcNow.AddSeconds(30)
        while (-not $writing.IsCompleted -and $progress.Message -notlike '*工作表*' -and [datetime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 5 }
        $stage = $progress.Message
        $cancel.Cancel()
        try { [void]$writing.Wait(30000) } catch { if (-not $writing.IsCanceled) { throw } }
        Assert-True ($stage -like '*工作表*' -and $writing.IsCanceled) '工作表生成期间响应取消' $stage
        Assert-True ([Convert]::ToBase64String([IO.File]::ReadAllBytes($stressOut)) -ceq [Convert]::ToBase64String($ioInputOrigBytes) -and @(Get-ChildItem -LiteralPath $stressDir -Filter '.used_blocks_*.tmp').Count -eq 0) '中途取消保留旧目标且无临时文件'
    } finally { $cancel.Dispose() }
    Write-Utf8NoBom $stressJson '{"read":{"CE":[0],"specifiedblock":["1-2000"]}}'
    $small = $engine::AnalyzeMany($asyncExcel, (New-UblEntryList ([string[]]@($stressJson,'1-4'))), (New-UblStrList @($stressDir)), $true, $true)
    Invoke-UblExportPlan $small $stressOut
    $roundTrip = Read-UblWb ([IO.File]::ReadAllBytes($stressOut))
    Assert-True ($roundTrip.Sheets[0].ColumnsByDie[4].Blocks.Count -eq 2000 -and $roundTrip.Sheets[0].ColumnsByDie[32].Blocks.Count -eq 1 -and $small.TotalAdded -eq 8025) '取消后重试可完整导出多来源并回读'
}
# ---------------- 9. session 来源请求与空 specifiedblock 适配 ----------------
$mixJson = '{"root":{"ok":{"CE":[0],"specifiedblock":["5-6"]},"notFixed":{"CE":[0],"specifiedblock":[]}}}'
$sMixJson = $engine::ReadScript([Text.Encoding]::UTF8.GetBytes($mixJson))
Assert-True ($sMixJson.Cases.Count -eq 1 -and $sMixJson.Ignored.Count -eq 1 -and $sMixJson.Ignored[0].Reason -match '非固定选块') '空 specifiedblock 跳过但保留同文件有效 case'

$fbRoot = Join-Path $run 'fallback_session_dir'
[void][IO.Directory]::CreateDirectory((Join-Path $fbRoot 'nested'))
[IO.File]::WriteAllBytes((Join-Path $fbRoot 'session888.dat'), [Text.Encoding]::UTF8.GetBytes("<Die     > 33`r`n"))
[IO.File]::WriteAllBytes((Join-Path $fbRoot 'session999.dat'), [byte[]]@(1))
[IO.File]::WriteAllBytes((Join-Path $fbRoot 'other.dat'), [byte[]]@(1))
[IO.File]::WriteAllBytes((Join-Path $fbRoot 'nested\CE_0 B_40.csv'), [byte[]]@(1))
[IO.File]::WriteAllBytes((Join-Path $fbRoot 'nested\CE_1 B_41.csv'), [byte[]]@(1))
$reqList = New-Object 'System.Collections.Generic.List[Workbench.UsedBlocks.UsedBlockScanRequest]'
$reqList.Add([Workbench.UsedBlocks.UsedBlockScanRequest]::new($fbRoot, [long]33))
$fbScan = $engine::ScanDataSources($reqList, [System.Threading.CancellationToken]::None)
$k0 = [Workbench.UsedBlocks.CeDieKey]::new(0, 33)
$k1 = [Workbench.UsedBlocks.CeDieKey]::new(1, 33)
Assert-True ($fbScan.MatchedCount -eq 2 -and $fbScan.Targets.ContainsKey($k0) -and $fbScan.Targets[$k0].Contains(40) -and $fbScan.Targets[$k1].Contains(41)) '无 Die_ 目录名时按 FallbackDie 归属根及子目录 CSV'
$fbExcel = Join-Path $run 'fb_in.xlsx'; Write-Bytes $fbExcel (New-UblRawBook)
$fbJobs = New-UblEntryList ([string[]]@())
$fbPlan = $engine::AnalyzeMany($fbExcel, $fbJobs, $reqList, $false, $false, [System.Threading.CancellationToken]::None)
$fbOut = Join-Path $run 'fb_out.xlsx'
Invoke-UblExportPlan $fbPlan $fbOut
$fbOutWb = Read-UblWb ([IO.File]::ReadAllBytes($fbOut))
Assert-True ($fbOutWb.Sheets[0].ColumnsByDie[33].Blocks.SetEquals([long[]]@(40)) -and $fbOutWb.Sheets[1].ColumnsByDie[33].Blocks.SetEquals([long[]]@(41))) 'FallbackDie 来源导出通过导出前重扫校验'

$sessFound = @($engine::FindSessionFiles($fbRoot))
Assert-True ($sessFound.Count -eq 2 -and $sessFound -contains (Join-Path $fbRoot 'session888.dat')) '递归查找 session*.dat 不混入其他 dat'
Assert-ValidationError { $engine::FindSessionFiles((Join-Path $run 'no_such_dir')) } '递归查找不存在目录报错'
Assert-True ([Workbench.UsedBlocks.UsedBlockUiBuilder]::GuessJsonDies('E:\Json\SLC EPR - SLC PE 15SB Die64.json') -eq '64' -and [Workbench.UsedBlocks.UsedBlockUiBuilder]::GuessJsonDies('E:\plain\Die_7\s.json') -eq '7' -and [Workbench.UsedBlocks.UsedBlockUiBuilder]::GuessJsonDies('E:\Json\foo.json') -eq '') 'JSON 文件名与目录自动预填 Die 规则'

$summary = @($script:Failures | ForEach-Object { $_ })
[IO.File]::WriteAllText((Join-Path $run 'results.json'), (@{ Pass = $script:Pass; Fail = $script:Fail; Failures = $summary } | ConvertTo-Json -Depth 4), $utf8NoBom)
Write-Output "UsedBlock core tests: PASS=$($script:Pass) FAIL=$($script:Fail)"
Write-Output "Evidence: $run"
if ($script:Fail -gt 0) { exit 1 }
exit 0
