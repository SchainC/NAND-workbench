. (Join-Path $PSScriptRoot 'TraeGuide.ps1')
$script:WbTraeApiFile = Join-Path (Split-Path -Parent $PSScriptRoot) 'UsageTraeApi.ps1'
if ([IO.File]::Exists($script:WbTraeApiFile)) { . $script:WbTraeApiFile }

function script:Test-WbTraeSaved {
    return [IO.File]::Exists((Join-Path $script:StateDir 'usage\trae-usage-latest.json'))
}

function script:Import-WbTraeApiModule {
    return [bool](Get-Command Test-WbTraeCredentials -ErrorAction SilentlyContinue)
}

function script:Test-WbTraeApiConfigured {
    if (-not (Import-WbTraeApiModule)) { return $false }
    $dbPath = Join-Path $script:StateDir 'usage\usage.db'
    return (Test-WbTraeCredentials $dbPath)
}

function script:Set-WbTraeStatus([string]$Message, [string]$State) {
    $script:TraeStatus = $Message
    $script:TraeState = $State
    $view = $script:Usage.View
    if (-not $view) { return }
    $view.TraeState = $State
    if ($view.App -ne 'claude') {
        $view.StatusText = $Message
        $view.Root.FindName('UsageStatus').Text = $Message
        $view.Root.FindName('UsageStatus').ToolTip = $Message
        $view.Root.FindName('UsageSettingsSyncStatus').Text = $Message
        & $view.RefreshSyncLabel $view
    }
}

function script:Get-WbTraeStepText([string]$Step) {
    switch ($Step) {
        'ApiLogin' { '正在登录 TRAE 企业版接口（免浏览器）…' }
        'ApiFetch' { '正在拉取近 30 天用量明细…' }
        'Open'     { '正在打开专用浏览器窗口…' }
        'Login'    { '请在刚打开的专用窗口中登录 TRAE 企业版。' }
        'Navigate' { '请在专用窗口进入「个人用量 → 用量管理」。' }
        'Page'     { '正在识别个人用量页面，请等待页面加载…' }
        'Select'   { '正在读取套餐额度并选择近 30 天…' }
        'Export'   { '官网正在生成近 30 天的明细，可能需要几分钟。' }
        'Download' { '正在下载并核对官方明细…' }
        'Save'     { '正在更新本地数据…' }
        default    { '正在检查 TRAE 登录状态…' }
    }
}

function script:Request-WbTraeCancel([switch]$Restart) {
    $job = $script:TraeJob
    if (-not $job) { return }
    $progress = $job.Progress
    [Threading.Monitor]::Enter($progress.SyncRoot)
    try {
        if ($progress.Step -eq 'Save' -or $progress.Cancel) { return }
        $progress.Cancel = $true
        $job.Restart = [bool]$Restart
    } finally { [Threading.Monitor]::Exit($progress.SyncRoot) }
    Show-WbTraeGuide 'Running'
}

function script:Start-WbTraeRefresh([switch]$Automatic, [switch]$Interactive, [switch]$Retry, [switch]$UseApi) {
    if ($script:Closed) { return }
    if ($script:TraeJob) {
        if (-not $Automatic) { Show-WbTraeGuide 'Running' }
        return
    }
    $dir = Join-Path $script:StateDir 'usage'
    $hasApiCreds = Test-WbTraeApiConfigured
    $runApi = [bool]($UseApi -or ($hasApiCreds -and -not $Interactive))
    if ($Automatic) {
        $hasProfile = [IO.Directory]::Exists((Join-Path $dir 'trae-browser-profile'))
        if ($script:IsAutomatedRun -or (-not $hasApiCreds -and -not $hasProfile) -or -not (Test-WbTraeSaved)) { return }
        $settings = Join-Path $dir 'settings.json'
        if ([IO.File]::Exists($settings)) {
            $saved = [IO.File]::ReadAllText($settings, [Text.Encoding]::UTF8) | ConvertFrom-Json
            if ($null -ne $saved.AutoTrae -and -not $saved.AutoTrae) { return }
        }
    } elseif (-not $Interactive -and -not $Retry -and -not $UseApi) {
        if ($script:TraeState -eq 'Failed') { Show-WbTraeGuide 'Failed'; return }
        if ($script:TraeState -eq 'Login') { Show-WbTraeGuide 'Intro'; return }
        if (-not $hasApiCreds -and -not (Test-WbTraeSaved)) { Show-WbTraeGuide 'Intro'; return }
    }
    $worker = {
        param($app, $db, $auto, $progress, $interactive, $useApi)
        $ErrorActionPreference = 'Stop'
        . (Join-Path $app 'UsageStore.ps1')
        if ($useApi) {
            . (Join-Path $app 'UsageTraeApi.ps1')
            $result = Invoke-WbTraeApiSync -DbPath $db -Automatic:$auto -Progress $progress
        } else {
            . (Join-Path $app 'UsageTraeBrowser.ps1')
            $result = Invoke-WbTraeBrowserSync -DbPath $db -Automatic:$auto -Progress $progress -Interactive:$interactive
        }
        [pscustomobject]@{NeedsLogin=$result.NeedsLogin; CountRows=$result.RowCount; Downloaded=$result.Downloaded
                          TotalTokens=$result.TotalTokens; BillableTokens=$result.BillableTokens; Calls=$result.Calls
                          SyncMode=$(if ($useApi) { 'api' } else { 'browser' })}
    }
    $ps = [powershell]::Create()
    $step = if ($runApi) { 'ApiLogin' } elseif ($Interactive) { 'Open' } else { 'Check' }
    $progress = [hashtable]::Synchronized(@{Step=$step; Cancel=$false})
    try {
        [void]$ps.AddScript($worker.ToString()).AddArgument((Split-Path $script:WpfDir -Parent)).AddArgument((Join-Path $dir 'usage.db')).AddArgument([bool]$Automatic).AddArgument($progress).AddArgument([bool]$Interactive).AddArgument([bool]$runApi)
        $script:TraeJob = @{ Ps=$ps; Async=$ps.BeginInvoke(); Progress=$progress; Shown=$step
                             Interactive=[bool]$Interactive; Automatic=[bool]$Automatic; UseApi=[bool]$runApi; Previous=$script:TraeState }
    } catch {
        $ps.Dispose()
        throw
    }
    $script:TraeTimer.Interval = [timespan]::FromMilliseconds(300)
    $script:TraeTimer.Start()
    Set-WbTraeStatus (Get-WbTraeStepText $step) 'Running'
    if (-not $Automatic) { Show-WbTraeGuide 'Running' }
}

function script:Set-WbTraeFailure([string]$Message, [string]$Step) {
    $script:TraeFailureAction = 'Retry'
    if ($Message -match '重新登录|登录超时|登录窗口已关闭|浏览器启动失败|未识别到官方用量|登录失败|凭据无法解密') {
        $script:TraeFailureAction = 'Login'
    } elseif ($Message -match '默认浏览器|默认 HTTPS') {
        $script:TraeFailureAction = 'Official'
        $Message = '请将 Chrome 或 Edge 设为 Windows 默认浏览器，再重新连接。也可以打开官网查看用量并手工录入额度。'
    } elseif ($Step -eq 'Save') {
        $Message = '本地数据保存失败，请检查磁盘空间和数据目录权限。'
    } elseif ($Message -notmatch '官方|官网|用量|导出|明细|浏览器|账号|接口|TRAE') {
        $Message = '无法完成同步，请检查网络后重试。'
    }
    if ($Message -match '登录窗口已关闭') { $Message = '专用窗口已关闭或连接中断。请重新打开窗口，登录后保留用量页面。' }
    $script:TraeFailure = $Message
    $state = if ($script:TraeFailureAction -eq 'Login') { 'Login' } else { 'Failed' }
    Set-WbTraeStatus ('TRAE · ' + $Message) $state
    if ($script:TraeMode -eq 'Running') { Show-WbTraeGuide 'Failed' }
}

function script:Invoke-WbTraeTick {
    if ($script:Closed) { return }
    $job = $script:TraeJob
    if (-not $job) {
        try { Start-WbTraeRefresh -Automatic } catch { Set-WbTraeFailure $_.Exception.Message 'Check' }
        return
    }
    $step = $job.Progress.Step
    if (-not $job.Async.IsCompleted) {
        if ($step -eq 'Login' -and -not $job.Interactive) { return }
        if ($job.Shown -ne $step -and -not $job.Progress.Cancel) {
            $job.Shown = $step
            Set-WbTraeStatus (Get-WbTraeStepText $step) 'Running'
            if ($script:TraeMode -eq 'Running') { Show-WbTraeGuide 'Running' }
        }
        return
    }
    $failure = $null
    try {
        $output = @($job.Ps.EndInvoke($job.Async))
        if ($job.Ps.HadErrors -or -not $output.Count) { throw ('未能完成同步 ' + $job.Ps.Streams.Error[0]) }
        $result = $output[-1]
    } catch {
        $failure = $_.Exception.GetBaseException().Message
    } finally {
        $job.Ps.Dispose()
        $script:TraeJob = $null
        $script:TraeTimer.Interval = [timespan]::FromMinutes(30)
    }
    $show = $script:TraeMode -eq 'Running'
    if ($job.Progress.Cancel) {
        if ($job.Restart) {
            $script:TraeState = $job.Previous
            Start-WbTraeRefresh -Interactive
            return
        }
        Set-WbTraeStatus 'TRAE 已取消同步' $job.Previous
        if ($show) { Hide-WbTraeGuide }
        return
    }
    if ($failure) { Set-WbTraeFailure $failure $step; return }
    if ($result.NeedsLogin) {
        Set-WbTraeStatus '请在专用窗口登录 TRAE 企业版' 'Login'
        if ($show) { Show-WbTraeGuide 'Intro' }
        return
    }
    $script:TraeSuccessAt = [datetimeoffset]::Now
    $modeLabel = if ($result.SyncMode -eq 'api') { '直连' } else { '' }
    $verb = if ($result.Downloaded) { '已更新' } else { '已检查，无变化' }
    Set-WbTraeStatus ("TRAE {0}{1} · {2} 条 · {3:HH:mm}" -f $modeLabel,$verb,$result.CountRows,$script:TraeSuccessAt) 'Connected'
    if ($show) {
        if ($job.Automatic) { Hide-WbTraeGuide }
        else { $script:TraeResult = $result; Show-WbTraeGuide 'Done' }
    }
    if ($script:Usage.View -and $script:Usage.View.App -ne 'claude') { Start-WbUsageQuery }
}

function script:Initialize-WbTraeBackground([switch]$DeferStart) {
    $script:TraeTimer = New-Object System.Windows.Threading.DispatcherTimer
    $script:TraeTimer.Interval = [timespan]::FromMinutes(30)
    $script:TraeTimer.Add_Tick({ Invoke-WbTraeTick })
    if (-not $DeferStart) { Start-WbTraeBackground }
}

function script:Start-WbTraeBackground {
    # 用户在启动队列到期前手动同步时已经启动了同一个计时器。
    if ($script:Closed -or $script:IsAutomatedRun -or $script:TraeTimer.IsEnabled) { return }
    $script:TraeTimer.Start()
    Invoke-WbTraeTick
}

function script:Stop-WbTraeBackground {
    if ($script:TraeTimer) { $script:TraeTimer.Stop() }
    if ($script:TraeJob) {
        try { $script:TraeJob.Ps.Stop() } finally {
            $script:TraeJob.Ps.Dispose()
            $script:TraeJob = $null
        }
    }
}
