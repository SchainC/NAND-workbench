# quick-jump-test.ps1：验证侧栏分组、Ctrl+, 设置快捷键及 Ctrl+K 快速跳转浮层（中文/英文/拼音首字母模糊搜索）。
param(
    [string]$Repo = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))
)
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.ApartmentState -ne 'STA') { throw '请使用 powershell.exe -STA 运行。' }

Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
$wpfDir = Join-Path $Repo 'app\wpf'
. (Join-Path $wpfDir 'WpfResources.ps1')
Initialize-WbAppResources $wpfDir

# 1. 从 WorkbenchWpf.ps1 提取快速跳转相关函数（不启动主窗口事件循环）
$mainPath = Join-Path $Repo 'app\WorkbenchWpf.ps1'
$tokens = $null; $errs = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($mainPath, [ref]$tokens, [ref]$errs)
if ($errs.Count -gt 0) { throw "WorkbenchWpf.ps1 语法错误：$($errs -join '; ')" }
$fnNames = @(
    'Get-QuickJumpCatalog', 'Test-QuickJumpSubsequence', 'Get-QuickJumpTokenScore',
    'Search-QuickJumpItems', 'Update-QuickJumpResults', 'Open-QuickJump',
    'Close-QuickJump', 'Invoke-QuickJumpSelection'
)
foreach ($fn in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in $fnNames }, $true)) {
    Invoke-Expression $fn.Extent.Text
}

$script:checks = 0
function Assert-Qj($cond, [string]$msg) {
    if (-not $cond) { throw "断言失败：$msg" }
    $script:checks++
}

# 2. 校验 MainWindow.xaml 侧栏分组与快捷键 ToolTip
$fs = [IO.File]::OpenRead((Join-Path $wpfDir 'MainWindow.xaml'))
try { $win = [Windows.Markup.XamlReader]::Load($fs) } finally { $fs.Dispose() }
$win.Width = 1020; $win.Height = 660; $win.Left = -12000; $win.Top = -12000
$win.ShowActivated = $false; $win.ShowInTaskbar = $false

$script:Window = $win
$script:Ui = @{}
foreach ($name in @(
    'SidebarSectionLabel', 'SidebarDailyGroup', 'SidebarToolsLabel', 'SidebarToolsGroup', 'SidebarFooterPanel',
    'NavOverview', 'NavTodo', 'NavLinks', 'NavUsage', 'NavNand', 'NavBake', 'NavUsedBlocks', 'NavSchedule', 'NavDppm', 'NavSettings',
    'QuickJumpOverlay', 'QuickJumpCard', 'QuickJumpInput', 'QuickJumpPlaceholder', 'QuickJumpList', 'QuickJumpEmpty'
)) {
    $script:Ui[$name] = $win.FindName($name)
    Assert-Qj ($null -ne $script:Ui[$name]) "存在控件 $name"
}

Assert-Qj ($script:Ui.SidebarSectionLabel.Text -eq '日常工作区') '首组标题为日常工作区'
Assert-Qj ($script:Ui.SidebarToolsLabel.Text -eq '工程工具') '次组标题为工程工具'

$dailyTags = @($script:Ui.SidebarDailyGroup.Children | ForEach-Object { [string]$_.Tag })
$toolsTags = @($script:Ui.SidebarToolsGroup.Children | ForEach-Object { [string]$_.Tag })
Assert-Qj (($dailyTags -join ',') -eq 'Overview,Todo,Links,Usage') "日常工作区顺序：$($dailyTags -join ',')"
Assert-Qj (($toolsTags -join ',') -eq 'Nand,Bake,UsedBlocks,Schedule,Dppm') "工程工具顺序：$($toolsTags -join ',')"
Assert-Qj ($script:Ui.NavSettings.Parent -eq $script:Ui.SidebarFooterPanel) '设置位于侧栏底部'

$expectedTips = @(
    @('NavOverview', '总览 (Ctrl+1)'),
    @('NavTodo', '待办 (Ctrl+2)'),
    @('NavLinks', '常用网址 (Ctrl+3)'),
    @('NavUsage', 'AI 用量 (Ctrl+4)'),
    @('NavNand', 'NAND 计时 (Ctrl+5)'),
    @('NavBake', 'Bake 取样 (Ctrl+6)'),
    @('NavUsedBlocks', 'Block 清单 (Ctrl+7)'),
    @('NavSchedule', '项目排期 (Ctrl+8)'),
    @('NavDppm', 'DPPM 计算 (Ctrl+9)'),
    @('NavSettings', '设置 (Ctrl+,)')
)
foreach ($pair in $expectedTips) {
    $actual = [string]$script:Ui[$pair[0]].ToolTip
    Assert-Qj ($actual -eq $pair[1]) "$($pair[0]) ToolTip 应为 $($pair[1])，实际 $actual"
}

# 3. 校验 PreviewKeyDown 映射代码与分组顺序一致
$mainSrc = [IO.File]::ReadAllText($mainPath, [Text.Encoding]::UTF8)
Assert-Qj ($mainSrc.Contains("`$actualKey -eq [System.Windows.Input.Key]::OemComma") -and $mainSrc.Contains("Show-Page 'Settings'")) 'Ctrl+, 映射到 Settings'
Assert-Qj ($mainSrc.Contains("`$actualKey -eq [System.Windows.Input.Key]::K")) 'Ctrl+K 绑定快速跳转'
Assert-Qj ($mainSrc.Contains("`$pages = @('Overview', 'Todo', 'Links', 'Usage', 'Nand', 'Bake', 'UsedBlocks', 'Schedule', 'Dppm')")) 'Ctrl+1..9 严格按分组顺序映射'

# 4. 校验中文 / 英文 / 拼音首字母 / 隔字 / 分组模糊搜索
$all = @(Search-QuickJumpItems '')
Assert-Qj ($all.Count -eq 10 -and $all[0].Page -eq 'Overview' -and $all[9].Page -eq 'Settings') '空查询返回全部 10 页'

$cases = @(
    @('排期', 'Schedule'),
    @('项期', 'Schedule'),
    @('pq', 'Schedule'),
    @('xmpq', 'Schedule'),
    @('gantt', 'Schedule'),
    @('甘特图', 'Schedule'),
    @('设置', 'Settings'),
    @('sz', 'Settings'),
    @('cfg', 'Settings'),
    @('常用网址', 'Links'),
    @('常址', 'Links'),
    @('cywz', 'Links'),
    @('url', 'Links'),
    @('待办', 'Todo'),
    @('db', 'Todo'),
    @('todo', 'Todo'),
    @('AI 用量', 'Usage'),
    @('aiyl', 'Usage'),
    @('trae', 'Usage'),
    @('总览', 'Overview'),
    @('zl', 'Overview'),
    @('nand', 'Nand'),
    @('ndjs', 'Nand'),
    @('烘烤', 'Bake'),
    @('qy', 'Bake'),
    @('blk', 'UsedBlocks'),
    @('bqd', 'UsedBlocks'),
    @('dppm', 'Dppm'),
    @('dpjs', 'Dppm'),
    @('工程 排期', 'Schedule')
)
foreach ($c in $cases) {
    $hits = @(Search-QuickJumpItems $c[0])
    Assert-Qj ($hits.Count -gt 0 -and $hits[0].Page -eq $c[1]) "搜索 '$($c[0])' 首项应为 $($c[1])，实际 $(if($hits.Count -gt 0){$hits[0].Page}else{'<空>'})"
}

$dailyHits = @(Search-QuickJumpItems '日常')
Assert-Qj ($dailyHits.Count -eq 4 -and (($dailyHits | ForEach-Object { $_.Page }) -join ',') -eq 'Overview,Todo,Links,Usage') '搜索 日常 命中日常工作区 4 项'
$toolsHits = @(Search-QuickJumpItems '工程')
Assert-Qj ($toolsHits.Count -eq 5 -and (($toolsHits | ForEach-Object { $_.Page }) -join ',') -eq 'Nand,Bake,UsedBlocks,Schedule,Dppm') '搜索 工程 命中工程工具 5 项'
$noneHits = @(Search-QuickJumpItems 'zzzzzz')
Assert-Qj ($noneHits.Count -eq 0) '无匹配查询返回空'

# 5. 校验真实 WPF 浮层打开、筛选、跳转、关闭
$script:JumpedPage = $null
function Show-Page([string]$Name) { $script:JumpedPage = $Name }
$script:Ui.QuickJumpInput.Add_TextChanged({ Update-QuickJumpResults ([string]$script:Ui.QuickJumpInput.Text) })

try {
    $win.Show()
    $win.UpdateLayout()
    Assert-Qj ($script:Ui.QuickJumpOverlay.Visibility -eq 'Collapsed') '初始浮层隐藏'
    Open-QuickJump
    $win.UpdateLayout()
    Assert-Qj ($script:Ui.QuickJumpOverlay.Visibility -eq 'Visible' -and $script:Ui.QuickJumpList.Items.Count -eq 10) '打开浮层展示 10 项'
    $script:Ui.QuickJumpInput.Text = 'pq'
    $win.UpdateLayout()
    Assert-Qj ($script:Ui.QuickJumpPlaceholder.Visibility -eq 'Collapsed' -and $script:Ui.QuickJumpList.SelectedItem.Page -eq 'Schedule') '输入 pq 选中项目排期'
    $script:Ui.QuickJumpInput.Text = 'zzzzzz'
    $win.UpdateLayout()
    Assert-Qj ($script:Ui.QuickJumpEmpty.Visibility -eq 'Visible' -and $script:Ui.QuickJumpList.Items.Count -eq 0) '无匹配显示空提示'
    $script:Ui.QuickJumpInput.Text = 'sz'
    $win.UpdateLayout()
    Invoke-QuickJumpSelection
    Assert-Qj ($script:JumpedPage -eq 'Settings' -and $script:Ui.QuickJumpOverlay.Visibility -eq 'Collapsed') '确认跳转并关闭浮层'
    Open-QuickJump
    Close-QuickJump -RestoreFocus $false
    Assert-Qj ($script:Ui.QuickJumpOverlay.Visibility -eq 'Collapsed') 'Esc/关闭可隐藏浮层'
    "QuickJump & NavGroup: $script:checks passed"
} finally {
    $win.Close()
}