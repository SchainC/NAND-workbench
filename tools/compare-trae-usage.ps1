# Read-only verification against the existing workbench Excel snapshot.
[CmdletBinding()]
param(
    [string]$StateDir = $env:PERSONAL_WORKBENCH_STATE_DIR,
    [ValidateRange(1,29)][int]$Days = 28
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
. (Join-Path $repo 'app\UsageTraeBrowser.ps1')
. (Join-Path $PSScriptRoot 'TraeUsageComparison.ps1')
if (-not $StateDir) { $StateDir = Join-Path $repo 'data' }
$dir = Join-Path $StateDir 'usage'
$browser = Get-WbTraeBrowserPath
$profile = Join-Path (Join-Path $dir 'trae-browser-profile') ([IO.Path]::GetFileNameWithoutExtension($browser))
$path = Join-Path $dir 'trae-usage-latest.json'
if (-not [IO.File]::Exists($path) -or -not [IO.Directory]::Exists($profile)) {
    throw '请先使用工作台同步一次 TRAE 官方明细。'
}
# Take the existing sync lock and never take over a running interactive window.
$lock = [IO.File]::Open((Join-Path $dir 'trae-sync.lock'), 'Open', 'Write', 'None')
$base = $null
try {
    $report = [IO.File]::ReadAllText($path,[Text.Encoding]::UTF8) | ConvertFrom-Json
    if (-not $report.date -or $null -eq $report.rows) { throw '本地官方导出不完整。' }
    $offset = [timespan]::FromHours(8)
    $date = [datetime]::ParseExact($report.date,'yyyy-MM-dd',[Globalization.CultureInfo]::InvariantCulture)
    # Exclude the possibly partial export day and compare full Beijing days only.
    $end = [datetimeoffset]::new($date, $offset)
    $start = $end.AddDays(-$Days)
    $rows = @($report.rows | Where-Object {
        $stamp = [datetimeoffset]::Parse($_.TimestampUtc,[Globalization.CultureInfo]::InvariantCulture)
        $stamp -ge $start -and $stamp -lt $end
    })
    $portFile = Join-Path $profile 'DevToolsActivePort'
    if ([IO.File]::Exists($portFile)) {
        $port = [IO.File]::ReadAllLines($portFile,[Text.Encoding]::UTF8)[0]
        if ($port -match '^\d+$') {
            $active = $null
            try { $active = Invoke-RestMethod -Uri "http://127.0.0.1:$port/json/version" -TimeoutSec 2 } catch {}
            if ($active) { throw '请先关闭正在使用的 TRAE 专用窗口。' }
        }
    }
    $base = Open-WbTraeWindow $browser $profile
    $data = Get-WbTraePageData $base
    if (-not $data) { throw '无法确认用量页，请先在工作台中检查企业版登录状态。' }
    $body = ConvertTo-Json -InputObject @{start_time=$start.ToUnixTimeMilliseconds(); end_time=($end.ToUnixTimeMilliseconds()-1)} -Compress
    # Same-origin query in the dedicated browser. No credentials leave the browser.
    $expr = @"
(async () => {
    if (location.origin !== 'https://console.enterprise.trae.cn' || location.pathname !== '/personal/usage') return null;
    const r = await fetch('/trae/gtm/tob/api/v1/config/get_user_token_usage_detail', {
        method: 'POST', redirect: 'error', credentials: 'same-origin',
        headers: {'Content-Type': 'application/json'}, body: JSON.stringify($body)
    });
    if (!r.ok) return null;
    const d = await r.json();
    if (d.code !== 0 || !Array.isArray(d.items)) return null;
    return JSON.stringify({items: d.items});
})()
"@
    $reply = Invoke-WbTraeDevTools $data.Page.webSocketDebuggerUrl 'Runtime.evaluate' @{expression=$expr;returnByValue=$true;awaitPromise=$true}
    if ($reply.exceptionDetails -or -not $reply.result.value) { throw '未能获取明细，请检查登录、网络和接口权限。' }
    $items = ($reply.result.value | ConvertFrom-Json).items
} finally {
    try { if ($base) { Close-WbTraeWindow $base } } finally { $lock.Dispose() }
}
foreach ($item in $items) {
    $time = [datetimeoffset]::FromUnixTimeSeconds([long]$item.request_time)
    if ($time -lt $start -or $time -ge $end) { throw '接口返回的记录超出比较范围，无法可靠比较。' }
}
$comparison = Compare-WbTraeUsage -Items $items -Rows $rows
[pscustomobject]@{
    Start = $start.ToString('yyyy-MM-dd')
    Through = $end.AddDays(-1).ToString('yyyy-MM-dd')
    SnapshotDate = $report.date
    Comparison = $comparison
} | ConvertTo-Json -Depth 12
