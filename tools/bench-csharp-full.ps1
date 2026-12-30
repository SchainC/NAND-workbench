# 全量 5 场景量化性能基准脚本（隔离 %TEMP%，严禁触碰仓库 data\）
param(
    [string]$Configuration = 'Release',
    [string]$DotnetRoot = 'F:\dotnet',
    [string]$NugetPackages = 'F:\nuget\packages',
    [string]$OutputJson = '',
    [switch]$StrictBudgets,
    [switch]$NoBuild
)
$ErrorActionPreference = 'Stop'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$repoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$slnPath = Join-Path $repoRoot 'PersonalWorkbench.sln'
$dotnetExe = if ($DotnetRoot) { Join-Path $DotnetRoot 'dotnet.exe' } else { 'dotnet.exe' }

if (-not [IO.File]::Exists($dotnetExe)) {
    throw "找不到 dotnet.exe：$dotnetExe"
}
if (-not [IO.File]::Exists($slnPath)) {
    throw "找不到解决方案文件：$slnPath"
}

$tempRunDir = Join-Path $env:TEMP ('wb-m5-bench-script-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($tempRunDir)
$outPath = if ($OutputJson) { [IO.Path]::GetFullPath($OutputJson) } else { Join-Path $tempRunDir 'full-bench-report.json' }
$outParent = Split-Path -Parent $outPath
if ($outParent -and -not [IO.Directory]::Exists($outParent)) {
    [void][IO.Directory]::CreateDirectory($outParent)
}

function Invoke-DotnetTestCapture {
    param(
        [string]$Arguments,
        [string]$BenchOut,
        [string]$BenchStrict
    )
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $dotnetExe
    $psi.Arguments = $Arguments
    $psi.WorkingDirectory = $repoRoot
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = $utf8NoBom
    $psi.StandardErrorEncoding = $utf8NoBom

    if ($DotnetRoot -and [IO.Directory]::Exists($DotnetRoot)) {
        $psi.EnvironmentVariables['DOTNET_ROOT'] = $DotnetRoot
    }
    if ($NugetPackages -and [IO.Directory]::Exists($NugetPackages)) {
        $psi.EnvironmentVariables['NUGET_PACKAGES'] = $NugetPackages
    }
    $psi.EnvironmentVariables['WB_FULL_BENCH_OUT'] = $BenchOut
    $psi.EnvironmentVariables['WB_FULL_BENCH_STRICT'] = $BenchStrict

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    try {
        [void]$proc.Start()
        $proc.StandardInput.Close()
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit(180000)) {
            try { $proc.Kill() } catch { }
            throw '基准测试进程超时（>180s）'
        }
        $stdout = $stdoutTask.GetAwaiter().GetResult()
        $stderr = $stderrTask.GetAwaiter().GetResult()
        return @{
            ExitCode = $proc.ExitCode
            StdOut = $stdout
            StdErr = $stderr
        }
    } finally {
        $proc.Dispose()
    }
}

$exitCode = 0
try {
    $strictFlag = if ($StrictBudgets) { '1' } else { '0' }
    $buildFlag = if ($NoBuild) { '--no-build ' } else { '--no-restore ' }
    $argsLine = ('test "{0}" -c {1} {2}--filter "FullyQualifiedName~FullBenchmark_RunAndExportJson" --logger "console;verbosity=normal"' -f $slnPath, $Configuration, $buildFlag)

    Write-Host ("正在运行 5 场景量化基准：{0} {1}" -f $dotnetExe, $argsLine)
    $res = Invoke-DotnetTestCapture -Arguments $argsLine -BenchOut $outPath -BenchStrict $strictFlag

    if (-not [IO.File]::Exists($outPath)) {
        Write-Host $res.StdOut
        if ($res.StdErr) { Write-Host $res.StdErr }
        throw ("未生成基准报告 JSON（ExitCode={0}）：{1}" -f $res.ExitCode, $outPath)
    }

    $report = [IO.File]::ReadAllText($outPath, [Text.Encoding]::UTF8) | ConvertFrom-Json

    Write-Host ''
    Write-Host '==================== 全量 5 场景量化性能基准 ===================='
    Write-Host ("环境  : {0} | .NET {1} | DPI {2} | RenderMode={3} | Tier={4} | RDP={5}" -f `
        $report.OsVersion, $report.DotNetVersion, $report.DpiScale, $report.RenderMode, $report.WpfRenderTier, $report.IsRemoteSession)
    Write-Host ("状态  : {0} | LoadedPages={1} | Tasks={2} | Links={3} | RealizedTodoRows={4}" -f `
        $report.StateDirMode, $report.LoadedPageCount, $report.TodoSeedCount, $report.LinkSeedCount, $report.RealizedTodoDataGridRows)
    Write-Host ''
    Write-Host ("{0,-34} {1,7} {2,9} {3,9} {4,9} {5,9} {6,7} {7,6}" -f `
        'Scenario', 'Samples', 'P50(ms)', 'P95(ms)', 'Max(ms)', 'Budget', 'Checks', 'Pass')
    Write-Host ('-' * 96)

    foreach ($s in $report.Scenarios) {
        $checksOk = [bool]$s.ChecksPassed
        $passOk = [bool]$s.Passed
        Write-Host ("{0,-34} {1,7} {2,9:N2} {3,9:N2} {4,9:N2} {5,9:N1} {6,7} {7,6}" -f `
            $s.ScenarioName, $s.SampleCount, [double]$s.P50Ms, [double]$s.P95Ms, [double]$s.MaxMs, [double]$s.BudgetMs, $checksOk, $passOk)
    }
    Write-Host ('-' * 96)

    foreach ($s in $report.Scenarios) {
        if ($s.Notes) {
            foreach ($note in $s.Notes) {
                Write-Host ("  [{0}] {1}" -f $s.ScenarioName, $note)
            }
        }
    }

    if ($report.Errors -and $report.Errors.Count -gt 0) {
        Write-Host '错误明细：'
        foreach ($err in $report.Errors) {
            Write-Host ("  - {0}" -f $err)
        }
    }

    if ($res.ExitCode -ne 0) {
        Write-Host ''
        Write-Host '--- dotnet test 输出 ---'
        Write-Host $res.StdOut
        if ($res.StdErr) { Write-Host $res.StdErr }
        $exitCode = $res.ExitCode
    }

    $fullPassed = [bool]$report.Passed
    Write-Host ("FULL_BENCH_PASSED={0}" -f $fullPassed)
    if ($StrictBudgets -and -not $fullPassed -and $exitCode -eq 0) {
        $exitCode = 1
    }
} finally {
    Remove-Item -LiteralPath $tempRunDir -Recurse -Force -ErrorAction SilentlyContinue
}

if ($exitCode -ne 0) { exit $exitCode }
