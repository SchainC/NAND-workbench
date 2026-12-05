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
$script:FontBold = New-Object System.Drawing.Font('Microsoft YaHei UI', 9.5, [System.Drawing.FontStyle]::Bold)
$script:FontSmall = New-Object System.Drawing.Font('Microsoft YaHei UI', 8.5)
$script:FontKpi = New-Object System.Drawing.Font('Microsoft YaHei UI', 15.5, [System.Drawing.FontStyle]::Bold)
$script:FontTitle = New-Object System.Drawing.Font('Microsoft YaHei UI', 16.5, [System.Drawing.FontStyle]::Bold)
$script:FontSection = New-Object System.Drawing.Font('Microsoft YaHei UI', 10.5, [System.Drawing.FontStyle]::Bold)
$script:Col = @{
    Bg = [System.Drawing.Color]::FromArgb(241, 245, 249); SurfaceSubtle = [System.Drawing.Color]::FromArgb(248, 250, 252); Border = [System.Drawing.Color]::FromArgb(203, 213, 225); White = [System.Drawing.Color]::White
    Accent = [System.Drawing.Color]::FromArgb(37, 99, 235); AccentHover = [System.Drawing.Color]::FromArgb(29, 78, 216)
    Text = [System.Drawing.Color]::FromArgb(15, 23, 42); Gray = [System.Drawing.Color]::FromArgb(100, 116, 139)
    Orange = [System.Drawing.Color]::FromArgb(217, 119, 6); Green = [System.Drawing.Color]::FromArgb(21, 128, 61); Done = [System.Drawing.Color]::FromArgb(148, 163, 184); RedBg = [System.Drawing.Color]::FromArgb(254, 242, 242); GreenBg = [System.Drawing.Color]::FromArgb(240, 253, 244); EditBg = [System.Drawing.Color]::FromArgb(240, 247, 255); Red = [System.Drawing.Color]::FromArgb(220, 38, 38)
    WarnBg = [System.Drawing.Color]::FromArgb(255, 251, 235); Line = [System.Drawing.Color]::FromArgb(226, 232, 240)
    NavOn = [System.Drawing.Color]::FromArgb(239, 246, 255); GridAlt = [System.Drawing.Color]::FromArgb(248, 250, 252)
}
function Enable-DoubleBuffer($Control) {
    $prop = [System.Windows.Forms.Control].GetProperty('DoubleBuffered', [System.Reflection.BindingFlags]'Instance,NonPublic')
    if ($prop) { $prop.SetValue($Control, $true, $null) }
}
function Enable-DoubleBufferTree($Control) {
    if ($Control -is [System.Windows.Forms.Form] -or $Control -is [System.Windows.Forms.Panel] -or $Control -is [System.Windows.Forms.SplitContainer] -or $Control -is [System.Windows.Forms.DataGridView]) { Enable-DoubleBuffer $Control }
    foreach ($child in $Control.Controls) { Enable-DoubleBufferTree $child }
}
function Pt([int]$X, [int]$Y) { return [System.Drawing.Point]::new($X, $Y) }
function Sz([int]$W, [int]$H) { return [System.Drawing.Size]::new($W, $H) }
function Pad([int]$All) { return [System.Windows.Forms.Padding]::new($All) }
function New-Ctl([type]$Type, [hashtable]$P) {
    $c = New-Object $Type
    foreach ($k in @($P.Keys)) { $c.$k = $P[$k] }
    if ($c -is [System.Windows.Forms.TableLayoutPanel]) {
        if ($c.RowCount -le 1) { [void]$c.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100))) }
        if ($c.ColumnCount -eq 1) { [void]$c.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100))) }
    }
    return $c
}
function New-Lbl([string]$Text, [int]$X, [int]$Y, [int]$W, [object]$Color = $null) {
    $l = New-Ctl System.Windows.Forms.Label @{ Text = $Text; Location = (Pt $X $Y); Size = (Sz $W 24); AutoSize = $false; AutoEllipsis = $true; ForeColor = $script:Col.Text }
    if ($null -ne $Color) { $l.ForeColor = $Color }
    return $l
}
function New-Btn([string]$Text, [int]$X, [int]$Y, [int]$W, $Style = 'Default') {
    $b = New-Ctl System.Windows.Forms.Button @{ Text = $Text; Location = (Pt $X $Y); Size = (Sz $W 32); FlatStyle = 'Flat'; TabStop = $true; BackColor = $script:Col.White; ForeColor = $script:Col.Text; Cursor = 'Hand'; Margin = (Pad 4) }
    $b.FlatAppearance.BorderColor = $script:Col.Line
    $b.FlatAppearance.MouseOverBackColor = $script:Col.NavOn
    $b.FlatAppearance.MouseDownBackColor = $script:Col.Line
    if ($Style -eq $true -or $Style -eq 'Primary') {
        $b.BackColor = $script:Col.Accent; $b.ForeColor = $script:Col.White; $b.FlatAppearance.BorderColor = $script:Col.Accent
        $b.FlatAppearance.MouseOverBackColor = $script:Col.AccentHover; $b.FlatAppearance.MouseDownBackColor = $script:Col.AccentHover
    }
    elseif ($Style -eq 'Danger') { $b.ForeColor = $script:Col.Red; $b.FlatAppearance.BorderColor = $script:Col.Red }
    elseif ($Style -eq 'Subtle') { $b.BackColor = $script:Col.SurfaceSubtle; $b.FlatAppearance.BorderSize = 0 }
    $normalBack=$b.BackColor; $normalFore=$b.ForeColor; $disabledBack=$script:Col.Bg; $disabledFore=$script:Col.Done
    $b.Add_EnabledChanged({ param($s,$e) if ($s.Enabled) { $s.BackColor=$normalBack; $s.ForeColor=$normalFore } else { $s.BackColor=$disabledBack; $s.ForeColor=$disabledFore } }.GetNewClosure())
    return $b
}
function New-CardPanel {
    $p = New-Ctl System.Windows.Forms.Panel @{ Dock='Fill'; BackColor=$script:Col.White; Margin=(Pad 0); Padding=(Pad 1) }
    Enable-DoubleBuffer $p
    $p.Add_Paint({ param($s,$e) if ($s.Width -gt 0 -and $s.Height -gt 0) { $pen=New-Object System.Drawing.Pen($script:Col.Border); try { $e.Graphics.DrawRectangle($pen,0,0,$s.Width-1,$s.Height-1) } finally { $pen.Dispose() } } })
    return $p
}
function Wrap-Bordered($Control) {
    $p = New-Ctl System.Windows.Forms.Panel @{ Dock='Fill'; Padding=(Pad 1); BackColor=$script:Col.Border; Margin=(Pad 0) }
    $Control.Dock='Fill'; $Control.Margin=(Pad 0); $Control.BorderStyle='None'; $p.Controls.Add($Control); Enable-DoubleBuffer $p
    return $p
}
function New-Grid($Columns, [bool]$Editable = $false, [string]$EmptyText = '暂无数据') {
    $g = New-Object System.Windows.Forms.DataGridView
    $g.ShowCellToolTips = $true; $g.AllowUserToAddRows = $false; $g.AllowUserToDeleteRows = $false; $g.AllowUserToResizeRows = $false
    $g.RowTemplate.Height = 34; $g.RowHeadersVisible = $false; $g.BackgroundColor = $script:Col.White
    $g.BorderStyle = 'None'; $g.SelectionMode = 'FullRowSelect'; $g.MultiSelect = $false
    $g.AutoSizeColumnsMode = 'Fill'; $g.ScrollBars = 'Vertical'; $g.ReadOnly = (-not $Editable)
    $g.Dock = 'Fill'; $g.EnableHeadersVisualStyles = $false; $g.ColumnHeadersHeight = 38
    $g.ColumnHeadersBorderStyle = 'None'; $g.CellBorderStyle = 'SingleHorizontal'; $g.GridColor = $script:Col.Line
    $g.ColumnHeadersDefaultCellStyle.BackColor = $script:Col.SurfaceSubtle; $g.ColumnHeadersDefaultCellStyle.ForeColor = $script:Col.Gray
    $g.ColumnHeadersDefaultCellStyle.Font = $script:FontBold; $g.ColumnHeadersDefaultCellStyle.Padding = (New-Object System.Windows.Forms.Padding(6, 0, 6, 0))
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
        if ($c.Align) { $col.DefaultCellStyle.Alignment = $c.Align } elseif ($c.Name -match '时长|耗时|剩余|预计\(分\)|分钟|数量') { $col.DefaultCellStyle.Alignment = 'MiddleRight' }
        [void]$g.Columns.Add($col)
    }
    $g.Tag = $EmptyText
    $g.Add_Paint({ param($s,$e) if ($s.Rows.Count -eq 0 -and $s.Tag -is [string] -and $s.Tag) { $r=[System.Drawing.Rectangle]::new(0,$s.ColumnHeadersHeight,$s.ClientSize.Width,[Math]::Max(0,$s.ClientSize.Height-$s.ColumnHeadersHeight)); [System.Windows.Forms.TextRenderer]::DrawText($e.Graphics,$s.Tag,$script:Font,$r,$script:Col.Done,[System.Windows.Forms.TextFormatFlags]'HorizontalCenter,VerticalCenter,EndEllipsis') } })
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
    $p.Dock = 'Fill'; $p.BackColor = $script:Col.Bg; $p.Padding = (New-Object System.Windows.Forms.Padding(20, 16, 20, 16)); $p.Visible = $false
    return $p
}
function New-PageHeader([string]$Title, [string]$Subtitle, $Actions = $null) {
    $p=New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock='Fill'; ColumnCount=2; Margin=(Pad 0) }
    [void]$p.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100))); [void]$p.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('AutoSize')))
    $text=New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock='Fill'; RowCount=2; ColumnCount=1; Margin=(Pad 0) }
    [void]$text.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',30))); [void]$text.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)))
    $t=New-Lbl $Title 0 0 100; $t.Dock='Fill'; $t.Font=$script:FontTitle; $t.Margin=(Pad 0)
    $l=New-Lbl $Subtitle 0 0 100 $script:Col.Gray; $l.Dock='Fill'; $l.Margin=(Pad 0)
    $text.Controls.Add($t,0,0); $text.Controls.Add($l,0,1); $p.Controls.Add($text,0,0)
    if ($Actions) { $p.Controls.Add($Actions,1,0) }
    $p.Tag=$t; return $p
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
$script:Nand = @{ Segments = @(); Estimates = @{}; Plan = $null; Timing = $null; Results = @(); ItemTexts = @(); UpdatingList = $false }
$script:Sync = @{ Async = $null; Ps = $null; Rs = $null; Cache = @{}; Busy = $false }
$script:Pages = @{}; $script:Ui = @{}; $script:NavButtons = @()
$script:SmokeError = ''; $script:Filter = 'All'; $script:ShowArchive = $false; $script:UpdatingTodo = $false; $script:LastRefresh = [datetime]::MinValue; $script:PendingRefresh = @()

function Save-State { try { Save-WbState $script:StateDir $script:State } catch { $script:Ui.Status.Text = '状态保存失败：' + $_.Exception.Message } }
function Show-Page([string]$Name) {
    foreach ($k in @($script:Pages.Keys)) { $script:Pages[$k].Visible = ($k -eq $Name) }
    foreach ($b in $script:NavButtons) {
        $on = ($b.Tag -eq $Name)
        $b.BackColor = $(if ($on) { $script:Col.NavOn } else { $script:Col.White })
        $b.ForeColor = $(if ($on) { $script:Col.Accent } else { $script:Col.Gray }); $b.Invalidate()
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
    $script:Ui.CardOverdue.ForeColor = $(if ($v.Counts.Overdue -gt 0) { $script:Col.Red } else { $script:Col.Text }); $script:Ui.CardOverdueBar.BackColor = $(if ($v.Counts.Overdue -gt 0) { $script:Col.Red } else { $script:Col.Gray })
    $rows = @()
    # 所有未完成、未归档的事项按截止时间排序，覆盖本周之后的任务。
    foreach ($t in $v.Active) {
        $b = Get-WbBucket $t $now
        $st = switch ($b) { 'Overdue' { '逾期 · ' + (Get-DueText $t) } 'Today' { '今日 ' + (Get-WbTaskDue $t).LocalDateTime.ToString('HH:mm') } default { Get-DueText $t } }
        $kind=$(if ($t.kind -eq 'Bake') {'Bake'} elseif ($t.kind -eq 'NandEta') {'NAND'} else {'个人'}); $rows += ,@(@($false, $kind, $t.title, $st), $t)
    }
    Set-GridRows $script:Ui.OvGrid $rows
    $rows = @()
    $tests = @($script:State.tasks | Where-Object { -not $_.done -and -not $_.archived -and (Get-TodoCategory $_) -eq 'Test' } | Sort-Object { Get-WbTaskDue $_ })
    foreach ($t in $tests) {
        if ($t.kind -eq 'Bake' -or -not $t.binding) {
            $condition = if ($t.bake) { "$($t.bake.tempC)°C · $($t.bake.condition) · $($t.bake.label)" } else { [string]$t.source }; $rows += ,@(@('Bake', $t.title, (Get-DueText $t), $condition, [string]$t.source), $t)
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
        $rows += ,@(@("NAND / $($b.die)", $t.title, (Get-DueText $t), $lastText, (($syncText, $pending | Where-Object { $_ }) -join " · ")), $t)
    }
    Set-GridRows $script:Ui.OvBindGrid $rows
    foreach ($n in $script:NavButtons) { $n.Invalidate() }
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
    $p=New-CardPanel; $p.Tag=$Filter; $p.Cursor='Hand'
    $bar=New-Ctl System.Windows.Forms.Panel @{ Dock='Left'; Width=4; BackColor=$(if ($Filter -eq 'Today') {$script:Col.Accent} else {$script:Col.Gray}); Tag=$Filter }
    $text=New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock='Fill'; ColumnCount=2; RowCount=2; Padding=(New-Object System.Windows.Forms.Padding(14,8,10,8)); Margin=(Pad 0); Tag=$Filter }
    [void]$text.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100))); [void]$text.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',28)))
    $t=New-Lbl $Title 0 0 100 $script:Col.Gray; $t.Dock='Fill'; $t.Tag=$Filter
    $v=New-Lbl '0' 0 0 100; $v.Dock='Fill'; $v.Font=$script:FontKpi; $v.Tag=$Filter
    $arrow=New-Lbl '→' 0 0 28 $script:Col.Gray; $arrow.Dock='Fill'; $arrow.Tag=$Filter; $arrow.TextAlign='MiddleCenter'
    $text.Controls.Add($t,0,0); $text.Controls.Add($v,0,1); $text.Controls.Add($arrow,1,0); $text.SetRowSpan($arrow,2); $p.Controls.Add($text); $p.Controls.Add($bar)
    $click={param($s,$e) Show-Page 'Todo'; Set-TodoFilter $s.Tag}
    $enter={param($s,$e) $card=$s; while($card -and -not ($card.Tag -in @('Today','Week','Overdue') -and $card.Parent -is [System.Windows.Forms.TableLayoutPanel] -and $card -is [System.Windows.Forms.Panel] -and $card -isnot [System.Windows.Forms.TableLayoutPanel])){$card=$card.Parent};if($card){$card.BackColor=$script:Col.NavOn} }
    $leave={param($s,$e) $card=$s; while($card -and -not ($card.Tag -in @('Today','Week','Overdue') -and $card.Parent -is [System.Windows.Forms.TableLayoutPanel] -and $card -is [System.Windows.Forms.Panel] -and $card -isnot [System.Windows.Forms.TableLayoutPanel])){$card=$card.Parent};if($card -and -not $card.ClientRectangle.Contains($card.PointToClient([Windows.Forms.Cursor]::Position))){$card.BackColor=$script:Col.White} }
    foreach ($c in $p,$bar,$text,$t,$v,$arrow) { $c.Add_Click($click); $c.Add_MouseEnter($enter); $c.Add_MouseLeave($leave) }
    return @{Panel=$p;Value=$v;Bar=$bar}
}
function Open-Task($task) {
    if (-not $task) { return }
    if ($task.kind -eq 'Bake') { Save-Bake $task } elseif ($task.kind -eq 'NandEta' -and $task.binding) { Open-Binding $task } else { Save-Task $task }
}
function Add-TaskMenu($grid) {
    $menu=New-Object System.Windows.Forms.ContextMenuStrip
    [void]$menu.Items.Add('编辑 / 查看', $null, { param($s,$e) $g=$s.Owner.SourceControl; if ($g.SelectedRows.Count) { Open-Task $g.SelectedRows[0].Tag } })
    [void]$menu.Items.Add('完成 / 取消完成', $null, { param($s,$e) $g=$s.Owner.SourceControl; if ($g.SelectedRows.Count) { $t=$g.SelectedRows[0].Tag; Toggle-Task $t (-not $t.done); Update-Todo; Update-Overview } })
    [void]$menu.Items.Add('在待办页定位', $null, { param($s,$e) $g=$s.Owner.SourceControl; if ($g.SelectedRows.Count) { $t=$g.SelectedRows[0].Tag; Show-Page 'Todo'; Set-TodoFilter 'All'; Select-TodoRow $t } })
    $grid.ContextMenuStrip=$menu
    $grid.Add_CellMouseDown({param($s,$e) if ($e.Button -eq 'Right' -and $e.RowIndex -ge 0) { $s.ClearSelection(); $s.Rows[$e.RowIndex].Selected=$true; $s.CurrentCell=$s.Rows[$e.RowIndex].Cells[1] } })
}
function Add-TaskFormatting($g) {
    $g.Add_CellFormatting({param($s,$e)
        if ($e.RowIndex -lt 0 -or -not $s.Rows[$e.RowIndex].Tag) { return }
        $task=$s.Rows[$e.RowIndex].Tag; $bucket=Get-WbBucket $task ([datetimeoffset]::Now)
        if ($task.done) { $e.CellStyle.ForeColor=$script:Col.Done; $e.CellStyle.SelectionForeColor=$script:Col.Done }
        elseif ($bucket -eq 'Overdue' -and ($s.Columns[$e.ColumnIndex].Name -in @('截止','状态'))) { $e.CellStyle.ForeColor=$script:Col.Red; $e.CellStyle.SelectionForeColor=$script:Col.Red; $e.CellStyle.Font=$script:FontBold }
        elseif ($bucket -eq 'Today' -and $s.Columns[$e.ColumnIndex].Name -eq '截止') { $e.CellStyle.ForeColor=$script:Col.Accent }
    })
}
function Build-Overview($Page) {
    $root=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=1;RowCount=3;Margin=(Pad 0)}
    [void]$root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',68))); [void]$root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',106))); [void]$root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100))); $Page.Controls.Add($root)
    $actions=New-Ctl System.Windows.Forms.FlowLayoutPanel @{Dock='Fill';AutoSize=$true;WrapContents=$false;Margin=(Pad 0)}
    $nand=New-Btn 'NAND 计时' 0 0 96; $nand.Add_Click({param($s,$e) Show-Page 'Nand'}); $bake=New-Btn 'Bake 取样' 0 0 90; $bake.Add_Click({param($s,$e) Show-Page 'Bake'}); $sync=New-Btn '立即检查' 0 0 104; $sync.Add_Click({Start-SyncScan $true}); $new=New-Btn '＋ 新建待办' 0 0 124 $true; $new.Add_Click({Save-Task $null}); $actions.Controls.Add($nand);$actions.Controls.Add($bake);$actions.Controls.Add($sync);$actions.Controls.Add($new)
    $header=New-PageHeader '' '集中查看今日安排、测试进度和到期提醒' $actions; $script:Ui.Title=$header.Tag; $root.Controls.Add($header,0,0)
    $cards=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=3;Margin=(Pad 0)}; for($i=0;$i -lt 3;$i++){[void]$cards.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',33.33)))}
    $a=New-Card '本日待办' 'Today'; $b=New-Card '本周待办（含本日）' 'Week'; $c=New-Card '逾期' 'Overdue'; $a.Panel.Margin=(New-Object System.Windows.Forms.Padding(0,0,12,10)); $b.Panel.Margin=(New-Object System.Windows.Forms.Padding(0,0,12,10)); $c.Panel.Margin=(New-Object System.Windows.Forms.Padding(0,0,0,10)); $cards.Controls.Add($a.Panel,0,0);$cards.Controls.Add($b.Panel,1,0);$cards.Controls.Add($c.Panel,2,0); $script:Ui.CardToday=$a.Value;$script:Ui.CardWeek=$b.Value;$script:Ui.CardOverdue=$c.Value;$script:Ui.CardOverdueBar=$c.Bar;$root.Controls.Add($cards,0,1)
    $split=New-Object System.Windows.Forms.SplitContainer; $split.Dock='Fill'; $split.Orientation='Horizontal'; $split.SplitterWidth=6; $root.Controls.Add($split,0,2)
    $split.Add_Layout({param($s,$e) if (-not $s.Tag -and $s.Height -gt 150) { $s.Tag='initialized'; $s.SplitterDistance=[int](($s.Height-$s.SplitterWidth)*0.55) }})
    $top=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';RowCount=2;ColumnCount=1;Margin=(Pad 0)}; [void]$top.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',34))); [void]$top.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100))); $top.Controls.Add((New-SectionLabel '优先处理'),0,0)
    $g=New-Grid @(@{Name='完成';Type='Check';Width=55},@{Name='类型';Width=70},@{Name='标题';Width=380},@{Name='截止';Width=160}); $g.Add_CellContentClick({param($s,$e) Invoke-CheckClick $s $e}); $g.Add_CellDoubleClick({param($s,$e) if($e.RowIndex -ge 0){$task=$s.Rows[$e.RowIndex].Tag; Post-Refresh ({Open-Task $task}.GetNewClosure())}}); Add-TaskMenu $g; Add-TaskFormatting $g; $top.Controls.Add((Wrap-Bordered $g),0,1); $split.Panel1.Controls.Add($top);$script:Ui.OvGrid=$g
    $bottom=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';RowCount=2;ColumnCount=1;Margin=(Pad 0)}; [void]$bottom.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',34))); [void]$bottom.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100))); $bottom.Controls.Add((New-SectionLabel '测试提醒'),0,0)
    $g=New-Grid @(@{Name='类型 / Die';Width=100},@{Name='项目 / 样品';Width=250},@{Name='截止 (ETA)';Width=130},@{Name='检查点 / 条件';Width=240},@{Name='同步与提示';Width=200}); $g.Add_CellDoubleClick({param($s,$e) if($e.RowIndex -ge 0){$task=$s.Rows[$e.RowIndex].Tag; Post-Refresh ({Open-Task $task}.GetNewClosure())}}); $g.Add_CellFormatting({param($s,$e) if($e.RowIndex -ge 0 -and $s.Rows[$e.RowIndex].Cells[4].Value -match '待确认|异常|无法|不存在'){$e.CellStyle.ForeColor=$script:Col.Orange;$e.CellStyle.BackColor=$script:Col.WarnBg}}); Add-TaskMenu $g; $bottom.Controls.Add((Wrap-Bordered $g),0,1);$split.Panel2.Controls.Add($bottom);$script:Ui.OvBindGrid=$g
}
# ---------- 待办 ----------
function Get-TodoCategory($Task) {
    if ($Task.kind -in @('NandEta', 'Bake')) { return 'Test' }
    return 'Personal'
}
function Set-TodoFilter([string]$F) {
    $script:Filter = $F; $script:ShowArchive = $false
    if ($script:Ui.TodoFilter) { $script:Ui.TodoFilter.SelectedIndex = @('Today', 'Week', 'Overdue', 'All').IndexOf($F) }
    Update-Todo
}
function Update-Todo {
    $selected = Get-SelectedTodo
    $now = [datetimeoffset]::Now
    $v = Get-WbTaskViews $script:State $now
    $archived = @($script:State.tasks | Where-Object { $_.archived })
    if ($script:ShowArchive) { $list = @($archived | Sort-Object { $(if ($_.archivedAt) { $_.archivedAt } else { $_.completedAt }) } -Descending) }
    else { $list = switch ($script:Filter) { 'Today' { $v.Today } 'Week' { $v.Week } 'Overdue' { $v.Overdue } default { @($script:State.tasks | Where-Object { -not $_.archived } | Sort-Object { Get-WbTaskDue $_ }) } } }
    if ($script:Ui.TodoSearch.Text.Trim()) { $q=$script:Ui.TodoSearch.Text.Trim(); $list=@($list | Where-Object { ([string]$_.title).IndexOf($q,[StringComparison]::CurrentCultureIgnoreCase) -ge 0 -or ([string]$_.notes).IndexOf($q,[StringComparison]::CurrentCultureIgnoreCase) -ge 0 }) }
    $rows = @{ Test = @(); Personal = @() }
    foreach ($t in @($list)) {
        if ($null -eq $t) { continue }
        $b = Get-WbBucket $t $now
        $st = $(if ($script:ShowArchive) { '已归档' } else { switch ($b) { 'Done' { '已完成' } 'Overdue' { '逾期' } 'Today' { '今日' } 'Week' { '本周' } default { '以后' } } })
        $syncText = ''
        if ($t.kind -eq 'NandEta') { $syncText = $(if ($t.autoSync) { '自动同步' } else { '手动' }) }
        $category = Get-TodoCategory $t
        $values=if ($category -eq 'Test') { @([bool]$t.done, $t.title, (Get-DueText $t), $st, $t.source, $syncText, $t.notes) } else { @([bool]$t.done, $t.title, (Get-DueText $t), $st, $t.notes) }; $rows[$category] += ,@($values, $t)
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
    foreach ($button in $script:Ui.FilterButtons.Values) { $button.Enabled = -not $script:ShowArchive }
    $script:Ui.TodoUnarchive.Visible = $script:ShowArchive
    $script:Ui.TodoArchiveAction.Visible = -not $script:ShowArchive
    $script:Ui.TodoArchive.Text = $(if ($script:ShowArchive) { '返回待办' } else { "查看归档 ($($archived.Count))" })
    $counts=@{ All=@($script:State.tasks | Where-Object { -not $_.archived }).Count; Today=$v.Counts.Today; Week=$v.Counts.Week; Overdue=$v.Counts.Overdue }
    foreach ($key in @('All','Today','Week','Overdue')) { $button=$script:Ui.FilterButtons[$key]; $button.Text="$($button.AccessibleName) ($($counts[$key]))"; $button.BackColor=$(if ($key -eq $script:Filter) {$script:Col.NavOn} else {$script:Col.White}) }
    $script:Ui.ArchiveBanner.Visible=$script:ShowArchive
    foreach ($category in 'Test','Personal') { $script:Ui.TodoTitles[$category].Text="$(if ($category -eq 'Test') {'测试项目'} else {'个人待办'}) ($($rows[$category].Count))" }
    Update-TodoActions
    foreach ($n in $script:NavButtons) { $n.Invalidate() }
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
    $bound = ($null -ne $Task -and $null -ne $Task.binding)
    $f=New-Dlg $(if($isNew){'新建待办'}else{'编辑待办'}) 540 $(if($bound){310}else{245})
    $layout=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=2;RowCount=6;Padding=(New-Object System.Windows.Forms.Padding(16));Margin=(Pad 0)}
    [void]$layout.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',90))); [void]$layout.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100)))
    foreach($h in @(36,36,70,$(if($bound){32}else{0}),$(if($bound){42}else{0}),44)){[void]$layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',$h)))}; $f.Controls.Add($layout)
    $title=New-Ctl System.Windows.Forms.TextBox @{Dock='Fill';Text=$(if($isNew){''}else{[string]$Task.title});Margin=(New-Object System.Windows.Forms.Padding(0,4,0,4))}
    $due=New-Ctl System.Windows.Forms.DateTimePicker @{Dock='Fill';Format='Custom';CustomFormat='yyyy-MM-dd HH:mm';Value=$(if($isNew){[datetime]::Today.AddHours(18)}else{(Get-WbTaskDue $Task).LocalDateTime});Margin=(New-Object System.Windows.Forms.Padding(0,6,6,6))}
    $dates=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=4;Margin=(Pad 0)}; [void]$dates.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100))); for($i=0;$i -lt 3;$i++){[void]$dates.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',58)))}; $dates.Controls.Add($due,0,0)
    $i=1; foreach($entry in @(@('本日','Today'),@('明日','Tomorrow'),@('本周','Week'))) { $preset=$entry[1];$b=New-Btn $entry[0] 0 0 54; $b.Dock='None';$b.Anchor='Left,Right';$b.Height=$due.PreferredHeight;$b.Margin=(Pad 0);$b.Add_Click({param($s,$e) $due.Value=Get-WbQuickDue $preset ([datetime]::Now)}.GetNewClosure());$dates.Controls.Add($b,$i,0);$i++ }
    $dates.Add_Layout({param($s,$e) $picker=@($s.Controls | Where-Object { $_ -is [System.Windows.Forms.DateTimePicker] })[0]; if ($picker) { foreach($button in @($s.Controls | Where-Object { $_ -is [System.Windows.Forms.Button] })) { if ($button.Height -ne $picker.Height) { $button.Height=$picker.Height } } } })
    $notes=New-Ctl System.Windows.Forms.TextBox @{Dock='Fill';Multiline=$true;ScrollBars='Vertical';Text=$(if($isNew){''}else{[string]$Task.notes})}
    $chk=New-Ctl System.Windows.Forms.CheckBox @{Dock='Fill';Text='有新 session 时自动更新截止时间';Checked=$(if($isNew){$false}else{[bool]$Task.autoSync});Visible=$bound}
    if ($bound) { $due.Add_ValueChanged({ $chk.Checked=$false }.GetNewClosure()) }
    foreach($pair in @(@('标题',0),@('截止时间',1),@('备注',2))){$l=New-Lbl $pair[0] 0 0 80;$l.Dock='Fill';$l.TextAlign='MiddleLeft';$layout.Controls.Add($l,0,$pair[1])}
    $layout.Controls.Add($title,1,0);$layout.Controls.Add($dates,1,1);$layout.Controls.Add((Wrap-Bordered $notes),1,2);$layout.Controls.Add($chk,1,3)
    if($bound){$hint=New-Lbl '手工改动截止时间后，可勾选上方选项保持自动同步。' 0 0 300 $script:Col.Gray;$hint.Dock='Fill';$layout.Controls.Add($hint,1,4)}
    $buttons=New-Ctl System.Windows.Forms.FlowLayoutPanel @{Dock='Fill';FlowDirection='RightToLeft';WrapContents=$false;Margin=(Pad 0)}; $cancel=New-Btn '取消' 0 0 80; $cancel.DialogResult='Cancel';$ok=New-Btn '确定' 0 0 80 $true;$buttons.Controls.Add($cancel);$buttons.Controls.Add($ok);$layout.Controls.Add($buttons,1,5);$f.CancelButton=$cancel
    $ok.Add_Click({param($s,$e) if($title.Text.Trim() -eq ''){[System.Windows.Forms.MessageBox]::Show('请填写标题。','个人工作台');return};$f.Tag=@{Title=$title.Text.Trim();Due=([datetimeoffset]$due.Value);Notes=$notes.Text;AutoSync=$chk.Checked};$f.DialogResult='OK'}.GetNewClosure())
    if ($f.ShowDialog($script:Form) -ne 'OK') { return }
    $r = $f.Tag
    if ($isNew) {
        $t = New-WbTask -Title $r.Title -Due $r.Due -Notes $r.Notes
        $script:State.tasks = @($script:State.tasks) + @($t)
    }
    else {
        $dueChanged = ((Get-WbTaskDue $Task) -ne $r.Due)
        $Task.title = $r.Title; $Task.notes = $r.Notes; $Task.due = $r.Due.ToString('o')
        if ($bound) { $Task.autoSync = [bool]$r.AutoSync }
    }
    Save-State
    if ($isNew) { Set-TodoFilter 'All'; Select-TodoRow $t } else { Update-Todo }
    Update-Overview
}
function Update-TodoActions {
    $t=Get-SelectedTodo
    $script:Ui.TodoEdit.Enabled=($null -ne $t); $script:Ui.TodoDelete.Enabled=($null -ne $t)
    $script:Ui.TodoNand.Enabled=($null -ne $t -and $t.kind -eq 'NandEta' -and $null -ne $t.binding)
    $script:Ui.TodoArchiveAction.Enabled=($null -ne $t -and $t.done -and -not $script:ShowArchive)
    $script:Ui.TodoUnarchive.Enabled=($null -ne $t -and $script:ShowArchive)
}
function Build-Todo($Page) {
    $root=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=1;RowCount=5;Margin=(Pad 0)}
    foreach($h in @(68,42,42,28)){[void]$root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',$h)))};[void]$root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)));$Page.Controls.Add($root)
    $root.Controls.Add((New-PageHeader '待办' '管理个人事项、Bake 取样和 NAND 测试截止时间'),0,0)
    $filters=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=6;Margin=(Pad 0)}
    foreach($w in @(100,100,100,100)){[void]$filters.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',$w)))};[void]$filters.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100)));[void]$filters.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',130)))
    $script:Ui.FilterButtons=@{}; $i=0; foreach($entry in @(@('All','全部'),@('Today','本日'),@('Week','本周'),@('Overdue','逾期'))){$key=$entry[0];$button=New-Btn $entry[1] 0 0 96;$button.Dock='Fill';$button.Margin=(New-Object System.Windows.Forms.Padding(0,2,4,4));$button.AccessibleName=$entry[1];$button.Add_Click({param($s,$e) Set-TodoFilter $key}.GetNewClosure());$filters.Controls.Add($button,$i,0);$script:Ui.FilterButtons[$key]=$button;$i++}
    $search=New-Ctl System.Windows.Forms.TextBox @{Dock='Fill';Margin=(New-Object System.Windows.Forms.Padding(4,6,8,6))};$search.Add_TextChanged({if($script:Ui.TodoGrids){Update-Todo}});$filters.Controls.Add($search,4,0);$script:Ui.TodoSearch=$search
    $archive=New-Btn '查看归档' 0 0 126;$archive.Dock='Fill';$archive.Margin=(New-Object System.Windows.Forms.Padding(0,2,0,4));$archive.Add_Click({$script:ShowArchive=-not $script:ShowArchive;Update-Todo});$filters.Controls.Add($archive,5,0);$script:Ui.TodoArchive=$archive;$root.Controls.Add($filters,0,1)
    $tools=New-Ctl System.Windows.Forms.FlowLayoutPanel @{Dock='Fill';WrapContents=$false;Margin=(Pad 0)}
    $new=New-Btn '＋ 新建待办' 0 0 110 $true;$new.Add_Click({Save-Task $null}); $bake=New-Btn '＋ Bake 取样' 0 0 110;$bake.Add_Click({Save-Bake $null})
    $edit=New-Btn '编辑' 0 0 65;$edit.Add_Click({$t=Get-SelectedTodo;if($t){if($t.kind -eq 'Bake'){Save-Bake $t}else{Save-Task $t}}})
    $nand=New-Btn '查看 NAND' 0 0 100;$nand.Add_Click({$t=Get-SelectedTodo;if($t -and $t.binding){Open-Binding $t}})
    $a=New-Btn '归档' 0 0 65;$a.Add_Click({$t=Get-SelectedTodo;if($t -and $t.done){Set-TaskArchived $t $true;Update-Todo;Update-Overview}})
    $un=New-Btn '取消归档' 0 0 90;$un.Add_Click({$t=Get-SelectedTodo;if($t){Set-TaskArchived $t $false;Update-Todo;Update-Overview}})
    $del=New-Btn '删除' 0 0 65 'Danger';$del.Add_Click({$t=Get-SelectedTodo;if($t -and [System.Windows.Forms.MessageBox]::Show("删除待办「$($t.title)」？",'个人工作台','YesNo','Question') -eq 'Yes'){$script:State.tasks=@($script:State.tasks|Where-Object {$_.id -ne $t.id});Save-State;Update-Todo;Update-Overview}})
    foreach($button in $new,$bake,$edit,$nand,$a,$un,$del){$button.Margin=(New-Object System.Windows.Forms.Padding(0,2,6,4));$tools.Controls.Add($button)};$root.Controls.Add($tools,0,2)
    $tip=New-Object System.Windows.Forms.ToolTip;$tip.SetToolTip($a,'仅已完成项可归档');$script:Ui.TodoTip=$tip
    $script:Ui.TodoEdit=$edit;$script:Ui.TodoNand=$nand;$script:Ui.TodoArchiveAction=$a;$script:Ui.TodoUnarchive=$un;$script:Ui.TodoDelete=$del
    $banner=New-Lbl '归档模式：此处显示已归档事项，可选择取消归档。' 0 0 400 $script:Col.Orange;$banner.Dock='Fill';$banner.BackColor=$script:Col.WarnBg;$banner.Visible=$false;$script:Ui.ArchiveBanner=$banner;$root.Controls.Add($banner,0,3)
    $split=New-Object System.Windows.Forms.SplitContainer;$split.Dock='Fill';$split.Orientation='Horizontal';$split.SplitterWidth=6;$root.Controls.Add($split,0,4);$split.Add_Layout({param($s,$e) if(-not $s.Tag -and $s.Height -gt 150){$s.Tag='initialized';$s.SplitterDistance=[int](($s.Height-$s.SplitterWidth)/2)}})
    $script:Ui.TodoGrids=@{};$script:Ui.TodoTitles=@{};$i=0
    foreach($category in 'Test','Personal'){
        $area=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';RowCount=2;ColumnCount=1;Margin=(Pad 0)};[void]$area.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',34)));[void]$area.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)))
        $label=New-SectionLabel $(if($category -eq 'Test'){'测试项目'}else{'个人待办'});$script:Ui.TodoTitles[$category]=$label;$area.Controls.Add($label,0,0)
        $cols=@(@{Name='完成';Type='Check';Width=50},@{Name='标题';Width=300},@{Name='截止';Width=120},@{Name='状态';Width=75})
        if($category -eq 'Test'){$cols+=@(@{Name='来源';Width=100},@{Name='同步';Width=90})};$cols+=@(@{Name='备注';Width=150})
        $g=New-Grid $cols;$g.Add_CellContentClick({param($s,$e) Invoke-CheckClick $s $e});$g.Add_CellDoubleClick({param($s,$e) if($e.RowIndex -ge 0){$t=$s.Rows[$e.RowIndex].Tag;Post-Refresh ({Open-Task $t}.GetNewClosure())}})
        $g.Add_SelectionChanged({param($s,$e) if($script:UpdatingTodo){return};if($s.SelectedRows.Count){foreach($other in $script:Ui.TodoGrids.Values){if($other -ne $s){$other.ClearSelection()}}};Update-TodoActions})
        Add-TaskFormatting $g;Add-TaskMenu $g;$script:Ui.TodoGrids[$category]=$g;$area.Controls.Add((Wrap-Bordered $g),0,1); if($i -eq 0){$split.Panel1.Controls.Add($area)}else{$split.Panel2.Controls.Add($area)};$i++
    }
}
# ---------- Bake 样品 ----------
function Save-Bake($Task) {
    Show-Page 'Bake'; Load-Bake $Task; [void]$script:Ui.Bake.Sample.Focus()
}
function Update-Bake {
    $b=$script:Ui.Bake; if (-not $b -or $b.Loading) {return}
    foreach($x in $b.PrevTemp,$b.PrevDuration,$b.PrevUnit){$x.Enabled=$b.PrevOn.Checked}
    $custom=$b.FixedCondition.SelectedItem -eq '自定义时长' -or $b.FixedTemp.SelectedItem -eq '自定义'
    $b.Hours.Enabled=$custom;$b.Minutes.Enabled=$custom;$b.CustomTemp.Enabled=($b.FixedTemp.SelectedItem -eq '自定义')
    $b.Result=$null;$b.Save.Enabled=$false;$b.Details.Text='';$b.Warning.Text='';$b.Warning.BackColor=$script:Col.White
    $b.Guide.Text=if(-not $b.Sample.Text.Trim()){'请先在左侧填写「样品 / 批次」后保存提醒'}else{''}
    try {
        $dt=$b.Put.Value;$put=[datetimeoffset]$dt.Date.AddHours($dt.Hour).AddMinutes($dt.Minute)
        if($b.Mode -eq 'Stage') {
            $temp=ConvertFrom-BakeNumber $b.StageTemp.Text '本次烘烤温度';$ea=ConvertFrom-BakeNumber $b.Ea.Text '活化能 Ea'
            $target=@{tempC=(ConvertFrom-BakeNumber $b.TargetTemp.Text '目标温度');duration=(ConvertFrom-BakeNumber $b.TargetDuration.Text '目标时长');unit=[string]$b.TargetUnit.SelectedItem};$previous=$null
            if($b.PrevOn.Checked){$previous=@{tempC=(ConvertFrom-BakeNumber $b.PrevTemp.Text '上次温度');duration=(ConvertFrom-BakeNumber $b.PrevDuration.Text '上次时长');unit=[string]$b.PrevUnit.SelectedItem}}
            $calc=Get-BakeStage $target $previous $temp $ea
            $label=('按 {0:g} °C 折算：目标 {1:0.###} 分钟，已完成 {2:0.###} 分钟' -f $temp,$calc.Total,$calc.Credited)
            if($calc.Remaining -le 0){throw '累计目标已达到，无须再 Bake。'}
            $rounded=[math]::Ceiling($calc.Remaining);if($rounded -gt [int]::MaxValue){throw '剩余时长超出提醒范围。'};$minutes=[int]$rounded
            $data=@{sample=$b.Sample.Text.Trim();putIn=$put.ToString('o');tempC=$temp;condition='累计条件换算';minutes=$minutes;label=$label;stage=@{target=$target;previous=$previous;ea=$ea}}
        }else{
            $temp=if($b.FixedTemp.SelectedItem -eq '自定义'){ConvertFrom-BakeNumber $b.CustomTemp.Text '烘烤温度'}else{[int](([string]$b.FixedTemp.SelectedItem).Replace('°C',''))}
            if($custom){$duration=ConvertTo-BakeDuration $b.Hours.Text $b.Minutes.Text;if(-not $duration.Ok){throw $duration.Error};$minutes=$duration.Minutes;$label='自定义时长'}
            else{$preset=Find-BakePreset $script:Presets $temp ([string]$b.FixedCondition.SelectedItem);if(-not $preset){throw '请选择有效预设。'};$minutes=[int]$preset.minutes;$label="表值 $($preset.label)（$($preset.decimalHours) h）"}
            $data=@{sample=$b.Sample.Text.Trim();putIn=$put.ToString('o');tempC=$temp;condition=[string]$b.FixedCondition.SelectedItem;minutes=$minutes;label=$label}
        }
        $due=Get-BakeDue $put $minutes;$b.Result=@{Bake=$data;Due=$due};$b.Preview.Text=$due.ToString('yyyy-MM-dd HH:mm')+'（'+(Get-WeekdayCn $due)+'）';$b.Details.Text='本次需烘烤 '+(Format-WbDuration ($minutes*60.0))+"`r`n"+$label
        if($due.DayOfWeek -in @([DayOfWeek]::Saturday,[DayOfWeek]::Sunday) -or $due.TimeOfDay -ge [TimeSpan]::FromHours(21) -or $due.TimeOfDay -lt [TimeSpan]::FromMinutes(510)){$b.Warning.Text='预计取样时间在非工作时段（21:00–次日 08:30 或周末）。';$b.Warning.BackColor=$script:Col.WarnBg}
        $b.Save.Enabled=[bool]$data.sample
    }catch{$b.Preview.Text=$_.Exception.Message}
}
function Set-BakeMode([string]$Mode) {
    $b=$script:Ui.Bake;$b.Mode=$Mode;$b.StagePanel.Visible=($Mode -eq 'Stage');$b.FixedPanel.Visible=($Mode -eq 'Fixed');$b.TabStage.BackColor=if($Mode -eq 'Stage'){$script:Col.NavOn}else{$script:Col.White};$b.TabFixed.BackColor=if($Mode -eq 'Fixed'){$script:Col.NavOn}else{$script:Col.White};Update-Bake
}
function Load-Bake($Task) {
    $b=$script:Ui.Bake;$b.Loading=$true;$b.Task=$Task;$b.Save.Text=if($Task){'更新提醒'}else{'保存提醒'};$b.Heading.Text=if($Task){'编辑已存提醒'}else{'预计取样'};$b.View.Enabled=[bool]$Task
    $data=if($Task){$Task.bake}else{$null};$stage=if($data){$data.stage}else{$null};$b.Sample.Text=if($data){[string]$data.sample}else{''};$b.Put.Value=if($data){([datetimeoffset]::Parse([string]$data.putIn)).LocalDateTime}else{[datetime]::Now}
    $b.StageTemp.Text=if($stage){[string]$data.tempC}else{'125'};$b.Ea.Text=if($stage){[string]$stage.ea}else{'1.0'};$b.PrevOn.Checked=[bool]($stage -and $stage.previous)
    foreach($key in 'Target','Prev'){$saved=if($key -eq 'Target'){$stage.target}else{$stage.previous};$b[($key+'Temp')].Text=if($saved){[string]$saved.tempC}elseif($key -eq 'Target'){'40'}else{'125'};$b[($key+'Duration')].Text=if($saved){[string]$saved.duration}elseif($key -eq 'Target'){'1'}else{''};$b[($key+'Unit')].SelectedItem=if($saved){[string]$saved.unit}elseif($key -eq 'Target'){'年'}else{'小时'}}
    $tc=if($data){[double]$data.tempC}else{125};$b.FixedTemp.SelectedItem=if($tc -eq 125){'125°C'}elseif($tc -eq 100){'100°C'}else{'自定义'};$b.CustomTemp.Text=[string]$tc;$b.Hours.Text=if($data){[string][int][math]::Floor($data.minutes/60)}else{'0'};$b.Minutes.Text=if($data){[string]([int]$data.minutes%60)}else{'0'}
    $condition=if($data){[string]$data.condition}else{[string]$b.FixedCondition.Items[0]};if($b.FixedCondition.Items.Contains($condition)){$b.FixedCondition.SelectedItem=$condition}else{$b.FixedCondition.SelectedItem='自定义时长'}
    $b.Loading=$false;Set-BakeMode $(if($data -and -not $stage){'Fixed'}else{'Stage'})
}
function New-BakeRow($Label,$Controls) {
    $row=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=2;Margin=(Pad 0)};[void]$row.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',145)));[void]$row.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100)))
    $l=New-Lbl $Label 0 0 100;if($Label -like '*`**'){$l.ForeColor=$script:Col.Red};$l.Dock='Fill';$l.TextAlign='MiddleLeft';$row.Controls.Add($l,0,0);$row.Controls.Add($Controls,1,0);return $row
}
function New-BakeInput { return (New-Ctl System.Windows.Forms.TextBox @{Dock='Fill';Margin=(New-Object System.Windows.Forms.Padding(0,6,6,6))}) }
function New-BakeUnit { $c=New-Ctl System.Windows.Forms.ComboBox @{Dock='Fill';DropDownStyle='DropDownList';Margin=(New-Object System.Windows.Forms.Padding(0,5,0,5))};$c.Items.AddRange(@('分钟','小时','天','年'));return $c }
function Build-Bake($Page) {
    $b=@{Loading=$true;Mode='Stage';Task=$null};$script:Ui.Bake=$b
    $root=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=1;RowCount=3;Margin=(Pad 0)};[void]$root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',68)));[void]$root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',46)));[void]$root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)));$Page.Controls.Add($root);$root.Controls.Add((New-PageHeader 'Bake 取样' '按累计条件换算，或按预设和固定时长生成取样提醒'),0,0)
    $tabs=New-Ctl System.Windows.Forms.FlowLayoutPanel @{Dock='Fill';WrapContents=$false;Margin=(Pad 0)};$b.TabStage=New-Btn '累计条件换算（阿伦尼乌斯）' 0 0 228;$b.TabFixed=New-Btn '预设 / 固定时长' 0 0 154;$b.TabStage.Add_Click({Set-BakeMode 'Stage'});$b.TabFixed.Add_Click({Set-BakeMode 'Fixed'});$tabs.Controls.Add($b.TabStage);$tabs.Controls.Add($b.TabFixed);$root.Controls.Add($tabs,0,1)
    $columns=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=2;Margin=(Pad 0)};[void]$columns.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',56)));[void]$columns.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',44)));$root.Controls.Add($columns,0,2)
    $card=New-CardPanel;$card.Margin=(New-Object System.Windows.Forms.Padding(0,0,8,0));$left=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=1;RowCount=4;Padding=(Pad 12);Margin=(Pad 0)};foreach($h in @(36,42,42)){[void]$left.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',$h)))};[void]$left.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)));$card.Controls.Add($left);$columns.Controls.Add($card,0,0);$left.Controls.Add((New-SectionLabel '取样参数'),0,0)
    $b.Sample=New-BakeInput;$left.Controls.Add((New-BakeRow '样品 / 批次 *' $b.Sample),0,1)
    $putRow=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=2;Margin=(Pad 0)};[void]$putRow.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100)));[void]$putRow.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',70)));$b.Put=New-Ctl System.Windows.Forms.DateTimePicker @{Dock='Fill';Format='Custom';CustomFormat='yyyy-MM-dd HH:mm';Margin=(New-Object System.Windows.Forms.Padding(0,6,6,6))};$now=New-Btn '此刻' 0 0 65;$now.Dock='Fill';$now.Margin=(New-Object System.Windows.Forms.Padding(0,4,0,4));$now.Add_Click({$script:Ui.Bake.Put.Value=[datetime]::Now});$putRow.Controls.Add($b.Put,0,0);$putRow.Controls.Add($now,1,0);$left.Controls.Add((New-BakeRow '放入时间' $putRow),0,2)
    $modeHost=New-Object System.Windows.Forms.Panel;$modeHost.Dock='Fill';$left.Controls.Add($modeHost,0,3)
    $stage=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';RowCount=6;ColumnCount=1;Margin=(Pad 0)};for($i=0;$i -lt 5;$i++){[void]$stage.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',42)))};[void]$stage.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)));$b.StagePanel=$stage
    $b.StageTemp=New-BakeInput;$stage.Controls.Add((New-BakeRow '本次温度 (°C)' $b.StageTemp),0,0);$b.Ea=New-BakeInput;$stage.Controls.Add((New-BakeRow '活化能 Ea (eV)' $b.Ea),0,1)
    foreach($key in 'Target','Prev'){$r=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=3;Margin=(Pad 0)};[void]$r.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',45)));[void]$r.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',55)));[void]$r.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',88)));$b[($key+'Temp')]=New-BakeInput;$b[($key+'Duration')]=New-BakeInput;$b[($key+'Unit')]=New-BakeUnit;$r.Controls.Add($b[($key+'Temp')],0,0);$r.Controls.Add($b[($key+'Duration')],1,0);$r.Controls.Add($b[($key+'Unit')],2,0);$stage.Controls.Add((New-BakeRow $(if($key -eq 'Target'){'目标 °C / 时长'}else{'上次 °C / 时长'}) $r),0,$(if($key -eq 'Target'){2}else{4}))}
    $b.PrevOn=New-Ctl System.Windows.Forms.CheckBox @{Dock='Fill';Text='扣除已完成的累计 Bake';Margin=(New-Object System.Windows.Forms.Padding(145,0,0,0))};$stage.Controls.Add($b.PrevOn,0,3)
    $fixed=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';RowCount=5;ColumnCount=1;Margin=(Pad 0)};for($i=0;$i -lt 4;$i++){[void]$fixed.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',42)))};[void]$fixed.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)));$b.FixedPanel=$fixed
    $b.FixedTemp=New-Ctl System.Windows.Forms.ComboBox @{Dock='Fill';DropDownStyle='DropDownList';Margin=(New-Object System.Windows.Forms.Padding(0,5,0,5))};$b.FixedTemp.Items.AddRange(@('125°C','100°C','自定义'));$fixed.Controls.Add((New-BakeRow '烘烤温度' $b.FixedTemp),0,0)
    $b.CustomTemp=New-BakeInput;$fixed.Controls.Add((New-BakeRow '自定义温度 °C' $b.CustomTemp),0,1)
    $b.FixedCondition=New-Ctl System.Windows.Forms.ComboBox @{Dock='Fill';DropDownStyle='DropDownList';Margin=(New-Object System.Windows.Forms.Padding(0,5,0,5))};foreach($name in @($script:Presets|ForEach-Object {$_.condition}|Select-Object -Unique)){[void]$b.FixedCondition.Items.Add($name)};[void]$b.FixedCondition.Items.Add('自定义时长');$fixed.Controls.Add((New-BakeRow '使用工况' $b.FixedCondition),0,2)
    $time=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=4;Margin=(Pad 0)};foreach($w in @(1,0,1,0)){if($w){[void]$time.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',50)))}else{[void]$time.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',28)))}};$b.Hours=New-BakeInput;$b.Minutes=New-BakeInput;$time.Controls.Add($b.Hours,0,0);$hourLabel=New-Lbl '时' 0 0 28;$hourLabel.Dock='Fill';$hourLabel.TextAlign='MiddleLeft';$hourLabel.Margin=(Pad 0);$minuteLabel=New-Lbl '分' 0 0 28;$minuteLabel.Dock='Fill';$minuteLabel.TextAlign='MiddleLeft';$minuteLabel.Margin=(Pad 0);$time.Controls.Add($hourLabel,1,0);$time.Controls.Add($b.Minutes,2,0);$time.Controls.Add($minuteLabel,3,0);$fixed.Controls.Add((New-BakeRow '自定义时长' $time),0,3);$modeHost.Controls.Add($stage);$modeHost.Controls.Add($fixed)
    $card=New-CardPanel;$card.Margin=(New-Object System.Windows.Forms.Padding(8,0,0,0));$right=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';RowCount=7;ColumnCount=1;Padding=(Pad 12);Margin=(Pad 0)};foreach($h in @(36,136,45,44)){[void]$right.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',$h)))};[void]$right.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)));[void]$right.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',44)));[void]$right.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',46)));$card.Controls.Add($right);$columns.Controls.Add($card,1,0)
    $b.Heading=New-SectionLabel '预计取样';$right.Controls.Add($b.Heading,0,0);$result=New-CardPanel;$result.BackColor=$script:Col.SurfaceSubtle;$r=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';RowCount=2;ColumnCount=1;Padding=(New-Object System.Windows.Forms.Padding(4,8,4,8));Margin=(Pad 0)};[void]$r.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',36)));[void]$r.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)));$b.Preview=New-Lbl '' 0 0 100 $script:Col.Accent;$b.Preview.Dock='Fill';$b.Preview.Font=$script:FontKpi;$b.Details=New-Lbl '' 0 0 100 $script:Col.Gray;$b.Details.Dock='Fill';$r.Controls.Add($b.Preview,0,0);$r.Controls.Add($b.Details,0,1);$result.Controls.Add($r);$right.Controls.Add($result,0,1)
    $b.Guide=New-Lbl '' 0 0 100 $script:Col.Gray;$b.Guide.Dock='Fill';$right.Controls.Add($b.Guide,0,2);$b.Warning=New-Lbl '' 0 0 100 $script:Col.Orange;$b.Warning.Dock='Fill';$right.Controls.Add($b.Warning,0,3)
    $actions=New-Ctl System.Windows.Forms.FlowLayoutPanel @{Dock='Fill';WrapContents=$false;Margin=(Pad 0)};$b.Save=New-Btn '保存提醒' 0 0 94 $true;$fresh=New-Btn '新建取样' 0 0 92;$b.View=New-Btn '查看待办' 0 0 92;$actions.Controls.Add($b.Save);$actions.Controls.Add($fresh);$actions.Controls.Add($b.View);$right.Controls.Add($actions,0,5)
    $note=New-Lbl '累计换算按阿伦尼乌斯公式，1 年按 365 天；提醒时长向上取整到分钟。' 0 0 100 $script:Col.Gray;$note.Dock='Fill';$right.Controls.Add($note,0,6)
    foreach($c in $b.Sample,$b.StageTemp,$b.Ea,$b.TargetTemp,$b.TargetDuration,$b.PrevTemp,$b.PrevDuration,$b.CustomTemp,$b.Hours,$b.Minutes){$c.Add_TextChanged({Update-Bake})};foreach($c in $b.TargetUnit,$b.PrevUnit,$b.FixedTemp,$b.FixedCondition){$c.Add_SelectedIndexChanged({Update-Bake})};$b.Put.Add_ValueChanged({Update-Bake});$b.PrevOn.Add_CheckedChanged({Update-Bake})
    $b.Save.Add_Click({$b=$script:Ui.Bake;if($b.Result){$saved=Save-BakeReminder $b.Task $b.Result.Bake $b.Result.Due;if($saved){Load-Bake $saved;$b.Heading.Text='提醒已保存'}}});$fresh.Add_Click({Load-Bake $null});$b.View.Add_Click({if($script:Ui.Bake.Task){Show-BoundTodo $script:Ui.Bake.Task}});Load-Bake $null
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
function Get-NandSelection {
    $g=$script:Nand.ActiveSessionGrid
    if($g -and $g.CurrentCell){$off=$(if($g -eq $script:Ui.NandSessionGrid2){$script:Ui.NandSessionGrid.Rows.Count}else{0});return $off+$g.CurrentCell.RowIndex}
    return -1
}
function Set-NandSelection([int]$Index) {
    $left=$script:Ui.NandSessionGrid;$right=$script:Ui.NandSessionGrid2
    if($Index -lt 0 -or $Index -ge ($left.Rows.Count+$right.Rows.Count)){return}
    $g=$left;$local=$Index
    if($Index -ge $left.Rows.Count){$g=$right;$local=$Index-$left.Rows.Count}
    $left.ClearSelection();$right.ClearSelection()
    $g.CurrentCell=$g.Rows[$local].Cells[0];$g.Rows[$local].Selected=$true;$script:Nand.ActiveSessionGrid=$g
    if(-not $script:Nand.UpdatingList){Select-NandResult}
}
function Update-NandSegments {
    $left=$script:Ui.NandSessionGrid;$right=$script:Ui.NandSessionGrid2;$was=$script:Nand.UpdatingList;$script:Nand.UpdatingList=$true
    try{$left.Rows.Clear();$right.Rows.Clear();$script:Nand.ItemTexts=@();$etaCount=0
        $half=[Math]::Ceiling($script:Nand.Segments.Count/2)
        for($i=0;$i -lt $script:Nand.Segments.Count;$i++){$seg=$script:Nand.Segments[$i];$name=[IO.Path]::GetFileName($seg.SessionPath);$r=Get-NandResultForSegment $i;$die='—';$plan='—';$status='待计算';$eta='—'
            if($r -and $r.Error){$status='计算失败：'+$r.Error}elseif($r -and $r.Timing){$t=$r.Timing;$die=[string]$t.Die;$plan=[string]$t.Plan.Name;$status=if($t.Complete -and $t.Eta){'预计结束'}else{Get-PlanStatusText $t};if($t.Eta){$eta=Format-WbTime $t.Eta -Seconds;$etaCount++}}
            $g=$(if($i -lt $half){$left}else{$right})
            $index=$g.Rows.Add([object[]]@(($i+1),$name,$die,$status,$eta));$g.Rows[$index].Tag=$seg;$g.Rows[$index].Cells[1].ToolTipText=$plan;$script:Nand.ItemTexts+=('[{0}] {1} · Die {2} · {3} · {4} · {5}' -f ($i+1),$name,$die,$plan,$status,$eta)
        };$left.ClearSelection();$right.ClearSelection();$script:Ui.NSessionTitle.Text="Session 列表（共 $($script:Nand.Segments.Count) 项 · $etaCount 项已得出 ETA）"
    }finally{$script:Nand.UpdatingList=$was}
}
function Update-NandResultSummary {
    $u=$script:Ui;$t=$script:Nand.Timing
    if(-not $t){$u.NEta.Text='—';$u.NDie.Text='—';$u.NObs.Text='—';$u.NLast.Text='—';$u.NEtaSub.Text='';$u.NFlow.Text='';$u.NObsSub.Text='';$u.NLastSub.Text='';return}
    $u.NEta.Text=if($t.Eta){Format-WbTime $t.Eta}else{'暂无法估算'};$u.NEtaSub.Text=if($t.Eta){'剩余 '+(Format-WbDuration ($t.KnownSeconds+$t.ExternalWaitSeconds))}elseif($t.Unknown){'缺少估算依据'}else{'暂无 ETA'};$u.NTooltip.SetToolTip($u.NEtaSub,(Get-PlanStatusText $t))
    $u.NDie.Text='Die '+$t.Die;$u.NFlow.Text=[string]$t.FlowName;$u.NObs.Text=Format-WbDuration $t.ObservedSeconds;$u.NObsSub.Text='首末跨度 '+(Format-WbDuration $t.WallSeconds);$u.NLast.Text=if($t.LastEventTime){$t.LastEventTime.ToString('MM-dd HH:mm:ss')}else{'—'};$u.NLastSub.Text=[string]$t.LatestSessionName
}
function Select-NandResult {
    if($script:Nand.UpdatingList){return};$index=Get-NandSelection;$r=Get-NandResultForSegment $index
    if($r -and $r.Timing){$script:Nand.Timing=$r.Timing;Update-NandResultSummary;Update-NandView}else{Clear-NandResultView;Update-NandResultSummary;if($r -and $r.Error){$script:Ui.NDetail.Text='当前 session 计算失败：'+$r.Error}}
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
        $planRoot = [string]$script:State.settings.planRoot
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
                $localPath = Find-WbSessionPlanPath $session $searchFrom $planRoot
                if (-not $localPath -and $searchFrom -ne $plan.Path) { $localPath = Find-WbSessionPlanPath $session $plan.Path $planRoot }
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
        $selected = Get-NandSelection
        if ($selected -lt 0 -or $selected -ge $n.Segments.Count) { $selected = 0 }
        $script:Nand.UpdatingList = $true
        try { Update-NandSegments; Set-NandSelection $selected } finally { $script:Nand.UpdatingList = $false }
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
    $u=$script:Ui;$root=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=1;RowCount=5;Margin=(Pad 0)};foreach($h in @(52,44,140,70)){[void]$root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',$h)))};[void]$root.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)));$Page.Controls.Add($root)
    $actions=New-Ctl System.Windows.Forms.FlowLayoutPanel @{Dock='Fill';AutoSize=$true;WrapContents=$false;Margin=(Pad 0)}
    $choose=New-Btn '选择 session…' 0 0 125;$choose.Add_Click({$d=New-Object System.Windows.Forms.OpenFileDialog;try{$d.Filter='session 日志|session*.dat|所有文件|*.*';$d.Multiselect=$true;$last=[string]$script:State.settings.lastSessionDir;if([IO.Directory]::Exists($last)){$d.InitialDirectory=$last}elseif([IO.Directory]::Exists([string]$script:State.settings.logRoot)){$d.InitialDirectory=[string]$script:State.settings.logRoot};if($d.ShowDialog($script:Form) -eq 'OK'){$script:State.settings.lastSessionDir=[IO.Path]::GetDirectoryName($d.FileNames[0]);Save-State;$script:Nand.Segments=@();Add-NandSessions $d.FileNames 'Continue' ''}}finally{$d.Dispose()}})
    $resume=New-Btn '追加续跑段…' 0 0 125;$resume.Add_Click({Add-ResumeSegment});$u.NRecalc=New-Btn '重新计算' 0 0 104 $true;$u.NRecalc.Add_Click({Invoke-NandRecalc});foreach($button in $choose,$resume,$u.NRecalc){$actions.Controls.Add($button)};$header=New-PageHeader 'NAND 计时' '查看阶段进度与 ETA' $actions;$root.Controls.Add($header,0,0)
    $card=New-CardPanel;$row=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=7;Padding=(New-Object System.Windows.Forms.Padding(6,0,6,0));Margin=(Pad 0)};foreach($w in @(80,0,80,10,96,68,45)){if($w -eq 0){[void]$row.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100)))}else{[void]$row.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',$w)))}}
    $l=New-Lbl '测试 JSON' 0 0 80;$l.Dock='Fill';$l.TextAlign='MiddleLeft';$row.Controls.Add($l,0,0);$u.NJson=New-Ctl System.Windows.Forms.TextBox @{Dock='Fill';ReadOnly=$true;Margin=(New-Object System.Windows.Forms.Padding(0,8,4,8))};$row.Controls.Add($u.NJson,1,0)
    $browse=New-Btn '浏览…' 0 0 76;$browse.Dock='Fill';$browse.Margin=(New-Object System.Windows.Forms.Padding(0,5,4,5));$browse.Add_Click({$p=Pick-File '测试 JSON|*.json|所有文件|*.*' $script:Ui.NJson.Text ([string]$script:State.settings.lastJsonDir);if($p){$script:Ui.NJson.Text=$p;$script:State.settings.lastJsonDir=[IO.Path]::GetDirectoryName($p);Save-State}});$row.Controls.Add($browse,2,0)
    $wait=New-Lbl '计划外等待' 0 0 96;$wait.Dock='Fill';$wait.TextAlign='MiddleLeft';$row.Controls.Add($wait,4,0);$u.NExt=New-Ctl System.Windows.Forms.TextBox @{Dock='Fill';Margin=(New-Object System.Windows.Forms.Padding(0,8,4,8))};$row.Controls.Add($u.NExt,5,0);$l=New-Lbl '分钟' 0 0 40;$l.Dock='Fill';$l.TextAlign='MiddleLeft';$row.Controls.Add($l,6,0);$tip=New-Object System.Windows.Forms.ToolTip;$tip.SetToolTip($wait,'外部 Bake、换温等等待时间，不计入机台有效观测。');$tip.SetToolTip($u.NExt,'外部 Bake、换温等等待时间，不计入机台有效观测。');$u.NTooltip=$tip;$card.Controls.Add($row);$root.Controls.Add($card,0,1)
    $sessions=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=1;RowCount=2;Margin=(Pad 0)};[void]$sessions.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',24)));[void]$sessions.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)))
    $bar=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=3;Margin=(Pad 0)};[void]$bar.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100)));[void]$bar.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',88)));[void]$bar.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',62)));$u.NSessionTitle=New-Lbl 'Session 列表（共 0 项 · 0 项已得出 ETA）' 0 0 100;$u.NSessionTitle.Dock='Fill';$bar.Controls.Add($u.NSessionTitle,0,0)
    $remove=New-Btn '移除选中' 0 0 84;$remove.Dock='Fill';$remove.Margin=(Pad 0);$remove.Add_Click({$i=Get-NandSelection;if($i -ge 0){$keep=@();for($k=0;$k -lt $script:Nand.Segments.Count;$k++){if($k -ne $i){$keep+=$script:Nand.Segments[$k]}};$script:Nand.Segments=$keep;$script:Nand.Results=@();Clear-NandResultView;Update-NandSegments;Update-NandResultSummary}});$bar.Controls.Add($remove,1,0)
    $clear=New-Btn '清空' 0 0 58;$clear.Dock='Fill';$clear.Margin=(Pad 0);$clear.Add_Click({$script:Nand.Segments=@();$script:Nand.Results=@();$script:Nand.Timing=$null;$script:Nand.Estimates=@{};$script:Ui.NJson.Text='';$script:Ui.NExt.Text='';Clear-NandResultView;Update-NandSegments;Update-NandResultSummary;$script:Ui.NStatus.Text='请选择 session 日志和测试 JSON。'});$bar.Controls.Add($clear,2,0);$sessions.Controls.Add($bar,0,0)
    $sessionCols=@(@{Name='#';Width=28},@{Name='文件名';Width=150},@{Name='Die';Width=44},@{Name='状态';Width=96},@{Name='预计结束 (ETA)';Width=110})
    $onSessionCell={param($s,$e) $script:Nand.ActiveSessionGrid=$s;$other=$(if($s -eq $script:Ui.NandSessionGrid){$script:Ui.NandSessionGrid2}else{$script:Ui.NandSessionGrid});if($other){$other.ClearSelection()};Select-NandResult}
    $pair=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=2;Margin=(Pad 0)};[void]$pair.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',50)));[void]$pair.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',50)))
    $g=New-Grid $sessionCols;$g2=New-Grid $sessionCols
    foreach($sg in $g,$g2){$sg.RowTemplate.Height=26;$sg.ColumnHeadersHeight=28;$sg.Add_CurrentCellChanged($onSessionCell)}
    $u.NandSessionGrid=$g;$u.NandSessionGrid2=$g2
    $w1=Wrap-Bordered $g;$w1.Margin=(New-Object System.Windows.Forms.Padding(0,0,3,0));$w2=Wrap-Bordered $g2;$w2.Margin=(New-Object System.Windows.Forms.Padding(3,0,0,0))
    $pair.Controls.Add($w1,0,0);$pair.Controls.Add($w2,1,0);$sessions.Controls.Add($pair,0,1);$root.Controls.Add($sessions,0,2)
    $card=New-CardPanel;$summary=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=5;RowCount=3;Padding=(New-Object System.Windows.Forms.Padding(6,2,6,2));Margin=(Pad 0)};for($i=0;$i -lt 4;$i++){[void]$summary.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',25)))};[void]$summary.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',134)));foreach($h in @(18,24,24)){[void]$summary.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',$h)))}
    $names=@('预计结束 (ETA)','Die / 流程','机台有效观测','最后记录');$values=@();$subs=@();for($i=0;$i -lt 4;$i++){$l=New-Lbl $names[$i] 0 0 50 $script:Col.Gray;$l.Dock='Fill';$l.Font=$script:FontSmall;$l.Margin=(Pad 0);$summary.Controls.Add($l,$i,0);$v=New-Lbl '—' 0 0 60;$v.Dock='Fill';$v.Margin=(Pad 0);$v.Font=New-Object System.Drawing.Font('Microsoft YaHei UI', 12.5, [System.Drawing.FontStyle]::Bold);$summary.Controls.Add($v,$i,1);$small=New-Lbl '' 0 0 50 $script:Col.Gray;$small.Dock='Fill';$small.Font=$script:FontSmall;$small.Margin=(Pad 0);$summary.Controls.Add($small,$i,2);$values+=,$v;$subs+=,$small}
    $u.NEta=$values[0];$u.NDie=$values[1];$u.NObs=$values[2];$u.NLast=$values[3];$u.NEtaSub=$subs[0];$u.NFlow=$subs[1];$u.NObsSub=$subs[2];$u.NLastSub=$subs[3];$u.NStatus=$u.NEtaSub
    $u.NBind=New-Btn '一键转待办' 0 0 130;$u.NBind.Dock='Fill';$u.NBind.Margin=(Pad 0);$u.NBind.Add_Click({Bind-EtaTask});$summary.Controls.Add($u.NBind,4,0);$summary.SetRowSpan($u.NBind,2)
    $u.NBindConfirm=New-Btn '确认并转待办…' 0 0 130;$u.NBindConfirm.Dock='Fill';$u.NBindConfirm.Margin=(Pad 0);$u.NBindConfirm.Add_Click({Bind-EtaTask -ConfirmOptions});$summary.Controls.Add($u.NBindConfirm,4,2);$card.Controls.Add($summary);$root.Controls.Add($card,0,3)
    $split=New-Object System.Windows.Forms.SplitContainer;$split.Dock='Fill';$split.Orientation='Horizontal';$split.SplitterWidth=6;$split.Add_SizeChanged({param($s,$e) if(-not $s.Panel2Collapsed -and $s.Height -gt 160){$space=$s.Height-$s.SplitterWidth;$diag=[Math]::Max(150,[Math]::Min(320,[int]($space*0.42)));$distance=[Math]::Min($space-$s.Panel2MinSize,[Math]::Max($s.Panel1MinSize,$space-$diag));if($distance -gt 0){$s.SplitterDistance=$distance}}});$u.NSplit=$split;$root.Controls.Add($split,0,4)
    $top=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=1;RowCount=2;Margin=(Pad 0)};[void]$top.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',30)));[void]$top.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)))
    $cap=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=2;Margin=(Pad 0)};[void]$cap.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100)));[void]$cap.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',110)));$cap.Controls.Add((New-SectionLabel '阶段进度'),0,0);$toggle=New-Btn '收起诊断' 0 0 106;$toggle.Dock='Fill';$toggle.Margin=(Pad 0);$toggle.Add_Click({param($s,$e) $sp=$script:Ui.NSplit;$sp.Panel2Collapsed=-not $sp.Panel2Collapsed;$s.Text=if($sp.Panel2Collapsed){'展开诊断'}else{'收起诊断'}});$cap.Controls.Add($toggle,1,0);$top.Controls.Add($cap,0,0)
    $g=New-Grid @(@{Name='#';Width=30},@{Name='阶段';Width=260},@{Name='类型';Width=50},@{Name='完成 / 目标';Width=100;Align='MiddleRight'},@{Name='观测起止';Width=150},@{Name='已观测';Width=92;Align='MiddleRight'},@{Name='剩余';Width=92;Align='MiddleRight'},@{Name='状态';Width=70},@{Name='预计(分)';Width=78;Edit=$true;Align='MiddleRight'}) $true
    $g.RowTemplate.Height=26; $g.ColumnHeadersHeight=28; $g.Add_SelectionChanged({Update-NandDetail});$g.Add_CellFormatting({param($s,$e) if($e.RowIndex -lt 0){return};$cell=$s.Rows[$e.RowIndex].Cells[$e.ColumnIndex];if($e.ColumnIndex -eq 8 -and -not $cell.ReadOnly){$e.CellStyle.BackColor=$script:Col.EditBg;if(-not $e.Value){$e.Value='可填写';$e.CellStyle.ForeColor=$script:Col.Done;$e.FormattingApplied=$true}};if($e.ColumnIndex -eq 7){$v=[string]$e.Value;$e.CellStyle.ForeColor=if($v -match '完成'){$script:Col.Green}elseif($v -match '估算|填写'){$script:Col.Accent}elseif($v -match '确认|未知'){$script:Col.Orange}else{$script:Col.Gray}}})
    $g.Add_CellEndEdit({param($s,$e) if($e.ColumnIndex -ne 8 -or $e.RowIndex -lt 0){return};$st=$s.Rows[$e.RowIndex].Tag;$v=0.0;$raw=[string]$s.Rows[$e.RowIndex].Cells[8].Value;if($raw.Trim() -eq ''){$script:Nand.Estimates.Remove($st.Key)}elseif([double]::TryParse($raw,[Globalization.NumberStyles]::Float,[Globalization.CultureInfo]::InvariantCulture,[ref]$v) -and $v -gt 0){$script:Nand.Estimates[$st.Key]=$v}else{[System.Windows.Forms.MessageBox]::Show('请输入大于 0 的分钟数。','个人工作台');return};Post-Refresh {Invoke-NandRecalc}});$u.NandGrid=$g;$top.Controls.Add((Wrap-Bordered $g),0,1);$split.Panel1.Controls.Add($top)
    $bottom=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=1;RowCount=2;Margin=(Pad 0)};[void]$bottom.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',28)));[void]$bottom.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)));$bottom.Controls.Add((New-SectionLabel '依据与诊断'),0,0);$u.NDetail=New-Ctl System.Windows.Forms.TextBox @{Dock='Fill';Multiline=$true;ReadOnly=$true;ScrollBars='Vertical';BackColor=$script:Col.White;BorderStyle='None';Margin=(Pad 0)};$bottom.Controls.Add((Wrap-Bordered $u.NDetail),0,1);$split.Panel2.Controls.Add($bottom)
    foreach($inputBox in $u.NJson,$u.NExt){$inputBox.Add_TextChanged({if(-not $script:Nand.Results.Count){return};$script:Nand.Results=@();Clear-NandResultView;Update-NandSegments;Update-NandResultSummary;$script:Ui.NStatus.Text='输入已更改，请重新计算。'})};Update-NandBindActions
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
    $f=New-Dlg '追加续跑段' 640 235
    $layout=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=3;RowCount=5;Padding=(Pad 14);Margin=(Pad 0)};[void]$layout.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',132)));[void]$layout.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100)));[void]$layout.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',80)));foreach($h in @(38,38,38,42,44)){[void]$layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',$h)))};$f.Controls.Add($layout)
    $sess=New-Ctl System.Windows.Forms.TextBox @{Dock='Fill';ReadOnly=$true;Margin=(New-Object System.Windows.Forms.Padding(0,6,6,6))};$json=New-Ctl System.Windows.Forms.TextBox @{Dock='Fill';ReadOnly=$true;Margin=(New-Object System.Windows.Forms.Padding(0,6,6,6))};$rel=New-Ctl System.Windows.Forms.ComboBox @{Dock='Fill';DropDownStyle='DropDownList';Margin=(New-Object System.Windows.Forms.Padding(0,5,0,5))};[void]$rel.Items.Add('继续原计划（cycle 延续累计）');[void]$rel.Items.Add('新脚本段（使用本段 JSON 目标）')
    foreach($pair in @(@('session 文件',0),@('本段 JSON',1),@('与前面日志的关系',2))){$l=New-Lbl $pair[0] 0 0 130;$l.Dock='Fill';$l.TextAlign='MiddleLeft';$layout.Controls.Add($l,0,$pair[1])};$layout.Controls.Add($sess,1,0);$layout.Controls.Add($json,1,1);$layout.Controls.Add($rel,1,2);$layout.SetColumnSpan($rel,2)
    $bs=New-Btn '浏览…' 0 0 76;$bs.Dock='Fill';$bs.Margin=(New-Object System.Windows.Forms.Padding(0,3,0,3));$bs.Tag=@{TextBox=$sess;Filter='session 日志|session*.dat|所有文件|*.*';DirectoryKey='lastSessionDir'};$bs.Add_Click({param($s,$e) Select-ResumeFile $s});$layout.Controls.Add($bs,2,0)
    $bj=New-Btn '浏览…' 0 0 76;$bj.Dock='Fill';$bj.Margin=(New-Object System.Windows.Forms.Padding(0,3,0,3));$bj.Tag=@{TextBox=$json;Filter='测试 JSON|*.json|所有文件|*.*';DirectoryKey='lastJsonDir'};$bj.Add_Click({param($s,$e) Select-ResumeFile $s});$layout.Controls.Add($bj,2,1)
    $hint=New-Lbl '继续原计划沿用原 JSON；换用新 JSON 时请选择新脚本段。' 0 0 400 $script:Col.Gray;$hint.Dock='Fill';$layout.Controls.Add($hint,1,3);$layout.SetColumnSpan($hint,2)
    $rel.Add_SelectedIndexChanged({param($s,$e) $json.Enabled=($s.SelectedIndex -eq 1);$bj.Enabled=$json.Enabled}.GetNewClosure());$rel.SelectedIndex=0
    $buttons=New-Ctl System.Windows.Forms.FlowLayoutPanel @{Dock='Fill';FlowDirection='RightToLeft';WrapContents=$false;Margin=(Pad 0)};$cancel=New-Btn '取消' 0 0 80;$cancel.DialogResult='Cancel';$ok=New-Btn '追加' 0 0 80 $true;$buttons.Controls.Add($cancel);$buttons.Controls.Add($ok);$layout.Controls.Add($buttons,1,4);$layout.SetColumnSpan($buttons,2);$f.CancelButton=$cancel
    $ok.Add_Click({param($s,$e) if(-not $sess.Text -or -not [IO.File]::Exists($sess.Text)){[Windows.Forms.MessageBox]::Show('请选择存在的 session 文件。','个人工作台');return};$isSeg=($rel.SelectedIndex -eq 1);if($isSeg -and -not [IO.File]::Exists($json.Text)){[Windows.Forms.MessageBox]::Show('新脚本段需要选择存在的 JSON。','个人工作台');return};$f.Tag=@{SessionPath=$sess.Text;Json=$(if($isSeg){$json.Text}else{''});Relation=$(if($isSeg){'NewSegment'}else{'Continue'})};$f.DialogResult='OK'}.GetNewClosure())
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
        $selected = Get-NandSelection
        if ($selected -lt 0) { $selected = $script:Nand.Segments.Count - 1 }
        $chainId = $script:Nand.Segments[$selected].ChainId
        if (-not $chainId) { $chainId = [guid]::NewGuid().ToString('N'); $script:Nand.Segments[$selected].ChainId = $chainId }
        Add-NandSessions @($r.SessionPath) $r.Relation $r.Json $chainId
        Set-NandSelection ($script:Nand.Segments.Count - 1)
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
    $f=New-Dlg '确认并转待办' 560 290;$layout=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=2;RowCount=5;Padding=(Pad 14);Margin=(Pad 0)};[void]$layout.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',90)));[void]$layout.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100)));foreach($h in @(38,56,68,44,44)){[void]$layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',$h)))};$f.Controls.Add($layout)
    $l=New-Lbl '标题' 0 0 80;$l.Dock='Fill';$layout.Controls.Add($l,0,0);$title=New-Ctl System.Windows.Forms.TextBox @{Dock='Fill';Text=$DefaultTitle;Margin=(New-Object System.Windows.Forms.Padding(0,5,0,5))};$layout.Controls.Add($title,1,0)
    $info=New-Lbl "截止：$(Format-WbTime $t.Eta -Seconds)   最近检查点：$(Format-WbTime $t.LastEventTime -Seconds)" 0 0 300 $script:Col.Gray;$info.Dock='Fill';$info.BackColor=$script:Col.SurfaceSubtle;$layout.Controls.Add($info,1,1)
    $l=New-Lbl '备注（可选）' 0 0 80;$l.Dock='Fill';$layout.Controls.Add($l,0,2);$notes=New-Ctl System.Windows.Forms.TextBox @{Dock='Fill';Multiline=$true;ScrollBars='Vertical'};$layout.Controls.Add((Wrap-Bordered $notes),1,2)
    $chk=New-Ctl System.Windows.Forms.CheckBox @{Dock='Fill';Text='每 30 分钟检查日志，能重算时自动更新截止时间';Checked=$true};$layout.Controls.Add($chk,1,3)
    $buttons=New-Ctl System.Windows.Forms.FlowLayoutPanel @{Dock='Fill';FlowDirection='RightToLeft';WrapContents=$false;Margin=(Pad 0)};$cancel=New-Btn '取消' 0 0 80;$cancel.DialogResult='Cancel';$ok=New-Btn '创建' 0 0 80 $true;$buttons.Controls.Add($cancel);$buttons.Controls.Add($ok);$layout.Controls.Add($buttons,1,4);$f.CancelButton=$cancel
    $ok.Add_Click({param($s,$e) if(-not $title.Text.Trim()){[Windows.Forms.MessageBox]::Show('请填写标题。','个人工作台');return};$f.Tag=@{Title=$title.Text.Trim();AutoSync=$chk.Checked;Notes=$notes.Text};$f.DialogResult='OK'}.GetNewClosure())
    try{if($f.ShowDialog($script:Form) -eq 'OK'){return $f.Tag}}finally{$f.Dispose()}
}
function Bind-EtaTask([switch]$ConfirmOptions) {
    $t = $script:Nand.Timing
    if ($null -eq $t) { return }
    $existing = Find-BoundTask (Get-NandKey $t)
    if ($existing) { Update-NandBindActions; Show-BoundTodo $existing; return }
    if (-not $t.Complete -or -not $t.Eta) { return }
    $title = "Die$($t.Die) $($t.FlowName)（$($t.Plan.Name)）"
    $autoSync = $true; $taskNotes = ''
    if ($ConfirmOptions) {
        $options = Get-EtaTaskOptions $t $title
        if (-not $options) { return }
        $title = $options.Title; $autoSync = $options.AutoSync; $taskNotes = $options.Notes
    }
    $segs = @()
    foreach ($s in (@($t.PreviousSegments) + @($t.Chain))) {
        $json = $(if ($s.Plan) { $s.Plan.Path } elseif ($segs.Count -eq 0 -and $s.BasePlan) { $s.BasePlan.Path } else { '' })
        $segs += @{ sessionPath = $s.Session.Path; relation = $s.Relation; json = $json }
    }
    $scriptText = [string]$t.Chain[0].Session.Script
    if (-not $scriptText) { $scriptText = $t.Plan.Path }
    $binding = @{ die = [string]$t.Die; script = $scriptText; planPath = $t.Plan.Path; planHash = $t.Plan.Sha256; segments = $segs; lastEventTime = $t.LastEventTime.ToString('o'); eta = $null; pending = $null; pendingSession = $null }
    $task = New-WbTask -Title $title -Due ([datetimeoffset]$t.Eta) -Kind 'NandEta' -Binding $binding -AutoSync $autoSync -Notes $taskNotes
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
    $script:Ui.SLast.Text = '打开时检查一次，之后每 30 分钟检查；上次检查：' + $last
    $msgs = @($script:State.syncMessages)
    if ($msgs.Count -eq 0) { $script:Ui.SMsg.Text = '（暂无）' } else { $script:Ui.SMsg.Text = ($msgs -join "`r`n") }
    $root = [string]$script:State.settings.logRoot
    $script:Ui.STest.ForeColor = $script:Col.Gray
    if ($root -and [System.IO.Directory]::Exists($root)) { $script:Ui.STest.Text = '目录可以访问'; $script:Ui.STest.ForeColor = $script:Col.Green }
    elseif ($root) { $script:Ui.STest.Text = "无法访问：$root（已保留上次 ETA）"; $script:Ui.STest.ForeColor = $script:Col.Orange }
    else { $script:Ui.STest.Text = '尚未设置；只扫描该目录及其子目录中的 session*.dat。' }
    Update-StatusBar
}
function Build-Settings($Page) {
    $layout=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=1;RowCount=4;Margin=(Pad 0)}
    foreach($h in @(68,190)){[void]$layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',$h)))};[void]$layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)));[void]$layout.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',132)));$Page.Controls.Add($layout)
    $layout.Controls.Add((New-PageHeader '设置' '配置统一日志目录，查看自动同步结果和本地数据位置'),0,0)
    $card=New-CardPanel;$card.Margin=(New-Object System.Windows.Forms.Padding(0,0,0,8));$box=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=1;RowCount=4;Padding=(New-Object System.Windows.Forms.Padding(12));Margin=(Pad 0)};foreach($h in @(32,42,38,42)){[void]$box.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',$h)))};$card.Controls.Add($box);$layout.Controls.Add($card,0,1)
    $box.Controls.Add((New-SectionLabel '日志同步设置'),0,0)
    $row=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=4;Margin=(Pad 0)};[void]$row.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',100)));[void]$row.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100)));[void]$row.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',86)));[void]$row.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',96)))
    $l=New-Lbl '统一日志目录' 0 0 100;$l.Dock='Fill';$l.TextAlign='MiddleLeft';$row.Controls.Add($l,0,0)
    $input=New-Ctl System.Windows.Forms.TextBox @{Dock='Fill';Margin=(New-Object System.Windows.Forms.Padding(0,6,6,6))};$script:Ui.SRoot=$input;$row.Controls.Add($input,1,0)
    $browse=New-Btn '浏览…' 0 0 80;$browse.Dock='Fill';$browse.Margin=(New-Object System.Windows.Forms.Padding(0,3,4,3));$browse.Add_Click({$d=New-Object System.Windows.Forms.FolderBrowserDialog;try{$d.Description='选择统一日志目录';if([IO.Directory]::Exists($script:Ui.SRoot.Text)){$d.SelectedPath=$script:Ui.SRoot.Text};if($d.ShowDialog($script:Form) -eq 'OK'){$script:Ui.SRoot.Text=$d.SelectedPath}}finally{$d.Dispose()}});$row.Controls.Add($browse,2,0)
    $open=New-Btn '打开目录' 0 0 90;$open.Dock='Fill';$open.Margin=(New-Object System.Windows.Forms.Padding(0,3,0,3));$open.Add_Click({$path=$script:Ui.SRoot.Text.Trim();if([IO.Directory]::Exists($path)){Start-Process explorer.exe -ArgumentList ('"'+$path+'"')}else{[System.Windows.Forms.MessageBox]::Show('目录不存在或无法访问。','个人工作台')}});$row.Controls.Add($open,3,0);$box.Controls.Add($row,0,1)
    $desc=New-Lbl '打开时检查一次，之后每 30 分钟检查；上次检查：' 0 0 400 $script:Col.Gray;$desc.Dock='Fill';$script:Ui.SLast=$desc;$box.Controls.Add($desc,0,2)
    $action=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';ColumnCount=2;Margin=(Pad 0)};[void]$action.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute',190)));[void]$action.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100)))
    $save=New-Btn '保存目录并立即检查' 0 0 185 $true;$save.Dock='Fill';$save.Margin=(New-Object System.Windows.Forms.Padding(0,3,8,3));$save.Add_Click({$script:State.settings.logRoot=$script:Ui.SRoot.Text.Trim();$script:Sync.Cache=@{};Save-State;Start-SyncScan $false;Update-Settings});$action.Controls.Add($save,0,0)
    $input.Add_KeyDown({param($s,$e) if($e.KeyCode -eq 'Enter'){$script:State.settings.logRoot=$s.Text.Trim();$script:Sync.Cache=@{};Save-State;Start-SyncScan $false;Update-Settings;$e.SuppressKeyPress=$true}})
    $test=New-Lbl '' 0 0 200 $script:Col.Gray;$test.Dock='Fill';$test.TextAlign='MiddleLeft';$script:Ui.STest=$test;$action.Controls.Add($test,1,0);$box.Controls.Add($action,0,3)
    $card=New-CardPanel;$card.Margin=(New-Object System.Windows.Forms.Padding(0,0,0,8));$box=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';RowCount=2;ColumnCount=1;Padding=(New-Object System.Windows.Forms.Padding(12));Margin=(Pad 0)};[void]$box.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',32)));[void]$box.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',100)));$box.Controls.Add((New-SectionLabel '最近检查结果'),0,0);$msg=New-Ctl System.Windows.Forms.TextBox @{Dock='Fill';Multiline=$true;ReadOnly=$true;ScrollBars='Vertical';BackColor=$script:Col.White;BorderStyle='None';Margin=(Pad 0)};$box.Controls.Add($msg,0,1);$script:Ui.SMsg=$msg;$card.Controls.Add($box);$layout.Controls.Add($card,0,2)
    $card=New-CardPanel;$box=New-Ctl System.Windows.Forms.TableLayoutPanel @{Dock='Fill';RowCount=3;ColumnCount=2;Padding=(New-Object System.Windows.Forms.Padding(12));Margin=(Pad 0)};[void]$box.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent',100)));[void]$box.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('AutoSize')));foreach($h in @(32,32,38)){[void]$box.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute',$h)))}
    $box.Controls.Add((New-SectionLabel '本地数据与备份'),0,0)
    $rec='';if($script:Load.Recovered){$rec='主状态文件无法读取，已从上一份备份恢复。'}elseif($script:Load.Errors.Count -gt 0){$rec='状态文件无法读取且没有可用备份，已新建空状态。'};$warn=New-Lbl $rec 0 0 200 $script:Col.Orange;$warn.Dock='Fill';$box.Controls.Add($warn,0,1);$box.SetColumnSpan($warn,2)
    $data=New-Lbl "数据位置：$script:StateDir" 0 0 300 $script:Col.Gray;$data.Dock='Fill';$data.TextAlign='MiddleLeft';$dataTip=New-Object System.Windows.Forms.ToolTip;$dataTip.SetToolTip($data,$script:StateDir);$script:Ui.DataPathTip=$dataTip;$box.Controls.Add($data,0,2)
    $buttons=New-Ctl System.Windows.Forms.FlowLayoutPanel @{Dock='Fill';AutoSize=$true;WrapContents=$false;Margin=(Pad 0)};$od=New-Btn '打开数据目录' 0 0 118;$od.Add_Click({if(-not [IO.Directory]::Exists($script:StateDir)){[void][IO.Directory]::CreateDirectory($script:StateDir)};Start-Process explorer.exe -ArgumentList ('"'+$script:StateDir+'"')});$cp=New-Btn '复制路径' 0 0 90;$cp.Add_Click({[System.Windows.Forms.Clipboard]::SetText($script:StateDir)});$buttons.Controls.Add($od);$buttons.Controls.Add($cp);$box.Controls.Add($buttons,1,2);$card.Controls.Add($box);$layout.Controls.Add($card,0,3)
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
    $script:Ui.StripPanel.Height = 44; $script:Ui.StripPanel.Visible = $true
}
function Hide-Strip { $script:Ui.StripPanel.Visible = $false; $script:Ui.StripPanel.Height = 0 }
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
    $form.Size = (Sz ([Math]::Min(1320, [int]($work.Width * 0.90))) ([Math]::Min(860, [int]($work.Height * 0.90))))
    $form.MinimumSize = (Sz ([Math]::Min(1020, $work.Width - 20)) ([Math]::Min(660, $work.Height - 20)))
    $form.KeyPreview = $true
    $form.StartPosition = 'CenterScreen'; $form.BackColor = $script:Col.Bg
    $script:Form = $form

    $right = New-Ctl System.Windows.Forms.Panel @{ Dock = 'Fill'; BackColor = $script:Col.Bg }
    $status = New-Ctl System.Windows.Forms.Label @{ Dock = 'Bottom'; Height = 30; Padding = (New-Object System.Windows.Forms.Padding(24, 0, 16, 0)); Text = ''; ForeColor = $script:Col.Gray; BackColor = $script:Col.White; TextAlign = 'MiddleLeft'; AutoEllipsis = $true }
    $strip = New-Ctl System.Windows.Forms.TableLayoutPanel @{ Dock = 'Top'; Height = 0; Visible = $false; BackColor = $script:Col.WarnBg; ColumnCount = 3; RowCount = 1 }
    $strip.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 100)))
    $strip.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('AutoSize')))
    $strip.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('AutoSize')))
    $stripLbl = New-Ctl System.Windows.Forms.Label @{ Dock = 'Fill'; Padding = (New-Object System.Windows.Forms.Padding(24, 0, 12, 0)); Text = ''; AutoSize = $false; AutoEllipsis = $true; TextAlign = 'MiddleLeft'; ForeColor = $script:Col.Orange }
    $stripBtn = New-Btn '查看待办' 0 0 90
    $stripBtn.Height = 28; $stripBtn.Anchor = 'None'; $stripBtn.Margin = (New-Object System.Windows.Forms.Padding(4, 0, 8, 0))
    $stripBtn.Add_Click({ param($s, $e) Show-Page 'Todo'; Set-TodoFilter 'Overdue'; Hide-Strip })
    $stripOk = New-Btn '知道了' 0 0 70
    $stripOk.Height = 28; $stripOk.Anchor = 'None'; $stripOk.Margin = (New-Object System.Windows.Forms.Padding(0, 0, 12, 0))
    $stripOk.Add_Click({ param($s, $e) Hide-Strip })
    $strip.Controls.Add($stripLbl, 0, 0)
    $strip.Controls.Add($stripBtn, 1, 0); $strip.Controls.Add($stripOk, 2, 0)
    $content = New-Object System.Windows.Forms.Panel
    $content.Dock = 'Fill'; $content.Padding = (Pad 0); $content.BackColor = $script:Col.Bg
    $statusLine=New-Ctl System.Windows.Forms.Panel @{ Dock='Bottom'; Height=1; BackColor=$script:Col.Line }
    $right.Controls.Add($content); $right.Controls.Add($strip); $right.Controls.Add($statusLine); $right.Controls.Add($status)
    $nav = New-Ctl System.Windows.Forms.Panel @{ Dock = 'Left'; Width = 196; BackColor = $script:Col.White }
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
    $navRows=New-Ctl System.Windows.Forms.TableLayoutPanel @{ Location=(Pt 12 118); Size=(Sz 172 250); Anchor='Top,Left,Right'; ColumnCount=1; RowCount=5; Margin=(Pad 0) }
    for ($i=0; $i -lt 5; $i++) { [void]$navRows.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Percent',20))) }
    $i=0
    foreach ($p in @(@('Overview','总览'),@('Nand','NAND 计时'),@('Bake','Bake 取样'),@('Todo','待办'),@('Settings','设置'))) {
        $b=New-Ctl System.Windows.Forms.Button @{ Text=$p[1]; Dock='Fill'; FlatStyle='Flat'; TextAlign='MiddleLeft'; Tag=$p[0]; BackColor=$script:Col.White; ForeColor=$script:Col.Gray; Padding=(New-Object System.Windows.Forms.Padding(16,0,0,0)); Margin=(New-Object System.Windows.Forms.Padding(0,4,0,4)); Cursor='Hand' }
        $b.FlatAppearance.BorderSize=0; $b.FlatAppearance.MouseOverBackColor=$script:Col.NavOn
        $b.Add_Click({ param($s,$e) Show-Page $s.Tag })
        $b.Add_Paint({ param($s,$e)
            if ($script:Pages[$s.Tag] -and $script:Pages[$s.Tag].Visible) { $brush=New-Object System.Drawing.SolidBrush($script:Col.Accent); try { $e.Graphics.FillRectangle($brush,0,0,3,$s.Height) } finally { $brush.Dispose() } }
            if ($s.Tag -eq 'Todo') { $v=Get-WbTaskViews $script:State ([datetimeoffset]::Now); $count=@($v.Active).Count; if ($count -gt 0) { $c=$(if ($v.Counts.Overdue -gt 0) {$script:Col.Red} else {$script:Col.Accent}); $brush=New-Object System.Drawing.SolidBrush($c); try { $e.Graphics.FillEllipse($brush,$s.Width-34,($s.Height-24)/2,24,24) } finally { $brush.Dispose() }; $rect=[System.Drawing.Rectangle]::new($s.Width-34,[int](($s.Height-24)/2),24,24); [System.Windows.Forms.TextRenderer]::DrawText($e.Graphics,[string]$count,$script:FontSmall,$rect,$script:Col.White,[System.Windows.Forms.TextFormatFlags]'HorizontalCenter,VerticalCenter') } }
        })
        $navRows.Controls.Add($b,0,$i); $script:NavButtons += $b; $i++
    }
    $nav.Controls.Add($navRows)
    $navFooter = New-Lbl '本地模式 · 自动保存' 0 0 160 $script:Col.Gray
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
    Enable-DoubleBufferTree $form
    $form.Add_KeyDown({
        param($s, $e)
        if ($e.Control -and $e.KeyCode -ge [System.Windows.Forms.Keys]::D1 -and $e.KeyCode -le [System.Windows.Forms.Keys]::D5) {
            $pages = @('Overview', 'Nand', 'Bake', 'Todo', 'Settings')
            Show-Page $pages[([int]$e.KeyCode - [int][System.Windows.Forms.Keys]::D1)]; $e.Handled = $true; $e.SuppressKeyPress = $true
        } elseif ($e.Control -and $e.KeyCode -eq [System.Windows.Forms.Keys]::N) {
            Save-Task $null; $e.Handled = $true; $e.SuppressKeyPress = $true
        } elseif ($e.KeyCode -eq [System.Windows.Forms.Keys]::F5) {
            if ($script:Pages.Nand.Visible) { Invoke-NandRecalc } else { Update-Overview; Update-Todo; Update-Settings }
            $e.Handled = $true; $e.SuppressKeyPress = $true
        }
    })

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
                    Strip = $script:Ui.Strip.Text; SmokeError = [string]$script:SmokeError
                    NandStatus = $script:Ui.NStatus.Text; NandRows = $script:Ui.NandGrid.Rows.Count; NandDetail = $script:Ui.NDetail.Text
                    TodoRows = (Get-TodoRowCount); OvRows = $script:Ui.OvGrid.Rows.Count; OvBindRows = $script:Ui.OvBindGrid.Rows.Count
                    Form = "$($script:Form.Width)x$($script:Form.Height)"
                    ClickDone = $(if ($script:State.tasks.Count -gt 0) { [bool]$script:State.tasks[0].done } else { $null }); ClickCell = $(if ($script:Ui.OvGrid.Rows.Count -gt 0) { $script:Ui.OvGrid.Rows[0].Cells[0].Value } else { $null })
                    NandCalcMs = $script:SmokeCalcMs; NandResultCount = @($script:Nand.Results).Count
                    NandItems = @($script:Nand.ItemTexts)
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
                    Set-NandSelection $i
                    if ($script:Nand.Timing) { $script:SmokeSelectionDies += [string]$script:Nand.Timing.Die }
                }
                if ($script:Nand.Segments.Count -gt 0) { Set-NandSelection 0 }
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
