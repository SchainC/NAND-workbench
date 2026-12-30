# 个人工作台单一入口切换与回退工具（PowerShell <-> C# WPF）
# 退出码：0=成功，1=参数/产物/备份/状态错误，2=锁文件被占用，3=切换后 data/ 已变更且未传 -ForceDataChanged
param(
    [ValidateSet('Status', 'Preview', 'SwitchToCSharp', 'RollbackToPs')]
    [string]$Mode = 'Status',
    [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$PublishDir = '',
    [string]$BackupDir = '',
    [switch]$ForceDataChanged
)

$ErrorActionPreference = 'Stop'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$strictUtf8 = New-Object System.Text.UTF8Encoding($false, $true)

$RepoRoot = [IO.Path]::GetFullPath($RepoRoot)
if ([string]::IsNullOrWhiteSpace($PublishDir)) {
    $PublishDir = Join-Path $RepoRoot 'dist\workbench-desktop'
} elseif (-not [IO.Path]::IsPathRooted($PublishDir)) {
    $PublishDir = Join-Path $RepoRoot $PublishDir
}
$PublishDir = [IO.Path]::GetFullPath($PublishDir)

if ([string]::IsNullOrWhiteSpace($BackupDir)) {
    $BackupDir = Join-Path $RepoRoot 'tmp\cutover-backup'
} elseif (-not [IO.Path]::IsPathRooted($BackupDir)) {
    $BackupDir = Join-Path $RepoRoot $BackupDir
}
$BackupDir = [IO.Path]::GetFullPath($BackupDir)

$batPath = Join-Path $RepoRoot '启动个人工作台.bat'
$dataDir = Join-Path $RepoRoot 'data'
$workbenchLockPath = Join-Path $dataDir '.workbench.lock'
$traeSyncLockPath = Join-Path (Join-Path $dataDir 'usage') 'trae-sync.lock'

$backupBatPath = Join-Path $BackupDir '启动个人工作台.bat.bak'
$backupMetaPath = Join-Path $BackupDir 'backup-meta.json'
$backupManifestPath = Join-Path $BackupDir 'data-manifest.json'

$requiredPublishFiles = @(
    'Workbench.Desktop.exe',
    'Workbench.Desktop.dll',
    'Assets\Fonts\LICENSE.txt'
)

function Get-FileSha256Hex([string]$Path) {
    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $fs = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            $hash = $sha256.ComputeHash($fs)
        } finally {
            $fs.Dispose()
        }
        return ([BitConverter]::ToString($hash) -replace '-', '').ToUpperInvariant()
    } finally {
        $sha256.Dispose()
    }
}

function Test-LockFileHeld([string]$Path) {
    if (-not [IO.File]::Exists($Path)) {
        return [pscustomobject]@{
            Path   = $Path
            Exists = $false
            Held   = $false
            Detail = '不存在'
        }
    }
    try {
        $fs = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $fs.Dispose()
        return [pscustomobject]@{
            Path   = $Path
            Exists = $true
            Held   = $false
            Detail = '存在但未占用'
        }
    } catch [IO.IOException] {
        return [pscustomobject]@{
            Path   = $Path
            Exists = $true
            Held   = $true
            Detail = $_.Exception.Message
        }
    } catch [UnauthorizedAccessException] {
        return [pscustomobject]@{
            Path   = $Path
            Exists = $true
            Held   = $true
            Detail = $_.Exception.Message
        }
    }
}

function Get-LockStates {
    return [pscustomobject]@{
        Workbench = Test-LockFileHeld $workbenchLockPath
        TraeSync  = Test-LockFileHeld $traeSyncLockPath
    }
}

function Assert-LocksReleased {
    $locks = Get-LockStates
    $heldList = New-Object System.Collections.Generic.List[string]
    if ($locks.Workbench.Held) { $heldList.Add("data\.workbench.lock（$($locks.Workbench.Detail)）") }
    if ($locks.TraeSync.Held) { $heldList.Add("data\usage\trae-sync.lock（$($locks.TraeSync.Detail)）") }
    if ($heldList.Count -gt 0) {
        Write-Host ("拒绝执行：检测到锁文件仍被占用 -> {0}" -f ($heldList -join '；'))
        Write-Host '请先完全退出工作台及相关同步进程，确认锁释放后再重试。'
        exit 2
    }
}

function Get-EntryTarget([string]$Path) {
    if (-not [IO.File]::Exists($Path)) {
        return 'Missing'
    }
    $bytes = [IO.File]::ReadAllBytes($Path)
    $body = $bytes
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
        $body = $bytes[3..($bytes.Length - 1)]
    }
    $text = $strictUtf8.GetString($body)
    if ($text -match 'Workbench\.Desktop\.(exe|dll)' -or $text -match 'WB_ENTRY_TARGET=CSharp') {
        return 'CSharp'
    }
    if ($text -match 'app\\WorkbenchWpf\.ps1') {
        return 'PowerShell'
    }
    return 'Unknown'
}

function Test-PublishReadiness([string]$Dir) {
    $missing = New-Object System.Collections.Generic.List[string]
    if (-not [IO.Directory]::Exists($Dir)) {
        foreach ($rel in $requiredPublishFiles) { $missing.Add($rel) }
    } else {
        foreach ($rel in $requiredPublishFiles) {
            if (-not [IO.File]::Exists((Join-Path $Dir $rel))) {
                $missing.Add($rel)
            }
        }
    }
    return [pscustomobject]@{
        Directory = $Dir
        Ready     = ($missing.Count -eq 0)
        Missing   = [string[]]$missing.ToArray()
    }
}

function Test-BackupExists {
    return ([IO.File]::Exists($backupBatPath) -and
            [IO.File]::Exists($backupMetaPath) -and
            [IO.File]::Exists($backupManifestPath))
}

function Write-BytesAtomically([string]$TargetPath, [byte[]]$Bytes) {
    $parent = Split-Path -Parent $TargetPath
    if (-not [IO.Directory]::Exists($parent)) {
        [void][IO.Directory]::CreateDirectory($parent)
    }
    $tmpPath = Join-Path $parent ('.' + (Split-Path -Leaf $TargetPath) + '.' + [Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        $fs = New-Object System.IO.FileStream($tmpPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            $fs.Write($Bytes, 0, $Bytes.Length)
            $fs.Flush($true)
        } finally {
            $fs.Dispose()
        }
        if ([IO.File]::Exists($TargetPath)) {
            [IO.File]::Replace($tmpPath, $TargetPath, [NullString]::Value, $true)
        } else {
            [IO.File]::Move($tmpPath, $TargetPath)
        }
    } finally {
        if ([IO.File]::Exists($tmpPath)) {
            Remove-Item -LiteralPath $tmpPath -Force -ErrorAction SilentlyContinue
        }
    }
}

function New-DataManifest([string]$RootDataDir) {
    $fileList = New-Object System.Collections.Generic.List[object]
    $skippedList = New-Object System.Collections.Generic.List[object]
    $totalBytes = [long]0
    $exists = [IO.Directory]::Exists($RootDataDir)

    if ($exists) {
        [System.IO.FileInfo[]]$allFiles = @(Get-ChildItem -LiteralPath $RootDataDir -Recurse -File -Force)
        if ($allFiles.Length -gt 1) {
            [Array]::Sort($allFiles, [System.Comparison[System.IO.FileInfo]]{
                param($a, $b)
                $ra = $a.FullName.Substring($RootDataDir.Length).TrimStart('\')
                $rb = $b.FullName.Substring($RootDataDir.Length).TrimStart('\')
                return [StringComparer]::OrdinalIgnoreCase.Compare($ra, $rb)
            })
        }
        $sha256 = [System.Security.Cryptography.SHA256]::Create()
        try {
            foreach ($file in $allFiles) {
                $rel = $file.FullName.Substring($RootDataDir.Length).TrimStart('\')
                $parts = $rel -split '\\'
                $name = $file.Name

                # 严禁读取或复制凭证与浏览器配置文件内容
                if ($name -ieq 'trae-credentials.json' -or
                    $parts -contains 'trae-browser-profile' -or
                    $name -ilike '*credential*') {
                    $skippedList.Add([ordered]@{
                        path   = $rel
                        reason = 'sensitive-excluded'
                    })
                    continue
                }

                # 锁文件属于运行期瞬态标记，不计入业务数据变更基线
                if ($name -ilike '*.lock') {
                    $skippedList.Add([ordered]@{
                        path   = $rel
                        reason = 'lock-file-excluded'
                    })
                    continue
                }

                $fs = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
                try {
                    $hash = $sha256.ComputeHash($fs)
                } finally {
                    $fs.Dispose()
                }
                $hashHex = ([BitConverter]::ToString($hash) -replace '-', '').ToUpperInvariant()
                $totalBytes += [long]$file.Length
                $fileList.Add([ordered]@{
                    path   = $rel
                    size   = [long]$file.Length
                    sha256 = $hashHex
                })
            }
        } finally {
            $sha256.Dispose()
        }
    }

    return [ordered]@{
        schema        = 'workbench-data-manifest-v1'
        generatedUtc  = [DateTime]::UtcNow.ToString('o')
        dataDir       = $RootDataDir
        dataDirExists = [bool]$exists
        fileCount     = [int]$fileList.Count
        totalBytes    = [long]$totalBytes
        files         = [object[]]$fileList.ToArray()
        skipped       = [object[]]$skippedList.ToArray()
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

function Format-CSharpDirExpr([string]$Root, [string]$PubDir) {
    $rootNorm = $Root.TrimEnd('\') + '\'
    $pubNorm = $PubDir.TrimEnd('\') + '\'
    if ($pubNorm.StartsWith($rootNorm, [StringComparison]::OrdinalIgnoreCase)) {
        $rel = $pubNorm.Substring($rootNorm.Length)
        return "%WB_APP%$rel"
    }
    return $pubNorm
}

function New-CSharpLauncherBatBytes([string]$Root, [string]$PubDir) {
    $csDirExpr = Format-CSharpDirExpr $Root $PubDir
    $lines = @(
        '@echo off',
        'setlocal EnableExtensions',
        'rem WB_ENTRY_TARGET=CSharp',
        'set "WB_APP=%~dp0"',
        "set `"WB_CS_DIR=$csDirExpr`"",
        'if defined DOTNET_ROOT (set "WB_DOTNET=%DOTNET_ROOT%\dotnet.exe") else (set "WB_DOTNET=F:\dotnet\dotnet.exe")',
        'if "%WB_USE_DOTNET_HOST%"=="1" goto :use_dotnet',
        'if not exist "%WB_CS_DIR%Workbench.Desktop.exe" goto :missing_app',
        '"%WB_CS_DIR%Workbench.Desktop.exe" --state-dir "%WB_APP%data" %*',
        'set "WB_RC=%ERRORLEVEL%"',
        'goto :handle_rc',
        '',
        ':use_dotnet',
        'if not exist "%WB_DOTNET%" goto :missing_dotnet',
        'if not exist "%WB_CS_DIR%Workbench.Desktop.dll" goto :missing_app',
        '"%WB_DOTNET%" "%WB_CS_DIR%Workbench.Desktop.dll" --state-dir "%WB_APP%data" %*',
        'set "WB_RC=%ERRORLEVEL%"',
        'goto :handle_rc',
        '',
        ':handle_rc',
        'if "%WB_RC%"=="0" exit /b 0',
        'if "%WB_RC%"=="5" exit /b 0',
        'chcp 65001 >nul',
        'echo.',
        'echo   个人工作台 C# 桌面版异常退出（退出码 %WB_RC%）。',
        'echo   如需回退，请先确认工作台及同步进程已退出且锁文件已释放，再按切换手册执行回退。',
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

function Write-StatusOutput {
    $target = Get-EntryTarget $batPath
    $locks = Get-LockStates
    $pub = Test-PublishReadiness $PublishDir
    $backupReady = Test-BackupExists
    $wbState = if ($locks.Workbench.Held) { 'HELD' } else { 'FREE' }
    $traeState = if ($locks.TraeSync.Held) { 'HELD' } else { 'FREE' }

    Write-Host "ENTRY_TARGET=$target"
    Write-Host "BACKUP_EXISTS=$backupReady"
    Write-Host "LOCK_WORKBENCH=$wbState"
    Write-Host "LOCK_TRAE_SYNC=$traeState"
    Write-Host "PUBLISH_READY=$($pub.Ready)"
    Write-Host "REPO_ROOT=$RepoRoot"
    Write-Host "BAT_PATH=$batPath"
    Write-Host "PUBLISH_DIR=$PublishDir"
    Write-Host "BACKUP_DIR=$BackupDir"
    if ($locks.Workbench.Held) { Write-Host "提示：data\.workbench.lock 被占用（$($locks.Workbench.Detail)）" }
    if ($locks.TraeSync.Held) { Write-Host "提示：data\usage\trae-sync.lock 被占用（$($locks.TraeSync.Detail)）" }
    if (-not $pub.Ready) { Write-Host ("提示：发布产物缺失 -> {0}" -f ($pub.Missing -join ', ')) }
    if ($env:PERSONAL_WORKBENCH_STATE_DIR) {
        Write-Host "提示：当前环境变量 PERSONAL_WORKBENCH_STATE_DIR=$($env:PERSONAL_WORKBENCH_STATE_DIR)（本工具锁检查与快照仅针对 $dataDir）"
    }
}

switch ($Mode) {
    'Status' {
        Write-StatusOutput
        exit 0
    }

    'Preview' {
        $pub = Test-PublishReadiness $PublishDir
        if (-not $pub.Ready) {
            Write-Host ("预览检查失败：发布产物缺失 -> {0}" -f ($pub.Missing -join ', '))
            exit 1
        }
        $exePath = Join-Path $PublishDir 'Workbench.Desktop.exe'
        $dllPath = Join-Path $PublishDir 'Workbench.Desktop.dll'
        $previewBat = Join-Path $PublishDir '启动新版工作台-预览.bat'
        Write-Host 'PREVIEW_READY=True'
        Write-Host "说明：以下预览命令仅使用隔离目录 %TEMP%\wb-cs-preview，不会修改 $batPath 或 $dataDir。"
        if ([IO.File]::Exists($previewBat)) {
            Write-Host ("推荐命令：`"{0}`"" -f $previewBat)
        }
        Write-Host ("直启命令：`"{0}`" --state-dir `"%TEMP%\wb-cs-preview`"" -f $exePath)
        Write-Host ("宿主兜底：set `"WB_USE_DOTNET_HOST=1`" && `"%DOTNET_ROOT%\dotnet.exe`" `"{0}`" --state-dir `"%TEMP%\wb-cs-preview`"" -f $dllPath)
        exit 0
    }

    'SwitchToCSharp' {
        $pub = Test-PublishReadiness $PublishDir
        if (-not $pub.Ready) {
            Write-Host ("拒绝切换：发布产物缺失 -> {0}" -f ($pub.Missing -join ', '))
            exit 1
        }

        Assert-LocksReleased

        $currentTarget = Get-EntryTarget $batPath
        if ($currentTarget -eq 'Missing') {
            Write-Host "拒绝切换：未找到入口脚本 $batPath"
            exit 1
        }
        if ($currentTarget -eq 'CSharp') {
            Write-Host '拒绝切换：当前入口已指向 C# 版本，为避免覆盖原始 PowerShell 备份，请勿重复切换。'
            exit 1
        }
        if ($currentTarget -eq 'Unknown') {
            Write-Host "拒绝切换：无法识别当前 $batPath 的入口目标，请人工检查后再操作。"
            exit 1
        }

        [void][IO.Directory]::CreateDirectory($BackupDir)
        $origBytes = [IO.File]::ReadAllBytes($batPath)
        $origSha256 = Get-FileSha256Hex $batPath

        Write-BytesAtomically $backupBatPath $origBytes
        $dataManifest = New-DataManifest $dataDir
        $sensitiveSkipped = @($dataManifest.skipped | Where-Object { $_.reason -eq 'sensitive-excluded' })
        if ($sensitiveSkipped.Count -gt 0) {
            Write-Host "注意：已跳过 $($sensitiveSkipped.Count) 个敏感文件/目录项（未读取内容，也未复制到备份目录）。"
        }

        $manifestJson = (ConvertTo-Json -InputObject $dataManifest -Depth 5) + "`r`n"
        Write-BytesAtomically $backupManifestPath ($utf8NoBom.GetBytes($manifestJson))

        $meta = [ordered]@{
            schema              = 'workbench-entry-backup-v1'
            createdUtc          = [DateTime]::UtcNow.ToString('o')
            repoRoot            = $RepoRoot
            publishDir          = $PublishDir
            originalBatPath     = $batPath
            backupBatPath       = $backupBatPath
            originalBatSha256   = $origSha256
            originalBatSize     = [long]$origBytes.Length
            originalEntryTarget = $currentTarget
            dataManifestPath    = $backupManifestPath
        }
        $metaJson = (ConvertTo-Json -InputObject $meta -Depth 4) + "`r`n"
        Write-BytesAtomically $backupMetaPath ($utf8NoBom.GetBytes($metaJson))

        $newBatBytes = New-CSharpLauncherBatBytes $RepoRoot $PublishDir
        Write-BytesAtomically $batPath $newBatBytes

        Write-Host ("SWITCH_OK Target=CSharp BackupDir={0} OriginalSha256={1} DataFiles={2} SkippedSensitive={3}" -f $BackupDir, $origSha256, $dataManifest.fileCount, $sensitiveSkipped.Count)
        exit 0
    }

    'RollbackToPs' {
        Assert-LocksReleased

        if (-not (Test-BackupExists)) {
            Write-Host "拒绝回退：备份目录缺少必要文件（$backupBatPath、$backupMetaPath 或 $backupManifestPath）。"
            exit 1
        }

        $meta = [IO.File]::ReadAllText($backupMetaPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
        $baselineManifest = [IO.File]::ReadAllText($backupManifestPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
        $backupBytes = [IO.File]::ReadAllBytes($backupBatPath)
        $actualBackupSha = Get-FileSha256Hex $backupBatPath
        if ($meta.originalBatSha256 -and ($actualBackupSha -cne [string]$meta.originalBatSha256)) {
            Write-Host "拒绝回退：备份脚本 SHA-256 校验失败（期望 $($meta.originalBatSha256)，实际 $actualBackupSha）。"
            exit 1
        }

        $currentManifest = New-DataManifest $dataDir
        $diff = Compare-DataManifest $baselineManifest $currentManifest
        if ($diff.SensitiveDelta.Count -gt 0) {
            Write-Host ("提示：检测到敏感项路径变化（未读取内容）：{0}" -f (($diff.SensitiveDelta | Select-Object -First 10) -join ', '))
        }

        if ($diff.Changed) {
            $sampleList = New-Object System.Collections.Generic.List[string]
            foreach ($p in ($diff.Added | Select-Object -First 5)) { $sampleList.Add("新增:$p") }
            foreach ($p in ($diff.Modified | Select-Object -First 5)) { $sampleList.Add("修改:$p") }
            foreach ($p in ($diff.Deleted | Select-Object -First 5)) { $sampleList.Add("删除:$p") }

            Write-Host ("警告：检测到切换后 data/ 已发生变化（新增=$($diff.Added.Count)，修改=$($diff.Modified.Count)，删除=$($diff.Deleted.Count)）。")
            if ($sampleList.Count -gt 0) {
                Write-Host ("变更示例：{0}" -f ($sampleList -join '；'))
            }

            if (-not $ForceDataChanged) {
                Write-Host '拒绝盲目回退！请按迁移方案 §6 写后安全回退流程操作：'
                Write-Host '  1. 确认新版进程已彻底退出，且 data\.workbench.lock 与 data\usage\trae-sync.lock 已释放；'
                Write-Host '  2. 先完整保全切换后的最新 data/ 快照，严禁用切换前备份直接覆盖新数据；'
                Write-Host '  3. 在独立副本中验证旧版 PowerShell 工作台与最新数据的双向读写兼容；'
                Write-Host '  4. 若存在结构损坏或格式差异，按稳定 ID 与三方差异核对增删改、提醒记录与游标，由所有者确认取舍；'
                Write-Host '  5. 完成上述核对后，如需仅切回入口脚本（不改动 data/），请显式附加 -ForceDataChanged 重试。'
                exit 3
            }

            Write-Host '已指定 -ForceDataChanged：仅原子恢复入口脚本，data/ 目录保持原状，请确保已保全最新数据快照并完成兼容验证。'
        }

        Write-BytesAtomically $batPath $backupBytes
        $restoredSha = Get-FileSha256Hex $batPath
        if ($restoredSha -cne $actualBackupSha) {
            Write-Host "回退校验失败：恢复后脚本 SHA-256 与备份不一致（$restoredSha != $actualBackupSha）。"
            exit 1
        }

        Write-Host ("ROLLBACK_OK Target=PowerShell RestoredSha256={0} DataChanged={1} Forced={2}" -f $restoredSha, $diff.Changed, [bool]$ForceDataChanged)
        exit 0
    }
}
