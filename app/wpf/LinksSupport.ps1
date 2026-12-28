# 常用网址页面的工作台接入与 Homepage 多列分组呈现层（由 Ensure-PageLoaded 按需加载）。
function script:Ensure-WbLinksLibraryLoaded {
    if ('Workbench.Links.LinkStore' -as [type]) { return }
    $dllPath = [System.IO.Path]::GetFullPath((Join-Path $script:WpfDir '..\lib\Workbench.Links.dll'))
    if (-not [System.IO.File]::Exists($dllPath)) {
        throw "找不到网址模块组件：$dllPath（请先运行 tools\build-links-dll.ps1 编译）"
    }
    Add-Type -Path $dllPath
}

function script:Initialize-WbLinksSupport($Root) {
    Ensure-WbLinksLibraryLoaded
    $ui = @{
        Root              = $Root
        Search            = $Root.FindName('LinksSearch')
        SearchPlaceholder = $Root.FindName('LinksSearchPlaceholder')
        SearchClear       = $Root.FindName('LinksSearchClear')
        CountText         = $Root.FindName('LinksCountText')
        Add               = $Root.FindName('LinksAdd')
        EmptyAdd          = $Root.FindName('LinksEmptyAdd')
        OpenData          = $Root.FindName('LinksOpenData')
        NoticeBar         = $Root.FindName('LinksNoticeBar')
        NoticeDot         = $Root.FindName('LinksNoticeDot')
        NoticeText        = $Root.FindName('LinksNoticeText')
        NoticeClose       = $Root.FindName('LinksNoticeClose')
        EmptyCard         = $Root.FindName('LinksEmptyCard')
        NoMatchCard       = $Root.FindName('LinksNoMatchCard')
        ResetSearch       = $Root.FindName('LinksResetSearch')
        ColumnsHost       = $Root.FindName('LinksColumnsHost')
        ScrollViewer      = $Root.FindName('LinksScrollViewer')
    }
    foreach ($k in @($ui.Keys)) {
        if ($null -eq $ui[$k]) { throw "PageLinks.xaml 缺少控件：$k" }
        $script:Ui[$k] = $ui[$k]
    }
    # 同步暴露标准命名供测试与跨页检查使用。
    $script:Ui.LinksSearch = $ui.Search
    $script:Ui.LinksAdd = $ui.Add
    $script:Ui.LinksEmptyAdd = $ui.EmptyAdd
    $script:Ui.LinksEmptyCard = $ui.EmptyCard
    $script:Ui.LinksNoMatchCard = $ui.NoMatchCard
    $script:Ui.LinksColumnsHost = $ui.ColumnsHost
    $script:Ui.LinksCountText = $ui.CountText

    $store = New-Object Workbench.Links.LinkStore($script:StateDir)
    $items = $store.Load()
    $script:Links = @{
        Root             = $Root
        Ui               = $ui
        Store            = $store
        Items            = $items
        Launcher         = [Workbench.Links.LinkLauncher]::new()
        LaunchTimer      = [Windows.Threading.DispatcherTimer]::new()
        LastLaunchSeq    = 0L
        LastFailureSeq   = 0L
        LaunchFailureNoticeActive = $false
        LastColumnCount  = 0
        RowActionStyle   = $Root.FindResource('Links.RowActionButton')
    }

    $script:Links.LaunchTimer.Interval = [TimeSpan]::FromMilliseconds(50)
    $script:Links.LaunchTimer.Add_Tick({ Receive-WbLinkLaunchResults })
    $ui.Add.Add_Click({ Show-WbLinkDialog $null })
    $ui.EmptyAdd.Add_Click({ Show-WbLinkDialog $null })
    $ui.OpenData.Add_Click({ Open-WbLinksDataFolder })
    $ui.Search.Add_TextChanged({ Update-WbLinksSearchUi; Update-WbLinksView })
    $ui.SearchClear.Add_Click({ $script:Links.Ui.Search.Text = ''; $script:Links.Ui.Search.Focus() })
    $ui.ResetSearch.Add_Click({ $script:Links.Ui.Search.Text = ''; $script:Links.Ui.Search.Focus() })
    $ui.NoticeClose.Add_Click({ Hide-WbLinksNotice })
    $Root.Add_SizeChanged({
            if (-not $script:Links) { return }
            $cols = Get-WbLinksColumnCount
            if ($cols -ne $script:Links.LastColumnCount -and $script:Links.Items.Count -gt 0) {
                Update-WbLinksView
            }
        })

    if ($store.RecoveryRequired) {
        Show-WbLinksNotice ("网址数据文件和备份均无法读取，已暂停写入以保护原文件：" + $store.LastLoadError) 'Error'
    } elseif ($store.RecoveredFromBackup) {
        Show-WbLinksNotice '主网址文件无法读取，已自动从备份恢复；下次保存将保留原备份。' 'Warning'
    }
    Update-WbLinksSearchUi
    Update-WbLinksView
}

function script:Get-WbLinksColumnCount {
    $w = 0.0
    if ($script:Links -and $script:Links.Root) { $w = [double]$script:Links.Root.ActualWidth }
    if ($w -le 0 -and $script:Window) { $w = [Math]::Max(600.0, [double]$script:Window.Width - 220.0) }
    if ($w -ge 1080) { return 3 }
    if ($w -lt 580) { return 1 }
    return 2
}

function script:Show-WbLinksNotice([string]$Message, [string]$Tone = 'Info') {
    if (-not $script:Links) { return }
    $ui = $script:Links.Ui
    $script:Links.LaunchFailureNoticeActive = $false
    $ui.NoticeText.Text = $Message
    $dotKey = switch ($Tone) {
        'Error' { 'Brush.Red' }
        'Warning' { 'Brush.Orange' }
        default { 'Brush.Accent' }
    }
    $ui.NoticeDot.Background = Get-Brush $dotKey
    $ui.NoticeBar.Visibility = 'Visible'
}

function script:Hide-WbLinksNotice {
    if (-not $script:Links) { return }
    $script:Links.LaunchFailureNoticeActive = $false
    $script:Links.Ui.NoticeBar.Visibility = 'Collapsed'
}

function script:Update-WbLinksSearchUi {
    if (-not $script:Links) { return }
    $ui = $script:Links.Ui
    $hasText = -not [string]::IsNullOrEmpty($ui.Search.Text)
    $ui.SearchPlaceholder.Visibility = $(if ($hasText) { 'Collapsed' } else { 'Visible' })
    $ui.SearchClear.Visibility = $(if ($hasText) { 'Visible' } else { 'Collapsed' })
}

function script:Reload-WbLinksFromStore {
    if (-not $script:Links) { return }
    $script:Links.Items = $script:Links.Store.Load()
    Update-WbLinksView
}

function script:Find-WbLinkById([string]$Id) {
    if (-not $script:Links -or -not $Id) { return $null }
    foreach ($it in $script:Links.Items) {
        if ($it.Id -eq $Id) { return $it }
    }
    return $null
}

function script:Stop-WbLinksSupport {
    if ($script:Links.LaunchTimer) { $script:Links.LaunchTimer.Stop() }
    if ($script:Links.Launcher) { $script:Links.Launcher.Dispose() }
}

function script:Show-WbLaunchFailure([long]$Seq, [string]$Target, [string]$Message, [string]$Tone) {
    $script:Links.LastFailureSeq = $Seq
    Show-WbLinksNotice $Message $Tone
    $script:Links.LaunchFailureNoticeActive = $true
    if ($script:Ui.StatusText) { $script:Ui.StatusText.Text = $Message }
    Write-AppLog ("启动失败 #$Seq $Target $Message")
}

function script:Receive-WbLinkLaunchResults {
    $links = $script:Links
    foreach ($res in $links.Launcher.DrainResults()) {
        try {
            $dispatcher = $script:Window.Dispatcher
            if ($script:Closed -or !$dispatcher -or $dispatcher.HasShutdownStarted -or $dispatcher.HasShutdownFinished -or
                $res.RequestSeq -lt $links.LastLaunchSeq -or $res.RequestSeq -le $links.LastFailureSeq) { continue }
            if ($res.Status -in 'Failed','RejectedQueueFull') {
                $tone = if ($res.Status -eq 'RejectedQueueFull' -or $res.Kind -eq 'DataFolder') { 'Warning' } else { 'Error' }
                Show-WbLaunchFailure $res.RequestSeq $res.SanitizedTarget $res.Message $tone
            } elseif ($res.Kind -eq 'DataFolder') {
                if ($res.Message) { Show-WbLinksNotice $res.Message }
                if ($script:Ui.StatusText) {
                    $script:Ui.StatusText.Text = if ($res.Message) { $res.Message } else { '已打开数据目录' }
                }
            } elseif ($script:Ui.StatusText) {
                $script:Ui.StatusText.Text = "已在默认浏览器打开：$($res.DisplayName)"
            }
        } catch { Write-AppLog '处理网址启动结果失败。' }
    }
    if (!$links.Launcher.HasPendingWork) { $links.LaunchTimer.Stop() }
}

function script:Start-WbLinkLaunch($Item) {
    $links = $script:Links
    $seq = 0L
    $reason = ''
    $target = 'links.json'
    try {
        if ($Item) {
            $name = $Item.Name
            $accepted = $links.Launcher.EnqueueOpenUrl($Item.Url, $name, [ref]$seq, [ref]$reason)
            if (!$accepted) { $target = [Workbench.Links.LinkLauncher]::SanitizeUrlForLog($Item.Url) }
        } else {
            $name = '数据目录'
            $accepted = $links.Launcher.EnqueueOpenDataFolder($links.Store.FilePath, $script:StateDir, [ref]$seq, [ref]$reason)
        }
    } catch {
        # PS 5.1 对抛异常的方法不保证回写 out 参数。
        $links.LastLaunchSeq = $links.Launcher.LastRequestSeq
        Show-WbLaunchFailure $links.LastLaunchSeq '' '无法打开，请检查网址格式或默认浏览器设置。' 'Error'
        return
    }
    $links.LastLaunchSeq = $seq
    if (!$accepted) {
        Show-WbLaunchFailure $seq $target $reason 'Warning'
        return
    }
    if ($links.LaunchFailureNoticeActive) { Hide-WbLinksNotice }
    if ($script:Ui.StatusText) { $script:Ui.StatusText.Text = "正在打开：$name…" }
    if ($links.Launcher.HasPendingWork) { $links.LaunchTimer.Start() }
}

function script:Open-WbLinksDataFolder {
    if ($script:Links) { Start-WbLinkLaunch $null }
}

function script:Open-WbLinkById([string]$Id) {
    $item = Find-WbLinkById $Id
    if ($item) { Start-WbLinkLaunch $item }
}

function script:Copy-WbLinkById([string]$Id) {
    $item = Find-WbLinkById $Id
    if ($null -eq $item) { return }
    try {
        [System.Windows.Clipboard]::SetText([string]$item.Url)
        if ($script:Ui.StatusText) { $script:Ui.StatusText.Text = "已复制网址：$($item.Url)" }
        Show-WbLinksNotice ("已复制「$($item.Name)」链接：$($item.Url)") 'Info'
    } catch {
        Show-WbLinksNotice ('复制链接失败：' + $_.Exception.Message) 'Warning'
    }
}

function script:Delete-WbLinkById([string]$Id) {
    $item = Find-WbLinkById $Id
    if ($null -eq $item) { return }
    if ([System.Windows.MessageBox]::Show($script:Window, "确定删除「$($item.Name)」？`r`n$($item.Url)", '个人工作台', 'YesNo', 'Question') -ne 'Yes') { return }
    try {
        if ($script:Links.Store.Delete($Id)) {
            Reload-WbLinksFromStore
            if ($script:Ui.StatusText) { $script:Ui.StatusText.Text = "已删除网址：$($item.Name)" }
        }
    } catch {
        Show-WbLinksNotice ('删除失败：' + $_.Exception.Message) 'Error'
    }
}

function script:Move-WbLinkById([string]$Id, [int]$Delta) {
    if (-not $script:Links) { return }
    try {
        if ($script:Links.Store.MoveInGroup($Id, $Delta)) {
            Reload-WbLinksFromStore
        }
    } catch {
        Show-WbLinksNotice ('调整排序失败：' + $_.Exception.Message) 'Error'
    }
}

function script:Show-WbLinkGroupRenameDialog([string]$GroupName, [System.Windows.Window]$Owner = $script:Window) {
    $d = New-PanelWindow 'LinkRenameDialogPanel' '重命名分组' -Borderless
    $win = $d.Window
    $win.Owner = $Owner
    $nameBox = $d.Root.FindName('LinkRenameInput')
    $errorText = $d.Root.FindName('LinkRenameError')
    $store = $script:Links.Store
    $nameBox.Text = $GroupName
    $win.Add_ContentRendered({
            [void]$nameBox.Focus()
            $nameBox.SelectAll()
        }.GetNewClosure())
    $d.Root.FindName('LinkRenameCancel').Add_Click({ $win.Close() }.GetNewClosure())
    $d.Root.FindName('LinkRenameOk').Add_Click({
            try {
                $newName = $nameBox.Text.Trim()
                $changed = $store.RenameGroup($GroupName, $newName)
                if ($changed -eq 0 -and $newName -cne $GroupName) {
                    $errorText.Text = '这个分组已不存在。请刷新网址页面后再试。'
                    return
                }
                $win.Tag = $newName
                $win.Close()
            } catch {
                $errorText.Text = $_.Exception.GetBaseException().Message
            }
        }.GetNewClosure())
    [void]$win.ShowDialog()
    if ($null -ne $win.Tag) {
        Reload-WbLinksFromStore
        if ($script:Ui.StatusText -and $win.Tag -cne $GroupName) {
            $script:Ui.StatusText.Text = "分组已重命名为「$($win.Tag)」"
        }
    }
    return $win.Tag
}

function script:Test-WbClickInsideButton($OriginalSource, $Boundary) {
    $cur = $OriginalSource
    while ($null -ne $cur -and -not [object]::ReferenceEquals($cur, $Boundary)) {
        if ($cur -is [System.Windows.Controls.Primitives.ButtonBase]) { return $true }
        if ($cur -is [System.Windows.Media.Visual] -or $cur -is [System.Windows.Media.Media3D.Visual3D]) {
            $cur = [System.Windows.Media.VisualTreeHelper]::GetParent($cur)
        } else {
            $cur = [System.Windows.LogicalTreeHelper]::GetParent($cur)
        }
    }
    return $false
}

function script:New-WbLinkGroupCard($Section) {
    $card = New-Object System.Windows.Controls.Border
    $card.Background = Get-Brush 'Brush.Surface'
    $card.BorderBrush = Get-Brush 'Brush.Border'
    $card.BorderThickness = [System.Windows.Thickness]::new(1)
    $card.CornerRadius = [System.Windows.CornerRadius]::new(14)
    $card.Margin = [System.Windows.Thickness]::new(0, 0, 0, 14)
    $card.SnapsToDevicePixels = $true

    $outer = New-Object System.Windows.Controls.StackPanel

    # 分组标题栏
    $header = New-Object System.Windows.Controls.Border
    $header.Background = Get-Brush 'Brush.SurfaceAlt'
    $header.BorderBrush = Get-Brush 'Brush.Line'
    $header.BorderThickness = [System.Windows.Thickness]::new(0, 0, 0, 1)
    $header.CornerRadius = [System.Windows.CornerRadius]::new(13, 13, 0, 0)
    $header.Padding = [System.Windows.Thickness]::new(14, 6, 8, 6)

    $hdGrid = New-Object System.Windows.Controls.Grid
    $c0 = New-Object System.Windows.Controls.ColumnDefinition; $c0.Width = [System.Windows.GridLength]::Auto
    $c1 = New-Object System.Windows.Controls.ColumnDefinition; $c1.Width = [System.Windows.GridLength]::new(1, [System.Windows.GridUnitType]::Star)
    $c2 = New-Object System.Windows.Controls.ColumnDefinition; $c2.Width = [System.Windows.GridLength]::Auto
    $c3 = New-Object System.Windows.Controls.ColumnDefinition; $c3.Width = [System.Windows.GridLength]::Auto
    [void]$hdGrid.ColumnDefinitions.Add($c0); [void]$hdGrid.ColumnDefinitions.Add($c1)
    [void]$hdGrid.ColumnDefinitions.Add($c2); [void]$hdGrid.ColumnDefinitions.Add($c3)

    $dot = New-Object System.Windows.Controls.Border
    $dot.Width = 6; $dot.Height = 6; $dot.CornerRadius = [System.Windows.CornerRadius]::new(3)
    $dot.Background = Get-Brush 'Brush.Accent'; $dot.Opacity = 0.8
    $dot.VerticalAlignment = 'Center'; $dot.Margin = [System.Windows.Thickness]::new(0, 0, 8, 0)
    [System.Windows.Controls.Grid]::SetColumn($dot, 0)

    $hdTitle = New-Object System.Windows.Controls.TextBlock
    $hdTitle.Text = [string]$Section.GroupName
    $hdTitle.FontSize = 12.5
    $hdTitle.FontWeight = [System.Windows.FontWeights]::SemiBold
    $hdTitle.Foreground = Get-Brush 'Brush.Text'
    $hdTitle.VerticalAlignment = 'Center'
    $hdTitle.TextTrimming = 'CharacterEllipsis'
    [System.Windows.Controls.Grid]::SetColumn($hdTitle, 1)

    $cntPill = New-Object System.Windows.Controls.Border
    $cntPill.Background = Get-Brush 'Brush.Surface'
    $cntPill.BorderBrush = Get-Brush 'Brush.Line'
    $cntPill.BorderThickness = [System.Windows.Thickness]::new(1)
    $cntPill.CornerRadius = [System.Windows.CornerRadius]::new(9)
    $cntPill.Padding = [System.Windows.Thickness]::new(8, 1.5, 8, 1.5)
    $cntPill.VerticalAlignment = 'Center'
    $cntText = New-Object System.Windows.Controls.TextBlock
    $cntText.Text = "$($Section.Count) 项"
    $cntText.FontSize = 10.5
    $cntText.Foreground = Get-Brush 'Brush.TextMuted'
    $cntPill.Child = $cntText
    [System.Windows.Controls.Grid]::SetColumn($cntPill, 2)

    [void]$hdGrid.Children.Add($dot); [void]$hdGrid.Children.Add($hdTitle); [void]$hdGrid.Children.Add($cntPill)
    if ($Section.GroupName -ne [Workbench.Links.LinkItem]::DefaultGroup) {
        $rename = New-Object System.Windows.Controls.Button
        $rename.Content = '改名'
        $rename.Style = $script:Links.Root.FindResource('Button.Ghost')
        $rename.MinWidth = 0
        $rename.Height = 24
        $rename.Padding = [System.Windows.Thickness]::new(7, 0, 7, 0)
        $rename.Margin = [System.Windows.Thickness]::new(4, 0, 0, 0)
        $rename.ToolTip = '重命名分组'
        $rename.Tag = [string]$Section.GroupName
        [System.Windows.Automation.AutomationProperties]::SetName($rename, "重命名分组：$($rename.Tag)")
        [System.Windows.Controls.Grid]::SetColumn($rename, 3)
        $rename.Add_Click({ param($s, $e) [void](Show-WbLinkGroupRenameDialog $s.Tag) })
        [void]$hdGrid.Children.Add($rename)
    }
    $header.Child = $hdGrid
    [void]$outer.Children.Add($header)

    # 条目列表（圆角行 + 奇偶微差底色 + 细线描边，清楚区分每一行又不花哨）
    $rowsHost = New-Object System.Windows.Controls.StackPanel
    $rowsHost.Margin = [System.Windows.Thickness]::new(7, 6, 7, 7)

    $items = @($Section.Items)
    for ($i = 0; $i -lt $items.Count; $i++) {
        $item = $items[$i]
        $baseBgKey = $(if ($i % 2 -eq 0) { 'Brush.Surface' } else { 'Brush.SurfaceAlt' })

        $row = New-Object System.Windows.Controls.Border
        $row.Background = Get-Brush $baseBgKey
        $row.BorderBrush = Get-Brush 'Brush.Line'
        $row.BorderThickness = [System.Windows.Thickness]::new(1)
        $row.CornerRadius = [System.Windows.CornerRadius]::new(10)
        $row.Margin = [System.Windows.Thickness]::new(0, 2.5, 0, 2.5)
        $row.Padding = [System.Windows.Thickness]::new(10, 7, 10, 7)
        $row.MinHeight = 42
        $row.Cursor = [System.Windows.Input.Cursors]::Hand
        $row.SnapsToDevicePixels = $true
        $tip = "$($item.Name)`r`n$($item.Url)"
        if ($item.Note) { $tip += "`r`n$($item.Note)" }
        $row.ToolTip = $tip
        [System.Windows.Automation.AutomationProperties]::SetName($row, [string]$item.Name)

        $rg = New-Object System.Windows.Controls.Grid
        $rc0 = New-Object System.Windows.Controls.ColumnDefinition; $rc0.Width = [System.Windows.GridLength]::Auto
        $rc1 = New-Object System.Windows.Controls.ColumnDefinition; $rc1.Width = [System.Windows.GridLength]::new(1, [System.Windows.GridUnitType]::Star)
        $rc2 = New-Object System.Windows.Controls.ColumnDefinition; $rc2.Width = [System.Windows.GridLength]::Auto
        [void]$rg.ColumnDefinitions.Add($rc0); [void]$rg.ColumnDefinitions.Add($rc1); [void]$rg.ColumnDefinitions.Add($rc2)

        # 首字圆角徽章
        $badge = New-Object System.Windows.Controls.Border
        $badge.Width = 28; $badge.Height = 28
        $badge.CornerRadius = [System.Windows.CornerRadius]::new(9)
        $badge.Background = Get-Brush 'Brush.TagBg'
        $badge.BorderBrush = Get-Brush 'Brush.Line'
        $badge.BorderThickness = [System.Windows.Thickness]::new(1)
        $badge.VerticalAlignment = 'Center'
        $badgeText = New-Object System.Windows.Controls.TextBlock
        $badgeText.Text = [string]$item.Monogram
        $badgeText.FontSize = 11.5
        $badgeText.FontWeight = [System.Windows.FontWeights]::SemiBold
        $badgeText.Foreground = Get-Brush 'Brush.TagFg'
        $badgeText.HorizontalAlignment = 'Center'
        $badgeText.VerticalAlignment = 'Center'
        $badge.Child = $badgeText
        [System.Windows.Controls.Grid]::SetColumn($badge, 0)

        # 名称 + 备注
        $meta = New-Object System.Windows.Controls.StackPanel
        $meta.Margin = [System.Windows.Thickness]::new(10, 0, 8, 0)
        $meta.VerticalAlignment = 'Center'
        $nameText = New-Object System.Windows.Controls.TextBlock
        $nameText.Text = [string]$item.Name
        $nameText.FontSize = 13
        $nameText.FontWeight = [System.Windows.FontWeights]::Medium
        $nameText.Foreground = Get-Brush 'Brush.Text'
        $nameText.TextTrimming = 'CharacterEllipsis'
        [void]$meta.Children.Add($nameText)
        if (-not [string]::IsNullOrWhiteSpace($item.Note)) {
            $noteText = New-Object System.Windows.Controls.TextBlock
            $noteText.Text = [string]$item.Note
            $noteText.FontSize = 11
            $noteText.Foreground = Get-Brush 'Brush.TextMuted'
            $noteText.TextTrimming = 'CharacterEllipsis'
            $noteText.Margin = [System.Windows.Thickness]::new(0, 1, 0, 0)
            [void]$meta.Children.Add($noteText)
        }
        [System.Windows.Controls.Grid]::SetColumn($meta, 1)

        # 右侧：常态显示域名胶囊，悬停切换为操作按钮组
        $rightSlot = New-Object System.Windows.Controls.Grid
        $rightSlot.VerticalAlignment = 'Center'
        [System.Windows.Controls.Grid]::SetColumn($rightSlot, 2)

        $hostPill = New-Object System.Windows.Controls.Border
        $hostPill.Background = Get-Brush 'Brush.Canvas'
        $hostPill.BorderBrush = Get-Brush 'Brush.Line'
        $hostPill.BorderThickness = [System.Windows.Thickness]::new(1)
        $hostPill.CornerRadius = [System.Windows.CornerRadius]::new(8)
        $hostPill.Padding = [System.Windows.Thickness]::new(8, 2.5, 8, 2.5)
        $hostPill.VerticalAlignment = 'Center'
        $hostText = New-Object System.Windows.Controls.TextBlock
        $hostText.Text = [string]$item.DisplayHost
        $hostText.FontFamily = $script:Links.Root.FindResource('Font.Mono')
        $hostText.FontSize = 10.5
        $hostText.Foreground = Get-Brush 'Brush.TextMuted'
        $hostText.MaxWidth = 175
        $hostText.TextTrimming = 'CharacterEllipsis'
        $hostPill.Child = $hostText

        $opsPanel = New-Object System.Windows.Controls.StackPanel
        $opsPanel.Orientation = 'Horizontal'
        $opsPanel.Visibility = 'Collapsed'

        $btnCopy = New-Object System.Windows.Controls.Button
        $btnCopy.Content = '复制'
        $btnCopy.Style = $script:Links.RowActionStyle
        $btnCopy.Margin = [System.Windows.Thickness]::new(0, 0, 4, 0)
        $btnCopy.Tag = $item.Id
        $btnCopy.Add_Click({ param($s, $e) $e.Handled = $true; Copy-WbLinkById ([string]$s.Tag) })

        $btnEdit = New-Object System.Windows.Controls.Button
        $btnEdit.Content = '编辑'
        $btnEdit.Style = $script:Links.RowActionStyle
        $btnEdit.Margin = [System.Windows.Thickness]::new(0, 0, 4, 0)
        $btnEdit.Tag = $item.Id
        $btnEdit.Add_Click({ param($s, $e) $e.Handled = $true; $it = Find-WbLinkById ([string]$s.Tag); if ($it) { Show-WbLinkDialog $it } })

        $btnDel = New-Object System.Windows.Controls.Button
        $btnDel.Content = '删除'
        $btnDel.Style = $script:Links.RowActionStyle
        $btnDel.Tag = $item.Id
        $btnDel.Add_Click({ param($s, $e) $e.Handled = $true; Delete-WbLinkById ([string]$s.Tag) })

        [void]$opsPanel.Children.Add($btnCopy)
        [void]$opsPanel.Children.Add($btnEdit)
        [void]$opsPanel.Children.Add($btnDel)
        [void]$rightSlot.Children.Add($hostPill)
        [void]$rightSlot.Children.Add($opsPanel)

        [void]$rg.Children.Add($badge); [void]$rg.Children.Add($meta); [void]$rg.Children.Add($rightSlot)
        $row.Child = $rg

        $row.Tag = @{ Id = $item.Id; BaseBgKey = $baseBgKey; HostPill = $hostPill; OpsPanel = $opsPanel }
        $row.Add_MouseEnter({
                param($s, $e)
                $s.Background = Get-Brush 'Brush.AccentSoft'
                $s.BorderBrush = Get-Brush 'Brush.Accent'
                if ($s.Tag.HostPill) { $s.Tag.HostPill.Visibility = 'Collapsed' }
                if ($s.Tag.OpsPanel) { $s.Tag.OpsPanel.Visibility = 'Visible' }
            })
        $row.Add_MouseLeave({
                param($s, $e)
                $s.Background = Get-Brush $s.Tag.BaseBgKey
                $s.BorderBrush = Get-Brush 'Brush.Line'
                if ($s.Tag.HostPill) { $s.Tag.HostPill.Visibility = 'Visible' }
                if ($s.Tag.OpsPanel) { $s.Tag.OpsPanel.Visibility = 'Collapsed' }
            })
        $row.Add_MouseLeftButtonUp({
                param($s, $e)
                if (Test-WbClickInsideButton $e.OriginalSource $s) { return }
                $e.Handled = $true
                Open-WbLinkById ([string]$s.Tag.Id)
            })

        # 右键菜单支持打开、复制、编辑、同组上下移、删除
        $cm = New-Object System.Windows.Controls.ContextMenu
        foreach ($act in @(
                @{ Header = '在默认浏览器中打开'; Kind = 'Open'; Enabled = $true },
                @{ Header = '复制网址'; Kind = 'Copy'; Enabled = $true },
                @{ Header = '编辑…'; Kind = 'Edit'; Enabled = $true },
                @{ Header = '同组上移'; Kind = 'Up'; Enabled = ($i -gt 0) },
                @{ Header = '同组下移'; Kind = 'Down'; Enabled = ($i -lt ($items.Count - 1)) },
                @{ Header = '删除'; Kind = 'Delete'; Enabled = $true }
            )) {
            $mi = New-Object System.Windows.Controls.MenuItem
            $mi.Header = $act.Header
            $mi.IsEnabled = [bool]$act.Enabled
            $mi.Tag = @{ Id = $item.Id; Kind = $act.Kind }
            $mi.Add_Click({
                    param($s, $e)
                    $id = [string]$s.Tag.Id
                    switch ([string]$s.Tag.Kind) {
                        'Open' { Open-WbLinkById $id }
                        'Copy' { Copy-WbLinkById $id }
                        'Edit' { $it = Find-WbLinkById $id; if ($it) { Show-WbLinkDialog $it } }
                        'Up' { Move-WbLinkById $id -1 }
                        'Down' { Move-WbLinkById $id 1 }
                        'Delete' { Delete-WbLinkById $id }
                    }
                })
            [void]$cm.Items.Add($mi)
        }
        $row.ContextMenu = $cm

        [void]$rowsHost.Children.Add($row)
    }

    [void]$outer.Children.Add($rowsHost)
    $card.Child = $outer
    return $card
}

function script:Update-WbLinksView {
    if (-not $script:Links) { return }
    $ui = $script:Links.Ui
    $items = $script:Links.Items
    $query = [string]$ui.Search.Text
    $sections = @($script:Links.Store.BuildGroups($items, $query))
    $shownCount = 0
    foreach ($sec in $sections) { $shownCount += [int]$sec.Count }

    if ($items.Count -eq 0) {
        $ui.CountText.Text = '0 项'
        $ui.EmptyCard.Visibility = 'Visible'
        $ui.NoMatchCard.Visibility = 'Collapsed'
        $ui.ColumnsHost.Visibility = 'Collapsed'
        $ui.ColumnsHost.Children.Clear()
        $ui.ColumnsHost.ColumnDefinitions.Clear()
        return
    }

    $ui.EmptyCard.Visibility = 'Collapsed'
    if ([string]::IsNullOrWhiteSpace($query)) {
        $ui.CountText.Text = "$($items.Count) 项"
    } else {
        $ui.CountText.Text = "$shownCount / $($items.Count) 项"
    }

    if ($sections.Count -eq 0) {
        $ui.NoMatchCard.Visibility = 'Visible'
        $ui.ColumnsHost.Visibility = 'Collapsed'
        $ui.ColumnsHost.Children.Clear()
        $ui.ColumnsHost.ColumnDefinitions.Clear()
        return
    }

    $ui.NoMatchCard.Visibility = 'Collapsed'
    $ui.ColumnsHost.Visibility = 'Visible'

    $colCount = [Math]::Min((Get-WbLinksColumnCount), $sections.Count)
    $script:Links.LastColumnCount = $colCount
    $ui.ColumnsHost.Children.Clear()
    $ui.ColumnsHost.ColumnDefinitions.Clear()

    $colPanels = @()
    $colWeights = @()
    for ($c = 0; $c -lt $colCount; $c++) {
        $cd = New-Object System.Windows.Controls.ColumnDefinition
        $cd.Width = [System.Windows.GridLength]::new(1, [System.Windows.GridUnitType]::Star)
        [void]$ui.ColumnsHost.ColumnDefinitions.Add($cd)

        $sp = New-Object System.Windows.Controls.StackPanel
        if ($c -lt ($colCount - 1)) { $sp.Margin = [System.Windows.Thickness]::new(0, 0, 14, 0) }
        [System.Windows.Controls.Grid]::SetColumn($sp, $c)
        [void]$ui.ColumnsHost.Children.Add($sp)
        $colPanels += $sp
        $colWeights += 0
    }

    # 将分组卡片按当前列高估算分配到最矮的一列，避免单列拉长留白。
    foreach ($sec in $sections) {
        $bestCol = 0
        for ($c = 1; $c -lt $colCount; $c++) {
            if ($colWeights[$c] -lt $colWeights[$bestCol]) { $bestCol = $c }
        }
        [void]$colPanels[$bestCol].Children.Add((New-WbLinkGroupCard $sec))
        $colWeights[$bestCol] += (2 + [int]$sec.Count)
    }
}

function script:Update-WbLinksTheme {
    if ($script:PagesLoaded['Links'] -and $script:Links) {
        Update-WbLinksView
    }
}

function script:Get-WbLinkGroupMatches([string[]]$Names, [string]$Query) {
    $query = $Query.Trim()
    if (-not $query) { return $Names }

    # 优先显示连续匹配，再按原顺序补充隔字匹配（如“工测”匹配“工程测试”）。
    $partial = New-Object 'System.Collections.Generic.List[string]'
    $loose = New-Object 'System.Collections.Generic.List[string]'
    $comparison = [StringComparison]::OrdinalIgnoreCase
    $letters = ($query -replace '\s', '').ToCharArray()
    foreach ($name in $Names) {
        $pos = $name.IndexOf($query, $comparison)
        if ($pos -eq 0) { $name; continue }
        if ($pos -gt 0) { $partial.Add($name); continue }
        $next = 0
        foreach ($letter in $letters) {
            $pos = $name.IndexOf([string]$letter, $next, $comparison)
            if ($pos -lt 0) { break }
            $next = $pos + 1
        }
        if ($pos -ge 0) { $loose.Add($name) }
    }
    $partial
    $loose
}

function script:Get-WbLinkGroupNames {
    $names = $script:Links.Store.GetGroupNames($script:Links.Items)
    $default = [Workbench.Links.LinkItem]::DefaultGroup
    if ($names -notcontains $default) { $default }
    $names
}

function script:Initialize-WbLinkGroupPicker($Dialog) {
    $root = $Dialog.Root
    $picker = $root.FindName('LinkGroupPicker')
    $box = $root.FindName('LinkGroupInput')
    $toggle = $root.FindName('LinkGroupToggle')
    $popup = $root.FindName('LinkGroupPopup')
    $list = $root.FindName('LinkGroupSuggestions')
    $placeholder = $root.FindName('LinkGroupPlaceholder')
    $hint = $root.FindName('LinkGroupHint')
    $rename = $root.FindName('LinkRenameGroup')
    $popup.PlacementTarget = $picker
    $findGroups = ${function:Get-WbLinkGroupMatches}
    $getNames = ${function:Get-WbLinkGroupNames}
    $renameGroup = ${function:Show-WbLinkGroupRenameDialog}
    $groups = @{ Names = [string[]]@(& $getNames) }
    $default = [Workbench.Links.LinkItem]::DefaultGroup
    $owner = $Dialog.Window

    # 候选列表只负责建议，不自动补全或替换正在输入的名称。
    $refresh = {
        param([bool]$ShowAll)
        $query = $box.Text.Trim()
        $Names = $groups.Names
        $canRename = $query -ne $default -and $Names -contains $query
        $rename.Visibility = if ($canRename) { 'Visible' } else { 'Collapsed' }
        $hint.Visibility = if ($canRename) { 'Collapsed' } else { 'Visible' }
        $placeholder.Visibility = if ($box.Text.Length) { 'Collapsed' } else { 'Visible' }
        $hint.Text = if (-not $query) { '留空归入「常用网址」' }
                     elseif ($Names -contains $query) { '使用已有分组' }
                     else { '保存时新建此分组' }
        $list.SelectedIndex = -1
        if ($ShowAll) { $list.ItemsSource = $Names }
        else { $list.ItemsSource = [string[]]@(& $findGroups $Names $query) }
        if ($box.IsKeyboardFocused -and $list.Items.Count -gt 0) {
            $popup.Child.Width = $picker.ActualWidth
            $popup.IsOpen = $true
            $list.ScrollIntoView($list.Items[0])
        } else { $popup.IsOpen = $false }
    }.GetNewClosure()
    $choose = {
        param([string]$Name)
        $box.Text = $Name
        $box.CaretIndex = $box.Text.Length
        $popup.IsOpen = $false
    }.GetNewClosure()

    & $refresh $false
    $box.Add_TextChanged({ & $refresh $false }.GetNewClosure())
    $box.Add_GotKeyboardFocus({ & $refresh ($groups.Names -contains $box.Text.Trim()) }.GetNewClosure())
    $toggle.Add_Click({
            if ($popup.IsOpen -and $list.Items.Count -eq $groups.Names.Count) { $popup.IsOpen = $false; return }
            [void]$box.Focus()
            & $refresh $true
        }.GetNewClosure())
    $rename.Add_Click({
            $popup.IsOpen = $false
            $oldName = @($groups.Names -eq $box.Text.Trim())[0]
            if (-not $oldName) { return }
            $newName = & $renameGroup $oldName $owner
            if ($null -ne $newName) {
                $groups.Names = [string[]]@(& $getNames)
                & $choose $newName
                & $refresh $false
            }
        }.GetNewClosure())
    $list.Add_PreviewMouseLeftButtonDown({
            param($s, $e)
            $row = [System.Windows.Controls.ItemsControl]::ContainerFromElement($s, $e.OriginalSource)
            if ($row -is [System.Windows.Controls.ListBoxItem]) {
                $e.Handled = $true
                & $choose $row.Content
            }
        }.GetNewClosure())
    $box.Add_PreviewKeyDown({
            param($s, $e)
            if ($e.Key -in @('Down', 'Up')) {
                if (-not $popup.IsOpen) { & $refresh ($groups.Names -contains $box.Text.Trim()) }
                if (-not $popup.IsOpen) { return }
                $count = $list.Items.Count
                $index = $list.SelectedIndex
                if ($e.Key -eq 'Down') { $index = ($index + 1) % $count }
                elseif ($index -le 0) { $index = $count - 1 }
                else { $index-- }
                $list.SelectedIndex = $index
                $list.ScrollIntoView($list.SelectedItem)
                $e.Handled = $true
            } elseif ($popup.IsOpen -and $e.Key -eq 'Enter' -and $list.SelectedIndex -ge 0) {
                $e.Handled = $true
                & $choose $list.SelectedItem
            } elseif ($popup.IsOpen -and $e.Key -eq 'Escape') {
                $popup.IsOpen = $false
                $e.Handled = $true
            }
        }.GetNewClosure())
    $box.Add_LostKeyboardFocus({ $popup.IsOpen = $false }.GetNewClosure())
    $Dialog.Window.Add_PreviewMouseDown({
            if (-not $picker.IsMouseOver -and -not $popup.Child.IsMouseOver) { $popup.IsOpen = $false }
        }.GetNewClosure())
    $Dialog.Window.Add_Deactivated({ $popup.IsOpen = $false }.GetNewClosure())
    $Dialog.Window.Add_Closed({ $popup.IsOpen = $false }.GetNewClosure())
}

function script:New-WbLinkDialog($ExistingItem = $null) {
    $isNew = ($null -eq $ExistingItem)
    $d = New-PanelWindow 'LinkDialogPanel' $(if ($isNew) { '新增网址' } else { '编辑网址' }) -Borderless
    $root = $d.Root; $win = $d.Window
    $heading = $root.FindName('LinkDialogHeading')
    $nameBox = $root.FindName('LinkNameInput')
    $urlBox = $root.FindName('LinkUrlInput')
    $groupBox = $root.FindName('LinkGroupInput')
    $noteBox = $root.FindName('LinkNoteInput')
    $errText = $root.FindName('LinkError')
    $okBtn = $root.FindName('LinkOk')
    $cancelBtn = $root.FindName('LinkCancel')

    $heading.Text = $win.Title
    $heading.Add_MouseLeftButtonDown({ $win.DragMove() }.GetNewClosure())
    $getGroupNames = ${function:Get-WbLinkGroupNames}
    if (-not $isNew) {
        $nameBox.Text = [string]$ExistingItem.Name
        $urlBox.Text = [string]$ExistingItem.Url
        $groupBox.Text = [string]$ExistingItem.DisplayGroup
        $noteBox.Text = [string]$ExistingItem.Note
    }
    Initialize-WbLinkGroupPicker $d

    $localStore = $script:Links.Store
    $existingId = $(if ($isNew) { '' } else { [string]$ExistingItem.Id })
    $okBtn.Add_Click({
            try {
                $candidate = New-Object Workbench.Links.LinkItem
                $candidate.Id = $existingId
                $candidate.Name = $nameBox.Text
                $candidate.Url = $urlBox.Text
                $candidate.Group = $groupBox.Text.Trim()
                foreach ($g in (& $getGroupNames)) {
                    if ([string]::Equals($g, $candidate.Group, [StringComparison]::OrdinalIgnoreCase)) {
                        $candidate.Group = $g
                        break
                    }
                }
                $candidate.Note = $noteBox.Text
                $saved = $localStore.Upsert($candidate)
                $win.Tag = $saved
                $win.Close()
            } catch {
                $errText.Text = $_.Exception.Message
            }
        }.GetNewClosure())
    $cancelBtn.Add_Click({ $win.Close() }.GetNewClosure())
    $win.Add_ContentRendered({ [void]$nameBox.Focus() }.GetNewClosure())
    return $d
}

function script:Show-WbLinkDialog($ExistingItem = $null) {
    if (-not $script:Links) { return $null }
    $isNew = ($null -eq $ExistingItem)
    $win = (New-WbLinkDialog $ExistingItem).Window
    [void]$win.ShowDialog()

    $result = $win.Tag
    if ($null -ne $result) {
        Reload-WbLinksFromStore
        if ($script:Ui.StatusText) {
            $script:Ui.StatusText.Text = $(if ($isNew) { "已新增网址：$($result.Name)" } else { "已更新网址：$($result.Name)" })
        }
    }
    return $result
}
