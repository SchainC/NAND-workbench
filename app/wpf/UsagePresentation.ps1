. (Join-Path $PSScriptRoot 'UsageHeatmap.ps1')

function Get-WbUsageField {
    param([object]$Object, [string]$Name)
    if ($null -eq $Object) { return $null }
    if ($Object -is [System.Collections.IDictionary]) {
        if ($Object.Contains($Name)) { return $Object[$Name] }
        return $null
    }
    $property = $Object.PSObject.Properties[$Name]
    if ($property) { return $property.Value }
    return $null
}

function Format-WbUsageNumber {
    param([object]$Value)
    if ($null -eq $Value) { return '—' }
    try { return ([double]$Value).ToString('N0', [Globalization.CultureInfo]::CurrentCulture) } catch { return '—' }
}

function Format-WbUsageQuotaNumber {
    param([object]$Value)
    try { return ([decimal]$Value).ToString('0.############################', [Globalization.CultureInfo]::CurrentCulture) } catch { return '—' }
}

function Format-WbUsageCost {
    param([object]$Value)
    if ($null -eq $Value) { return '—' }
    try { return ('$' + ([double]$Value).ToString('N4', [Globalization.CultureInfo]::InvariantCulture)) } catch { return '—' }
}

function Get-WbUsagePresentationQuery {
    param([AllowNull()][object]$View = $script:WbUsagePresentationActiveView)
    if ($null -eq $View) { throw 'Get-WbUsagePresentationQuery requires an initialized usage view.' }
    $search = ''
    if ($View.TableTab -eq 'rows') { $search = [string]$View.Search }
    return [pscustomobject]@{
        Range = [string]$View.Range
        SelectionStart = $View.Heatmap.Start
        SelectionEnd = $View.Heatmap.End
        App = [string]$View.App
        Model = $View.Model
        Search = $search
        Page = [int]$View.Page
        PageSize = [int]$View.PageSize
    }
}

function Initialize-WbUsagePresentation {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][System.Windows.FrameworkElement]$Root,
        [Parameter(Mandatory = $true)][scriptblock]$OnQuery,
        [Parameter(Mandatory = $true)][scriptblock]$OnSync,
        [Parameter(Mandatory = $true)][scriptblock]$OnSettings,
        [Parameter(Mandatory = $true)][scriptblock]$OnOpenOfficial,
        [Parameter(Mandatory = $true)][scriptblock]$OnCalibrate
    )

    $view = [pscustomobject]@{
        Root = $Root; OnQuery = $OnQuery; OnSync = $OnSync; OnSettings = $OnSettings
        OnOpenOfficial = $OnOpenOfficial; OnCalibrate = $OnCalibrate
        Range = 'today'; App = 'all'; Model = $null; Search = ''; Page = 1; PageSize = 50
        TableTab = 'rows'; Data = $null; Quota = $null; StatusText = '待查询'; Busy = $false
        Rendering = $false; ColumnsOpen = $false; ChartCollapsed = $false
        Heatmap = @{ Metric = 'TotalTokens'; Anchor = $null; Start = $null; End = $null }
        ColumnVisibility = @{ rows = @{}; models = @{} }; ColumnVisibilityTab = 'rows'; QueryCorrectionPending = $false; QueryCommand = $null
        LastDetail = $null
    }
    $script:WbUsagePresentationActiveView = $view
    $queryCommand = Get-Command Get-WbUsagePresentationQuery -CommandType Function
    $view.QueryCommand = $queryCommand
    $find = { param([string]$Name) $Root.FindName($Name) }.GetNewClosure()
    $queryAction = {
        try {
            $query = & $queryCommand -View $view
            [void]$view.OnQuery.Invoke($query)
        } catch {
            $scriptStack = [string]$_.ScriptStackTrace
            throw ('Usage presentation query callback failed: ' + $_.Exception.Message + $(if ($scriptStack) { ' | PowerShell stack: ' + $scriptStack } else { '' }))
        }
    }.GetNewClosure()

    $view.Heatmap.QueryAction = $queryAction
    $range = & $find 'UsageRange'
    $range.Add_SelectionChanged({
        if ($view.Rendering) { return }
        $item = $range.SelectedItem
        if ($item -and $item.Tag) {
            $view.Range = [string]$item.Tag
            $view.Heatmap.Anchor = $view.Heatmap.Start = $view.Heatmap.End = $null
            $view.Page = 1
            & $queryAction
        }
    }.GetNewClosure())

    foreach ($entry in @(@('UsageAppAll','all'), @('UsageAppClaude','claude'), @('UsageAppTrae','trae'))) {
        $radio = & $find $entry[0]
        $appValue = $entry[1]
        $radio.Add_Checked({
            if ($view.Rendering) { return }
            if ($view.App -ne $appValue) {
                if ($view.App -eq 'trae' -or $appValue -eq 'trae') {
                    $view.Model = $null; $view.Search = ''
                    $view.Heatmap.Metric = 'TotalTokens'
                    $view.Heatmap.Anchor = $view.Heatmap.Start = $view.Heatmap.End = $null
                    (& $find 'UsageDetailDrawer').Visibility = 'Collapsed'
                }
                $view.App = $appValue; $view.Page = 1; & $queryAction
            }
        }.GetNewClosure())
    }

    $modelCombo = & $find 'UsageModel'
    $modelCombo.Add_SelectionChanged({
        if ($view.Rendering) { return }
        try {
            $selected = $modelCombo.SelectedItem
            $newModel = if ($selected -and $selected.Tag) { [string]$selected.Tag } else { $null }
            if ($newModel -ne $view.Model) { $view.Model = $newModel; $view.Page = 1; & $queryAction }
        } catch {
            $scriptStack = [string]$_.ScriptStackTrace
            throw ('Usage model selection callback failed: ' + $_.Exception.Message + $(if ($scriptStack) { ' | PowerShell stack: ' + $scriptStack } else { '' }))
        }
    }.GetNewClosure())

    (& $find 'UsageSync').Add_Click({ [void]$view.OnSync.Invoke() }.GetNewClosure())
    (& $find 'UsageSettings').Add_Click({ [void]$view.OnSettings.Invoke() }.GetNewClosure())
    (& $find 'UsageOfficial').Add_Click({ [void]$view.OnOpenOfficial.Invoke() }.GetNewClosure())
    (& $find 'UsageCalibrate').Add_Click({ [void]$view.OnCalibrate.Invoke() }.GetNewClosure())

    $searchBox = & $find 'UsageSearch'
    $searchBox.Add_TextChanged({
        if ($view.Rendering -or $view.TableTab -ne 'rows') { return }
        $view.Search = [string]$searchBox.Text; $view.Page = 1; & $queryAction
    }.GetNewClosure())

    foreach ($entry in @(@('UsageTabRows','rows'), @('UsageTabModels','models'))) {
        $tab = & $find $entry[0]
        $tabValue = [string]$entry[1]
        $tab.Add_Checked({
            if ($view.Rendering) { return }
            if ($view.TableTab -ne $tabValue) {
                $view.TableTab = $tabValue
                $searchBox.IsEnabled = ($tabValue -eq 'rows')
                $view.Page = 1
                & $queryAction
            }
        }.GetNewClosure())
    }

    $grid = & $find 'UsageGrid'
    $getFieldScript = (Get-Command Get-WbUsageField -CommandType Function).ScriptBlock
    $showDetailScript = (Get-Command Show-WbUsageDetail -CommandType Function).ScriptBlock
    (& $find 'UsageBilling').Add_Click({ [void]$showDetailScript.Invoke($view, $null) }.GetNewClosure())
    $grid.Add_MouseDoubleClick({
        if ($view.TableTab -eq 'models') {
            $modelName = [string]$getFieldScript.Invoke($grid.SelectedItem, 'Model')[0]
            if ($modelName) {
                $view.Model = $modelName; $view.TableTab = 'rows'; $view.Page = 1; $view.Search = ''
                $view.Rendering = $true
                try {
                    $searchBox.Text = ''
                    (& $find 'UsageTabRows').IsChecked = $true
                    (& $find 'UsageTabModels').IsChecked = $false
                    $searchBox.IsEnabled = $true
                    foreach ($item in $modelCombo.Items) {
                        if ([string]$item.Tag -eq $modelName) { $modelCombo.SelectedItem = $item; break }
                    }
                } finally { $view.Rendering = $false }
                & $queryAction
            }
        } elseif ($grid.SelectedItem) {
            $view.LastDetail = $grid.SelectedItem
            [void]$showDetailScript.Invoke($view, $grid.SelectedItem)
        }
    }.GetNewClosure())

    $toggle = & $find 'UsageChartToggle'
    $toggle.Add_Click({
        $view.ChartCollapsed = -not $view.ChartCollapsed
        $panel = & $find 'UsageChartPanel'
        $panel.Visibility = if ($view.ChartCollapsed) { [System.Windows.Visibility]::Collapsed } else { [System.Windows.Visibility]::Visible }
        $toggle.Content = if ($view.ChartCollapsed) { '⌄' } else { '⌃' }
        [System.Windows.Automation.AutomationProperties]::SetName($toggle, $(if ($view.ChartCollapsed) { '展开趋势' } else { '折叠趋势' }))
    }.GetNewClosure())

    $columnButton = & $find 'UsageColumnsButton'
    $columnButton.Add_Click({
        $menu = & $find 'UsageColumnMenu'
        $view.ColumnsOpen = -not $view.ColumnsOpen
        $menu.Visibility = if ($view.ColumnsOpen) { [System.Windows.Visibility]::Visible } else { [System.Windows.Visibility]::Collapsed }
    }.GetNewClosure())
    (& $find 'UsageDetailClose').Add_Click({ (& $find 'UsageDetailDrawer').Visibility = [System.Windows.Visibility]::Collapsed }.GetNewClosure())

    foreach ($entry in @(@('UsagePageFirst',1), @('UsagePagePrev',-1), @('UsagePageNext',1))) {
        $button = & $find $entry[0]
        $direction = $entry[1]
        $button.Add_Click({
            if ($direction -eq 1 -and $button.Name -eq 'UsagePageFirst') { $view.Page = 1 }
            elseif ($button.Name -eq 'UsagePageFirst') { $view.Page = 1 }
            else { $view.Page = [Math]::Max(1, $view.Page + $direction) }
            & $queryAction
        }.GetNewClosure())
    }

    return $view
}

function Show-WbUsageDetail {
    param([object]$View, [object]$Row)
    $fields = $View.Root.FindName('UsageDetailFields')
    $fields.Children.Clear()
    $keys = @(
        @('记录 ID','Id'), @('时间 (UTC)','TimestampUtc'), @('模型','Model'), @('成本 USD','CostText'),
        @('输入 Token','InputText'), @('输出 Token','OutputText'), @('缓存写入','CacheWriteText'),
        @('缓存读取','CacheReadText'), @('缓存命中率','CacheHitRateText'), @('结束原因','StopReason')
    )
    $title = $View.Root.FindName('UsageDetailTitle')
    $title.Text = '请求详情'
    if ($null -eq $Row) {
        $title.Text = 'TRAE 账期详情 · 不随日期筛选'
        $Row = [ordered]@{'CUE 总消耗（Token）'=(Format-WbUsageNumber $View.Data.CueTokens)}
        if ($View.Data.OveragePanel) { $Row['本期超额用量'] = $View.Data.OveragePanel }
        if ($View.Data.EnterprisePanel) { $Row['企业内置模型'] = $View.Data.EnterprisePanel }
        foreach ($item in $View.Data.BillingModels) { $Row['本期 · ' + $item.model] = '￥' + $item.used }
        foreach ($group in @($View.Data.Periods) + @($View.Data.Limits)) {
            if (-not $group) { continue }
            $prefix = if ($group.'周期') { $group.'周期' } else { '配额' }
            foreach ($prop in ($group.PSObject.Properties | Sort-Object Name)) {
                if ($prop.Name -ne '周期') { $Row["$prefix · $($prop.Name)"] = $prop.Value }
            }
        }
        $keys = foreach ($name in $Row.Keys) { ,@($name,$name) }
    } elseif ($View.Data.IsTrae) {
        $title.Text = 'TRAE 用量详情'
        $keys = @(
            @('时间（北京时间）','TimeLocal'), @('模型','Model'), @('客户端','Client'), @('消耗来源','Source'),
            @('Token 消耗','TotalTokensText'), @('调用模型次数','RequestText'),
            @('输入 Token','InputText'), @('输出 Token','OutputText'), @('读取 Cache Token','CacheReadText'),
            @('缓存写入/命中 Token','CacheWriteText'), @('折前 Token 消耗','OriginalTokens'),
            @('折前输入','OriginalInput'), @('折前输出','OriginalOutput'), @('折前读取缓存','OriginalRead'),
            @('折前缓存写入/命中','OriginalWrite'), @('Session ID','Id')
        )
    }
    foreach ($pair in $keys) {
        $label = New-Object System.Windows.Controls.TextBlock
        $label.Text = [string]$pair[0]; $label.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.TextMuted'); $label.FontSize = 10.5; $label.Margin = '0,5,0,1'
        $value = New-Object System.Windows.Controls.TextBlock
        $value.Text = [string](Get-WbUsageField $Row $pair[1]); if (-not $value.Text) { $value.Text = '—' }
        $value.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.Text'); $value.FontSize = 12; $value.TextWrapping = 'Wrap'; $value.Margin = '0,0,0,3'
        [void]$fields.Children.Add($label); [void]$fields.Children.Add($value)
    }
    $View.Root.FindName('UsageDetailDrawer').Visibility = [System.Windows.Visibility]::Visible
}

function Set-WbUsagePresentationData {
    [CmdletBinding()]
    param(
        [AllowNull()][object]$View = $script:WbUsagePresentationActiveView,
        [Parameter(Mandatory = $true)][object]$Data,
        [AllowNull()][object]$Quota,
        [AllowEmptyString()][string]$StatusText = '',
        [switch]$Busy
    )
    if ($null -eq $View) { throw 'Set-WbUsagePresentationData requires an initialized usage view.' }
    $incompatibleModel = $false
    $View.Rendering = $true
    try {
        $View.Data = $Data; $View.Quota = $Quota; $View.Busy = [bool]$Busy; $View.StatusText = $StatusText
        $root = $View.Root
        $summary = Get-WbUsageField $Data 'Summary'
        $unpriced = Get-WbUsageField $summary 'UnpricedCount'
        $cost = Get-WbUsageField $summary 'CostUsd'
        $trae = $View.App -eq 'trae'
        $unknownTrae = $trae -and -not ($Data.IsTrae -and $Data.ExportedUtc)
        $root.FindName('UsageBilling').Visibility = if ($trae -and -not $unknownTrae) { 'Visible' } else { 'Collapsed' }
        $root.FindName('UsageCostLabel').Text = if ($trae) { '用量记录' } else { '记录成本 · USD' }
        $root.FindName('UsageRequestLabel').Text = if ($trae) { '模型调用次数' } else { '请求数' }
        $root.FindName('UsageCacheLabel').Text = if ($trae) { '读取缓存 Token' } else { '缓存命中率' }
        $root.FindName('UsageTabRows').Content = if ($trae) { '用量明细' } else { '请求明细' }
        $root.FindName('UsageCost').Text = if ($unknownTrae -or $null -eq $cost -or ([double]$unpriced -gt 0)) { '—' } else { Format-WbUsageCost $cost }
        $root.FindName('UsageRequests').Text = if ($unknownTrae) { '—' } else { Format-WbUsageNumber (Get-WbUsageField $summary 'RequestCount') }
        $models = @(Get-WbUsageField $Data 'Models')
        $tokenTotal = [double]0; $hasTokens = $false
        foreach ($modelRow in $models) {
            foreach ($field in @('InputTokens','OutputTokens','CacheWriteTokens','CacheReadTokens')) {
                $v = Get-WbUsageField $modelRow $field
                if ($null -ne $v) { $tokenTotal += [double]$v; $hasTokens = $true }
            }
        }
        $summaryTokens = Get-WbUsageField $summary 'TotalTokens'
        $root.FindName('UsageTokens').Text = if ($unknownTrae) { '—' } elseif ($null -ne $summaryTokens) { Format-WbUsageNumber $summaryTokens } elseif ($hasTokens) { Format-WbUsageNumber $tokenTotal } else { '—' }
        $hitRate = Get-WbUsageField $summary 'CacheHitRate'
        $root.FindName('UsageCacheRate').Text = if ($unknownTrae -or $null -eq $hitRate) { '—' } else { ([double]$hitRate).ToString('0.0', [Globalization.CultureInfo]::CurrentCulture) + '%' }
        if ($trae -and -not $unknownTrae) {
            $root.FindName('UsageCost').Text = Format-WbUsageNumber $summary.Records
            $root.FindName('UsageCacheRate').Text = Format-WbUsageNumber $summary.CacheReadTokens
            $root.FindName('UsageDrill').Text = 'TRAE · 官方明细 ' + ([datetimeoffset]::Parse($Data.ExportedUtc)).ToOffset([timespan]::FromHours(8)).ToString('MM-dd HH:mm')
        } elseif ($unknownTrae) { $root.FindName('UsageDrill').Text = '点击同步获取 TRAE 用量明细' }
        elseif ($View.Model) { $root.FindName('UsageDrill').Text = 'Claude Code 本地统计 · 模型：' + [string]$View.Model }
        else { $root.FindName('UsageDrill').Text = 'Claude Code 本地统计' }

        $quotaSummary = $root.FindName('UsageQuotaSummary'); $quotaSource = $root.FindName('UsageQuotaSource')
        $total = Get-WbUsageField $Quota 'Total'; $used = Get-WbUsageField $Quota 'Used'
        if ($null -ne $Quota -and $null -ne $total -and $null -ne $used) {
            $unit = [string](Get-WbUsageField $Quota 'Unit'); if (-not $unit) { $unit = '额度' }
            $quotaSummary.Text = (Format-WbUsageQuotaNumber $used) + ' / ' + (Format-WbUsageQuotaNumber $total) + ' ' + $unit
            $source = Get-WbUsageField $Quota 'Source'; $period = Get-WbUsageField $Quota 'ResetText'
            $sourceLabel = switch ([string]$source) {
                'manual' { '手工记录' }
                'official_import' { '官方导入' }
                '手工记录' { '手工记录' }
                '官方导入' { '官方导入' }
                default { if ($source) { '来源：' + [string]$source } else { '手工记录' } }
            }
            $quotaSource.Text = $sourceLabel + $(if ($period) { ' · ' + [string]$period } else { '' })
        } else { $quotaSummary.Text = '同步或手工录入后显示'; $quotaSource.Text = '额度未记录' }

        $root.FindName('UsageStatus').Text = if ($StatusText) { $StatusText } elseif ($Busy) { '查询中…' } else { '已更新' }
        if ($View.Range -ne 'heatmap') {
            $root.FindName('UsageChartEmpty').Text = '暂无趋势数据'
            $series = if ((Get-WbUsageField $Data 'Range') -ne 'heatmap') { @(Get-WbUsageField $Data 'Series') }
            Set-WbUsageChart -View $View -Series $series
        }
        Update-WbUsageHeatmap $View
        $incompatibleModel = Set-WbUsageModelOptions -View $View -Options @(Get-WbUsageField $Data 'ModelOptions')
        Set-WbUsageGrid -View $View -Data $Data
    } finally { $View.Rendering = $false }
    if ($incompatibleModel) { Queue-WbUsageQueryCorrection -View $View }
}

function Queue-WbUsageQueryCorrection {
    param([object]$View)
    if ($View.QueryCorrectionPending) { return }
    $View.QueryCorrectionPending = $true
    $invoke = {
        try {
            $View.QueryCorrectionPending = $false
            $query = & $View.QueryCommand -View $View
            [void]$View.OnQuery.Invoke($query)
        } catch {
            $View.QueryCorrectionPending = $false
            $scriptStack = [string]$_.ScriptStackTrace
            throw ('Usage presentation dispatcher query failed: ' + $_.Exception.Message + $(if ($scriptStack) { ' | PowerShell stack: ' + $scriptStack } else { '' }))
        }
    }.GetNewClosure()
    [void]$View.Root.Dispatcher.BeginInvoke([System.Windows.Threading.DispatcherPriority]::Background, [System.Action]$invoke)
}

function Set-WbUsageChart {
    param([object]$View, [object[]]$Series)
    $root = $View.Root; $chart = $root.FindName('UsageChart'); $chart.Children.Clear()
    $values = @($Series | ForEach-Object { Get-WbUsageField $_ 'TotalTokens' } | Where-Object { $null -ne $_ })
    $max = if ($values.Count) { [Math]::Max(1, [double](($values | Measure-Object -Maximum).Maximum)) } else { 1 }
    foreach ($point in $Series) {
        $label = [string](Get-WbUsageField $point 'Label')
        $tokens = Get-WbUsageField $point 'TotalTokens'
        $barHeight = if ($null -eq $tokens -or [double]$tokens -le 0) { 0 } else { [Math]::Max(2, 92 * [double]$tokens / $max) }
        $cost = Get-WbUsageField $point 'CostUsd'; $requests = Get-WbUsageField $point 'RequestCount'
        $tip = $label + "`nToken: " + $(if ($null -eq $tokens) { '—' } else { Format-WbUsageNumber $tokens }) + "`n请求: " + (Format-WbUsageNumber $requests) + "`n成本: " + (Format-WbUsageCost $cost)
        if ($View.Data.IsTrae) {
            $tip = "{0}`nToken 消耗 {1}`n模型调用 {2}`n读取缓存 {3}`n记录 {4}" -f $label,(Format-WbUsageNumber $tokens),(Format-WbUsageNumber $requests),(Format-WbUsageNumber $point.CacheReadTokens),(Format-WbUsageNumber $point.Records)
            if ($label -match '^\d{4}-\d{2}-\d{2}$') { $label = $label.Substring(5) }
        }
        $column = New-Object System.Windows.Controls.Grid
        $column.Width = 44; $column.Height = 118; $column.Margin = '1,0'; $column.ToolTip = $tip
        [void]$column.RowDefinitions.Add((New-Object System.Windows.Controls.RowDefinition))
        $labelRow = New-Object System.Windows.Controls.RowDefinition; $labelRow.Height = [System.Windows.GridLength]::new(20)
        [void]$column.RowDefinitions.Add($labelRow)
        $barArea = New-Object System.Windows.Controls.Grid; $barArea.Height = 92; $barArea.VerticalAlignment = [System.Windows.VerticalAlignment]::Bottom; $barArea.Background = [System.Windows.Media.Brushes]::Transparent
        $bar = New-Object System.Windows.Controls.Border; $bar.Width = 17; $bar.Height = $barHeight; $bar.CornerRadius = '3,3,0,0'; $bar.VerticalAlignment = [System.Windows.VerticalAlignment]::Bottom; $bar.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center; $bar.ToolTip = $tip
        $bar.SetResourceReference([System.Windows.Controls.Border]::BackgroundProperty, 'Brush.Accent')
        [void]$barArea.Children.Add($bar); [void]$column.Children.Add($barArea)
        $labelText = New-Object System.Windows.Controls.TextBlock; $labelText.Text = $label; $labelText.FontSize = 9; $labelText.TextAlignment = [System.Windows.TextAlignment]::Center; $labelText.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $labelText.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.TextMuted')
        [System.Windows.Controls.Grid]::SetRow($labelText, 1); [void]$column.Children.Add($labelText)
        [void]$chart.Children.Add($column)
    }
    $root.FindName('UsageChartEmpty').Visibility = if ($chart.Children.Count) { [System.Windows.Visibility]::Collapsed } else { [System.Windows.Visibility]::Visible }
    $root.FindName('UsageChartTitle').Text = '趋势 · Token 总量'
}

function Set-WbUsageModelOptions {
    param([object]$View, [object[]]$Options)
    $combo = $View.Root.FindName('UsageModel'); $prior = $View.Model
    $combo.Items.Clear()
    $all = New-Object System.Windows.Controls.ComboBoxItem; $all.Content = '全部模型'; $all.Tag = ''; [void]$combo.Items.Add($all)
    foreach ($name in $Options) {
        if ($null -eq $name -or -not [string]$name) { continue }
        $item = New-Object System.Windows.Controls.ComboBoxItem; $item.Content = [string]$name; $item.Tag = [string]$name; [void]$combo.Items.Add($item)
    }
    $selected = $null
    foreach ($item in $combo.Items) { if ([string]$item.Tag -eq [string]$prior) { $selected = $item; break } }
    if ($null -eq $selected) {
        $hadIncompatibleModel = ($null -ne $prior)
        $View.Model = $null; $selected = $all
    } else { $hadIncompatibleModel = $false }
    $combo.SelectedItem = $selected
    return [bool]($hadIncompatibleModel -and ($View.App -ne 'trae' -or $View.Data.IsTrae))
}

function Set-WbUsageGrid {
    param([object]$View, [object]$Data)
    $root = $View.Root; $grid = $root.FindName('UsageGrid')
    $tabMode = [string]$View.TableTab
    $previousVisibility = $View.ColumnVisibility[[string]$View.ColumnVisibilityTab]
    if ($null -eq $previousVisibility) { $previousVisibility = @{}; $View.ColumnVisibility[[string]$View.ColumnVisibilityTab] = $previousVisibility }
    foreach ($existing in $grid.Columns) {
        $key = [string]$existing.SortMemberPath
        if (-not $key -and $existing.Binding -and $existing.Binding.Path) { $key = [string]$existing.Binding.Path.Path }
        if ($key) { $previousVisibility[$key] = ($existing.Visibility -ne [System.Windows.Visibility]::Collapsed) }
    }
    $visibility = $View.ColumnVisibility[$tabMode]
    if ($null -eq $visibility) { $visibility = @{}; $View.ColumnVisibility[$tabMode] = $visibility }
    $grid.Columns.Clear()
    $columns = if ($Data.IsTrae) {
        if ($View.TableTab -eq 'models') {
            @(@('Model','模型',180), @('Records','记录数',72))
        } else {
            @(@('TimeLocal','北京时间',155), @('Model','模型',170))
        }
        @(@('TotalTokensText','Token 消耗',110), @('RequestText','模型调用',76), @('InputText','输入',100), @('OutputText','输出',90),
          @('CacheReadText','读取缓存',108), @('CacheWriteText','缓存写入/命中',116), @('OriginalTokens','折前消耗',115))
        if ($View.TableTab -ne 'models') { @(@('Source','消耗来源',96), @('Client','客户端',115)) }
    } elseif ($View.TableTab -eq 'models') {
        @(@('Model','模型', '*'), @('CostText','成本 USD',90), @('RequestText','请求数',72), @('TotalTokensText','Token 总量',92), @('InputText','输入',75), @('OutputText','输出',75), @('CacheWriteText','缓存写入',82), @('CacheReadText','缓存读取',82), @('CacheHitRateText','命中率',70))
    } else {
        @(@('TimeUtcText','时间 (UTC)',150), @('Model','模型','*'), @('CostText','成本 USD',90), @('InputText','输入',75), @('OutputText','输出',75), @('CacheWriteText','缓存写入',82), @('CacheReadText','缓存读取',82), @('CacheHitRateText','命中率',70))
    }
    $optionPanel = $root.FindName('UsageColumnOptions'); $optionPanel.Children.Clear()
    foreach ($spec in $columns) {
        $binding = [System.Windows.Data.Binding]::new([string]$spec[0]); $column = New-Object System.Windows.Controls.DataGridTextColumn
        $column.Header = [string]$spec[1]; $column.Binding = $binding
        if ($spec[0] -eq 'Model') { $column.MinWidth = 125 }
        if ($spec[2] -eq '*') { $column.Width = '*' } else { $column.Width = [double]$spec[2] }
        $columnKey = [string]$spec[0]
        if ($visibility.ContainsKey($columnKey) -and -not $visibility[$columnKey]) { $column.Visibility = [System.Windows.Visibility]::Collapsed }
        [void]$grid.Columns.Add($column)
        $check = New-Object System.Windows.Controls.CheckBox; $check.Content = [string]$spec[1]; $check.IsChecked = ($column.Visibility -ne [System.Windows.Visibility]::Collapsed); $check.Margin = '3,2'
        $check.SetResourceReference([System.Windows.Controls.Control]::ForegroundProperty, 'Brush.Text')
        $check.Tag = $column
        $columnRef = $column; $columnKeyRef = $columnKey; $visibilityRef = $visibility
        $check.Add_Checked({ $columnRef.Visibility = [System.Windows.Visibility]::Visible; $visibilityRef[$columnKeyRef] = $true }.GetNewClosure())
        $check.Add_Unchecked({ $columnRef.Visibility = [System.Windows.Visibility]::Collapsed; $visibilityRef[$columnKeyRef] = $false }.GetNewClosure())
        [void]$optionPanel.Children.Add($check)
    }
    $View.ColumnVisibilityTab = $tabMode
    $sourceName = if ($View.TableTab -eq 'models') { 'Models' } else { 'Rows' }
    $source = @(Get-WbUsageField $Data $sourceName)
    $formatted = foreach ($row in $source) {
        $entry = [ordered]@{}
        foreach ($name in @('Id','TimestampUtc','Model','StopReason')) { $entry[$name] = Get-WbUsageField $row $name }
        $entry.TimeUtcText = [string]$entry.TimestampUtc -replace '^(\d{4}-\d\d-\d\d)T(\d\d:\d\d:\d\d).*Z$','$1 $2'
        foreach ($name in @(@('CostUsd','CostText'),@('InputTokens','InputText'),@('OutputTokens','OutputText'),@('CacheWriteTokens','CacheWriteText'),@('CacheReadTokens','CacheReadText'),@('CacheHitRate','CacheHitRateText'),@('RequestCount','RequestText'))) {
            $value = Get-WbUsageField $row $name[0]
            $entry[$name[1]] = if ($name[0] -eq 'CostUsd') { Format-WbUsageCost $value } elseif ($name[0] -eq 'CacheHitRate' -and $null -ne $value) { ([double]$value).ToString('0.0') + '%' } else { Format-WbUsageNumber $value }
        }
        $input = Get-WbUsageField $row 'InputTokens'; $output = Get-WbUsageField $row 'OutputTokens'; $write = Get-WbUsageField $row 'CacheWriteTokens'; $read = Get-WbUsageField $row 'CacheReadTokens'
        $entry['TotalTokensText'] = if ($null -eq $input -and $null -eq $output -and $null -eq $write -and $null -eq $read) { '—' } else { Format-WbUsageNumber (([double]$input)+([double]$output)+([double]$write)+([double]$read)) }
        if ($Data.IsTrae) {
            $entry.TotalTokensText = Format-WbUsageNumber $row.TotalTokens
            $entry.Source = $row.Source; $entry.Client = $row.Client
            if ($row.TimestampUtc) { $entry.TimeLocal = ([datetimeoffset]::Parse($row.TimestampUtc)).ToOffset([timespan]::FromHours(8)).ToString('yyyy-MM-dd HH:mm:ss') }
            foreach ($field in 'Records','OriginalTokens','OriginalInput','OriginalOutput','OriginalRead','OriginalWrite') {
                $entry[$field] = Format-WbUsageNumber $row.$field
            }
        }
        [pscustomobject]$entry
    }
    $formattedRows = @($formatted)
    $grid.ItemsSource = $formattedRows
    $root.FindName('UsageGridEmpty').Visibility = if ($formattedRows.Length -gt 0) { [System.Windows.Visibility]::Collapsed } else { [System.Windows.Visibility]::Visible }
    $totalRows = Get-WbUsageField $Data 'TotalRows'; $page = Get-WbUsageField $Data 'Page'; $pageSize = Get-WbUsageField $Data 'PageSize'
    if ($null -eq $totalRows) { $totalRows = 0 }; if ($null -eq $page) { $page = $View.Page }; if ($null -eq $pageSize) { $pageSize = $View.PageSize }
    if (-not $View.Busy) { $View.Page = [int]$page }
    $isModelSummary = ($tabMode -eq 'models')
    $pager = $root.FindName('UsagePager')
    $pager.Visibility = if ($isModelSummary) { [System.Windows.Visibility]::Collapsed } else { [System.Windows.Visibility]::Visible }
    if ($isModelSummary) { $totalRows = $formattedRows.Length }
    $root.FindName('UsagePageText').Text = ([string]$totalRows) + $(if ($isModelSummary) { ' 个模型' } else { ' 条记录' })
    $root.FindName('UsagePageNumber').Text = [string]$page
    $root.FindName('UsagePagePrev').IsEnabled = (-not $isModelSummary -and [int]$page -gt 1)
    $root.FindName('UsagePageFirst').IsEnabled = (-not $isModelSummary -and [int]$page -gt 1)
    $root.FindName('UsagePageNext').IsEnabled = (-not $isModelSummary -and ([int]$page * [int]$pageSize) -lt [int]$totalRows)
    $searchBox = $root.FindName('UsageSearch')
    $searchBox.Text = [string]$View.Search
    $searchBox.IsEnabled = ($View.TableTab -eq 'rows')
    $root.FindName('UsageTabRows').IsChecked = ($View.TableTab -eq 'rows')
    $root.FindName('UsageTabModels').IsChecked = ($View.TableTab -eq 'models')
}

if ($null -ne $ExecutionContext.SessionState.Module) {
    Export-ModuleMember -Function Initialize-WbUsagePresentation, Get-WbUsagePresentationQuery, Set-WbUsagePresentationData
}
