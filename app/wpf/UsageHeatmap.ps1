# 用量页的周历布局和交互，数据来自 UsageStore 的本地日期分桶。
# 格子着色跟随指标条当前选中的指标（与 CC Switch 的趋势图/热力图共用指标一致）。
function Initialize-WbUsageHeatmap {
    param($View, [scriptblock]$QueryAction)

    $root = $View.Root
    $state = $View.Heatmap
    $dayGrid = $root.FindName('UsageHeatmapDays')
    $monthGrid = $root.FindName('UsageHeatmapMonths')
    $style = $root.FindResource('Usage.HeatmapDay')
    $selectDay = ${function:Set-WbUsageHeatmapSelection}
    $paint = ${function:Update-WbUsageHeatmap}
    $dayClick = {
        param($sender, $eventArgs)
        $shift = [bool]([System.Windows.Input.Keyboard]::Modifiers -band [System.Windows.Input.ModifierKeys]::Shift)
        & $selectDay -View $View -Date $sender.Tag -Extend:$shift
        & $QueryAction
    }.GetNewClosure()

    for ($week = 0; $week -lt 53; $week++) {
        $dayGrid.ColumnDefinitions.Add([System.Windows.Controls.ColumnDefinition]::new())
        $monthGrid.ColumnDefinitions.Add([System.Windows.Controls.ColumnDefinition]::new())
    }
    for ($day = 0; $day -lt 7; $day++) {
        $dayGrid.RowDefinitions.Add([System.Windows.Controls.RowDefinition]::new())
    }
    for ($index = 0; $index -lt 371; $index++) {
        $button = [System.Windows.Controls.Button]::new()
        $button.Style = $style
        $button.Content = 0.0
        $button.TabIndex = $index
        $button.Add_Click($dayClick)
        [System.Windows.Controls.Grid]::SetRow($button, $index % 7)
        [System.Windows.Controls.Grid]::SetColumn($button, [int][Math]::Floor($index / 7))
        [void]$dayGrid.Children.Add($button)
    }
    $legend = $root.FindName('UsageHeatmapLegend')
    foreach ($entry in @('少', 0.0, 0.28, 0.48, 0.72, 1.0, '多')) {
        if ($entry -is [string]) {
            $label = [System.Windows.Controls.TextBlock]::new()
            $label.Style = $root.FindResource('Usage.HeatmapLabel')
            $label.Text = $entry
            $label.Margin = '3,0'
            [void]$legend.Children.Add($label)
        } else {
            $swatch = [System.Windows.Controls.Button]::new()
            $swatch.Style = $style
            $swatch.Content = $entry
            $swatch.Width = 10
            $swatch.Height = 10
            $swatch.BorderThickness = '0'
            $swatch.Focusable = $false
            $swatch.IsHitTestVisible = $false
            [void]$legend.Children.Add($swatch)
        }
    }

    $unknownLabel = [System.Windows.Controls.TextBlock]::new()
    $unknownLabel.Style = $root.FindResource('Usage.HeatmapLabel')
    $unknownLabel.Text = '■ 未知'
    $unknownLabel.Margin = '8,0,0,0'
    $unknownLabel.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.Orange')
    [void]$legend.Children.Add($unknownLabel)
    $state.UnknownLegend = $unknownLabel

    $root.FindName('UsageHeatmapClear').Add_Click({
        & $selectDay -View $View
        & $QueryAction
    }.GetNewClosure())
}

function Set-WbUsageHeatmapSelection {
    param($View, [Nullable[datetime]]$Date, [switch]$Extend)

    $state = $View.Heatmap
    if ($null -eq $Date -or (-not $Extend -and $state.Start -eq $Date -and $state.End -eq $Date)) {
        $state.Anchor = $null
        $state.Start = $null
        $state.End = $null
    } else {
        if (-not $Extend -or $null -eq $state.Anchor) { $state.Anchor = $Date }
        $state.Start = [datetime]::new([Math]::Min($state.Anchor.Ticks, $Date.Ticks))
        $state.End = [datetime]::new([Math]::Max($state.Anchor.Ticks, $Date.Ticks))
    }
    $View.Page = 1
    $View.Root.FindName('UsageDetailOverlay').Visibility = 'Collapsed'
    Update-WbUsageHeatmap $View
}

function Update-WbUsageHeatmap {
    param($View)

    $root = $View.Root
    $state = $View.Heatmap
    $active = ([string]$View.Range -eq 'heatmap')
    $heatmap = $root.FindName('UsageHeatmap')
    $chart = $root.FindName('UsageChart')
    $empty = $root.FindName('UsageChartEmpty')
    if (-not $active) {
        if ($heatmap) { $heatmap.Visibility = 'Collapsed' }
        return
    }
    $chart.Visibility = 'Collapsed'

    $metricKey = [string]$View.MetricKey
    $field = Get-WbUsageMetricField -View $View -Key $metricKey
    $metricLabel = Get-WbUsageMetricLabel -View $View -Key $metricKey
    $root.FindName('UsageChartTitle').Text = '用量热力图 · ' + $metricLabel

    $series = @(Get-WbUsageField $View.Data 'Series')
    $isTrae = [bool](Get-WbUsageField $View.Data 'IsTrae')
    if (($View.App -eq 'trae' -and -not (Get-WbUsageField $View.Data 'ExportedUtc')) -or (Get-WbUsageField $View.Data 'Range') -ne 'heatmap' -or -not $series.Count) {
        $heatmap.Visibility = 'Collapsed'
        $empty.Text = if ($View.App -eq 'trae') { 'TRAE 暂无逐日用量数据，可查看套餐额度' } elseif ($View.Busy) { '正在读取逐日用量…' } else { '暂无逐日用量数据' }
        $empty.Visibility = 'Visible'
        return
    }

    $empty.Visibility = 'Collapsed'
    if (-not $state.Initialized) {
        Initialize-WbUsageHeatmap -View $View -QueryAction $state.QueryAction
        $state.Initialized = $true
    }
    $heatmap.Visibility = 'Visible'
    $culture = [Globalization.CultureInfo]::InvariantCulture
    $first = [datetime]::ParseExact($series[0].Label, 'yyyy-MM-dd', $culture)
    if ($state.FirstDate -ne $first) {
        $monthGrid = $root.FindName('UsageHeatmapMonths')
        $monthGrid.Children.Clear()
        $monthStyle = $root.FindResource('Usage.HeatmapLabel')
        $last = $first.AddDays($series.Count - 1)
        for ($month = $first; $month -le $last; $month = $month.AddDays(1 - $month.Day).AddMonths(1)) {
            $label = [System.Windows.Controls.TextBlock]::new()
            $label.Style = $monthStyle
            $label.Text = $month.Month.ToString() + '月'
            $column = [int][Math]::Floor(($month - $first).TotalDays / 7)
            [System.Windows.Controls.Grid]::SetColumn($label, [Math]::Min(50, $column))
            [System.Windows.Controls.Grid]::SetColumnSpan($label, 3)
            [void]$monthGrid.Children.Add($label)
        }
        $state.FirstDate = $first
    }

    $paintedKey = $field
    $changed = -not [object]::ReferenceEquals($state.PaintedData, $View.Data) -or $state.PaintedKey -ne $paintedKey
    $cells = $root.FindName('UsageHeatmapDays').Children
    if ($changed) {
        $positive = @($series | ForEach-Object { $_.$field } | Where-Object { $_ -gt 0 } | Sort-Object)
        $cutoffs = @(0.25, 0.5, 0.75 | ForEach-Object {
            if ($positive.Count) { $positive[[int][Math]::Floor(($positive.Count - 1) * $_)] }
        })
        $hasUnknown = $false
        for ($index = 0; $index -lt $cells.Count; $index++) {
            $button = $cells[$index]
            $button.Visibility = if ($index -lt $series.Count) { 'Visible' } else { 'Collapsed' }
            if ($index -ge $series.Count) { continue }
            $point = $series[$index]
            $button.Tag = $first.AddDays($index)
            $value = $point.$field
            $button.Content = if ($null -eq $value -or $value -le 0) { 0.0 } elseif ($value -ge $cutoffs[2]) { 1.0 } elseif ($value -ge $cutoffs[1]) { 0.72 } elseif ($value -ge $cutoffs[0]) { 0.48 } else { 0.28 }
            $unknown = $null -eq $value -and $point.RequestCount -gt 0
            $hasUnknown = $hasUnknown -or $unknown
            $button.SetResourceReference([System.Windows.Controls.Control]::BackgroundProperty, $(if ($unknown) { 'Brush.Orange' } else { 'Brush.Line' }))
            $rateText = if ($null -ne $point.CacheHitRate) { '{0:0.0}%' -f $point.CacheHitRate } else { '—' }
            $detail = '{0}  ·  {1} 次请求  ·  {2} Token  ·  成本 {3}  ·  命中率 {4}' -f
                $point.Label, (Format-WbUsageNumber $point.RequestCount), (Format-WbUsageNumber $point.TotalTokens), (Format-WbUsageCost $point.CostUsd), $rateText
            $button.IsEnabled = -not $point.OutsideRange
            if ($isTrae) {
                $detail = if ($point.OutsideRange) { $point.Label + ' · 不在近 30 天导出范围' } else {
                    '{0} · {1} 条 · {2} 次模型调用 · 实际 Token {3} · 计费 Token {4} · 读取缓存 {5}' -f $point.Label,(Format-WbUsageNumber $point.Records),(Format-WbUsageNumber $point.RequestCount),(Format-WbUsageNumber $point.TotalTokens),(Format-WbTraeBillable $point.BillableTokens),(Format-WbUsageNumber $point.CacheReadTokens)
                }
                [System.Windows.Controls.ToolTipService]::SetShowOnDisabled($button,$true)
            }
            $button.ToolTip = $detail
            [System.Windows.Automation.AutomationProperties]::SetName($button, $detail)
        }
        $state.UnknownLegend.Visibility = if ($hasUnknown) { 'Visible' } else { 'Collapsed' }
        $state.PaintedData = $View.Data
        $state.PaintedKey = $paintedKey
    }

    $hasSelection = $null -ne $state.Start
    for ($index = 0; $index -lt $series.Count; $index++) {
        $button = $cells[$index]
        $inside = $hasSelection -and $button.Tag -ge $state.Start -and $button.Tag -le $state.End
        $button.BorderThickness = if ($inside) { '1.5' } else { '0' }
    }
    $selectionLabel = if (-not $hasSelection) { '选择一天，或按住 Shift 点击选区间' } elseif ($state.Start -eq $state.End) {
        '已选 ' + $state.Start.ToString('yyyy-MM-dd', $culture)
    } else {
        '已选 ' + $state.Start.ToString('yyyy-MM-dd', $culture) + ' 至 ' + $state.End.ToString('yyyy-MM-dd', $culture)
    }
    if ($hasSelection) {
        $sumTokens = [double]0; $sumRequests = [double]0; $sumMetric = [double]0
        foreach ($point in $series) {
            $d = [datetime]::MinValue
            if (-not [datetime]::TryParseExact($point.Label, 'yyyy-MM-dd', $culture, [Globalization.DateTimeStyles]::None, [ref]$d)) { continue }
            if ($d -lt $state.Start -or $d -gt $state.End) { continue }
            $sumTokens += [double]$point.TotalTokens
            if ($null -ne $point.RequestCount) { $sumRequests += [double]$point.RequestCount }
            $v = $point.$field
            if ($null -ne $v) { $sumMetric += [double]$v }
        }
        $selectionLabel += ' · ' + (Format-WbUsageCompact $sumTokens) + ' Token · ' + (Format-WbUsageNumber $sumRequests) + ' 次请求'
    }
    if ($isTrae -and -not $hasSelection) { $selectionLabel = '仅显示近 30 天导出范围' }
    $root.FindName('UsageHeatmapSelection').Text = $selectionLabel
    $root.FindName('UsageHeatmapClear').Visibility = if ($hasSelection) { 'Visible' } else { 'Collapsed' }
}
