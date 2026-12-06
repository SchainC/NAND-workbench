@echo off
setlocal EnableExtensions
set "WB_APP=%~dp0"
set "WB_PSEXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"

rem 零子进程预检：在 cmd 内直接递归检查 app 下所有 .ps1 是否带有 Zone.Identifier（MOTW），
rem 避免额外启动一次 powershell.exe；执行策略 Restricted 仅在主启动异常退出时再按需判别。
for /r "%WB_APP%app" %%F in (*.ps1) do (
    (< "%%~fF:Zone.Identifier" ver >nul) 2>nul && goto :blocked
)

rem 显式 -Legacy 参数直接进入旧版 WinForms，不经过 WPF。
if /I not "%~1"=="-Legacy" goto :wpf
set "WB_LEGACY_ARGS=%*"
set "WB_LEGACY_ARGS=%WB_LEGACY_ARGS:*-Legacy=%"
goto :legacy

:wpf
rem 默认入口为 WPF（单次 -File 启动，原生透传参数）。只有初始化阶段失败（退出码 4）才自动回退一次旧版。
"%WB_PSEXE%" -NoProfile -STA -WindowStyle Hidden -File "%WB_APP%app\WorkbenchWpf.ps1" %*
set "WB_RC=%ERRORLEVEL%"
if "%WB_RC%"=="0" exit /b 0
if "%WB_RC%"=="5" exit /b 0
if "%WB_RC%"=="4" goto :fallback
goto :check_policy

:legacy
"%WB_PSEXE%" -NoProfile -STA -WindowStyle Hidden -File "%WB_APP%app\Workbench.ps1" %WB_LEGACY_ARGS%
if errorlevel 1 goto :check_policy
exit /b 0

:fallback
rem WPF 初始化失败时只尝试一次旧版；旧版仍失败则进入统一错误提示。
"%WB_PSEXE%" -NoProfile -STA -WindowStyle Hidden -File "%WB_APP%app\Workbench.ps1" %*
if errorlevel 1 goto :check_policy
exit /b 0

:check_policy
rem 仅在异常退出时查询执行策略，区分 Restricted（退出码 2）与一般异常（退出码 1）。
"%WB_PSEXE%" -NoProfile -Command "if((Get-ExecutionPolicy) -eq 'Restricted'){exit 2}; exit 0" >nul 2>nul
if errorlevel 2 goto :restricted
goto :failed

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
