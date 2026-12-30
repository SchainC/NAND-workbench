# Block 清单（Used Block List）接入层；dot-source 后共享主脚本作用域。
# 核心计算在 Workbench.UsedBlocks.dll（纯 .NET、离线，无需 Python/Excel）；后台任务由 C# Task 执行，UI 线程仅做状态轮询。

function script:Ensure-WbUsedBlocksLibraryLoaded {
    Add-Type -AssemblyName System.Numerics -ErrorAction Stop
    Add-Type -AssemblyName System.IO.Compression -ErrorAction Stop
    Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction Stop
    if ('Workbench.UsedBlocks.UsedBlockEngine' -as [type]) { return }
    $dllPath = [System.IO.Path]::GetFullPath((Join-Path $script:WpfDir '..\lib\Workbench.UsedBlocks.dll'))
    if ([System.IO.File]::Exists($dllPath)) {
        Add-Type -Path $dllPath
        return
    }
    $srcDir = [System.IO.Path]::GetFullPath((Join-Path $script:WpfDir '..\..\src\Workbench.UsedBlocks'))
    if (-not [System.IO.Directory]::Exists($srcDir)) {
        throw "找不到 Block 清单组件：$dllPath（请先运行 tools\build-usedblocks-dll.ps1 编译）"
    }
    $fxDir = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    if (-not [System.IO.File]::Exists((Join-Path $fxDir 'mscorlib.dll'))) { $fxDir = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
    $refs = @('mscorlib.dll', 'System.dll', 'System.Core.dll', 'System.Xml.dll', 'System.Numerics.dll', 'System.IO.Compression.dll', 'System.IO.Compression.FileSystem.dll') |
        ForEach-Object { Join-Path $fxDir $_ }
    $files = @(Get-ChildItem -LiteralPath $srcDir -Filter '*.cs' -File | Sort-Object Name | ForEach-Object { $_.FullName })
    Add-Type -Path $files -ReferencedAssemblies $refs -ErrorAction Stop
}

function script:Get-WbUsedBlocksUiControl($Root, [string[]]$Names) {
    $ui = @{}
    $missing = @()
    foreach ($n in $Names) {
        $v = $Root.FindName($n)
        if ($null -eq $v) { $missing += $n } else { $ui[$n] = $v }
    }
    if ($missing.Count -gt 0) { throw ("PageUsedBlocks.xaml 缺少控件：" + ($missing -join '、')) }
    return $ui
}

function script:Initialize-WbUsedBlocksView($Root) {
    Ensure-WbUsedBlocksLibraryLoaded
    $names = @(
        'UsedBlocksRoot', 'UsedBlocksAdd', 'UsedBlocksMenuFiles', 'UsedBlocksMenuFolders', 'UsedBlocksMenuTree', 'UsedBlocksMenuJson',
        'UsedBlocksAnalyze', 'UsedBlocksExport', 'UsedBlocksExcelPath', 'UsedBlocksChooseExcel', 'UsedBlocksColorByPath', 'UsedBlocksColorByScript',
        'UsedBlocksDataTitle', 'UsedBlocksRemoveData', 'UsedBlocksClearData', 'UsedBlocksDataGrid', 'UsedBlocksDataEmpty',
        'UsedBlocksJsonTitle', 'UsedBlocksAddScripts', 'UsedBlocksRemoveScripts', 'UsedBlocksJobGrid', 'UsedBlocksJobsEmpty',
        'UsedBlocksResultTitle', 'UsedBlocksOpenOutput', 'UsedBlocksChangeGrid', 'UsedBlocksChangeDetail', 'UsedBlocksNotes',
        'UsedBlocksStatusText', 'UsedBlocksBusyBadge', 'UsedBlocksCancel'
    )
    $ui = Get-WbUsedBlocksUiControl $Root $names
    foreach ($n in $names) { $script:Ui[$n] = $ui[$n] }
    $aliasMap = @{
        Root = 'UsedBlocksRoot'; Add = 'UsedBlocksAdd'; Analyze = 'UsedBlocksAnalyze'; Export = 'UsedBlocksExport'
        ExcelPath = 'UsedBlocksExcelPath'; ChooseExcel = 'UsedBlocksChooseExcel'; ColorByPath = 'UsedBlocksColorByPath'; ColorByScript = 'UsedBlocksColorByScript'
        DataTitle = 'UsedBlocksDataTitle'; RemoveData = 'UsedBlocksRemoveData'; ClearData = 'UsedBlocksClearData'; DataGrid = 'UsedBlocksDataGrid'; DataEmpty = 'UsedBlocksDataEmpty'
        JsonTitle = 'UsedBlocksJsonTitle'; AddScripts = 'UsedBlocksAddScripts'; RemoveScripts = 'UsedBlocksRemoveScripts'; JobGrid = 'UsedBlocksJobGrid'; JobsEmpty = 'UsedBlocksJobsEmpty'
        ResultTitle = 'UsedBlocksResultTitle'; OpenOutput = 'UsedBlocksOpenOutput'; ChangeGrid = 'UsedBlocksChangeGrid'; ChangeDetail = 'UsedBlocksChangeDetail'
        Notes = 'UsedBlocksNotes'; StatusText = 'UsedBlocksStatusText'; BusyBadge = 'UsedBlocksBusyBadge'; Cancel = 'UsedBlocksCancel'
    }
    foreach ($shortKey in $aliasMap.Keys) { $ui[$shortKey] = $ui[$aliasMap[$shortKey]] }

    $pollTimer = New-Object System.Windows.Threading.DispatcherTimer
    $pollTimer.Interval = [TimeSpan]::FromMilliseconds(100)
    

    $script:UsedBlocks = @{
        Root              = $Root
        Ui                = $ui
        DataRows          = New-Object 'System.Collections.ObjectModel.ObservableCollection[Workbench.UsedBlocks.UsedBlockDataRow]'
        Jobs              = New-Object 'System.Collections.ObjectModel.ObservableCollection[Workbench.UsedBlocks.UsedBlockJobRow]'
        NextDataId        = 1
        NextJobId         = 1
        Plan              = $null
        Busy              = $false
        ActiveTask        = $null
        ActiveKind        = ''
        Cts               = $null
        Progress          = $null
        PollTimer         = $pollTimer
        OutputPath        = ''
        LastExportSummary = ''
        LastStatusError   = ''
        LastFolderDir     = ''
        InitialHelp       = "使用步骤`r`n1. 在上方选择测试前的原始 Excel (.xlsx)。`r`n2. 点左上「添加 session ▾」多选 session 文件或多选文件夹（也可直接把文件/文件夹拖进左侧列表）；JSON 脚本可选补充，双击右表 Die 列填范围。`r`n3. 点「解析并预览」，确认下方更新明细与右侧说明无误后点「导出 Excel」。`r`n`r`n" + [Workbench.UsedBlocks.UsedBlockEngine]::GetHelpText()
    }
    $script:UsedBlocks.Ui.DataGrid.ItemsSource = $script:UsedBlocks.DataRows
    $script:UsedBlocks.Ui.JobGrid.ItemsSource = $script:UsedBlocks.Jobs
}

function script:Get-WbUsedBlocksInitialDir([string]$Kind) {
    $st = $null
    if ($script:State -and $script:State.settings) { $st = $script:State.settings }
    if ($Kind -eq 'json') {
        foreach ($cand in @($st.lastJsonDir, $st.planRoot)) { if ($cand -and [System.IO.Directory]::Exists([string]$cand)) { return [string]$cand } }
        return ''
    }
    foreach ($cand in @($st.lastSessionDir, $st.logRoot)) {
        if ($cand -and [System.IO.Directory]::Exists([string]$cand)) { return [string]$cand }
    }
    if ($st.logRoots) {
        foreach ($cand in @($st.logRoots)) { if ($cand -and [System.IO.Directory]::Exists([string]$cand)) { return [string]$cand } }
    }
    return ''
}

function script:Save-WbUsedBlocksLastDir([string]$Path, [string]$Kind) {
    if ([string]::IsNullOrEmpty($Path)) { return }
    try {
        if ($script:State -and $script:State.settings) {
            if ($Kind -eq 'json') { $script:State.settings.lastJsonDir = $Path }
            else { $script:State.settings.lastSessionDir = $Path }
            if (Get-Command Save-State -ErrorAction SilentlyContinue) { Save-State }
        }
    } catch { }
}

function script:Compact-WbUsedBlocksValues($Values) {
    if ($null -eq $Values) { return '—' }
    $arr = [long[]]@($Values)
    return [Workbench.UsedBlocks.UsedBlockEngine]::Compact($arr)
}

function script:Get-WbUsedBlocksCanonicalDir([string]$Path) {
    $full = [System.IO.Path]::GetFullPath($Path)
    $root = [System.IO.Path]::GetPathRoot($full)
    while ($full.Length -gt $root.Length -and ($full.EndsWith('\') -or $full.EndsWith('/'))) { $full = $full.Substring(0, $full.Length - 1) }
    return $full
}

function script:Get-WbUsedBlocksDieFromFolderPath([string]$StartDir) {
    $walk = $StartDir
    while (-not [string]::IsNullOrEmpty($walk)) {
        $name = Split-Path -Leaf $walk
        $m = [regex]::Match($name, '^Die_([0-9]+)(?=\s|$)', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase -bor [System.Text.RegularExpressions.RegexOptions]::CultureInvariant)
        if ($m.Success) { return $m.Groups[1].Value }
        $parent = [System.IO.Path]::GetDirectoryName($walk)
        if ([string]::IsNullOrEmpty($parent) -or $parent -ieq $walk) { break }
        $walk = $parent
    }
    return $null
}

function script:Read-WbUsedBlocksHeaderDie([string]$SessionFile) {
    try {
        if (Get-Command Read-WbSessionHeader -ErrorAction SilentlyContinue) {
            $h = Read-WbSessionHeader -Path $SessionFile
            $d = ([string]$h.Die).Trim()
            $v = [long]0
            if ([long]::TryParse($d, [ref]$v) -and $v -ge 0) { return $v }
        }
    } catch { }
    # 共享读兜底：即使机台正在写入该 .dat 也不会占用锁
    try {
        $fs = [System.IO.FileStream]::new($SessionFile, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete))
        try {
            $buf = New-Object byte[] 32768
            $n = $fs.Read($buf, 0, $buf.Length)
            $txt = [Text.Encoding]::ASCII.GetString($buf, 0, $n)
            $m = [regex]::Match($txt, '(?m)^[ \t]*<Die[ \t]*>[ \t]*([0-9]+)')
            if ($m.Success) { return [long]$m.Groups[1].Value }
        } finally { $fs.Dispose() }
    } catch { }
    return $null
}

function script:Update-WbUsedBlocksCounts {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $u = $s.Ui
    $u.DataTitle.Text = "Session / 文件夹（共 $($s.DataRows.Count) 项）"
    $u.JsonTitle.Text = "JSON 脚本（共 $($s.Jobs.Count) 项）"
    $u.DataEmpty.Visibility = $(if ($s.DataRows.Count -eq 0) { 'Visible' } else { 'Collapsed' })
    $u.JobsEmpty.Visibility = $(if ($s.Jobs.Count -eq 0) { 'Visible' } else { 'Collapsed' })
}

function script:Set-WbUsedBlocksStatus([string]$Text) {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $s.Ui.StatusText.Text = $Text
    $s.Ui.StatusText.ToolTip = $Text
}

function script:Show-WbUsedBlocksInlineError([string]$Message) {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $s.LastStatusError = $Message
    $firstLine = ($Message -split "`r?`n" | Where-Object { $_ }) | Select-Object -First 1
    if ($firstLine.Length -gt 90) { $firstLine = $firstLine.Substring(0, 90) + '…' }
    Set-WbUsedBlocksStatus ("未完成：" + $firstLine)
    $s.Ui.Notes.Text = "处理未完成`r`n`r`n$Message`r`n`r`n" + $s.InitialHelp
    try { $s.Ui.Notes.ScrollToHome() } catch { }
}

function script:Reset-WbUsedBlocksPreview {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $u = $s.Ui
    $s.Plan = $null
    $u.Export.IsEnabled = $false
    $u.ResultTitle.Text = '更新明细（待解析）'
    $u.ChangeGrid.ItemsSource = $null
    $u.ChangeDetail.Text = '输入已改变，重新解析后查看新增 Block 范围。'
    $u.Notes.Text = $s.InitialHelp
    foreach ($row in $s.DataRows) { $row.CeSummary = '—'; $row.State = '待解析'; $row.DieText = $row.InitialDieText }
    foreach ($row in $s.Jobs) { $row.State = $(if ([string]::IsNullOrWhiteSpace($row.Dies)) { '请填 Die' } else { '待解析' }) }
    Update-WbUsedBlocksCounts
    Set-WbUsedBlocksStatus '点击「解析并预览」检查本次更新。'
}

function script:Set-WbUsedBlocksBusy([bool]$Busy) {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $s.Busy = $Busy
    $u = $s.Ui
    $enableInput = -not $Busy
    foreach ($c in @($u.Add, $u.ChooseExcel, $u.ColorByPath, $u.ColorByScript, $u.Analyze, $u.RemoveData, $u.ClearData, $u.AddScripts, $u.RemoveScripts)) {
        $c.IsEnabled = $enableInput
    }
    foreach ($mi in @($u.Add.ContextMenu.Items)) {
        if ($mi -is [System.Windows.Controls.MenuItem]) { $mi.IsEnabled = $enableInput }
    }
    $u.BusyBadge.Visibility = $(if ($Busy) { 'Visible' } else { 'Collapsed' })
    $u.Cancel.Visibility = $(if ($Busy) { 'Visible' } else { 'Collapsed' })
    $u.Cancel.IsEnabled = $Busy
    $u.Export.IsEnabled = ($enableInput -and $null -ne $s.Plan)
    $u.OpenOutput.IsEnabled = (-not [string]::IsNullOrEmpty($s.OutputPath))
}

function script:Add-WbUsedBlocksSessionFiles([string[]]$Paths) {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy -or $null -eq $Paths) { return }
    $existing = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($r in $s.DataRows) { [void]$existing.Add($r.ScanPath) }
    $toSelect = New-Object System.Collections.Generic.List[Workbench.UsedBlocks.UsedBlockDataRow]
    $added = 0; $dup = 0
    foreach ($p in $Paths) {
        if ([string]::IsNullOrWhiteSpace($p)) { continue }
        $full = [System.IO.Path]::GetFullPath($p.Trim().Trim('"'))
        if (-not [System.IO.File]::Exists($full)) { throw [Workbench.UsedBlocks.UsedBlockValidationException]::new("session 文件不存在：$full") }
        if (-not $full.ToLowerInvariant().EndsWith('.dat')) { throw [Workbench.UsedBlocks.UsedBlockValidationException]::new("请选择 session*.dat 文件，当前不是 .dat 文件：$full") }
        $scanDir = Get-WbUsedBlocksCanonicalDir (Split-Path -Parent $full)
        if (-not $existing.Add($scanDir)) {
            $dup++
            foreach ($r in $s.DataRows) { if ($r.ScanPath -ieq $scanDir) { $toSelect.Add($r); break } }
            continue
        }
        $dieFromPath = Get-WbUsedBlocksDieFromFolderPath $scanDir
        $dieText = ''; $fallback = $null
        if ($dieFromPath) {
            $dieText = [string]$dieFromPath
            $fallback = [long]$dieFromPath
        } else {
            $hd = Read-WbUsedBlocksHeaderDie $full
            if ($null -ne $hd) { $dieText = [string]$hd; $fallback = $hd }
        }
        $row = [Workbench.UsedBlocks.UsedBlockDataRow]::new([string]$s.NextDataId, 'session', $full, $scanDir, $fallback, $dieText)
        $s.NextDataId++
        $s.DataRows.Add($row)
        $toSelect.Add($row)
        $added++
    }
    for ($i = 0; $i -lt $s.DataRows.Count; $i++) { $s.DataRows[$i].Index = $i + 1 }
    if ($added -gt 0) { Reset-WbUsedBlocksPreview } else { Update-WbUsedBlocksCounts }
    $u = $s.Ui
    $u.DataGrid.SelectedItems.Clear()
    foreach ($r in $toSelect) { [void]$u.DataGrid.SelectedItems.Add($r) }
    if ($toSelect.Count -gt 0) { try { $u.DataGrid.ScrollIntoView($toSelect[$toSelect.Count - 1]) } catch { } }
    $msg = "已添加 $added 个 session 来源"
    if ($dup -gt 0) { $msg += "（跳过 $dup 个重复目录）" }
    Set-WbUsedBlocksStatus $msg + '。'
}

function script:Add-WbUsedBlocksFolders([string[]]$Paths) {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy -or $null -eq $Paths) { return }
    $existing = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($r in $s.DataRows) { [void]$existing.Add($r.ScanPath) }
    $toSelect = New-Object System.Collections.Generic.List[Workbench.UsedBlocks.UsedBlockDataRow]
    $added = 0; $dup = 0
    foreach ($p in $Paths) {
        if ([string]::IsNullOrWhiteSpace($p)) { continue }
        $scanDir = Get-WbUsedBlocksCanonicalDir ($p.Trim().Trim('"'))
        if (-not [System.IO.Directory]::Exists($scanDir)) { throw [Workbench.UsedBlocks.UsedBlockValidationException]::new("文件夹不存在：$scanDir") }
        if (-not $existing.Add($scanDir)) {
            $dup++
            foreach ($r in $s.DataRows) { if ($r.ScanPath -ieq $scanDir) { $toSelect.Add($r); break } }
            continue
        }
        $dieFromPath = Get-WbUsedBlocksDieFromFolderPath $scanDir
        $dieText = $(if ($dieFromPath) { $dieFromPath } else { '' })
        $row = [Workbench.UsedBlocks.UsedBlockDataRow]::new([string]$s.NextDataId, 'folder', $scanDir, $scanDir, $null, $dieText)
        $s.NextDataId++
        $s.DataRows.Add($row)
        $toSelect.Add($row)
        $added++
    }
    for ($i = 0; $i -lt $s.DataRows.Count; $i++) { $s.DataRows[$i].Index = $i + 1 }
    if ($added -gt 0) { Reset-WbUsedBlocksPreview } else { Update-WbUsedBlocksCounts }
    $u = $s.Ui
    $u.DataGrid.SelectedItems.Clear()
    foreach ($r in $toSelect) { [void]$u.DataGrid.SelectedItems.Add($r) }
    if ($toSelect.Count -gt 0) { try { $u.DataGrid.ScrollIntoView($toSelect[$toSelect.Count - 1]) } catch { } }
    $msg = "已添加 $added 个文件夹来源"
    if ($dup -gt 0) { $msg += "（跳过 $dup 个重复目录）" }
    Set-WbUsedBlocksStatus $msg + '。'
}

function script:Add-WbUsedBlocksDataPaths([string[]]$Paths) {
    Add-WbUsedBlocksFolders $Paths
}

function script:Remove-WbUsedBlocksDataSelection {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy) { return }
    $selected = @($s.Ui.DataGrid.SelectedItems)
    if ($selected.Count -eq 0) { return }
    foreach ($r in $selected) { [void]$s.DataRows.Remove($r) }
    for ($i = 0; $i -lt $s.DataRows.Count; $i++) { $s.DataRows[$i].Index = $i + 1 }
    Reset-WbUsedBlocksPreview
}

function script:Clear-WbUsedBlocksData {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy -or $s.DataRows.Count -eq 0) { return }
    $s.DataRows.Clear()
    Reset-WbUsedBlocksPreview
}

function script:Add-WbUsedBlocksScriptFiles([string[]]$Paths) {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy -or $null -eq $Paths) { return }
    $newRows = New-Object System.Collections.Generic.List[Workbench.UsedBlocks.UsedBlockJobRow]
    foreach ($p in $Paths) {
        if ([string]::IsNullOrWhiteSpace($p)) { continue }
        $full = [System.IO.Path]::GetFullPath($p.Trim().Trim('"'))
        if (-not [System.IO.File]::Exists($full)) { throw [Workbench.UsedBlocks.UsedBlockValidationException]::new("JSON 文件不存在：$full") }
        $row = [Workbench.UsedBlocks.UsedBlockJobRow]::new([string]$s.NextJobId, $full)
        $s.NextJobId++
        $guess = [Workbench.UsedBlocks.UsedBlockUiBuilder]::GuessJsonDies($full)
        if ($guess) { $row.Dies = $guess }
        $s.Jobs.Add($row)
        $newRows.Add($row)
    }
    if ($newRows.Count -eq 0) { return }
    for ($i = 0; $i -lt $s.Jobs.Count; $i++) { $s.Jobs[$i].Index = $i + 1 }
    Reset-WbUsedBlocksPreview
    $grid = $s.Ui.JobGrid
    $grid.SelectedItems.Clear()
    foreach ($r in $newRows) { [void]$grid.SelectedItems.Add($r) }
    try { $grid.ScrollIntoView($newRows[$newRows.Count - 1]) } catch { }
    if (-not $script:IsAutomatedRun) { [void]$grid.Focus() }
}

function script:Remove-WbUsedBlocksScriptsSelection {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy) { return }
    $selected = @($s.Ui.JobGrid.SelectedItems)
    if ($selected.Count -eq 0) { return }
    foreach ($row in $selected) { [void]$s.Jobs.Remove($row) }
    for ($i = 0; $i -lt $s.Jobs.Count; $i++) { $s.Jobs[$i].Index = $i + 1 }
    Reset-WbUsedBlocksPreview
}

function script:Set-WbUsedBlocksExcelPath([string]$Path) {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy) { return }
    $s.Ui.ExcelPath.Text = $Path
    Reset-WbUsedBlocksPreview
}

function script:Show-WbUsedBlocksChangeDetail {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $c = $s.Ui.ChangeGrid.SelectedItem
    if ($null -eq $s.Plan -or $null -eq $c) { return }
    $overlap = New-Object 'System.Collections.Generic.List[long]'
    foreach ($b in $c.Requested) { if ($c.Before.Contains($b)) { $overlap.Add($b) } }
    $s.Ui.ChangeDetail.Text = "CE$($c.Ce) / Die $($c.Die)  新增（$($c.Added.Count)）：$(Compact-WbUsedBlocksValues $c.Added)   已存在（$($overlap.Count)）：$(Compact-WbUsedBlocksValues $overlap)"
}

function script:Show-WbUsedBlocksPlan($Plan) {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $u = $s.Ui
    $s.Plan = $Plan
    $inv = [System.Globalization.CultureInfo]::InvariantCulture
    $scan = $Plan.DataScan

    foreach ($row in $s.DataRows) {
        $map = $null
        if ($scan -and $scan.SourceTargets.TryGetValue($row.ScanPath, [ref]$map)) {
            $total = [long]0
            $ces = New-Object 'System.Collections.Generic.HashSet[long]'
            $dies = New-Object 'System.Collections.Generic.HashSet[long]'
            foreach ($kv in $map.GetEnumerator()) {
                $total += $kv.Value.Count
                [void]$ces.Add($kv.Key.Ce)
                [void]$dies.Add($kv.Key.Die)
            }
            $ceArr = @($ces | Sort-Object)
            $dieArr = @($dies | Sort-Object)
            $row.DieText = $(if ($dieArr.Count -gt 0) { Compact-WbUsedBlocksValues $dieArr } else { $row.InitialDieText })
            $row.CeSummary = $(if ($ceArr.Count -gt 0) { ($ceArr -join ',') } else { '—' })
            $row.State = "$total 块"
        } else {
            $row.CeSummary = '—'
            $row.State = '0 块'
        }
    }

    for ($i = 0; $i -lt [Math]::Min($s.Jobs.Count, $Plan.Jobs.Count); $i++) {
        $cCnt = $Plan.Jobs[$i].Script.Cases.Count
        $ign = $Plan.Jobs[$i].Script.Ignored.Count
        $s.Jobs[$i].State = $(if ($ign -gt 0) { "$cCnt 个 case · 忽略 $ign" } else { "$cCnt 个 case · 通过" })
    }

    $u.ResultTitle.Text = "更新明细（新增 $($Plan.TotalAdded.ToString('N0', $inv)) · 已存在 $($Plan.TotalOverlap.ToString('N0', $inv)) · $($Plan.Changes.Count) 组）"
    $u.ChangeGrid.ItemsSource = $Plan.Changes
    if ($Plan.Changes.Count -gt 0) {
        $u.ChangeGrid.SelectedIndex = 0
        Show-WbUsedBlocksChangeDetail
    } else {
        $u.ChangeDetail.Text = '本次没有需要更新的 CE / Die 组合。'
    }

    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine("校验通过 · 新增 $($Plan.TotalAdded.ToString('N0', $inv)) 条 · 已存在 $($Plan.TotalOverlap.ToString('N0', $inv)) 条 · 涉及 $($Plan.Changes.Count) 个 CE/Die 组合")
    if ($scan) {
        [void]$sb.AppendLine("实测扫描：共 $($scan.CsvCount.ToString('N0', $inv)) 个 CSV，命中 $($scan.MatchedCount.ToString('N0', $inv))，跳过 $($scan.SkippedCount.ToString('N0', $inv))")
    }
    if ($Plan.Jobs.Count -gt 0) {
        [void]$sb.AppendLine("JSON 脚本：$($Plan.Jobs.Count) 份 · 有效 case $($Plan.Script.Cases.Count) · 忽略配置项 $($Plan.Script.Ignored.Count)")
    }

    $newSheets = New-Object 'System.Collections.Generic.HashSet[long]'
    $newColLines = New-Object System.Collections.Generic.List[string]
    $ceList = @($Plan.Changes | ForEach-Object { $_.Ce } | Sort-Object -Unique)
    foreach ($c in $Plan.Changes) { if (-not $Plan.Workbook.Sheets.ContainsKey([long]$c.Ce)) { [void]$newSheets.Add([long]$c.Ce) } }
    foreach ($ce in $ceList) {
        $missingDies = New-Object 'System.Collections.Generic.List[long]'
        foreach ($c in $Plan.Changes) {
            if ([long]$c.Ce -ne [long]$ce) { continue }
            $sh = $null
            $hasCol = $false
            if ($Plan.Workbook.Sheets.TryGetValue([long]$ce, [ref]$sh)) { $hasCol = $sh.ColumnsByDie.ContainsKey([long]$c.Die) }
            if (-not $hasCol) { $missingDies.Add([long]$c.Die) }
        }
        if ($missingDies.Count -gt 0) { $newColLines.Add("CE$ce 新增 Die $(Compact-WbUsedBlocksValues $missingDies)") }
    }
    if ($newSheets.Count -gt 0) {
        $names = @($newSheets | Sort-Object | ForEach-Object { "CE$_" }) -join '、'
        [void]$sb.AppendLine("将新建工作表：$names")
    }
    if ($newColLines.Count -gt 0) { [void]$sb.AppendLine("将新增列：" + ($newColLines -join '；')) }

    [void]$sb.AppendLine('')
    [void]$sb.AppendLine("【标色】（共 $($Plan.ColorGroups.Count) 组）")
    if ($Plan.ColorGroups.Count -eq 0) { [void]$sb.AppendLine('本批没有新增 Block，无需标色。') }
    foreach ($g in $Plan.ColorGroups) {
        $shortLabel = [string]$g.Label
        if ($shortLabel -match '^(JSON \d+ · |数据目录 \d+ · )(.+)$') {
            $leaf = Split-Path -Leaf $Matches[2]
            if ($leaf) { $shortLabel = $Matches[1] + $leaf }
        }
        [void]$sb.AppendLine("  #$($g.Color.Substring(2))  $shortLabel（$($g.Count) 条）")
    }

    $ignLines = New-Object System.Collections.Generic.List[string]
    for ($i = 0; $i -lt $Plan.Jobs.Count; $i++) {
        $job = $Plan.Jobs[$i]
        if ($job.Script.Ignored.Count -gt 0) {
            [void]$ignLines.Add("  脚本 $($i + 1) $($job.Label)（$($job.Script.Ignored.Count) 项）：")
            $take = [Math]::Min(5, $job.Script.Ignored.Count)
            for ($j = 0; $j -lt $take; $j++) { [void]$ignLines.Add("    - $($job.Script.Ignored[$j].Name)：$($job.Script.Ignored[$j].Reason)") }
        }
    }
    if ($ignLines.Count -gt 0) { [void]$sb.AppendLine(''); [void]$sb.AppendLine('【忽略项（不影响导出）】'); foreach ($l in $ignLines) { [void]$sb.AppendLine($l) } }
    if ($scan -and $scan.SkippedExamples.Count -gt 0) {
        [void]$sb.AppendLine(''); [void]$sb.AppendLine("【跳过的 CSV 示例（最多列前 5 个，共跳过 $($scan.SkippedCount) 个）】")
        for ($j = 0; $j -lt [Math]::Min(5, $scan.SkippedExamples.Count); $j++) { [void]$sb.AppendLine('  - ' + $scan.SkippedExamples[$j]) }
    }
    [void]$sb.AppendLine(''); [void]$sb.AppendLine([Workbench.UsedBlocks.UsedBlockEngine]::GetHelpText())
    $u.Notes.Text = $sb.ToString()
    try { $u.Notes.ScrollToHome() } catch { }

    $status = "预览完成：新增 $($Plan.TotalAdded.ToString('N0', $inv)) 条 Block 记录。可导出 Excel。"
    if ($scan -and $scan.SkippedCount -gt 0) { $status += " 跳过 $($scan.SkippedCount) 个非目标 CSV。" }
    Set-WbUsedBlocksStatus $status
    Set-WbUsedBlocksBusy $false
}

function script:Start-WbUsedBlocksTask([string]$Kind, [string]$Message, [scriptblock]$CreateTask) {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy) { return }
    $s.Cts = New-Object System.Threading.CancellationTokenSource
    $s.Progress = New-Object Workbench.UsedBlocks.UsedBlockProgress
    $s.LastStatusError = ''
    try {
        $s.ActiveTask = & $CreateTask
        $s.ActiveKind = $Kind
        Set-WbUsedBlocksBusy $true
        Set-WbUsedBlocksStatus $Message
        $s.PollTimer.Start()
    } catch {
        try { $s.Cts.Cancel() } catch { }
        try { $s.Cts.Dispose() } catch { }
        $s.Cts = $null
        $s.Progress = $null
        $s.ActiveKind = ''
        $s.ActiveTask = $null
        Set-WbUsedBlocksBusy $false
        Show-WbUsedBlocksInlineError $_.Exception.Message
    }
}

function script:Cancel-WbUsedBlocksTask {
    $s = $script:UsedBlocks
    if (-not $s -or -not $s.Busy -or -not $s.Cts) { return }
    if ($null -eq $s.ActiveTask -or $s.ActiveTask.IsCompleted) { Update-WbUsedBlocksPoll; return }
    try { $s.Cts.Cancel() } catch { }
    $s.Ui.Cancel.IsEnabled = $false
    Set-WbUsedBlocksStatus '正在取消，请稍候…'
}

function script:Start-WbUsedBlocksDrop([ValidateSet('dropData','dropSessionData','dropExcel','dropJson')][string]$Kind, [string[]]$Paths) {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy -or -not $Paths) { return }
    Start-WbUsedBlocksTask $Kind '正在检查拖入的路径…' {
        [Workbench.UsedBlocks.UsedBlockEngine]::FilterDropAsync($Paths, $Kind, $s.Cts.Token)
    }
}

function script:Start-WbUsedBlocksAnalyze {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy) { return }
    $u = $s.Ui
    if ([string]::IsNullOrWhiteSpace($u.ExcelPath.Text)) {
        Show-WbUsedBlocksInlineError '请先点击「浏览…」选择测试前的原始 Excel (.xlsx)。'
        return
    }
    if ($s.DataRows.Count -eq 0 -and $s.Jobs.Count -eq 0) {
        Show-WbUsedBlocksInlineError '请先点「添加 session ▾」多选 session 文件或文件夹（也可添加 JSON 脚本）。'
        return
    }
    Reset-WbUsedBlocksPreview
    $entries = New-Object 'System.Collections.Generic.List[Workbench.UsedBlocks.UsedBlockScriptEntry]'
    foreach ($row in $s.Jobs) { $entries.Add([Workbench.UsedBlocks.UsedBlockScriptEntry]::new([string]$row.Path, [string]$row.Dies)) }
    $scans = New-Object 'System.Collections.Generic.List[Workbench.UsedBlocks.UsedBlockScanRequest]'
    foreach ($row in $s.DataRows) {
        $fb = $null
        if ($null -ne $row.FallbackDie) { $fb = [long]$row.FallbackDie }
        $scans.Add([Workbench.UsedBlocks.UsedBlockScanRequest]::new([string]$row.ScanPath, $fb))
    }
    Start-WbUsedBlocksTask 'analyze' '正在扫描 CSV 并合并校验…' {
        [Workbench.UsedBlocks.UsedBlockEngine]::AnalyzeManyAsync($u.ExcelPath.Text, $entries, $scans,
            [bool]$u.ColorByScript.IsChecked, [bool]$u.ColorByPath.IsChecked, $s.Cts.Token, $s.Progress)
    }
}

function script:Start-WbUsedBlocksExportTo([string]$Destination) {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy -or $null -eq $s.Plan) { return }
    Start-WbUsedBlocksTask 'export' '正在导出并校验…' {
        [Workbench.UsedBlocks.UsedBlockEngine]::ExportPlanAsync($s.Plan, $Destination, $s.Cts.Token, $s.Progress)
    }
}

function script:Start-WbUsedBlocksExport {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy -or $null -eq $s.Plan) { return }
    $dlg = New-Object Microsoft.Win32.SaveFileDialog
    $dlg.Title = '另存更新后的 Block List'
    $dlg.DefaultExt = '.xlsx'
    $dlg.AddExtension = $true
    $dlg.Filter = 'Excel 工作簿 (*.xlsx)|*.xlsx'
    $dlg.OverwritePrompt = $true
    $src = [string]$s.Plan.ExcelPath
    $dir = [System.IO.Path]::GetDirectoryName($src)
    $stem = [System.IO.Path]::GetFileNameWithoutExtension($src)
    $dlg.FileName = $stem + '_updated_' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '.xlsx'
    if ($dir -and [System.IO.Directory]::Exists($dir)) { $dlg.InitialDirectory = $dir }
    if ($dlg.ShowDialog($script:Window) -eq $true) { Start-WbUsedBlocksExportTo $dlg.FileName }
}

function script:Start-WbUsedBlocksRecursiveScan([string]$FolderPath) {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy) { return }
    $s.PendingScanRoot = [string]$FolderPath
    Start-WbUsedBlocksTask 'scan' "正在递归查找 $FolderPath 下的 session*.dat…" {
        [Workbench.UsedBlocks.UsedBlockEngine]::FindSessionFilesAsync($FolderPath, $s.Cts.Token)
    }
}

function script:Open-WbUsedBlocksOutput {
    $s = $script:UsedBlocks
    if (-not $s -or [string]::IsNullOrEmpty($s.OutputPath)) { return }
    try {
        $folder = [System.IO.Path]::GetDirectoryName($s.OutputPath)
        if ($folder -and [System.IO.Directory]::Exists($folder)) { Start-Process -FilePath 'explorer.exe' -ArgumentList @($folder) -ErrorAction Stop | Out-Null }
    } catch { Show-WbUsedBlocksInlineError ('无法打开导出目录：' + $_.Exception.Message) }
}

function script:Get-WbUsedBlocksInnerError($ErrorRecord) {
    $ex = $null
    if ($ErrorRecord -is [System.Management.Automation.ErrorRecord]) { $ex = $ErrorRecord.Exception }
    elseif ($ErrorRecord -is [Exception]) { $ex = $ErrorRecord }
    $cur = $ex
    while ($cur) {
        if ($cur -is [Workbench.UsedBlocks.UsedBlockValidationException] -or $cur -is [System.OperationCanceledException]) { return $cur }
        $cur = $cur.InnerException
    }
    while ($ex -and $ex.InnerException -and ($ex -is [System.Reflection.TargetInvocationException] -or $ex -is [System.Management.Automation.MethodInvocationException] -or $ex -is [System.AggregateException])) { $ex = $ex.InnerException }
    return $ex
}

function script:Update-WbUsedBlocksPoll {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    if ($null -eq $s.ActiveTask) { $s.PollTimer.Stop(); return }
    $task = $s.ActiveTask
    if (-not $task.IsCompleted) {
        if ($s.Progress -and $s.Progress.Message -and -not ($s.Cts -and $s.Cts.IsCancellationRequested) -and $s.Progress.Message -ne $s.Ui.StatusText.Text) {
            Set-WbUsedBlocksStatus $s.Progress.Message
        }
        return
    }
    $kind = $s.ActiveKind
    $scanRoot = [string]$s.PendingScanRoot
    $s.Progress = $null
    $s.ActiveTask = $null
    $s.ActiveKind = ''
    $s.PendingScanRoot = $null
    $s.PollTimer.Stop()
    if ($s.Cts) { try { $s.Cts.Dispose() } catch { }; $s.Cts = $null }
    Set-WbUsedBlocksBusy $false

    if ($task.IsCanceled) {
        Set-WbUsedBlocksStatus '已取消，当前已导入的来源保持原样。'
        return
    }
    try {
        $awaiter = $task.GetAwaiter()
        $result = $awaiter.GetResult()
        if ($kind -like 'drop*') {
            $arr = @($result | ForEach-Object { [string]$_ } | Where-Object { $_ })
            if ($arr.Count -eq 0) {
                Set-WbUsedBlocksStatus '拖入的路径中没有符合要求的可用项目。'
                return
            }
            try {
                switch ($kind) {
                    'dropExcel' { Set-WbUsedBlocksExcelPath $arr[0]; Set-WbUsedBlocksStatus ('已设置原始 Excel：' + [System.IO.Path]::GetFileName($arr[0])) }
                    'dropJson' { Add-WbUsedBlocksScriptFiles ([string[]]$arr) }
                    'dropData' { Add-WbUsedBlocksFolders ([string[]]$arr) }
                    'dropSessionData' {
                        $dirs = @($arr | Where-Object { [System.IO.Directory]::Exists($_) })
                        $files = @($arr | Where-Object { -not [System.IO.Directory]::Exists($_) })
                        if ($dirs.Count -gt 0) { Add-WbUsedBlocksFolders ([string[]]$dirs) }
                        if ($files.Count -gt 0) { Add-WbUsedBlocksSessionFiles ([string[]]$files) }
                    }
                }
            } catch { Show-WbUsedBlocksInlineError $_.Exception.Message }
        } elseif ($kind -eq 'analyze') {
            Show-WbUsedBlocksPlan $result
        } elseif ($kind -eq 'scan') {
            $files = [string[]]@($result)
            if ($files.Count -eq 0) {
                Set-WbUsedBlocksStatus "该文件夹下没有找到 session*.dat：$scanRoot"
                $s.Ui.Notes.Text = "未找到 session*.dat`r`n`r`n扫描目录：$scanRoot`r`n请确认选的是包含 session 日志的目录，或改用「选择 session 文件…」直接选 .dat 文件。"
                return
            }
            Add-WbUsedBlocksSessionFiles $files
            Set-WbUsedBlocksStatus "递归找到 $($files.Count) 个 session 文件，已按目录去重导入 $($s.DataRows.Count) 项。可点「解析并预览」。"
        } elseif ($kind -eq 'export') {
            $s.OutputPath = [string]$result
            $s.Ui.OpenOutput.IsEnabled = $true
            Set-WbUsedBlocksStatus ('已导出：' + [System.IO.Path]::GetFileName($s.OutputPath) + '（全部校验通过）')
            $s.Ui.StatusText.ToolTip = $s.OutputPath
            $colors = @($s.Plan.ColorGroups | ForEach-Object { $_.Color } | Select-Object -Unique)
            if ($colors.Count -eq 1) { $s.LastExportSummary = '本批新增 Block 填充色为 #' + $colors[0].Substring(2) + '。' }
            elseif ($colors.Count -gt 1) { $s.LastExportSummary = "本批新增 Block 使用 $($colors.Count) 种颜色，详情见右侧标色说明。" }
            else { $s.LastExportSummary = '本批没有新增 Block，已原样整理输出。' }
        }
    } catch {
        $ex = Get-WbUsedBlocksInnerError $_
        if ($task.IsCanceled -or ($ex -and $ex -is [System.OperationCanceledException])) {
            Set-WbUsedBlocksStatus '已取消，当前已导入的来源保持原样。'
            return
        }
        $msg = $(if ($ex) { $ex.Message } else { $_.Exception.Message })
        if (-not $msg) { $msg = [string]$_ }
        if ($kind -eq 'export' -and $ex -and ($ex -is [System.IO.IOException] -or $ex -is [System.UnauthorizedAccessException])) {
            $msg = "无法写入或读取文件（如目标 Excel 正被 Excel 软件打开，请先关闭）：`r`n$msg"
        }
        if ($kind -eq 'analyze') {
            $s.Plan = $null
            Reset-WbUsedBlocksPreview
            foreach ($jrow in $s.Jobs) { if ($msg.Contains($jrow.FileName)) { $jrow.State = '请检查' } }
            foreach ($drow in $s.DataRows) { if ($msg.Contains($drow.ScanPath)) { $drow.State = '未通过' } }
        }
        Show-WbUsedBlocksInlineError $msg
    }
}

function script:Show-WbUsedBlocksJsonPicker {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy) { return }
    $dlg = New-Object Microsoft.Win32.OpenFileDialog
    $dlg.Title = '添加测试 JSON 脚本（可多选）'
    $dlg.Filter = 'JSON 测试脚本 (*.json)|*.json|所有文件 (*.*)|*.*'
    $dlg.Multiselect = $true
    $dlg.CheckFileExists = $true
    $dir = Get-WbUsedBlocksInitialDir 'json'
    if ($dir) { $dlg.InitialDirectory = $dir }
    if ($dlg.ShowDialog($script:Window) -eq $true -and $dlg.FileNames.Count -gt 0) {
        Save-WbUsedBlocksLastDir (Split-Path -Parent $dlg.FileNames[0]) 'json'
        try { Add-WbUsedBlocksScriptFiles ([string[]]$dlg.FileNames) } catch { Show-WbUsedBlocksInlineError $_.Exception.Message }
    }
}

function script:Initialize-WbUsedBlocksSupport($Root) {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $u = $s.Ui

    # 与 NAND 页一致的「添加 session ▾」下拉按钮行为
    $u.Add.Add_Click({
        $s = $script:UsedBlocks
        if (-not $s -or $s.Busy -or -not $s.Ui.Add.ContextMenu) { return }
        $menu = $s.Ui.Add.ContextMenu
        $menu.PlacementTarget = $s.Ui.Add
        $menu.Placement = [System.Windows.Controls.Primitives.PlacementMode]::Bottom
        $menu.IsOpen = $true
    })

    foreach ($item in @($u.Add.ContextMenu.Items)) {
        if ($item -isnot [System.Windows.Controls.MenuItem]) { continue }
        $item.Add_Click({
            param($sender, $e)
            $s = $script:UsedBlocks
            if (-not $s -or $s.Busy) { return }
            switch ([string]$sender.Tag) {
                'Files' {
                    $dlg = New-Object Microsoft.Win32.OpenFileDialog
                    $dlg.Filter = 'session 日志|session*.dat'
                    $dlg.Multiselect = $true
                    $dlg.CheckFileExists = $true
                    $dlg.Title = '选择 session 文件（可多选）'
                    $dir = Get-WbUsedBlocksInitialDir 'session'
                    if ($dir) { $dlg.InitialDirectory = $dir }
                    if ($dlg.ShowDialog($script:Window) -eq $true -and $dlg.FileNames.Count -gt 0) {
                        Save-WbUsedBlocksLastDir (Split-Path -Parent $dlg.FileNames[0]) 'session'
                        try { Add-WbUsedBlocksSessionFiles ([string[]]$dlg.FileNames) } catch { Show-WbUsedBlocksInlineError $_.Exception.Message }
                    }
                }
                'Folders' {
                    try {
                        $hwnd = [IntPtr]::Zero
                        if ($script:Window) { $hwnd = (New-Object System.Windows.Interop.WindowInteropHelper($script:Window)).Handle }
                        $initDir = $s.LastFolderDir
                        if (-not $initDir) { $initDir = Get-WbUsedBlocksInitialDir 'session' }
                        $paths = [Workbench.UsedBlocks.UsedBlockFolderPicker]::PickFolders($hwnd, $initDir)
                        if ($paths -and $paths.Count -gt 0) {
                            $parent = [System.IO.Path]::GetDirectoryName([string]$paths[0])
                            if ($parent) { $s.LastFolderDir = $parent }
                            Save-WbUsedBlocksLastDir ([string]$paths[0]) 'session'
                            Add-WbUsedBlocksFolders ([string[]]$paths)
                        }
                    } catch { Show-WbUsedBlocksInlineError ('选择文件夹未完成：' + $_.Exception.Message) }
                }
                'FolderTree' {
                    Add-Type -AssemblyName System.Windows.Forms
                    $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
                    $dlg.Description = '选择包含 session*.dat 的文件夹（自动递归查找并逐个导入）'
                    $initDir = Get-WbUsedBlocksInitialDir 'session'
                    if ($initDir) { $dlg.SelectedPath = $initDir }
                    if ($dlg.ShowDialog($script:Window) -eq [System.Windows.Forms.DialogResult]::OK -and $dlg.SelectedPath) {
                        Save-WbUsedBlocksLastDir $dlg.SelectedPath 'session'
                        Start-WbUsedBlocksRecursiveScan $dlg.SelectedPath
                    }
                }
                'Json' { Show-WbUsedBlocksJsonPicker }
            }
        }.GetNewClosure())
    }

    foreach ($cb in @($u.ColorByPath, $u.ColorByScript)) {
        $cb.Add_Checked({ $s = $script:UsedBlocks; if ($s -and -not $s.Busy) { Reset-WbUsedBlocksPreview } })
        $cb.Add_Unchecked({ $s = $script:UsedBlocks; if ($s -and -not $s.Busy) { Reset-WbUsedBlocksPreview } })
    }

    $u.ChooseExcel.Add_Click({
        $s = $script:UsedBlocks
        if (-not $s -or $s.Busy) { return }
        $dlg = New-Object Microsoft.Win32.OpenFileDialog
        $dlg.Title = '选择测试前的 Block List'
        $dlg.Filter = 'Excel 工作簿 (*.xlsx)|*.xlsx'
        $dlg.CheckFileExists = $true
        $cur = $s.Ui.ExcelPath.Text
        if ($cur) {
            $dir = [System.IO.Path]::GetDirectoryName($cur)
            if ($dir -and [System.IO.Directory]::Exists($dir)) { $dlg.InitialDirectory = $dir }
        }
        if ($dlg.ShowDialog($script:Window) -eq $true) { Set-WbUsedBlocksExcelPath $dlg.FileName }
    })

    $u.RemoveData.Add_Click({ Remove-WbUsedBlocksDataSelection })
    $u.ClearData.Add_Click({ Clear-WbUsedBlocksData })
    $u.DataGrid.Add_KeyDown({
        param($sender, $e)
        if ($e.Key -eq [System.Windows.Input.Key]::Delete) { Remove-WbUsedBlocksDataSelection; $e.Handled = $true }
    })

    $u.AddScripts.Add_Click({ Show-WbUsedBlocksJsonPicker })
    $u.RemoveScripts.Add_Click({ Remove-WbUsedBlocksScriptsSelection })
    $u.JobGrid.Add_BeginningEdit({
        param($sender, $e)
        if ($script:UsedBlocks -and $script:UsedBlocks.Busy) { $e.Cancel = $true }
    })
    $u.JobGrid.Add_CellEditEnding({
        param($sender, $e)
        if ($e.EditAction -ne 'Commit') { return }
        if ($e.EditingElement) {
            $be = $e.EditingElement.GetBindingExpression([System.Windows.Controls.TextBox]::TextProperty)
            if ($be) { $be.UpdateSource() }
        }
        $s = $script:UsedBlocks
        if ($s -and -not $s.Busy) { Reset-WbUsedBlocksPreview }
    })
    $u.JobGrid.Add_KeyDown({
        param($sender, $e)
        if ($e.Key -eq [System.Windows.Input.Key]::Delete -and $e.OriginalSource -isnot [System.Windows.Controls.TextBox]) { Remove-WbUsedBlocksScriptsSelection; $e.Handled = $true }
    })

    # 拖放：左列表同时接收文件夹与 session*.dat；右列表接收 .json；配置栏接收 .xlsx
    $dragOverCopy = {
        param($sender, $e)
        if ($e.Data.GetDataPresent([System.Windows.DataFormats]::FileDrop)) { $e.Effects = [System.Windows.DragDropEffects]::Copy }
        else { $e.Effects = [System.Windows.DragDropEffects]::None }
        $e.Handled = $true
    }
    $u.DataGrid.Add_DragOver($dragOverCopy)
    $u.DataGrid.Add_Drop({
        param($sender, $e)
        $e.Handled = $true
        if (-not $e.Data.GetDataPresent([System.Windows.DataFormats]::FileDrop)) { return }
        $items = [string[]]@($e.Data.GetData([System.Windows.DataFormats]::FileDrop) | Where-Object { $_ })
        Start-WbUsedBlocksDrop 'dropSessionData' $items
    })
    $u.ExcelPath.Add_DragOver($dragOverCopy)
    $u.ExcelPath.Add_Drop({
        param($sender, $e)
        $e.Handled = $true
        if (-not $e.Data.GetDataPresent([System.Windows.DataFormats]::FileDrop)) { return }
        $items = [string[]]@($e.Data.GetData([System.Windows.DataFormats]::FileDrop) | Where-Object { $_ })
        Start-WbUsedBlocksDrop 'dropExcel' $items
    })
    $u.JobGrid.Add_DragOver($dragOverCopy)
    $u.JobGrid.Add_Drop({
        param($sender, $e)
        $e.Handled = $true
        if (-not $e.Data.GetDataPresent([System.Windows.DataFormats]::FileDrop)) { return }
        $items = [string[]]@($e.Data.GetData([System.Windows.DataFormats]::FileDrop) | Where-Object { $_ })
        Start-WbUsedBlocksDrop 'dropJson' $items
    })

    $menuStyle = $Root.TryFindResource('Menu.Base')
    $miStyle = $Root.TryFindResource('MenuItem.Base')
    $newMenu = {
        param($items)
        $cm = New-Object System.Windows.Controls.ContextMenu
        if ($menuStyle -is [System.Windows.Style]) { $cm.Style = $menuStyle }
        foreach ($spec in $items) {
            $mi = New-Object System.Windows.Controls.MenuItem
            $mi.Header = $spec[0]
            if ($miStyle -is [System.Windows.Style]) { $mi.Style = $miStyle }
            $act = $spec[1]
            $mi.Add_Click($act)
            [void]$cm.Items.Add($mi)
        }
        return $cm
    }
    $u.DataGrid.ContextMenu = & $newMenu @(
        @('移除选中', { Remove-WbUsedBlocksDataSelection }),
        @('清空列表', { Clear-WbUsedBlocksData }),
        @('复制选中项路径', { $rows = @($script:UsedBlocks.Ui.DataGrid.SelectedItems | ForEach-Object { [string]$_.Path }); if ($rows.Count) { try { [System.Windows.Clipboard]::SetText($rows -join "`r`n") } catch { } } })
    )
    $u.JobGrid.ContextMenu = & $newMenu @(
        @('添加 JSON 脚本…', { Show-WbUsedBlocksJsonPicker }),
        @('全选', { $script:UsedBlocks.Ui.JobGrid.SelectAll() }),
        @('移除选中', { Remove-WbUsedBlocksScriptsSelection })
    )

    $u.ChangeGrid.Add_SelectionChanged({ Show-WbUsedBlocksChangeDetail })
    $u.Analyze.Add_Click({ Start-WbUsedBlocksAnalyze })
    $u.Export.Add_Click({ Start-WbUsedBlocksExport })
    $u.OpenOutput.Add_Click({ Open-WbUsedBlocksOutput })
    $u.Cancel.Add_Click({ Cancel-WbUsedBlocksTask })

    $s.PollTimer.Add_Tick({ Update-WbUsedBlocksPoll })
    $s.Initialized = $true
    Reset-WbUsedBlocksPreview
    Set-WbUsedBlocksStatus '先选原始 Excel，再添加 session 文件或文件夹。'
    Set-WbUsedBlocksBusy $false
}

function script:Stop-WbUsedBlocksSupport {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    try { if ($s.PollTimer) { $s.PollTimer.Stop() } } catch { }
    try { if ($s.Cts) { $s.Cts.Cancel() } } catch { }
}
