$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $repo 'app/UsageTraeBrowser.ps1')
$pageText = @'
模型消耗统计区间：2026/11/16 至 2026/12/15，席位额度将于 2026/12/16 重置。
TRAE 内置模型
基础用量
总用量
￥300.005
|
￥300
模型一
￥81.542
模型二
￥0.000
CUE 用量
CUE 总消耗
361,995 Token
'@
$result = ConvertFrom-WbTraePageText $pageText
if ($result.Used -ne [decimal]300.005 -or $result.Total -ne 300 -or $result.Models.Count -ne 2 -or $result.CueTokens -ne 361995 -or $result.PeriodEnd -ne '2026/12/15') { throw '官方页面用量解析失败。' }
$rejected = $false
try { [void](ConvertFrom-WbTraePageText '登录页面') } catch { $rejected = $true }
if (-not $rejected) { throw '登录页面不能当作用量保存。' }

. (Join-Path $repo 'app/UsageStore.ps1')
$testDir = Join-Path $env:TEMP ('wb-trae-browser-' + [guid]::NewGuid().ToString('N'))
function Get-WbTraeBrowserPath { return 'C:\Test Browser\chrome.exe' }
$profile = Join-Path $testDir 'trae-browser-profile\chrome'
[void][IO.Directory]::CreateDirectory($profile)
[IO.File]::WriteAllText((Join-Path $profile 'DevToolsActivePort'), "12345`n/devtools/browser/test", (New-Object Text.UTF8Encoding($false)))
$script:browserClosing = $false
$script:browserClosed = $false
$script:shutdownProbes = 0
$script:browserLaunches = 0
function Start-Process {
    param($FilePath, $ArgumentList, $WindowStyle)
    if (-not $script:browserClosed) { throw '旧浏览器仍在关闭，配置目录尚未释放。' }
    if ($WindowStyle -ne 'Hidden') { $script:interactiveLaunches++; $script:loginNeeded = $false }
    $script:browserLaunches++
    $script:browserClosed = $false
    [IO.File]::WriteAllText((Join-Path $profile 'DevToolsActivePort'), "12345`n/devtools/browser/test", (New-Object Text.UTF8Encoding($false)))
}
function Invoke-RestMethod {
    param($Uri, $TimeoutSec, $ErrorAction)
    if ($script:browserClosed) { throw 'DevTools endpoint has stopped.' }
    if ($Uri -like '*/json/version') {
        if ($script:browserClosing) {
            $script:shutdownProbes++
            if ($script:shutdownProbes % 2 -eq 0) {
                $script:browserClosing = $false
                $script:browserClosed = $true
                throw 'DevTools endpoint has stopped.'
            }
        }
        return @{ webSocketDebuggerUrl='ws://127.0.0.1:12345/devtools/browser/test' }
    }
    if ($script:browserClosing) { throw 'Browser closed before the second sync could read the page.' }
    if ($script:loginNeeded) { return @{ type='page'; url='https://console.enterprise.trae.cn/login' } }
    return @{ type='page'; url='https://console.enterprise.trae.cn/personal/usage?usageTab=usage'; webSocketDebuggerUrl='ws://127.0.0.1:12345/devtools/page/test' }
}
function Invoke-WbTraeDevTools {
    param($WebSocketUrl, $Method, $Parameters)
    if ($Method -eq 'Browser.close') { $script:browserClosing = $true; return @{} }
    $body = @{ url='https://console.enterprise.trae.cn/personal/usage?usageTab=usage'; text=$pageText } | ConvertTo-Json -Compress
    return @{ result=@{ value=$body } }
}
function Invoke-WbTraePageAction {
    param($Page, $Action)
    if ($Action -ne 'select') { throw ('Unexpected page action: ' + $Action) }
    return @{ first = 'fixture-row'; overage = '0' }
}
$script:exports = 0
function Read-WbTraeExport {
    param($Base, $Page)
    $script:exports++
    $today = [datetimeoffset]::UtcNow.ToOffset([timespan]::FromHours(8)).Date
    $rows = foreach ($offset in 0,6,7,29) {
        $time = [datetimeoffset]::new($today.AddDays(-$offset),[timespan]::FromHours(8))
        @{TimestampUtc=$time.UtcDateTime.ToString('o'); Model='test'; Source='基础用量'; TotalTokens=100; InputTokens=90; OutputTokens=10; CacheReadTokens=80; CacheWriteTokens=$null; RequestCount=3
          OriginalTokens='201'; OriginalInput='180'; OriginalOutput='21'; OriginalRead='160'; OriginalWrite=$null}
    }
    $rows += @{TimestampUtc=$rows[0].TimestampUtc; Model='CUE'; Source='CUE 补全'; TotalTokens=30}
    return @{ rows=$rows; periods=@(@{周期='test'; 超额会话金额消耗='0'; 超额会话Token消耗='0'}); limits=@(); exportedUtc=[datetimeoffset]::UtcNow.ToString('o') }
}
$dbPath = Join-Path $testDir 'usage.db'
[void](Invoke-WbTraeBrowserSync -DbPath $dbPath)
$saved = Get-WbUsageTraeSnapshot -DbPath $dbPath
$details = [IO.File]::ReadAllText((Join-Path $testDir 'trae-usage-latest.json'), [Text.Encoding]::UTF8) | ConvertFrom-Json
if ([decimal]$saved.Used -ne [decimal]300.005 -or $saved.Source -ne 'official_import' -or $details.models.Count -ne 2 -or $details.cueTokens -ne 361995) { throw '同步结果写入失败。' }

[void](Invoke-WbTraeBrowserSync -DbPath $dbPath)
if ($script:browserLaunches -ne 1 -or $script:shutdownProbes -ne 4 -or -not $script:browserClosed) { throw '连续同步未等待旧浏览器退出再重新启动。' }
$refreshed = [IO.File]::ReadAllText((Join-Path $testDir 'trae-usage-latest.json'), [Text.Encoding]::UTF8) | ConvertFrom-Json
$latest = Get-WbUsageTraeSnapshot -DbPath $dbPath
if ($refreshed.capturedUtc -le $details.capturedUtc -or $refreshed.capturedUtc -ne $latest.CapturedUtc) {
    throw '连续同步后 JSON 与数据库未更新到同一个快照。'
}

. (Join-Path $repo 'app/UsageTraeStore.ps1')
$auto = Invoke-WbTraeBrowserSync -DbPath $dbPath -Automatic
if ($auto.Downloaded -or $script:exports -ne 2 -or $auto.RowCount -ne 5) { throw '相同数据的后台刷新重复导出。' }
foreach ($case in @(@('today',231,3,160),@('7d',432,6,320),@('30d',834,12,640))) {
    $view = Get-WbTraeView $dbPath @{Range=$case[0]; Page=1; PageSize=2}
    $tokens = ($view.Series | ForEach-Object { $_.TotalTokens } | Measure-Object -Sum).Sum
    if ($view.Summary.BillableTokens -ne ($case[1] / 2) -or ($view.Series | ForEach-Object { $_.BillableTokens } | Measure-Object -Sum).Sum -ne ($case[1] / 2)) { throw '计费估算应为实际 Token 的一半。' }
    if ($view.Summary.TotalTokens -ne $case[1] -or $tokens -ne $case[1] -or $view.Summary.RequestCount -ne $case[2] -or
        $view.Summary.CacheReadTokens -ne $case[3] -or $null -ne $view.Summary.CacheWriteTokens -or $view.Rows.Count -ne 2) { throw ('TRAE 统计或缓存口径错误 ' + $case[0]) }
}
$qa = Get-WbTraeView $dbPath @{Range='30d'; Model='test'; Page=1; PageSize=5}
if ($qa.Rows[0].TotalTokens -ne 201 -or $qa.Rows[0].BillableTokens -ne 100.5 -or $qa.Rows[0].OfficialTokens -ne 100 -or
    $qa.Models[0].BillableTokens -ne 402 -or $qa.Summary.InputTokens -ne 720 -or $qa.Summary.OutputTokens -ne 84 -or
    $details.rows[0].TotalTokens -ne 100 -or $details.rows[0].OriginalTokens -ne 201) { throw '原始快照、折前统计和计费用量必须分开。' }
$zeroRow = ConvertTo-WbTraeUsageRow @{OriginalTokens='0';TotalTokens=5;InputTokens=5}
if ($zeroRow.TotalTokens -ne 0 -or $zeroRow.BillableTokens -ne 0 -or $null -ne $zeroRow.InputTokens) { throw '折前为零或缺少细分项时不能混用折后字段。' }
$detail = Get-WbTraeView $dbPath @{Range='30d'; Model='CUE'; Search='补全'; Page=2; PageSize=5}
if ($detail.Summary.TotalTokens -ne 30 -or $detail.Summary.BillableTokens -ne 15 -or $null -ne $detail.Summary.RequestCount -or $detail.TotalRows -ne 1 -or $detail.Page -ne 1) { throw '补全明细、未知调用次数或筛选错误。' }
$heat = Get-WbTraeView $dbPath @{Range='heatmap';Page=1;PageSize=50}
if (@($heat.Series | Where-Object { -not $_.OutsideRange }).Count -ne 30 -or $null -ne $heat.Series[0].TotalTokens -or $null -ne $heat.Series[0].BillableTokens) { throw '导出范围外日期应标记为未知。' }
$script:loginNeeded = $true
$script:interactiveLaunches = 0
$before = (Get-WbTraeReport $dbPath).capturedUtc
$rejected = $false
try { [void](Invoke-WbTraeBrowserSync $dbPath -Automatic) } catch { $rejected = $_.Exception.Message -match '重新登录' }
if (-not $rejected -or $script:interactiveLaunches -or (Get-WbTraeReport $dbPath).capturedUtc -ne $before) { throw '登录失效时后台检查不应弹窗或覆盖快照。' }
$progress = [hashtable]::Synchronized(@{Step='Check'; Cancel=$false})
$prompt = Invoke-WbTraeBrowserSync $dbPath -Progress $progress
if (-not $prompt.NeedsLogin -or $script:interactiveLaunches -or $script:exports -ne 2 -or -not $script:browserClosed) {
    throw 'WPF 需要先显示说明，不能直接弹出浏览器或覆盖数据。'
}
$connected = Invoke-WbTraeBrowserSync $dbPath -Progress $progress -Interactive
if ($progress.Step -ne 'Save' -or $connected.TotalTokens -ne 834 -or $connected.BillableTokens -ne 417 -or $connected.Calls -ne 12 -or $connected.RowCount -ne 5) {
    throw '显式登录后未返回近 30 天的真实汇总。'
}
if ($script:interactiveLaunches -ne 1 -or $script:exports -ne 3) { throw '手动同步应允许用户登录后继续下载。' }

$before = (Get-WbTraeReport $dbPath).capturedUtc
function Invoke-WbTraePageAction {
    param($Page, $Action)
    $progress.Cancel = $true
    return @{ first='cancel-test'; overage='0' }
}
$rejected = $false
try { [void](Invoke-WbTraeBrowserSync $dbPath -Progress $progress) } catch { $rejected = $_.Exception.Message -match '已取消同步' }
if (-not $rejected -or (Get-WbTraeReport $dbPath).capturedUtc -ne $before -or $script:exports -ne 3 -or -not $script:browserClosed) {
    throw '取消后必须关闭窗口且不可覆盖原有快照。'
}

. (Join-Path $repo 'app/wpf/UsageSupport.ps1')
. (Join-Path $repo 'app/wpf/TraeSync.ps1')
$script:StateDir = Join-Path $testDir 'state'
$dir = Join-Path $script:StateDir 'usage'
[void][IO.Directory]::CreateDirectory((Join-Path $dir 'trae-browser-profile'))
$script:Usage = @{ SettingsPath=(Join-Path $dir 'settings.json') }
Start-WbTraeRefresh -Automatic
if ($script:TraeJob) { throw '首次使用不应运行后台同步。' }
[IO.File]::WriteAllText((Join-Path $dir 'trae-usage-latest.json'), '{}', (New-Object Text.UTF8Encoding($false)))
Save-WbUsageSettings @{ AutoTrae=$true; RefreshOnVisible=$true }
Save-WbUsageSettings @{ AutoTrae=$false; RefreshOnVisible=$true }
Start-WbTraeRefresh -Automatic
if ($script:TraeJob) { throw '设置关闭时不应运行后台同步。' }
$script:Usage = @{ View = @{}; Generation = 0; Jobs = @(); Active = $null }
$script:called = @()
function Get-WbUsagePresentationQuery { param($View) return @{ App=$script:testApp; Range='7d'; Model=''; Search=''; Page=1; PageSize=50 } }
function Start-WbUsageSync { param($InputObject, [switch]$Force) $script:called += 'Claude'; $script:Usage.Generation++ }
function Start-WbTraeRefresh { $script:called += 'TraeSync' }
foreach ($case in @(@('all', 'Claude,TraeSync'), @('trae', 'TraeSync'), @('claude', 'Claude'))) {
    $script:testApp = $case[0]; $script:called = @()
    Start-WbUsageManualSync
    if (($script:called -join ',') -ne $case[1]) { throw ('同步按钮路由错误：' + $case[0]) }
}
Write-Host 'TRAE browser parser and sync routing passed.'
