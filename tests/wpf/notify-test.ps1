param(
    [string]$Repo = '',
    [string]$TempRoot = (Join-Path $env:TEMP 'wb-wpf-notify')
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }
Add-Type -AssemblyName PresentationFramework
$run = Join-Path $TempRoot ('run-' + [datetime]::Now.ToString('yyyyMMdd-HHmmss'))
[void][System.IO.Directory]::CreateDirectory($run)
$results = New-Object System.Collections.ArrayList
$script:Pass = 0
$script:Fail = 0
$main = $null

function Assert-True([bool]$Condition, [string]$Name, [string]$Detail = '') {
    [void]$results.Add([pscustomobject]@{ Test = $Name; Pass = $Condition; Detail = $Detail })
    if ($Condition) { $script:Pass++ } else { $script:Fail++ }
}
function Pump-Wpf([int]$Milliseconds) {
    $frame = New-Object System.Windows.Threading.DispatcherFrame
    $timer = New-Object System.Windows.Threading.DispatcherTimer
    $timer.Interval = [TimeSpan]::FromMilliseconds($Milliseconds)
    $timer.Add_Tick({ $frame.Continue = $false; $this.Stop() }.GetNewClosure())
    $timer.Start()
    [System.Windows.Threading.Dispatcher]::PushFrame($frame)
}
function Write-TestPlan([string]$Path, [bool]$IncludeLastStep) {
    $root = [ordered]@{
        program_01 = [ordered]@{
            folder = 'QA_PE_phase_01'; specifiedblock = @('100', '101'); duplication = 2; 'delay(ms)' = 0; Loginterval = 1
        }
    }
    if ($IncludeLastStep) {
        $root.epr_01 = [ordered]@{ folder = 'QA_EPR_est'; specifiedblock = @('100'); duplication = 1; 'delay(ms)' = 0; Loginterval = 0 }
    }
    $plan = [ordered]@{ parameter_ = [ordered]@{ TaskID = 'Notify test' }; root = $root }
    [System.IO.File]::WriteAllText($Path, (ConvertTo-Json -InputObject $plan -Depth 8), (New-Object System.Text.UTF8Encoding($false)))
}
function New-CompletionTask([string]$Id, [string]$Title, [string]$PlanPath, [string]$SessionPath, [datetimeoffset]$Due) {
    $binding = @{
        die = '85'; script = $PlanPath; planPath = $PlanPath
        planHash = (Get-FileHash -LiteralPath $PlanPath -Algorithm SHA256).Hash
        segments = @(@{ sessionPath = $SessionPath; relation = 'Continue'; json = $null })
        eta = $Due.ToString('o'); lastEventTime = '2026-01-01T00:00:00'; pending = $null; pendingSession = $null
    }
    $task = New-WbTask -Title $Title -Due $Due -Kind 'NandEta' -Binding $binding -AutoSync $true -Now $Due
    $task.id = $Id
    return $task
}

try {
    foreach ($module in 'NandParser', 'NandTiming', 'TaskStore', 'SessionSync') { . (Join-Path $Repo ('app\' + $module + '.ps1')) }
    $fixtures = Join-Path $run 'fixtures'
    [void][System.IO.Directory]::CreateDirectory($fixtures)
    $donePlan = Join-Path $fixtures 'done.json'
    $likelyPlan = Join-Path $fixtures 'likely.json'
    Write-TestPlan $donePlan $false
    Write-TestPlan $likelyPlan $true
    $doneSession = Join-Path $fixtures 'session-done.dat'
    $likelySession = Join-Path $fixtures 'session-likely.dat'
    foreach ($pair in @(@($doneSession, $donePlan, $false), @($likelySession, $likelyPlan, $true))) {
        $lines = New-Object System.Collections.Generic.List[string]
        $lines.Add('<Script> ' + $pair[1])
        $lines.Add('<Die> 85')
        foreach ($entry in @(@('20261203-100000', 0), @('20261203-100020', 2))) {
            foreach ($block in 100, 101) { $lines.Add("[$($entry[0])]program_01 <block> $block <cycle> $($entry[1])") }
        }
        if ($pair[2]) { $lines.Add('[20261203-100040]epr_01 <block> 100') }
        [System.IO.File]::WriteAllLines($pair[0], $lines, (New-Object System.Text.UTF8Encoding($false)))
    }
    $estimatedPlan = Join-Path $fixtures 'estimated.json'
    $estimatedSession = Join-Path $fixtures 'session-estimated.dat'
    Copy-Item -LiteralPath (Join-Path $Repo 'tests\wpf\fixtures\QA PE Single.json') -Destination $estimatedPlan
    Copy-Item -LiteralPath (Join-Path $Repo 'tests\wpf\fixtures\session100000.dat') -Destination $estimatedSession

    $originalDue = [datetimeoffset]::Parse('2026-12-04T00:00:00+00:00')
    $state = New-WbState
    $state.tasks = @(
        (New-CompletionTask 'done-task' '完成样例' $donePlan $doneSession $originalDue),
        (New-CompletionTask 'likely-task' '疑似完成样例' $likelyPlan $likelySession $originalDue),
        (New-CompletionTask 'estimated-task' '估算样例' $estimatedPlan $estimatedSession $originalDue)
    )
    $scan = Invoke-WbSyncScan -Root $fixtures -State $state -Now ([datetimeoffset]::Parse('2026-12-04T01:00:00+00:00')) -Cache @{}
    $completedStatuses = @($scan.Completed | ForEach-Object { $_.Status })
    Assert-True ($scan.Ok) '同步扫描成功'
    Assert-True (@($scan.Completed).Count -eq 2) 'Done 与 LikelyDone 共产生两个完成事件' (($completedStatuses -join ','))
    Assert-True ($completedStatuses -contains 'Done') 'Done 进入 Completed'
    Assert-True ($completedStatuses -contains 'LikelyDone') 'LikelyDone 进入 Completed'
    Assert-True (@($scan.Completed | Where-Object { $_.TaskId -eq 'estimated-task' }).Count -eq 0) 'Estimated 不进入 Completed'
    $likely = $state.tasks[1]
    Assert-True ($likely.binding.pending -eq 'likelyDone') 'LikelyDone 设置 likelyDone pending'
    Assert-True ($likely.due -eq $originalDue.ToString('o')) 'LikelyDone 保留原截止时间'
    Assert-True (@($scan.Notes | Where-Object { $_ -match '疑似已完成' -and $_ -match '疑似完成样例' }).Count -eq 1) 'LikelyDone 生成明确说明'
    $done = $state.tasks[0]
    $doneEvent = $scan.Completed | Where-Object { $_.TaskId -eq 'done-task' } | Select-Object -First 1
    Assert-True ($done.due -eq ([datetimeoffset]$doneEvent.LastEventTime).ToString('o')) 'Done 保留自动 ETA 更新行为'
    Assert-True (@($scan.Updated) -contains 'estimated-task') 'Estimated 仍自动更新截止时间'
    Assert-True ($state.tasks[2].binding.pending -eq $null) 'Estimated 保持正常 pending 状态'

    $defaults = New-WbState
    Assert-True ($defaults.schemaVersion -eq 1 -and $defaults.settings.closeToTray -and $defaults.settings.confirmClose -and $defaults.settings.notifyPopup -and $defaults.settings.notifyFlash -and $defaults.settings.notifyBalloon -and -not $defaults.settings.notifyMuted) '提醒和关闭确认默认值与 schemaVersion 正确'
    $legacyDefaults = New-WbState; [void]$legacyDefaults.settings.Remove('confirmClose'); Update-WbStateDefaults $legacyDefaults
    $settingsDir = Join-Path $run 'settings-state'
    $defaults.settings.closeToTray = $false
    $defaults.settings.confirmClose = $false
    $defaults.settings.notifyPopup = $false
    $defaults.settings.notifyFlash = $false
    $defaults.settings.notifyBalloon = $false
    $defaults.settings.notifyMuted = $true
    Save-WbState $settingsDir $defaults
    $loadedSettings = (Load-WbState $settingsDir).State
    Assert-True ($legacyDefaults.settings.confirmClose -and -not $loadedSettings.settings.closeToTray -and -not $loadedSettings.settings.confirmClose -and -not $loadedSettings.settings.notifyPopup -and -not $loadedSettings.settings.notifyFlash -and -not $loadedSettings.settings.notifyBalloon -and $loadedSettings.settings.notifyMuted) '提醒与关闭确认设置兼容旧状态并跨保存加载'

    $notifyPath = Join-Path $Repo 'app\wpf\NotifySupport.ps1'
    $notifySource = [System.IO.File]::ReadAllText($notifyPath, [System.Text.Encoding]::UTF8)
    Assert-True ($notifySource -notmatch 'csc\.exe|Add-Type\s+-TypeDefinition') '提醒模块不调用 csc 或 Add-Type 编译'
    . $notifyPath
    $wpfDir = Join-Path $Repo 'app\wpf'
    . (Join-Path $wpfDir 'WpfResources.ps1')
    Initialize-WbAppResources -WpfDir $wpfDir -Theme 'Light'
    $context = New-Object System.Windows.Markup.ParserContext
    $context.BaseUri = [Uri]::new((Join-Path $Repo 'app\wpf') + '\', [UriKind]::Absolute)
    $stream = [System.IO.File]::OpenRead((Join-Path $Repo 'app\wpf\MainWindow.xaml'))
    try { $main = [System.Windows.Markup.XamlReader]::Load($stream, $context) } finally { $stream.Dispose() }
    $dialogStream = [System.IO.File]::OpenRead((Join-Path $Repo 'app\wpf\dialogs\DialogCloseConfirm.xaml'))
    try { $closePanel = [System.Windows.Markup.XamlReader]::Load($dialogStream, $context) } finally { $dialogStream.Dispose() }
    Assert-True ($null -ne $closePanel.FindName('CloseConfirmDialogPanel') -and $null -ne $closePanel.FindName('CloseConfirmDontAsk') -and $null -ne $closePanel.FindName('CloseConfirmExit') -and $null -ne $closePanel.FindName('CloseConfirmTray')) '关闭确认弹窗 XAML 包含复选框和两种关闭动作'
    $main.Width = 420; $main.Height = 300; $main.Left = -10000; $main.Top = 0
    $main.Show()
    Pump-Wpf 200
    $script:LocatedTaskId = ''
    $script:ScanCount = 0
    $script:SaveCount = 0
    $script:ExitCount = 0
    $script:NavPage = ''
    $script:CurrentTheme = 'Light'
    $script:SyncUiCount = 0
    Initialize-WbNotifySupport -Window $main -State $state -StateDir $run -MutexSuffix 'NotifyTest' -IconPath (Join-Path $Repo 'app\wpf\app.ico') -AppDir $Repo -SaveAction { $script:SaveCount++ } -ScanAction { param($manual) if ($manual) { $script:ScanCount++ } } -ExitAction { $script:ExitCount++ } -LocateAction { param($task) $script:LocatedTaskId = [string]$task.id } -NavigateAction { param($page) $script:NavPage = [string]$page } -ThemeAction { param($themeName) $script:CurrentTheme = [string]$themeName; Apply-WbAppTheme -Theme $themeName } -GetThemeAction { return $script:CurrentTheme } -SyncUiAction { $script:SyncUiCount++ }
    Assert-True ($global:WbNotify.TrayIcon -and $global:WbNotify.TrayIcon.Visible) 'NotifyIcon 已创建并可见'
    $trayMenu = $global:WbNotify.TrayMenu
    $itemIds = @($trayMenu.Items | Where-Object { $_.Kind -ne 'Separator' } | ForEach-Object { $_.Id })
    Assert-True (($itemIds -join ',') -eq 'open,jump,scan,toggle-popup,toggle-flash,toggle-tray,toggle-mute,dirs,theme,restart,exit') '托盘菜单包含重新启动与原有操作'
    Assert-True ($null -eq $global:WbNotify.TrayIcon.ContextMenuStrip) '禁用 NotifyIcon 自动菜单定位'
    $workArea = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $cursorPoint = [System.Drawing.Point]::new($workArea.Right - 20, $workArea.Bottom - 20)
    [System.Windows.Forms.Cursor]::Position = $cursorPoint
    $actualCursor = [System.Windows.Forms.Cursor]::Position
    $mouseArgs = [System.Windows.Forms.MouseEventArgs]::new([System.Windows.Forms.MouseButtons]::Right, 1, $cursorPoint.X, $cursorPoint.Y, 0)
    $onMouseUp = $global:WbNotify.TrayIcon.GetType().GetMethod('OnMouseUp', [System.Reflection.BindingFlags]'Instance,NonPublic')
    [void]$onMouseUp.Invoke($global:WbNotify.TrayIcon, @($mouseArgs))
    Pump-Wpf 120
    $nearActualCursor = $trayMenu.Left -le ($actualCursor.X + 4) -and $trayMenu.Right -ge ($actualCursor.X - 4) -and $trayMenu.Top -le ($actualCursor.Y + 4) -and $trayMenu.Bottom -ge ($actualCursor.Y - 4)
    Assert-True ($trayMenu.Visible -and $nearActualCursor) '托盘右键弹窗贴近实际鼠标位置' "cursor=$actualCursor menu=$($trayMenu.Bounds)"
    $trayMenu.ShowAt($cursorPoint)
    Pump-Wpf 120
    $nearBottomRight = $trayMenu.Visible -and $trayMenu.Left -ge $workArea.Left -and $trayMenu.Right -le $workArea.Right -and $trayMenu.Top -ge $workArea.Top -and $trayMenu.Bottom -le $workArea.Bottom -and $trayMenu.Right -ge ($cursorPoint.X - 4) -and $trayMenu.Bottom -ge ($cursorPoint.Y - 4)
    Assert-True $nearBottomRight '托盘右键弹窗在工作区右下角高DPI对齐且不越界' "cursor=$cursorPoint menu=$($trayMenu.Bounds) wa=$workArea"
    $jumpItem = $trayMenu.Items | Where-Object { $_.Id -eq 'jump' } | Select-Object -First 1
    $trayMenu.OpenSubmenu($jumpItem, $trayMenu.SubRowMap['jump'])
    Pump-Wpf 100
    Assert-True ($null -ne $trayMenu.SubWindow -and $trayMenu.SubWindow.IsVisible) '托盘快速跳转二级菜单正常展开'
    $trayMenu.Close()
    Pump-Wpf 50
    Assert-True (-not $trayMenu.Visible -and $null -eq $trayMenu.SubWindow) '关闭托盘菜单同时收起二级菜单'

    $findItem = { param($id) $trayMenu.Items | Where-Object { $_.Id -eq $id } | Select-Object -First 1 }
    $main.Hide()
    (& $findItem 'open').PerformClick()
    Pump-Wpf 100
    Assert-True ($main.IsVisible) '打开个人工作台菜单恢复主窗口'
    (& $findItem 'scan').PerformClick()
    Assert-True ($script:ScanCount -eq 1) '立即检查日志菜单触发手动扫描'
    $trayItem = & $findItem 'toggle-tray'
    $state.settings.confirmClose = $true
    $state.settings.closeToTray = $true
    Assert-True (-not $trayItem.Checked) 'Ask 状态下托盘关闭选项未勾选'
    $saveBeforeTray = $script:SaveCount
    $syncBeforeTray = $script:SyncUiCount
    $trayItem.PerformClick()
    Assert-True ((-not $state.settings.confirmClose) -and $state.settings.closeToTray -and $trayItem.Checked -and $script:SaveCount -eq ($saveBeforeTray + 1) -and $script:SyncUiCount -eq ($syncBeforeTray + 1)) 'Ask 点击后切至 Tray 并保存同步'
    $trayItem.PerformClick()
    Assert-True ((-not $state.settings.confirmClose) -and (-not $state.settings.closeToTray) -and (-not $trayItem.Checked)) 'Tray 再次点击后切至 Exit'
    $trayItem.PerformClick()
    Assert-True ((-not $state.settings.confirmClose) -and $state.settings.closeToTray -and $trayItem.Checked) 'Exit 再次点击后切回 Tray'
    $muteBefore = [bool]$state.settings.notifyMuted
    (& $findItem 'toggle-mute').PerformClick()
    Assert-True (([bool]$state.settings.notifyMuted -ne $muteBefore) -and $script:SaveCount -eq ($saveBeforeTray + 4) -and $script:SyncUiCount -eq ($syncBeforeTray + 4)) '静音提醒开关切换、保存并同步界面'
    $popupBefore = [bool]$state.settings.notifyPopup
    (& $findItem 'toggle-popup').PerformClick()
    Assert-True (([bool]$state.settings.notifyPopup -ne $popupBefore) -and $script:SaveCount -eq ($saveBeforeTray + 5)) '桌面提醒弹窗开关切换并保存设置'
    $state.settings.notifyPopup = $true
    $state.settings.notifyMuted = $false
    $navNand = $jumpItem.SubItems | Where-Object { $_.Id -eq 'nav-nand' } | Select-Object -First 1
    $navNand.PerformClick()
    Assert-True ($script:NavPage -eq 'Nand') '快速跳转二级菜单触发目标页面导航'
    $themeItem = & $findItem 'theme'
    $themeDark = $themeItem.SubItems | Where-Object { $_.Id -eq 'theme-dark' } | Select-Object -First 1
    $themeDark.PerformClick()
    Assert-True ($script:CurrentTheme -eq 'Dark') '外观主题二级菜单切换至深岩主题'
    $themeLight = $themeItem.SubItems | Where-Object { $_.Id -eq 'theme-light' } | Select-Object -First 1
    $themeLight.PerformClick()
    $script:RestartCount = 0
    $global:WbNotify.RestartAction = { $script:RestartCount++ }
    (& $findItem 'restart').PerformClick()
    Assert-True ($script:RestartCount -eq 1 -and $script:ExitCount -eq 0) '重新启动菜单触发专用重启操作'
    (& $findItem 'exit').PerformClick()
    Assert-True ($script:ExitCount -eq 1) '退出菜单触发退出操作'

    foreach ($menuTheme in 'Light', 'Dark') {
        $script:CurrentTheme = $menuTheme
        Apply-WbAppTheme -Theme $menuTheme
        $trayMenu.ShowAt([System.Drawing.Point]::new(600, 600))
        Pump-Wpf 100
        $w = $trayMenu.Window
        $w.UpdateLayout()
        $rtb = New-Object System.Windows.Media.Imaging.RenderTargetBitmap(([int][math]::Ceiling($w.ActualWidth)), ([int][math]::Ceiling($w.ActualHeight)), 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
        $rtb.Render($w)
        $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
        $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($rtb))
        $fs = [System.IO.File]::OpenWrite((Join-Path $run ("tray-menu-$menuTheme.png")))
        try { $enc.Save($fs) } finally { $fs.Dispose() }
        $trayMenu.Close()
        Pump-Wpf 40
    }
    $script:CurrentTheme = 'Light'; Apply-WbAppTheme -Theme 'Light'
    $expectedStructSize = $(if ([IntPtr]::Size -eq 8) { 32 } else { 20 })
    $actualStructSize = [System.Runtime.InteropServices.Marshal]::SizeOf([System.Activator]::CreateInstance([WbNotifyFlashInfo]))
    Assert-True ($actualStructSize -eq $expectedStructSize) "FLASHWINFO 布局为 $expectedStructSize 字节" "actual=$actualStructSize"
    $flashCalled = $false
    try { $flashCalled = Invoke-WbTaskbarFlash } catch { }
    Assert-True ($flashCalled) 'FlashWindowEx 调用无异常'
    Assert-True ((Test-WindowsToastAvailable) -is [bool]) 'Windows 通知与专注助手探测返回布尔值'

    $seenSurfaceColors = @{}
    foreach ($themeName in 'Light', 'Dark') {
        $script:CurrentTheme = $themeName
        Apply-WbAppTheme -Theme $themeName
        $popup = Show-CompletionPopup -Title $(if ($themeName -eq 'Light') { '测试已完成' } else { '疑似已完成' }) -TaskTitle ($themeName + ' 主题提醒') -Detail '驻留验证' -TaskId 'estimated-task' -Status $(if ($themeName -eq 'Light') { 'Done' } else { 'LikelyDone' })
        Pump-Wpf 1500
        Assert-True ($popup.IsVisible) "$themeName 弹窗 1.5 秒后仍驻留"
        $popup.UpdateLayout()
        $expectedBrush = $main.TryFindResource('Brush.Surface')
        $actualBrush = $popup.TryFindResource('Brush.Surface')
        $card = $popup.Content
        $cardColor = $(if ($card -and $card.Background) { $card.Background.Color } else { $null })
        Assert-True ($null -ne $expectedBrush -and $null -ne $actualBrush -and $actualBrush.Color -eq $expectedBrush.Color -and $cardColor -eq $expectedBrush.Color) "$themeName 弹窗使用对应主题资源"
        Assert-True (-not $seenSurfaceColors.ContainsKey([string]$cardColor)) "$themeName 弹窗背景随全局主题真实切换"
        $seenSurfaceColors[[string]$cardColor] = $true
        $workArea = [System.Windows.SystemParameters]::WorkArea
        Assert-True ([math]::Abs(($popup.Left + $popup.Width) - ($workArea.Right - 16)) -lt 1) "$themeName 弹窗位于工作区右下角"
        $dismiss = $popup.FindName('NotifyDismiss')
        $dismiss.RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.Button]::ClickEvent))
        Pump-Wpf 80
        Assert-True (-not $popup.IsVisible) "$themeName 知道了按钮关闭弹窗"
    }

    $script:CurrentTheme = 'Light'
    Apply-WbAppTheme -Theme 'Light'
    Pump-Wpf 80
    $roundTripPopup = Show-CompletionPopup -Title '主题往返验证' -TaskTitle '同一卡片往返切换' -Detail 'Light-Dark-Light' -TaskId 'roundtrip-card' -Status 'Done'
    Pump-Wpf 200
    $rtCard = $roundTripPopup.Content
    $lightColor1 = $rtCard.Background.Color
    $script:CurrentTheme = 'Dark'
    Apply-WbAppTheme -Theme 'Dark'
    Pump-Wpf 120
    $roundTripPopup.UpdateLayout()
    $darkColor = $rtCard.Background.Color
    $darkExpected = $main.TryFindResource('Brush.Surface').Color
    $script:CurrentTheme = 'Light'
    Apply-WbAppTheme -Theme 'Light'
    Pump-Wpf 120
    $roundTripPopup.UpdateLayout()
    $lightColor2 = $rtCard.Background.Color
    $lightExpected = $main.TryFindResource('Brush.Surface').Color
    Assert-True ($darkColor -eq $darkExpected -and $darkColor -ne $lightColor1 -and $lightColor2 -eq $lightExpected -and $lightColor2 -eq $lightColor1) '同一张已打开通知卡片 Light-Dark-Light 往返背景色真实跟随' "light1=$lightColor1 dark=$darkColor expectedDark=$darkExpected light2=$lightColor2"
    $roundTripPopup.Close()
    Pump-Wpf 80

    $first = Show-CompletionPopup -TaskTitle '堆叠提醒一' -Detail '第一张'
    $second = Show-CompletionPopup -TaskTitle '堆叠提醒二' -Detail '第二张'
    Pump-Wpf 80
    Assert-True (($first.Top + $first.ActualHeight + 11) -le $second.Top) '多张弹窗纵向堆叠且不重叠'
    $first.Close(); $second.Close(); Pump-Wpf 80
    $viewPopup = Show-CompletionPopup -TaskTitle '查看待办验证' -TaskId 'estimated-task'
    $viewButton = $viewPopup.FindName('NotifyView')
    $viewButton.RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.Button]::ClickEvent))
    Pump-Wpf 80
    Assert-True ($script:LocatedTaskId -eq 'estimated-task' -and -not $viewPopup.IsVisible) '查看待办定位任务并关闭弹窗'
    $main.Hide()
    Pump-Wpf 50
    $wakePosted = Send-WbInstanceWake 'NotifyTest'
    Pump-Wpf 200
    Assert-True ($wakePosted -and $main.IsVisible -and $main.WindowState -eq [System.Windows.WindowState]::Normal) 'StateDir 作用域消息唤醒隐藏主窗口' "posted=$wakePosted visible=$($main.IsVisible) state=$($main.WindowState) message=$($global:WbNotify.ActivateMessage)"

    $tray = $global:WbNotify.TrayIcon
    Dispose-TrayIcon
    $visibleAfterDispose = $true
    try { $visibleAfterDispose = $tray.Visible } catch { $visibleAfterDispose = $false }
    Assert-True (-not $visibleAfterDispose -and $null -eq $global:WbNotify.TrayIcon) 'NotifyIcon 隐藏并干净释放'
    Assert-True (-not [System.IO.File]::Exists((Join-Path $run 'error.log'))) '提醒测试没有 error.log'
} catch {
    Assert-True $false '通知测试执行异常' $_.Exception.ToString()
} finally {
    if (Get-Command Dispose-WbNotifications -ErrorAction SilentlyContinue) { try { Dispose-WbNotifications } catch { } }
    if ($main) { try { $main.Close() } catch { } }
    $summary = [ordered]@{ Run = $run; Passed = ($script:Fail -eq 0); PassCount = $script:Pass; Failed = $script:Fail; Results = @($results) }
    [System.IO.File]::WriteAllText((Join-Path $run 'notify-results.json'), (ConvertTo-Json -InputObject $summary -Depth 6), (New-Object System.Text.UTF8Encoding($false)))
    "WPF notify evidence: $run"
    $results | Format-Table -AutoSize
    "FAILED=$script:Fail"
    if ($script:Fail -gt 0) { exit 1 }
}
