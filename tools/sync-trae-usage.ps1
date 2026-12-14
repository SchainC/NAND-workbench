param([switch]$Automatic)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$state = if ($env:PERSONAL_WORKBENCH_STATE_DIR) { $env:PERSONAL_WORKBENCH_STATE_DIR } else { Join-Path $repo 'data' }
$dir = Join-Path $state 'usage'
[void][IO.Directory]::CreateDirectory($dir)
. (Join-Path $repo 'app/UsageStore.ps1')
. (Join-Path $repo 'app/UsageTraeBrowser.ps1')
$result = Invoke-WbTraeBrowserSync -DbPath (Join-Path $dir 'usage.db') -Automatic:$Automatic
$action = if ($result.Downloaded) { '已下载' } else { '复用本地明细' }
Write-Host ('TRAE 官方用量已更新，{0} / {1} 元，{2} 个模型，{3} {4} 条。' -f $result.Used, $result.Total, $result.Models.Count, $action, $result.RowCount)
