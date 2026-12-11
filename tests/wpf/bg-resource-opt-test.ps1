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
    foreach ($name in @('Test-WbUiVisible', 'Request-WbUiRefresh', 'Request-TaskUiRefresh', 'Invoke-WbFlushUiDirty', 'Get-WbSourceStatusSignature', 'Test-SyncSourceStatusChanged', 'Set-SyncFailure', 'Save-CurrentState', 'Remove-SyncResources', 'Clear-SyncJob', 'Complete-SyncScan')) {
        $definition = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
        if (-not $definition) { throw "Missing WPF function $name" }
        . ([scriptblock]::Create($definition.Extent.Text))
    }
    Add-Type -AssemblyName PresentationFramework
    $script:Window = New-Object System.Windows.Window
    $script:UiDirty = @{ Overview = $true; Todo = $false; Settings = $false; Status = $true }
    $script:CurrentPage = 'Overview'
    $script:draws = 0
    function Update-StatusBar { $script:draws++ }
    function Update-NavBadge { }
    function Update-Overview { $script:draws++ }
    function Update-Todo { $script:draws++ }
    function Update-Settings { $script:draws++ }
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
    Assert-True ($script:draws -eq 2 -and -not $script:UiDirty.Status -and -not $script:UiDirty.Overview) 'Restored window flushes dirty flags'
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
    Assert-True (-not $script:UiDirty.Status -and -not $script:UiDirty.Overview -and $script:UiDirty.Todo -and $script:draws -eq ($beforeDraws + 2)) 'Visible window flushes status and active-page dirtiness'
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

    $now = [datetimeoffset]::Now
    $shown = New-WbState
    $shown.tasks = @(@{ id = 'active'; archived = $false; done = $false }, @{ id = 'old'; archived = $true }, @{ id = 'recent'; archived = $true })
    $shown.shown = @{ 'active|x' = $now.AddDays(-100).ToString('o'); 'old|x' = $now.AddDays(-100).ToString('o'); 'recent|x' = $now.AddDays(-1).ToString('o'); 'deleted|x' = $now.ToString('o') }
    Register-WbShown $shown @() $now
    Assert-True ($shown.shown.ContainsKey('active|x') -and $shown.shown.ContainsKey('recent|x') -and -not $shown.shown.ContainsKey('old|x') -and -not $shown.shown.ContainsKey('deleted|x')) 'Shown pruning retains active and recent entries'
} finally {
    Remove-Item -LiteralPath $run -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host "Passed: $script:Pass Failed: $script:Fail"
if ($script:Fail -gt 0) { exit 1 }
