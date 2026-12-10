# sync-to-rdp.ps1：测试机侧独立运行的轻量镜像脚本（方案 7C，RDP 映射盘回传）。
# 以只读共享方式扫描测试机上的 session*.dat（及可选同目录 JSON），原子复制到目标目录（如 \\tsclient\...）。
# 目标映射盘断开时静默等待下次周期，不崩溃、不修改测试机源文件。
param(
    [Parameter(Mandatory)][string[]]$SourceRoots,
    [Parameter(Mandatory)][string]$TargetRoot,
    [int]$IntervalSeconds = 60,
    [int]$MaxDepth = 3,
    [int]$RecentDays = 14,
    [switch]$IncludeJson,
    [switch]$RunOnce
)

$ErrorActionPreference = 'Stop'
if ($IntervalSeconds -lt 1) { $IntervalSeconds = 1 }
if ($MaxDepth -lt 0) { $MaxDepth = 0 }
if ($RecentDays -lt 0) { $RecentDays = 0 }

function Get-SyncRelativePath([string]$Root, [string]$FullPath) {
    $rootFull = [System.IO.Path]::GetFullPath($Root).TrimEnd('\', '/')
    $fileFull = [System.IO.Path]::GetFullPath($FullPath)
    $prefix = $rootFull + '\'
    if (-not $fileFull.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw '文件路径超出源根目录'
    }
    $relative = $fileFull.Substring($prefix.Length)
    foreach ($part in ($relative -split '[\\/]')) {
        if ($part -eq '..' -or $part -eq '.') { throw '包含非法相对路径' }
    }
    return $relative
}

function Test-SyncTargetAvailable([string]$Target) {
    if ([string]::IsNullOrWhiteSpace($Target)) { return $false }
    try {
        if ($Target -match '^(\\\\tsclient\\[^\\]+)') {
            return [System.IO.Directory]::Exists($Matches[1])
        }
        $root = [System.IO.Path]::GetPathRoot([System.IO.Path]::GetFullPath($Target))
        if ($root -and -not [System.IO.Directory]::Exists($root)) { return $false }
        return $true
    } catch {
        return $false
    }
}

function Get-SyncFileSignature {
    param(
        [Parameter(Mandatory)][string]$Path,
        [switch]$ProbeOpenHandle
    )
    if ($ProbeOpenHandle) {
        $share = [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete
        $fs = $null
        try {
            $fs = [System.IO.FileStream]::new($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, $share)
            $len = $fs.Length
            if ($len -gt 0) {
                [void]$fs.Seek(($len - 1), [System.IO.SeekOrigin]::Begin)
                [void]$fs.ReadByte()
            }
            $fs.Dispose(); $fs = $null
            $writeTicks = [System.IO.File]::GetLastWriteTimeUtc($Path).Ticks
            return ([string]$len + '|' + [string]$writeTicks)
        } catch [System.IO.IOException] {
            # 若写入方短暂独占则回退目录属性，交由后续复制流程处理。
        } finally {
            if ($null -ne $fs) { $fs.Dispose() }
        }
    }
    $fi = [System.IO.FileInfo]::new($Path)
    return ([string]$fi.Length + '|' + [string]$fi.LastWriteTimeUtc.Ticks)
}

function Copy-SyncFileAtomic {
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
        if ($null -eq $Buffer -or $Buffer.Length -eq 0) { $Buffer = New-Object byte[] 1048576 }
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
    } finally {
        if ($null -ne $target) { $target.Dispose() }
        if ($null -ne $source) { $source.Dispose() }
        if ([System.IO.File]::Exists($temp)) { [System.IO.File]::Delete($temp) }
    }
}

function Get-SyncSessionFiles([string]$Root, [int]$DepthLimit) {
    $matched = New-Object System.Collections.ArrayList
    $stack = New-Object System.Collections.Generic.Stack[object]
    $stack.Push(@{ Dir = $Root; Depth = 0 })
    while ($stack.Count -gt 0) {
        $item = $stack.Pop()
        $dir = [string]$item.Dir
        $depth = [int]$item.Depth
        try {
            foreach ($f in [System.IO.Directory]::EnumerateFiles($dir, 'session*.dat', [System.IO.SearchOption]::TopDirectoryOnly)) {
                [void]$matched.Add($f)
            }
        } catch {
            continue
        }
        if ($DepthLimit -le 0 -or $depth -lt $DepthLimit) {
            try {
                foreach ($sub in [System.IO.Directory]::EnumerateDirectories($dir)) {
                    try {
                        $attrs = [System.IO.File]::GetAttributes($sub)
                        if (($attrs -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
                    } catch {
                        continue
                    }
                    $stack.Push(@{ Dir = $sub; Depth = ($depth + 1) })
                }
            } catch {
                continue
            }
        }
    }
    return $matched
}

function Get-SyncJsonNames([string]$Directory) {
    foreach ($path in [System.IO.Directory]::EnumerateFiles($Directory, '*.json', [System.IO.SearchOption]::TopDirectoryOnly)) {
        [System.IO.Path]::GetFileName($path)
    }
}

function Invoke-SyncPass {
    $summary = @{ Available = $false; Copied = 0; Skipped = 0; Errors = 0 }
    if (-not (Test-SyncTargetAvailable $TargetRoot)) { return $summary }
    $summary.Available = $true
    $copyBuffer = New-Object byte[] 1048576
    $targetFull = [System.IO.Path]::GetFullPath($TargetRoot).TrimEnd('\', '/')
    $multi = ($SourceRoots.Count -gt 1)
    $cutoffUtc = $null
    if ($RecentDays -gt 0) {
        $cutoffUtc = [datetime]::UtcNow.AddDays(-$RecentDays)
    }
    $jsonByDirectory = @{}
    for ($idx = 0; $idx -lt $SourceRoots.Count; $idx++) {
        $rawRoot = $SourceRoots[$idx]
        if ([string]::IsNullOrWhiteSpace($rawRoot)) { continue }
        try {
            $srcFull = [System.IO.Path]::GetFullPath($rawRoot).TrimEnd('\', '/')
            if (-not [System.IO.Directory]::Exists($srcFull)) { continue }
            $destBase = $targetFull
            if ($multi) {
                $leaf = [System.IO.Path]::GetFileName($srcFull)
                if (-not $leaf) { $leaf = ($srcFull -replace '[:\\/]', '') }
                $leaf = ($leaf -replace '[<>:"/\\|?*]', '')
                if (-not $leaf) { $leaf = 'root' }
                $destBase = Join-Path $targetFull ("src_$($idx + 1)_$leaf")
            }
            $files = New-Object System.Collections.ArrayList
            foreach ($f in (Get-SyncSessionFiles $srcFull $MaxDepth)) {
                if ($null -ne $cutoffUtc) {
                    try {
                        if ([System.IO.File]::GetLastWriteTimeUtc($f) -lt $cutoffUtc) { continue }
                    } catch {
                        continue
                    }
                }
                [void]$files.Add($f)
            }
            if ($IncludeJson) {
                $jsons = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)
                $seenDirectories = @{}
                foreach ($f in $files) {
                    $dir = [System.IO.Path]::GetDirectoryName($f)
                    $dirKey = [System.IO.Path]::GetFullPath($dir).TrimEnd('\', '/')
                    if ($seenDirectories.ContainsKey($dirKey)) { continue }
                    $seenDirectories[$dirKey] = $true
                    try {
                        if (-not $jsonByDirectory.ContainsKey($dirKey)) { $jsonByDirectory[$dirKey] = @(Get-SyncJsonNames $dir) }
                        foreach ($name in $jsonByDirectory[$dirKey]) { [void]$jsons.Add([System.IO.Path]::Combine($dir, $name)) }
                    } catch {
                        $summary.Errors++
                    }
                }
                foreach ($j in $jsons) { [void]$files.Add($j) }
            }
            foreach ($file in $files) {
                try {
                    $rel = Get-SyncRelativePath $srcFull $file
                    $dst = Join-Path $destBase $rel
                    $sig = Get-SyncFileSignature -Path $file -ProbeOpenHandle
                    $dstSig = $null
                    if ([System.IO.File]::Exists($dst)) {
                        $dstSig = Get-SyncFileSignature -Path $dst
                    }
                    if ($dstSig -eq $sig) { $summary.Skipped++; continue }
                    if ($null -eq $copyBuffer) { $copyBuffer = [byte[]]::new(1048576) }
                    Copy-SyncFileAtomic -SourcePath $file -DestinationPath $dst -Buffer $copyBuffer
                    $summary.Copied++
                } catch {
                    $summary.Errors++
                }
            }
        } catch {
            $summary.Errors++
        }
    }
    return $summary
}

while ($true) {
    $res = Invoke-SyncPass
    if ($RunOnce) { break }
    Start-Sleep -Seconds $IntervalSeconds
}
