# 排期编辑器回归。只加载发布 DLL，用窗口内的路由事件，不接管系统键盘、鼠标或剪贴板。
param(
    [string]$Repo = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)),
    [string]$TempRoot = (Join-Path $env:TEMP 'wb-schedule-ui')
)
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.ApartmentState -ne 'STA') { throw '请使用 powershell.exe -STA 运行。' }
$state = Join-Path $TempRoot ([guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($state)
$wpf = Join-Path $Repo 'app\wpf'
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
. (Join-Path $wpf 'WpfResources.ps1')
Initialize-WbAppResources $wpf
[void][Reflection.Assembly]::LoadFrom((Join-Path $Repo 'app\lib\Workbench.Schedule.dll'))
$script:checks = 0
function Assert-Schedule($condition, [string]$desc) {
    if (!$condition) { throw "断言失败 $desc" }
    $script:checks++
}
function Update-ScheduleLayout {
    $window.UpdateLayout()
    [void]$window.Dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::ApplicationIdle)
}
function Show-ScheduleEditor {
    $fs = [IO.File]::OpenRead((Join-Path $wpf 'PageSchedule.xaml'))
    try { $script:page = [Windows.Markup.XamlReader]::Load($fs) } finally { $fs.Dispose() }
    $script:view = [Workbench.Schedule.ScheduleView]::new($page, $state)
    $script:grid = $page.FindName('ScheduleGrid')
    $window.Content = $page
    Update-ScheduleLayout
}
function Invoke-ScheduleButton([string]$name) {
    $button = $page.FindName('Schedule' + $name)
    if (!$button.IsEnabled) { throw "不可用的按钮 $name" }
    $button.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Primitives.ButtonBase]::ClickEvent))
    Update-ScheduleLayout
}
function Find-ScheduleCell($parent,[string]$tag) {
    if ($parent -is [Windows.FrameworkElement] -and $parent.Tag -eq $tag) { return $parent }
    for ($i = 0; $i -lt [Windows.Media.VisualTreeHelper]::GetChildrenCount($parent); $i++) {
        $result = Find-ScheduleCell ([Windows.Media.VisualTreeHelper]::GetChild($parent,$i)) $tag
        if ($result) { return $result }
    }
}
function Get-ScheduleCell([int]$index,[string]$tag) {
    $grid.ScrollIntoView($grid.Items[$index])
    Update-ScheduleLayout
    $found = Find-ScheduleCell ($grid.ItemContainerGenerator.ContainerFromIndex($index)) $tag
    if (!$found) { throw "未找到行 $index 的 $tag" }
    return $found
}
function Set-ScheduleText($box,[string]$value) {
    $box.SetCurrentValue([Windows.Controls.TextBox]::TextProperty, $value)
    $args1 = [Windows.Input.KeyboardFocusChangedEventArgs]::new([Windows.Input.Keyboard]::PrimaryDevice,0,$box,$grid)
    $args1.RoutedEvent = [Windows.Input.Keyboard]::LostKeyboardFocusEvent
    $box.RaiseEvent($args1)
    Update-ScheduleLayout
}
function Set-ScheduleOption($combo,[int]$index) {
    $combo.IsDropDownOpen = $true
    $combo.SetCurrentValue([Windows.Controls.Primitives.Selector]::SelectedIndexProperty,$index)
    $combo.IsDropDownOpen = $false
    Update-ScheduleLayout
}
$window = [Windows.Window]::new()
$window.Width = 890
$window.Height = 650
$window.Left = -12000
$window.Top = -12000
$window.ShowActivated = $false
$window.ShowInTaskbar = $false
$draft = Join-Path $state 'schedules\current.json'
try {
    $window.Show()
    Show-ScheduleEditor
    Assert-Schedule ($grid.Items.Count -eq 0 -and !(Test-Path -LiteralPath $draft)) '首访无写入'
    Assert-Schedule ($page.FindName('ScheduleStart').SelectedDate -eq [datetime]::Today) '默认本地日期'
    $page.FindName('ScheduleStart').SelectedDate = [datetime]'2026-12-25'
    Invoke-ScheduleButton 'Example'
    Assert-Schedule ($grid.Items.Count -eq 8 -and $grid.Items[0].End -eq '2026-12-28') '模板及连续运行'
    Assert-Schedule ($grid.Items[1].End -eq '2027-01-07' -and $grid.Items[2].Start -eq '2026-12-29') '联动与并行'
    Assert-Schedule ([IO.File]::Exists($draft)) '自动保存'
    $chart = $page.FindName('ScheduleChartHost').Children[0]
    $bf = [Reflection.BindingFlags]'Instance,NonPublic'
    $surface = $chart.GetType().GetField('surface', $bf).GetValue($chart)
    $scroll = $surface.Parent
    $rangeStart = [datetime]$surface.GetType().GetField('rangeStart', $bf).GetValue($surface)
    $dayWidth = @(18.0, 24.0, 32.0, 42.0, 56.0, 72.0)[[int]$surface.GetType().GetField('zoomLevel', $bf).GetValue($surface)]
    $barX = 190.0 + (([datetime]'2026-12-25') - $rangeStart).TotalDays * $dayWidth - $scroll.HorizontalOffset + $dayWidth * 1.5
    $barY = 72.0 + 18.0 - $scroll.VerticalOffset
    $pDown = $surface.GetType().GetMethod('PointerDown', $bf)
    $pMove = $surface.GetType().GetMethod('PointerMove', $bf)
    $pUp = $surface.GetType().GetMethod('PointerUp', $bf)
    $noneMod = [Windows.Input.ModifierKeys]::None
    $leftBtn = [Windows.Input.MouseButton]::Left
    [void]$pMove.Invoke($surface, @([Windows.Point]::new($barX, $barY), $noneMod))
    [void]$pDown.Invoke($surface, @([Windows.Point]::new($barX, $barY), $leftBtn, 1, $noneMod))
    [void]$pMove.Invoke($surface, @([Windows.Point]::new($barX + $dayWidth * 2, $barY), $noneMod))
    [void]$pUp.Invoke($surface, @([Windows.Point]::new($barX + $dayWidth * 2, $barY), $leftBtn, $noneMod))
    Update-ScheduleLayout
    $afterDragJson = [IO.File]::ReadAllText($draft, [Text.Encoding]::UTF8)
    Assert-Schedule ($grid.Items[0].Start -eq '2026-12-27' -and $grid.Items[0].End -eq '2026-12-30' -and $grid.Items[0].Mode -eq 3) '甘特图拖动同步表格'
    Assert-Schedule ($grid.Items[1].Start -eq '2026-12-31' -and $page.FindName('ScheduleHint').Text.Contains('改为指定日期')) '拖动联动后续项与提示'
    Assert-Schedule ($afterDragJson.Contains('2026-12-27')) '拖动自动保存一致'
    Invoke-ScheduleButton 'Undo'
    $afterUndoJson = [IO.File]::ReadAllText($draft, [Text.Encoding]::UTF8)
    Assert-Schedule ($grid.Items[0].Start -eq '2026-12-25' -and $grid.Items[0].Mode -eq 0 -and $grid.Items[1].Start -eq '2026-12-29' -and $afterUndoJson.Contains('2026-12-25') -and !$afterUndoJson.Contains('2026-12-27')) '拖动撤销恢复表格与草稿'
    Set-ScheduleText $page.FindName('ScheduleName') '测试 A'
    Set-ScheduleText (Get-ScheduleCell 0 'Name') 'PE Cycle A'
    Set-ScheduleText (Get-ScheduleCell 0 'Days') '6'
    Assert-Schedule ($grid.Items[0].Name -eq 'PE Cycle A' -and $grid.Items[1].Start -eq '2026-12-31') '编辑与联动'
    Set-ScheduleText (Get-ScheduleCell 0 'Days') '0'
    Assert-Schedule ($grid.Items[0].Days -eq 6 -and (Get-ScheduleCell 0 'Days').Text -eq '6') '工期无效回滚'
    Set-ScheduleOption (Get-ScheduleCell 0 'Calendar') 2
    Assert-Schedule ($grid.Items[0].End -eq '2027-01-01') '行级周末设置'
    Set-ScheduleText (Get-ScheduleCell 1 'Start') '2027-01-09'
    Assert-Schedule ($grid.Items[1].Start -eq '2027-01-11' -and $grid.Items[1].Mode -eq 3) '指定日期顺延'
    Set-ScheduleOption (Get-ScheduleCell 1 'StartMode') 1
    Assert-Schedule ($grid.Items[1].Start -eq '2027-01-04') '切换串行'
    $lock = Get-ScheduleCell 1 'Lock'
    $lock.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Primitives.ButtonBase]::ClickEvent))
    Assert-Schedule $grid.Items[1].Locked '锁定日期'
    Set-ScheduleText (Get-ScheduleCell 0 'Days') '2'
    Assert-Schedule ($grid.Items[0].Days -eq 6) '依赖变化保护锁定项'
    Invoke-ScheduleButton 'Undo'
    Assert-Schedule (!$grid.Items[1].Locked) '撤销锁定'
    Invoke-ScheduleButton 'Redo'
    Assert-Schedule $grid.Items[1].Locked '重做锁定'
    Invoke-ScheduleButton 'Undo'
    [void]$scroll.ScrollToVerticalOffset(0)
    Update-ScheduleLayout
    $vOff = [double]$surface.GetType().GetField('vOffset', $bf).GetValue($surface)
    $lockX = 170.0
    $lockY1 = 68.0 + 38.0 + 19.5 - $vOff
    [void]$pMove.Invoke($surface, @([Windows.Point]::new($lockX, $lockY1), $noneMod))
    [void]$pDown.Invoke($surface, @([Windows.Point]::new($lockX, $lockY1), $leftBtn, 1, $noneMod))
    [void]$pUp.Invoke($surface, @([Windows.Point]::new($lockX, $lockY1), $leftBtn, $noneMod))
    Update-ScheduleLayout
    $draftLockJson = [IO.File]::ReadAllText($draft, [Text.Encoding]::UTF8)
    Assert-Schedule ($grid.Items[1].Locked -and $page.FindName('ScheduleHint').Text -match '已固定该项时间' -and $draftLockJson -match '"Locked":\s*true') '甘特图点击锁图标锁定该项并自动保存'
    [void]$pDown.Invoke($surface, @([Windows.Point]::new($lockX, $lockY1), $leftBtn, 1, $noneMod))
    [void]$pUp.Invoke($surface, @([Windows.Point]::new($lockX, $lockY1), $leftBtn, $noneMod))
    Update-ScheduleLayout
    Assert-Schedule (!$grid.Items[1].Locked -and $page.FindName('ScheduleHint').Text -match '已解除固定') '甘特图再次点击锁图标解除固定'
    $grid.SelectedIndex = 1
    Invoke-ScheduleButton 'Duplicate'
    Assert-Schedule ($grid.Items.Count -eq 9 -and $grid.SelectedIndex -eq 2) '复制'
    Invoke-ScheduleButton 'Down'
    Assert-Schedule ($grid.SelectedIndex -eq 3 -and $grid.Items[3].Name -eq 'Read disturb') '下移'
    Invoke-ScheduleButton 'Up'
    Invoke-ScheduleButton 'Remove'
    Assert-Schedule ($grid.Items.Count -eq 8) '删除'
    Invoke-ScheduleButton 'Add'
    Assert-Schedule ($grid.Items.Count -eq 9) '新增'
    Invoke-ScheduleButton 'Undo'
    $chart = $page.FindName('ScheduleChartHost').Children[0]
    Invoke-ScheduleButton 'Expand'
    Assert-Schedule ($page.FindName('ScheduleListCard').Visibility -eq 'Collapsed') '展开甘特图'
    Invoke-ScheduleButton 'Expand'
    foreach ($theme in 'Dark','Light') { Apply-WbAppTheme $theme; $view.SetDark($theme -eq 'Dark'); Update-ScheduleLayout }
    Assert-Schedule ([object]::ReferenceEquals($chart,$page.FindName('ScheduleChartHost').Children[0])) '主题切换不重建'
    Show-ScheduleEditor
    Assert-Schedule ($grid.Items.Count -eq 8 -and $grid.Items[0].Name -eq 'PE Cycle A' -and $page.FindName('ScheduleName').Text -eq '测试 A') '重开恢复'
    Invoke-ScheduleButton 'New'
    Assert-Schedule ($grid.Items.Count -eq 0 -and @(Get-ChildItem (Split-Path $draft) -Filter 'plan-*.json').Count -eq 1) '新建自动保存旧副本'
    Invoke-ScheduleButton 'Undo'
    Assert-Schedule ($grid.Items.Count -eq 8) '新建可撤销'
    $schedDir = Split-Path $draft
    $planA = @(Get-ChildItem $schedDir -Filter 'plan-*.json')[0].FullName
    $openMethod = $view.GetType().GetMethod('OpenSavedPlan', $bf)
    $saveMethod = $view.GetType().GetMethod('SaveCopy', $bf)
    [void]$openMethod.Invoke($view, @($planA))
    [void]$openMethod.Invoke($view, @($planA))
    [void]$saveMethod.Invoke($view, @($false, $false))
    [void]$saveMethod.Invoke($view, @($false, $false))
    Assert-Schedule (@(Get-ChildItem $schedDir -Filter 'plan-*.json').Count -eq 1) '重复打开和保存不生成重复副本'
    [void]$saveMethod.Invoke($view, @($false, $true))
    $planFiles = @(Get-ChildItem $schedDir -Filter 'plan-*.json' | Sort-Object LastWriteTimeUtc)
    $planB = @($planFiles | Where-Object { $_.FullName -ne $planA })[0].FullName
    Assert-Schedule ($planFiles.Count -eq 2) '另存为新副本'
    Set-ScheduleText $page.FindName('ScheduleName') '测试 B'
    [void]$openMethod.Invoke($view, @($planA))
    Assert-Schedule (@(Get-ChildItem $schedDir -Filter 'plan-*.json').Count -eq 2 -and $page.FindName('ScheduleName').Text -eq '测试 A') '切换本地排期原地更新不重复生成'
    [void]$openMethod.Invoke($view, @($planB))
    Assert-Schedule (@(Get-ChildItem $schedDir -Filter 'plan-*.json').Count -eq 2 -and $page.FindName('ScheduleName').Text -eq '测试 B') '切换回排期保留修改且无副本增长'
    Invoke-ScheduleButton 'Undo'
    Set-ScheduleText $page.FindName('ScheduleName') '测试 A2'
    [void]$saveMethod.Invoke($view, @($false, $false))
    $storeObj = $view.GetType().GetField('store', $bf).GetValue($view)
    Assert-Schedule ($storeObj.Read($planA).Name -eq '测试 A2' -and $storeObj.Read($planB).Name -eq '测试 B') '撤销切换后保存仍对应原文件'
    [void]$saveMethod.Invoke($view, @($true, $false))
    [void]$saveMethod.Invoke($view, @($true, $false))
    Assert-Schedule (@(Get-ChildItem $schedDir -Filter 'template-*.json').Count -eq 1) '相同模板不重复保存'
    $storeObj.Delete($planB)
    Assert-Schedule (@(Get-ChildItem $schedDir -Filter 'plan-*.json').Count -eq 1) '删除本地排期'
    [IO.File]::WriteAllText($draft, '{bad', (New-Object Text.UTF8Encoding($false)))
    Show-ScheduleEditor
    Invoke-ScheduleButton 'Add'
    Assert-Schedule ([IO.File]::ReadAllText($draft,[Text.Encoding]::UTF8) -eq '{bad' -and $page.FindName('ScheduleSaveStatus').Text -eq '未保存') '损坏草稿禁止覆盖'
    $plan = [Workbench.Schedule.SchedulePlan]::new()
    $batch = [Workbench.Schedule.ScheduleDocument]::Paste($plan,"PE Cycle`t4`r`n整合报告   3 天")
    Assert-Schedule ($batch.Rows.Count -eq 2 -and $batch.Rows[1].Days -eq 3) '批量粘贴'
    $failed = $false
    try { [void][Workbench.Schedule.ScheduleDocument]::Paste($plan,"OK 1`nbad") } catch { $failed = $true }
    Assert-Schedule ($failed -and $plan.Rows.Count -eq 0) '错误行整批回滚'
    $batch.Rows[1].StartMode = 'Fixed'
    $batch.Rows[1].FixedDate = $batch.Start.AddDays(6)
    $shifted = [Workbench.Schedule.ScheduleDocument]::FromTemplate($batch,$batch.Start.AddDays(2))
    Assert-Schedule ($shifted.Rows[1].FixedDate -eq $batch.Start.AddDays(8)) '模板相对日期'
    "Schedule UI: $script:checks passed"
} finally { $window.Close() }
