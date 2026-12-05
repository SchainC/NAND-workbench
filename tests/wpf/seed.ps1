param(
    [Parameter(Mandatory)][string]$StateDir,
    [string]$Repo = ''
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }
. (Join-Path $Repo 'app\TaskStore.ps1')
. (Join-Path $Repo 'app\BakeTiming.ps1')

$fixtures = Join-Path $Repo 'tests\wpf\fixtures'
$now = [datetimeoffset]::Now
$state = New-WbState
$state.settings.logRoot = $fixtures
$state.settings.lastSessionDir = $fixtures
$state.settings.lastJsonDir = $fixtures
$state.lastSync = $now.AddMinutes(-12).ToString('o')
$state.lastSyncOk = $true
$state.syncMessages = @('WPF 合成数据：最近检查结果用于验证设置页。')

for ($i = 0; $i -lt 9; $i++) {
    $task = New-WbTask -Title ("WPF-个人待办-{0} 合成事项与搜索" -f $i) -Due $now.AddHours($i - 4) -Now $now -Notes 'WPF-检索'
    if ($i -eq 7) { $task.done = $true; $task.completedAt = $now.ToString('o') }
    if ($i -eq 8) { $task.done = $true; $task.archived = $true; $task.completedAt = $now.ToString('o'); $task.archivedAt = $now.ToString('o') }
    $state.tasks += $task
}

$bakePutIn = $now.AddHours(-1)
$bake = @{ sample = 'WPF-样品-125C-预设'; tempC = 125; condition = '40°C，1 年'; minutes = 193; putIn = $bakePutIn.ToString('o'); label = '表值 40°C，1 年（0.02 h）' }
$state.tasks += (New-WbTask -Title '取样：WPF-样品-125C-预设' -Due (Get-BakeDue $bakePutIn 193) -Kind 'Bake' -Now $now -Bake $bake)

$planSingle = Join-Path $fixtures 'QA PE Single.json'
$sessSingle = Join-Path $fixtures 'session100000.dat'
$bindingSingle = @{
    die = '85'; script = $planSingle; planPath = $planSingle
    planHash = (Get-FileHash -LiteralPath $planSingle -Algorithm SHA256).Hash
    segments = @(@{ sessionPath = $sessSingle; relation = 'Continue'; json = $null })
    eta = $now.AddMinutes(30).ToString('o'); lastEventTime = $now.AddMinutes(-5).ToString('o')
    pending = $null; pendingSession = $null
}
$state.tasks += (New-WbTask -Title 'WPF-NAND-Die85 单日志' -Due $now.AddMinutes(30) -Kind 'NandEta' -Now $now -Binding $bindingSingle -AutoSync $false)

$planMulti = Join-Path $fixtures 'QA PE Multi.json'
$bindingMulti = @{
    die = '12'; script = $planMulti; planPath = $planMulti
    planHash = (Get-FileHash -LiteralPath $planMulti -Algorithm SHA256).Hash
    segments = @(@{ sessionPath = (Join-Path $fixtures 'multi-session120000.dat'); relation = 'Continue'; json = $null })
    eta = $now.AddMinutes(55).ToString('o'); lastEventTime = $now.AddMinutes(-2).ToString('o')
    pending = $null; pendingSession = $null
}
$state.tasks += (New-WbTask -Title 'WPF-NAND-Die12 多日志样本' -Due $now.AddMinutes(55) -Kind 'NandEta' -Now $now -Binding $bindingMulti -AutoSync $true)

[void][System.IO.Directory]::CreateDirectory($StateDir)
[System.IO.File]::WriteAllText((Join-Path $StateDir 'state.json'), (ConvertTo-Json -InputObject $state -Depth 12), (New-Object System.Text.UTF8Encoding($false)))
[pscustomobject]@{
    State = (Join-Path $StateDir 'state.json')
    Tasks = @($state.tasks).Count
    Archived = @($state.tasks | Where-Object archived).Count
    Due = @(Get-WbDueReminders $state $now).Count
} | ConvertTo-Json
