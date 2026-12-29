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

function Format-WbUsageCompact {
    param([object]$Value)
    if ($null -eq $Value) { return '—' }
    try { $number = [double]$Value } catch { return '—' }
    if ([double]::IsNaN($number) -or [double]::IsInfinity($number)) { return '—' }
    $abs = [Math]::Abs($number)
    if ($abs -ge 100000000) { return ($number / 100000000).ToString('0.##', [Globalization.CultureInfo]::InvariantCulture) + '亿' }
    if ($abs -ge 10000) { return ($number / 10000).ToString('0.##', [Globalization.CultureInfo]::InvariantCulture) + '万' }
    return $number.ToString('N0', [Globalization.CultureInfo]::CurrentCulture)
}

function Format-WbTraeBillable($Value) {
    if ($null -eq $Value) { return '—' }
    return ([decimal]$Value).ToString('#,0.#', [Globalization.CultureInfo]::CurrentCulture)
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

function Format-WbUsageCostShort {
    param([object]$Value)
    if ($null -eq $Value) { return '—' }
    try { return ('$' + ([double]$Value).ToString('N2', [Globalization.CultureInfo]::InvariantCulture)) } catch { return '—' }
}

function Format-WbUsageHitRate {
    param([object]$Value)
    if ($null -eq $Value) { return '—' }
    try { return ([double]$Value).ToString('0.0', [Globalization.CultureInfo]::InvariantCulture) + '%' } catch { return '—' }
}

function Get-WbUsageMetricField {
    param([object]$View, [string]$Key)
    if (-not $Key) { $Key = [string]$View.MetricKey }
    $trae = ($View.App -eq 'trae')
    switch ($Key) {
        'cost' { if ($trae) { return 'Records' } else { return 'CostUsd' } }
        'requests' { return 'RequestCount' }
        'hitRate' { if ($trae) { return 'CacheReadTokens' } else { return 'CacheHitRate' } }
        default { return 'TotalTokens' }
    }
}

function Get-WbUsageMetricLabel {
    param([object]$View, [string]$Key)
    if (-not $Key) { $Key = [string]$View.MetricKey }
    $trae = ($View.App -eq 'trae')
    switch ($Key) {
        'cost' { if ($trae) { return '记录数' } else { return '成本 USD' } }
        'requests' { if ($trae) { return '模型调用次数' } else { return '请求数' } }
        'hitRate' { if ($trae) { return '读取缓存 Token' } else { return '缓存命中率' } }
        default { if ($trae) { return '实际 Token' } else { return 'Token 总量' } }
    }
}

function Format-WbUsageMetricTooltip {
    param([object]$View, [string]$Key, [object]$Value)
    if ($null -eq $Value) { return '—' }
    $trae = ($View.App -eq 'trae')
    switch ($Key) {
        'cost' { if ($trae) { return Format-WbUsageNumber $Value } else { return Format-WbUsageCost $Value } }
        'requests' { return Format-WbUsageNumber $Value }
        'hitRate' { if ($trae) { return Format-WbUsageNumber $Value } else { return Format-WbUsageHitRate $Value } }
        default { return Format-WbUsageNumber $Value }
    }
}

function Format-WbUsageMetricAxis {
    param([object]$View, [string]$Key, [object]$Value)
    if ($null -eq $Value) { return '—' }
    $trae = ($View.App -eq 'trae')
    switch ($Key) {
        'cost' {
            if ($trae) { return Format-WbUsageCompact $Value }
            try {
                $number = [double]$Value
                if ([double]::IsNaN($number) -or [double]::IsInfinity($number)) { return '—' }
                $abs = [Math]::Abs($number)
                if ($abs -ge 10000) { return '$' + (Format-WbUsageCompact $number) }
                if ($abs -ge 1000) { return '$' + $number.ToString('0.#', [Globalization.CultureInfo]::InvariantCulture) }
                return '$' + $number.ToString('0.##', [Globalization.CultureInfo]::InvariantCulture)
            } catch { return '—' }
        }
        'hitRate' {
            if ($trae) { return Format-WbUsageCompact $Value }
            try { return ([double]$Value).ToString('0.#', [Globalization.CultureInfo]::InvariantCulture) + '%' } catch { return '—' }
        }
        'requests' { return Format-WbUsageCompact $Value }
        default { return Format-WbUsageCompact $Value }
    }
}

function Get-WbUsageSummaryTokenParts {
    param([object]$Data)
    $summary = Get-WbUsageField $Data 'Summary'
    $keys = @('InputTokens', 'OutputTokens', 'CacheWriteTokens', 'CacheReadTokens')
    $hasSummaryField = $false
    foreach ($key in $keys) {
        if ($null -ne (Get-WbUsageField $summary $key)) { $hasSummaryField = $true }
    }
    $result = @{}
    if ($hasSummaryField) {
        foreach ($key in $keys) { $result[$key] = Get-WbUsageField $summary $key }
        return $result
    }
    $models = @(Get-WbUsageField $Data 'Models')
    if ($models.Count -eq 0) {
        foreach ($key in $keys) { $result[$key] = $null }
        return $result
    }
    foreach ($key in $keys) {
        $sum = [double]0; $seen = $false
        foreach ($model in $models) {
            $v = Get-WbUsageField $model $key
            if ($null -ne $v) { $sum += [double]$v; $seen = $true }
        }
        $result[$key] = if ($seen) { $sum } else { $null }
    }
    return $result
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

function Update-WbUsageSyncLabel {
    param([object]$View)
    $button = $View.Root.FindName('UsageSync')
    $label = $View.Root.FindName('UsageSyncLabel')
    if ($null -eq $button -or $null -eq $label) { return }
    $text = '立即同步'
    if ($View.Busy) { $text = '同步中…' }
    elseif ($null -ne $View.SyncAt) {
        try {
            $moment = $View.SyncAt
            if ($moment -isnot [datetimeoffset]) {
                if ($moment -is [datetime]) { $moment = [datetimeoffset]$moment }
                else { $moment = [datetimeoffset]::Parse([string]$moment, [Globalization.CultureInfo]::InvariantCulture) }
            }
            $minutes = [Math]::Max(0, [Math]::Floor(([datetimeoffset]::Now - $moment).TotalMinutes))
            if ($minutes -lt 1) { $text = '刚刚同步' }
            elseif ($minutes -lt 60) { $text = [string][int]$minutes + ' 分钟前同步' }
            else {
                $hours = [Math]::Floor($minutes / 60)
                if ($hours -lt 24) { $text = [string][int]$hours + ' 小时前同步' }
                else { $text = [string][int][Math]::Floor($hours / 24) + ' 天前同步' }
            }
        } catch { $text = '立即同步' }
    }
    $trae = $View.App -eq 'trae'
    $root = $View.Root
    $root.FindName('TraeHelp').Visibility = if ($trae -and $View.TraeState -ne 'Running') { 'Visible' } else { 'Collapsed' }
    $root.FindName('TraeBadge').Visibility = if ($trae) { 'Visible' } else { 'Collapsed' }
    $action = '立即同步'
    if ($trae) {
        $state = $View.TraeState
        if (-not $state) { $state = if ($View.Data.ExportedUtc) { 'Saved' } else { 'New' } }
        $color = 'TextMuted'
        $badge = switch ($state) {
            'New'       { $action = '连接 TRAE'; '尚未连接' }
            'Login'     { $action = '重新登录'; $color = 'Orange'; '需要登录' }
            'Running'   { $action = '查看进度'; $color = 'Accent'; '同步中' }
            'Connected' { $color = 'Green'; '已连接' }
            'Failed'    { $action = '查看原因'; $color = 'Red'; '同步失败' }
            default     { '已保存明细' }
        }
        $root.FindName('TraeConnection').Text = $badge
        $root.FindName('TraeDot').SetResourceReference([Windows.Shapes.Shape]::FillProperty, 'Brush.' + $color)
        if ($action -ne '立即同步') { $text = $action }
    }
    $root.FindName('UsageEmptySync').Content = if ($action -eq '连接 TRAE') { '连接 TRAE 账号' } else { $action }
    $root.FindName('UsageSettingsSync').Content = $action
    $label.Text = $text
    [Windows.Automation.AutomationProperties]::SetName($button, $action)
    $tip = [string]$View.StatusText
    if (-not $tip) { $tip = '点击立即同步' }
    $button.ToolTip = $tip
}

function Update-WbUsageRangeState {
    param([object]$View)
    $root = $View.Root
    $names = @{ today = 'UsageRangeToday'; '7d' = 'UsageRange7d'; '30d' = 'UsageRange30d'; heatmap = 'UsageRangeHeatmap' }
    $labels = @{ today = '当天'; '7d' = '近 7 天'; '30d' = '近 30 天'; heatmap = '近 53 周' }
    $root.FindName('UsageRangeLabel').Text = $labels[[string]$View.Range]
    foreach ($key in $names.Keys) {
        $radio = $root.FindName($names[$key])
        if ($radio) { $radio.IsChecked = ($key -eq [string]$View.Range) }
    }
    $root.FindName('UsageRange').ToolTip = '时间范围：' + $labels[[string]$View.Range]
}

function Update-WbUsageQuotaBanner {
    param([object]$View)
    $root = $View.Root
    $quota = $View.Quota
    $quotaSummary = $root.FindName('UsageQuotaSummary'); $quotaSource = $root.FindName('UsageQuotaSource')
    $total = Get-WbUsageField $quota 'Total'; $used = Get-WbUsageField $quota 'Used'
    $summaryText = '同步或手工录入后显示'
    $sourceText = '额度未记录'
    if ($null -ne $quota -and $null -ne $total -and $null -ne $used) {
        $unit = [string](Get-WbUsageField $quota 'Unit'); if (-not $unit) { $unit = '额度' }
        $summaryText = (Format-WbUsageQuotaNumber $used) + ' / ' + (Format-WbUsageQuotaNumber $total) + ' ' + $unit
        $source = Get-WbUsageField $quota 'Source'; $period = Get-WbUsageField $quota 'ResetText'
        $sourceLabel = switch ([string]$source) {
            'manual' { '手工记录' }
            'official_import' { '官方导入' }
            '手工记录' { '手工记录' }
            '官方导入' { '官方导入' }
            default { if ($source) { '来源：' + [string]$source } else { '手工记录' } }
        }
        $sourceText = $sourceLabel + $(if ($period) { ' · ' + [string]$period } else { '' })
    }
    $quotaSummary.Text = $summaryText
    $quotaSource.Text = $sourceText
    $settingsQuota = $root.FindName('UsageSettingsQuota')
    if ($settingsQuota) { $settingsQuota.Text = if ($summaryText -eq '同步或手工录入后显示') { $summaryText } else { $summaryText + ' · ' + $sourceText } }
}

function Set-WbUsageMetricSelection {
    param([object]$View)
    $root = $View.Root
    $map = @{ cost = 'UsageKpiCost'; requests = 'UsageKpiRequests'; tokens = 'UsageKpiTokens'; hitRate = 'UsageKpiCache' }
    foreach ($key in $map.Keys) {
        $cell = $root.FindName($map[$key])
        if ($cell) { $cell.IsChecked = ([string]$View.MetricKey -eq $key) }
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
        [Parameter(Mandatory = $true)][scriptblock]$OnCalibrate,
        [switch]$DeferClock
    )

    $view = [pscustomobject]@{
        Root = $Root; OnQuery = $OnQuery; OnSync = $OnSync; OnSettings = $OnSettings
        OnOpenOfficial = $OnOpenOfficial; OnCalibrate = $OnCalibrate
        Range = 'today'; App = 'all'; Model = $null; Search = ''; Page = 1; PageSize = 20
        TableTab = 'rows'; Data = $null; Quota = $null; StatusText = '待查询'; Busy = $false
        TraeState = $null
        RefreshSyncLabel = (Get-Command Update-WbUsageSyncLabel -CommandType Function).ScriptBlock
        SyncAt = $null; Rendering = $false; MetricKey = 'tokens'; MoreOpen = $false
        SortKey = 'RequestCount'; SortDir = 'Desc'; ModelPage = 1; CaptureColumns = $true
        ColumnVisibility = @{ rows = @{}; models = @{} }; ColumnVisibilityTab = 'rows'
        QueryCorrectionPending = $false; QueryCommand = $null; LastDetail = $null; ClockTimer = $null
        Heatmap = @{ Anchor = $null; Start = $null; End = $null; QueryAction = $null; PaintedData = $null; PaintedKey = $null; Initialized = $false }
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

    $updateChart = (Get-Command Update-WbUsageChart -CommandType Function).ScriptBlock
    $updateHeatmap = (Get-Command Update-WbUsageHeatmap -CommandType Function).ScriptBlock
    $updateSyncLabel = $view.RefreshSyncLabel
    $updateRange = (Get-Command Update-WbUsageRangeState -CommandType Function).ScriptBlock
    $setGrid = (Get-Command Set-WbUsageGrid -CommandType Function).ScriptBlock
    $showDetail = (Get-Command Show-WbUsageDetail -CommandType Function).ScriptBlock
    $getField = (Get-Command Get-WbUsageField -CommandType Function).ScriptBlock
    $getTotalPages = (Get-Command Get-WbUsageDataTotalPages -CommandType Function).ScriptBlock
    $updatePagerState = (Get-Command Get-WbUsageDataPageState -CommandType Function).ScriptBlock

    $rangeButton = & $find 'UsageRange'
    $rangePopup = & $find 'UsageRangePopup'
    $rangePopup.PlacementTarget = $rangeButton
    $rangeButton.Add_Click({
        $rangePopup.IsOpen = -not $rangePopup.IsOpen
    }.GetNewClosure())

    foreach ($entry in @(@('UsageRangeToday', 'today'), @('UsageRange7d', '7d'), @('UsageRange30d', '30d'), @('UsageRangeHeatmap', 'heatmap'))) {
        $radio = & $find $entry[0]
        $rangeValue = [string]$entry[1]
        $radio.Add_Click({
            $rangePopup.IsOpen = $false
            if ($view.Rendering -or [string]$view.Range -eq $rangeValue) { return }
            $view.Range = $rangeValue
            $view.Heatmap.Anchor = $view.Heatmap.Start = $view.Heatmap.End = $null
            $view.Page = 1; $view.ModelPage = 1
            & $updateRange $view
            & $queryAction
        }.GetNewClosure())
    }

    foreach ($entry in @(@('UsageAppAll', 'all'), @('UsageAppClaude', 'claude'), @('UsageAppTrae', 'trae'))) {
        $radio = & $find $entry[0]
        $appValue = [string]$entry[1]
        $radio.Add_Checked({
            if ($view.Rendering) { return }
            if ([string]$view.App -eq $appValue) { return }
            $view.App = $appValue
            $view.Model = $null; $view.Search = ''
            $view.Page = 1; $view.ModelPage = 1
            $view.Heatmap.Anchor = $view.Heatmap.Start = $view.Heatmap.End = $null
            (& $find 'UsageDetailOverlay').Visibility = [System.Windows.Visibility]::Collapsed
            (& $find 'UsageModelLabel').Text = '全部模型'
            (& $find 'UsageModel').ToolTip = '按模型筛选（当前：全部模型）'
            & $queryAction
        }.GetNewClosure())
    }

    $modelButton = & $find 'UsageModel'
    $modelPopup = & $find 'UsageModelPopup'
    $modelPopup.PlacementTarget = $modelButton
    $modelButton.Add_Click({ $modelPopup.IsOpen = -not $modelPopup.IsOpen }.GetNewClosure())

    $bodyScroll = & $find 'UsageBody'
    $scrollTopBtn = & $find 'UsageScrollTop'
    $detailCard = & $find 'UsageDetailCard'
    $scrollBodyToDetailTop = {
        if ($null -eq $bodyScroll -or $null -eq $detailCard) { return }
        if ($detailCard.Visibility -ne [System.Windows.Visibility]::Visible) { return }
        try {
            $content = $bodyScroll.Content
            if ($null -eq $content -or -not ($content -is [System.Windows.Media.Visual])) { return }
            $top = $detailCard.TransformToAncestor($content).Transform([System.Windows.Point]::new(0, 0)).Y
            if ($bodyScroll.VerticalOffset -gt $top) {
                $bodyScroll.ScrollToVerticalOffset([Math]::Max(0.0, $top - 4.0))
            }
        } catch { }
    }.GetNewClosure()
    $forwardWheelToBody = {
        param($sender, $e)
        if ($e.Handled -or $null -eq $bodyScroll) { return }
        $e.Handled = $true
        $device = if ($null -ne $e.MouseDevice) { $e.MouseDevice } else { [System.Windows.Input.Mouse]::PrimaryDevice }
        $forwarded = New-Object System.Windows.Input.MouseWheelEventArgs($device, $e.Timestamp, $e.Delta)
        $forwarded.RoutedEvent = [System.Windows.UIElement]::MouseWheelEvent
        $forwarded.Source = $sender
        $bodyScroll.RaiseEvent($forwarded)
    }.GetNewClosure()
    if ($bodyScroll -and $scrollTopBtn) {
        $bodyScroll.Add_ScrollChanged({
            $scrollTopBtn.Visibility = if ($bodyScroll.VerticalOffset -gt 220) { [System.Windows.Visibility]::Visible } else { [System.Windows.Visibility]::Collapsed }
        }.GetNewClosure())
        $scrollTopBtn.Add_Click({ $bodyScroll.ScrollToTop() }.GetNewClosure())
    }

    $searchBox = & $find 'UsageSearch'
    $searchBox.Add_TextChanged({
        if ($view.Rendering -or $view.TableTab -ne 'rows') { return }
        $text = [string]$searchBox.Text
        if ([string]$view.Search -eq $text) { return }
        $view.Search = $text; $view.Page = 1; & $queryAction
    }.GetNewClosure())
    $searchBox.AddHandler([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent, [System.Windows.RoutedEventHandler]{
        param($sender, $e)
        if ($e.OriginalSource -is [System.Windows.FrameworkElement] -and $e.OriginalSource.Name -eq 'PART_ClearButton') {
            $e.Handled = $true
            $searchBox.Text = ''
            [void]$searchBox.Focus()
        }
    }.GetNewClosure())

    foreach ($entry in @(@('UsageTabRows', 'rows'), @('UsageTabModels', 'models'))) {
        $tab = & $find $entry[0]
        $tabValue = [string]$entry[1]
        $tab.Add_Checked({
            if ($view.Rendering) { return }
            if ([string]$view.TableTab -eq $tabValue) { return }
            $view.TableTab = $tabValue
            $view.Page = 1; $view.ModelPage = 1
            $searchBox.Visibility = if ($tabValue -eq 'rows') { [System.Windows.Visibility]::Visible } else { [System.Windows.Visibility]::Collapsed }
            $searchBox.IsEnabled = ($tabValue -eq 'rows')
            & $queryAction
        }.GetNewClosure())
    }

    $grid = & $find 'UsageGrid'
    $grid.Add_PreviewMouseWheel({
        param($sender, $e)
        if ($e.Handled) { return }
        $shift = [bool]([System.Windows.Input.Keyboard]::Modifiers -band [System.Windows.Input.ModifierKeys]::Shift)
        if ($shift) {
            $dgScroll = $grid.Template.FindName('DG_ScrollViewer', $grid)
            if ($dgScroll -and $dgScroll.ScrollableWidth -gt 0) {
                $e.Handled = $true
                $step = [Math]::Max(24.0, [Math]::Abs([double]$e.Delta) * 0.5)
                $target = if ($e.Delta -lt 0) { $dgScroll.HorizontalOffset + $step } else { $dgScroll.HorizontalOffset - $step }
                $dgScroll.ScrollToHorizontalOffset([Math]::Max(0.0, [Math]::Min($dgScroll.ScrollableWidth, $target)))
                return
            }
        }
        & $forwardWheelToBody $sender $e
    }.GetNewClosure())
    $grid.Add_RequestBringIntoView({
        param($sender, $e)
        if ($e.OriginalSource -is [System.Windows.Controls.DataGrid]) {
            $e.Handled = $true
        }
    }.GetNewClosure())
    $grid.Add_SelectionChanged({
        if ($view.Rendering -or $view.TableTab -ne 'rows') { return }
        if ($grid.SelectedItem) {
            $view.LastDetail = $grid.SelectedItem
            & $showDetail $view $grid.SelectedItem
        }
    }.GetNewClosure())
    $grid.Add_MouseDoubleClick({
        if ($view.Rendering -or $view.TableTab -ne 'models') { return }
        $modelName = [string](& $getField $grid.SelectedItem 'Model')
        if (-not $modelName) { return }
        $view.Model = $modelName; $view.TableTab = 'rows'; $view.Page = 1; $view.Search = ''
        $view.Rendering = $true
        try {
            $searchBox.Text = ''
            $searchBox.Visibility = [System.Windows.Visibility]::Visible
            $searchBox.IsEnabled = $true
            (& $find 'UsageTabRows').IsChecked = $true
            (& $find 'UsageTabModels').IsChecked = $false
            (& $find 'UsageModelLabel').Text = $modelName
            (& $find 'UsageModel').ToolTip = '按模型筛选（当前：' + $modelName + '）'
        } finally { $view.Rendering = $false }
        & $queryAction
    }.GetNewClosure())
    $grid.Add_Sorting({
        param($sender, $e)
        $e.Handled = $true
        if ($view.TableTab -ne 'models') { return }
        $columnKey = [string]$e.Column.SortMemberPath
        $sortField = switch ($columnKey) {
            'Model' { 'Model' }
            'CostText' { 'CostUsd' }
            'InputText' { 'InputTokens' }
            'OutputText' { 'OutputTokens' }
            'CacheWriteText' { 'CacheWriteTokens' }
            'CacheReadText' { 'CacheReadTokens' }
            'RequestText' { 'RequestCount' }
            'TotalTokensText' { 'TotalTokens' }
            'CacheHitRateText' { 'CacheHitRate' }
            'Records' { 'Records' }
            'RecordsText' { 'Records' }
            'BillableTokensText' { 'BillableTokens' }
            default { $columnKey }
        }
        if ([string]$view.SortKey -eq $sortField) {
            $view.SortDir = if ($view.SortDir -eq 'Desc') { 'Asc' } else { 'Desc' }
        } else {
            $view.SortKey = $sortField
            $view.SortDir = if ($sortField -eq 'Model') { 'Asc' } else { 'Desc' }
        }
        $view.ModelPage = 1
        if ($view.Data) { & $setGrid $view $view.Data }
    }.GetNewClosure())

    (& $find 'UsageBilling').Add_Click({ [void]$showDetail.Invoke($view, $null) }.GetNewClosure())
    (& $find 'UsageOfficial').Add_Click({ [void]$view.OnOpenOfficial.Invoke() }.GetNewClosure())
    (& $find 'UsageCalibrate').Add_Click({ [void]$view.OnCalibrate.Invoke() }.GetNewClosure())
    (& $find 'UsageSync').Add_Click({ [void]$view.OnSync.Invoke() }.GetNewClosure())
    (& $find 'UsageSettings').Add_Click({ [void]$view.OnSettings.Invoke() }.GetNewClosure())

    (& $find 'UsageEmptyOfficial').Add_Click({ [void]$view.OnOpenOfficial.Invoke() }.GetNewClosure())
    (& $find 'UsageEmptySync').Add_Click({ [void]$view.OnSync.Invoke() }.GetNewClosure())
    (& $find 'UsageEmptySecondary').Add_Click({
        if ($view.App -eq 'trae') { [void]$view.OnCalibrate.Invoke() } else { [void]$view.OnSettings.Invoke() }
    }.GetNewClosure())

    foreach ($entry in @(@('UsageKpiCost', 'cost'), @('UsageKpiRequests', 'requests'), @('UsageKpiTokens', 'tokens'), @('UsageKpiCache', 'hitRate'))) {
        $cell = & $find $entry[0]
        $metricKey = [string]$entry[1]
        $cell.Add_Checked({
            if ($view.Rendering) { return }
            if ([string]$view.MetricKey -eq $metricKey) { return }
            $view.MetricKey = $metricKey
            if ([string]$view.Range -eq 'heatmap') { & $updateHeatmap $view }
            else { & $updateChart $view }
        }.GetNewClosure())
    }

    (& $find 'UsageMetricMoreToggle').Add_Click({
        $view.MoreOpen = -not $view.MoreOpen
        $more = & $find 'UsageMetricMore'
        $more.Visibility = if ($view.MoreOpen) { [System.Windows.Visibility]::Visible } else { [System.Windows.Visibility]::Collapsed }
        $toggle = & $find 'UsageMetricMoreToggle'
        $toggle.Content = if ($view.MoreOpen) { '⌃' } else { '⌄' }
        [System.Windows.Automation.AutomationProperties]::SetName($toggle, $(if ($view.MoreOpen) { '收起 Token 明细' } else { '展开 Token 明细' }))
    }.GetNewClosure())

    $columnsButton = & $find 'UsageColumnsButton'
    $columnPopup = & $find 'UsageColumnPopup'
    $columnPopup.PlacementTarget = $columnsButton
    $columnsButton.Add_Click({ $columnPopup.IsOpen = -not $columnPopup.IsOpen }.GetNewClosure())
    (& $find 'UsageColumnsReset').Add_Click({
        $tab = [string]$view.ColumnVisibilityTab
        $view.ColumnVisibility[$tab] = @{}
        $view.CaptureColumns = $false
        try {
            if ($view.Data) { & $setGrid $view $view.Data }
        } finally { $view.CaptureColumns = $true }
    }.GetNewClosure())

    $closeDetailDrawer = {
        (& $find 'UsageDetailOverlay').Visibility = [System.Windows.Visibility]::Collapsed
        if ($view.TableTab -eq 'rows' -and $null -ne $grid.SelectedItem) {
            $prevRendering = $view.Rendering
            $view.Rendering = $true
            try { $grid.SelectedItem = $null } finally { $view.Rendering = $prevRendering }
        }
    }.GetNewClosure()
    (& $find 'UsageDetailClose').Add_Click($closeDetailDrawer)
    (& $find 'UsageDetailScrim').Add_MouseLeftButtonDown($closeDetailDrawer)

    $root.Add_KeyDown({
        param($sender, $e)
        if ($e.Key -ne [System.Windows.Input.Key]::Escape) { return }
        $closed = $false
        $detailOverlay = & $find 'UsageDetailOverlay'
        if ($detailOverlay -and $detailOverlay.Visibility -eq [System.Windows.Visibility]::Visible) {
            & $closeDetailDrawer
            $closed = $true
        }
        $settingsOverlay = & $find 'UsageSettingsOverlay'
        if ($settingsOverlay -and $settingsOverlay.Visibility -eq [System.Windows.Visibility]::Visible) {
            $settingsOverlay.Visibility = [System.Windows.Visibility]::Collapsed
            $closed = $true
        }
        foreach ($popupName in @('UsageRangePopup', 'UsageModelPopup', 'UsageColumnPopup')) {
            $popup = & $find $popupName
            if ($popup -and $popup.IsOpen) { $popup.IsOpen = $false; $closed = $true }
        }
        if ($closed) { $e.Handled = $true }
    }.GetNewClosure())

    $pageSize = & $find 'UsagePageSize'
    $pageSize.Add_PreviewMouseWheel({
        param($sender, $e)
        if (-not $pageSize.IsDropDownOpen) { & $forwardWheelToBody $sender $e }
    }.GetNewClosure())
    $pageSize.Add_SelectionChanged({
        if ($view.Rendering) { return }
        $item = $pageSize.SelectedItem
        if ($item -and $item.Tag) {
            $newSize = [int]$item.Tag
            if ($newSize -ne [int]$view.PageSize) {
                $view.PageSize = $newSize; $view.Page = 1; $view.ModelPage = 1
                & $scrollBodyToDetailTop
                if ($view.TableTab -eq 'rows') { & $queryAction }
                elseif ($view.Data) { & $setGrid $view $view.Data }
            }
        }
    }.GetNewClosure())

    foreach ($entry in @(@('UsagePagePrev', -1), @('UsagePageNext', 1))) {
        $button = & $find $entry[0]
        $direction = [int]$entry[1]
        $button.Add_Click({
            if ($view.Rendering) { return }
            $state = & $updatePagerState $view
            if ($state.TotalPages -le 1) { return }
            if ($view.TableTab -eq 'rows') {
                $nextPage = [Math]::Max(1, [Math]::Min([int]$state.TotalPages, [int]$state.Page + $direction))
                if ($nextPage -eq [int]$state.Page) { return }
                $view.Page = $nextPage
                (& $find 'UsagePageInput').Text = [string]$nextPage
                (& $find 'UsagePagePrev').IsEnabled = ($nextPage -gt 1)
                (& $find 'UsagePageNext').IsEnabled = ($nextPage -lt [int]$state.TotalPages)
                & $scrollBodyToDetailTop
                & $queryAction
            } else {
                $nextPage = [Math]::Max(1, [Math]::Min([int]$state.TotalPages, [int]$state.Page + $direction))
                if ($nextPage -eq [int]$state.Page) { return }
                $view.ModelPage = $nextPage
                & $scrollBodyToDetailTop
                if ($view.Data) { & $setGrid $view $view.Data }
            }
        }.GetNewClosure())
    }

    $commitPage = {
        param($source)
        if ($view.Rendering) { return }
        $state = & $updatePagerState $view
        $text = ([string]$source.Text).Trim()
        $parsed = 0
        if (-not [int]::TryParse($text, [ref]$parsed)) { $source.Text = [string]$state.Page; return }
        $target = [Math]::Max(1, [Math]::Min([int]$state.TotalPages, $parsed))
        $source.Text = [string]$target
        if ($target -eq [int]$state.Page) { return }
        & $scrollBodyToDetailTop
        if ($view.TableTab -eq 'rows') { $view.Page = $target; & $queryAction }
        else { $view.ModelPage = $target; if ($view.Data) { & $setGrid $view $view.Data } }
    }.GetNewClosure()
    $pageInput = & $find 'UsagePageInput'
    $pageInput.Add_KeyDown({
        param($sender, $e)
        if ($e.Key -eq [System.Windows.Input.Key]::Enter) { & $commitPage $sender; $e.Handled = $true }
        elseif ($e.Key -eq [System.Windows.Input.Key]::Escape) {
            $state = & $updatePagerState $view
            $sender.Text = [string]$state.Page
            $e.Handled = $true
        }
    }.GetNewClosure())
    $pageInput.Add_LostFocus({ param($sender, $e) & $commitPage $sender }.GetNewClosure())

    $chartPlot = & $find 'UsageChartPlot'
    $chartPlot.Add_SizeChanged({
        if ($view.Rendering -or $null -eq $view.Data) { return }
        if ([string]$view.Range -ne 'heatmap') { & $updateChart $view }
    }.GetNewClosure())

    $clock = New-Object System.Windows.Threading.DispatcherTimer
    $clock.Interval = [TimeSpan]::FromSeconds(30)
    $clock.Add_Tick({ & $updateSyncLabel $view }.GetNewClosure())
    if (-not $DeferClock) { $clock.Start() }
    $view.ClockTimer = $clock

    $view.Rendering = $true
    try {
        & $updateRange $view
        Set-WbUsageMetricSelection $view
        & $updateSyncLabel $view
        $root.FindName('UsageMetricMore').Visibility = [System.Windows.Visibility]::Collapsed
        $root.FindName('UsagePageSize').SelectedIndex = 1
    } finally { $view.Rendering = $false }

    return $view
}

function Get-WbUsageDataTotalPages {
    param([object]$View)
    $data = $View.Data
    if ($null -eq $data) { return 1 }
    if ([string]$View.TableTab -eq 'models') {
        $count = @(Get-WbUsageField $data 'Models').Count
        return [Math]::Max(1, [int][Math]::Ceiling($count / 20.0))
    }
    $total = Get-WbUsageField $data 'TotalRows'
    if ($null -eq $total) { $total = @(Get-WbUsageField $data 'Rows').Count }
    return [Math]::Max(1, [int][Math]::Ceiling([double]$total / [Math]::Max(1, [int]$View.PageSize)))
}

function Get-WbUsageDataPageState {
    param([object]$View)
    $data = $View.Data
    $totalPages = Get-WbUsageDataTotalPages $View
    $isModels = [string]$View.TableTab -eq 'models'
    $page = if ($isModels) { [int]$View.ModelPage } else { [int]$View.Page }
    if ($isModels) {
        $count = if ($null -ne $data) { @(Get-WbUsageField $data 'Models').Count } else { 0 }
        $total = $count
    } else {
        $total = if ($null -ne $data) { Get-WbUsageField $data 'TotalRows' } else { 0 }
        if ($null -eq $total) { $total = if ($null -ne $data) { @(Get-WbUsageField $data 'Rows').Count } else { 0 } }
        $page = [int]$View.Page
    }
    $page = [Math]::Max(1, [Math]::Min([int]$totalPages, $page))
    return [pscustomobject]@{ Page = $page; TotalPages = $totalPages; Total = [int]$total; IsModels = $isModels }
}

function New-WbUsageDetailSection {
    param([object]$Root, [string]$Title, [object[]]$Rows)
    $section = New-Object System.Windows.Controls.StackPanel
    $section.Margin = '0,0,0,14'
    $heading = New-Object System.Windows.Controls.TextBlock
    $heading.Text = $Title
    $heading.FontSize = '12.5'; $heading.FontWeight = 'SemiBold'; $heading.Margin = '0,0,0,6'
    $heading.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.Text')
    [void]$section.Children.Add($heading)
    $card = New-Object System.Windows.Controls.Border
    $card.BorderThickness = '1'; $card.CornerRadius = '8'; $card.Padding = '0'
    $card.SetResourceReference([System.Windows.Controls.Border]::BorderBrushProperty, 'Brush.Border')
    $card.SetResourceReference([System.Windows.Controls.Border]::BackgroundProperty, 'Brush.Surface')
    $list = New-Object System.Windows.Controls.StackPanel
    $first = $true
    foreach ($row in $Rows) {
        $border = New-Object System.Windows.Controls.Border
        if (-not $first) { $border.BorderThickness = '0,1,0,0'; $border.SetResourceReference([System.Windows.Controls.Border]::BorderBrushProperty, 'Brush.Line') }
        $first = $false
        $grid = New-Object System.Windows.Controls.Grid
        $grid.Margin = '12,6,12,6'; $grid.MinHeight = '26'
        $c1 = New-Object System.Windows.Controls.ColumnDefinition; $c1.Width = [System.Windows.GridLength]::new(0, [System.Windows.GridUnitType]::Auto)
        $c2 = New-Object System.Windows.Controls.ColumnDefinition; $c2.Width = [System.Windows.GridLength]::new(1, [System.Windows.GridUnitType]::Star)
        $c3 = New-Object System.Windows.Controls.ColumnDefinition; $c3.Width = [System.Windows.GridLength]::new(0, [System.Windows.GridUnitType]::Auto)
        [void]$grid.ColumnDefinitions.Add($c1); [void]$grid.ColumnDefinitions.Add($c2); [void]$grid.ColumnDefinitions.Add($c3)
        $label = New-Object System.Windows.Controls.TextBlock
        $label.Text = [string]$row.Label; $label.FontSize = '11'; $label.VerticalAlignment = 'Center'; $label.Margin = '0,0,12,0'
        $label.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.TextMuted')
        [void]$grid.Children.Add($label)
        $value = New-Object System.Windows.Controls.TextBlock
        $value.Text = if ($null -eq $row.Value -or [string]$row.Value -eq '') { '—' } else { [string]$row.Value }
        $value.FontSize = if ($row.Mono) { '11' } else { '12' }
        $value.TextAlignment = 'Right'; $value.VerticalAlignment = 'Center'; $value.TextTrimming = 'CharacterEllipsis'
        $value.Margin = '0,0,0,0'
        if ($row.Mono) { $value.FontFamily = New-Object System.Windows.Media.FontFamily('Consolas') }
        if ($row.Strong) { $value.FontWeight = 'SemiBold' }
        $brushKey = if ($row.Muted) { 'Brush.TextMuted' } else { 'Brush.Text' }
        $value.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, $brushKey)
        $value.ToolTip = if ($row.Tooltip) { [string]$row.Tooltip } elseif ($value.Text -ne '—') { $value.Text } else { $null }
        [System.Windows.Controls.Grid]::SetColumn($value, 1)
        [void]$grid.Children.Add($value)
        if ($row.CopyText) {
            $copy = New-Object System.Windows.Controls.Button
            $copy.Content = [string][char]0xE8C8; $copy.FontFamily = New-Object System.Windows.Media.FontFamily('Segoe MDL2 Assets'); $copy.FontSize = '11'
            $copy.Width = 24; $copy.Height = 24; $copy.MinWidth = 0; $copy.Padding = '0'; $copy.Margin = '6,0,0,0'; $copy.ToolTip = '复制记录 ID'
            $ghostStyle = $Root.FindResource('Button.Ghost')
            if ($ghostStyle) { $copy.Style = $ghostStyle }
            $copyText = [string]$row.CopyText
            $copy.Add_Click({ try { [System.Windows.Clipboard]::SetText($copyText); $copy.ToolTip = '已复制' } catch { } }.GetNewClosure())
            [System.Windows.Controls.Grid]::SetColumn($copy, 2)
            [void]$grid.Children.Add($copy)
        }
        $border.Child = $grid
        [void]$list.Children.Add($border)
    }
    $card.Child = $list
    [void]$section.Children.Add($card)
    return $section
}

function Show-WbUsageDetail {
    param([object]$View, [object]$Row)
    $fields = $View.Root.FindName('UsageDetailFields')
    $fields.Children.Clear()
    $title = $View.Root.FindName('UsageDetailTitle')
    $isTrae = ($View.Data -and [bool](Get-WbUsageField $View.Data 'IsTrae'))
    if ($null -eq $Row) {
        $title.Text = 'TRAE 账期详情 · 不随日期筛选'
        $planRows = New-Object System.Collections.Generic.List[object]
        $planRows.Add([pscustomobject]@{ Label = 'CUE 总消耗（Token）'; Value = (Format-WbUsageNumber (Get-WbUsageField $View.Data 'CueTokens')); Mono = $true })
        if (Get-WbUsageField $View.Data 'OveragePanel') { $planRows.Add([pscustomobject]@{ Label = '本期超额用量'; Value = [string](Get-WbUsageField $View.Data 'OveragePanel') }) }
        if (Get-WbUsageField $View.Data 'EnterprisePanel') { $planRows.Add([pscustomobject]@{ Label = '企业内置模型'; Value = [string](Get-WbUsageField $View.Data 'EnterprisePanel') }) }
        foreach ($item in @(Get-WbUsageField $View.Data 'BillingModels')) {
            if ($item) { $planRows.Add([pscustomobject]@{ Label = '本期 · ' + [string]$item.model; Value = '￥' + [string]$item.used }) }
        }
        if ($planRows.Count -gt 0) { [void]$fields.Children.Add((New-WbUsageDetailSection -Root $View.Root -Title '套餐账期' -Rows $planRows.ToArray())) }
        $quotaRows = New-Object System.Collections.Generic.List[object]
        foreach ($group in @(Get-WbUsageField $View.Data 'Periods') + @(Get-WbUsageField $View.Data 'Limits')) {
            if (-not $group) { continue }
            $prefix = if ($group.'周期') { $group.'周期' } else { '配额' }
            foreach ($prop in ($group.PSObject.Properties | Sort-Object Name)) {
                if ($prop.Name -ne '周期') { $quotaRows.Add([pscustomobject]@{ Label = [string]$prefix + ' · ' + $prop.Name; Value = [string]$prop.Value }) }
            }
        }
        if ($quotaRows.Count -gt 0) { [void]$fields.Children.Add((New-WbUsageDetailSection -Root $View.Root -Title '周期与配额' -Rows $quotaRows.ToArray())) }
        $View.Root.FindName('UsageDetailOverlay').Visibility = [System.Windows.Visibility]::Visible
        return
    }
    $title.Text = if ($isTrae) { 'TRAE 用量详情' } else { '请求详情' }
    $basic = New-Object System.Collections.Generic.List[object]
    $timeFull = [string](Get-WbUsageField $Row 'TimeFull')
    if (-not $timeFull) { $timeFull = [string](Get-WbUsageField $Row 'TimeLocal') }
    if (-not $timeFull) { $timeFull = [string](Get-WbUsageField $Row 'TimestampUtc') }
    $basic.Add([pscustomobject]@{ Label = '时间'; Value = $timeFull })
    $basic.Add([pscustomobject]@{ Label = '模型'; Value = [string](Get-WbUsageField $Row 'Model'); Mono = $true })
    $basic.Add([pscustomobject]@{ Label = '数据来源'; Value = $(if ($isTrae) { 'TRAE 官方导出' } else { 'Claude Code 本地统计' }) })
    if ($isTrae) {
        $basic.Add([pscustomobject]@{ Label = '消耗来源'; Value = [string](Get-WbUsageField $Row 'Source') })
        $basic.Add([pscustomobject]@{ Label = '客户端'; Value = [string](Get-WbUsageField $Row 'Client') })
        $basic.Add([pscustomobject]@{ Label = 'Session ID'; Value = [string](Get-WbUsageField $Row 'Id'); Mono = $true; CopyText = [string](Get-WbUsageField $Row 'Id') })
    } else {
        $basic.Add([pscustomobject]@{ Label = '记录 ID'; Value = [string](Get-WbUsageField $Row 'Id'); Mono = $true; CopyText = [string](Get-WbUsageField $Row 'Id') })
        $stop = Get-WbUsageField $Row 'StopReason'
        if ($null -ne $stop -and [string]$stop) { $basic.Add([pscustomobject]@{ Label = '结束原因'; Value = [string]$stop }) }
    }
    [void]$fields.Children.Add((New-WbUsageDetailSection -Root $View.Root -Title '基本信息' -Rows $basic.ToArray()))

    $tokens = New-Object System.Collections.Generic.List[object]
    $tokens.Add([pscustomobject]@{ Label = $(if ($isTrae) { '输入' } else { '新增输入' }); Value = (Format-WbUsageNumber (Get-WbUsageField $Row 'InputTokens')) })
    $tokens.Add([pscustomobject]@{ Label = '输出'; Value = (Format-WbUsageNumber (Get-WbUsageField $Row 'OutputTokens')) })
    $tokens.Add([pscustomobject]@{ Label = $(if ($isTrae) { '缓存写入/命中' } else { '缓存写入' }); Value = (Format-WbUsageNumber (Get-WbUsageField $Row 'CacheWriteTokens')) })
    $tokens.Add([pscustomobject]@{ Label = $(if ($isTrae) { '读取缓存' } else { '缓存命中' }); Value = (Format-WbUsageNumber (Get-WbUsageField $Row 'CacheReadTokens')) })
    $rowRate = Get-WbUsageField $Row 'CacheHitRate'
    if (-not $isTrae) { $tokens.Add([pscustomobject]@{ Label = '缓存命中率'; Value = (Format-WbUsageHitRate $rowRate) }) }
    $totalTokens = Get-WbUsageField $Row 'TotalTokens'
    if ($isTrae -and $null -ne $totalTokens) { $tokens.Add([pscustomobject]@{ Label = '实际 Token'; Value = (Format-WbUsageNumber $totalTokens); Strong = $true }) }
    [void]$fields.Children.Add((New-WbUsageDetailSection -Root $View.Root -Title 'Tokens 用量' -Rows $tokens.ToArray()))

    if ($isTrae) {
        $extra = New-Object System.Collections.Generic.List[object]
        $extra.Add([pscustomobject]@{ Label = '记录数'; Value = (Format-WbUsageNumber (Get-WbUsageField $Row 'Records')) })
        $extra.Add([pscustomobject]@{ Label = '模型调用次数'; Value = (Format-WbUsageNumber (Get-WbUsageField $Row 'RequestCount')) })
        $extra.Add([pscustomobject]@{ Label = '计费 Token（实际 ÷ 2）'; Value = (Format-WbTraeBillable (Get-WbUsageField $Row 'BillableTokens')); Strong = $true })
        $extra.Add([pscustomobject]@{ Label = '官网 Token 消耗'; Value = (Format-WbUsageNumber (Get-WbUsageField $Row 'OfficialTokens')) })
        [void]$fields.Children.Add((New-WbUsageDetailSection -Root $View.Root -Title 'TRAE 计费估算与官网对照' -Rows $extra.ToArray()))
    } else {
        $cost = New-Object System.Collections.Generic.List[object]
        $costValue = Get-WbUsageField $Row 'CostUsd'
        $cost.Add([pscustomobject]@{ Label = '合计'; Value = $(if ($null -eq $costValue) { '未定价' } else { Format-WbUsageCost $costValue }); Strong = ($null -ne $costValue); Muted = ($null -eq $costValue) })
        [void]$fields.Children.Add((New-WbUsageDetailSection -Root $View.Root -Title '成本 (USD)' -Rows $cost.ToArray()))
    }

    $performance = New-Object System.Collections.Generic.List[object]
    $performance.Add([pscustomobject]@{ Label = '耗时 / 首字'; Value = '本地统计不含耗时与首字时间'; Muted = $true })
    [void]$fields.Children.Add((New-WbUsageDetailSection -Root $View.Root -Title '性能' -Rows $performance.ToArray()))
    $View.Root.FindName('UsageDetailOverlay').Visibility = [System.Windows.Visibility]::Visible
}

function Set-WbUsagePresentationData {
    [CmdletBinding()]
    param(
        [AllowNull()][object]$View = $script:WbUsagePresentationActiveView,
        [Parameter(Mandatory = $true)][object]$Data,
        [AllowNull()][object]$Quota,
        [AllowEmptyString()][string]$StatusText = '',
        [switch]$Busy,
        [AllowNull()][object]$SyncAt = $null
    )
    if ($null -eq $View) { throw 'Set-WbUsagePresentationData requires an initialized usage view.' }
    $syncBound = $PSBoundParameters.ContainsKey('SyncAt')
    $incompatibleModel = $false
    $View.Rendering = $true
    try {
        $View.Data = $Data; $View.Quota = $Quota; $View.Busy = [bool]$Busy; $View.StatusText = $StatusText
        if ($syncBound) { $View.SyncAt = $SyncAt }
        $root = $View.Root
        $trae = ([string]$View.App -eq 'trae')
        $dataIsTrae = [bool](Get-WbUsageField $Data 'IsTrae')
        $unknownTrae = $trae -and -not ($dataIsTrae -and (Get-WbUsageField $Data 'ExportedUtc'))
        $summary = Get-WbUsageField $Data 'Summary'
        $requests = Get-WbUsageField $summary 'RequestCount'
        $records = Get-WbUsageField $summary 'Records'
        $totalRows = Get-WbUsageField $Data 'TotalRows'
        if ($null -eq $totalRows) { $totalRows = @(Get-WbUsageField $Data 'Rows').Count }
        $models = @(Get-WbUsageField $Data 'Models')
        $isLoading = $Busy -and $null -eq $summary
        $zeroKnown = $false
        if (-not $unknownTrae) {
            if ($trae) {
                $zeroKnown = ($null -ne $records -and [double]$records -eq 0) -and ($null -eq $requests -or [double]$requests -eq 0)
            } else {
                $zeroKnown = ($null -ne $requests -and [double]$requests -eq 0)
            }
        }
        $hasHeatmapSelection = ([string]$View.Range -eq 'heatmap') -and ($null -ne $View.Heatmap.Start)
        $isEmpty = (-not $Busy) -and ($unknownTrae -or ($zeroKnown -and [int]$totalRows -eq 0 -and -not $hasHeatmapSelection))
        $emptyOverlay = $root.FindName('UsageEmpty')
        $emptyOverlay.Visibility = if ($isEmpty) { [System.Windows.Visibility]::Visible } else { [System.Windows.Visibility]::Collapsed }
        $root.FindName('UsageOverviewCard').Visibility = if ($isEmpty) { [System.Windows.Visibility]::Collapsed } else { [System.Windows.Visibility]::Visible }
        $root.FindName('UsageDetailCard').Visibility = if ($isEmpty) { [System.Windows.Visibility]::Collapsed } else { [System.Windows.Visibility]::Visible }
        $root.FindName('UsageEmptyOfficial').Visibility = if ($unknownTrae -and -not $Quota) { 'Visible' } else { 'Collapsed' }
        $root.FindName('UsageQuotaCard').Visibility = if (([string]$View.App -eq 'claude') -or ($unknownTrae -and -not $Quota)) { 'Collapsed' } else { 'Visible' }
        if ($isEmpty) {
            $emptyTitle = $root.FindName('UsageEmptyTitle'); $emptyBody = $root.FindName('UsageEmptyBody'); $emptySecondary = $root.FindName('UsageEmptySecondary')
            if ($trae) {
                $emptyTitle.Text = if ($unknownTrae) { '连接 TRAE 企业版' } else { '当前范围暂无 TRAE 用量记录' }
                $emptyBody.Text = if ($unknownTrae) { '登录后自动获取近 30 天的 Token 消耗、模型调用次数和本期套餐额度。' } else { '可调整日期或模型筛选，或重新同步近 30 天的明细。' }
                $emptySecondary.Content = '手工录入'
            } else {
                $emptyTitle.Text = '当前范围没有用量数据'
                $emptyBody.Text = '当前筛选范围内没有 Claude Code 本地用量记录。可调整时间范围，或点击「立即同步」扫描本地日志。'
                $emptySecondary.Content = '打开用量设置'
            }
        }

        $root.FindName('UsageBilling').Visibility = if ($trae -and -not $unknownTrae) { [System.Windows.Visibility]::Visible } else { [System.Windows.Visibility]::Collapsed }
        $root.FindName('UsageCostLabel').Text = if ($trae) { '用量记录' } else { '总成本 · USD' }
        $root.FindName('UsageRequestLabel').Text = if ($trae) { '模型调用次数' } else { '总请求数' }
        $root.FindName('UsageCacheLabel').Text = if ($trae) { '读取缓存 Token' } else { '缓存命中率' }
        $root.FindName('UsageTabRowsText').Text = if ($trae) { '用量明细' } else { '请求日志' }
        $root.FindName('UsageTabRowsCount').Text = [string]([int]$totalRows)
        $root.FindName('UsageTabModelsCount').Text = [string]$models.Count

        $root.FindName('UsageTokensLabel').Text = if ($trae) { '实际 Token' } else { 'Token 总量' }
        $root.FindName('UsageTokensHelp').ToolTip = if ($trae) { '优先使用折前总量，补全等无折前列的记录使用导出值。缓存不重复累加。计费 Token 按实际用量 ÷ 2 估算。' } else { '新增输入 + 输出 + 缓存写入 + 缓存命中。' }
        $estimate = $root.FindName('UsageTraeBillable')
        $estimate.Visibility = if ($trae -and -not $unknownTrae) { 'Visible' } else { 'Collapsed' }
        $estimate.Text = if ($trae -and -not $unknownTrae) { '计费 Token（实际 ÷ 2）  ' + (Format-WbTraeBillable (Get-WbUsageField $summary 'BillableTokens')) } else { '' }
        $root.FindName('UsageCacheHelp').ToolTip = if ($trae) { '优先使用折前读取缓存量，已计入输入的缓存不重复累加。' } else { '缓存命中 ÷（新增输入 + 缓存写入 + 缓存命中）。' }
        $root.FindName('UsageSubInputLabel').Text = if ($trae) { '输入' } else { '新增输入' }
        $root.FindName('UsageSubOutputLabel').Text = '输出'
        $root.FindName('UsageSubCacheWriteLabel').Text = if ($trae) { '缓存写入/命中' } else { '缓存写入' }
        $root.FindName('UsageSubCacheReadLabel').Text = if ($trae) { '读取缓存' } else { '缓存命中' }

        $placeholder = if ($isLoading) { '…' } elseif ($zeroKnown -or $unknownTrae) { '—' } elseif ($null -eq $summary) { '—' } else { $null }
        $costText = '—'; $requestsText = '—'; $tokensText = '—'; $cacheText = '—'
        $costTip = $null; $requestsTip = $null; $tokensTip = $null; $cacheTip = $null
        if ($null -ne $placeholder) {
            $costText = $placeholder; $requestsText = $placeholder; $tokensText = $placeholder; $cacheText = $placeholder
        } else {
            if ($trae) {
                if ($null -ne $records) { $costText = Format-WbUsageNumber $records; $costTip = $costText }
                if ($null -ne $requests) { $requestsText = Format-WbUsageNumber $requests; $requestsTip = $requestsText }
                $totalTokens = Get-WbUsageField $summary 'TotalTokens'
                if ($null -ne $totalTokens) { $tokensText = Format-WbUsageCompact $totalTokens; $tokensTip = Format-WbUsageNumber $totalTokens }
                $cacheRead = Get-WbUsageField $summary 'CacheReadTokens'
                if ($null -ne $cacheRead) { $cacheText = Format-WbUsageCompact $cacheRead; $cacheTip = Format-WbUsageNumber $cacheRead }
            } else {
                $cost = Get-WbUsageField $summary 'CostUsd'
                $unpriced = Get-WbUsageField $summary 'UnpricedCount'
                if ($null -ne $cost -and ([double]$unpriced -le 0)) { $costText = Format-WbUsageCostShort $cost; $costTip = Format-WbUsageCost $cost }
                if ($null -ne $requests) { $requestsText = Format-WbUsageNumber $requests; $requestsTip = Format-WbUsageNumber $requests }
                $tokenTotal = [double]0; $hasTokens = $false
                foreach ($modelRow in $models) {
                    foreach ($field in @('InputTokens', 'OutputTokens', 'CacheWriteTokens', 'CacheReadTokens')) {
                        $v = Get-WbUsageField $modelRow $field
                        if ($null -ne $v) { $tokenTotal += [double]$v; $hasTokens = $true }
                    }
                }
                $summaryTokens = Get-WbUsageField $summary 'TotalTokens'
                if ($null -ne $summaryTokens) { $tokensText = Format-WbUsageCompact $summaryTokens; $tokensTip = Format-WbUsageNumber $summaryTokens }
                elseif ($hasTokens) { $tokensText = Format-WbUsageCompact $tokenTotal; $tokensTip = Format-WbUsageNumber $tokenTotal }
                $hitRate = Get-WbUsageField $summary 'CacheHitRate'
                if ($null -ne $hitRate) { $cacheText = Format-WbUsageHitRate $hitRate }
            }
        }
        $costControl = $root.FindName('UsageCost'); $costControl.Text = $costText
        $root.FindName('UsageRequests').Text = $requestsText
        $root.FindName('UsageTokens').Text = $tokensText
        $root.FindName('UsageCacheRate').Text = $cacheText
        $root.FindName('UsageKpiCost').ToolTip = $costTip
        $root.FindName('UsageKpiRequests').ToolTip = $requestsTip
        $root.FindName('UsageKpiTokens').ToolTip = $tokensTip
        $root.FindName('UsageKpiCache').ToolTip = $cacheTip

        $parts = Get-WbUsageSummaryTokenParts $Data
        $subFields = @(
            @('UsageSubInput', 'InputTokens'), @('UsageSubOutput', 'OutputTokens'),
            @('UsageSubCacheWrite', 'CacheWriteTokens'), @('UsageSubCacheRead', 'CacheReadTokens')
        )
        foreach ($entry in $subFields) {
            $v = $parts[$entry[1]]
            $control = $root.FindName($entry[0])
            if ($null -ne $placeholder -or $null -eq $v) { $control.Text = if ($isLoading) { '…' } else { '—' }; $control.ToolTip = $null }
            else { $control.Text = Format-WbUsageCompact $v; $control.ToolTip = Format-WbUsageNumber $v }
        }

        if ($trae -and -not $unknownTrae) {
            $root.FindName('UsageDrill').Text = 'TRAE · 官方明细 ' + ([datetimeoffset]::Parse($Data.ExportedUtc)).ToOffset([timespan]::FromHours(8)).ToString('MM-dd HH:mm')
        } elseif ($unknownTrae) { $root.FindName('UsageDrill').Text = '连接 TRAE 获取用量明细' }
        elseif ($View.Model) { $root.FindName('UsageDrill').Text = 'Claude Code 本地统计 · 模型：' + [string]$View.Model }
        else { $root.FindName('UsageDrill').Text = 'Claude Code 本地统计' }

        Update-WbUsageRangeState $View
        Update-WbUsageQuotaBanner $View
        $root.FindName('UsageStatus').Text = if ($StatusText) { $StatusText } elseif ($Busy) { '查询中…' } else { '已更新' }
        $root.FindName('UsageStatus').ToolTip = $root.FindName('UsageStatus').Text

        $searchBox = $root.FindName('UsageSearch')
        $searchBox.Text = [string]$View.Search
        $searchBox.Visibility = if ([string]$View.TableTab -eq 'rows') { [System.Windows.Visibility]::Visible } else { [System.Windows.Visibility]::Collapsed }
        $searchBox.IsEnabled = ([string]$View.TableTab -eq 'rows')
        $root.FindName('UsageTabRows').IsChecked = ([string]$View.TableTab -eq 'rows')
        $root.FindName('UsageTabModels').IsChecked = ([string]$View.TableTab -eq 'models')

        if ([string]$View.Range -ne 'heatmap') {
            Update-WbUsageChart $View
        }
        Update-WbUsageHeatmap $View
        $incompatibleModel = Set-WbUsageModelOptions -View $View -Options @(Get-WbUsageField $Data 'ModelOptions')
        Set-WbUsageGrid -View $View -Data $Data
        Set-WbUsageMetricSelection $View
        Update-WbUsageSyncLabel $View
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

function Update-WbUsageChart {
    param([object]$View)
    $root = $View.Root
    $plot = $root.FindName('UsageChartPlot')
    $axis = $root.FindName('UsageChartAxis')
    $labels = $root.FindName('UsageChartLabels')
    $chart = $root.FindName('UsageChart')
    $empty = $root.FindName('UsageChartEmpty')
    foreach ($canvas in @($plot, $axis, $labels)) { if ($canvas) { $canvas.Children.Clear() } }
    if ([string]$View.Range -eq 'heatmap') { return }

    $data = $View.Data
    $isTrae = ($data -and [bool](Get-WbUsageField $data 'IsTrae'))
    $metricKey = [string]$View.MetricKey
    $field = Get-WbUsageMetricField -View $View -Key $metricKey
    $metricLabel = Get-WbUsageMetricLabel -View $View -Key $metricKey
    $granularity = if ($isTrae) { '按天' } elseif ([string]$View.Range -eq 'today') { '按小时' } else { '按天' }
    $root.FindName('UsageChartTitle').Text = $metricLabel + ' · ' + $granularity
    $dataMatchesApp = ($null -ne $data) -and (([string]$View.App -eq 'trae') -eq $isTrae)
    $series = if ($dataMatchesApp) { @(Get-WbUsageField $data 'Series') } else { @() }
    $points = New-Object 'System.Collections.Generic.List[object]'
    foreach ($point in $series) {
        $value = Get-WbUsageField $point $field
        if ($null -ne $value) {
            try { $value = [double]$value } catch { $value = $null }
        }
        [void]$points.Add([pscustomobject]@{ Label = [string](Get-WbUsageField $point 'Label'); Value = $value })
    }
    if ($points.Count -eq 0) {
        $chart.Visibility = [System.Windows.Visibility]::Collapsed
        $empty.Text = '暂无趋势数据'
        $empty.Visibility = [System.Windows.Visibility]::Visible
        return
    }
    $chart.Visibility = [System.Windows.Visibility]::Visible
    $empty.Visibility = [System.Windows.Visibility]::Collapsed

    $width = [double]$plot.ActualWidth; if ($width -lt 80) { $width = [Math]::Max(320, [double]$root.ActualWidth - 150) }
    $height = [double]$plot.ActualHeight; if ($height -lt 40) { $height = 124 }
    $numeric = @($points | ForEach-Object { $_.Value } | Where-Object { $null -ne $_ })
    $domainMin = [double]0; $domainMax = [double]1; $allZero = $false
    if ($metricKey -eq 'hitRate' -and -not $isTrae -and $numeric.Count -gt 0) {
        $minValue = [double](($numeric | Measure-Object -Minimum).Minimum)
        $minValue = [Math]::Min(100.0, [Math]::Max(0.0, $minValue))
        $padded = $minValue - [Math]::Max((100.0 - $minValue) / 2.0, 2.0)
        $floor = [Math]::Floor($padded / 5.0) * 5.0
        if ($floor -lt 50) { $floor = 0 }
        $domainMin = $floor; $domainMax = 100.0
    } elseif ($numeric.Count -gt 0) {
        $maxVal = [double](($numeric | Measure-Object -Maximum).Maximum)
        if ($maxVal -le 0) { $domainMax = 1.0; $allZero = $true } else { $domainMax = $maxVal }
    } else {
        $allZero = $true
    }

    $plotHeight = [Math]::Max(30.0, $height - 4.0)
    $topPad = 4.0
    $usableHeight = [Math]::Max(10.0, $plotHeight - $topPad)
    $tickCount = 2
    $tickTexts = @(0..$tickCount | ForEach-Object {
        $tickValue = $domainMin + ($domainMax - $domainMin) * ($_ / $tickCount)
        Format-WbUsageMetricAxis -View $View -Key $metricKey -Value $tickValue
    })
    for ($tick = 0; $tick -le $tickCount; $tick++) {
        $fraction = $tick / $tickCount
        $y = $topPad + $usableHeight * (1 - $fraction)
        $line = New-Object System.Windows.Shapes.Rectangle
        $line.Width = $width; $line.Height = 1; [System.Windows.Controls.Canvas]::SetLeft($line, 0); [System.Windows.Controls.Canvas]::SetTop($line, $y)
        $line.SetResourceReference([System.Windows.Shapes.Shape]::FillProperty, $(if ($tick -eq 0) { 'Brush.Border' } else { 'Brush.Line' }))
        [void]$plot.Children.Add($line)
        $emitLabel = if ($allZero) {
            ($tick -eq 0)
        } elseif ($tick -eq 1) {
            ($tickTexts[1] -ne $tickTexts[0] -and $tickTexts[1] -ne $tickTexts[2])
        } else {
            $true
        }
        if ($emitLabel) {
            $label = New-Object System.Windows.Controls.TextBlock
            $label.Text = $tickTexts[$tick]
            $label.FontSize = '9.5'; $label.Width = 52; $label.TextAlignment = 'Right'; $label.VerticalAlignment = 'Center'
            $label.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.TextMuted')
            [System.Windows.Controls.Canvas]::SetLeft($label, 0); [System.Windows.Controls.Canvas]::SetTop($label, [Math]::Max(-3.0, [Math]::Min($usableHeight - 8.0, $y - 8.0)))
            [void]$axis.Children.Add($label)
        }
    }

    $count = $points.Count
    $spacing = $width / $count
    $barWidth = [Math]::Min(26.0, [Math]::Max(2.0, $spacing * 0.58))
    $slotStyle = $null
    try { $slotStyle = $root.FindResource('Usage.ChartSlot') } catch { $slotStyle = $null }
    for ($i = 0; $i -lt $count; $i++) {
        $point = $points[$i]
        $hit = New-Object System.Windows.Controls.Grid
        $hit.Width = [Math]::Max(1.0, $spacing); $hit.Height = $plotHeight
        if ($slotStyle) { $hit.Style = $slotStyle } else { $hit.Background = [System.Windows.Media.Brushes]::Transparent }
        $tooltipValue = Format-WbUsageMetricTooltip -View $View -Key $metricKey -Value $point.Value
        $hit.ToolTip = $point.Label + "`n" + $metricLabel + ': ' + $tooltipValue
        [System.Windows.Automation.AutomationProperties]::SetName($hit, $hit.ToolTip)
        if ($null -ne $point.Value) {
            $heightValue = 0.0
            if ($domainMax -gt $domainMin) {
                $ratio = ([double]$point.Value - $domainMin) / ($domainMax - $domainMin)
                $ratio = [Math]::Max(0.0, [Math]::Min(1.0, $ratio))
                $heightValue = $usableHeight * $ratio
            }
            if ($heightValue -gt 0) {
                $bar = New-Object System.Windows.Controls.Border
                $bar.Width = $barWidth; $bar.Height = [Math]::Max(2.0, $heightValue)
                $bar.CornerRadius = '3,3,0,0'
                $bar.HorizontalAlignment = 'Center'; $bar.VerticalAlignment = 'Bottom'
                $bar.SetResourceReference([System.Windows.Controls.Border]::BackgroundProperty, 'Brush.UsageChart')
                $bar.IsHitTestVisible = $false
                [void]$hit.Children.Add($bar)
            }
        }
        [System.Windows.Controls.Canvas]::SetLeft($hit, $i * $spacing); [System.Windows.Controls.Canvas]::SetTop($hit, 0)
        [void]$plot.Children.Add($hit)
    }

    $maxLabels = [Math]::Max(2, [int][Math]::Floor($width / 64))
    $step = [Math]::Max(1, [int][Math]::Ceiling($count / [double]$maxLabels))
    $spansMultipleYears = $false
    $firstDate = $null; $lastDate = $null
    foreach ($pt in @($points[0], $points[$points.Count - 1])) {
        $d = [datetime]::MinValue
        if ([datetime]::TryParseExact($pt.Label, 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$d)) {
            if ($null -eq $firstDate) { $firstDate = $d } else { $lastDate = $d }
        }
    }
    if ($null -ne $firstDate -and $null -ne $lastDate -and $firstDate.Year -ne $lastDate.Year) { $spansMultipleYears = $true }
    for ($i = 0; $i -lt $count; $i += $step) {
        $text = [string]$points[$i].Label
        $d = [datetime]::MinValue
        if ([datetime]::TryParseExact($text, 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$d)) {
            if ($spansMultipleYears) { $text = $d.ToString('yy-MM-dd') } else { $text = $d.ToString('MM-dd') }
        }
        $tickLabel = New-Object System.Windows.Controls.TextBlock
        $tickLabel.Text = $text; $tickLabel.FontSize = '9.5'; $tickLabel.Width = 62; $tickLabel.TextAlignment = 'Center'
        $tickLabel.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.TextMuted')
        $center = ($i + 0.5) * $spacing
        [System.Windows.Controls.Canvas]::SetLeft($tickLabel, $center - 31.0)
        [System.Windows.Controls.Canvas]::SetTop($tickLabel, 3.0)
        [void]$labels.Children.Add($tickLabel)
    }
}

function Set-WbUsageModelOptions {
    param([object]$View, [object[]]$Options)
    $root = $View.Root
    $prior = $View.Model
    $panel = $root.FindName('UsageModelOptions')
    $panel.Children.Clear()
    $counts = @{}
    foreach ($stat in @(Get-WbUsageField $View.Data 'Models')) {
        if (-not $stat) { continue }
        $name = [string](Get-WbUsageField $stat 'Model')
        if (-not $name) { continue }
        $count = Get-WbUsageField $stat 'RequestCount'
        if ($null -eq $count) { $count = Get-WbUsageField $stat 'Records' }
        $counts[$name] = $count
    }
    $items = New-Object System.Collections.Generic.List[object]
    [void]$items.Add([pscustomobject]@{ Name = $null; Label = '全部模型'; Count = $null })
    foreach ($name in $Options) {
        if ($null -eq $name -or -not [string]$name) { continue }
        $itemName = [string]$name
        [void]$items.Add([pscustomobject]@{ Name = $itemName; Label = $itemName; Count = $(if ($counts.ContainsKey($itemName)) { $counts[$itemName] } else { $null }) })
    }
    $available = @($items | ForEach-Object { $_.Name })
    $hadIncompatibleModel = ($null -ne $prior -and $available -notcontains [string]$prior)
    if ($hadIncompatibleModel) { $View.Model = $null }
    $selectedName = $View.Model
    $itemStyle = $root.FindResource('Usage.MenuItem')
    $popup = $root.FindName('UsageModelPopup')
    $view = $View
    $queryAction = $View.Heatmap.QueryAction
    foreach ($item in $items) {
        $button = New-Object System.Windows.Controls.Button
        $button.Style = $itemStyle; $button.Tag = $item.Name
        $grid = New-Object System.Windows.Controls.Grid
        $c1 = New-Object System.Windows.Controls.ColumnDefinition; $c1.Width = [System.Windows.GridLength]::new(18)
        $c2 = New-Object System.Windows.Controls.ColumnDefinition; $c2.Width = [System.Windows.GridLength]::new(1, [System.Windows.GridUnitType]::Star)
        $c3 = New-Object System.Windows.Controls.ColumnDefinition; $c3.Width = [System.Windows.GridLength]::new(0, [System.Windows.GridUnitType]::Auto)
        [void]$grid.ColumnDefinitions.Add($c1); [void]$grid.ColumnDefinitions.Add($c2); [void]$grid.ColumnDefinitions.Add($c3)
        $check = New-Object System.Windows.Controls.TextBlock
        $check.Text = if ([string]$selectedName -eq [string]$item.Name) { '✓' } else { '' }
        $check.FontSize = '11'; $check.VerticalAlignment = 'Center'
        $check.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.Accent')
        [void]$grid.Children.Add($check)
        $label = New-Object System.Windows.Controls.TextBlock
        $label.Text = [string]$item.Label; $label.FontFamily = New-Object System.Windows.Media.FontFamily('Consolas'); $label.FontSize = '11'
        $label.VerticalAlignment = 'Center'; $label.TextTrimming = 'CharacterEllipsis'; $label.ToolTip = [string]$item.Label
        $label.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.Text')
        [System.Windows.Controls.Grid]::SetColumn($label, 1); [void]$grid.Children.Add($label)
        if ($null -ne $item.Count) {
            $count = New-Object System.Windows.Controls.TextBlock
            $count.Text = Format-WbUsageNumber $item.Count; $count.FontSize = '10.5'; $count.VerticalAlignment = 'Center'; $count.Margin = '10,0,0,0'
            $count.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.TextMuted')
            [System.Windows.Controls.Grid]::SetColumn($count, 2); [void]$grid.Children.Add($count)
        }
        $button.Content = $grid
        $button.ToolTip = [string]$item.Label
        $modelValue = $item.Name
        $button.Add_Click({
            $popup.IsOpen = $false
            if ($view.Rendering) { return }
            $nextModel = $modelValue
            if ([string]$view.Model -eq [string]$nextModel) { return }
            $view.Model = $nextModel; $view.Page = 1; $view.ModelPage = 1
            $triggerLabel = if ($nextModel) { [string]$nextModel } else { '全部模型' }
            $root.FindName('UsageModelLabel').Text = $triggerLabel
            $root.FindName('UsageModel').ToolTip = '按模型筛选（当前：' + $triggerLabel + '）'
            & $queryAction
        }.GetNewClosure())
        [void]$panel.Children.Add($button)
    }
    $triggerLabel = if ($View.Model) { [string]$View.Model } else { '全部模型' }
    $root.FindName('UsageModelLabel').Text = $triggerLabel
    $root.FindName('UsageModel').ToolTip = '按模型筛选（当前：' + $triggerLabel + '）'
    return [bool]($hadIncompatibleModel -and ($View.App -ne 'trae' -or (Get-WbUsageField $View.Data 'IsTrae')))
}

function Set-WbUsageGrid {
    param([object]$View, [object]$Data)
    $root = $View.Root; $grid = $root.FindName('UsageGrid')
    $tabMode = [string]$View.TableTab
    $isTrae = [bool](Get-WbUsageField $Data 'IsTrae')
    $previousVisibility = $View.ColumnVisibility[[string]$View.ColumnVisibilityTab]
    if ($null -eq $previousVisibility) { $previousVisibility = @{}; $View.ColumnVisibility[[string]$View.ColumnVisibilityTab] = $previousVisibility }
    if ($View.CaptureColumns) {
        foreach ($existing in $grid.Columns) {
            $key = [string]$existing.SortMemberPath
            if (-not $key -and $existing.Binding -and $existing.Binding.Path) { $key = [string]$existing.Binding.Path.Path }
            if ($key) { $previousVisibility[$key] = ($existing.Visibility -ne [System.Windows.Visibility]::Collapsed) }
        }
    }
    $visibility = $View.ColumnVisibility[$tabMode]
    if ($null -eq $visibility) { $visibility = @{}; $View.ColumnVisibility[$tabMode] = $visibility }
    $grid.Columns.Clear()
    $specs = @()
    if ($isTrae) {
        if ($tabMode -eq 'models') {
            $specs = @(
                @('Model', '模型', '*', $true), @('RecordsText', '记录数', 76, $true), @('TotalTokensText', '实际 Token', 105, $true), @('BillableTokensText', '计费 Token', 114, $true),
                @('InputText', '输入', 92, $true), @('OutputText', '输出', 84, $true), @('CacheReadText', '读取缓存', 100, $true),
                @('CacheWriteText', '缓存写入/命中', 112, $true), @('RequestText', '模型调用', 80, $true)
            )
        } else {
            $specs = @(
                @('TimeText', '时间', 148, $true), @('Model', '模型', '*', $true), @('TotalTokensText', '实际 Token', 105, $true), @('BillableTokensText', '计费 Token', 114, $true),
                @('RequestText', '模型调用', 80, $true), @('InputText', '输入', 92, $true), @('OutputText', '输出', 84, $true),
                @('CacheReadText', '读取缓存', 100, $true), @('CacheWriteText', '缓存写入/命中', 112, $true), @('Source', '消耗来源', 96, $true), @('Client', '客户端', 110, $true)
            )
        }
    } elseif ($tabMode -eq 'models') {
        $specs = @(
            @('Model', '模型', '*', $true), @('CostText', '成本 USD', 90, $true), @('RequestText', '请求数', 76, $true),
            @('TotalTokensText', 'Token 总量', 96, $true), @('InputText', '新增输入', 88, $true), @('OutputText', '输出', 80, $true),
            @('CacheWriteText', '缓存写入', 88, $true), @('CacheReadText', '缓存命中', 88, $true), @('CacheHitRateText', '命中率', 72, $true)
        )
    } else {
        $specs = @(
            @('TimeText', '时间', 148, $true), @('Model', '模型', '*', $true), @('CostText', '成本 USD', 90, $true),
            @('InputText', '新增输入', 88, $true), @('OutputText', '输出', 80, $true), @('CacheWriteText', '缓存写入', 88, $false),
            @('CacheReadText', '缓存命中', 88, $true), @('CacheHitRateText', '命中率', 72, $false)
        )
    }
    $optionPanel = $root.FindName('UsageColumnOptions'); $optionPanel.Children.Clear()
    $sortLabels = @{ Model = 'Model'; CostText = 'CostUsd'; InputText = 'InputTokens'; OutputText = 'OutputTokens'; CacheWriteText = 'CacheWriteTokens'; CacheReadText = 'CacheReadTokens'; RequestText = 'RequestCount'; TotalTokensText = 'TotalTokens'; CacheHitRateText = 'CacheHitRate'; Records = 'Records'; RecordsText = 'Records'; BillableTokensText = 'BillableTokens' }
    $numericCols = @{ CostText = 'CostText'; InputText = 'InputFull'; OutputText = 'OutputFull'; CacheWriteText = 'CacheWriteFull'; CacheReadText = 'CacheReadFull'; CacheHitRateText = 'CacheHitRateText'; RequestText = 'RequestFull'; TotalTokensText = 'TotalTokensFull'; RecordsText = 'RecordsFull'; BillableTokensText = 'BillableTokensFull' }
    $baseTextStyle = $null; $numericHeaderStyle = $null; $monoFont = $null
    try { $baseTextStyle = $root.FindResource('DataGrid.Text') } catch { $baseTextStyle = $null }
    try { $numericHeaderStyle = $root.FindResource('Usage.NumericColumnHeader') } catch { $numericHeaderStyle = $null }
    try { $monoFont = $root.FindResource('Font.Mono') } catch { $monoFont = $null }
    foreach ($spec in $specs) {
        $binding = [System.Windows.Data.Binding]::new([string]$spec[0])
        $column = New-Object System.Windows.Controls.DataGridTextColumn
        $columnKey = [string]$spec[0]
        $headerLabel = [string]$spec[1]
        $isSortable = ($tabMode -eq 'models')
        $isNumeric = $numericCols.ContainsKey($columnKey)
        $sortField = if ($sortLabels.ContainsKey($columnKey)) { $sortLabels[$columnKey] } else { $columnKey }
        if ($isSortable -and [string]$View.SortKey -eq $sortField) { $headerLabel += $(if ([string]$View.SortDir -eq 'Asc') { ' ↑' } else { ' ↓' }) }
        $column.Header = $headerLabel
        $column.Binding = $binding
        $column.SortMemberPath = $columnKey
        $column.CanUserSort = $isSortable
        if ($isNumeric -and $numericHeaderStyle) { $column.HeaderStyle = $numericHeaderStyle }
        $cellStyle = if ($baseTextStyle) { New-Object System.Windows.Style([System.Windows.Controls.TextBlock], $baseTextStyle) } else { New-Object System.Windows.Style([System.Windows.Controls.TextBlock]) }
        $cellStyle.Setters.Add((New-Object System.Windows.Setter([System.Windows.Controls.TextBlock]::MarginProperty, [System.Windows.Thickness]::new(8, 0, 8, 0))))
        $cellStyle.Setters.Add((New-Object System.Windows.Setter([System.Windows.Controls.TextBlock]::VerticalAlignmentProperty, [System.Windows.VerticalAlignment]::Center)))
        $cellStyle.Setters.Add((New-Object System.Windows.Setter([System.Windows.Controls.TextBlock]::TextTrimmingProperty, [System.Windows.TextTrimming]::CharacterEllipsis)))
        if ($isNumeric) {
            $cellStyle.Setters.Add((New-Object System.Windows.Setter([System.Windows.Controls.TextBlock]::TextAlignmentProperty, [System.Windows.TextAlignment]::Right)))
            if ($monoFont) { $cellStyle.Setters.Add((New-Object System.Windows.Setter([System.Windows.Controls.TextBlock]::FontFamilyProperty, $monoFont))) }
        } elseif ($columnKey -eq 'TimeText' -or $columnKey -eq 'Model') {
            if ($monoFont) { $cellStyle.Setters.Add((New-Object System.Windows.Setter([System.Windows.Controls.TextBlock]::FontFamilyProperty, $monoFont))) }
            if ($columnKey -eq 'Model') { $cellStyle.Setters.Add((New-Object System.Windows.Setter([System.Windows.Controls.TextBlock]::FontWeightProperty, [System.Windows.FontWeights]::Medium))) }
        }
        $toolTipPath = if ($columnKey -eq 'TimeText') { 'TimeFull' } elseif ($isNumeric) { [string]$numericCols[$columnKey] } else { $null }
        $toolTipBinding = if ($toolTipPath) { [System.Windows.Data.Binding]::new($toolTipPath) } else { $binding }
        $cellStyle.Setters.Add((New-Object System.Windows.Setter([System.Windows.Controls.TextBlock]::ToolTipProperty, $toolTipBinding)))
        $column.ElementStyle = $cellStyle
        if ($spec[2] -eq '*') {
            $column.Width = '*'
            if ($columnKey -eq 'Model') { $column.MinWidth = 220 }
        } else {
            $colWidth = [double]$spec[2]
            $column.Width = $colWidth
            $column.MinWidth = $colWidth
        }
        $defaultVisible = [bool]$spec[3]
        $visible = if ($visibility.ContainsKey($columnKey)) { [bool]$visibility[$columnKey] } else { $defaultVisible }
        if (-not $visible) { $column.Visibility = [System.Windows.Visibility]::Collapsed }
        [void]$grid.Columns.Add($column)
        $check = New-Object System.Windows.Controls.CheckBox
        $check.Content = [string]$spec[1]; $check.IsChecked = $visible; $check.Margin = '3,2'
        $check.SetResourceReference([System.Windows.Controls.Control]::ForegroundProperty, 'Brush.Text')
        $check.Tag = $column
        $columnRef = $column; $columnKeyRef = $columnKey; $visibilityRef = $visibility
        $check.Add_Checked({ $columnRef.Visibility = [System.Windows.Visibility]::Visible; $visibilityRef[$columnKeyRef] = $true }.GetNewClosure())
        $check.Add_Unchecked({ $columnRef.Visibility = [System.Windows.Visibility]::Collapsed; $visibilityRef[$columnKeyRef] = $false }.GetNewClosure())
        [void]$optionPanel.Children.Add($check)
    }
    $View.ColumnVisibilityTab = $tabMode

    $sourceName = if ($tabMode -eq 'models') { 'Models' } else { 'Rows' }
    $source = @(Get-WbUsageField $Data $sourceName)
    $now = [datetimeoffset]::Now
    $formatted = foreach ($row in $source) {
        if ($null -eq $row) { continue }
        $entry = [ordered]@{}
        foreach ($name in @('Id', 'TimestampUtc', 'Model', 'StopReason')) { $entry[$name] = Get-WbUsageField $row $name }
        $tsText = [string]$entry.TimestampUtc
        $parsed = $null
        if ($tsText) {
            try { $parsed = [datetimeoffset]::Parse($tsText, [Globalization.CultureInfo]::InvariantCulture).ToLocalTime() }
            catch { try { $parsed = [datetimeoffset]::Parse($tsText, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal).ToLocalTime() } catch { $parsed = $null } }
        }
        if ($null -ne $parsed) {
            $localDate = $parsed.Date
            $entry.TimeFull = $parsed.ToString('yyyy-MM-dd HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture)
            $entry.TimeText = if ($localDate -eq $now.Date) {
                $parsed.ToString('HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture)
            } elseif ($localDate.Year -eq $now.Year) {
                $parsed.ToString('MM-dd HH:mm', [Globalization.CultureInfo]::InvariantCulture)
            } else {
                $parsed.ToString('yyyy-MM-dd HH:mm', [Globalization.CultureInfo]::InvariantCulture)
            }
        } else {
            $entry.TimeFull = $tsText
            $entry.TimeText = $tsText
        }
        $costRaw = Get-WbUsageField $row 'CostUsd'
        $entry.CostUsd = $costRaw
        $entry.CostText = if ($null -eq $costRaw) { '未定价' } else { Format-WbUsageCost $costRaw }
        foreach ($map in @(
            @('InputTokens', 'InputText', 'Sort_InputTokens', 'InputFull'), @('OutputTokens', 'OutputText', 'Sort_OutputTokens', 'OutputFull'),
            @('CacheWriteTokens', 'CacheWriteText', 'Sort_CacheWriteTokens', 'CacheWriteFull'), @('CacheReadTokens', 'CacheReadText', 'Sort_CacheReadTokens', 'CacheReadFull'),
            @('RequestCount', 'RequestText', 'Sort_RequestCount', 'RequestFull'), @('TotalTokens', 'TotalTokensText', 'Sort_TotalTokens', 'TotalTokensFull'),
            @('Records', 'RecordsText', 'Sort_Records', 'RecordsFull'), @('BillableTokens', 'BillableTokensText', 'Sort_BillableTokens', 'BillableTokensFull')
        )) {
            $raw = Get-WbUsageField $row $map[0]
            $entry[$map[0]] = $raw
            $entry[$map[2]] = $raw
            $entry[$map[1]] = if ($null -eq $raw) { '—' } else { Format-WbUsageCompact $raw }
            $entry[$map[3]] = if ($null -eq $raw) { '—' } else { Format-WbUsageNumber $raw }
        }
        $inputRaw = Get-WbUsageField $row 'InputTokens'; $outputRaw = Get-WbUsageField $row 'OutputTokens'
        $writeRaw = Get-WbUsageField $row 'CacheWriteTokens'; $readRaw = Get-WbUsageField $row 'CacheReadTokens'
        $entry.Sort_TotalTokens = if ($null -ne $inputRaw -or $null -ne $outputRaw -or $null -ne $writeRaw -or $null -ne $readRaw) { ([double]$inputRaw) + ([double]$outputRaw) + ([double]$writeRaw) + ([double]$readRaw) } else { $null }
        $entry.TotalTokensText = if ($null -ne $entry.Sort_TotalTokens) { Format-WbUsageCompact $entry.Sort_TotalTokens } else { '—' }
        $entry.TotalTokensFull = if ($null -ne $entry.Sort_TotalTokens) { Format-WbUsageNumber $entry.Sort_TotalTokens } else { '—' }
        $hitRaw = Get-WbUsageField $row 'CacheHitRate'
        $entry.Sort_CacheHitRate = $hitRaw
        $entry.CacheHitRateText = Format-WbUsageHitRate $hitRaw
        $entry.CacheHitRate = $hitRaw
        $entry.TotalTokens = Get-WbUsageField $row 'TotalTokens'
        $entry.OfficialTokens = Get-WbUsageField $row 'OfficialTokens'
        $entry.Records = Get-WbUsageField $row 'Records'
        $entry.Source = Get-WbUsageField $row 'Source'
        $entry.Client = Get-WbUsageField $row 'Client'
        if ($isTrae) {
            try {
                $beijing = [datetimeoffset]::Parse($tsText, [Globalization.CultureInfo]::InvariantCulture).ToOffset([timespan]::FromHours(8))
                $entry.TimeFull = $beijing.ToString('yyyy-MM-dd HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture)
                $entry.TimeLocal = $entry.TimeFull
                $nowBeijing = [datetimeoffset]::Now.ToOffset([timespan]::FromHours(8))
                $entry.TimeText = if ($beijing.Date -eq $nowBeijing.Date) {
                    $beijing.ToString('HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture)
                } elseif ($beijing.Year -eq $nowBeijing.Year) {
                    $beijing.ToString('MM-dd HH:mm', [Globalization.CultureInfo]::InvariantCulture)
                } else {
                    $beijing.ToString('yyyy-MM-dd HH:mm', [Globalization.CultureInfo]::InvariantCulture)
                }
            } catch { $entry.TimeLocal = $entry.TimeFull }
            $entry.TotalTokensText = Format-WbUsageCompact $entry.TotalTokens
            $entry.TotalTokensFull = Format-WbUsageNumber $entry.TotalTokens
            $entry.RequestCount = Get-WbUsageField $row 'RequestCount'
            $entry.RequestText = Format-WbUsageCompact $entry.RequestCount
            $entry.RequestFull = Format-WbUsageNumber $entry.RequestCount
            $entry.InputText = Format-WbUsageCompact $entry.Sort_InputTokens
            $entry.OutputText = Format-WbUsageCompact $entry.Sort_OutputTokens
            $entry.CacheReadText = Format-WbUsageCompact $entry.Sort_CacheReadTokens
            $entry.CacheWriteText = Format-WbUsageCompact $entry.Sort_CacheWriteTokens
            $entry.Sort_TotalTokens = $entry.TotalTokens
            $entry.BillableTokensText = Format-WbTraeBillable $entry.BillableTokens
            $entry.BillableTokensFull = Format-WbTraeBillable $entry.BillableTokens
            $entry.RecordsText = Format-WbUsageCompact $entry.Sort_Records
        }
        [pscustomobject]$entry
    }
    $formattedRows = @($formatted)
    $modelsTotal = $formattedRows.Length
    $rowsToShow = $formattedRows
    $pagerState = Get-WbUsageDataPageState $View
    if ($tabMode -eq 'models') {
        $key = [string]$View.SortKey
        if (-not $key) { $key = 'RequestCount' }
        $isDesc = ([string]$View.SortDir -ne 'Asc')
        if ($key -eq 'Model') {
            $rowsToShow = @($rowsToShow | Sort-Object -Property @{ Expression = { [string]$_.Model }; Descending = $isDesc }, @{ Expression = { if ($null -ne $_.Sort_RequestCount) { [double]$_.Sort_RequestCount } else { 0 } }; Descending = $true })
        } else {
            $sortProp = 'Sort_' + $key
            $rowsToShow = @($rowsToShow | Sort-Object -Property @{ Expression = { $v = $_.($sortProp); if ($null -eq $v) { 1 } else { 0 } } },
                @{ Expression = { $v = $_.($sortProp); if ($null -eq $v) { 0.0 } else { [double]$v } }; Descending = $isDesc },
                @{ Expression = { if ($null -ne $_.Sort_RequestCount) { [double]$_.Sort_RequestCount } else { 0 } }; Descending = $true },
                @{ Expression = { [string]$_.Model } })
        }
        $modelTotalPages = [Math]::Max(1, [int][Math]::Ceiling($modelsTotal / 20.0))
        $modelPage = [Math]::Max(1, [Math]::Min($modelTotalPages, [int]$View.ModelPage))
        $View.ModelPage = $modelPage
        $rowsToShow = @($rowsToShow | Select-Object -Skip (($modelPage - 1) * 20) -First 20)
    }
    $grid.ItemsSource = $rowsToShow
    $emptyText = if ($rowsToShow.Length -gt 0) { [System.Windows.Visibility]::Collapsed } else { [System.Windows.Visibility]::Visible }
    $gridEmpty = $root.FindName('UsageGridEmpty')
    $gridEmpty.Visibility = $emptyText
    if ($rowsToShow.Length -le 0) { $gridEmpty.Text = if ([string]$View.TableTab -eq 'models') { '暂无模型数据' } else { '暂无数据' } }

    $pager = $root.FindName('UsagePager')
    $pageText = $root.FindName('UsagePageText'); $pageSizeBox = $root.FindName('UsagePageSize')
    $pageInput = $root.FindName('UsagePageInput'); $totalPagesText = $root.FindName('UsagePageTotalPages')
    $prev = $root.FindName('UsagePagePrev'); $next = $root.FindName('UsagePageNext')
    if ($tabMode -eq 'models') {
        $showPager = ($modelTotalPages -gt 1)
        $pager.Visibility = if ($showPager) { [System.Windows.Visibility]::Visible } else { [System.Windows.Visibility]::Collapsed }
        $currentPage = [int]$View.ModelPage
        $pageText.Text = '共 ' + [string]$modelsTotal + ' 个模型'
        $pageSizeBox.Visibility = [System.Windows.Visibility]::Collapsed
        $pageInput.Text = [string]$currentPage
        $totalPagesText.Text = [string]$modelTotalPages
        $prev.IsEnabled = ($currentPage -gt 1)
        $next.IsEnabled = ($currentPage -lt $modelTotalPages)
    } else {
        $total = Get-WbUsageField $Data 'TotalRows'
        if ($null -eq $total) { $total = $rowsToShow.Length }
        $total = [int]$total
        $pageSizeValue = [Math]::Max(1, [int]$View.PageSize)
        $totalPages = [Math]::Max(1, [int][Math]::Ceiling($total / [double]$pageSizeValue))
        $currentPage = if ($null -ne $pagerState.Page) { [int]$pagerState.Page } else { [int]$View.Page }
        $currentPage = [Math]::Max(1, [Math]::Min($totalPages, $currentPage))
        if (-not $View.Busy) { $View.Page = $currentPage }
        $showPager = ($totalPages -gt 1 -or $total -gt 10)
        $pager.Visibility = if ($showPager) { [System.Windows.Visibility]::Visible } else { [System.Windows.Visibility]::Collapsed }
        $pageText.Text = '共 ' + [string]$total + ' 条记录'
        $pageSizeBox.Visibility = [System.Windows.Visibility]::Visible
        foreach ($item in $pageSizeBox.Items) {
            if ($item.Tag -and [int]$item.Tag -eq $pageSizeValue) { $pageSizeBox.SelectedItem = $item; break }
        }
        $pageInput.Text = [string]$currentPage
        $totalPagesText.Text = [string]$totalPages
        $prev.IsEnabled = ($currentPage -gt 1)
        $next.IsEnabled = ($currentPage -lt $totalPages)
    }

    $searchBox = $root.FindName('UsageSearch')
    $searchBox.Text = [string]$View.Search
    $searchBox.Visibility = if ($tabMode -eq 'rows') { [System.Windows.Visibility]::Visible } else { [System.Windows.Visibility]::Collapsed }
    $searchBox.IsEnabled = ($tabMode -eq 'rows')
    $root.FindName('UsageTabRows').IsChecked = ($tabMode -eq 'rows')
    $root.FindName('UsageTabModels').IsChecked = ($tabMode -eq 'models')
}

if ($null -ne $ExecutionContext.SessionState.Module) {
    Export-ModuleMember -Function Initialize-WbUsagePresentation, Get-WbUsagePresentationQuery, Set-WbUsagePresentationData
}
