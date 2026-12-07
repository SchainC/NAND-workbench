function global:Initialize-WbNotifyNative {
    if ('WbNotifyNative' -as [type]) { return }
    Add-Type -AssemblyName System.Drawing
    $asm = [System.Reflection.Emit.AssemblyBuilder]::DefineDynamicAssembly((New-Object System.Reflection.AssemblyName('WbNotifyNativeAsm')), [System.Reflection.Emit.AssemblyBuilderAccess]::Run)
    $mod = $asm.DefineDynamicModule('WbNotifyNativeMod')
    $structAttrs = [System.Reflection.TypeAttributes]::Public -bor [System.Reflection.TypeAttributes]::SequentialLayout -bor [System.Reflection.TypeAttributes]::Sealed
    $structBuilder = $mod.DefineType('WbNotifyFlashInfo', $structAttrs, [System.ValueType])
    $fieldAttrs = [System.Reflection.FieldAttributes]::Public
    [void]$structBuilder.DefineField('cbSize', [uint32], $fieldAttrs)
    [void]$structBuilder.DefineField('hwnd', [IntPtr], $fieldAttrs)
    [void]$structBuilder.DefineField('dwFlags', [uint32], $fieldAttrs)
    [void]$structBuilder.DefineField('uCount', [uint32], $fieldAttrs)
    [void]$structBuilder.DefineField('dwTimeout', [uint32], $fieldAttrs)
    [void]$structBuilder.CreateType()

    $methodAttrs = [System.Reflection.MethodAttributes]::Public -bor [System.Reflection.MethodAttributes]::Static -bor [System.Reflection.MethodAttributes]::PinvokeImpl
    $callingConvention = [System.Reflection.CallingConventions]::Standard
    $winapi = [System.Runtime.InteropServices.CallingConvention]::Winapi
    $auto = [System.Runtime.InteropServices.CharSet]::Auto
    $unicode = [System.Runtime.InteropServices.CharSet]::Unicode
    $native = $mod.DefineType('WbNotifyNative', [System.Reflection.TypeAttributes]::Public)
    $definePInvoke = {
        param($Name, $ReturnType, $ParameterTypes, $CharSet)
        $method = $native.DefinePInvokeMethod($Name, 'user32.dll', $methodAttrs, $callingConvention, $ReturnType, $ParameterTypes, $winapi, $CharSet)
        # PowerShell 5.1 需要 PreserveSig，否则这些方法可能只返回默认值而不执行原生调用。
        $method.SetImplementationFlags([System.Reflection.MethodImplAttributes]::PreserveSig)
    }
    & $definePInvoke 'FlashWindowEx' ([bool]) ([System.Type[]]@([WbNotifyFlashInfo])) $auto
    & $definePInvoke 'RegisterWindowMessage' ([uint32]) ([System.Type[]]@([string])) $unicode
    & $definePInvoke 'PostMessageW' ([bool]) ([System.Type[]]@([IntPtr], [uint32], [IntPtr], [IntPtr])) $unicode
    & $definePInvoke 'SetForegroundWindow' ([bool]) ([System.Type[]]@([IntPtr])) $auto
    & $definePInvoke 'ShowWindow' ([bool]) ([System.Type[]]@([IntPtr], [int])) $auto
    & $definePInvoke 'GetForegroundWindow' ([IntPtr]) ([System.Type[]]@()) $auto
    & $definePInvoke 'FindWindowW' ([IntPtr]) ([System.Type[]]@([string], [string])) $unicode
    & $definePInvoke 'IsWindowVisible' ([bool]) ([System.Type[]]@([IntPtr])) $auto
    & $definePInvoke 'SetThreadDpiAwarenessContext' ([IntPtr]) ([System.Type[]]@([IntPtr])) $auto
    & $definePInvoke 'GetPhysicalCursorPos' ([bool]) ([System.Type[]]@([System.Drawing.Point].MakeByRefType())) $auto
    & $definePInvoke 'SetWindowPos' ([bool]) ([System.Type[]]@([IntPtr], [IntPtr], [int], [int], [int], [int], [uint32])) $auto
    [void]$native.CreateType()
}

function global:Send-WbInstanceWake([string]$MutexSuffix) {
    if (-not $MutexSuffix) { return $false }
    Initialize-WbNotifyNative
    $message = [WbNotifyNative]::RegisterWindowMessage('PersonalWorkbench.Activate.' + $MutexSuffix)
    if ($message -eq 0) { return $false }
    return [WbNotifyNative]::PostMessageW([IntPtr]::new(0xFFFF), $message, [IntPtr]::Zero, [IntPtr]::Zero)
}

function global:Restore-WbMainWindow {
    $window = $global:WbNotify.Window
    if ($null -eq $window) { return }
    if (-not $window.IsVisible) { $window.Show() }
    $window.WindowState = [System.Windows.WindowState]::Normal
    [void]$window.Activate()
    $hwnd = (New-Object System.Windows.Interop.WindowInteropHelper($window)).Handle
    if ($hwnd -ne [IntPtr]::Zero) {
        Initialize-WbNotifyNative
        [void][WbNotifyNative]::ShowWindow($hwnd, 9)
        [void][WbNotifyNative]::SetForegroundWindow($hwnd)
    }
    [void]$window.Focus()
}

function global:Register-WbWindowMessageHook {
    $ctx = $global:WbNotify
    if ($ctx.HwndSource -and $ctx.HwndHook) { return }
    Initialize-WbNotifyNative
    $ctx.ActivateMessage = [WbNotifyNative]::RegisterWindowMessage('PersonalWorkbench.Activate.' + $ctx.MutexSuffix)
    $source = [System.Windows.Interop.HwndSource]::FromVisual($ctx.Window)
    if ($null -eq $source) { throw '无法注册单实例窗口消息：主窗口句柄尚未创建' }
    $hook = [System.Windows.Interop.HwndSourceHook] {
        param($hwnd, $message, $wParam, $lParam, [ref]$handled)
        if ($message -eq $global:WbNotify.ActivateMessage) {
            Restore-WbMainWindow
            $handled.Value = $true
        }
        return [IntPtr]::Zero
    }
    $source.AddHook($hook)
    $ctx.HwndSource = $source
    $ctx.HwndHook = $hook
}

function global:Unregister-WbWindowMessageHook {
    $ctx = $global:WbNotify
    if ($ctx.HwndSource -and $ctx.HwndHook) {
        try { $ctx.HwndSource.RemoveHook($ctx.HwndHook) } catch { }
    }
    $ctx.HwndSource = $null
    $ctx.HwndHook = $null
}

function global:Invoke-WbTaskbarFlash {
    $window = $global:WbNotify.Window
    if ($null -eq $window) { return $false }
    $hwnd = (New-Object System.Windows.Interop.WindowInteropHelper($window)).Handle
    if ($hwnd -eq [IntPtr]::Zero) { return $false }
    Initialize-WbNotifyNative
    $info = [System.Activator]::CreateInstance([WbNotifyFlashInfo])
    $info.cbSize = [uint32][System.Runtime.InteropServices.Marshal]::SizeOf($info)
    $info.hwnd = $hwnd
    $info.dwFlags = [uint32]0x0F
    $info.uCount = [uint32]3
    $info.dwTimeout = [uint32]0
    $global:WbNotify.LastFlashResult = [WbNotifyNative]::FlashWindowEx($info)
    return $true
}

function global:Test-WbMainWindowForeground {
    $window = $global:WbNotify.Window
    if ($null -eq $window) { return $false }
    if ($window.IsActive) { return $true }
    Initialize-WbNotifyNative
    $hwnd = (New-Object System.Windows.Interop.WindowInteropHelper($window)).Handle
    return ($hwnd -ne [IntPtr]::Zero -and [WbNotifyNative]::GetForegroundWindow() -eq $hwnd)
}

function global:Invoke-WbTrayCommand([uint32]$Command) {
    $ctx = $global:WbNotify
    switch ($Command) {
        1 { Restore-WbMainWindow }
        2 { if ($ctx.ScanAction) { & $ctx.ScanAction $true } }
        3 {
            $ctx.State.settings.notifyMuted = -not [bool]$ctx.State.settings.notifyMuted
            if ($ctx.SaveAction) { & $ctx.SaveAction }
        }
        4 {
            if ($ctx.ExitAction) { & $ctx.ExitAction }
            else { Dispose-WbNotifications; if ($ctx.Window) { $ctx.Window.Close() } }
        }
    }
}

function global:Get-WbTrayOverflowWindow {
    foreach ($class in @('TopLevelWindowForOverflowXamlIsland', 'NotifyIconOverflowWindow')) {
        $hwnd = [WbNotifyNative]::FindWindowW($class, $null)
        if ($hwnd -ne [IntPtr]::Zero) { return $hwnd }
    }
    return [IntPtr]::Zero
}

function global:Close-WbTrayMenuWithOverflow {
    $ctx = $global:WbNotify
    if (-not $ctx.TrayMenu -or -not $ctx.TrayMenu.Visible) {
        if ($ctx.TrayCloseTimer) { $ctx.TrayCloseTimer.Stop() }
        return
    }
    $overflow = Get-WbTrayOverflowWindow
    $visible = ($overflow -ne [IntPtr]::Zero -and [WbNotifyNative]::IsWindowVisible($overflow))
    if ($visible) { $ctx.TrayOverflowSeen = $true }
    elseif ($ctx.TrayOverflowSeen) { $ctx.TrayMenu.Close() }
}

function global:Initialize-TrayIcon {
    $ctx = $global:WbNotify
    if ($ctx.TrayIcon) { return }
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    $icon = $(if ($ctx.IconPath -and [System.IO.File]::Exists($ctx.IconPath)) {
            [System.Drawing.Icon]::new($ctx.IconPath)
        } else {
            [System.Drawing.SystemIcons]::Application.Clone()
        })
    $menu = New-Object System.Windows.Forms.ContextMenuStrip
    $openItem = New-Object System.Windows.Forms.ToolStripMenuItem('打开个人工作台')
    $openItem.Font = [System.Drawing.Font]::new($openItem.Font, [System.Drawing.FontStyle]::Bold)
    $scanItem = New-Object System.Windows.Forms.ToolStripMenuItem('立即检查日志')
    $muteItem = New-Object System.Windows.Forms.ToolStripMenuItem('静音提醒')
    $exitItem = New-Object System.Windows.Forms.ToolStripMenuItem('退出')
    [void]$menu.Items.Add($openItem)
    [void]$menu.Items.Add($scanItem)
    [void]$menu.Items.Add($muteItem)
    [void]$menu.Items.Add((New-Object System.Windows.Forms.ToolStripSeparator))
    [void]$menu.Items.Add($exitItem)
    $openItem.Add_Click({ Invoke-WbTrayCommand 1 })
    $scanItem.Add_Click({ Invoke-WbTrayCommand 2 })
    $muteItem.Add_Click({ Invoke-WbTrayCommand 3 })
    $exitItem.Add_Click({ Invoke-WbTrayCommand 4 })
    $closeTimer = New-Object System.Windows.Threading.DispatcherTimer
    $closeTimer.Interval = [TimeSpan]::FromMilliseconds(100)
    $closeTimer.Add_Tick({ Close-WbTrayMenuWithOverflow })
    $menu.Add_Opened({
            $ctx = $global:WbNotify
            $ctx.MuteItem.Checked = [bool]$ctx.State.settings.notifyMuted
            $ctx.TrayOverflowSeen = $false
            Close-WbTrayMenuWithOverflow
            $ctx.TrayCloseTimer.Start()
        })
    $menu.Add_Closed({ $global:WbNotify.TrayCloseTimer.Stop() })
    $tray = New-Object System.Windows.Forms.NotifyIcon
    $tray.Icon = $icon
    $tray.Text = '个人工作台'
    $ctx.TrayIcon = $tray
    $ctx.TrayOwnedIcon = $icon
    $ctx.TrayMenu = $menu
    $ctx.MuteItem = $muteItem
    $ctx.TrayCloseTimer = $closeTimer
    $tray.Add_MouseUp({
            param($sender, $eventArgs)
            if ($eventArgs.Button -eq [System.Windows.Forms.MouseButtons]::Right) {
                $trayMenu = $global:WbNotify.TrayMenu
                if ($trayMenu -and -not $trayMenu.IsDisposed) {
                    # 获取鼠标坐标和显示菜单必须使用同一 DPI 上下文，避免多屏缩放造成偏移。
                    $previousDpi = [IntPtr]::Zero
                    try {
                        try { $previousDpi = [WbNotifyNative]::SetThreadDpiAwarenessContext([IntPtr]::new(-4)) } catch [System.EntryPointNotFoundException] { }
                        $point = [System.Drawing.Point]::new(0, 0)
                        if (-not [WbNotifyNative]::GetPhysicalCursorPos([ref]$point)) { $point = [System.Windows.Forms.Cursor]::Position }
                        $trayMenu.Show($point, [System.Windows.Forms.ToolStripDropDownDirection]::AboveRight)
                        $area = [System.Windows.Forms.Screen]::FromPoint($point).WorkingArea
                        $x = [Math]::Max($area.Left, [Math]::Min($point.X, $area.Right - $trayMenu.Width))
                        $y = [Math]::Max($area.Top, [Math]::Min($point.Y - $trayMenu.Height, $area.Bottom - $trayMenu.Height))
                        [void][WbNotifyNative]::SetWindowPos($trayMenu.Handle, [IntPtr]::Zero, $x, $y, 0, 0, 0x15)
                        # 使用菜单本地坐标裁出圆角，尺寸随实际菜单布局变化。
                        $path = New-Object System.Drawing.Drawing2D.GraphicsPath
                        try {
                            $diameter = 16
                            $width = $trayMenu.Width; $height = $trayMenu.Height
                            $path.AddArc(0, 0, $diameter, $diameter, 180, 90)
                            $path.AddArc($width - $diameter, 0, $diameter, $diameter, 270, 90)
                            $path.AddArc($width - $diameter, $height - $diameter, $diameter, $diameter, 0, 90)
                            $path.AddArc(0, $height - $diameter, $diameter, $diameter, 90, 90)
                            $path.CloseFigure()
                            $oldRegion = $trayMenu.Region
                            $trayMenu.Region = [System.Drawing.Region]::new($path)
                            if ($oldRegion) { $oldRegion.Dispose() }
                        } finally { $path.Dispose() }
                    } finally {
                        if ($previousDpi -ne [IntPtr]::Zero) { [void][WbNotifyNative]::SetThreadDpiAwarenessContext($previousDpi) }
                    }
                    # WPF 消息循环中手动显示的 WinForms 菜单必须成为前台窗口，
                    # 否则外部点击仍由 Explorer 接收，菜单无法自动取消。
                    [void][WbNotifyNative]::SetForegroundWindow($trayMenu.Handle)
                }
            }
        })
    $tray.Add_DoubleClick({ Restore-WbMainWindow })
    $tray.Add_BalloonTipClicked({ Restore-WbMainWindow })
    $tray.Visible = $true
}

function global:Dispose-TrayIcon {
    $ctx = $global:WbNotify
    if ($ctx.TrayIcon) {
        try { $ctx.TrayIcon.Visible = $false } catch { }
        try { $ctx.TrayIcon.Dispose() } catch { }
    }
    if ($ctx.TrayCloseTimer) { $ctx.TrayCloseTimer.Stop() }
    if ($ctx.TrayMenu) { try { $ctx.TrayMenu.Dispose() } catch { } }
    if ($ctx.TrayOwnedIcon) { try { $ctx.TrayOwnedIcon.Dispose() } catch { } }
    $ctx.TrayIcon = $null
    $ctx.TrayOwnedIcon = $null
    $ctx.TrayMenu = $null
    $ctx.MuteItem = $null
    $ctx.TrayCloseTimer = $null
}

function global:Test-WindowsToastAvailable {
    try {
        $toast = Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\PushNotifications' -Name 'ToastEnabled' -ErrorAction Stop
        if ([int]$toast.ToastEnabled -ne 1) { return $false }
        $focusPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\CloudStore\Store\Cache\DefaultAccount\$$windows.data.notifications.quiethourssettings\Current'
        $focus = Get-ItemProperty -LiteralPath $focusPath -Name 'Data' -ErrorAction Stop
        if ($null -eq $focus.Data) { return $false }
        $profile = [System.Text.Encoding]::ASCII.GetString([byte[]]$focus.Data)
        return $profile.Contains('Microsoft.QuietHoursProfile.Unrestricted')
    } catch { return $false }
}

function global:Update-WbPopupLayout {
    $ctx = $global:WbNotify
    if ($null -eq $ctx.Popups) { return }
    $workArea = [System.Windows.SystemParameters]::WorkArea
    $bottom = $workArea.Bottom - 16
    for ($i = $ctx.Popups.Count - 1; $i -ge 0; $i--) {
        $popup = $ctx.Popups[$i].Window
        if ($null -eq $popup -or -not $popup.IsVisible) { continue }
        $popup.Left = $workArea.Right - $popup.Width - 16
        $popup.Top = $bottom - $popup.ActualHeight
        $bottom = $popup.Top - 12
    }
}

function global:Show-CompletionPopup {
    param(
        [string]$Title = '测试已完成',
        [string]$TaskTitle = '',
        [string]$Detail = '',
        [string]$TaskId = '',
        [string]$Status = 'Done'
    )
    $ctx = $global:WbNotify
    $mainWindow = $ctx.Window
    $popup = New-Object System.Windows.Window
    [System.Windows.NameScope]::SetNameScope($popup, (New-Object System.Windows.NameScope))
    $popup.WindowStyle = [System.Windows.WindowStyle]::None
    $popup.ResizeMode = [System.Windows.ResizeMode]::NoResize
    $popup.AllowsTransparency = $true
    $popup.Background = [System.Windows.Media.Brushes]::Transparent
    $popup.Topmost = $true
    $popup.ShowInTaskbar = $false
    $popup.ShowActivated = $false
    $popup.SizeToContent = [System.Windows.SizeToContent]::Height
    $popup.Width = 360
    $popup.Tag = $TaskId
    $resourceKeys = @(
        'Brush.Surface', 'Brush.SurfaceAlt', 'Brush.SurfaceSubtle', 'Brush.Border', 'Brush.Text', 'Brush.TextMuted',
        'Brush.Accent', 'Brush.AccentHover', 'Brush.AccentSoft', 'Brush.OnAccent', 'Brush.Done',
        'Brush.Green', 'Brush.GreenSoft', 'Brush.Orange', 'Brush.OrangeSoft', 'Font.UI', 'Button.Base', 'Button.Primary'
    )
    foreach ($key in $resourceKeys) {
        if ($mainWindow -and $mainWindow.Resources.Contains($key)) { $popup.Resources[$key] = $mainWindow.Resources[$key] }
    }
    if ($popup.Resources.Contains('Font.UI')) { $popup.FontFamily = $popup.Resources['Font.UI'] }

    $card = New-Object System.Windows.Controls.Border
    $card.Name = 'NotifyCard'
    $card.CornerRadius = [System.Windows.CornerRadius]::new(12)
    $card.Padding = [System.Windows.Thickness]::new(16)
    $card.BorderThickness = [System.Windows.Thickness]::new(1)
    $card.Cursor = [System.Windows.Input.Cursors]::Hand
    $card.SetResourceReference([System.Windows.Controls.Border]::BackgroundProperty, 'Brush.Surface')
    $card.SetResourceReference([System.Windows.Controls.Border]::BorderBrushProperty, 'Brush.Border')
    $card.Effect = New-Object System.Windows.Media.Effects.DropShadowEffect
    $card.Effect.BlurRadius = 18
    $card.Effect.ShadowDepth = 2
    $card.Effect.Opacity = 0.25

    $stack = New-Object System.Windows.Controls.StackPanel
    $header = New-Object System.Windows.Controls.StackPanel
    $header.Orientation = [System.Windows.Controls.Orientation]::Horizontal
    $badge = New-Object System.Windows.Controls.Border
    $badge.CornerRadius = [System.Windows.CornerRadius]::new(8)
    $badge.Padding = [System.Windows.Thickness]::new(8, 2, 8, 2)
    $badgeKey = $(if ($Status -eq 'LikelyDone') { 'Brush.OrangeSoft' } else { 'Brush.GreenSoft' })
    $badge.SetResourceReference([System.Windows.Controls.Border]::BackgroundProperty, $badgeKey)
    $badgeText = New-Object System.Windows.Controls.TextBlock
    $badgeText.Text = $Title
    $badgeText.FontSize = 11
    $badgeText.FontWeight = [System.Windows.FontWeights]::SemiBold
    $badgeText.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, $(if ($Status -eq 'LikelyDone') { 'Brush.Orange' } else { 'Brush.Green' }))
    $badge.Child = $badgeText
    [void]$header.Children.Add($badge)
    $appLabel = New-Object System.Windows.Controls.TextBlock
    $appLabel.Text = '个人工作台'
    $appLabel.FontSize = 11
    $appLabel.Margin = [System.Windows.Thickness]::new(10, 0, 0, 0)
    $appLabel.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    $appLabel.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.TextMuted')
    [void]$header.Children.Add($appLabel)
    [void]$stack.Children.Add($header)

    $taskText = New-Object System.Windows.Controls.TextBlock
    $taskText.Name = 'NotifyTaskTitle'
    $taskText.Text = $TaskTitle
    $taskText.FontSize = 14
    $taskText.FontWeight = [System.Windows.FontWeights]::SemiBold
    $taskText.TextWrapping = [System.Windows.TextWrapping]::Wrap
    $taskText.Margin = [System.Windows.Thickness]::new(0, 12, 0, 0)
    $taskText.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.Text')
    [void]$stack.Children.Add($taskText)
    $detailText = New-Object System.Windows.Controls.TextBlock
    $detailText.Name = 'NotifyDetail'
    $detailText.Text = $Detail
    $detailText.FontSize = 11.5
    $detailText.TextWrapping = [System.Windows.TextWrapping]::Wrap
    $detailText.Margin = [System.Windows.Thickness]::new(0, 6, 0, 0)
    $detailText.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.TextMuted')
    [void]$stack.Children.Add($detailText)

    $buttons = New-Object System.Windows.Controls.StackPanel
    $buttons.Orientation = [System.Windows.Controls.Orientation]::Horizontal
    $buttons.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Right
    $buttons.Margin = [System.Windows.Thickness]::new(0, 14, 0, 0)
    $viewButton = New-Object System.Windows.Controls.Button
    $viewButton.Name = 'NotifyView'
    $viewButton.Content = '查看待办'
    $viewButton.MinWidth = 88
    $viewButton.Margin = [System.Windows.Thickness]::new(0, 0, 8, 0)
    if ($popup.Resources.Contains('Button.Primary')) { $viewButton.Style = $popup.Resources['Button.Primary'] }
    [System.Windows.Automation.AutomationProperties]::SetAutomationId($viewButton, 'NotifyView')
    $dismissButton = New-Object System.Windows.Controls.Button
    $dismissButton.Name = 'NotifyDismiss'
    $dismissButton.Content = '知道了'
    $dismissButton.MinWidth = 76
    if ($popup.Resources.Contains('Button.Base')) { $dismissButton.Style = $popup.Resources['Button.Base'] }
    [System.Windows.Automation.AutomationProperties]::SetAutomationId($dismissButton, 'NotifyDismiss')
    [void]$buttons.Children.Add($viewButton)
    [void]$buttons.Children.Add($dismissButton)
    [void]$stack.Children.Add($buttons)
    $card.Child = $stack
    $popup.Content = $card
    $popup.RegisterName('NotifyView', $viewButton)
    $popup.RegisterName('NotifyDismiss', $dismissButton)
    $popup.RegisterName('NotifyTaskTitle', $taskText)
    $popup.RegisterName('NotifyDetail', $detailText)

    $open = {
        param($sender, $eventArgs)
        if ($eventArgs) { $eventArgs.Handled = $true }
        Restore-WbMainWindow
        if ($TaskId -and $global:WbNotify.LocateAction) {
            foreach ($task in @($global:WbNotify.State.tasks)) {
                if ([string]$task.id -eq $TaskId) { & $global:WbNotify.LocateAction $task; break }
            }
        }
        $popup.Close()
    }.GetNewClosure()
    $card.Add_MouseLeftButtonUp($open)
    $viewButton.Add_Click($open)
    $dismissButton.Add_Click({ param($sender, $eventArgs) $eventArgs.Handled = $true; $popup.Close() }.GetNewClosure())
    $popup.Add_Closed({
            for ($i = $global:WbNotify.Popups.Count - 1; $i -ge 0; $i--) {
                if ($global:WbNotify.Popups[$i].Window -eq $popup) { $global:WbNotify.Popups.RemoveAt($i) }
            }
            Update-WbPopupLayout
        }.GetNewClosure())
    if ($null -eq $ctx.Popups) { $ctx.Popups = New-Object System.Collections.ArrayList }
    [void]$ctx.Popups.Add(@{ Window = $popup; TaskId = $TaskId })
    $popup.Show()
    $popup.UpdateLayout()
    Update-WbPopupLayout
    return $popup
}

function global:Send-WbNotification {
    param(
        [string]$Title = '测试已完成',
        [string]$TaskTitle = '',
        [string]$Detail = '',
        [string]$TaskId = '',
        [string]$Status = 'Done'
    )
    $ctx = $global:WbNotify
    if ($ctx.Automated -and -not $env:WB_NOTIFY_TEST) { return }
    if ($ctx.State -and [bool]$ctx.State.settings.notifyMuted) { return }
    $ctx.LastError = $null
    if ($ctx.State -and [bool]$ctx.State.settings.notifyPopup) {
        try { [void](Show-CompletionPopup -Title $Title -TaskTitle $TaskTitle -Detail $Detail -TaskId $TaskId -Status $Status) }
        catch { $ctx.LastError = $_.Exception.Message }
    }
    if ($ctx.State -and [bool]$ctx.State.settings.notifyBalloon -and $ctx.TrayIcon -and (Test-WindowsToastAvailable)) {
        try {
            $body = $(if ($Detail) { $TaskTitle + "`n" + $Detail } else { $TaskTitle })
            $ctx.TrayIcon.ShowBalloonTip(5000, $Title, $body, [System.Windows.Forms.ToolTipIcon]::Info)
        } catch { $ctx.LastError = $_.Exception.Message }
    }
    if ($ctx.State -and [bool]$ctx.State.settings.notifyFlash -and -not (Test-WbMainWindowForeground)) {
        try { [void](Invoke-WbTaskbarFlash) } catch { $ctx.LastError = $_.Exception.Message }
    }
}

function global:Initialize-WbNotifySupport {
    param(
        [Parameter(Mandatory)]$Window,
        [Parameter(Mandatory)][hashtable]$State,
        [Parameter(Mandatory)][string]$StateDir,
        [Parameter(Mandatory)][string]$MutexSuffix,
        [string]$IconPath = '',
        [bool]$Automated = $false,
        [scriptblock]$SaveAction = $null,
        [scriptblock]$ScanAction = $null,
        [scriptblock]$ExitAction = $null,
        [scriptblock]$LocateAction = $null
    )
    $global:WbNotify = @{
        Window = $Window; State = $State; StateDir = $StateDir; MutexSuffix = $MutexSuffix; IconPath = $IconPath
        Automated = $Automated; SaveAction = $SaveAction; ScanAction = $ScanAction; ExitAction = $ExitAction; LocateAction = $LocateAction
        TrayIcon = $null; TrayOwnedIcon = $null; TrayMenu = $null; MuteItem = $null
        TrayCloseTimer = $null; TrayOverflowSeen = $false
        Popups = New-Object System.Collections.ArrayList; HwndSource = $null; HwndHook = $null; ActivateMessage = [uint32]0
        SessionEndingHandler = $null; LastFlashResult = $null; LastError = $null
    }
    Initialize-WbNotifyNative
    Register-WbWindowMessageHook
    if (-not $Automated -or $env:WB_NOTIFY_TEST) { Initialize-TrayIcon }
    $endingHandler = [Microsoft.Win32.SessionEndingEventHandler] {
        param($sender, $eventArgs)
        if ($global:WbNotify.ExitAction) { & $global:WbNotify.ExitAction }
    }
    $global:WbNotify.SessionEndingHandler = $endingHandler
    [Microsoft.Win32.SystemEvents]::add_SessionEnding($endingHandler)
}

function global:Dispose-WbNotifications {
    if (-not $global:WbNotify) { return }
    if ($global:WbNotify.Popups) {
        foreach ($entry in @($global:WbNotify.Popups)) {
            try { $entry.Window.Close() } catch { }
        }
        $global:WbNotify.Popups.Clear()
    }
    Unregister-WbWindowMessageHook
    Dispose-TrayIcon
    if ($global:WbNotify.SessionEndingHandler) {
        try { [Microsoft.Win32.SystemEvents]::remove_SessionEnding($global:WbNotify.SessionEndingHandler) } catch { }
        $global:WbNotify.SessionEndingHandler = $null
    }
}
