# Windows PowerShell 5.1 -STA。运行正式启动队列和 DispatcherTimer，替换系统通知、写盘与同步。
param([string]$Repo = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework
. (Join-Path $Repo 'app\TaskStore.ps1')
$source = [IO.File]::ReadAllText((Join-Path $Repo 'app\WorkbenchWpf.ps1'), [Text.Encoding]::UTF8)
$ast = [scriptblock]::Create($source).Ast
foreach ($name in @('Start-WbStaggeredStartupTasks','Stop-WbStaggeredStartupTasks','Test-WbUiVisible',
        'Update-Reminders','Request-ReminderSchedule','Set-ReminderTimerInterval')) {
    $node = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $false)
    if (-not $node) { throw "找不到 $name" }
    . ([scriptblock]::Create($node.Extent.Text))
}

$trae = [scriptblock]::Create([IO.File]::ReadAllText((Join-Path $Repo 'app\wpf\TraeSync.ps1'), [Text.Encoding]::UTF8)).Ast
foreach ($node in $trae.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $n.Name -in @('script:Initialize-WbTraeBackground','script:Start-WbTraeBackground') }, $false)) {
    . ([scriptblock]::Create($node.Extent.Text))
}
function Invoke-WbTraeTick { $script:events.Add('trae') }

$script:checks = 0
function Assert-Startup([bool]$Condition, [string]$Name) {
    if (-not $Condition) { throw "FAIL $Name" }
    $script:checks++
}
$script:State = New-WbState
$script:Window = @{ IsVisible = $true; WindowState = 'Normal' }
$script:Ui = @{ StripText = @{Text=''}; StripPanel = @{Visibility='Collapsed'} }
$script:Load = @{}
$script:ReminderTimer = [Windows.Threading.DispatcherTimer]::new()
$script:IsAutomatedRun = $false
$script:Closed = $false
$script:events = [Collections.Generic.List[string]]::new()
$script:errors = [Collections.Generic.List[string]]::new()
function Write-AppLog($Text) { $script:errors.Add($Text) }
function Get-WbLogRoots($State) { 'synthetic' }
function Start-SyncScan($Manual) { $script:events.Add('scan') }
function Save-CurrentState { $script:events.Add('save'); Request-ReminderSchedule }
function Initialize-Notifications {
    if ($script:NotifyInitialized -or $script:failInit) { return }
    $script:events.Add('ready')
    $script:NotifyInitialized = $true
    function script:Send-WbNotification {
        param($Title,$TaskTitle,$Detail,$TaskId,$Status)
        $script:events.Add("send-$Status")
    }
}
$now = [datetimeoffset]::Now
$script:State.tasks = @(foreach ($i in 1..5) { New-WbTask -Title "due-$i" -Due $now.AddMinutes(-$i) -Kind Personal })
$script:State.shown = @{}
$watch = [Windows.Threading.DispatcherTimer]::new()
try {
    # 保存可能在托盘初始化前唤醒提醒。失败时不得把任务写为已提醒。
    $script:failInit = $true
    Update-Reminders
    Request-ReminderSchedule
    Assert-Startup ($script:State.shown.Count -eq 0 -and !$script:events.Count) '模块不可用时保留到期任务'
    Assert-Startup ($script:ReminderTimer.IsEnabled -and $script:ReminderTimer.Interval.TotalSeconds -gt 20) '初始化失败有退避重试'
    $script:ReminderTimer.Stop()
    $script:failInit = $false
    $script:ReminderRetryAt = $null

    Initialize-WbTraeBackground -DeferStart
    Assert-Startup (!$script:TraeTimer.IsEnabled -and !$script:events.Count) '首帧前不启动 TRAE 刷新'
    $script:Window.WindowState = 'Minimized'
    Start-WbStaggeredStartupTasks
    Assert-Startup ($script:StartupTaskTimer.IsEnabled) '最小化时仍建立启动任务'
    $timer = $script:StartupTaskTimer
    Start-WbStaggeredStartupTasks
    Assert-Startup ([object]::ReferenceEquals($timer,$script:StartupTaskTimer)) '重复启动不创建第二个计时器'
    $jobs = @($script:StartupTaskQueue.ToArray())
    Assert-Startup ($jobs[0].Name -eq 'TrayNotify' -and $jobs[1].Name -eq 'Reminder' -and $jobs[0].DueMs -lt $jobs[1].DueMs) '通知先于提醒'
    $frame = [Windows.Threading.DispatcherFrame]::new()
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    $watch.Interval = [timespan]::FromMilliseconds(40)
    $watch.Add_Tick({
        # 首个任务执行后模拟隐藏到托盘，队列仍必须执行完毕。
        if ($script:NotifyInitialized) { $script:Window.IsVisible = $false }
        if (-not $script:StartupTaskTimer.IsEnabled -or $deadline.ElapsedMilliseconds -gt 15000) { $frame.Continue = $false }
    })
    $watch.Start()
    [Windows.Threading.Dispatcher]::PushFrame($frame)
    $watch.Stop()
    Assert-Startup (-not $script:errors.Count) ($script:errors -join ' / ')
    Assert-Startup ($script:StartupTaskQueue.Count -eq 0 -and !$timer.IsEnabled -and !$script:StartupTaskSw.IsRunning) '队列排空后停止计时'
    Assert-Startup (($script:events -join ',') -eq 'ready,save,send-Due,send-Due,send-Due,send-Due,send-Due,scan,trae') '先持久化，再发五条提醒，最后两种同步各执行一次'
    $script:Window.IsVisible = $true
    $script:Window.WindowState = 'Normal'
    Update-Reminders
    Start-WbTraeBackground
    Assert-Startup ($script:TraeTimer.IsEnabled -and $script:events.Count -eq 9) '正在运行的同步计时器不发起第二次刷新'
    Assert-Startup ($script:State.shown.Count -eq 5 -and $script:events.Count -eq 9) '恢复后不重复提醒'

    $script:StartupTaskTimer = $null
    Start-WbStaggeredStartupTasks
    $script:Closed = $true
    Stop-WbStaggeredStartupTasks
    Start-WbStaggeredStartupTasks
    Assert-Startup (!$script:StartupTaskTimer.IsEnabled -and !$script:StartupTaskQueue.Count -and !$script:StartupTaskSw.IsRunning) '关闭后清空队列并禁止再次启动'
    Write-Output "Startup tasks: PASS=$script:checks"
} finally {
    $watch.Stop()
    if ($script:TraeTimer) { $script:TraeTimer.Stop() }
    $script:ReminderTimer.Stop()
    Stop-WbStaggeredStartupTasks
}
