# Batch C (B2) TaskRowItem / BatchObservableCollection / TaskRowSync 纯 C# 与 WPF DataGrid 回归测试
param(
    [string]$Repo = ''
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..')) }
$Repo = [IO.Path]::GetFullPath($Repo)

$runtimeDll = Join-Path $Repo 'app\lib\Workbench.Runtime.dll'
if (-not [IO.File]::Exists($runtimeDll)) {
    throw "找不到 Workbench.Runtime.dll：$runtimeDll（请先运行 tools\build-native-dlls.ps1 -Targets Runtime）"
}
Add-Type -Path $runtimeDll
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

$failures = New-Object 'System.Collections.Generic.List[string]'
$passCount = 0
function Assert-True([bool]$Cond, [string]$Msg) {
    if ($Cond) { $script:passCount++ } else { $failures.Add("FAIL: $Msg") }
}
function Assert-Equal($Actual, $Expected, [string]$Msg) {
    if ($Actual -eq $Expected) { $script:passCount++ } else { $failures.Add("FAIL: $Msg (actual='$Actual', expected='$Expected')") }
}

function New-TaskRow([string]$Id, [string]$Title = '', [string]$DueBucket = 'Normal', [bool]$Done = $false, $TaskObj = $null) {
    $r = New-Object Workbench.Runtime.TaskRowItem
    $r.Id = $Id
    $r.Title = if ($Title) { $Title } else { "Task $Id" }
    $r.DueBucket = $DueBucket
    $r.Done = $Done
    $r.IsDone = $Done
    $r.Kind = '个人'
    $r.WorkStatusCode = if ($Done) { 'Done' } else { 'InProgress' }
    $r.WorkStatusText = if ($Done) { '已完成' } else { '进行中' }
    $r.Task = if ($null -ne $TaskObj) { $TaskObj } else { [pscustomobject]@{ id = $Id; v = 1 } }
    return $r
}

function New-RowList([object[]]$Items) {
    $list = New-Object 'System.Collections.Generic.List[Workbench.Runtime.TaskRowItem]'
    foreach ($it in $Items) { $list.Add($it) }
    return ,$list
}

try {
    # ==================== 测试 0：契约检查（无 DueWeight + null 归一空串） ====================
    Assert-True ($null -eq [Workbench.Runtime.TaskRowItem].GetProperty('DueWeight')) 'TaskRowItem 不含已移除的 DueWeight 属性'
    $nullRow = New-Object Workbench.Runtime.TaskRowItem
    $nullRow.Title = $null
    $nullRow.Source = $null
    Assert-Equal $nullRow.Title '' 'null 字符串属性归一为空串'
    Assert-Equal $nullRow.Source '' 'null Source 归一为空串'

    # ==================== 测试 1：原地更新（0 CollectionChanged / 精确 PropertyChanged / Task 无条件刷新） ====================
    $col = New-Object 'Workbench.Runtime.BatchObservableCollection[Workbench.Runtime.TaskRowItem]'
    $initial = New-RowList @(
        (New-TaskRow 't1' 'One' 'Normal' $false ([pscustomobject]@{ id = 't1'; v = 1 })),
        (New-TaskRow 't2' 'Two' 'Normal' $false ([pscustomobject]@{ id = 't2'; v = 1 })),
        (New-TaskRow 't3' 'Three' 'Normal' $false ([pscustomobject]@{ id = 't3'; v = 1 }))
    )
    $null = [Workbench.Runtime.TaskRowSync]::Sync($col, $initial)
    $refT1 = $col[0]; $refT2 = $col[1]; $refT3 = $col[2]

    $colEvents = New-Object 'System.Collections.Generic.List[System.Collections.Specialized.NotifyCollectionChangedAction]'
    $col.add_CollectionChanged([System.Collections.Specialized.NotifyCollectionChangedEventHandler]{
        param($s, $e) $colEvents.Add($e.Action)
    })
    $propEvents = New-Object 'System.Collections.Generic.List[string]'
    foreach ($r in $col) {
        $idCap = $r.Id
        $r.add_PropertyChanged([System.ComponentModel.PropertyChangedEventHandler]{
            param($s, $e) $propEvents.Add("$idCap.$($e.PropertyName)")
        }.GetNewClosure())
    }

    # 无显示字段变化但 Task 对象引用刷新
    $sameDisplayNewTask = New-RowList @(
        (New-TaskRow 't1' 'One' 'Normal' $false ([pscustomobject]@{ id = 't1'; v = 2 })),
        (New-TaskRow 't2' 'Two' 'Normal' $false ([pscustomobject]@{ id = 't2'; v = 2 })),
        (New-TaskRow 't3' 'Three' 'Normal' $false ([pscustomobject]@{ id = 't3'; v = 2 }))
    )
    $resNoOp = [Workbench.Runtime.TaskRowSync]::Sync($col, $sameDisplayNewTask)
    Assert-Equal $resNoOp.Mode ([Workbench.Runtime.TaskRowSyncMode]::NoOp) '无变化同步模式为 NoOp'
    Assert-Equal $colEvents.Count 0 'NoOp 触发 0 次 CollectionChanged'
    Assert-Equal $propEvents.Count 0 'NoOp 触发 0 次 PropertyChanged'
    Assert-Equal $col[0].Task.v 2 'NoOp 仍无条件刷新 Task 引用 1'
    Assert-Equal $col[1].Task.v 2 'NoOp 仍无条件刷新 Task 引用 2'
    Assert-Equal $col[2].Task.v 2 'NoOp 仍无条件刷新 Task 引用 3'

    # 仅改 t2 的两个字段
    $editTwo = New-RowList @(
        (New-TaskRow 't1' 'One' 'Normal' $false ([pscustomobject]@{ id = 't1'; v = 3 })),
        (New-TaskRow 't2' 'Two-Updated' 'Overdue' $false ([pscustomobject]@{ id = 't2'; v = 3 })),
        (New-TaskRow 't3' 'Three' 'Normal' $false ([pscustomobject]@{ id = 't3'; v = 3 }))
    )
    $resEdit = [Workbench.Runtime.TaskRowSync]::Sync($col, $editTwo)
    Assert-Equal $resEdit.Mode ([Workbench.Runtime.TaskRowSyncMode]::Incremental) '原地编辑为 Incremental'
    Assert-Equal $resEdit.UpdatedItemCount 1 '仅更新 1 条任务'
    Assert-Equal $resEdit.ChangedFieldCount 2 '仅变化 2 个字段'
    Assert-Equal $colEvents.Count 0 '原地编辑触发 0 次 CollectionChanged'
    Assert-Equal $propEvents.Count 2 '原地编辑精确触发 2 次 PropertyChanged'
    Assert-True ($propEvents -contains 't2.Title') '包含 t2.Title 通知'
    Assert-True ($propEvents -contains 't2.DueBucket') '包含 t2.DueBucket 通知'
    Assert-True ([object]::ReferenceEquals($col[0], $refT1)) '原地编辑复用 t1 实例'
    Assert-True ([object]::ReferenceEquals($col[1], $refT2)) '原地编辑复用 t2 实例'
    Assert-True ([object]::ReferenceEquals($col[2], $refT3)) '原地编辑复用 t3 实例'

    # ==================== 测试 2：乱序增量增删移（无索引偏移 + 复用实例 + 同位 CopyFrom） ====================
    $col2 = New-Object 'Workbench.Runtime.BatchObservableCollection[Workbench.Runtime.TaskRowItem]'
    $init2 = New-RowList @(
        (New-TaskRow 'A' 'A0'), (New-TaskRow 'B' 'B0'), (New-TaskRow 'C' 'C0'), (New-TaskRow 'D' 'D0'), (New-TaskRow 'E' 'E0')
    )
    $null = [Workbench.Runtime.TaskRowSync]::Sync($col2, $init2)
    $refs2 = @{ A = $col2[0]; B = $col2[1]; D = $col2[3]; E = $col2[4] }

    $want2 = New-RowList @(
        (New-TaskRow 'D' 'D1'),
        (New-TaskRow 'X' 'X1'),
        (New-TaskRow 'B' 'B1'),
        (New-TaskRow 'a' 'A1'),
        (New-TaskRow 'Y' 'Y1'),
        (New-TaskRow 'E' 'E1')
    )
    $res2 = [Workbench.Runtime.TaskRowSync]::Sync($col2, $want2)
    Assert-Equal $res2.Mode ([Workbench.Runtime.TaskRowSyncMode]::Incremental) '小规模乱序走 Incremental'
    Assert-Equal $col2.Count 6 '乱序同步后条数正确'
    Assert-Equal (($col2 | ForEach-Object { $_.Id }) -join ',') 'D,X,B,a,Y,E' '乱序同步后顺序精确匹配'
    Assert-True ([object]::ReferenceEquals($col2[0], $refs2.D)) '复用实例 D'
    Assert-True ([object]::ReferenceEquals($col2[2], $refs2.B)) '复用实例 B'
    Assert-True ([object]::ReferenceEquals($col2[3], $refs2.A)) '大小写不敏感匹配并复用实例 A'
    Assert-True ([object]::ReferenceEquals($col2[5], $refs2.E)) '复用实例 E'
    Assert-Equal $col2[0].Title 'D1' 'D 原地更新为 D1'
    Assert-Equal $col2[2].Title 'B1' 'B 原地更新为 B1'
    Assert-Equal $col2[3].Title 'A1' 'a 原地更新为 A1'
    Assert-Equal $col2[5].Title 'E1' 'E 原地更新为 E1'

    # ==================== 测试 3：40 条头部插入 1 条保持 Incremental（不误触发 BatchReset） ====================
    $col3 = New-Object 'Workbench.Runtime.BatchObservableCollection[Workbench.Runtime.TaskRowItem]'
    $items40 = New-Object 'System.Collections.Generic.List[Workbench.Runtime.TaskRowItem]'
    for ($i = 0; $i -lt 40; $i++) { $items40.Add((New-TaskRow ("T{0:D2}" -f $i))) }
    $null = [Workbench.Runtime.TaskRowSync]::Sync($col3, $items40)
    $orig40Refs = @{}
    foreach ($it in $col3) { $orig40Refs[$it.Id] = $it }

    $col3Actions = New-Object 'System.Collections.Generic.List[System.Collections.Specialized.NotifyCollectionChangedAction]'
    $col3.add_CollectionChanged([System.Collections.Specialized.NotifyCollectionChangedEventHandler]{
        param($s, $e) $col3Actions.Add($e.Action)
    })

    $headInsertList = New-Object 'System.Collections.Generic.List[Workbench.Runtime.TaskRowItem]'
    $headInsertList.Add((New-TaskRow 'HEAD'))
    for ($i = 0; $i -lt 40; $i++) { $headInsertList.Add((New-TaskRow ("T{0:D2}" -f $i))) }
    $resHead = [Workbench.Runtime.TaskRowSync]::Sync($col3, $headInsertList)
    Assert-Equal $resHead.Mode ([Workbench.Runtime.TaskRowSyncMode]::Incremental) '40 条头部插入 1 条保持 Incremental'
    Assert-Equal $resHead.MinMoves 0 '40 条头部插入 1 条 LIS MinMoves == 0'
    Assert-Equal (@($col3Actions | Where-Object { $_ -eq [System.Collections.Specialized.NotifyCollectionChangedAction]::Reset }).Count) 0 '头部插入零 Reset 事件'
    Assert-Equal (@($col3Actions | Where-Object { $_ -eq [System.Collections.Specialized.NotifyCollectionChangedAction]::Add }).Count) 1 '头部插入仅 1 次 Add 事件'
    Assert-Equal $col3.Count 41 '头部插入后总数 41'
    Assert-True ([object]::ReferenceEquals($col3[1], $orig40Refs['T00'])) '原首条 T00 实例复用'
    Assert-True ([object]::ReferenceEquals($col3[40], $orig40Refs['T39'])) '原末条 T39 实例复用'

    # ==================== 测试 4：40 条完全逆序触发单次 BatchReset + 复用实例 + 恢复多选/当前项/锚点 ====================
    $col4 = New-Object 'Workbench.Runtime.BatchObservableCollection[Workbench.Runtime.TaskRowItem]'
    $items40b = New-Object 'System.Collections.Generic.List[Workbench.Runtime.TaskRowItem]'
    for ($i = 0; $i -lt 40; $i++) { $items40b.Add((New-TaskRow ("R{0:D2}" -f $i) ("Orig $i"))) }
    $null = [Workbench.Runtime.TaskRowSync]::Sync($col4, $items40b)
    $orig40bRefs = @{}
    foreach ($it in $col4) { $orig40bRefs[$it.Id] = $it }

    $col4Actions = New-Object 'System.Collections.Generic.List[System.Collections.Specialized.NotifyCollectionChangedAction]'
    $col4Props = New-Object 'System.Collections.Generic.List[string]'
    $col4.add_CollectionChanged([System.Collections.Specialized.NotifyCollectionChangedEventHandler]{
        param($s, $e) $col4Actions.Add($e.Action)
    })
    $col4.add_PropertyChanged([System.ComponentModel.PropertyChangedEventHandler]{
        param($s, $e) $col4Props.Add([string]$e.PropertyName)
    })

    $reversed40 = New-Object 'System.Collections.Generic.List[Workbench.Runtime.TaskRowItem]'
    for ($i = 39; $i -ge 0; $i--) { $reversed40.Add((New-TaskRow ("R{0:D2}" -f $i) ("Rev $i"))) }
    $resRev = [Workbench.Runtime.TaskRowSync]::Sync($col4, $reversed40)
    Assert-Equal $resRev.Mode ([Workbench.Runtime.TaskRowSyncMode]::BatchReset) '40 条逆序触发 BatchReset'
    Assert-Equal $col4Actions.Count 1 'BatchReset 仅发射 1 次 CollectionChanged'
    Assert-Equal $col4Actions[0] ([System.Collections.Specialized.NotifyCollectionChangedAction]::Reset) 'CollectionChanged 动作为 Reset'
    Assert-Equal (@($col4Props | Where-Object { $_ -eq 'Count' }).Count) 1 'BatchReset 仅发射 1 次 Count 通知'
    Assert-Equal (@($col4Props | Where-Object { $_ -eq 'Item[]' }).Count) 1 'BatchReset 仅发射 1 次 Item[] 通知'
    Assert-Equal $col4[0].Id 'R39' '逆序首项为 R39'
    Assert-Equal $col4[39].Id 'R00' '逆序末项为 R00'
    Assert-Equal $col4[0].Title 'Rev 39' 'BatchReset 同时完成原地字段更新'
    $reusedAll = $true
    foreach ($it in $col4) {
        if (-not [object]::ReferenceEquals($it, $orig40bRefs[$it.Id])) { $reusedAll = $false; break }
    }
    Assert-True $reusedAll 'BatchReset 全量复用原 40 个 TaskRowItem 实例'

    $restored = [Workbench.Runtime.TaskRowSync]::ResolveSelectionAfterSync($col4, [string[]]@('R02', 'R15', 'R38', 'MISSING'), 'R15', 'R10')
    Assert-Equal (($restored.SelectedRows | ForEach-Object { $_.Id }) -join ',') 'R38,R15,R02' '按当前显示序恢复交集多选'
    Assert-Equal $restored.CurrentRow.Id 'R15' '恢复当前焦点项 R15'
    Assert-Equal $restored.AnchorRow.Id 'R10' '恢复顶部锚点行 R10'
    Assert-Equal $restored.AnchorIndex 29 '锚点新索引精确为 29'

    $fallback = [Workbench.Runtime.TaskRowSync]::ResolveSelectionAfterSync($col4, [string[]]@(), '', 'GONE', 99)
    Assert-Equal $fallback.AnchorIndex 39 '锚点消失时回退到钳制后的最近索引'
    Assert-Equal $fallback.AnchorRow.Id 'R00' '回退锚点对象正确'

    # ==================== 测试 5b：200 行首项沉底与末项置顶仅发 1 次 Move（P2-3） ====================
    $col200a = New-Object 'Workbench.Runtime.BatchObservableCollection[Workbench.Runtime.TaskRowItem]'
    $init200a = New-Object 'System.Collections.Generic.List[Workbench.Runtime.TaskRowItem]'
    for ($i = 0; $i -lt 200; $i++) { $init200a.Add((New-TaskRow ("R{0:D3}" -f $i))) }
    $null = [Workbench.Runtime.TaskRowSync]::Sync($col200a, $init200a)
    $refs200a = @{}
    foreach ($it in $col200a) { $refs200a[$it.Id] = $it }
    $moves200a = New-Object 'System.Collections.Generic.List[System.Collections.Specialized.NotifyCollectionChangedAction]'
    $col200a.add_CollectionChanged([System.Collections.Specialized.NotifyCollectionChangedEventHandler]{
        param($s, $e) $moves200a.Add($e.Action)
    })
    $headToTail = New-Object 'System.Collections.Generic.List[Workbench.Runtime.TaskRowItem]'
    for ($i = 1; $i -lt 200; $i++) { $headToTail.Add((New-TaskRow ("R{0:D3}" -f $i))) }
    $headToTail.Add((New-TaskRow 'R000'))
    $resH2T = [Workbench.Runtime.TaskRowSync]::Sync($col200a, $headToTail)
    Assert-Equal $resH2T.Mode ([Workbench.Runtime.TaskRowSyncMode]::Incremental) '200 行首项沉底保持 Incremental'
    Assert-Equal $resH2T.MinMoves 1 '200 行首项沉底 MinMoves == 1'
    Assert-Equal $resH2T.MovedCount 1 '200 行首项沉底实发 1 次 Move'
    Assert-Equal $moves200a.Count 1 '200 行首项沉底仅触发 1 次 CollectionChanged'
    Assert-Equal $moves200a[0] ([System.Collections.Specialized.NotifyCollectionChangedAction]::Move) '通知类型为 Move'
    Assert-Equal $col200a[0].Id 'R001' '首项变为 R001'
    Assert-Equal $col200a[199].Id 'R000' '末项变为 R000'
    $reused200a = $true
    foreach ($it in $col200a) { if (-not [object]::ReferenceEquals($it, $refs200a[$it.Id])) { $reused200a = $false; break } }
    Assert-True $reused200a '200 行首项沉底全部复用原实例'

    $moves200a.Clear()
    $tailToHead = New-Object 'System.Collections.Generic.List[Workbench.Runtime.TaskRowItem]'
    $tailToHead.Add((New-TaskRow 'R199'))
    for ($i = 0; $i -lt 199; $i++) { $tailToHead.Add((New-TaskRow ("R{0:D3}" -f $i))) }
    $null = [Workbench.Runtime.TaskRowSync]::Sync($col200a, $init200a)
    $moves200a.Clear()
    $resT2H = [Workbench.Runtime.TaskRowSync]::Sync($col200a, $tailToHead)
    Assert-Equal $resT2H.Mode ([Workbench.Runtime.TaskRowSyncMode]::Incremental) '200 行末项置顶保持 Incremental'
    Assert-Equal $resT2H.MinMoves 1 '200 行末项置顶 MinMoves == 1'
    Assert-Equal $resT2H.MovedCount 1 '200 行末项置顶实发 1 次 Move'
    Assert-Equal $moves200a.Count 1 '200 行末项置顶仅触发 1 次 CollectionChanged'
    Assert-Equal $moves200a[0] ([System.Collections.Specialized.NotifyCollectionChangedAction]::Move) '末项置顶通知类型为 Move'
    Assert-Equal $col200a[0].Id 'R199' '首项变为 R199'
    Assert-Equal $col200a[199].Id 'R198' '末项变为 R198'
    $reused200b = $true
    foreach ($it in $col200a) { if (-not [object]::ReferenceEquals($it, $refs200a[$it.Id])) { $reused200b = $false; break } }
    Assert-True $reused200b '200 行末项置顶全部复用原实例'

    # ==================== 测试 5：非法输入抛异常且保持 target 不变 ====================
    $col5 = New-Object 'Workbench.Runtime.BatchObservableCollection[Workbench.Runtime.TaskRowItem]'
    $null = [Workbench.Runtime.TaskRowSync]::Sync($col5, (New-RowList @((New-TaskRow 'ok1'), (New-TaskRow 'ok2'))))

    $badCases = @(
        @{ Name = '空 ID'; List = (New-RowList @((New-TaskRow 'ok1'), (New-TaskRow '   '))) },
        @{ Name = '大小写重复 ID'; List = (New-RowList @((New-TaskRow 'dup'), (New-TaskRow 'DUP'))) },
        @{ Name = '含 null 项'; List = (New-RowList @((New-TaskRow 'ok1'), $null)) }
    )
    foreach ($bc in $badCases) {
        $threw = $false
        try { $null = [Workbench.Runtime.TaskRowSync]::Sync($col5, $bc.List) } catch [ArgumentException] { $threw = $true }
        Assert-True $threw "非法输入（$($bc.Name)）抛 ArgumentException"
        Assert-Equal (($col5 | ForEach-Object { $_.Id }) -join ',') 'ok1,ok2' "抛错后 target 完全未被修改（$($bc.Name)）"
    }

    # ==================== 测试 6：真实 WPF DataGrid STA 绑定测试 ====================
    $dgCol = New-Object 'Workbench.Runtime.BatchObservableCollection[Workbench.Runtime.TaskRowItem]'
    $dgInit = New-RowList @((New-TaskRow 'G1' 'Alpha'), (New-TaskRow 'G2' 'Beta'), (New-TaskRow 'G3' 'Gamma'))
    $null = [Workbench.Runtime.TaskRowSync]::Sync($dgCol, $dgInit)

    $dg = New-Object System.Windows.Controls.DataGrid
    $dg.AutoGenerateColumns = $false
    $dg.SelectionMode = [System.Windows.Controls.DataGridSelectionMode]::Extended
    $cCheck = New-Object System.Windows.Controls.DataGridCheckBoxColumn
    $cCheck.Binding = New-Object System.Windows.Data.Binding('Done')
    $cTitle = New-Object System.Windows.Controls.DataGridTextColumn
    $cTitle.Binding = New-Object System.Windows.Data.Binding('Title')
    [void]$dg.Columns.Add($cCheck)
    [void]$dg.Columns.Add($cTitle)
    $dg.ItemsSource = $dgCol

    $win = New-Object System.Windows.Window
    $win.Width = 500; $win.Height = 300; $win.Left = -3200; $win.Top = -3200
    $win.ShowActivated = $false; $win.ShowInTaskbar = $false
    $win.Content = $dg
    try {
        $win.Show()
        $dg.UpdateLayout()
        $origSource = $dg.ItemsSource
        [void]$dg.SelectedItems.Add($dgCol[0])
        [void]$dg.SelectedItems.Add($dgCol[2])

        # 原地更新 + 头部插入：ItemsSource 引用不变、多选自动保留、单元格文字实时刷新
        $dgNext = New-RowList @((New-TaskRow 'G0' 'Zero'), (New-TaskRow 'G1' 'Alpha-Live'), (New-TaskRow 'G2' 'Beta'), (New-TaskRow 'G3' 'Gamma'))
        $null = [Workbench.Runtime.TaskRowSync]::Sync($dgCol, $dgNext)
        $dg.UpdateLayout()

        Assert-True ([object]::ReferenceEquals($dg.ItemsSource, $origSource)) '增量同步与头插后 DataGrid ItemsSource 引用不变'
        Assert-Equal $dg.SelectedItems.Count 2 '头插与原地更新后多选数量自动保持为 2'
        $selIds = @($dg.SelectedItems | ForEach-Object { $_.Id }) -join ','
        Assert-Equal $selIds 'G1,G3' '多选保持原有 G1、G3 两项'

        $cellContent = $cTitle.GetCellContent($dgCol[1])
        Assert-True ($cellContent -is [System.Windows.Controls.TextBlock]) '已实现行 G1 标题单元格为 TextBlock'
        if ($cellContent -is [System.Windows.Controls.TextBlock]) {
            Assert-Equal $cellContent.Text 'Alpha-Live' 'DataGrid 单元格实时更新为 Alpha-Live'
        }

        # 触发 BatchReset 后 ItemsSource 引用依然不变
        $dgMany = New-Object 'System.Collections.Generic.List[Workbench.Runtime.TaskRowItem]'
        for ($i = 0; $i -lt 25; $i++) { $dgMany.Add((New-TaskRow ("M{0:D2}" -f $i))) }
        $null = [Workbench.Runtime.TaskRowSync]::Sync($dgCol, $dgMany)
        $dgRev = New-Object 'System.Collections.Generic.List[Workbench.Runtime.TaskRowItem]'
        for ($i = 24; $i -ge 0; $i--) { $dgRev.Add((New-TaskRow ("M{0:D2}" -f $i))) }
        $rDgRev = [Workbench.Runtime.TaskRowSync]::Sync($dgCol, $dgRev)
        $dg.UpdateLayout()
        Assert-Equal $rDgRev.Mode ([Workbench.Runtime.TaskRowSyncMode]::BatchReset) 'DataGrid 25 条逆序触发 BatchReset'
        Assert-True ([object]::ReferenceEquals($dg.ItemsSource, $origSource)) 'BatchReset 后 DataGrid ItemsSource 引用仍不变'
    } finally {
        try { $win.Close() } catch { }
    }
} catch {
    $failures.Add("EXCEPTION: $($_.Exception.Message) | $($_.ScriptStackTrace)")
}

if ($failures.Count -gt 0) {
    foreach ($f in $failures) { Write-Error $f }
    exit 1
}
Write-Output ("task-row-sync tests passed ({0} assertions)" -f $passCount)
