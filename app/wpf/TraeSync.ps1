# Run official exports independently so local queries and chart navigation stay responsive.
function script:Set-WbTraeStatus([string]$Message) {
    $script:TraeStatus = $Message
    if ($script:Usage.View -and $script:Usage.View.App -ne 'claude') {
        $script:Usage.View.Root.FindName('UsageStatus').Text = $Message
    }
}

function script:Start-WbTraeRefresh([switch]$Automatic) {
    if ($script:Closed -or $script:TraeJob) { return }
    $dir = Join-Path $script:StateDir 'usage'
    if ($Automatic) {
        if ($script:IsAutomatedRun -or -not [IO.Directory]::Exists((Join-Path $dir 'trae-browser-profile')) -or
            -not [IO.File]::Exists((Join-Path $dir 'trae-usage-latest.json'))) { return }
        $settings = Join-Path $dir 'settings.json'
        if ([IO.File]::Exists($settings)) {
            $saved = [IO.File]::ReadAllText($settings, [Text.Encoding]::UTF8) | ConvertFrom-Json
            if ($null -ne $saved.AutoTrae -and -not $saved.AutoTrae) { return }
        }
    }
    $worker = {
        param($app, $db, $auto)
        $ErrorActionPreference = 'Stop'
        . (Join-Path $app 'UsageStore.ps1')
        . (Join-Path $app 'UsageTraeBrowser.ps1')
        $result = Invoke-WbTraeBrowserSync -DbPath $db -Automatic:$auto
        [pscustomobject]@{CountRows=$result.RowCount; Downloaded=$result.Downloaded}
    }
    $ps = [powershell]::Create()
    try {
        [void]$ps.AddScript($worker.ToString()).AddArgument((Split-Path $script:WpfDir -Parent)).AddArgument((Join-Path $dir 'usage.db')).AddArgument([bool]$Automatic)
        $script:TraeJob = @{ Ps=$ps; Async=$ps.BeginInvoke() }
        $script:TraeTimer.Interval = [timespan]::FromSeconds(1)
        $script:TraeTimer.Start()
        Set-WbTraeStatus 'TRAE 正在同步近 30 天明细…'
    } catch {
        $ps.Dispose()
        $script:TraeJob = $null
        throw
    }
}

function script:Invoke-WbTraeTick {
    if ($script:Closed) { return }
    try {
        $job = $script:TraeJob
        if (-not $job) { Start-WbTraeRefresh -Automatic; return }
        if (-not $job.Async.IsCompleted) { return }
        try {
            $output = @($job.Ps.EndInvoke($job.Async))
            if ($job.Ps.HadErrors -or -not $output.Count) { throw ('未能完成同步 ' + $job.Ps.Streams.Error[0]) }
            $result = $output[-1]
            $verb = if ($result.Downloaded) { '已更新' } else { '已检查，无变化' }
            Set-WbTraeStatus ("TRAE {0} · {1} 条 · {2:HH:mm}" -f $verb,$result.CountRows,[datetime]::Now)
        } finally {
            $job.Ps.Dispose()
            $script:TraeJob = $null
            $script:TraeTimer.Interval = [timespan]::FromMinutes(30)
        }
        if ($script:Usage.View -and $script:Usage.View.App -ne 'claude') { Start-WbUsageQuery }
    } catch {
        Set-WbTraeStatus ('TRAE 同步失败 · ' + $_.Exception.GetBaseException().Message)
    }
}

function script:Initialize-WbTraeBackground {
    $script:TraeTimer = New-Object System.Windows.Threading.DispatcherTimer
    $script:TraeTimer.Interval = [timespan]::FromMinutes(30)
    $script:TraeTimer.Add_Tick({ Invoke-WbTraeTick })
    if (-not $script:IsAutomatedRun) {
        $script:TraeTimer.Start()
        Invoke-WbTraeTick
    }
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
