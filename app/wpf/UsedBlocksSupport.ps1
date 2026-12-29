# Block 清单（Used Block List）页面接入层；与 LinksSupport.ps1 相同，dot-source 后共享主脚本作用域。
# 核心计算全部位于 C# Workbench.UsedBlocks.dll（纯 .NET，离线、无需 Python/Excel）；后台任务用 C# Task + CancellationToken 执行。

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
    # 源码同步未携带编译产物时的兜底：本模块源码严格使用 C# 5 语法，可由系统自带编译器即时编译。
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
        'UsedBlocksRoot', 'UsedBlocksBusyBadge', 'UsedBlocksKpiSource', 'UsedBlocksKpiTargets', 'UsedBlocksKpiAdded', 'UsedBlocksKpiExisting',
        'UsedBlocksTabConfig', 'UsedBlocksTabChanges', 'UsedBlocksTabCases', 'UsedBlocksTabNotes', 'UsedBlocksTabLegend',
        'UsedBlocksPanelConfig', 'UsedBlocksExcelCard', 'UsedBlocksExcelPath', 'UsedBlocksChooseExcel',
        'UsedBlocksSourceTabData', 'UsedBlocksSourceTabJson', 'UsedBlocksDataPanel', 'UsedBlocksColorByPath', 'UsedBlocksAddData', 'UsedBlocksRemoveData',
        'UsedBlocksDataGrid', 'UsedBlocksDataEmpty', 'UsedBlocksDataSummary',
        'UsedBlocksJsonPanel', 'UsedBlocksColorByScript', 'UsedBlocksAddScripts', 'UsedBlocksRemoveScripts', 'UsedBlocksSelectAllScripts',
        'UsedBlocksJobGrid', 'UsedBlocksJobsEmpty', 'UsedBlocksDieEditor', 'UsedBlocksSelectionHint', 'UsedBlocksSourceHint',
        'UsedBlocksPanelChanges', 'UsedBlocksColorKey', 'UsedBlocksColorSwatch', 'UsedBlocksShowLegend', 'UsedBlocksChangeGrid', 'UsedBlocksChangeDetail',
        'UsedBlocksCaseGrid', 'UsedBlocksNotes', 'UsedBlocksPanelLegend', 'UsedBlocksLegendGrid', 'UsedBlocksLegendDetail',
        'UsedBlocksStatusText', 'UsedBlocksCancel', 'UsedBlocksOpenOutput', 'UsedBlocksAnalyze', 'UsedBlocksExport'
    )
    $ui = Get-WbUsedBlocksUiControl $Root $names
    foreach ($n in $names) { $script:Ui[$n] = $ui[$n] }
    $aliasMap = @{
        Root = 'UsedBlocksRoot'; BusyBadge = 'UsedBlocksBusyBadge'
        KpiSource = 'UsedBlocksKpiSource'; KpiTargets = 'UsedBlocksKpiTargets'; KpiAdded = 'UsedBlocksKpiAdded'; KpiExisting = 'UsedBlocksKpiExisting'
        TabConfig = 'UsedBlocksTabConfig'; TabChanges = 'UsedBlocksTabChanges'; TabCases = 'UsedBlocksTabCases'; TabNotes = 'UsedBlocksTabNotes'; TabLegend = 'UsedBlocksTabLegend'
        PanelConfig = 'UsedBlocksPanelConfig'; ExcelCard = 'UsedBlocksExcelCard'; ExcelPath = 'UsedBlocksExcelPath'; ChooseExcel = 'UsedBlocksChooseExcel'
        SourceTabData = 'UsedBlocksSourceTabData'; SourceTabJson = 'UsedBlocksSourceTabJson'; DataPanel = 'UsedBlocksDataPanel'
        ColorByPath = 'UsedBlocksColorByPath'; AddData = 'UsedBlocksAddData'; RemoveData = 'UsedBlocksRemoveData'
        DataGrid = 'UsedBlocksDataGrid'; DataEmpty = 'UsedBlocksDataEmpty'; DataSummary = 'UsedBlocksDataSummary'
        JsonPanel = 'UsedBlocksJsonPanel'; ColorByScript = 'UsedBlocksColorByScript'; AddScripts = 'UsedBlocksAddScripts'
        RemoveScripts = 'UsedBlocksRemoveScripts'; SelectAllScripts = 'UsedBlocksSelectAllScripts'
        JobGrid = 'UsedBlocksJobGrid'; JobsEmpty = 'UsedBlocksJobsEmpty'; DieEditor = 'UsedBlocksDieEditor'
        SelectionHint = 'UsedBlocksSelectionHint'; SourceHint = 'UsedBlocksSourceHint'
        PanelChanges = 'UsedBlocksPanelChanges'; ColorKey = 'UsedBlocksColorKey'; ColorSwatch = 'UsedBlocksColorSwatch'
        ShowLegend = 'UsedBlocksShowLegend'; ChangeGrid = 'UsedBlocksChangeGrid'; Detail = 'UsedBlocksChangeDetail'; ChangeDetail = 'UsedBlocksChangeDetail'
        CaseGrid = 'UsedBlocksCaseGrid'; Notes = 'UsedBlocksNotes'; PanelLegend = 'UsedBlocksPanelLegend'
        LegendGrid = 'UsedBlocksLegendGrid'; LegendDetail = 'UsedBlocksLegendDetail'
        StatusText = 'UsedBlocksStatusText'; Cancel = 'UsedBlocksCancel'; OpenOutput = 'UsedBlocksOpenOutput'; Analyze = 'UsedBlocksAnalyze'; Export = 'UsedBlocksExport'
    }
    foreach ($shortKey in $aliasMap.Keys) { $ui[$shortKey] = $ui[$aliasMap[$shortKey]] }

    $pollTimer = New-Object System.Windows.Threading.DispatcherTimer
    $pollTimer.Interval = [TimeSpan]::FromMilliseconds(100)

    $script:UsedBlocks = @{
        Root               = $Root
        Ui                 = $ui
        Jobs               = New-Object 'System.Collections.ObjectModel.ObservableCollection[Workbench.UsedBlocks.UsedBlockJobRow]'
        DataItems          = New-Object 'System.Collections.ObjectModel.ObservableCollection[string]'
        NextJobId          = 1
        Plan               = $null
        Busy               = $false
        SettingEditor      = $false
        ActiveTask         = $null
        ActiveKind         = ''
        Cts                = $null
        Progress           = $null
        PollTimer          = $pollTimer
        OutputPath         = ''
        LastExportSummary  = ''
        LastDataLocation   = ''
        LastStatusError    = ''
        DefaultDataSummary = '支持递归扫描 Die_编号 目录下含 CE_编号 与 B_编号 独立字段的 CSV 文件名（不读取 CSV 内容），也可选中某次 session 子目录。'
        DefaultDataHint    = '选择原始 Excel，再添加测试数据目录或 JSON 脚本。'
    }
    $script:UsedBlocks.Ui.JobGrid.ItemsSource = $script:UsedBlocks.Jobs
    $script:UsedBlocks.Ui.DataGrid.ItemsSource = $script:UsedBlocks.DataItems
    $script:UsedBlocks.Ui.Notes.Text = [Workbench.UsedBlocks.UsedBlockEngine]::GetHelpText()
}

function script:Set-WbUsedBlocksDynamicColor($Border, [string]$Hex) {
    if ($null -eq $Border) { return }
    try {
        $brush = [System.Windows.Media.BrushConverter]::new().ConvertFromString($Hex)
        if ($brush -is [System.Windows.Media.SolidColorBrush]) { $brush.Freeze() }
        $Border.Background = $brush
    } catch { }
}

function script:Compact-WbUsedBlocksValues($Values) {
    if ($null -eq $Values) { return '—' }
    return [Workbench.UsedBlocks.UsedBlockEngine]::Compact($Values)
}

function script:Update-WbUsedBlocksMainTabs {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $u = $s.Ui
    $u.PanelConfig.Visibility = $(if ($u.TabConfig.IsChecked) { 'Visible' } else { 'Collapsed' })
    $u.PanelChanges.Visibility = $(if ($u.TabChanges.IsChecked) { 'Visible' } else { 'Collapsed' })
    $u.CaseGrid.Visibility = $(if ($u.TabCases.IsChecked) { 'Visible' } else { 'Collapsed' })
    $u.Notes.Visibility = $(if ($u.TabNotes.IsChecked) { 'Visible' } else { 'Collapsed' })
    $u.PanelLegend.Visibility = $(if ($u.TabLegend.IsChecked) { 'Visible' } else { 'Collapsed' })
}

function script:Update-WbUsedBlocksSourceTabs {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $u = $s.Ui
    $isData = [bool]$u.SourceTabData.IsChecked
    $u.DataPanel.Visibility = $(if ($isData) { 'Visible' } else { 'Collapsed' })
    $u.JsonPanel.Visibility = $(if (-not $isData) { 'Visible' } else { 'Collapsed' })
    $u.SourceTabData.Content = "测试数据目录 ($($s.DataItems.Count))"
    $u.SourceTabJson.Content = "JSON 脚本 ($($s.Jobs.Count))"
    $u.DataEmpty.Visibility = $(if ($s.DataItems.Count -eq 0) { 'Visible' } else { 'Collapsed' })
    $u.JobsEmpty.Visibility = $(if ($s.Jobs.Count -eq 0) { 'Visible' } else { 'Collapsed' })
}

function script:Set-WbUsedBlocksBusy([bool]$Busy) {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $s.Busy = $Busy
    $u = $s.Ui
    $enableInput = -not $Busy
    foreach ($c in @($u.ChooseExcel, $u.AddData, $u.RemoveData, $u.ColorByPath, $u.AddScripts, $u.RemoveScripts, $u.SelectAllScripts, $u.ColorByScript, $u.Analyze)) {
        $c.IsEnabled = $enableInput
    }
    $u.BusyBadge.Visibility = $(if ($Busy) { 'Visible' } else { 'Collapsed' })
    $u.Cancel.Visibility = $u.BusyBadge.Visibility
    $u.Cancel.IsEnabled = $Busy
    $u.Export.IsEnabled = ($enableInput -and $null -ne $s.Plan)
    $u.OpenOutput.IsEnabled = (-not [string]::IsNullOrEmpty($s.OutputPath))
    if ($Busy) {
        $u.DieEditor.IsEnabled = $false
    } else {
        Sync-WbUsedBlocksDieEditor
    }
}

function script:Reset-WbUsedBlocksPreview {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $u = $s.Ui
    $s.Plan = $null
    $u.KpiSource.Text = '—'
    $u.KpiTargets.Text = '—'
    $u.KpiAdded.Text = '—'
    $u.KpiExisting.Text = '—'
    $u.ColorKey.Visibility = 'Collapsed'
    $u.Export.IsEnabled = $false
    $u.DataSummary.Text = $s.DefaultDataSummary
    $u.ChangeGrid.ItemsSource = $null
    $u.CaseGrid.ItemsSource = $null
    $u.LegendGrid.ItemsSource = $null
    $u.Detail.Text = '输入已改变。重新解析后显示更新结果。'
    $u.LegendDetail.Text = '重新解析后显示标色明细。'
    $u.Notes.Text = [Workbench.UsedBlocks.UsedBlockEngine]::GetHelpText()
    $u.StatusText.Text = '点击「解析并预览」检查本次更新。'
    $u.StatusText.ToolTip = $u.StatusText.Text
    foreach ($row in $s.Jobs) { $row.State = '待解析' }
    Update-WbUsedBlocksSourceTabs
}

function script:Sync-WbUsedBlocksDieEditor {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $u = $s.Ui
    $selected = @($u.JobGrid.SelectedItems)
    $s.SettingEditor = $true
    try {
        if ($selected.Count -eq 0) {
            $u.DieEditor.Text = ''
            $u.SelectionHint.Text = '选择一行单独设置，或按 Ctrl / Shift 多选后批量设置。'
            $u.SourceHint.Text = ''
            $u.SourceHint.ToolTip = $null
        } else {
            $scopes = @($selected | ForEach-Object { [string]$_.Dies } | Select-Object -Unique)
            $u.DieEditor.Text = $(if ($scopes.Count -eq 1) { [string]$scopes[0] } else { '' })
            if ($scopes.Count -eq 1) {
                $hint = '输入会立即更新所有选中行。'
            } else {
                $hint = '当前范围不同；输入后将统一为新范围。'
            }
            $u.SelectionHint.Text = "已选 $($selected.Count) 个脚本。$hint"
            if ($selected.Count -eq 1) {
                $u.SourceHint.Text = [string]$selected[0].Path
                $u.SourceHint.ToolTip = [string]$selected[0].Path
            } else {
                $u.SourceHint.Text = ''
                $u.SourceHint.ToolTip = $null
            }
        }
    } finally { $s.SettingEditor = $false }
    $u.DieEditor.IsEnabled = (-not $s.Busy -and $selected.Count -gt 0)
}

function script:Set-WbUsedBlocksExcelPath([string]$Path) {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy) { return }
    $s.Ui.ExcelPath.Text = $Path
    Reset-WbUsedBlocksPreview
}

function script:Add-WbUsedBlocksDataPaths([string[]]$Paths) {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy -or $null -eq $Paths) { return }
    $map = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($existing in $s.DataItems) { $map[[string]$existing] = [string]$existing }
    $addedCount = 0
    $toSelect = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($p in $Paths) {
        if ([string]::IsNullOrWhiteSpace($p)) { continue }
        $clean = $p.Trim().Trim('"')
        try { $full = [System.IO.Path]::GetFullPath($clean) } catch { continue }
        $root = [System.IO.Path]::GetPathRoot($full)
        while ($full.Length -gt $root.Length -and ($full.EndsWith('\') -or $full.EndsWith('/'))) { $full = $full.Substring(0, $full.Length - 1) }
        if (-not $map.ContainsKey($full)) {
            $map[$full] = $full
            $s.DataItems.Add($full)
            $addedCount++
        }
        [void]$toSelect.Add($map[$full])
    }
    $u = $s.Ui
    $u.DataGrid.SelectedItems.Clear()
    foreach ($item in $toSelect) { [void]$u.DataGrid.SelectedItems.Add($item) }
    Update-WbUsedBlocksSourceTabs
    if ($addedCount -gt 0) { Reset-WbUsedBlocksPreview }
}

function script:Remove-WbUsedBlocksDataSelection {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy) { return }
    $selected = @($s.Ui.DataGrid.SelectedItems)
    if ($selected.Count -eq 0) { return }
    foreach ($item in $selected) { [void]$s.DataItems.Remove($item) }
    Reset-WbUsedBlocksPreview
    Update-WbUsedBlocksSourceTabs
}

function script:Update-WbUsedBlocksJobIndices {
    $s = $script:UsedBlocks
    for ($i = 0; $i -lt $s.Jobs.Count; $i++) { $s.Jobs[$i].Index = $i + 1 }
}

function script:Add-WbUsedBlocksScriptFiles([string[]]$Paths) {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy -or $null -eq $Paths) { return }
    $newRows = New-Object 'System.Collections.Generic.List[Workbench.UsedBlocks.UsedBlockJobRow]'
    foreach ($p in $Paths) {
        if ([string]::IsNullOrWhiteSpace($p)) { continue }
        $row = New-Object Workbench.UsedBlocks.UsedBlockJobRow([string]$s.NextJobId, [string]$p)
        $s.NextJobId++
        $s.Jobs.Add($row)
        [void]$newRows.Add($row)
    }
    if ($newRows.Count -eq 0) { return }
    Update-WbUsedBlocksJobIndices
    Reset-WbUsedBlocksPreview
    $grid = $s.Ui.JobGrid
    $grid.SelectedItems.Clear()
    foreach ($r in $newRows) { [void]$grid.SelectedItems.Add($r) }
    try { $grid.ScrollIntoView($newRows[$newRows.Count - 1]) } catch { }
    Update-WbUsedBlocksSourceTabs
    Sync-WbUsedBlocksDieEditor
    if (-not $script:IsAutomatedRun) { [void]$s.Ui.DieEditor.Focus() }
}

function script:Remove-WbUsedBlocksScriptsSelection {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy) { return }
    $selected = @($s.Ui.JobGrid.SelectedItems)
    if ($selected.Count -eq 0) { return }
    foreach ($row in $selected) { [void]$s.Jobs.Remove($row) }
    Update-WbUsedBlocksJobIndices
    Reset-WbUsedBlocksPreview
    Sync-WbUsedBlocksDieEditor
}

function script:Select-WbUsedBlocksAllScripts {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy) { return }
    $s.Ui.JobGrid.SelectAll()
}

function script:Copy-WbUsedBlocksSelectedPath($Items, [string]$PropertyName) {
    if ($null -eq $Items -or @($Items).Count -eq 0) { return }
    $lines = @($Items | ForEach-Object { if ($PropertyName) { [string]$_.PSObject.Properties[$PropertyName].Value } else { [string]$_ } })
    try { [System.Windows.Clipboard]::SetText(($lines -join [Environment]::NewLine)) } catch { }
}

function script:Show-WbUsedBlocksChangeDetail {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $c = $s.Ui.ChangeGrid.SelectedItem
    if ($null -eq $s.Plan -or $null -eq $c) { return }
    $ce = [long]$c.Ce
    $die = [long]$c.Die
    $sources = New-Object 'System.Collections.Generic.List[string]'
    foreach ($i in $s.Plan.GetSourceJobs($ce, $die)) {
        [void]$sources.Add("脚本 $($i + 1). $($s.Plan.Jobs[$i].Label)")
    }
    if ($null -ne $s.Plan.DataScan) {
        $key = New-Object Workbench.UsedBlocks.CeDieKey($ce, $die)
        $scanBlocks = $null
        if ($s.Plan.DataScan.Targets.TryGetValue($key, [ref]$scanBlocks)) {
            [void]$sources.Add('测试数据 CSV（Block ' + (Compact-WbUsedBlocksValues $scanBlocks) + '）')
        }
    }
    $srcText = $(if ($sources.Count -gt 0) { $sources -join '；' } else { '无' })
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine("CE$ce / Die $die")
    [void]$sb.AppendLine("新增（$($c.Added.Count)）：$(Compact-WbUsedBlocksValues $c.Added)")
    [void]$sb.AppendLine("本次已存在（$($c.OverlapCount)）：$($c.OverlapText)")
    [void]$sb.AppendLine("更新后（$($c.After.Length)）：$(Compact-WbUsedBlocksValues $c.After)")
    [void]$sb.Append("来源：" + $srcText)
    if ($c.Added.Count -gt 0) {
        [void]$sb.Append("`r`n`r`n新增 Block 的标色与归属")
        $targetKey = New-Object Workbench.UsedBlocks.CeDieKey($ce, $die)
        foreach ($g in $s.Plan.ColorGroups) {
            $bset = $null
            if ($g.Blocks.TryGetValue($targetKey, [ref]$bset)) {
                [void]$sb.Append("`r`n  #$($g.Color.Substring(2))  $($g.Label)：$($bset.Count) 条 · $(Compact-WbUsedBlocksValues $bset)")
            }
        }
    }
    $s.Ui.ChangeDetail.Text = $sb.ToString()
}

function script:Show-WbUsedBlocksLegendDetail {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $g = $s.Ui.LegendGrid.SelectedItem
    if ($null -eq $g) { return }
    $keys = @($g.Blocks.Keys | Sort-Object Ce, Die)
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine("填充色 $($g.ColorHex)　来源：$($g.Label)（共 $($g.Count) 条新增记录）")
    $limit = [Math]::Min(200, $keys.Count)
    for ($i = 0; $i -lt $limit; $i++) {
        $k = $keys[$i]
        [void]$sb.AppendLine("  CE$($k.Ce) / Die $($k.Die)（$($g.Blocks[$k].Count) 条）：$(Compact-WbUsedBlocksValues $g.Blocks[$k])")
    }
    if ($keys.Count -gt $limit) { [void]$sb.AppendLine("  … 其余 $($keys.Count - $limit) 个 CE / Die 组合可在「CE / Die 更新明细」中逐行查看。") }
    $s.Ui.LegendDetail.Text = $sb.ToString()
}

function script:Show-WbUsedBlocksPlan($Plan) {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $u = $s.Ui
    $s.Plan = $Plan
    $inv = [System.Globalization.CultureInfo]::InvariantCulture
    $scan = $Plan.DataScan

    $distinctColors = @($Plan.ColorGroups | ForEach-Object { $_.Color } | Select-Object -Unique)
    if ($Plan.ColorGroups.Count -gt 0) {
        $u.ColorKey.Visibility = 'Visible'
        if ($distinctColors.Count -eq 1) {
            $u.ColorSwatch.Visibility = 'Visible'
            Set-WbUsedBlocksDynamicColor $u.ColorSwatch ('#' + $Plan.ColorGroups[0].Color.Substring(2))
        } else {
            $u.ColorSwatch.Visibility = 'Collapsed'
        }
        $u.ShowLegend.Content = "查看标色明细（$($distinctColors.Count) 种）"
    } else {
        $u.ColorKey.Visibility = 'Collapsed'
    }

    $csvMatched = $(if ($scan) { $scan.MatchedCount.ToString('N0', $inv) } else { '0' })
    $u.KpiSource.Text = "$csvMatched / $($Plan.Script.Cases.Count.ToString('N0', $inv))"
    $u.KpiTargets.Text = $Plan.Changes.Count.ToString('N0', $inv)
    $u.KpiAdded.Text = $Plan.TotalAdded.ToString('N0', $inv)
    $u.KpiExisting.Text = $Plan.TotalOverlap.ToString('N0', $inv)

    for ($i = 0; $i -lt [Math]::Min($s.Jobs.Count, $Plan.Jobs.Count); $i++) {
        $s.Jobs[$i].State = "$($Plan.Jobs[$i].Script.Cases.Count) 个 case · 通过"
    }

    $u.ChangeGrid.ItemsSource = $Plan.Changes
    if ($Plan.Changes.Count -gt 0) {
        $u.ChangeGrid.SelectedIndex = 0
    } else {
        $u.ChangeDetail.Text = '本次没有涉及需要更新的 CE / Die 组合。'
    }

    if ($null -ne $Plan.CaseRows) { $u.CaseGrid.ItemsSource = $Plan.CaseRows }
    else { $u.CaseGrid.ItemsSource = [Workbench.UsedBlocks.UsedBlockUiBuilder]::BuildCaseRows($Plan) }
    $u.LegendGrid.ItemsSource = $Plan.ColorGroups
    if ($Plan.ColorGroups.Count -gt 0) {
        $u.LegendGrid.SelectedIndex = 0
    } else {
        $u.LegendDetail.Text = '本批没有新增 Block。'
    }

    $scanNotes = New-Object System.Collections.Generic.List[string]
    if ($scan) {
        $summary = "共扫描 $($scan.CsvCount.ToString('N0', $inv)) 个 CSV，匹配 $($scan.MatchedCount.ToString('N0', $inv)) 个，跳过 $($scan.SkippedCount.ToString('N0', $inv)) 个。"
        $u.DataSummary.Text = $summary
        [void]$scanNotes.Add("测试数据`r`n$summary`r`n扫描目录`r`n" + ($scan.Paths -join "`r`n"))
        if ($scan.SkippedExamples.Count -gt 0) {
            [void]$scanNotes.Add("跳过的 CSV 示例`r`n" + ($scan.SkippedExamples -join "`r`n"))
        }
        $newSheets = New-Object 'System.Collections.Generic.HashSet[long]'
        foreach ($c in $Plan.Changes) { if (-not $Plan.Workbook.Sheets.ContainsKey([long]$c.Ce)) { [void]$newSheets.Add([long]$c.Ce) } }
        if ($newSheets.Count -gt 0) {
            $names = @($newSheets | Sort-Object | ForEach-Object { "CE$_" }) -join '、'
            [void]$scanNotes.Add("将新建工作表  $names")
        }
        $newColsLines = New-Object System.Collections.Generic.List[string]
        foreach ($ce in ($Plan.Changes | ForEach-Object { $_.Ce } | Sort-Object -Unique)) {
            $missingDies = New-Object System.Collections.Generic.List[long]
            foreach ($c in $Plan.Changes) {
                if ([long]$c.Ce -ne [long]$ce) { continue }
                $sh = $null
                $hasCol = $false
                if ($Plan.Workbook.Sheets.TryGetValue([long]$ce, [ref]$sh)) { $hasCol = $sh.ColumnsByDie.ContainsKey([long]$c.Die) }
                if (-not $hasCol) { $missingDies.Add([long]$c.Die) }
            }
            if ($missingDies.Count -gt 0) { [void]$newColsLines.Add("CE$ce   Die $(Compact-WbUsedBlocksValues $missingDies)") }
        }
        if ($newColsLines.Count -gt 0) { [void]$scanNotes.Add("将新增 Die 列`r`n" + ($newColsLines -join "`r`n")) }
    }

    $jobNotes = New-Object System.Collections.Generic.List[string]
    for ($i = 0; $i -lt $Plan.Jobs.Count; $i++) {
        $job = $Plan.Jobs[$i]
        $ignLines = @($job.Script.Ignored | ForEach-Object { "  $($_.Name)：$($_.Reason)" }) -join "`r`n"
        if ([string]::IsNullOrEmpty($ignLines)) { $ignLines = '  无' }
        $jobNotes.Add("脚本 $($i + 1)：$($job.Label)`r`n路径：$($job.Path)`r`nDie：$(Compact-WbUsedBlocksValues $job.Dies)`r`n有效 case：$($job.Script.Cases.Count)`r`n忽略项：`r`n$ignLines")
    }

    $info = "校验通过`r`n`r`n脚本：$($Plan.Jobs.Count)`r`n有效 case：$($Plan.Script.Cases.Count)`r`n忽略的配置项：$($Plan.Script.Ignored.Count)`r`n更新 CE / Die 组合：$($Plan.Changes.Count)`r`n新增 block 记录：$($Plan.TotalAdded)`r`n已存在的 block 记录：$($Plan.TotalOverlap)`r`n原列中将去除的重复条目：$($Plan.TotalDuplicates)`r`n`r`n"
    $sections = New-Object System.Collections.Generic.List[string]
    foreach ($part in $scanNotes) { $sections.Add([string]$part) }
    foreach ($part in $jobNotes) { $sections.Add([string]$part) }
    $sections.Add([Workbench.UsedBlocks.UsedBlockEngine]::GetHelpText())
    $u.Notes.Text = $info + ($sections -join "`r`n`r`n")

    $status = "预览完成，新增 $($Plan.TotalAdded.ToString('N0', $inv)) 条 block 记录。"
    if ($scan -and $scan.SkippedCount -gt 0) { $status += "跳过 $($scan.SkippedCount.ToString('N0', $inv)) 个 CSV，详见「校验与说明」。" }
    $u.StatusText.Text = $status
    $u.StatusText.ToolTip = $status
    $u.TabChanges.IsChecked = $true
    Update-WbUsedBlocksMainTabs
    Set-WbUsedBlocksBusy $false
}

function script:Start-WbUsedBlocksAnalyze {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy) { return }
    $u = $s.Ui
    Reset-WbUsedBlocksPreview
    $entries = New-Object 'System.Collections.Generic.List[Workbench.UsedBlocks.UsedBlockScriptEntry]'
    foreach ($row in $s.Jobs) { $entries.Add((New-Object Workbench.UsedBlocks.UsedBlockScriptEntry([string]$row.Path, [string]$row.Dies))) }
    $dataPaths = New-Object 'System.Collections.Generic.List[string]'
    foreach ($p in $s.DataItems) { $dataPaths.Add([string]$p) }

    Start-WbUsedBlocksTask 'analyze' '正在读取输入并校验 CE / Die…' {
        [Workbench.UsedBlocks.UsedBlockEngine]::AnalyzeManyAsync($u.ExcelPath.Text, $entries, $dataPaths,
            [bool]$u.ColorByScript.IsChecked, [bool]$u.ColorByPath.IsChecked, $s.Cts.Token, $s.Progress)
    }
}

function script:Start-WbUsedBlocksExportTo([string]$Destination) {
    $s = $script:UsedBlocks
    if (-not $s -or $s.Busy -or $null -eq $s.Plan) { return }
    Start-WbUsedBlocksTask 'export' '正在生成 Excel 并校验导出结果…' {
        [Workbench.UsedBlocks.UsedBlockEngine]::ExportPlanAsync($s.Plan, $Destination, $s.Cts.Token, $s.Progress)
    }
}

function script:Start-WbUsedBlocksDrop([ValidateSet('dropData','dropExcel','dropJson')][string]$Kind, [string[]]$Paths) {
    if (-not $Paths) { return }
    Start-WbUsedBlocksTask $Kind '正在检查拖入的路径…' {
        [Workbench.UsedBlocks.UsedBlockEngine]::FilterDropAsync($Paths, $Kind, $s.Cts.Token)
    }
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
        $s.Ui.StatusText.Text = $Message
        $s.Ui.StatusText.ToolTip = $Message
        $s.PollTimer.Start()
    } catch {
        $s.Cts.Cancel()
        $s.Cts.Dispose()
        $s.Cts = $null
        $s.Progress = $null
        $s.ActiveKind = ''
        $s.ActiveTask = $null
        Set-WbUsedBlocksBusy $false
        throw
    }
}

function script:Cancel-WbUsedBlocksTask {
    $s = $script:UsedBlocks
    if (-not $s -or -not $s.Busy -or -not $s.Cts) { return }
    if ($s.ActiveTask.IsCompleted) { Update-WbUsedBlocksPoll; return }
    $s.Cts.Cancel()
    $s.Ui.Cancel.IsEnabled = $false
    $s.Ui.StatusText.Text = '正在取消，请稍候…'
    $s.Ui.StatusText.ToolTip = $s.Ui.StatusText.Text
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
    if ($dir) { $dlg.InitialDirectory = $dir }
    $ok = $dlg.ShowDialog($script:Window)
    if ($ok -eq $true) { Start-WbUsedBlocksExportTo $dlg.FileName }
}

function script:Open-WbUsedBlocksOutput {
    $s = $script:UsedBlocks
    if (-not $s -or [string]::IsNullOrEmpty($s.OutputPath)) { return }
    try {
        $folder = [System.IO.Path]::GetDirectoryName($s.OutputPath)
        if ($folder) {
            Start-Process -FilePath 'explorer.exe' -ArgumentList @($folder) -ErrorAction Stop | Out-Null
        }
    } catch {
        if (-not $script:IsAutomatedRun) {
            [void][System.Windows.MessageBox]::Show($script:Window, ('无法打开文件夹：' + $_.Exception.Message), 'Block 清单', 'OK', 'Warning')
        }
    }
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
        $message = $s.Progress.Message
        if ($message -and -not $s.Cts.IsCancellationRequested -and $message -ne $s.Ui.StatusText.Text) {
            $s.Ui.StatusText.Text = $message
            $s.Ui.StatusText.ToolTip = $message
        }
        return
    }
    $s.Progress = $null
    $kind = $s.ActiveKind
    $s.ActiveTask = $null
    $s.ActiveKind = ''
    $s.PollTimer.Stop()
    if ($s.Cts) { try { $s.Cts.Dispose() } catch { }; $s.Cts = $null }
    Set-WbUsedBlocksBusy $false

    if ($task.IsCanceled) {
        $s.Ui.StatusText.Text = '已取消本次处理。'; $s.Ui.StatusText.ToolTip = $s.Ui.StatusText.Text
        return
    }
    try {
        $awaiter = $task.GetAwaiter()
        $result = $awaiter.GetResult()
        if ($kind -like 'drop*') {
            $s.Ui.StatusText.Text = '拖入的路径中没有符合要求的可用项目。'
            if ($result) {
                $s.Ui.StatusText.Text = '已检查拖入的路径。'
                switch ($kind) {
                    'dropData' { Add-WbUsedBlocksDataPaths $result }
                    'dropExcel' { Set-WbUsedBlocksExcelPath $result[0] }
                    'dropJson' { Add-WbUsedBlocksScriptFiles $result }
                }
            }
            $s.Ui.StatusText.ToolTip = $s.Ui.StatusText.Text
        } elseif ($kind -eq 'analyze') {
            Show-WbUsedBlocksPlan $result
        } elseif ($kind -eq 'export') {
            $s.OutputPath = [string]$result
            $u = $s.Ui
            $u.OpenOutput.IsEnabled = $true
            $u.StatusText.Text = '已导出：' + [System.IO.Path]::GetFileName($s.OutputPath)
            $u.StatusText.ToolTip = $s.OutputPath
            $colors = @($s.Plan.ColorGroups | ForEach-Object { $_.Color } | Select-Object -Unique)
            if ($colors.Count -eq 1) {
                $s.LastExportSummary = '本批新增 Block 的填充色为 #' + $colors[0].Substring(2) + '。'
            } elseif ($colors.Count -gt 1) {
                $s.LastExportSummary = "本批新增 Block 使用 $($colors.Count) 种颜色。可在「标色明细」中查看各来源。"
            } else {
                $s.LastExportSummary = '本批没有新增 Block。'
            }
            if (-not $script:IsAutomatedRun) {
                [void][System.Windows.MessageBox]::Show($script:Window,
                    "更新后的清单已保存至`r`n$($s.OutputPath)`r`n`r`n$($s.LastExportSummary)", '导出成功', 'OK', 'Information')
            }
        }
    } catch {
        $ex = Get-WbUsedBlocksInnerError $_
        if ($task.IsCanceled -or ($ex -is [System.OperationCanceledException])) {
            $s.Ui.StatusText.Text = '已取消本次处理。'; $s.Ui.StatusText.ToolTip = $s.Ui.StatusText.Text
            return
        }
        $msg = $(if ($ex) { $ex.Message } else { $_.Exception.Message })
        if (-not $msg) { $msg = [string]$_ }
        if ($kind -eq 'export' -and $ex -and ($ex -is [System.IO.IOException] -or $ex -is [System.UnauthorizedAccessException])) {
            $msg = "无法写入或读取文件。请关闭占用文件的程序、检查文件夹权限，或换用新文件名重试。`r`n`r`n" + $msg
        }
        $s.LastStatusError = $msg
        if ($kind -eq 'analyze' -or ($ex -and $ex -is [Workbench.UsedBlocks.UsedBlockValidationException])) {
            Reset-WbUsedBlocksPreview
        }
        $s.Ui.StatusText.Text = '处理未完成，请按提示修改后重试。'
        $s.Ui.StatusText.ToolTip = $msg
        $s.Ui.Notes.Text = "处理未完成`r`n`r`n$msg`r`n`r`n" + [Workbench.UsedBlocks.UsedBlockEngine]::GetHelpText()
        $s.Ui.TabNotes.IsChecked = $true
        Update-WbUsedBlocksMainTabs
        if (-not $script:IsAutomatedRun) {
            [void][System.Windows.MessageBox]::Show($script:Window, $msg, '需要修改后重试', 'OK', 'Error')
        }
    }
}

function script:Initialize-WbUsedBlocksSupport($Root) {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    $u = $s.Ui

    foreach ($tab in @($u.TabConfig, $u.TabChanges, $u.TabCases, $u.TabNotes, $u.TabLegend)) {
        $tab.Add_Checked({ Update-WbUsedBlocksMainTabs })
    }
    foreach ($stab in @($u.SourceTabData, $u.SourceTabJson)) {
        $stab.Add_Checked({ Update-WbUsedBlocksSourceTabs })
    }
    foreach ($cb in @($u.ColorByPath, $u.ColorByScript)) {
        $cb.Add_Checked({ if ($script:UsedBlocks -and -not $script:UsedBlocks.Busy) { Reset-WbUsedBlocksPreview } })
        $cb.Add_Unchecked({ if ($script:UsedBlocks -and -not $script:UsedBlocks.Busy) { Reset-WbUsedBlocksPreview } })
    }

    $u.ChooseExcel.Add_Click({
        $s = $script:UsedBlocks
        if (-not $s -or $s.Busy) { return }
        $dlg = New-Object Microsoft.Win32.OpenFileDialog
        $dlg.Title = '选择测试前的使用过 Block 清单'
        $dlg.Filter = 'Excel 工作簿 (*.xlsx)|*.xlsx'
        $dlg.CheckFileExists = $true
        $cur = $s.Ui.ExcelPath.Text
        if ($cur) {
            $dir = [System.IO.Path]::GetDirectoryName($cur)
            if ($dir) { $dlg.InitialDirectory = $dir }
        }
        $ok = $dlg.ShowDialog($script:Window)
        if ($ok -eq $true) { Set-WbUsedBlocksExcelPath $dlg.FileName }
    })

    $u.AddData.Add_Click({
        $s = $script:UsedBlocks
        if (-not $s -or $s.Busy) { return }
        try {
            $hwnd = [IntPtr]::Zero
            if ($script:Window) {
                $helper = New-Object System.Windows.Interop.WindowInteropHelper($script:Window)
                $hwnd = $helper.Handle
            }
            $paths = [Workbench.UsedBlocks.UsedBlockFolderPicker]::PickFolders($hwnd, $s.LastDataLocation)
            if ($paths -and $paths.Count -gt 0) {
                $parent = [System.IO.Path]::GetDirectoryName([string]$paths[0])
                if ($parent) { $s.LastDataLocation = $parent }
                Add-WbUsedBlocksDataPaths ([string[]]$paths)
            }
        } catch {
            if (-not $script:IsAutomatedRun) {
                [void][System.Windows.MessageBox]::Show($script:Window, $_.Exception.Message, '无法选择目录', 'OK', 'Error')
            }
        }
    })
    $u.RemoveData.Add_Click({ Remove-WbUsedBlocksDataSelection })
    $u.DataGrid.Add_KeyDown({
        param($sender, $e)
        if ($e.Key -eq [System.Windows.Input.Key]::Delete) { Remove-WbUsedBlocksDataSelection; $e.Handled = $true }
    })

    $u.AddScripts.Add_Click({
        $s = $script:UsedBlocks
        if (-not $s -or $s.Busy) { return }
        $dlg = New-Object Microsoft.Win32.OpenFileDialog
        $dlg.Title = '添加测试脚本（支持多选）'
        $dlg.Filter = 'JSON 测试脚本 (*.json)|*.json|所有文件 (*.*)|*.*'
        $dlg.Multiselect = $true
        $dlg.CheckFileExists = $true
        $ok = $dlg.ShowDialog($script:Window)
        if ($ok -eq $true -and $dlg.FileNames.Count -gt 0) { Add-WbUsedBlocksScriptFiles ([string[]]$dlg.FileNames) }
    })
    $u.RemoveScripts.Add_Click({ Remove-WbUsedBlocksScriptsSelection })
    $u.SelectAllScripts.Add_Click({ Select-WbUsedBlocksAllScripts })
    $u.JobGrid.Add_SelectionChanged({ Sync-WbUsedBlocksDieEditor })
    $u.JobGrid.Add_PreviewKeyDown({
        param($sender, $e)
        if ($e.Key -eq [System.Windows.Input.Key]::A -and ([System.Windows.Input.Keyboard]::Modifiers -band [System.Windows.Input.ModifierKeys]::Control) -ne 0) {
            Select-WbUsedBlocksAllScripts; $e.Handled = $true
        } elseif ($e.Key -eq [System.Windows.Input.Key]::Delete) {
            Remove-WbUsedBlocksScriptsSelection; $e.Handled = $true
        }
    })
    $u.DieEditor.Add_TextChanged({
        $s = $script:UsedBlocks
        if (-not $s -or $s.SettingEditor -or $s.Busy) { return }
        $selected = @($s.Ui.JobGrid.SelectedItems)
        if ($selected.Count -eq 0) { return }
        $value = $s.Ui.DieEditor.Text
        foreach ($row in $selected) { $row.Dies = $value }
        Reset-WbUsedBlocksPreview
        $s.Ui.SelectionHint.Text = "已将输入写入 $($selected.Count) 个选中脚本。点击「解析并预览」进行校验。"
    })
    $u.DieEditor.Add_KeyDown({
        param($sender, $e)
        if ($e.Key -eq [System.Windows.Input.Key]::Return) { $e.Handled = $true; Start-WbUsedBlocksAnalyze }
    })

    # 拖放添加（文件夹、JSON、xlsx）
    $dragOverCopy = {
        param($sender, $e)
        if ($e.Data.GetDataPresent([System.Windows.DataFormats]::FileDrop)) {
            $e.Effects = [System.Windows.DragDropEffects]::Copy
        } else {
            $e.Effects = [System.Windows.DragDropEffects]::None
        }
        $e.Handled = $true
    }
    $u.DataGrid.Add_DragOver($dragOverCopy)
    $u.DataGrid.Add_Drop({
        param($sender, $e)
        $e.Handled = $true
        if (-not $e.Data.GetDataPresent([System.Windows.DataFormats]::FileDrop)) { return }
        Start-WbUsedBlocksDrop 'dropData' ($e.Data.GetData([System.Windows.DataFormats]::FileDrop))
    })
    foreach ($target in @($u.ExcelCard, $u.ExcelPath)) {
        $target.Add_DragOver($dragOverCopy)
        $target.Add_Drop({
            param($sender, $e)
            $e.Handled = $true
            if (-not $e.Data.GetDataPresent([System.Windows.DataFormats]::FileDrop)) { return }
            Start-WbUsedBlocksDrop 'dropExcel' ($e.Data.GetData([System.Windows.DataFormats]::FileDrop))
        })
    }
    $u.JobGrid.Add_DragOver($dragOverCopy)
    $u.JobGrid.Add_Drop({
        param($sender, $e)
        $e.Handled = $true
        if (-not $e.Data.GetDataPresent([System.Windows.DataFormats]::FileDrop)) { return }
        Start-WbUsedBlocksDrop 'dropJson' ($e.Data.GetData([System.Windows.DataFormats]::FileDrop))
    })

    # 右键菜单（共享 Menu.Base / MenuItem.Base 主题样式）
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
        @('添加数据目录…', { $script:UsedBlocks.Ui.AddData.RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent)) }),
        @('移除选中', { Remove-WbUsedBlocksDataSelection }),
        @('复制选中路径', { Copy-WbUsedBlocksSelectedPath $script:UsedBlocks.Ui.DataGrid.SelectedItems $null })
    )
    $u.JobGrid.ContextMenu = & $newMenu @(
        @('添加 JSON 脚本…', { $script:UsedBlocks.Ui.AddScripts.RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent)) }),
        @('全选', { Select-WbUsedBlocksAllScripts }),
        @('移除选中', { Remove-WbUsedBlocksScriptsSelection }),
        @('复制选中脚本路径', { Copy-WbUsedBlocksSelectedPath $script:UsedBlocks.Ui.JobGrid.SelectedItems 'Path' })
    )

    $u.ChangeGrid.Add_SelectionChanged({ Show-WbUsedBlocksChangeDetail })
    $u.LegendGrid.Add_SelectionChanged({ Show-WbUsedBlocksLegendDetail })
    $u.ShowLegend.Add_Click({ $s = $script:UsedBlocks; if (-not $s) { return }; $s.Ui.TabLegend.IsChecked = $true; Update-WbUsedBlocksMainTabs })
    $u.Cancel.Add_Click({ Cancel-WbUsedBlocksTask })
    $u.Analyze.Add_Click({ Start-WbUsedBlocksAnalyze })
    $u.Export.Add_Click({ Start-WbUsedBlocksExport })
    $u.OpenOutput.Add_Click({ Open-WbUsedBlocksOutput })

    $s.PollTimer.Add_Tick({ Update-WbUsedBlocksPoll })
    $s.Initialized = $true
    Update-WbUsedBlocksSourceTabs
    Update-WbUsedBlocksMainTabs
    Set-WbUsedBlocksBusy $false
    $u.StatusText.Text = $s.DefaultDataHint
}

function script:Stop-WbUsedBlocksSupport {
    $s = $script:UsedBlocks
    if (-not $s) { return }
    try { if ($s.PollTimer) { $s.PollTimer.Stop() } } catch { }
    try { if ($s.Cts) { $s.Cts.Cancel() } } catch { }
}
