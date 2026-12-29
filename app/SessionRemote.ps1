# SessionRemote.ps1：方案 7 的 SMB/UNC 只读镜像模块与 RDP 映射盘同步助手（方案 7C）。
# 只读取测试机共享目录，并将快照写入本地镜像；不修改、删除或重命名测试机文件。

function Get-WbRemoteErrorInfo($Exception) {
    $code = 0
    $current = $Exception
    while ($null -ne $current) {
        # .NET 文件 IO 错误（IOException 等）同样携带 0x8007xxxx 形式的 Win32 错误码，需一并识别；
        # 方法调用包装异常（0x80131xxx）不是有效错误码，跳过继续向内查找。
        if (($current.HResult -band 0x80070000) -eq 0x80070000) { $code = $current.HResult -band 0xFFFF; break }
        $current = $current.InnerException
    }
    if ($code -eq 0 -and $null -ne $Exception) { $code = $Exception.HResult -band 0xFFFF }
    $category = 'Unknown'
    switch ($code) {
        5 { $category = 'AccessDenied' }
        53 { $category = 'Network' }
        67 { $category = 'Share' }
        1219 { $category = 'Logon' }
        1326 { $category = 'Logon' }
        1909 { $category = 'Policy' }
        1920 { $category = 'Policy' }
        1231 { $category = 'Network' }
        64 { $category = 'Network' }
        123 { $category = 'Path' }
        3 { $category = 'Path' }
        2 { $category = 'Path' }
    }
    $message = '未知错误'
    $current = $Exception
    while ($null -ne $current) {
        if (-not [string]::IsNullOrWhiteSpace([string]$current.Message)) { $message = [string]$current.Message }
        $current = $current.InnerException
    }
    return @{ Category = $category; Code = $code; Message = $message }
}

function Test-WbRemoteTcpPort {
    param(
        [string]$HostName,
        [int]$Port,
        [int]$TimeoutMs = 500
    )
    if ([string]::IsNullOrWhiteSpace($HostName) -or $Port -le 0) { return $false }
    if ($TimeoutMs -lt 50) { $TimeoutMs = 50 }
    $client = $null
    $iar = $null
    try {
        $client = New-Object System.Net.Sockets.TcpClient
        $iar = $client.BeginConnect($HostName.Trim(), $Port, $null, $null)
        if (-not $iar.AsyncWaitHandle.WaitOne($TimeoutMs, $false)) { return $false }
        $client.EndConnect($iar)
        return $true
    } catch {
        return $false
    } finally {
        if ($null -ne $iar -and $null -ne $iar.AsyncWaitHandle) {
            try { $iar.AsyncWaitHandle.Close() } catch { }
        }
        if ($null -ne $client) {
            try { $client.Close() } catch { }
            try { $client.Dispose() } catch { }
        }
    }
}

function Test-WbRemoteSource($Source) {
    $root = [string]$Source.uncRoot
    if (-not $root) { return @{ Ok = $false; Category = 'Path'; Code = 0; Message = '未填写 UNC 根目录' } }
    if ($root -match '^\\\\([^\\]+)\\[^\\]+') {
        $hostName = $Matches[1]
        if (-not (Test-WbRemoteTcpPort -HostName $hostName -Port 445 -TimeoutMs 500)) {
            if (Test-WbRemoteTcpPort -HostName $hostName -Port 3389 -TimeoutMs 500) {
                return @{
                    Ok       = $false
                    Category = 'Firewall445'
                    Code     = 53
                    Message  = 'SMB 445 不可达，但 RDP 3389 可达（跨网段 445 可能被策略拦截，建议改用下方「RDP 映射盘同步助手」或联系 IT 放行 445）'
                }
            }
            return @{
                Ok       = $false
                Category = 'Network'
                Code     = 53
                Message  = "无法连接主机 $hostName 的 445 端口（主机离线或网络不可达）"
            }
        }
    }
    try {
        # 直接枚举以保留 Windows 原始错误码（53/67/5 等）；Directory.Exists 会吞掉这些信息。
        [void][System.IO.Directory]::EnumerateFiles($root, 'session*.dat', [System.IO.SearchOption]::TopDirectoryOnly)
        return @{ Ok = $true; Category = $null; Code = 0; Message = '共享目录可以访问' }
    } catch {
        $info = Get-WbRemoteErrorInfo $_.Exception
        return @{ Ok = $false; Category = $info.Category; Code = $info.Code; Message = $info.Message }
    }
}

function Get-WbRemoteCredentialAction {
    param([string]$User, [string]$Password, [bool]$AllowEmptyPassword = $false)
    if ([string]::IsNullOrWhiteSpace($User)) { return 'CurrentIdentity' }
    if ([string]::IsNullOrEmpty($Password) -and -not $AllowEmptyPassword) { return 'ReuseSaved' }
    return 'Write'
}
# cmdkey 凭据通路：密码经标准输入传入（/pass: 空值时 cmdkey 会交互索要密码），不出现在命令行参数里；空行即无密码。
function Get-WbCmdkeyArguments([string]$Target, [string]$User) {
    return @("/add:$Target", "/user:$User", '/pass:')
}

function Set-WbRemoteCredential {
    param(
        [string]$Target,
        [string]$User,
        [string]$Password = ''
    )
    if ([string]::IsNullOrWhiteSpace($Target) -or [string]::IsNullOrWhiteSpace($User)) {
        return @{ Ok = $false; Code = -1; Message = '缺少凭据目标或账号' }
    }
    try {
        $argList = @(Get-WbCmdkeyArguments -Target $Target.Trim() -User $User.Trim())
        $output = ([string]$Password | & cmdkey.exe @argList 2>&1 | Out-String).Trim()
        $code = $LASTEXITCODE
    } catch {
        return @{ Ok = $false; Code = -1; Message = $_.Exception.Message }
    }
    $ok = ($code -eq 0)
    $message = $(if ($ok) { 'cmdkey 写入成功' } else { "cmdkey 失败（exit $code）：$output" })
    return @{ Ok = $ok; Code = $code; Message = $message; Output = $output }
}

# 断开指定主机的现有 SMB 会话，让新写入的凭据在下次连接时生效；本来没有会话时报错属正常。
function Clear-WbRemoteSession([string]$HostName) {
    if ([string]::IsNullOrWhiteSpace($HostName)) { return }
    try { [void](& net.exe use "\\$HostName" /delete /y 2>&1 | Out-String) } catch { }
}

function Get-WbRemoteRelativePath([string]$Root, [string]$FullPath) {
    $rootFull = [System.IO.Path]::GetFullPath($Root).TrimEnd('\', '/')
    $fileFull = [System.IO.Path]::GetFullPath($FullPath)
    $prefix = $rootFull + '\'
    if (-not $fileFull.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw '文件路径超出共享根目录'
    }
    $relative = $fileFull.Substring($prefix.Length)
    foreach ($part in ($relative -split '[\\/]')) {
        if ($part -eq '..' -or $part -eq '.') { throw '共享文件包含非法相对路径' }
    }
    return $relative
}

function Get-WbRemoteHostName([string]$UncRoot) {
    if ($UncRoot -match '^\\\\([^\\]+)\\[^\\]+') { return $Matches[1] }
    return ''
}

# 镜像子目录名：UNC 来源用测试机 IP/主机名（如 10.13.103.5），非 UNC 已实现来源回退来源 ID。
function Get-WbRemoteMirrorFolderName($Source) {
    $hostName = Get-WbRemoteHostName ([string]$Source.uncRoot)
    if ($hostName) { return $hostName }
    return [string]$Source.id
}

# 旧版本镜像按来源 ID 命名（_wb_remote\src_xxx）；首次运行自动改名迁移，避免重复复制。
function Move-WbLegacyMirrorFolder {
    param([string]$MirrorRoot, [string]$SourceId, [string]$TargetFolder)
    if (-not $MirrorRoot -or -not $SourceId -or $TargetFolder -eq $SourceId) { return }
    $legacy = Join-Path $MirrorRoot $SourceId
    $target = Join-Path $MirrorRoot $TargetFolder
    if ([System.IO.Directory]::Exists($legacy) -and -not [System.IO.Directory]::Exists($target)) {
        try { [System.IO.Directory]::Move($legacy, $target) } catch { }
    }
}

function Get-WbSessionTestComputer {
    param(
        [string]$Path,
        $State
    )
    if ([string]::IsNullOrWhiteSpace($Path)) { return '本机' }
    $full = [System.IO.Path]::GetFullPath($Path)
    foreach ($root in @(Get-WbLogRoots $State)) {
        foreach ($kind in @('remote', 'rdp')) {
            $base = [System.IO.Path]::Combine($root, $(if ($kind -eq 'remote') { '_wb_remote' } else { '_wb_rdp' }))
            try { $relative = Get-WbRemoteRelativePath $base $full } catch { continue }
            $parts = @($relative -split '[\\/]')
            if ($parts.Count -eq 0 -or -not $parts[0]) { continue }
            if ($kind -eq 'rdp') { return $parts[0] }
            $sourceId = $parts[0]
            foreach ($source in @($State.settings.sessionSources)) {
                if ([string]$source.id -eq $sourceId) {
                    $hostName = Get-WbRemoteHostName ([string]$source.uncRoot)
                    if ($hostName) { return $hostName }
                    if ([string]$source.name) { return [string]$source.name }
                    break
                }
            }
            return $sourceId
        }
    }
    if ($full -match '^\\\\([^\\]+)\\') { return $Matches[1] }
    return '本机'
}

function Copy-WbRemoteFileAtomic {
    param(
        [Parameter(Mandatory)][string]$SourcePath,
        [Parameter(Mandatory)][string]$DestinationPath,
        [byte[]]$Buffer = $null
    )
    $destinationFull = [System.IO.Path]::GetFullPath($DestinationPath)
    $destinationDir = [System.IO.Path]::GetDirectoryName($destinationFull)
    [void][System.IO.Directory]::CreateDirectory($destinationDir)
    $temp = $destinationFull + '.part-' + [guid]::NewGuid().ToString('N')
    $share = [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete
    $source = $null
    $target = $null
    try {
        $source = [System.IO.FileStream]::new($SourcePath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, $share)
        $sourceLength = $source.Length
        $sourceWriteUtc = [System.IO.File]::GetLastWriteTimeUtc($SourcePath)
        $target = [System.IO.FileStream]::new($temp, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        if ($null -eq $Buffer -or $Buffer.Length -eq 0) { $Buffer = [byte[]]::new(1048576) }
        $remaining = $sourceLength
        while ($remaining -gt 0) {
            $read = $source.Read($buffer, 0, [int][math]::Min($buffer.Length, $remaining))
            if ($read -le 0) { throw '源文件在复制过程中被截断' }
            $target.Write($buffer, 0, $read)
            $remaining -= $read
        }
        $target.Flush($true)
        $target.Dispose(); $target = $null
        [System.IO.File]::SetLastWriteTimeUtc($temp, $sourceWriteUtc)
        if ([System.IO.File]::Exists($destinationFull)) {
            $backup = $destinationFull + '.bak-' + [guid]::NewGuid().ToString('N')
            try { [System.IO.File]::Replace($temp, $destinationFull, $backup) }
            finally { if ([System.IO.File]::Exists($backup)) { [System.IO.File]::Delete($backup) } }
        } else {
            [System.IO.File]::Move($temp, $destinationFull)
        }
        return @{ Ok = $true; Length = $sourceLength; LastWriteTimeUtc = $sourceWriteUtc }
    } finally {
        if ($null -ne $target) { $target.Dispose() }
        if ($null -ne $source) { $source.Dispose() }
        if ([System.IO.File]::Exists($temp)) { [System.IO.File]::Delete($temp) }
    }
}

function Copy-WbRemoteFileWithRetry {
    param(
        [Parameter(Mandatory)][string]$SourcePath,
        [Parameter(Mandatory)][string]$DestinationPath,
        [int]$Retries = 2,
        [byte[]]$Buffer = $null
    )
    if ($null -eq $Buffer -or $Buffer.Length -eq 0) { $Buffer = [byte[]]::new(1048576) }
    $lastError = $null
    for ($attempt = 0; $attempt -le $Retries; $attempt++) {
        try { return Copy-WbRemoteFileAtomic -SourcePath $SourcePath -DestinationPath $DestinationPath -Buffer $Buffer }
        catch {
            $lastError = $_
            if ($attempt -lt $Retries) { Start-Sleep -Milliseconds (150 * ($attempt + 1)) }
        }
    }
    throw $lastError
}

function Get-WbMirrorJsonNames([string]$Directory) {
    foreach ($path in [System.IO.Directory]::EnumerateFiles($Directory, '*.json', [System.IO.SearchOption]::TopDirectoryOnly)) {
        [System.IO.Path]::GetFileName($path)
    }
}

function Invoke-WbRemoteMirror {
    param(
        [string]$Root,
        [Parameter(Mandatory)]$State,
        [Parameter(Mandatory)][datetimeoffset]$Now
    )
    $result = @{
        Ok = $true; CheckedAt = $Now.ToString('o'); SourceResults = @(); Notes = @()
        Copied = 0; Skipped = 0
    }
    $sources = @($State.settings.sessionSources | Where-Object { $_.enabled })
    if ($sources.Count -eq 0) { return $result }
    if (-not $Root) {
        $result.Ok = $false
        $result.Notes += '已启用内网来源，但尚未设置本地日志目录'
        return $result
    }
    $mirrorRoot = [System.IO.Path]::Combine($Root, '_wb_remote')
    if ($null -eq $State.settings.syncSourceStatus -or $State.settings.syncSourceStatus -isnot [hashtable]) {
        $State.settings.syncSourceStatus = @{}
    }
    $copyBuffer = New-Object byte[] 1048576
    $usedFolders = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $jsonByDirectory = @{}
    foreach ($source in $sources) {
        $sourceId = [string]$source.id
        $sourceName = [string]$source.name
        $mirrorFolder = Get-WbRemoteMirrorFolderName $source
        if (-not $usedFolders.Add($mirrorFolder)) { $mirrorFolder = $sourceId }
        [void]$usedFolders.Add($mirrorFolder)
        $sourceResult = @{
            SourceId = $sourceId; Name = $sourceName; Ok = $false; Copied = 0; Skipped = 0
            ErrorCategory = $null; ErrorCode = 0; Message = $null; CheckedAt = $Now.ToString('o')
        }
        try {
            $test = Test-WbRemoteSource $source
            if (-not $test.Ok) { throw ([System.ComponentModel.Win32Exception]::new($test.Code, $test.Message)) }
            $sourceRoot = [System.IO.Path]::GetFullPath([string]$source.uncRoot).TrimEnd('\')
            $sourceMirror = Join-Path (Join-Path $mirrorRoot $mirrorFolder) ''
            Move-WbLegacyMirrorFolder -MirrorRoot $mirrorRoot -SourceId $sourceId -TargetFolder $mirrorFolder
            $files = New-Object System.Collections.ArrayList
            $stack = New-Object 'System.Collections.Generic.Stack[string]'
            $stack.Push($sourceRoot)
            while ($stack.Count -gt 0) {
                $dir = $stack.Pop()
                try {
                    foreach ($file in [System.IO.Directory]::EnumerateFiles($dir, 'session*.dat', [System.IO.SearchOption]::TopDirectoryOnly)) {
                        [void]$files.Add($file)
                    }
                    foreach ($sub in [System.IO.Directory]::EnumerateDirectories($dir)) {
                        try {
                            if (([System.IO.File]::GetAttributes($sub) -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
                            $stack.Push($sub)
                        }
                        catch {
                            $info = Get-WbRemoteErrorInfo $_.Exception
                            $sourceResult.ErrorCategory = $info.Category; $sourceResult.ErrorCode = $info.Code
                            $sourceResult.Message = "部分子目录无法访问：$sub（$($info.Message)）"
                            $result.Notes += "$sourceName：$($sourceResult.Message)"
                        }
                    }
                }
                catch {
                    if ($dir -eq $sourceRoot) { throw }
                    $info = Get-WbRemoteErrorInfo $_.Exception
                    $sourceResult.ErrorCategory = $info.Category; $sourceResult.ErrorCode = $info.Code
                    $sourceResult.Message = "部分子目录无法访问：$dir（$($info.Message)）"
                    $result.Notes += "$sourceName：$($sourceResult.Message)"
                }
            }
            $jsonCandidates = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)
            if ($source.sameDirJson) {
                $seenDirectories = @{}
                foreach ($file in $files) {
                    $dir = [System.IO.Path]::GetDirectoryName($file)
                    $dirKey = [System.IO.Path]::GetFullPath($dir).TrimEnd('\', '/')
                    if ($seenDirectories.ContainsKey($dirKey)) { continue }
                    $seenDirectories[$dirKey] = $true
                    try {
                        if (-not $jsonByDirectory.ContainsKey($dirKey)) {
                            # Do not cache partial directory enumeration as a successful result.
                            $jsonByDirectory[$dirKey] = @(Get-WbMirrorJsonNames $dir)
                        }
                        foreach ($name in $jsonByDirectory[$dirKey]) { [void]$jsonCandidates.Add([System.IO.Path]::Combine($dir, $name)) }
                    }
                    catch {
                        $info = Get-WbRemoteErrorInfo $_.Exception
                        $sourceResult.ErrorCategory = $info.Category; $sourceResult.ErrorCode = $info.Code
                        $sourceResult.Message = "部分子目录无法访问：$dir（$($info.Message)）"
                        $result.Notes += "$sourceName：$($sourceResult.Message)"
                    }
                }
            }
            foreach ($json in $jsonCandidates) { [void]$files.Add($json) }
            foreach ($file in $files) {
                $relative = Get-WbRemoteRelativePath $sourceRoot $file
                $signature = Get-WbFileSignature -Path $file -ProbeOpenHandle
                $destination = Join-Path $sourceMirror $relative
                $destinationSignature = $null
                if ([System.IO.File]::Exists($destination)) {
                    $destinationSignature = Get-WbFileSignature -Path $destination
                }
                if ($destinationSignature -eq $signature) { $sourceResult.Skipped++; continue }
                try {
                    if ($null -eq $copyBuffer) { $copyBuffer = [byte[]]::new(1048576) }
                    [void](Copy-WbRemoteFileWithRetry -SourcePath $file -DestinationPath $destination -Retries 2 -Buffer $copyBuffer)
                    $sourceResult.Copied++
                } catch {
                    $info = Get-WbRemoteErrorInfo $_.Exception
                    $sourceResult.Ok = $false
                    $sourceResult.ErrorCategory = $info.Category
                    $sourceResult.ErrorCode = $info.Code
                    $sourceResult.Message = "复制失败：$relative（$($info.Message)）"
                    $result.Notes += "$sourceName：$($sourceResult.Message)"
                    break
                }
            }
            if (-not $sourceResult.Message) {
                $sourceResult.Ok = $true
                $sourceResult.Message = "复制 $($sourceResult.Copied) 个，跳过 $($sourceResult.Skipped) 个"
            }
        } catch {
            $info = Get-WbRemoteErrorInfo $_.Exception
            $sourceResult.ErrorCategory = $info.Category
            $sourceResult.ErrorCode = $info.Code
            $sourceResult.Message = $info.Message
            $result.Notes += "$sourceName：$($sourceResult.Message)"
        }
        $result.Copied += $sourceResult.Copied
        $result.Skipped += $sourceResult.Skipped
        if (-not $sourceResult.Ok) { $result.Ok = $false }
        $State.settings.syncSourceStatus[$sourceId] = $sourceResult
        $result.SourceResults += $sourceResult
    }
    return $result
}

function New-WbRdpFileContent {
    param(
        [Parameter(Mandatory)][string]$HostAddress,
        [Parameter(Mandatory)][string]$DriveLetter
    )
    $hostClean = $HostAddress.Trim()
    if (-not $hostClean) { throw '请填写测试机地址。' }
    $dl = ($DriveLetter.Trim() -replace '[:\\\s]', '').ToUpperInvariant()
    if ($dl -notmatch '^[A-Z]$') { throw "无效的映射盘符：$DriveLetter" }
    $lines = @(
        'screen mode id:i:2'
        "full address:s:$hostClean"
        "drivestoredirect:s:$($dl):"
        'redirectclipboard:i:1'
    )
    return ($lines -join "`r`n") + "`r`n"
}

function Get-WbRdpTargetPath {
    param(
        [Parameter(Mandatory)][string]$LogRoot,
        [Parameter(Mandatory)][string]$HostAddress,
        [string]$DriveLetter = ''
    )
    $fullRoot = [System.IO.Path]::GetFullPath($LogRoot).TrimEnd('\', '/')
    $drive = ''
    $sub = ''
    if ($fullRoot -match '^([A-Za-z]):(?:\\(.*))?$') {
        $drive = $(if ($DriveLetter.Trim()) { ($DriveLetter.Trim() -replace '[:\\\s]', '').ToUpperInvariant() } else { $Matches[1].ToUpperInvariant() })
        $sub = $(if ($Matches[2]) { $Matches[2].Trim('\', '/') } else { '' })
    } elseif ($DriveLetter.Trim()) {
        $drive = ($DriveLetter.Trim() -replace '[:\\\s]', '').ToUpperInvariant()
        $sub = $fullRoot.TrimStart('\', '/')
    } else {
        throw '统一日志目录必须是带盘符的本地路径，或显式指定盘符。'
    }
    if ($drive -notmatch '^[A-Z]$') { throw "无效的映射盘符：$drive" }
    $alias = ($HostAddress.Trim() -replace '[^A-Za-z0-9._-]', '_').Trim('_')
    if (-not $alias) { $alias = 'tester' }
    $base = "\\tsclient\$drive"
    if ($sub) { $base = "$base\$sub" }
    return "$base\_wb_rdp\$alias"
}

function Get-WbRdpRegisterCommand {
    param(
        [Parameter(Mandatory)][string]$ScriptPathOnTester,
        [Parameter(Mandatory)][string]$SourceDirOnTester,
        [Parameter(Mandatory)][string]$TargetUncOnTester,
        [int]$IntervalSeconds = 60,
        [int]$MaxDepth = 3,
        [int]$RecentDays = 14
    )
    if ($IntervalSeconds -lt 5) { $IntervalSeconds = 5 }
    if ($MaxDepth -lt 0) { $MaxDepth = 0 }
    if ($RecentDays -lt 0) { $RecentDays = 0 }
    $esc = { param([string]$V) $V.Replace("'", "''") }
    $sPath = & $esc $ScriptPathOnTester.Trim()
    $srcDir = & $esc $SourceDirOnTester.Trim()
    $dstUnc = & $esc $TargetUncOnTester.Trim()
    $argStr = "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$sPath`" -SourceRoots `"$srcDir`" -TargetRoot `"$dstUnc`" -IntervalSeconds $IntervalSeconds -MaxDepth $MaxDepth -RecentDays $RecentDays"
    $argEsc = & $esc $argStr
    return ('$taskName = ''PersonalWorkbench_RdpSync''; ' +
        "`$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '$argEsc'; " +
        '$trigger = New-ScheduledTaskTrigger -AtLogOn; ' +
        '$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew; ' +
        'Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings -Force | Out-Null; ' +
        'Start-ScheduledTask -TaskName $taskName')
}

function Get-WbRdpOnceCommand {
    param(
        [Parameter(Mandatory)][string]$ScriptPathOnTester,
        [Parameter(Mandatory)][string]$SourceDirOnTester,
        [Parameter(Mandatory)][string]$TargetUncOnTester,
        [int]$MaxDepth = 3,
        [int]$RecentDays = 14
    )
    if ($MaxDepth -lt 0) { $MaxDepth = 0 }
    if ($RecentDays -lt 0) { $RecentDays = 0 }
    $esc = { param([string]$V) $V.Replace("'", "''") }
    $sPath = & $esc $ScriptPathOnTester.Trim()
    $srcDir = & $esc $SourceDirOnTester.Trim()
    $dstUnc = & $esc $TargetUncOnTester.Trim()
    $argStr = "-NoProfile -ExecutionPolicy Bypass -File '$sPath' -SourceRoots '$srcDir' -TargetRoot '$dstUnc' -MaxDepth $MaxDepth -RecentDays $RecentDays -RunOnce"
    return "& powershell.exe $argStr"
}
