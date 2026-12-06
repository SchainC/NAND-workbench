@echo off
setlocal EnableExtensions
set "WB_APP=%~dp0"
set "WB_PSEXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"

rem 预检（执行策略、MOTW）与主程序合并进同一次 PowerShell 5.1 进程，避免第二次 powershell 冷启动开销。
rem WB_CODE 注入 -Command，约定：不得包含双引号与百分号，否则 cmd 展开会破坏引号配对，故用 [char]34/[char]39/[char]9 代替。
rem WB_CODE 行为：策略为 Restricted 则 exit 2；app 下任一 .ps1 带 Zone.Identifier 则 exit 3；
rem 之后按 Windows argv 规则解析 WB_ARGS（保留空格/引号），形如 -Name 的词元按命名参数透传，其余按单引号字面量透传；
rem 在同一进程内运行 WB_TARGET 指向的脚本，并把脚本的 exit 码（$LASTEXITCODE）或异常（1）作为进程退出码返回。
set "WB_CODE=$ep=Get-ExecutionPolicy; if($ep -eq 'Restricted'){exit 2}; $bad=$false; try{ foreach($f in [IO.Directory]::EnumerateFiles((Join-Path $env:WB_APP 'app'),'*.ps1',[IO.SearchOption]::AllDirectories)){ if(Get-Item -LiteralPath $f -Stream Zone.Identifier -ErrorAction SilentlyContinue){ $bad=$true; break } } }catch{ }; if($bad){exit 3};"
set "WB_CODE=%WB_CODE% $raw=[string]$env:WB_ARGS; $ts=New-Object 'System.Collections.Generic.List[string]'; $sb=New-Object System.Text.StringBuilder; $q=$false; $bs=0; $any=$false; foreach($ch in $raw.ToCharArray()){ if($ch -eq '\'){ $bs=$bs+1; continue }; if($ch -eq [char]34){ if($bs -gt 0){ $n=$bs -shr 1; if($n -gt 0){ [void]$sb.Append('\'*$n) }; if($bs -band 1){ [void]$sb.Append([char]34) } else { $q= -not $q }; $bs=0 } else { $q= -not $q }; $any=$true; continue }; if($bs -gt 0){ [void]$sb.Append('\'*$bs); $bs=0 }; if((-not $q) -and ($ch -eq ' ' -or $ch -eq [char]9)){ if($any -or $sb.Length -gt 0){ [void]$ts.Add($sb.ToString()); [void]$sb.Clear(); $any=$false }; continue }; [void]$sb.Append($ch); $any=$true }; if($bs -gt 0){ [void]$sb.Append('\'*$bs) }; if($any -or $sb.Length -gt 0){ [void]$ts.Add($sb.ToString()) };"
set "WB_CODE=%WB_CODE% $call=New-Object System.Text.StringBuilder; $sep=''; foreach($t in $ts){ [void]$call.Append($sep); $sep=' '; if($t -match '^-{1,2}[A-Za-z][A-Za-z0-9_]*:?$'){ [void]$call.Append($t) } else { [void]$call.Append([string][char]39+$t.Replace([string][char]39,([string][char]39+[string][char]39))+[string][char]39) } }; $ic='& (Join-Path $env:WB_APP $env:WB_TARGET)'; if($call.Length -gt 0){ $ic=$ic+' '+$call.ToString() }; $ic=$ic+'; $wq=[bool]$?; $wl=$LASTEXITCODE'; $rc=0; try{ Invoke-Expression $ic; if(-not $wq){ if($wl -is [int]){$rc=$wl}else{$rc=1} } }catch{ $rc=1 }; exit $rc"

rem 显式 -Legacy 参数直接进入旧版 WinForms，不经过 WPF。
if /I not "%~1"=="-Legacy" goto :wpf
set "WB_LEGACY_ARGS=%*"
set "WB_LEGACY_ARGS=%WB_LEGACY_ARGS:*-Legacy=%"
set "WB_TARGET=app\Workbench.ps1"
set "WB_ARGS=%WB_LEGACY_ARGS%"
set "WB_MODE=legacy"
goto :runps

:wpf
rem 默认入口为 WPF。只有初始化阶段失败（退出码 4）才自动回退一次旧版。
set "WB_TARGET=app\WorkbenchWpf.ps1"
set "WB_ARGS=%*"
set "WB_MODE=wpf"

:runps
rem 单次启动：预检与目标脚本运行在同一 STA 进程内完成；参数经 WB_ARGS 环境变量透传，不经过 cmd 二次展开。
"%WB_PSEXE%" -NoProfile -STA -WindowStyle Hidden -Command "%WB_CODE%"
set "WB_RC=%ERRORLEVEL%"
if "%WB_RC%"=="2" goto :restricted
if "%WB_RC%"=="3" goto :blocked
if "%WB_MODE%"=="wpf" goto :mapwpf
if errorlevel 1 goto :failed
exit /b 0

:mapwpf
if "%WB_RC%"=="0" exit /b 0
if "%WB_RC%"=="5" exit /b 0
if "%WB_RC%"=="4" goto :fallback
goto :failed

:fallback
rem WPF 初始化失败时只尝试一次旧版；旧版仍失败则进入统一错误提示。
set "WB_TARGET=app\Workbench.ps1"
set "WB_ARGS=%*"
set "WB_MODE=legacy"
goto :runps

:restricted
chcp 65001 >nul
echo.
echo   无法启动个人工作台：这台电脑的 PowerShell 执行策略为 Restricted，禁止运行任何脚本。
echo   本工具不会修改或绕过系统策略，请联系 IT 确认是否允许运行本地脚本。
echo.
pause
exit /b 2

:blocked
chcp 65001 >nul
echo.
echo   无法启动个人工作台：app 目录下的 .ps1 文件带有“来自其他计算机”标记，被执行策略拦截。
echo   处理方法：打开 app 文件夹，对每个 .ps1 文件依次 右键 - 属性 - 勾选“解除锁定”- 确定，
echo   然后重新双击本文件。详见《docs\使用说明.md》的“解除锁定”一节。
echo.
pause
exit /b 3

:failed
chcp 65001 >nul
echo.
echo   个人工作台异常退出。如果上方提示无法加载脚本，请参照《docs\使用说明.md》的“解除锁定”一节处理。
echo   提示：如需临时使用旧版界面，可在命令行运行“启动个人工作台.bat -Legacy”。
echo.
pause
exit /b 1
