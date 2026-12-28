# 将 src/Workbench.Links 编译为 .NET Framework 4.8 DLL（统一委托 build-native-dlls.ps1，强制 Roslyn，禁止旧 csc 回退）。
param(
    [string]$Repo = ''
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path) }
$buildScript = Join-Path $PSScriptRoot 'build-native-dlls.ps1'
if (-not [IO.File]::Exists($buildScript)) { throw "找不到统一构建脚本：$buildScript" }
& $buildScript -Repo $Repo -Targets Links
