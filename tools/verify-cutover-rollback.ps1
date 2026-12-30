param(
    [switch]$Build
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$solutionPath = Join-Path $repoRoot 'PersonalWorkbench.sln'
$testDll = Join-Path $repoRoot 'tests\Workbench.Tests\bin\Release\net10.0-windows\Workbench.Tests.dll'

$dotnetExe = if (Test-Path -LiteralPath 'F:\dotnet\dotnet.exe') { 'F:\dotnet\dotnet.exe' } else { 'dotnet' }
if (-not $env:DOTNET_ROOT -and (Test-Path -LiteralPath 'F:\dotnet')) {
    $env:DOTNET_ROOT = 'F:\dotnet'
}
if (-not $env:NUGET_PACKAGES -and (Test-Path -LiteralPath 'F:\nuget\packages')) {
    $env:NUGET_PACKAGES = 'F:\nuget\packages'
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$strictUtf8 = New-Object System.Text.UTF8Encoding($false, $true)

function Assert-Utf8NoBomJson([string]$Path) {
    if (-not [IO.File]::Exists($Path)) {
        throw "缺少预期 JSON 文件：$Path"
    }
    $bytes = [IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
        throw "检测到 UTF-8 BOM，预期为无 BOM：$Path"
    }
    $text = $strictUtf8.GetString($bytes)
    $null = ConvertFrom-Json -InputObject $text
}

function Get-FileSha256Hex([string]$Path) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $fs = [IO.File]::OpenRead($Path)
    try {
        $hash = $sha.ComputeHash($fs)
        return ([BitConverter]::ToString($hash)).Replace('-', '')
    } finally {
        $fs.Dispose()
        $sha.Dispose()
    }
}

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('wb-m5-rollback-' + [Guid]::NewGuid().ToString('N'))
$interopDir = Join-Path $tempRoot 'interop'
$prevExportDir = $env:WB_M5_EXPORT_DIR

[void][IO.Directory]::CreateDirectory($interopDir)
Push-Location $repoRoot
try {
    if ($Build -or -not [IO.File]::Exists($testDll)) {
        Write-Host '[1/4] 还原并构建 Release 解决方案...'
        & $dotnetExe restore $solutionPath --locked-mode
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet restore 失败，退出码：$LASTEXITCODE"
        }
        & $dotnetExe build $solutionPath -c Release --no-restore -m:1 -nodeReuse:false
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet build 失败，退出码：$LASTEXITCODE"
        }
    } else {
        Write-Host '[1/4] 复用已构建的 Release 测试程序集。'
    }

    Write-Host '[2/4] 执行 C# MigrationRollbackTests 演练并导出隔离样本...'
    $env:WB_M5_EXPORT_DIR = $interopDir
    & $dotnetExe test $solutionPath -c Release --no-build --filter 'FullyQualifiedName~MigrationRollbackTests'
    if ($LASTEXITCODE -ne 0) {
        throw "MigrationRollbackTests 执行失败，退出码：$LASTEXITCODE"
    }

    $manifestPath = Join-Path $interopDir 'interop-manifest.json'
    if (-not [IO.File]::Exists($manifestPath)) {
        throw "未生成跨进程兼容清单：$manifestPath"
    }
    $manifest = [IO.File]::ReadAllText($manifestPath, $utf8NoBom) | ConvertFrom-Json

    $statePath = Join-Path $interopDir 'state.json'
    $linksPath = Join-Path $interopDir 'links.json'
    $dbPath = Join-Path $interopDir 'usage\usage.db'
    $traeJsonPath = Join-Path $interopDir 'usage\trae-usage-latest.json'
    $lockPath = Join-Path $interopDir 'usage\trae-sync.lock'

    Assert-Utf8NoBomJson $statePath
    Assert-Utf8NoBomJson $linksPath
    Assert-Utf8NoBomJson $traeJsonPath
    if (-not [IO.File]::Exists($dbPath)) {
        throw "未生成 C# 导出的 usage.db：$dbPath"
    }

    Write-Host '[3/4] 验证旧版 PowerShell 读取 C# 写入的 usage.db 与表结构一致性...'
    . (Join-Path $repoRoot 'app\UsageStore.ps1')
    . (Join-Path $repoRoot 'app\UsageTraeStore.ps1')
    . (Join-Path $repoRoot 'app\UsageTraeApi.ps1')

    $now = [DateTimeOffset]::Parse([string]$manifest.nowUtc, [Globalization.CultureInfo]::InvariantCulture)
    $claudeView = Get-WbUsageView -DbPath $dbPath -Range '30d' -Now $now
    if ([int]$claudeView.Summary.RequestCount -ne [int]$manifest.claudeRequestCount) {
        throw "Claude RequestCount 不匹配：期望 $($manifest.claudeRequestCount)，实际 $($claudeView.Summary.RequestCount)"
    }
    if ([long]$claudeView.Summary.TotalTokens -ne [long]$manifest.claudeTotalTokens) {
        throw "Claude TotalTokens 不匹配：期望 $($manifest.claudeTotalTokens)，实际 $($claudeView.Summary.TotalTokens)"
    }
    if ([int]$claudeView.TotalRows -ne [int]$manifest.claudeRequestCount) {
        throw "Claude TotalRows 不匹配：期望 $($manifest.claudeRequestCount)，实际 $($claudeView.TotalRows)"
    }
    if ($claudeView.ModelOptions.Count -ne [int]$manifest.claudeModelCount) {
        throw "Claude ModelOptions 数量不匹配：期望 $($manifest.claudeModelCount)，实际 $($claudeView.ModelOptions.Count)"
    }

    $snap = Get-WbUsageTraeSnapshot -DbPath $dbPath
    if ($null -eq $snap) {
        throw '旧版 Get-WbUsageTraeSnapshot 未读到 C# 写入的快照。'
    }
    if ([string]$snap.Total -ne [string]$manifest.traeSnapshotTotal -or
        [string]$snap.Used -ne [string]$manifest.traeSnapshotUsed -or
        [string]$snap.Source -ne [string]$manifest.traeSnapshotSource -or
        [string]$snap.PeriodStart -ne [string]$manifest.traeSnapshotPeriodStart -or
        [string]$snap.PeriodEnd -ne [string]$manifest.traeSnapshotPeriodEnd) {
        throw '旧版 Get-WbUsageTraeSnapshot 字段与 C# 写入结果不一致。'
    }

    $traeReport = Get-WbTraeReport -DbPath $dbPath
    if ($null -eq $traeReport) {
        throw '旧版 Get-WbTraeReport 未读到 C# 写入的 trae_report。'
    }
    $traeView = Get-WbTraeView -DbPath $dbPath -Query @{ Range = '30d'; Page = 1; PageSize = 20 } -Now $now
    if (-not $traeView.IsTrae) {
        throw '旧版 Get-WbTraeView 返回 IsTrae 不为 true。'
    }
    if ([long]$traeView.Summary.TotalTokens -ne [long]$manifest.traeTotalTokens) {
        throw "TRAE TotalTokens 不匹配：期望 $($manifest.traeTotalTokens)，实际 $($traeView.Summary.TotalTokens)"
    }
    if ([decimal]$traeView.Summary.BillableTokens -ne [decimal]$manifest.traeBillableTokens) {
        throw "TRAE BillableTokens 不匹配：期望 $($manifest.traeBillableTokens)，实际 $($traeView.Summary.BillableTokens)"
    }
    if ([int]$traeView.TotalRows -ne [int]$manifest.traeRowCount) {
        throw "TRAE TotalRows 不匹配：期望 $($manifest.traeRowCount)，实际 $($traeView.TotalRows)"
    }

    $psDbPath = Join-Path $tempRoot 'ps-created\usage.db'
    Initialize-WbUsageDb $psDbPath
    $psTables = @(Invoke-WbUsageQuery $psDbPath "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name" @() | ForEach-Object { [string]$_['name'] })
    $csTables = @(Invoke-WbUsageQuery $dbPath "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name" @() | ForEach-Object { [string]$_['name'] })
    foreach ($tbl in $psTables) {
        if ($csTables -notcontains $tbl) {
            throw "C# 导出的 usage.db 缺少旧版核心表：$tbl"
        }
    }

    Write-Host '[4/4] 验证旧版 UsageTraeApi.ps1 遵守 trae-sync.lock 互斥锁...'
    $dbHashBefore = Get-FileSha256Hex $dbPath
    $jsonHashBefore = Get-FileSha256Hex $traeJsonPath
    $lockStream = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Write, [IO.FileShare]::None)
    $lockBlocked = $false
    try {
        try {
            $null = Invoke-WbTraeApiSync -DbPath $dbPath -Email 'drill@example.invalid' -Password 'dummy' -BaseUrl 'https://127.0.0.1:1' -Now $now
            throw '预期 Invoke-WbTraeApiSync 因 trae-sync.lock 被占用而失败，但实际未抛出异常。'
        } catch [System.IO.IOException] {
            $lockBlocked = $true
        }
    } finally {
        $lockStream.Dispose()
    }
    if (-not $lockBlocked) {
        throw '旧版 UsageTraeApi.ps1 未能被独占 trae-sync.lock 正确阻断。'
    }
    $dbHashAfter = Get-FileSha256Hex $dbPath
    $jsonHashAfter = Get-FileSha256Hex $traeJsonPath
    if ($dbHashBefore -ne $dbHashAfter) {
        throw 'trae-sync.lock 冲突期间 usage.db 发生变化。'
    }
    if ($jsonHashBefore -ne $jsonHashAfter) {
        throw 'trae-sync.lock 冲突期间 trae-usage-latest.json 发生变化。'
    }

    Write-Host ("兼容核验通过：Claude={0} 条 / {1} Token，TRAE={2} 条 / {3} Token（计费 {4}），表={5}，锁互斥=OK。" -f $claudeView.Summary.RequestCount, $claudeView.Summary.TotalTokens, $traeView.TotalRows, $traeView.Summary.TotalTokens, $traeView.Summary.BillableTokens, ($csTables -join ','))
    Write-Output 'ROLLBACK_DRILL_OK'
} finally {
    if ($null -eq $prevExportDir -or $prevExportDir -eq '') {
        Remove-Item Env:WB_M5_EXPORT_DIR -ErrorAction SilentlyContinue
    } else {
        $env:WB_M5_EXPORT_DIR = $prevExportDir
    }
    Pop-Location
    if (Test-Path -LiteralPath $tempRoot) {
        try {
            Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction Stop
        } catch {
            Write-Warning ("临时目录清理失败（{0}）：{1}" -f $tempRoot, $_.Exception.Message)
        }
    }
}
