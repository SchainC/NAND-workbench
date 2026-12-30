param([string]$Repo = '')
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }
$run = Join-Path $env:TEMP ('wb-bg-resource-' + [guid]::NewGuid().ToString('N'))
[void][System.IO.Directory]::CreateDirectory($run)
$script:Pass = 0
$script:Fail = 0
function Assert-True([bool]$Condition, [string]$Name) {
    if ($Condition) { $script:Pass++; Write-Host "PASS $Name" }
    else { $script:Fail++; Write-Host "FAIL $Name" }
}
try {
    foreach ($module in 'NandParser', 'NandTiming', 'TaskStore', 'SessionRemote', 'SessionSync') { . (Join-Path $Repo ('app\' + $module + '.ps1')) }
    $fixture = Join-Path $Repo 'tests\wpf\fixtures\session100000.dat'
    $sessionPath = Join-Path $run 'session1.dat'
    Copy-Item $fixture $sessionPath
    $header = Read-WbSessionHeader $sessionPath
    $state = New-WbState
    $cache = @{ old = 'old' }
    $empty = Invoke-WbSyncScan -Root $run -State $state -Now ([datetimeoffset]::Now) -Cache $cache
    Assert-True ($empty.Ok -and $empty.Scanned -eq 0 -and $cache.ContainsKey('old')) 'Empty active tasks preserve cache and skip scanning'
    $missing = Invoke-WbSyncScan -Root (Join-Path $run 'missing') -State $state -Now ([datetimeoffset]::Now) -Cache $cache
    Assert-True (-not $missing.Ok) 'Missing root reports an error with no active tasks'
    $state.tasks = @((New-WbTask -Title 'scan' -Kind 'NandEta' -Binding @{ die = $header.Die; script = $header.Script; segments = @() }))
    $cache = @{}
    $scan = Invoke-WbSyncScan -Root $run -State $state -Now ([datetimeoffset]::Now) -Cache $cache
    Assert-True ($scan.Scanned -eq 1 -and $scan.Changed -eq 1) 'Active task scans matching session'
    $again = Invoke-WbSyncScan -Root $run -State $state -Now ([datetimeoffset]::Now) -Cache $cache
    Assert-True ($again.Changed -eq 0) 'Unchanged session skips parsing'
    $planPath = Join-Path $run 'QA PE Single.json'
    Copy-Item (Join-Path $Repo 'tests\wpf\fixtures\QA PE Single.json') $planPath
    $plan = New-WbPlan $planPath
    $script:originalPlan = ${function:New-WbPlan}
    $script:planCalls = 0
    function New-WbPlan { param([string]$Path) $script:planCalls++; & $script:originalPlan $Path }
    $planState = New-WbState
    $binding = @{ die = $header.Die; script = $header.Script; planPath = $planPath; planHash = $plan.Sha256; segments = @(@{ sessionPath = $sessionPath; relation = 'Start'; json = $planPath }) }
    $planState.tasks = @((New-WbTask -Title 'one' -Kind 'NandEta' -Binding $binding.Clone()), (New-WbTask -Title 'two' -Kind 'NandEta' -Binding $binding.Clone()))
    $planScan = Invoke-WbSyncScan -Root $run -State $planState -Now ([datetimeoffset]::Now) -Cache @{}
    Assert-True ($planScan.Ok -and $script:planCalls -eq 1) 'Multiple tasks and segments share one plan load per scan'
    Set-Item Function:\New-WbPlan $script:originalPlan
    $originalSession = Read-WbSession $sessionPath
    $summary = New-WbSessionSummary $originalSession
    Assert-True ($null -eq $summary.Text -and $summary.Path -eq $originalSession.Path -and $summary.Die -eq $originalSession.Die -and $originalSession.Text.Length -gt 0) 'Session summary preserves metadata without mutating text'
    $timing = @{ Chain = @(@{ Session = $originalSession }); PreviousSegments = @(@{ Session = $originalSession }) }
    Remove-WbSyncTimingText $timing
    Assert-True ($null -eq $timing.Chain[0].Session.Text -and $null -eq $timing.PreviousSegments[0].Session.Text -and $timing.Chain[0].Session.Path -eq $originalSession.Path -and $timing.PreviousSegments[0].Session.Die -eq $originalSession.Die -and $originalSession.Text.Length -gt 0) 'Timing chain and previous segments strip text without mutating source'

    $remoteSource = Join-Path $run 'remote-source'
    $remoteTarget = Join-Path $run 'remote-target'
    [void][System.IO.Directory]::CreateDirectory($remoteSource)
    Copy-Item $fixture (Join-Path $remoteSource 'session1.dat')
    Copy-Item $fixture (Join-Path $remoteSource 'session2.dat')
    Copy-Item $planPath (Join-Path $remoteSource 'QA PE Single.json')
    $remoteState = New-WbState
    $remoteState.settings.sessionSources = @(@{ id = 'source'; name = 'source'; uncRoot = $remoteSource; enabled = $true; sameDirJson = $true })
    $mirror = Invoke-WbRemoteMirror -Root $remoteTarget -State $remoteState -Now ([datetimeoffset]::Now)
    $mirrorDir = Join-Path $remoteTarget '_wb_remote\source'
    $mirrorCorrect = $mirror.Ok -and $mirror.Copied -eq 3
    foreach ($name in @('session1.dat', 'session2.dat', 'QA PE Single.json')) {
        $sourceFile = Join-Path $remoteSource $name
        $mirrorFile = Join-Path $mirrorDir $name
        $mirrorCorrect = $mirrorCorrect -and [System.IO.File]::Exists($mirrorFile)
        if ([System.IO.File]::Exists($mirrorFile)) { $mirrorCorrect = $mirrorCorrect -and ((Get-FileHash $sourceFile).Hash -eq (Get-FileHash $mirrorFile).Hash) }
    }
    Assert-True $mirrorCorrect 'Multiple sessions and same-directory JSON mirror correctly'

    $json = Join-Path $run 'bom.json'
    [System.IO.File]::WriteAllText($json, '{"value":"ok"}', (New-Object System.Text.UTF8Encoding($true)))
    Assert-True ((Import-WbJsonFile $json)['value'] -eq 'ok') 'UTF-8 BOM JSON parses'
    $gbk = Join-Path $run 'session-gbk.dat'
    $chinese = [string][char]0x6D4B + [string][char]0x8BD5
    [System.IO.File]::WriteAllText($gbk, "<Script> C:\$chinese.json`r`n<Die> 85`r`n", [System.Text.Encoding]::GetEncoding(936))
    Assert-True ((Read-WbSessionHeader $gbk).Script -like "*$chinese.json") 'GBK header preserves Chinese script'
    Assert-True ((Read-WbSession $gbk).Script -like "*$chinese.json") 'GBK session preserves Chinese script'
    # Extract the actual WPF functions without launching the full application.
    $wpfPath = Join-Path $Repo 'app\WorkbenchWpf.ps1'
    $tokens = $null; $parseErrors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($wpfPath, [ref]$tokens, [ref]$parseErrors)
    foreach ($name in @('Test-WbUiVisible', 'Request-WbUiRefresh', 'Request-TaskUiRefresh', 'Invoke-WbFlushUiDirty', 'Get-WbSourceStatusSignature', 'Test-SyncSourceStatusChanged', 'Set-SyncFailure', 'Save-CurrentState', 'Remove-SyncResources', 'Clear-SyncJob', 'Complete-SyncScan', 'Get-WbTaskUiSignature', 'Get-DueSortKey', 'Update-WbPageTimeBounds', 'Test-WbTimeBoundaryCrossed', 'Test-WbLocalDateRollover', 'Get-WbNandOverdueIdSignature', 'Update-VisibleUiTimer', 'Update-SettingsSyncStatus', 'Get-SettingsSourceRows', 'Save-BakeReminder', 'Get-TodoCategory', 'Get-DueTextOrPending', 'Get-TaskCompletedLocalDate', 'Test-TaskCompletedToday', 'Get-TaskRowStyle', 'New-TaskRowValues', 'Get-TaskStatusVisual', 'Get-TaskStarVisual', 'Get-TaskTagText', 'Test-WbTaskHasTag', 'Get-TaskNotesVisual', 'Get-TaskDueVisual', 'New-OverviewRow', 'New-TodoRow', 'New-Row', 'Get-TodoBucketTasks')) {
        $definition = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
        if (-not $definition) { throw "Missing WPF function $name" }
        . ([scriptblock]::Create($definition.Extent.Text))
    }
    Add-Type -AssemblyName PresentationFramework
    $script:Window = New-Object System.Windows.Window
    $script:UiDirty = @{ Overview = $true; Todo = $false; Settings = $false; NavBadge = $false; Status = $true }
    $script:PageTimeBounds = @{ Overview = $null; Todo = $null }
    $script:LastLocalDate = [datetime]::Today
    $script:PagesLoaded = @{ Overview = $true; Todo = $false; Settings = $false }
    $script:SessionCompletedIds = New-Object 'System.Collections.Generic.HashSet[string]'
    $script:CurrentPage = 'Overview'
    $script:draws = 0; $script:badgeDraws = 0
    function Update-StatusBar { $script:draws++; $script:UiDirty.Status = $false }
    function Update-NavBadge { $script:badgeDraws++; $script:UiDirty.NavBadge = $false }
    function Update-Overview { $script:draws++; $script:UiDirty.NavBadge = $false; $script:UiDirty.Status = $false }
    function Update-Todo { $script:draws++; $script:UiDirty.NavBadge = $false; $script:UiDirty.Status = $false }
    function Update-Settings { $script:draws++; $script:UiDirty.Status = $false }
    function Write-AppLog($Text) { }
    $script:Window.Show()
    Assert-True (Test-WbUiVisible) 'Shown window is visible'
    $script:Window.Hide()
    Invoke-WbFlushUiDirty
    Assert-True (-not (Test-WbUiVisible) -and $script:draws -eq 0 -and $script:UiDirty.Status -and $script:UiDirty.Overview) 'Hidden window defers redraw and keeps dirty flags'
    $script:Window.Show()
    $script:Window.WindowState = [System.Windows.WindowState]::Minimized
    Assert-True (-not (Test-WbUiVisible)) 'Minimized window is not visible'
    $script:Window.WindowState = [System.Windows.WindowState]::Normal
    Invoke-WbFlushUiDirty
    Assert-True ($script:draws -eq 1 -and -not $script:UiDirty.Status -and -not $script:UiDirty.Overview) 'Restored window flushes dirty flags once'
    $script:UiDirty = @{ Overview = $true; Todo = $true; Settings = $false; NavBadge = $true; Status = $true }; $script:CurrentPage = 'Nand'
    Invoke-WbFlushUiDirty
    Assert-True ($script:draws -eq 2 -and $script:badgeDraws -eq 1 -and -not $script:UiDirty.Status -and -not $script:UiDirty.NavBadge -and $script:UiDirty.Overview -and $script:UiDirty.Todo) 'Status-only flush recalculates the badge once while background pages stay dirty'
    Request-WbUiRefresh -Status
    Request-WbUiRefresh -Status
    Assert-True ($script:draws -eq 4 -and $script:badgeDraws -eq 1 -and -not $script:UiDirty.Status -and -not $script:UiDirty.NavBadge -and $script:UiDirty.Overview -and $script:UiDirty.Todo) 'Repeated status-only refreshes do not recalculate the badge while background pages stay dirty'
    $script:CurrentPage = 'Overview'
    $tick = $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.ScriptBlockExpressionAst] -and $node.Extent.Text -match 'NandOverdueIds' }, $true) | Sort-Object { $_.Extent.Text.Length } | Select-Object -First 1
    if (-not $tick) { throw 'Missing UI timer callback' }
    $tickCallback = [scriptblock]::Create($tick.ScriptBlock.Extent.Text.TrimStart('{').TrimEnd('}'))
    $script:State = New-WbState
    $script:NandOverdueIds = ''
    $script:LastRefresh = [datetime]::Now
    $script:Window.Hide()
    $beforeDraws = $script:draws
    & $tickCallback
    Assert-True ($script:draws -eq $beforeDraws -and $script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:UiDirty.Status) 'Hidden UI timer queues refresh without redrawing'
    $script:Window.Show()
    Invoke-WbFlushUiDirty
    Assert-True (-not $script:UiDirty.Status -and -not $script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:draws -eq ($beforeDraws + 1)) 'Visible window flushes the active page and leaves the background page dirty'
    $script:LastRefresh = [datetime]::Now.AddMinutes(-10)
    $beforeVisibleTickDraws = $script:draws
    & $tickCallback
    Assert-True ($script:draws -eq $beforeVisibleTickDraws -and -not $script:UiDirty.Status -and -not $script:UiDirty.Overview -and $script:UiDirty.Todo) 'Visible UI timer tick without overdue/boundary change does not redraw even after 60s'
    $script:Window.Close()
    Invoke-WbFlushUiDirty
    Assert-True (-not (Test-WbUiVisible)) 'Closed window is handled without error'

    $script:StateDir = $run
    $script:State = New-WbState
    $script:State.settings.logRoot = $run
    $script:State.settings.logRoots = @($run)
    $script:Ui = @{}
    $script:SyncPollTimer = $null
    $script:LastSyncSaveUtc = [datetimeoffset]::MinValue
    $script:saveShouldFail = $false
    function Get-WbSyncFingerprint { 'current' }
    function Save-WbState { if ($script:saveShouldFail) { throw 'injected failure' } }
    function Write-AppLog($Text) { }
    function Send-NandCompletionNotification { }
    $result = @{ Roots = @(Get-WbLogRoots $script:State); StateDir = $run; SourceFingerprint = 'other'; Pending = @{}; TaskUpdates = @{}; SourceStatus = @{}; Ok = $true; Notes = @(); CheckedAt = 'now'; Completed = @(); AutoMerged = @(); UpdatedCache = @{ new = 'new' } }
    function Invoke-TestCompletion($Result) {
        $mock = [pscustomobject]@{ Result = $Result; Streams = @{ Error = @() } }
        $mock | Add-Member ScriptMethod EndInvoke { param($async) return $this.Result }
        $mock | Add-Member ScriptMethod Dispose { }
        $script:Sync = @{ Ps = $mock; Async = $null; Rs = $null; Busy = $true; Cache = @{ old = 'old' }; Generation = 0; Round = @{ Fingerprint = 'current'; Generation = 0 } }
        Complete-SyncScan
    }
    Invoke-TestCompletion $result
    Assert-True ($script:Sync.Cache.ContainsKey('old') -and -not $script:Sync.Cache.ContainsKey('new')) 'Fingerprint conflict discards cache'
    $result.SourceFingerprint = 'current'
    $script:saveShouldFail = $true
    Invoke-TestCompletion $result
    Assert-True ($script:Sync.SaveFailed -and $script:Sync.Cache.ContainsKey('old') -and -not $script:Sync.Cache.ContainsKey('new')) 'Failed save preserves cache'
    $script:saveShouldFail = $false
    Invoke-TestCompletion $result
    Assert-True (-not $script:Sync.SaveFailed -and $script:Sync.Cache.ContainsKey('new') -and -not $script:Sync.Cache.ContainsKey('old')) 'Successful completion commits cache'

    # 缺陷 1：带 Pending 与 TaskUpdates 的 NAND 同步保存失败时原位回滚，State.tasks 与表格行 Task 引用不变且触发刷新。
    $closedWindow = $script:Window
    $script:Window = @{ IsVisible = $true; WindowState = 'Normal' }
    $script:ContentRendered = $true
    $script:CurrentPage = 'Overview'
    $rbPagesLoaded = $script:PagesLoaded
    $script:PagesLoaded = @{ Overview = $true; Todo = $true; Settings = $true }
    $origDueRb = [datetimeoffset]::Now.AddHours(1)
    $origBindingRb = @{ pending = $null; pendingSession = $null; pendingConflict = $false; etaKind = 'final'; eta = $origDueRb.ToString('o'); segments = @() }
    $rbTask = New-WbTask -Title 'rb-nand' -Kind 'NandEta' -Due $origDueRb -AutoSync $true -Binding $origBindingRb
    $script:State = New-WbState
    $script:State.settings.logRoot = $run
    $script:State.settings.logRoots = @($run)
    $script:State.tasks = @($rbTask)
    $script:Load = @{ Recovered = $false; RecoveryRequired = $false; Errors = @() }
    $script:StateNeedsSave = $false
    $script:LastSyncSaveUtc = [datetimeoffset]::MinValue
    $origTaskRefRb = $script:State.tasks[0]
    $origBindRefRb = $rbTask.binding
    $rowRefRb = [pscustomobject]@{ Task = $rbTask }
    $script:ovRollbackRefreshes = 0
    $stubOvBeforeRb = ${function:Update-Overview}
    function Update-Overview { $script:ovRollbackRefreshes++; & $stubOvBeforeRb @args }
    $rbRes = @{
        Roots = @(Get-WbLogRoots $script:State); StateDir = $run; SourceFingerprint = 'current'; Ok = $true
        SourceResults = @(); SourceStatus = @{}; Notes = @(); Message = ''; CheckedAt = [datetimeoffset]::Now.ToString('o')
        Completed = @(); AutoMerged = @(); UpdatedCache = @{}
        Pending = @{ $rbTask.id = @{ pending = 'needsConfirm'; pendingSession = 's-rb'; pendingConflict = $false; segments = @() } }
        TaskUpdates = @{ $rbTask.id = @{ due = [datetimeoffset]::Now.AddHours(5).ToString('o'); lastAutoUpdate = 'now'; lastEventTime = 't2'; eta = 'e2'; etaKind = 'final'; provisionalEta = $null; unknownStages = @(); knownSeconds = 10; externalWaitSeconds = 0 } }
    }
    $script:saveShouldFail = $true
    Invoke-TestCompletion $rbRes
    $script:saveShouldFail = $false
    Set-Item Function:\Update-Overview $stubOvBeforeRb
    Assert-True ($script:Sync.SaveFailed -and [object]::ReferenceEquals($script:State.tasks[0], $origTaskRefRb) -and [object]::ReferenceEquals($rowRefRb.Task, $script:State.tasks[0])) 'Failed save rollback keeps original task object shared with State.tasks and row.Task'
    Assert-True ([object]::ReferenceEquals($origTaskRefRb.binding, $origBindRefRb) -and $origTaskRefRb.due -eq $origDueRb.ToString('o') -and $null -eq $origTaskRefRb.binding.pending -and $null -eq $origTaskRefRb.binding.pendingSession) 'Failed save rollback restores due and binding pending fields in place'
    Assert-True ($script:ovRollbackRefreshes -ge 1 -and -not $script:UiDirty.Overview) 'Failed save rollback requests and flushes Overview task UI refresh'
    $script:Window = $closedWindow
    $script:PagesLoaded = $rbPagesLoaded
    $script:State = New-WbState
    $script:Ui = @{}

    $now = [datetimeoffset]::Now
    $shown = New-WbState
    $shown.tasks = @(@{ id = 'active'; archived = $false; done = $false }, @{ id = 'old'; archived = $true }, @{ id = 'recent'; archived = $true })
    $shown.shown = @{ 'active|x' = $now.AddDays(-100).ToString('o'); 'old|x' = $now.AddDays(-100).ToString('o'); 'recent|x' = $now.AddDays(-1).ToString('o'); 'deleted|x' = $now.ToString('o') }
    Register-WbShown $shown @() $now
    Assert-True ($shown.shown.ContainsKey('active|x') -and $shown.shown.ContainsKey('recent|x') -and -not $shown.shown.ContainsKey('old|x') -and -not $shown.shown.ContainsKey('deleted|x')) 'Shown pruning retains active and recent entries'

    $initSettingsAst = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Initialize-Settings' }, $true)
    $hasSettingsRefresh = ($null -ne $initSettingsAst -and $null -ne $initSettingsAst.Find({ param($node) $node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Update-Settings' }, $true))
    Assert-True ($null -ne $initSettingsAst -and -not $hasSettingsRefresh) 'Initialize-Settings does not double-refresh before Show-Page'

    $script:AppDir = Join-Path $Repo 'app'
    foreach ($name in @('Update-StatusBar', 'Update-NavBadge', 'Update-Overview', 'Update-Todo', 'Complete-TodoRefresh', 'Update-Settings','Ensure-WbRuntimeLibraryLoaded','Sync-SettingsRootRows','Update-SettingsProbeSummary','Update-SettingsPlanHint','Test-SettingsCallbackReady','Receive-SettingsProbes','Start-SettingsProbes','Set-SettingsFolderInitialPath','Stop-WbLaunchAndProbeServices','Get-WbVisualChildOfType','Sync-TaskGridRows')) {
        $definition = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
        if (-not $definition) { throw "Missing WPF function $name" }
        . ([scriptblock]::Create($definition.Extent.Text))
    }
    function New-UiStub { [pscustomobject]@{ Text = ''; Visibility = ''; Background = $null; Content = ''; FontWeight = ''; ToolTip = ''; IsChecked = $false; Items = @(); ItemsSource = $null; SelectedItem = $null } }
    $script:Ui = @{}
    foreach ($key in @('StatusText', 'NavTodoBadge', 'NavTodoBadgeText', 'OverviewTitle', 'KpiToday', 'KpiWeek', 'KpiOverdue', 'KpiOverdueBar', 'OverviewSort', 'OverviewGrid', 'OverviewTestGrid', 'OverviewEmpty', 'OverviewTestEmpty', 'TodoStatusFilter', 'TodoTagFilter', 'TodoSearch', 'TodoSort', 'TodoGrid', 'TodoEmpty', 'TodoListTitle', 'TodoArchiveToggle', 'TodoFilterAll', 'TodoFilterToday', 'TodoFilterWeek', 'TodoFilterOverdue', 'TodoArchiveBanner', 'SettingsPlanRoot', 'SettingsSyncMinutes', 'SettingsRootGrid', 'SettingsSourceGrid', 'SettingsSourceHint', 'SettingsPlanHint', 'SettingsLast', 'SettingsMessages', 'SettingsTest', 'SettingsRecovery', 'SettingsDataPath', 'SettingsAutoArchiveOnDone', 'SettingsCloseBehavior', 'SettingsNotifyPopup', 'SettingsNotifyFlash', 'SettingsNotifyBalloon')) {
        $script:Ui[$key] = New-UiStub
        if ($key -eq 'SettingsCloseBehavior') { $script:Ui[$key] | Add-Member NoteProperty Items @() -Force; $script:Ui[$key] | Add-Member NoteProperty SelectedItem $null -Force }
    }
    function Get-WeekdayCn($Date) { '周六' }
    function Set-DynamicForeground($Control, [string]$Key) { }
    function Set-DynamicBackground($Element, [string]$Key) { if ($null -ne $Element) { $Element.Background = $Key } }
    function Get-Brush([string]$Key) { return $Key }
    function Get-ComboSelectedTag($Combo, [string]$Default = '') { return $Default }
    function Set-GridItems($Grid, $Rows) {
        $oc = New-Object 'System.Collections.ObjectModel.ObservableCollection[object]'
        if ($null -ne $Rows) { foreach ($r in $Rows) { if ($null -ne $r) { [void]$oc.Add($r) } } }
        $Grid.ItemsSource = $oc
        if ($Grid -isnot [System.Windows.Controls.ItemsControl]) { $Grid.Items = $oc }
    }
    function Update-OverviewSectionCollapse([int]$PersonalCount, [int]$TestCount) { }
    function Get-SelectedTodo { return $null }
    function Update-TodoTagFilterOptions { }
    function Update-TodoActions { }
    $script:Ui.SettingsRootGrid = [Windows.Controls.DataGrid]::new()
    function Get-SettingsSourceRows { return @() }
    function Update-SettingsRdpHint { }
    $script:State = New-WbState
    $script:Load = @{ Recovered = $false; Errors = @() }
    $script:Sync = @{ Busy = $false }
    $script:Filter = 'All'
    $script:ShowArchive = $false
    $script:ContentRendered = $true
    $script:Window = @{ IsVisible = $true; WindowState = 'Normal' }

    $script:PagesLoaded = @{ Todo = $false; Settings = $false }
    $script:UiDirty = @{ Overview = $true; Todo = $true; Settings = $true; NavBadge = $true; Status = $true }
    Update-Todo
    Update-Settings
    Assert-True ($script:UiDirty.Todo -and $script:UiDirty.Settings) 'Unloaded pages retain dirty flags on direct refresh'

    $script:PagesLoaded = @{ Todo = $true; Settings = $true }
    $script:Window.IsVisible = $false
    $script:UiDirty = @{ Overview = $false; Todo = $false; Settings = $false; NavBadge = $false; Status = $false }
    Update-StatusBar; Update-Overview; Update-Todo; Update-Settings
    Assert-True ($script:UiDirty.Status -and $script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:UiDirty.Settings) 'Hidden window sets dirty flags on direct refresh'

    $script:Window.IsVisible = $true
    $script:UiDirty = @{ Overview = $true; Todo = $true; Settings = $true; NavBadge = $true; Status = $true }
    Update-StatusBar
    Assert-True (-not $script:UiDirty.Status -and $script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:UiDirty.Settings -and $script:UiDirty.NavBadge) 'Direct Update-StatusBar clears only Status dirty flag'
    $script:UiDirty.Status = $true
    Update-Overview
    Assert-True (-not $script:UiDirty.Overview -and -not $script:UiDirty.NavBadge -and -not $script:UiDirty.Status -and $script:UiDirty.Todo -and $script:UiDirty.Settings) 'Direct Update-Overview clears Overview, NavBadge, and Status flags'
    $script:origTaskViews = ${function:Get-WbTaskViews}
    $script:taskViewCalls = 0
    function Get-WbTaskViews { param($State, $Now) $script:taskViewCalls++; & $script:origTaskViews $State $Now }
    $script:UiDirty.NavBadge = $true; $script:UiDirty.Status = $true
    Update-Todo
    Assert-True (-not $script:UiDirty.Todo -and -not $script:UiDirty.NavBadge -and -not $script:UiDirty.Status -and $script:UiDirty.Settings -and $script:taskViewCalls -eq 1) 'Direct Update-Todo clears flags and reuses task views for NavBadge'
    $script:UiDirty.Status = $true
    Update-Settings
    Assert-True (-not $script:UiDirty.Settings -and -not $script:UiDirty.Status) 'Direct Update-Settings clears Settings and Status flags'

    # ---------------- B1: 精确时间边界与零重建复访断言 ----------------
    foreach ($name in @('Update-WbPageTimeBounds', 'Test-WbTimeBoundaryCrossed', 'Get-DueSortKey', 'Show-Page', 'Ensure-PageLoaded', 'Invoke-WbPageWarmupStep')) {
        $definition = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
        if (-not $definition) { throw "Missing WPF function $name" }
        . ([scriptblock]::Create($definition.Extent.Text))
    }
    $script:realUpdateOverviewB1 = ${function:Update-Overview}
    $script:realUpdateTodoB1 = ${function:Update-Todo}
    $script:realUpdateSettingsB1 = ${function:Update-Settings}
    $script:ovCount = 0; $script:todoCount = 0; $script:setCount = 0
    function Update-Overview { $script:ovCount++; & $script:realUpdateOverviewB1 @args }
    function Update-Todo { $script:todoCount++; & $script:realUpdateTodoB1 @args }
    function Update-Settings { $script:setCount++; & $script:realUpdateSettingsB1 @args }

    $script:WpfDir = Join-Path $run 'no-page-xaml'
    $script:UiNamesByPage = @{ Todo = @(); Settings = @(); Links = @() }
    $script:PageScopes = @{}
    $script:PreparedPages = @{}
    $script:PagesLoaded = @{ Overview = $true; Links = $true; Todo = $false; Settings = $false }
    function Ensure-ModuleLoaded($Names) { }
    function Initialize-Todo { }
    function Initialize-Settings { }
    function Get-UiElementsForScope($Scope, $Names) { return @() }
    function Update-NandBindActions { }
    function Set-WbUsagePageVisible([bool]$Visible) { }
    foreach ($p in @('PageOverview', 'PageNand', 'PageBake', 'PageUsedBlocks', 'PageSchedule', 'PageTodo', 'PageSettings', 'PageDppm', 'PageUsage', 'PageLinks')) {
        $script:Ui[$p] = New-UiStub
        $script:Ui[$p] | Add-Member NoteProperty Children @()
    }
    foreach ($n in @('NavOverview', 'NavNand', 'NavBake', 'NavUsedBlocks', 'NavSchedule', 'NavTodo', 'NavSettings', 'NavDppm', 'NavUsage', 'NavLinks')) {
        $script:Ui[$n] = New-UiStub
    }
    # 非空真实任务集：先证明首刷真实发生（行数非 0、计数 > 0、设置项真实写入），再归零测复访 0 刷新与 ItemsSource 引用不变。
    $nowFirst = [datetimeoffset]::Now
    $tF1 = New-WbTask -Title 'ov-active-nand' -Kind 'NandEta' -Due $nowFirst.AddDays(2) -Now $nowFirst -Binding @{ segments = @() }
    $tF2 = New-WbTask -Title 'ov-active-bake' -Kind 'Bake' -Due $nowFirst.AddDays(3) -Now $nowFirst
    $tF3 = New-WbTask -Title 'ov-active-manual' -Kind 'Manual' -Due $nowFirst.AddDays(2) -Now $nowFirst
    $tF4 = New-WbTask -Title 'ov-done-today' -Kind 'NandEta' -Due $nowFirst.AddDays(2) -Status 'Done' -Now $nowFirst -Binding @{ segments = @() }
    $script:State = New-WbState
    $script:State.tasks = @($tF1, $tF2, $tF3, $tF4)
    $script:State.settings.planRoot = 'C:\plan-root-real'
    $script:State.settings.logRoot = $run
    $script:StateDir = $run
    $script:Window = @{ IsVisible = $true; WindowState = 'Normal' }
    $script:ContentRendered = $true
    $script:LastLocalDate = $nowFirst.LocalDateTime.Date
    $script:PagesLoaded = @{ Overview = $true; Links = $true; Todo = $false; Settings = $false }
    $script:PageTimeBounds = @{ Overview = $null; Todo = $null }
    $script:Ui.SettingsPlanRoot.Text = 'SENTINEL'
    $script:UiDirty = @{ Overview = $true; Todo = $false; Settings = $false; NavBadge = $false; Status = $false }
    $script:CurrentPage = 'Overview'
    $script:ovCount = 0; $script:todoCount = 0; $script:setCount = 0
    Show-Page 'Overview'
    # 模拟首屏空闲期间先有同步写入，随后用户在建行前抢先导航。
    Invoke-WbPageWarmupStep 'Mount' 'Todo'
    Invoke-WbPageWarmupStep 'Init' 'Todo'
    Invoke-WbPageWarmupStep 'List' 'Todo'
    Assert-True ($script:TodoDraft -and -not $script:PagesLoaded.Todo -and $script:CurrentPage -eq 'Overview') 'Staged Todo stays inactive on Overview'
    $tF1.title = 'fresh-after-warmup'
    Request-WbUiRefresh -Pages @('Todo')
    Invoke-WbPageWarmupStep 'Rows' 'Todo'
    Assert-True (-not $script:TodoDraft -and $script:UiDirty.Todo -and -not $script:TodoReady) 'Discard staged rows invalidated by a background change'
    Invoke-WbPageWarmupStep 'List' 'Todo'
    Show-Page 'Todo'
    Show-Page 'Settings'
    $beforeLateStep = $script:todoCount
    Invoke-WbPageWarmupStep 'Rows' 'Todo'
    Assert-True (-not $script:TodoDraft -and $script:todoCount -eq $beforeLateStep -and $script:Ui.TodoGrid.Items.Title -contains 'fresh-after-warmup') 'Early click uses latest state, late idle tick cannot overwrite it'
    Assert-True ($script:ovCount -gt 0 -and $script:todoCount -gt 0 -and $script:setCount -gt 0 -and $script:Ui.OverviewGrid.Items.Count + $script:Ui.OverviewTestGrid.Items.Count -eq 4 -and $script:Ui.TodoGrid.Items.Count -eq 4 -and $script:Ui.SettingsPlanRoot.Text -eq 'C:\plan-root-real') 'First render truly happens with non-empty task set (Overview 4, Todo 4, Settings applied)'
    $refOv = $script:Ui.OverviewGrid.ItemsSource
    $refOvTest = $script:Ui.OverviewTestGrid.ItemsSource
    $refTodo = $script:Ui.TodoGrid.ItemsSource
    $refSetRoot = $script:Ui.SettingsRootGrid.ItemsSource
    $refSetSrc = $script:Ui.SettingsSourceGrid.ItemsSource
    $script:Window.Dispatcher = [Windows.Threading.Dispatcher]::CurrentDispatcher
    $script:Ui.SettingsRootGrid.SelectedIndex = 0
    $selectedRoot = $script:Ui.SettingsRootGrid.SelectedItem
    $script:Ui.SettingsPlanRoot.Text = 'draft-plan'
    $script:Ui.SettingsSyncMinutes.Text = '71'
    $beforeExpiry = $script:SettingsProbeGen
    $script:PathProbeService.ClearCache()
    $script:ovCount = 0; $script:todoCount = 0; $script:setCount = 0
    foreach ($p in @('Overview', 'Todo', 'Settings', 'Links', 'Todo', 'Overview', 'Settings', 'Links', 'Overview')) { Show-Page $p }
    Assert-True ($script:ovCount -eq 0 -and $script:todoCount -eq 0 -and $script:setCount -eq 0) 'Zero-change revisit across Overview/Todo/Settings/Links rebuilds nothing (increments all 0)'
    Assert-True ($null -ne $refOv -and [object]::ReferenceEquals($script:Ui.OverviewGrid.ItemsSource, $refOv) -and [object]::ReferenceEquals($script:Ui.OverviewTestGrid.ItemsSource, $refOvTest) -and [object]::ReferenceEquals($script:Ui.TodoGrid.ItemsSource, $refTodo) -and [object]::ReferenceEquals($script:Ui.SettingsRootGrid.ItemsSource, $refSetRoot) -and [object]::ReferenceEquals($script:Ui.SettingsSourceGrid.ItemsSource, $refSetSrc) -and ($script:Ui.OverviewGrid.Items.Count + $script:Ui.OverviewTestGrid.Items.Count) -eq 4 -and $script:Ui.TodoGrid.Items.Count -eq 4) 'Zero-change revisit keeps every grid ItemsSource reference and row counts unchanged'
    Assert-True (($refOv -is [Workbench.Runtime.BatchObservableCollection[Workbench.Runtime.TaskRowItem]]) -and ($refOvTest -is [Workbench.Runtime.BatchObservableCollection[Workbench.Runtime.TaskRowItem]]) -and ($refTodo -is [Workbench.Runtime.BatchObservableCollection[Workbench.Runtime.TaskRowItem]])) 'OverviewGrid/OverviewTestGrid/TodoGrid use permanent BatchObservableCollection<TaskRowItem>'
    # Batch C: 实际增改任务并重刷总览/待办后，三张表常驻集合引用仍保持不变。
    $tMut = New-WbTask -Title 'batch-c-mut' -Kind 'Manual' -Due $nowFirst.AddHours(6) -Now $nowFirst
    $script:State.tasks = @($script:State.tasks) + @($tMut)
    $tF3.title = 'ov-active-manual-edited'
    Update-Overview
    Update-Todo
    Assert-True ([object]::ReferenceEquals($script:Ui.OverviewGrid.ItemsSource, $refOv) -and [object]::ReferenceEquals($script:Ui.OverviewTestGrid.ItemsSource, $refOvTest) -and [object]::ReferenceEquals($script:Ui.TodoGrid.ItemsSource, $refTodo) -and ($script:Ui.OverviewGrid.Items.Count + $script:Ui.OverviewTestGrid.Items.Count) -eq 5 -and $script:Ui.TodoGrid.Items.Count -eq 5) 'Task mutation updates all three grids in place without replacing ItemsSource reference'
    $script:State.tasks = @($tF1, $tF2, $tF3, $tF4)
    $tF3.title = 'ov-active-manual'
    Update-Overview
    Update-Todo

    $deadline = [datetime]::UtcNow.AddSeconds(3)
    while ($script:PathProbeTimer.IsEnabled -and [datetime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 10
        Receive-SettingsProbes
    }
    Assert-True ($script:SettingsProbeGen -gt $beforeExpiry -and !$script:PathProbeTimer.IsEnabled -and $selectedRoot.StatusText -eq '可访问' -and $script:Ui.SettingsPlanHint.Text -like '无法访问*') 'Expired Settings revisit drains probes and updates both statuses'
    Assert-True ([object]::ReferenceEquals($selectedRoot,$script:Ui.SettingsRootGrid.SelectedItem) -and $script:Ui.SettingsPlanRoot.Text -eq 'draft-plan' -and $script:Ui.SettingsSyncMinutes.Text -eq '71') 'Expired Settings revisit preserves selection and both drafts'

    # 临时 ETA（due 为空、binding.eta 有值）不得计入 NextDueBoundaryUtc，归档任务同样排除。
    $nowB = [datetimeoffset]::Now
    $normalDue = $nowB.AddHours(5)
    $script:State = New-WbState
    $script:State.tasks = @(
        @{ id = 'prov'; kind = 'NandEta'; archived = $false; done = $false; due = $null; binding = @{ etaKind = 'provisional'; eta = $nowB.AddMinutes(10).ToString('o') } },
        @{ id = 'arch'; kind = 'Manual'; archived = $true; done = $false; due = $nowB.AddHours(1).ToString('o'); binding = @{} },
        @{ id = 'normal'; kind = 'Manual'; archived = $false; done = $false; due = $normalDue.ToString('o'); binding = @{} }
    )
    $script:PageTimeBounds = @{ Overview = $null; Todo = $null }
    Update-WbPageTimeBounds -Page 'Overview' -Now $nowB
    $bInfo = $script:PageTimeBounds.Overview
    Assert-True ($bInfo.NextDueBoundaryUtc -eq $normalDue.UtcDateTime -and $bInfo.NextMidnightLocal -eq $nowB.LocalDateTime.Date.AddDays(1) -and $bInfo.EvaluatedUtc -eq $nowB.UtcDateTime) 'NextDueBoundaryUtc excludes provisional ETA (null due) and archived tasks'

    # 23:55 模拟跨日：跨日前（23:59）为 false 且不清 SessionCompletedIds，跨日后（00:01）为 true、清空并推进双快照。
    $dtNight = (Get-Date).Date.AddHours(23).AddMinutes(55)
    $nowNight = [datetimeoffset]$dtNight
    $script:State.tasks = @((New-WbTask -Title 'night-later' -Kind 'Manual' -Due $nowNight.AddHours(3) -Now $nowNight))
    $script:LastLocalDate = $nowNight.LocalDateTime.Date
    $script:SessionCompletedIds = New-Object 'System.Collections.Generic.HashSet[string]'
    [void]$script:SessionCompletedIds.Add('done-today-1')
    Update-WbPageTimeBounds -Page 'Overview' -Now $nowNight
    Update-WbPageTimeBounds -Page 'Todo' -Now $nowNight
    $script:UiDirty = @{ Overview = $false; Todo = $false; Settings = $false; NavBadge = $false; Status = $false }
    $beforeMidnight = $nowNight.AddMinutes(4)
    $earlyRoll = Test-WbLocalDateRollover $beforeMidnight
    $earlyCross = Test-WbTimeBoundaryCrossed 'Overview' $beforeMidnight
    Assert-True (-not $earlyRoll -and -not $earlyCross -and $script:SessionCompletedIds.Count -eq 1 -and $script:LastLocalDate -eq $nowNight.LocalDateTime.Date -and $null -ne $script:PageTimeBounds.Overview -and -not $script:UiDirty.Overview) 'Before midnight (23:59) neither rollover nor boundary check fires and SessionCompletedIds is kept'
    $script:UiDirty = @{ Overview = $false; Todo = $false; Settings = $false; NavBadge = $false; Status = $false }
    $afterMidnight = $nowNight.AddMinutes(6)
    $midCross = Test-WbTimeBoundaryCrossed 'Overview' $afterMidnight
    Assert-True ($midCross -and $script:SessionCompletedIds.Count -eq 0 -and $script:LastLocalDate -eq $afterMidnight.LocalDateTime.Date -and $null -ne $script:PageTimeBounds.Overview -and $null -ne $script:PageTimeBounds.Todo -and $script:PageTimeBounds.Overview.NextMidnightLocal -eq $afterMidnight.LocalDateTime.Date.AddDays(1) -and $script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:UiDirty.NavBadge) 'After midnight (00:01) clears SessionCompletedIds, advances bounds (not null) and dirties Overview/Todo/NavBadge'

    # Test-WbLocalDateRollover 独立于 PageTimeBounds：即使 PageTimeBounds 为 $null 也照常跨日清理。
    $savedBounds = $script:PageTimeBounds
    $script:PageTimeBounds = $null
    $script:LastLocalDate = $afterMidnight.LocalDateTime.Date.AddDays(-1)
    [void]$script:SessionCompletedIds.Add('carry-1')
    $script:UiDirty = @{ Overview = $false; Todo = $false; Settings = $false; NavBadge = $false; Status = $false }
    $nullBoundsRoll = Test-WbLocalDateRollover $afterMidnight
    Assert-True ($nullBoundsRoll -and $script:SessionCompletedIds.Count -eq 0 -and $script:LastLocalDate -eq $afterMidnight.LocalDateTime.Date -and $null -eq $script:PageTimeBounds -and $script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:UiDirty.NavBadge) 'Test-WbLocalDateRollover works independently of PageTimeBounds (null bounds safe)'
    $script:PageTimeBounds = $savedBounds

    # 普通 / Bake / 已完成未归档 到期边界 + 系统时间回拨（统一用正午基准避免跨午夜干扰）。
    $nowNoon = [datetimeoffset]((Get-Date).Date.AddHours(12))
    $script:LastLocalDate = $nowNoon.LocalDateTime.Date
    $dueCases = @(
        @{ Name = 'Manual'; Kind = 'Manual'; Done = $false },
        @{ Name = 'Bake'; Kind = 'Bake'; Done = $false },
        @{ Name = 'DoneUnarchived'; Kind = 'NandEta'; Done = $true }
    )
    foreach ($case in $dueCases) {
        $dueAt = $nowNoon.AddMinutes(10)
        $script:State.tasks = @(
            @{ id = 'due-target'; kind = $case.Kind; archived = $false; done = $case.Done; due = $dueAt.ToString('o'); binding = @{} },
            @{ id = 'due-later'; kind = 'Manual'; archived = $false; done = $false; due = $nowNoon.AddHours(3).ToString('o'); binding = @{} }
        )
        Update-WbPageTimeBounds -Page 'Overview' -Now $nowNoon
        $picked = ($script:PageTimeBounds.Overview.NextDueBoundaryUtc -eq $dueAt.UtcDateTime)
        $script:UiDirty = @{ Overview = $false; Todo = $false; Settings = $false; NavBadge = $false; Status = $false }
        $early = Test-WbTimeBoundaryCrossed 'Overview' $nowNoon.AddMinutes(9)
        $hit = Test-WbTimeBoundaryCrossed 'Overview' $dueAt
        Assert-True ($picked -and -not $early -and $hit -and $script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:UiDirty.NavBadge -and $null -ne $script:PageTimeBounds.Overview -and $null -ne $script:PageTimeBounds.Todo) "Due boundary cross works for $($case.Name) and advances both bounds without nulling"
    }
    Update-WbPageTimeBounds -Page 'Todo' -Now $nowNoon
    $script:UiDirty = @{ Overview = $false; Todo = $false; Settings = $false; NavBadge = $false; Status = $false }
    $smallBack = Test-WbTimeBoundaryCrossed 'Todo' $nowNoon.AddSeconds(-3)
    Update-WbPageTimeBounds -Page 'Todo' -Now $nowNoon
    $script:UiDirty = @{ Overview = $false; Todo = $false; Settings = $false; NavBadge = $false; Status = $false }
    $backHit = Test-WbTimeBoundaryCrossed 'Todo' $nowNoon.AddSeconds(-10)
    Assert-True (-not $smallBack -and $backHit -and $script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:UiDirty.NavBadge) 'Clock rollback beyond tolerance dirties Overview/Todo/NavBadge and small jitter is ignored'

    # 缺陷 2 / 缺陷 7：停留在 Links 后台页，连续推进 已完成未归档到期 -> Bake 到期(NavBadge 变红) -> 跨午夜清 SessionCompletedIds。
    $nowBg = [datetimeoffset]((Get-Date).Date.AddHours(12))
    $tDoneBg = New-WbTask -Title 'bg-done-unarchived' -Kind 'NandEta' -Due $nowBg.AddMinutes(10) -Status 'Done' -Now $nowBg -Binding @{ segments = @() }
    $tBakeBg = New-WbTask -Title 'bg-bake-due' -Kind 'Bake' -Due $nowBg.AddMinutes(25) -Now $nowBg
    $script:State = New-WbState
    $script:State.tasks = @($tDoneBg, $tBakeBg)
    $script:State.settings.logRoot = $run
    $script:CurrentPage = 'Links'
    $script:LastLocalDate = $nowBg.LocalDateTime.Date
    $script:SessionCompletedIds = New-Object 'System.Collections.Generic.HashSet[string]'
    [void]$script:SessionCompletedIds.Add([string]$tDoneBg.id)
    $script:PageTimeBounds = @{ Overview = $null; Todo = $null }
    $script:UiDirty = @{ Overview = $false; Todo = $false; Settings = $false; NavBadge = $true; Status = $false }
    $script:simClockNow = $null
    $script:prevGetTaskViewsSim = ${function:Get-WbTaskViews}
    function Get-WbTaskViews($State, [datetimeoffset]$Now) {
        if ($null -ne $script:simClockNow) { $Now = $script:simClockNow }
        & $script:prevGetTaskViewsSim $State $Now
    }
    function Invoke-SimBgCheck([datetimeoffset]$At) {
        $script:simClockNow = $At
        try {
            [void](Test-WbLocalDateRollover $At)
            [void](Test-WbTimeBoundaryCrossed 'Overview' $At)
            [void](Test-WbTimeBoundaryCrossed 'Todo' $At)
            Invoke-WbFlushUiDirty
        } finally {
            $script:simClockNow = $null
        }
    }
    Invoke-SimBgCheck $nowBg
    $bgInitOk = ($script:Ui.NavTodoBadge.Background -eq 'Brush.Accent' -and $script:PageTimeBounds.Overview.NextDueBoundaryUtc -eq $nowBg.AddMinutes(10).UtcDateTime -and $script:SessionCompletedIds.Count -eq 1)
    $script:ovCount = 0; $script:todoCount = 0
    Invoke-SimBgCheck $nowBg.AddMinutes(10)
    $bgStep1Ok = ($null -ne $script:PageTimeBounds.Overview -and $null -ne $script:PageTimeBounds.Todo -and $script:PageTimeBounds.Overview.NextDueBoundaryUtc -eq $nowBg.AddMinutes(25).UtcDateTime -and $script:Ui.NavTodoBadge.Background -eq 'Brush.Accent' -and $script:SessionCompletedIds.Count -eq 1 -and $script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:ovCount -eq 0)
    Invoke-SimBgCheck $nowBg.AddMinutes(25)
    $bgStep2Ok = ($script:Ui.NavTodoBadge.Background -eq 'Brush.Red' -and $script:SessionCompletedIds.Count -eq 1 -and $null -ne $script:PageTimeBounds.Overview -and $null -ne $script:PageTimeBounds.Todo -and $script:ovCount -eq 0 -and $script:todoCount -eq 0)
    $nextDayBg = [datetimeoffset]$nowBg.LocalDateTime.Date.AddDays(1).AddMinutes(5)
    Invoke-SimBgCheck $nextDayBg
    $bgMidOk = ($script:SessionCompletedIds.Count -eq 0 -and $script:LastLocalDate -eq $nextDayBg.LocalDateTime.Date -and -not (Test-TaskCompletedToday $tDoneBg $nextDayBg.LocalDateTime.Date) -and $script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:ovCount -eq 0)
    Assert-True ($bgInitOk -and $bgStep1Ok -and $bgStep2Ok -and $bgMidOk) 'Background Links double boundary chain: done-unarchived due advances bounds -> Bake due turns NavBadge Red -> midnight clears SessionCompletedIds with zero background page rebuilds'
    Set-Item Function:\Get-WbTaskViews $script:prevGetTaskViewsSim

    # 缺陷 3c：Get-TaskStatusVisual / New-TaskRowValues 共用传入的同一个 $Now，行内不再自行取 [datetimeoffset]::Now。
    $statusFnAst = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-TaskStatusVisual' }, $true)
    $rowValuesFnAst = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'New-TaskRowValues' }, $true)
    $noSelfNow = ($null -ne $statusFnAst -and $null -ne $rowValuesFnAst -and $statusFnAst.Extent.Text -notmatch '::Now' -and $rowValuesFnAst.Extent.Text -notmatch '::Now')
    $dueX = [datetimeoffset]((Get-Date).Date.AddHours(15))
    $taskX = New-WbTask -Title 'shared-now' -Kind 'NandEta' -Due $dueX -Now $dueX.AddHours(-2) -Binding @{ etaKind = 'final' }
    $beforeX = $dueX.AddSeconds(-1)
    $afterX = $dueX.AddSeconds(1)
    $ovRowBefore = New-OverviewRow $taskX $beforeX
    $todoRowBefore = New-TodoRow $taskX $beforeX $false
    $ovRowAfter = New-OverviewRow $taskX $afterX
    $todoRowAfter = New-TodoRow $taskX $afterX $false
    Assert-True ($noSelfNow -and $ovRowBefore.WorkStatusText -ne '逾期' -and $ovRowBefore.Due -like '今日*' -and $todoRowBefore.WorkStatusText -ne '逾期' -and $todoRowBefore.DueState -like '今日*' -and $ovRowAfter.WorkStatusText -eq '逾期' -and $ovRowAfter.Due -like '逾期*' -and $todoRowAfter.WorkStatusText -eq '逾期' -and $todoRowAfter.DueState -like '逾期*') 'Row rendering uses one shared Now: status and due bucket never disagree across due second'

    # 缺陷 3a / 缺陷 7：无数据变化且未越边界的最小化 -> 恢复 = 只停/启 UiTimer，0 次重刷且不标脏。
    $savedUiTimer = $script:UiTimer
    $fakeTimer = [pscustomobject]@{ Enabled = $true }
    $fakeTimer | Add-Member ScriptMethod Start { $this.Enabled = $true }
    $fakeTimer | Add-Member ScriptMethod Stop { $this.Enabled = $false }
    $script:UiTimer = $fakeTimer
    $script:State = New-WbState
    $script:State.tasks = @((New-WbTask -Title 'min-future' -Kind 'Manual' -Due ([datetimeoffset]::Now.AddDays(2))))
    $script:LastLocalDate = [datetime]::Today
    Update-WbPageTimeBounds -Page 'Overview' -Now ([datetimeoffset]::Now)
    Update-WbPageTimeBounds -Page 'Todo' -Now ([datetimeoffset]::Now)
    $script:Window = @{ IsVisible = $true; WindowState = 'Normal' }
    $script:ContentRendered = $true
    $script:CurrentPage = 'Overview'
    $script:UiDirty = @{ Overview = $false; Todo = $false; Settings = $false; NavBadge = $false; Status = $false }
    $script:ovCount = 0
    $script:Window.WindowState = 'Minimized'
    Update-VisibleUiTimer
    $minStoppedClean = (-not $fakeTimer.Enabled -and -not $script:UiDirty.Overview -and -not $script:UiDirty.Todo -and -not $script:UiDirty.NavBadge -and -not $script:UiDirty.Status -and $script:ovCount -eq 0)
    $script:Window.WindowState = 'Normal'
    Update-VisibleUiTimer
    $minRestoredClean = ($fakeTimer.Enabled -and $script:ovCount -eq 0 -and -not $script:UiDirty.Overview -and -not $script:UiDirty.Todo)
    $script:UiTimer = $savedUiTimer
    Assert-True ($minStoppedClean -and $minRestoredClean) 'Clean minimize stops UiTimer without dirtying and restore restarts it with 0 redraws'

    # 缺陷 4 / 缺陷 7：设置页编辑草稿期间零变更同步完成只轻量更新同步状态，不覆盖输入框、不重建两张表格。
    $script:State = New-WbState
    $script:State.tasks = @((New-WbTask -Title 'keep-draft-task' -Kind 'Manual' -Due ([datetimeoffset]::Now.AddHours(4))))
    $script:State.settings.planRoot = 'saved-plan'
    $script:State.settings.syncMinutes = 30
    $script:State.settings.logRoot = $run
    $script:State.settings.logRoots = @($run)
    $script:State.settings.syncSourceStatus = @{}
    $script:State.lastSyncOk = $true
    $script:State.lastSync = ([datetimeoffset]::Now.AddMinutes(-20)).ToString('o')
    $script:StateNeedsSave = $false
    $script:LastSyncSaveUtc = [datetimeoffset]::UtcNow
    $script:saveShouldFail = $false
    $script:StateDir = $run
    $script:PagesLoaded = @{ Overview = $true; Todo = $true; Settings = $true }
    $script:Window = @{ IsVisible = $true; WindowState = 'Normal' }
    $script:CurrentPage = 'Settings'
    Update-Settings
    $refDraftRoot = $script:Ui.SettingsRootGrid.ItemsSource
    $refDraftSrc = $script:Ui.SettingsSourceGrid.ItemsSource
    $script:Ui.SettingsPlanRoot.Text = 'draft-plan-root'
    $script:Ui.SettingsSyncMinutes.Text = '73'
    $script:setCount = 0
    $script:ovCount = 0
    $script:todoCount = 0
    $script:UiDirty = @{ Overview = $false; Todo = $false; Settings = $false; NavBadge = $false; Status = $false }
    $zeroCheckedAt = ([datetimeoffset]::Now.AddMinutes(-1)).ToString('o')
    $zeroRes = @{
        Roots = @(Get-WbLogRoots $script:State); StateDir = $script:StateDir; SourceFingerprint = 'current'; Ok = $true
        SourceResults = @(); SourceStatus = @{}; Notes = @(); Message = ''; CheckedAt = $zeroCheckedAt
        Completed = @(); AutoMerged = @(); UpdatedCache = $null; Pending = @{}; TaskUpdates = @{}
    }
    Invoke-TestCompletion $zeroRes
    $expectedLastText = '上次检查：' + ([datetimeoffset]::Parse($zeroCheckedAt)).LocalDateTime.ToString('yyyy-MM-dd HH:mm')
    Assert-True ($script:setCount -eq 0 -and $script:ovCount -eq 0 -and $script:todoCount -eq 0 -and $script:Ui.SettingsPlanRoot.Text -ceq 'draft-plan-root' -and $script:Ui.SettingsSyncMinutes.Text -ceq '73' -and $script:Ui.SettingsLast.Text -eq $expectedLastText -and [object]::ReferenceEquals($script:Ui.SettingsRootGrid.ItemsSource, $refDraftRoot) -and [object]::ReferenceEquals($script:Ui.SettingsSourceGrid.ItemsSource, $refDraftSrc) -and -not $script:UiDirty.Settings) 'Zero-change sync completion while editing Settings keeps drafts and grid ItemsSource refs and updates SettingsLast'

    # 公共：真实 UiTimer 15s tick 回调与无副作用保存/提醒桩。
    $uiTimerBinding = @($ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.InvokeMemberExpressionAst] -and $n.Expression.Extent.Text -eq '$script:UiTimer' -and $n.Member.Value -eq 'Add_Tick' }, $true))
    if ($uiTimerBinding.Count -ne 1 -or $uiTimerBinding[0].Arguments[0] -isnot [System.Management.Automation.Language.ScriptBlockExpressionAst]) { throw 'UiTimer Add_Tick callback not found' }
    $uiTickText = $uiTimerBinding[0].Arguments[0].Extent.Text
    $uiTimerTickCallback = [scriptblock]::Create($uiTickText.Substring(1, $uiTickText.Length - 2))
    function Request-ReminderSchedule { }
    $script:saveShouldFail = $false
    $script:Load = @{ Recovered = $false; RecoveryRequired = $false; Errors = @() }
    $script:StateDir = $run
    $script:LastLocalDate = [datetime]::Today
    $script:SessionCompletedIds = New-Object 'System.Collections.Generic.HashSet[string]'
    $script:Window = @{ IsVisible = $true; WindowState = 'Normal' }

    # 回归 (a)：停留在 Bake 页把已有 Bake 截止从 3 小时后改到 2.5 秒后，时间边界立即同步，下一真实 tick 将 NavBadge 刷成红。
    $tA0 = [datetimeoffset]::Now
    $tBakeA = New-WbTask -Title 'bake-edit-src' -Kind 'Bake' -Due $tA0.AddHours(3) -Now $tA0
    $script:State = New-WbState
    $script:State.tasks = @($tBakeA)
    $script:State.settings.logRoot = $run
    $script:State.settings.logRoots = @($run)
    $script:PagesLoaded = @{ Overview = $true; Todo = $true; Bake = $true; Settings = $true }
    $script:CurrentPage = 'Bake'
    $script:PageTimeBounds = @{ Overview = $null; Todo = $null }
    Update-WbPageTimeBounds -Page 'Overview' -Now $tA0
    Update-WbPageTimeBounds -Page 'Todo' -Now $tA0
    $script:NandOverdueIds = Get-WbNandOverdueIdSignature $tA0
    $script:UiDirty = @{ Overview = $false; Todo = $false; Settings = $false; NavBadge = $true; Status = $false }
    Update-NavBadge
    $badgeBeforeEditAccent = ($script:Ui.NavTodoBadge.Background -eq 'Brush.Accent')
    $dueA = [datetimeoffset]::Now.AddSeconds(2.5)
    $bakeArgA = @{ sample = 'LOT-A2'; tempC = 125; minutes = 150; condition = '自定义时长' }
    $script:ovCount = 0; $script:todoCount = 0
    $savedA = Save-BakeReminder $tBakeA $bakeArgA $dueA
    $boundsSyncedNow = ($null -ne $savedA -and $script:PageTimeBounds.Overview.NextDueBoundaryUtc -eq $dueA.UtcDateTime -and $script:PageTimeBounds.Todo.NextDueBoundaryUtc -eq $dueA.UtcDateTime)
    Assert-True ($badgeBeforeEditAccent -and $boundsSyncedNow -and $script:CurrentPage -eq 'Bake' -and $script:Ui.NavTodoBadge.Background -eq 'Brush.Accent' -and -not $script:UiDirty.NavBadge -and $script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:ovCount -eq 0 -and $script:todoCount -eq 0) 'Editing Bake due on Bake page immediately syncs Overview/Todo NextDueBoundaryUtc and flushes badge once while still Accent'
    while ([datetimeoffset]::Now -lt $dueA.AddMilliseconds(150)) { Start-Sleep -Milliseconds 100 }
    $badgeStillAccentBeforeTick = ($script:Ui.NavTodoBadge.Background -eq 'Brush.Accent')
    & $uiTimerTickCallback
    Assert-True ($badgeStillAccentBeforeTick -and $script:Ui.NavTodoBadge.Background -eq 'Brush.Red' -and $script:Ui.NavTodoBadgeText.Text -eq '1' -and $script:CurrentPage -eq 'Bake' -and $script:ovCount -eq 0 -and $script:todoCount -eq 0 -and -not $script:UiDirty.NavBadge) 'Real UI timer tick after Bake due turns NavBadge Red on Bake page without rebuilding Overview/Todo grids'

    # 回归 (b)：设置页零任务变更但来源状态变为 Network 53 失败，原地更新「最近状态」，ItemsSource/选中项/草稿完整保留。
    $srcDefB = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-SettingsSourceRows' }, $true)
    . ([scriptblock]::Create($srcDefB.Extent.Text))
    $srcGridB = New-Object System.Windows.Controls.DataGrid
    $script:Ui.SettingsSourceGrid = $srcGridB
    $srcA = @{ id = 'src-ok'; name = '测试机A'; uncRoot = '\\192.0.2.11\share'; enabled = $true; sameDirJson = $true }
    $srcB = @{ id = 'src-net53'; name = '测试机B'; uncRoot = '\\192.0.2.99\share'; enabled = $true; sameDirJson = $false }
    $script:State = New-WbState
    $script:State.settings.sessionSources = @($srcA, $srcB)
    $script:State.settings.syncSourceStatus = @{}
    $script:State.settings.planRoot = 'D:\saved-plan'
    $script:State.settings.syncMinutes = 30
    $script:State.settings.logRoot = $run
    $script:State.settings.logRoots = @($run)
    $script:State.lastSyncOk = $true
    $script:State.lastSync = ([datetimeoffset]::Now.AddMinutes(-30)).ToString('o')
    $script:State.syncMessages = @('previous ok')
    $script:State.tasks = @((New-WbTask -Title 'keep-task-unchanged' -Kind 'Manual' -Due ([datetimeoffset]::Now.AddHours(6))))
    $script:StateNeedsSave = $false
    $script:LastSyncSaveUtc = [datetimeoffset]::UtcNow
    $script:saveShouldFail = $false
    $script:PagesLoaded = @{ Overview = $true; Todo = $true; Settings = $true }
    $script:CurrentPage = 'Settings'
    $script:Window = @{ IsVisible = $true; WindowState = 'Normal' }
    Update-Settings
    $initialStatusB = ($null -ne $srcGridB.ItemsSource -and $srcGridB.ItemsSource.Count -eq 2 -and [string]$srcGridB.ItemsSource[0].StatusText -ceq '尚未检查' -and [string]$srcGridB.ItemsSource[1].StatusText -ceq '尚未检查')
    $script:Ui.SettingsPlanRoot.Text = 'D:\draft-path-73'
    $script:Ui.SettingsSyncMinutes.Text = '73'
    $srcGridB.SelectedItem = $srcGridB.Items[1]
    $refSrcItemsB = $srcGridB.ItemsSource
    $refSrcRowB = $srcGridB.Items[1]
    $selSrcBeforeB = $srcGridB.SelectedItem
    $script:setCount = 0; $script:ovCount = 0; $script:todoCount = 0
    $script:UiDirty = @{ Overview = $false; Todo = $false; Settings = $false; NavBadge = $false; Status = $false }
    $netCheckedAt = ([datetimeoffset]::Now.AddMinutes(-1)).ToString('o')
    $res53 = @{
        Roots = @(Get-WbLogRoots $script:State); StateDir = $script:StateDir; SourceFingerprint = 'current'; Ok = $false
        SourceResults = @(
            @{ SourceId = 'src-ok'; Name = '测试机A'; Ok = $true; Copied = 4; Skipped = 2; ErrorCategory = $null; ErrorCode = 0; Message = '复制 4 个，跳过 2 个'; CheckedAt = $netCheckedAt },
            @{ SourceId = 'src-net53'; Name = '测试机B'; Ok = $false; Copied = 0; Skipped = 0; ErrorCategory = 'Network'; ErrorCode = 53; Message = '找不到网络路径'; CheckedAt = $netCheckedAt }
        )
        SourceStatus = @{}; Notes = @('测试机B：找不到网络路径'); Message = '部分内网来源检查失败'; CheckedAt = $netCheckedAt
        Completed = @(); AutoMerged = @(); UpdatedCache = $null; Pending = @{}; TaskUpdates = @{}
    }
    Invoke-TestCompletion $res53
    $expectedNetLastText = '上次检查：' + ([datetimeoffset]::Parse($netCheckedAt)).LocalDateTime.ToString('yyyy-MM-dd HH:mm')
    Assert-True ($initialStatusB -and -not $script:Sync.SaveFailed -and $script:setCount -eq 0 -and $script:ovCount -eq 0 -and $script:todoCount -eq 0 -and -not $script:UiDirty.Settings -and $script:Ui.SettingsLast.Text -eq $expectedNetLastText) 'Network 53 source-only sync runs zero task/Settings rebuilds and updates SettingsLast'
    Assert-True ([object]::ReferenceEquals($srcGridB.ItemsSource, $refSrcItemsB) -and [object]::ReferenceEquals($srcGridB.Items[1], $refSrcRowB) -and [object]::ReferenceEquals($srcGridB.SelectedItem, $selSrcBeforeB) -and $script:Ui.SettingsPlanRoot.Text -ceq 'D:\draft-path-73' -and $script:Ui.SettingsSyncMinutes.Text -ceq '73') 'Network 53 sync keeps SettingsSourceGrid ItemsSource/row/selection references and Settings drafts unchanged'
    Assert-True ([string]$srcGridB.Items[0].StatusText -ceq '正常：复制 4，跳过 2' -and [string]$srcGridB.Items[1].StatusText -ceq '失败：Network [53]' -and [string]$refSrcRowB.StatusText -ceq '失败：Network [53]') 'SettingsSourceGrid StatusText updates in place to latest Network [53] failure and OK status'

    # 回归 (c)：停在 Todo 最小化期间 NAND 到期，恢复可见真实刷新已变红且同步 NandOverdueIds，紧接着下一次 15s tick 0 次重刷。
    $savedUiTimerC = $script:UiTimer
    $fakeTimerC = [pscustomobject]@{ Enabled = $true }
    $fakeTimerC | Add-Member ScriptMethod Start { $this.Enabled = $true }
    $fakeTimerC | Add-Member ScriptMethod Stop { $this.Enabled = $false }
    $script:UiTimer = $fakeTimerC
    $tC0 = [datetimeoffset]::Now
    $dueC = $tC0.AddSeconds(2.5)
    $nTaskC = New-WbTask -Title 'todo-nand-min-due' -Kind 'NandEta' -Due $dueC -Now $tC0 -Binding @{ etaKind = 'final'; segments = @() }
    $script:State = New-WbState
    $script:State.tasks = @($nTaskC)
    $script:State.settings.logRoot = $run
    $script:State.settings.logRoots = @($run)
    $script:PagesLoaded = @{ Overview = $true; Todo = $true; Settings = $true }
    $script:CurrentPage = 'Todo'
    $script:Filter = 'All'
    $script:ShowArchive = $false
    $script:Ui.TodoSearch.Text = ''
    $script:Window = @{ IsVisible = $true; WindowState = 'Normal' }
    $script:LastLocalDate = [datetime]::Today
    $script:PageTimeBounds = @{ Overview = $null; Todo = $null }
    $script:NandOverdueIds = ''
    $script:UiDirty = @{ Overview = $false; Todo = $true; Settings = $false; NavBadge = $true; Status = $false }
    Invoke-WbFlushUiDirty
    $cInitOk = ($script:Ui.TodoGrid.Items.Count -eq 1 -and $script:Ui.TodoGrid.Items[0].WorkStatusText -ne '逾期' -and $script:NandOverdueIds -eq '' -and $script:PageTimeBounds.Todo.NextDueBoundaryUtc -eq $dueC.UtcDateTime)
    Update-WbPageTimeBounds -Page 'Overview' -Now $tC0
    $script:UiDirty = @{ Overview = $false; Todo = $false; Settings = $false; NavBadge = $false; Status = $false }
    $todoCountBeforeMin = $script:todoCount
    $script:Window.WindowState = 'Minimized'
    Update-VisibleUiTimer
    $minStoppedC = (-not $fakeTimerC.Enabled -and -not $script:UiDirty.Todo)
    while ([datetimeoffset]::Now -lt $dueC.AddMilliseconds(150)) { Start-Sleep -Milliseconds 100 }
    $noRedrawWhileMinC = ($script:todoCount -eq $todoCountBeforeMin)
    $script:Window.WindowState = 'Normal'
    Update-VisibleUiTimer
    $cRestoreOk = ($fakeTimerC.Enabled -and $script:todoCount -eq ($todoCountBeforeMin + 1) -and $script:Ui.TodoGrid.Items.Count -eq 1 -and $script:Ui.TodoGrid.Items[0].WorkStatusText -eq '逾期' -and $script:NandOverdueIds -ceq [string]$nTaskC.id -and -not $script:UiDirty.Todo -and -not $script:UiDirty.NavBadge -and -not $script:UiDirty.Status)
    $refTodoAfterRestoreC = $script:Ui.TodoGrid.ItemsSource
    $todoCountAfterRestoreC = $script:todoCount
    $ovCountAfterRestoreC = $script:ovCount
    & $uiTimerTickCallback
    $script:UiTimer = $savedUiTimerC
    Assert-True ($cInitOk -and $minStoppedC -and $noRedrawWhileMinC -and $cRestoreOk) 'NAND due during Todo minimize refreshes TodoGrid to overdue on restore and syncs NandOverdueIds'
    Assert-True ($script:todoCount -eq $todoCountAfterRestoreC -and $script:ovCount -eq $ovCountAfterRestoreC -and [object]::ReferenceEquals($script:Ui.TodoGrid.ItemsSource, $refTodoAfterRestoreC) -and -not $script:UiDirty.Todo -and -not $script:UiDirty.NavBadge) 'Next 15s UI timer tick after minimized NAND restore causes 0 redraws and keeps TodoGrid.ItemsSource reference'
} finally {
    if ($script:PathProbeService) { Stop-WbLaunchAndProbeServices }
    Remove-Item -LiteralPath $run -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host "Passed: $script:Pass Failed: $script:Fail"
if ($script:Fail -gt 0) { exit 1 }
