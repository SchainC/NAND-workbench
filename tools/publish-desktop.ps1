# .NET 10 框架依赖包发布脚本（锁定模式、零裁切、严禁带入 data\ 或凭证）
param(
    [string]$Configuration = 'Release',
    [string]$OutputDir = '',
    [string]$DotnetRoot = ''
)
$ErrorActionPreference = 'Stop'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$repoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)

if (-not $DotnetRoot) {
    $DotnetRoot = if ($env:DOTNET_ROOT) { $env:DOTNET_ROOT } else { 'F:\dotnet' }
}
$dotnetExe = Join-Path $DotnetRoot 'dotnet.exe'
if (-not [IO.File]::Exists($dotnetExe)) {
    throw "找不到 .NET 10 SDK dotnet.exe：$dotnetExe"
}
$env:DOTNET_ROOT = $DotnetRoot
if (-not $env:NUGET_PACKAGES) {
    $env:NUGET_PACKAGES = 'F:\nuget\packages'
}

if (-not $OutputDir) {
    $OutputDir = Join-Path $repoRoot 'dist\workbench-desktop'
} elseif (-not [IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir = Join-Path $repoRoot $OutputDir
}
$OutputDir = [IO.Path]::GetFullPath($OutputDir)

$slnPath = Join-Path $repoRoot 'PersonalWorkbench.sln'
$projPath = Join-Path $repoRoot 'src\Workbench.Desktop\Workbench.Desktop.csproj'
if (-not [IO.File]::Exists($slnPath)) { throw "找不到解决方案：$slnPath" }
if (-not [IO.File]::Exists($projPath)) { throw "找不到桌面工程：$projPath" }

# 确保输出目录安全（避免误删根目录或仓库根）
if ($OutputDir.TrimEnd('\') -eq $repoRoot.TrimEnd('\') -or $OutputDir.TrimEnd('\').Length -lt 10) {
    throw "输出目录不安全：$OutputDir"
}

Write-Host "使用 dotnet：$dotnetExe"
Write-Host "输出目录   ：$OutputDir"

& $dotnetExe restore $slnPath --locked-mode
if ($LASTEXITCODE -ne 0) {
    throw "dotnet restore --locked-mode 失败（退出码 $LASTEXITCODE）"
}

if ([IO.Directory]::Exists($OutputDir)) {
    Remove-Item -LiteralPath $OutputDir -Recurse -Force
}
[void][IO.Directory]::CreateDirectory($OutputDir)

& $dotnetExe publish $projPath `
    -c $Configuration `
    -r win-x64 `
    --self-contained false `
    --no-restore `
    -p:PublishTrimmed=false `
    -p:PublishSingleFile=false `
    -o $OutputDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 失败（退出码 $LASTEXITCODE）"
}

# 必备产物断言
$requiredFiles = @(
    'Workbench.Desktop.exe',
    'Workbench.Desktop.dll',
    'Assets\Fonts\LICENSE.txt'
)
foreach ($rel in $requiredFiles) {
    $full = Join-Path $OutputDir $rel
    if (-not [IO.File]::Exists($full)) {
        throw "发布产物缺失：$full"
    }
}

# 严禁带入 data\ 或任何敏感凭证
$allEntries = Get-ChildItem -LiteralPath $OutputDir -Recurse -Force
foreach ($entry in $allEntries) {
    $rel = $entry.FullName.Substring($OutputDir.Length).TrimStart('\')
    $parts = $rel -split '\\'
    if ($parts -contains 'data' -or
        $entry.Name -ieq 'trae-credentials.json' -or
        $entry.Name -ieq 'trae-browser-profile' -or
        $entry.Name -ilike '*credential*') {
        throw "发布产物中检测到禁带目录或敏感文件：$rel"
    }
}

# 生成无 BOM UTF-8 预览启动脚本（隔离到 %TEMP%\wb-cs-preview）
$batPath = Join-Path $OutputDir '启动新版工作台-预览.bat'
$batLines = @(
    '@echo off',
    'chcp 65001 >nul',
    'setlocal',
    'set "APP_DIR=%~dp0"',
    'set "PREVIEW_STATE=%TEMP%\wb-cs-preview"',
    'if not exist "%PREVIEW_STATE%" mkdir "%PREVIEW_STATE%"',
    'if defined DOTNET_ROOT (set "HOST_DOTNET=%DOTNET_ROOT%\dotnet.exe") else (set "HOST_DOTNET=F:\dotnet\dotnet.exe")',
    'if "%WB_USE_DOTNET_HOST%"=="1" (',
    '    if not exist "%HOST_DOTNET%" (',
    '        echo 未找到 dotnet.exe：%HOST_DOTNET%',
    '        exit /b 1',
    '    )',
    '    "%HOST_DOTNET%" "%APP_DIR%Workbench.Desktop.dll" --state-dir "%PREVIEW_STATE%" %*',
    ') else (',
    '    "%APP_DIR%Workbench.Desktop.exe" --state-dir "%PREVIEW_STATE%" %*',
    ')',
    'endlocal'
)
[IO.File]::WriteAllText($batPath, (($batLines -join "`r`n") + "`r`n"), $utf8NoBom)

$publishedFiles = Get-ChildItem -LiteralPath $OutputDir -Recurse -File
$totalBytes = ($publishedFiles | Measure-Object -Property Length -Sum).Sum
$totalMb = [Math]::Round($totalBytes / 1MB, 2)
Write-Host ("PUBLISH_OK Files={0} TotalMB={1} Mode=FrameworkDependent Output={2}" -f $publishedFiles.Count, $totalMb, $OutputDir)
