param(
    [string]$Repo = '',
    [string]$TempRoot = (Join-Path $env:TEMP 'wb-wpf-bat')
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }
$seed = Join-Path $Repo 'tests\wpf\seed.ps1'
$run = Join-Path $TempRoot ('run-' + [datetime]::Now.ToString('yyyyMMdd-HHmmss'))
[void][IO.Directory]::CreateDirectory($run)
$rows = @()

function New-RepoCopy([string]$Destination) {
    Remove-Item -Recurse -Force $Destination -ErrorAction SilentlyContinue
    [void][IO.Directory]::CreateDirectory($Destination)
    $exclude = @('.git', 'data', 'tests')
    $items = Get-ChildItem -LiteralPath $Repo -Force | Where-Object { $_.Name -notin $exclude }
    foreach ($item in $items) { Copy-Item -LiteralPath $item.FullName -Destination $Destination -Recurse -Force }
    return $Destination
}
function Invoke-Case([string]$Name, [string]$Root, [string[]]$BatArgs, [string]$ExpectedPage) {
    $dir = Join-Path $run $Name
    [void][IO.Directory]::CreateDirectory($dir)
    $state = Join-Path $dir 'state'
    $marker = Join-Path $dir 'marker.json'
    $seedRepo = $(if (Test-Path (Join-Path $Root 'tests\wpf\seed.ps1')) { $Root } else { $Repo })
    & powershell.exe -NoProfile -File (Join-Path $seedRepo 'tests\wpf\seed.ps1') -StateDir $state | Out-Null
    $env:PERSONAL_WORKBENCH_STATE_DIR = $state
    $env:WB_WPF_DIAG = Join-Path $dir 'diag.log'
    Remove-Item Env:WB_SMOKE -ErrorAction SilentlyContinue
    $bat = Join-Path $Root '启动个人工作台.bat'
    $argLine = (@($BatArgs) + @('-AutoCloseSeconds', '2', '-MarkerPath', ('"' + $marker + '"'))) -join ' '
    & cmd.exe /d /c ('"' + $bat + '" ' + $argLine) *> (Join-Path $dir 'stdout.log')
    $exit = $LASTEXITCODE
    $fail = New-Object System.Collections.Generic.List[string]
    if ($exit -ne 0) { $fail.Add("退出码 $exit") }
    $m = $null
    if (-not [IO.File]::Exists($marker)) { $fail.Add('缺少 marker.json') }
    else { try { $m = [IO.File]::ReadAllText($marker, [Text.Encoding]::UTF8) | ConvertFrom-Json } catch { $fail.Add('marker JSON 无法解析') } }
    if ($m) {
        if ([string]$m.Page -ne $ExpectedPage) { $fail.Add("Page=$($m.Page) != $ExpectedPage") }
        if ($m.Pages -ne 5) { $fail.Add("Pages=$($m.Pages)") }
        if ([string]$m.SmokeError -cne '') { $fail.Add('SmokeError 非空') }
        if ([string]$m.ErrorLog -cne '') { $fail.Add('ErrorLog 非空') }
    }
    $script:rows += [pscustomobject]@{ Case = $Name; ExitCode = $exit; Passed = ($fail.Count -eq 0); Failures = @($fail.ToArray()); Form = $(if ($m) { $m.Form } else { '' }); Directory = $dir }
}

try {
    # 1. 默认 BAT 在普通路径启动 WPF
    $mainCopy = New-RepoCopy (Join-Path $run 'repo-main')
    Invoke-Case 'default' $mainCopy @() 'Overview'

    # 2. 旧版入口参数明确返回已移除提示
    $legacyOutput = Join-Path $run 'legacy-removed.log'
    & cmd.exe /d /c ('"' + (Join-Path $mainCopy '启动个人工作台.bat') + '" -Legacy') *> $legacyOutput
    $legacyExit = $LASTEXITCODE
    $legacyText = [IO.File]::ReadAllText($legacyOutput, [Text.Encoding]::Default)
    $legacyPass = ($legacyExit -eq 6 -and $legacyText -match 'WinForms.*已移除')
    $script:rows += [pscustomobject]@{ Case = 'legacy-removed'; ExitCode = $legacyExit; Passed = $legacyPass; Failures = $(if ($legacyPass) { @() } else { @('未返回已移除提示或退出码错误') }); Form = ''; Directory = $run }

    # 3. 含中文和空格的路径
    $spaceCopy = New-RepoCopy (Join-Path $run '工作 台 路径')
    Invoke-Case 'space-path' $spaceCopy @() 'Overview'

    # 4. WPF 初始化失败不再尝试不存在的 WinForms 入口
    $brokenCopy = New-RepoCopy (Join-Path $run 'repo-broken')
    $xaml = Join-Path $brokenCopy 'app\wpf\MainWindow.xaml'
    $text = [IO.File]::ReadAllText($xaml, [Text.Encoding]::UTF8)
    [IO.File]::WriteAllText($xaml, ($text -replace '</Window>', '<Broken>'), (New-Object Text.UTF8Encoding($false)))
    $brokenBat = Join-Path $brokenCopy '启动个人工作台.bat'
    $brokenOutput = Join-Path $run 'wpf-init-failed.log'
    & cmd.exe /d /c ('"' + $brokenBat + '" -AutoCloseSeconds 2') *> $brokenOutput
    $brokenExit = $LASTEXITCODE
    $brokenText = [IO.File]::ReadAllText($brokenOutput, [Text.Encoding]::Default)
    $brokenPass = ($brokenExit -eq 4 -and $brokenText -match 'WPF 初始化失败' -and $brokenText -notmatch 'Workbench\.ps1')
    $script:rows += [pscustomobject]@{ Case = 'wpf-init-failure'; ExitCode = $brokenExit; Passed = $brokenPass; Failures = $(if ($brokenPass) { @() } else { @('初始化失败未返回明确 WPF 错误提示') }); Form = ''; Directory = $run }
} finally {
    $resultPath = Join-Path $run 'bat-results.json'
    [IO.File]::WriteAllText($resultPath, (ConvertTo-Json -InputObject $rows -Depth 4), (New-Object Text.UTF8Encoding($false)))
    "BAT evidence: $run"
    $rows | ForEach-Object { [pscustomobject]@{ Case = $_.Case; Exit = $_.ExitCode; Passed = $_.Passed; Form = $_.Form; Failures = ($_.Failures -join '；') } } | Format-Table -AutoSize
    $failed = @($rows | Where-Object { -not $_.Passed }).Count
    "FAILED=$failed"
    if ($failed -gt 0) { exit 1 }
}
