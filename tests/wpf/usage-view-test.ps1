param([string]$Repo = (Join-Path $PSScriptRoot '..\..'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase
$wpfDir = (Get-Item -LiteralPath (Join-Path $Repo 'app\wpf')).FullName
$presentationPath = Join-Path $wpfDir 'UsagePresentation.ps1'
$script:presentationModule = New-Module -Name WbUsagePresentationTestModule -ArgumentList $presentationPath -ScriptBlock {
    param($Path)
    . $Path
}
$exportedPresentationFunctions = @($script:presentationModule.ExportedCommands.Keys | Sort-Object)
if (($exportedPresentationFunctions -join ',') -ne 'Get-WbUsagePresentationQuery,Initialize-WbUsagePresentation,Set-WbUsagePresentationData') {
    throw ('Presentation module exports unexpected functions: ' + ($exportedPresentationFunctions -join ', '))
}
if (Get-Command Get-WbUsageField -ErrorAction SilentlyContinue) { throw 'Private presentation helper leaked outside the module.' }

function Get-WbUsagePresentationQuery {
    param([object]$View = $script:activeUsageView)
    $command = $script:presentationModule.ExportedCommands['Get-WbUsagePresentationQuery']
    & $command -View $View
}

function Set-WbUsagePresentationData {
    param([object]$View = $script:activeUsageView, [object]$Data, [object]$Quota, [string]$StatusText = '', [switch]$Busy, [object]$SyncAt = $null)
    $command = $script:presentationModule.ExportedCommands['Set-WbUsagePresentationData']
    $arguments = @{ View = $View; Data = $Data; Quota = $Quota; StatusText = $StatusText }
    if ($Busy) { $arguments.Busy = $true }
    if ($PSBoundParameters.ContainsKey('SyncAt')) { $arguments.SyncAt = $SyncAt }
    & $command @arguments
}

function Import-UsageXaml {
    $context = New-Object System.Windows.Markup.ParserContext
    $context.BaseUri = [Uri]::new($wpfDir + '\', [UriKind]::Absolute)
    $stream = [IO.File]::OpenRead((Join-Path $wpfDir 'PageUsage.xaml'))
    try { return [System.Windows.Markup.XamlReader]::Load($stream, $context) }
    finally { $stream.Dispose() }
}

function Set-UsageTheme($Window, [string]$Name) {
    $theme = $Window.Content.Resources['Theme.' + $Name]
    foreach ($key in $theme.Keys) { $Window.Resources[$key] = $theme[$key] }
}

function Assert-Usage($Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Invoke-UsageClick($Element) {
    $args = New-Object System.Windows.RoutedEventArgs([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent)
    $Element.RaiseEvent($args)
}

function Invoke-UsageDispatcher($Window, [scriptblock]$Action) {
    $operation = [System.Action]$Action
    [void]$Window.Dispatcher.Invoke([System.Windows.Threading.DispatcherPriority]::Normal, $operation)
    $Window.UpdateLayout()
}

function Drain-UsageDispatcher($Window) {
    $frame = New-Object System.Windows.Threading.DispatcherFrame
    $timer = New-Object System.Windows.Threading.DispatcherTimer
    $timer.Interval = [TimeSpan]::FromMilliseconds(25)
    $timer.Add_Tick({ $timer.Stop(); $frame.Continue = $false }.GetNewClosure())
    $timer.Start()
    [System.Windows.Threading.Dispatcher]::PushFrame($frame)
    $Window.UpdateLayout()
}

function Save-UsageShot($Window, [string]$Path) {
    $Window.UpdateLayout()
    $width = [Math]::Max(1, [int]$Window.ActualWidth)
    $height = [Math]::Max(1, [int]$Window.ActualHeight)
    $bitmap = New-Object System.Windows.Media.Imaging.RenderTargetBitmap($width, $height, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($Window)
    $encoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $file = [IO.File]::Create($Path)
    try { $encoder.Save($file) } finally { $file.Dispose() }
}

function Find-UsageColumn($Grid, [string]$SortMemberPath) {
    return @($Grid.Columns | Where-Object { [string]$_.SortMemberPath -eq $SortMemberPath })[0]
}

function Find-UsageColumnOption($Root, [string]$Label) {
    return @($Root.FindName('UsageColumnOptions').Children | Where-Object { [string]$_.Content -eq $Label })[0]
}

function Set-UsageRangePreset($Root, [string]$PresetName) {
    Invoke-UsageClick $Root.FindName('UsageRange')
    Invoke-UsageClick $Root.FindName($PresetName)
}

function Invoke-UsageSort($Grid, $Column) {
    $sortingArgs = [System.Windows.Controls.DataGridSortingEventArgs]::new($Column)
    $field = [System.Windows.Controls.DataGrid].GetField('Sorting', [System.Reflection.BindingFlags]'Instance,NonPublic')
    $handler = $field.GetValue($Grid)
    if ($handler) { [void]$handler.DynamicInvoke($Grid, $sortingArgs) }
}

function Get-UsageDetailPairs($FieldsPanel) {
    $pairs = @{}
    foreach ($section in $FieldsPanel.Children) {
        $card = $section.Children[1]
        $list = $card.Child
        foreach ($rowBorder in $list.Children) {
            $g = $rowBorder.Child
            if ($g.Children.Count -ge 2) {
                $pairs[[string]$g.Children[0].Text] = [string]$g.Children[1].Text
            }
        }
    }
    return $pairs
}

function Assert-UsageColumnStyles($Grid, [bool]$ExpectStarModel) {
    foreach ($col in $Grid.Columns) {
        $style = $col.ElementStyle
        Assert-Usage ($null -ne $style) ("列 $($col.SortMemberPath) 缺少 ElementStyle")
        $trimSetter = @($style.Setters | Where-Object { $_.Property -eq [System.Windows.Controls.TextBlock]::TextTrimmingProperty })[0]
        $marginSetter = @($style.Setters | Where-Object { $_.Property -eq [System.Windows.Controls.TextBlock]::MarginProperty })[0]
        $tipSetter = @($style.Setters | Where-Object { $_.Property -eq [System.Windows.Controls.TextBlock]::ToolTipProperty })[0]
        Assert-Usage ($trimSetter -and $trimSetter.Value -eq [System.Windows.TextTrimming]::CharacterEllipsis) ("列 $($col.SortMemberPath) 未设置 CharacterEllipsis")
        Assert-Usage ($marginSetter -and $marginSetter.Value.Left -eq 8) ("列 $($col.SortMemberPath) 左内边距未对齐 8px")
        Assert-Usage ($tipSetter -and $tipSetter.Value -is [System.Windows.Data.Binding]) ("列 $($col.SortMemberPath) 缺少 ToolTip 绑定")
        if ([string]$col.SortMemberPath -eq 'TimeText') {
            Assert-Usage ($tipSetter.Value.Path.Path -eq 'TimeFull') 'TimeText 列 ToolTip 未绑定到 TimeFull'
        }
        if ([string]$col.SortMemberPath -eq 'Model') {
            Assert-Usage ($col.MinWidth -ge 220) ("Model 列 MinWidth 过小: $($col.MinWidth)")
            if ($ExpectStarModel) { Assert-Usage ($col.Width.IsStar) 'Model 列应使用 * 自适应宽度' }
        }
        if (-not $col.Width.IsStar) {
            Assert-Usage ($col.MinWidth -ge $col.Width.Value) ("固定列 $($col.SortMemberPath) MinWidth 小于宽度: $($col.MinWidth) < $($col.Width.Value)")
        }
    }
}

$run = Join-Path ([IO.Path]::GetTempPath()) ('wb-usage-view-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($run)
$script:queryCalls = New-Object System.Collections.ArrayList
$script:callbackCounts = @{ Sync = 0; Settings = 0; Official = 0; Calibrate = 0 }
$script:activeUsageView = $null
$script:replyUsageData = $null
$script:replyOnQuery = $false
$script:correctionSawRendering = $null

try {
    $root = Import-UsageXaml
    $window = New-Object System.Windows.Window
    $window.Title = '用量页回归'; $window.Width = 1020; $window.Height = 740; $window.MinWidth = 820; $window.MinHeight = 620
    $window.Content = $root
    $window.ShowInTaskbar = $false
    $window.Show()
    Set-UsageTheme $window 'Light'
    $window.UpdateLayout()

    $initErrorCountBefore = $Error.Count
    $view = & $script:presentationModule {
        param($Root, $OnQuery, $OnSync, $OnSettings, $OnOpenOfficial, $OnCalibrate)
        Initialize-WbUsagePresentation -Root $Root -OnQuery $OnQuery -OnSync $OnSync -OnSettings $OnSettings -OnOpenOfficial $OnOpenOfficial -OnCalibrate $OnCalibrate
    } $root `
        {
            param($query)
            [void]$script:queryCalls.Add($query)
            if ($script:replyOnQuery) {
                $script:replyOnQuery = $false
                $script:correctionSawRendering = [bool]$script:activeUsageView.Rendering
                Set-WbUsagePresentationData -View $script:activeUsageView -Data $script:replyUsageData -Quota $null -StatusText 'callback reply'
            }
        } `
        { $script:callbackCounts.Sync++ } `
        { $script:callbackCounts.Settings++ } `
        { $script:callbackCounts.Official++ } `
        { $script:callbackCounts.Calibrate++ }
    Assert-Usage ($Error.Count -eq $initErrorCountBefore) ("初始化呈现视图产生错误: $($Error[0].Exception.Message)")
    $script:activeUsageView = $view
    $moduleQuery = & $script:presentationModule.ExportedCommands['Get-WbUsagePresentationQuery']
    Assert-Usage ($moduleQuery.Range -eq 'today' -and $moduleQuery.App -eq 'all') '私有模块 Dispatcher 回调缺省查询未绑定已初始化视图'
    Assert-Usage ($view.Range -eq 'today' -and $view.App -eq 'all' -and $view.Model -eq $null -and $view.Search -eq '' -and $view.Page -eq 1 -and $view.PageSize -eq 20 -and $view.MetricKey -eq 'tokens') '初始查询/展示状态不符合约定'
    Assert-Usage ($script:queryCalls.Count -eq 0) '初始化不应自行触发查询'
    Assert-Usage ($root.FindName('UsageRangeLabel').Text -eq '当天' -and $root.FindName('UsageSyncLabel').Text -eq '立即同步' -and $root.FindName('UsageModelLabel').Text -eq '全部模型') '初始筛选与同步标签不符合 CC Switch 交互约定'
    Assert-Usage ($root.FindName('UsageMetricMore').Visibility -eq [System.Windows.Visibility]::Collapsed) 'Token 明细默认应收起'

    $data = [pscustomobject]@{
        Summary = [pscustomobject]@{ CostUsd = 1.25; RequestCount = 3; TotalTokens = 900; CacheHitRate = 40; UnpricedCount = 0 }
        Series = @(
            [pscustomobject]@{ Label = '09:00'; CostUsd = 1.25; RequestCount = 3; TotalTokens = 900; CacheHitRate = 40 },
            [pscustomobject]@{ Label = '10:00'; CostUsd = 0.5; RequestCount = 1; TotalTokens = 300; CacheHitRate = 50 }
        )
        Models = @([pscustomobject]@{ Model = 'claude-sonnet'; CostUsd = 1.25; RequestCount = 3; TotalTokens = 900; CacheHitRate = 40; InputTokens = 500; OutputTokens = 200; CacheWriteTokens = 100; CacheReadTokens = 100 })
        Rows = @([pscustomobject]@{ Id = 'req-1'; TimestampUtc = '2026-12-13T09:00:00Z'; Model = 'claude-sonnet'; CostUsd = 1.25; InputTokens = 500; OutputTokens = 200; CacheWriteTokens = 100; CacheReadTokens = 100; CacheHitRate = 40; StopReason = 'end_turn' })
        ModelOptions = @('claude-sonnet'); TotalRows = 99; Page = 1; PageSize = 20
    }
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture' -SyncAt ([datetimeoffset]::Now)
    $setDataCommand = $script:presentationModule.ExportedCommands['Set-WbUsagePresentationData']
    [void](& $setDataCommand -Data $data -Quota $null -StatusText 'dispatcher callback without View')
    Assert-Usage ($root.FindName('UsageStatus').Text -eq 'dispatcher callback without View') 'Dispatcher 回调缺省 View 时未更新活动视图'
    Assert-Usage ($script:queryCalls.Count -eq 0) '呈现数据不应重复触发查询'
    Assert-Usage ($root.FindName('UsageCost').Text -eq '$1.25' -and $root.FindName('UsageRequests').Text -eq '3' -and $root.FindName('UsageTokens').Text -eq '900' -and $root.FindName('UsageCacheRate').Text -eq '40.0%') '指标条数值未按 CC Switch 紧凑口径呈现'
    Assert-Usage ($root.FindName('UsageSyncLabel').Text -eq '刚刚同步') '同步按钮未显示相对同步时间'
    Assert-Usage ($root.FindName('UsageQuotaSummary').Text -eq '同步或手工录入后显示') '缺失额度不得显示为 0'
    Assert-Usage ($root.FindName('UsageSubInput').Text -eq '500' -and $root.FindName('UsageSubOutput').Text -eq '200' -and $root.FindName('UsageSubCacheWrite').Text -eq '100' -and $root.FindName('UsageSubCacheRead').Text -eq '100') 'Token 明细二级指标未从汇总/模型行填充'
    Assert-Usage ($root.FindName('UsageTabRowsCount').Text -eq '99' -and $root.FindName('UsageTabModelsCount').Text -eq '1') '页签计数未显示'
    Assert-Usage ($root.FindName('UsageGrid').Items.Count -eq 1) '明细未呈现'
    Assert-Usage ($root.FindName('UsageGridEmpty').Visibility -eq [System.Windows.Visibility]::Collapsed) '有明细时误显示空状态'
    $plot = $root.FindName('UsageChartPlot')
    $hits = @($plot.Children | Where-Object { $_ -is [System.Windows.Controls.Grid] })
    Assert-Usage ($root.FindName('UsageChartTitle').Text -eq 'Token 总量 · 按小时') '趋势图标题缺少指标与粒度'
    Assert-Usage ($hits.Count -eq 2 -and $hits[0].ToolTip -match 'Token 总量: 900') '趋势图未按指标绘制或悬停数值缺失'
    Assert-Usage ($root.FindName('UsageChartAxis').Children.Count -eq 3) '趋势图缺少 Y 轴刻度'
    Assert-Usage ($root.FindName('UsagePager').Visibility -eq [System.Windows.Visibility]::Visible -and $root.FindName('UsagePageText').Text -eq '共 99 条记录' -and $root.FindName('UsagePageTotalPages').Text -eq '5') '翻页栏未按总数/每页条数呈现'
    Assert-Usage ((Find-UsageColumn $root.FindName('UsageGrid') 'CacheWriteText').Visibility -eq [System.Windows.Visibility]::Collapsed -and (Find-UsageColumn $root.FindName('UsageGrid') 'CacheHitRateText').Visibility -eq [System.Windows.Visibility]::Collapsed) '请求日志默认列显隐未对齐 CC Switch（缓存写入/命中率默认收起）'

    # 指标格切换驱动图表指标
    Invoke-UsageDispatcher $window { $root.FindName('UsageKpiCost').IsChecked = $true }
    Assert-Usage ($view.MetricKey -eq 'cost' -and $root.FindName('UsageChartTitle').Text -eq '成本 USD · 按小时') '点击成本指标格未切换趋势图指标'
    $hits = @($root.FindName('UsageChartPlot').Children | Where-Object { $_ -is [System.Windows.Controls.Grid] })
    Assert-Usage ($hits[0].ToolTip -match '成本 USD: \$1.2500' -and $root.FindName('UsageCost').Text -eq '$1.25') '成本指标悬停未显示精确美元值'
    Invoke-UsageDispatcher $window { $root.FindName('UsageKpiCache').IsChecked = $true }
    Assert-Usage ($view.MetricKey -eq 'hitRate' -and $root.FindName('UsageChartTitle').Text -eq '缓存命中率 · 按小时') '点击缓存命中率指标格未切换趋势图指标'
    Invoke-UsageDispatcher $window { $root.FindName('UsageKpiTokens').IsChecked = $true }
    Assert-Usage ($view.MetricKey -eq 'tokens' -and $root.FindName('UsageChartTitle').Text -eq 'Token 总量 · 按小时') '切回 Token 指标失败'

    Invoke-UsageClick $root.FindName('UsageMetricMoreToggle')
    Assert-Usage ($root.FindName('UsageMetricMore').Visibility -eq [System.Windows.Visibility]::Visible -and $root.FindName('UsageMetricMoreToggle').Content -eq '⌃') '展开 Token 明细失败'
    Invoke-UsageClick $root.FindName('UsageMetricMoreToggle')
    Assert-Usage ($root.FindName('UsageMetricMore').Visibility -eq [System.Windows.Visibility]::Collapsed) '收起 Token 明细失败'

    # 显示的列：弹出菜单 + 逐列开关 + 刷新保留 + 恢复默认
    Invoke-UsageClick $root.FindName('UsageColumnsButton')
    $columnOptions = @($root.FindName('UsageColumnOptions').Children)
    Assert-Usage ($root.FindName('UsageColumnPopup').IsOpen -and $columnOptions.Count -eq 8) '列显示菜单没有展开全部列选项'
    $outputOption = Find-UsageColumnOption $root '输出'
    Invoke-UsageDispatcher $window { $outputOption.IsChecked = $false }
    Assert-Usage ((Find-UsageColumn $root.FindName('UsageGrid') 'OutputText').Visibility -eq [System.Windows.Visibility]::Collapsed) '列显示关闭未隐藏对应列'
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture refresh'
    $outputOption = Find-UsageColumnOption $root '输出'
    Assert-Usage (-not $outputOption.IsChecked -and (Find-UsageColumn $root.FindName('UsageGrid') 'OutputText').Visibility -eq [System.Windows.Visibility]::Collapsed) '刷新后未保留列显示选择'
    Invoke-UsageClick $root.FindName('UsageColumnsReset')
    Assert-Usage ((Find-UsageColumn $root.FindName('UsageGrid') 'OutputText').Visibility -eq [System.Windows.Visibility]::Visible) '恢复默认未恢复列显示'
    $root.FindName('UsageColumnPopup').IsOpen = $false

    # 翻页栏：上一页/下一页/页码输入/每页条数
    $script:queryCalls.Clear()
    Invoke-UsageClick $root.FindName('UsagePageNext')
    Assert-Usage ($script:queryCalls.Count -eq 1 -and $script:queryCalls[0].Page -eq 2 -and $root.FindName('UsagePageInput').Text -eq '2') '下一页按钮未发送下一页查询'
    Invoke-UsageClick $root.FindName('UsagePagePrev')
    Assert-Usage ($script:queryCalls.Count -eq 2 -and $script:queryCalls[1].Page -eq 1) '上一页按钮未发送上一页查询'
    $pageInput = $root.FindName('UsagePageInput')
    $pageInput.Text = '3'
    $pageInput.RaiseEvent((New-Object System.Windows.RoutedEventArgs([System.Windows.UIElement]::LostFocusEvent)))
    Assert-Usage ($script:queryCalls.Count -eq 3 -and $script:queryCalls[2].Page -eq 3) '输入页码并失焦未跳转到对应页'
    $pageSize = $root.FindName('UsagePageSize')
    $item50 = @($pageSize.Items | Where-Object { $_.Tag -and [int]$_.Tag -eq 50 })[0]
    Invoke-UsageDispatcher $window { $pageSize.SelectedItem = $item50 }
    Assert-Usage ($script:queryCalls.Count -eq 4 -and $script:queryCalls[3].PageSize -eq 50 -and $script:queryCalls[3].Page -eq 1) '切换每页条数未重置页码并发送查询'
    $item20 = @($pageSize.Items | Where-Object { $_.Tag -and [int]$_.Tag -eq 20 })[0]
    Invoke-UsageDispatcher $window { $pageSize.SelectedItem = $item20 }
    Assert-Usage ($script:queryCalls.Count -eq 5 -and $script:queryCalls[4].PageSize -eq 20) '切回每页 20 条失败'

    # 日期范围弹出菜单
    $script:queryCalls.Clear()
    Set-UsageRangePreset $root 'UsageRange7d'
    Assert-Usage ($script:queryCalls.Count -eq 1 -and $script:queryCalls[0].Range -eq '7d' -and $root.FindName('UsageRangeLabel').Text -eq '近 7 天' -and -not $root.FindName('UsageRangePopup').IsOpen) '日期范围弹出菜单未发送查询或未关闭'

    Invoke-UsageDispatcher $window { $root.FindName('UsageAppClaude').IsChecked = $true }
    Assert-Usage ($script:queryCalls.Count -eq 2 -and $script:queryCalls[1].App -eq 'claude' -and $view.Model -eq $null -and $view.Search -eq '') '应用分段切换未发送正确查询或未清空下游筛选'
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'
    Invoke-UsageClick $root.FindName('UsageModel')
    $modelButtons = @($root.FindName('UsageModelOptions').Children)
    Assert-Usage ($root.FindName('UsageModelPopup').IsOpen -and $modelButtons.Count -eq 2) '模型筛选弹出菜单未显示全部模型与模型项'
    $sonnet = @($modelButtons | Where-Object { [string]$_.Tag -eq 'claude-sonnet' })[0]
    Invoke-UsageClick $sonnet
    Assert-Usage ($script:queryCalls.Count -eq 3 -and $script:queryCalls[2].Model -eq 'claude-sonnet' -and $root.FindName('UsageModelLabel').Text -eq 'claude-sonnet') '模型筛选没有发送正确查询'

    $root.FindName('UsageSearch').Text = 'req-1'
    Assert-Usage ($script:queryCalls.Count -eq 4 -and $script:queryCalls[3].Search -eq 'req-1' -and $script:queryCalls[3].Page -eq 1) '搜索未限制在明细或未重置页码'

    Invoke-UsageDispatcher $window { $root.FindName('UsageTabModels').IsChecked = $true }
    Assert-Usage ($script:queryCalls.Count -eq 5 -and $script:queryCalls[4].Search -eq '' -and $view.TableTab -eq 'models') '模型汇总查询不应携带明细搜索且应切换视图'
    Assert-Usage ($root.FindName('UsageSearch').Visibility -eq [System.Windows.Visibility]::Collapsed -and -not $root.FindName('UsageSearch').IsEnabled) '模型汇总时搜索框应隐藏'
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'
    $grid = $root.FindName('UsageGrid')
    Assert-Usage ($grid.Items.Count -eq 1 -and (Find-UsageColumn $grid 'Model').Header -eq '模型' -and (Find-UsageColumn $grid 'RequestText').Header -like '请求数*') '模型汇总表未切换到模型行或未显示默认排序表头'
    Assert-Usage ($root.FindName('UsagePager').Visibility -eq [System.Windows.Visibility]::Collapsed) '少量模型时不应显示翻页栏'

    # 模型汇总双击下钻回请求明细
    Invoke-UsageDispatcher $window {
        $grid.SelectedItem = $grid.Items[0]
        $args = New-Object System.Windows.Input.MouseButtonEventArgs([System.Windows.Input.Mouse]::PrimaryDevice, [Environment]::TickCount, [System.Windows.Input.MouseButton]::Left)
        $args.RoutedEvent = [System.Windows.Controls.Control]::MouseDoubleClickEvent
        $grid.RaiseEvent($args)
    }
    Assert-Usage ($view.TableTab -eq 'rows' -and $view.Model -eq 'claude-sonnet' -and $view.Search -eq '' -and $script:queryCalls.Count -eq 6 -and $script:queryCalls[5].Model -eq 'claude-sonnet') '模型双击下钻应切回明细并发送模型筛选查询'
    Assert-Usage ($root.FindName('UsageTabRows').IsChecked -and $root.FindName('UsageSearch').Visibility -eq [System.Windows.Visibility]::Visible) '下钻后明细标签和搜索未恢复'

    # 模型汇总排序
    $sortData = [pscustomobject]@{
        Summary = [pscustomobject]@{ CostUsd = 3; RequestCount = 6; TotalTokens = 1200; CacheHitRate = 50; UnpricedCount = 0 }
        Series = @([pscustomobject]@{ Label = '09:00'; CostUsd = 3; RequestCount = 6; TotalTokens = 1200; CacheHitRate = 50 })
        Models = @(
            [pscustomobject]@{ Model = 'a-model'; CostUsd = 0.5; RequestCount = 1; TotalTokens = 200; CacheHitRate = 20; InputTokens = 100; OutputTokens = 50; CacheWriteTokens = 20; CacheReadTokens = 30 },
            [pscustomobject]@{ Model = 'b-model'; CostUsd = 2.5; RequestCount = 5; TotalTokens = 1000; CacheHitRate = 60; InputTokens = 500; OutputTokens = 300; CacheWriteTokens = 100; CacheReadTokens = 100 }
        )
        Rows = @(); ModelOptions = @('a-model', 'b-model'); TotalRows = 0; Page = 1; PageSize = 20
    }
    $view.Model = $null
    Invoke-UsageDispatcher $window { $root.FindName('UsageTabModels').IsChecked = $true }
    Set-WbUsagePresentationData -View $view -Data $sortData -Quota $null -StatusText 'sort fixture'
    $grid = $root.FindName('UsageGrid')
    Assert-Usage ($grid.Items.Count -eq 2 -and $grid.Items[0].Model -eq 'b-model') '模型汇总默认未按请求数从多到少排序'
    $modelColumn = Find-UsageColumn $grid 'Model'
    Invoke-UsageSort $grid $modelColumn
    Assert-Usage ($view.SortKey -eq 'Model' -and $view.SortDir -eq 'Asc' -and $grid.Items[0].Model -eq 'a-model' -and ((Find-UsageColumn $grid 'Model').Header -like '模型 ↑')) '模型表头首次排序未按名称升序'
    Invoke-UsageSort $grid (Find-UsageColumn $grid 'Model')
    Assert-Usage ($view.SortDir -eq 'Desc' -and $grid.Items[0].Model -eq 'b-model') '模型表头再次点击未反向排序'

    # 请求明细单击打开详情抽屉
    Invoke-UsageDispatcher $window { $root.FindName('UsageTabRows').IsChecked = $true }
    $view.Model = $null; $view.Search = ''
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'
    Assert-UsageColumnStyles $root.FindName('UsageGrid') $true
    Assert-Usage ([string]$root.FindName('UsageDrill').ToolTip -eq [string]$root.FindName('UsageDrill').Text) 'UsageDrill 缺少 ToolTip 绑定'
    $capsule = $root.FindName('UsageSync').Parent.Parent
    $headerGrid = $capsule.Parent
    Assert-Usage ($headerGrid.ActualHeight -ge 34 -and $capsule.ActualHeight -ge 30 -and $headerGrid.ActualHeight -ge $capsule.ActualHeight) ("页头胶囊高度被裁切: header=$($headerGrid.ActualHeight) capsule=$($capsule.ActualHeight)")
    $bodyScroll = $root.FindName('UsageBody')
    $vScroll = $bodyScroll.Template.FindName('PART_VerticalScrollBar', $bodyScroll)
    Assert-Usage ($null -ne $bodyScroll.Template -and $null -ne $vScroll -and $vScroll.Width -eq 8) 'UsageBody 未应用细滚动条模板'
    Invoke-UsageDispatcher $window { $root.FindName('UsageGrid').SelectedIndex = 0 }
    Assert-Usage ($root.FindName('UsageDetailOverlay').Visibility -eq [System.Windows.Visibility]::Visible) '单击请求明细未打开详情抽屉'
    Assert-Usage ($root.FindName('UsageDetailTitle').Text -eq '请求详情' -and $root.FindName('UsageDetailFields').Children.Count -ge 4) '请求详情抽屉分组不完整'
    $detailPairs = Get-UsageDetailPairs $root.FindName('UsageDetailFields')
    Assert-Usage ($detailPairs['新增输入'] -eq '500' -and $detailPairs['输出'] -eq '200' -and $detailPairs['缓存写入'] -eq '100' -and $detailPairs['缓存命中'] -eq '100') ("请求详情抽屉 Token 数值丢失: $($detailPairs | ConvertTo-Json -Compress)")
    Invoke-UsageClick $root.FindName('UsageDetailClose')
    Assert-Usage ($root.FindName('UsageDetailOverlay').Visibility -eq [System.Windows.Visibility]::Collapsed) '详情抽屉关闭失败'
    Assert-Usage ($null -eq $root.FindName('UsageGrid').SelectedItem) '关闭详情抽屉后未清空选中行（会导致再次点击同一行打不开）'
    Invoke-UsageDispatcher $window { $root.FindName('UsageGrid').SelectedIndex = 0 }
    Assert-Usage ($root.FindName('UsageDetailOverlay').Visibility -eq [System.Windows.Visibility]::Visible) '再次点击同一行未能重新打开详情抽屉'
    Invoke-UsageClick $root.FindName('UsageDetailClose')

    # 搜索框清空按钮与数值列右对齐/精确悬停
    $searchBox = $root.FindName('UsageSearch')
    $searchBox.Text = 'req-1'
    $window.UpdateLayout()
    $clearBtn = $searchBox.Template.FindName('PART_ClearButton', $searchBox)
    Assert-Usage ($null -ne $clearBtn -and $clearBtn.Visibility -eq [System.Windows.Visibility]::Visible) '搜索框有文字时未显示清空按钮'
    Invoke-UsageClick $clearBtn
    Assert-Usage ($searchBox.Text -eq '' -and $view.Search -eq '') '点击搜索清空按钮未清空搜索词'
    $costCol = Find-UsageColumn $root.FindName('UsageGrid') 'CostText'
    $alignSetter = @($costCol.ElementStyle.Setters | Where-Object { $_.Property -eq [System.Windows.Controls.TextBlock]::TextAlignmentProperty })[0]
    Assert-Usage ($alignSetter -and $alignSetter.Value -eq [System.Windows.TextAlignment]::Right) '数值列未右对齐'
    Assert-Usage ($root.FindName('UsageQuotaCard').Visibility -eq [System.Windows.Visibility]::Collapsed) 'Claude Code 专属视图不应显示 TRAE 套餐额度条'

    # 20 行长列表：单层页面滚动、无内层竖向滚动条、鼠标滚轮透传、回到顶部与翻页复位
    $manyRows = @(1..20 | ForEach-Object {
        [pscustomobject]@{
            Id = "req-scroll-$_"; TimestampUtc = '2026-12-13T09:00:00Z'; Model = 'claude-sonnet'
            CostUsd = 0.25 * $_; InputTokens = 1200 * $_; OutputTokens = 300 * $_; CacheWriteTokens = 100; CacheReadTokens = 15000 * $_; CacheHitRate = 80; StopReason = 'end_turn'
        }
    })
    $manyData = [pscustomobject]@{
        Summary = $data.Summary; Series = $data.Series; Models = $data.Models; Rows = $manyRows
        ModelOptions = @('claude-sonnet'); TotalRows = 80; Page = 1; PageSize = 20
    }
    Set-WbUsagePresentationData -View $view -Data $manyData -Quota $null -StatusText 'scroll fixture'
    $window.UpdateLayout(); Drain-UsageDispatcher $window
    $usageGrid = $root.FindName('UsageGrid')
    $dgScroll = $usageGrid.Template.FindName('DG_ScrollViewer', $usageGrid)
    Assert-Usage ($usageGrid.VerticalScrollBarVisibility -eq [System.Windows.Controls.ScrollBarVisibility]::Disabled) 'UsageGrid 不应启用内层竖向滚动条'
    Assert-Usage ($null -ne $dgScroll -and $dgScroll.ScrollableHeight -eq 0) ("UsageGrid 仍存在内层竖向嵌套滚动: ScrollableHeight=$($dgScroll.ScrollableHeight)")
    Assert-Usage ($bodyScroll.ScrollableHeight -gt 220) ("20 行列表下外层页面滚动未生效: ScrollableHeight=$($bodyScroll.ScrollableHeight)")
    Assert-Usage ($usageGrid.Items[0].InputFull -eq '1,200' -and $usageGrid.Items[0].CacheReadFull -eq '15,000') '数值列未准备精确悬停数值'

    $bodyScroll.ScrollToTop(); $window.UpdateLayout()
    $wheelDown = New-Object System.Windows.Input.MouseWheelEventArgs([System.Windows.Input.Mouse]::PrimaryDevice, [Environment]::TickCount, -120)
    $wheelDown.RoutedEvent = [System.Windows.UIElement]::PreviewMouseWheelEvent
    $usageGrid.RaiseEvent($wheelDown)
    $window.UpdateLayout()
    Assert-Usage ($bodyScroll.VerticalOffset -gt 0) '鼠标悬停在表格上滚动滚轮未能驱动页面向下滚动'

    $offsetBeforeComboWheel = $bodyScroll.VerticalOffset
    $sizeBeforeComboWheel = $view.PageSize
    $comboWheel = New-Object System.Windows.Input.MouseWheelEventArgs([System.Windows.Input.Mouse]::PrimaryDevice, [Environment]::TickCount, -120)
    $comboWheel.RoutedEvent = [System.Windows.UIElement]::PreviewMouseWheelEvent
    $root.FindName('UsagePageSize').RaiseEvent($comboWheel)
    $window.UpdateLayout()
    Assert-Usage ($bodyScroll.VerticalOffset -gt $offsetBeforeComboWheel -and $view.PageSize -eq $sizeBeforeComboWheel) '收起的每页条数下拉框吞掉了滚轮或误改条数'

    $bodyScroll.ScrollToBottom(); $window.UpdateLayout()
    $scrollTopBtn = $root.FindName('UsageScrollTop')
    Assert-Usage ($scrollTopBtn.Visibility -eq [System.Windows.Visibility]::Visible) '滚动较深时未显示回到顶部按钮'
    $offsetAtBottom = $bodyScroll.VerticalOffset
    Invoke-UsageClick $root.FindName('UsagePageNext')
    $window.UpdateLayout()
    Assert-Usage ($bodyScroll.VerticalOffset -lt $offsetAtBottom) '翻页时未将滚动位置复位到明细卡片顶部'
    $bodyScroll.ScrollToBottom(); $window.UpdateLayout()
    Invoke-UsageClick $scrollTopBtn
    $window.UpdateLayout()
    Assert-Usage ($bodyScroll.VerticalOffset -eq 0 -and $scrollTopBtn.Visibility -eq [System.Windows.Visibility]::Collapsed) '点击回到顶部未返回顶端或未隐藏按钮'
    $view.Page = 1
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'

    # 切换应用清空下游模型筛选
    $view.Model = 'claude-sonnet'
    Invoke-UsageDispatcher $window { $root.FindName('UsageAppAll').IsChecked = $true }
    Assert-Usage ($view.App -eq 'all' -and $view.Model -eq $null -and $script:queryCalls[-1].App -eq 'all') '切换应用时未清空模型筛选'

    # 应用返回不兼容模型选项时异步清除选择并重查
    Invoke-UsageDispatcher $window { $root.FindName('UsageAppClaude').IsChecked = $true }
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'
    $view.Model = 'claude-sonnet'
    $incompatible = $data.PSObject.Copy(); $incompatible.ModelOptions = @('other-model')
    $script:replyUsageData = $incompatible; $script:replyOnQuery = $true
    $beforeCorrectionQueryCount = $script:queryCalls.Count
    Set-WbUsagePresentationData -View $view -Data $incompatible -Quota $null -StatusText 'fixture'
    Assert-Usage ($view.Model -eq $null -and $script:queryCalls.Count -eq $beforeCorrectionQueryCount) '呈现期间不得同步重入查询'
    Drain-UsageDispatcher $window
    Assert-Usage ($script:queryCalls.Count -eq ($beforeCorrectionQueryCount + 1) -and $script:queryCalls[$beforeCorrectionQueryCount].Model -eq $null -and $script:queryCalls[$beforeCorrectionQueryCount].App -eq 'claude') '应用返回不兼容模型选项时应异步清除选择并重查'
    Assert-Usage ($script:correctionSawRendering -eq $false -and -not $script:replyOnQuery) '查询回调应在渲染完成后运行且允许安全刷新'

    # 同步中标签
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'loading' -Busy -SyncAt ([datetimeoffset]::Now)
    Assert-Usage ($root.FindName('UsageSyncLabel').Text -eq '同步中…') 'Busy 时同步按钮未显示同步中'
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture' -SyncAt ([datetimeoffset]::Now)
    Assert-Usage ($root.FindName('UsageSyncLabel').Text -eq '刚刚同步') '同步完成后按钮未恢复相对时间'

    # 深色主题下的动态资源
    Invoke-UsageDispatcher $window { $root.FindName('UsageGrid').SelectedIndex = 0 }
    $light = $root.Resources['Theme.Light']
    $dark = $root.Resources['Theme.Dark']
    Assert-Usage ($null -ne $light -and $null -ne $dark) '控件主题字典未加载'
    foreach ($key in $dark.Keys) { $window.Resources[$key] = $dark[$key] }
    $window.UpdateLayout()
    Invoke-UsageDispatcher $window { }
    $heading = $root.FindName('UsageDetailFields').Children[0].Children[0]
    $chartLabel = $root.FindName('UsageChartLabels').Children[0]
    $menuCheck = @($root.FindName('UsageColumnOptions').Children | Select-Object -First 1)[0]
    Assert-Usage ($heading.Foreground.Color -eq $dark['Brush.Text'].Color -and $chartLabel.Foreground.Color -eq $dark['Brush.TextMuted'].Color -and $menuCheck.Foreground.Color -eq $dark['Brush.Text'].Color) '生成的抽屉/图表/列菜单控件未响应动态主题资源'
    Invoke-UsageClick $root.FindName('UsageDetailClose')

    # 截图：双主题、双尺寸
    foreach ($key in $light.Keys) { $window.Resources[$key] = $light[$key] }
    $window.Width = 1020; $window.Height = 740; $window.UpdateLayout()
    Save-UsageShot $window (Join-Path $run 'usage-light-1020.png')
    foreach ($key in $dark.Keys) { $window.Resources[$key] = $dark[$key] }
    $window.Width = 1320; $window.Height = 820; $window.UpdateLayout()
    Save-UsageShot $window (Join-Path $run 'usage-dark-1320.png')
    $window.Width = 900; $window.Height = 680; $window.UpdateLayout()
    Save-UsageShot $window (Join-Path $run 'usage-small-900.png')
    foreach ($shot in @('usage-light-1020.png', 'usage-dark-1320.png', 'usage-small-900.png')) {
        $path = Join-Path $run $shot
        Assert-Usage ((Get-Item -LiteralPath $path).Length -gt 5000) ('截图无内容或太小：' + $shot)
    }
    foreach ($key in $light.Keys) { $window.Resources[$key] = $light[$key] }
    $window.Width = 1020; $window.Height = 740; $window.UpdateLayout()

    Invoke-UsageClick $root.FindName('UsageSync')
    Invoke-UsageClick $root.FindName('UsageSettings')
    Invoke-UsageClick $root.FindName('UsageOfficial')
    Invoke-UsageClick $root.FindName('UsageCalibrate')
    Assert-Usage ($script:callbackCounts.Sync -eq 1 -and $script:callbackCounts.Settings -eq 1 -and $script:callbackCounts.Official -eq 1 -and $script:callbackCounts.Calibrate -eq 1) '外部操作回调没有各调用一次'

    # 空/未知数据与 TRAE
    $empty = [pscustomobject]@{ Summary = [pscustomobject]@{ CostUsd = $null; RequestCount = $null; TotalTokens = $null; CacheHitRate = $null; UnpricedCount = 0 }; Series = @(); Models = @(); Rows = @(); ModelOptions = @(); TotalRows = 0; Page = 1; PageSize = 20 }
    $quota = [pscustomobject]@{ CapturedUtc = '2026-12-13T00:00:00Z'; Unit = 'credits'; Total = 100; Used = 30; PeriodStart = '2026-12-01'; PeriodEnd = '2026-12-31'; ResetText = '月底重置'; Source = '手工记录' }
    $view.App = 'all'; $view.Model = $null; $view.TableTab = 'rows'; $view.Search = ''
    Set-WbUsagePresentationData -View $view -Data $empty -Quota $quota -StatusText '空数据'
    Assert-Usage ($root.FindName('UsageCost').Text -eq '—' -and $root.FindName('UsageRequests').Text -eq '—' -and $root.FindName('UsageTokens').Text -eq '—') '缺失汇总字段被错误显示为 0'
    Assert-Usage ($root.FindName('UsageChartEmpty').Visibility -eq [System.Windows.Visibility]::Visible -and $root.FindName('UsageChartPlot').Children.Count -eq 0) '空序列未显示无数据状态'
    Assert-Usage ($root.FindName('UsageQuotaSummary').Text -match '30 / 100' -and $root.FindName('UsageQuotaSource').Text -match '手工记录') '额度应显示手工录入来源'
    $quota.Source = 'official_import'
    Set-WbUsagePresentationData -View $view -Data $empty -Quota $quota -StatusText '空数据'
    Assert-Usage ($root.FindName('UsageQuotaSource').Text -match '^官方导入') '官方导入来源没有映射成人类可读标签'

    $knownEmpty = [pscustomobject]@{ Summary = [pscustomobject]@{ CostUsd = 0; RequestCount = 0; TotalTokens = 0; CacheHitRate = $null; UnpricedCount = 0 }; Series = @(); Models = @(); Rows = @(); ModelOptions = @(); TotalRows = 0; Page = 1; PageSize = 20 }
    Set-WbUsagePresentationData -View $view -Data $knownEmpty -Quota $quota -StatusText '零用量'
    Assert-Usage ($root.FindName('UsageEmpty').Visibility -eq [System.Windows.Visibility]::Visible -and $root.FindName('UsageOverviewCard').Visibility -eq [System.Windows.Visibility]::Collapsed -and $root.FindName('UsageDetailCard').Visibility -eq [System.Windows.Visibility]::Collapsed) '已知零用量时应显示 CC Switch 式空状态'
    Assert-Usage ($root.FindName('UsageEmptyTitle').Text -eq '当前范围没有用量数据' -and [string]$root.FindName('UsageEmptySecondary').Content -eq '打开用量设置') 'Claude 空状态文案或次级操作不符'

    $view.App = 'trae'
    Set-WbUsagePresentationData -View $view -Data $data -Quota $quota -StatusText 'TRAE'
    Assert-Usage ($root.FindName('UsageEmpty').Visibility -eq [System.Windows.Visibility]::Visible -and $root.FindName('UsageEmptyTitle').Text -eq '连接 TRAE 企业版' -and $root.FindName('UsageEmptySync').Content -eq '连接 TRAE 账号' -and $root.FindName('UsageSyncLabel').Text -eq '连接 TRAE') 'TRAE 未同步时应显示空状态'
    Assert-Usage ($root.FindName('UsageCost').Text -eq '—' -and $root.FindName('UsageRequests').Text -eq '—' -and $root.FindName('UsageTokens').Text -eq '—' -and $root.FindName('UsageCacheRate').Text -eq '—') 'TRAE 未知 KPI 不应显示 Claude 数据或假 0'
    Assert-Usage ($root.FindName('UsageDrill').Text -match '连接 TRAE 获取用量明细') 'TRAE 显示说明没有区分应用'
    $traeRow = [pscustomobject]@{ TimestampUtc = '2026-12-10T10:00:00Z'; Model = 'model-test'; RequestCount = 4; CacheReadTokens = 70; CacheWriteTokens = $null; InputTokens = 90; OutputTokens = 10; TotalTokens = 201; OfficialTokens = 100; BillableTokens = 100.5; Records = 1 }
    $traeData = @{
        IsTrae = $true; ExportedUtc = '2026-12-10T10:01:00Z'; Summary = $traeRow
        Series = @(@{ Label = '2026-12-10'; TotalTokens = 201; BillableTokens = 100.5; RequestCount = 4; Records = 1; CacheReadTokens = 70; CacheHitRate = $null })
        Models = @($traeRow); Rows = @($traeRow); ModelOptions = @('model-test'); TotalRows = 1; Page = 1; PageSize = 20
        CueTokens = 10; Periods = @([pscustomobject]@{ '周期' = 'fixture'; '超额会话金额消耗' = '0' })
    }
    $view.Range = 'today'
    Set-WbUsagePresentationData -View $view -Data $traeData -Quota $quota -StatusText 'TRAE'
    Assert-Usage ($root.FindName('UsageEmpty').Visibility -eq [System.Windows.Visibility]::Collapsed -and $root.FindName('UsageOverviewCard').Visibility -eq [System.Windows.Visibility]::Visible) 'TRAE 已知数据时不应显示空状态'
    Assert-Usage ($root.FindName('UsageChartTitle').Text -eq '实际 Token · 按天') ("TRAE today 范围趋势图标题应为按天，实际: $($root.FindName('UsageChartTitle').Text)")
    Assert-UsageColumnStyles $root.FindName('UsageGrid') $true
    $rendered = $root.FindName('UsageGrid').Items[0]
    Assert-Usage ($root.FindName('UsageCost').Text -eq '1' -and $root.FindName('UsageRequests').Text -eq '4' -and $root.FindName('UsageCacheRate').Text -eq '70' -and $root.FindName('UsageTokens').Text -eq '201' -and $root.FindName('UsageTraeBillable').Text -like '*100.5') 'TRAE 汇总重复计算缓存或混淆记录与调用'
    Assert-Usage ($rendered.TimeLocal -eq '2026-12-10 18:00:00' -and $rendered.TotalTokensText -eq '201' -and $rendered.CacheWriteText -eq '—' -and $rendered.BillableTokensText -eq '100.5' -and $rendered.Sort_TotalTokens -eq 201) 'TRAE 北京时间或明细字段错误'
    Invoke-UsageDispatcher $window { $root.FindName('UsageGrid').SelectedIndex = 0 }
    $traeDetailPairs = Get-UsageDetailPairs $root.FindName('UsageDetailFields')
    Assert-Usage ($traeDetailPairs['输入'] -eq '90' -and $traeDetailPairs['输出'] -eq '10' -and $traeDetailPairs['实际 Token'] -eq '201' -and $traeDetailPairs['计费 Token（实际 ÷ 2）'] -eq '100.5' -and $traeDetailPairs['官网 Token 消耗'] -eq '100') 'TRAE 详情抽屉 Token 数值丢失'
    Invoke-UsageClick $root.FindName('UsageDetailClose')
    Invoke-UsageClick $root.FindName('UsageBilling')
    Assert-Usage ($root.FindName('UsageDetailOverlay').Visibility -eq [System.Windows.Visibility]::Visible -and $root.FindName('UsageDetailFields').Children.Count -ge 1) '账期和 CUE 详情不可见'
    Invoke-UsageClick $root.FindName('UsageDetailClose')
    $view.App = 'all'
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'

    Assert-Usage ($root.FindName('UsageTraeBillable').Visibility -eq 'Collapsed' -and $root.FindName('UsageTokensLabel').Text -eq 'Token 总量') '返回概览后仍显示 TRAE 计费估算'
    # 极端场景回归：大额成本 Y 轴、全 0 刻度去重、跨年时间戳
    $view.Range = 'today'
    Invoke-UsageDispatcher $window { $root.FindName('UsageKpiCost').IsChecked = $true }
    $extremeData = [pscustomobject]@{
        Summary = [pscustomobject]@{ CostUsd = 12345.67; RequestCount = 1; TotalTokens = 100; CacheHitRate = 50; UnpricedCount = 0 }
        Series = @(
            [pscustomobject]@{ Label = '00:00'; CostUsd = 0; RequestCount = 0; TotalTokens = 0; CacheHitRate = 0 },
            [pscustomobject]@{ Label = '14:00'; CostUsd = 12345.67; RequestCount = 1; TotalTokens = 100; CacheHitRate = 50 }
        )
        Models = @([pscustomobject]@{ Model = 'claude-opus-4-6-20260401-thinking-extended-context-enterprise-preview-v2'; CostUsd = 12345.67; RequestCount = 1; TotalTokens = 100; CacheHitRate = 50; InputTokens = 50; OutputTokens = 25; CacheWriteTokens = 10; CacheReadTokens = 15 })
        Rows = @([pscustomobject]@{ Id = 'req-crossyear'; TimestampUtc = '2025-12-31T15:59:59Z'; Model = 'claude-opus-4-6-20260401-thinking-extended-context-enterprise-preview-v2'; CostUsd = 12345.67; InputTokens = 50; OutputTokens = 25; CacheWriteTokens = 10; CacheReadTokens = 15; CacheHitRate = 50; StopReason = 'end_turn' })
        ModelOptions = @('claude-opus-4-6-20260401-thinking-extended-context-enterprise-preview-v2'); TotalRows = 1; Page = 1; PageSize = 20
    }
    Set-WbUsagePresentationData -View $view -Data $extremeData -Quota $null -StatusText 'extreme'
    $window.UpdateLayout()
    $costTicks = @($root.FindName('UsageChartAxis').Children)
    Assert-Usage ($costTicks.Count -eq 3 -and $costTicks[-1].Text -eq '$1.23万' -and $costTicks[-1].ActualWidth -le 52) ("大额成本 Y 轴刻度异常: count=$($costTicks.Count) top=$($costTicks[-1].Text) width=$($costTicks[-1].ActualWidth)")
    $crossYearRow = $root.FindName('UsageGrid').Items[0]
    Assert-Usage ($crossYearRow.TimeText -match '^2025-12-31 \d{2}:\d{2}$' -and $crossYearRow.TimeFull -match '^2025-12-31 \d{2}:\d{2}:\d{2}$') ("跨年时间戳丢失年份: text=$($crossYearRow.TimeText) full=$($crossYearRow.TimeFull)")

    Invoke-UsageDispatcher $window { $root.FindName('UsageKpiTokens').IsChecked = $true }
    $zeroSeries = @(0..23 | ForEach-Object { [pscustomobject]@{ Label = ('{0:00}:00' -f $_); CostUsd = 0; RequestCount = 0; TotalTokens = 0; CacheHitRate = 0 } })
    $allZeroData = [pscustomobject]@{
        Summary = [pscustomobject]@{ CostUsd = 0; RequestCount = 1; TotalTokens = 0; CacheHitRate = 0; UnpricedCount = 0 }
        Series = $zeroSeries; Models = @(); Rows = @([pscustomobject]@{ Id = 'req-zero'; TimestampUtc = '2026-12-15T01:00:00Z'; Model = 'gpt-5.4'; CostUsd = 0; InputTokens = 0; OutputTokens = 0; CacheWriteTokens = 0; CacheReadTokens = 0; CacheHitRate = 0; StopReason = 'end_turn' })
        ModelOptions = @('gpt-5.4'); TotalRows = 1; Page = 1; PageSize = 20
    }
    Set-WbUsagePresentationData -View $view -Data $allZeroData -Quota $null -StatusText 'allzero'
    $window.UpdateLayout()
    $zeroTicks = @($root.FindName('UsageChartAxis').Children)
    Assert-Usage ($zeroTicks.Count -eq 1 -and $zeroTicks[0].Text -eq '0') ("全 0 趋势 Y 轴出现多余刻度: count=$($zeroTicks.Count) texts=$(($zeroTicks | ForEach-Object { $_.Text }) -join ',')")
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'

    # 热力图交互
    $view.Model = $null; $view.Search = ''
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'
    Set-UsageRangePreset $root 'UsageRangeHeatmap'
    Assert-Usage ($script:queryCalls[-1].Range -eq 'heatmap') '近 53 周没有请求日汇总'
    $heatmapData = $data.PSObject.Copy()
    $heatmapData | Add-Member NoteProperty Range 'heatmap'
    $heatmapData.Series = @(
        @{ Label = '2026-12-07'; CostUsd = 1.25; RequestCount = 2; TotalTokens = 900; CacheHitRate = 40 },
        @{ Label = '2026-12-08'; CostUsd = $null; RequestCount = 1; TotalTokens = 500; CacheHitRate = $null }
    )
    Set-WbUsagePresentationData -View $view -Data $heatmapData -Quota $null
    $days = $root.FindName('UsageHeatmapDays')
    $firstDay = $days.Children[0]; $secondDay = $days.Children[1]
    $window.UpdateLayout()
    Assert-Usage ($firstDay.ActualWidth -gt 0 -and $days.Children[2].Visibility -eq 'Collapsed') '热力图日期未排入网格或未来日期可见'
    Assert-Usage ($firstDay.Tag.DayOfWeek -eq 'Monday' -and $firstDay.ToolTip -match '900 Token') '周一位置或悬停真实用量有误'
    Assert-Usage ($firstDay.Template.FindName('Intensity', $firstDay).Opacity -gt 0) '用量颜色没有显示在格子模板中'
    Invoke-UsageDispatcher $window { $root.FindName('UsageKpiCost').IsChecked = $true }
    $orange = $window.Resources['Brush.Orange'].Color
    Assert-Usage ($secondDay.Background.Color -eq $orange) '成本未知的格子必须与零用量区分'
    $view.Page = 2
    Invoke-UsageClick $secondDay
    Assert-Usage ($script:queryCalls[-1].SelectionStart -eq $secondDay.Tag -and $script:queryCalls[-1].Page -eq 1) '点击日期没有联动查询并重置页码'
    & $script:presentationModule { param($View, $Date) Set-WbUsageHeatmapSelection -View $View -Date $Date -Extend } $view $firstDay.Tag
    $selection = Get-WbUsagePresentationQuery -View $view
    Assert-Usage ($selection.SelectionStart -eq $firstDay.Tag -and $selection.SelectionEnd -eq $secondDay.Tag) '反向 Shift 连选没有以首次点击为锚点'
    Assert-Usage ($firstDay.BorderThickness.Left -gt 0 -and $secondDay.BorderThickness.Left -gt 0) '选区格子未高亮'
    Invoke-UsageClick $root.FindName('UsageHeatmapClear')
    Assert-Usage ($null -eq $script:queryCalls[-1].SelectionStart -and $firstDay.BorderThickness.Left -eq 0) '清除选区未恢复范围或高亮'
    Invoke-UsageDispatcher $window { $root.FindName('UsageKpiTokens').IsChecked = $true }
    $view.App = 'trae'
    Set-WbUsagePresentationData -View $view -Data $empty -Quota $quota
    Assert-Usage ($root.FindName('UsageHeatmap').Visibility -eq [System.Windows.Visibility]::Collapsed -and $root.FindName('UsageChartEmpty').Text -match '暂无逐日') 'TRAE 周历没有正确显示无逐日数据'
    $window.Close()
    'Usage WPF checks passed: CC Switch-like header, metric strip/trend chart, range/model/column popovers, pagination, sorting, detail sheet, empty state, TRAE, heatmap, callbacks, theme and size screenshots.'
    "Evidence: $run"
} finally {
    if ($window -and $window.IsVisible) { $window.Close() }
}
