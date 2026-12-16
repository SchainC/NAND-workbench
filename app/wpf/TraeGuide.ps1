# WPF-only guide. Browser calls stay in the background runspace.
function script:Connect-WbTraeGuide {
    $view = $script:Usage.View
    $root = $view.Root
    $view.TraeState = $script:TraeState
    $root.FindName('TraeHelp').Add_Click({ Show-WbTraeGuide 'Intro' })
    $root.FindName('TraeNext').Add_Click({
        switch ($script:TraeMode) {
            'Intro'   { Start-WbTraeRefresh -Interactive }
            'Running' { Hide-WbTraeGuide }
            'Failed'  {
                if ($script:TraeFailureAction -eq 'Login') { Show-WbTraeGuide 'Intro' }
                elseif ($script:TraeFailureAction -eq 'Official') { Hide-WbTraeGuide; Open-WbUsageOfficial }
                else { Start-WbTraeRefresh -Retry }
            }
            'Done' {
                Hide-WbTraeGuide
                $view = $script:Usage.View
                $view.Rendering = $true
                try {
                    $view.App = 'trae'; $view.Range = '30d'; $view.TableTab = 'rows'
                    $view.Page = 1; $view.ModelPage = 1; $view.Model = $null; $view.Search = ''
                    $view.Heatmap.Anchor = $view.Heatmap.Start = $view.Heatmap.End = $null
                    $view.Root.FindName('UsageAppTrae').IsChecked = $true
                } finally { $view.Rendering = $false }
                Start-WbUsageQuery
            }
        }
    })
    $root.FindName('TraeClose').Add_Click({ Hide-WbTraeGuide })
    $root.FindName('TraeCancel').Add_Click({
        if ($script:TraeMode -eq 'Running') { Request-WbTraeCancel }
        elseif ($script:TraeMode -eq 'Failed' -and $script:TraeFailureAction -eq 'Official') { Show-WbTraeGuide 'Intro' }
        else { Hide-WbTraeGuide }
    })
    $root.FindName('TraeReopen').Add_Click({ Request-WbTraeCancel -Restart })
    $root.FindName('TraeCopy').Add_Click({
        $root = $script:Usage.View.Root
        $url = $root.FindName('TraeUrl')
        try {
            [Windows.Clipboard]::SetText($url.Text)
            $root.FindName('TraeCopy').Content = '已复制'
        } catch {
            [void]$url.Focus()
            $url.SelectAll()
            $root.FindName('TraeNote').Text = '剪贴板暂不可用。请按 Ctrl+C 手动复制网址。'
        }
    })
    $root.FindName('TraeAuto').Add_Click({
        $root = $script:Usage.View.Root
        $next = $script:Usage.Settings.Clone()
        $next.AutoTrae = [bool]$root.FindName('TraeAuto').IsChecked
        try {
            Save-WbUsageSettings $next
            $root.FindName('AutoTrae').IsChecked = $next.AutoTrae
        } catch {
            $root.FindName('TraeAuto').IsChecked = $script:Usage.Settings.AutoTrae
            $root.FindName('TraeNote').Text = '未能保存自动检查设置，请稍后在用量设置中重试。'
        }
    })
    $root.Add_PreviewKeyDown({
        param($sender, $e)
        if ($sender.FindName('TraeOverlay').Visibility -eq 'Visible' -and $e.Key -eq 'Escape') {
            Hide-WbTraeGuide
            $e.Handled = $true
        }
    })
}

function script:Hide-WbTraeGuide {
    $root = $script:Usage.View.Root
    $root.FindName('TraeOverlay').Visibility = 'Collapsed'
    $root.FindName('UsageMain').IsEnabled = $true
    $script:TraeMode = $null
    [void]$root.FindName('UsageSync').Focus()
}

function script:Add-WbTraeGuideStep($Panel, [int]$Index, [string]$Title, [string]$Text, [int]$Current) {
    $row = New-Object Windows.Controls.DockPanel
    $row.Margin = '0,12,0,0'
    $dot = New-Object Windows.Controls.Border
    $dot.Width = $dot.Height = 24
    $dot.CornerRadius = '12'
    $dot.Margin = '0,0,12,0'
    $dot.VerticalAlignment = 'Top'
    $icon = New-Object Windows.Controls.TextBlock
    $icon.HorizontalAlignment = $icon.VerticalAlignment = 'Center'
    $icon.FontWeight = 'SemiBold'
    $icon.Text = [string]$Index
    $tone = 'Accent'
    if ($Current -gt $Index) { $tone = 'Green'; $icon.Text = '✓' }
    elseif ($Current -gt 0 -and $Index -gt $Current) { $tone = 'TextMuted' }
    $fill = if ($tone -eq 'TextMuted') { 'SurfaceSubtle' } else { $tone + 'Soft' }
    $dot.SetResourceReference([Windows.Controls.Border]::BackgroundProperty, "Brush.$fill")
    $icon.SetResourceReference([Windows.Controls.TextBlock]::ForegroundProperty, "Brush.$tone")
    $dot.Child = $icon
    [void]$row.Children.Add($dot)
    $copy = New-Object Windows.Controls.StackPanel
    $copy.VerticalAlignment = 'Center'
    $heading = New-Object Windows.Controls.TextBlock
    $heading.SetResourceReference([Windows.FrameworkElement]::StyleProperty, 'Text.Body')
    $heading.FontWeight = 'SemiBold'
    $heading.Text = $Title
    if ($Current -eq $Index) { $heading.SetResourceReference([Windows.Controls.TextBlock]::ForegroundProperty,'Brush.Accent') }
    [void]$copy.Children.Add($heading)
    if ($Text) {
        $body = New-Object Windows.Controls.TextBlock
        $body.SetResourceReference([Windows.FrameworkElement]::StyleProperty, 'Text.Caption')
        $body.Margin = '0,2,0,0'
        $body.TextWrapping = 'Wrap'
        $body.Text = $Text
        [void]$copy.Children.Add($body)
    }
    [void]$row.Children.Add($copy)
    [void]$Panel.Children.Add($row)
}

function script:Show-WbTraeGuide([string]$Mode) {
    $root = $script:Usage.View.Root
    if ($root.FindName('UsageSettingsOverlay').Visibility -eq 'Visible') { Close-WbUsageSettingsSheet }
    $root.FindName('UsageDetailOverlay').Visibility = 'Collapsed'
    foreach ($name in 'UsageRangePopup','UsageModelPopup','UsageColumnPopup') {
        $popup = $root.FindName($name)
        if ($popup) { $popup.IsOpen = $false }
    }
    $changed = $script:TraeMode -ne $Mode
    $script:TraeMode = $Mode
    $steps = $root.FindName('TraeSteps')
    $steps.Children.Clear()
    $success = $Mode -eq 'Done'
    $address = $Mode -eq 'Intro'
    $reopen = $false
    $canCancel = $true
    $cancel = '取消'
    $note = ''
    switch ($Mode) {
        'Intro' {
            $title = if ($script:TraeState -eq 'Login') { '重新登录 TRAE 企业版' } else { '连接 TRAE 企业版' }
            $hint = '先在工作台打开的专用窗口登录，再由工作台自动获取用量。'
            Add-WbTraeGuideStep $steps 1 '打开专用窗口' '点击下方按钮，将使用默认浏览器 Chrome 或 Edge 打开新窗口。' 0
            Add-WbTraeGuideStep $steps 2 '登录企业账号' '请在新窗口中登录。日常浏览器里的登录状态不会自动带过来。' 0
            Add-WbTraeGuideStep $steps 3 '进入「个人用量 → 用量管理」' '如果已经看到用量明细，停留在此页即可。' 0
            Add-WbTraeGuideStep $steps 4 '等待自动同步' '工作台会导出近 30 天的明细。请勿关闭窗口，无需手动下载。' 0
            $note = '登录状态保存在本机的专用浏览器配置中。工作台无需你的密码。'
            $next = '打开浏览器并登录'
        }
        'Running' {
            $job = $script:TraeJob
            $title = '正在同步 TRAE 用量'
            $step = $job.Progress.Step
            if ($step -eq 'Login' -and -not $job.Interactive) { $step = 'Check' }
            $position = @{Check=1; Open=1; Login=2; Navigate=3; Page=3; Select=4; Export=4; Download=4; Save=5}[$step]
            $hint = Get-WbTraeStepText $step
            $first = if ($job.Interactive) { '打开专用浏览器窗口' } else { '启动后台浏览器' }
            $second = if ($job.Interactive) { '登录 TRAE 企业版' } else { '检查登录状态' }
            $labels = @($first, $second, '识别个人用量页面', '获取近 30 天明细', '更新本地数据')
            for ($i=0; $i -lt $labels.Count; $i++) { Add-WbTraeGuideStep $steps ($i+1) $labels[$i] '' $position }
            $address = $job.Interactive -and $step -in 'Login','Navigate','Page'
            $reopen = $address -and -not $job.Progress.Cancel
            $canCancel = $step -ne 'Save' -and -not $job.Progress.Cancel
            if ($job.Progress.Cancel) { $hint = '正在关闭专用窗口，请稍候…' }
            $note = if ($address) { '请保持专用窗口打开，工作台识别到用量后会自动继续。' } else { '可以在后台继续，点击用量页右上角的「查看进度」可返回。' }
            $next = '后台继续'
            $cancel = '取消同步'
        }
        'Failed' {
            $title = 'TRAE 同步未完成'
            $hint = $script:TraeFailure
            $cancel = if ($script:TraeFailureAction -eq 'Official') { '重新连接' } else { '关闭' }
            $next = switch ($script:TraeFailureAction) {
                'Official' { '查看官方用量' }
                'Login' { '查看登录步骤' }
                default { '重试' }
            }
            $note = if (Test-WbTraeSaved) { '仍显示上次成功获取的明细。' } else { '连接成功后，工作台会自动显示用量。' }
        }
        'Done' {
            $title = 'TRAE 同步成功'
            $result = $script:TraeResult
            $hint = if ($result.CountRows) { '已更新近 30 天的官方明细，按北京时间统计。' } else { '已连接，近 30 天暂无用量记录。' }
            $root.FindName('TraeRows').Text = '{0:N0}' -f $result.CountRows
            $root.FindName('TraeCalls').Text = if ($null -ne $result.Calls) { '{0:N0}' -f $result.Calls } else { '—' }
            $root.FindName('TraeTokens').Text = '{0:N0}' -f $result.TotalTokens
            $root.FindName('TraeAuto').IsChecked = [bool]$script:Usage.Settings.AutoTrae
            $note = '计费 Token 估算为 {0:#,0.#}（实际 Token ÷ 2）。模型调用次数只统计问答。' -f $result.BillableTokens
            $next = '查看用量'
        }
    }
    $root.FindName('TraeClose').ToolTip = if ($Mode -eq 'Running') { '在后台继续' } else { '关闭' }
    $root.FindName('TraeTitle').Text = $title
    $root.FindName('TraeHint').Text = $hint
    $root.FindName('TraeNote').Text = $note
    $root.FindName('TraeNext').Content = $next
    $root.FindName('TraeCancel').Content = $cancel
    $root.FindName('TraeCancel').IsEnabled = $canCancel
    $root.FindName('TraeCancel').Visibility = if ($success) { 'Collapsed' } else { 'Visible' }
    $root.FindName('TraeAddress').Visibility = if ($address) { 'Visible' } else { 'Collapsed' }
    $root.FindName('TraeReopen').Visibility = if ($reopen) { 'Visible' } else { 'Collapsed' }
    $root.FindName('TraeSummary').Visibility = $root.FindName('TraeAuto').Visibility = if ($success) { 'Visible' } else { 'Collapsed' }
    $root.FindName('TraeOverlay').Visibility = 'Visible'
    $root.FindName('UsageMain').IsEnabled = $false
    if ($changed) {
        $root.FindName('TraeScroll').ScrollToTop()
        $root.FindName('TraeCopy').Content = '复制网址'
        [void]$root.FindName('TraeNext').Focus()
    }
}
