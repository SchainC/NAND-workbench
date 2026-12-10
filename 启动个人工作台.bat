@echo off
setlocal EnableExtensions
set "WB_APP=%~dp0"
set "WB_PSEXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"

rem 零子进程预检：在 cmd 内直接递归检查 app 下所有 .ps1 是否带有 Zone.Identifier（MOTW），
rem 避免额外启动一次 powershell.exe；执行策略 Restricted 仅在主启动异常退出时再按需判别。
for /r "%WB_APP%app" %%F in (*.ps1) do (
    (< "%%~fF:Zone.Identifier" ver >nul) 2>nul && goto :blocked
)

rem -Legacy 已停止支持；防止旧快捷方式静默启动失败。
if /I "%~1"=="-Legacy" goto :legacy_removed

rem WPF 是唯一界面入口。退出码 4 表示初始化失败，直接提示诊断步骤，不再回退到已移除的 WinForms。
"%WB_PSEXE%" -NoProfile -STA -WindowStyle Hidden -File "%WB_APP%app\WorkbenchWpf.ps1" %*
set "WB_RC=%ERRORLEVEL%"
if "%WB_RC%"=="0" exit /b 0
if "%WB_RC%"=="5" exit /b 0
if "%WB_RC%"=="4" goto :wpf_init_failed
goto :check_policy

:legacy_removed
chcp 65001 >nul
echo.
echo   -Legacy 旧版 WinForms 界面已移除。请直接运行“启动个人工作台.bat”使用 WPF 界面。
echo.
exit /b 6

:wpf_init_failed
chcp 65001 >nul
echo.
echo   个人工作台 WPF 初始化失败，未能打开界面。
echo   请检查 app\wpf 下的 XAML 文件和 Windows PowerShell 5.1，并查看 data\error.log 获取详细信息。
echo   如果工作台文件来自网络或邮件，请参照《docs\使用说明.md》的“解除锁定”一节。
echo.
pause
exit /b 4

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
echo   如果问题持续，请检查 data\error.log 并确认 Windows PowerShell 5.1 可用。
echo.
pause
exit /b 1
