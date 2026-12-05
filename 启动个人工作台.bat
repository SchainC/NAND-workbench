@echo off
setlocal EnableExtensions
set "WB_APP=%~dp0"
set "WB_PSEXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"

rem Pre-check without running any script file: execution policy and Mark-of-the-Web on the app scripts.
"%WB_PSEXE%" -NoProfile -Command "$p=Get-ExecutionPolicy; if($p -eq 'Restricted'){exit 2}; $b=@(Get-ChildItem -LiteralPath (Join-Path $env:WB_APP 'app') -Filter *.ps1 | Where-Object { (Get-Content -LiteralPath $_.FullName -Stream Zone.Identifier -ErrorAction SilentlyContinue) -ne $null }); if($b.Count -gt 0){exit 3}; exit 0"
if errorlevel 3 goto :blocked
if errorlevel 2 goto :restricted

rem 显式 -Legacy 参数直接进入旧版 WinForms，不经过 WPF。
if /I not "%~1"=="-Legacy" goto :wpf
set "WB_LEGACY_ARGS=%*"
set "WB_LEGACY_ARGS=%WB_LEGACY_ARGS:*-Legacy=%"
goto :legacy

:wpf
rem 默认入口为 WPF。只有初始化阶段失败（退出码 4）才自动回退一次旧版。
"%WB_PSEXE%" -NoProfile -STA -WindowStyle Hidden -File "%WB_APP%app\WorkbenchWpf.ps1" %*
set "WB_RC=%ERRORLEVEL%"
if "%WB_RC%"=="0" exit /b 0
if "%WB_RC%"=="5" exit /b 0
if "%WB_RC%"=="4" goto :fallback
goto :failed

:legacy
"%WB_PSEXE%" -NoProfile -STA -WindowStyle Hidden -File "%WB_APP%app\Workbench.ps1" %WB_LEGACY_ARGS%
if errorlevel 1 goto :failed
exit /b 0

:fallback
rem WPF 初始化失败时只尝试一次旧版；旧版仍失败则进入统一错误提示。
"%WB_PSEXE%" -NoProfile -STA -WindowStyle Hidden -File "%WB_APP%app\Workbench.ps1" %*
if errorlevel 1 goto :failed
exit /b 0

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
