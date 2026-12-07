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
    Assert-True ($defaults.schemaVersion -eq 1 -and $defaults.settings.closeToTray -and $defaults.settings.notifyPopup -and $defaults.settings.notifyFlash -and $defaults.settings.notifyBalloon -and -not $defaults.settings.notifyMuted) '提醒默认值与 schemaVersion 正确'
    $settingsDir = Join-Path $run 'settings-state'
    $defaults.settings.closeToTray = $false
    $defaults.settings.notifyPopup = $false
    $defaults.settings.notifyFlash = $false
    $defaults.settings.notifyBalloon = $false
    $defaults.settings.notifyMuted = $true
    Save-WbState $settingsDir $defaults
    $loadedSettings = (Load-WbState $settingsDir).State
    Assert-True (-not $loadedSettings.settings.closeToTray -and -not $loadedSettings.settings.notifyPopup -and -not $loadedSettings.settings.notifyFlash -and -not $loadedSettings.settings.notifyBalloon -and $loadedSettings.settings.notifyMuted) '五项提醒设置跨保存与加载持久化'

    $notifyPath = Join-Path $Repo 'app\wpf\NotifySupport.ps1'
    $notifySource = [System.IO.File]::ReadAllText($notifyPath, [System.Text.Encoding]::UTF8)
    Assert-True ($notifySource -notmatch 'csc\.exe|Add-Type\s+-TypeDefinition') '提醒模块不调用 csc 或 Add-Type 编译'
    . $notifyPath
    $context = New-Object System.Windows.Markup.ParserContext
    $context.BaseUri = [Uri]::new((Join-Path $Repo 'app\wpf') + '\', [UriKind]::Absolute)
    $stream = [System.IO.File]::OpenRead((Join-Path $Repo 'app\wpf\MainWindow.xaml'))
    try { $main = [System.Windows.Markup.XamlReader]::Load($stream, $context) } finally { $stream.Dispose() }
    $main.Width = 420; $main.Height = 300; $main.Left = -10000; $main.Top = 0
    $main.Show()
    Pump-Wpf 200
    $script:LocatedTaskId = ''
    $script:ScanCount = 0
    $script:SaveCount = 0
    $script:ExitCount = 0
    Initialize-WbNotifySupport -Window $main -State $state -StateDir $run -MutexSuffix 'NotifyTest' -IconPath (Join-Path $Repo 'app\wpf\app.ico') -SaveAction { $script:SaveCount++ } -ScanAction { param($manual) if ($manual) { $script:ScanCount++ } } -ExitAction { $script:ExitCount++ } -LocateAction { param($task) $script:LocatedTaskId = [string]$task.id }
    Assert-True ($global:WbNotify.TrayIcon -and $global:WbNotify.TrayIcon.Visible) 'NotifyIcon 已创建并可见'
    Assert-True ($null -eq $global:WbNotify.TrayIcon.ContextMenuStrip) '禁用 NotifyIcon 自动菜单定位'
    $previousCursor = [System.Windows.Forms.Cursor]::Position
    try {
        $previousDpi = [WbNotifyNative]::SetThreadDpiAwarenessContext([IntPtr]::new(-4))
        try {
            $area = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
            $point = [System.Drawing.Point]::new($area.Left + 200, $area.Top + 400)
            [System.Windows.Forms.Cursor]::Position = $point
            $onMouseUp = $global:WbNotify.TrayIcon.GetType().GetMethod('OnMouseUp', [System.Reflection.BindingFlags]'Instance,NonPublic')
            [void]$onMouseUp.Invoke($global:WbNotify.TrayIcon, @([System.Windows.Forms.MouseEventArgs]::new([System.Windows.Forms.MouseButtons]::Right, 1, 0, 0, 0)))
            $bounds = $global:WbNotify.TrayMenu.Bounds
            Assert-True ($bounds.X -eq $point.X -and $bounds.Bottom -eq $point.Y) '托盘菜单位于右键位置右上方' "cursor=$point menu=$bounds"
            Assert-True ($global:WbNotify.TrayMenu.Region -and -not $global:WbNotify.TrayMenu.Region.IsVisible(0, 0) -and $global:WbNotify.TrayMenu.Region.IsVisible(10, 10)) '托盘菜单圆角裁剪生效'
        } finally {
            if ($previousDpi -ne [IntPtr]::Zero) { [void][WbNotifyNative]::SetThreadDpiAwarenessContext($previousDpi) }
        }
    } finally {
        $global:WbNotify.TrayMenu.Close()
        [System.Windows.Forms.Cursor]::Position = $previousCursor
    }
    $overflowProbe = ${function:global:Get-WbTrayOverflowWindow}
    try {
        ${function:global:Get-WbTrayOverflowWindow} = { [IntPtr]::Zero }
        $global:WbNotify.TrayMenu.Show([System.Drawing.Point]::new(100, 100))
        Pump-Wpf 80
        $global:WbNotify.TrayOverflowSeen = $true
        $global:WbNotify.TrayCloseTimer.Start()
        Pump-Wpf 250
        Assert-True (-not $global:WbNotify.TrayMenu.Visible) '托盘溢出面板隐藏后自动关闭菜单'
    } finally {
        ${function:global:Get-WbTrayOverflowWindow} = $overflowProbe
        $global:WbNotify.TrayMenu.Close()
        Pump-Wpf 50
    }
    $main.Hide()
    Invoke-WbTrayCommand 1
    Pump-Wpf 100
    Assert-True ($main.IsVisible) '打开个人工作台菜单恢复主窗口'
    Invoke-WbTrayCommand 2
    Assert-True ($script:ScanCount -eq 1) '立即检查日志菜单触发手动扫描'
    $muteBefore = [bool]$state.settings.notifyMuted
    Invoke-WbTrayCommand 3
    Assert-True (([bool]$state.settings.notifyMuted -ne $muteBefore) -and $script:SaveCount -eq 1) '静音提醒菜单切换并保存设置'
    Invoke-WbTrayCommand 4
    Assert-True ($script:ExitCount -eq 1) '退出菜单触发退出操作'
    $expectedStructSize = $(if ([IntPtr]::Size -eq 8) { 32 } else { 20 })
    $actualStructSize = [System.Runtime.InteropServices.Marshal]::SizeOf([System.Activator]::CreateInstance([WbNotifyFlashInfo]))
    Assert-True ($actualStructSize -eq $expectedStructSize) "FLASHWINFO 布局为 $expectedStructSize 字节" "actual=$actualStructSize"
    $flashCalled = $false
    try { $flashCalled = Invoke-WbTaskbarFlash } catch { }
    Assert-True ($flashCalled) 'FlashWindowEx 调用无异常'
    Assert-True ((Test-WindowsToastAvailable) -is [bool]) 'Windows 通知与专注助手探测返回布尔值'

    foreach ($themeName in 'Light', 'Dark') {
        $theme = $main.Resources['Theme.' + $themeName]
        foreach ($key in @($theme.Keys)) { $main.Resources[$key] = $theme[$key] }
        $popup = Show-CompletionPopup -Title $(if ($themeName -eq 'Light') { '测试已完成' } else { '疑似已完成' }) -TaskTitle ($themeName + ' 主题提醒') -Detail '驻留验证' -TaskId 'estimated-task' -Status $(if ($themeName -eq 'Light') { 'Done' } else { 'LikelyDone' })
        Pump-Wpf 1500
        Assert-True ($popup.IsVisible) "$themeName 弹窗 1.5 秒后仍驻留"
        $expectedBrush = $main.Resources['Brush.Surface']
        $actualBrush = $popup.Resources['Brush.Surface']
        Assert-True ($actualBrush.Color -eq $expectedBrush.Color) "$themeName 弹窗使用对应主题资源"
        $workArea = [System.Windows.SystemParameters]::WorkArea
        Assert-True ([math]::Abs(($popup.Left + $popup.Width) - ($workArea.Right - 16)) -lt 1) "$themeName 弹窗位于工作区右下角"
        $dismiss = $popup.FindName('NotifyDismiss')
        $dismiss.RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.Button]::ClickEvent))
        Pump-Wpf 80
        Assert-True (-not $popup.IsVisible) "$themeName 知道了按钮关闭弹窗"
    }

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
