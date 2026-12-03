@echo off
setlocal
set "WB_APP=%~dp0"
set "WB_PSEXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"

rem Pre-check without running any script file: execution policy and Mark-of-the-Web on the app scripts.
"%WB_PSEXE%" -NoProfile -Command "$p=Get-ExecutionPolicy; if($p -eq 'Restricted'){exit 2}; $b=@(Get-ChildItem -LiteralPath (Join-Path $env:WB_APP 'app') -Filter *.ps1 | Where-Object { (Get-Content -LiteralPath $_.FullName -Stream Zone.Identifier -ErrorAction SilentlyContinue) -ne $null }); if($b.Count -gt 0){exit 3}; exit 0"
if errorlevel 3 goto :blocked
if errorlevel 2 goto :restricted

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
echo   然后重新双击本文件。详见《使用说明.md》的“解除锁定”一节。
echo.
pause
exit /b 3

:failed
chcp 65001 >nul
echo.
echo   个人工作台异常退出。如果上方提示无法加载脚本，请参照《使用说明.md》的“解除锁定”一节处理。
echo.
pause
exit /b 1
