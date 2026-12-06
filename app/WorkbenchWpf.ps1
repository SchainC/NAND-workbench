# WorkbenchWpf.ps1：个人工作台 WPF 五页入口（Windows PowerShell 5.1，STA）。
# 复用 app 下既有 NandParser / NandTiming / TaskStore / BakeTiming / SessionSync。
# 本脚本不修改任何日志或测试 JSON；状态读写复用 TaskStore 的 schema 1 合同。
param(
    [int]$AutoCloseSeconds = 0,
    [string]$MarkerPath = '',
    [string]$ScreenshotDir = '',
    [string]$ThemeRegressionDir = '',
    [string]$ScreenshotSize = '1060x680,1320x860',
    [string]$ScreenshotThemes = 'Light,Dark',
    [string]$ScreenshotPages = 'Overview,Nand,Bake,Todo,Settings'
)

$ErrorActionPreference = 'Stop'

# 初始化阶段失败时使用专用退出码，BAT 只对这个退出码回退 WinForms。
$script:InitExitCode = 4
$script:DuplicateExitCode = 5
$script:InitPhase = 'assembly'
$script:StateDir = $null
$script:Window = $null
$script:AppIcon = $null
$script:AppIconPath = $null
$script:NativeIcons = @()
$script:Mutex = $null
$script:Closed = $false
$script:ContentRendered = $false
$script:SmokeError = ''
$script:Theme = 'Light'
$script:CurrentPage = 'Overview'
$script:Filter = 'All'
$script:ShowArchive = $false
$script:UpdatingGrid = $false
$script:Navigating = $false
$script:LastRefresh = [datetime]::MinValue
$script:Bake = @{ Loading = $true; Mode = 'Stage'; Task = $null; Result = $null }
$script:NandDetailState = 'Normal'
$script:Nand = @{
    Segments = @(); Estimates = @{}; Plan = $null; Timing = $null; Results = @(); ItemTexts = @()
    UpdatingList = $false; Generation = 0; Jobs = @(); Pool = $null; Busy = $false; SelectedChain = $null
}
$script:Sync = @{ Async = $null; Ps = $null; Rs = $null; Cache = @{}; Busy = $false }
$script:Ui = @{}

function Write-AppLog([string]$Text) {
    try {
        $dir = $(if ($script:StateDir) { $script:StateDir } else { $env:TEMP })
        [void][System.IO.Directory]::CreateDirectory($dir)
        $line = '[' + [datetime]::Now.ToString('yyyy-MM-dd HH:mm:ss') + '] ' + $Text
        [System.IO.File]::AppendAllText((Join-Path $dir 'error.log'), $line + "`r`n", (New-Object System.Text.UTF8Encoding($false)))
    } catch { }
    Write-Diag $Text
}
function Write-Diag([string]$Text) {
    try {
        if ($env:WB_WPF_DIAG) { [System.IO.File]::AppendAllText($env:WB_WPF_DIAG, ('[' + [datetime]::Now.ToString('HH:mm:ss.fff') + '] ' + $Text + "`r`n"), (New-Object System.Text.UTF8Encoding($false))) }
    } catch { }
}

function Save-State {
    try { Save-WbState $script:StateDir $script:State }
    catch {
        Write-AppLog ('状态保存失败：' + $_.Exception.Message)
        if ($script:Ui.StatusText) { $script:Ui.StatusText.Text = '状态保存失败：' + $_.Exception.Message }
    }
}

function Initialize-AppShellIdentity {
    try {
        if (-not ('WbShellNative' -as [type])) {
            Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class WbShellNative {
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int SetCurrentProcessExplicitAppUserModelID(string AppID);
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    public static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);
}
'@ -ErrorAction Stop
        }
        [void][WbShellNative]::SetCurrentProcessExplicitAppUserModelID('PersonalWorkbench.App')
    } catch { Write-Diag ('AppUserModelID 跳过：' + $_.Exception.Message) }
}
function Initialize-AppIcon {
    try {
        $p = Join-Path $script:WpfDir 'app.ico'
        if (-not [System.IO.File]::Exists($p)) { return }
        $script:AppIconPath = $p
        $bytes = [System.IO.File]::ReadAllBytes($p)
        $ms = New-Object System.IO.MemoryStream(, $bytes)
        try {
            $dec = New-Object System.Windows.Media.Imaging.IconBitmapDecoder($ms, [System.Windows.Media.Imaging.BitmapCreateOptions]::PreservePixelFormat, [System.Windows.Media.Imaging.BitmapCacheOption]::OnLoad)
            $best = $dec.Frames | Sort-Object PixelWidth -Descending | Select-Object -First 1
            if ($best) { $best.Freeze(); $script:AppIcon = $best }
        } finally { $ms.Dispose() }
    } catch { Write-Diag ('加载应用图标失败：' + $_.Exception.Message) }
}
function Apply-WindowIcon($Win) {
    if ($null -eq $Win) { return }
    if ($script:AppIcon) { try { $Win.Icon = $script:AppIcon } catch { } }
    if (-not $script:AppIconPath) { return }
    $Win.Add_SourceInitialized({
            param($s, $e)
            try {
                if (-not $script:AppIconPath -or -not ('WbShellNative' -as [type])) { return }
                $hwnd = (New-Object System.Windows.Interop.WindowInteropHelper($s)).Handle
                if ($hwnd -eq [IntPtr]::Zero) { return }
                $smW = [Math]::Max(16, [WbShellNative]::GetSystemMetrics(49))
                $lgW = [Math]::Max(32, [WbShellNative]::GetSystemMetrics(11))
                $icSmall = New-Object System.Drawing.Icon($script:AppIconPath, $smW, $smW)
                $icLarge = New-Object System.Drawing.Icon($script:AppIconPath, $lgW, $lgW)
                $script:NativeIcons += @($icSmall, $icLarge)
                [void][WbShellNative]::SendMessage($hwnd, 0x0080, [IntPtr]0, $icSmall.Handle)
                [void][WbShellNative]::SendMessage($hwnd, 0x0080, [IntPtr]1, $icLarge.Handle)
            } catch { Write-Diag ('设置窗口句柄图标失败：' + $_.Exception.Message) }
        })
}

function Get-Brush([string]$Key) {
    if ($script:Window -and $script:Window.Resources.Contains($Key)) { return $script:Window.Resources[$Key] }
    return [System.Windows.Media.Brushes]::Transparent
}
function Set-DynamicForeground($Element, [string]$Key) {
    if ($null -eq $Element -or -not $Key) { return }
    $prop = $null
    if ($Element -is [System.Windows.Controls.TextBlock]) { $prop = [System.Windows.Controls.TextBlock]::ForegroundProperty }
    elseif ($Element -is [System.Windows.Controls.Control]) { $prop = [System.Windows.Controls.Control]::ForegroundProperty }
    if ($null -eq $prop) { return }
    $Element.SetResourceReference($prop, $Key)
}
function Set-NandDetailState([string]$State = 'Normal') {
    switch ($State) {
        'Loading' { $key = 'Brush.TextMuted' }
        'Warning' { $key = 'Brush.Orange' }
        'Error' { $key = 'Brush.Red' }
        default { $State = 'Normal'; $key = 'Brush.Text' }
    }
    $script:NandDetailState = $State
    if ($script:Ui.NandDetail) { Set-DynamicForeground $script:Ui.NandDetail $key }
}

function Save-ThemePreference {
    try {
        [void][System.IO.Directory]::CreateDirectory($script:StateDir)
        $json = ConvertTo-Json -InputObject @{ theme = $script:Theme } -Depth 3
        [System.IO.File]::WriteAllText((Join-Path $script:StateDir 'wpf-theme.json'), $json, (New-Object System.Text.UTF8Encoding($false)))
    } catch { Write-AppLog ('主题偏好保存失败：' + $_.Exception.Message) }
}

function Get-SavedTheme {
    try {
        $p = Join-Path $script:StateDir 'wpf-theme.json'
        if ([System.IO.File]::Exists($p)) {
            $obj = [System.IO.File]::ReadAllText($p, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
            if ([string]$obj.theme -in @('Light', 'Dark')) { return [string]$obj.theme }
        }
    } catch { }
    return 'Light'
}

function Apply-Theme([string]$Name) {
    if ($Name -notin @('Light', 'Dark')) { $Name = 'Light' }
    $dict = $script:Window.Resources['Theme.' + $Name]
    if ($null -eq $dict) { throw ('主题资源缺失：Theme.' + $Name) }
    foreach ($k in @($dict.Keys)) { $script:Window.Resources[$k] = $dict[$k] }
    $script:Theme = $Name
    if ($script:Ui.ThemeToggle) {
        $script:Ui.ThemeToggle.Content = $(if ($Name -eq 'Light') { '深色主题' } else { '浅色主题' })
    }
    if ($script:Ui.StatusRight) { $script:Ui.StatusRight.Text = $(if ($Name -eq 'Light') { '冷白主题' } else { '深岩主题' }) }
}

function Switch-Theme {
    $next = $(if ($script:Theme -eq 'Light') { 'Dark' } else { 'Light' })
    Apply-Theme $next
    Save-ThemePreference
    Update-Overview; Update-Todo; Update-Settings
    if ($script:Nand.Timing) { Update-NandView }
    Update-Bake
}
function Toggle-Maximize {
    try {
        if ($script:Window.WindowState -eq [System.Windows.WindowState]::Maximized) {
            $script:Window.WindowState = [System.Windows.WindowState]::Normal
        } else {
            $script:Window.WindowState = [System.Windows.WindowState]::Maximized
        }
    } catch { }
}

function Get-WeekdayCn($D) { return @('周日', '周一', '周二', '周三', '周四', '周五', '周六')[[int]$D.DayOfWeek] }
function Get-DueText($Task) { return (Get-WbTaskDue $Task).LocalDateTime.ToString('MM-dd HH:mm') }
function Get-TodoCategory($Task) {
    if ($Task.kind -in @('NandEta', 'Bake')) { return 'Test' }
    return 'Personal'
}
function Get-StageStatusText([string]$S) {
    $map = @{ Done = '已完成'; Estimated = '估算中'; UserEstimate = '按填写时长'; ObservedOnly = '仅观测'; Unknown = '未知'; NeedsConfirm = '待确认'; NotStarted = '未开始' }
    if ($map.ContainsKey($S)) { return $map[$S] }
    return $S
}
function Get-PlanStatusText($T) {
    switch ($T.Status) {
        'Done' { return "已完成：全部 $($T.Stages.Count) 个步骤均有记录且循环量达标（最后记录 $(Format-WbTime $T.LastEventTime -Seconds)）" }
        'LikelyDone' { return "疑似完成：全部步骤均已执行、循环量达标，仅最后一步没有完成标记（最后记录 $(Format-WbTime $T.LastEventTime -Seconds)）" }
        'Estimated' { return "预计结束 $(Format-WbTime $T.Eta)（从日志最后记录起还需 $(Format-WbDuration ($T.KnownSeconds + $T.ExternalWaitSeconds))）" }
        'Partial' { return "暂不能估算整场结束时间：已知部分还需 $(Format-WbDuration $T.KnownSeconds)，另有未知项 $($T.Unknown -join '、')" }
        default { return "暂不能估算：未知项 $($T.Unknown -join '、')" }
    }
}

function New-Row([hashtable]$Values) { return [pscustomobject]$Values }
function Set-GridItems($Grid, $Rows) {
    $oc = New-Object 'System.Collections.ObjectModel.ObservableCollection[object]'
    foreach ($r in @($Rows)) { if ($null -ne $r) { [void]$oc.Add($r) } }
    $Grid.ItemsSource = $oc
}
function Get-SelectedTask($Grid) {
    if ($Grid -and $Grid.SelectedItem -and $Grid.SelectedItem.PSObject.Properties['Task']) { return $Grid.SelectedItem.Task }
    return $null
}
function Get-TodoRowCount { return (($script:Ui.TodoTestGrid.Items.Count) + ($script:Ui.TodoPersonalGrid.Items.Count)) }
function Get-SelectedTodo {
    foreach ($g in @($script:Ui.TodoTestGrid, $script:Ui.TodoPersonalGrid)) {
        if ($g -and $g.SelectedItem -and $g.SelectedItem.PSObject.Properties['Task']) { return $g.SelectedItem.Task }
    }
    return $null
}

function Show-Page([string]$Name) {
    if ($Name -notin @('Overview', 'Nand', 'Bake', 'Todo', 'Settings')) { return }
    $script:CurrentPage = $Name
    $script:Navigating = $true
    try {
        $script:Ui.PageOverview.Visibility = $(if ($Name -eq 'Overview') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageNand.Visibility = $(if ($Name -eq 'Nand') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageBake.Visibility = $(if ($Name -eq 'Bake') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageTodo.Visibility = $(if ($Name -eq 'Todo') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageSettings.Visibility = $(if ($Name -eq 'Settings') { 'Visible' } else { 'Collapsed' })
        foreach ($pair in @(@('Overview', $script:Ui.NavOverview), @('Nand', $script:Ui.NavNand), @('Bake', $script:Ui.NavBake), @('Todo', $script:Ui.NavTodo), @('Settings', $script:Ui.NavSettings))) {
            $pair[1].IsChecked = ($pair[0] -eq $Name)
        }
    } finally { $script:Navigating = $false }
    if ($Name -eq 'Overview') { Update-Overview }
    if ($Name -eq 'Nand') { Update-NandBindActions }
    if ($Name -eq 'Todo') { Update-Todo }
    if ($Name -eq 'Settings') { Update-Settings }
}

function Update-StatusBar {
    $s = $script:State
    $txt = ''
    $colorKey = 'Brush.TextMuted'
    if ($script:Sync.Busy) {
        $txt = '正在检查统一日志目录…'; $colorKey = 'Brush.TextMuted'
    } elseif ($s.lastSync) {
        $t = ([datetimeoffset]::Parse([string]$s.lastSync)).LocalDateTime.ToString('HH:mm')
        if ($s.lastSyncOk) { $txt = "上次检查 $t，扫描正常；更新 $($s.lastUpdated) 项" }
        else { $txt = "上次检查 $t：目录无法访问，已保留上次 ETA"; $colorKey = 'Brush.Orange' }
    } else {
        $txt = '尚未检查统一日志目录（可在「设置」中选择目录）'
    }
    $script:Ui.StatusText.Text = $txt
    Set-DynamicForeground $script:Ui.StatusText $colorKey
}

function Update-NavBadge {
    $v = Get-WbTaskViews $script:State ([datetimeoffset]::Now)
    $count = @($v.Active).Count
    if ($count -gt 0) {
        $script:Ui.NavTodoBadge.Visibility = 'Visible'
        $script:Ui.NavTodoBadgeText.Text = [string]$count
        $script:Ui.NavTodoBadge.Background = $(if ($v.Counts.Overdue -gt 0) { Get-Brush 'Brush.Red' } else { Get-Brush 'Brush.Accent' })
    } else { $script:Ui.NavTodoBadge.Visibility = 'Collapsed' }
}

# ------------------------------ 总览 ------------------------------
function Toggle-Task($Task, [bool]$Done) {
    if ($null -eq $Task) { return }
    $Task.done = $Done
    $Task.completedAt = $(if ($Done) { [datetimeoffset]::Now.ToString('o') } else { $null })
    Save-State
}
function Set-TaskArchived($Task, [bool]$Archived) {
    if ($null -eq $Task) { return }
    $Task.archived = $Archived
    $Task.archivedAt = $(if ($Archived) { [datetimeoffset]::Now.ToString('o') } else { $null })
    Save-State
}
function Update-Overview {
    $now = [datetimeoffset]::Now
    $v = Get-WbTaskViews $script:State $now
    $script:Ui.OverviewTitle.Text = "$(Get-WeekdayCn $now.LocalDateTime)  $($now.LocalDateTime.ToString('M 月 d 日'))"
    $script:Ui.KpiToday.Text = [string]$v.Counts.Today
    $script:Ui.KpiWeek.Text = [string]$v.Counts.Week
    $script:Ui.KpiOverdue.Text = [string]$v.Counts.Overdue
    Set-DynamicForeground $script:Ui.KpiOverdue $(if ($v.Counts.Overdue -gt 0) { 'Brush.Red' } else { 'Brush.Text' })
    $script:Ui.KpiOverdueBar.Background = $(if ($v.Counts.Overdue -gt 0) { Get-Brush 'Brush.Red' } else { Get-Brush 'Brush.TextMuted' })

    $rows = @()
    foreach ($t in $v.Active) {
        $b = Get-WbBucket $t $now
        if ($b -eq 'Overdue') { $st = '逾期 · ' + (Get-DueText $t); $brush = Get-Brush 'Brush.Red'; $weight = 'Medium' }
        elseif ($b -eq 'Today') { $st = '今日 ' + (Get-WbTaskDue $t).LocalDateTime.ToString('HH:mm'); $brush = Get-Brush 'Brush.Accent'; $weight = 'Normal' }
        else { $st = Get-DueText $t; $brush = Get-Brush 'Brush.Text'; $weight = 'Normal' }
        $kind = $(if ($t.kind -eq 'Bake') { 'Bake' } elseif ($t.kind -eq 'NandEta') { 'NAND' } else { '个人' })
        $rows += (New-Row @{ Done = [bool]$t.done; Kind = $kind; Title = [string]$t.title; Due = $st; DueBrush = $brush; DueWeight = $weight; Task = $t })
    }
    Set-GridItems $script:Ui.OverviewGrid $rows
    $script:Ui.OverviewEmpty.Visibility = $(if ($rows.Count -gt 0) { 'Collapsed' } else { 'Visible' })

    $rows = @()
    $tests = @($script:State.tasks | Where-Object { -not $_.done -and -not $_.archived -and (Get-TodoCategory $_) -eq 'Test' } | Sort-Object { Get-WbTaskDue $_ })
    foreach ($t in $tests) {
        if ($t.kind -eq 'Bake' -or -not $t.binding) {
            $condition = $(if ($t.bake) { "$($t.bake.tempC)°C · $($t.bake.condition) · $($t.bake.label)" } else { [string]$t.source })
            $sync = [string]$t.source; $brush = Get-Brush 'Brush.TextMuted'
            $rows += (New-Row @{ Kind = 'Bake'; Title = [string]$t.title; Due = (Get-DueText $t); Condition = $condition; Sync = $sync; SyncBrush = $brush; Task = $t })
            continue
        }
        $b = $t.binding
        $pending = ''
        if ($b.pendingSession) { $pending = '发现新 session，待确认' }
        elseif ($b.pending -eq 'planChanged') { $pending = 'JSON 已变更，待确认' }
        elseif ($b.pending -eq 'incomplete') { $pending = '新进度暂不能完整估算' }
        elseif ($b.pending -eq 'missing') { $pending = '日志文件不存在' }
        $syncText = $(if ($t.autoSync) { '自动同步' } else { '手动' })
        $lastText = '—'
        if ($b.lastEventTime) { try { $lastText = Format-WbTime ([datetime]::Parse([string]$b.lastEventTime)) } catch { } }
        $sync = (($syncText, $pending | Where-Object { $_ }) -join ' · ')
        $brush = $(if ($pending) { Get-Brush 'Brush.Orange' } else { Get-Brush 'Brush.TextMuted' })
        $rows += (New-Row @{ Kind = "NAND / $($b.die)"; Title = [string]$t.title; Due = (Get-DueText $t); Condition = $lastText; Sync = $sync; SyncBrush = $brush; Task = $t })
    }
    Set-GridItems $script:Ui.OverviewTestGrid $rows
    $script:Ui.OverviewTestEmpty.Visibility = $(if ($rows.Count -gt 0) { 'Collapsed' } else { 'Visible' })
    Update-NavBadge
    Update-StatusBar
}

# ------------------------------ 待办 ------------------------------
function Set-TodoFilter([string]$F) {
    $script:Filter = $F
    $script:ShowArchive = $false
    Update-Todo
}
function Select-TodoRow($Task) {
    if ($null -eq $Task) { return }
    $g = $script:Ui.TodoTestGrid
    if ((Get-TodoCategory $Task) -eq 'Personal') { $g = $script:Ui.TodoPersonalGrid }
    foreach ($row in @($g.Items)) {
        if ($row.Task -and $row.Task.id -eq $Task.id) {
            $g.SelectedItem = $row
            $g.ScrollIntoView($row)
            return
        }
    }
}
function Update-Todo {
    $selected = Get-SelectedTodo
    $now = [datetimeoffset]::Now
    $v = Get-WbTaskViews $script:State $now
    $archived = @($script:State.tasks | Where-Object { $_.archived })
    if ($script:ShowArchive) {
        $list = @($archived | Sort-Object { $(if ($_.archivedAt) { $_.archivedAt } else { $_.completedAt }) } -Descending)
    } else {
        $list = switch ($script:Filter) {
            'Today' { $v.Today }
            'Week' { $v.Week }
            'Overdue' { $v.Overdue }
            default { @($script:State.tasks | Where-Object { -not $_.archived } | Sort-Object { Get-WbTaskDue $_ }) }
        }
    }
    $q = $script:Ui.TodoSearch.Text.Trim()
    if ($q) {
        $list = @($list | Where-Object { ([string]$_.title).IndexOf($q, [StringComparison]::CurrentCultureIgnoreCase) -ge 0 -or ([string]$_.notes).IndexOf($q, [StringComparison]::CurrentCultureIgnoreCase) -ge 0 })
    }
    $rows = @{ Test = @(); Personal = @() }
    foreach ($t in @($list)) {
        if ($null -eq $t) { continue }
        $b = Get-WbBucket $t $now
        $st = $(if ($script:ShowArchive) { '已归档' } else { switch ($b) { 'Done' { '已完成' } 'Overdue' { '逾期' } 'Today' { '今日' } 'Week' { '本周' } default { '以后' } } })
        $stateBrush = $(if ($t.done) { Get-Brush 'Brush.Done' } elseif ($b -eq 'Overdue') { Get-Brush 'Brush.Red' } elseif ($b -eq 'Today') { Get-Brush 'Brush.Accent' } else { Get-Brush 'Brush.Text' })
        $syncText = ''
        if ($t.kind -eq 'NandEta') { $syncText = $(if ($t.autoSync) { '自动同步' } else { '手动' }) }
        $category = Get-TodoCategory $t
        $values = if ($category -eq 'Test') {
            @{ Done = [bool]$t.done; Title = [string]$t.title; Due = (Get-DueText $t); State = $st; StateBrush = $stateBrush; Source = [string]$t.source; Sync = $syncText; Notes = [string]$t.notes; Task = $t }
        } else {
            @{ Done = [bool]$t.done; Title = [string]$t.title; Due = (Get-DueText $t); State = $st; StateBrush = $stateBrush; Notes = [string]$t.notes; Task = $t }
        }
        $rows[$category] += (New-Row $values)
    }
    $script:UpdatingGrid = $true
    try {
        Set-GridItems $script:Ui.TodoTestGrid $rows.Test
        Set-GridItems $script:Ui.TodoPersonalGrid $rows.Personal
    } finally { $script:UpdatingGrid = $false }
    $script:Ui.TodoTestEmpty.Visibility = $(if ($rows.Test.Count -gt 0) { 'Collapsed' } else { 'Visible' })
    $script:Ui.TodoPersonalEmpty.Visibility = $(if ($rows.Personal.Count -gt 0) { 'Collapsed' } else { 'Visible' })
    if ($selected) { Select-TodoRow $selected }
    $script:Ui.TodoArchiveToggle.Content = $(if ($script:ShowArchive) { '返回待办' } else { "查看归档 ($($archived.Count))" })
    $counts = @{ All = @($script:State.tasks | Where-Object { -not $_.archived }).Count; Today = $v.Counts.Today; Week = $v.Counts.Week; Overdue = $v.Counts.Overdue }
    $buttons = @{ All = $script:Ui.TodoFilterAll; Today = $script:Ui.TodoFilterToday; Week = $script:Ui.TodoFilterWeek; Overdue = $script:Ui.TodoFilterOverdue }
    foreach ($key in @('All', 'Today', 'Week', 'Overdue')) {
        $button = $buttons[$key]
        $label = @{ All = '全部'; Today = '本日'; Week = '本周'; Overdue = '逾期' }[$key]
        $button.Content = "$label ($($counts[$key]))"
        $active = ($key -eq $script:Filter -and -not $script:ShowArchive)
        $button.Background = $(if ($active) { Get-Brush 'Brush.AccentSoft' } else { Get-Brush 'Brush.Surface' })
        Set-DynamicForeground $button $(if ($active) { 'Brush.Accent' } else { 'Brush.Text' })
        $button.FontWeight = $(if ($active) { 'Medium' } else { 'Normal' })
    }
    $script:Ui.TodoArchiveBanner.Visibility = $(if ($script:ShowArchive) { 'Visible' } else { 'Collapsed' })
    $script:Ui.TodoTestTitle.Text = "测试项目 ($($rows.Test.Count))"
    $script:Ui.TodoPersonalTitle.Text = "个人待办 ($($rows.Personal.Count))"
    Update-TodoActions
    Update-NavBadge
    Update-StatusBar
}
function Update-TodoActions {
    $t = Get-SelectedTodo
    $script:Ui.TodoEdit.IsEnabled = ($null -ne $t)
    $script:Ui.TodoDelete.IsEnabled = ($null -ne $t)
    $script:Ui.TodoNand.IsEnabled = ($null -ne $t -and $t.kind -eq 'NandEta' -and $null -ne $t.binding)
    $script:Ui.TodoArchive.IsEnabled = ($null -ne $t -and $t.done -and -not $script:ShowArchive)
    $script:Ui.TodoUnarchive.IsEnabled = ($null -ne $t -and $script:ShowArchive)
}

# ------------------------------ 表格交互 ------------------------------
function Invoke-GridCheck($Grid, $Event) {
    if ($script:UpdatingGrid) { return }
    $src = $Event.OriginalSource
    if ($src -is [System.Windows.Controls.CheckBox]) {
        $row = $src.DataContext
        if ($row -and $row.PSObject.Properties['Task'] -and $row.Task) {
            Toggle-Task $row.Task (-not [bool]$row.Task.done)
            if ($script:Ui.PageOverview.Visibility -eq 'Visible') { Update-Overview }
            if ($script:Ui.PageTodo.Visibility -eq 'Visible') { Update-Todo }
            $Event.Handled = $true
        }
    }
}
function Add-GridDoubleClick($Grid) {
    $Grid.Add_MouseDoubleClick({
            param($s, $e)
            $t = Get-SelectedTask $s
            if ($t) { Open-Task $t; $e.Handled = $true }
        })
}
function Add-GridContextMenu($Grid) {
    # 右键先选中鼠标所在行，确保菜单作用于点击的那一条
    $Grid.Add_PreviewMouseRightButtonDown({
            param($s, $e)
            try {
                $node = $e.OriginalSource
                while ($node -and -not ($node -is [System.Windows.Controls.DataGridRow])) {
                    $node = [System.Windows.Media.VisualTreeHelper]::GetParent($node)
                }
                if ($node) { $node.IsSelected = $true; [void]$node.Focus() }
            } catch { }
        })
    $cm = New-Object System.Windows.Controls.ContextMenu
    $cm.Style = $script:Window.Resources['Menu.Base']
    $edit = New-Object System.Windows.Controls.MenuItem
    $edit.Header = '编辑'; $edit.Style = $script:Window.Resources['MenuItem.Base']
    # 与上方「编辑」按钮一致：Bake 打开取样页，其余打开待办编辑对话框
    $edit.Add_Click({
            param($s, $e)
            $t = Get-SelectedTask $Grid
            if ($t) { if ($t.kind -eq 'Bake') { Show-Page 'Bake'; Load-Bake $t } else { Save-Task $t } }
        }.GetNewClosure())
    $view = New-Object System.Windows.Controls.MenuItem
    $view.Header = '查看 NAND 计时'; $view.Style = $script:Window.Resources['MenuItem.Base']
    $view.Add_Click({
            param($s, $e)
            $t = Get-SelectedTask $Grid
            if ($t -and $t.kind -eq 'NandEta' -and $t.binding) { Open-Binding $t }
        }.GetNewClosure())
    $cm.Add_Opened({
            param($s, $e)
            $t = Get-SelectedTask $Grid
            $view.IsEnabled = ($null -ne $t -and $t.kind -eq 'NandEta' -and $null -ne $t.binding)
        }.GetNewClosure())
    $toggle = New-Object System.Windows.Controls.MenuItem
    $toggle.Header = '完成 / 取消完成'; $toggle.Style = $script:Window.Resources['MenuItem.Base']
    $toggle.Add_Click({
            param($s, $e)
            $t = Get-SelectedTask $Grid
            if ($t) {
                Toggle-Task $t (-not [bool]$t.done)
                Update-Todo; Update-Overview
            }
        }.GetNewClosure())
    $locate = New-Object System.Windows.Controls.MenuItem
    $locate.Header = '在待办页定位'; $locate.Style = $script:Window.Resources['MenuItem.Base']
    $locate.Add_Click({
            param($s, $e)
            $t = Get-SelectedTask $Grid
            if ($t) { Show-Page 'Todo'; Set-TodoFilter 'All'; Select-TodoRow $t }
        }.GetNewClosure())
    [void]$cm.Items.Add($edit); [void]$cm.Items.Add($view); [void]$cm.Items.Add($toggle); [void]$cm.Items.Add($locate)
    $Grid.ContextMenu = $cm
}

# ------------------------------ 日期时间与对话框 ------------------------------
function Parse-Hm([string]$Text) {
    $m = [regex]::Match(([string]$Text).Trim(), '^([01]?\d|2[0-3]):([0-5]\d)$')
    if (-not $m.Success) { throw '时间请使用 24 小时制 HH:mm。' }
    return New-Object TimeSpan([int]$m.Groups[1].Value, [int]$m.Groups[2].Value, 0)
}
function Get-DateTimeFromInputs($DatePicker, $TimeBox) {
    if ($null -eq $DatePicker.SelectedDate) { throw '请选择日期。' }
    $t = Parse-Hm $TimeBox.Text
    return $DatePicker.SelectedDate.Date.Add($t)
}
function Get-ComboText($Combo) {
    if ($null -eq $Combo.SelectedItem) { return '' }
    $i = $Combo.SelectedItem
    if ($i -is [System.Windows.Controls.ComboBoxItem]) { return [string]$i.Content }
    return [string]$i
}
function Select-ComboText($Combo, [string]$Text) {
    foreach ($i in @($Combo.Items)) {
        $s = $(if ($i -is [System.Windows.Controls.ComboBoxItem]) { [string]$i.Content } else { [string]$i })
        if ($s -eq $Text) { $Combo.SelectedItem = $i; return $true }
    }
    return $false
}
function Load-DialogRoot {
    $path = Join-Path $script:WpfDir 'Dialogs.xaml'
    $pc = New-Object System.Windows.Markup.ParserContext
    $pc.BaseUri = [Uri]::new(($script:WpfDir + '\'), [UriKind]::Absolute)
    $fs = [System.IO.File]::OpenRead($path)
    try { return [System.Windows.Markup.XamlReader]::Load($fs, $pc) } finally { $fs.Dispose() }
}
function New-PanelWindow([string]$PanelName, [string]$Title) {
    Write-Diag "New-PanelWindow $PanelName"
    $root = Load-DialogRoot
    $panel = $root.FindName($PanelName)
    if ($null -eq $panel) { throw "对话框面板缺失：$PanelName" }
    [void]$root.Children.Remove($panel)
    $win = New-Object System.Windows.Window
    $win.Title = $Title
    $win.SizeToContent = 'WidthAndHeight'
    $win.ResizeMode = 'NoResize'
    $win.WindowStartupLocation = 'CenterOwner'
    $win.ShowInTaskbar = $false
    $win.Owner = $script:Window
    $win.WindowStyle = 'SingleBorderWindow'
    if ($script:AppIcon) { try { $win.Icon = $script:AppIcon } catch { } }
    $win.FontFamily = $script:Window.FontFamily
    $win.FontSize = 12
    $win.Background = Get-Brush 'Brush.Canvas'
    foreach ($k in @($script:Window.Resources.Keys)) {
        try { $win.Resources[$k] = $script:Window.Resources[$k] } catch { }
    }
    $win.Content = $panel
    Write-Diag "New-PanelWindow ready $Title"
    return @{ Window = $win; Root = $root; Panel = $panel }
}

function Show-TaskDialog($Task) {
    $isNew = ($null -eq $Task)
    Write-Diag "Show-TaskDialog start isNew=$isNew"
    $bound = ($null -ne $Task -and $null -ne $Task.binding)
    $d = New-PanelWindow 'TaskDialogPanel' $(if ($isNew) { '新建待办' } else { '编辑待办' })
    Write-Diag 'Show-TaskDialog window created'
    $root = $d.Root; $win = $d.Window
    $heading = $root.FindName('TaskDialogHeading')
    $title = $root.FindName('TaskTitleInput')
    $err = $root.FindName('TaskError')
    $dp = $root.FindName('TaskDueDate')
    $time = $root.FindName('TaskDueTime')
    $notes = $root.FindName('TaskNotesInput')
    $check = $root.FindName('TaskAutoSync')
    $hint = $root.FindName('TaskSyncHint')
    $quickToday = $root.FindName('TaskQuickToday')
    $quickTomorrow = $root.FindName('TaskQuickTomorrow')
    $quickWeek = $root.FindName('TaskQuickWeek')
    $ok = $root.FindName('TaskOk')
    $cancel = $root.FindName('TaskCancel')

    $heading.Text = $(if ($isNew) { '新建待办' } else { '编辑待办' })
    $title.Text = $(if ($isNew) { '' } else { [string]$Task.title })
    $dueValue = $(if ($isNew) { [datetime]::Today.AddHours(18) } else { (Get-WbTaskDue $Task).LocalDateTime })
    $dp.SelectedDate = $dueValue.Date
    $time.Text = $dueValue.ToString('HH:mm')
    $notes.Text = $(if ($isNew) { '' } else { [string]$Task.notes })
    $check.Visibility = $(if ($bound) { 'Visible' } else { 'Collapsed' })
    $hint.Visibility = $(if ($bound) { 'Visible' } else { 'Collapsed' })
    $check.IsChecked = $(if ($isNew) { $false } else { [bool]$Task.autoSync })

    $uncheck = {
        if ($bound) { $check.IsChecked = $false }
    }.GetNewClosure()
    $dp.Add_SelectedDateChanged($uncheck)
    $time.Add_TextChanged($uncheck)
    $quickToday.Add_Click({
            $v = Get-WbQuickDue 'Today' ([datetime]::Now); $dp.SelectedDate = $v.Date; $time.Text = $v.ToString('HH:mm')
        }.GetNewClosure())
    $quickTomorrow.Add_Click({
            $v = Get-WbQuickDue 'Tomorrow' ([datetime]::Now); $dp.SelectedDate = $v.Date; $time.Text = $v.ToString('HH:mm')
        }.GetNewClosure())
    $quickWeek.Add_Click({
            $v = Get-WbQuickDue 'Week' ([datetime]::Now); $dp.SelectedDate = $v.Date; $time.Text = $v.ToString('HH:mm')
        }.GetNewClosure())
    $ok.Add_Click({
            try {
                $t = $title.Text.Trim()
                if (-not $t) { throw '请填写标题。' }
                $due = Get-DateTimeFromInputs $dp $time
                $win.Tag = @{ Title = $t; Due = [datetimeoffset]$due; Notes = $notes.Text; AutoSync = [bool]$check.IsChecked }
                $win.Close()
            } catch { $err.Text = $_.Exception.Message }
        }.GetNewClosure())
    $cancel.Add_Click({ $win.Close() }.GetNewClosure())
    $ok.IsDefault = $true; $cancel.IsCancel = $true
    [void]$win.ShowDialog()
    return $win.Tag
}

function Show-ResumeDialog {
    $planRoot = [string]$script:State.settings.planRoot
    $selectedPlanPath = [string]$script:Ui.NandJson.Text
    $settings = $script:State.settings
    $d = New-PanelWindow 'ResumeDialogPanel' '追加续跑段'
    $root = $d.Root; $win = $d.Window
    $sess = $root.FindName('ResumeSessionText')
    $json = $root.FindName('ResumeJsonText')
    $rel = $root.FindName('ResumeRelation')
    $err = $root.FindName('ResumeError')
    $browseSess = $root.FindName('ResumeSessionBrowse')
    $browseJson = $root.FindName('ResumeJsonBrowse')
    $ok = $root.FindName('ResumeOk')
    $cancel = $root.FindName('ResumeCancel')
    $rel.SelectedIndex = 0
    $json.IsEnabled = $true
    $browseJson.IsEnabled = $true
    $rel.Add_SelectionChanged({
            $json.IsEnabled = $true
            $browseJson.IsEnabled = $true
        }.GetNewClosure())
    $browseSess.Add_Click({
            $dlg = New-Object Microsoft.Win32.OpenFileDialog
            $dlg.Filter = 'session 日志|session*.dat|所有文件|*.*'
            $last = [string]$settings.lastSessionDir
            if ($last -and [System.IO.Directory]::Exists($last)) { $dlg.InitialDirectory = $last }
            if ($dlg.ShowDialog($win)) {
                $sess.Text = $dlg.FileName
                $settings.lastSessionDir = [System.IO.Path]::GetDirectoryName($dlg.FileName); Save-State
                # 显示解析后的本地 JSON 副本，避免展示机台原始路径（可能不存在）
                try {
                    $sc = Find-WbSessionPlanPath (Read-WbSessionHeader $dlg.FileName) $selectedPlanPath $planRoot
                    $json.Text = [string]$sc
                } catch { }
            }
        }.GetNewClosure())
    $browseJson.Add_Click({
            $dlg = New-Object Microsoft.Win32.OpenFileDialog
            $dlg.Filter = '测试 JSON|*.json|所有文件|*.*'
            $last = [string]$settings.lastJsonDir
            if ($last -and [System.IO.Directory]::Exists($last)) { $dlg.InitialDirectory = $last }
            if ($dlg.ShowDialog($win)) {
                $json.Text = $dlg.FileName
                $settings.lastJsonDir = [System.IO.Path]::GetDirectoryName($dlg.FileName); Save-State
            }
        }.GetNewClosure())
    $ok.Add_Click({
            try {
                if (-not $sess.Text -or -not [System.IO.File]::Exists($sess.Text)) { throw '请选择存在的 session 文件。' }
                $isSeg = ($rel.SelectedIndex -eq 1)
                if (-not [System.IO.File]::Exists($json.Text)) {
                    $json.Text = [string](Find-WbSessionPlanPath (Read-WbSessionHeader $sess.Text) $selectedPlanPath $planRoot)
                }
                if ($isSeg -and -not [System.IO.File]::Exists($json.Text)) { throw '新脚本段需要选择存在的 JSON。' }
                $win.Tag = @{ SessionPath = $sess.Text; Json = $json.Text; Relation = $(if ($isSeg) { 'NewSegment' } else { 'Continue' }) }
                $win.Close()
            } catch { $err.Text = $_.Exception.Message }
        }.GetNewClosure())
    $cancel.Add_Click({ $win.Close() }.GetNewClosure())
    $ok.IsDefault = $true; $cancel.IsCancel = $true
    [void]$win.ShowDialog()
    return $win.Tag
}

function Show-EtaDialog($Timing, [string]$DefaultTitle) {
    $d = New-PanelWindow 'EtaDialogPanel' '确认并转待办'
    $root = $d.Root; $win = $d.Window
    $title = $root.FindName('EtaTitleInput')
    $info = $root.FindName('EtaInfo')
    $notes = $root.FindName('EtaNotesInput')
    $check = $root.FindName('EtaAutoSync')
    $err = $root.FindName('EtaError')
    $ok = $root.FindName('EtaOk')
    $cancel = $root.FindName('EtaCancel')
    $title.Text = $DefaultTitle
    $info.Text = "截止：$(Format-WbTime $Timing.Eta -Seconds)    最近检查点：$(Format-WbTime $Timing.LastEventTime -Seconds)"
    $check.IsChecked = $true
    $ok.Add_Click({
            try {
                $t = $title.Text.Trim()
                if (-not $t) { throw '请填写标题。' }
                $win.Tag = @{ Title = $t; AutoSync = [bool]$check.IsChecked; Notes = $notes.Text }
                $win.Close()
            } catch { $err.Text = $_.Exception.Message }
        }.GetNewClosure())
    $cancel.Add_Click({ $win.Close() }.GetNewClosure())
    $ok.IsDefault = $true; $cancel.IsCancel = $true
    [void]$win.ShowDialog()
    return $win.Tag
}

function Open-Task($Task) {
    if (-not $Task) { return }
    if ($Task.kind -eq 'Bake') { Show-Page 'Bake'; Load-Bake $Task; try { $script:Ui.BakeSample.Focus() } catch { } }
    elseif ($Task.kind -eq 'NandEta' -and $Task.binding) { Open-Binding $Task }
    else { Save-Task $Task }
}

function Save-Task($Task) {
    $isNew = ($null -eq $Task)
    $bound = ($null -ne $Task -and $null -ne $Task.binding)
    $r = Show-TaskDialog $Task
    if ($null -eq $r) { return }
    if ($isNew) {
        $t = New-WbTask -Title $r.Title -Due $r.Due -Notes $r.Notes
        $script:State.tasks = @($script:State.tasks) + @($t)
        Save-State
        Set-TodoFilter 'All'
        Select-TodoRow $t
    } else {
        $Task.title = $r.Title; $Task.notes = $r.Notes; $Task.due = $r.Due.ToString('o')
        if ($bound) { $Task.autoSync = [bool]$r.AutoSync }
        Save-State
        Update-Todo
    }
    Update-Overview
}

# ------------------------------ Bake 取样 ------------------------------
function Set-BakeMode([string]$Mode) {
    if ($Mode -notin @('Stage', 'Fixed')) { $Mode = 'Stage' }
    $script:Bake.Mode = $Mode
    $script:Ui.BakeStagePanel.Visibility = $(if ($Mode -eq 'Stage') { 'Visible' } else { 'Collapsed' })
    $script:Ui.BakeFixedPanel.Visibility = $(if ($Mode -eq 'Fixed') { 'Visible' } else { 'Collapsed' })
    $script:Ui.BakeTabStage.IsChecked = ($Mode -eq 'Stage')
    $script:Ui.BakeTabFixed.IsChecked = ($Mode -eq 'Fixed')
    Update-Bake
}
function Update-Bake {
    $b = $script:Bake
    if (-not $b -or $b.Loading) { return }
    $u = $script:Ui
    foreach ($x in @($u.BakePrevTemp, $u.BakePrevDuration, $u.BakePrevUnit)) { $x.IsEnabled = [bool]$u.BakePrevOn.IsChecked }
    $tempSel = Get-ComboText $u.BakeFixedTemp
    $condSel = Get-ComboText $u.BakeFixedCondition
    $custom = ($condSel -eq '自定义时长' -or $tempSel -eq '自定义')
    $u.BakeHours.IsEnabled = $custom; $u.BakeMinutes.IsEnabled = $custom
    $u.BakeCustomTemp.IsEnabled = ($tempSel -eq '自定义')
    $b.Result = $null; $u.BakeSave.IsEnabled = $false
    $u.BakeDetails.Text = ''; $u.BakeWarningPanel.Visibility = 'Collapsed'; $u.BakeWarning.Text = ''
    Set-DynamicForeground $u.BakePreview 'Brush.Accent'
    $u.BakeGuide.Text = $(if (-not $u.BakeSample.Text.Trim()) { '请先在左侧填写「样品 / 批次」后保存提醒' } else { '' })
    try {
        $dt = Get-DateTimeFromInputs $u.BakePutDate $u.BakePutTime
        $put = [datetimeoffset]$dt
        if ($b.Mode -eq 'Stage') {
            $temp = ConvertFrom-BakeNumber $u.BakeStageTemp.Text '本次烘烤温度'
            $ea = ConvertFrom-BakeNumber $u.BakeEa.Text '活化能 Ea'
            $target = @{ tempC = (ConvertFrom-BakeNumber $u.BakeTargetTemp.Text '目标温度'); duration = (ConvertFrom-BakeNumber $u.BakeTargetDuration.Text '目标时长'); unit = (Get-ComboText $u.BakeTargetUnit) }
            $previous = $null
            if ($u.BakePrevOn.IsChecked) {
                $previous = @{ tempC = (ConvertFrom-BakeNumber $u.BakePrevTemp.Text '上次温度'); duration = (ConvertFrom-BakeNumber $u.BakePrevDuration.Text '上次时长'); unit = (Get-ComboText $u.BakePrevUnit) }
            }
            $calc = Get-BakeStage $target $previous $temp $ea
            $label = ('按 {0:g} °C 折算：目标 {1:0.###} 分钟，已完成 {2:0.###} 分钟' -f $temp, $calc.Total, $calc.Credited)
            if ($calc.Remaining -le 0) { throw '累计目标已达到，无须再 Bake。' }
            $rounded = [math]::Ceiling($calc.Remaining)
            if ($rounded -gt [int]::MaxValue) { throw '剩余时长超出提醒范围。' }
            $minutes = [int]$rounded
            $data = @{ sample = $u.BakeSample.Text.Trim(); putIn = $put.ToString('o'); tempC = $temp; condition = '累计条件换算'; minutes = $minutes; label = $label; stage = @{ target = $target; previous = $previous; ea = $ea } }
        } else {
            if ($tempSel -eq '自定义') { $temp = ConvertFrom-BakeNumber $u.BakeCustomTemp.Text '烘烤温度' }
            else { $temp = [int]($tempSel.Replace('°C', '')) }
            if ($custom) {
                $duration = ConvertTo-BakeDuration $u.BakeHours.Text $u.BakeMinutes.Text
                if (-not $duration.Ok) { throw $duration.Error }
                $minutes = $duration.Minutes; $label = '自定义时长'
            } else {
                $preset = Find-BakePreset $script:Presets $temp $condSel
                if (-not $preset) { throw '请选择有效预设。' }
                $minutes = [int]$preset.minutes; $label = "表值 $($preset.label)（$($preset.decimalHours) h）"
            }
            $data = @{ sample = $u.BakeSample.Text.Trim(); putIn = $put.ToString('o'); tempC = $temp; condition = $condSel; minutes = $minutes; label = $label }
        }
        $due = Get-BakeDue $put $minutes
        $b.Result = @{ Bake = $data; Due = $due }
        $u.BakePreview.Text = $due.ToString('yyyy-MM-dd HH:mm') + '（' + (Get-WeekdayCn $due) + '）'
        $u.BakeDetails.Text = '本次需烘烤 ' + (Format-WbDuration ($minutes * 60.0)) + "`r`n" + $label
        if ($due.DayOfWeek -in @([DayOfWeek]::Saturday, [DayOfWeek]::Sunday) -or $due.TimeOfDay -ge [TimeSpan]::FromHours(21) -or $due.TimeOfDay -lt [TimeSpan]::FromMinutes(510)) {
            $u.BakeWarning.Text = '预计取样时间在非工作时段（21:00–次日 08:30 或周末）。'
            $u.BakeWarningPanel.Visibility = 'Visible'
        }
        $u.BakeSave.IsEnabled = [bool]$data.sample
    } catch {
        $u.BakePreview.Text = $_.Exception.Message
        Set-DynamicForeground $u.BakePreview 'Brush.Red'
    }
}
function Load-Bake($Task) {
    $b = $script:Bake; $u = $script:Ui
    $b.Loading = $true; $b.Task = $Task
    $u.BakeSave.Content = $(if ($Task) { '更新提醒' } else { '保存提醒' })
    $u.BakeHeading.Text = $(if ($Task) { '编辑已存提醒' } else { '预计取样' })
    $u.BakeView.IsEnabled = [bool]$Task
    $data = $(if ($Task) { $Task.bake } else { $null })
    $stage = $(if ($data) { $data.stage } else { $null })
    $u.BakeSample.Text = $(if ($data) { [string]$data.sample } else { '' })
    $put = $(if ($data) { ([datetimeoffset]::Parse([string]$data.putIn)).LocalDateTime } else { [datetime]::Now })
    $u.BakePutDate.SelectedDate = $put.Date
    $u.BakePutTime.Text = $put.ToString('HH:mm')
    $u.BakeStageTemp.Text = $(if ($stage) { [string]$data.tempC } else { '125' })
    $u.BakeEa.Text = $(if ($stage) { [string]$stage.ea } else { '1.0' })
    $u.BakePrevOn.IsChecked = [bool]($stage -and $stage.previous)
    foreach ($key in 'Target', 'Prev') {
        $saved = $(if ($key -eq 'Target') { $stage.target } else { $stage.previous })
        $tempBox = $u[('Bake' + $key + 'Temp')]; $durBox = $u[('Bake' + $key + 'Duration')]; $unitBox = $u[('Bake' + $key + 'Unit')]
        $tempBox.Text = $(if ($saved) { [string]$saved.tempC } elseif ($key -eq 'Target') { '40' } else { '125' })
        $durBox.Text = $(if ($saved) { [string]$saved.duration } elseif ($key -eq 'Target') { '1' } else { '' })
        [void](Select-ComboText $unitBox $(if ($saved) { [string]$saved.unit } elseif ($key -eq 'Target') { '年' } else { '小时' }))
    }
    $tc = $(if ($data) { [double]$data.tempC } else { 125 })
    [void](Select-ComboText $u.BakeFixedTemp $(if ($tc -eq 125) { '125°C' } elseif ($tc -eq 100) { '100°C' } else { '自定义' }))
    $u.BakeCustomTemp.Text = [string]$tc
    $u.BakeHours.Text = $(if ($data) { [string][int][math]::Floor($data.minutes / 60) } else { '0' })
    $u.BakeMinutes.Text = $(if ($data) { [string]([int]$data.minutes % 60) } else { '0' })
    $condition = $(if ($data) { [string]$data.condition } else { '' })
    if (-not (Select-ComboText $u.BakeFixedCondition $condition)) { [void](Select-ComboText $u.BakeFixedCondition '自定义时长') }
    $b.Loading = $false
    Set-BakeMode $(if ($data -and -not $stage) { 'Fixed' } else { 'Stage' })
}
function Save-BakeReminder($Task, $Bake, [datetimeoffset]$Due) {
    $isNew = ($null -eq $Task)
    $before = $script:State.tasks
    if ($isNew) {
        $t = New-WbTask -Title ('取样：' + $Bake.sample) -Due $Due -Kind 'Bake' -Bake $Bake
        $script:State.tasks = @($script:State.tasks) + @($t)
    } else {
        $original = @{ title = $Task.title; bake = $Task.bake; due = $Task.due }
        $Task.title = '取样：' + $Bake.sample; $Task.bake = $Bake; $Task.due = $Due.ToString('o')
    }
    try { Save-WbState $script:StateDir $script:State }
    catch {
        if ($isNew) { $script:State.tasks = $before }
        else { foreach ($key in $original.Keys) { $Task[$key] = $original[$key] } }
        [void][System.Windows.MessageBox]::Show($script:Window, ('提醒保存失败：' + $_.Exception.Message), '个人工作台')
        return $null
    }
    if ($Due -le [datetimeoffset]::Now) { [void][System.Windows.MessageBox]::Show('取样时间已过，该待办已列入逾期。', '个人工作台') }
    if ($isNew) { Set-TodoFilter 'All'; Select-TodoRow $t } else { Update-Todo }
    Update-Overview
    if ($isNew) { return $t }
    return $Task
}
function Initialize-Bake {
    $u = $script:Ui
    foreach ($name in @($script:Presets | ForEach-Object { $_.condition } | Select-Object -Unique)) { [void]$u.BakeFixedCondition.Items.Add($name) }
    [void]$u.BakeFixedCondition.Items.Add('自定义时长')
    $u.BakeFixedCondition.SelectedIndex = 0
    [void](Select-ComboText $u.BakeTargetUnit '年')
    [void](Select-ComboText $u.BakePrevUnit '小时')
    [void](Select-ComboText $u.BakeFixedTemp '125°C')
    foreach ($c in @($u.BakeSample, $u.BakeStageTemp, $u.BakeEa, $u.BakeTargetTemp, $u.BakeTargetDuration, $u.BakePrevTemp, $u.BakePrevDuration, $u.BakeCustomTemp, $u.BakeHours, $u.BakeMinutes, $u.BakePutTime)) {
        $c.Add_TextChanged({ Update-Bake })
    }
    $u.BakePutDate.Add_SelectedDateChanged({ Update-Bake })
    foreach ($c in @($u.BakeTargetUnit, $u.BakePrevUnit, $u.BakeFixedTemp, $u.BakeFixedCondition)) { $c.Add_SelectionChanged({ Update-Bake }) }
    $u.BakePrevOn.Add_Checked({ Update-Bake }); $u.BakePrevOn.Add_Unchecked({ Update-Bake })
    $u.BakeTabStage.Add_Checked({ if (-not $script:Navigating) { Set-BakeMode 'Stage' } })
    $u.BakeTabFixed.Add_Checked({ if (-not $script:Navigating) { Set-BakeMode 'Fixed' } })
    $u.BakeNow.Add_Click({
            $now = [datetime]::Now
            $script:Ui.BakePutDate.SelectedDate = $now.Date
            $script:Ui.BakePutTime.Text = $now.ToString('HH:mm')
        })
    $u.BakeSave.Add_Click({
            $b = $script:Bake
            if ($b.Result) {
                $saved = Save-BakeReminder $b.Task $b.Result.Bake $b.Result.Due
                if ($saved) { Load-Bake $saved; $script:Ui.BakeHeading.Text = '提醒已保存' }
            }
        })
    $u.BakeNew.Add_Click({ Load-Bake $null })
    $u.BakeView.Add_Click({ if ($script:Bake.Task) { Show-BoundTodo $script:Bake.Task } })
    Load-Bake $null
}

# ------------------------------ NAND 计时 ------------------------------
$script:NandChainCode = @'
param($AppDir, $ChainId, $Segments, $MainJson, $Estimates, $ExternalWait, $NowIso, $PlanRoot)
$ErrorActionPreference = 'Stop'
. (Join-Path $AppDir 'NandParser.ps1')
. (Join-Path $AppDir 'NandTiming.ps1')
$now = [datetime]::Parse($NowIso, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind)
$plans = @{}
$getPlan = {
    param([string]$Path)
    $full = [System.IO.Path]::GetFullPath($Path)
    if (-not $plans.ContainsKey($full)) { $plans[$full] = New-WbPlan $full }
    return $plans[$full]
}
$mainPlan = & $getPlan ([string]$MainJson)
$built = New-Object System.Collections.ArrayList
$prev = $null
foreach ($s in @($Segments)) {
    $session = Read-WbSession ([string]$s['SessionPath'])
    $relation = [string]$s['Relation']; $explicitPlan = $null; $planError = $null
    if ($s['Json']) { $explicitPlan = & $getPlan ([string]$s['Json']) }
    $resolved = $explicitPlan
    if (-not $resolved) {
        $searchFrom = $(if ($prev) { $prev.BasePlan.Path } else { $mainPlan.Path })
        $localPath = Find-WbSessionPlanPath $session $searchFrom $PlanRoot
        if (-not $localPath -and $searchFrom -ne $mainPlan.Path) { $localPath = Find-WbSessionPlanPath $session $mainPlan.Path $PlanRoot }
        if ($localPath) { $resolved = & $getPlan $localPath }
    }
    if ($prev -and -not $resolved -and $session.Script -and $session.Script -ne $prev.Session.Script -and
        [System.IO.Path]::GetFileName($session.Script) -ne $prev.BasePlan.Name) {
        $planError = "$($session.Name) 使用的 JSON 找不到：$([System.IO.Path]::GetFileName($session.Script))。请将它放到设置中的 JSON 脚本目录或所选 JSON 的目录，或以「新脚本段」追加并指定本段 JSON。"
    }
    if ($relation -eq 'NewSegment' -and -not $resolved) { $planError = "$($session.Name) 缺少本段 JSON，请指定后重新计算。" }
    if ($prev -and $resolved -and $resolved.Sha256 -ne $prev.BasePlan.Sha256) { $relation = 'NewSegment' }
    $basePlan = $(if ($resolved) { $resolved } elseif ($prev) { $prev.BasePlan } else { $mainPlan })
    $segmentPlan = $(if ($relation -eq 'NewSegment') { $resolved } else { $explicitPlan })
    $item = @{ Session = $session; Relation = $relation; Plan = $segmentPlan; BasePlan = $basePlan; PlanError = $planError }
    [void]$built.Add($item)
    $prev = $item
}
try {
    $timing = Get-WbTiming -Plan $built[0].BasePlan -Segments @($built) -Now $now -Estimates $Estimates -ExternalWaitMinutes $ExternalWait
    return @{ ChainId = $ChainId; Timing = $timing; Error = $null; MainPlan = $mainPlan }
} catch {
    return @{ ChainId = $ChainId; Timing = $null; Error = $_.Exception.Message; MainPlan = $mainPlan }
}
'@

function Get-NandKey($T) { return (Get-WbBindingKey ([string]$T.Die) $T.Plan.Sha256 $T.Chain[0].Session.Path) }
function Find-BoundTask([string]$Key) {
    $match = $null
    foreach ($t in @($script:State.tasks)) {
        if ($t.kind -ne 'NandEta' -or $null -eq $t.binding) { continue }
        $segments = @($t.binding.segments)
        if (-not $segments.Count) { continue }
        $firstActive = $segments[0]
        foreach ($seg in $segments) { if ($seg.relation -eq 'NewSegment') { $firstActive = $seg } }
        $k = Get-WbBindingKey ([string]$t.binding.die) ([string]$t.binding.planHash) ([string]$firstActive.sessionPath)
        if ($k -ne $Key) { continue }
        if (-not $t.archived -and -not $t.done) { return $t }
        if (-not $match -or ($match.archived -and -not $t.archived)) { $match = $t }
    }
    return $match
}
function Get-BindableTimings {
    $list = @()
    foreach ($r in @($script:Nand.Results)) {
        if ($r -and $r.Timing -and $r.Timing.Complete -and $r.Timing.Eta) { $list += $r.Timing }
    }
    return $list
}
function Update-NandBindActions($Timing = $script:Nand.Timing) {
    $u = $script:Ui
    $u.NandBind.Content = '一键转待办'
    $u.NandBind.IsEnabled = [bool](@(Get-BindableTimings).Count -gt 0)
    $u.NandBindConfirm.Visibility = 'Visible'
    $u.NandBindConfirm.Content = '确认…'
    $u.NandBindConfirm.ToolTip = '将当前计算结果保存到待办'
    $u.NandBindConfirm.IsEnabled = [bool]($Timing -and $Timing.Complete -and $Timing.Eta)
}
function Invalidate-NandWork([string]$Message = '输入已更改，请重新计算。') {
    if ($script:Nand.Busy) { $script:Nand.Generation++; Stop-NandJobs }
    if ($script:Nand.Results.Count -gt 0 -or $null -ne $script:Nand.Timing) {
        $script:Nand.Results = @(); $script:Nand.Timing = $null
        Update-NandSessionRows; Update-NandResultSummary; Clear-NandResultView
        $script:Ui.NandDetail.Text = $Message
        Set-NandDetailState 'Warning'
    }
}
function Clear-NandResultView {
    $script:Nand.Timing = $null
    Set-GridItems $script:Ui.NandStageGrid @()
    $script:Ui.NandStageEmpty.Visibility = 'Visible'
    $script:Ui.NandDetail.Text = ''
    Set-NandDetailState 'Normal'
    Update-NandBindActions
}
function Get-NandResultForChainId([string]$ChainId) {
    foreach ($r in @($script:Nand.Results)) { if ($r.ChainId -eq $ChainId) { return $r } }
    return $null
}
function Get-NandResultForSegmentIndex([int]$Index) {
    if ($Index -lt 0 -or $Index -ge $script:Nand.Segments.Count) { return $null }
    return (Get-NandResultForChainId ([string]$script:Nand.Segments[$Index].ChainId))
}
function Update-NandSessionRows {
    $u = $script:Ui
    $was = $script:Nand.UpdatingList; $script:Nand.UpdatingList = $true
    try {
        $rows = @(); $etaCount = 0
        for ($i = 0; $i -lt $script:Nand.Segments.Count; $i++) {
            $seg = $script:Nand.Segments[$i]
            $name = [System.IO.Path]::GetFileName([string]$seg.SessionPath)
            $r = Get-NandResultForSegmentIndex $i
            $die = '—'; $plan = '—'; $status = '待计算'; $eta = '—'
            if ($seg.Die) { $die = [string]$seg.Die }
            if ($seg.ScriptName) { $plan = [string]$seg.ScriptName }
            if ($seg.HeaderError) { $status = '识别失败：文件缺失或不可读' }
            if ($r -and $r.Error) { $status = '计算失败：' + $r.Error }
            elseif ($r -and $r.Timing) {
                $t = $r.Timing; $die = [string]$t.Die; $plan = [string]$t.Plan.Name
                $status = $(if ($t.Complete -and $t.Eta) { '预计结束' } else { Get-PlanStatusText $t })
                if ($t.Eta) { $eta = Format-WbTime $t.Eta -Seconds; $etaCount++ }
            }
            $rows += (New-Row @{ Index = ($i + 1); FileName = $name; Die = $die; Script = $plan; Status = $status; Eta = $eta; Segment = $seg })
            $script:Nand.ItemTexts += ('[{0}] {1} · Die {2} · {3} · {4} · {5}' -f ($i + 1), $name, $die, $plan, $status, $eta)
        }
        $half = [Math]::Ceiling($rows.Count / 2)
        $leftRows = @(); $rightRows = @()
        for ($k = 0; $k -lt $rows.Count; $k++) { if ($k -lt $half) { $leftRows += $rows[$k] } else { $rightRows += $rows[$k] } }
        Set-GridItems $u.NandSessionGrid $leftRows
        Set-GridItems $u.NandSessionGrid2 $rightRows
        $u.NandSessionEmpty.Visibility = $(if ($script:Nand.Segments.Count -gt 0) { 'Collapsed' } else { 'Visible' })
        $u.NandSessionTitle.Text = "Session 列表（共 $($script:Nand.Segments.Count) 项 · $etaCount 项已得出 ETA）"
    } finally { $script:Nand.UpdatingList = $was }
}
function Get-NandSelection {
    $left = $script:Ui.NandSessionGrid; $right = $script:Ui.NandSessionGrid2
    if ($right.SelectedIndex -ge 0) { return $left.Items.Count + $right.SelectedIndex }
    return $left.SelectedIndex
}
function Set-NandSelection([int]$Index) {
    $left = $script:Ui.NandSessionGrid; $right = $script:Ui.NandSessionGrid2
    if ($Index -lt 0 -or $Index -ge ($left.Items.Count + $right.Items.Count)) { return }
    $was = $script:Nand.UpdatingList; $script:Nand.UpdatingList = $true
    try {
        $left.SelectedIndex = -1; $right.SelectedIndex = -1
        if ($Index -lt $left.Items.Count) { $left.SelectedIndex = $Index; $left.ScrollIntoView($left.Items[$Index]) }
        else { $local = $Index - $left.Items.Count; $right.SelectedIndex = $local; $right.ScrollIntoView($right.Items[$local]) }
    } finally { $script:Nand.UpdatingList = $was }
    if (-not $was) { Select-NandResult }
}
function Select-NandResult {
    if ($script:Nand.UpdatingList) { return }
    $idx = Get-NandSelection
    if ($idx -lt 0 -or $idx -ge $script:Nand.Segments.Count) { return }
    $seg = $script:Nand.Segments[$idx]
    $script:Nand.SelectedChain = [string]$seg.ChainId
    $r = Get-NandResultForSegmentIndex $idx
    if ($r -and $r.Timing) {
        $script:Nand.Timing = $r.Timing
        Update-NandResultSummary
        Update-NandView
    } else {
        Clear-NandResultView
        Update-NandResultSummary
        if ($r -and $r.Error) { $script:Ui.NandDetail.Text = '当前 session 计算失败：' + $r.Error; Set-NandDetailState 'Error' }
    }
}
function Update-NandResultSummary {
    $u = $script:Ui; $t = $script:Nand.Timing
    if (-not $t) {
        $u.NandEta.Text = '—'; $u.NandDie.Text = '—'; $u.NandObserved.Text = '—'; $u.NandTotal.Text = '—'; $u.NandLast.Text = '—'
        $u.NandEtaSub.Text = ''; $u.NandFlow.Text = ''; $u.NandObservedSub.Text = ''; $u.NandTotalSub.Text = ''; $u.NandLastSub.Text = ''
        return
    }
    $u.NandEta.Text = $(if ($t.Eta) { Format-WbTime $t.Eta } else { '暂无法估算' })
    $u.NandEtaSub.Text = $(if ($t.Eta) { '剩余 ' + (Format-WbDuration ($t.KnownSeconds + $t.ExternalWaitSeconds)) } elseif ($t.Unknown) { '缺少估算依据' } else { '暂无 ETA' })
    $u.NandEtaSub.ToolTip = Get-PlanStatusText $t
    $u.NandDie.Text = 'Die ' + $t.Die
    $u.NandFlow.Text = [string]$t.FlowName
    $u.NandObserved.Text = Format-WbDuration $t.ObservedSeconds
    $u.NandObservedSub.Text = '首末跨度 ' + (Format-WbDuration $t.WallSeconds)
    # 总时长 = 首条日志记录 → 预计结束；没有完整 ETA 时不显示估算值
    if ($t.Eta -and $t.FirstEventTime) {
        $u.NandTotal.Text = Format-WbDuration ($t.Eta - $t.FirstEventTime).TotalSeconds
        $u.NandTotalSub.Text = '起 ' + $t.FirstEventTime.ToString('MM-dd HH:mm')
    }
    else {
        $u.NandTotal.Text = '—'
        $u.NandTotalSub.Text = '待完整 ETA'
    }
    $u.NandLast.Text = $(if ($t.LastEventTime) { $t.LastEventTime.ToString('MM-dd HH:mm:ss') } else { '—' })
    $u.NandLastSub.Text = [string]$t.LatestSessionName
}
function Update-NandView {
    $t = $script:Nand.Timing
    if ($null -eq $t) { return }
    $u = $script:Ui
    $rows = @()
    foreach ($st in $t.Stages) {
        $kindText = $(if ($st.Kind -eq 'Cycle') { '循环' } else { '单次' })
        $doneText = ''
        if ($st.Kind -eq 'Cycle') {
            $progressText = $(if ($st.Segments -eq 0) { '0' } else { [string]$st.Progress })
            $doneText = "$progressText / $([int]$st.Duplication)"
        }
        $obsText = '—'
        if ($null -ne $st.ObservedFirst) { $obsText = (Format-WbTime $st.ObservedFirst -Seconds) + ' ~ ' + (Format-WbTime $st.ObservedLast -Seconds) }
        $estText = $(if ($script:Nand.Estimates.ContainsKey($st.Key)) { [string]$script:Nand.Estimates[$st.Key] } else { '' })
        $canEstimate = ($st.Kind -eq 'Once' -and ($st.Status -eq 'Unknown' -or $st.Status -eq 'UserEstimate'))
        $statusText = Get-StageStatusText $st.Status
        $statusBrush = $(if ($st.Status -eq 'Done') { Get-Brush 'Brush.Green' } elseif ($st.Status -in @('Estimated', 'UserEstimate')) { Get-Brush 'Brush.Accent' } elseif ($st.Status -in @('NeedsConfirm', 'Unknown')) { Get-Brush 'Brush.Orange' } else { Get-Brush 'Brush.TextMuted' })
        $rows += (New-Row @{
                Index = $st.Index; Stage = ($st.Key + '  (' + $st.Folder + ')'); Kind = $kindText; Progress = $doneText
                ObservedRange = $obsText; Observed = (Format-WbDuration $st.ObservedSeconds); Remaining = (Format-WbDuration $st.RemainingSeconds)
                StatusText = $statusText; StatusBrush = $statusBrush; EstimateText = $estText; EstimateReadOnly = (-not $canEstimate); StageKey = $st.Key; StageInfo = $st
            })
    }
    $script:Nand.UpdatingList = $true
    try { Set-GridItems $u.NandStageGrid $rows } finally { $script:Nand.UpdatingList = $false }
    $u.NandStageEmpty.Visibility = $(if ($rows.Count -gt 0) { 'Collapsed' } else { 'Visible' })
    Update-NandBindActions
    Update-NandDetail
}
function Update-NandDetail {
    $t = $script:Nand.Timing
    if ($null -eq $t) { return }
    $g = $script:Ui.NandStageGrid
    $st = $null
    if ($g.SelectedItem -and $g.SelectedItem.PSObject.Properties['StageInfo']) { $st = $g.SelectedItem.StageInfo }
    $sb = New-Object System.Text.StringBuilder
    if ($null -ne $st) {
        [void]$sb.AppendLine("阶段 $($st.Index)：$($st.Key)（$($st.Folder)）  ——  $(Get-StageStatusText $st.Status)")
        if ($st.Matched -eq 'folder') { [void]$sb.AppendLine('匹配方式：日志中没有该步骤键，按唯一的 folder 名称匹配') }
        if ($st.Kind -eq 'Cycle') {
            if ($st.Segments -eq 0) {
                [void]$sb.AppendLine("循环阶段：duplication = $([int]$st.Duplication) 次/Block，delay = $($st.DelayMs) ms，JSON 计划使用 $($st.N) 个 Block")
                [void]$sb.AppendLine("本阶段尚未开始：目标 $([int]$st.Duplication) 次/Block，剩余时间按 JSON 中的 Block 数估算")
            } else {
                [void]$sb.AppendLine("循环阶段：duplication = $([int]$st.Duplication) 次/Block，delay = $($st.DelayMs) ms，日志中观测到 $($st.N) 个 Block")
                [void]$sb.AppendLine("本阶段已完成：$($st.Progress) 次 / 目标 $([int]$st.Duplication) 次（各 Block 进度 $($st.Progress) ~ $($st.ProgressMax)）")
            }
            if ($null -ne $st.Evidence) {
                $ev = $st.Evidence
                [void]$sb.AppendLine("测速检查点：cycle $($ev.FromCycle) @ $(Format-WbTime $ev.FromTime -Seconds) → cycle $($ev.ToCycle) @ $(Format-WbTime $ev.ToTime -Seconds)，共 $($ev.DeltaCycles) 轮、$([int]$ev.DeltaSeconds) 秒")
            }
            if ($null -ne $st.RateSeconds) {
                [void]$sb.AppendLine(("速率：每 Block 每轮 {0:N3} 秒（{1}）" -f $st.RateSeconds, $st.RateSource))
                [void]$sb.AppendLine("剩余 = 剩余轮数 × (Block 数 × 速率 + delay) = $(Format-WbDuration $st.RemainingSeconds)")
            }
        }
        if ($null -ne $st.ObservedFirst) {
            [void]$sb.AppendLine("已观测：$(Format-WbTime $st.ObservedFirst -Seconds) ~ $(Format-WbTime $st.ObservedLast -Seconds)，计 $(Format-WbDuration $st.ObservedSeconds)")
        }
        if ($st.Status -eq 'Estimated' -and $st.Kind -eq 'Once') { [void]$sb.AppendLine("依据：$($st.RateSource)，剩余 $(Format-WbDuration $st.RemainingSeconds)") }
        if ($st.Status -eq 'UserEstimate') { [void]$sb.AppendLine("依据：用户填写的预计时长，剩余 $(Format-WbDuration $st.RemainingSeconds)") }
        if ($st.Note) { [void]$sb.AppendLine("说明：$($st.Note)") }
    }
    $historyText = $(if ($t.PreviousSegments.Count -gt 0) { "，另有 $($t.PreviousSegments.Count) 个旧段作参考" } else { '' })
    [void]$sb.AppendLine("时间基准：$($t.LatestSessionName) 的最后记录 $(Format-WbTime $t.LastEventTime -Seconds)；$(Get-PlanStatusText $t)")
    [void]$sb.AppendLine("--- 当前结果：流程 $($t.FlowName)，Die $($t.Die)，项目 $($t.Plan.Name)，当前脚本 session $($t.Chain.Count) 个$historyText，当前脚本有效观测 $(Format-WbDuration $t.ObservedSeconds)（首末跨度 $(Format-WbDuration $t.WallSeconds)）")
    if ($t.Eta -and $t.FirstEventTime) { [void]$sb.AppendLine("总时长：首条记录 $(Format-WbTime $t.FirstEventTime -Seconds) → 预计结束 $(Format-WbTime $t.Eta -Seconds)，计 $(Format-WbDuration ($t.Eta - $t.FirstEventTime).TotalSeconds)") }
    foreach ($gp in @($t.Gaps)) {
        if ($gp.Seconds -gt 1800) { [void]$sb.AppendLine("空档：$($gp.From) → $($gp.To) 之间 $(Format-WbDuration $gp.Seconds) 未计入机台耗时") }
    }
    if ($t.ExternalWaitSeconds -gt 0) { [void]$sb.AppendLine("已计入用户填写的计划外等待 $(Format-WbDuration $t.ExternalWaitSeconds)，不计入机台观测") }
    foreach ($d in @($t.Diagnostics)) { [void]$sb.AppendLine("提示：$d") }
    if ($t.Evidence) { [void]$sb.AppendLine("完成依据：$($t.Evidence)") }
    $script:Ui.NandDetail.Text = $sb.ToString().TrimEnd()
    $detailState = 'Normal'
    if ($t.Status -eq 'NeedsConfirm' -or @($t.Stages | Where-Object { $_.Status -eq 'NeedsConfirm' }).Count -gt 0) { $detailState = 'Warning' }
    Set-NandDetailState $detailState
}
function Apply-NandResults($Results, [string]$SelectedChain) {
    $script:Nand.Results = @($Results)
    $script:Nand.Plan = $null
    foreach ($r in @($Results)) { if ($r.MainPlan) { $script:Nand.Plan = $r.MainPlan; break } }
    $script:Nand.SelectedChain = $SelectedChain
    $script:Nand.ItemTexts = @()
    Update-NandSessionRows
    $idx = 0
    for ($i = 0; $i -lt $script:Nand.Segments.Count; $i++) {
        if ([string]$script:Nand.Segments[$i].ChainId -eq $SelectedChain) { $idx = $i; break }
    }
    Set-NandSelection $idx
    Select-NandResult
}
function Stop-NandJobs {
    $n = $script:Nand
    foreach ($job in @($n.Jobs)) {
        try { $job.Ps.Stop() } catch { }
        try { $job.Ps.Dispose() } catch { }
    }
    if ($n.Pool) { try { $n.Pool.Close() } catch { }; try { $n.Pool.Dispose() } catch { } }
    $n.Jobs = @(); $n.Pool = $null; $n.Busy = $false
    if ($script:NandTimer) { $script:NandTimer.Stop() }
    if ($script:Ui.NandRecalc) { $script:Ui.NandRecalc.IsEnabled = $true }
}
function Get-NandInputSnapshot {
    $json = $script:Ui.NandJson.Text.Trim()
    if (-not $json) { throw '请选择测试 JSON。' }
    if ($script:Nand.Segments.Count -eq 0) { throw '请先选择 session 日志。' }
    $ext = 0.0
    $extText = $script:Ui.NandWait.Text.Trim()
    if ($extText -and (-not [double]::TryParse($extText, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$ext) -or $ext -lt 0)) { throw '计划外等待必须是不小于 0 的分钟数。' }
    for ($i = 0; $i -lt $script:Nand.Segments.Count; $i++) {
        if (-not $script:Nand.Segments[$i].ChainId) { $script:Nand.Segments[$i].ChainId = [guid]::NewGuid().ToString('N') }
    }
    $groups = [ordered]@{}
    foreach ($s in $script:Nand.Segments) {
        $id = [string]$s.ChainId
        if (-not $groups.Contains($id)) { $groups[$id] = New-Object System.Collections.ArrayList }
        [void]$groups[$id].Add(@{ SessionPath = [string]$s.SessionPath; Relation = [string]$s.Relation; Json = [string]$s.Json; ChainId = $id })
    }
    return @{ Json = $json; External = $ext; Groups = $groups; PlanRoot = [string]$script:State.settings.planRoot }
}
function Start-NandRecalc {
    $n = $script:Nand
    try { $snap = Get-NandInputSnapshot } catch {
        $script:Ui.NandDetail.Text = $_.Exception.Message
        Set-NandDetailState 'Error'
        return
    }
    $prevChain = [string]$n.SelectedChain
    if (-not $prevChain) {
        $selRow = $script:Ui.NandSessionGrid.SelectedItem
        if (-not $selRow) { $selRow = $script:Ui.NandSessionGrid2.SelectedItem }
        if ($selRow) { $prevChain = [string]$selRow.Segment.ChainId }
    }
    Stop-NandJobs
    $n.Generation++
    $gen = $n.Generation
    $n.Busy = $true
    $script:Ui.NandRecalc.IsEnabled = $false
    Set-NandDetailState 'Loading'
    $script:Ui.NandDetail.Text = '正在后台读取全部 session 并分别计算，大文件请稍候…'
    $script:Ui.StatusText.Text = '正在后台计算 NAND 计时…'
    Set-DynamicForeground $script:Ui.StatusText 'Brush.TextMuted'
    $n.Jobs = @()
    try {
        $n.Pool = [runspacefactory]::CreateRunspacePool(1, [math]::Min(4, [math]::Max(1, $snap.Groups.Count)))
        $n.Pool.Open()
        $nowIso = [datetime]::Now.ToString('o')
        foreach ($chainId in @($snap.Groups.Keys)) {
            $segs = @($snap.Groups[$chainId])
            $ps = [powershell]::Create()
            $ps.RunspacePool = $n.Pool
            [void]$ps.AddScript($script:NandChainCode).AddArgument($script:AppDir).AddArgument($chainId).AddArgument($segs).AddArgument($snap.Json).AddArgument($n.Estimates).AddArgument($snap.External).AddArgument($nowIso).AddArgument($snap.PlanRoot)
            $n.Jobs += @{ ChainId = $chainId; Ps = $ps; Async = $ps.BeginInvoke() }
        }
        $n.Generation = $gen
        if (-not $script:NandTimer) {
            $script:NandTimer = New-Object System.Windows.Threading.DispatcherTimer
            $script:NandTimer.Interval = [TimeSpan]::FromMilliseconds(100)
            $script:NandTimer.Add_Tick({ Complete-NandRecalcIfReady })
        }
        $script:NandTimer.Start()
    } catch {
        Stop-NandJobs
        $script:Ui.NandDetail.Text = '无法启动后台计算：' + $_.Exception.Message
        Set-NandDetailState 'Error'
    }
}
function Complete-NandRecalcIfReady {
    $n = $script:Nand
    if (-not $n.Busy -or $n.Jobs.Count -eq 0) { return }
    foreach ($job in @($n.Jobs)) { if (-not $job.Async.IsCompleted) { return } }
    $gen = $n.Generation
    $results = @()
    foreach ($job in @($n.Jobs)) {
        try {
            $out = $job.Ps.EndInvoke($job.Async)
            $res = $(if (@($out).Count -gt 0) { @($out)[0] } else { $null })
            if ($null -eq $res) { $res = @{ ChainId = $job.ChainId; Timing = $null; Error = '后台计算没有返回结果'; MainPlan = $null } }
            $results += $res
        } catch {
            $results += @{ ChainId = $job.ChainId; Timing = $null; Error = $_.Exception.Message; MainPlan = $null }
        } finally {
            try { $job.Ps.Dispose() } catch { }
        }
    }
    try { $n.Pool.Close() } catch { }
    try { $n.Pool.Dispose() } catch { }
    $n.Pool = $null; $n.Jobs = @(); $n.Busy = $false
    if ($script:NandTimer) { $script:NandTimer.Stop() }
    $script:Ui.NandRecalc.IsEnabled = $true
    if ($gen -ne $n.Generation) { return }
    $selectedChain = [string]$n.SelectedChain
    Apply-NandResults $results $selectedChain
    Update-StatusBar
}
function Invoke-NandRecalcSync {
    $snap = Get-NandInputSnapshot
    $nowIso = [datetime]::Now.ToString('o')
    $results = @()
    $block = [scriptblock]::Create($script:NandChainCode)
    foreach ($chainId in @($snap.Groups.Keys)) {
        $segs = @($snap.Groups[$chainId])
        try {
            $r = & $block $script:AppDir $chainId $segs $snap.Json $script:Nand.Estimates $snap.External $nowIso $snap.PlanRoot
            $results += $r
        } catch { $results += @{ ChainId = $chainId; Timing = $null; Error = $_.Exception.Message; MainPlan = $null } }
    }
    Apply-NandResults $results ([string]$script:Nand.SelectedChain)
}

function Show-BoundTodo($Task) {
    Show-Page 'Todo'
    Set-TodoFilter 'All'
    if ($Task.archived) { $script:ShowArchive = $true; Update-Todo }
    Select-TodoRow $Task
}
function New-EtaBinding($t) {
    $segs = @()
    foreach ($s in (@($t.PreviousSegments) + @($t.Chain))) {
        $json = $(if ($s.Plan) { $s.Plan.Path } elseif ($segs.Count -eq 0 -and $s.BasePlan) { $s.BasePlan.Path } else { '' })
        $segs += @{ sessionPath = $s.Session.Path; relation = $s.Relation; json = $json }
    }
    $scriptText = [string]$t.Chain[0].Session.Script
    if (-not $scriptText) { $scriptText = $t.Plan.Path }
    return @{ die = [string]$t.Die; script = $scriptText; planPath = $t.Plan.Path; planHash = $t.Plan.Sha256; segments = $segs; lastEventTime = $t.LastEventTime.ToString('o'); eta = $null; pending = $null; pendingSession = $null }
}
function New-EtaTaskFromTiming($t, [string]$Title, [bool]$AutoSync, [string]$Notes) {
    return New-WbTask -Title $Title -Due ([datetimeoffset]$t.Eta) -Kind 'NandEta' -Binding (New-EtaBinding $t) -AutoSync $AutoSync -Notes $Notes
}
function Save-NewEtaTasks($Tasks) {
    $previousTasks = $script:State.tasks
    $script:State.tasks = @($previousTasks) + @($Tasks)
    try { Save-WbState $script:StateDir $script:State }
    catch {
        $script:State.tasks = $previousTasks
        [void][System.Windows.MessageBox]::Show($script:Window, ('待办保存失败：' + $_.Exception.Message), '个人工作台')
        return $false
    }
    return $true
}
function Update-EtaTaskFromTiming($Task, $Timing) {
    $replacement = $Task.Clone()
    $replacement.due = ([datetimeoffset]$Timing.Eta).ToString('o')
    $replacement.binding = New-EtaBinding $Timing
    $replacement.binding.eta = $replacement.due
    $replacement.lastAutoUpdate = [datetimeoffset]::Now.ToString('o')
    return $replacement
}
function Bind-EtaTask([switch]$ConfirmOptions) {
    if ($ConfirmOptions) {
        $t = $script:Nand.Timing
        if ($null -eq $t) { return }
        $existing = Find-BoundTask (Get-NandKey $t)
        if (-not $t.Complete -or -not $t.Eta) { return }
        if ($existing) {
            $previousTasks = $script:State.tasks
            try {
                $updated = Update-EtaTaskFromTiming $existing $t
                $script:State.tasks = @($previousTasks | ForEach-Object { if ($_.id -eq $existing.id) { $updated } else { $_ } })
                Save-WbState $script:StateDir $script:State
            }
            catch {
                $script:State.tasks = $previousTasks
                [void][System.Windows.MessageBox]::Show($script:Window, ('待办更新失败：' + $_.Exception.Message), '个人工作台')
                return
            }
            Update-NandBindActions; Update-Overview
            Show-BoundTodo $updated
            return
        }
        $options = Show-EtaDialog $t "Die$($t.Die) $($t.FlowName)（$($t.Plan.Name)）"
        if (-not $options) { return }
        $task = New-EtaTaskFromTiming $t $options.Title $options.AutoSync $options.Notes
        if (-not (Save-NewEtaTasks @($task))) { return }
        Update-NandBindActions; Update-Overview
        Show-BoundTodo $task
        return
    }
    # 一键保存全部完整结果：已有项目更新，新项目创建；整批保存失败时恢复原任务列表。
    $timings = @(Get-BindableTimings)
    if ($timings.Count -eq 0) { return }
    $previousTasks = $script:State.tasks
    $saved = @()
    try {
        foreach ($t in $timings) {
            $existing = Find-BoundTask (Get-NandKey $t)
            if ($existing) {
                $task = Update-EtaTaskFromTiming $existing $t
                $script:State.tasks = @($script:State.tasks | ForEach-Object { if ($_.id -eq $existing.id) { $task } else { $_ } })
            } else {
                $task = New-EtaTaskFromTiming $t "Die$($t.Die) $($t.FlowName)（$($t.Plan.Name)）" $true ''
                $script:State.tasks = @($script:State.tasks) + @($task)
            }
            $saved += $task
        }
        Save-WbState $script:StateDir $script:State
    } catch {
        $script:State.tasks = $previousTasks
        [void][System.Windows.MessageBox]::Show($script:Window, ('待办保存失败：' + $_.Exception.Message), '个人工作台')
        return
    }
    Update-NandBindActions; Update-Overview
    Show-BoundTodo $saved[0]
}
function Open-Binding($Task) {
    $b = $Task.binding
    if ($script:Nand.Busy) { $script:Nand.Generation++; Stop-NandJobs }
    $script:Nand.Segments = @(); $script:Nand.Timing = $null; $script:Nand.Results = @(); $script:Nand.Estimates = @{}
    $script:Ui.NandWait.Text = ''
    $chainId = [guid]::NewGuid().ToString('N')
    foreach ($s in @($b.segments)) {
        $script:Nand.Segments += (New-NandSegment ([string]$s.sessionPath) ([string]$s.relation) ([string]$s.json) $chainId)
    }
    $script:Ui.NandJson.Text = [string]$b.planPath
    Update-NandSessionRows
    Show-Page 'Nand'
    Start-NandRecalc
}
function New-NandSegment([string]$Path, [string]$Relation, [string]$Json, [string]$ChainId) {
    $seg = @{ SessionPath = $Path; Relation = $Relation; Json = $Json; ChainId = $ChainId; Die = $null; ScriptName = $null; HeaderError = $null }
    try {
        $h = Read-WbSessionHeader $Path
        if ($h.Die) { $seg.Die = [string]$h.Die }
        if ($h.Script) { $seg.ScriptName = [System.IO.Path]::GetFileName([string]$h.Script) }
    } catch { $seg.HeaderError = [string]$_.Exception.Message }
    return $seg
}
function Add-NandSessions([string[]]$Paths, [string]$Relation, [string]$Json, [string]$ChainId = '', [switch]$RefreshJson) {
    if ($script:Nand.Busy) { $script:Nand.Generation++; Stop-NandJobs }
    foreach ($p in $Paths) {
        $id = $(if ($ChainId) { $ChainId } else { [guid]::NewGuid().ToString('N') })
        $script:Nand.Segments = @($script:Nand.Segments) + @(New-NandSegment $p $Relation $Json $id)
    }
    $script:Nand.Results = @(); $script:Nand.Timing = $null; $script:Nand.ItemTexts = @()
    Update-NandSessionRows; Update-NandResultSummary
    Clear-NandResultView
    Set-NandDetailState 'Normal'
    $script:Ui.NandDetail.Text = "已选择 $($script:Nand.Segments.Count) 个 session，点击「计算」生成全部结果。"
    # JSON 跟随 session：未选择时自动填入；整批更换（RefreshJson）时按新批次头脚本刷新，解析不到则清空旧批次 JSON
    if ($Paths.Count -gt 0 -and ($RefreshJson -or -not $script:Ui.NandJson.Text.Trim())) {
        $planRoot = [string]$script:State.settings.planRoot
        $found = $false
        foreach ($p in $Paths) {
            try {
                $resolved = Find-WbSessionPlanPath (Read-WbSessionHeader $p) '' $planRoot
                if ($resolved) { $script:Ui.NandJson.Text = $resolved; $found = $true; break }
            } catch { }
        }
        if ($RefreshJson -and -not $found) { $script:Ui.NandJson.Text = '' }
    }
}

# ------------------------------ 设置与同步 ------------------------------
function Update-Settings {
    $u = $script:Ui
    $u.SettingsRoot.Text = [string]$script:State.settings.logRoot
    $u.SettingsPlanRoot.Text = [string]$script:State.settings.planRoot
    $planRoot = [string]$script:State.settings.planRoot
    if ($planRoot -and [System.IO.Directory]::Exists($planRoot)) {
        $u.SettingsPlanHint.Text = '目录可以访问；解析日志脚本时优先在这里（含子目录）查找同名 JSON。'
        Set-DynamicForeground $u.SettingsPlanHint 'Brush.Green'
    }
    elseif ($planRoot) {
        $u.SettingsPlanHint.Text = "无法访问：$planRoot"
        Set-DynamicForeground $u.SettingsPlanHint 'Brush.Orange'
    }
    else {
        $u.SettingsPlanHint.Text = '解析 session 日志里的 <Script> 时，先在这个目录（含子目录）按同名 JSON 查找，再回退到所选 JSON 目录和日志目录。'
        Set-DynamicForeground $u.SettingsPlanHint 'Brush.TextMuted'
    }
    $last = '尚未检查'
    if ($script:State.lastSync) { $last = ([datetimeoffset]::Parse([string]$script:State.lastSync)).LocalDateTime.ToString('yyyy-MM-dd HH:mm') }
    $u.SettingsLast.Text = '打开时检查一次，之后每 30 分钟检查；上次检查：' + $last
    $msgs = @($script:State.syncMessages)
    $u.SettingsMessages.Text = $(if ($msgs.Count -eq 0) { '（暂无）' } else { ($msgs -join "`r`n") })
    $root = [string]$script:State.settings.logRoot
    if ($root -and [System.IO.Directory]::Exists($root)) { $u.SettingsTest.Text = '目录可以访问'; Set-DynamicForeground $u.SettingsTest 'Brush.Green' }
    elseif ($root) { $u.SettingsTest.Text = "无法访问：$root（已保留上次 ETA）"; Set-DynamicForeground $u.SettingsTest 'Brush.Orange' }
    else { $u.SettingsTest.Text = '尚未设置；只扫描该目录及其子目录中的 session*.dat。'; Set-DynamicForeground $u.SettingsTest 'Brush.TextMuted' }
    $rec = ''
    if ($script:Load.Recovered) { $rec = '主状态文件无法读取，已从上一份备份恢复。' }
    elseif ($script:Load.Errors.Count -gt 0) { $rec = '状态文件无法读取且没有可用备份，已新建空状态。' }
    $u.SettingsRecovery.Text = $rec
    $u.SettingsRecovery.Visibility = $(if ($rec) { 'Visible' } else { 'Collapsed' })
    $u.SettingsDataPath.Text = '数据位置：' + $script:StateDir
    $u.SettingsDataPath.ToolTip = $script:StateDir
    Update-StatusBar
}
function Save-SettingsRoot {
    $script:State.settings.logRoot = $script:Ui.SettingsRoot.Text.Trim()
    $script:Sync.Cache = @{}
    Save-State
    Start-SyncScan $false
    Update-Settings
}
function Save-SettingsPlanRoot {
    $script:State.settings.planRoot = $script:Ui.SettingsPlanRoot.Text.Trim()
    Save-State
    Update-Settings
}
function Initialize-Settings {
    $u = $script:Ui
    $u.SettingsBrowse.Add_Click({
            $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
            try {
                $dlg.Description = '选择统一日志目录'
                if ([System.IO.Directory]::Exists($script:Ui.SettingsRoot.Text)) { $dlg.SelectedPath = $script:Ui.SettingsRoot.Text }
                if ($dlg.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) { $script:Ui.SettingsRoot.Text = $dlg.SelectedPath }
            } finally { $dlg.Dispose() }
        })
    $u.SettingsOpen.Add_Click({
            $path = $script:Ui.SettingsRoot.Text.Trim()
            if ([System.IO.Directory]::Exists($path)) { Start-Process explorer.exe -ArgumentList ('"' + $path + '"') }
            else { [void][System.Windows.MessageBox]::Show('目录不存在或无法访问。', '个人工作台') }
        })
    $u.SettingsSave.Add_Click({ Save-SettingsRoot })
    $u.SettingsPlanBrowse.Add_Click({
            $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
            try {
                $dlg.Description = '选择存放测试 JSON 脚本的目录'
                if ([System.IO.Directory]::Exists($script:Ui.SettingsPlanRoot.Text)) { $dlg.SelectedPath = $script:Ui.SettingsPlanRoot.Text }
                if ($dlg.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) {
                    $script:Ui.SettingsPlanRoot.Text = $dlg.SelectedPath
                    Save-SettingsPlanRoot
                }
            } finally { $dlg.Dispose() }
        })
    $u.SettingsPlanSave.Add_Click({ Save-SettingsPlanRoot })
    $u.SettingsPlanRoot.Add_KeyDown({
            param($s, $e)
            if ($e.Key -eq [System.Windows.Input.Key]::Enter) { Save-SettingsPlanRoot; $e.Handled = $true }
        })
    $u.SettingsRoot.Add_KeyDown({
            param($s, $e)
            if ($e.Key -eq [System.Windows.Input.Key]::Enter) { Save-SettingsRoot; $e.Handled = $true }
        })
    $u.SettingsOpenData.Add_Click({
            if (-not [System.IO.Directory]::Exists($script:StateDir)) { [void][System.IO.Directory]::CreateDirectory($script:StateDir) }
            Start-Process explorer.exe -ArgumentList ('"' + $script:StateDir + '"')
        })
    $u.SettingsCopyPath.Add_Click({
            try { [System.Windows.Clipboard]::SetText($script:StateDir) }
            catch { [void][System.Windows.MessageBox]::Show('复制路径失败：' + $_.Exception.Message, '个人工作台') }
        })
    Update-Settings
}

$script:SyncCode = @'
param($root, $statePath, $cache, $appDir, $nowIso)
$ErrorActionPreference = 'Stop'
foreach ($m in 'NandParser', 'NandTiming', 'TaskStore', 'SessionSync') { . (Join-Path $appDir ($m + '.ps1')) }
$loaded = Load-WbState (Split-Path -Parent $statePath)
$now = [datetimeoffset]::Parse($nowIso)
$res = Invoke-WbSyncScan -Root $root -State $loaded.State -Now $now -Cache $cache
$updates = @{}
$pending = @{}
foreach ($t in @($loaded.State.tasks)) {
    if ($t.kind -ne 'NandEta' -or $null -eq $t.binding) { continue }
    if (@($res.Updated) -contains $t.id) { $updates[$t.id] = @{ due = $t.due; lastEventTime = $t.binding.lastEventTime; eta = $t.binding.eta; lastAutoUpdate = $t.lastAutoUpdate } }
    $pending[$t.id] = @{ pending = $t.binding.pending; pendingSession = $t.binding.pendingSession }
}
$res.TaskUpdates = $updates
$res.Pending = $pending
$res.Root = $root
$res.StateDir = (Split-Path -Parent $statePath)
$res
'@
function Start-SyncScan([bool]$Manual) {
    $root = [string]$script:State.settings.logRoot
    if (-not $root) {
        if ($Manual) { [void][System.Windows.MessageBox]::Show('请先在「设置」中选择统一日志目录。', '个人工作台') }
        return
    }
    if ($script:Sync.Busy) { if ($Manual) { $script:Ui.StatusText.Text = '正在检查，请稍候…' }; return }
    try {
        Save-State
        $rs = [runspacefactory]::CreateRunspace()
        $rs.Open()
        $ps = [powershell]::Create()
        $ps.Runspace = $rs
        [void]$ps.AddScript($script:SyncCode).AddArgument($root).AddArgument((Join-Path $script:StateDir 'state.json')).AddArgument($script:Sync.Cache).AddArgument($script:AppDir).AddArgument([datetimeoffset]::Now.ToString('o'))
        $script:Sync.Async = $ps.BeginInvoke(); $script:Sync.Ps = $ps; $script:Sync.Rs = $rs; $script:Sync.Busy = $true
        Update-StatusBar
    } catch {
        $script:Sync.Busy = $false
        if ($script:Sync.Rs) { $script:Sync.Rs.Dispose(); $script:Sync.Rs = $null }
        $script:State.syncMessages = @('无法启动检查：' + $_.Exception.Message)
        Update-StatusBar
    }
}
function Complete-SyncScan {
    $ps = $script:Sync.Ps
    if ($null -eq $ps) { return }
    $res = $null; $err = ''
    try { $out = $ps.EndInvoke($script:Sync.Async); if (@($out).Count -gt 0) { $res = @($out)[0] } } catch { $err = $_.Exception.Message }
    foreach ($e in $ps.Streams.Error) { $err = ($err + ' ' + $e.ToString()).Trim() }
    $ps.Dispose(); $script:Sync.Rs.Dispose()
    $script:Sync.Busy = $false; $script:Sync.Async = $null; $script:Sync.Ps = $null; $script:Sync.Rs = $null
    if ($null -eq $res) {
        $script:State.lastSync = [datetimeoffset]::Now.ToString('o'); $script:State.lastSyncOk = $false
        $script:State.syncMessages = @("检查失败：$err"); $script:State.lastUpdated = 0
    } else {
        # 结果必须对应当前状态目录和当前日志目录，否则丢弃，避免切页或改设置后串结果。
        if ([string]$res.StateDir -ne [string]$script:StateDir -or [string]$res.Root -ne [string]$script:State.settings.logRoot) { return }
        $n = 0
        foreach ($id in @($res.TaskUpdates.Keys)) {
            $u = $res.TaskUpdates[$id]
            $task = Find-WbTask $script:State $id
            if ($null -eq $task -or $task.done -or -not $task.autoSync -or $null -eq $task.binding) { continue }
            $task.due = $u.due; $task.lastAutoUpdate = $u.lastAutoUpdate
            $task.binding.lastEventTime = $u.lastEventTime; $task.binding.eta = $u.eta; $task.binding.pending = $null
            $n++
        }
        foreach ($id in @($res.Pending.Keys)) {
            $task = Find-WbTask $script:State $id
            if ($null -eq $task -or $task.done -or $null -eq $task.binding) { continue }
            $p = $res.Pending[$id]
            if ($p.pendingSession) { $task.binding.pendingSession = $p.pendingSession }
            if ($p.pending) { $task.binding.pending = $p.pending }
        }
        $msgs = @($res.Notes)
        if (-not $res.Ok) { $msgs = @($res.Message) + $msgs }
        elseif ($n -gt 0) { $msgs = @("本次更新了 $n 项待办的截止时间") + $msgs }
        $script:State.lastSync = $res.CheckedAt; $script:State.lastSyncOk = [bool]$res.Ok
        $script:State.syncMessages = $msgs; $script:State.lastUpdated = $n
    }
    Save-State
    if ($script:Ui.PageOverview.Visibility -eq 'Visible') { Update-Overview }
    if ($script:Ui.PageSettings.Visibility -eq 'Visible') { Update-Settings }
}

# ------------------------------ 到期提醒 ------------------------------
function Update-Reminders {
    $now = [datetimeoffset]::Now
    $due = @(Get-WbDueReminders $script:State $now)
    if ($due.Count -eq 0) { return }
    $names = @($due | ForEach-Object { $_.title + '（' + (Get-WbTaskDue $_).LocalDateTime.ToString('MM-dd HH:mm') + '）' })
    $text = '到期提醒（' + $due.Count + '）：' + ($names -join '、')
    $prefix = ''
    if ($script:Load.Recovered) { $prefix = '状态文件主文件无法读取，已从上一份备份恢复。' }
    elseif ($script:Load.Errors.Count -gt 0) { $prefix = '状态文件无法读取且没有可用备份，已新建空状态。' }
    if ($prefix) { $text = $prefix + ' ' + $text }
    $script:Ui.StripText.Text = $text
    $script:Ui.StripPanel.Visibility = 'Visible'
    Register-WbShown $script:State $due $now
    Save-State
}
function Hide-Strip { $script:Ui.StripPanel.Visibility = 'Collapsed' }

# ------------------------------ 主窗口接线 ------------------------------
$script:UiNames = @(
    'RootLayout', 'TitleBar', 'TitleBarHint', 'WinMinimize', 'WinMaximize', 'WinClose',
    'NavOverview', 'NavNand', 'NavBake', 'NavTodo', 'NavSettings', 'NavTodoBadge', 'NavTodoBadgeText', 'ThemeToggle',
    'StripPanel', 'StripText', 'StripView', 'StripOk',
    'PageOverview', 'OverviewTitle', 'OvNand', 'OvBake', 'OvCheck', 'OvNew',
    'KpiTodayCard', 'KpiWeekCard', 'KpiOverdueCard', 'KpiToday', 'KpiWeek', 'KpiOverdue', 'KpiOverdueBar',
    'OverviewGrid', 'OverviewTestGrid', 'OverviewEmpty', 'OverviewTestEmpty',
    'PageNand', 'NandChoose', 'NandResume', 'NandRecalc', 'NandJson', 'NandBrowse', 'NandWait',
    'NandSessionTitle', 'NandRemove', 'NandClear', 'NandSessionGrid', 'NandSessionGrid2', 'NandSessionEmpty',
    'NandEta', 'NandEtaSub', 'NandDie', 'NandFlow', 'NandObserved', 'NandObservedSub', 'NandTotal', 'NandTotalSub', 'NandLast', 'NandLastSub',
    'NandBind', 'NandBindConfirm', 'NandStageGrid', 'NandStageEmpty', 'NandDiagToggle', 'NandDiagPanel', 'NandDetail',
    'PageBake', 'BakeTabStage', 'BakeTabFixed', 'BakeSample', 'BakePutDate', 'BakePutTime', 'BakeNow',
    'BakeStagePanel', 'BakeStageTemp', 'BakeEa', 'BakeTargetTemp', 'BakeTargetDuration', 'BakeTargetUnit',
    'BakePrevOn', 'BakePrevTemp', 'BakePrevDuration', 'BakePrevUnit', 'BakeFixedPanel', 'BakeFixedTemp',
    'BakeCustomTemp', 'BakeFixedCondition', 'BakeHours', 'BakeMinutes', 'BakeHeading', 'BakePreview',
    'BakeDetails', 'BakeGuide', 'BakeWarningPanel', 'BakeWarning', 'BakeSave', 'BakeNew', 'BakeView',
    'PageTodo', 'TodoFilterAll', 'TodoFilterToday', 'TodoFilterWeek', 'TodoFilterOverdue', 'TodoSearch',
    'TodoArchiveToggle', 'TodoNew', 'TodoBakeNew', 'TodoEdit', 'TodoNand', 'TodoArchive', 'TodoUnarchive',
    'TodoDelete', 'TodoArchiveBanner', 'TodoArchiveBannerText', 'TodoTestTitle', 'TodoTestGrid', 'TodoTestEmpty',
    'TodoPersonalTitle', 'TodoPersonalGrid', 'TodoPersonalEmpty',
    'PageSettings', 'SettingsRoot', 'SettingsBrowse', 'SettingsOpen', 'SettingsLast', 'SettingsSave',
    'SettingsTest', 'SettingsMessages', 'SettingsRecovery', 'SettingsDataPath', 'SettingsOpenData', 'SettingsCopyPath',
    'SettingsPlanRoot', 'SettingsPlanBrowse', 'SettingsPlanSave', 'SettingsPlanHint',
    'StatusText', 'StatusRight'
)
function Get-UiElements {
    $missing = @()
    foreach ($n in $script:UiNames) {
        $v = $script:Window.FindName($n)
        if ($null -eq $v) { $missing += $n } else { $script:Ui[$n] = $v }
    }
    if ($missing.Count -gt 0) { throw ('XAML 缺少控件：' + ($missing -join '、')) }
}

function Initialize-Common {
    $u = $script:Ui
    foreach ($pair in @(@('NavOverview', 'Overview'), @('NavNand', 'Nand'), @('NavBake', 'Bake'), @('NavTodo', 'Todo'), @('NavSettings', 'Settings'))) {
        $u[$pair[0]].Add_Checked({ param($s, $e) if (-not $script:Navigating) { Show-Page ([string]$s.Tag) } })
    }
    foreach ($card in @($u.KpiTodayCard, $u.KpiWeekCard, $u.KpiOverdueCard)) {
        $card.Add_MouseLeftButtonUp({
                param($s, $e)
                Show-Page 'Todo'; Set-TodoFilter ([string]$s.Tag); $e.Handled = $true
            })
    }
    $u.TitleBar.Add_MouseLeftButtonDown({
            param($s, $e)
            if ($e.ClickCount -eq 2) { Toggle-Maximize; $e.Handled = $true }
            elseif ($e.LeftButton -eq [System.Windows.Input.MouseButtonState]::Pressed) { try { $script:Window.DragMove() } catch { } }
        })
    $u.WinMinimize.Add_Click({ $script:Window.WindowState = [System.Windows.WindowState]::Minimized })
    $u.WinMaximize.Add_Click({ Toggle-Maximize })
    $u.WinClose.Add_Click({ $script:Window.Close() })
    $script:Window.Add_StateChanged({
            $script:Ui.WinMaximize.Content = $(if ($script:Window.WindowState -eq [System.Windows.WindowState]::Maximized) { [string][char]0xE923 } else { [string][char]0xE922 })
        })
    $u.ThemeToggle.Add_Click({ Switch-Theme })
    $u.StripView.Add_Click({ Show-Page 'Todo'; Set-TodoFilter 'Overdue'; Hide-Strip })
    $u.StripOk.Add_Click({ Hide-Strip })

    $u.OvNand.Add_Click({ Show-Page 'Nand' })
    $u.OvBake.Add_Click({ Show-Page 'Bake' })
    $u.OvCheck.Add_Click({ Start-SyncScan $true })
    $u.OvNew.Add_Click({ Save-Task $null })

    foreach ($g in @($u.OverviewGrid, $u.OverviewTestGrid, $u.TodoTestGrid, $u.TodoPersonalGrid)) {
        $g.AddHandler([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent, [System.Windows.RoutedEventHandler] { param($s, $e) Invoke-GridCheck $s $e }, $true)
        Add-GridDoubleClick $g
        Add-GridContextMenu $g
    }
    $u.TodoSearch.Add_TextChanged({ if ($script:Ui.TodoTestGrid) { Update-Todo } })
    $u.TodoFilterAll.Add_Click({ Set-TodoFilter 'All' })
    $u.TodoFilterToday.Add_Click({ Set-TodoFilter 'Today' })
    $u.TodoFilterWeek.Add_Click({ Set-TodoFilter 'Week' })
    $u.TodoFilterOverdue.Add_Click({ Set-TodoFilter 'Overdue' })
    $u.TodoArchiveToggle.Add_Click({ $script:ShowArchive = -not $script:ShowArchive; Update-Todo })
    $u.TodoNew.Add_Click({ Save-Task $null })
    $u.TodoBakeNew.Add_Click({ Show-Page 'Bake'; Load-Bake $null })
    $u.TodoEdit.Add_Click({
            $t = Get-SelectedTodo
            if ($t) { if ($t.kind -eq 'Bake') { Show-Page 'Bake'; Load-Bake $t } else { Save-Task $t } }
        })
    $u.TodoNand.Add_Click({ $t = Get-SelectedTodo; if ($t -and $t.binding) { Open-Binding $t } })
    $u.TodoArchive.Add_Click({ $t = Get-SelectedTodo; if ($t -and $t.done) { Set-TaskArchived $t $true; Update-Todo; Update-Overview } })
    $u.TodoUnarchive.Add_Click({ $t = Get-SelectedTodo; if ($t) { Set-TaskArchived $t $false; Update-Todo; Update-Overview } })
    $u.TodoDelete.Add_Click({
            $t = Get-SelectedTodo
            if ($t -and [System.Windows.MessageBox]::Show($script:Window, "删除待办「$($t.title)」？", '个人工作台', 'YesNo', 'Question') -eq 'Yes') {
                $script:State.tasks = @($script:State.tasks | Where-Object { $_.id -ne $t.id })
                Save-State; Update-Todo; Update-Overview
            }
        })
    foreach ($g in @($u.TodoTestGrid, $u.TodoPersonalGrid)) {
        $g.Add_SelectionChanged({
                param($s, $e)
                if ($script:UpdatingGrid) { return }
                if ($s.SelectedItem) { foreach ($other in @($script:Ui.TodoTestGrid, $script:Ui.TodoPersonalGrid)) { if ($other -ne $s) { $other.SelectedItem = $null } } }
                Update-TodoActions
            })
    }

    $u.NandChoose.Add_Click({
            $dlg = New-Object Microsoft.Win32.OpenFileDialog
            try {
                $dlg.Filter = 'session 日志|session*.dat|所有文件|*.*'
                $dlg.Multiselect = $true
                $last = [string]$script:State.settings.lastSessionDir
                if ($last -and [System.IO.Directory]::Exists($last)) { $dlg.InitialDirectory = $last }
                elseif ([System.IO.Directory]::Exists([string]$script:State.settings.logRoot)) { $dlg.InitialDirectory = [string]$script:State.settings.logRoot }
                if ($dlg.ShowDialog($script:Window)) {
                    $script:State.settings.lastSessionDir = [System.IO.Path]::GetDirectoryName($dlg.FileNames[0]); Save-State
                    Stop-NandJobs; $script:Nand.Generation++
                    $script:Nand.Segments = @(); Add-NandSessions $dlg.FileNames 'Continue' '' -RefreshJson
                }
            } finally { }
        })
    $u.NandBrowse.Add_Click({
            $dlg = New-Object Microsoft.Win32.OpenFileDialog
            $dlg.Filter = '测试 JSON|*.json|所有文件|*.*'
            $last = [string]$script:State.settings.lastJsonDir
            if ($last -and [System.IO.Directory]::Exists($last)) { $dlg.InitialDirectory = $last }
            if ($dlg.ShowDialog($script:Window)) {
                $script:Ui.NandJson.Text = $dlg.FileName
                $script:State.settings.lastJsonDir = [System.IO.Path]::GetDirectoryName($dlg.FileName); Save-State
            }
        })
    $u.NandRecalc.Add_Click({ Start-NandRecalc })
    $u.NandRemove.Add_Click({
            $idx = Get-NandSelection
            if ($idx -ge 0) {
                $keep = @()
                for ($k = 0; $k -lt $script:Nand.Segments.Count; $k++) { if ($k -ne $idx) { $keep += $script:Nand.Segments[$k] } }
                $script:Nand.Segments = $keep; Stop-NandJobs; $script:Nand.Generation++; $script:Nand.Results = @(); $script:Nand.Timing = $null
                Update-NandSessionRows; Update-NandResultSummary; Clear-NandResultView
            }
        })
    $u.NandClear.Add_Click({
            Stop-NandJobs; $script:Nand.Generation++
            $script:Nand.Segments = @(); $script:Nand.Results = @(); $script:Nand.Timing = $null; $script:Nand.Estimates = @{}
            $script:Ui.NandJson.Text = ''; $script:Ui.NandWait.Text = '0'
            Update-NandSessionRows; Update-NandResultSummary; Clear-NandResultView
            $script:Ui.NandDetail.Text = '请选择 session 日志和测试 JSON。'
        })
    $u.NandResume.Add_Click({
            $r = Show-ResumeDialog
            if ($null -eq $r) { return }
            if ($script:Nand.Segments.Count -eq 0) {
                $script:Nand.Segments = @(New-NandSegment $r.SessionPath 'Continue' '' ([guid]::NewGuid().ToString('N')))
                try {
                    $planRoot = [string]$script:State.settings.planRoot
                    $sc = Find-WbSessionPlanPath (Read-WbSessionHeader $r.SessionPath) '' $planRoot
                    if ($sc) { $script:Ui.NandJson.Text = $sc } elseif ($r.Json) { $script:Ui.NandJson.Text = $r.Json }
                } catch { }
                Update-NandSessionRows; Update-NandResultSummary; Clear-NandResultView
            } else {
                $selected = Get-NandSelection
                if ($selected -lt 0) { $selected = $script:Nand.Segments.Count - 1 }
                $chainId = [string]$script:Nand.Segments[$selected].ChainId
                if (-not $chainId) { $chainId = [guid]::NewGuid().ToString('N'); $script:Nand.Segments[$selected].ChainId = $chainId }
                Add-NandSessions @($r.SessionPath) $r.Relation $r.Json $chainId
                if ($r.Json) { $script:Ui.NandJson.Text = $r.Json }
                Set-NandSelection ($script:Nand.Segments.Count - 1)
                if ([System.IO.File]::Exists($script:Ui.NandJson.Text.Trim())) { Start-NandRecalc }
            }
        })
    $u.NandSessionGrid.Add_SelectionChanged({
            if ($script:Nand.UpdatingList) { return }
            $script:Nand.UpdatingList = $true
            try { $script:Ui.NandSessionGrid2.SelectedIndex = -1 } finally { $script:Nand.UpdatingList = $false }
            Select-NandResult
        })
    $u.NandSessionGrid2.Add_SelectionChanged({
            if ($script:Nand.UpdatingList) { return }
            $script:Nand.UpdatingList = $true
            try { $script:Ui.NandSessionGrid.SelectedIndex = -1 } finally { $script:Nand.UpdatingList = $false }
            Select-NandResult
        })
    $u.NandStageGrid.Add_SelectionChanged({ Update-NandDetail })
    $u.NandStageGrid.AddHandler([System.Windows.UIElement]::LostFocusEvent, [System.Windows.RoutedEventHandler] {
            param($s, $e)
            $tb = $e.OriginalSource
            if ($tb -isnot [System.Windows.Controls.TextBox] -or [string]$tb.Tag -ne 'Estimate') { return }
            if ($script:Nand.UpdatingList -or $null -eq $tb.DataContext) { return }
            $row = $tb.DataContext
            if ($row.EstimateReadOnly) { return }
            $key = [string]$row.StageKey
            $text = ([string]$tb.Text).Trim()
            $old = $(if ($script:Nand.Estimates.ContainsKey($key)) { [string]$script:Nand.Estimates[$key] } else { '' })
            if ($text -eq $old) { return }
            if (-not $text) { $script:Nand.Estimates.Remove($key) }
            else {
                $v = 0.0
                if (-not [double]::TryParse($text, [Globalization.NumberStyles]::Float, [Globalization.CultureInfo]::InvariantCulture, [ref]$v) -or $v -le 0) {
                    [void][System.Windows.MessageBox]::Show('请输入大于 0 的分钟数。', '个人工作台')
                    $tb.Text = $old
                    return
                }
                $script:Nand.Estimates[$key] = $v
            }
            Start-NandRecalc
        }, $true)
    $u.NandStageGrid.AddHandler([System.Windows.UIElement]::PreviewKeyDownEvent, [System.Windows.RoutedEventHandler] {
            param($s, $e)
            if ($e.OriginalSource -is [System.Windows.Controls.TextBox] -and [string]$e.OriginalSource.Tag -eq 'Estimate' -and $e.Key -eq [System.Windows.Input.Key]::Enter) {
                [void]$e.OriginalSource.MoveFocus([System.Windows.Input.TraversalRequest]::new([System.Windows.Input.FocusNavigationDirection]::Next))
                $e.Handled = $true
            }
        }, $true)
    $u.NandDiagToggle.Add_Click({
            $panel = $script:Ui.NandDiagPanel
            $grid = $panel.Parent
            $collapsed = ($panel.Visibility -eq 'Visible')
            $panel.Visibility = $(if ($collapsed) { 'Collapsed' } else { 'Visible' })
            $grid.RowDefinitions[2].MinHeight = $(if ($collapsed) { 0 } else { 120 })
            $grid.RowDefinitions[2].Height = $(if ($collapsed) { [System.Windows.GridLength]::new(0) } else { [System.Windows.GridLength]::new(1.2, [System.Windows.GridUnitType]::Star) })
            $grid.RowDefinitions[1].Height = $(if ($collapsed) { [System.Windows.GridLength]::new(0) } else { [System.Windows.GridLength]::new(6) })
            $script:Ui.NandDiagToggle.Content = $(if ($collapsed) { '展开诊断' } else { '收起诊断' })
        })
    $u.NandBind.Add_Click({ Bind-EtaTask })
    $u.NandBindConfirm.Add_Click({ Bind-EtaTask -ConfirmOptions })
    $u.NandJson.Add_TextChanged({
            if ($script:Nand.Busy) {
                $script:Nand.Generation++; Stop-NandJobs
                $script:Ui.NandDetail.Text = '输入已更改，请重新计算。'
                Set-NandDetailState 'Warning'
            }
            if ($script:Nand.Results.Count -gt 0) {
                $script:Nand.Results = @(); Clear-NandResultView; Update-NandSessionRows; Update-NandResultSummary
                $script:Ui.NandDetail.Text = '输入已更改，请重新计算。'
                Set-NandDetailState 'Warning'
            }
        })
    $u.NandWait.Add_TextChanged({
            if ($script:Nand.Busy) {
                $script:Nand.Generation++; Stop-NandJobs
                $script:Ui.NandDetail.Text = '输入已更改，请重新计算。'
                Set-NandDetailState 'Warning'
            }
            if ($script:Nand.Results.Count -gt 0) {
                $script:Nand.Results = @(); Clear-NandResultView; Update-NandSessionRows; Update-NandResultSummary
                $script:Ui.NandDetail.Text = '输入已更改，请重新计算。'
                Set-NandDetailState 'Warning'
            }
        })
    $u.NandJson.ToolTip = '测试 JSON 路径；session 头中记录的 JSON 优先。'
    $u.NandWait.ToolTip = '外部 Bake、换温等等待时间，不计入机台有效观测。'
    $u.NandEtaSub.ToolTip = ''

    $script:Window.Add_KeyDown({
            param($s, $e)
            if ($e.Key -eq [System.Windows.Input.Key]::System -and $e.SystemKey -eq [System.Windows.Input.Key]::N -and [System.Windows.Input.Keyboard]::Modifiers -band [System.Windows.Input.ModifierKeys]::Control) { Save-Task $null; $e.Handled = $true; return }
            if (([System.Windows.Input.Keyboard]::Modifiers -band [System.Windows.Input.ModifierKeys]::Control) -ne 0) {
                if ($e.Key -ge [System.Windows.Input.Key]::D1 -and $e.Key -le [System.Windows.Input.Key]::D5) {
                    $pages = @('Overview', 'Nand', 'Bake', 'Todo', 'Settings')
                    Show-Page $pages[([int]$e.Key - [int][System.Windows.Input.Key]::D1)]
                    $e.Handled = $true; return
                }
                if ($e.Key -eq [System.Windows.Input.Key]::N) { Save-Task $null; $e.Handled = $true; return }
            }
            if ($e.Key -eq [System.Windows.Input.Key]::F5) {
                if ($script:Ui.PageNand.Visibility -eq 'Visible') { Start-NandRecalc } else { Update-Overview; Update-Todo; Update-Settings }
                $e.Handled = $true
            }
        })
}

function Write-Marker {
    if (-not $MarkerPath) { return }
    try {
        $errPath = Join-Path $script:StateDir 'error.log'
        $info = @{
            Pages = 5; Page = $script:CurrentPage; Tasks = @($script:State.tasks).Count
            Status = $script:Ui.StatusText.Text; StateDir = $script:StateDir
            Recovered = $script:Load.Recovered; LoadErrors = @($script:Load.Errors)
            Strip = $script:Ui.StripText.Text; SmokeError = [string]$script:SmokeError
            NandStatus = $script:Ui.NandDetail.Text; NandRows = $script:Ui.NandStageGrid.Items.Count; NandDetail = $script:Ui.NandDetail.Text
            NandSessionLeft = $script:Ui.NandSessionGrid.Items.Count; NandSessionRight = $script:Ui.NandSessionGrid2.Items.Count
            NandJsonText = [string]$script:Ui.NandJson.Text; NandJsonAfterSwitch = [string]$script:Nand.JsonAfterSwitch
            TodoRows = (Get-TodoRowCount); OvRows = $script:Ui.OverviewGrid.Items.Count; OvBindRows = $script:Ui.OverviewTestGrid.Items.Count
            Form = "$([int]$script:Window.Width)x$([int]$script:Window.Height)"
            ActualForm = "$([int]$script:Window.ActualWidth)x$([int]$script:Window.ActualHeight)"
            ClickDone = $(if ($script:State.tasks.Count -gt 0) { [bool]$script:State.tasks[0].done } else { $null })
            ClickCell = $(if ($script:Ui.OverviewGrid.Items.Count -gt 0) { [bool]$script:Ui.OverviewGrid.Items[0].Done } else { $null })
            NandCalcMs = $script:SmokeCalcMs; NandResultCount = @($script:Nand.Results).Count
            NandItems = @($script:Nand.ItemTexts)
            NandResultDies = @($script:Nand.Results | Where-Object { $_.Timing } | ForEach-Object { $_.Timing.Die })
            NandSelectionDies = @($script:SmokeSelectionDies); ArchiveTest = $script:SmokeArchive
            EstimateTest = $script:SmokeEstimate
            Theme = $script:Theme
            ErrorLog = $(if ([System.IO.File]::Exists($errPath)) { [System.IO.File]::ReadAllText($errPath) } else { '' })
        }
        [System.IO.File]::WriteAllText($MarkerPath, (ConvertTo-Json -InputObject $info -Depth 6), (New-Object System.Text.UTF8Encoding($false)))
    } catch { }
}

function Run-Smoke {
    try {
        $parts = $env:WB_SMOKE.Split('|')
        if ($parts.Count -ge 3 -and $parts[1]) {
            $script:Nand.Segments = @()
            Add-NandSessions @($parts[1] -split ';') 'Continue' ''
            $script:Ui.NandJson.Text = $parts[2]
            $script:SmokeCalcMs = 0; $sw = [System.Diagnostics.Stopwatch]::StartNew()
            Start-NandRecalc
            $deadline = [datetime]::Now.AddSeconds(30)
            while ($script:Nand.Busy -and [datetime]::Now -lt $deadline) { Pump-Ui }
            if ($script:Nand.Busy) { Stop-NandJobs; throw '后台 NAND 计算在 30 秒内未完成。' }
            $sw.Stop(); $script:SmokeCalcMs = $sw.ElapsedMilliseconds
            $script:SmokeSelectionDies = @()
            for ($i = 0; $i -lt $script:Nand.Segments.Count; $i++) {
                Set-NandSelection $i; Select-NandResult
                if ($script:Nand.Timing) { $script:SmokeSelectionDies += [string]$script:Nand.Timing.Die }
            }
            if ($script:Nand.Segments.Count -gt 0) { Set-NandSelection 0; Select-NandResult }
            if ($parts.Count -ge 5 -and $parts[4]) {
                $script:Nand.Segments = @(); $script:Nand.Results = @(); $script:Nand.Timing = $null
                Add-NandSessions @($parts[4] -split ';' | Where-Object { $_ }) 'Continue' '' -RefreshJson
                $script:Nand.JsonAfterSwitch = [string]$script:Ui.NandJson.Text
            }
        }
        Show-Page $parts[0]
        if ($parts.Count -ge 4 -and $parts[3] -eq 'archive') {
            $t1 = New-WbTask -Title '归档保留验证' -Due ([datetimeoffset]::Now.AddHours(1))
            $t2 = New-WbTask -Title '归档恢复验证' -Due ([datetimeoffset]::Now.AddHours(2))
            $script:State.tasks = @($t1, $t2); Save-State; Set-TodoFilter 'All'
            $script:SmokeArchive = @{ InitialRows = (Get-TodoRowCount) }
            Toggle-Task $t1 $true; Toggle-Task $t2 $true; Update-Todo; Update-Overview
            $script:SmokeArchive.AfterDoneRows = Get-TodoRowCount
            $script:SmokeArchive.ArchivedAfterDone = @($script:State.tasks | Where-Object { $_.archived }).Count
            Set-TaskArchived $t1 $true; Set-TaskArchived $t2 $true; Update-Todo
            $script:SmokeArchive.AfterArchiveRows = Get-TodoRowCount
            $script:ShowArchive = $true; Update-Todo
            $script:SmokeArchive.ArchiveRows = Get-TodoRowCount
            Set-TaskArchived $t2 $false; Update-Todo
            $script:SmokeArchive.AfterRestoreRows = Get-TodoRowCount
            $script:ShowArchive = $false; Update-Todo
            $script:SmokeArchive.FinalNormalRows = Get-TodoRowCount
            $script:SmokeArchive.ArchivedCount = @($script:State.tasks | Where-Object { $_.archived }).Count
        }
        if ($parts.Count -ge 4 -and $parts[3] -eq 'click' -and $script:Ui.OverviewGrid.Items.Count -gt 0) {
            $row = $script:Ui.OverviewGrid.Items[0]
            Toggle-Task $row.Task (-not [bool]$row.Task.done)
            Update-Overview
        }
        if ($parts.Count -ge 4 -and $parts[3] -eq 'estimate') {
            $target = $null
            foreach ($row in @($script:Ui.NandStageGrid.Items)) { if (-not $row.EstimateReadOnly) { $target = $row; break } }
            if ($target) {
                $script:Nand.Estimates[$target.StageKey] = 7
                Start-NandRecalc
                $deadline = [datetime]::Now.AddSeconds(30)
                while ($script:Nand.Busy -and [datetime]::Now -lt $deadline) { Pump-Ui }
                if ($script:Nand.Busy) { throw '估算重算在 30 秒内未完成。' }
                $stage = $null
                foreach ($s in @($script:Nand.Timing.Stages)) { if ($s.Key -eq $target.StageKey) { $stage = $s; break } }
                $script:SmokeEstimate = @{ Key = $target.StageKey; Status = $(if ($stage) { $stage.Status } else { $null }); Remaining = $(if ($stage) { $stage.RemainingSeconds } else { $null }); Estimate = 7 }
            } else { $script:SmokeEstimate = @{ Key = $null; Status = 'NoEditableStage' } }
        }
    } catch { $script:SmokeError = $_.Exception.Message }
}

function Pump-Ui {
    $frame = New-Object System.Windows.Threading.DispatcherFrame
    $timer = New-Object System.Windows.Threading.DispatcherTimer
    $timer.Interval = [TimeSpan]::FromMilliseconds(40)
    $timer.Add_Tick({ param($s, $e) $s.Stop(); $frame.Continue = $false })
    $timer.Start()
    try { [System.Windows.Threading.Dispatcher]::PushFrame($frame) } finally { $timer.Stop() }
}
function Get-WindowDpi($Window) {
    $x = 96; $y = 96
    try {
        $source = [System.Windows.PresentationSource]::FromVisual($Window)
        if ($source -and $source.CompositionTarget) {
            $m = $source.CompositionTarget.TransformToDevice
            $x = [int][Math]::Round(96.0 * $m.M11)
            $y = [int][Math]::Round(96.0 * $m.M22)
        }
    } catch { }
    return @{ X = $x; Y = $y }
}
function Save-Render($Element, [string]$Path, [double]$Width, [double]$Height, [int]$DpiX = 96, [int]$DpiY = 96) {
    $pw = [int][Math]::Max(1, [Math]::Ceiling($Width * $DpiX / 96.0))
    $ph = [int][Math]::Max(1, [Math]::Ceiling($Height * $DpiY / 96.0))
    $bmp = New-Object System.Windows.Media.Imaging.RenderTargetBitmap -ArgumentList $pw, $ph, $DpiX, $DpiY, ([System.Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($Element)
    $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Create)
    try { $enc.Save($fs) } finally { $fs.Dispose() }
    return @{ Bitmap = $bmp; Pixels = "$($pw)x$($ph)"; DpiX = $DpiX; DpiY = $DpiY }
}
function Get-ElementRectInRoot($Element, $Root) {
    $p1 = $Element.TransformToAncestor($Root).Transform((New-Object System.Windows.Point(0, 0)))
    $p2 = $Element.TransformToAncestor($Root).Transform((New-Object System.Windows.Point($Element.ActualWidth, $Element.ActualHeight)))
    $x = [Math]::Floor([Math]::Min($p1.X, $p2.X)); $y = [Math]::Floor([Math]::Min($p1.Y, $p2.Y))
    $w = [Math]::Ceiling([Math]::Abs($p2.X - $p1.X)); $h = [Math]::Ceiling([Math]::Abs($p2.Y - $p1.Y))
    return @{ X = $x; Y = $y; W = $w; H = $h }
}
function Get-ColorCounts($Bitmap, $LogicalRect, [int]$DpiX, [int]$DpiY) {
    $light = $script:Window.Resources['Theme.Light']
    $dark = $script:Window.Resources['Theme.Dark']
    $lightFg = $light['Brush.Text'].Color; $darkFg = $dark['Brush.Text'].Color
    $lightSurface = $light['Brush.Surface'].Color; $darkSurface = $dark['Brush.Surface'].Color
    $x0 = [int][Math]::Max(0, [Math]::Floor($LogicalRect.X * $DpiX / 96.0))
    $y0 = [int][Math]::Max(0, [Math]::Floor($LogicalRect.Y * $DpiY / 96.0))
    $x1 = [int][Math]::Min($Bitmap.PixelWidth, [Math]::Ceiling(($LogicalRect.X + $LogicalRect.W) * $DpiX / 96.0))
    $y1 = [int][Math]::Min($Bitmap.PixelHeight, [Math]::Ceiling(($LogicalRect.Y + $LogicalRect.H) * $DpiY / 96.0))
    if ($x1 -le $x0 -or $y1 -le $y0) { return @{ LightText = 0; DarkText = 0; DarkBg = 0; LightBg = 0; Pixels = 0 } }
    $stride = $Bitmap.PixelWidth * 4
    $all = New-Object byte[] ($stride * $Bitmap.PixelHeight)
    $Bitmap.CopyPixels($all, $stride, 0)
    $lightText = 0; $darkText = 0; $darkBg = 0; $lightBg = 0
    for ($y = $y0; $y -lt $y1; $y++) {
        $row = $y * $stride
        for ($x = $x0; $x -lt $x1; $x++) {
            $i = $row + $x * 4
            $b = [int]$all[$i]; $g = [int]$all[$i + 1]; $r = [int]$all[$i + 2]
            if ([Math]::Abs($r - $lightFg.R) -le 6 -and [Math]::Abs($g - $lightFg.G) -le 6 -and [Math]::Abs($b - $lightFg.B) -le 6) { $lightText++ }
            elseif ([Math]::Abs($r - $darkFg.R) -le 6 -and [Math]::Abs($g - $darkFg.G) -le 6 -and [Math]::Abs($b - $darkFg.B) -le 6) { $darkText++ }
            elseif ([Math]::Abs($r - $darkSurface.R) -le 2 -and [Math]::Abs($g - $darkSurface.G) -le 2 -and [Math]::Abs($b - $darkSurface.B) -le 2) { $darkBg++ }
            elseif ([Math]::Abs($r - $lightSurface.R) -le 2 -and [Math]::Abs($g - $lightSurface.G) -le 2 -and [Math]::Abs($b - $lightSurface.B) -le 2) { $lightBg++ }
        }
    }
    return @{ LightText = $lightText; DarkText = $darkText; DarkBg = $darkBg; LightBg = $lightBg; Pixels = (($x1 - $x0) * ($y1 - $y0)) }
}
function Capture-Dialogs([string]$Theme, $Manifest) {
    $specs = @(
        @{ Panel = 'TaskDialogPanel'; Title = '新建待办'; File = 'Dialog-Task'; Setup = { param($root) $root.FindName('TaskTitleInput').Text = 'WPF-弹窗-新建待办'; $root.FindName('TaskDueDate').SelectedDate = [datetime]::Today; $root.FindName('TaskDueTime').Text = '18:00'; $root.FindName('TaskAutoSync').Visibility = 'Collapsed'; $root.FindName('TaskSyncHint').Visibility = 'Collapsed' } },
        @{ Panel = 'ResumeDialogPanel'; Title = '追加续跑段'; File = 'Dialog-Resume'; Setup = { param($root) $root.FindName('ResumeSessionText').Text = (Join-Path (Split-Path -Parent $script:AppDir) 'tests\wpf\fixtures\session100000.dat'); $root.FindName('ResumeRelation').SelectedIndex = 1; $root.FindName('ResumeJsonText').Text = (Join-Path (Split-Path -Parent $script:AppDir) 'tests\wpf\fixtures\QA PE Single.json') } },
        @{ Panel = 'EtaDialogPanel'; Title = '确认并转待办'; File = 'Dialog-Eta'; Setup = { param($root) $root.FindName('EtaTitleInput').Text = 'Die85 PE Cycle（QA PE Single.json）'; $root.FindName('EtaInfo').Text = '截止：12-04 06:30:00    最近检查点：12-04 06:12:00' } }
    )
    foreach ($spec in $specs) {
        $d = New-PanelWindow $spec.Panel $spec.Title
        try { & $spec.Setup $d.Root } catch { }
        $d.Window.Show()
        $d.Window.UpdateLayout(); Pump-Ui
        $element = $d.Panel
        $w = [int][Math]::Ceiling($element.ActualWidth); $h = [int][Math]::Ceiling($element.ActualHeight)
        if ($w -gt 0 -and $h -gt 0) {
            $name = "$Theme-$($spec.File).png"
            $dialogDpi = Get-WindowDpi $d.Window
            $render = Save-Render $element (Join-Path $ScreenshotDir $name) $w $h $dialogDpi.X $dialogDpi.Y
            $Manifest += @{ Theme = $Theme; Requested = 'Auto'; Logical = "$($w)x$($h)"; Pixels = $render.Pixels; Page = $spec.File; File = $name; Dpi = $dialogDpi.X; DpiX = $dialogDpi.X; DpiY = $dialogDpi.Y }
        }
        $d.Window.Close()
    }
    return $Manifest
}
function Run-ThemeRegression {
    [void][System.IO.Directory]::CreateDirectory($ThemeRegressionDir)
    $entries = @(); $failures = @()
    if ($script:Theme -ne 'Light') { Switch-Theme }
    if (-not $script:Nand.Timing) { throw '主题回归需要先通过 WB_SMOKE 载入并计算 NAND 结果。' }
    $sizes = @('1060x680', '1320x860')
    foreach ($size in $sizes) {
        $wh = $size.Split('x'); $w = [int]$wh[0]; $h = [int]$wh[1]
        $script:Window.WindowState = 'Normal'; $script:Window.Width = $w; $script:Window.Height = $h
        Show-Page 'Nand'; $script:Window.UpdateLayout(); Pump-Ui
        $baseEta = [string]$script:Ui.NandEta.Text
        $baseRows = $script:Ui.NandStageGrid.Items.Count
        $baseDetail = [string]$script:Ui.NandDetail.Text
        foreach ($step in @('Light-before', 'Dark', 'Light-after')) {
            if ($step -eq 'Dark' -and $script:Theme -ne 'Dark') { Switch-Theme }
            elseif ($step -like 'Light-*' -and $script:Theme -ne 'Light') { Switch-Theme }
            Show-Page 'Nand'; $script:Window.UpdateLayout(); Pump-Ui
            $dpi = Get-WindowDpi $script:Window
            $root = $script:Ui.RootLayout
            $rw = [int][Math]::Ceiling($root.ActualWidth); $rh = [int][Math]::Ceiling($root.ActualHeight)
            $name = "ThemeRegression-$size-$step.png"
            $file = Join-Path $ThemeRegressionDir $name
            $rect = Get-ElementRectInRoot $script:Ui.NandDetail $root
            $render = Save-Render $root $file $rw $rh $dpi.X $dpi.Y
            $colors = Get-ColorCounts $render.Bitmap $rect $dpi.X $dpi.Y
            $eta = [string]$script:Ui.NandEta.Text
            $rows = $script:Ui.NandStageGrid.Items.Count
            $detail = [string]$script:Ui.NandDetail.Text
            $retained = ($eta -eq $baseEta -and $rows -eq $baseRows -and $detail -eq $baseDetail)
            $expected = $script:Window.Resources['Theme.' + $script:Theme]['Brush.Text'].Color
            # Antialiased pixels can resemble the other theme; check the actual brush and the rendered foreground/background.
            $foregroundMatches = ($script:Ui.NandDetail.Foreground.Color -eq $expected)
            $pass = $retained -and $foregroundMatches
            if ($step -eq 'Dark') { $pass = $pass -and $colors.DarkText -gt 0 -and $colors.DarkBg -gt $colors.LightBg }
            else { $pass = $pass -and $colors.LightText -gt 0 -and $colors.LightBg -gt $colors.DarkBg }
            $entry = @{
                Size = $size; Step = $step; Theme = $script:Theme; File = $name; DpiX = $dpi.X; DpiY = $dpi.Y
                Pixels = $render.Pixels; Logical = "$($rw)x$($rh)"; DiagnosticRect = $rect
                LightTextPixels = $colors.LightText; DarkTextPixels = $colors.DarkText
                DarkBackgroundPixels = $colors.DarkBg; LightBackgroundPixels = $colors.LightBg
                ForegroundMatchesTheme = $foregroundMatches
                Eta = $eta; StageRows = $rows; DetailLength = $detail.Length; ResultRetained = $retained; Passed = $pass
            }
            $entries += $entry
            if (-not $pass) { $failures += "$size/$step：浅色文字 $($colors.LightText)px，深色文字 $($colors.DarkText)px，前景色匹配=$foregroundMatches，结果保留=$retained" }
        }
    }
    $result = @{ Passed = ($failures.Count -eq 0); Errors = @($failures); CapturedAt = [datetimeoffset]::Now.ToString('o'); Entries = $entries }
    [System.IO.File]::WriteAllText((Join-Path $ThemeRegressionDir 'theme-regression.json'), (ConvertTo-Json -InputObject $result -Depth 7), (New-Object System.Text.UTF8Encoding($false)))
    if ($failures.Count -gt 0) { throw ($failures -join '；') }
}
function Capture-Screens {
    [void][System.IO.Directory]::CreateDirectory($ScreenshotDir)
    $sizes = @($ScreenshotSize.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '^\d+x\d+$' })
    $themes = @($ScreenshotThemes.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ -in @('Light', 'Dark') })
    $pages = @($ScreenshotPages.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ -in @('Overview', 'Nand', 'Bake', 'Todo', 'Settings') })
    $manifest = @()
    foreach ($theme in $themes) {
        Apply-Theme $theme
        Update-Overview; Update-Todo; Update-Settings
        if ($script:Nand.Timing) { Update-NandView }
        Update-Bake
        foreach ($size in $sizes) {
            $wh = $size.Split('x'); $w = [int]$wh[0]; $h = [int]$wh[1]
            $script:Window.WindowState = 'Normal'
            $script:Window.Width = $w; $script:Window.Height = $h
            $script:Window.UpdateLayout()
            Pump-Ui
            $windowDpi = Get-WindowDpi $script:Window
            foreach ($page in $pages) {
                Show-Page $page
                $script:Window.UpdateLayout()
                Pump-Ui
                $root = $script:Ui.RootLayout
                $rw = [int][Math]::Ceiling($root.ActualWidth); $rh = [int][Math]::Ceiling($root.ActualHeight)
                if ($rw -le 0 -or $rh -le 0) { continue }
                $name = "$theme-$($w)x$($h)-$page.png"
                $render = Save-Render $root (Join-Path $ScreenshotDir $name) $rw $rh $windowDpi.X $windowDpi.Y
                $manifest += @{ Theme = $theme; Requested = "$($w)x$($h)"; Logical = "$($rw)x$($rh)"; Pixels = $render.Pixels; Page = $page; File = $name; Dpi = $windowDpi.X; DpiX = $windowDpi.X; DpiY = $windowDpi.Y }
                if ($page -eq 'Bake') {
                    Set-BakeMode 'Fixed'
                    try { if ($script:Ui.BakeFixedCondition.Items.Count -gt 0) { $script:Ui.BakeFixedCondition.SelectedIndex = 0; [void](Select-ComboText $script:Ui.BakeFixedTemp '125°C'); Update-Bake } } catch { }
                    $script:Window.UpdateLayout(); Pump-Ui
                    $name = "$theme-$($w)x$($h)-Bake-Fixed.png"
                    $render = Save-Render $root (Join-Path $ScreenshotDir $name) $rw $rh $windowDpi.X $windowDpi.Y
                    $manifest += @{ Theme = $theme; Requested = "$($w)x$($h)"; Logical = "$($rw)x$($rh)"; Pixels = $render.Pixels; Page = 'Bake-Fixed'; File = $name; Dpi = $windowDpi.X; DpiX = $windowDpi.X; DpiY = $windowDpi.Y }
                    Set-BakeMode 'Stage'
                }
            }
        }
        $manifest = Capture-Dialogs $theme $manifest
    }
    [System.IO.File]::WriteAllText((Join-Path $ScreenshotDir 'capture-manifest.json'), (ConvertTo-Json -InputObject @{ CapturedAt = [datetimeoffset]::Now.ToString('o'); Items = $manifest } -Depth 5), (New-Object System.Text.UTF8Encoding($false)))
}

# ------------------------------ 启动 ------------------------------
try {
    $script:InitPhase = 'assembly'
    Add-Type -AssemblyName PresentationFramework
    Add-Type -AssemblyName PresentationCore
    Add-Type -AssemblyName WindowsBase
    Add-Type -AssemblyName System.Xaml
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    $script:AppDir = Split-Path -Parent $PSCommandPath
    if (-not $script:AppDir) { $script:AppDir = Split-Path -Parent $MyInvocation.MyCommand.Path }
    $script:WpfDir = Join-Path $script:AppDir 'wpf'
    Initialize-AppShellIdentity
    Initialize-AppIcon
    foreach ($m in 'NandParser', 'NandTiming', 'TaskStore', 'BakeTiming', 'SessionSync') { . (Join-Path $script:AppDir ($m + '.ps1')) }
    $script:Presets = Import-BakePresets (Join-Path $script:AppDir 'BakePresets.json')
    $script:StateDir = Get-WbStateDir

    $script:InitPhase = 'mutex'
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hb = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($script:StateDir.ToUpperInvariant()))
        $mutexName = 'Local\PersonalWorkbench_' + (([System.BitConverter]::ToString($hb)) -replace '-', '').Substring(0, 16)
    } finally { $sha.Dispose() }
    $created = $false
    $script:Mutex = New-Object System.Threading.Mutex($true, $mutexName, [ref]$created)
    if (-not $created) {
        $got = $false
        try { $got = $script:Mutex.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $got = $true }
        if (-not $got) {
            if (-not $env:WB_WPF_DIAG) { [void][System.Windows.MessageBox]::Show('个人工作台已经在运行。', '个人工作台') }
            exit $script:DuplicateExitCode
        }
    }

    $script:InitPhase = 'state'
    $script:Load = Load-WbState $script:StateDir
    $script:State = $script:Load.State

    $script:InitPhase = 'xaml'
    $pc = New-Object System.Windows.Markup.ParserContext
    $pc.BaseUri = [Uri]::new(($script:WpfDir + '\'), [UriKind]::Absolute)
    $fs = [System.IO.File]::OpenRead((Join-Path $script:WpfDir 'MainWindow.xaml'))
    try { $script:Window = [System.Windows.Markup.XamlReader]::Load($fs, $pc) } finally { $fs.Dispose() }
    Apply-WindowIcon $script:Window

    $script:InitPhase = 'ui'
    Get-UiElements
    Apply-Theme (Get-SavedTheme)

    $wa = [System.Windows.SystemParameters]::WorkArea
    $startW = [Math]::Min(1320, [Math]::Max(1020, [int]($wa.Width * 0.90)))
    $startH = [Math]::Min(860, [Math]::Max(660, [int]($wa.Height * 0.90)))
    $script:Window.Width = $startW; $script:Window.Height = $startH

    $script:InitPhase = 'controls'
    Write-Diag 'init: controls'
    Initialize-Bake
    Initialize-Settings
    Initialize-Common
    Update-NandResultSummary
    Update-StatusBar
    Show-Page 'Overview'
    Write-Diag 'init: done'
    if ($script:Load.Recovered) {
        $script:Ui.StripText.Text = '状态文件主文件无法读取，已从上一份备份恢复。'; $script:Ui.StripPanel.Visibility = 'Visible'
    } elseif ($script:Load.Errors.Count -gt 0) {
        $script:Ui.StripText.Text = '状态文件无法读取且没有可用备份，已新建空状态。'; $script:Ui.StripPanel.Visibility = 'Visible'
    }
} catch {
    $msg = $_.Exception.Message
    try { Write-AppLog ("初始化失败（$($script:InitPhase)）：" + $_.Exception.ToString() + "`r`n" + $_.InvocationInfo.PositionMessage) } catch { }
    if (-not $env:WB_WPF_DIAG) {
        try { [void][System.Windows.MessageBox]::Show("个人工作台初始化失败：`r`n$msg`r`n`r`n启动器会尝试一次旧版界面。", '个人工作台', 'OK', 'Error') } catch { }
    }
    exit $script:InitExitCode
}

try {
    $script:UiTimer = New-Object System.Windows.Threading.DispatcherTimer
    $script:UiTimer.Interval = [TimeSpan]::FromSeconds(2)
    $script:UiTimer.Add_Tick({
            try {
                if ($script:Sync.Busy -and $script:Sync.Async -and $script:Sync.Async.IsCompleted) { Complete-SyncScan }
                Update-Reminders
                if ((([datetime]::Now - $script:LastRefresh).TotalSeconds -ge 60) -and $script:Ui.PageOverview.Visibility -eq 'Visible') {
                    $script:LastRefresh = [datetime]::Now; Update-Overview
                }
            } catch { Write-AppLog ('定时刷新出错：' + $_.Exception.Message) }
        })
    $script:SyncTimer = New-Object System.Windows.Threading.DispatcherTimer
    $script:SyncTimer.Interval = [TimeSpan]::FromMinutes(30)
    $script:SyncTimer.Add_Tick({ try { if ($script:State.settings.logRoot) { Start-SyncScan $false } } catch { Write-AppLog ('定时检查出错：' + $_.Exception.Message) } })

    $script:Window.Dispatcher.Add_UnhandledException({
            param($s, $e)
            $msg = $e.Exception.Message
            if ($e.Exception.InnerException) { $msg = $e.Exception.InnerException.Message }
            Write-AppLog ('界面操作出错：' + $e.Exception.ToString())
            try { [void][System.Windows.MessageBox]::Show("这一步操作没有成功，工作台会继续运行。`r`n`r`n$msg", '个人工作台', 'OK', 'Warning') } catch { }
            $e.Handled = $true
        })

    $script:Window.Add_Closed({
            if ($script:Closed) { return }
            $script:Closed = $true
            Write-Diag 'Closed'
            foreach ($timer in @($script:UiTimer, $script:SyncTimer, $script:NandTimer, $script:CloseTimer)) { try { if ($timer) { $timer.Stop() } } catch { } }
            if ($script:Sync.Busy -and $script:Sync.Ps) { try { $script:Sync.Ps.Stop() } catch { }; try { $script:Sync.Rs.Dispose() } catch { } }
            try { Stop-NandJobs } catch { }
            try { Write-Marker } catch { }
            try { $script:Mutex.ReleaseMutex() } catch { }; try { $script:Mutex.Dispose() } catch { }
        })

    $script:Window.Add_ContentRendered({
            if ($script:ContentRendered) { return }
            $script:ContentRendered = $true
            Write-Diag 'ContentRendered'
            if ($ThemeRegressionDir) {
                try {
                    if ($env:WB_SMOKE) { Run-Smoke }
                    Run-ThemeRegression
                } catch {
                    try {
                        [void][System.IO.Directory]::CreateDirectory($ThemeRegressionDir)
                        $fail = @{ Passed = $false; Errors = @($_.Exception.Message); CapturedAt = [datetimeoffset]::Now.ToString('o'); Entries = @() }
                        [System.IO.File]::WriteAllText((Join-Path $ThemeRegressionDir 'theme-regression.json'), (ConvertTo-Json -InputObject $fail -Depth 6), (New-Object System.Text.UTF8Encoding($false)))
                    } catch { }
                    Write-AppLog ('主题回归失败：' + $_.Exception.ToString())
                }
                $script:Window.Dispatcher.BeginInvoke([Action] { $script:Window.Close() }, [System.Windows.Threading.DispatcherPriority]::Background) | Out-Null
                return
            }
            if ($ScreenshotDir) {
                if ($env:WB_SMOKE) { try { Run-Smoke } catch { $script:SmokeError = $_.Exception.Message } }
                try { Write-Diag 'Capture-Screens start'; Capture-Screens; Write-Diag 'Capture-Screens done' } catch { $script:SmokeError = '截图失败：' + $_.Exception.Message; Write-AppLog ($script:SmokeError + "`r`n" + $_.InvocationInfo.PositionMessage) }
                $script:Window.Dispatcher.BeginInvoke([Action] { $script:Window.Close() }, [System.Windows.Threading.DispatcherPriority]::Background) | Out-Null
                return
            }
            if ($env:WB_SMOKE) { Write-Diag 'Run-Smoke start'; Run-Smoke; Write-Diag 'Run-Smoke done' }
            if ($AutoCloseSeconds -gt 0) {
                $script:CloseTimer = New-Object System.Windows.Threading.DispatcherTimer
                $script:CloseTimer.Interval = [TimeSpan]::FromSeconds($AutoCloseSeconds)
                $script:CloseTimer.Add_Tick({ param($s, $e) $s.Stop(); Write-Diag 'AutoClose'; $script:Window.Close() })
                $script:CloseTimer.Start()
            }
        })

    try { Update-Reminders } catch { }
    if ($script:State.settings.logRoot) { Start-SyncScan $false }
    $script:UiTimer.Start(); $script:SyncTimer.Start()
    [void]$script:Window.ShowDialog()
    $script:UiTimer.Stop(); $script:SyncTimer.Stop()
    foreach ($ic in @($script:NativeIcons)) { try { $ic.Dispose() } catch { } }
    $script:NativeIcons = @()
} catch {
    Write-AppLog ('运行失败：' + $_.Exception.ToString())
    try { [void][System.Windows.MessageBox]::Show("工作台发生错误：`r`n$($_.Exception.Message)", '个人工作台', 'OK', 'Error') } catch { }
    try { if ($script:Mutex) { $script:Mutex.ReleaseMutex() } } catch { }
    try { if ($script:Mutex) { $script:Mutex.Dispose() } } catch { }
    exit 1
}

# 文件结束：启动和主窗口逻辑见上方。
