function Get-WbTraeBrowserPath {
    # ASSOCSTR_EXECUTABLE resolves the current user's effective HTTPS association.
    if (-not ('WbUsage.DefaultBrowser' -as [type])) {
        Add-Type -Namespace WbUsage -Name DefaultBrowser -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
public static extern int AssocQueryStringW(uint flags, uint query, string association, string verb,
    System.Text.StringBuilder output, ref uint length);
'@
    }
    [uint32]$length = 0
    [void][WbUsage.DefaultBrowser]::AssocQueryStringW(0x1000, 2, 'https', 'open', $null, [ref]$length)
    if ($length -eq 0) { throw '无法读取 Windows 的默认 HTTPS 浏览器，请检查系统默认应用设置。' }
    $buffer = New-Object Text.StringBuilder ([int]$length)
    $status = [WbUsage.DefaultBrowser]::AssocQueryStringW(0x1000, 2, 'https', 'open', $buffer, [ref]$length)
    $path = $buffer.ToString()
    if ($status -ne 0 -or -not [IO.File]::Exists($path)) { throw '找不到 Windows 默认浏览器的程序文件。' }
    if ([IO.Path]::GetFileName($path) -notin @('chrome.exe', 'msedge.exe')) {
        throw '当前默认浏览器暂不支持自动同步。可点击「查看官方用量」并手工录入，或将 Chrome 或 Edge 设为默认浏览器。'
    }
    return $path
}

function Invoke-WbTraeDevTools($WebSocketUrl, $Method, $Parameters, $Connection = $null) {
    $uri = [uri]$WebSocketUrl
    if ($uri.Scheme -ne 'ws' -or $uri.Host -ne '127.0.0.1') { throw '浏览器连接地址无效。' }
    $socket = if ($Connection) { $Connection } else { New-Object Net.WebSockets.ClientWebSocket }
    $cancel = New-Object Threading.CancellationTokenSource
    $cancel.CancelAfter(20000)
    try {
        [void]$socket.ConnectAsync($uri, $cancel.Token).GetAwaiter().GetResult()
        $request = ConvertTo-Json -InputObject @{ id = 1; method = $Method; params = $Parameters } -Compress -Depth 8
        $bytes = [Text.Encoding]::UTF8.GetBytes($request)
        $buffer = New-Object 'System.ArraySegment[byte]' -ArgumentList @(,$bytes)
        [void]$socket.SendAsync($buffer, [Net.WebSockets.WebSocketMessageType]::Text, $true, $cancel.Token).GetAwaiter().GetResult()
        $bytes = New-Object byte[] 65536
        $segment = New-Object 'System.ArraySegment[byte]' -ArgumentList @(,$bytes)
        do {
            $stream = New-Object IO.MemoryStream
            try {
                do {
                    $received = $socket.ReceiveAsync($segment, $cancel.Token).GetAwaiter().GetResult()
                    if ($received.MessageType -eq [Net.WebSockets.WebSocketMessageType]::Close) { throw '浏览器连接已关闭。' }
                    $stream.Write($bytes, 0, $received.Count)
                } until ($received.EndOfMessage)
                $message = [Text.Encoding]::UTF8.GetString($stream.ToArray()) | ConvertFrom-Json
            } finally { $stream.Dispose() }
        } until ($message.id -eq 1)
        if ($message.error) { throw '浏览器读取页面失败。' }
        return $message.result
    } finally { $cancel.Dispose(); if (-not $Connection) { $socket.Dispose() } }
}

function ConvertFrom-WbTraePageText([string]$Text) {
    $quota = [regex]::Match($Text, '总用量\s*[￥¥]\s*([\d,.]+)\s*\|\s*[￥¥]\s*([\d,.]+)')
    $period = [regex]::Match($Text, '模型消耗统计区间：([^，\r\n]+)，席位额度将于\s*([^\s]+)\s*重置')
    if (-not $quota.Success -or -not $period.Success) { throw '未识别到官方用量及周期，请检查账号和页面。' }
    $parts = $period.Groups[1].Value -split '\s+至\s+'
    if ($parts.Count -ne 2) { throw '官方页面周期格式发生变化。' }
    $section = $Text.Substring($quota.Index + $quota.Length)
    $end = $section.IndexOf('CUE 用量')
    if ($end -lt 0) { throw '未找到官方页面的模型列表边界。' }
    $models = @([regex]::Matches($section.Substring(0, $end), '(?m)^\s*([^\r\n￥¥]+?)\s*[￥¥]\s*([\d,.]+)\s*$') | ForEach-Object {
        [ordered]@{ model = $_.Groups[1].Value.Trim(); used = $_.Groups[2].Value.Replace(',', '') }
    })
    $cue = [regex]::Match($Text, 'CUE 总消耗\s*([\d,]+)\s*Token')
    return @{
        Used = [decimal]::Parse($quota.Groups[1].Value.Replace(',', ''), [Globalization.CultureInfo]::InvariantCulture)
        Total = [decimal]::Parse($quota.Groups[2].Value.Replace(',', ''), [Globalization.CultureInfo]::InvariantCulture)
        PeriodStart = $parts[0]; PeriodEnd = $parts[1]; ResetDate = $period.Groups[2].Value
        Models = $models; CueTokens = $(if ($cue.Success) { [long]::Parse($cue.Groups[1].Value.Replace(',', '')) } else { $null })
    }
}

function Open-WbTraeWindow($browser, $profile, [switch]$Visible) {
    $portFile = Join-Path $profile 'DevToolsActivePort'
    $port = $null
    if ([IO.File]::Exists($portFile)) {
        try {
            $portInfo = [IO.File]::ReadAllLines($portFile, [Text.Encoding]::UTF8)
            $candidate = $portInfo[0]
            if ($candidate -match '^\d+$') {
                $version = Invoke-RestMethod -Uri "http://127.0.0.1:$candidate/json/version" -TimeoutSec 2
                if ($portInfo.Count -ge 2 -and $version.webSocketDebuggerUrl -eq "ws://127.0.0.1:$candidate$($portInfo[1])") { $port = $candidate }
            }
        } catch { }
    }
    if (-not $port) {
        if ([IO.File]::Exists($portFile)) { [IO.File]::Delete($portFile) }
        $url = 'https://console.enterprise.trae.cn/personal/usage?usageTab=usage'
        $arguments = @('--remote-debugging-port=0', ('--user-data-dir="' + $profile + '"'), '--no-first-run', '--disable-extensions', '--new-window', ('"' + $url + '"'))
        if ($Visible) {
            Start-Process -FilePath $browser -ArgumentList $arguments
        } else {
            $arguments += @('--headless=new','--window-size=1680,1100')
            Start-Process -FilePath $browser -ArgumentList $arguments -WindowStyle Hidden
        }
        for ($i = 0; $i -lt 40 -and -not $port; $i++) {
            Start-Sleep -Milliseconds 250
            if ([IO.File]::Exists($portFile)) {
                $candidate = [IO.File]::ReadAllLines($portFile, [Text.Encoding]::UTF8)[0]
                if ($candidate -match '^\d+$') { $port = $candidate }
            }
        }
        if (-not $port) { throw '浏览器启动失败，请关闭工作台用量登录窗口后重试。' }
    }
    $base = "http://127.0.0.1:$port"
    return $base
}

function Close-WbTraeWindow($base) {
    try {
        $version = Invoke-RestMethod -Uri "$base/json/version" -TimeoutSec 2 -ErrorAction Stop
        try { [void](Invoke-WbTraeDevTools $version.webSocketDebuggerUrl 'Browser.close' @{}) } catch { }
        # Browser.close can acknowledge while the old DevTools endpoint is still alive.
        $deadline = [DateTime]::UtcNow.AddSeconds(3)
        do {
            Start-Sleep -Milliseconds 100
            $current = Invoke-RestMethod -Uri "$base/json/version" -TimeoutSec 1 -ErrorAction Stop
        } while ($current.webSocketDebuggerUrl -eq $version.webSocketDebuggerUrl -and [DateTime]::UtcNow -lt $deadline)
    } catch { }
}

# Only the UI host supplies this synchronized table. It never contains browser data.
function Set-WbTraeStep($Progress, [string]$Step) {
    if ($null -eq $Progress) { return }
    [Threading.Monitor]::Enter($Progress.SyncRoot)
    try {
        if ($Progress.Cancel) { throw '已取消同步' }
        if ($Step) { $Progress.Step = $Step }
    } finally { [Threading.Monitor]::Exit($Progress.SyncRoot) }
}

function Get-WbTraePageData($base, [switch]$Visible, $Progress) {
    $limit = if ($Visible) { 150 } else { 22 }
    $expression = 'JSON.stringify({url:location.href,text:document.querySelector("main")?.innerText || ""})'
    $result = $null
    for ($attempt = 0; $attempt -lt $limit; $attempt++) {
        Set-WbTraeStep $Progress
        try { $pages = Invoke-RestMethod -Uri "$base/json/list" -TimeoutSec 3 -ErrorAction Stop }
        catch { throw '用量登录窗口已关闭或浏览器连接失败，请重新点击同步。' }
        $page = $pages | Where-Object { $_.type -eq 'page' -and $_.url -like 'https://console.enterprise.trae.cn/personal/usage*' } | Select-Object -First 1
        if (-not $Visible -and ($pages.url -match '/login|/auth|/sso')) {
            Set-WbTraeStep $Progress 'Login'
            return $null
        }
        if ($Visible) {
            if ($page) { Set-WbTraeStep $Progress 'Page' }
            elseif ($pages.url -match '/login|/auth|/sso') { Set-WbTraeStep $Progress 'Login' }
            else { Set-WbTraeStep $Progress 'Navigate' }
        }
        if ($page) {
            try {
                $evaluation = Invoke-WbTraeDevTools $page.webSocketDebuggerUrl 'Runtime.evaluate' @{ expression = $expression; returnByValue = $true }
                $body = $evaluation.result.value | ConvertFrom-Json
                if ($body.url -like 'https://console.enterprise.trae.cn/personal/usage*' -and $body.text -match '总用量' -and $body.text -match 'CUE 总消耗') {
                    $result = ConvertFrom-WbTraePageText $body.text
                    break
                }
            } catch {
                if ($body -and $body.text -match '总用量') { throw }
            }
        }
        Start-Sleep -Seconds 1
    }
    if (-not $result -and -not $Visible) { return $null }
    if (-not $result) {
        if ($Progress.Step -eq 'Page') { throw '未识别到官方用量，请确认企业账号有权查看个人用量，或稍后重试。' }
        throw '等待登录超时。请重新打开专用窗口，登录后进入「个人用量 → 用量管理」。'
    }
    return @{Page=$page; Quota=$result}
}

function Invoke-WbTraePageAction($Page, [string]$Action, [long]$Since = 0) {
    $code = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'TraeExport.js'), [Text.Encoding]::UTF8).Trim()
    $expression = "$code('$Action',$Since).catch(e=>({failure:e.message}))"
    $reply = Invoke-WbTraeDevTools $Page.webSocketDebuggerUrl 'Runtime.evaluate' @{
        expression = $expression; returnByValue = $true; awaitPromise = $true; userGesture = $true
    }
    if ($reply.exceptionDetails -or $null -eq $reply.result.value) { throw '无法操作 TRAE 用量管理页。' }
    $value = $reply.result.value
    if ($value.failure) { throw $value.failure }
    return $value
}

function Read-WbTraeExport($Base, $Page, $Progress) {
    $dir = Join-Path ([IO.Path]::GetTempPath()) ('wb-trae-export-' + [guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($dir)
    $connection = New-Object Net.WebSockets.ClientWebSocket
    try {
        $version = Invoke-RestMethod -Uri "$Base/json/version" -TimeoutSec 3
        [void](Invoke-WbTraeDevTools $version.webSocketDebuggerUrl 'Browser.setDownloadBehavior' @{ behavior='allow'; downloadPath=$dir } $connection)
        Set-WbTraeStep $Progress 'Export'
        $requested = Invoke-WbTraePageAction $Page 'export'
        $deadline = [datetime]::UtcNow.AddMinutes(4)
        $downloading = $false
        while ([datetime]::UtcNow -lt $deadline) {
            if (-not $downloading) {
                for ($wait=0; $wait -lt 20; $wait++) {
                    Start-Sleep -Milliseconds 500
                    Set-WbTraeStep $Progress
                }
                $downloading = (Invoke-WbTraePageAction $Page 'poll' $requested) -eq 'downloading'
                continue
            }
            Set-WbTraeStep $Progress 'Download'
            Start-Sleep -Milliseconds 500
            $file = Get-ChildItem -LiteralPath $dir -Filter '*.xlsx' -File | Select-Object -First 1
            if ($file) {
                $today = [DateTimeOffset]::UtcNow.ToOffset([timespan]::FromHours(8)).Date
                $dates = $today.AddDays(-29).ToString('yyyy-MM-dd') + '_' + $today.ToString('yyyy-MM-dd')
                if ($file.Name -notlike "个人用量明细_$($dates)_*.xlsx") { throw '导出文件日期范围不匹配。' }
                return Read-WbTraeWorkbook $file.FullName
            }
        }
        throw 'TRAE 生成明细超时，已保留上次数据。'
    } finally {
        $connection.Dispose()
        foreach ($item in (Get-ChildItem -LiteralPath $dir -File)) { [IO.File]::Delete($item.FullName) }
        [IO.Directory]::Delete($dir)
    }
}

function Invoke-WbTraeBrowserSync([string]$DbPath, [switch]$Automatic, $Progress, [switch]$Interactive) {
    if ($Automatic -and $Interactive) { throw '后台检查不能打开登录窗口。' }
    Set-WbTraeStep $Progress $(if ($Interactive) { 'Open' } else { 'Check' })
    $usageDir = Split-Path -Parent $DbPath
    $browser = Get-WbTraeBrowserPath
    $profile = Join-Path (Join-Path $usageDir 'trae-browser-profile') ([IO.Path]::GetFileNameWithoutExtension($browser))
    [void][IO.Directory]::CreateDirectory($profile)
    $lock = [IO.File]::Open((Join-Path $usageDir 'trae-sync.lock'), 'OpenOrCreate', 'Write', 'None')
    $base = $null
    try {
        $data = $null
        if (-not $Interactive) {
            $base = Open-WbTraeWindow $browser $profile
            $data = Get-WbTraePageData $base -Progress $Progress
        }
        if (-not $data) {
            Set-WbTraeStep $Progress
            if ($Automatic) {
                if ($null -ne $Progress -and $Progress.Step -ne 'Login') { throw '未识别到官方用量，请检查网络和账号权限后重试。' }
                throw 'TRAE 需要重新登录，请点击同步。'
            }
            # WPF must show the instructions before opening any visible browser.
            if ($null -ne $Progress -and -not $Interactive) { return @{ NeedsLogin=$true } }
            if ($base) { Close-WbTraeWindow $base }
            $base = Open-WbTraeWindow $browser $profile -Visible
            Set-WbTraeStep $Progress 'Login'
            $data = Get-WbTraePageData $base -Visible -Progress $Progress
        }
        Set-WbTraeStep $Progress 'Select'
        $result = $data.Quota
        $pageInfo = Invoke-WbTraePageAction $data.Page 'select'
        $result.OveragePanel = $pageInfo.overage
        $result.EnterprisePanel = $pageInfo.enterprise
        $modelUsage = ConvertTo-Json -InputObject $result.Models -Compress
        $sha = [Security.Cryptography.SHA256]::Create()
        try {
            $signature = [Convert]::ToBase64String($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(
                "$($pageInfo.first)|$($result.Used)|$($result.PeriodStart)|$($result.CueTokens)|$($result.Total)|$modelUsage")))
        } finally { $sha.Dispose() }
        . (Join-Path $PSScriptRoot 'UsageTraeStore.ps1')
        $report = Get-WbTraeReport $DbPath
        $today = [DateTimeOffset]::UtcNow.ToOffset([timespan]::FromHours(8)).ToString('yyyy-MM-dd')
        $result.Downloaded = -not $Automatic -or $report.signature -ne $signature -or $report.date -ne $today -or
            [string]$report.overagePanel -cne [string]$result.OveragePanel -or [string]$report.enterprisePanel -cne [string]$result.EnterprisePanel
        if ($result.Downloaded) {
            Set-WbTraeStep $Progress 'Export'
            $report = Read-WbTraeExport $base $data.Page $Progress
            $report.signature = $signature
            $report.date = $today
        }
        $result.Overage = @(foreach ($period in $report.periods) {
            [ordered]@{period=$period.'周期'; amount=$period.'超额会话金额消耗'; tokens=$period.'超额会话Token消耗'}
        })
        Set-WbTraeStep $Progress 'Save'
        Save-WbTraeReport $DbPath $report $result
        $result.RowCount = $report.rows.Count
        if ($null -ne $Progress -and -not $Automatic) {
            $result.TotalTokens = 0L
            $result.Calls = $null
            foreach ($row in $report.rows) {
                $result.TotalTokens += (Get-WbTraeActualTokens $row)
                if ($null -ne $row.RequestCount) { $result.Calls = [long]$result.Calls + [long]$row.RequestCount }
            }
            $result.BillableTokens = Get-WbTraeBillableTokens $result.TotalTokens
        }
        return $result
    } finally {
        try { if ($base) { Close-WbTraeWindow $base } } finally { $lock.Dispose() }
    }
}
