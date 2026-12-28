param(
    [string]$Repo = '',
    [string]$TempRoot = (Join-Path $env:TEMP 'wb-wpf-uia')
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
[void][IO.Directory]::CreateDirectory($TempRoot)
$run = Join-Path $TempRoot ('run-' + [datetime]::Now.ToString('yyyyMMdd-HHmmss'))
[void][IO.Directory]::CreateDirectory($run)
$state = Join-Path $run 'state'
$app = Join-Path $Repo 'app\WorkbenchWpf.ps1'
$seed = Join-Path $Repo 'tests\wpf\seed.ps1'
$diag = Join-Path $run 'diag.log'
$results = New-Object System.Collections.ArrayList
$script:appProc = $null

function Wait-Window([string]$Name, [int]$TimeoutMs = 15000) {
    $end = [datetime]::Now.AddMilliseconds($TimeoutMs)
    $process = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $script:appProc.Id)
    do {
        $cName = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $Name)
        $cType = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)
        $c = New-Object System.Windows.Automation.AndCondition($cName, $cType, $process)
        $w = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $c)
        if ($w) { return $w }
        Start-Sleep -Milliseconds 150
    } while ([datetime]::Now -lt $end)
    return $null
}
function Wait-ById($Root, [string]$Id, [int]$TimeoutMs = 10000) {
    $end = [datetime]::Now.AddMilliseconds($TimeoutMs)
    do {
        $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
        $e = $Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $c)
        if ($e) { return $e }
        Start-Sleep -Milliseconds 120
    } while ([datetime]::Now -lt $end)
    return $null
}
function Invoke-ById($Root, [string]$Id) {
    $e = Wait-ById $Root $Id
    if (-not $e) { throw "找不到控件：$Id" }
    $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Select-ById($Root, [string]$Id) {
    $e = Wait-ById $Root $Id
    if (-not $e) { throw "找不到控件：$Id" }
    $e.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
}
function Set-Text($Root, [string]$Id, [string]$Text) {
    $e = Wait-ById $Root $Id
    if (-not $e) { throw "找不到控件：$Id" }
    $e.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($Text)
}
function Get-Text($Root, [string]$Id) {
    $e = Wait-ById $Root $Id
    if (-not $e) { return $null }
    $e.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
}
function Read-State { [IO.File]::ReadAllText((Join-Path $state 'state.json'), [Text.Encoding]::UTF8) | ConvertFrom-Json }
function Wait-Enabled($Root, [string]$Id, [int]$TimeoutMs = 15000) {
    $end = [datetime]::Now.AddMilliseconds($TimeoutMs)
    do {
        $e = Wait-ById $Root $Id 1000
        if ($e -and $e.Current.IsEnabled) { return $e }
        Start-Sleep -Milliseconds 150
    } while ([datetime]::Now -lt $end)
    return $null
}
function Wait-TextNot($Root, [string]$Id, [string]$NotText, [int]$TimeoutMs = 20000) {
    $end = [datetime]::Now.AddMilliseconds($TimeoutMs)
    do {
        $e = Wait-ById $Root $Id 1000
        if ($e -and $e.Current.Name -ne $NotText) { return $e }
        Start-Sleep -Milliseconds 150
    } while ([datetime]::Now -lt $end)
    return $null
}
function Wait-NandDiagnostic($Root, [bool]$Expanded) {
    $label = if ($Expanded) { '收起诊断' } else { '展开诊断' }
    $deadline = [datetime]::Now.AddSeconds(3)
    do {
        $toggle = Wait-ById $Root 'NandDiagToggle' 200
        $detail = Wait-ById $Root 'NandDetail' 200
        $visible = $detail -and -not $detail.Current.IsOffscreen
        if ($toggle -and $toggle.Current.Name -eq $label -and $visible -eq $Expanded) { return $true }
        Start-Sleep -Milliseconds 120
    } while ([datetime]::Now -lt $deadline)
    return $false
}
function Select-DataRow($Root, [string]$GridId, [string]$Text, [int]$TimeoutMs = 10000) {
    $end = [datetime]::Now.AddMilliseconds($TimeoutMs)
    do {
        $grid = Wait-ById $Root $GridId 1000
        if ($grid) {
            $items = $grid.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
            foreach ($item in @($items)) {
                if ($item.Current.ControlType -eq [System.Windows.Automation.ControlType]::DataItem -and $item.Current.Name -like ('*' + $Text + '*')) {
                    $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
                    return $item
                }
            }
        }
        Start-Sleep -Milliseconds 150
    } while ([datetime]::Now -lt $end)
    return $null
}
function Add-Result([string]$Name, [bool]$Pass, [string]$Detail = '') {
    [void]$results.Add([pscustomobject]@{ Test = $Name; Pass = $Pass; Detail = $Detail })
}
function Start-App([string[]]$ExtraArgs = @()) {
    $env:PERSONAL_WORKBENCH_STATE_DIR = $state
    $env:WB_WPF_DIAG = $diag
    $args = @('-NoProfile', '-STA', '-File', $app) + $ExtraArgs
    $script:appProc = Start-Process -FilePath 'powershell.exe' -ArgumentList $args -PassThru
    $win = Wait-Window '个人工作台'
    if (-not $win) { throw '主窗口没有在 15 秒内出现。' }
    Start-Sleep -Milliseconds 600
    return $win
}
function Stop-App($Win) {
    try { $Win.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch { }
    Start-Sleep -Milliseconds 900
    if ($script:appProc -and -not $script:appProc.HasExited) { Stop-Process -Id $script:appProc.Id -Force -ErrorAction SilentlyContinue }
}

try {
    Remove-Item Env:WB_SMOKE -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force $state -ErrorAction SilentlyContinue
    & powershell.exe -NoProfile -File $seed -StateDir $state | Out-Null
    $before = Read-State
    $win = Start-App

    # 1. 总览新建待办 + 对话框校验
    Invoke-ById $win 'OvNew'
    $dlg = Wait-Window '新建待办'
    Add-Result '新建待办对话框出现' ($null -ne $dlg)
    if ($dlg) {
        Invoke-ById $dlg 'TaskOk'
        Start-Sleep -Milliseconds 300
        $err = Wait-ById $dlg 'TaskError'
        $errText = $(if ($err) { $err.Current.Name } else { '' })
        Add-Result '标题为空时阻止提交' ($dlg.Current.Name -eq '新建待办' -and $errText -match '填写标题')
        Set-Text $dlg 'TaskTitleInput' 'UIA-新建待办-验证'
        Invoke-ById $dlg 'TaskOk'
        Start-Sleep -Milliseconds 900
    }
    $after = Read-State
    $created = @($after.tasks | Where-Object { $_.title -eq 'UIA-新建待办-验证' })
    Add-Result '新建待办保存到状态' ($created.Count -eq 1) ("任务数 $($before.tasks.Count) → $($after.tasks.Count)")

    # 2. 待办页筛选与搜索
    Select-ById $win 'NavTodo'
    Start-Sleep -Milliseconds 400
    Set-Text $win 'TodoSearch' 'UIA-新建待办'
    Start-Sleep -Milliseconds 400
    $grid = Wait-ById $win 'TodoGrid'
    $items = $grid.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
    Add-Result '待办搜索命中一条' (@($items | Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::DataItem }).Count -eq 1) ("DataItem 数 $($items.Count)")
    Set-Text $win 'TodoSearch' ''
    Start-Sleep -Milliseconds 300

    # 3. Bake 取样保存
    Select-ById $win 'NavBake'
    Start-Sleep -Milliseconds 400
    Set-Text $win 'BakeSample' 'UIA-Bake-自动化样品'
    Start-Sleep -Milliseconds 500
    Invoke-ById $win 'BakeSave'
    Start-Sleep -Milliseconds 900
    $after = Read-State
    $bake = @($after.tasks | Where-Object { $_.title -eq '取样：UIA-Bake-自动化样品' })
    Add-Result 'Bake 提醒保存到状态' ($bake.Count -eq 1 -and $bake[0].kind -eq 'Bake') ("找到 $($bake.Count) 条")

    # 3b. Bake 两种模式切换
    Select-ById $win 'BakeTabFixed'
    Start-Sleep -Milliseconds 400
    $fixedControl = Wait-ById $win 'BakeFixedTemp'
    $stageControl = Wait-ById $win 'BakeStageTemp'
    Add-Result 'Bake 固定模式切换' ($fixedControl -and -not $fixedControl.Current.IsOffscreen -and $stageControl.Current.IsOffscreen)
    Select-ById $win 'BakeTabStage'
    Start-Sleep -Milliseconds 300

    # 4. Bake 编辑回填
    Select-ById $win 'NavTodo'
    Start-Sleep -Milliseconds 300
    Set-Text $win 'TodoSearch' 'UIA-Bake-自动化样品'
    Start-Sleep -Milliseconds 400
    $rows = (Wait-ById $win 'TodoGrid').FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
    $dataRows = @($rows | Where-Object { $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::DataItem })
    if ($dataRows.Count -gt 0) {
        $dataRows[0].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 300
        Invoke-ById $win 'TodoEdit'
        Start-Sleep -Milliseconds 700
        $sample = Get-Text $win 'BakeSample'
        $heading = (Wait-ById $win 'BakeHeading').Current.Name
        Add-Result 'Bake 编辑回填' ($sample -eq 'UIA-Bake-自动化样品' -and $heading -match '编辑已存提醒') ("样品=$sample 标题=$heading")
    } else { Add-Result 'Bake 编辑回填' $false '没有找到 Bake 待办行' }

    # 4b. 编辑个人待办
    Select-ById $win 'NavTodo'
    Start-Sleep -Milliseconds 300
    Set-Text $win 'TodoSearch' 'WPF-个人待办-1'
    Start-Sleep -Milliseconds 400
    $row = Select-DataRow $win 'TodoGrid' 'WPF-个人待办-1'
    if ($row) {
        Start-Sleep -Milliseconds 250
        Invoke-ById $win 'TodoEdit'
        $dlg = Wait-Window '编辑待办'
        Add-Result '编辑待办对话框出现' ($null -ne $dlg)
        if ($dlg) {
            Set-Text $dlg 'TaskTitleInput' 'WPF-个人待办-1（已编辑）'
            Invoke-ById $dlg 'TaskOk'
            Start-Sleep -Milliseconds 700
            $s = Read-State
            $edited = @($s.tasks | Where-Object { $_.title -eq 'WPF-个人待办-1（已编辑）' })
            Add-Result '编辑待办保存' ($edited.Count -eq 1)
        }
    } else { Add-Result '编辑待办对话框出现' $false '没有选中个人待办行' }

    # 4c. 完成勾选持久化
    Select-ById $win 'NavOverview'
    Start-Sleep -Milliseconds 300
    $before = Read-State
    $targetTitle = 'WPF-个人待办-1（已编辑）'
    $target = @($before.tasks | Where-Object { $_.title -eq $targetTitle })[0]
    $row = Select-DataRow $win 'OverviewGrid' $targetTitle
    $check = $(if ($row) { $row.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::CheckBox))) } else { $null })
    if ($target -and $row -and $check -and $check.Current.IsEnabled -and $check.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'Off') {
        $win.SetFocus()
        $check.SetFocus()
        $focused = $check.Current.HasKeyboardFocus
        [System.Windows.Forms.SendKeys]::SendWait(' ')
        Start-Sleep -Milliseconds 700
        $after = Read-State
        $targetAfter = @($after.tasks | Where-Object { $_.id -eq $target.id })[0]
        $otherDoneStable = $true
        foreach ($t in @($before.tasks | Where-Object { $_.id -ne $target.id })) {
            $afterTask = @($after.tasks | Where-Object { $_.id -eq $t.id })[0]
            if ($null -eq $afterTask -or [bool]$afterTask.done -ne [bool]$t.done) { $otherDoneStable = $false; break }
        }
        Add-Result '总览指定待办勾选并持久化' ($targetAfter -and $targetAfter.done -and $otherDoneStable -and $focused) ("目标=$targetTitle；焦点=$focused；其他任务状态不变=$otherDoneStable")
    } else { Add-Result '总览指定待办勾选并持久化' $false '没有找到目标待办行及其未勾选复选框' }

    # 5. 主题切换与偏好持久化
    Select-ById $win 'NavOverview'
    Start-Sleep -Milliseconds 300
    Invoke-ById $win 'ThemeToggle'
    Start-Sleep -Milliseconds 600
    $prefPath = Join-Path $state 'wpf-theme.json'
    $pref = $(if (Test-Path $prefPath) { [IO.File]::ReadAllText($prefPath, [Text.Encoding]::UTF8) | ConvertFrom-Json } else { $null })
    $statusRight = (Wait-ById $win 'StatusRight').Current.Name
    Add-Result '主题切换写入偏好' ($pref -and $pref.theme -eq 'Dark' -and $statusRight -eq '深岩主题') ("偏好=$($pref.theme) 状态=$statusRight")

    Stop-App $win

    # 6. 重启后保留深色主题
    $win = Start-App
    $statusRight = (Wait-ById $win 'StatusRight').Current.Name
    Add-Result '重启读取主题偏好' ($statusRight -eq '深岩主题') $statusRight

    # 7. 键盘快捷键 Ctrl+2 切到 NAND
    try { $win.SetFocus(); Start-Sleep -Milliseconds 300; [System.Windows.Forms.SendKeys]::SendWait('^2'); Start-Sleep -Milliseconds 500 } catch { }
    $nandJson = Wait-ById $win 'NandJson'
    Add-Result 'Ctrl+2 切换到 NAND' ($nandJson -and -not $nandJson.Current.IsOffscreen) ''

    # 7b. DPPM 使用实际键盘和导航触发，只有首次进入才注入页面。
    Add-Result 'DPPM 未进入前不加载控件' (-not (Wait-ById $win 'DppmTarget' 300))
    $win.SetFocus()
    [System.Windows.Forms.SendKeys]::SendWait('^5')
    $target = Wait-ById $win 'DppmTarget'
    Add-Result 'Ctrl+5 切换到 DPPM' ($target -and -not $target.Current.IsOffscreen)
    if ($target) {
        Invoke-ById $win 'DppmExample'
        Set-Text $win 'DppmDefective' '48.5'
        Select-ById $win 'NavOverview'
        Select-ById $win 'NavDppm'
        Add-Result '侧栏重进 DPPM 保留草稿' ((Get-Text $win 'DppmDefective') -eq '48.5')
        Invoke-ById $win 'DppmSave'
        $saveDialog = Wait-Window '保存批次记录（新建文件）' 3000
        Add-Result '未绑定时弹出新建 Excel 保存对话框' ($null -ne $saveDialog)
        if ($saveDialog) {
            $dialogWindow = $saveDialog.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
            $dialogWindow.Close()
            $target = Wait-Enabled $win 'DppmTarget' 3000
        }
    }
    if ($target) { $target.SetFocus() } else { $win.SetFocus() }
    [System.Windows.Forms.SendKeys]::SendWait('^6')
    $usage = Wait-ById $win 'UsageRange'
    Add-Result 'Ctrl+6 切换到 AI 用量' ($usage -and -not $usage.Current.IsOffscreen)
    if ($usage) { $usage.SetFocus() }
    [System.Windows.Forms.SendKeys]::SendWait('^7')
    $linksSearch = Wait-ById $win 'LinksSearch'
    Add-Result 'Ctrl+7 切换到常用网址' ($linksSearch -and -not $linksSearch.Current.IsOffscreen)
    Invoke-ById $win 'LinksAdd'
    $dialog = Wait-Window '新增网址'
    Set-Text $dialog 'LinkNameInput' '分组验证'
    Set-Text $dialog 'LinkUrlInput' 'example.com'
    Set-Text $dialog 'LinkGroupInput' '工程测试'
    Invoke-ById $dialog 'LinkOk'
    $linksPath = Join-Path $state 'links.json'
    $deadline = [datetime]::Now.AddSeconds(5)
    while (-not [IO.File]::Exists($linksPath) -and [datetime]::Now -lt $deadline) { Start-Sleep -Milliseconds 100 }
    $links = [IO.File]::ReadAllText($linksPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    Add-Result '新增网址可直接输入新分组' ($links.items.Count -eq 1 -and $links.items[0].group -eq '工程测试')
    Invoke-ById $win 'LinksAdd'
    $dialog = Wait-Window '新增网址'
    (Wait-ById $dialog 'LinkGroupInput').SetFocus()
    Set-Text $dialog 'LinkGroupInput' '工测'
    [System.Windows.Forms.SendKeys]::SendWait('{DOWN}{ENTER}')
    Add-Result '隔字搜索可选中刚保存的分组' ((Get-Text $dialog 'LinkGroupInput') -eq '工程测试')
    Set-Text $dialog 'LinkNameInput' '尚未保存的网址草稿'
    Invoke-ById $dialog 'LinkRenameGroup'
    $renameDialog = Wait-Window '重命名分组'
    Add-Result '网址弹窗可改现有分组名' ((Get-Text $renameDialog 'LinkRenameInput') -eq '工程测试')
    Set-Text $renameDialog 'LinkRenameInput' '常用网址'
    Invoke-ById $renameDialog 'LinkRenameOk'
    $renameError = Wait-TextNot $renameDialog 'LinkRenameError' ''
    Add-Result '改名弹窗提示保留名称' ($renameError -and $renameError.Current.Name -match '默认分组名称')
    Set-Text $renameDialog 'LinkRenameInput' '  研发项目  '
    Invoke-ById $renameDialog 'LinkRenameOk'
    Start-Sleep -Milliseconds 300
    Add-Result '保存改名后回填新名称并保留网址草稿' ((Get-Text $dialog 'LinkGroupInput') -ceq '研发项目' -and
        (Get-Text $dialog 'LinkNameInput') -ceq '尚未保存的网址草稿')
    $links = [IO.File]::ReadAllText($linksPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    Add-Result '改名立即更新已保存的网址' ($links.items.Count -eq 1 -and $links.items[0].group -ceq '研发项目')
    Set-Text $dialog 'LinkGroupInput' '不应保存'
    Invoke-ById $dialog 'LinkCancel'
    $links = [IO.File]::ReadAllText($linksPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    Add-Result '取消新增不写入分组' ($links.items.Count -eq 1 -and $links.items[0].group -ceq '研发项目')
    $cardRenameName = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, '重命名分组：研发项目')
    $deadline = [datetime]::Now.AddSeconds(5)
    do {
        $cardRename = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cardRenameName)
        if ($cardRename -and $cardRename.Current.IsEnabled) { break }
        Start-Sleep -Milliseconds 100
    } while ([datetime]::Now -lt $deadline)
    if (-not $cardRename) { throw '分组卡片没有显示改名按钮或没有刷新名称' }
    $cardRename.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $renameDialog = Wait-Window '重命名分组'
    Set-Text $renameDialog 'LinkRenameInput' '取消改名'
    Invoke-ById $renameDialog 'LinkRenameCancel'
    $focusDeadline = [datetime]::Now.AddSeconds(3)
    while ([datetime]::Now -lt $focusDeadline) {
        try {
            if ($linksSearch -and $linksSearch.Current.IsEnabled -and -not $linksSearch.Current.IsOffscreen) {
                $linksSearch.SetFocus()
                break
            }
        } catch { }
        Start-Sleep -Milliseconds 60
    }
    $links = [IO.File]::ReadAllText($linksPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    Add-Result '分组卡片可打开改名弹窗，取消时不写入' ($links.items[0].group -ceq '研发项目')
    [System.Windows.Forms.SendKeys]::SendWait('^8')
    $settings = Wait-ById $win 'SettingsRootGrid'
    Add-Result 'Ctrl+8 切换到设置' ($settings -and -not $settings.Current.IsOffscreen)
    Stop-App $win

    # 8. NAND 单日志计算与一键转待办
    $s = Read-State
    $s.tasks = @($s.tasks | Where-Object { $_.kind -ne 'NandEta' })
    [IO.File]::WriteAllText((Join-Path $state 'state.json'), (ConvertTo-Json -InputObject $s -Depth 12), (New-Object Text.UTF8Encoding($false)))
    $fixtures = Join-Path $Repo 'tests\wpf\fixtures'
    $env:WB_SMOKE = 'Nand|' + (Join-Path $fixtures 'session100000.dat') + '|' + (Join-Path $fixtures 'QA PE Single.json')
    $win = Start-App
    $bind = Wait-Enabled $win 'NandBind' 30000
    $eta = Wait-TextNot $win 'NandEta' '—' 30000
    Add-Result 'NAND 后台计算得到 ETA' ($null -ne $eta -and $bind) ("ETA=" + $(if ($eta) { $eta.Current.Name } else { '' }))
    if ($bind) {
        Invoke-ById $win 'NandDiagToggle'
        $collapsed = Wait-NandDiagnostic $win $false
        Invoke-ById $win 'NandDiagToggle'
        $expanded = Wait-NandDiagnostic $win $true
        $errLogPath = Join-Path $state 'error.log'
        $errEmpty = (-not (Test-Path $errLogPath)) -or ([IO.File]::ReadAllText($errLogPath).Trim() -eq '')
        Add-Result 'NAND 诊断折叠与展开' ($collapsed -and $expanded -and $errEmpty) ("collapsed=$collapsed expanded=$expanded errEmpty=$errEmpty")
        $bind.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Milliseconds 1200
        $s2 = Read-State
        $nandTask = @($s2.tasks | Where-Object { $_.kind -eq 'NandEta' -and $_.title -like '*Die85*' })
        Add-Result 'NAND 一键转待办' ($nandTask.Count -eq 1 -and $nandTask[0].binding.die -eq '85') ("找到 $($nandTask.Count) 条")
    }
    Stop-App $win
    Remove-Item Env:WB_SMOKE -ErrorAction SilentlyContinue

    # 9. 续跑弹窗与 ETA 确认转待办
    $s = Read-State
    $s.tasks = @($s.tasks | Where-Object { $_.kind -ne 'NandEta' })
    [IO.File]::WriteAllText((Join-Path $state 'state.json'), (ConvertTo-Json -InputObject $s -Depth 12), (New-Object Text.UTF8Encoding($false)))
    $env:WB_SMOKE = 'Nand|' + (Join-Path $fixtures 'session100000.dat') + '|' + (Join-Path $fixtures 'QA PE Single.json')
    $win = Start-App
    [void](Wait-Enabled $win 'NandBindConfirm' 30000)
    Invoke-ById $win 'NandResume'
    $resume = Wait-Window '追加续跑段'
    Add-Result '续跑弹窗出现' ($null -ne $resume)
    if ($resume) { Invoke-ById $resume 'ResumeCancel'; Start-Sleep -Milliseconds 400 }
    $confirm = Wait-Enabled $win 'NandBindConfirm' 10000
    if ($confirm) {
        $confirm.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $etaDlg = Wait-Window '确认并转待办'
        Add-Result 'ETA 确认弹窗出现' ($null -ne $etaDlg)
        if ($etaDlg) {
            Set-Text $etaDlg 'EtaTitleInput' 'UIA-Die85-确认转待办'
            Invoke-ById $etaDlg 'EtaOk'
            Start-Sleep -Milliseconds 900
            $s2 = Read-State
            $t = @($s2.tasks | Where-Object { $_.title -eq 'UIA-Die85-确认转待办' })
            Add-Result 'ETA 确认后创建待办' ($t.Count -eq 1)
        }
    }

    # 10. 最大化后窗口与底部状态栏不越过桌面工作区（不被任务栏遮挡）
    Invoke-ById $win 'WinMaximize'
    Start-Sleep -Milliseconds 350
    $maxWinRect = $win.Current.BoundingRectangle
    $statusEl = Wait-ById $win 'StatusText'
    $statusRect = $(if ($statusEl) { $statusEl.Current.BoundingRectangle } else { [System.Windows.Rect]::Empty })
    $wa = [System.Windows.Forms.Screen]::FromPoint([System.Drawing.Point]::new([int]($maxWinRect.Left + 100), [int]($maxWinRect.Top + 100))).WorkingArea
    $withinWorkArea = ($maxWinRect.Left -ge ($wa.Left - 1)) -and ($maxWinRect.Top -ge ($wa.Top - 1)) -and ($maxWinRect.Right -le ($wa.Right + 1)) -and ($maxWinRect.Bottom -le ($wa.Bottom + 1)) -and (-not $statusRect.IsEmpty) -and ($statusRect.Bottom -le ($wa.Bottom + 1))
    Add-Result '最大化不遮挡桌面底栏' $withinWorkArea ("win=$maxWinRect status=$statusRect wa=$wa")
    Invoke-ById $win 'WinMaximize'
    Start-Sleep -Milliseconds 250

    Stop-App $win
    Remove-Item Env:WB_SMOKE -ErrorAction SilentlyContinue
} catch {
    Add-Result 'UI 自动化异常' $false $_.Exception.Message
} finally {
    if ($script:appProc -and -not $script:appProc.HasExited) { Stop-Process -Id $script:appProc.Id -Force -ErrorAction SilentlyContinue }
    $resultPath = Join-Path $run 'ui-results.json'
    [IO.File]::WriteAllText($resultPath, (ConvertTo-Json -InputObject $results -Depth 4), (New-Object Text.UTF8Encoding($false)))
    "Evidence: $run"
    $results | Format-Table -AutoSize
    $failed = @($results | Where-Object { -not $_.Pass }).Count
    "FAILED=$failed"
    if ($failed -gt 0) { exit 1 }
}
