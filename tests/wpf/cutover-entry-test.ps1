# 入口切换、发布清单与回退安全测试（完全隔离在 %TEMP%，绝不触碰仓库入口或 data/）
$ErrorActionPreference = 'Stop'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$strictUtf8 = New-Object System.Text.UTF8Encoding($false, $true)

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$publishScript = Join-Path $repoRoot 'tools\publish-desktop.ps1'
$switchScript = Join-Path $repoRoot 'tools\switch-workbench-entry.ps1'
$fixtureBat = $utf8NoBom.GetBytes("@echo off`r`nrem 合成夹具：app\WorkbenchWpf.ps1`r`nexit /b 0`r`n")

$tempRoot = Join-Path ([IO.Path]::GetFullPath($env:TEMP)) ('wb-cutover-test-' + [Guid]::NewGuid().ToString('N'))
$failures = New-Object System.Collections.Generic.List[string]
$caseCount = 0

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

function Invoke-PsScript([string]$ScriptPath, [string[]]$ScriptArgs, [string]$StateDir, [string]$Before = '') {
    $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $escapedScript = $ScriptPath -replace "'", "''"
    $cmdBody = "`$ErrorActionPreference = 'Stop'; `$ProgressPreference = 'SilentlyContinue'; [Console]::OutputEncoding = [System.Text.Encoding]::UTF8; $Before; & '$escapedScript'"
    foreach ($a in $ScriptArgs) {
        if ($a -match '^-[A-Za-z]') {
            $cmdBody += " $a"
        } else {
            $escapedArg = $a -replace "'", "''"
            $cmdBody += " '$escapedArg'"
        }
    }
    $cmdBody += '; exit $LASTEXITCODE'
    $encodedCommand = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($cmdBody))

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $psExe
    $psi.Arguments = "-NoProfile -ExecutionPolicy Bypass -OutputFormat Text -EncodedCommand $encodedCommand"
    if ($StateDir) { $psi.EnvironmentVariables['PERSONAL_WORKBENCH_STATE_DIR'] = $StateDir }
    else { $psi.EnvironmentVariables.Remove('PERSONAL_WORKBENCH_STATE_DIR') }
    return (Invoke-CapturedProcess $psi)
}

function Invoke-SwitchedBat([string]$BatPath, [string]$UseDotnetHost) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $env:ComSpec
    $psi.Arguments = '/d /c ""' + $BatPath + '" --smoke --no-tray"'
    $psi.WorkingDirectory = [IO.Path]::GetDirectoryName($BatPath)
    $psi.EnvironmentVariables['DOTNET_ROOT'] = 'F:\dotnet'
    $psi.EnvironmentVariables['WB_USE_DOTNET_HOST'] = $UseDotnetHost
    $psi.EnvironmentVariables.Remove('PERSONAL_WORKBENCH_STATE_DIR')
    return (Invoke-CapturedProcess $psi)
}

function Invoke-CapturedProcess([System.Diagnostics.ProcessStartInfo]$psi) {
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = $utf8NoBom
    $psi.StandardErrorEncoding = $utf8NoBom

    $proc = [System.Diagnostics.Process]::Start($psi)
    try {
        $proc.StandardInput.Close()
        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()
        return [pscustomobject]@{
            ExitCode      = $proc.ExitCode
            Output        = ($outTask.Result + $errTask.Result)
            StandardError = $errTask.Result
        }
    } finally {
        $proc.Dispose()
    }
}

function New-FakeRepo([string]$Name) {
    $root = Join-Path $tempRoot $Name
    $dataDir = Join-Path $root 'data'
    $usageDir = Join-Path $dataDir 'usage'
    $profileDir = Join-Path $usageDir 'trae-browser-profile'
    [void][IO.Directory]::CreateDirectory($profileDir)

    [IO.File]::WriteAllBytes((Join-Path $root '启动个人工作台.bat'), $fixtureBat)
    [IO.File]::WriteAllText((Join-Path $dataDir 'state.json'), '{"version":1,"items":[{"id":"t1","title":"示例"}]}', $utf8NoBom)
    [IO.File]::WriteAllText((Join-Path $dataDir 'links.json'), '{"version":1,"groups":[]}', $utf8NoBom)
    [IO.File]::WriteAllBytes((Join-Path $usageDir 'usage.db'), [byte[]]@())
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
    $script:caseCount++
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
    # Use the default sidecar for the original happy-path callers; exercise explicit paths separately.
    $manifestPath = $pubDir + '.manifest.json'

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

    Run-Case 'publish-includes-usage-pricing-and-manifest-requires-it' {
        $pricingPath = Join-Path $pubDir 'UsagePricing.json'
        Assert-True ([IO.File]::Exists($pricingPath)) '发布产物缺少 UsagePricing.json'
        $pricingBytes = [IO.File]::ReadAllBytes($pricingPath)
        Assert-True (-not (Test-HasUtf8Bom $pricingBytes)) 'UsagePricing.json 不应含 UTF-8 BOM'
        $pricingDoc = $strictUtf8.GetString($pricingBytes) | ConvertFrom-Json
        Assert-True ($null -ne $pricingDoc -and ($pricingDoc.PSObject.Properties.Name -contains 'models')) 'UsagePricing.json 缺少 models 字段'

        $manifest = $strictUtf8.GetString([IO.File]::ReadAllBytes($manifestPath)) | ConvertFrom-Json
        Assert-True (@($manifest.files | Where-Object { $_.path -ceq 'UsagePricing.json' }).Count -eq 1) '发布清单未包含 UsagePricing.json'

        . $publishScript
        $withoutPricing = @($manifest.files | Where-Object { $_.path -cne 'UsagePricing.json' })
        $tampered = [pscustomobject]@{
            schema        = $manifest.schema
            project       = $manifest.project
            publishDir    = $manifest.publishDir
            publicationId = $manifest.publicationId
            mode          = $manifest.mode
            configuration = $manifest.configuration
            generatedUtc  = $manifest.generatedUtc
            fileCount     = $withoutPricing.Count
            totalBytes    = ($manifest.totalBytes - [long](@($manifest.files | Where-Object { $_.path -ceq 'UsagePricing.json' })[0].size))
            files         = $withoutPricing
        }
        $rejected = $false
        try { Assert-WorkbenchPublishManifest $tampered $pubDir } catch {
            $rejected = ($_.Exception.Message -match 'UsagePricing\.json')
        }
        Assert-True $rejected '清单缺少 UsagePricing.json 时未被拒绝'
    }

    Run-Case 'publish-promotion-restores-prior-package-on-manifest-failure' {
        $previous = [IO.File]::ReadAllBytes($manifestPath)
        $publishArgs = @('-Configuration', 'Release', '-OutputDir', $pubDir, '-ManifestPath', $manifestPath)
        # Permit validation reads but deny the deletion needed by File.Replace at commit.
        $held = [IO.File]::Open($manifestPath, 'Open', 'Read', 'Read')
        try {
            $res = Invoke-PsScript $publishScript $publishArgs
            Assert-True ($res.ExitCode -ne 0 -and $res.Output -match 'Replace' -and $res.Output -notmatch 'PUBLISH_OK') "清单提交未按预期失败：$($res.Output)"
        } finally {
            $held.Dispose()
        }
        Assert-True (Test-ByteArrayEqual $previous ([IO.File]::ReadAllBytes($manifestPath))) '失败发布必须保留旧清单'
        $prior = $strictUtf8.GetString($previous) | ConvertFrom-Json
        foreach ($file in $prior.files) {
            Assert-True ((Get-FileSha256Hex (Join-Path $pubDir $file.path)) -ceq $file.sha256) "失败发布必须恢复旧产物：$($file.path)"
        }
        Assert-True (@([IO.Directory]::GetFileSystemEntries($tempRoot, '.wb-publish-*')).Count -eq 0) '不能留下半成品'
        $res = Invoke-PsScript $publishScript $publishArgs
        Assert-True ($res.ExitCode -eq 0 -and $res.Output -match 'PUBLISH_OK') "有效所有权标记应允许重新发布：$($res.Output)"
        Assert-True (-not (Test-ByteArrayEqual $previous ([IO.File]::ReadAllBytes($manifestPath)))) '重新发布应生成新清单'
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
        Assert-True ($res.Output -notmatch '--expect-existing-data') '隔离预览应允许初始化新状态目录'
        $afterBytes = [IO.File]::ReadAllBytes($fakeBat)
        Assert-True (Test-ByteArrayEqual $origFakeBatBytes $afterBytes) 'Preview 不得修改 启动个人工作台.bat'
    }

    Run-Case 'preview-and-switch-refuse-incomplete-production-state' {
        foreach ($scenario in @('missing-state', 'missing-usage', 'missing-db', 'wrong-file-type')) {
            $root = New-FakeRepo "repo-$scenario"
            $state = Join-Path $root 'data'
            $usage = Join-Path $state 'usage'
            $db = Join-Path $usage 'usage.db'
            $missingPath = $db
            $diagnostic = '缺少必需路径'
            switch ($scenario) {
                'missing-state' {
                    [IO.Directory]::Move($state, "$state.held")
                    $missingPath = $state
                }
                'missing-usage' { [IO.Directory]::Move($usage, "$usage.held") }
                'missing-db' { [IO.File]::Delete($db) }
                'wrong-file-type' {
                    [IO.File]::Delete($db)
                    [void][IO.Directory]::CreateDirectory($db)
                    $diagnostic = '路径类型不符'
                }
            }
            $backup = Join-Path $root 'cutover-backups\attempt'
            $launcher = Join-Path $root '启动个人工作台.bat'
            $before = @(Get-ChildItem -LiteralPath $root -Recurse -Force | ForEach-Object FullName)
            foreach ($mode in @('Preview', 'SwitchToCSharp')) {
                $res = Invoke-PsScript $switchScript @('-Mode', $mode, '-RepoRoot', $root, '-PublishDir', $pubDir, '-BackupDir', $backup)
                $label = "$mode ($scenario)"
                Assert-True ($res.ExitCode -ne 0 -and $res.Output -match 'PREVIEW_READY=False') "$label 应拒绝不完整的正式状态：$($res.Output)"
                Assert-True ($res.Output -match $diagnostic -and $res.Output.Contains($missingPath)) "$label 缺少状态路径诊断：$($res.Output)"
                $after = @(Get-ChildItem -LiteralPath $root -Recurse -Force | ForEach-Object FullName)
                Assert-True ($null -eq (Compare-Object $before $after)) "$label 不得创建目录或锁文件"
                Assert-True (Test-ByteArrayEqual $fixtureBat ([IO.File]::ReadAllBytes($launcher))) "$label 不得改写入口"
            }
        }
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

    Run-Case 'publish-mutex-contention-returns-exit-2' {
        $root = New-FakeRepo 'repo-publish-mutex'
        $backup = Join-Path $tempRoot 'backup-publish-mutex'
        $launcher = Join-Path $root '启动个人工作台.bat'
        . $publishScript
        $heldPublishMutex = Enter-WorkbenchMutex 'Publish' $pubDir
        Assert-True ($null -ne $heldPublishMutex) '测试进程未能获取 Publish 互斥量'
        try {
            foreach ($mode in @('Status', 'Preview', 'SwitchToCSharp')) {
                $res = Invoke-PsScript $switchScript @('-Mode', $mode, '-RepoRoot', $root, '-PublishDir', $pubDir, '-BackupDir', $backup)
                Assert-True ($res.ExitCode -eq 2) "$mode 在 Publish 互斥量占用时应返回 2，实际 $($res.ExitCode)：$($res.Output)"
                Assert-True ($res.Output -match '发布目录正在使用') "$mode 缺少发布锁占用拒绝信息：$($res.Output)"
            }
        } finally {
            Exit-WorkbenchMutex $heldPublishMutex
        }

        $statusRes = Invoke-PsScript $switchScript @('-Mode', 'Status', '-RepoRoot', $root, '-PublishDir', $pubDir, '-BackupDir', $backup)
        Assert-True ($statusRes.ExitCode -eq 0 -and $statusRes.Output -match 'ENTRY_TARGET=PowerShell') "释放 Publish 互斥量后 Status 应恢复为 0：$($statusRes.Output)"
        Assert-True (Test-ByteArrayEqual $fixtureBat ([IO.File]::ReadAllBytes($launcher))) 'Publish 锁拒绝不得修改入口'
        Assert-True (-not [IO.Directory]::Exists($backup)) 'Publish 锁拒绝不得创建备份目录'
    }

    Run-Case 'switch-replace-failure-cleans-backup-and-retry-succeeds' {
        $root = New-FakeRepo 'repo-backup-cleanup'
        $backup = Join-Path $tempRoot 'backup-cleanup-on-fail'
        $launcher = Join-Path $root '启动个人工作台.bat'
        # 以仅共享读的句柄占用入口：备份读取可成功，但 File.Replace 需要删除共享而必然失败。
        $held = [IO.File]::Open($launcher, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            $res = Invoke-PsScript $switchScript @('-Mode', 'SwitchToCSharp', '-RepoRoot', $root, '-PublishDir', $pubDir, '-BackupDir', $backup)
            Assert-True ($res.ExitCode -eq 1) "入口替换被文件锁阻断时应返回 1，实际 $($res.ExitCode)：$($res.Output)"
            Assert-True ($res.Output -match '已清理本次未生效的切换备份') "失败后应自动清理本次未生效备份：$($res.Output)"
            Assert-True (Test-ByteArrayEqual $fixtureBat ([IO.File]::ReadAllBytes($launcher))) '替换失败后入口必须保持原 PowerShell 字节不变'
        } finally {
            $held.Dispose()
        }

        Assert-True (-not [IO.Directory]::Exists($backup)) '失败后不得残留本次非空备份目录导致重试卡死'
        Assert-True (@([IO.Directory]::GetFiles($root, '.wb-launcher-*.tmp')).Count -eq 0) '失败后不得残留 .wb-launcher-*.tmp'
        $backupParent = Split-Path -Parent $backup
        Assert-True (@([IO.Directory]::GetDirectories($backupParent, '.wb-cutover-*.stage')).Count -eq 0) '失败后不得残留 .wb-cutover-*.stage'

        $retry = Invoke-PsScript $switchScript @('-Mode', 'SwitchToCSharp', '-RepoRoot', $root, '-PublishDir', $pubDir, '-BackupDir', $backup)
        Assert-True ($retry.ExitCode -eq 0 -and $retry.Output -match 'SWITCH_OK Target=CSharp') "释放占用后用同一 -BackupDir 重试应成功：$($retry.Output)"
        Assert-True (Test-ByteArrayEqual $fixtureBat ([IO.File]::ReadAllBytes((Join-Path $backup '启动个人工作台.bat.bak')))) '重试后原入口备份内容必须正确'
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
        foreach ($target in @('exe', 'dll')) {
            Assert-True ($switchedText -match "Workbench\.Desktop\.$target`" --state-dir `"%WB_APP%data`" --expect-existing-data %\*") "BAT 的 $target 分支缺少正式状态门禁参数或用户参数转发"
        }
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

    Run-Case 'switched-bat-requires-existing-production-state' {
        $root = New-FakeRepo 'repo-bat-smoke'
        $backup = Join-Path $tempRoot 'backup-bat-smoke'
        $launcher = Join-Path $root '启动个人工作台.bat'
        $state = Join-Path $root 'data'
        $db = Join-Path $state 'usage\usage.db'
        $res = Invoke-PsScript $switchScript @('-Mode', 'SwitchToCSharp', '-RepoRoot', $root, '-PublishDir', $pubDir, '-BackupDir', $backup)
        Assert-True ($res.ExitCode -eq 0) "BAT 冒烟测试的切换失败：$($res.Output)"

        foreach ($useDotnetHost in @('0', '1')) {
            $label = "WB_USE_DOTNET_HOST=$useDotnetHost"
            $res = Invoke-SwitchedBat $launcher $useDotnetHost
            Assert-True ($res.ExitCode -eq 0) "$label 完整状态启动应成功，实际退出码 $($res.ExitCode)：$($res.Output)"
            foreach ($lock in @('.workbench.lock', '.workbench.lock.info')) {
                Assert-True (-not (Test-Path -LiteralPath (Join-Path $state $lock))) "$label 退出后不得残留 $lock"
            }

            # WPF 的 EXE 在无控制台时可能以系统代码页将诊断写入 stderr。
            # 用诊断中的 ASCII 路径和退出码断言，避免依赖机器代码页。
            [IO.File]::Move($db, "$db.held")
            $res = Invoke-SwitchedBat $launcher $useDotnetHost
            Assert-True ($res.ExitCode -eq 6 -and $res.StandardError -match '--state-dir[^\r\n]*usage/usage\.db') "$label 缺少用量库时应以 6 退出并报告缺失路径，实际退出码 $($res.ExitCode)：$($res.Output)"
            Assert-True (-not (Test-Path -LiteralPath $db)) "$label 不得补建用量库"
            [IO.File]::Move("$db.held", $db)

            [IO.Directory]::Move($state, "$state.held")
            $res = Invoke-SwitchedBat $launcher $useDotnetHost
            Assert-True ($res.ExitCode -eq 6 -and $res.StandardError -match '--state-dir[^\r\n]*state\.json.*links\.json.*usage/usage\.db') "$label 缺少状态目录时应以 6 退出并报告缺失文件，实际退出码 $($res.ExitCode)：$($res.Output)"
            Assert-True (-not (Test-Path -LiteralPath $state)) "$label 不得重建状态目录"
            [IO.Directory]::Move("$state.held", $state)
        }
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
        $backupDir = Join-Path $tempRoot 'backup-post-write'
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

    Run-Case 'publish-refuses-unconfined-and-unowned-paths' {
        # Test the real script against a fake source root so even a guard regression cannot target the worktree.
        $fixture = New-FakeRepo 'repo-publisher'
        $tools = Join-Path $fixture 'tools'
        [void][IO.Directory]::CreateDirectory($tools)
        $publisher = Join-Path $tools 'publish-desktop.ps1'
        [IO.File]::Copy($publishScript, $publisher)
        $state = Join-Path $tempRoot 'external-state'
        $occupied = Join-Path $tempRoot 'occupied-output'
        $junction = Join-Path $tempRoot 'linked-output'
        $output = Join-Path $tempRoot 'confinement-output'
        $unrelated = Join-Path $tempRoot 'unrelated.json'
        $sentinel = Join-Path $occupied 'keep.txt'
        [void][IO.Directory]::CreateDirectory($state)
        [void][IO.Directory]::CreateDirectory($occupied)
        [IO.File]::WriteAllText($sentinel, 'keep', $utf8NoBom)
        [IO.File]::WriteAllText($unrelated, '{"keep":true}', $utf8NoBom)
        $null = New-Item -ItemType Junction -Path $junction -Target $occupied
        try {
            $probes = @(
                @{ Out = $tempRoot; Match = '受保护目录重叠' },
                @{ Out = (Join-Path $fixture 'data'); Match = '受保护目录重叠' },
                @{ Out = $state; Match = '受保护目录重叠' },
                @{ Out = $junction; Match = 'reparse point' },
                @{ Out = (Join-Path $junction 'child'); Match = 'reparse point' },
                @{ Out = $occupied; Match = '缺少发布所有权标记' },
                @{ Out = $output; Manifest = (Join-Path $output 'inside.json'); Match = '清单必须位于发布目录之外' },
                @{ Out = $output; Manifest = (Join-Path $junction 'child.json'); Match = 'reparse point' },
                @{ Out = $output; Manifest = (Join-Path $state 'child.json'); Match = '受保护目录重叠' },
                @{ Out = $output; Manifest = $unrelated; Match = '拒绝覆盖已有文件' },
                @{ Out = $output; Manifest = (Join-Path $pubDir 'Workbench.Desktop.exe'); Match = '已有发布目录内' }
            )
            foreach ($probe in $probes) {
                $manifest = if ($probe.Manifest) { $probe.Manifest } else { (Join-Path $tempRoot 'confinement-output.json') }
                if ($probe.Out -eq $tempRoot) { $manifest = $tempRoot + '.json' }
                $argsForPublish = @('-OutputDir', $probe.Out, '-ManifestPath', $manifest, '-DotnetRoot', (Join-Path $tempRoot 'no-sdk'))
                $res = Invoke-PsScript $publisher $argsForPublish -StateDir $state
                Assert-True ($res.ExitCode -ne 0 -and $res.Output -match $probe.Match) "发布路径未按预期拒绝：$($probe.Out) / $manifest`n$($res.Output)"
            }
            Assert-True (-not [IO.Directory]::Exists($output)) '拒绝发布不得建立输出目录'
            Assert-True ([IO.File]::ReadAllText($sentinel, $strictUtf8) -ceq 'keep') '拒绝发布不得删除原目录文件'
            Assert-True ([IO.File]::ReadAllText($unrelated, $strictUtf8) -ceq '{"keep":true}') '不得覆盖无关清单文件'
        } finally {
            [IO.Directory]::Delete($junction, $false)
        }
    }

    Run-Case 'prune-sensitive-state-tree' {
        $root = New-FakeRepo 'repo-prune'
        $backup = Join-Path $tempRoot 'backup-prune'
        $hidden = Join-Path $root 'data\usage\local-credentials-cache\sub'
        [void][IO.Directory]::CreateDirectory($hidden)
        $secret = Join-Path $hidden 'ordinary-name.json'
        [IO.File]::WriteAllText($secret, 'synthetic excluded state', $utf8NoBom)
        $db = Join-Path $root 'data\usage\usage.db'
        $handle = [IO.File]::Open($secret, 'Open', 'ReadWrite', 'None')
        try {
            $res = Invoke-PsScript $switchScript @('-Mode', 'SwitchToCSharp', '-RepoRoot', $root, '-PublishDir', $pubDir, '-BackupDir', $backup)
            Assert-True ($res.ExitCode -eq 0) "扫描不得打开凭证目录下的普通文件：$($res.Output)"
        } finally {
            $handle.Dispose()
        }
        $baseline = [IO.File]::ReadAllText((Join-Path $backup 'data-manifest.json'), $strictUtf8) | ConvertFrom-Json
        Assert-True ($baseline.skipped.path -contains 'usage\local-credentials-cache') '应在目录层剪枝'
        Assert-True (@($baseline.files.path -like '*ordinary-name.json').Count -eq 0) '清单不得记录敏感目录内的文件'
        $dbEntry = @($baseline.files | Where-Object { $_.path -eq 'usage\usage.db' })
        Assert-True ($dbEntry.Count -eq 1 -and $dbEntry[0].sha256 -ceq (Get-FileSha256Hex $db)) '普通用量库应参与哈希变更检测'
        Assert-True (-not [IO.File]::Exists((Join-Path $backup 'usage.db'))) '备份不得复制原始用量库'
    }

    Run-Case 'switch-refuses-reparse-ancestors-and-entries' {
        $root = New-FakeRepo 'repo-links'
        $backup = Join-Path $tempRoot 'backup-links'
        $dest = Join-Path $tempRoot 'link-destination'
        [void][IO.Directory]::CreateDirectory($dest)
        $ancestor = Join-Path $tempRoot 'linked-ancestor'
        $null = New-Item -ItemType Junction -Path $ancestor -Target $dest
        try {
            $aliases = @(
                @{ Repo = (Join-Path $ancestor 'repo-links'); Publish = $pubDir; Backup = $backup },
                @{ Repo = $root; State = (Join-Path $ancestor 'repo-links\data'); Publish = $pubDir; Backup = $backup },
                @{ Repo = $root; Publish = $pubDir; Backup = (Join-Path $ancestor 'backup-links') },
                @{ Repo = $root; Publish = (Join-Path $ancestor 'publish-out'); Backup = $backup }
            )
            foreach ($alias in $aliases) {
                $res = Invoke-PsScript $switchScript @('-Mode', 'Preview', '-RepoRoot', $alias.Repo, '-PublishDir', $alias.Publish, '-BackupDir', $alias.Backup) -StateDir $alias.State
                Assert-True ($res.ExitCode -ne 0 -and $res.Output -match 'PREVIEW_READY=False' -and $res.Output -match 'reparse point') "未拒绝重解析祖先：$($res.Output)"
            }
        } finally {
            [IO.Directory]::Delete($ancestor, $false)
        }

        $argsForSwitch = @('-RepoRoot', $root, '-PublishDir', $pubDir, '-BackupDir', $backup)
        $expectedDb = Join-Path $root 'data\usage\usage.db'
        [IO.File]::Delete($expectedDb)
        $null = New-Item -ItemType Junction -Path $expectedDb -Target $dest
        try {
            foreach ($mode in @('Preview', 'SwitchToCSharp')) {
                $res = Invoke-PsScript $switchScript (@('-Mode', $mode) + $argsForSwitch)
                Assert-True ($res.ExitCode -ne 0 -and $res.Output -match 'PREVIEW_READY=False' -and $res.Output -match 'reparse point' -and $res.Output.Contains($expectedDb)) "$mode 未拒绝正式状态文件位置上的重解析点：$($res.Output)"
            }
        } finally {
            [IO.Directory]::Delete($expectedDb, $false)
            [IO.File]::WriteAllBytes($expectedDb, [byte[]]@())
        }
        foreach ($entry in @((Join-Path $root 'data\nested-link'), (Join-Path $pubDir 'nested-link'))) {
            $null = New-Item -ItemType Junction -Path $entry -Target $dest
            try {
                $res = Invoke-PsScript $switchScript (@('-Mode', 'SwitchToCSharp') + $argsForSwitch)
                Assert-True ($res.ExitCode -ne 0 -and $res.Output -match 'reparse point') "未拒绝重解析目录项：$entry`n$($res.Output)"
                Assert-True (-not [IO.Directory]::Exists($backup)) '重解析检查失败不得写入备份'
            } finally {
                [IO.Directory]::Delete($entry, $false)
            }
        }
        $res = Invoke-PsScript $switchScript (@('-Mode', 'SwitchToCSharp') + $argsForSwitch)
        Assert-True ($res.ExitCode -eq 0) "切换夹具失败：$($res.Output)"
        $entry = Join-Path $backup 'nested-link'
        $null = New-Item -ItemType Junction -Path $entry -Target $dest
        try {
            $res = Invoke-PsScript $switchScript (@('-Mode', 'RollbackToPs') + $argsForSwitch)
            Assert-True ($res.ExitCode -ne 0 -and $res.Output -match 'reparse point') "未拒绝备份重解析目录项：$($res.Output)"
        } finally {
            [IO.Directory]::Delete($entry, $false)
        }
    }

    Run-Case 'cutover-and-rollback-hold-both-locks' {
        $root = New-FakeRepo 'repo-lock-lifetime'
        $backup = Join-Path $tempRoot 'backup-lock-lifetime'
        $argsCommon = @('-RepoRoot', $root, '-PublishDir', $pubDir, '-BackupDir', $backup)
        # Use debugger actions in the child, not a timing race or a production test hook.
        $lines = [IO.File]::ReadAllLines($switchScript, $strictUtf8)
        $scriptLiteral = $switchScript.Replace("'", "''")
        $stateLiteral = (Join-Path $root 'data').Replace("'", "''")
        $markers = @{
            SwitchToCSharp = @('$baseline = New-DataManifest ', 'Save-CutoverBackup $original ', 'Write-Host "SWITCH_OK ')
            RollbackToPs = @('$backup = Read-VerifiedBackup', '$diff = Compare-DataManifest ', 'Write-Host "ROLLBACK_OK ')
        }
        foreach ($mode in @('SwitchToCSharp', 'RollbackToPs')) {
            $lineNumbers = @(for ($i = 0; $i -lt $lines.Length; $i++) {
                foreach ($marker in $markers[$mode]) {
                    if ($lines[$i].TrimStart().StartsWith($marker, [StringComparison]::Ordinal)) { $i + 1 }
                }
            })
            Assert-True ($lineNumbers.Count -eq 3) "缺少 $mode 的锁生命周期断点"
            $before = @'
$lockPaths = @([IO.Path]::Combine('{0}', '.workbench.lock'), [IO.Path]::Combine('{0}', 'usage\trae-sync.lock'))
$null = Set-PSBreakpoint -Script '{1}' -Line {2} -Action {{
    foreach ($path in $lockPaths) {{
        try {{
            $competing = [IO.File]::Open($path, 'OpenOrCreate', 'ReadWrite', 'None')
            $competing.Dispose()
            Write-Host "LOCK_PROBE_OPEN $path"
        }} catch [IO.IOException] {{
            if ([IO.File]::Exists($path)) {{ Write-Host "LOCK_PROBE_HELD $path" }}
            else {{ Write-Host "LOCK_PROBE_MISSING $path" }}
        }}
    }}
}}
'@ -f $stateLiteral, $scriptLiteral, ($lineNumbers -join ',')
            $res = Invoke-PsScript $switchScript (@('-Mode', $mode) + $argsCommon) -Before $before
            Assert-True ($res.ExitCode -eq 0) "$mode 失败：$($res.Output)"
            $heldProbes = @($res.Output -split '\r?\n' | Where-Object { $_ -like 'LOCK_PROBE_HELD *' })
            Assert-True ($heldProbes.Count -eq 6 -and $res.Output -notmatch 'LOCK_PROBE_(OPEN|MISSING)') "$mode 未全程持有两把锁：$($res.Output)"
        }
        $state = Join-Path $root 'data'
        foreach ($lock in @('.workbench.lock', 'usage\trae-sync.lock')) {
            Assert-True (-not [IO.File]::Exists((Join-Path $state $lock))) '操作完成后必须释放并清理自建锁'
        }
    }

    Run-Case 'rollback-refuses-foreign-and-corrupted-backups' {
        $root = New-FakeRepo 'repo-bound'
        $foreign = New-FakeRepo 'repo-foreign'
        $backup = Join-Path $tempRoot 'backup-bound'
        $foreignBackup = Join-Path $tempRoot 'backup-foreign'
        $argsCommon = @('-RepoRoot', $root, '-PublishDir', $pubDir)
        foreach ($pair in @(@{ Root = $root; Backup = $backup }, @{ Root = $foreign; Backup = $foreignBackup })) {
            $res = Invoke-PsScript $switchScript @('-Mode', 'SwitchToCSharp', '-RepoRoot', $pair.Root, '-PublishDir', $pubDir, '-BackupDir', $pair.Backup)
            Assert-True ($res.ExitCode -eq 0) "切换夹具失败：$($res.Output)"
        }
        $launcher = Join-Path $root '启动个人工作台.bat'
        $switchedSha = Get-FileSha256Hex $launcher
        $res = Invoke-PsScript $switchScript (@('-Mode', 'RollbackToPs', '-BackupDir', $foreignBackup) + $argsCommon)
        Assert-True ($res.ExitCode -ne 0 -and $res.Output -match '备份身份无效') "接受了外部仓库备份：$($res.Output)"

        $metaPath = Join-Path $backup 'backup-meta.json'
        $metaBytes = [IO.File]::ReadAllBytes($metaPath)
        try {
            $meta = $strictUtf8.GetString($metaBytes) | ConvertFrom-Json
            Assert-True ($meta.publishManifestSha256 -ceq (Get-FileSha256Hex $manifestPath)) '备份未绑定发布清单'
            foreach ($field in @('originalBatSha256', 'switchedBatSha256', 'dataManifestSha256', 'publishManifestSha256')) {
                $meta = $strictUtf8.GetString($metaBytes) | ConvertFrom-Json
                $meta.PSObject.Properties.Remove($field)
                [IO.File]::WriteAllText($metaPath, (ConvertTo-Json -InputObject $meta), $utf8NoBom)
                $res = Invoke-PsScript $switchScript (@('-Mode', 'RollbackToPs', '-BackupDir', $backup, '-ForceDataChanged') + $argsCommon)
                Assert-True ($res.ExitCode -ne 0 -and $res.Output -match "SHA-256 字段：$field") "接受了缺少 $field 的备份：$($res.Output)"
            }
        } finally {
            [IO.File]::WriteAllBytes($metaPath, $metaBytes)
        }
        $baseline = Join-Path $backup 'data-manifest.json'
        $baselineBytes = [IO.File]::ReadAllBytes($baseline)
        try {
            [IO.File]::AppendAllText($baseline, ' ', $utf8NoBom)
            $res = Invoke-PsScript $switchScript (@('-Mode', 'RollbackToPs', '-BackupDir', $backup) + $argsCommon)
            Assert-True ($res.ExitCode -ne 0 -and $res.Output -match '基线清单 SHA-256 不匹配') "接受了已修改的基线清单：$($res.Output)"
        } finally {
            [IO.File]::WriteAllBytes($baseline, $baselineBytes)
        }
        Assert-True ((Get-FileSha256Hex $launcher) -ceq $switchedSha) '回退拒绝不得修改入口'

        [IO.File]::AppendAllText($launcher, "rem changed`r`n", $utf8NoBom)
        $res = Invoke-PsScript $switchScript (@('-Mode', 'RollbackToPs', '-BackupDir', $backup) + $argsCommon)
        Assert-True ($res.ExitCode -ne 0 -and $res.Output -match '当前入口脚本身份或 SHA-256') "接受了已修改的入口：$($res.Output)"
    }

    Run-Case 'switch-refuses-reuse-after-successful-rollback' {
        $paths = @([IO.Directory]::GetFiles($backupDir))
        Assert-True ($paths.Count -eq 3) '应保留完整的首次备份'
        $digests = @($paths | ForEach-Object { Get-FileSha256Hex $_ })
        $res = Invoke-PsScript $switchScript @('-Mode', 'SwitchToCSharp', '-RepoRoot', $fakeRepo, '-PublishDir', $pubDir, '-BackupDir', $backupDir)
        Assert-True ($res.ExitCode -ne 0 -and $res.Output -match '备份目录非空') "接受了已用过的备份目录：$($res.Output)"
        Assert-True ([IO.Directory]::GetFileSystemEntries($backupDir).Length -eq 3) '不能在已有备份中添加文件'
        for ($i = 0; $i -lt $paths.Count; $i++) {
            Assert-True ((Get-FileSha256Hex $paths[$i]) -ceq $digests[$i]) '拒绝复用时必须保留每个备份文件'
        }
        Assert-True (Test-ByteArrayEqual $fixtureBat ([IO.File]::ReadAllBytes($fakeBat))) '备份拒绝时不得修改已回退的入口'
    }

    Run-Case 'placeholder-and-tampered-publish-refused' {
        $root = New-FakeRepo 'repo-preflight'
        $placeholder = Join-Path $tempRoot 'publish-placeholder'
        $backup = Join-Path $tempRoot 'backup-preflight'
        [void][IO.Directory]::CreateDirectory((Join-Path $placeholder 'Assets\Fonts'))
        foreach ($file in @('Workbench.Desktop.exe', 'Workbench.Desktop.dll', 'Assets\Fonts\LICENSE.txt')) {
            [IO.File]::WriteAllText((Join-Path $placeholder $file), 'placeholder', $utf8NoBom)
        }
        $argsCommon = @('-RepoRoot', $root, '-BackupDir', $backup)
        foreach ($mode in @('Preview', 'SwitchToCSharp')) {
            $res = Invoke-PsScript $switchScript (@('-Mode', $mode, '-PublishDir', $placeholder) + $argsCommon)
            Assert-True ($res.ExitCode -ne 0 -and $res.Output -match 'PREVIEW_READY=False') "$mode 接受了三文件占位包：$($res.Output)"
        }

        $dll = Join-Path $pubDir 'Workbench.Desktop.dll'
        $original = [IO.File]::ReadAllBytes($dll)
        $modified = [byte[]]$original.Clone()
        $modified[0] = $modified[0] -bxor 1
        try {
            [IO.File]::WriteAllBytes($dll, $modified)
            foreach ($mode in @('Preview', 'SwitchToCSharp')) {
                $res = Invoke-PsScript $switchScript (@('-Mode', $mode, '-PublishDir', $pubDir) + $argsCommon)
                Assert-True ($res.ExitCode -ne 0 -and $res.Output -match 'PREVIEW_READY=False' -and $res.Output -match 'SHA-256') "$mode 接受了已修改的产物：$($res.Output)"
            }
        } finally {
            [IO.File]::WriteAllBytes($dll, $original)
        }
        $extra = Join-Path $pubDir 'unlisted.exe'
        try {
            [IO.File]::WriteAllText($extra, 'extra', $utf8NoBom)
            $res = Invoke-PsScript $switchScript (@('-Mode', 'Preview', '-PublishDir', $pubDir) + $argsCommon)
            Assert-True ($res.ExitCode -ne 0 -and $res.Output -match 'PREVIEW_READY=False' -and $res.Output -match '清单外文件') "接受了清单外程序：$($res.Output)"
        } finally {
            [IO.File]::Delete($extra)
        }

        $explicit = Join-Path $tempRoot 'explicit-manifest.json'
        $originalManifest = [IO.File]::ReadAllText($manifestPath, $strictUtf8)
        $explicitArgs = @('-Mode', 'Preview', '-PublishDir', $pubDir, '-PublishManifestPath', $explicit) + $argsCommon
        [IO.File]::WriteAllText($explicit, $originalManifest, $utf8NoBom)
        $res = Invoke-PsScript $switchScript $explicitArgs
        Assert-True ($res.ExitCode -eq 0 -and $res.Output -match 'PREVIEW_READY=True') "自定义清单路径不可用：$($res.Output)"
        foreach ($badPath in @('..\outside.exe', 'Workbench.Desktop.EXE')) {
            $doc = $originalManifest | ConvertFrom-Json
            $doc.files += [pscustomobject]@{ path = $badPath; size = 0; sha256 = ('0' * 64) }
            $doc.fileCount++
            [IO.File]::WriteAllText($explicit, (ConvertTo-Json -InputObject $doc -Depth 5), $utf8NoBom)
            $res = Invoke-PsScript $switchScript $explicitArgs
            Assert-True ($res.ExitCode -ne 0 -and $res.Output -match 'PREVIEW_READY=False' -and $res.Output -match '文件项无效、重复或越界') "接受了不安全清单路径：$($res.Output)"
        }
        Assert-True (-not [IO.Directory]::Exists($backup)) '发布预检失败不得建立备份目录'
        Assert-True (Test-ByteArrayEqual $fixtureBat ([IO.File]::ReadAllBytes((Join-Path $root '启动个人工作台.bat')))) '发布预检失败不得修改入口'
        Assert-True (@(Get-ChildItem -LiteralPath (Join-Path $root 'data') -Recurse -Filter '*.lock' -Force).Count -eq 0) '不得留下新建的临时锁文件'
    }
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
Write-Host "CUTOVER_ENTRY_TEST PASSED: $caseCount/$caseCount cases"
exit 0
