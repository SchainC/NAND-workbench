param(
    [switch]$Automatic,
    [string]$Email = $env:TRAE_ENT_EMAIL,
    [string]$Password = $env:TRAE_ENT_PASSWORD,
    [string]$BaseUrl = $env:TRAE_ENT_BASE
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$state = if ($env:PERSONAL_WORKBENCH_STATE_DIR) { $env:PERSONAL_WORKBENCH_STATE_DIR } else { Join-Path $repo 'data' }
$dir = Join-Path $state 'usage'
[void][IO.Directory]::CreateDirectory($dir)
$dbPath = Join-Path $dir 'usage.db'
. (Join-Path $repo 'app/UsageStore.ps1')
. (Join-Path $repo 'app/UsageTraeApi.ps1')

if (($Email -and $Password) -or (Test-WbTraeCredentials $dbPath)) {
    $result = Invoke-WbTraeApiSync -DbPath $dbPath -Automatic:$Automatic -Email $Email -Password $Password -BaseUrl $BaseUrl
    Write-Host ('TRAE 官方用量已通过直连接口更新（免浏览器），共 {0} 条，实际 Token {1:N0}，计费 Token 估算 {2:#,0.#}。' -f $result.RowCount, $result.TotalTokens, $result.BillableTokens)
} else {
    . (Join-Path $repo 'app/UsageTraeBrowser.ps1')
    $result = Invoke-WbTraeBrowserSync -DbPath $dbPath -Automatic:$Automatic
    $action = if ($result.Downloaded) { '已下载' } else { '复用本地明细' }
    Write-Host ('TRAE 官方用量已更新，{0} / {1} 元，{2} 个模型，{3} {4} 条。' -f $result.Used, $result.Total, $result.Models.Count, $action, $result.RowCount)
}
