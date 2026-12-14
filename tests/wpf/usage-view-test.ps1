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
    param([object]$View = $script:activeUsageView, [object]$Data, [object]$Quota, [string]$StatusText = '', [switch]$Busy)
    $command = $script:presentationModule.ExportedCommands['Set-WbUsagePresentationData']
    $arguments = @{ View = $View; Data = $Data; Quota = $Quota; StatusText = $StatusText }
    if ($Busy) { $arguments.Busy = $true }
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
    $script:activeUsageView = $view
    $moduleQuery = & $script:presentationModule.ExportedCommands['Get-WbUsagePresentationQuery']
    Assert-Usage ($moduleQuery.Range -eq 'today' -and $moduleQuery.App -eq 'all') '私有模块 Dispatcher 回调缺省查询未绑定已初始化视图'
    Assert-Usage ($view.Range -eq 'today' -and $view.App -eq 'all' -and $view.Model -eq $null -and $view.Search -eq '' -and $view.Page -eq 1) '初始查询状态不符合约定'
    Assert-Usage ($script:queryCalls.Count -eq 0) '初始化不应自行触发查询'

    $data = [pscustomobject]@{
        Summary = [pscustomobject]@{ CostUsd = 1.25; RequestCount = 3; TotalTokens = 900; CacheHitRate = 40; UnpricedCount = 0 }
        Series = @([pscustomobject]@{ Label = '09:00'; CostUsd = 1.25; RequestCount = 3; TotalTokens = 900; CacheHitRate = 40 })
        Models = @([pscustomobject]@{ Model = 'claude-sonnet'; CostUsd = 1.25; RequestCount = 3; TotalTokens = 900; CacheHitRate = 40; InputTokens = 500; OutputTokens = 200; CacheWriteTokens = 100; CacheReadTokens = 100 })
        Rows = @([pscustomobject]@{ Id = 'req-1'; TimestampUtc = '2026-12-13 09:00'; Model = 'claude-sonnet'; CostUsd = 1.25; InputTokens = 500; OutputTokens = 200; CacheWriteTokens = 100; CacheReadTokens = 100; CacheHitRate = 40; StopReason = 'end_turn' })
        ModelOptions = @('claude-sonnet'); TotalRows = 99; Page = 1; PageSize = 50
    }
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'
    $setDataCommand = $script:presentationModule.ExportedCommands['Set-WbUsagePresentationData']
    [void](& $setDataCommand -Data $data -Quota $null -StatusText 'dispatcher callback without View')
    Assert-Usage ($root.FindName('UsageStatus').Text -eq 'dispatcher callback without View') 'Dispatcher 回调缺省 View 时未更新活动视图'
    Assert-Usage ($script:queryCalls.Count -eq 0) '呈现数据不应重复触发查询'
    Assert-Usage ($root.FindName('UsageCost').Text -eq '$1.2500') '成本 KPI 未呈现'
    Assert-Usage ($root.FindName('UsageRequests').Text -eq '3') '请求 KPI 未呈现'
    Assert-Usage ($root.FindName('UsageQuotaSummary').Text -eq '同步或手工录入后显示') '缺失额度不得显示为 0'
    Assert-Usage ($root.FindName('UsageGrid').Items.Count -eq 1) '明细未呈现'
    Assert-Usage ($root.FindName('UsageGridEmpty').Visibility -eq [System.Windows.Visibility]::Collapsed) ('有明细时误显示空状态 visibility=' + $root.FindName('UsageGridEmpty').Visibility + ' gridItems=' + $root.FindName('UsageGrid').Items.Count)
    Assert-Usage ($root.FindName('UsageChart').Children.Count -eq 1) '趋势柱未呈现'
    Assert-Usage ($root.FindName('UsageChart').Children[0].ToolTip -match 'Token: 900') '趋势悬停内容缺少可读数值'
    $root.FindName('UsageChart').UpdateLayout()
    $chartBar = $root.FindName('UsageChart').Children[0].Children[0].Children[0]
    Assert-Usage ($chartBar.ActualHeight -gt 0) '趋势柱视觉元素没有有效尺寸'
    Invoke-UsageClick $root.FindName('UsageColumnsButton')
    $columnMenu = $root.FindName('UsageColumnMenu')
    $columnOptions = @($root.FindName('UsageColumnOptions').Children)
    $window.UpdateLayout()
    Assert-Usage ($columnMenu.Visibility -eq [System.Windows.Visibility]::Visible -and $columnMenu.ActualHeight -gt 150) '1020 窗口下列显示菜单没有展开完整高度'
    $menuParent = [System.Windows.FrameworkElement]$columnMenu.Parent
    $menuBounds = $columnMenu.TransformToAncestor($menuParent).TransformBounds((New-Object System.Windows.Rect(0,0,$columnMenu.ActualWidth,$columnMenu.ActualHeight)))
    Assert-Usage ($menuBounds.Top -ge 0 -and $menuBounds.Bottom -le $menuParent.ActualHeight -and $menuBounds.Left -ge 0 -and $menuBounds.Right -le $menuParent.ActualWidth) '列显示菜单仍被表格卡片裁切'
    Assert-Usage ($columnOptions.Count -eq 8 -and -not ($columnOptions | Where-Object { -not $_.IsVisible -or -not $_.IsHitTestVisible })) '1020 窗口下存在无法触达的列选项'
    foreach ($option in $columnOptions) {
        $optionBounds = $option.TransformToAncestor($columnMenu).TransformBounds((New-Object System.Windows.Rect(0,0,$option.ActualWidth,$option.ActualHeight)))
        Assert-Usage ($optionBounds.Top -ge 0 -and $optionBounds.Bottom -le $columnMenu.ActualHeight -and $optionBounds.Left -ge 0 -and $optionBounds.Right -le $columnMenu.ActualWidth) ('列选项超出菜单可视范围：' + $option.Content)
    }
    $outputColumnOption = @($root.FindName('UsageColumnOptions').Children | Where-Object { $_.Content -eq '输出' })[0]
    Invoke-UsageDispatcher $window { $outputColumnOption.IsChecked = $false }
    Assert-Usage ($root.FindName('UsageGrid').Columns[4].Visibility -eq [System.Windows.Visibility]::Collapsed) '列显示关闭未隐藏对应列'
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture refresh'
    $outputColumnOption = @($root.FindName('UsageColumnOptions').Children | Where-Object { $_.Content -eq '输出' })[0]
    Assert-Usage (-not $outputColumnOption.IsChecked -and $root.FindName('UsageGrid').Columns[4].Visibility -eq [System.Windows.Visibility]::Collapsed) '刷新后未保留列显示选择'
    Invoke-UsageClick $root.FindName('UsageColumnsButton')

    $root.FindName('UsageRange').SelectedIndex = 1
    Assert-Usage ($script:queryCalls.Count -eq 1 -and $script:queryCalls[0].Range -eq '7d') '日期筛选没有发送正确查询'
    $root.FindName('UsageAppClaude').IsChecked = $true
    Assert-Usage ($script:queryCalls.Count -eq 2 -and $script:queryCalls[1].App -eq 'claude') '应用筛选没有发送正确查询'
    $root.FindName('UsageModel').SelectedIndex = 1
    Assert-Usage ($script:queryCalls.Count -eq 3 -and $script:queryCalls[2].Model -eq 'claude-sonnet') '模型筛选没有发送正确查询'
    $root.FindName('UsageSearch').Text = 'req-1'
    Assert-Usage ($script:queryCalls.Count -eq 4 -and $script:queryCalls[3].Search -eq 'req-1' -and $script:queryCalls[3].Page -eq 1) '搜索未限制在明细或未重置页码'

    Invoke-UsageDispatcher $window { $root.FindName('UsageTabModels').IsChecked = $true }
    Assert-Usage ($script:queryCalls.Count -eq 5 -and $script:queryCalls[4].Search -eq '' -and $view.TableTab -eq 'models') '模型汇总查询不应携带明细搜索且应切换视图'
    Assert-Usage (-not $root.FindName('UsageSearch').IsEnabled) '模型汇总时搜索输入应禁用'
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'
    Assert-Usage ($root.FindName('UsageGrid').Columns[0].Header -eq '模型' -and $root.FindName('UsageGrid').Items.Count -eq 1) '模型汇总表未切换到模型行'
    Assert-Usage ($root.FindName('UsagePager').Visibility -eq [System.Windows.Visibility]::Collapsed -and $root.FindName('UsagePageText').Text -eq '1 个模型' -and -not $root.FindName('UsagePageNext').IsEnabled) '模型汇总应使用模型数且隐藏分页器'
    Invoke-UsageClick $root.FindName('UsageColumnsButton')
    $modelInputOption = @($root.FindName('UsageColumnOptions').Children | Where-Object { $_.Content -eq '输入' })[0]
    Invoke-UsageDispatcher $window { $modelInputOption.IsChecked = $false }
    Assert-Usage ($root.FindName('UsageGrid').Columns[4].Visibility -eq [System.Windows.Visibility]::Collapsed) '模型汇总列显隐没有生效'
    Invoke-UsageDispatcher $window { $root.FindName('UsageTabRows').IsChecked = $true }
    Assert-Usage ($view.TableTab -eq 'rows' -and $root.FindName('UsageSearch').IsEnabled -and $script:queryCalls.Count -eq 6 -and $script:queryCalls[5].Search -eq 'req-1') '返回请求明细时应恢复搜索并保留明细搜索词'
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'
    Assert-Usage ($root.FindName('UsageGrid').Columns[4].Visibility -eq [System.Windows.Visibility]::Collapsed) '模型汇总往返覆盖了明细列显隐选择'
    Invoke-UsageDispatcher $window { $root.FindName('UsageTabModels').IsChecked = $true }
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'
    Assert-Usage ($root.FindName('UsageGrid').Columns[4].Visibility -eq [System.Windows.Visibility]::Collapsed) '返回模型汇总后未恢复其独立列显隐选择'
    Invoke-UsageClick $root.FindName('UsageColumnsButton')
    $menuCheck = @($root.FindName('UsageColumnOptions').Children | Select-Object -First 1)[0]
    Assert-Usage ($menuCheck.Foreground.Color -eq $window.Resources['Brush.Text'].Color) '列菜单生成控件未使用当前动态主题文字色'
    Assert-Usage ($view.TableTab -eq 'models' -and -not $root.FindName('UsageSearch').IsEnabled -and $script:queryCalls.Count -eq 7 -and $script:queryCalls[6].Search -eq '') '再次打开模型汇总时搜索应禁用且不传搜索词'
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'

    Invoke-UsageDispatcher $window {
        $grid = $root.FindName('UsageGrid')
        $grid.SelectedItem = $grid.Items[0]
        $args = New-Object System.Windows.Input.MouseButtonEventArgs([System.Windows.Input.Mouse]::PrimaryDevice, [Environment]::TickCount, [System.Windows.Input.MouseButton]::Left)
        $args.RoutedEvent = [System.Windows.Controls.Control]::MouseDoubleClickEvent
        $grid.RaiseEvent($args)
    }
    Assert-Usage ($view.TableTab -eq 'rows' -and $view.Model -eq 'claude-sonnet' -and $view.Search -eq '' -and $script:queryCalls.Count -eq 8 -and $script:queryCalls[7].Model -eq 'claude-sonnet') '模型双击下钻应切回明细并发送模型筛选查询'
    Assert-Usage ($root.FindName('UsageTabRows').IsChecked -and $root.FindName('UsageSearch').IsEnabled) '下钻后明细标签和搜索未恢复'

    $script:queryCalls.Clear()
    Invoke-UsageDispatcher $window { $root.FindName('UsageAppAll').IsChecked = $true }
    $script:queryCalls.Clear()
    $view.Model = 'claude-sonnet'
    Invoke-UsageDispatcher $window { $root.FindName('UsageAppClaude').IsChecked = $true }
    Assert-Usage ($view.App -eq 'claude' -and $view.Model -eq 'claude-sonnet' -and $script:queryCalls.Count -eq 1 -and $script:queryCalls[0].App -eq 'claude' -and $script:queryCalls[0].Model -eq 'claude-sonnet') '切换应用时兼容模型应保留'
    $incompatible = $data.PSObject.Copy(); $incompatible.ModelOptions = @('other-model')
    $script:replyUsageData = $incompatible; $script:replyOnQuery = $true
    $beforeCorrectionQueryCount = $script:queryCalls.Count
    Set-WbUsagePresentationData -View $view -Data $incompatible -Quota $null -StatusText 'fixture'
    Assert-Usage ($view.Model -eq $null -and $script:queryCalls.Count -eq $beforeCorrectionQueryCount) '呈现期间不得同步重入查询'
    Drain-UsageDispatcher $window
    Assert-Usage ($script:queryCalls.Count -eq ($beforeCorrectionQueryCount + 1) -and $script:queryCalls[$beforeCorrectionQueryCount].Model -eq $null -and $script:queryCalls[$beforeCorrectionQueryCount].App -eq 'claude') '应用返回不兼容模型选项时应异步清除选择并重查'
    Assert-Usage ($script:correctionSawRendering -eq $false -and -not $script:replyOnQuery) '查询回调应在渲染完成后运行且允许安全刷新'
    Assert-Usage ($root.FindName('UsageOfficial').Visibility -eq [System.Windows.Visibility]::Visible -and $root.FindName('UsageQuotaSummary').Text -eq '同步或手工录入后显示') 'TRAE 额度缺失时应保留官方入口及提示'

    $root.FindName('UsageTabRows').IsChecked = $true
    $view.Model = $null
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'
    Invoke-UsageDispatcher $window {
        $grid = $root.FindName('UsageGrid')
        $grid.SelectedItem = $grid.Items[0]
        $args = New-Object System.Windows.Input.MouseButtonEventArgs([System.Windows.Input.Mouse]::PrimaryDevice, [Environment]::TickCount, [System.Windows.Input.MouseButton]::Left)
        $args.RoutedEvent = [System.Windows.Controls.Control]::MouseDoubleClickEvent
        $grid.RaiseEvent($args)
    }
    Assert-Usage ($root.FindName('UsageDetailDrawer').Visibility -eq [System.Windows.Visibility]::Visible) '请求详情抽屉未打开'
    Assert-Usage ($root.FindName('UsageDetailFields').Children.Count -ge 10) '请求详情字段不完整'

    $root.FindName('UsageDetailDrawer').Visibility = [System.Windows.Visibility]::Collapsed
    $view.TableTab = 'rows'; $view.Search = ''
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'
    $light = $root.Resources['Theme.Light']
    $dark = $root.Resources['Theme.Dark']
    Assert-Usage ($null -ne $light -and $null -ne $dark) '控件主题字典未加载'
    foreach ($key in $light.Keys) { $window.Resources[$key] = $light[$key] }
    $window.Width = 1020; $window.Height = 740; $window.UpdateLayout()
    Save-UsageShot $window (Join-Path $run 'usage-light-1020.png')
    foreach ($key in $dark.Keys) { $window.Resources[$key] = $dark[$key] }
    $window.UpdateLayout()
    $activeMenuCheck = @($root.FindName('UsageColumnOptions').Children | Select-Object -First 1)[0]
    Assert-Usage ($activeMenuCheck.Foreground.Color -eq $dark['Brush.Text'].Color) '列菜单生成控件没有响应深色主题资源'
    $root.FindName('UsageColumnsButton').RaiseEvent((New-Object System.Windows.RoutedEventArgs([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent)))
    $window.Width = 1320; $window.Height = 820; $window.UpdateLayout()
    Save-UsageShot $window (Join-Path $run 'usage-dark-1320.png')
    $window.Width = 900; $window.Height = 680; $window.UpdateLayout()
    Save-UsageShot $window (Join-Path $run 'usage-small-900.png')
    foreach ($shot in @('usage-light-1020.png','usage-dark-1320.png','usage-small-900.png')) {
        $path = Join-Path $run $shot
        Assert-Usage ((Get-Item -LiteralPath $path).Length -gt 5000) ("截图无内容或太小：" + $shot)
    }

    Invoke-UsageClick $root.FindName('UsageSync')
    Invoke-UsageClick $root.FindName('UsageSettings')
    Invoke-UsageClick $root.FindName('UsageOfficial')
    Invoke-UsageClick $root.FindName('UsageCalibrate')
    Assert-Usage ($script:callbackCounts.Sync -eq 1 -and $script:callbackCounts.Settings -eq 1 -and $script:callbackCounts.Official -eq 1 -and $script:callbackCounts.Calibrate -eq 1) '外部操作回调没有各调用一次'

    $empty = [pscustomobject]@{ Summary = [pscustomobject]@{ CostUsd = $null; RequestCount = $null; TotalTokens = $null; CacheHitRate = $null; UnpricedCount = 0 }; Series = @(); Models = @(); Rows = @(); ModelOptions = @(); TotalRows = 0; Page = 1; PageSize = 50 }
    $quota = [pscustomobject]@{ CapturedUtc = '2026-12-13T00:00:00Z'; Unit = 'credits'; Total = 100; Used = 30; PeriodStart = '2026-12-01'; PeriodEnd = '2026-12-31'; ResetText = '月底重置'; Source = '手工记录' }
    Set-WbUsagePresentationData -View $view -Data $empty -Quota $quota -StatusText '空数据'
    Assert-Usage ($root.FindName('UsageCost').Text -eq '—' -and $root.FindName('UsageRequests').Text -eq '—' -and $root.FindName('UsageTokens').Text -eq '—') '缺失汇总字段被错误显示为 0'
    Assert-Usage ($root.FindName('UsageChartEmpty').Visibility -eq [System.Windows.Visibility]::Visible -and $root.FindName('UsageChart').Children.Count -eq 0) '空序列未显示无数据状态'
    Assert-Usage ($root.FindName('UsageQuotaSummary').Text -match '30 / 100' -and $root.FindName('UsageQuotaSource').Text -match '手工记录') '额度应显示手工录入来源'
    $quota.Source = 'official_import'
    Set-WbUsagePresentationData -View $view -Data $empty -Quota $quota -StatusText '空数据'
    Assert-Usage ($root.FindName('UsageQuotaSource').Text -match '^官方导入') '官方导入来源没有映射成人类可读标签'
    $view.App = 'trae'
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'TRAE'
    Assert-Usage ($root.FindName('UsageCost').Text -eq '—' -and $root.FindName('UsageRequests').Text -eq '—' -and $root.FindName('UsageTokens').Text -eq '—' -and $root.FindName('UsageCacheRate').Text -eq '—') 'TRAE 未知 KPI 不应显示 Claude 数据或假 0'
    Assert-Usage ($root.FindName('UsageDrill').Text -match '点击同步获取 TRAE 用量明细') 'TRAE 显示说明没有区分应用'
    $traeRow = [pscustomobject]@{ TimestampUtc='2026-12-10T10:00:00Z'; Model='model-test'; RequestCount=4; CacheReadTokens=70; CacheWriteTokens=$null; InputTokens=90; OutputTokens=10; TotalTokens=100; OriginalTokens=200; Records=1 }
    $traeData = @{ IsTrae=$true; ExportedUtc='2026-12-10T10:01:00Z'; Summary=$traeRow; Models=@($traeRow); Rows=@($traeRow); ModelOptions=@('model-test'); TotalRows=1; Page=1; PageSize=50; CueTokens=10; Periods=@([pscustomobject]@{周期='fixture'; 超额会话金额消耗='0'}) }
    Set-WbUsagePresentationData -View $view -Data $traeData -Quota $quota
    $rendered = $root.FindName('UsageGrid').Items[0]
    Assert-Usage ($root.FindName('UsageCost').Text -eq '1' -and $root.FindName('UsageRequests').Text -eq '4' -and $root.FindName('UsageCacheRate').Text -eq '70' -and $root.FindName('UsageTokens').Text -eq '100') 'TRAE 汇总重复计算缓存或混淆记录与调用'
    Assert-Usage ($rendered.TimeLocal -eq '2026-12-10 18:00:00' -and $rendered.TotalTokensText -eq '100' -and $rendered.CacheWriteText -eq '—' -and $rendered.OriginalTokens -eq '200') 'TRAE 北京时间或明细字段错误'
    Invoke-UsageClick $root.FindName('UsageBilling')
    Assert-Usage ($root.FindName('UsageDetailFields').Children.Count -eq 4) '账期和 CUE 详情不可见'
    Invoke-UsageClick $root.FindName('UsageDetailClose')
    $view.App = 'all'
    Set-WbUsagePresentationData -View $view -Data $data -Quota $null -StatusText 'fixture'

    $root.FindName('UsageGrid').SelectedItem = $root.FindName('UsageGrid').Items[0]
    $detailArgs = New-Object System.Windows.Input.MouseButtonEventArgs([System.Windows.Input.Mouse]::PrimaryDevice, [Environment]::TickCount, [System.Windows.Input.MouseButton]::Left)
    $detailArgs.RoutedEvent = [System.Windows.Controls.Control]::MouseDoubleClickEvent
    $root.FindName('UsageGrid').RaiseEvent($detailArgs)
    $window.Resources['Brush.TextMuted'] = $dark['Brush.TextMuted']
    $detailLabel = $root.FindName('UsageDetailFields').Children[0]
    $chartLabel = $root.FindName('UsageChart').Children[0].Children[1]
    Assert-Usage ($detailLabel.Foreground.Color -eq $dark['Brush.TextMuted'].Color -and $chartLabel.Foreground.Color -eq $dark['Brush.TextMuted'].Color) '生成的详情/图表文本未响应动态主题资源'
    $root.FindName('UsageDetailDrawer').Visibility = [System.Windows.Visibility]::Collapsed

    Assert-Usage ($root.ActualWidth -ge 690 -and $root.ActualHeight -ge 520) '小窗口下页面根容器未保持可见尺寸'
    $root.FindName('UsageRange').SelectedIndex = 3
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
    Invoke-UsageClick $root.FindName('UsageKpiCost')
    Assert-Usage ($secondDay.Background.Color -eq $dark['Brush.Orange'].Color) '成本未知的格子必须与零用量区分'
    $view.Page = 2
    Invoke-UsageClick $secondDay
    Assert-Usage ($script:queryCalls[-1].SelectionStart -eq $secondDay.Tag -and $script:queryCalls[-1].Page -eq 1) '点击日期没有联动查询并重置页码'
    & $script:presentationModule { param($View, $Date) Set-WbUsageHeatmapSelection -View $View -Date $Date -Extend } $view $firstDay.Tag
    $selection = Get-WbUsagePresentationQuery -View $view
    Assert-Usage ($selection.SelectionStart -eq $firstDay.Tag -and $selection.SelectionEnd -eq $secondDay.Tag) '反向 Shift 连选没有以首次点击为锚点'
    Assert-Usage ($firstDay.BorderThickness.Left -gt 0 -and $secondDay.BorderThickness.Left -gt 0) '选区格子未高亮'
    Invoke-UsageClick $root.FindName('UsageHeatmapClear')
    Assert-Usage ($null -eq $script:queryCalls[-1].SelectionStart -and $firstDay.BorderThickness.Left -eq 0) '清除选区未恢复范围或高亮'
    $root.FindName('UsageAppTrae').IsChecked = $true
    Set-WbUsagePresentationData -View $view -Data $empty -Quota $quota
    Assert-Usage ($root.FindName('UsageHeatmap').Visibility -eq 'Collapsed' -and $root.FindName('UsageChartEmpty').Text -match '暂无逐日') 'TRAE 周历没有正确显示无逐日数据'
    $window.Close()
    'Usage WPF checks passed: layout, query events, missing values, quota, detail, callbacks, theme and size screenshots.'
    "Evidence: $run"
} finally {
    if ($window -and $window.IsVisible) { $window.Close() }
}
