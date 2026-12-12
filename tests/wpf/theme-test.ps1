param(
    [string]$Repo = '',
    [string]$TempRoot = (Join-Path $env:TEMP 'wb-wpf-theme')
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }
$run = Join-Path $TempRoot ('run-' + [datetime]::Now.ToString('yyyyMMdd-HHmmss'))
[void][IO.Directory]::CreateDirectory($run)
$state = Join-Path $run 'state'
$shots = Join-Path $run 'shots'
$diag = Join-Path $run 'diag.log'
$seed = Join-Path $Repo 'tests\wpf\seed.ps1'
$fixtures = Join-Path $Repo 'tests\wpf\fixtures'
$app = Join-Path $Repo 'app\WorkbenchWpf.ps1'

& powershell.exe -NoProfile -File $seed -StateDir $state | Out-Null
$env:PERSONAL_WORKBENCH_STATE_DIR = $state
$env:WB_WPF_DIAG = $diag
$env:WB_SMOKE = 'Nand|' + (Join-Path $fixtures 'multi-session100000.dat') + ';' + (Join-Path $fixtures 'multi-session120000.dat') + '|' + (Join-Path $fixtures 'QA PE Multi.json')
& powershell.exe -NoProfile -STA -File $app -ThemeRegressionDir $shots *> (Join-Path $run 'stdout.log') # encoding-lint: allow (evidence log, never parsed)
$exit = $LASTEXITCODE

$failures = New-Object System.Collections.Generic.List[string]
if ($exit -ne 0) { $failures.Add("应用退出码 $exit") }
$jsonPath = Join-Path $shots 'theme-regression.json'
if (-not [IO.File]::Exists($jsonPath)) { $failures.Add('缺少 theme-regression.json') }
$result = $null
if ([IO.File]::Exists($jsonPath)) {
    $result = [IO.File]::ReadAllText($jsonPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    if (-not $result.Passed) { $failures.Add('应用内回归断言失败：' + (@($result.Errors) -join '；')) }
    $entries = @($result.Entries)
    if ($entries.Count -ne 6) { $failures.Add("回归条目 $($entries.Count) != 6") }
    foreach ($e in $entries) {
        if (-not $e.ResultRetained) { $failures.Add("$($e.Size)/$($e.Step) 主题切换后结果未保留") }
        if (-not $e.ForegroundMatchesTheme) { $failures.Add("$($e.Size)/$($e.Step) 诊断文字颜色没有跟随主题") }
        if ($e.Step -eq 'Dark') {
            if ($e.DarkTextPixels -le 0) { $failures.Add("$($e.Size)/Dark 没有深色文字像素") }
            if ($e.DarkBackgroundPixels -le $e.LightBackgroundPixels) { $failures.Add("$($e.Size)/Dark 深色背景未生效") }
        } else {
            if ($e.LightTextPixels -le 0) { $failures.Add("$($e.Size)/$($e.Step) 没有浅色文字像素") }
            if ($e.LightBackgroundPixels -le $e.DarkBackgroundPixels) { $failures.Add("$($e.Size)/$($e.Step) 浅色背景未生效") }
        }
        if ($e.DpiX -le 0 -or $e.DpiY -le 0) { $failures.Add("$($e.Size)/$($e.Step) DPI 无效") }
        if (-not [IO.File]::Exists((Join-Path $shots $e.File))) { $failures.Add("缺少截图 $($e.File)") }
    }
}

$summary = @{
    Run = $run
    ExitCode = $exit
    Passed = ($failures.Count -eq 0)
    Failures = @($failures.ToArray())
    Result = $result
    DiagnosticLog = $(if ([IO.File]::Exists($diag)) { [IO.File]::ReadAllText($diag, [Text.Encoding]::UTF8) } else { '' })
}
[IO.File]::WriteAllText((Join-Path $run 'theme-results.json'), (ConvertTo-Json -InputObject $summary -Depth 8), (New-Object Text.UTF8Encoding($false)))
"WPF theme evidence: $run"
if ($result) {
    $result.Entries | Select-Object Size, Step, Theme, DpiX, LightTextPixels, DarkTextPixels, ResultRetained, Passed | Format-Table -AutoSize
}
"FAILED=$($failures.Count)"
if ($failures.Count -gt 0) { $failures | ForEach-Object { " - $_" }; exit 1 }
