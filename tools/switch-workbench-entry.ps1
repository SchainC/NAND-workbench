# 个人工作台单一入口切换与回退工具（Windows PowerShell 5.1）
# 退出码：0=成功，1=路径/产物/备份/状态错误，2=操作或运行锁占用，3=写后回退需要 -ForceDataChanged
param(
    [ValidateSet('Status', 'Preview', 'SwitchToCSharp', 'RollbackToPs')]
    [string]$Mode = 'Status',
    [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$PublishDir = '',
    [Alias('ManifestPath')]
    [string]$PublishManifestPath = '',
    [string]$BackupDir = '',
    [switch]$ForceDataChanged
)

. (Join-Path $PSScriptRoot 'publish-desktop.ps1')
$ErrorActionPreference = 'Stop'
$utf8NoBom = [Text.UTF8Encoding]::new($false)
$strictUtf8 = [Text.UTF8Encoding]::new($false, $true)

function Get-EntryTarget([byte[]]$Bytes) {
    if ($null -eq $Bytes) { return 'Missing' }
    $body = $strictUtf8.GetString($Bytes).TrimStart([char]0xFEFF)
    if ($body -match 'Workbench\.Desktop\.(exe|dll)|WB_ENTRY_TARGET=CSharp') { return 'CSharp' }
    if ($body -match 'app\\WorkbenchWpf\.ps1') { return 'PowerShell' }
    return 'Unknown'
}

function Read-CurrentLauncher {
    Assert-WorkbenchPathType $batPath $false
    if ([IO.File]::Exists($batPath)) { return ,([IO.File]::ReadAllBytes($batPath)) }
}

function Open-CutoverLock([string]$Path) {
    Assert-WorkbenchPathType $Path $false
    try {
        if ([IO.File]::Exists($Path)) {
            return [IO.File]::Open($Path, 'Open', 'ReadWrite', 'None')
        }
        # CreateNew 确保 DeleteOnClose 只清理本进程新建的文件。
        return [IO.FileStream]::new($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite,
            [IO.FileShare]::None, 1, [IO.FileOptions]::DeleteOnClose)
    } catch [IO.IOException], [UnauthorizedAccessException] {
        Write-Host "拒绝执行：无法独占运行锁 $Path。$($_.Exception.Message)"
        exit 2
    }
}

function Get-LockStatus([string]$Path) {
    Assert-WorkbenchPathType $Path $false
    if (-not [IO.File]::Exists($Path)) { return 'FREE' }
    try {
        $probe = [IO.File]::Open($Path, 'Open', 'ReadWrite', 'None')
        $probe.Dispose()
        return 'FREE'
    } catch [IO.FileNotFoundException] {
        return 'FREE'
    } catch [IO.IOException], [UnauthorizedAccessException] {
        return 'HELD'
    }
}

function Assert-ProductionState([string]$Path) {
    Assert-WorkbenchPathType $Path $true -Required
    # 与 StartupPathGuard.ExpectedStateFiles 保持一致。
    $issues = @(foreach ($relativePath in @('state.json', 'links.json', 'usage\usage.db')) {
        try {
            Assert-WorkbenchPathType ([IO.Path]::Combine($Path, $relativePath)) $false -Required
        } catch {
            "$relativePath ($($_.Exception.Message))"
        }
    })
    if ($issues.Count -gt 0) { throw "正式状态文件校验失败：$($issues -join '；')" }
}

function Read-VerifiedPublish {
    Assert-WorkbenchPathType $PublishManifestPath $false -Required
    $bytes = [IO.File]::ReadAllBytes($PublishManifestPath)
    $manifest = Read-WorkbenchJson -Bytes $bytes
    Assert-WorkbenchPublishManifest $manifest $PublishDir

    $diskFiles = [Collections.Generic.Dictionary[string, IO.FileInfo]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in (Get-WorkbenchTree $PublishDir -RejectPublishExclusions)) {
        $diskFiles.Add($file.FullName.Substring($PublishDir.Length + 1), $file)
    }
    foreach ($entry in $manifest.files) {
        if (-not $diskFiles.ContainsKey($entry.path)) { throw "发布文件缺失：$($entry.path)" }
        $file = $diskFiles[$entry.path]
        if ($file.Length -ne $entry.size -or (Get-WorkbenchSha256 $file.FullName) -ine $entry.sha256) {
            throw "发布文件大小或 SHA-256 不匹配：$($entry.path)"
        }
        [void]$diskFiles.Remove($entry.path)
    }
    if ($diskFiles.Count -ne 0) { throw "发布目录含有清单外文件：$($diskFiles.Keys -join ', ')" }
    $owner = Read-WorkbenchJson ([IO.Path]::Combine($PublishDir, '.workbench-publish-owner.json'))
    Assert-WorkbenchPublishIdentity $owner 'workbench-desktop-publish-owner-v1' $PublishDir
    if ($owner.publicationId -cne $manifest.publicationId) { throw '发布所有权标记与清单的 publicationId 不一致。' }
    return (Get-WorkbenchSha256 -Bytes $bytes)
}

function Write-BytesAtomically([string]$TargetPath, [byte[]]$Bytes, [string]$ExpectedSha256) {
    $parent = [IO.Path]::GetDirectoryName($TargetPath)
    $temp = [IO.Path]::Combine($parent, ('.wb-launcher-' + [Guid]::NewGuid().ToString('N') + '.tmp'))
    Assert-WorkbenchPathType $parent $true -Required
    $stream = [IO.File]::Open($temp, 'CreateNew', 'Write', 'None')
    try {
        try {
            $stream.Write($Bytes, 0, $Bytes.Length)
            $stream.Flush($true)
        } finally {
            $stream.Dispose()
        }
        if ((Get-WorkbenchSha256 $TargetPath) -cne $ExpectedSha256) { throw "入口脚本在操作期间已变更：$TargetPath" }
        [IO.File]::Replace($temp, $TargetPath, [NullString]::Value)
    } finally {
        Assert-WorkbenchPathType $temp $false
        [IO.File]::Delete($temp)
    }
}

function New-DataManifest([string]$CutoverId, [string]$PublishSha256) {
    $files = [Collections.Generic.List[object]]::new()
    $skipped = [Collections.Generic.List[object]]::new()
    $totalBytes = [long]0
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($stateDir)
    while ($pending.Count -gt 0) {
        $dir = $pending.Pop()
        Assert-WorkbenchPathType $dir $true -Required
        foreach ($entry in [IO.DirectoryInfo]::new($dir).EnumerateFileSystemInfos()) {
            $rel = $entry.FullName.Substring($stateDir.Length + 1)
            $attributes = $entry.Attributes
            if ($attributes -band [IO.FileAttributes]::ReparsePoint) { throw "状态目录含重解析点 (reparse point)：$rel" }
            if ($entry.Name -like '*credential*' -or $entry.Name -ieq 'trae-browser-profile') {
                $skipped.Add([ordered]@{ path = $rel; reason = 'sensitive-excluded' })
                continue
            }
            if ($entry.Name -like '*.lock' -or $entry.Name -like '*.lock.info') {
                $skipped.Add([ordered]@{ path = $rel; reason = 'lock-file-excluded' })
                continue
            }
            if ($attributes -band [IO.FileAttributes]::Directory) {
                $pending.Push($entry.FullName)
                continue
            }
            $sha = Get-WorkbenchSha256 $entry.FullName
            $size = ([IO.FileInfo]$entry).Length
            $totalBytes += $size
            $files.Add([ordered]@{ path = $rel; size = $size; sha256 = $sha })
        }
    }
    return [ordered]@{
        schema                = 'workbench-data-manifest-v2'
        cutoverId             = $CutoverId
        repoRoot              = $RepoRoot
        dataDir               = $stateDir
        publishManifestSha256 = $PublishSha256
        fileCount             = $files.Count
        totalBytes            = $totalBytes
        files                 = @($files.ToArray() | Sort-Object { $_.path })
        skipped               = @($skipped.ToArray() | Sort-Object { $_.path })
    }
}

function Compare-DataManifest($Baseline, $Current) {
    $baseMap = New-Object 'System.Collections.Generic.Dictionary[string, object]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($item in @($Baseline.files)) {
        if ($item -and $item.path) { $baseMap[[string]$item.path] = $item }
    }
    $currMap = New-Object 'System.Collections.Generic.Dictionary[string, object]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($item in @($Current.files)) {
        if ($item -and $item.path) { $currMap[[string]$item.path] = $item }
    }

    $added = New-Object System.Collections.Generic.List[string]
    $modified = New-Object System.Collections.Generic.List[string]
    $deleted = New-Object System.Collections.Generic.List[string]

    foreach ($path in $currMap.Keys) {
        if (-not $baseMap.ContainsKey($path)) {
            $added.Add($path)
        } else {
            $b = $baseMap[$path]
            $c = $currMap[$path]
            if ([long]$b.size -ne [long]$c.size -or [string]$b.sha256 -cne [string]$c.sha256) {
                $modified.Add($path)
            }
        }
    }
    foreach ($path in $baseMap.Keys) {
        if (-not $currMap.ContainsKey($path)) {
            $deleted.Add($path)
        }
    }

    $baseSkipped = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($item in @($Baseline.skipped)) {
        if ($item -and $item.path -and $item.reason -eq 'sensitive-excluded') { [void]$baseSkipped.Add([string]$item.path) }
    }
    $currSkipped = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($item in @($Current.skipped)) {
        if ($item -and $item.path -and $item.reason -eq 'sensitive-excluded') { [void]$currSkipped.Add([string]$item.path) }
    }
    $sensitiveDelta = New-Object System.Collections.Generic.List[string]
    foreach ($p in $currSkipped) { if (-not $baseSkipped.Contains($p)) { $sensitiveDelta.Add("+$p") } }
    foreach ($p in $baseSkipped) { if (-not $currSkipped.Contains($p)) { $sensitiveDelta.Add("-$p") } }

    $addedArr = @($added.ToArray() | Sort-Object)
    $modifiedArr = @($modified.ToArray() | Sort-Object)
    $deletedArr = @($deleted.ToArray() | Sort-Object)

    return [pscustomobject]@{
        Changed        = ($addedArr.Count -gt 0 -or $modifiedArr.Count -gt 0 -or $deletedArr.Count -gt 0)
        Added          = $addedArr
        Modified       = $modifiedArr
        Deleted        = $deletedArr
        SensitiveDelta = @($sensitiveDelta.ToArray() | Sort-Object)
    }
}

function Format-LauncherDir([string]$Root, [string]$Dir) {
    $rootNorm = $Root.TrimEnd('\') + '\'
    $pubNorm = $Dir.TrimEnd('\') + '\'
    if ($pubNorm.StartsWith($rootNorm, [StringComparison]::OrdinalIgnoreCase)) {
        $rel = $pubNorm.Substring($rootNorm.Length)
        return ('%WB_APP%' + $rel.Replace('%', '%%'))
    }
    return $pubNorm.Replace('%', '%%')
}

function New-CSharpLauncherBatBytes([string]$Root, [string]$PubDir, [string]$State, [string]$CutoverId) {
    $csDirExpr = Format-LauncherDir $Root $PubDir
    $stateExpr = (Format-LauncherDir $Root $State).TrimEnd('\')
    $lines = @(
        '@echo off',
        'chcp 65001 >nul',
        'setlocal EnableExtensions DisableDelayedExpansion',
        'rem WB_ENTRY_TARGET=CSharp',
        "rem WB_CUTOVER_ID=$CutoverId",
        'set "WB_APP=%~dp0"',
        "set `"WB_CS_DIR=$csDirExpr`"",
        'if defined DOTNET_ROOT (set "WB_DOTNET=%DOTNET_ROOT%\dotnet.exe") else (set "WB_DOTNET=F:\dotnet\dotnet.exe")',
        'if "%WB_USE_DOTNET_HOST%"=="1" goto :use_dotnet',
        'if not exist "%WB_CS_DIR%Workbench.Desktop.exe" goto :missing_app',
        "`"%WB_CS_DIR%Workbench.Desktop.exe`" --state-dir `"$stateExpr`" --expect-existing-data %*",
        'set "WB_RC=%ERRORLEVEL%"',
        'goto :handle_rc',
        '',
        ':use_dotnet',
        'if not exist "%WB_DOTNET%" goto :missing_dotnet',
        'if not exist "%WB_CS_DIR%Workbench.Desktop.dll" goto :missing_app',
        "`"%WB_DOTNET%`" `"%WB_CS_DIR%Workbench.Desktop.dll`" --state-dir `"$stateExpr`" --expect-existing-data %*",
        'set "WB_RC=%ERRORLEVEL%"',
        'goto :handle_rc',
        '',
        ':handle_rc',
        'if "%WB_RC%"=="0" exit /b 0',
        'if "%WB_RC%"=="5" exit /b 0',
        'chcp 65001 >nul',
        'echo.',
        'echo   个人工作台 C# 桌面版异常退出（退出码 %WB_RC%）。',
        'echo   如需回退，请先退出工作台及同步进程。',
        'echo   确认锁文件已释放后，按切换手册执行回退。',
        'echo.',
        'pause',
        'exit /b %WB_RC%',
        '',
        ':missing_app',
        'chcp 65001 >nul',
        'echo.',
        'echo   未找到 C# 桌面版发布产物：%WB_CS_DIR%',
        'echo   请先运行 tools\publish-desktop.ps1，或使用 tools\switch-workbench-entry.ps1 -Mode RollbackToPs 回退。',
        'echo.',
        'pause',
        'exit /b 1',
        '',
        ':missing_dotnet',
        'chcp 65001 >nul',
        'echo.',
        'echo   未找到 dotnet.exe：%WB_DOTNET%',
        'echo   请检查 DOTNET_ROOT 环境变量，或取消 WB_USE_DOTNET_HOST=1 后直接启动 Workbench.Desktop.exe。',
        'echo.',
        'pause',
        'exit /b 1'
    )
    $content = ($lines -join "`r`n") + "`r`n"
    return $utf8NoBom.GetBytes($content)
}

function Assert-EmptyBackupDir {
    Assert-WorkbenchPathType $BackupDir $true
    if ([IO.Directory]::Exists($BackupDir) -and [IO.Directory]::GetFileSystemEntries($BackupDir).Length -gt 0) {
        throw "备份目录非空，请为本次切换指定新目录：$BackupDir"
    }
}

function Save-CutoverBackup([byte[]]$Original, [byte[]]$Baseline, $Meta) {
    Assert-EmptyBackupDir
    $parent = [IO.Path]::GetDirectoryName($BackupDir)
    [void][IO.Directory]::CreateDirectory($parent)
    $stage = [IO.Path]::Combine($parent, ('.wb-cutover-' + $Meta.cutoverId + '.stage'))
    Assert-WorkbenchPathType $stage $true
    if ([IO.Directory]::Exists($stage)) { throw "备份暂存目录已存在：$stage" }
    [void][IO.Directory]::CreateDirectory($stage)
    try {
        [IO.File]::WriteAllBytes([IO.Path]::Combine($stage, '启动个人工作台.bat.bak'), $Original)
        [IO.File]::WriteAllBytes([IO.Path]::Combine($stage, 'data-manifest.json'), $Baseline)
        $json = (ConvertTo-Json -InputObject $Meta -Depth 4) + "`r`n"
        [IO.File]::WriteAllText([IO.Path]::Combine($stage, 'backup-meta.json'), $json, $utf8NoBom)
        Assert-EmptyBackupDir
        if ([IO.Directory]::Exists($BackupDir)) { [IO.Directory]::Delete($BackupDir, $false) }
        [IO.Directory]::Move($stage, $BackupDir)
    } finally {
        Assert-WorkbenchPathType $stage $true
        if ([IO.Directory]::Exists($stage)) {
            $null = @(Get-WorkbenchTree $stage)
            [IO.Directory]::Delete($stage, $true)
        }
    }
}

function Read-VerifiedBackup {
    $null = @(Get-WorkbenchTree $BackupDir)
    $meta = Read-WorkbenchJson $backupMetaPath
    $id = [Guid]::Empty
    if ($meta -isnot [pscustomobject] -or
        $meta.schema -isnot [string] -or $meta.schema -cne 'workbench-entry-backup-v2' -or
        $meta.cutoverId -isnot [string] -or -not [Guid]::TryParseExact($meta.cutoverId, 'D', [ref]$id) -or $id -eq [Guid]::Empty -or
        $meta.repoRoot -isnot [string] -or -not [string]::Equals($meta.repoRoot, $RepoRoot, [StringComparison]::OrdinalIgnoreCase) -or
        $meta.dataDir -isnot [string] -or -not [string]::Equals($meta.dataDir, $stateDir, [StringComparison]::OrdinalIgnoreCase)) {
        throw '备份身份无效：请确认使用本仓库、本状态目录与本次切换的备份。'
    }
    foreach ($field in @('originalBatSha256', 'switchedBatSha256', 'dataManifestSha256', 'publishManifestSha256')) {
        $digest = $meta.$field
        if ($digest -isnot [string] -or $digest -cnotmatch '\A[0-9A-F]{64}\z') { throw "备份缺少有效的 SHA-256 字段：$field" }
    }

    Assert-WorkbenchPathType $backupBatPath $false -Required
    $original = [IO.File]::ReadAllBytes($backupBatPath)
    if ((Get-WorkbenchSha256 -Bytes $original) -cne $meta.originalBatSha256 -or
        (Get-EntryTarget $original) -ne 'PowerShell') {
        throw '原入口备份身份或 SHA-256 不匹配。'
    }
    Assert-WorkbenchPathType $backupManifestPath $false -Required
    $baselineBytes = [IO.File]::ReadAllBytes($backupManifestPath)
    if ((Get-WorkbenchSha256 -Bytes $baselineBytes) -cne $meta.dataManifestSha256) { throw '状态基线清单 SHA-256 不匹配。' }
    $baseline = Read-WorkbenchJson -Bytes $baselineBytes
    if ($baseline -isnot [pscustomobject] -or
        $baseline.schema -isnot [string] -or $baseline.schema -cne 'workbench-data-manifest-v2' -or
        $baseline.cutoverId -isnot [string] -or $baseline.cutoverId -cne $meta.cutoverId -or
        $baseline.repoRoot -isnot [string] -or -not [string]::Equals($baseline.repoRoot, $RepoRoot, [StringComparison]::OrdinalIgnoreCase) -or
        $baseline.dataDir -isnot [string] -or -not [string]::Equals($baseline.dataDir, $stateDir, [StringComparison]::OrdinalIgnoreCase) -or
        $baseline.publishManifestSha256 -isnot [string] -or $baseline.publishManifestSha256 -cne $meta.publishManifestSha256 -or
        $baseline.files -isnot [array] -or $baseline.fileCount -ne $baseline.files.Count -or $baseline.skipped -isnot [array]) {
        throw '状态基线清单身份与备份元数据不一致。'
    }
    $current = Read-CurrentLauncher
    if ((Get-EntryTarget $current) -ne 'CSharp' -or
        (Get-WorkbenchSha256 -Bytes $current) -cne $meta.switchedBatSha256 -or
        $strictUtf8.GetString($current) -cnotmatch ('(?m)^rem WB_CUTOVER_ID=' + [regex]::Escape($meta.cutoverId) + '\r?$')) {
        throw '当前入口脚本身份或 SHA-256 与该切换备份不匹配。'
    }
    return [pscustomobject]@{ Meta = $meta; Original = $original; Baseline = $baseline }
}

$cutoverMutex = $null
$publishMutex = $null
$workbenchHandle = $null
$traeHandle = $null
$publishVerified = $false
try {
    $RepoRoot = Resolve-WorkbenchPath $RepoRoot
    Assert-WorkbenchPathType $RepoRoot $true -Required
    $repoData = [IO.Path]::Combine($RepoRoot, 'data')
    $stateDir = if ($env:PERSONAL_WORKBENCH_STATE_DIR) {
        Resolve-WorkbenchPath $env:PERSONAL_WORKBENCH_STATE_DIR
    } else { $repoData }
    $usageDir = [IO.Path]::Combine($stateDir, 'usage')
    if ($Mode -in @('Preview', 'SwitchToCSharp')) {
        Assert-ProductionState $stateDir
    } else {
        Assert-WorkbenchPathType $stateDir $true
        Assert-WorkbenchPathType $usageDir $true
    }
    if (Test-WorkbenchPathWithin $RepoRoot $stateDir) { throw "状态目录不得为仓库根或其祖先：$stateDir" }

    if (-not $PublishDir) { $PublishDir = Get-DefaultWorkbenchPublishDir $RepoRoot }
    $PublishDir = Resolve-WorkbenchPath $PublishDir $RepoRoot
    if (-not $PublishManifestPath) { $PublishManifestPath = $PublishDir + '.manifest.json' }
    $PublishManifestPath = Resolve-WorkbenchPath $PublishManifestPath $RepoRoot
    if (-not $BackupDir) { $BackupDir = [IO.Path]::Combine($RepoRoot, 'tmp\cutover-backup') }
    $BackupDir = Resolve-WorkbenchPath $BackupDir $RepoRoot
    Assert-WorkbenchPathType $BackupDir $true
    if ((Test-WorkbenchPathWithin $RepoRoot $BackupDir) -or
        (Test-WorkbenchPathOverlap $BackupDir $stateDir) -or (Test-WorkbenchPathOverlap $BackupDir $repoData)) {
        throw "备份目录与仓库根或状态目录重叠：$BackupDir"
    }
    $protectedRoots = @($RepoRoot, $repoData, $stateDir, $BackupDir)
    Assert-WorkbenchPublishPaths $PublishDir $PublishManifestPath $protectedRoots

    $batPath = [IO.Path]::Combine($RepoRoot, '启动个人工作台.bat')
    $workbenchLockPath = [IO.Path]::Combine($stateDir, '.workbench.lock')
    $traeSyncLockPath = [IO.Path]::Combine($usageDir, 'trae-sync.lock')
    $backupBatPath = [IO.Path]::Combine($BackupDir, '启动个人工作台.bat.bak')
    $backupMetaPath = [IO.Path]::Combine($BackupDir, 'backup-meta.json')
    $backupManifestPath = [IO.Path]::Combine($BackupDir, 'data-manifest.json')

    if ($Mode -in @('SwitchToCSharp', 'RollbackToPs')) {
        Write-Host '操作门禁：先退出所有工作台与 TRAE 同步进程。旧版 PowerShell 入口可能不获取 .workbench.lock，切换或回退期间请勿运行旧版。'
        $cutoverMutex = Enter-WorkbenchMutex 'Cutover' $RepoRoot
        if (-not $cutoverMutex) {
            Write-Host "拒绝执行：该仓库已有切换或回退操作：$RepoRoot"
            exit 2
        }
    }
    if ($Mode -ne 'RollbackToPs') {
        $publishMutex = Enter-WorkbenchMutex 'Publish' $PublishDir
        if (-not $publishMutex) {
            Write-Host "拒绝执行：发布目录正在使用（发布互斥锁被占用）：$PublishDir"
            exit 2
        }
    }

    if ($Mode -eq 'Status') {
        $target = Get-EntryTarget (Read-CurrentLauncher)
        $wbState = Get-LockStatus $workbenchLockPath
        $traeState = Get-LockStatus $traeSyncLockPath
        $backupReady = $true
        foreach ($path in @($backupBatPath, $backupMetaPath, $backupManifestPath)) {
            Assert-WorkbenchPathType $path $false
            if (-not [IO.File]::Exists($path)) { $backupReady = $false }
        }
        try {
            $null = Read-VerifiedPublish
            $publishVerified = $true
        } catch {
            Write-Host "发布校验失败：$($_.Exception.Message)"
        }
        Write-Host "ENTRY_TARGET=$target"
        Write-Host "BACKUP_EXISTS=$backupReady"
        Write-Host "LOCK_WORKBENCH=$wbState"
        Write-Host "LOCK_TRAE_SYNC=$traeState"
        Write-Host "PUBLISH_READY=$publishVerified"
        Write-Host "REPO_ROOT=$RepoRoot"
        Write-Host "BAT_PATH=$batPath"
        Write-Host "STATE_DIR=$stateDir"
        Write-Host "PUBLISH_DIR=$PublishDir"
        Write-Host "PUBLISH_MANIFEST=$PublishManifestPath"
        Write-Host "BACKUP_DIR=$BackupDir"
        exit 0
    }

    if ($Mode -eq 'Preview') {
        $null = Read-VerifiedPublish
        $publishVerified = $true
        $previewBat = [IO.Path]::Combine($PublishDir, '启动新版工作台-预览.bat')
        $exePath = [IO.Path]::Combine($PublishDir, 'Workbench.Desktop.exe')
        $dllPath = [IO.Path]::Combine($PublishDir, 'Workbench.Desktop.dll')
        Write-Host 'PREVIEW_READY=True'
        Write-Host '预览使用隔离目录 %TEMP%\wb-cs-preview。'
        if ([IO.File]::Exists($previewBat)) { Write-Host ('推荐命令："{0}"' -f $previewBat) }
        Write-Host ('直启命令："{0}" --state-dir "%TEMP%\wb-cs-preview"' -f $exePath)
        Write-Host ('宿主兜底：在 CMD 运行 "%DOTNET_ROOT%\dotnet.exe" "{0}" --state-dir "%TEMP%\wb-cs-preview"' -f $dllPath)
        exit 0
    }

    if ($Mode -eq 'SwitchToCSharp') {
        # 完成发布预检后才可在状态目录创建文件。发布互斥保持到操作结束。
        $publishSha = Read-VerifiedPublish
        Assert-ProductionState $stateDir
        $publishVerified = $true
        Assert-EmptyBackupDir
    }
    Assert-WorkbenchPathType $stateDir $true -Required
    $workbenchHandle = Open-CutoverLock $workbenchLockPath
    Assert-WorkbenchPathType $usageDir $true -Required
    $traeHandle = Open-CutoverLock $traeSyncLockPath

    if ($Mode -eq 'SwitchToCSharp') {
        $original = Read-CurrentLauncher
        if ((Get-EntryTarget $original) -ne 'PowerShell') { throw "当前入口不是可切换的 PowerShell 入口：$batPath" }

        $cutoverId = [Guid]::NewGuid().ToString('D')
        [byte[]]$newBat = New-CSharpLauncherBatBytes $RepoRoot $PublishDir $stateDir $cutoverId
        $baseline = New-DataManifest $cutoverId $publishSha
        $baselineBytes = $utf8NoBom.GetBytes((ConvertTo-Json -InputObject $baseline -Depth 5) + "`r`n")
        $meta = [ordered]@{
            schema                = 'workbench-entry-backup-v2'
            cutoverId             = $cutoverId
            repoRoot              = $RepoRoot
            dataDir               = $stateDir
            originalBatSha256     = Get-WorkbenchSha256 -Bytes $original
            switchedBatSha256     = Get-WorkbenchSha256 -Bytes $newBat
            dataManifestSha256    = Get-WorkbenchSha256 -Bytes $baselineBytes
            publishManifestSha256 = $publishSha
        }
        Save-CutoverBackup $original $baselineBytes $meta
        try {
            Write-BytesAtomically $batPath $newBat $meta.originalBatSha256
        } catch {
            $switchWriteError = $_
            # 仅清理本次提交且入口尚未替换的备份；若入口已变更则保留备份供回退。
            try {
                $afterBytes = Read-CurrentLauncher
                if ($null -ne $afterBytes -and
                    (Get-WorkbenchSha256 -Bytes $afterBytes) -ceq $meta.originalBatSha256 -and
                    (Get-EntryTarget $afterBytes) -eq 'PowerShell' -and
                    [IO.Directory]::Exists($BackupDir)) {
                    Assert-WorkbenchPathType $BackupDir $true -Required
                    Assert-WorkbenchPathType $backupMetaPath $false -Required
                    $savedMeta = Read-WorkbenchJson $backupMetaPath
                    if ($null -ne $savedMeta -and
                        $savedMeta.cutoverId -is [string] -and
                        $savedMeta.cutoverId -ceq $cutoverId) {
                        $null = @(Get-WorkbenchTree $BackupDir)
                        [IO.Directory]::Delete($BackupDir, $true)
                        Write-Host "已清理本次未生效的切换备份：$BackupDir（入口保持原 PowerShell 脚本，可直接用同一 -BackupDir 重试）"
                    }
                }
            } catch {
                Write-Warning "清理未生效的切换备份失败，请人工核对入口脚本与 $BackupDir 后处理。$($_.Exception.Message)"
            }
            throw $switchWriteError
        }

        $sensitive = @($baseline.skipped | Where-Object { $_.reason -eq 'sensitive-excluded' })
        Write-Host "SWITCH_OK Target=CSharp BackupDir=$BackupDir CutoverId=$cutoverId OriginalSha256=$($meta.originalBatSha256) DataFiles=$($baseline.fileCount) SkippedSensitive=$($sensitive.Count)"
        exit 0
    }

    $backup = Read-VerifiedBackup
    $currentManifest = New-DataManifest $backup.Meta.cutoverId $backup.Meta.publishManifestSha256
    $diff = Compare-DataManifest $backup.Baseline $currentManifest
    if ($diff.SensitiveDelta.Count -gt 0) {
        Write-Host ('提示：敏感项路径变化（未读取内容）：{0}' -f (($diff.SensitiveDelta | Select-Object -First 10) -join ', '))
    }
    if ($diff.Changed) {
        Write-Host "切换后状态已变更（新增=$($diff.Added.Count)，修改=$($diff.Modified.Count)，删除=$($diff.Deleted.Count)）。"
        if (-not $ForceDataChanged) {
            Write-Host '拒绝回退：请按迁移方案 §6 和切换手册执行写后安全回退流程，保全最新数据并完成隔离兼容演练后再使用 -ForceDataChanged。'
            exit 3
        }
        Write-Host '已指定 -ForceDataChanged，仅恢复入口脚本。'
    }
    Write-BytesAtomically $batPath $backup.Original $backup.Meta.switchedBatSha256
    Write-Host "ROLLBACK_OK Target=PowerShell RestoredSha256=$($backup.Meta.originalBatSha256) DataChanged=$($diff.Changed) Forced=$([bool]$ForceDataChanged)"
    exit 0
} catch {
    if ($Mode -in @('Preview', 'SwitchToCSharp') -and -not $publishVerified) { Write-Host 'PREVIEW_READY=False' }
    Write-Host "操作失败：$($_.Exception.Message)"
    exit 1
} finally {
    try {
        if ($null -ne $traeHandle) { $traeHandle.Dispose() }
    } finally {
        try {
            if ($null -ne $workbenchHandle) { $workbenchHandle.Dispose() }
        } finally {
            try { Exit-WorkbenchMutex $publishMutex } finally { Exit-WorkbenchMutex $cutoverMutex }
        }
    }
}
