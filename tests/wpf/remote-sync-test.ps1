# remote-sync-test.ps1：方案 7（SMB 只读镜像 + 快速 TCP 探测 + RDP 映射盘同步助手 + 路径键归一化）单元测试。
# 用法：powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\wpf\remote-sync-test.ps1
param(
    [string]$Repo = '',
    [string]$OutputRoot = (Join-Path $env:TEMP 'wb-wpf-remote')
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }

. (Join-Path $Repo 'app\SessionRemote.ps1')
. (Join-Path $Repo 'app\TaskStore.ps1')
. (Join-Path $Repo 'app\NandParser.ps1')
. (Join-Path $Repo 'app\NandTiming.ps1')
. (Join-Path $Repo 'app\SessionSync.ps1')

$run = Join-Path $OutputRoot ('remote-' + [datetime]::Now.ToString('yyyyMMdd-HHmmss'))
[void][System.IO.Directory]::CreateDirectory($run)
$script:Pass = 0
$script:Fail = 0
$failures = New-Object System.Collections.Generic.List[string]
function Assert-True([bool]$Condition, [string]$Message) {
    if ($Condition) { $script:Pass++ }
    else { $script:Fail++; $failures.Add($Message) }
}
function Write-TestFile([string]$Path, [string]$Text) {
    [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($Path))
    [System.IO.File]::WriteAllText($Path, $Text, (New-Object System.Text.UTF8Encoding($false)))
}

try {
    $fixturesDir = Join-Path $Repo 'tests\wpf\fixtures'
    $sourceA = Join-Path $run 'sourceA\Lot1'
    $sourceB = Join-Path $run 'sourceB\Lot2'
    $mirrorRoot = Join-Path $run 'mirror'
    $fixtureSession = Join-Path $fixturesDir 'session100000.dat'
    $fixtureJson = Join-Path $fixturesDir 'QA PE Single.json'
    [void][System.IO.Directory]::CreateDirectory($sourceA)
    [void][System.IO.Directory]::CreateDirectory($sourceB)
    $cacheDir = Join-Path $run 'cache-version'
    [void][System.IO.Directory]::CreateDirectory($cacheDir)
    Write-TestFile (Join-Path $cacheDir 'sync-cache.json') '{"version":1,"analyzed":{"old":"sig"},"headers":{}}'
    Assert-True ($null -eq (Load-WbSyncCache -Dir $cacheDir)) '旧解析器版本的磁盘缓存必须失效'
    $newCache = @{ rootsDomain='[]'; bindingDomain='{}'; analyzed=@{ current='sig' }; headers=@{} }
    Assert-True ((Save-WbSyncCache -Dir $cacheDir -Cache $newCache) -and (Load-WbSyncCache -Dir $cacheDir).Cache.analyzed.current -eq 'sig') '新版本扫描缓存可保存并重新加载'
    Copy-Item -LiteralPath $fixtureSession -Destination (Join-Path $sourceA 'session100000.dat') -Force
    Copy-Item -LiteralPath $fixtureJson -Destination (Join-Path $sourceA 'QA PE Single.json') -Force
    Copy-Item -LiteralPath $fixtureSession -Destination (Join-Path $sourceB 'session100000.dat') -Force

    $state = New-WbState
    $state.settings.logRoot = $mirrorRoot
    $state.settings.sessionSources = @(
        @{ id = 'src_a'; name = 'A'; uncRoot = (Join-Path $run 'sourceA'); enabled = $true; sameDirJson = $true },
        @{ id = 'src_b'; name = 'B'; uncRoot = (Join-Path $run 'sourceB'); enabled = $true; sameDirJson = $false }
    )
    Assert-True ((Get-WbRemoteCredentialAction -User 'tester' -Password 'secret') -eq 'Write') '输入非空密码时应写入 Windows 凭据'
    Assert-True ((Get-WbRemoteCredentialAction -User 'tester' -Password '') -eq 'ReuseSaved') '空密码默认应沿用已保存凭据'
    Assert-True ((Get-WbRemoteCredentialAction -User 'tester' -Password '' -AllowEmptyPassword $true) -eq 'Write') '显式确认无密码账号后应写入空密码'
    Assert-True ((Get-WbRemoteCredentialAction -User '' -Password 'ignored') -eq 'CurrentIdentity') '未填写账号时应使用当前 Windows 身份'
    $now = [datetimeoffset]::Now

    # 1. 活动写入：源文件保持可写共享，复制后继续追加，再验证增量更新与跳过。
    $activePath = Join-Path $sourceA 'session100000.dat'
    $writer = [System.IO.FileStream]::new($activePath, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite)
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes('<active-write>')
        $writer.Write($bytes, 0, $bytes.Length); $writer.Flush()
        $first = Invoke-WbRemoteMirror -Root $mirrorRoot -State $state -Now $now
        Assert-True ($first.SourceResults[0].Copied -eq 2) '首次活动文件镜像应复制 session 与同目录 JSON'
        $mirrorA = Join-Path $mirrorRoot '_wb_remote\src_a\Lot1\session100000.dat'
        Assert-True ([System.IO.File]::Exists($mirrorA)) '活动 session 镜像不存在'
        $writer.Write($bytes, 0, $bytes.Length); $writer.Flush()
        $second = Invoke-WbRemoteMirror -Root $mirrorRoot -State $state -Now $now
        Assert-True ($second.SourceResults[0].Copied -eq 1) '追加后应只复制变化的 session'
        Assert-True ($second.SourceResults[0].Skipped -eq 1) '来源 A 的未变化 JSON 应跳过'
        Assert-True ($second.SourceResults[1].Copied -eq 0 -and $second.SourceResults[1].Skipped -eq 1) '来源 B 的未变化 session 应跳过'
        $third = Invoke-WbRemoteMirror -Root $mirrorRoot -State $state -Now $now
        Assert-True ($third.SourceResults[0].Copied -eq 0) '未变化时不应重复复制'
    } finally { $writer.Dispose() }

    $mirrorB = Join-Path $mirrorRoot '_wb_remote\src_b\Lot2\session100000.dat'
    Assert-True ([System.IO.File]::Exists($mirrorB)) '多来源同名 session 未分别镜像'
    Assert-True ([System.IO.File]::Exists((Join-Path $mirrorRoot '_wb_remote\src_a\Lot1\QA PE Single.json'))) '同目录 JSON 未镜像'

    # 2. 来源不可达：保留旧镜像，其他来源仍可处理。
    $oldHash = (Get-FileHash -LiteralPath $mirrorA -Algorithm SHA256).Hash
    $state.settings.sessionSources[0].uncRoot = Join-Path $run 'missing-share'
    $failedSource = Invoke-WbRemoteMirror -Root $mirrorRoot -State $state -Now $now
    Assert-True (-not $failedSource.Ok) '不可达来源应使总体结果为失败'
    Assert-True ((Get-FileHash -LiteralPath $mirrorA -Algorithm SHA256).Hash -eq $oldHash) '来源失败时旧镜像被破坏'

    # 3. 目标被独占锁：复制失败不得破坏旧目标。
    $lockTarget = Join-Path $run 'locked-target.dat'
    Write-TestFile $lockTarget 'old-content'
    $lock = [System.IO.FileStream]::new($lockTarget, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
    $copyFailed = $false
    try {
        try { Copy-WbRemoteFileWithRetry -SourcePath $fixtureSession -DestinationPath $lockTarget -Retries 0 } catch { $copyFailed = $true }
    } finally { $lock.Dispose() }
    Assert-True $copyFailed '目标独占锁时复制应失败'
    Assert-True ([System.IO.File]::ReadAllText($lockTarget) -eq 'old-content') '复制失败后旧目标内容变化'

    # 4. JSON 优先级：planRoot 优先于 session 同目录。
    $planRoot = Join-Path $run 'planRoot'
    $planFile = Join-Path $planRoot 'QA PE Single.json'
    $sessionJson = Join-Path $sourceA 'QA PE Single.json'
    Write-TestFile $planFile '{"source":"planRoot"}'
    $session = @{ Script = 'D:\remote\QA PE Single.json'; Dir = $sourceA }
    $resolved = Find-WbSessionPlanPath $session '' $planRoot
    Assert-True ($resolved -eq $planFile) 'planRoot 同名 JSON 未优先'
    [System.IO.File]::Delete($planFile)
    $resolved = Find-WbSessionPlanPath $session '' $planRoot
    Assert-True ($resolved -eq $sessionJson) 'planRoot 无同名文件时未回退 session 同目录 JSON'

    # 5. 非法相对路径必须拒绝。
    $outside = Join-Path $run 'outside\session1.dat'
    $invalidRejected = $false
    try { [void](Get-WbRemoteRelativePath $sourceA $outside) } catch { $invalidRejected = $true }
    Assert-True $invalidRejected '共享根目录外的路径未被拒绝'

    # 6. 解析器应以 Delete 共享模式读取仍被打开的 session。
    $readerShare = [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete
    $reader = [System.IO.FileStream]::new($fixtureSession, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, $readerShare)
    try {
        $parsed = Read-WbSession $fixtureSession
        $parsedHdr = Read-WbSessionHeader $fixtureSession
        Assert-True ($null -ne $parsed -and $null -ne $parsedHdr) 'Read-WbSession / Read-WbSessionHeader 在 Delete 共享锁下返回空'
    } finally { $reader.Dispose() }

    # 7. 快速 TCP 探测（可达端口返回 true；关闭端口与不可达主机在 ~500ms 内快速返回 false）。
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $probePort = $listener.LocalEndpoint.Port
    try {
        Assert-True (Test-WbRemoteTcpPort -HostName '127.0.0.1' -Port $probePort -TimeoutMs 500) '本地监听端口探测应返回 true'
    } finally {
        $listener.Stop()
    }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $closedOk = Test-WbRemoteTcpPort -HostName '127.0.0.1' -Port $probePort -TimeoutMs 500
    $sw.Stop()
    Assert-True (-not $closedOk) '已关闭的本地端口应返回 false'
    Assert-True ($sw.ElapsedMilliseconds -lt 1500) "TCP 探测耗时过长：$($sw.ElapsedMilliseconds) ms"

    # 测试来源分类时模拟端口结果，避免 DNS 或透明代理接管 .invalid。
    $uncSource = @{ uncRoot = '\\nonexistent-wb-host.invalid\share' }
    $uncProbe = & {
        function Test-WbRemoteTcpPort { param($HostName, $Port, $TimeoutMs) return $false }
        Test-WbRemoteSource $uncSource
    }
    Assert-True (-not $uncProbe.Ok -and $uncProbe.Category -eq 'Network' -and $uncProbe.Code -eq 53) 'SMB 和 RDP 均不可达应归类为 Network[53]'
    $blockedSmb = & {
        function Test-WbRemoteTcpPort { param($HostName, $Port, $TimeoutMs) return ($Port -eq 3389) }
        Test-WbRemoteSource $uncSource
    }
    Assert-True (-not $blockedSmb.Ok -and $blockedSmb.Category -eq 'Firewall445' -and $blockedSmb.Code -eq 53) '只有 RDP 可达应归类为 Firewall445[53]'

    # 8. RDP 辅助函数校验（方案 7C，仅使用 RFC 5737 / 示例路径）。
    $rdpText = New-WbRdpFileContent -HostAddress '10.0.0.10' -DriveLetter 'd:'
    Assert-True ($rdpText -match 'full address:s:10\.0\.0\.10') '.rdp 应包含 full address'
    Assert-True ($rdpText -match 'drivestoredirect:s:D:') '.rdp 应规范化 drivestoredirect:s:D:'
    Assert-True ($rdpText -match 'redirectclipboard:i:1') '.rdp 应启用剪贴板重定向'

    $rdpTarget = Get-WbRdpTargetPath -LogRoot 'D:\个人工作台\session\' -HostAddress '10.0.0.10'
    Assert-True ($rdpTarget -eq '\\tsclient\D\个人工作台\session\_wb_rdp\10.0.0.10') "Get-WbRdpTargetPath 返回非预期：$rdpTarget"

    $rdpCmd = Get-WbRdpRegisterCommand -ScriptPathOnTester 'C:\Tools\sync-to-rdp.ps1' -SourceDirOnTester 'D:\TestLogs\Log' -TargetUncOnTester $rdpTarget -IntervalSeconds 60
    Assert-True ($rdpCmd -match 'Register-ScheduledTask' -and $rdpCmd -match 'sync-to-rdp\.ps1' -and $rdpCmd -match 'D:\\TestLogs\\Log' -and $rdpCmd -match '\\\\tsclient\\D\\') 'Get-WbRdpRegisterCommand 生成内容不完整'
    Assert-True ($rdpCmd -match '-MaxDepth 3' -and $rdpCmd -match '-RecentDays 14') 'Get-WbRdpRegisterCommand 应默认包含 -MaxDepth 3 与 -RecentDays 14'
    $rdpCmdCustom = Get-WbRdpRegisterCommand -ScriptPathOnTester 'C:\Tools\sync-to-rdp.ps1' -SourceDirOnTester 'D:\TestLogs\Log' -TargetUncOnTester $rdpTarget -IntervalSeconds 30 -MaxDepth 0 -RecentDays 7
    Assert-True ($rdpCmdCustom -match '-IntervalSeconds 30' -and $rdpCmdCustom -match '-MaxDepth 0' -and $rdpCmdCustom -match '-RecentDays 7') 'Get-WbRdpRegisterCommand 应支持自定义 MaxDepth 与 RecentDays'

    $rdpOnceCmd = Get-WbRdpOnceCommand -ScriptPathOnTester 'C:\Tools\sync-to-rdp.ps1' -SourceDirOnTester 'D:\TestLogs\Log' -TargetUncOnTester $rdpTarget
    Assert-True ($rdpOnceCmd -match '-RunOnce' -and $rdpOnceCmd -notmatch 'Register-ScheduledTask') 'Get-WbRdpOnceCommand 应只执行单次同步且不创建计划任务'
    Assert-True ($rdpOnceCmd -match '-MaxDepth 3' -and $rdpOnceCmd -match '-RecentDays 14') 'Get-WbRdpOnceCommand 应默认包含 -MaxDepth 3 与 -RecentDays 14'

    # 9. tools/sync-to-rdp.ps1 -RunOnce 端到端镜像测试（含 BOM、中文路径、活动写入、增量跳过、深度/天数过滤与断开静默）。
    $rdpScript = Join-Path $Repo 'tools\sync-to-rdp.ps1'
    $scriptBytes = [System.IO.File]::ReadAllBytes($rdpScript)
    Assert-True ($scriptBytes.Length -ge 3 -and $scriptBytes[0] -eq 0xEF -and $scriptBytes[1] -eq 0xBB -and $scriptBytes[2] -eq 0xBF) 'tools/sync-to-rdp.ps1 必须保留 UTF-8 BOM 以兼容 PowerShell 5.1 中文路径'
    $rdpSrc = Join-Path $run 'tester_logs\SubDir'
    $rdpDst = Join-Path $run '个人工作台\session\_wb_rdp\10.0.0.10'
    [void][System.IO.Directory]::CreateDirectory($rdpSrc)
    $rdpSessionSrc = Join-Path $rdpSrc 'session200000.dat'
    $rdpJsonSrc = Join-Path $rdpSrc 'QA PE Single.json'
    Copy-Item -LiteralPath $fixtureSession -Destination $rdpSessionSrc -Force
    Copy-Item -LiteralPath $fixtureJson -Destination $rdpJsonSrc -Force

    $rdpWriter = [System.IO.FileStream]::new($rdpSessionSrc, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite)
    try {
        $extra = [System.Text.Encoding]::UTF8.GetBytes("`r`n<rdp-active>")
        $rdpWriter.Write($extra, 0, $extra.Length); $rdpWriter.Flush()
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $rdpScript -SourceRoots (Join-Path $run 'tester_logs') -TargetRoot $rdpDst -IncludeJson -RunOnce
        Assert-True ($LASTEXITCODE -eq 0) 'sync-to-rdp.ps1 首次 RunOnce 退出码应为 0'
        $rdpSessionDst = Join-Path $rdpDst 'SubDir\session200000.dat'
        $rdpJsonDst = Join-Path $rdpDst 'SubDir\QA PE Single.json'
        Assert-True ([System.IO.File]::Exists($rdpSessionDst)) 'sync-to-rdp.ps1 应镜像中文目标路径下的 session'
        Assert-True ([System.IO.File]::Exists($rdpJsonDst)) 'sync-to-rdp.ps1 -IncludeJson 应镜像同目录 JSON'
        $dstWriteBefore = [System.IO.File]::GetLastWriteTimeUtc($rdpSessionDst).Ticks
        Start-Sleep -Milliseconds 30
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $rdpScript -SourceRoots (Join-Path $run 'tester_logs') -TargetRoot $rdpDst -IncludeJson -RunOnce
        Assert-True ($LASTEXITCODE -eq 0) 'sync-to-rdp.ps1 增量跳过 RunOnce 退出码应为 0'
        Assert-True ([System.IO.File]::GetLastWriteTimeUtc($rdpSessionDst).Ticks -eq $dstWriteBefore) '未变化文件不应被重写'
    } finally {
        $rdpWriter.Dispose()
    }
    # 模拟 \\tsclient 断开（不可达映射盘根）时静默退出，不崩溃
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $rdpScript -SourceRoots (Join-Path $run 'tester_logs') -TargetRoot '\\tsclient\Z\个人工作台\session\_wb_rdp\10.0.0.10' -RunOnce
    Assert-True ($LASTEXITCODE -eq 0) 'sync-to-rdp.ps1 在 tsclient 断开时应静默退出（exit 0）'

    # 9b. -MaxDepth 与 -RecentDays 过滤测试（模拟 Log\Die_xx\Project\session*.dat 及深层 PE100K 目录与历史旧日志）。
    $filterSrc = Join-Path $run 'filter_logs'
    $d0 = $filterSrc
    $d1 = Join-Path $filterSrc 'Die_31_Port_2'
    $d2 = Join-Path $d1 'SLC_PE_Continue'
    $d3 = Join-Path $d2 'PE100K'
    Write-TestFile (Join-Path $d0 'session000000.dat') 'depth-0'
    Write-TestFile (Join-Path $d1 'session111111.dat') 'depth-1'
    Write-TestFile (Join-Path $d2 'session222222.dat') 'depth-2-recent'
    Write-TestFile (Join-Path $d2 'plan_old.json') '{"plan":"old-mtime-companion"}'
    Write-TestFile (Join-Path $d2 'session_old.dat') 'depth-2-old'
    Write-TestFile (Join-Path $d3 'session333333.dat') 'depth-3-too-deep'
    [System.IO.File]::SetLastWriteTimeUtc((Join-Path $d2 'session_old.dat'), [datetime]::UtcNow.AddDays(-30))
    [System.IO.File]::SetLastWriteTimeUtc((Join-Path $d2 'plan_old.json'), [datetime]::UtcNow.AddDays(-60))

    $filterDstLimited = Join-Path $run 'filter_dst_limited'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $rdpScript -SourceRoots $filterSrc -TargetRoot $filterDstLimited -MaxDepth 2 -RecentDays 14 -IncludeJson -RunOnce
    Assert-True ($LASTEXITCODE -eq 0) 'sync-to-rdp.ps1 MaxDepth/RecentDays 过滤 RunOnce 退出码应为 0'
    Assert-True ([System.IO.File]::Exists((Join-Path $filterDstLimited 'session000000.dat'))) '-MaxDepth 2 应复制第 0 层 session'
    Assert-True ([System.IO.File]::Exists((Join-Path $filterDstLimited 'Die_31_Port_2\session111111.dat'))) '-MaxDepth 2 应复制第 1 层 session'
    Assert-True ([System.IO.File]::Exists((Join-Path $filterDstLimited 'Die_31_Port_2\SLC_PE_Continue\session222222.dat'))) '-MaxDepth 2 -RecentDays 14 应复制第 2 层近期 session'
    Assert-True ([System.IO.File]::Exists((Join-Path $filterDstLimited 'Die_31_Port_2\SLC_PE_Continue\plan_old.json'))) '-IncludeJson 应保留近期 session 同目录的旧时间戳 JSON'
    Assert-True (-not [System.IO.File]::Exists((Join-Path $filterDstLimited 'Die_31_Port_2\SLC_PE_Continue\session_old.dat'))) '-RecentDays 14 应跳过 30 天前的旧 session'
    Assert-True (-not [System.IO.File]::Exists((Join-Path $filterDstLimited 'Die_31_Port_2\SLC_PE_Continue\PE100K\session333333.dat'))) '-MaxDepth 2 应跳过第 3 层深目录 session'

    $filterDstAll = Join-Path $run 'filter_dst_all'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $rdpScript -SourceRoots $filterSrc -TargetRoot $filterDstAll -MaxDepth 0 -RecentDays 0 -RunOnce
    Assert-True ($LASTEXITCODE -eq 0) 'sync-to-rdp.ps1 无限制过滤 RunOnce 退出码应为 0'
    Assert-True ([System.IO.File]::Exists((Join-Path $filterDstAll 'Die_31_Port_2\SLC_PE_Continue\session_old.dat'))) '-RecentDays 0 应包含历史旧 session'
    Assert-True ([System.IO.File]::Exists((Join-Path $filterDstAll 'Die_31_Port_2\SLC_PE_Continue\PE100K\session333333.dat'))) '-MaxDepth 0 应包含深层目录 session'

    # 10. SessionSync 路径键归一化（大小写、斜杠、.. 相对段、8.3 短路径）。
    $longSyncDir = Join-Path $run 'LongSyncFolderName\Sub_Dir_Name'
    [void][System.IO.Directory]::CreateDirectory($longSyncDir)
    $syncSession = Join-Path $longSyncDir 'session100000.dat'
    $syncPlan = Join-Path $longSyncDir 'QA PE Single.json'
    Copy-Item -LiteralPath $fixtureSession -Destination $syncSession -Force
    Copy-Item -LiteralPath $fixtureJson -Destination $syncPlan -Force

    $kCanonical = Get-WbPathKey $syncSession
    $kVariant = Get-WbPathKey ($longSyncDir + '\..\Sub_Dir_Name\SESSION100000.DAT')
    Assert-True ($kCanonical -eq $kVariant) 'Get-WbPathKey 应统一大小写与相对路径'
    $fso = New-Object -ComObject Scripting.FileSystemObject
    $shortPath = $fso.GetFile($syncSession).ShortPath
    Assert-True ((Get-WbPathKey $shortPath) -eq $kCanonical) 'Get-WbPathKey 应把 8.3 短路径归一化为长路径'

    $syncState = New-WbState
    $syncTask = New-WbTask -Title 'PathKey同步验证' -Due ([datetimeoffset]::Parse('2026-12-03T08:00:00+08:00')) -Kind 'NandEta' -AutoSync $true -Binding @{
        die = '85'; script = $syncPlan; planPath = $syncPlan
        planHash = (Get-FileHash -LiteralPath $syncPlan -Algorithm SHA256).Hash
        segments = @(@{ sessionPath = $shortPath; relation = 'Continue'; json = $null })
        lastEventTime = '2026-01-01T00:00:00'; eta = $null; pending = $null; pendingSession = $null
    }
    $syncState.tasks = @($syncTask)
    $syncRes = Invoke-WbSyncScan -Root $longSyncDir -State $syncState -Now ([datetimeoffset]::Parse('2026-12-03T09:00:00+08:00')) -Cache @{}
    Assert-True ($syncRes.Ok -and (@($syncRes.Updated) -contains $syncTask.id)) 'SessionSync 应通过 Get-WbPathKey 正确匹配 8.3 短路径绑定的任务'
    Assert-True (@($syncRes.Candidates).Count -eq 0) '已绑定任务的短路径 session 不应被重复识别为候选文件'

    # 11. TaskStore 校验：sessionSources、syncSourceStatus 与 syncMinutes 夹取。
    $tsDir = Join-Path $run 'taskstore'
    $tsState = New-WbState
    $tsState.settings.syncMinutes = 9999
    $tsState.settings.sessionSources = @(@{ id = 'src_1'; name = 'T1'; uncRoot = '\\10.0.0.10\Logs'; enabled = $true; sameDirJson = $false })
    Save-WbState $tsDir $tsState
    $reloaded = (Load-WbState $tsDir).State
    Assert-True ($reloaded.settings.syncMinutes -eq 1440) 'syncMinutes 上界应夹取为 1440'
    Assert-True ($reloaded.settings.sessionSources.Count -eq 1 -and $reloaded.settings.sessionSources[0].name -eq 'T1') 'sessionSources 持久化往返正确'
    Assert-True ($reloaded.settings.syncSourceStatus -is [hashtable]) 'syncSourceStatus 保持为 hashtable'

    # 12. 多日志目录：旧 logRoot 自动迁移、去重，并同步扫描多个目录。
    $legacyRootsState = New-WbState
    $legacyRootsState.settings.logRoot = (Join-Path $run 'legacy-logs')
    $legacyRootsState.settings.logRoots = @()
    [void](Update-WbStateDefaults $legacyRootsState)
    Assert-True (@(Get-WbLogRoots $legacyRootsState).Count -eq 1) '旧版 logRoot 应自动迁移到 logRoots'
    $multiRoot1 = Join-Path $run 'multi-root-1'
    $multiRoot2 = Join-Path $run 'multi-root-2'
    [void][System.IO.Directory]::CreateDirectory($multiRoot1)
    [void][System.IO.Directory]::CreateDirectory($multiRoot2)
    Copy-Item -LiteralPath $fixtureSession -Destination (Join-Path $multiRoot1 'session100001.dat') -Force
    Copy-Item -LiteralPath $fixtureSession -Destination (Join-Path $multiRoot2 'session100002.dat') -Force
    $multiRootState = New-WbState
    $fixtureHeader = Read-WbSessionHeader $fixtureSession
    $multiRootState.tasks = @((New-WbTask -Title '多目录扫描' -Kind 'NandEta' -Binding @{ die = $fixtureHeader.Die; script = $fixtureHeader.Script; segments = @() }))
    [void](Set-WbLogRoots -State $multiRootState -Roots @($multiRoot1, $multiRoot2, $multiRoot1))
    Assert-True (@(Get-WbLogRoots $multiRootState).Count -eq 2) 'logRoots 应去重并保留多个目录'
    Assert-True ([string]$multiRootState.settings.logRoot -eq (Convert-WbLogRootPath $multiRoot1)) '第一个日志目录应作为主日志目录'
    $multiScan = Invoke-WbSyncScan -Roots @($multiRoot1, $multiRoot2) -State $multiRootState -Now $now -Cache @{}
    Assert-True ($multiScan.Ok -and $multiScan.Scanned -eq 2) '同步扫描应覆盖多个日志目录'

    # 13. 测试电脑识别：本机、SMB 来源、RDP 映射盘和直接 UNC 路径。
    $computerState = New-WbState
    Set-WbLogRoots -State $computerState -Roots @($mirrorRoot)
    $computerState.settings.sessionSources = @(@{ id = 'src_ip'; name = 'SMB机'; uncRoot = '\\10.0.0.10\Logs'; enabled = $true; sameDirJson = $false })
    Assert-True ((Get-WbSessionTestComputer -Path (Join-Path $run 'local\session1.dat') -State $computerState) -eq '本机') '本机 Session 应显示本机'
    Assert-True ((Get-WbSessionTestComputer -Path (Join-Path $mirrorRoot '_wb_remote\src_ip\Lot\session1.dat') -State $computerState) -eq '10.0.0.10') 'SMB 镜像 Session 应显示来源 IP'
    Assert-True ((Get-WbSessionTestComputer -Path (Join-Path $mirrorRoot '_wb_rdp\10.0.0.20\session1.dat') -State $computerState) -eq '10.0.0.20') 'RDP 镜像 Session 应显示测试机 IP'
    Assert-True ((Get-WbSessionTestComputer -Path '\\10.0.0.30\Logs\session1.dat' -State $computerState) -eq '10.0.0.30') '直接 UNC Session 应显示共享主机'
    Assert-True ((Get-WbSessionTestComputer -Path (Join-Path $mirrorRoot '_wb_remote\10.0.0.50\Log\session1.dat') -State $computerState) -eq '10.0.0.50') '按 IP 命名的镜像目录应显示对应 IP'

    # 13b. 镜像目录命名：UNC 来源按测试机 IP/主机名，非 UNC 回退来源 ID；旧版来源 ID 目录自动迁移。
    Assert-True ((Get-WbRemoteMirrorFolderName @{ id = 'src_ip2'; uncRoot = '\\10.0.0.40\Logs' }) -eq '10.0.0.40') '镜像目录名应按测试机 IP 命名'
    Assert-True ((Get-WbRemoteMirrorFolderName @{ id = 'src_local'; uncRoot = 'D:\local\logs' }) -eq 'src_local') '非 UNC 来源镜像目录名应回退来源 ID'
    $legacyRoot = Join-Path $run 'legacy-mirror'
    Write-TestFile (Join-Path $legacyRoot '_wb_remote\src_old\Lot\session1.dat') 'legacy'
    Move-WbLegacyMirrorFolder -MirrorRoot (Join-Path $legacyRoot '_wb_remote') -SourceId 'src_old' -TargetFolder '10.0.0.40'
    Assert-True ([System.IO.File]::Exists((Join-Path $legacyRoot '_wb_remote\10.0.0.40\Lot\session1.dat'))) '旧版按来源 ID 命名的镜像目录应迁移为按 IP 命名'
    Assert-True (-not [System.IO.Directory]::Exists((Join-Path $legacyRoot '_wb_remote\src_old'))) '迁移后旧目录应不存在'
    Move-WbLegacyMirrorFolder -MirrorRoot (Join-Path $legacyRoot '_wb_remote') -SourceId 'src_old' -TargetFolder '10.0.0.40'
    Assert-True ([System.IO.File]::Exists((Join-Path $legacyRoot '_wb_remote\10.0.0.40\Lot\session1.dat'))) '旧目录已不存在时重复迁移应静默跳过'

    # 14. 活动未关闭句柄（OpenHandle）真流长度探测：写入方保持打开并追加数据（包括不修改 mtime 的极端场景）。
    $liveDir = Join-Path $run 'live_probe'
    $liveFile = Join-Path $liveDir 'session_live.dat'
    $liveDst = Join-Path $run 'live_probe_dst'
    [void][System.IO.Directory]::CreateDirectory($liveDir)
    Copy-Item -LiteralPath $fixtureSession -Destination $liveFile -Force
    $frozenUtc = [datetime]::UtcNow.AddMinutes(-30)
    [System.IO.File]::SetLastWriteTimeUtc($liveFile, $frozenUtc)

    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $rdpScript -SourceRoots $liveDir -TargetRoot $liveDst -MaxDepth 3 -RecentDays 14 -RunOnce
    Assert-True ($LASTEXITCODE -eq 0) '活动句柄初始同步应成功'
    $liveDstFile = Join-Path $liveDst 'session_live.dat'
    $lenBefore = ([System.IO.FileInfo]::new($liveDstFile)).Length

    $liveCache = @{}
    $liveState = New-WbState
    $liveState.tasks = @((New-WbTask -Title '活动句柄扫描' -Kind 'NandEta' -Binding @{ die = $fixtureHeader.Die; script = $fixtureHeader.Script; segments = @() }))
    $scan1 = Invoke-WbSyncScan -Root $liveDir -State $liveState -Now $now -Cache $liveCache
    Assert-True ($scan1.Changed -eq 1) 'SessionSync 首次扫描应计入 1 个变化文件'

    $liveWriter = [System.IO.FileStream]::new($liveFile, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite)
    try {
        [void]$liveWriter.Seek(0, [System.IO.SeekOrigin]::End)
        $appendBytes = [System.Text.Encoding]::UTF8.GetBytes("`r`n<live-append>")
        $liveWriter.Write($appendBytes, 0, $appendBytes.Length)
        $liveWriter.Flush()

        $sigProbe = Get-WbFileSignature -Path $liveFile -ProbeOpenHandle
        Assert-True ($sigProbe.StartsWith(([string]($lenBefore + $appendBytes.Length) + '|'))) 'Get-WbFileSignature -ProbeOpenHandle 应读取到未关闭句柄的真实流长度'

        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $rdpScript -SourceRoots $liveDir -TargetRoot $liveDst -MaxDepth 3 -RecentDays 14 -RunOnce
        Assert-True ($LASTEXITCODE -eq 0) '活动句柄追加后同步应成功'
        $lenAfter = ([System.IO.FileInfo]::new($liveDstFile)).Length
        Assert-True ($lenAfter -eq ($lenBefore + $appendBytes.Length)) 'sync-to-rdp.ps1 应通过句柄探测识别未关闭文件的新增长度并复制'

        $scan2 = Invoke-WbSyncScan -Root $liveDir -State $liveState -Now $now -Cache $liveCache
        Assert-True ($scan2.Changed -eq 1) 'SessionSync 在活动句柄追加后应刷新缓存并重新解析'
    } finally {
        $liveWriter.Dispose()
    }

    # 14b. 临时 ETA：已知循环 + 未知单次阶段可生成下限；严格匹配的续跑 session 自动并入并在数据充分后升级 final。
    $provisionalRoot = Join-Path $run 'provisional'
    [void][System.IO.Directory]::CreateDirectory($provisionalRoot)
    $provisionalPlan = Join-Path $provisionalRoot 'Provisional.json'
    $provisionalInitial = Join-Path $provisionalRoot 'session300000.dat'
    $provisionalNext = Join-Path $provisionalRoot 'session300001.dat'
    Write-TestFile $provisionalPlan (@'
{
  "parameter_": { "TaskID": "Provisional ETA" },
  "root": {
    "program_01": { "folder": "program", "specifiedblock": ["100"], "duplication": 150, "delay(ms)": 0, "Loginterval": 10 },
    "pagerd_0001": { "folder": "pagerd1" },
    "pagerd_0002": { "folder": "pagerd2" },
    "delay_0001": { "folder": "delay1", "interval(s)": 60 }
  }
}
'@)
    Write-TestFile $provisionalInitial ("<Script> $provisionalPlan`r`n<Die> 85`r`n[20261203-100000]program_01 <block> 100 <cycle> 0`r`n[20261203-101020]program_01 <block> 100 <cycle> 100`r`n")
    Write-TestFile $provisionalNext ("<Script> $provisionalPlan`r`n<Die> 85`r`n[20261203-102000]pagerd_0001 <progress> 50`r`n[20261203-102100]pagerd_0002 <progress> 50`r`n")

    $provisionalPlanObj = New-WbPlan $provisionalPlan
    $initialSession = Read-WbSession $provisionalInitial
    $partialTiming = Get-WbTiming -Plan $provisionalPlanObj -Segments @(@{ Session = $initialSession; Relation = 'NewSegment'; Plan = $provisionalPlanObj }) -Now ([datetime]::Parse('2026-12-03T11:00:00')) -ExternalWaitMinutes 0
    Assert-True ($partialTiming.Status -eq 'Partial' -and -not $partialTiming.Complete -and $null -eq $partialTiming.Eta) '部分结果应保持 Partial / Complete=false / Eta=null'
    Assert-True ($null -ne $partialTiming.ProvisionalEta -and @($partialTiming.Unknown).Count -eq 2) '部分结果应生成临时 ETA 并保留未知阶段'
    Assert-True ((@($partialTiming.Diagnostics) -join "`n") -match '未包含未知阶段') '临时 ETA 诊断应明确未包含未知阶段'

    $provisionalState = New-WbState
    $provisionalTask = New-WbTask -Title '临时 ETA 同步验证' -Kind 'NandEta' -AutoSync $true -Binding @{
        die = '85'; script = $provisionalPlan; planPath = $provisionalPlan; planHash = $provisionalPlanObj.Sha256
        segments = @(@{ sessionPath = $provisionalInitial; relation = 'NewSegment'; json = $provisionalPlan })
        lastEventTime = $partialTiming.LastEventTime.ToString('o'); eta = $null; etaKind = 'provisional'
        provisionalEta = $null
        unknownStages = @($partialTiming.Unknown); knownSeconds = [double]$partialTiming.KnownSeconds; externalWaitSeconds = 0.0
        pending = 'incomplete'; pendingSession = $null
    }
    Assert-True ($null -eq $provisionalTask.due -and $null -eq $provisionalTask.binding.provisionalEta) '临时 ETA 待办不应写入截止时间'
    $provisionalState.tasks = @($provisionalTask)
    $provisionalCache = @{}
    $provisionalScan = Invoke-WbSyncScan -Root $provisionalRoot -State $provisionalState -Now ([datetimeoffset]::Parse('2026-12-03T11:00:00+08:00')) -Cache $provisionalCache
    Assert-True (@($provisionalScan.AutoMerged).Count -eq 1) '严格匹配的续跑 session 应自动并入'
    Assert-True (@($provisionalScan.Updated) -contains $provisionalTask.id) '自动并入后应继续更新临时状态'
    Assert-True (@($provisionalTask.binding.segments).Count -eq 2 -and $provisionalTask.binding.etaKind -eq 'provisional') '并入后应保留 provisional 状态'
    Assert-True ($provisionalTask.binding.pending -eq 'incomplete' -and $null -eq $provisionalTask.binding.pendingSession) '并入后应清除候选并标记仍缺少未知阶段'
    Assert-True ($null -eq $provisionalTask.due -and $null -eq $provisionalTask.binding.provisionalEta -and @($provisionalTask.binding.unknownStages).Count -ge 1) '数据不足时不应写入截止时间，但应保留未知阶段'

    Add-Content -LiteralPath $provisionalNext -Value '[20261203-102200]delay_0001 <state> done' -Encoding UTF8
    $finalScan = Invoke-WbSyncScan -Root $provisionalRoot -State $provisionalState -Now ([datetimeoffset]::Parse('2026-12-03T11:05:00+08:00')) -Cache $provisionalCache
    Assert-True (@($finalScan.Updated) -contains $provisionalTask.id) '数据充分后应更新最终 ETA'
    Assert-True ($provisionalTask.binding.etaKind -eq 'final' -and $null -eq $provisionalTask.binding.provisionalEta) '数据充分后应升级 final'
    Assert-True ($null -eq $provisionalTask.binding.pending) '最终 ETA 应清除 incomplete'
    Assert-True (-not [string]::IsNullOrWhiteSpace([string]$provisionalTask.due) -and [string]$provisionalTask.due -eq [string]$provisionalTask.binding.eta) '数据充分后应写入截止时间'

    # 14c. 临时 ETA 与没有截止时间的待办不触发到期提醒，也不进入今日/本周/逾期 KPI；旧数据缺少 etaKind 时仍按 final 处理。
    $provisionalReminderState = New-WbState
    $pastDue = [datetimeoffset]::Now.AddHours(-2)
    $provisionalReminderTask = New-WbTask -Title '临时提醒验证' -Due $pastDue -Kind 'NandEta' -AutoSync $true -Binding @{ etaKind = 'provisional' }
    $noDueReminderTask = New-WbTask -Title '无截止提醒验证' -Kind 'NandEta' -AutoSync $true -Binding @{ etaKind = 'provisional' }
    $finalReminderTask = New-WbTask -Title '最终提醒验证' -Due $pastDue -Kind 'NandEta' -AutoSync $true -Binding @{ die = '85' }
    $provisionalReminderState.tasks = @($provisionalReminderTask, $noDueReminderTask, $finalReminderTask)
    $reminders = @(Get-WbDueReminders $provisionalReminderState ([datetimeoffset]::Now))
    Assert-True ($reminders.Count -eq 1 -and $reminders[0].id -eq $finalReminderTask.id) '临时 ETA 与无截止时间的待办不应触发到期提醒，旧数据仍应提醒'
    $provisionalViews = Get-WbTaskViews $provisionalReminderState ([datetimeoffset]::Now)
    Assert-True ($provisionalViews.Counts.Overdue -eq 1 -and @($provisionalViews.Overdue).Count -eq 1 -and @($provisionalViews.Active).Count -eq 3) '临时 ETA 与无截止时间的待办不应计入逾期 KPI，但应保留在活动待办中'
    Assert-True ((Get-WbBucket $provisionalReminderTask ([datetimeoffset]::Now)) -eq 'Provisional' -and (Get-WbBucket $noDueReminderTask ([datetimeoffset]::Now)) -eq 'Provisional') '临时 ETA 与无截止时间应使用独立分桶'
    Assert-True ($provisionalViews.Active[-1].id -eq $noDueReminderTask.id) '没有截止时间的待办应排在最后'

    # 14d. 严格续跑校验：任一条件不满足都不并入；绑定 session 追加进度时临时 ETA 继续更新；多个候选转人工确认。
    $strictRoot = Join-Path $run 'provisional-strict'
    $rejectDir = Join-Path $run 'provisional-strict-reject'
    [void][System.IO.Directory]::CreateDirectory($strictRoot)
    [void][System.IO.Directory]::CreateDirectory($rejectDir)
    $strictPlan = Join-Path $strictRoot 'Provisional.json'
    Copy-Item -LiteralPath $provisionalPlan -Destination $strictPlan -Force
    $strictOtherPlan = Join-Path $rejectDir 'Provisional.json'
    Write-TestFile $strictOtherPlan ((Get-Content -LiteralPath $strictPlan -Raw -Encoding UTF8) -replace 'Provisional ETA', 'Provisional ETA Other')
    $strictInitial = Join-Path $strictRoot 'session500000.dat'
    Write-TestFile $strictInitial ("<Script> $strictPlan`r`n<Die> 85`r`n[20261203-100000]program_01 <block> 100 <cycle> 0`r`n[20261203-101020]program_01 <block> 100 <cycle> 100`r`n")
    $strictPlanObj = New-WbPlan $strictPlan
    $strictTiming = Get-WbTiming -Plan $strictPlanObj -Segments @(@{ Session = (Read-WbSession $strictInitial); Relation = 'NewSegment'; Plan = $strictPlanObj }) -Now ([datetime]::Parse('2026-12-03T11:00:00')) -ExternalWaitMinutes 0
    $strictTask = New-WbTask -Title '严格校验验证' -Kind 'NandEta' -AutoSync $true -Binding @{
        die = '85'; script = $strictPlan; planPath = $strictPlan; planHash = $strictPlanObj.Sha256
        segments = @(@{ sessionPath = $strictInitial; relation = 'NewSegment'; json = $strictPlan })
        lastEventTime = $strictTiming.LastEventTime.ToString('o'); eta = $null; etaKind = 'provisional'
        provisionalEta = $null
        unknownStages = @($strictTiming.Unknown); knownSeconds = [double]$strictTiming.KnownSeconds; externalWaitSeconds = 0.0
        pending = 'incomplete'; pendingSession = $null
    }
    $strictState = New-WbState
    $strictState.tasks = @($strictTask)
    $strictCache = @{}
    $strictNow = [datetimeoffset]::Parse('2026-12-03T11:00:00+08:00')

    $rejectCases = @(
        @{ Name = 'session500101.dat'; Body = "<Script> $strictPlan`r`n<Die> 86`r`n[20261203-103000]pagerd_0001 <progress> 50`r`n"; Reason = 'Die 不一致' }
        @{ Name = 'session500102.dat'; Body = "<Script> $(Join-Path $rejectDir 'Other.json')`r`n<Die> 85`r`n[20261203-103000]pagerd_0001 <progress> 50`r`n"; Reason = '测试脚本不一致' }
        @{ Name = 'session500103.dat'; Body = "<Script> $strictOtherPlan`r`n<Die> 85`r`n[20261203-103000]pagerd_0001 <progress> 50`r`n"; Reason = '候选测试 JSON 与原计划不一致' }
        @{ Name = 'session500104.dat'; Body = "<Script> $strictPlan`r`n<Die> 85`r`n[20261203-090000]pagerd_0001 <progress> 50`r`n"; Reason = '早于现有链尾' }
        @{ Name = 'session500105.dat'; Body = "<Script> $strictPlan`r`n<Die> 85`r`n"; Reason = '没有有效首末事件时间' }
        @{ Name = 'session500106.dat'; Body = "<Script> $strictPlan`r`n<Die> 85`r`n[20261203-103000]unknown_step <progress> 50`r`n"; Reason = '尚未命中任何计划步骤' }
    )
    foreach ($case in $rejectCases) {
        $rejectPath = Join-Path $rejectDir $case.Name
        Write-TestFile $rejectPath $case.Body
        $rejected = Test-WbContinuationCandidate -Task $strictTask -Session (Read-WbSession $rejectPath) -Now $strictNow
        Assert-True (-not $rejected.Ok -and ([string]$rejected.Reason) -match ([regex]::Escape($case.Reason))) ("严格校验应拒绝（" + $case.Reason + "），实际：" + [string]$rejected.Reason)
    }

    Add-Content -LiteralPath $strictInitial -Value '[20261203-102000]program_01 <block> 100 <cycle> 120' -Encoding UTF8
    $appendScan = Invoke-WbSyncScan -Root $strictRoot -State $strictState -Now $strictNow -Cache $strictCache
    Assert-True (@($appendScan.Updated) -contains $strictTask.id -and $strictTask.binding.etaKind -eq 'provisional' -and $null -eq $strictTask.due) '绑定 session 追加进度时应保持 provisional 且不写截止时间'

    Write-TestFile (Join-Path $strictRoot 'session500001.dat') ("<Script> $strictPlan`r`n<Die> 85`r`n[20261203-103000]pagerd_0001 <progress> 50`r`n")
    Write-TestFile (Join-Path $strictRoot 'session500002.dat') ("<Script> $strictPlan`r`n<Die> 85`r`n[20261203-103100]pagerd_0001 <progress> 50`r`n")
    $ambiguousScan = Invoke-WbSyncScan -Root $strictRoot -State $strictState -Now $strictNow -Cache $strictCache
    Assert-True (@($ambiguousScan.AutoMerged).Count -eq 0 -and $strictTask.binding.pending -eq 'needsConfirm' -and @($strictTask.binding.segments).Count -eq 1 -and $null -eq $strictTask.due) '多个歧义候选应转人工确认且不改动原状态'

    # 14e. 旧数据收敛：已写入临时截止时间的临时待办，在下次同步时清空截止时间。
    $legacyRoot = Join-Path $run 'provisional-legacy'
    [void][System.IO.Directory]::CreateDirectory($legacyRoot)
    $legacyPlan = Join-Path $legacyRoot 'Provisional.json'
    Copy-Item -LiteralPath $provisionalPlan -Destination $legacyPlan -Force
    $legacySession = Join-Path $legacyRoot 'session600000.dat'
    Write-TestFile $legacySession ("<Script> $legacyPlan`r`n<Die> 85`r`n[20261203-100000]program_01 <block> 100 <cycle> 0`r`n[20261203-101020]program_01 <block> 100 <cycle> 100`r`n")
    $legacyPlanObj = New-WbPlan $legacyPlan
    $legacyTiming = Get-WbTiming -Plan $legacyPlanObj -Segments @(@{ Session = (Read-WbSession $legacySession); Relation = 'NewSegment'; Plan = $legacyPlanObj }) -Now ([datetime]::Parse('2026-12-03T11:00:00')) -ExternalWaitMinutes 0
    $legacyTask = New-WbTask -Title '旧临时待办' -Due ([datetimeoffset]$legacyTiming.ProvisionalEta) -Kind 'NandEta' -AutoSync $true -Binding @{
        die = '85'; script = $legacyPlan; planPath = $legacyPlan; planHash = $legacyPlanObj.Sha256
        segments = @(@{ sessionPath = $legacySession; relation = 'NewSegment'; json = $legacyPlan })
        lastEventTime = $legacyTiming.LastEventTime.ToString('o'); eta = $null; etaKind = 'provisional'
        provisionalEta = ([datetimeoffset]$legacyTiming.ProvisionalEta).ToString('o')
        unknownStages = @($legacyTiming.Unknown); knownSeconds = [double]$legacyTiming.KnownSeconds; externalWaitSeconds = 0.0
        pending = 'incomplete'; pendingSession = $null
    }
    $legacyState = New-WbState
    $legacyState.tasks = @($legacyTask)
    $legacyScan = Invoke-WbSyncScan -Root $legacyRoot -State $legacyState -Now $strictNow -Cache @{}
    Assert-True ($null -eq $legacyTask.due -and $null -eq $legacyTask.binding.provisionalEta -and @($legacyScan.Updated) -contains $legacyTask.id) '旧临时待办应在下次同步时清空截止时间'
    Assert-True ((@($legacyScan.Notes) -join "`n") -match '已清空原临时时间') '清空旧临时截止时间应给出说明'

    # 15. cmdkey 凭据通路：使用 .invalid 测试目标，写入后立即清理，不影响真实主机。
    $cmdkeyArgs = @(Get-WbCmdkeyArguments -Target '10.0.0.10' -User 'wbuser')
    Assert-True (($cmdkeyArgs -join ' ') -eq '/add:10.0.0.10 /user:wbuser /pass:') 'cmdkey 参数应为 目标/账号//pass: 提示'
    Assert-True (-not (Set-WbRemoteCredential -Target '' -User 'wbuser').Ok) '缺少目标时凭据写入应失败'
    $credWithPassword = Set-WbRemoteCredential -Target 'wb-credtest-a.invalid' -User 'wbuser-a' -Password 'wb-pass-a'
    Assert-True ($credWithPassword.Ok) ('带密码凭据写入失败：' + $credWithPassword.Message)
    $credEmpty = Set-WbRemoteCredential -Target 'wb-credtest-b.invalid' -User 'wbuser-b' -Password ''
    Assert-True ($credEmpty.Ok) ('空密码凭据写入失败：' + $credEmpty.Message)
    $credListed = (& cmdkey.exe '/list:wb-credtest-a.invalid' | Out-String)
    Assert-True ($credListed -match 'wbuser-a') '凭据应出现在 Windows 凭据管理器'
    [void](& cmdkey.exe '/delete:wb-credtest-a.invalid')
    [void](& cmdkey.exe '/delete:wb-credtest-b.invalid')

    # 16. 多来源中继（sync-to-rdp.ps1）：每个来源归档到 src_N_<名称> 子目录；盘符根目录用盘符命名。
    $relayA = Join-Path $run 'relay-a'
    $relayB = Join-Path $run 'relay-b'
    $relayTarget = Join-Path $run 'relay-target'
    Write-TestFile (Join-Path $relayA 'Log\session000001.dat') 'a'
    Write-TestFile (Join-Path $relayB 'Log\session000002.dat') 'b'
    & $rdpScript -SourceRoots @($relayA, $relayB) -TargetRoot $relayTarget -RunOnce
    Assert-True ([System.IO.File]::Exists((Join-Path $relayTarget 'src_1_relay-a\Log\session000001.dat'))) '多来源中继应按 src_1_<名称> 归档第一个来源'
    Assert-True ([System.IO.File]::Exists((Join-Path $relayTarget 'src_2_relay-b\Log\session000002.dat'))) '多来源中继应按 src_2_<名称> 归档第二个来源'
    # 17. 日志目录包含不存在的盘符根目录时，来源标注与远程镜像均不得抛“找不到驱动器”。
    $missingDrive = @('B', 'M', 'Q', 'R', 'Z') | Where-Object { -not [System.IO.Directory]::Exists(($_ + ':\')) } | Select-Object -First 1
    if (-not $missingDrive) { $missingDrive = 'M' }
    $missingRoot = ($missingDrive + ':\')
    $missingState = New-WbState
    Set-WbLogRoots -State $missingState -Roots @($missingRoot, $mirrorRoot) | Out-Null
    $labelWithMissingDrive = Get-WbSessionTestComputer -Path (Join-Path $mirrorRoot '_wb_remote\src_a\Lot1\session100000.dat') -State $missingState
    Assert-True (-not [string]::IsNullOrWhiteSpace($labelWithMissingDrive)) '日志目录含不存在盘符时来源标注不应失败'
    $mirrorMissingState = New-WbState
    Set-WbLogRoots -State $mirrorMissingState -Roots @($missingRoot) | Out-Null
    $mirrorMissingState.settings.sessionSources = @(@{ id = 'src_x'; name = 'x'; uncRoot = (Join-Path $run 'missing-share'); enabled = $true; sameDirJson = $true; user = '' })
    $mirrorOnMissingRoot = Invoke-WbRemoteMirror -Root $missingRoot -State $mirrorMissingState -Now $now
    Assert-True (-not $mirrorOnMissingRoot.Ok -and (($mirrorOnMissingRoot.SourceResults[0].Message + ($mirrorOnMissingRoot.Notes -join ' ')) -notmatch '驱动器')) '首个日志目录盘符不存在时远程镜像应返回来源失败而非驱动器异常'

} finally {
    $result = [pscustomobject]@{
        Passed = ($failures.Count -eq 0); Pass = $script:Pass; Fail = $script:Fail; Failures = @($failures.ToArray()); Run = $run
        CheckedAt = [datetimeoffset]::Now.ToString('o')
    }
    [System.IO.File]::WriteAllText((Join-Path $run 'results.json'), ($result | ConvertTo-Json -Depth 5), (New-Object System.Text.UTF8Encoding($false)))
    $result | ConvertTo-Json -Depth 5
    if ($failures.Count -gt 0) { exit 1 }
}
