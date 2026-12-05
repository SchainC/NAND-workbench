# SkillManagerWpf.ps1：Skill 管理工具 WPF 四页入口（Windows PowerShell 5.1，STA）。
# 独立工具：不 dot-source 主工作台任何脚本；仅 Copy 同步；不修改 Agent 内部配置。
# 状态读写复用 SkillStore，Skill 解析/导入/部署/移除复用 SkillCore。
param(
    [int]$AutoCloseSeconds = 0,
    [string]$MarkerPath = ''
)

$ErrorActionPreference = 'Stop'

$script:InitExitCode = 4
$script:DuplicateExitCode = 5
$script:InitPhase = 'module'
$script:StateDir = $null
$script:Window = $null
$script:Mutex = $null
$script:Closed = $false
$script:ContentRendered = $false
$script:SmokeError = ''
$script:SmokeInfo = @{}
$script:CurrentPage = 'Library'
$script:AgentSelection = $null
$script:ProjectSelection = $null
$script:Navigating = $false
$script:UpdatingAgentCombo = $false
$script:UpdatingProjectList = $false
$script:Ui = @{}

function Write-Diag([string]$Text) {
    try {
        if ($env:SM_WPF_DIAG) { [System.IO.File]::AppendAllText($env:SM_WPF_DIAG, ('[' + [datetime]::Now.ToString('HH:mm:ss.fff') + '] ' + $Text + "`r`n"), (New-Object System.Text.UTF8Encoding($false))) }
    } catch { }
}
function Write-AppLog([string]$Text) {
    try {
        $dir = $(if ($script:StateDir) { $script:StateDir } else { $env:TEMP })
        [void][System.IO.Directory]::CreateDirectory($dir)
        $line = '[' + [datetime]::Now.ToString('yyyy-MM-dd HH:mm:ss') + '] ' + $Text
        [System.IO.File]::AppendAllText((Join-Path $dir 'error.log'), $line + "`r`n", (New-Object System.Text.UTF8Encoding($false)))
    } catch { }
    Write-Diag $Text
}

# ------------------------------ 基础助手 ------------------------------
function Save-State {
    try { Save-SmState $script:StateDir $script:State }
    catch {
        Write-AppLog ('状态保存失败：' + $_.Exception.Message)
        if ($script:Ui.StatusText) { $script:Ui.StatusText.Text = '状态保存失败：' + $_.Exception.Message }
    }
}
function Get-Brush([string]$Key) {
    if ($script:Window -and $script:Window.Resources.Contains($Key)) { return $script:Window.Resources[$Key] }
    return [System.Windows.Media.Brushes]::Transparent
}
function Set-Status([string]$Text) { if ($script:Ui.StatusText) { $script:Ui.StatusText.Text = $Text } }
function Show-SmMessage([string]$Msg, [string]$Icon = 'Information') {
    if ($env:SM_SMOKE) { Write-AppLog ('消息：' + $Msg); return }
    try { [void][System.Windows.MessageBox]::Show($script:Window, $Msg, 'Skill 管理', 'OK', $Icon) } catch { }
}
function Confirm-Sm([string]$Msg) {
    if ($env:SM_SMOKE) { return $true }
    try { return ([System.Windows.MessageBox]::Show($script:Window, $Msg, 'Skill 管理', 'YesNo', 'Question') -eq 'Yes') } catch { return $false }
}
function Select-Folder([string]$Initial = '') {
    $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
    $dlg.ShowNewFolderButton = $true
    if ($Initial -and [System.IO.Directory]::Exists($Initial)) { $dlg.SelectedPath = $Initial }
    if ($dlg.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) { return $dlg.SelectedPath }
    return $null
}
function Open-SmDir([string]$Dir) {
    if ($Dir -and [System.IO.Directory]::Exists($Dir)) { Start-Process explorer.exe -ArgumentList ('"' + $Dir + '"') }
    else { Set-Status ('目录不存在：' + $Dir) }
}
function Apply-SmTheme {
    $dict = $script:Window.Resources['Theme.Light']
    if ($null -eq $dict) { throw '主题资源缺失：Theme.Light' }
    foreach ($k in @($dict.Keys)) { $script:Window.Resources[$k] = $dict[$k] }
}

# ------------------------------ 页面切换与刷新 ------------------------------
function Show-SmPage([string]$Name) {
    if ($Name -notin @('Library', 'Agent', 'Project', 'Settings')) { return }
    $script:CurrentPage = $Name
    $script:Navigating = $true
    try {
        $script:Ui.PageLibrary.Visibility = $(if ($Name -eq 'Library') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageAgent.Visibility = $(if ($Name -eq 'Agent') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageProject.Visibility = $(if ($Name -eq 'Project') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageSettings.Visibility = $(if ($Name -eq 'Settings') { 'Visible' } else { 'Collapsed' })
        foreach ($pair in @(@('Library', $script:Ui.NavLibrary), @('Agent', $script:Ui.NavAgent), @('Project', $script:Ui.NavProject), @('Settings', $script:Ui.NavSettings))) {
            $pair[1].IsChecked = ($pair[0] -eq $Name)
        }
    } finally { $script:Navigating = $false }
    if ($Name -eq 'Library') { Update-Library }
    if ($Name -eq 'Agent') { Update-AgentCombo }
    if ($Name -eq 'Project') { Update-ProjectList }
    if ($Name -eq 'Settings') { Update-Settings }
}
function Refresh-CurrentPage {
    if ($script:CurrentPage -eq 'Agent') { Update-Agent }
    elseif ($script:CurrentPage -eq 'Project') { Update-Project }
    elseif ($script:CurrentPage -eq 'Settings') { Update-Settings }
    else { Update-Library }
}

function Update-Library {
    $lib = Get-SmLibraryDir $script:State
    $script:Ui.LibDirText.Text = $lib
    $rows = @()
    foreach ($s in (Get-SmLibrarySkills $lib)) {
        $deps = @(Get-SmSkillDeployments $script:State $s['id'])
        $labels = @()
        foreach ($d in $deps) {
            $label = [string]$d['targetId']
            if ($d['scope'] -eq 'agent') { $a = Find-SmAgent $script:State $d['targetId']; if ($a) { $label = [string]$a['name'] } }
            else { $p = Find-SmProject $script:State $d['targetId']; if ($p) { $label = [string]$p['name'] } }
            $labels += $label
        }
        $rows += [pscustomobject]@{
            Id = $s['id']; Name = $s['name']; Description = $s['description']; Dir = $s['dir']
            Targets = ($labels -join '、'); DeployCount = $deps.Count
        }
    }
    $script:Ui.LibraryGrid.ItemsSource = @($rows)
    $script:Ui.LibEmpty.Visibility = $(if ($rows.Count -eq 0) { 'Visible' } else { 'Collapsed' })
}

function Get-TargetRows([string]$Dir, [string]$Scope, [string]$TargetId) {
    $lib = Get-SmLibraryDir $script:State
    $rows = @()
    foreach ($s in (Get-SmTargetSkills $Dir $script:State $Scope $TargetId $lib)) {
        $status = '外部安装'; $brush = 'Brush.TextMuted'
        if ($s['drift']) { $status = '内容已变更'; $brush = 'Brush.Orange' }
        elseif ($s['tracked']) { $status = '本工具部署'; $brush = 'Brush.Green' }
        elseif ($s['inLibrary']) { $status = '库中已有'; $brush = 'Brush.Accent' }
        $rows += [pscustomobject]@{
            Id = $s['id']; Name = $s['name']; Description = $s['description']; Dir = $s['dir']
            Status = $status; StatusBrush = (Get-Brush $brush)
        }
    }
    return ,$rows
}

function Update-AgentCombo {
    $script:UpdatingAgentCombo = $true
    try {
        $combo = $script:Ui.AgentCombo
        $combo.Items.Clear()
        $enabled = @($script:State['agents'] | Where-Object { $_['enabled'] })
        foreach ($a in $enabled) {
            $item = New-Object System.Windows.Controls.ComboBoxItem
            $item.Content = [string]$a['name']
            $item.Tag = [string]$a['id']
            [void]$combo.Items.Add($item)
        }
        $desired = $script:AgentSelection
        $valid = $false
        foreach ($a in $enabled) { if ([string]$a['id'] -eq $desired) { $valid = $true; break } }
        if (-not $valid) { $desired = $(if ($enabled.Count -gt 0) { [string]$enabled[0]['id'] } else { $null }) }
        $sel = $null
        foreach ($i in $combo.Items) { if ([string]$i.Tag -eq $desired) { $sel = $i; break } }
        $combo.SelectedItem = $sel
        $script:AgentSelection = $desired
    } finally { $script:UpdatingAgentCombo = $false }
    Update-Agent
}
function Update-Agent {
    $a = Find-SmAgent $script:State $script:AgentSelection
    if ($null -eq $a) {
        $script:Ui.AgentDirText.Text = ''
        $script:Ui.AgentGrid.ItemsSource = @()
        $script:Ui.AgentEmpty.Visibility = 'Visible'
        return
    }
    $dir = Get-SmAgentGlobalDir $a
    $script:Ui.AgentDirText.Text = $(if ($dir) { $dir } else { '（未配置全局目录）' })
    $rows = Get-TargetRows $dir 'agent' ([string]$a['id'])
    $script:Ui.AgentGrid.ItemsSource = @($rows)
    $script:Ui.AgentEmpty.Visibility = $(if ($rows.Count -eq 0) { 'Visible' } else { 'Collapsed' })
}

function Update-ProjectList {
    $script:UpdatingProjectList = $true
    try {
        $panel = $script:Ui.ProjectItems
        $panel.Children.Clear()
        $projects = @($script:State['projects'])
        $desired = $script:ProjectSelection
        if ($desired -and -not (Find-SmProject $script:State $desired)) { $desired = $null }
        if (-not $desired -and $projects.Count -gt 0) { $desired = [string]$projects[0]['id'] }
        $script:ProjectSelection = $desired
        foreach ($p in $projects) {
            $rb = New-Object System.Windows.Controls.RadioButton
            $rb.GroupName = 'ProjList'
            $rb.Style = $script:Window.Resources['Button.Nav']
            $rb.Tag = [string]$p['id']
            $rb.ToolTip = [string]$p['root']
            $tb = New-Object System.Windows.Controls.TextBlock
            $tb.Text = [string]$p['name']
            $tb.FontSize = 12.5
            $tb.TextTrimming = [System.Windows.TextTrimming]::CharacterEllipsis
            $rb.Content = $tb
            $rb.Add_Checked({ param($s, $e) if (-not $script:UpdatingProjectList) { $script:ProjectSelection = [string]$s.Tag; Update-Project } })
            if ([string]$p['id'] -eq $desired) { $rb.IsChecked = $true }
            [void]$panel.Children.Add($rb)
        }
    } finally { $script:UpdatingProjectList = $false }
    Update-Project
}
function Update-Project {
    $p = Find-SmProject $script:State $script:ProjectSelection
    if ($null -eq $p) {
        $script:Ui.ProjTitle.Text = '项目配置'
        $script:Ui.ProjDirText.Text = ''
        $script:Ui.ProjectGrid.ItemsSource = @()
        $script:Ui.ProjEmpty.Text = '尚未注册项目。点击左侧「添加项目」注册项目路径，为其单独配置项目级 Skill。'
        $script:Ui.ProjEmpty.Visibility = 'Visible'
        return
    }
    $a = Find-SmAgent $script:State $p['agentId']
    $dir = Resolve-SmProjectDir $p $a
    $script:Ui.ProjTitle.Text = [string]$p['name']
    $script:Ui.ProjDirText.Text = $(if ($dir) { $dir } else { '（该 Agent 未配置项目子目录，不支持项目级配置）' })
    $rows = Get-TargetRows $dir 'project' ([string]$p['id'])
    $script:Ui.ProjectGrid.ItemsSource = @($rows)
    if ($rows.Count -eq 0) {
        $script:Ui.ProjEmpty.Text = '该项目 Skill 目录为空或不存在。点击「从库添加」部署 Skill。'
        $script:Ui.ProjEmpty.Visibility = 'Visible'
    } else { $script:Ui.ProjEmpty.Visibility = 'Collapsed' }
}

function Update-Settings {
    $script:Ui.SettingsLibDir.Text = [string]$script:State['settings']['libraryDir']
    $script:Ui.SettingsStateDir.Text = $script:StateDir
    $rows = @()
    foreach ($a in @($script:State['agents'])) {
        $rows += [pscustomobject]@{
            Id = [string]$a['id']; Name = [string]$a['name']; GlobalDir = [string]$a['globalDir']
            ProjectSubdir = [string]$a['projectSubdir']
            Kind = $(if ($a['builtin']) { '内置' } else { '自定义' })
            EnabledText = $(if ($a['enabled']) { '是' } else { '否' })
        }
    }
    $script:Ui.SettingsAgentGrid.ItemsSource = @($rows)
}

# ------------------------------ 对话框 ------------------------------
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
    $win.FontFamily = $script:Window.FontFamily
    $win.FontSize = 12
    $win.Background = Get-Brush 'Brush.Canvas'
    foreach ($k in @($script:Window.Resources.Keys)) {
        try { $win.Resources[$k] = $script:Window.Resources[$k] } catch { }
    }
    $border = New-Object System.Windows.Controls.Border
    $border.Background = Get-Brush 'Brush.Surface'
    $border.BorderBrush = Get-Brush 'Brush.Border'
    $border.BorderThickness = New-Object System.Windows.Thickness(1)
    $border.CornerRadius = New-Object System.Windows.CornerRadius(6)
    $border.Child = $panel
    $win.Content = $border
    return @{ Window = $win; Root = $root; Panel = $panel }
}

# Skill / 目标多选选择器。Items：@(@{ Key; Name; Description })。返回选中 Key 数组，取消返回 $null。
function Show-SkillPicker([string]$Heading, $Items) {
    $d = New-PanelWindow 'SkillPickerPanel' $Heading
    $root = $d.Root; $win = $d.Window
    $root.FindName('PickerHeading').Text = $Heading
    $search = $root.FindName('PickerSearch')
    $itemsPanel = $root.FindName('PickerItems')
    $countText = $root.FindName('PickerCount')
    $entries = @()
    foreach ($it in $Items) {
        $cb = New-Object System.Windows.Controls.CheckBox
        $cb.Style = $script:Window.Resources['CheckBox.Base']
        $cb.Tag = [string]$it['Key']
        $cb.Margin = New-Object System.Windows.Thickness(0, 3, 0, 3)
        $sp = New-Object System.Windows.Controls.StackPanel
        $t1 = New-Object System.Windows.Controls.TextBlock
        $t1.Text = [string]$it['Name']
        $t2 = New-Object System.Windows.Controls.TextBlock
        $t2.Style = $script:Window.Resources['Text.Caption']
        $t2.Text = [string]$it['Description']
        $t2.TextTrimming = [System.Windows.TextTrimming]::CharacterEllipsis
        $t2.MaxWidth = 420
        [void]$sp.Children.Add($t1)
        [void]$sp.Children.Add($t2)
        $cb.Content = $sp
        $cb.ToolTip = [string]$it['Description']
        $entries += @{ Check = $cb; Name = [string]$it['Name']; Description = [string]$it['Description'] }
        [void]$itemsPanel.Children.Add($cb)
    }
    $updateCount = {
        $n = 0
        foreach ($en in $entries) { if ($en.Check.IsChecked) { $n++ } }
        $countText.Text = "已选 $n / $($entries.Count)"
    }.GetNewClosure()
    foreach ($en in $entries) {
        $en.Check.Add_Checked($updateCount)
        $en.Check.Add_Unchecked($updateCount)
    }
    & $updateCount
    $search.Add_TextChanged({
        $kw = $search.Text.Trim()
        foreach ($en in $entries) {
            $vis = (-not $kw) -or ($en.Name -like "*$kw*") -or ($en.Description -like "*$kw*")
            $en.Check.Visibility = $(if ($vis) { 'Visible' } else { 'Collapsed' })
        }
    }.GetNewClosure())
    $root.FindName('PickerAll').Add_Click({ foreach ($en in $entries) { $en.Check.IsChecked = $true } }.GetNewClosure())
    $root.FindName('PickerNone').Add_Click({ foreach ($en in $entries) { $en.Check.IsChecked = $false } }.GetNewClosure())
    $root.FindName('PickerOk').Add_Click({
        $keys = @()
        foreach ($en in $entries) { if ($en.Check.IsChecked) { $keys += [string]$en.Check.Tag } }
        $win.Tag = $keys
        $win.Close()
    }.GetNewClosure())
    $root.FindName('PickerCancel').Add_Click({ $win.Close() }.GetNewClosure())
    [void]$win.ShowDialog()
    return $win.Tag
}

function Show-AgentPick {
    $d = New-PanelWindow 'AgentPickPanel' '选择 Agent'
    $root = $d.Root; $win = $d.Window
    $combo = $root.FindName('AgentPickCombo')
    foreach ($a in @($script:State['agents'] | Where-Object { $_['enabled'] })) {
        $item = New-Object System.Windows.Controls.ComboBoxItem
        $item.Content = [string]$a['name']; $item.Tag = [string]$a['id']
        [void]$combo.Items.Add($item)
    }
    if ($combo.Items.Count -gt 0) { $combo.SelectedIndex = 0 }
    $root.FindName('AgentPickOk').Add_Click({
        if ($combo.SelectedItem) { $win.Tag = [string]$combo.SelectedItem.Tag }
        $win.Close()
    }.GetNewClosure())
    $root.FindName('AgentPickCancel').Add_Click({ $win.Close() }.GetNewClosure())
    [void]$win.ShowDialog()
    return $win.Tag
}

function Show-ProjectForm($Project) {
    $isNew = ($null -eq $Project)
    $d = New-PanelWindow 'ProjectFormPanel' $(if ($isNew) { '添加项目' } else { '编辑项目' })
    $root = $d.Root; $win = $d.Window
    $root.FindName('ProjectFormHeading').Text = $(if ($isNew) { '添加项目' } else { '编辑项目' })
    $nameInput = $root.FindName('ProjectNameInput')
    $rootInput = $root.FindName('ProjectRootInput')
    $agentCombo = $root.FindName('ProjectAgentCombo')
    $err = $root.FindName('ProjectFormError')
    $nameInput.Text = $(if ($isNew) { '' } else { [string]$Project['name'] })
    $rootInput.Text = $(if ($isNew) { '' } else { [string]$Project['root'] })
    foreach ($a in @($script:State['agents'])) {
        $item = New-Object System.Windows.Controls.ComboBoxItem
        $item.Content = [string]$a['name']; $item.Tag = [string]$a['id']
        [void]$agentCombo.Items.Add($item)
    }
    $wantAgent = $(if ($isNew) { 'trae-cn' } else { [string]$Project['agentId'] })
    foreach ($i in $agentCombo.Items) { if ([string]$i.Tag -eq $wantAgent) { $agentCombo.SelectedItem = $i; break } }
    if ($null -eq $agentCombo.SelectedItem -and $agentCombo.Items.Count -gt 0) { $agentCombo.SelectedIndex = 0 }
    $root.FindName('ProjectRootBrowse').Add_Click({
        $p = Select-Folder $rootInput.Text.Trim()
        if ($p) { $rootInput.Text = $p }
    }.GetNewClosure())
    $root.FindName('ProjectFormOk').Add_Click({
        $r = $rootInput.Text.Trim()
        if (-not $r) { $err.Text = '请填写项目根目录。'; $err.Visibility = 'Visible'; return }
        if (-not [System.IO.Directory]::Exists($r)) { $err.Text = '根目录不存在，请检查路径。'; $err.Visibility = 'Visible'; return }
        $n = $nameInput.Text.Trim()
        if (-not $n) { $n = Split-Path -Leaf $r }
        $win.Tag = @{ Name = $n; Root = $r; AgentId = [string]$agentCombo.SelectedItem.Tag }
        $win.Close()
    }.GetNewClosure())
    $root.FindName('ProjectFormCancel').Add_Click({ $win.Close() }.GetNewClosure())
    [void]$win.ShowDialog()
    return $win.Tag
}

function Show-AgentForm($Agent) {
    $isNew = ($null -eq $Agent)
    $d = New-PanelWindow 'AgentFormPanel' $(if ($isNew) { '添加自定义 Agent' } else { '编辑 Agent' })
    $root = $d.Root; $win = $d.Window
    $root.FindName('AgentFormHeading').Text = $(if ($isNew) { '添加自定义 Agent' } else { '编辑 Agent' })
    $nameInput = $root.FindName('AgentNameInput')
    $globalInput = $root.FindName('AgentGlobalInput')
    $subdirInput = $root.FindName('AgentSubdirInput')
    $enabledCheck = $root.FindName('AgentEnabledCheck')
    $err = $root.FindName('AgentFormError')
    $nameInput.Text = $(if ($isNew) { '' } else { [string]$Agent['name'] })
    $globalInput.Text = $(if ($isNew) { '' } else { [string]$Agent['globalDir'] })
    $subdirInput.Text = $(if ($isNew) { '' } else { [string]$Agent['projectSubdir'] })
    $enabledCheck.IsChecked = $(if ($isNew) { $true } else { [bool]$Agent['enabled'] })
    if (-not $isNew -and $Agent['builtin']) { $nameInput.IsReadOnly = $true }
    $root.FindName('AgentGlobalBrowse').Add_Click({
        $p = Select-Folder $globalInput.Text.Trim()
        if ($p) { $globalInput.Text = $p }
    }.GetNewClosure())
    $root.FindName('AgentFormOk').Add_Click({
        $n = $nameInput.Text.Trim()
        $g = $globalInput.Text.Trim()
        if (-not $n) { $err.Text = '请填写 Agent 名称。'; $err.Visibility = 'Visible'; return }
        if (-not $g) { $err.Text = '请填写全局 Skill 目录。'; $err.Visibility = 'Visible'; return }
        $win.Tag = @{ Name = $n; GlobalDir = $g; ProjectSubdir = $subdirInput.Text.Trim(); Enabled = [bool]$enabledCheck.IsChecked }
        $win.Close()
    }.GetNewClosure())
    $root.FindName('AgentFormCancel').Add_Click({ $win.Close() }.GetNewClosure())
    [void]$win.ShowDialog()
    return $win.Tag
}

function Show-Preview([string]$SkillDir) {
    $d = New-PanelWindow 'PreviewPanel' 'SKILL.md 预览'
    $root = $d.Root; $win = $d.Window
    $root.FindName('PreviewPath').Text = $SkillDir
    $md = Join-Path $SkillDir 'SKILL.md'
    $text = $(if ([System.IO.File]::Exists($md)) { [System.IO.File]::ReadAllText($md, [System.Text.Encoding]::UTF8) } else { '（缺少 SKILL.md）' })
    $root.FindName('PreviewText').Text = $text
    $root.FindName('PreviewClose').Add_Click({ $win.Close() }.GetNewClosure())
    [void]$win.ShowDialog()
}

# ------------------------------ 业务动作 ------------------------------
function Get-DeployTargetItems {
    $items = @()
    foreach ($a in @($script:State['agents'] | Where-Object { $_['enabled'] })) {
        $items += @{ Key = ('agent|' + [string]$a['id']); Name = ([string]$a['name'] + '（全局）'); Description = (Get-SmAgentGlobalDir $a) }
    }
    foreach ($p in @($script:State['projects'])) {
        $a = Find-SmAgent $script:State $p['agentId']
        $dir = Resolve-SmProjectDir $p $a
        $items += @{ Key = ('project|' + [string]$p['id']); Name = ([string]$p['name'] + '（项目）'); Description = $(if ($dir) { $dir } else { '（该 Agent 未配置项目子目录）' }) }
    }
    return ,$items
}

function Invoke-DeploySkills($Ids, $Targets) {
    $lib = Get-SmLibraryDir $script:State
    $ok = 0; $skip = 0; $fail = 0
    foreach ($id in $Ids) {
        foreach ($t in $Targets) {
            $r = Deploy-SmSkill $lib $id $t['Dir'] $script:State $t['Scope'] $t['TargetId']
            if (-not $r['Ok'] -and $r['Code'] -eq 'TARGET_CONFLICT') {
                if (Confirm-Sm ("目标已存在非本工具部署的 Skill：`r`n$($r['Path'])`r`n`r`n是否覆盖？")) {
                    $r = Deploy-SmSkill $lib $id $t['Dir'] $script:State $t['Scope'] $t['TargetId'] -Force
                } else { $skip++; continue }
            }
            if ($r['Ok']) { $ok++ }
            else { $fail++; Write-AppLog ("部署失败 $id → $($t['Label'])：$($r['Message'])") }
        }
    }
    Save-State
    Set-Status "部署完成：成功 $ok，跳过 $skip，失败 $fail"
    Update-Library
    Refresh-CurrentPage
}

function Invoke-CollectSkills($SrcDirs) {
    $lib = Get-SmLibraryDir $script:State
    $ok = 0; $conflicts = @()
    foreach ($src in $SrcDirs) {
        $r = Import-SmSkill $src $lib
        if ($r['Ok']) { $ok++ }
        elseif ($r['Code'] -eq 'CONFLICT') { $conflicts += (Split-Path -Leaf $src) }
        else { Write-AppLog ("收入库失败 $src：$($r['Message'])") }
    }
    if ($conflicts.Count -gt 0) { Show-SmMessage ('中央库中已存在同名 Skill，未覆盖：' + ($conflicts -join '、')) 'Warning' }
    Set-Status "收入库完成：新增 $ok，同名跳过 $($conflicts.Count)"
    Update-Library
}

function Remove-LibrarySkill([string]$Id) {
    foreach ($d in @(Get-SmSkillDeployments $script:State $Id)) {
        Remove-SmDeployment $script:State $Id $d['scope'] $d['targetId']
    }
    $dir = Join-Path (Get-SmLibraryDir $script:State) $Id
    if ([System.IO.Directory]::Exists($dir)) { Remove-Item -LiteralPath $dir -Recurse -Force }
    Save-State
    Set-Status "已从中央库删除：$Id（已部署副本保留）"
    Update-Library
    Refresh-CurrentPage
}

function Get-SelectedRow($Grid) {
    $row = $Grid.SelectedItem
    if ($null -eq $row) { Set-Status '请先在列表中选择一行。' }
    return $row
}

# ------------------------------ 主窗口接线 ------------------------------
$script:UiNames = @(
    'TitleBar', 'TitleBarHint', 'WinMinimize', 'WinMaximize', 'WinClose',
    'NavLibrary', 'NavAgent', 'NavProject', 'NavSettings',
    'StripPanel', 'StripText', 'StripOk',
    'PageLibrary', 'LibDirText', 'LibImport', 'LibCollect', 'LibRefresh', 'LibPreview', 'LibDeploy', 'LibDelete', 'LibraryGrid', 'LibEmpty',
    'PageAgent', 'AgentCombo', 'AgentOpenDir', 'AgentRefresh', 'AgentDirText', 'AgentAdd', 'AgentRemove', 'AgentCollect', 'AgentGrid', 'AgentEmpty',
    'PageProject', 'ProjectItems', 'ProjAdd', 'ProjEdit', 'ProjDelete', 'ProjTitle', 'ProjDirText',
    'ProjAddSkill', 'ProjRemoveSkill', 'ProjOpenDir', 'ProjRefresh', 'ProjectGrid', 'ProjEmpty',
    'PageSettings', 'SettingsLibDir', 'SettingsLibBrowse', 'SettingsLibApply', 'SettingsStateDir',
    'SettingsAgentAdd', 'SettingsAgentEdit', 'SettingsAgentDelete', 'SettingsAgentGrid',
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

function Initialize-SmUi {
    $u = $script:Ui
    foreach ($pair in @(@('NavLibrary', 'Library'), @('NavAgent', 'Agent'), @('NavProject', 'Project'), @('NavSettings', 'Settings'))) {
        $u[$pair[0]].Add_Checked({ param($s, $e) if (-not $script:Navigating) { Show-SmPage ([string]$s.Tag) } })
    }
    $u.TitleBar.Add_MouseLeftButtonDown({
            param($s, $e)
            if ($e.ClickCount -eq 2) { Toggle-SmMaximize; $e.Handled = $true }
            elseif ($e.LeftButton -eq [System.Windows.Input.MouseButtonState]::Pressed) { try { $script:Window.DragMove() } catch { } }
        })
    $u.WinMinimize.Add_Click({ $script:Window.WindowState = [System.Windows.WindowState]::Minimized })
    $u.WinMaximize.Add_Click({ Toggle-SmMaximize })
    $u.WinClose.Add_Click({ $script:Window.Close() })
    $script:Window.Add_StateChanged({
            $script:Ui.WinMaximize.Content = $(if ($script:Window.WindowState -eq [System.Windows.WindowState]::Maximized) { [string][char]0xE923 } else { [string][char]0xE922 })
        })
    $u.StripOk.Add_Click({ $script:Ui.StripPanel.Visibility = 'Collapsed' })

    # 技能库页
    $u.LibImport.Add_Click({
        $p = Select-Folder ''
        if (-not $p) { return }
        $r = Import-SmSkill $p (Get-SmLibraryDir $script:State)
        if ($r['Ok']) { Set-Status ('已导入：' + $r['Id']); Update-Library }
        else { Show-SmMessage $r['Message'] 'Warning' }
    })
    $u.LibCollect.Add_Click({
        $agentId = Show-AgentPick
        if (-not $agentId) { return }
        $a = Find-SmAgent $script:State $agentId
        $dir = Get-SmAgentGlobalDir $a
        $skills = @(Get-SmTargetSkills $dir $script:State 'agent' $agentId (Get-SmLibraryDir $script:State))
        if ($skills.Count -eq 0) { Show-SmMessage '该 Agent 全局目录没有可收入的 Skill。' 'Information'; return }
        $items = @()
        foreach ($s in $skills) { $items += @{ Key = $s['id']; Name = $s['name']; Description = $s['description'] } }
        $keys = Show-SkillPicker ('从「' + [string]$a['name'] + '」收入库') $items
        if ($null -eq $keys -or @($keys).Count -eq 0) { return }
        $srcs = @()
        foreach ($k in $keys) { $srcs += (Join-Path $dir $k) }
        Invoke-CollectSkills $srcs
    })
    $u.LibRefresh.Add_Click({ Update-Library; Set-Status '已刷新。' })
    $u.LibPreview.Add_Click({
        $row = Get-SelectedRow $u.LibraryGrid
        if ($row) { Show-Preview $row.Dir }
    })
    $u.LibDeploy.Add_Click({
        $row = Get-SelectedRow $u.LibraryGrid
        if (-not $row) { return }
        $items = Get-DeployTargetItems
        if ($items.Count -eq 0) { Show-SmMessage '没有可用目标：请先在设置页启用 Agent 或添加项目。' 'Warning'; return }
        $keys = Show-SkillPicker ('部署「' + $row.Name + '」到…') $items
        if ($null -eq $keys -or @($keys).Count -eq 0) { return }
        $targets = @()
        foreach ($k in $keys) {
            $parts = $k.Split('|')
            if ($parts[0] -eq 'agent') {
                $a = Find-SmAgent $script:State $parts[1]
                if ($a) { $targets += @{ Dir = (Get-SmAgentGlobalDir $a); Scope = 'agent'; TargetId = [string]$a['id']; Label = [string]$a['name'] } }
            } else {
                $p = Find-SmProject $script:State $parts[1]
                if ($p) {
                    $a = Find-SmAgent $script:State $p['agentId']
                    $dir = Resolve-SmProjectDir $p $a
                    if ($dir) { $targets += @{ Dir = $dir; Scope = 'project'; TargetId = [string]$p['id']; Label = [string]$p['name'] } }
                    else { Show-SmMessage ('项目「' + [string]$p['name'] + '」的 Agent 未配置项目子目录，已跳过。') 'Warning' }
                }
            }
        }
        if ($targets.Count -gt 0) { Invoke-DeploySkills @($row.Id) $targets }
    })
    $u.LibDelete.Add_Click({
        $row = Get-SelectedRow $u.LibraryGrid
        if (-not $row) { return }
        if (Confirm-Sm ('从中央库删除「' + $row.Name + '」？' + "`r`n`r`n" + '已部署到各目标的副本不受影响。')) { Remove-LibrarySkill $row.Id }
    })

    # Agent 全局页
    $u.AgentCombo.Add_SelectionChanged({
            param($s, $e)
            if ($script:UpdatingAgentCombo) { return }
            if ($s.SelectedItem) { $script:AgentSelection = [string]$s.SelectedItem.Tag; Update-Agent }
        })
    $u.AgentOpenDir.Add_Click({
        $a = Find-SmAgent $script:State $script:AgentSelection
        if ($a) { Open-SmDir (Get-SmAgentGlobalDir $a) }
    })
    $u.AgentRefresh.Add_Click({ Update-Agent; Set-Status '已刷新。' })
    $u.AgentAdd.Add_Click({
        $a = Find-SmAgent $script:State $script:AgentSelection
        if (-not $a) { return }
        $libSkills = @(Get-SmLibrarySkills (Get-SmLibraryDir $script:State))
        if ($libSkills.Count -eq 0) { Show-SmMessage '中央库为空，请先在技能库页导入 Skill。' 'Information'; return }
        $items = @()
        foreach ($s in $libSkills) { $items += @{ Key = $s['id']; Name = $s['name']; Description = $s['description'] } }
        $keys = Show-SkillPicker ('从库添加到「' + [string]$a['name'] + '」') $items
        if ($null -eq $keys -or @($keys).Count -eq 0) { return }
        $targets = @(@{ Dir = (Get-SmAgentGlobalDir $a); Scope = 'agent'; TargetId = [string]$a['id']; Label = [string]$a['name'] })
        Invoke-DeploySkills $keys $targets
    })
    $u.AgentRemove.Add_Click({
        $row = Get-SelectedRow $u.AgentGrid
        if (-not $row) { return }
        $a = Find-SmAgent $script:State $script:AgentSelection
        if (Confirm-Sm ('从「' + [string]$a['name'] + '」全局目录移除「' + $row.Name + '」？' + "`r`n`r`n" + '该 Skill 目录将被删除，中央库不受影响。')) {
            [void](Remove-SmSkill (Get-SmAgentGlobalDir $a) $row.Id $script:State 'agent' ([string]$a['id']))
            Save-State
            Set-Status ('已移除：' + $row.Name)
            Update-Agent; Update-Library
        }
    })
    $u.AgentCollect.Add_Click({
        $row = Get-SelectedRow $u.AgentGrid
        if ($row) { Invoke-CollectSkills @($row.Dir) }
    })

    # 项目配置页
    $u.ProjAdd.Add_Click({
        $r = Show-ProjectForm $null
        if (-not $r) { return }
        $id = [guid]::NewGuid().ToString('N')
        $script:State['projects'] += ,@{ id = $id; name = $r['Name']; root = $r['Root']; agentId = $r['AgentId'] }
        $script:ProjectSelection = $id
        Save-State
        Set-Status ('已添加项目：' + $r['Name'])
        Update-ProjectList
    })
    $u.ProjEdit.Add_Click({
        $p = Find-SmProject $script:State $script:ProjectSelection
        if (-not $p) { Set-Status '请先在左侧选择一个项目。'; return }
        $r = Show-ProjectForm $p
        if (-not $r) { return }
        $p['name'] = $r['Name']; $p['root'] = $r['Root']; $p['agentId'] = $r['AgentId']
        Save-State
        Set-Status ('已更新项目：' + $r['Name'])
        Update-ProjectList
    })
    $u.ProjDelete.Add_Click({
        $p = Find-SmProject $script:State $script:ProjectSelection
        if (-not $p) { Set-Status '请先在左侧选择一个项目。'; return }
        if (-not (Confirm-Sm ('删除项目「' + [string]$p['name'] + '」？' + "`r`n`r`n" + '仅移除注册与部署记录，不会删除项目目录中的 Skill 文件。'))) { return }
        foreach ($d in @($script:State['deployments'])) {
            if ($d['scope'] -eq 'project' -and $d['targetId'] -eq $p['id']) { Remove-SmDeployment $script:State $d['skill'] 'project' $d['targetId'] }
        }
        $script:State['projects'] = @($script:State['projects'] | Where-Object { $_['id'] -ne $p['id'] })
        $script:ProjectSelection = $null
        Save-State
        Set-Status ('已删除项目：' + [string]$p['name'])
        Update-ProjectList; Update-Library
    })
    $u.ProjAddSkill.Add_Click({
        $p = Find-SmProject $script:State $script:ProjectSelection
        if (-not $p) { Set-Status '请先在左侧选择一个项目。'; return }
        $a = Find-SmAgent $script:State $p['agentId']
        $dir = Resolve-SmProjectDir $p $a
        if (-not $dir) { Show-SmMessage '该项目的 Agent 未配置项目子目录，无法部署项目级 Skill。' 'Warning'; return }
        $libSkills = @(Get-SmLibrarySkills (Get-SmLibraryDir $script:State))
        if ($libSkills.Count -eq 0) { Show-SmMessage '中央库为空，请先在技能库页导入 Skill。' 'Information'; return }
        $items = @()
        foreach ($s in $libSkills) { $items += @{ Key = $s['id']; Name = $s['name']; Description = $s['description'] } }
        $keys = Show-SkillPicker ('从库添加到「' + [string]$p['name'] + '」') $items
        if ($null -eq $keys -or @($keys).Count -eq 0) { return }
        $targets = @(@{ Dir = $dir; Scope = 'project'; TargetId = [string]$p['id']; Label = [string]$p['name'] })
        Invoke-DeploySkills $keys $targets
    })
    $u.ProjRemoveSkill.Add_Click({
        $row = Get-SelectedRow $u.ProjectGrid
        if (-not $row) { return }
        $p = Find-SmProject $script:State $script:ProjectSelection
        $a = Find-SmAgent $script:State $p['agentId']
        $dir = Resolve-SmProjectDir $p $a
        if (Confirm-Sm ('从项目「' + [string]$p['name'] + '」移除「' + $row.Name + '」？' + "`r`n`r`n" + '该 Skill 目录将被删除，中央库不受影响。')) {
            [void](Remove-SmSkill $dir $row.Id $script:State 'project' ([string]$p['id']))
            Save-State
            Set-Status ('已移除：' + $row.Name)
            Update-Project; Update-Library
        }
    })
    $u.ProjOpenDir.Add_Click({
        $p = Find-SmProject $script:State $script:ProjectSelection
        if (-not $p) { return }
        $a = Find-SmAgent $script:State $p['agentId']
        Open-SmDir (Resolve-SmProjectDir $p $a)
    })
    $u.ProjRefresh.Add_Click({ Update-Project; Set-Status '已刷新。' })

    # 设置页
    $u.SettingsLibBrowse.Add_Click({
        $p = Select-Folder $u.SettingsLibDir.Text.Trim()
        if ($p) { $u.SettingsLibDir.Text = $p }
    })
    $u.SettingsLibApply.Add_Click({
        $v = $u.SettingsLibDir.Text.Trim()
        $script:State['settings']['libraryDir'] = $(if ($v) { $v } else { $null })
        Save-State
        Set-Status '中央库目录已更新。'
        Update-Settings; Update-Library
    })
    $u.SettingsAgentAdd.Add_Click({
        $r = Show-AgentForm $null
        if (-not $r) { return }
        $id = 'custom-' + [guid]::NewGuid().ToString('N')
        $script:State['agents'] += ,@{ id = $id; name = $r['Name']; builtin = $false; globalDir = $r['GlobalDir']; projectSubdir = $r['ProjectSubdir']; enabled = $r['Enabled'] }
        Save-State
        Set-Status ('已添加 Agent：' + $r['Name'])
        Update-Settings; Update-AgentCombo
    })
    $u.SettingsAgentEdit.Add_Click({
        $row = Get-SelectedRow $u.SettingsAgentGrid
        if (-not $row) { return }
        $a = Find-SmAgent $script:State $row.Id
        if (-not $a) { return }
        $r = Show-AgentForm $a
        if (-not $r) { return }
        if (-not $a['builtin']) { $a['name'] = $r['Name'] }
        $a['globalDir'] = $r['GlobalDir']; $a['projectSubdir'] = $r['ProjectSubdir']; $a['enabled'] = $r['Enabled']
        Save-State
        Set-Status ('已更新 Agent：' + [string]$a['name'])
        Update-Settings; Update-AgentCombo
    })
    $u.SettingsAgentDelete.Add_Click({
        $row = Get-SelectedRow $u.SettingsAgentGrid
        if (-not $row) { return }
        $a = Find-SmAgent $script:State $row.Id
        if (-not $a) { return }
        if ($a['builtin']) { Show-SmMessage '内置 Agent 不能删除，可在「编辑」中修改路径或停用。' 'Warning'; return }
        $refs = @($script:State['projects'] | Where-Object { $_['agentId'] -eq $a['id'] })
        if ($refs.Count -gt 0) {
            Show-SmMessage ('有项目正在使用该 Agent：' + (($refs | ForEach-Object { $_['name'] }) -join '、') + '。请先删除或改绑这些项目。') 'Warning'
            return
        }
        if (-not (Confirm-Sm ('删除自定义 Agent「' + [string]$a['name'] + '」？' + "`r`n`r`n" + '仅移除注册与部署记录，不会删除目录中的文件。'))) { return }
        foreach ($d in @($script:State['deployments'])) {
            if ($d['scope'] -eq 'agent' -and $d['targetId'] -eq $a['id']) { Remove-SmDeployment $script:State $d['skill'] 'agent' $d['targetId'] }
        }
        $script:State['agents'] = @($script:State['agents'] | Where-Object { $_['id'] -ne $a['id'] })
        Save-State
        Set-Status ('已删除 Agent：' + [string]$a['name'])
        Update-Settings; Update-AgentCombo; Update-Library
    })
}
function Toggle-SmMaximize {
    try {
        if ($script:Window.WindowState -eq [System.Windows.WindowState]::Maximized) { $script:Window.WindowState = [System.Windows.WindowState]::Normal }
        else { $script:Window.WindowState = [System.Windows.WindowState]::Maximized }
    } catch { }
}

# ------------------------------ Smoke 与 Marker ------------------------------
function Write-Marker {
    if (-not $MarkerPath) { return }
    try {
        $errPath = Join-Path $script:StateDir 'error.log'
        $info = @{
            Pages = 4; Page = $script:CurrentPage
            Recovered = $script:Load.Recovered; LoadErrors = @($script:Load.Errors)
            Strip = $script:Ui.StripText.Text; SmokeError = [string]$script:SmokeError
            LibraryRows = $script:Ui.LibraryGrid.Items.Count
            AgentRows = $script:Ui.AgentGrid.Items.Count
            ProjectRows = $script:Ui.ProjectGrid.Items.Count
            AgentCount = @($script:State['agents']).Count
            ProjectCount = @($script:State['projects']).Count
            DeployCount = @($script:State['deployments']).Count
            Status = $script:Ui.StatusText.Text
            Form = "$([int]$script:Window.Width)x$([int]$script:Window.Height)"
            SmokeInfo = $script:SmokeInfo
            ErrorLog = $(if ([System.IO.File]::Exists($errPath)) { [System.IO.File]::ReadAllText($errPath) } else { '' })
        }
        [System.IO.File]::WriteAllText($MarkerPath, (ConvertTo-Json -InputObject $info -Depth 6), (New-Object System.Text.UTF8Encoding($false)))
    } catch { }
}

function Run-Smoke {
    $case = [string]$env:SM_SMOKE
    Write-Diag "Run-Smoke case=$case"
    $lib = Get-SmLibraryDir $script:State
    $fixtures = Join-Path $script:ToolRoot 'tests\fixtures'
    switch ($case) {
        'Library' { Show-SmPage 'Library' }
        'Agent' { Show-SmPage 'Agent' }
        'Project' { Show-SmPage 'Project' }
        'Settings' { Show-SmPage 'Settings' }
        'Recovery' { Show-SmPage 'Settings' }
        'Import' {
            $r = Import-SmSkill (Join-Path $fixtures 'hello-skill') $lib
            if (-not $r['Ok']) { throw ('导入失败：' + $r['Message']) }
            Show-SmPage 'Library'
            $script:SmokeInfo.ImportRows = $script:Ui.LibraryGrid.Items.Count
            $script:SmokeInfo.ImportFile = [System.IO.File]::Exists((Join-Path $lib 'hello-skill\SKILL.md'))
        }
        'Deploy' {
            $r = Import-SmSkill (Join-Path $fixtures 'hello-skill') $lib
            if (-not $r['Ok']) { throw ('导入失败：' + $r['Message']) }
            $a = Find-SmAgent $script:State 'smoke-agent'
            if (-not $a) { throw '种子状态缺少 smoke-agent' }
            $dir = Get-SmAgentGlobalDir $a
            $r = Deploy-SmSkill $lib 'hello-skill' $dir $script:State 'agent' 'smoke-agent'
            if (-not $r['Ok']) { throw ('部署失败：' + $r['Message']) }
            Save-State
            Update-Library
            $script:SmokeInfo.DeployLibCount = $script:Ui.LibraryGrid.Items[0].DeployCount
            $script:AgentSelection = 'smoke-agent'
            Show-SmPage 'Agent'
            $script:SmokeInfo.DeployFile = [System.IO.File]::Exists((Join-Path $dir 'hello-skill\SKILL.md'))
            $script:SmokeInfo.DeployCount = @($script:State['deployments']).Count
        }
        'ProjectCfg' {
            $r = Import-SmSkill (Join-Path $fixtures 'hello-skill') $lib
            if (-not $r['Ok']) { throw ('导入失败：' + $r['Message']) }
            $p = Find-SmProject $script:State 'smoke-project'
            if (-not $p) { throw '种子状态缺少 smoke-project' }
            $a = Find-SmAgent $script:State $p['agentId']
            $dir = Resolve-SmProjectDir $p $a
            $r = Deploy-SmSkill $lib 'hello-skill' $dir $script:State 'project' 'smoke-project'
            if (-not $r['Ok']) { throw ('项目部署失败：' + $r['Message']) }
            Save-State
            $script:ProjectSelection = 'smoke-project'
            Show-SmPage 'Project'
            $script:SmokeInfo.ProjectAdded = [System.IO.File]::Exists((Join-Path $dir 'hello-skill\SKILL.md'))
            $script:SmokeInfo.ProjectRowsAfterAdd = $script:Ui.ProjectGrid.Items.Count
            [void](Remove-SmSkill $dir 'hello-skill' $script:State 'project' 'smoke-project')
            Save-State
            Update-Project
            $script:SmokeInfo.ProjectRemoved = (-not [System.IO.Directory]::Exists((Join-Path $dir 'hello-skill')))
        }
        default { throw "未知 smoke 用例：$case" }
    }
    Write-Diag "Run-Smoke done case=$case"
}

# ------------------------------ 启动 ------------------------------
try {
    $script:ToolRoot = $PSScriptRoot
    if (-not $script:ToolRoot) { $script:ToolRoot = Split-Path -Parent $MyInvocation.MyCommand.Path }
    $script:WpfDir = Join-Path $script:ToolRoot 'wpf'
    foreach ($m in 'SkillStore', 'SkillCore') { . (Join-Path $script:ToolRoot ($m + '.ps1')) }
    $script:StateDir = Get-SmStateDir

    if ([System.Threading.Thread]::CurrentThread.GetApartmentState() -ne [System.Threading.ApartmentState]::STA) {
        Write-AppLog '初始化失败（sta）：需要 STA 线程，请使用 -STA 参数启动。'
        exit $script:InitExitCode
    }

    $script:InitPhase = 'assembly'
    Add-Type -AssemblyName PresentationFramework
    Add-Type -AssemblyName PresentationCore
    Add-Type -AssemblyName WindowsBase
    Add-Type -AssemblyName System.Xaml
    Add-Type -AssemblyName System.Windows.Forms

    $script:InitPhase = 'mutex'
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hb = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($script:StateDir.ToUpperInvariant()))
        $mutexName = 'Local\SkillManager_' + (([System.BitConverter]::ToString($hb)) -replace '-', '').Substring(0, 16)
    } finally { $sha.Dispose() }
    $created = $false
    $script:Mutex = New-Object System.Threading.Mutex($true, $mutexName, [ref]$created)
    if (-not $created) {
        $got = $false
        try { $got = $script:Mutex.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $got = $true }
        if (-not $got) {
            if (-not $env:SM_WPF_DIAG) { [void][System.Windows.MessageBox]::Show('Skill 管理工具已经在运行。', 'Skill 管理') }
            exit $script:DuplicateExitCode
        }
    }

    $script:InitPhase = 'state'
    $script:Load = Load-SmState $script:StateDir
    $script:State = $script:Load.State

    $script:InitPhase = 'xaml'
    $pc = New-Object System.Windows.Markup.ParserContext
    $pc.BaseUri = [Uri]::new(($script:WpfDir + '\'), [UriKind]::Absolute)
    $fs = [System.IO.File]::OpenRead((Join-Path $script:WpfDir 'MainWindow.xaml'))
    try { $script:Window = [System.Windows.Markup.XamlReader]::Load($fs, $pc) } finally { $fs.Dispose() }

    $script:InitPhase = 'ui'
    Get-UiElements
    Apply-SmTheme
    $script:Ui.TitleBarHint.Text = '独立工具 · 数据保存在工具目录'

    $script:InitPhase = 'controls'
    Initialize-SmUi
    $script:AgentSelection = 'trae-cn'
    if ($env:SM_SMOKE -and (Find-SmAgent $script:State 'smoke-agent')) { $script:AgentSelection = 'smoke-agent' }
    $projects = @($script:State['projects'])
    if ($projects.Count -gt 0) { $script:ProjectSelection = [string]$projects[0]['id'] }
    Show-SmPage 'Library'
    if ($script:Load.Recovered) {
        $script:Ui.StripText.Text = '状态文件主文件无法读取，已从上一份备份恢复。'; $script:Ui.StripPanel.Visibility = 'Visible'
    } elseif (@($script:Load.Errors).Count -gt 0) {
        $script:Ui.StripText.Text = '状态文件无法读取且没有可用备份，已新建空状态。'; $script:Ui.StripPanel.Visibility = 'Visible'
    }
    Write-Diag 'init: done'
} catch {
    $msg = $_.Exception.Message
    try { Write-AppLog ("初始化失败（$($script:InitPhase)）：" + $_.Exception.ToString() + "`r`n" + $_.InvocationInfo.PositionMessage) } catch { }
    if (-not $env:SM_WPF_DIAG) {
        try { [void][System.Windows.MessageBox]::Show("Skill 管理工具初始化失败：`r`n$msg", 'Skill 管理', 'OK', 'Error') } catch { }
    }
    exit $script:InitExitCode
}

try {
    $script:Window.Dispatcher.Add_UnhandledException({
            param($s, $e)
            $msg = $e.Exception.Message
            if ($e.Exception.InnerException) { $msg = $e.Exception.InnerException.Message }
            Write-AppLog ('界面操作出错：' + $e.Exception.ToString())
            if (-not $env:SM_SMOKE) {
                try { [void][System.Windows.MessageBox]::Show("这一步操作没有成功，工具会继续运行。`r`n`r`n$msg", 'Skill 管理', 'OK', 'Warning') } catch { }
            }
            $e.Handled = $true
        })

    $script:Window.Add_Closed({
            if ($script:Closed) { return }
            $script:Closed = $true
            Write-Diag 'Closed'
            try { if ($script:CloseTimer) { $script:CloseTimer.Stop() } } catch { }
            try { Write-Marker } catch { }
            try { $script:Mutex.ReleaseMutex() } catch { }; try { $script:Mutex.Dispose() } catch { }
        })

    $script:Window.Add_ContentRendered({
            if ($script:ContentRendered) { return }
            $script:ContentRendered = $true
            Write-Diag 'ContentRendered'
            if ($env:SM_SMOKE) {
                try { Run-Smoke } catch { $script:SmokeError = $_.Exception.Message; Write-AppLog ('Smoke 失败：' + $_.Exception.ToString()) }
            }
            if ($AutoCloseSeconds -gt 0) {
                $script:CloseTimer = New-Object System.Windows.Threading.DispatcherTimer
                $script:CloseTimer.Interval = [TimeSpan]::FromSeconds($AutoCloseSeconds)
                $script:CloseTimer.Add_Tick({ param($s, $e) $s.Stop(); Write-Diag 'AutoClose'; $script:Window.Close() })
                $script:CloseTimer.Start()
            }
        })

    [void]$script:Window.ShowDialog()
} catch {
    Write-AppLog ('运行失败：' + $_.Exception.ToString())
    try { [void][System.Windows.MessageBox]::Show("Skill 管理工具发生错误：`r`n$($_.Exception.Message)", 'Skill 管理', 'OK', 'Error') } catch { }
    try { if ($script:Mutex) { $script:Mutex.ReleaseMutex() } } catch { }
    try { if ($script:Mutex) { $script:Mutex.Dispose() } } catch { }
    exit 1
}
