# 入口切换、发布清单与回退安全测试（完全隔离在 %TEMP%，绝不触碰仓库入口或 data/）
$ErrorActionPreference = 'Stop'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$strictUtf8 = New-Object System.Text.UTF8Encoding($false, $true)

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$publishScript = Join-Path $repoRoot 'tools\publish-desktop.ps1'
$switchScript = Join-Path $repoRoot 'tools\switch-workbench-entry.ps1'
$sourceBat = Join-Path $repoRoot '启动个人工作台.bat'

$tempRoot = Join-Path $env:TEMP ('wb-cutover-test-' + [Guid]::NewGuid().ToString('N'))
$failures = New-Object System.Collections.Generic.List[string]

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) {
        throw "断言失败：$Message"
    }
}

function Test-HasUtf8Bom([byte[]]$Bytes) {
    return ($Bytes.Length -ge 3 -and $Bytes[0] -eq 0xEF -and $Bytes[1] -eq 0xBB -and $Bytes[2] -eq 0xBF)
}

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

function Invoke-PsScript([string]$ScriptPath, [string[]]$ScriptArgs) {
    $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $escapedScript = $ScriptPath -replace "'", "''"
    $cmdBody = "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; & '$escapedScript'"
    foreach ($a in $ScriptArgs) {
        if ($a -match '^-[A-Za-z]') {
            $cmdBody += " $a"
        } else {
            $escapedArg = $a -replace "'", "''"
            $cmdBody += " '$escapedArg'"
        }
    }
    $cmdBody += '; exit $LASTEXITCODE'

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $psExe
    $psi.Arguments = "-NoProfile -ExecutionPolicy Bypass -Command `"$cmdBody`""
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = $utf8NoBom
    $psi.StandardErrorEncoding = $utf8NoBom

    $proc = [System.Diagnostics.Process]::Start($psi)
    $proc.StandardInput.Close()
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    $errTask = $proc.StandardError.ReadToEndAsync()
    $proc.WaitForExit()
    return [pscustomobject]@{
        ExitCode = $proc.ExitCode
        Output   = ($outTask.Result + $errTask.Result)
    }
}

function New-FakeRepo([string]$Name) {
    $root = Join-Path $tempRoot $Name
    $dataDir = Join-Path $root 'data'
    $usageDir = Join-Path $dataDir 'usage'
    $profileDir = Join-Path $usageDir 'trae-browser-profile'
    [void][IO.Directory]::CreateDirectory($profileDir)

    $origBytes = [IO.File]::ReadAllBytes($sourceBat)
    [IO.File]::WriteAllBytes((Join-Path $root '启动个人工作台.bat'), $origBytes)
    [IO.File]::WriteAllText((Join-Path $dataDir 'state.json'), '{"version":1,"items":[{"id":"t1","title":"示例"}]}', $utf8NoBom)
    [IO.File]::WriteAllText((Join-Path $dataDir 'links.json'), '{"version":1,"groups":[]}', $utf8NoBom)
    # 放入合成敏感文件，确认不会被复制到备份或读取内容
    [IO.File]::WriteAllText((Join-Path $usageDir 'trae-credentials.json'), '{"secret":"SYNTHETIC_DO_NOT_COPY"}', $utf8NoBom)
    [IO.File]::WriteAllText((Join-Path $profileDir 'cookies.dat'), 'SYNTHETIC_PROFILE_DATA', $utf8NoBom)
    return $root
}

function Test-ByteArrayEqual([byte[]]$A, [byte[]]$B) {
    if ($A.Length -ne $B.Length) { return $false }
    for ($i = 0; $i -lt $A.Length; $i++) {
        if ($A[$i] -ne $B[$i]) { return $false }
    }
    return $true
}

function Run-Case([string]$Name, [scriptblock]$Body) {
    try {
        & $Body
        Write-Host "[PASS] $Name"
    } catch {
        $msg = $_.Exception.Message
        $failures.Add("${Name}: $msg")
        Write-Host "[FAIL] $Name -> $msg"
    }
}

try {
    [void][IO.Directory]::CreateDirectory($tempRoot)
    $pubDir = Join-Path $tempRoot 'publish-out'
    $manifestPath = Join-Path $tempRoot 'publish-manifest.json'
    $origRepoBatBytes = [IO.File]::ReadAllBytes($sourceBat)

    # 1. publish-desktop.ps1 -ManifestPath
    Run-Case 'publish-desktop-manifest' {
        $res = Invoke-PsScript $publishScript @('-Configuration', 'Release', '-OutputDir', $pubDir, '-ManifestPath', $manifestPath)
        Assert-True ($res.ExitCode -eq 0) "发布失败（退出码 $($res.ExitCode)）：$($res.Output)"
        Assert-True ($res.Output -match 'PUBLISH_OK Files=(\d+) TotalMB=([\d\.]+) Mode=FrameworkDependent') "缺少预期 PUBLISH_OK 行：$($res.Output)"
        $reportedFiles = [int]$Matches[1]

        Assert-True ([IO.File]::Exists($manifestPath)) '未生成 manifest 文件'
        $manifestInside = $manifestPath.StartsWith(($pubDir.TrimEnd('\') + '\'), [StringComparison]::OrdinalIgnoreCase)
        Assert-True (-not $manifestInside) 'manifest 不应落在发布输出目录内'

        $manifestBytes = [IO.File]::ReadAllBytes($manifestPath)
        Assert-True (-not (Test-HasUtf8Bom $manifestBytes)) 'manifest 不应包含 UTF-8 BOM'
        $manifest = $strictUtf8.GetString($manifestBytes) | ConvertFrom-Json

        Assert-True ([string]$manifest.mode -ceq 'FrameworkDependent') "manifest.mode=$($manifest.mode)"
        Assert-True ([string]$manifest.configuration -ceq 'Release') "manifest.configuration=$($manifest.configuration)"
        Assert-True (-not [string]::IsNullOrWhiteSpace([string]$manifest.generatedUtc)) 'manifest.generatedUtc 为空'

        $diskFiles = @(Get-ChildItem -LiteralPath $pubDir -Recurse -File)
        Assert-True ($diskFiles.Count -eq $reportedFiles) "磁盘文件数($($diskFiles.Count)) != PUBLISH_OK($reportedFiles)"
        Assert-True ([int]$manifest.fileCount -eq $diskFiles.Count) "manifest.fileCount($($manifest.fileCount)) != 磁盘文件数($($diskFiles.Count))"

        $diskBytes = [long]0
        foreach ($f in $diskFiles) { $diskBytes += [long]$f.Length }
        Assert-True ([long]$manifest.totalBytes -eq $diskBytes) "manifest.totalBytes($($manifest.totalBytes)) != 磁盘总字节($diskBytes)"

        $entries = @($manifest.files)
        Assert-True ($entries.Count -eq $diskFiles.Count) 'manifest.files 条目数不一致'
        $prevPath = ''
        foreach ($e in $entries) {
            $rel = [string]$e.path
            if ($prevPath) {
                Assert-True ([StringComparer]::OrdinalIgnoreCase.Compare($prevPath, $rel) -lt 0) "manifest.files 未排序：$prevPath vs $rel"
            }
            $prevPath = $rel
            $full = Join-Path $pubDir $rel
            Assert-True ([IO.File]::Exists($full)) "manifest 文件不存在：$rel"
            $fi = New-Object System.IO.FileInfo($full)
            Assert-True ([long]$e.size -eq [long]$fi.Length) "大小不匹配：$rel"
            $actualHash = Get-FileSha256Hex $full
            Assert-True ([string]$e.sha256 -ceq $actualHash) "SHA-256 不匹配：$rel"
        }

        $allEntries = @(Get-ChildItem -LiteralPath $pubDir -Recurse -Force)
        foreach ($item in $allEntries) {
            $rel = $item.FullName.Substring($pubDir.Length).TrimStart('\')
            $parts = $rel -split '\\'
            Assert-True (-not ($parts -contains 'data')) "禁止带入 data/：$rel"
            Assert-True ($item.Name -ine 'trae-credentials.json') "禁止带入 trae-credentials.json：$rel"
            Assert-True ($item.Name -ine 'trae-browser-profile') "禁止带入 trae-browser-profile：$rel"
            Assert-True (-not ($item.Name -ilike '*credential*')) "禁止带入 *credential*：$rel"
            Assert-True (-not ($item.Name -ilike '*.lock')) "禁止带入 *.lock：$rel"
            Assert-True ($item.Name -ine 'usage.db') "禁止带入 usage.db：$rel"
        }
    }

    $fakeRepo = New-FakeRepo 'repo-main'
    $backupDir = Join-Path $tempRoot 'backup-main'
    $fakeBat = Join-Path $fakeRepo '启动个人工作台.bat'
    $origFakeBatBytes = [IO.File]::ReadAllBytes($fakeBat)

    # 2. Status (PowerShell)
    Run-Case 'status-powershell' {
        $res = Invoke-PsScript $switchScript @('-Mode', 'Status', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir)
        Assert-True ($res.ExitCode -eq 0) "Status 失败：$($res.Output)"
        Assert-True ($res.Output -match 'ENTRY_TARGET=PowerShell') "期望 ENTRY_TARGET=PowerShell：$($res.Output)"
        Assert-True ($res.Output -match 'BACKUP_EXISTS=False') "期望 BACKUP_EXISTS=False：$($res.Output)"
        Assert-True ($res.Output -match 'LOCK_WORKBENCH=FREE') "期望 LOCK_WORKBENCH=FREE：$($res.Output)"
        Assert-True ($res.Output -match 'LOCK_TRAE_SYNC=FREE') "期望 LOCK_TRAE_SYNC=FREE：$($res.Output)"
        Assert-True ($res.Output -match 'PUBLISH_READY=True') "期望 PUBLISH_READY=True：$($res.Output)"
    }

    # 3. Preview (leaves BAT unchanged)
    Run-Case 'preview-no-change' {
        $res = Invoke-PsScript $switchScript @('-Mode', 'Preview', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir)
        Assert-True ($res.ExitCode -eq 0) "Preview 失败：$($res.Output)"
        Assert-True ($res.Output -match 'PREVIEW_READY=True') "缺少 PREVIEW_READY=True：$($res.Output)"
        Assert-True ($res.Output -match 'wb-cs-preview') "缺少隔离预览目录：$($res.Output)"
        $afterBytes = [IO.File]::ReadAllBytes($fakeBat)
        Assert-True (Test-ByteArrayEqual $origFakeBatBytes $afterBytes) 'Preview 不得修改 启动个人工作台.bat'
    }

    # 4. Active .workbench.lock & trae-sync.lock refusal on SwitchToCSharp
    Run-Case 'lock-refusal-switch' {
        $wbLock = Join-Path $fakeRepo 'data\.workbench.lock'
        $fs = [IO.File]::Open($wbLock, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        try {
            $statusRes = Invoke-PsScript $switchScript @('-Mode', 'Status', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir)
            Assert-True ($statusRes.Output -match 'LOCK_WORKBENCH=HELD') "Status 未检测到 .workbench.lock 占用：$($statusRes.Output)"

            $res = Invoke-PsScript $switchScript @('-Mode', 'SwitchToCSharp', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir)
            Assert-True ($res.ExitCode -eq 2) "占用 .workbench.lock 时 SwitchToCSharp 应返回 2，实际 $($res.ExitCode)：$($res.Output)"
            Assert-True (Test-ByteArrayEqual $origFakeBatBytes ([IO.File]::ReadAllBytes($fakeBat))) '被拒绝切换时 BAT 不应被修改'
        } finally {
            $fs.Dispose()
            Remove-Item -LiteralPath $wbLock -Force -ErrorAction SilentlyContinue
        }

        $syncLock = Join-Path $fakeRepo 'data\usage\trae-sync.lock'
        $fs2 = [IO.File]::Open($syncLock, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            $res2 = Invoke-PsScript $switchScript @('-Mode', 'SwitchToCSharp', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir)
            Assert-True ($res2.ExitCode -eq 2) "占用 trae-sync.lock 时 SwitchToCSharp 应返回 2，实际 $($res2.ExitCode)：$($res2.Output)"
        } finally {
            $fs2.Dispose()
            Remove-Item -LiteralPath $syncLock -Force -ErrorAction SilentlyContinue
        }
    }

    # 5. SwitchToCSharp
    Run-Case 'switch-to-csharp' {
        $res = Invoke-PsScript $switchScript @('-Mode', 'SwitchToCSharp', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir)
        Assert-True ($res.ExitCode -eq 0) "SwitchToCSharp 失败：$($res.Output)"
        Assert-True ($res.Output -match 'SWITCH_OK Target=CSharp') "缺少 SWITCH_OK：$($res.Output)"

        $bakBat = Join-Path $backupDir '启动个人工作台.bat.bak'
        $metaFile = Join-Path $backupDir 'backup-meta.json'
        $dataManFile = Join-Path $backupDir 'data-manifest.json'
        Assert-True ([IO.File]::Exists($bakBat)) '缺少 BAT 备份文件'
        Assert-True ([IO.File]::Exists($metaFile)) '缺少 backup-meta.json'
        Assert-True ([IO.File]::Exists($dataManFile)) '缺少 data-manifest.json'
        Assert-True (Test-ByteArrayEqual $origFakeBatBytes ([IO.File]::ReadAllBytes($bakBat))) 'BAT 备份内容与原文件不一致'

        # 确认备份目录不含任何凭证内容或文件副本
        $backupEntries = @(Get-ChildItem -LiteralPath $backupDir -Recurse -Force)
        foreach ($be in $backupEntries) {
            Assert-True ($be.Name -ine 'trae-credentials.json') '备份目录不应包含 trae-credentials.json'
            Assert-True ($be.Name -ine 'trae-browser-profile') '备份目录不应包含 trae-browser-profile'
            Assert-True ($be.Name -ine 'cookies.dat') '备份目录不应包含浏览器配置副本'
        }
        $dataManText = [IO.File]::ReadAllText($dataManFile, [Text.Encoding]::UTF8)
        Assert-True ($dataManText -notmatch 'SYNTHETIC_DO_NOT_COPY') 'data-manifest.json 不得包含凭证内容'
        Assert-True ($dataManText -notmatch 'SYNTHETIC_PROFILE_DATA') 'data-manifest.json 不得包含浏览器配置内容'
        $dataManObj = $dataManText | ConvertFrom-Json
        Assert-True (@($dataManObj.skipped | Where-Object { $_.reason -eq 'sensitive-excluded' }).Count -eq 2) '应显式记录 2 个跳过敏感项'

        # 校验切换后的 BAT
        $switchedBytes = [IO.File]::ReadAllBytes($fakeBat)
        Assert-True (-not (Test-HasUtf8Bom $switchedBytes)) '切换后的 BAT 不应包含 UTF-8 BOM'
        $switchedText = $strictUtf8.GetString($switchedBytes)
        Assert-True ($switchedText -match 'Workbench\.Desktop\.exe') '缺少 Workbench.Desktop.exe'
        Assert-True ($switchedText -match 'Workbench\.Desktop\.dll') '缺少 Workbench.Desktop.dll'
        Assert-True ($switchedText -match 'WB_USE_DOTNET_HOST') '缺少 WB_USE_DOTNET_HOST 回退支持'
        Assert-True ($switchedText -match '--state-dir "%WB_APP%data"') '缺少 --state-dir "%WB_APP%data"'
        Assert-True ($switchedText -match 'if "%WB_RC%"=="5" exit /b 0') '缺少重复实例退出码 5 干净退出处理'

        # Status 报告 CSharp
        $statusRes = Invoke-PsScript $switchScript @('-Mode', 'Status', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir)
        Assert-True ($statusRes.Output -match 'ENTRY_TARGET=CSharp') "切换后 Status 应为 CSharp：$($statusRes.Output)"
        Assert-True ($statusRes.Output -match 'BACKUP_EXISTS=True') "切换后 BACKUP_EXISTS 应为 True：$($statusRes.Output)"

        # 禁止重复切换覆盖原始 PS 备份
        $dupRes = Invoke-PsScript $switchScript @('-Mode', 'SwitchToCSharp', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir)
        Assert-True ($dupRes.ExitCode -ne 0) '重复 SwitchToCSharp 应被拒绝'
        Assert-True (Test-ByteArrayEqual $origFakeBatBytes ([IO.File]::ReadAllBytes($bakBat))) '重复切换不得覆盖原始 BAT 备份'
    }

    # 6. Active .workbench.lock refusal on RollbackToPs
    Run-Case 'lock-refusal-rollback' {
        $wbLock = Join-Path $fakeRepo 'data\.workbench.lock'
        $fs = [IO.File]::Open($wbLock, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        try {
            $res = Invoke-PsScript $switchScript @('-Mode', 'RollbackToPs', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir)
            Assert-True ($res.ExitCode -eq 2) "占用 .workbench.lock 时 RollbackToPs 应返回 2，实际 $($res.ExitCode)：$($res.Output)"
            $txt = [IO.File]::ReadAllText($fakeBat, [Text.Encoding]::UTF8)
            Assert-True ($txt -match 'Workbench\.Desktop\.exe') '被拒绝回退时 BAT 应仍指向 CSharp'
        } finally {
            $fs.Dispose()
            Remove-Item -LiteralPath $wbLock -Force -ErrorAction SilentlyContinue
        }
    }

    # 7. Pre-write RollbackToPs byte-for-byte restoration
    Run-Case 'rollback-pre-write-exact' {
        $res = Invoke-PsScript $switchScript @('-Mode', 'RollbackToPs', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir)
        Assert-True ($res.ExitCode -eq 0) "写前回退失败：$($res.Output)"
        Assert-True ($res.Output -match 'ROLLBACK_OK Target=PowerShell') "缺少 ROLLBACK_OK：$($res.Output)"
        Assert-True (Test-ByteArrayEqual $origFakeBatBytes ([IO.File]::ReadAllBytes($fakeBat))) '回退后的 BAT 未与原文件逐字节一致'

        $statusRes = Invoke-PsScript $switchScript @('-Mode', 'Status', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir)
        Assert-True ($statusRes.Output -match 'ENTRY_TARGET=PowerShell') "回退后 Status 应为 PowerShell：$($statusRes.Output)"
    }

    # 8. Post-write data/ change refusal + -ForceDataChanged override
    Run-Case 'rollback-post-write-guard' {
        $swRes = Invoke-PsScript $switchScript @('-Mode', 'SwitchToCSharp', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir)
        Assert-True ($swRes.ExitCode -eq 0) "二次切换失败：$($swRes.Output)"

        $stateFile = Join-Path $fakeRepo 'data\state.json'
        $newFile = Join-Path $fakeRepo 'data\post-cutover-added.json'
        $modifiedState = '{"version":1,"items":[{"id":"t1","title":"切换后已编辑"}]}'
        [IO.File]::WriteAllText($stateFile, $modifiedState, $utf8NoBom)
        [IO.File]::WriteAllText($newFile, '{"created":"after-cutover"}', $utf8NoBom)

        $refuseRes = Invoke-PsScript $switchScript @('-Mode', 'RollbackToPs', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir)
        Assert-True ($refuseRes.ExitCode -eq 3) "写后未带 -ForceDataChanged 应返回 3，实际 $($refuseRes.ExitCode)：$($refuseRes.Output)"
        Assert-True ($refuseRes.Output -match '§6') "拒绝提示应引用 §6 安全回退流程：$($refuseRes.Output)"
        Assert-True ($refuseRes.Output -match 'ForceDataChanged') "拒绝提示应说明 -ForceDataChanged：$($refuseRes.Output)"
        Assert-True ([IO.File]::ReadAllText($fakeBat, [Text.Encoding]::UTF8) -match 'Workbench\.Desktop\.exe') '拒绝回退后 BAT 不应改变'

        $forceRes = Invoke-PsScript $switchScript @('-Mode', 'RollbackToPs', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir, '-ForceDataChanged')
        Assert-True ($forceRes.ExitCode -eq 0) "带 -ForceDataChanged 回退失败：$($forceRes.Output)"
        Assert-True ($forceRes.Output -match 'ROLLBACK_OK Target=PowerShell RestoredSha256=[0-9A-F]{64} DataChanged=True Forced=True') "缺少强制回退标记：$($forceRes.Output)"
        Assert-True (Test-ByteArrayEqual $origFakeBatBytes ([IO.File]::ReadAllBytes($fakeBat))) '强制回退后 BAT 未与原文件逐字节一致'
        Assert-True ([IO.File]::Exists($newFile)) '强制回退不得删除新增数据文件'
        Assert-True ([IO.File]::ReadAllText($stateFile, [Text.Encoding]::UTF8) -ceq $modifiedState) '强制回退不得覆盖修改后的数据文件'
    }

    # 确认真实仓库入口未被改动
    Assert-True (Test-ByteArrayEqual $origRepoBatBytes ([IO.File]::ReadAllBytes($sourceBat))) '真实仓库 启动个人工作台.bat 被意外改动'
} finally {
    if ([IO.Directory]::Exists($tempRoot)) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($failures.Count -gt 0) {
    Write-Host "CUTOVER_ENTRY_TEST FAILED: $($failures.Count) case(s)"
    foreach ($f in $failures) { Write-Host "  - $f" }
    exit 1
}
Write-Host 'CUTOVER_ENTRY_TEST PASSED: 8/8 cases'
exit 0
