# AI 用量页面的工作台接入层。数据库和 Claude 文件扫描都只在专用后台 Runspace 中执行。
# 预建视图时不发布 Usage.View，避免 TRAE 后台回调提前触发查询。
function script:Ensure-WbUsagePresentationModule {
    if ($script:Usage.PresentationModule) { return }
    $presentationPath = Join-Path $script:WpfDir 'UsagePresentation.ps1'
    if (-not [IO.File]::Exists($presentationPath)) { throw '找不到 UsagePresentation.ps1。' }
    if (-not $script:Usage) {
        $script:Usage = @{
            View = $null; PresentationModule = $null; Jobs = @(); Active = $null; Generation = 0; Query = $null
            Data = $null; Quota = $null; StatusText = '尚未加载 AI 用量'; LastSuccess = $null; Settings = $null
            LastScanAttempt = $null; LastScanSuccess = $null; LastQuerySuccess = $null; LastRowsImported = 0
            LastSyncStatus = '尚未扫描'; ScanInterval = [TimeSpan]::FromMinutes(5); App = 'all'
        }
    }
    $script:Usage.PresentationModule = New-Module -Name 'WbUsagePresentation' -ArgumentList $presentationPath -ScriptBlock {
        param($Path)
        . $Path
    }
}

function script:Initialize-WbUsageView($Root) {
    Ensure-WbUsagePresentationModule
    # 直接保留宿主的函数作用域，不为没有捕获变量的回调创建动态模块。
    $onQuery = ${function:Start-WbUsageQuery}
    $onSync = ${function:Start-WbUsageManualSync}
    $onSettings = ${function:Show-WbUsageSettings}
    $onOpenOfficial = ${function:Open-WbUsageOfficial}
    $onCalibrate = ${function:Show-WbUsageCalibration}
    $script:Usage.PreparedView = & $script:Usage.PresentationModule {
        param($Root, $OnQuery, $OnSync, $OnSettings, $OnOpenOfficial, $OnCalibrate)
        Initialize-WbUsagePresentation -Root $Root -OnQuery $OnQuery -OnSync $OnSync -OnSettings $OnSettings -OnOpenOfficial $OnOpenOfficial -OnCalibrate $OnCalibrate -DeferClock
    } $Root $onQuery $onSync $onSettings $onOpenOfficial $onCalibrate
    if ($null -eq $script:Usage.PreparedView) { throw 'Initialize-WbUsagePresentation 没有返回页面状态对象。' }
}

function script:Initialize-WbUsageSupport($Root) {
    if ($script:Usage.PreparedView.Root -ne $Root) { Initialize-WbUsageView $Root }
    $usageDir = Join-Path $script:StateDir 'usage'
    [void][IO.Directory]::CreateDirectory($usageDir)
    $script:Usage.DbPath = Join-Path $usageDir 'usage.db'
    $script:Usage.SettingsPath = Join-Path $usageDir 'settings.json'
    $script:Usage.AppDir = [IO.Path]::GetFullPath((Join-Path $script:WpfDir '..'))
    $script:Usage.Settings = @{ Root = ''; RefreshOnVisible = $true; AutoTrae = $true }
    # Automated screenshots and UI tests must stay off the user's Claude history.
    if ($script:IsAutomatedRun -and -not $env:CLAUDE_CONFIG_DIR) {
        $script:Usage.Settings.Root = Join-Path $usageDir 'fixture-projects'
        [void][IO.Directory]::CreateDirectory($script:Usage.Settings.Root)
    }
    if ([IO.File]::Exists($script:Usage.SettingsPath)) {
        try {
            $saved = [IO.File]::ReadAllText($script:Usage.SettingsPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
            if (-not $script:IsAutomatedRun -or $saved.Root) { $script:Usage.Settings.Root = [string]$saved.Root }
            $script:Usage.Settings.RefreshOnVisible = [bool]$saved.RefreshOnVisible
            if ($null -ne $saved.AutoTrae) { $script:Usage.Settings.AutoTrae = [bool]$saved.AutoTrae }
        } catch { Write-AppLog ('AI 用量设置读取失败：' + $_.Exception.Message) }
    }
    $script:Usage.View = $script:Usage.PreparedView
    $script:Usage.PreparedView = $null
    $script:Usage.View.ClockTimer.Start()
    Connect-WbTraeGuide
    $script:Usage.Timer = New-Object System.Windows.Threading.DispatcherTimer
    $script:Usage.Timer.Interval = [TimeSpan]::FromMilliseconds(120)
    $script:Usage.Timer.Add_Tick({ Invoke-WbUsagePump })
    $script:Usage.Timer.Stop()
}

function script:Get-WbUsagePresentationQuery($View = $null) {
    if ($null -eq $View) { $View = $script:Usage.View }
    if ($null -eq $View) { throw 'AI 用量页面尚未初始化。' }
    $command = $script:Usage.PresentationModule.ExportedCommands['Get-WbUsagePresentationQuery']
    return (& $command -View $View)
}

function script:Set-WbUsagePresentationData($Data, $Quota, [string]$StatusText = '', [switch]$Busy, [AllowNull()][object]$SyncAt = $null) {
    $command = $script:Usage.PresentationModule.ExportedCommands['Set-WbUsagePresentationData']
    $arguments = @{ View = $script:Usage.View; Data = $Data; Quota = $Quota; StatusText = $StatusText }
    if ($Busy) { $arguments.Busy = $true }
    if ($PSBoundParameters.ContainsKey('SyncAt')) { $arguments.SyncAt = $SyncAt }
    & $command @arguments
}

function script:Get-WbUsageSyncMoment {
    if ($script:Usage.App -eq 'trae') {
        if ($script:TraeSuccessAt) { return $script:TraeSuccessAt }
        return $script:Usage.Data.ExportedUtc
    }
    return $script:Usage.LastScanSuccess
}

function script:Get-WbUsageValue($Object, [string]$Name) {
    if ($null -eq $Object) { return $null }
    if ($Object -is [System.Collections.IDictionary]) { return $Object[$Name] }
    $property = $Object.PSObject.Properties[$Name]
    if ($property) { return $property.Value }
    return $null
}

function script:TryParse-WbUsageManualDecimal([string]$Text, [ref]$Value) {
    return [decimal]::TryParse($Text, [Globalization.NumberStyles]::Number, [Globalization.CultureInfo]::InvariantCulture, $Value)
}

function script:Set-WbUsageDialogTheme($Window) {
    if ($null -eq $Window) { return }
    $app = [System.Windows.Application]::Current
    $hasActiveTheme = ($null -ne $app -and $null -ne $app.Resources['Wb.ActiveThemeDict'])
    if (-not $hasActiveTheme -and (Get-Command Apply-WbAppTheme -ErrorAction SilentlyContinue)) {
        $t = [string]$script:Theme
        if ($t -notin @('Light', 'Dark')) { $t = 'Light' }
        Apply-WbAppTheme -Theme $t
    }
    $Window.SetResourceReference([System.Windows.Window]::BackgroundProperty, 'Brush.Canvas')
    $Window.SetResourceReference([System.Windows.Window]::ForegroundProperty, 'Brush.Text')
}

function script:Start-WbUsageQuery($InputObject = $null) {
    if (-not $script:Usage.View) { return }
    if ($null -eq $InputObject) { $InputObject = Get-WbUsagePresentationQuery -View $script:Usage.View }
    $previousApp = [string]$script:Usage.App
    $script:Usage.App = [string]$InputObject.App
    $script:Usage.Query = $InputObject
    $script:Usage.Generation++
    $payload = @{
        Range = [string]$InputObject.Range; Model = [string]$InputObject.Model
        SelectionStart = $InputObject.SelectionStart; SelectionEnd = $InputObject.SelectionEnd
        App = [string]$InputObject.App; Search = [string]$InputObject.Search; Page = [int]$InputObject.Page
        PageSize = [int]$InputObject.PageSize; Root = [string]$script:Usage.Settings.Root
    }
    if ($payload.App -eq 'trae') { $script:Usage.Jobs = @($script:Usage.Jobs | Where-Object { -not ($_.Kind -eq 'Sync' -and $_.Payload.Automatic) }) }
    Add-WbUsageJob -Kind 'Query' -Payload $payload -Generation $script:Usage.Generation
    if ($previousApp -eq 'trae' -and $payload.App -ne 'trae' -and -not $script:Usage.LastScanAttempt) {
        Start-WbUsageSync $InputObject -SameGeneration -Automatic
    }
}

function script:Start-WbUsageSync($InputObject = $null, [switch]$Force, [switch]$SameGeneration, [switch]$Automatic) {
    if (-not $script:Usage.View) { return }
    if ($null -eq $InputObject) { $InputObject = Get-WbUsagePresentationQuery -View $script:Usage.View }
    if (-not $Force -and $script:Usage.LastScanAttempt -and ([datetimeoffset]::Now - $script:Usage.LastScanAttempt) -lt $script:Usage.ScanInterval) { return }
    if ($script:Usage.Active -and $script:Usage.Active.Job.Kind -eq 'Sync') { return }
    if (@($script:Usage.Jobs | Where-Object { $_.Kind -eq 'Sync' }).Count -gt 0) { return }
    $script:Usage.Query = $InputObject
    if (-not $SameGeneration) { $script:Usage.Generation++ }
    $payload = @{
        Range = [string]$InputObject.Range; Model = [string]$InputObject.Model
        SelectionStart = $InputObject.SelectionStart; SelectionEnd = $InputObject.SelectionEnd
        App = [string]$InputObject.App; Search = [string]$InputObject.Search; Page = [int]$InputObject.Page
        PageSize = [int]$InputObject.PageSize; Root = [string]$script:Usage.Settings.Root; Automatic = [bool]$Automatic
    }
    Add-WbUsageJob -Kind 'Sync' -Payload $payload -Generation $script:Usage.Generation
}

function script:Start-WbUsageManualSync {
    if ($script:TraeMode) { return }
    $query = Get-WbUsagePresentationQuery -View $script:Usage.View
    if ($query.App -ne 'trae') { Start-WbUsageSync $query -Force }
    if ($query.App -ne 'claude') { Start-WbTraeRefresh }
}

function script:Add-WbUsageJob([string]$Kind, $Payload, [int]$Generation) {
    if ($script:Closed) { return }
    if ($Kind -eq 'Query') { $script:Usage.Jobs = @($script:Usage.Jobs | Where-Object { $_.Kind -ne 'Query' }) }
    $script:Usage.Jobs += [pscustomobject]@{ Kind = $Kind; Payload = $Payload; Generation = $Generation }
    if ((Test-WbUiVisible) -and $script:CurrentPage -eq 'Usage') {
        $message = '正在读取本地用量数据…'
        if ($script:Usage.Data) {
            Set-WbUsagePresentationData -Data $script:Usage.Data -Quota $script:Usage.Quota -StatusText $message -Busy
        } else { $script:Usage.View.Root.FindName('UsageStatus').Text = $message }
    }
    if ($script:Usage.Timer) { $script:Usage.Timer.Start() }
}

function script:Start-WbUsageJobProcess($Job) {
    if ($Job.Kind -eq 'Sync') { $script:Usage.LastScanAttempt = [datetimeoffset]::Now }
    $worker = {
        param($kind, $appDir, $dbPath, $payload)
        $ErrorActionPreference = 'Stop'
        . (Join-Path $appDir 'UsageClaude.ps1')
        . (Join-Path $appDir 'UsageStore.ps1')
        $warnings = @()
        $files = 0
        $scan = $null
        if ($kind -eq 'Sync') {
            $root = [string]$payload.Root
            if (-not $root) { $root = Get-WbUsageClaudeDefaultRoot }
            $cursors = Get-WbUsageCursors -DbPath $dbPath
            $scan = Invoke-WbUsageClaudeScan -Root $root -Cursors $cursors
            $warnings += @($scan.Warnings)
            $files = [int]$scan.Files
            if (-not $scan.Available) { return [pscustomobject]@{ Success = $false; Error = (@($scan.Warnings) -join '；'); Warnings = @($scan.Warnings); Files = $files; Available = $false } }
            if ($scan.Available) {
                Save-WbUsageClaudeScan -DbPath $dbPath -Rows $scan.Rows -Cursors $scan.Cursors
            }
            $availability = [bool]$scan.Available
        } elseif ($kind -eq 'Snapshot') {
            Save-WbUsageTraeSnapshot -DbPath $dbPath -Snapshot $payload.Snapshot
            $availability = $true
        } else { $availability = $true }
        if ($payload.App -eq 'trae') {
            . (Join-Path $appDir 'UsageTraeStore.ps1')
            $view = Get-WbTraeView $dbPath $payload
        } else {
            $view = Get-WbUsageView -DbPath $dbPath -Range $payload.Range -Model $payload.Model -Search $payload.Search `
                -Page $payload.Page -PageSize $payload.PageSize -SelectionStart $payload.SelectionStart -SelectionEnd $payload.SelectionEnd
        }
        $quota = Get-WbUsageTraeSnapshot -DbPath $dbPath
        $rowsImported = if ($null -ne $scan) { [int]@($scan.Rows).Count } else { 0 }
        [pscustomobject]@{ Success = $true; View = $view; Quota = $quota; Warnings = @($warnings); Files = $files; RowsImported = $rowsImported; Available = $availability }
    }
    $rs = $null; $ps = $null
    try {
        $rs = [System.Management.Automation.Runspaces.RunspaceFactory]::CreateRunspace()
        $rs.Open()
        $ps = [System.Management.Automation.PowerShell]::Create()
        $ps.Runspace = $rs
        [void]$ps.AddScript($worker.ToString()).AddArgument([string]$Job.Kind).AddArgument([string]$script:Usage.AppDir).AddArgument([string]$script:Usage.DbPath).AddArgument($Job.Payload)
        $async = $ps.BeginInvoke()
        $script:Usage.Active = [pscustomobject]@{ Job = $Job; Ps = $ps; Runspace = $rs; Async = $async }
    } catch {
        if ($ps) { try { $ps.Dispose() } catch { } }
        if ($rs) { try { $rs.Close(); $rs.Dispose() } catch { } }
        throw
    }
}

function script:Invoke-WbUsagePump {
    if ($script:Closed) { return }
    if ($script:Usage.Active) {
        if (-not $script:Usage.Active.Async.IsCompleted) { return }
        $active = $script:Usage.Active
        $script:Usage.Active = $null
        if ($active.Job.Kind -eq 'Sync') { $script:Usage.LastScanAttempt = [datetimeoffset]::Now }
        $result = $null
        $errorText = ''
        try {
            $output = @($active.Ps.EndInvoke($active.Async))
            if ($active.Ps.Streams.Error.Count -gt 0) { $errorText = [string]$active.Ps.Streams.Error[0] }
            if ($output.Count -gt 0) { $result = $output[$output.Count - 1] }
        } catch { $errorText = $_.Exception.Message }
        try { $active.Ps.Dispose() } catch { }
        try { $active.Runspace.Close(); $active.Runspace.Dispose() } catch { }
        if ($active.Job.Kind -eq 'Sync') {
            if ($result -and $result.Success) {
                $script:Usage.LastScanSuccess = [datetimeoffset]::Now
                $script:Usage.LastRowsImported = [int]$result.RowsImported
                $script:Usage.LastSyncStatus = "扫描完成；读取 $($result.Files) 个来源文件，新增/更新 $($result.RowsImported) 条"
                if (@($result.Warnings).Count -gt 0) { $script:Usage.LastSyncStatus += '；' + (@($result.Warnings) -join '；') }
            } else {
                if ($result.Error) { $errorText = [string]$result.Error }
                if (-not $errorText) { $errorText = '后台扫描没有返回结果。' }
                $script:Usage.LastSyncStatus = '扫描失败：' + $errorText
            }
        }
        if ($active.Job.Generation -eq $script:Usage.Generation) {
            if ($result -and $result.Success) {
                $script:Usage.Data = $result.View
                $script:Usage.Quota = $result.Quota
                if ($active.Job.Kind -eq 'Query') { $script:Usage.LastQuerySuccess = [datetimeoffset]::Now }
                $script:Usage.LastSuccess = [datetimeoffset]::Now
                $script:Usage.StatusText = Get-WbUsageStatusText
            } else {
                if ($result.Error) { $errorText = [string]$result.Error }
                if (-not $errorText) { $errorText = '后台任务未返回结果。' }
                if ($active.Job.Kind -ne 'Sync') { $script:Usage.StatusText = '读取失败：' + $errorText + $(if ($script:Usage.LastSuccess) { '；已保留上次成功结果' } else { '' }) }
                if ($active.Job.Kind -eq 'Sync') { $script:Usage.StatusText = Get-WbUsageStatusText }
                Write-AppLog ('AI 用量后台操作失败：' + $errorText)
            }
            if ((Test-WbUiVisible) -and $script:CurrentPage -eq 'Usage') {
                if ($script:Usage.Data) { Set-WbUsagePresentationData -Data $script:Usage.Data -Quota $script:Usage.Quota -StatusText $script:Usage.StatusText -SyncAt (Get-WbUsageSyncMoment) }
                else { $script:Usage.View.Root.FindName('UsageStatus').Text = $script:Usage.StatusText }
            }
        } elseif ($active.Job.Kind -eq 'Sync' -and (Test-WbUiVisible) -and $script:CurrentPage -eq 'Usage') {
            $script:Usage.View.Root.FindName('UsageStatus').Text = Get-WbUsageStatusText
        }
    }
    if (-not $script:Usage.Active -and $script:Usage.Jobs.Count -gt 0) {
        $next = $script:Usage.Jobs[0]
        if ($script:Usage.Jobs.Count -gt 1) { $script:Usage.Jobs = @($script:Usage.Jobs | Select-Object -Skip 1) } else { $script:Usage.Jobs = @() }
        try { Start-WbUsageJobProcess $next } catch {
            $failure = '后台任务启动失败：' + $_.Exception.Message
            if ($next.Kind -eq 'Sync') {
                $script:Usage.LastScanAttempt = [datetimeoffset]::Now
                $script:Usage.LastSyncStatus = '扫描失败：' + $failure
                $script:Usage.StatusText = Get-WbUsageStatusText
            } else { $script:Usage.StatusText = $failure }
            Write-AppLog ('AI 用量后台任务启动失败：' + $_.Exception.Message)
            if ((Test-WbUiVisible) -and $script:CurrentPage -eq 'Usage') { $script:Usage.View.Root.FindName('UsageStatus').Text = $script:Usage.StatusText }
        }
    }
    if (-not $script:Usage.Active -and $script:Usage.Jobs.Count -eq 0 -and $script:Usage.Timer) { $script:Usage.Timer.Stop() }
}

function script:Set-WbUsagePageVisible([bool]$Visible) {
    if (-not $script:Usage.View) { return }
    if (-not $Visible -or -not (Test-WbUiVisible)) { return }
    if ($script:Usage.Data) {
        Set-WbUsagePresentationData -Data $script:Usage.Data -Quota $script:Usage.Quota -StatusText $script:Usage.StatusText -SyncAt (Get-WbUsageSyncMoment)
    } else {
        $script:Usage.View.Root.FindName('UsageStatus').Text = $script:Usage.StatusText
    }
    $query = Get-WbUsagePresentationQuery -View $script:Usage.View
    Start-WbUsageQuery $query
    if ($query.App -ne 'trae' -and (-not $script:Usage.LastScanSuccess -or $script:Usage.Settings.RefreshOnVisible)) { Start-WbUsageSync $query -SameGeneration -Automatic }
}

function script:Get-WbUsageStatusText {
    if ($script:Usage.App -ne 'claude' -and $script:TraeStatus) { return $script:TraeStatus }
    if ($script:Usage.App -eq 'trae') {
        if ($script:Usage.Data.ExportedUtc) { return '明细更新于 ' + ([datetimeoffset]::Parse($script:Usage.Data.ExportedUtc)).ToLocalTime().ToString('MM-dd HH:mm') }
        return '连接 TRAE 企业版后可获取近 30 天明细'
    }
    if ($script:Usage.LastScanSuccess) {
        return "$( $script:Usage.LastSyncStatus ) · 上次扫描 $($script:Usage.LastScanSuccess.ToLocalTime().ToString('HH:mm:ss'))"
    }
    if ($script:Usage.LastScanAttempt -and $script:Usage.LastSyncStatus -like '扫描失败：*') { return $script:Usage.LastSyncStatus }
    if ($script:Usage.LastQuerySuccess) { return '已读取缓存；等待首次 Claude 扫描' }
    return '等待读取本地缓存'
}

function script:Request-WbUsageVisibleRefresh {
    if (-not $script:Usage.View -or $script:CurrentPage -ne 'Usage' -or -not (Test-WbUiVisible)) { return }
    $query = Get-WbUsagePresentationQuery -View $script:Usage.View
    if ($query.App -ne 'trae' -and $script:Usage.Settings.RefreshOnVisible) { Start-WbUsageSync $query -Automatic }
}

function script:Save-WbUsageSettings($Settings) {
    $path = [string]$script:Usage.SettingsPath
    $values = @{ Root = [string]$Settings.Root; RefreshOnVisible = [bool]$Settings.RefreshOnVisible; AutoTrae = [bool]$Settings.AutoTrae }
    $json = ConvertTo-Json -InputObject $values -Depth 3
    $tmp = $path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    [IO.File]::WriteAllText($tmp, $json, (New-Object Text.UTF8Encoding($false)))
    try {
        if ([IO.File]::Exists($path)) { [IO.File]::Replace($tmp, $path, [NullString]::Value) }
        else { [IO.File]::Move($tmp, $path) }
    } finally { if ([IO.File]::Exists($tmp)) { [IO.File]::Delete($tmp) } }
    $script:Usage.Settings = $values
}

function script:Commit-WbUsageSettingsSheet {
    $root = $script:Usage.View.Root
    $nextSettings = @{
        Root = $root.FindName('RootPath').Text.Trim()
        RefreshOnVisible = [bool]$root.FindName('RefreshOnVisible').IsChecked
        AutoTrae = [bool]$root.FindName('AutoTrae').IsChecked
    }
    $prior = $script:Usage.Settings
    $rootChanged = ([string]$nextSettings.Root -cne [string]$prior.Root)
    $changed = $rootChanged -or ($nextSettings.RefreshOnVisible -ne [bool]$prior.RefreshOnVisible) -or ($nextSettings.AutoTrae -ne [bool]$prior.AutoTrae)
    if ($changed) { Save-WbUsageSettings $nextSettings }
    return @{ Changed = $changed; RootChanged = $rootChanged }
}

function script:Commit-WbUsageSettingsSheetChanges {
    $change = Commit-WbUsageSettingsSheet
    if ($change.RootChanged) { Start-WbUsageSync (Get-WbUsagePresentationQuery -View $script:Usage.View) -Force }
    return $change
}

function script:Close-WbUsageSettingsSheet {
    $null = Commit-WbUsageSettingsSheetChanges
    $script:Usage.View.Root.FindName('UsageSettingsOverlay').Visibility = [System.Windows.Visibility]::Collapsed
}

function script:Update-WbTraeSettingsCredentialsUi {
    if (-not $script:Usage.View) { return }
    $root = $script:Usage.View.Root
    $status = $root.FindName('TraeSettingsCredStatus')
    $emailBox = $root.FindName('TraeSettingsEmail')
    $pwdBox = $root.FindName('TraeSettingsPassword')
    $clearBtn = $root.FindName('TraeSettingsClearCred')
    $saveBtn = $root.FindName('TraeSettingsSaveSync')
    $err = $root.FindName('TraeSettingsCredError')
    if (-not $status) { return }
    $err.Visibility = [System.Windows.Visibility]::Collapsed
    $err.Text = ''
    $pwdBox.Clear()
    $summary = if ((Get-Command Import-WbTraeApiModule -ErrorAction SilentlyContinue) -and (Import-WbTraeApiModule)) {
        Get-WbTraeCredentialSummary $script:Usage.DbPath
    } else { $null }
    if ($summary) {
        $emailBox.Text = $summary.Email
        $status.Text = "已保存本机加密凭据（$($summary.Email)）· 同步时直接调用接口，不打开浏览器。"
        $clearBtn.IsEnabled = $true
        $saveBtn.Content = '保存并同步'
    } else {
        $status.Text = '未配置账号密码；配置后同步直接调接口，无需打开浏览器。'
        $clearBtn.IsEnabled = $false
        $saveBtn.Content = '保存并同步'
    }
}

function script:Connect-WbUsageSettingsSheet {
    if ($script:Usage.SettingsControlsBound) { return }
    $script:Usage.SettingsControlsBound = $true
    $root = $script:Usage.View.Root
    $root.FindName('UsageSettingsClose').Add_Click({ Close-WbUsageSettingsSheet })
    $root.FindName('UsageSettingsScrim').Add_MouseLeftButtonDown({ Close-WbUsageSettingsSheet })
    $root.FindName('RefreshOnVisible').Add_Click({ $null = Commit-WbUsageSettingsSheetChanges })
    $root.FindName('AutoTrae').Add_Click({ $null = Commit-WbUsageSettingsSheetChanges })
    $root.FindName('RootPath').Add_LostFocus({ $null = Commit-WbUsageSettingsSheetChanges })
    $root.FindName('RootPath').Add_KeyDown({
        param($sender, $e)
        if ($e.Key -eq [System.Windows.Input.Key]::Enter) { $null = Commit-WbUsageSettingsSheetChanges; $e.Handled = $true }
    })
    $root.Add_PreviewKeyDown({
        param($sender, $e)
        $overlay = $script:Usage.View.Root.FindName('UsageSettingsOverlay')
        if ($e.Key -eq [System.Windows.Input.Key]::Escape -and $overlay.Visibility -eq [System.Windows.Visibility]::Visible) { $null = Commit-WbUsageSettingsSheetChanges }
    })
    $root.FindName('UsageSettingsSync').Add_Click({
        Start-WbUsageManualSync
        if ($script:Usage.View.App -eq 'claude') {
            $script:Usage.View.Root.FindName('UsageSettingsSyncStatus').Text = '正在扫描 Claude 本地日志。'
        }
    })
    $root.FindName('UsageSettingsOfficial').Add_Click({ Open-WbUsageOfficial })
    $root.FindName('UsageSettingsCalibrate').Add_Click({
        $script:Usage.View.Root.FindName('UsageSettingsOverlay').Visibility = [System.Windows.Visibility]::Collapsed
        Show-WbUsageCalibration
    })
    $saveSettingsCredAndSync = {
        $r = $script:Usage.View.Root
        $email = $r.FindName('TraeSettingsEmail').Text.Trim()
        $pwdBox = $r.FindName('TraeSettingsPassword')
        $password = $pwdBox.Password
        $err = $r.FindName('TraeSettingsCredError')
        $err.Visibility = [System.Windows.Visibility]::Collapsed; $err.Text = ''
        try {
            if (-not (Import-WbTraeApiModule)) { throw '找不到 TRAE 直连模块 UsageTraeApi.ps1。' }
            $saved = Get-WbTraeCredentialSummary $script:Usage.DbPath
            if ($password) {
                Save-WbTraeCredentials -DbPath $script:Usage.DbPath -Email $email -Password $password
                $pwdBox.Clear()
            } elseif ($saved -and (-not $email -or $email -ceq $saved.Email)) {
                # Reuse existing encrypted credentials.
            } else {
                throw '请输入 TRAE 登录邮箱和密码。'
            }
            Update-WbTraeSettingsCredentialsUi
            Close-WbUsageSettingsSheet
            Start-WbTraeRefresh -UseApi
        } catch {
            $err.Text = $_.Exception.Message
            $err.Visibility = [System.Windows.Visibility]::Visible
        }
    }
    $root.FindName('TraeSettingsSaveSync').Add_Click($saveSettingsCredAndSync)
    $root.FindName('TraeSettingsPassword').Add_KeyDown({
        param($sender, $e)
        if ($e.Key -eq [System.Windows.Input.Key]::Enter) { & $saveSettingsCredAndSync; $e.Handled = $true }
    }.GetNewClosure())
    $root.FindName('TraeSettingsClearCred').Add_Click({
        try {
            if (Import-WbTraeApiModule) { Remove-WbTraeCredentials $script:Usage.DbPath }
            $script:Usage.View.Root.FindName('TraeSettingsEmail').Text = ''
            Update-WbTraeSettingsCredentialsUi
        } catch {
            $err = $script:Usage.View.Root.FindName('TraeSettingsCredError')
            $err.Text = $_.Exception.Message
            $err.Visibility = [System.Windows.Visibility]::Visible
        }
    })
}

function script:Show-WbUsageSettings {
    if (-not $script:Usage.View) { return }
    $root = $script:Usage.View.Root
    $root.FindName('UsageDetailOverlay').Visibility = [System.Windows.Visibility]::Collapsed
    $root.FindName('RootPath').Text = [string]$script:Usage.Settings.Root
    $root.FindName('RefreshOnVisible').IsChecked = [bool]$script:Usage.Settings.RefreshOnVisible
    $root.FindName('AutoTrae').IsChecked = [bool]$script:Usage.Settings.AutoTrae
    $quotaSummary = $root.FindName('UsageQuotaSummary').Text
    $quotaSource = $root.FindName('UsageQuotaSource').Text
    $root.FindName('UsageSettingsQuota').Text = if ($quotaSummary -eq '同步或手工录入后显示') { $quotaSummary } else { $quotaSummary + ' · ' + $quotaSource }
    $syncStatus = if ($script:Usage.LastSyncStatus) { [string]$script:Usage.LastSyncStatus } else { '点击立即同步 Claude 本地日志和 TRAE 用量。' }
    if ($script:Usage.App -eq 'trae') { $syncStatus = Get-WbUsageStatusText }
    if ($script:TraeStatus -and $script:Usage.App -ne 'claude') { $syncStatus = [string]$script:TraeStatus }
    $root.FindName('UsageSettingsSyncStatus').Text = $syncStatus
    Update-WbTraeSettingsCredentialsUi
    Connect-WbUsageSettingsSheet
    $root.FindName('UsageSettingsOverlay').Visibility = [System.Windows.Visibility]::Visible
}

function script:Show-WbUsageCalibration {
    $xaml = @'
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" Title="TRAE 用量校准" Width="500" Height="390" WindowStartupLocation="CenterOwner" ResizeMode="NoResize" ShowInTaskbar="False" Background="{DynamicResource Brush.Canvas}" Foreground="{DynamicResource Brush.Text}" FontFamily="Microsoft YaHei UI">
 <Grid Margin="20"><Grid.RowDefinitions><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/><RowDefinition Height="*"/><RowDefinition Height="Auto"/></Grid.RowDefinitions>
  <TextBlock Text="请按控制台原样录入；不会猜测单位、换算金额或合并不同口径。" TextWrapping="Wrap" Margin="0,0,0,12"/>
  <Grid Grid.Row="1" Margin="0,0,0,10"><Grid.ColumnDefinitions><ColumnDefinition Width="120"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions><TextBlock Text="单位（必填）" VerticalAlignment="Center"/><TextBox x:Name="Unit" Grid.Column="1" Height="28" Padding="6,3"/></Grid>
  <Grid Grid.Row="2" Margin="0,0,0,10"><Grid.ColumnDefinitions><ColumnDefinition Width="120"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions><TextBlock Text="总量" VerticalAlignment="Center"/><TextBox x:Name="Total" Grid.Column="1" Height="28" Padding="6,3"/></Grid>
  <Grid Grid.Row="3" Margin="0,0,0,10"><Grid.ColumnDefinitions><ColumnDefinition Width="120"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions><TextBlock Text="已用" VerticalAlignment="Center"/><TextBox x:Name="Used" Grid.Column="1" Height="28" Padding="6,3"/></Grid>
  <Grid Grid.Row="4" Margin="0,0,0,10"><Grid.ColumnDefinitions><ColumnDefinition Width="120"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions><TextBlock Text="周期开始（可空）" VerticalAlignment="Center"/><TextBox x:Name="PeriodStart" Grid.Column="1" Height="28" Padding="6,3"/></Grid>
  <Grid Grid.Row="5" Margin="0,0,0,12"><Grid.RowDefinitions><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/></Grid.RowDefinitions><Grid.ColumnDefinitions><ColumnDefinition Width="120"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions><TextBlock Text="周期结束（可空）" VerticalAlignment="Center"/><TextBox x:Name="PeriodEnd" Grid.Column="1" Height="28" Padding="6,3"/><TextBlock Grid.Row="1" Text="重置说明" VerticalAlignment="Center" Margin="0,8,0,0"/><TextBox x:Name="ResetText" Grid.Row="1" Grid.Column="1" Height="28" Padding="6,3" Margin="0,8,0,0"/></Grid>
  <StackPanel Grid.Row="6" Orientation="Horizontal" HorizontalAlignment="Right"><Button x:Name="Cancel" Content="取消" Width="78" Height="30" Margin="0,0,8,0"/><Button x:Name="Save" Content="保存快照" Width="100" Height="30" IsDefault="True"/></StackPanel>
 </Grid>
</Window>
'@
    $win = [System.Windows.Markup.XamlReader]::Parse($xaml)
    $win.Owner = $script:Window
    Set-WbUsageDialogTheme $win
    foreach ($name in @('Unit','Total','Used','PeriodStart','PeriodEnd','ResetText')) { $win.FindName($name).Style = $win.TryFindResource('TextBox.Base') }
    $win.FindName('Cancel').Style = $win.TryFindResource('Button.Base')
    $win.FindName('Save').Style = $win.TryFindResource('Button.Primary')
    if ($script:Usage.Quota) {
        foreach ($name in @('Unit','Total','Used','PeriodStart','PeriodEnd','ResetText')) {
            $value = Get-WbUsageValue $script:Usage.Quota $name
            if ($null -ne $value) { $win.FindName($name).Text = [string]$value }
        }
    }
    $win.FindName('Cancel').Add_Click({ $win.DialogResult = $false }.GetNewClosure())
    $win.FindName('Save').Add_Click({
        $unit = $win.FindName('Unit').Text.Trim()
        [decimal]$total = 0; [decimal]$used = 0
        $validTotal = TryParse-WbUsageManualDecimal $win.FindName('Total').Text ([ref]$total)
        $validUsed = TryParse-WbUsageManualDecimal $win.FindName('Used').Text ([ref]$used)
        if (-not $unit -or -not $validTotal -or -not $validUsed -or $total -lt 0 -or $used -lt 0 -or $used -gt $total) {
            [void][System.Windows.MessageBox]::Show($win, '请填写有效单位，且总量、已用均为非负数，已用不得超过总量。', 'TRAE 用量校准', 'OK', 'Warning'); return
        }
        $periodStart = $win.FindName('PeriodStart').Text.Trim(); $periodEnd = $win.FindName('PeriodEnd').Text.Trim()
        foreach ($dateText in @($periodStart, $periodEnd)) {
            if ($dateText) { $parsedDate = [datetimeoffset]::MinValue; if (-not [datetimeoffset]::TryParse($dateText, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$parsedDate)) { [void][System.Windows.MessageBox]::Show($win, '周期日期请使用可识别的日期或 ISO 时间格式。', 'TRAE 用量校准', 'OK', 'Warning'); return } }
        }
        $win.Tag = @{ Unit = $unit; Total = $total; Used = $used; PeriodStart = $periodStart; PeriodEnd = $periodEnd; ResetText = $win.FindName('ResetText').Text.Trim(); CapturedUtc = [datetimeoffset]::UtcNow.ToString('o'); Source = 'manual' }
        $win.DialogResult = $true
    }.GetNewClosure())
    if ($win.ShowDialog()) {
        $script:Usage.Generation++
        $query = Get-WbUsagePresentationQuery -View $script:Usage.View
        $payload = @{ Snapshot = $win.Tag; Range = $query.Range; SelectionStart = $query.SelectionStart; SelectionEnd = $query.SelectionEnd; App = $query.App; Model = $query.Model; Search = $query.Search; Page = $query.Page; PageSize = $query.PageSize }
        Add-WbUsageJob -Kind 'Snapshot' -Payload $payload -Generation $script:Usage.Generation
    }
}

function script:Open-WbUsageOfficial {
    Start-Process 'https://console.enterprise.trae.cn/personal/usage?usageTab=usage'
}

function script:Stop-WbUsageSupport {
    if (-not $script:Usage) { return }
    if ($script:Usage.View -and $script:Usage.View.ClockTimer) {
        try { $script:Usage.View.ClockTimer.Stop() } catch { }
        $script:Usage.View.ClockTimer = $null
    }
    if ($script:Usage.Timer) { $script:Usage.Timer.Stop(); $script:Usage.Timer = $null }
    if ($script:Usage.Active) {
        try { $script:Usage.Active.Ps.Stop() } catch { }
        try { $script:Usage.Active.Ps.Dispose() } catch { }
        try { $script:Usage.Active.Runspace.Close(); $script:Usage.Active.Runspace.Dispose() } catch { }
        $script:Usage.Active = $null
    }
    $script:Usage.Jobs = @()
}
