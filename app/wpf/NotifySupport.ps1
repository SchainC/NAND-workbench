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

function global:Copy-WbThemeResources {
    param(
        [Parameter(Mandatory)]$TargetWindow,
        $SourceWindow = $null
    )
    if ($null -eq $TargetWindow) { return }
    $app = [System.Windows.Application]::Current
    $hasAppResources = ($null -ne $app -and ($app.Resources.Contains('Wb.ControlsLoaded') -or $null -ne $app.TryFindResource('Brush.Surface')))
    if ($hasAppResources) {
        $TargetWindow.SetResourceReference([System.Windows.Controls.Control]::FontFamilyProperty, 'Font.UI')
    } elseif ($null -ne $SourceWindow) {
        $font = $SourceWindow.TryFindResource('Font.UI')
        if ($null -ne $font) { $TargetWindow.FontFamily = $font }
    }
    Update-WbWindowThemeShadow -Window $TargetWindow
}

function global:Get-WbTrayThemeName {
    $ctx = $global:WbNotify
    if ($ctx -and $ctx.GetThemeAction) {
        try {
            $t = & $ctx.GetThemeAction
            if ($t -in @('Light', 'Dark')) { return $t }
        } catch { }
    }
    if ($ctx -and $ctx.Window) {
        try {
            $surface = $ctx.Window.TryFindResource('Brush.Surface')
            if ($surface -and $surface.Color.R -lt 128) { return 'Dark' }
        } catch { }
    }
    return 'Light'
}

function global:Update-WbWindowThemeShadow {
    param($Window)
    if ($null -eq $Window -or $null -eq $Window.Content) { return }
    $border = $Window.Content -as [System.Windows.Controls.Border]
    if ($null -eq $border) { return }
    $effect = $border.Effect -as [System.Windows.Media.Effects.DropShadowEffect]
    if ($null -ne $effect) { $effect.Opacity = $(if ((Get-WbTrayThemeName) -eq 'Dark') { 0.42 } else { 0.16 }) }
}

function global:Update-WbTrayShadowOpacity {
    $ctx = $global:WbNotify
    if ($null -eq $ctx -or $null -eq $ctx.TrayMenu) { return }
    if ($ctx.TrayMenu.Window) { Update-WbWindowThemeShadow -Window $ctx.TrayMenu.Window }
    if ($ctx.TrayMenu.SubWindow) { Update-WbWindowThemeShadow -Window $ctx.TrayMenu.SubWindow }
}

function global:New-WbVectorIcon {
    param(
        [Parameter(Mandatory)][string]$Geometry,
        [double]$Size = 14,
        [string]$BrushKey = 'Brush.TextMuted',
        [double]$StrokeThickness = 1.7
    )
    $vb = New-Object System.Windows.Controls.Viewbox
    $vb.Width = $Size
    $vb.Height = $Size
    $vb.Stretch = [System.Windows.Media.Stretch]::Uniform
    $vb.SnapsToDevicePixels = $true

    $canvas = New-Object System.Windows.Controls.Canvas
    $canvas.Width = 24
    $canvas.Height = 24

    $path = New-Object System.Windows.Shapes.Path
    $path.Data = [System.Windows.Media.Geometry]::Parse($Geometry)
    $path.StrokeThickness = $StrokeThickness
    $path.StrokeStartLineCap = [System.Windows.Media.PenLineCap]::Round
    $path.StrokeEndLineCap = [System.Windows.Media.PenLineCap]::Round
    $path.StrokeLineJoin = [System.Windows.Media.PenLineJoin]::Round
    $path.Fill = [System.Windows.Media.Brushes]::Transparent
    $path.SetResourceReference([System.Windows.Shapes.Path]::StrokeProperty, $BrushKey)
    [void]$canvas.Children.Add($path)
    $vb.Child = $canvas
    return $vb
}

function global:Get-WbPrimaryLogFolder {
    $ctx = $global:WbNotify
    if (-not $ctx -or -not $ctx.State -or -not $ctx.State.settings) { return '' }
    $roots = @()
    if ($null -ne $ctx.State.settings.logRoots) { $roots += @($ctx.State.settings.logRoots) }
    if ($ctx.State.settings.logRoot) { $roots += [string]$ctx.State.settings.logRoot }
    foreach ($r in $roots) {
        $p = ([string]$r).Trim()
        if ($p -and [System.IO.Directory]::Exists($p)) { return $p }
    }
    foreach ($r in $roots) {
        $p = ([string]$r).Trim()
        if ($p) { return $p }
    }
    return ''
}

function global:Open-WbFolderPath([string]$Path) {
    if (-not $Path) { return }
    try {
        if (-not [System.IO.Directory]::Exists($Path)) { [void][System.IO.Directory]::CreateDirectory($Path) }
        Start-Process explorer.exe -ArgumentList ('"' + $Path + '"')
    } catch { }
}

function global:Get-WbTrayMenuGeometry {
    param($Window, [double]$ShadowMargin = 10)
    if ($null -eq $Window -or -not $Window.IsVisible) {
        return [pscustomobject]@{ Left = 0; Top = 0; Right = 0; Bottom = 0; Bounds = [System.Drawing.Rectangle]::Empty }
    }
    $scaleX = 1.0; $scaleY = 1.0
    try {
        $src = [System.Windows.PresentationSource]::FromVisual($Window)
        if ($src -and $src.CompositionTarget) {
            $m = $src.CompositionTarget.TransformToDevice
            if ($m.M11 -gt 0) { $scaleX = $m.M11 }
            if ($m.M22 -gt 0) { $scaleY = $m.M22 }
        }
    } catch { }
    $left = [int][math]::Round(($Window.Left + $ShadowMargin) * $scaleX)
    $top = [int][math]::Round(($Window.Top + $ShadowMargin) * $scaleY)
    $width = [int][math]::Round(([math]::Max(0, $Window.ActualWidth - ($ShadowMargin * 2))) * $scaleX)
    $height = [int][math]::Round(([math]::Max(0, $Window.ActualHeight - ($ShadowMargin * 2))) * $scaleY)
    return [pscustomobject]@{
        Left = $left; Top = $top; Right = $left + $width; Bottom = $top + $height
        Bounds = [System.Drawing.Rectangle]::new($left, $top, $width, $height)
    }
}

function global:New-WbTrayPopupShell {
    param([double]$MinWidth = 216)
    $win = New-Object System.Windows.Window
    [System.Windows.NameScope]::SetNameScope($win, (New-Object System.Windows.NameScope))
    $win.WindowStyle = [System.Windows.WindowStyle]::None
    $win.ResizeMode = [System.Windows.ResizeMode]::NoResize
    $win.AllowsTransparency = $true
    $win.Background = [System.Windows.Media.Brushes]::Transparent
    $win.Topmost = $true
    $win.ShowInTaskbar = $false
    $win.SizeToContent = [System.Windows.SizeToContent]::WidthAndHeight
    $win.UseLayoutRounding = $true
    $win.SnapsToDevicePixels = $true

    $card = New-Object System.Windows.Controls.Border
    $card.CornerRadius = [System.Windows.CornerRadius]::new(10)
    $card.BorderThickness = [System.Windows.Thickness]::new(1)
    $card.Padding = [System.Windows.Thickness]::new(5, 6, 5, 6)
    $card.Margin = [System.Windows.Thickness]::new(10)
    $card.MinWidth = $MinWidth
    $card.SnapsToDevicePixels = $true
    $card.SetResourceReference([System.Windows.Controls.Border]::BackgroundProperty, 'Brush.Surface')
    $card.SetResourceReference([System.Windows.Controls.Border]::BorderBrushProperty, 'Brush.Border')

    $shadow = New-Object System.Windows.Media.Effects.DropShadowEffect
    $shadow.BlurRadius = 18
    $shadow.ShadowDepth = 3
    $shadow.Direction = 270
    $shadow.Color = [System.Windows.Media.Colors]::Black
    $shadow.Opacity = $(if ((Get-WbTrayThemeName) -eq 'Dark') { 0.42 } else { 0.16 })
    $card.Effect = $shadow

    $stack = New-Object System.Windows.Controls.StackPanel
    $stack.Orientation = [System.Windows.Controls.Orientation]::Vertical
    $card.Child = $stack
    $win.Content = $card
    return @{ Window = $win; Card = $card; Stack = $stack; Shadow = $shadow }
}

function global:New-WbTrayMenuRowVisual {
    param(
        [Parameter(Mandatory)]$Item,
        [Parameter(Mandatory)]$OwnerWindow,
        [bool]$IsSubmenu = $false
    )
    if ($Item.Kind -eq 'Separator') {
        $sep = New-Object System.Windows.Controls.Border
        $sep.Height = 1
        $sep.Margin = [System.Windows.Thickness]::new(8, 4, 8, 4)
        $sep.SnapsToDevicePixels = $true
        $sep.SetResourceReference([System.Windows.Controls.Border]::BackgroundProperty, 'Brush.Line')
        return $sep
    }

    $enabled = $true
    if ($null -ne $Item.EnabledCheck) { $enabled = [bool](& $Item.EnabledCheck) }
    $checked = $false
    if ($null -ne $Item.CheckedCheck) { $checked = [bool](& $Item.CheckedCheck) }

    $row = New-Object System.Windows.Controls.Border
    $row.CornerRadius = [System.Windows.CornerRadius]::new(6)
    $row.Padding = [System.Windows.Thickness]::new(6, 0, 10, 0)
    $row.Margin = [System.Windows.Thickness]::new(0, 1, 0, 1)
    $row.MinHeight = 32
    $row.Background = [System.Windows.Media.Brushes]::Transparent
    $row.Cursor = $(if ($enabled) { [System.Windows.Input.Cursors]::Hand } else { [System.Windows.Input.Cursors]::Arrow })
    $row.SnapsToDevicePixels = $true
    $row.IsEnabled = $enabled

    $grid = New-Object System.Windows.Controls.Grid
    $c0 = New-Object System.Windows.Controls.ColumnDefinition; $c0.Width = [System.Windows.GridLength]::new(24)
    $c1 = New-Object System.Windows.Controls.ColumnDefinition; $c1.Width = [System.Windows.GridLength]::new(1, [System.Windows.GridUnitType]::Star)
    $c2 = New-Object System.Windows.Controls.ColumnDefinition; $c2.Width = [System.Windows.GridLength]::Auto
    [void]$grid.ColumnDefinitions.Add($c0)
    [void]$grid.ColumnDefinitions.Add($c1)
    [void]$grid.ColumnDefinitions.Add($c2)

    $leftSlot = New-Object System.Windows.Controls.Border
    $leftSlot.Width = 20
    $leftSlot.Height = 20
    $leftSlot.CornerRadius = [System.Windows.CornerRadius]::new(5)
    $leftSlot.HorizontalAlignment = [System.Windows.HorizontalAlignment]::Center
    $leftSlot.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    [System.Windows.Controls.Grid]::SetColumn($leftSlot, 0)

    if ($Item.Kind -eq 'Toggle' -or $Item.Kind -eq 'Radio') {
        if ($checked) {
            $leftSlot.SetResourceReference([System.Windows.Controls.Border]::BackgroundProperty, 'Brush.AccentSoft')
            $leftSlot.Child = New-WbVectorIcon -Geometry 'M5.5,12.5 L10,17 L18.5,7.5' -Size 12 -BrushKey 'Brush.Accent' -StrokeThickness 2.2
        } else {
            $leftSlot.Background = [System.Windows.Media.Brushes]::Transparent
        }
    } elseif ($Item.Icon) {
        $iconBrush = $(if (-not $enabled) { 'Brush.Done' } elseif ($Item.Primary) { 'Brush.Accent' } else { 'Brush.TextMuted' })
        $leftSlot.Child = New-WbVectorIcon -Geometry $Item.Icon -Size 14 -BrushKey $iconBrush -StrokeThickness 1.7
    }
    [void]$grid.Children.Add($leftSlot)

    $label = New-Object System.Windows.Controls.TextBlock
    $label.Text = $Item.Label
    $label.FontSize = 12.5
    $label.FontWeight = $(if ($Item.Primary) { [System.Windows.FontWeights]::Medium } else { [System.Windows.FontWeights]::Normal })
    $label.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
    $label.Margin = [System.Windows.Thickness]::new(8, 0, 12, 0)
    $label.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, $(if ($enabled) { 'Brush.Text' } else { 'Brush.Done' }))
    [System.Windows.Controls.Grid]::SetColumn($label, 1)
    [void]$grid.Children.Add($label)

    if ($Item.Hint) {
        $hint = New-Object System.Windows.Controls.TextBlock
        $hint.Text = $Item.Hint
        $hint.FontSize = 11
        $hint.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $hint.Margin = [System.Windows.Thickness]::new(6, 0, 0, 0)
        $hint.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.TextMuted')
        [System.Windows.Controls.Grid]::SetColumn($hint, 2)
        [void]$grid.Children.Add($hint)
    } elseif ($Item.Kind -eq 'Submenu') {
        $chev = New-WbVectorIcon -Geometry 'M9,6 L15,12 L9,18' -Size 11 -BrushKey 'Brush.TextMuted' -StrokeThickness 1.8
        $chev.VerticalAlignment = [System.Windows.VerticalAlignment]::Center
        $chev.Margin = [System.Windows.Thickness]::new(8, 0, 0, 0)
        [System.Windows.Controls.Grid]::SetColumn($chev, 2)
        [void]$grid.Children.Add($chev)
    }

    if ($Item.Tooltip) { $row.ToolTip = $Item.Tooltip }
    $row.Child = $grid

    if ($enabled) {
        $row.Add_MouseEnter({
                param($s, $e)
                $hoverKey = $(if ($Item.Danger) { 'Brush.RedSoft' } else { 'Brush.NavSelected' })
                $s.SetResourceReference([System.Windows.Controls.Border]::BackgroundProperty, $hoverKey)
                if ($Item.Danger) {
                    $label.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.Red')
                    if ($leftSlot.Child -and $leftSlot.Child.Child -and $leftSlot.Child.Child.Children.Count -gt 0) {
                        $leftSlot.Child.Child.Children[0].SetResourceReference([System.Windows.Shapes.Path]::StrokeProperty, 'Brush.Red')
                    }
                }
                if (-not $IsSubmenu -and $global:WbNotify -and $global:WbNotify.TrayMenu) {
                    $global:WbNotify.TrayMenu.HandleParentRowEnter($Item, $s)
                }
            }.GetNewClosure())
        $row.Add_MouseLeave({
                param($s, $e)
                $keepSubHighlight = ($false -eq $IsSubmenu -and $Item.Kind -eq 'Submenu' -and $global:WbNotify -and $global:WbNotify.TrayMenu -and $global:WbNotify.TrayMenu.ActiveSubParentId -eq $Item.Id)
                if (-not $keepSubHighlight) {
                    $s.Background = [System.Windows.Media.Brushes]::Transparent
                }
                if ($Item.Danger) {
                    $label.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.Text')
                    if ($leftSlot.Child -and $leftSlot.Child.Child -and $leftSlot.Child.Child.Children.Count -gt 0) {
                        $leftSlot.Child.Child.Children[0].SetResourceReference([System.Windows.Shapes.Path]::StrokeProperty, 'Brush.TextMuted')
                    }
                }
                if (-not $IsSubmenu -and $Item.Kind -eq 'Submenu' -and $global:WbNotify -and $global:WbNotify.TrayMenu) {
                    $global:WbNotify.TrayMenu.ScheduleSubmenuClose()
                }
            }.GetNewClosure())
        $row.Add_MouseLeftButtonUp({
                param($s, $e)
                if ($e) { $e.Handled = $true }
                if ($Item.Kind -eq 'Submenu') {
                    if ($global:WbNotify -and $global:WbNotify.TrayMenu) {
                        $global:WbNotify.TrayMenu.OpenSubmenu($Item, $s)
                    }
                    return
                }
                if ($global:WbNotify -and $global:WbNotify.TrayMenu) { $global:WbNotify.TrayMenu.Close() }
                if ($Item.Action) { & $Item.Action }
            }.GetNewClosure())
    }
    return $row
}

function global:Build-WbTrayMenuItems {
    $ctx = $global:WbNotify
    $makeItem = {
        param($Id, $Label, $Kind, $Icon, $Action, [bool]$Primary = $false, [bool]$Danger = $false, $CheckedCheck = $null, $EnabledCheck = $null, $SubItems = @(), [string]$Hint = '', [string]$Tooltip = '')
        $obj = [pscustomobject]@{
            Id = $Id; Label = $Label; Kind = $Kind; Icon = $Icon; Action = $Action
            Primary = $Primary; Danger = $Danger; CheckedCheck = $CheckedCheck; EnabledCheck = $EnabledCheck
            SubItems = @($SubItems); Hint = $Hint; Tooltip = $Tooltip
        }
        $obj | Add-Member -MemberType ScriptMethod -Name PerformClick -Value {
            if ($this.EnabledCheck -and -not (& $this.EnabledCheck)) { return }
            if ($this.Action) { & $this.Action }
        }
        $obj | Add-Member -MemberType ScriptProperty -Name Checked -Value {
            if ($this.CheckedCheck) { return [bool](& $this.CheckedCheck) }
            return $false
        }
        $obj | Add-Member -MemberType ScriptProperty -Name Enabled -Value {
            if ($this.EnabledCheck) { return [bool](& $this.EnabledCheck) }
            return $true
        }
        return $obj
    }

    $navItems = @(
        (& $makeItem 'nav-overview' '总览' 'Action' 'M4,4 H10 V10 H4 Z M14,4 H20 V10 H14 Z M4,14 H10 V20 H4 Z M14,14 H20 V20 H14 Z' {
                Restore-WbMainWindow
                if ($global:WbNotify.NavigateAction) { & $global:WbNotify.NavigateAction 'Overview' }
            }),
        (& $makeItem 'nav-nand' 'NAND 计时' 'Action' 'M12,6 V12 L16,14 M12,21 A9,9 0 1 1 12,3 A9,9 0 1 1 12,21 Z' {
                Restore-WbMainWindow
                if ($global:WbNotify.NavigateAction) { & $global:WbNotify.NavigateAction 'Nand' }
            }),
        (& $makeItem 'nav-bake' '烘烤计时' 'Action' 'M12,3 C9.5,6.5 8,9 8,12.5 A4,4 0 0 0 16,12.5 C16,10.5 15,8.5 13.8,7 C13.5,9 12.2,9.8 11.5,8.2 C11.2,6.5 11.6,4.8 12,3 Z' {
                Restore-WbMainWindow
                if ($global:WbNotify.NavigateAction) { & $global:WbNotify.NavigateAction 'Bake' }
            }),
        (& $makeItem 'nav-todo' '待办清单' 'Action' 'M9,6 H20 M9,12 H20 M9,18 H20 M4,6 H5 M4,12 H5 M4,18 H5' {
                Restore-WbMainWindow
                if ($global:WbNotify.NavigateAction) { & $global:WbNotify.NavigateAction 'Todo' }
            }),
        (& $makeItem 'nav-settings' '设置' 'Action' 'M12,8.5 A3.5,3.5 0 1 0 12,15.5 A3.5,3.5 0 1 0 12,8.5 Z M19.4,15 A1.65,1.65 0 0 0 19.7,16.8 L19.8,16.9 A2,2 0 1 1 17,19.7 L16.9,19.6 A1.65,1.65 0 0 0 15.1,19.9 A1.65,1.65 0 0 0 14,21.4 V21.5 A2,2 0 1 1 10,21.5 V21.4 A1.65,1.65 0 0 0 8.9,19.9 A1.65,1.65 0 0 0 7.1,20.2 L7,20.3 A2,2 0 1 1 4.2,17.5 L4.3,17.4 A1.65,1.65 0 0 0 4.6,15.6 A1.65,1.65 0 0 0 3.1,14.5 H3 A2,2 0 1 1 3,10.5 H3.1 A1.65,1.65 0 0 0 4.6,9.4 A1.65,1.65 0 0 0 4.3,7.6 L4.2,7.5 A2,2 0 1 1 7,4.7 L7.1,4.8 A1.65,1.65 0 0 0 8.9,5.1 A1.65,1.65 0 0 0 10,3.6 V3.5 A2,2 0 1 1 14,3.5 V3.6 A1.65,1.65 0 0 0 15.1,5.1 A1.65,1.65 0 0 0 16.9,4.8 L17,4.7 A2,2 0 1 1 19.8,7.5 L19.7,7.6 A1.65,1.65 0 0 0 19.4,9.4 A1.65,1.65 0 0 0 20.9,10.5 H21 A2,2 0 1 1 21,14.5 H20.9 A1.65,1.65 0 0 0 19.4,15 Z' {
                Restore-WbMainWindow
                if ($global:WbNotify.NavigateAction) { & $global:WbNotify.NavigateAction 'Settings' }
            })
    )

    $dirItems = @(
        (& $makeItem 'dir-data' '数据目录' 'Action' 'M3,7 C3,5.9 3.9,5 5,5 H9.5 L11.5,7.5 H19 C20.1,7.5 21,8.4 21,9.5 V18 C21,19.1 20.1,20 19,20 H5 C3.9,20 3,19.1 3,18 Z' {
                Open-WbFolderPath $global:WbNotify.StateDir
            }),
        (& $makeItem 'dir-logs' '日志目录' 'Action' 'M3,7 C3,5.9 3.9,5 5,5 H9.5 L11.5,7.5 H19 C20.1,7.5 21,8.4 21,9.5 V18 C21,19.1 20.1,20 19,20 H5 C3.9,20 3,19.1 3,18 Z' {
                $p = Get-WbPrimaryLogFolder
                if ($p) { Open-WbFolderPath $p }
            } $false $false $null { [bool](Get-WbPrimaryLogFolder) }),
        (& $makeItem 'dir-app' '工作台目录' 'Action' 'M3,7 C3,5.9 3.9,5 5,5 H9.5 L11.5,7.5 H19 C20.1,7.5 21,8.4 21,9.5 V18 C21,19.1 20.1,20 19,20 H5 C3.9,20 3,19.1 3,18 Z' {
                if ($global:WbNotify.AppDir) { Open-WbFolderPath $global:WbNotify.AppDir }
            } $false $false $null { [bool]($global:WbNotify.AppDir -and [System.IO.Directory]::Exists($global:WbNotify.AppDir)) })
    )

    $themeItems = @(
        (& $makeItem 'theme-light' '冷白主题' 'Radio' '' {
                if ($global:WbNotify.ThemeAction) { & $global:WbNotify.ThemeAction 'Light' }
            } $false $false { (Get-WbTrayThemeName) -eq 'Light' }),
        (& $makeItem 'theme-dark' '深岩主题' 'Radio' '' {
                if ($global:WbNotify.ThemeAction) { & $global:WbNotify.ThemeAction 'Dark' }
            } $false $false { (Get-WbTrayThemeName) -eq 'Dark' })
    )

    $toggleSetting = {
        param([string]$SettingKey)
        $s = $global:WbNotify.State
        if ($s -and $s.settings) {
            $s.settings[$SettingKey] = -not [bool]$s.settings[$SettingKey]
            if ($global:WbNotify.SaveAction) { & $global:WbNotify.SaveAction }
            if ($global:WbNotify.SyncUiAction) { & $global:WbNotify.SyncUiAction }
        }
    }

    return @(
        (& $makeItem 'open' '打开个人工作台' 'Action' 'M4,4 H10 V10 H4 Z M14,4 H20 V10 H14 Z M4,14 H10 V20 H4 Z M14,14 H20 V20 H14 Z' {
                Restore-WbMainWindow
            } $true),
        (& $makeItem 'sep-1' '' 'Separator' '' $null),
        (& $makeItem 'jump' '快速跳转' 'Submenu' 'M12,3 L20,7.5 L12,12 L4,7.5 Z M4,12.5 L12,17 L20,12.5 M4,16.5 L12,21 L20,16.5' $null $false $false $null $null $navItems),
        (& $makeItem 'scan' '立即检查日志' 'Action' 'M20,11 A8,8 0 0 0 6.3,5.3 L4,7.5 M4,3.5 V7.5 H8 M4,13 A8,8 0 0 0 17.7,18.7 L20,16.5 M20,20.5 V16.5 H16' {
                if ($global:WbNotify.ScanAction) { & $global:WbNotify.ScanAction $true }
            }),
        (& $makeItem 'sep-2' '' 'Separator' '' $null),
        (& $makeItem 'toggle-popup' '桌面提醒弹窗' 'Toggle' '' { & $toggleSetting 'notifyPopup' }.GetNewClosure() $false $false { [bool]$global:WbNotify.State.settings.notifyPopup }),
        (& $makeItem 'toggle-flash' '任务栏闪烁' 'Toggle' '' { & $toggleSetting 'notifyFlash' }.GetNewClosure() $false $false { [bool]$global:WbNotify.State.settings.notifyFlash }),
        (& $makeItem 'toggle-tray' '关闭到托盘' 'Toggle' '' {
                $s = $global:WbNotify.State
                if ($s -and $s.settings) {
                    $directToTray = (-not [bool]$s.settings.confirmClose) -and [bool]$s.settings.closeToTray
                    $s.settings.confirmClose = $false
                    $s.settings.closeToTray = -not $directToTray
                    if ($global:WbNotify.SaveAction) { & $global:WbNotify.SaveAction }
                    if ($global:WbNotify.SyncUiAction) { & $global:WbNotify.SyncUiAction }
                }
            }.GetNewClosure() $false $false { (-not [bool]$global:WbNotify.State.settings.confirmClose) -and [bool]$global:WbNotify.State.settings.closeToTray }),
        (& $makeItem 'toggle-mute' '静音提醒' 'Toggle' '' { & $toggleSetting 'notifyMuted' }.GetNewClosure() $false $false { [bool]$global:WbNotify.State.settings.notifyMuted }),
        (& $makeItem 'sep-3' '' 'Separator' '' $null),
        (& $makeItem 'dirs' '打开目录' 'Submenu' 'M3,7 C3,5.9 3.9,5 5,5 H9.5 L11.5,7.5 H19 C20.1,7.5 21,8.4 21,9.5 V18 C21,19.1 20.1,20 19,20 H5 C3.9,20 3,19.1 3,18 Z' $null $false $false $null $null $dirItems),
        (& $makeItem 'theme' '外观主题' 'Submenu' 'M12,4 V6 M12,18 V20 M4,12 H6 M18,12 H20 M6.3,6.3 L7.7,7.7 M16.3,16.3 L17.7,17.7 M17.7,6.3 L16.3,7.7 M7.7,16.3 L6.3,17.7 M12,8 A4,4 0 1 0 12,16 A4,4 0 1 0 12,8 Z' $null $false $false $null $null $themeItems),
        (& $makeItem 'sep-4' '' 'Separator' '' $null),
        (& $makeItem 'restart' '重新启动' 'Action' 'M20,11 A8,8 0 1 0 18,17 M20,4 V11 H13' {
                if ($global:WbNotify.RestartAction) { & $global:WbNotify.RestartAction }
            }),
        (& $makeItem 'exit' '退出' 'Action' 'M12,3 V11 M7.05,5.05 A8,8 0 1 0 16.95,5.05' {
                if ($global:WbNotify.ExitAction) { & $global:WbNotify.ExitAction }
                else { Dispose-WbNotifications; if ($global:WbNotify.Window) { $global:WbNotify.Window.Close() } }
            } $false $true)
    )
}

function global:New-WbTrayMenuController {
    $items = @(Build-WbTrayMenuItems)
    $ctrl = [pscustomobject]@{
        Items = $items
        Window = $null
        SubWindow = $null
        ActiveSubParentId = ''
        ActiveParentRow = $null
        SubRowMap = @{}
        SubCloseTimer = $null
        DeactivateTimer = $null
        Closing = $false
    }

    $ctrl | Add-Member -MemberType ScriptProperty -Name Visible -Value {
        return [bool]($this.Window -and $this.Window.IsVisible)
    }
    $ctrl | Add-Member -MemberType ScriptProperty -Name Left -Value {
        return (Get-WbTrayMenuGeometry $this.Window).Left
    }
    $ctrl | Add-Member -MemberType ScriptProperty -Name Top -Value {
        return (Get-WbTrayMenuGeometry $this.Window).Top
    }
    $ctrl | Add-Member -MemberType ScriptProperty -Name Right -Value {
        return (Get-WbTrayMenuGeometry $this.Window).Right
    }
    $ctrl | Add-Member -MemberType ScriptProperty -Name Bottom -Value {
        return (Get-WbTrayMenuGeometry $this.Window).Bottom
    }
    $ctrl | Add-Member -MemberType ScriptProperty -Name Bounds -Value {
        return (Get-WbTrayMenuGeometry $this.Window).Bounds
    }

    $ctrl | Add-Member -MemberType ScriptMethod -Name CancelSubCloseTimer -Value {
        if ($this.SubCloseTimer) { try { $this.SubCloseTimer.Stop() } catch { }; $this.SubCloseTimer = $null }
    }
    $ctrl | Add-Member -MemberType ScriptMethod -Name CloseSubmenu -Value {
        $this.CancelSubCloseTimer()
        if ($this.ActiveParentRow) {
            try { $this.ActiveParentRow.Background = [System.Windows.Media.Brushes]::Transparent } catch { }
            $this.ActiveParentRow = $null
        }
        $this.ActiveSubParentId = ''
        if ($this.SubWindow) {
            $sw = $this.SubWindow
            $this.SubWindow = $null
            try { $sw.Close() } catch { }
        }
    }
    $ctrl | Add-Member -MemberType ScriptMethod -Name ScheduleSubmenuClose -Value {
        $this.CancelSubCloseTimer()
        if (-not $this.SubWindow) { return }
        $t = New-Object System.Windows.Threading.DispatcherTimer
        $t.Interval = [TimeSpan]::FromMilliseconds(150)
        $self = $this
        $t.Add_Tick({
                param($s, $e)
                $s.Stop()
                if ($self.SubWindow -and $self.SubWindow.IsMouseOver) { return }
                $self.CloseSubmenu()
            }.GetNewClosure())
        $this.SubCloseTimer = $t
        $t.Start()
    }
    $ctrl | Add-Member -MemberType ScriptMethod -Name ScheduleDeactivateCheck -Value {
        if ($this.DeactivateTimer) { try { $this.DeactivateTimer.Stop() } catch { }; $this.DeactivateTimer = $null }
        $t = New-Object System.Windows.Threading.DispatcherTimer
        $t.Interval = [TimeSpan]::FromMilliseconds(50)
        $self = $this
        $t.Add_Tick({
                param($s, $e)
                $s.Stop()
                $mainActive = [bool]($self.Window -and $self.Window.IsActive)
                $subActive = [bool]($self.SubWindow -and $self.SubWindow.IsActive)
                if (-not $mainActive -and -not $subActive) { $self.Close() }
            }.GetNewClosure())
        $this.DeactivateTimer = $t
        $t.Start()
    }
    $ctrl | Add-Member -MemberType ScriptMethod -Name OpenSubmenu -Value {
        param($ParentItem, $RowElement)
        $this.CancelSubCloseTimer()
        if (-not $ParentItem -or $ParentItem.Kind -ne 'Submenu' -or -not $this.Window -or -not $this.Window.IsVisible) { return }
        if ($this.ActiveSubParentId -eq $ParentItem.Id -and $this.SubWindow -and $this.SubWindow.IsVisible) { return }
        $this.CloseSubmenu()

        $shell = New-WbTrayPopupShell -MinWidth 170
        $subWin = $shell.Window
        Copy-WbThemeResources -TargetWindow $subWin
        foreach ($subItem in @($ParentItem.SubItems)) {
            [void]$shell.Stack.Children.Add((New-WbTrayMenuRowVisual -Item $subItem -OwnerWindow $subWin -IsSubmenu $true))
        }

        $self = $this
        $subWin.Add_MouseEnter({ $self.CancelSubCloseTimer() }.GetNewClosure())
        $subWin.Add_Deactivated({ $self.ScheduleDeactivateCheck() }.GetNewClosure())
        $subWin.Add_PreviewKeyDown({
                param($s, $e)
                if ($e.Key -eq [System.Windows.Input.Key]::Escape) { $self.Close(); $e.Handled = $true }
            }.GetNewClosure())

        $subWin.Opacity = 0
        $subWin.Left = -32000
        $subWin.Top = -32000
        $subWin.Show()
        $subWin.UpdateLayout()

        $scaleX = 1.0; $scaleY = 1.0
        try {
            $src = [System.Windows.PresentationSource]::FromVisual($this.Window)
            if ($src -and $src.CompositionTarget) {
                $fromDev = $src.CompositionTarget.TransformFromDevice
                if ($fromDev.M11 -gt 0) { $scaleX = $fromDev.M11 }
                if ($fromDev.M22 -gt 0) { $scaleY = $fromDev.M22 }
            }
        } catch { }

        $shadowMargin = 10.0
        $rowScreen = $RowElement.PointToScreen([System.Windows.Point]::new(0, 0))
        $rowDipTop = $rowScreen.Y * $scaleY
        $waPx = [System.Windows.Forms.Screen]::FromPoint([System.Drawing.Point]::new([int]$rowScreen.X, [int]$rowScreen.Y)).WorkingArea
        $waLeft = $waPx.Left * $scaleX
        $waTop = $waPx.Top * $scaleY
        $waRight = $waPx.Right * $scaleX
        $waBottom = $waPx.Bottom * $scaleY

        $parentVisibleRight = $this.Window.Left + $this.Window.ActualWidth - $shadowMargin
        $parentVisibleLeft = $this.Window.Left + $shadowMargin
        $subCardWidth = $subWin.ActualWidth - ($shadowMargin * 2)
        $subCardHeight = $subWin.ActualHeight - ($shadowMargin * 2)

        $targetCardLeft = $parentVisibleRight + 4
        if (($targetCardLeft + $subCardWidth) -gt $waRight) {
            $targetCardLeft = $parentVisibleLeft - $subCardWidth - 4
        }
        if ($targetCardLeft -lt $waLeft) { $targetCardLeft = $waLeft }

        $targetCardTop = $rowDipTop - 6
        if (($targetCardTop + $subCardHeight) -gt $waBottom) {
            $targetCardTop = $waBottom - $subCardHeight
        }
        if ($targetCardTop -lt $waTop) { $targetCardTop = $waTop }

        $subWin.Left = $targetCardLeft - $shadowMargin
        $subWin.Top = $targetCardTop - $shadowMargin
        $subWin.Opacity = 1

        $this.SubWindow = $subWin
        $this.ActiveSubParentId = $ParentItem.Id
        $this.ActiveParentRow = $RowElement
        $RowElement.SetResourceReference([System.Windows.Controls.Border]::BackgroundProperty, 'Brush.NavSelected')
    }
    $ctrl | Add-Member -MemberType ScriptMethod -Name HandleParentRowEnter -Value {
        param($Item, $RowElement)
        if ($Item.Kind -eq 'Submenu') {
            $this.OpenSubmenu($Item, $RowElement)
        } else {
            $this.CloseSubmenu()
        }
    }
    $ctrl | Add-Member -MemberType ScriptMethod -Name Close -Value {
        if ($this.Closing) { return }
        $this.Closing = $true
        try {
            if ($this.DeactivateTimer) { try { $this.DeactivateTimer.Stop() } catch { }; $this.DeactivateTimer = $null }
            $this.CloseSubmenu()
            if ($this.Window) {
                $w = $this.Window
                $this.Window = $null
                try { $w.Close() } catch { }
            }
            $this.SubRowMap = @{}
        } finally { $this.Closing = $false }
    }
    $ctrl | Add-Member -MemberType ScriptMethod -Name ShowAt -Value {
        param([System.Drawing.Point]$ScreenPoint)
        $this.Close()

        $shell = New-WbTrayPopupShell -MinWidth 218
        $win = $shell.Window
        Copy-WbThemeResources -TargetWindow $win
        $this.SubRowMap = @{}
        foreach ($item in $this.Items) {
            $row = New-WbTrayMenuRowVisual -Item $item -OwnerWindow $win -IsSubmenu $false
            if ($item.Kind -eq 'Submenu') { $this.SubRowMap[$item.Id] = $row }
            [void]$shell.Stack.Children.Add($row)
        }

        $self = $this
        $win.Add_Deactivated({ $self.ScheduleDeactivateCheck() }.GetNewClosure())
        $win.Add_PreviewKeyDown({
                param($s, $e)
                if ($e.Key -eq [System.Windows.Input.Key]::Escape) { $self.Close(); $e.Handled = $true }
            }.GetNewClosure())

        $win.Opacity = 0
        $win.Left = -32000
        $win.Top = -32000
        $win.Show()
        $win.UpdateLayout()

        $scaleX = 1.0; $scaleY = 1.0
        try {
            $src = [System.Windows.PresentationSource]::FromVisual($win)
            if ($src -and $src.CompositionTarget) {
                $fromDev = $src.CompositionTarget.TransformFromDevice
                if ($fromDev.M11 -gt 0) { $scaleX = $fromDev.M11 }
                if ($fromDev.M22 -gt 0) { $scaleY = $fromDev.M22 }
            }
        } catch { }

        $shadowMargin = 10.0
        $dipX = $ScreenPoint.X * $scaleX
        $dipY = $ScreenPoint.Y * $scaleY
        $waPx = [System.Windows.Forms.Screen]::FromPoint($ScreenPoint).WorkingArea
        $waLeft = $waPx.Left * $scaleX
        $waTop = $waPx.Top * $scaleY
        $waRight = $waPx.Right * $scaleX
        $waBottom = $waPx.Bottom * $scaleY

        $cardW = $win.ActualWidth - ($shadowMargin * 2)
        $cardH = $win.ActualHeight - ($shadowMargin * 2)
        $cardLeft = $dipX
        if (($cardLeft + $cardW) -gt $waRight) { $cardLeft = $dipX - $cardW }
        if (($cardLeft + $cardW) -gt $waRight) { $cardLeft = $waRight - $cardW }
        if ($cardLeft -lt $waLeft) { $cardLeft = $waLeft }

        $cardTop = $dipY - $cardH
        if ($cardTop -lt $waTop) { $cardTop = $dipY }
        if (($cardTop + $cardH) -gt $waBottom) { $cardTop = $waBottom - $cardH }
        if ($cardTop -lt $waTop) { $cardTop = $waTop }

        $win.Left = $cardLeft - $shadowMargin
        $win.Top = $cardTop - $shadowMargin
        $win.Opacity = 1
        $this.Window = $win

        try {
            Initialize-WbNotifyNative
            $hwnd = (New-Object System.Windows.Interop.WindowInteropHelper($win)).Handle
            if ($hwnd -ne [IntPtr]::Zero) { [void][WbNotifyNative]::SetForegroundWindow($hwnd) }
            [void]$win.Activate()
        } catch { }
    }
    return $ctrl
}

function global:Sync-WbTrayMuteMenu {
    # WPF 托盘菜单每次弹出都会读取最新设置并同步主题；保留此函数供设置页勾选联动调用。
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
    $menu = New-WbTrayMenuController
    $tray = New-Object System.Windows.Forms.NotifyIcon
    $tray.Icon = $icon
    $tray.Text = '个人工作台'
    $ctx.TrayIcon = $tray
    $ctx.TrayOwnedIcon = $icon
    $ctx.TrayMenu = $menu

    # 不交给 NotifyIcon 自动弹出，避免高缩放下菜单落到屏幕左上角。
    $tray.Add_MouseUp({
            param($sender, $eventArgs)
            if ($eventArgs.Button -eq [System.Windows.Forms.MouseButtons]::Right) {
                $trayMenu = $global:WbNotify.TrayMenu
                if ($trayMenu) {
                    $trayMenu.ShowAt([System.Windows.Forms.Cursor]::Position)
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
    if ($ctx.TrayMenu) { try { $ctx.TrayMenu.Close() } catch { } }
    if ($ctx.TrayOwnedIcon) { try { $ctx.TrayOwnedIcon.Dispose() } catch { } }
    $ctx.TrayIcon = $null
    $ctx.TrayMenu = $null
    $ctx.TrayOwnedIcon = $null
    $ctx.MuteItem = $null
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
    Copy-WbThemeResources -TargetWindow $popup -SourceWindow $mainWindow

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
    $primaryStyle = $popup.TryFindResource('Button.Primary')
    if ($null -ne $primaryStyle) { $viewButton.Style = $primaryStyle }
    [System.Windows.Automation.AutomationProperties]::SetAutomationId($viewButton, 'NotifyView')
    $dismissButton = New-Object System.Windows.Controls.Button
    $dismissButton.Name = 'NotifyDismiss'
    $dismissButton.Content = '知道了'
    $dismissButton.MinWidth = 76
    $baseStyle = $popup.TryFindResource('Button.Base')
    if ($null -ne $baseStyle) { $dismissButton.Style = $baseStyle }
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
        if ($TaskId -and $Status -in @('Done', 'LikelyDone', 'Due') -and $global:WbNotify.ConfirmCompletionAction) { & $global:WbNotify.ConfirmCompletionAction $TaskId }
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
    $dismissButton.Add_Click({
            param($sender, $eventArgs)
            $eventArgs.Handled = $true
            if ($TaskId -and $Status -in @('Done', 'LikelyDone', 'Due') -and $global:WbNotify.ConfirmCompletionAction) { & $global:WbNotify.ConfirmCompletionAction $TaskId }
            $popup.Close()
        }.GetNewClosure())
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
        [string]$AppDir = '',
        [bool]$Automated = $false,
        [scriptblock]$SaveAction = $null,
        [scriptblock]$ScanAction = $null,
        [scriptblock]$ExitAction = $null,
        [scriptblock]$LocateAction = $null,
        [scriptblock]$NavigateAction = $null,
        [scriptblock]$ThemeAction = $null,
        [scriptblock]$GetThemeAction = $null,
        [scriptblock]$SyncUiAction = $null
    )
    $global:WbNotify = @{
        Window = $Window; State = $State; StateDir = $StateDir; MutexSuffix = $MutexSuffix; IconPath = $IconPath; AppDir = $AppDir
        Automated = $Automated; SaveAction = $SaveAction; ScanAction = $ScanAction; ExitAction = $ExitAction; LocateAction = $LocateAction
        NavigateAction = $NavigateAction; ThemeAction = $ThemeAction; GetThemeAction = $GetThemeAction; SyncUiAction = $SyncUiAction
        TrayIcon = $null; TrayOwnedIcon = $null; TrayMenu = $null; MuteItem = $null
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
