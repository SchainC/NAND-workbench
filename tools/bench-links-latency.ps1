# 书签页延迟诊断脚本（只读，不触碰仓库 data\，全部使用隔离临时目录与固定合成样本）
# 说明：
#   1. 修复 CompositionTarget.Rendering 退订泄漏：所有订阅在 PushFrame 外层 finally 退订，并内置防泄漏自检。
#   2. 消除冷热顺序偏差：默认采用 ABBA 4 轮独立 STA 子进程交替测试（SoftwareOnly / Default / Default / SoftwareOnly）。
#   3. 使用真实 MainWindow.xaml 宿主与固定 30 条 / 4 组合成样本，热操作预热 5 次后采样 50 次，输出 P50 / P95 / Max。
#   4. 拆分弹窗的 XAML 解析、AllowsTransparency 与 DropShadowEffect 三重开销。
#   5. 注意：CompositionTarget.Rendering 为渲染前帧回调（Pre-Render），不等同于物理显示器扫描上屏时间。
param(
    [string]$Repo = '',
    [ValidateSet('All', 'SoftwareOnly', 'Default')]
    [string]$RenderMode = 'All',
    [ValidateSet('ABBA', 'BAAB', 'AB', 'BA')]
    [string]$Order = 'ABBA',
    [int]$HotSamples = 50,
    [int]$DialogOpenSamples = 10,
    [int]$SaveSamples = 15,
    [switch]$Quick,
    [switch]$Worker
)

$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path) }
$Repo = [System.IO.Path]::GetFullPath($Repo)

if ($Quick) {
    if (-not $PSBoundParameters.ContainsKey('HotSamples')) { $HotSamples = 15 }
    if (-not $PSBoundParameters.ContainsKey('DialogOpenSamples')) { $DialogOpenSamples = 5 }
    if (-not $PSBoundParameters.ContainsKey('SaveSamples')) { $SaveSamples = 6 }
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

function New-SyntheticItems([int]$Count = 30, [int]$GroupCount = 4) {
    $list = New-Object 'System.Collections.Generic.List[Workbench.Links.LinkItem]'
    $groupNames = @('核心系统', '工程测试', 'AI 工具', '文档看板', '日常常用', '研发平台')
    for ($i = 0; $i -lt $Count; $i++) {
        $gIdx = $i % $GroupCount
        $it = New-Object Workbench.Links.LinkItem
        $it.Id = ('bench-{0:D3}' -f $i)
        $it.Name = "测试书签 服务$($i % 6) #$i"
        $it.Url = "https://service-$($i % 6).internal.local/dashboard/item/$i"
        $it.Group = $groupNames[$gIdx]
        $it.Note = "合成测试备注：第 $($gIdx + 1) 组 / 编号 $i"
        $it.SortOrder = $i
        $list.Add($it)
    }
    return ,$list
}

function Invoke-WorkerBenchmark([string]$RepoRoot, [string]$Mode, [int]$HotN, [int]$DlgOpenN, [int]$SaveN) {
    try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch { }
    Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
    if ($Mode -eq 'SoftwareOnly') {
        [System.Windows.Media.RenderOptions]::ProcessRenderMode = [System.Windows.Interop.RenderMode]::SoftwareOnly
    } else {
        [System.Windows.Media.RenderOptions]::ProcessRenderMode = [System.Windows.Interop.RenderMode]::Default
    }

    $wpfDir = Join-Path $RepoRoot 'app\wpf'
    $isolatedDir = Join-Path $env:TEMP ('wb_links_bench_' + [Guid]::NewGuid().ToString('N'))
    [void][System.IO.Directory]::CreateDirectory($isolatedDir)

    $script:WpfDir = $wpfDir
    $script:StateDir = $isolatedDir
    $script:Ui = @{}
    $script:PagesLoaded = @{}
    $script:Window = $null
    $script:BenchTimeouts = 0

    function script:Get-Brush([string]$Key) {
        $b = $null
        if ($script:Window) { $b = $script:Window.TryFindResource($Key) }
        if ($null -eq $b -and [System.Windows.Application]::Current) { $b = [System.Windows.Application]::Current.TryFindResource($Key) }
        if ($null -ne $b) { return $b }
        return [System.Windows.Media.Brushes]::Transparent
    }

    function script:Invoke-WaitRenderFrame {
        param([int]$TimeoutMs = 2000)
        $state = @{ Done = $false; TimedOut = $false; CallCount = 0 }
        $frame = New-Object System.Windows.Threading.DispatcherFrame
        $timer = New-Object System.Windows.Threading.DispatcherTimer
        $timer.Interval = [TimeSpan]::FromMilliseconds($TimeoutMs)

        $onTick = [EventHandler] {
            param($s, $e)
            if (-not $state.Done) {
                $state.Done = $true
                $state.TimedOut = $true
                $frame.Continue = $false
            }
        }.GetNewClosure()

        $onRender = [EventHandler] {
            param($s, $e)
            $state.CallCount++
            if (-not $state.Done) {
                $state.Done = $true
                $frame.Continue = $false
            }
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

    $win = $null
    try {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $t0 = $sw.Elapsed.TotalMilliseconds
        . (Join-Path $wpfDir 'WpfResources.ps1')
        Initialize-WbAppResources -WpfDir $wpfDir -Theme 'Light'
        $tAppResourcesXaml = $sw.Elapsed.TotalMilliseconds - $t0

        $pc = New-Object System.Windows.Markup.ParserContext
        $pc.BaseUri = [Uri]::new(($wpfDir + '\'), [UriKind]::Absolute)

        # 1. 加载真实 MainWindow.xaml 并准备隔离的 30 条 / 4 组 links.json
        $t0 = $sw.Elapsed.TotalMilliseconds
        $fsMain = [System.IO.File]::OpenRead((Join-Path $wpfDir 'MainWindow.xaml'))
        try { $win = [System.Windows.Markup.XamlReader]::Load($fsMain, $pc) } finally { $fsMain.Dispose() }
        $tMainWindowXaml = $sw.Elapsed.TotalMilliseconds - $t0

        $win.Title = "书签延迟诊断 ($Mode) - 自动运行中"
        $win.Width = 1320
        $win.Height = 860
        $win.WindowStartupLocation = 'CenterScreen'
        $win.ShowInTaskbar = $false

        Apply-WbAppTheme -Theme 'Light'
        $script:Window = $win

        $pageOverview = $win.FindName('PageOverview')
        $pageLinksHost = $win.FindName('PageLinks')
        if ($null -eq $pageOverview -or $null -eq $pageLinksHost) {
            throw 'MainWindow.xaml 缺少 PageOverview 或 PageLinks 占位容器。'
        }

        # 先显示真实主壳（总览页），验证 Rendering 退订无泄漏
        $t0 = $sw.Elapsed.TotalMilliseconds
        $win.Show()
        $null = Invoke-WaitRenderFrame 3000
        $tMainFirstFrame = $sw.Elapsed.TotalMilliseconds - $t0

        # 自检：连续等 5 帧，确认每次的 handler 只触发 1 次（无退订泄漏）
        $probeStates = @()
        for ($p = 0; $p -lt 5; $p++) {
            $probeStates += (Invoke-WaitRenderFrame 2000)
        }
        $leakCheckCounts = @($probeStates | ForEach-Object { [int]$_.CallCount })
        $leakFree = $true
        foreach ($c in $leakCheckCounts) { if ($c -ne 1) { $leakFree = $false } }

        # 读取真实 DPI 与渲染等级
        $dpiScaleX = 1.0
        $dpiScaleY = 1.0
        $hs = [System.Windows.Interop.HwndSource]::FromVisual($win)
        if ($hs -and $hs.CompositionTarget) {
            $m = $hs.CompositionTarget.TransformToDevice
            $dpiScaleX = [Math]::Round($m.M11, 2)
            $dpiScaleY = [Math]::Round($m.M22, 2)
        }
        $renderTier = ([System.Windows.Media.RenderCapability]::Tier -shr 16)

        # 2. 写入隔离测试数据（30 条 / 4 组），随后测量冷加载与首次切到书签页全链路
        $t0 = $sw.Elapsed.TotalMilliseconds
        Add-Type -Path (Join-Path $RepoRoot 'app\lib\Workbench.Links.dll')
        $tAddType = $sw.Elapsed.TotalMilliseconds - $t0

        $seedStore = New-Object Workbench.Links.LinkStore($isolatedDir)
        $seedItems = New-SyntheticItems 30 4
        $seedStore.Save($seedItems)

        $t0 = $sw.Elapsed.TotalMilliseconds
        $coldItems = $seedStore.Load()
        $tStoreCold = $sw.Elapsed.TotalMilliseconds - $t0

        # 预热 + 50 次测量 C# 纯读取与分组
        for ($w = 0; $w -lt 5; $w++) {
            $null = $seedStore.Load()
            $null = $seedStore.BuildGroups($coldItems, '')
        }
        $csLoadSamples = New-Object 'System.Collections.Generic.List[double]'
        $csGroupSamples = New-Object 'System.Collections.Generic.List[double]'
        for ($i = 0; $i -lt $HotN; $i++) {
            $t0 = $sw.Elapsed.TotalMilliseconds
            $null = $seedStore.Load()
            $csLoadSamples.Add($sw.Elapsed.TotalMilliseconds - $t0)

            $t0 = $sw.Elapsed.TotalMilliseconds
            $null = $seedStore.BuildGroups($coldItems, '测试')
            $csGroupSamples.Add($sw.Elapsed.TotalMilliseconds - $t0)
        }

        # 3. 模拟主壳首次切到「常用网址」全链路（Ensure-PageLoaded + Show-Page + Pre-Render 帧）
        $tFirstVisitStart = $sw.Elapsed.TotalMilliseconds

        $t0 = $sw.Elapsed.TotalMilliseconds
        . (Join-Path $wpfDir 'LinksSupport.ps1')
        $tDotSource = $sw.Elapsed.TotalMilliseconds - $t0

        $t0 = $sw.Elapsed.TotalMilliseconds
        $fsPage = [System.IO.File]::OpenRead((Join-Path $wpfDir 'PageLinks.xaml'))
        try { $pageRoot = [System.Windows.Markup.XamlReader]::Load($fsPage, $pc) } finally { $fsPage.Dispose() }
        [void]$pageLinksHost.Children.Add($pageRoot)
        $tPageLinksXaml = $sw.Elapsed.TotalMilliseconds - $t0

        $t0 = $sw.Elapsed.TotalMilliseconds
        Initialize-WbLinksSupport -Root $pageRoot
        $script:Links.SearchDebounceEnabled = $false
        $script:PagesLoaded['Links'] = $true
        $tInitLinksSupport = $sw.Elapsed.TotalMilliseconds - $t0

        $t0 = $sw.Elapsed.TotalMilliseconds
        $pageOverview.Visibility = 'Collapsed'
        $pageLinksHost.Visibility = 'Visible'
        $null = Invoke-WaitRenderFrame 3000
        $tLinksFirstFrame = $sw.Elapsed.TotalMilliseconds - $t0
        $tFirstVisitTotal = $sw.Elapsed.TotalMilliseconds - $tFirstVisitStart

        # 4. 复访切页（Overview <-> Links，预热 5 次 + HotN 次）
        for ($w = 0; $w -lt 5; $w++) {
            $pageLinksHost.Visibility = 'Collapsed'; $pageOverview.Visibility = 'Visible'
            $null = Invoke-WaitRenderFrame 2000
            $pageOverview.Visibility = 'Collapsed'; $pageLinksHost.Visibility = 'Visible'
            $null = Invoke-WaitRenderFrame 2000
        }
        $revisitSamples = New-Object 'System.Collections.Generic.List[double]'
        for ($i = 0; $i -lt $HotN; $i++) {
            $pageLinksHost.Visibility = 'Collapsed'; $pageOverview.Visibility = 'Visible'
            $null = Invoke-WaitRenderFrame 2000
            $t0 = $sw.Elapsed.TotalMilliseconds
            $pageOverview.Visibility = 'Collapsed'; $pageLinksHost.Visibility = 'Visible'
            $null = Invoke-WaitRenderFrame 2000
            $revisitSamples.Add($sw.Elapsed.TotalMilliseconds - $t0)
        }

        # 5. 搜索 30 条满载重建（偶数次预热 6 次后交替 '' <-> '测试'，两者均命中全部 30 条，过滤态变化导致真实换源）
        for ($w = 0; $w -lt 6; $w++) {
            $script:Links.Ui.Search.Text = $(if ($w % 2 -eq 0) { '测试' } else { '' })
            $null = Invoke-WaitRenderFrame 2000
        }
        $searchFullSamples = New-Object 'System.Collections.Generic.List[double]'
        $searchFullSwaps = 0
        for ($i = 0; $i -lt $HotN; $i++) {
            $srcPrev = $script:Links.Ui.ColumnsHost.ItemsSource
            $q = $(if ($i % 2 -eq 0) { '测试' } else { '' })
            $t0 = $sw.Elapsed.TotalMilliseconds
            $script:Links.Ui.Search.Text = $q
            $null = Invoke-WaitRenderFrame 2000
            $searchFullSamples.Add($sw.Elapsed.TotalMilliseconds - $t0)
            if (-not [object]::ReferenceEquals($script:Links.Ui.ColumnsHost.ItemsSource, $srcPrev)) { $searchFullSwaps++ }
        }

        # 6. 搜索过滤切换（偶数次预热 6 次后交替 '服务1' <-> '服务2'，均命中 5 条）
        for ($w = 0; $w -lt 6; $w++) {
            $script:Links.Ui.Search.Text = $(if ($w % 2 -eq 0) { '服务1' } else { '服务2' })
            $null = Invoke-WaitRenderFrame 2000
        }
        $searchFilterSamples = New-Object 'System.Collections.Generic.List[double]'
        $searchFilterSwaps = 0
        for ($i = 0; $i -lt $HotN; $i++) {
            $srcPrev = $script:Links.Ui.ColumnsHost.ItemsSource
            $q = $(if ($i % 2 -eq 0) { '服务1' } else { '服务2' })
            $t0 = $sw.Elapsed.TotalMilliseconds
            $script:Links.Ui.Search.Text = $q
            $null = Invoke-WaitRenderFrame 2000
            $searchFilterSamples.Add($sw.Elapsed.TotalMilliseconds - $t0)
            if (-not [object]::ReferenceEquals($script:Links.Ui.ColumnsHost.ItemsSource, $srcPrev)) { $searchFilterSwaps++ }
        }

        # 6b. 非空等价查询短路（交替 '核心系统' <-> '核心'，均命中同 8 条且过滤位均为 true，预期 0 换源）
        for ($w = 0; $w -lt 6; $w++) {
            $script:Links.Ui.Search.Text = $(if ($w % 2 -eq 0) { '核心系统' } else { '核心' })
            $null = Invoke-WaitRenderFrame 2000
        }
        $searchEquivSamples = New-Object 'System.Collections.Generic.List[double]'
        $searchEquivSwaps = 0
        for ($i = 0; $i -lt $HotN; $i++) {
            $srcPrev = $script:Links.Ui.ColumnsHost.ItemsSource
            $q = $(if ($i % 2 -eq 0) { '核心系统' } else { '核心' })
            $t0 = $sw.Elapsed.TotalMilliseconds
            $script:Links.Ui.Search.Text = $q
            $null = Invoke-WaitRenderFrame 2000
            $searchEquivSamples.Add($sw.Elapsed.TotalMilliseconds - $t0)
            if (-not [object]::ReferenceEquals($script:Links.Ui.ColumnsHost.ItemsSource, $srcPrev)) { $searchEquivSwaps++ }
        }

        # 恢复无搜索态（30 条）
        $script:Links.Ui.Search.Text = ''
        $null = Invoke-WaitRenderFrame 2000

        # 7. 行高亮激活 / 撤销（预热 6 次 + HotN 次，通过 DataTemplate 的 LinkRowView.IsContextMenuActive 触发样式与操作区切换，非鼠标命中悬停）
        function Get-LinkRowViewsFromVisual($RootEl) {
            $found = New-Object 'System.Collections.Generic.List[Workbench.Links.LinkRowView]'
            $q = New-Object System.Collections.Generic.Queue[object]
            $q.Enqueue($RootEl)
            while ($q.Count -gt 0) {
                $cur = $q.Dequeue()
                if ($cur -isnot [System.Windows.Media.Visual] -and $cur -isnot [System.Windows.Media.Media3D.Visual3D]) { continue }
                if ($cur -is [System.Windows.Controls.Border] -and $cur.Name -eq 'LinkRowCard' -and $cur.DataContext -is [Workbench.Links.LinkRowView]) {
                    $found.Add([Workbench.Links.LinkRowView]$cur.DataContext)
                }
                $cnt = [System.Windows.Media.VisualTreeHelper]::GetChildrenCount($cur)
                for ($ci = 0; $ci -lt $cnt; $ci++) { $q.Enqueue([System.Windows.Media.VisualTreeHelper]::GetChild($cur, $ci)) }
            }
            return ,$found
        }
        $rows = Get-LinkRowViewsFromVisual $script:Links.Ui.ColumnsHost
        if ($rows.Count -eq 0) { throw '未找到书签行 LinkRowCard 元素，无法执行悬停测量。' }

        for ($w = 0; $w -lt 6; $w++) {
            $rv = $rows[$w % $rows.Count]
            $rv.IsContextMenuActive = $true
            $null = Invoke-WaitRenderFrame 2000
            $rv.IsContextMenuActive = $false
            $null = Invoke-WaitRenderFrame 2000
        }
        $hoverEnterSamples = New-Object 'System.Collections.Generic.List[double]'
        $hoverLeaveSamples = New-Object 'System.Collections.Generic.List[double]'
        for ($i = 0; $i -lt $HotN; $i++) {
            $rv = $rows[$i % $rows.Count]
            $t0 = $sw.Elapsed.TotalMilliseconds
            $rv.IsContextMenuActive = $true
            $null = Invoke-WaitRenderFrame 2000
            $hoverEnterSamples.Add($sw.Elapsed.TotalMilliseconds - $t0)

            $t0 = $sw.Elapsed.TotalMilliseconds
            $rv.IsContextMenuActive = $false
            $null = Invoke-WaitRenderFrame 2000
            $hoverLeaveSamples.Add($sw.Elapsed.TotalMilliseconds - $t0)
        }

        # 8. 检测 SizeChanged 在少数组（2 组）微调窗口宽度时是否误触发整页重建
        $script:Links.Ui.Search.Text = '核心系统'
        $null = Invoke-WaitRenderFrame 2000
        $srcBefore = $script:Links.Ui.ColumnsHost.ItemsSource
        $win.Width = 1324
        $null = Invoke-WaitRenderFrame 2000
        $srcAfter = $script:Links.Ui.ColumnsHost.ItemsSource
        $sizeChangedSpuriousRebuild = ($null -ne $srcBefore -and -not [object]::ReferenceEquals($srcBefore, $srcAfter))
        $win.Width = 1320
        $script:Links.Ui.Search.Text = ''
        $null = Invoke-WaitRenderFrame 2000

        # 8b. 真实跨列重排 Resize（宽度 1320 [3列] <-> 860 [2列]）
        $resizeSamples = New-Object 'System.Collections.Generic.List[double]'
        $resizeSwaps = 0
        $resizeN = [Math]::Min($HotN, 20)
        for ($w = 0; $w -lt 4; $w++) {
            $win.Width = $(if ($w % 2 -eq 0) { 860 } else { 1320 })
            $null = Invoke-WaitRenderFrame 2000
        }
        for ($i = 0; $i -lt $resizeN; $i++) {
            $srcPrev = $script:Links.Ui.ColumnsHost.ItemsSource
            $targetW = $(if ($i % 2 -eq 0) { 860 } else { 1320 })
            $t0 = $sw.Elapsed.TotalMilliseconds
            $win.Width = $targetW
            $null = Invoke-WaitRenderFrame 2000
            $resizeSamples.Add($sw.Elapsed.TotalMilliseconds - $t0)
            if (-not [object]::ReferenceEquals($script:Links.Ui.ColumnsHost.ItemsSource, $srcPrev)) { $resizeSwaps++ }
        }
        $win.Width = 1320
        $null = Invoke-WaitRenderFrame 2000

        # 9. 保存后完整链路：Upsert 落盘 + Reload-WbLinksFromStore + Pre-Render 帧
        $editTarget = $script:Links.Items[0].Clone()
        for ($w = 0; $w -lt 2; $w++) {
            $editTarget.Note = "预热修改 $w"
            [void]$script:Links.Store.Upsert($editTarget)
            Reload-WbLinksFromStore
            $null = Invoke-WaitRenderFrame 2000
        }
        $upsertOnlySamples = New-Object 'System.Collections.Generic.List[double]'
        $saveReloadSamples = New-Object 'System.Collections.Generic.List[double]'
        for ($i = 0; $i -lt $SaveN; $i++) {
            $editTarget.Note = "保存修改 #$i"
            $tStart = $sw.Elapsed.TotalMilliseconds
            [void]$script:Links.Store.Upsert($editTarget)
            $tAfterSave = $sw.Elapsed.TotalMilliseconds
            Reload-WbLinksFromStore
            $null = Invoke-WaitRenderFrame 2000
            $tEnd = $sw.Elapsed.TotalMilliseconds
            $upsertOnlySamples.Add($tAfterSave - $tStart)
            $saveReloadSamples.Add($tEnd - $tStart)
        }

        # 10. 弹窗三组对照：单独拆出 DialogLink.xaml 解析、AllowsTransparency、DropShadowEffect
        $dlgXamlSamples = New-Object 'System.Collections.Generic.List[double]'
        for ($w = 0; $w -lt 2; $w++) {
            $fsTmp = [System.IO.File]::OpenRead((Join-Path $wpfDir 'dialogs\DialogLink.xaml'))
            try { $null = [System.Windows.Markup.XamlReader]::Load($fsTmp, $pc) } finally { $fsTmp.Dispose() }
        }
        for ($i = 0; $i -lt $DlgOpenN; $i++) {
            $t0 = $sw.Elapsed.TotalMilliseconds
            $fsTmp = [System.IO.File]::OpenRead((Join-Path $wpfDir 'dialogs\DialogLink.xaml'))
            try { $null = [System.Windows.Markup.XamlReader]::Load($fsTmp, $pc) } finally { $fsTmp.Dispose() }
            $dlgXamlSamples.Add($sw.Elapsed.TotalMilliseconds - $t0)
        }

        $measureDialogVariant = {
            param([bool]$AllowTrans, [bool]$KeepShadow)
            $openSamples = New-Object 'System.Collections.Generic.List[double]'
            $paintSamples = New-Object 'System.Collections.Generic.List[double]'
            $totalRuns = 2 + $DlgOpenN
            for ($k = 0; $k -lt $totalRuns; $k++) {
                $fsDlg = [System.IO.File]::OpenRead((Join-Path $wpfDir 'dialogs\DialogLink.xaml'))
                try { $panel = [System.Windows.Markup.XamlReader]::Load($fsDlg, $pc) } finally { $fsDlg.Dispose() }
                if ($null -eq $panel -or $panel.Name -ne 'LinkDialogPanel') { throw '未加载 LinkDialogPanel' }
                if ($KeepShadow) {
                    $shadow = New-Object System.Windows.Media.Effects.DropShadowEffect
                    $shadow.Color = [System.Windows.Media.Colors]::Black
                    $shadow.BlurRadius = 18
                    $shadow.ShadowDepth = 5
                    $shadow.Opacity = 0.22
                    $panel.Effect = $shadow
                } else { $panel.Effect = $null }

                # 只测建窗 + Show + 首帧（XAML 解析已单列，便于精确拆分）
                $t0 = $sw.Elapsed.TotalMilliseconds
                $dwin = New-Object System.Windows.Window
                $dwin.Title = '新增网址'
                $dwin.SizeToContent = 'WidthAndHeight'
                $dwin.ResizeMode = 'NoResize'
                $dwin.WindowStartupLocation = 'CenterOwner'
                $dwin.ShowInTaskbar = $false
                $dwin.Owner = $win
                $dwin.WindowStyle = 'None'
                $dwin.AllowsTransparency = $AllowTrans
                if ($AllowTrans) { $dwin.Background = [System.Windows.Media.Brushes]::Transparent }
                else { $dwin.Background = Get-Brush 'Brush.Canvas' }
                $dwin.Content = $panel
                $dwin.Show()
                $null = Invoke-WaitRenderFrame 2000
                $openElapsed = $sw.Elapsed.TotalMilliseconds - $t0
                if ($k -ge 2) { $openSamples.Add($openElapsed) }

                # 在最后一次打开的弹窗中做预热 5 次 + HotN 次交互重绘
                if ($k -eq ($totalRuns - 1)) {
                    $nameBox = $panel.FindName('LinkNameInput')
                    $errText = $panel.FindName('LinkError')
                    for ($pw = 0; $pw -lt 5; $pw++) {
                        $nameBox.Text = "预热输入_$pw"
                        $errText.Text = $(if ($pw % 2 -eq 0) { '校验提示文本测试' } else { '' })
                        $null = Invoke-WaitRenderFrame 2000
                    }
                    for ($p = 0; $p -lt $HotN; $p++) {
                        $t1 = $sw.Elapsed.TotalMilliseconds
                        $nameBox.Text = "交互输入_$p"
                        $errText.Text = $(if ($p % 2 -eq 0) { '校验提示文本测试' } else { '' })
                        $null = Invoke-WaitRenderFrame 2000
                        $paintSamples.Add($sw.Elapsed.TotalMilliseconds - $t1)
                    }
                }
                $dwin.Close()
            }
            return [ordered]@{
                Open  = Get-Stats $openSamples.ToArray() -IncludeRaw
                Paint = Get-Stats $paintSamples.ToArray() -IncludeRaw
            }
        }

        $dlgShadowTrans = & $measureDialogVariant $true $true
        $dlgTransOnly = & $measureDialogVariant $true $false
        $dlgOpaquePlain = & $measureDialogVariant $false $false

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
            RenderMode                 = $Mode
            OS                         = $osCaption
            IsRemoteSession            = [bool][System.Windows.SystemParameters]::IsRemoteSession
            ScreenLogical              = "$([int][System.Windows.SystemParameters]::PrimaryScreenWidth)x$([int][System.Windows.SystemParameters]::PrimaryScreenHeight)"
            DpiScale                   = "${dpiScaleX}x (${dpiScaleY}y)"
            WpfRenderTier              = $renderTier
            Dataset                    = '30 items / 4 groups (isolated temp)'
            RenderingLeakFree          = $leakFree
            RenderingLeakCheckCounts   = ($leakCheckCounts -join ',')
            WaitFrameTimeouts          = $script:BenchTimeouts
            SizeChangedSpuriousRebuild = $sizeChangedSpuriousRebuild
            SourceSwapCount            = [ordered]@{
                Search30Full            = $searchFullSwaps
                Search30Filter          = $searchFilterSwaps
                SearchEquivShortCircuit = $searchEquivSwaps
                ResizeActualColChange   = $resizeSwaps
            }
            Cold                       = [ordered]@{
                AppResourcesXamlMs = [Math]::Round($tAppResourcesXaml, 2)
                MainWindowXamlMs   = [Math]::Round($tMainWindowXaml, 2)
                MainFirstFrameMs   = [Math]::Round($tMainFirstFrame, 2)
                AddTypeDllMs       = [Math]::Round($tAddType, 2)
                StoreColdLoadMs    = [Math]::Round($tStoreCold, 2)
                DotSourceMs        = [Math]::Round($tDotSource, 2)
                PageLinksXamlMs    = [Math]::Round($tPageLinksXaml, 2)
                InitLinksSupportMs = [Math]::Round($tInitLinksSupport, 2)
                LinksFirstFrameMs  = [Math]::Round($tLinksFirstFrame, 2)
                FirstVisitTotalMs  = [Math]::Round($tFirstVisitTotal, 2)
            }
            Hot                        = [ordered]@{
                CSharpLoad        = Get-Stats $csLoadSamples.ToArray() -IncludeRaw
                CSharpBuildGroups = Get-Stats $csGroupSamples.ToArray() -IncludeRaw
                RevisitPage       = Get-Stats $revisitSamples.ToArray() -IncludeRaw
                Search30Full        = Get-Stats $searchFullSamples.ToArray() -IncludeRaw
                Search30Filter      = Get-Stats $searchFilterSamples.ToArray() -IncludeRaw
                SearchEquivShortCircuit = Get-Stats $searchEquivSamples.ToArray() -IncludeRaw
                ResizeActualColChange   = Get-Stats $resizeSamples.ToArray() -IncludeRaw
                HoverEnter          = Get-Stats $hoverEnterSamples.ToArray() -IncludeRaw
                HoverLeave        = Get-Stats $hoverLeaveSamples.ToArray() -IncludeRaw
                UpsertOnly        = Get-Stats $upsertOnlySamples.ToArray() -IncludeRaw
                SaveAndReload     = Get-Stats $saveReloadSamples.ToArray() -IncludeRaw
                DialogsXamlParse  = Get-Stats $dlgXamlSamples.ToArray() -IncludeRaw
                DlgShadowTransOpen  = $dlgShadowTrans.Open
                DlgShadowTransPaint = $dlgShadowTrans.Paint
                DlgTransOnlyOpen    = $dlgTransOnly.Open
                DlgTransOnlyPaint   = $dlgTransOnly.Paint
                DlgOpaquePlainOpen  = $dlgOpaquePlain.Open
                DlgOpaquePlainPaint = $dlgOpaquePlain.Paint
            }
        }
        Write-Output ('BENCH_JSON:' + ($result | ConvertTo-Json -Depth 6 -Compress))
    } finally {
        if ($null -ne $win) { try { $win.Close() } catch { } }
        Remove-Item -LiteralPath $isolatedDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($Worker) {
    $m = $(if ($RenderMode -eq 'Default') { 'Default' } else { 'SoftwareOnly' })
    Invoke-WorkerBenchmark -RepoRoot $Repo -Mode $m -HotN $HotSamples -DlgOpenN $DialogOpenSamples -SaveN $SaveSamples
    exit 0
}

function Invoke-ModeSubprocess([string]$Mode) {
    $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $scriptPath = $MyInvocation.PSCommandPath
    if (-not $scriptPath) { $scriptPath = $PSCommandPath }
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $psExe
    $psi.Arguments = "-NoProfile -STA -ExecutionPolicy Bypass -File `"$scriptPath`" -Repo `"$Repo`" -RenderMode $Mode -HotSamples $HotSamples -DialogOpenSamples $DialogOpenSamples -SaveSamples $SaveSamples -Worker"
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
    $line = ($out -split "`r?`n" | Where-Object { $_ -like 'BENCH_JSON:*' } | Select-Object -Last 1)
    if (-not $line) { throw "未拿到 $Mode 诊断输出：`r`n$out`r`n$err" }
    return ($line.Substring(11) | ConvertFrom-Json)
}

function Format-PairStats($RunList, [string]$MetricName) {
    if (-not $RunList -or $RunList.Count -eq 0) { return '-' }
    $pooled = New-Object 'System.Collections.Generic.List[double]'
    foreach ($run in $RunList) {
        $samples = $run.Hot.$MetricName.Samples
        if ($samples) {
            foreach ($v in $samples) { $pooled.Add([double]$v) }
        }
    }
    if ($pooled.Count -eq 0) { return '-' }
    $st = Get-Stats $pooled.ToArray()
    return ("{0:F1} / {1:F1} / {2:F1}" -f $st.P50, $st.P95, $st.Max)
}

function Format-ColdRuns($RunList, [string]$MetricName) {
    if (-not $RunList -or $RunList.Count -eq 0) { return '-' }
    $vals = @($RunList | ForEach-Object { "{0:F1}" -f [double]$_.Cold.$MetricName })
    return ($vals -join ' | ')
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

Write-Output ("正在运行书签页交替延迟诊断（顺序: {0}，热采样 N={1}，完全隔离样本，不修改仓库 data\）..." -f ($schedule -join ' -> '), $HotSamples)
Write-Output '提示：期间会短暂弹出真实主壳测试窗口，请勿移动窗口或点击弹窗。'

$runs = @()
for ($idx = 0; $idx -lt $schedule.Count; $idx++) {
    $m = $schedule[$idx]
    Write-Output ("  [{0}/{1}] 运行 {2} ..." -f ($idx + 1), $schedule.Count, $m)
    $r = Invoke-ModeSubprocess -Mode $m
    $r | Add-Member -NotePropertyName 'RunIndex' -NotePropertyValue ($idx + 1)
    $runs += $r
}

$first = $runs[0]
$swRuns = @($runs | Where-Object { $_.RenderMode -eq 'SoftwareOnly' })
$hwRuns = @($runs | Where-Object { $_.RenderMode -eq 'Default' })
$allLeakFree = (@($runs | Where-Object { -not $_.RenderingLeakFree }).Count -eq 0)
$totalTimeouts = 0
foreach ($r in $runs) { $totalTimeouts += [int]$r.WaitFrameTimeouts }
$anySpuriousResize = (@($runs | Where-Object { $_.SizeChangedSpuriousRebuild }).Count -gt 0)

Write-Output ''
Write-Output '==================== 环境与自检 ===================='
Write-Output ("系统          : {0}  |  RDP会话: {1}" -f $first.OS, $first.IsRemoteSession)
Write-Output ("显示          : 逻辑 {0}  |  DPI {1}  |  WPF Tier: {2}" -f $first.ScreenLogical, $first.DpiScale, $first.WpfRenderTier)
Write-Output ("样本与顺序    : {0}  |  顺序: {1}" -f $first.Dataset, ($schedule -join ' -> '))
Write-Output ("退订自检      : LeakFree={0} (各轮5次回调计数: {1})  |  总超时次数: {2}" -f $allLeakFree, (($runs | ForEach-Object { $_.RenderingLeakCheckCounts }) -join '; '), $totalTimeouts)
Write-Output ("少数组Resize  : SizeChanged 误触发整页重建 = {0}" -f $anySpuriousResize)
$swapSummary = @($runs | ForEach-Object { "{0}[Full={1},Flt={2},Equiv={3},Resize={4}]" -f $_.RenderMode, $_.SourceSwapCount.Search30Full, $_.SourceSwapCount.Search30Filter, $_.SourceSwapCount.SearchEquivShortCircuit, $_.SourceSwapCount.ResizeActualColChange })
Write-Output ("换源次数      : " + ($swapSummary -join ' | '))
Write-Output '计时口径      : 帧指标基于 CompositionTarget.Rendering（渲染前回调，非物理扫描上屏）。'

Write-Output ''
Write-Output '==================== 冷启动与首次切页 (ms, 各轮原始值) ===================='
$coldFmt = '{0,-34} {1,22} {2,22}'
Write-Output ($coldFmt -f '测量项', 'SoftwareOnly (各轮)', 'Default (各轮)')
Write-Output ('-' * 80)
$coldSpec = @(
    @('1. 全局 Controls.xaml 资源加载', 'AppResourcesXamlMs'),
    @('2. MainWindow.xaml 解析', 'MainWindowXamlMs'),
    @('3. 主壳首次出帧 (总览)', 'MainFirstFrameMs'),
    @('4. Add-Type Workbench.Links.dll', 'AddTypeDllMs'),
    @('5. C# LinkStore.Load (冷)', 'StoreColdLoadMs'),
    @('6. Dot-source LinksSupport.ps1', 'DotSourceMs'),
    @('7. PageLinks.xaml 解析', 'PageLinksXamlMs'),
    @('8. Initialize-WbLinksSupport (30条)', 'InitLinksSupportMs'),
    @('9. 首次切可见 -> 渲染前帧', 'LinksFirstFrameMs'),
    @('10. 首次切入书签页 (不含DLL/冷读)', 'FirstVisitTotalMs')
)
foreach ($sp in $coldSpec) {
    Write-Output ($coldFmt -f $sp[0], (Format-ColdRuns $swRuns $sp[1]), (Format-ColdRuns $hwRuns $sp[1]))
}

Write-Output ''
Write-Output ("==================== 热操作汇总 (ms: P50 / P95 / Max, 预热5次 + N={0}) ====================" -f $HotSamples)
$hotFmt = '{0,-34} {1,24} {2,24}'
Write-Output ($hotFmt -f '测量项', 'SoftwareOnly', 'Default (硬件)')
Write-Output ('-' * 84)
$hotSpec = @(
    @('10. C# LinkStore.Load (热)', 'CSharpLoad'),
    @('11. C# BuildGroups (30条)', 'CSharpBuildGroups'),
    @('12. 复访切页 Overview->Links', 'RevisitPage'),
    @('13. 搜索满载重建 (30条->30条)', 'Search30Full'),
    @('14. 搜索过滤切换 (5条<->5条)', 'Search30Filter'),
    @('14b. 非空等价查询短路 (核心系统<->核心)', 'SearchEquivShortCircuit'),
    @('14c. 跨列重排 Resize (3列<->2列)', 'ResizeActualColChange'),
    @('15. 行高亮激活 (IsContextMenuActive)', 'HoverEnter'),
    @('16. 行高亮撤销 (IsContextMenuActive)', 'HoverLeave'),
    @('17. 保存: 仅 C# Upsert 落盘', 'UpsertOnly'),
    @('18. 保存: Upsert+整页重载+帧回调', 'SaveAndReload'),
    @('19. 弹窗: 仅 DialogLink.xaml 解析', 'DialogsXamlParse'),
    @('20. 弹窗A(透明+阴影) 开窗出帧', 'DlgShadowTransOpen'),
    @('21. 弹窗A(透明+阴影) 交互重绘', 'DlgShadowTransPaint'),
    @('22. 弹窗B(仅透明无阴影) 开窗出帧', 'DlgTransOnlyOpen'),
    @('23. 弹窗B(仅透明无阴影) 交互重绘', 'DlgTransOnlyPaint'),
    @('24. 弹窗C(不透明无阴影) 开窗出帧', 'DlgOpaquePlainOpen'),
    @('25. 弹窗C(不透明无阴影) 交互重绘', 'DlgOpaquePlainPaint')
)
foreach ($sp in $hotSpec) {
    Write-Output ($hotFmt -f $sp[0], (Format-PairStats $swRuns $sp[1]), (Format-PairStats $hwRuns $sp[1]))
}

Write-Output ''
Write-Output '==================== 摘要 JSON (不含逐点明细，方便直接贴回) ===================='
$compactRuns = @($runs | ForEach-Object {
    $hotCompact = [ordered]@{}
    foreach ($prop in $_.Hot.PSObject.Properties) {
        $v = $prop.Value
        $hotCompact[$prop.Name] = [ordered]@{ N = $v.N; P50 = $v.P50; P95 = $v.P95; Max = $v.Max }
    }
    [ordered]@{
        RunIndex                   = $_.RunIndex
        RenderMode                 = $_.RenderMode
        OS                         = $_.OS
        IsRemoteSession            = $_.IsRemoteSession
        ScreenLogical              = $_.ScreenLogical
        DpiScale                   = $_.DpiScale
        WpfRenderTier              = $_.WpfRenderTier
        Dataset                    = $_.Dataset
        RenderingLeakFree          = $_.RenderingLeakFree
        RenderingLeakCheckCounts   = $_.RenderingLeakCheckCounts
        WaitFrameTimeouts          = $_.WaitFrameTimeouts
        SizeChangedSpuriousRebuild = $_.SizeChangedSpuriousRebuild
        SourceSwapCount            = $_.SourceSwapCount
        Cold                       = $_.Cold
        Hot                        = $hotCompact
    }
})
Write-Output ($compactRuns | ConvertTo-Json -Depth 6 -Compress)
