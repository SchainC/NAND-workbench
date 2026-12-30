# 个人工作台全页面/按钮点击延迟分阶段剖析脚本（只读，完全使用隔离临时数据，不触碰仓库 data\）
# 测量内容：
#   1. 真实主壳启动：MainWindow.xaml 解析、总览初始化与首帧渲染前回调。
#   2. 全部 9 个懒加载导航按钮首次点击（NAND / Bake / Block 清单 / 待办 / 项目排期 / DPPM / AI用量 / 常用网址 / 设置）的 6 阶段耗时拆分：
#      模块加载 | XAML解析 | 挂载与FindName | Initialize-* | Show/Refresh | 渲染前首帧。
#   3. 全部 10 个导航按钮二次复访点击（预热 3 次 + 采样 N 次，输出 P50 / P95 / Max）。
#   4. 常用页内按钮（待办筛选、总览刷新、新建待办弹窗、新增网址弹窗、切换主题、收起导航栏）。
#   5. 退订自检：CompositionTarget.Rendering 在 PushFrame 外层 finally 退订，避免回调累积泄漏。
param(
    [string]$Repo = '',
    [ValidateSet('All', 'SoftwareOnly', 'Default')]
    [string]$RenderMode = 'All',
    [ValidateSet('ABBA', 'BAAB', 'AB', 'BA')]
    [string]$Order = 'ABBA',
    [int]$HotSamples = 20,
    [int]$DialogSamples = 8,
    [switch]$Quick,
    # 另测首屏后等待真实空闲队列完成的首次点击。默认测立即点击。
    [switch]$AfterIdle,
    [switch]$Worker
)

$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path) }
$Repo = [System.IO.Path]::GetFullPath($Repo)
Add-Type -AssemblyName PresentationFramework
. (Join-Path $Repo 'app\wpf\WpfResources.ps1')

if ($Quick) {
    if (-not $PSBoundParameters.ContainsKey('Order')) { $Order = 'AB' }
    if (-not $PSBoundParameters.ContainsKey('HotSamples')) { $HotSamples = 10 }
    if (-not $PSBoundParameters.ContainsKey('DialogSamples')) { $DialogSamples = 4 }
}

function Get-Percentile([double[]]$Values, [double]$P) {
    if (-not $Values -or $Values.Count -eq 0) { return 0.0 }
    $sorted = @($Values | Sort-Object)
    $idx = [int][Math]::Ceiling(($P / 100.0) * $sorted.Count) - 1
    if ($idx -lt 0) { $idx = 0 }
    if ($idx -ge $sorted.Count) { $idx = $sorted.Count - 1 }
    return [Math]::Round([double]$sorted[$idx], 2)
}

function Get-Stats([double[]]$Values, [switch]$IncludeRaw) {
    if (-not $Values -or $Values.Count -eq 0) {
        $empty = [ordered]@{ N = 0; P50 = 0.0; P95 = 0.0; Max = 0.0 }
        if ($IncludeRaw) { $empty.Samples = @() }
        return $empty
    }
    $sorted = @($Values | Sort-Object)
    $res = [ordered]@{
        N   = $sorted.Count
        P50 = Get-Percentile $sorted 50
        P95 = Get-Percentile $sorted 95
        Max = [Math]::Round([double]$sorted[$sorted.Count - 1], 2)
    }
    if ($IncludeRaw) {
        $res.Samples = @($Values | ForEach-Object { [Math]::Round([double]$_, 2) })
    }
    return $res
}

function Count-BookmarkRows($Element) {
    if ($null -eq $Element) { return 0 }
    $n = 0
    $queue = New-Object System.Collections.Generic.Queue[object]
    $queue.Enqueue($Element)
    while ($queue.Count -gt 0) {
        $cur = $queue.Dequeue()
        if ($cur -isnot [System.Windows.Media.Visual] -and $cur -isnot [System.Windows.Media.Media3D.Visual3D]) { continue }
        if ($cur -is [System.Windows.Controls.Border] -and $cur.Name -eq 'LinkRowCard' -and $cur.DataContext -is [Workbench.Links.LinkRowView]) {
            $n++
        }
        $cnt = [System.Windows.Media.VisualTreeHelper]::GetChildrenCount($cur)
        for ($ci = 0; $ci -lt $cnt; $ci++) {
            $queue.Enqueue([System.Windows.Media.VisualTreeHelper]::GetChild($cur, $ci))
        }
    }
    return $n
}

function Initialize-BenchFixtures([string]$StateDir) {
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [void][System.IO.Directory]::CreateDirectory($StateDir)
    $dummyLogRoot = Join-Path $StateDir 'sample-logs'
    [void][System.IO.Directory]::CreateDirectory($dummyLogRoot)

    # 1. 构造 30 条合成待办（15 条测试项目 + 15 条个人待办）
    $now = [datetimeoffset]::Now
    $tasks = @()
    $statuses = @('NotStarted', 'InProgress', 'NotStarted', 'Done')
    $tagsPool = @(@('紧急', '客户'), @('周报'), @('测试', '回归'), @('常规'))
    for ($i = 0; $i -lt 30; $i++) {
        $isTest = ($i -lt 15)
        $st = $statuses[$i % $statuses.Count]
        $done = ($st -eq 'Done')
        $due = $now.AddHours(($i - 5) * 6).ToString('o')
        $tasks += [ordered]@{
            id              = ('task-{0:D3}' -f $i)
            title           = $(if ($isTest) { "NAND 温箱测试批次 #$i" } else { "个人待办事项 #$i" })
            kind            = $(if ($isTest) { 'NandEta' } else { 'Manual' })
            status          = $st
            done            = $done
            archived        = $false
            priority        = (($i % 5) + 1)
            tags            = $tagsPool[$i % $tagsPool.Count]
            due             = $due
            notes           = "合成测试备注 #$i"
            autoSync        = $isTest
            createdAt       = $now.AddDays(-2).ToString('o')
            updatedAt       = $now.ToString('o')
            completedAt     = $(if ($done) { $now.ToString('o') } else { $null })
            reminderEnabled = $false
        }
    }
    $stateObj = [ordered]@{
        schemaVersion = 1
        tasks         = $tasks
        settings      = [ordered]@{
            logRoot             = $dummyLogRoot
            logRoots            = @($dummyLogRoot)
            planRoot            = ''
            syncMinutes         = 30
            closeToTray         = $false
            confirmClose        = $false
            reminderMinutes     = @(15, 0)
            remoteSources       = @()
        }
        reminders     = [ordered]@{ shown = [ordered]@{} }
        lastSync      = $now.ToString('o')
        syncMessages  = @('隔离诊断样本：1 个本地目录可访问')
    }
    [System.IO.File]::WriteAllText((Join-Path $StateDir 'state.json'), ($stateObj | ConvertTo-Json -Depth 8), $utf8NoBom)

    # 2. 构造 30 条 / 4 组书签
    $groupNames = @('核心系统', '工程测试', 'AI 工具', '文档看板')
    $linkItems = @()
    for ($i = 0; $i -lt 30; $i++) {
        $gIdx = $i % 4
        $linkItems += [ordered]@{
            id        = ('bench-link-{0:D3}' -f $i)
            name      = "测试书签 服务$($i % 6) #$i"
            url       = "https://service-$($i % 6).internal.local/item/$i"
            group     = $groupNames[$gIdx]
            note      = "合成备注：第 $($gIdx + 1) 组"
            sortOrder = $i
            createdAt = $now.ToString('o')
            updatedAt = $now.ToString('o')
        }
    }
    $linksObj = [ordered]@{ version = 1; items = $linkItems }
    [System.IO.File]::WriteAllText((Join-Path $StateDir 'links.json'), ($linksObj | ConvertTo-Json -Depth 6), $utf8NoBom)

    # 3. 主题偏好与隔离的 AI 用量配置（禁止触发真实外部扫描与 TRAE 浏览器）
    $themeObj = [ordered]@{ theme = 'Light'; sidebarCollapsed = $false }
    [System.IO.File]::WriteAllText((Join-Path $StateDir 'wpf-theme.json'), ($themeObj | ConvertTo-Json -Depth 4), $utf8NoBom)

    $usageDir = Join-Path $StateDir 'usage'
    $usageEmpty = Join-Path $usageDir 'empty-claude'
    [void][System.IO.Directory]::CreateDirectory($usageEmpty)
    $usageCfg = [ordered]@{ Root = $usageEmpty; RefreshOnVisible = $false; AutoTrae = $false }
    [System.IO.File]::WriteAllText((Join-Path $usageDir 'settings.json'), ($usageCfg | ConvertTo-Json -Depth 4), $utf8NoBom)
}

function Invoke-WorkerBenchmark([string]$RepoRoot, [string]$Mode, [int]$HotN, [int]$DlgN) {
    try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch { }
    Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
    if ($Mode -eq 'SoftwareOnly') {
        [System.Windows.Media.RenderOptions]::ProcessRenderMode = [System.Windows.Interop.RenderMode]::SoftwareOnly
    } else {
        [System.Windows.Media.RenderOptions]::ProcessRenderMode = [System.Windows.Interop.RenderMode]::Default
    }

    $isolatedDir = Join-Path $env:TEMP ('wb_nav_bench_' + [Guid]::NewGuid().ToString('N'))
    Initialize-BenchFixtures -StateDir $isolatedDir
    $env:PERSONAL_WORKBENCH_STATE_DIR = $isolatedDir
    $env:WB_DISABLE_TRAY = '1'

    $appDir = Join-Path $RepoRoot 'app'
    $wpfDir = Join-Path $appDir 'wpf'
    $benchPath = Join-Path $appDir 'WorkbenchWpf.ps1'

    $script:BenchTimeouts = 0
    function script:Invoke-WaitRenderFrame {
        param([int]$TimeoutMs = 2500)
        $state = @{ Done = $false; TimedOut = $false; CallCount = 0 }
        $frame = New-Object System.Windows.Threading.DispatcherFrame
        $timer = New-Object System.Windows.Threading.DispatcherTimer
        $timer.Interval = [TimeSpan]::FromMilliseconds($TimeoutMs)
        $onTick = [EventHandler] {
            param($s, $e)
            if (-not $state.Done) { $state.Done = $true; $state.TimedOut = $true; $frame.Continue = $false }
        }.GetNewClosure()
        $onRender = [EventHandler] {
            param($s, $e)
            $state.CallCount++
            if (-not $state.Done) { $state.Done = $true; $frame.Continue = $false }
        }.GetNewClosure()
        $timer.Add_Tick($onTick)
        [System.Windows.Media.CompositionTarget]::add_Rendering($onRender)
        try {
            $timer.Start()
            [System.Windows.Threading.Dispatcher]::PushFrame($frame)
        } finally {
            try { $timer.Stop() } catch { }
            try { $timer.Remove_Tick($onTick) } catch { }
            try { [System.Windows.Media.CompositionTarget]::remove_Rendering($onRender) } catch { }
        }
        if ($state.TimedOut) { $script:BenchTimeouts++ }
        return $state
    }

    $sw = [Diagnostics.Stopwatch]::StartNew()
    try {
        # 1. 在内存中载入 WorkbenchWpf.ps1 启动段之前的全部函数与状态定义（不修改原文件）
        $t0 = $sw.Elapsed.TotalMilliseconds
        $rawMain = [System.IO.File]::ReadAllText($benchPath, [System.Text.Encoding]::UTF8)
        $startIdx = $rawMain.IndexOf('$ErrorActionPreference = ''Stop''')
        $bootMarker = '# ------------------------------ 启动 ------------------------------'
        $bootIdx = $rawMain.IndexOf($bootMarker)
        if ($startIdx -lt 0 -or $bootIdx -le $startIdx) {
            throw '无法在 WorkbenchWpf.ps1 中定位函数定义边界。'
        }
        $defsCode = $rawMain.Substring($startIdx, $bootIdx - $startIdx)
        $AutoCloseSeconds = 0; $MarkerPath = ''; $ScreenshotDir = ''; $ThemeRegressionDir = ''
        # 只给正式加载函数插入计时点，避免在测速工具里另维护一份页面初始化实现。
        $begin = $defsCode.IndexOf('function Ensure-PageLoaded(')
        $end = $defsCode.IndexOf('function Initialize-ShellAndOverview', $begin)
        $fn = $defsCode.Substring($begin, $end - $begin)
        $stamps = [ordered]@{
            'switch ($PageName) {' = 'ModuleStart'
            '$names = $script:UiNamesByPage[$PageName]' = 'XamlStart'
            '$scope = $pageRoot' = 'MountStart'
            '$root = $script:PageScopes[$PageName]' = 'InitStart'
            '    } catch {' = 'InitEnd'
        }
        foreach ($anchor in $stamps.Keys) {
            $at = $fn.IndexOf($anchor, [StringComparison]::Ordinal)
            if ($at -lt 0) { throw "无法定位首访计时点 $anchor" }
            $line = '$script:NavStamps.' + $stamps[$anchor] + ' = $script:NavWatch.Elapsed.TotalMilliseconds' + [Environment]::NewLine
            $fn = $fn.Insert($at, $line)
        }
        $defsCode = $defsCode.Substring(0,$begin) + $fn + $defsCode.Substring($end)
        $script:NavWatch = $sw
        $script:NavStamps = @{}
        . ([scriptblock]::Create($defsCode))
        $tLoadMainScript = $sw.Elapsed.TotalMilliseconds - $t0

        $script:AppDir = $appDir
        $script:WpfDir = $wpfDir
        . (Join-Path $wpfDir 'WpfResources.ps1')
        $script:StateDir = $isolatedDir
        $script:IsAutomatedRun = $true

        # 2. 按真实启动顺序初始化主壳与总览
        $t0 = $sw.Elapsed.TotalMilliseconds
        . (Join-Path $appDir 'TaskStore.ps1')
        foreach ($name in @('Convert-WbLogRootPath', 'Get-WbLogRoots')) {
            Set-Item -Path ('function:global:' + $name) -Value (Get-Item ('function:' + $name)).ScriptBlock -Force
        }
        $script:LoadedModules['TaskStore'] = $true
        $script:Load = Load-WbState $isolatedDir
        $script:State = $script:Load.State
        $tTaskStoreState = $sw.Elapsed.TotalMilliseconds - $t0

        $t0 = $sw.Elapsed.TotalMilliseconds
        $prefs = Get-SavedPreferences
        Initialize-WbAppResources -WpfDir $wpfDir -Theme $prefs.Theme
        $tAppResourcesXaml = $sw.Elapsed.TotalMilliseconds - $t0

        $t0 = $sw.Elapsed.TotalMilliseconds
        $pc = New-Object System.Windows.Markup.ParserContext
        $pc.BaseUri = [Uri]::new(($wpfDir + '\'), [UriKind]::Absolute)
        $fs = [System.IO.File]::OpenRead((Join-Path $wpfDir 'MainWindow.xaml'))
        try { $script:Window = [System.Windows.Markup.XamlReader]::Load($fs, $pc) } finally { $fs.Dispose() }
        $tMainXaml = $sw.Elapsed.TotalMilliseconds - $t0

        $t0 = $sw.Elapsed.TotalMilliseconds
        $missing = Get-UiElementsForScope $script:Window $script:UiNamesShell
        if ($missing.Count -gt 0) { throw ('MainWindow 缺少控件：' + ($missing -join '、')) }
        Initialize-ShellAndOverview
        Apply-Theme 'Light'
        Set-SidebarCollapsed $false
        $script:Window.Width = 1320
        $script:Window.Height = 860
        $script:Window.ShowInTaskbar = $false
        . (Join-Path $wpfDir 'TraeSync.ps1')
        Show-Page 'Overview'
        Update-Overview
        $tInitShellOverview = $sw.Elapsed.TotalMilliseconds - $t0

        $t0 = $sw.Elapsed.TotalMilliseconds
        $script:Window.Show()
        $null = Invoke-WaitRenderFrame 3000
        $script:ContentRendered = $true
        $tMainFirstFrame = $sw.Elapsed.TotalMilliseconds - $t0
        $ovStartupRows = $script:Ui.OverviewGrid.Items.Count + $script:Ui.OverviewTestGrid.Items.Count
        if ($ovStartupRows -ne 30) { throw "总览首刷样本行数异常（OverviewGrid + OverviewTestGrid = $ovStartupRows），预期 30，拒绝假达标" }
        $ovItemsRef = $script:Ui.OverviewGrid.ItemsSource
        $ovTestItemsRef = $script:Ui.OverviewTestGrid.ItemsSource

        # 退订泄漏自检
        $probeStates = @()
        for ($p = 0; $p -lt 5; $p++) { $probeStates += (Invoke-WaitRenderFrame 2000) }
        $leakCounts = @($probeStates | ForEach-Object { [int]$_.CallCount })
        $leakFree = (@($leakCounts | Where-Object { $_ -ne 1 }).Count -eq 0)

        # 读取真实 DPI
        $dpiScaleX = 1.0; $dpiScaleY = 1.0
        $hs = [System.Windows.Interop.HwndSource]::FromVisual($script:Window)
        if ($hs -and $hs.CompositionTarget) {
            $m = $hs.CompositionTarget.TransformToDevice
            $dpiScaleX = [Math]::Round($m.M11, 2)
            $dpiScaleY = [Math]::Round($m.M22, 2)
        }
        $renderTier = ([System.Windows.Media.RenderCapability]::Tier -shr 16)

        $idleMs = 0
        if ($AfterIdle) {
            # 用 DispatcherFrame 让输入和空闲任务自然调度，连续同步等待渲染会饿死 ApplicationIdle。
            $idleFrame = [Windows.Threading.DispatcherFrame]::new()
            $watch = [Windows.Threading.DispatcherTimer]::new()
            $watch.Interval = [TimeSpan]::FromMilliseconds(25)
            $idleStart = $sw.Elapsed.TotalMilliseconds
            if ($env:WB_DISABLE_IDLE_PRELOAD -eq '1') { throw '-AfterIdle 需要启用空闲预热，请先取消 WB_DISABLE_IDLE_PRELOAD。' }
            Start-WbPageWarmup
            $watch.Add_Tick({
                # 首帧后有 600 ms 缓冲期，且每步执行前都会停表。只有队列排空才算完成。
                if ($script:PageWarmupQueue.Count -eq 0 -or ($sw.Elapsed.TotalMilliseconds - $idleStart) -gt 15000) {
                    $idleFrame.Continue = $false
                }
            })
            $watch.Start()
            try { [Windows.Threading.Dispatcher]::PushFrame($idleFrame) } finally { $watch.Stop() }
            $idleMs = [math]::Round($sw.Elapsed.TotalMilliseconds - $idleStart, 2)
            if ($script:PageWarmupQueue.Count -or $script:PreparedPages.Count -ne 7 -or -not $script:TodoReady) {
                throw "空闲准备未完成。剩余 $($script:PageWarmupQueue.Count)，已准备 $($script:PreparedPages.Keys -join ',')"
            }
            if ($script:CurrentPage -ne 'Overview' -or $script:PagesLoaded.Count -ne 1 -or
                $script:PageScopes.ContainsKey('Schedule') -or $script:Ui.PageSchedule.Children.Count -or $script:ScheduleView -or
                [IO.Directory]::Exists((Join-Path $isolatedDir 'schedules')) -or
                $script:PageScopes.ContainsKey('UsedBlocks') -or $script:Ui.PageUsedBlocks.Children.Count -or
                $script:Ui.PageDppm.Children.Count -or $script:Ui.TodoGrid.Items.Count -ne 30 -or
                $script:Usage.View -or $script:Usage.Active -or $script:Usage.PreparedView.ClockTimer.IsEnabled -or
                $script:Links.Items.Count -or $script:Links.Launcher -or $script:SettingsRootRows -or
                $script:LoadedModules.DppmWorkbook -or [IO.File]::Exists((Join-Path $isolatedDir 'usage\usage.db'))) {
                throw '空闲准备意外切换页面、激活服务或读取业务数据。'
            }
        }

        # 3. 依次首次点击全部 9 个懒加载导航按钮（按左侧导航顺序）
        $lazyPages = @('Nand', 'Bake', 'UsedBlocks', 'Todo', 'Schedule', 'Dppm', 'Usage', 'Links', 'Settings')
        $firstClicks = [ordered]@{}
        $linksRenderedCount = 0
        foreach ($page in $lazyPages) {
            $script:NavStamps = @{}
            $tClickStart = $sw.Elapsed.TotalMilliseconds
            Show-Page $page
            $tAfterShow = $sw.Elapsed.TotalMilliseconds
            $null = Invoke-WaitRenderFrame 3000
            $tAfterFrame = $sw.Elapsed.TotalMilliseconds
            if ($page -eq 'Todo') {
                if ($script:Ui.TodoGrid.Items.Count -ne 30) { throw "待办首刷样本行数异常：TodoGrid=$($script:Ui.TodoGrid.Items.Count)，预期 30" }
                $todoItemsRef = $script:Ui.TodoGrid.ItemsSource
            }
            if ($page -eq 'Links') {
                $script:Ui.LinksColumnsHost.UpdateLayout()
                $linkCount = @($script:Links.Items).Count
                $linksRenderedCount = Count-BookmarkRows $script:Ui.LinksColumnsHost
                $colItemsCount = $script:Ui.LinksColumnsHost.Items.Count
                if ($linkCount -ne 30 -or $linksRenderedCount -ne 30 -or $colItemsCount -le 0) { throw "书签首刷样本异常：Links.Items=$linkCount RenderedRows=$linksRenderedCount ColumnsHost.Items=$colItemsCount，预期实际渲染 30 条书签行" }
            }
            if ($page -eq 'Settings') {
                $dataPathText = [string]$script:Ui.SettingsDataPath.Text
                $testText = [string]$script:Ui.SettingsTest.Text
                if ([string]::IsNullOrWhiteSpace($dataPathText) -or [string]::IsNullOrWhiteSpace($testText) -or $dataPathText.IndexOf($isolatedDir, [StringComparison]::OrdinalIgnoreCase) -lt 0) {
                    throw "设置页首刷未实际执行：SettingsDataPath='$dataPathText' SettingsTest='$testText'"
                }
            }

            $stamp = $script:NavStamps
            if (!$stamp.InitEnd -or ((!$AfterIdle -or $page -in @('UsedBlocks', 'Schedule')) -and !$stamp.MountStart)) { throw "缺少 $page 首访计时数据" }
            $moduleMs = 0.0; $xamlMs = 0.0; $mountMs = 0.0
            if ($stamp.ModuleStart) {
                $moduleMs = $stamp.XamlStart - $stamp.ModuleStart
                $xamlMs = $stamp.MountStart - $stamp.XamlStart
                $mountMs = $stamp.InitStart - $stamp.MountStart
            }
            $initMs = $stamp.InitEnd - $stamp.InitStart
            $showRefreshMs = [Math]::Max(0.0, ($tAfterShow - $tClickStart) - $moduleMs - $xamlMs - $mountMs - $initMs)
            $firstFrameMs = $tAfterFrame - $tAfterShow
            $totalMs = $tAfterFrame - $tClickStart

            $firstClicks[$page] = [ordered]@{
                ModuleLoadMs  = [Math]::Round($moduleMs, 2)
                XamlLoadMs    = [Math]::Round($xamlMs, 2)
                MountFindMs   = [Math]::Round($mountMs, 2)
                InitFuncMs    = [Math]::Round($initMs, 2)
                ShowRefreshMs = [Math]::Round($showRefreshMs, 2)
                FirstFrameMs  = [Math]::Round($firstFrameMs, 2)
                TotalMs       = [Math]::Round($totalMs, 2)
            }
        }

        # 4. 二次复访点击全部 10 个导航按钮（预热 3 轮 + 采样 HotN 轮）
        $allPages = @('Overview') + $lazyPages
        $revisitMap = @{}
        foreach ($p in $allPages) { $revisitMap[$p] = New-Object 'System.Collections.Generic.List[double]' }

        for ($round = 0; $round -lt (3 + $HotN); $round++) {
            foreach ($p in $allPages) {
                $t0 = $sw.Elapsed.TotalMilliseconds
                Show-Page $p
                $null = Invoke-WaitRenderFrame 2000
                $elapsed = $sw.Elapsed.TotalMilliseconds - $t0
                if ($round -ge 3) { $revisitMap[$p].Add($elapsed) }
            }
        }
        if (-not [object]::ReferenceEquals($script:Ui.OverviewGrid.ItemsSource, $ovItemsRef) -or -not [object]::ReferenceEquals($script:Ui.OverviewTestGrid.ItemsSource, $ovTestItemsRef)) { throw '复访过程中 Overview 列表 ItemsSource 被重建，零重建复访未达标' }
        if (-not [object]::ReferenceEquals($script:Ui.TodoGrid.ItemsSource, $todoItemsRef)) { throw '复访过程中 TodoGrid.ItemsSource 被重建，零重建复访未达标' }
        $ovRevisitRows = $script:Ui.OverviewGrid.Items.Count + $script:Ui.OverviewTestGrid.Items.Count
        $linksRenderedAfterRevisit = Count-BookmarkRows $script:Ui.LinksColumnsHost
        if ($script:Ui.TodoGrid.Items.Count -ne 30 -or $ovRevisitRows -ne 30 -or $linksRenderedAfterRevisit -ne 30 -or @($script:Links.Items).Count -ne 30) {
            throw "复访后实际渲染样本行数异常：Overview=$ovRevisitRows Todo=$($script:Ui.TodoGrid.Items.Count) LinksRendered=$linksRenderedAfterRevisit（预期均 30）"
        }
        $sampleRows = [ordered]@{ Overview = [int]$ovRevisitRows; Todo = [int]$script:Ui.TodoGrid.Items.Count; Links = [int]$linksRenderedAfterRevisit }
        $revisitStats = [ordered]@{}
        foreach ($p in $allPages) {
            $revisitStats[$p] = Get-Stats $revisitMap[$p].ToArray() -IncludeRaw
        }

        # 5. 页内常用按钮点击实测
        $actions = [ordered]@{}

        # 5a. 待办页筛选按钮（All <-> Today）
        Show-Page 'Todo'
        $null = Invoke-WaitRenderFrame 2000
        $todoFilterSamples = New-Object 'System.Collections.Generic.List[double]'
        for ($i = 0; $i -lt (3 + $HotN); $i++) {
            $targetFilter = $(if ($i % 2 -eq 0) { 'Today' } else { 'All' })
            $t0 = $sw.Elapsed.TotalMilliseconds
            Set-TodoFilter $targetFilter
            $null = Invoke-WaitRenderFrame 2000
            $elapsed = $sw.Elapsed.TotalMilliseconds - $t0
            if ($i -ge 3) { $todoFilterSamples.Add($elapsed) }
        }
        $actions['TodoFilterClick'] = Get-Stats $todoFilterSamples.ToArray() -IncludeRaw

        # 5a-2. 待办单行勾选（Toggle-Task + Refresh + 渲染前回调，偶数预热 4 次）
        Set-TodoFilter 'All'
        $null = Invoke-WaitRenderFrame 2000
        $targetTask = $script:Ui.TodoGrid.Items[0].Task
        $todoCheckSamples = New-Object 'System.Collections.Generic.List[double]'
        for ($i = 0; $i -lt (4 + $HotN); $i++) {
            $t0 = $sw.Elapsed.TotalMilliseconds
            Invoke-TaskCheckToggle $targetTask
            $null = Invoke-WaitRenderFrame 2000
            $elapsed = $sw.Elapsed.TotalMilliseconds - $t0
            if ($i -ge 4) { $todoCheckSamples.Add($elapsed) }
        }
        $actions['TodoSingleCheckToggle'] = Get-Stats $todoCheckSamples.ToArray() -IncludeRaw

        # 5a-3. 待办排序切换（PriorityDesc <-> DueAsc，偶数预热 4 次）
        $todoSortCb = $script:Ui.TodoSort
        $idxDue = -1; $idxPri = -1
        for ($ci = 0; $ci -lt $todoSortCb.Items.Count; $ci++) {
            $tg = [string]$todoSortCb.Items[$ci].Tag
            if ($tg -eq 'DueAsc') { $idxDue = $ci }
            elseif ($tg -eq 'PriorityDesc') { $idxPri = $ci }
        }
        if ($idxDue -lt 0 -or $idxPri -lt 0) { throw '未找到 TodoSort 的 DueAsc 或 PriorityDesc 选项。' }
        $todoSortSamples = New-Object 'System.Collections.Generic.List[double]'
        for ($i = 0; $i -lt (4 + $HotN); $i++) {
            $nextIdx = $(if ($i % 2 -eq 0) { $idxPri } else { $idxDue })
            $t0 = $sw.Elapsed.TotalMilliseconds
            $todoSortCb.SelectedIndex = $nextIdx
            $null = Invoke-WaitRenderFrame 2000
            $elapsed = $sw.Elapsed.TotalMilliseconds - $t0
            if ($i -ge 4) { $todoSortSamples.Add($elapsed) }
        }
        $todoSortCb.SelectedIndex = $idxDue
        $null = Invoke-WaitRenderFrame 2000
        $actions['TodoSortPriorityFlip'] = Get-Stats $todoSortSamples.ToArray() -IncludeRaw

        # 5b. 总览页刷新（Update-Overview，30 条数据重绑双 DataGrid）
        Show-Page 'Overview'
        $null = Invoke-WaitRenderFrame 2000
        $ovRefreshSamples = New-Object 'System.Collections.Generic.List[double]'
        for ($i = 0; $i -lt (3 + $HotN); $i++) {
            $t0 = $sw.Elapsed.TotalMilliseconds
            Update-Overview
            $null = Invoke-WaitRenderFrame 2000
            $elapsed = $sw.Elapsed.TotalMilliseconds - $t0
            if ($i -ge 3) { $ovRefreshSamples.Add($elapsed) }
        }
        $actions['OverviewRefresh'] = Get-Stats $ovRefreshSamples.ToArray() -IncludeRaw

        # 5c. 「新建待办」按钮打开弹窗（Load-DialogRoot + 建窗 + 首帧）
        $taskDlgSamples = New-Object 'System.Collections.Generic.List[double]'
        for ($i = 0; $i -lt (2 + $DlgN); $i++) {
            $t0 = $sw.Elapsed.TotalMilliseconds
            $d = New-PanelWindow 'TaskDialogPanel' '新建待办'
            $d.Window.Show()
            $null = Invoke-WaitRenderFrame 2000
            $elapsed = $sw.Elapsed.TotalMilliseconds - $t0
            $d.Window.Close()
            if ($i -ge 2) { $taskDlgSamples.Add($elapsed) }
        }
        $actions['OpenNewTaskDialog'] = Get-Stats $taskDlgSamples.ToArray() -IncludeRaw

        # 5d. 「新增网址」按钮打开弹窗（Load-DialogRoot + Picker初始化 + 透明阴影窗口 + 首帧）
        Show-Page 'Links'
        $null = Invoke-WaitRenderFrame 2000
        $linkDlgSamples = New-Object 'System.Collections.Generic.List[double]'
        for ($i = 0; $i -lt (2 + $DlgN); $i++) {
            $t0 = $sw.Elapsed.TotalMilliseconds
            $d = New-WbLinkDialog $null
            $d.Window.Show()
            $null = Invoke-WaitRenderFrame 2000
            $elapsed = $sw.Elapsed.TotalMilliseconds - $t0
            $d.Window.Close()
            if ($i -ge 2) { $linkDlgSamples.Add($elapsed) }
        }
        $actions['OpenNewLinkDialog'] = Get-Stats $linkDlgSamples.ToArray() -IncludeRaw

        # 5e. 「深色/浅色主题」切换按钮（全 10 页已加载后触发 Switch-Theme）
        $themeSamples = New-Object 'System.Collections.Generic.List[double]'
        for ($i = 0; $i -lt (2 + $DlgN); $i++) {
            $t0 = $sw.Elapsed.TotalMilliseconds
            Switch-Theme
            $null = Invoke-WaitRenderFrame 2000
            $elapsed = $sw.Elapsed.TotalMilliseconds - $t0
            if ($i -ge 2) { $themeSamples.Add($elapsed) }
        }
        $actions['SwitchThemeAll8Loaded'] = Get-Stats $themeSamples.ToArray() -IncludeRaw

        # 5f. 「收起/展开导航栏」按钮（Toggle-Sidebar，含 140ms 动画启动 + Save-ThemePreference）
        $sidebarSamples = New-Object 'System.Collections.Generic.List[double]'
        for ($i = 0; $i -lt (2 + $DlgN); $i++) {
            $t0 = $sw.Elapsed.TotalMilliseconds
            Toggle-Sidebar
            $null = Invoke-WaitRenderFrame 2000
            $elapsed = $sw.Elapsed.TotalMilliseconds - $t0
            if ($i -ge 2) { $sidebarSamples.Add($elapsed) }
        }
        $actions['ToggleSidebar'] = Get-Stats $sidebarSamples.ToArray() -IncludeRaw

        $osCaption = [Environment]::OSVersion.VersionString
        try {
            $cv = Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction Stop
            $build = [int]$cv.CurrentBuildNumber
            $prod = [string]$cv.ProductName
            if ($build -ge 22000 -and $prod -match '^Windows 10\b') {
                $prod = $prod -replace '^Windows 10\b', 'Windows 11'
            }
            $osCaption = "$prod (Build $($cv.CurrentBuildNumber).$($cv.UBR))"
        } catch { }

        $result = [ordered]@{
            RenderMode               = $Mode
            OS                       = $osCaption
            IsRemoteSession          = [bool][System.Windows.SystemParameters]::IsRemoteSession
            ScreenLogical            = "$([int][System.Windows.SystemParameters]::PrimaryScreenWidth)x$([int][System.Windows.SystemParameters]::PrimaryScreenHeight)"
            DpiScale                 = "${dpiScaleX}x (${dpiScaleY}y)"
            WpfRenderTier            = $renderTier
            RenderingLeakFree        = $leakFree
            RenderingLeakCheckCounts = ($leakCounts -join ',')
            WaitFrameTimeouts        = $script:BenchTimeouts
            Startup                  = [ordered]@{
                LoadMainScriptMs    = [Math]::Round($tLoadMainScript, 2)
                TaskStoreAndStateMs = [Math]::Round($tTaskStoreState, 2)
                AppResourcesXamlMs  = [Math]::Round($tAppResourcesXaml, 2)
                MainWindowXamlMs    = [Math]::Round($tMainXaml, 2)
                InitShellOverviewMs = [Math]::Round($tInitShellOverview, 2)
                MainFirstFrameMs    = [Math]::Round($tMainFirstFrame, 2)
                StartupTotalMs      = [Math]::Round($tLoadMainScript + $tTaskStoreState + $tAppResourcesXaml + $tMainXaml + $tInitShellOverview + $tMainFirstFrame, 2)
            }
            StartupTotalMs           = [Math]::Round($tLoadMainScript + $tTaskStoreState + $tAppResourcesXaml + $tMainXaml + $tInitShellOverview + $tMainFirstFrame, 2)
            SampleRows               = $sampleRows
            IdlePreparationMs        = $idleMs
            FirstClick               = $firstClicks
            Revisit                  = $revisitStats
            Actions                  = $actions
        }
        Write-Output ('NAV_BENCH_JSON:' + ($result | ConvertTo-Json -Depth 7 -Compress))
    } finally {
        if ($script:PageWarmupStartTimer) { $script:PageWarmupStartTimer.Stop() }
        if ($script:PageWarmupTimer) { $script:PageWarmupTimer.Stop() }
        try { if (Get-Command Stop-WbTraeBackground -ErrorAction SilentlyContinue) { Stop-WbTraeBackground } } catch { }
        try { if (Get-Command Stop-WbUsageSupport -ErrorAction SilentlyContinue) { Stop-WbUsageSupport } } catch { }
        try { if ($script:Window) { $script:Window.Close() } } catch { }
        Remove-Item -LiteralPath $isolatedDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($Worker) {
    $m = $(if ($RenderMode -eq 'Default') { 'Default' } else { 'SoftwareOnly' })
    Invoke-WorkerBenchmark -RepoRoot $Repo -Mode $m -HotN $HotSamples -DlgN $DialogSamples
    exit 0
}

function Invoke-ModeSubprocess([string]$Mode) {
    $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $scriptPath = $MyInvocation.PSCommandPath
    if (-not $scriptPath) { $scriptPath = $PSCommandPath }
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $psExe
    $psi.Arguments = "-NoProfile -STA -ExecutionPolicy Bypass -File `"$scriptPath`" -Repo `"$Repo`" -RenderMode $Mode -HotSamples $HotSamples -DialogSamples $DialogSamples -Worker"
    if ($AfterIdle) { $psi.Arguments += ' -AfterIdle' }
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = $true
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    $psi.StandardOutputEncoding = $utf8
    $psi.StandardErrorEncoding = $utf8
    $proc = [System.Diagnostics.Process]::Start($psi)
    $proc.StandardInput.Close()
    $out = $proc.StandardOutput.ReadToEnd()
    $err = $proc.StandardError.ReadToEnd()
    $proc.WaitForExit()
    if ($proc.ExitCode -ne 0) {
        throw "子进程 ($Mode) 执行失败（退出码 $($proc.ExitCode)）：`r`n$err`r`n$out"
    }
    $line = ($out -split "`r?`n" | Where-Object { $_ -like 'NAV_BENCH_JSON:*' } | Select-Object -Last 1)
    if (-not $line) { throw "未拿到 $Mode 诊断输出：`r`n$out`r`n$err" }
    return ($line.Substring(15) | ConvertFrom-Json)
}

function Get-PooledStats($RunList, [string]$Section, [string]$Key) {
    if (-not $RunList -or $RunList.Count -eq 0) { return '-' }
    $pooled = New-Object 'System.Collections.Generic.List[double]'
    foreach ($run in $RunList) {
        $samples = $run.$Section.$Key.Samples
        if ($samples) { foreach ($v in $samples) { $pooled.Add([double]$v) } }
    }
    if ($pooled.Count -eq 0) { return '-' }
    $st = Get-Stats $pooled.ToArray()
    return ("{0:F1} / {1:F1} / {2:F1}" -f $st.P50, $st.P95, $st.Max)
}

function Get-MeanField($RunList, [string]$Section, [string]$Page, [string]$Field) {
    if (-not $RunList -or $RunList.Count -eq 0) { return 0.0 }
    $sum = 0.0
    foreach ($r in $RunList) {
        if ($Page) { $sum += [double]$r.$Section.$Page.$Field }
        else { $sum += [double]$r.$Section.$Field }
    }
    return [Math]::Round(($sum / $RunList.Count), 1)
}

$schedule = @()
if ($RenderMode -eq 'SoftwareOnly') { $schedule = @('SoftwareOnly') }
elseif ($RenderMode -eq 'Default') { $schedule = @('Default') }
else {
    switch ($Order) {
        'ABBA' { $schedule = @('SoftwareOnly', 'Default', 'Default', 'SoftwareOnly') }
        'BAAB' { $schedule = @('Default', 'SoftwareOnly', 'SoftwareOnly', 'Default') }
        'AB'   { $schedule = @('SoftwareOnly', 'Default') }
        'BA'   { $schedule = @('Default', 'SoftwareOnly') }
    }
}

Write-Output ("正在运行全页面/按钮点击延迟剖析（顺序: {0}，复访 N={1}，弹窗 N={2}，隔离合成数据）..." -f ($schedule -join ' -> '), $HotSamples, $DialogSamples)
Write-Output '提示：期间会短暂弹出真实工作台测试窗口，请勿操作。'

$runs = @()
for ($i = 0; $i -lt $schedule.Count; $i++) {
    $m = $schedule[$i]
    Write-Output ("  [{0}/{1}] 运行 {2} ..." -f ($i + 1), $schedule.Count, $m)
    $r = Invoke-ModeSubprocess -Mode $m
    $r | Add-Member -NotePropertyName 'RunIndex' -NotePropertyValue ($i + 1)
    $runs += $r
}

$first = $runs[0]
$swRuns = @($runs | Where-Object { $_.RenderMode -eq 'SoftwareOnly' })
$hwRuns = @($runs | Where-Object { $_.RenderMode -eq 'Default' })
$allLeakFree = (@($runs | Where-Object { -not $_.RenderingLeakFree }).Count -eq 0)
$totalTimeouts = 0
foreach ($r in $runs) { $totalTimeouts += [int]$r.WaitFrameTimeouts }

Write-Output ''
Write-Output '==================== 环境与自检 ===================='
if ($AfterIdle) {
    Write-Output ("首访前空闲准备耗时（首帧后单独计时，ms）  " + (($runs | ForEach-Object { $_.IdlePreparationMs }) -join ', '))
} else { Write-Output '首访为立即点击，未执行空闲准备。' }
Write-Output ("系统        : {0}  |  RDP会话: {1}" -f $first.OS, $first.IsRemoteSession)
Write-Output ("显示        : 逻辑 {0}  |  DPI {1}  |  WPF Tier: {2}" -f $first.ScreenLogical, $first.DpiScale, $first.WpfRenderTier)
Write-Output ("退订自检    : LeakFree={0} (计数: {1})  |  总超时: {2}" -f $allLeakFree, (($runs | ForEach-Object { $_.RenderingLeakCheckCounts }) -join '; '), $totalTimeouts)
Write-Output '合成数据    : 30 条待办 (15 测试 + 15 个人) | 30 条书签 (4 组) | 隔离空用量配置'

Write-Output ''
Write-Output '==================== 1. 启动阶段 (ms, 同模式均值) ===================='
$stFmt = '{0,-30} {1,14} {2,14}'
Write-Output ($stFmt -f '阶段', 'SoftwareOnly', 'Default(硬件)')
Write-Output ('-' * 62)
foreach ($sp in @(
        @('解析 WorkbenchWpf.ps1 脚本', 'LoadMainScriptMs'),
        @('加载 TaskStore + state.json', 'TaskStoreAndStateMs'),
        @('加载全局 Controls.xaml 资源', 'AppResourcesXamlMs'),
        @('解析 MainWindow.xaml', 'MainWindowXamlMs'),
        @('初始化主壳与总览页', 'InitShellOverviewMs'),
        @('主窗口首次出帧 (渲染前回调)', 'MainFirstFrameMs'),
        @('启动总值 StartupTotalMs(含资源)', 'StartupTotalMs')
    )) {
    $v1 = if ($swRuns.Count) { "{0:F1}" -f (Get-MeanField $swRuns 'Startup' '' $sp[1]) } else { '-' }
    $v2 = if ($hwRuns.Count) { "{0:F1}" -f (Get-MeanField $hwRuns 'Startup' '' $sp[1]) } else { '-' }
    Write-Output ($stFmt -f $sp[0], $v1, $v2)
}
$srSummary = @($runs | ForEach-Object { "{0}:{1}/{2}/{3}(StartupTotalMs={4:F1})" -f $_.RenderMode, $_.SampleRows.Overview, $_.SampleRows.Todo, $_.SampleRows.Links, [double]$_.StartupTotalMs })
Write-Output ("SampleRows(总览/待办/书签) 与 StartupTotalMs: " + ($srSummary -join ' | '))

function Write-FirstClickTable($RunList, [string]$Title) {
    if (-not $RunList -or $RunList.Count -eq 0) { return }
    Write-Output ''
    Write-Output ("==================== 2. 首次点击各导航按钮分阶段耗时 [{0}] (ms, 均值) ====================" -f $Title)
    $fFmt = '{0,-14} {1,8} {2,9} {3,8} {4,9} {5,9} {6,8} {7,9}'
    Write-Output ($fFmt -f '导航按钮', '模块加载', 'XAML解析', '挂载定位', '页面Init', '切页刷新', '渲染首帧', '总耗时')
    Write-Output ('-' * 84)
    $labels = [ordered]@{
        Nand     = 'NAND 计时'
        Bake     = 'Bake 取样'
        UsedBlocks = 'Block 清单'
        Todo     = '待办'
        Schedule = '项目排期'
        Dppm     = 'DPPM 计算'
        Usage    = 'AI 用量'
        Links    = '常用网址'
        Settings = '设置'
    }
    foreach ($k in $labels.Keys) {
        $m = Get-MeanField $RunList 'FirstClick' $k 'ModuleLoadMs'
        $x = Get-MeanField $RunList 'FirstClick' $k 'XamlLoadMs'
        $f = Get-MeanField $RunList 'FirstClick' $k 'MountFindMs'
        $i = Get-MeanField $RunList 'FirstClick' $k 'InitFuncMs'
        $s = Get-MeanField $RunList 'FirstClick' $k 'ShowRefreshMs'
        $r = Get-MeanField $RunList 'FirstClick' $k 'FirstFrameMs'
        $t = Get-MeanField $RunList 'FirstClick' $k 'TotalMs'
        Write-Output ($fFmt -f $labels[$k], $m, $x, $f, $i, $s, $r, $t)
    }
}

Write-FirstClickTable $swRuns 'SoftwareOnly 现行'
Write-FirstClickTable $hwRuns 'Default 硬件'

Write-Output ''
Write-Output ("==================== 3. 二次复访各导航按钮 (ms: P50 / P95 / Max, 预热3 + N={0}) ====================" -f $HotSamples)
$rFmt = '{0,-22} {1,24} {2,24}'
Write-Output ($rFmt -f '导航按钮 (复访)', 'SoftwareOnly', 'Default (硬件)')
Write-Output ('-' * 74)
foreach ($pair in @(
        @('总览 (Overview)', 'Overview'),
        @('NAND 计时', 'Nand'),
        @('Bake 取样', 'Bake'),
        @('Block 清单', 'UsedBlocks'),
        @('待办 (Todo)', 'Todo'),
        @('项目排期', 'Schedule'),
        @('DPPM 计算', 'Dppm'),
        @('AI 用量 (Usage)', 'Usage'),
        @('常用网址 (Links)', 'Links'),
        @('设置 (Settings)', 'Settings')
    )) {
    Write-Output ($rFmt -f $pair[0], (Get-PooledStats $swRuns 'Revisit' $pair[1]), (Get-PooledStats $hwRuns 'Revisit' $pair[1]))
}

Write-Output ''
Write-Output '==================== 4. 常用页内按钮点击 (ms: P50 / P95 / Max) ===================='
Write-Output ($rFmt -f '按钮操作', 'SoftwareOnly', 'Default (硬件)')
Write-Output ('-' * 74)
foreach ($pair in @(
        @('待办筛选 (All<->Today)', 'TodoFilterClick'),
        @('待办单行勾选 (30条)', 'TodoSingleCheckToggle'),
        @('待办排序切换 (星级<->截止)', 'TodoSortPriorityFlip'),
        @('总览整表刷新 (30条)', 'OverviewRefresh'),
        @('点「新建待办」开弹窗', 'OpenNewTaskDialog'),
        @('点「新增网址」开弹窗', 'OpenNewLinkDialog'),
        @('点「深色/浅色主题」(8页)', 'SwitchThemeAll8Loaded'),
        @('点「收起/展开导航栏」', 'ToggleSidebar')
    )) {
    Write-Output ($rFmt -f $pair[0], (Get-PooledStats $swRuns 'Actions' $pair[1]), (Get-PooledStats $hwRuns 'Actions' $pair[1]))
}

Write-Output ''
Write-Output '==================== 摘要 JSON (方便直接贴回) ===================='
$compactRuns = @($runs | ForEach-Object {
    $revC = [ordered]@{}
    foreach ($p in $_.Revisit.PSObject.Properties) {
        $v = $p.Value; $revC[$p.Name] = [ordered]@{ N = $v.N; P50 = $v.P50; P95 = $v.P95; Max = $v.Max }
    }
    $actC = [ordered]@{}
    foreach ($p in $_.Actions.PSObject.Properties) {
        $v = $p.Value; $actC[$p.Name] = [ordered]@{ N = $v.N; P50 = $v.P50; P95 = $v.P95; Max = $v.Max }
    }
    [ordered]@{
        RunIndex                 = $_.RunIndex
        RenderMode               = $_.RenderMode
        OS                       = $_.OS
        IsRemoteSession          = $_.IsRemoteSession
        ScreenLogical            = $_.ScreenLogical
        DpiScale                 = $_.DpiScale
        WpfRenderTier            = $_.WpfRenderTier
        RenderingLeakFree        = $_.RenderingLeakFree
        RenderingLeakCheckCounts = $_.RenderingLeakCheckCounts
        WaitFrameTimeouts        = $_.WaitFrameTimeouts
        Startup                  = $_.Startup
        StartupTotalMs           = $_.StartupTotalMs
        SampleRows               = $_.SampleRows
        IdlePreparationMs        = $_.IdlePreparationMs
        FirstClick               = $_.FirstClick
        Revisit                  = $revC
        Actions                  = $actC
    }
})
Write-Output ($compactRuns | ConvertTo-Json -Depth 7 -Compress)
