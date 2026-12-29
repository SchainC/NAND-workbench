# 常用网址页面的工作台接入与 Homepage 多列分组呈现层（由 Ensure-PageLoaded 按需加载）。
function script:Ensure-WbLinksLibraryLoaded {
    if ('Workbench.Links.LinkStore' -as [type]) { return }
    $dllPath = [System.IO.Path]::GetFullPath((Join-Path $script:WpfDir '..\lib\Workbench.Links.dll'))
    if (-not [System.IO.File]::Exists($dllPath)) {
        throw "找不到网址模块组件：$dllPath（请先运行 tools\build-links-dll.ps1 编译）"
    }
    Add-Type -Path $dllPath
}

function script:Initialize-WbLinksView($Root) {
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
    $debounceTimer = [Windows.Threading.DispatcherTimer]::new()
    $debounceTimer.Interval = [TimeSpan]::FromMilliseconds(120)
    $debounceTimer.Add_Tick({
            if (-not $script:Links) { return }
            $script:Links.SearchDebounceTimer.Stop()
            $script:Links.SearchDebouncePending = $false
            Update-WbLinksView
        })
    $script:Links = @{
        Root                      = $Root
        Ui                        = $ui
        Store                     = $store
        Items                     = @()
        Launcher                  = $null
        LaunchTimer               = [Windows.Threading.DispatcherTimer]::new()
        LastLaunchSeq             = 0L
        LastFailureSeq            = 0L
        LaunchFailureNoticeActive = $false
        LastAvailableColumns      = 0
        LastColumnCount           = 0
        LastLayoutSignature       = ''
        LastLayout                = $null
        LayoutGeneration          = 0L
        VisibleRowIds             = (New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
        ContextMenu               = $null
        ContextMenuRow            = $null
        ContextMenuTargetId       = ''
        ContextMenuOpenGeneration = -1L
        ContextMenuUpItem         = $null
        ContextMenuDownItem       = $null
        SearchDebounceTimer       = $debounceTimer
        SearchDebouncePending     = $false
        SearchDebounceEnabled     = (-not [bool]$script:IsAutomatedRun)
        SuppressSearchDebounce    = $false
    }

    # 单一共享 ContextMenu 挂载在 LinksColumnsHost，按 Opening 命中行动态启用上移/下移。
    $sharedCm = New-Object System.Windows.Controls.ContextMenu
    $menuStyle = $Root.TryFindResource('Menu.Base')
    if ($menuStyle -is [System.Windows.Style]) { $sharedCm.Style = $menuStyle }
    $miStyle = $Root.TryFindResource('MenuItem.Base')
    foreach ($act in @(
            @{ Header = '在默认浏览器中打开'; Kind = 'Open' },
            @{ Header = '复制网址'; Kind = 'Copy' },
            @{ Header = '编辑…'; Kind = 'Edit' },
            @{ Header = '同组上移'; Kind = 'Up' },
            @{ Header = '同组下移'; Kind = 'Down' },
            @{ Header = '删除'; Kind = 'Delete' }
        )) {
        $mi = New-Object System.Windows.Controls.MenuItem
        $mi.Header = $act.Header
        $mi.Tag = $act.Kind
        if ($miStyle -is [System.Windows.Style]) { $mi.Style = $miStyle }
        $mi.Add_Click({
                param($s, $e)
                if (-not $script:Links) { return }
                $meta = $null
                if ($script:Links.ContextMenu -and $script:Links.ContextMenu.Tag -is [hashtable]) {
                    $meta = $script:Links.ContextMenu.Tag
                }
                $id = $(if ($meta) { [string]$meta.Id } else { [string]$script:Links.ContextMenuTargetId })
                $gen = $(if ($meta) { [long]$meta.Gen } else { [long]$script:Links.ContextMenuOpenGeneration })
                if (-not $id -or $gen -ne [long]$script:Links.LayoutGeneration) { return }
                if (-not $script:Links.VisibleRowIds -or -not $script:Links.VisibleRowIds.Contains($id)) { return }
                $targetItem = Find-WbLinkById $id
                if ($null -eq $targetItem) { return }
                switch ([string]$s.Tag) {
                    'Open' { Open-WbLinkById $id }
                    'Copy' { Copy-WbLinkById $id }
                    'Edit' { Flush-WbLinksSearch; Show-WbLinkDialog $targetItem }
                    'Up' { Move-WbLinkById $id -1 }
                    'Down' { Move-WbLinkById $id 1 }
                    'Delete' { Delete-WbLinkById $id }
                }
            })
        if ($act.Kind -eq 'Up') { $script:Links.ContextMenuUpItem = $mi }
        elseif ($act.Kind -eq 'Down') { $script:Links.ContextMenuDownItem = $mi }
        [void]$sharedCm.Items.Add($mi)
    }
    $sharedCm.Add_Closed({ Clear-WbLinksContextMenuRow })
    $script:Links.ContextMenu = $sharedCm
    $ui.ColumnsHost.ContextMenu = $sharedCm

    $ui.ColumnsHost.Add_ContextMenuOpening({
            param($s, $e)
            if (-not $script:Links) { $e.Handled = $true; return }
            Invalidate-WbLinksContextMenu
            if ($script:Links.SearchDebouncePending -or ($script:Links.SearchDebounceTimer -and $script:Links.SearchDebounceTimer.IsEnabled)) {
                Flush-WbLinksSearch
                if ($script:Links.Ui.ColumnsHost) { $script:Links.Ui.ColumnsHost.UpdateLayout() }
            }
            $rv = Find-WbLinkRowViewFromSource $e.OriginalSource $s
            if ($null -eq $rv -or -not (Test-WbLinkRowInCurrentLayout $rv)) {
                $e.Handled = $true
                return
            }
            $gen = [long]$script:Links.LayoutGeneration
            $rv.IsContextMenuActive = $true
            $script:Links.ContextMenuRow = $rv
            $script:Links.ContextMenuTargetId = [string]$rv.Id
            $script:Links.ContextMenuOpenGeneration = $gen
            if ($script:Links.ContextMenu) {
                $script:Links.ContextMenu.Tag = @{ Id = [string]$rv.Id; Gen = $gen }
            }
            if ($script:Links.ContextMenuUpItem) { $script:Links.ContextMenuUpItem.IsEnabled = [bool]$rv.CanMoveUp }
            if ($script:Links.ContextMenuDownItem) { $script:Links.ContextMenuDownItem.IsEnabled = [bool]$rv.CanMoveDown }
        })
    $ui.ColumnsHost.Add_ContextMenuClosing({ Clear-WbLinksContextMenuRow })
    $ui.ColumnsHost.Add_PreviewKeyDown({
            param($s, $e)
            if (-not $script:Links) { return }
            if ($e.Key -eq [System.Windows.Input.Key]::Enter -or $e.Key -eq [System.Windows.Input.Key]::Space) {
                $src = $e.OriginalSource -as [System.Windows.Controls.Border]
                if ($null -ne $src -and $src.Name -eq 'LinkRowCard' -and $src.DataContext -is [Workbench.Links.LinkRowView]) {
                    $e.Handled = $true
                    Open-WbLinkById ([string]$src.DataContext.Id)
                }
            } elseif ($e.Key -eq [System.Windows.Input.Key]::Escape) {
                if ($script:Links.ContextMenu -and $script:Links.ContextMenu.IsOpen) {
                    Invalidate-WbLinksContextMenu
                    $e.Handled = $true
                } elseif ($s.IsKeyboardFocusWithin) {
                    [System.Windows.Input.Keyboard]::ClearFocus()
                    $e.Handled = $true
                }
            }
        })

    $ui.ColumnsHost.AddHandler([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent, [System.Windows.RoutedEventHandler] {
            param($s, $e)
            if (-not $script:Links) { return }
            $btn = $e.OriginalSource -as [System.Windows.Controls.Primitives.ButtonBase]
            if ($null -eq $btn) {
                $cur = $e.OriginalSource
                while ($null -ne $cur -and -not [object]::ReferenceEquals($cur, $s)) {
                    if ($cur -is [System.Windows.Controls.Primitives.ButtonBase]) { $btn = $cur; break }
                    if ($cur -is [System.Windows.Media.Visual] -or $cur -is [System.Windows.Media.Media3D.Visual3D]) {
                        $cur = [System.Windows.Media.VisualTreeHelper]::GetParent($cur)
                    } else {
                        $cur = [System.Windows.LogicalTreeHelper]::GetParent($cur)
                    }
                }
            }
            if ($null -eq $btn) { return }
            $action = [string]$btn.Tag
            if (-not $action) { return }
            $e.Handled = $true
            switch ($action) {
                'RenameGroup' {
                    $card = $btn.DataContext
                    if ($card -is [Workbench.Links.LinkGroupCardView] -and $card.CanRename) {
                        Flush-WbLinksSearch
                        [void](Show-WbLinkGroupRenameDialog ([string]$card.GroupName))
                    }
                }
                'Copy' {
                    $rv = $btn.DataContext
                    if ($rv -is [Workbench.Links.LinkRowView]) { Copy-WbLinkById ([string]$rv.Id) }
                }
                'Edit' {
                    $rv = $btn.DataContext
                    if ($rv -is [Workbench.Links.LinkRowView]) {
                        Flush-WbLinksSearch
                        $it = Find-WbLinkById ([string]$rv.Id)
                        if ($it) { Show-WbLinkDialog $it }
                    }
                }
                'Delete' {
                    $rv = $btn.DataContext
                    if ($rv -is [Workbench.Links.LinkRowView]) { Delete-WbLinkById ([string]$rv.Id) }
                }
            }
        })

    $ui.ColumnsHost.Add_MouseLeftButtonUp({
            param($s, $e)
            if (-not $script:Links) { return }
            if (Test-WbClickInsideButton $e.OriginalSource $s) { return }
            $rv = Find-WbLinkRowViewFromSource $e.OriginalSource $s
            if ($null -ne $rv) {
                $e.Handled = $true
                Open-WbLinkById ([string]$rv.Id)
            }
        })

    $script:Links.LaunchTimer.Interval = [TimeSpan]::FromMilliseconds(50)
    $script:Links.LaunchTimer.Add_Tick({ Receive-WbLinkLaunchResults })
    $ui.Add.Add_Click({ Flush-WbLinksSearch; Show-WbLinkDialog $null })
    $ui.EmptyAdd.Add_Click({ Flush-WbLinksSearch; Show-WbLinkDialog $null })
    $ui.OpenData.Add_Click({ Open-WbLinksDataFolder })
    $ui.Search.Add_TextChanged({
            if (-not $script:Links) { return }
            Update-WbLinksSearchUi
            if ($script:Links.SuppressSearchDebounce) { return }
            if ([string]::IsNullOrEmpty($script:Links.Ui.Search.Text) -or -not [bool]$script:Links.SearchDebounceEnabled) {
                Cancel-WbLinksSearchDebounce
                Update-WbLinksView
            } else {
                $script:Links.SearchDebouncePending = $true
                $script:Links.SearchDebounceTimer.Stop()
                $script:Links.SearchDebounceTimer.Start()
            }
        })
    $ui.SearchClear.Add_Click({ Set-WbLinksSearchImmediate ''; [void]$script:Links.Ui.Search.Focus() })
    $ui.ResetSearch.Add_Click({ Set-WbLinksSearchImmediate ''; [void]$script:Links.Ui.Search.Focus() })
    $ui.NoticeClose.Add_Click({ Hide-WbLinksNotice })
    $Root.Add_SizeChanged({
            if (-not $script:Links) { return }
            $availableCols = Get-WbLinksColumnCount
            if ($availableCols -ne $script:Links.LastAvailableColumns -and $script:Links.Items.Count -gt 0) {
                Update-WbLinksView
            }
        })
}

function script:Initialize-WbLinksSupport($Root) {
    # 首次实际进入时才读取书签及恢复状态，预热期间文件仍可被外部更新。
    if ($script:Links.Root -ne $Root) { Initialize-WbLinksView $Root }
    $store = $script:Links.Store
    $script:Links.Items = $store.Load()
    if (-not $script:Links.Launcher) { $script:Links.Launcher = [Workbench.Links.LinkLauncher]::new() }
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
    return [Workbench.Links.LinkLayoutPlanner]::CalculateAvailableColumns($w)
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
    if ($ui.NoticeDot -is [System.Windows.FrameworkElement]) {
        $ui.NoticeDot.SetResourceReference([System.Windows.Controls.Border]::BackgroundProperty, $dotKey)
    } else {
        $ui.NoticeDot.Background = $dotKey
    }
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

function script:Cancel-WbLinksSearchDebounce {
    if (-not $script:Links) { return }
    if ($script:Links.SearchDebounceTimer) { $script:Links.SearchDebounceTimer.Stop() }
    $script:Links.SearchDebouncePending = $false
}

function script:Flush-WbLinksSearch {
    if (-not $script:Links) { return }
    if ($script:Links.SearchDebouncePending -or ($script:Links.SearchDebounceTimer -and $script:Links.SearchDebounceTimer.IsEnabled)) {
        if ($script:Links.SearchDebounceTimer) { $script:Links.SearchDebounceTimer.Stop() }
        $script:Links.SearchDebouncePending = $false
        Update-WbLinksSearchUi
        Update-WbLinksView
    }
}

function script:Set-WbLinksSearchImmediate([string]$Text) {
    if (-not $script:Links) { return }
    $prev = [bool]$script:Links.SuppressSearchDebounce
    $script:Links.SuppressSearchDebounce = $true
    try {
        Cancel-WbLinksSearchDebounce
        $script:Links.Ui.Search.Text = $Text
        Update-WbLinksSearchUi
        Update-WbLinksView
    } finally {
        $script:Links.SuppressSearchDebounce = $prev
    }
}

function script:Clear-WbLinksContextMenuRow {
    if (-not $script:Links) { return }
    if ($script:Links.ContextMenuRow -is [Workbench.Links.LinkRowView]) {
        $script:Links.ContextMenuRow.IsContextMenuActive = $false
    }
    $script:Links.ContextMenuRow = $null
}

function script:Invalidate-WbLinksContextMenu {
    if (-not $script:Links) { return }
    Clear-WbLinksContextMenuRow
    $script:Links.ContextMenuTargetId = ''
    $script:Links.ContextMenuOpenGeneration = -1L
    if ($script:Links.ContextMenu) {
        $script:Links.ContextMenu.Tag = $null
        if ($script:Links.ContextMenu.IsOpen) {
            $script:Links.ContextMenu.IsOpen = $false
        }
    }
}

function script:Test-WbLinkRowInCurrentLayout($RowView) {
    if (-not $script:Links -or $RowView -isnot [Workbench.Links.LinkRowView]) { return $false }
    $id = [string]$RowView.Id
    if (-not $id -or -not $script:Links.VisibleRowIds -or -not $script:Links.VisibleRowIds.Contains($id)) { return $false }
    $layout = $script:Links.LastLayout
    if ($null -eq $layout -or $null -eq $layout.Columns) { return $false }
    foreach ($colView in $layout.Columns) {
        if ($null -eq $colView -or $null -eq $colView.Cards) { continue }
        foreach ($card in $colView.Cards) {
            if ($null -eq $card -or $null -eq $card.Rows) { continue }
            foreach ($r in $card.Rows) {
                if ([object]::ReferenceEquals($r, $RowView)) { return $true }
            }
        }
    }
    return $false
}

function script:Reload-WbLinksFromStore {
    if (-not $script:Links) { return }
    Cancel-WbLinksSearchDebounce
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
    Cancel-WbLinksSearchDebounce
    Invalidate-WbLinksContextMenu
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
    Flush-WbLinksSearch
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
    Flush-WbLinksSearch
    if (-not [string]::IsNullOrWhiteSpace([string]$script:Links.Ui.Search.Text)) { return }
    try {
        if ($script:Links.Store.MoveInGroup($Id, $Delta)) {
            Reload-WbLinksFromStore
        }
    } catch {
        Show-WbLinksNotice ('调整排序失败：' + $_.Exception.Message) 'Error'
    }
}

function script:Show-WbLinkGroupRenameDialog([string]$GroupName, [System.Windows.Window]$Owner = $script:Window) {
    Flush-WbLinksSearch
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

function script:Find-WbLinkRowViewFromSource($OriginalSource, $Boundary) {
    $cur = $OriginalSource
    while ($null -ne $cur -and -not [object]::ReferenceEquals($cur, $Boundary)) {
        if ($cur -is [System.Windows.FrameworkElement] -and $cur.DataContext -is [Workbench.Links.LinkRowView]) {
            return [Workbench.Links.LinkRowView]$cur.DataContext
        }
        if ($cur -is [System.Windows.FrameworkContentElement] -and $cur.DataContext -is [Workbench.Links.LinkRowView]) {
            return [Workbench.Links.LinkRowView]$cur.DataContext
        }
        if ($cur -is [System.Windows.Media.Visual] -or $cur -is [System.Windows.Media.Media3D.Visual3D]) {
            $cur = [System.Windows.Media.VisualTreeHelper]::GetParent($cur)
        } else {
            $cur = [System.Windows.LogicalTreeHelper]::GetParent($cur)
        }
    }
    return $null
}

function script:Update-WbLinksView {
    if (-not $script:Links) { return }
    $ui = $script:Links.Ui
    $items = $script:Links.Items
    $query = [string]$ui.Search.Text
    $isFiltered = -not [string]::IsNullOrWhiteSpace($query)
    $availableCols = Get-WbLinksColumnCount
    $script:Links.LastAvailableColumns = $availableCols

    $sections = $script:Links.Store.BuildGroups($items, $query)
    $layout = [Workbench.Links.LinkLayoutPlanner]::Build($sections, $availableCols, $isFiltered)

    # 先更新总数文案、空态/无匹配卡片可见性与 LastAvailableColumns，再按 Signature 短路。
    if ($items.Count -eq 0) {
        $ui.CountText.Text = '0 项'
        $ui.EmptyCard.Visibility = 'Visible'
        $ui.NoMatchCard.Visibility = 'Collapsed'
        $ui.ColumnsHost.Visibility = 'Collapsed'
        Invalidate-WbLinksContextMenu
        $script:Links.LayoutGeneration = [long]$script:Links.LayoutGeneration + 1L
        $script:Links.VisibleRowIds = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
        $script:Links.LastLayoutSignature = $layout.Signature
        $script:Links.LastLayout = $layout
        $script:Links.LastColumnCount = 0
        $ui.ColumnsHost.ItemsSource = $null
        $ui.ColumnsHost.DataContext = $null
        return
    }

    $ui.EmptyCard.Visibility = 'Collapsed'
    if ($isFiltered) {
        $ui.CountText.Text = "$($layout.ShownCount) / $($items.Count) 项"
    } else {
        $ui.CountText.Text = "$($items.Count) 项"
    }

    if ($layout.ShownCount -eq 0) {
        $ui.NoMatchCard.Visibility = 'Visible'
        $ui.ColumnsHost.Visibility = 'Collapsed'
        Invalidate-WbLinksContextMenu
        $script:Links.LayoutGeneration = [long]$script:Links.LayoutGeneration + 1L
        $script:Links.VisibleRowIds = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
        $script:Links.LastLayoutSignature = $layout.Signature
        $script:Links.LastLayout = $layout
        $script:Links.LastColumnCount = 0
        $ui.ColumnsHost.ItemsSource = $null
        $ui.ColumnsHost.DataContext = $null
        return
    }

    $ui.NoMatchCard.Visibility = 'Collapsed'
    $ui.ColumnsHost.Visibility = 'Visible'

    if ($layout.Signature -ceq $script:Links.LastLayoutSignature -and $null -ne $ui.ColumnsHost.ItemsSource) {
        return
    }

    Invalidate-WbLinksContextMenu
    $nextVisibleIds = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    if ($layout.Columns) {
        foreach ($colView in $layout.Columns) {
            if ($null -eq $colView -or $null -eq $colView.Cards) { continue }
            foreach ($card in $colView.Cards) {
                if ($null -eq $card -or $null -eq $card.Rows) { continue }
                foreach ($r in $card.Rows) {
                    if ($null -ne $r -and -not [string]::IsNullOrEmpty($r.Id)) { [void]$nextVisibleIds.Add([string]$r.Id) }
                }
            }
        }
    }
    $script:Links.LayoutGeneration = [long]$script:Links.LayoutGeneration + 1L
    $script:Links.VisibleRowIds = $nextVisibleIds
    $script:Links.LastLayoutSignature = $layout.Signature
    $script:Links.LastLayout = $layout
    $script:Links.LastColumnCount = $layout.ActualColumns
    $ui.ColumnsHost.DataContext = $layout
    $ui.ColumnsHost.ItemsSource = $layout.Columns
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
