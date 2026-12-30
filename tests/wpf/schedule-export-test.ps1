# 独立编译排期导出并检查 OOXML、图片、边界与原子替换，不依赖 Office。
param([string]$Repo = '')

$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot) }
Add-Type -AssemblyName WindowsBase, PresentationCore, PresentationFramework, System.IO.Compression, System.Xaml
$refs = @(
    [System.Uri].Assembly.Location, [System.Linq.Enumerable].Assembly.Location,
    [System.Xml.XmlWriter].Assembly.Location, [System.IO.Compression.ZipArchive].Assembly.Location,
    [System.Windows.Point].Assembly.Location, [System.Windows.Media.Color].Assembly.Location,
    [System.Windows.Window].Assembly.Location, [System.Xaml.XamlObjectWriter].Assembly.Location
)
Add-Type -Path @((Join-Path $Repo 'src\Workbench.Schedule\ScheduleModel.cs'), (Join-Path $Repo 'src\Workbench.Schedule\ScheduleExport.cs')) -ReferencedAssemblies $refs

$script:Pass = 0
$script:Failures = [Collections.Generic.List[string]]::new()
function Assert-True($value, [string]$name) {
    if ($value) { $script:Pass++ } else { $script:Failures.Add($name) }
}
function Throws([scriptblock]$action, [string]$contains) {
    try { & $action; return $false } catch { return $_.Exception.ToString().Contains($contains) }
}
function New-Row([string]$name, [string]$color, [datetime]$start, [datetime]$end, [datetime[]]$dates, [string]$note = '') {
    $row = [Workbench.Schedule.ScheduleRow]::new()
    $row.Name = $name; $row.Color = $color; $row.Note = $note; $row.Days = $dates.Count
    $item = [Workbench.Schedule.ScheduledRow]::new()
    $item.Row = $row; $item.Start = $start; $item.End = $end; $item.Dates = $dates
    return $item
}
function Read-Part([string]$path, [string]$name) {
    $stream = [IO.File]::OpenRead($path)
    try {
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read)
        try {
            $entry = $zip.GetEntry($name)
            if (-not $entry) { throw "缺少工作簿部件：$name" }
            $reader = [IO.StreamReader]::new($entry.Open(), [Text.Encoding]::UTF8, $true)
            try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
}
function Get-Ns([xml]$doc) {
    $n = [Xml.XmlNamespaceManager]::new($doc.NameTable)
    $n.AddNamespace('m', 'http://schemas.openxmlformats.org/spreadsheetml/2006/main')
    return ,$n
}
function Cell([xml]$doc, $ns, [string]$address) { return $doc.SelectSingleNode("//m:c[@r='$address']", $ns) }
function Color-At([xml]$styles, $ns, [int]$styleIndex) {
    $xf = $styles.SelectNodes('/m:styleSheet/m:cellXfs/m:xf', $ns)[$styleIndex]
    $fill = $styles.SelectNodes('/m:styleSheet/m:fills/m:fill', $ns)[[int]$xf.GetAttribute('fillId')]
    $fg = $fill.SelectSingleNode('m:patternFill/m:fgColor', $ns)
    if ($fg) { return $fg.GetAttribute('rgb') }
    return ''
}
function Read-Pixel($bitmap, [int]$x, [int]$y) {
    $bytes = [byte[]]::new(4)
    $bitmap.CopyPixels([Windows.Int32Rect]::new($x, $y, 1, 1), $bytes, 4, 0)
    return ,$bytes
}

$run = Join-Path ([IO.Path]::GetTempPath()) ('schedule-export-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($run)
try {
    $plan = [Workbench.Schedule.SchedulePlan]::new()
    $plan.Name = '=项目 <一> & 二'; $plan.Start = [datetime]'2026-01-29'; $plan.SkipWeekends = $true
    $plan.DaysOff.Add([datetime]'2026-01-30'); $plan.DaysOff.Add([datetime]'2026-02-03')
    $plan.WorkDays.Add([datetime]'2026-02-01')
    $one = New-Row '=SUM(1,2)' '#D45533' ([datetime]'2026-01-30') ([datetime]'2026-02-02') ([datetime[]]@([datetime]'2026-01-30', [datetime]'2026-02-02')) '=HYPERLINK("https://example.invalid", "点击")'
    $two = New-Row '+第二项' '#2255CC' ([datetime]'2026-01-28') ([datetime]'2026-02-04') ([datetime[]]@([datetime]'2026-01-28', [datetime]'2026-01-31', [datetime]'2026-02-04'))
    $two.Row.Locked = $true
    $rows = [Workbench.Schedule.ScheduledRow[]]@($one, $two)
    $fullPath = Join-Path $run 'full.xlsx'; $compactPath = Join-Path $run 'compact.xlsx'; $pngPath = Join-Path $run 'chart.png'
    [Workbench.Schedule.ScheduleExport]::SaveExcel($plan, $rows, $fullPath, $false)
    [Workbench.Schedule.ScheduleExport]::SaveExcel($plan, $rows, $compactPath, $true)
    [xml]$book = Read-Part $fullPath 'xl/workbook.xml'; $bookNs = Get-Ns $book
    $names = @($book.SelectNodes('//m:sheets/m:sheet', $bookNs) | ForEach-Object { $_.GetAttribute('name') })
    Assert-True ($names.Count -eq 2 -and $names[0] -ceq '项目排期' -and $names[1] -ceq '排期明细') '双工作表名称'
    [xml]$sheet = Read-Part $fullPath 'xl/worksheets/sheet1.xml'; $ns = Get-Ns $sheet
    [xml]$details = Read-Part $fullPath 'xl/worksheets/sheet2.xml'; $dns = Get-Ns $details
    [xml]$styles = Read-Part $fullPath 'xl/styles.xml'; $sns = Get-Ns $styles
    $pane = $sheet.SelectSingleNode('//m:pane', $ns); $detailPane = $details.SelectSingleNode('//m:pane', $dns)
    Assert-True ($pane.GetAttribute('xSplit') -eq '1' -and $pane.GetAttribute('ySplit') -eq '3' -and $pane.GetAttribute('state') -eq 'frozen' -and $detailPane.GetAttribute('topLeftCell') -eq 'B2') '冻结名称列及表头'
    Assert-True ((Cell $sheet $ns 'A1').InnerText -ceq $plan.Name -and (Cell $sheet $ns 'B3').InnerText -eq '28' -and (Cell $sheet $ns 'I3').InnerText -eq '4') '日期范围覆盖项目起点、较早和较晚的实际排期'
    Assert-True ($sheet.SelectNodes('//m:mergeCell', $ns).Count -eq 3 -and (Cell $sheet $ns 'B1').InnerText -eq '2026年1月' -and (Cell $sheet $ns 'F1').InnerText -eq '2026年2月') '跨月表头合并'
    Assert-True ((Color-At $styles $sns ([int](Cell $sheet $ns 'D4').GetAttribute('s'))) -eq 'FFD45533' -and (Color-At $styles $sns ([int](Cell $sheet $ns 'E5').GetAttribute('s'))) -eq 'FF2255CC') '实际日期使用项目颜色'
    Assert-True ((Color-At $styles $sns ([int](Cell $sheet $ns 'H4').GetAttribute('s'))) -eq 'FFEDF2EF') '无安排的休息日背景'
    Assert-True ((Cell $details $dns 'A2').GetAttribute('t') -eq 'inlineStr' -and (Cell $details $dns 'A2').InnerText -ceq '=SUM(1,2)' -and (Cell $details $dns 'H2').InnerText -ceq $one.Row.Note -and $details.SelectNodes('//m:f', $dns).Count -eq 0 -and $sheet.SelectNodes('//m:f', $ns).Count -eq 0) '公式样文本按原样存为字符串'
    Assert-True ((Cell $details $dns 'B2').InnerText -eq '2026-01-30' -and (Cell $details $dns 'C2').InnerText -eq '2026-02-02' -and (Cell $details $dns 'I3').InnerText -eq '是') '排期明细包含结果与锁定状态'
    [xml]$compact = Read-Part $compactPath 'xl/worksheets/sheet1.xml'; $cns = Get-Ns $compact
    Assert-True ((Cell $compact $cns 'E3').InnerText -eq '31' -and (Cell $compact $cns 'F3').InnerText -eq '1' -and (Cell $compact $cns 'H3').InnerText -eq '4' -and $null -eq (Cell $compact $cns 'I3')) '紧凑视图保留有安排的休息日和调休工作日，只隐藏无安排休息日'

    $fullImage = [Workbench.Schedule.ScheduleExport]::Render($plan, $rows, $false)
    $compactImage = [Workbench.Schedule.ScheduleExport]::Render($plan, $rows, $true)
    Assert-True ($fullImage.IsFrozen -and $fullImage.PixelWidth -eq 644 -and $fullImage.PixelWidth - $compactImage.PixelWidth -eq 42 -and $fullImage.PixelHeight -gt 140) '复制图片已冻结且包含全部日期和项目'
    $corner = Read-Pixel $fullImage 0 0
    $colored = Read-Pixel $fullImage (24 + 260 + 3 * 42 + 21) ($fullImage.PixelHeight - 24 - 17)
    Assert-True ($corner[0] -eq 255 -and $corner[1] -eq 255 -and $corner[2] -eq 255 -and $corner[3] -eq 255 -and $colored[0] -eq 0xCC -and $colored[1] -eq 0x55 -and $colored[2] -eq 0x22) '图片白底与完整排期色块'
    [Workbench.Schedule.ScheduleExport]::SavePng($plan, $rows, $pngPath, $false)
    $pngStream = [IO.File]::OpenRead($pngPath)
    try {
        $decoder = [Windows.Media.Imaging.BitmapDecoder]::Create($pngStream, [Windows.Media.Imaging.BitmapCreateOptions]::None, [Windows.Media.Imaging.BitmapCacheOption]::OnLoad)
        Assert-True ($decoder.Frames[0].PixelWidth -eq $fullImage.PixelWidth -and $decoder.Frames[0].PixelHeight -eq $fullImage.PixelHeight) 'PNG 可解码且尺寸完整'
    } finally { $pngStream.Dispose() }
    $originalName = $one.Row.Name
    $one.Row.Name = '特别长的测试项目名称，需要完整显示并自动换行，保证导出图片不会截断项目名称。'
    $wrappedImage = [Workbench.Schedule.ScheduleExport]::Render($plan, $rows, $false)
    $one.Row.Name = $originalName
    Assert-True ($wrappedImage.PixelHeight -gt $fullImage.PixelHeight) '长项目名称自动换行并扩展图片高度'
    $emptyPlan = [Workbench.Schedule.SchedulePlan]::new(); $emptyPlan.Start = [datetime]'2026-01-31'
    $emptyRows = [Workbench.Schedule.ScheduledRow[]]@()
    $emptyImage = [Workbench.Schedule.ScheduleExport]::Render($emptyPlan, $emptyRows, $true)
    $emptyPath = Join-Path $run 'empty.xlsx'
    [Workbench.Schedule.ScheduleExport]::SaveExcel($emptyPlan, $emptyRows, $emptyPath, $true)
    [xml]$emptySheet = Read-Part $emptyPath 'xl/worksheets/sheet1.xml'; $emptyNs = Get-Ns $emptySheet
    Assert-True ($emptyImage.PixelWidth -eq 308 -and $emptySheet.SelectNodes('//m:row[@r="3"]/m:c', $emptyNs).Count -eq 0) '空排期和全隐藏休息日可导出'

    # 拒绝超长图片但允许导出同一排期的 Excel；错误时不破坏目标。
    $large = New-Row '超长' '#123456' ([datetime]'2026-01-01') ([datetime]'2028-01-01') ([datetime[]]@([datetime]'2026-01-01', [datetime]'2028-01-01'))
    $largeRows = [Workbench.Schedule.ScheduledRow[]]@($large)
    $largePlan = [Workbench.Schedule.SchedulePlan]::new(); $largePlan.Start = [datetime]'2026-01-01'
    $existing = Join-Path $run 'existing.png'; [IO.File]::WriteAllText($existing, 'old content', [Text.Encoding]::UTF8)
    Assert-True (Throws { [Workbench.Schedule.ScheduleExport]::SavePng($largePlan, $largeRows, $existing, $false) } '图片过大') '超长图片友好报错'
    Assert-True ([IO.File]::ReadAllText($existing, [Text.Encoding]::UTF8) -ceq 'old content') '图片失败保留旧文件'
    [Workbench.Schedule.ScheduleExport]::SaveExcel($largePlan, $largeRows, (Join-Path $run 'long.xlsx'), $false)
    Assert-True ([IO.File]::Exists((Join-Path $run 'long.xlsx'))) '超长图片仍可导出 Excel'
    $lockedPath = Join-Path $run 'locked.xlsx'; [IO.File]::WriteAllText($lockedPath, 'original', [Text.Encoding]::UTF8)
    $locked = [IO.FileStream]::new($lockedPath, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $failed = $false
    try { try { [Workbench.Schedule.ScheduleExport]::SaveExcel($plan, $rows, $lockedPath, $false) } catch { $failed = $true } } finally { $locked.Dispose() }
    Assert-True ($failed -and [IO.File]::ReadAllText($lockedPath, [Text.Encoding]::UTF8) -ceq 'original') '替换失败保留已有文件'
    Assert-True (@(Get-ChildItem -LiteralPath $run -Filter '.schedule-*.tmp').Count -eq 0) '失败清理临时文件'
    [Workbench.Schedule.ScheduleExport]::SaveExcel($plan, $rows, $lockedPath, $false)
    [xml]$replaced = Read-Part $lockedPath 'xl/workbook.xml'
    Assert-True ($replaced.DocumentElement.LocalName -eq 'workbook') '成功替换已有文件'

    $excess = [Workbench.Schedule.ScheduledRow[]]::new(501)
    for ($i = 0; $i -lt $excess.Length; $i++) { $excess[$i] = $one }
    Assert-True (Throws { [Workbench.Schedule.ScheduleExport]::Render($plan, $excess, $false) } '500 行') '行数上限'
    $tooLong = New-Row '超过上限' '#123456' ([datetime]'2026-01-01') ([datetime]'2036-01-09') ([datetime[]]@([datetime]'2026-01-01', [datetime]'2036-01-09'))
    Assert-True (Throws { [Workbench.Schedule.ScheduleExport]::SaveExcel($largePlan, [Workbench.Schedule.ScheduledRow[]]@($tooLong), (Join-Path $run 'bad.xlsx'), $false) } '3660 天') '日期范围上限'

    # 同时覆盖允许的最大行数和日期跨度，流式读取以免测试占用大量内存。
    $limitPlan = [Workbench.Schedule.SchedulePlan]::new(); $limitPlan.Start = [datetime]'2020-01-01'
    $limitEnd = $limitPlan.Start.AddDays(3659)
    $limitItem = New-Row '上限测试' '#4477CC' $limitPlan.Start $limitEnd ([datetime[]]@($limitPlan.Start, $limitEnd))
    $limitRows = [Workbench.Schedule.ScheduledRow[]]::new(500)
    for ($i = 0; $i -lt $limitRows.Length; $i++) { $limitRows[$i] = $limitItem }
    $limitPath = Join-Path $run 'limit.xlsx'
    [Workbench.Schedule.ScheduleExport]::SaveExcel($limitPlan, $limitRows, $limitPath, $false)
    $limitStream = [IO.File]::OpenRead($limitPath)
    try {
        $limitZip = [IO.Compression.ZipArchive]::new($limitStream, [IO.Compression.ZipArchiveMode]::Read)
        try {
            $reader = [Xml.XmlReader]::Create($limitZip.GetEntry('xl/worksheets/sheet1.xml').Open())
            $dimension = ''; $lastCell = ''
            try {
                while ($reader.Read()) {
                    if ($reader.NodeType -ne [Xml.XmlNodeType]::Element) { continue }
                    if ($reader.LocalName -eq 'dimension') { $dimension = $reader.GetAttribute('ref') }
                    elseif ($reader.LocalName -eq 'c') { $lastCell = $reader.GetAttribute('r') }
                }
            } finally { $reader.Dispose() }
        } finally { $limitZip.Dispose() }
    } finally { $limitStream.Dispose() }
    Assert-True ($dimension -ceq 'A1:EJU503' -and $lastCell -ceq 'EJU503') '500 行、3660 天的完整 Excel 导出'

    foreach ($failure in $script:Failures) { Write-Output "FAIL: $failure" }
    Write-Output "Schedule export tests: PASS=$script:Pass FAIL=$($script:Failures.Count)"
    if ($script:Failures.Count -gt 0) { exit 1 }
} finally {
    $resolvedRun = [IO.Path]::GetFullPath($run)
    $resolvedTemp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    if (-not $resolvedRun.StartsWith($resolvedTemp, [StringComparison]::OrdinalIgnoreCase) -or -not [IO.Path]::GetFileName($resolvedRun).StartsWith('schedule-export-', [StringComparison]::Ordinal)) {
        throw "拒绝清理非测试临时目录：$resolvedRun"
    }
    if ([IO.Directory]::Exists($resolvedRun)) { [IO.Directory]::Delete($resolvedRun, $true) }
}
