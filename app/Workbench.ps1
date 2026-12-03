# Workbench.ps1：个人工作台界面（Windows Forms，PowerShell 5.1）
# 启动入口为上级目录的「启动个人工作台.bat」。本脚本不修改任何日志或测试 JSON。
param([int]$AutoCloseSeconds = 0, [string]$MarkerPath = '')

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()
[System.Windows.Forms.Application]::SetCompatibleTextRenderingDefault($false)

$script:AppDir = Split-Path -Parent $MyInvocation.MyCommand.Path
foreach ($m in 'NandParser', 'NandTiming', 'TaskStore', 'BakeTiming', 'SessionSync') { . (Join-Path $script:AppDir ($m + '.ps1')) }
$script:Presets = Import-BakePresets (Join-Path $script:AppDir 'BakePresets.json')

# ---------- 样式与通用控件 ----------
$script:Font = New-Object System.Drawing.Font('Microsoft YaHei UI', 9.5)
$script:FontTitle = New-Object System.Drawing.Font('Microsoft YaHei UI', 18, [System.Drawing.FontStyle]::Bold)
$script:FontSection = New-Object System.Drawing.Font('Microsoft YaHei UI', 10.5, [System.Drawing.FontStyle]::Bold)
$script:Col = @{
    Bg = [System.Drawing.Color]::FromArgb(246, 248, 251); White = [System.Drawing.Color]::White
    Accent = [System.Drawing.Color]::FromArgb(37, 99, 235); AccentHover = [System.Drawing.Color]::FromArgb(29, 78, 216)
    Text = [System.Drawing.Color]::FromArgb(15, 23, 42); Gray = [System.Drawing.Color]::FromArgb(100, 116, 139)
    Orange = [System.Drawing.Color]::FromArgb(180, 83, 9); Red = [System.Drawing.Color]::FromArgb(220, 38, 38)
    WarnBg = [System.Drawing.Color]::FromArgb(255, 251, 235); Line = [System.Drawing.Color]::FromArgb(226, 232, 240)
    NavOn = [System.Drawing.Color]::FromArgb(239, 246, 255); GridAlt = [System.Drawing.Color]::FromArgb(248, 250, 252)
}
function Pt([int]$X, [int]$Y) { return [System.Drawing.Point]::new($X, $Y) }
function Sz([int]$W, [int]$H) { return [System.Drawing.Size]::new($W, $H) }
function Pad([int]$All) { return [System.Windows.Forms.Padding]::new($All) }
function New-Ctl([type]$Type, [hashtable]$P) {
    $c = New-Object $Type
    foreach ($k in @($P.Keys)) { $c.$k = $P[$k] }
    return $c
}
function New-Lbl([string]$Text, [int]$X, [int]$Y, [int]$W, [object]$Color = $null) {
    $l = New-Ctl System.Windows.Forms.Label @{ Text = $Text; Location = (Pt $X $Y); Size = (Sz $W 24); AutoSize = $false; AutoEllipsis = $true; ForeColor = $script:Col.Text }
    if ($null -ne $Color) { $l.ForeColor = $Color }
    return $l
}
function New-Btn([string]$Text, [int]$X, [int]$Y, [int]$W, [bool]$Primary = $false) {
    $b = New-Ctl System.Windows.Forms.Button @{ Text = $Text; Location = (Pt $X $Y); Size = (Sz $W 32); FlatStyle = 'Flat'; TabStop = $true; BackColor = $script:Col.White; ForeColor = $script:Col.Text; Cursor = 'Hand'; Margin = (Pad 4) }
    $b.FlatAppearance.BorderColor = $script:Col.Line
    $b.FlatAppearance.MouseOverBackColor = $script:Col.NavOn
    $b.FlatAppearance.MouseDownBackColor = $script:Col.Line
    if ($Primary) {
        $b.BackColor = $script:Col.Accent; $b.ForeColor = $script:Col.White; $b.FlatAppearance.BorderColor = $script:Col.Accent
        $b.FlatAppearance.MouseOverBackColor = $script:Col.AccentHover; $b.FlatAppearance.MouseDownBackColor = $script:Col.AccentHover
    }
    return $b
}
function New-Grid($Columns, [bool]$Editable = $false) {
    $g = New-Object System.Windows.Forms.DataGridView
    $g.AllowUserToAddRows = $false; $g.AllowUserToDeleteRows = $false; $g.AllowUserToResizeRows = $false
    $g.RowTemplate.Height = 34; $g.RowHeadersVisible = $false; $g.BackgroundColor = $script:Col.White
    $g.BorderStyle = 'None'; $g.SelectionMode = 'FullRowSelect'; $g.MultiSelect = $false
    $g.AutoSizeColumnsMode = 'Fill'; $g.ScrollBars = 'Vertical'; $g.ReadOnly = (-not $Editable)
    $g.Dock = 'Fill'; $g.EnableHeadersVisualStyles = $false; $g.ColumnHeadersHeight = 38
    $g.ColumnHeadersBorderStyle = 'None'; $g.CellBorderStyle = 'SingleHorizontal'; $g.GridColor = $script:Col.Line
    $g.ColumnHeadersDefaultCellStyle.BackColor = $script:Col.White; $g.ColumnHeadersDefaultCellStyle.ForeColor = $script:Col.Gray
    $g.ColumnHeadersDefaultCellStyle.Font = $script:Font; $g.ColumnHeadersDefaultCellStyle.Padding = (New-Object System.Windows.Forms.Padding(6, 0, 6, 0))
    $g.ColumnHeadersDefaultCellStyle.WrapMode = [System.Windows.Forms.DataGridViewTriState]::False
    $g.DefaultCellStyle.BackColor = $script:Col.White; $g.DefaultCellStyle.ForeColor = $script:Col.Text
    $g.DefaultCellStyle.SelectionBackColor = $script:Col.NavOn; $g.DefaultCellStyle.SelectionForeColor = $script:Col.Text
    $g.DefaultCellStyle.Padding = (New-Object System.Windows.Forms.Padding(6, 0, 6, 0))
    $g.AlternatingRowsDefaultCellStyle.BackColor = $script:Col.GridAlt
    foreach ($c in $Columns) {
        if ($c.Type -eq 'Check') { $col = New-Object System.Windows.Forms.DataGridViewCheckBoxColumn } else { $col = New-Object System.Windows.Forms.DataGridViewTextBoxColumn }
        $col.Name = $c.Name; $col.HeaderText = $c.Name; $col.SortMode = 'NotSortable'
        $minWidth = [Math]::Min(90, [Math]::Max(56, [int]$c.Width))
        if ($c.Name -eq '#') { $minWidth = 40 }
        if ($c.Name -eq '完成 / 目标') { $minWidth = 110 }
        if ($c.Name -eq '预计(分)') { $minWidth = 78 }
        $col.AutoSizeMode = 'Fill'; $col.FillWeight = $c.Width; $col.MinimumWidth = $minWidth
        $col.ReadOnly = (-not ($Editable -and $c.Edit))
        if ($c.Type -eq 'Check') { $col.DefaultCellStyle.Alignment = 'MiddleCenter'; $col.DefaultCellStyle.Padding = (Pad 0) }
        if ($c.Align) { $col.DefaultCellStyle.Alignment = $c.Align }
        [void]$g.Columns.Add($col)
    }
    return $g
}
function Set-GridRows($Grid, $Rows) {
    $Grid.SuspendLayout(); $Grid.Rows.Clear()
    foreach ($r in $Rows) {
        $idx = $Grid.Rows.Add([object[]]$r[0])
        $Grid.Rows[$idx].Tag = $r[1]
    }
    $Grid.ResumeLayout()
}
function New-Page {
    $p = New-Object System.Windows.Forms.Panel
    $p.Dock = 'Fill'; $p.BackColor = $script:Col.Bg; $p.Padding = (Pad 24); $p.Visible = $false
    return $p
}
function New-PageHeader([string]$Title, [string]$Subtitle) {
    $p = New-Ctl System.Windows.Forms.Panel @{ Dock = 'Fill'; BackColor = $script:Col.Bg; Margin = (Pad 0) }
    $t = New-Lbl $Title 0 0 600; $t.Font = $script:FontTitle; $t.Height = 34
    $s = New-Lbl $Subtitle 0 36 700 $script:Col.Gray
    $p.Controls.Add($t); $p.Controls.Add($s)
    return $p
}
function New-SectionLabel([string]$Text) {
    $l = New-Lbl $Text 0 0 500
    $l.Dock = 'Fill'; $l.Font = $script:FontSection; $l.TextAlign = 'MiddleLeft'; $l.Margin = (Pad 0)
    return $l
}
function New-Dlg([string]$Title, [int]$W, [int]$H) {
    $f = New-Object System.Windows.Forms.Form
    $f.Text = $Title; $f.ClientSize = (Sz $W $H); $f.FormBorderStyle = 'FixedDialog'; $f.MaximizeBox = $false; $f.MinimizeBox = $false
    $f.StartPosition = 'CenterParent'; $f.Font = $script:Font; $f.BackColor = $script:Col.Bg
    return $f
}
function Add-DlgRow($Form, [string]$Label, $Ctl, [int]$Y) {
    $Form.Controls.Add((New-Lbl $Label 16 ($Y + 4) 110))
    $Ctl.Location = (Pt 132 $Y)
    $Form.Controls.Add($Ctl)
}
function Add-DlgButtons($Form, [int]$W, [int]$H, [string]$OkText = '确定') {
    $ok = New-Btn $OkText ($W - 196) ($H - 42) 84 $true
    $cancel = New-Btn '取消' ($W - 104) ($H - 42) 84
    $cancel.Add_Click({ param($s, $e) $s.Parent.DialogResult = 'Cancel' })
    $Form.Controls.Add($ok); $Form.Controls.Add($cancel)
    $Form.AcceptButton = $ok; $Form.CancelButton = $cancel
    return $ok
}
function Pick-File([string]$Filter, [string]$Initial, [string]$InitialDir) {
    $d = New-Object System.Windows.Forms.OpenFileDialog
    $d.Filter = $Filter
    if ($Initial -and [System.IO.File]::Exists($Initial)) { $d.InitialDirectory = [System.IO.Path]::GetDirectoryName($Initial); $d.FileName = [System.IO.Path]::GetFileName($Initial) }
    elseif ($InitialDir -and [System.IO.Directory]::Exists($InitialDir)) { $d.InitialDirectory = $InitialDir }
    $d.Multiselect = $false
    if ($d.ShowDialog($script:Form) -ne 'OK') { return $null }
    return $d.FileName
}
function Get-WeekdayCn($D) { return @('周日', '周一', '周二', '周三', '周四', '周五', '周六')[[int]$D.DayOfWeek] }
function Get-DueText($Task) { return (Get-WbTaskDue $Task).LocalDateTime.ToString('MM-dd HH:mm') }
function Get-StageStatusText([string]$S) {
    $map = @{ Done = '已完成'; Estimated = '估算中'; UserEstimate = '按填写时长'; ObservedOnly = '仅观测'; Unknown = '未知'; NeedsConfirm = '待确认'; NotStarted = '未开始' }
    if ($map.ContainsKey($S)) { return $map[$S] }
    return $S
}
function Get-PlanStatusText($T) {
    switch ($T.Status) {
        'Done' { return "已完成：全部 $($T.Stages.Count) 个步骤均有记录且循环量达标（最后记录 $(Format-WbTime $T.LastEventTime -Seconds)）" }
        'LikelyDone' { return "疑似完成：全部步骤均已执行、循环量达标，仅最后一步没有完成标记（最后记录 $(Format-WbTime $T.LastEventTime -Seconds)）" }
        'Estimated' { return "预计结束 $(Format-WbTime $T.Eta)（从日志最后记录起还需 $(Format-WbDuration ($T.KnownSeconds + $T.ExternalWaitSeconds))）" }
        'Partial' { return "暂不能估算整场结束时间：已知部分还需 $(Format-WbDuration $T.KnownSeconds)，另有未知项 $($T.Unknown -join '、')" }
        default { return "暂不能估算：未知项 $($T.Unknown -join '、')" }
    }
}

# ---------- 运行期状态 ----------
$script:StateDir = Get-WbStateDir
$script:Load = Load-WbState $script:StateDir
$script:State = $script:Load.State
$script:Nand = @{ Segments = @(); Estimates = @{}; Plan = $null; Timing = $null; Results = @(); UpdatingList = $false }
$script:Sync = @{ Async = $null; Ps = $null; Rs = $null; Cache = @{}; Busy = $false }
$script:Pages = @{}; $script:Ui = @{}; $script:NavButtons = @()
$script:Filter = 'Today'; $script:ShowArchive = $false; $script:UpdatingTodo = $false; $script:LastRefresh = [datetime]::MinValue; $script:PendingRefresh = @()

function Save-State { try { Save-WbState $script:StateDir $script:State } catch { $script:Ui.Status.Text = '状态保存失败：' + $_.Exception.Message } }
function Show-Page([string]$Name) {
    foreach ($k in @($script:Pages.Keys)) { $script:Pages[$k].Visible = ($k -eq $Name) }
    foreach ($b in $script:NavButtons) {
        $on = ($b.Tag -eq $Name)
        $b.BackColor = $(if ($on) { $script:Col.NavOn } else { $script:Col.White })
        $b.ForeColor = $(if ($on) { $script:Col.Accent } else { $script:Col.Gray })
    }
    if ($Name -eq 'Overview') { Update-Overview }
    if ($Name -eq 'Nand') { Update-NandBindActions }
    if ($Name -eq 'Todo') { Update-Todo }
    if ($Name -eq 'Settings') { Update-Settings }
}

# ---------- 总览 ----------
function Update-StatusBar {
    $s = $script:State
    if ($script:Sync.Busy) { $script:Ui.Status.Text = '正在检查统一日志目录…'; $script:Ui.Status.ForeColor = $script:Col.Gray; return }
    if ($s.lastSync) {
        $t = ([datetimeoffset]::Parse([string]$s.lastSync)).LocalDateTime.ToString('HH:mm')
        if ($s.lastSyncOk) { $script:Ui.Status.Text = "上次检查 $t，扫描正常；更新 $($s.lastUpdated) 项"; $script:Ui.Status.ForeColor = $script:Col.Gray }
        else { $script:Ui.Status.Text = "上次检查 $t：目录无法访问，已保留上次 ETA"; $script:Ui.Status.ForeColor = $script:Col.Orange }
    }
    else { $script:Ui.Status.Text = '尚未检查统一日志目录（可在「设置」中选择目录）'; $script:Ui.Status.ForeColor = $script:Col.Gray }
}
function Update-Overview {
    $now = [datetimeoffset]::Now
    $v = Get-WbTaskViews $script:State $now
    $script:Ui.Title.Text = "$(Get-WeekdayCn $now.LocalDateTime)  $($now.LocalDateTime.ToString('M 月 d 日'))"
    $script:Ui.CardToday.Text = [string]$v.Counts.Today
    $script:Ui.CardWeek.Text = [string]$v.Counts.Week
    $script:Ui.CardOverdue.Text = [string]$v.Counts.Overdue
    $script:Ui.CardOverdue.ForeColor = $(if ($v.Counts.Overdue -gt 0) { $script:Col.Red } else { $script:Col.Text })
    $rows = @()
    # 所有未完成、未归档的事项按截止时间排序，覆盖本周之后的任务。
    foreach ($t in $v.Active) {
        $b = Get-WbBucket $t $now
        $st = switch ($b) { 'Overdue' { '逾期' } 'Today' { '今日 ' + (Get-WbTaskDue $t).LocalDateTime.ToString('HH:mm') } default { Get-DueText $t } }
        $rows += ,@(@($false, $t.title, $st), $t)
    }
    Set-GridRows $script:Ui.OvGrid $rows
    $rows = @()
    $tests = @($script:State.tasks | Where-Object { -not $_.done -and -not $_.archived -and (Get-TodoCategory $_) -eq 'Test' } | Sort-Object { Get-WbTaskDue $_ })
    foreach ($t in $tests) {
        if ($t.kind -eq 'Bake' -or -not $t.binding) {
            $rows += ,@(@('—', $t.title, (Get-DueText $t), '—', '—', $t.source), $t)
            continue
        }
        $b = $t.binding
        $pending = ''
        if ($b.pendingSession) { $pending = '发现新 session，待确认' }
        elseif ($b.pending -eq 'planChanged') { $pending = 'JSON 已变更，待确认' }
        elseif ($b.pending -eq 'incomplete') { $pending = '新进度暂不能完整估算' }
        elseif ($b.pending -eq 'missing') { $pending = '日志文件不存在' }
        $syncText = $(if ($t.autoSync) { '自动同步' } else { '手动' })
        $lastText = '—'
        if ($b.lastEventTime) { $lastText = Format-WbTime ([datetime]::Parse([string]$b.lastEventTime)) }
        $rows += ,@(@($b.die, $t.title, (Get-DueText $t), $lastText, $syncText, $pending), $t)
    }
    Set-GridRows $script:Ui.OvBindGrid $rows
    Update-StatusBar
}
function Toggle-Task($Task, [bool]$Done) {
    $Task.done = $Done
    $Task.completedAt = $(if ($Done) { [datetimeoffset]::Now.ToString('o') } else { $null })
    Save-State
}
function Set-TaskArchived($Task, [bool]$Archived) {
    $Task.archived = $Archived
    $Task.archivedAt = $(if ($Archived) { [datetimeoffset]::Now.ToString('o') } else { $null })
    Save-State
}
# 勾选「完成」：表格事件处理过程中不能清空或重建表格行，否则 WinForms 会因重入而崩溃。
# 这里只改单元格的值并保存，刷新交给 Post-Refresh 在事件结束后执行。
function Invoke-CheckClick($Grid, $E) {
    if ($E.ColumnIndex -ne 0 -or $E.RowIndex -lt 0) { return }
    $row = $Grid.Rows[$E.RowIndex]
    if ($null -eq $row.Tag) { return }
    $val = -not [bool]$row.Cells[0].Value
    $row.Cells[0].Value = $val
    Toggle-Task $row.Tag $val
    Post-Refresh { if ($script:Pages.Overview.Visible) { Update-Overview }; if ($script:Pages.Todo.Visible) { Update-Todo } }
}
function Post-Refresh([scriptblock]$Action) {
    # 先入队；窗口就绪时立即在事件结束后执行，否则由界面定时器兜底
    $script:PendingRefresh = @($script:PendingRefresh) + @($Action)
    if ($null -ne $script:Form -and $script:Form.IsHandleCreated -and -not $script:Form.IsDisposed) {
        try { [void]$script:Form.BeginInvoke([System.Windows.Forms.MethodInvoker]{ Flush-Refresh }) } catch { }
    }
}
function Flush-Refresh {
    if (@($script:PendingRefresh).Count -eq 0) { return }
    if ($null -eq $script:Form -or $script:Form.IsDisposed) { return }
    $items = @($script:PendingRefresh); $script:PendingRefresh = @()
    foreach ($a in $items) { try { & $a } catch { Write-AppLog ("延后刷新出错：" + $_.Exception.Message) } }
}
function Write-AppLog([string]$Text) {
    try {
        $line = "[" + [datetime]::Now.ToString('yyyy-MM-dd HH:mm:ss') + "] " + $Text
        [System.IO.File]::AppendAllText((Join-Path $script:StateDir 'error.log'), $line + "`r`n", (New-Object System.Text.UTF8Encoding($false)))
    } catch { }
}
function New-Card([string]$Title, [string]$Filter) {
    $p = New-Ctl System.Windows.Forms.Panel @{ Dock = 'Fill'; BackColor = $script:Col.White; Tag = $Filter; Cursor = 'Hand'; Margin = (New-Object System.Windows.Forms.Padding(0, 0, 16, 0)) }
    $bar = New-Ctl System.Windows.Forms.Panel @{ Dock = 'Left'; Width = 4; BackColor = $script:Col.Accent; Tag = $Filter }
    $t = New-Lbl $Title 22 12 220 $script:Col.Gray; $t.Anchor = 'Top, Left, Right'; $t.Tag = $Filter
    $v = New-Ctl System.Windows.Forms.Label @{ Text = '0'; Location = (Pt 20 38); Size = (Sz 200 44); Font = $script:FontTitle; AutoSize = $false; Tag = $Filter; ForeColor = $script:Col.Text; Anchor = 'Top, Left, Right' }
    $p.Controls.Add($bar); $p.Controls.Add($t); $p.Controls.Add($v)
    $handler = { param($s, $e) Show-Page 'Todo'; Set-TodoFilter $s.Tag }
    $p.Add_Click($handler); $bar.Add_Click($handler); $t.Add_Click($handler); $v.Add_Click($handler)
    return @{ Panel = $p; Value = $v }
}
function Build-Overview($Page) {
    $root = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 1; RowCount = 6; BackColor = $script:Col.Bg; Margin = (Pad 0) }
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 68)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 106)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 38)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent', 50)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 38)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent', 50)))
    $Page.Controls.Add($root)

    $header = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 2; Margin = (Pad 0) }
    $header.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 100)))
    $header.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('AutoSize')))
    $heading = New-Ctl System.Windows.Forms.Panel @{ Dock = 'Fill'; Margin = (Pad 0) }
    $script:Ui.Title = New-Lbl '' 0 0 460; $script:Ui.Title.Font = $script:FontTitle; $script:Ui.Title.Height = 34
    $heading.Controls.Add($script:Ui.Title)
    $heading.Controls.Add((New-Lbl '集中查看今日安排、测试进度和到期提醒' 0 38 520 $script:Col.Gray))
    $actions = New-Ctl System.Windows.Forms.FlowLayoutPanel @{ Dock = 'Fill'; AutoSize = $true; WrapContents = $false; FlowDirection = 'LeftToRight'; Margin = (Pad 0) }
    $bSync = New-Btn '立即检查' 0 0 104
    $bSync.Add_Click({ param($s, $e) Start-SyncScan $true })
    $bNand = New-Btn 'NAND 计时' 0 0 124
    $bNand.Add_Click({ param($s, $e) Show-Page 'Nand' })
    $bBake = New-Btn '＋ Bake 取样' 0 0 124
    $bBake.Add_Click({ param($s, $e) Save-Bake $null })
    $bNew = New-Btn '＋ 新建待办' 0 0 124 $true
    $bNew.Add_Click({ param($s, $e) Save-Task $null })
    foreach ($b in $bSync, $bNand, $bBake, $bNew) { $b.Margin = (New-Object System.Windows.Forms.Padding(6, 14, 0, 8)); $actions.Controls.Add($b) }
    $header.Controls.Add($heading, 0, 0); $header.Controls.Add($actions, 1, 0)
    $root.Controls.Add($header, 0, 0)

    $cardLayout = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 3; Margin = (Pad 0) }
    for ($i = 0; $i -lt 3; $i++) { $cardLayout.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 33.333))) }
    $cards = @((New-Card '本日待办' 'Today'), (New-Card '本周待办（含本日）' 'Week'), (New-Card '逾期' 'Overdue'))
    $cards[0].Panel.Margin = (New-Object System.Windows.Forms.Padding(0, 0, 16, 10))
    $cards[1].Panel.Margin = (New-Object System.Windows.Forms.Padding(0, 0, 16, 10))
    $cards[2].Panel.Margin = (New-Object System.Windows.Forms.Padding(0, 0, 0, 10))
    for ($i = 0; $i -lt 3; $i++) { $cardLayout.Controls.Add($cards[$i].Panel, $i, 0) }
    $script:Ui.CardToday = $cards[0].Value; $script:Ui.CardWeek = $cards[1].Value; $script:Ui.CardOverdue = $cards[2].Value
    $root.Controls.Add($cardLayout, 0, 1)

    $root.Controls.Add((New-SectionLabel '优先处理  ·  全部待办，按截止时间排序'), 0, 2)
    $g = New-Grid @(@{ Name = '完成'; Type = 'Check'; Width = 50 }, @{ Name = '标题'; Width = 430 }, @{ Name = '截止'; Width = 150 })
    $g.Margin = (New-Object System.Windows.Forms.Padding(0, 0, 0, 8))
    # 勾选不使用表格的编辑机制：事件里只改值并保存，刷新一律延后到事件结束后，避免表格重入
    $g.Add_CellContentClick({ param($s, $e) Invoke-CheckClick $s $e })
    $g.Add_CellDoubleClick({ param($s, $e) if ($e.RowIndex -ge 0) { $task = $s.Rows[$e.RowIndex].Tag; Post-Refresh ({ Show-Page 'Todo'; Set-TodoFilter 'All'; Select-TodoRow $task }.GetNewClosure()) } })
    $root.Controls.Add($g, 0, 3); $script:Ui.OvGrid = $g
    $root.Controls.Add((New-SectionLabel '测试提醒  ·  NAND 计时 / Bake 取样，双击查看'), 0, 4)
    $g2 = New-Grid @(@{ Name = 'Die'; Width = 70 }, @{ Name = '测试'; Width = 290 }, @{ Name = '截止'; Width = 110 }, @{ Name = '最近检查点'; Width = 120 }, @{ Name = '同步'; Width = 90 }, @{ Name = '提示'; Width = 230 })
    $g2.Add_CellDoubleClick({
        param($s, $e)
        if ($e.RowIndex -lt 0) { return }
        $task = $s.Rows[$e.RowIndex].Tag
        Post-Refresh ({
            if ($task.kind -eq 'NandEta' -and $task.binding) { Open-Binding $task }
            else { Show-Page 'Todo'; Set-TodoFilter 'All'; Select-TodoRow $task }
        }.GetNewClosure())
    })
    $root.Controls.Add($g2, 0, 5); $script:Ui.OvBindGrid = $g2
}

# ---------- 待办 ----------
function Get-TodoCategory($Task) {
    if ($Task.kind -in @('NandEta', 'Bake')) { return 'Test' }
    return 'Personal'
}
function Set-TodoFilter([string]$F) {
    $script:Filter = $F; $script:ShowArchive = $false
    $script:Ui.TodoFilter.SelectedIndex = @('Today', 'Week', 'Overdue', 'All').IndexOf($F)
    Update-Todo
}
function Update-Todo {
    $selected = Get-SelectedTodo
    $now = [datetimeoffset]::Now
    $v = Get-WbTaskViews $script:State $now
    $archived = @($script:State.tasks | Where-Object { $_.archived })
    if ($script:ShowArchive) { $list = @($archived | Sort-Object { $(if ($_.archivedAt) { $_.archivedAt } else { $_.completedAt }) } -Descending) }
    else { $list = switch ($script:Filter) { 'Today' { $v.Today } 'Week' { $v.Week } 'Overdue' { $v.Overdue } default { @($script:State.tasks | Where-Object { -not $_.archived } | Sort-Object { Get-WbTaskDue $_ }) } } }
    $rows = @{ Test = @(); Personal = @() }
    foreach ($t in @($list)) {
        if ($null -eq $t) { continue }
        $b = Get-WbBucket $t $now
        $st = $(if ($script:ShowArchive) { '已归档' } else { switch ($b) { 'Done' { '已完成' } 'Overdue' { '逾期' } 'Today' { '今日' } 'Week' { '本周' } default { '以后' } } })
        $syncText = ''
        if ($t.kind -eq 'NandEta') { $syncText = $(if ($t.autoSync) { '自动同步' } else { '手动' }) }
        $category = Get-TodoCategory $t
        $rows[$category] += ,@(@([bool]$t.done, $t.title, (Get-DueText $t), $st, $t.source, $syncText, $t.notes), $t)
    }
    $script:UpdatingTodo = $true
    try {
        foreach ($category in 'Test', 'Personal') {
            $grid = $script:Ui.TodoGrids[$category]
            Set-GridRows $grid $rows[$category]
            $grid.ClearSelection()
        }
    } finally { $script:UpdatingTodo = $false }
    Select-TodoRow $selected
    $script:Ui.TodoFilter.Enabled = -not $script:ShowArchive
    $script:Ui.TodoUnarchive.Visible = $script:ShowArchive
    $script:Ui.TodoArchiveAction.Visible = -not $script:ShowArchive
    $script:Ui.TodoArchive.Text = $(if ($script:ShowArchive) { '返回待办' } else { "查看归档 ($($archived.Count))" })
    Update-StatusBar
}
function Select-TodoRow($Task) {
    if ($null -eq $Task) { return }
    $g = $script:Ui.TodoGrids[(Get-TodoCategory $Task)]
    foreach ($row in $g.Rows) {
        if ($row.Tag.id -eq $Task.id) { $g.CurrentCell = $row.Cells[1]; $row.Selected = $true; break }
    }
}
function Get-SelectedTodo {
    foreach ($g in $script:Ui.TodoGrids.Values) {
        if ($g.SelectedRows.Count -gt 0) { return $g.SelectedRows[0].Tag }
    }
    return $null
}
function Get-TodoRowCount {
    return ($script:Ui.TodoGrids.Test.Rows.Count + $script:Ui.TodoGrids.Personal.Rows.Count)
}
function Save-Task($Task) {
    $isNew = ($null -eq $Task)
    $f = New-Dlg $(if ($isNew) { '新建待办' } else { '编辑待办' }) 540 300
    $title = New-Ctl System.Windows.Forms.TextBox @{ Size = (Sz 380 24); Text = $(if ($isNew) { '' } else { [string]$Task.title }) }
    $due = New-Ctl System.Windows.Forms.DateTimePicker @{ Format = 'Custom'; CustomFormat = 'yyyy-MM-dd HH:mm'; Size = (Sz 140 24); Value = $(if ($isNew) { [datetime]::Today.AddHours(18) } else { (Get-WbTaskDue $Task).LocalDateTime }) }
    $quickDates = @(@('本日', 'Today'), @('明日', 'Tomorrow'), @('本周', 'Week'))
    for ($i = 0; $i -lt $quickDates.Count; $i++) {
        $preset = [string]$quickDates[$i][1]
        $b = New-Btn ([string]$quickDates[$i][0]) 0 0 54
        $b.Location = Pt (280 + $i * 58) 56
        $b.Add_Click({ param($s, $e) $due.Value = Get-WbQuickDue $preset ([datetime]::Now) }.GetNewClosure())
        $f.Controls.Add($b)
    }
    $notes = New-Ctl System.Windows.Forms.TextBox @{ Size = (Sz 380 60); Multiline = $true; ScrollBars = 'Vertical'; Text = $(if ($isNew) { '' } else { [string]$Task.notes }) }
    $bound = ($null -ne $Task -and $null -ne $Task.binding)
    $chk = New-Ctl System.Windows.Forms.CheckBox @{ Text = '有新 session 时自动更新截止时间'; Size = (Sz 380 24); Location = (Pt 132 166); Checked = $(if ($isNew) { $false } else { [bool]$Task.autoSync }); Visible = $bound }
    $f.Controls.Add($chk)
    if ($bound) {
        $boundHint = New-Lbl '提示：手工改动截止时间后，自动同步默认停用；勾选上方选项可保持开启。' 132 194 390 $script:Col.Gray
        $boundHint.Height = 42; $boundHint.AutoEllipsis = $false; $f.Controls.Add($boundHint)
    }
    Add-DlgRow $f '标题' $title 20
    Add-DlgRow $f '截止时间' $due 58
    Add-DlgRow $f '备注' $notes 96
    $ok = Add-DlgButtons $f 540 300
    $ok.Add_Click({
            param($s, $e)
            if ($title.Text.Trim() -eq '') { [System.Windows.Forms.MessageBox]::Show('请填写标题。', '个人工作台'); return }
            $s.Parent.Tag = @{ Title = $title.Text.Trim(); Due = ([datetimeoffset]$due.Value); Notes = $notes.Text; AutoSync = $chk.Checked }
            $s.Parent.DialogResult = 'OK'
        }.GetNewClosure())
    if ($f.ShowDialog($script:Form) -ne 'OK') { return }
    $r = $f.Tag
    if ($isNew) {
        $t = New-WbTask -Title $r.Title -Due $r.Due -Notes $r.Notes
        $script:State.tasks = @($script:State.tasks) + @($t)
    }
    else {
        $dueChanged = ((Get-WbTaskDue $Task) -ne $r.Due)
        $Task.title = $r.Title; $Task.notes = $r.Notes; $Task.due = $r.Due.ToString('o')
        if ($bound -and $dueChanged) { $Task.autoSync = [bool]$r.AutoSync }
    }
    Save-State
    if ($isNew) { Set-TodoFilter 'All'; Select-TodoRow $t } else { Update-Todo }
    Update-Overview
}
function Build-Todo($Page) {
    $root = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 1; RowCount = 4; Margin = (Pad 0) }
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 68)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 48)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent', 50)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent', 50)))
    $Page.Controls.Add($root)
    $root.Controls.Add((New-PageHeader '待办' '管理个人事项、Bake 取样和 NAND 测试截止时间'), 0, 0)

    $tools = New-Ctl System.Windows.Forms.FlowLayoutPanel @{ Dock = 'Fill'; WrapContents = $false; FlowDirection = 'LeftToRight'; Margin = (Pad 0) }
    $names = @{ Today = '本日'; Week = '本周'; Overdue = '逾期'; All = '全部' }
    $filter = New-Ctl System.Windows.Forms.ComboBox @{ Size = (Sz 88 30); DropDownStyle = 'DropDownList'; Margin = (New-Object System.Windows.Forms.Padding(0, 4, 8, 0)) }
    foreach ($k in 'Today', 'Week', 'Overdue', 'All') { [void]$filter.Items.Add($names[$k]) }
    $filter.SelectedIndex = 0
    $filter.Add_SelectedIndexChanged({ param($s, $e) $script:Filter = @('Today', 'Week', 'Overdue', 'All')[$s.SelectedIndex]; Update-Todo })
    $script:Ui.TodoFilter = $filter
    $tools.Controls.Add($filter)
    $bNew = New-Btn '＋ 新建待办' 0 0 106 $true; $bNew.Add_Click({ param($s, $e) Save-Task $null })
    $bBake = New-Btn '＋ Bake 取样' 0 0 110; $bBake.Add_Click({ param($s, $e) Save-Bake $null })
    $bEdit = New-Btn '编辑' 0 0 62; $bEdit.Add_Click({ param($s, $e) $t = Get-SelectedTodo; if ($t) { if ($t.kind -eq 'Bake') { Save-Bake $t } else { Save-Task $t } } })
    $bUnarchive = New-Btn '取消归档' 0 0 100
    $bUnarchive.Visible = $false
    $bUnarchive.Add_Click({
            param($s, $e)
            if (-not $script:ShowArchive) { return }
            $t = Get-SelectedTodo; if (-not $t) { return }
            Set-TaskArchived $t $false
            Update-Todo; Update-Overview
        })
    $bArchiveAction = New-Btn '归档' 0 0 62
    $bArchiveAction.Add_Click({
            param($s, $e)
            $t = Get-SelectedTodo; if (-not $t) { return }
            if (-not $t.done) { [System.Windows.Forms.MessageBox]::Show('请先勾选「完成」，再执行归档。', '个人工作台'); return }
            Set-TaskArchived $t $true; Update-Todo; Update-Overview
        })
    $bArchive = New-Btn '查看归档' 0 0 116
    $bArchive.Add_Click({ param($s, $e) $script:ShowArchive = -not $script:ShowArchive; Update-Todo })
    $script:Ui.TodoUnarchive = $bUnarchive; $script:Ui.TodoArchiveAction = $bArchiveAction; $script:Ui.TodoArchive = $bArchive
    $bDel = New-Btn '删除' 0 0 62; $bDel.ForeColor = $script:Col.Red
    $bDel.Add_Click({
            param($s, $e)
            $t = Get-SelectedTodo
            if (-not $t) { return }
            if ([System.Windows.Forms.MessageBox]::Show("删除待办「$($t.title)」？", '个人工作台', 'YesNo', 'Question') -eq 'Yes') {
                $script:State.tasks = @($script:State.tasks | Where-Object { $_.id -ne $t.id }); Save-State; Update-Todo; Update-Overview
            }
        })
    foreach ($b in $bNew, $bBake, $bEdit, $bUnarchive, $bArchiveAction, $bArchive, $bDel) { $b.Margin = (New-Object System.Windows.Forms.Padding(0, 2, 8, 4)); $tools.Controls.Add($b) }
    $root.Controls.Add($tools, 0, 1)
    $script:Ui.TodoGrids = @{}
    $sectionRow = 2
    foreach ($category in 'Test', 'Personal') {
        $section = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 1; RowCount = 2; Margin = (Pad 0) }
        $section.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 34)))
        $section.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent', 100)))
        $title = $(if ($category -eq 'Test') { '测试项目' } else { '个人待办' })
        $section.Controls.Add((New-SectionLabel $title), 0, 0)
        $g = New-Grid @(@{ Name = '完成'; Type = 'Check'; Width = 50 }, @{ Name = '标题'; Width = 360 }, @{ Name = '截止'; Width = 110 }, @{ Name = '状态'; Width = 75 }, @{ Name = '来源'; Width = 100 }, @{ Name = '同步'; Width = 90 }, @{ Name = '备注'; Width = 120 })
        $g.Add_CellContentClick({ param($s, $e) Invoke-CheckClick $s $e })
        $g.Add_SelectionChanged({
            param($s, $e)
            if ($script:UpdatingTodo -or $s.SelectedRows.Count -eq 0) { return }
            foreach ($other in $script:Ui.TodoGrids.Values) { if ($other -ne $s) { $other.ClearSelection() } }
        })
        $script:Ui.TodoGrids[$category] = $g
        $section.Controls.Add($g, 0, 1)
        $root.Controls.Add($section, 0, $sectionRow)
        $sectionRow++
    }
}

# ---------- Bake 样品 ----------
function Save-Bake($Task) {
    Show-Page 'Bake'
    if ($Task -and -not $Task.bake.stage) {
        & $script:Ui.BakeFixedLoad $Task
        [void]$script:Ui.BakeFixedSample.Focus()
        $script:Pages.Bake.ScrollControlIntoView($script:Ui.BakeFixedHeading)
        return
    }
    & $script:Ui.BakeLoad $Task
    [void]$script:Ui.BakeSample.Focus()
    $script:Pages.Bake.AutoScrollPosition = (Pt 0 0)
}
function Build-Bake($Page) {
    $root = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Top'; ColumnCount = 3; RowCount = 7; Margin = (Pad 0); MinimumSize = (Sz 764 0) }
    $root.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 50)))
    $root.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 16)))
    $root.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 50)))
    $heights = 64, 32, 232, 32, 100, 48, 64
    $root.Height = ($heights | Measure-Object -Sum).Sum
    foreach ($h in $heights) { $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', $h))) }
    $Page.AutoScroll = $true
    $Page.Controls.Add($root)
    $header = New-PageHeader 'Bake 取样' '按累计条件换算，或按预设和固定时长生成取样提醒'
    $root.Controls.Add($header, 0, 0); $root.SetColumnSpan($header, 3)
    $root.Controls.Add((New-SectionLabel '累计条件换算'), 0, 1)
    $f = New-Ctl System.Windows.Forms.Panel @{ Dock = 'Fill'; Margin = (Pad 0); BackColor = $script:Col.White; Size = (Sz 374 232) }
    $root.Controls.Add($f, 0, 2)
    $sample = New-Ctl System.Windows.Forms.TextBox @{ Size = (Sz 226 24) }
    $put = New-Ctl System.Windows.Forms.DateTimePicker @{ Format = 'Custom'; CustomFormat = 'yyyy-MM-dd HH:mm'; Size = (Sz 200 24) }
    Add-DlgRow $f '样品 / 批次' $sample 16
    Add-DlgRow $f '本次放入时间' $put 52
    $sample.Anchor = 'Top, Left, Right'

    $temp = New-Ctl System.Windows.Forms.TextBox @{ Size = (Sz 56 24) }
    Add-DlgRow $f '本次烘烤温度' $temp 88
    $f.Controls.Add((New-Lbl '°C' 192 92 24 $script:Col.Gray))
    $f.Controls.Add((New-Lbl '活化能 Ea' 220 92 65))
    $ea = New-Ctl System.Windows.Forms.TextBox @{ Size = (Sz 48 24); Location = (Pt 287 88) }
    $f.Controls.Add($ea); $f.Controls.Add((New-Lbl 'eV' 339 92 28 $script:Col.Gray))

    $prevOn = New-Ctl System.Windows.Forms.CheckBox @{ Text = '扣除已完成（首阶段不勾选）'; Size = (Sz 226 26); Location = (Pt 132 160) }
    $f.Controls.Add($prevOn)
    $conditions = @{}
    foreach ($def in @(
            @{ Key = 'Target'; Label = '此次累计目标'; Y = 124 },
            @{ Key = 'Previous'; Label = '上次累计条件'; Y = 194 }
        )) {
        $y = $def.Y
        $tc = New-Ctl System.Windows.Forms.TextBox @{ Size = (Sz 56 24) }
        $duration = New-Ctl System.Windows.Forms.TextBox @{ Location = (Pt 252 $y); Size = (Sz 48 24) }
        $unit = New-Ctl System.Windows.Forms.ComboBox @{ DropDownStyle = 'DropDownList'; Size = (Sz 56 24); Location = (Pt 304 $y) }
        $unit.Items.AddRange(@('分钟', '小时', '天', '年'))
        Add-DlgRow $f $def.Label $tc $y
        $f.Controls.Add((New-Lbl '°C' 192 ($y + 4) 24 $script:Col.Gray))
        $f.Controls.Add((New-Lbl '时长' 220 ($y + 4) 32))
        $f.Controls.Add($duration); $f.Controls.Add($unit)
        $conditions[$def.Key] = @{ Temp = $tc; Duration = $duration; Unit = $unit }
    }
    $heading = New-SectionLabel '预计取样'
    $root.Controls.Add($heading, 0, 3)
    $output = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; Margin = (Pad 0); Padding = (Pad 12); BackColor = $script:Col.White; ColumnCount = 1; RowCount = 2 }
    $output.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 36)))
    $output.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent', 100)))
    $breakdown = New-Lbl '' 0 0 0 $script:Col.Gray; $breakdown.Dock = 'Fill'; $breakdown.AutoEllipsis = $false
    $preview = New-Lbl '' 0 0 0 $script:Col.Accent; $preview.Dock = 'Fill'; $preview.AutoEllipsis = $false
    $output.Controls.Add($breakdown, 0, 0); $output.Controls.Add($preview, 0, 1)
    $root.Controls.Add($output, 0, 4)
    $actions = New-Ctl System.Windows.Forms.FlowLayoutPanel @{ Dock = 'Fill'; Margin = (Pad 0); WrapContents = $false }
    $ok = New-Btn '保存提醒' 0 0 104 $true
    $new = New-Btn '新建取样' 0 0 104
    $view = New-Btn '查看待办' 0 0 104
    foreach ($button in $ok, $new, $view) { $actions.Controls.Add($button) }
    $root.Controls.Add($actions, 0, 5)
    $note = New-Lbl '目标可填使用工况或累计烘烤时长。第三阶段起，请填写此前全部累计量，或已换算到同一温度的等效总时长。1 年按 365 天。' 0 0 0 $script:Col.Gray
    $note.Dock = 'Fill'; $note.AutoEllipsis = $false; $root.Controls.Add($note, 0, 6)
    $result = @{}
    $update = {
        $prior = $conditions.Previous
        foreach ($c in $prior.Temp, $prior.Duration, $prior.Unit) { $c.Enabled = $prevOn.Checked }
        $result.Clear(); $ok.Enabled = $false; $breakdown.Text = ''
        try {
            $bakeC = ConvertFrom-BakeNumber $temp.Text '本次 Bake 温度'
            $energy = ConvertFrom-BakeNumber $ea.Text '活化能 Ea'
            $inputs = @{}
            foreach ($key in 'Target', 'Previous') {
                if ($key -eq 'Previous' -and -not $prevOn.Checked) { continue }
                $row = $conditions[$key]
                $name = if ($key -eq 'Target') { '此次目标' } else { '上次累计条件' }
                $inputs[$key] = @{ tempC = (ConvertFrom-BakeNumber $row.Temp.Text "${name}温度"); duration = (ConvertFrom-BakeNumber $row.Duration.Text "${name}时长"); unit = [string]$row.Unit.SelectedItem }
            }
            $calc = Get-BakeStage $inputs.Target $inputs.Previous $bakeC $energy
            $breakdown.Text = "按 {0:g} °C 折算：`r`n目标 {1:0.###} 分钟 · 已完成 {2:0.###} 分钟" -f $bakeC, $calc.Total, $calc.Credited
            if ($calc.Remaining -le 0) { $preview.Text = '累计目标已达到，无须再 Bake。'; return }
            $roundMinutes = [math]::Ceiling($calc.Remaining)
            if ($roundMinutes -gt [int]::MaxValue) { throw '剩余时长超出提醒范围。' }
            $minutes = [int]$roundMinutes
            $dt = $put.Value
            $putIn = [datetimeoffset]$dt.Date.AddHours($dt.Hour).AddMinutes($dt.Minute)
            $due = Get-BakeDue $putIn $minutes
            $preview.Text = ('本次还需 {0:0.###} 分钟；提醒按 {1}（向上取整）。' -f $calc.Remaining, (Format-WbDuration ($minutes * 60.0))) + "`r`n预计取样：" + $due.ToString('yyyy-MM-dd HH:mm') + '（' + (Get-WeekdayCn $due) + '）'
            $result.Due = $due
            $result.Bake = @{ sample = $sample.Text.Trim(); putIn = $putIn.ToString('o'); tempC = $bakeC; condition = '累计条件换算'; minutes = $minutes; label = $breakdown.Text; stage = @{ target = $inputs.Target; previous = $inputs.Previous; ea = $energy } }
            $ok.Enabled = $result.Bake.sample -ne ''
        }
        catch { $preview.Text = $_.Exception.Message }
    }.GetNewClosure()
    foreach ($c in $sample, $temp, $ea, $conditions.Target.Temp, $conditions.Target.Duration, $conditions.Previous.Temp, $conditions.Previous.Duration) { $c.Add_TextChanged($update) }
    foreach ($c in $conditions.Target.Unit, $conditions.Previous.Unit) { $c.Add_SelectedIndexChanged($update) }
    $put.Add_ValueChanged($update); $prevOn.Add_CheckedChanged($update)
    $load = {
        param($task)
        $stored = $task.bake.stage
        $ok.Tag = $task; $ok.Text = $(if ($task) { '更新提醒' } else { '保存提醒' })
        $view.Enabled = [bool]$task
        $heading.Text = $(if ($task) { '预计取样 · 编辑已存提醒' } else { '预计取样' })
        $sample.Text = [string]$task.bake.sample
        $put.Value = $(if ($task) { ([datetimeoffset]::Parse([string]$task.bake.putIn)).LocalDateTime } else { [datetime]::Now })
        $temp.Text = $(if ($stored) { [string]$task.bake.tempC } else { '125' })
        $ea.Text = $(if ($stored) { [string]$stored.ea } else { '1.0' })
        $prevOn.Checked = [bool]$stored.previous
        foreach ($key in 'Target', 'Previous') {
            $saved = $stored.$key; $row = $conditions[$key]
            $row.Temp.Text = $(if ($saved) { [string]$saved.tempC } elseif ($key -eq 'Target') { '40' } else { '125' })
            $row.Duration.Text = $(if ($saved) { [string]$saved.duration } elseif ($key -eq 'Target') { '1' } else { '' })
            $row.Unit.SelectedItem = $(if ($saved) { [string]$saved.unit } elseif ($key -eq 'Target') { '年' } else { '小时' })
        }
        & $update
    }.GetNewClosure()
    $ok.Add_Click({
        param($s, $e)
        if (-not $result.Bake -or -not $result.Bake.sample) { return }
        $saved = Save-BakeReminder $s.Tag $result.Bake $result.Due
        if (-not $saved) { return }
        & $load $saved
        $heading.Text = '预计取样 · 提醒已保存'
    }.GetNewClosure())
    $new.Add_Click({ param($s, $e) & $load $null; [void]$sample.Focus() }.GetNewClosure())
    $view.Add_Click({ param($s, $e) if ($ok.Tag) { Show-BoundTodo $ok.Tag } }.GetNewClosure())
    $script:Ui.BakeLoad = $load; $script:Ui.BakeSample = $sample
    & $load $null
    $fixedHeading = New-SectionLabel '预设 / 固定时长'
    $root.Controls.Add($fixedHeading, 2, 1)
    $fixedPanel = New-Ctl System.Windows.Forms.Panel @{ Dock = 'Fill'; Margin = (Pad 0); BackColor = $script:Col.White; Size = (Sz 374 364) }
    $root.Controls.Add($fixedPanel, 2, 2); $root.SetRowSpan($fixedPanel, 3)
    $script:Ui.BakeFixedHeading = $fixedHeading
    Build-BakeFixed $fixedPanel $fixedHeading
}
function Build-BakeFixed($f, $heading) {
    $sample = New-Ctl System.Windows.Forms.TextBox @{ Size = (Sz 226 24) }
    $put = New-Ctl System.Windows.Forms.DateTimePicker @{ Format = 'Custom'; CustomFormat = 'yyyy-MM-dd HH:mm'; Size = (Sz 200 24); Value = [datetime]::Now }
    $temp = New-Ctl System.Windows.Forms.ComboBox @{ DropDownStyle = 'DropDownList'; Size = (Sz 200 24) }
    foreach ($x in '125°C', '100°C', '自定义') { [void]$temp.Items.Add($x) }
    $cond = New-Ctl System.Windows.Forms.ComboBox @{ DropDownStyle = 'DropDownList'; Size = (Sz 226 24) }
    $presets = $script:Presets
    $conds = @($presets | ForEach-Object { $_.condition } | Select-Object -Unique)
    foreach ($x in $conds) { [void]$cond.Items.Add($x) }
    [void]$cond.Items.Add('自定义时长')
    $hours = New-Ctl System.Windows.Forms.TextBox @{ Size = (Sz 56 24); Text = '0' }
    $mins = New-Ctl System.Windows.Forms.TextBox @{ Size = (Sz 56 24); Text = '0' }
    $preview = New-Lbl '' 16 231 342 $script:Col.Accent; $preview.Height = 44
    $dec = New-Lbl '' 16 204 342 $script:Col.Gray
    Add-DlgRow $f '样品 / 批次' $sample 20
    Add-DlgRow $f '实际放入时间' $put 58
    Add-DlgRow $f '烘烤温度' $temp 96
    Add-DlgRow $f '使用工况' $cond 134
    Add-DlgRow $f '烘烤时长' $hours 172
    $sample.Anchor = 'Top, Left, Right'; $cond.Anchor = 'Top, Left, Right'
    $f.Controls.Add($mins)
    $mins.Location = (Pt 238 172)
    $f.Controls.Add((New-Lbl '小时' 194 172 40)); $f.Controls.Add((New-Lbl '分钟' 300 172 40))
    $bakeNote = New-Lbl '取样时间 = 放入时间 + 烘烤时长。' 16 282 342 $script:Col.Gray
    $f.Controls.Add($bakeNote)
    $f.Controls.Add($preview); $f.Controls.Add($dec)
    $ok = New-Btn '保存提醒' 16 320 104 $true
    $new = New-Btn '新建取样' 132 320 104
    $view = New-Btn '查看待办' 248 320 104
    foreach ($button in $ok, $new, $view) { $f.Controls.Add($button) }
    $result = @{}
    $update = {
        $result.Clear(); $ok.Enabled = $false
        $custom = ($temp.SelectedItem -eq '自定义' -or $cond.SelectedItem -eq '自定义时长')
        $tc = 0
        if ($temp.SelectedItem -ne '自定义') { $tc = [int](([string]$temp.SelectedItem).Replace('°C', '')) }
        $hours.Enabled = $custom; $mins.Enabled = $custom
        $minutes = 0; $err = ''; $label = ''
        if ($custom) {
            $d = ConvertTo-BakeDuration $hours.Text $mins.Text
            if ($d.Ok) { $minutes = $d.Minutes } else { $err = $d.Error }
        }
        else { $p = Find-BakePreset $presets $tc ([string]$cond.SelectedItem); if ($p) { $minutes = [int]$p['minutes']; $label = "表值 $($p['label'])（$($p['decimalHours']) h）" } }
        if ($minutes -gt 0 -and $minutes -le [int]::MaxValue) {
            try {
                $dt = $put.Value
                $putIn = [datetimeoffset]$dt.Date.AddHours($dt.Hour).AddMinutes($dt.Minute)
                $due = Get-BakeDue $putIn $minutes
                $preview.Text = '烘烤 ' + (Format-WbDuration ($minutes * 60.0)) + "`r`n预计取样 " + $due.ToString('yyyy-MM-dd HH:mm') + '（' + (Get-WeekdayCn $due) + '）'
                $result.Due = $due
                $result.Bake = @{ sample = $sample.Text.Trim(); putIn = $putIn.ToString('o'); tempC = $tc; condition = [string]$cond.SelectedItem; minutes = $minutes; label = $label }
                $ok.Enabled = $result.Bake.sample -ne ''
            }
            catch { $preview.Text = '取样时间超出范围。' }
        }
        elseif ($minutes -gt [int]::MaxValue) { $preview.Text = '烘烤时长超出提醒范围。' }
        elseif ($err) { $preview.Text = $err }
        else { $preview.Text = '请填写烘烤时长' }
        $dec.Text = $label
    }.GetNewClosure()
    foreach ($c in $temp, $cond) { $c.Add_SelectedIndexChanged($update) }
    foreach ($c in $sample, $hours, $mins) { $c.Add_TextChanged($update) }
    $put.Add_ValueChanged($update)
    $load = {
        param($task)
        $ok.Tag = $task; $ok.Text = $(if ($task) { '更新提醒' } else { '保存提醒' })
        $view.Enabled = [bool]$task
        $heading.Text = $(if ($task) { '预设 / 固定时长 · 编辑已存提醒' } else { '预设 / 固定时长' })
        $sample.Text = [string]$task.bake.sample
        $put.Value = $(if ($task) { ([datetimeoffset]::Parse([string]$task.bake.putIn)).LocalDateTime } else { [datetime]::Now })
        $tc = [int]$task.bake.tempC
        if (-not $task -or $tc -eq 125) { $temp.SelectedIndex = 0 }
        elseif ($tc -eq 100) { $temp.SelectedIndex = 1 }
        else { $temp.SelectedIndex = 2 }
        $hours.Text = [string][int][math]::Floor($task.bake.minutes / 60)
        $mins.Text = [string]([int]$task.bake.minutes % 60)
        $ci = $cond.Items.IndexOf([string]$task.bake.condition)
        if (-not $task) { $cond.SelectedIndex = 0 }
        elseif ($ci -ge 0) { $cond.SelectedIndex = $ci }
        else { $cond.SelectedItem = '自定义时长' }
        & $update
    }.GetNewClosure()
    $ok.Add_Click({
        param($s, $e)
        if (-not $result.Bake -or -not $result.Bake.sample) { return }
        $saved = Save-BakeReminder $s.Tag $result.Bake $result.Due
        if (-not $saved) { return }
        & $load $saved
        $heading.Text = '预设 / 固定时长 · 提醒已保存'
    }.GetNewClosure())
    $new.Add_Click({ param($s, $e) & $load $null; [void]$sample.Focus() }.GetNewClosure())
    $view.Add_Click({ param($s, $e) if ($ok.Tag) { Show-BoundTodo $ok.Tag } }.GetNewClosure())
    $script:Ui.BakeFixedLoad = $load; $script:Ui.BakeFixedSample = $sample
    & $load $null
}
function Save-BakeReminder($Task, $Bake, [datetimeoffset]$Due) {
    $isNew = ($null -eq $Task)
    $before = $script:State.tasks
    if ($isNew) {
        $t = New-WbTask -Title ('取样：' + $Bake.sample) -Due $Due -Kind 'Bake' -Bake $Bake
        $script:State.tasks = @($script:State.tasks) + @($t)
    }
    else {
        $original = @{ title = $Task.title; bake = $Task.bake; due = $Task.due }
        $Task.title = '取样：' + $Bake.sample; $Task.bake = $Bake; $Task.due = $Due.ToString('o')
    }
    try { Save-WbState $script:StateDir $script:State }
    catch {
        if ($isNew) { $script:State.tasks = $before }
        else { foreach ($key in $original.Keys) { $Task[$key] = $original[$key] } }
        [void][System.Windows.Forms.MessageBox]::Show($script:Form, ('提醒保存失败：' + $_.Exception.Message), '个人工作台')
        return
    }
    if ($Due -le [datetimeoffset]::Now) { [void][System.Windows.Forms.MessageBox]::Show('取样时间已过，该待办已列入逾期。', '个人工作台') }
    if ($isNew) { Set-TodoFilter 'All'; Select-TodoRow $t } else { Update-Todo }
    Update-Overview
    if ($isNew) { return $t }
    return $Task
}

# ---------- NAND 计时 ----------
function Get-NandKey($T) { return (Get-WbBindingKey ([string]$T.Die) $T.Plan.Sha256 $T.Chain[0].Session.Path) }
function Find-BoundTask([string]$Key) {
    $match = $null
    foreach ($t in @($script:State.tasks)) {
        if ($t.kind -ne 'NandEta' -or $null -eq $t.binding) { continue }
        $segments = @($t.binding.segments)
        if (-not $segments.Count) { continue }
        $firstActive = $segments[0]
        foreach ($seg in $segments) { if ($seg.relation -eq 'NewSegment') { $firstActive = $seg } }
        $k = Get-WbBindingKey ([string]$t.binding.die) ([string]$t.binding.planHash) ([string]$firstActive.sessionPath)
        if ($k -ne $Key) { continue }
        if (-not $t.archived -and -not $t.done) { return $t }
        if (-not $match -or ($match.archived -and -not $t.archived)) { $match = $t }
    }
    return $match
}
function Update-NandBindActions($Timing = $script:Nand.Timing) {
    $u = $script:Ui
    $existing = $(if ($Timing) { Find-BoundTask (Get-NandKey $Timing) })
    $canCreate = $Timing -and $Timing.Complete -and $Timing.Eta
    $u.NBind.Text = $(if ($existing) { '查看待办' } else { '一键转待办' })
    $u.NBind.Enabled = [bool]($existing -or $canCreate)
    $u.NBindConfirm.Visible = -not $existing
    $u.NBindConfirm.Enabled = [bool](-not $existing -and $canCreate)
}
function Clear-NandResultView {
    $script:Nand.Timing = $null
    Set-GridRows $script:Ui.NandGrid @()
    $script:Ui.NDetail.Text = ''
    Update-NandBindActions
}
function Get-NandResultForSegment([int]$Index) {
    if ($Index -lt 0 -or $Index -ge $script:Nand.Segments.Count) { return $null }
    $chainId = $script:Nand.Segments[$Index].ChainId
    foreach ($r in @($script:Nand.Results)) { if ($r.ChainId -eq $chainId) { return $r } }
    return $null
}
function Update-NandSegments {
    $lb = $script:Ui.NandList
    $lb.Items.Clear()
    for ($i = 0; $i -lt $script:Nand.Segments.Count; $i++) {
        $s = $script:Nand.Segments[$i]
        $name = [System.IO.Path]::GetFileName($s.SessionPath)
        $r = Get-NandResultForSegment $i
        if ($r -and $r.Error) { $text = '[{0}] {1}  ·  计算失败：{2}' -f ($i + 1), $name, $r.Error }
        elseif ($r -and $r.Timing) {
            $t = $r.Timing
            $status = Get-PlanStatusText $t
            if ($t.Eta) { $status += ' · ' + (Format-WbTime $t.Eta -Seconds) }
            $latestPath = $t.Chain[$t.Chain.Count - 1].Session.Path
            if ($s.SessionPath -ne $latestPath) {
                $text = '[{0}] {1}  ·  Die {2}  ·  前段日志，预计结束见 {3}' -f ($i + 1), $name, $t.Die, $t.LatestSessionName
            } else {
                $text = '[{0}] {1}  ·  Die {2}  ·  {3}  ·  {4}' -f ($i + 1), $name, $t.Die, $t.Plan.Name, $status
            }
        }
        else {
            $tag = $(if ($s.Relation -eq 'NewSegment') { '新脚本段' } else { '独立 session / 续跑起点' })
            if ($s.Json) { $tag += '（另有 JSON）' }
            $text = '[{0}] {1}  ·  {2}' -f ($i + 1), $name, $tag
        }
        [void]$lb.Items.Add($text)
    }
}
function Update-NandResultSummary {
    $u = $script:Ui
    $results = @($script:Nand.Results)
    $timings = @($results | Where-Object { $_.Timing } | ForEach-Object { $_.Timing })
    if ($timings.Count -eq 0) {
        $u.NDie.Text = '—'; $u.NFlow.Text = '—'; $u.NObs.Text = '—'; $u.NLast.Text = '—'
        return
    }
    $dies = @($timings | ForEach-Object { $_.Die } | Select-Object -Unique)
    $flows = @($timings | ForEach-Object { $_.FlowName } | Select-Object -Unique)
    $u.NDie.Text = $(if ($dies.Count -eq 1) { [string]$dies[0] } else { "$($dies.Count) 个 Die" })
    $u.NFlow.Text = $(if ($flows.Count -eq 1) { [string]$flows[0] } else { "$($flows.Count) 种流程" })
    $observed = 0.0; foreach ($t in $timings) { $observed += $t.ObservedSeconds }
    $u.NObs.Text = Format-WbDuration $observed
    $last = $null; foreach ($t in $timings) { if ($t.LastEventTime -and ($null -eq $last -or $t.LastEventTime -gt $last)) { $last = $t.LastEventTime } }
    $u.NLast.Text = $(if ($last) { Format-WbTime $last -Seconds } else { '—' })
    $complete = @($timings | Where-Object { $_.Complete }).Count
    $errors = @($results | Where-Object { $_.Error }).Count
    $u.NStatus.Text = "已计算 $($timings.Count) 条结果（共 $($script:Nand.Segments.Count) 个 session）：$complete 条有完整 ETA，$errors 条失败；点击上方 session 查看明细"
    $u.NStatus.ForeColor = $(if ($errors -eq 0 -and $complete -eq $results.Count) { $script:Col.Accent } else { $script:Col.Orange })
}
function Update-NandView {
    $t = $script:Nand.Timing
    if ($null -eq $t) { return }
    $u = $script:Ui
    $rows = @()
    foreach ($st in $t.Stages) {
        $kindText = '单次'; if ($st.Kind -eq 'Cycle') { $kindText = '循环' }
        $doneText = ''
        if ($st.Kind -eq 'Cycle') {
            $progressText = $(if ($st.Segments -eq 0) { '0' } else { [string]$st.Progress })
            $doneText = "$progressText / $([int]$st.Duplication)"
        }
        $obsText = '—'
        if ($null -ne $st.ObservedFirst) { $obsText = (Format-WbTime $st.ObservedFirst -Seconds) + ' ~ ' + (Format-WbTime $st.ObservedLast -Seconds) }
        $estText = ''
        if ($script:Nand.Estimates.ContainsKey($st.Key)) { $estText = [string]$script:Nand.Estimates[$st.Key] }
        $rows += ,@(@($st.Index, ($st.Key + '  (' + $st.Folder + ')'), $kindText, $doneText, $obsText, (Format-WbDuration $st.ObservedSeconds), (Format-WbDuration $st.RemainingSeconds), (Get-StageStatusText $st.Status), $estText), $st)
    }
    Set-GridRows $script:Ui.NandGrid $rows
    $estCol = 8
    for ($i = 0; $i -lt $script:Ui.NandGrid.Rows.Count; $i++) {
        $st = $script:Ui.NandGrid.Rows[$i].Tag
        $can = ($st.Kind -eq 'Once' -and ($st.Status -eq 'Unknown' -or $st.Status -eq 'UserEstimate'))
        $script:Ui.NandGrid.Rows[$i].Cells[$estCol].ReadOnly = (-not $can)
    }
    Update-NandBindActions
    $u.NHint.Text = '「预计(分)」列可为未知的单次阶段填写预计时长；循环速率只取自本 Die 的实测检查点。'
    Update-NandDetail
}
function Update-NandDetail {
    $t = $script:Nand.Timing
    if ($null -eq $t) { return }
    $g = $script:Ui.NandGrid
    $st = $null
    if ($g.SelectedCells.Count -gt 0) { $st = $g.Rows[$g.SelectedCells[0].RowIndex].Tag }
    $sb = New-Object System.Text.StringBuilder
    if ($null -ne $st) {
        [void]$sb.AppendLine("阶段 $($st.Index)：$($st.Key)（$($st.Folder)）  ——  $(Get-StageStatusText $st.Status)")
        if ($st.Matched -eq 'folder') { [void]$sb.AppendLine('匹配方式：日志中没有该步骤键，按唯一的 folder 名称匹配') }
        if ($st.Kind -eq 'Cycle') {
            if ($st.Segments -eq 0) {
                [void]$sb.AppendLine("循环阶段：duplication = $([int]$st.Duplication) 次/Block，delay = $($st.DelayMs) ms，JSON 计划使用 $($st.N) 个 Block")
                [void]$sb.AppendLine("本阶段尚未开始：目标 $([int]$st.Duplication) 次/Block，剩余时间按 JSON 中的 Block 数估算")
            }
            else {
                [void]$sb.AppendLine("循环阶段：duplication = $([int]$st.Duplication) 次/Block，delay = $($st.DelayMs) ms，日志中观测到 $($st.N) 个 Block")
                [void]$sb.AppendLine("本阶段已完成：$($st.Progress) 次 / 目标 $([int]$st.Duplication) 次（各 Block 进度 $($st.Progress) ~ $($st.ProgressMax)）")
            }
            if ($null -ne $st.Evidence) {
                $ev = $st.Evidence
                [void]$sb.AppendLine("测速检查点：cycle $($ev.FromCycle) @ $(Format-WbTime $ev.FromTime -Seconds) → cycle $($ev.ToCycle) @ $(Format-WbTime $ev.ToTime -Seconds)，共 $($ev.DeltaCycles) 轮、$([int]$ev.DeltaSeconds) 秒")
            }
            if ($null -ne $st.RateSeconds) {
                [void]$sb.AppendLine(("速率：每 Block 每轮 {0:N3} 秒（{1}）" -f $st.RateSeconds, $st.RateSource))
                [void]$sb.AppendLine("剩余 = 剩余轮数 × (Block 数 × 速率 + delay) = $(Format-WbDuration $st.RemainingSeconds)")
            }
        }
        if ($null -ne $st.ObservedFirst) {
            [void]$sb.AppendLine("已观测：$(Format-WbTime $st.ObservedFirst -Seconds) ~ $(Format-WbTime $st.ObservedLast -Seconds)，计 $(Format-WbDuration $st.ObservedSeconds)")
        }
        if ($st.Status -eq 'Estimated' -and $st.Kind -eq 'Once') { [void]$sb.AppendLine("依据：$($st.RateSource)，剩余 $(Format-WbDuration $st.RemainingSeconds)") }
        if ($st.Status -eq 'UserEstimate') { [void]$sb.AppendLine("依据：用户填写的预计时长，剩余 $(Format-WbDuration $st.RemainingSeconds)") }
        if ($st.Note) { [void]$sb.AppendLine("说明：$($st.Note)") }
    }
    $historyText = $(if ($t.PreviousSegments.Count -gt 0) { "，另有 $($t.PreviousSegments.Count) 个旧段作参考" } else { '' })
    [void]$sb.AppendLine("时间基准：$($t.LatestSessionName) 的最后记录 $(Format-WbTime $t.LastEventTime -Seconds)；$(Get-PlanStatusText $t)")
    [void]$sb.AppendLine("--- 当前结果：流程 $($t.FlowName)，Die $($t.Die)，项目 $($t.Plan.Name)，当前脚本 session $($t.Chain.Count) 个$historyText，当前脚本有效观测 $(Format-WbDuration $t.ObservedSeconds)（首末跨度 $(Format-WbDuration $t.WallSeconds)）")
    foreach ($gp in @($t.Gaps)) {
        if ($gp.Seconds -gt 1800) { [void]$sb.AppendLine("空档：$($gp.From) → $($gp.To) 之间 $(Format-WbDuration $gp.Seconds) 未计入机台耗时") }
    }
    if ($t.ExternalWaitSeconds -gt 0) { [void]$sb.AppendLine("已计入用户填写的计划外等待 $(Format-WbDuration $t.ExternalWaitSeconds)，不计入机台观测") }
    foreach ($d in @($t.Diagnostics)) { [void]$sb.AppendLine("提示：$d") }
    if ($t.Evidence) { [void]$sb.AppendLine("完成依据：$($t.Evidence)") }
    $script:Ui.NDetail.Text = $sb.ToString().TrimEnd()
}
function Invoke-NandRecalc {
    $n = $script:Nand
    $button = $script:Ui.NRecalc
    if ($button) { $button.Enabled = $false; $button.Refresh() }
    Update-NandBindActions -Timing $null
    $script:Form.UseWaitCursor = $true
    $script:Ui.NStatus.Text = '正在读取全部 session 并分别计算，大文件请稍候…'
    $script:Ui.NStatus.ForeColor = $script:Col.Gray
    $script:Ui.NStatus.Refresh()
    try {
        if ($n.Segments.Count -eq 0) { throw '请先选择 session 日志。' }
        $json = $script:Ui.NJson.Text.Trim()
        if (-not $json) { throw '请选择测试 JSON。' }
        $ext = 0.0
        $extText = $script:Ui.NExt.Text.Trim()
        if ($extText -and (-not [double]::TryParse($extText, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$ext) -or $ext -lt 0)) { throw '计划外等待必须是不小于 0 的分钟数。' }

        $plan = New-WbPlan $json
        $plans = @{ [System.IO.Path]::GetFullPath($json) = $plan }
        $getPlan = {
            param([string]$Path)
            $full = [System.IO.Path]::GetFullPath($Path)
            if (-not $plans.ContainsKey($full)) { $plans[$full] = New-WbPlan $full }
            return $plans[$full]
        }
        $groups = [ordered]@{}
        for ($i = 0; $i -lt $n.Segments.Count; $i++) {
            $s = $n.Segments[$i]
            if (-not $s.ChainId) { $s.ChainId = [guid]::NewGuid().ToString('N') }
            $session = Read-WbSession $s.SessionPath
            if (-not $groups.Contains($s.ChainId)) { $groups[$s.ChainId] = New-Object System.Collections.ArrayList }
            $group = $groups[$s.ChainId]
            $prev = $(if ($group.Count -gt 0) { $group[$group.Count - 1] } else { $null })
            $relation = $s.Relation; $explicitPlan = $null; $planError = $null
            if ($s.Json) { $explicitPlan = & $getPlan $s.Json }
            $resolved = $explicitPlan
            if (-not $resolved) {
                $searchFrom = $(if ($prev) { $prev.BasePlan.Path } else { $plan.Path })
                $localPath = Find-WbSessionPlanPath $session $searchFrom
                if (-not $localPath -and $searchFrom -ne $plan.Path) { $localPath = Find-WbSessionPlanPath $session $plan.Path }
                if ($localPath) { $resolved = & $getPlan $localPath }
            }
            if ($prev -and -not $resolved -and $session.Script -and $session.Script -ne $prev.Session.Script -and
                [System.IO.Path]::GetFileName($session.Script) -ne $prev.BasePlan.Name) {
                $planError = "$($session.Name) 使用的 JSON 找不到：$([System.IO.Path]::GetFileName($session.Script))。请将它放到所选 JSON 的目录，或以「新脚本段」追加并指定本段 JSON。"
            }
            if ($relation -eq 'NewSegment' -and -not $resolved) { $planError = "$($session.Name) 缺少本段 JSON，请指定后重新计算。" }
            if ($prev -and $resolved -and $resolved.Sha256 -ne $prev.BasePlan.Sha256) { $relation = 'NewSegment' }
            $basePlan = $(if ($resolved) { $resolved } elseif ($prev) { $prev.BasePlan } else { $plan })
            $segmentPlan = $(if ($relation -eq 'NewSegment') { $resolved } else { $explicitPlan })
            [void]$group.Add(@{ Session = $session; Relation = $relation; Plan = $segmentPlan; BasePlan = $basePlan; PlanError = $planError })
        }
        $results = New-Object System.Collections.ArrayList
        $now = [datetime]::Now
        if ($groups.Count -eq 1) {
            $chainId = @($groups.Keys)[0]; $segs = @($groups[$chainId])
            try {
                $timing = Get-WbTiming -Plan $segs[0].BasePlan -Segments $segs -Now $now -Estimates $n.Estimates -ExternalWaitMinutes $ext
                [void]$results.Add(@{ ChainId = $chainId; Timing = $timing; Error = $null })
            }
            catch { [void]$results.Add(@{ ChainId = $chainId; Timing = $null; Error = $_.Exception.Message }) }
        }
        else {
            # 独立 session 的解析与计时只读共享输入，放入 RunspacePool 并行；UI 只等待最慢的一条，而不是逐条累加。
            $pool = [runspacefactory]::CreateRunspacePool(1, [math]::Min(4, $groups.Count))
            $pool.Open()
            $jobs = New-Object System.Collections.ArrayList
            $timingCode = {
                param($AppDir, $BasePlan, $Segments, $Now, $Estimates, $ExternalWait)
                . (Join-Path $AppDir 'NandParser.ps1')
                . (Join-Path $AppDir 'NandTiming.ps1')
                Get-WbTiming -Plan $BasePlan -Segments $Segments -Now $Now -Estimates $Estimates -ExternalWaitMinutes $ExternalWait
            }.ToString()
            try {
                foreach ($chainId in @($groups.Keys)) {
                    $segs = @($groups[$chainId])
                    $ps = [powershell]::Create(); $ps.RunspacePool = $pool
                    [void]$ps.AddScript($timingCode).AddArgument($script:AppDir).AddArgument($segs[0].BasePlan).AddArgument($segs).AddArgument($now).AddArgument($n.Estimates).AddArgument($ext)
                    [void]$jobs.Add(@{ ChainId = $chainId; Ps = $ps; Async = $ps.BeginInvoke() })
                }
                foreach ($job in $jobs) {
                    try {
                        $output = $job.Ps.EndInvoke($job.Async)
                        [void]$results.Add(@{ ChainId = $job.ChainId; Timing = $output[0]; Error = $null })
                    }
                    catch { [void]$results.Add(@{ ChainId = $job.ChainId; Timing = $null; Error = $_.Exception.Message }) }
                    finally { $job.Ps.Dispose() }
                }
            }
            finally { $pool.Close(); $pool.Dispose() }
        }
        $n.Plan = $plan
        $n.Results = @($results)
        $selected = $script:Ui.NandList.SelectedIndex
        if ($selected -lt 0 -or $selected -ge $n.Segments.Count) { $selected = 0 }
        $script:Nand.UpdatingList = $true
        try { Update-NandSegments; $script:Ui.NandList.SelectedIndex = $selected } finally { $script:Nand.UpdatingList = $false }
        $selectedResult = Get-NandResultForSegment $selected
        $n.Timing = $(if ($selectedResult) { $selectedResult.Timing } else { $null })
        Update-NandResultSummary
        if ($n.Timing) { Update-NandView }
        else {
            Clear-NandResultView
            $script:Ui.NDetail.Text = $(if ($selectedResult -and $selectedResult.Error) { '当前 session 计算失败：' + $selectedResult.Error } else { '' })
        }
    }
    catch {
        $n.Timing = $null; $n.Results = @()
        Update-NandSegments; Update-NandResultSummary
        $script:Ui.NStatus.Text = '无法计算：' + $_.Exception.Message
        $script:Ui.NStatus.ForeColor = $script:Col.Red
        Clear-NandResultView
    }
    finally {
        $script:Form.UseWaitCursor = $false
        if ($button) { $button.Enabled = $true }
    }
}
function Add-NandSessions([string[]]$Paths, [string]$Relation, [string]$Json, [string]$ChainId = '') {
    foreach ($p in $Paths) {
        $id = $(if ($ChainId) { $ChainId } else { [guid]::NewGuid().ToString('N') })
        $script:Nand.Segments = @($script:Nand.Segments) + @(@{ SessionPath = $p; Relation = $Relation; Json = $Json; ChainId = $id })
    }
    $script:Nand.Results = @(); $script:Nand.Timing = $null
    Update-NandSegments; Update-NandResultSummary
    Clear-NandResultView
    $script:Ui.NStatus.Text = "已选择 $($script:Nand.Segments.Count) 个 session，点击「重新计算」生成全部结果。"
    if ($Paths.Count -gt 0) {
        $first = (Read-WbSession $Paths[0]).Script
        if ($first -and [System.IO.File]::Exists($first) -and -not $script:Ui.NJson.Text.Trim()) { $script:Ui.NJson.Text = $first }
    }
}
function Build-Nand($Page) {
    $u = $script:Ui
    $root = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 1; RowCount = 8; Margin = (Pad 0) }
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 64)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 164)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 112)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 34)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent', 60)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 30)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent', 40)))
    $root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 48)))
    $Page.Controls.Add($root)
    $root.Controls.Add((New-PageHeader 'NAND 计时' '导入日志与测试脚本，查看实测进度、剩余时间和预计结束时间'), 0, 0)

    $inputs = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 4; RowCount = 4; BackColor = $script:Col.White; Margin = (New-Object System.Windows.Forms.Padding(0, 0, 0, 12)); Padding = (New-Object System.Windows.Forms.Padding(12, 6, 12, 6)) }
    $inputs.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 124)))
    $inputs.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 100)))
    $inputs.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 132)))
    $inputs.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 132)))
    foreach ($h in 38, 38, 38, 38) { $inputs.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', $h))) }
    $lbl = New-Lbl 'session 日志' 0 0 110; $lbl.Dock = 'Fill'; $lbl.TextAlign = 'MiddleLeft'; $inputs.Controls.Add($lbl, 0, 0)
    $lb = New-Ctl System.Windows.Forms.ListBox @{ Dock = 'Fill'; HorizontalScrollbar = $true; IntegralHeight = $false; Margin = (Pad 4); BorderStyle = 'FixedSingle' }
    $inputs.Controls.Add($lb, 1, 0); $inputs.SetRowSpan($lb, 2); $u.NandList = $lb
    $lb.Add_SelectedIndexChanged({
            param($s, $e)
            if ($script:Nand.UpdatingList) { return }
            $r = Get-NandResultForSegment $s.SelectedIndex
            if ($r -and $r.Timing) { $script:Nand.Timing = $r.Timing; Update-NandView }
            else {
                Clear-NandResultView
                if ($r -and $r.Error) { $script:Ui.NDetail.Text = '当前 session 计算失败：' + $r.Error }
            }
        })
    $b1 = New-Btn '选择 session…' 0 0 124
    $b1.Add_Click({
            param($s, $e)
            $d = New-Object System.Windows.Forms.OpenFileDialog
            $d.Filter = 'session 日志|session*.dat|所有文件|*.*'; $d.Multiselect = $true; $d.Title = '选择 session 日志（可多选，每个独立计算）'
            $lastDir = [string]$script:State.settings.lastSessionDir
            if ($lastDir -and [System.IO.Directory]::Exists($lastDir)) { $d.InitialDirectory = $lastDir }
            elseif ($script:State.settings.logRoot -and [System.IO.Directory]::Exists([string]$script:State.settings.logRoot)) { $d.InitialDirectory = [string]$script:State.settings.logRoot }
            if ($d.ShowDialog($script:Form) -ne 'OK') { return }
            $script:State.settings.lastSessionDir = [System.IO.Path]::GetDirectoryName($d.FileNames[0]); Save-State
            $script:Nand.Segments = @(); Add-NandSessions $d.FileNames 'Continue' ''
        })
    $b2 = New-Btn '追加续跑段…' 0 0 124; $b2.Add_Click({ param($s, $e) Add-ResumeSegment })
    $b3 = New-Btn '移除选中' 0 0 124
    $b3.Add_Click({
            param($s, $e)
            $i = $script:Ui.NandList.SelectedIndex
            if ($i -ge 0) {
                $keep = @()
                for ($k = 0; $k -lt $script:Nand.Segments.Count; $k++) { if ($k -ne $i) { $keep += $script:Nand.Segments[$k] } }
                $script:Nand.Segments = $keep; $script:Nand.Results = @(); Update-NandSegments; Update-NandResultSummary; Clear-NandResultView
            }
        })
    $b4 = New-Btn '清空' 0 0 124
    $b4.Add_Click({ param($s, $e) $script:Nand.Segments = @(); $script:Nand.Timing = $null; $script:Nand.Results = @(); $script:Nand.Estimates = @{}; $script:Ui.NJson.Text = ''; $script:Ui.NExt.Text = ''; Update-NandSegments; Update-NandResultSummary; Clear-NandResultView; $script:Ui.NStatus.Text = '请选择 session 日志和测试 JSON，然后点击「重新计算」。' })
    $inputs.Controls.Add($b1, 2, 0); $inputs.Controls.Add($b2, 3, 0); $inputs.Controls.Add($b3, 2, 1); $inputs.Controls.Add($b4, 3, 1)
    foreach ($b in $b1, $b2, $b3, $b4) { $b.Dock = 'Fill' }

    $lbl = New-Lbl '测试 JSON' 0 0 110; $lbl.Dock = 'Fill'; $lbl.TextAlign = 'MiddleLeft'; $inputs.Controls.Add($lbl, 0, 2)
    $txtJson = New-Ctl System.Windows.Forms.TextBox @{ Dock = 'Fill'; ReadOnly = $true; Margin = (Pad 4) }
    $inputs.Controls.Add($txtJson, 1, 2); $u.NJson = $txtJson
    $b5 = New-Btn '浏览…' 0 0 124; $b5.Dock = 'Fill'
    $b5.Add_Click({
            param($s, $e)
            $p = Pick-File '测试 JSON|*.json|所有文件|*.*' $script:Ui.NJson.Text ([string]$script:State.settings.lastJsonDir)
            if ($p) { $script:Ui.NJson.Text = $p; $script:State.settings.lastJsonDir = [System.IO.Path]::GetDirectoryName($p); Save-State }
        })
    $inputs.Controls.Add($b5, 2, 2)
    $flow = New-Lbl '' 0 0 110 $script:Col.Gray; $flow.Dock = 'Fill'; $flow.TextAlign = 'MiddleCenter'; $inputs.Controls.Add($flow, 3, 2)
    $lbl = New-Lbl '计划外等待' 0 0 118 $script:Col.Gray; $lbl.Dock = 'Fill'; $lbl.TextAlign = 'MiddleLeft'; $inputs.Controls.Add($lbl, 0, 3)
    $wait = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 2; Margin = (Pad 0) }
    $wait.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 88)))
    $wait.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 100)))
    $ext = New-Ctl System.Windows.Forms.TextBox @{ Dock = 'Fill'; Margin = (Pad 4) }
    $wait.Controls.Add($ext, 0, 0); $u.NExt = $ext
    $hint = New-Lbl '单位：分钟；如外部 Bake、换温，不计入机台有效观测' 0 0 400 $script:Col.Gray; $hint.Dock = 'Fill'; $hint.TextAlign = 'MiddleLeft'; $wait.Controls.Add($hint, 1, 0)
    $inputs.Controls.Add($wait, 1, 3); $inputs.SetColumnSpan($wait, 3)
    $root.Controls.Add($inputs, 0, 1)

    $box = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 4; RowCount = 3; BackColor = $script:Col.White; Margin = (New-Object System.Windows.Forms.Padding(0, 0, 0, 8)) }
    for ($i = 0; $i -lt 4; $i++) { $box.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 25))) }
    $box.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 26)))
    $box.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 40)))
    $box.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent', 100)))
    $caps = @('Die', '流程', '机台有效观测', '最后记录')
    for ($i = 0; $i -lt 4; $i++) { $l = New-Lbl $caps[$i] 0 0 160 $script:Col.Gray; $l.Dock = 'Fill'; $l.Margin = (New-Object System.Windows.Forms.Padding(14, 4, 14, 0)); $box.Controls.Add($l, $i, 0) }
    $u.NDie = New-Lbl '—' 0 0 160; $u.NFlow = New-Lbl '—' 0 0 160; $u.NObs = New-Lbl '—' 0 0 160; $u.NLast = New-Lbl '—' 0 0 160
    $vals = @($u.NDie, $u.NFlow, $u.NObs, $u.NLast)
    for ($i = 0; $i -lt 4; $i++) { $l = $vals[$i]; $l.Font = $script:FontTitle; $l.Dock = 'Fill'; $l.Margin = (New-Object System.Windows.Forms.Padding(14, 0, 14, 0)); $box.Controls.Add($l, $i, 1) }
    $u.NStatus = New-Lbl '请选择 session 日志和测试 JSON，然后点击「重新计算」。' 0 0 700 $script:Col.Gray
    $u.NStatus.Dock = 'Fill'; $u.NStatus.Margin = (New-Object System.Windows.Forms.Padding(14, 0, 14, 4)); $box.Controls.Add($u.NStatus, 0, 2); $box.SetColumnSpan($u.NStatus, 4)
    $root.Controls.Add($box, 0, 2)

    $root.Controls.Add((New-SectionLabel '阶段  ·  按脚本顺序，选中一行查看计算依据'), 0, 3)
    $g = New-Grid @(@{ Name = '#'; Width = 30 }, @{ Name = '阶段'; Width = 260 }, @{ Name = '类型'; Width = 50 }, @{ Name = '完成 / 目标'; Width = 100 }, @{ Name = '观测起止'; Width = 150 }, @{ Name = '已观测'; Width = 92 }, @{ Name = '剩余'; Width = 92 }, @{ Name = '状态'; Width = 70 }, @{ Name = '预计(分)'; Width = 60; Edit = $true }) $true
    $g.Add_SelectionChanged({ param($s, $e) Update-NandDetail })
    $g.Add_CellEndEdit({
            param($s, $e)
            if ($e.ColumnIndex -ne 8 -or $e.RowIndex -lt 0) { return }
            $st = $s.Rows[$e.RowIndex].Tag
            $v = 0.0
            $raw = [string]$s.Rows[$e.RowIndex].Cells[8].Value
            if ($raw.Trim() -eq '') { $script:Nand.Estimates.Remove($st.Key) }
            elseif ([double]::TryParse($raw, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$v) -and $v -gt 0) { $script:Nand.Estimates[$st.Key] = $v }
            else { [System.Windows.Forms.MessageBox]::Show('请输入大于 0 的分钟数。', '个人工作台'); return }
            Post-Refresh { Invoke-NandRecalc }
        })
    $root.Controls.Add($g, 0, 4); $u.NandGrid = $g
    $root.Controls.Add((New-SectionLabel '依据与诊断'), 0, 5)
    $det = New-Ctl System.Windows.Forms.TextBox @{ Dock = 'Fill'; Multiline = $true; ReadOnly = $true; ScrollBars = 'Vertical'; BackColor = $script:Col.White; BorderStyle = 'FixedSingle'; Margin = (Pad 0) }
    $root.Controls.Add($det, 0, 6); $u.NDetail = $det
    $footer = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 2; Margin = (Pad 0) }
    $footer.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('AutoSize')))
    $footer.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 100)))
    $footerBtns = New-Ctl System.Windows.Forms.FlowLayoutPanel @{ Dock = 'Fill'; AutoSize = $true; WrapContents = $false; Margin = (Pad 0) }
    $b6 = New-Btn '重新计算' 0 0 104 $true; $u.NRecalc = $b6; $b6.Add_Click({ param($s, $e) Invoke-NandRecalc })
    $u.NBind = New-Btn '一键转待办' 0 0 120; $u.NBind.Enabled = $false
    $u.NBind.Add_Click({ param($s, $e) Bind-EtaTask })
    $u.NBindConfirm = New-Btn '确认并转待办…' 0 0 144; $u.NBindConfirm.Enabled = $false
    $u.NBindConfirm.Add_Click({ param($s, $e) Bind-EtaTask -ConfirmOptions })
    $footerBtns.Controls.Add($b6); $footerBtns.Controls.Add($u.NBind); $footerBtns.Controls.Add($u.NBindConfirm)
    $footer.Controls.Add($footerBtns, 0, 0)
    $u.NHint = New-Lbl '' 0 0 500 $script:Col.Gray; $u.NHint.Dock = 'Fill'; $u.NHint.TextAlign = 'MiddleLeft'
    $footer.Controls.Add($u.NHint, 1, 0)
    $root.Controls.Add($footer, 0, 7)
    foreach ($inputBox in $txtJson, $ext) {
        $inputBox.Add_TextChanged({
                param($s, $e)
                if (-not $script:Nand.Results.Count) { return }
                $script:Nand.Results = @()
                Clear-NandResultView
                Update-NandSegments; Update-NandResultSummary
                $script:Ui.NStatus.Text = '输入已更改，点击「重新计算」更新结果。'
            })
    }
}
function Select-ResumeFile($Button) {
    $target = $Button.Tag
    $settings = $script:State['settings']
    $p = Pick-File $target.Filter $target.TextBox.Text ([string]$settings[$target.DirectoryKey])
    if ($p) {
        $target.TextBox.Text = $p
        $settings[$target.DirectoryKey] = [System.IO.Path]::GetDirectoryName($p)
        Save-State
    }
}
function Add-ResumeSegment {
    $f = New-Dlg '追加续跑段' 640 250
    $sess = New-Ctl System.Windows.Forms.TextBox @{ Size = (Sz 408 24); ReadOnly = $true }
    $json = New-Ctl System.Windows.Forms.TextBox @{ Size = (Sz 408 24); ReadOnly = $true }
    $rel = New-Ctl System.Windows.Forms.ComboBox @{ DropDownStyle = 'DropDownList'; Size = (Sz 470 24) }
    [void]$rel.Items.Add('继续原计划（cycle 延续累计，按原计划目标扣除已完成量）')
    [void]$rel.Items.Add('新脚本段（本段 JSON 的 duplication 就是本段目标，不再扣减前段）')
    $rel.SelectedIndex = 0
    Add-DlgRow $f 'session 文件' $sess 20
    Add-DlgRow $f '本段 JSON' $json 58
    Add-DlgRow $f '与前面日志的关系' $rel 96
    $resumeHint = New-Lbl '换用按剩余次数编写的 JSON 时请选择「新脚本段」；前段不扣减本段目标，可提供同类单次步骤的耗时参考。' 16 146 600 $script:Col.Gray
    $resumeHint.Height = 42; $resumeHint.AutoEllipsis = $false; $f.Controls.Add($resumeHint)
    $ok = Add-DlgButtons $f 640 250 '追加'
    $bs = New-Btn '浏览…' 548 20 70
    $bs.Tag = @{ TextBox = $sess; Filter = 'session 日志|session*.dat|所有文件|*.*'; DirectoryKey = 'lastSessionDir' }
    $bs.Add_Click({ param($s, $e) Select-ResumeFile $s })
    $f.Controls.Add($bs)
    $bj = New-Btn '浏览…' 548 58 70
    $bj.Tag = @{ TextBox = $json; Filter = '测试 JSON|*.json|所有文件|*.*'; DirectoryKey = 'lastJsonDir' }
    $bj.Add_Click({ param($s, $e) Select-ResumeFile $s })
    $f.Controls.Add($bj)
    $ok.Add_Click({
            param($s, $e)
            if (-not $sess.Text -or -not [System.IO.File]::Exists($sess.Text)) { [System.Windows.Forms.MessageBox]::Show('请选择存在的 session 文件。', '个人工作台'); return }
            $isSeg = ($rel.SelectedIndex -eq 1)
            if ($isSeg -and -not $json.Text) { [System.Windows.Forms.MessageBox]::Show('新脚本段需要选择本段的 JSON。', '个人工作台'); return }
            $s.Parent.Tag = @{ SessionPath = $sess.Text; Json = $(if ($isSeg) { $json.Text } else { '' }); Relation = $(if ($isSeg) { 'NewSegment' } else { 'Continue' }) }
            $s.Parent.DialogResult = 'OK'
        }.GetNewClosure())
    if ($f.ShowDialog($script:Form) -ne 'OK') { return }
    $r = $f.Tag
    if ($script:Nand.Segments.Count -eq 0) {
        # 这是第一段：按原计划处理，JSON 优先取日志头指向的脚本
        $script:Nand.Segments = @(@{ SessionPath = $r.SessionPath; Relation = 'Continue'; Json = '' })
        if (-not $script:Ui.NJson.Text) {
            $sc = (Read-WbSession $r.SessionPath).Script
            if ($sc -and [System.IO.File]::Exists($sc)) { $script:Ui.NJson.Text = $sc } elseif ($r.Json) { $script:Ui.NJson.Text = $r.Json }
        }
    }
    else {
        $selected = $script:Ui.NandList.SelectedIndex
        if ($selected -lt 0) { $selected = $script:Nand.Segments.Count - 1 }
        $chainId = $script:Nand.Segments[$selected].ChainId
        if (-not $chainId) { $chainId = [guid]::NewGuid().ToString('N'); $script:Nand.Segments[$selected].ChainId = $chainId }
        Add-NandSessions @($r.SessionPath) $r.Relation $r.Json $chainId
        $script:Ui.NandList.SelectedIndex = $script:Nand.Segments.Count - 1
        if ([System.IO.File]::Exists($script:Ui.NJson.Text.Trim())) { Invoke-NandRecalc }
        return
    }
    Update-NandSegments
}
function Show-BoundTodo($Task) {
    Show-Page 'Todo'
    Set-TodoFilter 'All'
    if ($Task.archived) { $script:ShowArchive = $true; Update-Todo }
    Select-TodoRow $Task
}
function Get-EtaTaskOptions($t, [string]$DefaultTitle) {
    $f = New-Dlg '确认并转待办' 560 280
    $title = New-Ctl System.Windows.Forms.TextBox @{ Size = (Sz 400 24); Text = $DefaultTitle }
    $chk = New-Ctl System.Windows.Forms.CheckBox @{ Text = '工作台打开时每 30 分钟检查日志，有新 session 且能重算时自动更新截止时间'; Size = (Sz 500 48); Location = (Pt 16 110); Checked = $true }
    Add-DlgRow $f '标题' $title 20
    $etaInfo = New-Lbl "截止时间：$(Format-WbTime $t.Eta -Seconds)    最近检查点：$(Format-WbTime $t.LastEventTime -Seconds)" 16 52 520
    $etaInfo.Height = 44; $etaInfo.AutoEllipsis = $false; $f.Controls.Add($etaInfo)
    $f.Controls.Add((New-Lbl '没有新 session、日志残缺或无法完整重算时，截止时间保持不变。' 16 166 520 $script:Col.Gray))
    $f.Controls.Add($chk)
    $ok = Add-DlgButtons $f 560 280 '创建'
    $ok.Add_Click({
            param($s, $e)
            if ($title.Text.Trim() -eq '') { [System.Windows.Forms.MessageBox]::Show('请填写标题。', '个人工作台'); return }
            $s.Parent.Tag = @{ Title = $title.Text.Trim(); AutoSync = $chk.Checked }
            $s.Parent.DialogResult = 'OK'
        }.GetNewClosure())
    try { if ($f.ShowDialog($script:Form) -eq 'OK') { return $f.Tag } }
    finally { $f.Dispose() }
}
function Bind-EtaTask([switch]$ConfirmOptions) {
    $t = $script:Nand.Timing
    if ($null -eq $t) { return }
    $existing = Find-BoundTask (Get-NandKey $t)
    if ($existing) { Update-NandBindActions; Show-BoundTodo $existing; return }
    if (-not $t.Complete -or -not $t.Eta) { return }
    $title = "Die$($t.Die) $($t.FlowName)（$($t.Plan.Name)）"
    $autoSync = $true
    if ($ConfirmOptions) {
        $options = Get-EtaTaskOptions $t $title
        if (-not $options) { return }
        $title = $options.Title; $autoSync = $options.AutoSync
    }
    $segs = @()
    foreach ($s in (@($t.PreviousSegments) + @($t.Chain))) {
        $json = $(if ($s.Plan) { $s.Plan.Path } elseif ($segs.Count -eq 0 -and $s.BasePlan) { $s.BasePlan.Path } else { '' })
        $segs += @{ sessionPath = $s.Session.Path; relation = $s.Relation; json = $json }
    }
    $scriptText = [string]$t.Chain[0].Session.Script
    if (-not $scriptText) { $scriptText = $t.Plan.Path }
    $binding = @{ die = [string]$t.Die; script = $scriptText; planPath = $t.Plan.Path; planHash = $t.Plan.Sha256; segments = $segs; lastEventTime = $t.LastEventTime.ToString('o'); eta = $null; pending = $null; pendingSession = $null }
    $task = New-WbTask -Title $title -Due ([datetimeoffset]$t.Eta) -Kind 'NandEta' -Binding $binding -AutoSync $autoSync
    $previousTasks = $script:State.tasks
    $script:State.tasks = @($previousTasks) + @($task)
    try { Save-WbState $script:StateDir $script:State }
    catch {
        $script:State.tasks = $previousTasks
        [void][System.Windows.Forms.MessageBox]::Show($script:Form, ('待办保存失败：' + $_.Exception.Message), '个人工作台')
        return
    }
    Update-NandBindActions; Update-Overview
    Show-BoundTodo $task
}
function Open-Binding($Task) {
    $b = $Task.binding
    $script:Nand.Segments = @(); $script:Nand.Timing = $null; $script:Nand.Results = @(); $script:Nand.Estimates = @{}; $script:Ui.NExt.Text = ''
    $chainId = [guid]::NewGuid().ToString('N')
    foreach ($s in @($b.segments)) { $script:Nand.Segments += @{ SessionPath = [string]$s.sessionPath; Relation = [string]$s.relation; Json = [string]$s.json; ChainId = $chainId } }
    $script:Ui.NJson.Text = [string]$b.planPath
    Update-NandSegments
    Show-Page 'Nand'
    Invoke-NandRecalc
}

# ---------- 设置 ----------
function Update-Settings {
    $script:Ui.SRoot.Text = [string]$script:State.settings.logRoot
    $last = '尚未检查'
    if ($script:State.lastSync) { $last = ([datetimeoffset]::Parse([string]$script:State.lastSync)).LocalDateTime.ToString('yyyy-MM-dd HH:mm') }
    $script:Ui.SLast.Text = $last
    $msgs = @($script:State.syncMessages)
    if ($msgs.Count -eq 0) { $script:Ui.SMsg.Text = '（暂无）' } else { $script:Ui.SMsg.Text = ($msgs -join "`r`n") }
    $root = [string]$script:State.settings.logRoot
    if ($root -and [System.IO.Directory]::Exists($root)) { $script:Ui.STest.Text = '目录可以访问'; $script:Ui.STest.ForeColor = $script:Col.Gray }
    elseif ($root) { $script:Ui.STest.Text = "无法访问：$root（已保留上次 ETA）"; $script:Ui.STest.ForeColor = $script:Col.Orange }
    else { $script:Ui.STest.Text = '尚未设置；只扫描该目录及其子目录中的 session*.dat。' }
    Update-StatusBar
}
function Build-Settings($Page) {
    $layout = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 1; RowCount = 8; Margin = (Pad 0) }
    $layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 68)))
    $layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 48)))
    $layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 44)))
    $layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 50)))
    $layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 38)))
    $layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 34)))
    $layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent', 100)))
    $layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 58)))
    $Page.Controls.Add($layout)
    $layout.Controls.Add((New-PageHeader '设置' '配置统一日志目录，查看自动同步结果和本地数据位置'), 0, 0)

    $dirRow = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 3; Margin = (Pad 0) }
    $dirRow.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 116)))
    $dirRow.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 100)))
    $dirRow.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 104)))
    $lbl = New-Lbl '统一日志目录' 0 0 110; $lbl.Dock = 'Fill'; $lbl.TextAlign = 'MiddleLeft'; $dirRow.Controls.Add($lbl, 0, 0)
    $root = New-Ctl System.Windows.Forms.TextBox @{ Dock = 'Fill'; Margin = (New-Object System.Windows.Forms.Padding(0, 5, 8, 5)) }
    $dirRow.Controls.Add($root, 1, 0); $script:Ui.SRoot = $root
    $b = New-Btn '浏览…' 0 0 96; $b.Dock = 'Fill'; $b.Margin = (New-Object System.Windows.Forms.Padding(0, 3, 0, 3))
    $b.Add_Click({
            param($s, $e)
            $d = New-Object System.Windows.Forms.FolderBrowserDialog
            $d.Description = '选择统一存放 session 日志的目录（本地或已授权的网络路径）'
            if ($d.ShowDialog($script:Form) -eq 'OK') { $script:Ui.SRoot.Text = $d.SelectedPath }
        })
    $dirRow.Controls.Add($b, 2, 0); $layout.Controls.Add($dirRow, 0, 1)

    $cycle = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 2; Margin = (Pad 0) }
    $cycle.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 116)))
    $cycle.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 100)))
    $lbl = New-Lbl '检查周期' 0 0 110; $lbl.Dock = 'Fill'; $cycle.Controls.Add($lbl, 0, 0)
    $desc = New-Lbl '打开工作台时检查一次，之后每 30 分钟检查一次；也可以在总览点「立即检查」。' 0 0 700 $script:Col.Gray
    $desc.Dock = 'Fill'; $cycle.Controls.Add($desc, 1, 0); $layout.Controls.Add($cycle, 0, 2)

    $saveRow = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 3; Margin = (Pad 0) }
    $saveRow.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 116)))
    $saveRow.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 188)))
    $saveRow.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 100)))
    $save = New-Btn '保存目录并立即检查' 0 0 180 $true; $save.Dock = 'Fill'; $save.Margin = (New-Object System.Windows.Forms.Padding(0, 3, 0, 5))
    $save.Add_Click({ param($s, $e) $script:State.settings.logRoot = $script:Ui.SRoot.Text.Trim(); $script:Sync.Cache = @{}; Save-State; Start-SyncScan $false; Update-Settings })
    $saveRow.Controls.Add($save, 1, 0)
    $script:Ui.STest = New-Lbl '' 0 0 500 $script:Col.Gray; $script:Ui.STest.Dock = 'Fill'; $script:Ui.STest.TextAlign = 'MiddleLeft'; $script:Ui.STest.AutoEllipsis = $false
    $saveRow.Controls.Add($script:Ui.STest, 2, 0); $layout.Controls.Add($saveRow, 0, 3)

    $lastRow = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Fill'; ColumnCount = 2; Margin = (Pad 0) }
    $lastRow.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 116)))
    $lastRow.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 100)))
    $lbl = New-Lbl '上次检查' 0 0 110; $lbl.Dock = 'Fill'; $lastRow.Controls.Add($lbl, 0, 0)
    $script:Ui.SLast = New-Lbl '' 0 0 700; $script:Ui.SLast.Dock = 'Fill'; $lastRow.Controls.Add($script:Ui.SLast, 1, 0)
    $layout.Controls.Add($lastRow, 0, 4)
    $layout.Controls.Add((New-SectionLabel '最近结果'), 0, 5)
    $msg = New-Ctl System.Windows.Forms.TextBox @{ Dock = 'Fill'; Multiline = $true; ReadOnly = $true; ScrollBars = 'Vertical'; BackColor = $script:Col.White; BorderStyle = 'FixedSingle'; Margin = (New-Object System.Windows.Forms.Padding(0, 0, 0, 10)) }
    $layout.Controls.Add($msg, 0, 6); $script:Ui.SMsg = $msg

    $dataPanel = New-Ctl System.Windows.Forms.Panel @{ Dock = 'Fill'; Margin = (Pad 0) }
    $data = New-Lbl "数据位置：$script:StateDir`r`nstate.json 当前状态  ·  state.backup.json 上一份有效备份" 0 20 900 $script:Col.Gray
    $data.Dock = 'Bottom'; $data.Height = 38; $data.AutoEllipsis = $false; $dataPanel.Controls.Add($data)
    $rec = ''
    if ($script:Load.Recovered) { $rec = '主状态文件无法读取，已从上一份备份恢复。' }
    elseif ($script:Load.Errors.Count -gt 0) { $rec = '状态文件无法读取且没有可用备份，已新建空状态。' }
    if ($rec) { $l = New-Lbl $rec 0 0 900 $script:Col.Orange; $l.Dock = 'Top'; $dataPanel.Controls.Add($l); $dataPanel.Controls.SetChildIndex($l, 0) }
    $layout.Controls.Add($dataPanel, 0, 7)
}

# ---------- 到期提醒与同步 ----------
function Update-Reminders {
    $now = [datetimeoffset]::Now
    $due = @(Get-WbDueReminders $script:State $now)
    if ($due.Count -eq 0) { return }
    $names = @($due | ForEach-Object { $_.title + '（' + (Get-WbTaskDue $_).LocalDateTime.ToString('MM-dd HH:mm') + '）' })
    Show-Strip ('到期提醒（' + $due.Count + '）：' + ($names -join '、'))
    Register-WbShown $script:State $due $now
    Save-State
}
function Show-Strip([string]$Text) {
    $script:Ui.Strip.Text = $Text
    $script:Ui.StripPanel.Height = 48
}
$script:SyncCode = @'
param($root, $statePath, $cache, $appDir, $nowIso)
$ErrorActionPreference = 'Stop'
foreach ($m in 'NandParser', 'NandTiming', 'TaskStore', 'SessionSync') { . (Join-Path $appDir ($m + '.ps1')) }
$loaded = Load-WbState (Split-Path -Parent $statePath)
$now = [datetimeoffset]::Parse($nowIso)
$res = Invoke-WbSyncScan -Root $root -State $loaded.State -Now $now -Cache $cache
$updates = @{}
$pending = @{}
foreach ($t in @($loaded.State.tasks)) {
    if ($t.kind -ne 'NandEta' -or $null -eq $t.binding) { continue }
    if (@($res.Updated) -contains $t.id) { $updates[$t.id] = @{ due = $t.due; lastEventTime = $t.binding.lastEventTime; eta = $t.binding.eta; lastAutoUpdate = $t.lastAutoUpdate } }
    $pending[$t.id] = @{ pending = $t.binding.pending; pendingSession = $t.binding.pendingSession }
}
$res.TaskUpdates = $updates
$res.Pending = $pending
$res
'@
function Start-SyncScan([bool]$Manual) {
    $root = [string]$script:State.settings.logRoot
    if (-not $root) {
        if ($Manual) { [System.Windows.Forms.MessageBox]::Show('请先在「设置」中选择统一日志目录。', '个人工作台') }
        return
    }
    if ($script:Sync.Busy) { if ($Manual) { $script:Ui.Status.Text = '正在检查，请稍候…' }; return }
    try {
        Save-State
        $rs = [runspacefactory]::CreateRunspace()
        $rs.Open()
        $ps = [powershell]::Create()
        $ps.Runspace = $rs
        [void]$ps.AddScript($script:SyncCode).AddArgument($root).AddArgument((Join-Path $script:StateDir 'state.json')).AddArgument($script:Sync.Cache).AddArgument($script:AppDir).AddArgument([datetimeoffset]::Now.ToString('o'))
        $script:Sync.Async = $ps.BeginInvoke(); $script:Sync.Ps = $ps; $script:Sync.Rs = $rs; $script:Sync.Busy = $true
        Update-StatusBar
    }
    catch {
        $script:Sync.Busy = $false
        if ($script:Sync.Rs) { $script:Sync.Rs.Dispose(); $script:Sync.Rs = $null }
        $script:State.syncMessages = @('无法启动检查：' + $_.Exception.Message)
        Update-StatusBar
    }
}
function Complete-SyncScan {
    $ps = $script:Sync.Ps
    $res = $null; $err = ''
    try { $out = $ps.EndInvoke($script:Sync.Async); if ($out.Count -gt 0) { $res = @($out)[0] } } catch { $err = $_.Exception.Message }
    foreach ($e in $ps.Streams.Error) { $err = ($err + ' ' + $e.ToString()).Trim() }
    $ps.Dispose(); $script:Sync.Rs.Dispose()
    $script:Sync.Busy = $false; $script:Sync.Async = $null; $script:Sync.Ps = $null; $script:Sync.Rs = $null
    if ($null -eq $res) {
        $script:State.lastSync = [datetimeoffset]::Now.ToString('o'); $script:State.lastSyncOk = $false
        $script:State.syncMessages = @("检查失败：$err"); $script:State.lastUpdated = 0
    }
    else {
        $n = 0
        foreach ($id in @($res.TaskUpdates.Keys)) {
            $u = $res.TaskUpdates[$id]
            $task = Find-WbTask $script:State $id
            if ($null -eq $task -or $task.done -or -not $task.autoSync) { continue }
            $task.due = $u.due; $task.lastAutoUpdate = $u.lastAutoUpdate
            $task.binding.lastEventTime = $u.lastEventTime; $task.binding.eta = $u.eta; $task.binding.pending = $null
            $n++
        }
        foreach ($id in @($res.Pending.Keys)) {
            $task = Find-WbTask $script:State $id
            if ($null -eq $task -or $task.done) { continue }
            $p = $res.Pending[$id]
            if ($p.pendingSession) { $task.binding.pendingSession = $p.pendingSession }
            if ($p.pending) { $task.binding.pending = $p.pending }
        }
        $msgs = @($res.Notes)
        if (-not $res.Ok) { $msgs = @($res.Message) + $msgs }
        elseif ($n -gt 0) { $msgs = @("本次更新了 $n 项待办的截止时间") + $msgs }
        $script:State.lastSync = $res.CheckedAt; $script:State.lastSyncOk = [bool]$res.Ok
        $script:State.syncMessages = $msgs; $script:State.lastUpdated = $n
    }
    Save-State
    if ($script:Pages.Overview.Visible) { Update-Overview }
    if ($script:Pages.Settings.Visible) { Update-Settings }
}

# ---------- 主窗口 ----------
try {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $hb = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($script:StateDir.ToUpperInvariant()))
    $mutexName = 'Local\PersonalWorkbench_' + (([System.BitConverter]::ToString($hb)) -replace '-', '').Substring(0, 16)
    $created = $false
    $script:Mutex = New-Object System.Threading.Mutex($true, $mutexName, [ref]$created)
    if (-not $created) {
        $got = $false
        try { $got = $script:Mutex.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $got = $true }
        if (-not $got) { [System.Windows.Forms.MessageBox]::Show('个人工作台已经在运行。', '个人工作台'); return }
    }

    $form = New-Object System.Windows.Forms.Form
    $form.Text = '个人工作台'; $form.Font = $script:Font
    $form.AutoScaleDimensions = (Sz 96 96); $form.AutoScaleMode = 'Dpi'
    $work = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $form.ClientSize = (Sz ([Math]::Min(1240, $work.Width - 80)) ([Math]::Min(820, $work.Height - 80)))
    $form.MinimumSize = (Sz ([Math]::Min(1060, $work.Width - 40)) ([Math]::Min(680, $work.Height - 40)))
    $form.StartPosition = 'CenterScreen'; $form.BackColor = $script:Col.Bg
    $script:Form = $form

    $right = New-Ctl System.Windows.Forms.Panel @{ Dock = 'Fill'; BackColor = $script:Col.Bg }
    $status = New-Ctl System.Windows.Forms.Label @{ Dock = 'Bottom'; Height = 30; Padding = (New-Object System.Windows.Forms.Padding(24, 0, 16, 0)); Text = ''; ForeColor = $script:Col.Gray; BackColor = $script:Col.White; TextAlign = 'MiddleLeft'; AutoEllipsis = $true }
    $strip = New-Ctl System.Windows.Forms.Panel @{ Dock = 'Top'; Height = 0; BackColor = $script:Col.WarnBg }
    $stripLbl = New-Ctl System.Windows.Forms.Label @{ Dock = 'Fill'; Padding = (New-Object System.Windows.Forms.Padding(24, 0, 12, 0)); Text = ''; AutoSize = $false; AutoEllipsis = $true; TextAlign = 'MiddleLeft'; ForeColor = $script:Col.Orange }
    $stripBtn = New-Btn '查看待办' 0 0 90
    $stripBtn.Dock = 'Right'; $stripBtn.Height = 30; $stripBtn.Margin = (Pad 0)
    $stripBtn.Add_Click({ param($s, $e) Show-Page 'Todo'; Set-TodoFilter 'Overdue' })
    $stripOk = New-Btn '知道了' 0 0 70
    $stripOk.Dock = 'Right'; $stripOk.Height = 30; $stripOk.Margin = (Pad 0)
    $stripOk.Add_Click({ param($s, $e) $script:Ui.StripPanel.Height = 0 })
    $strip.Controls.Add($stripLbl)
    $strip.Controls.Add($stripBtn); $strip.Controls.Add($stripOk)
    $content = New-Object System.Windows.Forms.Panel
    $content.Dock = 'Fill'; $content.Padding = (Pad 0); $content.BackColor = $script:Col.Bg
    $right.Controls.Add($content); $right.Controls.Add($strip); $right.Controls.Add($status)
    $nav = New-Ctl System.Windows.Forms.Panel @{ Dock = 'Left'; Width = 184; BackColor = $script:Col.White }
    $navLine = New-Ctl System.Windows.Forms.Panel @{ Dock = 'Right'; Width = 1; BackColor = $script:Col.Line }
    $nav.Controls.Add($navLine)
    $logo = New-Ctl System.Windows.Forms.Panel @{ Location = (Pt 24 24); Size = (Sz 36 36); BackColor = $script:Col.Accent }
    $logoText = New-Ctl System.Windows.Forms.Label @{ Dock = 'Fill'; Text = 'P'; ForeColor = $script:Col.White; TextAlign = 'MiddleCenter'; Font = (New-Object System.Drawing.Font('Segoe UI', 15, [System.Drawing.FontStyle]::Bold)) }
    $logo.Controls.Add($logoText); $nav.Controls.Add($logo)
    $navTitle = New-Lbl '个人工作台' 72 22 104 $script:Col.Text
    $navTitle.Font = (New-Object System.Drawing.Font('Microsoft YaHei UI', 11, [System.Drawing.FontStyle]::Bold)); $navTitle.AutoEllipsis = $false
    $nav.Controls.Add($navTitle)
    $navSub = New-Lbl 'WORKBENCH' 72 47 100 $script:Col.Gray; $navSub.Font = (New-Object System.Drawing.Font('Segoe UI', 7.5)); $nav.Controls.Add($navSub)
    $navCaption = New-Lbl '工作区' 24 86 100 $script:Col.Gray; $navCaption.Font = (New-Object System.Drawing.Font('Microsoft YaHei UI', 8)); $nav.Controls.Add($navCaption)
    $i = 0
    foreach ($p in @(@('Overview', '总览'), @('Nand', 'NAND 计时'), @('Bake', 'Bake 取样'), @('Todo', '待办'), @('Settings', '设置'))) {
        $b = New-Ctl System.Windows.Forms.Button @{ Text = $p[1]; Location = (Pt 16 (118 + $i * 50)); Size = (Sz 152 42); FlatStyle = 'Flat'; TextAlign = 'MiddleLeft'; Tag = $p[0]; BackColor = $script:Col.White; ForeColor = $script:Col.Gray; Anchor = 'Top, Left, Right'; Padding = (New-Object System.Windows.Forms.Padding(16, 0, 0, 0)); Cursor = 'Hand' }
        $b.FlatAppearance.BorderSize = 0; $b.FlatAppearance.MouseOverBackColor = $script:Col.NavOn; $b.FlatAppearance.MouseDownBackColor = $script:Col.NavOn
        $b.Add_Click({ param($s, $e) Show-Page $s.Tag })
        $nav.Controls.Add($b); $script:NavButtons += $b
        $i++
    }
    $navFooter = New-Lbl "本地存储  ·  自动保存`r`n无需安装，数据仅保存在本机" 0 0 160 $script:Col.Gray
    $navFooter.Dock = 'Bottom'; $navFooter.Height = 64; $navFooter.TextAlign = 'MiddleCenter'; $navFooter.Font = (New-Object System.Drawing.Font('Microsoft YaHei UI', 8)); $navFooter.AutoEllipsis = $false
    $nav.Controls.Add($navFooter)
    $form.Controls.Add($right); $form.Controls.Add($nav)
    $script:Ui.Status = $status; $script:Ui.Strip = $stripLbl; $script:Ui.StripPanel = $strip

    foreach ($name in 'Overview', 'Nand', 'Bake', 'Todo', 'Settings') { $pg = New-Page; $content.Controls.Add($pg); $script:Pages[$name] = $pg }
    Build-Overview $script:Pages.Overview
    Build-Nand $script:Pages.Nand
    Build-Bake $script:Pages.Bake
    Build-Todo $script:Pages.Todo
    Build-Settings $script:Pages.Settings

    $uiTimer = New-Object System.Windows.Forms.Timer
    $uiTimer.Interval = 2000
    $uiTimer.Add_Tick({
            try {
                if ($script:Sync.Busy -and $script:Sync.Async.IsCompleted) { Complete-SyncScan }
                Flush-Refresh
                Update-Reminders
                if ((([datetime]::Now - $script:LastRefresh).TotalSeconds -ge 60) -and $script:Pages.Overview.Visible) { $script:LastRefresh = [datetime]::Now; Update-Overview }
            }
            catch { Write-AppLog ("定时刷新出错：" + $_.Exception.Message) }
        })
    $syncTimer = New-Object System.Windows.Forms.Timer
    $syncTimer.Interval = 1800000
    $syncTimer.Add_Tick({ try { if ($script:State.settings.logRoot) { Start-SyncScan $false } } catch { Write-AppLog ("定时检查出错：" + $_.Exception.Message) } })
    # 兜底：界面事件里的未处理异常只提示并记入 error.log，不弹出系统调试对话框
    [System.Windows.Forms.Application]::add_ThreadException({
            param($s, $e)
            $msg = $e.Exception.Message
            if ($e.Exception.InnerException) { $msg = $e.Exception.InnerException.Message }
            Write-AppLog ("界面操作出错：" + $e.Exception.ToString())
            [System.Windows.Forms.MessageBox]::Show("这一步操作没有成功，工作台会继续运行。`r`n`r`n" + $msg + "`r`n`r`n详情已记录到：" + (Join-Path $script:StateDir 'error.log'), '个人工作台', 'OK', 'Warning')
        })

    $form.Add_FormClosed({
            if ($script:Sync.Busy) { try { $script:Sync.Ps.Stop() } catch { }; try { $script:Sync.Rs.Dispose() } catch { } }
            if ($MarkerPath) {
                $cur = ''; foreach ($k in @($script:Pages.Keys)) { if ($script:Pages[$k].Visible) { $cur = $k } }
                $info = @{ Pages = $script:Pages.Count; Page = $cur; Tasks = @($script:State.tasks).Count; Status = $script:Ui.Status.Text; StateDir = $script:StateDir; Recovered = $script:Load.Recovered; LoadErrors = @($script:Load.Errors)
                    Strip = $script:Ui.Strip.Text; SmokeError = $script:SmokeError
                    NandStatus = $script:Ui.NStatus.Text; NandRows = $script:Ui.NandGrid.Rows.Count; NandDetail = $script:Ui.NDetail.Text
                    TodoRows = (Get-TodoRowCount); OvRows = $script:Ui.OvGrid.Rows.Count; OvBindRows = $script:Ui.OvBindGrid.Rows.Count
                    Form = "$($script:Form.Width)x$($script:Form.Height)"
                    ClickDone = $(if ($script:State.tasks.Count -gt 0) { [bool]$script:State.tasks[0].done } else { $null }); ClickCell = $(if ($script:Ui.OvGrid.Rows.Count -gt 0) { $script:Ui.OvGrid.Rows[0].Cells[0].Value } else { $null })
                    NandCalcMs = $script:SmokeCalcMs; NandResultCount = @($script:Nand.Results).Count
                    NandItems = @($script:Ui.NandList.Items | ForEach-Object { [string]$_ })
                    NandResultDies = @($script:Nand.Results | Where-Object { $_.Timing } | ForEach-Object { $_.Timing.Die })
                    NandSelectionDies = @($script:SmokeSelectionDies); ArchiveTest = $script:SmokeArchive
                    ErrorLog = $(if ([System.IO.File]::Exists((Join-Path $script:StateDir 'error.log'))) { [System.IO.File]::ReadAllText((Join-Path $script:StateDir 'error.log')) } else { '' }) }
                [System.IO.File]::WriteAllText($MarkerPath, (ConvertTo-Json $info -Depth 4), (New-Object System.Text.UTF8Encoding($false)))
            }
            try { $script:Mutex.ReleaseMutex() } catch { }; $script:Mutex.Dispose()
        })

    if ($AutoCloseSeconds -gt 0) {
        $closeTimer = New-Object System.Windows.Forms.Timer
        $closeTimer.Interval = $AutoCloseSeconds * 1000
        $closeTimer.Add_Tick({ param($s, $e) $s.Stop(); $script:Form.Close() })
        $closeTimer.Start()
    }

    Show-Page 'Overview'
    # 冒烟测试挂钩：仅在 -AutoCloseSeconds 模式下读取 WB_SMOKE（格式：页面|session|JSON），正常使用时不生效
    if ($AutoCloseSeconds -gt 0 -and $env:WB_SMOKE) {
        try {
            $parts = $env:WB_SMOKE.Split('|')
            if ($parts.Count -ge 3 -and $parts[1]) {
                Add-NandSessions @($parts[1] -split ';') 'Continue' ''
                $script:Ui.NJson.Text = $parts[2]
                $script:SmokeCalcMs = 0; $sw = [System.Diagnostics.Stopwatch]::StartNew()
                Invoke-NandRecalc
                $sw.Stop(); $script:SmokeCalcMs = $sw.ElapsedMilliseconds
                $script:SmokeSelectionDies = @()
                for ($i = 0; $i -lt $script:Nand.Segments.Count; $i++) {
                    $script:Ui.NandList.SelectedIndex = $i
                    if ($script:Nand.Timing) { $script:SmokeSelectionDies += [string]$script:Nand.Timing.Die }
                }
                if ($script:Nand.Segments.Count -gt 0) { $script:Ui.NandList.SelectedIndex = 0 }
                if ($script:Ui.NandGrid.Rows.Count -gt 0) { $script:Ui.NandGrid.CurrentCell = $script:Ui.NandGrid.Rows[0].Cells[1] }
            }
            Show-Page $parts[0]
            if ($parts.Count -ge 4 -and $parts[3] -eq 'archive') {
                $t1 = New-WbTask -Title '归档保留验证' -Due ([datetimeoffset]::Now.AddHours(1))
                $t2 = New-WbTask -Title '归档恢复验证' -Due ([datetimeoffset]::Now.AddHours(2))
                $script:State.tasks = @($t1, $t2); Save-State; Set-TodoFilter 'All'
                $script:SmokeArchive = @{ InitialRows = (Get-TodoRowCount) }
                Toggle-Task $t1 $true; Toggle-Task $t2 $true; Update-Todo; Update-Overview
                $script:SmokeArchive.AfterDoneRows = Get-TodoRowCount
                $script:SmokeArchive.ArchivedAfterDone = @($script:State.tasks | Where-Object { $_.archived }).Count
                Set-TaskArchived $t1 $true; Set-TaskArchived $t2 $true; Update-Todo
                $script:SmokeArchive.AfterArchiveRows = Get-TodoRowCount
                $script:ShowArchive = $true; Update-Todo
                $script:SmokeArchive.ArchiveRows = Get-TodoRowCount
                Set-TaskArchived $t2 $false; Update-Todo
                $script:SmokeArchive.AfterRestoreRows = Get-TodoRowCount
                $script:ShowArchive = $false; Update-Todo
                $script:SmokeArchive.FinalNormalRows = Get-TodoRowCount
                $script:SmokeArchive.ArchivedCount = @($script:State.tasks | Where-Object { $_.archived }).Count
            }
            if ($parts.Count -ge 4 -and $parts[3] -eq 'click' -and $script:Ui.OvGrid.Rows.Count -gt 0) {
                # 模拟点击总览第一行的「完成」勾选框：应改值并保存，刷新延后执行且不报错
                $m = [System.Windows.Forms.DataGridView].GetMethod('OnCellContentClick', [System.Reflection.BindingFlags]'Instance,NonPublic')
                $m.Invoke($script:Ui.OvGrid, @([System.Windows.Forms.DataGridViewCellEventArgs]::new(0, 0))) | Out-Null
            }
        }
        catch { $script:SmokeError = $_.Exception.Message }
    }
    if ($script:Load.Recovered) { Show-Strip '状态文件主文件无法读取，已从上一份备份恢复。' }
    elseif ($script:Load.Errors.Count -gt 0) { Show-Strip '状态文件无法读取且没有可用备份，已新建空状态。' }
    try { Update-Reminders } catch { }
    if ($script:State.settings.logRoot) { Start-SyncScan $false }
    $uiTimer.Start(); $syncTimer.Start()
    [void]$form.ShowDialog()
    $uiTimer.Stop(); $syncTimer.Stop()
}
catch {
    [System.Windows.Forms.MessageBox]::Show("工作台发生错误：`r`n$($_.Exception.Message)", '个人工作台', 'OK', 'Error')
}
