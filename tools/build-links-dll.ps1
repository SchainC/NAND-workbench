# 使用本机已安装的 Roslyn 或 .NET Framework csc.exe 将 src/Workbench.Links 编译为 .NET Framework 4.8 DLL。
param(
    [string]$Repo = ''
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path) }
$Repo = [IO.Path]::GetFullPath($Repo)

$srcDir = Join-Path $Repo 'src\Workbench.Links'
$outDir = Join-Path $Repo 'app\lib'
$outDll = Join-Path $outDir 'Workbench.Links.dll'
if (-not [IO.Directory]::Exists($srcDir)) { throw "找不到 C# 源码目录：$srcDir" }
$sources = @(Get-ChildItem -LiteralPath $srcDir -Filter '*.cs' -File | Sort-Object Name | ForEach-Object { $_.FullName })
if ($sources.Count -eq 0) { throw "目录中没有 .cs 文件：$srcDir" }

function Find-CscCompiler {
    $candidates = New-Object System.Collections.Generic.List[string]
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if ([IO.File]::Exists($vswhere)) {
        $installs = @(& $vswhere -all -products * -property installationPath 2>$null)
        foreach ($inst in $installs) {
            if ($inst) {
                [void]$candidates.Add((Join-Path $inst 'MSBuild\Current\Bin\Roslyn\csc.exe'))
            }
        }
    }
    [void]$candidates.Add('C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe')
    [void]$candidates.Add('C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe')
    [void]$candidates.Add('C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe')
    foreach ($p in $candidates) {
        if ($p -and [IO.File]::Exists($p)) { return $p }
    }
    throw '未找到可用的 csc.exe 编译器（请确认 .NET Framework 4.x 或 VS Build Tools 已安装）。'
}

$csc = Find-CscCompiler
$fxDir = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
if (-not [IO.Directory]::Exists($fxDir)) { $fxDir = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319' }
$refs = @(
    (Join-Path $fxDir 'mscorlib.dll'),
    (Join-Path $fxDir 'System.dll'),
    (Join-Path $fxDir 'System.Core.dll'),
    (Join-Path $fxDir 'System.Web.Extensions.dll')
)
foreach ($r in $refs) {
    if (-not [IO.File]::Exists($r)) { throw "缺少 .NET Framework 引用程序集：$r" }
}

[void][IO.Directory]::CreateDirectory($outDir)
$isRoslyn = ($csc -like '*\Roslyn\csc.exe')
$argsList = New-Object System.Collections.Generic.List[string]
[void]$argsList.Add('-nologo')
[void]$argsList.Add('-target:library')
[void]$argsList.Add('-optimize+')
[void]$argsList.Add('-utf8output')
[void]$argsList.Add('-nostdlib+')
if ($isRoslyn) { [void]$argsList.Add('-langversion:7.3') }
[void]$argsList.Add("-out:$outDll")
foreach ($r in $refs) { [void]$argsList.Add("-reference:$r") }
foreach ($s in $sources) { [void]$argsList.Add($s) }

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $csc
$psi.Arguments = (($argsList | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' ')
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$utf8 = New-Object System.Text.UTF8Encoding($false)
$psi.StandardOutputEncoding = $utf8
$psi.StandardErrorEncoding = $utf8

$proc = [System.Diagnostics.Process]::Start($psi)
$stdout = $proc.StandardOutput.ReadToEnd()
$stderr = $proc.StandardError.ReadToEnd()
$proc.WaitForExit()

if ($proc.ExitCode -ne 0) {
    throw "编译 Workbench.Links.dll 失败（退出码 $($proc.ExitCode)）：`r`n$stdout`r`n$stderr"
}
if (-not [IO.File]::Exists($outDll)) { throw "编译结束但未生成目标 DLL：$outDll" }
Write-Output ("Built DLL: " + $outDll + " via " + $csc)
