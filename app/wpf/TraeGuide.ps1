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
    $invokeGuideApiSync = {
        $root = $script:Usage.View.Root
        $email = $root.FindName('TraeGuideEmail').Text.Trim()
        $pwdBox = $root.FindName('TraeGuidePassword')
        $password = $pwdBox.Password
        $err = $root.FindName('TraeGuideCredError')
        $err.Visibility = 'Collapsed'; $err.Text = ''
        $dbPath = Join-Path $script:StateDir 'usage\usage.db'
        try {
            if (-not (Import-WbTraeApiModule)) { throw '找不到 TRAE 直连模块 UsageTraeApi.ps1。' }
            $saved = Get-WbTraeCredentialSummary $dbPath
            if ($password) {
                Save-WbTraeCredentials -DbPath $dbPath -Email $email -Password $password
                $pwdBox.Clear()
            } elseif ($saved -and (-not $email -or $email -ceq $saved.Email)) {
                # Reuse existing encrypted credentials without re-entering password.
            } else {
                throw '请输入 TRAE 企业版登录邮箱和密码。'
            }
            if (Get-Command Update-WbTraeSettingsCredentialsUi -ErrorAction SilentlyContinue) { Update-WbTraeSettingsCredentialsUi }
            Start-WbTraeRefresh -UseApi
        } catch {
            $err.Text = $_.Exception.Message
            $err.Visibility = 'Visible'
        }
    }
    $root.FindName('TraeGuideApiSync').Add_Click($invokeGuideApiSync)
    $root.FindName('TraeGuidePassword').Add_KeyDown({
        param($sender, $e)
        if ($e.Key -eq [System.Windows.Input.Key]::Enter) { & $invokeGuideApiSync; $e.Handled = $true }
    }.GetNewClosure())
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
    $directLogin = $Mode -eq 'Intro'
    $reopen = $false
    $canCancel = $true
    $cancel = '取消'
    $note = ''
    switch ($Mode) {
        'Intro' {
            $title = if ($script:TraeState -eq 'Login') { '重新登录 TRAE 企业版' } else { '连接 TRAE 企业版' }
            $hint = '推荐在下方直接输入企业版邮箱和密码（免浏览器，约 1~2 秒完成）；若公司仅支持扫码或 SSO 登录，也可通过浏览器窗口登录。'
            Add-WbTraeGuideStep $steps 1 '打开专用窗口（浏览器备用方式）' '点击下方「打开浏览器并登录」，将使用 Chrome 或 Edge 打开新窗口。' 0
            Add-WbTraeGuideStep $steps 2 '登录企业账号' '请在新窗口中登录。日常浏览器里的登录状态不会自动带过来。' 0
            Add-WbTraeGuideStep $steps 3 '进入「个人用量 → 用量管理」' '如果已经看到用量明细，停留在此页即可。' 0
            Add-WbTraeGuideStep $steps 4 '等待自动同步' '工作台会导出近 30 天的明细。请勿关闭窗口，无需手动下载。' 0
            $note = '直连密码以本机 Windows DPAPI 加密保存；浏览器方式则仅保留独立配置目录。'
            $next = '打开浏览器并登录'
            $dbPath = Join-Path $script:StateDir 'usage\usage.db'
            $savedCred = if (Import-WbTraeApiModule) { Get-WbTraeCredentialSummary $dbPath } else { $null }
            $emailBox = $root.FindName('TraeGuideEmail')
            $pwdBox = $root.FindName('TraeGuidePassword')
            $errBox = $root.FindName('TraeGuideCredError')
            if ($savedCred -and -not $emailBox.Text) { $emailBox.Text = $savedCred.Email }
            $pwdBox.Clear()
            $errBox.Visibility = 'Collapsed'; $errBox.Text = ''
            $root.FindName('TraeGuideApiSync').Content = if ($savedCred) { '直连同步（免浏览器）' } else { '保存并直连同步' }
        }
        'Running' {
            $job = $script:TraeJob
            $step = $job.Progress.Step
            if ($job.UseApi) {
                $title = '正在直连同步 TRAE 用量'
                $position = @{ApiLogin=1; ApiFetch=2; Save=3}[$step]
                if (-not $position) { $position = 1 }
                $hint = Get-WbTraeStepText $step
                $labels = @('连接 TRAE 企业版接口', '拉取近 30 天用量明细', '更新本地数据')
                for ($i=0; $i -lt $labels.Count; $i++) { Add-WbTraeGuideStep $steps ($i+1) $labels[$i] '' $position }
                $address = $false
                $reopen = $false
                $canCancel = $step -ne 'Save' -and -not $job.Progress.Cancel
                if ($job.Progress.Cancel) { $hint = '正在取消同步，请稍候…' }
                $note = '纯接口直连，不会打开浏览器窗口；也可点「后台继续」在后台完成。'
                $next = '后台继续'
                $cancel = '取消同步'
            } else {
                $title = '正在同步 TRAE 用量'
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
    $root.FindName('TraeDirectLogin').Visibility = if ($directLogin) { 'Visible' } else { 'Collapsed' }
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
