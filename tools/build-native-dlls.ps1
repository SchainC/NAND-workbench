# 统一 C# 原生 DLL 构建脚本：强制使用 Roslyn csc.exe（.NET Framework 4.8 目标，禁止回退旧 csc.exe）。
param(
    [string]$Repo = '',
    [ValidateSet('Links', 'UsageSqlite', 'Runtime', 'UsedBlocks', 'Schedule')]
    [string[]]$Targets = @('Links')
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path) }
$Repo = [IO.Path]::GetFullPath($Repo)
$utf8 = New-Object System.Text.UTF8Encoding($false)

function Invoke-ExternalCapture {
    param(
        [string]$FilePath,
        [string]$Arguments
    )
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.Arguments = $Arguments
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = $utf8
    $psi.StandardErrorEncoding = $utf8

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    try {
        [void]$proc.Start()
        $proc.StandardInput.Close()
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()
        return [pscustomobject]@{
            ExitCode = $proc.ExitCode
            StdOut = $stdoutTask.GetAwaiter().GetResult()
            StdErr = $stderrTask.GetAwaiter().GetResult()
        }
    } finally {
        $proc.Dispose()
    }
}

function Find-RoslynCsc {
    $candidates = New-Object System.Collections.Generic.List[string]
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if ([IO.File]::Exists($vswhere)) {
        $res = Invoke-ExternalCapture -FilePath $vswhere -Arguments '-utf8 -all -products * -property installationPath'
        if ($res.ExitCode -eq 0 -and $res.StdOut) {
            foreach ($line in ($res.StdOut -split "`r?`n")) {
                $inst = $line.Trim()
                if ($inst) { [void]$candidates.Add((Join-Path $inst 'MSBuild\Current\Bin\Roslyn\csc.exe')) }
            }
        }
        $findRes = Invoke-ExternalCapture -FilePath $vswhere -Arguments '-utf8 -all -products * -find MSBuild\Current\Bin\Roslyn\csc.exe'
        if ($findRes.ExitCode -eq 0 -and $findRes.StdOut) {
            foreach ($line in ($findRes.StdOut -split "`r?`n")) {
                $p = $line.Trim()
                if ($p) { [void]$candidates.Add($p) }
            }
        }
    }

    foreach ($root in @('C:\Program Files (x86)', 'C:\Program Files')) {
        [void]$candidates.Add((Join-Path $root 'Microsoft Visual Studio\18\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'))
        foreach ($year in @('2022', '2019')) {
            foreach ($edition in @('BuildTools', 'Community', 'Professional', 'Enterprise')) {
                [void]$candidates.Add((Join-Path $root ("Microsoft Visual Studio\{0}\{1}\MSBuild\Current\Bin\Roslyn\csc.exe" -f $year, $edition)))
            }
        }
    }

    foreach ($p in $candidates) {
        if ($p -and ($p -match '[\\/]Roslyn[\\/]csc\.exe$') -and [IO.File]::Exists($p)) {
            return [IO.Path]::GetFullPath($p)
        }
    }

    throw '未找到 Roslyn csc.exe 编译器（已检查 vswhere 与 Visual Studio BuildTools 常见路径）。严禁回退到 C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe 或 Framework\v4.0.30319\csc.exe，请安装 Visual Studio Build Tools。'
}

$csc = Find-RoslynCsc
$verRes = Invoke-ExternalCapture -FilePath $csc -Arguments '-version'
$cscVersion = if ($verRes.ExitCode -eq 0) { ($verRes.StdOut.Trim()) } else { 'unknown' }

$fxDir = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
if (-not [IO.File]::Exists((Join-Path $fxDir 'mscorlib.dll'))) {
    $fxDir = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319'
}
$refs = @(
    (Join-Path $fxDir 'mscorlib.dll'),
    (Join-Path $fxDir 'System.dll'),
    (Join-Path $fxDir 'System.Core.dll')
)
foreach ($r in $refs) {
    if (-not [IO.File]::Exists($r)) { throw "缺少 .NET Framework 引用程序集：$r" }
}

$outDir = Join-Path $Repo 'app\lib'
$uniqueTargets = @($Targets | Select-Object -Unique)
foreach ($target in $uniqueTargets) {
    $sources = @()
    $outDll = ''
    switch ($target) {
        'Links' {
            $srcDir = Join-Path $Repo 'src\Workbench.Links'
            if (-not [IO.Directory]::Exists($srcDir)) { throw "找不到 C# 源码目录：$srcDir" }
            $sources = @(Get-ChildItem -LiteralPath $srcDir -Filter '*.cs' -File | Sort-Object Name | ForEach-Object { $_.FullName })
            if ($sources.Count -eq 0) { throw "目录中没有 .cs 文件：$srcDir" }
            $outDll = Join-Path $outDir 'Workbench.Links.dll'
        }
        'UsageSqlite' {
            $srcFile = Join-Path $Repo 'app\UsageSqlite.cs'
            if (-not [IO.File]::Exists($srcFile)) { throw "找不到 UsageSqlite 源文件：$srcFile" }
            $sources = @($srcFile)
            $outDll = Join-Path $outDir 'Workbench.UsageSqlite.dll'
        }
        'Runtime' {
            $srcDir = Join-Path $Repo 'src\Workbench.Runtime'
            if (-not [IO.Directory]::Exists($srcDir)) { throw "显式请求编译 Runtime 目标失败：源码目录不存在（$srcDir）。请先完成对应批次源码实现。" }
            $sources = @(Get-ChildItem -LiteralPath $srcDir -Filter '*.cs' -File | Sort-Object Name | ForEach-Object { $_.FullName })
            if ($sources.Count -eq 0) { throw "显式请求编译 Runtime 目标失败：目录中没有 .cs 文件（$srcDir）。" }
            $outDll = Join-Path $outDir 'Workbench.Runtime.dll'
        }
        { $_ -in @('UsedBlocks', 'Schedule') } {
            $srcDir = Join-Path $Repo "src\Workbench.$target"
            if (-not [IO.Directory]::Exists($srcDir)) { throw "找不到 $target 源码目录：$srcDir" }
            $sources = @(Get-ChildItem -LiteralPath $srcDir -Filter '*.cs' -File | Sort-Object Name | ForEach-Object { $_.FullName })
            if ($sources.Count -eq 0) { throw "目录中没有 .cs 文件：$srcDir" }
            $outDll = Join-Path $outDir "Workbench.$target.dll"
        }
    }

    [void][IO.Directory]::CreateDirectory($outDir)
    $argsList = New-Object System.Collections.Generic.List[string]
    foreach ($a in @('-nologo', '-target:library', '-optimize+', '-utf8output', '-codepage:65001', '-nostdlib+', '-langversion:7.3')) {
        [void]$argsList.Add($a)
    }
    [void]$argsList.Add("-out:$outDll")
    foreach ($r in $refs) { [void]$argsList.Add("-reference:$r") }
    if ($target -eq 'Runtime') {
        # WbFastSessionParser.StopAndDispose 负责在工作线程中停止 PowerShell 扫描。
        [void]$argsList.Add("-reference:$([System.Management.Automation.PowerShell].Assembly.Location)")
    }
    if ($target -eq 'Schedule') {
        foreach ($extra in @('System.Xml.dll', 'System.Xml.Linq.dll', 'System.IO.Compression.dll', 'System.IO.Compression.FileSystem.dll',
                'System.Runtime.Serialization.dll', 'System.Xaml.dll', 'WPF\WindowsBase.dll', 'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll')) {
            [void]$argsList.Add("-reference:$(Join-Path $fxDir $extra)")
        }
    }
    if ($target -eq 'UsedBlocks') {
        foreach ($extra in @('System.Xml.dll', 'System.IO.Compression.dll', 'System.IO.Compression.FileSystem.dll', 'System.Numerics.dll')) {
            [void]$argsList.Add("-reference:$(Join-Path $fxDir $extra)")
        }
    }
    foreach ($s in $sources) { [void]$argsList.Add($s) }

    $quotedArgs = @($argsList | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } })
    $result = Invoke-ExternalCapture -FilePath $csc -Arguments ($quotedArgs -join ' ')
    if ($result.ExitCode -ne 0) {
        throw "编译目标 $target ($outDll) 失败（Roslyn 退出码 $($result.ExitCode)）：`r`n$($result.StdOut)`r`n$($result.StdErr)"
    }
    if (-not [IO.File]::Exists($outDll)) { throw "编译结束但未生成目标 DLL：$outDll" }

    $compilerBanner = if ($result.StdOut -and $result.StdOut.Trim()) { $result.StdOut.Trim() } else { 'Roslyn csc 编译成功（无额外警告输出）' }
    Write-Output ("Built DLL: {0} via {1} (Roslyn {2}) [{3}]" -f $outDll, $csc, $cscVersion, $compilerBanner)
}
