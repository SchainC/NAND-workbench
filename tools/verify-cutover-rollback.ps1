param(
    [switch]$Build,
    [ValidateSet('Seed', 'WriteBack')][string]$LegacyPhase,
    [string]$FixtureDir,
    [string]$SeedDestination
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

# Internal subprocess modes called by MigrationRollbackTests. Only fixture paths in an
# isolated, randomly named test root may be written by these legacy stores.
if ($LegacyPhase) {
    [Console]::OutputEncoding = $utf8NoBom
    function Assert-NoDrillReparsePoint([string]$Path) {
        $components = New-Object 'System.Collections.Generic.Stack[string]'
        for ($current = $Path; $current; $current = [IO.Path]::GetDirectoryName($current)) {
            $components.Push($current)
        }
        foreach ($component in $components) {
            try { $attributes = [IO.File]::GetAttributes($component) }
            catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { return }
            if ($attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Refusing to use a reparse point in the drill fixture: $component"
            }
        }
    }

    function Assert-DrillFixtureDir([string]$Path, [string]$ExpectedLeaf) {
        if (-not [IO.Path]::IsPathRooted($Path)) { throw 'Expected an absolute drill fixture path.' }
        $full = [IO.Path]::GetFullPath($Path)
        $parent = [IO.Path]::GetDirectoryName($full)
        if ([IO.Path]::GetFileName($full) -ne $ExpectedLeaf -or
            [IO.Path]::GetFileName($parent) -notmatch '^wb-m5-rollback-tests-[0-9a-f]{32}$' -or
            [IO.Path]::GetDirectoryName($parent) -ne [IO.Path]::GetTempPath().TrimEnd('\')) {
            throw 'Legacy phases must run in an isolated MigrationRollbackTests fixture.'
        }
        Assert-NoDrillReparsePoint $full
        foreach ($relative in @('state.json', 'state.json.tmp', 'state.backup.json', 'links.json', 'links.backup.json',
                'usage\usage.db', 'usage\usage.db-wal', 'usage\usage.db-shm', 'usage\usage.db-journal')) {
            Assert-NoDrillReparsePoint (Join-Path $full $relative)
        }
        return $full
    }

    . (Join-Path $repoRoot 'app\TaskStore.ps1')
    . (Join-Path $repoRoot 'app\UsageStore.ps1')
    Add-Type -Path (Join-Path $repoRoot 'app\lib\Workbench.Links.dll')

    if ($LegacyPhase -eq 'Seed') {
        $FixtureDir = Assert-DrillFixtureDir $FixtureDir 'legacy-seed'
        $SeedDestination = Assert-DrillFixtureDir $SeedDestination 'live'
        if ([IO.Path]::GetDirectoryName($FixtureDir) -ne [IO.Path]::GetDirectoryName($SeedDestination) -or
            (Test-Path -LiteralPath $SeedDestination)) {
            throw 'Legacy seed destination must be a new sibling fixture directory.'
        }
        $taskLoad = Load-WbState $FixtureDir
        if ($taskLoad.RecoveryRequired -or $taskLoad.Recovered -or $taskLoad.State.tasks.Count -ne 3) {
            throw 'Legacy task store could not read the seed fixture.'
        }
        Save-WbState -Dir $SeedDestination -State $taskLoad.State
        $store = New-Object Workbench.Links.LinkStore($FixtureDir)
        $links = $store.Load()
        if ($store.RecoveryRequired -or $store.RecoveredFromBackup -or $links.Count -ne 2) {
            throw 'Legacy link store could not read the seed fixture.'
        }
        $store.Save([Workbench.Links.LinkItem[]]$links)
        if ($store.RecoveryRequired) { throw $store.LastLoadError }
        [IO.File]::Copy($store.FilePath, (Join-Path $SeedDestination 'links.json'))

        $db = Join-Path $SeedDestination 'usage\usage.db'
        $cursorPath = Join-Path $SeedDestination 'usage\claude-session.jsonl'
        $cursors = @{}
        $cursors[$cursorPath] = @{ CanonicalVersion = 3; Offset = 128; Size = 128; Boundary = 'seed-boundary' }
        Save-WbUsageClaudeScan -DbPath $db -Cursors $cursors -Rows @(
            @{ Id = 'ev-1'; SessionId = 'sess-1'; TimestampUtc = '2026-12-24T01:00:00Z'; Model = 'claude-sonnet-4';
               InputTokens = 100; OutputTokens = 25; CacheWriteTokens = 10; CacheReadTokens = 15;
               CacheWrite1hTokens = 0; StopReason = 'end_turn'; CacheBreakdownKnown = $true; IsFinal = $true }
            @{ Id = 'ev-2'; SessionId = 'sess-2'; TimestampUtc = '2026-12-23T02:00:00Z'; Model = 'claude-opus-4';
               InputTokens = 200; OutputTokens = 50; CacheWriteTokens = 20; CacheReadTokens = 30;
               CacheWrite1hTokens = 5; StopReason = 'tool_use'; CacheBreakdownKnown = $true; IsFinal = $true }
        )
        Write-Output 'LEGACY_SEED_OK'
        return
    }

    $FixtureDir = Assert-DrillFixtureDir $FixtureDir 'rollback-clone'
    $taskLoad = Load-WbState $FixtureDir
    $task = Find-WbTask $taskLoad.State 'nand-1'
    if ($taskLoad.RecoveryRequired -or $taskLoad.Recovered -or $taskLoad.State.tasks.Count -ne 3 -or
        $task.title -ne 'NAND 机台寿命验证（已编辑）' -or $task.taskExt.owner -ne 'lab-a' -or
        $task.cutoverAudit.revision -ne 2 -or $task.binding.bindingExt -ne 'keep-binding-ext' -or
        -not (Find-WbTask $taskLoad.State 'manual-added')) {
        throw 'Legacy task store could not read C# changes and extensions.'
    }
    $task.notes = 'legacy write-back task note'
    Save-WbState -Dir $FixtureDir -State $taskLoad.State -PreserveBackup

    $store = New-Object Workbench.Links.LinkStore($FixtureDir)
    $links = $store.Load()
    $edited = @($links | Where-Object Id -eq 'link-keep-edit')
    if ($store.RecoveryRequired -or $store.RecoveredFromBackup -or $links.Count -ne 2 -or
        $edited.Count -ne 1 -or $edited[0].Name -ne '研发 Wiki（已编辑）' -or $links.Id -notcontains 'link-added') {
        throw 'Legacy link store could not read C# changes through Workbench.Links.dll.'
    }
    $edited[0].Note = 'legacy write-back link note'
    $store.Save([Workbench.Links.LinkItem[]]$links)
    if ($store.RecoveryRequired) { throw $store.LastLoadError }
    $reopened = @($store.Load() | Where-Object Id -eq 'link-keep-edit')
    if ($store.RecoveryRequired -or $store.RecoveredFromBackup -or $reopened.Count -ne 1 -or
        $reopened[0].Note -ne 'legacy write-back link note') {
        throw 'Legacy link store could not reopen its write-back.'
    }

    $db = Join-Path $FixtureDir 'usage\usage.db'
    $cursors = Get-WbUsageCursors -DbPath $db
    if ($cursors.Count -ne 1) { throw 'Expected one C# usage cursor.' }
    $cursorPath = @($cursors.Keys)[0]
    if ($cursors[$cursorPath].Offset -ne 256 -or $cursors[$cursorPath].Boundary -ne 'csharp-boundary') {
        throw 'Legacy usage store could not read the C# cursor advance.'
    }
    $events = @(Invoke-WbUsageQuery $db 'SELECT * FROM usage_events ORDER BY id' @())
    if (($events.id -join ',') -ne 'ev-1,ev-2,ev-3' -or $events[0].output_tokens -ne 25) {
        throw 'Legacy usage store could not read all post-cutover events.'
    }
    $first = $events[0]
    $cursors[$cursorPath].Offset = 384
    $cursors[$cursorPath].Size = 384
    $cursors[$cursorPath].Boundary = 'legacy-writeback-boundary'
    Save-WbUsageClaudeScan -DbPath $db -Cursors $cursors -Rows @(
        @{ Id = $first.id; SessionId = $first.session_id; TimestampUtc = $first.timestamp_utc; Model = $first.model;
           InputTokens = $first.input_tokens; OutputTokens = 30; CacheWriteTokens = $first.cache_write_tokens;
           CacheReadTokens = $first.cache_read_tokens; CacheWrite1hTokens = $first.cache_write_1h_tokens;
           StopReason = $first.stop_reason; CacheBreakdownKnown = [bool]$first.cache_breakdown_known; IsFinal = [bool]$first.is_final }
        @{ Id = 'ev-legacy'; SessionId = 'sess-legacy'; TimestampUtc = '2026-12-24T02:00:00Z'; Model = 'claude-sonnet-4';
           InputTokens = 100; OutputTokens = 2; CacheWriteTokens = 0; CacheReadTokens = 0;
           CacheWrite1hTokens = 0; StopReason = 'end_turn'; CacheBreakdownKnown = $true; IsFinal = $true }
    )
    Write-Output 'LEGACY_WRITEBACK_OK'
    return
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

    Write-Host '[2/4] 演练旧版 PowerShell 写入 → C# 写入 → 旧版回写 → C# 重开，并导出隔离样本...'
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
