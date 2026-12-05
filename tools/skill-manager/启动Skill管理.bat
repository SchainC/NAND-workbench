@echo off
setlocal EnableExtensions
set "SM_APP=%~dp0"
set "SM_PSEXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"

rem Pre-check without running any script file: execution policy and Mark-of-the-Web on the tool scripts.
"%SM_PSEXE%" -NoProfile -Command "$p=Get-ExecutionPolicy; if($p -eq 'Restricted'){exit 2}; $b=@(Get-ChildItem -LiteralPath $env:SM_APP -Filter *.ps1 | Where-Object { (Get-Content -LiteralPath $_.FullName -Stream Zone.Identifier -ErrorAction SilentlyContinue) -ne $null }); if($b.Count -gt 0){exit 3}; exit 0"
if errorlevel 3 goto :blocked
if errorlevel 2 goto :restricted

"%SM_PSEXE%" -NoProfile -STA -WindowStyle Hidden -File "%SM_APP%SkillManagerWpf.ps1" %*
set "SM_RC=%ERRORLEVEL%"
if "%SM_RC%"=="0" exit /b 0
if "%SM_RC%"=="5" exit /b 0
goto :failed

:restricted
chcp 65001 >nul
echo.
echo   无法启动 Skill 管理工具：这台电脑的 PowerShell 执行策略为 Restricted，禁止运行任何脚本。
echo   本工具不会修改或绕过系统策略，请联系 IT 确认是否允许运行本地脚本。
echo.
pause
exit /b 2

:blocked
chcp 65001 >nul
echo.
echo   无法启动 Skill 管理工具：工具目录下的 .ps1 文件带有“来自其他计算机”标记，被执行策略拦截。
echo   处理方法：对每个 .ps1 文件依次 右键 - 属性 - 勾选“解除锁定”- 确定，然后重新双击本文件。
echo.
pause
exit /b 3

:failed
chcp 65001 >nul
echo.
echo   Skill 管理工具异常退出。如果上方提示无法加载脚本，请先对 .ps1 文件“解除锁定”。
echo   详细错误见工具 data 目录下的 error.log。
echo.
pause
exit /b 1
