# WorkbenchWpf.ps1：个人工作台 WPF 入口（Windows PowerShell 5.1，STA）。
# 复用 app 下既有 NandParser / NandTiming / TaskStore / BakeTiming / SessionSync。
# 本脚本不修改任何日志或测试 JSON；状态读写复用 TaskStore 的 schema 1 合同。
param(
    [int]$AutoCloseSeconds = 0,
    [string]$MarkerPath = '',
    [string]$ScreenshotDir = '',
    [string]$ThemeRegressionDir = '',
    [string]$ScreenshotSize = '1060x680,1320x860',
    [string]$ScreenshotThemes = 'Light,Dark',
    [string]$ScreenshotPages = 'Overview,Nand,Bake,Todo,Dppm,Usage,Links,Settings,UsedBlocks,Schedule'
)

$ErrorActionPreference = 'Stop'

# 初始化阶段失败时使用专用退出码，供 BAT 显示启动诊断提示。
$script:InitExitCode = 4
$script:DuplicateExitCode = 5
$script:InitPhase = 'assembly'
$script:StateDir = $null
$script:ScheduleView = $null
$script:Window = $null
$script:AppIcon = $null
$script:AppIconPath = $null
$script:NativeIconHandles = @()
$script:LoadedModules = @{ TaskStore = $true }
$script:LazyModules = @()
$script:PagesLoaded = @{ Overview = $true }
$script:PresetsLoaded = $false
$script:Mutex = $null
$script:ForceExit = $false
$script:ClosePromptActive = $false
$script:RestartRequested = $false
$script:NotifyInitialized = $false
$script:NotifyMutexSuffix = ''
$script:IsAutomatedRun = [bool]($AutoCloseSeconds -gt 0 -or $ScreenshotDir -or $ThemeRegressionDir -or $env:WB_SMOKE -or $env:WB_TODO_TEST -or $env:WB_PROP1_TEST -or $env:WB_WPF_DIAG -or $env:WB_DISABLE_TRAY)
$script:Closed = $false
$script:ContentRendered = $false
$script:ReminderRetryAt = $null
$script:SmokeError = ''
$script:Theme = 'Light'
$script:SidebarCollapsed = $false
$script:CurrentPage = 'Overview'
$script:Filter = 'All'
$script:ShowArchive = $false
$script:UpdatingGrid = $false
$script:TaskGridCollections = @{}
$script:UpdatingFilters = $false
$script:UpdatingSettings = $false
$script:Navigating = $false
$script:LastRefresh = [datetime]::MinValue
$script:UndoState = $null
$script:UndoTimer = $null
$script:SessionCompletedIds = New-Object 'System.Collections.Generic.HashSet[string]'
$script:Bake = @{ Loading = $true; Mode = 'Stage'; Task = $null; Result = $null }
$script:NandDetailState = 'Normal'
$script:Nand = @{
    Segments = @(); Estimates = @{}; Plan = $null; Timing = $null; Results = @(); ItemTexts = @()
    UpdatingList = $false; Generation = 0; Jobs = @(); Pool = $null; Busy = $false; SelectedChain = $null
    ManualJson = $false; InputVersion = 0; ScanJob = $null; ScanGen = 0
}
$script:Sync = @{ Async = $null; Ps = $null; Rs = $null; Cache = @{}; CacheScope = $null; CacheLoaded = $false; Generation = 0; Round = $null; Busy = $false }
$script:Ui = @{}
$script:PageScopes = @{}
$script:PreparedPages = @{}
$script:UiDirty = @{ Overview = $false; Todo = $false; Settings = $false; NavBadge = $false; Status = $false }
$script:PageTimeBounds = @{ Overview = $null; Todo = $null }
$script:LastLocalDate = [datetime]::Today
$script:NandOverdueIds = ''
$script:LastSyncSaveUtc = [datetimeoffset]::MinValue

function Test-WbUiVisible {
    return [bool]($script:Window -and $script:Window.IsVisible -and [string]$script:Window.WindowState -ne 'Minimized')
}
function Request-WbUiRefresh([string[]]$Pages = @(), [switch]$Status) {
    foreach ($page in $Pages) {
        if ($script:UiDirty.ContainsKey($page)) { $script:UiDirty[$page] = $true }
    }
    $taskPages = @($Pages | Where-Object { $_ -in @('Overview', 'Todo') })
    if ($taskPages.Count -gt 0) {
        $script:UiDirty.NavBadge = $true
        $now = [datetimeoffset]::Now
        foreach ($page in $taskPages) { Update-WbPageTimeBounds -Page $page -Now $now }
    }
    if ($Status) { $script:UiDirty.Status = $true }
    Invoke-WbFlushUiDirty
}
function Request-TaskUiRefresh([string[]]$Pages = @('Overview', 'Todo'), [switch]$IncludeSettings, [switch]$Status) {
    $targets = @($Pages)
    if ($IncludeSettings) { $targets += 'Settings' }
    Request-WbUiRefresh -Pages $targets -Status:$Status
}
function Invoke-WbFlushUiDirty {
    if (-not (Test-WbUiVisible)) { return }
    $pageRefreshed = $false
    $taskPageRefreshed = $false
    foreach ($page in @('Overview', 'Todo', 'Settings')) {
        if (-not $script:UiDirty[$page] -or $script:CurrentPage -ne $page) { continue }
        switch ($page) {
            'Overview' { Update-Overview; $script:LastRefresh = [datetime]::Now }
            'Todo' { Update-Todo }
            'Settings' { Update-Settings }
        }
        $script:UiDirty[$page] = $false
        $pageRefreshed = $true
        if ($page -in @('Overview', 'Todo')) { $taskPageRefreshed = $true }
    }
    if (-not $taskPageRefreshed -and $script:UiDirty.NavBadge) { Update-NavBadge }
    if (-not $pageRefreshed -and $script:UiDirty.Status) { Update-StatusBar }
}

function Update-WbPageTimeBounds([string]$Page, [datetimeoffset]$Now) {
    if ($Page -notin @('Overview', 'Todo')) { return }
    if ($null -eq $script:PageTimeBounds) { $script:PageTimeBounds = @{ Overview = $null; Todo = $null } }
    $nowUtc = $Now.UtcDateTime
    $nextDueUtc = [datetime]::MaxValue
    foreach ($t in @($script:State.tasks)) {
        if ($null -eq $t -or $t.archived) { continue }
        $due = Get-WbTaskDueOrNull $t
        if ($null -eq $due) { continue }
        $dueUtc = $due.UtcDateTime
        if ($dueUtc -gt $nowUtc -and $dueUtc -lt $nextDueUtc) { $nextDueUtc = $dueUtc }
    }
    $script:PageTimeBounds[$Page] = @{
        NextDueBoundaryUtc = $nextDueUtc
        NextMidnightLocal  = $Now.LocalDateTime.Date.AddDays(1)
        EvaluatedUtc       = $nowUtc
    }
}

function Test-WbLocalDateRollover([datetimeoffset]$Now) {
    $today = $Now.LocalDateTime.Date
    if ($null -eq $script:LastLocalDate) { $script:LastLocalDate = $today }
    if ($today -eq $script:LastLocalDate) { return $false }
    $script:LastLocalDate = $today
    if ($null -ne $script:SessionCompletedIds) { $script:SessionCompletedIds.Clear() }
    foreach ($key in @('Overview', 'Todo', 'NavBadge')) { $script:UiDirty[$key] = $true }
    return $true
}

function Get-WbNandOverdueIdSignature([datetimeoffset]$Now) {
    $ids = @($script:State.tasks | Where-Object { $null -ne $_ -and $_.kind -eq 'NandEta' -and -not $_.done -and -not $_.archived -and (Get-DueSortKey $_) -le $Now } | ForEach-Object { $_.id } | Sort-Object)
    return ($ids -join ',')
}

function Test-WbTimeBoundaryCrossed([string]$Page, [datetimeoffset]$Now) {
    $dateRolled = Test-WbLocalDateRollover $Now
    if ($null -eq $script:PageTimeBounds) { $script:PageTimeBounds = @{ Overview = $null; Todo = $null } }
    $key = $(if ($Page -in @('Overview', 'Todo')) { $Page } else { 'Overview' })
    $b = $script:PageTimeBounds[$key]
    if ($null -eq $b) {
        Update-WbPageTimeBounds -Page 'Overview' -Now $Now
        Update-WbPageTimeBounds -Page 'Todo' -Now $Now
        if ($dateRolled) {
            $script:NandOverdueIds = Get-WbNandOverdueIdSignature $Now
            foreach ($key in @('Overview', 'Todo', 'NavBadge', 'Status')) { $script:UiDirty[$key] = $true }
        }
        return $dateRolled
    }
    $crossedMidnight = ($Now.LocalDateTime -ge $b.NextMidnightLocal)
    $crossedDue = ($Now.UtcDateTime -ge $b.NextDueBoundaryUtc)
    $clockBack = ($Now.UtcDateTime -lt $b.EvaluatedUtc.AddSeconds(-5))
    if (-not ($crossedMidnight -or $crossedDue -or $clockBack -or $dateRolled)) { return $false }
    if ($crossedMidnight -and $null -ne $script:SessionCompletedIds) { $script:SessionCompletedIds.Clear() }
    Update-WbPageTimeBounds -Page 'Overview' -Now $Now
    Update-WbPageTimeBounds -Page 'Todo' -Now $Now
    $script:NandOverdueIds = Get-WbNandOverdueIdSignature $Now
    foreach ($key in @('Overview', 'Todo', 'NavBadge', 'Status')) { $script:UiDirty[$key] = $true }
    return $true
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
function Write-Diag([string]$Text) {
    try {
        if ($env:WB_WPF_DIAG) { [System.IO.File]::AppendAllText($env:WB_WPF_DIAG, ('[' + [datetime]::Now.ToString('HH:mm:ss.fff') + '] ' + $Text + "`r`n"), (New-Object System.Text.UTF8Encoding($false))) }
    } catch { }
}

# 与 NandTiming.ps1 的 Format-WbTime 默认格式（MM-dd HH:mm）保持一致；
# 总览页在未加载 NandTiming 的情况下也能格式化绑定的最后记录时间。
function Format-WbTimeShort([datetime]$T) {
    if ($null -eq $T) { return '—' }
    return $T.ToString('MM-dd HH:mm')
}

function Save-CurrentState {
    $script:StateNeedsSave = $true
    Save-WbState -Dir $script:StateDir -State $script:State -PreserveBackup:$script:Load.Recovered -RecoveryRequired:$script:Load.RecoveryRequired
    $script:StateNeedsSave = $false
    if ($script:Load) {
        $script:Load.Recovered = $false
        $script:Load.RecoveryRequired = $false
        $script:Load.Source = Join-Path $script:StateDir 'state.json'
    }
    try { [void](Request-ReminderSchedule) } catch { Write-AppLog ('安排下次提醒失败：' + $_.Exception.Message) }
}
function Save-State([switch]$PassThru) {
    try {
        Save-CurrentState
        if ($PassThru) { return $true }
    }
    catch {
        Write-AppLog ('状态保存失败：' + $_.Exception.Message)
        if ($script:Ui.StatusText) { $script:Ui.StatusText.Text = '状态保存失败：' + $_.Exception.Message }
        if ($PassThru) { return $false }
    }
}

function Get-CurrentThemeName { return $script:Theme }
function Sync-TraySettingsUi {
    if ($script:PagesLoaded['Settings']) {
        $saveError = $(if ($script:Ui.StatusText) { [string]$script:Ui.StatusText.Text } else { '' })
        Update-Settings
        if ($saveError -like '状态保存失败：*' -and $script:Ui.StatusText) { $script:Ui.StatusText.Text = $saveError }
    }
}
function Initialize-Notifications {
    if ($script:NotifyInitialized -or $env:WB_DISABLE_TRAY) { return }
    if ($script:IsAutomatedRun -and -not $env:WB_NOTIFY_TEST) { return }
    try {
        . (Join-Path $script:WpfDir 'NotifySupport.ps1')
        $wbRoot = Split-Path -Parent $PSScriptRoot
        Initialize-WbNotifySupport -Window $script:Window -State $script:State -StateDir $script:StateDir -MutexSuffix $script:NotifyMutexSuffix -IconPath $script:AppIconPath -AppDir $wbRoot -Automated $script:IsAutomatedRun -SaveAction ${function:Save-State} -ScanAction ${function:Start-SyncScan} -ExitAction ${function:Request-WorkbenchExit} -LocateAction ${function:Show-BoundTodo} -NavigateAction ${function:Show-Page} -ThemeAction ${function:Set-ThemeAndRefresh} -GetThemeAction ${function:Get-CurrentThemeName} -SyncUiAction ${function:Sync-TraySettingsUi}
        $global:WbNotify.RestartAction = ${function:Request-WorkbenchRestart}
        $global:WbNotify.ConfirmCompletionAction = ${function:Confirm-NandCompletion}
        $script:NotifyInitialized = $true
        Write-Diag 'NotifySupport ready'
    } catch { Write-AppLog ('提醒模块初始化失败：' + $_.Exception.Message) }
}
function Request-WorkbenchExit {
    $script:ForceExit = $true
    if (Get-Command Dispose-WbNotifications -ErrorAction SilentlyContinue) { Dispose-WbNotifications }
    if ($script:Window) { $script:Window.Close() }
}
function Request-WorkbenchRestart {
    # 保存失败时留在当前窗口，避免丢失尚未持久化的修改。
    Save-CurrentState
    $script:RestartRequested = $true
    Request-WorkbenchExit
}
function Confirm-NandCompletion([string]$TaskId) {
    $task = $script:State.tasks | Where-Object { $_.id -eq $TaskId } | Select-Object -First 1
    if (-not $task -or $task.kind -ne 'NandEta' -or $task.done -or $task.archived) { return }
    Set-WbTaskStatus $task 'Done'
    Save-State
    Request-TaskUiRefresh
}
function Set-NandCompletionSeen([string]$TaskId, [string]$Status, [string]$LastEventTime) {
    if (-not $TaskId -or -not $LastEventTime) { return $null }
    if ($Status -eq 'Done') {
        $task = Find-WbTask $script:State $TaskId
        if ($task -and -not $task.done) { $task.binding['completionDetectedAt'] = $LastEventTime }
    }
    $key = "$TaskId|nand-done|$LastEventTime"
    if ($script:State.shown.ContainsKey($key)) { return $null }
    $script:State.shown[$key] = [datetimeoffset]::Now.ToString('o')
    return $key
}
function Publish-NandCompletionNotification([string]$TaskId, [string]$TaskTitle, [string]$Status, [string]$LastEventTime) {
    if (Get-Command Send-WbNotification -ErrorAction SilentlyContinue) {
        $title = $(if ($Status -eq 'LikelyDone') { '疑似已完成' } else { '测试已完成' })
        $time = $LastEventTime
        try { $time = [datetime]::Parse($LastEventTime, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind).ToString('yyyy-MM-dd HH:mm:ss') } catch { }
        $detail = $(if ($Status -eq 'LikelyDone') { "全部步骤已执行且循环达标，仅最后一步缺完成标记`n最后记录：$time" } else { "最后记录：$time" })
        Send-WbNotification -Title $title -TaskTitle $TaskTitle -Detail $detail -TaskId $TaskId -Status $Status
    }
}
function Send-NandCompletionNotification([string]$TaskId, [string]$TaskTitle, [string]$Status, [string]$LastEventTime) {
    $task = Find-WbTask $script:State $TaskId
    $previous = $task.binding.completionDetectedAt
    $key = Set-NandCompletionSeen $TaskId $Status $LastEventTime
    if (-not $key -and $task.binding.completionDetectedAt -ceq $previous) { return $false }
    $neededBefore = $script:StateNeedsSave
    try { Save-CurrentState }
    catch {
        if ($task -and $task.binding) { $task.binding.completionDetectedAt = $previous }
        if ($key) { [void]$script:State.shown.Remove($key) }
        $script:StateNeedsSave = $neededBefore
        Write-AppLog ('测试完成通知保存失败：' + $_.Exception.Message)
        return $false
    }
    if ($key) { Publish-NandCompletionNotification $TaskId $TaskTitle $Status $LastEventTime }
    return [bool]$key
}
function Send-NandResultNotifications($Results) {
    $dispatch = New-Object 'System.Collections.Generic.List[object]'
    $backups = @{}
    $metadataChanged = $false
    foreach ($result in @($Results)) {
        $timing = $result.Timing
        if ($null -eq $timing -or $timing.Status -notin @('Done', 'LikelyDone')) { continue }
        $task = Find-BoundTask (Get-NandKey $timing)
        if ($null -eq $task -or $task.done -or $task.archived) { continue }
        $id = [string]$task.id
        if (-not $backups.ContainsKey($id)) { $backups[$id] = $task.binding.completionDetectedAt }
        $lastEvent = $timing.LastEventTime.ToString('o')
        $key = Set-NandCompletionSeen $id ([string]$timing.Status) $lastEvent
        if ($key) { $dispatch.Add(@{ TaskId=$id; Title=[string]$task.title; Status=[string]$timing.Status; LastEventTime=$lastEvent; Key=$key }) }
        if ($task.binding.completionDetectedAt -cne $backups[$id]) { $metadataChanged = $true }
    }
    if ($dispatch.Count -eq 0 -and -not $metadataChanged) { return }
    $neededBefore = $script:StateNeedsSave
    try { Save-CurrentState }
    catch {
        foreach ($item in $dispatch) { [void]$script:State.shown.Remove($item.Key) }
        foreach ($id in @($backups.Keys)) {
            $task = Find-WbTask $script:State $id
            if ($task -and $task.binding) { $task.binding.completionDetectedAt = $backups[$id] }
        }
        $script:StateNeedsSave = $neededBefore
        Write-AppLog ('测试完成通知保存失败：' + $_.Exception.Message)
        return
    }
    foreach ($item in $dispatch) { Publish-NandCompletionNotification $item.TaskId $item.Title $item.Status $item.LastEventTime }
}

function Initialize-AppShellIdentity {
    try {
        if (-not ('WbShellNative' -as [type])) {
            # 用 Reflection.Emit 直接生成 P/Invoke 类型，避免 Add-Type 调用 csc.exe 编译（启动期节省约 80ms）。
            $asm = [System.Reflection.Emit.AssemblyBuilder]::DefineDynamicAssembly((New-Object System.Reflection.AssemblyName('WbShellNativeAsm')), [System.Reflection.Emit.AssemblyBuilderAccess]::Run)
            $mod = $asm.DefineDynamicModule('WbShellNativeMod')
            $tb = $mod.DefineType('WbShellNative', [System.Reflection.TypeAttributes]::Public)
            $mattrs = [System.Reflection.MethodAttributes]::Public -bor [System.Reflection.MethodAttributes]::Static -bor [System.Reflection.MethodAttributes]::PinvokeImpl
            $cc = [System.Reflection.CallingConventions]::Standard
            $winapi = [System.Runtime.InteropServices.CallingConvention]::Winapi
            $unicode = [System.Runtime.InteropServices.CharSet]::Unicode
            $auto = [System.Runtime.InteropServices.CharSet]::Auto
            # 原生句柄和尺寸是直接返回值，不能由 CLR 当作 HRESULT 再转换。
            foreach ($method in @(
                    $tb.DefinePInvokeMethod('SetCurrentProcessExplicitAppUserModelID', 'shell32.dll', $mattrs, $cc, [int], [System.Type[]]@([string]), $winapi, $unicode)
                    $tb.DefinePInvokeMethod('SendMessage', 'user32.dll', $mattrs, $cc, [IntPtr], [System.Type[]]@([IntPtr], [int], [IntPtr], [IntPtr]), $winapi, $auto)
                    $tb.DefinePInvokeMethod('GetSystemMetrics', 'user32.dll', $mattrs, $cc, [int], [System.Type[]]@([int]), $winapi, $auto)
                    $tb.DefinePInvokeMethod('LoadImage', 'user32.dll', $mattrs, $cc, [IntPtr], [System.Type[]]@([IntPtr], [string], [uint32], [int], [int], [uint32]), $winapi, $unicode)
                    $tb.DefinePInvokeMethod('DestroyIcon', 'user32.dll', $mattrs, $cc, [bool], [System.Type[]]@([IntPtr]), $winapi, $auto)
                )) {
                $method.SetImplementationFlags([System.Reflection.MethodImplAttributes]::PreserveSig)
            }
            foreach ($sig in @(
                    @('MonitorFromWindow', [IntPtr], [System.Type[]]@([IntPtr], [uint32])),
                    @('GetMonitorInfoW', [bool], [System.Type[]]@([IntPtr], [IntPtr]))
                )) {
                $pm = $tb.DefinePInvokeMethod($sig[0], 'user32.dll', $mattrs, $cc, $sig[1], $sig[2], $winapi, $unicode)
                $pm.SetImplementationFlags([System.Reflection.MethodImplAttributes]::PreserveSig)
            }
            [void]$tb.CreateType()
        }
        [void][WbShellNative]::SetCurrentProcessExplicitAppUserModelID('PersonalWorkbench.App')
    } catch { Write-Diag ('AppUserModelID 跳过：' + $_.Exception.Message) }
}
function Initialize-AppIcon {
    # 只记录图标路径；不在启动前解码 .ico，改由窗口 SourceInitialized 时用 LoadImage 直接取句柄。
    try {
        $p = Join-Path $script:WpfDir 'app.ico'
        if ([System.IO.File]::Exists($p)) { $script:AppIconPath = $p }
    } catch { Write-Diag ('加载应用图标失败：' + $_.Exception.Message) }
}
function Set-WindowNativeIcon($Win) {
    try {
        if (-not $script:AppIconPath -or -not ('WbShellNative' -as [type])) { return }
        $hwnd = (New-Object System.Windows.Interop.WindowInteropHelper($Win)).Handle
        if ($hwnd -eq [IntPtr]::Zero) { return }
        $smW = [Math]::Max(16, [WbShellNative]::GetSystemMetrics(49))
        $lgW = [Math]::Max(32, [WbShellNative]::GetSystemMetrics(11))
        $hSmall = [WbShellNative]::LoadImage([IntPtr]::Zero, $script:AppIconPath, 1, $smW, $smW, 0x0010)
        $hLarge = [WbShellNative]::LoadImage([IntPtr]::Zero, $script:AppIconPath, 1, $lgW, $lgW, 0x0010)
        if ($hSmall -ne [IntPtr]::Zero) { [void][WbShellNative]::SendMessage($hwnd, 0x0080, [IntPtr]::Zero, $hSmall); $script:NativeIconHandles += $hSmall }
        if ($hLarge -ne [IntPtr]::Zero) {
            [void][WbShellNative]::SendMessage($hwnd, 0x0080, [IntPtr]1, $hLarge); $script:NativeIconHandles += $hLarge
            if (-not $script:AppIcon) {
                try {
                    $bmp = [System.Windows.Interop.Imaging]::CreateBitmapSourceFromHIcon($hLarge, [System.Windows.Int32Rect]::Empty, [System.Windows.Media.Imaging.BitmapSizeOptions]::FromEmptyOptions())
                    $bmp.Freeze(); $script:AppIcon = $bmp
                } catch { }
            }
        }
        if ($script:AppIcon) { try { $Win.Icon = $script:AppIcon } catch { } }
    } catch { Write-Diag ('设置窗口句柄图标失败：' + $_.Exception.Message) }
}
function Apply-WindowIcon($Win) {
    if ($null -eq $Win) { return }
    if ($script:AppIcon) { try { $Win.Icon = $script:AppIcon } catch { } }
    if (-not $script:AppIconPath) { return }
    $Win.Add_SourceInitialized({ param($s, $e) Set-WindowNativeIcon $s })
}
function Register-MainWindowMaxBoundsHook($Win) {
    if ($null -eq $Win -or -not ('WbShellNative' -as [type])) { return }
    $Win.Add_SourceInitialized({
            param($s, $e)
            try {
                $src = [System.Windows.Interop.HwndSource]::FromVisual($s)
                if ($null -eq $src) { return }
                $hook = [System.Windows.Interop.HwndSourceHook] {
                    param($hwnd, $msg, $wParam, $lParam, [ref]$handled)
                    if ($msg -eq 0x0024 -and $lParam -ne [IntPtr]::Zero) {
                        $mon = [WbShellNative]::MonitorFromWindow($hwnd, 2)
                        if ($mon -ne [IntPtr]::Zero) {
                            $mi = [System.Runtime.InteropServices.Marshal]::AllocHGlobal(40)
                            try {
                                [System.Runtime.InteropServices.Marshal]::WriteInt32($mi, 0, 40)
                                if ([WbShellNative]::GetMonitorInfoW($mon, $mi)) {
                                    $mL = [System.Runtime.InteropServices.Marshal]::ReadInt32($mi, 4)
                                    $mT = [System.Runtime.InteropServices.Marshal]::ReadInt32($mi, 8)
                                    $wL = [System.Runtime.InteropServices.Marshal]::ReadInt32($mi, 20)
                                    $wT = [System.Runtime.InteropServices.Marshal]::ReadInt32($mi, 24)
                                    $wR = [System.Runtime.InteropServices.Marshal]::ReadInt32($mi, 28)
                                    $wB = [System.Runtime.InteropServices.Marshal]::ReadInt32($mi, 32)
                                    # WindowStyle=None + WindowChrome 默认按整屏含隐藏边框最大化，会把底部状态栏压进任务栏；
                                    # 按当前显示器 WorkArea 修正 WM_GETMINMAXINFO 并同步最小拖拽尺寸。
                                    [System.Runtime.InteropServices.Marshal]::WriteInt32($lParam, 8,  ($wR - $wL))
                                    [System.Runtime.InteropServices.Marshal]::WriteInt32($lParam, 12, ($wB - $wT))
                                    [System.Runtime.InteropServices.Marshal]::WriteInt32($lParam, 16, ($wL - $mL))
                                    [System.Runtime.InteropServices.Marshal]::WriteInt32($lParam, 20, ($wT - $mT))
                                    $hs = [System.Windows.Interop.HwndSource]::FromHwnd($hwnd)
                                    $win = $(if ($hs) { $hs.RootVisual } else { $null })
                                    if ($win) {
                                        $scaleX = 1.0; $scaleY = 1.0
                                        if ($hs.CompositionTarget) {
                                            $m = $hs.CompositionTarget.TransformToDevice
                                            if ($m.M11 -gt 0) { $scaleX = $m.M11 }
                                            if ($m.M22 -gt 0) { $scaleY = $m.M22 }
                                        }
                                        if ($win.MinWidth -gt 0) { [System.Runtime.InteropServices.Marshal]::WriteInt32($lParam, 24, [int][Math]::Ceiling($win.MinWidth * $scaleX)) }
                                        if ($win.MinHeight -gt 0) { [System.Runtime.InteropServices.Marshal]::WriteInt32($lParam, 28, [int][Math]::Ceiling($win.MinHeight * $scaleY)) }
                                    }
                                    $handled.Value = $true
                                }
                            } finally { [System.Runtime.InteropServices.Marshal]::FreeHGlobal($mi) }
                        }
                    }
                    return [IntPtr]::Zero
                }
                $src.AddHook($hook)
                $script:WindowMaxBoundsHook = $hook
            } catch { Write-Diag ('注册最大化工作区限制失败：' + $_.Exception.Message) }
        })
}

function Get-Brush([string]$Key) {
    $brush = Get-WbResource $Key
    if ($null -ne $brush) { return $brush }
    return [System.Windows.Media.Brushes]::Transparent
}
function Set-DynamicForeground($Element, [string]$Key) {
    if ($null -eq $Element -or -not $Key) { return }
    $prop = $null
    if ($Element -is [System.Windows.Controls.TextBlock]) { $prop = [System.Windows.Controls.TextBlock]::ForegroundProperty }
    elseif ($Element -is [System.Windows.Controls.Control]) { $prop = [System.Windows.Controls.Control]::ForegroundProperty }
    if ($null -eq $prop) { return }
    $Element.SetResourceReference($prop, $Key)
}
function Set-DynamicBackground($Element, [string]$Key) {
    if ($null -eq $Element -or -not $Key) { return }
    $prop = $null
    if ($Element -is [System.Windows.Controls.Border]) { $prop = [System.Windows.Controls.Border]::BackgroundProperty }
    elseif ($Element -is [System.Windows.Controls.Panel]) { $prop = [System.Windows.Controls.Panel]::BackgroundProperty }
    elseif ($Element -is [System.Windows.Controls.Control]) { $prop = [System.Windows.Controls.Control]::BackgroundProperty }
    if ($null -eq $prop) { return }
    $Element.SetResourceReference($prop, $Key)
}
function Set-NandDetailState([string]$State = 'Normal') {
    switch ($State) {
        'Loading' { $key = 'Brush.TextMuted' }
        'Warning' { $key = 'Brush.Orange' }
        'Error' { $key = 'Brush.Red' }
        default { $State = 'Normal'; $key = 'Brush.Text' }
    }
    $script:NandDetailState = $State
    if ($script:Ui.NandDetail) { Set-DynamicForeground $script:Ui.NandDetail $key }
}

function Save-ThemePreference {
    try {
        [void][System.IO.Directory]::CreateDirectory($script:StateDir)
        $json = ConvertTo-Json -InputObject @{ theme = $script:Theme; sidebarCollapsed = [bool]$script:SidebarCollapsed } -Depth 3
        [System.IO.File]::WriteAllText((Join-Path $script:StateDir 'wpf-theme.json'), $json, (New-Object System.Text.UTF8Encoding($false)))
    } catch { Write-AppLog ('主题偏好保存失败：' + $_.Exception.Message) }
}

function Get-SavedPreferences {
    $res = @{ Theme = 'Light'; SidebarCollapsed = $false }
    try {
        $p = Join-Path $script:StateDir 'wpf-theme.json'
        if ([System.IO.File]::Exists($p)) {
            $obj = [System.IO.File]::ReadAllText($p, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
            if ([string]$obj.theme -in @('Light', 'Dark')) { $res.Theme = [string]$obj.theme }
            if ($null -ne $obj.PSObject.Properties['sidebarCollapsed']) { $res.SidebarCollapsed = [bool]$obj.sidebarCollapsed }
        }
    } catch { }
    return $res
}

function Get-SavedTheme {
    return (Get-SavedPreferences).Theme
}

function Ensure-ModuleLoaded([string[]]$Names) {
    foreach ($name in @($Names)) {
        if ($script:LoadedModules[$name]) { continue }
        # 通过在模块作用域内执行文件，再把导出函数注册到全局，保留文件自身的 $script: 状态，
        # 同时让脚本作用域与事件处理器都能按名字调用（函数内 dot-source 会随函数作用域销毁）。
        $path = Join-Path $script:AppDir ($name + '.ps1')
        $content = [System.IO.File]::ReadAllText($path, [System.Text.Encoding]::UTF8)
        $module = New-Module -Name ('WbLazy_' + $name) -ScriptBlock ([scriptblock]::Create($content))
        foreach ($k in @($module.ExportedFunctions.Keys)) {
            Set-Item -Path ('function:global:' + $k) -Value $module.ExportedFunctions[$k].ScriptBlock -Force
        }
        $script:LazyModules += $module
        $script:LoadedModules[$name] = $true
    }
}
function Ensure-BakePresetsLoaded {
    if ($script:PresetsLoaded) { return }
    Ensure-ModuleLoaded @('BakeTiming')
    $script:Presets = Import-BakePresets (Join-Path $script:AppDir 'BakePresets.json')
    $script:PresetsLoaded = $true
}

function Update-ThemeToggleAppearance {
    $btn = $script:Ui.ThemeToggle
    if (-not $btn) { return }
    $btn.Content = $(if ($script:Theme -eq 'Light') { '深色主题' } else { '浅色主题' })
    $btn.ToolTip = '切换到' + $btn.Content
}

function Set-SidebarIconState([bool]$Collapsed, [bool]$Animate) {
    $u = $script:Ui
    $changes = @(
        @{ Element = $u.SidebarToggleDivider; Property = [System.Windows.Media.TranslateTransform]::XProperty; Value = $(if ($Collapsed) { 5 } else { 0 }); Transform = $true },
        @{ Element = $u.SidebarToggleChevron; Property = [System.Windows.Media.TranslateTransform]::XProperty; Value = $(if ($Collapsed) { -2 } else { 0 }); Transform = $true },
        @{ Element = $u.SidebarToggleChevron; Property = [System.Windows.UIElement]::OpacityProperty; Value = $(if ($Collapsed) { 0 } else { 1 }); Transform = $false },
        @{ Element = $u.SidebarToggleChevronCollapsed; Property = [System.Windows.Media.TranslateTransform]::XProperty; Value = $(if ($Collapsed) { 0 } else { 2 }); Transform = $true },
        @{ Element = $u.SidebarToggleChevronCollapsed; Property = [System.Windows.UIElement]::OpacityProperty; Value = $(if ($Collapsed) { 1 } else { 0 }); Transform = $false }
    )
    foreach ($change in $changes) {
        $element = $change.Element; $property = $change.Property; $value = [double]$change.Value
        if ($null -eq $element) { continue }
        $target = $(if ($change.Transform) { $element.RenderTransform } else { $element })
        $target.BeginAnimation($property, $null)
        if ($Animate) {
            $ease = New-Object System.Windows.Media.Animation.CubicEase
            $ease.EasingMode = [System.Windows.Media.Animation.EasingMode]::EaseInOut
            $animation = New-Object System.Windows.Media.Animation.DoubleAnimation($value, [TimeSpan]::FromMilliseconds(140))
            $animation.EasingFunction = $ease
            $target.BeginAnimation($property, $animation)
        } else {
            $target.SetValue($property, $value)
        }
    }
}

function Set-SidebarCollapsed([bool]$Collapsed, [bool]$Animate = $false) {
    $script:SidebarCollapsed = $Collapsed
    $u = $script:Ui
    if ($u.SidebarColumn) { $u.SidebarColumn.Width = [System.Windows.GridLength]::new($(if ($Collapsed) { 0 } else { 172 })) }
    if ($u.SidebarNavPanel) {
        $u.SidebarNavPanel.Margin = $(if ($Collapsed) { [System.Windows.Thickness]::new(6, 10, 6, 8) } else { [System.Windows.Thickness]::new(10, 12, 10, 8) })
        $u.SidebarNavPanel.Visibility = $(if ($Collapsed) { 'Collapsed' } else { 'Visible' })
    }
    if ($u.SidebarFooterPanel) {
        $u.SidebarFooterPanel.Margin = $(if ($Collapsed) { [System.Windows.Thickness]::new(6, 0, 6, 12) } else { [System.Windows.Thickness]::new(10, 0, 10, 12) })
        $u.SidebarFooterPanel.Visibility = $(if ($Collapsed) { 'Collapsed' } else { 'Visible' })
    }
    if ($u.SidebarHeaderRow) {
        $u.SidebarHeaderRow.Margin = $(if ($Collapsed) { [System.Windows.Thickness]::new(0, 0, 0, 6) } else { [System.Windows.Thickness]::new(8, 0, 0, 6) })
        $u.SidebarHeaderRow.Visibility = $(if ($Collapsed) { 'Collapsed' } else { 'Visible' })
    }
    $vis = $(if ($Collapsed) { 'Collapsed' } else { 'Visible' })
    if ($u.SidebarSectionLabel) { $u.SidebarSectionLabel.Visibility = $vis }
    if ($u.SidebarFooterCaption) { $u.SidebarFooterCaption.Visibility = $vis }
    if ($u.SidebarToggle) {
        Set-SidebarIconState $Collapsed $Animate
        $u.SidebarToggle.ToolTip = $(if ($Collapsed) { '展开导航栏 (Ctrl+B)' } else { '收起导航栏 (Ctrl+B)' })
        [System.Windows.Automation.AutomationProperties]::SetName($u.SidebarToggle, $(if ($Collapsed) { '展开导航栏' } else { '收起导航栏' }))
    }
    foreach ($tName in @('NavTextOverview', 'NavTextNand', 'NavTextBake', 'NavTextUsedBlocks', 'NavTextSchedule', 'NavTextTodo', 'NavTextSettings', 'NavTextDppm', 'NavTextUsage', 'NavTextLinks')) {
        if ($u[$tName]) { $u[$tName].Visibility = $vis }
    }
    foreach ($nName in @('NavOverview', 'NavNand', 'NavBake', 'NavUsedBlocks', 'NavSchedule', 'NavTodo', 'NavSettings', 'NavDppm', 'NavUsage', 'NavLinks')) {
        if ($u[$nName]) { $u[$nName].HorizontalContentAlignment = $(if ($Collapsed) { 'Center' } else { 'Stretch' }) }
    }
    if ($u.NavTodoBadge) {
        $u.NavTodoBadge.Padding = $(if ($Collapsed) { [System.Windows.Thickness]::new(4, 0, 4, 0) } else { [System.Windows.Thickness]::new(8, 2, 8, 2) })
        $u.NavTodoBadge.CornerRadius = [System.Windows.CornerRadius]::new($(if ($Collapsed) { 7 } else { 9 }))
        $u.NavTodoBadge.Margin = $(if ($Collapsed) { [System.Windows.Thickness]::new(0) } else { [System.Windows.Thickness]::new(0, 0, 4, 0) })
    }
    if ($u.NavTodoBadgeText) { $u.NavTodoBadgeText.FontSize = $(if ($Collapsed) { 9.5 } else { 10.5 }) }
}

function Toggle-Sidebar {
    Set-SidebarCollapsed (-not $script:SidebarCollapsed) $true
    Save-ThemePreference
}

function Apply-Theme([string]$Name) {
    if ($Name -notin @('Light', 'Dark')) { $Name = 'Light' }
    Apply-WbAppTheme -Theme $Name
    $script:Theme = $Name
    Update-ThemeToggleAppearance
    if ($script:ScheduleView) { $script:ScheduleView.SetDark($Name -eq 'Dark') }
    if ($script:Ui.StatusRight) { $script:Ui.StatusRight.Text = $(if ($Name -eq 'Light') { '冷白主题' } else { '深岩主题' }) }
    if ($script:NotifyInitialized) { Update-WbTrayShadowOpacity }
}

function Set-ThemeAndRefresh([string]$Name) {
    if ($Name -notin @('Light', 'Dark')) { return }
    Apply-Theme $Name
    Save-ThemePreference
}

function Switch-Theme {
    $next = $(if ($script:Theme -eq 'Light') { 'Dark' } else { 'Light' })
    Set-ThemeAndRefresh $next
}
function Toggle-Maximize {
    try {
        if ($script:Window.WindowState -eq [System.Windows.WindowState]::Maximized) {
            $script:Window.WindowState = [System.Windows.WindowState]::Normal
        } else {
            $script:Window.WindowState = [System.Windows.WindowState]::Maximized
        }
    } catch { }
}

function Get-WeekdayCn($D) { return @('周日', '周一', '周二', '周三', '周四', '周五', '周六')[[int]$D.DayOfWeek] }
# 临时 ETA 的待办没有截止时间：展示层统一显示「待数据补齐」，不出现任何时间。
function Get-DueTextOrPending($Task) {
    $due = Get-WbTaskDueOrNull $Task
    if ($null -eq $due) { return '待数据补齐' }
    return $due.LocalDateTime.ToString('MM-dd HH:mm')
}
function Get-DueSortKey($Task) {
    $due = Get-WbTaskDueOrNull $Task
    if ($null -eq $due) { return [System.DateTimeOffset]::MaxValue }
    return $due
}
function Get-TodoCategory($Task) {
    if ($Task.kind -in @('NandEta', 'Bake')) { return 'Test' }
    return 'Personal'
}
function Get-StageStatusText([string]$S) {
    $map = @{ Done = '已完成'; Estimated = '估算中'; UserEstimate = '按填写时长'; ObservedOnly = '仅观测'; Unknown = '未知'; NeedsConfirm = '待确认'; NotStarted = '未开始' }
    if ($map.ContainsKey($S)) { return $map[$S] }
    return $S
}
function Test-ProvisionalTiming($T) {
    return [bool]($null -ne $T -and $T.Status -eq 'Partial' -and $null -ne $T.ProvisionalEta)
}
function Get-PlanStatusText($T) {
    switch ($T.Status) {
        'Done' { return "已完成：全部 $($T.Stages.Count) 个步骤均有记录且循环量达标（最后记录 $(Format-WbTime $T.LastEventTime -Seconds)）" }
        'LikelyDone' { return "疑似完成：全部步骤均已执行、循环量达标，仅最后一步没有完成标记（最后记录 $(Format-WbTime $T.LastEventTime -Seconds)）" }
        'Estimated' { return "预计结束 $(Format-WbTime $T.Eta)（从日志最后记录起还需 $(Format-WbDuration ($T.KnownSeconds + $T.ExternalWaitSeconds))）" }
        'Partial' {
            if (Test-ProvisionalTiming $T) {
                return "暂不生成截止时间：缺少未知阶段 $($T.Unknown -join '、')；自动拉取补齐后自动写入并计入统计"
            }
            return "暂不能估算整场结束时间：已知部分还需 $(Format-WbDuration $T.KnownSeconds)，另有未知项 $($T.Unknown -join '、')"
        }
        default { return "暂不能估算：未知项 $($T.Unknown -join '、')" }
    }
}

function New-Row([hashtable]$Values) { return [pscustomobject]$Values }
function Set-GridItems($Grid, $Rows) {
    $oc = New-Object 'System.Collections.ObjectModel.ObservableCollection[object]'
    if ($null -ne $Rows) {
        foreach ($r in $Rows) { if ($null -ne $r) { [void]$oc.Add($r) } }
    }
    $Grid.ItemsSource = $oc
}
function Get-SelectedTask($Grid) {
    if ($Grid -and $Grid.SelectedItem -and $Grid.SelectedItem.PSObject.Properties['Task']) { return $Grid.SelectedItem.Task }
    return $null
}
function Get-TodoRowCount {
    if (-not $script:PagesLoaded['Todo']) { return 0 }
    return $script:Ui.TodoGrid.Items.Count
}
function Get-SelectedTodos {
    if (-not $script:PagesLoaded['Todo']) { return @() }
    $list = New-Object System.Collections.Generic.List[object]
    $g = $script:Ui.TodoGrid
    if ($g -and $g.SelectedItems) {
        foreach ($row in @($g.SelectedItems)) {
            if ($row -and $row.PSObject.Properties['Task'] -and $row.Task) { [void]$list.Add($row.Task) }
        }
    }
    return $list.ToArray()
}
function Get-SelectedTodo {
    $sel = @(Get-SelectedTodos)
    if ($sel.Count -gt 0) { return $sel[0] }
    return $null
}

function Show-Page([string]$Name) {
    if ($Name -notin @('Overview', 'Nand', 'Bake', 'Todo', 'Settings', 'Dppm', 'Usage', 'Links', 'UsedBlocks', 'Schedule')) { return }
    if ($script:Ui.QuickJumpOverlay -and $script:Ui.QuickJumpOverlay.Visibility -eq 'Visible') { Close-QuickJump }
    if ($script:CurrentPage -eq 'Usage' -and $Name -ne 'Usage') { Set-WbUsagePageVisible $false }
    if ($script:CurrentPage -eq 'Links' -and $Name -ne 'Links' -and (Get-Command Flush-WbLinksSearch -ErrorAction SilentlyContinue)) {
        Flush-WbLinksSearch
    }
    if ($script:CurrentPage -eq 'Dppm' -and $Name -ne 'Dppm') {
        [void](Complete-DppmEdit); Update-DppmRecordConfidence
    }
    if ($script:CurrentPage -eq 'Schedule' -and $script:ScheduleView) { $script:ScheduleView.Flush() }
    Ensure-PageLoaded $Name
    $script:CurrentPage = $Name
    $script:Navigating = $true
    try {
        $script:Ui.PageOverview.Visibility = $(if ($Name -eq 'Overview') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageNand.Visibility = $(if ($Name -eq 'Nand') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageBake.Visibility = $(if ($Name -eq 'Bake') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageTodo.Visibility = $(if ($Name -eq 'Todo') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageSettings.Visibility = $(if ($Name -eq 'Settings') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageDppm.Visibility = $(if ($Name -eq 'Dppm') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageUsage.Visibility = $(if ($Name -eq 'Usage') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageLinks.Visibility = $(if ($Name -eq 'Links') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageSchedule.Visibility = $(if ($Name -eq 'Schedule') { 'Visible' } else { 'Collapsed' })
        $script:Ui.PageUsedBlocks.Visibility = $(if ($Name -eq 'UsedBlocks') { 'Visible' } else { 'Collapsed' })
        foreach ($pair in @(@('Overview', $script:Ui.NavOverview), @('Nand', $script:Ui.NavNand), @('Bake', $script:Ui.NavBake), @('UsedBlocks', $script:Ui.NavUsedBlocks), @('Schedule', $script:Ui.NavSchedule), @('Todo', $script:Ui.NavTodo), @('Settings', $script:Ui.NavSettings), @('Dppm', $script:Ui.NavDppm), @('Usage', $script:Ui.NavUsage), @('Links', $script:Ui.NavLinks))) {
            $pair[1].IsChecked = ($pair[0] -eq $Name)
        }
    } finally { $script:Navigating = $false }
    # 首次显示前 Update-Overview 会用同一个时间点初始化两个页面的截止边界。
    if (-not $script:ContentRendered -and $Name -eq 'Overview' -and -not $script:Window.IsVisible) { return }
    $now = [datetimeoffset]::Now
    [void](Test-WbLocalDateRollover $now)
    [void](Test-WbTimeBoundaryCrossed 'Overview' $now)
    [void](Test-WbTimeBoundaryCrossed 'Todo' $now)
    if ($Name -eq 'Settings' -and !$script:UiDirty.Settings) { Start-SettingsProbes -OnlyIfExpired }
    Invoke-WbFlushUiDirty
    if ($Name -eq 'Nand') { Update-NandBindActions }
    if ($Name -eq 'Usage') { Set-WbUsagePageVisible $true }
}

function Update-StatusBar {
    if ($script:ContentRendered -and -not (Test-WbUiVisible)) { $script:UiDirty.Status = $true; return }
    $s = $script:State
    $txt = ''
    $colorKey = 'Brush.TextMuted'
    if ($script:Sync.Busy) {
        $txt = '正在拉取内网 Session 并检查统一日志目录…'; $colorKey = 'Brush.TextMuted'
    } elseif ($s.lastSync) {
        $t = ([datetimeoffset]::Parse([string]$s.lastSync)).LocalDateTime.ToString('HH:mm')
        $sourceCount = @($s.settings.sessionSources).Count
        if ($s.lastSyncOk) { $txt = "上次检查 $t，扫描正常；更新 $($s.lastUpdated) 项" + $(if ($sourceCount -gt 0) { "；内网来源 $sourceCount 个" } else { '' }) }
        else { $txt = "上次检查 $t：拉取或目录访问异常，已保留上次 ETA"; $colorKey = 'Brush.Orange' }
    } else {
        $txt = '尚未检查统一日志目录（可在「设置」中选择目录）'
    }
    $script:Ui.StatusText.Text = $txt
    Set-DynamicForeground $script:Ui.StatusText $colorKey
    $script:UiDirty.Status = $false
}

function Update-NavBadge($Views = $null) {
    $v = $(if ($null -ne $Views) { $Views } else { Get-WbTaskViews $script:State ([datetimeoffset]::Now) })
    $count = @($v.Active).Count
    if ($count -gt 0) {
        $script:Ui.NavTodoBadge.Visibility = 'Visible'
        $script:Ui.NavTodoBadgeText.Text = [string]$count
        Set-DynamicBackground $script:Ui.NavTodoBadge $(if ($v.Counts.Overdue -gt 0) { 'Brush.Red' } else { 'Brush.Accent' })
    } else { $script:Ui.NavTodoBadge.Visibility = 'Collapsed' }
    $script:UiDirty.NavBadge = $false
}

# ------------------------------ 视图行映射与分区收起辅助 ------------------------------
function Get-ComboSelectedTag($Combo, [string]$Default = '') {
    if ($Combo -and $Combo.SelectedItem -and $Combo.SelectedItem.PSObject.Properties['Tag'] -and $null -ne $Combo.SelectedItem.Tag) {
        return [string]$Combo.SelectedItem.Tag
    }
    return $Default
}
function Get-TaskStatusVisual($Task, [datetimeoffset]$Now) {
    if ($Task.kind -eq 'NandEta' -and -not $Task.done -and -not $Task.archived -and (Get-DueSortKey $Task) -le $Now) {
        return @{ Code = 'Overdue'; Text = '逾期' }
    }
    $s = [string]$Task.status
    if (-not $s) { $s = $(if ($Task.done) { 'Done' } else { 'NotStarted' }) }
    switch ($s) {
        'InProgress' { return @{ Code = 'InProgress'; Text = '进行中' } }
        'Done' { return @{ Code = 'Done'; Text = '已完成' } }
        default { return @{ Code = 'NotStarted'; Text = '未开始' } }
    }
}
function Get-TaskStarVisual($Task) {
    $p = 0
    try { $p = [int]$Task.priority } catch { $p = 0 }
    if ($p -lt 0) { $p = 0 } elseif ($p -gt 5) { $p = 5 }
    $stars = Format-WbStars $p
    $tip = $(if ($p -gt 0) { "重要及紧急性：$p / 5 星" } else { '未评分' })
    return @{ Stars = $stars; HasPriority = ($p -gt 0); ToolTip = $tip }
}
function Get-TaskTagText($Task) {
    if (-not $Task.tags) { return '' }
    $tags = ConvertTo-WbTagList $Task.tags
    if ($tags.Count -eq 0) { return '' }
    return ($tags -join ' · ')
}
function Test-WbTaskHasTag($Task, [string]$Tag) {
    if ($null -eq $Task -or [string]::IsNullOrWhiteSpace($Tag)) { return $false }
    foreach ($x in (ConvertTo-WbTagList $Task.tags)) {
        if ([string]::Equals([string]$x, $Tag, [System.StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    return $false
}
function Get-TaskNotesVisual($Task) {
    $notes = [string]$Task.notes
    $has = ($notes -and $notes.Trim().Length -gt 0)
    return @{ HasNotes = [bool]$has; Glyph = $(if ($has) { '✎' } else { '' }); ToolTip = $notes }
}
function Get-TaskDueVisual($Task, [datetimeoffset]$Now, [bool]$ShowArchive) {
    $due = Get-WbTaskDueOrNull $Task
    $dueStr = $(if ($null -eq $due) { '待数据补齐' } else { $due.LocalDateTime.ToString('MM-dd HH:mm') })
    if ($ShowArchive) {
        return @{ DueState = $(if ($null -eq $due) { '已归档' } else { '已归档 · ' + $dueStr }); DueBucket = 'Archived' }
    }
    $b = Get-WbBucket $Task $Now $due
    switch ($b) {
        'Done' { return @{ DueState = $(if ($null -eq $due) { '已完成' } else { '已完成 · ' + $dueStr }); DueBucket = 'Done' } }
        'Overdue' { return @{ DueState = ('逾期 · ' + $dueStr); DueBucket = 'Overdue' } }
        'Today' { return @{ DueState = ('今日 ' + $due.LocalDateTime.ToString('HH:mm')); DueBucket = 'Today' } }
        'Provisional' { return @{ DueState = '待数据补齐'; DueBucket = 'Provisional' } }
        default { return @{ DueState = $dueStr; DueBucket = 'Normal' } }
    }
}
function Update-OverviewSectionCollapse([int]$PersonalCount, [int]$TestCount) {
    $u = $script:Ui
    if (-not $u.OvPersonalRow -or -not $u.OvSplitterRow -or -not $u.OvTestRow) { return }
    if ($TestCount -eq 0 -and $PersonalCount -gt 0) {
        $u.OvTestRow.Height = [System.Windows.GridLength]::Auto
        $u.OvTestRow.MinHeight = 28
        $u.OvTestCard.Visibility = 'Collapsed'
        $u.OvSplitterRow.Height = [System.Windows.GridLength]::new(0)
        $u.OvPersonalRow.Height = [System.Windows.GridLength]::new(1, [System.Windows.GridUnitType]::Star)
        $u.OvPersonalRow.MinHeight = 100
        $u.OvPersonalCard.Visibility = 'Visible'
    } elseif ($PersonalCount -eq 0 -and $TestCount -gt 0) {
        $u.OvTestRow.Height = [System.Windows.GridLength]::new(1, [System.Windows.GridUnitType]::Star)
        $u.OvTestRow.MinHeight = 100
        $u.OvTestCard.Visibility = 'Visible'
        $u.OvSplitterRow.Height = [System.Windows.GridLength]::new(0)
        $u.OvPersonalRow.Height = [System.Windows.GridLength]::Auto
        $u.OvPersonalRow.MinHeight = 26
        $u.OvPersonalCard.Visibility = 'Collapsed'
    } else {
        $u.OvTestRow.Height = [System.Windows.GridLength]::new(50, [System.Windows.GridUnitType]::Star)
        $u.OvPersonalRow.Height = [System.Windows.GridLength]::new(50, [System.Windows.GridUnitType]::Star)
        $u.OvTestRow.MinHeight = 100; $u.OvPersonalRow.MinHeight = 100
        $u.OvSplitterRow.Height = [System.Windows.GridLength]::new(6)
        $u.OvTestCard.Visibility = 'Visible'; $u.OvPersonalCard.Visibility = 'Visible'
    }
    $u.OvTestTitle.Text = "测试项目 ($TestCount)"
    $u.OvPersonalTitle.Text = "个人待办 ($PersonalCount)"
}

# ------------------------------ 总览 ------------------------------
function Toggle-Task($Task, [bool]$Done) {
    if ($null -eq $Task) { return }
    Set-WbTaskStatus $Task $(if ($Done) { 'Done' } else { 'NotStarted' })
    Save-State
}
function Set-TaskArchived($Task, [bool]$Archived) {
    if ($null -eq $Task) { return }
    $Task.archived = $Archived
    $Task.archivedAt = $(if ($Archived) { [datetimeoffset]::Now.ToString('o') } else { $null })
    Save-State
}
function Set-TasksStatus($Tasks, [string]$Status) {
    foreach ($t in @($Tasks)) { if ($null -ne $t) { Set-WbTaskStatus $t $Status } }
    Save-State
}
function Set-TasksArchived($Tasks, [bool]$Archived) {
    $nowIso = $(if ($Archived) { [datetimeoffset]::Now.ToString('o') } else { $null })
    foreach ($t in @($Tasks)) {
        if ($null -eq $t) { continue }
        $t.archived = $Archived
        $t.archivedAt = $nowIso
    }
    Save-State
}
function Confirm-TasksDelete([string]$Prompt) {
    return ([System.Windows.MessageBox]::Show($script:Window, $Prompt, '个人工作台', 'YesNo', 'Question') -eq 'Yes')
}
function Remove-TasksWithConfirm($Tasks) {
    $list = @($Tasks | Where-Object { $null -ne $_ })
    if ($list.Count -eq 0) { return $false }
    $titles = @($list | Select-Object -First 3 | ForEach-Object {
        $title = [string]$_.title
        if ($title.Length -gt 48) { $title = $title.Substring(0, 48) + '…' }
        '  · ' + $title
    })
    $prompt = "删除选中的 $($list.Count) 项待办？`r`n$($titles -join "`r`n")"
    if ($list.Count -gt $titles.Count) { $prompt += "`r`n  · 其余 $($list.Count - $titles.Count) 项" }
    if (-not (Confirm-TasksDelete $prompt)) { return $false }
    $ids = New-Object 'System.Collections.Generic.HashSet[string]'
    foreach ($t in $list) { if ($t.id) { [void]$ids.Add([string]$t.id) } }
    $beforeTasks = $script:State.tasks
    $beforeShown = $script:State.shown.Clone()
    $dirtyBefore = [bool]$script:StateNeedsSave
    $deleted = New-Object System.Collections.Generic.List[object]
    for ($i = 0; $i -lt $beforeTasks.Count; $i++) {
        if ($ids.Contains([string]$beforeTasks[$i].id)) { [void]$deleted.Add(@{ Task = $beforeTasks[$i]; Index = $i }) }
    }
    $shown = New-Object System.Collections.Generic.List[object]
    foreach ($key in @($script:State.shown.Keys)) {
        $text = [string]$key; $boundary = $text.IndexOf('|')
        if ($boundary -gt 0 -and $ids.Contains($text.Substring(0, $boundary))) { [void]$shown.Add(@{ Key = $key; Value = $script:State.shown[$key] }) }
    }
    $script:State.tasks = @($script:State.tasks | Where-Object { -not $ids.Contains([string]$_.id) })
    Remove-WbShownForDeletedTasks $script:State @($ids)
    if (-not (Save-State -PassThru)) {
        $saveError = [string]$script:Ui.StatusText.Text
        $script:State.tasks = $beforeTasks
        $script:State.shown = $beforeShown
        $script:StateNeedsSave = $dirtyBefore
        Request-TaskUiRefresh
        if ($saveError -like '状态保存失败：*') { $script:Ui.StatusText.Text = $saveError }
        return $false
    }
    $title = $(if ($list.Count -eq 1) { '已删除 1 项待办' } else { "已删除 $($list.Count) 项待办" })
    Show-UndoToast @{ Kind = 'Delete'; Deleted = $deleted.ToArray(); Shown = $shown.ToArray(); CanQuickArchive = $false; Message = $title }
    Request-TaskUiRefresh
    return $true
}
function Get-TaskCompletedLocalDate($Task) {
    if ($null -eq $Task -or -not $Task.completedAt) { return $null }
    try {
        $dto = [datetimeoffset]::Parse([string]$Task.completedAt, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind)
        return $dto.LocalDateTime.Date
    } catch { return $null }
}
function Test-TaskCompletedToday($Task, [datetime]$TodayDate) {
    if ($null -eq $Task -or -not $Task.done) { return $false }
    if ($script:SessionCompletedIds -and $script:SessionCompletedIds.Contains([string]$Task.id)) { return $true }
    $cd = Get-TaskCompletedLocalDate $Task
    return ($null -ne $cd -and $cd -eq $TodayDate)
}
function Get-TaskRowStyle($Task) {
    $isDone = ($null -ne $Task -and [bool]$Task.done)
    return @{ IsDone = $isDone }
}
function New-TaskRowValues($Task, [datetimeoffset]$Now) {
    $rowStyle = Get-TaskRowStyle $Task
    $status = Get-TaskStatusVisual $Task $Now
    $star = Get-TaskStarVisual $Task
    return @{
        Done = $rowStyle.IsDone
        IsDone = $rowStyle.IsDone
        Kind = $(if ($Task.kind -eq 'Bake') { 'Bake' } elseif ($Task.kind -eq 'NandEta') { 'NAND' } else { '个人' })
        Title = [string]$Task.title
        WorkStatusCode = $status.Code
        WorkStatusText = $status.Text
        HasPriority = $star.HasPriority
        Stars = $star.Stars
        StarToolTip = $star.ToolTip
        TagText = Get-TaskTagText $Task
        DueBucket = 'Normal'
        HasSyncWarning = $false
        Task = $Task
    }
}
function New-TaskUndoSnapshot($Task) {
    $prevStatus = [string]$Task.status
    if (-not $prevStatus) { $prevStatus = $(if ($Task.done) { 'Done' } else { 'NotStarted' }) }
    return @{
        Task            = $Task
        PrevStatus      = $prevStatus
        PrevDone        = [bool]$Task.done
        PrevCompletedAt = $Task.completedAt
        PrevArchived    = [bool]$Task.archived
        PrevArchivedAt  = $Task.archivedAt
    }
}
function Sync-UndoToastUi {
    $st = $script:UndoState
    $vis = $(if ($null -ne $st) { 'Visible' } else { 'Collapsed' })
    $msg = $(if ($null -ne $st) { [string]$st.Message } else { '' })
    $qaVis = $(if ($null -ne $st -and [bool]$st.CanQuickArchive) { 'Visible' } else { 'Collapsed' })
    foreach ($pair in @(
            @{ Bar = $script:Ui.OvUndoBar; Text = $script:Ui.OvUndoText; Quick = $script:Ui.OvQuickArchiveBtn },
            @{ Bar = $script:Ui.TodoUndoBar; Text = $script:Ui.TodoUndoText; Quick = $script:Ui.TodoQuickArchiveBtn }
        )) {
        if ($pair.Bar) { $pair.Bar.Visibility = $vis }
        if ($pair.Text) { $pair.Text.Text = $msg }
        if ($pair.Quick) { $pair.Quick.Visibility = $qaVis }
    }
}
function Hide-UndoToast {
    if ($script:UndoTimer) { try { $script:UndoTimer.Stop() } catch { } }
    $script:UndoState = $null
    Sync-UndoToastUi
}
function Show-UndoToast([hashtable]$State) {
    $script:UndoState = $State
    Sync-UndoToastUi
    if ($null -eq $script:UndoTimer) {
        $script:UndoTimer = New-Object System.Windows.Threading.DispatcherTimer
        $script:UndoTimer.Interval = [TimeSpan]::FromSeconds(5)
        $script:UndoTimer.Add_Tick({ Hide-UndoToast })
    }
    $script:UndoTimer.Stop()
    $script:UndoTimer.Interval = [TimeSpan]::FromSeconds(5)
    $script:UndoTimer.Start()
}
function Invoke-UndoAction {
    $st = $script:UndoState
    if ($null -eq $st) { return }
    if ($st.Kind -eq 'Delete') {
        $beforeTasks = $script:State.tasks
        $beforeShown = $script:State.shown.Clone()
        $dirtyBefore = [bool]$script:StateNeedsSave
        $ids = New-Object 'System.Collections.Generic.HashSet[string]'
        foreach ($t in @($script:State.tasks)) { [void]$ids.Add([string]$t.id) }
        $tasks = New-Object 'System.Collections.Generic.List[object]'
        foreach ($t in @($script:State.tasks)) { [void]$tasks.Add($t) }
        foreach ($snap in @($st.Deleted | Sort-Object Index)) {
            if ($ids.Contains([string]$snap.Task.id)) { continue }
            $index = [Math]::Min([int]$snap.Index, $tasks.Count)
            $tasks.Insert($index, $snap.Task)
            [void]$ids.Add([string]$snap.Task.id)
        }
        $script:State.tasks = $tasks.ToArray()
        foreach ($entry in @($st.Shown)) {
            if (-not $script:State.shown.ContainsKey($entry.Key)) { $script:State.shown[$entry.Key] = $entry.Value }
        }
        if (-not (Save-State -PassThru)) {
            $script:State.tasks = $beforeTasks
            $script:State.shown = $beforeShown
            $script:StateNeedsSave = $dirtyBefore
            Show-UndoToast $st
            return
        }
        Hide-UndoToast
        Request-TaskUiRefresh
        return
    }
    $dirtyBefore = [bool]$script:StateNeedsSave
    $snapshots = @(
        foreach ($snap in @($st.Tasks)) {
            $t = $snap.Task
            if ($null -eq $t) { continue }
            @{ Task = $t; Status = $t.status; Done = $t.done; CompletedAt = $t.completedAt; Archived = $t.archived; ArchivedAt = $t.archivedAt; WasSessionCompleted = ($script:SessionCompletedIds -and $script:SessionCompletedIds.Contains([string]$t.id)) }
        }
    )
    foreach ($snap in @($st.Tasks)) {
        $t = $snap.Task
        if ($null -eq $t) { continue }
        $t.status = $snap.PrevStatus
        $t.done = [bool]$snap.PrevDone
        $t.completedAt = $snap.PrevCompletedAt
        $t.archived = [bool]$snap.PrevArchived
        $t.archivedAt = $snap.PrevArchivedAt
        if (-not $t.done -and $script:SessionCompletedIds) { [void]$script:SessionCompletedIds.Remove([string]$t.id) }
    }
    if (-not (Save-State -PassThru)) {
        foreach ($snapshot in $snapshots) {
            $t = $snapshot.Task
            $t.status = $snapshot.Status
            $t.done = $snapshot.Done
            $t.completedAt = $snapshot.CompletedAt
            $t.archived = $snapshot.Archived
            $t.archivedAt = $snapshot.ArchivedAt
            if ($snapshot.WasSessionCompleted) { [void]$script:SessionCompletedIds.Add([string]$t.id) }
            elseif ($script:SessionCompletedIds) { [void]$script:SessionCompletedIds.Remove([string]$t.id) }
        }
        $script:StateNeedsSave = $dirtyBefore
        Show-UndoToast $st
        return
    }
    Hide-UndoToast
    Request-TaskUiRefresh
}
function Invoke-QuickArchiveAction {
    $st = $script:UndoState
    if ($null -eq $st) { return }
    $targets = @($st.Tasks | ForEach-Object { $_.Task } | Where-Object { $null -ne $_ })
    if ($targets.Count -eq 0) { Hide-UndoToast; return }
    Set-TasksArchived $targets $true
    $title = $(if ($targets.Count -eq 1) { "已将「$($targets[0].title)」完成并归档" } else { "已将 $($targets.Count) 项待办完成并归档" })
    Show-UndoToast @{ Tasks = $st.Tasks; CanQuickArchive = $false; Message = $title }
    Request-TaskUiRefresh
}
function Invoke-ArchiveTasksWithUndo($Tasks) {
    $targets = @($Tasks | Where-Object { $null -ne $_ -and $_.done -and -not $_.archived })
    if ($targets.Count -eq 0) { return }
    $snaps = @($targets | ForEach-Object { New-TaskUndoSnapshot $_ })
    Set-TasksArchived $targets $true
    $msg = $(if ($targets.Count -eq 1) { "已归档「$($targets[0].title)」" } else { "已归档 $($targets.Count) 项待办" })
    Show-UndoToast @{ Tasks = $snaps; CanQuickArchive = $false; Message = $msg }
    Request-TaskUiRefresh
}
function Invoke-TaskCheckToggle($Task) {
    if ($null -eq $Task) { return }
    $snap = New-TaskUndoSnapshot $Task
    $done = (-not [bool]$Task.done)
    Toggle-Task $Task $done
    if ($done) {
        [void]$script:SessionCompletedIds.Add([string]$Task.id)
        $autoArch = ($script:State.settings -and [bool]$script:State.settings.autoArchiveOnDone)
        if ($autoArch) {
            Set-TaskArchived $Task $true
            Show-UndoToast @{ Tasks = @($snap); CanQuickArchive = $false; Message = "已将「$($Task.title)」完成并归档" }
        } else {
            Show-UndoToast @{ Tasks = @($snap); CanQuickArchive = $true; Message = "已将「$($Task.title)」标记为已完成" }
        }
    } else {
        [void]$script:SessionCompletedIds.Remove([string]$Task.id)
        if ($script:UndoState -and @($script:UndoState.Tasks | Where-Object { $_.Task -and $_.Task.id -eq $Task.id }).Count -gt 0) {
            Hide-UndoToast
        }
    }
    Request-TaskUiRefresh
}
function Get-WbVisualChildOfType($Parent, [type]$TargetType) {
    if ($null -eq $Parent -or $null -eq $TargetType) { return $null }
    if ($Parent -isnot [System.Windows.Media.Visual] -and $Parent -isnot [System.Windows.Media.Media3D.Visual3D]) { return $null }
    $queue = New-Object System.Collections.Generic.Queue[object]
    $queue.Enqueue($Parent)
    while ($queue.Count -gt 0) {
        $cur = $queue.Dequeue()
        if ($cur -isnot [System.Windows.Media.Visual] -and $cur -isnot [System.Windows.Media.Media3D.Visual3D]) { continue }
        $count = [System.Windows.Media.VisualTreeHelper]::GetChildrenCount($cur)
        for ($i = 0; $i -lt $count; $i++) {
            $child = [System.Windows.Media.VisualTreeHelper]::GetChild($cur, $i)
            if ($TargetType.IsInstanceOfType($child)) { return $child }
            $queue.Enqueue($child)
        }
    }
    return $null
}
function Clear-WbDataGridViewSort($Grid) {
    if ($null -eq $Grid -or $Grid -isnot [System.Windows.Controls.DataGrid]) { return $false }
    $cleared = $false
    if ($null -ne $Grid.Items -and $null -ne $Grid.Items.SortDescriptions -and $Grid.Items.SortDescriptions.Count -gt 0) {
        $Grid.Items.SortDescriptions.Clear()
        $cleared = $true
    }
    if ($null -ne $Grid.ItemsSource) {
        $view = [System.Windows.Data.CollectionViewSource]::GetDefaultView($Grid.ItemsSource)
        if ($null -ne $view -and $view.CanSort -and $null -ne $view.SortDescriptions -and $view.SortDescriptions.Count -gt 0) {
            $view.SortDescriptions.Clear()
            $cleared = $true
        }
    }
    if ($null -ne $Grid.Columns) {
        foreach ($column in $Grid.Columns) {
            if ($null -ne $column.SortDirection) {
                $column.SortDirection = $null
                $cleared = $true
            }
        }
    }
    return $cleared
}
function Get-WbDataGridTopVisibleAnchor($Grid) {
    $anchor = @{ Id = ''; Index = -1 }
    if ($null -eq $Grid -or $Grid -isnot [System.Windows.Controls.DataGrid] -or $null -eq $Grid.Items -or $Grid.Items.Count -eq 0) {
        return $anchor
    }
    $sv = Get-WbVisualChildOfType $Grid ([System.Windows.Controls.ScrollViewer])
    $viewport = Get-WbVisualChildOfType $Grid ([System.Windows.Controls.ScrollContentPresenter])
    if ($null -eq $viewport) { $viewport = $sv }
    if ($null -ne $viewport -and $viewport.ActualHeight -gt 0) {
        $bestFullRow = $null
        $bestFullTop = [double]::PositiveInfinity
        $bestPartRow = $null
        $bestPartTop = [double]::PositiveInfinity
        $queue = New-Object System.Collections.Generic.Queue[object]
        $queue.Enqueue($viewport)
        while ($queue.Count -gt 0) {
            $cur = $queue.Dequeue()
            if ($cur -isnot [System.Windows.Media.Visual] -and $cur -isnot [System.Windows.Media.Media3D.Visual3D]) { continue }
            if ($cur -is [System.Windows.Controls.DataGridRow] -and $cur.ActualHeight -gt 0 -and $cur.Item -is [Workbench.Runtime.TaskRowItem]) {
                try {
                    $top = $cur.TransformToAncestor($viewport).Transform([System.Windows.Point]::new(0, 0)).Y
                    $bottom = $top + $cur.ActualHeight
                    if ($bottom -gt 0.5 -and $top -lt $viewport.ActualHeight) {
                        if ($top -ge -1.0 -and $top -lt $bestFullTop) {
                            $bestFullTop = $top
                            $bestFullRow = $cur
                        }
                        if ($top -lt $bestPartTop) {
                            $bestPartTop = $top
                            $bestPartRow = $cur
                        }
                    }
                } catch { }
                continue
            }
            $cnt = [System.Windows.Media.VisualTreeHelper]::GetChildrenCount($cur)
            for ($ci = 0; $ci -lt $cnt; $ci++) {
                $queue.Enqueue([System.Windows.Media.VisualTreeHelper]::GetChild($cur, $ci))
            }
        }
        $picked = $(if ($null -ne $bestFullRow) { $bestFullRow } else { $bestPartRow })
        if ($null -ne $picked) {
            $pickedItem = $picked.Item
            $viewIdx = $Grid.Items.IndexOf($pickedItem)
            if ($viewIdx -ge 0) {
                $anchor.Index = $viewIdx
                if (-not [string]::IsNullOrWhiteSpace($pickedItem.Id)) { $anchor.Id = [string]$pickedItem.Id }
                return $anchor
            }
        }
    }
    if ($null -ne $sv -and $sv.CanContentScroll -and [System.Windows.Controls.VirtualizingPanel]::GetScrollUnit($Grid) -eq [System.Windows.Controls.ScrollUnit]::Item) {
        $idx = [int][Math]::Floor([double]$sv.VerticalOffset)
        if ($idx -lt 0) { $idx = 0 }
        if ($idx -ge $Grid.Items.Count) { $idx = $Grid.Items.Count - 1 }
        $anchor.Index = $idx
        $viewItem = $Grid.Items[$idx]
        if ($viewItem -is [Workbench.Runtime.TaskRowItem] -and -not [string]::IsNullOrWhiteSpace($viewItem.Id)) {
            $anchor.Id = [string]$viewItem.Id
        }
    }
    return $anchor
}
function Sync-TaskGridRows([string]$GridKey, $Grid, [System.Collections.Generic.List[Workbench.Runtime.TaskRowItem]]$DesiredRows, [switch]$ClearViewSort) {
    Ensure-WbRuntimeLibraryLoaded
    if ($null -eq $script:TaskGridCollections) { $script:TaskGridCollections = @{} }
    if (-not $script:TaskGridCollections.ContainsKey($GridKey) -or $null -eq $script:TaskGridCollections[$GridKey]) {
        $script:TaskGridCollections[$GridKey] = New-Object 'Workbench.Runtime.BatchObservableCollection[Workbench.Runtime.TaskRowItem]'
    }
    $col = $script:TaskGridCollections[$GridKey]
    if (-not [object]::ReferenceEquals($Grid.ItemsSource, $col)) {
        $Grid.ItemsSource = $col
        if ($Grid -isnot [System.Windows.Controls.ItemsControl]) {
            $Grid.Items = $col
        }
    }
    $isDataGrid = ($Grid -is [System.Windows.Controls.DataGrid])
    $prevSelectedIds = New-Object 'System.Collections.Generic.List[string]'
    $prevCurrentId = ''
    $prevAnchorId = ''
    $prevAnchorIndex = -1
    if ($isDataGrid) {
        if ($Grid.SelectedItems) {
            foreach ($sr in @($Grid.SelectedItems)) {
                if ($sr -is [Workbench.Runtime.TaskRowItem] -and -not [string]::IsNullOrWhiteSpace($sr.Id)) {
                    $prevSelectedIds.Add([string]$sr.Id)
                }
            }
        }
        if ($Grid.CurrentItem -is [Workbench.Runtime.TaskRowItem] -and -not [string]::IsNullOrWhiteSpace($Grid.CurrentItem.Id)) {
            $prevCurrentId = [string]$Grid.CurrentItem.Id
        } elseif ($Grid.SelectedItem -is [Workbench.Runtime.TaskRowItem] -and -not [string]::IsNullOrWhiteSpace($Grid.SelectedItem.Id)) {
            $prevCurrentId = [string]$Grid.SelectedItem.Id
        }
        $anchorInfo = Get-WbDataGridTopVisibleAnchor $Grid
        $prevAnchorId = [string]$anchorInfo.Id
        $prevAnchorIndex = [int]$anchorInfo.Index
    }
    $prevUpdating = [bool]$script:UpdatingGrid
    $script:UpdatingGrid = $true
    try {
        $viewSortCleared = $false
        if ($ClearViewSort -and $isDataGrid) {
            $viewSortCleared = Clear-WbDataGridViewSort $Grid
        }
        $syncRes = [Workbench.Runtime.TaskRowSync]::Sync($col, $DesiredRows)
        if (($syncRes.Mode -eq [Workbench.Runtime.TaskRowSyncMode]::BatchReset -or $viewSortCleared) -and $isDataGrid) {
            $viewRows = New-Object 'System.Collections.Generic.List[Workbench.Runtime.TaskRowItem]'
            foreach ($vi in $Grid.Items) {
                if ($vi -is [Workbench.Runtime.TaskRowItem]) { $viewRows.Add($vi) }
            }
            $restored = [Workbench.Runtime.TaskRowSync]::ResolveSelectionAfterSync($viewRows, $prevSelectedIds, $prevCurrentId, $prevAnchorId, $prevAnchorIndex)
            if ($Grid.SelectionMode -eq [System.Windows.Controls.DataGridSelectionMode]::Single) {
                $Grid.SelectedItem = $(if ($restored.SelectedRows.Count -gt 0) { $restored.SelectedRows[0] } else { $null })
            } else {
                $Grid.SelectedItems.Clear()
                foreach ($r in $restored.SelectedRows) { [void]$Grid.SelectedItems.Add($r) }
            }
            if ($null -ne $restored.CurrentRow) { $Grid.CurrentItem = $restored.CurrentRow }
            if ($null -ne $restored.AnchorRow) { $Grid.ScrollIntoView($restored.AnchorRow) }
        }
    } finally {
        $script:UpdatingGrid = $prevUpdating
    }
}
function New-OverviewRow($Task, [datetimeoffset]$Now) {
    Ensure-WbRuntimeLibraryLoaded
    $values = New-TaskRowValues $Task $Now
    $due = Get-TaskDueVisual $Task $Now $false
    $syncText = '手动'
    $syncWarn = $false
    if ($Task.kind -eq 'NandEta' -and $Task.binding) {
        $b = $Task.binding
        $pending = ''
        if ($b.pendingSession) { $pending = '发现新 session，待确认' }
        elseif ($b.pending -eq 'planChanged') { $pending = 'JSON 已变更，待确认' }
        elseif ($b.pending -eq 'needsConfirm') { $pending = '新 session 未通过校验，待确认' }
        elseif ($b.pending -eq 'likelyDone') { $pending = '疑似已完成，待确认' }
        elseif ($b.pending -eq 'incomplete') { $pending = $(if ([string]$b.etaKind -eq 'provisional') { '待数据补齐' } else { '新进度暂不能完整估算' }) }
        elseif ($b.pending -eq 'missing') { $pending = '日志文件不存在' }
        elseif ($b.pending) { $pending = '待确认' }
        elseif ([string]$b.etaKind -eq 'provisional') { $pending = '待数据补齐' }
        $baseSync = $(if ($Task.autoSync) { '自动同步' } else { '手动' })
        $syncText = (($baseSync, $pending | Where-Object { $_ }) -join ' · ')
        $syncWarn = [bool]$pending
    } elseif ($Task.kind -eq 'Bake') {
        $syncText = $(if ($Task.source) { [string]$Task.source } else { '烘烤取样' })
    }
    $row = [Workbench.Runtime.TaskRowItem]::new()
    $row.Id = [string]$Task.id
    $row.Done = [bool]$values.Done
    $row.IsDone = [bool]$values.IsDone
    $row.Kind = [string]$values.Kind
    $row.Title = [string]$values.Title
    $row.WorkStatusCode = [string]$values.WorkStatusCode
    $row.WorkStatusText = [string]$values.WorkStatusText
    $row.HasPriority = [bool]$values.HasPriority
    $row.Stars = [string]$values.Stars
    $row.StarToolTip = [string]$values.StarToolTip
    $row.TagText = [string]$values.TagText
    $row.Sync = [string]$syncText
    $row.SyncToolTip = [string]$syncText
    $row.HasSyncWarning = [bool]$syncWarn
    $row.Due = [string]$due.DueState
    $row.DueState = [string]$due.DueState
    $row.DueBucket = [string]$due.DueBucket
    $row.Task = $Task
    return $row
}
function New-TodoRow($Task, [datetimeoffset]$Now, [bool]$ShowArchive) {
    Ensure-WbRuntimeLibraryLoaded
    $values = New-TaskRowValues $Task $Now
    $due = Get-TaskDueVisual $Task $Now $ShowArchive
    $notes = Get-TaskNotesVisual $Task
    $syncText = ''
    if ($Task.kind -eq 'NandEta') { $syncText = $(if ($Task.autoSync) { '自动同步' } else { '手动' }) }
    $row = [Workbench.Runtime.TaskRowItem]::new()
    $row.Id = [string]$Task.id
    $row.Done = [bool]$values.Done
    $row.IsDone = [bool]$values.IsDone
    $row.Kind = [string]$values.Kind
    $row.Title = [string]$values.Title
    $row.WorkStatusCode = [string]$values.WorkStatusCode
    $row.WorkStatusText = [string]$values.WorkStatusText
    $row.HasPriority = [bool]$values.HasPriority
    $row.Stars = [string]$values.Stars
    $row.StarToolTip = [string]$values.StarToolTip
    $row.TagText = [string]$values.TagText
    $row.SourceSync = $(if ($Task.kind -eq 'NandEta') { if ($Task.binding -and $Task.binding.die) { 'Die ' + $Task.binding.die + ' · ' + $syncText } else { $syncText } } elseif ($Task.kind -eq 'Bake') { '烘烤提醒' } else { '手动' })
    $row.Due = [string](Get-DueTextOrPending $Task)
    $row.DueState = [string]$due.DueState
    $row.DueBucket = [string]$due.DueBucket
    $row.NotesGlyph = [string]$notes.Glyph
    $row.NotesToolTip = [string]$notes.ToolTip
    $row.HasNotes = [bool]$notes.HasNotes
    if ((Get-TodoCategory $Task) -eq 'Test') {
        $row.Source = [string]$Task.source
        $row.Sync = [string]$syncText
    }
    $row.Task = $Task
    return $row
}
function Update-Overview([switch]$ClearViewSort) {
    if ($script:ContentRendered -and -not (Test-WbUiVisible)) { $script:UiDirty.Overview = $true; return }
    $now = [datetimeoffset]::Now
    $script:NandOverdueIds = Get-WbNandOverdueIdSignature $now
    $v = Get-WbTaskViews $script:State $now -OverviewOnly
    $script:Ui.OverviewTitle.Text = "$(Get-WeekdayCn $now.LocalDateTime)  $($now.LocalDateTime.ToString('M 月 d 日'))"
    $script:Ui.KpiToday.Text = [string]$v.Counts.Today
    $script:Ui.KpiWeek.Text = [string]$v.Counts.Week
    $script:Ui.KpiOverdue.Text = [string]$v.Counts.Overdue
    Set-DynamicForeground $script:Ui.KpiOverdue $(if ($v.Counts.Overdue -gt 0) { 'Brush.Red' } else { 'Brush.Text' })
    Set-DynamicBackground $script:Ui.KpiOverdueBar $(if ($v.Counts.Overdue -gt 0) { 'Brush.Red' } else { 'Brush.TextMuted' })

    $sortMode = Get-ComboSelectedTag $script:Ui.OverviewSort 'DueAsc'
    $activeSorted = Sort-WbTasks $v.Active $sortMode
    $todayDate = $now.LocalDateTime.Date
    $doneToday = @($script:State.tasks | Where-Object { $null -ne $_ -and -not $_.archived -and $_.done -and (Test-TaskCompletedToday $_ $todayDate) } |
            Sort-Object @{ Expression = { [string]$_.completedAt }; Descending = $true }, @{ Expression = { Get-DueSortKey $_ } })
    Ensure-WbRuntimeLibraryLoaded
    $personalRows = [Collections.Generic.List[Workbench.Runtime.TaskRowItem]]::new()
    $testRows = [Collections.Generic.List[Workbench.Runtime.TaskRowItem]]::new()
    foreach ($t in @($activeSorted)) {
        if ($null -eq $t) { continue }
        $row = New-OverviewRow $t $now
        if ((Get-TodoCategory $t) -eq 'Test') { $testRows.Add($row) } else { $personalRows.Add($row) }
    }
    foreach ($t in $doneToday) {
        if ($null -eq $t) { continue }
        $row = New-OverviewRow $t $now
        if ((Get-TodoCategory $t) -eq 'Test') { $testRows.Add($row) } else { $personalRows.Add($row) }
    }
    Sync-TaskGridRows 'OverviewGrid' $script:Ui.OverviewGrid $personalRows -ClearViewSort:$ClearViewSort
    Sync-TaskGridRows 'OverviewTestGrid' $script:Ui.OverviewTestGrid $testRows -ClearViewSort:$ClearViewSort
    $script:Ui.OverviewEmpty.Visibility = $(if ($personalRows.Count -gt 0) { 'Collapsed' } else { 'Visible' })
    $script:Ui.OverviewTestEmpty.Visibility = $(if ($testRows.Count -gt 0) { 'Collapsed' } else { 'Visible' })
    Update-OverviewSectionCollapse $personalRows.Count $testRows.Count
    Update-NavBadge $v
    Update-StatusBar
    $script:UiDirty.Overview = $false
    Update-WbPageTimeBounds -Page 'Overview' -Now $now
    if ($null -eq $script:PageTimeBounds.Todo) { $script:PageTimeBounds.Todo = $script:PageTimeBounds.Overview.Clone() }
}

# ------------------------------ 待办 ------------------------------
function Set-TodoFilter([string]$F) {
    Ensure-PageLoaded 'Todo'
    $script:Filter = $F
    $script:ShowArchive = $false
    Update-Todo
}
function Select-TodoRow($Task) {
    if ($null -eq $Task) { return }
    Ensure-PageLoaded 'Todo'
    $g = $script:Ui.TodoGrid
    foreach ($row in @($g.Items)) {
        if ($row.Task -and $row.Task.id -eq $Task.id) {
            $g.SelectedItem = $row
            $g.ScrollIntoView($row)
            return
        }
    }
}
function Update-TodoTagFilterOptions {
    $cb = $script:Ui.TodoTagFilter
    if (-not $cb) { return }
    $currentTag = Get-ComboSelectedTag $cb ''
    $rawTags = Get-WbAllTags $script:State $script:ShowArchive
    $allTags = New-Object System.Collections.Generic.List[string]
    foreach ($x in @($rawTags)) {
        if ($x -is [System.Array]) { foreach ($y in $x) { if ($y) { [void]$allTags.Add([string]$y) } } }
        elseif ($x) { [void]$allTags.Add([string]$x) }
    }
    $script:UpdatingFilters = $true
    try {
        $cb.Items.Clear()
        $allItem = New-Object System.Windows.Controls.ComboBoxItem
        $allItem.Tag = ''; $allItem.Content = '全部标签'
        [void]$cb.Items.Add($allItem)
        $selIndex = 0
        $idx = 1
        foreach ($tag in $allTags) {
            $item = New-Object System.Windows.Controls.ComboBoxItem
            $item.Tag = $tag; $item.Content = $tag
            [void]$cb.Items.Add($item)
            if ($currentTag -and $tag.Equals($currentTag, [System.StringComparison]::OrdinalIgnoreCase)) { $selIndex = $idx }
            $idx++
        }
        $cb.SelectedIndex = $selIndex
    } finally { $script:UpdatingFilters = $false }
}
function Get-TodoBucketTasks($State, [string]$Filter, [datetimeoffset]$Now, $Views) {
    if ($Filter -eq 'All') {
        return @($State.tasks | Where-Object { $null -ne $_ -and -not $_.archived } | Sort-Object { Get-DueSortKey $_ })
    }
    $todayDate = $Now.LocalDateTime.Date
    $w = Get-WbWeekRange $Now
    $base = switch ($Filter) {
        'Today' { @($Views.Today) }
        'Week' { @($Views.Week) }
        'Overdue' { @($Views.Overdue) }
        default { @() }
    }
    $list = New-Object System.Collections.Generic.List[object]
    $seen = New-Object 'System.Collections.Generic.HashSet[string]'
    foreach ($t in $base) {
        if ($null -ne $t -and $seen.Add([string]$t.id)) { [void]$list.Add($t) }
    }
    foreach ($t in @($State.tasks)) {
        if ($null -eq $t -or $t.archived -or -not $t.done) { continue }
        if ($seen.Contains([string]$t.id)) { continue }
        $due = $null
        try { $due = Get-WbTaskDue $t } catch { continue }
        $include = $false
        switch ($Filter) {
            'Today' { $include = ($due.LocalDateTime.Date -eq $todayDate) -or (Test-TaskCompletedToday $t $todayDate) }
            'Week' { $include = ($due -ge $w.Start -and $due -lt $w.End) }
            'Overdue' { $include = ($due -le $Now) }
        }
        if ($include -and $seen.Add([string]$t.id)) { [void]$list.Add($t) }
    }
    return ,($list.ToArray())
}
function Update-Todo([switch]$ClearViewSort, [switch]$PrepareOnly) {
    if ($script:ContentRendered -and -not (Test-WbUiVisible)) { $script:UiDirty.Todo = $true; return }
    if (-not $PrepareOnly -and -not $script:PagesLoaded['Todo']) { return }
    Update-TodoTagFilterOptions
    $now = [datetimeoffset]::Now
    if (-not $PrepareOnly) { $script:NandOverdueIds = Get-WbNandOverdueIdSignature $now }
    $v = Get-WbTaskViews $script:State $now
    $archived = @($script:State.tasks | Where-Object { $_.archived })
    if ($script:ShowArchive) {
        $list = @($archived | Sort-Object { $(if ($_.archivedAt) { $_.archivedAt } else { $_.completedAt }) } -Descending)
    } else {
        $list = Get-TodoBucketTasks $script:State $script:Filter $now $v
    }
    $statusFilter = Get-ComboSelectedTag $script:Ui.TodoStatusFilter 'All'
    if ($statusFilter -ne 'All') {
        $list = @($list | Where-Object {
                $s = [string]$_.status
                if (-not $s) { $s = $(if ($_.done) { 'Done' } else { 'NotStarted' }) }
                $s -eq $statusFilter
            })
    }
    $tagFilter = Get-ComboSelectedTag $script:Ui.TodoTagFilter ''
    if ($tagFilter) {
        $list = @($list | Where-Object { Test-WbTaskHasTag $_ $tagFilter })
    }
    $q = $script:Ui.TodoSearch.Text.Trim()
    if ($q) {
        $list = @($list | Where-Object {
                ([string]$_.title).IndexOf($q, [StringComparison]::CurrentCultureIgnoreCase) -ge 0 -or
                ([string]$_.notes).IndexOf($q, [StringComparison]::CurrentCultureIgnoreCase) -ge 0 -or
                ((Get-TaskTagText $_).IndexOf($q, [StringComparison]::CurrentCultureIgnoreCase) -ge 0)
            })
    }
    $sortMode = Get-ComboSelectedTag $script:Ui.TodoSort 'DueAsc'
    if (-not $script:ShowArchive -or $sortMode -ne 'DueAsc') {
        $list = Sort-WbTasks $list $sortMode
    }
    Ensure-WbRuntimeLibraryLoaded
    $rows = [System.Collections.Generic.List[Workbench.Runtime.TaskRowItem]]::new()
    if ($PrepareOnly) {
        # 当前仅保存待构建的快照。数据变化会重新置脏，提前点击会走同步刷新。
        $script:TodoDraft = @{ Tasks = @($list); Index = 0; Rows = $rows; Now = $now; Views = $v; Archived = $archived }
        $script:UiDirty.Todo = $false
        return
    }
    foreach ($t in @($list)) {
        if ($null -eq $t) { continue }
        $rows.Add((New-TodoRow $t $now $script:ShowArchive))
    }
    Complete-TodoRefresh $rows $now $v $archived -ClearViewSort:$ClearViewSort
}

function Complete-TodoRefresh($Rows, $Now, $V, $Archived, [switch]$ClearViewSort, [switch]$PrepareOnly) {
    Sync-TaskGridRows 'TodoGrid' $script:Ui.TodoGrid $rows -ClearViewSort:$ClearViewSort
    $script:Ui.TodoEmpty.Visibility = $(if ($rows.Count -gt 0) { 'Collapsed' } else { 'Visible' })
    $script:Ui.TodoListTitle.Text = $(if ($script:ShowArchive) { "已归档待办 ($($rows.Count))" } else { "全部待办 ($($rows.Count))" })
    $script:Ui.TodoArchiveToggle.Content = $(if ($script:ShowArchive) { '返回待办' } else { "查看归档 ($($archived.Count))" })
    $counts = @{ All = @($script:State.tasks | Where-Object { -not $_.archived }).Count; Today = $v.Counts.Today; Week = $v.Counts.Week; Overdue = $v.Counts.Overdue }
    $buttons = @{ All = $script:Ui.TodoFilterAll; Today = $script:Ui.TodoFilterToday; Week = $script:Ui.TodoFilterWeek; Overdue = $script:Ui.TodoFilterOverdue }
    foreach ($key in @('All', 'Today', 'Week', 'Overdue')) {
        $button = $buttons[$key]
        $label = @{ All = '全部'; Today = '本日'; Week = '本周'; Overdue = '逾期' }[$key]
        $button.Content = "$label ($($counts[$key]))"
        $active = ($key -eq $script:Filter -and -not $script:ShowArchive)
        Set-DynamicBackground $button $(if ($active) { 'Brush.AccentSoft' } else { 'Brush.Surface' })
        Set-DynamicForeground $button $(if ($active) { 'Brush.Accent' } else { 'Brush.Text' })
        $button.FontWeight = $(if ($active) { 'Medium' } else { 'Normal' })
    }
    $script:Ui.TodoArchiveBanner.Visibility = $(if ($script:ShowArchive) { 'Visible' } else { 'Collapsed' })
    Update-TodoActions
    if (-not $PrepareOnly) { Update-NavBadge $v; Update-StatusBar }
    $script:UiDirty.Todo = $false
    Update-WbPageTimeBounds -Page 'Todo' -Now $now
}
function Update-TodoActions {
    if (-not $script:PagesLoaded['Todo'] -and -not $script:PreparedPages['Todo']) { return }
    $sel = @(Get-SelectedTodos)
    $n = $sel.Count
    $first = $(if ($n -gt 0) { $sel[0] } else { $null })
    if ($script:Ui.TodoActionBar) {
        $script:Ui.TodoActionBar.Visibility = $(if ($n -gt 0) { 'Visible' } else { 'Collapsed' })
    }
    if ($script:Ui.TodoSelectionHint) {
        $script:Ui.TodoSelectionHint.Text = "已选 $n 项"
        $script:Ui.TodoSelectionHint.Visibility = $(if ($n -gt 0) { 'Visible' } else { 'Collapsed' })
    }
    $script:Ui.TodoEdit.IsEnabled = ($n -eq 1)
    $script:Ui.TodoEdit.Visibility = $(if ($n -le 1) { 'Visible' } else { 'Collapsed' })
    $canNand = ($n -eq 1 -and $null -ne $first -and $first.kind -eq 'NandEta' -and $null -ne $first.binding)
    $script:Ui.TodoNand.IsEnabled = $canNand
    $script:Ui.TodoNand.Visibility = $(if ($canNand) { 'Visible' } else { 'Collapsed' })
    $doneSel = @($sel | Where-Object { $_.done -and -not $_.archived })
    $archSel = @($sel | Where-Object { $_.archived })
    $script:Ui.TodoArchive.IsEnabled = ($doneSel.Count -gt 0 -and -not $script:ShowArchive)
    $script:Ui.TodoArchive.Content = $(if ($doneSel.Count -gt 1) { "归档 ($($doneSel.Count))" } else { '归档' })
    $script:Ui.TodoArchive.Visibility = $(if (-not $script:ShowArchive) { 'Visible' } else { 'Collapsed' })
    $script:Ui.TodoUnarchive.IsEnabled = ($archSel.Count -gt 0 -and $script:ShowArchive)
    $script:Ui.TodoUnarchive.Content = $(if ($archSel.Count -gt 1) { "取消归档 ($($archSel.Count))" } else { '取消归档' })
    $script:Ui.TodoUnarchive.Visibility = $(if ($script:ShowArchive) { 'Visible' } else { 'Collapsed' })
    if ($script:Ui.TodoSetInProgress) {
        $script:Ui.TodoSetInProgress.IsEnabled = ($n -gt 0 -and -not $script:ShowArchive)
        $script:Ui.TodoSetInProgress.Visibility = $(if (-not $script:ShowArchive) { 'Visible' } else { 'Collapsed' })
    }
    if ($script:Ui.TodoSetNotStarted) {
        $script:Ui.TodoSetNotStarted.IsEnabled = ($n -gt 0 -and -not $script:ShowArchive)
        $script:Ui.TodoSetNotStarted.Visibility = $(if (-not $script:ShowArchive) { 'Visible' } else { 'Collapsed' })
    }
    $script:Ui.TodoDelete.IsEnabled = ($n -gt 0)
    $script:Ui.TodoDelete.Content = $(if ($n -gt 1) { "删除 ($n)" } else { '删除' })
}

# ------------------------------ 表格交互 ------------------------------
function Invoke-GridCheck($Grid, $Event) {
    if ($script:UpdatingGrid) { return }
    $src = $Event.OriginalSource
    if ($src -is [System.Windows.Controls.CheckBox]) {
        $row = $src.DataContext
        if ($row -and $row.PSObject.Properties['Task'] -and $row.Task) {
            Invoke-TaskCheckToggle $row.Task
            $Event.Handled = $true
        }
    }
}
function Add-GridDoubleClick($Grid) {
    $Grid.Add_MouseDoubleClick({
            param($s, $e)
            $t = Get-SelectedTask $s
            if ($t) { Open-Task $t; $e.Handled = $true }
        })
}
function Add-GridContextMenu($Grid) {
    # 右键先选中鼠标所在行；若该行已处于多选集合中则保留多选，避免右键破坏批量选择。
    $Grid.Add_PreviewMouseRightButtonDown({
            param($s, $e)
            try {
                $node = $e.OriginalSource
                while ($node -and -not ($node -is [System.Windows.Controls.DataGridRow])) {
                    $node = [System.Windows.Media.VisualTreeHelper]::GetParent($node)
                }
                if ($node) {
                    if (-not $node.IsSelected) {
                        if ($s.SelectionMode -eq [System.Windows.Controls.DataGridSelectionMode]::Single) {
                            $s.SelectedItem = $node.Item
                        } else {
                            $s.SelectedItems.Clear()
                            $node.IsSelected = $true
                        }
                    }
                    [void]$node.Focus()
                }
            } catch { }
        })
    $getGridTasks = {
        param($g)
        $list = New-Object System.Collections.Generic.List[object]
        $seen = @{}
        if ($g -and $g.SelectedItems) {
            foreach ($row in @($g.SelectedItems)) {
                if ($row -and $row.PSObject.Properties['Task'] -and $row.Task -and -not $seen.ContainsKey($row.Task.id)) {
                    $seen[$row.Task.id] = $true
                    [void]$list.Add($row.Task)
                }
            }
        }
        return ,($list.ToArray())
    }
    $cm = New-Object System.Windows.Controls.ContextMenu
    $cm.Style = Get-WbResource 'Menu.Base'
    $edit = New-Object System.Windows.Controls.MenuItem
    $edit.Header = '编辑'; $edit.Style = Get-WbResource 'MenuItem.Base'
    $edit.Add_Click({
            param($s, $e)
            $t = Get-SelectedTask $Grid
            if ($t) { if ($t.kind -eq 'Bake') { Show-Page 'Bake'; Load-Bake $t } else { Save-Task $t } }
        }.GetNewClosure())
    $view = New-Object System.Windows.Controls.MenuItem
    $view.Header = '查看 NAND 计时'; $view.Style = Get-WbResource 'MenuItem.Base'
    $view.Add_Click({
            param($s, $e)
            $t = Get-SelectedTask $Grid
            if ($t -and $t.kind -eq 'NandEta' -and $t.binding) { Open-Binding $t }
        }.GetNewClosure())
    $setNotStarted = New-Object System.Windows.Controls.MenuItem
    $setNotStarted.Header = '设为未开始'; $setNotStarted.Style = Get-WbResource 'MenuItem.Base'
    $setNotStarted.Add_Click({
            param($s, $e)
            $tasks = & $getGridTasks $Grid
            if ($tasks.Count -gt 0) { Set-TasksStatus $tasks 'NotStarted'; Request-TaskUiRefresh }
        }.GetNewClosure())
    $setInProgress = New-Object System.Windows.Controls.MenuItem
    $setInProgress.Header = '设为进行中'; $setInProgress.Style = Get-WbResource 'MenuItem.Base'
    $setInProgress.Add_Click({
            param($s, $e)
            $tasks = & $getGridTasks $Grid
            if ($tasks.Count -gt 0) { Set-TasksStatus $tasks 'InProgress'; Request-TaskUiRefresh }
        }.GetNewClosure())
    $setDone = New-Object System.Windows.Controls.MenuItem
    $setDone.Header = '设为已完成'; $setDone.Style = Get-WbResource 'MenuItem.Base'
    $setDone.Add_Click({
            param($s, $e)
            $tasks = & $getGridTasks $Grid
            if ($tasks.Count -gt 0) { Set-TasksStatus $tasks 'Done'; Request-TaskUiRefresh }
        }.GetNewClosure())
    $archiveSel = New-Object System.Windows.Controls.MenuItem
    $archiveSel.Header = '归档选中已完成项'; $archiveSel.Style = Get-WbResource 'MenuItem.Base'
    $archiveSel.Add_Click({
            param($s, $e)
            $tasks = & $getGridTasks $Grid
            $tasks = @($tasks | Where-Object { $_.done -and -not $_.archived })
            if ($tasks.Count -gt 0) { Invoke-ArchiveTasksWithUndo $tasks }
        }.GetNewClosure())
    $delete = New-Object System.Windows.Controls.MenuItem
    $delete.Header = '删除'; $delete.Style = Get-WbResource 'MenuItem.Base'
    $delete.Add_Click({
            param($s, $e)
            # GetNewClosure 拥有独立模块作用域，删除确认与状态更新必须委托回主脚本函数。
            [void](Remove-TasksWithConfirm (& $getGridTasks $Grid))
        }.GetNewClosure())
    $cm.Add_Opened({
            param($s, $e)
            $tasks = & $getGridTasks $Grid
            $t = $(if ($tasks.Count -gt 0) { $tasks[0] } else { $null })
            $edit.IsEnabled = ($tasks.Count -eq 1)
            $view.IsEnabled = ($tasks.Count -eq 1 -and $null -ne $t -and $t.kind -eq 'NandEta' -and $null -ne $t.binding)
            $setNotStarted.IsEnabled = ($tasks.Count -gt 0)
            $setInProgress.IsEnabled = ($tasks.Count -gt 0)
            $setDone.IsEnabled = ($tasks.Count -gt 0)
            $archiveSel.IsEnabled = (@($tasks | Where-Object { $_.done -and -not $_.archived }).Count -gt 0)
            $delete.IsEnabled = ($tasks.Count -gt 0)
            $delete.Header = $(if ($tasks.Count -gt 1) { "删除 ($($tasks.Count))" } else { '删除' })
        }.GetNewClosure())
    $toggle = New-Object System.Windows.Controls.MenuItem
    $toggle.Header = '完成 / 取消完成'; $toggle.Style = Get-WbResource 'MenuItem.Base'
    $toggle.Add_Click({
            param($s, $e)
            $t = Get-SelectedTask $Grid
            if ($t) { Invoke-TaskCheckToggle $t }
        }.GetNewClosure())
    $locate = New-Object System.Windows.Controls.MenuItem
    $locate.Header = '在待办页定位'; $locate.Style = Get-WbResource 'MenuItem.Base'
    $locate.Add_Click({
            param($s, $e)
            $t = Get-SelectedTask $Grid
            if ($t) { Show-Page 'Todo'; Set-TodoFilter 'All'; Select-TodoRow $t }
        }.GetNewClosure())
    [void]$cm.Items.Add($edit); [void]$cm.Items.Add($view)
    [void]$cm.Items.Add($setNotStarted); [void]$cm.Items.Add($setInProgress); [void]$cm.Items.Add($setDone); [void]$cm.Items.Add($archiveSel)
    [void]$cm.Items.Add($toggle); [void]$cm.Items.Add($locate)
    [void]$cm.Items.Add((New-Object System.Windows.Controls.Separator))
    [void]$cm.Items.Add($delete)
    $Grid.ContextMenu = $cm
}

# ------------------------------ 日期时间与对话框 ------------------------------
function Parse-Hm([string]$Text) {
    $m = [regex]::Match(([string]$Text).Trim(), '^([01]?\d|2[0-3]):([0-5]\d)$')
    if (-not $m.Success) { throw '时间请使用 24 小时制 HH:mm。' }
    return New-Object TimeSpan([int]$m.Groups[1].Value, [int]$m.Groups[2].Value, 0)
}
function Get-DateTimeFromInputs($DatePicker, $TimeBox) {
    if ($null -eq $DatePicker.SelectedDate) { throw '请选择日期。' }
    $t = Parse-Hm $TimeBox.Text
    return $DatePicker.SelectedDate.Date.Add($t)
}
function Get-ComboText($Combo) {
    if ($null -eq $Combo.SelectedItem) { return '' }
    $i = $Combo.SelectedItem
    if ($i -is [System.Windows.Controls.ComboBoxItem]) { return [string]$i.Content }
    return [string]$i
}
function Select-ComboText($Combo, [string]$Text) {
    foreach ($i in @($Combo.Items)) {
        $s = $(if ($i -is [System.Windows.Controls.ComboBoxItem]) { [string]$i.Content } else { [string]$i })
        if ($s -eq $Text) { $Combo.SelectedItem = $i; return $true }
    }
    return $false
}
$script:DialogPanelPaths = @{
    CloseConfirmDialogPanel = 'dialogs\DialogCloseConfirm.xaml'
    TaskDialogPanel         = 'dialogs\DialogTask.xaml'
    ResumeDialogPanel       = 'dialogs\DialogResume.xaml'
    EtaDialogPanel          = 'dialogs\DialogEta.xaml'
    LinkDialogPanel         = 'dialogs\DialogLink.xaml'
    LinkRenameDialogPanel   = 'dialogs\DialogLinkRename.xaml'
}
function Load-DialogPanel([string]$PanelName) {
    if (-not $script:DialogPanelPaths.ContainsKey($PanelName)) { throw "未知对话框面板：$PanelName" }
    $path = Join-Path $script:WpfDir $script:DialogPanelPaths[$PanelName]
    $pc = New-Object System.Windows.Markup.ParserContext
    $pc.BaseUri = [Uri]::new(($script:WpfDir + '\'), [UriKind]::Absolute)
    $fs = [System.IO.File]::OpenRead($path)
    try { $panel = [System.Windows.Markup.XamlReader]::Load($fs, $pc) } finally { $fs.Dispose() }
    if ($null -eq $panel -or $panel.Name -cne $PanelName) { throw "对话框面板缺失或名称不匹配：$PanelName（$path）" }
    return $panel
}
function Show-CloseConfirmDialog {
    $d = New-PanelWindow 'CloseConfirmDialogPanel' '关闭个人工作台' -Borderless
    $root = $d.Root; $win = $d.Window
    $cancel = $root.FindName('CloseConfirmCancel')
    $exit = $root.FindName('CloseConfirmExit')
    $tray = $root.FindName('CloseConfirmTray')
    $dontAsk = $root.FindName('CloseConfirmDontAsk')
    Initialize-Notifications
    $trayAvailable = [bool]($global:WbNotify -and $global:WbNotify.TrayIcon)
    if (-not $trayAvailable) {
        $tray.IsEnabled = $false
        $tray.IsDefault = $false
        $exit.IsDefault = $true
        $tray.ToolTip = '系统托盘不可用，请选择退出应用。'
    } else {
        $tray.IsDefault = [bool]$script:State.settings.closeToTray
        $exit.IsDefault = -not [bool]$script:State.settings.closeToTray
    }
    $cancel.Add_Click({ $win.Tag = @{ Choice = 'Cancel'; DontAsk = $false }; $win.Close() }.GetNewClosure())
    $exit.Add_Click({ $win.Tag = @{ Choice = 'Exit'; DontAsk = [bool]$dontAsk.IsChecked }; $win.Close() }.GetNewClosure())
    $tray.Add_Click({ $win.Tag = @{ Choice = 'Tray'; DontAsk = [bool]$dontAsk.IsChecked }; $win.Close() }.GetNewClosure())
    [void]$win.ShowDialog()
    if ($null -eq $win.Tag) { return @{ Choice = 'Cancel'; DontAsk = $false } }
    return $win.Tag
}
function Set-CloseDialogPreference([string]$Choice, [bool]$DontAsk) {
    if ($Choice -notin @('Tray', 'Exit')) { return }
    $script:State.settings.closeToTray = ($Choice -eq 'Tray')
    if ($DontAsk) { $script:State.settings.confirmClose = $false }
    Save-State
    Sync-TraySettingsUi
}
function New-PanelWindow([string]$PanelName, [string]$Title, [switch]$Borderless) {
    Write-Diag "New-PanelWindow $PanelName"
    $panel = Load-DialogPanel $PanelName
    $win = New-Object System.Windows.Window
    $win.Title = $Title
    $win.SizeToContent = 'WidthAndHeight'
    $win.ResizeMode = 'NoResize'
    $win.WindowStartupLocation = 'CenterOwner'
    $win.ShowInTaskbar = $false
    $win.Owner = $script:Window
    if ($Borderless) {
        $win.WindowStyle = 'None'
        $win.AllowsTransparency = $true
        $win.Background = [System.Windows.Media.Brushes]::Transparent
    } else {
        $win.WindowStyle = 'SingleBorderWindow'
        $win.SetResourceReference([System.Windows.Controls.Control]::BackgroundProperty, 'Brush.Canvas')
    }
    if ($script:AppIcon) { try { $win.Icon = $script:AppIcon } catch { } }
    $win.FontFamily = $script:Window.FontFamily
    $win.FontSize = 12
    $win.Content = $panel
    Write-Diag "New-PanelWindow ready $Title"
    return @{ Window = $win; Root = $panel; Panel = $panel }
}

function Show-TaskDialog($Task) {
    $isNew = ($null -eq $Task)
    Write-Diag "Show-TaskDialog start isNew=$isNew"
    $bound = ($null -ne $Task -and $null -ne $Task.binding)
    $d = New-PanelWindow 'TaskDialogPanel' $(if ($isNew) { '新建待办' } else { '编辑待办' })
    Write-Diag 'Show-TaskDialog window created'
    $root = $d.Root; $win = $d.Window
    $heading = $root.FindName('TaskDialogHeading')
    $title = $root.FindName('TaskTitleInput')
    $err = $root.FindName('TaskError')
    $dp = $root.FindName('TaskDueDate')
    $time = $root.FindName('TaskDueTime')
    $notes = $root.FindName('TaskNotesInput')
    $check = $root.FindName('TaskAutoSync')
    $hint = $root.FindName('TaskSyncHint')
    $quickToday = $root.FindName('TaskQuickToday')
    $quickTomorrow = $root.FindName('TaskQuickTomorrow')
    $quickWeek = $root.FindName('TaskQuickWeek')
    $stNotStarted = $root.FindName('TaskStatusNotStarted')
    $stInProgress = $root.FindName('TaskStatusInProgress')
    $stDone = $root.FindName('TaskStatusDone')
    $starBtns = @($root.FindName('TaskStar1'), $root.FindName('TaskStar2'), $root.FindName('TaskStar3'), $root.FindName('TaskStar4'), $root.FindName('TaskStar5'))
    $starClear = $root.FindName('TaskStarClear')
    $starLabel = $root.FindName('TaskStarLabel')
    $tagsInput = $root.FindName('TaskTagsInput')
    $tagSuggestions = $root.FindName('TaskTagSuggestions')
    $ok = $root.FindName('TaskOk')
    $cancel = $root.FindName('TaskCancel')

    $heading.Text = $(if ($isNew) { '新建待办' } else { '编辑待办' })
    $title.Text = $(if ($isNew) { '' } else { [string]$Task.title })
    # 临时 ETA 的待办没有截止时间：日期与时间留空，用户填写即视为人工确认（转正）。
    $existingDue = $(if ($isNew) { $null } else { Get-WbTaskDueOrNull $Task })
    $hasDue = ($isNew -or $null -ne $existingDue)
    if ($isNew) {
        $dp.SelectedDate = [datetime]::Today; $time.Text = '18:00'
    } elseif ($null -ne $existingDue) {
        $dp.SelectedDate = $existingDue.LocalDateTime.Date; $time.Text = $existingDue.LocalDateTime.ToString('HH:mm')
    } else {
        $dp.SelectedDate = $null; $time.Text = ''
    }
    $notes.Text = $(if ($isNew) { '' } else { [string]$Task.notes })
    $check.Visibility = $(if ($bound) { 'Visible' } else { 'Collapsed' })
    $hint.Visibility = $(if ($bound) { 'Visible' } else { 'Collapsed' })
    if ($hint -and $bound -and -not $hasDue) {
        $hint.Text = '当前为临时 ETA，尚未设置截止时间；填写日期与时间即视为人工确认，开始计入统计。'
    }
    $check.IsChecked = $(if ($isNew) { $false } else { [bool]$Task.autoSync })

    $initStatus = $(if ($isNew) { 'NotStarted' } elseif ($Task.status) { [string]$Task.status } elseif ($Task.done) { 'Done' } else { 'NotStarted' })
    if ($stNotStarted) { $stNotStarted.IsChecked = ($initStatus -eq 'NotStarted') }
    if ($stInProgress) { $stInProgress.IsChecked = ($initStatus -eq 'InProgress') }
    if ($stDone) { $stDone.IsChecked = ($initStatus -eq 'Done') }

    $starState = @{ Value = $(if ($isNew) { 0 } else { [int]$Task.priority }) }
    $paintStars = {
        param([int]$Val)
        $starState.Value = $Val
        for ($i = 0; $i -lt $starBtns.Count; $i++) {
            $b = $starBtns[$i]
            if ($b) { Set-DynamicForeground $b $(if (($i + 1) -le $Val) { 'Brush.Star' } else { 'Brush.StarMuted' }) }
        }
        if ($starLabel) { $starLabel.Text = $(if ($Val -gt 0) { "$Val / 5 星" } else { '未评分' }) }
    }.GetNewClosure()
    & $paintStars $starState.Value
    for ($i = 0; $i -lt $starBtns.Count; $i++) {
        $btn = $starBtns[$i]
        if ($btn) {
            $val = $i + 1
            $btn.Add_Click({ & $paintStars $val }.GetNewClosure())
        }
    }
    if ($starClear) { $starClear.Add_Click({ & $paintStars 0 }.GetNewClosure()) }

    if ($tagsInput) {
        $tagsInput.Text = $(if ($isNew) { '' } else { (ConvertTo-WbTagList $Task.tags) -join ', ' })
    }
    if ($tagSuggestions) {
        $tagSuggestions.Children.Clear()
        $chipStyle = Get-WbResource 'Button.TagChip'
        $suggList = New-Object System.Collections.Generic.List[string]
        $suggSeen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($presetTag in @('紧急', '重要', '机台', '客户', '实验', '复盘')) {
            if ($suggSeen.Add($presetTag)) { [void]$suggList.Add($presetTag) }
        }
        $rawExistingTags = Get-WbAllTags $script:State $false
        foreach ($x in @($rawExistingTags)) {
            if ($x -is [System.Array]) { foreach ($y in $x) { if ($y -and $suggSeen.Add([string]$y)) { [void]$suggList.Add([string]$y) } } }
            elseif ($x -and $suggSeen.Add([string]$x)) { [void]$suggList.Add([string]$x) }
        }
        foreach ($sg in ($suggList | Select-Object -First 12)) {
            $chip = New-Object System.Windows.Controls.Button
            $chip.Content = $sg
            if ($chipStyle) { $chip.Style = $chipStyle }
            $chip.Add_Click({
                    $cur = ConvertFrom-WbTagsText $tagsInput.Text
                    if (-not ($cur | Where-Object { $_.Equals($sg, [System.StringComparison]::OrdinalIgnoreCase) })) {
                        $tagsInput.Text = (@($cur) + @($sg)) -join ', '
                    }
                }.GetNewClosure())
            [void]$tagSuggestions.Children.Add($chip)
        }
    }

    $uncheck = {
        if ($bound) { $check.IsChecked = $false }
    }.GetNewClosure()
    $dp.Add_SelectedDateChanged($uncheck)
    $time.Add_TextChanged($uncheck)
    $quickToday.Add_Click({
            $v = Get-WbQuickDue 'Today' ([datetime]::Now); $dp.SelectedDate = $v.Date; $time.Text = $v.ToString('HH:mm')
        }.GetNewClosure())
    $quickTomorrow.Add_Click({
            $v = Get-WbQuickDue 'Tomorrow' ([datetime]::Now); $dp.SelectedDate = $v.Date; $time.Text = $v.ToString('HH:mm')
        }.GetNewClosure())
    $quickWeek.Add_Click({
            $v = Get-WbQuickDue 'Week' ([datetime]::Now); $dp.SelectedDate = $v.Date; $time.Text = $v.ToString('HH:mm')
        }.GetNewClosure())
    $ok.Add_Click({
            try {
                $t = $title.Text.Trim()
                if (-not $t) { throw '请填写标题。' }
                $due = $null
                if ($hasDue -or $null -ne $dp.SelectedDate -or $time.Text.Trim()) { $due = Get-DateTimeFromInputs $dp $time }
                $selStatus = 'NotStarted'
                if ($stDone -and $stDone.IsChecked) { $selStatus = 'Done' }
                elseif ($stInProgress -and $stInProgress.IsChecked) { $selStatus = 'InProgress' }
                $selTags = $(if ($tagsInput) { ConvertFrom-WbTagsText $tagsInput.Text } else { @() })
                $win.Tag = @{ Title = $t; Due = $(if ($null -eq $due) { $null } else { [datetimeoffset]$due }); Notes = $notes.Text; AutoSync = [bool]$check.IsChecked; Status = $selStatus; Priority = [int]$starState.Value; Tags = $selTags }
                $win.Close()
            } catch { $err.Text = $_.Exception.Message }
        }.GetNewClosure())
    $cancel.Add_Click({ $win.Close() }.GetNewClosure())
    $ok.IsDefault = $true; $cancel.IsCancel = $true
    [void]$win.ShowDialog()
    return $win.Tag
}

function Show-ResumeDialog {
    $planRoot = [string]$script:State.settings.planRoot
    $selectedPlanPath = [string]$script:Ui.NandJson.Text
    $settings = $script:State.settings
    $d = New-PanelWindow 'ResumeDialogPanel' '追加续跑段'
    $root = $d.Root; $win = $d.Window
    $sess = $root.FindName('ResumeSessionText')
    $json = $root.FindName('ResumeJsonText')
    $rel = $root.FindName('ResumeRelation')
    $err = $root.FindName('ResumeError')
    $browseSess = $root.FindName('ResumeSessionBrowse')
    $browseJson = $root.FindName('ResumeJsonBrowse')
    $ok = $root.FindName('ResumeOk')
    $cancel = $root.FindName('ResumeCancel')
    $rel.SelectedIndex = 0
    $json.IsEnabled = $true
    $browseJson.IsEnabled = $true
    $rel.Add_SelectionChanged({
            $json.IsEnabled = $true
            $browseJson.IsEnabled = $true
        }.GetNewClosure())
    $browseSess.Add_Click({
            $dlg = New-Object Microsoft.Win32.OpenFileDialog
            $dlg.Filter = 'session 日志|session*.dat'
            $last = [string]$settings.lastSessionDir
            if ($last -and [System.IO.Directory]::Exists($last)) { $dlg.InitialDirectory = $last }
            if ($dlg.ShowDialog($win)) {
                $sess.Text = $dlg.FileName
                $settings.lastSessionDir = [System.IO.Path]::GetDirectoryName($dlg.FileName); Save-State
                # 显示解析后的本地 JSON 副本，避免展示机台原始路径（可能不存在）
                try {
                    $sc = Find-WbSessionPlanPath (Read-WbSessionHeader $dlg.FileName) $selectedPlanPath $planRoot
                    $json.Text = [string]$sc
                } catch { }
            }
        }.GetNewClosure())
    $browseJson.Add_Click({
            $dlg = New-Object Microsoft.Win32.OpenFileDialog
            $dlg.Filter = '测试 JSON|*.json|所有文件|*.*'
            $last = [string]$settings.lastJsonDir
            if ($last -and [System.IO.Directory]::Exists($last)) { $dlg.InitialDirectory = $last }
            if ($dlg.ShowDialog($win)) {
                $json.Text = $dlg.FileName
                $settings.lastJsonDir = [System.IO.Path]::GetDirectoryName($dlg.FileName); Save-State
            }
        }.GetNewClosure())
    $ok.Add_Click({
            try {
                if (-not $sess.Text -or -not [System.IO.File]::Exists($sess.Text)) { throw '请选择存在的 session 文件。' }
                $isSeg = ($rel.SelectedIndex -eq 1)
                if (-not [System.IO.File]::Exists($json.Text)) {
                    $json.Text = [string](Find-WbSessionPlanPath (Read-WbSessionHeader $sess.Text) $selectedPlanPath $planRoot)
                }
                if ($isSeg -and -not [System.IO.File]::Exists($json.Text)) { throw '新脚本段需要选择存在的 JSON。' }
                $win.Tag = @{ SessionPath = $sess.Text; Json = $json.Text; Relation = $(if ($isSeg) { 'NewSegment' } else { 'Continue' }) }
                $win.Close()
            } catch { $err.Text = $_.Exception.Message }
        }.GetNewClosure())
    $cancel.Add_Click({ $win.Close() }.GetNewClosure())
    $ok.IsDefault = $true; $cancel.IsCancel = $true
    [void]$win.ShowDialog()
    return $win.Tag
}

function Show-EtaDialog($Timing, [string]$DefaultTitle) {
    $d = New-PanelWindow 'EtaDialogPanel' '确认并转待办'
    $root = $d.Root; $win = $d.Window
    $title = $root.FindName('EtaTitleInput')
    $info = $root.FindName('EtaInfo')
    $notes = $root.FindName('EtaNotesInput')
    $check = $root.FindName('EtaAutoSync')
    $err = $root.FindName('EtaError')
    $ok = $root.FindName('EtaOk')
    $cancel = $root.FindName('EtaCancel')
    $title.Text = $DefaultTitle
    if (Test-ProvisionalTiming $Timing) {
        $info.Text = "缺少未知阶段：$($Timing.Unknown -join '、')`r`n暂不写入截止时间，数据补齐后自动写入并计入统计`r`n最近检查点：$(Format-WbTime $Timing.LastEventTime -Seconds)"
    }
    else {
        $info.Text = "截止：$(Format-WbTime $Timing.Eta -Seconds)    最近检查点：$(Format-WbTime $Timing.LastEventTime -Seconds)"
    }
    $check.IsChecked = $true
    $ok.Add_Click({
            try {
                $t = $title.Text.Trim()
                if (-not $t) { throw '请填写标题。' }
                $win.Tag = @{ Title = $t; AutoSync = [bool]$check.IsChecked; Notes = $notes.Text }
                $win.Close()
            } catch { $err.Text = $_.Exception.Message }
        }.GetNewClosure())
    $cancel.Add_Click({ $win.Close() }.GetNewClosure())
    $ok.IsDefault = $true; $cancel.IsCancel = $true
    [void]$win.ShowDialog()
    return $win.Tag
}

function Open-Task($Task) {
    if (-not $Task) { return }
    if ($Task.kind -eq 'Bake') { Show-Page 'Bake'; Load-Bake $Task; try { $script:Ui.BakeSample.Focus() } catch { } }
    elseif ($Task.kind -eq 'NandEta' -and $Task.binding) { Open-Binding $Task }
    else { Save-Task $Task }
}

function Save-Task($Task) {
    $isNew = ($null -eq $Task)
    $bound = ($null -ne $Task -and $null -ne $Task.binding)
    $r = Show-TaskDialog $Task
    if ($null -eq $r) { return }
    if ($isNew) {
        $t = New-WbTask -Title $r.Title -Due $r.Due -Notes $r.Notes -Status $r.Status -Priority $r.Priority -Tags $r.Tags
        $script:State.tasks = @($script:State.tasks) + @($t)
        Save-State
        Set-TodoFilter 'All'
        Select-TodoRow $t
    } else {
        $Task.title = $r.Title; $Task.notes = $r.Notes
        if ($null -eq $r.Due) {
            # 仍然不填截止时间：保持临时 ETA 状态，等待数据补齐。
            $Task.due = $null
        } else {
            $Task.due = $r.Due.ToString('o')
            # 手工填写截止时间即视为人工确认：临时 ETA 转正，开始计入统计与提醒。
            if ($bound) { Set-EtaTaskManualDue $Task $r.Due }
        }
        $Task.priority = [int]$r.Priority
        $Task.tags = ConvertTo-WbTagList $r.Tags
        Set-WbTaskStatus $Task ([string]$r.Status)
        if ($bound) { $Task.autoSync = [bool]$r.AutoSync }
        Save-State
    }
    if ($isNew) { Request-TaskUiRefresh -Pages @('Overview') }
    else { Request-TaskUiRefresh }
}

# 人工在待办对话框里填写截止时间：binding 从临时转为最终，不再等待自动拉取。
function Set-EtaTaskManualDue($Task, $Due) {
    $b = $Task.binding
    if ($null -eq $b) { return }
    $iso = ([datetimeoffset]$Due).ToString('o')
    $b['eta'] = $iso
    $b['etaKind'] = 'final'
    $b['provisionalEta'] = $null
    $b['unknownStages'] = @()
    $b['pending'] = $null
}

# ------------------------------ DPPM ------------------------------
function ConvertFrom-DppmPercent([string]$Text) {
    if ([string]::IsNullOrWhiteSpace($Text)) { throw '请填写置信水平 (%)。' }
    $percent = ConvertTo-DppmDecimal $Text '置信水平'
    if ($percent -lt 0.0001d -or $percent -gt 99.9999d) { throw '置信水平须为 0.0001% 至 99.9999%。' }
    return ($percent / 100d)
}

function Invoke-DppmBatchInput($Total, $Defective, $Confidence, $Target, [switch]$OneSidedOnly) {
    if ([string]::IsNullOrWhiteSpace([string]$Total)) { throw '请填写检验总数。' }
    if ([string]::IsNullOrWhiteSpace([string]$Defective)) { throw '请填写不良件数。' }
    $batch = @{ Total = $Total; Defective = $Defective; Confidence = $Confidence; OneSidedOnly = $OneSidedOnly }
    if (-not [string]::IsNullOrWhiteSpace([string]$Target)) { $batch.Target = $Target }
    Get-DppmBatch @batch
}

function Set-DppmVerdictPill([string]$State) {
    $pill = $script:Ui.DppmVerdictPill
    if ($pill) { $pill.Tag = $State }
}

# 手输值与 60/90/95/99 等价时高亮对应快捷按钮，其他值或非法值清除高亮。
function Update-DppmConfidencePresets {
    $u = $script:Ui
    $value = $null
    $text = $u.DppmConfidence.Text
    if (-not [string]::IsNullOrWhiteSpace($text)) {
        try { $value = ConvertTo-DppmDecimal $text.Trim().TrimEnd('%') '置信水平' } catch { $value = $null }
    }
    foreach ($preset in @(60, 90, 95, 99)) {
        $button = $u[('DppmConfidencePreset' + $preset)]
        if (-not $button) { continue }
        $button.Tag = $(if ($null -ne $value -and $value -eq [decimal]$preset) { 'Active' } else { $null })
    }
}

# F2 只在可编辑单元格进入编辑，只读列不响应。
function Invoke-DppmEditKey {
    $grid = $script:Ui.DppmGrid
    if ($null -eq $grid -or $grid.IsReadOnly) { return $false }
    $column = $grid.CurrentCell.Column
    $item = $grid.CurrentCell.Item
    if ($null -eq $column -or $null -eq $item -or $column.IsReadOnly) { return $false }
    $grid.CurrentCell = [System.Windows.Controls.DataGridCellInfo]::new($item, $column)
    return [bool]$grid.BeginEdit()
}

# PSCustomObject 不会通知 WPF：只刷新已实现单元格里的绑定目标（含徽标 Tag 与其文字）。
function Update-DppmBoundTargets($Element) {
    if ($null -eq $Element) { return }
    $stack = New-Object System.Collections.Stack
    $stack.Push($Element)
    while ($stack.Count -gt 0) {
        $current = $stack.Pop()
        if ($current -is [System.Windows.FrameworkElement]) {
            $tagBinding = $current.GetBindingExpression([System.Windows.FrameworkElement]::TagProperty)
            if ($tagBinding) { $tagBinding.UpdateTarget() }
                if ($current -is [System.Windows.Controls.TextBlock]) {
                    $textBinding = $current.GetBindingExpression([System.Windows.Controls.TextBlock]::TextProperty)
                    if ($textBinding -and $textBinding.ParentBinding -and $textBinding.ParentBinding.Path) { $textBinding.UpdateTarget() }
                    $toolTipBinding = $current.GetBindingExpression([System.Windows.FrameworkElement]::ToolTipProperty)
                    if ($toolTipBinding) { $toolTipBinding.UpdateTarget() }
            }
        }
        if ($current -is [System.Windows.Media.Visual]) {
            $count = [System.Windows.Media.VisualTreeHelper]::GetChildrenCount($current)
            for ($index = 0; $index -lt $count; $index++) {
                $stack.Push([System.Windows.Media.VisualTreeHelper]::GetChild($current, $index))
            }
        }
    }
}

function Update-DppmCalculator {
    if ($script:Dppm.FillingExample) { return }
    $u = $script:Ui
    $u.DppmEstimate.Text = ''; $u.DppmIntervals.Text = ''; $u.DppmVerdicts.Text = ''
    foreach ($metric in @($u.DppmRateValue, $u.DppmValue, $u.DppmUpperValue)) {
        $metric.Text = '—'
        $metric.ClearValue([System.Windows.FrameworkElement]::ToolTipProperty)
    }
    $u.DppmVerdictValue.Text = '—'
    $u.DppmUpperConfidence.Text = ''
    Set-DppmVerdictPill 'None'
    $u.DppmBatchError.Text = ''; $u.DppmModelWarning.Text = ''; $u.DppmAddToBatch.IsEnabled = $false
    $total = $u.DppmTotal.Text; $defective = $u.DppmDefective.Text; $target = $u.DppmTarget.Text
    try {
        $confidence = ConvertFrom-DppmPercent $u.DppmConfidence.Text
        if (-not $total.Trim() -and -not $defective.Trim() -and -not $target.Trim()) {
            $u.DppmEstimate.Text = '填写检验总数和不良件数。'
            return
        }
        $result = Invoke-DppmBatchInput $total $defective $confidence $target
        $rate = '{0:0.0000%}' -f $result.Rate
        $point = '{0:N2}' -f $result.Dppm
        $one = '{0:N1}' -f $result.UpperOne
        $u.DppmRateValue.Text = $rate
        $u.DppmRateValue.ToolTip = '{0:0.####################%}' -f $result.Rate
        $u.DppmValue.Text = $point
        $u.DppmValue.ToolTip = '{0:R}' -f $result.Dppm
        $u.DppmUpperValue.Text = $one
        $u.DppmUpperValue.ToolTip = '{0:R}' -f $result.UpperOne
        $u.DppmUpperConfidence.Text = '({0:0.####%} 置信度)' -f $confidence
        $u.DppmEstimate.Text = '不良率 {0}    DPPM 点估计 {1}' -f $rate, $point
        $u.DppmIntervals.Text = '双侧区间 {0:F2}–{1:F2}    单侧上限 {2} DPPM' -f $result.Lower, $result.Upper, $one
        $u.DppmVerdicts.Text = if ([string]::IsNullOrWhiteSpace($target)) { '未填目标，不作达标判定。' } else {
            '按点估计：{0}    按单侧上限：{1}' -f $result.PointVerdict, $result.ConfidenceVerdict
        }
        if ($result.Upper -gt 1000000 -or $result.UpperOne -gt 1000000) {
            $u.DppmModelWarning.Text = '超过 1,000,000 DPPM 的上限来自泊松模型，未截断。'
        }
        $u.DppmAddToBatch.IsEnabled = $true
        # 只映射指标条的短文案和图标；上方仍显示原始的两项判定。
        if ($result.PointVerdict -eq '未达标') {
            $u.DppmVerdictValue.Text = '超标'
            Set-DppmVerdictPill 'Fail'
        } elseif ($result.ConfidenceVerdict -eq '有把握达标') {
            $u.DppmVerdictValue.Text = '合格'
            Set-DppmVerdictPill 'Pass'
        } elseif ($null -ne $result.ConfidenceVerdict) {
            $u.DppmVerdictValue.Text = $result.ConfidenceVerdict
            Set-DppmVerdictPill 'Warn'
        }
    } catch {
        if ($u.DppmRateValue) { $u.DppmRateValue.Text = '—' }
        if ($u.DppmValue) { $u.DppmValue.Text = '—' }
        if ($u.DppmUpperValue) { $u.DppmUpperValue.Text = '—' }
        if ($u.DppmVerdictValue) { $u.DppmVerdictValue.Text = '—' }
        Set-DppmVerdictPill 'None'
        $u.DppmBatchError.Text = $_.Exception.Message
    }
}

function Update-DppmSampling {
    if ($script:Dppm.FillingExample) { return }
    $u = $script:Ui
    $u.DppmSample.Text = '—'; $u.DppmSampleError.Text = ''
    if ($u.DppmSampleCountValue) { $u.DppmSampleCountValue.Text = '—' }
    if ($u.DppmSampleTargetValue) { $u.DppmSampleTargetValue.Text = if ($u.DppmTarget.Text.Trim()) { $u.DppmTarget.Text.Trim() } else { '—' } }
    $hasTarget = -not [string]::IsNullOrWhiteSpace($u.DppmTarget.Text)
    if ($u.DppmZeroPromptText) { $u.DppmZeroPromptText.Visibility = if ($hasTarget) { 'Collapsed' } else { 'Visible' } }
    # 普通说明留在 DppmSampleInfo，异常只写 DppmSampleError：抽样卡内不会出现两条重复错误。
    if ($u.DppmSampleInfo) { $u.DppmSampleInfo.Text = '' }
    try {
        $confidence = ConvertFrom-DppmPercent $u.DppmConfidence.Text
        if (-not $hasTarget) {
            $u.DppmSample.Text = '请填写抽样目标'
            if ($u.DppmSampleInfo) { $u.DppmSampleInfo.Text = '填写目标 DPPM 后计算零不良抽样数。' }
            return
        }
        $count = Get-DppmZeroSample -Target $u.DppmTarget.Text -Confidence $confidence
        $u.DppmSample.Text = '最少 {0:N0} 件' -f $count
        if ($u.DppmSampleCountValue) { $u.DppmSampleCountValue.Text = '≥ {0:N0} 件' -f $count }
        if ($u.DppmSampleInfo) { $u.DppmSampleInfo.Text = '在此样本量中观察到 0 件不良时，单侧上限不高于目标。' }
    } catch {
        # 抽样校验失败：清除旧抽样值，错误只在抽样卡显示一次。
        $u.DppmSample.Text = '—'
        if ($u.DppmSampleCountValue) { $u.DppmSampleCountValue.Text = '—' }
        if ($u.DppmSampleInfo) { $u.DppmSampleInfo.Text = '' }
        $u.DppmSampleError.Text = $_.Exception.Message
    }
}

function Update-DppmDisplayedMetrics {
    $u = $script:Ui
    # 批次计数只由 DppmRecordCount 的 XAML 绑定驱动（Items.Count + StringFormat），这里不再直接写 Text。
    if ($u.DppmRateValue -and $u.DppmRateValue.Text -eq '') { $u.DppmRateValue.Text = '—' }
}

function Set-DppmSelectedRows([bool]$Selected) {
    foreach ($row in $script:Dppm.Rows) { $row.Selected = $Selected }
    $script:Ui.DppmGrid.Items.Refresh()
    Update-DppmSelectionState
}

function Update-DppmSelectionState {
    $u = $script:Ui
    $selected = @($script:Dppm.Rows | Where-Object { $_.Selected }).Count
    # 删除只作用于勾选记录；全选框的 IsEnabled 由 XAML 的 HasItems 绑定维护，这里只同步 IsChecked。
    if ($u.DppmRemoveRow) { $u.DppmRemoveRow.IsEnabled = $selected -gt 0 }
    if ($u.DppmSelectAll) { $u.DppmSelectAll.IsChecked = ($script:Dppm.Rows.Count -gt 0 -and $selected -eq $script:Dppm.Rows.Count) }
}

function Remove-DppmRows($Rows, [switch]$ClearAll) {
    if (-not (Complete-DppmEdit)) { return }
    if ($ClearAll) {
        $count = $script:Dppm.Rows.Count
        if ($count -eq 0) { return }
        $message = "确定清除表中全部 $count 条批次记录吗？包括未勾选的记录。此操作不会立即修改 Excel 文件。"
        if ([System.Windows.MessageBox]::Show($script:Window, $message, '全部清除', 'YesNo', 'Warning', 'No') -ne 'Yes') { return }
        $script:Dppm.Rows.Clear()
    } else {
        foreach ($row in @($Rows)) { [void]$script:Dppm.Rows.Remove($row) }
    }
    Update-DppmDisplayedMetrics
    Update-DppmSelectionState
    Set-DppmDirty $true
    Update-DppmSummary
}

function Begin-DppmRowEdit($Row) {
    if ($null -eq $Row) { return }
    $grid = $script:Ui.DppmGrid
    $column = @($grid.Columns | Where-Object { -not $_.IsReadOnly } | Select-Object -First 1)[0]
    if ($null -eq $column) { return }
    $grid.SelectedItem = $Row
    $grid.ScrollIntoView($Row, $column)
    $grid.CurrentCell = [System.Windows.Controls.DataGridCellInfo]::new($Row, $column)
    [void]$grid.BeginEdit()
}

function Begin-DppmCellEdit($Cell) {
    if ($null -eq $Cell -or $Cell.IsReadOnly) { return $false }
    $grid = $script:Ui.DppmGrid
    $grid.CurrentCell = [System.Windows.Controls.DataGridCellInfo]::new($Cell.DataContext, $Cell.Column)
    [void]$grid.BeginEdit()
    return $true
}

function Test-DppmEditKey([System.Windows.Input.Key]$Key) { return ($Key -eq [System.Windows.Input.Key]::F2) }

function Invoke-DppmRowAction([string]$Action, $Row) {
    if ($Action -eq 'DppmRowEdit') { Begin-DppmRowEdit $Row }
    elseif ($Action -eq 'DppmRowDelete') { Remove-DppmRows @($Row) }
}

function Set-DppmExample {
    $u = $script:Ui
    $script:Dppm.FillingExample = $true
    try {
        $u.DppmTotal.Text = '301566'; $u.DppmDefective.Text = '48'
        $u.DppmTarget.Text = '500'; $u.DppmConfidence.Text = '60'
    } finally { $script:Dppm.FillingExample = $false }
    Update-DppmCalculator; Update-DppmSampling; Update-DppmConfidencePresets
}

function Set-DppmConfidencePreset([int]$Percent) {
    if ($Percent -notin @(60, 90, 95, 99)) { return }
    $script:Ui.DppmConfidence.Text = [string]$Percent
    Update-DppmConfidencePresets
}

function Update-DppmRecordRow($Row, $Confidence) {
    if (-not $Row.PSObject.Properties['Selected']) { Add-Member -InputObject $Row -NotePropertyName Selected -NotePropertyValue $false }
    $Row.Rate = $null; $Row.Dppm = $null; $Row.UpperOne = $null; $Row.PointVerdict = $null
    $errorText = $null; $state = 'None'; $verdictText = '—'
    try {
        if (-not [string]::IsNullOrWhiteSpace($Row.Date)) {
            $date = [datetime]::MinValue
            if (-not [datetime]::TryParseExact($Row.Date.Trim(), 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$date) -or $date.Year -lt 1900) {
                throw '日期须为 yyyy-MM-dd，且不能早于 1900-01-01。'
            }
        }
        if ($null -ne $Confidence) {
            $result = Invoke-DppmBatchInput $Row.Total $Row.Defective $Confidence $Row.Target -OneSidedOnly
            $Row.Rate = $result.Rate; $Row.Dppm = $result.Dppm; $Row.UpperOne = $result.UpperOne; $Row.PointVerdict = $result.PointVerdict
            switch ($Row.PointVerdict) {
                '达标' { $state = 'Pass'; $verdictText = '合格' }
                '未达标' { $state = 'Fail'; $verdictText = '超标' }
            }
        }
    } catch { $errorText = $_.Exception.Message }
    # Workbook rows do not include UI-only properties. Augment the same object, not a view copy.
    if (-not $Row.PSObject.Properties['Error']) {
        Add-Member -InputObject $Row -NotePropertyName Error -NotePropertyValue $errorText
    } else {
        $Row.Error = $errorText
    }
    if (-not $Row.PSObject.Properties['VerdictState']) {
        Add-Member -InputObject $Row -NotePropertyMembers @{ VerdictState = $state; VerdictText = $verdictText }
    } else {
        $Row.VerdictState = $state; $Row.VerdictText = $verdictText
    }
}

function Get-DppmRecordSummary($Rows, $Confidence) {
    $summary = @{ Total = 0L; Defective = 0L; Dppm = $null; Rate = $null; UpperOne = $null; PassRate = $null
        Batches = 0; Rated = 0; Passed = 0; Error = ''; ModelWarning = $false }
    $index = 0; $rated = 0; $passed = 0
    foreach ($row in $Rows) {
        $index++
        if ($row.Error) { $summary.Error = "第 $index 批：$($row.Error)"; return $summary }
        $summary.Total += [long][decimal]$row.Total
        $summary.Defective += [long][decimal]$row.Defective
        if ($row.PointVerdict -in @('达标', '未达标')) { $rated++ }
        if ($row.PointVerdict -eq '达标') { $passed++ }
        if ($row.UpperOne -gt 1000000) { $summary.ModelWarning = $true }
    }
    if ($index -eq 0) { return $summary }
    $summary.Batches = $index; $summary.Rated = $rated; $summary.Passed = $passed
    if ($rated -gt 0) { $summary.PassRate = $passed / [double]$rated }
    # 累计不良率与整体 DPPM 都用总不良数 ÷ 总检验数；达标率分母是已判定批次。
    $summary.Rate = $summary.Defective / [double]$summary.Total
    $summary.Dppm = $summary.Rate * 1000000.0
    if ($summary.Total -le 1000000000000L) {
        try {
            $summary.UpperOne = (Get-DppmBatch -Total $summary.Total -Defective $summary.Defective -Confidence $Confidence -OneSidedOnly).UpperOne
            if ($summary.UpperOne -gt 1000000) { $summary.ModelWarning = $true }
        } catch { $summary.Error = '无法计算累计单侧上限：' + $_.Exception.Message }
    }
    return $summary
}

function Reset-DppmSummarySegments {
    $u = $script:Ui
    foreach ($name in @('DppmSummaryBatches', 'DppmSummaryTotal', 'DppmSummaryDefective', 'DppmSummaryRate',
            'DppmSummaryDppm', 'DppmSummaryUpper', 'DppmSummaryPass')) {
        if ($u[$name]) { $u[$name].Text = '—' }
    }
    foreach ($metric in @($u.DppmSummaryRate, $u.DppmSummaryDppm, $u.DppmSummaryUpper)) { $metric.ToolTip = $null }
    $u.DppmSummary.Text = '累计汇总：—'
}

function Update-DppmSummary {
    $d = $script:Dppm; $u = $script:Ui
    if ($d.ConfidenceError) {
        $d.Summary = $null
        Reset-DppmSummarySegments
        $u.DppmRecordMessage.Text = $d.ConfidenceError
        Set-DynamicForeground $u.DppmRecordMessage 'Brush.Red'
        return
    }
    $d.Summary = Get-DppmRecordSummary $d.Rows $d.Confidence
    Show-DppmSummary
}

function Show-DppmSummary {
    $d = $script:Dppm; $u = $script:Ui
    $s = $d.Summary
    $u.DppmRecordMessage.Text = $s.Error
    Set-DynamicForeground $u.DppmRecordMessage $(if ($s.Error) { 'Brush.Red' } else { 'Brush.TextMuted' })
    if ($s.Error -or $d.Rows.Count -eq 0) { Reset-DppmSummarySegments; return }
    $upper = if ($null -eq $s.UpperOne) { '—（超过 10¹²）' } else { '{0:N1}' -f $s.UpperOne }
    $rate = '{0:0.0000%}' -f $s.Rate
    $dppm = '{0:N2}' -f $s.Dppm
    $pass = if ($null -eq $s.PassRate) { '—（无已判定批次）' } else { '{0:0.0%}（{1}/{2}）' -f $s.PassRate, $s.Passed, $s.Rated }
    if ($u.DppmSummaryBatches) { $u.DppmSummaryBatches.Text = '{0:N0} 个批次' -f $s.Batches }
    if ($u.DppmSummaryTotal) { $u.DppmSummaryTotal.Text = '{0:N0}' -f $s.Total }
    if ($u.DppmSummaryDefective) { $u.DppmSummaryDefective.Text = '{0:N0}' -f $s.Defective }
    $u.DppmSummaryRate.Text = $rate
    $u.DppmSummaryRate.ToolTip = '{0:0.####################%}' -f $s.Rate
    $u.DppmSummaryDppm.Text = $dppm
    $u.DppmSummaryDppm.ToolTip = '{0:R}' -f $s.Dppm
    $u.DppmSummaryUpper.Text = $upper
    $u.DppmSummaryUpper.ToolTip = if ($null -ne $s.UpperOne) { '{0:R}' -f $s.UpperOne } else { $upper }
    if ($u.DppmSummaryPass) { $u.DppmSummaryPass.Text = $pass }
    $u.DppmSummary.Text = '累计汇总：{0:N0} 个批次    合计 {1:N0} 件 / 不良 {2:N0} 件    累计不良率 {3}    整体 DPPM {4}    单侧上限 {5}    批次达标率 {6}' -f
        $s.Batches, $s.Total, $s.Defective, $rate, $dppm, $upper, $pass
    if ($s.ModelWarning) { $u.DppmRecordMessage.Text = '超过 1,000,000 DPPM 的上限来自泊松模型，未截断。' }
}

# 文件状态独立一行：绑定路径和未保存标记都在这里拼，长路径由界面省略并用提示显示全量。
function Get-DppmFileStatusText {
    $d = $script:Dppm
    $text = if ($d.Path) { $d.Path } else { '尚未选定保存文件' }
    if ($d.Dirty) { $text += ' · 未保存' }
    return $text
}

function Update-DppmFileStatus {
    $file = $script:Ui.DppmFile
    if ($file) { $file.Text = Get-DppmFileStatusText }
}

function Set-DppmDirty([bool]$Dirty) {
    $d = $script:Dppm; $u = $script:Ui
    $d.Dirty = $Dirty
    Update-DppmFileStatus
    $u.DppmFileMessage.Text = ''
}

function Complete-DppmEdit {
    $grid = $script:Ui.DppmGrid
    return ($grid.CommitEdit([System.Windows.Controls.DataGridEditingUnit]::Cell, $true) -and
            $grid.CommitEdit([System.Windows.Controls.DataGridEditingUnit]::Row, $true))
}

function Select-DppmWorkbookPath([bool]$Save, [switch]$SaveAs) {
    if ($Save) {
        $dialog = [Microsoft.Win32.SaveFileDialog]::new()
        $dialog.Title = if ($SaveAs) { '另存为' } else { '保存批次记录（新建文件）' }
        $dialog.OverwritePrompt = $false # Write-DppmWorkbook uses File.Move, never overwrites for an unbound path.
    } else {
        $dialog = [Microsoft.Win32.OpenFileDialog]::new()
        $dialog.Title = '打开批次文件'
    }
    $dialog.Filter = 'Excel 工作簿 (*.xlsx)|*.xlsx'
    $dialog.DefaultExt = '.xlsx'; $dialog.AddExtension = $true
    if ($dialog.ShowDialog($script:Window)) {
        if ([IO.Path]::GetExtension($dialog.FileName) -ine '.xlsx') { throw '请选择扩展名为 .xlsx 的文件。' }
        return $dialog.FileName
    }
}

function Confirm-DppmDiscard {
    return ([System.Windows.MessageBox]::Show($script:Window, '当前批次记录有未保存的修改。打开文件将替换当前记录，是否继续？', '打开批次文件', 'YesNo', 'Warning', 'No') -eq 'Yes')
}

function Update-DppmRecordConfidence {
    $d = $script:Dppm; $box = $script:Ui.DppmBatchConfidence
    if ($d.ConfidenceText -ceq $box.Text) { return }
    $d.ConfidenceText = $box.Text
    $d.Confidence = $null; $d.ConfidenceError = ''
    try { $d.Confidence = ConvertFrom-DppmPercent $box.Text } catch { $d.ConfidenceError = $_.Exception.Message }
    foreach ($row in $d.Rows) { Update-DppmRecordRow $row $d.Confidence }
    $script:Ui.DppmGrid.Items.Refresh()
    Set-DppmDirty $true; Update-DppmSummary
}

function Open-DppmRecords {
    $d = $script:Dppm; $u = $script:Ui
    try {
        if (-not (Complete-DppmEdit)) { throw '请先提交当前单元格。' }
        Update-DppmRecordConfidence
        if ($d.Dirty -and -not (Confirm-DppmDiscard)) { return }
        $path = Select-DppmWorkbookPath $false
        if (-not $path) { return }
        Ensure-ModuleLoaded @('DppmWorkbook')
        $book = Read-DppmWorkbook -Path $path
        $confidence = Get-DppmConfidenceRatio $book.Confidence
        foreach ($row in $book.Rows) { Update-DppmRecordRow $row $confidence }
        $summary = Get-DppmRecordSummary $book.Rows $confidence
        if ($summary.Error) { throw $summary.Error }
        $d.Confidence = $confidence; $d.ConfidenceError = ''
        $d.ConfidenceText = ($confidence * 100d).ToString('0.##########################', [Globalization.CultureInfo]::InvariantCulture)
        $d.Rows = $book.Rows; $d.Summary = $summary
        $d.Path = if ($book.IsOwned) { $path } else { '' }
        $u.DppmBatchConfidence.Text = $d.ConfidenceText
        $u.DppmGrid.ItemsSource = $d.Rows
        Show-DppmSummary
        Update-DppmDisplayedMetrics; Update-DppmSelectionState
        Set-DppmDirty (-not $book.IsOwned)
        $u.DppmFileMessage.Text = if ($book.IsOwned) { '已加载专用工作簿。' } else { '已导入外部工作簿；保存时请选择新文件。' }
        Set-DynamicForeground $u.DppmFileMessage 'Brush.TextMuted'
    } catch {
        Set-DynamicForeground $u.DppmFileMessage 'Brush.Red'
        $u.DppmFileMessage.Text = '无法加载批次记录，请检查文件：' + $_.Exception.Message
    }
}

function Save-DppmRecords([switch]$SaveAs) {
    $d = $script:Dppm; $u = $script:Ui
    try {
        if (-not (Complete-DppmEdit)) { throw '请先提交当前单元格。' }
        Update-DppmRecordConfidence
        if ($d.ConfidenceError -or $d.Summary.Error) { throw '请先修正表格下方提示中的输入。' }
        $replace = [bool]$d.Path -and -not $SaveAs
        $path = if ($replace) { $d.Path } else { Select-DppmWorkbookPath $true -SaveAs:$SaveAs }
        if (-not $path) { return }
        Ensure-ModuleLoaded @('DppmWorkbook')
        Write-DppmWorkbook -Path $path -Confidence $d.Confidence -Rows $d.Rows -Summary $d.Summary -Replace:$replace
        $d.Path = $path
        Set-DppmDirty $false
        Set-DynamicForeground $u.DppmFileMessage 'Brush.TextMuted'
        $u.DppmFileMessage.Text = '已保存批次记录。'
    } catch {
        Set-DynamicForeground $u.DppmFileMessage 'Brush.Red'
        $u.DppmFileMessage.Text = '无法保存批次记录：' + $_.Exception.Message
    }
}

function Add-DppmRecord {
    $d = $script:Dppm; $u = $script:Ui; $grid = $u.DppmGrid
    if (-not $u.DppmAddToBatch.IsEnabled) { return }
    if (-not (Complete-DppmEdit)) {
        $u.DppmBatchError.Text = '请先提交当前表格编辑。'
        return
    }
    Update-DppmRecordConfidence
    if ($d.ConfidenceError) {
        $u.DppmBatchError.Text = '请先修正下方的全表置信水平。'
        return
    }
    $row = [pscustomobject]@{
        Date = ''; Lot = ''; Product = ''
        Total = $u.DppmTotal.Text.Trim()
        Defective = $u.DppmDefective.Text.Trim()
        Target = $u.DppmTarget.Text.Trim()
        Rate = $null; Dppm = $null; UpperOne = $null; PointVerdict = $null
        Selected = $false
    }
    Update-DppmRecordRow $row $d.Confidence
    if ($row.Error) { $u.DppmBatchError.Text = $row.Error; return }
    $d.Rows.Add($row)
    $grid.SelectedItem = $row; $grid.ScrollIntoView($row)
    Set-DppmDirty $true; Update-DppmSummary; Update-DppmDisplayedMetrics; Update-DppmSelectionState
    $u.DppmBatchError.Text = ''
}

function Initialize-Dppm {
    $u = $script:Ui; $grid = $u.DppmGrid
    $script:Dppm = @{
        Rows = [System.Collections.ObjectModel.ObservableCollection[object]]::new(); Path = ''; Dirty = $false
        Confidence = 0.95d; ConfidenceText = '95'; ConfidenceError = ''; FillingExample = $false; Summary = $null
    }
    $grid.ItemsSource = $script:Dppm.Rows
    foreach ($c in @($u.DppmTotal, $u.DppmDefective)) { $c.Add_TextChanged({ Update-DppmCalculator }) }
    foreach ($c in @($u.DppmTarget, $u.DppmConfidence)) { $c.Add_TextChanged({ Update-DppmCalculator; Update-DppmSampling }) }
    $u.DppmConfidence.Add_TextChanged({ Update-DppmConfidencePresets })
    foreach ($preset in @(60, 90, 95, 99)) {
        $button = $u[('DppmConfidencePreset' + $preset)]
        if ($button) {
            $value = $preset
            $handler = { Set-DppmConfidencePreset $value }.GetNewClosure()
            $button.Add_Click($handler)
        }
    }
    $u.DppmExample.Add_Click({ Set-DppmExample })
    $u.DppmLoad.Add_Click({ Open-DppmRecords }); $u.DppmSave.Add_Click({ Save-DppmRecords })
    $u.DppmSaveAs.Add_Click({ Save-DppmRecords -SaveAs })
    $u.DppmAddToBatch.Add_Click({ Add-DppmRecord })
    $u.DppmClearAll.Add_Click({ Remove-DppmRows -ClearAll })
    # 删除选中只作用于勾选记录，没有勾选时不回退到高亮行。
    $u.DppmRemoveRow.Add_Click({
        $selected = @($script:Dppm.Rows | Where-Object { $_.Selected })
        if ($selected.Count) { Remove-DppmRows $selected }
    })
    if ($u.DppmSelectAll) { $u.DppmSelectAll.Add_Click({ param($s, $e) Set-DppmSelectedRows ([bool]$s.IsChecked) }) }
    $grid.Add_SelectionChanged({ Update-DppmSelectionState })
    $grid.AddHandler([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent, [System.Windows.RoutedEventHandler] {
        param($s, $e)
        if ($e.OriginalSource -is [System.Windows.Controls.CheckBox]) { Update-DppmSelectionState }
    }, $true)
    # F2 只在可编辑单元格进入编辑；只读列不响应。
    $grid.Add_PreviewKeyDown({ param($s, $e) if ((Test-DppmEditKey $e.Key) -and (Invoke-DppmEditKey)) { $e.Handled = $true } })
    $grid.Add_MouseDoubleClick({
        param($s, $e)
        $source = $e.OriginalSource
        while ($source -and -not ($source -is [System.Windows.Controls.DataGridCell])) { $source = [System.Windows.Media.VisualTreeHelper]::GetParent($source) }
        if ($source -is [System.Windows.Controls.DataGridCell] -and -not $source.IsReadOnly) {
            if (Begin-DppmCellEdit $source) { $e.Handled = $true }
        }
    })
    $grid.AddHandler([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent, [System.Windows.RoutedEventHandler] {
        param($s, $e)
        $button = $e.OriginalSource
        while ($button -and -not ($button -is [System.Windows.Controls.Button])) { $button = [System.Windows.Media.VisualTreeHelper]::GetParent($button) }
        if (-not ($button -is [System.Windows.Controls.Button])) { return }
        $row = $button.Tag
        if ($null -eq $row) { return }
        if ([string]$button.Name -in @('DppmRowEdit', 'DppmRowDelete')) {
            Invoke-DppmRowAction ([string]$button.Name) $row
            $e.Handled = $true
        }
    }, $true)
    $grid.Add_CellEditEnding({
        param($s, $e)
        if ($e.EditAction -ne 'Commit') { return }
        $row = $e.Row.Item
        $binding = $e.EditingElement.GetBindingExpression([System.Windows.Controls.TextBox]::TextProperty)
        $prop = $binding.ParentBinding.Path.Path
        if ([string]$row.$prop -ceq $e.EditingElement.Text) { return }
        $binding.UpdateSource()
        Update-DppmRecordRow $row $script:Dppm.Confidence
        # PSCustomObject doesn't notify WPF. Refresh the realized derived cells of this row only.
        foreach ($column in $s.Columns) {
            if (-not $column.IsReadOnly) { continue }
            Update-DppmBoundTargets $column.GetCellContent($e.Row)
        }
        $rowToolTip = $e.Row.GetBindingExpression([System.Windows.FrameworkElement]::ToolTipProperty)
        if ($rowToolTip) { $rowToolTip.UpdateTarget() }
        Set-DppmDirty $true; Update-DppmSummary
    })
    $u.DppmBatchConfidence.Add_LostKeyboardFocus({ Update-DppmRecordConfidence })
    $u.DppmBatchConfidence.Add_PreviewKeyDown({
        param($s, $e)
        if ($e.Key -eq 'Enter') { Update-DppmRecordConfidence; $e.Handled = $true }
    })
    Set-DppmDirty $false; Update-DppmSummary; Update-DppmDisplayedMetrics; Update-DppmSelectionState
    Update-DppmCalculator; Update-DppmSampling; Update-DppmConfidencePresets
}

# ------------------------------ Bake 取样 ------------------------------
function Set-BakeMode([string]$Mode) {
    if ($Mode -notin @('Stage', 'Fixed')) { $Mode = 'Stage' }
    Ensure-PageLoaded 'Bake'
    $script:Bake.Mode = $Mode
    $script:Ui.BakeStagePanel.Visibility = $(if ($Mode -eq 'Stage') { 'Visible' } else { 'Collapsed' })
    $script:Ui.BakeFixedPanel.Visibility = $(if ($Mode -eq 'Fixed') { 'Visible' } else { 'Collapsed' })
    $script:Ui.BakeTabStage.IsChecked = ($Mode -eq 'Stage')
    $script:Ui.BakeTabFixed.IsChecked = ($Mode -eq 'Fixed')
    Update-Bake
}
function Update-Bake {
    if (-not $script:PagesLoaded['Bake']) { return }
    $b = $script:Bake
    if (-not $b -or $b.Loading) { return }
    $u = $script:Ui
    foreach ($x in @($u.BakePrevTemp, $u.BakePrevDuration, $u.BakePrevUnit)) { $x.IsEnabled = [bool]$u.BakePrevOn.IsChecked }
    $tempSel = Get-ComboText $u.BakeFixedTemp
    $condSel = Get-ComboText $u.BakeFixedCondition
    $custom = ($condSel -eq '自定义时长' -or $tempSel -eq '自定义')
    $u.BakeHours.IsEnabled = $custom; $u.BakeMinutes.IsEnabled = $custom
    $u.BakeCustomTemp.IsEnabled = ($tempSel -eq '自定义')
    $b.Result = $null; $u.BakeSave.IsEnabled = $false
    $u.BakeDetails.Text = ''; $u.BakeWarningPanel.Visibility = 'Collapsed'; $u.BakeWarning.Text = ''
    Set-DynamicForeground $u.BakePreview 'Brush.Accent'
    $u.BakeGuide.Text = $(if (-not $u.BakeSample.Text.Trim()) { '请先在左侧填写「样品 / 批次」后保存提醒' } else { '' })
    try {
        $dt = Get-DateTimeFromInputs $u.BakePutDate $u.BakePutTime
        $put = [datetimeoffset]$dt
        if ($b.Mode -eq 'Stage') {
            $temp = ConvertFrom-BakeNumber $u.BakeStageTemp.Text '本次烘烤温度'
            $ea = ConvertFrom-BakeNumber $u.BakeEa.Text '活化能 Ea'
            $target = @{ tempC = (ConvertFrom-BakeNumber $u.BakeTargetTemp.Text '目标温度'); duration = (ConvertFrom-BakeNumber $u.BakeTargetDuration.Text '目标时长'); unit = (Get-ComboText $u.BakeTargetUnit) }
            $previous = $null
            if ($u.BakePrevOn.IsChecked) {
                $previous = @{ tempC = (ConvertFrom-BakeNumber $u.BakePrevTemp.Text '上次温度'); duration = (ConvertFrom-BakeNumber $u.BakePrevDuration.Text '上次时长'); unit = (Get-ComboText $u.BakePrevUnit) }
            }
            $calc = Get-BakeStage $target $previous $temp $ea
            $label = ('按 {0:g} °C 折算：目标 {1:0.###} 分钟，已完成 {2:0.###} 分钟' -f $temp, $calc.Total, $calc.Credited)
            if ($calc.Remaining -le 0) { throw '累计目标已达到，无须再 Bake。' }
            $rounded = [math]::Ceiling($calc.Remaining)
            if ($rounded -gt [int]::MaxValue) { throw '剩余时长超出提醒范围。' }
            $minutes = [int]$rounded
            $data = @{ sample = $u.BakeSample.Text.Trim(); putIn = $put.ToString('o'); tempC = $temp; condition = '累计条件换算'; minutes = $minutes; label = $label; stage = @{ target = $target; previous = $previous; ea = $ea } }
        } else {
            if ($tempSel -eq '自定义') { $temp = ConvertFrom-BakeNumber $u.BakeCustomTemp.Text '烘烤温度' }
            else { $temp = [int]($tempSel.Replace('°C', '')) }
            if ($custom) {
                $duration = ConvertTo-BakeDuration $u.BakeHours.Text $u.BakeMinutes.Text
                if (-not $duration.Ok) { throw $duration.Error }
                $minutes = $duration.Minutes; $label = '自定义时长'
            } else {
                $preset = Find-BakePreset $script:Presets $temp $condSel
                if (-not $preset) { throw '请选择有效预设。' }
                $minutes = [int]$preset.minutes; $label = "表值 $($preset.label)（$($preset.decimalHours) h）"
            }
            $data = @{ sample = $u.BakeSample.Text.Trim(); putIn = $put.ToString('o'); tempC = $temp; condition = $condSel; minutes = $minutes; label = $label }
        }
        $due = Get-BakeDue $put $minutes
        $b.Result = @{ Bake = $data; Due = $due }
        $u.BakePreview.Text = $due.ToString('yyyy-MM-dd HH:mm') + '（' + (Get-WeekdayCn $due) + '）'
        $u.BakeDetails.Text = '本次需烘烤 ' + (Format-WbDuration ($minutes * 60.0)) + "`r`n" + $label
        if ($due.DayOfWeek -in @([DayOfWeek]::Saturday, [DayOfWeek]::Sunday) -or $due.TimeOfDay -ge [TimeSpan]::FromHours(21) -or $due.TimeOfDay -lt [TimeSpan]::FromMinutes(510)) {
            $u.BakeWarning.Text = '预计取样时间在非工作时段（21:00–次日 08:30 或周末）。'
            $u.BakeWarningPanel.Visibility = 'Visible'
        }
        $u.BakeSave.IsEnabled = [bool]$data.sample
    } catch {
        $u.BakePreview.Text = $_.Exception.Message
        Set-DynamicForeground $u.BakePreview 'Brush.Red'
    }
}
function Load-Bake($Task) {
    Ensure-PageLoaded 'Bake'
    $b = $script:Bake; $u = $script:Ui
    $b.Loading = $true; $b.Task = $Task
    $u.BakeSave.Content = $(if ($Task) { '更新提醒' } else { '保存提醒' })
    $u.BakeHeading.Text = $(if ($Task) { '编辑已存提醒' } else { '预计取样' })
    $u.BakeView.IsEnabled = [bool]$Task
    $data = $(if ($Task) { $Task.bake } else { $null })
    $stage = $(if ($data) { $data.stage } else { $null })
    $u.BakeSample.Text = $(if ($data) { [string]$data.sample } else { '' })
    $put = $(if ($data) { ([datetimeoffset]::Parse([string]$data.putIn)).LocalDateTime } else { [datetime]::Now })
    $u.BakePutDate.SelectedDate = $put.Date
    $u.BakePutTime.Text = $put.ToString('HH:mm')
    $u.BakeStageTemp.Text = $(if ($stage) { [string]$data.tempC } else { '125' })
    $u.BakeEa.Text = $(if ($stage) { [string]$stage.ea } else { '1.0' })
    $u.BakePrevOn.IsChecked = [bool]($stage -and $stage.previous)
    foreach ($key in 'Target', 'Prev') {
        $saved = $(if ($key -eq 'Target') { $stage.target } else { $stage.previous })
        $tempBox = $u[('Bake' + $key + 'Temp')]; $durBox = $u[('Bake' + $key + 'Duration')]; $unitBox = $u[('Bake' + $key + 'Unit')]
        $tempBox.Text = $(if ($saved) { [string]$saved.tempC } elseif ($key -eq 'Target') { '40' } else { '125' })
        $durBox.Text = $(if ($saved) { [string]$saved.duration } elseif ($key -eq 'Target') { '1' } else { '' })
        [void](Select-ComboText $unitBox $(if ($saved) { [string]$saved.unit } elseif ($key -eq 'Target') { '年' } else { '小时' }))
    }
    $tc = $(if ($data) { [double]$data.tempC } else { 125 })
    [void](Select-ComboText $u.BakeFixedTemp $(if ($tc -eq 125) { '125°C' } elseif ($tc -eq 100) { '100°C' } else { '自定义' }))
    $u.BakeCustomTemp.Text = [string]$tc
    $u.BakeHours.Text = $(if ($data) { [string][int][math]::Floor($data.minutes / 60) } else { '0' })
    $u.BakeMinutes.Text = $(if ($data) { [string]([int]$data.minutes % 60) } else { '0' })
    $condition = $(if ($data) { [string]$data.condition } else { '' })
    if (-not (Select-ComboText $u.BakeFixedCondition $condition)) { [void](Select-ComboText $u.BakeFixedCondition '自定义时长') }
    $b.Loading = $false
    Set-BakeMode $(if ($data -and -not $stage) { 'Fixed' } else { 'Stage' })
}
function Save-BakeReminder($Task, $Bake, [datetimeoffset]$Due) {
    $isNew = ($null -eq $Task)
    $before = $script:State.tasks
    if ($isNew) {
        $t = New-WbTask -Title ('取样：' + $Bake.sample) -Due $Due -Kind 'Bake' -Bake $Bake
        $script:State.tasks = @($script:State.tasks) + @($t)
    } else {
        $original = @{ title = $Task.title; bake = $Task.bake; due = $Task.due }
        $Task.title = '取样：' + $Bake.sample; $Task.bake = $Bake; $Task.due = $Due.ToString('o')
    }
    try { Save-CurrentState }
    catch {
        if ($isNew) { $script:State.tasks = $before }
        else { foreach ($key in $original.Keys) { $Task[$key] = $original[$key] } }
        [void][System.Windows.MessageBox]::Show($script:Window, ('提醒保存失败：' + $_.Exception.Message), '个人工作台')
        return $null
    }
    if ($Due -le [datetimeoffset]::Now) { [void][System.Windows.MessageBox]::Show('取样时间已过，该待办已列入逾期。', '个人工作台') }
    if ($isNew) {
        Set-TodoFilter 'All'
        Select-TodoRow $t
        Request-TaskUiRefresh -Pages @('Overview')
    } else { Request-TaskUiRefresh }
    if ($isNew) { return $t }
    return $Task
}
function Initialize-Bake {
    $u = $script:Ui
    foreach ($name in @($script:Presets | ForEach-Object { $_.condition } | Select-Object -Unique)) { [void]$u.BakeFixedCondition.Items.Add($name) }
    [void]$u.BakeFixedCondition.Items.Add('自定义时长')
    $u.BakeFixedCondition.SelectedIndex = 0
    [void](Select-ComboText $u.BakeTargetUnit '年')
    [void](Select-ComboText $u.BakePrevUnit '小时')
    [void](Select-ComboText $u.BakeFixedTemp '125°C')
    foreach ($c in @($u.BakeSample, $u.BakeStageTemp, $u.BakeEa, $u.BakeTargetTemp, $u.BakeTargetDuration, $u.BakePrevTemp, $u.BakePrevDuration, $u.BakeCustomTemp, $u.BakeHours, $u.BakeMinutes, $u.BakePutTime)) {
        $c.Add_TextChanged({ Update-Bake })
    }
    $u.BakePutDate.Add_SelectedDateChanged({ Update-Bake })
    foreach ($c in @($u.BakeTargetUnit, $u.BakePrevUnit, $u.BakeFixedTemp, $u.BakeFixedCondition)) { $c.Add_SelectionChanged({ Update-Bake }) }
    $u.BakePrevOn.Add_Checked({ Update-Bake }); $u.BakePrevOn.Add_Unchecked({ Update-Bake })
    $u.BakeTabStage.Add_Checked({ if (-not $script:Navigating) { Set-BakeMode 'Stage' } })
    $u.BakeTabFixed.Add_Checked({ if (-not $script:Navigating) { Set-BakeMode 'Fixed' } })
    $u.BakeNow.Add_Click({
            $now = [datetime]::Now
            $script:Ui.BakePutDate.SelectedDate = $now.Date
            $script:Ui.BakePutTime.Text = $now.ToString('HH:mm')
        })
    $u.BakeSave.Add_Click({
            $b = $script:Bake
            if ($b.Result) {
                $saved = Save-BakeReminder $b.Task $b.Result.Bake $b.Result.Due
                if ($saved) { Load-Bake $saved; $script:Ui.BakeHeading.Text = '提醒已保存' }
            }
        })
    $u.BakeNew.Add_Click({ Load-Bake $null })
    $u.BakeView.Add_Click({ if ($script:Bake.Task) { Show-BoundTodo $script:Bake.Task } })
}

# ------------------------------ NAND 计时 ------------------------------
$script:NandChainCode = @'
param($AppDir, $ChainId, $Segments, $MainJson, $Estimates, $ExternalWait, $NowIso, $PlanRoot, $ManualJson = $false)
$ErrorActionPreference = 'Stop'
. (Join-Path $AppDir 'NandParser.ps1')
. (Join-Path $AppDir 'NandTiming.ps1')
$now = [datetime]::Parse($NowIso, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind)
$plans = @{}
$getPlan = {
    param([string]$Path)
    $full = [System.IO.Path]::GetFullPath($Path)
    if (-not $plans.ContainsKey($full)) { $plans[$full] = New-WbPlan $full }
    return $plans[$full]
}
$mainPlan = $null
if ($MainJson -and [System.IO.File]::Exists([string]$MainJson)) {
    try { $mainPlan = & $getPlan ([string]$MainJson) } catch { }
}
$built = New-Object System.Collections.ArrayList
$prev = $null
foreach ($s in @($Segments)) {
    $session = $null
    try {
        $session = Read-WbSession ([string]$s['SessionPath'])
        $relation = [string]$s['Relation']
        $resolved = $null
        $planError = $null
        if ($s['Json'] -and [System.IO.File]::Exists([string]$s['Json'])) {
            $resolved = & $getPlan ([string]$s['Json'])
        }
        if (-not $resolved -and [bool]$ManualJson -and $mainPlan) {
            $resolved = $mainPlan
        }
        if (-not $resolved) {
            $searchFrom = $(if ($mainPlan) { $mainPlan.Path } else { '' })
            $localPath = Find-WbSessionPlanPath $session $searchFrom $PlanRoot
            if ($localPath) { $resolved = & $getPlan $localPath }
        }
        if (-not $resolved -and $session.Script) {
            $scriptName = [System.IO.Path]::GetFileName([string]$session.Script)
            if ($mainPlan -and $scriptName -eq $mainPlan.Name) { $resolved = $mainPlan }
            else { $planError = "$($session.Name) 缺少对应脚本 JSON：$scriptName" }
        }
        if (-not $resolved -and -not $planError -and $mainPlan) { $resolved = $mainPlan }
        if ($relation -eq 'NewSegment' -and -not $resolved) { $planError = "$($session.Name) 缺少本段 JSON，请指定后重新计算。" }
        if (-not $resolved) { throw $(if ($planError) { $planError } else { "$($session.Name) 未找到对应测试 JSON。" }) }
        # 续跑段解析出不同哈希的新计划时，自动升级为 NewSegment，避免用旧计划错算新脚本日志。
        if ($prev -and $prev.BasePlan -and $resolved.Sha256 -ne $prev.BasePlan.Sha256 -and $relation -eq 'Continue') {
            $relation = 'NewSegment'
        }
        $item = @{
            Session = $session; Relation = $relation
            Plan = $(if ($relation -eq 'NewSegment') { $resolved } else { $null })
            BasePlan = $resolved; PlanError = $null; Error = $null
        }
        $prev = $item
        [void]$built.Add($item)
    } catch {
        $errMsg = [string]$_.Exception.Message
        $fallbackSession = $(if ($session) { $session } else { @{ Path = [string]$s['SessionPath']; Name = [System.IO.Path]::GetFileName([string]$s['SessionPath']); Script = $null } })
        [void]$built.Add(@{ Session = $fallbackSession; Relation = [string]$s['Relation']; Plan = $null; BasePlan = $null; PlanError = $errMsg; Error = $errMsg })
    }
}
$failed = @($built | Where-Object { $_.Error -or -not $_.BasePlan })
if ($failed.Count -gt 0) {
    $msg = (($failed | ForEach-Object { $_.Error } | Where-Object { $_ }) -join '；')
    return @{ ChainId = $ChainId; Timing = $null; Error = $msg; MainPlan = $mainPlan }
}
try {
    $minutes = @{}
    if ($Estimates -and $Estimates.PlanHash -eq $built[-1].BasePlan.Sha256) { $minutes = $Estimates.Minutes }
    $timing = Get-WbTiming -Plan $built[0].BasePlan -Segments @($built) -Now $now -Estimates $minutes -ExternalWaitMinutes $ExternalWait
    foreach ($segment in @($timing.Chain) + @($timing.PreviousSegments)) {
        if ($null -eq $segment -or $null -eq $segment.Session) { continue }
        if (Get-Command New-WbSessionSummary -ErrorAction SilentlyContinue) {
            $segment.Session = New-WbSessionSummary $segment.Session
        } else {
            $summary = @{}
            if ($segment.Session -is [System.Collections.IDictionary]) {
                foreach ($key in $segment.Session.Keys) { $summary[$key] = $segment.Session[$key] }
            } else {
                foreach ($property in $segment.Session.PSObject.Properties) { $summary[$property.Name] = $property.Value }
            }
            $summary.Text = $null
            $segment.Session = $summary
        }
    }
    return @{ ChainId = $ChainId; Timing = $timing; Error = $null; MainPlan = $built[0].BasePlan }
} catch {
    return @{ ChainId = $ChainId; Timing = $null; Error = $_.Exception.Message; MainPlan = $mainPlan }
}
'@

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
function Get-BindableTimings {
    $list = @()
    foreach ($r in @($script:Nand.Results)) {
        if ($r -and $r.Timing -and $r.Timing.Complete -and $r.Timing.Eta) { $list += $r.Timing }
    }
    return $list
}
function Update-NandBindActions($Timing = $script:Nand.Timing) {
    if (-not $script:PagesLoaded['Nand']) { return }
    $u = $script:Ui
    $u.NandBind.Content = '一键转待办'
    $u.NandBind.IsEnabled = [bool](@(Get-BindableTimings).Count -gt 0)
    $u.NandBindConfirm.Visibility = 'Visible'
    $u.NandBindConfirm.Content = '确认…'
    $u.NandBindConfirm.ToolTip = $(if (Test-ProvisionalTiming $Timing) { '先保存为临时待办（不写截止时间）；数据补齐后自动写入' } else { '将当前计算结果保存到待办' })
    $u.NandBindConfirm.IsEnabled = [bool](($Timing -and $Timing.Complete -and $Timing.Eta) -or (Test-ProvisionalTiming $Timing))
}
function Invalidate-NandInput {
    $script:Nand.InputVersion++
    if ($null -eq $script:Nand.ScanJob) { return }
    Stop-NandFolderScan
    if ($script:NandDetailState -eq 'Loading') {
        $script:Ui.NandDetail.Text = '输入已更改，已取消文件夹扫描。'
        Set-NandDetailState 'Warning'
    }
}
function Invalidate-NandWork {
    Invalidate-NandInput
    $wasBusy = $script:Nand.Busy
    if ($wasBusy) { $script:Nand.Generation++; Stop-NandJobs }
    $hadResults = $script:Nand.Results.Count -gt 0 -or $null -ne $script:Nand.Timing
    if ($hadResults) {
        $script:Nand.Results = @(); $script:Nand.Timing = $null
        Clear-NandResultView; Update-NandSessionRows; Update-NandResultSummary
    }
    if ($wasBusy -or $hadResults) {
        $script:Ui.NandDetail.Text = '输入已更改，请重新计算。'
        Set-NandDetailState 'Warning'
    }
}
function Clear-NandResultView {
    $script:Nand.Timing = $null
    Set-GridItems $script:Ui.NandStageGrid @()
    $script:Ui.NandStageEmpty.Visibility = 'Visible'
    $script:Ui.NandDetail.Text = ''
    Set-NandDetailState 'Normal'
    Update-NandBindActions
}
function Get-NandResultForChainId([string]$ChainId) {
    foreach ($r in @($script:Nand.Results)) { if ($r.ChainId -eq $ChainId) { return $r } }
    return $null
}
function Get-NandResultForSegmentIndex([int]$Index) {
    if ($Index -lt 0 -or $Index -ge $script:Nand.Segments.Count) { return $null }
    return (Get-NandResultForChainId ([string]$script:Nand.Segments[$Index].ChainId))
}
function Update-NandSessionRows {
    Ensure-ModuleLoaded @('SessionRemote')
    $u = $script:Ui
    $was = $script:Nand.UpdatingList; $script:Nand.UpdatingList = $true
    try {
        $script:Nand.ItemTexts = @()
        $rows = @(); $etaCount = 0
        for ($i = 0; $i -lt $script:Nand.Segments.Count; $i++) {
            $seg = $script:Nand.Segments[$i]
            $name = [System.IO.Path]::GetFileName([string]$seg.SessionPath)
            $testComputer = Get-WbSessionTestComputer -Path ([string]$seg.SessionPath) -State $script:State
            $r = Get-NandResultForSegmentIndex $i
            $die = '—'; $plan = '—'; $status = '待计算'; $eta = '—'
            if ($seg.Die) { $die = [string]$seg.Die }
            if ($seg.ScriptName) { $plan = [string]$seg.ScriptName }
            if ($seg.HeaderError) { $status = '识别失败：文件缺失或不可读' }
            if ($r -and $r.Error) { $status = '计算失败：' + $r.Error }
            elseif ($r -and $r.Timing) {
                $t = $r.Timing; $die = [string]$t.Die; $plan = [string]$t.Plan.Name
                $status = $(if ($t.Complete -and $t.Eta) { '预计结束' } else { Get-PlanStatusText $t })
                if ($t.Eta) { $eta = Format-WbTime $t.Eta -Seconds; $etaCount++ }
            }
            $rows += (New-Row @{ Index = ($i + 1); FileName = $name; TestComputer = $testComputer; Die = $die; Script = $plan; Status = $status; Eta = $eta; Segment = $seg })
            $script:Nand.ItemTexts += ('[{0}] {1} · {2} · Die {3} · {4} · {5} · {6}' -f ($i + 1), $name, $testComputer, $die, $plan, $status, $eta)
        }
        Set-GridItems $u.NandSessionGrid $rows
        $u.NandSessionEmpty.Visibility = $(if ($script:Nand.Segments.Count -gt 0) { 'Collapsed' } else { 'Visible' })
        $u.NandSessionTitle.Text = "Session 列表（共 $($script:Nand.Segments.Count) 项 · $etaCount 项已得出 ETA）"
    } finally { $script:Nand.UpdatingList = $was }
}
function Get-NandSelection {
    return $script:Ui.NandSessionGrid.SelectedIndex
}
function Set-NandSelection([int]$Index) {
    $grid = $script:Ui.NandSessionGrid
    if ($Index -lt 0 -or $Index -ge $grid.Items.Count) { return }
    $was = $script:Nand.UpdatingList; $script:Nand.UpdatingList = $true
    try {
        $grid.SelectedIndex = $Index
        $grid.ScrollIntoView($grid.Items[$Index])
    } finally { $script:Nand.UpdatingList = $was }
    if (-not $was) { Select-NandResult }
}
function Select-NandResult {
    if ($script:Nand.UpdatingList) { return }
    $idx = Get-NandSelection
    if ($idx -lt 0 -or $idx -ge $script:Nand.Segments.Count) { return }
    $seg = $script:Nand.Segments[$idx]
    $script:Nand.SelectedChain = [string]$seg.ChainId
    $r = Get-NandResultForSegmentIndex $idx
    if ($r -and $r.Timing) {
        $script:Nand.Timing = $r.Timing
        Update-NandResultSummary
        Update-NandView
    } else {
        Clear-NandResultView
        Update-NandResultSummary
        if ($r -and $r.Error) { $script:Ui.NandDetail.Text = '当前 session 计算失败：' + $r.Error; Set-NandDetailState 'Error' }
    }
}
function Update-NandResultSummary {
    if (-not $script:PagesLoaded['Nand']) { return }
    $u = $script:Ui; $t = $script:Nand.Timing
    if (-not $t) {
        $u.NandEta.Text = '—'; $u.NandDie.Text = '—'; $u.NandObserved.Text = '—'; $u.NandTotal.Text = '—'; $u.NandLast.Text = '—'
        $u.NandEtaSub.Text = ''; $u.NandFlow.Text = ''; $u.NandObservedSub.Text = ''; $u.NandTotalSub.Text = ''; $u.NandLastSub.Text = ''
        return
    }
    $provisional = Test-ProvisionalTiming $t
    $u.NandEta.Text = $(if ($t.Eta) { Format-WbTime $t.Eta } elseif ($provisional) { '待数据补齐' } else { '暂无法估算' })
    $u.NandEtaSub.Text = $(if ($t.Eta) { '剩余 ' + (Format-WbDuration ($t.KnownSeconds + $t.ExternalWaitSeconds)) } elseif ($provisional) { '已知剩余 ' + (Format-WbDuration $t.ProvisionalSeconds) } elseif ($t.Unknown) { '缺少估算依据' } else { '暂无 ETA' })
    $u.NandEtaSub.ToolTip = $(if ($provisional) { "另有 $(@($t.Unknown).Count) 项待估，详见诊断" } else { Get-PlanStatusText $t })
    $u.NandDie.Text = 'Die ' + $t.Die
    $u.NandFlow.Text = [string]$t.FlowName
    $u.NandObserved.Text = Format-WbDuration $t.ObservedSeconds
    $u.NandObservedSub.Text = '首末跨度 ' + (Format-WbDuration $t.WallSeconds)
    # 总时长 = 首条日志记录 → 预计结束；没有完整 ETA 时不显示估算值
    if ($t.Eta -and $t.FirstEventTime) {
        $u.NandTotal.Text = Format-WbDuration ($t.Eta - $t.FirstEventTime).TotalSeconds
        $u.NandTotalSub.Text = '起 ' + $t.FirstEventTime.ToString('MM-dd HH:mm')
    }
    else {
        $u.NandTotal.Text = '—'
        $u.NandTotalSub.Text = '待完整 ETA'
    }
    $u.NandLast.Text = $(if ($t.LastEventTime) { $t.LastEventTime.ToString('MM-dd HH:mm:ss') } else { '—' })
    $u.NandLastSub.Text = [string]$t.LatestSessionName
}
function Update-NandView {
    if (-not $script:PagesLoaded['Nand']) { return }
    $t = $script:Nand.Timing
    if ($null -eq $t) { return }
    $u = $script:Ui
    $formatStageDuration = {
        param($Seconds)
        return (Format-WbDuration $Seconds).Replace(' ', '').Replace('分钟', '分')
    }
    # 每条链单独保留手填剩余时间。相同步骤名不能跨 Die 或脚本生效。
    $chainId = [string]$script:Nand.SelectedChain
    $entry = $script:Nand.Estimates[$chainId]
    if (-not $entry -or $entry.PlanHash -ne $t.Plan.Sha256) {
        $entry = @{ PlanHash = $t.Plan.Sha256; Minutes = @{} }
        $script:Nand.Estimates[$chainId] = $entry
    }
    $rows = @()
    foreach ($st in $t.Stages) {
        $kindText = $(if ($st.Kind -eq 'Cycle') { '循环' } else { '单次' })
        $doneText = ''
        if ($st.Kind -eq 'Cycle') {
            $progressText = $(if ($st.Segments -eq 0) { '0' } else { [string]$st.Progress })
            $doneText = "$progressText/$([int]$st.Duplication)"
        }
        elseif ($null -ne $st.Progress -and $null -ne $st.ProgressMax) {
            $doneText = $(if ($st.ProgressUnit -eq '%') { "$($st.Progress)%" } else { "$($st.Progress)/$($st.ProgressMax) $($st.ProgressUnit)" })
        }
        $obsText = '—'
        if ($null -ne $st.ObservedFirst) {
            $obsEnd = $(if ($st.ObservedFirst.Date -eq $st.ObservedLast.Date) { $st.ObservedLast.ToString('HH:mm:ss') } else { Format-WbTime $st.ObservedLast -Seconds })
            $obsText = (Format-WbTime $st.ObservedFirst -Seconds) + ' ~ ' + $obsEnd
        }
        $estText = $(if ($entry.Minutes.ContainsKey($st.Key) -and $st.Status -eq 'UserEstimate') { [string]$entry.Minutes[$st.Key] } else { '' })
        $canEstimate = ($st.Kind -eq 'Once' -and ($st.Status -eq 'Unknown' -or $st.Status -eq 'UserEstimate'))
        $statusText = Get-StageStatusText $st.Status
        $rows += (New-Row @{
                Index = $st.Index; Stage = ($st.Key + '  (' + $st.Folder + ')'); Kind = $kindText; Progress = $doneText
                ObservedRange = $obsText; Observed = (& $formatStageDuration $st.ObservedSeconds); Remaining = (& $formatStageDuration $st.RemainingSeconds)
                StatusCode = [string]$st.Status; StatusText = $statusText; EstimateText = $estText; Minutes = $entry.Minutes; EstimateReadOnly = (-not $canEstimate); StageKey = $st.Key; StageInfo = $st
            })
    }
    $script:Nand.UpdatingList = $true
    try { Set-GridItems $u.NandStageGrid $rows } finally { $script:Nand.UpdatingList = $false }
    $u.NandStageEmpty.Visibility = $(if ($rows.Count -gt 0) { 'Collapsed' } else { 'Visible' })
    Update-NandBindActions
    Update-NandDetail
}
function Update-NandDetail {
    $t = $script:Nand.Timing
    if ($null -eq $t) { return }
    $g = $script:Ui.NandStageGrid
    $st = $null
    if ($g.SelectedItem -and $g.SelectedItem.PSObject.Properties['StageInfo']) { $st = $g.SelectedItem.StageInfo }
    $sb = New-Object System.Text.StringBuilder
    if ($null -ne $st) {
        [void]$sb.AppendLine("阶段 $($st.Index)：$($st.Key)（$($st.Folder)）  ——  $(Get-StageStatusText $st.Status)")
        if ($st.Matched -eq 'folder') { [void]$sb.AppendLine('匹配方式：日志中没有该步骤键，按唯一的 folder 名称匹配') }
        if ($st.Kind -eq 'Cycle') {
            if ($st.Segments -eq 0) {
                [void]$sb.AppendLine("循环阶段：duplication = $([int]$st.Duplication) 次/Block，delay = $($st.DelayMs) ms，JSON 计划使用 $($st.N) 个 Block")
                [void]$sb.AppendLine("本阶段尚未开始：目标 $([int]$st.Duplication) 次/Block，剩余时间按 JSON 中的 Block 数估算")
            } else {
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
        if ($st.Kind -eq 'Once' -and $null -ne $st.Progress -and $null -ne $st.ProgressMax) {
            if ($st.ProgressUnit -eq '%') { [void]$sb.AppendLine("本轮进度 $($st.Progress)%") }
            else { [void]$sb.AppendLine("已观测 $($st.Progress)/$($st.ProgressMax) $($st.ProgressUnit)") }
        }
        if ($st.WorkTotal -gt 0 -and $st.Prefix -ne 'pagerd') {
            $scope = "计划 $($st.BlockCount) 个 Block，共 $($st.GroupCount) 组"
            if ($st.PageCount) { $scope += "，每个 Block 选 $($st.PageCount) 页" }
            if ($st.WorkUnit -eq '页组') { $scope += '，每 3 页计一个检查点' }
            if ($st.Kind -eq 'Once') { $scope += "，工作量 $($st.WorkTotal) $($st.WorkUnit)" }
            [void]$sb.AppendLine($scope)
        }
        if ($null -ne $st.ObservedFirst) {
            [void]$sb.AppendLine("已观测：$(Format-WbTime $st.ObservedFirst -Seconds) ~ $(Format-WbTime $st.ObservedLast -Seconds)，计 $(Format-WbDuration $st.ObservedSeconds)")
        }
        if ($st.Status -eq 'Estimated' -and $st.Kind -eq 'Once') { [void]$sb.AppendLine("依据：$($st.RateSource)，剩余 $(Format-WbDuration $st.RemainingSeconds)") }
        if ($st.Status -eq 'UserEstimate') { [void]$sb.AppendLine("用户填写的剩余时间  $(Format-WbDuration $st.RemainingSeconds)") }
        if ($st.Note) { [void]$sb.AppendLine("说明：$($st.Note)") }
    }
    $historyText = $(if ($t.PreviousSegments.Count -gt 0) { "，另有 $($t.PreviousSegments.Count) 个旧段作参考" } else { '' })
    [void]$sb.AppendLine("时间基准：$($t.LatestSessionName) 的最后记录 $(Format-WbTime $t.LastEventTime -Seconds)；$(Get-PlanStatusText $t)")
    [void]$sb.AppendLine("--- 当前结果：流程 $($t.FlowName)，Die $($t.Die)，项目 $($t.Plan.Name)，当前脚本 session $($t.Chain.Count) 个$historyText，当前脚本有效观测 $(Format-WbDuration $t.ObservedSeconds)（首末跨度 $(Format-WbDuration $t.WallSeconds)）")
    if ($t.Eta -and $t.FirstEventTime) { [void]$sb.AppendLine("总时长：首条记录 $(Format-WbTime $t.FirstEventTime -Seconds) → 预计结束 $(Format-WbTime $t.Eta -Seconds)，计 $(Format-WbDuration ($t.Eta - $t.FirstEventTime).TotalSeconds)") }
    elseif (Test-ProvisionalTiming $t) {
        [void]$sb.AppendLine("已知阶段预计还需 $(Format-WbDuration $t.ProvisionalSeconds)")
        [void]$sb.AppendLine("待估阶段 $($t.Unknown -join '、')")
    }
    foreach ($gp in @($t.Gaps)) {
        if ($gp.Seconds -gt 1800) { [void]$sb.AppendLine("空档：$($gp.From) → $($gp.To) 之间 $(Format-WbDuration $gp.Seconds) 未计入机台耗时") }
    }
    if ($t.ExternalWaitSeconds -gt 0) { [void]$sb.AppendLine("已计入用户填写的计划外等待 $(Format-WbDuration $t.ExternalWaitSeconds)，不计入机台观测") }
    foreach ($d in @($t.Diagnostics)) { [void]$sb.AppendLine("提示：$d") }
    if ($t.Evidence) { [void]$sb.AppendLine("完成依据：$($t.Evidence)") }
    $script:Ui.NandDetail.Text = $sb.ToString().TrimEnd()
    $detailState = 'Normal'
    if ($t.Status -eq 'NeedsConfirm' -or @($t.Stages | Where-Object { $_.Status -eq 'NeedsConfirm' }).Count -gt 0) { $detailState = 'Warning' }
    Set-NandDetailState $detailState
}
function Apply-NandResults($Results, [string]$SelectedChain) {
    $script:Nand.Results = @($Results)
    $script:Nand.Plan = $null
    foreach ($r in @($Results)) { if ($r.MainPlan) { $script:Nand.Plan = $r.MainPlan; break } }
    $script:Nand.SelectedChain = $SelectedChain
    $script:Nand.ItemTexts = @()
    Update-NandSessionRows
    $idx = 0
    for ($i = 0; $i -lt $script:Nand.Segments.Count; $i++) {
        if ([string]$script:Nand.Segments[$i].ChainId -eq $SelectedChain) { $idx = $i; break }
    }
    Set-NandSelection $idx
    Select-NandResult
}
function Stop-NandJobs {
    $n = $script:Nand
    foreach ($job in @($n.Jobs)) {
        try { $job.Ps.Stop() } catch { }
        try { $job.Ps.Dispose() } catch { }
    }
    if ($n.Pool) { try { $n.Pool.Close() } catch { }; try { $n.Pool.Dispose() } catch { } }
    $n.Jobs = @(); $n.Pool = $null; $n.Busy = $false
    if ($script:NandTimer) { $script:NandTimer.Stop() }
    if ($script:Ui.NandRecalc) { $script:Ui.NandRecalc.IsEnabled = $true }
}
function Get-NandInputSnapshot {
    $json = $script:Ui.NandJson.Text.Trim()
    if ($script:Nand.Segments.Count -eq 0) { throw '请先选择 session 日志。' }
    $ext = 0.0
    $extText = $script:Ui.NandWait.Text.Trim()
    if ($extText -and (-not [double]::TryParse($extText, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$ext) -or $ext -lt 0)) { throw '计划外等待必须是不小于 0 的分钟数。' }
    for ($i = 0; $i -lt $script:Nand.Segments.Count; $i++) {
        if (-not $script:Nand.Segments[$i].ChainId) { $script:Nand.Segments[$i].ChainId = [guid]::NewGuid().ToString('N') }
    }
    $groups = [ordered]@{}
    foreach ($s in $script:Nand.Segments) {
        $id = [string]$s.ChainId
        if (-not $groups.Contains($id)) { $groups[$id] = New-Object System.Collections.ArrayList }
        [void]$groups[$id].Add(@{ SessionPath = [string]$s.SessionPath; Relation = [string]$s.Relation; Json = [string]$s.Json; ChainId = $id })
    }
    return @{ Json = $json; External = $ext; Groups = $groups; PlanRoot = [string]$script:State.settings.planRoot; ManualJson = [bool]$script:Nand.ManualJson }
}
function Start-NandRecalc {
    Ensure-PageLoaded 'Nand'
    Stop-NandFolderScan
    $n = $script:Nand
    try { $snap = Get-NandInputSnapshot } catch {
        $script:Ui.NandDetail.Text = $_.Exception.Message
        Set-NandDetailState 'Error'
        return
    }
    $prevChain = [string]$n.SelectedChain
    if (-not $prevChain) {
        $selRow = $script:Ui.NandSessionGrid.SelectedItem
        if ($selRow) { $prevChain = [string]$selRow.Segment.ChainId }
    }
    Stop-NandJobs
    $n.Generation++
    $gen = $n.Generation
    $n.Busy = $true
    $script:Ui.NandRecalc.IsEnabled = $false
    Set-NandDetailState 'Loading'
    $script:Ui.NandDetail.Text = '正在后台读取全部 session 并分别计算，大文件请稍候…'
    $script:Ui.StatusText.Text = '正在后台计算 NAND 计时…'
    Set-DynamicForeground $script:Ui.StatusText 'Brush.TextMuted'
    $n.Jobs = @()
    try {
        $n.Pool = [runspacefactory]::CreateRunspacePool(1, [math]::Min(4, [math]::Max(1, $snap.Groups.Count)))
        $n.Pool.Open()
        $nowIso = [datetime]::Now.ToString('o')
        foreach ($chainId in @($snap.Groups.Keys)) {
            $segs = @($snap.Groups[$chainId])
            $ps = [powershell]::Create()
            $ps.RunspacePool = $n.Pool
            $entry = $n.Estimates[$chainId]
            if ($entry) { $entry = @{ PlanHash = $entry.PlanHash; Minutes = $entry.Minutes.Clone() } }
            [void]$ps.AddScript($script:NandChainCode).AddArgument($script:AppDir).AddArgument($chainId).AddArgument($segs).AddArgument($snap.Json).AddArgument($entry).AddArgument($snap.External).AddArgument($nowIso).AddArgument($snap.PlanRoot).AddArgument($snap.ManualJson)
            $n.Jobs += @{ ChainId = $chainId; Ps = $ps; Async = $ps.BeginInvoke() }
        }
        $n.Generation = $gen
        if (-not $script:NandTimer) {
            $script:NandTimer = New-Object System.Windows.Threading.DispatcherTimer
            $script:NandTimer.Interval = [TimeSpan]::FromMilliseconds(100)
            $script:NandTimer.Add_Tick({ Complete-NandRecalcIfReady })
        }
        $script:NandTimer.Start()
    } catch {
        Stop-NandJobs
        $script:Ui.NandDetail.Text = '无法启动后台计算：' + $_.Exception.Message
        Set-NandDetailState 'Error'
    }
}
function Complete-NandRecalcIfReady {
    $n = $script:Nand
    if (-not $n.Busy -or $n.Jobs.Count -eq 0) { return }
    foreach ($job in @($n.Jobs)) { if (-not $job.Async.IsCompleted) { return } }
    $gen = $n.Generation
    $results = @()
    foreach ($job in @($n.Jobs)) {
        try {
            $out = $job.Ps.EndInvoke($job.Async)
            $res = $(if (@($out).Count -gt 0) { @($out)[0] } else { $null })
            if ($null -eq $res) { $res = @{ ChainId = $job.ChainId; Timing = $null; Error = '后台计算没有返回结果'; MainPlan = $null } }
            $results += $res
        } catch {
            $results += @{ ChainId = $job.ChainId; Timing = $null; Error = $_.Exception.Message; MainPlan = $null }
        } finally {
            try { $job.Ps.Dispose() } catch { }
        }
    }
    try { $n.Pool.Close() } catch { }
    try { $n.Pool.Dispose() } catch { }
    $n.Pool = $null; $n.Jobs = @(); $n.Busy = $false
    if ($script:NandTimer) { $script:NandTimer.Stop() }
    $script:Ui.NandRecalc.IsEnabled = $true
    if ($gen -ne $n.Generation) { return }
    $selectedChain = [string]$n.SelectedChain
    Apply-NandResults $results $selectedChain
    Send-NandResultNotifications $results
    Update-StatusBar
}
function Show-BoundTodo($Task) {
    Show-Page 'Todo'
    Set-TodoFilter 'All'
    if ($Task.archived) { $script:ShowArchive = $true; Update-Todo }
    Select-TodoRow $Task
}
function Get-EtaTimingDue($t) {
    # 临时 ETA 不写截止时间：只有完整的最终 ETA 才返回时间。
    if ($null -ne $t.Eta) { return $t.Eta }
    return $null
}
function New-EtaBinding($t) {
    $segs = @()
    foreach ($s in (@($t.PreviousSegments) + @($t.Chain))) {
        $json = $(if ($s.Plan) { $s.Plan.Path } elseif ($segs.Count -eq 0 -and $s.BasePlan) { $s.BasePlan.Path } else { '' })
        $segs += @{ sessionPath = $s.Session.Path; relation = $s.Relation; json = $json }
    }
    $scriptText = [string]$t.Chain[0].Session.Script
    if (-not $scriptText) { $scriptText = $t.Plan.Path }
    $provisional = Test-ProvisionalTiming $t
    $due = Get-EtaTimingDue $t
    return @{
        die = [string]$t.Die; script = $scriptText; planPath = $t.Plan.Path; planHash = $t.Plan.Sha256; segments = $segs
        lastEventTime = $(if ($null -ne $t.LastEventTime) { $t.LastEventTime.ToString('o') } else { $null })
        eta = $(if (-not $provisional -and $null -ne $due) { ([datetimeoffset]$due).ToString('o') } else { $null })
        timingVersion = $t.TimingVersion
        etaKind = $(if ($provisional) { 'provisional' } else { 'final' })
        provisionalEta = $null
        unknownStages = @($t.Unknown); knownSeconds = [double]$t.KnownSeconds; externalWaitSeconds = [double]$t.ExternalWaitSeconds
        pending = $null; pendingSession = $null
    }
}
function New-EtaTaskFromTiming($t, [string]$Title, [bool]$AutoSync, [string]$Notes) {
    $due = Get-EtaTimingDue $t
    if ($null -eq $due -and -not (Test-ProvisionalTiming $t)) { throw '当前结果没有可用于待办的截止时间。' }
    $task = New-WbTask -Title $Title -Due $(if ($null -eq $due) { $null } else { [datetimeoffset]$due }) -Kind 'NandEta' -Binding (New-EtaBinding $t) -AutoSync $AutoSync -Notes $Notes -Status 'InProgress'
    if ($t.Status -eq 'Done') { $task.binding['completionDetectedAt'] = $t.LastEventTime.ToString('o') }
    return $task
}
function Save-NewEtaTasks($Tasks) {
    $previousTasks = $script:State.tasks
    $script:State.tasks = @($previousTasks) + @($Tasks)
    try { Save-CurrentState }
    catch {
        $script:State.tasks = $previousTasks
        [void][System.Windows.MessageBox]::Show($script:Window, ('待办保存失败：' + $_.Exception.Message), '个人工作台')
        return $false
    }
    return $true
}
function Update-EtaTaskFromTiming($Task, $Timing) {
    $replacement = $Task.Clone()
    $currentKind = 'final'
    if ($Task.binding -and $Task.binding.etaKind) { $currentKind = [string]$Task.binding.etaKind }
    # 已有最终 ETA 时，不用只覆盖已知阶段的临时时间降级。
    if ((Test-ProvisionalTiming $Timing) -and $currentKind -eq 'final') { return $replacement }
    $due = Get-EtaTimingDue $Timing
    if ($null -eq $due -and -not (Test-ProvisionalTiming $Timing)) { throw '当前结果没有可用于待办的截止时间。' }
    $replacement.due = $(if ($null -eq $due) { $null } else { ([datetimeoffset]$due).ToString('o') })
    $replacement.binding = New-EtaBinding $Timing
    if ($Timing.Status -eq 'Done') { $replacement.binding['completionDetectedAt'] = $Timing.LastEventTime.ToString('o') }
    $replacement.lastAutoUpdate = [datetimeoffset]::Now.ToString('o')
    return $replacement
}
function Bind-EtaTask([switch]$ConfirmOptions) {
    if ($ConfirmOptions) {
        $t = $script:Nand.Timing
        if ($null -eq $t) { return }
        $existing = Find-BoundTask (Get-NandKey $t)
        if ((-not $t.Complete -or -not $t.Eta) -and -not (Test-ProvisionalTiming $t)) { return }
        if ($existing) {
            $previousTasks = $script:State.tasks
            try {
                $updated = Update-EtaTaskFromTiming $existing $t
                $script:State.tasks = @($previousTasks | ForEach-Object { if ($_.id -eq $existing.id) { $updated } else { $_ } })
                Save-CurrentState
            }
            catch {
                $script:State.tasks = $previousTasks
                [void][System.Windows.MessageBox]::Show($script:Window, ('待办更新失败：' + $_.Exception.Message), '个人工作台')
                return
            }
            Update-NandBindActions
            Request-TaskUiRefresh
            Show-BoundTodo $updated
            return
        }
        $defaultTitle = "Die$($t.Die) $($t.FlowName)（$($t.Plan.Name)）"
        if (Test-ProvisionalTiming $t) { $defaultTitle += '（临时）' }
        $options = Show-EtaDialog $t $defaultTitle
        if (-not $options) { return }
        $task = New-EtaTaskFromTiming $t $options.Title $options.AutoSync $options.Notes
        if (-not (Save-NewEtaTasks @($task))) { return }
        Update-NandBindActions
        Request-TaskUiRefresh
        Show-BoundTodo $task
        return
    }
    # 一键保存全部完整结果：已有项目更新，新项目创建；整批保存失败时恢复原任务列表。
    $timings = @(Get-BindableTimings)
    if ($timings.Count -eq 0) { return }
    $previousTasks = $script:State.tasks
    $saved = @()
    try {
        foreach ($t in $timings) {
            $existing = Find-BoundTask (Get-NandKey $t)
            if ($existing) {
                $task = Update-EtaTaskFromTiming $existing $t
                $script:State.tasks = @($script:State.tasks | ForEach-Object { if ($_.id -eq $existing.id) { $task } else { $_ } })
            } else {
                $task = New-EtaTaskFromTiming $t "Die$($t.Die) $($t.FlowName)（$($t.Plan.Name)）" $true ''
                $script:State.tasks = @($script:State.tasks) + @($task)
            }
            $saved += $task
        }
        Save-CurrentState
    } catch {
        $script:State.tasks = $previousTasks
        [void][System.Windows.MessageBox]::Show($script:Window, ('待办保存失败：' + $_.Exception.Message), '个人工作台')
        return
    }
    Update-NandBindActions
    Request-TaskUiRefresh
    Show-BoundTodo $saved[0]
}
function Open-Binding($Task) {
    Ensure-PageLoaded 'Nand'
    $b = $Task.binding
    Invalidate-NandInput
    if ($script:Nand.Busy) { $script:Nand.Generation++; Stop-NandJobs }
    $script:Nand.Segments = @(); $script:Nand.Timing = $null; $script:Nand.Results = @(); $script:Nand.Estimates = @{}
    $externalWaitMinutes = 0.0
    try { $externalWaitMinutes = [double]$b.externalWaitSeconds / 60.0 } catch { }
    $script:Ui.NandWait.Text = $(if ($externalWaitMinutes -gt 0) { $externalWaitMinutes.ToString([System.Globalization.CultureInfo]::InvariantCulture) } else { '' })
    $chainId = [guid]::NewGuid().ToString('N')
    foreach ($s in @($b.segments)) {
        $script:Nand.Segments += (New-NandSegment ([string]$s.sessionPath) ([string]$s.relation) ([string]$s.json) $chainId)
    }
    $script:Ui.NandJson.Text = [string]$b.planPath
    Update-NandSessionRows
    Show-Page 'Nand'
    Start-NandRecalc
}
function New-NandSegment([string]$Path, [string]$Relation, [string]$Json, [string]$ChainId, [hashtable]$Prepared = $null) {
    $seg = @{ SessionPath = $Path; Relation = $Relation; Json = $Json; ChainId = $ChainId; Die = $null; ScriptName = $null; HeaderError = $null }
    if ($null -ne $Prepared) {
        $seg.Die = $Prepared.Die; $seg.ScriptName = $Prepared.ScriptName; $seg.HeaderError = $Prepared.HeaderError
        return $seg
    }
    try {
        $h = Read-WbSessionHeader $Path
        if ($h.Die) { $seg.Die = [string]$h.Die }
        if ($h.Script) { $seg.ScriptName = [System.IO.Path]::GetFileName([string]$h.Script) }
    } catch { $seg.HeaderError = [string]$_.Exception.Message }
    return $seg
}
function Ensure-WbFolderPickerLoaded {
    if ('WbFolderPicker' -as [type]) { return }
    $src = @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class WbFolderPicker
{
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(IntPtr pv);
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint clsContext, ref Guid iid, out IntPtr ppv);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid, out IntPtr ppv);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

    private const uint FosNoChangeDir = 0x8;
    private const uint FosPickFolders = 0x20;
    private const uint FosForceFileSystem = 0x40;
    private const uint FosAllowMultiSelect = 0x200;
    private const uint SigdnFileSysPath = 0x80058000;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetOptionsDelegate(IntPtr self, uint options);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetOptionsDelegate(IntPtr self, out uint options);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetFolderDelegate(IntPtr self, IntPtr item);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetTitleDelegate(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string title);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetOkLabelDelegate(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string text);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ShowDelegate(IntPtr self, IntPtr parent);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetResultsDelegate(IntPtr self, out IntPtr results);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetCountDelegate(IntPtr self, out uint count);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetItemAtDelegate(IntPtr self, uint index, out IntPtr item);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDisplayNameDelegate(IntPtr self, uint sigdn, out IntPtr name);

    private static void CheckHr(int hr) { if (hr < 0) { Marshal.ThrowExceptionForHR(hr); } }

    private static void ReadResults(IntPtr arrayPtr, List<string> paths)
    {
        if (arrayPtr == IntPtr.Zero) { return; }
        try
        {
            IntPtr vtable = Marshal.ReadIntPtr(arrayPtr);
            GetCountDelegate getCount = (GetCountDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 7 * IntPtr.Size), typeof(GetCountDelegate));
            GetItemAtDelegate getItemAt = (GetItemAtDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 8 * IntPtr.Size), typeof(GetItemAtDelegate));
            uint count = 0;
            CheckHr(getCount(arrayPtr, out count));
            for (uint i = 0; i < count; i++)
            {
                IntPtr item = IntPtr.Zero;
                CheckHr(getItemAt(arrayPtr, i, out item));
                if (item == IntPtr.Zero) { continue; }
                try
                {
                    IntPtr itemVtable = Marshal.ReadIntPtr(item);
                    GetDisplayNameDelegate getName = (GetDisplayNameDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(itemVtable, 5 * IntPtr.Size), typeof(GetDisplayNameDelegate));
                    IntPtr namePtr = IntPtr.Zero;
                    try
                    {
                        CheckHr(getName(item, SigdnFileSysPath, out namePtr));
                        string path = Marshal.PtrToStringUni(namePtr);
                        if (!string.IsNullOrEmpty(path) && System.IO.Directory.Exists(path)) { paths.Add(path); }
                    }
                    finally { if (namePtr != IntPtr.Zero) { CoTaskMemFree(namePtr); } }
                }
                finally { Marshal.Release(item); }
            }
        }
        finally { Marshal.Release(arrayPtr); }
    }

    private static IntPtr CreateDialog(out IntPtr vtable)
    {
        Guid clsid = new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
        Guid iid = new Guid("d57c7288-d4ad-4768-be02-9d969532d960");
        IntPtr ptr = IntPtr.Zero;
        CheckHr(CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out ptr));
        vtable = Marshal.ReadIntPtr(ptr);
        return ptr;
    }

    private static void ConfigureDialog(IntPtr dialogPtr, IntPtr vtable, string initialFolder, out IntPtr folderPtr)
    {
        folderPtr = IntPtr.Zero;
        SetOptionsDelegate setOptions = (SetOptionsDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 9 * IntPtr.Size), typeof(SetOptionsDelegate));
        GetOptionsDelegate getOptions = (GetOptionsDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 10 * IntPtr.Size), typeof(GetOptionsDelegate));
        SetTitleDelegate setTitle = (SetTitleDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 17 * IntPtr.Size), typeof(SetTitleDelegate));
        uint options = 0;
        CheckHr(getOptions(dialogPtr, out options));
        CheckHr(setOptions(dialogPtr, options | FosNoChangeDir | FosPickFolders | FosForceFileSystem | FosAllowMultiSelect));
        CheckHr(setTitle(dialogPtr, "选择文件夹（可多选）"));
        if (!string.IsNullOrEmpty(initialFolder) && System.IO.Directory.Exists(initialFolder))
        {
            Guid itemIid = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");
            if (SHCreateItemFromParsingName(initialFolder, IntPtr.Zero, ref itemIid, out folderPtr) >= 0 && folderPtr != IntPtr.Zero)
            {
                SetFolderDelegate setFolder = (SetFolderDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 12 * IntPtr.Size), typeof(SetFolderDelegate));
                setFolder(dialogPtr, folderPtr);
            }
        }
    }

    public static uint VerifyConfiguration(string initialFolder)
    {
        int initHr = CoInitializeEx(IntPtr.Zero, 2);
        bool uninit = initHr >= 0;
        IntPtr dialogPtr = IntPtr.Zero, folderPtr = IntPtr.Zero, vtable = IntPtr.Zero;
        try
        {
            dialogPtr = CreateDialog(out vtable);
            ConfigureDialog(dialogPtr, vtable, initialFolder, out folderPtr);
            GetOptionsDelegate getOptions = (GetOptionsDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 10 * IntPtr.Size), typeof(GetOptionsDelegate));
            uint after = 0;
            CheckHr(getOptions(dialogPtr, out after));
            return after;
        }
        finally
        {
            if (folderPtr != IntPtr.Zero) { Marshal.Release(folderPtr); }
            if (dialogPtr != IntPtr.Zero) { Marshal.Release(dialogPtr); }
            if (uninit) { CoUninitialize(); }
        }
    }

    public static string[] Pick(IntPtr ownerHandle, string initialFolder)
    {
        int initHr = CoInitializeEx(IntPtr.Zero, 2);
        bool uninit = initHr >= 0;
        IntPtr dialogPtr = IntPtr.Zero, folderPtr = IntPtr.Zero, vtable = IntPtr.Zero;
        try
        {
            dialogPtr = CreateDialog(out vtable);
            ConfigureDialog(dialogPtr, vtable, initialFolder, out folderPtr);
            SetOkLabelDelegate setOk = (SetOkLabelDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 18 * IntPtr.Size), typeof(SetOkLabelDelegate));
            setOk(dialogPtr, "选择");
            ShowDelegate show = (ShowDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size), typeof(ShowDelegate));
            IntPtr owner = ownerHandle != IntPtr.Zero ? ownerHandle : GetForegroundWindow();
            int status = show(dialogPtr, owner);
            if (unchecked((uint)status) == 0x800704C7u) { return new string[0]; }
            CheckHr(status);
            GetResultsDelegate getResults = (GetResultsDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtable, 27 * IntPtr.Size), typeof(GetResultsDelegate));
            IntPtr results = IntPtr.Zero;
            CheckHr(getResults(dialogPtr, out results));
            List<string> paths = new List<string>();
            ReadResults(results, paths);
            return paths.ToArray();
        }
        finally
        {
            if (folderPtr != IntPtr.Zero) { Marshal.Release(folderPtr); }
            if (dialogPtr != IntPtr.Zero) { Marshal.Release(dialogPtr); }
            if (uninit) { CoUninitialize(); }
        }
    }
}
'@
    Add-Type -TypeDefinition $src -ErrorAction Stop
}

function Pick-WbSessionFolders {
    Ensure-WbFolderPickerLoaded
    $initDir = ''
    $last = [string]$script:State.settings.lastSessionDir
    if ($last -and [System.IO.Directory]::Exists($last)) { $initDir = $last }
    elseif ([System.IO.Directory]::Exists([string]$script:State.settings.logRoot)) { $initDir = [string]$script:State.settings.logRoot }
    $hwnd = [IntPtr]::Zero
    try { if ($script:Window) { $hwnd = (New-Object System.Windows.Interop.WindowInteropHelper($script:Window)).Handle } } catch { }
    $picked = @([WbFolderPicker]::Pick($hwnd, $initDir) | Where-Object { $_ })
    if ($picked.Count -gt 0) {
        $parent = [System.IO.Path]::GetDirectoryName([string]$picked[0])
        $script:State.settings.lastSessionDir = $(if ($parent) { $parent } else { [string]$picked[0] })
        try { Save-State } catch { }
    }
    return $picked
}

function Add-NandFolders([string[]]$Paths) {
    if ($script:Closed) { return }
    $clean = New-Object System.Collections.Generic.List[string]
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($p in @($Paths)) {
        if ([string]::IsNullOrWhiteSpace($p)) { continue }
        $full = $null
        try { $full = [System.IO.Path]::GetFullPath($p.Trim().Trim('"')) } catch { continue }
        $root = [System.IO.Path]::GetPathRoot($full)
        while ($full.Length -gt $root.Length -and ($full.EndsWith('\') -or $full.EndsWith('/'))) { $full = $full.Substring(0, $full.Length - 1) }
        if (-not [System.IO.Directory]::Exists($full)) { continue }
        if ($seen.Add($full)) { [void]$clean.Add($full) }
    }
    if ($clean.Count -eq 0) {
        Set-NandDetailState 'Warning'
        $script:Ui.NandDetail.Text = '所选路径中没有可访问的文件夹，请选择包含 session*.dat 的目录。'
        return
    }
    Start-NandFolderScan ([string[]]$clean.ToArray())
}

function Invoke-NandFolderPickAndScan {
    if ($script:Closed) { return }
    if ($script:Nand.ScanJob) {
        Stop-NandFolderScan
        Set-NandDetailState 'Normal'
        $script:Ui.NandDetail.Text = '已取消扫描，已导入的 session 保持原样。'
        return
    }
    try {
        $paths = @(Pick-WbSessionFolders)
        if ($paths.Count -gt 0) { Add-NandFolders ([string[]]$paths) }
    } catch {
        Set-NandDetailState 'Error'
        $script:Ui.NandDetail.Text = '选择文件夹未完成：' + $_.Exception.Message
    }
}

function Find-NandSessionFilesInFolder([string]$FolderPath) {
    $files = New-Object System.Collections.Generic.List[string]
    $skippedDirs = New-Object System.Collections.Generic.List[string]
    if (-not $FolderPath -or -not [System.IO.Directory]::Exists($FolderPath)) {
        return @{ Files = @(); SkippedDirs = @() }
    }
    $visited = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $pending = New-Object System.Collections.Generic.Stack[string]
    $rootFull = [System.IO.Path]::GetFullPath($FolderPath)
    [void]$visited.Add($rootFull)
    $pending.Push($rootFull)
    while ($pending.Count -gt 0) {
        $dir = $pending.Pop()
        try {
            foreach ($file in [System.IO.Directory]::GetFiles($dir, 'session*.dat')) {
                [void]$files.Add([System.IO.Path]::GetFullPath($file))
            }
        } catch { [void]$skippedDirs.Add($dir) }
        try {
            foreach ($child in [System.IO.Directory]::GetDirectories($dir)) {
                try {
                    $attrs = [System.IO.File]::GetAttributes($child)
                    if (($attrs -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
                    $childFull = [System.IO.Path]::GetFullPath($child)
                    if ($visited.Add($childFull)) { $pending.Push($childFull) }
                } catch { [void]$skippedDirs.Add($child) }
            }
        } catch { [void]$skippedDirs.Add($dir) }
    }
    return @{
        Files = @($files | Sort-Object { $_.ToLowerInvariant() })
        SkippedDirs = @($skippedDirs | Select-Object -Unique)
    }
}
function Get-NandSessionFilesFromFolder([string]$FolderPath) {
    return @((Find-NandSessionFilesInFolder $FolderPath).Files)
}
function Prepare-NandFoldersImports([string[]]$FolderPaths, [string[]]$ExistingPaths, [string]$SelectedJson, [string]$PlanRoot) {
    $allFiles = New-Object 'System.Collections.Generic.List[string]'
    $seenFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $allSkipped = New-Object System.Collections.Generic.List[string]
    $seenSkipped = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($root in @($FolderPaths)) {
        if ([string]::IsNullOrWhiteSpace($root)) { continue }
        $scan = Find-NandSessionFilesInFolder $root
        foreach ($f in @($scan.Files)) {
            $full = [System.IO.Path]::GetFullPath($f)
            if ($seenFiles.Add($full)) { [void]$allFiles.Add($full) }
        }
        foreach ($d in @($scan.SkippedDirs)) {
            if ($seenSkipped.Add([string]$d)) { [void]$allSkipped.Add([string]$d) }
        }
    }
    $sortedFiles = @($allFiles.ToArray() | Sort-Object { $_.ToLowerInvariant() })
    $known = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($path in @($ExistingPaths)) { try { [void]$known.Add([System.IO.Path]::GetFullPath($path)) } catch { } }
    $items = New-Object System.Collections.Generic.List[object]
    $lookups = @{}
    $firstJson = $(if ($SelectedJson -and [System.IO.File]::Exists($SelectedJson)) { $SelectedJson } else { '' })
    $skipped = 0
    foreach ($path in $sortedFiles) {
        if (-not $known.Add($path)) { $skipped++; continue }
        $header = $null; $headerError = ''
        try { $header = Read-WbSessionHeader $path } catch { $headerError = [string]$_.Exception.Message }
        if (-not $firstJson -and $header -and $header.Script) {
            $lookupKey = ConvertTo-Json -InputObject @([string]$header.Script, [string]$header.Dir, $SelectedJson, $PlanRoot) -Compress
            if (-not $lookups.ContainsKey($lookupKey)) {
                $lookups[$lookupKey] = ''
                try { $lookups[$lookupKey] = [string](Find-WbSessionPlanPath $header $SelectedJson $PlanRoot) } catch { }
            }
            if ($lookups[$lookupKey]) { $firstJson = $lookups[$lookupKey] }
        }
        [void]$items.Add(@{
            Path = $path; Die = $(if ($header) { [string]$header.Die } else { $null })
            ScriptName = $(if ($header -and $header.Script) { [System.IO.Path]::GetFileName([string]$header.Script) } else { $null })
            HeaderError = $headerError
        })
    }
    return @{ Files = @($sortedFiles); Items = @($items.ToArray()); SkippedDirs = @($allSkipped.ToArray()); Skipped = $skipped; FirstJson = $firstJson }
}
function Prepare-NandFolderImports([string]$FolderPath, [string[]]$ExistingPaths, [string]$SelectedJson, [string]$PlanRoot) {
    return (Prepare-NandFoldersImports ([string[]]@($FolderPath)) $ExistingPaths $SelectedJson $PlanRoot)
}
function Set-NandAddMenuState([bool]$Scanning) {
    $u = $script:Ui
    if (-not $u.NandAdd) { return }
    $u.NandAdd.IsEnabled = $true
    $u.NandAdd.Content = $(if ($Scanning) { '取消扫描' } else { '选择文件夹（可多选）' })
}
function Clear-NandFolderScanJob($Job, [switch]$ReleaseCurrent) {
    if ($null -eq $Job) { return }
    $ownsSlot = $ReleaseCurrent -and [object]::ReferenceEquals($script:Nand.ScanJob, $Job)
    if ($ownsSlot) { $script:Nand.ScanJob = $null }
    if (-not $Job.Released) {
        $Job.Released = $true
        if ($Job.Timer) {
            try { $Job.Timer.Stop() } catch { }
            if ($Job.Tick) { try { $Job.Timer.Remove_Tick($Job.Tick) } catch { } }
            $Job.Timer.Tag = $null
        }
        if ($Job.Ps) {
            if ($Job.Async -and -not $Job.Async.IsCompleted) { [WbFastSessionParser]::StopAndDispose($Job.Ps) }
            else { try { $Job.Ps.Dispose() } catch { } }
        }
        $Job.Timer = $null; $Job.Tick = $null; $Job.Ps = $null; $Job.Async = $null
    }
    if ($ownsSlot -and -not $script:Closed -and $null -eq $script:Nand.ScanJob) { Set-NandAddMenuState $false }
}
function Stop-NandFolderScan {
    $script:Nand.ScanGen++
    Clear-NandFolderScanJob $script:Nand.ScanJob -ReleaseCurrent
}
function Test-NandFolderScanContext($Job) {
    $n = $script:Nand
    return (-not $script:Closed -and $Job.Gen -eq $n.ScanGen -and
        $Job.InputVersion -eq $n.InputVersion -and $Job.RecalcGen -eq $n.Generation)
}
function Test-NandFolderScanCurrent($Job) {
    return ($null -ne $Job -and -not $Job.Released -and
        [object]::ReferenceEquals($script:Nand.ScanJob, $Job) -and (Test-NandFolderScanContext $Job))
}
function Complete-NandFolderScanIfReady($Job) {
    if (-not (Test-NandFolderScanCurrent $Job)) {
        # 过期回调只释放自己持有的资源，不更新共享状态或 UI。
        Clear-NandFolderScanJob $Job
        return
    }
    if (-not $Job.Async -or -not $Job.Async.IsCompleted) { return }
    $res = $null; $scanError = $null; $apply = $false
    try {
        $out = $Job.Ps.EndInvoke($Job.Async)
        if (@($out).Count -gt 0) { $res = @($out)[0] }
        if ($null -eq $scanError -and $Job.Ps -and $Job.Ps.Streams.Error.Count -gt 0) { $scanError = $Job.Ps.Streams.Error[0].ToString() }
        if ($null -eq $scanError -and $null -eq $res) { $scanError = '后台扫描未返回结果' }
    } catch {
        $scanError = $_.Exception.Message
    } finally {
        $apply = Test-NandFolderScanCurrent $Job
        Clear-NandFolderScanJob $Job -ReleaseCurrent:$apply
    }
    # 清理已释放槽位；应用结果或错误前再确认没有出现新任务或输入变化。
    if (-not $apply -or $null -ne $script:Nand.ScanJob -or -not (Test-NandFolderScanContext $Job)) { return }
    if ($null -ne $scanError) {
        Set-NandDetailState 'Error'
        $script:Ui.NandDetail.Text = '扫描文件夹失败：' + $scanError
        return
    }
    $files = $(if ($res -and $res.Files) { @($res.Files) } else { @() })
    $skippedDirs = $(if ($res -and $res.SkippedDirs) { @($res.SkippedDirs) } else { @() })
    if ($files.Count -eq 0) {
        Set-NandDetailState 'Warning'
        $warn = $(if ($skippedDirs.Count -gt 0) { "（另有 $($skippedDirs.Count) 个子目录不可访问已跳过）" } else { '' })
        $script:Ui.NandDetail.Text = "所选文件夹及子目录中没有找到 session*.dat。$warn"
    } else {
        Add-NandSessions @($res.Items | ForEach-Object { [string]$_.Path }) 'Continue' '' -Prepared @($res.Items) -ResolvedJson ([string]$res.FirstJson) -InitialSkipped ([int]$res.Skipped)
        if ($script:NandDetailState -eq 'Loading') {
            Set-NandDetailState 'Normal'
            if ($script:Nand.Timing) { Update-NandDetail }
            else { $script:Ui.NandDetail.Text = $script:Ui.StatusText.Text }
        }
        if ($skippedDirs.Count -gt 0) {
            Set-NandDetailState 'Warning'
            $script:Ui.NandDetail.Text += " 警告：有 $($skippedDirs.Count) 个子目录无权限或路径过长已跳过。"
        }
    }
}
function Invoke-NandScanStartCheckpoint([string]$Stage, $Job) {
    # 仅 WPF 回归测试设置此回调，用于在各个资源创建边界注入异常。
    if ($script:NandScanStartCheckpoint) { $null = & $script:NandScanStartCheckpoint $Stage $Job }
}
function Start-NandFolderScan([string[]]$FolderPath) {
    if ($script:Closed) { return }
    Stop-NandFolderScan
    $roots = [string[]]@($FolderPath | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($roots.Count -eq 0) { return }
    $n = $script:Nand
    $job = @{
        Gen = $n.ScanGen; InputVersion = $n.InputVersion; RecalcGen = $n.Generation
        SelectedJson = [string]$script:Ui.NandJson.Text; PlanRoot = [string]$script:State.settings.planRoot
        ExistingPaths = @($n.Segments | ForEach-Object { [string]$_.SessionPath })
        FolderPaths = $roots
        Ps = $null; Async = $null; Timer = $null; Tick = $null; Released = $false
    }
    $n.ScanJob = $job
    $started = $false
    try {
        Set-NandAddMenuState $true
        Set-NandDetailState 'Loading'
        $scanTargetText = $(if ($roots.Count -eq 1) { [string]$roots[0] } else { "共 $($roots.Count) 个文件夹：" + ($roots -join '；') })
        $script:Ui.NandDetail.Text = "正在扫描文件夹并识别 session*.dat：$scanTargetText"
        Invoke-NandScanStartCheckpoint 'CreatePowerShell' $job
        $job.Ps = [powershell]::Create()
        Invoke-NandScanStartCheckpoint 'AddScript' $job
        $workerScript = "param([string[]]`$FolderPaths, [string[]]`$ExistingPaths, [string]`$SelectedJson, [string]`$PlanRoot)`r`n`$ErrorActionPreference = 'Stop'"
        foreach ($name in @('ConvertTo-WbLogTime', 'Read-WbSessionPrefix', 'ConvertFrom-WbSessionHeader', 'Read-WbSessionHeader', 'Find-WbSessionPlanPath', 'Find-NandSessionFilesInFolder', 'Prepare-NandFoldersImports', 'Prepare-NandFolderImports')) {
            $body = (Get-Command $name -CommandType Function).Definition
            $workerScript += "`r`nfunction $name {`r`n$body`r`n}"
        }
        $workerScript += "`r`n`$script:WbFirstRx = [regex]'(?m)^[ \t]*\[(\d{8})-(\d{6})\](\S+)[ \t]+'`r`nPrepare-NandFoldersImports `$FolderPaths `$ExistingPaths `$SelectedJson `$PlanRoot"
        $existingPaths = [string[]]$job.ExistingPaths
        [void]$job.Ps.AddScript($workerScript).AddArgument($roots).AddArgument($existingPaths).AddArgument($job.SelectedJson).AddArgument($job.PlanRoot)
        Invoke-NandScanStartCheckpoint 'BeginInvoke' $job
        $job.Async = $job.Ps.BeginInvoke()
        Invoke-NandScanStartCheckpoint 'CreateTimer' $job
        $job.Timer = New-Object System.Windows.Threading.DispatcherTimer
        $job.Timer.Interval = [TimeSpan]::FromMilliseconds(80)
        $job.Timer.Tag = $job
        $job.Tick = [EventHandler]{
            param($sender, $e)
            # 只从触发 Tick 的 Timer 取所属 job；不能改用当前全局 job。
            Complete-NandFolderScanIfReady $sender.Tag
        }
        $job.Timer.Add_Tick($job.Tick)
        Invoke-NandScanStartCheckpoint 'StartTimer' $job
        $job.Timer.Start()
        Invoke-NandScanStartCheckpoint 'TimerStarted' $job
        $started = $true
    } catch {
        if (Test-NandFolderScanCurrent $job) {
            Set-NandDetailState 'Error'
            $script:Ui.NandDetail.Text = '无法启动文件夹扫描：' + $_.Exception.Message
        }
    } finally {
        if (-not $started) { Clear-NandFolderScanJob $job -ReleaseCurrent }
    }
}

function Add-NandSessions([string[]]$Paths, [string]$Relation, [string]$Json, [string]$ChainId = '', [switch]$RefreshJson, [object[]]$Prepared = @(), [string]$ResolvedJson = '', [int]$InitialSkipped = 0) {
    Ensure-PageLoaded 'Nand'
    $known = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($old in @($script:Nand.Segments)) { try { [void]$known.Add([System.IO.Path]::GetFullPath([string]$old.SessionPath)) } catch { } }
    $isPrepared = $PSBoundParameters.ContainsKey('Prepared')
    $explicitJson = $(if ($isPrepared) { $Json } elseif ($Json -and [System.IO.File]::Exists($Json)) { $Json } else { '' })
    $entries = $(if ($isPrepared) { @($Prepared) } else { @($Paths | ForEach-Object { @{ Path = $_ } }) })
    $added = 0; $skipped = $InitialSkipped
    $firstJson = if ($isPrepared) { $(if ($ResolvedJson) { $ResolvedJson } else { $explicitJson }) } else { $(if ($ResolvedJson -and [System.IO.File]::Exists($ResolvedJson)) { $ResolvedJson } else { $explicitJson }) }
    $newSegs = New-Object System.Collections.Generic.List[object]
    foreach ($entry in @($entries)) {
        $p = [string]$entry.Path
        if (-not $p) { continue }
        try { $full = [System.IO.Path]::GetFullPath($p) } catch { $full = $p }
        if (-not $known.Add($full)) { $skipped++; continue }
        $id = $(if ($ChainId) { $ChainId } else { [guid]::NewGuid().ToString('N') })
        if (-not $firstJson -and -not $isPrepared) {
            try { $firstJson = [string](Find-WbSessionPlanPath (Read-WbSessionHeader $full) ([string]$script:Ui.NandJson.Text) ([string]$script:State.settings.planRoot)) } catch { }
        }
        [void]$newSegs.Add((New-NandSegment $full $Relation $explicitJson $id $(if ($isPrepared) { $entry } else { $null })))
        $added++
    }
    if ($added -eq 0) {
        if ($skipped -gt 0) {
            $msg = "所选 $skipped 个 session 已在列表中，已跳过重复项（保留当前计算结果）。"
            $script:Ui.StatusText.Text = $msg
            if (-not $script:Nand.Timing) { Set-NandDetailState 'Normal'; $script:Ui.NandDetail.Text = $msg }
        }
        return
    }
    Invalidate-NandInput
    if ($script:Nand.Busy) { $script:Nand.Generation++; Stop-NandJobs }
    $script:Nand.ManualJson = $false
    $script:Nand.Segments = @($script:Nand.Segments) + @($newSegs.ToArray())
    if ($firstJson -and ($RefreshJson -or -not $script:Ui.NandJson.Text.Trim())) { $script:Ui.NandJson.Text = $firstJson }
    elseif ($RefreshJson -and -not $firstJson) { $script:Ui.NandJson.Text = '' }
    $script:Nand.Results = @(); $script:Nand.Timing = $null; $script:Nand.ItemTexts = @()
    Update-NandSessionRows; Update-NandResultSummary
    Clear-NandResultView
    Set-NandDetailState 'Normal'
    $script:Ui.NandDetail.Text = "本次新增 $added 个 session，跳过重复 $skipped 个；当前共 $($script:Nand.Segments.Count) 个。"
}

# ------------------------------ 设置与同步 ------------------------------
function Get-SettingsSourceRows {
    $rows = @()
    $statuses = $script:State.settings.syncSourceStatus
    foreach ($source in @($script:State.settings.sessionSources)) {
        $statusText = '尚未检查'
        if ($null -ne $statuses -and $statuses.ContainsKey([string]$source.id)) {
            $status = $statuses[[string]$source.id]
            if ($status.Ok) { $statusText = "正常：复制 $($status.Copied)，跳过 $($status.Skipped)" }
            else { $statusText = "失败：$($status.ErrorCategory) [$($status.ErrorCode)]" }
        }
        $rows += [pscustomobject]@{
            Id = [string]$source.id; Name = [string]$source.name; UncRoot = [string]$source.uncRoot
            EnabledText = $(if ($source.enabled) { '是' } else { '否' })
            JsonText = $(if ($source.sameDirJson) { '是' } else { '否' })
            StatusText = $statusText
        }
    }
    return $rows
}
function Select-SettingsSourceRow($Row) {
    if ($null -eq $Row) { return }
    $source = @($script:State.settings.sessionSources | Where-Object { $_.id -eq $Row.Id })[0]
    if ($null -eq $source) { return }
    $script:Ui.SettingsSourceName.Text = [string]$source.name
    $script:Ui.SettingsSourceUnc.Text = [string]$source.uncRoot
    $script:Ui.SettingsSourceUser.Text = [string]$source.user
    $script:Ui.SettingsSourcePassword.Password = ''
    $script:Ui.SettingsSourceNoPassword.IsChecked = $false
    $script:Ui.SettingsSourceEnabled.IsChecked = [bool]$source.enabled
    $script:Ui.SettingsSourceJson.IsChecked = [bool]$source.sameDirJson
}
function Clear-SettingsSourceEditor {
    $script:Ui.SettingsSourceName.Text = ''
    $script:Ui.SettingsSourceUnc.Text = ''
    $script:Ui.SettingsSourceUser.Text = ''
    $script:Ui.SettingsSourcePassword.Password = ''
    $script:Ui.SettingsSourceNoPassword.IsChecked = $false
    $script:Ui.SettingsSourceEnabled.IsChecked = $true
    $script:Ui.SettingsSourceJson.IsChecked = $true
    $script:Ui.SettingsSourceGrid.SelectedItem = $null
}
function Get-SettingsSourceEditorInput {
    $selected = $script:Ui.SettingsSourceGrid.SelectedItem
    return @{
        Name = [string]$script:Ui.SettingsSourceName.Text
        UncRoot = [string]$script:Ui.SettingsSourceUnc.Text
        User = [string]$script:Ui.SettingsSourceUser.Text
        Enabled = [bool]$script:Ui.SettingsSourceEnabled.IsChecked
        SameDirJson = [bool]$script:Ui.SettingsSourceJson.IsChecked
        SelectedId = $(if ($null -ne $selected) { [string]$selected.Id } else { '' })
    }
}
function Save-SettingsSource([switch]$CheckNow, [switch]$KeepPassword, [hashtable]$EditorValues) {
    if ($null -eq $EditorValues) { $EditorValues = Get-SettingsSourceEditorInput }
    $name = ([string]$EditorValues.Name).Trim()
    $unc = ([string]$EditorValues.UncRoot).Trim()
    if (-not $name) {
        [void][System.Windows.MessageBox]::Show('请填写测试机名称。', '个人工作台')
        return @{ Ok = $false; Error = '未填写测试机名称' }
    }
    if ($unc -notmatch '^\\\\[^\\]+\\[^\\]+') {
        [void][System.Windows.MessageBox]::Show('UNC 根目录格式应为 \\服务器\共享名\路径。', '个人工作台')
        return @{ Ok = $false; Error = 'UNC 根目录格式无效' }
    }

    $oldSources = @($script:State.settings.sessionSources)
    $sourceList = @($oldSources)
    $selectedId = [string]$EditorValues.SelectedId
    $sourceIndex = -1
    if ($selectedId) {
        for ($i = 0; $i -lt $sourceList.Count; $i++) {
            if ([string]$sourceList[$i].id -eq $selectedId) { $sourceIndex = $i; break }
        }
        if ($sourceIndex -lt 0) {
            [void][System.Windows.MessageBox]::Show('选中的测试机来源已不存在，请重新选择或新建。', '个人工作台')
            return @{ Ok = $false; Error = '选中的来源已不存在' }
        }
    } else {
        for ($i = 0; $i -lt $sourceList.Count; $i++) {
            if ([string]$sourceList[$i].name -ceq $name -and [string]$sourceList[$i].uncRoot -ceq $unc) {
                $sourceIndex = $i
                break
            }
        }
    }

    $source = $null
    if ($sourceIndex -ge 0) {
        $existing = $sourceList[$sourceIndex]
        $source = @{}
        if ($existing -is [System.Collections.IDictionary]) {
            foreach ($key in $existing.Keys) { $source[$key] = $existing[$key] }
        } else {
            foreach ($property in $existing.PSObject.Properties) { $source[$property.Name] = $property.Value }
        }
        $source.name = $name
        $source.uncRoot = $unc
        $sourceList[$sourceIndex] = $source
    } else {
        $source = @{ id = ('src_' + [guid]::NewGuid().ToString('N').Substring(0, 8)); name = $name; uncRoot = $unc; enabled = $true; sameDirJson = $true }
        $sourceList += $source
    }
    $source.enabled = [bool]$EditorValues.Enabled
    $source.sameDirJson = [bool]$EditorValues.SameDirJson
    $source.user = ([string]$EditorValues.User).Trim()

    $dirtyBefore = [bool]$script:StateNeedsSave
    $script:State.settings.sessionSources = $sourceList
    try { Save-CurrentState }
    catch {
        $message = [string]$_.Exception.Message
        $script:State.settings.sessionSources = $oldSources
        $script:StateNeedsSave = $dirtyBefore
        Write-AppLog ('状态保存失败：' + $message)
        if ($script:Ui.StatusText) { $script:Ui.StatusText.Text = '状态保存失败：' + $message }
        return @{ Ok = $false; Error = $message }
    }

    Reset-SyncCache
    $passwordForRetry = [string]$script:Ui.SettingsSourcePassword.Password
    $emptyPasswordForRetry = [bool]$script:Ui.SettingsSourceNoPassword.IsChecked
    if (-not $KeepPassword) {
        $script:Ui.SettingsSourcePassword.Password = ''
        $script:Ui.SettingsSourceNoPassword.IsChecked = $false
    }
    Update-Settings
    $savedRow = @($script:Ui.SettingsSourceGrid.Items | Where-Object { [string]$_.Id -eq [string]$source.id })[0]
    if ($null -ne $savedRow) {
        $script:Ui.SettingsSourceGrid.SelectedItem = $savedRow
        if ($KeepPassword) {
            $script:Ui.SettingsSourcePassword.Password = $passwordForRetry
            $script:Ui.SettingsSourceNoPassword.IsChecked = $emptyPasswordForRetry
        }
    }
    if ($CheckNow) { Start-SyncScan $true }
    return @{ Ok = $true; Source = $source; SourceId = [string]$source.id }
}
# 「设置凭据并测试」：先保存来源，再按快照写入凭据、断旧会话并验证共享；密码不进入状态、日志或命令行。
function Set-SettingsSourceCredential {
    Ensure-ModuleLoaded @('SessionRemote')
    $u = $script:Ui

    # 在保存和 Update-Settings 可能清空 PasswordBox 之前复制所有输入。
    $editorValues = Get-SettingsSourceEditorInput
    $password = [string]$u.SettingsSourcePassword.Password
    $allowEmptyPassword = ([bool]$u.SettingsSourceNoPassword.IsChecked -and [string]::IsNullOrEmpty($password))
    $save = Save-SettingsSource -KeepPassword -EditorValues $editorValues
    if ($null -eq $save -or -not $save.Ok -or $null -eq $save.Source) { return }

    $source = $save.Source
    $hostName = Get-WbRemoteHostName ([string]$source.uncRoot)
    $account = ([string]$editorValues.User).Trim()
    $action = Get-WbRemoteCredentialAction -User $account -Password $password -AllowEmptyPassword $allowEmptyPassword
    $steps = New-Object System.Collections.ArrayList

    if ($action -eq 'Write') {
        $cred = Set-WbRemoteCredential -Target $hostName -User $account -Password $password
        if (-not $cred.Ok) {
            $u.SettingsSourceHint.Text = "凭据写入失败（$hostName → $account）：$($cred.Message)"
            Set-DynamicForeground $u.SettingsSourceHint 'Brush.Red'
            return
        }
        $u.SettingsSourcePassword.Password = ''
        $u.SettingsSourceNoPassword.IsChecked = $false
        if ($password.Length -gt 0) { [void]$steps.Add("凭据已写入 Windows：$hostName → $account") }
        else { [void]$steps.Add("无密码凭据已写入 Windows：$hostName → $account") }
        Clear-WbRemoteSession $hostName
        [void]$steps.Add('已断开旧 SMB 会话')
    } elseif ($action -eq 'ReuseSaved') {
        [void]$steps.Add('密码留空：沿用 Windows 中已保存的凭据')
        Clear-WbRemoteSession $hostName
        [void]$steps.Add('已断开旧 SMB 会话')
    } else {
        [void]$steps.Add('未填写账号：使用当前 Windows 登录身份')
        if ($password.Length -gt 0 -or $allowEmptyPassword) {
            [void]$steps.Add('未填写账号：没有写入输入的账号凭据')
            $u.SettingsSourcePassword.Password = ''
            $u.SettingsSourceNoPassword.IsChecked = $false
        }
    }

    $test = Test-WbRemoteSource $source
    if (-not $test.Ok) {
        $u.SettingsSourceHint.Text = (($steps -join '；') + "；共享仍不可访问：$($test.Message)")
        Set-DynamicForeground $u.SettingsSourceHint 'Brush.Orange'
        return
    }
    $sessionCount = -1
    try {
        $root = [System.IO.Path]::GetFullPath([string]$source.uncRoot).TrimEnd('\')
        $sessionCount = @([System.IO.Directory]::EnumerateFiles($root, 'session*.dat', [System.IO.SearchOption]::AllDirectories)).Count
    } catch { }
    $found = $(if ($sessionCount -ge 0) { "共享可访问，发现 $sessionCount 个 session*.dat" } else { '共享可访问' })
    $u.SettingsSourceHint.Text = (($steps -join '；') + "；$found。可点「保存并立即检查」开始镜像同步。")
    Set-DynamicForeground $u.SettingsSourceHint 'Brush.Green'
}
function Remove-SettingsSource {
    $selected = $script:Ui.SettingsSourceGrid.SelectedItem
    if ($null -eq $selected) { return }
    if ([System.Windows.MessageBox]::Show($script:Window, "删除测试机来源「$($selected.Name)」？本地镜像会保留。", '个人工作台', 'YesNo', 'Question') -ne 'Yes') { return }
    $script:State.settings.sessionSources = @($script:State.settings.sessionSources | Where-Object { $_.id -ne $selected.Id })
    if ($script:State.settings.syncSourceStatus -and $script:State.settings.syncSourceStatus.ContainsKey([string]$selected.Id)) { $script:State.settings.syncSourceStatus.Remove([string]$selected.Id) }
    Reset-SyncCache
    Save-State
    Clear-SettingsSourceEditor
    Update-Settings
}
function Save-SettingsSyncMinutes {
    $minutes = 0
    if (-not [int]::TryParse($script:Ui.SettingsSyncMinutes.Text.Trim(), [ref]$minutes) -or $minutes -lt 1 -or $minutes -gt 1440) {
        [void][System.Windows.MessageBox]::Show('同步间隔必须是 1–1440 之间的整数分钟。', '个人工作台'); return
    }
    if ([int]$script:State.settings.syncMinutes -eq $minutes) {
        $script:Ui.SettingsSyncMinutes.Text = [string]$minutes
        return
    }
    $script:State.settings.syncMinutes = $minutes
    Save-State
    Update-SyncTimerInterval
    Update-Settings
}
function Update-SettingsRdpHint {
    $u = $script:Ui
    if (-not $u.SettingsRdpHint) { return }
    Ensure-ModuleLoaded @('SessionRemote')
    $logRoot = [string]$script:State.settings.logRoot
    $hostText = $(if ($u.SettingsRdpHost) { $u.SettingsRdpHost.Text.Trim() } else { '' })
    if (-not $logRoot) {
        $u.SettingsRdpHint.Text = '请先在上方设置至少一个「日志目录」（第一个需为本地盘符路径，如 D:\TestLogs\Session），再生成 \\tsclient 镜像路径。'
        Set-DynamicForeground $u.SettingsRdpHint 'Brush.TextMuted'
        return
    }
    if ($logRoot -notmatch '^[A-Za-z]:\\') {
        $u.SettingsRdpHint.Text = '当前第一个日志目录不是本地盘符路径，无法自动映射为 \\tsclient 路径。'
        Set-DynamicForeground $u.SettingsRdpHint 'Brush.Orange'
        return
    }
    $previewHost = $(if ($hostText) { $hostText } else { '10.0.0.10' })
    try {
        $target = Get-WbRdpTargetPath -LogRoot $logRoot -HostAddress $previewHost
        $u.SettingsRdpHint.Text = "将本机盘映射进远程桌面，测试机镜像目标：$target"
        Set-DynamicForeground $u.SettingsRdpHint 'Brush.TextMuted'
    } catch {
        $u.SettingsRdpHint.Text = $_.Exception.Message
        Set-DynamicForeground $u.SettingsRdpHint 'Brush.Orange'
    }
}
function Export-SettingsRdpFile {
    Ensure-ModuleLoaded @('SessionRemote')
    $u = $script:Ui
    $hostAddr = $u.SettingsRdpHost.Text.Trim()
    if (-not $hostAddr) { [void][System.Windows.MessageBox]::Show('请填写测试机 IP 或主机名（如 10.0.0.10）。', '个人工作台'); return }
    $logRoot = [string]$script:State.settings.logRoot
    if (-not $logRoot -or $logRoot -notmatch '^([A-Za-z]):') {
        [void][System.Windows.MessageBox]::Show('请先在上方设置本地盘符上的第一个「日志目录」，以确定要映射的盘符。', '个人工作台'); return
    }
    $drive = $Matches[1].ToUpperInvariant()
    $content = New-WbRdpFileContent -HostAddress $hostAddr -DriveLetter $drive
    $dlg = New-Object Microsoft.Win32.SaveFileDialog
    $dlg.Filter = '远程桌面连接|*.rdp|所有文件|*.*'
    $safeHost = ($hostAddr -replace '[^A-Za-z0-9._-]', '_').Trim('_')
    if (-not $safeHost) { $safeHost = 'tester' }
    $dlg.FileName = "workbench-$safeHost.rdp"
    if ($dlg.ShowDialog($script:Window)) {
        [System.IO.File]::WriteAllText($dlg.FileName, $content, (New-Object System.Text.UTF8Encoding($false)))
        $u.SettingsRdpHint.Text = "已导出 .rdp：$($dlg.FileName)（已配置映射本地 $($drive): 盘）"
        Set-DynamicForeground $u.SettingsRdpHint 'Brush.Green'
    }
}
function Copy-SettingsRdpCommand([switch]$Once) {
    Ensure-ModuleLoaded @('SessionRemote')
    $u = $script:Ui
    $hostAddr = $u.SettingsRdpHost.Text.Trim()
    $srcDir = $u.SettingsRdpSourceDir.Text.Trim()
    if (-not $hostAddr) { [void][System.Windows.MessageBox]::Show('请填写测试机 IP 或主机名（如 10.0.0.10）。', '个人工作台'); return }
    if (-not $srcDir) { [void][System.Windows.MessageBox]::Show('请填写测试机日志目录（如 D:\TestLogs\Log）。', '个人工作台'); return }
    $logRoot = [string]$script:State.settings.logRoot
    if (-not $logRoot -or $logRoot -notmatch '^[A-Za-z]:\\') {
        [void][System.Windows.MessageBox]::Show('请先在上方设置本地盘符上的第一个「日志目录」。', '个人工作台'); return
    }
    $targetUnc = Get-WbRdpTargetPath -LogRoot $logRoot -HostAddress $hostAddr
    if ($Once) {
        $cmd = Get-WbRdpOnceCommand -ScriptPathOnTester 'C:\Tools\sync-to-rdp.ps1' -SourceDirOnTester $srcDir -TargetUncOnTester $targetUnc
        $message = '已复制单次同步测试命令（不会创建常驻任务；请先将 tools\sync-to-rdp.ps1 放到测试机 C:\Tools\sync-to-rdp.ps1）'
    } else {
        $cmd = Get-WbRdpRegisterCommand -ScriptPathOnTester 'C:\Tools\sync-to-rdp.ps1' -SourceDirOnTester $srcDir -TargetUncOnTester $targetUnc -IntervalSeconds 60
        $message = '已复制测试机常驻命令（默认扫描最近 14 天、最多 3 层目录；请先将 tools\sync-to-rdp.ps1 放到测试机 C:\Tools\sync-to-rdp.ps1）'
    }
    try {
        [System.Windows.Clipboard]::SetText($cmd)
        $u.SettingsRdpHint.Text = "$message。目标：$targetUnc"
        Set-DynamicForeground $u.SettingsRdpHint 'Brush.Green'
    } catch {
        [void][System.Windows.MessageBox]::Show('复制命令失败：' + $_.Exception.Message, '个人工作台')
    }
}
function Ensure-WbRuntimeLibraryLoaded {
    if (('Workbench.Runtime.PathProbeService' -as [type]) -and ('Workbench.Runtime.TaskRowItem' -as [type])) { return }
    $dll = [IO.Path]::Combine($script:AppDir, 'lib\Workbench.Runtime.dll')
    if (-not [IO.File]::Exists($dll)) {
        throw "找不到运行库：$dll，请运行 tools\build-native-dlls.ps1 -Targets Runtime。"
    }
    Add-Type -Path $dll
}

function Sync-SettingsRootRows {
    if ($null -eq $script:SettingsRootRows) {
        $script:SettingsRootRows = [Collections.ObjectModel.ObservableCollection[Workbench.Runtime.SettingsRootRow]]::new()
        $script:Ui.SettingsRootGrid.ItemsSource = $script:SettingsRootRows
    }
    $rows = $script:SettingsRootRows
    $roots = @(Get-WbLogRoots $script:State)
    $index = @{}
    foreach ($row in $rows) { $index[$row.Path] = $row }
    for ($i = 0; $i -lt $roots.Count; $i++) {
        $path = $roots[$i]
        if ($i -lt $rows.Count -and $rows[$i].Path -eq $path) { continue }
        if ($index.ContainsKey($path)) { $rows.Move($rows.IndexOf($index[$path]), $i) }
        else { $rows.Insert($i, [Workbench.Runtime.SettingsRootRow]::new($path)) }
    }
    while ($rows.Count -gt $roots.Count) { $rows.RemoveAt($rows.Count - 1) }
    $script:SettingsRowsByPath = @{}
    foreach ($row in $rows) {
        $key = [Workbench.Runtime.PathProbeService]::NormalizePathKey($row.Path)
        $script:SettingsRowsByPath[$key] = $row
    }
}

function Update-SettingsProbeSummary {
    $control = $script:Ui.SettingsTest
    $count = $script:SettingsRootRows.Count
    $counts = @{}
    foreach ($row in $script:SettingsRootRows) { $counts[$row.StatusText]++ }
    $color = 'Brush.TextMuted'
    if (!$count) { $control.Text = '尚未设置；只扫描已选目录及其子目录中的 session*.dat。' }
    elseif ($counts['可访问'] -eq $count) {
        $control.Text = "$count 个日志目录均可访问"
        $color = 'Brush.Green'
    } else {
        $parts = foreach ($status in '可访问','检查中…','无法访问','超时','探测队列繁忙') {
            if ($counts[$status]) { "$($counts[$status]) 个$status" }
        }
        $control.Text = "$count 个日志目录，" + ($parts -join '，')
        if ($counts['无法访问'] -or $counts['超时'] -or $counts['探测队列繁忙']) { $color = 'Brush.Orange' }
    }
    Set-DynamicForeground $control $color
}

function Update-SettingsPlanHint($Result) {
    $hint = $script:Ui.SettingsPlanHint
    $color = 'Brush.TextMuted'
    if (!$Result) {
        $hint.Text = '解析 session 日志里的 <Script> 时，先在这个目录（含子目录）按同名 JSON 查找，再回退到所选 JSON 目录和日志目录。'
    } elseif ($Result.State -eq 'Accessible') {
        $hint.Text = '目录可以访问；解析日志脚本时优先在这里（含子目录）查找同名 JSON。'
        $color = 'Brush.Green'
    } else {
        $hint.Text = "$($Result.StatusText)：$($Result.Path)"
        if ($Result.State -ne 'Pending') { $color = 'Brush.Orange' }
    }
    Set-DynamicForeground $hint $color
}

function Test-SettingsCallbackReady {
    $dispatcher = $script:Window.Dispatcher
    return (!$script:Closed -and $dispatcher -and !$dispatcher.HasShutdownStarted -and
        !$dispatcher.HasShutdownFinished -and $script:PagesLoaded['Settings'])
}

function Receive-SettingsProbes {
    $changed = $false
    foreach ($res in $script:PathProbeService.DrainResults()) {
        try {
            if (!(Test-SettingsCallbackReady) -or $res.Generation -ne $script:SettingsProbeGen) { continue }
            $key = [Workbench.Runtime.PathProbeService]::NormalizePathKey($res.Path)
            if ($res.Tag -eq 'PlanRoot' -and $key -eq [Workbench.Runtime.PathProbeService]::NormalizePathKey($script:State.settings.planRoot)) {
                Update-SettingsPlanHint $res
            } elseif ($res.Tag -eq 'LogRoot') {
                $row = $script:SettingsRowsByPath[$key]
                if ($row -and $row.ApplyResult($res, $script:SettingsProbeGen)) { $changed = $true }
            }
        } catch { Write-AppLog ('目录探测回填失败：' + $_.Exception.Message) }
    }
    if ($script:PathProbeTimer -and !$script:PathProbeService.HasPendingWork) { $script:PathProbeTimer.Stop() }
    if ($changed -and (Test-SettingsCallbackReady)) { Update-SettingsProbeSummary }
}

function Start-SettingsProbes([switch]$OnlyIfExpired, [switch]$ForceRefresh) {
    if (!$script:PathProbeService) {
        Ensure-WbRuntimeLibraryLoaded
        $script:PathProbeService = [Workbench.Runtime.PathProbeService]::new()
    }
    $svc = $script:PathProbeService
    $plan = ([string]$script:State.settings.planRoot).Trim()
    if ($OnlyIfExpired -and !$ForceRefresh -and $null -ne $script:SettingsRootRows) {
        $expired = $plan -and $svc.IsCacheExpired($plan)
        foreach ($row in $script:SettingsRootRows) {
            if ($svc.IsCacheExpired($row.Path)) { $expired = $true; break }
        }
        if (!$expired) {
            if ($script:PathProbeTimer -and !$svc.HasPendingWork) { $script:PathProbeTimer.Stop() }
            return
        }
    } else { Sync-SettingsRootRows }
    $script:SettingsProbeGen = $svc.NextGeneration()
    foreach ($row in $script:SettingsRootRows) {
        $res = $svc.Submit($row.Path, $script:SettingsProbeGen, [bool]$ForceRefresh, 'LogRoot')
        [void]$row.ApplyResult($res, $script:SettingsProbeGen)
    }
    if ($plan) { Update-SettingsPlanHint ($svc.Submit($plan, $script:SettingsProbeGen, [bool]$ForceRefresh, 'PlanRoot')) }
    else { Update-SettingsPlanHint $null }
    Update-SettingsProbeSummary
    if ($svc.HasPendingWork) {
        if (!$script:PathProbeTimer) {
            $script:PathProbeTimer = [Windows.Threading.DispatcherTimer]::new()
            $script:PathProbeTimer.Interval = [TimeSpan]::FromMilliseconds(50)
            $script:PathProbeTimer.Add_Tick({ Receive-SettingsProbes })
        }
        $script:PathProbeTimer.Start()
    } elseif ($script:PathProbeTimer) { $script:PathProbeTimer.Stop() }
}

function Set-SettingsFolderInitialPath($Dialog, [string]$Candidate) {
    $localPath = ''
    if ($script:PathProbeService -and $script:PathProbeService.TryGetCachedAccessibleLocalPath($Candidate, [ref]$localPath)) {
        $Dialog.SelectedPath = $localPath
    }
}

function Start-SettingsFolder([string]$Path, [bool]$Create) {
    if (!$script:SettingsFolderLauncher) {
        Ensure-WbRuntimeLibraryLoaded
        $script:SettingsFolderLauncher = [Workbench.Runtime.ShellFolderLauncher]::new()
    }
    if (!$script:SettingsFolderTimer) {
        $script:SettingsFolderTimer = [Windows.Threading.DispatcherTimer]::new()
        $script:SettingsFolderTimer.Interval = [TimeSpan]::FromMilliseconds(50)
        $script:SettingsFolderTimer.Add_Tick({
            try {
                $errors = $script:SettingsFolderLauncher.DrainErrors()
                if (!$script:SettingsFolderLauncher.HasPendingWork) { $script:SettingsFolderTimer.Stop() }
                if ($errors.Count -and (Test-SettingsCallbackReady)) {
                    [void][Windows.MessageBox]::Show($errors[0], '个人工作台')
                }
            } catch { Write-AppLog ('目录启动结果处理失败：' + $_.Exception.Message) }
        })
    }
    if ($script:SettingsFolderLauncher.TryOpen($Path, $Create)) { $script:SettingsFolderTimer.Start() }
    else { [void][Windows.MessageBox]::Show('打开目录队列繁忙，请稍后重试。', '个人工作台') }
}

function Stop-WbLaunchAndProbeServices {
    if ($script:PathProbeTimer) { $script:PathProbeTimer.Stop() }
    if ($script:SettingsFolderTimer) { $script:SettingsFolderTimer.Stop() }
    if ($script:PathProbeService) { $script:PathProbeService.Dispose() }
    if ($script:SettingsFolderLauncher) { $script:SettingsFolderLauncher.Dispose() }
    if (Get-Command Stop-WbLinksSupport -ErrorAction SilentlyContinue) { Stop-WbLinksSupport }
}

function Add-SettingsRoot([string]$Path) {
    $path = Convert-WbLogRootPath $Path
    if (-not $path) { [void][System.Windows.MessageBox]::Show('请选择日志目录。', '个人工作台'); return }
    $roots = @(Get-WbLogRoots $script:State)
    if (@($roots | Where-Object { [string]$_ -ieq $path }).Count -gt 0) {
        Update-Settings -ForceRefresh
        return
    }
    Set-WbLogRoots -State $script:State -Roots (@($roots) + @($path))
    Reset-SyncCache
    Save-State
    Update-Settings -ForceRefresh
    Start-SyncScan $true
}
function Remove-SettingsRoot {
    $selected = $script:Ui.SettingsRootGrid.SelectedItem
    if ($null -eq $selected) { [void][System.Windows.MessageBox]::Show('请先在列表中选择要移除的日志目录。', '个人工作台'); return }
    if ([System.Windows.MessageBox]::Show($script:Window, "移除日志目录「$($selected.Path)」？不会删除磁盘上的文件。", '个人工作台', 'YesNo', 'Question') -ne 'Yes') { return }
    $roots = @(Get-WbLogRoots $script:State | Where-Object { [string]$_ -ine [string]$selected.Path })
    Set-WbLogRoots -State $script:State -Roots $roots
    Reset-SyncCache
    Save-State
    Update-Settings -ForceRefresh
    if ($roots.Count -gt 0) { Start-SyncScan $true }
}
function Open-SettingsRoot {
    $selected = $script:Ui.SettingsRootGrid.SelectedItem
    $path = $(if ($null -ne $selected) { [string]$selected.Path } else { '' })
    Start-SettingsFolder $path $false
}
function Update-Settings([switch]$ForceRefresh) {
    if ($script:ContentRendered -and -not (Test-WbUiVisible)) { $script:UiDirty.Settings = $true; return }
    if (-not $script:PagesLoaded['Settings']) { return }
    $u = $script:Ui
    $u.SettingsPlanRoot.Text = [string]$script:State.settings.planRoot
    $u.SettingsSyncMinutes.Text = [string]$script:State.settings.syncMinutes
    Start-SettingsProbes -ForceRefresh:$ForceRefresh
    Set-GridItems $u.SettingsSourceGrid @(Get-SettingsSourceRows)
    $sourceCount = @($script:State.settings.sessionSources).Count
    $mirrorPath = $(if ($script:State.settings.logRoot) { [System.IO.Path]::Combine([string]$script:State.settings.logRoot, '_wb_remote') + '\<测试机IP或主机名>' } else { '尚未设置本地日志目录' })
    $u.SettingsSourceHint.Text = "共 $sourceCount 个来源；镜像位置：$mirrorPath。使用当前 Windows 登录身份或 cmdkey 预配置凭据，应用不保存密码。"
    $last = '尚未检查'
    if ($script:State.lastSync) { $last = ([datetimeoffset]::Parse([string]$script:State.lastSync)).LocalDateTime.ToString('yyyy-MM-dd HH:mm') }
    $u.SettingsLast.Text = '上次检查：' + $last
    $msgs = @($script:State.syncMessages)
    $u.SettingsMessages.Text = $(if ($msgs.Count -eq 0) { '（暂无）' } else { ($msgs -join "`r`n") })
    $rec = switch ([string]$script:Load.RecoveryNotice) {
        'Recovered' { '主状态文件曾无法读取，当前数据已从备份恢复。' }
        'RecoveryRequired' { '状态文件和备份均无法读取。自动保存已暂停，请先备份并手动修复数据文件。' }
        'CorruptNoBackup' { '状态文件无法读取且没有可用备份，已新建空状态。' }
        default { '' }
    }
    $u.SettingsRecovery.Text = $rec
    $u.SettingsRecovery.Visibility = $(if ($rec) { 'Visible' } else { 'Collapsed' })
    $u.SettingsDataPath.Text = '数据位置：' + $script:StateDir
    $u.SettingsDataPath.ToolTip = $script:StateDir
    if ($u.SettingsAutoArchiveOnDone) {
        $script:UpdatingFilters = $true
        try { $u.SettingsAutoArchiveOnDone.IsChecked = [bool]$script:State.settings.autoArchiveOnDone } finally { $script:UpdatingFilters = $false }
    }
    $script:UpdatingSettings = $true
    try {
        if ($u.SettingsCloseBehavior) {
            $closeMode = if ([bool]$script:State.settings.confirmClose) { 'Ask' } elseif ([bool]$script:State.settings.closeToTray) { 'Tray' } else { 'Exit' }
            foreach ($item in @($u.SettingsCloseBehavior.Items)) {
                if ([string]$item.Tag -eq $closeMode) { $u.SettingsCloseBehavior.SelectedItem = $item; break }
            }
        }
        $u.SettingsNotifyPopup.IsChecked = [bool]$script:State.settings.notifyPopup
        $u.SettingsNotifyFlash.IsChecked = [bool]$script:State.settings.notifyFlash
        $u.SettingsNotifyBalloon.IsChecked = [bool]$script:State.settings.notifyBalloon
    } finally { $script:UpdatingSettings = $false }
    Update-SettingsRdpHint
    Update-StatusBar
    $script:UiDirty.Settings = $false
}
function Update-SettingsSyncStatus {
    if (-not $script:PagesLoaded['Settings']) { return }
    $u = $script:Ui
    if ($null -eq $u -or $null -eq $u.SettingsLast) { return }
    $sourceCount = @($script:State.settings.sessionSources).Count
    $mirrorPath = $(if ($script:State.settings.logRoot) { [System.IO.Path]::Combine([string]$script:State.settings.logRoot, '_wb_remote') + '\<测试机IP或主机名>' } else { '尚未设置本地日志目录' })
    $u.SettingsSourceHint.Text = "共 $sourceCount 个来源；镜像位置：$mirrorPath。使用当前 Windows 登录身份或 cmdkey 预配置凭据，应用不保存密码。"
    $last = '尚未检查'
    if ($script:State.lastSync) { $last = ([datetimeoffset]::Parse([string]$script:State.lastSync)).LocalDateTime.ToString('yyyy-MM-dd HH:mm') }
    $u.SettingsLast.Text = '上次检查：' + $last
    if ($null -ne $u.SettingsMessages) {
        $msgs = @($script:State.syncMessages)
        $u.SettingsMessages.Text = $(if ($msgs.Count -eq 0) { '（暂无）' } else { ($msgs -join "`r`n") })
    }
    if ($null -ne $u.SettingsSourceGrid -and $null -ne $u.SettingsSourceGrid.ItemsSource) {
        $statuses = $script:State.settings.syncSourceStatus
        foreach ($row in @($u.SettingsSourceGrid.ItemsSource)) {
            if ($null -eq $row -or -not $row.PSObject.Properties['StatusText']) { continue }
            $source = $null
            if ($row.PSObject.Properties['Id']) {
                $source = @($script:State.settings.sessionSources | Where-Object { [string]$_.id -eq [string]$row.Id })[0]
            }
            if ($null -eq $source) {
                $rowName = $(if ($row.PSObject.Properties['Name']) { [string]$row.Name } else { '' })
                $rowUnc = $(if ($row.PSObject.Properties['UncRoot']) { [string]$row.UncRoot } else { '' })
                $source = @($script:State.settings.sessionSources | Where-Object {
                    ([string]$_.name -eq $rowName -and [string]$_.uncRoot -eq $rowUnc) -or (-not [string]::IsNullOrEmpty($rowUnc) -and [string]$_.uncRoot -eq $rowUnc)
                })[0]
            }
            if ($null -eq $source) { continue }
            $statusText = '尚未检查'
            if ($null -ne $statuses -and $statuses.ContainsKey([string]$source.id)) {
                $status = $statuses[[string]$source.id]
                if ($status.Ok) { $statusText = "正常：复制 $($status.Copied)，跳过 $($status.Skipped)" }
                else { $statusText = "失败：$($status.ErrorCategory) [$($status.ErrorCode)]" }
            }
            $row.StatusText = $statusText
        }
        if ($null -ne $u.SettingsSourceGrid.Items -and $null -ne $u.SettingsSourceGrid.Items.PSObject.Methods['Refresh']) {
            $u.SettingsSourceGrid.Items.Refresh()
        }
    }
    Update-StatusBar
}
function Save-SettingsRoot {
    $roots = @(Get-WbLogRoots $script:State)
    if ($roots.Count -eq 0) { [void][System.Windows.MessageBox]::Show('请先选择至少一个日志目录。', '个人工作台'); return }
    Update-SyncTimerInterval
    Update-Settings -ForceRefresh
    Start-SyncScan $true
}
function Save-SettingsPlanRoot {
    $planRoot = $script:Ui.SettingsPlanRoot.Text.Trim()
    if ([string]$script:State.settings.planRoot -cne $planRoot) { Invalidate-NandInput }
    $script:State.settings.planRoot = $planRoot
    Save-State
    Update-Settings -ForceRefresh
}
function Initialize-Settings {
    Ensure-ModuleLoaded @('SessionRemote')
    $u = $script:Ui
    $u.SettingsRootAdd.Add_Click({
            Add-Type -AssemblyName System.Windows.Forms
            $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
            try {
                $dlg.Description = '选择要添加的日志目录'
                $selected = $script:Ui.SettingsRootGrid.SelectedItem
                $initial = $(if ($null -ne $selected) { [string]$selected.Path } else { [string]$script:State.settings.logRoot })
                Set-SettingsFolderInitialPath $dlg $initial
                if ($dlg.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) { Add-SettingsRoot $dlg.SelectedPath }
            } finally { $dlg.Dispose() }
        })
    $u.SettingsOpen.Add_Click({ Open-SettingsRoot })
    $u.SettingsRootRemove.Add_Click({ Remove-SettingsRoot })
    $u.SettingsRootGrid.Add_SelectionChanged({
            $hasSelection = $null -ne $script:Ui.SettingsRootGrid.SelectedItem
            $script:Ui.SettingsOpen.IsEnabled = $hasSelection
            $script:Ui.SettingsRootRemove.IsEnabled = $hasSelection
        })
    $u.SettingsSave.Add_Click({ Save-SettingsRoot })
    $u.SettingsSyncMinutes.Add_LostFocus({ Save-SettingsSyncMinutes })
    $u.SettingsSyncMinutes.Add_KeyDown({
            param($s, $e)
            if ($e.Key -eq [System.Windows.Input.Key]::Enter) { Save-SettingsSyncMinutes; $e.Handled = $true }
        })
    $u.SettingsSourceGrid.Add_SelectionChanged({ param($s, $e) Select-SettingsSourceRow $s.SelectedItem })
    $u.SettingsSourceNew.Add_Click({ Clear-SettingsSourceEditor; $u.SettingsSourceName.Focus() })
    $u.SettingsSourceSave.Add_Click({ [void](Save-SettingsSource) })
    $u.SettingsSourceCheck.Add_Click({ [void](Save-SettingsSource -CheckNow) })
    $u.SettingsSourceTest.Add_Click({ [void](Save-SettingsSource -CheckNow) })
    $u.SettingsSourceDelete.Add_Click({ Remove-SettingsSource })
    $u.SettingsSourceCred.Add_Click({ Set-SettingsSourceCredential })
    $u.SettingsRdpHost.Add_TextChanged({ Update-SettingsRdpHint })
    $u.SettingsRdpSourceDir.Add_TextChanged({ Update-SettingsRdpHint })
    $u.SettingsRdpExport.Add_Click({ Export-SettingsRdpFile })
    $u.SettingsRdpOnceCmd.Add_Click({ Copy-SettingsRdpCommand -Once })
    $u.SettingsRdpCopyCmd.Add_Click({ Copy-SettingsRdpCommand })
    $u.SettingsPlanBrowse.Add_Click({
            Add-Type -AssemblyName System.Windows.Forms
            $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
            try {
                $dlg.Description = '选择存放测试 JSON 脚本的目录'
                Set-SettingsFolderInitialPath $dlg $script:Ui.SettingsPlanRoot.Text
                if ($dlg.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) {
                    $script:Ui.SettingsPlanRoot.Text = $dlg.SelectedPath
                    Save-SettingsPlanRoot
                }
            } finally { $dlg.Dispose() }
        })
    $u.SettingsPlanSave.Add_Click({ Save-SettingsPlanRoot })
    $u.SettingsPlanRoot.Add_KeyDown({
            param($s, $e)
            if ($e.Key -eq [System.Windows.Input.Key]::Enter) { Save-SettingsPlanRoot; $e.Handled = $true }
        })
    $u.SettingsOpenData.Add_Click({ Start-SettingsFolder $script:StateDir $true })
    $u.SettingsCopyPath.Add_Click({
            try { [System.Windows.Clipboard]::SetText($script:StateDir) }
            catch { [void][System.Windows.MessageBox]::Show('复制路径失败：' + $_.Exception.Message, '个人工作台') }
        })
    if ($u.SettingsAutoArchiveOnDone) {
        $saveAutoArchive = {
            if ($script:UpdatingFilters) { return }
            $script:State.settings.autoArchiveOnDone = [bool]$script:Ui.SettingsAutoArchiveOnDone.IsChecked
            Save-State
            Update-StatusBar
        }
        $u.SettingsAutoArchiveOnDone.Add_Checked($saveAutoArchive)
        $u.SettingsAutoArchiveOnDone.Add_Unchecked($saveAutoArchive)
    }
    foreach ($pair in @(
            @('notifyPopup', $u.SettingsNotifyPopup),
            @('notifyFlash', $u.SettingsNotifyFlash), @('notifyBalloon', $u.SettingsNotifyBalloon)
        )) {
        $pair[1].Tag = $pair[0]
        $handler = {
            param($s, $e)
            if ($script:UpdatingSettings) { return }
            $script:State.settings[[string]$s.Tag] = [bool]$s.IsChecked
            Save-State
        }
        $pair[1].Add_Checked($handler)
        $pair[1].Add_Unchecked($handler)
    }
    $u.SettingsCloseBehavior.Add_SelectionChanged({
            param($s, $e)
            if ($script:UpdatingSettings -or $null -eq $s.SelectedItem) { return }
            switch (Get-ComboSelectedTag $s 'Ask') {
                'Ask' { $script:State.settings.confirmClose = $true }
                'Tray' { $script:State.settings.confirmClose = $false; $script:State.settings.closeToTray = $true }
                'Exit' { $script:State.settings.confirmClose = $false; $script:State.settings.closeToTray = $false }
            }
            Save-State
        })
    $u.SettingsTestNotify.Add_Click({
            Initialize-Notifications
            if (Get-Command Show-CompletionPopup -ErrorAction SilentlyContinue) {
                [void](Show-CompletionPopup -Title '测试提醒' -TaskTitle '个人工作台提醒预览' -Detail '这是一张驻留提醒卡片，点击「知道了」或「查看待办」关闭。' -Status 'Done')
            }
        })
    Clear-SettingsSourceEditor
}

$script:SyncCode = @'
param($roots, $stateDir, $stateJson, $cache, $appDir, $nowIso, $sourceFingerprint)
$ErrorActionPreference = 'Stop'
foreach ($m in 'NandParser', 'NandTiming', 'TaskStore', 'SessionSync', 'SessionRemote') { . (Join-Path $appDir ($m + '.ps1')) }
$state = ConvertTo-WbHashtable (ConvertFrom-Json -InputObject $stateJson)
$now = [datetimeoffset]::Parse($nowIso)
$roots = @($roots | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) })
$root = $(if ($roots.Count -gt 0) { [string]$roots[0] } else { '' })
$remote = Invoke-WbRemoteMirror -Root $root -State $state -Now $now
$res = Invoke-WbSyncScan -Roots $roots -State $state -Now $now -Cache $cache
$res.SourceResults = @($remote.SourceResults)
$res.SourceFingerprint = $sourceFingerprint
$res.Notes = @($remote.Notes) + @($res.Notes)
if (-not $remote.Ok) {
    $res.Ok = $false
    if (-not $res.Message) { $res.Message = '部分内网测试机来源拉取失败；已保留上次可用镜像' }
}
$updates = @{}
$pending = @{}
$autoMergedIds = @($res.AutoMerged | ForEach-Object { [string]$_.TaskId })
foreach ($t in @($state.tasks)) {
    if ($t.kind -ne 'NandEta' -or $null -eq $t.binding) { continue }
    if (@($res.Updated) -contains $t.id) {
        $updates[$t.id] = @{
            due = $t.due; lastEventTime = $t.binding.lastEventTime; eta = $t.binding.eta; lastAutoUpdate = $t.lastAutoUpdate
            timingVersion = $t.binding.timingVersion
            etaKind = $t.binding.etaKind; provisionalEta = $t.binding.provisionalEta
            unknownStages = @($t.binding.unknownStages); knownSeconds = $t.binding.knownSeconds; externalWaitSeconds = $t.binding.externalWaitSeconds
        }
    }
    $pending[$t.id] = @{
        pending = $t.binding.pending; pendingSession = $t.binding.pendingSession; pendingConflict = [bool]$t.binding.pendingConflict
        segments = $(if ($autoMergedIds -contains [string]$t.id) { @($t.binding.segments) } else { $null })
    }
}
$res.TaskUpdates = $updates
$res.Pending = $pending
$res.Root = $root
$res.Roots = @($roots)
$res.StateDir = $stateDir
$res.SignatureCache = $res.UpdatedCache
$res
'@
function Get-WbSyncFingerprint {
    Get-WbSyncInputFingerprint -State $script:State -Roots @(Get-WbLogRoots $script:State) -StateDir $script:StateDir
}
function Reset-SyncCache {
    $script:Sync.Cache = @{}
    $script:Sync.CacheScope = $null
    $script:Sync.Generation++
}
function Remove-SyncResources($Ps, $Rs, $Async, [switch]$Cancel) {
    if ($Ps) {
        if ($Cancel -and $Async) {
            try { if (-not $Async.IsCompleted) { $Ps.Stop() } } catch { }
            try { [void]$Ps.EndInvoke($Async) } catch { }
        }
        try { $Ps.Dispose() } catch { Write-AppLog ('释放检查 PowerShell 失败：' + $_.Exception.Message) }
    }
    if ($Rs) { try { $Rs.Dispose() } catch { Write-AppLog ('释放检查 Runspace 失败：' + $_.Exception.Message) } }
}
function Stop-SyncScan {
    try { Remove-SyncResources $script:Sync.Ps $script:Sync.Rs $script:Sync.Async -Cancel }
    finally { Clear-SyncJob }
}
function Clear-SyncJob {
    if ($script:SyncCompletionTimer) { $script:SyncCompletionTimer.Stop() }
    $script:Sync.Busy = $false; $script:Sync.Async = $null; $script:Sync.Ps = $null; $script:Sync.Rs = $null; $script:Sync.Round = $null
}
function Update-SyncTimerInterval {
    if (-not $script:SyncTimer) { return }
    $minutes = 30
    if ($null -ne $script:State.settings.syncMinutes) { $minutes = [int]$script:State.settings.syncMinutes }
    if ($minutes -lt 1) { $minutes = 1 }
    if ($minutes -gt 1440) { $minutes = 1440 }
    $script:SyncTimer.Interval = [TimeSpan]::FromMinutes($minutes)
}
function Start-SyncScan([bool]$Manual) {
    $roots = @(Get-WbLogRoots $script:State)
    if ($roots.Count -eq 0) {
        if ($Manual) { [void][System.Windows.MessageBox]::Show('请先在「设置」中至少选择一个日志目录。', '个人工作台') }
        return
    }
    if ($script:Sync.Busy) { if ($Manual) { $script:Ui.StatusText.Text = '正在检查，请稍候…' }; return }
    $rs = $null; $ps = $null; $async = $null
    try {
        Ensure-ModuleLoaded @('SessionSync')
        # 进程内只尝试一次：重启后复用磁盘上的签名缓存，避免对所有绑定 session 重新全文读取。
        # 命中与否仍由下方范围比对与扫描内的 rootsDomain / bindingDomain 校验决定。
        if (-not $script:Sync.CacheLoaded) {
            $script:Sync.CacheLoaded = $true
            try {
                $persisted = Load-WbSyncCache -Dir $script:StateDir
                if ($null -ne $persisted -and $null -eq $script:Sync.CacheScope -and @($script:Sync.Cache.Keys).Count -eq 0) {
                    $script:Sync.Cache = $persisted.Cache
                    $script:Sync.CacheScope = $persisted.Scope
                }
            } catch { Write-AppLog ('读取签名缓存失败：' + $_.Exception.Message) }
        }
        $fingerprint = Get-WbSyncFingerprint
        $scope = ConvertTo-Json -InputObject @((Get-WbPathKey $script:StateDir), $roots) -Depth 3 -Compress
        if ($script:Sync.CacheScope -cne $scope) { Reset-SyncCache; $script:Sync.CacheScope = $scope }
        # 本轮只分析冻结状态，不读取可能不同步的磁盘状态；签名表同样隔离。
        $cache = $script:Sync.Cache.Clone()
        foreach ($name in @('analyzed', 'headers')) { if ($cache[$name] -is [hashtable]) { $cache[$name] = $cache[$name].Clone() } }
        $stateJson = ConvertTo-Json -InputObject $script:State -Depth 10 -Compress
        $rs = [runspacefactory]::CreateRunspace()
        $rs.Open()
        $ps = [powershell]::Create()
        $ps.Runspace = $rs
        [void]$ps.AddScript($script:SyncCode).AddArgument([string[]]$roots).AddArgument($script:StateDir).AddArgument($stateJson).AddArgument($cache).AddArgument($script:AppDir).AddArgument([datetimeoffset]::Now.ToString('o')).AddArgument($fingerprint)
        $async = $ps.BeginInvoke()
        $script:Sync.Async = $async; $script:Sync.Ps = $ps; $script:Sync.Rs = $rs; $script:Sync.Busy = $true
        $script:Sync.Round = @{ Fingerprint = $fingerprint; Generation = $script:Sync.Generation }
        $script:SyncCompletionTimer.Start()
        Update-StatusBar
    } catch {
        Remove-SyncResources $ps $rs $async -Cancel
        Clear-SyncJob
        Write-AppLog ('无法启动检查：' + $_.Exception.Message)
        Set-SyncFailure ('无法启动检查：' + $_.Exception.Message)
        Request-TaskUiRefresh -IncludeSettings -Status
    }
}
function Set-SyncFailure([string]$Message) {
    $changed = ($script:State.lastSyncOk -ne $false -or @($script:State.syncMessages).Count -ne 1 -or $script:State.syncMessages[0] -cne $Message)
    $script:State.lastSync = [datetimeoffset]::Now.ToString('o'); $script:State.lastSyncOk = $false
    $script:State.syncMessages = @($Message); $script:State.lastUpdated = 0
    if ($changed -or $script:StateNeedsSave) { Save-State }
}
function Get-WbSourceStatusSignature($Status) {
    $items = @()
    if ($Status -is [hashtable]) {
        foreach ($id in @($Status.Keys | Sort-Object)) {
            $item = $Status[$id]
            $items += @{ id = $id; name = $item.Name; ok = $item.Ok; copied = $item.Copied; skipped = $item.Skipped; category = $item.ErrorCategory; code = $item.ErrorCode; message = $item.Message }
        }
    }
    return ConvertTo-Json -InputObject $items -Depth 8 -Compress
}
function Test-SyncSourceStatusChanged($Previous, $Current) {
    if ($null -eq $Previous) { return $true }
    foreach ($name in @('SourceId', 'Name', 'Ok', 'Copied', 'Skipped', 'ErrorCategory', 'ErrorCode', 'Message')) {
        if ($Previous[$name] -cne $Current[$name]) { return $true }
    }
    return $false
}
function Get-WbTaskUiSignature {
    $rows = @(
        foreach ($t in @($script:State.tasks)) {
            if ($null -eq $t) { continue }
            [ordered]@{
                id = [string]$t.id; kind = [string]$t.kind; title = [string]$t.title
                due = [string]$t.due; done = [bool]$t.done; status = [string]$t.status
                archived = [bool]$t.archived; priority = [int]$t.priority
                tags = (@($t.tags) -join ',')
                pending = $(if ($t.binding) { [string]$t.binding.pending } else { '' })
                pendingSession = $(if ($t.binding) { [string]$t.binding.pendingSession } else { '' })
                pendingConflict = $(if ($t.binding) { [bool]$t.binding.pendingConflict } else { $false })
                eta = $(if ($t.binding) { [string]$t.binding.eta } else { '' })
                etaKind = $(if ($t.binding) { [string]$t.binding.etaKind } else { '' })
                knownSeconds = $(if ($t.binding) { $t.binding.knownSeconds } else { $null })
                externalWaitSeconds = $(if ($t.binding) { $t.binding.externalWaitSeconds } else { $null })
                completionDetectedAt = $(if ($t.binding) { [string]$t.binding.completionDetectedAt } else { '' })
            }
        }
    )
    return (ConvertTo-Json -InputObject $rows -Depth 4 -Compress)
}

function Complete-SyncScan {
    $ps = $script:Sync.Ps
    if ($null -eq $ps) { return }
    $round = $script:Sync.Round
    $res = $null; $err = ''
    try {
        $out = $ps.EndInvoke($script:Sync.Async)
        if (@($out).Count -eq 1) { $res = @($out)[0] } else { $err = '后台返回结果数不正确' }
        foreach ($e in $ps.Streams.Error) { $err = ($err + ' ' + $e.ToString()).Trim() }
    } catch { $err = $_.Exception.Message }
    finally {
        Remove-SyncResources $ps $script:Sync.Rs $script:Sync.Async
        Clear-SyncJob
    }
    $tasksSigBefore = $null
    $currentRoots = @(Get-WbLogRoots $script:State)
    # 过时结果连错误也不覆盖当前状态。
    if ($round.Generation -ne $script:Sync.Generation -or $round.Fingerprint -cne (Get-WbSyncFingerprint)) { Update-StatusBar; return }
    if ($null -eq $res -or $err) {
        Set-SyncFailure "检查失败：$err"
    }
    else {
        $resultRoots = @($res.Roots)
        $rootsMatch = ($resultRoots.Count -eq $currentRoots.Count)
        if ($rootsMatch) {
            for ($i = 0; $i -lt $currentRoots.Count; $i++) {
                if ([string]$resultRoots[$i] -ne [string]$currentRoots[$i]) { $rootsMatch = $false; break }
            }
        }
        if ([string]$res.StateDir -ne [string]$script:StateDir -or -not $rootsMatch -or [string]$res.SourceFingerprint -cne $round.Fingerprint) { Update-StatusBar; return }

        $tasksSigBefore = Get-WbTaskUiSignature
        $beforePending = @{}
        foreach ($id in @($res.Pending.Keys)) {
            $task = Find-WbTask $script:State $id
            if ($task -and $task.binding) { $beforePending[$id] = @{ pending = $task.binding.pending; pendingSession = $task.binding.pendingSession } }
        }
        $beforeBusiness = ConvertTo-Json -InputObject @{ pending = $beforePending; source = (Get-WbSourceStatusSignature $script:State.settings.syncSourceStatus); ok = $script:State.lastSyncOk; messages = @($script:State.syncMessages) } -Depth 20 -Compress
        $taskBackups = @{}
        $backupIds = New-Object 'System.Collections.Generic.HashSet[string]'
        foreach ($id in @($res.Pending.Keys)) { [void]$backupIds.Add([string]$id) }
        foreach ($id in @($res.TaskUpdates.Keys)) { [void]$backupIds.Add([string]$id) }
        foreach ($completed in @($res.Completed)) { if ($completed.TaskId) { [void]$backupIds.Add([string]$completed.TaskId) } }
        foreach ($id in @($backupIds)) {
            $task = Find-WbTask $script:State $id
            if ($null -eq $task) { continue }
            $copy = $task.Clone()
            if ($task.binding -is [hashtable]) { $copy.binding = $task.binding.Clone() }
            $taskBackups[[string]$id] = $copy
        }
        $shownBackup = $script:State.shown.Clone()
        $hadSourceStatus = $script:State.settings.ContainsKey('syncSourceStatus')
        $sourceStatusBackup = @{}
        if ($hadSourceStatus -and $script:State.settings.syncSourceStatus -is [hashtable]) {
            foreach ($id in @($script:State.settings.syncSourceStatus.Keys)) {
                $value = $script:State.settings.syncSourceStatus[$id]
                $sourceStatusBackup[[string]$id] = $(if ($value -is [hashtable]) { $value.Clone() } else { $value })
            }
        }
        $syncBackup = @{
            lastSync = $script:State.lastSync; lastSyncOk = $script:State.lastSyncOk
            syncMessages = @($script:State.syncMessages); lastUpdated = $script:State.lastUpdated
        }

        $businessChanged = ($script:State.lastSyncOk -ne [bool]$res.Ok)
        foreach ($status in @($res.SourceResults)) {
            $id = [string]$status.SourceId
            if (Test-SyncSourceStatusChanged $script:State.settings.syncSourceStatus[$id] $status) { $businessChanged = $true }
            $script:State.settings.syncSourceStatus[$id] = $status
        }
        $n = 0
        foreach ($id in @($res.TaskUpdates.Keys)) {
            $u = $res.TaskUpdates[$id]
            $task = Find-WbTask $script:State $id
            if ($null -eq $task -or $task.done -or $null -eq $task.binding) { continue }
            # 停用自动同步的任务只在「原本没有截止时间、本轮补齐数据」时写入，避免一直不计入统计。
            $fillDue = (-not $task.autoSync -and [string]::IsNullOrWhiteSpace([string]$task.due) -and -not [string]::IsNullOrWhiteSpace([string]$u.due))
            $clearProvisionalDue = ($task.binding.etaKind -eq 'provisional' -and $u.etaKind -eq 'provisional' -and $task.due -and -not $u.due)
            if (-not $task.autoSync -and -not $fillDue -and -not $clearProvisionalDue) { continue }
            $task.due = $u.due; $task.lastAutoUpdate = $u.lastAutoUpdate
            $task.binding.lastEventTime = $u.lastEventTime; $task.binding.eta = $u.eta
            $task.binding.timingVersion = $u.timingVersion
            $task.binding.etaKind = $u.etaKind; $task.binding.provisionalEta = $u.provisionalEta
            $task.binding.unknownStages = @($u.unknownStages)
            $task.binding.knownSeconds = $u.knownSeconds; $task.binding.externalWaitSeconds = $u.externalWaitSeconds
            $n++
        }
        foreach ($id in @($res.Pending.Keys)) {
            $task = Find-WbTask $script:State $id
            if ($null -eq $task -or $task.done -or $null -eq $task.binding) { continue }
            $p = $res.Pending[$id]
            # 显式写入 null，允许本轮清除已解决的 pending / pendingSession。
            if ($task.binding.pending -cne $p.pending -or $task.binding.pendingSession -cne $p.pendingSession -or [bool]$task.binding.pendingConflict -ne $p.pendingConflict) {
                $businessChanged = $true
                $task.binding.pending = $p.pending; $task.binding.pendingSession = $p.pendingSession
                $task.binding.pendingConflict = $p.pendingConflict
            }
            if ($null -ne $p.segments) { $task.binding.segments = @($p.segments); $businessChanged = $true }
        }
        $msgs = @($res.Notes)
        if (-not $res.Ok) { $msgs = @($res.Message) + $msgs }
        elseif ($n -gt 0) { $msgs = @("本次更新了 $n 项待办的截止状态") + $msgs }
        if (-not $res.Ok -and (($msgs -join "`n") -cne (@($script:State.syncMessages) -join "`n"))) { $businessChanged = $true }
        $script:State.lastSync = $res.CheckedAt; $script:State.lastSyncOk = [bool]$res.Ok
        $script:State.syncMessages = $msgs; $script:State.lastUpdated = $n

        $dispatch = New-Object 'System.Collections.Generic.List[object]'
        foreach ($completed in @($res.Completed)) {
            $key = Set-NandCompletionSeen ([string]$completed.TaskId) ([string]$completed.Status) ([string]$completed.LastEventTime)
            if ($key) { $dispatch.Add(@{ Key = $key; Event = $completed }); $businessChanged = $true }
            if ($completed.Status -eq 'Done') {
                $task = Find-WbTask $script:State ([string]$completed.TaskId)
                $prior = $taskBackups[[string]$completed.TaskId]
                if ($task.binding.completionDetectedAt -cne $prior.binding.completionDetectedAt) { $businessChanged = $true }
            }
        }
        $afterPending = @{}
        foreach ($id in @($res.Pending.Keys)) {
            $task = Find-WbTask $script:State $id
            if ($task -and $task.binding) { $afterPending[$id] = @{ pending = $task.binding.pending; pendingSession = $task.binding.pendingSession } }
        }
        $afterBusiness = ConvertTo-Json -InputObject @{ pending = $afterPending; source = (Get-WbSourceStatusSignature $script:State.settings.syncSourceStatus); ok = $script:State.lastSyncOk; messages = @($script:State.syncMessages) } -Depth 20 -Compress
        $needsSave = ($n -gt 0 -or $businessChanged -or @($res.Completed).Count -gt 0 -or @($res.AutoMerged).Count -gt 0 -or $beforeBusiness -cne $afterBusiness -or $script:StateNeedsSave -or $script:LastSyncSaveUtc -eq [datetimeoffset]::MinValue -or ([datetimeoffset]::UtcNow - $script:LastSyncSaveUtc).TotalMinutes -ge 30)
        $neededBefore = $script:StateNeedsSave
        $script:Sync.SaveFailed = $false
        try {
            if ($needsSave) {
                Save-CurrentState
                $script:LastSyncSaveUtc = [datetimeoffset]::UtcNow
            }
        }
        catch {
            $script:Sync.SaveFailed = $true
            $script:StateNeedsSave = $neededBefore
            $script:State.shown.Clear()
            foreach ($k in @($shownBackup.Keys)) { $script:State.shown[$k] = $shownBackup[$k] }
            foreach ($id in @($taskBackups.Keys)) {
                $task = Find-WbTask $script:State $id
                if ($null -eq $task) { continue }
                $backup = $taskBackups[$id]
                foreach ($k in @($task.Keys)) {
                    if (-not $backup.ContainsKey($k)) { [void]$task.Remove($k) }
                }
                foreach ($k in @($backup.Keys)) {
                    if ($k -eq 'binding') { continue }
                    $task[$k] = $backup[$k]
                }
                if ($task.binding -is [hashtable] -and $backup.binding -is [hashtable]) {
                    foreach ($bk in @($task.binding.Keys)) {
                        if (-not $backup.binding.ContainsKey($bk)) { [void]$task.binding.Remove($bk) }
                    }
                    foreach ($bk in @($backup.binding.Keys)) { $task.binding[$bk] = $backup.binding[$bk] }
                } else {
                    $task['binding'] = $backup.binding
                }
            }
            if ($hadSourceStatus) { $script:State.settings.syncSourceStatus = $sourceStatusBackup }
            else { [void]$script:State.settings.Remove('syncSourceStatus') }
            $script:State.lastSync = $syncBackup.lastSync; $script:State.lastSyncOk = $syncBackup.lastSyncOk
            $script:State.syncMessages = @('同步结果保存失败，已回滚本轮修改：' + $_.Exception.Message)
            $script:State.lastUpdated = 0
            Write-AppLog ('同步结果保存失败：' + $_.Exception.Message)
            if ($script:Ui.StatusText) { $script:Ui.StatusText.Text = '同步结果保存失败，已回滚本轮修改' }
        }
        if (-not $script:Sync.SaveFailed) {
            # 保存前输入域是本轮实际分析的门槛；不把应用结果后的绑定当成已分析。
            if ($null -ne $res.UpdatedCache) { $script:Sync.Cache = $res.UpdatedCache }
            # 签名缓存随状态目录落盘，重启后不必对所有绑定 session 重新全文读取。
            try { [void](Save-WbSyncCache -Dir $script:StateDir -Cache $script:Sync.Cache -Scope ([string]$script:Sync.CacheScope)) }
            catch { Write-AppLog ('保存签名缓存失败：' + $_.Exception.Message) }
            foreach ($item in $dispatch) {
                $completed = $item.Event
                Publish-NandCompletionNotification ([string]$completed.TaskId) ([string]$completed.Title) ([string]$completed.Status) ([string]$completed.LastEventTime)
            }
        }
    }
    $taskStateChanged = ($null -ne $tasksSigBefore -and -not $script:Sync.SaveFailed -and $tasksSigBefore -cne (Get-WbTaskUiSignature))
    if ($taskStateChanged -or $script:Sync.SaveFailed) {
        Request-TaskUiRefresh -IncludeSettings -Status
    } else {
        Update-SettingsSyncStatus
        Request-WbUiRefresh -Status
    }
}

function Update-VisibleUiTimer {
    if (-not $script:ContentRendered) { return }
    if (Test-WbUiVisible) {
        $now = [datetimeoffset]::Now
        [void](Test-WbLocalDateRollover $now)
        [void](Test-WbTimeBoundaryCrossed 'Overview' $now)
        [void](Test-WbTimeBoundaryCrossed 'Todo' $now)
        Invoke-WbFlushUiDirty
        $script:UiTimer.Start()
        if ($script:PageWarmupQueue.Count -and -not $script:Closed) { $script:PageWarmupTimer.Start() }
    } else {
        $script:UiTimer.Stop()
        if ($script:PageWarmupTimer) { $script:PageWarmupTimer.Stop() }
    }
}

# ------------------------------ 到期提醒 ------------------------------
function Set-ReminderTimerInterval([datetimeoffset]$Due) {
    # 一般按下个到期点唤醒；低频绝对时间重校验应对系统睡眠和校时。
    $ms = ($Due - [datetimeoffset]::Now).TotalMilliseconds
    $script:ReminderTimer.Interval = [TimeSpan]::FromMilliseconds([Math]::Max(20.0, [Math]::Min(30000.0, $ms)))
    $script:ReminderTimer.Start()
}
function Request-ReminderSchedule {
    if (-not $script:ReminderTimer) { return }
    if ($script:ReminderRetryAt) {
        $retryIn = ($script:ReminderRetryAt - [datetimeoffset]::Now).TotalMilliseconds
        if ($retryIn -gt 0) {
            $script:NextReminderDue = [datetimeoffset]::Now
            $script:ReminderTimer.Stop()
            $script:ReminderTimer.Interval = [TimeSpan]::FromMilliseconds([Math]::Max(20, $retryIn))
            $script:ReminderTimer.Start()
            return
        }
        $script:ReminderRetryAt = $null
    }
    $next = $null
    foreach ($task in @($script:State.tasks)) {
        if ($task.done -or (Test-WbProvisionalTask $task)) { continue }
        $key = [string]$task.id + '|' + [string]$task.due
        if ($script:State.shown.ContainsKey($key)) { continue }
        $due = Get-WbTaskDueOrNull $task
        if ($null -ne $due -and ($null -eq $next -or $due -lt $next)) { $next = $due }
    }
    $script:NextReminderDue = $next
    $script:ReminderTimer.Stop()
    if ($null -ne $next) { Set-ReminderTimerInterval $next }
}
function Update-Reminders {
    $now = [datetimeoffset]::Now
    $due = @(Get-WbDueReminders $script:State $now)
    if ($due.Count -eq 0) { return }
    $names = @($due | ForEach-Object { $_.title + '（' + (Get-WbTaskDue $_).LocalDateTime.ToString('MM-dd HH:mm') + '）' })
    $text = '到期提醒（' + $due.Count + '）：' + ($names -join '、')
    $prefix = ''
    if ($script:Load.RecoveryNotice -eq 'Recovered') { $prefix = '主状态文件曾无法读取，当前数据已从备份恢复。' }
    elseif ($script:Load.RecoveryNotice -eq 'RecoveryRequired') { $prefix = '状态文件和备份均无法读取，自动保存已暂停。' }
    elseif ($script:Load.RecoveryNotice -eq 'CorruptNoBackup') { $prefix = '状态文件无法读取且没有可用备份，已新建空状态。' }
    if ($prefix) { $text = $prefix + ' ' + $text }
    $script:Ui.StripText.Text = $text
    $script:Ui.StripPanel.Visibility = 'Visible'
    # 启动后立即保存也会提前唤醒提醒计时器。通知不可用时保留待提醒键，稍后再试。
    if (-not $script:IsAutomatedRun -and -not $script:NotifyInitialized) {
        Initialize-Notifications
        if (-not $script:NotifyInitialized) {
            $script:ReminderRetryAt = [datetimeoffset]::Now.AddSeconds(30)
            return
        }
    }
    $oldKeys = @{}; foreach ($key in @($script:State.shown.Keys)) { $oldKeys[[string]$key] = $true }
    Register-WbShown $script:State $due $now
    try { Save-CurrentState }
    catch {
        foreach ($task in $due) {
            $key = [string]$task.id + '|' + [string]$task.due
            if (-not $oldKeys.ContainsKey($key)) { [void]$script:State.shown.Remove($key) }
        }
        Write-AppLog ('到期提醒保存失败：' + $_.Exception.Message)
        # 防止持久化故障时每个 dispatcher tick 都重试；保留待提醒状态后稍后重试。
        $script:ReminderRetryAt = [datetimeoffset]::Now.AddSeconds(2)
        $script:ReminderTimer.Stop()
        $script:ReminderTimer.Interval = [TimeSpan]::FromSeconds(2)
        $script:ReminderTimer.Start()
        return
    }
    $script:ReminderRetryAt = $null
    if (Get-Command Send-WbNotification -ErrorAction SilentlyContinue) {
        foreach ($task in $due) {
            $detail = '到期时间：' + (Get-WbTaskDue $task).LocalDateTime.ToString('yyyy-MM-dd HH:mm')
            Send-WbNotification -Title '到期提醒' -TaskTitle ([string]$task.title) -Detail $detail -TaskId ([string]$task.id) -Status 'Due'
        }
    }
}
function Hide-Strip { $script:Ui.StripPanel.Visibility = 'Collapsed' }

# ------------------------------ 主窗口接线 ------------------------------
$script:UiNamesShell = @(
    'RootLayout', 'TitleBar', 'TitleBarHint', 'WinMinimize', 'WinMaximize', 'WinClose',
    'SidebarColumn', 'SidebarNavPanel', 'SidebarHeaderRow', 'SidebarSectionLabel', 'SidebarDailyGroup', 'SidebarToolsHeader', 'SidebarToolsLabel', 'SidebarToolsGroup',
    'SidebarToggle', 'SidebarToggleDivider', 'SidebarToggleChevron', 'SidebarToggleChevronCollapsed',
    'SidebarFooterPanel', 'SidebarFooterCaption',
    'NavOverview', 'NavNand', 'NavBake', 'NavUsedBlocks', 'NavSchedule', 'NavTodo', 'NavSettings', 'NavDppm', 'NavUsage', 'NavLinks',
    'NavTextOverview', 'NavTextNand', 'NavTextBake', 'NavTextUsedBlocks', 'NavTextSchedule', 'NavTextTodo', 'NavTextSettings', 'NavTextDppm', 'NavTextUsage', 'NavTextLinks',
    'NavTodoBadge', 'NavTodoBadgeText', 'ThemeToggle',
    'StripPanel', 'StripText', 'StripView', 'StripOk',
    'PageOverview', 'OverviewTitle', 'OvNand', 'OvBake', 'OvCheck', 'OvNew',
    'KpiTodayCard', 'KpiWeekCard', 'KpiOverdueCard', 'KpiToday', 'KpiWeek', 'KpiOverdue', 'KpiOverdueBar',
    'OverviewSort', 'OvUndoBar', 'OvUndoText', 'OvUndoBtn', 'OvQuickArchiveBtn', 'OvUndoClose',
    'OvPersonalRow', 'OvSplitterRow', 'OvTestRow', 'OvTestTitle', 'OvTestCard', 'OvPersonalTitle', 'OvPersonalCard',
    'OverviewGrid', 'OverviewTestGrid', 'OverviewEmpty', 'OverviewTestEmpty',
    'PageNand', 'PageBake', 'PageUsedBlocks', 'PageSchedule', 'PageTodo', 'PageSettings', 'PageDppm', 'PageUsage', 'PageLinks',
    'StatusText', 'StatusRight',
    'QuickJumpOverlay', 'QuickJumpCard', 'QuickJumpInput', 'QuickJumpPlaceholder', 'QuickJumpList', 'QuickJumpEmpty'
)
$script:UiNamesByPage = @{
    Nand = @(
        'NandAdd', 'NandResume', 'NandRecalc', 'NandJson', 'NandBrowse', 'NandWait',
        'NandSessionTitle', 'NandRemove', 'NandClear', 'NandSessionGrid', 'NandSessionEmpty',
        'NandEta', 'NandEtaSub', 'NandDie', 'NandFlow', 'NandObserved', 'NandObservedSub', 'NandTotal', 'NandTotalSub', 'NandLast', 'NandLastSub',
        'NandBind', 'NandBindConfirm', 'NandStageGrid', 'NandStageEmpty', 'NandSplitGrid', 'NandDiagSection', 'NandDiagToggle', 'NandDiagPanel', 'NandDetail'
    )
    Bake = @(
        'BakeTabStage', 'BakeTabFixed', 'BakeSample', 'BakePutDate', 'BakePutTime', 'BakeNow',
        'BakeStagePanel', 'BakeStageTemp', 'BakeEa', 'BakeTargetTemp', 'BakeTargetDuration', 'BakeTargetUnit',
        'BakePrevOn', 'BakePrevTemp', 'BakePrevDuration', 'BakePrevUnit', 'BakeFixedPanel', 'BakeFixedTemp',
        'BakeCustomTemp', 'BakeFixedCondition', 'BakeHours', 'BakeMinutes', 'BakeHeading', 'BakePreview',
        'BakeDetails', 'BakeGuide', 'BakeWarningPanel', 'BakeWarning', 'BakeSave', 'BakeNew', 'BakeView'
    )
    Dppm = @(
        'DppmTarget', 'DppmConfidence', 'DppmExample', 'DppmTotal', 'DppmDefective',
        'DppmEstimate', 'DppmIntervals', 'DppmVerdicts', 'DppmAddToBatch', 'DppmBatchError', 'DppmModelWarning', 'DppmSample', 'DppmSampleError',
        'DppmFile', 'DppmLoad', 'DppmSave', 'DppmRemoveRow', 'DppmClearAll', 'DppmBatchConfidence', 'DppmGrid',
        'DppmSummary', 'DppmRecordMessage', 'DppmFileMessage',
        'DppmConfidencePreset60', 'DppmConfidencePreset90', 'DppmConfidencePreset95', 'DppmConfidencePreset99',
        'DppmRateValue', 'DppmValue', 'DppmUpperValue', 'DppmUpperConfidence', 'DppmVerdictValue',
        'DppmSampleTargetValue', 'DppmSampleCountValue', 'DppmSampleCriterion', 'DppmSampleInfo',
        'DppmRecordCount', 'DppmSelectAll', 'DppmSplitProbe',
        'DppmHeaderRightSlot', 'DppmSaveAs', 'DppmZeroPromptText', 'DppmVerdictPill',
        'DppmSingleCard', 'DppmZeroCard', 'DppmSingleKpiStrip', 'DppmZeroKpiStrip',
        'DppmSummaryBatches', 'DppmSummaryTotal', 'DppmSummaryDefective', 'DppmSummaryRate',
        'DppmSummaryDppm', 'DppmSummaryUpper', 'DppmSummaryPass'
    )
    Usage = @()
    Links = @()
    UsedBlocks = @()
    Schedule = @()
    Todo = @(
        'TodoFilterAll', 'TodoFilterToday', 'TodoFilterWeek', 'TodoFilterOverdue', 'TodoSearch',
        'TodoStatusFilter', 'TodoTagFilter', 'TodoSort', 'TodoSelectAllDone',
        'TodoActionBar', 'TodoSelectionHint', 'TodoSetInProgress', 'TodoSetNotStarted',
        'TodoUndoBar', 'TodoUndoText', 'TodoUndoBtn', 'TodoQuickArchiveBtn', 'TodoUndoClose',
        'TodoArchiveToggle', 'TodoNew', 'TodoBakeNew', 'TodoEdit', 'TodoNand', 'TodoArchive', 'TodoUnarchive',
        'TodoDelete', 'TodoArchiveBanner', 'TodoArchiveBannerText',
        'TodoListTitle', 'TodoListCard', 'TodoGrid', 'TodoEmpty'
    )
    Settings = @(
        'SettingsRootGrid', 'SettingsRootAdd', 'SettingsRootRemove', 'SettingsOpen', 'SettingsLast', 'SettingsSave',
        'SettingsTest', 'SettingsMessages', 'SettingsRecovery', 'SettingsDataPath', 'SettingsOpenData', 'SettingsCopyPath',
        'SettingsPlanRoot', 'SettingsPlanBrowse', 'SettingsPlanSave', 'SettingsPlanHint', 'SettingsAutoArchiveOnDone',
        'SettingsCloseBehavior', 'SettingsNotifyPopup', 'SettingsNotifyFlash', 'SettingsNotifyBalloon', 'SettingsTestNotify',
        'SettingsSyncMinutes', 'SettingsSourceGrid', 'SettingsSourceName', 'SettingsSourceUnc',
        'SettingsSourceEnabled', 'SettingsSourceJson', 'SettingsSourceNew', 'SettingsSourceSave',
        'SettingsSourceDelete', 'SettingsSourceTest', 'SettingsSourceCheck', 'SettingsSourceHint',
        'SettingsSourceUser', 'SettingsSourcePassword', 'SettingsSourceNoPassword', 'SettingsSourceCred',
        'SettingsRdpHost', 'SettingsRdpSourceDir', 'SettingsRdpExport', 'SettingsRdpOnceCmd', 'SettingsRdpCopyCmd', 'SettingsRdpHint'
    )
}
function Get-UiElementsForScope($Scope, [string[]]$Names) {
    $missing = @()
    foreach ($n in $Names) {
        $v = $Scope.FindName($n)
        if ($null -eq $v) { $missing += $n } else { $script:Ui[$n] = $v }
    }
    return ,$missing
}

# 首帧后才排队。每轮只做一个步骤，把输入、布局和绘制优先权还给 Dispatcher。
function Start-WbPageWarmup {
    if ($env:WB_DISABLE_IDLE_PRELOAD -eq '1' -or $script:PageWarmupTimer -or $script:Closed -or -not $script:ContentRendered) { return }
    $script:PageWarmupQueue = [Collections.Generic.Queue[object]]::new()
    foreach ($page in @('Todo', 'Nand', 'Bake', 'Settings', 'Links', 'Usage', 'Dppm')) {
        $script:PageWarmupQueue.Enqueue(@('Mount', $page))
        if ($page -eq 'Usage') { $script:PageWarmupQueue.Enqueue(@('Module', $page)) }
        $script:PageWarmupQueue.Enqueue(@('Init', $page))
        if ($page -eq 'Todo') {
            $script:PageWarmupQueue.Enqueue(@('List', $page))
            $script:PageWarmupQueue.Enqueue(@('Rows', $page))
            # 每次扩展几行，分摊 DataGrid 绑定触发的后续布局工作。
            for ($height = 220; $height -lt $script:Ui.PageOverview.ActualHeight; $height += 110) {
                $script:PageWarmupQueue.Enqueue(@('Layout', $page, $height))
            }
        }
        $script:PageWarmupQueue.Enqueue(@('Layout', $page))
    }
    $timer = [Windows.Threading.DispatcherTimer]::new([Windows.Threading.DispatcherPriority]::ApplicationIdle)
    $timer.Interval = [TimeSpan]::FromMilliseconds(12)
    $timer.Add_Tick({
        param($sender, $e)
        $sender.Stop()
        if ($script:Closed -or -not (Test-WbUiVisible)) { return }
        if ($script:Window.IsEnabled -and [Windows.Input.Mouse]::LeftButton -eq 'Released') {
            $step, $page, $height = $script:PageWarmupQueue.Peek()
            try {
                Invoke-WbPageWarmupStep $step $page $height
                if ($step -ne 'Rows' -or -not $script:TodoDraft) { [void]$script:PageWarmupQueue.Dequeue() }
            } catch {
                # 后续步骤跳过失败页，实际点击时仍可重新加载。
                Write-AppLog ("页面预热失败 ($step $page)：" + $_.Exception.Message)
                if ($page -eq 'Todo') { $script:TodoDraft = $null }
                while ($script:PageWarmupQueue.Count -and $script:PageWarmupQueue.Peek()[1] -eq $page) {
                    [void]$script:PageWarmupQueue.Dequeue()
                }
            }
        }
        if ($script:PageWarmupQueue.Count -and -not $script:Closed -and (Test-WbUiVisible)) { $sender.Start() }
    })
    $script:PageWarmupTimer = $timer
    if (Test-WbUiVisible) {
        # 首帧后先留出约 0.6 秒纯交互窗口再开始空闲预热，避免窗口刚出现时立即抢占点击。
        $bootDelay = [Windows.Threading.DispatcherTimer]::new([Windows.Threading.DispatcherPriority]::ApplicationIdle)
        $bootDelay.Interval = [TimeSpan]::FromMilliseconds(600)
        $bootDelay.Add_Tick({
            param($sender, $e)
            $sender.Stop()
            if (-not $script:Closed -and (Test-WbUiVisible)) { $script:PageWarmupTimer.Start() }
        })
        $script:PageWarmupStartTimer = $bootDelay
        $bootDelay.Start()
    }
}

# 首帧后把提醒、托盘通知与后台同步拆开错峰执行；每个回调只做一件事，且用 ApplicationIdle 让出输入优先级。
function Start-WbStaggeredStartupTasks {
    if ($script:Closed -or $script:StartupTaskTimer) { return }
    $script:StartupTaskQueue = [Collections.Generic.Queue[object]]::new()
    foreach ($item in @(
        @{ DueMs = 2500; Name = 'TrayNotify'; Run = [Action] { Initialize-Notifications } },
        @{ DueMs = 4000; Name = 'Reminder'; Run = [Action] { try { Update-Reminders; Request-ReminderSchedule } catch { Write-AppLog ('初始化提醒失败：' + $_.Exception.Message) } } },
        @{ DueMs = 5500; Name = 'SyncScan'; Run = [Action] { if (@(Get-WbLogRoots $script:State).Count -gt 0) { try { Start-SyncScan $false } catch { } } } }
    )) { [void]$script:StartupTaskQueue.Enqueue($item) }
    if ($script:TraeTimer -and -not $script:IsAutomatedRun) {
        $script:StartupTaskQueue.Enqueue(@{ DueMs = 7000; Name = 'TraeAuto'; Run = [Action] { Start-WbTraeBackground } })
    }
    # 后台职责不随窗口隐藏暂停。直接等待下一项到期，避免每 100 ms 空轮询。
    $script:StartupTaskSw = [Diagnostics.Stopwatch]::StartNew()
    $timer = [Windows.Threading.DispatcherTimer]::new([Windows.Threading.DispatcherPriority]::ApplicationIdle)
    $timer.Interval = [TimeSpan]::FromMilliseconds($script:StartupTaskQueue.Peek().DueMs)
    $timer.Add_Tick({
        param($sender, $e)
        $sender.Stop()
        if ($script:Closed) { return }
        if ($script:StartupTaskQueue.Count -gt 0 -and $script:StartupTaskSw.Elapsed.TotalMilliseconds -ge $script:StartupTaskQueue.Peek().DueMs) {
            $job = $script:StartupTaskQueue.Dequeue()
            try { $job.Run.Invoke() } catch { Write-AppLog ('启动后任务失败 (' + $job.Name + ')：' + $_.Exception.Message) }
        }
        if ($script:StartupTaskQueue.Count -gt 0 -and -not $script:Closed) {
            $delay = $script:StartupTaskQueue.Peek().DueMs - $script:StartupTaskSw.Elapsed.TotalMilliseconds
            $sender.Interval = [TimeSpan]::FromMilliseconds([math]::Max(100.0, $delay))
            $sender.Start()
        } else { $script:StartupTaskSw.Stop() }
    })
    $script:StartupTaskTimer = $timer
    $timer.Start()
}

function Stop-WbStaggeredStartupTasks {
    if ($script:StartupTaskTimer) { $script:StartupTaskTimer.Stop() }
    if ($script:StartupTaskQueue) { $script:StartupTaskQueue.Clear() }
    if ($script:StartupTaskSw) { $script:StartupTaskSw.Stop() }
}

function Invoke-WbPageWarmupStep([string]$Step, [string]$Page, [double]$Height = 0) {
    if ($script:PagesLoaded[$Page] -or $script:CurrentPage -eq $Page) { return }
    switch ($Step) {
        'Mount' { Ensure-PageLoaded $Page -MountOnly }
        'Module' { Ensure-WbUsagePresentationModule }
        'Init' { Ensure-PageLoaded $Page -PrepareOnly }
        'List' {
            # 控制首次过滤和排序占用的时间。归档记录不占默认列表的预建额度。
            $active = 0
            foreach ($task in $script:State.tasks) {
                if ($task.archived) { continue }
                $active++
                if ($active -gt 100) { return }
            }
            Update-Todo -PrepareOnly
        }
        'Rows' {
            $draft = $script:TodoDraft
            if (-not $draft -or $script:UiDirty.Todo) { $script:TodoDraft = $null; return }
            $slice = [Diagnostics.Stopwatch]::StartNew()
            while ($draft.Index -lt $draft.Tasks.Count) {
                $task = $draft.Tasks[$draft.Index++]
                if ($task) { $draft.Rows.Add((New-TodoRow $task $draft.Now $false)) }
                if ($slice.ElapsedMilliseconds -ge 16) { return }
            }
            $script:TodoDraft = $null
            Complete-TodoRefresh $draft.Rows $draft.Now $draft.Views $draft.Archived -PrepareOnly
            $script:TodoReady = $true
        }
        'Layout' {
            # 只测量未显示的根控件，不切换导航、焦点或可见性。
            $root = $script:PageScopes[$Page]
            $size = $script:Ui.PageOverview.RenderSize
            if ($root -and $root -ne $script:Window -and $size.Width -gt 0 -and $size.Height -gt 0) {
                if ($Height -gt 0) { $size.Height = [Math]::Min($Height, $size.Height) }
                $root.Measure($size)
            }
        }
    }
}

# 同一条加载路径支持空闲分步准备和点击时直接完成。首次访问才执行有副作用的操作。
function Ensure-PageLoaded([string]$PageName, [switch]$MountOnly, [switch]$PrepareOnly) {
    if ($PageName -notin @('Nand', 'Bake', 'Todo', 'Settings', 'Dppm', 'Usage', 'Links', 'UsedBlocks', 'Schedule')) { return }
    if ($script:PagesLoaded[$PageName]) { return }
    $hostGrid = $script:Ui['Page' + $PageName]
    $root = $null
    try {
        if (-not $script:PageScopes.ContainsKey($PageName)) {
            switch ($PageName) {
                'Nand' { Ensure-WbRuntimeLibraryLoaded; Ensure-ModuleLoaded @('NandParser', 'NandTiming') }
                # Bake 页的 Update-Bake 会用到 NandTiming 的 Format-WbDuration，故一并按需加载（不再拉入 NandParser）。
                'Bake' { Ensure-ModuleLoaded @('NandTiming', 'BakeTiming'); Ensure-BakePresetsLoaded }
                'Dppm' { Ensure-ModuleLoaded @('DppmCore') }
                'Usage' { . (Join-Path $script:WpfDir 'UsageSupport.ps1') }
                'Links' { . (Join-Path $script:WpfDir 'LinksSupport.ps1') }
                'UsedBlocks' { . (Join-Path $script:WpfDir 'UsedBlocksSupport.ps1') }
            }
            $names = $script:UiNamesByPage[$PageName]
            $scope = $script:Window
            $xamlPath = Join-Path $script:WpfDir ("Page$PageName.xaml")
            if ($hostGrid -and $hostGrid.Children.Count -eq 0 -and [System.IO.File]::Exists($xamlPath)) {
                # 任务 3 合并后：独立页面 XAML 以占位容器为宿主，页面根元素作为 FindName 作用域。
                $pc = New-Object System.Windows.Markup.ParserContext
                $pc.BaseUri = [Uri]::new(($script:WpfDir + '\'), [UriKind]::Absolute)
                $fs = [System.IO.File]::OpenRead($xamlPath)
                try { $pageRoot = [System.Windows.Markup.XamlReader]::Load($fs, $pc) } finally { $fs.Dispose() }
                $scope = $pageRoot
            }
            $missing = Get-UiElementsForScope $scope $names
            if ($PageName -eq 'Dppm') {
                $optional = @('DppmConfidencePreset60', 'DppmConfidencePreset90', 'DppmConfidencePreset95', 'DppmConfidencePreset99',
                    'DppmSampleTargetValue', 'DppmSampleCountValue', 'DppmSampleCriterion', 'DppmSampleInfo', 'DppmRecordCount', 'DppmSelectAll')
                $missing = @($missing | Where-Object { $_ -notin $optional })
            }
            if ($missing.Count -gt 0) { throw ("XAML 缺少 $PageName 控件：" + ($missing -join '、')) }
            $script:PageScopes[$PageName] = $scope
        }
        if ($MountOnly) { return }
        $root = $script:PageScopes[$PageName]
        # DPPM 首次访问前不向自动化树暴露编辑控件。其余页在折叠宿主中完成模板绑定。
        if (($PageName -ne 'Dppm' -or -not $PrepareOnly) -and $root -ne $script:Window -and -not $root.Parent) {
            [void]$hostGrid.Children.Add($root)
        }
        if (-not $script:PreparedPages[$PageName]) {
            switch ($PageName) {
                'Nand' { Initialize-Nand }
                'Bake' { Initialize-Bake }
                'Dppm' { Initialize-Dppm }
                'Todo' { Initialize-Todo }
                'Settings' { Initialize-Settings }
                'Usage' { Initialize-WbUsageView $root }
                'Links' { Initialize-WbLinksView $root }
                'Schedule' {
                    if (-not ('Workbench.Schedule.ScheduleView' -as [type])) {
                        $dll = Join-Path $script:AppDir 'lib\Workbench.Schedule.dll'
                        if (-not [IO.File]::Exists($dll)) { throw '缺少 Workbench.Schedule.dll，请运行 tools\build-native-dlls.ps1 -Targets Schedule。' }
                        [void][Reflection.Assembly]::LoadFrom($dll)
                    }
                    $script:ScheduleView = [Workbench.Schedule.ScheduleView]::new($root, $script:StateDir)
                    $script:ScheduleView.SetDark($script:Theme -eq 'Dark')
                }
                'UsedBlocks' { Initialize-WbUsedBlocksView $root }
            }
            $script:PreparedPages[$PageName] = $true
        }
        if ($PrepareOnly) { return }
        $script:PagesLoaded[$PageName] = $true
        switch ($PageName) {
            'Nand' { Update-NandResultSummary; Update-NandBindActions }
            'Bake' { Load-Bake $null }
            'Usage' { Initialize-WbUsageSupport $root }
            'Links' { Initialize-WbLinksSupport $root }
            'UsedBlocks' { Initialize-WbUsedBlocksSupport $root }
            'Todo' {
                $script:TodoDraft = $null
                if (-not $script:TodoReady) { $script:UiDirty.Todo = $true }
            }
            'Settings' { $script:UiDirty.Settings = $true }
        }
    } catch {
        # 不缓存半初始化控件或重复挂接事件。已完成的准备可在激活失败后复用。
        $script:PagesLoaded.Remove($PageName)
        if (-not $script:PreparedPages[$PageName]) {
            $script:PageScopes.Remove($PageName)
            if ($hostGrid -and $root -and $root.Parent -eq $hostGrid) { $hostGrid.Children.Remove($root) }
        }
        throw
    }
}

$script:QuickJumpPrevFocus = $null
$script:QuickJumpCatalog = $null

function Get-QuickJumpCatalog {
    if ($script:QuickJumpCatalog) { return $script:QuickJumpCatalog }
    $script:QuickJumpCatalog = @(
        [pscustomobject]@{ Page = 'Overview';   Title = '总览';       Group = '日常工作区'; Shortcut = 'Ctrl+1'; Icon = [string][char]0xE80F; Initials = 'zl rcgzq sy';        Keywords = 'overview zonglan home shouye dashboard 首页 主页 日常 工作区' }
        [pscustomobject]@{ Page = 'Todo';       Title = '待办';       Group = '日常工作区'; Shortcut = 'Ctrl+2'; Icon = [string][char]0xE73A; Initials = 'db rw rcgzq';        Keywords = 'todo daiban task renwu shixiang 任务 事项 提醒 日常 工作区' }
        [pscustomobject]@{ Page = 'Links';      Title = '常用网址';   Group = '日常工作区'; Shortcut = 'Ctrl+3'; Icon = [string][char]0xE71B; Initials = 'cywz wz sq rcgzq';   Keywords = 'links url changyongwangzhi wangzhi bookmark shuqian lianjie 书签 链接 日常 工作区' }
        [pscustomobject]@{ Page = 'Usage';      Title = 'AI 用量';    Group = '日常工作区'; Shortcut = 'Ctrl+4'; Icon = [string][char]0xE9D2; Initials = 'aiyl yl rcgzq';      Keywords = 'usage ai aiyongliang yongliang claude trae token cost edu feiyong 额度 费用 日常 工作区' }
        [pscustomobject]@{ Page = 'Nand';       Title = 'NAND 计时';  Group = '工程工具';   Shortcut = 'Ctrl+5'; Icon = [string][char]0xE916; Initials = 'nandjs ndjs js gcgj'; Keywords = 'nand jishi timing session eta rz rizhi shijian 日志 时间 工程 工具' }
        [pscustomobject]@{ Page = 'Bake';       Title = 'Bake 取样';  Group = '工程工具';   Shortcut = 'Ctrl+6'; Icon = [string][char]0xE9CA; Initials = 'bakeqy bkqy qy hk gcgj'; Keywords = 'bake quyang sample hongkao gaowen 烘烤 高温 工程 工具' }
        [pscustomobject]@{ Page = 'UsedBlocks'; Title = 'Block 清单'; Group = '工程工具';   Shortcut = 'Ctrl+7'; Icon = [string][char]0xE8A5; Initials = 'blockqd bqd qd blk ub gcgj'; Keywords = 'usedblocks block qingdan die ce csv huaikuai yiyong 坏块 已用 工程 工具' }
        [pscustomobject]@{ Page = 'Schedule';   Title = '项目排期';   Group = '工程工具';   Shortcut = 'Ctrl+8'; Icon = [string][char]0xE787; Initials = 'xmpq pq gt gcgj';    Keywords = 'schedule xiangmupaiqi paiqi gantt gante jihua richeng 甘特图 计划 日程 工程 工具' }
        [pscustomobject]@{ Page = 'Dppm';       Title = 'DPPM 计算';  Group = '工程工具';   Shortcut = 'Ctrl+9'; Icon = [string][char]0xE8EF; Initials = 'dppmjs dpjs js cy gcgj'; Keywords = 'dppm jisuan ppm chouyang zhixin lianglv 抽样 置信 良率 工程 工具' }
        [pscustomobject]@{ Page = 'Settings';   Title = '设置';       Group = '系统';       Shortcut = 'Ctrl+,'; Icon = [string][char]0xE713; Initials = 'sz pz xt';           Keywords = 'settings shezhi config cfg peizhi pianhao mulu tongbu 配置 偏好 目录 同步 系统' }
    )
    return $script:QuickJumpCatalog
}

function Test-QuickJumpSubsequence([string]$Text, [string]$Needle) {
    if ([string]::IsNullOrEmpty($Needle)) { return 0 }
    if ([string]::IsNullOrEmpty($Text) -or $Needle.Length -gt $Text.Length) { return -1 }
    $ti = 0
    $first = -1
    $gaps = 0
    for ($ni = 0; $ni -lt $Needle.Length; $ni++) {
        $ch = $Needle[$ni]
        $idx = $Text.IndexOf($ch, $ti)
        if ($idx -lt 0) { return -1 }
        if ($first -lt 0) { $first = $idx } else { $gaps += ($idx - $ti) }
        $ti = $idx + 1
    }
    return ($first * 2 + $gaps)
}

function Get-QuickJumpTokenScore($Item, [string]$Token) {
    $title = $Item.Title.ToLowerInvariant()
    $compactTitle = $title.Replace(' ', '')
    $group = $Item.Group.ToLowerInvariant()
    $initials = $Item.Initials.ToLowerInvariant()
    $keywords = $Item.Keywords.ToLowerInvariant()

    if ($title -eq $Token -or $compactTitle -eq $Token) { return 120 }
    if ($title.StartsWith($Token) -or $compactTitle.StartsWith($Token)) { return 105 }
    foreach ($part in $initials.Split(' ', [StringSplitOptions]::RemoveEmptyEntries)) {
        if ($part -eq $Token) { return 102 }
        if ($part.StartsWith($Token)) { return 96 }
    }
    foreach ($part in $keywords.Split(' ', [StringSplitOptions]::RemoveEmptyEntries)) {
        if ($part -eq $Token) { return 94 }
        if ($part.StartsWith($Token)) { return 88 }
    }
    if ($title.Contains($Token) -or $compactTitle.Contains($Token)) { return 82 }
    if ($group.Contains($Token)) { return 72 }
    if ($keywords.Contains($Token)) { return 68 }
    $subTitle = Test-QuickJumpSubsequence $compactTitle $Token
    if ($subTitle -ge 0) { return [Math]::Max(40, 62 - $subTitle) }
    foreach ($part in $initials.Split(' ', [StringSplitOptions]::RemoveEmptyEntries)) {
        $subInit = Test-QuickJumpSubsequence $part $Token
        if ($subInit -ge 0) { return [Math]::Max(36, 58 - $subInit) }
    }
    foreach ($part in $keywords.Split(' ', [StringSplitOptions]::RemoveEmptyEntries)) {
        $subKw = Test-QuickJumpSubsequence $part $Token
        if ($subKw -ge 0) { return [Math]::Max(30, 52 - $subKw) }
    }
    return -1
}

function Search-QuickJumpItems([string]$Query) {
    $catalog = Get-QuickJumpCatalog
    $trimmed = if ($null -eq $Query) { '' } else { $Query.Trim().ToLowerInvariant() }
    if ([string]::IsNullOrEmpty($trimmed)) { return @($catalog) }
    $tokens = @($trimmed.Split(@(' ', "`t"), [StringSplitOptions]::RemoveEmptyEntries))
    $scored = New-Object System.Collections.Generic.List[object]
    for ($idx = 0; $idx -lt $catalog.Count; $idx++) {
        $item = $catalog[$idx]
        $total = 0
        $ok = $true
        foreach ($tok in $tokens) {
            $s = Get-QuickJumpTokenScore $item $tok
            if ($s -lt 0) { $ok = $false; break }
            $total += $s
        }
        if ($ok) {
            [void]$scored.Add([pscustomobject]@{ Item = $item; Score = $total; Order = $idx })
        }
    }
    return @($scored | Sort-Object -Property @{ Expression = 'Score'; Descending = $true }, @{ Expression = 'Order'; Descending = $false } | ForEach-Object { $_.Item })
}

function Update-QuickJumpResults([string]$Query) {
    $u = $script:Ui
    if (-not $u.QuickJumpList) { return }
    $hits = @(Search-QuickJumpItems $Query)
    $u.QuickJumpList.ItemsSource = $hits
    if ($u.QuickJumpPlaceholder) {
        $u.QuickJumpPlaceholder.Visibility = $(if ([string]::IsNullOrEmpty($Query)) { 'Visible' } else { 'Collapsed' })
    }
    if ($u.QuickJumpEmpty) {
        $u.QuickJumpEmpty.Visibility = $(if ($hits.Count -eq 0) { 'Visible' } else { 'Collapsed' })
    }
    if ($hits.Count -gt 0) {
        $u.QuickJumpList.SelectedIndex = 0
        $u.QuickJumpList.ScrollIntoView($hits[0])
    }
}

function Open-QuickJump {
    $u = $script:Ui
    if (-not $u.QuickJumpOverlay) { return }
    $script:QuickJumpPrevFocus = [System.Windows.Input.Keyboard]::FocusedElement
    $u.QuickJumpOverlay.Visibility = 'Visible'
    $u.QuickJumpInput.Text = ''
    Update-QuickJumpResults ''
    [void]$u.QuickJumpInput.Focus()
    $script:Window.Dispatcher.BeginInvoke([System.Windows.Threading.DispatcherPriority]::Input, [Action] {
            if ($script:Ui.QuickJumpOverlay -and $script:Ui.QuickJumpOverlay.Visibility -eq 'Visible') {
                [void]$script:Ui.QuickJumpInput.Focus()
                $script:Ui.QuickJumpInput.SelectAll()
            }
        }) | Out-Null
}

function Close-QuickJump([bool]$RestoreFocus = $false) {
    $u = $script:Ui
    if (-not $u.QuickJumpOverlay) { return }
    $u.QuickJumpOverlay.Visibility = 'Collapsed'
    if ($RestoreFocus -and $script:QuickJumpPrevFocus) {
        try { [void]$script:QuickJumpPrevFocus.Focus() } catch { }
    }
    $script:QuickJumpPrevFocus = $null
}

function Invoke-QuickJumpSelection {
    $u = $script:Ui
    if (-not $u.QuickJumpList) { return }
    $sel = $u.QuickJumpList.SelectedItem
    if (-not $sel -and $u.QuickJumpList.Items.Count -gt 0) { $sel = $u.QuickJumpList.Items[0] }
    if ($sel -and $sel.Page) {
        Close-QuickJump -RestoreFocus $false
        Show-Page ([string]$sel.Page)
    }
}

function Initialize-ShellAndOverview {
    $u = $script:Ui
    foreach ($pair in @(@('NavOverview', 'Overview'), @('NavNand', 'Nand'), @('NavBake', 'Bake'), @('NavUsedBlocks', 'UsedBlocks'), @('NavSchedule', 'Schedule'), @('NavTodo', 'Todo'), @('NavSettings', 'Settings'), @('NavDppm', 'Dppm'), @('NavUsage', 'Usage'), @('NavLinks', 'Links'))) {
        $u[$pair[0]].Add_Checked({ param($s, $e) if (-not $script:Navigating) { Show-Page ([string]$s.Tag) } })
    }
    foreach ($card in @($u.KpiTodayCard, $u.KpiWeekCard, $u.KpiOverdueCard)) {
        $card.Add_MouseLeftButtonUp({
                param($s, $e)
                Show-Page 'Todo'; Set-TodoFilter ([string]$s.Tag); $e.Handled = $true
            })
    }
    $u.TitleBar.Add_MouseLeftButtonDown({
            param($s, $e)
            if ($e.ClickCount -eq 2) { Toggle-Maximize; $e.Handled = $true }
            elseif ($e.LeftButton -eq [System.Windows.Input.MouseButtonState]::Pressed) { try { $script:Window.DragMove() } catch { } }
        })
    $u.WinMinimize.Add_Click({ $script:Window.WindowState = [System.Windows.WindowState]::Minimized })
    $u.WinMaximize.Add_Click({ Toggle-Maximize })
    $u.WinClose.Add_Click({ $script:Window.Close() })
    $script:Window.Add_StateChanged({
            $isMax = ($script:Window.WindowState -eq [System.Windows.WindowState]::Maximized)
            $script:Ui.WinMaximize.Content = $(if ($isMax) { [string][char]0xE923 } else { [string][char]0xE922 })
            if ($script:Ui.RootLayout) {
                $script:Ui.RootLayout.BorderThickness = [System.Windows.Thickness]::new($(if ($isMax) { 0 } else { 1 }))
            }
        })
    $u.ThemeToggle.Add_Click({ Switch-Theme })
    if ($u.SidebarToggle) { $u.SidebarToggle.Add_Click({ Toggle-Sidebar }) }
    if ($u.OverviewSort) { $u.OverviewSort.Add_SelectionChanged({ if (-not $script:UpdatingFilters) { Update-Overview -ClearViewSort } }) }
    $u.StripView.Add_Click({ Show-Page 'Todo'; Set-TodoFilter 'Overdue'; Hide-Strip })
    $u.StripOk.Add_Click({ Hide-Strip })

    $u.OvNand.Add_Click({ Show-Page 'Nand' })
    $u.OvBake.Add_Click({ Show-Page 'Bake' })
    $u.OvCheck.Add_Click({ Start-SyncScan $true })
    $u.OvNew.Add_Click({ Save-Task $null })
    if ($u.OvUndoBtn) { $u.OvUndoBtn.Add_Click({ Invoke-UndoAction }) }
    if ($u.OvQuickArchiveBtn) { $u.OvQuickArchiveBtn.Add_Click({ Invoke-QuickArchiveAction }) }
    if ($u.OvUndoClose) { $u.OvUndoClose.Add_Click({ Hide-UndoToast }) }

    foreach ($g in @($u.OverviewGrid, $u.OverviewTestGrid)) {
        $g.AddHandler([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent, [System.Windows.RoutedEventHandler] { param($s, $e) Invoke-GridCheck $s $e }, $true)
        Add-GridDoubleClick $g
        Add-GridContextMenu $g
    }

    if ($u.QuickJumpOverlay) {
        $u.QuickJumpOverlay.Add_MouseLeftButtonDown({
                param($s, $e)
                if ($e.OriginalSource -eq $script:Ui.QuickJumpOverlay) {
                    Close-QuickJump -RestoreFocus $true
                    $e.Handled = $true
                }
            })
    }
    if ($u.QuickJumpInput) {
        $u.QuickJumpInput.Add_TextChanged({ Update-QuickJumpResults ([string]$script:Ui.QuickJumpInput.Text) })
    }
    if ($u.QuickJumpList) {
        $u.QuickJumpList.Add_PreviewMouseLeftButtonUp({
                param($s, $e)
                $cur = $e.OriginalSource
                while ($cur -and -not ($cur -is [System.Windows.Controls.ListBoxItem])) {
                    if ($cur -is [System.Windows.Media.Visual] -or $cur -is [System.Windows.Media.Media3D.Visual3D]) {
                        $cur = [System.Windows.Media.VisualTreeHelper]::GetParent($cur)
                    }
                    else {
                        $cur = [System.Windows.LogicalTreeHelper]::GetParent($cur)
                    }
                }
                if ($cur -is [System.Windows.Controls.ListBoxItem]) {
                    $script:Ui.QuickJumpList.SelectedItem = $cur.DataContext
                    Invoke-QuickJumpSelection
                    $e.Handled = $true
                }
            })
    }

    $script:Window.Add_PreviewKeyDown({
            param($s, $e)
            $mods = [System.Windows.Input.Keyboard]::Modifiers
            $actualKey = $(if ($e.Key -eq [System.Windows.Input.Key]::ImeProcessed) { $e.ImeProcessedKey } else { $e.Key })
            if ($mods -eq [System.Windows.Input.ModifierKeys]::Control -and $actualKey -eq [System.Windows.Input.Key]::K) {
                if ($script:Ui.QuickJumpOverlay -and $script:Ui.QuickJumpOverlay.Visibility -eq 'Visible') {
                    Close-QuickJump -RestoreFocus $true
                }
                else {
                    Open-QuickJump
                }
                $e.Handled = $true
                return
            }
            if ($script:Ui.QuickJumpOverlay -and $script:Ui.QuickJumpOverlay.Visibility -eq 'Visible' -and $mods -eq [System.Windows.Input.ModifierKeys]::None) {
                if ($e.Key -eq [System.Windows.Input.Key]::Escape) {
                    Close-QuickJump -RestoreFocus $true
                    $e.Handled = $true
                    return
                }
                if ($e.Key -eq [System.Windows.Input.Key]::Down -or $e.Key -eq [System.Windows.Input.Key]::Up) {
                    $cnt = $script:Ui.QuickJumpList.Items.Count
                    if ($cnt -gt 0) {
                        $curIdx = $script:Ui.QuickJumpList.SelectedIndex
                        if ($curIdx -lt 0) { $nextIdx = 0 }
                        elseif ($e.Key -eq [System.Windows.Input.Key]::Down) { $nextIdx = ($curIdx + 1) % $cnt }
                        else { $nextIdx = ($curIdx - 1 + $cnt) % $cnt }
                        $script:Ui.QuickJumpList.SelectedIndex = $nextIdx
                        $script:Ui.QuickJumpList.ScrollIntoView($script:Ui.QuickJumpList.Items[$nextIdx])
                    }
                    $e.Handled = $true
                    return
                }
                if ($e.Key -eq [System.Windows.Input.Key]::Return) {
                    Invoke-QuickJumpSelection
                    $e.Handled = $true
                    return
                }
            }
            if ($mods -ne [System.Windows.Input.ModifierKeys]::Control) { return }
            if ($actualKey -eq [System.Windows.Input.Key]::OemComma) {
                Show-Page 'Settings'
                $e.Handled = $true
                return
            }
            if ($actualKey -ge [System.Windows.Input.Key]::D1 -and $actualKey -le [System.Windows.Input.Key]::D9) {
                $pages = @('Overview', 'Todo', 'Links', 'Usage', 'Nand', 'Bake', 'UsedBlocks', 'Schedule', 'Dppm')
                Show-Page $pages[([int]$actualKey - [int][System.Windows.Input.Key]::D1)]
                $e.Handled = $true
            }
        })
    $script:Window.Add_KeyDown({
            param($s, $e)
            if ($e.Key -eq [System.Windows.Input.Key]::System -and $e.SystemKey -eq [System.Windows.Input.Key]::N -and [System.Windows.Input.Keyboard]::Modifiers -band [System.Windows.Input.ModifierKeys]::Control) { Save-Task $null; $e.Handled = $true; return }
            if (([System.Windows.Input.Keyboard]::Modifiers -band [System.Windows.Input.ModifierKeys]::Control) -ne 0) {
                if ($e.Key -eq [System.Windows.Input.Key]::B) { Toggle-Sidebar; $e.Handled = $true; return }
                if ($e.Key -eq [System.Windows.Input.Key]::N) { Save-Task $null; $e.Handled = $true; return }
            }
            if ($e.Key -eq [System.Windows.Input.Key]::F5) {
                if ($script:CurrentPage -eq 'Usage') { Start-WbUsageManualSync }
                elseif ($script:CurrentPage -eq 'Links' -and $script:PagesLoaded['Links']) { Reload-WbLinksFromStore }
                elseif ($script:Ui.PageNand.Visibility -eq 'Visible') { Start-NandRecalc }
                else { Update-Overview; Update-Todo; Update-Settings -ForceRefresh:($script:CurrentPage -eq 'Settings') }
                $e.Handled = $true
            }
        })
}

function Remove-NandSelectedSessions {
    $grid = $script:Ui.NandSessionGrid
    $paths = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($row in @($grid.SelectedItems)) { if ($row -and $row.Segment) { [void]$paths.Add([System.IO.Path]::GetFullPath([string]$row.Segment.SessionPath)) } }
    if ($paths.Count -eq 0 -and $grid.SelectedItem -and $grid.SelectedItem.Segment) { [void]$paths.Add([System.IO.Path]::GetFullPath([string]$grid.SelectedItem.Segment.SessionPath)) }
    if ($paths.Count -gt 0) {
        Invalidate-NandInput
        $script:Nand.Segments = @($script:Nand.Segments | Where-Object { -not $paths.Contains([System.IO.Path]::GetFullPath([string]$_.SessionPath)) })
        Stop-NandJobs; $script:Nand.Generation++; $script:Nand.Results = @(); $script:Nand.Timing = $null
        $remainingChains = @($script:Nand.Segments | ForEach-Object { [string]$_.ChainId })
        foreach ($chain in @($script:Nand.Estimates.Keys)) {
            if ($chain -notin $remainingChains) { $script:Nand.Estimates.Remove($chain) }
        }
        if ($remainingChains.Count -eq 0) { $script:Nand.SelectedChain = $null }
        elseif (-not ($remainingChains -contains [string]$script:Nand.SelectedChain)) { $script:Nand.SelectedChain = $remainingChains[0] }
        Update-NandSessionRows; Update-NandResultSummary; Clear-NandResultView
        if ($script:Nand.Segments.Count -gt 0) { Set-NandSelection 0 }
    }
}
function Initialize-Nand {
    $u = $script:Ui
    $u.NandAdd.Add_Click({ Invoke-NandFolderPickAndScan })
    $u.NandSessionGrid.Add_DragOver({
            param($sender, $e)
            if ($e.Data.GetDataPresent([System.Windows.DataFormats]::FileDrop)) { $e.Effects = [System.Windows.DragDropEffects]::Copy }
            else { $e.Effects = [System.Windows.DragDropEffects]::None }
            $e.Handled = $true
        })
    $u.NandSessionGrid.Add_Drop({
            param($sender, $e)
            $e.Handled = $true
            if (-not $e.Data.GetDataPresent([System.Windows.DataFormats]::FileDrop)) { return }
            $items = @($e.Data.GetData([System.Windows.DataFormats]::FileDrop) | Where-Object { $_ })
            $dirs = @($items | Where-Object { [System.IO.Directory]::Exists([string]$_) } | ForEach-Object { [string]$_ })
            $files = @($items | Where-Object { [System.IO.File]::Exists([string]$_) -and ([string]$_).ToLowerInvariant().EndsWith('.dat') } | ForEach-Object { [string]$_ })
            if ($dirs.Count -eq 0 -and $files.Count -eq 0) {
                Set-NandDetailState 'Warning'
                $script:Ui.NandDetail.Text = '请拖入包含 session*.dat 的文件夹。'
                return
            }
            if ($files.Count -gt 0) { Add-NandSessions ([string[]]$files) 'Continue' '' }
            if ($dirs.Count -gt 0) { Add-NandFolders ([string[]]$dirs) }
        })
    $u.NandBrowse.Add_Click({
            $dlg = New-Object Microsoft.Win32.OpenFileDialog
            $dlg.Filter = '测试 JSON|*.json|所有文件|*.*'
            $last = [string]$script:State.settings.lastJsonDir
            if ($last -and [System.IO.Directory]::Exists($last)) { $dlg.InitialDirectory = $last }
            if ($dlg.ShowDialog($script:Window)) {
                $modeChanged = -not $script:Nand.ManualJson
                $script:Nand.ManualJson = $true
                if ($modeChanged -and $script:Ui.NandJson.Text -ceq $dlg.FileName) { Invalidate-NandWork }
                $script:Ui.NandJson.Text = $dlg.FileName
                $script:State.settings.lastJsonDir = [System.IO.Path]::GetDirectoryName($dlg.FileName); Save-State
            }
        })
    $u.NandRecalc.Add_Click({ Start-NandRecalc })
    $u.NandRemove.Add_Click({ Remove-NandSelectedSessions })
    $u.NandClear.Add_Click({
            Invalidate-NandInput
            Stop-NandJobs; $script:Nand.Generation++
            $script:Nand.Segments = @(); $script:Nand.Results = @(); $script:Nand.Timing = $null; $script:Nand.Estimates = @{}
            $script:Nand.SelectedChain = $null; $script:Nand.ManualJson = $false
            $script:Ui.NandJson.Text = ''; $script:Ui.NandWait.Text = '0'
            Update-NandSessionRows; Update-NandResultSummary; Clear-NandResultView
            $script:Ui.NandDetail.Text = '请选择 session 日志和测试 JSON。'
        })
    $u.NandResume.Add_Click({
            Invalidate-NandInput
            $r = Show-ResumeDialog
            if ($null -eq $r) { return }
            if ($script:Nand.Segments.Count -eq 0) {
                $segJson = $(if ($r.Json -and [System.IO.File]::Exists([string]$r.Json)) { [string]$r.Json } else { '' })
                $script:Nand.Segments = @(New-NandSegment $r.SessionPath 'Continue' $segJson ([guid]::NewGuid().ToString('N')))
                if ($segJson) {
                    $script:Ui.NandJson.Text = $segJson
                } else {
                    if (-not ([bool]$script:Nand.ManualJson -and [System.IO.File]::Exists($script:Ui.NandJson.Text.Trim()))) {
                        $script:Nand.ManualJson = $false
                    }
                    try {
                        $planRoot = [string]$script:State.settings.planRoot
                        $sc = Find-WbSessionPlanPath (Read-WbSessionHeader $r.SessionPath) ([string]$script:Ui.NandJson.Text) $planRoot
                        if ($sc) { $script:Ui.NandJson.Text = $sc }
                    } catch { }
                }
                Update-NandSessionRows; Update-NandResultSummary; Clear-NandResultView
            } else {
                $selected = Get-NandSelection
                if ($selected -lt 0) { $selected = $script:Nand.Segments.Count - 1 }
                $chainId = [string]$script:Nand.Segments[$selected].ChainId
                if (-not $chainId) {
                    Invalidate-NandInput
                    $chainId = [guid]::NewGuid().ToString('N'); $script:Nand.Segments[$selected].ChainId = $chainId
                }
                Add-NandSessions @($r.SessionPath) $r.Relation $r.Json $chainId
                if ($r.Json) { $script:Ui.NandJson.Text = $r.Json }
                Set-NandSelection ($script:Nand.Segments.Count - 1)
                if ([System.IO.File]::Exists($script:Ui.NandJson.Text.Trim())) { Start-NandRecalc }
            }
        })
    $u.NandSessionGrid.Add_SelectionChanged({
            if ($script:Nand.UpdatingList) { return }
            Select-NandResult
        })
    $u.NandStageGrid.Add_SelectionChanged({ Update-NandDetail })
    $u.NandStageGrid.AddHandler([System.Windows.UIElement]::LostFocusEvent, [System.Windows.RoutedEventHandler] {
            param($s, $e)
            $tb = $e.OriginalSource
            if ($tb -isnot [System.Windows.Controls.TextBox] -or [string]$tb.Tag -ne 'Estimate') { return }
            if ($script:Nand.UpdatingList -or $null -eq $tb.DataContext) { return }
            $row = $tb.DataContext
            if ($row.EstimateReadOnly) { return }
            $key = [string]$row.StageKey
            $text = ([string]$tb.Text).Trim()
            $old = $(if ($row.Minutes.ContainsKey($key)) { [string]$row.Minutes[$key] } else { '' })
            if ($text -eq $old) { return }
            if (-not $text) { $row.Minutes.Remove($key) }
            else {
                $v = 0.0
                if (-not [double]::TryParse($text, [Globalization.NumberStyles]::Float, [Globalization.CultureInfo]::InvariantCulture, [ref]$v) -or $v -le 0 -or [double]::IsNaN($v) -or [double]::IsInfinity($v)) {
                    [void][System.Windows.MessageBox]::Show('请输入大于 0 的分钟数。', '个人工作台')
                    $tb.Text = $old
                    return
                }
                $row.Minutes[$key] = $v
            }
            Start-NandRecalc
        }, $true)
    $u.NandStageGrid.AddHandler([System.Windows.UIElement]::PreviewKeyDownEvent, [System.Windows.RoutedEventHandler] {
            param($s, $e)
            if ($e.OriginalSource -is [System.Windows.Controls.TextBox] -and [string]$e.OriginalSource.Tag -eq 'Estimate' -and $e.Key -eq [System.Windows.Input.Key]::Enter) {
                [void]$e.OriginalSource.MoveFocus([System.Windows.Input.TraversalRequest]::new([System.Windows.Input.FocusNavigationDirection]::Next))
                $e.Handled = $true
            }
        }, $true)
    $u.NandDiagToggle.Add_Click({
            $panel = $script:Ui.NandDiagPanel
            $section = $script:Ui.NandDiagSection
            $splitGrid = $script:Ui.NandSplitGrid
            if (-not $splitGrid -and $panel -and $panel.Parent) { $splitGrid = $panel.Parent.Parent }
            $collapsed = ($panel.Visibility -eq 'Visible')
            $vis = $(if ($collapsed) { 'Collapsed' } else { 'Visible' })
            $panel.Visibility = $vis
            if ($section) { $section.Visibility = $vis }
            if ($splitGrid -and $splitGrid.RowDefinitions.Count -ge 3) {
                $splitGrid.RowDefinitions[2].MinHeight = $(if ($collapsed) { 0 } else { 120 })
                $splitGrid.RowDefinitions[2].Height = $(if ($collapsed) { [System.Windows.GridLength]::new(0) } else { [System.Windows.GridLength]::new(1.2, [System.Windows.GridUnitType]::Star) })
                $splitGrid.RowDefinitions[1].Height = $(if ($collapsed) { [System.Windows.GridLength]::new(0) } else { [System.Windows.GridLength]::new(6) })
            }
            $script:Ui.NandDiagToggle.Content = $(if ($collapsed) { '展开诊断' } else { '收起诊断' })
        })
    $u.NandBind.Add_Click({ Bind-EtaTask })
    $u.NandBindConfirm.Add_Click({ Bind-EtaTask -ConfirmOptions })
    $u.NandJson.Add_TextChanged({ Invalidate-NandWork })
    $u.NandWait.Add_TextChanged({ Invalidate-NandWork })
    $u.NandJson.ToolTip = '测试 JSON 路径；session 头中记录的 JSON 优先。'
    $u.NandWait.ToolTip = '外部 Bake、换温等等待时间，不计入机台有效观测。'
    $u.NandEtaSub.ToolTip = ''
}

function Initialize-Todo {
    $u = $script:Ui
    $g = $u.TodoGrid
    $g.AddHandler([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent, [System.Windows.RoutedEventHandler] { param($s, $e) Invoke-GridCheck $s $e }, $true)
    Add-GridDoubleClick $g
    Add-GridContextMenu $g
    $u.TodoSearch.Add_TextChanged({ if ($script:PagesLoaded['Todo'] -and -not $script:UpdatingFilters) { Update-Todo } })
    foreach ($cb in @($u.TodoStatusFilter, $u.TodoTagFilter)) {
        if ($cb) { $cb.Add_SelectionChanged({ if ($script:PagesLoaded['Todo'] -and -not $script:UpdatingFilters) { Update-Todo } }) }
    }
    if ($u.TodoSort) { $u.TodoSort.Add_SelectionChanged({ if ($script:PagesLoaded['Todo'] -and -not $script:UpdatingFilters) { Update-Todo -ClearViewSort } }) }
    $u.TodoFilterAll.Add_Click({ Set-TodoFilter 'All' })
    $u.TodoFilterToday.Add_Click({ Set-TodoFilter 'Today' })
    $u.TodoFilterWeek.Add_Click({ Set-TodoFilter 'Week' })
    $u.TodoFilterOverdue.Add_Click({ Set-TodoFilter 'Overdue' })
    $u.TodoArchiveToggle.Add_Click({ $script:ShowArchive = -not $script:ShowArchive; Update-Todo -ClearViewSort })
    $u.TodoNew.Add_Click({ Save-Task $null })
    $u.TodoBakeNew.Add_Click({ Show-Page 'Bake'; Load-Bake $null })
    $u.TodoEdit.Add_Click({
            $t = Get-SelectedTodo
            if ($t) { if ($t.kind -eq 'Bake') { Show-Page 'Bake'; Load-Bake $t } else { Save-Task $t } }
        })
    $u.TodoNand.Add_Click({ $t = Get-SelectedTodo; if ($t -and $t.binding) { Open-Binding $t } })
    if ($u.TodoSetInProgress) {
        $u.TodoSetInProgress.Add_Click({
                $sel = @(Get-SelectedTodos)
                if ($sel.Count -gt 0) {
                    foreach ($t in $sel) { Set-WbTaskStatus $t 'InProgress' }
                    Save-State; Request-TaskUiRefresh
                }
            })
    }
    if ($u.TodoSetNotStarted) {
        $u.TodoSetNotStarted.Add_Click({
                $sel = @(Get-SelectedTodos)
                if ($sel.Count -gt 0) {
                    foreach ($t in $sel) { Set-WbTaskStatus $t 'NotStarted' }
                    Save-State; Request-TaskUiRefresh
                }
            })
    }
    if ($u.TodoSelectAllDone) {
        $u.TodoSelectAllDone.Add_Click({
                $script:UpdatingGrid = $true
                try {
                    $g = $script:Ui.TodoGrid
                    $g.UnselectAll()
                    foreach ($row in @($g.Items)) { if ($row -and $row.Done) { [void]$g.SelectedItems.Add($row) } }
                } finally { $script:UpdatingGrid = $false }
                Update-TodoActions
            })
    }
    $u.TodoArchive.Add_Click({
            $sel = @(Get-SelectedTodos | Where-Object { $_.done })
            if ($sel.Count -gt 0) { Invoke-ArchiveTasksWithUndo $sel }
        })
    if ($u.TodoUndoBtn) { $u.TodoUndoBtn.Add_Click({ Invoke-UndoAction }) }
    if ($u.TodoQuickArchiveBtn) { $u.TodoQuickArchiveBtn.Add_Click({ Invoke-QuickArchiveAction }) }
    if ($u.TodoUndoClose) { $u.TodoUndoClose.Add_Click({ Hide-UndoToast }) }
    Sync-UndoToastUi
    $u.TodoUnarchive.Add_Click({
            $sel = @(Get-SelectedTodos)
            if ($sel.Count -gt 0) {
                foreach ($t in $sel) { Set-TaskArchived $t $false }
                Request-TaskUiRefresh
            }
        })
    $u.TodoDelete.Add_Click({
            [void](Remove-TasksWithConfirm (Get-SelectedTodos))
        })
    $u.TodoGrid.Add_SelectionChanged({ if (-not $script:UpdatingGrid) { Update-TodoActions } })
}

function Write-Marker {
    if (-not $MarkerPath) { return }
    try {
        $errPath = Join-Path $script:StateDir 'error.log'
        $info = @{
            Pages = 10; Page = $script:CurrentPage; Tasks = @($script:State.tasks).Count
            Status = $script:Ui.StatusText.Text; StateDir = $script:StateDir
            Recovered = $script:Load.Recovered; RecoveryNotice = [string]$script:Load.RecoveryNotice
            SettingsRecovery = [string]$script:Ui.SettingsRecovery.Text; LoadErrors = @($script:Load.Errors)
            Strip = $script:Ui.StripText.Text; SmokeError = [string]$script:SmokeError
            NandStatus = $script:Ui.NandDetail.Text; NandRows = $script:Ui.NandStageGrid.Items.Count; NandDetail = $script:Ui.NandDetail.Text
            NandSessionRows = $script:Ui.NandSessionGrid.Items.Count
            NandJsonText = [string]$script:Ui.NandJson.Text; NandJsonAfterSwitch = [string]$script:Nand.JsonAfterSwitch
            TodoRows = (Get-TodoRowCount); OvRows = ($script:Ui.OverviewGrid.Items.Count + $script:Ui.OverviewTestGrid.Items.Count); OvBindRows = $script:Ui.OverviewTestGrid.Items.Count
            OvActiveRows = @(@($script:Ui.OverviewGrid.Items) + @($script:Ui.OverviewTestGrid.Items) | Where-Object { -not $_.Done }).Count
            OvDoneRows = @(@($script:Ui.OverviewGrid.Items) + @($script:Ui.OverviewTestGrid.Items) | Where-Object { $_.Done }).Count
            OvUndoVisible = ($script:Ui.OvUndoBar -and $script:Ui.OvUndoBar.Visibility -eq 'Visible')
            OvClickedRowRetained = $(if ($script:State.tasks.Count -gt 0) { @(@($script:Ui.OverviewGrid.Items) + @($script:Ui.OverviewTestGrid.Items) | Where-Object { $_.Task -and $_.Task.id -eq $script:State.tasks[0].id -and $_.Done }).Count -eq 1 } else { $false })
            KpiToday = [int]$script:Ui.KpiToday.Text; KpiWeek = [int]$script:Ui.KpiWeek.Text; KpiOverdue = [int]$script:Ui.KpiOverdue.Text
            Form = "$([int]$script:Window.Width)x$([int]$script:Window.Height)"
            ActualForm = "$([int]$script:Window.ActualWidth)x$([int]$script:Window.ActualHeight)"
            ClickDone = $(if ($script:State.tasks.Count -gt 0) { [bool]$script:State.tasks[0].done } else { $null })
            ClickCell = $(if ($script:Ui.OverviewGrid.Items.Count + $script:Ui.OverviewTestGrid.Items.Count -gt 0) { [bool](@($script:Ui.OverviewGrid.Items + $script:Ui.OverviewTestGrid.Items)[0].Done) } else { $null })
            NandCalcMs = $script:SmokeCalcMs; NandResultCount = @($script:Nand.Results).Count
            NandItems = @($script:Nand.ItemTexts)
            NandResultDies = @($script:Nand.Results | Where-Object { $_.Timing } | ForEach-Object { $_.Timing.Die })
            NandSelectionDies = @($script:SmokeSelectionDies); ArchiveTest = $script:SmokeArchive
            EstimateTest = $script:SmokeEstimate
            RemoteSourceTest = $script:SmokeRemote
            DppmTest = $script:SmokeDppm; DppmDetail = $script:SmokeDppmDetail
            LinksTest = $script:SmokeLinks; UsedBlocksTest = $script:SmokeUsedBlocks
            NandMultiChecks = $(if ($env:WB_NAND_MULTI_TEST) { Get-NandMultiFolderTestResult })
            Theme = $script:Theme
            ErrorLog = $(if ([System.IO.File]::Exists($errPath)) { [System.IO.File]::ReadAllText($errPath, [System.Text.Encoding]::UTF8) } else { '' })
        }
        [System.IO.File]::WriteAllText($MarkerPath, (ConvertTo-Json -InputObject $info -Depth 6), (New-Object System.Text.UTF8Encoding($false)))
    } catch { }
}

# ------------------------------ 启动 ------------------------------
try {
    $script:InitPhase = 'assembly'
    # 显式加载 PresentationCore，避免部分环境仅加载 PresentationFramework 时 RenderOptions 解析失败；
    # 启动期不再加载 System.Windows.Forms / System.Drawing（改在设置页浏览目录时按需加载）。
    Add-Type -AssemblyName PresentationCore
    Add-Type -AssemblyName PresentationFramework
    # 在创建窗口前固定本进程的渲染方式，避免默认渲染路径已创建窗口却未显示内容。
    [System.Windows.Media.RenderOptions]::ProcessRenderMode = [System.Windows.Interop.RenderMode]::SoftwareOnly
    $script:AppDir = Split-Path -Parent $PSCommandPath
    if (-not $script:AppDir) { $script:AppDir = Split-Path -Parent $MyInvocation.MyCommand.Path }
    $script:WpfDir = Join-Path $script:AppDir 'wpf'
    . (Join-Path $script:WpfDir 'WpfResources.ps1')
    Write-Diag 'boot'
    if ($ScreenshotDir -or $ThemeRegressionDir -or $env:WB_SMOKE -or $env:WB_TODO_TEST -or $env:WB_PROP1_TEST -or $env:WB_NAND_MULTI_TEST) { . (Join-Path $script:WpfDir 'TestSupport.ps1') }
    Initialize-AppShellIdentity
    Initialize-AppIcon
    # 启动期只加载 TaskStore，其余模块由首帧后的空闲任务或首次导航加载。
    . (Join-Path $script:AppDir 'TaskStore.ps1')
    # SessionRemote 在独立模块作用域中运行，也需要读取统一日志目录。
    foreach ($name in @('Convert-WbLogRootPath', 'Get-WbLogRoots')) {
        Set-Item -Path ('function:global:' + $name) -Value (Get-Item ('function:' + $name)).ScriptBlock -Force
    }
    $script:LoadedModules['TaskStore'] = $true
    $script:StateDir = Get-WbStateDir
    Write-Diag 'phase: libs'

    $script:InitPhase = 'mutex'
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hb = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($script:StateDir.ToUpperInvariant()))
        $script:NotifyMutexSuffix = (([System.BitConverter]::ToString($hb)) -replace '-', '').Substring(0, 16)
        $mutexName = 'Local\PersonalWorkbench_' + $script:NotifyMutexSuffix
    } finally { $sha.Dispose() }
    $created = $false
    $script:Mutex = New-Object System.Threading.Mutex($true, $mutexName, [ref]$created)
    if (-not $created) {
        $got = $false
        try { $got = $script:Mutex.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $got = $true }
        if (-not $got) {
            if (-not $script:IsAutomatedRun) {
                try {
                    . (Join-Path $script:WpfDir 'NotifySupport.ps1')
                    [void](Send-WbInstanceWake $script:NotifyMutexSuffix)
                } catch { Write-Diag ('单实例唤醒失败：' + $_.Exception.Message) }
            }
            exit $script:DuplicateExitCode
        }
    }

    $script:InitPhase = 'state'
    $script:Load = Load-WbState $script:StateDir
    $script:State = $script:Load.State
    $script:StateNeedsSave = (-not $script:Load.Source -or $script:Load.Recovered)

    $script:InitPhase = 'xaml'
    $prefs = Get-SavedPreferences
    Initialize-WbAppResources -WpfDir $script:WpfDir -Theme $prefs.Theme
    $pc = New-Object System.Windows.Markup.ParserContext
    $pc.BaseUri = [Uri]::new(($script:WpfDir + '\'), [UriKind]::Absolute)
    $fs = [System.IO.File]::OpenRead((Join-Path $script:WpfDir 'MainWindow.xaml'))
    try { $script:Window = [System.Windows.Markup.XamlReader]::Load($fs, $pc) } finally { $fs.Dispose() }
    $script:WpfApplication = Ensure-WbWpfApplication
    $script:WpfApplication.MainWindow = $script:Window
    $script:WpfApplication.ShutdownMode = [System.Windows.ShutdownMode]::OnMainWindowClose
    Write-Diag 'phase: state+xaml'
    Apply-WindowIcon $script:Window
    Register-MainWindowMaxBoundsHook $script:Window

    $script:InitPhase = 'ui'
    $missing = Get-UiElementsForScope $script:Window $script:UiNamesShell
    if ($missing.Count -gt 0) { throw ('XAML 缺少控件：' + ($missing -join '、')) }
    Initialize-ShellAndOverview
    Write-Diag 'phase: shell'
    Apply-Theme $prefs.Theme
    Set-SidebarCollapsed $prefs.SidebarCollapsed
    Write-Diag 'phase: ui'

    $wa = [System.Windows.SystemParameters]::WorkArea
    $startW = [Math]::Min(1320, [Math]::Max(1020, [int]($wa.Width * 0.90)))
    $startH = [Math]::Min(860, [Math]::Max(660, [int]($wa.Height * 0.90)))
    $script:Window.Width = $startW; $script:Window.Height = $startH

    $script:InitPhase = 'controls'
    Write-Diag 'init: controls'
    Show-Page 'Overview'
    Write-Diag 'init: done'
    if ($script:Load.RecoveryNotice -eq 'Recovered') {
        $script:Ui.StripText.Text = '状态文件主文件无法读取，已从上一份备份恢复。'; $script:Ui.StripPanel.Visibility = 'Visible'
    } elseif ($script:Load.RecoveryNotice -eq 'RecoveryRequired') {
        $script:Ui.StripText.Text = '状态文件和备份均无法读取，自动保存已暂停。请先备份并手动修复数据文件。'; $script:Ui.StripPanel.Visibility = 'Visible'
    } elseif ($script:Load.RecoveryNotice -eq 'CorruptNoBackup') {
        $script:Ui.StripText.Text = '状态文件无法读取且没有可用备份，已新建空状态。'; $script:Ui.StripPanel.Visibility = 'Visible'
    }
} catch {
    Stop-WbLaunchAndProbeServices
    $msg = $_.Exception.Message
    try { Write-AppLog ("初始化失败（$($script:InitPhase)）：" + $_.Exception.ToString() + "`r`n" + $_.InvocationInfo.PositionMessage) } catch { }
    if (-not $env:WB_WPF_DIAG) {
        try { [void][System.Windows.MessageBox]::Show("个人工作台初始化失败：`r`n$msg`r`n`r`n请查看日志获取详细信息：$script:StateDir\error.log", '个人工作台', 'OK', 'Error') } catch { }
    }
    exit $script:InitExitCode
}

try {
    $script:UiTimer = New-Object System.Windows.Threading.DispatcherTimer
    $script:UiTimer.Interval = [TimeSpan]::FromSeconds(15)
    $script:UiTimer.Add_Tick({
            try {
                if (-not (Test-WbUiVisible)) { Request-WbUiRefresh -Pages @('Overview', 'Todo') -Status; return }
                # 到达 ETA 时刷新状态标签，不等待日志扫描或切换页面。
                $now = [datetimeoffset]::Now
                $overdueIds = Get-WbNandOverdueIdSignature $now
                if ($overdueIds -ne $script:NandOverdueIds) {
                    $script:NandOverdueIds = $overdueIds
                    foreach ($key in @('Overview', 'Todo', 'NavBadge', 'Status')) { $script:UiDirty[$key] = $true }
                }
                [void](Test-WbLocalDateRollover $now)
                [void](Test-WbTimeBoundaryCrossed 'Overview' $now)
                [void](Test-WbTimeBoundaryCrossed 'Todo' $now)
                if (Get-Command Request-WbUsageVisibleRefresh -ErrorAction SilentlyContinue) { Request-WbUsageVisibleRefresh }
                Invoke-WbFlushUiDirty
            } catch { Write-AppLog ('定时刷新出错：' + $_.Exception.Message) }
        })
    $script:ReminderTimer = New-Object System.Windows.Threading.DispatcherTimer
    $script:ReminderTimer.Add_Tick({
            $script:ReminderTimer.Stop()
            try {
                $next = $script:NextReminderDue
                if ($null -ne $next) {
                    if ($next -le [datetimeoffset]::Now) { Update-Reminders; Request-ReminderSchedule }
                    else { Set-ReminderTimerInterval $next }
                }
            } catch {
                Write-AppLog ('定时提醒出错：' + $_.Exception.Message)
                $script:ReminderTimer.Interval = [TimeSpan]::FromSeconds(2)
                $script:ReminderTimer.Start()
            }
        })
    $script:Window.Add_IsVisibleChanged({ Update-VisibleUiTimer })
    $script:Window.Add_StateChanged({ Update-VisibleUiTimer })
    $script:SyncCompletionTimer = New-Object System.Windows.Threading.DispatcherTimer
    $script:SyncCompletionTimer.Interval = [TimeSpan]::FromSeconds(2)
    $script:SyncCompletionTimer.Add_Tick({
            try { if ($script:Sync.Async -and $script:Sync.Async.IsCompleted) { Complete-SyncScan } }
            catch { Write-AppLog ('处理检查结果失败：' + $_.Exception.Message) }
        })
    $script:SyncTimer = New-Object System.Windows.Threading.DispatcherTimer
    $script:SyncTimer.Interval = [TimeSpan]::FromMinutes(30)
    Update-SyncTimerInterval
    Update-Overview
    $script:SyncTimer.Add_Tick({ try { if (@(Get-WbLogRoots $script:State).Count -gt 0) { Start-SyncScan $false -SkipSave } } catch { Write-AppLog ('定时检查出错：' + $_.Exception.Message) } })

    $script:Window.Dispatcher.Add_UnhandledException({
            param($s, $e)
            $msg = $e.Exception.Message
            if ($e.Exception.InnerException) { $msg = $e.Exception.InnerException.Message }
            Write-AppLog ('界面操作出错：' + $e.Exception.ToString())
            try { [void][System.Windows.MessageBox]::Show("这一步操作没有成功，工作台会继续运行。`r`n`r`n$msg", '个人工作台', 'OK', 'Warning') } catch { }
            $e.Handled = $true
        })

    $script:Window.Add_Closing({
            param($s, $e)
            if ($script:ScheduleView) { $script:ScheduleView.Flush() }
            if ($script:ForceExit -or $script:IsAutomatedRun -or [System.Environment]::HasShutdownStarted) { return }
            if (-not [bool]$script:State.settings.confirmClose) {
                if (-not [bool]$script:State.settings.closeToTray) { return }
                Initialize-Notifications
                if ($global:WbNotify -and $global:WbNotify.TrayIcon) { $e.Cancel = $true; $s.Hide() }
                return
            }
            $e.Cancel = $true
            if ($script:ClosePromptActive) { return }
            $script:ClosePromptActive = $true
            $script:Window.Dispatcher.BeginInvoke([Action] {
                    try {
                        $decision = Show-CloseConfirmDialog
                        if ($decision.Choice -eq 'Cancel') { return }
                        Set-CloseDialogPreference ([string]$decision.Choice) ([bool]$decision.DontAsk)
                        if ($decision.Choice -eq 'Tray') {
                            if ($global:WbNotify -and $global:WbNotify.TrayIcon) { $script:Window.Hide() }
                            else { Request-WorkbenchExit }
                        } else { Request-WorkbenchExit }
                    } catch { Write-AppLog ('关闭确认处理失败：' + $_.Exception.Message) }
                    finally { $script:ClosePromptActive = $false }
                }, [System.Windows.Threading.DispatcherPriority]::Background) | Out-Null
        })

    $script:Window.Add_Closed({
            if ($script:Closed) { return }
            $script:Closed = $true
            Stop-WbStaggeredStartupTasks
            if ($script:PageWarmupTimer) { $script:PageWarmupTimer.Stop(); $script:PageWarmupQueue.Clear(); $script:TodoDraft = $null }
            if ($script:PageWarmupStartTimer) { $script:PageWarmupStartTimer.Stop() }
            Stop-WbLaunchAndProbeServices
            Write-Diag 'Closed'
            try { Stop-NandFolderScan } catch { }
            foreach ($timer in @($script:UiTimer, $script:ReminderTimer, $script:SyncTimer, $script:NandTimer, $script:CloseTimer, $script:UndoTimer)) { try { if ($timer) { $timer.Stop() } } catch { } }
            Stop-SyncScan
            if (Get-Command Stop-WbTraeBackground -ErrorAction SilentlyContinue) { Stop-WbTraeBackground }
            if (Get-Command Stop-WbUsageSupport -ErrorAction SilentlyContinue) {
                try { Stop-WbUsageSupport } catch { Write-AppLog ('释放 AI 用量资源失败：' + $_.Exception.Message) }
            }
            if (Get-Command Stop-WbUsedBlocksSupport -ErrorAction SilentlyContinue) { try { Stop-WbUsedBlocksSupport } catch { } }
            try { Stop-NandJobs } catch { }
            if (Get-Command Dispose-WbNotifications -ErrorAction SilentlyContinue) { try { Dispose-WbNotifications } catch { } }
            try { Write-Marker } catch { }
            try { $script:Mutex.ReleaseMutex() } catch { }; try { $script:Mutex.Dispose() } catch { }
        })

    $script:Window.Add_ContentRendered({
            if ($script:ContentRendered) { return }
            $script:ContentRendered = $true
            Write-Diag 'ContentRendered'
            Update-VisibleUiTimer
            if ($ThemeRegressionDir) {
                try {
                    if ($env:WB_SMOKE) { Run-Smoke }
                    Run-ThemeRegression
                } catch {
                    try {
                        [void][System.IO.Directory]::CreateDirectory($ThemeRegressionDir)
                        $fail = @{ Passed = $false; Errors = @($_.Exception.Message); CapturedAt = [datetimeoffset]::Now.ToString('o'); Entries = @() }
                        [System.IO.File]::WriteAllText((Join-Path $ThemeRegressionDir 'theme-regression.json'), (ConvertTo-Json -InputObject $fail -Depth 6), (New-Object System.Text.UTF8Encoding($false)))
                    } catch { }
                    Write-AppLog ('主题回归失败：' + $_.Exception.ToString())
                }
                $script:Window.Dispatcher.BeginInvoke([Action] { $script:Window.Close() }, [System.Windows.Threading.DispatcherPriority]::Background) | Out-Null
                return
            }
            if ($ScreenshotDir) {
                $script:ScreenshotExitCode = 0
                if ($env:WB_SMOKE) { try { Run-Smoke } catch { $script:SmokeError = $_.Exception.Message; $script:ScreenshotExitCode = 1 } }
                try {
                    Write-Diag 'Capture-Screens start'; Capture-Screens; Write-Diag 'Capture-Screens done'
                } catch { $script:SmokeError = '截图失败：' + $_.Exception.Message; $script:ScreenshotExitCode = 1; Write-AppLog ($script:SmokeError + "`r`n" + $_.InvocationInfo.PositionMessage) }
                if ($script:SmokeError) { $script:ScreenshotExitCode = 1 }
                $script:Window.Dispatcher.BeginInvoke([Action] { $script:Window.Close() }, [System.Windows.Threading.DispatcherPriority]::Background) | Out-Null
                return
            }
            if ($env:WB_SMOKE) { Write-Diag 'Run-Smoke start'; Run-Smoke; Write-Diag 'Run-Smoke done' }
            if ($env:WB_TODO_TEST) { Write-Diag 'Run-TodoFeatures start'; Run-TodoFeatures; Write-Diag 'Run-TodoFeatures done' }
            if ($env:WB_PROP1_TEST) { Write-Diag 'Run-Prop1UxTest start'; Run-Prop1UxTest; Write-Diag 'Run-Prop1UxTest done' }
            if ($env:WB_NAND_MULTI_TEST) { Write-Diag 'Run-NandMultiFolderTest start'; Run-NandMultiFolderTest; Write-Diag 'Run-NandMultiFolderTest done' }
            Start-WbPageWarmup
            # 到期提醒、托盘通知与统一日志检查在首帧后错峰分步异步执行，不再背靠背阻塞启动后的交互。
            Start-WbStaggeredStartupTasks
            if ($AutoCloseSeconds -gt 0) {
                $script:CloseTimer = New-Object System.Windows.Threading.DispatcherTimer
                $script:CloseTimer.Interval = [TimeSpan]::FromSeconds($AutoCloseSeconds)
                $script:CloseTimer.Add_Tick({ param($s, $e) $s.Stop(); Write-Diag 'AutoClose'; $script:Window.Close() })
                $script:CloseTimer.Start()
            }
        })

    . (Join-Path $script:WpfDir 'TraeSync.ps1')
    Initialize-WbTraeBackground -DeferStart
    $script:SyncTimer.Start()
    $script:WpfApplication = Ensure-WbWpfApplication
    [void][System.Windows.Application]::Current.Run($script:Window)
    $script:UiTimer.Stop(); $script:ReminderTimer.Stop(); $script:SyncTimer.Stop(); Stop-SyncScan
    foreach ($h in @($script:NativeIconHandles)) { try { if ('WbShellNative' -as [type]) { [void][WbShellNative]::DestroyIcon($h) } } catch { } }
    $script:NativeIconHandles = @()
    if ($script:RestartRequested) {
        # 主窗口关闭和单实例锁释放后再启动，沿用当前状态目录环境变量。
        Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -ArgumentList @('-NoProfile', '-STA', '-WindowStyle', 'Hidden', '-File', ('"' + $PSCommandPath + '"')) -WorkingDirectory $PSScriptRoot
    }
    if ($ScreenshotDir -and [int]$script:ScreenshotExitCode -ne 0) {
        exit ([int]$script:ScreenshotExitCode)
    }
} catch {
    Stop-WbLaunchAndProbeServices
    if (Get-Command Stop-WbTraeBackground -ErrorAction SilentlyContinue) { Stop-WbTraeBackground }
    if (Get-Command Stop-WbUsageSupport -ErrorAction SilentlyContinue) { try { Stop-WbUsageSupport } catch { Write-AppLog ('异常退出释放 AI 用量资源失败：' + $_.Exception.Message) } }
    if (Get-Command Stop-WbUsedBlocksSupport -ErrorAction SilentlyContinue) { try { Stop-WbUsedBlocksSupport } catch { } }
    Stop-SyncScan
    Write-AppLog ('运行失败：' + $_.Exception.ToString())
    try { [void][System.Windows.MessageBox]::Show("工作台发生错误：`r`n$($_.Exception.Message)", '个人工作台', 'OK', 'Error') } catch { }
    try { if ($script:Mutex) { $script:Mutex.ReleaseMutex() } } catch { }
    try { if ($script:Mutex) { $script:Mutex.Dispose() } } catch { }
    exit 1
}

# 文件结束：启动和主窗口逻辑见上方。
