param(
    [string]$Repo = '',
    [string]$TempRoot = (Join-Path $env:TEMP 'wb-wpf-bat')
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }
$repoFull = [IO.Path]::GetFullPath($Repo).TrimEnd('\', '/')
$tempFull = [IO.Path]::GetFullPath($TempRoot).TrimEnd('\', '/')
if ($tempFull.Equals($repoFull, [StringComparison]::OrdinalIgnoreCase) -or $tempFull.StartsWith($repoFull + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw "TempRoot 不能位于仓库目录内部，否则会触发递归自嵌套复制：$tempFull"
}
$seed = Join-Path $Repo 'tests\wpf\seed.ps1'
$run = Join-Path $TempRoot ('run-' + [datetime]::Now.ToString('yyyyMMdd-HHmmss'))
[void][IO.Directory]::CreateDirectory($run)
$rows = @()

function New-RepoCopy([string]$Destination) {
    $destFull = [IO.Path]::GetFullPath($Destination).TrimEnd('\', '/')
    if ($destFull.Equals($repoFull, [StringComparison]::OrdinalIgnoreCase) -or $destFull.StartsWith($repoFull + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Destination 不能位于仓库目录内部：$destFull"
    }
    Remove-Item -Recurse -Force $Destination -ErrorAction SilentlyContinue
    [void][IO.Directory]::CreateDirectory($Destination)
    $exclude = @('.git', 'data', 'tests')
    $items = Get-ChildItem -LiteralPath $Repo -Force | Where-Object { $_.Name -notin $exclude }
    foreach ($item in $items) { Copy-Item -LiteralPath $item.FullName -Destination $Destination -Recurse -Force }
    return $Destination
}
# Run a BAT through cmd.exe and capture stdout+stderr as UTF-8 bytes. The BAT prints UTF-8 (chcp 65001), so the
# capture must not depend on the console code page or on PowerShell's *> redirection (see AGENTS.md).
function Invoke-BatCapture([string]$BatPath, [string[]]$BatArgs = @()) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $env:ComSpec
    $psi.Arguments = '/d /c ""' + $BatPath + '" ' + (@($BatArgs) -join ' ') + '"'
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    $psi.StandardOutputEncoding = $utf8
    $psi.StandardErrorEncoding = $utf8
    $proc = [System.Diagnostics.Process]::Start($psi)
    $proc.StandardInput.Close()
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    $errTask = $proc.StandardError.ReadToEndAsync()
    $proc.WaitForExit()
    return [pscustomobject]@{ ExitCode = $proc.ExitCode; Output = ($outTask.Result + $errTask.Result) }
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
    $cap = Invoke-BatCapture $bat (@($BatArgs) + @('-AutoCloseSeconds', '2', '-MarkerPath', ('"' + $marker + '"')))
    [IO.File]::WriteAllText((Join-Path $dir 'stdout.log'), $cap.Output, (New-Object Text.UTF8Encoding($false)))
    $exit = $cap.ExitCode
    $fail = New-Object System.Collections.Generic.List[string]
    if ($exit -ne 0) { $fail.Add("退出码 $exit") }
    $m = $null
    if (-not [IO.File]::Exists($marker)) { $fail.Add('缺少 marker.json') }
    else { try { $m = [IO.File]::ReadAllText($marker, [Text.Encoding]::UTF8) | ConvertFrom-Json } catch { $fail.Add('marker JSON 无法解析') } }
    if ($m) {
        if ([string]$m.Page -ne $ExpectedPage) { $fail.Add("Page=$($m.Page) != $ExpectedPage") }
        if ($m.Pages -ne 10) { $fail.Add("Pages=$($m.Pages)") }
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
    $legacyCap = Invoke-BatCapture (Join-Path $mainCopy '启动个人工作台.bat') @('-Legacy')
    [IO.File]::WriteAllText($legacyOutput, $legacyCap.Output, (New-Object Text.UTF8Encoding($false)))
    $legacyExit = $legacyCap.ExitCode
    $legacyText = $legacyCap.Output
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
    $brokenCap = Invoke-BatCapture $brokenBat @('-AutoCloseSeconds', '2')
    [IO.File]::WriteAllText($brokenOutput, $brokenCap.Output, (New-Object Text.UTF8Encoding($false)))
    $brokenExit = $brokenCap.ExitCode
    $brokenText = $brokenCap.Output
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
