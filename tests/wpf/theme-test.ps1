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

    $zr = $result.ZeroRebuild
    if ($null -eq $zr) { $failures.Add('缺少 ZeroRebuild 结果') }
    else {
        if (-not $zr.Passed) { $failures.Add('切主题零业务重建断言失败') }
        if ([int]$zr.TotalFunctionCalls -ne 0) { $failures.Add("切主题触发了 $($zr.TotalFunctionCalls) 次业务刷新") }
        if ([int]$zr.GetBrushCalls -ne 0) { $failures.Add("切主题调用了 $($zr.GetBrushCalls) 次 Get-Brush") }
        foreach ($fn in @('Update-Overview', 'Update-Todo', 'Update-Settings', 'Update-NandView', 'Update-Bake', 'Update-WbLinksView')) {
            if ([int]$zr.FunctionCallCounts.$fn -ne 0) { $failures.Add("切主题调用了 $fn $($zr.FunctionCallCounts.$fn) 次") }
        }
        if (-not $zr.ReferencesUnchanged) { $failures.Add('切主题前后 ItemsSource 引用发生变化') }
        if ([int]$zr.TotalCollectionChanged -ne 0) { $failures.Add("切主题触发 CollectionChanged 共 $($zr.TotalCollectionChanged) 次") }
        foreach ($gk in @('OverviewGrid', 'OverviewTestGrid', 'TodoGrid', 'NandStageGrid', 'LinksColumnsHost')) {
            if ([int]$zr.CollectionChangedCounts.$gk -ne 0) { $failures.Add("$gk CollectionChanged = $($zr.CollectionChangedCounts.$gk)") }
        }
    }

    $vc = $result.VisualColors
    if ($null -eq $vc) { $failures.Add('缺少 VisualColors 结果') }
    else {
        if (-not $vc.Passed -or [int]$vc.FailedCount -ne 0) { $failures.Add("语义实色断言失败 $($vc.FailedCount)/$($vc.Total)：" + (@($vc.ExtraChecks) -join ' | ')) }
        if ([int]$vc.Total -lt 100) { $failures.Add("语义实色断言数量过少：$($vc.Total)") }
        if (-not $vc.LightEqualsLightAfter) { $failures.Add('Light -> Dark -> Light 后实色未精确回到 Light') }
        if (-not $vc.ThemeChangeObserved) { $failures.Add('切主题未观察到实色随主题变化') }
        if (@($vc.NandStatusCodesCovered).Count -eq 0) { $failures.Add('NAND 状态列未覆盖任何 StatusCode') }
    }

    $es = $result.ExtraSurfaces
    if ($null -eq $es) { $failures.Add('缺少 ExtraSurfaces 结果') }
    elseif (-not $es.Passed -or [int]$es.FailedCount -ne 0 -or [int]$es.CheckedSteps -ne 3) {
        $failures.Add("子窗口/ContextMenu/Popup 主题实色断言失败：Failed=$($es.FailedCount) Steps=$($es.CheckedSteps)")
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
    if ($result.ZeroRebuild) {
        "ZeroRebuild: TotalFunctionCalls=$($result.ZeroRebuild.TotalFunctionCalls) GetBrushCalls=$($result.ZeroRebuild.GetBrushCalls) ReferencesUnchanged=$($result.ZeroRebuild.ReferencesUnchanged) TotalCollectionChanged=$($result.ZeroRebuild.TotalCollectionChanged) Passed=$($result.ZeroRebuild.Passed)"
    }
    if ($result.VisualColors) {
        "VisualColors: PassedCount=$($result.VisualColors.PassedCount)/$($result.VisualColors.Total) ColorChangingSamples=$($result.VisualColors.ColorChangingSamples) NandStatusCodes=$(@($result.VisualColors.NandStatusCodesCovered) -join ',') Passed=$($result.VisualColors.Passed)"
    }
    if ($result.ExtraSurfaces) {
        "ExtraSurfaces: CheckedSteps=$($result.ExtraSurfaces.CheckedSteps) FailedCount=$($result.ExtraSurfaces.FailedCount) Passed=$($result.ExtraSurfaces.Passed)"
    }
}
"FAILED=$($failures.Count)"
if ($failures.Count -gt 0) { $failures | ForEach-Object { " - $_" }; exit 1 }
