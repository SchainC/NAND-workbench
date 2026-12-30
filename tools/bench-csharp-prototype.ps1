# .NET 10 前置部署原型 ABBA 性能与单实例验证脚本（只读隔离，严禁触碰仓库 data\）
param(
    [string]$ExePath = '',
    [string]$DotnetRoot = 'F:\dotnet',
    [switch]$UseDotnetHost
)
$ErrorActionPreference = 'Stop'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$repoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)

if (-not $ExePath) {
    if ($UseDotnetHost) {
        $ExePath = Join-Path $repoRoot 'dist\prototype\framework-dependent\Workbench.Desktop.dll'
    } else {
        $ExePath = Join-Path $repoRoot 'dist\prototype\self-contained\Workbench.Desktop.exe'
    }
}
$ExePath = [IO.Path]::GetFullPath($ExePath)
if (-not [IO.File]::Exists($ExePath)) {
    throw "找不到原型目标文件：$ExePath"
}

$hostFile = $ExePath
$argPrefix = ''
if ($UseDotnetHost -or $ExePath.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) {
    $dotnetExe = if ($DotnetRoot) { Join-Path $DotnetRoot 'dotnet.exe' } else { 'dotnet.exe' }
    if (-not [IO.File]::Exists($dotnetExe)) { throw "找不到 dotnet.exe：$dotnetExe" }
    $hostFile = $dotnetExe
    $argPrefix = ('"{0}" ' -f $ExePath)
}

$runDir = Join-Path $env:TEMP ('wb-cs-proto-bench-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($runDir)

function Invoke-PrototypeOnce {
    param(
        [string]$RenderMode,
        [string]$StateDir,
        [string]$BenchOutPath
    )
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $hostFile
    $psi.Arguments = ('{0}--render-mode {1} --state-dir "{2}" --bench-out "{3}"' -f $argPrefix, $RenderMode, $StateDir, $BenchOutPath)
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

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    try {
        [void]$proc.Start()
        $proc.StandardInput.Close()
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit(30000)) {
            try { $proc.Kill() } catch { }
            throw "原型进程超时未退出（Mode=$RenderMode）"
        }
        $stdout = $stdoutTask.GetAwaiter().GetResult()
        $stderr = $stderrTask.GetAwaiter().GetResult()
        if ($proc.ExitCode -ne 0) {
            throw ("原型进程退出码异常：{0} | StdOut={1} | StdErr={2}" -f $proc.ExitCode, $stdout, $stderr)
        }
        if (-not [IO.File]::Exists($BenchOutPath)) {
            throw "未生成基准 JSON：$BenchOutPath"
        }
        return ([IO.File]::ReadAllText($BenchOutPath, [Text.Encoding]::UTF8) | ConvertFrom-Json)
    } finally {
        $proc.Dispose()
    }
}

try {
    $modes = @('SoftwareOnly', 'Default', 'Default', 'SoftwareOnly')
    $reports = @()
    Write-Host ("正在对原型执行 ABBA 4 轮验证：{0} {1}" -f $hostFile, $argPrefix)
    for ($i = 0; $i -lt $modes.Count; $i++) {
        $mode = $modes[$i]
        $st = Join-Path $runDir ("state-$($i + 1)")
        $outJson = Join-Path $runDir ("run-$($i + 1)-$mode.json")
        Write-Host ("  [{0}/4] {1} ..." -f ($i + 1), $mode)
        $rep = Invoke-PrototypeOnce -RenderMode $mode -StateDir $st -BenchOutPath $outJson
        $reports += $rep
    }

    # 单实例重复启动返回退出码 5 与锁释放验证
    $dupState = Join-Path $runDir 'state-single-instance'
    $psi1 = New-Object System.Diagnostics.ProcessStartInfo
    $psi1.FileName = $hostFile
    $psi1.Arguments = ('{0}--render-mode SoftwareOnly --state-dir "{1}" --auto-close-ms 2200' -f $argPrefix, $dupState)
    $psi1.UseShellExecute = $false
    $psi1.CreateNoWindow = $true
    if ($DotnetRoot -and [IO.Directory]::Exists($DotnetRoot)) { $psi1.EnvironmentVariables['DOTNET_ROOT'] = $DotnetRoot }

    $p1 = New-Object System.Diagnostics.Process
    $p1.StartInfo = $psi1
    $dupExit = -1
    $p1Exit = -1
    $p1Id = -1
    try {
        [void]$p1.Start()
        $p1Id = $p1.Id
        $lockFile = Join-Path $dupState '.workbench.lock'
        $deadline = [datetime]::UtcNow.AddSeconds(10)
        while (-not [IO.File]::Exists($lockFile) -and [datetime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 50
        }
        Start-Sleep -Milliseconds 150

        $psi2 = New-Object System.Diagnostics.ProcessStartInfo
        $psi2.FileName = $hostFile
        $psi2.Arguments = ('{0}--render-mode SoftwareOnly --state-dir "{1}"' -f $argPrefix, $dupState)
        $psi2.UseShellExecute = $false
        $psi2.CreateNoWindow = $true
        if ($DotnetRoot -and [IO.Directory]::Exists($DotnetRoot)) { $psi2.EnvironmentVariables['DOTNET_ROOT'] = $DotnetRoot }
        $p2 = New-Object System.Diagnostics.Process
        $p2.StartInfo = $psi2
        try {
            [void]$p2.Start()
            if (-not $p2.WaitForExit(10000)) {
                try { $p2.Kill() } catch { }
                throw '重复启动实例未在 10 秒内退出'
            }
            $dupExit = $p2.ExitCode
        } finally { $p2.Dispose() }

        if (-not $p1.WaitForExit(15000)) {
            try { $p1.Kill() } catch { }
            throw '首个原型实例未在预期时间内退出'
        }
        $p1Exit = $p1.ExitCode
    } finally { $p1.Dispose() }

    Start-Sleep -Milliseconds 200
    $lockReleased = -not [IO.File]::Exists((Join-Path $dupState '.workbench.lock'))
    $stillRunning = $false
    try { $null = Get-Process -Id $p1Id -ErrorAction Stop; $stillRunning = $true } catch { $stillRunning = $false }

    Write-Host ''
    Write-Host '==================== .NET 10 原型 ABBA 结果 ===================='
    $first = $reports[0]
    Write-Host ("环境  : {0} | .NET {1} | DPI {2} | Tier {3} | RDP={4}" -f $first.OsVersion, $first.DotNetVersion, $first.DpiScale, $first.WpfRenderTier, $first.IsRemoteSession)
    Write-Host ("字体  : Medium={0} [{1}] | Regular={2} [{3}]" -f $first.FontMediumVerified, $first.FontMediumFamily, $first.FontRegularVerified, $first.FontRegularFamily)
    Write-Host ("托盘  : TrayInitialized={0} | LeakFree={1} ({2})" -f $first.TrayInitialized, $first.RenderingLeakFree, $first.RenderingLeakCounts)
    Write-Host ("单实例: DuplicateExitCode={0} (期望 5) | PrimaryExit={1} | LockReleased={2} | Lingering={3}" -f $dupExit, $p1Exit, $lockReleased, $stillRunning)
    Write-Host ''
    Write-Host ("{0,-4} {1,-13} {2,8} {3,8} {4,8} {5,9} {6,12} {7,13} {8,6} {9,5}" -f 'Run', 'Mode', 'AppInit', 'BAML', 'Frame1', 'TotalMs', 'Theme P50/95', 'Filter P50/95', 'Rows', 'Pass')
    Write-Host ('-' * 98)
    for ($i = 0; $i -lt $reports.Count; $i++) {
        $r = $reports[$i]
        Write-Host ("{0,-4} {1,-13} {2,8:N1} {3,8:N1} {4,8:N1} {5,9:N1} {6,12} {7,13} {8,6} {9,5}" -f `
            ($i + 1), $r.RenderMode, $r.AppInitMs, $r.MainWindowBamlMs, $r.FirstFrameMs, $r.TotalStartupMs, `
            ("{0:N1}/{1:N1}" -f $r.ThemeSwitchMs.P50, $r.ThemeSwitchMs.P95), `
            ("{0:N1}/{1:N1}" -f $r.FilterSwitchMs.P50, $r.FilterSwitchMs.P95), `
            $r.RealizedDataGridRows, $r.Passed)
    }

    $allPassed = ($dupExit -eq 5) -and ($p1Exit -eq 0) -and $lockReleased -and (-not $stillRunning)
    foreach ($r in $reports) {
        if (-not $r.Passed) { $allPassed = $false }
    }
    Write-Host ("OVERALL_PASSED={0}" -f $allPassed)
    if (-not $allPassed) { exit 1 }
} finally {
    Remove-Item -LiteralPath $runDir -Recurse -Force -ErrorAction SilentlyContinue
}